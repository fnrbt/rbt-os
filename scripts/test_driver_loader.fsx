// Host verification suite for os/driver_loader.fs + os/dyn_rbo.fs Pure-PIC v4 driver loading.
// Run:
//   dotnet fsi --define:RBO_HOST --exec scripts/test_driver_loader.fsx <drivers-rbo-dir>
//
// Proves:
//   1. Manifest parsing + malformed/path-traversal rejection
//   2. Hardware match engine: PciId > PciClass+progIf > PciClass > UsbClass > AcpiHid > Platform
//   3. Absent hardware skipping (0 bytes loaded)
//   4. Real rbtc Pure-PIC v4 .rbo loading via os/dyn_rbo.fs (driver-vnet, driver-hda,
//      extracted driver-rtw88, extracted driver-usb-nic)
//   5. Shared immutable .text CodeImage reuse across 2 independent device instances
//      (identical CodeImage backing, distinct private RELRO .got & Cheney heaps, isolated state)
//   6. Fail-closed rejection of tampered SHA-256, missing SHA-256, unsafe path, and corrupt .rbo
//   7. Clean hot-unload & restart with 0 leaked CodeImage refs

#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../os/dyn_rbo.fs"
#load "../os/driver_loader.fs"
#load "../lib/protocols/VnetWire.fs"
#load "../lib/protocols/HdaWire.fs"
#load "../lib/protocols/Rtw88Wire.fs"
#load "../lib/protocols/UsbNicWire.fs"

open System
open System.IO
open System.Security.Cryptography
open DynRbo
open DriverLoader

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let sha256Hex (bytes: byte[]) : string =
    let h = SHA256.HashData(bytes)
    let chars = Array.zeroCreate<char> 64
    let digits = "0123456789abcdef"
    for i = 0 to 31 do
        let b = int h.[i]
        chars.[i * 2] <- digits.[b >>> 4]
        chars.[i * 2 + 1] <- digits.[b &&& 0xF]
    String(chars)

// ----------------------------------------------------------------------------
// 1. Path validation & manifest parsing
// ----------------------------------------------------------------------------
check "safe path accepts drivers/driver-vnet.rbo" (isSafeDriverPath "drivers/driver-vnet.rbo")
check "safe path accepts drivers/manifest.txt" (isSafeDriverPath "drivers/manifest.txt")
check "safe path rejects traversal" (not (isSafeDriverPath "drivers/../secret.rbo"))
check "safe path rejects leading slash" (not (isSafeDriverPath "/drivers/driver-vnet.rbo"))
check "safe path rejects firmware prefix" (not (isSafeDriverPath "firmware/driver-vnet.rbo"))
check "safe path rejects backslash" (not (isSafeDriverPath "drivers\\driver-vnet.rbo"))
check "safe path rejects non-rbo" (not (isSafeDriverPath "drivers/driver-vnet.elf"))

let dummyHash = String.replicate 64 "a"
let sampleManifest =
    String.concat "\n"
        [ "# Test manifest"
          "RUNTIME stubs drivers/driver-stubs.rbo sha256=" + dummyHash
          "RUNTIME runtime drivers/driver-runtime.rbo sha256=" + dummyHash
          "DRIVER driver-vnet actor=11 path=drivers/driver-vnet.rbo heap=524288 boot=0 sha256=" + dummyHash + " match=pci:1af4:1000,pci:1af4:1041"
          "DRIVER driver-hda actor=12 path=drivers/driver-hda.rbo heap=524288 boot=0 sha256=" + dummyHash + " match=pciclass:04:03:*"
          "DRIVER driver-nvme actor=10 path=drivers/driver-nvme.rbo heap=524288 boot=1 match=pciclass:01:08:02"
          "DRIVER driver-usb-hid actor=6 path=drivers/driver-usb-hid.rbo heap=262144 boot=0 sha256=" + dummyHash + " match=usbclass:03:01"
          "DRIVER driver-buttons actor=1 path=drivers/driver-buttons.rbo heap=524288 boot=0 sha256=" + dummyHash + " match=acpi:PNP0C0C"
          "DRIVER driver-ps2 actor=5 path=drivers/driver-ps2.rbo heap=262144 boot=0 sha256=" + dummyHash + " match=platform:ps2"
          "" ]

match parseManifest sampleManifest with
| Ok parsed ->
    check "manifest parsed stubs/runtime" (parsed.Stubs.IsSome && parsed.Runtime.IsSome)
    check "manifest parsed 6 drivers" (parsed.Drivers.Length = 6)
    check "manifest nvme boot critical" (parsed.Drivers.[2].Name = "driver-nvme" && parsed.Drivers.[2].BootCritical)
    check "manifest vnet not boot critical" (parsed.Drivers.[0].Name = "driver-vnet" && not parsed.Drivers.[0].BootCritical)
| Error e ->
    check (sprintf "manifest parse failed: %A" e) false

match parseManifest "DRIVER evil actor=99 path=drivers/../evil.rbo heap=524288 boot=0 match=platform:ps2\n" with
| Error _ -> check "manifest rejects path traversal" true
| Ok _ -> check "manifest rejects path traversal" false

match parseManifest "BOGUS directive\n" with
| Error _ -> check "manifest rejects unknown directive" true
| Ok _ -> check "manifest rejects unknown directive" false

// ----------------------------------------------------------------------------
// 2. Hardware match engine & specificity ranking
// ----------------------------------------------------------------------------
let genericGpu : DriverManifestEntry =
    { Name = "generic-vga"; ActorId = 90; RboPath = "drivers/generic-vga.rbo"
      ExpectedSha256 = None; Matches = [ PciClass (0x03uy, 0x00uy, None) ]; HeapBytes = 262144; BootCritical = false }
let progIfGpu : DriverManifestEntry =
    { Name = "progif-vga"; ActorId = 91; RboPath = "drivers/progif-vga.rbo"
      ExpectedSha256 = None; Matches = [ PciClass (0x03uy, 0x00uy, Some 0x00uy) ]; HeapBytes = 262144; BootCritical = false }
let virtioGpu : DriverManifestEntry =
    { Name = "driver-virtio-gpu"; ActorId = 4; RboPath = "drivers/driver-virtio-gpu.rbo"
      ExpectedSha256 = None; Matches = [ PciId (0x1AF4us, 0x1050us) ]; HeapBytes = 524288; BootCritical = false }

let virtioGpuDev : PciDeviceFact =
    { Bus = 0; Dev = 2; Fn = 0; Vendor = 0x1AF4us; Device = 0x1050us; ClassCode = 0x03uy; SubClass = 0x00uy; ProgIf = 0x00uy }
let unknownVgaDev : PciDeviceFact =
    { Bus = 0; Dev = 3; Fn = 0; Vendor = 0x1234us; Device = 0x1111us; ClassCode = 0x03uy; SubClass = 0x00uy; ProgIf = 0x00uy }
let altProgIfVgaDev : PciDeviceFact =
    { Bus = 0; Dev = 4; Fn = 0; Vendor = 0x1234us; Device = 0x2222us; ClassCode = 0x03uy; SubClass = 0x00uy; ProgIf = 0x01uy }

check "PCI VID:DID beats PciClass+progIf and wildcard"
    (selectBestPciDriver [ genericGpu; progIfGpu; virtioGpu ] virtioGpuDev = Some virtioGpu)
check "PciClass+progIf beats wildcard PciClass"
    (selectBestPciDriver [ genericGpu; progIfGpu; virtioGpu ] unknownVgaDev = Some progIfGpu)
check "Wildcard PciClass matches when progIf differs"
    (selectBestPciDriver [ genericGpu; progIfGpu; virtioGpu ] altProgIfVgaDev = Some genericGpu)

let testInv : HardwareInventory =
    { PciDevices =
        [ virtioGpuDev
          { Bus = 0; Dev = 4; Fn = 0; Vendor = 0x1AF4us; Device = 0x1041us; ClassCode = 0x02uy; SubClass = 0x00uy; ProgIf = 0x00uy }
          { Bus = 0; Dev = 5; Fn = 0; Vendor = 0x8086us; Device = 0x293Eus; ClassCode = 0x04uy; SubClass = 0x03uy; ProgIf = 0x00uy } ]
      UsbDevices =
        [ { Vendor = 0x0627us; Product = 0x0001us; ClassCode = 0x03uy; SubClass = 0x01uy; Protocol = 0x01uy } ]
      AcpiHids = [ "PNP0C0C" ]
      Platforms = [ "ps2" ] }

check "UsbClass match specificity = 50" (matchDeviceSpecificity testInv (UsbClass (0x03uy, 0x01uy)) = Some 50)
check "UsbClass absent = None" (matchDeviceSpecificity testInv (UsbClass (0x02uy, 0x0Duy)) = None)
check "AcpiHid match (case-insensitive) = 40" (matchDeviceSpecificity testInv (AcpiHid "pnp0c0c") = Some 40)
check "AcpiHid absent = None" (matchDeviceSpecificity testInv (AcpiHid "PNP0C09") = None)
check "Platform match = 30" (matchDeviceSpecificity testInv (Platform "ps2") = Some 30)
check "Absent Intel GPU = None" (matchDeviceSpecificity testInv (PciId (0x8086us, 0x46A6us)) = None)
check "Absent AMD GPU = None" (matchDeviceSpecificity testInv (PciId (0x1002us, 0x73DFus)) = None)
check "Absent RTW88 Wi-Fi = None" (matchDeviceSpecificity testInv (PciId (0x10ECus, 0xB822us)) = None)

// ----------------------------------------------------------------------------
// 3-7. Real Pure-PIC v4 .rbo execution via os/dyn_rbo.fs + DriverLoader
// ----------------------------------------------------------------------------
let args = fsi.CommandLineArgs
if args.Length < 2 then
    failwith "usage: dotnet fsi --define:RBO_HOST --exec scripts/test_driver_loader.fsx <drivers-rbo-dir>"

let driversDir = Path.GetFullPath(args.[1])
let manifestFile = Path.Combine(driversDir, "manifest.txt")
if not (File.Exists manifestFile) then
    failwithf "missing drivers manifest at %s" manifestFile

let makeDirStore (dir: string) (overrideMap: Map<string, byte[]>) : ModuleStore =
    { ReadFile = fun rel ->
        match Map.tryFind rel overrideMap with
        | Some b -> Some b
        | None ->
            if not (rel.StartsWith "drivers/") then None
            else
                let full = Path.Combine(dir, rel.Substring(8))
                if File.Exists full then Some (File.ReadAllBytes full) else None
      HashSha256Hex = sha256Hex }

// Inventory with KVM present devices + absent Intel/AMD/RTW88/USB-NIC/Touchpad/EC
let logs = ResizeArray<string>()
let svc = createService (makeDirStore driversDir Map.empty) testInv true (fun s -> logs.Add s)

match probeAndLoadFromManifest svc "drivers/manifest.txt" with
| Error e -> check (sprintf "probeAndLoadFromManifest failed: %A" e) false
| Ok (loadedCount, skippedCount) ->
    printfn "[TEST] loaded=%d skipped=%d" loadedCount skippedCount
    for line in logs do printfn "  %s" line
    check "loaded present KVM drivers (>= 6)" (loadedCount >= 6)
    check "skipped absent hardware drivers (>= 6)" (skippedCount >= 6)
    check "driver-intel-display skipped" (List.contains "driver-intel-display" svc.SkippedNames)
    check "driver-amd-display skipped" (List.contains "driver-amd-display" svc.SkippedNames)
    check "driver-rtw88 skipped when hardware absent" (List.contains "driver-rtw88" svc.SkippedNames)
    check "driver-usb-nic skipped when hardware absent" (List.contains "driver-usb-nic" svc.SkippedNames)
    check "skip log emitted for intel" (logs |> Seq.exists (fun s -> s.Contains "[DRV-LOAD] skip driver-intel-display"))
    check "loaded log emitted for vnet" (logs |> Seq.exists (fun s -> s.Contains "[DRV-LOAD] loaded driver-vnet.rbo shared-.text="))
    check "absent driver-intel-display refuses open"
        (match openActorInstance svc 8 with Error (NotLoaded 8) -> true | _ -> false)

// Shared .text reuse across 2 concurrent device instances of driver-vnet (actor 11)
let vnetLoaded =
    svc.Loaded |> List.find (fun d -> d.Entry.ActorId = 11)
check "vnet CodeImage starts at refs=1" (DynRbo.codeImageRefs vnetLoaded.Image = 1)

match openActorInstance svc 11, openActorInstance svc 11 with
| Ok instA, Ok instB ->
    check "2 vnet instances share exact CodeImage (refs=3)" (DynRbo.codeImageRefs vnetLoaded.Image = 3)
    check "2 vnet instances have distinct private RELRO .got" (instA.Module.GotBase <> instB.Module.GotBase && instA.Module.GotBase <> 0L && instB.Module.GotBase <> 0L)
    check "2 vnet instances have distinct Cheney heaps" (instA.Heap.HeapBase <> instB.Heap.HeapBase)
    check "2 vnet instances are Pure-PIC" (instA.Module.IsPurePic && instB.Module.IsPurePic)

    // Execute real VnetWire handshake independently on BOTH instances (modern on A, legacy on B)
    let rA = callActorInstance instA (VnetWire.message VnetWire.configure 1L)
    let rB = callActorInstance instB (VnetWire.message VnetWire.configure 0L)
    let expectModern = VnetWire.message VnetWire.configure (VnetWire.plan 12 (VnetWire.mac ||| VnetWire.status) 1)
    let expectLegacy = VnetWire.message VnetWire.configure (VnetWire.plan 10 (VnetWire.mac ||| VnetWire.status) 0)
    check "vnet instA modern configure matches VnetWire" (rA = Some expectModern)
    check "vnet instB legacy configure matches VnetWire" (rB = Some expectLegacy)

    // Close instA -> refs drops 3 -> 2, instB still works!
    check "close instA succeeds" (closeActorInstance svc instA.InstanceId)
    check "vnet CodeImage refs=2 after closing instA" (DynRbo.codeImageRefs vnetLoaded.Image = 2)
    let rB2 = callActorInstance instB (VnetWire.message VnetWire.negotiated (VnetWire.features (VnetWire.mac ||| VnetWire.status) true))
    check "vnet instB continues after instA closed" (rB2 = Some (VnetWire.message VnetWire.negotiated VnetWire.tryMsix))

    // Hot-unload driver-vnet -> closes instB, drops CodeImage refcount to 0!
    match unloadDriver svc 11 with
    | Ok closedN ->
        check "unloadDriver closed remaining 1 instance" (closedN = 1)
        check "unloadDriver dropped CodeImage refs to 0 and closed backing" (DynRbo.codeImageRefs vnetLoaded.Image = 0 && vnetLoaded.Image.Closed)
        check "open after unload fails closed" (match openActorInstance svc 11 with Error (NotLoaded 11) -> true | _ -> false)
    | Error e -> check (sprintf "unloadDriver failed: %A" e) false

    // Hot-restart / reload driver-vnet -> re-verifies SHA-256 and opens fresh instance!
    match reloadDriver svc 11 with
    | Ok reloaded ->
        check "reloadDriver created fresh live CodeImage (refs=1)" (DynRbo.codeImageRefs reloaded.Image = 1 && not reloaded.Image.Closed)
        match openActorInstance svc 11 with
        | Ok instC ->
            let rC = callActorInstance instC (VnetWire.message VnetWire.configure 1L)
            check "reloaded vnet instC executes VnetWire cleanly" (rC = Some expectModern)
            check "close instC succeeds" (closeActorInstance svc instC.InstanceId)
            check "reloaded CodeImage back to refs=1" (DynRbo.codeImageRefs reloaded.Image = 1)
        | Error e -> check (sprintf "open after reload failed: %A" e) false
    | Error e -> check (sprintf "reloadDriver failed: %A" e) false
| a, b ->
    check (sprintf "open 2 vnet instances failed: %A %A" a b) false

// Execute HDA driver (actor 12)
match openActorInstance svc 12 with
| Ok hdaInst ->
    let wReply = callActorInstance hdaInst (HdaWire.message HdaWire.widget (HdaWire.descriptor 2 0 0 0 0))
    check "driver-hda.rbo responds to HdaWire.widget" (match wReply with Some r -> HdaWire.operation r = HdaWire.widget | None -> false)
    check "close hda instance" (closeActorInstance svc hdaInst.InstanceId)
| Error e -> check (sprintf "open driver-hda failed: %A" e) false

let stubsImgRef = svc.StubsImage
let rtImgRef = svc.RuntimeImage
shutdownService svc
check "shutdownService released stubs CodeImage (refs=0)" (match stubsImgRef with Some i -> i.Closed && i.Refs = 0 | None -> false)
check "shutdownService released runtime CodeImage (refs=0)" (match rtImgRef with Some i -> i.Closed && i.Refs = 0 | None -> false)

// ----------------------------------------------------------------------------
// 4. Extracted drivers: driver-rtw88.rbo (actor 16) + driver-usb-nic.rbo (actor 17)
// ----------------------------------------------------------------------------
let wifiUsbInv : HardwareInventory =
    { PciDevices =
        [ { Bus = 2; Dev = 0; Fn = 0; Vendor = 0x10ECus; Device = 0xB822us; ClassCode = 0x02uy; SubClass = 0x80uy; ProgIf = 0x00uy } ]
      UsbDevices =
        [ { Vendor = 0x0BDAus; Product = 0x8153us; ClassCode = 0x02uy; SubClass = 0x0Duy; Protocol = 0x00uy } ]
      AcpiHids = []
      Platforms = [] }

let svcExt = createService (makeDirStore driversDir Map.empty) wifiUsbInv true ignore
match probeAndLoadFromManifest svcExt "drivers/manifest.txt" with
| Ok (loadedExt, _) ->
    check "wifi+usb-nic inventory loads exactly 2 drivers (rtw88 + usb-nic)" (loadedExt = 2)
    match openActorInstance svcExt 16 with
    | Ok rtw ->
        let idR = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opIdentify (Rtw88Wire.pciIdPayload 0x10EC 0xB822))
        check "driver-rtw88.rbo identifies RTL8822BE (8 TXQs)" (match idR with Some r -> Rtw88Wire.operation r = Rtw88Wire.opIdentify && (Rtw88Wire.body r &&& 0xFFL) = 8L | None -> false)
        let ringR = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opPlanRings (Rtw88Wire.ringBudgetPayload 96 8 8 64))
        check "driver-rtw88.rbo admits 96-page DMA ring plan" (ringR = Some (Rtw88Wire.message Rtw88Wire.opPlanRings 1L))
        let ch36 = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opCheckChannel (Rtw88Wire.channelPayload 36 0 0))
        check "driver-rtw88.rbo admits 5 GHz channel 36" (match ch36 with Some r -> (Rtw88Wire.body r &&& 1L) = 1L && ((Rtw88Wire.body r >>> 8) &&& 0xFFL) = 1L | None -> false)
        let chBad = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opCheckChannel (Rtw88Wire.channelPayload 99 0 0))
        check "driver-rtw88.rbo rejects invalid channel 99" (chBad = Some (Rtw88Wire.message Rtw88Wire.opCheckChannel 0L))
        let macOk = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opCheckMac (Rtw88Wire.macPayload 0x884CE002 0xBE22))
        let macMcast = callActorInstance rtw (Rtw88Wire.message Rtw88Wire.opCheckMac (Rtw88Wire.macPayload 0x884CE001 0xBE22))
        check "driver-rtw88.rbo validates unicast MAC and rejects multicast" (macOk = Some (Rtw88Wire.message Rtw88Wire.opCheckMac 1L) && macMcast = Some (Rtw88Wire.message Rtw88Wire.opCheckMac 0L))
        check "close rtw88 instance" (closeActorInstance svcExt rtw.InstanceId)
    | Error e -> check (sprintf "open driver-rtw88 failed: %A" e) false

    match openActorInstance svcExt 17 with
    | Ok nic ->
        let c1 = callActorInstance nic (UsbNicWire.message UsbNicWire.opClassify (UsbNicWire.classifyPayload 0x0BDA 0x8153 0 0 0))
        let c2 = callActorInstance nic (UsbNicWire.message UsbNicWire.opClassify (UsbNicWire.classifyPayload 0x1234 0x5678 0x02 0x0D 0x00))
        check "driver-usb-nic.rbo classifies RTL8153" (c1 = Some (UsbNicWire.message UsbNicWire.opClassify (int64 UsbNicWire.kindR8152)))
        check "driver-usb-nic.rbo classifies CDC-NCM" (c2 = Some (UsbNicWire.message UsbNicWire.opClassify (int64 UsbNicWire.kindCdcNcm)))
        // RTL8153 rev 1 TCR0 upper 16 bits = 0x5C00 -> 0x5C000000u
        let chipR = callActorInstance nic (UsbNicWire.message UsbNicWire.opIdentifyR8152 0x5C000000L)
        check "driver-usb-nic.rbo identifies RTL8153 chip (family=2, maxMtu=9216)"
            (match chipR with
             | Some r -> UsbNicWire.chipFamily (UsbNicWire.body r) = 2 && UsbNicWire.chipMaxMtu (UsbNicWire.body r) = 9216
             | None -> false)
        // Link up + Full duplex + 1000M: 0x0002 | 0x0001 | 0x0010 = 0x0013
        let phyR = callActorInstance nic (UsbNicWire.message UsbNicWire.opDecodePhy 0x0013L)
        check "driver-usb-nic.rbo decodes 1000M full-duplex PHY link"
            (match phyR with
             | Some r ->
                 let b = UsbNicWire.body r
                 UsbNicWire.phyLinkUp b && UsbNicWire.phyFullDuplex b && UsbNicWire.phySpeedMbps b = 1000
             | None -> false)
        check "close usb-nic instance" (closeActorInstance svcExt nic.InstanceId)
    | Error e -> check (sprintf "open driver-usb-nic failed: %A" e) false
| Error e -> check (sprintf "probeAndLoadFromManifest wifi+usb failed: %A" e) false
shutdownService svcExt

// ----------------------------------------------------------------------------
// 5. Fail-closed tampering & untrusted module rejection
// ----------------------------------------------------------------------------
let realVnet = File.ReadAllBytes(Path.Combine(driversDir, "driver-vnet.rbo"))
let tamperedVnet = Array.copy realVnet
tamperedVnet.[tamperedVnet.Length - 1] <- tamperedVnet.[tamperedVnet.Length - 1] ^^^ 0xFFuy

let svcTamper = createService (makeDirStore driversDir (Map.ofList [ "drivers/driver-vnet.rbo", tamperedVnet ])) testInv true ignore
match probeAndLoadFromManifest svcTamper "drivers/manifest.txt" with
| Ok _ ->
    check "tampered driver-vnet.rbo rejected (not loaded)"
        (match openActorInstance svcTamper 11 with Error (NotLoaded 11) -> true | _ -> false)
| Error _ ->
    check "tampered manifest/module failed closed" true
shutdownService svcTamper

// Missing SHA-256 under requireSha256=true must fail closed
let noDigestManifest =
    { Stubs = Some { Role = "stubs"; RboPath = "drivers/driver-stubs.rbo"; ExpectedSha256 = Some (sha256Hex (File.ReadAllBytes(Path.Combine(driversDir, "driver-stubs.rbo")))) }
      Runtime = Some { Role = "runtime"; RboPath = "drivers/driver-runtime.rbo"; ExpectedSha256 = Some (sha256Hex (File.ReadAllBytes(Path.Combine(driversDir, "driver-runtime.rbo")))) }
      Drivers =
        [ { Name = "driver-vnet"; ActorId = 11; RboPath = "drivers/driver-vnet.rbo"; ExpectedSha256 = None
            Matches = [ PciId (0x1AF4us, 0x1041us) ]; HeapBytes = 524288; BootCritical = false } ] }
let svcNoHash = createService (makeDirStore driversDir Map.empty) testInv true ignore
probeAndLoadEntries svcNoHash noDigestManifest |> ignore
check "missing SHA-256 fails closed when requireSha256=true"
    (match openActorInstance svcNoHash 11 with Error (NotLoaded 11) -> true | _ -> false)
shutdownService svcNoHash

// Corrupt/non-Pure-PIC bytes WITH a matching SHA-256 must still fail closed in DynRbo.createCodeImage
let badRboBytes = [| 0x52uy; 0x42uy; 0x54uy; 0x41uy; 0x4Fuy; 0x54uy; 0x4Duy; 0x31uy; 3uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
let badRboManifest =
    { Stubs = noDigestManifest.Stubs
      Runtime = noDigestManifest.Runtime
      Drivers =
        [ { Name = "driver-bad"; ActorId = 99; RboPath = "drivers/driver-bad.rbo"; ExpectedSha256 = Some (sha256Hex badRboBytes)
            Matches = [ Platform "ps2" ]; HeapBytes = 262144; BootCritical = false } ] }
let svcBadRbo = createService (makeDirStore driversDir (Map.ofList [ "drivers/driver-bad.rbo", badRboBytes ])) testInv true ignore
probeAndLoadEntries svcBadRbo badRboManifest |> ignore
check "non-Pure-PIC v3/corrupt .rbo fails closed even with valid SHA-256"
    (match openActorInstance svcBadRbo 99 with Error (NotLoaded 99) -> true | _ -> false)
shutdownService svcBadRbo

printfn "=== test_driver_loader.fsx: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
