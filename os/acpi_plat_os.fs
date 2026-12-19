[<AutoOpen>]
module AcpiPlatOs

open RcAttrs

// OS platform layer for the AML interpreter (track P). Compiled after pci.fs
// / page.fs / ipc.fs / proc.fs and before acpi_obj.fs.

let aOutS (s: string) = putS s
let aOutC (c: int) = if c = 10 then nl () else putc c
let aYield () = yield_ ()

// AML interpreter entry points encode firmware addresses as AML integers.
let tb (a: int64) : int = kRd8 (kvaOfPaddr (paddrOf a)) 0<bytes>

// DSDT + every SSDT from the XSDT/RSDT, DSDT first
[<PerProc>]
let acpiAmlTabs : PAddr[] = Array.zeroCreate 128
[<PerProc>]
let mutable acpiAmlCount = 0
let acpiAmlNote (t: PAddr) =
    if t <> acpiNone && acpiAmlCount < acpiAmlTabs.Length then
        let s = kRd32 (kvaOfPaddr t) 0<bytes>
        if s = 0x54445353 then                  // "SSDT"
            acpiAmlTabs.[acpiAmlCount] <- t
            acpiAmlCount <- acpiAmlCount + 1
let acpiAmlCollectFrom (rsdpTable: PAddr) (dsdtTable: PAddr) (fadt: PAddr) =
    acpiAmlCount <- 0
    let mutable dsdt = dsdtTable
    if dsdt = acpiNone && fadt <> acpiNone then
        let f = kvaOfPaddr fadt
        let x = if kRd32 f 4<bytes> >= 148 then kRd64 f 140<bytes> else 0L
        dsdt <- paddrOf (if x <> 0L then x else u32ToI64 (kRd32 f 40<bytes>))
    if dsdt <> acpiNone then
        acpiAmlTabs.[0] <- dsdt
        acpiAmlCount <- 1
    if rsdpTable <> acpiNone then
        let rsdp = kvaOfPaddr rsdpTable
        let rev = kRd8 rsdp 15<bytes>
        let xsdt = if rev >= 2 then kRd64 rsdp 24<bytes> else 0L
        let root = paddrOf (if xsdt <> 0L then xsdt else u32ToI64 (kRd32 rsdp 16<bytes>))
        let esz = if xsdt <> 0L then 8<bytes> else 4<bytes>
        if root <> acpiNone then
            let sdt = kvaOfPaddr root
            let count = (kRd32 sdt 4<bytes> * 1<bytes> - 36<bytes>) / esz
            let mutable i = 0
            while i < count do
                let off = 36<bytes> + i * esz
                let t = if esz = 8<bytes> then kRd64 sdt off else u32ToI64 (kRd32 sdt off)
                acpiAmlNote (paddrOf t)
                i <- i + 1

let aTableCount () = acpiAmlCount
let aTableAddr (i: int) : int64 = int64 acpiAmlTabs.[i]

// ---- address spaces --------------------------------------------------------
[<PerProc>]
let mutable aRegStatus = 0

// SystemMemory: map pages on first use. The page layer owns mapping attributes.
[<PerProc>]
let private acpiMapped : PAddr[] = Array.zeroCreate 256
[<PerProc>]
let mutable private acpiMappedN = 0
let private acpiEnsureMapped (pg: PAddr) =
    let mutable i = 0
    while i < acpiMappedN && acpiMapped.[i] <> pg do
        i <- i + 1
    if i < acpiMappedN then true
    elif pageMapIdentityRangeP pg (int pageBytes) = 0 then false
    else
        if acpiMappedN < acpiMapped.Length then
            acpiMapped.[acpiMappedN] <- pg
            acpiMappedN <- acpiMappedN + 1
        true

let private memReady (a: PAddr) (width: int<bytes>) =
    let first = paddrOf (pageAlignDown (int64 a))
    let last = paddrOf (pageAlignDown (int64 a + int64 width - 1L))
    if acpiEnsureMapped first && (last = first || acpiEnsureMapped last) then true
    else
        aRegStatus <- 1
        false

let private accessWidth (bits: int) =
    if bits <= 8 then 1<bytes>
    elif bits <= 16 then 2<bytes>
    elif bits <= 32 then 4<bytes>
    else 8<bytes>

let private memRd (a: PAddr) (width: int<bytes>) : int64 =
    if not (memReady a width) then 0L
    else
        let k = kvaOfPaddr a
        if width = 1<bytes> then int64 (kRd8 k 0<bytes>)
        elif width = 2<bytes> then int64 (kRd16 k 0<bytes>)
        elif width = 4<bytes> then u32ToI64 (kRd32 k 0<bytes>)
        else kRd64 k 0<bytes>

let private memWr (a: PAddr) (width: int<bytes>) (v: int64) =
    if memReady a width then
        let k = kvaOfPaddr a
        if width = 1<bytes> then kWr8 k 0<bytes> (int (v &&& 0xFFL))
        elif width = 2<bytes> then kWr16 k 0<bytes> (int (v &&& 0xFFFFL))
        elif width = 4<bytes> then kWr32 k 0<bytes> (sx32 v)
        else kWr64 k 0<bytes> v

let private readPort (p: IoPort) (width: int<bytes>) : int64 =
    if width = 1<bytes> then int64 (ioRd8 p 0<regoff>)
    elif width = 2<bytes> then int64 (ioRd16 p 0<regoff>)
    elif width = 4<bytes> then u32ToI64 (ioRd32 p 0<regoff>)
    else u32ToI64 (ioRd32 p 0<regoff>) ||| (u32ToI64 (ioRd32 p 4<regoff>) <<< 32)

let private writePort (p: IoPort) (width: int<bytes>) (v: int64) =
    if width = 1<bytes> then ioWr8 p 0<regoff> (int (v &&& 0xFFL))
    elif width = 2<bytes> then ioWr16 p 0<regoff> (int (v &&& 0xFFFFL))
    elif width = 4<bytes> then ioWr32 p 0<regoff> (sx32 v)
    else
        ioWr32 p 0<regoff> (sx32 v)
        ioWr32 p 4<regoff> (sx32 (v >>> 32))

// The AML interpreter encodes PCI as segment<<32 | bus<<16 | device<<8 | fn.
let private regionBdf (pci: int64) : Bdf =
    bdfOf (int ((pci >>> 16) &&& 0xFFL)) (int ((pci >>> 8) &&& 0x1FL)) (int (pci &&& 7L))

let private pciCfgSetByte (b: Bdf) (off: int<regoff>) (v: int) =
    let dw = (int off &&& 0xFFC) * 1<regoff>
    let sh = (int off &&& 3) * 8
    let old = pciRd32 b dw
    pciWr32 b dw ((old &&& ~~~(0xFF <<< sh)) ||| (v <<< sh))

let private readPci (b: Bdf) (off: int<regoff>) (width: int<bytes>) : int64 =
    let mutable v = 0L
    let mutable i = 0
    while i < int width do
        v <- v ||| (int64 (pciRd8 b (off + i * 1<regoff>)) <<< (8 * i))
        i <- i + 1
    v

let private writePci (b: Bdf) (off: int<regoff>) (width: int<bytes>) (v: int64) =
    let mutable i = 0
    while i < int width do
        pciCfgSetByte b (off + i * 1<regoff>) (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1

// EmbeddedControl accesses are messages to the EC owning proc.
[<PerProc>]
let private ecSt : int[] = Array.zeroCreate 1
[<PerProc>]
let mutable private ecTx : SendEndpoint = 0L<_>
[<PerProc>]
let mutable private ecRx : RecvEndpoint = 0L<_>
let aBindEc tx rx =
    ecTx <- tx
    ecRx <- rx
let private accessEc (addr: int<regoff>) (bits: int) (write: bool) (v: int64) =
    let value = acpiEcRw ecTx ecRx addr bits write v ecSt
    if ecSt.[0] <> 0 then aRegStatus <- 1
    value

type private AmlRegisterWiring = { Ports: (IoPort * int<bytes>)[]; Devices: Bdf[] }

[<PerProc>]
let mutable private registerWiring : AmlRegisterWiring option = None

/// The private firmware interpreter for a power session does not inherit
/// the full ACPI service's region providers. Grant only selected I/O and PCI.
let acpiAmlBindRegisters (ports: (IoPort * int<bytes>)[]) (devices: Bdf[]) =
    registerWiring <- Some { Ports = ports; Devices = devices }

let acpiAmlUnbindRegisters () = registerWiring <- None

let private regionGranted (space: int) (addr: int64) (width: int<bytes>) (pci: int64) =
    match registerWiring with
    | None -> true
    | Some wiring ->
        if space = 1 then
            Array.exists (fun (port, length) ->
                let baseAddr = int64 port
                addr >= baseAddr && addr <= baseAddr + int64 length - int64 width) wiring.Ports
        elif space = 2 && pci >>> 32 = 0L then
            let b = regionBdf pci
            Array.exists (fun granted -> b = granted) wiring.Devices
        else false

// Narrow firmware integers only once their register-space bounds are known.
let aRegRead (space: int) (addr: int64) (bits: int) (pci: int64) : int64 =
    let width = accessWidth bits
    if not (regionGranted space addr width pci) then
        aRegStatus <- 1
        0L
    elif space = 0 || space = 0x7E then memRd (paddrOf addr) width
    elif space = 1 && addr >= 0L && addr <= 0x10000L - int64 width then readPort (ioPortOf (int addr)) width
    elif space = 2 && pci >>> 32 = 0L && addr >= 0L && addr <= 0x1000L - int64 width then
        readPci (regionBdf pci) (int addr * 1<regoff>) width
    elif space = 3 && addr >= 0L && addr <= 0x100L - int64 width then
        accessEc (int addr * 1<regoff>) bits false 0L
    else
        aRegStatus <- 1
        0L

let aRegWrite (space: int) (addr: int64) (bits: int) (value: int64) (pci: int64) =
    let width = accessWidth bits
    if not (regionGranted space addr width pci) then aRegStatus <- 1
    elif space = 0 then memWr (paddrOf addr) width value
    elif space = 1 && addr >= 0L && addr <= 0x10000L - int64 width then writePort (ioPortOf (int addr)) width value
    elif space = 2 && pci >>> 32 = 0L && addr >= 0L && addr <= 0x1000L - int64 width then
        writePci (regionBdf pci) (int addr * 1<regoff>) width value
    elif space = 3 && addr >= 0L && addr <= 0x100L - int64 width then
        accessEc (int addr * 1<regoff>) bits true value |> ignore
    elif space <> 0x7E then aRegStatus <- 1

// AML passes a raw integer amount; Stall busy-waits, Sleep parks the service.
let aStall (us: int64) =
    if us > 0L then spinUs (us * 1L<us>)
let aSleep (ms: int64) =
    if ms > 0L then syncUntil Never (deadlineInMs (ms * 1L<ms>)) |> ignore
