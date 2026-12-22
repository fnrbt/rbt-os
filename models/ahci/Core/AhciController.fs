namespace FakeAhci

open System
open AhciRegs

/// Host platform callbacks for DMA, level-triggered IRQ line, clock, and logging.
/// Free of threads and wall-clock time so simulations remain fully deterministic.
type IAhciHost =
    abstract DmaRead: addr: uint64 * dst: byte[] * offset: int * length: int -> bool
    abstract DmaWrite: addr: uint64 * src: byte[] * offset: int * length: int -> bool
    abstract IrqSetLevel: asserted: bool -> unit
    abstract ClockNowNs: unit -> int64
    abstract Log: message: string -> unit

/// Configuration for a single AHCI 1.3.1 HBA controller instance.
type AhciConfig =
    { PortCount: int
      CommandSlots: int
      Supports64Bit: bool
      BiosOwnedAtPowerOn: bool
      DefaultDiskSectors: uint64
      DefaultSerialPrefix: string
      DefaultModel: string
      DefaultFirmware: string }

    static member Default =
        { PortCount = 2
          CommandSlots = MaxCommandSlots
          Supports64Bit = true
          BiosOwnedAtPowerOn = true
          DefaultDiskSectors = 32768UL        // 16 MiB @ 512B/sector
          DefaultSerialPrefix = "RBTSATA"
          DefaultModel = "RBT-OS Virtual AHCI 1.3.1 SSD"
          DefaultFirmware = "1.3.1RBT" }

/// Snapshot of controller execution counters.
[<Struct>]
type AhciStats =
    { CommandsCompleted: uint64
      CommandsErrored: uint64
      Flushes: uint64
      BytesRead: uint64
      BytesWritten: uint64
      HbaResets: uint64
      ComResets: uint64 }

/// In-memory SATA disk backing a single AHCI port.
type SataDisk(sectorCount: uint64, serial: string, model: string, firmware: string, wwn: uint64) =
    do
        if sectorCount = 0UL then
            invalidArg "sectorCount" "SATA disk must have at least 1 sector"
        if sectorCount > uint64 (Int32.MaxValue / SectorSize) then
            invalidArg "sectorCount" "In-memory SATA disk exceeds array capacity"

    let data = Array.zeroCreate<byte> (int sectorCount * SectorSize)
    let mutable flushCount = 0UL

    member _.SectorCount = sectorCount
    member _.Serial = serial
    member _.Model = model
    member _.Firmware = firmware
    member _.Wwn = wwn
    member _.FlushCount = flushCount

    /// Direct read/write helpers for test seeding and inspection.
    member _.RawBytes = data

    member _.CanAccess(lba: uint64, sectors: uint64) : bool =
        lba <= sectorCount && sectors <= sectorCount - lba

    member _.ReadSectors(lba: uint64, sectors: uint64, dst: byte[], dstOff: int) : bool =
        if sectors = 0UL then true
        elif not (lba <= sectorCount && sectors <= sectorCount - lba) then false
        else
            let byteCount = int (sectors * uint64 SectorSize)
            if dstOff < 0 || dstOff + byteCount > dst.Length then false
            else
                Buffer.BlockCopy(data, int (lba * uint64 SectorSize), dst, dstOff, byteCount)
                true

    member _.WriteSectors(lba: uint64, sectors: uint64, src: byte[], srcOff: int) : bool =
        if sectors = 0UL then true
        elif not (lba <= sectorCount && sectors <= sectorCount - lba) then false
        else
            let byteCount = int (sectors * uint64 SectorSize)
            if srcOff < 0 || srcOff + byteCount > src.Length then false
            else
                Buffer.BlockCopy(src, srcOff, data, int (lba * uint64 SectorSize), byteCount)
                true

    member _.Flush() =
        flushCount <- flushCount + 1UL

    /// Build a 512-byte ATA IDENTIFY DEVICE payload (ACS-3 / AHCI 1.3.1).
    member _.BuildIdentifySector() : byte[] =
        let buf = Array.zeroCreate<byte> SectorSize
        let setWord (wordIdx: int) (v: uint16) = writeU16 buf (wordIdx * 2) v

        setWord 0 0x0040us                                     // Fixed non-removable device
        writeAtaString buf 20 20 serial                        // Words 10..19: serial number
        writeAtaString buf 46 8 firmware                       // Words 23..26: firmware revision
        writeAtaString buf 54 40 model                         // Words 27..46: model number
        setWord 47 0x8001us                                    // Max sectors per DRQ multiple
        setWord 49 0x0F00us                                    // DMA + LBA supported
        setWord 53 0x0007us                                    // Words 64-70, 88 valid
        let sec28 = uint32 (min sectorCount 0x0FFFFFFFUL)
        writeU32 buf 120 sec28                                 // Words 60..61: 28-bit addressable sectors
        setWord 75 0x001Fus                                    // Queue depth 32 (0-based)
        setWord 76 0x010Eus                                    // SATA Gen1/2/3 + NCQ
        setWord 80 0x03F0us                                    // ATA8-ACS / ACS-2/3
        setWord 82 0x346Bus                                    // Write cache + lookahead + NOP
        setWord 83 0x7400us                                    // Bit 14=1, LBA48 (10), FLUSH (12), FLUSH EXT (13)
        setWord 85 0x3469us                                    // Features enabled
        setWord 86 0x7400us                                    // LBA48 + FLUSH + FLUSH EXT enabled
        setWord 87 0x4000us                                    // Bit 14=1
        setWord 88 0x407Fus                                    // UDMA modes supported / active
        writeU64 buf 200 (sectorCount &&& 0x0000FFFFFFFFFFFFUL)// Words 100..103: LBA48 sectors
        setWord 106 0x4000us                                   // Valid, 1 logical sector per physical (512B)
        // Words 108..111: World Wide Name (big-endian word stream)
        setWord 108 (uint16 (wwn >>> 48))
        setWord 109 (uint16 (wwn >>> 32))
        setWord 110 (uint16 (wwn >>> 16))
        setWord 111 (uint16 wwn)
        setWord 217 0x0001us                                   // Non-rotating media (SSD)

        // Word 255: signature 0xA5 in byte 510, checksum in byte 511 so sum % 256 == 0
        buf.[510] <- 0xA5uy
        let mutable sum = 0
        for i in 0 .. 510 do
            sum <- (sum + int buf.[i]) &&& 0xFF
        buf.[511] <- byte ((256 - sum) &&& 0xFF)
        buf

/// Per-port state and AHCI command execution engine.
[<AllowNullLiteral>]
type private PortState(index: int, host: IAhciHost, onIrqChange: unit -> unit, onStat: (bool * bool * uint64 * uint64 -> unit), onComReset: unit -> unit) =
    let mutable disk: SataDisk option = None

    let mutable clb = 0u
    let mutable clbu = 0u
    let mutable fb = 0u
    let mutable fbu = 0u
    let mutable pxIs = 0u
    let mutable pxIe = 0u
    let mutable pxCmd = 0u
    let mutable pxTfd = TfdAbsent
    let mutable pxSig = SigNone
    let mutable pxSsts = SstsDetNone
    let mutable pxSctl = 0u
    let mutable pxSerr = 0u
    let mutable pxSact = 0u
    let mutable pxCi = 0u
    let mutable pxSntf = 0u
    let mutable pxFbs = 0u
    let mutable pxDevSlp = 0u

    let mutable lastD2hFis: byte[] = Array.zeroCreate<byte> 20
    let mutable lastPioSetupFis: byte[] = Array.zeroCreate<byte> 20
    let mutable lastSdbFis: byte[] = Array.zeroCreate<byte> 8

    let clbAddr () = uint64 clb ||| (uint64 clbu <<< 32)
    let fbAddr () = uint64 fb ||| (uint64 fbu <<< 32)

    let setDiskIdleState () =
        match disk with
        | Some _ ->
            pxSsts <- SstsActiveGen3
            pxSig <- SigSata
            pxTfd <- packTfd 0uy AtaStReady
        | None ->
            pxSsts <- SstsDetNone
            pxSig <- SigNone
            pxTfd <- TfdAbsent

    let deliverD2hFis (status: byte) (error: byte) (lba: uint64) (count: uint16) (device: byte) (raiseIrq: bool) =
        pxTfd <- packTfd error status
        let fis = Array.zeroCreate<byte> 20
        fis.[0] <- FisTypeD2h
        fis.[1] <- if raiseIrq then 0x40uy else 0x00uy
        fis.[2] <- status
        fis.[3] <- error
        fis.[4] <- byte (lba &&& 0xFFUL)
        fis.[5] <- byte ((lba >>> 8) &&& 0xFFUL)
        fis.[6] <- byte ((lba >>> 16) &&& 0xFFUL)
        fis.[7] <- device
        fis.[8] <- byte ((lba >>> 24) &&& 0xFFUL)
        fis.[9] <- byte ((lba >>> 32) &&& 0xFFUL)
        fis.[10] <- byte ((lba >>> 40) &&& 0xFFUL)
        fis.[12] <- byte (count &&& 0xFFus)
        fis.[13] <- byte (count >>> 8)
        Buffer.BlockCopy(fis, 0, lastD2hFis, 0, 20)

        let fbBase = fbAddr ()
        if (pxCmd &&& PxCmdFre) <> 0u && fbBase <> 0UL then
            if not (host.DmaWrite(fbBase + uint64 FisOffD2hReg, fis, 0, 20)) then
                pxIs <- pxIs ||| PxIsHbds

        if raiseIrq then
            pxIs <- pxIs ||| PxIsDhrs

    let deliverPioSetupFis (status: byte) (error: byte) (eStatus: byte) (lba: uint64) (count: uint16) (xferBytes: uint16) (device: byte) =
        let fis = Array.zeroCreate<byte> 20
        fis.[0] <- FisTypePioSetup
        fis.[1] <- 0x40uy ||| 0x20uy            // I=1, D=1 (device-to-host)
        fis.[2] <- status
        fis.[3] <- error
        fis.[4] <- byte (lba &&& 0xFFUL)
        fis.[5] <- byte ((lba >>> 8) &&& 0xFFUL)
        fis.[6] <- byte ((lba >>> 16) &&& 0xFFUL)
        fis.[7] <- device
        fis.[8] <- byte ((lba >>> 24) &&& 0xFFUL)
        fis.[9] <- byte ((lba >>> 32) &&& 0xFFUL)
        fis.[10] <- byte ((lba >>> 40) &&& 0xFFUL)
        fis.[12] <- byte (count &&& 0xFFus)
        fis.[13] <- byte (count >>> 8)
        fis.[15] <- eStatus
        writeU16 fis 16 xferBytes
        Buffer.BlockCopy(fis, 0, lastPioSetupFis, 0, 20)

        let fbBase = fbAddr ()
        if (pxCmd &&& PxCmdFre) <> 0u && fbBase <> 0UL then
            if not (host.DmaWrite(fbBase + uint64 FisOffPioSetup, fis, 0, 20)) then
                pxIs <- pxIs ||| PxIsHbds

        pxIs <- pxIs ||| PxIsPss

    let deliverSdbFis (slot: int) (status: byte) (error: byte) (raiseIrq: bool) =
        // SDB FIS keeps DRDY/DSC/ERR bits updated in PxTFD.
        pxTfd <- packTfd error status
        let fis = Array.zeroCreate<byte> 8
        fis.[0] <- FisTypeSdb
        fis.[1] <- if raiseIrq then 0x40uy else 0x00uy
        fis.[2] <- status &&& 0x77uy
        fis.[3] <- error
        let sactMask = 1u <<< slot
        writeU32 fis 4 sactMask
        Buffer.BlockCopy(fis, 0, lastSdbFis, 0, 8)

        let fbBase = fbAddr ()
        if (pxCmd &&& PxCmdFre) <> 0u && fbBase <> 0UL then
            if not (host.DmaWrite(fbBase + uint64 FisOffSdb, fis, 0, 8)) then
                pxIs <- pxIs ||| PxIsHbds

        pxSact <- pxSact &&& ~~~sactMask
        if raiseIrq then
            pxIs <- pxIs ||| PxIsSdbs

    let failFpdma (slot: int) (errMask: uint32) (ataErr: byte) =
        pxIs <- pxIs ||| errMask ||| PxIsTfes
        deliverSdbFis slot AtaStError ataErr true
        pxCi <- pxCi &&& ~~~(1u <<< slot)
        onStat (false, true, 0UL, 0UL)

    let failCommand (slot: int) (errMask: uint32) (ataErr: byte) (lba: uint64) (count: uint16) (device: byte) =
        pxIs <- pxIs ||| errMask ||| PxIsTfes
        deliverD2hFis AtaStError ataErr lba count device true
        pxCi <- pxCi &&& ~~~(1u <<< slot)
        onStat (false, true, 0UL, 0UL)

    let failHostBus (slot: int) (isBits: uint32) =
        pxIs <- pxIs ||| isBits ||| PxIsTfes
        pxTfd <- packTfd AtaErrAbrt AtaStError
        pxCi <- pxCi &&& ~~~(1u <<< slot)
        onStat (false, true, 0UL, 0UL)

    let writePrdbc (hdrAddr: uint64) (bytesTransferred: uint32) =
        let buf = Array.zeroCreate<byte> 4
        writeU32 buf 0 bytesTransferred
        if not (host.DmaWrite(hdrAddr + 4UL, buf, 0, 4)) then
            pxIs <- pxIs ||| PxIsHbfs

    let parsePrdt (ctba: uint64) (prdtl: int) =
        if prdtl = 0 then Ok ([||], 0L, false)
        else
            let raw = Array.zeroCreate<byte> (prdtl * PrdtEntrySize)
            if not (host.DmaRead(ctba + uint64 PrdtOffsetInCmdTable, raw, 0, raw.Length)) then
                Error PxIsHbfs
            else
                let entries = Array.zeroCreate<struct (uint64 * int * bool)> prdtl
                let mutable total = 0L
                let mutable anyIrq = false
                for i in 0 .. prdtl - 1 do
                    let off = i * PrdtEntrySize
                    let dba = readU64 raw off
                    let dbcRaw = readU32 raw (off + 12)
                    let byteLen = int (dbcRaw &&& PrdDbcMask) + 1
                    let irqOnComplete = (dbcRaw &&& PrdInterrupt) <> 0u
                    entries.[i] <- struct (dba, byteLen, irqOnComplete)
                    total <- total + int64 byteLen
                    if irqOnComplete then anyIrq <- true
                Ok (entries, total, anyIrq)

    let scatterWrite (entries: struct (uint64 * int * bool)[]) (src: byte[]) (totalBytes: int) : Result<int * bool, uint32> =
        let mutable srcOff = 0
        let mutable idx = 0
        let mutable dpsIrq = false
        let mutable err = 0u
        while err = 0u && srcOff < totalBytes && idx < entries.Length do
            let struct (dba, segLen, segIrq) = entries.[idx]
            let chunk = min segLen (totalBytes - srcOff)
            if dba = 0UL then
                err <- PxIsHbds
            elif not (host.DmaWrite(dba, src, srcOff, chunk)) then
                err <- PxIsHbds
            else
                srcOff <- srcOff + chunk
                if segIrq then dpsIrq <- true
                idx <- idx + 1
        if err <> 0u then Error err
        else Ok (srcOff, dpsIrq)

    let gatherRead (entries: struct (uint64 * int * bool)[]) (dst: byte[]) (totalBytes: int) : Result<int * bool, uint32> =
        let mutable dstOff = 0
        let mutable idx = 0
        let mutable dpsIrq = false
        let mutable err = 0u
        while err = 0u && dstOff < totalBytes && idx < entries.Length do
            let struct (dba, segLen, segIrq) = entries.[idx]
            let chunk = min segLen (totalBytes - dstOff)
            if dba = 0UL then
                err <- PxIsHbds
            elif not (host.DmaRead(dba, dst, dstOff, chunk)) then
                err <- PxIsHbds
            else
                dstOff <- dstOff + chunk
                if segIrq then dpsIrq <- true
                idx <- idx + 1
        if err <> 0u then Error err
        else Ok (dstOff, dpsIrq)

    let executeSlot (slot: int) =
        match disk with
        | None ->
            failHostBus slot PxIsIfs
        | Some d ->
            let clbBase = clbAddr ()
            if clbBase = 0UL then
                failHostBus slot PxIsHbfs
            else
                let hdrAddr = clbBase + uint64 (slot * CmdHeaderSize)
                let hdr = Array.zeroCreate<byte> CmdHeaderSize
                if not (host.DmaRead(hdrAddr, hdr, 0, CmdHeaderSize)) then
                    failHostBus slot PxIsHbfs
                else
                    let dw0 = readU32 hdr 0
                    let cflDwords = int (dw0 &&& CmdHdrCflMask)
                    let isWrite = (dw0 &&& CmdHdrWrite) <> 0u
                    let prdtl = int (dw0 >>> 16)
                    let ctba = readU64 hdr 8

                    if cflDwords < 2 || cflDwords > 16 || ctba = 0UL then
                        failHostBus slot PxIsHbfs
                    else
                        let cfis = Array.zeroCreate<byte> (cflDwords * 4)
                        if not (host.DmaRead(ctba, cfis, 0, cfis.Length)) then
                            failHostBus slot PxIsHbfs
                        elif cfis.[0] <> FisTypeH2d || (cfis.[1] &&& 0x80uy) = 0uy then
                            // Non-command H2D FIS: clear busy/slot cleanly.
                            writePrdbc hdrAddr 0u
                            pxCi <- pxCi &&& ~~~(1u <<< slot)
                        else
                            let cmd = cfis.[2]
                            let lba =
                                uint64 cfis.[4]
                                ||| (uint64 cfis.[5] <<< 8)
                                ||| (uint64 cfis.[6] <<< 16)
                                ||| (uint64 cfis.[8] <<< 24)
                                ||| (uint64 cfis.[9] <<< 32)
                                ||| (uint64 cfis.[10] <<< 40)
                            let device = cfis.[7]
                            let rawCount = uint16 cfis.[12] ||| (uint16 cfis.[13] <<< 8)
                            let extSectors = if rawCount = 0us then 65536UL else uint64 rawCount
                            // 28-bit CHS/LBA commands use 28-bit LBA and 8-bit count (0 -> 256).
                            let lba28 =
                                uint64 cfis.[4]
                                ||| (uint64 cfis.[5] <<< 8)
                                ||| (uint64 cfis.[6] <<< 16)
                                ||| (uint64 (cfis.[7] &&& 0x0Fuy) <<< 24)
                            let sec28 = if cfis.[12] = 0uy then 256UL else uint64 cfis.[12]
                            // FPDMA (NCQ) carries the 16-bit sector count in Features (0 -> 65536).
                            let fpdmaRawCount = uint16 cfis.[3] ||| (uint16 cfis.[11] <<< 8)
                            let fpdmaSectors = if fpdmaRawCount = 0us then 65536UL else uint64 fpdmaRawCount

                            match cmd with
                            | AtaCmdIdentifyDevice ->
                                match parsePrdt ctba prdtl with
                                | Error errBit -> failHostBus slot errBit
                                | Ok (entries, prdCap, _) ->
                                    if prdCap < int64 SectorSize then
                                        failHostBus slot PxIsOfs
                                    else
                                        let id = d.BuildIdentifySector()
                                        match scatterWrite entries id SectorSize with
                                        | Error errBit -> failHostBus slot errBit
                                        | Ok (xfer, dpsIrq) ->
                                            writePrdbc hdrAddr (uint32 xfer)
                                            deliverPioSetupFis AtaStPioIn 0uy AtaStReady 0UL 1us (uint16 SectorSize) 0x40uy
                                            deliverD2hFis AtaStReady 0uy 0UL 0us 0x40uy true
                                            if dpsIrq then pxIs <- pxIs ||| PxIsDps
                                            pxCi <- pxCi &&& ~~~(1u <<< slot)
                                            onStat (true, false, uint64 xfer, 0UL)

                            | AtaCmdReadDmaExt
                            | AtaCmdReadDma ->
                                let reqLba, reqSectors, retCount =
                                    if cmd = AtaCmdReadDmaExt then (lba, extSectors, rawCount)
                                    else (lba28, sec28, uint16 cfis.[12])
                                if not (d.CanAccess(reqLba, reqSectors)) then
                                    failCommand slot 0u AtaErrIdnf reqLba retCount device
                                elif reqSectors > uint64 (Int32.MaxValue / SectorSize) then
                                    failCommand slot 0u AtaErrIdnf reqLba retCount device
                                else
                                    let byteCount = int (reqSectors * uint64 SectorSize)
                                    match parsePrdt ctba prdtl with
                                    | Error errBit -> failHostBus slot errBit
                                    | Ok (entries, prdCap, _) ->
                                        if prdCap < int64 byteCount then
                                            failHostBus slot PxIsOfs
                                        else
                                            let tmp = Array.zeroCreate<byte> byteCount
                                            if not (d.ReadSectors(reqLba, reqSectors, tmp, 0)) then
                                                failCommand slot 0u AtaErrUnc reqLba retCount device
                                            else
                                                match scatterWrite entries tmp byteCount with
                                                | Error errBit -> failHostBus slot errBit
                                                | Ok (xfer, dpsIrq) ->
                                                    writePrdbc hdrAddr (uint32 xfer)
                                                    deliverD2hFis AtaStReady 0uy reqLba retCount device true
                                                    if dpsIrq then pxIs <- pxIs ||| PxIsDps
                                                    pxCi <- pxCi &&& ~~~(1u <<< slot)
                                                    onStat (true, false, uint64 xfer, 0UL)

                            | AtaCmdWriteDmaExt
                            | AtaCmdWriteDma ->
                                let reqLba, reqSectors, retCount =
                                    if cmd = AtaCmdWriteDmaExt then (lba, extSectors, rawCount)
                                    else (lba28, sec28, uint16 cfis.[12])
                                if not (d.CanAccess(reqLba, reqSectors)) then
                                    failCommand slot 0u AtaErrIdnf reqLba retCount device
                                elif reqSectors > uint64 (Int32.MaxValue / SectorSize) then
                                    failCommand slot 0u AtaErrIdnf reqLba retCount device
                                elif not isWrite then
                                    // Direction mismatch in command header.
                                    failCommand slot PxIsHbds AtaErrAbrt reqLba retCount device
                                else
                                    let byteCount = int (reqSectors * uint64 SectorSize)
                                    match parsePrdt ctba prdtl with
                                    | Error errBit -> failHostBus slot errBit
                                    | Ok (entries, prdCap, _) ->
                                        if prdCap < int64 byteCount then
                                            failHostBus slot PxIsOfs
                                        else
                                            let tmp = Array.zeroCreate<byte> byteCount
                                            match gatherRead entries tmp byteCount with
                                            | Error errBit -> failHostBus slot errBit
                                            | Ok (xfer, dpsIrq) ->
                                                if not (d.WriteSectors(reqLba, reqSectors, tmp, 0)) then
                                                    failCommand slot 0u AtaErrUnc reqLba retCount device
                                                else
                                                    writePrdbc hdrAddr (uint32 xfer)
                                                    deliverD2hFis AtaStReady 0uy reqLba retCount device true
                                                    if dpsIrq then pxIs <- pxIs ||| PxIsDps
                                                    pxCi <- pxCi &&& ~~~(1u <<< slot)
                                                    onStat (true, false, 0UL, uint64 xfer)

                            | AtaCmdReadFpdmaQueued ->
                                if not (d.CanAccess(lba, fpdmaSectors)) || fpdmaSectors > uint64 (Int32.MaxValue / SectorSize) then
                                    failFpdma slot 0u AtaErrIdnf
                                else
                                    let byteCount = int (fpdmaSectors * uint64 SectorSize)
                                    match parsePrdt ctba prdtl with
                                    | Error errBit -> failHostBus slot errBit
                                    | Ok (entries, prdCap, _) ->
                                        if prdCap < int64 byteCount then
                                            failFpdma slot PxIsOfs AtaErrAbrt
                                        else
                                            let tmp = Array.zeroCreate<byte> byteCount
                                            if not (d.ReadSectors(lba, fpdmaSectors, tmp, 0)) then
                                                failFpdma slot 0u AtaErrUnc
                                            else
                                                match scatterWrite entries tmp byteCount with
                                                | Error errBit -> failFpdma slot errBit AtaErrAbrt
                                                | Ok (xfer, dpsIrq) ->
                                                    writePrdbc hdrAddr (uint32 xfer)
                                                    deliverSdbFis slot AtaStReady 0uy true
                                                    if dpsIrq then pxIs <- pxIs ||| PxIsDps
                                                    pxCi <- pxCi &&& ~~~(1u <<< slot)
                                                    onStat (true, false, uint64 xfer, 0UL)

                            | AtaCmdWriteFpdmaQueued ->
                                if not (d.CanAccess(lba, fpdmaSectors)) || fpdmaSectors > uint64 (Int32.MaxValue / SectorSize) then
                                    failFpdma slot 0u AtaErrIdnf
                                elif not isWrite then
                                    failFpdma slot PxIsHbds AtaErrAbrt
                                else
                                    let byteCount = int (fpdmaSectors * uint64 SectorSize)
                                    match parsePrdt ctba prdtl with
                                    | Error errBit -> failHostBus slot errBit
                                    | Ok (entries, prdCap, _) ->
                                        if prdCap < int64 byteCount then
                                            failFpdma slot PxIsOfs AtaErrAbrt
                                        else
                                            let tmp = Array.zeroCreate<byte> byteCount
                                            match gatherRead entries tmp byteCount with
                                            | Error errBit -> failFpdma slot errBit AtaErrAbrt
                                            | Ok (xfer, dpsIrq) ->
                                                if not (d.WriteSectors(lba, fpdmaSectors, tmp, 0)) then
                                                    failFpdma slot 0u AtaErrUnc
                                                else
                                                    writePrdbc hdrAddr (uint32 xfer)
                                                    deliverSdbFis slot AtaStReady 0uy true
                                                    if dpsIrq then pxIs <- pxIs ||| PxIsDps
                                                    pxCi <- pxCi &&& ~~~(1u <<< slot)
                                                    onStat (true, false, 0UL, uint64 xfer)

                            | AtaCmdFlushCacheExt
                            | AtaCmdFlushCache ->
                                d.Flush()
                                writePrdbc hdrAddr 0u
                                deliverD2hFis AtaStReady 0uy 0UL 0us device true
                                pxCi <- pxCi &&& ~~~(1u <<< slot)
                                onStat (false, false, 0UL, 0UL)

                            | AtaCmdReadNativeMaxExt ->
                                let maxLba = d.SectorCount - 1UL
                                writePrdbc hdrAddr 0u
                                deliverD2hFis AtaStReady 0uy maxLba 0us 0x40uy true
                                pxCi <- pxCi &&& ~~~(1u <<< slot)
                                onStat (true, false, 0UL, 0UL)

                            | AtaCmdReadNativeMax ->
                                let maxLba = min (d.SectorCount - 1UL) 0x0FFFFFFFUL
                                let devOut = 0x40uy ||| byte ((maxLba >>> 24) &&& 0x0FUL)
                                writePrdbc hdrAddr 0u
                                deliverD2hFis AtaStReady 0uy (maxLba &&& 0x00FFFFFFUL) 0us devOut true
                                pxCi <- pxCi &&& ~~~(1u <<< slot)
                                onStat (true, false, 0UL, 0UL)

                            | AtaCmdSetFeatures
                            | AtaCmdStandbyImmediate
                            | AtaCmdIdleImmediate
                            | AtaCmdSleep ->
                                writePrdbc hdrAddr 0u
                                deliverD2hFis AtaStReady 0uy 0UL 0us device true
                                pxCi <- pxCi &&& ~~~(1u <<< slot)
                                onStat (true, false, 0UL, 0UL)

                            | AtaCmdCheckPowerMode ->
                                writePrdbc hdrAddr 0u
                                deliverD2hFis AtaStReady 0uy 0UL 0x00FFus device true
                                pxCi <- pxCi &&& ~~~(1u <<< slot)
                                onStat (true, false, 0UL, 0UL)

                            | _ ->
                                host.Log ($"port {index}: unsupported ATA cmd 0x{cmd:x2} feat=0x{cfis.[3]:x2} lba=0x{lba:x} cnt={rawCount}")
                                failCommand slot 0u AtaErrAbrt lba rawCount device

    let processPendingCommands () =
        if (pxCmd &&& PxCmdSt) <> 0u then
            let mutable slot = 0
            while slot < MaxCommandSlots do
                if (pxCi &&& (1u <<< slot)) <> 0u then
                    executeSlot slot
                slot <- slot + 1

    let syncCmdRunningBits () =
        let mutable c = pxCmd &&& ~~~(PxCmdFr ||| PxCmdCr ||| PxCmdClo)
        if (c &&& PxCmdFre) <> 0u then c <- c ||| PxCmdFr
        if (c &&& PxCmdSt) <> 0u then c <- c ||| PxCmdCr
        pxCmd <- c

    member _.Index = index
    member _.Disk = disk
    member _.HasPendingIrq = (pxIs &&& pxIe) <> 0u
    member _.LastD2hFis = Array.copy lastD2hFis
    member _.LastPioSetupFis = Array.copy lastPioSetupFis
    member _.LastSdbFis = Array.copy lastSdbFis

    member _.AttachDisk(d: SataDisk) =
        disk <- Some d
        setDiskIdleState ()
        pxSerr <- pxSerr ||| SerrDiagX
        pxIs <- pxIs ||| PxIsPcs ||| PxIsPrcs
        onIrqChange ()

    member _.DetachDisk() =
        disk <- None
        setDiskIdleState ()
        pxSerr <- pxSerr ||| SerrDiagX
        pxIs <- pxIs ||| PxIsPcs ||| PxIsPrcs
        onIrqChange ()

    member _.Reset() =
        clb <- 0u
        clbu <- 0u
        fb <- 0u
        fbu <- 0u
        pxIs <- 0u
        pxIe <- 0u
        pxCmd <- 0u
        pxSctl <- 0u
        pxSerr <- 0u
        pxSact <- 0u
        pxCi <- 0u
        pxSntf <- 0u
        pxFbs <- 0u
        pxDevSlp <- 0u
        Array.Clear(lastD2hFis, 0, lastD2hFis.Length)
        Array.Clear(lastPioSetupFis, 0, lastPioSetupFis.Length)
        Array.Clear(lastSdbFis, 0, lastSdbFis.Length)
        setDiskIdleState ()

    member _.Read32(off: int) : uint32 =
        match off with
        | PxClb -> clb
        | PxClbu -> clbu
        | PxFb -> fb
        | PxFbu -> fbu
        | PxIs -> pxIs
        | PxIe -> pxIe
        | PxCmd -> pxCmd
        | PxTfd -> pxTfd
        | PxSig -> pxSig
        | PxSsts -> pxSsts
        | PxSctl -> pxSctl
        | PxSerr -> pxSerr
        | PxSact -> pxSact
        | PxCi -> pxCi
        | PxSntf -> pxSntf
        | PxFbs -> pxFbs
        | PxDevSlp -> pxDevSlp
        | _ -> 0u

    member _.Write32(off: int, value: uint32) =
        match off with
        | PxClb -> clb <- value &&& 0xFFFFFC00u
        | PxClbu -> clbu <- value
        | PxFb -> fb <- value &&& 0xFFFFFF00u
        | PxFbu -> fbu <- value
        | PxIs ->
            pxIs <- pxIs &&& ~~~value
            onIrqChange ()
        | PxIe ->
            pxIe <- value
            onIrqChange ()
        | PxCmd ->
            let wasRunning = (pxCmd &&& PxCmdSt) <> 0u
            let cloRequested = (value &&& PxCmdClo) <> 0u
            let writable = PxCmdSt ||| PxCmdSud ||| PxCmdPod ||| PxCmdFre ||| PxCmdIccMask
            pxCmd <- (pxCmd &&& ~~~writable) ||| (value &&& writable)
            if cloRequested then
                // Command List Override clears BSY and DRQ and self-clears.
                let sts = byte (pxTfd &&& 0xFFu) &&& ~~~(AtaStBsy ||| AtaStDrq)
                pxTfd <- packTfd (byte ((pxTfd >>> 8) &&& 0xFFu)) sts
            syncCmdRunningBits ()
            if not wasRunning && (pxCmd &&& PxCmdSt) <> 0u && pxCi <> 0u then
                processPendingCommands ()
                onIrqChange ()
        | PxSctl ->
            let prevDet = pxSctl &&& SctlDetMask
            let newDet = value &&& SctlDetMask
            pxSctl <- value
            if newDet = SctlDetReset then
                // COMRESET asserted: drop link, clear pending command slots, mark busy.
                pxSsts <- SstsDetNone
                pxCi <- 0u
                pxSact <- 0u
                pxTfd <- packTfd 0uy AtaStBsy
                onComReset ()
            elif prevDet = SctlDetReset && newDet = 0u then
                // COMRESET released: re-establish link, deliver initial D2H signature FIS.
                setDiskIdleState ()
                pxSerr <- pxSerr ||| SerrDiagX
                pxIs <- pxIs ||| PxIsPrcs
                match disk with
                | Some _ ->
                    deliverD2hFis AtaStReady 0uy 0UL 1us 0x00uy false
                | None -> ()
                onIrqChange ()
        | PxSerr ->
            pxSerr <- pxSerr &&& ~~~value
        | PxSact ->
            pxSact <- pxSact ||| value
        | PxCi ->
            pxCi <- pxCi ||| value
            processPendingCommands ()
            onIrqChange ()
        | PxSntf ->
            pxSntf <- pxSntf &&& ~~~value
        | PxFbs ->
            pxFbs <- value
        | PxDevSlp ->
            pxDevSlp <- value
        | _ -> ()

/// AHCI 1.3.1 SATA Host Bus Adapter device model.
type AhciController(host: IAhciHost, config: AhciConfig) =
    let portCount = max 1 (min MaxPorts config.PortCount)
    let slotCount = max 1 (min MaxCommandSlots config.CommandSlots)
    let cap = buildCap portCount slotCount config.Supports64Bit
    let pi =
        if portCount = MaxPorts then 0xFFFFFFFFu
        else (1u <<< portCount) - 1u
    let cap2 = Cap2Boh

    let mutable ghc = GhcAe
    let mutable hbaIs = 0u
    let mutable bohc = if config.BiosOwnedAtPowerOn then BohcBos else BohcOos
    let mutable cccCtl = 0u
    let mutable cccPorts = 0u
    let mutable emLoc = 0u
    let mutable emCtl = 0u
    let mutable irqLevel = false

    let mutable cmdsCompleted = 0UL
    let mutable cmdsErrored = 0UL
    let mutable flushes = 0UL
    let mutable bytesRead = 0UL
    let mutable bytesWritten = 0UL
    let mutable hbaResets = 0UL
    let mutable comResets = 0UL

    let ports = Array.zeroCreate<PortState> portCount

    let recomputeIrq (clearUnpending: bool) =
        let mutable live = 0u
        for i in 0 .. portCount - 1 do
            if not (isNull ports.[i]) && ports.[i].HasPendingIrq then
                live <- live ||| (1u <<< i)
        hbaIs <-
            if clearUnpending then live
            else hbaIs ||| live
        let shouldAssert = (ghc &&& GhcIe) <> 0u && hbaIs <> 0u
        if shouldAssert <> irqLevel then
            irqLevel <- shouldAssert
            host.IrqSetLevel shouldAssert

    let recomputeIrqForPort (portIdx: int) (clearIfUnpending: bool) =
        if clearIfUnpending && not ports.[portIdx].HasPendingIrq then
            hbaIs <- hbaIs &&& ~~~(1u <<< portIdx)
        recomputeIrq false

    let recordStat (ok: bool, err: bool, rx: uint64, tx: uint64) =
        if ok then
            cmdsCompleted <- cmdsCompleted + 1UL
            bytesRead <- bytesRead + rx
            bytesWritten <- bytesWritten + tx
        elif err then
            cmdsErrored <- cmdsErrored + 1UL
        else
            // FLUSH CACHE EXT
            cmdsCompleted <- cmdsCompleted + 1UL
            flushes <- flushes + 1UL

    let recordComReset () =
        comResets <- comResets + 1UL

    do
        for i in 0 .. portCount - 1 do
            let p = PortState(i, host, (fun () -> recomputeIrq false), recordStat, recordComReset)
            ports.[i] <- p
            if config.DefaultDiskSectors > 0UL then
                let serial = config.DefaultSerialPrefix + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)
                let wwn = 0x50014EE000000000UL ||| uint64 (i + 1)
                let disk = SataDisk(config.DefaultDiskSectors, serial, config.DefaultModel, config.DefaultFirmware, wwn)
                p.AttachDisk disk
                // Clear boot-time hotplug status bits so power-on matches quiet BIOS state.
                p.Write32(PxIs, 0xFFFFFFFFu)
                p.Write32(PxSerr, 0xFFFFFFFFu)
        hbaIs <- 0u
        irqLevel <- false

    member _.PortCount = portCount
    member _.BarSize = uint64 (PortRegsBase + portCount * PortRegsStride)
    member _.IrqAsserted = irqLevel

    member _.Stats : AhciStats =
        { CommandsCompleted = cmdsCompleted
          CommandsErrored = cmdsErrored
          Flushes = flushes
          BytesRead = bytesRead
          BytesWritten = bytesWritten
          HbaResets = hbaResets
          ComResets = comResets }

    member _.GetDisk(port: int) : SataDisk option =
        if port < 0 || port >= portCount then None
        else ports.[port].Disk

    member _.AttachDisk(port: int, disk: SataDisk) : bool =
        if port < 0 || port >= portCount then false
        else
            ports.[port].AttachDisk disk
            true

    member _.DetachDisk(port: int) : bool =
        if port < 0 || port >= portCount then false
        else
            ports.[port].DetachDisk ()
            true

    member _.LastD2hFis(port: int) : byte[] =
        if port < 0 || port >= portCount then [||]
        else ports.[port].LastD2hFis

    member _.LastPioSetupFis(port: int) : byte[] =
        if port < 0 || port >= portCount then [||]
        else ports.[port].LastPioSetupFis

    /// Perform HBA Reset (GHC.HR). Preserves BOHC ownership per AHCI 1.3.1 §10.6.3.
    member _.Reset() =
        ghc <- GhcAe
        hbaIs <- 0u
        cccCtl <- 0u
        cccPorts <- 0u
        for i in 0 .. portCount - 1 do
            ports.[i].Reset()
        hbaResets <- hbaResets + 1UL
        recomputeIrq true

    member _.Read32(offset: uint64) : uint32 =
        let off = int offset
        if off < 0 then 0xFFFFFFFFu
        elif off < HbaRegsSize then
            match off with
            | HbaCap -> cap
            | HbaGhc -> ghc
            | HbaIs -> hbaIs
            | HbaPi -> pi
            | HbaVs -> Version131
            | HbaCccCtl -> cccCtl
            | HbaCccPorts -> cccPorts
            | HbaEmLoc -> emLoc
            | HbaEmCtl -> emCtl
            | HbaCap2 -> cap2
            | HbaBohc -> bohc
            | _ -> 0u
        else
            let rel = off - PortRegsBase
            let portIdx = rel / PortRegsStride
            let regOff = rel % PortRegsStride
            if portIdx >= 0 && portIdx < portCount then
                ports.[portIdx].Read32(regOff)
            else
                0u

    member this.Write32(offset: uint64, value: uint32) =
        let off = int offset
        if off >= 0 && off < HbaRegsSize then
            match off with
            | HbaGhc ->
                if (value &&& GhcHr) <> 0u then
                    this.Reset()
                else
                    // CAP.SAM=1: AE remains 1; MRSM is RO.
                    ghc <- GhcAe ||| (value &&& GhcIe)
                    recomputeIrq false
            | HbaIs ->
                // W1C clears latched bits, then re-latches any port still having (PxIS & PxIE) != 0.
                hbaIs <- hbaIs &&& ~~~value
                recomputeIrq false
            | HbaCccCtl -> cccCtl <- value
            | HbaCccPorts -> cccPorts <- value
            | HbaEmCtl -> emCtl <- value
            | HbaBohc ->
                let oos = (value &&& BohcOos) <> 0u
                let bos = (value &&& BohcBos) <> 0u
                let sooe = if (value &&& BohcSooe) <> 0u then BohcSooe else 0u
                if oos then
                    // Complete BIOS -> OS ownership handoff cleanly.
                    bohc <- BohcOos ||| sooe
                elif bos then
                    bohc <- BohcBos ||| sooe
                else
                    bohc <- (bohc &&& (BohcBos ||| BohcOos)) ||| sooe
            | _ -> ()
        elif off >= PortRegsBase then
            let rel = off - PortRegsBase
            let portIdx = rel / PortRegsStride
            let regOff = rel % PortRegsStride
            if portIdx >= 0 && portIdx < portCount then
                ports.[portIdx].Write32(regOff, value)
                if regOff = PxIe then
                    recomputeIrqForPort portIdx true

    /// Byte-granular MMIO read supporting 1/2/4/8-byte accesses.
    member this.MmioRead(offset: uint64, dst: byte[]) =
        let mutable i = 0
        while i < dst.Length do
            let cur = offset + uint64 i
            let aligned = cur &&& 0xFFFFFFFFFFFFFFFCUL
            let word = this.Read32 aligned
            let shift = int (cur &&& 3UL) * 8
            dst.[i] <- byte ((word >>> shift) &&& 0xFFu)
            i <- i + 1

    /// Byte-granular MMIO write supporting 1/2/4/8-byte accesses.
    member this.MmioWrite(offset: uint64, src: byte[]) =
        let mutable i = 0
        while i < src.Length do
            let cur = offset + uint64 i
            let aligned = cur &&& 0xFFFFFFFFFFFFFFFCUL
            let lane = int (cur &&& 3UL)
            if lane = 0 && i + 4 <= src.Length then
                let word = readU32 src i
                this.Write32(aligned, word)
                i <- i + 4
            else
                let mutable word = this.Read32 aligned
                let mutable curI = i
                while curI < src.Length && ((offset + uint64 curI) &&& 0xFFFFFFFFFFFFFFFCUL) = aligned do
                    let sh = int ((offset + uint64 curI) &&& 3UL) * 8
                    word <- (word &&& ~~~(0xFFu <<< sh)) ||| (uint32 src.[curI] <<< sh)
                    curI <- curI + 1
                this.Write32(aligned, word)
                i <- curI
