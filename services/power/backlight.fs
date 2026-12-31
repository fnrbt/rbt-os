module AcpiBacklight

// ============================================================================
// ACPI Video Panel Backlight driver (ACPI 6.5 Appendix B.6) — pure F#.
//
// Manages _BCL / _BCM / _BQC panel backlight tables and PWM duty mapping:
//   - Parses and validates _BCL integer tables ([0] = AC default,
//     [1] = battery default, [2..] = supported levels in 0..100).
//     Rejects empty/short or out-of-range tables, sorts ascending, deduplicates.
//   - Clamps _BCM requests, snaps to nearest supported level, and syncs
//     firmware rounding/drift reported by _BQC.
//   - Maps level 0..100 to PWM duty 0..maxDuty using Linear or Quadratic
//     (perceptual gamma) curves with optional non-zero minimum floor.
//   - Capability-gated brightness set and AC/battery power-source switching
//     (unprivileged, revoked, or attenuated caps enforced cleanly).
//
// Pure F#; ZERO module-level mutable state, ZERO module-level reference arrays,
// ZERO BCL calls beyond arrays. Compiles identically under
// `dotnet fsi --define:HOST_TEST` and `rbtc --kernel`.
// ============================================================================

/// Result type local to Backlight (avoids BCL dependency clashes).
type BacklightResult<'T> =
    | BlOk of 'T
    | BlErr of string

/// Power source selecting the default brightness level from _BCL.
type PowerSource =
    | AcPower
    | BatteryPower

/// PWM duty-cycle mapping curve.
type PwmCurve =
    | Linear
    | Quadratic

/// PWM hardware mapping parameters.
type PwmConfig =
    { MaxDuty: int
      /// Minimum duty cycle for any non-zero brightness level (0..MaxDuty).
      MinNonZeroDuty: int
      Curve: PwmCurve }

/// Validated _BCL brightness table.
type BacklightTable =
    { AcDefault: int
      BatteryDefault: int
      /// Supported brightness levels in 0..100, strictly ascending, deduplicated.
      Levels: int[] }

/// Capability token gating backlight writes and profile switches.
type BacklightCap =
    { Allowed: bool
      Revoked: bool
      /// Upper ceiling on brightness level (0..100) for attenuated caps.
      MaxLevel: int }

/// Outcome of synchronizing state with a firmware _BQC readback.
type BqcSyncResult =
    { RawBqc: int
      SyncedLevel: int
      PreviousLevel: int
      /// True when _BQC did not exactly match the snapped supported level.
      Rounded: bool
      /// True when the effective supported level changed from state.CurrentLevel.
      Drifted: bool }

/// Immutable runtime state of a panel backlight controller.
type BacklightState =
    { Table: BacklightTable
      Pwm: PwmConfig
      PowerSource: PowerSource
      CurrentLevel: int
      PwmDuty: int
      DriftSyncs: int }

/// Clamps an integer percentage to [0 .. 100].
let clampPercent (level: int) : int =
    if level < 0 then 0
    elif level > 100 then 100
    else level

/// Full unattenuated backlight control capability.
let fullCap : BacklightCap =
    { Allowed = true; Revoked = false; MaxLevel = 100 }

/// Unprivileged capability that cannot modify brightness.
let unprivilegedCap : BacklightCap =
    { Allowed = false; Revoked = false; MaxLevel = 0 }

/// Permanently revokes a backlight capability.
let revokeCap (cap: BacklightCap) : BacklightCap =
    { Allowed = cap.Allowed; Revoked = true; MaxLevel = cap.MaxLevel }

/// Attenuates a capability so it cannot raise brightness above maxLevel.
let attenuateCap (cap: BacklightCap) (maxLevel: int) : BacklightCap =
    let clamped = clampPercent maxLevel
    let nextMax = if clamped < cap.MaxLevel then clamped else cap.MaxLevel
    { Allowed = cap.Allowed; Revoked = cap.Revoked; MaxLevel = nextMax }

/// Returns true iff the capability allows modifying panel brightness.
let capPermits (cap: BacklightCap) : bool =
    cap.Allowed && not cap.Revoked

let private absInt (x: int) : int =
    if x < 0 then -x else x

/// Finds the nearest supported level in a strictly ascending non-empty array.
/// Ties break deterministically toward the lower brightness level.
let private nearestInArray (levels: int[]) (requested: int) : int =
    let target = clampPercent requested
    let mutable best = levels.[0]
    let mutable bestDist = absInt (levels.[0] - target)
    let mutable i = 1
    while i < levels.Length do
        let dist = absInt (levels.[i] - target)
        if dist < bestDist then
            best <- levels.[i]
            bestDist <- dist
        i <- i + 1
    best

/// Finds the nearest supported level in a BacklightTable for a requested 0..100 value.
let nearestLevel (table: BacklightTable) (requested: int) : int =
    nearestInArray table.Levels requested

/// Finds the nearest supported level <= capMax, falling back to the lowest
/// supported level only if none is <= capMax (signaled via BlErr).
let private nearestAllowedLevel (table: BacklightTable) (requested: int) (capMax: int) : BacklightResult<int> =
    let clampedReq = clampPercent requested
    let cappedReq = if clampedReq > capMax then capMax else clampedReq
    let levels = table.Levels
    let mutable found = false
    let mutable best = 0
    let mutable bestDist = 101
    let mutable i = 0
    while i < levels.Length do
        let lvl = levels.[i]
        if lvl <= capMax then
            let dist = absInt (lvl - cappedReq)
            if (not found) || dist < bestDist then
                found <- true
                best <- lvl
                bestDist <- dist
        i <- i + 1
    if found then BlOk best
    else BlErr "capability max level is below all supported brightness levels"

/// Sorts a freshly allocated int array ascending (insertion sort, zero BCL deps)
/// and returns a new deduplicated array.
let private sortAndDedup (src: int[]) (startIdx: int) : int[] =
    let count = src.Length - startIdx
    let sorted = Array.zeroCreate count
    let mutable i = 0
    while i < count do
        let v = src.[startIdx + i]
        let mutable j = i
        while j > 0 && sorted.[j - 1] > v do
            sorted.[j] <- sorted.[j - 1]
            j <- j - 1
        sorted.[j] <- v
        i <- i + 1

    let mutable uniqueCount = 0
    let mutable k = 0
    while k < count do
        if k = 0 || sorted.[k] <> sorted.[k - 1] then
            uniqueCount <- uniqueCount + 1
        k <- k + 1

    let out = Array.zeroCreate uniqueCount
    let mutable w = 0
    let mutable m = 0
    while m < count do
        if m = 0 || sorted.[m] <> sorted.[m - 1] then
            out.[w] <- sorted.[m]
            w <- w + 1
        m <- m + 1
    out

/// Parses and validates an ACPI _BCL table:
///   raw.[0] = AC default level (0..100)
///   raw.[1] = battery default level (0..100)
///   raw.[2..] = supported brightness levels (0..100)
/// Rejects tables with fewer than 3 elements or any out-of-range entry.
/// Sorts supported levels ascending and deduplicates them.
let parseBcl (raw: int[]) : BacklightResult<BacklightTable> =
    if raw.Length < 3 then
        BlErr "_BCL table must contain AC default, battery default, and at least one supported level"
    else
        let mutable ok = true
        let mutable i = 0
        while i < raw.Length && ok do
            if raw.[i] < 0 || raw.[i] > 100 then
                ok <- false
            i <- i + 1
        if not ok then
            BlErr "_BCL entry out of range 0..100"
        else
            let levels = sortAndDedup raw 2
            let acDef = nearestInArray levels raw.[0]
            let batDef = nearestInArray levels raw.[1]
            BlOk { AcDefault = acDef; BatteryDefault = batDef; Levels = levels }

/// Validates PWM duty-cycle configuration.
let createPwmConfig (maxDuty: int) (minNonZeroDuty: int) (curve: PwmCurve) : BacklightResult<PwmConfig> =
    if maxDuty < 1 then
        BlErr "MaxDuty must be at least 1"
    elif minNonZeroDuty < 0 || minNonZeroDuty > maxDuty then
        BlErr "MinNonZeroDuty must be within 0..MaxDuty"
    else
        BlOk { MaxDuty = maxDuty; MinNonZeroDuty = minNonZeroDuty; Curve = curve }

/// Maps a brightness level (0..100) to a PWM duty cycle (0..MaxDuty).
/// Level 0 always maps to duty 0. Any non-zero level honors MinNonZeroDuty.
let mapLevelToDuty (cfg: PwmConfig) (level: int) : int =
    let l = clampPercent level
    if l = 0 then 0
    else
        let maxD = int64 cfg.MaxDuty
        let minD = int64 cfg.MinNonZeroDuty
        if minD = 0L then
            match cfg.Curve with
            | Linear ->
                int ((int64 l * maxD + 50L) / 100L)
            | Quadratic ->
                int ((int64 l * int64 l * maxD + 5000L) / 10000L)
        else
            let span = maxD - minD
            let lm1 = int64 (l - 1)
            match cfg.Curve with
            | Linear ->
                int (minD + (lm1 * span + 49L) / 99L)
            | Quadratic ->
                int (minD + (lm1 * lm1 * span + 4900L) / 9801L)

/// Initializes a BacklightState from a validated _BCL table, PWM config, and
/// initial power source.
let createState (table: BacklightTable) (pwm: PwmConfig) (source: PowerSource) : BacklightState =
    let initial =
        match source with
        | AcPower -> table.AcDefault
        | BatteryPower -> table.BatteryDefault
    let duty = mapLevelToDuty pwm initial
    { Table = table
      Pwm = pwm
      PowerSource = source
      CurrentLevel = initial
      PwmDuty = duty
      DriftSyncs = 0 }

/// Sets brightness (_BCM) gated by a BacklightCap.
/// Returns the updated BacklightState and the concrete level written to _BCM.
let setBrightness (cap: BacklightCap) (state: BacklightState) (requested: int) : BacklightResult<BacklightState * int> =
    if not (capPermits cap) then
        BlErr "backlight capability denied"
    else
        match nearestAllowedLevel state.Table requested (clampPercent cap.MaxLevel) with
        | BlErr msg -> BlErr msg
        | BlOk chosen ->
            let duty = mapLevelToDuty state.Pwm chosen
            let next =
                { Table = state.Table
                  Pwm = state.Pwm
                  PowerSource = state.PowerSource
                  CurrentLevel = chosen
                  PwmDuty = duty
                  DriftSyncs = state.DriftSyncs }
            BlOk (next, chosen)

/// Switches between AC and battery power profiles, applying the table's
/// default level for that source (subject to capability checks).
let switchPowerSource (cap: BacklightCap) (state: BacklightState) (source: PowerSource) : BacklightResult<BacklightState * int> =
    if not (capPermits cap) then
        BlErr "backlight capability denied"
    else
        let target =
            match source with
            | AcPower -> state.Table.AcDefault
            | BatteryPower -> state.Table.BatteryDefault
        match nearestAllowedLevel state.Table target (clampPercent cap.MaxLevel) with
        | BlErr msg -> BlErr msg
        | BlOk chosen ->
            let duty = mapLevelToDuty state.Pwm chosen
            let next =
                { Table = state.Table
                  Pwm = state.Pwm
                  PowerSource = source
                  CurrentLevel = chosen
                  PwmDuty = duty
                  DriftSyncs = state.DriftSyncs }
            BlOk (next, chosen)

/// Synchronizes backlight state from a firmware _BQC readback.
/// Handles firmware rounding (value near the current supported level) and
/// external drift (value snapping to a different supported level).
let syncFromBqc (state: BacklightState) (bqcRaw: int) : BacklightResult<BacklightState * BqcSyncResult> =
    if bqcRaw < 0 || bqcRaw > 100 then
        BlErr "_BQC readback out of range 0..100"
    else
        let prev = state.CurrentLevel
        let synced = nearestInArray state.Table.Levels bqcRaw
        let rounded = bqcRaw <> synced
        let drifted = synced <> prev
        let duty = mapLevelToDuty state.Pwm synced
        let nextDrifts = if drifted then state.DriftSyncs + 1 else state.DriftSyncs
        let next =
            { Table = state.Table
              Pwm = state.Pwm
              PowerSource = state.PowerSource
              CurrentLevel = synced
              PwmDuty = duty
              DriftSyncs = nextDrifts }
        let report =
            { RawBqc = bqcRaw
              SyncedLevel = synced
              PreviousLevel = prev
              Rounded = rounded
              Drifted = drifted }
        BlOk (next, report)
