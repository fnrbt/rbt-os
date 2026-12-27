module DiskPart

// ============================================================================
// Pure-F# GPT + Protective MBR + FAT32 formatter & file writer (os/disk_part.fs).
//
// Strictly layered on BlockCap.BlockCap (readBlocks, writeBlocks, flush, info)
// with zero raw bdev coupling and zero global mutable state.
//
// Features:
//   - IEEE 802.3 CRC32 (bitwise, zero global state)
//   - Protective MBR (LBA 0) + primary GPT (LBA 1, 2..33) + backup GPT
//   - Standard type GUIDs: EfiSystem, BasicData, LinuxFs, RbtOsRoot
//   - Operations: parseDisk, validateGpt, initGpt, createPartition (1 MiB
//     aligned, bounds + overlap checked), deletePartition, freeExtents,
//     findFreeRun
//   - Pure-F# FAT32 formatter (BPB, FSInfo at LBA 1 & 7, backup boot sector
//     at LBA 6, FAT1 + FAT2, root directory cluster, >= 65,525 clusters)
//   - Pure-F# FAT32 file writer supporting nested paths, 8.3 short names,
//     and VFAT LFN entries (checksummed, collision-free), plus fat32ReadFile.
//
// Pure F# subset compatible with rbt-compiler; compiles under dotnet fsi with
// -d:HOST_TEST for host unit verification.
// ============================================================================

[<Literal>]
let SectorSize = 512

[<Literal>]
let SectorsPerMiB = 2048L

[<Literal>]
let GptEntryCount = 128

[<Literal>]
let GptEntrySize = 128

[<Literal>]
let GptArraySectors = 32

[<Literal>]
let GptHeaderSize = 92

[<Literal>]
let GptMinSectors = 68L

[<Literal>]
let GptFirstUsable = 34L

[<Literal>]
let Fat32ReservedSectors = 32

[<Literal>]
let Fat32MinClusters = 65525

type PartError =
    | BlockErr of BlockCap.BlockError
    | InvalidArg
    | BadSignature
    | BadHeaderCrc
    | BadEntryCrc
    | BackupMismatch
    | DiskTooSmall
    | OutOfBounds
    | Overlap
    | TableFull
    | NotFound
    | NoSpace
    | FsError of string

type PartResult<'T> =
    | Ok of 'T
    | Err of PartError

type PartType =
    | EfiSystem
    | BasicData
    | LinuxFs
    | RbtOsRoot
    | UnknownType of byte[]

type GptPartition = {
    Index: int
    Type: PartType
    TypeGuid: byte[]
    UniqueGuid: byte[]
    FirstLba: int64
    LastLba: int64
    Attributes: uint64
    Name: string
}

type Extent = {
    FirstLba: int64
    LastLba: int64
}

type DiskTable = {
    TotalSectors: int64
    SectorSize: int
    HasProtectiveMbr: bool
    PrimaryValid: bool
    BackupValid: bool
    DiskGuid: byte[]
    FirstUsableLba: int64
    LastUsableLba: int64
    Partitions: GptPartition[]
    UsedBackup: bool
}

// ============================================================================
// Pure byte/integer/string helpers (zero ambient globals)
// ============================================================================

let private rdU16 (buf: byte[]) (off: int) : int =
    int buf.[off] ||| (int buf.[off + 1] <<< 8)

let private wrU16 (buf: byte[]) (off: int) (v: int) =
    buf.[off]     <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)

let private rdU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private wrU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private rdU64 (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (rdU32 buf off)
    let hi = uint64 (rdU32 buf (off + 4))
    lo ||| (hi <<< 32)

let private rdI64 (buf: byte[]) (off: int) : int64 =
    int64 (rdU64 buf off)

let private wrU64 (buf: byte[]) (off: int) (v: uint64) =
    wrU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 buf (off + 4) (uint32 (v >>> 32))

let private wrI64 (buf: byte[]) (off: int) (v: int64) =
    wrU64 buf off (uint64 v)

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private zeroBytes (dst: byte[]) (dstOff: int) (len: int) =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- 0uy
        i <- i + 1

let private bytesEq (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while i < len && ok do
        if a.[aOff + i] <> b.[bOff + i] then ok <- false
        i <- i + 1
    ok

let private isAllZero (buf: byte[]) (off: int) (len: int) : bool =
    let mutable ok = true
    let mutable i = 0
    while i < len && ok do
        if buf.[off + i] <> 0uy then ok <- false
        i <- i + 1
    ok

let private wrAscii (buf: byte[]) (off: int) (s: string) (maxLen: int) =
    let n = if s.Length < maxLen then s.Length else maxLen
    let mutable i = 0
    while i < n do
        buf.[off + i] <- byte (int s.[i] &&& 0x7F)
        i <- i + 1

let private toUpperChar (c: char) : char =
    let n = int c
    if n >= 97 && n <= 122 then char (n - 32) else c

let private toLowerChar (c: char) : char =
    let n = int c
    if n >= 65 && n <= 90 then char (n + 32) else c

let private toUpperAscii (s: string) : string =
    let mutable out = ""
    let mutable i = 0
    while i < s.Length do
        out <- out + string (toUpperChar s.[i])
        i <- i + 1
    out

let private asciiEqIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while i < a.Length && ok do
            if toUpperChar a.[i] <> toUpperChar b.[i] then ok <- false
            i <- i + 1
        ok

let private intToDec (v: int) : string =
    if v = 0 then "0"
    else
        let digits = "0123456789"
        let neg = v < 0
        let mutable n = if neg then -v else v
        let buf = Array.zeroCreate<char> 16
        let mutable pos = 0
        while n > 0 do
            buf.[pos] <- digits.[n % 10]
            pos <- pos + 1
            n <- n / 10
        let mutable out = if neg then "-" else ""
        let mutable i = pos - 1
        while i >= 0 do
            out <- out + string buf.[i]
            i <- i - 1
        out

// ============================================================================
// IEEE 802.3 CRC32 (reflected polynomial 0xEDB88320, bitwise, zero globals)
// ============================================================================

let crc32Update (crc0: uint32) (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable crc = crc0
    let mutable i = 0
    while i < len do
        crc <- crc ^^^ uint32 buf.[off + i]
        let mutable b = 0
        while b < 8 do
            if (crc &&& 1u) <> 0u then
                crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else
                crc <- crc >>> 1
            b <- b + 1
        i <- i + 1
    crc

let crc32 (buf: byte[]) (off: int) (len: int) : uint32 =
    crc32Update 0xFFFFFFFFu buf off len ^^^ 0xFFFFFFFFu

// ============================================================================
// Deterministic RFC 4122 v4 GUID generator (no ambient RNG needed)
// ============================================================================

let private splitmix64 (x0: uint64) : uint64 =
    let mutable z = x0 + 0x9E3779B97F4A7C15UL
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z ^^^ (z >>> 31)

let private makeGuidV4 (seed1: uint64) (seed2: uint64) : byte[] =
    let a = splitmix64 (seed1 ^^^ 0x5242544F53475054UL)
    let b = splitmix64 (seed2 ^^^ a)
    let g = Array.zeroCreate<byte> 16
    wrU64 g 0 a
    wrU64 g 8 b
    // Set RFC 4122 version 4 (high nibble of time_hi_and_version at byte 7 LE)
    g.[7] <- (g.[7] &&& 0x0Fuy) ||| 0x40uy
    // Set variant 10xx at byte 8
    g.[8] <- (g.[8] &&& 0x3Fuy) ||| 0x80uy
    g

// ============================================================================
// Standard GPT Type GUIDs (on-disk mixed-endian byte layout)
// ============================================================================

// C12A7328-F81F-11D2-BA4B-00A0C93EC93B
let efiSystemGuid () : byte[] =
    [| 0x28uy; 0x73uy; 0x2Auy; 0xC1uy; 0x1Fuy; 0xF8uy; 0xD2uy; 0x11uy
       0xBAuy; 0x4Buy; 0x00uy; 0xA0uy; 0xC9uy; 0x3Euy; 0xC9uy; 0x3Buy |]

// EBD0A0A2-B9E5-4433-87C0-68B6B72699C7
let basicDataGuid () : byte[] =
    [| 0xA2uy; 0xA0uy; 0xD0uy; 0xEBuy; 0xE5uy; 0xB9uy; 0x33uy; 0x44uy
       0x87uy; 0xC0uy; 0x68uy; 0xB6uy; 0xB7uy; 0x26uy; 0x99uy; 0xC7uy |]

// 0FC63DAF-8483-4772-8E79-3D69D8477DE4
let linuxFsGuid () : byte[] =
    [| 0xAFuy; 0x3Duy; 0xC6uy; 0x0Fuy; 0x83uy; 0x84uy; 0x72uy; 0x47uy
       0x8Euy; 0x79uy; 0x3Duy; 0x69uy; 0xD8uy; 0x47uy; 0x7Duy; 0xE4uy |]

// 5242544F-5300-4000-8000-524254524F4F (RBTOS root volume GUID)
let rbtOsRootGuid () : byte[] =
    [| 0x4Fuy; 0x54uy; 0x42uy; 0x52uy; 0x00uy; 0x53uy; 0x00uy; 0x40uy
       0x80uy; 0x00uy; 0x52uy; 0x42uy; 0x54uy; 0x52uy; 0x4Fuy; 0x4Fuy |]

let typeToGuid (t: PartType) : byte[] =
    match t with
    | EfiSystem -> efiSystemGuid ()
    | BasicData -> basicDataGuid ()
    | LinuxFs -> linuxFsGuid ()
    | RbtOsRoot -> rbtOsRootGuid ()
    | UnknownType g ->
        let out = Array.zeroCreate<byte> 16
        let n = if g.Length < 16 then g.Length else 16
        copyBytes g 0 out 0 n
        out

let guidToType (g: byte[]) (off: int) : PartType =
    if bytesEq g off (efiSystemGuid ()) 0 16 then EfiSystem
    elif bytesEq g off (basicDataGuid ()) 0 16 then BasicData
    elif bytesEq g off (linuxFsGuid ()) 0 16 then LinuxFs
    elif bytesEq g off (rbtOsRootGuid ()) 0 16 then RbtOsRoot
    else
        let copy = Array.zeroCreate<byte> 16
        copyBytes g off copy 0 16
        UnknownType copy

let partTypeName (t: PartType) : string =
    match t with
    | EfiSystem -> "EFI"
    | BasicData -> "BasicData"
    | LinuxFs -> "Linux"
    | RbtOsRoot -> "RbtOsRoot"
    | UnknownType _ -> "Other"

let parsePartType (s: string) : PartType option =
    let u = toUpperAscii s
    if u = "EFI" || u = "ESP" || u = "EFISYSTEM" then Some EfiSystem
    elif u = "DATA" || u = "BASIC" || u = "BASICDATA" then Some BasicData
    elif u = "LINUX" || u = "LINUXFS" then Some LinuxFs
    elif u = "ROOT" || u = "RBTOS" || u = "RBTOSROOT" then Some RbtOsRoot
    else None

// ============================================================================
// UTF-16LE GPT partition name encoding / decoding (max 36 chars = 72 bytes)
// ============================================================================

let private encodeUtf16LE (name: string) (dst: byte[]) (dstOff: int) (maxChars: int) =
    zeroBytes dst dstOff (maxChars * 2)
    let n = if name.Length < maxChars then name.Length else maxChars
    let mutable i = 0
    while i < n do
        let code = int name.[i] &&& 0xFFFF
        wrU16 dst (dstOff + i * 2) code
        i <- i + 1

let private decodeUtf16LE (src: byte[]) (srcOff: int) (maxChars: int) : string =
    let mutable out = ""
    let mutable i = 0
    let mutable done_ = false
    while i < maxChars && not done_ do
        let code = rdU16 src (srcOff + i * 2)
        if code = 0 then
            done_ <- true
        else
            out <- out + string (if code < 128 then char code else '?')
            i <- i + 1
    out

// ============================================================================
// 512-byte logical sector I/O strictly over BlockCap.BlockCap
// ============================================================================

let private sectorGeometry (cap: BlockCap.BlockCap) : PartResult<struct (int64 * int)> =
    match BlockCap.info cap with
    | BlockCap.Err e -> Err (BlockErr e)
    | BlockCap.Ok (struct (totalBlocks, bs, _)) ->
        if bs < SectorSize || (bs % SectorSize) <> 0 then
            Err InvalidArg
        else
            let spb = int64 (bs / SectorSize)
            Ok (struct (totalBlocks * spb, bs))

let readSectors (cap: BlockCap.BlockCap) (lba: int64) (count: int) (dst: byte[]) (dstOff: int) : PartResult<unit> =
    if count < 0 || lba < 0L || dstOff < 0 || dstOff + count * SectorSize > dst.Length then
        Err InvalidArg
    elif count = 0 then Ok ()
    else
        match sectorGeometry cap with
        | Err e -> Err e
        | Ok (struct (totalSec, bs)) ->
            if lba > totalSec || int64 count > totalSec - lba then
                Err OutOfBounds
            elif bs = SectorSize then
                match BlockCap.readBlocks cap lba count dst dstOff with
                | BlockCap.Ok () -> Ok ()
                | BlockCap.Err e -> Err (BlockErr e)
            else
                let spb = int64 (bs / SectorSize)
                let blkBuf = Array.zeroCreate<byte> bs
                let mutable i = 0
                let mutable cachedBlk = -1L
                let mutable err : PartError option = None
                while i < count && err.IsNone do
                    let cur = lba + int64 i
                    let blk = cur / spb
                    let off = int (cur - blk * spb) * SectorSize
                    if blk <> cachedBlk then
                        match BlockCap.readBlocks cap blk 1 blkBuf 0 with
                        | BlockCap.Ok () -> cachedBlk <- blk
                        | BlockCap.Err e -> err <- Some (BlockErr e)
                    if err.IsNone then
                        copyBytes blkBuf off dst (dstOff + i * SectorSize) SectorSize
                    i <- i + 1
                match err with
                | None -> Ok ()
                | Some e -> Err e

let writeSectors (cap: BlockCap.BlockCap) (lba: int64) (count: int) (src: byte[]) (srcOff: int) : PartResult<unit> =
    if count < 0 || lba < 0L || srcOff < 0 || srcOff + count * SectorSize > src.Length then
        Err InvalidArg
    elif count = 0 then Ok ()
    else
        match sectorGeometry cap with
        | Err e -> Err e
        | Ok (struct (totalSec, bs)) ->
            if lba > totalSec || int64 count > totalSec - lba then
                Err OutOfBounds
            elif bs = SectorSize then
                match BlockCap.writeBlocks cap lba count src srcOff with
                | BlockCap.Ok () -> Ok ()
                | BlockCap.Err e -> Err (BlockErr e)
            else
                let spb = int64 (bs / SectorSize)
                let blkBuf = Array.zeroCreate<byte> bs
                let mutable done_ = 0
                let mutable err : PartError option = None
                while done_ < count && err.IsNone do
                    let cur = lba + int64 done_
                    let blk = cur / spb
                    let secInBlk = int (cur - blk * spb)
                    let take =
                        let room = int spb - secInBlk
                        let rem = count - done_
                        if rem < room then rem else room
                    if take < int spb then
                        match BlockCap.readBlocks cap blk 1 blkBuf 0 with
                        | BlockCap.Ok () -> ()
                        | BlockCap.Err e -> err <- Some (BlockErr e)
                    if err.IsNone then
                        copyBytes src (srcOff + done_ * SectorSize) blkBuf (secInBlk * SectorSize) (take * SectorSize)
                        match BlockCap.writeBlocks cap blk 1 blkBuf 0 with
                        | BlockCap.Ok () -> ()
                        | BlockCap.Err e -> err <- Some (BlockErr e)
                    done_ <- done_ + take
                match err with
                | None -> Ok ()
                | Some e -> Err e

let private flushIfAllowed (cap: BlockCap.BlockCap) : PartResult<unit> =
    match BlockCap.info cap with
    | BlockCap.Err e -> Err (BlockErr e)
    | BlockCap.Ok (struct (_, _, mask)) ->
        if (mask &&& BlockCap.RightFlush) <> 0 then
            match BlockCap.flush cap with
            | BlockCap.Ok () -> Ok ()
            | BlockCap.Err e -> Err (BlockErr e)
        else Ok ()

// ============================================================================
// Protective MBR & GPT header/entry serialization
// ============================================================================

let private buildProtectiveMbr (totalSectors: int64) : byte[] =
    let mbr = Array.zeroCreate<byte> SectorSize
    // Entry 0 at 446
    mbr.[446] <- 0x00uy
    mbr.[447] <- 0x00uy
    mbr.[448] <- 0x02uy
    mbr.[449] <- 0x00uy
    mbr.[450] <- 0xEEuy
    mbr.[451] <- 0xFFuy
    mbr.[452] <- 0xFFuy
    mbr.[453] <- 0xFFuy
    wrU32 mbr 454 1u
    let span =
        if totalSectors - 1L > 0xFFFFFFFFL then 0xFFFFFFFFu
        else uint32 (totalSectors - 1L)
    wrU32 mbr 458 span
    mbr.[510] <- 0x55uy
    mbr.[511] <- 0xAAuy
    mbr

let private isProtectiveMbr (mbr: byte[]) : bool =
    if mbr.[510] <> 0x55uy || mbr.[511] <> 0xAAuy then false
    else
        let mutable found = false
        let mutable i = 0
        while i < 4 do
            let off = 446 + i * 16
            if mbr.[off + 4] = 0xEEuy && rdU32 mbr (off + 8) = 1u && rdU32 mbr (off + 12) > 0u then
                found <- true
            i <- i + 1
        found

let private buildGptHeader
    (myLba: int64)
    (altLba: int64)
    (firstUsable: int64)
    (lastUsable: int64)
    (diskGuid: byte[])
    (entryLba: int64)
    (entryCrc: uint32)
    : byte[] =
    let h = Array.zeroCreate<byte> SectorSize
    // "EFI PART"
    h.[0] <- 0x45uy; h.[1] <- 0x46uy; h.[2] <- 0x49uy; h.[3] <- 0x20uy
    h.[4] <- 0x50uy; h.[5] <- 0x41uy; h.[6] <- 0x52uy; h.[7] <- 0x54uy
    wrU32 h 8 0x00010000u
    wrU32 h 12 (uint32 GptHeaderSize)
    wrU32 h 16 0u
    wrU32 h 20 0u
    wrI64 h 24 myLba
    wrI64 h 32 altLba
    wrI64 h 40 firstUsable
    wrI64 h 48 lastUsable
    copyBytes diskGuid 0 h 56 16
    wrI64 h 72 entryLba
    wrU32 h 80 (uint32 GptEntryCount)
    wrU32 h 84 (uint32 GptEntrySize)
    wrU32 h 88 entryCrc
    let hc = crc32 h 0 GptHeaderSize
    wrU32 h 16 hc
    h

type private ParsedHeader = {
    MyLba: int64
    AltLba: int64
    FirstUsable: int64
    LastUsable: int64
    DiskGuid: byte[]
    EntryLba: int64
    EntryCount: int
    EntrySize: int
    EntryCrc: uint32
}

let private checkGptHeader (h: byte[]) (expectedMyLba: int64) : PartResult<ParsedHeader> =
    if h.[0] <> 0x45uy || h.[1] <> 0x46uy || h.[2] <> 0x49uy || h.[3] <> 0x20uy
       || h.[4] <> 0x50uy || h.[5] <> 0x41uy || h.[6] <> 0x52uy || h.[7] <> 0x54uy then
        Err BadSignature
    else
        let hsz = int (rdU32 h 12)
        if hsz < GptHeaderSize || hsz > SectorSize then
            Err BadHeaderCrc
        else
            let want = rdU32 h 16
            let tmp = Array.zeroCreate<byte> hsz
            copyBytes h 0 tmp 0 hsz
            wrU32 tmp 16 0u
            let got = crc32 tmp 0 hsz
            if got <> want then
                Err BadHeaderCrc
            else
                let myLba = rdI64 h 24
                let nEnt = int (rdU32 h 80)
                let entSz = int (rdU32 h 84)
                if myLba <> expectedMyLba then
                    Err BackupMismatch
                elif nEnt <= 0 || nEnt > 1024 || entSz < GptEntrySize || (entSz % 8) <> 0 then
                    Err InvalidArg
                else
                    let dg = Array.zeroCreate<byte> 16
                    copyBytes h 56 dg 0 16
                    Ok {
                        MyLba = myLba
                        AltLba = rdI64 h 32
                        FirstUsable = rdI64 h 40
                        LastUsable = rdI64 h 48
                        DiskGuid = dg
                        EntryLba = rdI64 h 72
                        EntryCount = nEnt
                        EntrySize = entSz
                        EntryCrc = rdU32 h 88
                    }

let private readAndVerifyEntries (cap: BlockCap.BlockCap) (hdr: ParsedHeader) (totalSec: int64) : PartResult<byte[]> =
    let totalBytes = hdr.EntryCount * hdr.EntrySize
    let sectors = (totalBytes + SectorSize - 1) / SectorSize
    if hdr.EntryLba < 0L || hdr.EntryLba > totalSec || int64 sectors > totalSec - hdr.EntryLba then
        Err OutOfBounds
    else
        let buf = Array.zeroCreate<byte> (sectors * SectorSize)
        match readSectors cap hdr.EntryLba sectors buf 0 with
        | Err e -> Err e
        | Ok () ->
            let got = crc32 buf 0 totalBytes
            if got <> hdr.EntryCrc then Err BadEntryCrc
            else Ok buf

let private decodePartitions (arr: byte[]) (entryCount: int) (entrySize: int) : GptPartition[] =
    let items = ResizeArray<GptPartition>()
    let mutable i = 0
    while i < entryCount do
        let off = i * entrySize
        if not (isAllZero arr off 16) then
            let tg = Array.zeroCreate<byte> 16
            let ug = Array.zeroCreate<byte> 16
            copyBytes arr off tg 0 16
            copyBytes arr (off + 16) ug 0 16
            let first = rdI64 arr (off + 32)
            let last = rdI64 arr (off + 40)
            let attrs = rdU64 arr (off + 48)
            let name = decodeUtf16LE arr (off + 56) 36
            items.Add {
                Index = i
                Type = guidToType tg 0
                TypeGuid = tg
                UniqueGuid = ug
                FirstLba = first
                LastLba = last
                Attributes = attrs
                Name = name
            }
        i <- i + 1
    items.ToArray()

let private writeGptBoth
    (cap: BlockCap.BlockCap)
    (totalSec: int64)
    (diskGuid: byte[])
    (entryBuf: byte[])
    : PartResult<unit> =
    let firstUsable = GptFirstUsable
    let backupArrLba = totalSec - 1L - int64 GptArraySectors
    let lastUsable = backupArrLba - 1L
    let backupHdrLba = totalSec - 1L
    let entCrc = crc32 entryBuf 0 (GptEntryCount * GptEntrySize)
    let priHdr = buildGptHeader 1L backupHdrLba firstUsable lastUsable diskGuid 2L entCrc
    let bakHdr = buildGptHeader backupHdrLba 1L firstUsable lastUsable diskGuid backupArrLba entCrc
    match writeSectors cap 2L GptArraySectors entryBuf 0 with
    | Err e -> Err e
    | Ok () ->
        match writeSectors cap backupArrLba GptArraySectors entryBuf 0 with
        | Err e -> Err e
        | Ok () ->
            match writeSectors cap 1L 1 priHdr 0 with
            | Err e -> Err e
            | Ok () ->
                match writeSectors cap backupHdrLba 1 bakHdr 0 with
                | Err e -> Err e
                | Ok () -> flushIfAllowed cap

// ============================================================================
// Public GPT API
// ============================================================================

/// Parse GPT disk table, validating both primary and backup headers/arrays.
/// Falls back to the backup GPT when the primary is corrupt (sets UsedBackup=true).
/// Returns Err if neither header + entry array is valid.
let parseDisk (cap: BlockCap.BlockCap) : PartResult<DiskTable> =
    match sectorGeometry cap with
    | Err e -> Err e
    | Ok (struct (totalSec, _)) ->
        if totalSec < GptMinSectors then Err DiskTooSmall
        else
            let mbr = Array.zeroCreate<byte> SectorSize
            match readSectors cap 0L 1 mbr 0 with
            | Err e -> Err e
            | Ok () ->
                let hasProt = isProtectiveMbr mbr
                let priBuf = Array.zeroCreate<byte> SectorSize
                let bakBuf = Array.zeroCreate<byte> SectorSize
                match readSectors cap 1L 1 priBuf 0, readSectors cap (totalSec - 1L) 1 bakBuf 0 with
                | Err e, _ -> Err e
                | _, Err e -> Err e
                | Ok (), Ok () ->
                    let priRes =
                        match checkGptHeader priBuf 1L with
                        | Err e -> Err e
                        | Ok hdr ->
                            match readAndVerifyEntries cap hdr totalSec with
                            | Err e -> Err e
                            | Ok arr -> Ok (hdr, arr)
                    let bakRes =
                        match checkGptHeader bakBuf (totalSec - 1L) with
                        | Err e -> Err e
                        | Ok hdr ->
                            match readAndVerifyEntries cap hdr totalSec with
                            | Err e -> Err e
                            | Ok arr -> Ok (hdr, arr)
                    match priRes, bakRes with
                    | Ok (ph, pa), Ok (_, _) ->
                        Ok {
                            TotalSectors = totalSec
                            SectorSize = SectorSize
                            HasProtectiveMbr = hasProt
                            PrimaryValid = true
                            BackupValid = true
                            DiskGuid = ph.DiskGuid
                            FirstUsableLba = ph.FirstUsable
                            LastUsableLba = ph.LastUsable
                            Partitions = decodePartitions pa ph.EntryCount ph.EntrySize
                            UsedBackup = false
                        }
                    | Ok (ph, pa), Err _ ->
                        Ok {
                            TotalSectors = totalSec
                            SectorSize = SectorSize
                            HasProtectiveMbr = hasProt
                            PrimaryValid = true
                            BackupValid = false
                            DiskGuid = ph.DiskGuid
                            FirstUsableLba = ph.FirstUsable
                            LastUsableLba = ph.LastUsable
                            Partitions = decodePartitions pa ph.EntryCount ph.EntrySize
                            UsedBackup = false
                        }
                    | Err _, Ok (bh, ba) ->
                        Ok {
                            TotalSectors = totalSec
                            SectorSize = SectorSize
                            HasProtectiveMbr = hasProt
                            PrimaryValid = false
                            BackupValid = true
                            DiskGuid = bh.DiskGuid
                            FirstUsableLba = bh.FirstUsable
                            LastUsableLba = bh.LastUsable
                            Partitions = decodePartitions ba bh.EntryCount bh.EntrySize
                            UsedBackup = true
                        }
                    | Err e, Err _ -> Err e

/// Strictly validate that primary AND backup GPT headers/arrays are both valid
/// and agree on DiskGUID, usable range, and entry array CRC.
let validateGpt (cap: BlockCap.BlockCap) : PartResult<DiskTable> =
    match sectorGeometry cap with
    | Err e -> Err e
    | Ok (struct (totalSec, _)) ->
        if totalSec < GptMinSectors then Err DiskTooSmall
        else
            let mbr = Array.zeroCreate<byte> SectorSize
            let priBuf = Array.zeroCreate<byte> SectorSize
            let bakBuf = Array.zeroCreate<byte> SectorSize
            match readSectors cap 0L 1 mbr 0, readSectors cap 1L 1 priBuf 0, readSectors cap (totalSec - 1L) 1 bakBuf 0 with
            | Err e, _, _ -> Err e
            | _, Err e, _ -> Err e
            | _, _, Err e -> Err e
            | Ok (), Ok (), Ok () ->
                match checkGptHeader priBuf 1L with
                | Err e -> Err e
                | Ok ph ->
                    match readAndVerifyEntries cap ph totalSec with
                    | Err e -> Err e
                    | Ok pa ->
                        match checkGptHeader bakBuf (totalSec - 1L) with
                        | Err e -> Err e
                        | Ok bh ->
                            match readAndVerifyEntries cap bh totalSec with
                            | Err e -> Err e
                            | Ok _ ->
                                if ph.EntryCrc <> bh.EntryCrc
                                   || not (bytesEq ph.DiskGuid 0 bh.DiskGuid 0 16)
                                   || ph.FirstUsable <> bh.FirstUsable
                                   || ph.LastUsable <> bh.LastUsable then
                                    Err BackupMismatch
                                else
                                    Ok {
                                        TotalSectors = totalSec
                                        SectorSize = SectorSize
                                        HasProtectiveMbr = isProtectiveMbr mbr
                                        PrimaryValid = true
                                        BackupValid = true
                                        DiskGuid = ph.DiskGuid
                                        FirstUsableLba = ph.FirstUsable
                                        LastUsableLba = ph.LastUsable
                                        Partitions = decodePartitions pa ph.EntryCount ph.EntrySize
                                        UsedBackup = false
                                    }

/// Initialize a blank disk with a protective MBR + empty primary & backup GPT.
let initGpt (cap: BlockCap.BlockCap) : PartResult<DiskTable> =
    match sectorGeometry cap with
    | Err e -> Err e
    | Ok (struct (totalSec, _)) ->
        if totalSec < GptMinSectors then Err DiskTooSmall
        else
            let mbr = buildProtectiveMbr totalSec
            let diskGuid = makeGuidV4 (uint64 totalSec) 0xD15C6954UL
            let entryBuf = Array.zeroCreate<byte> (GptArraySectors * SectorSize)
            match writeSectors cap 0L 1 mbr 0 with
            | Err e -> Err e
            | Ok () ->
                match writeGptBoth cap totalSec diskGuid entryBuf with
                | Err e -> Err e
                | Ok () ->
                    let lastUsable = totalSec - 1L - int64 GptArraySectors - 1L
                    Ok {
                        TotalSectors = totalSec
                        SectorSize = SectorSize
                        HasProtectiveMbr = true
                        PrimaryValid = true
                        BackupValid = true
                        DiskGuid = diskGuid
                        FirstUsableLba = GptFirstUsable
                        LastUsableLba = lastUsable
                        Partitions = [||]
                        UsedBackup = false
                    }

let private sortByStart (parts: GptPartition[]) : GptPartition[] =
    let out = Array.copy parts
    let mutable i = 1
    while i < out.Length do
        let key = out.[i]
        let mutable j = i - 1
        while j >= 0 && out.[j].FirstLba > key.FirstLba do
            out.[j + 1] <- out.[j]
            j <- j - 1
        out.[j + 1] <- key
        i <- i + 1
    out

/// Compute all free LBA extents between FirstUsableLba and LastUsableLba.
let freeExtents (table: DiskTable) : Extent[] =
    let sorted = sortByStart table.Partitions
    let out = ResizeArray<Extent>()
    let mutable cur = table.FirstUsableLba
    let mutable i = 0
    while i < sorted.Length do
        let p = sorted.[i]
        if p.FirstLba > cur then
            let stop = if p.FirstLba - 1L < table.LastUsableLba then p.FirstLba - 1L else table.LastUsableLba
            if stop >= cur then
                out.Add { FirstLba = cur; LastLba = stop }
        if p.LastLba + 1L > cur then
            cur <- p.LastLba + 1L
        i <- i + 1
    if cur <= table.LastUsableLba then
        out.Add { FirstLba = cur; LastLba = table.LastUsableLba }
    out.ToArray()

/// Find the first free extent that fits `minSectors` aligned to `alignSectors`.
let findFreeRun (table: DiskTable) (minSectors: int64) (alignSectors: int64) : Extent option =
    if minSectors <= 0L then None
    else
        let align = if alignSectors <= 0L then 1L else alignSectors
        let extents = freeExtents table
        let mutable found : Extent option = None
        let mutable i = 0
        while i < extents.Length && found.IsNone do
            let e = extents.[i]
            let rem = e.FirstLba % align
            let alignedStart = if rem = 0L then e.FirstLba else e.FirstLba + (align - rem)
            let needEnd = alignedStart + minSectors - 1L
            if alignedStart >= e.FirstLba && needEnd <= e.LastLba then
                found <- Some { FirstLba = alignedStart; LastLba = needEnd }
            i <- i + 1
        found

/// Create a 1 MiB-aligned GPT partition.
/// Pass `startMiB <= 0L` to auto-place in the first aligned free run.
/// Rejects out-of-bounds, overlapping, or full-table requests.
let createPartition
    (cap: BlockCap.BlockCap)
    (startMiB: int64)
    (sizeMiB: int64)
    (partType: PartType)
    (name: string)
    : PartResult<int> =
    if sizeMiB <= 0L then Err InvalidArg
    else
        match parseDisk cap with
        | Err e -> Err e
        | Ok table ->
            let sizeSectors = sizeMiB * SectorsPerMiB
            let rangeOpt =
                if startMiB <= 0L then
                    match findFreeRun table sizeSectors SectorsPerMiB with
                    | Some ext -> Ok (ext.FirstLba, ext.LastLba)
                    | None -> Err NoSpace
                else
                    let first = startMiB * SectorsPerMiB
                    let last = first + sizeSectors - 1L
                    if first < table.FirstUsableLba || last > table.LastUsableLba then
                        Err OutOfBounds
                    else
                        Ok (first, last)
            match rangeOpt with
            | Err e -> Err e
            | Ok (firstLba, lastLba) ->
                let mutable overlaps = false
                let mutable i = 0
                while i < table.Partitions.Length && not overlaps do
                    let p = table.Partitions.[i]
                    if not (lastLba < p.FirstLba || firstLba > p.LastLba) then
                        overlaps <- true
                    i <- i + 1
                if overlaps then Err Overlap
                else
                    let used = Array.zeroCreate<bool> GptEntryCount
                    let mutable pi = 0
                    while pi < table.Partitions.Length do
                        let idx = table.Partitions.[pi].Index
                        if idx >= 0 && idx < GptEntryCount then used.[idx] <- true
                        pi <- pi + 1
                    let mutable slot = -1
                    let mutable si = 0
                    while si < GptEntryCount && slot < 0 do
                        if not used.[si] then slot <- si
                        si <- si + 1
                    if slot < 0 then Err TableFull
                    else
                        let entryBuf = Array.zeroCreate<byte> (GptArraySectors * SectorSize)
                        let srcLba = if table.UsedBackup then table.TotalSectors - 1L - int64 GptArraySectors else 2L
                        match readSectors cap srcLba GptArraySectors entryBuf 0 with
                        | Err e -> Err e
                        | Ok () ->
                            let off = slot * GptEntrySize
                            zeroBytes entryBuf off GptEntrySize
                            let tg = typeToGuid partType
                            let ug = makeGuidV4 (uint64 table.TotalSectors + uint64 slot * 0x10001UL) (uint64 firstLba ^^^ uint64 lastLba)
                            copyBytes tg 0 entryBuf off 16
                            copyBytes ug 0 entryBuf (off + 16) 16
                            wrI64 entryBuf (off + 32) firstLba
                            wrI64 entryBuf (off + 40) lastLba
                            wrU64 entryBuf (off + 48) 0UL
                            encodeUtf16LE name entryBuf (off + 56) 36
                            match writeGptBoth cap table.TotalSectors table.DiskGuid entryBuf with
                            | Err e -> Err e
                            | Ok () -> Ok slot

/// Delete a GPT partition by slot index (0..127), updating both primary & backup GPT.
let deletePartition (cap: BlockCap.BlockCap) (slotIndex: int) : PartResult<unit> =
    if slotIndex < 0 || slotIndex >= GptEntryCount then Err InvalidArg
    else
        match parseDisk cap with
        | Err e -> Err e
        | Ok table ->
            let mutable found = false
            let mutable i = 0
            while i < table.Partitions.Length && not found do
                if table.Partitions.[i].Index = slotIndex then found <- true
                i <- i + 1
            if not found then Err NotFound
            else
                let entryBuf = Array.zeroCreate<byte> (GptArraySectors * SectorSize)
                let srcLba = if table.UsedBackup then table.TotalSectors - 1L - int64 GptArraySectors else 2L
                match readSectors cap srcLba GptArraySectors entryBuf 0 with
                | Err e -> Err e
                | Ok () ->
                    zeroBytes entryBuf (slotIndex * GptEntrySize) GptEntrySize
                    writeGptBoth cap table.TotalSectors table.DiskGuid entryBuf

// ============================================================================
// Pure-F# FAT32 formatter & file writer (8.3 + VFAT LFN)
// ============================================================================

type private Fat32Bpb = {
    PartFirstLba: int64
    TotalSectors: int64
    SecPerClus: int
    ReservedSec: int
    NumFats: int
    FatSizeSec: int
    RootClus: uint32
    FsInfoSec: int
    BackupBootSec: int
    FirstDataSec: int64
    ClusterCount: uint32
}

let private chooseSecPerClus (totalSec: int64) : int =
    if totalSec <= 524288L then 1       // <= 256 MiB: 512B clusters (>= 65,525 clusters at >= 33 MiB)
    elif totalSec <= 16777216L then 8   // <= 8 GiB: 4 KiB clusters
    elif totalSec <= 33554432L then 16  // <= 16 GiB: 8 KiB clusters
    elif totalSec <= 67108864L then 32  // <= 32 GiB: 16 KiB clusters
    else 64                             // > 32 GiB: 32 KiB clusters

let private normalizeVolLabel (label: string) : string =
    let mutable out = ""
    let mutable i = 0
    while i < label.Length && out.Length < 11 do
        let c = toUpperChar label.[i]
        let code = int c
        if (code >= 65 && code <= 90) || (code >= 48 && code <= 57) || c = ' ' || c = '_' || c = '-' then
            out <- out + string c
        i <- i + 1
    while out.Length < 11 do
        out <- out + " "
    out

let private buildFsInfo (freeCount: uint32) (nextFree: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> SectorSize
    wrU32 buf 0 0x41615252u      // "RRaA"
    wrU32 buf 484 0x61417272u    // "rrAa"
    wrU32 buf 488 freeCount
    wrU32 buf 492 nextFree
    wrU32 buf 508 0xAA550000u    // 00 00 55 AA
    buf

let private writeFsInfoBoth (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (freeCount: uint32) (nextFree: uint32) : PartResult<unit> =
    let fsi = buildFsInfo freeCount nextFree
    match writeSectors cap (bpb.PartFirstLba + int64 bpb.FsInfoSec) 1 fsi 0 with
    | Err e -> Err e
    | Ok () -> writeSectors cap (bpb.PartFirstLba + int64 bpb.BackupBootSec + 1L) 1 fsi 0

/// Format a partition byte/LBA range `[partFirstLba, partFirstLba + partSectors)` as FAT32.
/// Requires >= ~33 MiB so cluster count exceeds the FAT32 minimum of 65,525 clusters.
let fat32Format (cap: BlockCap.BlockCap) (partFirstLba: int64) (partSectors: int64) (label: string) : PartResult<unit> =
    if partFirstLba < 0L || partSectors < 66600L || partSectors > 0xFFFFFFFFL then
        Err DiskTooSmall
    else
        let secPerClus = chooseSecPerClus partSectors
        let reserved = Fat32ReservedSectors
        let numFats = 2
        let denom = int64 (128 * secPerClus + numFats)
        let mutable fatSec = int ((partSectors - int64 reserved + denom - 1L) / denom)
        let mutable adjusting = true
        while adjusting do
            let dataSec = partSectors - int64 reserved - int64 (numFats * fatSec)
            let clus = dataSec / int64 secPerClus
            if int64 fatSec * 128L < clus + 2L then
                fatSec <- fatSec + 1
            else
                adjusting <- false
        let dataSec = partSectors - int64 reserved - int64 (numFats * fatSec)
        let clusCount = int (dataSec / int64 secPerClus)
        if clusCount < Fat32MinClusters || clusCount >= 0x0FFFFFF5 then
            Err DiskTooSmall
        else
            let volLabel = normalizeVolLabel label
            let bpbSec = Array.zeroCreate<byte> SectorSize
            bpbSec.[0] <- 0xEBuy; bpbSec.[1] <- 0x58uy; bpbSec.[2] <- 0x90uy
            wrAscii bpbSec 3 "RBTOS1.0" 8
            wrU16 bpbSec 11 SectorSize
            bpbSec.[13] <- byte secPerClus
            wrU16 bpbSec 14 reserved
            bpbSec.[16] <- byte numFats
            wrU16 bpbSec 17 0 // RootEntCnt = 0 for FAT32
            wrU16 bpbSec 19 0 // TotSec16 = 0 for FAT32
            bpbSec.[21] <- 0xF8uy
            wrU16 bpbSec 22 0 // FATSz16 = 0 for FAT32
            wrU16 bpbSec 24 32
            wrU16 bpbSec 26 64
            let hidd = if partFirstLba > 0xFFFFFFFFL then 0u else uint32 partFirstLba
            wrU32 bpbSec 28 hidd
            wrU32 bpbSec 32 (uint32 partSectors)
            wrU32 bpbSec 36 (uint32 fatSec)
            wrU16 bpbSec 40 0 // ExtFlags
            wrU16 bpbSec 42 0 // FSVer
            wrU32 bpbSec 44 2u // RootClus
            wrU16 bpbSec 48 1 // FSInfo
            wrU16 bpbSec 50 6 // BkBootSec
            bpbSec.[64] <- 0x80uy
            bpbSec.[66] <- 0x29uy
            wrU32 bpbSec 67 0x52425431u
            wrAscii bpbSec 71 volLabel 11
            wrAscii bpbSec 82 "FAT32   " 8
            bpbSec.[510] <- 0x55uy
            bpbSec.[511] <- 0xAAuy

            let bpbInfo = {
                PartFirstLba = partFirstLba
                TotalSectors = partSectors
                SecPerClus = secPerClus
                ReservedSec = reserved
                NumFats = numFats
                FatSizeSec = fatSec
                RootClus = 2u
                FsInfoSec = 1
                BackupBootSec = 6
                FirstDataSec = int64 (reserved + numFats * fatSec)
                ClusterCount = uint32 clusCount
            }

            // Zero reserved area, write boot sector + backup, FSInfo + backup.
            let zeroChunkSectors = 32
            let zeros = Array.zeroCreate<byte> (zeroChunkSectors * SectorSize)
            let mutable err : PartError option = None

            match writeSectors cap partFirstLba reserved zeros 0 with
            | Err e -> err <- Some e
            | Ok () -> ()

            if err.IsNone then
                match writeSectors cap partFirstLba 1 bpbSec 0 with
                | Err e -> err <- Some e
                | Ok () -> ()
            if err.IsNone then
                match writeSectors cap (partFirstLba + 6L) 1 bpbSec 0 with
                | Err e -> err <- Some e
                | Ok () -> ()
            if err.IsNone then
                // Cluster 2 is allocated for root directory -> freeCount = clusCount - 1, nextFree = 3
                match writeFsInfoBoth cap bpbInfo (uint32 (clusCount - 1)) 3u with
                | Err e -> err <- Some e
                | Ok () -> ()

            // Zero FAT1 and FAT2 in 32-sector chunks.
            let fatTotalSec = numFats * fatSec
            let mutSec = partFirstLba + int64 reserved
            let mutable written = 0
            while written < fatTotalSec && err.IsNone do
                let n = if fatTotalSec - written < zeroChunkSectors then fatTotalSec - written else zeroChunkSectors
                match writeSectors cap (mutSec + int64 written) n zeros 0 with
                | Err e -> err <- Some e
                | Ok () -> written <- written + n

            // Initialize FAT entries 0, 1, 2 in both FAT1 and FAT2.
            if err.IsNone then
                let f0 = Array.zeroCreate<byte> SectorSize
                wrU32 f0 0 0x0FFFFFF8u
                wrU32 f0 4 0x0FFFFFFFu
                wrU32 f0 8 0x0FFFFFFFu
                match writeSectors cap (partFirstLba + int64 reserved) 1 f0 0 with
                | Err e -> err <- Some e
                | Ok () ->
                    match writeSectors cap (partFirstLba + int64 (reserved + fatSec)) 1 f0 0 with
                    | Err e -> err <- Some e
                    | Ok () -> ()

            // Zero root directory cluster 2 (and write volume label entry if non-blank).
            if err.IsNone then
                let rootBuf = Array.zeroCreate<byte> (secPerClus * SectorSize)
                let mutable nonBlank = false
                let mutable li = 0
                while li < volLabel.Length do
                    if volLabel.[li] <> ' ' then nonBlank <- true
                    li <- li + 1
                if nonBlank then
                    wrAscii rootBuf 0 volLabel 11
                    rootBuf.[11] <- 0x08uy // ATTR_VOLUME_ID
                    // FAT timestamp: 2026-01-01 00:00:00
                    let fdate = ((2026 - 1980) <<< 9) ||| (1 <<< 5) ||| 1
                    wrU16 rootBuf 22 0
                    wrU16 rootBuf 24 fdate
                let rootLba = partFirstLba + bpbInfo.FirstDataSec
                match writeSectors cap rootLba secPerClus rootBuf 0 with
                | Err e -> err <- Some e
                | Ok () -> ()

            match err with
            | Some e -> Err e
            | None -> flushIfAllowed cap

let private readBpb (cap: BlockCap.BlockCap) (partFirstLba: int64) : PartResult<Fat32Bpb> =
    let sec = Array.zeroCreate<byte> SectorSize
    match readSectors cap partFirstLba 1 sec 0 with
    | Err e -> Err e
    | Ok () ->
        if sec.[510] <> 0x55uy || sec.[511] <> 0xAAuy then Err (FsError "missing FAT32 boot signature")
        elif rdU16 sec 11 <> SectorSize then Err (FsError "unsupported sector size")
        elif rdU16 sec 17 <> 0 || rdU16 sec 22 <> 0 then Err (FsError "not FAT32")
        else
            let spc = int sec.[13]
            let rsvd = rdU16 sec 14
            let nfats = int sec.[16]
            let tot = int64 (rdU32 sec 32)
            let fatsz = int (rdU32 sec 36)
            let rootClus = rdU32 sec 44
            let fsi = rdU16 sec 48
            let bk = rdU16 sec 50
            if spc <= 0 || rsvd <= 0 || nfats < 1 || fatsz <= 0 then
                Err (FsError "invalid FAT32 BPB geometry")
            else
                let firstData = int64 (rsvd + nfats * fatsz)
                let dataSec = tot - firstData
                let clusCount = uint32 (dataSec / int64 spc)
                Ok {
                    PartFirstLba = partFirstLba
                    TotalSectors = tot
                    SecPerClus = spc
                    ReservedSec = rsvd
                    NumFats = nfats
                    FatSizeSec = fatsz
                    RootClus = rootClus
                    FsInfoSec = fsi
                    BackupBootSec = bk
                    FirstDataSec = firstData
                    ClusterCount = clusCount
                }

let private clusterToLba (bpb: Fat32Bpb) (clus: uint32) : int64 =
    bpb.PartFirstLba + bpb.FirstDataSec + int64 (clus - 2u) * int64 bpb.SecPerClus

let private fatGet (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (clus: uint32) : PartResult<uint32> =
    let secOff = int64 (clus / 128u)
    let entOff = int (clus % 128u) * 4
    let sec = Array.zeroCreate<byte> SectorSize
    match readSectors cap (bpb.PartFirstLba + int64 bpb.ReservedSec + secOff) 1 sec 0 with
    | Err e -> Err e
    | Ok () -> Ok (rdU32 sec entOff &&& 0x0FFFFFFFu)

let private fatSet (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (clus: uint32) (value: uint32) : PartResult<unit> =
    let secOff = int64 (clus / 128u)
    let entOff = int (clus % 128u) * 4
    let sec = Array.zeroCreate<byte> SectorSize
    let fat1Lba = bpb.PartFirstLba + int64 bpb.ReservedSec + secOff
    match readSectors cap fat1Lba 1 sec 0 with
    | Err e -> Err e
    | Ok () ->
        let oldHigh = rdU32 sec entOff &&& 0xF0000000u
        wrU32 sec entOff (oldHigh ||| (value &&& 0x0FFFFFFFu))
        let mutable fi = 0
        let mutable err : PartError option = None
        while fi < bpb.NumFats && err.IsNone do
            let lba = bpb.PartFirstLba + int64 (bpb.ReservedSec + fi * bpb.FatSizeSec) + secOff
            match writeSectors cap lba 1 sec 0 with
            | Ok () -> ()
            | Err e -> err <- Some e
            fi <- fi + 1
        match err with
        | None -> Ok ()
        | Some e -> Err e

let private isEoc (v: uint32) : bool = v >= 0x0FFFFFF8u

let private readCluster (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (clus: uint32) : PartResult<byte[]> =
    let buf = Array.zeroCreate<byte> (bpb.SecPerClus * SectorSize)
    match readSectors cap (clusterToLba bpb clus) bpb.SecPerClus buf 0 with
    | Err e -> Err e
    | Ok () -> Ok buf

let private writeCluster (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (clus: uint32) (buf: byte[]) : PartResult<unit> =
    writeSectors cap (clusterToLba bpb clus) bpb.SecPerClus buf 0

let private allocFreeCluster (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (startHint: uint32) : PartResult<uint32> =
    let maxClus = bpb.ClusterCount + 1u
    let start = if startHint >= 2u && startHint <= maxClus then startHint else 2u
    let sec = Array.zeroCreate<byte> SectorSize
    let mutable found = 0u
    let mutable c = start
    let mutable cachedSec = -1L
    let mutable err : PartError option = None
    while c <= maxClus && found = 0u && err.IsNone do
        let secOff = int64 (c / 128u)
        if secOff <> cachedSec then
            match readSectors cap (bpb.PartFirstLba + int64 bpb.ReservedSec + secOff) 1 sec 0 with
            | Ok () -> cachedSec <- secOff
            | Err e -> err <- Some e
        if err.IsNone then
            let v = rdU32 sec (int (c % 128u) * 4) &&& 0x0FFFFFFFu
            if v = 0u then found <- c
        c <- c + 1u
    if err.IsNone && found = 0u && start > 2u then
        c <- 2u
        while c < start && found = 0u && err.IsNone do
            let secOff = int64 (c / 128u)
            if secOff <> cachedSec then
                match readSectors cap (bpb.PartFirstLba + int64 bpb.ReservedSec + secOff) 1 sec 0 with
                | Ok () -> cachedSec <- secOff
                | Err e -> err <- Some e
            if err.IsNone then
                let v = rdU32 sec (int (c % 128u) * 4) &&& 0x0FFFFFFFu
                if v = 0u then found <- c
            c <- c + 1u
    match err with
    | Some e -> Err e
    | None ->
        if found = 0u then Err NoSpace
        else
            match fatSet cap bpb found 0x0FFFFFFFu with
            | Err e -> Err e
            | Ok () -> Ok found

let private countFreeAndNext (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) : PartResult<struct (uint32 * uint32)> =
    let maxClus = bpb.ClusterCount + 1u
    let sec = Array.zeroCreate<byte> SectorSize
    let mutable freeCount = 0u
    let mutable nxtFree = 0xFFFFFFFFu
    let mutable cachedSec = -1L
    let mutable c = 2u
    let mutable err : PartError option = None
    while c <= maxClus && err.IsNone do
        let secOff = int64 (c / 128u)
        if secOff <> cachedSec then
            match readSectors cap (bpb.PartFirstLba + int64 bpb.ReservedSec + secOff) 1 sec 0 with
            | Ok () -> cachedSec <- secOff
            | Err e -> err <- Some e
        if err.IsNone then
            let v = rdU32 sec (int (c % 128u) * 4) &&& 0x0FFFFFFFu
            if v = 0u then
                freeCount <- freeCount + 1u
                if nxtFree = 0xFFFFFFFFu then nxtFree <- c
        c <- c + 1u
    match err with
    | Some e -> Err e
    | None -> Ok (struct (freeCount, nxtFree))

let private freeClusterChain (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (first: uint32) : PartResult<unit> =
    let mutable cur = first
    let mutable err : PartError option = None
    let mutable steps = 0
    while cur >= 2u && not (isEoc cur) && err.IsNone && steps < int bpb.ClusterCount do
        match fatGet cap bpb cur with
        | Err e -> err <- Some e
        | Ok next ->
            match fatSet cap bpb cur 0u with
            | Err e -> err <- Some e
            | Ok () -> cur <- next
        steps <- steps + 1
    match err with
    | Some e -> Err e
    | None -> Ok ()

// --- 8.3 & VFAT LFN helpers ---

let private isShortAllowedChar (c: char) : bool =
    let n = int c
    (n >= 65 && n <= 90)
    || (n >= 48 && n <= 57)
    || c = '$' || c = '%' || c = '\'' || c = '-' || c = '_' || c = '@'
    || c = '~' || c = '`' || c = '!' || c = '(' || c = ')' || c = '{'
    || c = '}' || c = '^' || c = '#' || c = '&'

let private splitNameExt (name: string) : string * string * bool =
    let mutable dot = -1
    let mutable i = name.Length - 1
    while i >= 0 && dot < 0 do
        if name.[i] = '.' then dot <- i
        i <- i - 1
    if dot <= 0 then (name, "", false)
    else (name.Substring(0, dot), name.Substring(dot + 1), true)

let private fitsExactShort83 (name: string) : byte[] option =
    if name.Length = 0 || name.Length > 12 || name.[0] = '.' then None
    else
        let (baseName, ext, hasDot) = splitNameExt name
        if baseName.Length = 0 || baseName.Length > 8 || ext.Length > 3 then None
        elif hasDot && ext.Length = 0 then None
        else
            let mutable ok = true
            let mutable i = 0
            while i < baseName.Length && ok do
                if not (isShortAllowedChar baseName.[i]) then ok <- false
                i <- i + 1
            let mutable j = 0
            while j < ext.Length && ok do
                if not (isShortAllowedChar ext.[j]) then ok <- false
                j <- j + 1
            if not ok then None
            else
                let out = Array.create 11 0x20uy
                for k = 0 to baseName.Length - 1 do out.[k] <- byte baseName.[k]
                for k = 0 to ext.Length - 1 do out.[8 + k] <- byte ext.[k]
                Some out

let private lfnChecksum (short11: byte[]) : byte =
    let mutable sum = 0uy
    let mutable i = 0
    while i < 11 do
        let rotated = (if (sum &&& 1uy) <> 0uy then 0x80uy else 0uy) ||| (sum >>> 1)
        sum <- byte ((int rotated + int short11.[i]) &&& 0xFF)
        i <- i + 1
    sum

let private makeShortAlias (name: string) (existingShorts: ResizeArray<byte[]>) : byte[] =
    let (rawBase, rawExt, _) = splitNameExt name
    let clean (s: string) (maxLen: int) : string =
        let mutable out = ""
        let mutable i = 0
        while i < s.Length && out.Length < maxLen do
            let u = toUpperChar s.[i]
            if isShortAllowedChar u then out <- out + string u
            elif s.[i] <> ' ' && s.[i] <> '.' then out <- out + "_"
            i <- i + 1
        out
    let b = clean rawBase 8
    let e = clean rawExt 3
    let baseClean = if b.Length = 0 then "FILE" else b
    let exists (cand: byte[]) : bool =
        let mutable hit = false
        let mutable i = 0
        while i < existingShorts.Count && not hit do
            if bytesEq existingShorts.[i] 0 cand 0 11 then hit <- true
            i <- i + 1
        hit
    let mutable n = 1
    let mutable result = Array.create 11 0x20uy
    let mutable done_ = false
    while not done_ do
        let tail = "~" + intToDec n
        let keep = if 8 - tail.Length < baseClean.Length then 8 - tail.Length else baseClean.Length
        let cand = Array.create 11 0x20uy
        for i = 0 to keep - 1 do cand.[i] <- byte baseClean.[i]
        for i = 0 to tail.Length - 1 do cand.[keep + i] <- byte tail.[i]
        for i = 0 to e.Length - 1 do cand.[8 + i] <- byte e.[i]
        if not (exists cand) || n >= 999999 then
            result <- cand
            done_ <- true
        else
            n <- n + 1
    result

let private buildLfnEntry (seqByte: byte) (chars: int[]) (chksum: byte) : byte[] =
    let e = Array.zeroCreate<byte> 32
    e.[0] <- seqByte
    e.[11] <- 0x0Fuy
    e.[12] <- 0x00uy
    e.[13] <- chksum
    wrU16 e 26 0
    // 13 UTF-16LE chars across offsets 1..10 (5), 14..25 (6), 28..31 (2)
    let offs = [| 1; 3; 5; 7; 9; 14; 16; 18; 20; 22; 24; 28; 30 |]
    for i = 0 to 12 do
        wrU16 e offs.[i] chars.[i]
    e

let private encodeLfnEntries (name: string) (short11: byte[]) : byte[][] =
    let totalChars = name.Length
    let count = (totalChars + 12) / 13
    let chk = lfnChecksum short11
    let entries = Array.zeroCreate<byte[]> count
    // Order on disk: highest seq (0x40 | count) first, down to 1.
    for idx = 0 to count - 1 do
        let partNum = count - idx // 1-based chunk from end -> start
        let start = (partNum - 1) * 13
        let chars = Array.create 13 0xFFFF
        for k = 0 to 12 do
            let pos = start + k
            if pos < totalChars then
                chars.[k] <- int name.[pos] &&& 0xFFFF
            elif pos = totalChars then
                chars.[k] <- 0x0000
        let seqB = byte (if idx = 0 then (0x40 ||| partNum) else partNum)
        entries.[idx] <- buildLfnEntry seqB chars chk
    entries

let private decodeShortName (ent: byte[]) (off: int) : string =
    let mutable bEnd = 8
    while bEnd > 0 && ent.[off + bEnd - 1] = 0x20uy do bEnd <- bEnd - 1
    let mutable eEnd = 3
    while eEnd > 0 && ent.[off + 8 + eEnd - 1] = 0x20uy do eEnd <- eEnd - 1
    let mutable s = ""
    for i = 0 to bEnd - 1 do
        let c = if i = 0 && ent.[off] = 0x05uy then 0xE5uy else ent.[off + i]
        s <- s + string (char c)
    if eEnd > 0 then
        s <- s + "."
        for i = 0 to eEnd - 1 do s <- s + string (char ent.[off + 8 + i])
    s

let private decodeLfnChars (ent: byte[]) (off: int) : string =
    let offs = [| 1; 3; 5; 7; 9; 14; 16; 18; 20; 22; 24; 28; 30 |]
    let mutable s = ""
    let mutable done_ = false
    let mutable i = 0
    while i < 13 && not done_ do
        let code = rdU16 ent (off + offs.[i])
        if code = 0 || code = 0xFFFF then done_ <- true
        else
            s <- s + string (if code < 128 then char code else '?')
            i <- i + 1
    s

type private DirEntryInfo = {
    Name: string
    ShortName: byte[]
    Attr: byte
    FirstClus: uint32
    FileSize: uint32
    Cluster: uint32
    ByteOffset: int
}

let private listDirEntries (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (dirClus: uint32) : PartResult<DirEntryInfo[] * uint32[]> =
    let out = ResizeArray<DirEntryInfo>()
    let chain = ResizeArray<uint32>()
    let mutable cur = dirClus
    let mutable err : PartError option = None
    let mutable lfnParts = ResizeArray<string>()
    let mutable lfnChk = 0uy
    let mutable haveLfn = false
    let mutable steps = 0
    while cur >= 2u && not (isEoc cur) && err.IsNone && steps < int bpb.ClusterCount do
        chain.Add cur
        match readCluster cap bpb cur with
        | Err e -> err <- Some e
        | Ok buf ->
            let mutable off = 0
            while off < buf.Length do
                let first = buf.[off]
                if first = 0x00uy then
                    off <- buf.Length
                elif first = 0xE5uy then
                    lfnParts.Clear()
                    haveLfn <- false
                    off <- off + 32
                else
                    let attr = buf.[off + 11]
                    if attr = 0x0Fuy then
                        let seq = int first
                        let part = decodeLfnChars buf off
                        if (seq &&& 0x40) <> 0 then
                            lfnParts.Clear()
                            lfnChk <- buf.[off + 13]
                            haveLfn <- true
                        if haveLfn then
                            lfnParts.Add part
                    elif (attr &&& 0x08uy) <> 0uy then
                        lfnParts.Clear()
                        haveLfn <- false
                    else
                        let sh = Array.zeroCreate<byte> 11
                        copyBytes buf off sh 0 11
                        let mutable name = decodeShortName buf off
                        if haveLfn && lfnParts.Count > 0 && lfnChecksum sh = lfnChk then
                            let mutable full = ""
                            let mutable k = lfnParts.Count - 1
                            while k >= 0 do
                                full <- full + lfnParts.[k]
                                k <- k - 1
                            name <- full
                        lfnParts.Clear()
                        haveLfn <- false
                        let clusHi = uint32 (rdU16 buf (off + 20))
                        let clusLo = uint32 (rdU16 buf (off + 26))
                        let fc = (clusHi <<< 16) ||| clusLo
                        let sz = rdU32 buf (off + 28)
                        out.Add {
                            Name = name
                            ShortName = sh
                            Attr = attr
                            FirstClus = fc
                            FileSize = sz
                            Cluster = cur
                            ByteOffset = off
                        }
                    off <- off + 32
        if err.IsNone then
            match fatGet cap bpb cur with
            | Ok next -> cur <- next
            | Err e -> err <- Some e
        steps <- steps + 1
    match err with
    | Some e -> Err e
    | None -> Ok (out.ToArray(), chain.ToArray())

let private buildShortEntry (short11: byte[]) (attr: byte) (firstClus: uint32) (sizeBytes: uint32) : byte[] =
    let e = Array.zeroCreate<byte> 32
    copyBytes short11 0 e 0 11
    e.[11] <- attr
    let fdate = ((2026 - 1980) <<< 9) ||| (1 <<< 5) ||| 1
    wrU16 e 14 0
    wrU16 e 16 fdate
    wrU16 e 18 fdate
    wrU16 e 20 (int ((firstClus >>> 16) &&& 0xFFFFu))
    wrU16 e 22 0
    wrU16 e 24 fdate
    wrU16 e 26 (int (firstClus &&& 0xFFFFu))
    wrU32 e 28 sizeBytes
    e

/// Append `slotEntries` (LFN entries + final 8.3 entry) consecutively into `dirClus`.
let private appendDirEntries (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (dirClus: uint32) (slotEntries: byte[][]) : PartResult<unit> =
    let need = slotEntries.Length
    let clusBytes = bpb.SecPerClus * SectorSize
    let slotsPerClus = clusBytes / 32
    let mutable cur = dirClus
    let mutable err : PartError option = None
    let mutable placed = false
    let mutable steps = 0
    while cur >= 2u && not (isEoc cur) && not placed && err.IsNone && steps < int bpb.ClusterCount do
        match readCluster cap bpb cur with
        | Err e -> err <- Some e
        | Ok buf ->
            // Look for `need` consecutive free (0x00 or 0xE5) slots in this cluster.
            let mutable run = 0
            let mutable runStart = 0
            let mutable si = 0
            while si < slotsPerClus && not placed do
                let b0 = buf.[si * 32]
                if b0 = 0x00uy || b0 = 0xE5uy then
                    if run = 0 then runStart <- si
                    run <- run + 1
                    if run = need then
                        for k = 0 to need - 1 do
                            copyBytes slotEntries.[k] 0 buf ((runStart + k) * 32) 32
                        match writeCluster cap bpb cur buf with
                        | Ok () -> placed <- true
                        | Err e -> err <- Some e
                else
                    run <- 0
                si <- si + 1
        if not placed && err.IsNone then
            match fatGet cap bpb cur with
            | Err e -> err <- Some e
            | Ok next ->
                if isEoc next then
                    // Extend directory with a fresh zeroed cluster.
                    match allocFreeCluster cap bpb (cur + 1u) with
                    | Err e -> err <- Some e
                    | Ok newClus ->
                        match fatSet cap bpb cur newClus with
                        | Err e -> err <- Some e
                        | Ok () ->
                            let nb = Array.zeroCreate<byte> clusBytes
                            for k = 0 to need - 1 do
                                copyBytes slotEntries.[k] 0 nb (k * 32) 32
                            match writeCluster cap bpb newClus nb with
                            | Ok () -> placed <- true
                            | Err e -> err <- Some e
                else
                    cur <- next
        steps <- steps + 1
    match err with
    | Some e -> Err e
    | None -> if placed then Ok () else Err NoSpace

let private prepareDirEntries (name: string) (existing: DirEntryInfo[]) (attr: byte) (firstClus: uint32) (fileSize: uint32) : byte[][] =
    let existingShorts = ResizeArray<byte[]>()
    for i = 0 to existing.Length - 1 do existingShorts.Add existing.[i].ShortName
    match fitsExactShort83 name with
    | Some sh ->
        let mutable collide = false
        for i = 0 to existingShorts.Count - 1 do
            if bytesEq existingShorts.[i] 0 sh 0 11 then collide <- true
        if not collide then
            [| buildShortEntry sh attr firstClus fileSize |]
        else
            let alias = makeShortAlias name existingShorts
            let lfns = encodeLfnEntries name alias
            let out = Array.zeroCreate<byte[]> (lfns.Length + 1)
            for i = 0 to lfns.Length - 1 do out.[i] <- lfns.[i]
            out.[lfns.Length] <- buildShortEntry alias attr firstClus fileSize
            out
    | None ->
        let alias = makeShortAlias name existingShorts
        let lfns = encodeLfnEntries name alias
        let out = Array.zeroCreate<byte[]> (lfns.Length + 1)
        for i = 0 to lfns.Length - 1 do out.[i] <- lfns.[i]
        out.[lfns.Length] <- buildShortEntry alias attr firstClus fileSize
        out

let private splitPath (path: string) : PartResult<string[]> =
    if path.Length = 0 then Err InvalidArg
    else
        let out = ResizeArray<string>()
        let mutable cur = ""
        let mutable i = 0
        while i < path.Length do
            let c = path.[i]
            if c = '/' || c = '\\' then
                if cur.Length > 0 then
                    out.Add cur
                    cur <- ""
            else
                cur <- cur + string c
            i <- i + 1
        if cur.Length > 0 then out.Add cur
        if out.Count = 0 then Err InvalidArg
        else
            let mutable bad = false
            for j = 0 to out.Count - 1 do
                let p = out.[j]
                if p = "." || p = ".." || p.Length > 255 then bad <- true
            if bad then Err InvalidArg
            else Ok (out.ToArray())

let private ensureSubDir (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (parentClus: uint32) (name: string) : PartResult<uint32> =
    match listDirEntries cap bpb parentClus with
    | Err e -> Err e
    | Ok (entries, _) ->
        let mutable found : DirEntryInfo option = None
        let mutable i = 0
        while i < entries.Length && found.IsNone do
            if asciiEqIgnoreCase entries.[i].Name name then found <- Some entries.[i]
            i <- i + 1
        match found with
        | Some e ->
            if (e.Attr &&& 0x10uy) = 0uy then Err (FsError "path component is not a directory")
            else Ok e.FirstClus
        | None ->
            match allocFreeCluster cap bpb 3u with
            | Err e -> Err e
            | Ok newClus ->
                let clusBytes = bpb.SecPerClus * SectorSize
                let buf = Array.zeroCreate<byte> clusBytes
                let dotName = [| byte '.'; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy |]
                let dotDotName = [| byte '.'; byte '.'; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy; 0x20uy |]
                // Per FAT32 spec, ".." pointing to root directory stores cluster 0.
                let parentRef = if parentClus = bpb.RootClus then 0u else parentClus
                copyBytes (buildShortEntry dotName 0x10uy newClus 0u) 0 buf 0 32
                copyBytes (buildShortEntry dotDotName 0x10uy parentRef 0u) 0 buf 32 32
                match writeCluster cap bpb newClus buf with
                | Err e -> Err e
                | Ok () ->
                    let slotEnts = prepareDirEntries name entries 0x10uy newClus 0u
                    match appendDirEntries cap bpb parentClus slotEnts with
                    | Err e -> Err e
                    | Ok () -> Ok newClus

let private writeDataChain (cap: BlockCap.BlockCap) (bpb: Fat32Bpb) (data: byte[]) : PartResult<uint32> =
    if data.Length = 0 then Ok 0u
    else
        let clusBytes = bpb.SecPerClus * SectorSize
        let nClus = (data.Length + clusBytes - 1) / clusBytes
        let mutable first = 0u
        let mutable prev = 0u
        let mutable hint = 3u
        let mutable err : PartError option = None
        let mutable i = 0
        let buf = Array.zeroCreate<byte> clusBytes
        while i < nClus && err.IsNone do
            match allocFreeCluster cap bpb hint with
            | Err e -> err <- Some e
            | Ok c ->
                hint <- c + 1u
                let off = i * clusBytes
                let take = if data.Length - off < clusBytes then data.Length - off else clusBytes
                zeroBytes buf 0 clusBytes
                copyBytes data off buf 0 take
                match writeCluster cap bpb c buf with
                | Err e -> err <- Some e
                | Ok () ->
                    if first = 0u then first <- c
                    else
                        match fatSet cap bpb prev c with
                        | Ok () -> ()
                        | Err e -> err <- Some e
                    prev <- c
            i <- i + 1
        match err with
        | Some e ->
            if first <> 0u then freeClusterChain cap bpb first |> ignore
            Err e
        | None -> Ok first

/// Write (or overwrite) a file inside a FAT32 partition, creating parent directories
/// and emitting checksummed VFAT LFN entries when the filename is not exact uppercase 8.3.
let fat32WriteFile
    (cap: BlockCap.BlockCap)
    (partFirstLba: int64)
    (partSectors: int64)
    (path: string)
    (data: byte[])
    : PartResult<unit> =
    match splitPath path with
    | Err e -> Err e
    | Ok parts ->
        match readBpb cap partFirstLba with
        | Err e -> Err e
        | Ok bpb ->
            if partSectors > 0L && partSectors < bpb.TotalSectors then Err OutOfBounds
            else
                let mutable dirClus = bpb.RootClus
                let mutable err : PartError option = None
                let mutable i = 0
                while i < parts.Length - 1 && err.IsNone do
                    match ensureSubDir cap bpb dirClus parts.[i] with
                    | Ok c -> dirClus <- c
                    | Err e -> err <- Some e
                    i <- i + 1
                match err with
                | Some e -> Err e
                | None ->
                    let fileName = parts.[parts.Length - 1]
                    match listDirEntries cap bpb dirClus with
                    | Err e -> Err e
                    | Ok (entries, _) ->
                        let mutable existing : DirEntryInfo option = None
                        let mutable j = 0
                        while j < entries.Length && existing.IsNone do
                            if asciiEqIgnoreCase entries.[j].Name fileName then existing <- Some entries.[j]
                            j <- j + 1
                        let writeNewChain () = writeDataChain cap bpb data
                        let finishUpdate (newClus: uint32) =
                            match countFreeAndNext cap bpb with
                            | Err e -> Err e
                            | Ok (struct (fc, nf)) ->
                                match writeFsInfoBoth cap bpb fc nf with
                                | Err e -> Err e
                                | Ok () ->
                                    let _ = newClus
                                    flushIfAllowed cap
                        match existing with
                        | Some old ->
                            if (old.Attr &&& 0x10uy) <> 0uy then
                                Err (FsError "target path is a directory")
                            else
                                let freeRes =
                                    if old.FirstClus >= 2u then freeClusterChain cap bpb old.FirstClus
                                    else Ok ()
                                match freeRes with
                                | Err e -> Err e
                                | Ok () ->
                                    match writeNewChain () with
                                    | Err e -> Err e
                                    | Ok newClus ->
                                        match readCluster cap bpb old.Cluster with
                                        | Err e -> Err e
                                        | Ok cbuf ->
                                            let off = old.ByteOffset
                                            wrU16 cbuf (off + 20) (int ((newClus >>> 16) &&& 0xFFFFu))
                                            wrU16 cbuf (off + 26) (int (newClus &&& 0xFFFFu))
                                            wrU32 cbuf (off + 28) (uint32 data.Length)
                                            match writeCluster cap bpb old.Cluster cbuf with
                                            | Err e -> Err e
                                            | Ok () -> finishUpdate newClus
                        | None ->
                            match writeNewChain () with
                            | Err e -> Err e
                            | Ok newClus ->
                                let slotEnts = prepareDirEntries fileName entries 0x20uy newClus (uint32 data.Length)
                                match appendDirEntries cap bpb dirClus slotEnts with
                                | Err e ->
                                    if newClus >= 2u then freeClusterChain cap bpb newClus |> ignore
                                    Err e
                                | Ok () -> finishUpdate newClus

/// Read a file from a FAT32 partition by path (for verification and OS tools).
let fat32ReadFile (cap: BlockCap.BlockCap) (partFirstLba: int64) (path: string) : PartResult<byte[]> =
    match splitPath path with
    | Err e -> Err e
    | Ok parts ->
        match readBpb cap partFirstLba with
        | Err e -> Err e
        | Ok bpb ->
            let mutable dirClus = bpb.RootClus
            let mutable err : PartError option = None
            let mutable i = 0
            while i < parts.Length - 1 && err.IsNone do
                match listDirEntries cap bpb dirClus with
                | Err e -> err <- Some e
                | Ok (entries, _) ->
                    let mutable found : DirEntryInfo option = None
                    let mutable j = 0
                    while j < entries.Length && found.IsNone do
                        if asciiEqIgnoreCase entries.[j].Name parts.[i] && (entries.[j].Attr &&& 0x10uy) <> 0uy then
                            found <- Some entries.[j]
                        j <- j + 1
                    match found with
                    | Some e -> dirClus <- e.FirstClus
                    | None -> err <- Some NotFound
                i <- i + 1
            match err with
            | Some e -> Err e
            | None ->
                let fileName = parts.[parts.Length - 1]
                match listDirEntries cap bpb dirClus with
                | Err e -> Err e
                | Ok (entries, _) ->
                    let mutable found : DirEntryInfo option = None
                    let mutable j = 0
                    while j < entries.Length && found.IsNone do
                        if asciiEqIgnoreCase entries.[j].Name fileName && (entries.[j].Attr &&& 0x10uy) = 0uy then
                            found <- Some entries.[j]
                        j <- j + 1
                    match found with
                    | None -> Err NotFound
                    | Some info ->
                        let size = int info.FileSize
                        let out = Array.zeroCreate<byte> size
                        let mutable pos = 0
                        let mutable cur = info.FirstClus
                        let mutable rerr : PartError option = None
                        let mutable steps = 0
                        while pos < size && cur >= 2u && not (isEoc cur) && rerr.IsNone && steps < int bpb.ClusterCount do
                            match readCluster cap bpb cur with
                            | Err e -> rerr <- Some e
                            | Ok buf ->
                                let take = if size - pos < buf.Length then size - pos else buf.Length
                                copyBytes buf 0 out pos take
                                pos <- pos + take
                            if pos < size && rerr.IsNone then
                                match fatGet cap bpb cur with
                                | Ok next -> cur <- next
                                | Err e -> rerr <- Some e
                            steps <- steps + 1
                        match rerr with
                        | Some e -> Err e
                        | None -> if pos = size then Ok out else Err (FsError "truncated cluster chain")
