[<AutoOpen>]
module AcpiPlatOs

// OS platform layer for the AML interpreter (track P). Compiled after pci.fs
// / page.fs / ipc.fs / proc.fs and before acpi_obj.fs.

let aOutS (s: string) = putS s
let aOutC (c: int) = if c = 10 then nl () else putc c

// Tables live in firmware memory, identity mapped by pci.fs's acpiInit.
// int32 port: a table address is a PAddr (as in the XSDT/RSDT/FADT) read
// through its KPtr; the interpreter's table "addr" (int64) is that KPtr's raw
// value, so tb/aTableAddr keep their int64 signatures.
let acpiTabK (pa: int64) : KPtr = kvaOfPaddr (paddrOf pa)
let tb (a: int64) : int = kRd8 (kptrOf a) 0

// DSDT + every SSDT from the XSDT/RSDT, DSDT first (raw KPtr values)
let acpiAmlTabs : int64[] = Array.zeroCreate 128
let mutable acpiAmlCount = 0
let acpiAmlNote (pa: int64) =
    if pa <> 0L && acpiAmlCount < 128 then
        let t = acpiTabK pa
        if kRd32 t 0 = 0x54445353 then          // "SSDT"
            acpiAmlTabs.[acpiAmlCount] <- int64 t
            acpiAmlCount <- acpiAmlCount + 1
// 32-bit table pointer field (RSDT entries, FADT.DSDT, RSDP.RsdtAddress)
let acpiPtr32 (k: KPtr) (off: int) : int64 = int64 (kRd32 k off) &&& 0xFFFFFFFFL
let acpiDsdtOf () : int64 =
    if acpiDsdt <> 0 then int64 acpiDsdt
    elif acpiFadt = 0 then 0L
    else
        let f = acpiTabK (int64 acpiFadt)
        let x = if kRd32 f 4 >= 148 then kRd64 f 140 else 0L
        if x <> 0L then x else acpiPtr32 f 40
let acpiAmlSdt (sdtPa: int64) (esz: int) =
    let sdt = acpiTabK sdtPa
    let count = (kRd32 sdt 4 - 36) / esz
    let mutable i = 0
    while i < count do
        let off = 36 + i * esz
        acpiAmlNote (if esz = 8 then kRd64 sdt off else acpiPtr32 sdt off)
        i <- i + 1
let acpiAmlCollect () =
    acpiAmlCount <- 0
    let dsdt = acpiDsdtOf ()
    if dsdt <> 0L then
        acpiAmlTabs.[0] <- int64 (acpiTabK dsdt)
        acpiAmlCount <- 1
    if acpiRsdp <> 0 then
        let rsdp = acpiTabK (int64 acpiRsdp)
        let rev = kRd8 rsdp 15
        let xsdt = if rev >= 2 then kRd64 rsdp 24 else 0L
        let sdt = if xsdt <> 0L then xsdt else acpiPtr32 rsdp 16
        if sdt <> 0L then acpiAmlSdt sdt (if xsdt <> 0L then 8 else 4)
let aTableCount () = acpiAmlCount
let aTableAddr (i: int) : int64 = acpiAmlTabs.[i]

// ---- address spaces --------------------------------------------------------
let mutable aRegStatus = 0

// EmbeddedControl: EC_RW messages to track T's ecProc (acpi_client.fs acpiEcRw)

// SystemMemory: map pages on first use (pages already covered by large
// mappings are left alone by pageMapIdentity4k). OpRegion addresses are
// physical (PAddr raw values); acpiMapped holds page PAddr raw values.
let acpiMapped : int64[] = Array.zeroCreate 256
let mutable acpiMappedN = 0
let acpiEnsureMapped (pa: int64) =
    let pg = pa &&& ~~~0xFFFL
    let mutable hit = false
    let mutable i = 0
    while i < acpiMappedN && not hit do
        if acpiMapped.[i] = pg then hit <- true
        i <- i + 1
    if not hit then
        // page.fs is not ported yet: its int baseAddr is a PAddr
        pageMapIdentityRange (int pg) 4096 |> ignore
        if acpiMappedN < 256 then
            acpiMapped.[acpiMappedN] <- pg
            acpiMappedN <- acpiMappedN + 1

let memRd (pa: int64) (bits: int) : int64 =
    acpiEnsureMapped pa
    acpiEnsureMapped (pa + int64 (bits / 8 - 1))
    let k = kvaOfPaddr (paddrOf pa)
    if bits <= 8 then int64 (kRd8 k 0)
    elif bits <= 16 then int64 (kRd16 k 0)
    elif bits <= 32 then int64 (kRd32 k 0) &&& 0xFFFFFFFFL
    else kRd64 k 0
let memWr (pa: int64) (bits: int) (v: int64) =
    acpiEnsureMapped pa
    acpiEnsureMapped (pa + int64 (bits / 8 - 1))
    let k = kvaOfPaddr (paddrOf pa)
    if bits <= 8 then kWr8 k 0 (int (v &&& 0xFFL))
    elif bits <= 16 then kWr16 k 0 (int (v &&& 0xFFFFL))
    elif bits <= 32 then kWr32 k 0 (int v)
    else kWr64 k 0 v

let ioRd (p: int) (bits: int) : int64 =
    if bits <= 8 then int64 (portIn8 p)
    elif bits <= 16 then int64 (portIn16 p)
    elif bits <= 32 then int64 (portIn32 p) &&& 0xFFFFFFFFL
    else (int64 (portIn32 p) &&& 0xFFFFFFFFL) ||| (int64 (portIn32 (p + 4)) <<< 32)
let ioWr (p: int) (bits: int) (v: int64) =
    if bits <= 8 then portOut8 p (int v)
    elif bits <= 16 then portOut16 p (int v)
    elif bits <= 32 then portOut32 p (int v)
    else
        portOut32 p (int v)
        portOut32 (p + 4) (int (v >>> 32))

// PCI_Config: pci = seg<<32 | bus<<16 | dev<<8 | fn; byte-wise through dwords
let pciCfgByte (pci: int64) (off: int) : int =
    let bus = int ((pci >>> 16) &&& 0xFFL)
    let dev = int ((pci >>> 8) &&& 0x1FL)
    let fn = int (pci &&& 7L)
    let d = pciRead32 bus dev fn (off &&& 0xFFC)
    (d >>> ((off &&& 3) * 8)) &&& 0xFF
let pciCfgSetByte (pci: int64) (off: int) (v: int) =
    let bus = int ((pci >>> 16) &&& 0xFFL)
    let dev = int ((pci >>> 8) &&& 0x1FL)
    let fn = int (pci &&& 7L)
    let d = pciRead32 bus dev fn (off &&& 0xFFC)
    let sh = (off &&& 3) * 8
    pciWrite32 bus dev fn (off &&& 0xFFC) ((d &&& ~~~(0xFF <<< sh)) ||| ((v &&& 0xFF) <<< sh))
let pciRd (pci: int64) (off: int) (bits: int) : int64 =
    let mutable v = 0L
    let mutable i = 0
    while i < bits / 8 do
        v <- v ||| (int64 (pciCfgByte pci (off + i)) <<< (8 * i))
        i <- i + 1
    v
let pciWr (pci: int64) (off: int) (bits: int) (v: int64) =
    let mutable i = 0
    while i < bits / 8 do
        pciCfgSetByte pci (off + i) (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1

let ecSt : int[] = Array.zeroCreate 1
let ecRd (a: int) (bits: int) : int64 =
    let v = acpiEcRw a bits 0 0L ecSt
    if ecSt.[0] <> 0 then aRegStatus <- 1
    v
let ecWr (a: int) (bits: int) (v: int64) =
    acpiEcRw a bits 1 v ecSt |> ignore
    if ecSt.[0] <> 0 then aRegStatus <- 1

let aRegRead (space: int) (addr: int64) (bits: int) (pci: int64) : int64 =
    if space = 0 || space = 0x7E then memRd addr bits
    elif space = 1 then ioRd (int addr) bits
    elif space = 2 then pciRd pci (int addr) bits
    elif space = 3 then ecRd (int addr) bits
    else
        aRegStatus <- 1
        0L
let aRegWrite (space: int) (addr: int64) (bits: int) (value: int64) (pci: int64) =
    if space = 0 then memWr addr bits value
    elif space = 1 then ioWr (int addr) bits value
    elif space = 2 then pciWr pci (int addr) bits value
    elif space = 3 then ecWr (int addr) bits value
    elif space = 0x7E then ()
    else aRegStatus <- 1

// Stall: busy wait (microseconds); Sleep: milliseconds (busy for now: the
// interpreter runs in its own proc, so this only delays ACPI requests)
let aStall (us: int64) =
    let t0 = cpuRdtsc ()
    let lim = int64 us * 3000L         // ~3 GHz upper bound; Stall is <= 100 us
    while int64 (cpuRdtsc () - t0) < lim do cpuPause ()
let aSleep (ms: int64) =
    let mutable i = 0L
    while i < ms do
        aStall 1000L
        i <- i + 1L
