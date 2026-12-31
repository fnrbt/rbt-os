[<AutoOpen>]
module LpssI2c

// ============================================================================
// Intel LPSS I2C controller (Synopsys DesignWare I2C core behind the LPSS
// PCI function, e.g. ADL-P 8086:51E8). Master mode, interrupt-driven FIFO:
//   PCI: D0, memory decode + bus master, BAR0 (4 KiB) identity-mapped
//   LPSS private (BAR0 + 0x200): RESETS 0x204 (bits 0-1 function, bit 2
//   iDMA), REMAP_ADDR 0x240/0x244, CAPS 0x2fc
//   DW core: CON/TAR/DATA_CMD, FS HCNT/LCNT, SDA_HOLD, FIFO levels,
//   RAW_INTR_STAT (TX_ABRT bit 6, STOP_DET bit 9), TX_ABRT_SOURCE
// One transfer = optional write phase then optional read phase (repeated
// START between them, STOP after the last byte), like an i2c_msg pair.
//
// The register window is a MmioBase and the read buffer a KPtr.
// ============================================================================

let DW_CON = 0x00<regoff>
let DW_TAR = 0x04<regoff>
let DW_DATA_CMD = 0x10<regoff>
let DW_SS_HCNT = 0x14<regoff>
let DW_SS_LCNT = 0x18<regoff>
let DW_FS_HCNT = 0x1C<regoff>
let DW_FS_LCNT = 0x20<regoff>
let DW_INTR_MASK = 0x30<regoff>
let DW_RAW_INTR_STAT = 0x34<regoff>
let DW_RX_TL = 0x38<regoff>
let DW_TX_TL = 0x3C<regoff>
let DW_CLR_INTR = 0x40<regoff>
let DW_CLR_TX_ABRT = 0x54<regoff>
let DW_CLR_STOP_DET = 0x60<regoff>
let DW_ENABLE = 0x6C<regoff>
let DW_STATUS = 0x70<regoff>
let DW_TXFLR = 0x74<regoff>
let DW_RXFLR = 0x78<regoff>
let DW_SDA_HOLD = 0x7C<regoff>
let DW_TX_ABRT_SOURCE = 0x80<regoff>
let DW_ENABLE_STATUS = 0x9C<regoff>
let DW_COMP_PARAM_1 = 0xF4<regoff>
let DW_COMP_VERSION = 0xF8<regoff>
let DW_COMP_TYPE = 0xFC<regoff>
let LPSS_RESETS = 0x204<regoff>
let LPSS_REMAP_LO = 0x240<regoff>
let LPSS_CAPS = 0x2FC<regoff>

// Owned by the touchpad proc. Only the transfer buffer leaves its GC heap.
type I2cController =
    { Registers: MmioBase
      WriteBuffer: int[]
      ReadBuffer: KPtr
      Fifo: int
      Wake: IrqWait
      Route: int
      mutable Transfers: int
      mutable Aborts: int
      mutable Timeouts: int }

let i2cMapMmio (p: PAddr) (size: int<bytes>) : MmioBase =
    if paddrMapRange p (int size) = 0 then mmioOf 0L
    else mmioOf (int64 (kvaOfPaddr p))

// LPSS I2C PCI device IDs (Linux intel-lpss-pci, I2C functions)
[<Immutable>]
let lpssI2cIds : int[] = [|
    0x51E8; 0x51E9; 0x51EA; 0x51EB; 0x51C5; 0x51C6; 0x51D8; 0x51D9    // Alder Lake-P
    0xA0E8; 0xA0E9; 0xA0EA; 0xA0EB; 0xA0C5; 0xA0C6; 0xA0D8; 0xA0D9    // Tiger Lake-LP
    0x7E50; 0x7E51; 0x7E78; 0x7E79; 0x7E7A; 0x7E7B                    // Meteor Lake-P
    0x7ACC; 0x7ACD; 0x7ACE; 0x7ACF; 0x7AFC; 0x7AFD                    // Alder Lake-S
    0x9D60; 0x9D61; 0x9D62; 0x9D63; 0x9D64; 0x9D65                    // Sunrise Point-LP (KBL-R)
    0x9DE8; 0x9DE9; 0x9DEA; 0x9DEB; 0x9DC5; 0x9DC6 |]                 // Cannon Point-LP (WHL-U)

let lpssIsSptLpId (did: int) = did >= 0x9D60 && did <= 0x9D65
let lpssIsCnpLpId (did: int) = (did >= 0x9DE8 && did <= 0x9DEB) || did = 0x9DC5 || did = 0x9DC6

// Fast-mode (400 kHz) DesignWare timing counts (hcnt, lcnt, sda_hold) per PCH
// LPSS input clock (Linux intel-lpss-pci.c, i2c-sda-hold-time-ns = 230 ns):
//   SPT-LP: 120 MHz -> (105, 192, 28)
//   CNP-LP: 216 MHz -> (191, 345, 50)
//   ADL-P / TGL-LP / MTL-P / ADL-S: 133 MHz -> (117, 212, 28) (existing default)
let lpssTimingFor (did: int) =
    if lpssIsSptLpId did then struct (105, 192, 28)
    elif lpssIsCnpLpId did then struct (191, 345, 50)
    else struct (117, 212, 28)

let lpssIsI2cId (did: int) =
    let mutable hit = 0
    let mutable i = 0
    while i < Array.length lpssI2cIds do
        if lpssI2cIds.[i] = did then hit <- 1
        i <- i + 1
    hit

// Find the named LPSS function on the root bus, or the first LPSS controller
// when the resource source does not identify a function.
let private lpssFind (wantDevfn: int) =
    let mutable found = -1
    let mutable i = pciFindId 0x8086 -1 0
    while found < 0 && i >= 0 do
        if lpssIsI2cId (pciDeviceOf i) = 1 then
            let b = pciEntBdf i
            let devfn = (bdfDev b <<< 3) ||| bdfFn b
            if wantDevfn < 0 || (bdfBus b = 0 && wantDevfn = devfn) then found <- i
        if found < 0 then i <- pciFindId 0x8086 -1 (i + 1)
    found

let private lpssPowerD0 (b: Bdf) =
    let pm = pciCapFind b 0x01
    if pm > 0<regoff> then
        let csr = pciRd16 b (pm + 4<regoff>)
        if (csr &&& 3) <> 0 then
            pciWr16 b (pm + 4<regoff>) (csr &&& ~~~3)
            syncUntil Never (deadlineInMs 10L<ms>) |> ignore

let private lpssBringUp (b: Bdf) =
    lpssPowerD0 b
    let bar = pciBarOf b 0
    if not (barIsMem bar) || barPrefetch bar || barBytes bar < 0x1000L<bytes> then mmioOf 0L
    else
        let phys = barPhys bar
        if int64 phys <= 0L then mmioOf 0L
        else
            pciEnable b true false true
            let m = i2cMapMmio phys 0x1000<bytes>
            if m <> mmioOf 0L then
                // intel-lpss: assert then release the function and iDMA resets, remap.
                regWr32 m LPSS_RESETS 0
                regWr32 m LPSS_RESETS 7
                regWr64Halves m LPSS_REMAP_LO (int64 phys)
            m

let private i2cDisable (m: MmioBase) deadline =
    regWr32 m DW_ENABLE 0
    let mutable g = 0
    let mutable enabled = regRd32 m DW_ENABLE_STATUS &&& 1
    while enabled <> 0 && g < 1000 && not (deadlinePassed deadline) do
        spinUs 25L<us>
        g <- g + 1
        enabled <- regRd32 m DW_ENABLE_STATUS &&& 1
    enabled = 0

let private i2cReadPages = 2
let private i2cWriteBytes = 64

// Master, fast mode (400 kHz), restart enabled, slave disabled.
let i2cInit (m: MmioBase) (hcnt: int) (lcnt: int) (hold: int) route =
    let buf = if route < 0 then kptrNull else pageAllocContiguousK i2cReadPages
    if kIsNull buf then None
    else
        i2cDisable m deadlineNever |> ignore
        let rawFifo = ((regRd32 m DW_COMP_PARAM_1 >>> 16) &&& 0xFF) + 1
        let fifo = if rawFifo < 2 then 2 else rawFifo
        regWr32 m DW_CON 0x65
        regWr32 m DW_FS_HCNT hcnt
        regWr32 m DW_FS_LCNT lcnt
        regWr32 m DW_SDA_HOLD hold
        regWr32 m DW_TX_TL 0
        regWr32 m DW_RX_TL 0
        regWr32 m DW_INTR_MASK 0
        regRd32 m DW_CLR_INTR |> ignore
        Some { Registers = m; WriteBuffer = Array.zeroCreate i2cWriteBytes; ReadBuffer = buf
               Fifo = fifo; Wake = irqWaitAlloc (); Route = route
               Transfers = 0; Aborts = 0; Timeouts = 0 }

let i2cClose (ctl: I2cController) =
    irqWaitFree ctl.Wake true |> ignore
    i2cDisable ctl.Registers deadlineNever |> ignore
    pageFreeContiguousK ctl.ReadBuffer (i2cReadPages * 1<pages>)

let private i2cAbortStatus (m: MmioBase) =
    if (regRd32 m DW_RAW_INTR_STAT &&& 0x40) = 0 then 0
    else
        let code = regRd32 m DW_TX_ABRT_SOURCE ||| 0x40000000
        regRd32 m DW_CLR_TX_ABRT |> ignore
        code

// 0 = OK; -1 = timeout; -2 = invalid hardware transfer length;
// 0x40000000 | TX_ABRT_SOURCE = aborted (bit 0 = address NACK).
let private i2cTransfer (ctl: I2cController) (addr: int) (wlen: int<bytes>) (rlen: int<bytes>) deadline =
    let m = ctl.Registers
    if wlen < 0<bytes> || rlen < 0<bytes> || (wlen = 0<bytes> && rlen = 0<bytes>) ||
       wlen > i2cWriteBytes * 1<bytes> || rlen > i2cReadPages * pageBytes then -2
    elif not (i2cDisable m deadline) then
        // TAR must not be programmed while a previous STOP is still pending.
        ctl.Timeouts <- ctl.Timeouts + 1
        -1
    elif not (ioapicBindIntx ctl.Route ctl.Wake) then -1
    else
        // Subscribe only for the transfer. A dormant controller must not
        // hold a shared level line masked when another function fires.
        ctl.Transfers <- ctl.Transfers + 1
        regWr32 m DW_TAR (addr &&& 0x3FF)
        regWr32 m DW_ENABLE 1
        regRd32 m DW_CLR_INTR |> ignore
        let total = wlen + rlen
        let mutable sent = 0<bytes>
        let mutable reads = 0
        let mutable got = 0<bytes>
        let mutable abort = 0
        let mutable timedOut = false
        let wake = WaitIrq ctl.Wake
        let mutable stopped = false
        while abort = 0 && not timedOut && not stopped do
            let mutable room = ctl.Fifo - regRd32 m DW_TXFLR
            while sent < total && room > 0 && reads - int got < ctl.Fifo - 1 do
                let isRead = sent >= wlen
                let mutable cmd = if isRead then 0x100 else ctl.WriteBuffer.[int sent] &&& 0xFF
                if sent = total - 1<bytes> then cmd <- cmd ||| 0x200 // STOP
                if isRead then
                    if sent = wlen && wlen > 0<bytes> then cmd <- cmd ||| 0x400 // RESTART
                    reads <- reads + 1
                regWr32 m DW_DATA_CMD cmd
                sent <- sent + 1<bytes>
                room <- room - 1
            let mutable n = regRd32 m DW_RXFLR
            while n > 0 && got < rlen do
                kWr8 ctl.ReadBuffer got (regRd32 m DW_DATA_CMD &&& 0xFF)
                got <- got + 1<bytes>
                n <- n - 1
            abort <- i2cAbortStatus m
            let stop = regRd32 m DW_RAW_INTR_STAT &&& 0x200 <> 0
            stopped <- stop && sent = total && got = rlen
            timedOut <- not stopped && deadlinePassed deadline
            if abort = 0 && not stopped && not timedOut then
                // TX_EMPTY is level-sensitive: never arm it when only RX
                // or STOP can make progress. Batch reads up to the number
                // already in flight and recheck RAW after unmasking.
                let outstanding = reads - int got
                let mutable mask = 0x240
                if outstanding > 0 then
                    regWr32 m DW_RX_TL (outstanding - 1)
                    mask <- mask ||| 4
                if sent < total && outstanding < ctl.Fifo - 1 then mask <- mask ||| 16
                regWr32 m DW_INTR_MASK mask
                if regRd32 m DW_RAW_INTR_STAT &&& mask = 0 then syncUntil wake deadline |> ignore
                regWr32 m DW_INTR_MASK 0
                regRd32 m DW_INTR_MASK |> ignore
                ioapicRearmIntx ctl.Route ctl.Wake
        ioapicUnbindIntx ctl.Route ctl.Wake
        if timedOut && abort = 0 && (regRd32 m DW_STATUS &&& 0x20) <> 0 then
            // A partially queued read may never reach its STOP. Request a
            // master abort while enabled, then leave the core disabled.
            regWr32 m DW_ENABLE 3
            let limit = deadlineInUs 500L<us>
            while (regRd32 m DW_ENABLE &&& 2) <> 0 && not (deadlinePassed limit) do cpuRelax ()
        regRd32 m DW_CLR_STOP_DET |> ignore
        regRd32 m DW_CLR_INTR |> ignore
        if not (i2cDisable m deadline) then timedOut <- true
        if abort <> 0 then
            ctl.Aborts <- ctl.Aborts + 1
            abort
        elif timedOut then
            ctl.Timeouts <- ctl.Timeouts + 1
            -1
        else 0

// Probe, reset and feature/descriptor transactions can involve firmware startup.
let i2cXfer (ctl: I2cController) (addr: int) (wlen: int<bytes>) (rlen: int<bytes>) =
    let deadline = deadlineInUs (1000000L<us> + int64 (int (wlen + rlen)) * 100L<us>)
    i2cTransfer ctl addr wlen rlen deadline

// A 34-byte report takes ~0.8 ms at 400 kHz. Allow clock stretching and
// scheduling slack, but bound the entire read (including disable and STOP).
let i2cReadInput (ctl: I2cController) addr (len: int<bytes>) =
    let budget = min 16000L<us> (4000L<us> + int64 (int len) * 100L<us>)
    i2cTransfer ctl addr 0<bytes> len (deadlineInUs budget)

// Read a controller register using a repeated START. The result is in ReadBuffer.
let i2cReadRegister (ctl: I2cController) (addr: int) (reg: int) (len: int<bytes>) =
    ctl.WriteBuffer.[0] <- reg &&& 0xFF
    ctl.WriteBuffer.[1] <- (reg >>> 8) &&& 0xFF
    i2cXfer ctl addr 2<bytes> len

let private lpssReport (b: Bdf) (did: int) (ctl: I2cController) =
    let m = ctl.Registers
    putS "[I2C] LPSS 8086:"
    putx16 did
    putS " at "
    putx8 (bdfBus b)
    putc 58
    putx8 (bdfDev b)
    putc 46
    putd (bdfFn b)
    putS " bar-hi="
    putx32 (sx32 (int64 m >>> 32))
    putS " bar-lo="
    putx32 (sx32 (int64 m))
    putS " comp="
    putx32 (regRd32 m DW_COMP_VERSION)
    putS " fifo="
    putd ctl.Fifo
    putS " caps="
    putx32 (regRd32 m LPSS_CAPS)
    nl ()

let lpssI2cStartWithAcpi (acpi: AcpiClient option) (wantDevfn: int) =
    let i = lpssFind wantDevfn
    if i < 0 then
        putS "[I2C] no LPSS I2C controller\n"
        None
    else
        let b = pciEntBdf i
        let m = lpssBringUp b
        if m = mmioOf 0L || regRd32 m DW_COMP_TYPE <> 0x44570140 then
            putS "[I2C] LPSS function does not answer (COMP_TYPE)\n"
            None
        else
            let did = pciDeviceOf i
            let struct (hcnt, lcnt, hold) = lpssTimingFor did
            let ctl = i2cInit m hcnt lcnt hold (pciIntxRoute acpi b)
            match ctl with
            | Some c ->
                pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
                lpssReport b did c
            | None -> putS "[I2C] controller IRQ or read buffer unavailable\n"
            ctl

let lpssI2cStart (wantDevfn: int) = lpssI2cStartWithAcpi None wantDevfn
