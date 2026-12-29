#load "Aml.fsx"
#load "acpi_thermal.fs"
#load "backlight.fs"
#load "acpi_power.fs"
#load "AcpiPanel.fs"
#load "Battery.fs"
open Aml
open System
open System.IO

let node name =
    let n = resolveStrPath (abOfString ("\\_SB_." + name)) 0
    if n < 0 then failwithf "missing %s" name
    n

let report supplies =
    use writer = new StringWriter()
    let saved = Console.Out
    Console.SetOut writer
    let reading =
        try Battery.report supplies
        finally Console.SetOut saved
    reading, writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)

let snapshot supplies = report supplies |> snd

let equal expected actual =
    if expected <> actual then failwithf "expected %A, observed %A" expected actual

// Compare the complete sysfs projection (including omitted unavailable keys)
// from Linux 7.0 or an independently supplied battery_linux.sh log.
let properties (line: string) =
    let words = line.Replace("Not charging", "Not_charging").Split(' ')
    let name = words.[1].Split('.') |> Array.last
    let fields =
        words.[2..] |> Array.filter (fun s ->
            not (s.StartsWith "unit=") &&
            // Linux reports a default 0 for _BIF; only _BIX has a cycle count.
            (name = "BAT6" || s <> "cycle_count=0")) |> Array.sort
    name, fields

let linux =
    File.ReadAllLines fsi.CommandLineArgs.[1]
    |> Array.filter (fun s -> s.StartsWith "APS ") |> Array.map properties |> Array.sort
let devices = [| for name in ["AC00"; "BAT1"; "BAT2"; "BAT3"; "BAT4"; "BAT5"; "BAT6"; "BAT7"] do
                    Battery.supply (node name) (name = "AC00") |]
let struct (source, primary), lines = report devices
equal AcpiPower.AcOnline source
equal AcpiPower.MilliAmpHours primary.Unit
equal (Some 450L) (AcpiPower.computeTimeToEmptySec primary source)
equal (struct (6, 3, 5, 1)) (Battery.snapshot ())
let compareSupplies (reports: string[]) =
    // A bay with no pack has no Linux sysfs entry. The OS reports its removal.
    equal [|"@BAT \\_SB_.BAT4 present=0"|] (reports |> Array.filter (fun s -> s.Contains "BAT4"))
    equal linux (reports |> Array.filter (fun s -> not (s.Contains "BAT4")) |> Array.map properties |> Array.sort)
    if not (reports |> Array.exists (fun s -> s.Contains "BAT1 " && s.Contains "capacity_level=Critical")) then
        failwith "critical status was lost"
compareSupplies lines
match Environment.GetEnvironmentVariable "OS_SERIAL" with
| null -> ()
| path ->
    File.ReadLines path
    |> Seq.choose (fun line ->
        let i = max (line.IndexOf "@AC ") (line.IndexOf "@BAT ")
        if i < 0 then None else Some (line.Substring i))
    |> Seq.groupBy (fun line -> line.Split(' ').[1])
    |> Seq.map (snd >> Seq.last) |> Seq.toArray |> compareSupplies
    printfn "PASS: native ACPI service vs Linux"
    // Only firmware that saw the coalesced up/up and subsequent down writes
    // emits the final 0x80. The notifications originate in a background poll.
    let panelEvents =
        File.ReadLines path
        |> Seq.filter (fun line -> line.Contains "[acpi] Notify \\_SB_.LCD0 ")
        |> Seq.map (fun line -> line.Substring(line.LastIndexOf "0x"))
        |> Seq.toArray
    equal [|"0x86"; "0x86"; "0x87"; "0x80"|] panelEvents
    printfn "PASS: native thermal poll -> panel hotkeys and AML readback"

let readInt n = match evalNode n [||] with OInt x -> x | _ -> failwith "not an integer"
let lcd = node "LCD0"
let panel = AcpiPanel.tryBind lcd false |> Option.get
equal 40 (AcpiPanel.level panel)
AcpiPanel.notify panel (node "BAT1") 0x86
equal false (AcpiPanel.flush panel)
AcpiPanel.notify panel lcd 0x86
AcpiPanel.notify panel lcd 0x86
equal 0L (readInt (node "LCD0.SETS"))
equal true (AcpiPanel.flush panel)
equal 1L (readInt (node "LCD0.SETS"))
equal 70 (AcpiPanel.level panel)
AcpiPanel.notify panel lcd 0x87
equal true (AcpiPanel.flush panel)
equal 40L (readInt (node "LCD0.BVAL"))
equal true (AcpiPanel.setLevel panel -5)
equal 10L (readInt (node "LCD0.BVAL"))
printfn "PASS: AML panel detection, sparse stepping, deferred _BCM, clamping and _BQC readback"

let bat7 = node "BAT7"
equal 4000L (readInt (node "BAT7.TRIP"))
equal true (Battery.notify devices bat7 0x80)
snapshot devices |> ignore
equal 1L (readInt (node "BAT7.ARMS"))
equal true (Battery.notify devices bat7 0x81)
snapshot devices |> ignore
equal 2L (readInt (node "BAT7.ARMS"))

let tzNode = resolveStrPath (abOfString "\\_TZ_.TZ02") 0
if tzNode < 0 then failwith "missing thermal zone"
let tz = thermalZone tzNode
equal true (thermalSample tz 0L)
let milli dk = (dk - tz.Offset) * 100L
let tzLinux =
    File.ReadAllLines fsi.CommandLineArgs.[1]
    |> Array.find (fun s -> s.StartsWith "ATZ " && s.Contains ".TZ02 ")
    |> properties
let tzLine = sprintf "@TZ \\_TZ_.TZ02 temp=%d critical=%d hot=%d" (milli tz.Temperature) (milli tz.Trips.[0]) (milli tz.Trips.[1])
equal tzLinux (properties tzLine)
match Environment.GetEnvironmentVariable "OS_SERIAL" with
| null -> ()
| path ->
    let native = File.ReadLines path |> Seq.find (fun s -> s.Contains "@TZ \\_TZ_.TZ02 ")
    equal tzLinux (native.Substring(native.IndexOf "@TZ ") |> properties)
let update name value =
    evalNode (childNamed tzNode name) [| OInt value |] |> ignore
    if aErr <> 0 then failwith name
    while notifyHead < notifyTail do
        let k = notifyHead % notifyCap
        notifyHead <- notifyHead + 1
        if notifyNode.[k] = tzNode then thermalNotify tz notifyVal.[k]
update "HEAT" 3681L
equal true (thermalSample tz 1L)
equal 2 tz.Crossed
update "LIMT" 0xFFFFFFFFL
equal true (thermalSample tz 2L)
equal -1L tz.Trips.[1]
equal 0 tz.Crossed
nsObj.[childNamed tzNode "TVAL"] <- OInt 3731L
equal false (thermalSample tz 201L)
equal true (thermalSample tz 202L)
equal 1 tz.Crossed
update "HEAT" 0xFFFFFFFFL
equal true (thermalSample tz 203L)
equal -1L tz.Temperature
equal 1 tz.Crossed
update "HEAT" 3131L
equal true (thermalSample tz 204L)
equal 0 tz.Crossed
printfn "PASS: Linux thermal sysfs, _TZP, notifications, trip crossing and recovery"

// Real corpus AML _Q11 signals both AC and BAT; _Q12 signals only BAT.
// _Q13 updates static information and _Q10 is a lid event, not power.
let ec = node "PCI0.EC0_"
let pair = [| Battery.supply (node "ADP1") true; Battery.supply (node "BAT0") false |]
let write offset value = aRegWrite 3 offset 16 value 0L
let query method =
    evalChild ec (nsSegOf method) |> ignore
    if not childFound || aErr <> 0 then failwith method
    let mutable refresh = false
    while notifyHead < notifyTail do
        let k = notifyHead % notifyCap
        notifyHead <- notifyHead + 1
        if Battery.notify pair notifyNode.[k] notifyVal.[k] then refresh <- true
    if refresh then snapshot pair else [||]

let check (text: string) (readings: string[]) =
    if not (readings |> Array.exists (fun s -> s.Contains text)) then failwithf "missing %s in %A" text readings

write 5L 0x0101L // AC online and pack present
write 0x10L 1L
write 0x14L 20000L
write 0x18L 40000L
write 0x1AL 48000L
snapshot pair |> check "status=Not charging"
equal [||] (query "_Q10")
write 5L 0x0100L
let unplug = query "_Q12"
check "online=0" unplug
check "status=Discharging" unplug
equal (struct (1, 50, 1, 0)) (Battery.snapshot ())
write 0x18L 25000L
query "_Q13" |> check "capacity=80"
write 5L 1L
equal [|"@AC \\_SB_.ADP1 online=1"; "@BAT \\_SB_.BAT0 present=0"|] (query "_Q11")
equal (struct (0, -1, -1, 1)) (Battery.snapshot ())
write 5L 0x0101L
write 0x18L 32000L
write 0x14L 34000L
write 0x10L 0L
let swapped = query "_Q12"
check "status=Full" swapped
check "energy_now=32000000" swapped
check "capacity=100" swapped

// Broken extended package: fall back to legacy charge units, never mWh.
nsObj.[node "BAT0.PBIX"] <- OPkg [|OInt 0L|]
let legacy = query "_Q13"
check "unit=mAh" legacy
check "charge_full=32000000" legacy
// BAT1._BST is a named package; BAT0._BST is an executable EC method.
let chargePack = [|devices.[1]|]
nsObj.[node "BAT1._BST"] <- OPkg [|ONone; OInt 0xFFFFFFFFL; OInt 0xFFFFFFFFL; OInt 0xFFFFFFFFL|]
let missing = snapshot chargePack
check "status=Unknown" missing
if missing |> Array.exists (fun s -> s.Contains "capacity=" || s.Contains "_now=") then
    failwithf "invented unknown readings: %A" missing
nsObj.[node "BAT1._BST"] <- OPkg [|OInt 1L; OInt 0x18000L; OInt 1600L; OInt 11000L|]
snapshot chargePack |> check "current_now=98304000"
nsObj.[node "AC00._PSR"] <- OInt 2L
write 5L 0x0100L
let struct (unknown, _), _ = report [| pair.[0]; devices.[0] |]
equal AcpiPower.SupplyUnknown unknown
write 5L 0x0101L
let struct (online, _), _ = report [| pair.[0]; devices.[0] |]
equal AcpiPower.AcOnline online
printfn "PASS: Linux power_supply properties, EC notify, unplug, replacement and invalid AML"
