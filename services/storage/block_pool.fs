module BlockPool

// ============================================================================
// Persistent named volume catalog backed by a reserved BlockLease volume.
//
// Maps printable-ASCII volume names to BlockLease VolumeIds with
// double-buffered, CRC-32-protected catalog slots inside reserved volume 1L.
//
// On-volume layout inside catalog volume (VolumeId = 1L, 4 KiB blocks):
//   Blocks 0 .. sb-1:     Catalog slot 0
//   Blocks sb .. 2*sb-1:  Catalog slot 1
//
// Each slot stores a 48-byte header followed by packed 96-byte entries,
// zero-padded to the end of the slot:
//   Header (48 bytes, little-endian):
//     +0  u32 Magic          ("RBCT" = 0x54434252u)
//     +4  i32 Version        (1)
//     +8  i64 Seq            (monotonically increasing, >= 1L)
//     +16 i64 NextCreatedSeq (monotonically increasing, >= 1L)
//     +24 i32 MaxEntries     (1 .. MaxCatalogEntriesLimit)
//     +28 i32 ActiveCount    (0 .. MaxEntries)
//     +32 i32 Reserved       (0)
//     +36 u32 BodyCrc32      (IEEE CRC-32 over bytes [48 .. sb * BlockSize))
//     +40 i32 Reserved2      (0)
//     +44 u32 HeaderCrc32    (IEEE CRC-32 over bytes [0 .. 44))
//
//   Entry (96 bytes, little-endian):
//     +0  i64 VolumeId       (>= 2L; 1L is reserved for the catalog itself)
//     +8  i64 CreatedSeq     (>= 1L && < NextCreatedSeq)
//     +16 i32 MaxBlocks      (>= 1)
//     +20 i32 NameLen        (1 .. 64)
//     +24 i32 Flags          (1 = active)
//     +28 i32 Reserved       (0)
//     +32 [64] byte Name     (printable ASCII, zero-padded past NameLen)
//
// Commit protocol:
//   1. Compute BodyCrc32 and HeaderCrc32 for the new catalog state.
//   2. Stream-write the full image into the INACTIVE slot
//      (slot = int (cat.Seq % 2L)).
//   3. BlockLease.flush() the catalog session.
//   4. Only after flush succeeds, update in-memory catalog state.
//
// On open/remount, both slots are validated and the highest-seq valid slot is
// selected; if the primary slot is torn/corrupt, the prior valid slot is used.
// ============================================================================

[<Literal>]
let CatalogVolumeId = 1L

[<Literal>]
let MaxNameLen = 64

/// Reserved entry name: the one in-flight volume of a dedicated catalog.
/// Written only by provisionDedicated / uninstallDedicated.
[<Literal>]
let PendingVolumeName = "__pkg/pending"

[<Literal>]
let private CatalogMagic = 0x54434252u // "RBCT"

[<Literal>]
let private CatalogVersion = 1

[<Literal>]
let private HeaderBytes = 48

[<Literal>]
let private HeaderCrcOff = 44

[<Literal>]
let private RecordBytes = 96

[<Literal>]
let private MaxCatalogEntriesLimit = 4096

[<Literal>]
let private BlockSize = 4096

type CatalogError =
    | AlreadyExists
    | NotFound
    | CorruptCatalog
    | InvalidName
    | Lease of BlockLease.BlockError

type CatalogResult<'T> =
    | Ok of 'T
    | Err of CatalogError

type CatalogEntry = {
    Name: string
    VolumeId: int64
    CreatedSeq: int64
    MaxBlocks: int
}

type Catalog = private {
    Pool: BlockLease.Pool
    Owner: BlockLease.OwnerGrant
    Session: BlockLease.SessionGrant
    SlotBlocks: int
    MaxEntries: int
    mutable Seq: int64
    mutable ActiveSlot: int
    mutable NextCreatedSeq: int64
    mutable Entries: CatalogEntry[]
    Scratch: byte[]
    ZeroBuf: byte[]
    RecBuf: byte[]
    HdrBuf: byte[]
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

// ============================================================================
// Name validation & layout helpers
// ============================================================================

/// Strictly validate a catalog volume name:
/// non-empty, <= 64 bytes, printable ASCII (0x20..0x7E), no NUL or control chars.
let isValidName (name: string) : bool =
    if isNull name then
        false
    else
        let len = name.Length
        if len < 1 || len > MaxNameLen then
            false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < len do
                let c = int name.[i]
                if c < 32 || c > 126 then
                    ok <- false
                i <- i + 1
            ok

let private requiredSlotBlocks (maxEntries: int) : int =
    let totalBytes = int64 HeaderBytes + int64 maxEntries * int64 RecordBytes
    let blocks = (totalBytes + int64 (BlockSize - 1)) / int64 BlockSize
    if blocks < 1L then 1 else int blocks

let private encodeAsciiName (name: string) (buf: byte[]) (off: int) : unit =
    let len = name.Length
    let mutable i = 0
    while i < len do
        buf.[off + i] <- byte (int name.[i])
        i <- i + 1
    let mutable j = len
    while j < MaxNameLen do
        buf.[off + j] <- 0uy
        j <- j + 1

let private decodeAsciiName (buf: byte[]) (off: int) (len: int) : string =
    let mutable s = ""
    let mutable i = 0
    while i < len do
        s <- s + string (char (int buf.[off + i]))
        i <- i + 1
    s

let private isValidNameBytes (buf: byte[]) (off: int) (nameLen: int) : bool =
    if nameLen < 1 || nameLen > MaxNameLen then
        false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < nameLen do
            let b = int buf.[off + i]
            if b < 32 || b > 126 then
                ok <- false
            i <- i + 1
        let mutable j = nameLen
        while ok && j < MaxNameLen do
            if buf.[off + j] <> 0uy then
                ok <- false
            j <- j + 1
        ok

// ============================================================================
// Header & record encoding / decoding
// ============================================================================

type private SlotHeader = {
    Seq: int64
    NextCreatedSeq: int64
    MaxEntries: int
    ActiveCount: int
    BodyCrc32: uint32
}

type private DecodedSlot = {
    Slot: int
    Header: SlotHeader
    Entries: CatalogEntry[]
}

let private encodeHeader (hdrBuf: byte[]) (seq: int64) (nextCreatedSeq: int64) (maxEntries: int) (activeCount: int) (bodyCrc: uint32) : unit =
    zeroArray hdrBuf
    writeU32LE hdrBuf 0 CatalogMagic
    writeI32LE hdrBuf 4 CatalogVersion
    writeI64LE hdrBuf 8 seq
    writeI64LE hdrBuf 16 nextCreatedSeq
    writeI32LE hdrBuf 24 maxEntries
    writeI32LE hdrBuf 28 activeCount
    writeI32LE hdrBuf 32 0
    writeU32LE hdrBuf 36 bodyCrc
    writeI32LE hdrBuf 40 0
    let hdrCrc = crc32Bytes hdrBuf 0 HeaderCrcOff
    writeU32LE hdrBuf HeaderCrcOff hdrCrc

let private decodeHeader (buf: byte[]) (slotBlocks: int) : SlotHeader option =
    let magic = readU32LE buf 0
    let version = readI32LE buf 4
    let seq = readI64LE buf 8
    let nextCreatedSeq = readI64LE buf 16
    let maxEntries = readI32LE buf 24
    let activeCount = readI32LE buf 28
    let reserved1 = readI32LE buf 32
    let bodyCrc = readU32LE buf 36
    let reserved2 = readI32LE buf 40
    let storedCrc = readU32LE buf HeaderCrcOff
    let computedCrc = crc32Bytes buf 0 HeaderCrcOff
    if magic <> CatalogMagic || version <> CatalogVersion || storedCrc <> computedCrc then
        None
    elif reserved1 <> 0 || reserved2 <> 0 then
        None
    elif seq < 1L || nextCreatedSeq < 1L then
        None
    elif maxEntries < 1 || maxEntries > MaxCatalogEntriesLimit then
        None
    elif requiredSlotBlocks maxEntries <> slotBlocks then
        None
    elif activeCount < 0 || activeCount > maxEntries then
        None
    else
        Some {
            Seq = seq
            NextCreatedSeq = nextCreatedSeq
            MaxEntries = maxEntries
            ActiveCount = activeCount
            BodyCrc32 = bodyCrc
        }

let private encodeRecord (recBuf: byte[]) (entry: CatalogEntry) : unit =
    zeroArray recBuf
    writeI64LE recBuf 0 entry.VolumeId
    writeI64LE recBuf 8 entry.CreatedSeq
    writeI32LE recBuf 16 entry.MaxBlocks
    writeI32LE recBuf 20 entry.Name.Length
    writeI32LE recBuf 24 1
    writeI32LE recBuf 28 0
    encodeAsciiName entry.Name recBuf 32

let private computeBodyCrc (recBuf: byte[]) (zeroBuf: byte[]) (slotBlocks: int) (entries: CatalogEntry[]) : uint32 =
    let totalBodyBytes = slotBlocks * BlockSize - HeaderBytes
    let mutable crc = 0xFFFFFFFFu
    let mutable i = 0
    let n = entries.Length
    while i < n do
        encodeRecord recBuf entries.[i]
        crc <- crc32Update crc recBuf 0 RecordBytes
        i <- i + 1
    let mutable remBytes = totalBodyBytes - n * RecordBytes
    while remBytes > 0 do
        let chunk = if remBytes > BlockSize then BlockSize else remBytes
        crc <- crc32Update crc zeroBuf 0 chunk
        remBytes <- remBytes - chunk
    crc ^^^ 0xFFFFFFFFu

// Stream-write a full catalog slot into logical blocks
// [slotStart .. slotStart + slotBlocks - 1] and flush the session.
let private writeSlot
    (session: BlockLease.SessionGrant)
    (scratch: byte[])
    (zeroBuf: byte[])
    (recBuf: byte[])
    (hdrBuf: byte[])
    (slot: int)
    (slotBlocks: int)
    (seq: int64)
    (nextCreatedSeq: int64)
    (maxEntries: int)
    (entries: CatalogEntry[])
    : CatalogResult<unit> =
    let bodyCrc = computeBodyCrc recBuf zeroBuf slotBlocks entries
    encodeHeader hdrBuf seq nextCreatedSeq maxEntries entries.Length bodyCrc

    let slotStart = slot * slotBlocks
    let mutable blkIdx = 0
    let mutable off = 0
    let mutable ioErr : BlockLease.BlockError option = None

    zeroArray scratch

    let flushCurBlock () =
        if ioErr.IsNone then
            if blkIdx >= slotBlocks then
                ioErr <- Some BlockLease.OutOfBounds
            else
                match BlockLease.writeBlock session (slotStart + blkIdx) scratch 0 with
                | BlockLease.Ok () ->
                    blkIdx <- blkIdx + 1
                    off <- 0
                    zeroArray scratch
                | BlockLease.Err e ->
                    ioErr <- Some e

    let writeSlice (src: byte[]) (len: int) =
        let mutable srcOff = 0
        let mutable left = len
        while ioErr.IsNone && left > 0 do
            let space = BlockSize - off
            let take = if left < space then left else space
            copyBytes src srcOff scratch off take
            srcOff <- srcOff + take
            off <- off + take
            left <- left - take
            if off = BlockSize then
                flushCurBlock ()

    writeSlice hdrBuf HeaderBytes
    let mutable i = 0
    while ioErr.IsNone && i < entries.Length do
        encodeRecord recBuf entries.[i]
        writeSlice recBuf RecordBytes
        i <- i + 1

    while ioErr.IsNone && blkIdx < slotBlocks do
        flushCurBlock ()

    match ioErr with
    | Some e -> Err (Lease e)
    | None ->
        match BlockLease.flush session with
        | BlockLease.Ok () -> Ok ()
        | BlockLease.Err e -> Err (Lease e)

// Read and strictly validate one catalog slot, handling records that cross
// 4 KiB block boundaries cleanly.
let private loadSlot
    (session: BlockLease.SessionGrant)
    (scratch: byte[])
    (recBuf: byte[])
    (slot: int)
    (slotBlocks: int)
    : DecodedSlot option =
    let slotStart = slot * slotBlocks
    match BlockLease.readBlock session slotStart scratch 0 with
    | BlockLease.Err _ -> None
    | BlockLease.Ok () ->
        match decodeHeader scratch slotBlocks with
        | None -> None
        | Some hdr ->
            let mutable crc = crc32Update 0xFFFFFFFFu scratch HeaderBytes (BlockSize - HeaderBytes)
            let mutable curBlk = 0
            let mutable off = BlockSize - (BlockSize - HeaderBytes) // = HeaderBytes
            let mutable ioOk = true
            let mutable corrupt = false

            let readNextBlock () =
                curBlk <- curBlk + 1
                if curBlk >= slotBlocks then
                    ioOk <- false
                else
                    match BlockLease.readBlock session (slotStart + curBlk) scratch 0 with
                    | BlockLease.Ok () ->
                        crc <- crc32Update crc scratch 0 BlockSize
                        off <- 0
                    | BlockLease.Err _ ->
                        ioOk <- false

            let readRecord () =
                let mutable dstOff = 0
                let mutable left = RecordBytes
                while ioOk && left > 0 do
                    if off >= BlockSize then
                        readNextBlock ()
                    if ioOk then
                        let avail = BlockSize - off
                        let take = if left < avail then left else avail
                        copyBytes scratch off recBuf dstOff take
                        dstOff <- dstOff + take
                        off <- off + take
                        left <- left - take

            let entries = Array.zeroCreate<CatalogEntry> hdr.ActiveCount
            let mutable i = 0
            while i < hdr.ActiveCount && ioOk && not corrupt do
                readRecord ()
                if ioOk then
                    let volId = readI64LE recBuf 0
                    let createdSeq = readI64LE recBuf 8
                    let maxBlks = readI32LE recBuf 16
                    let nameLen = readI32LE recBuf 20
                    let flags = readI32LE recBuf 24
                    let resv = readI32LE recBuf 28
                    if volId < 2L || createdSeq < 1L || createdSeq >= hdr.NextCreatedSeq ||
                       maxBlks < 1 || flags <> 1 || resv <> 0 ||
                       not (isValidNameBytes recBuf 32 nameLen) then
                        corrupt <- true
                    else
                        let name = decodeAsciiName recBuf 32 nameLen
                        let mutable dup = false
                        let mutable j = 0
                        while j < i do
                            if entries.[j].VolumeId = volId || entries.[j].Name = name then
                                dup <- true
                            j <- j + 1
                        if dup then
                            corrupt <- true
                        else
                            entries.[i] <- {
                                Name = name
                                VolumeId = volId
                                CreatedSeq = createdSeq
                                MaxBlocks = maxBlks
                            }
                i <- i + 1

            // Hash any remaining unread blocks for full-slot CRC-32 verification.
            while ioOk && curBlk + 1 < slotBlocks do
                readNextBlock ()

            if not ioOk || corrupt then
                None
            elif (crc ^^^ 0xFFFFFFFFu) <> hdr.BodyCrc32 then
                None
            else
                Some {
                    Slot = slot
                    Header = hdr
                    Entries = entries
                }

// ============================================================================
// Internal catalog lookup & commit helpers
// ============================================================================

let private findEntryIndex (entries: CatalogEntry[]) (name: string) : int =
    let mutable found = -1
    let mutable i = 0
    while i < entries.Length && found < 0 do
        if entries.[i].Name = name then
            found <- i
        i <- i + 1
    found

let private copyEntries (entries: CatalogEntry[]) : CatalogEntry[] =
    let out = Array.zeroCreate<CatalogEntry> entries.Length
    let mutable i = 0
    while i < entries.Length do
        out.[i] <- entries.[i]
        i <- i + 1
    out

let private appendEntry (entries: CatalogEntry[]) (entry: CatalogEntry) : CatalogEntry[] =
    let oldLen = entries.Length
    let out = Array.zeroCreate<CatalogEntry> (oldLen + 1)
    let mutable i = 0
    while i < oldLen do
        out.[i] <- entries.[i]
        i <- i + 1
    out.[oldLen] <- entry
    out

let private removeEntryAt (entries: CatalogEntry[]) (idx: int) : CatalogEntry[] =
    let oldLen = entries.Length
    let out = Array.zeroCreate<CatalogEntry> (oldLen - 1)
    let mutable src = 0
    let mutable dst = 0
    while src < oldLen do
        if src <> idx then
            out.[dst] <- entries.[src]
            dst <- dst + 1
        src <- src + 1
    out

let private renameEntryAt (entries: CatalogEntry[]) (idx: int) (name: string) : CatalogEntry[] =
    let out = copyEntries entries
    let old = entries.[idx]
    out.[idx] <- {
        Name = name
        VolumeId = old.VolumeId
        CreatedSeq = old.CreatedSeq
        MaxBlocks = old.MaxBlocks
    }
    out

// True when the pool holds exactly the catalog volume plus every entry's volume.
// `unbacked` is the index of one entry known to have no volume, or -1.
let private ownsEveryVolume (cat: Catalog) (unbacked: int) : bool =
    let expected = if unbacked >= 0 then cat.Entries.Length else cat.Entries.Length + 1
    let mutable valid = BlockLease.volumeCount cat.Pool = expected
    let mutable i = 0
    while valid && i < cat.Entries.Length do
        if i <> unbacked then
            match BlockLease.openOwner cat.Pool cat.Entries.[i].VolumeId with
            | BlockLease.Ok _ -> ()
            | BlockLease.Err _ -> valid <- false
        i <- i + 1
    valid

let private commitCatalog (cat: Catalog) (nextEntries: CatalogEntry[]) (nextCreatedSeq: int64) : CatalogResult<unit> =
    let nextSeq = cat.Seq + 1L
    let nextSlot = int (cat.Seq % 2L)
    match writeSlot cat.Session cat.Scratch cat.ZeroBuf cat.RecBuf cat.HdrBuf nextSlot cat.SlotBlocks nextSeq nextCreatedSeq cat.MaxEntries nextEntries with
    | Err e -> Err e
    | Ok () ->
        cat.Seq <- nextSeq
        cat.ActiveSlot <- nextSlot
        cat.NextCreatedSeq <- nextCreatedSeq
        cat.Entries <- nextEntries
        Ok ()

// Commit the same state to both slots, so a later fallback cannot revive the
// state it replaces.
let private commitBothSlots (cat: Catalog) (nextEntries: CatalogEntry[]) (nextCreatedSeq: int64) : CatalogResult<unit> =
    match commitCatalog cat nextEntries nextCreatedSeq with
    | Err e -> Err e
    | Ok () -> commitCatalog cat nextEntries nextCreatedSeq

let private openExistingCatalog (pool: BlockLease.Pool) : CatalogResult<Catalog> =
    match BlockLease.openOwner pool CatalogVolumeId with
    | BlockLease.Err BlockLease.NotFound -> Err NotFound
    | BlockLease.Err e -> Err (Lease e)
    | BlockLease.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err e -> Err (Lease e)
        | BlockLease.Ok session ->
            match BlockLease.capacity session with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok cap ->
                if cap < 2 || (cap % 2) <> 0 then
                    Err CorruptCatalog
                else
                    let slotBlocks = cap / 2
                    let scratch = Array.zeroCreate<byte> BlockSize
                    let zeroBuf = Array.zeroCreate<byte> BlockSize
                    let recBuf = Array.zeroCreate<byte> RecordBytes
                    let hdrBuf = Array.zeroCreate<byte> HeaderBytes
                    let s0 = loadSlot session scratch recBuf 0 slotBlocks
                    let s1 = loadSlot session scratch recBuf 1 slotBlocks
                    let chosen =
                        match s0, s1 with
                        | None, None -> None
                        | Some a, None -> Some a
                        | None, Some b -> Some b
                        | Some a, Some b ->
                            if a.Header.Seq >= b.Header.Seq then Some a else Some b
                    match chosen with
                    | None -> Err CorruptCatalog
                    | Some dec ->
                        Ok {
                            Pool = pool
                            Owner = owner
                            Session = session
                            SlotBlocks = slotBlocks
                            MaxEntries = dec.Header.MaxEntries
                            Seq = dec.Header.Seq
                            ActiveSlot = dec.Slot
                            NextCreatedSeq = dec.Header.NextCreatedSeq
                            Entries = dec.Entries
                            Scratch = scratch
                            ZeroBuf = zeroBuf
                            RecBuf = recBuf
                            HdrBuf = hdrBuf
                        }

// ============================================================================
// Public Catalog API
// ============================================================================

/// Open the existing persistent catalog on reserved volume 1L, or create a new
/// double-buffered catalog volume on a freshly formatted pool.
let openOrCreateCatalog (pool: BlockLease.Pool) (maxEntries: int) : CatalogResult<Catalog> =
    if maxEntries < 1 || maxEntries > MaxCatalogEntriesLimit then
        Err (Lease BlockLease.InvalidArg)
    else
        match openExistingCatalog pool with
        | Ok cat -> Ok cat
        | Err CorruptCatalog -> Err CorruptCatalog
        | Err (Lease e) -> Err (Lease e)
        | Err AlreadyExists -> Err AlreadyExists
        | Err InvalidName -> Err InvalidName
        | Err NotFound ->
            let slotBlocks = requiredSlotBlocks maxEntries
            let totalBlocks = 2 * slotBlocks
            match BlockLease.createVolume pool totalBlocks totalBlocks with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok owner ->
                if BlockLease.volumeId owner <> CatalogVolumeId then
                    // Pool was not freshly formatted (volume 1L is missing).
                    BlockLease.deleteVolume owner |> ignore
                    Err CorruptCatalog
                else
                    match BlockLease.delegateSession owner true with
                    | BlockLease.Err e ->
                        BlockLease.deleteVolume owner |> ignore
                        Err (Lease e)
                    | BlockLease.Ok session ->
                        let scratch = Array.zeroCreate<byte> BlockSize
                        let zeroBuf = Array.zeroCreate<byte> BlockSize
                        let recBuf = Array.zeroCreate<byte> RecordBytes
                        let hdrBuf = Array.zeroCreate<byte> HeaderBytes
                        let empty : CatalogEntry[] = [||]
                        match writeSlot session scratch zeroBuf recBuf hdrBuf 0 slotBlocks 1L 1L maxEntries empty with
                        | Err e ->
                            BlockLease.deleteVolume owner |> ignore
                            Err e
                        | Ok () ->
                            Ok {
                                Pool = pool
                                Owner = owner
                                Session = session
                                SlotBlocks = slotBlocks
                                MaxEntries = maxEntries
                                Seq = 1L
                                ActiveSlot = 0
                                NextCreatedSeq = 1L
                                Entries = empty
                                Scratch = scratch
                                ZeroBuf = zeroBuf
                                RecBuf = recBuf
                                HdrBuf = hdrBuf
                            }

/// Format a BlockBackend as a new BlockLease pool and initialize its catalog.
let formatAndOpen (backend: BlockLease.BlockBackend) (maxVolumes: int) : CatalogResult<Catalog> =
    match BlockLease.format backend maxVolumes with
    | BlockLease.Err e -> Err (Lease e)
    | BlockLease.Ok pool ->
        let maxEntries = if maxVolumes > MaxCatalogEntriesLimit then MaxCatalogEntriesLimit else maxVolumes
        openOrCreateCatalog pool maxEntries

/// Mount an existing BlockLease pool and open its catalog without formatting.
let mountAndOpen (backend: BlockLease.BlockBackend) : CatalogResult<Catalog> =
    match BlockLease.mount backend with
    | BlockLease.Err e -> Err (Lease e)
    | BlockLease.Ok pool -> openExistingCatalog pool

/// Provision a new named volume and durably record it in the catalog.
let provisionVolume (cat: Catalog) (name: string) (initialBlocks: int) (maxBlocks: int) : CatalogResult<BlockLease.OwnerGrant> =
    if not (isValidName name) || name = PendingVolumeName then
        Err InvalidName
    elif findEntryIndex cat.Entries name >= 0 then
        Err AlreadyExists
    elif cat.Entries.Length >= cat.MaxEntries then
        Err (Lease BlockLease.PoolFull)
    else
        match BlockLease.createVolume cat.Pool initialBlocks maxBlocks with
        | BlockLease.Err e -> Err (Lease e)
        | BlockLease.Ok owner ->
            let entry = {
                Name = name
                VolumeId = BlockLease.volumeId owner
                CreatedSeq = cat.NextCreatedSeq
                MaxBlocks = maxBlocks
            }
            match commitCatalog cat (appendEntry cat.Entries entry) (cat.NextCreatedSeq + 1L) with
            | Ok () -> Ok owner
            | Err e ->
                // Roll back so no uncataloged volume leaks physical blocks.
                BlockLease.deleteVolume owner |> ignore
                Err e

/// Open an OwnerGrant for an existing named volume.
let openOwner (cat: Catalog) (name: string) : CatalogResult<BlockLease.OwnerGrant> =
    if not (isValidName name) then
        Err InvalidName
    else
        let idx = findEntryIndex cat.Entries name
        if idx < 0 then
            Err NotFound
        else
            match BlockLease.openOwner cat.Pool cat.Entries.[idx].VolumeId with
            | BlockLease.Ok owner -> Ok owner
            | BlockLease.Err e -> Err (Lease e)

/// Uninstall a named volume: revoke all active sessions immediately, remove
/// the catalog entry and commit, then delete the volume so all physical blocks
/// are zeroed and returned to the pool.
let uninstallVolume (cat: Catalog) (name: string) : CatalogResult<unit> =
    if not (isValidName name) then
        Err InvalidName
    else
        let idx = findEntryIndex cat.Entries name
        if idx < 0 then
            Err NotFound
        else
            match BlockLease.openOwner cat.Pool cat.Entries.[idx].VolumeId with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok owner ->
                match BlockLease.revokeSessions owner with
                | BlockLease.Err e -> Err (Lease e)
                | BlockLease.Ok () ->
                    match commitCatalog cat (removeEntryAt cat.Entries idx) cat.NextCreatedSeq with
                    | Err e -> Err e
                    | Ok () ->
                        match BlockLease.deleteVolume owner with
                        | BlockLease.Ok () -> Ok ()
                        | BlockLease.Err e -> Err (Lease e)

/// Return a snapshot copy of all catalog entries.
let listEntries (cat: Catalog) : CatalogEntry[] =
    copyEntries cat.Entries

/// Mount a pool in which the catalog owns every volume. A mismatch could
/// indicate a torn catalog update; never treat it as a free name.
let mountExclusive (backend: BlockLease.BlockBackend) (blocks: int64) (maxVolumes: int) =
    if backend.TotalBlocks <> blocks then Err (Lease BlockLease.InvalidArg)
    else
        match BlockLease.mountExact backend maxVolumes with
        | BlockLease.Err e -> Err (Lease e)
        | BlockLease.Ok pool ->
            match openExistingCatalog pool with
            | Err e -> Err e
            | Ok cat ->
                if cat.MaxEntries = min maxVolumes MaxCatalogEntriesLimit && ownsEveryVolume cat (-1) then Ok cat
                else Err CorruptCatalog

// ============================================================================
// Dedicated catalogs (package store only)
//
// The pool and catalog commit separately, so a crash between the two commits
// can leave a volume without a name or a name without a volume. Here the entry
// PendingVolumeName records the exact volume first, in both catalog slots:
//   provision: pending(id) -> create volume -> name(id)
//   uninstall: name(id) -> pending(id) -> delete volume -> no entry
// A crash leaves at most that one entry, which only recoverDedicated clears.
//
// Callers must be the sole owner of the pool. After a Lease IoError the disk
// may be ahead of memory: stop using the catalog and remount.
// ============================================================================

let private hasDedicatedGeometry (cat: Catalog) (maxVolumes: int) : bool =
    cat.MaxEntries = maxVolumes && BlockLease.hasExactGeometry cat.Pool maxVolumes

// An intent may be recorded only where recoverDedicated could later clear it.
let private checkNoIntent (cat: Catalog) : CatalogResult<unit> =
    if findEntryIndex cat.Entries PendingVolumeName >= 0 then
        Err (Lease BlockLease.PoolFull)
    elif not (hasDedicatedGeometry cat cat.MaxEntries) || not (ownsEveryVolume cat (-1)) then
        Err CorruptCatalog
    else
        Ok ()

/// Crash-safe provisionVolume for a dedicated catalog.
/// Lease PoolFull: no space, or an earlier intent needs recoverDedicated.
/// CorruptCatalog: the catalog does not account for every volume.
let provisionDedicated (cat: Catalog) (name: string) (initialBlocks: int) (maxBlocks: int) : CatalogResult<BlockLease.OwnerGrant> =
    if not (isValidName name) || name = PendingVolumeName then
        Err InvalidName
    elif initialBlocks < 0 || maxBlocks < 1 || initialBlocks > maxBlocks then
        Err (Lease BlockLease.InvalidArg)
    elif findEntryIndex cat.Entries name >= 0 then
        Err AlreadyExists
    else
        match checkNoIntent cat with
        | Err e -> Err e
        | Ok () ->
            let idx = cat.Entries.Length
            // The catalog's own volume also uses one of the pool's slots.
            if idx + 1 >= cat.MaxEntries then
                Err (Lease BlockLease.PoolFull)
            else
                let intent = {
                    Name = PendingVolumeName
                    VolumeId = BlockLease.nextVolumeId cat.Pool
                    CreatedSeq = cat.NextCreatedSeq
                    MaxBlocks = maxBlocks
                }
                match commitBothSlots cat (appendEntry cat.Entries intent) (cat.NextCreatedSeq + 1L) with
                | Err e -> Err e
                | Ok () ->
                    match BlockLease.createVolume cat.Pool initialBlocks maxBlocks with
                    | BlockLease.Err BlockLease.IoError ->
                        // The volume may exist on disk: keep the intent.
                        Err (Lease BlockLease.IoError)
                    | BlockLease.Err e ->
                        // Refused before any write: withdraw the intent.
                        match commitBothSlots cat (removeEntryAt cat.Entries idx) cat.NextCreatedSeq with
                        | Err clearError -> Err clearError
                        | Ok () -> Err (Lease e)
                    | BlockLease.Ok owner ->
                        if BlockLease.volumeId owner <> intent.VolumeId then
                            Err CorruptCatalog
                        else
                            match commitBothSlots cat (renameEntryAt cat.Entries idx name) cat.NextCreatedSeq with
                            | Err e -> Err e
                            | Ok () -> Ok owner

// Delete the intent's volume, if any, then drop the intent. Both slots must
// already hold the intent.
let private finishRemoval (cat: Catalog) (idx: int) (owner: BlockLease.OwnerGrant option) : CatalogResult<unit> =
    let deleted =
        match owner with
        | None -> BlockLease.Ok ()
        | Some grant -> BlockLease.deleteVolume grant
    match deleted with
    | BlockLease.Err e -> Err (Lease e)
    | BlockLease.Ok () -> commitBothSlots cat (removeEntryAt cat.Entries idx) cat.NextCreatedSeq

/// Crash-safe uninstallVolume for a dedicated catalog. Errors are as for
/// provisionDedicated, plus NotFound.
let uninstallDedicated (cat: Catalog) (name: string) : CatalogResult<unit> =
    if not (isValidName name) || name = PendingVolumeName then
        Err InvalidName
    else
        let idx = findEntryIndex cat.Entries name
        if idx < 0 then
            Err NotFound
        else
            match checkNoIntent cat with
            | Err e -> Err e
            | Ok () ->
                match BlockLease.openOwner cat.Pool cat.Entries.[idx].VolumeId with
                | BlockLease.Err e -> Err (Lease e)
                | BlockLease.Ok owner ->
                    match BlockLease.revokeSessions owner with
                    | BlockLease.Err e -> Err (Lease e)
                    | BlockLease.Ok () ->
                        match commitBothSlots cat (renameEntryAt cat.Entries idx PendingVolumeName) cat.NextCreatedSeq with
                        | Err e -> Err e
                        | Ok () -> finishRemoval cat idx (Some owner)

/// Finish an interrupted dedicated operation by removing the one volume named
/// by the pending intent, and bring both catalog slots up to date. Call only
/// during GC, once the caller knows that no required package is missing and has
/// fenced both package index slots. CorruptCatalog means the layout is not
/// exactly the catalog plus the intent; nothing is written or deleted.
let recoverDedicated (cat: Catalog) (maxVolumes: int) : CatalogResult<unit> =
    if maxVolumes < 1 then
        Err (Lease BlockLease.InvalidArg)
    elif not (hasDedicatedGeometry cat maxVolumes) then
        Err CorruptCatalog
    else
        let idx = findEntryIndex cat.Entries PendingVolumeName
        if idx < 0 then
            // The other slot may still hold a completed operation's intent.
            if ownsEveryVolume cat (-1) then commitCatalog cat cat.Entries cat.NextCreatedSeq
            else Err CorruptCatalog
        else
            let intent = cat.Entries.[idx]
            let owner =
                match BlockLease.openOwner cat.Pool intent.VolumeId with
                | BlockLease.Ok grant -> Some grant
                | BlockLease.Err _ -> None
            let valid =
                match owner with
                | Some grant ->
                    match BlockLease.maxBlocks grant with
                    | BlockLease.Ok quota -> quota = intent.MaxBlocks && ownsEveryVolume cat (-1)
                    | BlockLease.Err _ -> false
                | None ->
                    // Not created yet, or already deleted.
                    intent.VolumeId <= BlockLease.nextVolumeId cat.Pool && ownsEveryVolume cat idx
            if not valid then
                Err CorruptCatalog
            else
                // The other slot may still map a package name to this volume.
                match commitCatalog cat cat.Entries cat.NextCreatedSeq with
                | Err e -> Err e
                | Ok () -> finishRemoval cat idx owner
