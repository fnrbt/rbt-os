module AcpiThermal

// ============================================================================
// ACPI Thermal Zone driver (ACPI 6.5 ch. 11) — pure F# state machine.
//
// Models a PNP0C09 / ACPI ThermalZone object with:
//   - Decikelvin (_TMP, _CRT, _HOT, _PSV, _AC0.._AC3) <-> milli-Celsius /
//     Celsius conversions with strict sensor sanity bounds.
//   - Hysteresis-aware trip evaluation:
//       * _CRT: critical shutdown action
//       * _HOT: emergency/suspend warning action
//       * _PSV: passive throttling with ACPI _TC1/_TC2/_TSP linear trend delta
//       * _AC0.._AC3: active fan cooling level selection (0 = max, 3 = low,
//                     -1 = off) with hysteresis to prevent fan oscillation
//   - Consecutive-fault fail-closed handling (drives cooling to safe maximum
//     after MaxConsecutiveFaults invalid sensor readings).
//
// Pure F#; ZERO module-level mutable state, ZERO module-level reference arrays,
// ZERO BCL calls beyond arrays. Compiles identically under
// `dotnet fsi --define:HOST_TEST` and `rbtc --kernel`.
// ============================================================================

/// Result type local to AcpiThermal (avoids BCL dependency clashes).
type ThermalResult<'T> =
    | ThermalOk of 'T
    | ThermalErr of string

/// Minimum physically plausible sensor reading in decikelvin (-73.2 C).
let minValidDk = 2000

/// Maximum physically plausible sensor reading in decikelvin (+176.8 C).
let maxValidDk = 4500

/// Offset used by ACPI/Linux to convert decikelvin to Celsius (0 C = 2732 dK).
let zeroCelsiusDk = 2732

/// Default trip hysteresis in decikelvin (3.0 C).
let defaultHysteresisDk = 30

/// Default consecutive invalid readings before entering fail-closed cooling.
let defaultMaxConsecutiveFaults = 3

/// Default _TSP sampling period in tenths of a second (10.0 s).
let defaultTspDs = 100

/// Number of active cooling trip points (_AC0.._AC3).
let activeTripCount = 4

/// Validates a raw 64-bit AML temperature reading (rejects 0, 0xFFFFFFFF,
/// negative values, and values outside [minValidDk .. maxValidDk]).
let isValidRawDecikelvin (raw: int64) : bool =
    raw >= int64 minValidDk && raw <= int64 maxValidDk

/// Validates an integer decikelvin temperature reading.
let isValidDecikelvin (dk: int) : bool =
    dk >= minValidDk && dk <= maxValidDk

/// Parses and validates a raw 64-bit decikelvin reading.
let parseDecikelvin (raw: int64) : ThermalResult<int> =
    if isValidRawDecikelvin raw then ThermalOk (int raw)
    else ThermalErr "invalid thermal reading"

/// Converts decikelvin to milli-Celsius (matches ACPI/Linux 2732 dK = 0 C).
let decikelvinToMilliCelsius (dk: int) : ThermalResult<int> =
    if not (isValidDecikelvin dk) then ThermalErr "decikelvin out of bounds"
    else ThermalOk ((dk - zeroCelsiusDk) * 100)

/// Converts decikelvin to whole degrees Celsius (truncated toward zero).
let decikelvinToCelsius (dk: int) : ThermalResult<int> =
    if not (isValidDecikelvin dk) then ThermalErr "decikelvin out of bounds"
    else ThermalOk ((dk - zeroCelsiusDk) / 10)

/// Converts milli-Celsius to the nearest decikelvin, validated against bounds.
let milliCelsiusToDecikelvin (mc: int) : ThermalResult<int> =
    let offset = if mc >= 0 then (mc + 50) / 100 else (mc - 50) / 100
    let dk = offset + zeroCelsiusDk
    if isValidDecikelvin dk then ThermalOk dk
    else ThermalErr "milli-Celsius out of bounds"

/// Converts degrees Celsius to decikelvin, validated against bounds.
let celsiusToDecikelvin (c: int) : ThermalResult<int> =
    let dk64 = int64 c * 10L + int64 zeroCelsiusDk
    if isValidRawDecikelvin dk64 then ThermalOk (int dk64)
    else ThermalErr "Celsius out of bounds"

/// Immutable configuration for an ACPI Thermal Zone.
type ThermalZoneConfig =
    { Name: string
      CriticalDk: int option
      HotDk: int option
      PassiveDk: int option
      /// Active trip thresholds indexed 0..3 (_AC0 = max fan .. _AC3 = low fan).
      ActiveDk: int option[]
      /// ACPI _TC1 coefficient for (T[n] - T[n-1]).
      Tc1: int
      /// ACPI _TC2 coefficient for (T[n] - _PSV).
      Tc2: int
      /// ACPI _TSP sampling period in tenths of a second (> 0).
      TspDs: int
      /// Hysteresis band in decikelvin (>= 0).
      HysteresisDk: int
      /// Consecutive invalid readings before fail-closed cooling (>= 1).
      MaxConsecutiveFaults: int }

/// Discrete state transition events emitted by evaluating a sensor sample.
type ThermalEvent =
    | ThermalNone
    | ActiveCoolingChanged of prevLevel: int * newLevel: int
    | PassiveThrottleChanged of active: bool * throttlePct: int * delta: int
    | HotWarning of tempDk: int
    | CriticalShutdown of tempDk: int
    | SensorFault of consecutiveFaults: int * rawReading: int64 * failClosed: bool

/// Immutable snapshot of a thermal zone's runtime state.
type ThermalZoneState =
    { Config: ThermalZoneConfig
      LastValidTempDk: int option
      /// Active cooling level: 0 = _AC0 (max), 3 = _AC3 (low), -1 = off.
      ActiveLevel: int
      PassiveActive: bool
      /// Passive throttling percentage in [0 .. 100].
      PassiveThrottle: int
      LastPassiveDelta: int
      HotActive: bool
      CriticalActive: bool
      ConsecutiveFaults: int
      FailClosed: bool }

let private clampInt (lo: int) (hi: int) (v: int) : int =
    if v < lo then lo
    elif v > hi then hi
    else v

let private validateOptTrip (trip: int option) : bool =
    match trip with
    | None -> true
    | Some dk -> isValidDecikelvin dk

let private cloneActiveTrips (src: int option[]) : int option[] =
    let dst = Array.zeroCreate activeTripCount
    let mutable i = 0
    while i < activeTripCount do
        dst.[i] <- src.[i]
        i <- i + 1
    dst

let private strongestActiveLevel (active: int option[]) : int =
    let mutable found = -1
    let mutable i = 0
    while i < activeTripCount && found < 0 do
        match active.[i] with
        | Some _ -> found <- i
        | None -> ()
        i <- i + 1
    found

/// Validates a ThermalZoneConfig and returns an initialized ThermalZoneState.
let createZone (cfg: ThermalZoneConfig) : ThermalResult<ThermalZoneState> =
    if cfg.ActiveDk.Length <> activeTripCount then
        ThermalErr "ActiveDk must have exactly 4 entries (_AC0.._AC3)"
    elif cfg.HysteresisDk < 0 then
        ThermalErr "HysteresisDk must be non-negative"
    elif cfg.MaxConsecutiveFaults < 1 then
        ThermalErr "MaxConsecutiveFaults must be at least 1"
    elif cfg.Tc1 < 0 || cfg.Tc2 < 0 then
        ThermalErr "Tc1 and Tc2 must be non-negative"
    elif cfg.TspDs <= 0 then
        ThermalErr "TspDs must be positive"
    elif not (validateOptTrip cfg.CriticalDk) then
        ThermalErr "CriticalDk out of bounds"
    elif not (validateOptTrip cfg.HotDk) then
        ThermalErr "HotDk out of bounds"
    elif not (validateOptTrip cfg.PassiveDk) then
        ThermalErr "PassiveDk out of bounds"
    else
        let mutable ok = true
        let mutable i = 0
        while i < activeTripCount && ok do
            if not (validateOptTrip cfg.ActiveDk.[i]) then
                ok <- false
            i <- i + 1
        if not ok then
            ThermalErr "ActiveDk entry out of bounds"
        else
            // Ensure _CRT >= _HOT when both are present.
            let crtHotOk =
                match cfg.CriticalDk, cfg.HotDk with
                | Some crt, Some hot -> crt >= hot
                | _ -> true
            if not crtHotOk then
                ThermalErr "CriticalDk must be >= HotDk"
            else
                // Ensure present active levels are non-increasing: _AC0 >= _AC1 >= _AC2 >= _AC3.
                let mutable orderOk = true
                let mutable prev = -1
                let mutable j = 0
                while j < activeTripCount && orderOk do
                    match cfg.ActiveDk.[j] with
                    | Some dk ->
                        if prev >= 0 && dk > prev then
                            orderOk <- false
                        else
                            prev <- dk
                    | None -> ()
                    j <- j + 1
                if not orderOk then
                    ThermalErr "ActiveDk thresholds must be descending (_AC0 >= _AC1 >= _AC2 >= _AC3)"
                else
                    let safeCfg =
                        { Name = cfg.Name
                          CriticalDk = cfg.CriticalDk
                          HotDk = cfg.HotDk
                          PassiveDk = cfg.PassiveDk
                          ActiveDk = cloneActiveTrips cfg.ActiveDk
                          Tc1 = cfg.Tc1
                          Tc2 = cfg.Tc2
                          TspDs = cfg.TspDs
                          HysteresisDk = cfg.HysteresisDk
                          MaxConsecutiveFaults = cfg.MaxConsecutiveFaults }
                    ThermalOk
                        { Config = safeCfg
                          LastValidTempDk = None
                          ActiveLevel = -1
                          PassiveActive = false
                          PassiveThrottle = 0
                          LastPassiveDelta = 0
                          HotActive = false
                          CriticalActive = false
                          ConsecutiveFaults = 0
                          FailClosed = false }

/// ACPI 6.5 section 11.1.5.1 passive cooling trend calculation:
///   deltaP = _TC1 * (T[n] - T[n-1]) + _TC2 * (T[n] - _PSV)
/// Positive values request more throttling; negative values ease throttling.
let passiveDelta (tc1: int) (tc2: int) (curDk: int) (prevDk: int) (psvDk: int) : int =
    let d1 = int64 tc1 * (int64 curDk - int64 prevDk)
    let d2 = int64 tc2 * (int64 curDk - int64 psvDk)
    let total = d1 + d2
    if total > 2147483647L then 2147483647
    elif total < -2147483648L then -2147483648
    else int total

/// Evaluates whether a single threshold trip stays active given hysteresis.
let private evalTrip (trip: int option) (currentlyActive: bool) (tempDk: int) (hystDk: int) : bool =
    match trip with
    | None -> false
    | Some threshold ->
        if currentlyActive then
            if hystDk > 0 then tempDk > threshold - hystDk
            else tempDk >= threshold
        else
            tempDk >= threshold

/// Selects the strongest active cooling level (0 = max, 3 = low, -1 = off)
/// using per-trip hysteresis relative to the current active level.
let private evalActiveLevel (active: int option[]) (currentLevel: int) (tempDk: int) (hystDk: int) : int =
    let mutable nextLevel = -1
    let mutable i = 0
    while i < activeTripCount && nextLevel < 0 do
        let currentlyAtOrStronger = currentLevel >= 0 && currentLevel <= i
        if evalTrip active.[i] currentlyAtOrStronger tempDk hystDk then
            nextLevel <- i
        i <- i + 1
    nextLevel

let private eventPriority (ev: ThermalEvent) : int =
    match ev with
    | CriticalShutdown _ -> 5
    | HotWarning _ -> 4
    | SensorFault _ -> 3
    | PassiveThrottleChanged _ -> 2
    | ActiveCoolingChanged _ -> 1
    | ThermalNone -> 0

/// Returns the single highest-priority event from an event array.
let primaryEvent (events: ThermalEvent[]) : ThermalEvent =
    let mutable best = ThermalNone
    let mutable bestPrio = 0
    let mutable i = 0
    while i < events.Length do
        let p = eventPriority events.[i]
        if p > bestPrio then
            best <- events.[i]
            bestPrio <- p
        i <- i + 1
    best

let private packEvents (buf: ThermalEvent[]) (count: int) : ThermalEvent[] =
    if count <= 0 then
        let out = Array.zeroCreate 1
        out.[0] <- ThermalNone
        out
    else
        let out = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            out.[i] <- buf.[i]
            i <- i + 1
        out

/// Evaluates a raw 64-bit _TMP reading against the zone state.
/// Returns the next immutable ThermalZoneState and all transition events
/// in priority order (or [| ThermalNone |] when no state transition occurs).
let evaluateSample (state: ThermalZoneState) (rawTmp: int64) : ThermalZoneState * ThermalEvent[] =
    let cfg = state.Config
    let evBuf = Array.zeroCreate 4
    let mutable evCount = 0

    if not (isValidRawDecikelvin rawTmp) then
        let faults = state.ConsecutiveFaults + 1
        let nowFailClosed = state.FailClosed || faults >= cfg.MaxConsecutiveFaults
        evBuf.[evCount] <- SensorFault (faults, rawTmp, nowFailClosed)
        evCount <- evCount + 1

        let mutable nextActive = state.ActiveLevel
        let mutable nextPassiveActive = state.PassiveActive
        let mutable nextPassiveThrottle = state.PassiveThrottle
        let mutable nextPassiveDelta = state.LastPassiveDelta

        if nowFailClosed then
            let maxFan = strongestActiveLevel cfg.ActiveDk
            if maxFan >= 0 && maxFan <> state.ActiveLevel then
                nextActive <- maxFan
                evBuf.[evCount] <- ActiveCoolingChanged (state.ActiveLevel, maxFan)
                evCount <- evCount + 1
            match cfg.PassiveDk with
            | Some _ ->
                if not state.PassiveActive || state.PassiveThrottle <> 100 then
                    nextPassiveActive <- true
                    nextPassiveThrottle <- 100
                    nextPassiveDelta <- 0
                    evBuf.[evCount] <- PassiveThrottleChanged (true, 100, 0)
                    evCount <- evCount + 1
            | None -> ()

        let nextState =
            { Config = cfg
              LastValidTempDk = state.LastValidTempDk
              ActiveLevel = nextActive
              PassiveActive = nextPassiveActive
              PassiveThrottle = nextPassiveThrottle
              LastPassiveDelta = nextPassiveDelta
              HotActive = state.HotActive
              CriticalActive = state.CriticalActive
              ConsecutiveFaults = faults
              FailClosed = nowFailClosed }
        nextState, packEvents evBuf evCount
    else
        let tempDk = int rawTmp
        let hyst = cfg.HysteresisDk

        // 1. Critical trip (_CRT)
        let nextCritical = evalTrip cfg.CriticalDk state.CriticalActive tempDk hyst
        if nextCritical && not state.CriticalActive then
            evBuf.[evCount] <- CriticalShutdown tempDk
            evCount <- evCount + 1

        // 2. Hot trip (_HOT)
        let nextHot = evalTrip cfg.HotDk state.HotActive tempDk hyst
        if nextHot && not state.HotActive then
            evBuf.[evCount] <- HotWarning tempDk
            evCount <- evCount + 1

        // 3. Passive trip (_PSV) with ACPI _TC1/_TC2 trend delta
        let nextPassiveActive = evalTrip cfg.PassiveDk state.PassiveActive tempDk hyst
        let mutable nextPassiveThrottle = state.PassiveThrottle
        let mutable nextPassiveDelta = state.LastPassiveDelta
        match cfg.PassiveDk with
        | Some psvDk ->
            if nextPassiveActive then
                let prevDk =
                    match state.LastValidTempDk with
                    | Some p -> p
                    | None -> tempDk
                let delta = passiveDelta cfg.Tc1 cfg.Tc2 tempDk prevDk psvDk
                let nextThrottle = clampInt 0 100 (state.PassiveThrottle + delta)
                nextPassiveThrottle <- nextThrottle
                nextPassiveDelta <- delta
                if (not state.PassiveActive) || nextThrottle <> state.PassiveThrottle || delta <> state.LastPassiveDelta then
                    evBuf.[evCount] <- PassiveThrottleChanged (true, nextThrottle, delta)
                    evCount <- evCount + 1
            else
                nextPassiveThrottle <- 0
                nextPassiveDelta <- 0
                if state.PassiveActive then
                    evBuf.[evCount] <- PassiveThrottleChanged (false, 0, 0)
                    evCount <- evCount + 1
        | None ->
            nextPassiveThrottle <- 0
            nextPassiveDelta <- 0

        // 4. Active cooling (_AC0.._AC3) with hysteresis
        let nextActive = evalActiveLevel cfg.ActiveDk state.ActiveLevel tempDk hyst
        if nextActive <> state.ActiveLevel then
            evBuf.[evCount] <- ActiveCoolingChanged (state.ActiveLevel, nextActive)
            evCount <- evCount + 1

        let nextState =
            { Config = cfg
              LastValidTempDk = Some tempDk
              ActiveLevel = nextActive
              PassiveActive = nextPassiveActive
              PassiveThrottle = nextPassiveThrottle
              LastPassiveDelta = nextPassiveDelta
              HotActive = nextHot
              CriticalActive = nextCritical
              ConsecutiveFaults = 0
              FailClosed = false }
        nextState, packEvents evBuf evCount
