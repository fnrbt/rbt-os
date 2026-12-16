[<AutoOpen>]
module Ahci

// ============================================================================
// AHCI (SATA) driver, AHCI 1.3.1, track V.
//
// Init (kernel context, polled): BIOS/OS handoff, GHC.AE, GHC.HR reset, per
// implemented port: stop engines, command list + FIS area, clear SERR/IS,
// FRE, spin-up, wait for link (SSTS.DET=3) and BSY/DRQ clear, ST; IDENTIFY
// DEVICE -> bdevRegister. MSI (single message) when the HBA has it.
// Runtime: one driver process per HBA; one non-queued command (slot 0) in
// flight per port, ports run in parallel; requests queue per port.
// Commands: READ/WRITE DMA EXT, FLUSH CACHE EXT.
// ============================================================================

let ahciMaxHba = 4
let mutable ahciCount = 0
let ahciHbas : int[] = Array.zeroCreate 4

// HBA state page (i64): +0 abar +8 pi +16 ncs +24 s64a +32 vec +40 bus
// +48 dev +56 func +64 ring +72 idx +80 port-state ptrs (32 x 8 @ +256)
let AH_ABAR = 0
let AH_PI = 8
let AH_S64 = 24
let AH_VEC = 32
let AH_BUS = 40
let AH_DEV = 48
let AH_FUNC = 56
let AH_RING = 64
let AH_IDX = 72
let AH_LOST = 80       // lost interrupts detected by the watchdog
let AH_WDPEND = 88     // watchdog: completion visible at the previous tick
let AH_WDIRQ = 96      // watchdog: irq count at that tick
let AH_FAULT = 104     // test knob: drop one interrupt (fw_cfg opt/fsc/stor_fault)
let AH_IRQS = 112      // interrupt wakes seen
let AH_PORTS = 256

// Port state page (i64)
let AP_NUM = 0
let AP_REGS = 8
let AP_CLB = 16
let AP_FB = 24
let AP_CTBA = 32
let AP_INFL = 40      // in-flight request msg (0 none)
let AP_T0 = 48
let AP_BS = 56
let AP_NBLK = 64
let AP_FIFO = 72      // pending request ring
let AP_PRESENT = 80
let AP_DONE = 88
let AP_ERRS = 96
let AP_HBA = 104
let AP_DEVIDX = 112

let ahciTimeoutUs = 30000000

let ahGet (h: int) (off: int) = ptrRead64 (h + off)
let ahSet (h: int) (off: int) (v: int) = ptrWrite64 (h + off) v
let hbaR (h: int) (off: int) = ptrRead32 (ahGet h AH_ABAR + off)
let hbaW (h: int) (off: int) (v: int) = ptrWrite32 (ahGet h AH_ABAR + off) v
let portR (ps: int) (off: int) = ptrRead32 (ahGet ps AP_REGS + off)
let portW (ps: int) (off: int) (v: int) = ptrWrite32 (ahGet ps AP_REGS + off) v

let bit31 = 1 <<< 31

let ahciLog (h: int) (s: string) =
    putS "[AHCI"
    putd (ahGet h AH_IDX)
    putS "] "
    putS s

let ahciPortLog (ps: int) (s: string) =
    putS "[AHCI"
    putd (ahGet (ahGet ps AP_HBA) AH_IDX)
    putS " p"
    putd (ahGet ps AP_NUM)
    putS "] "
    putS s

// Wait until (portR off &&& mask) = want, up to us. 1 = ok
let ahciPortWait (ps: int) (off: int) (mask: int) (want: int) (us: int) =
    let dl = bdevDeadline us
    let mutable ok = 0
    let mutable gone = 0
    while ok = 0 && gone = 0 do
        if (portR ps off &&& mask) = want then ok <- 1
        elif bdevExpired dl = 1 then gone <- 1
        else delayUs 10
    ok

// Stop command engine + FIS receive (PxCMD.ST, FRE; wait CR, FR clear)
let ahciPortStop (ps: int) =
    let cmd = portR ps 0x18
    portW ps 0x18 (cmd &&& ~~~1)
    let a = ahciPortWait ps 0x18 0x8000 0 500000
    let cmd2 = portR ps 0x18
    portW ps 0x18 (cmd2 &&& ~~~0x10)
    let b = ahciPortWait ps 0x18 0x4000 0 500000
    a &&& b

let ahciPortStart (ps: int) =
    let _ = ahciPortWait ps 0x18 0x8000 0 500000
    portW ps 0x18 (portR ps 0x18 ||| 0x10 ||| 1)

// Command header slot 0 + FIS + one PRD. write: 1 = host->device
let ahciBuild (ps: int) (cmd: int) (lba: int) (cnt: int) (buf: int) (bytes: int) (write: int) =
    let clb = ahGet ps AP_CLB
    let ct = ahGet ps AP_CTBA
    memzero ct 256
    let prdtl = if bytes > 0 then 1 else 0
    // DW0: CFL=5 dwords, W, C(clear BSY on R_OK), PRDTL
    ptrWrite32 clb (5 ||| (write <<< 6) ||| (1 <<< 10) ||| (prdtl <<< 16))
    ptrWrite32 (clb + 4) 0
    ptrWrite32 (clb + 8) (ct &&& u32Mask)
    ptrWrite32 (clb + 12) (ct >>> 32)
    // H2D register FIS
    ptrWrite8 ct 0x27
    ptrWrite8 (ct + 1) 0x80
    ptrWrite8 (ct + 2) cmd
    ptrWrite8 (ct + 4) (lba &&& 0xFF)
    ptrWrite8 (ct + 5) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (ct + 6) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (ct + 7) 0x40
    ptrWrite8 (ct + 8) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (ct + 9) ((lba >>> 32) &&& 0xFF)
    ptrWrite8 (ct + 10) ((lba >>> 40) &&& 0xFF)
    ptrWrite8 (ct + 12) (cnt &&& 0xFF)
    ptrWrite8 (ct + 13) ((cnt >>> 8) &&& 0xFF)
    if bytes > 0 then
        let prd = ct + 0x80
        ptrWrite32 prd (buf &&& u32Mask)
        ptrWrite32 (prd + 4) (buf >>> 32)
        ptrWrite32 (prd + 8) 0
        ptrWrite32 (prd + 12) ((bytes - 1) ||| bit31)

// Issue slot 0
let ahciIssue (ps: int) =
    ahSet ps AP_T0 (cpuRdtsc ())
    cpuMfence ()
    portW ps 0x38 1

// Poll slot 0: -2 busy, 0 done ok, >0 error (TFD | 0x20000)
let ahciPoll (ps: int) =
    let is = portR ps 0x10
    if (is &&& (1 <<< 30)) <> 0 then 0x20000 ||| (portR ps 0x20 &&& 0xFFFF)
    elif (portR ps 0x38 &&& 1) <> 0 then -2
    else
        let tfd = portR ps 0x20
        if (tfd &&& 1) <> 0 then 0x20000 ||| (tfd &&& 0xFFFF) else 0

// Clear port + HBA interrupt status for this port
let ahciAck (ps: int) =
    portW ps 0x10 (portR ps 0x10)
    let h = ahGet ps AP_HBA
    hbaW h 0x08 (1 <<< ahGet ps AP_NUM)

// Error recovery: restart the port engine, clear errors
let ahciRecover (ps: int) =
    let _ = ahciPortStop ps
    portW ps 0x30 u32Mask
    portW ps 0x10 u32Mask
    let _ = ahciPortWait ps 0x20 0x88 0 1000000
    ahciPortStart ps

// Synchronous polled command (init time). Returns 0 or error.
let ahciExecPolled (ps: int) (cmd: int) (lba: int) (cnt: int) (buf: int) (bytes: int) (write: int) =
    ahciBuild ps cmd lba cnt buf bytes write
    ahciIssue ps
    let dl = bdevDeadline 5000000
    let mutable st = -2
    while st = -2 do
        st <- ahciPoll ps
        if st = -2 && bdevExpired dl = 1 then st <- -1
        if st = -2 then delayUs 10
    ahciAck ps
    if st <> 0 then ahciRecover ps
    st

// Print ATA string (byte-swapped words)
let ahciPutAta (a: int) (words: int) =
    let mutable i = 0
    let mutable last = 0
    while i < words * 2 do
        let ch = ptrRead8 (a + (i ^^^ 1))
        if ch <> 32 then last <- i + 1
        i <- i + 1
    i <- 0
    while i < last do
        let ch = ptrRead8 (a + (i ^^^ 1))
        putc (if ch >= 32 && ch < 127 then ch else 63)
        i <- i + 1

// IDENTIFY DEVICE + register the disk
let ahciIdentify (ps: int) =
    let buf = pageAlloc ()
    if buf = 0 then 0
    else
        memzero buf 4096
        let st = ahciExecPolled ps 0xEC 0 0 buf 512 0
        if st <> 0 then
            ahciPortLog ps "IDENTIFY failed st="
            putx st
            nl ()
            pageFree buf
            0
        else
            let w83 = ptrRead16 (buf + 166)
            let lba48 = (w83 >>> 10) &&& 1
            let n48 = ptrRead64 (buf + 200) &&& ((1 <<< 48) - 1)
            let n28 = ptrRead32 (buf + 120)
            let nblk = if lba48 = 1 && n48 > 0 then n48 else n28
            let w106 = ptrRead16 (buf + 212)
            let lss = if (w106 &&& 0xC000) = 0x4000 && (w106 &&& 0x1000) <> 0 then ptrRead32 (buf + 234) * 2 else 512
            ahSet ps AP_BS lss
            ahSet ps AP_NBLK nblk
            ahciPortLog ps "model=\""
            ahciPutAta (buf + 54) 20
            putS "\" sn=\""
            ahciPutAta (buf + 20) 10
            putS "\" lba48="
            putd lba48
            putS " "
            putd nblk
            putS " x "
            putd lss
            putS "B\n"
            pageFree buf
            if lba48 = 0 || lss <> 512 then
                ahciPortLog ps "unsupported (needs LBA48, 512B logical sectors)\n"
                0
            else 1

// Bring up one port; returns port-state page or 0
let ahciPortInit (h: int) (p: int) =
    let ps = pageAllocContiguous 1
    let mem = pageAllocContiguous 2
    if ps = 0 || mem = 0 then 0
    else
        memzero ps 4096
        memzero mem 8192
        ahSet ps AP_NUM p
        ahSet ps AP_REGS (ahGet h AH_ABAR + 0x100 + p * 0x80)
        ahSet ps AP_HBA h
        ahSet ps AP_CLB mem
        ahSet ps AP_FB (mem + 1024)
        ahSet ps AP_CTBA (mem + 4096)
        let _ = ahciPortStop ps
        portW ps 0x00 (mem &&& u32Mask)
        portW ps 0x04 (mem >>> 32)
        portW ps 0x08 ((mem + 1024) &&& u32Mask)
        portW ps 0x0C ((mem + 1024) >>> 32)
        portW ps 0x30 u32Mask
        portW ps 0x10 u32Mask
        // FIS receive on, spin-up (staggered spin-up HBAs need SUD), power on
        portW ps 0x18 (portR ps 0x18 ||| 0x10 ||| 0x2 ||| 0x4)
        let link = ahciPortWait ps 0x28 0xF 3 1000000
        if link = 0 then 0
        else
            portW ps 0x30 u32Mask
            let ready = ahciPortWait ps 0x20 0x88 0 10000000
            let sigv = portR ps 0x24
            if ready = 0 then
                ahciPortLog ps "device busy, skipped\n"
                0
            elif sigv <> 0x101 then
                ahciPortLog ps "not an ATA disk, sig="
                putx32 sigv
                nl ()
                0
            else
                portW ps 0x10 u32Mask
                portW ps 0x14 ((1 <<< 30) ||| (1 <<< 29) ||| (1 <<< 28) ||| (1 <<< 27) ||| 0xF)
                ahciPortStart ps
                if ahciIdentify ps = 0 then 0
                else
                    ahSet ps AP_FIFO (ringCreate 64)
                    ahSet ps AP_PRESENT 1
                    ps

// BIOS/OS handoff (CAP2.BOH): request ownership, wait for BIOS to release
let ahciHandoff (h: int) =
    if (hbaR h 0x24 &&& 1) <> 0 then
        hbaW h 0x28 (hbaR h 0x28 ||| 2)
        let dl = bdevDeadline 2000000
        while (hbaR h 0x28 &&& 1) <> 0 && bdevExpired dl = 0 do
            delayUs 100

// HBA reset; returns 1 ok
let ahciReset (h: int) =
    hbaW h 0x04 (hbaR h 0x04 ||| bit31)
    hbaW h 0x04 (hbaR h 0x04 ||| 1)
    let dl = bdevDeadline 1000000
    while (hbaR h 0x04 &&& 1) <> 0 && bdevExpired dl = 0 do
        delayUs 100
    if (hbaR h 0x04 &&& 1) <> 0 then 0
    else
        hbaW h 0x04 (hbaR h 0x04 ||| bit31)
        1

// 0 = no MSI, poll only (diagnostics)
let ahciIrqEnable = 1
let ahciSetupIrq (h: int) =
    let bus = ahGet h AH_BUS
    let dev = ahGet h AH_DEV
    let fn = ahGet h AH_FUNC
    let cap = pciFindCap bus dev fn 0x05
    if cap <> 0 && ahciIrqEnable = 1 then
        let v = bdevIrqAlloc ()
        if v <> 0 then
            let _ = msiSetup bus dev fn cap v
            pciIntxOff bus dev fn
            ahSet h AH_VEC v
            hbaW h 0x08 u32Mask
            hbaW h 0x04 (hbaR h 0x04 ||| 2)

// Register every working port as a block device
let ahciPorts (h: int) =
    let pi = ahGet h AH_PI
    let mutable n = 0
    let mutable p = 0
    while p < 32 do
        if ((pi >>> p) &&& 1) = 1 then
            let ps = ahciPortInit h p
            if ps <> 0 then
                ahSet h (AH_PORTS + p * 8) ps
                let d = bdevRegister BDEV_AHCI (ahGet h AH_RING) p 512 (ahGet ps AP_NBLK) 256 (ahGet h AH_IDX) 1
                ahSet ps AP_DEVIDX d
                ahciPortLog ps "-> bdev"
                putd d
                nl ()
                n <- n + 1
        p <- p + 1
    n

let ahciInitHba (h: int) =
    let cap = hbaR h 0x00
    ahSet h AH_S64 ((cap >>> 31) &&& 1)
    let vs = hbaR h 0x10
    ahciLog h "ver="
    putd (vs >>> 16)
    putc 46
    putx16 (vs &&& 0xFFFF)
    putS " ports="
    putd ((cap &&& 0x1F) + 1)
    putS " slots="
    putd (((cap >>> 8) &&& 0x1F) + 1)
    putS " s64a="
    putd (ahGet h AH_S64)
    putS " pi="
    putx32 (hbaR h 0x0C)
    nl ()
    ahciHandoff h
    if ahciReset h = 0 then
        ahciLog h "HBA reset timeout\n"
        0
    else
        ahSet h AH_PI (hbaR h 0x0C)
        ahciSetupIrq h
        ahciPorts h

// PCI probe callback: class 01 / subclass 06 / prog-if 01
let ahciProbeFn (bus: int) (dev: int) (fn: int) (cls: int) =
    if (cls >>> 8) = 0x010601 && ahciCount < ahciMaxHba then
        let h = pageAllocContiguous 1
        if h <> 0 then
            memzero h 4096
            let idx = ahciCount
            ahSet h AH_IDX idx
            ahSet h AH_BUS bus
            ahSet h AH_DEV dev
            ahSet h AH_FUNC fn
            pciEnableMemoryBusMaster bus dev fn
            let abar = pciBarAddr bus dev fn 5
            ahSet h AH_ABAR abar
            let _ = pageMapIdentityRange abar 0x1100
            ahSet h AH_RING (ringCreate 64)
            ahciLog h "pci "
            putd bus
            putc 58
            putd dev
            putc 46
            putd fn
            putS " abar="
            putx abar
            nl ()
            if abar <> 0 && ahGet h AH_RING <> 0 && ahciInitHba h > 0 then
                ahciHbas.[idx] <- h
                ahciCount <- idx + 1

let ahciProbeAll () =
    pciForEach ahciProbeFn
    ahciCount

// ============================================================================
// Driver process
// ============================================================================

// Start the next queued request on a port, if idle
let ahciStartNext (ps: int) =
    if ahGet ps AP_INFL = 0 then
        let m = ringTryRead (ahGet ps AP_FIFO)
        if m > 0 then
            let p = msgPayload m
            let rop = ptrRead64 (p + REQ_OP)
            let lba = ptrRead64 (p + REQ_LBA)
            let cnt = ptrRead64 (p + REQ_CNT)
            let acc = bdevAccept m (if rop = BDEV_FLUSH then 0 else cnt * 512)
            let buf = if acc = 0 && rop <> BDEV_FLUSH then bdevReqAddr m else 0
            // HBA without 64-bit DMA (CAP.S64A=0) cannot reach buffers above 4 GiB
            let acc = if acc = 0 && buf + cnt * 512 > (1 <<< 32) && ahGet (ahGet ps AP_HBA) AH_S64 = 0 then BDEV_EINVAL else acc
            if acc <> 0 then bdevComplete m acc
            elif rop <> BDEV_READ && rop <> BDEV_WRITE && rop <> BDEV_FLUSH then bdevComplete m BDEV_EINVAL
            elif rop = BDEV_FLUSH then
                ahciBuild ps 0xEA 0 0 0 0 0
                ahSet ps AP_INFL m
                ahciIssue ps
            elif cnt < 1 || cnt > 256 || (buf &&& 1) <> 0 then bdevComplete m BDEV_EINVAL
            else
                let w = if rop = BDEV_WRITE then 1 else 0
                ahciBuild ps (if w = 1 then 0x35 else 0x25) lba cnt buf (cnt * 512) w
                ahSet ps AP_INFL m
                ahciIssue ps

// Check the in-flight command of a port; complete it when done
let ahciCheck (ps: int) =
    let m = ahGet ps AP_INFL
    if m <> 0 then
        let st = ahciPoll ps
        let late = if cpuRdtsc () - ahGet ps AP_T0 > ahciTimeoutUs * bdevTscPerUs () then 1 else 0
        if st <> -2 || late = 1 then
            ahciAck ps
            ahSet ps AP_INFL 0
            if st <> 0 then
                ahSet ps AP_ERRS (ahGet ps AP_ERRS + 1)
                ahciPortLog ps "command error st="
                putx st
                nl ()
                ahciRecover ps
            else ahSet ps AP_DONE (ahGet ps AP_DONE + 1)
            bdevComplete m (if st = -2 then BDEV_ETIMEDOUT else st)

// Queue a request on its port's FIFO (or fail it)
let ahciAccept (h: int) (m: int) =
    let port = ptrRead64 (msgPayload m + REQ_UNIT)
    let ps = if port >= 0 && port < 32 then ahGet h (AH_PORTS + port * 8) else 0
    if ps = 0 then bdevComplete m BDEV_EINVAL
    elif ringTryWrite (ahGet ps AP_FIFO) m = 0 then bdevComplete m BDEV_ENOMEM
    else ()

// One pass over all ports: retire finished commands, start queued ones.
// Returns number of ports still busy.
let ahciPass (h: int) =
    let mutable busy = 0
    let mutable p = 0
    while p < 32 do
        let ps = ahGet h (AH_PORTS + p * 8)
        if ps <> 0 then
            ahciCheck ps
            ahciStartNext ps
            if ahGet ps AP_INFL <> 0 then busy <- busy + 1
        p <- p + 1
    busy

let ahciDrain (h: int) =
    let ring = ahGet h AH_RING
    let mutable go = 1
    while go = 1 do
        let m = ringTryRead ring
        if m <= 0 then go <- 0
        else ahciAccept h m

// Start queued commands on idle ports without retiring any (new-request
// wakes in interrupt mode). Returns number of busy ports.
let ahciStartPass (h: int) =
    let mutable busy = 0
    let mutable p = 0
    while p < 32 do
        let ps = ahGet h (AH_PORTS + p * 8)
        if ps <> 0 then
            ahciStartNext ps
            if ahGet ps AP_INFL <> 0 then busy <- busy + 1
        p <- p + 1
    busy

// Some port's in-flight command has finished (or failed) but is not retired
let ahciWorkVisible (h: int) =
    let mutable v = 0
    let mutable p = 0
    while p < 32 do
        let ps = ahGet h (AH_PORTS + p * 8)
        if ps <> 0 && ahGet ps AP_INFL <> 0 && ahciPoll ps <> -2 then v <- 1
        p <- p + 1
    v

// Lost-interrupt watchdog tick (see nvmeWdTick). 1 = caller must retire.
let ahciWdTick (h: int) (vec: int) =
    let irq = bdevIrqCount vec
    if ahciWorkVisible h = 0 then
        ahSet h AH_WDPEND 0
        0
    elif ahGet h AH_WDPEND = 1 && ahGet h AH_WDIRQ = irq then
        ahSet h AH_WDPEND 0
        ahSet h AH_LOST (ahGet h AH_LOST + 1)
        ahciLog h "warn: lost interrupt, completions found by watchdog lost="
        putd (ahGet h AH_LOST)
        nl ()
        1
    else
        ahSet h AH_WDPEND 1
        ahSet h AH_WDIRQ irq
        0

// Interrupt wake: 1 = retire. The fault knob ignores the 20th one.
let ahciIrqWake (h: int) =
    ahSet h AH_IRQS (ahGet h AH_IRQS + 1)
    ahSet h AH_WDPEND 0
    if ahGet h AH_FAULT = 1 && ahGet h AH_IRQS = 20 then
        ahSet h AH_FAULT 2
        ahciLog h "fault knob: dropping one interrupt\n"
        0
    else 1

// Retire + start. Single-message MSI: a port completing while another
// port's PxIS/IS bit is still set may not raise a new message; the acks
// happen inside the pass, so a second pass re-reads PxCI/PxIS after them.
let ahciRetire (h: int) =
    let _ = ahciPass h
    ahciPass h

let ahciServe (h: int) =
    let ring = ahGet h AH_RING
    let vec = ahGet h AH_VEC
    let flag = if vec <> 0 then bdevIrqFlag vec else pageAlloc ()
    ahSet h AH_FAULT (if vec <> 0 && fwcfgFind "opt/fsc/stor_fault" <> 0 then 1 else 0)
    // Interrupt mode: only the interrupt path retires (new requests just
    // start), and a 100 ms deadline runs the lost-interrupt watchdog.
    // Polling mode: retire every 50 us.
    let pollUs = if vec <> 0 then 100000 else 50
    let tick = pollUs * bdevTscPerUs ()
    let mutable nextTick = cpuRdtsc () + tick
    let mutable wake = 1
    ahciLog h "driver running, irq vector="
    putd vec
    nl ()
    while 1 = 1 do
        ahciDrain h
        // Single-message MSI: a port completing while another port's PxIS/IS
        // bit is still set may not raise a new message. Acks happen inside the
        // pass, so a second pass re-reads PxCI/PxIS on every port after them.
        let _ = ahciPass h
        let busy = if vec = 0 || wake = 1 then ahciRetire h else ahciStartPass h
        wake <- 0
        if busy > 0 then
            let left = nextTick - cpuRdtsc ()
            let tmo = if left < 1 then 1 else left
            let r = bdevSyncFor (Choose(Wrap(Recv ring, fun x -> x), Wrap(WaitFlag flag, fun _ -> 0))) tmo
            if r > 0 then ahciAccept h r
            elif r = 0 then wake <- ahciIrqWake h
            if cpuRdtsc () >= nextTick then
                nextTick <- cpuRdtsc () + tick
                if vec <> 0 && wake = 0 then wake <- ahciWdTick h vec
        else
            let r = sync (Recv ring) 0
            if r > 0 then ahciAccept h r

// Lost interrupts detected over all HBAs
let ahciLostTotal () =
    let mutable n = 0
    let mutable i = 0
    while i < ahciCount do
        n <- n + ahGet ahciHbas.[i] AH_LOST
        i <- i + 1
    n

let ahciStartDrivers () =
    let mutable i = 0
    while i < ahciCount do
        let h = ahciHbas.[i]
        let pid = spawn (fun () -> ahciServe h)
        ahciLog h "driver pid="
        putd pid
        nl ()
        i <- i + 1
    ahciCount
