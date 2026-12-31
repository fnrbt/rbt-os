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

/// Pre-map FADT MMIO power registers (RESET_REG and HW_REDUCED_ACPI SLEEP_CONTROL_REG)
/// after page tables are active so [<NoAlloc>] panic reboot/poweroff paths never fault.
let acpiPreparePowerMmio () =
    if acpiResetSup = 1 && acpiResetSpace = 0 && int64 acpiResetAddr > 0L then
        if pageMapIdentity4kP acpiResetAddr = 1 then
            acpiResetMmio <- mmioOf (int64 (kvaOfPaddr acpiResetAddr))
    if acpiHwReduced = 1 && acpiSleepCtrlSpace = 0 && int64 acpiSleepCtrlAddr > 0L then
        if pageMapIdentity4kP acpiSleepCtrlAddr = 1 then
            acpiSleepCtrlMmio <- mmioOf (int64 (kvaOfPaddr acpiSleepCtrlAddr))

// ---- BARs --------------------------------------------------------------------
// Bar is opaque: (bdf << 3) | index behind pciBarOf and the bar* accessors.
[<Measure>] type bar
type Bar = int<bar>
let pciBarOf (b: Bdf) (index: int) : Bar = ((int b <<< 3) ||| (index &&& 7)) * 1<bar>
let lyrBarBdf (r: Bar) : Bdf = (int r >>> 3) * 1<bdf>
let lyrBarIndex (r: Bar) : int = int r &&& 7
let lyrBarRegOff (r: Bar) : int<regoff> = (0x10 + 4 * lyrBarIndex r) * 1<regoff>
let lyrBarLo (r: Bar) : int = pciRd32 (lyrBarBdf r) (lyrBarRegOff r)
let barIsIo (r: Bar) : bool =
    let lo = lyrBarLo r
    not (isOnes32 lo) && (lo &&& 1) = 1
let barIs64 (r: Bar) : bool =
    let lo = lyrBarLo r
    not (isOnes32 lo) && (lo &&& 7) = 4
let barPrefetch (r: Bar) : bool =
    let lo = lyrBarLo r
    not (isOnes32 lo) && (lo &&& 9) = 8
let private lyrBarPhys (r: Bar) (raw: int) : PAddr =
    let hi = if raw &&& 7 = 4 then u32ToI64 (pciRd32 (lyrBarBdf r) (lyrBarRegOff r + 4<regoff>)) else 0L
    paddrOf ((u32ToI64 raw &&& ~~~15L) ||| (hi <<< 32))
/// Pure helper: true iff a decoded memory BAR low/high pair is valid and assigned (rejects unassigned 64-bit lo=0x4, hi=0 and all-ones).
let barMemValid (lo: int) (hi: int) : bool =
    if isOnes32 lo || (lo &&& 1) <> 0 then false
    else
        let is64 = (lo &&& 7) = 4
        if is64 && isOnes32 hi then false
        else
            let phys = (u32ToI64 lo &&& ~~~15L) ||| (if is64 then u32ToI64 hi <<< 32 else 0L)
            phys > 0L
let barIsMem (r: Bar) : bool =
    let lo = lyrBarLo r
    let hi = if not (isOnes32 lo) && (lo &&& 7) = 4 then pciRd32 (lyrBarBdf r) (lyrBarRegOff r + 4<regoff>) else 0
    barMemValid lo hi
/// Physical base of a memory BAR (64-bit pairs handled).
let barPhys (r: Bar) : PAddr = lyrBarPhys r (lyrBarLo r)
/// Base port of an I/O BAR.
let barPort (r: Bar) : IoPort = ioPortOf (lyrBarLo r &&& 0xFFFC)
/// Size in bytes. Sizes the BAR with decode turned off for the probe, then restores it (enumeration-time use).
let barBytes (r: Bar) : int64<bytes> =
    let b = lyrBarBdf r
    let off = lyrBarRegOff r
    let off2 = (int off + 4) * 1<regoff>
    let cmd = pciRd16 b 4<regoff>
    if cmd &&& 3 <> 0 then pciWr16 b 4<regoff> (cmd &&& ~~~3)
    let lo0 = pciRd32 b off
    let is64 = lo0 &&& 7 = 4
    let hi0 = if is64 then pciRd32 b off2 else 0
    pciWr32 b off (-1)
    if is64 then pciWr32 b off2 (-1)
    let lo1 = pciRd32 b off
    let hi1 = if is64 then u32ToI64 (pciRd32 b off2) else 0L
    pciWr32 b off lo0
    if is64 then pciWr32 b off2 hi0
    if cmd &&& 3 <> 0 then pciWr16 b 4<regoff> cmd
    let loMask = if lo0 &&& 1 = 1 then u32ToI64 lo1 &&& ~~~3L else u32ToI64 lo1 &&& ~~~15L
    let mask = loMask ||| (hi1 <<< 32)
    if mask = 0L then 0L<bytes>
    else (-(if is64 then mask else mask ||| -4294967296L)) * 1L<bytes>
let private lyrMapRange (p: PAddr) (size64: int64) (wb: bool) : bool =
    let start = int64 p
    if start <= 0L || size64 <= 0L then false
    else
        let chunkMax = 0x40000000L // 1 GiB chunks avoid signed int32 truncation
        let mutable off = 0L
        let mutable ok = true
        while ok && off < size64 do
            let rem = size64 - off
            let step = if rem > chunkMax then int chunkMax else int rem
            let cur = paddrOf (start + off)
            let mapped = if wb then pageMapIdentityRangeWbP cur step else pageMapIdentityRangeP cur step
            if mapped <> 1 then ok <- false
            off <- off + int64 step
        ok
/// Map a memory BAR as registers (uncached) and return its register block (mmioOf 0L on failure).
let barMap (r: Bar) : MmioBase =
    if not (barIsMem r) then mmioOf 0L
    else
        let p = barPhys r
        let size64 = int64 (barBytes r)
        if not (lyrMapRange p size64 false) then mmioOf 0L
        else mmioOf (physToKva (int64 p))
/// Map a memory BAR as plain memory (shared RAM such as ivshmem or a VRAM aperture).
let barMapMem (r: Bar) : KPtr =
    if not (barIsMem r) then kptrNull
    else
        let p = barPhys r
        let size64 = int64 (barBytes r)
        if not (lyrMapRange p size64 true) then kptrNull
        else kvaOfPaddr p

// ---- MSI-X -------------------------------------------------------------------
let private lyrMsixCap (b: Bdf) : int<regoff> =
    let c = pciCapFind b 0x11
    if c >= 0x40<regoff> && c <= 0xF4<regoff> then c else 0<regoff>
let private lyrMsixCount (ctrl: int) = (ctrl &&& 0x7FF) + 1

/// Number of table entries (0 = no MSI-X).
let msixCount (b: Bdf) : int =
    let c = lyrMsixCap b
    if c = 0<regoff> then 0 else lyrMsixCount (pciRd16 b (c + 2<regoff>))

let private lyrMsiDisable (b: Bdf) =
    let c = pciCapFind b 0x05
    if c >= 0x40<regoff> then
        let ctrl = pciRd16 b (c + 2<regoff>)
        if ctrl &&& 1 <> 0 then pciWr16 b (c + 2<regoff>) (ctrl &&& ~~~1)

let private lyrMsixDisable (b: Bdf) (c: int<regoff>) (ctrl: int) =
    pciWr16 b (c + 2<regoff>) ((ctrl ||| 0x4000) &&& ~~~0x8000)

let private lyrMsixOffset (t: int) : int64<bytes> = (u32ToI64 t &&& ~~~7L) * 1L<bytes>

let private lyrMsixMap (b: Bdf) (c: int<regoff>) (size: int<bytes>) : MmioBase =
    let t = pciRd32 b (c + 4<regoff>)
    let bir = t &&& 7
    let hdr = pciRd8 b 0xE<regoff> &&& 0x7F
    let slots = if hdr = 0 then 6 elif hdr = 1 then 2 else 0
    // Skip high dwords of 64-bit BARs; a BIR must select an actual memory BAR.
    let mutable at = 0
    while at < bir && at < slots do
        at <- at + (if barIs64 (pciBarOf b at) then 2 else 1)
    if at <> bir || bir >= slots then mmioOf 0L
    else
        let r = pciBarOf b bir
        let lo = lyrBarLo r
        let typ = lo &&& 7
        if typ <> 0 && (typ <> 4 || bir + 1 >= slots) then mmioOf 0L
        else
            let p = lyrBarPhys r lo
            let off = lyrMsixOffset t
            let bytes = int64 (int size) * 1L<bytes>
            let start = int64 p + int64 off
            if int64 p <= 0L || start < int64 p || off + bytes > barBytes r then mmioOf 0L
            elif pageMapIdentityRangeP (paddrOf start) (int size) = 0 then mmioOf 0L
            else mmioOf (int64 (kvaOfPaddr (paddrOf start)))

let private lyrMsixEntryAt (table: MmioBase) (entry: int) = regSub table ((entry * 16) * 1<regoff>)

let private lyrMsixClearTable (b: Bdf) (c: int<regoff>) (n: int) : bool =
    let table = lyrMsixMap b c ((n * 16) * 1<bytes>)
    if table = mmioOf 0L then false
    else
        let cmd = pciRd16 b 4<regoff>
        if cmd &&& 2 = 0 then pciWr16 b 4<regoff> (cmd ||| 2)
        let mutable i = 0
        while i < n do
            let e = lyrMsixEntryAt table i
            regWr32 e 12<regoff> 1
            regWr32 e 0<regoff> 0
            regWr32 e 4<regoff> 0
            regWr32 e 8<regoff> 0
            i <- i + 1
        // Drain posted writes before lifting the function mask or turning decode off.
        regRd32 (lyrMsixEntryAt table (n - 1)) 12<regoff> |> ignore
        if cmd &&& 2 = 0 then pciWr16 b 4<regoff> cmd
        true

let private lyrMsixInitTable (b: Bdf) (c: int<regoff>) (ctrl: int) =
    lyrMsiDisable b
    // Some functions only expose the table with MSI-X enabled. Keep the
    // function mask set throughout so no stale or pending entry can fire.
    pciWr16 b (c + 2<regoff>) (ctrl ||| 0xC000)
    lyrMsixClearTable b c (lyrMsixCount ctrl)

/// On an MSI-X function, disable both MSI modes and erase every route, leaving
/// all entries masked. Requires exclusive ownership and a quiesced producer.
/// Device reset, not this operation, clears the read-only PBA.
let msixReset (b: Bdf) : bool =
    let c = lyrMsixCap b
    if c = 0<regoff> then false
    else
        let ctrl = pciRd16 b (c + 2<regoff>)
        let cleared = lyrMsixInitTable b c ctrl
        lyrMsixDisable b c ctrl
        cleared

/// Initialize MSI-X at exclusive driver setup with MEM decoding enabled.
/// Every entry is masked and has no route until programmed.
let msixOn (b: Bdf) : bool =
    let c = lyrMsixCap b
    if c = 0<regoff> || pciRd16 b 4<regoff> &&& 2 = 0 then false
    else
        let ctrl = pciRd16 b (c + 2<regoff>)
        if lyrMsixInitTable b c ctrl then
            pciWr16 b (c + 2<regoff>) ((ctrl ||| 0x8000) &&& ~~~0x4000)
            true
        else
            lyrMsixDisable b c ctrl
            false

// Routing requires msixOn to have mapped the table. Never resize the BAR or
// toggle decode when reprogramming a live route.
let private lyrMsixEntry (b: Bdf) (entry: int) : MmioBase =
    let c = lyrMsixCap b
    let ctrl = if c = 0<regoff> then 0 else pciRd16 b (c + 2<regoff>)
    if ctrl &&& 0x8000 = 0 then failwith "MSI-X is not enabled"
    if entry < 0 || entry >= lyrMsixCount ctrl then failwith "MSI-X entry out of range"
    let t = pciRd32 b (c + 4<regoff>)
    let p = barPhys (pciBarOf b (t &&& 7))
    let at = paddrOf (int64 p + int64 (lyrMsixOffset t))
    lyrMsixEntryAt (mmioOf (int64 (kvaOfPaddr at))) entry

let msixMaskEntry (b: Bdf) (entry: int) (masked: bool) =
    regWr32 (lyrMsixEntry b entry) 12<regoff> (if masked then 1 else 0)

let private lyrMsixRoute (e: MmioBase) (lo: int) (data: int) =
    regWr32 e 12<regoff> 1
    regWr32 e 0<regoff> lo
    regWr32 e 4<regoff> 0
    regWr32 e 8<regoff> data
    dmaWmb ()
    regWr32 e 12<regoff> 0
    regRd32 e 12<regoff> |> ignore

// Boot-long scalar shadow, never a reference to a driver heap or an MSI
// table. One atomic route word per vector and a separate burst counter.
let mutable private irqRoutes = kptrNull

let internal irqRoutesInit () =
    let p = pageAllocK ()
    if not (kIsNull p) then
        kZero p pageBytes
        irqRoutes <- p

let internal irqRouteSet (vector: int) (route: int64) =
    if not (kIsNull irqRoutes) && vector >= 0 && vector < 256 then
        kWr64 irqRoutes (vector * 16<bytes>) route

let internal irqRouteGet (vector: int) =
    if kIsNull irqRoutes then 0L else kRd64 irqRoutes (vector * 16<bytes>)

let internal irqBurst (vector: int) =
    if kIsNull irqRoutes then 0L
    else
        let off = vector * 16<bytes> + 8<bytes>
        let n = kRd64 irqRoutes off + 1L
        kWr64 irqRoutes off n
        n

let private noteMsi (b: Bdf) vector apicId kind =
    irqRouteSet vector ((int64 kind <<< 32) ||| (int64 (apicId &&& 255) <<< 16) ||| int64 b)

/// Route entry -> vector on the CPU whose LAPIC id is apicId, and unmask it.
let msixSetVector (b: Bdf) (entry: int) (vector: int<vector>) (apicId: int) =
    lyrMsixRoute (lyrMsixEntry b entry) (sx32 (0xFEE00000L ||| (int64 (apicId &&& 255) <<< 12))) (int vector &&& 255)
    noteMsi b (int vector) apicId 2

[<Measure>] type vtdir
type VtdIrIndex = int<vtdir>

/// Remappable MSI-X with zero subhandle. Mask until the address and data
/// identify the same interrupt table entry.
let vtdMsixRoute (b: Bdf) (index: VtdIrIndex) =
    lyrMsixRoute (lyrMsixEntry b 0) (sx32 (0xFEE00018L ||| (int64 (int index) <<< 5))) 0

// ---- PCIe function lifecycle --------------------------------------------------
let private pcieFlrControl (b: Bdf) : int<regoff> =
    let c = pciCapFind b 0x10
    // On bridge functions bit 15 has other meanings. Only type-0 headers
    // advertising FLR are eligible; there is no bus reset fallback.
    if c < 0x40<regoff> || c > 0xF4<regoff> || pciRd8 b 0xE<regoff> &&& 0x7F <> 0
        || pciRd32 b (c + 4<regoff>) &&& (1 <<< 28) = 0 then 0<regoff>
    else c + 8<regoff>

let pcieHasFlr (b: Bdf) = pcieFlrControl b <> 0<regoff>

[<Measure>] type pcieflr
type PcieFlrResult = int<pcieflr>
let pcieFlrComplete : PcieFlrResult = 0<pcieflr>
let pcieFlrUnsupported : PcieFlrResult = 1<pcieflr>
let pcieFlrBusy : PcieFlrResult = 2<pcieflr>
let pcieFlrNoResponse : PcieFlrResult = 3<pcieflr>
let pcieFlrMsixUnavailable : PcieFlrResult = 4<pcieflr>

/// Reset one quiesced endpoint in D0 under exclusive ownership, after time
/// calibration. The owner stops submissions, drains queues and synchronizes
/// IRQ handlers first, retaining DMA mappings until reset is confirmed.
/// BAR placement survives, but I/O and MEM decode, bus mastering and interrupt
/// delivery remain disabled. Reinitialize queues and interrupt routes before
/// resuming. Never falls back to a bus reset; a failed drain leaves it isolated.
let pcieFunctionReset (b: Bdf) : PcieFlrResult =
    let id = pciRd32 b 0<regoff>
    let vendor = id &&& 0xFFFF
    let unavailable = vendor = 0xFFFF || vendor = 1 // absent or Configuration Request Retry Status
    let ctl = if unavailable then 0<regoff> else pcieFlrControl b
    if unavailable then pcieFlrNoResponse
    elif ctl = 0<regoff> then pcieFlrUnsupported
    else
        let isolated cmd = (cmd &&& ~~~7) ||| 0x400
        // Block legacy INTx before disabling MSI/MSI-X, which can expose INTx.
        pciWr16 b 4<regoff> (isolated (pciRd16 b 4<regoff>))
        let msix = lyrMsixCap b
        if msix <> 0<regoff> then lyrMsixDisable b msix (pciRd16 b (msix + 2<regoff>))
        lyrMsiDisable b
        let status = ctl + 2<regoff>
        let drain = deadlineInMs 400L<ms>
        let mutable pending = pciRd16 b status &&& 0x20 <> 0
        while pending && not (deadlinePassed drain) do
            spinUs 1000L<us>
            pending <- pciRd16 b status &&& 0x20 <> 0
        if pciRd32 b 0<regoff> <> id then pcieFlrNoResponse
        elif pending then pcieFlrBusy
        else
            let bar0 = pciRd32 b 0x10<regoff>
            let bar1 = pciRd32 b 0x14<regoff>
            let bar2 = pciRd32 b 0x18<regoff>
            let bar3 = pciRd32 b 0x1C<regoff>
            let bar4 = pciRd32 b 0x20<regoff>
            let bar5 = pciRd32 b 0x24<regoff>
            let rom = pciRd32 b 0x30<regoff>
            pciWr16 b ctl (pciRd16 b ctl ||| 0x8000)
            // No config or MMIO access during the mandatory FLR settling time.
            spinUs 100000L<us>
            let ready = deadlineInMs 1000L<ms>
            let mutable present = pciRd32 b 0<regoff> = id
            while not present && not (deadlinePassed ready) do
                spinUs 1000L<us>
                present <- pciRd32 b 0<regoff> = id
            if not present then pcieFlrNoResponse
            else
                pciWr16 b 4<regoff> (isolated (pciRd16 b 4<regoff>))
                pciWr32 b 0x10<regoff> bar0
                pciWr32 b 0x14<regoff> bar1
                pciWr32 b 0x18<regoff> bar2
                pciWr32 b 0x1C<regoff> bar3
                pciWr32 b 0x20<regoff> bar4
                pciWr32 b 0x24<regoff> bar5
                pciWr32 b 0x30<regoff> (rom &&& ~~~1)
                if msix <> 0<regoff> && not (msixReset b) then pcieFlrMsixUnavailable
                else pcieFlrComplete

[<Measure>] type amdir
type AmdIrIndex = int<amdir>

/// AMD-Vi selects a requester-local interrupt table entry by MSI data.
let amdViMsixRoute (b: Bdf) (index: AmdIrIndex) =
    lyrMsixRoute (lyrMsixEntry b 0) (sx32 0xFEE00000L) (int index)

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
        if not (kIsNull k) then
            kZero k 16384<bytes>
            lyrDevBufTab <- int64 k
    kptrOf lyrDevBufTab
let private lyrDevLock (t: KPtr) =
    while kXchg64 t 0<bytes> 1L <> 0L do pause ()
let private lyrDevUnlock (t: KPtr) = kWr64 t 0<bytes> 0L
let private lyrDevSlot (t: KPtr) (i: int) : KPtr = kAdd t ((24 * i) * 1<bytes>)
let dmaBufK (d: DmaBuf) : KPtr = kRdPtr (lyrDevSlot (kptrOf lyrDevBufTab) (int d)) 0<bytes>
let dmaBufDma (d: DmaBuf) : DmaAddr = dmaOfDevice (kRd64 (lyrDevSlot (kptrOf lyrDevBufTab) (int d)) 8<bytes>)
let dmaBufBytes (d: DmaBuf) : int64<bytes> = kRd64 (lyrDevSlot (kptrOf lyrDevBufTab) (int d)) 16<bytes> * 1L<bytes>
let dmaBufValid (d: DmaBuf) : bool = int d > 0

let private lyrDevFreePages (k: KPtr) (size: int64<bytes>) =
    let mutable off = 0L<bytes>
    while off < size do
        pageFreeK (kAddL k off)
        off <- off + 4096L<bytes>
/// Zeroed, physically contiguous, page-aligned 4 KiB pages; an invalid DmaBuf (dmaBufValid = false) on failure.
let dmaPagesTry (n: int<pages>) : DmaBuf =
    let p = pageAllocContiguousP (int n)
    if int64 p = 0L then 0<dmabuf>
    else
        let k = kvaOfPaddr p
        let size = pagesToBytes n
        let t = lyrDevBufTabK ()
        if kIsNull t then
            lyrDevFreePages k size
            0<dmabuf>
        else
            lyrDevLock t
            let mutable i = 1
            while i < lyrDevBufMax && kRd64 (lyrDevSlot t i) 16<bytes> <> 0L do i <- i + 1
            if i < lyrDevBufMax then
                let slot = lyrDevSlot t i
                kWrPtr slot 0<bytes> k
                kWr64 slot 8<bytes> (int64 (dmaOfPaddr p))
                kWr64 slot 16<bytes> (int64 size)
            lyrDevUnlock t
            if i < lyrDevBufMax then
                kZeroL k size
                i * 1<dmabuf>
            else
                lyrDevFreePages k size
                0<dmabuf>
/// As dmaPagesTry, but panics on failure (boot-time rings and queues).
let dmaPages (n: int<pages>) : DmaBuf =
    let d = dmaPagesTry n
    if not (dmaBufValid d) then failwith "dmaPages: out of memory"
    d
let dmaFree (d: DmaBuf) =
    if dmaBufValid d then
        let t = kptrOf lyrDevBufTab
        let slot = lyrDevSlot t (int d)
        lyrDevLock t
        let k = kRdPtr slot 0<bytes>
        let size = kRd64 slot 16<bytes> * 1L<bytes>
        kWr64 slot 16<bytes> 0L
        lyrDevUnlock t
        lyrDevFreePages k size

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
    || v = 0x34                      // xHCI MSI-X                       owner: U (xhci.fs)
    || v = 0x35                      // Intel GPU MSI                    owner: G (gpu_intel.fs intelMsiVector)
    || v = 0x40                      // host build's first vector        owner: RB6 (hostbuild HostIrq)
    || v = 0x46                      // i2c-hid touchpad                 owner: T (i2c_hid.fs tpdVector)
    || v = 0x47                      // embedded controller              owner: T (ec.fs ecVector)
    || v = 0x4B                      // ACPI SCI                         owner: T (acpi_svc.fs sciVector)
    || (v >= 0x60 && v <= 0x7F)      // bdev IRQ pool (ahci, nvme)       owner: V (bdev.fs bdevIrqAlloc)
    || v = 0x78                      // iwlwifi, inside the bdev pool    owner: WF (WF1 iwlVector)
    || v = 0x79                      // mt7922, inside the bdev pool     owner: WF (WF2 mtVector)
    || v = 0xF0                      // scheduler wake IPI               owner: L (schedKick)
    || v >= 0xFF                     // LAPIC spurious                   owner: M (proc.fs lapicInit)
/// A free IDT vector for this boot; panics when none is left.
let vectorAlloc () : int<vector> =
    let t = lyrDevBufTabK ()
    if kIsNull t then failwith "vectorAlloc: no memory for vector table"
    lyrDevLock t
    let mutable v = int (kRd64 t 8<bytes>)
    if v < lyrVectorFirst then v <- lyrVectorFirst
    while v <= lyrVectorLast && lyrVectorReserved v do
        v <- v + 1
    kWr64 t 8<bytes> (int64 (v + 1))
    lyrDevUnlock t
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
        noteMsi b (int vector) apicId 1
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
