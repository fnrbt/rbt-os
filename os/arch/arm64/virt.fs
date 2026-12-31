/// First F# code on the QEMU arm64 `virt` machine. virt.S enters `arm_boot` with the MMU off and
/// interrupts masked. Nothing here may use the heap, strings or module state: there is no runtime.
module ArmVirt

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private PageSize = 4096UL

// PL011 registers.
[<Literal>]
let private DR = 0x00
[<Literal>]
let private FR = 0x18
[<Literal>]
let private IBRD = 0x24
[<Literal>]
let private FBRD = 0x28
[<Literal>]
let private LCRH = 0x2C
[<Literal>]
let private CR = 0x30
[<Literal>]
let private IMSC = 0x38
[<Literal>]
let private ICR = 0x44
[<Literal>]
let private Busy = 0x08
[<Literal>]
let private TxFull = 0x20

/// Wait, for a bounded number of reads, until the FR bits in `mask` clear.
let waitClear (uart: MmioBase) (mask: int) : bool =
    let mutable spins = 1000000
    while spins > 0 && (mmioRd32 uart FR &&& mask) <> 0 do
        spins <- spins - 1
    spins > 0

/// 115200 8N1 from the 24 MHz virt clock: 24000000 / (16 * 115200) = 13 + 1/64.
let private uartInit (uart: MmioBase) : bool =
    waitClear uart Busy
    && (mmioWr32 uart CR 0
        mmioWr32 uart LCRH 0        // flush the FIFOs
        mmioWr32 uart IMSC 0
        mmioWr32 uart ICR 0x7FF
        mmioWr32 uart IBRD 13
        mmioWr32 uart FBRD 1
        mmioWr32 uart LCRH 0x70     // 8 bits, FIFOs on; also latches the divisors
        mmioWr32 uart CR 0x101      // UART and transmitter on
        true)

let put (uart: MmioBase) (c: byte) : bool =
    waitClear uart TxFull
    && (mmioWr32 uart DR (int c)
        true)

/// Console-agnostic byte output dispatching through ArmHal (PL011, Apple S5L, QCOM GENI, DW-APB 8250).
let putConsole (kind: uint64) (baseAddr: uint64) (c: byte) : bool =
    ArmHal.consolePutByte kind baseAddr c

let private putTextKind (kind: uint64) (baseAddr: uint64) (a: byte) (b: byte) (c: byte) (d: byte) (e: byte) : bool =
    putConsole kind baseAddr a
    && putConsole kind baseAddr b
    && putConsole kind baseAddr c
    && (d = 0uy || putConsole kind baseAddr d)
    && (e = 0uy || putConsole kind baseAddr e)

let private putHexKind (kind: uint64) (baseAddr: uint64) (value: uint64) : bool =
    let mutable shift = 60
    while shift > 0 && (value >>> shift) = 0UL do
        shift <- shift - 4
    let mutable ok = true
    while ok && shift >= 0 do
        let digit = int ((value >>> shift) &&& 15UL)
        ok <- putConsole kind baseAddr (byte (if digit < 10 then 48 + digit else 87 + digit))
        shift <- shift - 4
    ok

/// Three to five characters: 0uy for `d` or `e` is padding and is not sent.
let private putText (uart: MmioBase) (a: byte) (b: byte) (c: byte) (d: byte) (e: byte) : bool =
    put uart a
    && put uart b
    && put uart c
    && (d = 0uy || put uart d)
    && (e = 0uy || put uart e)

/// Lowercase hex without leading zeros.
let private putHex (uart: MmioBase) (value: uint64) : bool =
    let mutable shift = 60
    while shift > 0 && (value >>> shift) = 0UL do
        shift <- shift - 4
    let mutable ok = true
    while ok && shift >= 0 do
        let digit = int ((value >>> shift) &&& 15UL)
        ok <- put uart (byte (if digit < 10 then 48 + digit else 87 + digit))
        shift <- shift - 4
    ok

let private report (kind: uint64) (activeBase: uint64) (uartBase: uint64) (ram: uint64) (size: uint64) (cpus: uint64) : bool =
    putTextKind kind activeBase 'R'B 'B'B 'T'B ' 'B 0uy
    && putTextKind kind activeBase 'a'B 'r'B 'm'B '6'B '4'B
    && putTextKind kind activeBase ' 'B 'u'B 'a'B 'r'B 't'B
    && putConsole kind activeBase '='B
    && putHexKind kind activeBase uartBase
    && putTextKind kind activeBase ' 'B 'r'B 'a'B 'm'B '='B
    && putHexKind kind activeBase ram
    && putTextKind kind activeBase ' 'B 's'B 'i'B 'z'B 'e'B
    && putConsole kind activeBase '='B
    && putHexKind kind activeBase size
    && putTextKind kind activeBase ' 'B 'c'B 'p'B 'u'B 's'B
    && putConsole kind activeBase '='B
    && putHexKind kind activeBase cpus
    && putTextKind kind activeBase ' 'B 'p'B 'a'B 'g'B 0uy
    && putTextKind kind activeBase 'e'B 's'B '='B 0uy 0uy
    && putHexKind kind activeBase (size / PageSize)
    && putConsole kind activeBase '\n'B
    && ArmHal.consoleFlush kind activeBase

/// A nonempty page-aligned range that does not wrap.
let private validRange (start: uint64) (size: uint64) : bool =
    start <> 0UL
    && size >= PageSize
    && ((start ||| size) &&& (PageSize - 1UL)) = 0UL
    && start <= 0xFFFFFFFFFFFFFFFFUL - size

/// 0: reported a valid platform; virt.S powers off. Anything else parks the CPU:
/// 1 no usable UART in the device tree, 2 the UART does not respond, 3 invalid RAM or CPUs (the
/// line then shows the values that were found).
/// Only on 0 are the platform values stored at `bootInfo`, which must be writable and 8-byte
/// aligned: +0 device tree, +8 UART base, +16 RAM base, +24 RAM size, +32 CPU count.
[<NoAllocSysV("arm_boot")>]
let virtBoot (dtb: uint64) (bootInfo: uint64) : uint64 =
    let consoleKind = ArmFdtRanges.detectConsoleKind dtb DtbLimit
    let consoleBase = ArmFdtRanges.detectConsoleBase dtb DtbLimit
    let consoleSize = ArmFdtRanges.detectConsoleSize dtb DtbLimit
    let pl011Base = ArmPlatform.uartBase dtb DtbLimit
    let pl011Size = ArmPlatform.uartSize dtb DtbLimit
    let activeKind = if consoleKind <> ArmFdtRanges.ConsoleNone then consoleKind else ArmFdtRanges.ConsolePl011
    let activeBase = if consoleBase <> 0UL then consoleBase else pl011Base
    let activeSize = if consoleBase <> 0UL then consoleSize else pl011Size
    if not (validRange activeBase activeSize) then 1UL
    else
        let consoleClk = ArmFdtRanges.detectConsoleClock dtb DtbLimit
        let irqKind = ArmFdtRanges.detectIrqChipKind dtb DtbLimit
        let irqBase = ArmFdtRanges.detectIrqChipBase dtb DtbLimit
        let ram = ArmPlatform.ramBase dtb DtbLimit
        let size = ArmPlatform.ramSize dtb DtbLimit
        let cpus = ArmPlatform.cpuCount dtb DtbLimit
        if not (ArmHal.consoleInitWithClock activeKind activeBase consoleClk && report activeKind activeBase activeBase ram size cpus) then 2UL
        elif not (validRange ram size) || cpus = 0UL then 3UL
        else
            let info = kptrOf (int64 bootInfo)
            kWr64 info 0<bytes> (int64 dtb)
            kWr64 info 8<bytes> (int64 activeBase)
            kWr64 info 16<bytes> (int64 ram)
            kWr64 info 24<bytes> (int64 size)
            kWr64 info 32<bytes> (int64 cpus)
            kWr64 info 0xD00<bytes> (int64 activeKind)
            kWr64 info 0xD08<bytes> (int64 activeBase)
            kWr64 info 0xD10<bytes> (int64 irqKind)
            kWr64 info 0xD18<bytes> (int64 irqBase)
            0UL

/// Console-agnostic boot-info helpers (work on PL011, Apple S5L UART, GENI, DW-APB 8250).
let private putInfoKind (kind: uint64) (baseAddr: uint64) (info: KPtr) (off: int<bytes>) : bool =
    putHexKind kind baseAddr (uint64 (kRd64 info off))

let private putNextInfoKind (kind: uint64) (baseAddr: uint64) (info: KPtr) (off: int<bytes>) : bool =
    putConsole kind baseAddr ' 'B && putInfoKind kind baseAddr info off

let private putInfoWordsKind (kind: uint64) (baseAddr: uint64) (info: KPtr) (first: int<bytes>) (last: int<bytes>) : bool =
    let mutable off = first
    let mutable ok = true
    while ok && off <= last do
        ok <- putNextInfoKind kind baseAddr info off
        off <- off + 8<bytes>
    ok

[<Literal>]
let private Epoch = 0xB00<bytes>
[<Literal>]
let private Endpoint = 0x1B8<bytes>
[<Literal>]
let private ClientArg = 0x1B0<bytes>
[<Literal>]
let private GrantSeed = 0x1C0<bytes>
[<Literal>]
let private Stopped = 0xB38<bytes>
[<Literal>]
let private HostNonce = 0xBA0<bytes>
[<Literal>]
let private DesktopChallenge = 0xE00<bytes>

/// The nonce is private to this boot. Vary both the scalar request and the page contents on
/// restart, without telling the receiving service either answer. Challenge zero is reserved.
let private setRequest (info: KPtr) (nonce: uint64) (restart: bool) : unit =
    let low = nonce &&& 0xFFFFFFFFUL
    let high = nonce >>> 32
    let change = if restart then 0x80000000UL else 0UL
    let request = (if low = 0UL then high else low) ^^^ change
    kWr64 info ClientArg (if request = 0UL then 1L else int64 request)
    kWr64 info GrantSeed (int64 (high ^^^ change))

/// Bind the prepared address spaces to the same endpoint authority as on the previous launch.
/// Never reset its counters: a ticket supplied by an earlier occupant must stay invalid even
/// when both the caller's tag and its physical storage are reused.
let bindUsers (bootInfo: uint64) (endpointState: uint64) (nonce: uint64) : bool =
    let info = kptrOf (int64 bootInfo)
    let epoch = uint64 (kRd64 info Epoch)
    if nonce = 0UL || not (validRange endpointState PageSize) || kRd64 info Stopped <> 0L
       || (epoch <> 0UL && uint64 (kRd64 info Endpoint) <> endpointState)
       || not (ArmInterrupt.canLaunch bootInfo endpointState (epoch + 1UL)) then false
    else
        kWr64 info Endpoint (int64 endpointState)
        kWr64 info Epoch (int64 (epoch + 1UL))
        kWr64 info HostNonce (int64 nonce)
        setRequest info nonce (epoch <> 0UL)
        true

/// Start the OUT line. The console service sends its 24 digits: 16 received by scalar IPC,
/// then the 8 digest digits of the granted page. Stage 2 ends the line.
[<NoAllocSysV("arm_ipc_launch")>]
let ipcLaunch (bootInfo: uint64) (endpointState: uint64) : uint64 =
    let info = kptrOf (int64 bootInfo)
    let uartBase = uint64 (kRd64 info 8<bytes>)
    let kind =
        let k = uint64 (kRd64 info 0xD00<bytes>)
        if k <> 0UL then k else ArmFdtRanges.ConsolePl011
    if uartBase = 0UL then 0UL
    else
        let dtb = uint64 (kRd64 info 0<bytes>)
        let deskCh = uint64 (kRd64 info DesktopChallenge)
        let rawNonce = ArmPlatform.blkFixture dtb DtbLimit
        let nonce =
            if deskCh <> 0UL then deskCh
            elif rawNonce <> 0UL then rawNonce
            elif ArmPlatform.desktopMode dtb DtbLimit <> 0UL then 0x4D314445534B544FUL
            elif ArmAppleSoc.isAppleSoc dtb <> 0UL then 0x4150504C454D3131UL
            else 0UL
        if bindUsers bootInfo endpointState nonce && putTextKind kind uartBase 'O'B 'U'B 'T'B ' 'B 0uy
        then 1UL else 0UL

/// Returns 1UL for interactive desktop (`rbt.desktop=1`), 2UL for desktop QA mode (`rbt.desktop=2`), else 0UL.
[<NoAllocSysV("arm_desktop_mode")>]
let desktopMode (dtb: uint64) : uint64 =
    ArmPlatform.desktopMode dtb DtbLimit

/// Returns 1UL if a host block/net fixture token (`rbt.blk_fixture=...`) was provided in bootargs.
[<NoAllocSysV("arm_has_blk_fixture")>]
let hasBlkFixture (dtb: uint64) : uint64 =
    if ArmPlatform.blkFixture dtb DtbLimit <> 0UL then 1UL else 0UL

/// Export free RAM runs from `memoryState` into `memmapBuf` (48-byte EFI descriptors)
/// and populate version-3 `bootInfo` fields (+0x38, +0x50/+0x58/+0x60, +0x80/+0x88, +0xD88/+0xD90)
/// so shared `os/rt_boot.fs` and `os/page.fs` (`pageInit ()`) own all remaining RAM.
/// Reserves 256 pages (1 MiB) in `ArmPages` for dynamic ARM64 L2/L3 page tables.
[<NoAllocSysV("arm_export_efi_memmap")>]
let exportEfiMemmap (memoryState: uint64) (bootInfo: uint64) (memmapBuf: uint64) (imageStart: uint64) (imageEnd: uint64) : uint64 =
    if memoryState = 0UL || bootInfo = 0UL || memmapBuf = 0UL then 0UL
    else
        let reserve = ArmPages.allocPages memoryState 256UL
        let count = ArmPages.exportEfiMemmap memoryState memmapBuf 64UL
        if reserve <> 0UL then ArmPages.releasePages memoryState reserve 256UL |> ignore
        let info = kptrOf (int64 bootInfo)
        kWr64 info 0x38<bytes> 3L                          // version 3
        kWr64 info 0x50<bytes> (int64 memmapBuf)           // MemMapK
        kWr64 info 0x58<bytes> (int64 count)               // MemMapCount
        kWr64 info 0x60<bytes> 48L                         // MemDescBytes
        kWr64 info 0x80<bytes> (int64 imageStart)          // ImageBase
        kWr64 info 0x88<bytes> (int64 (imageEnd - imageStart))
        // QEMU virt PL031 RTC (0x09010000) and fw_cfg MMIO (0x09020000) when not Apple SoC
        let irqKind = uint64 (kRd64 info 0xD10<bytes>)
        if irqKind <> ArmFdtRanges.IrqAppleAic then
            kWr64 info 0xD88<bytes> 0x09020000L
            kWr64 info 0xD90<bytes> 0x09010000L
        else
            kWr64 info 0xD88<bytes> 0L
            kWr64 info 0xD90<bytes> 0L
        count

[<NoAllocSysV("arm_pages_bridge_alloc")>]
let pagesBridgeAlloc (memoryState: uint64) (count: uint64) : uint64 =
    if memoryState = 0UL || count = 0UL then 0UL
    else ArmPages.allocPages memoryState count

[<NoAllocSysV("arm_pages_bridge_free")>]
let pagesBridgeFree (memoryState: uint64) (phys: uint64) (count: uint64) : uint64 =
    if memoryState = 0UL || phys = 0UL || count = 0UL then 0UL
    elif ArmPages.releasePages memoryState phys count then 1UL
    else 0UL

let private putConsoleName (kind: uint64) (baseAddr: uint64) (ck: uint64) : bool =
    if ck = ArmFdtRanges.ConsolePl011 then putTextKind kind baseAddr 'p'B 'l'B '0'B '1'B '1'B
    elif ck = ArmFdtRanges.ConsoleAppleS5l then putTextKind kind baseAddr 's'B '5'B 'l'B 0uy 0uy
    elif ck = ArmFdtRanges.ConsoleQualcommGeni then putTextKind kind baseAddr 'g'B 'e'B 'n'B 'i'B 0uy
    elif ck = ArmFdtRanges.ConsoleDw8250 then putTextKind kind baseAddr '8'B '2'B '5'B '0'B 0uy
    else putTextKind kind baseAddr 'n'B 'o'B 'n'B 'e'B 0uy

let private putIrqName (kind: uint64) (baseAddr: uint64) (ik: uint64) : bool =
    if ik = ArmFdtRanges.IrqGicV3 then putTextKind kind baseAddr 'g'B 'i'B 'c'B 'v'B '3'B
    elif ik = ArmFdtRanges.IrqGicV2 then putTextKind kind baseAddr 'g'B 'i'B 'c'B 'v'B '2'B
    elif ik = ArmFdtRanges.IrqAppleAic then putTextKind kind baseAddr 'a'B 'i'B 'c'B 0uy 0uy
    else putTextKind kind baseAddr 'n'B 'o'B 'n'B 'e'B 0uy

/// The line for one stage (eight lines for stage 2, after ending the OUT line; two for stage 4),
/// without the last newline. Dispatches through ArmHal for PL011 / Apple S5L / GENI / DW-8250.
let private putStage (kind: uint64) (baseAddr: uint64) (info: KPtr) (stage: uint64) (value: uint64) : bool =
    if stage = 1UL then
        putTextKind kind baseAddr 'M'B 'E'B 'M'B ' 'B 0uy
        && putHexKind kind baseAddr value
        && putNextInfoKind kind baseAddr info 0x100<bytes>
        && putNextInfoKind kind baseAddr info 0x110<bytes>
        && putNextInfoKind kind baseAddr info 0x120<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr '['B 'H'B 'A'B 'L'B ']'B
        && putTextKind kind baseAddr ' 'B 'c'B 'o'B 'n'B 's'B
        && putTextKind kind baseAddr 'o'B 'l'B 'e'B '='B 0uy
        && putConsoleName kind baseAddr (uint64 (kRd64 info 0xD00<bytes>))
        && putTextKind kind baseAddr ' 'B 'i'B 'r'B 'q'B '='B
        && putIrqName kind baseAddr (uint64 (kRd64 info 0xD10<bytes>))
        && putTextKind kind baseAddr ' 'B 'g'B 'r'B 'a'B 'n'B
        && putTextKind kind baseAddr 'u'B 'l'B 'e'B '='B 0uy
        && (if uint64 (kRd64 info 0xD20<bytes>) = 16384UL then putTextKind kind baseAddr '1'B '6'B 'k'B 0uy 0uy
            else putConsole kind baseAddr '4'B && putConsole kind baseAddr 'k'B)
        && putTextKind kind baseAddr ' 'B 't'B 't'B 'b'B 'r'B
        && putConsole kind baseAddr '1'B && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD30<bytes>
        && putTextKind kind baseAddr ' 'B 'p'B 'a'B 'r'B '='B
        && putInfoKind kind baseAddr info 0xD38<bytes>
        && putTextKind kind baseAddr ' 'B 't'B 'c'B 'r'B '='B
        && putInfoKind kind baseAddr info 0xD28<bytes>
    elif stage = 2UL then
        putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'I'B 'R'B 'Q'B ' 'B 0uy
        && putHexKind kind baseAddr value
        && putNextInfoKind kind baseAddr info 0x208<bytes>
        && putNextInfoKind kind baseAddr info 0x210<bytes>
        && putNextInfoKind kind baseAddr info 0x218<bytes>
        && putNextInfoKind kind baseAddr info 0x220<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'E'B 'L'B '0'B 0uy 0uy
        && putInfoWordsKind kind baseAddr info 0x180<bytes> 0x1A8<bytes>
        && putInfoWordsKind kind baseAddr info 0x258<bytes> 0x280<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'A'B 'B'B 'T'B 0uy 0uy
        && putInfoWordsKind kind baseAddr info 0x288<bytes> 0x2D0<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'I'B 'P'B 'C'B 0uy 0uy
        && putInfoWordsKind kind baseAddr info 0x400<bytes> 0x4A8<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'G'B 'R'B 'A'B 'N'B 'T'B
        && putInfoWordsKind kind baseAddr info 0x500<bytes> 0x528<bytes>
        && putInfoWordsKind kind baseAddr info 0x600<bytes> 0x698<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'M'B 'E'B 'L'B '0'B 0uy
        && putInfoWordsKind kind baseAddr info 0x908<bytes> 0x940<bytes>
        && putInfoWordsKind kind baseAddr info 0x948<bytes> 0x9B8<bytes>
        && putInfoWordsKind kind baseAddr info 0x9C8<bytes> 0xA38<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'I'B 'M'B 'G'B 'S'B 0uy
        && putInfoWordsKind kind baseAddr info 0xC00<bytes> 0xC28<bytes>
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'M'B 'I'B 'P'B 'C'B 0uy
        && putInfoWordsKind kind baseAddr info 0xA48<bytes> 0xAA0<bytes>
    elif stage = 3UL then
        putTextKind kind baseAddr 'S'B 'M'B 'P'B ' 'B 0uy
        && putInfoKind kind baseAddr info 0x300<bytes>
        && putNextInfoKind kind baseAddr info 0x308<bytes>
        && putNextInfoKind kind baseAddr info 0x310<bytes>
        && putNextInfoKind kind baseAddr info 0x320<bytes>
        && putNextInfoKind kind baseAddr info 0x328<bytes>
    elif stage = 4UL then
        putTextKind kind baseAddr 'G'B 'C'B ' 'B 0uy 0uy
        && putHexKind kind baseAddr (value >>> 32)
        && putConsole kind baseAddr ' 'B
        && putHexKind kind baseAddr (value &&& 0xFFFFFFFFUL)
        && putConsole kind baseAddr '\n'B
        && putTextKind kind baseAddr 'S'B 'W'B 'I'B 'T'B 'C'B
        && putConsole kind baseAddr 'H'B
        && putInfoWordsKind kind baseAddr info 0x860<bytes> 0x8C0<bytes>
    elif stage = 5UL then
        putTextKind kind baseAddr 'B'B 'L'B 'K'B ' 'B 0uy && putHexKind kind baseAddr value
    elif stage = 6UL then
        putTextKind kind baseAddr 'N'B 'E'B 'T'B ' 'B 0uy && putHexKind kind baseAddr value
    elif stage = 7UL then
        putTextKind kind baseAddr 'G'B 'P'B 'U'B ' 'B 0uy && putHexKind kind baseAddr value
    elif stage = 10UL then
        putTextKind kind baseAddr '['B 'P'B 'C'B 'I'B 'E'B
        && putTextKind kind baseAddr ']'B ' 'B 'e'B 'c'B 'a'B
        && putConsole kind baseAddr 'm'B && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD60<bytes>
        && putTextKind kind baseAddr ' 'B 's'B 'i'B 'z'B 'e'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD68<bytes>
        && putTextKind kind baseAddr ' 'B 'm'B 'm'B 'i'B 'o'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD70<bytes>
        && putTextKind kind baseAddr ' 'B 'm'B 'm'B 'i'B 'o'B
        && putTextKind kind baseAddr 's'B 'i'B 'z'B 'e'B '='B
        && putInfoKind kind baseAddr info 0xD78<bytes>
        && putTextKind kind baseAddr ' 'B 'd'B 'e'B 'v'B 's'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD80<bytes>
        && putTextKind kind baseAddr ' 'B 'h'B 'o'B 's'B 't'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD88<bytes>
        && putTextKind kind baseAddr ' 'B 'v'B 'p'B 'c'B 'i'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD90<bytes>
        && putTextKind kind baseAddr ' 'B 'i'B 'n'B 'p'B 'u'B
        && putConsole kind baseAddr 't'B && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info 0xD98<bytes>
        && putTextKind kind baseAddr ' 'B 'i'B 'n'B 'p'B 'u'B
        && putTextKind kind baseAddr 't'B 'o'B 'k'B '='B 0uy
        && putInfoKind kind baseAddr info 0xDA0<bytes>
        && putTextKind kind baseAddr ' 'B 'e'B 'v'B '='B 0uy
        && putInfoKind kind baseAddr info 0xDA8<bytes>
    elif stage = 12UL then
        putTextKind kind baseAddr '['B 'A'B 'P'B 'P'B 'L'B
        && putTextKind kind baseAddr 'E'B ']'B ' 'B 'a'B 'i'B
        && putTextKind kind baseAddr 'c'B '2'B '='B 0uy 0uy
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleAicV2
        && putTextKind kind baseAddr ' 'B 'd'B 'a'B 'r'B 't'B
        && putConsole kind baseAddr '2'B && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleDartT8110
        && putTextKind kind baseAddr ' 'B 'r'B 't'B 'k'B 'i'B
        && putConsole kind baseAddr 't'B && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleRtkit
        && putTextKind kind baseAddr ' 'B 'v'B 'i'B 'd'B '='B
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleNvmeVid
        && putTextKind kind baseAddr ' 'B 'n'B 'v'B 'm'B 'e'B
        && putTextKind kind baseAddr 'r'B 'w'B '='B 0uy 0uy
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleNvmeRw
        && putTextKind kind baseAddr ' 'B 'i'B 'r'B 'q'B 's'B
        && putConsole kind baseAddr '='B
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleAicIrqs
        && putTextKind kind baseAddr ' 'B 'f'B 'b'B '='B 0uy
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleFbOk
        && putTextKind kind baseAddr ' 'B 's'B 'm'B 'c'B '='B
        && putInfoKind kind baseAddr info ArmAppleSoc.InfoAppleSmcKeys
    else
        (stage <> 0x82UL || putConsole kind baseAddr '\n'B)
        && putTextKind kind baseAddr 'E'B 'R'B 'R'B ' 'B 0uy
        && putHexKind kind baseAddr stage
        && putConsole kind baseAddr ' 'B
        && putHexKind kind baseAddr (if stage = 0x83UL then uint64 (kRd64 info 0x330<bytes>) else value)

/// Print one stage line on the UART that arm_boot recorded, and wait until it has been sent.
/// 0: printed. 1 no UART recorded, 2 the UART does not respond, 3 unknown stage (after its ERR line).
[<NoAllocSysV("arm_report")>]
let stageReport (bootInfo: uint64) (stage: uint64) (value: uint64) : uint64 =
    let info = kptrOf (int64 bootInfo)
    let uartBase = uint64 (kRd64 info 8<bytes>)
    let kind =
        let k = uint64 (kRd64 info 0xD00<bytes>)
        if k <> 0UL then k else ArmFdtRanges.ConsolePl011
    if uartBase = 0UL then 1UL
    else
        if not (putStage kind uartBase info stage value && putConsole kind uartBase '\n'B && ArmHal.consoleFlush kind uartBase) then 2UL
        elif stage = 0UL || (stage > 7UL && stage <> 10UL && stage <> 12UL) then 3UL
        else 0UL

/// Called by the boot dispatcher, not by the exit system call.
[<NoAllocSysV("arm_finish_users")>]
let finishUsers (bootInfo: uint64) (stage: uint64) (ticks: uint64) : uint64 =
    let info = kptrOf (int64 bootInfo)
    // Snapshot live EL0 TTBR0s and zero-copy Grant PA before release zeroes them.
    kWr64 info 0xE28<bytes> (kRd64 info 0x500<bytes>)
    kWr64 info 0xE30<bytes> (kRd64 info 0x180<bytes>)
    kWr64 info 0xE38<bytes> (kRd64 info 0x188<bytes>)
    let printed = stageReport bootInfo stage ticks
    if ArmInterrupt.reap bootInfo <> 1UL then stageReport bootInfo 0x8AUL 1UL
    else
        kWr64 info Stopped 1L
        if ArmUserSpace.release bootInfo <> 1UL then stageReport bootInfo 0x8AUL 2UL
        elif printed <> 0UL then printed
        else
            setRequest info (uint64 (kRd64 info HostNonce)) false
            let uartBase = uint64 (kRd64 info 8<bytes>)
            let kind =
                let k = uint64 (kRd64 info 0xD00<bytes>)
                if k <> 0UL then k else ArmFdtRanges.ConsolePl011
            let endpoint = uint64 (kRd64 info Endpoint)
            if putTextKind kind uartBase 'R'B 'E'B 'A'B 'P'B 0uy
               && putNextInfoKind kind uartBase info Epoch
               && putConsole kind uartBase ' 'B && putHexKind kind uartBase (ArmEndpoint.generation endpoint)
               && putConsole kind uartBase ' 'B && putHexKind kind uartBase (ArmGrant.generation bootInfo)
               && putInfoWordsKind kind uartBase info 0xB28<bytes> 0xB30<bytes>
               && putInfoWordsKind kind uartBase info 0xB40<bytes> 0xB68<bytes>
               && putConsole kind uartBase '\n'B
               && putTextKind kind uartBase '['B 'T'B 'L'B 'S'B ']'B
               && putTextKind kind uartBase ' 'B 't'B 'p'B 'i'B 'd'B
               && putTextKind kind uartBase 'r'B '0'B '='B 0uy 0uy
               && putInfoKind kind uartBase info 0xD48<bytes>
               && putTextKind kind uartBase ' 'B 't'B 'p'B 'i'B 'd'B
               && putTextKind kind uartBase 'r'B '1'B '='B 0uy 0uy
               && putInfoKind kind uartBase info 0xD50<bytes>
               && putTextKind kind uartBase ' 'B 'c'B 'h'B 'e'B 'c'B
               && putTextKind kind uartBase 'k'B 's'B '='B 0uy 0uy
               && putInfoKind kind uartBase info 0xD58<bytes>
               && putTextKind kind uartBase ' 'B 'a'B 's'B 'i'B 'd'B
               && putTextKind kind uartBase '_'B 't'B 'l'B 'b'B 'i'B
               && putConsole kind uartBase '='B
               && putInfoKind kind uartBase info 0xD40<bytes>
               && putConsole kind uartBase '\n'B && ArmHal.consoleFlush kind uartBase then 0UL else 2UL
