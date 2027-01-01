[<AutoOpen>]
module Kernel

// ============================================================================
// Kernel main
// ============================================================================

// --- Early GOP progress milestones (160x16 blocks at top of screen) ---
let private earlyGopBar (slot: int) (rgb: int) =
    if rtGopOk () then
        let fb = int64 (bootGopFb ())
        let w = int (bootGopW ())
        let h = int (bootGopH ())
        let stride = int (bootGopStride ())
        if fb <> 0L && w >= (slot + 1) * 160 && h >= 16 && stride >= w * 4 then
            let baseX = int64 (slot * 160 * 4)
            let mutable y = 0
            while y < 16 do
                let row = fb + int64 (y * stride) + baseX
                let mutable x = 0
                while x < 160 do
                    Raw.wr32 (row + int64 (x * 4)) rgb
                    x <- x + 1
                y <- y + 1

// --- Init UART ---
uartInit ()
// A direct VMM boot has a UART, a LAPIC and one vCPU, but no firmware, legacy
// PIC/PIT, IOAPIC or PCI. Check its handoff before anything reads the memory map.
let private nativeGuest = bootNative ()
if nativeGuest then
#if NETWORK_PROBE
    kernelPanic "[RBT-NATIVE] unsupported by network probe kernels"
#endif
    let fault = bootNativeFault ()
    if fault.Length <> 0 then kernelPanic fault
logEarlyInit ()
earlyGopBar 2 0x00FFCC00 // yellow: kernel entry / UART ready
putS "[RBT] "
putS "Booting...\n"
if nativeGuest then putS "[RBT-NATIVE] kernel\n"

// --- Disable legacy PIC ---
if not nativeGuest then
    picDisable ()
    putS "[PIC] Disabled\n"

// --- ACPI: MADT (CPUs, LAPIC/IOAPIC) and MCFG (PCIe ECAM) before any PCI use ---
let bootPciEcam =
    if nativeGuest then
        bootInfoInit ()
        None
    else acpiInit ()
earlyGopBar 3 0x00FF6600 // orange: ACPI ready

// --- Init page allocator ---
rtMemoryInit (pageInit ())
earlyGopBar 4 0x0033FF33 // green: page allocator ready
let private initialFreePages = pageFreeCount ()
putS "[PAGE] "
putd (pageFreeCount ())
putS " free pages\n"

if nativeGuest then
    // An ordinary live journal: 64 KiB of text, then 1024 32-byte records.
    let ring = pageAllocContiguousK 24
    if ring = kptrNull then kernelPanic "[RBT-NATIVE] no log ring"
    kZero ring (24 * pageBytes)
    logRingSize <- 65536
    logRingBase <- ring
    logRecordCount <- 1024
    logRecordBase <- kAdd ring 65536<bytes>
    logAdoptEarly ()
else
    // --- PCI device table: every bus, unconfigured bridges numbered (pci_enum.fs) ---
    pciEnumInit ()
    earlyGopBar 5 0x00FF33CC // magenta: PCI enum ready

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

    // --- BGA framebuffer (legacy x86, before GPU abstraction takes over) ---
    if not ArchHw.isArm64 then
        bgaFind ()
        if bgaFound = 1 then
            putS "[VGA] bar0="
            putxL (int64 bgaFb)
            nl ()

    // --- Init generalized virtqueue context (needed before SCSI/NET init) ---
    vqCtxInit ()

    // --- Find and init legacy virtio-scsi ---
    if not ArchHw.isArm64 then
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
// The inventory may read host-only power MSRs, which a VMM need not emulate.
if not nativeGuest then CpuInfo.printBootInventory ()
ArchIrq.bspEarlyInit nativeGuest
procInit (if nativeGuest then int (bootNativeTscHz () / 1000000L) else int (procPitTicks () / 10000L<tsc>))
if logRingPosSlot <> kptrNull then kWr64 logRingPosSlot 24<bytes> lyrTimeTscPerUs
rtConsoleInit ()
pcidInit ()
fpuLazyInit 0xF2<vector>
putS "[CPU] pcid="; putd (if pcidEnabled () then 1 else 0)
putS " invpcid="; putd (if invpcidEnabled () then 1 else 0)
putS " lazy-fpu=1\n"
#if !NETWORK_PROBE
// The native guest ends here: everything below assumes fw_cfg or devices. Faults
// keep the serial-only report, which halts instead of polling a PS/2 keyboard.
// The ring-3 gate replaces IDT entries, so install it before interrupts are on.
// NativeGuest.start spawns its procs on that gate.
if nativeGuest then
    let nativeUser = usermodeInit true 0 false
    hwEnableInterrupts ()
    procEnableHaltIdle ()
    pageGuardShootdownInit 0xF1<vector>
    if procBlock () = kptrNull then kernelPanic "[RBT-NATIVE] no process block"
    NativeGuest.start nativeUser.Gate
    putS "[RBT-NATIVE] dispatch\n"
    procSchedule 0
    kernelPanic "[RBT-NATIVE] scheduler returned"
LogCrash.init ()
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
let private pwaUrl = fwcfgFind "opt/fsc/pwa-url" <> 0
let private web = fwcfgFind "opt/fsc/browser" <> 0 || vmLiveUrl || pwaUrl
let private home = fwcfgFind "opt/fsc/home" <> 0
let private directEditor = fwcfgFind "opt/fsc/direct-editor" <> 0
let private sshTerm = fwcfgFind "opt/fsc/ssh-target" <> 0
let private dualGpuDemo = BootExt.dualGpu.IsSome && fwcfgFind "opt/fsc/gpu-dual-demo" <> 0
let private bareMetalDesktop = fwcfgPresent () = 0 || fwcfgFind "opt/rbt-os/desktop-home" <> 0
let private appDesktop = bareMetalDesktop || nativeApps || widget || web || home || directEditor || sshTerm || dualGpuDemo
let private desktopHome = appDesktop && not nativeApps && not dualGpuDemo && not rootEnv && not home && not directEditor && not engineScreen && not winProbe
// An enrolled Desktop Home renders only with the signed worker of its running
// generation. The render probes and GPU demos keep their explicit fw_cfg worker.
let private installedDesktop =
    desktopHome && BootExt.renderEnrolled () &&
    fwcfgFind "opt/fsc/render-probe" = 0 && fwcfgFind "opt/rbt-os/native-window" = 0 &&
    fwcfgFind "opt/fsc/compblit-test" = 0 && fwcfgFind "opt/fsc/compdemo" = 0
let private capsProbe = fwcfgFind "opt/fsc/caps" <> 0
let private homeGuest = home && (fwcfgFind "opt/fsc/home-nt" <> 0 || fwcfgFind "opt/fsc/home-dinah" <> 0)
let private nativeWeb = (web || home) && fwcfgFind "opt/fsc/browser-image" <> 0
let private liveWeb = nativeWeb && home && fwcfgFind "opt/fsc/browser-live" <> 0
let private mediaProbe = fwcfgFind "opt/fsc/media-probe" <> 0
let private userProcessProbe = fwcfgFind "opt/fsc/user-process-probe" <> 0
let private palProbe = fwcfgFind "opt/fsc/pal-probe" <> 0
let private vmProbe = fwcfgFind "opt/fsc/vm-probe" <> 0
let private capBench = fwcfgFind "opt/fsc/cap-bench" <> 0
let private ntCapProbe = fwcfgFind "opt/fsc/nt-cap-probe" <> 0
let private pkgLoaderProbe = fwcfgFind "opt/fsc/pkg-loader-probe" <> 0
let private dinahShellProbe = fwcfgFind "opt/fsc/dinah-shell-probe" <> 0
let private dinahRboProbe = fwcfgFind "opt/fsc/dinah-rbo-probe" <> 0
let private sshfsProbe = fwcfgFind "opt/fsc/sshfs-probe" <> 0
let private wallClock =
    if bareMetalDesktop || home || web || dualGpuDemo || engineScreen then
        let archWall = ArchBoot.wallClockSeconds ()
        if archWall > 0L then archWall else BootExt.bootClock (ioPortOf 0x70)
    else 0L
if wallClock > 0L then ClockPage.setWallUnixNs (wallClock * 1000000000L)
let private bootTests = stormLevel > 0 || fwcfgFind "opt/fsc/boot-tests" <> 0 || fwcfgFind "opt/fsc/user-divide" <> 0
let private userBoot = usermodeInit (capsProbe || dinahProbe || componentProbe || pagerProbe || operatorProbe || ntProbe || winProbe || homeGuest || nativeWeb || mediaProbe || userProcessProbe || palProbe || dualGpuDemo || vmProbe || vmLiveUrl || pwaUrl || capBench || installedDesktop) stormLevel bootTests
ArchHv.reportBootStatus ()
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
#if ARM64
// On Apple M1 HVF, QEMU traps WFI and can stall across multi-second CNTP_TVAL_EL0
// physical-timer re-arms; keep ARM64 on the tick-exact cooperative yield-idle loop
// so ClockPage, VirtIO-Input polling, and Win64 timers stay sub-millisecond responsive.
putS "[RBT] ARM64 cooperative yield-idle enabled\n"
if PvgMetal.init () then
    PvgMetal.runLiveProof () |> ignore
#else
procEnableHaltIdle ()
putS "[RBT] tickless LAPIC HLT idle enabled\n"
#endif
pageGuardShootdownInit 0xF1<vector>
#if !NETWORK_PROBE
if fwcfgFind "opt/fsc/idle-test" <> 0 then
    idleProbe ()
    procSchedule 0
let private powerSuspendBoot () : PowerS3.S3Boot =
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
    PowerS3.startLiveSuspendTest boot ids scratch (ps2BootWiring false)
    putS "[RBT] Ready.\n[RBT] dispatch\n"
    procSchedule 0
if fwcfgFind "opt/fsc/rtc-s3" <> 0 then
    if acpiCpuCount <> 1 then kernelPanic "S3 boot test requires one CPU"
    PowerS3.bootSuspendTest (powerSuspendBoot ())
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
if not ArchHw.isArm64 then PowerS3.bootWakeTest (ioPortOf 0x70)
#else
let private bootTests = true
#endif
// rt.fs check on the BSP; also sets up rt's area (procBlock) before any AP or proc runs
putS "[RT] BSP: selfPid="
putd (int (selfPid ()))
if procBlock () <> kptrNull then putS " procBlock ok\n" else putS " procBlock NULL\n"
let rtCheckProc () =
    let fast = procBlock ()
    if fast <> kptrNull && fast = procBlock () && fast = procBlockOf (selfPid ()) then putS "[RT] proc block ok\n"
    else putS "[RT] proc block MISMATCH\n"
if bootTests && spawnProc "rtcheck" 0 (heapSize 0L<bytes>) 0L<bytes> rtCheckProc = 0<pid> then kernelPanic "rtcheck spawn"

#if !NETWORK_PROBE
// Guest-side VirtIO 1.2 PCI drivers (virtio-rng, virtio-balloon, virtio-snd, virtio-fs):
// discover explicit BDF grants during boot composition and hand only attenuated
// per-device VirtioTransport capabilities to a tiny Ring-0 driver process.
let private guestVirtioPutBdf (bdf: Bdf) =
    putd (bdfBus bdf); putc 58; putd (bdfDev bdf); putc 46; putd (bdfFn bdf)

let private guestVirtioProbeWorker (rngBdf: Bdf option, balBdf: Bdf option, sndBdf: Bdf option, fsBdf: Bdf option) =
    match rngBdf with
    | Some bdf ->
        match VirtioRng.Transport.openModernPciTransport bdf VirtioRng.VIRTIO_ID_RNG 8 1 with
        | Some tr ->
            let pool = VirtioRng.createCsprngPool ()
            match VirtioRng.init tr pool with
            | VirtioRng.Transport.Ok dev ->
                putS "[VIRTIO-RNG] ready bdf="; guestVirtioPutBdf bdf
                putS " q0="; putd dev.QueueSize
                putS " seeded="; putd (int dev.BytesReceived); putS "B\n"
            | VirtioRng.Transport.Err msg ->
                putS "[VIRTIO-RNG] init failed: "; putS msg; nl ()
        | None ->
            putS "[VIRTIO-RNG] missing modern PCI caps bdf="; guestVirtioPutBdf bdf; nl ()
    | None -> ()

    match balBdf with
    | Some bdf ->
        match VirtioRng.Transport.openModernPciTransport bdf VirtioBalloon.VIRTIO_ID_BALLOON 9 5 with
        | Some tr ->
            let pages = VirtioBalloon.createKernelPagePool initialFreePages 512
            match VirtioBalloon.init tr pages with
            | VirtioRng.Transport.Ok dev ->
                let reported =
                    if VirtioBalloon.hasFreePageReporting dev then
                        match VirtioBalloon.reportFreePages dev 8 with
                        | VirtioRng.Transport.Ok n -> n
                        | VirtioRng.Transport.Err _ -> -1
                    else 0
                let statsOk =
                    if VirtioBalloon.hasStatsVq dev then
                        match VirtioBalloon.publishStats dev with
                        | VirtioRng.Transport.Ok n -> n
                        | VirtioRng.Transport.Err _ -> 0
                    else 0
                putS "[VIRTIO-BALLOON] ready bdf="; guestVirtioPutBdf bdf
                putS " feat="; putxL (int64 dev.Features)
                putS " reporting="; putd (if VirtioBalloon.hasFreePageReporting dev then 1 else 0)
                putS " reported="; putd reported
                putS " stats="; putd statsOk; nl ()
            | VirtioRng.Transport.Err msg ->
                putS "[VIRTIO-BALLOON] init failed: "; putS msg; nl ()
        | None ->
            putS "[VIRTIO-BALLOON] missing modern PCI caps bdf="; guestVirtioPutBdf bdf; nl ()
    | None -> ()

    match sndBdf with
    | Some bdf ->
        match VirtioRng.Transport.openModernPciTransport bdf VirtioSnd.VIRTIO_ID_SND 14 4 with
        | Some tr ->
            match VirtioSnd.init tr with
            | VirtioRng.Transport.Ok dev ->
                putS "[VIRTIO-SND] ready bdf="; guestVirtioPutBdf bdf
                putS " jacks="; putd dev.JackCount
                putS " streams="; putd dev.StreamCount
                putS " chmaps="; putd dev.ChmapCount; nl ()
            | VirtioRng.Transport.Err msg ->
                putS "[VIRTIO-SND] init failed: "; putS msg; nl ()
        | None ->
            putS "[VIRTIO-SND] missing modern PCI caps bdf="; guestVirtioPutBdf bdf; nl ()
    | None -> ()

    match fsBdf with
    | Some bdf ->
        match VirtioRng.Transport.openModernPciTransport bdf VirtioFs.VIRTIO_ID_FS 18 2 with
        | Some tr ->
            match VirtioFs.init tr with
            | VirtioRng.Transport.Ok dev ->
                putS "[VIRTIO-FS] ready bdf="; guestVirtioPutBdf bdf
                putS " tag="; putS dev.Tag
                putS " queues="; putd dev.NumRequestQueues
                putS " dax="; putd (if dev.DaxSupported then 1 else 0); nl ()
            | VirtioRng.Transport.Err msg ->
                putS "[VIRTIO-FS] init failed: "; putS msg; nl ()
        | None ->
            putS "[VIRTIO-FS] missing modern PCI caps bdf="; guestVirtioPutBdf bdf; nl ()
    | None -> ()

do
    let mutable rngBdf : Bdf option = None
    let mutable balBdf : Bdf option = None
    let mutable sndBdf : Bdf option = None
    let mutable fsBdf : Bdf option = None
    for i = 0 to pciCount () - 1 do
        let subsysDev = (pciSubsysOf i >>> 16) &&& 0xFFFF
        let vid = virtioPciDeviceId (pciVendorOf i) (pciDeviceOf i) subsysDev
        if vid = VirtioRng.VIRTIO_ID_RNG && Option.isNone rngBdf then rngBdf <- Some (pciEntBdf i)
        elif vid = VirtioBalloon.VIRTIO_ID_BALLOON && Option.isNone balBdf then balBdf <- Some (pciEntBdf i)
        elif vid = VirtioSnd.VIRTIO_ID_SND && Option.isNone sndBdf then sndBdf <- Some (pciEntBdf i)
        elif vid = VirtioFs.VIRTIO_ID_FS && Option.isNone fsBdf then fsBdf <- Some (pciEntBdf i)
    if Option.isSome rngBdf || Option.isSome balBdf || Option.isSome sndBdf || Option.isSome fsBdf then
        spawnWith "virtio-guest" 0 (heapSize 262144L<bytes>) 0L<bytes> (rngBdf, balBdf, sndBdf, fsBdf) guestVirtioProbeWorker |> ignore
#endif

// One-shot legacy virtio-blk diagnostic. Slot 0 is private to this probe.
let private blkReadBootSector io irq route request =
    // The zeroed header requests VIRTIO_BLK_T_IN, sector 0.
    let data = kAdd request 16<bytes>
    let status = kAdd data sectorBytes
    kWr8 status 0<bytes> 0xFF
    let head = vqAllocDescQ 0
    let body = vqAllocDescQ 0
    let tail = vqAllocDescQ 0
    vqSetDescChainD 0 head (dmaOfKva request) 16<bytes> 0 body
    vqSetDescChainD 0 body (dmaOfKva data) sectorBytes 2 tail
    vqSetDescD 0 tail (dmaOfKva status) 1<bytes> 2
    let event = WaitIrq irq
    let deadline = deadlineInMs 1000L<ms>
    vqPushAvail 0 head
    ioWr16 io 0x10<regoff> 0
    // One chain, at most one completion per wake. Shared INTx can be
    // unrelated; acknowledge the device before rearming the level line.
    let mutable used = vqPollUsed 0
    while used = -1 && not (deadlinePassed deadline) do
        syncUntil event deadline |> ignore
        if route >= 0 then
            ioRd8 io 0x13<regoff> |> ignore
            ioapicRearmIntx route irq
        used <- vqPollUsed 0
    if used <> head || vqUsedLenQ 0 <> int sectorBytes + 1 || kRd8 status 0<bytes> <> 0 then
        putS "[BLK] Read failed\n"
    else
        putS "[BLK] Sector 0: "
        let mutable i = 0
        while i < 16 do
            putx8 (kRd8 data (i * 1<bytes>))
            putc 32
            i <- i + 1
        nl ()
        if kRd16 data 510<bytes> = 0xAA55 then putS "[BLK] Valid boot sig\n"
        else putS "[BLK] No boot sig\n"

let private blkBootProbe (b: Bdf) =
    let bar = pciBarOf b 0
    let io = barPort bar
    if not (barIsIo bar) || int io = 0 then putS "[BLK] No legacy I/O BAR\n"
    else
        putS "[BLK] Found bar0="
        putx32 (int io)
        nl ()
        pciIntxDisable b
        pciEnable b true true true
        ioWr8 io 0x12<regoff> 0
        ioWr8 io 0x12<regoff> 1
        ioWr8 io 0x12<regoff> 3
        ioWr32 io 0x04<regoff> 0
        let size = vqInitQueue 0 (int io) 0
        putS "[BLK] Queue sz="
        putd size
        nl ()
        let request = if size >= 3 then vqAllocPages 1<pages> else kptrNull
        let irq = irqWaitAlloc ()
        let mutable msix = false
        if request = kptrNull then putS "[BLK] No queue or memory\n"
        else
            if msixOn b then
                msixSetVector b 0 (irqWaitVector irq) bspLapicId
                ioWr16 io 0x16<regoff> 0
                msix <- ioRd16 io 0x16<regoff> = 0
                if not msix then msixReset b |> ignore
            let route = if msix then -1 else pciIntxRoute None b
            if msix || (route >= 0 && ioapicBindIntx route irq) then
                if not msix then pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
                ioWr8 io 0x12<regoff> 7
                blkReadBootSector io irq route request
                if not msix then
                    pciIntxDisable b
                    ioRd8 io 0x13<regoff> |> ignore
                    ioapicUnbindIntx route irq
            else putS "[BLK] No interrupt route\n"
        if msix then msixMaskEntry b 0 true
        ioWr8 io 0x12<regoff> 0
        pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
        // A timeout does not return DMA ownership. Release the entire
        // chain and ring only after the device confirms reset.
        let stopped = ioRd8 io 0x12<regoff> = 0
        if stopped then
            if msix then msixReset b |> ignore
            if request <> kptrNull then pageFreeK request
            if size > 0 then
                pageFreeContiguousK (vqGetK 0 vqfDescBase) (vqPages size (vqUsedOff size))
                kZero (vqCtxK 0) vqCtxStride
        else putS "[BLK] Reset unconfirmed; retaining DMA\n"
        irqWaitFree irq (stopped || not msix) |> ignore

if bootTests then
    let i = pciFindId 0x1AF4 0x1001 0
    if i < 0 then putS "[BLK] Not found\n"
    elif Rt.spawnWith "blk-test" 0 (heapSize 0L<bytes>) 0L<bytes> (pciEntBdf i) blkBootProbe = 0<pid> then
        kernelPanic "blk test spawn"
putS "[SMP] Per-CPU init\n"

// --- Init timer queue ---

logPrintPrevious 12   // last lines of the previous boot (e.g. its panic), on screen too

#if !NETWORK_PROBE || FIRMWARE_PROBE
type private FirmwareBoot =
    { Bluetooth: FwPort[]; Graphics: FwPort; IntelWifi: FwPort; MediaTekWifi: FwPort; RealtekWifi: FwPort; BroadcomWifi: FwPort
      FontHome: FwPort; FontApps: FwPort; DriverLoader: FwPort
      Test: (FwPort * FwPort) option; Storage: SendEndpoint; UsbStorage: SendEndpoint[] }

// Each consumer has its own endpoint and filename policy.
let private wireFirmware bluetoothCount withGraphics =
    let bluetooth = Array.init bluetoothCount (fun _ -> fwLink ())
    let gpu = if withGraphics then Some (fwLink ()) else None
    let struct (iwl, iwlService) = fwLink ()
    let struct (mt, mtService) = fwLink ()
    let struct (rtw, rtwService) = fwLink ()
    let struct (brcm, brcmService) = fwLink ()
    let struct (fontHome, fontHomeService) = fwLink ()
    let struct (fontApps, fontAppsService) = fwLink ()
    let struct (driverLoader, driverLoaderService) = fwLink ()
    let test =
        if fwcfgFind "opt/fsc/fw-selftest" <> 0 then
            let struct (primary, first) = fwLink ()
            let struct (peer, second) = fwLink ()
            Some (primary, peer, first, second)
        else None
    let bluetoothNames =
        [| "intel/ibt-0040-0041.sfi"; "intel/ibt-0040-0041.ddc"
           "mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin" |]
    let struct (storage, usbStorage) =
        fwsvcStart
            [| for struct (_, service) in bluetooth do yield service, bluetoothNames
               match gpu with
               | Some (struct (_, service)) -> yield service, [| "i915/adlp_guc_70.bin"; "i915/tgl_huc.bin" |]
               | None -> ()
               yield iwlService, [| "iwlwifi-so-a0-gf-a0-89.ucode"; "iwlwifi-so-a0-gf-a0.pnvm"
                                    "iwlwifi-ty-a0-gf-a0-89.ucode"; "iwlwifi-ty-a0-gf-a0.pnvm"
                                    "iwlwifi-cc-a0-77.ucode"; "iwlwifi-8000C-36.ucode"; "iwlwifi-8265-36.ucode"
                                    "iwlwifi-7265D-29.ucode" |]
               yield mtService, [| "mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin"; "mediatek/WIFI_RAM_CODE_MT7922_1.bin" |]
               yield rtwService, [| "rtw88/rtw8822b_fw.bin" |]
               yield brcmService, [| "brcm/brcmfmac43602-pcie.bin" |]
               yield fontHomeService, [| "fonts.rbtf"; "prism.rbta"; "sumi.rbta"; "solstice.rbta" |]
               yield fontAppsService, [| "fonts.rbtf" |]
               yield driverLoaderService, DriverLoader.driverStoreAllowList
               match test with
               | Some (_, _, first, second) ->
                   let names = fwSelfTestNames ()
                   yield first, names
                   yield second, names
               | None -> () |] bluetoothCount
    { Bluetooth = Array.map (fun struct (client, _) -> client) bluetooth
      Graphics = match gpu with Some (struct (client, _)) -> client | None -> fwNoPort
      IntelWifi = iwl; MediaTekWifi = mt; RealtekWifi = rtw; BroadcomWifi = brcm
      FontHome = fontHome; FontApps = fontApps; DriverLoader = driverLoader
      Test = Option.map (fun (primary, peer, _, _) -> primary, peer) test
      Storage = storage; UsbStorage = usbStorage }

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
    appDesktop || localDesktop || fwcfgFind "opt/fsc/render-probe" <> 0 || fwcfgFind "opt/rbt-os/native-window" <> 0 ||
    (match hvInput with Some boot -> boot.GpuMode > 0 || boot.VenusGpu | None -> false)
let guestDisplay0 = not homeLinux && (match hvInput with Some boot -> boot.GpuMode > 0 || boot.VenusGpu || boot.FbMode > 0 | None -> localDesktop)
let guestDisplay1 = localDesktop || (match hvInput with Some boot -> boot.Managed <> 0 && (boot.GpuMode > 0 || boot.VenusGpu) | None -> false)
let private ps2Input = inputLink true
#if ARM64
let private virtioInput = inputLink desktopInput
#endif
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
#if ARM64
        let native = virtioInput.Rx :: native
#endif
        if btTestIndex >= 0 then btInput1.Rx :: btInput2.Rx :: native else native
    else []
let private consoleInputs = if desktopInput then [consoleInput.Rx] else nativeInputs

let hdaController = hdaSelect ()
let private hdaTest = fwcfgFind "opt/fsc/hdatest" <> 0
let private audioTestGates =
    BootExt.audioTestGates (hdaTest && Option.isSome hdaController && uacTestIndex >= 0 && fwcfgFind "opt/fsc/audio-sync" <> 0)
let private firmware = wireFirmware usbControllers.Length true

// --- Non-special on-demand Pure-PIC v4 driver-loader service ---
let private driverInventory : DriverLoader.HardwareInventory =
    let pciList : DriverLoader.PciDeviceFact list =
        [ for i = 0 to pciCount () - 1 do
              let c = pciClassOf i
              yield
                  ({ Bus = pciBusOf i
                     Dev = pciDevOf i
                     Fn = pciFnOf i
                     Vendor = uint16 (pciVendorOf i)
                     Device = uint16 (pciDeviceOf i)
                     ClassCode = byte ((c >>> 16) &&& 0xFF)
                     SubClass = byte ((c >>> 8) &&& 0xFF)
                     ProgIf = byte (c &&& 0xFF) } : DriverLoader.PciDeviceFact) ]
    let usbList : DriverLoader.UsbDeviceFact list =
        if usbControllers.Length > 0 then
            [ ({ Vendor = 0us; Product = 0us; ClassCode = 0x03uy; SubClass = 0x01uy; Protocol = 0x01uy } : DriverLoader.UsbDeviceFact) ]
        else []
    let acpiHids =
        if acpiRsdp <> acpiNone then [ "PNP0C0C"; "PNP0C0D"; "PNP0C0E" ]
        else []
    let platforms =
        if ArchHw.isArm64 then [ "arm64" ] else [ "x64"; "ps2" ]
    { DriverLoader.PciDevices = pciList
      DriverLoader.UsbDevices = usbList
      DriverLoader.AcpiHids = acpiHids
      DriverLoader.Platforms = platforms }

let private driverBroker =
    let p = pageAllocK ()
    if not (kIsNull p) then
        kZero p pageBytes
        rtBootWr rtDynBrokerBootOff (int64 p)
    p

let private driverLoaderId =
    DriverLoader.startService firmware.DriverLoader driverInventory driverBroker 0L<recvendpoint> 0L<sendendpoint>
if driverLoaderId = 0L<procidentity> then
    putS "[DRV-LOAD] warning: driver-loader spawn failed\n"

// Off unless fw_cfg grants players. Only the first controller can publish gamepads.
let private gamepadWiring =
    if usbControllers.Length > 0 then Gamepad.openBoot () else struct (Gamepad.noSend, Gamepad.noRecv, 0)
let private gamepadTx =
    let struct (tx, _, _) = gamepadWiring
    tx
let gamepadInput : struct (RecvEndpoint * int) =
    let struct (_, rx, mask) = gamepadWiring
    struct (rx, mask)

// Boot ONLY xhci-hw (128 KiB + 32 KiB) + usb-enum (128 KiB + 32 KiB) = 320 KiB
// idle RAM per xHCI controller (down from 6 permanent 2 MiB procs = 10.6 MiB!).
// Disposable tiny-heap class workers (UAC, UVC, USB-NIC, MSC, BT) spawn on plug
// and exit in O(1) on unplug. Explicit fw_cfg test harnesses still bind eagerly.
let private usbBuses =
    usbControllers |> Array.mapi (fun i (struct (bdf, bar)) ->
        let mutable classes : UsbClassBinding list = []
        let mutable store = 0<ringh>
        if i = btTestIndex then
            let struct (btNotice, btReceive) = usbClassOpen ()
            BtBoot.boot btReceive firmware.Bluetooth.[i] |> ignore
            classes <- { Class = 0xE0; Subclass = 1; Protocol = 1; NoticePort = btNotice } :: classes
        if i = uvcTestIndex then
            let struct (cameraNotice, cameraReceive) = usbClassOpen ()
            fwcfgSel (fwcfgFind "opt/fsc/uvctest")
            let setting = fwcfgBE 2
            let frames = (setting >>> 8) - 48
            let cutPort = max 0 ((setting &&& 255) - 48)
            if not (Uvc.bootCameraTest cameraReceive frames cutPort) then kernelPanic "UVC test wiring"
            classes <- { Class = 0x0E; Subclass = 1; Protocol = -1; NoticePort = cameraNotice } :: classes
        if i = uacTestIndex then
            let struct (audioNotice, audioReceive) = usbClassOpen ()
            let struct (server, client) = audioConnectionCreate ()
            Uac.uacBoot server audioReceive
            let struct (_, gate) = audioTestGates
            BootExt.uacTestStart client gate
            classes <- { Class = 1; Subclass = 1; Protocol = 0x20; NoticePort = audioNotice } :: classes
        let struct (enumNotice, enumReceive) = usbClassOpen ()
        classes <- { Class = -1; Subclass = -1; Protocol = -1; NoticePort = enumNotice } :: classes
        let keyboard = if i = 0 then 3 else 32 + (i - 1) * 2
        let struct (msc, _) = xhciStartWithPad bdf bar (List.toArray classes) usbInputs.[i].Tx (if i = 0 then gamepadTx else Gamepad.noSend) keyboard (keyboard + 1) false (pciIntxRoute None bdf)
        struct (msc, store, enumReceive))

let private btVfsRing =
    if btTestIndex < 0 then 0<ringh>
    else
        let struct (_, store, _) = usbBuses.[btTestIndex]
        store
#endif

let private ipcBootChecks () =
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
        ringFree rb_test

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
    for ring in [| ch1; ch2; ch3; ch4; msgCh; cmlCh |] do ringFree ring

if bootTests then ipcBootChecks ()

// Pre-allocate message arena (16 pages = 64KB) to avoid pageAlloc contention
msgArenaReserve 16

if bootTests then
    // --- Spawn test ---
    let testRb = ringCreate 16

    let pid1 = Rt.spawnWith "spawn-test" 0 (heapSize 0L<bytes>) 0L<bytes> testRb (fun testRb ->
        let _ = ringTryWrite testRb 42
        let _ = ringTryWrite testRb 99
        ringFree testRb
    )
    putS "[SPAWN] "
    putS "pid="
    putd (int pid1)
    nl ()
    if pid1 = 0<pid> then kernelPanic "spawn test"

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

if bootTests then
    let pid2 = Rt.spawnProc "sleep-test" 0 (heapSize 0L<bytes>) 0L<bytes> sleepTestRun
    putS "[SLEEP] "
    putS "pid="
    putd (int pid2)
    putS " timeout="
    putd sleepTscTimeout
    nl ()
    if pid2 = 0<pid> then kernelPanic "sleep test"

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

let private usbVfsTest (vfsReqRing, vfsRespRing) =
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
            let m4 = msgAlloc 38
            if m4 > 0 then
                vfsRangeHeader m4 3 0 helloIno 0L 14
                copyName m4 24 wdata 14
                let r4 = vfsSend m4
                if r4 > 0 then
                    putS "[VFS-T] write="
                    putd (msgReadI32 r4 4)
                    nl ()
                    msgRelease r4

            // 5. Read back (VFS_READ=2)
            let m5 = msgAlloc 24
            if m5 > 0 then
                vfsRangeHeader m5 2 0 helloIno 0L 14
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
            let m9 = msgAlloc 24
            if m9 > 0 then
                vfsRangeHeader m9 2 appMount helloIno 0L 14
                let r9 = vfsSend m9
                if r9 > 0 then
                    putS "[VFS-T] cap_read="
                    putd (msgReadI32 r9 0)
                    nl ()
                    msgRelease r9

            // 10. Write via app mount (should FAIL — only READ perm)
            let m10 = msgAlloc 29
            if m10 > 0 then
                vfsRangeHeader m10 3 appMount helloIno 0L 5
                let wp = kAdd (msgPayloadK m10) 24<bytes>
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

// Only the first controller's boot partition is eligible for this mount.
// The driver reports it one-based, so that 0 can mean none.
let private usbFilesMount (partition, usbPid) =
    let struct (vfsReqRing, vfsRespRing, jfsPid, vfsPid) = storageOpenJfsAs "USB" (partition - 1)
    putS "[USB] blk="
    putd usbPid
    putS " jfs="
    putd jfsPid
    putS " vfs="
    putd vfsPid
    nl ()
    if vfsReqRing <> 0 then usbVfsTest (vfsReqRing, vfsRespRing)

let private usbFilesBoot (boot, usbPid, usbFw: SendEndpoint, mountVfs: bool) =
    let partition = sync (Recv boot) 0
    ringFree boot
    if partition > 0 then
        let dev = partDev (partition - 1)
        let reply = ringCreate 8
        let _ = bdevScanDisk dev reply
        ringFree reply
        if usbFw <> 0L<sendendpoint> then
            let grants = bdevReadGrantsAlloc ()
            let mutable count = 0
            let addKind kind =
                let mutable i = 0
                let mutable pi = partFind kind i
                while pi >= 0 do
                    if partDev pi = dev then
                        match bdevPartition pi with
                        | Some part when bdevReadGrantsPut grants count part -> count <- count + 1
                        | _ -> ()
                    i <- i + 1
                    pi <- partFind kind i
            addKind PART_ESP
            addKind PART_MBR_FAT
            addKind PART_RAW_FAT
            bdevReadGrantsSend grants usbFw count |> ignore
        if mountVfs then usbFilesMount (partition, usbPid)
    elif usbFw <> 0L<sendendpoint> then
        endpointCloseSend usbFw |> ignore

BootExt.startLogExport ()

for i = 0 to usbBuses.Length - 1 do
    let struct (msc, _, enumReceive) = usbBuses.[i]
    let mountVfs = (i = 0)
    let onPlug (kind: UsbEnum.UsbWorkerKind) (rx: RecvEndpoint) : ProcIdentity =
        match kind with
        | UsbEnum.VideoUvcWorker ->
            if Uvc.bootInventory rx then currentProcIdentity () else 0L<procidentity>
        | UsbEnum.AudioUacWorker ->
            let struct (server, _) = audioConnectionCreate ()
            Uac.uacBoot server rx
            currentProcIdentity ()
        | UsbEnum.BluetoothHciWorker ->
            BtBoot.boot rx fwNoPort
        | _ ->
            endpointCloseRecv rx |> ignore
            0L<procidentity>
    let onMscPlug (port: UsbMscPort) (usbFw: SendEndpoint) (initialGen: int) =
        let req = ringCreate 16
        let boot = ringCreate 4
        let wire child = Some (req, boot, usbMoveMsc port child, initialGen)
        let owner = spawnWithEndpointWiring "usb-blk" 0 (heapSize 131072L<bytes>) 24576L<bytes> wire usbBlkProcInitial
        if procIdentityPid owner <> 0<pid> && boot <> 0 then
            let wireFiles child =
                let movedFw =
                    if usbFw = 0L<sendendpoint> then 0L<sendendpoint>
                    else endpointMoveSend usbFw child false
                Some (boot, int (procIdentityPid owner), movedFw, mountVfs)
            spawnWithEndpointWiring "usb-files" 0 (heapSize 131072L<bytes>) 24576L<bytes> wireFiles usbFilesBoot |> ignore
    let enumId = UsbEnum.boot i enumReceive msc firmware.UsbStorage.[i] onPlug onMscPlug
    if procIdentityPid enumId = 0<pid> then kernelPanic "USB enum process spawn"

// The graphics actor has distinct console, capture, audio and guest clients.
let private displayAudio =
    match hdaController with
    | Some _ -> displayAudioConnect ()
    | None -> struct (displayAudioAbsent, displayAudioAbsent)
pageInitPatWc ()
let private recPlan = BootExt.recPrepare ()
let private demoV3Plan = DemoV3.prepare (Option.isSome (BootExt.recCaptureServer recPlan))
let private vsockDisplayPlan = VsockDisplay.prepare (Option.isSome (BootExt.recCaptureServer recPlan) || Option.isSome demoV3Plan)
let private edgeDemoPlan = EdgeDemo.prepare ()
let private rootDisplayLane = wireWindow "Desktop Home" 0 0 (desktopHome || dualGpuDemo)
// Opt-in graphics lane for one trusted NT desktop client, apart from the guest scanouts.
let private ntClientEnabled =
    engineScreen && fwcfgFind "opt/fsc/engine-rootless" <> 0
let private ntClientLane = wireWindowFactory "NT client" 146 84 ntClientEnabled
let private widgetLane =
    wireWindow "Dinah" (if mixedDesktop then 1384 else 0) (if mixedDesktop then 610 else 0) widget
let private nativeLane = wireWindow "Managed process" 360 0 rootPair
let private rootApps = BootExt.wireRootApps (rootEnv && nativeApps)
let private initialLane =
    wireWindow (if directEditor then "F# editor" else "Home")
        (if mixedDesktop then 8 else 0) (if mixedDesktop then 292 else 0) (home || directEditor)
let private webLane =
    wireWindow "Browser"
        (if mixedDesktop then 1384 elif widget then 360 else 0) (if mixedDesktop then 776 else 0) (web && not desktopHome)
let private sshLane =
    wireWindow "SSH Terminal" (if web then 420 else 0) 40 sshTerm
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
            // A theme name, or a full appearance spec.
            while not done_ && n < 255 do
                let b = fwcfgByte ()
                if b = 0 || b = 10 || b = 13 then done_ <- true
                else
                    kWr8 tmp (n * 1<bytes>) b
                    n <- n + 1
            let s = if n > 0 then strFromBytes tmp (n * 1<bytes>) else "wm2"
            pageFreeK tmp
            s
let private uiThemeName = readThemeName ()
// One worker, two lanes: the first is the root compositor's, the second Desktop
// Home's. Its owner waits until Desktop Home's provider sends the image or closes.
// The factory, also Desktop Home's, mints more lanes for machine window brokers.
let private installedRender
    : struct (SendEndpoint * Render.Port option * Render.Port option * Render.Factory option) =
    if installedDesktop then BootExt.startInstalledRender userBoot.Gate
    else struct (0L<sendendpoint>, None, None, None)
let graphics =
    let struct (uiRegFont, uiBoldFont, uiWm2TitleFont, uiMenuFont) =
        if fontPack = noFrozenBuf then struct (noFrozenBuf, noFrozenBuf, noFrozenBuf, noFrozenBuf)
        else
            match Fonts.openCatalog fontPack with
            | None -> struct (noFrozenBuf, noFrozenBuf, noFrozenBuf, noFrozenBuf)
            | Some cat ->
                let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
                let lucView = Fonts.grant cat (Fonts.filterByFamilies ["Lucida"])
                let freezeFace role (v: Fonts.View) (selected: Fonts.FontInfo option) =
                    let buf =
                        match selected with
                        | Some info -> Fonts.openFaceFrozen v info.Handle
                        | None -> noFrozenBuf
                    Fonts.logSelection role (if buf = noFrozenBuf then None else selected) "renderer default"
                    buf
                let wm2TitleBuf = freezeFace "wm2 title" lucView (Fonts.matchQuery lucView "Lucida" 700 false)
                let menuBuf = freezeFace "wm2 menu" lucView (Fonts.matchQuery lucView "Lucida" 400 false)
                let regBuf = freezeFace "desktop regular" view (Fonts.desktopFace view false)
                let boldBuf = freezeFace "desktop bold" view (Fonts.desktopFace view true)
                struct (regBuf, boldBuf, wm2TitleBuf, menuBuf)
    let struct (_, gpuAudio) = displayAudio
    let venusDesktop = match hvInput with Some b -> b.VenusGpu | None -> false
    let presentation =
        if fwcfgFind "opt/fsc/compblit-test" <> 0 then GpuSurfaceProof
        elif fwcfgFind "opt/fsc/compdemo" <> 0 then GpuCompositorDemo
        elif appDesktop || engineScreen || venusDesktop || (winProbe && fwcfgFind "opt/fsc/win-left" <> 0) then GpuApplicationDesktop
        else GpuDemoDesktop
    let renderEnv = if fwcfgFind "opt/fsc/render-probe" <> 0 then BootExt.renderEnvironment () else None
    let struct (_, widgetServer) = widgetLane
    let struct (_, webServer) = webLane
    let ports =
        if widget && web && not desktopHome then [| widgetServer; webServer |]
        elif widget then [| widgetServer |]
        elif web && not desktopHome then [| webServer |]
        else [||]
    let struct (_, nativeServer) = nativeLane
    let appServers = rootApps.Servers
    let ports = if rootPair then Array.append ports [| nativeServer |] else Array.append ports appServers
    let struct (_, initial) = initialLane
    let ports = if home || directEditor then Array.append ports [| initial |] else ports
    let struct (_, sshServer) = sshLane
    let ports = if sshTerm then Array.append ports [| sshServer |] else ports
    let struct (_, rootDisplayServer) = rootDisplayLane
    let ports = if desktopHome || dualGpuDemo then Array.append ports [| rootDisplayServer |] else ports
    let struct (_, ntClientServer) = ntClientLane
    let ports = if ntClientEnabled then Array.append ports [| ntClientServer |] else ports
    let directApps = if rootEnv then 0L else appFile
    let gpuDesktopInputs =
        let baseInputs =
            match demoV3Plan with
            | Some p -> p.InputRx :: desktopInputs
            | None ->
                match vsockDisplayPlan with
                | Some p -> p.InputRx :: desktopInputs
                | None -> desktopInputs
        match edgeDemoPlan with
        | Some p -> p.InputRx :: baseInputs
        | None -> baseInputs
    let gpuCapture =
        match BootExt.recCaptureServer recPlan with
        | Some s -> Some s
        | None ->
            match DemoV3.captureServer demoV3Plan with
            | Some s -> Some s
            | None -> VsockDisplay.captureServer vsockDisplayPlan
    // The launcher alone chooses whether the two guest connections can
    // multiplex top-levels. Ordinary VM scanouts get a single window.
    let guestGrant =
        if (engineScreen && fwcfgFind "opt/fsc/engine-rootless" <> 0) || venusDesktop then Presentation.Grant.WindowFactory
        else
            match hvInput with
            | Some boot when boot.FbMode > 0 -> Presentation.Grant.Framebuffer
            | _ -> Presentation.Grant.Window
    // Direct shared-.text Rbt.Gpu (DirectGpuHost + DirectVirgl) supports independent
    // seams concurrently, so a VirGL Home appliance can run DirectGpuHost on the root
    // desktop alongside DirectVirgl in hv-gpu (0 proxy workers).
    let guestWorker =
        ntClientEnabled ||
        (winProbe && fwcfgFind "opt/fsc/win-left" = 0 && fwcfgFind "opt/fsc/win-right" = 0)
    // Called by gpuStart in this process, before it wires the GPU process.
    let startWorker (count: int) : Render.Port[] =
        if guestWorker then [||]
        elif installedDesktop then
            // Without this lane the root composes on the CPU: fw_cfg is no fallback.
            let struct (_, rootLane, _, _) = installedRender
            match rootLane with
            | Some lane when count = 1 -> [| lane |]
            | _ ->
                Option.iter Render.close rootLane
                [||]
        else BootExt.startRenderWorker userBoot.Gate count
    let bootArt = if ntClientEnabled || venusDesktop || Option.isSome edgeDemoPlan then BootExt.readBootDesktopArt () else [||]
    let bootOverlay =
        match edgeDemoPlan with
        | Some _ -> Some EdgeDemo.makeEdgePanelOverlay
        | None -> if ntClientEnabled || venusDesktop then Some BootExt.makeRootlessPrismOverlay else None
    gpuStartWithOverlay bootOverlay bootArt gpuDesktopInputs consoleInput.Tx gpuCapture gpuAudio firmware.Graphics guestGrant guestDisplay0 guestDisplay1 mixedDesktop presentation startWorker BootExt.readRenderScene renderEnv directApps ports uiRegFont uiBoldFont uiWm2TitleFont uiMenuFont uiThemeName

// Start the namespace with separate clients for each role. A failed or absent
// namespace leaves the console its explicit FADT power fallback.
type private BootAcpiPorts =
    { Rtl: AcpiClient option; Igc: AcpiClient option; Buttons: AcpiClient option
      E1000: AcpiClient option; Tg3: AcpiClient option; Vnet: AcpiClient option; Hda: AcpiClient option
      Iwl: AcpiClient option; Mt: AcpiClient option; Rtw: AcpiClient option; Brcm: AcpiClient option
      Nvme: AcpiClient option; Ahci: AcpiClient option; Sdhci: AcpiClient option; Touchpad: AcpiClient option
      Ec: AcpiClient option; Console: AcpiClient option; ConsoleReady: AcpiReady option
      HvReady: AcpiReady option }
acpiPreparePowerMmio ()
let acpiPowerHw = acpiPowerHardware ()
let private bootAcpi =
    let absent =
        { Rtl = None; Igc = None; Buttons = None; Ec = None; Console = None; ConsoleReady = None; HvReady = None
          E1000 = None; Tg3 = None; Vnet = None; Hda = None; Iwl = None; Mt = None; Rtw = None; Brcm = None
          Nvme = None; Ahci = None; Sdhci = None; Touchpad = None }
    if acpiRsdp = acpiNone then absent
    else
        let rtl, rtlProvider = acpiPort AcpiRoute
        let igc, igcProvider = acpiPort AcpiRoute
        let e1000, e1000Provider = acpiPort AcpiRoute
        let tg3, tg3Provider = acpiPort AcpiRoute
        let vnet, vnetProvider = acpiPort AcpiRoute
        let hda, hdaProvider = acpiPort AcpiRoute
        let iwl, iwlProvider = acpiPort AcpiRoute
        let mt, mtProvider = acpiPort AcpiRoute
        let rtw, rtwProvider = acpiPort AcpiRoute
        let brcm, brcmProvider = acpiPort AcpiRoute
        let nvme, nvmeProvider = acpiPort AcpiRoute
        let ahci, ahciProvider = acpiPort AcpiRoute
        let sdhci, sdhciProvider = acpiPort AcpiRoute
        let touchpad, touchpadProvider = acpiPort AcpiRoute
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
        let ports = [| rtlProvider; igcProvider; buttonsProvider; ecProvider; consoleProvider
                       e1000Provider; tg3Provider; vnetProvider; hdaProvider; iwlProvider; mtProvider; rtwProvider; brcmProvider
                       nvmeProvider; ahciProvider; sdhciProvider; touchpadProvider |]
        let observers = [| consoleObserver; hvObserver |]
        let id = acpiStart acpiPowerHw routes sci (acpiRsdp, acpiDsdt, acpiFadt) ports observers
        if id = 0L<procidentity> then
            for port in [| rtl; igc; buttons; ec; console; e1000; tg3; vnet; hda; iwl; mt; rtw; brcm; nvme; ahci; sdhci; touchpad |] do acpiCloseClient port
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
              E1000 = e1000; Tg3 = tg3; Vnet = vnet; Hda = hda; Iwl = iwl; Mt = mt; Rtw = rtw; Brcm = brcm
              Nvme = nvme; Ahci = ahci; Sdhci = sdhci; Touchpad = touchpad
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
#if !NETWORK_PROBE
let vnetRestart = vnetBoot network.vnet network.vnetReplacement bootAcpi.Vnet
e1000Boot network.e1000 bootAcpi.E1000
tg3Boot network.tg3 bootAcpi.Tg3
rtlBoot network.rtl bootAcpi.Rtl
igcBoot network.igc bootAcpi.Igc
#else
let vnetRestart = vnetBoot network.vnet network.vnetReplacement None
e1000Boot network.e1000 None
tg3Boot network.tg3 None
rtlBoot network.rtl None
igcBoot network.igc None
#endif
#if TCP_PROBE
tcp6ProbeBoot network.probe network.probeWitness
#endif
#if !TCP_PROBE && !FIRMWARE_PROBE
if bootTests || Option.isSome vnetRestart || fwcfgFind "opt/fsc/nd_port" <> 0 ||
   fwcfgFind "opt/fsc/nd_port_e1000" <> 0 || fwcfgFind "opt/fsc/nd_port_virtio" <> 0 ||
   fwcfgFind "opt/fsc/nd_port_igc" <> 0 || fwcfgFind "opt/fsc/nd_port_rtl8125" <> 0 ||
   fwcfgFind "opt/fsc/nd_unreg_test" <> 0 || fwcfgFind "opt/fsc/nd_soak" <> 0 ||
   fwcfgFind "opt/fsc/nd_recovery" <> 0 || fwcfgFind "opt/fsc/igc_fault" <> 0 || fwcfgFind "opt/fsc/rtl_fault" <> 0 then
#if NETWORK_PROBE
    NdTest.ndTestBoot network.test network.dummy vnetRestart
#else
    BootExt.ndTestBoot network.test network.dummy vnetRestart
#endif
else
    netCloseEndpoint network.test
    ndClosePort network.dummy
#endif
#if NETWORK_PROBE && FIRMWARE_PROBE
do
    let firmware = wireFirmware 0 false
    fwClosePort firmware.DriverLoader
    for ep in firmware.UsbStorage do endpointCloseSend ep |> ignore
    let started = storageInitOutWired false 0 0L<sendendpoint> firmware.Storage
    startFirmwareTest started firmware.Test
    WifiTest.wifiBoot network.iwl network.mt network.rtw network.brcm network.wifi firmware.IntelWifi firmware.MediaTekWifi firmware.RealtekWifi firmware.BroadcomWifi None None None None
#endif

#if !NETWORK_PROBE
// Sole owner of the HDA connection for the opt-in NT desktop. The desktop
// gets a private PCM pipe; device commands and the other lanes stay here.
let private desktopWaveCommand (audio: AudioClient) cmd =
    endpointTrySend audio.Control cmd = 1
    && syncUntil (endpointRecvEvent audio.Ack) (deadlineInMs 3000L<ms>) = cmd + 32768

let private desktopWaveProc (audio: AudioClient, pipe: PcmServerPipe) =
    bufCapStrict ()
    // Handles returned by the HDA are negated to tell them from submissions;
    // its closure maps to ENDPOINT_CLOSED like the desktop's.
    let returned = Wrap(endpointRecvEvent audio.Mix.Complete, fun h -> if h > 0 then -h else ENDPOINT_CLOSED)
    let events = Choose(returned, endpointRecvEvent pipe.Fill)
    // FIFO of the buffers the mixer holds, each due a second after submission.
    let held = Array.zeroCreate<int> desktopWaveDepth
    let sizes = Array.zeroCreate<int> desktopWaveDepth
    let dues = Array.zeroCreate<Deadline> desktopWaveDepth
    let mutable head = 0
    let mutable count = 0
    // The desktop opens with a zero word once its endpoints have settled.
    let mutable live =
        syncUntil (endpointRecvEvent pipe.Fill) deadlineNever = 0
        && desktopWaveCommand audio (audCmdSink ||| 0)
        && desktopWaveCommand audio (pcmMixRateCmd ||| 0)
        && desktopWaveCommand audio audCmdStart
        && endpointTrySend pipe.Done 0 = 1
    while live do
        let word = syncUntil events (if count > 0 then dues.[head] else deadlineNever)
        if word > 0 then
            let h = pcmTakeBuf pipe.Fill word
            let size = if h > 0 then bufLen h else 0
            live <- count < desktopWaveDepth && size > 0 && size <= audPeriodBytes && size % int pcmFrameSize = 0
                    && pcmSendBuf audio.Mix.Submit h = 1
            if live then
                let slot = (head + count) % desktopWaveDepth
                held.[slot] <- h
                sizes.[slot] <- size
                dues.[slot] <- deadlineInMs 1000L<ms>
                count <- count + 1
            elif h > 0 then bufRelease h
        elif word < ENDPOINT_CLOSED then
            // The mixer returns a buffer in full only after consuming it; a
            // cancelled one comes back short.
            let h = pcmTakeBuf audio.Mix.Complete (-word)
            live <- h > 0 && count > 0 && h = held.[head] && bufLen h = sizes.[head]
                    && pcmSendBuf pipe.Done h = 1
            if live then
                head <- (head + 1) % desktopWaveDepth
                count <- count - 1
            elif h > 0 then bufRelease h
        else live <- false // disconnect, stray control word or overdue buffer
    // Stop flushes the mixer lane before it acknowledges. Exit then closes
    // Control, which halts the driver even if the command was lost.
    desktopWaveCommand audio audCmdStop |> ignore
    // Bounded even if the desktop keeps submitting; exit drops later grants.
    for _ = 1 to desktopWaveSlots do
        let cancelled = pcmTakeBuf audio.Mix.Complete (endpointTryRecv audio.Mix.Complete)
        if cancelled > 0 then bufRelease cancelled
        let queued = pcmTakeBuf pipe.Fill (endpointTryRecv pipe.Fill)
        if queued > 0 then bufRelease queued

let private desktopWaveGrant (client: AudioClient) : PcmClientPipe option =
    let struct (fillCtl, submit, fill) = endpointCreate desktopWaveSlots
    let struct (doneCtl, finished, complete) = endpointCreate desktopWaveSlots
    let wire who =
        let audio = audioClientMove client who
        let pipe: PcmServerPipe =
            { Fill = endpointMoveRecv fill who false; Done = endpointMoveSend finished who false }
        if audioClientWired audio && pipe.Fill <> 0L<recvendpoint> && pipe.Done <> 0L<sendendpoint> then Some (audio, pipe)
        else None
    let owner = spawnWithEndpointWiring "desktop-wave" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire desktopWaveProc
    if owner <> 0L<procidentity> then Some { Submit = submit; Complete = complete }
    else
        endpointRevoke fillCtl |> ignore
        endpointRevoke doneCtl |> ignore
        None

let private audioGrants =
    match hdaController with
    | Some (struct (bdf, device)) ->
        let struct (audioServer, audioClient) = audioConnectionCreate ()
        let struct (hdaDisplay, _) = displayAudio
        let driver = hdaBoot audioServer hdaDisplay bdf device bootAcpi.Hda
        if driver <> 0L<procidentity> && hdaTest then
            let struct (gate, _) = audioTestGates
            BootExt.hdaTestStart audioClient gate
            None, None, None
        elif driver <> 0L<procidentity> then
            match hvInput with
            | Some boot when boot.Sound <> 0 ->
                Some (hvSoundGrant audioClient (boot.Sound <> 3) (boot.Sound = 2) (boot.Sound >= 3)), None, None
            | _ when liveWeb -> None, BootExt.webAudioGrant audioClient, None
            | _ when engineScreen && fwcfgFind "opt/fsc/engine-wave" <> 0 -> None, None, desktopWaveGrant audioClient
            | _ -> None, None, None
        else None, None, None
    | None -> None, None, None

let private hvAudio = match audioGrants with hv, _, _ -> hv
let private browserAudio = match audioGrants with _, web, _ -> web
let private desktopWave = match audioGrants with _, _, wave -> wave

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
if bootTests then
    usermodeStartIsolated userBoot |> ignore
    umLatStart userBoot
if componentProbe then BootExt.componentStart userBoot.Gate
// One immutable engine image for the initial browser and any launches from Home.
let private browserImage = if nativeWeb then BootExt.readBrowserImage () else noFrozenBuf
let private decoderImage = if liveWeb || mediaProbe then BootExt.readDecoderImage () else noFrozenBuf
let private browserCa = if liveWeb || vmLiveUrl || pwaUrl then BootExt.readBrowserCa () else noFrozenBuf
let private vmLiveImage = if vmLiveUrl || pwaUrl then BootExt.readVmLiveImage () else noFrozenBuf
if mediaProbe then BootExt.mediaBootProbe userBoot.Gate decoderImage
if userProcessProbe then BootExt.userProcessProbe userBoot.Gate
let private palWantNet = palProbe && fwcfgFind "opt/fsc/pal-net" <> 0
let private palWantBlk = palProbe && fwcfgFind "opt/fsc/pal-blk" <> 0
let private palWantGpu = palProbe && fwcfgFind "opt/fsc/pal-gpu" <> 0
let private palDeferred = palWantNet || palWantBlk || palWantGpu
let private runPalProbe (useNet: bool) (useBlk: bool) =
    let struct (pgElf, pgSize) = fwBootPages "opt/fsc/pal-guest" 16384<pages>
    let palElf =
        if pgElf <> noFrozenBuf then pgElf
        elif pgSize = -1<bytes> then fwBootObject "opt/fsc/pal-guest" (16384 * 4096)
        else noFrozenBuf
    let palSize = if palElf <> noFrozenBuf then bufFrozenLength palElf * 1<bytes> else 0<bytes>
    let struct (ppPkg, ppSize) = fwBootPages "opt/fsc/pal-pkg" 24576<pages>
    let palPkg =
        if ppPkg <> noFrozenBuf then ppPkg
        elif ppSize = -1<bytes> then fwBootObject "opt/fsc/pal-pkg" (24576 * 4096)
        else noFrozenBuf
    let palPkgSize = if palPkg <> noFrozenBuf then bufFrozenLength palPkg * 1<bytes> else 0<bytes>
    // The scheduled pal-probe owns its cleanup. Boot must not wait for it:
    // dispatch has not started yet.
    let palWorker (gate, elf, size, pkg, pkgSize, netOpt, useBlk) =
        if elf <> noFrozenBuf then bufFrozenTake elf |> ignore
        if pkg <> noFrozenBuf then bufFrozenTake pkg |> ignore
        let blkCapOpt, blkCleanup =
            if useBlk then
                match BlockDevices.openPartition "FSCVM-pgdata" 10000L with
                | Some (cap, cleanup) -> (Some cap, cleanup)
                | None ->
                    putS "[PAL-PROBE] Block/1: FSCVM-pgdata partition not found (RAM fallback)\n"
                    (None, fun () -> ())
            else (None, fun () -> ())
        PalProbe.runWithNetAndBlk gate elf size pkg pkgSize netOpt blkCapOpt
        blkCleanup ()
    let palAbort child =
        if palElf <> noFrozenBuf then bufFrozenReclaim palElf child
        if palPkg <> noFrozenBuf then bufFrozenReclaim palPkg child
        endpointAbort child
    let palPid =
        spawnWithWiring "pal-probe" 0 (heapSize 805306368L<bytes>) 131072L<bytes>
            (fun child ->
                if palElf <> noFrozenBuf && not (bufFrozenShare palElf child) then None
                elif palPkg <> noFrozenBuf && not (bufFrozenShare palPkg child) then
                    if palElf <> noFrozenBuf then bufFrozenReclaim palElf child
                    None
                else
                    let netOpt =
                        if useNet then
                            let moved = netMoveEndpoint network.palNet child false
                            if netEndpointValid moved then Some moved else None
                        else None
                    Some (userBoot.Gate, palElf, palSize, palPkg, palPkgSize, netOpt, useBlk))
            palWorker palAbort
    if palElf <> noFrozenBuf then bufFrozenRelease palElf
    if palPkg <> noFrozenBuf then bufFrozenRelease palPkg
    if int64 palPid = 0L then
        putS "[PAL-PROBE] FAIL: failed to spawn pal-probe process\n"
if palProbe && not palDeferred && not dualGpuDemo then runPalProbe false false
if vmProbe then BootExt.vmProbe userBoot.Gate
if capBench then BootExt.capBench userBoot.Gate
if ntCapProbe then BootExt.ntCapProbe ()
let private bootRboMinterOpt = rboMintAuthority ()
if Option.isNone bootRboMinterOpt then kernelPanic "rboMintAuthority already claimed"
let private bootRboMinter =
    match bootRboMinterOpt with
    | Some m -> m
    | None -> failwith "rboMintAuthority already claimed"
if pkgLoaderProbe then
    let doneRing = ringCreate 4
    let minter = bootRboMinter
    let pkgProbeWorker (m: RboMinter, ring: int) =
        BootExt.pkgLoaderProbe m
        ringTryWriteWake ring 1 |> ignore
    let pid =
        spawnWithWiring "pkg-loader-probe" 0 (heapSize 16777216L<bytes>) 65536L<bytes>
            (fun _ -> Some (minter, doneRing))
            pkgProbeWorker
            (fun _ -> ())
    if int64 pid <> 0L then
        sync (Recv doneRing) |> ignore
    else
        putS "[PKG-LOADER-PROBE] FAIL: failed to spawn pkg-loader-probe process\n"
if dinahShellProbe then BootExt.dinahShellProbe ()
if dinahRboProbe && BootExt.dinahRboProbe.IsSome then
    let doneRing = ringCreate 4
    let dinahRboWorker (ring: int) =
        BootExt.dinahRboProbe.Value ()
        ringTryWriteWake ring 1 |> ignore
    let pid =
        spawnWithWiring "dinah-rbo-probe" 0 (heapSize 16777216L<bytes>) 65536L<bytes>
            (fun _ -> Some doneRing)
            dinahRboWorker
            (fun _ -> ())
    if int64 pid <> 0L then
        sync (Recv doneRing) |> ignore
    else
        putS "[DINAH-RBO] FAIL: failed to spawn dinah-rbo-probe process\n"
if sshfsProbe then BootExt.sshfsProbe ()
BootExt.startWebAndSsh vmLiveUrl web rootEnv desktopHome sshTerm userBoot.Gate wallClock webLane sshLane network.web browserCa fontPack vmLiveImage browserImage
// Dedicated diagnostic/device profiles and explicit non-System launches
// boot directly. The desktop service can launch more guests even when the
// System VM is requested eagerly.
let private linuxTriggerRing =
    match hvInput with
    | Some boot when desktopHome && not homeLinux && boot.LinuxKind = SystemLinux &&
                     hvLinuxTransport boot && boot.Managed = 0 && boot.FbMode = 0 && boot.Sound = 0 &&
                     not hvCowRollback && fwcfgFind "opt/fsc/hv/edu" = 0 ->
        let ring = ringCreate 8
        if ring = 0 then kernelPanic "Linux launch ring unavailable"
        if fwcfgFind "opt/fsc/hv/eager" <> 0 then ringTryWriteWake ring 1 |> ignore
        ring
    | _ -> 0
if desktopHome then
    let struct (renderInstall, _, homeLane, machineRenders) = installedRender
    BootExt.startDesktopHome rootDisplayLane uiThemeName userBoot.Gate wallClock network.web browserCa fontPack firmware.FontHome firmware.FontApps vmLiveImage bootRboMinter recPlan linuxTriggerRing vmLiveUrl renderInstall homeLane machineRenders
else
    fwClosePort firmware.FontHome
    fwClosePort firmware.FontApps
if dualGpuDemo then
    BootExt.dualGpu.Value rootDisplayLane uiThemeName userBoot.Gate wallClock fontPack
if dinahProbe && not rootEnv then
    let struct (client, _) = widgetLane
    BootExt.bootForeignApp userBoot.Gate true client
if capsProbe then BootExt.bootForeignApp userBoot.Gate false gpuNoPort
let private startPager diskBoot =
    let profile =
        if fwcfgFind "opt/fsc/engine" <> 0 then 10
        elif fwcfgFind "opt/fsc/pager-pair" <> 0 then 8
        elif fwcfgFind "opt/fsc/local-pager" <> 0 then 4
        else 0
    let limit = if profile = 10 then 131196<pages> elif profile = 8 then 4094<pages> else 34<pages>
    let struct (media, size) = fwBootPages "opt/fsc/pager" limit
    let left, right = if engineScreen then graphics.Guest0, graphics.Guest1 else gpuNoPort, gpuNoPort
    let struct (ntClient, _) = ntClientLane
    let clients = if ntClientEnabled then [| ntClient |] else [||]
    BootExt.startPager userBoot.Gate media size profile left right diskBoot clients desktopWave network.web gamepadInput
if pagerProbe && not ntDisksRequested then startPager None
if ntProbe then
    // RCS1 bundles three separately validated RBP images in one grant.
    let struct (media, size) = fwBootPages "opt/fsc/nt-pages" 8192<pages>
    let struct (client, clientSize) = fwBootPages "opt/fsc/nt-client" 4096<pages>
    BootExt.startNt userBoot.Gate media size client clientSize
if winProbe then
    let struct (left, leftSize) = fwBootPages "opt/fsc/win-left" 4094<pages>
    let struct (right, rightSize) = fwBootPages "opt/fsc/win-right" 4094<pages>
    if leftSize = 0<bytes> && rightSize = 0<bytes> then
        let struct (client, clientSize) = fwBootPages "opt/fsc/win-client" 4096<pages>
        BootExt.startWin userBoot.Gate graphics.Guest0 graphics.Guest1 client clientSize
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
        BootExt.startWinApp userBoot.Gate graphics.Guest0 left leftSize epoch 1
        BootExt.startWinApp userBoot.Gate graphics.Guest1 right rightSize epoch 2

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
    let started = storageInitOutWiredAcpi eduReserved (BtLink.storageHandoff recVfsRing btVfsRing) tx firmware.Storage bootAcpi.Nvme bootAcpi.Ahci bootAcpi.Sdhci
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
if palProbe && palDeferred && not dualGpuDemo then runPalProbe palWantNet palWantBlk
BootExt.startHomeOrRootEnv home directEditor nativeApps rootEnv rootPair widget web liveWeb homeLinux storageBoot.Started appFile initialLane widgetLane nativeLane webLane rootApps userBoot.Gate hvInput hvDiskLabels storageBoot.HvReceive network.guests network.web browserImage decoderImage browserCa browserAudio wallClock initialFreePages uiThemeName
if not (rootEnv && web) then bufFrozenRelease browserImage
bufFrozenRelease decoderImage
bufFrozenRelease browserCa
bufFrozenRelease fontPack
bufFrozenRelease vmLiveImage
let recTriggerRing = BootExt.recBoot recPlan recVfsRing
VsockDisplay.boot vsockDisplayPlan
DemoV3.boot demoV3Plan
startFirmwareTest storageBoot.Started firmware.Test

// --- Wi-Fi: wired control, network and per-radio firmware clients ---
BootExt.wifiBoot network.iwl network.mt network.rtw network.brcm network.wifi firmware.IntelWifi firmware.MediaTekWifi firmware.RealtekWifi firmware.BroadcomWifi bootAcpi.Iwl bootAcpi.Mt bootAcpi.Rtw bootAcpi.Brcm

// --- SSH-2 server (rbt-ssh + Root Dinah REPL, TCP port 22) ---
match BootExt.sshServer with
| Some start -> start network.sshd |> ignore
| None -> ()

// --- Boot APs ---
bootAPs ()
if smpCpusOnline >= 4 then
    rtMigrateReady "direct-gpu" 1
    rtMigrateReady "gpu" 2
if smpCpusOnline >= 5 then
    rtMigrateReady "desktop-wave" 4
    rtMigrateReady "storage" 4

if bootTests then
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
#if ARM64
if desktopInput then
    VirtioInputHost.start virtioInput.Tx |> ignore
#endif
if fwcfgFind "opt/fsc/ipc-bench" <> 0 then BootExt.ipcBenchBoot smpCpusOnline
if fwcfgFind "opt/fsc/mbench" <> 0 then
    let benchPid = spawnProc "heapbench" 0 (heapSize 1048576L<bytes>) 0L<bytes> rtNativeHeapBenchWorker
    if int benchPid = 0 then kernelPanic "native heap benchmark spawn"

// --- HID-over-I2C touchpad and ACPI embedded controller / buttons ---
tpdStartWithAcpi touchpadInput.Tx bootAcpi.Touchpad
ecStart bootAcpi.Ec
btnStart buttonInput.Tx bootAcpi.Buttons

if fwcfgFind "opt/fsc/buf-regions" <> 0 then BootExt.bufRegionTestBoot ()
if fwcfgFind "opt/fsc/facet-lab" <> 0 then BootExt.facetLabBoot ()
if fwcfgFind "opt/fsc/app-probe" <> 0 then BootExt.appProbeBoot ()
if fwcfgFind "opt/fsc/box" <> 0 then BootExt.boxProbeBoot ()

// --- Hypervisor: a VMM proc per guest, only with fw_cfg opt/fsc/hv (track H) ---
BootExt.hvNetTestBoot network.hvTest0 network.hvTest1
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
        HvCompose.launchWithTrigger desktopHome linuxTriggerRing hvInput hvDiskLabels hvCowRollback storageBoot.HvReceive hvAcpiReady network.guests
                                    primary secondary recTriggerRing edu
                                    (if operatorProbe then Some userBoot.Gate else None) hvAudio
if needHvScan && not hvLaunched then endpointRevoke storageBoot.HvControl |> ignore


// --- Crash tests (QEMU fw_cfg opt/fsc/debug) ---
let debugMode = fwcfgDebugMode ()
if debugMode <> 0 && (LogCrash.bootId () = 0L || fwcfgFind "opt/fsc/debug-once" = 0) then
    putS "[DEBUG] opt/fsc/debug="
    putc debugMode
    nl ()
    if debugMode >= 0x41 && debugMode <= 0x5A then
        let _ = Rt.spawnWith "crash" 0 (heapSize 0L<bytes>) 0L<bytes> debugMode debugCrashProc
        ()
    else
        debugCrash debugMode

#endif
// The transmitter never runs in a producer's critical section. Park with
// no timer when drained. Arm THRE only while the FIFO is busy.
[<NoPreempt>]
let private serialWaitForData (cell: KPtr) =
    rtWaitSetDeadline cell deadlineNever
    if serialPark cell then yieldProc ()

let private serialWorker (irq: IrqWait) =
    let cell = rtWaitCell (selfPid ())
    // IIR[7:6] reports working FIFOs after uartInit enabled them via FCR.
    let fifo = if ioRd8 uartConsole 2<regoff> &&& 0xC0 = 0xC0 then 16 else 1
    let ready = WaitIrq irq
    while true do
        let sent = serialDrain fifo
        if sent < 0 then serialWaitForData cell
        elif sent = 0 then
            ioWr8 uartConsole uartIer 2
            if not (uartTxReady ()) then syncUntil ready deadlineNever |> ignore
            ioWr8 uartConsole uartIer 0
            ioRd8 uartConsole uartFcr |> ignore
        else yield_ ()

// Establish the route on the BSP after device discovery. Reading this
// boot result from kernelSchedule also forces the composition initializer.
let private serialIrq =
    if not (ArchBoot.hasLegacySerialIrq ()) then 0<irqwait>
    else
        let irq = irqWaitAlloc ()
        ioapicInit ()
        if ioapicRouteIsa 4 (int (irqWaitVector irq)) (getLapicId ()) = 1 then
            ioWr8 uartConsole uartMcr 0x0B
            irq
        else
            irqWaitFree irq true |> ignore
            0<irqwait>

// The runtime restores the idle stack before publishing the next process state.
let kernelSchedule () : int64 =
    // Refer to the module's boot results: RBT triggers value initializers on
    // a value read, not on a call to a function defined in the module.
    if serialIrq <> 0<irqwait> then
        if Rt.spawnWith "serial-tx" 0 (heapSize 262144L<bytes>) 0L<bytes> serialIrq serialWorker = 0<pid> then
            kernelPanic "serial worker spawn"
        serialStart ()
    elif ArchBoot.hasLegacySerialIrq () then
        putS "[UART] IRQ 4 unavailable; memory journal after dispatch\n"
    logStartupUs <- (int64 (cycles ()) - logStartTicks) / lyrTimeTscPerUs
    putS "[RBT] dispatch\n"
    if serialIrq = 0<irqwait> && ArchBoot.hasLegacySerialIrq () then serialMemoryOnly ()
    procSchedule 0
    0L

#if !NETWORK_PROBE
let main () : int64 =
    churnStart ()
    irqStormStart stormLevel
    syncWrapStart ()
    syncHogStart ()
    preemptTestStart ()
    apSignalReady ()
    pageGuardTestStart ()
    BootExt.lineTestStart ()
    EdgeDemo.boot edgeDemoPlan
    dmaWmb ()
    putS "[RBT] Ready.\n"
    kernelSchedule ()

let kernelMain () : int64 = main ()
#endif
