module ArchIrq

// ============================================================================
// x86_64 Interrupt Controller HAL: LAPIC/IOAPIC/IDT, one-shot timer, IPI/NMI,
// and MSI address/data encoding.
// ============================================================================

open Raw

let irqSave () : bool = irqSaveDisable ()
let irqRestore (enabled: bool) : unit = Stubs.irqRestore enabled
let irqInit () : unit = ioapicInit ()

/// x86_64 delivers vectors through the IDT directly; ack returns 0.
let irqAck () : int = 0

let irqEoi (_irq: int) : unit =
    wr32 0xFEE000B0L 0

let irqMask (gsi: int) : unit =
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let lo = ioapicRead (0x10 + idx * 2)
        ioapicWrite (0x10 + idx * 2) (lo ||| (1 <<< 16))

let irqUnmask (gsi: int) : unit =
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let lo = ioapicRead (0x10 + idx * 2)
        ioapicWrite (0x10 + idx * 2) (lo &&& ~~~(1 <<< 16))

let timerStop () : unit =
    wr32 0xFEE00380L 0

let timerArmNs (ns: int64) : unit =
    let freq = ArchHw.counterFreqHz ()
    if freq > 0L then
        let ticks = if ns <= 0L then 1L else (ns * (freq / 1000000L)) / 1000L
        let count = if ticks < 1L then 1 elif ticks > 2147483647L then 2147483647 else int ticks
        wr32 0xFEE00320L 48
        wr32 0xFEE00380L count

let sendIpi (targetApicId: int) (vector: int) : bool =
    let mutable polls = 100000
    while polls > 0 && (rd32 0xFEE00300L &&& 0x1000) <> 0 do
        pause ()
        polls <- polls - 1
    if polls = 0 then false
    else
        wr32 0xFEE00310L ((targetApicId &&& 255) <<< 24)
        wr32 0xFEE00300L (0x4000 ||| (vector &&& 255))
        true

[<NoAlloc>]
let sendNmi (targetApicId: int) : bool =
    let mutable polls = 100000
    while polls > 0 && (rd32 0xFEE00300L &&& 0x1000) <> 0 do
        pause ()
        polls <- polls - 1
    if polls = 0 then false
    else
        wr32 0xFEE00310L ((targetApicId &&& 255) <<< 24)
        wr32 0xFEE00300L 0x4400
        true

/// x86 APIC MSI address and data words for PCI MSI / MSI-X programming.
let msiAddress (cpuId: int) : int64 =
    0xFEE00000L ||| (int64 (cpuId &&& 255) <<< 12)

let msiData (vector: int) : int =
    vector &&& 255
