[<AutoOpen>]
module Kernel

// ============================================================================
// Kernel main
// ============================================================================

// --- Init UART ---
uartInit ()
putS "[RBT] "
putS "Booting...\n"

// --- Disable legacy PIC ---
picDisable ()
putS "[PIC] Disabled\n"

// --- ACPI: MADT (CPUs, LAPIC/IOAPIC) and MCFG (PCIe ECAM) before any PCI use ---
let bootPciEcam = acpiInit ()

// --- Init page allocator ---
rtMemoryInit (pageInit ())
let private initialFreePages = pageFreeCount ()
putS "[PAGE] "
putd (pageFreeCount ())
putS " free pages\n"

// --- PCI device table: every bus, unconfigured bridges numbered (pci_enum.fs) ---
pciEnumInit ()

// --- Boot log ring -> fixed reserved region (survives warm resets) ---
logPersistInit ()
putS "[LOG] persistent ring="
putd logPersistOn
putS " boot #"
putd logBootCount
putS " previous log="
putd (if logPrevSlot >= 0 then 1 else 0)
nl ()


// Display: detected, bound and drawn by the GPU proc (gpu_main.fs gpuStart,
// spawned below), not at boot.

// --- PCI scan ---
putS "[PCI] Bus scan:\n"
pciTablePrint ()
putS "[PCI] Scan done\n"

// --- BGA framebuffer (legacy, before GPU abstraction takes over) ---
bgaFind ()
if bgaFound = 1 then
    putS "[VGA] bar0="
    putxL (int64 bgaFb)
    nl ()

// --- Find virtio-blk ---
virtioBlkFind ()
if vblkFound = 1 then
    putS "[BLK] Found bar0="
    putx32 vblkBar0
    nl ()
    pciEnable (bdfOf vblkBus vblkDev vblkFunc) false false true

    // Reset device
    let nb = ioPortOf vblkBar0
    ioWr8 nb 0x12<regoff> 0       // reset
    ioWr8 nb 0x12<regoff> 1       // ACKNOWLEDGE
    ioWr8 nb 0x12<regoff> 3       // ACKNOWLEDGE + DRIVER

    // Read and accept features
    let _ = ioRd32 nb 0x00<regoff>
    ioWr32 nb 0x04<regoff> 0      // accept no optional features

    // Init queue
    virtioBlkInitQueue ()
    putS "[BLK] Queue sz="
    putd vqSize
    nl ()

    // DRIVER_OK
    ioWr8 nb 0x12<regoff> 7

    // Read sector 0 (MBR / FAT boot sector)
    let sectorBuf = pageAllocK ()
    if sectorBuf <> kptrNull then
        let rc = virtioBlkReadK 0L sectorBuf
        if rc = 1 then
            putS "[BLK] Sector 0: "
            // Print first 16 bytes as hex
            let mutable i = 0
            while i < 16 do
                putx8 (kRd8 sectorBuf (i * 1<bytes>))
                putc 32
                i <- i + 1
            nl ()

            // Check for FAT signature at offset 510: 0x55 0xAA
            let sig0 = kRd8 sectorBuf 510<bytes>
            let sig1 = kRd8 sectorBuf 511<bytes>
            if sig0 = 0x55 && sig1 = 0xAA then
                putS "[BLK] Valid boot sig\n"
            else
                putS "[BLK] No boot sig\n"
        else
            putS "[BLK] Read failed\n"
        pageFreeK sectorBuf
    else
        putS "[BLK] No mem\n"
else
    putS "[BLK] Not found\n"

// --- Init generalized virtqueue context (needed before SCSI/NET init) ---
vqCtxInit ()

// --- Find and init virtio-scsi ---
virtioScsiFind ()
if vscsiFound = 1 then
    putS "[SCSI] Found bar0="
    putx32 vscsiBar0
    nl ()
    virtioScsiInit ()
else
    putS "[SCSI] Not found\n"

#if !NETWORK_PROBE
let interruptStack = pageAllocContiguousK 32
if interruptStack = kptrNull then kernelPanic "no interrupt stack"
umBspCpuSetup (kAdd interruptStack (32 * pageBytes))
#endif
nativeExceptionsInit ()
CpuInfo.printBootInventory ()
let apicMsr = hwReadMsr 0x1B
if apicMsr &&& 0x400L <> 0L then hwWriteMsr 0x1B (apicMsr &&& ~~~0xC00L)
hwWriteMsr 0x1B (int64 lapicMmio ||| (apicMsr &&& 0x100L) ||| 0x800L)
let spurious = stubInstall "spurious" [| 0x48uy; 0xCFuy |] []
idtSetEntry 255<vector> spurious
ioapicInit ()
procInit (int (procPitTicks () / 10000L<tsc>))
rtConsoleInit ()
#if !NETWORK_PROBE
panicInit ()
let private componentProbe = fwcfgFind "opt/fsc/components" <> 0
let private pagerProbe = fwcfgFind "opt/fsc/pager" <> 0
let private ntProbe = fwcfgFind "opt/fsc/nt-probe" <> 0
let private winProbe = fwcfgFind "opt/fsc/win-probe" <> 0
let private engineScreen = fwcfgFind "opt/fsc/engine-screen" <> 0
let private localDesktop = engineScreen || winProbe
let private appFile = hvFwcfgFile "opt/fsc/apps"
let private nativeApps = appFile <> 0L
let private operatorProbe = fwcfgFind "opt/fsc/hv/rbt-operator" <> 0
let private stormLevel =
    let key = fwcfgFind "opt/fsc/irqstorm"
    if key = 0 then 0
    else
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 9 then d else 0
let private dinahProbe = fwcfgFind "opt/fsc/dinah" <> 0
let private rootEnv = fwcfgFind "opt/fsc/root-env" <> 0
let private rootPair = rootEnv && dinahProbe
let private widget = rootPair || (dinahProbe && fwcfgFind "opt/fsc/wisp" <> 0)
let private vmLiveUrl = fwcfgFind "opt/fsc/browser-vm-url" <> 0
let private web = fwcfgFind "opt/fsc/browser" <> 0 || vmLiveUrl
let private home = fwcfgFind "opt/fsc/home" <> 0
let private directEditor = fwcfgFind "opt/fsc/direct-editor" <> 0
let private sshTerm = fwcfgFind "opt/fsc/ssh-target" <> 0
let private appDesktop = nativeApps || widget || web || home || directEditor || sshTerm
let private capsProbe = fwcfgFind "opt/fsc/caps" <> 0
let private homeGuest = home && (fwcfgFind "opt/fsc/home-nt" <> 0 || fwcfgFind "opt/fsc/home-dinah" <> 0)
let private nativeWeb = (web || home) && fwcfgFind "opt/fsc/browser-image" <> 0
let private liveWeb = nativeWeb && home && fwcfgFind "opt/fsc/browser-live" <> 0
let private mediaProbe = fwcfgFind "opt/fsc/media-probe" <> 0
let private sandboxProbe = fwcfgFind "opt/fsc/sandbox-probe" <> 0
let private palProbe = fwcfgFind "opt/fsc/pal-probe" <> 0
let private vmProbe = fwcfgFind "opt/fsc/vm-probe" <> 0
let private capBench = fwcfgFind "opt/fsc/cap-bench" <> 0
let private wasiProbe = fwcfgFind "opt/fsc/wasi-probe" <> 0
let private ntCapProbe = fwcfgFind "opt/fsc/nt-cap-probe" <> 0
let private pkgLoaderProbe = fwcfgFind "opt/fsc/pkg-loader-probe" <> 0
let private dinahShellProbe = fwcfgFind "opt/fsc/dinah-shell-probe" <> 0
let private sshfsProbe = fwcfgFind "opt/fsc/sshfs-probe" <> 0
let private wallClock = if home || web then DesktopHost.bootClock (ioPortOf 0x70) else 0L
let private userBoot = usermodeInit (capsProbe || dinahProbe || componentProbe || pagerProbe || operatorProbe || ntProbe || winProbe || homeGuest || nativeWeb || mediaProbe || sandboxProbe || palProbe || vmProbe || vmLiveUrl || capBench) stormLevel
let private hvInput = hvBoot ()
let private mixedDesktop =
    match hvInput with
    | Some b when engineScreen && b.Mode = 2 && b.GpuMode > 0 && b.Managed = 0 && b.Repeats = 1 -> true
    | Some _ when localDesktop ->
        kernelPanic "unsupported desktop composition"
        false
    | _ -> false
let private homeLinux = home && not mixedDesktop && fwcfgFind "opt/fsc/home-linux" <> 0
if engineScreen && (winProbe || not pagerProbe || fwcfgFind "opt/fsc/engine" = 0) then
    kernelPanic "engine display requires exclusive engine wiring"
let private ntDisksRequested =
    let first = fwcfgFind "opt/fsc/nt/disk0" <> 0
    let second = fwcfgFind "opt/fsc/nt/disk1" <> 0
    if first || second then
        if not (engineScreen && first && second) then
            kernelPanic "NT disks require both labels on the engine desktop"
        if fwcfgFind "opt/fsc/hv/disk" <> 0 || fwcfgFind "opt/fsc/hv/disk2" <> 0 ||
           fwcfgFind "opt/fsc/hv/cow-base" <> 0 then
            kernelPanic "NT disks conflict with Linux disk grants"
    first
let private hvDiskLabels =
    match hvInput with
    | Some b when b.Mode = 2 || hvHasTestPayload b.Media ->
        hvDiskLabel "opt/fsc/hv/disk", hvDiskLabel "opt/fsc/hv/disk2", hvDiskLabel "opt/fsc/hv/cow-base"
    | _ -> -1, -1, -1
let private hvCowRollback = fwcfgFind "opt/fsc/hv/cow-rollback" <> 0
#endif
hwEnableInterrupts ()
pageGuardShootdownInit 0xF1<vector>
#if !NETWORK_PROBE
let private powerSuspendBoot () : Power.S3Boot =
    { Firmware =
        { Fadt = acpiFadt; Dsdt = acpiDsdt; Rsdp = acpiRsdp; Pm1a = acpiPm1aCnt; Pm1b = acpiPm1bCnt
          SmiCommand = acpiSmiCmd; EnableValue = acpiEnableVal; BootArch = acpiBootArch
          Cmos = ioPortOf 0x70; Serial = uartConsole }
      Devices = Array.init (pciCount ()) pciEntBdf; Trampoline = apPickTrampoline () }

PciSlots.boot bootPciEcam (fwcfgFind "opt/fsc/pcie_native")
let private usbControllers =
    [| for i = 0 to pciCount () - 1 do
           let bdf = pciEntBdf i
           if pciRd32 bdf 8<regoff> >>> 8 = 0x0C0330 then
               let bar = pciBarOf bdf 0
               if barIsMem bar then yield struct (bdf, bar) |]

if fwcfgFind "opt/fsc/xhci-recovery" <> 0 then
    if acpiCpuCount <> 1 || usbControllers.Length <> 1 then
        kernelPanic "xHCI recovery requires one CPU and one controller"
    let boot = powerSuspendBoot ()
    let struct (bdf, bar) = usbControllers.[0]
    startXhciRecovery boot.Firmware boot.Devices boot.Trampoline bdf bar
    putS "[RBT] Ready.\n[RBT] dispatch\n"
    procSchedule 0

if fwcfgFind "opt/fsc/rtc-s3-live" <> 0 then
    let boot = powerSuspendBoot ()
    if pciRd32 (bdfOf 0 0 0) 0<regoff> <> 0x29C08086 || boot.Devices.Length <> 4 then
        kernelPanic "S3 live qualification requires the headless Q35 PCI topology"
    if fwcfgFind "opt/fsc/iommu-ahci" <> 0 || fwcfgFind "opt/fsc/hv/edu" <> 0 then
        kernelPanic "S3 live qualification requires untranslated SATA DMA"
    let ids = [| for i in 0 .. acpiCpuCount - 1 do
                    if acpiCpuIds.[i] <> bspLapicId then yield acpiCpuIds.[i] |]
    let sata = bdfOf 0 31 2
    if pciRd32 sata 8<regoff> >>> 8 <> 0x010601 then kernelPanic "S3 missing Q35 SATA controller"
    let scratch = { Device = sata; Port = 1; GrantedSectors = 12 }
    Power.startLiveSuspendTest boot ids scratch (ps2BootWiring false)
    putS "[RBT] Ready.\n[RBT] dispatch\n"
    procSchedule 0
if fwcfgFind "opt/fsc/rtc-s3" <> 0 then
    if acpiCpuCount <> 1 then kernelPanic "S3 boot test requires one CPU"
    Power.bootSuspendTest (powerSuspendBoot ())
VegaNative.boot ()
do
    let navi22Port = hvFwcfgFile "opt/fsc/navi22-native"
    if navi22Port <> 0L then
        if navi22Port >>> 16 <> 3L then putS "[NAVI22-NATIVE] FAIL invalid boot port descriptor\n"
        else
            fwcfgSel (int (navi22Port &&& 0xFFFFL))
            let bus = fwcfgByte ()
            let slot = fwcfgByte ()
            let fn = fwcfgByte ()
            if slot >= 32 || fn >= 8 then putS "[NAVI22-NATIVE] FAIL invalid boot port BDF\n"
            else Navi22Native.probeBootFunction (bdfOf bus slot fn)
Power.bootWakeTest (ioPortOf 0x70)
#endif
// rt.fs check on the BSP; also sets up rt's area (procBlock) before any AP or proc runs
putS "[RT] BSP: selfPid="
putd (int (selfPid ()))
if procBlock () <> kptrNull then putS " procBlock ok\n" else putS " procBlock NULL\n"
let rtCheckProc () =
    let fast = procBlock ()
    if fast <> kptrNull && fast = procBlock () && fast = procBlockOf (selfPid ()) then putS "[RT] proc block ok\n"
    else putS "[RT] proc block MISMATCH\n"
let rtCheckPid = spawnProc "rtcheck" 0 (heapSize 0L<bytes>) 0L<bytes> rtCheckProc
putS "[SMP] Per-CPU init\n"

// --- Init timer queue ---

logPrintPrevious 12   // last lines of the previous boot (e.g. its panic), on screen too

#if !NETWORK_PROBE || FIRMWARE_PROBE
type private FirmwareBoot =
    { Bluetooth: FwPort[]; Graphics: FwPort; IntelWifi: FwPort; MediaTekWifi: FwPort
      Test: (FwPort * FwPort) option; Storage: SendEndpoint }

// Each consumer has its own endpoint and filename policy.
let private wireFirmware bluetoothCount withGraphics =
    let bluetooth = Array.init bluetoothCount (fun _ -> fwLink ())
    let gpu = if withGraphics then Some (fwLink ()) else None
    let struct (iwl, iwlService) = fwLink ()
    let struct (mt, mtService) = fwLink ()
    let test =
        if fwcfgFind "opt/fsc/fw-selftest" <> 0 then
            let struct (primary, first) = fwLink ()
            let struct (peer, second) = fwLink ()
            Some (primary, peer, first, second)
        else None
    let bluetoothNames =
        [| "intel/ibt-0040-0041.sfi"; "intel/ibt-0040-0041.ddc"
           "mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin" |]
    let storage =
        fwsvcStart
            [| for struct (_, service) in bluetooth do yield service, bluetoothNames
               match gpu with
               | Some (struct (_, service)) -> yield service, [| "i915/adlp_guc_70.bin"; "i915/tgl_huc.bin" |]
               | None -> ()
               yield iwlService, [| "iwlwifi-so-a0-gf-a0-89.ucode"; "iwlwifi-so-a0-gf-a0.pnvm"
                                    "iwlwifi-ty-a0-gf-a0-89.ucode"; "iwlwifi-ty-a0-gf-a0.pnvm"
                                    "iwlwifi-cc-a0-77.ucode"; "iwlwifi-8000C-36.ucode"; "iwlwifi-8265-36.ucode" |]
               yield mtService, [| "mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin"; "mediatek/WIFI_RAM_CODE_MT7922_1.bin" |]
               match test with
               | Some (_, _, first, second) ->
                   let names = fwSelfTestNames ()
                   yield first, names
                   yield second, names
               | None -> () |]
    { Bluetooth = Array.map (fun struct (client, _) -> client) bluetooth
      Graphics = match gpu with Some (struct (client, _)) -> client | None -> fwNoPort
      IntelWifi = iwl; MediaTekWifi = mt
      Test = Option.map (fun (primary, peer, _, _) -> primary, peer) test
      Storage = storage }

let private startFirmwareTest started ports =
    match ports with
    | Some (primary, peer) when started <> 0 -> fwSelfTestStart primary peer
    | Some (primary, peer) ->
        fwClosePort primary
        fwClosePort peer
    | None -> ()
#endif

#if !NETWORK_PROBE
[<Struct>]
type private InputLink = { Tx: SendEndpoint; Rx: RecvEndpoint }
let private inputLink enabled =
    let struct (tx, rx) = if enabled then inputOpen () else struct (inputNoSend, inputNoRecv)
    { Tx = tx; Rx = rx }

// The compositor owns the native producers only for an admitted desktop.
let desktopInput =
    appDesktop || localDesktop || fwcfgFind "opt/fsc/render-probe" <> 0 ||
    (match hvInput with Some boot -> boot.GpuMode > 0 | None -> false)
let guestDisplay0 = not homeLinux && (match hvInput with Some boot -> boot.GpuMode > 0 || boot.FbMode > 0 | None -> localDesktop)
let guestDisplay1 = localDesktop || (match hvInput with Some boot -> boot.Managed <> 0 && boot.GpuMode > 0 | None -> false)
let private ps2Input = inputLink true
let private consoleInput = inputLink desktopInput
let private touchpadInput = inputLink desktopInput
let private buttonInput = inputLink desktopInput
let private usbInputs = Array.init usbControllers.Length (fun _ -> inputLink true)

let private usbTestController config =
    let selector = fwcfgFind config
    if selector = 0 then
        if usbControllers.Length <> 1 then kernelPanic "USB test requires an explicit controller"
        0
    else
        let hex c =
            if c >= 48 && c <= 57 then c - 48
            elif c >= 97 && c <= 102 then c - 87
            else -1
        fwcfgSel selector
        let b0, b1, colon = hex (fwcfgByte ()), hex (fwcfgByte ()), fwcfgByte ()
        let d0, d1, dot, fn = hex (fwcfgByte ()), hex (fwcfgByte ()), fwcfgByte (), hex (fwcfgByte ())
        if min (min b0 b1) (min d0 d1) < 0 || colon <> 58 || dot <> 46 || fn < 0 || fn > 7 || d0 > 1 then
            kernelPanic "invalid USB test controller (expected bb:dd.f)"
        let bdf = bdfOf (b0 * 16 + b1) (d0 * 16 + d1) fn
        match Array.tryFindIndex (fun struct (candidate, _) -> candidate = bdf) usbControllers with
        | Some i -> i
        | None -> failwith "USB test controller not present"

let private btTestIndex =
    if fwcfgFind "opt/fsc/bt_peer_test" <> 0 then usbTestController "opt/fsc/bt-controller" else -1
let private uacTestIndex =
    if fwcfgFind "opt/fsc/uactest" <> 0 then usbTestController "opt/fsc/uac-controller" else -1
let private uvcTestIndex =
    if fwcfgFind "opt/fsc/uvctest" <> 0 then usbTestController "opt/fsc/uvc-controller" else -1
let private btInput1 = inputLink (desktopInput && btTestIndex >= 0)
let private btInput2 = inputLink (desktopInput && btTestIndex >= 0)
let private nativeInputs = ps2Input.Rx :: (usbInputs |> Array.map (fun p -> p.Rx) |> Array.toList)
let private desktopInputs =
    if desktopInput then
        let native = touchpadInput.Rx :: buttonInput.Rx :: nativeInputs
        if btTestIndex >= 0 then btInput1.Rx :: btInput2.Rx :: native else native
    else []
let private consoleInputs = if desktopInput then [consoleInput.Rx] else nativeInputs

let hdaController = hdaSelect ()
let private hdaTest = fwcfgFind "opt/fsc/hdatest" <> 0
let private audioTestGates =
    if hdaTest && Option.isSome hdaController && uacTestIndex >= 0 && fwcfgFind "opt/fsc/audio-sync" <> 0 then
        audioTestGateCreate ()
    else struct (audioTestGateAbsent, audioTestGateAbsent)
let private firmware = wireFirmware usbControllers.Length true

// Wire class owners before starting each USB bus; all buses get independent input and MSC ports.
let private usbBuses =
    usbControllers |> Array.mapi (fun i (struct (bdf, bar)) ->
        let struct (btNotice, btReceive) = usbClassOpen ()
        let bindings =
            if i = btTestIndex then
                BtUsb.testBindings 1 2 btInput1.Tx btInput2.Tx (fwcfgFind "opt/fsc/bt_sco_test" <> 0)
            else []
        let store = BtUsb.boot btReceive firmware.Bluetooth.[i] bindings
        let mutable classes = [{ Class = 0xE0; Subclass = 1; Protocol = 1; NoticePort = btNotice }]
        if i = uvcTestIndex then
            fwcfgSel (fwcfgFind "opt/fsc/uvctest")
            let setting = fwcfgBE 2
            let frames = (setting >>> 8) - 48
            let cutPort = max 0 ((setting &&& 255) - 48)
            let struct (cameraNotice, cameraReceive) = usbClassOpen ()
            if not (Uvc.bootCameraTest cameraReceive frames cutPort) then kernelPanic "UVC test wiring"
            classes <- { Class = 0x0E; Subclass = -1; Protocol = -1; NoticePort = cameraNotice } :: classes
        let struct (audioNotice, audioReceive) = usbClassOpen ()
        let struct (server, client) = audioConnectionCreate ()
        Uac.uacBoot server audioReceive
        if i = uacTestIndex then
            let struct (_, gate) = audioTestGates
            UacTest.uacTestStart client gate
        classes <- { Class = 1; Subclass = 1; Protocol = 0x20; NoticePort = audioNotice } :: classes
        let keyboard = if i = 0 then 3 else 32 + (i - 1) * 2
        let struct (msc, _) = xhciStart bdf bar (List.toArray classes) usbInputs.[i].Tx keyboard (keyboard + 1) false
        struct (msc, store))

let private btVfsRing =
    if btTestIndex < 0 then 0<ringh>
    else
        let struct (_, store) = usbBuses.[btTestIndex]
        store
#endif

// --- Check 32-bit typed memory accesses ---
putS "[P32] "
let p32buf = pageAllocK ()
if p32buf = kptrNull then kernelPanic "P32 allocation"
kWr32 p32buf 0<bytes> 0xAA
kWr32 p32buf 4<bytes> 0xBB
kWr32 p32buf 8<bytes> 0xCC
let p32_v0 = kRd32 p32buf 0<bytes>
let p32_v1 = kRd32 p32buf 4<bytes>
let p32_v2 = kRd32 p32buf 8<bytes>
pageFreeK p32buf
putd p32_v0; putc 32; putd p32_v1; putc 32; putd p32_v2; nl ()
// Expected: [P32] 170 187 204

// --- Direct ring buffer test (no DU) ---
let ringSelfTest () =
    putS "[RB] "
    let rb_test = ringCreate 16
    let _ = ringTryWrite rb_test 111
    let _ = ringTryWrite rb_test 222
    let _ = ringTryWrite rb_test 333
    let rb_v1 = ringTryRead rb_test
    let rb_v2 = ringTryRead rb_test
    let rb_v3 = ringTryRead rb_test
    let rb_v4 = ringTryRead rb_test
    putd rb_v1; putc 32; putd rb_v2; putc 32; putd rb_v3; putc 32; putd rb_v4; nl ()

ringSelfTest ()
// Expected: [RB] 111 222 333 -1

// --- CML test (raw memory ring buffers) ---
putS "[CML] "

// Test 1: Always
let cml1 = trySync (Always 42)
putd cml1
putc 32

// Test 2: Never
let cml2 = trySync Never
putd cml2
putc 32

// Test 3: Choose(Never, Always 99)
let cml3 = trySync (Choose(Never, Always 99))
putd cml3
putc 32

// Test 4: Channel recv/send via CML (raw memory ring buffers)
let ch1 = ringCreate 16
let _ = ringTryWrite ch1 100
let _ = ringTryWrite ch1 200

let cml4 = trySync (Recv ch1)
putd cml4
putc 32

let cml5 = trySync (Recv ch1)
putd cml5
putc 32

// Test 5: Send event
let ch2 = ringCreate 16
let cml6 = trySync (Send(ch2, 77))
putd cml6
putc 32

let cml7 = trySync (Recv ch2)
putd cml7
putc 32

// Test 6: Wrap (closure in DU)
let cml8 = trySync (Wrap(Always 10, fun x -> x * 3))
putd cml8
putc 32

// Test 7: Complex composition
let ch3 = ringCreate 16
let _ = ringTryWrite ch3 7
let cml9 = trySync (Wrap(Choose(Recv ch1, Recv ch3), fun x -> x + 1000))
putd cml9
putc 32

// Test 8: Nested choose
let ch4 = ringCreate 16
let _ = ringTryWrite ch4 55
let cml10 = trySync (Choose(Choose(Recv ch1, Recv ch2), Choose(Recv ch3, Recv ch4)))
putd cml10
nl ()

// Expected: 42 -1 99 100 200 77 77 30 1007 55

// --- Ref-counted message buffer tests ---
putS "[MSG] "

// Test 1: alloc, write, read payload
let m1 = msgAlloc 16
msgWriteI32 m1 0 1234
msgWriteI32 m1 4 5678
let m1_v0 = msgReadI32 m1 0
let m1_v1 = msgReadI32 m1 4
let m1_rc = msgRefCount m1
putd m1_v0; putc 32; putd m1_v1; putc 32; putd m1_rc; putc 32
// Expected: 1234 5678 1 ...

// Test 2: send msg through ring buffer, recv, read payload
let msgCh = ringCreate 16
let m2 = msgAlloc 8
msgWriteI32 m2 0 4242
let _ = ringTryWrite msgCh m2
let m2_recv = ringTryRead msgCh
let m2_val = msgReadI32 m2_recv 0
putd m2_val; putc 32
// Expected: ... 4242 ...

// Test 3: addRef + multi-consumer
let m3 = msgAlloc 8
msgWriteI32 m3 0 999
msgAddRef m3  // refcount = 2
let chA = ringCreate 16
let chB = ringCreate 16
let _ = ringTryWrite chA m3
let _ = ringTryWrite chB m3
let m3a = ringTryRead chA
let m3b = ringTryRead chB
let m3a_val = msgReadI32 m3a 0
let m3b_val = msgReadI32 m3b 0
msgRelease m3a  // refcount 2 -> 1
let m3_rc_after = msgRefCount m3a
putd m3a_val; putc 32; putd m3b_val; putc 32; putd m3_rc_after; putc 32
msgRelease m3b  // refcount 1 -> 0 (freed to slab)
// Expected: ... 999 999 1 ...

// Test 4: slab reclaim — alloc, release, alloc should reuse same address
let m4 = msgAlloc 8
let m4_addr = msgPayloadK m4
msgRelease m4
let m5 = msgAlloc 8
// The slab address is reusable; the released capability must stay invalid.
let m5_reused = if msgPayloadK m5 = m4_addr && msgValid m4 = 0 then 1 else 0
msgRelease m5
putd m5_reused; putc 32
// Expected: ... 1 ...

// Test 5: CML with message buffers
let cmlCh = ringCreate 16
let m6 = msgAlloc 8
msgWriteI32 m6 0 7777
let cml_send = trySync (Send(cmlCh, m6))
let cml_recv_msg = trySync (Recv cmlCh)
let cml_msg_val = msgReadI32 cml_recv_msg 0
msgRelease cml_recv_msg
putd cml_msg_val
nl ()
// Expected: ... 7777
// Full line: [MSG] 1234 5678 1 4242 999 999 1 1 7777

// Pre-allocate message arena (16 pages = 64KB) to avoid pageAlloc contention
msgArenaReserve 16

// --- Spawn test ---
let testRb = ringCreate 16

let pid1 = Rt.spawnWith "spawn-test" 0 (heapSize 0L<bytes>) 0L<bytes> testRb (fun testRb ->
    let _ = ringTryWrite testRb 42
    let _ = ringTryWrite testRb 99
    ()
)
putS "[SPAWN] "
putS "pid="
putd (int pid1)
nl ()

// --- Timed sleep test ---
// The sync API takes a bounded tick count. Actual wakeup can take longer
// than 2^31 cycles when the VM is descheduled; keep the measurement wide.
let sleepLapicTicks = 100000000
let sleepTscTimeout = int (min 2147483647L (int64 (sleepLapicTicks / 256) * int64 tscPerLapicX256))

// sync with a timeout must return NOT_READY once the time has passed
// (it used to re-arm forever, so `sync Never t` never returned).
let sleepTestOne (name: string) (evt: Event) (t: int) =
    let tBefore = cycles ()
    let rc = sync evt t
    let elapsed = cycles () - tBefore
    putS "[SLEEP] "
    putS name
    putS " rc="
    putd rc
    putS " elapsed/expected="
    putd (int (int64 elapsed * 100L / int64 t))
    putS "% "
    if rc = NOT_READY && elapsed >= int64 t * 1L<tsc> then putS "PASS\n"
    else
        putS "FAIL\n"
        kernelPanic "sync timeout test failed (see [SLEEP] line)"

let sleepTestRun () =
    sleepTestOne "sync Never" Never sleepTscTimeout
    let emptyRb = ringCreate 4
    sleepTestOne "sync Recv(empty)" (Recv emptyRb) (sleepTscTimeout / 4)
    ringFree emptyRb

let pid2 = Rt.spawnProc "sleep-test" 0 (heapSize 0L<bytes>) 0L<bytes> sleepTestRun
putS "[SLEEP] "
putS "pid="
putd (int pid2)
putS " timeout="
putd sleepTscTimeout
nl ()

cryptoSelfTest ()

#if !NETWORK_PROBE
// --- Spawn SCSI block driver + FAT32 ---
if vscsiFound = 1 then
    // bdev request ring (driver) + boot handshake ring (driver -> FS)
    let scsiReqRing = ringCreate 16
    let scsiPartRing = ringCreate 4
    let scsiPid = int (Rt.spawnWith "scsi-blk" 0 (Rt.heapSize 0L<bytes>) 0L<bytes> (scsiReqRing, scsiPartRing)
                           (fun (req, part) -> scsiBlkProc req part))
    let scsiFsPid = int (Rt.spawnWith "fat32-scsi" 0 (Rt.heapSize 0L<bytes>) 0L<bytes> scsiPartRing
                             (fun part -> fat32Proc "SCSI" part))
    putS "[SCSI] blk="
    putd scsiPid
    putS " fs="
    putd scsiFsPid
    nl ()

// Only the first controller's boot partition is eligible for this mount.
let private usbFilesMount (partition, usbPid) =
    let jfsPart = ringCreate 4
    ringTryWriteWake jfsPart partition |> ignore
    // FS ring pair (JFS <-> VFS)
    let fsReqRing = ringCreate 16
    let fsRespRing = ringCreate 16
    let fsRespRing = ringCreate 16
    let usbFsPid =
        int (Rt.spawnWith "jfs-usb" 0 (heapSize 0L<bytes>) 0L<bytes> (jfsPart, fsReqRing, fsRespRing)
                (fun (part, req, reply) ->
                    let mem = pageAllocContiguousK 19
                    if kIsNull mem then kernelPanic "USB JFS memory"
                    kZero mem (19 * pageBytes)
                    kWr64 mem (18 * pageBytes) (int64 req)
                    kWr64 mem (18 * pageBytes + 8<bytes>) (int64 reply)
                    jfsProc "USB" part mem))
    // VFS ring pair (client <-> VFS)
    let vfsReqRing = ringCreate 16
    let vfsRespRing = ringCreate 16
    let vfsPid =
        int (Rt.spawnWith "vfs" 0 (heapSize 0L<bytes>) 0L<bytes> (fsReqRing, fsRespRing, vfsReqRing, vfsRespRing)
                (fun (fr, fp, vr, vp) ->
                    let mem = pageAllocContiguousK 6
                    if kIsNull mem then kernelPanic "USB VFS memory"
                    kZero mem (6 * pageBytes)
                    vfsProc fr fp vr vp mem))
    putS "[USB] blk="
    putd usbPid
    putS " jfs="
    putd usbFsPid
    putS " vfs="
    putd vfsPid
    nl ()
    // --- VFS test ---
    let vfsTestPid = Rt.spawnWith "vfs-test" 0 (Rt.heapSize 0L<bytes>) 0L<bytes> (vfsReqRing, vfsRespRing) (fun (vfsReqRing, vfsRespRing) ->
        let vfsSend (msg: int) =
            let _ = ringTryWriteWake vfsReqRing msg
            sync (Recv vfsRespRing) 0
        // Helper: copy string bytes into msg payload at offset
        let copyName (msg: int) (off: int) (name: string) (len: int) =
            strCopyBytes name (kAdd (msgPayloadK msg) (off * 1<bytes>)) (len * 1<bytes>) |> ignore
        let mutable dataIno = 0
        let mutable helloIno = 0
        let mutable capId = 0
        let mutable appMount = 0

        // 1. Create /data dir (VFS_CREATE=4, mountId=0, dirIno=1, nameLen=4, type=2)
        let m1 = msgAlloc 28
        if m1 > 0 then
            msgWriteI32 m1 0 4
            msgWriteI32 m1 4 0
            msgWriteI32 m1 8 1
            msgWriteI32 m1 12 4
            msgWriteI32 m1 16 2
            copyName m1 20 "data" 4
            let r1 = vfsSend m1
            if r1 > 0 then
                if msgReadI32 r1 0 = 1 then dataIno <- msgReadI32 r1 4
                msgRelease r1
        putS "[VFS-T] mkdir /data ino="
        putd dataIno
        nl ()

        if dataIno > 0 then
            // 2. Define share label "app" on /data (VFS_DEFINE_SHARE=10)
            let m2 = msgAlloc 20
            if m2 > 0 then
                msgWriteI32 m2 0 10
                msgWriteI32 m2 4 0
                msgWriteI32 m2 8 dataIno
                msgWriteI32 m2 12 3
                copyName m2 16 "app" 3
                let r2 = vfsSend m2
                if r2 > 0 then
                    putS "[VFS-T] define_share="
                    putd (msgReadI32 r2 0)
                    nl ()
                    msgRelease r2

            // 3. Create /data/hello.txt (VFS_CREATE=4, type=1=file)
            let m3 = msgAlloc 32
            if m3 > 0 then
                msgWriteI32 m3 0 4
                msgWriteI32 m3 4 0
                msgWriteI32 m3 8 dataIno
                msgWriteI32 m3 12 9
                msgWriteI32 m3 16 1
                copyName m3 20 "hello.txt" 9
                let r3 = vfsSend m3
                if r3 > 0 then
                    if msgReadI32 r3 0 = 1 then helloIno <- msgReadI32 r3 4
                    msgRelease r3
            putS "[VFS-T] create hello.txt ino="
            putd helloIno
            nl ()

        if helloIno > 0 then
            // 4. Write "hello from vfs" (VFS_WRITE=3)
            let wdata = "hello from vfs"
            let m4 = msgAlloc 36
            if m4 > 0 then
                msgWriteI32 m4 0 3
                msgWriteI32 m4 4 0
                msgWriteI32 m4 8 helloIno
                msgWriteI32 m4 12 0
                msgWriteI32 m4 16 14
                copyName m4 20 wdata 14
                let r4 = vfsSend m4
                if r4 > 0 then
                    putS "[VFS-T] write="
                    putd (msgReadI32 r4 4)
                    nl ()
                    msgRelease r4

            // 5. Read back (VFS_READ=2)
            let m5 = msgAlloc 20
            if m5 > 0 then
                msgWriteI32 m5 0 2
                msgWriteI32 m5 4 0
                msgWriteI32 m5 8 helloIno
                msgWriteI32 m5 12 0
                msgWriteI32 m5 16 14
                let r5 = vfsSend m5
                if r5 > 0 then
                    let rst = msgReadI32 r5 0
                    let rlen = msgReadI32 r5 4
                    putS "[VFS-T] read="
                    if rst = 1 then
                        let rrp = kAdd (msgPayloadK r5) 8<bytes>
                        let mutable ri = 0
                        while ri < rlen do
                            putc (kRd8 rrp (ri * 1<bytes>))
                            ri <- ri + 1
                    else
                        putS "FAIL"
                    nl ()
                    msgRelease r5

            vfsTestHandles vfsReqRing vfsRespRing helloIno

        if dataIno > 0 && helloIno > 0 then
            // 6. SET_PERM p:app=READ on /data (VFS_SET_PERM=11)
            let m6 = msgAlloc 24
            if m6 > 0 then
                msgWriteI32 m6 0 11
                msgWriteI32 m6 4 0
                msgWriteI32 m6 8 dataIno
                msgWriteI32 m6 12 3
                msgWriteI32 m6 16 1
                copyName m6 20 "app" 3
                let r6 = vfsSend m6
                if r6 > 0 then
                    putS "[VFS-T] set_perm="
                    putd (msgReadI32 r6 0)
                    nl ()
                    msgRelease r6

            // 7. MAKE_CAP(root=/data, label="app") (VFS_MAKE_CAP=12)
            let m7 = msgAlloc 20
            if m7 > 0 then
                msgWriteI32 m7 0 12
                msgWriteI32 m7 4 0
                msgWriteI32 m7 8 dataIno
                msgWriteI32 m7 12 3
                copyName m7 16 "app" 3
                let r7 = vfsSend m7
                if r7 > 0 then
                    if msgReadI32 r7 0 = 1 then capId <- msgReadI32 r7 4
                    putS "[VFS-T] make_cap="
                    putd capId
                    nl ()
                    msgRelease r7

        if capId > 0 then
            // 8. MOUNT cap (VFS_MOUNT=13)
            let m8 = msgAlloc 12
            if m8 > 0 then
                msgWriteI32 m8 0 13
                msgWriteI32 m8 4 0
                msgWriteI32 m8 8 capId
                let r8 = vfsSend m8
                if r8 > 0 then
                    if msgReadI32 r8 0 = 1 then appMount <- msgReadI32 r8 4
                    putS "[VFS-T] mount="
                    putd appMount
                    nl ()
                    msgRelease r8

        if appMount > 0 && helloIno > 0 then
            // 9. Read via app mount (should succeed — READ allowed)
            let m9 = msgAlloc 20
            if m9 > 0 then
                msgWriteI32 m9 0 2
                msgWriteI32 m9 4 appMount
                msgWriteI32 m9 8 helloIno
                msgWriteI32 m9 12 0
                msgWriteI32 m9 16 14
                let r9 = vfsSend m9
                if r9 > 0 then
                    putS "[VFS-T] cap_read="
                    putd (msgReadI32 r9 0)
                    nl ()
                    msgRelease r9

            // 10. Write via app mount (should FAIL — only READ perm)
            let m10 = msgAlloc 28
            if m10 > 0 then
                msgWriteI32 m10 0 3
                msgWriteI32 m10 4 appMount
                msgWriteI32 m10 8 helloIno
                msgWriteI32 m10 12 0
                msgWriteI32 m10 16 5
                let wp = kAdd (msgPayloadK m10) 20<bytes>
                kWr8 wp 0<bytes> 104
                kWr8 wp 1<bytes> 97
                kWr8 wp 2<bytes> 99
                kWr8 wp 3<bytes> 107
                kWr8 wp 4<bytes> 0
                let r10 = vfsSend m10
                if r10 > 0 then
                    putS "[VFS-T] cap_write(deny)="
                    putd (msgReadI32 r10 0)
                    nl ()
                    msgRelease r10

        putS "[VFS-T] done\n"
    )
    putS "[VFS-T] pid="
    putd (int vfsTestPid)
    nl ()

let private usbFilesBoot (boot, usbPid) =
    let partition = sync (Recv boot) 0
    ringFree boot
    if partition > 0 then usbFilesMount (partition, usbPid)

for i = 0 to usbBuses.Length - 1 do
    let struct (msc, _) = usbBuses.[i]
    let req = ringCreate 16
    let boot = if i = 0 then ringCreate 4 else 0
    let wire child = Some (req, boot, usbMoveMsc msc child)
    let owner = spawnWithEndpointWiring "usb-blk" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire usbBlkProc
    if procIdentityPid owner = 0<pid> then kernelPanic "USB block adapter spawn"
    if boot <> 0 then
        let worker = Rt.spawnWith "usb-files" 0 (heapSize 1048576L<bytes>) 0L<bytes>
                         (boot, int (procIdentityPid owner)) usbFilesBoot
        if worker = 0<pid> then kernelPanic "USB boot mount process spawn"

// The graphics actor has distinct console, capture, audio and guest clients.
let private displayAudio =
    match hdaController with
    | Some _ -> displayAudioConnect ()
    | None -> struct (displayAudioAbsent, displayAudioAbsent)
pageInitPatWc ()
let private recPlan = recPrepare ()
let private panelEnabled = appDesktop && not rootEnv && not home && not directEditor && not engineScreen && not winProbe
let private appLaunchRing = if panelEnabled then ringCreate 16 else 0
let private browserNavRing = if panelEnabled then ringCreate 8 else 0
let private spareSsh = panelEnabled && not sshTerm
let private widgetLane =
    gpuWirePort true false false "Dinah" (if mixedDesktop then 1384 else 0) (if mixedDesktop then 610 else 0) widget
let private nativeLane = gpuWirePort true false false "F# sandbox" 360 0 rootPair
let private rootApps = if rootEnv && nativeApps then AppHost.wire () else struct ([||], [||])
let private initialLane =
    gpuWirePort true false false (if directEditor then "F# editor" else "Home")
        (if mixedDesktop then 8 else 0) (if mixedDesktop then 292 else 0) (home || directEditor)
let private webLane =
    gpuWirePort true false false "Browser"
        (if mixedDesktop then 1384 elif widget then 360 else 0) (if mixedDesktop then 776 else 0) web
let private containersLane =
    gpuWirePort true false false "Containers" 480 60 panelEnabled
let private dinahReplLane =
    gpuWirePort true false false "Dinah REPL" 240 180 panelEnabled
let private sshLane =
    gpuWirePort true false false "SSH Terminal" (if web then 420 else 0) 40 (sshTerm || spareSsh)
let private mobileHomeLane =
    gpuWirePort true false false "Mobile Home" 860 32 panelEnabled
let private mBrowserLane = gpuWirePort true false false "Browser" 0 0 panelEnabled
let private mContainersLane = gpuWirePort true false false "Containers" 0 0 panelEnabled
let private mDinahReplLane = gpuWirePort true false false "Dinah REPL" 0 0 panelEnabled
let private mSshLane = gpuWirePort true false false "SSH Terminal" 0 0 panelEnabled
let private fontPack = Fonts.readBootPack ()
let private readThemeName () : string =
    let key = fwcfgFind "opt/fsc/theme"
    if key = 0 then "wm2"
    else
        fwcfgSel key
        let tmp = pageAllocK ()
        if kIsNull tmp then "wm2"
        else
            let mutable n = 0
            let mutable done_ = false
            while not done_ && n < 63 do
                let b = fwcfgByte ()
                if b = 0 || b = 10 || b = 13 then done_ <- true
                else
                    kWr8 tmp (n * 1<bytes>) b
                    n <- n + 1
            let s = if n > 0 then strFromBytes tmp (n * 1<bytes>) else "wm2"
            pageFreeK tmp
            s
let private uiThemeName = readThemeName ()
let graphics =
    let struct (uiRegFont, uiBoldFont) =
        if fontPack = noFrozenBuf then struct (noFrozenBuf, noFrozenBuf)
        else
            match Fonts.openCatalog fontPack with
            | None -> struct (noFrozenBuf, noFrozenBuf)
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                match Fonts.defaultFace view with
                | None -> struct (noFrozenBuf, noFrozenBuf)
                | Some regInfo ->
                    let regBuf =
                        match Fonts.readFace view regInfo.Handle with
                        | Some bytes -> Fonts.freezeBytes bytes
                        | None -> noFrozenBuf
                    let boldBuf =
                        match Fonts.matchQuery view regInfo.Family 700 false with
                        | Some boldInfo ->
                            match Fonts.readFace view boldInfo.Handle with
                            | Some bytes -> Fonts.freezeBytes bytes
                            | None -> noFrozenBuf
                        | None -> noFrozenBuf
                    struct (regBuf, boldBuf)
    let struct (_, gpuAudio) = displayAudio
    let presentation =
        if fwcfgFind "opt/fsc/compblit-test" <> 0 then GpuSurfaceProof
        elif fwcfgFind "opt/fsc/compdemo" <> 0 then GpuCompositorDemo
        elif appDesktop || engineScreen || (winProbe && fwcfgFind "opt/fsc/win-left" <> 0) then GpuApplicationDesktop
        else GpuDemoDesktop
    let renderEnv = if fwcfgFind "opt/fsc/render-probe" <> 0 then BoxProbe.renderEnvironment () else None
    let struct (_, widgetServer) = widgetLane
    let struct (_, webServer) = webLane
    let ports =
        if widget && web then [| widgetServer; webServer |]
        elif widget then [| widgetServer |]
        elif web then [| webServer |]
        else [||]
    let struct (_, nativeServer) = nativeLane
    let struct (_, appServers) = rootApps
    let ports = if rootPair then Array.append ports [| nativeServer |] else Array.append ports appServers
    let struct (_, initial) = initialLane
    let ports = if home || directEditor then Array.append ports [| initial |] else ports
    let struct (_, sshServer) = sshLane
    let ports = if sshTerm || spareSsh then Array.append ports [| sshServer |] else ports
    let struct (_, containersServer) = containersLane
    let struct (_, dinahReplServer) = dinahReplLane
    let struct (_, mobileHomeServer) = mobileHomeLane
    let ports =
        if panelEnabled then Array.append ports [| containersServer; dinahReplServer; mobileHomeServer |]
        else ports
    let directApps = if rootEnv then 0L else appFile
    let recTrigger = match recPlan with Some p -> p.Trigger | None -> 0
    gpuStart desktopInputs consoleInput.Tx (recCaptureServer recPlan) gpuAudio firmware.Graphics guestDisplay0 guestDisplay1 mixedDesktop presentation renderEnv directApps ports uiRegFont uiBoldFont uiThemeName wallClock recTrigger appLaunchRing

// Start the namespace with separate clients for each role. A failed or absent
// namespace leaves the console its explicit FADT power fallback.
type private BootAcpiPorts =
    { Rtl: AcpiClient option; Igc: AcpiClient option; Buttons: AcpiClient option
      Ec: AcpiClient option; Console: AcpiClient option; ConsoleReady: AcpiReady option
      HvReady: AcpiReady option }
let acpiPowerHw = acpiPowerHardware ()
let private bootAcpi =
    let absent =
        { Rtl = None; Igc = None; Buttons = None; Ec = None; Console = None; ConsoleReady = None; HvReady = None }
    if acpiRsdp = acpiNone then absent
    else
        let rtl, rtlProvider = acpiPort AcpiRoute
        let igc, igcProvider = acpiPort AcpiRoute
        let buttons, buttonsProvider = acpiPort AcpiButtons
        let ec, ecProvider = acpiPort AcpiEmbeddedControl
        let console, consoleProvider = acpiPort AcpiPower
        let consoleReady, consoleObserver = acpiReadyPort ()
        let hvObserve = match hvInput with Some boot -> boot.Managed <> 0 || boot.Repeats > 1 | None -> false
        let hvReady, hvObserver = if hvObserve then acpiReadyPort () else None, None
        let bridges = Array.create 256 -1<bdf>
        let pin i =
            let bdf = pciEntBdf i
            let bus = pciSecBusOf i
            if bus > 0 && bridges.[bus] < 0<bdf> then bridges.[bus] <- bdf
            bdf, pciRd8 bdf 0x3D<regoff>
        let routes = { IsaGsi = acpiIsoGsi; Bridges = bridges; Pins = Array.init (pciCount ()) pin }
        let sci =
            { Ioapic = ioapicBaseM (); GsiBase = acpiIoapicGsiBase
              RedirMax = ioapicMaxRedir; IsaFlags = acpiIsoFlags }
        let ports = [| rtlProvider; igcProvider; buttonsProvider; ecProvider; consoleProvider |]
        let observers = [| consoleObserver; hvObserver |]
        let id = acpiStart acpiPowerHw routes sci (acpiRsdp, acpiDsdt, acpiFadt) ports observers
        if id = 0L<procidentity> then
            for port in [| rtl; igc; buttons; ec; console |] do acpiCloseClient port
            acpiCloseReady consoleReady
            acpiCloseReady hvReady
            absent
        else
            let consolePort, ready =
                match console, consoleReady with
                | Some _, Some _ -> console, consoleReady
                | _ ->
                    acpiCloseClient console
                    acpiCloseReady consoleReady
                    None, None
            { Rtl = rtl; Igc = igc; Buttons = buttons; Ec = ec; Console = consolePort
              ConsoleReady = ready; HvReady = hvReady }
let hvAcpiReady = bootAcpi.HvReady
#endif

// --- Wired network provider, NICs and clients ---
let network =
#if !NETWORK_PROBE
    match hvInput with
    | _ when homeLinux ->
        if fwcfgFind "opt/fsc/home-network" <> 0 then netBoot 2 false (hvBootNetForward 2)
        else netBoot 0 false None
    | Some boot when boot.Managed <> 0 -> netBoot 2 true (hvBootNetForward 2)
    | Some boot when boot.Mode = 2 || hvHasTestPayload boot.Media ->
        netBoot boot.Repeats false (hvBootNetForward boot.Repeats)
    | _ -> netBoot 0 false None
#else
    netBoot 0 false None
#endif
let vnetRestart = vnetBoot network.vnet network.vnetReplacement
e1000Boot network.e1000
#if !NETWORK_PROBE
rtlBoot network.rtl bootAcpi.Rtl
igcBoot network.igc bootAcpi.Igc
#else
rtlBoot network.rtl None
igcBoot network.igc None
#endif
#if TCP_PROBE
tcp6ProbeBoot network.probe network.probeWitness
#endif
#if !TCP_PROBE && !FIRMWARE_PROBE
ndTestBoot network.test network.dummy vnetRestart
#endif
#if NETWORK_PROBE && FIRMWARE_PROBE
do
    let firmware = wireFirmware 0 false
    let started = storageInitOutWired false 0 0L<sendendpoint> firmware.Storage
    startFirmwareTest started firmware.Test
    wifiBoot network.iwl network.mt network.wifi firmware.IntelWifi firmware.MediaTekWifi
#endif

#if !NETWORK_PROBE
let private audioGrants =
    match hdaController with
    | Some (struct (bdf, device)) ->
        let struct (audioServer, audioClient) = audioConnectionCreate ()
        let struct (hdaDisplay, _) = displayAudio
        let driver = hdaBoot audioServer hdaDisplay bdf device
        if driver <> 0L<procidentity> && hdaTest then
            let struct (gate, _) = audioTestGates
            hdaTestStart audioClient gate
            None, None
        elif driver <> 0L<procidentity> then
            match hvInput with
            | Some boot when boot.Sound <> 0 ->
                Some (hvSoundGrant audioClient (boot.Sound <> 3) (boot.Sound = 2) (boot.Sound >= 3)), None
            | _ when liveWeb -> None, Some (WebAudio.grant audioClient)
            | _ -> None, None
        else None, None
    | None -> None, None

let private hvAudio = fst audioGrants
let private browserAudio = snd audioGrants

// --- Spawn the ring-3 isolated proc (run by a native host proc) ---
// A private user mapping for the fault-containment test. The second process
// runs the normal hello ELF in a different address space at the same VA.
let faultProbeKey = fwcfgFind "opt/fsc/user-divide"
if faultProbeKey <> 0 then
    let root = umCreateAddressSpace ()
    let code = umNewTable ()
    let stack = umNewTable ()
    let entry = umUserWindowBase
    let stackVa = entry + 0x2000L<userva>
    // xor edx,edx; xor ecx,ecx; div ecx; ud2
    kWr64 code 0<bytes> 0x0B0FF1F7C931D231L
    umMapUserPage root entry (paddrOfKva code) 5L
    umMapUserPage root stackVa (paddrOfKva stack) userBoot.DataFlags
    let faultPid = spawnIsolated userBoot.Gate (paddrOfKva root) entry (stackVa + 4080L<userva>) userBoot.DataFlags
    if int faultPid = 0 then kernelPanic "user-divide spawn"
    putS "[RING3] divide pid="; putd (int faultPid); nl ()
let umHostPid = usermodeStartIsolated userBoot
umLatStart userBoot
if componentProbe then umComponentStart userBoot.Gate
// One immutable engine image for the initial browser and any launches from Home.
let private browserImage = if nativeWeb then BrowserApp.readGuest () else noFrozenBuf
let private decoderImage = if liveWeb || mediaProbe then Media.readGuest () else noFrozenBuf
let private browserCa = if liveWeb || vmLiveUrl then BrowserApp.readTrustAnchors () else noFrozenBuf
let private vmLiveImage = if vmLiveUrl then VmProbe.readImage () else noFrozenBuf
if mediaProbe then Media.bootProbe userBoot.Gate decoderImage
if sandboxProbe then SandboxProbe.run userBoot.Gate
if palProbe then
    let struct (pgElf, pgSize) = fwBootPages "opt/fsc/pal-guest" 256<pages>
    let palElf =
        if pgElf <> noFrozenBuf then pgElf
        elif pgSize = -1<bytes> then fwBootObject "opt/fsc/pal-guest" (256 * 4096)
        else noFrozenBuf
    let palSize = if palElf <> noFrozenBuf then bufFrozenLength palElf * 1<bytes> else 0<bytes>
    PalProbe.run userBoot.Gate palElf palSize
if vmProbe then VmProbe.run userBoot.Gate
if capBench then CapBench.run userBoot.Gate
if wasiProbe then WasiP2.bootProbe () |> ignore
if ntCapProbe then NtCapBridge.bootProbe () |> ignore
if pkgLoaderProbe then PkgLoaderProbe.bootProbe ()
if dinahShellProbe then DinahShell.bootProbe () |> ignore
if sshfsProbe then
    match SshFs.bootProbe () with
    | Ok msg -> putS msg; nl ()
    | Error e -> putS "[SSHFS] FAIL: "; putS e; nl ()
if vmLiveUrl && not rootEnv && not panelEnabled then
    let struct (client, _) = webLane
    BrowserApp.startVmLiveSized userBoot.Gate wallClock client network.web browserCa fontPack vmLiveImage (BrowserApp.readVmUrl ()) 800 590 browserNavRing |> ignore
elif web && not rootEnv && not panelEnabled then
    let struct (client, _) = webLane
    BrowserApp.startWithProfile userBoot.Gate wallClock client None browserImage
if sshTerm then
    match SshTermApp.readBootConfig () with
    | Some cfg ->
        let monoBuf =
            if fontPack = noFrozenBuf then noFrozenBuf
            else
                match Fonts.openCatalog fontPack with
                | Some cat -> SshTermApp.selectMonoFont (Fonts.grant cat (Fonts.filterByGenerics [Fonts.Monospace]))
                | None -> noFrozenBuf
        let struct (client, _) = sshLane
        let netOpt = if cfg.Host = "loopback" || cfg.Host = "demo" then None else Some network.web
        SshTermApp.start client netOpt monoBuf cfg |> ignore
        if monoBuf <> noFrozenBuf then bufFrozenRelease monoBuf
    | None -> ()
if panelEnabled && appLaunchRing <> 0 then
    let monoBuf =
        if fontPack = noFrozenBuf then noFrozenBuf
        else
            match Fonts.openCatalog fontPack with
            | Some cat -> SshTermApp.selectMonoFont (Fonts.grant cat (Fonts.filterByGenerics [Fonts.Monospace]))
            | None -> noFrozenBuf
    let defaultSshCfg =
        match SshTermApp.readBootConfig () with
        | Some cfg -> cfg
        | None ->
            { SshTerm.Config.defaultConfig with
                User = "rbt"
                Host = "10.0.100.2"
                Port = 22
                Cols = 90
                Rows = 26
                HostKeyPin = SshTerm.Config.PinnedSha256 "SHA256:28jRfUxugm29n2vPTlHoTPglExhcOPop//JhcA0nxc8"
                Auth = SshTerm.Config.PasswordAuth "rbtos" }
    let initialUrl = if vmLiveUrl then BrowserApp.readVmUrl () else "http://10.0.100.20:8080/"
    let struct (dWeb, _) = webLane
    let struct (dCtr, _) = containersLane
    let struct (dRepl, _) = dinahReplLane
    let struct (dSsh, _) = sshLane
    let struct (dMob, _) = mobileHomeLane
    let struct (mWebC, mWebS) = mBrowserLane
    let struct (mCtrC, mCtrS) = mContainersLane
    let struct (mReplC, mReplS) = mDinahReplLane
    let struct (mSshC, mSshS) = mSshLane
    let mobileServers = [| mWebS; mCtrS; mReplS; mSshS |]
    let launcherAbort child =
        endpointAbort child
        if browserCa <> noFrozenBuf then bufFrozenReclaim browserCa child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
        if monoBuf <> noFrozenBuf then bufFrozenReclaim monoBuf child
        if vmLiveImage <> noFrozenBuf then bufFrozenReclaim vmLiveImage child
    let launcherRun (dPorts: GpuPort[], mClients: GpuPort[], mServers: GpuServerPort[], ring, env: AppCatalog.HomeEnv, catalog: AppCatalog.Installation[], bootBrowser: bool) =
        // Convert pending shares from bootstrap into held grants so home-launcher
        // can re-share them onward to launched stateless app instances.
        if env.BrowserCa <> noFrozenBuf then bufFrozenTake env.BrowserCa |> ignore
        if env.FontPack <> noFrozenBuf then bufFrozenTake env.FontPack |> ignore
        if env.MonoFontBuf <> noFrozenBuf then bufFrozenTake env.MonoFontBuf |> ignore
        if env.VmImage <> noFrozenBuf then bufFrozenTake env.VmImage |> ignore
        let mutable running = true
        let launched = Array.create 8 false
        let mLaunched = Array.create 4 false
        // Home itself launches the initial Browser installation into its handed-in window.
        if bootBrowser && gpuPortAvailable dPorts.[0] then
            launched.[1] <- true
            match AppCatalog.findInstallation catalog AppCatalog.cmdBrowser with
            | Some inst -> AppCatalog.launch env inst dPorts.[0] inst.DefaultW inst.DefaultH [||] |> ignore
            | None -> ()
        while running do
            let cmd = syncUntil (Recv ring) deadlineNever
            if cmd = RING_CLOSED then running <- false
            elif cmd = AppCatalog.cmdBrowser && env.BrowserNavRing <> 0 then
                ringTryWriteWake env.BrowserNavRing 1 |> ignore
            elif cmd = AppCatalog.cmdContainers && not launched.[2] then
                launched.[2] <- true
                match AppCatalog.findInstallation catalog AppCatalog.cmdContainers with
                | Some inst -> AppCatalog.launch env inst dPorts.[1] inst.DefaultW inst.DefaultH [||] |> ignore
                | None -> ()
            elif cmd = AppCatalog.cmdDinahRepl && not launched.[3] then
                launched.[3] <- true
                match AppCatalog.findInstallation catalog AppCatalog.cmdDinahRepl with
                | Some inst -> AppCatalog.launch env inst dPorts.[2] inst.DefaultW inst.DefaultH [||] |> ignore
                | None -> ()
            elif cmd = AppCatalog.cmdSshTerm && not launched.[4] && gpuPortAvailable dPorts.[3] then
                launched.[4] <- true
                match AppCatalog.findInstallation catalog AppCatalog.cmdSshTerm with
                | Some inst -> AppCatalog.launch env inst dPorts.[3] inst.DefaultW inst.DefaultH [||] |> ignore
                | None -> ()
            elif cmd = AppCatalog.cmdMobileHome && not launched.[5] then
                launched.[5] <- true
                match AppCatalog.findInstallation catalog AppCatalog.cmdMobileHome with
                | Some inst -> AppCatalog.launch env inst dPorts.[4] inst.DefaultW inst.DefaultH mServers |> ignore
                | None -> ()
            elif cmd >= 100 && cmd < 104 then
                let s = cmd - 100
                if not mLaunched.[s] then
                    mLaunched.[s] <- true
                    let appCmd =
                        match s with
                        | 0 -> AppCatalog.cmdBrowser
                        | 1 -> AppCatalog.cmdContainers
                        | 2 -> AppCatalog.cmdDinahRepl
                        | _ -> AppCatalog.cmdSshTerm
                    match AppCatalog.findInstallation catalog appCmd with
                    | Some inst ->
                        let mEnv = { env with BrowserNavRing = 0 }
                        AppCatalog.launch mEnv inst mClients.[s] MobileHome.appW MobileHome.appH [||] |> ignore
                    | None -> ()
    let lid =
        spawnWithWiring "home-launcher" 0 (heapSize 8388608L<bytes>) 262144L<bytes>
            (fun child ->
                let bWeb = if vmLiveUrl then gpuMovePort dWeb child else gpuNoPort
                let bCtr = gpuMovePort dCtr child
                let bRepl = gpuMovePort dRepl child
                let bSsh = if spareSsh then gpuMovePort dSsh child else gpuNoPort
                let bMob = gpuMovePort dMob child
                let bMWeb = gpuMovePort mWebC child
                let bMCtr = gpuMovePort mCtrC child
                let bMRepl = gpuMovePort mReplC child
                let bMSsh = gpuMovePort mSshC child
                let movedServers = Array.map (fun s -> gpuDelegateServerPort s child) mobileServers
                let sharesOk =
                    (browserCa = noFrozenBuf || bufFrozenShare browserCa child) &&
                    (fontPack = noFrozenBuf || bufFrozenShare fontPack child) &&
                    (monoBuf = noFrozenBuf || bufFrozenShare monoBuf child) &&
                    (vmLiveImage = noFrozenBuf || bufFrozenShare vmLiveImage child)
                // network.web has ringUsedMem = 0 here because Home owns the initial Browser launch!
                let movedWeb = netMoveWebFactory network.web child false
                let mutable serversOk = true
                for i = 0 to mobileServers.Length - 1 do
                    if not (gpuServerPortMoved mobileServers.[i] movedServers.[i]) then serversOk <- false
                if not (gpuPortAvailable bCtr && gpuPortAvailable bRepl && gpuPortAvailable bMob && netWebFactoryValid movedWeb && sharesOk && serversOk) then None
                else
                    let env: AppCatalog.HomeEnv =
                        { Gate = userBoot.Gate
                          WallClock = wallClock
                          NetFactory = Some movedWeb
                          BrowserCa = browserCa
                          FontPack = fontPack
                          MonoFontBuf = monoBuf
                          VmImage = vmLiveImage
                          ContainersCfg = ContainersSvc.defaultConfig
                          SshCfg = defaultSshCfg
                          LaunchRing = appLaunchRing
                          BrowserNavRing = browserNavRing }
                    let catalog = AppCatalog.defaultInstallations initialUrl
                    Some ([| bWeb; bCtr; bRepl; bSsh; bMob |], [| bMWeb; bMCtr; bMRepl; bMSsh |], movedServers, appLaunchRing, env, catalog, vmLiveUrl))
            launcherRun launcherAbort
    if int64 lid = 0L then
        putS "[HOME-LAUNCHER] FAIL spawn\n"
    else
        putS "[HOME-LAUNCHER] ready\n"
    if monoBuf <> noFrozenBuf then bufFrozenRelease monoBuf
if dinahProbe && not rootEnv then
    let struct (client, _) = widgetLane
    ForeignApp.boot userBoot.Gate true client
if capsProbe then ForeignApp.boot userBoot.Gate false gpuNoPort
let private startPager diskBoot =
    let profile =
        if fwcfgFind "opt/fsc/engine" <> 0 then 10
        elif fwcfgFind "opt/fsc/pager-pair" <> 0 then 8
        elif fwcfgFind "opt/fsc/local-pager" <> 0 then 4
        else 0
    let limit = if profile = 10 then 16392<pages> elif profile = 8 then 4094<pages> else 34<pages>
    let struct (media, size) = fwBootPages "opt/fsc/pager" limit
    let left, right = if engineScreen then graphics.Guest0, graphics.Guest1 else gpuNoPort, gpuNoPort
    umPagerStart userBoot.Gate media size profile left right diskBoot
if pagerProbe && not ntDisksRequested then startPager None
if ntProbe then
    // RCS1 bundles three separately validated RBP images in one grant.
    let struct (media, size) = fwBootPages "opt/fsc/nt-pages" 8192<pages>
    umNtStart userBoot.Gate media size
if winProbe then
    let struct (left, leftSize) = fwBootPages "opt/fsc/win-left" 4094<pages>
    let struct (right, rightSize) = fwBootPages "opt/fsc/win-right" 4094<pages>
    if leftSize = 0<bytes> && rightSize = 0<bytes> then
        umWinStart userBoot.Gate graphics.Guest0 graphics.Guest1
    else
        // Epoch is an explicit launch input, never a clock-device handle.
        let key = fwcfgFind "opt/fsc/win-epoch"
        if key = 0 || leftSize <= 0<bytes> || rightSize <= 0<bytes> then kernelPanic "incomplete Windows launch grants"
        fwcfgSel key
        let mutable epoch = 0L<ms>
        for i = 1 to 13 do
            let digit = fwcfgByte () - 48
            if digit < 0 || digit > 9 then kernelPanic "bad Windows clock grant"
            epoch <- epoch * 10L + int64 digit * 1L<ms>
        if fwcfgByte () <> 0 then kernelPanic "oversized Windows clock grant"
        umWinAppStart userBoot.Gate graphics.Guest0 left leftSize epoch 1
        umWinAppStart userBoot.Gate graphics.Guest1 right rightSize epoch 2

// --- NVMe / AHCI storage: publish scan and firmware readiness on separate endpoints ---
type private StorageBoot = { Started: int; HvControl: EndpointCtl; HvReceive: RecvEndpoint }
let needHvScan = hvDiskNeedsScan hvDiskLabels
let private edu =
    let exclusive =
        match hvInput with
        | Some b -> b.Mode = 2 && b.Managed = 0 && not b.PciProfile && not ntDisksRequested && hvDiskLabels = (-1, -1, -1)
        | None -> false
    hvReserveEdu exclusive
let eduReserved = Option.isSome edu
let recVfsRing = ringCreate 4
let private storageBoot =
    let struct (ctl, tx, rx) =
        if needHvScan || ntDisksRequested then
            let struct (ctl, tx, rx) = endpointCreate 2
            if ctl = 0L<endpointctl> then kernelPanic "guest storage scan endpoint"
            struct (ctl, tx, rx)
        else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    let started = storageInitOutWired eduReserved (BtUsb.storageHandoff recVfsRing btVfsRing) tx firmware.Storage
    if ntDisksRequested then
        if started = 0 then
            endpointRevoke ctl |> ignore
            kernelPanic "NT disk storage provider unavailable"
        let first = hvDiskLabel "opt/fsc/nt/disk0"
        let second = hvDiskLabel "opt/fsc/nt/disk1"
        let labels = first, second, -1
        if first <= 0 || second <= 0 then
            hvDiskReleaseLabels labels
            endpointRevoke ctl |> ignore
            kernelPanic "invalid NT disk labels"
        // The scheduler has not started. Only the page owner can await
        // scan publication; give it the one-shot receive right and labels.
        startPager (Some (labels, rx))
    if needHvScan then { Started = started; HvControl = ctl; HvReceive = rx }
    else { Started = started; HvControl = 0L<endpointctl>; HvReceive = 0L<recvendpoint> }
if home || directEditor then
    if (home && directEditor) || nativeApps || (rootEnv && (widget || web)) then kernelPanic "choose one initial app"
    let struct (client, _) = initialLane
    let installs =
        if rootEnv then Some (RootEnv.installations (fwcfgFind "opt/fsc/revoke-document" <> 0) (fwcfgFind "opt/fsc/root-resource" <> 0))
        else None
    let linux = if homeLinux then HvCompose.linux hvInput hvDiskLabels storageBoot.HvReceive network.guests else None
    let grants: WebHost.Grants option =
        if liveWeb then Some { Network = network.web; Decoder = decoderImage; TrustAnchors = browserCa; Audio = browserAudio }
        else None
    Home.start client directEditor installs userBoot.Gate linux browserImage grants wallClock initialFreePages
elif rootEnv then
    if storageBoot.Started = 0 then kernelPanic "root storage unavailable"
    if (if rootPair then 1 else 0) + (if web then 1 else 0) + (if nativeApps then 1 else 0) <> 1 then
        kernelPanic "choose one root desktop"
    let memory = fwcfgFind "opt/fsc/ephemeral" <> 0
    if rootPair then
        let struct (left, _) = widgetLane
        let struct (right, _) = nativeLane
        RootEnv.startPair userBoot.Gate left right
    elif web then
        let struct (client, _) = webLane
        RootEnv.startBrowser userBoot.Gate wallClock client memory browserImage
    else
        let struct (clients, _) = rootApps
        RootEnv.startApps clients (AppHost.readPages appFile) memory (fwcfgFind "opt/fsc/revoke-document" <> 0)
if not (rootEnv && web) then bufFrozenRelease browserImage
bufFrozenRelease decoderImage
bufFrozenRelease browserCa
bufFrozenRelease fontPack
bufFrozenRelease vmLiveImage
let recTriggerRing = recBoot recPlan recVfsRing
startFirmwareTest storageBoot.Started firmware.Test

// --- Wi-Fi: wired control, network and per-radio firmware clients ---
wifiBoot network.iwl network.mt network.wifi firmware.IntelWifi firmware.MediaTekWifi

// --- Boot APs ---
bootAPs ()

// --- SMP test: processes that yield to exercise AP scheduling ---
let mutable si = 0
while si < 4 do
    let target = si % smpCpusOnline
    let p = Rt.spawnProc "smp-test" target (heapSize 0L<bytes>) 0L<bytes> (fun () ->
        let mutable j = 0
        while j < 3 do
            yield_ ()
            j <- j + 1
    )
    putS "[SMP-T] pid="
    putd (int p)
    nl ()
    si <- si + 1

// --- PS/2 keyboard, console input, graphics controls and power fallback ---
let conPid =
    conStart (ps2BootWiring (desktopInput || fwcfgFind "opt/fsc/ps2-mouse" <> 0)) ps2Input.Tx consoleInputs graphics.Console
        bootAcpi.Console bootAcpi.ConsoleReady (Some acpiPowerHw)
putS "[CON] console pid="
putd (int conPid)
putS " (type help + Enter)\n"
if fwcfgFind "opt/fsc/ipc-bench" <> 0 then IpcBench.ipcBenchBoot smpCpusOnline
if fwcfgFind "opt/fsc/mbench" <> 0 then
    let benchPid = spawnProc "heapbench" 0 (heapSize 1048576L<bytes>) 0L<bytes> rtNativeHeapBenchWorker
    if int benchPid = 0 then kernelPanic "native heap benchmark spawn"

// --- HID-over-I2C touchpad and ACPI embedded controller / buttons ---
tpdStart touchpadInput.Tx
ecStart bootAcpi.Ec
btnStart buttonInput.Tx bootAcpi.Buttons

if fwcfgFind "opt/fsc/buf-regions" <> 0 then bufRegionTestBoot ()
if fwcfgFind "opt/fsc/facet-lab" <> 0 then FacetLab.boot ()
if fwcfgFind "opt/fsc/app-probe" <> 0 then AppProbe.boot ()
if fwcfgFind "opt/fsc/box" <> 0 then BoxProbe.boot ()

// --- Hypervisor: a VMM proc per guest, only with fw_cfg opt/fsc/hv (track H) ---
hvNetTestBoot network.hvTest0 network.hvTest1
let private hvLaunched =
    if homeLinux then true
    elif needHvScan && storageBoot.Started = 0 then
        hvDiskReleaseLabels hvDiskLabels
        match hvInput with
        | Some boot -> hvReleaseBootMedia boot.Media
        | None -> ()
        putS "[HV] storage provider unavailable\n"
        false
    else
        let primary, secondary =
            if mixedDesktop then graphics.Linux, gpuNoPort
            else graphics.Guest0, graphics.Guest1
        HvCompose.launch hvInput hvDiskLabels hvCowRollback storageBoot.HvReceive hvAcpiReady network.guests
                         primary secondary recTriggerRing edu
                         (if operatorProbe then Some userBoot.Gate else None) hvAudio
if needHvScan && not hvLaunched then endpointRevoke storageBoot.HvControl |> ignore


// --- Crash tests (QEMU fw_cfg opt/fsc/debug) ---
let debugMode = fwcfgDebugMode ()
if debugMode <> 0 then
    putS "[DEBUG] opt/fsc/debug="
    putc debugMode
    nl ()
    if debugMode >= 0x41 && debugMode <= 0x5A then
        let _ = Rt.spawnWith "crash" 0 (heapSize 0L<bytes>) 0L<bytes> debugMode debugCrashProc
        ()
    else
        debugCrash debugMode

#endif
// The runtime restores the idle stack before publishing the next process state.
let kernelSchedule () : int64 =
    // Refer to the module's boot results: RBT triggers value initializers on
    // a value read, not on a call to a function defined in the module.
    if int rtCheckPid = 0 || int pid1 = 0 || int pid2 = 0 then kernelPanic "boot worker spawn"
    putS "[RBT] dispatch\n"
    procSchedule 0
    0L

#if !NETWORK_PROBE
let main () : int64 =
    churnStart ()
    irqStormStart stormLevel
    syncWrapStart ()
    syncHogStart ()
    apSignalReady ()
    pageGuardTestStart ()
    lineTestStart ()
    dmaWmb ()
    putS "[RBT] Ready.\n"
    kernelSchedule ()
#endif
