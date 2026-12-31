#load "../services/power/acpi_thermal.fs"
#load "../services/power/backlight.fs"

open AcpiThermal
open AcpiBacklight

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

let unwrapThermal name res =
    match res with
    | ThermalOk v -> v
    | ThermalErr e ->
        failed <- failed + 1
        failwithf "FAIL [%s]: unexpected ThermalErr: %s" name e

let unwrapBl name res =
    match res with
    | BlOk v -> v
    | BlErr e ->
        failed <- failed + 1
        failwithf "FAIL [%s]: unexpected BlErr: %s" name e

let isThermalErr res =
    match res with
    | ThermalErr _ -> true
    | ThermalOk _ -> false

let isBlErr res =
    match res with
    | BlErr _ -> true
    | BlOk _ -> false

// ============================================================================
// ACPI Thermal Zone behavioral tests
// ============================================================================

// 1. Decikelvin conversions and strict sanity bounds
assertEq "dK 2732 -> 0 mC" (ThermalOk 0) (decikelvinToMilliCelsius 2732)
assertEq "dK 2732 -> 0 C" (ThermalOk 0) (decikelvinToCelsius 2732)
assertEq "dK 3002 -> 27000 mC" (ThermalOk 27000) (decikelvinToMilliCelsius 3002)
assertEq "dK 3732 -> 100 C" (ThermalOk 100) (decikelvinToCelsius 3732)
assertEq "dK 2632 -> -10 C" (ThermalOk -10) (decikelvinToCelsius 2632)
assertEq "dK 2632 -> -10000 mC" (ThermalOk -10000) (decikelvinToMilliCelsius 2632)

assertEq "0 mC -> 2732 dK" (ThermalOk 2732) (milliCelsiusToDecikelvin 0)
assertEq "25050 mC rounds -> 2983 dK" (ThermalOk 2983) (milliCelsiusToDecikelvin 25050)
assertEq "-1050 mC rounds -> 2721 dK" (ThermalOk 2721) (milliCelsiusToDecikelvin -1050)
assertEq "85 C -> 3582 dK" (ThermalOk 3582) (celsiusToDecikelvin 85)
assertEq "-40 C -> 2332 dK" (ThermalOk 2332) (celsiusToDecikelvin -40)

// Reject invalid/out-of-range raw readings
assertTrue "reject raw 0" (isThermalErr (parseDecikelvin 0L))
assertTrue "reject raw 0xFFFFFFFF" (isThermalErr (parseDecikelvin 0xFFFFFFFFL))
assertTrue "reject raw -1" (isThermalErr (parseDecikelvin -1L))
assertTrue "reject raw 1999" (isThermalErr (parseDecikelvin 1999L))
assertTrue "reject raw 4501" (isThermalErr (parseDecikelvin 4501L))
assertEq "accept boundary 2000" (ThermalOk 2000) (parseDecikelvin 2000L)
assertEq "accept boundary 4500" (ThermalOk 4500) (parseDecikelvin 4500L)
assertTrue "reject conversion below min" (isThermalErr (decikelvinToCelsius 1500))
assertTrue "reject conversion above max" (isThermalErr (decikelvinToMilliCelsius 5000))
assertTrue "reject C below min" (isThermalErr (celsiusToDecikelvin -100))
assertTrue "reject C above max" (isThermalErr (celsiusToDecikelvin 200))

// 2. Thermal zone config validation
let baseCfg : ThermalZoneConfig =
    { Name = "TZ00"
      CriticalDk = Some 3732   // 100 C
      HotDk = Some 3632        // 90 C
      PassiveDk = Some 3532    // 80 C
      ActiveDk = [| Some 3482; Some 3402; Some 3332; Some 3232 |] // 75, 67, 60, 50 C
      Tc1 = 2
      Tc2 = 1
      TspDs = defaultTspDs
      HysteresisDk = defaultHysteresisDk // 30 dK = 3 C
      MaxConsecutiveFaults = 3 }

assertTrue "reject wrong ActiveDk length" (isThermalErr (createZone { baseCfg with ActiveDk = [| Some 3400 |] }))
assertTrue "reject negative hysteresis" (isThermalErr (createZone { baseCfg with HysteresisDk = -1 }))
assertTrue "reject zero max faults" (isThermalErr (createZone { baseCfg with MaxConsecutiveFaults = 0 }))
assertTrue "reject negative Tc1" (isThermalErr (createZone { baseCfg with Tc1 = -1 }))
assertTrue "reject negative Tc2" (isThermalErr (createZone { baseCfg with Tc2 = -1 }))
assertTrue "reject zero TspDs" (isThermalErr (createZone { baseCfg with TspDs = 0 }))
assertTrue "reject out-of-range _CRT" (isThermalErr (createZone { baseCfg with CriticalDk = Some 5000 }))
assertTrue "reject _CRT < _HOT" (isThermalErr (createZone { baseCfg with CriticalDk = Some 3600; HotDk = Some 3650 }))
assertTrue "reject ascending _AC" (isThermalErr (createZone { baseCfg with ActiveDk = [| Some 3200; Some 3300; Some 3400; Some 3500 |] }))

// Defensive cloning of ActiveDk array
let mutableCfgActive = [| Some 3482; Some 3402; Some 3332; Some 3232 |]
let clonedZone = unwrapThermal "clone" (createZone { baseCfg with ActiveDk = mutableCfgActive })
mutableCfgActive.[0] <- Some 4400
assertEq "ActiveDk cloned defensively" (Some 3482) clonedZone.Config.ActiveDk.[0]

// 3. Rising/falling hysteresis across _AC0.._AC3
let z0 = unwrapThermal "z0" (createZone baseCfg)

// Cool ambient (40 C = 3132 dK)
let z1, ev1 = evaluateSample z0 3132L
assertEq "cool stays off" -1 z1.ActiveLevel
assertEq "cool event None" ThermalNone (primaryEvent ev1)

// Rise to _AC3 (50 C = 3232 dK)
let z2, ev2 = evaluateSample z1 3232L
assertEq "hit _AC3" 3 z2.ActiveLevel
assertEq "event _AC3" [| ActiveCoolingChanged (-1, 3) |] ev2

// Drop 2 C inside 3 C hysteresis band (48 C = 3212 dK > 3202 dK) -> stays at level 3
let z3, ev3 = evaluateSample z2 3212L
assertEq "hysteresis holds _AC3" 3 z3.ActiveLevel
assertEq "hysteresis emits None" [| ThermalNone |] ev3

// Drop to exactly _AC3 - hyst (47 C = 3202 dK) -> turns off
let z4, ev4 = evaluateSample z3 3202L
assertEq "clears _AC3 at hyst boundary" -1 z4.ActiveLevel
assertEq "event _AC3 off" [| ActiveCoolingChanged (3, -1) |] ev4

// Direct jump to _AC1 (68 C = 3412 dK)
let z5, ev5 = evaluateSample z4 3412L
assertEq "jump directly to _AC1" 1 z5.ActiveLevel
assertEq "event jump -1->1" [| ActiveCoolingChanged (-1, 1) |] ev5

// Drop inside _AC1 hysteresis (65 C = 3382 dK > 3402 - 30 = 3372) -> stays at 1
let z6, _ = evaluateSample z5 3382L
assertEq "hysteresis holds _AC1" 1 z6.ActiveLevel

// Drop to _AC1 - hyst (64 C = 3372 dK) -> steps down to _AC2 (still > 3332 - 30 = 3302)
let z7, ev7 = evaluateSample z6 3372L
assertEq "step down _AC1 -> _AC2" 2 z7.ActiveLevel
assertEq "event 1->2" [| ActiveCoolingChanged (1, 2) |] ev7

// Spike to _AC0 (76 C = 3492 dK)
let z8, ev8 = evaluateSample z7 3492L
assertEq "spike to _AC0" 0 z8.ActiveLevel
assertEq "event 2->0" [| ActiveCoolingChanged (2, 0) |] ev8

// Drop straight to 30 C (3032 dK) -> turns off completely
let z9, ev9 = evaluateSample z8 3032L
assertEq "cool down to off" -1 z9.ActiveLevel
assertEq "event 0->-1" [| ActiveCoolingChanged (0, -1) |] ev9

// Sparse active trips (_AC0 and _AC2 only) with hysteresis = 0
let sparseCfg =
    { baseCfg with
        ActiveDk = [| Some 3500; None; Some 3300; None |]
        HysteresisDk = 0 }
let sz0 = unwrapThermal "sparse" (createZone sparseCfg)
let sz1, _ = evaluateSample sz0 3300L
assertEq "sparse hits _AC2" 2 sz1.ActiveLevel
let sz2, _ = evaluateSample sz1 3300L
assertEq "hyst=0 holds at exact threshold" 2 sz2.ActiveLevel
let sz3, _ = evaluateSample sz2 3299L
assertEq "hyst=0 clears below threshold" -1 sz3.ActiveLevel
let sz4, _ = evaluateSample sz3 3500L
assertEq "sparse hits _AC0" 0 sz4.ActiveLevel

// 4. Passive throttling (_PSV) with _TC1/_TC2 trend delta
// Formula: delta = tc1 * (cur - prev) + tc2 * (cur - psv)
assertEq "passiveDelta rising" (2 * 50 + 1 * 20) (passiveDelta 2 1 3552 3502 3532)
assertEq "passiveDelta cooling dampen" (2 * -30 + 1 * 10) (passiveDelta 2 1 3542 3572 3532)
assertEq "passiveDelta steady above" (2 * 0 + 1 * 25) (passiveDelta 2 1 3557 3557 3532)

// Jump from 3520 -> 3552 (_PSV = 3532, tc1=2, tc2=1):
// delta = 2*(3552-3520) + 1*(3552-3532) = 64 + 20 = 84
let pz0 = unwrapThermal "pz0" (createZone { baseCfg with ActiveDk = [| None; None; None; None |] })
let pz1, _ = evaluateSample pz0 3520L
let pz2, pev2 = evaluateSample pz1 3552L
assertTrue "passive engaged" pz2.PassiveActive
assertEq "passive throttle 84" 84 pz2.PassiveThrottle
assertEq "passive delta 84" 84 pz2.LastPassiveDelta
assertEq "passive event" [| PassiveThrottleChanged (true, 84, 84) |] pev2

// Next sample rises to 3562: delta = 2*10 + 1*30 = 50 -> clamped to 100
let pz3, pev3 = evaluateSample pz2 3562L
assertEq "passive clamps at 100" 100 pz3.PassiveThrottle
assertEq "passive delta 50" 50 pz3.LastPassiveDelta
assertEq "passive clamped event" [| PassiveThrottleChanged (true, 100, 50) |] pev3

// Rapid cooling while still inside hysteresis band: 3562 -> 3510 (3510 > 3532 - 30 = 3502)
// delta = 2*(-52) + 1*(-22) = -126 -> clamped to 0, still active
let pz4, pev4 = evaluateSample pz3 3510L
assertTrue "passive stays active inside hyst" pz4.PassiveActive
assertEq "passive eases to 0" 0 pz4.PassiveThrottle
assertEq "passive negative delta" -126 pz4.LastPassiveDelta
assertEq "passive easing event" [| PassiveThrottleChanged (true, 0, -126) |] pev4

// Exit passive at _PSV - hyst (3502 dK)
let pz5, pev5 = evaluateSample pz4 3502L
assertEq "passive exits" false pz5.PassiveActive
assertEq "passive exit throttle 0" 0 pz5.PassiveThrottle
assertEq "passive exit event" [| PassiveThrottleChanged (false, 0, 0) |] pev5

// 5. _HOT warning and _CRT shutdown with event priority
let hz0 = unwrapThermal "hz0" (createZone baseCfg)
let hz1, hev1 = evaluateSample hz0 3632L // exact _HOT (90 C)
assertTrue "hot active" hz1.HotActive
assertEq "hot primary event" (HotWarning 3632) (primaryEvent hev1)

// Stays hot with no duplicate HotWarning
let hz2, hev2 = evaluateSample hz1 3620L
assertTrue "hot stays active in hyst" hz2.HotActive
let hasHotDup = hev2 |> Array.exists (function HotWarning _ -> true | _ -> false)
assertEq "no duplicate HotWarning" false hasHotDup

// Jump to _CRT (100 C = 3732 dK)
let hz3, hev3 = evaluateSample hz2 3732L
assertTrue "critical active" hz3.CriticalActive
assertEq "critical primary event" (CriticalShutdown 3732) (primaryEvent hev3)

// Cool below _HOT - hyst (3602) and _CRT - hyst (3702)
let hz4, _ = evaluateSample hz3 3602L
assertEq "critical cleared" false hz4.CriticalActive
assertEq "hot cleared" false hz4.HotActive

// Single massive jump from cool (30 C) to critical (105 C) emits all trips
let mj0 = unwrapThermal "mj0" (createZone baseCfg)
let mj1, mev1 = evaluateSample mj0 3032L
let mj2, mev2 = evaluateSample mj1 3782L
assertTrue "jump critical flag" mj2.CriticalActive
assertTrue "jump hot flag" mj2.HotActive
assertTrue "jump passive flag" mj2.PassiveActive
assertEq "jump active level 0" 0 mj2.ActiveLevel
assertEq "jump primary is CriticalShutdown" (CriticalShutdown 3782) (primaryEvent mev2)
assertTrue "jump emitted ActiveCoolingChanged" (mev2 |> Array.exists (function ActiveCoolingChanged (-1, 0) -> true | _ -> false))
assertTrue "jump emitted HotWarning" (mev2 |> Array.exists (function HotWarning 3782 -> true | _ -> false))
assertTrue "jump emitted PassiveThrottleChanged" (mev2 |> Array.exists (function PassiveThrottleChanged (true, _, _) -> true | _ -> false))
assertEq "jump from valid sample ok" (Some 3032) mj1.LastValidTempDk

// 6. Consecutive sensor faults -> fail-closed handling and recovery
let fz0 = unwrapThermal "fz0" (createZone baseCfg)
let fz1, _ = evaluateSample fz0 3100L // valid baseline 36.8 C, fan off

let fz2, fev2 = evaluateSample fz1 0L
assertEq "fault 1 count" 1 fz2.ConsecutiveFaults
assertEq "fault 1 not fail-closed" false fz2.FailClosed
assertEq "fault 1 preserves fan off" -1 fz2.ActiveLevel
assertEq "fault 1 preserves last valid" (Some 3100) fz2.LastValidTempDk
assertEq "fault 1 event" [| SensorFault (1, 0L, false) |] fev2

let fz3, fev3 = evaluateSample fz2 0xFFFFFFFFL
assertEq "fault 2 count" 2 fz3.ConsecutiveFaults
assertEq "fault 2 not fail-closed" false fz3.FailClosed
assertEq "fault 2 event" [| SensorFault (2, 0xFFFFFFFFL, false) |] fev3

let fz4, fev4 = evaluateSample fz3 4900L // 3rd consecutive fault -> FAIL CLOSED!
assertEq "fault 3 count" 3 fz4.ConsecutiveFaults
assertTrue "fault 3 fail-closed" fz4.FailClosed
assertEq "fail-closed forces max fan (_AC0)" 0 fz4.ActiveLevel
assertTrue "fail-closed forces passive active" fz4.PassiveActive
assertEq "fail-closed forces passive 100%" 100 fz4.PassiveThrottle
assertEq "fail-closed preserves last valid" (Some 3100) fz4.LastValidTempDk
assertEq "fail-closed primary is SensorFault" (SensorFault (3, 4900L, true)) (primaryEvent fev4)
assertTrue "fail-closed emitted fan max" (fev4 |> Array.exists (function ActiveCoolingChanged (-1, 0) -> true | _ -> false))

// Recovery on valid cool reading
let fz5, fev5 = evaluateSample fz4 3100L
assertEq "recovery clears faults" 0 fz5.ConsecutiveFaults
assertEq "recovery clears fail-closed" false fz5.FailClosed
assertEq "recovery restores fan off" -1 fz5.ActiveLevel
assertEq "recovery clears passive" false fz5.PassiveActive
assertEq "recovery clears passive throttle" 0 fz5.PassiveThrottle
assertTrue "recovery emitted fan off" (fev5 |> Array.exists (function ActiveCoolingChanged (0, -1) -> true | _ -> false))

// ============================================================================
// ACPI Panel Backlight (_BCL / _BCM / _BQC) behavioral tests
// ============================================================================

// 7. Malformed _BCL table rejection
assertTrue "reject empty _BCL" (isBlErr (parseBcl [||]))
assertTrue "reject 1-entry _BCL" (isBlErr (parseBcl [| 80 |]))
assertTrue "reject 2-entry _BCL" (isBlErr (parseBcl [| 80; 50 |]))
assertTrue "reject negative AC default" (isBlErr (parseBcl [| -1; 50; 0; 50; 100 |]))
assertTrue "reject >100 battery default" (isBlErr (parseBcl [| 80; 101; 0; 50; 100 |]))
assertTrue "reject negative level" (isBlErr (parseBcl [| 80; 50; 0; -5; 100 |]))
assertTrue "reject >100 level" (isBlErr (parseBcl [| 80; 50; 0; 50; 120 |]))

// 8. Dedup, ascending sort, and default snapping
let tbl = unwrapBl "parseBcl" (parseBcl [| 82; 35; 100; 25; 50; 25; 0; 75; 50; 100 |])
assertEq "levels sorted & deduped" [| 0; 25; 50; 75; 100 |] tbl.Levels
assertEq "AC default snapped to 75" 75 tbl.AcDefault
assertEq "battery default tie-break to 25" 25 tbl.BatteryDefault

// 9. Clamping & nearest-supported-level selection
assertEq "clamp below 0" 0 (clampPercent -50)
assertEq "clamp above 100" 100 (clampPercent 250)
assertEq "nearest -10 -> 0" 0 (nearestLevel tbl -10)
assertEq "nearest 12 -> 0" 0 (nearestLevel tbl 12)
assertEq "nearest 13 -> 25" 25 (nearestLevel tbl 13)
assertEq "nearest 62 -> 50 (tie lower)" 50 (nearestLevel tbl 62)
assertEq "nearest 63 -> 75" 75 (nearestLevel tbl 63)
assertEq "nearest 150 -> 100" 100 (nearestLevel tbl 150)

// 10. PWM config validation, linearity, quadratic gamma curve, monotonicity, and floor
assertTrue "reject maxDuty 0" (isBlErr (createPwmConfig 0 0 Linear))
assertTrue "reject negative minDuty" (isBlErr (createPwmConfig 1000 -1 Linear))
assertTrue "reject minDuty > maxDuty" (isBlErr (createPwmConfig 1000 1001 Linear))

let pwmLin = unwrapBl "pwmLin" (createPwmConfig 1000 0 Linear)
let pwmQuad = unwrapBl "pwmQuad" (createPwmConfig 1000 0 Quadratic)
let pwmLinFloor = unwrapBl "pwmLinFloor" (createPwmConfig 1000 50 Linear)
let pwmQuadFloor = unwrapBl "pwmQuadFloor" (createPwmConfig 1000 50 Quadratic)

assertEq "linear 0 -> 0" 0 (mapLevelToDuty pwmLin 0)
assertEq "linear 50 -> 500" 500 (mapLevelToDuty pwmLin 50)
assertEq "linear 100 -> 1000" 1000 (mapLevelToDuty pwmLin 100)
assertEq "quad 0 -> 0" 0 (mapLevelToDuty pwmQuad 0)
assertEq "quad 50 -> 250" 250 (mapLevelToDuty pwmQuad 50)
assertEq "quad 100 -> 1000" 1000 (mapLevelToDuty pwmQuad 100)

assertEq "linFloor 0 -> 0" 0 (mapLevelToDuty pwmLinFloor 0)
assertEq "linFloor 1 -> 50" 50 (mapLevelToDuty pwmLinFloor 1)
assertEq "linFloor 100 -> 1000" 1000 (mapLevelToDuty pwmLinFloor 100)
assertEq "quadFloor 0 -> 0" 0 (mapLevelToDuty pwmQuadFloor 0)
assertEq "quadFloor 1 -> 50" 50 (mapLevelToDuty pwmQuadFloor 1)
assertEq "quadFloor 100 -> 1000" 1000 (mapLevelToDuty pwmQuadFloor 100)

// Full 0..100 monotonicity and floor invariant checks
let checkCurve name cfg =
    let mutable prev = -1
    let mutable monoOk = true
    let mutable floorOk = true
    for lvl = 0 to 100 do
        let d = mapLevelToDuty cfg lvl
        if d < prev then monoOk <- false
        if lvl > 0 && d < cfg.MinNonZeroDuty then floorOk <- false
        if lvl = 0 && d <> 0 then floorOk <- false
        if d > cfg.MaxDuty then monoOk <- false
        prev <- d
    assertTrue (name + " monotonic") monoOk
    assertTrue (name + " floor invariant") floorOk

checkCurve "linear" pwmLin
checkCurve "quadratic" pwmQuad
checkCurve "linearFloor" pwmLinFloor
checkCurve "quadraticFloor" pwmQuadFloor

// Perceptual quadratic curve is always <= linear in interior (1..99)
let mutable quadBelowLin = true
for lvl = 1 to 99 do
    if mapLevelToDuty pwmQuad lvl > mapLevelToDuty pwmLin lvl then
        quadBelowLin <- false
assertTrue "quadratic <= linear on 1..99" quadBelowLin

// Large MaxDuty overflow safety check (int64 intermediate arithmetic)
let pwmHuge = unwrapBl "pwmHuge" (createPwmConfig 1000000 10000 Quadratic)
assertEq "huge quad 100 -> 1000000" 1000000 (mapLevelToDuty pwmHuge 100)
assertEq "huge quad 1 -> 10000" 10000 (mapLevelToDuty pwmHuge 1)

// 11. AC/battery profile switching and state initialization
let bl0 = createState tbl pwmQuadFloor AcPower
assertEq "init AC source" AcPower bl0.PowerSource
assertEq "init AC level 75" 75 bl0.CurrentLevel
assertEq "init AC duty matches map" (mapLevelToDuty pwmQuadFloor 75) bl0.PwmDuty

let bl1, swBat = unwrapBl "switch battery" (switchPowerSource fullCap bl0 BatteryPower)
assertEq "switch battery chosen" 25 swBat
assertEq "switch battery source" BatteryPower bl1.PowerSource
assertEq "switch battery level" 25 bl1.CurrentLevel
assertEq "switch battery duty" (mapLevelToDuty pwmQuadFloor 25) bl1.PwmDuty

let bl2, swAc = unwrapBl "switch ac" (switchPowerSource fullCap bl1 AcPower)
assertEq "switch ac chosen" 75 swAc
assertEq "switch ac source" AcPower bl2.PowerSource
assertEq "switch ac level" 75 bl2.CurrentLevel

// 12. Capability gating (unprivileged, revoked, attenuated)
assertTrue "unprivileged setBrightness denied" (isBlErr (setBrightness unprivilegedCap bl2 50))
assertTrue "unprivileged switchPowerSource denied" (isBlErr (switchPowerSource unprivilegedCap bl2 BatteryPower))

let revoked = revokeCap fullCap
assertTrue "revoked setBrightness denied" (isBlErr (setBrightness revoked bl2 50))
assertTrue "revoked switchPowerSource denied" (isBlErr (switchPowerSource revoked bl2 BatteryPower))

let capped50 = attenuateCap fullCap 50
let blCap, capLvl = unwrapBl "attenuated set" (setBrightness capped50 bl2 100)
assertEq "attenuated clamps to 50" 50 capLvl
assertEq "attenuated state level" 50 blCap.CurrentLevel

let blCapAc, capAcLvl = unwrapBl "attenuated switch AC" (switchPowerSource capped50 bl1 AcPower)
assertEq "attenuated AC switch clamped to 50" 50 capAcLvl
assertEq "attenuated AC state level" 50 blCapAc.CurrentLevel

// Attenuated cap below all supported levels fails cleanly
let highOnlyTbl = unwrapBl "highOnly" (parseBcl [| 80; 60; 40; 60; 80; 100 |])
let highState = createState highOnlyTbl pwmLin AcPower
let capped20 = attenuateCap fullCap 20
assertTrue "attenuated below all levels rejected" (isBlErr (setBrightness capped20 highState 20))

// Clamping with full cap
let blMax, maxLvl = unwrapBl "set 999" (setBrightness fullCap bl2 999)
assertEq "set 999 clamped to 100" 100 maxLvl
assertEq "set 999 duty max" 1000 blMax.PwmDuty

let blMin, minLvl = unwrapBl "set -50" (setBrightness fullCap blMax -50)
assertEq "set -50 clamped to 0" 0 minLvl
assertEq "set -50 duty 0" 0 blMin.PwmDuty

// 13. _BQC readback sync (exact, firmware rounding, external drift, invalid)
let bs0, _ = unwrapBl "bs0" (setBrightness fullCap bl0 50)

// Exact match
let bsExact, rExact = unwrapBl "bqc exact" (syncFromBqc bs0 50)
assertEq "bqc exact level" 50 bsExact.CurrentLevel
assertEq "bqc exact rounded=false" false rExact.Rounded
assertEq "bqc exact drifted=false" false rExact.Drifted
assertEq "bqc exact DriftSyncs=0" 0 bsExact.DriftSyncs

// Firmware rounding (48 snaps to 50)
let bsRound, rRound = unwrapBl "bqc round" (syncFromBqc bs0 48)
assertEq "bqc round raw" 48 rRound.RawBqc
assertEq "bqc round synced" 50 rRound.SyncedLevel
assertTrue "bqc round Rounded=true" rRound.Rounded
assertEq "bqc round Drifted=false" false rRound.Drifted
assertEq "bqc round DriftSyncs=0" 0 bsRound.DriftSyncs

// External drift (firmware/hotkey bumped brightness to 77 -> snaps to 75)
let bsDrift, rDrift = unwrapBl "bqc drift" (syncFromBqc bs0 77)
assertEq "bqc drift prev" 50 rDrift.PreviousLevel
assertEq "bqc drift synced" 75 rDrift.SyncedLevel
assertTrue "bqc drift Rounded=true" rDrift.Rounded
assertTrue "bqc drift Drifted=true" rDrift.Drifted
assertEq "bqc drift state level" 75 bsDrift.CurrentLevel
assertEq "bqc drift state duty" (mapLevelToDuty pwmQuadFloor 75) bsDrift.PwmDuty
assertEq "bqc drift count" 1 bsDrift.DriftSyncs

// Invalid _BQC rejected
assertTrue "reject _BQC -1" (isBlErr (syncFromBqc bs0 -1))
assertTrue "reject _BQC 101" (isBlErr (syncFromBqc bs0 101))

printfn "ACPI thermal & backlight tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
