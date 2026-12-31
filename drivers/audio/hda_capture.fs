/// 100% pure-F# Intel HD Audio Input Stream (ISD) Mic-In Capture Driver.
///
/// Configures an HDA Input Stream Descriptor (ISD0..ISD[ISS-1]) and populates a
/// 128-byte-aligned Buffer Descriptor List (BDL) pointing DIRECTLY at the shared
/// zero-copy Rbt.Pipe PCM ring pages. Hardware DMA writes PCM samples straight
/// into the Ring-3 shared ring; cursor progression reads SD_LPIB directly with
/// ZERO PCM copies. On revocation, DMA is stopped immediately and both the BDL
/// and PCM ring pages are zeroized.
module HdaCapture

// ---- HDA 1.0a controller & stream descriptor register offsets --------------

let hdaRegGcap = 0x00<regoff>
let hdaRegGctl = 0x08<regoff>
let hdaRegIntctl = 0x20<regoff>
let hdaRegIntsts = 0x24<regoff>
let hdaRegDplbase = 0x70<regoff>
let hdaRegDpubase = 0x74<regoff>

// Input Stream Descriptors start at MMIO + 0x80, stride 0x20 bytes each.
let isdRegBase (bar: MmioBase) (streamIdx: int) : MmioBase =
    regSub bar ((0x80 + streamIdx * 0x20) * 1<regoff>)

let sdRegCtl = 0x00<regoff>      // 24-bit control (low byte: SRST/RUN/IOCE/FEIE/DEIE, +2: STRM[23:20])
let sdRegCtl2 = 0x02<regoff>     // bits [7:4] = stream tag (1..15)
let sdRegSts = 0x03<regoff>      // 8-bit RW1C status (BCIS=0x04, FIFOE=0x08, DESE=0x10, FIFORDY=0x20)
let sdRegLpib = 0x04<regoff>     // 32-bit Link Position In Buffer (0..CBL-1)
let sdRegCbl = 0x08<regoff>      // 32-bit Cyclic Buffer Length (bytes)
let sdRegLvi = 0x0C<regoff>      // 16-bit Last Valid Index (bdlEntries - 1)
let sdRegFifod = 0x10<regoff>    // 16-bit FIFO Size
let sdRegFmt = 0x12<regoff>      // 16-bit Stream Format
let sdRegBdpl = 0x18<regoff>     // 32-bit BDL Pointer Lower Base (128-byte aligned)
let sdRegBdpu = 0x1C<regoff>     // 32-bit BDL Pointer Upper Base

// SD_CTL bit flags
[<Literal>]
let SD_CTL_SRST = 0x01
[<Literal>]
let SD_CTL_RUN = 0x02
[<Literal>]
let SD_CTL_IOCE = 0x04
[<Literal>]
let SD_CTL_FEIE = 0x08
[<Literal>]
let SD_CTL_DEIE = 0x10
[<Literal>]
let SD_CTL_START_MASK = 0x1E    // RUN | IOCE | FEIE | DEIE

// SD_STS RW1C bits
[<Literal>]
let SD_STS_BCIS = 0x04
[<Literal>]
let SD_STS_FIFOE = 0x08
[<Literal>]
let SD_STS_DESE = 0x10
[<Literal>]
let SD_STS_CLEAR_ALL = 0x1C

// Standard 48 kHz stereo stream format words (HDA 1.0a §3.7.1)
[<Literal>]
let HDA_FMT_48K_16BIT_STEREO = 0x0011
[<Literal>]
let HDA_FMT_48K_32BIT_STEREO = 0x0041

// HDA_INTCTL bits
[<Literal>]
let HDA_INTCTL_GIE = 0x80000000
[<Literal>]
let HDA_INTCTL_CIE = 0x40000000

// BDL entry size: 16 bytes (64-bit addr, 32-bit len, 32-bit IOC)
[<Literal>]
let BDL_ENTRY_BYTES = 16
[<Literal>]
let BDL_ALIGN_BYTES = 128
[<Literal>]
let BDL_MIN_ENTRIES = 2
[<Literal>]
let BDL_MAX_ENTRIES = 256

type HdaCaptureConfig =
    { StreamIdx: int
      StreamTag: int
      BdlEntries: int
      PeriodBytes: int
      FmtWord: int }

type HdaInputStream =
    { Bar: MmioBase
      IsdBar: MmioBase
      StreamIdx: int
      StreamTag: int
      BdlKva: KPtr
      BdlPaddr: PAddr
      BdlEntries: int
      RingKva: KPtr
      RingPaddr: PAddr
      PeriodBytes: int
      Cbl: int
      FmtWord: int
      mutable Running: bool
      mutable Revoked: bool
      mutable LastLpib: int
      mutable TotalCapturedBytes: int64
      mutable WrapCount: int64
      mutable IrqEvents: int64
      mutable FifoErrors: int64
      mutable PcmCopyCount: int64 }

// ---- Capability & alignment checks -----------------------------------------

let gcapIssCount (gcap: int) : int =
    if gcap = 0xFFFF || isOnes32 gcap then 0
    else (gcap >>> 8) &&& 0x0F

let gcapSupports64Bit (gcap: int) : bool =
    gcap <> 0xFFFF && not (isOnes32 gcap) && (gcap &&& 1) <> 0

let dmaRegionValid (paddr: PAddr) (bytes: int) (allow64: bool) : bool =
    let raw = int64 paddr
    raw > 0L && bytes > 0 && (raw &&& int64 (BDL_ALIGN_BYTES - 1)) = 0L &&
    (allow64 || (raw <= 0x100000000L && int64 bytes <= 0x100000000L - raw))

let validateBdlSetup
    (gcap: int)
    (streamIdx: int)
    (streamTag: int)
    (bdlPaddr: PAddr)
    (ringPaddr: PAddr)
    (entries: int)
    (periodBytes: int)
    : bool =
    let iss = gcapIssCount gcap
    let allow64 = gcapSupports64Bit gcap
    let bdlBytes = entries * BDL_ENTRY_BYTES
    let cbl = entries * periodBytes
    iss > 0 && streamIdx >= 0 && streamIdx < iss &&
    streamTag >= 1 && streamTag <= 15 &&
    entries >= BDL_MIN_ENTRIES && entries <= BDL_MAX_ENTRIES &&
    periodBytes >= BDL_ALIGN_BYTES && (periodBytes &&& (BDL_ALIGN_BYTES - 1)) = 0 &&
    cbl > 0 &&
    dmaRegionValid bdlPaddr bdlBytes allow64 &&
    dmaRegionValid ringPaddr cbl allow64

// ---- 128-byte-aligned BDL population pointing directly at shared PCM ring --

/// Populate `entries` 16-byte HDA BDL entries pointing directly at the shared
/// zero-copy PCM ring physical pages (`ringPaddr + i * periodBytes`).
let populateBdl
    (bdlKva: KPtr)
    (ringPaddr: PAddr)
    (entries: int)
    (periodBytes: int)
    (iocEveryPeriod: bool)
    : bool =
    if kIsNull bdlKva || int64 ringPaddr = 0L || entries < BDL_MIN_ENTRIES || entries > BDL_MAX_ENTRIES || periodBytes <= 0 then
        false
    else
        let bdlBytes = entries * BDL_ENTRY_BYTES
        kZero bdlKva (bdlBytes * 1<bytes>)
        let baseDma = dmaOfPaddr ringPaddr
        for i = 0 to entries - 1 do
            let entryPtr = kAdd bdlKva ((i * BDL_ENTRY_BYTES) * 1<bytes>)
            let pageDma = dmaAdd baseDma (int64 i * int64 periodBytes * 1L<bytes>)
            kWrDma entryPtr 0<bytes> pageDma
            kWr32 entryPtr 8<bytes> periodBytes
            kWr32 entryPtr 12<bytes> (if iocEveryPeriod || i = entries - 1 then 1 else 0)
        dmaWmb ()
        true

/// Inspect a single BDL entry (for diagnostics and verification).
let readBdlEntry (bdlKva: KPtr) (index: int) : struct (DmaAddr * int * int) =
    let entryPtr = kAdd bdlKva ((index * BDL_ENTRY_BYTES) * 1<bytes>)
    let addr = dmaOfDevice (kRd64 entryPtr 0<bytes>)
    let len = kRd32 entryPtr 8<bytes>
    let ioc = kRd32 entryPtr 12<bytes>
    struct (addr, len, ioc)

// ---- Stream reset, register programming, and start -------------------------

let private pollCtlBit (isdBar: MmioBase) (mask: int) (wantSet: bool) (maxSpins: int) : bool =
    let mutable spins = 0
    let mutable doneOk = false
    let mutable gone = false
    while spins < maxSpins && not doneOk && not gone do
        let v = regRd8 isdBar sdRegCtl
        if v = 0xFF then gone <- true
        elif ((v &&& mask) <> 0) = wantSet then doneOk <- true
        else
            cpuRelax ()
            spins <- spins + 1
    doneOk

let private resetStream (isdBar: MmioBase) : bool =
    let ctl0 = regRd8 isdBar sdRegCtl
    if ctl0 = 0xFF then false
    else
        // 1. Stop RUN if active.
        regWr8 isdBar sdRegCtl 0
        if not (pollCtlBit isdBar SD_CTL_RUN false 2000) then false
        else
            // 2. Assert SRST and wait for hardware to latch SRST=1.
            regWr8 isdBar sdRegCtl SD_CTL_SRST
            if not (pollCtlBit isdBar SD_CTL_SRST true 2000) then false
            else
                // 3. Deassert SRST and wait for hardware to exit reset (SRST=0).
                regWr8 isdBar sdRegCtl 0
                pollCtlBit isdBar SD_CTL_SRST false 2000

/// Configure an HDA Input Stream Descriptor (ISD) to DMA directly into the
/// shared zero-copy Rbt.Pipe PCM ring pages, then start capture DMA.
let configureAndStart
    (bar: MmioBase)
    (cfg: HdaCaptureConfig)
    (bdlKva: KPtr)
    (bdlPaddr: PAddr)
    (ringKva: KPtr)
    (ringPaddr: PAddr)
    : HdaInputStream option =
    let gcap = regRd16 bar hdaRegGcap
    if kIsNull bdlKva || kIsNull ringKva ||
       (cfg.FmtWord <> HDA_FMT_48K_16BIT_STEREO && cfg.FmtWord <> HDA_FMT_48K_32BIT_STEREO) ||
       not (validateBdlSetup gcap cfg.StreamIdx cfg.StreamTag bdlPaddr ringPaddr cfg.BdlEntries cfg.PeriodBytes) then
        None
    else
        let isdBar = isdRegBase bar cfg.StreamIdx
        if not (resetStream isdBar) then None
        else
            let cbl = cfg.BdlEntries * cfg.PeriodBytes
            if not (populateBdl bdlKva ringPaddr cfg.BdlEntries cfg.PeriodBytes true) then None
            else
                // Clear RW1C status bits before programming descriptors.
                regWr8 isdBar sdRegSts SD_STS_CLEAR_ALL
                // Program 128-byte-aligned BDL base address (lower & upper 32 bits).
                let bdlDma = dmaOfPaddr bdlPaddr
                regWr32 isdBar sdRegBdpl (dmaLo32 bdlDma)
                regWr32 isdBar sdRegBdpu (dmaHi32 bdlDma)
                // Program Cyclic Buffer Length, Last Valid Index, Format, and Stream Tag.
                regWr32 isdBar sdRegCbl cbl
                regWr16 isdBar sdRegLvi (cfg.BdlEntries - 1)
                regWr16 isdBar sdRegFmt cfg.FmtWord
                regWr8 isdBar sdRegCtl2 ((cfg.StreamTag &&& 0x0F) <<< 4)
                // Enable global + ISD stream interrupt bit in HDA_INTCTL.
                let intctl = regRd32 bar hdaRegIntctl
                if not (isOnes32 intctl) then
                    let streamBit = 1 <<< cfg.StreamIdx
                    regWr32 bar hdaRegIntctl (intctl ||| HDA_INTCTL_GIE ||| HDA_INTCTL_CIE ||| streamBit)
                dmaWmb ()
                // Start DMA capture engine: RUN | IOCE | FEIE | DEIE.
                regWr8 isdBar sdRegCtl SD_CTL_START_MASK
                if not (pollCtlBit isdBar SD_CTL_RUN true 2000) then
                    regWr8 isdBar sdRegCtl 0
                    None
                else
                    Some
                        { Bar = bar
                          IsdBar = isdBar
                          StreamIdx = cfg.StreamIdx
                          StreamTag = cfg.StreamTag
                          BdlKva = bdlKva
                          BdlPaddr = bdlPaddr
                          BdlEntries = cfg.BdlEntries
                          RingKva = ringKva
                          RingPaddr = ringPaddr
                          PeriodBytes = cfg.PeriodBytes
                          Cbl = cbl
                          FmtWord = cfg.FmtWord
                          Running = true
                          Revoked = false
                          LastLpib = 0
                          TotalCapturedBytes = 0L
                          WrapCount = 0L
                          IrqEvents = 0L
                          FifoErrors = 0L
                          PcmCopyCount = 0L }

// ---- SD_LPIB-driven zero-copy capture progression --------------------------

/// Poll SD_LPIB and compute newly DMA'd bytes across cyclic wrap-around.
/// Zero PCM bytes are copied: hardware wrote directly into RingKva/RingPaddr.
let pollLpib (s: HdaInputStream) : int =
    if not s.Running || s.Revoked then 0
    else
        let sts = regRd8 s.IsdBar sdRegSts
        if sts = 0xFF then
            s.Running <- false
            0
        else
            if (sts &&& SD_STS_BCIS) <> 0 then
                s.IrqEvents <- s.IrqEvents + 1L
            if (sts &&& (SD_STS_FIFOE ||| SD_STS_DESE)) <> 0 then
                s.FifoErrors <- s.FifoErrors + 1L
            if (sts &&& SD_STS_CLEAR_ALL) <> 0 then
                regWr8 s.IsdBar sdRegSts (sts &&& SD_STS_CLEAR_ALL)
            dmaRmb ()
            let rawLpib = regRd32 s.IsdBar sdRegLpib
            if isOnes32 rawLpib then
                s.Running <- false
                0
            else
                let lpib = if rawLpib < 0 || rawLpib >= s.Cbl then rawLpib % s.Cbl else rawLpib
                let lpib = if lpib < 0 then 0 else lpib
                let delta =
                    if lpib >= s.LastLpib then lpib - s.LastLpib
                    else
                        s.WrapCount <- s.WrapCount + 1L
                        (s.Cbl - s.LastLpib) + lpib
                s.LastLpib <- lpib
                s.TotalCapturedBytes <- s.TotalCapturedBytes + int64 delta
                delta

// ---- Instant fail-closed DMA stop & memory zeroization ---------------------

/// Immediately halt HDA ISD DMA, clear descriptor registers, disable stream
/// interrupt, and zeroize BOTH the BDL and the entire shared PCM ring buffer.
let stopAndZeroize (s: HdaInputStream) : unit =
    if not s.Revoked then
        s.Revoked <- true
        s.Running <- false
        // Halt DMA engine immediately.
        let ctl = regRd8 s.IsdBar sdRegCtl
        if ctl <> 0xFF then
            regWr8 s.IsdBar sdRegCtl 0
            pollCtlBit s.IsdBar SD_CTL_RUN false 2000 |> ignore
            regWr8 s.IsdBar sdRegSts SD_STS_CLEAR_ALL
            regWr32 s.IsdBar sdRegBdpl 0
            regWr32 s.IsdBar sdRegBdpu 0
            regWr32 s.IsdBar sdRegCbl 0
            regWr16 s.IsdBar sdRegLvi 0
            regWr8 s.IsdBar sdRegCtl2 0
        // Disable this stream's interrupt bit in controller INTCTL.
        let intctl = regRd32 s.Bar hdaRegIntctl
        if not (isOnes32 intctl) then
            let streamBit = 1 <<< s.StreamIdx
            regWr32 s.Bar hdaRegIntctl (intctl &&& ~~~streamBit)
        // Zeroize BDL and shared PCM ring pages so no residual audio survives revocation.
        kZero s.BdlKva ((s.BdlEntries * BDL_ENTRY_BYTES) * 1<bytes>)
        kZero s.RingKva (s.Cbl * 1<bytes>)
        dmaWmb ()
