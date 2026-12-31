module ArchBoot

// ============================================================================
// x86_64 Boot Handoff HAL: UEFI memory map, GOP framebuffer, ACPI RSDP,
// and native VMM boot-info page facts (wraps os/rt_boot.fs).
// ============================================================================

let archBootInit () : unit = ()

let bootPage () : KPtr = kptrOf (rtBootPage ())

let ramBase () : PAddr = paddrOf 0L

let ramSize () : int64<bytes> =
    let mutable total = 0L
    let n = bootMemDescCount ()
    let mutable i = 0
    while i < n do
        if bootMemDescType i = 7 then
            total <- total + bootMemDescPages i * 4096L
        i <- i + 1
    total * 1L<bytes>

let cpuCount () : int = bootCpuCount ()
let dtbAddr () : PAddr = paddrOf 0L
let rsdpAddr () : PAddr = bootRsdp ()
let fbBase () : PAddr = bootGopFb ()
let fbWidth () : int<px> = bootGopW ()
let fbHeight () : int<px> = bootGopH ()
let fbStride () : int<bytes> = bootGopStride ()
let consoleKind () : int = 1
let consoleBase () : PAddr = paddrOf 0x3F8L
let irqChipKind () : int = 1
let irqChipBase () : PAddr = paddrOf 0xFEE00000L
