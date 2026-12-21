module BlockLease

// ============================================================================
// Capability-scoped, crash-safe virtual 4 KiB block volume allocator.
//
// Zero-filesystem persistent block storage layered over a pluggable
// BlockBackend (real bdev partition in rbt-os, or ephemeral RAM backend for
// Private Browser and host FSI tests).
//
// On-disk layout (little-endian, 4 KiB blocks):
//   Block 0:                  Superblock slot 0
//   Block 1:                  Superblock slot 1
//   Block 2 .. 2+tb-1:        Metadata table slot 0
//   Block 2+tb .. 2+2*tb-1:   Metadata table slot 1
//   Block 2+2*tb .. total-1:  Data block pool (physical allocation units)
//
// Commit protocol (atomic double-buffered metadata + superblock):
//   1. Serialize full metadata table into the INACTIVE table slot
//      (slot = int (seq % 2L)), computing CRC-32 IEEE over all table blocks.
//   2. Flush()
//   3. Write alternate superblock slot (block 0 or 1) with seq + 1L,
//      tableStart pointing to the newly written table slot, tableCrc32,
//      and header CRC-32 IEEE.
//   4. Flush()
//
// On mount, both superblock slots are validated; the highest-seq valid
// superblock with a valid CRC-protected metadata table is selected. Free-block
// bitmap state is rebuilt strictly from active volume maps (single source of
// truth — zero leaked blocks across crashes).
//
// Capability split:
//   - Pool:         trusted storage pool handle (never exposed to apps)
//   - OwnerGrant:   held by Home's catalog (create/open/delegate/revoke/resize/delete)
//   - SessionGrant: held by a running app instance (capacity/read/write/flush/grow/discard)
// ============================================================================

[<Literal>]
let BlockSize = 4096

[<Literal>]
let private SbMagic = 0x4B4C4252u // "RBLK"

[<Literal>]
let private SbVersion = 1

[<Literal>]
let private TableMagic = 0x544C4252u // "RBLT"

[<Literal>]
let private TableVersion = 1

[<Literal>]
let private SbHeaderCrcOff = 44

[<Literal>]
let private TableHeaderBytes = 32

[<Literal>]
let private VolHeaderBytes = 32

[<Literal>]
let private MaxPoolBlocks = 0x7FFFFFFFL

[<Literal>]
let private MaxVolumesLimit = 1048576

type BlockError =
    | Revoked
    | ReadOnly
    | OutOfBounds
    | QuotaExceeded
    | PoolFull
    | NotFound
    | CorruptMetadata
    | IoError
    | InvalidArg

type BlockResult<'T> =
    | Ok of 'T
    | Err of BlockError

type BlockBackend = {
    TotalBlocks: int64
    ReadBlock: int64 -> byte[] -> int -> bool
    WriteBlock: int64 -> byte[] -> int -> bool
    Flush: unit -> bool
}

type private VolumeRecord = {
    mutable Active: bool
    mutable VolumeId: int64
    mutable Generation: int64
    mutable BlockCount: int
    mutable MaxBlocks: int
    mutable BlockMap: int[]
}

type Pool = private {
    Backend: BlockBackend
    PoolBlocks: int64
    TableBlocks: int
    DataStart: int64
    DataBlocks: int
    MaxVolumes: int
    mutable Seq: int64
    mutable ActiveSlot: int
    mutable NextVolumeId: int64
    Volumes: VolumeRecord[]
    FreeBitmap: byte[]
    mutable FreeCount: int
    mutable AllocHint: int
    Scratch: byte[]
    ZeroBuf: byte[]
}

type OwnerGrant = private {
    Pool: Pool
    Slot: int
    VolumeId: int64
}

type SessionGrant = private {
    Pool: Pool
    Slot: int
    VolumeId: int64
    Generation: int64
    Writable: bool
}

// ============================================================================
// Pure little-endian serialization & IEEE 802.3 CRC-32 helpers
// (no System.BitConverter / System.Array.Copy; clean in both FSI and rbtc)
// ============================================================================

let private crc32Update (crc0: uint32) (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable crc = crc0
    let mutable i = 0
    while i < len do
        crc <- crc ^^^ uint32 buf.[off + i]
        let mutable bit = 0
        while bit < 8 do
            if (crc &&& 1u) <> 0u then
                crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else
                crc <- crc >>> 1
            bit <- bit + 1
        i <- i + 1
    crc

let private crc32Bytes (buf: byte[]) (off: int) (len: int) : uint32 =
    (crc32Update 0xFFFFFFFFu buf off len) ^^^ 0xFFFFFFFFu

let private readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private readI32LE (buf: byte[]) (off: int) : int =
    int (readU32LE buf off)

let private writeI32LE (buf: byte[]) (off: int) (v: int) : unit =
    writeU32LE buf off (uint32 v)

let private readI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (readU32LE buf off)
    let hi = int64 (readU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private writeI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    writeU32LE buf off (uint32 (v &&& 0xFFFFFFFFL))
    writeU32LE buf (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

let private zeroArray (buf: byte[]) : unit =
    let n = buf.Length
    let mutable i = 0
    while i < n do
        buf.[i] <- 0uy
        i <- i + 1

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private checkBufBounds (buf: byte[]) (off: int) : bool =
    off >= 0 && off <= buf.Length && buf.Length - off >= BlockSize

// ============================================================================
// Layout & free-block bitmap helpers
// ============================================================================

let private requiredTableBlocks (poolBlocks: int64) (maxVolumes: int) : int =
    let dataUpper = if poolBlocks > 2L then poolBlocks - 2L else 0L
    let rawBytes = int64 TableHeaderBytes + int64 maxVolumes * int64 VolHeaderBytes + dataUpper * 4L
    let blocks = (rawBytes + int64 (BlockSize - 1)) / int64 BlockSize
    if blocks < 1L then 1 else int blocks

let private tableStartForSlot (slot: int) (tableBlocks: int) : int64 =
    2L + int64 slot * int64 tableBlocks

let private bitmapBytes (dataBlocks: int) : int =
    (dataBlocks + 7) / 8

let private isBitSet (bm: byte[]) (idx: int) : bool =
    (int bm.[idx >>> 3] &&& (1 <<< (idx &&& 7))) <> 0

let private setBit (bm: byte[]) (idx: int) : unit =
    let byteIdx = idx >>> 3
    bm.[byteIdx] <- byte (int bm.[byteIdx] ||| (1 <<< (idx &&& 7)))

let private clearBit (bm: byte[]) (idx: int) : unit =
    let byteIdx = idx >>> 3
    bm.[byteIdx] <- byte (int bm.[byteIdx] &&& (~~~(1 <<< (idx &&& 7))))

let private emptyVolume () : VolumeRecord =
    { Active = false
      VolumeId = 0L
      Generation = 0L
      BlockCount = 0
      MaxBlocks = 0
      BlockMap = [||] }

let private makeVolumes (count: int) : VolumeRecord[] =
    let arr = Array.zeroCreate<VolumeRecord> count
    let mutable i = 0
    while i < count do
        arr.[i] <- emptyVolume ()
        i <- i + 1
    arr

let private allocPhysicalBlocks (pool: Pool) (count: int) : int[] =
    let out = Array.zeroCreate<int> count
    let mutable got = 0
    let mutable cursor = pool.AllocHint
    let dataBlocks = pool.DataBlocks
    let dataStart = int pool.DataStart
    let mutable scanned = 0
    while got < count && scanned < dataBlocks do
        if cursor >= dataBlocks then cursor <- 0
        if not (isBitSet pool.FreeBitmap cursor) then
            setBit pool.FreeBitmap cursor
            out.[got] <- dataStart + cursor
            got <- got + 1
        cursor <- cursor + 1
        scanned <- scanned + 1
    pool.AllocHint <- if dataBlocks > 0 then cursor % dataBlocks else 0
    pool.FreeCount <- pool.FreeCount - got
    out

let private releasePhysicalBlocks (pool: Pool) (blockIndices: int[]) (count: int) : unit =
    let dataStart = int pool.DataStart
    let mutable i = 0
    while i < count do
        let rel = blockIndices.[i] - dataStart
        if rel >= 0 && rel < pool.DataBlocks && isBitSet pool.FreeBitmap rel then
            clearBit pool.FreeBitmap rel
            pool.FreeCount <- pool.FreeCount + 1
        i <- i + 1

let private zeroPhysicalBlocks (pool: Pool) (blockIndices: int[]) (count: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while i < count && ok do
        if not (pool.Backend.WriteBlock (int64 blockIndices.[i]) pool.ZeroBuf 0) then
            ok <- false
        i <- i + 1
    ok

// ============================================================================
// Superblock & double-buffered metadata table I/O
// ============================================================================

type private SuperblockInfo = {
    Slot: int
    Seq: int64
    PoolBlocks: int64
    TableStart: int64
    TableBlocks: int
    MaxVolumes: int
    TableCrc32: uint32
}

let private encodeSuperblock (buf: byte[]) (seq: int64) (poolBlocks: int64) (tableStart: int64) (tableBlocks: int) (maxVolumes: int) (tableCrc: uint32) : unit =
    zeroArray buf
    writeU32LE buf 0 SbMagic
    writeI32LE buf 4 SbVersion
    writeI64LE buf 8 seq
    writeI64LE buf 16 poolBlocks
    writeI64LE buf 24 tableStart
    writeI32LE buf 32 tableBlocks
    writeI32LE buf 36 maxVolumes
    writeU32LE buf 40 tableCrc
    let crc = crc32Bytes buf 0 SbHeaderCrcOff
    writeU32LE buf SbHeaderCrcOff crc

let private decodeSuperblock (buf: byte[]) (slot: int) (backendTotal: int64) : SuperblockInfo option =
    let magic = readU32LE buf 0
    let version = readI32LE buf 4
    let seq = readI64LE buf 8
    let poolBlocks = readI64LE buf 16
    let tableStart = readI64LE buf 24
    let tableBlocks = readI32LE buf 32
    let maxVolumes = readI32LE buf 36
    let tableCrc = readU32LE buf 40
    let storedCrc = readU32LE buf SbHeaderCrcOff
    let computedCrc = crc32Bytes buf 0 SbHeaderCrcOff
    if magic <> SbMagic || version <> SbVersion || storedCrc <> computedCrc then
        None
    elif seq < 1L || maxVolumes < 1 || maxVolumes > MaxVolumesLimit || tableBlocks < 1 then
        None
    elif poolBlocks <= 0L || poolBlocks > MaxPoolBlocks || poolBlocks > backendTotal then
        None
    else
        let expectedTableStart = tableStartForSlot slot tableBlocks
        let dataStart = 2L + 2L * int64 tableBlocks
        let minTableBlocks = requiredTableBlocks poolBlocks maxVolumes
        if tableStart <> expectedTableStart || poolBlocks <= dataStart || tableBlocks < minTableBlocks then
            None
        else
            Some {
                Slot = slot
                Seq = seq
                PoolBlocks = poolBlocks
                TableStart = tableStart
                TableBlocks = tableBlocks
                MaxVolumes = maxVolumes
                TableCrc32 = tableCrc
            }

let private countActiveVolumes (volumes: VolumeRecord[]) : int =
    let mutable n = 0
    let mutable i = 0
    while i < volumes.Length do
        if volumes.[i].Active then n <- n + 1
        i <- i + 1
    n

// Stream-writes the metadata table to `tableStart` using a single 4 KiB scratch buffer.
// Returns (ok, tableCrc32).
let private writeMetadataTable (backend: BlockBackend) (scratch: byte[]) (tableStart: int64) (tableBlocks: int) (seq: int64) (nextVolumeId: int64) (volumes: VolumeRecord[]) : struct (bool * uint32) =
    let mutable blkIdx = 0
    let mutable off = 0
    let mutable crc = 0xFFFFFFFFu
    let mutable ok = true

    zeroArray scratch

    let flushBlock () =
        if ok then
            if blkIdx >= tableBlocks then
                ok <- false
            else
                crc <- crc32Update crc scratch 0 BlockSize
                if not (backend.WriteBlock (tableStart + int64 blkIdx) scratch 0) then
                    ok <- false
                else
                    blkIdx <- blkIdx + 1
                    off <- 0
                    zeroArray scratch

    let writeU32 (v: uint32) =
        if ok then
            if off = BlockSize then flushBlock ()
            if ok then
                writeU32LE scratch off v
                off <- off + 4

    let writeI32 (v: int) = writeU32 (uint32 v)

    let writeI64 (v: int64) =
        writeU32 (uint32 (v &&& 0xFFFFFFFFL))
        writeU32 (uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

    let activeCount = countActiveVolumes volumes

    // Table header (32 bytes)
    writeU32 TableMagic
    writeI32 TableVersion
    writeI64 seq
    writeI64 nextVolumeId
    writeI32 activeCount
    writeI32 0

    // Packed active volume records
    let mutable vi = 0
    while vi < volumes.Length && ok do
        let v = volumes.[vi]
        if v.Active then
            writeI64 v.VolumeId
            writeI64 v.Generation
            writeI32 v.BlockCount
            writeI32 v.MaxBlocks
            writeI32 1
            writeI32 0
            let mutable bi = 0
            while bi < v.BlockCount && ok do
                writeU32 (uint32 v.BlockMap.[bi])
                bi <- bi + 1
        vi <- vi + 1

    // Flush final partial block and zero-pad remaining table blocks.
    while ok && blkIdx < tableBlocks do
        flushBlock ()

    if ok then struct (true, crc ^^^ 0xFFFFFFFFu)
    else struct (false, 0u)

// Reads and strictly validates a metadata table pointed to by `sb`.
// Rebuilds the free-block bitmap solely from active volume maps.
let private loadMetadataTable (backend: BlockBackend) (sb: SuperblockInfo) : BlockResult<Pool> =
    let dataStart = 2L + 2L * int64 sb.TableBlocks
    let dataBlocks = int (sb.PoolBlocks - dataStart)
    let scratch = Array.zeroCreate<byte> BlockSize
    let mutable crc = 0xFFFFFFFFu
    let mutable curBlk = -1
    let mutable off = BlockSize
    let mutable ok = true

    let ensureBlock (idx: int) =
        if idx < 0 || idx >= sb.TableBlocks then
            ok <- false
        elif idx <> curBlk then
            if not (backend.ReadBlock (sb.TableStart + int64 idx) scratch 0) then
                ok <- false
            else
                crc <- crc32Update crc scratch 0 BlockSize
                curBlk <- idx
                off <- 0

    let readU32 () : uint32 =
        if not ok then 0u
        else
            if off >= BlockSize then ensureBlock (curBlk + 1)
            if not ok then 0u
            else
                let v = readU32LE scratch off
                off <- off + 4
                v

    let readI32 () : int = int (readU32 ())

    let readI64 () : int64 =
        let lo = int64 (readU32 ())
        let hi = int64 (readU32 ())
        lo ||| (hi <<< 32)

    let tMagic = readU32 ()
    let tVersion = readI32 ()
    let tSeq = readI64 ()
    let nextVolId = readI64 ()
    let activeCount = readI32 ()
    let reserved = readI32 ()

    if not ok then
        Err IoError
    elif tMagic <> TableMagic || tVersion <> TableVersion || tSeq <> sb.Seq || reserved <> 0 then
        Err CorruptMetadata
    elif nextVolId < 1L || activeCount < 0 || activeCount > sb.MaxVolumes then
        Err CorruptMetadata
    else
        let volumes = makeVolumes sb.MaxVolumes
        let bm = Array.zeroCreate<byte> (bitmapBytes dataBlocks)
        let mutable usedBlocks = 0
        let mutable corrupt = false
        let mutable i = 0
        let dataStartI = int dataStart
        let poolBlocksI = int sb.PoolBlocks

        while i < activeCount && ok && not corrupt do
            let volId = readI64 ()
            let gen = readI64 ()
            let blkCount = readI32 ()
            let maxBlks = readI32 ()
            let activeFlag = readI32 ()
            let volRes = readI32 ()
            if not ok then
                ()
            elif volId < 1L || volId >= nextVolId || gen < 1L || activeFlag <> 1 || volRes <> 0 then
                corrupt <- true
            elif maxBlks < 1 || blkCount < 0 || blkCount > maxBlks || blkCount > dataBlocks - usedBlocks then
                corrupt <- true
            else
                // Reject duplicate VolumeIds.
                let mutable dupId = false
                let mutable j = 0
                while j < i do
                    if volumes.[j].VolumeId = volId then dupId <- true
                    j <- j + 1
                if dupId then
                    corrupt <- true
                else
                    let map = Array.zeroCreate<int> blkCount
                    let mutable bi = 0
                    while bi < blkCount && ok && not corrupt do
                        let physU = readU32 ()
                        if ok then
                            let phys64 = int64 physU
                            if phys64 < dataStart || phys64 >= sb.PoolBlocks then
                                corrupt <- true
                            else
                                let phys = int phys64
                                let rel = phys - dataStartI
                                if phys < dataStartI || phys >= poolBlocksI || isBitSet bm rel then
                                    corrupt <- true
                                else
                                    setBit bm rel
                                    map.[bi] <- phys
                                    usedBlocks <- usedBlocks + 1
                        bi <- bi + 1
                    if not corrupt && ok then
                        volumes.[i] <- {
                            Active = true
                            VolumeId = volId
                            Generation = gen
                            BlockCount = blkCount
                            MaxBlocks = maxBlks
                            BlockMap = map
                        }
            i <- i + 1

        // Finish hashing any unread trailing metadata blocks for full-table CRC verification.
        while ok && curBlk + 1 < sb.TableBlocks do
            ensureBlock (curBlk + 1)

        if not ok then
            Err IoError
        elif corrupt || (crc ^^^ 0xFFFFFFFFu) <> sb.TableCrc32 then
            Err CorruptMetadata
        else
            Ok {
                Backend = backend
                PoolBlocks = sb.PoolBlocks
                TableBlocks = sb.TableBlocks
                DataStart = dataStart
                DataBlocks = dataBlocks
                MaxVolumes = sb.MaxVolumes
                Seq = sb.Seq
                ActiveSlot = sb.Slot
                NextVolumeId = nextVolId
                Volumes = volumes
                FreeBitmap = bm
                FreeCount = dataBlocks - usedBlocks
                AllocHint = 0
                Scratch = scratch
                ZeroBuf = Array.zeroCreate<byte> BlockSize
            }

// Two-phase durable commit:
//   write inactive table slot -> Flush -> write alternate superblock -> Flush.
let private commitPool (pool: Pool) (nextVolumeId: int64) : BlockResult<unit> =
    let nextSeq = pool.Seq + 1L
    let nextSlot = int (pool.Seq % 2L)
    let newTableStart = tableStartForSlot nextSlot pool.TableBlocks
    let struct (tblOk, tableCrc) =
        writeMetadataTable pool.Backend pool.Scratch newTableStart pool.TableBlocks nextSeq nextVolumeId pool.Volumes
    if not tblOk then
        Err IoError
    elif not (pool.Backend.Flush ()) then
        Err IoError
    else
        encodeSuperblock pool.Scratch nextSeq pool.PoolBlocks newTableStart pool.TableBlocks pool.MaxVolumes tableCrc
        if not (pool.Backend.WriteBlock (int64 nextSlot) pool.Scratch 0) then
            Err IoError
        elif not (pool.Backend.Flush ()) then
            Err IoError
        else
            pool.Seq <- nextSeq
            pool.ActiveSlot <- nextSlot
            pool.NextVolumeId <- nextVolumeId
            Ok ()

// ============================================================================
// Public Pool format / mount API
// ============================================================================

/// Format a BlockBackend as a new empty crash-safe block lease pool.
let format (backend: BlockBackend) (maxVolumes: int) : BlockResult<Pool> =
    if backend.TotalBlocks <= 0L || backend.TotalBlocks > MaxPoolBlocks then
        Err InvalidArg
    elif maxVolumes < 1 || maxVolumes > MaxVolumesLimit then
        Err InvalidArg
    else
        let tb = requiredTableBlocks backend.TotalBlocks maxVolumes
        let dataStart = 2L + 2L * int64 tb
        if dataStart >= backend.TotalBlocks then
            Err InvalidArg
        else
            let dataBlocks = int (backend.TotalBlocks - dataStart)
            let scratch = Array.zeroCreate<byte> BlockSize
            let zeroBuf = Array.zeroCreate<byte> BlockSize
            let volumes = makeVolumes maxVolumes
            let initSeq = 1L
            let initSlot = 0
            let initTableStart = tableStartForSlot initSlot tb
            let initNextVolId = 1L

            // Clear slot 1 first so no stale higher-seq superblock can survive reformat.
            if not (backend.WriteBlock 1L zeroBuf 0) then
                Err IoError
            elif not (backend.Flush ()) then
                Err IoError
            else
                let struct (tblOk, tableCrc) =
                    writeMetadataTable backend scratch initTableStart tb initSeq initNextVolId volumes
                if not tblOk then
                    Err IoError
                elif not (backend.Flush ()) then
                    Err IoError
                else
                    encodeSuperblock scratch initSeq backend.TotalBlocks initTableStart tb maxVolumes tableCrc
                    if not (backend.WriteBlock (int64 initSlot) scratch 0) then
                        Err IoError
                    elif not (backend.Flush ()) then
                        Err IoError
                    else
                        Ok {
                            Backend = backend
                            PoolBlocks = backend.TotalBlocks
                            TableBlocks = tb
                            DataStart = dataStart
                            DataBlocks = dataBlocks
                            MaxVolumes = maxVolumes
                            Seq = initSeq
                            ActiveSlot = initSlot
                            NextVolumeId = initNextVolId
                            Volumes = volumes
                            FreeBitmap = Array.zeroCreate<byte> (bitmapBytes dataBlocks)
                            FreeCount = dataBlocks
                            AllocHint = 0
                            Scratch = scratch
                            ZeroBuf = zeroBuf
                        }

/// Mount an existing block lease pool by validating both superblock slots
/// and selecting the highest-seq valid superblock + CRC-verified metadata table.
let mount (backend: BlockBackend) : BlockResult<Pool> =
    if backend.TotalBlocks < 5L || backend.TotalBlocks > MaxPoolBlocks then
        Err CorruptMetadata
    else
        let buf = Array.zeroCreate<byte> BlockSize
        let sb0 =
            if backend.ReadBlock 0L buf 0 then decodeSuperblock buf 0 backend.TotalBlocks
            else None
        let sb1 =
            if backend.ReadBlock 1L buf 0 then decodeSuperblock buf 1 backend.TotalBlocks
            else None
        match sb0, sb1 with
        | None, None -> Err CorruptMetadata
        | Some s, None -> loadMetadataTable backend s
        | None, Some s -> loadMetadataTable backend s
        | Some a, Some b ->
            let primary, secondary = if a.Seq >= b.Seq then a, b else b, a
            match loadMetadataTable backend primary with
            | Ok pool -> Ok pool
            | Err _ ->
                // Recover to prior consistent commit if primary table was torn or corrupt.
                loadMetadataTable backend secondary

// ============================================================================
// Capability validation helpers
// ============================================================================

let private resolveOwner (owner: OwnerGrant) : BlockResult<VolumeRecord> =
    let pool = owner.Pool
    if owner.Slot < 0 || owner.Slot >= pool.MaxVolumes then
        Err Revoked
    else
        let vol = pool.Volumes.[owner.Slot]
        if not vol.Active || vol.VolumeId <> owner.VolumeId then
            Err Revoked
        else
            Ok vol

let private resolveSession (s: SessionGrant) : BlockResult<VolumeRecord> =
    let pool = s.Pool
    if s.Slot < 0 || s.Slot >= pool.MaxVolumes then
        Err Revoked
    else
        let vol = pool.Volumes.[s.Slot]
        if not vol.Active || vol.VolumeId <> s.VolumeId || vol.Generation <> s.Generation then
            Err Revoked
        else
            Ok vol

let private resizeVolume (pool: Pool) (vol: VolumeRecord) (newBlocks: int) : BlockResult<unit> =
    if newBlocks < 0 then
        Err InvalidArg
    elif newBlocks > vol.MaxBlocks then
        Err QuotaExceeded
    elif newBlocks = vol.BlockCount then
        Ok ()
    elif newBlocks > vol.BlockCount then
        let oldCount = vol.BlockCount
        let oldMap = vol.BlockMap
        let delta = newBlocks - oldCount
        if delta > pool.FreeCount then
            Err PoolFull
        else
            let added = allocPhysicalBlocks pool delta
            if not (zeroPhysicalBlocks pool added delta) then
                releasePhysicalBlocks pool added delta
                Err IoError
            else
                let newMap = Array.zeroCreate<int> newBlocks
                let mutable i = 0
                while i < oldCount do
                    newMap.[i] <- oldMap.[i]
                    i <- i + 1
                let mutable j = 0
                while j < delta do
                    newMap.[oldCount + j] <- added.[j]
                    j <- j + 1
                vol.BlockMap <- newMap
                vol.BlockCount <- newBlocks
                match commitPool pool pool.NextVolumeId with
                | Ok () -> Ok ()
                | Err e ->
                    vol.BlockMap <- oldMap
                    vol.BlockCount <- oldCount
                    releasePhysicalBlocks pool added delta
                    Err e
    else
        let oldCount = vol.BlockCount
        let oldMap = vol.BlockMap
        let freedCount = oldCount - newBlocks
        let freed = Array.zeroCreate<int> freedCount
        let newMap = Array.zeroCreate<int> newBlocks
        let mutable i = 0
        while i < newBlocks do
            newMap.[i] <- oldMap.[i]
            i <- i + 1
        let mutable j = 0
        while j < freedCount do
            freed.[j] <- oldMap.[newBlocks + j]
            j <- j + 1
        vol.BlockMap <- newMap
        vol.BlockCount <- newBlocks
        // Commit metadata before zeroing/reclaiming freed blocks so a failed
        // commit never destroys data belonging to the prior committed volume.
        match commitPool pool pool.NextVolumeId with
        | Ok () ->
            zeroPhysicalBlocks pool freed freedCount |> ignore
            releasePhysicalBlocks pool freed freedCount
            Ok ()
        | Err e ->
            vol.BlockMap <- oldMap
            vol.BlockCount <- oldCount
            Err e

// ============================================================================
// OwnerGrant API (held by Home's catalog)
// ============================================================================

/// Allocate a new volume inside `pool` with initial size and hard MaxBlocks quota.
let createVolume (pool: Pool) (initialBlocks: int) (maxBlocks: int) : BlockResult<OwnerGrant> =
    if initialBlocks < 0 || maxBlocks <= 0 || initialBlocks > maxBlocks then
        Err InvalidArg
    elif initialBlocks > pool.FreeCount then
        Err PoolFull
    else
        let mutable slot = -1
        let mutable i = 0
        while i < pool.MaxVolumes && slot < 0 do
            if not pool.Volumes.[i].Active then slot <- i
            i <- i + 1
        if slot < 0 then
            Err PoolFull
        else
            let added =
                if initialBlocks > 0 then allocPhysicalBlocks pool initialBlocks
                else [||]
            if initialBlocks > 0 && not (zeroPhysicalBlocks pool added initialBlocks) then
                releasePhysicalBlocks pool added initialBlocks
                Err IoError
            else
                let vol = pool.Volumes.[slot]
                let newId = pool.NextVolumeId
                vol.Active <- true
                vol.VolumeId <- newId
                vol.Generation <- 1L
                vol.BlockCount <- initialBlocks
                vol.MaxBlocks <- maxBlocks
                vol.BlockMap <- added
                match commitPool pool (newId + 1L) with
                | Ok () ->
                    Ok { Pool = pool; Slot = slot; VolumeId = newId }
                | Err e ->
                    vol.Active <- false
                    vol.VolumeId <- 0L
                    vol.Generation <- 0L
                    vol.BlockCount <- 0
                    vol.MaxBlocks <- 0
                    vol.BlockMap <- [||]
                    if initialBlocks > 0 then releasePhysicalBlocks pool added initialBlocks
                    Err e

/// Open an OwnerGrant for an existing active volume by ID.
let openOwner (pool: Pool) (volumeId: int64) : BlockResult<OwnerGrant> =
    if volumeId < 1L then
        Err NotFound
    else
        let mutable found = -1
        let mutable i = 0
        while i < pool.MaxVolumes && found < 0 do
            let v = pool.Volumes.[i]
            if v.Active && v.VolumeId = volumeId then found <- i
            i <- i + 1
        if found < 0 then Err NotFound
        else Ok { Pool = pool; Slot = found; VolumeId = volumeId }

let volumeId (owner: OwnerGrant) : int64 = owner.VolumeId

/// Delegate a read-only or writable app session grant bound to the current generation.
let delegateSession (owner: OwnerGrant) (writable: bool) : BlockResult<SessionGrant> =
    match resolveOwner owner with
    | Err e -> Err e
    | Ok vol ->
        Ok {
            Pool = owner.Pool
            Slot = owner.Slot
            VolumeId = vol.VolumeId
            Generation = vol.Generation
            Writable = writable
        }

/// Atomically bump the volume's session generation, immediately invalidating all
/// previously issued SessionGrants while keeping the OwnerGrant valid.
let revokeSessions (owner: OwnerGrant) : BlockResult<unit> =
    match resolveOwner owner with
    | Err e -> Err e
    | Ok vol ->
        let oldGen = vol.Generation
        vol.Generation <- oldGen + 1L
        match commitPool owner.Pool owner.Pool.NextVolumeId with
        | Ok () -> Ok ()
        | Err e ->
            vol.Generation <- oldGen
            Err e

/// Grow or shrink a volume within its MaxBlocks quota and available pool space.
let resize (owner: OwnerGrant) (newBlocks: int) : BlockResult<unit> =
    match resolveOwner owner with
    | Err e -> Err e
    | Ok vol -> resizeVolume owner.Pool vol newBlocks

/// Delete a volume: revokes all sessions, clears metadata, commits atomically,
/// then zeroes and frees all physical blocks back to the pool.
let deleteVolume (owner: OwnerGrant) : BlockResult<unit> =
    match resolveOwner owner with
    | Err e -> Err e
    | Ok vol ->
        let pool = owner.Pool
        let oldId = vol.VolumeId
        let oldGen = vol.Generation
        let oldCount = vol.BlockCount
        let oldMax = vol.MaxBlocks
        let oldMap = vol.BlockMap

        vol.Active <- false
        vol.VolumeId <- 0L
        vol.Generation <- oldGen + 1L
        vol.BlockCount <- 0
        vol.MaxBlocks <- 0
        vol.BlockMap <- [||]

        match commitPool pool pool.NextVolumeId with
        | Ok () ->
            if oldCount > 0 then
                zeroPhysicalBlocks pool oldMap oldCount |> ignore
                releasePhysicalBlocks pool oldMap oldCount
            Ok ()
        | Err e ->
            vol.Active <- true
            vol.VolumeId <- oldId
            vol.Generation <- oldGen
            vol.BlockCount <- oldCount
            vol.MaxBlocks <- oldMax
            vol.BlockMap <- oldMap
            Err e

// ============================================================================
// SessionGrant API (held by a running app instance)
// ============================================================================

let capacity (s: SessionGrant) : BlockResult<int> =
    match resolveSession s with
    | Err e -> Err e
    | Ok vol -> Ok vol.BlockCount

let readBlock (s: SessionGrant) (logicalBlock: int) (dst: byte[]) (dstOff: int) : BlockResult<unit> =
    match resolveSession s with
    | Err e -> Err e
    | Ok vol ->
        if logicalBlock < 0 || logicalBlock >= vol.BlockCount then
            Err OutOfBounds
        elif not (checkBufBounds dst dstOff) then
            Err InvalidArg
        else
            let phys = int64 vol.BlockMap.[logicalBlock]
            if s.Pool.Backend.ReadBlock phys dst dstOff then Ok ()
            else Err IoError

let writeBlock (s: SessionGrant) (logicalBlock: int) (src: byte[]) (srcOff: int) : BlockResult<unit> =
    match resolveSession s with
    | Err e -> Err e
    | Ok vol ->
        if not s.Writable then
            Err ReadOnly
        elif logicalBlock < 0 || logicalBlock >= vol.BlockCount then
            Err OutOfBounds
        elif not (checkBufBounds src srcOff) then
            Err InvalidArg
        else
            let phys = int64 vol.BlockMap.[logicalBlock]
            if s.Pool.Backend.WriteBlock phys src srcOff then Ok ()
            else Err IoError

let flush (s: SessionGrant) : BlockResult<unit> =
    match resolveSession s with
    | Err e -> Err e
    | Ok _ ->
        if not s.Writable then Err ReadOnly
        elif s.Pool.Backend.Flush () then Ok ()
        else Err IoError

let grow (s: SessionGrant) (newBlocks: int) : BlockResult<unit> =
    match resolveSession s with
    | Err e -> Err e
    | Ok vol ->
        if not s.Writable then Err ReadOnly
        elif newBlocks < vol.BlockCount then Err InvalidArg
        else resizeVolume s.Pool vol newBlocks

let discard (s: SessionGrant) (startBlock: int) (count: int) : BlockResult<unit> =
    match resolveSession s with
    | Err e -> Err e
    | Ok vol ->
        if not s.Writable then
            Err ReadOnly
        elif startBlock < 0 || count < 0 || startBlock > vol.BlockCount || count > vol.BlockCount - startBlock then
            Err OutOfBounds
        else
            let pool = s.Pool
            let mutable ok = true
            let mutable i = 0
            while i < count && ok do
                let phys = int64 vol.BlockMap.[startBlock + i]
                if not (pool.Backend.WriteBlock phys pool.ZeroBuf 0) then
                    ok <- false
                i <- i + 1
            if ok then Ok () else Err IoError

// ============================================================================
// Backends
// ============================================================================

/// Ephemeral in-memory 4 KiB block backend (for Private Browser and host tests).
let createRamBackend (totalBlocks: int) : BlockBackend =
    let count = if totalBlocks > 0 then totalBlocks else 0
    let storage = Array.zeroCreate<byte[]> count
    let mutable i = 0
    while i < count do
        storage.[i] <- Array.zeroCreate<byte> BlockSize
        i <- i + 1
    { TotalBlocks = int64 count
      ReadBlock = fun blk dst dstOff ->
          if blk < 0L || blk >= int64 count || not (checkBufBounds dst dstOff) then
              false
          else
              copyBytes storage.[int blk] 0 dst dstOff BlockSize
              true
      WriteBlock = fun blk src srcOff ->
          if blk < 0L || blk >= int64 count || not (checkBufBounds src srcOff) then
              false
          else
              copyBytes src srcOff storage.[int blk] 0 BlockSize
              true
      Flush = fun () -> true }

#if !HOST_TEST
/// Kernel bdev partition backend bridging 4 KiB blocks (8 x 512B sectors)
/// to bdevRead512N64 / bdevWrite512N64 / bdevFlush.
let bdevBackend (partHandle: int) (startLba: int64) (totalBlocks: int64) : BlockBackend =
    let bounce = if partHandle > 0 && startLba >= 0L && totalBlocks > 0L then bdevBufAlloc BlockSize else 0
    let valid = partHandle > 0 && startLba >= 0L && totalBlocks > 0L && bounce <> 0
    { TotalBlocks = if valid then totalBlocks else 0L
      ReadBlock = fun blk dst dstOff ->
          if not valid || blk < 0L || blk >= totalBlocks || not (checkBufBounds dst dstOff) then
              false
          else
              let st = bdevRead512N64 partHandle (startLba + blk * 8L) 8 bounce 0
              if st <> 0 then false
              else
                  let src = bufAddrPtr bounce
                  let mutable i = 0
                  while i < BlockSize do
                      dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
                      i <- i + 1
                  true
      WriteBlock = fun blk src srcOff ->
          if not valid || blk < 0L || blk >= totalBlocks || not (checkBufBounds src srcOff) then
              false
          else
              let dst = bufAddrPtr bounce
              let mutable i = 0
              while i < BlockSize do
                  kWr8 dst (i * 1<bytes>) (int src.[srcOff + i])
                  i <- i + 1
              bdevWrite512N64 partHandle (startLba + blk * 8L) 8 bounce 0 = 0
      Flush = fun () ->
          if not valid then false
          else bdevFlush partHandle = 0 }
#endif
