/// Real PCIe SDHCI 3.0 host controller hardware model.
///
/// Supports:
/// - PCI configuration space (class 0x080501, 4 KiB non-prefetchable BAR0,
///   PM capability at 0x80, 64-bit MSI capability at 0x90, INTx fallback).
/// - Full SDHCI 3.0 register semantics (sub-dword reads/writes, W1C status,
///   separate status-enable and signal-enable masks, RO error summary bit).
/// - Software reset (ALL / CMD / DAT), preserving card removal across line resets.
/// - Clock control handshake (Internal Clock Enable -> Internal Clock Stable).
/// - PIO 32-bit Buffer Data Port transfers (single & multi-block, open-ended + CMD12).
/// - SDMA 32-bit DMA with configurable boundary pause/resume via DMA_END interrupt.
/// - ADMA2 32-bit (8-byte) and 64-bit (12-byte) scatter-gather descriptor chain
///   walker (NOP / RSV / TRAN / LINK, END flag, INT flag, error & length mismatch reporting).
/// - Dynamic card insert/remove hot-unplug mid-transfer.
/// - Fault injection (CMD timeout/CRC/end-bit/index, DATA timeout/CRC/end-bit, ADMA error).
namespace FakeStorage

open System
open System.Collections.Generic

/// Guest physical memory interface for SDMA and ADMA2 DMA engines.
type IDmaMemory =
    /// Read `count` bytes from guest physical address `addr` into `dest[offset..]`.
    /// Returns false on unmapped/faulting address.
    abstract Read: addr: uint64 * dest: byte[] * offset: int * count: int -> bool
    /// Write `count` bytes from `src[offset..]` to guest physical address `addr`.
    /// Returns false on unmapped/faulting address.
    abstract Write: addr: uint64 * src: byte[] * offset: int * count: int -> bool

/// Flat contiguous byte-array backing store implementing `IDmaMemory`.
type RamDmaMemory(sizeBytes: int, ?baseAddr: uint64) =
    let startAddr = defaultArg baseAddr 0UL
    let ram = Array.zeroCreate<byte> sizeBytes

    let inBounds (addr: uint64) (count: int) =
        if count < 0 || addr < startAddr then false
        else
            let rel = addr - startAddr
            rel <= uint64 ram.Length && uint64 count <= uint64 ram.Length - rel

    member _.Bytes = ram
    member _.BaseAddress = startAddr
    member _.Size = ram.Length

    interface IDmaMemory with
        member _.Read(addr, dest, offset, count) =
            if not (inBounds addr count) || offset < 0 || offset + count > dest.Length then false
            else
                Array.Copy(ram, int (addr - startAddr), dest, offset, count)
                true
        member _.Write(addr, src, offset, count) =
            if not (inBounds addr count) || offset < 0 || offset + count > src.Length then false
            else
                Array.Copy(src, offset, ram, int (addr - startAddr), count)
                true

/// Hardware faults that can be injected for negative-path testing.
type SdhciFault =
    | CmdTimeout
    | CmdCrcError
    | CmdEndBitError
    | CmdIndexError
    | DataTimeout
    | DataCrcError
    | DataEndBitError
    | AdmaError of errStatus: byte

/// Interrupt sink callbacks (INTx level + MSI message write).
type ISdhciIrqSink =
    abstract SetIntx: level: bool -> unit
    abstract SendMsi: addr: uint64 * data: uint32 -> unit

module SdhciIrqSink =
    let none =
        { new ISdhciIrqSink with
            member _.SetIntx _ = ()
            member _.SendMsi (_, _) = () }

/// Configuration for `SdhciController`.
type SdhciConfig =
    { VendorId: uint16
      DeviceId: uint16
      SubsystemVendorId: uint16
      SubsystemId: uint16
      RevisionId: byte
      BaseClockMhz: int
      EmbeddedSlot: bool
      /// Number of CLOCK_CTRL reads before Internal Clock Stable latches to 1 (0 = immediate).
      ClockStablePolls: int }

module SdhciConfig =
    let defaultV3 =
        { VendorId = 0x1B36us
          DeviceId = 0x0007us
          SubsystemVendorId = 0x1B36us
          SubsystemId = 0x0007us
          RevisionId = 0x01uy
          BaseClockMhz = 200
          EmbeddedSlot = false
          ClockStablePolls = 0 }

    let defaultEmmcV3 =
        { defaultV3 with EmbeddedSlot = true }

type private TransferKind =
    | XferNone
    | XferPioRead
    | XferPioWrite
    | XferSdmaRead
    | XferSdmaWrite
    | XferAdmaRead
    | XferAdmaWrite

type SdhciController(cfg: SdhciConfig, dmaMem: IDmaMemory, ?irqSink: ISdhciIrqSink, ?initialCard: SdCard) =
    let irq = defaultArg irqSink SdhciIrqSink.none
    let mutable card : SdCard option = initialCard

    // --------------------------------------------------------- PCI config space
    let mutable pciCmd = 0x0000us
    let mutable pciBar0 = 0x00000000u
    let mutable pciIntLine = 0x00uy
    let mutable pmcsr = 0x0000us
    let mutable msiEnabled = false
    let mutable msiAddr = 0UL
    let mutable msiData = 0us

    // --------------------------------------------------------- Capabilities (RO)
    let baseClkBits = uint32 (cfg.BaseClockMhz &&& 0xFF) <<< 8
    let slotBits = if cfg.EmbeddedSlot then SdhciCap0.SLOT_EMBEDDED else SdhciCap0.SLOT_REMOVABLE
    let caps0 =
        50u // Timeout Clock Frequency = 50 MHz
        ||| SdhciCap0.TOUT_CLK_UNIT_MHZ
        ||| baseClkBits
        ||| SdhciCap0.MAX_BLOCK_2048
        ||| SdhciCap0.ADMA2_SUPPORT
        ||| SdhciCap0.HISPD_SUPPORT
        ||| SdhciCap0.SDMA_SUPPORT
        ||| SdhciCap0.SUSPEND_SUPPORT
        ||| SdhciCap0.VDD_330
        ||| SdhciCap0.VDD_300
        ||| SdhciCap0.VDD_180
        ||| SdhciCap0.SYSBUS_64BIT
        ||| SdhciCap0.ASYNC_INTR
        ||| slotBits

    let caps1 =
        SdhciCap1.SDR50
        ||| SdhciCap1.SDR104
        ||| SdhciCap1.DDR50
        ||| SdhciCap1.DRIVER_A
        ||| SdhciCap1.DRIVER_C
        ||| SdhciCap1.DRIVER_D

    let hostVersion = uint16 SdhciVersion.SPEC_300

    // --------------------------------------------------------- Mutable SDHCI regs
    let mutable sdmaAddr = 0u
    let mutable blockSizeReg = 0us
    let mutable blockCount = 0us
    let mutable argument = 0u
    let mutable transferMode = 0us
    let mutable commandReg = 0us
    let resp = Array.zeroCreate<uint32> 4
    let mutable hostCtrl1 = 0uy
    let mutable powerCtrl = 0uy
    let mutable blockGapCtrl = 0uy
    let mutable wakeupCtrl = 0uy
    let mutable clockCtrl = 0us
    let mutable clockStablePolls = 0
    let mutable timeoutCtrl = 0uy
    let mutable intStatus = 0us
    let mutable errIntStatus = 0us
    let mutable intEnable = 0us
    let mutable errIntEnable = 0us
    let mutable intSignalEn = 0us
    let mutable errSignalEn = 0us
    let mutable autoCmdErr = 0us
    let mutable hostCtrl2 = 0us
    let mutable admaErrStatus = 0uy
    let mutable admaAddr = 0UL
    let mutable sharedBusCtrl = 0u

    // --------------------------------------------------------- Transfer state
    let mutable xferKind = XferNone
    let mutable xferLba = 0L
    let mutable xferBlockLen = 512
    let mutable xferMulti = false
    let mutable xferOpenEnded = false
    let mutable xferBlocksRemaining = 0
    let mutable pioBuf = Array.zeroCreate<byte> 2048
    let mutable pioSourceData : byte[] option = None
    let mutable pioPos = 0
    let mutable pioReady = false
    let mutable sdmaBuf = Array.zeroCreate<byte> 0
    let mutable sdmaPos = 0
    let mutable sdmaTotal = 0
    let mutable sdmaPaused = false
    let mutable cmdInhibit = false
    let mutable dataInhibit = false
    let mutable datActive = false

    // --------------------------------------------------------- IRQ state
    let mutable prevIrqPending = false
    let mutable intxLevel = false

    // --------------------------------------------------------- Fault injection
    let cmdFaults = Queue<SdhciFault>()
    let dataFaults = Queue<SdhciFault>()
    let admaFaults = Queue<SdhciFault>()

    // --------------------------------------------------------- Helpers
    let tryDequeue (q: Queue<SdhciFault>) =
        if q.Count > 0 then Some (q.Dequeue()) else None

    let computeIrqPending () =
        let normalFired = (intStatus &&& intEnable &&& intSignalEn &&& SdhciInt.NORMAL_RW_MASK) <> 0us
        let errorFired = (errIntStatus &&& errIntEnable &&& errSignalEn) <> 0us
        normalFired || errorFired

    let updateIrq () =
        let pending = computeIrqPending ()
        if msiEnabled then
            if intxLevel then
                intxLevel <- false
                irq.SetIntx false
            if pending && not prevIrqPending then
                irq.SendMsi (msiAddr, uint32 msiData)
        else
            let newIntx = pending && ((pciCmd &&& PciCfg.CMD_INTX_DISABLE) = 0us)
            if newIntx <> intxLevel then
                intxLevel <- newIntx
                irq.SetIntx newIntx
        prevIrqPending <- pending

    let raiseNormalInt (bit: uint16) =
        let masked = bit &&& intEnable &&& SdhciInt.NORMAL_RW_MASK
        if masked <> 0us then
            intStatus <- intStatus ||| masked
            updateIrq ()

    let raiseErrorInt (bit: uint16) =
        let masked = bit &&& errIntEnable &&& SdhciErr.ALL_MASK
        if masked <> 0us then
            errIntStatus <- errIntStatus ||| masked
            updateIrq ()

    let normalIntStatusReg () =
        let errBit = if errIntStatus <> 0us then SdhciInt.ERROR else 0us
        (intStatus &&& SdhciInt.NORMAL_RW_MASK) ||| errBit

    let presentStateReg () =
        let mutable st = SdhciState.DAT_LVL_MASK ||| SdhciState.CMD_LVL
        match card with
        | Some c ->
            st <- st ||| SdhciState.CARD_PRESENT ||| SdhciState.CARD_STABLE ||| SdhciState.CD_PIN_LEVEL
            if not c.IsWriteProtected then
                st <- st ||| SdhciState.WRITE_PROTECT
        | None -> ()
        if cmdInhibit then st <- st ||| SdhciState.CMD_INHIBIT
        if dataInhibit then st <- st ||| SdhciState.DATA_INHIBIT
        if datActive then st <- st ||| SdhciState.DAT_ACTIVE
        match xferKind with
        | XferPioRead ->
            st <- st ||| SdhciState.DOING_READ
            if pioReady then st <- st ||| SdhciState.DATA_AVAILABLE
        | XferPioWrite ->
            st <- st ||| SdhciState.DOING_WRITE
            if pioReady then st <- st ||| SdhciState.SPACE_AVAILABLE
        | XferSdmaRead | XferAdmaRead ->
            st <- st ||| SdhciState.DOING_READ
        | XferSdmaWrite | XferAdmaWrite ->
            st <- st ||| SdhciState.DOING_WRITE
        | XferNone -> ()
        st

    let clearDataTransferState () =
        xferKind <- XferNone
        xferOpenEnded <- false
        xferBlocksRemaining <- 0
        pioPos <- 0
        pioReady <- false
        pioSourceData <- None
        sdmaBuf <- [||]
        sdmaPos <- 0
        sdmaTotal <- 0
        sdmaPaused <- false
        dataInhibit <- false
        datActive <- false

    let abortDataTransfer () =
        match card with
        | Some c -> c.FinishDataTransfer()
        | None -> ()
        clearDataTransferState ()

    let effectiveBlockSize () =
        let sz = int (blockSizeReg &&& 0x0FFFus)
        if sz = 0 then 512 else sz

    let sdmaBoundaryBytes () =
        let code = int ((blockSizeReg >>> 12) &&& 0x7us)
        4096UL <<< code

    let maybeAutoCmd12 () =
        if xferMulti && ((transferMode &&& SdhciTrns.AUTO_CMD_MASK) = SdhciTrns.AUTO_CMD12) then
            match card with
            | Some c ->
                let res = c.ExecuteCommand(12, 0u)
                match res.Response with
                | Resp48 r0 -> resp.[3] <- r0 // SDHCI puts Auto CMD12 response in RESP3
                | _ ->
                    autoCmdErr <- autoCmdErr ||| SdhciAutoCmdErr.TIMEOUT
                    raiseErrorInt SdhciErr.AUTO_CMD
            | None ->
                autoCmdErr <- autoCmdErr ||| SdhciAutoCmdErr.NOT_EXEC
                raiseErrorInt SdhciErr.AUTO_CMD

    let finishTransferSuccess () =
        let wasMulti = xferMulti
        if (transferMode &&& SdhciTrns.BLK_CNT_EN) <> 0us then
            blockCount <- 0us
        match card with
        | Some c -> c.FinishDataTransfer()
        | None -> ()
        clearDataTransferState ()
        xferMulti <- wasMulti
        maybeAutoCmd12 ()
        xferMulti <- false
        raiseNormalInt SdhciInt.DATA_END

    let raiseDataFault (f: SdhciFault) =
        abortDataTransfer ()
        match f with
        | DataTimeout -> raiseErrorInt SdhciErr.DATA_TIMEOUT
        | DataCrcError -> raiseErrorInt SdhciErr.DATA_CRC
        | DataEndBitError -> raiseErrorInt SdhciErr.DATA_END_BIT
        | AdmaError st ->
            admaErrStatus <- st
            raiseErrorInt SdhciErr.ADMA
        | _ -> raiseErrorInt SdhciErr.DATA_CRC

    let readLeU16 (buf: byte[]) (off: int) =
        uint16 buf.[off] ||| (uint16 buf.[off + 1] <<< 8)

    let readLeU32 (buf: byte[]) (off: int) =
        uint32 buf.[off]
        ||| (uint32 buf.[off + 1] <<< 8)
        ||| (uint32 buf.[off + 2] <<< 16)
        ||| (uint32 buf.[off + 3] <<< 24)

    let readLeU64 (buf: byte[]) (off: int) =
        uint64 (readLeU32 buf off) ||| (uint64 (readLeU32 buf (off + 4)) <<< 32)

    let busMasterEnabled () = (pciCmd &&& PciCfg.CMD_BUS_MASTER) <> 0us

    // --------------------------------------------------------- PIO helpers
    let loadNextPioReadBlock (c: SdCard) : bool =
        match tryDequeue dataFaults with
        | Some f ->
            raiseDataFault f
            false
        | None ->
            match pioSourceData with
            | Some src ->
                let copyLen = min (min xferBlockLen pioBuf.Length) src.Length
                Array.fill pioBuf 0 (min xferBlockLen pioBuf.Length) 0uy
                Array.Copy(src, 0, pioBuf, 0, copyLen)
                pioPos <- 0
                pioReady <- true
                raiseNormalInt SdhciInt.DATA_AVAIL
                true
            | None ->
                if not (c.ReadBlock(xferLba, pioBuf, 0, xferBlockLen)) then
                    abortDataTransfer ()
                    raiseErrorInt SdhciErr.DATA_END_BIT
                    false
                else
                    pioPos <- 0
                    pioReady <- true
                    raiseNormalInt SdhciInt.DATA_AVAIL
                    true

    let startPioReadBuffer (c: SdCard) (data: byte[]) (blkLen: int) =
        xferKind <- XferPioRead
        xferLba <- 0L
        xferBlockLen <- blkLen
        xferMulti <- false
        xferOpenEnded <- false
        xferBlocksRemaining <- 1
        pioSourceData <- Some data
        dataInhibit <- true
        datActive <- true
        loadNextPioReadBlock c |> ignore

    let startPioRead (c: SdCard) (lba: int64) (blkLen: int) (multi: bool) =
        xferKind <- XferPioRead
        xferLba <- lba
        xferBlockLen <- blkLen
        xferMulti <- multi
        xferOpenEnded <- multi && ((transferMode &&& SdhciTrns.BLK_CNT_EN) = 0us)
        xferBlocksRemaining <-
            if not multi then 1
            elif xferOpenEnded then Int32.MaxValue
            else int blockCount
        dataInhibit <- true
        datActive <- true
        if not xferOpenEnded && xferBlocksRemaining = 0 then
            finishTransferSuccess ()
        else
            loadNextPioReadBlock c |> ignore

    let startPioWrite (lba: int64) (blkLen: int) (multi: bool) =
        xferKind <- XferPioWrite
        xferLba <- lba
        xferBlockLen <- blkLen
        xferMulti <- multi
        xferOpenEnded <- multi && ((transferMode &&& SdhciTrns.BLK_CNT_EN) = 0us)
        xferBlocksRemaining <-
            if not multi then 1
            elif xferOpenEnded then Int32.MaxValue
            else int blockCount
        dataInhibit <- true
        datActive <- true
        if not xferOpenEnded && xferBlocksRemaining = 0 then
            finishTransferSuccess ()
        else
            pioPos <- 0
            pioReady <- true
            raiseNormalInt SdhciInt.SPACE_AVAIL

    let readPioDword () : uint32 =
        if xferKind <> XferPioRead || not pioReady then
            0u
        else
            let v = readLeU32 pioBuf pioPos
            pioPos <- pioPos + 4
            if pioPos >= xferBlockLen then
                pioReady <- false
                xferLba <- xferLba + 1L
                if not xferOpenEnded then
                    xferBlocksRemaining <- xferBlocksRemaining - 1
                    if blockCount > 0us && (transferMode &&& SdhciTrns.BLK_CNT_EN) <> 0us then
                        blockCount <- blockCount - 1us
                if not xferOpenEnded && xferBlocksRemaining <= 0 then
                    finishTransferSuccess ()
                else
                    match card with
                    | Some c -> loadNextPioReadBlock c |> ignore
                    | None ->
                        abortDataTransfer ()
                        raiseNormalInt SdhciInt.CARD_REMOVE
            v

    let writePioDword (v: uint32) =
        if xferKind = XferPioWrite && pioReady then
            pioBuf.[pioPos]     <- byte (v &&& 0xFFu)
            pioBuf.[pioPos + 1] <- byte ((v >>> 8) &&& 0xFFu)
            pioBuf.[pioPos + 2] <- byte ((v >>> 16) &&& 0xFFu)
            pioBuf.[pioPos + 3] <- byte ((v >>> 24) &&& 0xFFu)
            pioPos <- pioPos + 4
            if pioPos >= xferBlockLen then
                pioReady <- false
                match tryDequeue dataFaults with
                | Some f -> raiseDataFault f
                | None ->
                    match card with
                    | None ->
                        abortDataTransfer ()
                        raiseNormalInt SdhciInt.CARD_REMOVE
                    | Some c ->
                        if not (c.WriteBlock(xferLba, pioBuf, 0, xferBlockLen)) then
                            abortDataTransfer ()
                            raiseErrorInt SdhciErr.DATA_TIMEOUT
                        else
                            xferLba <- xferLba + 1L
                            if not xferOpenEnded then
                                xferBlocksRemaining <- xferBlocksRemaining - 1
                                if blockCount > 0us && (transferMode &&& SdhciTrns.BLK_CNT_EN) <> 0us then
                                    blockCount <- blockCount - 1us
                            if not xferOpenEnded && xferBlocksRemaining <= 0 then
                                finishTransferSuccess ()
                            else
                                pioPos <- 0
                                pioReady <- true
                                raiseNormalInt SdhciInt.SPACE_AVAIL

    // --------------------------------------------------------- SDMA engine
    let pumpSdma () =
        if not (busMasterEnabled ()) then
            abortDataTransfer ()
            raiseErrorInt SdhciErr.DATA_TIMEOUT
        else
            match tryDequeue dataFaults with
            | Some f -> raiseDataFault f
            | None ->
                let boundary = sdmaBoundaryBytes ()
                let curAddr = uint64 sdmaAddr
                let distToBoundary = boundary - (curAddr &&& (boundary - 1UL))
                let remaining = sdmaTotal - sdmaPos
                let chunk = int (min (uint64 remaining) distToBoundary)
                let isRead = (xferKind = XferSdmaRead)
                let ok =
                    if isRead then dmaMem.Write(curAddr, sdmaBuf, sdmaPos, chunk)
                    else dmaMem.Read(curAddr, sdmaBuf, sdmaPos, chunk)
                if not ok then
                    abortDataTransfer ()
                    raiseErrorInt SdhciErr.DATA_TIMEOUT
                else
                    sdmaPos <- sdmaPos + chunk
                    sdmaAddr <- uint32 (curAddr + uint64 chunk)
                    if sdmaPos < sdmaTotal then
                        // Hit SDMA buffer boundary: pause and raise DMA_END until driver writes SDMA_ADDR.
                        sdmaPaused <- true
                        raiseNormalInt SdhciInt.DMA_END
                    else
                        sdmaPaused <- false
                        if not isRead then
                            match card with
                            | None ->
                                abortDataTransfer ()
                                raiseNormalInt SdhciInt.CARD_REMOVE
                            | Some c ->
                                let mutable okW = true
                                let mutable off = 0
                                let mutable lba = xferLba
                                while okW && off < sdmaTotal do
                                    okW <- c.WriteBlock(lba, sdmaBuf, off, xferBlockLen)
                                    off <- off + xferBlockLen
                                    lba <- lba + 1L
                                if okW then finishTransferSuccess ()
                                else
                                    abortDataTransfer ()
                                    raiseErrorInt SdhciErr.DATA_TIMEOUT
                        else
                            finishTransferSuccess ()

    let startSdma (c: SdCard) (isRead: bool) (lba: int64) (blkLen: int) (multi: bool) =
        let blkCnt =
            if not multi then 1
            elif (transferMode &&& SdhciTrns.BLK_CNT_EN) <> 0us then int blockCount
            else int blockCount
        xferKind <- if isRead then XferSdmaRead else XferSdmaWrite
        xferLba <- lba
        xferBlockLen <- blkLen
        xferMulti <- multi
        xferBlocksRemaining <- blkCnt
        dataInhibit <- true
        datActive <- true
        if blkCnt = 0 then
            finishTransferSuccess ()
        else
            sdmaTotal <- blkCnt * blkLen
            sdmaBuf <- Array.zeroCreate<byte> sdmaTotal
            sdmaPos <- 0
            sdmaPaused <- false
            if isRead then
                let mutable ok = true
                let mutable off = 0
                let mutable curLba = lba
                while ok && off < sdmaTotal do
                    ok <- c.ReadBlock(curLba, sdmaBuf, off, blkLen)
                    off <- off + blkLen
                    curLba <- curLba + 1L
                if not ok then
                    abortDataTransfer ()
                    raiseErrorInt SdhciErr.DATA_END_BIT
                else
                    pumpSdma ()
            else
                pumpSdma ()

    let startSdmaBuffer (data: byte[]) (blkLen: int) =
        xferKind <- XferSdmaRead
        xferLba <- 0L
        xferBlockLen <- blkLen
        xferMulti <- false
        xferBlocksRemaining <- 1
        dataInhibit <- true
        datActive <- true
        sdmaTotal <- blkLen
        sdmaBuf <- Array.zeroCreate<byte> sdmaTotal
        Array.Copy(data, 0, sdmaBuf, 0, min data.Length sdmaTotal)
        sdmaPos <- 0
        sdmaPaused <- false
        pumpSdma ()

    // --------------------------------------------------------- ADMA2 engine (32-bit & 64-bit)
    let runAdma2 (c: SdCard) (isRead: bool) (is64: bool) (lba: int64) (blkLen: int) (multi: bool) (sourceData: byte[] option) =
        let blkCntEnabled = (transferMode &&& SdhciTrns.BLK_CNT_EN) <> 0us
        let blkCnt =
            if not multi then 1
            elif blkCntEnabled then int blockCount
            else 0
        xferKind <- if isRead then XferAdmaRead else XferAdmaWrite
        xferLba <- lba
        xferBlockLen <- blkLen
        xferMulti <- multi
        dataInhibit <- true
        datActive <- true
        admaErrStatus <- SdhciAdmaErr.ST_STOP

        if not (busMasterEnabled ()) then
            abortDataTransfer ()
            admaErrStatus <- SdhciAdmaErr.ST_FDS
            raiseErrorInt SdhciErr.ADMA
        else
            match tryDequeue admaFaults with
            | Some (AdmaError st) ->
                abortDataTransfer ()
                admaErrStatus <- st
                raiseErrorInt SdhciErr.ADMA
            | _ ->
                match tryDequeue dataFaults with
                | Some f -> raiseDataFault f
                | None ->
                    let expectedTotal =
                        if not multi || blkCntEnabled then Some (blkCnt * blkLen)
                        else None
                    let descSz = if is64 then Adma2Attr.DESC64_SIZE else Adma2Attr.DESC32_SIZE
                    let descBuf = Array.zeroCreate<byte> descSz
                    let segments = ResizeArray<uint64 * int>()
                    let mutable descAddr = admaAddr
                    let mutable totalDescBytes = 0
                    let mutable doneWalk = false
                    let mutable failed = false
                    let mutable raiseDmaInt = false
                    let mutable steps = 0
                    let maxSteps = 65536

                    while not doneWalk && not failed do
                        if steps >= maxSteps then
                            admaErrStatus <- SdhciAdmaErr.ST_FDS
                            failed <- true
                        else
                            steps <- steps + 1
                            admaAddr <- descAddr
                            if not (dmaMem.Read(descAddr, descBuf, 0, descSz)) then
                                admaErrStatus <- SdhciAdmaErr.ST_FDS
                                failed <- true
                            else
                                let attr = readLeU16 descBuf 0
                                let rawLen = int (readLeU16 descBuf 2)
                                let len = if rawLen = 0 then 65536 else rawLen
                                let targetAddr =
                                    if is64 then readLeU64 descBuf 4
                                    else uint64 (readLeU32 descBuf 4)
                                let isValid = (attr &&& Adma2Attr.VALID) <> 0us
                                let isEnd   = (attr &&& Adma2Attr.END) <> 0us
                                let isInt   = (attr &&& Adma2Attr.INT) <> 0us
                                let act     = attr &&& Adma2Attr.ACT_MASK

                                if not isValid then
                                    admaErrStatus <- SdhciAdmaErr.ST_FDS
                                    failed <- true
                                else
                                    if isInt then raiseDmaInt <- true
                                    match act with
                                    | a when a = Adma2Attr.ACT_NOP || a = Adma2Attr.ACT_RSV ->
                                        descAddr <- descAddr + uint64 descSz
                                        if isEnd then doneWalk <- true
                                    | a when a = Adma2Attr.ACT_LINK ->
                                        if isEnd then
                                            doneWalk <- true
                                        else
                                            descAddr <- targetAddr
                                    | a when a = Adma2Attr.ACT_TRAN ->
                                        segments.Add(targetAddr, len)
                                        totalDescBytes <- totalDescBytes + len
                                        descAddr <- descAddr + uint64 descSz
                                        if isEnd then doneWalk <- true
                                    | _ ->
                                        admaErrStatus <- SdhciAdmaErr.ST_FDS
                                        failed <- true

                    if not failed then
                        match expectedTotal with
                        | Some exp when totalDescBytes <> exp ->
                            admaErrStatus <- SdhciAdmaErr.LEN_MISMATCH ||| SdhciAdmaErr.ST_TFR
                            failed <- true
                        | None when totalDescBytes % blkLen <> 0 ->
                            admaErrStatus <- SdhciAdmaErr.LEN_MISMATCH ||| SdhciAdmaErr.ST_TFR
                            failed <- true
                        | _ -> ()

                    if failed then
                        abortDataTransfer ()
                        raiseErrorInt SdhciErr.ADMA
                    else
                        admaAddr <- descAddr
                        let dataBuf = Array.zeroCreate<byte> totalDescBytes
                        if isRead then
                            let mutable ok = true
                            match sourceData with
                            | Some src ->
                                Array.Copy(src, 0, dataBuf, 0, min totalDescBytes src.Length)
                            | None ->
                                let mutable off = 0
                                let mutable curLba = lba
                                while ok && off < totalDescBytes do
                                    ok <- c.ReadBlock(curLba, dataBuf, off, blkLen)
                                    off <- off + blkLen
                                    curLba <- curLba + 1L
                            if not ok then
                                abortDataTransfer ()
                                raiseErrorInt SdhciErr.DATA_END_BIT
                            else
                                let mutable dOff = 0
                                let mutable okDma = true
                                for (segAddr, segLen) in segments do
                                    if okDma then
                                        okDma <- dmaMem.Write(segAddr, dataBuf, dOff, segLen)
                                        dOff <- dOff + segLen
                                if not okDma then
                                    abortDataTransfer ()
                                    admaErrStatus <- SdhciAdmaErr.ST_TFR
                                    raiseErrorInt SdhciErr.ADMA
                                else
                                    if raiseDmaInt then raiseNormalInt SdhciInt.DMA_END
                                    finishTransferSuccess ()
                        else
                            let mutable dOff = 0
                            let mutable okDma = true
                            for (segAddr, segLen) in segments do
                                if okDma then
                                    okDma <- dmaMem.Read(segAddr, dataBuf, dOff, segLen)
                                    dOff <- dOff + segLen
                            if not okDma then
                                abortDataTransfer ()
                                admaErrStatus <- SdhciAdmaErr.ST_TFR
                                raiseErrorInt SdhciErr.ADMA
                            else
                                let mutable ok = true
                                let mutable off = 0
                                let mutable curLba = lba
                                while ok && off < totalDescBytes do
                                    ok <- c.WriteBlock(curLba, dataBuf, off, blkLen)
                                    off <- off + blkLen
                                    curLba <- curLba + 1L
                                if not ok then
                                    abortDataTransfer ()
                                    raiseErrorInt SdhciErr.DATA_TIMEOUT
                                else
                                    if raiseDmaInt then raiseNormalInt SdhciInt.DMA_END
                                    finishTransferSuccess ()

    // --------------------------------------------------------- Command execution
    let startDataOp (c: SdCard) (op: SdDataOp) =
        let blkLen = effectiveBlockSize ()
        let dmaEn = (transferMode &&& SdhciTrns.DMA) <> 0us
        let dmaMode = hostCtrl1 &&& SdhciHostCtrl.DMA_MASK
        match op with
        | DataNone -> ()
        | DataRead (lba, _cardBlkLen, multi) ->
            if dmaEn then
                match dmaMode with
                | m when m = SdhciHostCtrl.DMA_SDMA -> startSdma c true lba blkLen multi
                | m when m = SdhciHostCtrl.DMA_ADMA32 -> runAdma2 c true false lba blkLen multi None
                | m when m = SdhciHostCtrl.DMA_ADMA64 -> runAdma2 c true true lba blkLen multi None
                | _ ->
                    abortDataTransfer ()
                    admaErrStatus <- SdhciAdmaErr.ST_FDS
                    raiseErrorInt SdhciErr.ADMA
            else
                startPioRead c lba blkLen multi
        | DataReadBuffer data ->
            if dmaEn then
                match dmaMode with
                | m when m = SdhciHostCtrl.DMA_SDMA -> startSdmaBuffer data blkLen
                | m when m = SdhciHostCtrl.DMA_ADMA32 -> runAdma2 c true false 0L blkLen false (Some data)
                | m when m = SdhciHostCtrl.DMA_ADMA64 -> runAdma2 c true true 0L blkLen false (Some data)
                | _ ->
                    abortDataTransfer ()
                    admaErrStatus <- SdhciAdmaErr.ST_FDS
                    raiseErrorInt SdhciErr.ADMA
            else
                startPioReadBuffer c data blkLen
        | DataWrite (lba, _cardBlkLen, multi) ->
            if dmaEn then
                match dmaMode with
                | m when m = SdhciHostCtrl.DMA_SDMA -> startSdma c false lba blkLen multi
                | m when m = SdhciHostCtrl.DMA_ADMA32 -> runAdma2 c false false lba blkLen multi None
                | m when m = SdhciHostCtrl.DMA_ADMA64 -> runAdma2 c false true lba blkLen multi None
                | _ ->
                    abortDataTransfer ()
                    admaErrStatus <- SdhciAdmaErr.ST_FDS
                    raiseErrorInt SdhciErr.ADMA
            else
                startPioWrite lba blkLen multi

    let executeCommand (cmdVal: uint16) =
        commandReg <- cmdVal
        let idx = SdhciCmd.indexOf cmdVal
        let respType = cmdVal &&& SdhciCmd.RESP_MASK
        let hasData = (cmdVal &&& SdhciCmd.DATA_PRESENT) <> 0us
        let isAbort = idx = 12 || (cmdVal &&& SdhciCmd.TYPE_MASK) = SdhciCmd.TYPE_ABORT

        // Check command fault injection first.
        match tryDequeue cmdFaults with
        | Some CmdTimeout -> raiseErrorInt SdhciErr.CMD_TIMEOUT
        | Some CmdCrcError -> raiseErrorInt SdhciErr.CMD_CRC
        | Some CmdEndBitError -> raiseErrorInt SdhciErr.CMD_END_BIT
        | Some CmdIndexError -> raiseErrorInt SdhciErr.CMD_INDEX
        | _ ->
            match card with
            | None ->
                if respType <> SdhciCmd.RESP_NONE then
                    raiseErrorInt SdhciErr.CMD_TIMEOUT
                else
                    raiseNormalInt SdhciInt.RESPONSE
            | Some c ->
                let hadActiveData = xferKind <> XferNone
                if isAbort || idx = 0 then
                    clearDataTransferState ()
                let result = c.ExecuteCommand(idx, argument)
                match result.Response with
                | Timeout ->
                    raiseErrorInt SdhciErr.CMD_TIMEOUT
                | NoResponse ->
                    raiseNormalInt SdhciInt.RESPONSE
                    if respType = SdhciCmd.RESP_SHORT_BUSY || (isAbort && hadActiveData) then
                        raiseNormalInt SdhciInt.DATA_END
                | Resp48 r0 ->
                    resp.[0] <- r0
                    raiseNormalInt SdhciInt.RESPONSE
                    if respType = SdhciCmd.RESP_SHORT_BUSY || (isAbort && hadActiveData) then
                        raiseNormalInt SdhciInt.DATA_END
                    if hasData && result.DataOp <> DataNone then
                        startDataOp c result.DataOp
                | Resp136 (r0, r1, r2, r3) ->
                    resp.[0] <- r0
                    resp.[1] <- r1
                    resp.[2] <- r2
                    resp.[3] <- r3
                    raiseNormalInt SdhciInt.RESPONSE

    // --------------------------------------------------------- Software reset
    let resetAll () =
        abortDataTransfer ()
        sdmaAddr <- 0u
        blockSizeReg <- 0us
        blockCount <- 0us
        argument <- 0u
        transferMode <- 0us
        commandReg <- 0us
        Array.fill resp 0 4 0u
        hostCtrl1 <- 0uy
        powerCtrl <- 0uy
        blockGapCtrl <- 0uy
        wakeupCtrl <- 0uy
        clockCtrl <- 0us
        clockStablePolls <- 0
        timeoutCtrl <- 0uy
        intStatus <- 0us
        errIntStatus <- 0us
        intEnable <- 0us
        errIntEnable <- 0us
        intSignalEn <- 0us
        errSignalEn <- 0us
        autoCmdErr <- 0us
        hostCtrl2 <- 0us
        admaErrStatus <- 0uy
        admaAddr <- 0UL
        sharedBusCtrl <- 0u
        cmdInhibit <- false
        updateIrq ()

    let doSwReset (mask: byte) =
        if (mask &&& SdhciReset.ALL) <> 0uy then
            resetAll ()
        else
            if (mask &&& SdhciReset.CMD) <> 0uy then
                cmdInhibit <- false
                intStatus <- intStatus &&& ~~~SdhciInt.RESPONSE
            if (mask &&& SdhciReset.DATA) <> 0uy then
                // Note: per SDHCI 3.0 & rbt-os drivers/storage/sdhci.fs, Card Removal (0x80)
                // and Error Interrupt Status survive a CMD/DAT line reset.
                abortDataTransfer ()
                intStatus <- intStatus &&& ~~~(SdhciInt.DATA_AVAIL ||| SdhciInt.SPACE_AVAIL ||| SdhciInt.DMA_END ||| SdhciInt.BLOCK_GAP)
            updateIrq ()

    // --------------------------------------------------------- MMIO core (dword-granular helpers)
    let readClockCtrl () =
        if (clockCtrl &&& SdhciClock.INT_EN) = 0us then
            clockCtrl &&& ~~~SdhciClock.INT_STABLE
        elif clockStablePolls > 0 then
            clockStablePolls <- clockStablePolls - 1
            clockCtrl &&& ~~~SdhciClock.INT_STABLE
        else
            clockCtrl ||| SdhciClock.INT_STABLE

    let writeClockCtrl (v: uint16) =
        let wasEn = (clockCtrl &&& SdhciClock.INT_EN) <> 0us
        let newEn = (v &&& SdhciClock.INT_EN) <> 0us
        clockCtrl <- v &&& ~~~SdhciClock.INT_STABLE
        if not newEn then
            clockStablePolls <- 0
        elif not wasEn && newEn then
            clockStablePolls <- cfg.ClockStablePolls

    let readMmioDword (alignedOff: int) : uint32 =
        match alignedOff with
        | 0x00 -> sdmaAddr
        | 0x04 -> uint32 blockSizeReg ||| (uint32 blockCount <<< 16)
        | 0x08 -> argument
        | 0x0C -> uint32 transferMode ||| (uint32 commandReg <<< 16)
        | 0x10 -> resp.[0]
        | 0x14 -> resp.[1]
        | 0x18 -> resp.[2]
        | 0x1C -> resp.[3]
        | 0x20 -> readPioDword ()
        | 0x24 -> presentStateReg ()
        | 0x28 ->
            uint32 hostCtrl1
            ||| (uint32 powerCtrl <<< 8)
            ||| (uint32 blockGapCtrl <<< 16)
            ||| (uint32 wakeupCtrl <<< 24)
        | 0x2C ->
            let clk = readClockCtrl ()
            uint32 clk ||| (uint32 timeoutCtrl <<< 16) // byte 0x2F (SW_RESET) always reads 0
        | 0x30 -> uint32 (normalIntStatusReg ()) ||| (uint32 errIntStatus <<< 16)
        | 0x34 -> uint32 intEnable ||| (uint32 errIntEnable <<< 16)
        | 0x38 -> uint32 intSignalEn ||| (uint32 errSignalEn <<< 16)
        | 0x3C -> uint32 autoCmdErr ||| (uint32 hostCtrl2 <<< 16)
        | 0x40 -> caps0
        | 0x44 -> caps1
        | 0x48 -> 0x00000000u // Max Current Capabilities (0 = vendor-defined)
        | 0x4C -> 0x00000000u
        | 0x50 -> 0x00000000u // Force Event registers are WO
        | 0x54 -> uint32 admaErrStatus
        | 0x58 -> uint32 (admaAddr &&& 0xFFFFFFFFUL)
        | 0x5C -> uint32 (admaAddr >>> 32)
        | 0xE0 -> sharedBusCtrl
        | 0xFC ->
            let slotInt = if computeIrqPending () then 1u else 0u
            slotInt ||| (uint32 hostVersion <<< 16)
        | _ -> 0u

    let writeMmioDword (alignedOff: int) (v: uint32) =
        match alignedOff with
        | 0x00 ->
            sdmaAddr <- v
            if sdmaPaused then
                sdmaPaused <- false
                pumpSdma ()
        | 0x04 ->
            blockSizeReg <- uint16 (v &&& 0x7FFFu)
            blockCount <- uint16 (v >>> 16)
        | 0x08 ->
            argument <- v
        | 0x0C ->
            transferMode <- uint16 (v &&& 0xFFFFu)
            executeCommand (uint16 (v >>> 16))
        | 0x20 ->
            writePioDword v
        | 0x28 ->
            hostCtrl1 <- byte (v &&& 0xFFu)
            powerCtrl <- byte ((v >>> 8) &&& 0xFFu)
            blockGapCtrl <- byte ((v >>> 16) &&& 0xFFu)
            wakeupCtrl <- byte ((v >>> 24) &&& 0xFFu)
        | 0x2C ->
            writeClockCtrl (uint16 (v &&& 0xFFFFu))
            timeoutCtrl <- byte ((v >>> 16) &&& 0xFFu)
            let rst = byte ((v >>> 24) &&& 0xFFu)
            if rst <> 0uy then doSwReset rst
        | 0x30 ->
            let normClr = uint16 (v &&& 0x7FFFu)
            let errClr = uint16 (v >>> 16)
            intStatus <- intStatus &&& ~~~normClr
            errIntStatus <- errIntStatus &&& ~~~errClr
            updateIrq ()
        | 0x34 ->
            intEnable <- uint16 (v &&& 0xFFFFu)
            errIntEnable <- uint16 (v >>> 16)
            // SDHCI 3.0 §2.2.21: clearing status enable clears latched status bit.
            intStatus <- intStatus &&& intEnable
            errIntStatus <- errIntStatus &&& errIntEnable
            updateIrq ()
        | 0x38 ->
            intSignalEn <- uint16 (v &&& 0xFFFFu)
            errSignalEn <- uint16 (v >>> 16)
            updateIrq ()
        | 0x3C ->
            hostCtrl2 <- uint16 (v >>> 16)
        | 0x50 ->
            let forceAuto = uint16 (v &&& 0xFFFFu)
            let forceErr = uint16 (v >>> 16)
            if forceAuto <> 0us then
                autoCmdErr <- autoCmdErr ||| forceAuto
                raiseErrorInt SdhciErr.AUTO_CMD
            if forceErr <> 0us then
                raiseErrorInt forceErr
        | 0x58 ->
            admaAddr <- (admaAddr &&& 0xFFFFFFFF00000000UL) ||| uint64 v
        | 0x5C ->
            admaAddr <- (admaAddr &&& 0x00000000FFFFFFFFUL) ||| (uint64 v <<< 32)
        | 0xE0 ->
            sharedBusCtrl <- v
        | _ -> ()

    // --------------------------------------------------------- PCI config helpers
    let readPciConfigByte (off: int) : byte =
        match off with
        | 0x00 -> byte (cfg.VendorId &&& 0xFFus)
        | 0x01 -> byte (cfg.VendorId >>> 8)
        | 0x02 -> byte (cfg.DeviceId &&& 0xFFus)
        | 0x03 -> byte (cfg.DeviceId >>> 8)
        | 0x04 -> byte (pciCmd &&& 0xFFus)
        | 0x05 -> byte (pciCmd >>> 8)
        | 0x06 -> byte (PciCfg.STATUS_CAP_LIST ||| (if computeIrqPending () && not msiEnabled then PciCfg.STATUS_INT else 0us))
        | 0x07 -> 0x00uy
        | 0x08 -> cfg.RevisionId
        | 0x09 -> byte (PciCfg.SDHCI_CLASS_CODE &&& 0xFFu)
        | 0x0A -> byte ((PciCfg.SDHCI_CLASS_CODE >>> 8) &&& 0xFFu)
        | 0x0B -> byte ((PciCfg.SDHCI_CLASS_CODE >>> 16) &&& 0xFFu)
        | 0x0E -> 0x00uy // Type 0 header
        | 0x10 -> byte (pciBar0 &&& 0xFFu)
        | 0x11 -> byte ((pciBar0 >>> 8) &&& 0xFFu)
        | 0x12 -> byte ((pciBar0 >>> 16) &&& 0xFFu)
        | 0x13 -> byte ((pciBar0 >>> 24) &&& 0xFFu)
        | 0x2C -> byte (cfg.SubsystemVendorId &&& 0xFFus)
        | 0x2D -> byte (cfg.SubsystemVendorId >>> 8)
        | 0x2E -> byte (cfg.SubsystemId &&& 0xFFus)
        | 0x2F -> byte (cfg.SubsystemId >>> 8)
        | 0x34 -> byte PciCfg.PM_CAP
        | 0x3C -> pciIntLine
        | 0x3D -> 0x01uy // INTA#
        | 0x40 -> 0x00uy // Slot Info: 1 slot (bits 6:4 = 0), first BAR = BAR0 (bits 2:0 = 0)
        // PM Capability at 0x80
        | 0x80 -> 0x01uy // Cap ID: Power Management
        | 0x81 -> byte PciCfg.MSI_CAP
        | 0x82 -> 0x03uy // PMC version 3
        | 0x83 -> 0x00uy
        | 0x84 -> byte (pmcsr &&& 0xFFus)
        | 0x85 -> byte (pmcsr >>> 8)
        // MSI Capability at 0x90 (64-bit capable, single vector)
        | 0x90 -> 0x05uy // Cap ID: MSI
        | 0x91 -> 0x00uy // End of cap list
        | 0x92 -> (if msiEnabled then 0x81uy else 0x80uy) // 64-bit capable (bit 7), enable (bit 0)
        | 0x93 -> 0x00uy
        | 0x94 -> byte (msiAddr &&& 0xFFUL)
        | 0x95 -> byte ((msiAddr >>> 8) &&& 0xFFUL)
        | 0x96 -> byte ((msiAddr >>> 16) &&& 0xFFUL)
        | 0x97 -> byte ((msiAddr >>> 24) &&& 0xFFUL)
        | 0x98 -> byte ((msiAddr >>> 32) &&& 0xFFUL)
        | 0x99 -> byte ((msiAddr >>> 40) &&& 0xFFUL)
        | 0x9A -> byte ((msiAddr >>> 48) &&& 0xFFUL)
        | 0x9B -> byte ((msiAddr >>> 56) &&& 0xFFUL)
        | 0x9C -> byte (msiData &&& 0xFFus)
        | 0x9D -> byte (msiData >>> 8)
        | _ -> 0x00uy

    let writePciConfigDword (alignedOff: int) (v: uint32) =
        match alignedOff with
        | 0x04 ->
            let mask = PciCfg.CMD_MEM_SPACE ||| PciCfg.CMD_BUS_MASTER ||| PciCfg.CMD_INTX_DISABLE
            pciCmd <- uint16 (v &&& 0xFFFFu) &&& mask
            updateIrq ()
        | 0x10 ->
            // 4 KiB 32-bit non-prefetchable memory BAR0.
            let barMask = uint32 ~~~(SdhciReg.BAR_SIZE - 1)
            pciBar0 <- v &&& barMask
        | 0x3C ->
            pciIntLine <- byte (v &&& 0xFFu)
        | 0x84 ->
            pmcsr <- uint16 (v &&& 0x0003u)
        | 0x90 ->
            let ctrl = uint16 (v >>> 16)
            msiEnabled <- (ctrl &&& 0x0001us) <> 0us
            updateIrq ()
        | 0x94 ->
            msiAddr <- (msiAddr &&& 0xFFFFFFFF00000000UL) ||| uint64 v
        | 0x98 ->
            msiAddr <- (msiAddr &&& 0x00000000FFFFFFFFUL) ||| (uint64 v <<< 32)
        | 0x9C ->
            msiData <- uint16 (v &&& 0xFFFFu)
        | _ -> ()

    // --------------------------------------------------------- Public API
    member _.Card = card
    member _.IsIrqAsserted = computeIrqPending ()
    member _.IsIntxLevel = intxLevel
    member _.IsMsiEnabled = msiEnabled
    member _.Bar0Address = pciBar0

    /// Hot-insert a card into the slot (resets card to Idle, updates Present State, latches CARD_INSERT).
    member _.InsertCard(newCard: SdCard) =
        newCard.Reset()
        card <- Some newCard
        raiseNormalInt SdhciInt.CARD_INSERT

    /// Hot-remove the card from the slot (aborts any in-flight transfer, latches CARD_REMOVE).
    member _.RemoveCard() =
        if card.IsSome then
            abortDataTransfer ()
            card <- None
            raiseNormalInt SdhciInt.CARD_REMOVE

    /// Queue a fault for injection on the next matching operation.
    member _.InjectFault(fault: SdhciFault) =
        match fault with
        | CmdTimeout | CmdCrcError | CmdEndBitError | CmdIndexError -> cmdFaults.Enqueue fault
        | DataTimeout | DataCrcError | DataEndBitError -> dataFaults.Enqueue fault
        | AdmaError _ -> admaFaults.Enqueue fault

    /// Clear all pending injected faults.
    member _.ClearFaults() =
        cmdFaults.Clear()
        dataFaults.Clear()
        admaFaults.Clear()

    // --------------------------------------------------------- PCI config space accessors
    member _.PciRead8(off: int) : byte =
        if off < 0 || off >= 256 then 0xFFuy else readPciConfigByte off

    member _.PciRead16(off: int) : uint16 =
        if off < 0 || off + 1 >= 256 then 0xFFFFus
        else uint16 (readPciConfigByte off) ||| (uint16 (readPciConfigByte (off + 1)) <<< 8)

    member _.PciRead32(off: int) : uint32 =
        if off < 0 || off + 3 >= 256 then 0xFFFFFFFFu
        else
            uint32 (readPciConfigByte off)
            ||| (uint32 (readPciConfigByte (off + 1)) <<< 8)
            ||| (uint32 (readPciConfigByte (off + 2)) <<< 16)
            ||| (uint32 (readPciConfigByte (off + 3)) <<< 24)

    member _.PciWrite8(off: int, v: byte) =
        if off >= 0 && off < 256 then
            let aligned = off &&& ~~~3
            let shift = (off &&& 3) * 8
            let cur =
                uint32 (readPciConfigByte aligned)
                ||| (uint32 (readPciConfigByte (aligned + 1)) <<< 8)
                ||| (uint32 (readPciConfigByte (aligned + 2)) <<< 16)
                ||| (uint32 (readPciConfigByte (aligned + 3)) <<< 24)
            let updated = (cur &&& ~~~(0xFFu <<< shift)) ||| (uint32 v <<< shift)
            writePciConfigDword aligned updated

    member _.PciWrite16(off: int, v: uint16) =
        if off >= 0 && off + 1 < 256 then
            let aligned = off &&& ~~~3
            let shift = (off &&& 2) * 8
            let cur =
                uint32 (readPciConfigByte aligned)
                ||| (uint32 (readPciConfigByte (aligned + 1)) <<< 8)
                ||| (uint32 (readPciConfigByte (aligned + 2)) <<< 16)
                ||| (uint32 (readPciConfigByte (aligned + 3)) <<< 24)
            let updated = (cur &&& ~~~(0xFFFFu <<< shift)) ||| (uint32 v <<< shift)
            writePciConfigDword aligned updated

    member _.PciWrite32(off: int, v: uint32) =
        if off >= 0 && off + 3 < 256 then
            writePciConfigDword (off &&& ~~~3) v

    // --------------------------------------------------------- BAR0 MMIO accessors
    member _.Read8(off: int) : byte =
        if off < 0 || off >= SdhciReg.BAR_SIZE then 0xFFuy
        else
            let aligned = off &&& ~~~3
            let shift = (off &&& 3) * 8
            byte ((readMmioDword aligned >>> shift) &&& 0xFFu)

    member _.Read16(off: int) : uint16 =
        if off < 0 || off + 1 >= SdhciReg.BAR_SIZE then 0xFFFFus
        else
            let aligned = off &&& ~~~3
            let shift = (off &&& 2) * 8
            uint16 ((readMmioDword aligned >>> shift) &&& 0xFFFFu)

    member _.Read32(off: int) : uint32 =
        if off < 0 || off + 3 >= SdhciReg.BAR_SIZE then 0xFFFFFFFFu
        else readMmioDword (off &&& ~~~3)

    member _.Write8(off: int, v: byte) =
        if off >= 0 && off < SdhciReg.BAR_SIZE then
            match off with
            | 0x28 -> hostCtrl1 <- v
            | 0x29 -> powerCtrl <- v
            | 0x2A -> blockGapCtrl <- v
            | 0x2B -> wakeupCtrl <- v
            | 0x2E -> timeoutCtrl <- v
            | 0x2F -> if v <> 0uy then doSwReset v
            | _ ->
                let aligned = off &&& ~~~3
                let shift = (off &&& 3) * 8
                // Preserve W1C semantics: only write 1s to the target byte lane.
                if aligned = 0x30 then
                    writeMmioDword 0x30 (uint32 v <<< shift)
                else
                    let cur = readMmioDword aligned
                    let updated = (cur &&& ~~~(0xFFu <<< shift)) ||| (uint32 v <<< shift)
                    writeMmioDword aligned updated

    member _.Write16(off: int, v: uint16) =
        if off >= 0 && off + 1 < SdhciReg.BAR_SIZE then
            match off with
            | 0x04 -> blockSizeReg <- v &&& 0x7FFFus
            | 0x06 -> blockCount <- v
            | 0x0C -> transferMode <- v
            | 0x0E -> executeCommand v
            | 0x2C -> writeClockCtrl v
            | 0x30 ->
                intStatus <- intStatus &&& ~~~(v &&& SdhciInt.NORMAL_RW_MASK)
                updateIrq ()
            | 0x32 ->
                errIntStatus <- errIntStatus &&& ~~~v
                updateIrq ()
            | 0x34 ->
                intEnable <- v
                intStatus <- intStatus &&& intEnable
                updateIrq ()
            | 0x36 ->
                errIntEnable <- v
                errIntStatus <- errIntStatus &&& errIntEnable
                updateIrq ()
            | 0x38 ->
                intSignalEn <- v
                updateIrq ()
            | 0x3A ->
                errSignalEn <- v
                updateIrq ()
            | 0x3E -> hostCtrl2 <- v
            | 0x50 ->
                if v <> 0us then
                    autoCmdErr <- autoCmdErr ||| v
                    raiseErrorInt SdhciErr.AUTO_CMD
            | 0x52 ->
                if v <> 0us then raiseErrorInt v
            | _ ->
                let aligned = off &&& ~~~3
                let shift = (off &&& 2) * 8
                let cur = readMmioDword aligned
                let updated = (cur &&& ~~~(0xFFFFu <<< shift)) ||| (uint32 v <<< shift)
                writeMmioDword aligned updated

    member _.Write32(off: int, v: uint32) =
        if off >= 0 && off + 3 < SdhciReg.BAR_SIZE then
            writeMmioDword (off &&& ~~~3) v
