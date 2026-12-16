[<AutoOpen>]
module Hw

// ============================================================================
// OS layer v1 (track RC): hardware registers and buses. Drivers NAME registers
// (int<regoff> offsets or RawOverlay records); they never add integers to a
// base, never call port/ptr intrinsics, never issue fences themselves.
// Interface and rules: docs/handoff/RC/layer/v1/hw.fsi, README.txt.
//
// Final names: reg* (MMIO, int<regoff>), io* (ports), pci* (config space on an
// opaque Bdf). addr.fs's older mmioRd*/mmioWr* (plain int offsets) stay as
// legacy aliases until their callers move; new code uses reg*.
// Opaque value types (README "OPAQUE VALUE TYPES"): Bdf and the wait result are
// used only through the functions here.
// Pieces that need the page tables (BAR mapping, MSI-X tables) live in a later
// layer file after page.fs; the LAPIC/IOAPIC pieces move here with the core sets.
// ============================================================================

open Raw

// ---- MMIO registers --------------------------------------------------------
let lyrRegAddr (m: MmioBase) (off: int<regoff>) : int64 = int64 m + int64 (int off)
let regRd8 (m: MmioBase) (off: int<regoff>) : int = rd8 (lyrRegAddr m off)
let regRd16 (m: MmioBase) (off: int<regoff>) : int = rd16 (lyrRegAddr m off)
let regRd32 (m: MmioBase) (off: int<regoff>) : int = rd32 (lyrRegAddr m off)
let regRd64 (m: MmioBase) (off: int<regoff>) : int64 = rd64 (lyrRegAddr m off)
let regWr8 (m: MmioBase) (off: int<regoff>) (v: int) = wr8 (lyrRegAddr m off) v
let regWr16 (m: MmioBase) (off: int<regoff>) (v: int) = wr16 (lyrRegAddr m off) v
let regWr32 (m: MmioBase) (off: int<regoff>) (v: int) = wr32 (lyrRegAddr m off) v
let regWr64 (m: MmioBase) (off: int<regoff>) (v: int64) = wr64 (lyrRegAddr m off) v
/// 64-bit register as two 32-bit accesses, low dword first (buses without 64-bit MMIO).
let regRd64Halves (m: MmioBase) (off: int<regoff>) : int64 =
    let lo = u32ToI64 (regRd32 m off)
    let hi = u32ToI64 (regRd32 m ((int off + 4) * 1<regoff>))
    lo ||| (hi <<< 32)
let regWr64Halves (m: MmioBase) (off: int<regoff>) (v: int64) =
    regWr32 m off (sx32 v)
    regWr32 m ((int off + 4) * 1<regoff>) (sx32 (v >>> 32))
/// A device address register (64-bit), whole or as halves; with low flag bits OR'ed in (xHCI ERDP/CRCR).
let regWrDma (m: MmioBase) (off: int<regoff>) (d: DmaAddr) = regWr64 m off (int64 d)
let regWrDmaHalves (m: MmioBase) (off: int<regoff>) (d: DmaAddr) = regWr64Halves m off (int64 d)
let regWrDmaFlagsHalves (m: MmioBase) (off: int<regoff>) (d: DmaAddr) (lowFlags: int) =
    regWr64Halves m off (int64 d ||| u32ToI64 lowFlags)
/// A sub-block (capability window, doorbell array, per-port block) at a computed offset.
let regSub (m: MmioBase) (off: int<regoff>) : MmioBase = (int64 m + int64 (int off)) * 1L<mmio>
/// A RawOverlay register-block record at a computed offset or at index*stride.
let regStruct<'T> (m: MmioBase) : 'T = structAt<'T> (int64 m)
let regStructAt<'T> (m: MmioBase) (stride: int<regoff>) (index: int) : 'T =
    structAt<'T> (int64 m + int64 (int stride) * int64 index)

// ---- ordering and spin hints ----------------------------------------------
/// Make descriptor/ring stores visible to the device before a doorbell or index publish.
let dmaWmb () = sfence ()
/// Order reads of device-written completions after the status read that announced them.
let dmaRmb () = mfence ()
/// The pause hint for poll loops.
let cpuRelax () = pause ()

// ---- polling with a deadline -----------------------------------------------
// Result of regWait32 (opaque: use the predicates).
[<Measure>] type waitres
let waitMatchedR : int<waitres> = 0<waitres>
let waitTimedOutR : int<waitres> = 1<waitres>
let waitGoneR : int<waitres> = 2<waitres>
let waitMatched (r: int<waitres>) = int r = 0
let waitTimedOut (r: int<waitres>) = int r = 1
/// The device answered all-ones: surprise removal or a dead link. Stop touching it.
let waitDeviceGone (r: int<waitres>) = int r = 2
/// Poll (cpuRelax) until (reg & mask) = value, the deadline passes, or the register reads all-ones.
let regWait32 (m: MmioBase) (off: int<regoff>) (mask: int) (value: int) (dl: Deadline) : int<waitres> =
    let mutable res = -1
    while res < 0 do
        let v = regRd32 m off
        if isOnes32 v && not (isOnes32 mask && isOnes32 value) then res <- 2
        elif sx32 (int64 (v &&& mask)) = sx32 (int64 value) then res <- 0
        elif deadlinePassed dl then res <- 1
        else cpuRelax ()
    res * 1<waitres>
/// xHCI/EHCI-style extended capabilities inside MMIO: dword list, id in bits 7:0, next (in dwords) in 15:8.
let regFindExtCap (m: MmioBase) (first: int<regoff>) (capId: int) : int<regoff> =
    let mutable off = int first
    let mutable found = 0
    let mutable guard = 256
    while off <> 0 && found = 0 && guard > 0 do
        let v = regRd32 m (off * 1<regoff>)
        if v &&& 255 = capId then found <- off
        else
            let next = (v >>> 8) &&& 255
            off <- if next = 0 then 0 else off + next * 4
        guard <- guard - 1
    found * 1<regoff>

// ---- I/O ports ---------------------------------------------------------------
type IoPort = int<ioport>
let ioPortOf (raw: int) : IoPort = raw * 1<ioport>
let ioRd8 (p: IoPort) (off: int<regoff>) : int = in8 (int p + int off)
let ioRd16 (p: IoPort) (off: int<regoff>) : int = in16 (int p + int off)
let ioRd32 (p: IoPort) (off: int<regoff>) : int = in32 (int p + int off)
let ioWr8 (p: IoPort) (off: int<regoff>) (v: int) = out8 (int p + int off) v
let ioWr16 (p: IoPort) (off: int<regoff>) (v: int) = out16 (int p + int off) v
let ioWr32 (p: IoPort) (off: int<regoff>) (v: int) = out32 (int p + int off) v

// ---- the console UART: the one place that names the console device --------
// A 16550-compatible UART at COM1. base.fs putc and the panic writers use these names; to move the
// console elsewhere change uartConsole (and uartTxReady for a different UART).
let uartConsole : IoPort = ioPortOf 0x3F8
let uartLsr = 5<regoff>
let uartThr = 0<regoff>
/// The transmit holding register is empty (a byte may be written).
let uartTxReady () : bool = (ioRd8 uartConsole uartLsr &&& 0x20) <> 0
/// Panic output: one byte, polled with a bounded spin, no lock and no hook, so it works from a fault
/// taken anywhere (even inside putc holding the line lock).
[<NoAlloc>]
let panicPutByte (c: int) : unit =
    let mutable spins = 100000
    while spins > 0 && not (uartTxReady ()) do spins <- spins - 1
    ioWr8 uartConsole uartThr c
/// Panic output: "0x" and 16 hex digits.
[<NoAlloc>]
let panicPutHex (v: int64) : unit =
    panicPutByte 48
    panicPutByte 120
    let mutable sh = 60
    while sh >= 0 do
        let d = int ((v >>> sh) &&& 0xFL)
        panicPutByte (if d < 10 then 48 + d else 87 + d)
        sh <- sh - 4

// ---- PCI configuration space ------------------------------------------------
// Bdf is opaque: (bus << 8) | (dev << 3) | fn behind bdfOf/bdfBus/bdfDev/bdfFn.
[<Measure>] type bdf
type Bdf = int<bdf>
let bdfOf (bus: int) (dev: int) (fn: int) : Bdf = (((bus &&& 255) <<< 8) ||| ((dev &&& 31) <<< 3) ||| (fn &&& 7)) * 1<bdf>
let bdfBus (b: Bdf) : int = (int b >>> 8) &&& 255
let bdfDev (b: Bdf) : int = (int b >>> 3) &&& 31
let bdfFn (b: Bdf) : int = int b &&& 7

// ECAM (from the ACPI MCFG) when the kernel has handed it over, else ports 0xCF8/0xCFC (first 256 bytes).
let mutable lyrHwEcamBase = 0L
let mutable lyrHwEcamBusEnd = -1
/// Kernel boot (pci.fs, after parsing MCFG): the ECAM window, already mapped.
let hwSetEcam (ecamBase: int64) (busEnd: int) =
    lyrHwEcamBase <- ecamBase
    lyrHwEcamBusEnd <- busEnd
let lyrHwEcamAddr (b: Bdf) (off: int<regoff>) : int64 =
    lyrHwEcamBase + (int64 (bdfBus b) <<< 20) + (int64 (bdfDev b) <<< 15) + (int64 (bdfFn b) <<< 12) + int64 (int off &&& 0xFFC)
let lyrHwCf8 (b: Bdf) (off: int<regoff>) : int =
    sx32 (2147483648L ||| (int64 (bdfBus b) <<< 16) ||| (int64 (bdfDev b) <<< 11) ||| (int64 (bdfFn b) <<< 8) ||| int64 (int off &&& 0xFC))
let pciRd32 (b: Bdf) (off: int<regoff>) : int =
    if lyrHwEcamBase <> 0L && bdfBus b <= lyrHwEcamBusEnd then rd32 (lyrHwEcamAddr b off)
    elif int off >= 256 then -1
    else
        out32 0xCF8 (lyrHwCf8 b off)
        in32 0xCFC
let pciWr32 (b: Bdf) (off: int<regoff>) (v: int) =
    if lyrHwEcamBase <> 0L && bdfBus b <= lyrHwEcamBusEnd then wr32 (lyrHwEcamAddr b off) v
    elif int off < 256 then
        out32 0xCF8 (lyrHwCf8 b off)
        out32 0xCFC v
let pciRd16 (b: Bdf) (off: int<regoff>) : int = lsr32 (pciRd32 b ((int off &&& 0xFFC) * 1<regoff>)) ((int off &&& 2) * 8) &&& 0xFFFF
let pciRd8 (b: Bdf) (off: int<regoff>) : int = lsr32 (pciRd32 b ((int off &&& 0xFFC) * 1<regoff>)) ((int off &&& 3) * 8) &&& 255
let pciWr16 (b: Bdf) (off: int<regoff>) (v: int) =
    let at = (int off &&& 0xFFC) * 1<regoff>
    let sh = (int off &&& 2) * 8
    let old = u32ToI64 (pciRd32 b at)
    let mask = ~~~(65535L <<< sh)
    pciWr32 b at (sx32 ((old &&& mask) ||| (int64 (v &&& 0xFFFF) <<< sh)))
/// Capability offset of capId (0 = absent); pciCapFindFrom continues after a previous hit (repeated ids).
let pciCapFindFrom (b: Bdf) (capId: int) (after: int<regoff>) : int<regoff> =
    if pciRd16 b 6<regoff> &&& 0x10 = 0 then 0<regoff>
    else
        let mutable ptr = if int after = 0 then pciRd8 b 0x34<regoff> &&& 0xFC else pciRd8 b ((int after + 1) * 1<regoff>) &&& 0xFC
        let mutable found = 0
        let mutable guard = 48
        while ptr <> 0 && found = 0 && guard > 0 do
            if pciRd8 b (ptr * 1<regoff>) = capId then found <- ptr
            else ptr <- pciRd8 b ((ptr + 1) * 1<regoff>) &&& 0xFC
            guard <- guard - 1
        found * 1<regoff>
let pciCapFind (b: Bdf) (capId: int) : int<regoff> = pciCapFindFrom b capId 0<regoff>
/// Command register: memory decode, I/O decode, bus mastering (each only turned on, never off).
let pciEnable (b: Bdf) (mem: bool) (io: bool) (busMaster: bool) =
    let cmd = pciRd16 b 4<regoff>
    let add = (if io then 1 else 0) ||| (if mem then 2 else 0) ||| (if busMaster then 4 else 0)
    pciWr16 b 4<regoff> (cmd ||| add)
let pciIntxDisable (b: Bdf) = pciWr16 b 4<regoff> (pciRd16 b 4<regoff> ||| 0x400)
