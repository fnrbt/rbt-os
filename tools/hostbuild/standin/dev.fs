// STAND-IN for os/dev.fs (RC.19: BARs, MSI-X, DMA memory; after page.fs because mapping needs the page
// tables). Same names and signatures as RC.19; host representations are private (opacity probe).
// pciFindClass/pciFindId/pciEntBdf (V's pci_enum) and vectorAlloc/lapicEoi/lapicBase (core sets) are not in
// the layer yet: host-only here so the host tests can enumerate and take interrupts.
[<AutoOpen>]
module Dev

// ---- BARs: an opaque handle (the OS: Bar = int<bar>, bdf plus index) ----
[<Struct>] type private BarInfo = { IsMem: bool; Is64: bool; Phys: PAddr; Bytes: int64<bytes>; Port: IoPort; Prefetch: bool }
[<Struct>] type private PciEnt = { B: Bdf; Vendor: int; Device: int; Class: int; Bars: BarInfo[] }
let private noBar = { IsMem = false; Is64 = false; Phys = 0L<paddr>; Bytes = 0L<bytes>; Port = ioPortOf 0; Prefetch = false }

/// Sizes each BAR once with decode off (the enumeration pass; 64-bit pairs handled).
let private sizeBars (b: Bdf) : BarInfo[] =
    let cmd = pciRd16 b 4<regoff>
    pciWr16 b 4<regoff> (cmd &&& ~~~3)
    let bars = Array.create 6 noBar
    let mutable i = 0
    while i < 6 do
        let r = (0x10 + 4 * i) * 1<regoff>
        let v = pciRd32 b r
        pciWr32 b r -1
        let m = pciRd32 b r
        pciWr32 b r v
        if v &&& 1 = 1 then
            if m <> 0 then
                let size = (~~~(m &&& ~~~3) + 1) &&& 0xFFFF
                bars[i] <- { noBar with Port = ioPortOf (v &&& ~~~3); Bytes = int64 size * 1L<bytes> }
            i <- i + 1
        elif m = 0 then i <- i + 1
        else
            let is64 = v &&& 6 = 4
            let mutable baseA = u32ToI64 v &&& 0xFFFFFFF0L
            let mutable mask = (u32ToI64 m &&& 0xFFFFFFF0L) ||| 0xFFFFFFFF00000000L
            if is64 then
                let r2 = r + 4<regoff>
                let hv = pciRd32 b r2
                pciWr32 b r2 -1
                let hm = pciRd32 b r2
                pciWr32 b r2 hv
                baseA <- baseA ||| (int64 hv <<< 32)
                mask <- (u32ToI64 m &&& 0xFFFFFFF0L) ||| (int64 hm <<< 32)
            bars[i] <- { noBar with IsMem = true; Is64 = is64; Phys = baseA * 1L<paddr>; Bytes = (~~~mask + 1L) * 1L<bytes>; Prefetch = v &&& 8 <> 0 }
            i <- i + (if is64 then 2 else 1)
    pciWr16 b 4<regoff> cmd
    bars

let private ents = ResizeArray<PciEnt>()
let mutable private scanned = false
let private scan () =
    if not scanned then
        scanned <- true
        for bus in 0 .. 15 do
            for dev in 0 .. 31 do
                for fn in 0 .. 7 do
                    let b = bdfOf bus dev fn
                    let id = pciRd32 b 0<regoff>
                    if not (isOnes32 id) && id &&& 0xFFFF <> 0xFFFF then
                        ents.Add { B = b; Vendor = id &&& 0xFFFF; Device = lsr32 id 16
                                   Class = lsr32 (pciRd32 b 8<regoff>) 8; Bars = sizeBars b }
/// Host test hook: forget the scan (a new simulated machine).
let pciRescan () = scanned <- false; ents.Clear()
/// Search the PCI table starting at an entry index, as in os/pci_enum.fs.
let pciFindClass (cls: int) (sub: int) (progif: int) (start: int) : int =
    scan ()
    let mutable i = max 0 start
    let mutable found = -1
    while i < ents.Count && found < 0 do
        let c = ents[i].Class
        if (c >>> 16) = cls && (sub < 0 || (c >>> 8) &&& 0xFF = sub) && (progif < 0 || c &&& 0xFF = progif) then found <- i
        i <- i + 1
    found
let pciFindId (vendor: int) (device: int) (start: int) : int =
    scan ()
    let mutable i = max 0 start
    let mutable found = -1
    while i < ents.Count && found < 0 do
        if ents[i].Vendor = vendor && (device < 0 || ents[i].Device = device) then found <- i
        i <- i + 1
    found
let pciEntBdf (i: int) : Bdf = ents[i].B

/// Opaque on the host: drivers use pciBarOf and the bar* accessors only.
[<Struct>] type Bar = private { Info: BarInfo }
let pciBarOf (b: Bdf) (index: int) : Bar =
    scan ()
    match Seq.tryFind (fun (e: PciEnt) -> e.B = b) ents with
    | Some e -> { Info = e.Bars[index] }
    | None -> { Info = noBar }
let barPhys (b: Bar) : PAddr = b.Info.Phys
let barBytes (b: Bar) : int64<bytes> = b.Info.Bytes
let barIsMem (b: Bar) = b.Info.IsMem && b.Info.Bytes > 0L<bytes>
let barIsIo (b: Bar) = not b.Info.IsMem && b.Info.Bytes > 0L<bytes>
let barPort (b: Bar) : IoPort = b.Info.Port
let barPrefetch (b: Bar) = b.Info.Prefetch
let barIs64 (b: Bar) = b.Info.Is64
let barMap (b: Bar) : MmioBase = Raw.mmioMap (int64 b.Info.Phys) (int64 b.Info.Bytes) * 1L<mmio>
let barMapMem (b: Bar) : KPtr = Raw.mmioMap (int64 b.Info.Phys) (int64 b.Info.Bytes) * 1L<kva>

// ---- interrupts ----
let lapicBase : MmioBase = Raw.mmioMap 0xFEE00000L 0x1000L * 1L<mmio>
let lapicEoi () = regWr32 lapicBase 0xB0<regoff> 0
let mutable private nextVector = 0x40
let vectorAlloc () : int<vector> =
    let v = nextVector
    nextVector <- nextVector + 1
    v * 1<vector>
let private msixTable (b: Bdf) =
    let cap = pciCapFind b 0x11
    let t = pciRd32 b (cap + 4<regoff>)
    regSub (barMap (pciBarOf b (t &&& 7))) ((t &&& ~~~7) * 1<regoff>)
let msixCount (b: Bdf) =
    let cap = pciCapFind b 0x11
    if cap = 0<regoff> then 0 else (pciRd16 b (cap + 2<regoff>) &&& 0x7FF) + 1
/// MSI-X on: every entry masked, then the function mask cleared. false if the function has no MSI-X.
let msixOn (b: Bdf) : bool =
    let cap = pciCapFind b 0x11
    if cap = 0<regoff> then false
    else
        pciWr16 b (cap + 2<regoff>) 0xC000
        let t = msixTable b
        for e in 0 .. msixCount b - 1 do regWr32 t ((e * 16 + 12) * 1<regoff>) 1
        pciWr16 b (cap + 2<regoff>) 0x8000
        true
let msixMaskEntry (b: Bdf) (entry: int) (masked: bool) =
    regWr32 (msixTable b) ((entry * 16 + 12) * 1<regoff>) (if masked then 1 else 0)
/// Program entry -> vector on the LAPIC `apicId` (an APIC id, not a cpu index), then unmask it.
let msixSetVector (b: Bdf) (entry: int) (v: int<vector>) (apicId: int) =
    let t = msixTable b
    let o = entry * 16
    regWr32 t (o * 1<regoff>) (0xFEE00000 ||| ((apicId &&& 255) <<< 12))
    regWr32 t ((o + 4) * 1<regoff>) 0
    regWr32 t ((o + 8) * 1<regoff>) (int v &&& 255)
    dmaWmb ()
    msixMaskEntry b entry false

/// Program a single MSI message using the PCI capability.
let msiProgram (b: Bdf) (vector: int<vector>) (apicId: int) : bool =
    let c = int (pciCapFind b 0x05)
    if c = 0 then false
    else
        let ctl = pciRd16 b ((c + 2) * 1<regoff>)
        let is64 = ctl &&& 0x80 <> 0
        pciWr32 b ((c + 4) * 1<regoff>) (sx32 (0xFEE00000L ||| (int64 (apicId &&& 255) <<< 12)))
        if is64 then pciWr32 b ((c + 8) * 1<regoff>) 0
        pciWr16 b ((if is64 then c + 12 else c + 8) * 1<regoff>) (int vector &&& 255)
        pciWr16 b ((c + 2) * 1<regoff>) ((ctl &&& ~~~0x70) ||| 1)
        true

// ---- DMA memory: opaque DmaBuf (CPU view, device view, size) ----
[<Struct>] type DmaBuf = private { K: KPtr; Dma: DmaAddr; Bytes: int64<bytes> }
let private noBuf = { K = 0L<kva>; Dma = 0L<dma>; Bytes = 0L<bytes> }
let dmaBufValid (d: DmaBuf) = d.Bytes > 0L<bytes>
let dmaBufK (d: DmaBuf) = d.K
let dmaBufDma (d: DmaBuf) = d.Dma
let dmaBufBytes (d: DmaBuf) = d.Bytes
/// Zeroed, contiguous, page-aligned pages (host: HostMem RAM with a guard page after it).
let dmaPagesTry (n: int<pages>) : DmaBuf =
    if n <= 0<pages> then noBuf
    else
        let bytes = int64 n * 4096L
        let p = HostLayer.HostMem.allocPhys bytes * 1L<paddr>
        { K = kvaOfPaddr p; Dma = dmaOfKva (kvaOfPaddr p); Bytes = bytes * 1L<bytes> }
let dmaPages (n: int<pages>) : DmaBuf =
    let d = dmaPagesTry n
    if not (dmaBufValid d) then failwith "dmaPages: out of memory"
    d
let dmaFree (d: DmaBuf) =
    if dmaBufValid d then HostLayer.HostMem.freePhys (int64 (paddrOfKva d.K)) (int64 d.Bytes)
let private inside (d: DmaBuf) (off: int64<bytes>) (what: string) =
    if off < 0L<bytes> || off >= d.Bytes then
        raise (HostLayer.HostFault(sprintf "%s: offset %d outside a %d-byte DmaBuf" what (int64 off) (int64 d.Bytes)))
let dmaBufKAt (d: DmaBuf) (off: int64<bytes>) : KPtr = inside d off "dmaBufKAt"; d.K + int64 off * 1L<kva>
let dmaBufAt (d: DmaBuf) (off: int64<bytes>) : DmaAddr = inside d off "dmaBufAt"; d.Dma + int64 off * 1L<dma>
/// 64-bit device address at index i (xHCI DCBAA, scratchpad arrays).
let dmaWrAddrAt (d: DmaBuf) (index: int) (a: DmaAddr) = Raw.wr64 (int64 (dmaBufKAt d (int64 (8 * index) * 1L<bytes>))) (int64 a)
let ringSlotK (d: DmaBuf) (entryBytes: int<bytes>) (i: int) : KPtr = dmaBufKAt d (int64 entryBytes * int64 i * 1L<bytes>)
let ringSlotDma (d: DmaBuf) (entryBytes: int<bytes>) (i: int) : DmaAddr = dmaBufAt d (int64 entryBytes * int64 i * 1L<bytes>)
/// Publish a descriptor: everything else is written; fence; then the ownership word last.
let ringPublish32 (d: DmaBuf) (entryBytes: int<bytes>) (i: int) (ownOff: int<bytes>) (value: int) =
    dmaWmb ()
    Raw.wr32 (int64 (ringSlotK d entryBytes i) + int64 ownOff) value
