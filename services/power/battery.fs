module AcpiBattery
open AcpiPower

// ACPI control-method batteries and AC adapters. Like Linux drivers/acpi/{ac,
// battery}.c, sample all adapters before deciding what a zero discharge rate
// means. Cache scalar information, not AML packages: firmware often returns
// the same package and mutates its elements on the next evaluation.
type private Info =
    { MilliAmps: bool
      Design: int64
      Full: int64
      Voltage: int64
      Warning: int64
      Cycles: int64 }

type Supply =
    private { Node: int
              Adapter: bool
              mutable Online: int64
              mutable Alarm: int64
              mutable Info: Info option }

let supply node adapter = { Node = node; Adapter = adapter; Online = -1L; Alarm = -1L; Info = None }

// Called while draining Notify. No AML, EC RPC or console output here: several
// notifications can belong to a single _Qxx. Re-read _PSR even for battery
// events as some laptops only signal the battery when AC is unplugged.
let notify (devices: Supply[]) node event =
    let mutable changed = false
    if event = 0 || event = 1 || event = 0x80 || event = 0x81 || event = 0x82 then
        for d in devices do
            if d.Node = node then
                changed <- true
                if event <> 0x80 then d.Info <- None
    changed

let private evaluate node name =
    let value = evalChild node (nsSegOf name)
    aErr <- 0
    value

// Unknown, absent and mistyped properties must never become e.g. a huge
// percentage, a false discharging bit, or a zero-voltage reading.
let private number value =
    match value with
    | OInt n -> normalizeAcpiNumber n
    | _ -> -1L

let private info extended value =
    let off = if extended then 1 else 0
    match value with
    | OPkg a when a.Length >= (if extended then 20 else 13) ->
        let unit = number a.[off]
        if unit <> 0L && unit <> 1L then None
        else
            Some { MilliAmps = unit = 1L
                   Design = number a.[off + 1]
                   Full = number a.[off + 2]
                   Voltage = number a.[off + 4]
                   Warning = number a.[off + 5]
                   Cycles = if extended then number a.[8] else -1L }
    | _ -> None

let private readInfo node =
    match info true (evaluate node "_BIX") with
    | None -> info false (evaluate node "_BIF")
    | ok -> ok

// Linux acpi_battery_init_alarm: arm the firmware trip at the pack's
// warning capacity (in native units, not power_supply micro-units).
// Refresh on information changes, not on the status notification it causes.
let private armWarning (d: Supply) (i: Info) =
    let method = childNamed d.Node "_BTP"
    if method >= 0 && nsType.[method] = tyMethod && i.Warning > 0L then
        evalNode method [| OInt i.Warning |] |> ignore
        if aErr = 0 then d.Alarm <- i.Warning
        aErr <- 0

let private property name value =
    if value >= 0L then
        aOutC 32
        aOutS name
        aOutC 61
        putdU value

// Expose Linux power_supply units: uV, uWh/uW or uAh/uA. Keep all scaling
// and rounding in 64 bits, including decimal output.
let private micro name value = property name (value * 1000L)

let private status reading supplied =
    match classifyBatteryStatus reading supplied with
    | BatUnknown -> "Unknown"
    | BatDischarging -> "Discharging"
    | BatCharging -> "Charging"
    | BatFull -> "Full"
    | BatNotCharging -> "Not charging"

let private emptySample =
    { Present = false; Unit = MilliWattHours; DesignCapacity = -1L; FullCapacity = -1L
      CurrentCapacity = -1L; Rate = -1L; VoltageMv = -1L; StateFlags = -1L }

// One scalar publication after the report's EC reads. Preserve unknown
// readings and report the first present pack rather than adding mAh to mWh.
let mutable private lastSupply = 0L

let snapshot () =
    let v = lastSupply
    struct (int (v >>> 32), (int v &&& 255) - 1, (int (v >>> 8) &&& 255) - 1,
            (int (v >>> 16) &&& 255) - 1)

let private printReading (i: Info) (bst: AObj) supplied alarm =
    let mutable state = -1L
    let mutable rate = -1L
    let mutable now = -1L
    let mutable voltage = -1L
    match bst with
    | OPkg a when a.Length >= 4 ->
        state <- number a.[0]
        rate <- number a.[1]
        now <- number a.[2]
        voltage <- number a.[3]
    | _ -> ()
    // Preserve native units and the original percentage-only encoding for
    // the policy's capacity, charge status and time estimates.
    let reading =
        { Present = true; Unit = if i.MilliAmps then MilliAmpHours else MilliWattHours
          DesignCapacity = i.Design; FullCapacity = i.Full; CurrentCapacity = now
          Rate = rate; VoltageMv = voltage; StateFlags = state }
    rate <- normalizeBatteryRate reading.Unit rate
    // Percentage-only batteries encode full=100 and unknown rate. Without
    // design capacity we still know the percent, but not the absolute charge.
    let percentOnly = i.Full = 100L && rate < 0L && now >= 0L && now <= 100L
    let full = if percentOnly then i.Design else i.Full
    let percent = int64 (computeBatteryPercent reading)
    if percentOnly then now <- if full > 0L then now * full / 100L else -1L
    elif full > 0L && full < i.Design && now > full then now <- full
    let isFull = now > 0L && (now = full || (i.Design > 0L && now >= i.Design))
    aOutS (if i.MilliAmps then " unit=mAh" else " unit=mWh")
    if i.Design > 0L then micro (if i.MilliAmps then "charge_full_design" else "energy_full_design") i.Design
    if full > 0L then micro (if i.MilliAmps then "charge_full" else "energy_full") full
    micro "voltage_min_design" i.Voltage
    property "cycle_count" i.Cycles
    aOutS " status="
    aOutS (status reading supplied)
    if state >= 0L then
        if state &&& 4L <> 0L then aOutS " capacity_level=Critical"
        elif now >= 0L && now <= alarm then aOutS " capacity_level=Low"
        elif state = 0L && isFull then aOutS " capacity_level=Full"
        elif now >= 0L then aOutS " capacity_level=Normal"
    micro (if i.MilliAmps then "current_now" else "power_now") rate
    micro (if i.MilliAmps then "charge_now" else "energy_now") now
    micro "voltage_now" voltage
    property "capacity" percent
    struct (percent, reading)

let private reportBattery (d: Supply) supplied =
    // _STA bit 0 describes the device; bit 4 describes a pack in the bay.
    let sta = staOf d.Node
    let present = sta >= 0L && sta < 0xFFFFFFFFL && sta &&& 0x11L = 0x11L
    if not present then d.Info <- None
    elif Option.isNone d.Info then
        d.Info <- readInfo d.Node
        d.Alarm <- -1L
        match d.Info with
        | Some i -> armWarning d i
        | None -> ()
    let bst = if present then evaluate d.Node "_BST" else ONone
    // Complete the possibly blocking EC reads before starting a serial line.
    aOutS "@BAT "
    outPath d.Node
    let mutable reading = struct (-1L, emptySample)
    if sta < 0L then aOutS " present=unknown"
    elif not present then aOutS " present=0"
    else
        aOutS " present=1"
        match d.Info with
        | Some i -> reading <- printReading i bst supplied d.Alarm
        | None ->
            reading <- struct (-1L, { emptySample with Present = true })
            aOutS " status=Unknown"
    aOutC 10
    struct (present, reading)

let report (devices: Supply[]) =
    let mutable acChanged = false
    let mutable unknownAdapter = false
    let mutable ac = -1L
    for d in devices do
        if d.Adapter then
            let sta = staOf d.Node
            let psr = if sta >= 0L && sta &&& 1L <> 0L then number (evaluate d.Node "_PSR") else -1L
            let online = if psr = 0L || psr = 1L then psr else -1L
            if d.Online <> online then acChanged <- true
            d.Online <- online
            if online < 0L && sta <> 0L then unknownAdapter <- true
            ac <- max ac online
            aOutS "@AC "
            outPath d.Node
            if online < 0L then aOutS " online=unknown" else property "online" online
            aOutC 10
    if unknownAdapter && ac <> 1L then ac <- -1L
    let mode = if ac = 1L then AcOnline elif ac = 0L then OnBattery else SupplyUnknown
    let mutable packs = 0
    let mutable sample = 0L
    let mutable primary = emptySample
    for d in devices do
        if not d.Adapter then
            // Firmware can switch between mWh and mAh when AC changes.
            if acChanged then d.Info <- None
            let struct (present, struct (percent, reading)) = reportBattery d mode
            if present then
                if packs = 0 then
                    primary <- reading
                    sample <- (percent + 1L) ||| (((reading.StateFlags + 1L) &&& 255L) <<< 8)
                packs <- packs + 1
    lastSupply <- (int64 packs <<< 32) ||| ((ac + 1L) <<< 16) ||| sample
    struct (mode, primary)
