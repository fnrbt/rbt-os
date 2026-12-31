#load "../services/power/acpi_thermal.fs"
#load "../services/power/backlight.fs"
#load "../services/power/acpi_power.fs"

open AcpiThermal
open AcpiBacklight
open AcpiPower

let mutable passed = 0
let mutable failed = 0

let assertEq (name: string) expected actual =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL [%s]: expected %A, got %A" name expected actual

let assertTrue (name: string) cond =
    assertEq name true cond

let assertFalse (name: string) cond =
    assertEq name false cond

let unwrapPower name res =
    match res with
    | PowerOk v -> v
    | PowerErr e ->
        failed <- failed + 1
        failwithf "FAIL [%s]: unexpected PowerErr: %s" name e

let isPowerErr res =
    match res with
    | PowerErr _ -> true
    | PowerOk _ -> false

let hasDir pred (dirs: PowerDirective[]) =
    dirs |> Array.exists pred

let cfg = defaultPolicyConfig ()

let mkBattery present unit design full now rate stateFlags : BatterySample =
    { Present = present
      Unit = unit
      DesignCapacity = design
      FullCapacity = full
      CurrentCapacity = now
      Rate = rate
      VoltageMv = 11400L
      StateFlags = stateFlags }

let stepOk name st ev =
    unwrapPower name (step st ev)

// ============================================================================
// 1. Policy config validation
// ============================================================================
assertTrue "default config valid" (not (isPowerErr (validatePolicyConfig cfg)))
assertTrue "default createState AC ok" (not (isPowerErr (createState cfg AcOnline)))
assertTrue "reject PerfTarget Backlight > 100" (isPowerErr (validatePolicyConfig { cfg with PerfTarget = { cfg.PerfTarget with BacklightPct = 101 } }))
assertTrue "reject PerfTarget CpuPerfCap < 0" (isPowerErr (validatePolicyConfig { cfg with PerfTarget = { cfg.PerfTarget with CpuPerfCapPct = -1 } }))
assertTrue "reject unordered battery thresholds" (isPowerErr (validatePolicyConfig { cfg with BatteryThresholds = { LowPct = 15; CriticalPct = 15; EmergencyPct = 5; HysteresisPct = 2 } }))
assertTrue "reject Emergency >= Critical" (isPowerErr (validatePolicyConfig { cfg with BatteryThresholds = { LowPct = 20; CriticalPct = 5; EmergencyPct = 10; HysteresisPct = 2 } }))
assertTrue "reject negative hysteresis" (isPowerErr (validatePolicyConfig { cfg with BatteryThresholds = { LowPct = 20; CriticalPct = 10; EmergencyPct = 5; HysteresisPct = -1 } }))
assertTrue "reject DimOffBacklightPct > 100" (isPowerErr (validatePolicyConfig { cfg with DimOffBacklightPct = 120 }))
assertTrue "reject BrightnessKeyStepPct = 0" (isPowerErr (validatePolicyConfig { cfg with BrightnessKeyStepPct = 0 }))

// ============================================================================
// 2. AC / Battery switching, profiles, auto-dimming, and cooling preference
// ============================================================================
let s0 = unwrapPower "s0" (createState cfg AcOnline)
assertEq "initial AC sleep state" S0Active s0.SleepState
assertEq "initial AC profile" Balanced s0.EffectiveProfile
assertEq "initial AC backlight" 65 s0.BacklightPct
assertEq "initial AC cooling" ActiveCoolingPreferred s0.Cooling
assertEq "initial AC cpu cap" 85 s0.CpuPerfCapPct

// Select Performance on AC
let sPerf, dPerf = stepOk "select perf" s0 (UserProfileSelected Performance)
assertEq "perf profile active" Performance sPerf.EffectiveProfile
assertEq "perf backlight 90" 90 sPerf.BacklightPct
assertEq "perf cpu cap 100" 100 sPerf.CpuPerfCapPct
assertTrue "perf emitted backlight 90" (hasDir (function DirSetBacklight 90 -> true | _ -> false) dPerf)
assertTrue "perf emitted profile change" (hasDir (function DirProfileChanged (Balanced, Performance) -> true | _ -> false) dPerf)

// Unplug AC -> switches to PowerSaver, auto-dims backlight to 40, cooling PassiveCoolingPreferred
let sBat, dBat = stepOk "unplug ac" sPerf (AcAdapterChanged OnBattery)
assertEq "battery supply" OnBattery sBat.Supply
assertEq "battery profile" PowerSaver sBat.EffectiveProfile
assertEq "battery auto-dim backlight" 40 sBat.BacklightPct
assertEq "battery cooling passive" PassiveCoolingPreferred sBat.Cooling
assertEq "battery cpu cap" 60 sBat.CpuPerfCapPct
assertTrue "emitted auto-dim backlight 40" (hasDir (function DirSetBacklight 40 -> true | _ -> false) dBat)
assertTrue "emitted passive cooling" (hasDir (function DirSetCoolingPolicy (PassiveCoolingPreferred, false) -> true | _ -> false) dBat)

// Plug AC back in -> returns to Balanced, backlight 65, active cooling
let sAc2, dAc2 = stepOk "plug ac" sBat (AcAdapterChanged AcOnline)
assertEq "ac2 supply" AcOnline sAc2.Supply
assertEq "ac2 profile" Balanced sAc2.EffectiveProfile
assertEq "ac2 backlight 65" 65 sAc2.BacklightPct
assertEq "ac2 cooling active" ActiveCoolingPreferred sAc2.Cooling
assertTrue "emitted backlight 65" (hasDir (function DirSetBacklight 65 -> true | _ -> false) dAc2)

// AutoDimOnSourceSwitch = false preserves current brightness across AC/Battery switch
let cfgNoAutoDim = { cfg with AutoDimOnSourceSwitch = false }
let sNoDim0 = unwrapPower "noDim0" (createState cfgNoAutoDim AcOnline)
let sNoDim1, dNoDim1 = stepOk "noDim unplug" sNoDim0 (AcAdapterChanged OnBattery)
assertEq "no auto-dim keeps backlight 65" 65 sNoDim1.BacklightPct
assertEq "no auto-dim switches cooling" PassiveCoolingPreferred sNoDim1.Cooling
assertFalse "no backlight directive when auto-dim off" (hasDir (function DirSetBacklight _ -> true | _ -> false) dNoDim1)

// Brightness keys clamp within 0..100
let sBrUp, _ = stepOk "br up" sNoDim0 (BrightnessKeyDelta 50)
assertEq "brightness clamped to 100" 100 sBrUp.BacklightPct
let sBrDn, _ = stepOk "br dn" sBrUp (BrightnessKeyDelta -200)
assertEq "brightness clamped to 0" 0 sBrDn.BacklightPct

// ============================================================================
// 3. Overflow-safe battery time-to-empty / time-to-full & zero-rate handling
// ============================================================================
// Normal discharging: 45000 mWh at 15000 mW -> 3 hours = 10800 s
let bDisch = mkBattery true MilliWattHours 50000L 45000L 45000L 15000L bstDischargingFlag
assertEq "percent 100%" 100 (computeBatteryPercent bDisch)
assertEq "status discharging" BatDischarging (classifyBatteryStatus bDisch OnBattery)
assertEq "tte 10800s" (Some 10800L) (computeTimeToEmptySec bDisch OnBattery)
assertEq "ttf None while discharging" None (computeTimeToFullSec bDisch OnBattery)

// Normal charging: 20000 / 50000 mWh at 10000 mW -> deficit 30000 -> 3 hours = 10800 s
let bChg = mkBattery true MilliWattHours 50000L 50000L 20000L 10000L bstChargingFlag
assertEq "percent 40%" 40 (computeBatteryPercent bChg)
assertEq "status charging" BatCharging (classifyBatteryStatus bChg AcOnline)
assertEq "ttf 10800s" (Some 10800L) (computeTimeToFullSec bChg AcOnline)
assertEq "tte None while charging" None (computeTimeToEmptySec bChg AcOnline)

// Zero-rate handling
let bZeroDischAc = mkBattery true MilliWattHours 50000L 50000L 40000L 0L bstDischargingFlag
assertEq "discharging flag + zero rate on AC -> NotCharging" BatNotCharging (classifyBatteryStatus bZeroDischAc AcOnline)
assertEq "zero rate on AC tte None" None (computeTimeToEmptySec bZeroDischAc AcOnline)
let bZeroDischBat = mkBattery true MilliWattHours 50000L 50000L 40000L 0L bstDischargingFlag
assertEq "zero rate on battery tte None" None (computeTimeToEmptySec bZeroDischBat OnBattery)
let bZeroChg = mkBattery true MilliWattHours 50000L 50000L 20000L 0L bstChargingFlag
assertEq "zero rate charging ttf None" None (computeTimeToFullSec bZeroChg AcOnline)

// Unknown / absent battery / percentage-only battery
let bAbsent = mkBattery false MilliWattHours 50000L 50000L 20000L 10000L bstDischargingFlag
assertEq "absent percent -1" -1 (computeBatteryPercent bAbsent)
assertEq "absent tte None" None (computeTimeToEmptySec bAbsent OnBattery)
assertEq "absent ttf None" None (computeTimeToFullSec bAbsent AcOnline)

let bPctOnly = mkBattery true MilliAmpHours 0L 100L 55L -1L bstDischargingFlag
assertEq "pct-only returns 55%" 55 (computeBatteryPercent bPctOnly)
assertEq "pct-only unknown rate tte None" None (computeTimeToEmptySec bPctOnly OnBattery)

// Signed 16-bit EC current normalization (matches services/power/battery.fs quirk)
assertEq "signed 16-bit EC current -1000 mA" 1000L (normalizeBatteryRate MilliAmpHours 64536L)
assertEq "mWh rate untouched" 64536L (normalizeBatteryRate MilliWattHours 64536L)
assertEq "large legitimate mA rate untouched" 0x18000L (normalizeBatteryRate MilliAmpHours 0x18000L)
assertEq "0xFFFFFFFF unknown normalized" -1L (normalizeAcpiNumber 0xFFFFFFFFL)

// Overflow-safety stress tests for int64 arithmetic near Int64.MaxValue
let hugeMax = 0x7FFFFFFFFFFFFFFFL
assertEq "safePercentRounded huge half" 50 (safePercentRounded (hugeMax / 2L) hugeMax)
assertEq "safePercentRounded huge full" 100 (safePercentRounded hugeMax hugeMax)
assertEq "safePercentRounded huge almost full" 100 (safePercentRounded (hugeMax - 1L) hugeMax)
assertEq "safePercentRounded huge 0" 0 (safePercentRounded 0L hugeMax)
assertEq "safePercentRounded huge 1%" 1 (safePercentRounded (hugeMax / 100L) hugeMax)

// mulDivFloorSafe overflow saturation instead of wrapping negative
assertEq "mulDivFloorSafe saturates on overflow" hugeMax (mulDivFloorSafe hugeMax 3600L 1L)
assertEq "mulDivFloorSafe huge exact 1h = 3600s" 3600L (mulDivFloorSafe hugeMax 3600L hugeMax)
// hugeMax is odd, so floor((hugeMax / 2) * 3600 / hugeMax) = 1799, and (+1) = 1800
assertEq "mulDivFloorSafe huge floor half hour = 1799s" 1799L (mulDivFloorSafe (hugeMax / 2L) 3600L hugeMax)
assertEq "mulDivFloorSafe huge ceil half hour = 1800s" 1800L (mulDivFloorSafe (hugeMax / 2L + 1L) 3600L hugeMax)
assertEq "mulDivFloorSafe zero denom returns 0" 0L (mulDivFloorSafe 1000L 3600L 0L)

// Huge battery reading produces valid non-negative saturated TTE/TTF
let bHuge = mkBattery true MilliWattHours hugeMax hugeMax hugeMax 1L bstDischargingFlag
assertEq "huge battery tte saturates positive" (Some hugeMax) (computeTimeToEmptySec bHuge OnBattery)
// Rate >= 0xFFFFFFFF is rejected as ACPI unknown sentinel
let bRateUnknown = mkBattery true MilliWattHours hugeMax hugeMax hugeMax (hugeMax / 2L) bstDischargingFlag
assertEq "huge rate >= 0xFFFFFFFF rejected as unknown" None (computeTimeToEmptySec bRateUnknown OnBattery)
// Valid max-range 32-bit rate with huge capacity computes exact overflow-free result
let bHugeValidRate = mkBattery true MilliWattHours hugeMax hugeMax hugeMax 0x80000000L bstDischargingFlag
let expectedHugeTte = (hugeMax / 0x80000000L) * 3600L + ((hugeMax % 0x80000000L) * 3600L) / 0x80000000L
assertEq "huge capacity valid rate exact tte" (Some expectedHugeTte) (computeTimeToEmptySec bHugeValidRate OnBattery)

// ============================================================================
// 4. Low / Critical / Emergency battery hysteresis & AC protection
// ============================================================================
let th = cfg.BatteryThresholds // Low=20, Crit=10, Emerg=5, Hyst=3

// Drop 25 -> 20 -> 22 (stays Low) -> 23 (recovers Normal)
assertEq "25% -> Normal" LevelNormal (evaluateBatteryLevel th LevelNormal 25 false)
assertEq "20% -> Low" LevelLow (evaluateBatteryLevel th LevelNormal 20 false)
assertEq "22% holds Low (hyst 3)" LevelLow (evaluateBatteryLevel th LevelLow 22 false)
assertEq "23% exits Low -> Normal" LevelNormal (evaluateBatteryLevel th LevelLow 23 false)

// Drop directly from Normal to 10% (Critical), hold at 12%, exit to Low at 13%
assertEq "10% -> Critical" LevelCritical (evaluateBatteryLevel th LevelNormal 10 false)
assertEq "12% holds Critical" LevelCritical (evaluateBatteryLevel th LevelCritical 12 false)
assertEq "13% exits Critical -> Low" LevelLow (evaluateBatteryLevel th LevelCritical 13 false)

// Drop to 5% (Emergency), hold at 7%, jump straight to 15% -> Low (exits Emerg & Crit)
assertEq "5% -> Emergency" LevelEmergency (evaluateBatteryLevel th LevelLow 5 false)
assertEq "7% holds Emergency" LevelEmergency (evaluateBatteryLevel th LevelEmergency 7 false)
assertEq "15% exits Emergency -> Low" LevelLow (evaluateBatteryLevel th LevelEmergency 15 false)

// Hardware critical flag escalates even when percentage is high
assertEq "crit flag escalates 80% -> Critical" LevelCritical (evaluateBatteryLevel th LevelNormal 80 true)
assertEq "crit flag + unknown % -> Critical" LevelCritical (evaluateBatteryLevel th LevelUnknown -1 true)

// End-to-end battery escalation on battery triggers BatteryCritical profile & emergency shutdown
let sb0 = unwrapPower "sb0" (createState cfg OnBattery)
let sbLow, dbLow = stepOk "bat 18%" sb0 (BatteryUpdated (mkBattery true MilliWattHours 10000L 10000L 1800L 2000L bstDischargingFlag))
assertEq "sbLow level" LevelLow sbLow.BatteryLevel
assertEq "sbLow still PowerSaver" PowerSaver sbLow.EffectiveProfile
assertTrue "sbLow emitted level change" (hasDir (function DirBatteryLevelChanged (LevelUnknown, LevelLow) -> true | _ -> false) dbLow)

let manual, _ = stepOk "manual brightness" sbLow (BrightnessKeyDelta 15)
let polled, pollDirs = stepOk "ordinary discharge" manual (BatteryUpdated (mkBattery true MilliWattHours 10000L 10000L 1700L 1900L bstDischargingFlag))
assertEq "ordinary discharge preserves manual brightness" 55 polled.BacklightPct
assertFalse "no spurious brightness write" (hasDir (function DirSetBacklight _ -> true | _ -> false) pollDirs)

let sbCrit, dbCrit = stepOk "bat 9%" sbLow (BatteryUpdated (mkBattery true MilliWattHours 10000L 10000L 900L 2000L bstDischargingFlag))
assertEq "sbCrit level" LevelCritical sbCrit.BatteryLevel
assertEq "sbCrit escalates to BatteryCritical" BatteryCritical sbCrit.EffectiveProfile
assertEq "sbCrit backlight 20" 20 sbCrit.BacklightPct
assertEq "sbCrit no shutdown yet" None sbCrit.PendingShutdown
assertTrue "sbCrit profile changed" (hasDir (function DirProfileChanged (PowerSaver, BatteryCritical) -> true | _ -> false) dbCrit)

let sbEm, dbEm = stepOk "bat 4%" sbCrit (BatteryUpdated (mkBattery true MilliWattHours 10000L 10000L 400L 2000L bstDischargingFlag))
assertEq "sbEm level" LevelEmergency sbEm.BatteryLevel
assertEq "sbEm initiates emergency shutdown" (Some ShutdownBatteryEmergency) sbEm.PendingShutdown
assertTrue "sbEm emitted shutdown directive" (hasDir (function DirInitiateShutdown ShutdownBatteryEmergency -> true | _ -> false) dbEm)

// On AC, even 2% battery keeps hysteresis LevelEmergency WITHOUT initiating shutdown
let sbAc0 = unwrapPower "sbAc0" (createState cfg AcOnline)
let sbAcEm, dbAcEm = stepOk "bat 2% on AC" sbAc0 (BatteryUpdated (mkBattery true MilliWattHours 10000L 10000L 200L 2000L bstChargingFlag))
assertEq "on AC level is Emergency" LevelEmergency sbAcEm.BatteryLevel
assertEq "on AC NO emergency shutdown" None sbAcEm.PendingShutdown
assertFalse "on AC no shutdown directive" (hasDir (function DirInitiateShutdown _ -> true | _ -> false) dbAcEm)

// Unplugging AC while already at Emergency immediately triggers shutdown
let sbUnplugEm, dbUnplugEm = stepOk "unplug at emergency" sbAcEm (AcAdapterChanged OnBattery)
assertEq "unplug at emergency shuts down" (Some ShutdownBatteryEmergency) sbUnplugEm.PendingShutdown
assertTrue "unplug at emergency directive" (hasDir (function DirInitiateShutdown ShutdownBatteryEmergency -> true | _ -> false) dbUnplugEm)

// ============================================================================
// 5. Lid close/open & power/sleep button policies (docked vs battery)
// ============================================================================
// On AC without external display: lid close -> DimOff, lid open -> restore brightness
let sl0 = unwrapPower "sl0" (createState cfg AcOnline)
let slClosedAc, dlClosedAc = stepOk "lid close AC" sl0 (LidChanged true)
assertTrue "lid closed flag" slClosedAc.LidClosed
assertTrue "display dimmed on AC lid close" slClosedAc.DisplayDimmed
assertEq "backlight 0 when dimmed" 0 slClosedAc.BacklightPct
assertEq "saved backlight 65" 65 slClosedAc.SavedBacklightPct
assertEq "stays S0Active on AC lid close" S0Active slClosedAc.SleepState
assertTrue "emitted DirDimDisplay true" (hasDir (function DirDimDisplay (true, 0) -> true | _ -> false) dlClosedAc)

// Brightness key while lid-closed dimmed does NOT light panel up, updates SavedBacklightPct
let slKeyDim, dlKeyDim = stepOk "key while dimmed" slClosedAc (BrightnessKeyDelta 15)
assertEq "panel stays off while dimmed" 0 slKeyDim.BacklightPct
assertEq "saved backlight adjusted to 80" 80 slKeyDim.SavedBacklightPct
assertFalse "no DirSetBacklight while dimmed" (hasDir (function DirSetBacklight _ -> true | _ -> false) dlKeyDim)

let slOpenAc, dlOpenAc = stepOk "lid open AC" slKeyDim (LidChanged false)
assertFalse "lid open flag" slOpenAc.LidClosed
assertFalse "display un-dimmed" slOpenAc.DisplayDimmed
assertEq "restored adjusted backlight 80" 80 slOpenAc.BacklightPct
assertTrue "emitted DirDimDisplay false" (hasDir (function DirDimDisplay (false, 80) -> true | _ -> false) dlOpenAc)

// On AC WITH external display: lid close -> Ignore (docked clamshell mode)
let slExt0, _ = stepOk "ext display connect" sl0 (ExternalDisplayChanged true)
let slExtClosed, dlExtClosed = stepOk "lid close docked" slExt0 (LidChanged true)
assertTrue "docked lid closed" slExtClosed.LidClosed
assertFalse "docked NOT dimmed" slExtClosed.DisplayDimmed
assertEq "docked keeps backlight 65" 65 slExtClosed.BacklightPct
assertEq "docked stays S0Active" S0Active slExtClosed.SleepState
assertEq "docked emits DirNone" [| DirNone |] dlExtClosed

// Disconnecting external display while lid closed on AC triggers LidCloseOnAc (DimOff)
let slExtDisc, _ = stepOk "ext disconnect while lid closed" slExtClosed (ExternalDisplayChanged false)
assertTrue "dimmed after ext disconnect" slExtDisc.DisplayDimmed
assertEq "backlight 0 after ext disconnect" 0 slExtDisc.BacklightPct

// Reconnecting external display while lid closed on AC un-dims clamshell mode
let slExtReconn, _ = stepOk "ext reconnect while lid closed" slExtDisc (ExternalDisplayChanged true)
assertFalse "un-dimmed after ext reconnect" slExtReconn.DisplayDimmed
assertEq "backlight restored after ext reconnect" 65 slExtReconn.BacklightPct

// On Battery: lid close -> Suspend (enters PreparingSuspend)
let slBat0 = unwrapPower "slBat0" (createState cfg OnBattery)
let slBatClosed, dlBatClosed = stepOk "lid close battery" slBat0 (LidChanged true)
assertEq "battery lid close enters PreparingSuspend" PreparingSuspend slBatClosed.SleepState
assertTrue "emitted DirBeginSuspendDrain" (hasDir (function DirBeginSuspendDrain -> true | _ -> false) dlBatClosed)

// Power button & Sleep button configurable actions (Ignore, DimOff, Suspend, Shutdown)
let p0 = unwrapPower "p0" (createState cfg AcOnline)
let pPow, dPow = stepOk "power btn default shutdown" p0 PowerButtonPressed
assertEq "power btn initiates shutdown" (Some ShutdownUserPowerButton) pPow.PendingShutdown
assertTrue "power btn directive" (hasDir (function DirInitiateShutdown ShutdownUserPowerButton -> true | _ -> false) dPow)

let pSlp, dSlp = stepOk "sleep btn default suspend" p0 SleepButtonPressed
assertEq "sleep btn enters PreparingSuspend" PreparingSuspend pSlp.SleepState
assertTrue "sleep btn directive" (hasDir (function DirBeginSuspendDrain -> true | _ -> false) dSlp)

let cfgCustomBtns =
    { cfg with
        Buttons =
            { cfg.Buttons with
                PowerButton = ActionSuspend
                SleepButton = ActionDimOff
                LidCloseOnBattery = ActionIgnore } }
let pc0 = unwrapPower "pc0" (createState cfgCustomBtns OnBattery)
let pcLid, _ = stepOk "custom lid ignore" pc0 (LidChanged true)
assertEq "custom lid ignored" S0Active pcLid.SleepState
let pcSlp, _ = stepOk "custom sleep dimoff" pcLid SleepButtonPressed
assertTrue "custom sleep dims display" pcSlp.DisplayDimmed
let pcPow, _ = stepOk "custom power suspend" pc0 PowerButtonPressed
assertEq "custom power suspends" PreparingSuspend pcPow.SleepState

// Raw ACPI & input decoding matches drivers/input/acpi_buttons.fs
assertEq "decode lid _LID=0 -> closed" (Some (LidChanged true)) (decodeAcpiNotify cfg DevLid 0x80 0)
assertEq "decode lid _LID=1 -> open" (Some (LidChanged false)) (decodeAcpiNotify cfg DevLid 0x80 1)
assertEq "decode power notify" (Some PowerButtonPressed) (decodeAcpiNotify cfg DevPowerButton 0x80 0)
assertEq "decode sleep notify" (Some SleepButtonPressed) (decodeAcpiNotify cfg DevSleepButton 0x80 0)
assertEq "decode video 0x86 up" (Some (BrightnessKeyDelta 10)) (decodeAcpiNotify cfg DevVideoOutput 0x86 0)
assertEq "decode video 0x87 down" (Some (BrightnessKeyDelta -10)) (decodeAcpiNotify cfg DevVideoOutput 0x87 0)
assertEq "decode intel-hid 19 up" (Some (BrightnessKeyDelta 10)) (decodeAcpiNotify cfg DevIntelHid 0xC0 19)
assertEq "decode intel-hid 20 down" (Some (BrightnessKeyDelta -10)) (decodeAcpiNotify cfg DevIntelHid 0xC0 20)
assertEq "decode intel-hid 16 mute ignored" None (decodeAcpiNotify cfg DevIntelHid 0xC0 16)
assertEq "decode INPUT_SW lid closed" (Some (LidChanged true)) (decodeInputEvent cfg inputKindSwitch swLidCode 1)
assertEq "decode INPUT_KEY power press" (Some PowerButtonPressed) (decodeInputEvent cfg inputKindKey keyConsumerPower 1)
assertEq "decode INPUT_KEY power release ignored" None (decodeInputEvent cfg inputKindKey keyConsumerPower 0)

// ============================================================================
// 6. Thermal override precedence (_CRT / _HOT / FailClosed / _PSV)
// ============================================================================
let t0 = unwrapPower "t0" (createState cfg AcOnline)
let tPerf, _ = stepOk "user perf before thermal" t0 (UserProfileSelected Performance)
assertEq "before thermal cooling Active" ActiveCoolingPreferred tPerf.Cooling
assertEq "before thermal cpu cap 100" 100 tPerf.CpuPerfCapPct

// Passive trip caps CPU & overrides cooling preference
let tPsvSnap = { nominalThermalSnapshot with PassiveActive = true; PassiveThrottlePct = 40; ActiveLevel = 1 }
let tPsv, dPsv = stepOk "passive override" tPerf (ThermalUpdated tPsvSnap)
assertTrue "passive override active" tPsv.ThermalOverrideActive
assertEq "passive cooling forced" PassiveCoolingPreferred tPsv.Cooling
assertEq "passive cpu cap 60" 60 tPsv.CpuPerfCapPct
assertTrue "passive cooling directive" (hasDir (function DirSetCoolingPolicy (PassiveCoolingPreferred, true) -> true | _ -> false) dPsv)

// FailClosed overrides Performance -> MaxCoolingForced + cap <= 35
let tFailSnap = { nominalThermalSnapshot with FailClosed = true; ActiveLevel = 0; PassiveActive = true; PassiveThrottlePct = 100 }
let tFail, _ = stepOk "fail-closed override" tPerf (ThermalUpdated tFailSnap)
assertTrue "fail-closed override active" tFail.ThermalOverrideActive
assertEq "fail-closed forces max cooling" MaxCoolingForced tFail.Cooling
assertEq "fail-closed caps cpu at 35" 35 tFail.CpuPerfCapPct
assertEq "severity fail-closed" ThermalSensorFailClosed (classifyThermalSeverity tFailSnap)

// _HOT always overrides user Performance profile (even if user re-selects Performance!)
let tHotSnap = { nominalThermalSnapshot with HotActive = true; ActiveLevel = 0 }
let tHot, dHot = stepOk "hot override" tPerf (ThermalUpdated tHotSnap)
assertTrue "hot override active" tHot.ThermalOverrideActive
assertEq "hot forces max cooling" MaxCoolingForced tHot.Cooling
assertEq "hot caps cpu at 0" 0 tHot.CpuPerfCapPct
assertEq "hot triggers suspend (default HotAction)" PreparingSuspend tHot.SleepState
assertTrue "hot emitted begin suspend drain" (hasDir (function DirBeginSuspendDrain -> true | _ -> false) dHot)

// Trying to switch to Performance while _HOT in S0 does NOT undo thermal override
let tHotS0 = unwrapPower "tHotS0" (createState { cfg with HotAction = ActionIgnore } AcOnline)
let tHotS0b, _ = stepOk "hot s0b" tHotS0 (ThermalUpdated tHotSnap)
let tHotRePerf, _ = stepOk "re-select perf under hot" tHotS0b (UserProfileSelected Performance)
assertEq "hot still forces max cooling after user profile change" MaxCoolingForced tHotRePerf.Cooling
assertEq "hot still caps cpu 0 after user profile change" 0 tHotRePerf.CpuPerfCapPct
assertTrue "hot override still true" tHotRePerf.ThermalOverrideActive

// _CRT during PreparingSuspend aborts suspend and initiates critical thermal shutdown
let tCrtSnap = { nominalThermalSnapshot with CriticalActive = true; HotActive = true; ActiveLevel = 0 }
let tCrt, dCrt = stepOk "crt aborts suspend & shuts down" tHot (ThermalUpdated tCrtSnap)
assertEq "crt severity highest" ThermalCritical (classifyThermalSeverity tCrtSnap)
assertEq "crt aborted suspend to S0" S0Active tCrt.SleepState
assertEq "crt abort count incremented" 1 tCrt.AbortCount
assertEq "crt forces max cooling" MaxCoolingForced tCrt.Cooling
assertEq "crt pending shutdown" (Some ShutdownThermalCritical) tCrt.PendingShutdown
assertTrue "crt emitted abort suspend" (hasDir (function DirAbortSuspend -1 -> true | _ -> false) dCrt)
assertTrue "crt emitted critical shutdown" (hasDir (function DirInitiateShutdown ShutdownThermalCritical -> true | _ -> false) dCrt)

// Clearing thermal conditions restores Performance target cleanly
let tClear, _ = stepOk "thermal clears" tHotRePerf (ThermalUpdated nominalThermalSnapshot)
assertFalse "thermal override cleared" tClear.ThermalOverrideActive
assertEq "cooling restored to Active" ActiveCoolingPreferred tClear.Cooling
assertEq "cpu cap restored to 100" 100 tClear.CpuPerfCapPct

// ============================================================================
// 7. Suspend/Resume lifecycle, drain/abort hooks, invalid transitions, wake mask
// ============================================================================
let lc0 = unwrapPower "lc0" (createState cfg AcOnline)
let lcCustom, _ = stepOk "set backlight 75" lc0 (BrightnessKeyDelta 10)
assertEq "pre-suspend backlight 75" 75 lcCustom.BacklightPct

// S0Active -> PreparingSuspend
let lcPrep, dPrep = unwrapPower "req suspend" (requestSuspend lcCustom)
assertEq "state PreparingSuspend" PreparingSuspend lcPrep.SleepState
assertEq "saved backlight 75" 75 lcPrep.SavedBacklightPct
assertEq "dir begin drain" [| DirBeginSuspendDrain |] dPrep

// PreparingSuspend -> S3Suspended via DrainReady hook
let lcS3, dS3 = unwrapPower "drain ready" (completePrepareWithDrain lcPrep (fun _ -> DrainReady))
assertEq "state S3Suspended" S3Suspended lcS3.SleepState
assertEq "suspend count 1" 1 lcS3.SuspendCount
assertEq "dir enter S3 with wake mask" [| DirEnterS3 defaultWakeMask |] dS3

let lidPrep, _ = stepOk "close lid on battery" manual (LidChanged true)
let lidSleep, _ = stepOk "lid prepared" lidPrep SuspendPrepared
let timedWake, _ = stepOk "RTC wake with closed lid" lidSleep (WakeTriggered WakeRtcAlarm)
let timedResume, _ = stepOk "timed resume" timedWake ResumeCompleted
assertTrue "RTC wake keeps closed panel dimmed on battery" timedResume.DisplayDimmed
assertEq "RTC wake does not light a closed panel" 0 timedResume.BacklightPct
let reopened, _ = stepOk "open after RTC wake" timedResume (LidChanged false)
assertEq "open restores original manual level" 55 reopened.BacklightPct

// Wake-source filtering: WOL and USB are NOT in defaultWakeMask
let lcFiltWol, dFiltWol = stepOk "filtered WOL" lcS3 (WakeTriggered WakeNetworkWol)
assertEq "WOL filtered stays S3" S3Suspended lcFiltWol.SleepState
assertEq "WOL filtered count 1" 1 lcFiltWol.FilteredWakeCount
assertEq "WOL filtered directive" [| DirWakeFiltered WakeNetworkWol |] dFiltWol

let lcFiltUnk, dFiltUnk = stepOk "filtered Unknown" lcFiltWol (WakeTriggered WakeUnknown)
assertEq "Unknown filtered stays S3" S3Suspended lcFiltUnk.SleepState
assertEq "Unknown filtered count 2" 2 lcFiltUnk.FilteredWakeCount
assertEq "Unknown filtered directive" [| DirWakeFiltered WakeUnknown |] dFiltUnk

// Enable WakeNetworkWol explicitly -> now allowed
let lcMaskWol = setWakeMask lcFiltUnk (defaultWakeMask ||| wakeNetworkWol)
assertTrue "WOL now allowed" (isWakeAllowed lcMaskWol.WakeMask WakeNetworkWol)
let lcResuming, dWake = stepOk "wake WOL allowed" lcMaskWol (WakeTriggered WakeNetworkWol)
assertEq "state Resuming" Resuming lcResuming.SleepState
assertEq "last wake WOL" (Some WakeNetworkWol) lcResuming.LastWakeSource
assertEq "dir resume hardware" [| DirResumeHardware WakeNetworkWol |] dWake

// Resuming -> S0Active restores saved backlight 75
let lcDone, dDone = stepOk "resume complete" lcResuming ResumeCompleted
assertEq "state S0Active after resume" S0Active lcDone.SleepState
assertEq "resume count 1" 1 lcDone.ResumeCount
assertEq "backlight restored 75" 75 lcDone.BacklightPct
assertTrue "emitted restore backlight 75" (hasDir (function DirSetBacklight 75 -> true | _ -> false) dDone)

// Suspend abort via drain hook restores S0Active and increments AbortCount
let lcPrep2, _ = unwrapPower "prep2" (requestSuspend lcDone)
let lcAbort, dAbort = unwrapPower "drain abort" (completePrepareWithDrain lcPrep2 (fun _ -> DrainAbort 42))
assertEq "abort returns S0Active" S0Active lcAbort.SleepState
assertEq "abort count 1" 1 lcAbort.AbortCount
assertEq "abort reason 42" (Some 42) lcAbort.LastSuspendAbortReason
assertEq "abort keeps suspend count 1" 1 lcAbort.SuspendCount
assertEq "abort directive" [| DirAbortSuspend 42 |] dAbort

// Event-driven SuspendPrepared / SuspendAborted paths
let lcPrep3, _ = unwrapPower "prep3" (requestSuspend lcAbort)
let lcAbortEv, _ = stepOk "abort event" lcPrep3 (SuspendAborted 7)
assertEq "abort event returns S0Active" S0Active lcAbortEv.SleepState
assertEq "abort event reason 7" (Some 7) lcAbortEv.LastSuspendAbortReason
let lcPrep4, _ = unwrapPower "prep4" (requestSuspend lcAbortEv)
let lcS3Ev, _ = stepOk "prepared event" lcPrep4 SuspendPrepared
assertEq "prepared event enters S3" S3Suspended lcS3Ev.SleepState
assertEq "suspend count now 2" 2 lcS3Ev.SuspendCount

// Lid open wakes S3 when WakeOnLidOpen and wakeLidOpen bit set
let lcWakeLid, _ = stepOk "lid open wakes S3" lcS3Ev (LidChanged false)
assertEq "lid open triggers Resuming" Resuming lcWakeLid.SleepState
assertEq "lid open recorded as wake source" (Some WakeLidOpen) lcWakeLid.LastWakeSource

// Lid open does NOT wake S3 when wakeLidOpen bit is cleared
let lcNoLidWake = setWakeMask lcS3Ev (defaultWakeMask &&& (~~~wakeLidOpen))
let lcLidFiltered, dLidFilt = stepOk "lid open filtered" lcNoLidWake (LidChanged false)
assertEq "lid open filtered stays S3" S3Suspended lcLidFiltered.SleepState
assertEq "lid filtered directive" [| DirWakeFiltered WakeLidOpen |] dLidFilt

// Invalid transition rejections
assertTrue "reject SuspendPrepared in S0" (isPowerErr (step lc0 SuspendPrepared))
assertTrue "reject SuspendAborted in S0" (isPowerErr (step lc0 (SuspendAborted 1)))
assertTrue "reject WakeTriggered in S0" (isPowerErr (step lc0 (WakeTriggered WakePowerButton)))
assertTrue "reject ResumeCompleted in S0" (isPowerErr (step lc0 ResumeCompleted))
assertTrue "reject double requestSuspend" (isPowerErr (requestSuspend lcPrep))
assertTrue "reject completePrepareWithDrain in S0" (isPowerErr (completePrepareWithDrain lc0 (fun _ -> DrainReady)))
assertTrue "reject WakeTriggered in PreparingSuspend" (isPowerErr (step lcPrep (WakeTriggered WakePowerButton)))
assertTrue "reject ResumeCompleted in PreparingSuspend" (isPowerErr (step lcPrep ResumeCompleted))
assertTrue "reject SuspendPrepared in S3" (isPowerErr (step lcS3 SuspendPrepared))
assertTrue "reject SuspendAborted in S3" (isPowerErr (step lcS3 (SuspendAborted 1)))
assertTrue "reject ResumeCompleted in S3" (isPowerErr (step lcS3 ResumeCompleted))
assertTrue "reject requestSuspend in S3" (isPowerErr (requestSuspend lcS3))
assertTrue "reject UserProfileSelected in S3" (isPowerErr (step lcS3 (UserProfileSelected Performance)))
assertTrue "reject BrightnessKeyDelta in S3" (isPowerErr (step lcS3 (BrightnessKeyDelta 5)))
assertTrue "reject WakeTriggered in Resuming" (isPowerErr (step lcResuming (WakeTriggered WakePowerButton)))
assertTrue "reject SuspendPrepared in Resuming" (isPowerErr (step lcResuming SuspendPrepared))
assertTrue "reject requestSuspend in Resuming" (isPowerErr (requestSuspend lcResuming))

// ============================================================================
// 8. Integration sanity check with AcpiThermal & Backlight modules
// ============================================================================
let tzCfg : ThermalZoneConfig =
    { Name = "TZ00"
      CriticalDk = Some 3732
      HotDk = Some 3632
      PassiveDk = Some 3532
      ActiveDk = [| Some 3482; Some 3402; Some 3332; Some 3232 |]
      Tc1 = 2
      Tc2 = 1
      TspDs = defaultTspDs
      HysteresisDk = defaultHysteresisDk
      MaxConsecutiveFaults = 3 }
let tz0 =
    match createZone tzCfg with
    | ThermalOk z -> z
    | ThermalErr e -> failwithf "unexpected thermal err: %s" e
let tzHot, _ = evaluateSample tz0 3650L
let tzCold, _ = evaluateSample tz0 3100L
let multi = aggregateZones [|Some tzHot; Some tzCold|]
assertEq "cold zone cannot clear hot warning" ThermalHot (classifyThermalSeverity multi)
assertEq "zone aggregation independent of order" multi (aggregateZones [|Some tzCold; Some tzHot|])
let fault1, _ = evaluateSample tzCold -1L
let fault2, _ = evaluateSample fault1 -1L
let fault3, _ = evaluateSample fault2 -1L
assertEq "faulted zone forces cooling alongside healthy zone" ThermalSensorFailClosed
    (classifyThermalSeverity (aggregateZones [|Some fault3; Some tzCold|]))
let snapFromThermal : ThermalSnapshot =
    { TempDk = tzHot.LastValidTempDk
      ActiveLevel = tzHot.ActiveLevel
      PassiveActive = tzHot.PassiveActive
      PassiveThrottlePct = tzHot.PassiveThrottle
      HotActive = tzHot.HotActive
      CriticalActive = tzHot.CriticalActive
      FailClosed = tzHot.FailClosed }
let int0 = unwrapPower "int0" (createState cfg AcOnline)
let int1, _ = stepOk "thermal bridge _HOT" int0 (ThermalUpdated snapFromThermal)
assertTrue "bridged _HOT activates override" int1.ThermalOverrideActive
assertEq "bridged _HOT requests suspend" PreparingSuspend int1.SleepState

let blTable =
    match parseBcl [| 70; 35; 0; 25; 50; 75; 100 |] with
    | BlOk t -> t
    | BlErr e -> failwithf "unexpected bcl err: %s" e
let blPwm =
    match createPwmConfig 1000 50 Quadratic with
    | BlOk p -> p
    | BlErr e -> failwithf "unexpected pwm err: %s" e
let blInit = AcpiBacklight.createState blTable blPwm AcPower
let blSwitched, blLevel =
    match setBrightness fullCap blInit int1.SavedBacklightPct with
    | BlOk r -> r
    | BlErr e -> failwithf "unexpected setBrightness err: %s" e
assertEq "bridged backlight snaps 65 -> 75" 75 blLevel
assertEq "bridged backlight state matches" 75 blSwitched.CurrentLevel

printfn "ACPI power policy tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
