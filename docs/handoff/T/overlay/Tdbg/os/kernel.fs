[<AutoOpen>]
module Kernel

// ============================================================================
// Kernel main
// ============================================================================

// --- Init UART ---
uartInit ()
putS "[fsc] "
putS "Booting...\n"

// --- Disable legacy PIC ---
picDisable ()
putS "[PIC] Disabled\n"

// --- ACPI: MADT (CPUs, LAPIC/IOAPIC) and MCFG (PCIe ECAM) before any PCI use ---
acpiInit ()

// --- Init page allocator ---
pageInit ()
putS "[PAGE] "
putd freePages
putS " free pages\n"

// --- Boot log ring -> fixed reserved region (survives warm resets) ---
logPersistInit ()
putS "[LOG] persistent ring="
putd logPersistOn
putS " boot #"
putd logBootCount
putS " previous log="
putd (if logPrevSlot >= 0 then 1 else 0)
nl ()

// --- Move the BSP off UEFI's stack onto a kernel-owned 1 MiB stack ---
// (must be called from top level, see bootStackPrepare in proc.fs)
let bootStackCl = bootStackPrepare ()
if bootStackCl <> 0 then
    let _ = callClosure0 bootStackCl
    ()
putS "[BOOT] rsp="
putx32 (cpuReadRsp ())
putS " stack="
putx32 bootStackLow
putS "..+1MiB\n"


// Draws the gfx.fs demo scene (text, rects, lines, gradients, console) on
// whatever GPU backend is bound; replaces the old raw colour bars.
let drawGpuTestBars () =
    if gpuReady = 1 then gfxDemoScene ()

// Let host-side ivshmem experiments complete before later driver init.
let _ = gpuDetectIvshmemFake ()
if gpuReady = 0 then
    let _ = gpuDetectFakeDisplay ()
    ()
drawGpuTestBars ()

// --- PCI scan ---
putS "[PCI] Bus scan:\n"
pciScan ()
putS "[PCI] Scan done\n"

// --- BGA framebuffer (legacy, before GPU abstraction takes over) ---
bgaFind ()
if bgaFound = 1 then
    putS "[VGA] bar0="
    putx32 bgaFbAddr
    nl ()
    bgaSetMode bgaFbAddr 640 480
    putS "[VGA] 640x480x32\n"

// --- Find virtio-blk ---
virtioBlkFind ()
if vblkFound = 1 then
    putS "[BLK] Found bar0="
    putx32 vblkBar0
    nl ()
    pciEnableBusMaster vblkBus vblkDev vblkFunc

    // Reset device
    let nb = vblkBar0
    portOut8 (nb + 0x12) 0       // reset
    portOut8 (nb + 0x12) 1       // ACKNOWLEDGE
    portOut8 (nb + 0x12) 3       // ACKNOWLEDGE + DRIVER

    // Read and accept features
    let _ = portIn32 (nb + 0x00)
    portOut32 (nb + 0x04) 0      // accept no optional features

    // Init queue
    virtioBlkInitQueue ()
    putS "[BLK] Queue sz="
    putd vqSize
    nl ()

    // DRIVER_OK
    portOut8 (nb + 0x12) 7

    // Read sector 0 (MBR / FAT boot sector)
    let sectorBuf = pageAlloc ()
    if sectorBuf <> 0 then
        let rc = virtioBlkRead 0 sectorBuf
        if rc = 1 then
            putS "[BLK] Sector 0: "
            // Print first 16 bytes as hex
            let mutable i = 0
            while i < 16 do
                putx8 (ptrRead8 (sectorBuf + i))
                putc 32
                i <- i + 1
            nl ()

            // Check for FAT signature at offset 510: 0x55 0xAA
            let sig0 = ptrRead8 (sectorBuf + 510)
            let sig1 = ptrRead8 (sectorBuf + 511)
            if sig0 = 0x55 && sig1 = 0xAA then
                putS "[BLK] Valid boot sig\n"
            else
                putS "[BLK] No boot sig\n"
        else
            putS "[BLK] Read failed\n"
    else
        putS "[BLK] No mem\n"
else
    putS "[BLK] Not found\n"

// --- Init generalized virtqueue context (needed before SCSI/NET init) ---
if vqCtxBase = 0 then
    vqCtxBase <- pageAllocContiguous 1
    if vqCtxBase <> 0 then
        memzero vqCtxBase 4096

// --- Find and init virtio-scsi ---
virtioScsiFind ()
if vscsiFound = 1 then
    putS "[SCSI] Found bar0="
    putx32 vscsiBar0
    nl ()
    virtioScsiInit ()
else
    putS "[SCSI] Not found\n"

// --- Read current CS for IDT entries ---
currentCS <- cpuReadCS ()

// --- Replace UEFI GDT with our own (kernel+user segments, TSS), set up the
// LAPIC, IDT (#PF + ring-3-aware timer ISR) and SYSCALL MSRs. The ring-3
// isolated proc itself is spawned near the end of init, as a scheduled proc.
usermodeInit ()
usermodeLoadGdt ()
currentCS <- 0x08
lapicInit ()
putS "[LAPIC] Init base="
putx32 lapicBase
putS " firmware-base="
putx lapicMsrBase
putS " was-x2apic="
putd lapicWasX2
nl ()
idtInit ()
putS "[IDT] Init\n"
panicInit ()   // panic area/stack/context: CPU exceptions -> crash screen
putS "[PANIC] area="
putx32 panicArea
putS " stack top="
putx32 panicStackTop
putS " ctx="
putx32 panicCtx
putS " gc-trampoline="
putx (ctxRead64 72)
putS " code-base="
putx (panicCodeBase ())
nl ()
usermodeRegisterFaultHandlers ()
usermodeInitSyscall ()
// Every vector that can fire now has a handler (exceptions, LAPIC timer,
// spurious, device MSIs as their drivers install them), so run the kernel
// with interrupts on. (usermodeLoadGdt's cli used to leave them off for good.)
cpuSti ()
putS "[CPU] IF="
putd (cpuIfEnabled ())
nl ()

// --- Calibrate TSC ---
calibrateTsc ()
putS "[TSC] "
putd tscPerLapicX256
putS " rx256\n"
tscCalibrateAbs ()
putS "[TSC] "
putd tscPerUs
putS " MHz via="
putd tscCalibSource
putS " (1=PM timer 2=PIT 3=HPET 4=CPUID.15 5=CPUID.16 0=none) invariant="
putd tscInvariant
putS " cpuid15-hz="
putd tscCpuidHz
putS " cpuid16-mhz="
putd tscCpuidMhz16
putS " hpet="
putx hpetBase
putS " period-fs="
putd hpetPeriodFs
nl ()

putS "[TMR] Skip\n"

// --- Init process table ---
procTableInit ()
putS "[PROC] Init\n"

// --- Init per-CPU state and locks ---
perCpuInit ()
setMyPid 0  // BSP is PID 0
putS "[SMP] Per-CPU init\n"

// --- Init timer queue ---
timerInit ()

// --- GPU detection and init ---
if gpuReady = 0 then
    gopReadInfo ()  // Try to read UEFI GOP info from 0x1000
    gpuDetect ()    // Scan PCI for display controllers, bind backend
    drawGpuTestBars ()
gfxAfterBind ()  // gfx.fs: demo frames, then mirror the kernel log on screen
logPrintPrevious 12   // last lines of the previous boot (e.g. its panic), on screen too

// --- Hypervisor init (Intel VMX or AMD SVM) ---
// Only when there is a guest to run: VMXON/SVME change CPU state (CR0/CR4
// fixed bits, IA32_FEATURE_CONTROL lock) for nothing on a plain PC.
if hvLinuxTestReady () = 1 then
    hvInit ()
    if hvEnabled = 1 then
        hvTestHlt ()
else
    putS "[HV] init skipped (no guest disk: needs virtio-blk and hvLinuxTest=1)\n"

// --- Find and init virtio-net ---
virtioNetFind ()
if vnetFound = 1 then
    putS "[NET] Found bar0="
    putx32 vnetBar0
    nl ()

    // Allocate notification page
    notifyPage <- pageAllocContiguous 1
    if notifyPage <> 0 then
        memzero notifyPage 4096
        vnetRxFlag <- notifyPage  // RX flag at notifyPage+0

    // Set up MSI-X ISR stubs (needs isrStubPage from IDT init)
    msixIsrSetup vnetRxFlag

    // Init device (queues, MSI-X, DRIVER_OK, read MAC)
    virtioNetInit ()
else
    putS "[NET] Not found\n"

// --- Find and init xHCI USB controller ---
xhciPciScan ()
if xhciFound = 1 then
    putS "[XHCI] Found bar="
    putx xhciBar
    nl ()
    xhciInit ()
    xhciEnumeratePorts ()
else
    putS "[XHCI] Not found\n"

// --- Direct ptrWrite32/ptrRead32 test ---
putS "[P32] "
let p32buf = pageAllocContiguous 1
ptrWrite32 p32buf 0xAA
ptrWrite32Off p32buf 4 0xBB
ptrWrite32Off p32buf 8 0xCC
let p32_v0 = ptrRead32 p32buf
let p32_v1 = ptrRead32Off p32buf 4
let p32_v2 = ptrRead32Off p32buf 8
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
let m4_addr = m4
msgRelease m4  // freed to slab
let m5 = msgAlloc 8  // should reuse m4's slot
let m5_reused = if m5 = m4_addr then 1 else 0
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
let arenaPool = pageAllocContiguous 16
if arenaPool <> 0 then
    msgArenaBase <- arenaPool
    msgArenaOff <- arenaPool
    msgArenaEnd <- arenaPool + 16 * 4096

// --- Spawn test ---
let testRb = ringCreate 16

let pid1 = spawn (fun () ->
    let _ = ringTryWrite testRb 42
    let _ = ringTryWrite testRb 99
    ()
)
putS "[SPAWN] "
putS "pid="
putd pid1
nl ()

// --- Timed sleep test ---
// Spawn a process that sleeps for a known TSC duration and reports elapsed time
let sleepTestRb = ringCreate 16

// Target: ~50ms worth of TSC ticks (use calibration data)
// LAPIC ticks for 50ms ≈ 50000 * (lapic freq / 1000)
// We know tscPerLapicTick from calibration, so TSC ticks for N LAPIC ticks = N * tscPerLapicTick
// Use 500000 LAPIC ticks as the sleep duration
// Sleep for 100M LAPIC ticks — calculate TSC equivalent using x256 ratio
let sleepLapicTicks = 100000000
let sleepTscTimeout = (sleepLapicTicks / 256) * tscPerLapicX256

// sync with a timeout must return NOT_READY once the time has passed
// (it used to re-arm forever, so `sync Never t` never returned).
let sleepTestOne (name: string) (evt: Event) (t: int) =
    let tBefore = cpuRdtsc ()
    let rc = sync evt t
    let elapsed = cpuRdtsc () - tBefore
    putS "[SLEEP] "
    putS name
    putS " rc="
    putd rc
    putS " elapsed/expected="
    putd ((elapsed * 100) / t)
    putS "% "
    if rc = NOT_READY && elapsed >= t then putS "PASS\n"
    else
        putS "FAIL\n"
        kernelPanic "sync timeout test failed (see [SLEEP] line)"
    elapsed

let sleepTestRun () =
    let elapsed = sleepTestOne "sync Never" Never sleepTscTimeout
    let emptyRb = ringCreate 4
    let _ = sleepTestOne "sync Recv(empty)" (Recv emptyRb) (sleepTscTimeout / 4)
    let _ = ringTryWrite sleepTestRb elapsed
    let _ = ringTryWrite sleepTestRb sleepTscTimeout
    ()

let pid2 = spawn (fun () -> sleepTestRun ())
putS "[SLEEP] "
putS "pid="
putd pid2
putS " timeout="
putd sleepTscTimeout
nl ()

cryptoSelfTest ()

// --- Spawn SCSI block driver + FAT32 ---
if vscsiFound = 1 then
    let scsiCmdRing = ringCreate 16
    let scsiRespRing = ringCreate 16
    let scsiWrCmdRing = ringCreate 16
    let scsiWrRespRing = ringCreate 16
    let scsiPid = spawn (fun () -> scsiBlkProc scsiCmdRing scsiRespRing scsiWrCmdRing scsiWrRespRing)
    let scsiFsPid = spawn (fun () -> fat32Proc "SCSI" scsiCmdRing scsiRespRing scsiWrCmdRing scsiWrRespRing)
    putS "[SCSI] blk="
    putd scsiPid
    putS " fs="
    putd scsiFsPid
    nl ()

// --- USB: xHCI driver process (owns the controller) + HID client ---
usbStackStart ()

// --- Spawn USB block client + JFS + VFS ---
if usbMscSlot > 0 then
    let usbCmdRing = ringCreate 16
    let usbRespRing = ringCreate 16
    let usbWrCmdRing = ringCreate 16
    let usbWrRespRing = ringCreate 16
    let usbPid = spawn (fun () -> usbBlkProc usbCmdRing usbRespRing usbWrCmdRing usbWrRespRing)
    // FS ring pair (JFS <-> VFS)
    let fsReqRing = ringCreate 16
    let fsRespRing = ringCreate 16
    let jfsMem = pageAllocContiguous 19
    if jfsMem = 0 then putS "[JFS] pre-alloc fail\n"
    else memzero jfsMem (19 * 4096)
    // Store FS ring addresses in jfsMem page 18 (spare) to keep jfsProc at 6 params
    ptrWrite64 (jfsMem + 18 * 4096) fsReqRing
    ptrWrite64 (jfsMem + 18 * 4096 + 8) fsRespRing
    let usbFsPid = spawn (fun () -> jfsProc "USB" usbCmdRing usbRespRing usbWrCmdRing usbWrRespRing jfsMem)
    // VFS ring pair (client <-> VFS)
    let vfsReqRing = ringCreate 16
    let vfsRespRing = ringCreate 16
    let vfsMem = pageAllocContiguous 6
    if vfsMem = 0 then putS "[VFS] pre-alloc fail\n"
    else memzero vfsMem (6 * 4096)
    let vfsPid = spawn (fun () -> vfsProc fsReqRing fsRespRing vfsReqRing vfsRespRing vfsMem)
    putS "[USB] blk="
    putd usbPid
    putS " jfs="
    putd usbFsPid
    putS " vfs="
    putd vfsPid
    nl ()
    // --- VFS test ---
    let vfsTestPid = spawn (fun () ->
        let vfsSend (msg: int) =
            let _ = ringTryWriteWake vfsReqRing msg
            sync (Recv vfsRespRing) 0
        // Helper: copy string bytes into msg payload at offset
        let copyName (msg: int) (off: int) (strAddr: int) (len: int) =
            let rp = msgPayload msg + off
            let mutable i = 0
            while i < len do
                ptrWrite8 (rp + i) (ptrRead8 (strAddr + i))
                i <- i + 1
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
            copyName m1 20 (objAddr "data" + 16) 4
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
                copyName m2 16 (objAddr "app" + 16) 3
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
                copyName m3 20 (objAddr "hello.txt" + 16) 9
                let r3 = vfsSend m3
                if r3 > 0 then
                    if msgReadI32 r3 0 = 1 then helloIno <- msgReadI32 r3 4
                    msgRelease r3
            putS "[VFS-T] create hello.txt ino="
            putd helloIno
            nl ()

        if helloIno > 0 then
            // 4. Write "hello from vfs" (VFS_WRITE=3)
            let wdata = objAddr "hello from vfs" + 16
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
                        let rrp = msgPayload r5 + 8
                        let mutable ri = 0
                        while ri < rlen do
                            putc (ptrRead8 (rrp + ri))
                            ri <- ri + 1
                    else
                        putS "FAIL"
                    nl ()
                    msgRelease r5

        if dataIno > 0 && helloIno > 0 then
            // 6. SET_PERM p:app=READ on /data (VFS_SET_PERM=11)
            let m6 = msgAlloc 24
            if m6 > 0 then
                msgWriteI32 m6 0 11
                msgWriteI32 m6 4 0
                msgWriteI32 m6 8 dataIno
                msgWriteI32 m6 12 3
                msgWriteI32 m6 16 1
                copyName m6 20 (objAddr "app" + 16) 3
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
                copyName m7 16 (objAddr "app" + 16) 3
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
                let wp = msgPayload m10 + 20
                ptrWrite8 wp 104
                ptrWrite8 (wp + 1) 97
                ptrWrite8 (wp + 2) 99
                ptrWrite8 (wp + 3) 107
                ptrWrite8 (wp + 4) 0
                let r10 = vfsSend m10
                if r10 > 0 then
                    putS "[VFS-T] cap_write(deny)="
                    putd (msgReadI32 r10 0)
                    nl ()
                    msgRelease r10

        putS "[VFS-T] done\n"
    )
    putS "[VFS-T] pid="
    putd vfsTestPid
    nl ()

// --- Spawn GPU driver process ---
if gpuReady = 1 then
    let gpuReqRing = ringCreate 16
    let gpuRespRing = ringCreate 16
    let gpuPid = spawn (fun () -> gpuProc gpuReqRing gpuRespRing)
    putS "[GPU] pid="
    putd gpuPid
    nl ()
gtBoot ()   // track J3: Intel GT owner proc (+ self-test with fw_cfg opt/fsc/gttest)

// --- Spawn merged network stack process ---
if vnetFound = 1 then
    let netPid = spawn (fun () -> netProc ())
    putS "[NET] pid="
    putd netPid
    nl ()

// --- Intel I225/I226 NIC (os/igc.fs): probe, init, driver + test procs ---
igcBoot ()

// --- Spawn the ring-3 isolated proc (run by a native host proc) ---
let umHostPid = usermodeStartIsolated ()
umLatStart ()

// --- Boot APs ---
bootAPs ()

// --- SMP test: processes that yield to exercise AP scheduling ---
let mutable si = 0
while si < 4 do
    let p = spawn (fun () ->
        let mutable j = 0
        while j < 3 do
            yield_ ()
            j <- j + 1
    )
    putS "[SMP-T] pid="
    putd p
    nl ()
    si <- si + 1

// --- PS/2 keyboard (i8042, IRQ1 via the IOAPIC) + console proc ---
ps2Init ()
let conPid = spawnWith 16384 0 50 (fun () -> conProc ())
putS "[CON] console pid="
putd conPid
putS " (type help + Enter)\n"
mprocHook ()   // track M: no-op unless fw_cfg opt/fsc/mbench is set

// --- HID-over-I2C touchpad (LPSS I2C) + ACPI Embedded Controller (track T) ---
tpdStart ()
ecStart ()

// console input ring (input.fs): keys, pointer motion, buttons. Set before
// the scheduler starts, so before the console proc first runs.
conInputRing <- inputSubscribe ((1 <<< INPUT_KEY) ||| (1 <<< INPUT_REL) ||| (1 <<< INPUT_BTN))

// input source proc: PS/2 / USB HID events -> input.fs rings
let inputSrcPid = spawnWith 16384 0 50 (fun () -> inputSrcProc ())

// --- DEBUG (track T for L, not for landing): dump the console / input ring state every 15 s
let dbgState (pid: int) =
    putS " pid="
    putd pid
    putS " state="
    putd (ptrRead64 (procDesc pid + procState))
let dbgHead () =
    putS "[DBG] con"
    dbgState conPid
    putS " ring="
    putx conInputRing
    putS " ps2Trace="
    putd ps2Trace
    putS " src"
    dbgState inputSrcPid
    nl ()
let dbgRing (rb: int) =
    putS " head="
    putd (ptrRead32 rb)
    putS " tail="
    putd (ptrRead32 (rb + 4))
    putS " cap="
    putd (ptrRead32 (rb + 8))
let dbgWaiter (rb: int) =
    let w = ptrRead32 (rb + 12)
    putS " waiter="
    putd w
    if w > 0 then dbgState w
let dbgSub (i: int) =
    let rb = inputSubRing.[i]
    putS "[DBG] sub "
    putd i
    putS " ring="
    putx rb
    putS " mask="
    putx inputSubMask.[i]
    putS " drops="
    putd inputSubDrops.[i]
    dbgRing rb
    dbgWaiter rb
    nl ()
let dbgDump () =
    dbgHead ()
    let mutable i = 0
    while i < inputSubCount do
        dbgSub i
        i <- i + 1
let dbgProc () =
    let mutable k = 0
    while k < 22 do
        let _ = sync Never (15000 * 1000 * (if tscPerUs > 0 then tscPerUs else 1000))
        dbgDump ()
        k <- k + 1
let dbgPid = spawnWith 16384 0 50 (fun () -> dbgProc ())


// --- Crash tests (QEMU fw_cfg opt/fsc/debug) ---
let debugMode = fwcfgDebugMode ()
if debugMode <> 0 then
    putS "[DEBUG] opt/fsc/debug="
    putc debugMode
    nl ()
    if debugMode >= 0x41 && debugMode <= 0x5A then
        let _ = spawn (fun () -> debugCrashProc debugMode)
        ()
    else
        debugCrash debugMode

// --- Done with init, enter scheduler ---
bootStackCheck ()
putS "[BOOT] rsp="
putx32 (cpuReadRsp ())
nl ()
putS "[fsc] Ready.\n"

let mutable dbgCount = 0
// BSP Scheduler loop (PID 0)
// Lock protocol: we hold schedLock at the start of each iteration.
// On first entry and after HLT, we acquire it explicitly.
// On return from processSwitch, we inherit it from yield_/processExit/sync.
let rec schedulerLoop () =
    // schedLock is held here
    let mark = allocPtrNow ()
    // Convert YIELDING→READY (AP yield_ sets YIELDING; state saved by processSwitch)
    schedYieldingToReady 1
    checkTimers ()
    collectSleepDeadlines ()
    checkTimers ()
    schedAllocCheck mark "BSP scheduler allocated (timers / sleep deadlines)"
    let next = findNextReady ()
    schedAllocCheck mark "BSP scheduler allocated (findNextReady)"
    if next = -1 then
        // No ready process — check if any processes are still alive
        let anyAlive = schedAnyAlive 1
        spinUnlock schedLock
        if anyAlive = 0 then
            putS "[SCH] done ap="
            putd apSchedCount
            nl ()
        else
            // (no checkTimers here: schedLock is released, and the timer heap
            // is shared with the AP schedulers; the next round checks it
            // under the lock)
            // Yield CPU time in idle loop (critical for QEMU TCG mode)
            schedIdle bspLapicId
            schedAllocCheck mark "BSP scheduler allocated (idle)"
            spinLock schedLock
            schedulerLoop ()
    else
        // Mark target RUNNING while holding lock
        schedBusy bspLapicId
        ptrWrite64 (procDesc next + procState) PROC_RUNNING
        currentPid <- next
        setMyPid next
        spinUnlock schedLock
        // Context switch — when process yields/exits, it acquires schedLock
        // before processSwitch back to us, so we inherit the lock
        let prev = procDesc 0
        let nextCtx = ptrRead64 (procDesc next + procCtxPtr)
        processSwitch (prev + procSaveRSP) (procDesc next + procSaveRSP) nextCtx
        // Returned: we hold schedLock (transferred from yield_/processExit/sync)
        procStackCheck next
        schedAllocCheck mark "BSP scheduler allocated (dispatch / procStackCheck)"
        schedulerLoop ()

// Signal APs they can start scheduling
churnStart ()
irqStormStart ()
delayInstallSleep ()
putS "[SCHED] alloc guard self-test bytes="
putd (schedAllocProbe ())
putS " guard="
putd schedAllocGuard
nl ()
syncWrapStart ()
putS "[BSP] setting apReadyFlag\n"
apSignalReady ()
cpuMfence ()
putS "[BSP] flag set, entering scheduler\n"

// Initial lock acquisition, then enter scheduler
kernelHeapFreeze ()      // PID 0 must not allocate from here on (ap.fs / proc.fs)
spinLock schedLock
schedulerLoop ()

// --- Check spawn test results ---
putS "[TEST] "
let tv1 = ringTryRead testRb
let tv2 = ringTryRead testRb
putd tv1; putc 32; putd tv2; nl ()
// Expected: [TEST] 42 99

// --- Check sleep test results ---
let sleepElapsed = ringTryRead sleepTestRb
let sleepExpected = ringTryRead sleepTestRb
putS "[SLEEP] "
putS "elapsed="
putd sleepElapsed
putS " expected="
putd sleepExpected
nl ()
// If elapsed ≈ expected (within ~2x), the timer is working correctly
// Ratio = elapsed / expected (should be close to 1)
if sleepExpected > 0 then
    let pct = (sleepElapsed * 100) / sleepExpected
    putS "[SLEEP] "
    putS "ratio="
    putd pct
    putS "%\n"

// Halt loop
let rec halt () =
    cpuHlt ()
    halt ()
halt ()
