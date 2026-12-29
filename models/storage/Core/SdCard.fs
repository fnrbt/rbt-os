/// SD / SDHC / eMMC card state machine and backing byte storage.
///
/// Implements the SD Physical Layer Simplified Specification v3.01 and JEDEC
/// eMMC (JESD84-B51) command subset used by Linux mmc/sd and rbt-os `drivers/storage/sdhci.fs`:
///   CMD0, CMD1 (eMMC), CMD2, CMD3, CMD7, CMD8 (SD SEND_IF_COND / eMMC SEND_EXT_CSD),
///   CMD9, CMD12, CMD13, CMD16, CMD17, CMD18, CMD24, CMD25, CMD55 + ACMD41 (SD).
///
/// R2 (CID/CSD) responses are stored in SDHCI's 120-bit shifted layout
/// (omitting CRC7 and end bit, so spec bit `b` sits at response bit `b - 8`).
namespace FakeStorage

open System

/// SD card lifecycle states (CSR CURRENT_STATE values 0..7).
type SdCardState =
    | Idle   = 0
    | Ready  = 1
    | Ident  = 2
    | Stby   = 3
    | Tran   = 4
    | Data   = 5
    | Rcv    = 6
    | Prg    = 7

/// SD R1 card status register bit masks.
module SdStatus =
    let APP_CMD          = 0x00000020u
    let READY_FOR_DATA   = 0x00000100u
    let CURRENT_STATE_SH = 9
    let CURRENT_STATE_MK = 0x00001E00u
    let ILLEGAL_COMMAND  = 0x00400000u
    let COM_CRC_ERROR    = 0x00800000u
    let WP_VIOLATION     = 0x04000000u
    let BLOCK_LEN_ERROR  = 0x20000000u
    let ADDRESS_ERROR    = 0x40000000u
    let OUT_OF_RANGE     = 0x80000000u
    let ERROR_MASK       = 0xFDF98008u

/// Response returned by the card over the CMD line.
type SdCommandResponse =
    | NoResponse
    | Resp48 of r0: uint32
    | Resp136 of r0: uint32 * r1: uint32 * r2: uint32 * r3: uint32
    | Timeout

/// Data transfer mode requested by a command.
type SdDataOp =
    | DataNone
    | DataRead of startBlock: int64 * blockLen: int * multi: bool
    | DataWrite of startBlock: int64 * blockLen: int * multi: bool
    | DataReadBuffer of data: byte[]

/// Combined result of dispatching a command to the card.
type SdCommandResult =
    { Response: SdCommandResponse
      DataOp: SdDataOp }

/// Configuration parameters for constructing an `SdCard`.
type SdCardConfig =
    { /// Total capacity in bytes. Should be a multiple of 512 (and of 512 KiB for exact SDHC CSD v2.0 C_SIZE).
      SizeBytes: int64
      /// True for SDHC/SDXC (block-addressed, CSD v2.0); false for SDSC (byte-addressed, CSD v1.0).
      HighCapacity: bool
      /// True for JEDEC eMMC mode (CMD1 OCR ready, host-assigned CMD3 RCA, CSD SPEC_VERS=4,
      /// CMD8 SEND_EXT_CSD returning 512-byte EXT_CSD with LE SEC_COUNT).
      IsMmc: bool
      /// True if the card is physically write-protected (WP switch locked + CSD TMP_WRITE_PROTECT).
      WriteProtected: bool
      /// Relative Card Address reported by SD CMD3 (non-zero 16-bit value). Unused for eMMC init (host assigns RCA).
      Rca: uint16
      /// Manufacturer ID (CID[127:120]).
      ManufacturerId: byte
      /// OEM / Application ID (CID[119:104] for SD, CID[111:104] for eMMC).
      OemId: uint16
      /// Product Serial Number (CID[55:24] for SD, CID[47:16] for eMMC).
      SerialNumber: uint32
      /// Number of ACMD41/CMD1 polls that return busy (OCR bit 31 = 0) before powering up.
      InitBusyPolls: int
      /// OCR voltage window mask supported by this card (default 2.7V-3.6V: 0x00FF8000).
      OcrVoltageMask: uint32
      /// Optional logical sector count reported in eMMC EXT_CSD[215:212] (SEC_COUNT)
      /// for >2 GiB geometry testing without allocating gigabytes of RAM.
      /// When None, defaults to backing storage block count.
      ExtCsdSectorCount: uint32 option }

module SdCardConfig =
    let defaultSdhc (sizeBytes: int64) =
        { SizeBytes = sizeBytes
          HighCapacity = true
          IsMmc = false
          WriteProtected = false
          Rca = 0x1234us
          ManufacturerId = 0x03uy
          OemId = 0x5344us // "SD"
          SerialNumber = 0x52425401u
          InitBusyPolls = 0
          OcrVoltageMask = 0x00FF8000u
          ExtCsdSectorCount = None }

    let defaultSdsc (sizeBytes: int64) =
        { defaultSdhc sizeBytes with HighCapacity = false }

    let defaultMmc (sizeBytes: int64) =
        { SizeBytes = sizeBytes
          HighCapacity = true
          IsMmc = true
          WriteProtected = false
          Rca = 0x0001us
          ManufacturerId = 0x15uy
          OemId = 0x0045us // 'E'
          SerialNumber = 0x454D4D43u // "EMMC"
          InitBusyPolls = 0
          OcrVoltageMask = 0x00FF8000u
          ExtCsdSectorCount = None }

type SdCard(cfg: SdCardConfig, ?backing: byte[]) =
    do
        if cfg.SizeBytes < 512L || cfg.SizeBytes % 512L <> 0L then
            invalidArg (nameof cfg) "SizeBytes must be a positive multiple of 512."
        if cfg.Rca = 0us then
            invalidArg (nameof cfg) "RCA must be non-zero."
        match backing with
        | Some b when int64 b.Length <> cfg.SizeBytes ->
            invalidArg (nameof backing) "Backing array length must match SizeBytes."
        | _ -> ()

    let storage : byte[] =
        match backing with
        | Some b -> b
        | None -> Array.zeroCreate<byte> (int cfg.SizeBytes)

    let totalBlocks = int64 storage.Length / 512L
    let isSectorAddressed = cfg.HighCapacity || cfg.IsMmc
    let extCsd : byte[] = Array.zeroCreate<byte> 512
    let extCsdSecCount =
        match cfg.ExtCsdSectorCount with
        | Some n -> n
        | None -> uint32 (min totalBlocks (int64 UInt32.MaxValue))
    do
        if cfg.IsMmc then
            extCsd.[61]  <- 0uy    // DATA_SECTOR_SIZE: 0 = 512-byte sectors
            extCsd.[160] <- 0x01uy // PARTITIONING_SUPPORT
            extCsd.[179] <- 0uy    // PARTITION_CONFIG: user area active (bits 2:0 = 0)
            extCsd.[192] <- 8uy    // EXT_CSD_REV: 8 = eMMC 5.1 (>= 2)
            extCsd.[194] <- 2uy    // CSD_STRUCTURE: 2
            extCsd.[196] <- 0x07uy // DEVICE_TYPE: HS26 / HS52
            extCsd.[212] <- byte (extCsdSecCount &&& 0xFFu)
            extCsd.[213] <- byte ((extCsdSecCount >>> 8) &&& 0xFFu)
            extCsd.[214] <- byte ((extCsdSecCount >>> 16) &&& 0xFFu)
            extCsd.[215] <- byte ((extCsdSecCount >>> 24) &&& 0xFFu)
            extCsd.[221] <- 1uy    // HC_WP_GRP_SIZE
            extCsd.[224] <- 1uy    // HC_ERASE_GRP_SIZE
            extCsd.[231] <- 0x01uy // SEC_FEATURE_SUPPORT
            extCsd.[248] <- 10uy   // GENERIC_CMD6_TIME: 100 ms (10 * 10 ms)

    let mutable state = SdCardState.Idle
    let mutable appCmd = false
    let mutable sawCmd8 = false
    let mutable busBusyPollsLeft = cfg.InitBusyPolls
    let mutable currentRca = 0us
    let mutable blockLen = 512
    let mutable statusErr = 0u
    let mutable activeData = DataNone
    let mutable writeProtected = cfg.WriteProtected

    // Build 120-bit CID in SDHCI R2 format (spec bit b -> response bit b - 8).
    //   SD:   MID=r3[23:16], OID=r3[15:0], PNM="RBTSD", PRV=0x10, PSN=r1[15:0]<<16|r0[31:16]
    //   eMMC: MID=r3[23:16], CBX=01, OID=r3[7:0], PNM="RBTEMC", PRV=0x10, PSN=r1[7:0]<<24|r0[31:8]
    //         (matches drivers/storage/sdhci.fs `sdParseCid` byte-for-byte)
    let cidR3 =
        if cfg.IsMmc then
            (uint32 cfg.ManufacturerId <<< 16) ||| (0x01u <<< 8) ||| (uint32 cfg.OemId &&& 0xFFu)
        else
            (uint32 cfg.ManufacturerId <<< 16) ||| uint32 cfg.OemId
    let cidR2 =
        if cfg.IsMmc then
            (uint32 (byte 'R') <<< 24) ||| (uint32 (byte 'B') <<< 16) ||| (uint32 (byte 'T') <<< 8) ||| uint32 (byte 'E')
        else
            (uint32 (byte 'R') <<< 24) ||| (uint32 (byte 'B') <<< 16) ||| (uint32 (byte 'T') <<< 8) ||| uint32 (byte 'S')
    let cidR1 =
        if cfg.IsMmc then
            (uint32 (byte 'M') <<< 24) ||| (uint32 (byte 'C') <<< 16) ||| (0x10u <<< 8) ||| (cfg.SerialNumber >>> 24)
        else
            (uint32 (byte 'D') <<< 24) ||| (0x10u <<< 16) ||| (cfg.SerialNumber >>> 16)
    let cidR0 =
        if cfg.IsMmc then
            ((cfg.SerialNumber &&& 0x00FFFFFFu) <<< 8) ||| 0x16u
        else
            ((cfg.SerialNumber &&& 0xFFFFu) <<< 16) ||| 0x01A1u

    let buildCsd () : uint32 * uint32 * uint32 * uint32 =
        let wpBits = if writeProtected then 0x00000010u else 0u // TMP_WRITE_PROTECT (spec[12] -> r0[4])
        if cfg.IsMmc then
            // eMMC CSD v4.x+: CSD_STRUCTURE=3 (use EXT_CSD), SPEC_VERS=4 in r3[21:18]
            // Matches drivers/storage/sdhci.fs `(regRd32 host 0x1C >>> 18) &&& 15 = 4`.
            let r3 = (3u <<< 22) ||| (4u <<< 18) ||| 0x00000027u
            let r2 = (0x32u <<< 24) ||| (0x5B5u <<< 12) ||| (9u <<< 8) ||| 0x00000003u
            let r1 = (0x3FFu <<< 22) ||| (7u <<< 7) ||| 0x0000007Fu
            let r0 = (9u <<< 14) ||| wpBits
            (r0, r1, r2, r3)
        elif cfg.HighCapacity then
            // CSD Version 2.0 (SDHC/SDXC): capacity = (C_SIZE + 1) * 512 KiB = (C_SIZE + 1) * 1024 blocks.
            let cSize = uint32 (max 0L (totalBlocks / 1024L - 1L)) &&& 0x003FFFFFu
            let r3 = (1u <<< 22) ||| 0x0000000Eu // CSD_STRUCTURE=1, TAAC=0x0E
            let r2 = (0x32u <<< 24) ||| (0x5B5u <<< 12) ||| (9u <<< 8) // TRAN_SPEED=0x32, CCC=0x5B5, READ_BL_LEN=9
            let r1 = (cSize <<< 8) ||| 0x0000007Fu // C_SIZE in r1[29:8], ERASE_BLK_EN + SECTOR_SIZE
            let r0 = (9u <<< 14) ||| 0x00000000u ||| wpBits // WRITE_BL_LEN=9 in r0[17:14]
            (r0, r1, r2, r3)
        else
            // CSD Version 1.0 (SDSC): capacity = (C_SIZE + 1) * 2^(C_SIZE_MULT + 2) * 2^READ_BL_LEN
            // For blocks = (C_SIZE + 1) * 2^(mult + readLen - 7) with readLen=9:
            // pick smallest mult in 0..7 so C_SIZE fits in 12 bits (<= 4095).
            let mutable mult = 0
            while mult < 7 && ((totalBlocks >>> (mult + 2)) > 4096L) do
                mult <- mult + 1
            let shift = mult + 2
            let cSize = uint32 (max 0L ((totalBlocks >>> shift) - 1L)) &&& 0x0FFFu
            let r3 = (0u <<< 22) ||| 0x00000026u // CSD_STRUCTURE=0
            let r2 = (0x32u <<< 24) ||| (0x5B5u <<< 12) ||| (9u <<< 8) ||| (cSize >>> 10)
            let r1 = ((cSize &&& 0x3FFu) <<< 22) ||| (uint32 mult <<< 7) ||| 0x0000007Fu
            let r0 = (9u <<< 14) ||| wpBits
            (r0, r1, r2, r3)

    let currentR1 (readyForData: bool) (isAppCmd: bool) : uint32 =
        let st = uint32 (int state) <<< SdStatus.CURRENT_STATE_SH
        let rdy = if readyForData then SdStatus.READY_FOR_DATA else 0u
        let app = if isAppCmd then SdStatus.APP_CMD else 0u
        let res = statusErr ||| st ||| rdy ||| app
        // Clear latched error bits on read per SD spec.
        statusErr <- 0u
        res

    let resolveBlockAddr (arg: uint32) : int64 option =
        if isSectorAddressed then
            Some (int64 arg)
        else
            let byteAddr = uint64 arg
            if byteAddr % uint64 blockLen <> 0UL then None
            else Some (int64 (byteAddr / 512UL))

    let noData resp = { Response = resp; DataOp = DataNone }

    /// Direct access to backing storage bytes (for fixture setup and verification).
    member _.Storage = storage
    /// Direct access to the 512-byte eMMC EXT_CSD register table (empty/unused in SD mode).
    member _.ExtCsd = extCsd
    member _.TotalBlocks = totalBlocks
    member _.BlockSize = blockLen
    member _.State = state
    member _.Rca = currentRca
    member _.IsHighCapacity = cfg.HighCapacity
    member _.IsMmc = cfg.IsMmc
    member _.IsSectorAddressed = isSectorAddressed
    member _.IsWriteProtected
        with get() = writeProtected
        and set(v) = writeProtected <- v

    /// Hardware power-on / card-insertion reset to Idle state.
    member _.Reset() =
        state <- SdCardState.Idle
        appCmd <- false
        sawCmd8 <- false
        busBusyPollsLeft <- cfg.InitBusyPolls
        currentRca <- 0us
        blockLen <- 512
        statusErr <- 0u
        activeData <- DataNone

    /// Read a single 512-byte block (or `count` bytes) from backing storage.
    member _.ReadBlock(blockIdx: int64, dest: byte[], destOffset: int, count: int) : bool =
        let byteOff = blockIdx * 512L
        if blockIdx < 0L || count < 0 || byteOff + int64 count > int64 storage.Length then
            false
        else
            Array.Copy(storage, int byteOff, dest, destOffset, count)
            true

    /// Write a single 512-byte block (or `count` bytes) into backing storage.
    member _.WriteBlock(blockIdx: int64, src: byte[], srcOffset: int, count: int) : bool =
        let byteOff = blockIdx * 512L
        if writeProtected || blockIdx < 0L || count < 0 || byteOff + int64 count > int64 storage.Length then
            false
        else
            Array.Copy(src, srcOffset, storage, int byteOff, count)
            true

    /// Complete an active data transfer (returns card from Data/Rcv back to Tran).
    member _.FinishDataTransfer() =
        match state with
        | SdCardState.Data
        | SdCardState.Rcv
        | SdCardState.Prg ->
            state <- SdCardState.Tran
            activeData <- DataNone
        | _ -> ()

    /// Dispatch an SD command (index 0..63, 32-bit argument) to the card state machine.
    member this.ExecuteCommand(cmdIndex: int, arg: uint32) : SdCommandResult =
        if appCmd && cmdIndex <> 0 then
            appCmd <- false
            match cmdIndex with
            | 41 ->
                // ACMD41: SD_SEND_OP_COND
                if state <> SdCardState.Idle then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 true true))
                else
                    let reqVolts = arg &&& 0x00FFFFFFu
                    if reqVolts <> 0u && (reqVolts &&& cfg.OcrVoltageMask) = 0u then
                        // Incompatible voltage window: stay busy/idle with no response.
                        noData Timeout
                    elif busBusyPollsLeft > 0 then
                        busBusyPollsLeft <- busBusyPollsLeft - 1
                        noData (Resp48 (cfg.OcrVoltageMask))
                    else
                        let hc = cfg.HighCapacity && sawCmd8 && (arg &&& 0x40000000u <> 0u)
                        let ocr = cfg.OcrVoltageMask ||| 0x80000000u ||| (if hc then 0x40000000u else 0u)
                        state <- SdCardState.Ready
                        noData (Resp48 ocr)
            | 6 ->
                // ACMD6: SET_BUS_WIDTH (1-bit or 4-bit)
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false true))
                else
                    noData (Resp48 (currentR1 true true))
            | 13 ->
                // ACMD13: SD_STATUS (64-byte status block)
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false true))
                else
                    state <- SdCardState.Data
                    let sdStatus = Array.zeroCreate<byte> 64
                    let op = DataReadBuffer sdStatus
                    activeData <- op
                    { Response = Resp48 (currentR1 true true); DataOp = op }
            | 42 ->
                // ACMD42: SET_CLR_CARD_DETECT
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false true))
                else
                    noData (Resp48 (currentR1 true true))
            | 51 ->
                // ACMD51: SEND_SCR (64-bit big-endian SD Configuration Register)
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false true))
                else
                    let scr = Array.zeroCreate<byte> 8
                    scr.[0] <- 0x02uy // SCR_STRUCTURE=0, SD_SPEC=2 (v2.00/v3.0x)
                    scr.[1] <- (if cfg.HighCapacity then 0x35uy else 0x25uy) // SD_SECURITY=3(SDHC)/2(SDSC), BUS_WIDTHS=1|4
                    scr.[2] <- 0x80uy // SD_SPEC3=1 (v3.0x)
                    state <- SdCardState.Data
                    let op = DataReadBuffer scr
                    activeData <- op
                    { Response = Resp48 (currentR1 true true); DataOp = op }
            | _ ->
                statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                noData (Resp48 (currentR1 (state = SdCardState.Tran) true))
        else
            match cmdIndex with
            | 0 ->
                // CMD0: GO_IDLE_STATE
                this.Reset()
                noData NoResponse

            | 1 ->
                // CMD1: SEND_OP_COND (eMMC only; SD cards ignore CMD1 and time out).
                if not cfg.IsMmc then
                    noData Timeout
                elif state <> SdCardState.Idle then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false false))
                else
                    let reqVolts = arg &&& 0x00FFFFFFu
                    if reqVolts <> 0u && (reqVolts &&& cfg.OcrVoltageMask) = 0u then
                        noData Timeout
                    elif busBusyPollsLeft > 0 then
                        busBusyPollsLeft <- busBusyPollsLeft - 1
                        noData (Resp48 (cfg.OcrVoltageMask &&& 0x1FFFFFFFu))
                    else
                        // Bit 31 = ready (not busy), bits 30:29 = 10b (sector access mode).
                        let ocr = (cfg.OcrVoltageMask &&& 0x00FFFFFFu) ||| 0xC0000000u
                        state <- SdCardState.Ready
                        noData (Resp48 ocr)

            | 5 | 52 | 53 ->
                // SDIO commands: non-SDIO SD/eMMC cards never respond and must time out
                // so Linux does not misidentify the card as SDIO.
                noData Timeout

            | 6 ->
                if cfg.IsMmc then
                    // eMMC CMD6: SWITCH (R1b, updates writable EXT_CSD[0..191])
                    if state <> SdCardState.Tran then
                        statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                        noData (Resp48 (currentR1 false false))
                    else
                        let access = int ((arg >>> 24) &&& 0x3u)
                        let index = int ((arg >>> 16) &&& 0xFFu)
                        let value = byte ((arg >>> 8) &&& 0xFFu)
                        if index < 192 then
                            match access with
                            | 1 -> extCsd.[index] <- extCsd.[index] ||| value
                            | 2 -> extCsd.[index] <- extCsd.[index] &&& (~~~value)
                            | 3 -> extCsd.[index] <- value
                            | _ -> ()
                        noData (Resp48 (currentR1 true false))
                else
                    // SD CMD6: SWITCH_FUNC (64-byte status block)
                    if state <> SdCardState.Tran then
                        statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                        noData (Resp48 (currentR1 false false))
                    else
                        let status = Array.zeroCreate<byte> 64
                        status.[1] <- 0x64uy // max current: 100 mA
                        status.[3] <- 0x01uy // group 6 supported: func 0
                        status.[5] <- 0x01uy // group 5 supported: func 0
                        status.[7] <- 0x01uy // group 4 supported: func 0
                        status.[9] <- 0x01uy // group 3 supported: func 0
                        status.[11] <- 0x01uy // group 2 supported: func 0
                        status.[13] <- 0x03uy // group 1 supported: func 0 (DS) + func 1 (HS)
                        let g1 = byte (arg &&& 0xFu)
                        status.[16] <- (if g1 = 0xFuy then 0uy elif g1 <= 1uy then g1 else 0xFuy)
                        state <- SdCardState.Data
                        let op = DataReadBuffer status
                        activeData <- op
                        { Response = Resp48 (currentR1 true false); DataOp = op }

            | 8 ->
                if cfg.IsMmc then
                    // eMMC CMD8: SEND_EXT_CSD in Tran; no response to SD SEND_IF_COND in Idle
                    // (which allows removable-slot hosts like drivers/storage/sdhci.fs to fall back to eMMC).
                    if state = SdCardState.Tran then
                        state <- SdCardState.Data
                        let op = DataReadBuffer extCsd
                        activeData <- op
                        { Response = Resp48 (currentR1 true false); DataOp = op }
                    elif state = SdCardState.Idle then
                        noData Timeout
                    else
                        statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                        noData (Resp48 (currentR1 false false))
                else
                    // SD CMD8: SEND_IF_COND (SD v2.0+)
                    if state <> SdCardState.Idle then
                        noData Timeout
                    else
                        let vhs = (arg >>> 8) &&& 0xFu
                        if vhs = 1u then
                            sawCmd8 <- true
                            noData (Resp48 (arg &&& 0x00000FFFu))
                        else
                            // Unsupported voltage range: card does not respond.
                            noData Timeout

            | 55 ->
                // CMD55: APP_CMD (eMMC does not use ACMD41 in Idle).
                if cfg.IsMmc && state = SdCardState.Idle then
                    noData Timeout
                else
                    let rcaArg = uint16 (arg >>> 16)
                    if state = SdCardState.Idle && rcaArg = 0us then
                        appCmd <- true
                        noData (Resp48 (currentR1 true true))
                    elif state <> SdCardState.Idle && (rcaArg = 0us || rcaArg = currentRca) then
                        appCmd <- true
                        noData (Resp48 (currentR1 (state = SdCardState.Tran) true))
                    else
                        noData Timeout

            | 2 ->
                // CMD2: ALL_SEND_CID
                if state = SdCardState.Ready then
                    state <- SdCardState.Ident
                    noData (Resp136 (cidR0, cidR1, cidR2, cidR3))
                else
                    noData Timeout

            | 3 ->
                if cfg.IsMmc then
                    // eMMC CMD3: SET_RELATIVE_ADDR (host assigns RCA in arg[31:16]).
                    if state = SdCardState.Ident || state = SdCardState.Stby then
                        let assignedRca = uint16 (arg >>> 16)
                        if assignedRca = 0us then
                            statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                            noData (Resp48 (currentR1 false false))
                        else
                            let r1 = currentR1 false false
                            currentRca <- assignedRca
                            state <- SdCardState.Stby
                            noData (Resp48 r1)
                    else
                        noData Timeout
                else
                    // SD CMD3: SEND_RELATIVE_ADDR
                    if state = SdCardState.Ident || state = SdCardState.Stby then
                        currentRca <- cfg.Rca
                        state <- SdCardState.Stby
                        let r6Status = ((uint32 (int SdCardState.Stby) <<< SdStatus.CURRENT_STATE_SH) ||| SdStatus.READY_FOR_DATA) &&& 0x1FFFu
                        let r6 = (uint32 currentRca <<< 16) ||| r6Status
                        noData (Resp48 r6)
                    else
                        noData Timeout

            | 9 ->
                // CMD9: SEND_CSD
                let rcaArg = uint16 (arg >>> 16)
                if state = SdCardState.Stby && rcaArg = currentRca then
                    let (r0, r1, r2, r3) = buildCsd ()
                    noData (Resp136 (r0, r1, r2, r3))
                else
                    noData Timeout

            | 7 ->
                // CMD7: SELECT_DESELECT_CARD
                let rcaArg = uint16 (arg >>> 16)
                if state = SdCardState.Stby && rcaArg = currentRca then
                    state <- SdCardState.Tran
                    noData (Resp48 (currentR1 true false))
                elif (state = SdCardState.Tran || state = SdCardState.Data || state = SdCardState.Prg) && rcaArg <> currentRca then
                    state <- SdCardState.Stby
                    activeData <- DataNone
                    if rcaArg = 0us then noData NoResponse else noData Timeout
                else
                    noData Timeout

            | 12 ->
                // CMD12: STOP_TRANSMISSION
                if state = SdCardState.Data || state = SdCardState.Rcv || state = SdCardState.Prg || state = SdCardState.Tran then
                    state <- SdCardState.Tran
                    activeData <- DataNone
                    noData (Resp48 (currentR1 true false))
                else
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false false))

            | 13 ->
                // CMD13: SEND_STATUS
                let rcaArg = uint16 (arg >>> 16)
                if state <> SdCardState.Idle && rcaArg = currentRca then
                    let ready = state = SdCardState.Tran || state = SdCardState.Stby
                    noData (Resp48 (currentR1 ready false))
                else
                    noData Timeout

            | 16 ->
                // CMD16: SET_BLOCKLEN
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false false))
                elif arg = 0u || arg > 512u || (isSectorAddressed && arg <> 512u) then
                    statusErr <- statusErr ||| SdStatus.BLOCK_LEN_ERROR
                    noData (Resp48 (currentR1 true false))
                else
                    blockLen <- int arg
                    noData (Resp48 (currentR1 true false))

            | 17 | 18 ->
                // CMD17: READ_SINGLE_BLOCK, CMD18: READ_MULTIPLE_BLOCK
                let multi = cmdIndex = 18
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false false))
                else
                    match resolveBlockAddr arg with
                    | None ->
                        statusErr <- statusErr ||| SdStatus.ADDRESS_ERROR
                        noData (Resp48 (currentR1 true false))
                    | Some lba when lba < 0L || lba >= totalBlocks ->
                        statusErr <- statusErr ||| SdStatus.OUT_OF_RANGE
                        noData (Resp48 (currentR1 true false))
                    | Some lba ->
                        state <- SdCardState.Data
                        let op = DataRead (lba, blockLen, multi)
                        activeData <- op
                        { Response = Resp48 (currentR1 true false); DataOp = op }

            | 24 | 25 ->
                // CMD24: WRITE_BLOCK, CMD25: WRITE_MULTIPLE_BLOCK
                let multi = cmdIndex = 25
                if state <> SdCardState.Tran then
                    statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                    noData (Resp48 (currentR1 false false))
                elif writeProtected then
                    statusErr <- statusErr ||| SdStatus.WP_VIOLATION
                    noData (Resp48 (currentR1 true false))
                else
                    match resolveBlockAddr arg with
                    | None ->
                        statusErr <- statusErr ||| SdStatus.ADDRESS_ERROR
                        noData (Resp48 (currentR1 true false))
                    | Some lba when lba < 0L || lba >= totalBlocks ->
                        statusErr <- statusErr ||| SdStatus.OUT_OF_RANGE
                        noData (Resp48 (currentR1 true false))
                    | Some lba ->
                        state <- SdCardState.Rcv
                        let op = DataWrite (lba, blockLen, multi)
                        activeData <- op
                        { Response = Resp48 (currentR1 true false); DataOp = op }

            | _ ->
                statusErr <- statusErr ||| SdStatus.ILLEGAL_COMMAND
                noData (Resp48 (currentR1 (state = SdCardState.Tran) false))
