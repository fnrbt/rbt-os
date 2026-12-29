module AcpiPower

// ============================================================================
// ACPI Laptop Power-State Policy Manager — pure F# state machine.
//
// Unifies the policy logic across:
//   - services/power/battery.fs      (AC _PSR, battery _BIF/_BIX/_BST units, status, flags)
//   - services/power/acpi_thermal.fs (decikelvin trips _CRT/_HOT/_PSV/_AC0.._AC3, fail-closed)
//   - services/power/backlight.fs    (0..100 brightness clamping, AC/battery auto-dim, restore)
//   - drivers/input/acpi_buttons.fs (PNP0C0D lid, PNP0C0C power, sleep, video/intel-hid keys)
//
// Pure F#; ZERO module-level mutable state, ZERO module-level reference arrays,
// ZERO BCL calls beyond arrays. Compiles identically under
// `dotnet fsi --define:HOST_TEST` and `rbtc --kernel`.
// ============================================================================

/// Result type local to AcpiPower (avoids BCL dependency clashes).
type PowerResult<'T> =
    | PowerOk of 'T
    | PowerErr of string

/// Maximum signed 64-bit integer (avoiding System.Int64.MaxValue BCL reference).
let private maxInt64 : int64 = 0x7FFFFFFFFFFFFFFFL

/// ACPI _BST state bit masks (matches services/power/battery.fs).
let bstDischargingFlag : int64 = 1L
let bstChargingFlag : int64 = 2L
let bstCriticalFlag : int64 = 4L

/// ACPI button/switch constants (matches drivers/input/acpi_buttons.fs and input.fs).
let inputKindKey : int = 1
let inputKindSwitch : int = 5
let swLidCode : int = 0
let keyConsumerPower : int = 0x0C30
let keyConsumerSleep : int = 0x0C32
let keyBrightnessUp : int = 0x0C6F
let keyBrightnessDown : int = 0x0C70

/// Explicit wake-source bitmask flags.
let wakePowerButton : uint32 = 1u <<< 0
let wakeLidOpen     : uint32 = 1u <<< 1
let wakeSleepButton : uint32 = 1u <<< 2
let wakeRtcAlarm    : uint32 = 1u <<< 3
let wakeAcAdapter   : uint32 = 1u <<< 4
let wakeKeyboard    : uint32 = 1u <<< 5
let wakeNetworkWol  : uint32 = 1u <<< 6
let wakeUsbDevice   : uint32 = 1u <<< 7

let defaultWakeMask : uint32 =
    wakePowerButton ||| wakeLidOpen ||| wakeSleepButton ||| wakeRtcAlarm

/// Laptop power profile.
type PowerProfile =
    | Performance
    | Balanced
    | PowerSaver
    | BatteryCritical

/// Cooling preference expressed to thermal/fan control.
type CoolingPolicy =
    | ActiveCoolingPreferred
    | PassiveCoolingPreferred
    | MaxCoolingForced

/// Combined AC adapter online state.
type SupplyMode =
    | AcOnline
    | OnBattery
    | SupplyUnknown

/// Battery capacity/rate unit (matches services/power/battery.fs _BIF/_BIX unit field).
type BatteryUnit =
    | MilliWattHours
    | MilliAmpHours

/// Battery charging/discharging classification (matches services/power/battery.fs).
type BatteryStatus =
    | BatUnknown
    | BatDischarging
    | BatCharging
    | BatFull
    | BatNotCharging

/// Hysteresis-aware battery threshold level.
type BatteryLevel =
    | LevelUnknown
    | LevelNormal
    | LevelLow
    | LevelCritical
    | LevelEmergency

/// Configurable response for lid/button/thermal actions.
type ButtonAction =
    | ActionIgnore
    | ActionDimOff
    | ActionSuspend
    | ActionShutdown

/// Reason recorded for a shutdown directive.
type ShutdownReason =
    | ShutdownUserPowerButton
    | ShutdownSleepButton
    | ShutdownLidClose
    | ShutdownThermalCritical
    | ShutdownThermalHot
    | ShutdownBatteryEmergency

/// ACPI source device class for raw Notify decoding.
type AcpiButtonDevice =
    | DevLid
    | DevPowerButton
    | DevSleepButton
    | DevVideoOutput
    | DevIntelHid

/// Wake source reported on exit from S3.
type WakeSource =
    | WakePowerButton
    | WakeLidOpen
    | WakeSleepButton
    | WakeRtcAlarm
    | WakeAcAdapter
    | WakeKeyboard
    | WakeNetworkWol
    | WakeUsbDevice
    | WakeUnknown

/// Suspend / resume lifecycle state.
type SystemSleepState =
    | S0Active
    | PreparingSuspend
    | S3Suspended
    | Resuming

/// Outcome of a synchronous drain hook invoked while PreparingSuspend.
type DrainHookResult =
    | DrainReady
    | DrainAbort of reasonCode: int

/// Per-profile policy targets.
type ProfileTarget =
    { BacklightPct: int
      Cooling: CoolingPolicy
      CpuPerfCapPct: int }

/// Hysteresis-aware battery threshold percentages.
type BatteryThresholds =
    { LowPct: int
      CriticalPct: int
      EmergencyPct: int
      HysteresisPct: int }

/// Button and lid policy configuration.
type ButtonPolicyConfig =
    { LidCloseOnBattery: ButtonAction
      LidCloseOnAc: ButtonAction
      LidCloseOnAcExternalDisplay: ButtonAction
      PowerButton: ButtonAction
      SleepButton: ButtonAction
      WakeOnLidOpen: bool }

/// Complete immutable policy configuration.
type PolicyConfig =
    { PerfTarget: ProfileTarget
      BalancedTarget: ProfileTarget
      PowerSaverTarget: ProfileTarget
      CriticalTarget: ProfileTarget
      DefaultAcProfile: PowerProfile
      DefaultBatteryProfile: PowerProfile
      AutoDimOnSourceSwitch: bool
      DimOffBacklightPct: int
      BatteryThresholds: BatteryThresholds
      Buttons: ButtonPolicyConfig
      WakeMask: uint32
      HotAction: ButtonAction
      CriticalAction: ButtonAction
      EmergencyBatteryAction: ButtonAction
      OverrideOnHot: bool
      OverrideOnFailClosed: bool
      BrightnessKeyStepPct: int }

/// Normalized battery reading (compatible with services/power/battery.fs _BIF/_BIX/_BST).
type BatterySample =
    { Present: bool
      Unit: BatteryUnit
      DesignCapacity: int64
      FullCapacity: int64
      CurrentCapacity: int64
      Rate: int64
      VoltageMv: int64
      StateFlags: int64 }

/// Snapshot of thermal zone state (compatible with services/power/acpi_thermal.fs).
type ThermalSnapshot =
    { TempDk: int option
      ActiveLevel: int
      PassiveActive: bool
      PassiveThrottlePct: int
      HotActive: bool
      CriticalActive: bool
      FailClosed: bool }

/// Computed thermal override severity ordered by precedence.
type ThermalSeverity =
    | ThermalNominal
    | ThermalActive of level: int
    | ThermalPassive of throttlePct: int
    | ThermalHot
    | ThermalCritical
    | ThermalSensorFailClosed

/// Input events processed by the policy engine.
type PowerEvent =
    | AcAdapterChanged of SupplyMode
    | BatteryUpdated of BatterySample
    | ThermalUpdated of ThermalSnapshot
    | LidChanged of closed: bool
    | PowerButtonPressed
    | SleepButtonPressed
    | ExternalDisplayChanged of connected: bool
    | BrightnessKeyDelta of deltaPct: int
    | UserProfileSelected of PowerProfile
    | SuspendPrepared
    | SuspendAborted of reasonCode: int
    | WakeTriggered of WakeSource
    | ResumeCompleted

/// Directives emitted by policy transitions.
type PowerDirective =
    | DirNone
    | DirSetBacklight of levelPct: int
    | DirDimDisplay of dimmed: bool * levelPct: int
    | DirSetCoolingPolicy of policy: CoolingPolicy * forcedByThermal: bool
    | DirSetCpuPerfCap of capPct: int
    | DirProfileChanged of prevProfile: PowerProfile * newProfile: PowerProfile
    | DirBatteryLevelChanged of prevLevel: BatteryLevel * newLevel: BatteryLevel
    | DirBeginSuspendDrain
    | DirEnterS3 of wakeMask: uint32
    | DirAbortSuspend of reasonCode: int
    | DirResumeHardware of source: WakeSource
    | DirWakeFiltered of source: WakeSource
    | DirInitiateShutdown of reason: ShutdownReason

/// Immutable runtime state of the ACPI laptop power policy manager.
type PowerState =
    { Config: PolicyConfig
      SleepState: SystemSleepState
      Supply: SupplyMode
      ExternalDisplay: bool
      LidClosed: bool
      DisplayDimmed: bool
      UserProfile: PowerProfile
      EffectiveProfile: PowerProfile
      BacklightPct: int
      SavedBacklightPct: int
      Cooling: CoolingPolicy
      ThermalOverrideActive: bool
      CpuPerfCapPct: int
      Battery: BatterySample option
      BatteryStatus: BatteryStatus
      BatteryPercent: int
      BatteryLevel: BatteryLevel
      TimeToEmptySec: int64 option
      TimeToFullSec: int64 option
      Thermal: ThermalSnapshot
      WakeMask: uint32
      LastWakeSource: WakeSource option
      LastSuspendAbortReason: int option
      PendingShutdown: ShutdownReason option
      SuspendCount: int
      ResumeCount: int
      AbortCount: int
      FilteredWakeCount: int }

// ============================================================================
// Pure scalar helpers
// ============================================================================

let clampInt (lo: int) (hi: int) (v: int) : int =
    if v < lo then lo
    elif v > hi then hi
    else v

let clampPercent (v: int) : int =
    clampInt 0 100 v

/// Overflow-safe floor(rem * factor / denom) for 0 <= rem < denom and factor > 0.
/// Never overflows signed int64, even when denom = Int64.MaxValue.
let private mulDivRemFloor (rem: int64) (factor: int64) (denom: int64) : int64 * int64 =
    let mutable q = 0L
    let mutable r = 0L
    let mutable bit = 1L <<< 62
    while bit > factor do
        bit <- bit >>> 1
    while bit > 0L do
        // Double (q, r) modulo denom without overflow.
        q <- q + q
        if r >= denom - r then
            q <- q + 1L
            r <- r - (denom - r)
        else
            r <- r + r
        // Conditionally add rem if this bit of factor is set.
        if (factor &&& bit) <> 0L then
            if r >= denom - rem then
                q <- q + 1L
                r <- r - (denom - rem)
            else
                r <- r + rem
        bit <- bit >>> 1
    q, r

/// Computes floor(numerator * factor / denom) safely in 64 bits.
/// Returns maxInt64 on overflow instead of wrapping negative.
let mulDivFloorSafe (numerator: int64) (factor: int64) (denom: int64) : int64 =
    if numerator <= 0L || factor <= 0L || denom <= 0L then 0L
    else
        let whole = numerator / denom
        let rem = numerator % denom
        let maxWhole = maxInt64 / factor
        if whole > maxWhole then
            maxInt64
        else
            let baseVal = whole * factor
            let extra, _ =
                if rem = 0L then 0L, 0L
                elif rem <= maxInt64 / factor then
                    let p = rem * factor
                    p / denom, p % denom
                else
                    mulDivRemFloor rem factor denom
            if baseVal > maxInt64 - extra then maxInt64
            else baseVal + extra

/// Computes rounded percentage (0..100) for 0 <= current, total > 0
/// with zero int64 overflow even for Int64.MaxValue inputs.
let safePercentRounded (current: int64) (total: int64) : int =
    if current < 0L || total <= 0L then -1
    elif current >= total then 100
    else
        let q, r =
            if current <= maxInt64 / 100L then
                let p = current * 100L
                p / total, p % total
            else
                mulDivRemFloor current 100L total
        // Overflow-safe check for r * 2 >= total (half-up rounding).
        let rounded =
            if r >= total - r && q < 100L then q + 1L
            else q
        clampPercent (int rounded)

/// Normalizes a raw 64-bit ACPI property value matching services/power/battery.fs.
let normalizeAcpiNumber (raw: int64) : int64 =
    if raw >= 0L && raw < 0xFFFFFFFFL then raw
    else -1L

/// Handles ECs that report a signed 16-bit current instead of magnitude.
let normalizeBatteryRate (unit: BatteryUnit) (rawRate: int64) : int64 =
    let r = normalizeAcpiNumber rawRate
    if r < 0L then -1L
    elif unit = MilliAmpHours && r <= 0xFFFFL && (r &&& 0x8000L) <> 0L then
        65536L - (r &&& 0xFFFFL)
    else
        r

// ============================================================================
// Default configuration and validation
// ============================================================================

let nominalThermalSnapshot : ThermalSnapshot =
    { TempDk = None
      ActiveLevel = -1
      PassiveActive = false
      PassiveThrottlePct = 0
      HotActive = false
      CriticalActive = false
      FailClosed = false }

let defaultPolicyConfig () : PolicyConfig =
    { PerfTarget =
        { BacklightPct = 90
          Cooling = ActiveCoolingPreferred
          CpuPerfCapPct = 100 }
      BalancedTarget =
        { BacklightPct = 65
          Cooling = ActiveCoolingPreferred
          CpuPerfCapPct = 85 }
      PowerSaverTarget =
        { BacklightPct = 40
          Cooling = PassiveCoolingPreferred
          CpuPerfCapPct = 60 }
      CriticalTarget =
        { BacklightPct = 20
          Cooling = PassiveCoolingPreferred
          CpuPerfCapPct = 35 }
      DefaultAcProfile = Balanced
      DefaultBatteryProfile = PowerSaver
      AutoDimOnSourceSwitch = true
      DimOffBacklightPct = 0
      BatteryThresholds =
        { LowPct = 20
          CriticalPct = 10
          EmergencyPct = 5
          HysteresisPct = 3 }
      Buttons =
        { LidCloseOnBattery = ActionSuspend
          LidCloseOnAc = ActionDimOff
          LidCloseOnAcExternalDisplay = ActionIgnore
          PowerButton = ActionShutdown
          SleepButton = ActionSuspend
          WakeOnLidOpen = true }
      WakeMask = defaultWakeMask
      HotAction = ActionSuspend
      CriticalAction = ActionShutdown
      EmergencyBatteryAction = ActionShutdown
      OverrideOnHot = true
      OverrideOnFailClosed = true
      BrightnessKeyStepPct = 10 }

let private validTarget (t: ProfileTarget) : bool =
    t.BacklightPct >= 0 && t.BacklightPct <= 100 &&
    t.CpuPerfCapPct >= 0 && t.CpuPerfCapPct <= 100

let validatePolicyConfig (cfg: PolicyConfig) : PowerResult<PolicyConfig> =
    let bt = cfg.BatteryThresholds
    if not (validTarget cfg.PerfTarget) then
        PowerErr "PerfTarget percentages must be within 0..100"
    elif not (validTarget cfg.BalancedTarget) then
        PowerErr "BalancedTarget percentages must be within 0..100"
    elif not (validTarget cfg.PowerSaverTarget) then
        PowerErr "PowerSaverTarget percentages must be within 0..100"
    elif not (validTarget cfg.CriticalTarget) then
        PowerErr "CriticalTarget percentages must be within 0..100"
    elif cfg.DimOffBacklightPct < 0 || cfg.DimOffBacklightPct > 100 then
        PowerErr "DimOffBacklightPct must be within 0..100"
    elif cfg.BrightnessKeyStepPct < 1 || cfg.BrightnessKeyStepPct > 100 then
        PowerErr "BrightnessKeyStepPct must be within 1..100"
    elif bt.EmergencyPct < 0 || bt.CriticalPct < 0 || bt.LowPct < 0 || bt.LowPct > 100 then
        PowerErr "battery thresholds must be within 0..100"
    elif not (bt.EmergencyPct < bt.CriticalPct && bt.CriticalPct < bt.LowPct) then
        PowerErr "battery thresholds must satisfy Emergency < Critical < Low"
    elif bt.HysteresisPct < 0 || bt.HysteresisPct > 50 then
        PowerErr "HysteresisPct must be within 0..50"
    else
        PowerOk cfg

let targetForProfile (cfg: PolicyConfig) (profile: PowerProfile) : ProfileTarget =
    match profile with
    | Performance -> cfg.PerfTarget
    | Balanced -> cfg.BalancedTarget
    | PowerSaver -> cfg.PowerSaverTarget
    | BatteryCritical -> cfg.CriticalTarget

// ============================================================================
// Wake-source mask helpers
// ============================================================================

let wakeSourceBit (src: WakeSource) : uint32 =
    match src with
    | WakePowerButton -> wakePowerButton
    | WakeLidOpen -> wakeLidOpen
    | WakeSleepButton -> wakeSleepButton
    | WakeRtcAlarm -> wakeRtcAlarm
    | WakeAcAdapter -> wakeAcAdapter
    | WakeKeyboard -> wakeKeyboard
    | WakeNetworkWol -> wakeNetworkWol
    | WakeUsbDevice -> wakeUsbDevice
    | WakeUnknown -> 0u

let isWakeAllowed (mask: uint32) (src: WakeSource) : bool =
    let bit = wakeSourceBit src
    bit <> 0u && (mask &&& bit) <> 0u

let setWakeMask (state: PowerState) (mask: uint32) : PowerState =
    { state with WakeMask = mask }

// ============================================================================
// Battery evaluation (matches services/power/battery.fs semantics)
// ============================================================================

let private isPercentOnly (s: BatterySample) : bool =
    s.FullCapacity = 100L && s.Rate < 0L && s.CurrentCapacity >= 0L && s.CurrentCapacity <= 100L

let private effectiveFullCapacity (s: BatterySample) : int64 =
    if isPercentOnly s then s.DesignCapacity
    elif s.FullCapacity > 0L then s.FullCapacity
    else s.DesignCapacity

let private effectiveCurrentCapacity (s: BatterySample) : int64 =
    if s.CurrentCapacity < 0L then -1L
    elif isPercentOnly s then
        if s.FullCapacity > 0L && s.DesignCapacity > 0L then
            mulDivFloorSafe s.CurrentCapacity s.DesignCapacity 100L
        else
            -1L
    elif s.FullCapacity > 0L && s.DesignCapacity > 0L && s.FullCapacity < s.DesignCapacity && s.CurrentCapacity > s.FullCapacity then
        s.FullCapacity
    else
        s.CurrentCapacity

let computeBatteryPercent (s: BatterySample) : int =
    if not s.Present then -1
    elif isPercentOnly s then clampPercent (int s.CurrentCapacity)
    else
        let total = effectiveFullCapacity s
        let now = effectiveCurrentCapacity s
        if now < 0L || total <= 0L then -1
        else safePercentRounded now total

let classifyBatteryStatus (s: BatterySample) (supply: SupplyMode) : BatteryStatus =
    if not s.Present || s.StateFlags < 0L then BatUnknown
    else
        let full = effectiveFullCapacity s
        let now = effectiveCurrentCapacity s
        let isFull = now > 0L && full > 0L && (now >= full || (s.DesignCapacity > 0L && now >= s.DesignCapacity))
        let rate = normalizeBatteryRate s.Unit s.Rate
        let supplied = supply = AcOnline
        if (s.StateFlags &&& bstDischargingFlag) <> 0L then
            if supplied && rate = 0L then BatNotCharging else BatDischarging
        elif (s.StateFlags &&& bstChargingFlag) <> 0L then
            if isFull && rate <= 0L then BatNotCharging else BatCharging
        elif s.StateFlags = 0L && isFull then
            BatFull
        else
            BatNotCharging

/// Overflow-safe time-to-empty in seconds. Returns None when unknown,
/// non-discharging, zero/invalid rate, or absent battery.
let computeTimeToEmptySec (s: BatterySample) (supply: SupplyMode) : int64 option =
    if not s.Present then None
    else
        let st = classifyBatteryStatus s supply
        let rate = normalizeBatteryRate s.Unit s.Rate
        let now = effectiveCurrentCapacity s
        if st <> BatDischarging then None
        elif now < 0L || rate <= 0L then None
        elif now = 0L then Some 0L
        else Some (mulDivFloorSafe now 3600L rate)

/// Overflow-safe time-to-full in seconds. Returns None when unknown,
/// non-charging, zero/invalid rate, unknown full capacity, or absent battery.
let computeTimeToFullSec (s: BatterySample) (supply: SupplyMode) : int64 option =
    if not s.Present then None
    else
        let st = classifyBatteryStatus s supply
        let rate = normalizeBatteryRate s.Unit s.Rate
        let full = effectiveFullCapacity s
        let now = effectiveCurrentCapacity s
        if st <> BatCharging then None
        elif full <= 0L || now < 0L || rate <= 0L then None
        elif now >= full then Some 0L
        else Some (mulDivFloorSafe (full - now) 3600L rate)

/// Evaluates battery capacity level with hysteresis on recovery.
/// Hardware _BST critical bit always escalates at least to LevelCritical.
let evaluateBatteryLevel
    (th: BatteryThresholds)
    (prevLevel: BatteryLevel)
    (percent: int)
    (criticalFlag: bool)
    : BatteryLevel =
    let exitThreshold (basePct: int) =
        let t = basePct + th.HysteresisPct
        if t > 100 then 100 else t

    if percent < 0 then
        if criticalFlag then LevelCritical
        else LevelUnknown
    else
        // Immediate downward escalation (no hysteresis when dropping).
        let rawLevel =
            if percent <= th.EmergencyPct then LevelEmergency
            elif criticalFlag || percent <= th.CriticalPct then LevelCritical
            elif percent <= th.LowPct then LevelLow
            else LevelNormal

        // Hysteresis applies only when recovering upward from a warning level.
        match prevLevel with
        | LevelEmergency ->
            if rawLevel = LevelEmergency || percent < exitThreshold th.EmergencyPct then
                LevelEmergency
            elif rawLevel = LevelCritical || criticalFlag || percent < exitThreshold th.CriticalPct then
                LevelCritical
            elif rawLevel = LevelLow || percent < exitThreshold th.LowPct then
                LevelLow
            else
                LevelNormal
        | LevelCritical ->
            if rawLevel = LevelEmergency then LevelEmergency
            elif rawLevel = LevelCritical || criticalFlag || percent < exitThreshold th.CriticalPct then
                LevelCritical
            elif rawLevel = LevelLow || percent < exitThreshold th.LowPct then
                LevelLow
            else
                LevelNormal
        | LevelLow ->
            if rawLevel = LevelEmergency then LevelEmergency
            elif rawLevel = LevelCritical || criticalFlag then LevelCritical
            elif rawLevel = LevelLow || percent < exitThreshold th.LowPct then
                LevelLow
            else
                LevelNormal
        | LevelNormal
        | LevelUnknown ->
            rawLevel

// ============================================================================
// Thermal override evaluation (matches services/power/acpi_thermal.fs semantics)
// ============================================================================

let aggregateZones (zones: AcpiThermal.ThermalZoneState option[]) : ThermalSnapshot =
    // Zone order is arbitrary: a cold device sampled after the CPU must not
    // clear its alarms. _AC0 is the strongest active cooling level.
    let mutable hottest = None
    let mutable active = -1
    let mutable passive = false
    let mutable throttle = 0
    let mutable hot = false
    let mutable critical = false
    let mutable fault = false
    for zone in zones do
        match zone with
        | None -> fault <- true
        | Some z ->
            match z.LastValidTempDk, hottest with
            | Some t, Some prev when t <= prev -> ()
            | Some _, _ -> hottest <- z.LastValidTempDk
            | _ -> ()
            if z.ActiveLevel >= 0 && (active < 0 || z.ActiveLevel < active) then active <- z.ActiveLevel
            passive <- passive || z.PassiveActive
            throttle <- max throttle z.PassiveThrottle
            hot <- hot || z.HotActive
            critical <- critical || z.CriticalActive
            fault <- fault || z.FailClosed
    { TempDk = hottest; ActiveLevel = active; PassiveActive = passive
      PassiveThrottlePct = throttle; HotActive = hot; CriticalActive = critical; FailClosed = fault }

let classifyThermalSeverity (t: ThermalSnapshot) : ThermalSeverity =
    if t.CriticalActive then ThermalCritical
    elif t.HotActive then ThermalHot
    elif t.FailClosed then ThermalSensorFailClosed
    elif t.PassiveActive then ThermalPassive (clampPercent t.PassiveThrottlePct)
    elif t.ActiveLevel >= 0 && t.ActiveLevel <= 3 then ThermalActive t.ActiveLevel
    else ThermalNominal

/// Applies thermal override precedence on top of a profile's cooling and CPU cap.
/// Critical (_CRT), Hot (_HOT), and FailClosed always force MaxCoolingForced.
/// Returns (cooling, cpuPerfCapPct, overrideActive).
let applyThermalOverride
    (cfg: PolicyConfig)
    (target: ProfileTarget)
    (thermal: ThermalSnapshot)
    : CoolingPolicy * int * bool =
    if thermal.CriticalActive then
        MaxCoolingForced, 0, true
    elif thermal.HotActive && cfg.OverrideOnHot then
        MaxCoolingForced, 0, true
    elif thermal.FailClosed && cfg.OverrideOnFailClosed then
        let cap = if target.CpuPerfCapPct < 35 then target.CpuPerfCapPct else 35
        MaxCoolingForced, cap, true
    elif thermal.PassiveActive then
        let throttle = clampPercent thermal.PassiveThrottlePct
        let thermalCap = 100 - throttle
        let cap = if thermalCap < target.CpuPerfCapPct then thermalCap else target.CpuPerfCapPct
        PassiveCoolingPreferred, cap, true
    else
        target.Cooling, target.CpuPerfCapPct, false

// ============================================================================
// Raw ACPI & input event decoding (matches drivers/input/acpi_buttons.fs)
// ============================================================================

/// Decodes a raw ACPI Notify event from button/lid/video/intel-hid devices.
let decodeAcpiNotify
    (cfg: PolicyConfig)
    (device: AcpiButtonDevice)
    (notifyCode: int)
    (value: int)
    : PowerEvent option =
    let step = clampInt 1 100 cfg.BrightnessKeyStepPct
    match device with
    | DevLid ->
        // _LID returns 0 when closed, non-zero when open (matches acpi_buttons.fs).
        if notifyCode = 0x80 && value >= 0 then
            Some (LidChanged (value = 0))
        else None
    | DevPowerButton ->
        if notifyCode = 0x80 then Some PowerButtonPressed
        else None
    | DevSleepButton ->
        if notifyCode = 0x80 then Some SleepButtonPressed
        else None
    | DevVideoOutput ->
        if notifyCode = 0x86 then Some (BrightnessKeyDelta step)
        elif notifyCode = 0x87 then Some (BrightnessKeyDelta (-step))
        else None
    | DevIntelHid ->
        // intel-hid HDEM keymap: 19 = brightness up, 20 = brightness down;
        // 16/17/18 are mute/volume and ignored by power policy.
        if notifyCode = 0xC0 then
            if value = 19 then Some (BrightnessKeyDelta step)
            elif value = 20 then Some (BrightnessKeyDelta (-step))
            else None
        else None

/// Decodes an input subsystem event (INPUT_SW / INPUT_KEY) into a PowerEvent.
let decodeInputEvent (cfg: PolicyConfig) (kind: int) (code: int) (value: int) : PowerEvent option =
    let step = clampInt 1 100 cfg.BrightnessKeyStepPct
    if kind = inputKindSwitch && code = swLidCode then
        Some (LidChanged (value <> 0))
    elif kind = inputKindKey && value = 1 then
        if code = keyConsumerPower then Some PowerButtonPressed
        elif code = keyConsumerSleep then Some SleepButtonPressed
        elif code = keyBrightnessUp then Some (BrightnessKeyDelta step)
        elif code = keyBrightnessDown then Some (BrightnessKeyDelta (-step))
        else None
    else None

// ============================================================================
// Directive buffer helper (zero BCL deps)
// ============================================================================

let private packDirectives (buf: PowerDirective[]) (count: int) : PowerDirective[] =
    if count <= 0 then
        let out = Array.zeroCreate 1
        out.[0] <- DirNone
        out
    else
        let out = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            out.[i] <- buf.[i]
            i <- i + 1
        out

// ============================================================================
// State initialization
// ============================================================================

let private computeEffectiveProfile
    (cfg: PolicyConfig)
    (supply: SupplyMode)
    (userProfile: PowerProfile)
    (batLevel: BatteryLevel)
    : PowerProfile =
    if supply = OnBattery && (batLevel = LevelCritical || batLevel = LevelEmergency) then
        BatteryCritical
    elif userProfile = BatteryCritical then
        if supply = AcOnline then cfg.DefaultAcProfile else cfg.DefaultBatteryProfile
    else
        userProfile

let createState (cfg: PolicyConfig) (initialSupply: SupplyMode) : PowerResult<PowerState> =
    match validatePolicyConfig cfg with
    | PowerErr e -> PowerErr e
    | PowerOk validCfg ->
        let initialProfile =
            match initialSupply with
            | AcOnline -> validCfg.DefaultAcProfile
            | OnBattery -> validCfg.DefaultBatteryProfile
            | SupplyUnknown -> validCfg.DefaultBatteryProfile
        let target = targetForProfile validCfg initialProfile
        let cooling, cpuCap, ov = applyThermalOverride validCfg target nominalThermalSnapshot
        PowerOk
            { Config = validCfg
              SleepState = S0Active
              Supply = initialSupply
              ExternalDisplay = false
              LidClosed = false
              DisplayDimmed = false
              UserProfile = initialProfile
              EffectiveProfile = initialProfile
              BacklightPct = target.BacklightPct
              SavedBacklightPct = target.BacklightPct
              Cooling = cooling
              ThermalOverrideActive = ov
              CpuPerfCapPct = cpuCap
              Battery = None
              BatteryStatus = BatUnknown
              BatteryPercent = -1
              BatteryLevel = LevelUnknown
              TimeToEmptySec = None
              TimeToFullSec = None
              Thermal = nominalThermalSnapshot
              WakeMask = validCfg.WakeMask
              LastWakeSource = None
              LastSuspendAbortReason = None
              PendingShutdown = None
              SuspendCount = 0
              ResumeCount = 0
              AbortCount = 0
              FilteredWakeCount = 0 }

// ============================================================================
// Internal action application helpers
// ============================================================================

let private selectLidCloseAction (cfg: PolicyConfig) (supply: SupplyMode) (externalDisplay: bool) : ButtonAction =
    match supply with
    | AcOnline ->
        if externalDisplay then cfg.Buttons.LidCloseOnAcExternalDisplay
        else cfg.Buttons.LidCloseOnAc
    | OnBattery
    | SupplyUnknown ->
        cfg.Buttons.LidCloseOnBattery

let private recomputeProfileAndTargets
    (state: PowerState)
    (nextSupply: SupplyMode)
    (nextUserProfile: PowerProfile)
    (nextBatLevel: BatteryLevel)
    (nextThermal: ThermalSnapshot)
    (applyBacklightTarget: bool)
    (buf: PowerDirective[])
    (countIn: int)
    : PowerProfile * int * int * CoolingPolicy * bool * int * int =
    let mutable count = countIn
    let nextEff = computeEffectiveProfile state.Config nextSupply nextUserProfile nextBatLevel
    if nextEff <> state.EffectiveProfile then
        buf.[count] <- DirProfileChanged (state.EffectiveProfile, nextEff)
        count <- count + 1

    let target = targetForProfile state.Config nextEff
    let nextCooling, nextCpuCap, nextOv = applyThermalOverride state.Config target nextThermal
    if nextCooling <> state.Cooling || nextOv <> state.ThermalOverrideActive then
        buf.[count] <- DirSetCoolingPolicy (nextCooling, nextOv)
        count <- count + 1
    if nextCpuCap <> state.CpuPerfCapPct then
        buf.[count] <- DirSetCpuPerfCap nextCpuCap
        count <- count + 1

    let mutable nextBl = state.BacklightPct
    let mutable nextSaved = state.SavedBacklightPct
    if applyBacklightTarget && state.SleepState = S0Active then
        if state.DisplayDimmed then
            nextSaved <- target.BacklightPct
        else
            if target.BacklightPct <> state.BacklightPct then
                nextBl <- target.BacklightPct
                nextSaved <- target.BacklightPct
                buf.[count] <- DirSetBacklight target.BacklightPct
                count <- count + 1

    nextEff, nextBl, nextSaved, nextCooling, nextOv, nextCpuCap, count

let private applyAction
    (state: PowerState)
    (action: ButtonAction)
    (shutdownReason: ShutdownReason)
    (buf: PowerDirective[])
    (countIn: int)
    : PowerState * int =
    let mutable count = countIn
    match action with
    | ActionIgnore ->
        state, count
    | ActionDimOff ->
        if state.SleepState <> S0Active then
            state, count
        elif state.DisplayDimmed then
            state, count
        else
            let dimLvl = state.Config.DimOffBacklightPct
            buf.[count] <- DirDimDisplay (true, dimLvl)
            count <- count + 1
            buf.[count] <- DirSetBacklight dimLvl
            count <- count + 1
            { state with
                DisplayDimmed = true
                SavedBacklightPct = state.BacklightPct
                BacklightPct = dimLvl }, count
    | ActionSuspend ->
        match state.SleepState with
        | S0Active ->
            buf.[count] <- DirBeginSuspendDrain
            count <- count + 1
            { state with
                SleepState = PreparingSuspend
                SavedBacklightPct = if state.DisplayDimmed then state.SavedBacklightPct else state.BacklightPct
                LastSuspendAbortReason = None }, count
        | PreparingSuspend
        | S3Suspended
        | Resuming ->
            state, count
    | ActionShutdown ->
        let mutable nextState = state
        if state.SleepState = PreparingSuspend then
            buf.[count] <- DirAbortSuspend -1
            count <- count + 1
            nextState <-
                { nextState with
                    SleepState = S0Active
                    AbortCount = nextState.AbortCount + 1
                    LastSuspendAbortReason = Some -1 }
        if nextState.PendingShutdown <> Some shutdownReason then
            buf.[count] <- DirInitiateShutdown shutdownReason
            count <- count + 1
            nextState <- { nextState with PendingShutdown = Some shutdownReason }
        nextState, count

// ============================================================================
// Explicit suspend/resume state machine transitions
// ============================================================================

/// Explicitly initiates S0Active -> PreparingSuspend. Rejects invalid states.
let requestSuspend (state: PowerState) : PowerResult<PowerState * PowerDirective[]> =
    match state.SleepState with
    | S0Active ->
        let next =
            { state with
                SleepState = PreparingSuspend
                SavedBacklightPct = if state.DisplayDimmed then state.SavedBacklightPct else state.BacklightPct
                LastSuspendAbortReason = None }
        PowerOk (next, [| DirBeginSuspendDrain |])
    | PreparingSuspend ->
        PowerErr "cannot begin suspend: already preparing suspend"
    | S3Suspended ->
        PowerErr "cannot begin suspend: already in S3 suspended state"
    | Resuming ->
        PowerErr "cannot begin suspend: currently resuming"

/// Executes a drain/abort hook while in PreparingSuspend.
/// DrainReady transitions PreparingSuspend -> S3Suspended.
/// DrainAbort code rolls back PreparingSuspend -> S0Active and restores backlight.
let completePrepareWithDrain
    (state: PowerState)
    (drainHook: PowerState -> DrainHookResult)
    : PowerResult<PowerState * PowerDirective[]> =
    match state.SleepState with
    | PreparingSuspend ->
        match drainHook state with
        | DrainReady ->
            let next =
                { state with
                    SleepState = S3Suspended
                    SuspendCount = state.SuspendCount + 1
                    LastSuspendAbortReason = None }
            PowerOk (next, [| DirEnterS3 state.WakeMask |])
        | DrainAbort reasonCode ->
            let buf = Array.zeroCreate 4
            let mutable c = 0
            buf.[c] <- DirAbortSuspend reasonCode
            c <- c + 1
            let restored = if state.DisplayDimmed then state.Config.DimOffBacklightPct else state.SavedBacklightPct
            if restored <> state.BacklightPct then
                buf.[c] <- DirSetBacklight restored
                c <- c + 1
            let next =
                { state with
                    SleepState = S0Active
                    BacklightPct = restored
                    AbortCount = state.AbortCount + 1
                    LastSuspendAbortReason = Some reasonCode }
            PowerOk (next, packDirectives buf c)
    | S0Active ->
        PowerErr "cannot complete suspend drain: system is in S0Active"
    | S3Suspended ->
        PowerErr "cannot complete suspend drain: already in S3Suspended"
    | Resuming ->
        PowerErr "cannot complete suspend drain: system is Resuming"

// ============================================================================
// Main policy step function
// ============================================================================

/// Processes one PowerEvent against the current immutable PowerState.
/// Rejects invalid suspend/resume transitions and illegal operations while
/// suspended with PowerErr.
let step (state: PowerState) (ev: PowerEvent) : PowerResult<PowerState * PowerDirective[]> =
    let buf = Array.zeroCreate 12
    let mutable c = 0

    match ev with
    | SuspendPrepared ->
        match state.SleepState with
        | PreparingSuspend ->
            let next =
                { state with
                    SleepState = S3Suspended
                    SuspendCount = state.SuspendCount + 1
                    LastSuspendAbortReason = None }
            PowerOk (next, [| DirEnterS3 state.WakeMask |])
        | _ ->
            PowerErr "SuspendPrepared invalid outside PreparingSuspend"

    | SuspendAborted reasonCode ->
        match state.SleepState with
        | PreparingSuspend ->
            buf.[c] <- DirAbortSuspend reasonCode
            c <- c + 1
            let restored = if state.DisplayDimmed then state.Config.DimOffBacklightPct else state.SavedBacklightPct
            if restored <> state.BacklightPct then
                buf.[c] <- DirSetBacklight restored
                c <- c + 1
            let next =
                { state with
                    SleepState = S0Active
                    BacklightPct = restored
                    AbortCount = state.AbortCount + 1
                    LastSuspendAbortReason = Some reasonCode }
            PowerOk (next, packDirectives buf c)
        | _ ->
            PowerErr "SuspendAborted invalid outside PreparingSuspend"

    | WakeTriggered source ->
        match state.SleepState with
        | S3Suspended ->
            if isWakeAllowed state.WakeMask source then
                let next =
                    { state with
                        SleepState = Resuming
                        LastWakeSource = Some source }
                PowerOk (next, [| DirResumeHardware source |])
            else
                let next =
                    { state with
                        FilteredWakeCount = state.FilteredWakeCount + 1 }
                PowerOk (next, [| DirWakeFiltered source |])
        | _ ->
            PowerErr "WakeTriggered invalid outside S3Suspended"

    | ResumeCompleted ->
        match state.SleepState with
        | Resuming ->
            let target = targetForProfile state.Config state.EffectiveProfile
            let nextCooling, nextCpuCap, nextOv = applyThermalOverride state.Config target state.Thermal
            // RTC, power and other non-lid wakes must not illuminate a
            // closed panel. Honor explicit docked/ignore policy on both sources.
            let lidAction = selectLidCloseAction state.Config state.Supply state.ExternalDisplay
            let nextDimmed = state.LidClosed && lidAction <> ActionIgnore
            let nextBl =
                if nextDimmed then state.Config.DimOffBacklightPct
                else state.SavedBacklightPct
            if state.DisplayDimmed <> nextDimmed then
                buf.[c] <- DirDimDisplay (nextDimmed, nextBl)
                c <- c + 1
            buf.[c] <- DirSetBacklight nextBl
            c <- c + 1
            if nextCooling <> state.Cooling || nextOv <> state.ThermalOverrideActive then
                buf.[c] <- DirSetCoolingPolicy (nextCooling, nextOv)
                c <- c + 1
            if nextCpuCap <> state.CpuPerfCapPct then
                buf.[c] <- DirSetCpuPerfCap nextCpuCap
                c <- c + 1
            let next =
                { state with
                    SleepState = S0Active
                    DisplayDimmed = nextDimmed
                    BacklightPct = nextBl
                    Cooling = nextCooling
                    ThermalOverrideActive = nextOv
                    CpuPerfCapPct = nextCpuCap
                    ResumeCount = state.ResumeCount + 1 }
            PowerOk (next, packDirectives buf c)
        | _ ->
            PowerErr "ResumeCompleted invalid outside Resuming"

    | AcAdapterChanged nextSupply ->
        let nextUser =
            match nextSupply with
            | AcOnline -> state.Config.DefaultAcProfile
            | OnBattery -> state.Config.DefaultBatteryProfile
            | SupplyUnknown -> state.UserProfile
        let nextBatStatus =
            match state.Battery with
            | Some s -> classifyBatteryStatus s nextSupply
            | None -> BatUnknown
        let nextTte =
            match state.Battery with
            | Some s -> computeTimeToEmptySec s nextSupply
            | None -> None
        let nextTtf =
            match state.Battery with
            | Some s -> computeTimeToFullSec s nextSupply
            | None -> None
        let applyBl = state.Config.AutoDimOnSourceSwitch
        let nextEff, nextBl, nextSaved, nextCooling, nextOv, nextCpuCap, c2 =
            recomputeProfileAndTargets state nextSupply nextUser state.BatteryLevel state.Thermal applyBl buf c
        c <- c2
        let next0 =
            { state with
                Supply = nextSupply
                UserProfile = nextUser
                EffectiveProfile = nextEff
                BacklightPct = nextBl
                SavedBacklightPct = nextSaved
                Cooling = nextCooling
                ThermalOverrideActive = nextOv
                CpuPerfCapPct = nextCpuCap
                BatteryStatus = nextBatStatus
                TimeToEmptySec = nextTte
                TimeToFullSec = nextTtf }
        // If battery is already emergency and AC just disconnected while active, enforce action.
        if nextSupply = OnBattery && state.BatteryLevel = LevelEmergency && state.SleepState = S0Active then
            let next1, c3 = applyAction next0 state.Config.EmergencyBatteryAction ShutdownBatteryEmergency buf c
            c <- c3
            PowerOk (next1, packDirectives buf c)
        else
            PowerOk (next0, packDirectives buf c)

    | BatteryUpdated sample ->
        let pct = computeBatteryPercent sample
        let st = classifyBatteryStatus sample state.Supply
        let tte = computeTimeToEmptySec sample state.Supply
        let ttf = computeTimeToFullSec sample state.Supply
        let critFlag = sample.StateFlags >= 0L && (sample.StateFlags &&& bstCriticalFlag) <> 0L
        let nextLevel =
            if not sample.Present then LevelUnknown
            else evaluateBatteryLevel state.Config.BatteryThresholds state.BatteryLevel pct critFlag
        if nextLevel <> state.BatteryLevel then
            buf.[c] <- DirBatteryLevelChanged (state.BatteryLevel, nextLevel)
            c <- c + 1
        // Ordinary _BST updates must not undo a manual brightness adjustment.
        let applyBl =
            state.Config.AutoDimOnSourceSwitch &&
            computeEffectiveProfile state.Config state.Supply state.UserProfile nextLevel <> state.EffectiveProfile
        let nextEff, nextBl, nextSaved, nextCooling, nextOv, nextCpuCap, c2 =
            recomputeProfileAndTargets state state.Supply state.UserProfile nextLevel state.Thermal applyBl buf c
        c <- c2
        let next0 =
            { state with
                Battery = Some sample
                BatteryStatus = st
                BatteryPercent = pct
                BatteryLevel = nextLevel
                TimeToEmptySec = tte
                TimeToFullSec = ttf
                EffectiveProfile = nextEff
                BacklightPct = nextBl
                SavedBacklightPct = nextSaved
                Cooling = nextCooling
                ThermalOverrideActive = nextOv
                CpuPerfCapPct = nextCpuCap }
        // Emergency battery action fires only on battery (AC plug-in protects against shutdown).
        if nextLevel = LevelEmergency && state.Supply = OnBattery && state.SleepState = S0Active then
            let next1, c3 = applyAction next0 state.Config.EmergencyBatteryAction ShutdownBatteryEmergency buf c
            c <- c3
            PowerOk (next1, packDirectives buf c)
        else
            PowerOk (next0, packDirectives buf c)

    | ThermalUpdated thermal ->
        let target = targetForProfile state.Config state.EffectiveProfile
        let nextCooling, nextCpuCap, nextOv = applyThermalOverride state.Config target thermal
        if nextCooling <> state.Cooling || nextOv <> state.ThermalOverrideActive then
            buf.[c] <- DirSetCoolingPolicy (nextCooling, nextOv)
            c <- c + 1
        if nextCpuCap <> state.CpuPerfCapPct then
            buf.[c] <- DirSetCpuPerfCap nextCpuCap
            c <- c + 1
        let next0 =
            { state with
                Thermal = thermal
                Cooling = nextCooling
                ThermalOverrideActive = nextOv
                CpuPerfCapPct = nextCpuCap }
        // Thermal override escalation: _CRT takes precedence over _HOT and user profile.
        if thermal.CriticalActive && not state.Thermal.CriticalActive then
            let next1, c2 = applyAction next0 state.Config.CriticalAction ShutdownThermalCritical buf c
            c <- c2
            PowerOk (next1, packDirectives buf c)
        elif thermal.HotActive && not state.Thermal.HotActive && state.Config.OverrideOnHot then
            let next1, c2 = applyAction next0 state.Config.HotAction ShutdownThermalHot buf c
            c <- c2
            PowerOk (next1, packDirectives buf c)
        else
            PowerOk (next0, packDirectives buf c)

    | LidChanged closed ->
        let next0 = { state with LidClosed = closed }
        if closed then
            if state.SleepState = S0Active then
                let action = selectLidCloseAction state.Config state.Supply state.ExternalDisplay
                let next1, c2 = applyAction next0 action ShutdownLidClose buf c
                c <- c2
                PowerOk (next1, packDirectives buf c)
            else
                PowerOk (next0, packDirectives buf c)
        else
            // Lid opened.
            match state.SleepState with
            | S3Suspended ->
                if state.Config.Buttons.WakeOnLidOpen && isWakeAllowed state.WakeMask WakeLidOpen then
                    let next1 =
                        { next0 with
                            SleepState = Resuming
                            LastWakeSource = Some WakeLidOpen }
                    PowerOk (next1, [| DirResumeHardware WakeLidOpen |])
                elif state.Config.Buttons.WakeOnLidOpen then
                    let next1 =
                        { next0 with
                            FilteredWakeCount = next0.FilteredWakeCount + 1 }
                    PowerOk (next1, [| DirWakeFiltered WakeLidOpen |])
                else
                    PowerOk (next0, [| DirNone |])
            | S0Active ->
                if state.DisplayDimmed then
                    let restored = state.SavedBacklightPct
                    buf.[c] <- DirDimDisplay (false, restored)
                    c <- c + 1
                    buf.[c] <- DirSetBacklight restored
                    c <- c + 1
                    let next1 =
                        { next0 with
                            DisplayDimmed = false
                            BacklightPct = restored }
                    PowerOk (next1, packDirectives buf c)
                else
                    PowerOk (next0, [| DirNone |])
            | PreparingSuspend
            | Resuming ->
                PowerOk (next0, [| DirNone |])

    | PowerButtonPressed ->
        match state.SleepState with
        | S3Suspended ->
            if isWakeAllowed state.WakeMask WakePowerButton then
                let next =
                    { state with
                        SleepState = Resuming
                        LastWakeSource = Some WakePowerButton }
                PowerOk (next, [| DirResumeHardware WakePowerButton |])
            else
                let next =
                    { state with
                        FilteredWakeCount = state.FilteredWakeCount + 1 }
                PowerOk (next, [| DirWakeFiltered WakePowerButton |])
        | S0Active ->
            let next, c2 = applyAction state state.Config.Buttons.PowerButton ShutdownUserPowerButton buf c
            c <- c2
            PowerOk (next, packDirectives buf c)
        | PreparingSuspend
        | Resuming ->
            if state.Config.Buttons.PowerButton = ActionShutdown then
                let next, c2 = applyAction state ActionShutdown ShutdownUserPowerButton buf c
                c <- c2
                PowerOk (next, packDirectives buf c)
            else
                PowerOk (state, [| DirNone |])

    | SleepButtonPressed ->
        match state.SleepState with
        | S3Suspended ->
            if isWakeAllowed state.WakeMask WakeSleepButton then
                let next =
                    { state with
                        SleepState = Resuming
                        LastWakeSource = Some WakeSleepButton }
                PowerOk (next, [| DirResumeHardware WakeSleepButton |])
            else
                let next =
                    { state with
                        FilteredWakeCount = state.FilteredWakeCount + 1 }
                PowerOk (next, [| DirWakeFiltered WakeSleepButton |])
        | S0Active ->
            let next, c2 = applyAction state state.Config.Buttons.SleepButton ShutdownSleepButton buf c
            c <- c2
            PowerOk (next, packDirectives buf c)
        | PreparingSuspend
        | Resuming ->
            PowerOk (state, [| DirNone |])

    | ExternalDisplayChanged connected ->
        let next = { state with ExternalDisplay = connected }
        // If lid is already closed on AC and external display is disconnected, apply LidCloseOnAc.
        if connected && state.DisplayDimmed && state.LidClosed && state.Supply = AcOnline &&
           state.Config.Buttons.LidCloseOnAcExternalDisplay = ActionIgnore && state.SleepState = S0Active then
            let restored = state.SavedBacklightPct
            buf.[c] <- DirDimDisplay (false, restored)
            c <- c + 1
            buf.[c] <- DirSetBacklight restored
            c <- c + 1
            PowerOk ({ next with DisplayDimmed = false; BacklightPct = restored }, packDirectives buf c)
        elif (not connected) && state.LidClosed && state.Supply = AcOnline && state.SleepState = S0Active then
            let action = selectLidCloseAction state.Config state.Supply false
            let next1, c2 = applyAction next action ShutdownLidClose buf c
            c <- c2
            PowerOk (next1, packDirectives buf c)
        else
            PowerOk (next, [| DirNone |])

    | BrightnessKeyDelta deltaPct ->
        match state.SleepState with
        | S0Active ->
            if state.DisplayDimmed then
                // Do not wake a dimmed/lid-closed panel via brightness hotkey; preserve SavedBacklightPct.
                let nextSaved = clampPercent (state.SavedBacklightPct + deltaPct)
                PowerOk ({ state with SavedBacklightPct = nextSaved }, [| DirNone |])
            else
                let nextBl = clampPercent (state.BacklightPct + deltaPct)
                if nextBl <> state.BacklightPct then
                    buf.[c] <- DirSetBacklight nextBl
                    c <- c + 1
                PowerOk ({ state with BacklightPct = nextBl; SavedBacklightPct = nextBl }, packDirectives buf c)
        | _ ->
            PowerErr "BrightnessKeyDelta invalid while system is not S0Active"

    | UserProfileSelected profile ->
        match state.SleepState with
        | S0Active ->
            let applyBl = true
            let nextEff, nextBl, nextSaved, nextCooling, nextOv, nextCpuCap, c2 =
                recomputeProfileAndTargets state state.Supply profile state.BatteryLevel state.Thermal applyBl buf c
            c <- c2
            let next =
                { state with
                    UserProfile = profile
                    EffectiveProfile = nextEff
                    BacklightPct = nextBl
                    SavedBacklightPct = nextSaved
                    Cooling = nextCooling
                    ThermalOverrideActive = nextOv
                    CpuPerfCapPct = nextCpuCap }
            PowerOk (next, packDirectives buf c)
        | _ ->
            PowerErr "UserProfileSelected invalid while system is not S0Active"
