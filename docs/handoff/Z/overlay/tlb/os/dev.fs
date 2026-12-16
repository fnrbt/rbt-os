[<AutoOpen>]
module Dev

// ============================================================================
// OS layer v1 (track RC): device resources that need the page tables, so this
// file sits right after page.fs. BARs (opaque Bar), MSI-X, and DMA memory
// (opaque DmaBuf: CPU view, device view, size). Drivers never see page
// addresses, BAR registers, MSI-X table layouts or fences.
// Interface and rules: docs/handoff/RC/layer/v1/{hw,dma}.fsi, README.txt
// ("OPAQUE VALUE TYPES": use only the functions below, never the representation).
// ============================================================================

open Raw

// ---- BARs --------------------------------------------------------------------
// Bar is opaque: (bdf << 3) | index behind pciBarOf and the bar* accessors.
[<Measure>] type bar
type Bar = int<bar>
let pciBarOf (b: Bdf) (index: int) : Bar = ((int b <<< 3) ||| (index &&& 7)) * 1<bar>
let lyrBarBdf (r: Bar) : Bdf = (int r >>> 3) * 1<bdf>
let lyrBarIndex (r: Bar) : int = int r &&& 7
let lyrBarRegOff (r: Bar) : int<regoff> = (0x10 + 4 * lyrBarIndex r) * 1<regoff>
let lyrBarLo (r: Bar) : int = pciRd32 (lyrBarBdf r) (lyrBarRegOff r)
let barIsIo (r: Bar) : bool = lyrBarLo r &&& 1 = 1
let barIsMem (r: Bar) : bool = lyrBarLo r &&& 1 = 0 && lyrBarLo r <> 0
let barIs64 (r: Bar) : bool = lyrBarLo r &&& 7 = 4
let barPrefetch (r: Bar) : bool = lyrBarLo r &&& 9 = 8
/// Physical base of a memory BAR (64-bit pairs handled).
let barPhys (r: Bar) : PAddr =
    let lo = u32ToI64 (lyrBarLo r) &&& ~~~15L
    let hi = if barIs64 r then u32ToI64 (pciRd32 (lyrBarBdf r) ((int (lyrBarRegOff r) + 4) * 1<regoff>)) else 0L
    paddrOf (lo ||| (hi <<< 32))
/// Base port of an I/O BAR.
let barPort (r: Bar) : IoPort = ioPortOf (lyrBarLo r &&& 0xFFFC)
/// Size in bytes. Sizes the BAR with decode turned off for the probe, then restores it (enumeration-time use).
let barBytes (r: Bar) : int64<bytes> =
    let b = lyrBarBdf r
    let off = lyrBarRegOff r
    let off2 = (int off + 4) * 1<regoff>
    let cmd = pciRd16 b 4<regoff>
    pciWr16 b 4<regoff> (cmd &&& ~~~3)
    let lo0 = pciRd32 b off
    pciWr32 b off (-1)
    let lo1 = pciRd32 b off
    pciWr32 b off lo0
    let is64 = lo0 &&& 7 = 4
    let mutable hi1 = 0L
    if is64 then
        let hi0 = pciRd32 b off2
        pciWr32 b off2 (-1)
        hi1 <- u32ToI64 (pciRd32 b off2)
        pciWr32 b off2 hi0
    pciWr16 b 4<regoff> cmd
    let mask = if lo0 &&& 1 = 1 then u32ToI64 lo1 &&& ~~~3L else u32ToI64 lo1 &&& ~~~15L
    let full = if is64 then mask ||| (hi1 <<< 32) else mask ||| -4294967296L
    if mask = 0L then 0L<bytes> else (-full) * 1L<bytes>
/// Map a memory BAR as registers (uncached) and return its register block.
let barMap (r: Bar) : MmioBase =
    let p = barPhys r
    pageMapIdentityRangeP p (int (int64 (barBytes r))) |> ignore
    mmioOf (physToKva (int64 p))
/// Map a memory BAR as plain write-back cacheable memory (shared RAM such as ivshmem). Not for registers,
/// nor for memory the device reads without snooping (use barMap, or a write-combining map when one exists).
let barMapMem (r: Bar) : KPtr =
    let p = barPhys r
    pageMapIdentityRangeWbP p (int (int64 (barBytes r))) |> ignore
    kvaOfPaddr p

/// Remove a BAR's mapping (barMap or barMapMem): for a probe that mapped a BAR and found it is not its
/// device. Every KPtr/MmioBase into the BAR is dead afterwards. (RC.29)
let barUnmap (r: Bar) = pageUnmapRangeP (barPhys r) (int (int64 (barBytes r)))
/// Probe a memory BAR: f reads it through a mapping and returns nonzero to keep it. On keep the BAR ends
/// up mapped as barMapMem (write-back); otherwise the mapping is undone, unless the range was already
/// mapped before the call (another driver's mapping), which is then left exactly as it was: f only reads
/// through it. f must not keep the KPtr when it returns 0. Returns f's result. (RC.29)
let barWithMappingMem (r: Bar) (f: KPtr -> int) : int =
    let p = barPhys r
    let n = int (int64 (barBytes r))
    let before = pageAnyMappedP p n
    let k = if before = 1 then kvaOfPaddr p else barMapMem r
    let keep = f k
    if keep <> 0 then
        if before = 1 then barMapMem r |> ignore
    elif before = 0 then barUnmap r
    keep

// ---- MSI-X -------------------------------------------------------------------
let lyrMsixCap (b: Bdf) : int<regoff> = pciCapFind b 0x11
/// Number of table entries (0 = no MSI-X).
let msixCount (b: Bdf) : int =
    let c = lyrMsixCap b
    if int c = 0 then 0 else (pciRd16 b ((int c + 2) * 1<regoff>) &&& 0x7FF) + 1
let lyrMsixTable (b: Bdf) : MmioBase =
    let c = lyrMsixCap b
    let t = pciRd32 (b) ((int c + 4) * 1<regoff>)
    regSub (barMap (pciBarOf b (t &&& 7))) ((t &&& ~~~7) * 1<regoff>)
let msixMaskEntry (b: Bdf) (entry: int) (masked: bool) =
    let e = regSub (lyrMsixTable b) ((entry * 16) * 1<regoff>)
    let v = regRd32 e 12<regoff>
    regWr32 e 12<regoff> (if masked then v ||| 1 else v &&& ~~~1)
/// Enable MSI-X with every entry masked; false if the device has no MSI-X capability.
let msixOn (b: Bdf) : bool =
    let c = lyrMsixCap b
    if int c = 0 then false
    else
        let ctl = (int c + 2) * 1<regoff>
        pciWr16 b ctl (pciRd16 b ctl ||| 0xC000)
        let n = msixCount b
        let mutable i = 0
        while i < n do
            msixMaskEntry b i true
            i <- i + 1
        pciWr16 b ctl ((pciRd16 b ctl ||| 0x8000) &&& ~~~0x4000)
        true
/// Route entry -> vector on the CPU whose LAPIC id is apicId, and unmask it.
let msixSetVector (b: Bdf) (entry: int) (vector: int<vector>) (apicId: int) =
    let e = regSub (lyrMsixTable b) ((entry * 16) * 1<regoff>)
    regWr32 e 0<regoff> (sx32 (4276092928L ||| (int64 (apicId &&& 255) <<< 12)))
    regWr32 e 4<regoff> 0
    regWr32 e 8<regoff> (int vector &&& 255)
    dmaWmb ()
    msixMaskEntry b entry false

// ---- DMA memory --------------------------------------------------------------
// DmaBuf is opaque: an index into a kernel table of (kva, dma, bytes) records (3 x 8 bytes),
// 4 pages = 680 buffers, slot 0 holds the lock word. Never per-proc: DMA memory is a kernel resource.
[<Measure>] type dmabuf
type DmaBuf = int<dmabuf>
let mutable lyrDevBufTab = 0L
let lyrDevBufMax = 680
let lyrDevBufTabK () : KPtr =
    if lyrDevBufTab = 0L then
        let k = pageAllocContiguousK 4
        kZero k 16384<bytes>
        lyrDevBufTab <- int64 k
    kptrOf lyrDevBufTab
let lyrDevLock () =
    let t = lyrDevBufTabK ()
    while kXchg64 t 0<bytes> 1L <> 0L do pause ()
let lyrDevUnlock () = kWr64 (lyrDevBufTabK ()) 0<bytes> 0L
let lyrDevSlot (i: int) : KPtr = kAdd (lyrDevBufTabK ()) ((24 * i) * 1<bytes>)
let dmaBufK (d: DmaBuf) : KPtr = kRdPtr (lyrDevSlot (int d)) 0<bytes>
let dmaBufDma (d: DmaBuf) : DmaAddr = dmaOfDevice (kRd64 (lyrDevSlot (int d)) 8<bytes>)
let dmaBufBytes (d: DmaBuf) : int64<bytes> = kRd64 (lyrDevSlot (int d)) 16<bytes> * 1L<bytes>
let dmaBufValid (d: DmaBuf) : bool = int d > 0
/// Zeroed, physically contiguous, page-aligned 4 KiB pages; an invalid DmaBuf (dmaBufValid = false) on failure.
let dmaPagesTry (n: int<pages>) : DmaBuf =
    let p = pageAllocContiguousP (int n)
    if int64 p = 0L then 0<dmabuf>
    else
        let k = kvaOfPaddr p
        kZero k ((int (int64 (pagesToBytes n))) * 1<bytes>)
        lyrDevLock ()
        let mutable i = 1
        while i < lyrDevBufMax && kRd64 (lyrDevSlot i) 16<bytes> <> 0L do i <- i + 1
        if i < lyrDevBufMax then
            kWrPtr (lyrDevSlot i) 0<bytes> k
            kWr64 (lyrDevSlot i) 8<bytes> (int64 (dmaOfPaddr p))
            kWr64 (lyrDevSlot i) 16<bytes> (int64 (pagesToBytes n))
        lyrDevUnlock ()
        if i < lyrDevBufMax then i * 1<dmabuf>
        else
            pageFreeP p
            0<dmabuf>
/// As dmaPagesTry, but panics on failure (boot-time rings and queues).
let dmaPages (n: int<pages>) : DmaBuf =
    let d = dmaPagesTry n
    if not (dmaBufValid d) then failwith "dmaPages: out of memory"
    d
let dmaFree (d: DmaBuf) =
    if dmaBufValid d then
        let k = dmaBufK d
        lyrDevLock ()
        kWr64 (lyrDevSlot (int d)) 16<bytes> 0L
        lyrDevUnlock ()
        pageFreeP (paddrOfKva k)

// ---- interrupt vectors -------------------------------------------------------
// vectorAlloc hands out IDT vectors 0x50..0xEF, skipping lyrVectorReserved: the
// vectors still fixed in code (each line names its owner, who drops it when the
// driver moves to vectorAlloc / rt.fs irqWaitAlloc). State: the next-vector cursor
// in slot 0 (+8) of the DMA table page, under lyrDevLock. No vectorFree yet.
let lyrVectorFirst = 0x50
let lyrVectorLast = 0xEF
let lyrVectorReserved (v: int) : bool =
    v <= 0x1F                        // CPU exceptions                   owner: L (usermode.fs umExc)
    || v = 0x20                      // vmx guest-side timer reuse       owner: H (vmx.fs hvTimerVector)
    || v = 0x30                      // LAPIC timer                      owner: M/L (proc.fs, usermode.fs)
    || v = 0x31 || v = 0x32          // virtio-net MSI-X                 owner: N2/V (net.fs, vnet vnVec)
    || v = 0x34                      // xHCI MSI-X                       owner: U (xhci.fs)
    || v = 0x35                      // Intel GPU MSI                    owner: G (gpu_intel.fs intelMsiVector)
    || v = 0x40                      // host build's first vector        owner: RB6 (hostbuild HostIrq)
    || v = 0x41                      // PS/2 keyboard (ISA IRQ1)         owner: U (xhci.fs ps2Vector)
    || v = 0x46                      // i2c-hid touchpad                 owner: T (i2c_hid.fs tpdVector)
    || v = 0x47                      // embedded controller              owner: T (ec.fs ecVector)
    || v = 0x4B                      // ACPI SCI                         owner: T (acpi_svc.fs sciVector)
    || v = 0x58 || v = 0x59          // igc queue / other                owner: RB6/I (igc.fs)
    || v = 0x5A                      // HD audio                         owner: A (hdaVector)
    || v = 0x5C || v = 0x5D          // rtl8125, one per device          owner: N2 (rtlVecBase)
    || (v >= 0x60 && v <= 0x7F)      // bdev IRQ pool (ahci, nvme)       owner: V (bdev.fs bdevIrqAlloc)
    || v = 0x78                      // iwlwifi, inside the bdev pool    owner: WF (WF1 iwlVector)
    || v = 0x79                      // mt7922, inside the bdev pool     owner: WF (WF2 mtVector)
    || v = 0xF0                      // scheduler wake IPI               owner: L (schedKick)
    || v >= 0xFF                     // LAPIC spurious                   owner: M (proc.fs lapicInit)
/// A free IDT vector for this boot; panics when none is left.
let vectorAlloc () : int<vector> =
    let t = lyrDevBufTabK ()
    lyrDevLock ()
    let mutable v = int (kRd64 t 8<bytes>)
    if v < lyrVectorFirst then v <- lyrVectorFirst
    while v <= lyrVectorLast && lyrVectorReserved v do
        v <- v + 1
    kWr64 t 8<bytes> (int64 (v + 1))
    lyrDevUnlock ()
    if v > lyrVectorLast then failwith "vectorAlloc: no free interrupt vector"
    v * 1<vector>
/// Program the device's MSI capability (one message) for vector on the CPU whose LAPIC
/// id is apicId (as msixSetVector) and enable it. false = the device has no MSI capability.
let msiProgram (b: Bdf) (vector: int<vector>) (apicId: int) : bool =
    let c = int (pciCapFind b 0x05)
    if c = 0 then false
    else
        let ctl = pciRd16 b ((c + 2) * 1<regoff>)
        let is64 = ctl &&& 0x80 <> 0
        pciWr32 b ((c + 4) * 1<regoff>) (sx32 (4276092928L ||| (int64 (apicId &&& 255) <<< 12)))
        if is64 then pciWr32 b ((c + 8) * 1<regoff>) 0
        let dataOff = if is64 then c + 12 else c + 8
        pciWr16 b (dataOff * 1<regoff>) (int vector &&& 255)
        pciWr16 b ((c + 2) * 1<regoff>) ((ctl &&& ~~~0x70) ||| 1)   // one message + MSI enable
        true

let dmaBufKAt (d: DmaBuf) (off: int64<bytes>) : KPtr = kAddL (dmaBufK d) off
let dmaBufAt (d: DmaBuf) (off: int64<bytes>) : DmaAddr = dmaOfDevice (int64 (dmaBufDma d) + int64 off)
/// A device address stored at index i of an array of 64-bit addresses (xHCI DCBAA, scratchpad arrays).
let dmaWrAddrAt (d: DmaBuf) (index: int) (a: DmaAddr) = kWr64 (dmaBufK d) ((8 * index) * 1<bytes>) (int64 a)
/// Descriptor rings: entry i of entryBytes each.
let ringSlotK (d: DmaBuf) (entryBytes: int<bytes>) (i: int) : KPtr = kAddL (dmaBufK d) ((int64 (int entryBytes) * int64 i) * 1L<bytes>)
let ringSlotDma (d: DmaBuf) (entryBytes: int<bytes>) (i: int) : DmaAddr =
    dmaOfDevice (int64 (dmaBufDma d) + int64 (int entryBytes) * int64 i)
/// Publish entry i: the caller has written every other field; make them visible, then write the
/// ownership/cycle word LAST.
let ringPublish32 (d: DmaBuf) (entryBytes: int<bytes>) (i: int) (ownOff: int<bytes>) (value: int) =
    dmaWmb ()
    kWr32 (ringSlotK d entryBytes i) ownOff value
