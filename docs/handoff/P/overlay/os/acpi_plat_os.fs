[<AutoOpen>]
module AcpiPlatOs

// OS platform layer for the AML interpreter (track P). Compiled after pci.fs
// / page.fs / ipc.fs / proc.fs and before acpi_obj.fs.

let aOutS (s: string) = putS s
let aOutC (c: int) = if c = 10 then nl () else putc c

// tables live in firmware memory, identity mapped by pci.fs's acpiInit
let tb (a: int64) : int = ptrRead8 (int a)

// DSDT + every SSDT from the XSDT/RSDT, DSDT first
let acpiAmlTabs : int[] = Array.zeroCreate 128
let mutable acpiAmlCount = 0
let acpiAmlNote (t: int) =
    if t <> 0 && acpiAmlCount < 128 then
        let s = ptrRead32 t
        if s = 0x54445353 then                  // "SSDT"
            acpiAmlTabs.[acpiAmlCount] <- t
            acpiAmlCount <- acpiAmlCount + 1
let acpiAmlCollect () =
    acpiAmlCount <- 0
    let mutable dsdt = acpiDsdt
    if dsdt = 0 && acpiFadt <> 0 then
        let x = if ptrRead32 (acpiFadt + 4) >= 148 then ptrRead64 (acpiFadt + 140) else 0
        dsdt <- if x <> 0 then x else ptrRead32 (acpiFadt + 40)
    if dsdt <> 0 then
        acpiAmlTabs.[0] <- dsdt
        acpiAmlCount <- 1
    let rsdp = acpiRsdp
    if rsdp <> 0 then
        let rev = ptrRead8 (rsdp + 15)
        let xsdt = if rev >= 2 then ptrRead64 (rsdp + 24) else 0
        let sdt = if xsdt <> 0 then xsdt else ptrRead32 (rsdp + 16)
        let esz = if xsdt <> 0 then 8 else 4
        if sdt <> 0 then
            let count = (ptrRead32 (sdt + 4) - 36) / esz
            let mutable i = 0
            while i < count do
                let ep = sdt + 36 + i * esz
                acpiAmlNote (if esz = 8 then ptrRead64 ep else ptrRead32 ep)
                i <- i + 1
let aTableCount () = acpiAmlCount
let aTableAddr (i: int) : int64 = int64 acpiAmlTabs.[i]

// ---- address spaces --------------------------------------------------------
let mutable aRegStatus = 0

// EmbeddedControl: EC_RW messages to track T's ecProc (acpi_client.fs acpiEcRw)

// SystemMemory: map pages on first use (pages already covered by large
// mappings are left alone by pageMapIdentity4k)
let acpiMapped : int[] = Array.zeroCreate 256
let mutable acpiMappedN = 0
let acpiEnsureMapped (addr: int) =
    let pg = addr &&& ~~~0xFFF
    let mutable hit = false
    let mutable i = 0
    while i < acpiMappedN && not hit do
        if acpiMapped.[i] = pg then hit <- true
        i <- i + 1
    if not hit then
        pageMapIdentityRange pg 4096 |> ignore
        if acpiMappedN < 256 then
            acpiMapped.[acpiMappedN] <- pg
            acpiMappedN <- acpiMappedN + 1

let memRd (a: int) (bits: int) : int64 =
    acpiEnsureMapped a
    acpiEnsureMapped (a + bits / 8 - 1)
    if bits <= 8 then int64 (ptrRead8 a)
    elif bits <= 16 then int64 (ptrRead16 a)
    elif bits <= 32 then int64 (ptrRead32 a) &&& 0xFFFFFFFFL
    else int64 (ptrRead64 a)
let memWr (a: int) (bits: int) (v: int64) =
    acpiEnsureMapped a
    acpiEnsureMapped (a + bits / 8 - 1)
    if bits <= 8 then ptrWrite8 a (int v)
    elif bits <= 16 then ptrWrite16 a (int v)
    elif bits <= 32 then ptrWrite32 a (int v)
    else ptrWrite64 a (int v)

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
    if space = 0 || space = 0x7E then memRd (int addr) bits
    elif space = 1 then ioRd (int addr) bits
    elif space = 2 then pciRd pci (int addr) bits
    elif space = 3 then ecRd (int addr) bits
    else
        aRegStatus <- 1
        0L
let aRegWrite (space: int) (addr: int64) (bits: int) (value: int64) (pci: int64) =
    if space = 0 then memWr (int addr) bits value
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
// Sleep(ms) can be long (EC/thermal methods use 10..1000 ms): yield while
// waiting so other procs run on a single CPU
let aSleep (ms: int64) =
    let mutable i = 0L
    while i < ms do
        aStall 1000L
        yield_ ()
        i <- i + 1L
