[<AutoOpen>]
module Ahci

// ============================================================================
// AHCI (SATA) driver, AHCI 1.3.1, track V.
//
// Init (kernel context, polled): BIOS/OS handoff, GHC.AE, GHC.HR reset, per
// implemented port: stop engines, command list + FIS area, clear SERR/IS,
// FRE, spin-up, wait for link (SSTS.DET=3) and BSY/DRQ clear, ST; IDENTIFY
// DEVICE -> bdevRegister. Single-message MSI or shared PCI INTx.
// Runtime: one driver process per HBA; one non-queued command (slot 0) in
// flight per port, ports run in parallel; requests queue per port.
// Commands: READ/WRITE DMA EXT, FLUSH CACHE EXT.
// ============================================================================

let ahciMaxHba = 4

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
let AH_LOST = 80       // completions recovered at command expiry
let private AH_INTX = 88 // route, -1 for MSI
let AH_FAULT = 104     // test knob: drop one interrupt (fw_cfg opt/fsc/stor_fault)
let AH_IRQS = 112      // interrupt wakes seen
let AH_IOMMU = 120
let AH_UNMAPPED = 128  // reported first runtime payload revocation
let AH_PORTS = 256

// Port state page (i64)
let AP_NUM = 0
let AP_REGS = 8
let AP_CLB = 16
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
let AP_CTBA_DMA = 120
let AP_DMA_BYTES = 128
let AP_BOUNCE = 136
let private AP_DESCRIPTORS = 144
let private AP_SERIAL = 152<bytes>
let private AP_MODEL = 176<bytes>
let private AP_WWN = 216<bytes>

let ahciTimeoutUs = 30000000L<us>
let ahciMaxSectors = 256
let ahciSectorBytes = 512<bytes>
let private ahciFatalIrqs = 0x78000000 // task-file, host-bus and interface errors

let ahGet (h: KPtr) (off: int) = int (kRd64 h (off * 1<bytes>))
let ahSet (h: KPtr) (off: int) (v: int) = kWr64 h (off * 1<bytes>) (int64 v)
let ahGetPtr (h: KPtr) (off: int) = kRdPtr h (off * 1<bytes>)
let ahSetPtr (h: KPtr) (off: int) (v: KPtr) = kWrPtr h (off * 1<bytes>) v
let ahMmio (h: KPtr) (off: int) = mmioOf (kRd64 h (off * 1<bytes>))
let ahSetMmio (h: KPtr) (off: int) (v: MmioBase) = kWr64 h (off * 1<bytes>) (int64 v)
let ahDma (h: KPtr) (off: int) = dmaOfDevice (kRd64 h (off * 1<bytes>))
let ahSetDma (h: KPtr) (off: int) (v: DmaAddr) = kWrDma h (off * 1<bytes>) v
let hbaR (h: KPtr) (off: int<regoff>) = regRd32 (ahMmio h AH_ABAR) off
let hbaW (h: KPtr) (off: int<regoff>) (v: int) = regWr32 (ahMmio h AH_ABAR) off v
let portR (ps: KPtr) (off: int<regoff>) = regRd32 (ahMmio ps AP_REGS) off
let portW (ps: KPtr) (off: int<regoff>) (v: int) = regWr32 (ahMmio ps AP_REGS) off v

// Three descriptor pages and one 128 KiB payload window per port, including
// inactive ports. Slot 0 is the only outstanding command on each port.
let private ahciPortSlot (ps: KPtr) = ahGet ps AP_NUM * 35<pages>
let private ahciDataWindow (ps: KPtr) = ioSlot (ahciPortSlot ps + 3<pages>)
let ahciDmaDomain (h: KPtr) = ioLoadDomain h (AH_IOMMU * 1<bytes>)
let private ahciPortDomain (ps: KPtr) = ahciDmaDomain (ahGetPtr ps AP_HBA)
let private ahciTranslated (ps: KPtr) = ioDomainPresent (ahciPortDomain ps)
let ahciBdf (h: KPtr) = bdfOf (ahGet h AH_BUS) (ahGet h AH_DEV) (ahGet h AH_FUNC)

let bit31 = 1 <<< 31

let ahciLog (h: KPtr) (s: string) =
    putS "[AHCI"
    putd (ahGet h AH_IDX)
    putS "] "
    putS s

let ahciPortLog (ps: KPtr) (s: string) =
    putS "[AHCI"
    putd (ahGet (ahGetPtr ps AP_HBA) AH_IDX)
    putS " p"
    putd (ahGet ps AP_NUM)
    putS "] "
    putS s

// Short bounded poll slice (1 ms) for runtime handshakes without a completion interrupt.
let ahciPollSliceUs (remainingUs: int64) : int64 =
    if remainingUs <= 0L then 0L
    elif remainingUs < 1000L then remainingUs
    else 1000L

// Engine stop, ownership and HBA reset have no completion interrupt. In
// process context poll in short 1 ms slices up to the hardware deadline
// rather than sleeping the entire timeout on the first busy read.
let private ahciHandshake limit delay =
    if getMyPid () = 0 then spinUs delay
    else syncUntil Never (deadlineEarliest limit (deadlineInUs 1000L<us>)) |> ignore

// Wait until (portR off &&& mask) = want, up to us. 1 = ok
let ahciPortWait (ps: KPtr) (off: int<regoff>) (mask: int) (want: int) (timeout: int64<us>) =
    let dl = deadlineInUs timeout
    let mutable ok = 0
    let mutable gone = 0
    while ok = 0 && gone = 0 do
        let value = portR ps off
        if isOnes32 value then gone <- 1
        elif (value &&& mask) = want then ok <- 1
        elif deadlinePassed dl then gone <- 1
        else ahciHandshake dl 10L<us>
    ok

// AHCI 1.3.1 §10.1.2: only clear PxCMD.FRE after PxCMD.CR clears and PxCMD remains readable.
let ahciPortCanClearFre (crWaitOk: int) (cmd2: int) : bool =
    crWaitOk = 1 && not (isOnes32 cmd2)

// AHCI 1.3.1 §10.3.1: start command engine only when registers are readable,
// link is established (SSTS.DET=3), and device is idle (TFD BSY/DRQ clear).
let ahciPortCanStart (cmd: int) (tfd: int) (ssts: int) : bool =
    not (isOnes32 cmd) && not (isOnes32 tfd) && not (isOnes32 ssts) &&
    (ssts &&& 0xF) = 3 && (tfd &&& 0x88) = 0

// Stop command engine + FIS receive (PxCMD.ST, FRE; wait CR, FR clear)
let ahciPortStop (ps: KPtr) =
    let cmd = portR ps 0x18<regoff>
    if isOnes32 cmd then 0
    else
        portW ps 0x18<regoff> (cmd &&& ~~~1)
        let a = ahciPortWait ps 0x18<regoff> 0x8000 0 500000L<us>
        let cmd2 = portR ps 0x18<regoff>
        if not (ahciPortCanClearFre a cmd2) then 0
        else
            portW ps 0x18<regoff> (cmd2 &&& ~~~0x10)
            ahciPortWait ps 0x18<regoff> 0x4000 0 500000L<us>

let ahciPortStart (ps: KPtr) =
    if ahciPortWait ps 0x18<regoff> 0x8000 0 500000L<us> = 0 then 0
    else
        let cmd = portR ps 0x18<regoff>
        if isOnes32 cmd then 0
        else
            portW ps 0x18<regoff> (cmd ||| 0x10 ||| 1)
            1

// AHCI 1.3.1 command-slot / port index check (0..ncs, with ncs in 0..31).
let ahciSlotValid (slot: int) (ncs: int) : bool =
    ncs >= 0 && ncs < 32 && slot >= 0 && slot <= ncs

// AHCI 1.3.1 4.2.3.3: PRD DBC encodes (bytes - 1) in 22 bits (even, 1..4 MiB),
// bit 31 = interrupt on completion. Returns -1 when invalid.
let ahciPrdDbc (bytes: int) : int =
    if bytes <= 0 || (bytes &&& 1) <> 0 || bytes > 0x400000 then -1
    else (bytes - 1) ||| (1 <<< 31)

// AHCI 1.3.1 4.2.3.3: DBA is non-zero and word-aligned (bit 0 = 0);
// 32-bit HBAs cannot cross 4 GiB.
let ahciPrdOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && (addr &&& 1L) = 0L &&
    bytes > 0 && (bytes &&& 1) = 0 && bytes <= 0x400000 &&
    (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

// Overflow-safe I/O LBA and sector-count bounds check.
let ahciIoBoundsOk (lba: int64) (count: int64) (blocks: int64) (maxSectors: int) : bool =
    maxSectors > 0 && count >= 1L && count <= int64 maxSectors &&
    lba >= 0L && blocks >= 0L && lba <= blocks && count <= blocks - lba

// ATA IDENTIFY word 106 & words 117-118: logical sector size in bytes (0 on overflow/invalid).
let ahciLogicalSectorSize (w106: int) (wordsPerSec: int) : int =
    if (w106 &&& 0xC000) = 0x4000 && (w106 &&& 0x1000) <> 0 then
        if wordsPerSec <= 0 || wordsPerSec > 0x3FFFFFFF then 0 else wordsPerSec * 2
    else 512

// AHCI 1.3.1 §3.3.1/3.3.3: saved PxCLB (1024B) / PxFB (256B) DMA bases must be
// non-zero, aligned to a power-of-two boundary, and free of full or torn all-ones reads.
let ahciDmaBaseValid (addr: int64) (align: int64) : bool =
    addr > 0L && align > 0L && (align &&& (align - 1L)) = 0L &&
    not (isOnes32 (int addr)) && not (isOnes32 (int (addr >>> 32))) &&
    (addr &&& (align - 1L)) = 0L

// ATA LBA48 register FIS bounds: LBA in 0..(2^48 - 1), sector count in 0..65535.
let ahciLba48Valid (lba: int64) (cnt: int) : bool =
    lba >= 0L && lba <= 0xFFFFFFFFFFFFL && cnt >= 0 && cnt <= 0xFFFF

// Overflow-safe DMA buffer window check for 32-bit/64-bit HBAs (non-zero address, positive length).
let ahciDmaWindowOk (addr: int64) (bytes: int) (s64: bool) : bool =
    addr > 0L && bytes > 0 && (s64 || (addr <= 0x100000000L && int64 bytes <= 0x100000000L - addr))

// True when PxCMD was readable both at port-init entry and at teardown (avoids panic on hot-unplug).
let ahciPortCanStop (cmdInit: int) (cmdNow: int) : bool =
    not (isOnes32 cmdInit) && not (isOnes32 cmdNow)

// Validate scoped S3 AHCI grant: implemented port, positive sector grant within disk geometry.
let ahciGrantValid (port: int) (pi: int) (grantedSectors: int) (diskSectors: int64) : bool =
    port >= 0 && port < 32 && ((pi >>> port) &&& 1) <> 0 &&
    grantedSectors > 0 && diskSectors >= int64 grantedSectors

// Validate AHCI command header/FIS parameters before modifying command slot 0.
let ahciCmdHeaderOk (cmd: int) (write: int) (bytes: int) : bool =
    cmd >= 0 && cmd <= 0xFF && (write = 0 || write = 1) &&
    bytes >= 0 && (bytes = 0 || ((bytes &&& 1) = 0 && bytes <= 0x400000))

// AHCI 1.3.1 §4.2.2 Command Header DW0: CFL=5, W in bit 6, PRDTL in 31:16.
// Never set C (bit 10, Clear Busy upon R_OK) — real HBAs drop PxCI on FIS R_OK before DMA finishes.
let ahciCmdHeaderDw0 (write: int) (prdtl: int) : int =
    5 ||| ((write &&& 1) <<< 6) ||| (prdtl <<< 16)

// Command header slot 0 + FIS + one PRD. write: 1 = host->device
let ahciBuild (ps: KPtr) (cmd: int) (lba: int64) (cnt: int) (buf: DmaAddr) (bytes: int<bytes>) (write: int) =
    if not (ahciLba48Valid lba cnt) then kernelPanic "AHCI: invalid LBA48 command geometry"
    if bytes < 0<bytes> then kernelPanic "AHCI: negative PRD byte count"
    if not (ahciCmdHeaderOk cmd write (int bytes)) then kernelPanic "AHCI: invalid command header"
    let clb = ahGetPtr ps AP_CLB
    let ct = ahGetPtr ps AP_CTBA
    kZero ct 256<bytes>
    let prdtl = if bytes > 0<bytes> then 1 else 0
    kWr32 clb 0<bytes> (ahciCmdHeaderDw0 write prdtl)
    kWr32 clb 4<bytes> 0
    kWrDma clb 8<bytes> (ahDma ps AP_CTBA_DMA)
    kWr8 ct 0<bytes> 0x27
    kWr8 ct 1<bytes> 0x80
    kWr8 ct 2<bytes> cmd
    kWr8 ct 4<bytes> (int (lba &&& 255L))
    kWr8 ct 5<bytes> (int ((lba >>> 8) &&& 255L))
    kWr8 ct 6<bytes> (int ((lba >>> 16) &&& 255L))
    kWr8 ct 7<bytes> 0x40
    kWr8 ct 8<bytes> (int ((lba >>> 24) &&& 255L))
    kWr8 ct 9<bytes> (int ((lba >>> 32) &&& 255L))
    kWr8 ct 10<bytes> (int ((lba >>> 40) &&& 255L))
    kWr8 ct 12<bytes> (cnt &&& 255)
    kWr8 ct 13<bytes> ((cnt >>> 8) &&& 255)
    if bytes > 0<bytes> then
        let dbc = ahciPrdDbc (int bytes)
        if dbc = -1 then kernelPanic "AHCI: invalid PRD byte count"
        kWrDma ct 128<bytes> buf
        kWr32 ct 136<bytes> 0
        kWr32 ct 140<bytes> dbc

// Issue slot 0
let ahciIssue (ps: KPtr) =
    kWrDeadline ps (AP_T0 * 1<bytes>) (deadlineInUs ahciTimeoutUs)
    dmaWmb ()
    portW ps 0x38<regoff> 1

// Poll slot 0: -2 busy, 0 done ok, >0 error (TFD | 0x20000)
let ahciPoll (ps: KPtr) =
    let is = portR ps 0x10<regoff>
    if isOnes32 is then 0x2FFFF
    elif (is &&& ahciFatalIrqs) <> 0 then 0x20000 ||| (portR ps 0x20<regoff> &&& 0xFFFF)
    else
        let ci = portR ps 0x38<regoff>
        if isOnes32 ci then 0x2FFFF
        elif (ci &&& 1) <> 0 then -2
        else
            let tfd = portR ps 0x20<regoff>
            if isOnes32 tfd || (tfd &&& 0x21) <> 0 then 0x20000 ||| (tfd &&& 0xFFFF)
            elif (tfd &&& 0x88) <> 0 then -2
            else 0

// Clear port + HBA interrupt status for this port
let ahciAck (ps: KPtr) =
    let is = portR ps 0x10<regoff>
    if not (isOnes32 is) then
        portW ps 0x10<regoff> is
        let h = ahGetPtr ps AP_HBA
        if not (isOnes32 (hbaR h 0x08<regoff>)) then
            hbaW h 0x08<regoff> (1 <<< ahGet ps AP_NUM)

// Stop DMA and reset the SATA link before reusing slot 0 or returning its buffer.
let ahciRecover (ps: KPtr) =
    if ahciPortStop ps = 0 then
        kernelPanic "AHCI port failed to quiesce after command error"
    // Enable reception before COMRESET so the first D2H FIS can update PxTFD.
    let cmd = portR ps 0x18<regoff>
    let sctl = portR ps 0x2C<regoff>
    if isOnes32 cmd || isOnes32 sctl then false
    else
        portW ps 0x18<regoff> (cmd ||| 0x10)
        let ctl = sctl &&& ~~~0xF
        portW ps 0x2C<regoff> (ctl ||| 1)
        if getMyPid () = 0 then spinUs 1000L<us>
        else syncUntil Never (deadlineInUs 1000L<us>) |> ignore
        portW ps 0x2C<regoff> ctl
        let link = ahciPortWait ps 0x28<regoff> 0xF 3 1000000L<us>
        let ready = link = 1 && ahciPortWait ps 0x20<regoff> 0x88 0 1000000L<us> = 1 &&
                    ahciPortCanStart (portR ps 0x18<regoff>) (portR ps 0x20<regoff>) (portR ps 0x28<regoff>) &&
                    portR ps 0x24<regoff> = 0x101 && portR ps 0x38<regoff> = 0
        if not (isOnes32 (portR ps 0x30<regoff>)) then portW ps 0x30<regoff> (-1)
        ahciAck ps
        if ready then ahciPortStart ps = 1 else false

// PIO Setup can precede the final D2H FIS. Clear nonfatal intermediate
// indications before checking CI again so the final message cannot be masked.
let private ahciProgress ps =
    let mutable st = ahciPoll ps
    if st = -2 then
        let status = portR ps 0x10<regoff>
        if isOnes32 status then st <- 0x2FFFF
        elif status &&& 0xF <> 0 then
            portW ps 0x10<regoff> (status &&& 0xF)
            let h = ahGetPtr ps AP_HBA
            if not (isOnes32 (hbaR h 0x08<regoff>)) then
                hbaW h 0x08<regoff> (1 <<< ahGet ps AP_NUM)
            st <- ahciPoll ps
    st

let private ahciAwait ps limit =
    let h = ahGetPtr ps AP_HBA
    let irq = ahGet h AH_VEC * 1<irqwait>
    let route = ahGet h AH_INTX
    let mutable st = ahciProgress ps
    while st = -2 && not (deadlinePassed limit) do
        let delivered = syncUntil (WaitIrq irq) limit = 1
        st <- ahciProgress ps
        if delivered && route >= 0 then
            if st <> -2 then ahciAck ps
            ioapicRearmIntx route irq
    st

// Synchronous IDENTIFY (init and recovery). A faulting command is quiesced before
// returning to the owner of the DMA mapping.
let private ahciIdentifyCommand (ps: KPtr) (buf: DmaAddr) (timeout: int64<us>) =
    ahciBuild ps 0xEC 0L 0 buf ahciSectorBytes 0
    ahciIssue ps
    let dl = deadlineInUs timeout
    let mutable st = -2
    if getMyPid () = 0 then
        while st = -2 && not (deadlinePassed dl) do
            st <- ahciPoll ps
            if st = -2 then spinUs 10L<us>
    else st <- ahciAwait ps dl
    if st = -2 then st <- -1
    ahciAck ps
    if st <> 0 then ahciRecover ps |> ignore
    else dmaRmb ()
    st

let ahciIoIdentify (ps: KPtr) (addr: DmaAddr) =
    ahciIdentifyCommand ps addr 5000000L<us>

let private ahciCheckCanary (buf: KPtr) =
    let mutable off = 0<bytes>
    while off < ahciSectorBytes do
        if kRd32 buf off <> 0x5A5A5A5A then kernelPanic "AHCI: denied IDENTIFY modified memory"
        off <- off + 4<bytes>

let private ahciIsolationTest (ps: KPtr) (original: KPtr) (addr: DmaAddr) =
    let d = ahciPortDomain ps
    // Preserve the initial IDENTIFY result outside the device's PRD.
    let expected = kAdd original ahciSectorBytes
    kCopy expected original ahciSectorBytes
    kFill32 original (int ahciSectorBytes / 4) 0x5A5A5A5A
    ioDomainMap d addr original 1<pages> false |> ignore
    ioDomainFlush d
    if ahciIoIdentify ps addr < 0 || not (ioDomainDenied d addr true) then
        kernelPanic "AHCI: missing write fault on read-only payload"
    ahciCheckCanary original
    putS "[IOMMU] AHCI write permission enforced\n"

    ioDomainRevoke d addr 1<pages>
    if ahciIoIdentify ps addr < 0 || not (ioDomainDenied d addr true) then
        kernelPanic "AHCI: missing write fault on revoked payload"
    ahciCheckCanary original
    putS "[IOMMU] AHCI revoked write blocked\n"

    let replacement = dmaPages 1<pages>
    let dest = dmaBufK replacement
    ioDomainMap d addr dest 1<pages> true |> ignore
    ioDomainFlush d

    // A fetch through the write-only command-table alias must fail before
    // the device can execute IDENTIFY. This test never writes disk media.
    let table = ahDma ps AP_CTBA_DMA
    let deniedTable = ioSlot 2048<pages>
    ioDomainMap d deniedTable (ahGetPtr ps AP_CTBA) 1<pages> true |> ignore
    ioDomainFlush d
    ahSetDma ps AP_CTBA_DMA deniedTable
    let denied = ahciIdentifyCommand ps addr 100000L<us>
    ahSetDma ps AP_CTBA_DMA table
    if not (ioDomainDenied d deniedTable false) || denied = 0 then
        kernelPanic "AHCI: missing read fault on write-only command table"
    ioDomainRevoke d deniedTable 1<pages>
    putS "[IOMMU] AHCI read permission enforced\n"

    if ahciIoIdentify ps addr <> 0 then kernelPanic "AHCI: remapped IDENTIFY failed"
    ioDomainRevoke d addr 1<pages>
    let mutable off = 0<bytes>
    while off < ahciSectorBytes do
        if kRd32 dest off <> kRd32 expected off then kernelPanic "AHCI: incorrect IDENTIFY remap"
        off <- off + 4<bytes>
    ahciCheckCanary original
    dmaFree replacement
    putS "[IOMMU] AHCI remap verified\n"

// Print ATA string (byte-swapped words)
let ahciPutAta (a: KPtr) (words: int) =
    let mutable i = 0
    let mutable last = 0
    while i < words * 2 do
        let ch = kRd8 a ((i ^^^ 1) * 1<bytes>)
        if ch <> 32 then last <- i + 1
        i <- i + 1
    i <- 0
    while i < last do
        let ch = kRd8 a ((i ^^^ 1) * 1<bytes>)
        putc (if ch >= 32 && ch < 127 then ch else 63)
        i <- i + 1

// Retain the initial identity and geometry. A restored link might be a
// different disk on a hotplug port: do not hand it the old FIFO or grants.
let ahciIdentify (ps: KPtr) (test: bool) =
    let dma = dmaPagesTry 1<pages>
    if not (dmaBufValid dma) then 0
    elif not (ahciDmaWindowOk (dmaRaw (dmaBufDma dma)) (int pageBytes) (ahGet (ahGetPtr ps AP_HBA) AH_S64 <> 0)) then
        dmaFree dma
        0
    else
        let buf = dmaBufK dma
        let translated = ahciTranslated ps
        let d = ahciPortDomain ps
        let addr =
            if translated then
                let iova = ioDomainMap d (ahciDataWindow ps) buf 1<pages> true
                ioDomainFlush d
                iova
            else dmaBufDma dma
        let st = ahciIoIdentify ps addr
        if translated then ioDomainRevoke d addr 1<pages>
        if st <> 0 then
            ahciPortLog ps "IDENTIFY failed st="
            putx st
            nl ()
            dmaFree dma
            0
        else
            let w83 = kRd16 buf 166<bytes>
            let lba48 = (w83 >>> 10) &&& 1
            let n48 = kRd64 buf 200<bytes> &&& ((1L <<< 48) - 1L)
            let n28 = u32ToI64 (kRd32 buf 120<bytes>)
            let nblk = if lba48 = 1 && n48 > 0L then n48 else n28
            let w106 = kRd16 buf 212<bytes>
            let lss = ahciLogicalSectorSize w106 (kRd32 buf 234<bytes>)
            let serial = kAdd buf 20<bytes>
            let model = kAdd buf 54<bytes>
            let wwn = kAdd buf 216<bytes>
            let mutable ok = lba48 <> 0 && n48 > 0L && lss = int ahciSectorBytes
            if not ok then ahciPortLog ps "unsupported (needs LBA48, 512B logical sectors)\n"
            elif ahGet ps AP_PRESENT <> 0 then
                ok <- nblk = kRd64 ps (AP_NBLK * 1<bytes>) &&
                      kEq (kAdd ps AP_SERIAL) serial 20<bytes> &&
                      kEq (kAdd ps AP_MODEL) model 40<bytes> &&
                      kEq (kAdd ps AP_WWN) wwn 8<bytes>
                if ok then ahciPortLog ps "disk identity revalidated\n"
                else ahciPortLog ps "disk identity or geometry changed\n"
            else
                kCopy (kAdd ps AP_SERIAL) serial 20<bytes>
                kCopy (kAdd ps AP_MODEL) model 40<bytes>
                kCopy (kAdd ps AP_WWN) wwn 8<bytes>
                ahSet ps AP_BS lss
                kWr64 ps (AP_NBLK * 1<bytes>) nblk
                ahciPortLog ps "model=\""
                ahciPutAta model 20
                putS "\" sn=\""
                ahciPutAta serial 10
                putS "\" lba48="
                putd lba48
                putS " "
                putxL nblk
                putS " x "
                putd lss
                putS "B\n"
                if translated && test then ahciIsolationTest ps buf addr
            dmaFree dma
            if ok then 1 else 0

// Bring up one port; returns port-state page or 0
let private ahciPortInit (h: KPtr) (p: int) (test: bool) (queued: bool) =
    let ps = pageAllocK ()
    let d = ahciDmaDomain h
    let translated = ioDomainPresent d
    let memPages = if translated then 3<pages> else 2<pages>
    let dma = dmaPagesTry memPages
    if kIsNull ps || not (dmaBufValid dma) then
        if not (kIsNull ps) then pageFreeP (paddrOfKva ps)
        if dmaBufValid dma then dmaFree dma
        kptrNull
    elif not (ahciDmaWindowOk (dmaRaw (dmaBufDma dma)) (int (pagesToBytes memPages)) (ahGet h AH_S64 <> 0)) then
        pageFreeP (paddrOfKva ps)
        dmaFree dma
        kptrNull
    else
        let mem = dmaBufK dma
        kZero ps 4096<bytes>
        ahSet ps AP_NUM p
        ahSetMmio ps AP_REGS (regSub (ahMmio h AH_ABAR) ((0x100 + p * 0x80) * 1<regoff>))
        ahSetPtr ps AP_HBA h
        let ct = kAdd mem pageBytes
        ahSetPtr ps AP_CLB mem
        ahSetPtr ps AP_CTBA ct
        let cmdEntry = portR ps 0x18<regoff>
        if isOnes32 cmdEntry then
            ahciPortLog ps "controller disconnected before DMA setup\n"
            dmaFree dma
            pageFreeK ps
            kptrNull
        else
        if ahciPortStop ps = 0 then kernelPanic "AHCI: could not stop port before DMA setup"
        let regs = ahMmio ps AP_REGS
        if translated then
            let slot = ahciPortSlot ps
            // The HBA reads command headers and updates PRDBC in the same
            // page. The FIS receive page is write-only, the command table read-only.
            let clb = ioDomainMapBidirectional d (ioSlot slot) mem 1<pages>
            let fb = ioDomainMap d (ioSlot (slot + 1<pages>)) (kAdd ct pageBytes) 1<pages> true
            let ctba = ioDomainMap d (ioSlot (slot + 2<pages>)) ct 1<pages> false
            ahSetDma ps AP_CTBA_DMA ctba
            ioDomainFlush d
            regWrDmaHalves regs 0<regoff> clb
            regWrDmaHalves regs 8<regoff> fb
            pciEnable (ahciBdf h) true false true
        else
            ahSetDma ps AP_CTBA_DMA (dmaBufAt dma (bytesI64 pageBytes))
            regWrDmaHalves regs 0<regoff> (dmaBufDma dma)
            regWrDmaHalves regs 8<regoff> (dmaBufAt dma 1024L<bytes>)
        if not (isOnes32 (portR ps 0x30<regoff>)) then portW ps 0x30<regoff> (-1)
        if not (isOnes32 (portR ps 0x10<regoff>)) then portW ps 0x10<regoff> (-1)
        // FIS receive on, spin-up (staggered spin-up HBAs need SUD), power on
        let cmdInit = portR ps 0x18<regoff>
        let identified =
            if isOnes32 cmdInit then
                ahciPortLog ps "controller disconnected during port init\n"
                false
            else
                portW ps 0x18<regoff> (cmdInit ||| 0x10 ||| 0x2 ||| 0x4)
                let link = ahciPortWait ps 0x28<regoff> 0xF 3 1000000L<us>
                if link = 0 then false
                else
                    if not (isOnes32 (portR ps 0x30<regoff>)) then portW ps 0x30<regoff> (-1)
                    let ready = ahciPortWait ps 0x20<regoff> 0x88 0 10000000L<us>
                    let sigv = portR ps 0x24<regoff>
                    if ready = 0 then
                        ahciPortLog ps "device busy, skipped\n"
                        false
                    elif isOnes32 sigv then
                        ahciPortLog ps "controller disconnected during port init\n"
                        false
                    elif sigv <> 0x101 then
                        ahciPortLog ps "not an ATA disk, sig="
                        putx32 sigv
                        nl ()
                        false
                    else
                        if not (isOnes32 (portR ps 0x10<regoff>)) then portW ps 0x10<regoff> (-1)
                        if ahciPortStart ps = 0 then
                            ahciPortLog ps "port failed to start\n"
                            false
                        else
                            if not queued then portW ps 0x14<regoff> (ahciFatalIrqs ||| 0xF)
                            ahciIdentify ps test = 1
        let fifo = if identified && queued then ringCreate 64 else 0
        let ieCur = if identified && (not queued || fifo <> 0) then portR ps 0x14<regoff> else -1
        if identified && (not queued || fifo <> 0) && not (isOnes32 ieCur) then
            portW ps 0x14<regoff> (ahciFatalIrqs ||| 0xF)
            ahSet ps AP_FIFO fifo
            ahSet ps AP_DESCRIPTORS (int dma)
            ahSet ps AP_PRESENT 1
            ps
        else
            if fifo <> 0 then ringFree fifo
            if ahciPortCanStop cmdInit (portR ps 0x18<regoff>) && ahciPortStop ps = 0 then kernelPanic "AHCI: could not stop unused port"
            if translated then ioDomainRevoke d (ioSlot (ahciPortSlot ps)) memPages
            dmaFree dma
            pageFreeK ps
            kptrNull

// BIOS/OS handoff (CAP2.BOH): request ownership, wait for BIOS to release
let ahciHandoff (h: KPtr) =
    let cap2 = hbaR h 0x24<regoff>
    if not (isOnes32 cap2) && (cap2 &&& 1) <> 0 then
        let bohc = hbaR h 0x28<regoff>
        if not (isOnes32 bohc) then
            hbaW h 0x28<regoff> (bohc ||| 2)
            let dl = deadlineInUs 2000000L<us>
            let mutable cur = hbaR h 0x28<regoff>
            while not (isOnes32 cur) && (cur &&& 1) <> 0 && not (deadlinePassed dl) do
                ahciHandshake dl 100L<us>
                cur <- hbaR h 0x28<regoff>

// HBA reset; returns 1 ok
let ahciReset (h: KPtr) =
    let ghc = hbaR h 0x04<regoff>
    if isOnes32 ghc then 0
    else
        hbaW h 0x04<regoff> (ghc ||| bit31)
        hbaW h 0x04<regoff> (ghc ||| bit31 ||| 1)
        let dl = deadlineInUs 1000000L<us>
        let mutable cur = hbaR h 0x04<regoff>
        while not (isOnes32 cur) && (cur &&& 1) <> 0 && not (deadlinePassed dl) do
            ahciHandshake dl 100L<us>
            cur <- hbaR h 0x04<regoff>
        if isOnes32 cur || (cur &&& 1) <> 0 then 0
        else
            hbaW h 0x04<regoff> (cur ||| bit31)
            1

let ahciSetupIrqWithAcpi (acpi: AcpiClient option) (h: KPtr) =
    let b = ahciBdf h
    ahSet h AH_INTX -1
    if pciCapFind b 0x05 <> 0<regoff> then
        if isOnes32 (hbaR h 0x04<regoff>) then
            ahciLog h "controller disconnected during IRQ setup\n"
        else
            pciIntxDisable b
            let w = irqWaitAlloc ()
            if msiProgram b (irqWaitVector w) (rtLapicId ()) then
                let ghc = hbaR h 0x04<regoff>
                if isOnes32 ghc then
                    irqWaitFree w false |> ignore
                    ahciLog h "controller disconnected during IRQ setup\n"
                else
                    ahSet h AH_VEC (int w)
                    if not (isOnes32 (hbaR h 0x08<regoff>)) then hbaW h 0x08<regoff> (-1)
                    hbaW h 0x04<regoff> (ghc ||| 2)
            else
                irqWaitFree w true |> ignore
    // The scoped S3 owner requires MSI; only ordinary HBAs have a ring.
    if ahGet h AH_VEC = 0 && ahGet h AH_RING <> 0 then
        let ghc = hbaR h 0x04<regoff>
        let route = pciIntxRoute acpi b
        if not (isOnes32 ghc) && route >= 0 then
            pciIntxDisable b
            let w = irqWaitAlloc ()
            let cmd = pciRd16 b 4<regoff>
            if cmd <> 0xFFFF && ioapicBindIntx route w then
                ahSet h AH_INTX route
                ahSet h AH_VEC (int w)
                hbaW h 0x08<regoff> (-1)
                hbaW h 0x04<regoff> (ghc ||| 2)
                pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
            else irqWaitFree w true |> ignore

let ahciSetupIrq (h: KPtr) = ahciSetupIrqWithAcpi None h

let private ahciReleaseIrq h =
    let b = ahciBdf h
    let route = ahGet h AH_INTX
    let irq = ahGet h AH_VEC * 1<irqwait>
    let stopped =
        if route >= 0 then
            pciIntxDisable b
            ioapicUnbindIntx route irq
            true
        else
            let cap = pciCapFind b 0x05
            if cap = 0<regoff> then false
            else
                let off = cap + 2<regoff>
                let ctl = pciRd16 b off
                if ctl <> 0xFFFF then pciWr16 b off (ctl &&& ~~~1)
                (pciRd16 b off &&& 1) = 0
    irqWaitFree irq stopped |> ignore

// Register every working port as a block device
let ahciPorts (h: KPtr) (test: bool) =
    let pi = ahGet h AH_PI
    let mutable n = 0
    let mutable p = 0
    while p < 32 do
        if ((pi >>> p) &&& 1) = 1 then
            let ps = ahciPortInit h p test true
            if not (kIsNull ps) then
                let d = bdevRegister64 BDEV_AHCI (ahGet h AH_RING) p (int ahciSectorBytes) (kRd64 ps (AP_NBLK * 1<bytes>)) ahciMaxSectors (ahGet h AH_IDX) 1
                if d >= 0 then
                    bdevBindPci d (ahciBdf h)
                    ahSetPtr h (AH_PORTS + p * 8) ps
                    ahSet ps AP_DEVIDX d
                    ahciPortLog ps "-> bdev"
                    putd d
                    nl ()
                    n <- n + 1
                else
                    ahciPortLog ps "bdev registration failed\n"
                    if not (isOnes32 (portR ps 0x14<regoff>)) then portW ps 0x14<regoff> 0
                    let cmdFail = portR ps 0x18<regoff>
                    if ahciPortCanStop cmdFail cmdFail && ahciPortStop ps = 0 then kernelPanic "AHCI: could not stop unregistered port"
                    let dom = ahciPortDomain ps
                    if ioDomainPresent dom then ioDomainRevoke dom (ioSlot (ahciPortSlot ps)) 3<pages>
                    let fifo = ahGet ps AP_FIFO
                    if fifo <> 0 then ringFree fifo
                    dmaFree (ahGet ps AP_DESCRIPTORS * 1<dmabuf>)
                    pageFreeK ps
        p <- p + 1
    n

let ahciInitHba (h: KPtr) (test: bool) =
    let cap = hbaR h 0x00<regoff>
    if isOnes32 cap then
        ahciLog h "controller disconnected\n"
        0
    else
    ahSet h AH_S64 ((cap >>> 31) &&& 1)
    let vs = hbaR h 0x10<regoff>
    let pi0 = hbaR h 0x0C<regoff>
    if isOnes32 vs || isOnes32 pi0 then
        ahciLog h "controller disconnected\n"
        0
    else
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
    putx32 pi0
    nl ()
    ahciHandoff h
    if ahciReset h = 0 then
        ahciLog h "HBA reset timeout\n"
        0
    else
        let pi = hbaR h 0x0C<regoff>
        if isOnes32 pi then
            ahciLog h "controller disconnected after reset\n"
            0
        else
        let d = ahciDmaDomain h
        let translated = ioDomainPresent d
        if translated && ahGet h AH_S64 = 0 then kernelPanic "AHCI: IOMMU window requires 64-bit DMA"
        ahSet h AH_PI pi
        ahciSetupIrq h
        if ahGet h AH_VEC = 0 then
            ahciLog h "no usable interrupt route\n"
            0
        else
            let n = ahciPorts h test
            if n = 0 then ahciReleaseIrq h
            elif translated then
                putS (if ioDomainAmd d then "[IOMMU] AMD-Vi translated AHCI\n" else "[IOMMU] VT-d translated AHCI\n")
            n

let ahciProbe (idx: int) (b: Bdf) (d: IoDomain) (test: bool) (fault: bool) =
    let mem = dmaPagesTry 1<pages>
    if not (dmaBufValid mem) then 0<dmabuf>
    else
        let h = dmaBufK mem
        ahSet h AH_IDX idx
        ahSet h AH_BUS (bdfBus b)
        ahSet h AH_DEV (bdfDev b)
        ahSet h AH_FUNC (bdfFn b)
        ioBindDomain h (AH_IOMMU * 1<bytes>) b d
        let bar = pciBarOf b 5
        let abar =
            if barIsMem bar && not (barPrefetch bar) && barBytes bar >= 0x100L<bytes> then barMap bar
            else mmioOf 0L
        if abar <> mmioOf 0L then pciEnable b true false (not (ioDomainPresent d))
        ahSetMmio h AH_ABAR abar
        let req = ringCreate 64
        ahSet h AH_RING req
        ahciLog h "pci "
        putd (bdfBus b)
        putc 58
        putd (bdfDev b)
        putc 46
        putd (bdfFn b)
        putS " abar="
        putxL (int64 abar)
        nl ()
        if abar <> mmioOf 0L && req <> 0 && ahciInitHba h test > 0 then
            ahSet h AH_FAULT (if ahGet h AH_VEC <> 0 && fault then 1 else 0)
            mem
        else
            ioStopMaster b
            if req <> 0 then ringFree req
            dmaFree mem
            0<dmabuf>

// ============================================================================
// Driver process
// ============================================================================

// Never expose another client's bytes on a partially shared page. Full
// pages of the retained grant are mapped directly, without copying.
let private ahciMapData (ps: KPtr) (buf: KPtr) (size: int<bytes>) (deviceWrites: bool) =
    let pages = bytesToPagesCeil (bytesI64 size)
    let partial = (int64 buf &&& 4095L) <> 0L || (int size &&& 4095) <> 0
    let bounce = if partial then dmaPagesTry pages else 0<dmabuf>
    if partial && not (dmaBufValid bounce) then 0L<dma>
    else
        let backing = if partial then dmaBufK bounce else buf
        if partial && not deviceWrites then kCopy backing buf size
        let d = ahciPortDomain ps
        let addr = ioDomainMap d (ahciDataWindow ps) backing pages deviceWrites
        ioDomainFlush d
        ahSet ps AP_BOUNCE (int bounce)
        ahSet ps AP_DMA_BYTES (int size)
        addr

let private ahciReleaseData (ps: KPtr) (m: int) (success: bool) =
    let size = ahGet ps AP_DMA_BYTES * 1<bytes>
    if size > 0<bytes> then
        ioDomainRevoke (ahciPortDomain ps) (ahciDataWindow ps) (bytesToPagesCeil (bytesI64 size))
        let bounce = ahGet ps AP_BOUNCE * 1<dmabuf>
        if dmaBufValid bounce then
            if success && kRd64 (msgPayloadK m) (REQ_OP * 1<bytes>) = int64 BDEV_READ then
                kCopy (bdevReqAddrK m) (dmaBufK bounce) size
            dmaFree bounce
        ahSet ps AP_BOUNCE 0
        ahSet ps AP_DMA_BYTES 0
        let h = ahGetPtr ps AP_HBA
        if ahGet h AH_UNMAPPED = 0 then
            ahSet h AH_UNMAPPED 1
            putS "[IOMMU] AHCI payload unmapped\n"

// Start the next queued request on a port, if idle
let ahciStartNext (ps: KPtr) =
    // A rejected request will not raise an IRQ. Keep draining the FIFO
    // until a command is active or the port really is idle.
    let mutable pending = ahGet ps AP_PRESENT <> 0
    while pending && ahGet ps AP_INFL = 0 do
        let m = ringTryRead (ahGet ps AP_FIFO)
        if m <= 0 then pending <- false
        else
            let p = msgPayloadK m
            let rop = int (kRd64 p (REQ_OP * 1<bytes>))
            let lba = bdevReqLba64 m
            let count = kRd64 p (REQ_CNT * 1<bytes>)
            let blocks = kRd64 ps (AP_NBLK * 1<bytes>)
            if int64 rop <> kRd64 p (REQ_OP * 1<bytes>) then bdevComplete m BDEV_EINVAL
            elif rop = BDEV_FLUSH && (count <> 0L || lba <> 0L || kRd64 p (REQ_BUF * 1<bytes>) <> 0L ||
                                      kRd64 p (REQ_BOFF * 1<bytes>) <> 0L) then bdevComplete m BDEV_EINVAL
            elif rop = BDEV_FLUSH then
                ahciBuild ps 0xEA 0L 0 0L<dma> 0<bytes> 0
                ahSet ps AP_INFL m
                ahciIssue ps
            elif (rop <> BDEV_READ && rop <> BDEV_WRITE) || count < 1L || count > int64 ahciMaxSectors then
                bdevComplete m BDEV_EINVAL
            elif not (ahciIoBoundsOk lba count blocks ahciMaxSectors) then bdevComplete m BDEV_EBOUNDS
            else
                let cnt = int count
                let size = cnt * ahciSectorBytes
                let acc = bdevAccept m (int size)
                if acc <> 0 then bdevComplete m acc
                elif kIsNull (bufAddrPtr (int (kRd64 p (REQ_BUF * 1<bytes>)))) then bdevComplete m BDEV_EINVAL
                else
                    let kbuf = bdevReqAddrK m
                    let translated = ahciTranslated ps
                    let buf =
                        if translated then ahciMapData ps kbuf size (rop = BDEV_READ)
                        else dmaOfKva kbuf
                    if translated && buf = 0L<dma> then bdevComplete m BDEV_ENOMEM
                    elif not translated && not (ahciPrdOk (dmaRaw buf) (int size) (ahGet (ahGetPtr ps AP_HBA) AH_S64 <> 0)) then
                        bdevComplete m BDEV_EINVAL
                    else
                        let w = if rop = BDEV_WRITE then 1 else 0
                        ahciBuild ps (if w = 1 then 0x35 else 0x25) lba cnt buf size w
                        ahSet ps AP_INFL m
                        ahciIssue ps

let ahciOffline (ps: KPtr) =
    ahSet ps AP_PRESENT 0
    let fifo = ahGet ps AP_FIFO
    let mutable queued = ringTryRead fifo
    while queued > 0 do
        bdevComplete queued BDEV_ETIMEDOUT
        queued <- ringTryRead fifo

// Recovery waits synchronously for IDENTIFY on the same vector as the
// other ports. Mask their signals, not their latched PxIS or commands.
let private ahciSiblingSignals h ps enable =
    for p = 0 to 31 do
        let other = ahGetPtr h (AH_PORTS + p * 8)
        if not (kIsNull other) && other <> ps && ahGet other AP_PRESENT <> 0 &&
           not (isOnes32 (portR other 0x14<regoff>)) then
            portW other 0x14<regoff> (if enable then ahciFatalIrqs ||| 0xF else 0)
            if not enable then hbaW h 0x08<regoff> (1 <<< p)

// Check the in-flight command of a port; complete it when done
let ahciCheck (ps: KPtr) =
    let m = ahGet ps AP_INFL
    if m <> 0 then
        let st = ahciProgress ps
        let late = if deadlinePassed (kRdDeadline ps (AP_T0 * 1<bytes>)) then 1 else 0
        if st <> -2 && late = 1 then
            let h = ahGetPtr ps AP_HBA
            ahSet h AH_LOST (ahGet h AH_LOST + 1)
            ahciLog h "warn: lost interrupt, completion at command deadline lost="
            putd (ahGet h AH_LOST)
            nl ()
        if st <> -2 || late = 1 then
            ahciAck ps
            ahSet ps AP_INFL 0
            if st <> 0 then
                ahSet ps AP_ERRS (ahGet ps AP_ERRS + 1)
                ahciPortLog ps "command error st="
                putx st
                nl ()
                let h = ahGetPtr ps AP_HBA
                ahciSiblingSignals h ps false
                let route = ahGet h AH_INTX
                if route >= 0 then ioapicRearmIntx route (ahGet h AH_VEC * 1<irqwait>)
                let ready = ahciRecover ps
                // Revoke the old payload before mapping IDENTIFY into the
                // same IOVA. The failed command is never reissued.
                dmaRmb ()
                ahciReleaseData ps m false
                if ready && ahciIdentify ps false = 1 then ahciPortLog ps "port restored after COMRESET\n"
                else
                    ahciPortLog ps "offline after COMRESET\n"
                    if not (isOnes32 (portR ps 0x14<regoff>)) then portW ps 0x14<regoff> 0
                    ahciOffline ps
                ahciSiblingSignals h ps true
            else
                ahSet ps AP_DONE (ahGet ps AP_DONE + 1)
                dmaRmb ()
                ahciReleaseData ps m true
            bdevComplete m (if st = -2 then BDEV_ETIMEDOUT else st)

// Queue a request on its port's FIFO (or fail it)
let ahciAccept (h: KPtr) (m: int) =
    let port = kRd64 (msgPayloadK m) (REQ_UNIT * 1<bytes>)
    let ps = if port >= 0L && port < 32L && ahciSlotValid (int port) 31 then ahGetPtr h (AH_PORTS + int port * 8) else kptrNull
    if kIsNull ps then bdevComplete m BDEV_EINVAL
    elif ahGet ps AP_PRESENT = 0 then bdevComplete m BDEV_ETIMEDOUT
    elif ringTryWrite (ahGet ps AP_FIFO) m = 0 then bdevComplete m BDEV_ENOMEM
    else ()

// One pass over all ports: retire finished commands, start queued ones.
// Returns number of ports still busy.
let ahciPass (h: KPtr) =
    let mutable busy = 0
    let mutable p = 0
    while p < 32 do
        let ps = ahGetPtr h (AH_PORTS + p * 8)
        if not (kIsNull ps) then
            if ahGet ps AP_INFL <> 0 then ahciCheck ps
            else ahciAck ps
            ahciStartNext ps
            if ahGet ps AP_INFL <> 0 then busy <- busy + 1
        p <- p + 1
    busy

let ahciDrain (h: KPtr) =
    let ring = ahGet h AH_RING
    let mutable budget = 64
    while budget > 0 do
        let m = ringTryRead ring
        if m <= 0 then budget <- 0
        else
            budget <- budget - 1
            ahciAccept h m

// Start queued commands on idle ports without retiring any (new-request
// wakes in interrupt mode). Returns number of busy ports.
let ahciStartPass (h: KPtr) =
    let mutable busy = 0
    let mutable p = 0
    while p < 32 do
        let ps = ahGetPtr h (AH_PORTS + p * 8)
        if not (kIsNull ps) then
            ahciStartNext ps
            if ahGet ps AP_INFL <> 0 then busy <- busy + 1
        p <- p + 1
    busy

let private ahciDeadline h =
    let mutable limit = deadlineNever
    for p = 0 to 31 do
        let ps = ahGetPtr h (AH_PORTS + p * 8)
        if not (kIsNull ps) && ahGet ps AP_INFL <> 0 then
            limit <- deadlineEarliest limit (kRdDeadline ps (AP_T0 * 1<bytes>))
    limit

// Interrupt wake: 1 = retire. The fault knob ignores the 20th one.
let ahciIrqWake (h: KPtr) =
    ahSet h AH_IRQS (ahGet h AH_IRQS + 1)
    if ahGet h AH_FAULT = 1 && ahGet h AH_IRQS = 20 then
        ahSet h AH_FAULT 2
        ahciLog h "fault knob: dropping one interrupt\n"
        0
    else 1

// Retire + start. Single-message MSI: a port completing while another
// port's PxIS/IS bit is still set may not raise a new message; the acks
// happen inside the pass, so a second pass re-reads PxCI/PxIS after them.
let ahciRetire (h: KPtr) =
    let _ = ahciPass h
    ahciPass h

[<Struct>]
type private AhciSleepPort = {
    Port: KPtr
    CommandList: DmaAddr
    Fis: DmaAddr
}

let private ahciPowerStop (h: KPtr) (ps: KPtr) =
    // The owner handles one FIFO request at a time: no new admission
    // until after restoring the hardware, no in-flight DMA at this point.

    // Drain the disk's volatile cache while MSI is still enabled.
    ahciBuild ps 0xEA 0L 0 0L<dma> 0<bytes> 0
    ahciIssue ps
    if ahciAwait ps (kRdDeadline ps (AP_T0 * 1<bytes>)) <> 0 then kernelPanic "AHCI S3 cache flush failed"
    let ghc = hbaR h 0x04<regoff>
    if isOnes32 ghc then kernelPanic "AHCI S3 controller disconnected"
    hbaW h 0x04<regoff> (ghc &&& ~~~2)
    if isOnes32 (portR ps 0x14<regoff>) then kernelPanic "AHCI S3 controller disconnected"
    portW ps 0x14<regoff> 0
    if ahciPortStop ps = 0 then kernelPanic "AHCI S3 port stop failed"
    ahciAck ps
    let regs = ahMmio ps AP_REGS
    let b = ahciBdf h
    let msiCap = pciCapFind b 0x05
    if msiCap <> 0<regoff> then
        let msi = msiCap + 2<regoff>
        let ctl = pciRd16 b msi
        if ctl <> 0xFFFF then pciWr16 b msi (ctl &&& ~~~1)
    ioStopMaster b
    let clbRaw = regRd64Halves regs 0<regoff>
    let fbRaw = regRd64Halves regs 8<regoff>
    if not (ahciDmaBaseValid clbRaw 1024L) || not (ahciDmaBaseValid fbRaw 256L) then
        kernelPanic "AHCI S3 invalid DMA base"
    { Port = ps
      CommandList = dmaOfDevice clbRaw
      Fis = dmaOfDevice fbRaw }

let private ahciPowerRestore (h: KPtr) (saved: AhciSleepPort) =
    // PCI memory decode is restored by the BSP, with bus mastering still
    // disabled. Reprogram DMA bases before restarting the engines.
    ahciHandoff h
    if ahciReset h = 0 || hbaR h 0x0C<regoff> <> ahGet h AH_PI then
        kernelPanic "AHCI S3 HBA reset or port map changed"
    let ps = saved.Port
    let regs = ahMmio ps AP_REGS
    if ahciPortStop ps = 0 then kernelPanic "AHCI S3 reset left port running"
    regWrDmaHalves regs 0<regoff> saved.CommandList
    regWrDmaHalves regs 8<regoff> saved.Fis
    let pcmd = portR ps 0x18<regoff>
    if isOnes32 pcmd then kernelPanic "AHCI S3 controller disconnected"
    portW ps 0x18<regoff> (pcmd ||| 0x6)
    let b = ahciBdf h
    pciEnable b true false true
    if not (ahciRecover ps) then kernelPanic "AHCI S3 link recovery failed"
    if isOnes32 (portR ps 0x14<regoff>) then kernelPanic "AHCI S3 controller disconnected"
    portW ps 0x14<regoff> (ahciFatalIrqs ||| 0xF)

    let vec = ahGet h AH_VEC
    if not (msiProgram b (irqWaitVector (vec * 1<irqwait>)) (rtLapicId ())) then
        kernelPanic "AHCI S3 MSI restore failed"
    pciIntxDisable b
    let ghc = hbaR h 0x04<regoff>
    if isOnes32 ghc || isOnes32 (hbaR h 0x08<regoff>) then kernelPanic "AHCI S3 controller disconnected"
    hbaW h 0x08<regoff> (-1)
    hbaW h 0x04<regoff> (ghc ||| 2)
    if ahciIdentify ps false <> 1 then kernelPanic "AHCI S3 ATA disk revalidation failed"

let private ahciServe (h: KPtr) =
    let ring = ahGet h AH_RING
    let vec = ahGet h AH_VEC
    let irq = vec * 1<irqwait>
    let route = ahGet h AH_INTX
    // Keep listening while idle: a shared level line needs every subscriber
    // to acknowledge even when another PCI function raised the interrupt.
    let active = Choose(Wrap(WaitIrq irq, fun _ -> 0), Recv ring)
    ahciLog h "driver running, irq vector="
    putd vec
    nl ()
    while 1 = 1 do
        let limit = ahciDeadline h
        let wake = syncUntil active limit
        if wake > 0 then
            ahciAccept h wake
            ahciDrain h
        let retire = wake = 0 && ahciIrqWake h = 1
        if retire || deadlinePassed limit then ahciRetire h |> ignore
        else ahciStartPass h |> ignore
        if wake = 0 && route >= 0 then ioapicRearmIntx route irq

let AHCI_QUIESCE = 4
let AHCI_RESUME = 5
let AHCI_STATUS_BIAS = 16

[<Struct>]
type AhciPowerPort = { Device: Bdf; Port: int; GrantedSectors: int }

let private ahciPowerIo (ps: KPtr) (irq: IrqWait) (grant: AhciPowerPort) op lba buf =
    // A request derives its reply and disk selection from the connection.
    // It cannot address another port or substitute a reply endpoint.
    let held = buf <> 0 && bufTakeGrant buf = 1
    let status =
        if op = BDEV_FLUSH && buf = 0 then
            ahciBuild ps 0xEA 0L 0 0L<dma> 0<bytes> 0
            0
        elif (op <> BDEV_READ && op <> BDEV_WRITE) || not held ||
             bufIsContig buf <> 1 || bufCap buf < int ahciSectorBytes then BDEV_EINVAL
        elif lba < 0 || lba >= grant.GrantedSectors then BDEV_EBOUNDS
        else
            let addr = dmaOfKva (bufAddrPtr buf)
            if not (ahciPrdOk (dmaRaw addr) (int ahciSectorBytes) true) then BDEV_EINVAL
            else
                let write = if op = BDEV_WRITE then 1 else 0
                ahciBuild ps (if write = 1 then 0x35 else 0x25) (int64 lba) 1 addr ahciSectorBytes write
                0
    let result =
        if status <> 0 then status
        else
            let before = irqWaitCount irq
            ahciIssue ps
            let limit = deadlineInMs 1000L<ms>
            let mutable st = -2
            // An MSI is required, even if the command had already completed
            // when the scheduler armed the counted interrupt wait.
            while st = -2 && (syncUntil (WaitIrq irq) limit) = 1 do
                if irqWaitCount irq <> before then st <- ahciProgress ps
            ahciAck ps
            if st <> 0 then
                if not (ahciRecover ps) || ahciIdentify ps false <> 1 then
                    kernelPanic "S3 AHCI command recovery failed"
                if st = -2 then BDEV_ETIMEDOUT else st
            else st
    if held then
        dmaRmb ()
        bufRelease buf
    result

/// A scoped AHCI owner for an untranslated port: one ordered request
/// channel for one-sector I/O, flush and quiesce/resume; one status channel.
let ahciPowerStart (grant: AhciPowerPort, request: RecvEndpoint, reply: SendEndpoint) =
    bufCapStrict ()
    let b = grant.Device
    let h = pageAllocK ()
    if h = kptrNull then kernelPanic "S3 AHCI state allocation failed"
    kZero h pageBytes
    ahSet h AH_BUS (bdfBus b)
    ahSet h AH_DEV (bdfDev b)
    ahSet h AH_FUNC (bdfFn b)
    let bar = pciBarOf b 5
    let abar = if barIsMem bar then barMap bar else mmioOf 0L
    if abar = mmioOf 0L then kernelPanic "S3 AHCI missing MMIO BAR"
    ahSetMmio h AH_ABAR abar
    pciEnable b true false true
    let cap = hbaR h 0<regoff>
    if isOnes32 cap then kernelPanic "S3 AHCI controller disconnected"
    ahSet h AH_S64 ((cap >>> 31) &&& 1)
    if ahGet h AH_S64 = 0 then kernelPanic "S3 AHCI requires 64-bit DMA"
    ahciHandoff h
    if ahciReset h = 0 then kernelPanic "S3 AHCI reset failed"
    let pi = hbaR h 0x0C<regoff>
    if isOnes32 pi then kernelPanic "S3 AHCI controller disconnected"
    ahSet h AH_PI pi
    if grant.Port < 0 || grant.Port >= 32 || pi &&& (1 <<< grant.Port) = 0 then
        kernelPanic "S3 AHCI port not implemented"
    ahciSetupIrq h
    let vec = ahGet h AH_VEC
    if vec = 0 then kernelPanic "S3 AHCI requires MSI"
    let ps = ahciPortInit h grant.Port false false
    if ps = kptrNull || not (ahciGrantValid grant.Port pi grant.GrantedSectors (kRd64 ps (AP_NBLK * 1<bytes>))) then
        kernelPanic "S3 AHCI port grant invalid or too small"
    let irq = vec * 1<irqwait>
    let mutable parked = None
    let mutable running = endpointTrySend reply AHCI_STATUS_BIAS = 1
    while running do
        let op = sync (endpointRecvEvent request) 0
        if op = ENDPOINT_CLOSED then running <- false
        else
            let struct (frame, lba, buf, _) = endpointTryRead3 request
            if frame <> 1 then kernelPanic "S3 AHCI incomplete request"
            let status =
                match parked with
                | Some saved when op = AHCI_RESUME && buf = 0 ->
                    ahciPowerRestore h saved
                    parked <- None
                    0
                | None when op = AHCI_QUIESCE && buf = 0 ->
                    parked <- Some (ahciPowerStop h ps)
                    0
                | None -> ahciPowerIo ps irq grant op lba buf
                | Some _ ->
                    if buf <> 0 && bufTakeGrant buf = 1 then bufRelease buf
                    BDEV_EINVAL
            running <- endpointTrySend reply (status + AHCI_STATUS_BIAS) = 1
    if Option.isNone parked then ahciPowerStop h ps |> ignore
    ahciReleaseIrq h
    dmaFree (ahGet ps AP_DESCRIPTORS * 1<dmabuf>)
    pageFreeK ps
    pageFreeK h

let ahciLost (mem: DmaBuf) = ahGet (dmaBufK mem) AH_LOST

let private ahciRebindIntxAcpi (h: KPtr) (acpi: AcpiClient option) =
    if Option.isSome acpi && ahGet h AH_INTX >= 0 then
        let b = ahciBdf h
        let newRoute = pciIntxRoute acpi b
        let oldRoute = ahGet h AH_INTX
        if newRoute >= 0 && newRoute <> oldRoute then
            let irq = ahGet h AH_VEC * 1<irqwait>
            pciIntxDisable b
            ioapicUnbindIntx oldRoute irq
            if ioapicBindIntx newRoute irq then
                ahSet h AH_INTX newRoute
                let cmd = pciRd16 b 4<regoff>
                if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)
            else
                ioapicBindIntx oldRoute irq |> ignore
                let cmd = pciRd16 b 4<regoff>
                if cmd <> 0xFFFF then pciWr16 b 4<regoff> (cmd &&& ~~~0x400)

let ahciStartDriverWithAcpi (mem: DmaBuf) (acpi: AcpiClient option) =
    let h = dmaBufK mem
    let start = ringCreate 2
    if start = 0 then kernelPanic "AHCI: cannot schedule controller owner"
    let wire child =
        match acpiBindClient acpi child with
        | Some client -> Some (mem, start, client)
        | None -> None
    let identity =
        spawnWithEndpointWiring "ahci" 0 (heapSize 1048576L<bytes>) 0L<bytes> wire
            (fun (state, ready, client) ->
                sync (Recv ready) 0 |> ignore
                ringFree ready
                let h = dmaBufK state
                ahciRebindIntxAcpi h client
                acpiCloseClient client
                ahciServe h)
    if identity = 0L<procidentity> then kernelPanic "AHCI: cannot start controller owner"
    let pid = procIdentityPid identity
    ioMoveDomain (ahciDmaDomain h) identity
    ringSetReaderSerial (ahGet h AH_RING) (procSerialOf (int pid))
    if ringTryWriteWake start 1 <> 1 then kernelPanic "AHCI: cannot publish controller owner"
    ahciLog h "driver pid="
    putd (int pid)
    nl ()

let ahciStartDriver (mem: DmaBuf) = ahciStartDriverWithAcpi mem None
