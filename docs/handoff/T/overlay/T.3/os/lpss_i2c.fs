[<AutoOpen>]
module LpssI2c

// ============================================================================
// Intel LPSS I2C controller (Synopsys DesignWare I2C core behind the LPSS
// PCI function, e.g. ADL-P 8086:51E8). Master mode, polled transfers:
//   PCI: D0, memory decode + bus master, BAR0 (4 KiB) identity-mapped
//   LPSS private (BAR0 + 0x200): RESETS 0x204 (bits 0-1 function, bit 2
//   iDMA), REMAP_ADDR 0x240/0x244, CAPS 0x2fc
//   DW core: CON/TAR/DATA_CMD, FS HCNT/LCNT, SDA_HOLD, FIFO levels,
//   RAW_INTR_STAT (TX_ABRT bit 6, STOP_DET bit 9), TX_ABRT_SOURCE
// One transfer = optional write phase then optional read phase (repeated
// START between them, STOP after the last byte), like an i2c_msg pair.
//
// int32-clean (os/addr.fs): the register window is a MmioBase, the read
// buffer a KPtr (i2cRBufK). i2cRBuf is its LEGACY int twin for the
// not-yet-ported consumers (i2c_hid.fs, elan_i2c.fs); it goes when they move
// to i2cRBufK.
// ============================================================================

let DW_CON = 0x00
let DW_TAR = 0x04
let DW_DATA_CMD = 0x10
let DW_SS_HCNT = 0x14
let DW_SS_LCNT = 0x18
let DW_FS_HCNT = 0x1C
let DW_FS_LCNT = 0x20
let DW_INTR_MASK = 0x30
let DW_RAW_INTR_STAT = 0x34
let DW_RX_TL = 0x38
let DW_TX_TL = 0x3C
let DW_CLR_INTR = 0x40
let DW_CLR_TX_ABRT = 0x54
let DW_CLR_STOP_DET = 0x60
let DW_ENABLE = 0x6C
let DW_STATUS = 0x70
let DW_TXFLR = 0x74
let DW_RXFLR = 0x78
let DW_SDA_HOLD = 0x7C
let DW_TX_ABRT_SOURCE = 0x80
let DW_ENABLE_STATUS = 0x9C
let DW_COMP_PARAM_1 = 0xF4
let DW_COMP_VERSION = 0xF8
let DW_COMP_TYPE = 0xFC
let LPSS_RESETS = 0x204
let LPSS_REMAP_LO = 0x240
let LPSS_REMAP_HI = 0x244
let LPSS_CAPS = 0x2FC

let mutable i2cBar = mmioOf 0L  // BAR0 (identity-mapped), 0 = no controller
let mutable lpssFound = 0       // 1 = an LPSS I2C function was found
let mutable i2cBus = 0
let mutable i2cDev = 0
let mutable i2cFunc = 0
let mutable i2cDevId = 0
let mutable i2cFifo = 16        // TX/RX FIFO depth from COMP_PARAM_1
let mutable i2cAborts = 0
let mutable i2cTimeouts = 0
let mutable i2cXfers = 0
let mutable i2cLastAbort = 0

let i2cRd (off: int) = mmioRd32 i2cBar off
let i2cWr (off: int) (v: int) = mmioWr32 i2cBar off v

// map a controller's register window (BAR or ACPI Memory32Fixed)
let i2cMapMmio (p: PAddr) (bytes: int) : MmioBase =
    let _ = paddrMapRange p bytes
    mmioOf (int64 p)

// the transfer read buffer: 2 pages outside the GC heap
let mutable i2cRBufK = kptrNull
let mutable i2cRBuf = 0           // LEGACY int twin of i2cRBufK
let i2cAllocRBuf () =
    i2cRBufK <- pageAllocContiguousK 2
    i2cRBuf <- int (int64 i2cRBufK)
// point the transfer reads at another buffer (e.g. a report descriptor copy)
let i2cSetRBuf (k: KPtr) =
    i2cRBufK <- k
    i2cRBuf <- int (int64 k)

// LPSS I2C PCI device IDs (Linux intel-lpss-pci, I2C functions)
[<Immutable>]
let lpssI2cIds : int[] = [|
    0x51E8; 0x51E9; 0x51EA; 0x51EB; 0x51C5; 0x51C6; 0x51D8; 0x51D9    // Alder Lake-P
    0xA0E8; 0xA0E9; 0xA0EA; 0xA0EB; 0xA0C5; 0xA0C6; 0xA0D8; 0xA0D9    // Tiger Lake-LP
    0x7E50; 0x7E51; 0x7E78; 0x7E79; 0x7E7A; 0x7E7B                    // Meteor Lake-P
    0x7ACC; 0x7ACD; 0x7ACE; 0x7ACF; 0x7AFC; 0x7AFD |]                  // Alder Lake-S

let lpssIsI2cId (did: int) =
    let mutable hit = 0
    let mutable i = 0
    while i < Array.length lpssI2cIds do
        if lpssI2cIds.[i] = did then hit <- 1
        i <- i + 1
    hit

// Wanted devfn (from the ACPI I2cSerialBus resource source; -1 = any)
let mutable lpssWantDevfn = -1

let lpssCheckFn (bus: int) (dev: int) (fn: int) =
    let id = pciRead32 bus dev fn 0
    if lpssFound = 0 && (id &&& 0xFFFF) = 0x8086 then
        let did = (id >>> 16) &&& 0xFFFF
        let devfn = (dev <<< 3) ||| fn
        // the ACPI devfn names a function on root bus 0 (PCH)
        if lpssIsI2cId did = 1 && (lpssWantDevfn < 0 || (bus = 0 && lpssWantDevfn = devfn)) then
            i2cBus <- bus
            i2cDev <- dev
            i2cFunc <- fn
            i2cDevId <- did
            lpssFound <- 1

// Find the controller (any bus, Intel functions only). 1 = found (BAR not yet mapped).
let lpssFind () =
    let mutable i = pciFindId 0x8086 -1 0
    while i >= 0 do
        lpssCheckFn (pciBusOf i) (pciDevOf i) (pciFnOf i)
        i <- pciFindId 0x8086 -1 (i + 1)
    lpssFound

// PCI power: PM capability PMCSR -> D0
let lpssPowerD0 () =
    let pm = pciFindCap i2cBus i2cDev i2cFunc 0x01
    if pm > 0 then
        let csr = pciRead16 i2cBus i2cDev i2cFunc (pm + 4)
        if (csr &&& 3) <> 0 then
            pciWrite16 i2cBus i2cDev i2cFunc (pm + 4) (csr &&& ~~~3)
            delayUs 10000

// Map BAR0, D0, decode on, function out of reset. 1 = DW core answers.
let lpssBringUp () =
    lpssPowerD0 ()
    let lo = pciRead32 i2cBus i2cDev i2cFunc 0x10
    let hi = if (lo &&& 6) = 4 then pciRead32 i2cBus i2cDev i2cFunc 0x14 else 0
    let bar = ((int64 hi &&& 0xFFFFFFFFL) <<< 32) ||| (int64 lo &&& 0xFFFFF000L)
    pciEnableMemoryBusMaster i2cBus i2cDev i2cFunc
    i2cBar <- i2cMapMmio (paddrOf bar) 0x1000
    // intel-lpss: assert then release the function and iDMA resets, remap
    i2cWr LPSS_RESETS 0
    i2cWr LPSS_RESETS 7
    i2cWr LPSS_REMAP_LO (int (bar &&& 0xFFFFFFFFL))
    i2cWr LPSS_REMAP_HI (int ((bar >>> 32) &&& 0xFFFFFFFFL))
    if i2cRd DW_COMP_TYPE = 0x44570140 then 1 else 0

let i2cDisable () =
    i2cWr DW_ENABLE 0
    let mutable g = 0
    while (i2cRd DW_ENABLE_STATUS &&& 1) <> 0 && g < 1000 do
        delayUs 25
        g <- g + 1

// Master, fast mode (400 kHz), restart enabled, slave disabled. Counts for
// a 133 MHz input clock (ADL-P), or the ACPI FMCN values when given.
let mutable i2cFsHcnt = 117
let mutable i2cFsLcnt = 212
let mutable i2cSdaHold = 28

let i2cInit () =
    i2cDisable ()
    let p1 = i2cRd DW_COMP_PARAM_1
    i2cFifo <- ((p1 >>> 16) &&& 0xFF) + 1
    i2cWr DW_CON 0x65
    i2cWr DW_FS_HCNT i2cFsHcnt
    i2cWr DW_FS_LCNT i2cFsLcnt
    i2cWr DW_SDA_HOLD i2cSdaHold
    i2cWr DW_TX_TL 0
    i2cWr DW_RX_TL 0
    i2cWr DW_INTR_MASK 0
    let _ = i2cRd DW_CLR_INTR
    ()

// --- one transfer -----------------------------------------------------------
// Bytes to write in i2cWBuf[0..wlen), bytes read into i2cRBuf (raw memory).
[<PerProc>]
let i2cWBuf : int[] = Array.zeroCreate 64
let mutable xSent = 0
let mutable xReadsPushed = 0
let mutable xGot = 0
let mutable xTotal = 0
let mutable xWlen = 0
let mutable xRlen = 0
let mutable xAbort = 0

let xCmd (i: int) =
    let isRead = if i >= xWlen then 1 else 0
    let mutable c = if isRead = 1 then 0x100 else i2cWBuf.[i] &&& 0xFF
    if i = xTotal - 1 then c <- c ||| 0x200                     // STOP
    if isRead = 1 && i = xWlen && xWlen > 0 then c <- c ||| 0x400   // RESTART
    c

let xPush () =
    let mutable room = i2cFifo - i2cRd DW_TXFLR
    while xSent < xTotal && room > 0 && (xReadsPushed - xGot) < i2cFifo - 1 do
        let c = xCmd xSent
        if xSent >= xWlen then xReadsPushed <- xReadsPushed + 1
        i2cWr DW_DATA_CMD c
        xSent <- xSent + 1
        room <- room - 1

let xDrain () =
    let mutable n = i2cRd DW_RXFLR
    while n > 0 && xGot < xRlen do
        kWr8 i2cRBufK xGot (i2cRd DW_DATA_CMD &&& 0xFF)
        xGot <- xGot + 1
        n <- n - 1

let xCheckAbort () =
    if (i2cRd DW_RAW_INTR_STAT &&& 0x40) <> 0 then
        xAbort <- i2cRd DW_TX_ABRT_SOURCE ||| 0x40000000
        let _ = i2cRd DW_CLR_TX_ABRT
        ()

// 0 = OK, 0x40000000 | TX_ABRT_SOURCE = aborted (bit 0 = address NACK),
// -1 = timeout
let i2cXfer (addr: int) (wlen: int) (rlen: int) =
    i2cXfers <- i2cXfers + 1
    i2cDisable ()
    i2cWr DW_TAR (addr &&& 0x3FF)
    i2cWr DW_ENABLE 1
    let _ = i2cRd DW_CLR_INTR
    xSent <- 0
    xReadsPushed <- 0
    xGot <- 0
    xWlen <- wlen
    xRlen <- rlen
    xTotal <- wlen + rlen
    xAbort <- 0
    let t0 = int64 (cpuRdtsc ())
    // 1 s, like the Linux DesignWare adapter timeout (a host-side stall of the
    // emulator must not fail a transfer the device has already completed)
    let limit = (1000000L + int64 ((wlen + rlen) * 100)) * int64 (if tscPerUs > 0 then tscPerUs else 1000)
    let mutable timedOut = 0
    while xAbort = 0 && timedOut = 0 && (xSent < xTotal || xGot < xRlen) do
        xPush ()
        xDrain ()
        xCheckAbort ()
        if int64 (cpuRdtsc ()) - t0 > limit then timedOut <- 1
    // wait for the STOP condition
    while xAbort = 0 && timedOut = 0 && (i2cRd DW_RAW_INTR_STAT &&& 0x200) = 0 do
        xCheckAbort ()
        if int64 (cpuRdtsc ()) - t0 > limit then timedOut <- 1
    let _ = i2cRd DW_CLR_STOP_DET
    let _ = i2cRd DW_CLR_INTR
    i2cDisable ()
    if xAbort <> 0 then
        i2cAborts <- i2cAborts + 1
        i2cLastAbort <- xAbort
        xAbort
    elif timedOut = 1 then
        i2cTimeouts <- i2cTimeouts + 1
        -1
    else 0

let i2cReport () =
    putS "[I2C] LPSS 8086:"
    putx16 i2cDevId
    putS " at 00:"
    putx8 i2cDev
    putc 46
    putd i2cFunc
    putS " bar-hi="
    putx32 (int ((int64 i2cBar >>> 32) &&& 0xFFFFFFFFL))
    putS " bar-lo="
    putx32 (int (int64 i2cBar &&& 0xFFFFFFFFL))
    putS " comp="
    putx32 (i2cRd DW_COMP_VERSION)
    putS " fifo="
    putd i2cFifo
    putS " caps="
    putx32 (i2cRd LPSS_CAPS)
    nl ()

// Bring the first (or ACPI-named) LPSS I2C controller up. 1 = ready.
let lpssI2cStart () =
    if lpssFind () = 0 then
        putS "[I2C] no LPSS I2C controller\n"
        0
    elif lpssBringUp () = 0 then
        putS "[I2C] LPSS function does not answer (COMP_TYPE)\n"
        0
    else
        i2cAllocRBuf ()
        i2cInit ()
        i2cReport ()
        1
