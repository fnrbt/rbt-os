module BrowserVm

// Pure-F# browser-side BLV4SNAP loader, relocation patcher, ring-3 ImportSlots
// syscall trampoline generator, and per-tab host syscall dispatcher.
//
// Zero kernel snapshot parser, zero ELF, zero C, zero task { }.
// All host memory/execution actions go through the explicit VmHostOps record so
// Track A3 can bind this directly to UmSandbox.

[<Literal>]
let snapMagic = "BLV4SNAP"

[<Literal>]
let minSupportedVersion = 14u

[<Literal>]
let maxSupportedVersion = 15u

[<Literal>]
let pageSize = 4096

[<Literal>]
let importSlotsTableBase = 0x530000400000L

[<Literal>]
let importSlotsCapacity = 8192

[<Literal>]
let syscallTrampolineSize = 8

[<Literal>]
let relocKindLegacyMovabs = 0uy

[<Literal>]
let relocKindRecordedSite = 1uy

[<Literal>]
let siteKindShortBranch = 0uy

[<Literal>]
let siteKindLongBranch = 1uy

[<Literal>]
let siteKindAddressOf = 2uy

[<Literal>]
let siteKindImm64 = 3uy

[<Literal>]
let sentinelManaged = 0xFFFFFFFFu

[<Literal>]
let sentinelOutside = 0xFFFFFFFEu

[<Literal>]
let engineDispatchLabel = "engine-document-dispatch"

type SnapResult<'T> =
    | SnapOk of 'T
    | SnapErr of string

type SnapHeader = {
    Version: uint32
    CreatedUnix: int64
    SourceHash: byte[]
    SegmentCount: int
}

type SnapSegment = {
    ExecBase: uint64
    UsedSize: uint64
    Code: byte[]
}

type SnapReloc = {
    Kind: byte
    SiteKind: byte
    SourceSeg: uint32
    SourceOff: uint64
    TargetSeg: int32
    TargetOff: uint64
}

type SnapImportSlot = {
    Key: string
    Slot: int
}

type SnapCompileTimeAddrs = {
    IcSlowGet: int64
    TypeError: int64
    GcTrampoline: int64
    FnApply: int64
    ToPrimString: int64
    ToPrimNumber: int64
}

type SnapBuiltin = {
    Name: string
    ParamCount: int
    IsManaged: bool
    Mode: byte
    SegmentIdx: uint32
    Offset: uint64
}

type SnapThunk = {
    Label: string
    EntryValue: uint64
}

type SnapNameSymbols = {
    Capacity: int
    Count: int
    MapCapacity: int
    MapUsed: int
    TableBytes: byte[]
    MapBytes: byte[]
}

type SnapStringI32 = {
    Name: string
    Bits: int32
}

type SnapNativeTable = {
    Count: int64
    Entries: byte[]
    BucketHeads: int64[]
}

type SnapRuntimeImage = {
    AllocOffset: int64
    ShapeCount: int64
    ValidityCell: int64
    NameSymbols: SnapNameSymbols
    PropNameStringCache: SnapStringI32[]
    ContextBytes: byte[]
    HeapBytesOffset: int64
    HeapBytes: byte[]
    ObjectBitsBytes: byte[]
    ObjectCoverBytes: byte[]
    OldUsedBytes: int64
    PermanentBytesOffset: int64
    PermanentBytes: byte[]
    ShapeBytes: byte[]
    ValidityBytes: byte[]
    NativeTables: SnapNativeTable[]
}

type SnapRuntimeExtension = {
    FuncTableCount: int
    FuncTableBytes: byte[]
    RuntimeImage: SnapRuntimeImage
    Thunks: SnapThunk[]
}

type SnapImage = {
    Header: SnapHeader
    Segments: SnapSegment[]
    Relocations: SnapReloc[]
    ImportSlots: SnapImportSlot[]
    CompileTimeAddrs: SnapCompileTimeAddrs
    Builtins: SnapBuiltin[]
    RuntimeExtension: SnapRuntimeExtension option
}

type ImageSummary = {
    Version: uint32
    SegmentCount: int
    TotalCodeBytes: int64
    RelocCount: int
    ImportSlotCount: int
    BuiltinCount: int
    HasRuntimeExtension: bool
    FuncTableCount: int
    ThunkCount: int
    HasEngineDispatch: bool
    EngineDispatchVa: uint64
}

type VmHostOps = {
    MapCodeRx: uint64 -> byte[] -> SnapResult<uint64>
    MapDataRw: uint64 -> byte[] -> SnapResult<uint64>
    AllocTrampolinePage: byte[] -> SnapResult<uint64>
    InstallImportSlot: int -> uint64 -> SnapResult<unit>
    ReadGuestBytes: uint64 -> int -> SnapResult<byte[]>
    WriteGuestBytes: uint64 -> byte[] -> SnapResult<unit>
    RunEntry: uint64 -> int64 -> int64 -> int64 -> int64 -> SnapResult<int64>
}

type BootedVm = {
    Image: SnapImage
    SegmentBases: uint64[]
    TrampolinePageVa: uint64
    TrampolineMappings: (int * int64)[]
    DispatchEntryVa: uint64
}

// ============================================================================
// Pure-F# little-endian & UTF-8 helpers (bounds-checked, no System.IO/Text)
// ============================================================================

let private pageAlign64 (n: int64) : int64 =
    let p = int64 pageSize
    (n + p - 1L) &&& ~~~(p - 1L)

let private rdU8 (buf: byte[]) (off: int) : byte = buf.[off]

let private rdU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private rdI32 (buf: byte[]) (off: int) : int32 = int32 (rdU32 buf off)

let private rdU64 (buf: byte[]) (off: int) : uint64 =
    uint64 (rdU32 buf off) ||| (uint64 (rdU32 buf (off + 4)) <<< 32)

let private rdI64 (buf: byte[]) (off: int) : int64 = int64 (rdU64 buf off)

let private wrU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrI32 (buf: byte[]) (off: int) (v: int32) = wrU32 buf off (uint32 v)

let private wrU64 (buf: byte[]) (off: int) (v: uint64) =
    wrU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 buf (off + 4) (uint32 (v >>> 32))

let private copySlice (src: byte[]) (srcOff: int) (len: int) : byte[] =
    if len <= 0 then [||]
    else
        let dst = Array.zeroCreate<byte> len
#if HOST_TEST
        System.Buffer.BlockCopy(src, srcOff, dst, 0, len)
#else
        for i = 0 to len - 1 do
            dst.[i] <- src.[srcOff + i]
#endif
        dst

let private decodeUtf8 (buf: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
        let mutable ascii = true
        let mutable k = 0
        while ascii && k < len do
            if buf.[off + k] >= 0x80uy then ascii <- false
            k <- k + 1
        if ascii then
            let chars = Array.zeroCreate<char> len
            for i = 0 to len - 1 do
                chars.[i] <- char (int buf.[off + i])
            System.String(chars)
        else
            let chars = Array.zeroCreate<char> len
            let mutable out = 0
            let mutable i = 0
            let stop = off + len
            while i < len do
                let p = off + i
                let b0 = int buf.[p]
                if b0 < 0x80 then
                    chars.[out] <- char b0
                    out <- out + 1
                    i <- i + 1
                elif (b0 &&& 0xE0) = 0xC0 && p + 1 < stop then
                    let b1 = int buf.[p + 1]
                    let cp = ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
                    chars.[out] <- char cp
                    out <- out + 1
                    i <- i + 2
                elif (b0 &&& 0xF0) = 0xE0 && p + 2 < stop then
                    let b1 = int buf.[p + 1]
                    let b2 = int buf.[p + 2]
                    let cp = ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
                    chars.[out] <- char cp
                    out <- out + 1
                    i <- i + 3
                elif (b0 &&& 0xF8) = 0xF0 && p + 3 < stop then
                    let b1 = int buf.[p + 1]
                    let b2 = int buf.[p + 2]
                    let b3 = int buf.[p + 3]
                    let cp = ((b0 &&& 0x07) <<< 18) ||| ((b1 &&& 0x3F) <<< 12) ||| ((b2 &&& 0x3F) <<< 6) ||| (b3 &&& 0x3F)
                    let adj = cp - 0x10000
                    chars.[out] <- char (0xD800 + ((adj >>> 10) &&& 0x3FF))
                    out <- out + 1
                    if out < chars.Length then
                        chars.[out] <- char (0xDC00 + (adj &&& 0x3FF))
                        out <- out + 1
                    i <- i + 4
                else
                    chars.[out] <- '?'
                    out <- out + 1
                    i <- i + 1
            if out = chars.Length then System.String(chars)
            else
                let trimmed = Array.zeroCreate<char> out
                for j = 0 to out - 1 do trimmed.[j] <- chars.[j]
                System.String(trimmed)

let private matchesAscii (buf: byte[]) (off: int) (expected: string) : bool =
    if off < 0 || off + expected.Length > buf.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < expected.Length do
            if buf.[off + i] <> byte expected.[i] then ok <- false
            i <- i + 1
        ok

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private strAfterPrefix (s: string) (prefix: string) : string =
    if strStartsWith s prefix then
        let len = s.Length - prefix.Length
        let chars = Array.zeroCreate<char> len
        for i = 0 to len - 1 do chars.[i] <- s.[prefix.Length + i]
        System.String(chars)
    else s

let private fmtInt (n: int64) : string =
    if n = 0L then "0"
    else
        let neg = n < 0L
        let mutable v = if neg then (if n = System.Int64.MinValue then 9223372036854775807L else -n) else n
        let tmp = Array.zeroCreate<char> 24
        let mutable len = 0
        while v > 0L do
            tmp.[len] <- char (int ('0') + int (v % 10L))
            v <- v / 10L
            len <- len + 1
        let total = if neg then len + 1 else len
        let out = Array.zeroCreate<char> total
        let mutable d = 0
        if neg then
            out.[0] <- '-'
            d <- 1
        for i = 0 to len - 1 do
            out.[d + i] <- tmp.[len - 1 - i]
        System.String(out)

let private fmtU64 (n: uint64) : string =
    if n = 0UL then "0"
    else
        let mutable v = n
        let tmp = Array.zeroCreate<char> 24
        let mutable len = 0
        while v > 0UL do
            tmp.[len] <- char (int ('0') + int (v % 10UL))
            v <- v / 10UL
            len <- len + 1
        let out = Array.zeroCreate<char> len
        for i = 0 to len - 1 do
            out.[i] <- tmp.[len - 1 - i]
        System.String(out)

// Bounds-checked sequential cursor over a byte[].
type private Cursor = {
    Data: byte[]
    Limit: int64
    mutable Pos: int64
}

let private rem (c: Cursor) : int64 = c.Limit - c.Pos

let private need (c: Cursor) (n: int64) (what: string) : string option =
    if n < 0L || n > rem c then Some ("truncated " + what)
    else None

let private readU8C (c: Cursor) (what: string) : SnapResult<byte> =
    match need c 1L what with
    | Some e -> SnapErr e
    | None ->
        let v = rdU8 c.Data (int c.Pos)
        c.Pos <- c.Pos + 1L
        SnapOk v

let private readU32C (c: Cursor) (what: string) : SnapResult<uint32> =
    match need c 4L what with
    | Some e -> SnapErr e
    | None ->
        let v = rdU32 c.Data (int c.Pos)
        c.Pos <- c.Pos + 4L
        SnapOk v

let private readI32C (c: Cursor) (what: string) : SnapResult<int32> =
    match readU32C c what with
    | SnapErr e -> SnapErr e
    | SnapOk v -> SnapOk (int32 v)

let private readU64C (c: Cursor) (what: string) : SnapResult<uint64> =
    match need c 8L what with
    | Some e -> SnapErr e
    | None ->
        let v = rdU64 c.Data (int c.Pos)
        c.Pos <- c.Pos + 8L
        SnapOk v

let private readI64C (c: Cursor) (what: string) : SnapResult<int64> =
    match readU64C c what with
    | SnapErr e -> SnapErr e
    | SnapOk v -> SnapOk (int64 v)

let private readCountC (c: Cursor) (minBytesPerEntry: int64) (what: string) : SnapResult<int> =
    match readU32C c what with
    | SnapErr e -> SnapErr e
    | SnapOk raw ->
        let n = int64 raw
        if n > 2147483647L || (minBytesPerEntry > 0L && n > rem c / minBytesPerEntry) then
            SnapErr ("invalid count for " + what)
        else SnapOk (int n)

let private readByteArrayC (c: Cursor) (what: string) : SnapResult<byte[]> =
    match readU32C c what with
    | SnapErr e -> SnapErr e
    | SnapOk raw ->
        let n = int64 raw
        match need c n what with
        | Some e -> SnapErr e
        | None ->
            let out = copySlice c.Data (int c.Pos) (int n)
            c.Pos <- c.Pos + n
            SnapOk out

let private readStringC (c: Cursor) (what: string) : SnapResult<string> =
    match readU32C c what with
    | SnapErr e -> SnapErr e
    | SnapOk raw ->
        let n = int64 raw
        match need c n what with
        | Some e -> SnapErr e
        | None ->
            let s = decodeUtf8 c.Data (int c.Pos) (int n)
            c.Pos <- c.Pos + n
            SnapOk s

let private checkSegLocation (segs: SnapSegment[]) (segIdx: uint32) (off: uint64) (minWidth: uint64) (what: string) : string option =
    if int64 segIdx >= int64 segs.Length then
        Some ("segment index out of bounds in " + what)
    else
        let used = segs.[int segIdx].UsedSize
        if off >= used || (used - off) < minWidth then
            Some ("offset out of bounds in " + what)
        else None

// ============================================================================
// BLV4SNAP parser
// ============================================================================

let private parseNameSymbols (c: Cursor) : SnapResult<SnapNameSymbols> =
    match readI32C c "nameSymbols.capacity" with
    | SnapErr e -> SnapErr e
    | SnapOk cap ->
    match readI32C c "nameSymbols.count" with
    | SnapErr e -> SnapErr e
    | SnapOk count ->
    match readI32C c "nameSymbols.mapCapacity" with
    | SnapErr e -> SnapErr e
    | SnapOk mapCap ->
    match readI32C c "nameSymbols.mapUsed" with
    | SnapErr e -> SnapErr e
    | SnapOk mapUsed ->
    match readByteArrayC c "nameSymbols.tableBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk tableBytes ->
    match readByteArrayC c "nameSymbols.mapBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk mapBytes ->
        SnapOk {
            Capacity = cap
            Count = count
            MapCapacity = mapCap
            MapUsed = mapUsed
            TableBytes = tableBytes
            MapBytes = mapBytes
        }

let private parsePropNameCache (c: Cursor) : SnapResult<SnapStringI32[]> =
    match readCountC c 8L "propNameStringCache" with
    | SnapErr e -> SnapErr e
    | SnapOk count ->
        let out = Array.zeroCreate<SnapStringI32> count
        let mutable err = None
        let mutable i = 0
        while err.IsNone && i < count do
            match readStringC c "propName.name" with
            | SnapErr e -> err <- Some e
            | SnapOk name ->
            match readI32C c "propName.bits" with
            | SnapErr e -> err <- Some e
            | SnapOk bits ->
                out.[i] <- { Name = name; Bits = bits }
            i <- i + 1
        match err with
        | Some e -> SnapErr e
        | None -> SnapOk out

let private parseNativeTables (c: Cursor) : SnapResult<SnapNativeTable[]> =
    match readCountC c 16L "nativeTables" with
    | SnapErr e -> SnapErr e
    | SnapOk count ->
        let out = Array.zeroCreate<SnapNativeTable> count
        let mutable err = None
        let mutable i = 0
        while err.IsNone && i < count do
            match readI64C c "nativeTable.count" with
            | SnapErr e -> err <- Some e
            | SnapOk tcount ->
            match readByteArrayC c "nativeTable.entries" with
            | SnapErr e -> err <- Some e
            | SnapOk entries ->
            match readCountC c 8L "nativeTable.bucketHeads" with
            | SnapErr e -> err <- Some e
            | SnapOk headCount ->
                let heads = Array.zeroCreate<int64> headCount
                let mutable j = 0
                while err.IsNone && j < headCount do
                    match readI64C c "nativeTable.bucketHead" with
                    | SnapErr e -> err <- Some e
                    | SnapOk h -> heads.[j] <- h
                    j <- j + 1
                if err.IsNone then
                    out.[i] <- { Count = tcount; Entries = entries; BucketHeads = heads }
            i <- i + 1
        match err with
        | Some e -> SnapErr e
        | None -> SnapOk out

let private parseRuntimeImage (c: Cursor) : SnapResult<SnapRuntimeImage> =
    match readI64C c "rtImage.allocPtrOffset" with
    | SnapErr e -> SnapErr e
    | SnapOk allocPtrOffset ->
    match readI64C c "rtImage.shapeCount" with
    | SnapErr e -> SnapErr e
    | SnapOk shapeCount ->
    match readI64C c "rtImage.validityCell" with
    | SnapErr e -> SnapErr e
    | SnapOk validityCell ->
    match parseNameSymbols c with
    | SnapErr e -> SnapErr e
    | SnapOk nameSymbols ->
    match parsePropNameCache c with
    | SnapErr e -> SnapErr e
    | SnapOk propCache ->
    match readByteArrayC c "rtImage.contextBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk ctxBytes ->
    match readI64C c "rtImage.heapBytesOffset" with
    | SnapErr e -> SnapErr e
    | SnapOk heapOff ->
    match readByteArrayC c "rtImage.heapBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk heapBytes ->
    match readByteArrayC c "rtImage.objectBitsBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk objBits ->
    match readByteArrayC c "rtImage.objectCoverBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk objCover ->
    match readI64C c "rtImage.oldUsedBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk oldUsed ->
    match readI64C c "rtImage.permanentBytesOffset" with
    | SnapErr e -> SnapErr e
    | SnapOk permOff ->
    match readByteArrayC c "rtImage.permanentBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk permBytes ->
    match readByteArrayC c "rtImage.shapeBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk shapeBytes ->
    match readByteArrayC c "rtImage.validityBytes" with
    | SnapErr e -> SnapErr e
    | SnapOk validityBytes ->
    match parseNativeTables c with
    | SnapErr e -> SnapErr e
    | SnapOk nativeTables ->
        SnapOk {
            AllocOffset = allocPtrOffset
            ShapeCount = shapeCount
            ValidityCell = validityCell
            NameSymbols = nameSymbols
            PropNameStringCache = propCache
            ContextBytes = ctxBytes
            HeapBytesOffset = heapOff
            HeapBytes = heapBytes
            ObjectBitsBytes = objBits
            ObjectCoverBytes = objCover
            OldUsedBytes = oldUsed
            PermanentBytesOffset = permOff
            PermanentBytes = permBytes
            ShapeBytes = shapeBytes
            ValidityBytes = validityBytes
            NativeTables = nativeTables
        }

let private parseRuntimeExtension (c: Cursor) (segs: SnapSegment[]) : SnapResult<SnapRuntimeExtension option> =
    if rem c <= 0L then SnapOk None
    else
        match readU8C c "runtimeExtension.present" with
        | SnapErr e -> SnapErr e
        | SnapOk 0uy -> SnapOk None
        | SnapOk _ ->
            match readI32C c "funcTable.count" with
            | SnapErr e -> SnapErr e
            | SnapOk funcCount ->
                if funcCount < 0 then SnapErr "invalid funcTable count"
                else
                    match readByteArrayC c "funcTable.bytes" with
                    | SnapErr e -> SnapErr e
                    | SnapOk funcBytes ->
                        if uint64 funcBytes.Length <> uint64 funcCount * 8UL then
                            SnapErr "funcTable byte length mismatch"
                        else
                            match parseRuntimeImage c with
                            | SnapErr e -> SnapErr e
                            | SnapOk rtImage ->
                            match readCountC c 16L "thunks" with
                            | SnapErr e -> SnapErr e
                            | SnapOk thunkCount ->
                                let thunks = Array.zeroCreate<SnapThunk> thunkCount
                                let mutable err = None
                                let mutable i = 0
                                while err.IsNone && i < thunkCount do
                                    match readStringC c "thunk.label" with
                                    | SnapErr e -> err <- Some e
                                    | SnapOk label ->
                                    match readU32C c "thunk.segIdx" with
                                    | SnapErr e -> err <- Some e
                                    | SnapOk segIdx ->
                                    match readU64C c "thunk.offset" with
                                    | SnapErr e -> err <- Some e
                                    | SnapOk off ->
                                        match checkSegLocation segs segIdx off 1UL "thunk" with
                                        | Some e -> err <- Some e
                                        | None ->
                                            thunks.[i] <- { Label = label; EntryValue = segs.[int segIdx].ExecBase + off }
                                    i <- i + 1
                                match err with
                                | Some e -> SnapErr e
                                | None ->
                                    SnapOk (Some {
                                        FuncTableCount = funcCount
                                        FuncTableBytes = funcBytes
                                        RuntimeImage = rtImage
                                        Thunks = thunks
                                    })

/// Parse a BLV4SNAP binary image in pure F# with strict bounds checking on
/// every header field, offset, length, segment, relocation, import slot,
/// builtin, and optional runtime extension.
let parseSnapshot (bytes: byte[]) : SnapResult<SnapImage> =
    if bytes.Length < 56 then
        SnapErr "snapshot too small for BLV4SNAP header"
    elif not (matchesAscii bytes 0 snapMagic) then
        SnapErr "bad snapshot magic (expected BLV4SNAP)"
    else
        let c = { Data = bytes; Limit = int64 bytes.Length; Pos = 8L }
        match readU32C c "header.version" with
        | SnapErr e -> SnapErr e
        | SnapOk version ->
            if version < minSupportedVersion || version > maxSupportedVersion then
                SnapErr ("unsupported BLV4SNAP version " + fmtU64 (uint64 version) + " (expected 14 or 15)")
            else
            match readI64C c "header.createdUnix" with
            | SnapErr e -> SnapErr e
            | SnapOk createdUnix ->
            match need c 32L "header.sourceHash" with
            | Some e -> SnapErr e
            | None ->
                let sourceHash = copySlice bytes (int c.Pos) 32
                c.Pos <- c.Pos + 32L
                match readCountC c 16L "segments" with
                | SnapErr e -> SnapErr e
                | SnapOk segCount ->
                    let segBases = Array.zeroCreate<uint64> segCount
                    let segSizes = Array.zeroCreate<uint64> segCount
                    let mutable err = None
                    let mutable i = 0
                    while err.IsNone && i < segCount do
                        match readU64C c "segment.execBase" with
                        | SnapErr e -> err <- Some e
                        | SnapOk execBase ->
                        match readU64C c "segment.usedSize" with
                        | SnapErr e -> err <- Some e
                        | SnapOk usedSize ->
                            if execBase = 0UL then
                                err <- Some "segment execBase is zero"
                            elif execBase % uint64 pageSize <> 0UL then
                                err <- Some "segment execBase is not page-aligned"
                            elif usedSize > uint64 (rem c) then
                                err <- Some "segment usedSize exceeds snapshot length"
                            else
                                segBases.[i] <- execBase
                                segSizes.[i] <- usedSize
                        i <- i + 1
                    match err with
                    | Some e -> SnapErr e
                    | None ->
                        let mutable codeAt = pageAlign64 c.Pos
                        let segOffsets = Array.zeroCreate<int64> segCount
                        let mutable overflow = false
                        for j = 0 to segCount - 1 do
                            if not overflow then
                                if codeAt > c.Limit then overflow <- true
                                else
                                    segOffsets.[j] <- codeAt
                                    let padded = pageAlign64 (int64 segSizes.[j])
                                    if padded < 0L || padded > c.Limit - codeAt then overflow <- true
                                    else codeAt <- codeAt + padded
                        if overflow || codeAt > c.Limit then
                            SnapErr "truncated snapshot in page-aligned segment code"
                        else
                            let segs = Array.zeroCreate<SnapSegment> segCount
                            for j = 0 to segCount - 1 do
                                let code = copySlice bytes (int segOffsets.[j]) (int segSizes.[j])
                                segs.[j] <- { ExecBase = segBases.[j]; UsedSize = segSizes.[j]; Code = code }
                            c.Pos <- codeAt
                            // Relocations
                            match readCountC c 26L "relocations" with
                            | SnapErr e -> SnapErr e
                            | SnapOk relocCount ->
                                let relocs = Array.zeroCreate<SnapReloc> relocCount
                                let mutable rErr = None
                                let mutable r = 0
                                while rErr.IsNone && r < relocCount do
                                    match need c 26L "relocation" with
                                    | Some e -> rErr <- Some e
                                    | None ->
                                        let p = int c.Pos
                                        let kind = rdU8 bytes p
                                        let siteKind = rdU8 bytes (p + 1)
                                        let srcSeg = rdU32 bytes (p + 2)
                                        let srcOff = rdU64 bytes (p + 6)
                                        let tgtSeg = rdI32 bytes (p + 14)
                                        let tgtOff = rdU64 bytes (p + 18)
                                        c.Pos <- c.Pos + 26L
                                        if kind <> relocKindLegacyMovabs && kind <> relocKindRecordedSite then
                                            rErr <- Some "invalid relocation kind"
                                        elif siteKind > siteKindImm64 then
                                            rErr <- Some "invalid relocation siteKind"
                                        else
                                            let minW = if kind = relocKindLegacyMovabs then 8UL else 1UL
                                            match checkSegLocation segs srcSeg srcOff minW "relocation source" with
                                            | Some e -> rErr <- Some e
                                            | None ->
                                                if tgtSeg >= 0 then
                                                    match checkSegLocation segs (uint32 tgtSeg) tgtOff 1UL "relocation target" with
                                                    | Some e -> rErr <- Some e
                                                    | None ->
                                                        relocs.[r] <- {
                                                            Kind = kind
                                                            SiteKind = siteKind
                                                            SourceSeg = srcSeg
                                                            SourceOff = srcOff
                                                            TargetSeg = tgtSeg
                                                            TargetOff = tgtOff
                                                        }
                                                elif tgtSeg = -1 then
                                                    relocs.[r] <- {
                                                        Kind = kind
                                                        SiteKind = siteKind
                                                        SourceSeg = srcSeg
                                                        SourceOff = srcOff
                                                        TargetSeg = tgtSeg
                                                        TargetOff = tgtOff
                                                    }
                                                else
                                                    rErr <- Some "invalid relocation target segment"
                                    r <- r + 1
                                match rErr with
                                | Some e -> SnapErr e
                                | None ->
                                // Import slots
                                match readCountC c 8L "importSlots" with
                                | SnapErr e -> SnapErr e
                                | SnapOk slotCount ->
                                    let slots = Array.zeroCreate<SnapImportSlot> slotCount
                                    let mutable sErr = None
                                    let mutable s = 0
                                    while sErr.IsNone && s < slotCount do
                                        match readStringC c "importSlot.key" with
                                        | SnapErr e -> sErr <- Some e
                                        | SnapOk key ->
                                        match readU32C c "importSlot.slot" with
                                        | SnapErr e -> sErr <- Some e
                                        | SnapOk idx ->
                                            if idx > uint32 2147483647 then
                                                sErr <- Some "importSlot index exceeds int32 range"
                                            else
                                                slots.[s] <- { Key = key; Slot = int idx }
                                        s <- s + 1
                                    match sErr with
                                    | Some e -> SnapErr e
                                    | None ->
                                    // Compile-time addresses (6 * i64 = 48 bytes)
                                    match need c 48L "compileTimeAddrs" with
                                    | Some e -> SnapErr e
                                    | None ->
                                        let cp = int c.Pos
                                        let ct = {
                                            IcSlowGet = rdI64 bytes cp
                                            TypeError = rdI64 bytes (cp + 8)
                                            GcTrampoline = rdI64 bytes (cp + 16)
                                            FnApply = rdI64 bytes (cp + 24)
                                            ToPrimString = rdI64 bytes (cp + 32)
                                            ToPrimNumber = rdI64 bytes (cp + 40)
                                        }
                                        c.Pos <- c.Pos + 48L
                                        // Builtins
                                        match readCountC c 18L "builtins" with
                                        | SnapErr e -> SnapErr e
                                        | SnapOk builtinCount ->
                                            let builtins = Array.zeroCreate<SnapBuiltin> builtinCount
                                            let mutable bErr = None
                                            let mutable b = 0
                                            while bErr.IsNone && b < builtinCount do
                                                match readStringC c "builtin.name" with
                                                | SnapErr e -> bErr <- Some e
                                                | SnapOk name ->
                                                match need c 18L "builtin.meta" with
                                                | Some e -> bErr <- Some e
                                                | None ->
                                                    let bp = int c.Pos
                                                    let paramCount = rdU32 bytes bp
                                                    let isManaged = rdU8 bytes (bp + 4) <> 0uy
                                                    let mode = rdU8 bytes (bp + 5)
                                                    let segIdx = rdU32 bytes (bp + 6)
                                                    let off = rdU64 bytes (bp + 10)
                                                    c.Pos <- c.Pos + 18L
                                                    if segIdx <> sentinelManaged && segIdx <> sentinelOutside then
                                                        match checkSegLocation segs segIdx off 1UL "builtin" with
                                                        | Some e -> bErr <- Some e
                                                        | None ->
                                                            builtins.[b] <- {
                                                                Name = name
                                                                ParamCount = int paramCount
                                                                IsManaged = isManaged
                                                                Mode = mode
                                                                SegmentIdx = segIdx
                                                                Offset = off
                                                            }
                                                    else
                                                        builtins.[b] <- {
                                                            Name = name
                                                            ParamCount = int paramCount
                                                            IsManaged = isManaged
                                                            Mode = mode
                                                            SegmentIdx = segIdx
                                                            Offset = off
                                                        }
                                                b <- b + 1
                                            match bErr with
                                            | Some e -> SnapErr e
                                            | None ->
                                            match parseRuntimeExtension c segs with
                                            | SnapErr e -> SnapErr e
                                            | SnapOk rtExt ->
                                                SnapOk {
                                                    Header = {
                                                        Version = version
                                                        CreatedUnix = createdUnix
                                                        SourceHash = sourceHash
                                                        SegmentCount = segCount
                                                    }
                                                    Segments = segs
                                                    Relocations = relocs
                                                    ImportSlots = slots
                                                    CompileTimeAddrs = ct
                                                    Builtins = builtins
                                                    RuntimeExtension = rtExt
                                                }

// ============================================================================
// Inspection helpers
// ============================================================================

let findThunk (image: SnapImage) (label: string) : SnapThunk option =
    match image.RuntimeExtension with
    | None -> None
    | Some ext ->
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < ext.Thunks.Length do
            if ext.Thunks.[i].Label = label then found <- Some ext.Thunks.[i]
            i <- i + 1
        found

let findImportSlot (image: SnapImage) (key: string) : SnapImportSlot option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < image.ImportSlots.Length do
        if image.ImportSlots.[i].Key = key then found <- Some image.ImportSlots.[i]
        i <- i + 1
    found

let summarizeImage (image: SnapImage) : ImageSummary =
    let mutable totalBytes = 0L
    for i = 0 to image.Segments.Length - 1 do
        totalBytes <- totalBytes + int64 image.Segments.[i].UsedSize
    let hasExt, funcCount, thunkCount, hasDispatch, dispatchVa =
        match image.RuntimeExtension with
        | None -> false, 0, 0, false, 0UL
        | Some ext ->
            match findThunk image engineDispatchLabel with
            | Some t -> true, ext.FuncTableCount, ext.Thunks.Length, true, t.EntryValue
            | None -> true, ext.FuncTableCount, ext.Thunks.Length, false, 0UL
    {
        Version = image.Header.Version
        SegmentCount = image.Segments.Length
        TotalCodeBytes = totalBytes
        RelocCount = image.Relocations.Length
        ImportSlotCount = image.ImportSlots.Length
        BuiltinCount = image.Builtins.Length
        HasRuntimeExtension = hasExt
        FuncTableCount = funcCount
        ThunkCount = thunkCount
        HasEngineDispatch = hasDispatch
        EngineDispatchVa = dispatchVa
    }

let formatSummary (s: ImageSummary) : string =
    "v" + fmtU64 (uint64 s.Version)
    + " segs=" + fmtInt (int64 s.SegmentCount)
    + " code=" + fmtInt s.TotalCodeBytes
    + " relocs=" + fmtInt (int64 s.RelocCount)
    + " slots=" + fmtInt (int64 s.ImportSlotCount)
    + " builtins=" + fmtInt (int64 s.BuiltinCount)
    + " thunks=" + fmtInt (int64 s.ThunkCount)
    + (if s.HasEngineDispatch then " dispatch=ok" else " dispatch=missing")

let inspectImage (bytes: byte[]) : SnapResult<ImageSummary> =
    match parseSnapshot bytes with
    | SnapErr e -> SnapErr e
    | SnapOk img -> SnapOk (summarizeImage img)

// ============================================================================
// Pure-F# x86-64 relocation patcher (matches X64Masm.PatchSite)
// ============================================================================

let relocateVa (savedSegments: SnapSegment[]) (newBases: uint64[]) (va: uint64) : uint64 =
    if va = 0UL then 0UL
    else
        let mutable out = va
        let mutable found = false
        let mutable i = 0
        while not found && i < savedSegments.Length && i < newBases.Length do
            let segBase = savedSegments.[i].ExecBase
            let segEnd = segBase + savedSegments.[i].UsedSize
            if va >= segBase && va < segEnd then
                out <- newBases.[i] + (va - segBase)
                found <- true
            i <- i + 1
        out

/// Patch a single BLV4SNAP relocation inside `sourceBytes` assuming the source
/// segment is now placed at `newSourceBase` and target segments are at `newTargetBases`.
/// Matches X64Masm.PatchSite:
///   - Kind = 0 (legacy movabs imm64): uint64 LE at SourceOff
///   - Kind = 1, SiteKind = 0 (ShortBranch): rel8 = target - (siteVa + 1) at SourceOff
///   - Kind = 1, SiteKind = 1 (LongBranch): rel32 = target - (siteVa + 4) at SourceOff
///   - Kind = 1, SiteKind = 2 (AddressOf / RIP-rel): rel32 = target - (siteVa + 4) at SourceOff
///   - Kind = 1, SiteKind = 3 (Imm64): uint64 LE at SourceOff + 2
let patchRelocation
    (reloc: SnapReloc)
    (sourceBytes: byte[])
    (newSourceBase: uint64)
    (newTargetBases: uint64[])
    : SnapResult<unit> =
    if reloc.TargetSeg >= 0 && int reloc.TargetSeg >= newTargetBases.Length then
        SnapErr "relocation target segment out of range"
    elif reloc.TargetSeg < -1 then
        SnapErr "relocation target segment invalid"
    else
        let targetVa =
            if reloc.TargetSeg >= 0 then newTargetBases.[int reloc.TargetSeg] + reloc.TargetOff
            else reloc.TargetOff
        let off = int reloc.SourceOff
        if reloc.SourceOff > uint64 sourceBytes.Length || off < 0 then
            SnapErr "relocation source offset out of range"
        elif reloc.Kind = relocKindLegacyMovabs then
            if reloc.TargetSeg < 0 then SnapOk ()
            elif off + 8 > sourceBytes.Length then
                SnapErr "legacy movabs relocation truncated"
            else
                wrU64 sourceBytes off targetVa
                SnapOk ()
        elif reloc.Kind = relocKindRecordedSite then
            let siteVa = newSourceBase + reloc.SourceOff
            match reloc.SiteKind with
            | 0uy ->
                if off + 1 > sourceBytes.Length then SnapErr "ShortBranch relocation truncated"
                else
                    let rel = int64 targetVa - int64 (siteVa + 1UL)
                    if rel < -128L || rel > 127L then SnapErr "ShortBranch relocation out of rel8 range"
                    else
                        sourceBytes.[off] <- byte (sbyte rel)
                        SnapOk ()
            | 1uy | 2uy ->
                if off + 4 > sourceBytes.Length then SnapErr "rel32 relocation truncated"
                else
                    let rel = int64 targetVa - int64 (siteVa + 4UL)
                    if rel < -2147483648L || rel > 2147483647L then SnapErr "rel32 relocation out of range"
                    else
                        wrI32 sourceBytes off (int32 rel)
                        SnapOk ()
            | 3uy ->
                if off + 10 > sourceBytes.Length then SnapErr "Imm64 relocation truncated"
                else
                    wrU64 sourceBytes (off + 2) targetVa
                    SnapOk ()
            | _ -> SnapErr "unknown relocation SiteKind"
        else SnapErr "unknown relocation Kind"

let patchAllRelocations (relocs: SnapReloc[]) (segments: SnapSegment[]) (newBases: uint64[]) : SnapResult<int> =
    if segments.Length <> newBases.Length then
        SnapErr "newBases length does not match segment count"
    else
        let mutable err = None
        let mutable patched = 0
        let mutable i = 0
        while err.IsNone && i < relocs.Length do
            let r = relocs.[i]
            let srcIdx = int r.SourceSeg
            if srcIdx < 0 || srcIdx >= segments.Length then
                err <- Some "relocation source segment out of range"
            else
                match patchRelocation r segments.[srcIdx].Code newBases.[srcIdx] newBases with
                | SnapErr e -> err <- Some e
                | SnapOk () -> patched <- patched + 1
            i <- i + 1
        match err with
        | Some e -> SnapErr e
        | None -> SnapOk patched

// ============================================================================
// Pure-F# ring-3 ImportSlots syscall trampoline generator
// ============================================================================

/// Emit exact 8-byte x86-64 trampoline:
///   mov eax, <slotId>   ; B8 <imm32 LE>
///   syscall             ; 0F 05
///   ret                 ; C3
let emitSyscallTrampoline (slotId: int) : byte[] =
    let stub = Array.zeroCreate<byte> syscallTrampolineSize
    stub.[0] <- 0xB8uy
    stub.[1] <- byte (slotId &&& 0xFF)
    stub.[2] <- byte ((slotId >>> 8) &&& 0xFF)
    stub.[3] <- byte ((slotId >>> 16) &&& 0xFF)
    stub.[4] <- byte ((slotId >>> 24) &&& 0xFF)
    stub.[5] <- 0x0Fuy
    stub.[6] <- 0x05uy
    stub.[7] <- 0xC3uy
    stub

/// Pack one 8-byte syscall trampoline per import slot into a page-aligned RX
/// buffer (unused tail filled with INT3 = 0xCC) and return (pageBytes, entries)
/// where each entry is (slotIndex, trampolineVa) to install at
/// importSlotsTableBase + slotIndex * 8.
let buildTrampolinePage (slots: SnapImportSlot[]) (trampolineBaseVa: int64) : byte[] * (int * int64)[] =
    let rawSize = max 1 (slots.Length * syscallTrampolineSize)
    let pageLen = int (pageAlign64 (int64 rawSize))
    let page = Array.create pageLen 0xCCuy
    let mappings = Array.zeroCreate<int * int64> slots.Length
    for i = 0 to slots.Length - 1 do
        let slot = slots.[i]
        let off = i * syscallTrampolineSize
        let stub = emitSyscallTrampoline slot.Slot
        for k = 0 to syscallTrampolineSize - 1 do
            page.[off + k] <- stub.[k]
        mappings.[i] <- (slot.Slot, trampolineBaseVa + int64 off)
    page, mappings

// ============================================================================
// Pure-F# math helpers for libm:* import slots
// ============================================================================

let private dNaN = System.Double.NaN
let private dInf = System.Double.PositiveInfinity

let private fSqrt (x: float) = sqrt x

let private fFloor (x: float) : float =
    if System.Double.IsNaN x || System.Double.IsInfinity x then x
    elif x >= 4503599627370496.0 || x <= -4503599627370496.0 then x
    else
        let n = int64 x
        let f = float n
        if f > x then f - 1.0 else f

let private fCeil (x: float) : float =
    if System.Double.IsNaN x || System.Double.IsInfinity x then x
    elif x >= 4503599627370496.0 || x <= -4503599627370496.0 then x
    else
        let n = int64 x
        let f = float n
        if f < x then f + 1.0 else f

let private fRound (x: float) : float =
    if System.Double.IsNaN x || System.Double.IsInfinity x then x
    else round x

let private fFmod (x: float) (y: float) : float =
    if System.Double.IsNaN x || System.Double.IsNaN y || System.Double.IsInfinity x || y = 0.0 then dNaN
    elif System.Double.IsInfinity y then x
    else
        let q = x / y
        let t = float (int64 q)
        x - t * y

let private fExp (x: float) : float =
    if System.Double.IsNaN x then dNaN
    elif x >= 709.782712893384 then dInf
    elif x <= -745.1332191019412 then 0.0
    elif x = 0.0 then 1.0
    else Rbt.Stdlib.Trig.pow 2.71828182845904523536 x

let private fLog (x: float) : float =
    if System.Double.IsNaN x || x < 0.0 then dNaN
    elif x = 0.0 then -dInf
    elif System.Double.IsInfinity x then dInf
    elif x = 1.0 then 0.0
    else
        let mutable m = x
        let mutable e = 0
        while m < 0.7071067811865476 do
            m <- m * 2.0
            e <- e - 1
        while m > 1.4142135623730951 do
            m <- m * 0.5
            e <- e + 1
        let t = (m - 1.0) / (m + 1.0)
        let z = t * t
        let mutable p = 1.0 / 21.0
        for i = 9 downto 0 do
            p <- 1.0 / float (2 * i + 1) + z * p
        float e * 0.69314718055994530942 + 2.0 * t * p

let private fLog2 (x: float) : float = fLog x * 1.44269504088896340736
let private fLog10 (x: float) : float = fLog x * 0.43429448190325182765

let private fTan (x: float) : float =
    let c = Rbt.Stdlib.Trig.cos x
    if c = 0.0 then dInf else Rbt.Stdlib.Trig.sin x / c

let private fAsin (x: float) : float =
    if x < -1.0 || x > 1.0 || System.Double.IsNaN x then dNaN
    else Rbt.Stdlib.Trig.atan2 x (sqrt ((1.0 - x) * (1.0 + x)))

let private fAtan (x: float) : float = Rbt.Stdlib.Trig.atan2 x 1.0

let private fHypot (x: float) (y: float) : float =
    let ax = abs x
    let ay = abs y
    if System.Double.IsInfinity ax || System.Double.IsInfinity ay then dInf
    elif System.Double.IsNaN ax || System.Double.IsNaN ay then dNaN
    else
        let hi = if ax > ay then ax else ay
        if hi = 0.0 then 0.0
        else
            let lo = if ax > ay then ay else ax
            let r = lo / hi
            hi * sqrt (1.0 + r * r)

let private fCbrt (x: float) : float =
    if x = 0.0 || System.Double.IsNaN x || System.Double.IsInfinity x then x
    elif x < 0.0 then -Rbt.Stdlib.Trig.pow (-x) (1.0 / 3.0)
    else Rbt.Stdlib.Trig.pow x (1.0 / 3.0)

let private fSinh (x: float) : float =
    let ex = fExp x
    let em = fExp (-x)
    (ex - em) * 0.5

let private fCosh (x: float) : float =
    let ex = fExp x
    let em = fExp (-x)
    (ex + em) * 0.5

let private fTanh (x: float) : float =
    if x > 20.0 then 1.0
    elif x < -20.0 then -1.0
    else
        let e2 = fExp (2.0 * x)
        (e2 - 1.0) / (e2 + 1.0)

let private fExpm1 (x: float) : float =
    if abs x < 1e-5 then
        x + 0.5 * x * x + (x * x * x) / 6.0
    else
        fExp x - 1.0

let private fLog1p (x: float) : float =
    if x < -1.0 || System.Double.IsNaN x then dNaN
    elif x = -1.0 then -dInf
    elif abs x < 1e-5 then
        let x2 = x * x
        x - 0.5 * x2 + (x2 * x) / 3.0 - (x2 * x2) * 0.25
    else fLog (1.0 + x)

let private fAsinh (x: float) : float =
    if x < 0.0 then -fLog (-x + sqrt (x * x + 1.0))
    else fLog (x + sqrt (x * x + 1.0))

let private fAcosh (x: float) : float =
    if x < 1.0 then dNaN else fLog (x + sqrt (x * x - 1.0))

let private fAtanh (x: float) : float =
    if x < -1.0 || x > 1.0 then dNaN
    elif x = 1.0 then dInf
    elif x = -1.0 then -dInf
    else 0.5 * fLog ((1.0 + x) / (1.0 - x))

let private d2b (x: float) : int64 = System.BitConverter.DoubleToInt64Bits x
let private b2d (b: int64) : float = System.BitConverter.Int64BitsToDouble b

let private tryDispatchLibm (name: string) (a0: int64) (a1: int64) : int64 option =
    let x = b2d a0
    let y = b2d a1
    match name with
    | "sin" -> Some (d2b (Rbt.Stdlib.Trig.sin x))
    | "cos" -> Some (d2b (Rbt.Stdlib.Trig.cos x))
    | "tan" -> Some (d2b (fTan x))
    | "asin" -> Some (d2b (fAsin x))
    | "acos" -> Some (d2b (Rbt.Stdlib.Trig.acos x))
    | "atan" -> Some (d2b (fAtan x))
    | "atan2" -> Some (d2b (Rbt.Stdlib.Trig.atan2 x y))
    | "exp" -> Some (d2b (fExp x))
    | "expm1" -> Some (d2b (fExpm1 x))
    | "log" -> Some (d2b (fLog x))
    | "log1p" -> Some (d2b (fLog1p x))
    | "log2" -> Some (d2b (fLog2 x))
    | "log10" -> Some (d2b (fLog10 x))
    | "pow" -> Some (d2b (Rbt.Stdlib.Trig.pow x y))
    | "sqrt" -> Some (d2b (fSqrt x))
    | "cbrt" -> Some (d2b (fCbrt x))
    | "hypot" -> Some (d2b (fHypot x y))
    | "floor" -> Some (d2b (fFloor x))
    | "ceil" -> Some (d2b (fCeil x))
    | "round" -> Some (d2b (fRound x))
    | "fmod" -> Some (d2b (fFmod x y))
    | "sinh" -> Some (d2b (fSinh x))
    | "cosh" -> Some (d2b (fCosh x))
    | "tanh" -> Some (d2b (fTanh x))
    | "asinh" -> Some (d2b (fAsinh x))
    | "acosh" -> Some (d2b (fAcosh x))
    | "atanh" -> Some (d2b (fAtanh x))
    | _ -> None

// ============================================================================
// Per-tab immutable buffer handle table & host syscall dispatcher
// ============================================================================

type BufEntry = {
    Data: byte[]
    mutable RefCount: int
}

type BufBuilder = {
    mutable Data: byte[]
    mutable Len: int
}

type VmHostHooks = {
    EngineQuery: int64 -> int64 -> int64 -> int64 -> int64
    NowMs: unit -> int64
    FetchMessageChain: int64 -> int64 -> int64 -> int64 -> int64
    FetchBodyRetain: int64 -> int64
    FetchBodyRelease: int64 -> int64
    ReadGuestString: int64 -> byte[] option
    OnUnimplemented: int -> string -> unit
}

let defaultHooks : VmHostHooks = {
    EngineQuery = fun _ _ _ _ -> -1L
    NowMs = fun () -> 0L
    FetchMessageChain = fun _ _ _ _ -> -1L
    FetchBodyRetain = fun _ -> 0L
    FetchBodyRelease = fun _ -> 0L
    ReadGuestString = fun _ -> None
    OnUnimplemented = fun _ _ -> ()
}

[<Literal>]
let private initialTableCap = 64

type VmDispatcher = {
    Hooks: VmHostHooks
    mutable SlotKeys: string[]
    mutable Buffers: BufEntry option[]
    mutable NextBufId: int
    mutable Builders: BufBuilder option[]
    mutable NextBuilderId: int
    mutable LastError: string
    mutable UnimplementedCount: int
}

let createDispatcher (hooks: VmHostHooks) (slots: SnapImportSlot[]) : VmDispatcher =
    let mutable maxSlot = -1
    for i = 0 to slots.Length - 1 do
        if slots.[i].Slot > maxSlot then maxSlot <- slots.[i].Slot
    let keyTable = Array.create (maxSlot + 1) ""
    for i = 0 to slots.Length - 1 do
        if slots.[i].Slot >= 0 then
            keyTable.[slots.[i].Slot] <- slots.[i].Key
    {
        Hooks = hooks
        SlotKeys = keyTable
        Buffers = Array.create initialTableCap None
        NextBufId = 1
        Builders = Array.create initialTableCap None
        NextBuilderId = 1
        LastError = ""
        UnimplementedCount = 0
    }

let private ensureBufSlot (d: VmDispatcher) (id: int) =
    if id >= d.Buffers.Length then
        let mutable nextLen = d.Buffers.Length * 2
        while nextLen <= id do nextLen <- nextLen * 2
        let grown = Array.create nextLen None
        for i = 0 to d.Buffers.Length - 1 do grown.[i] <- d.Buffers.[i]
        d.Buffers <- grown

let private ensureBuilderSlot (d: VmDispatcher) (id: int) =
    if id >= d.Builders.Length then
        let mutable nextLen = d.Builders.Length * 2
        while nextLen <= id do nextLen <- nextLen * 2
        let grown = Array.create nextLen None
        for i = 0 to d.Builders.Length - 1 do grown.[i] <- d.Builders.[i]
        d.Builders <- grown

let bufFromBytes (d: VmDispatcher) (data: byte[]) : int =
    let id = d.NextBufId
    d.NextBufId <- id + 1
    ensureBufSlot d id
    let copy = copySlice data 0 data.Length
    d.Buffers.[id] <- Some { Data = copy; RefCount = 1 }
    id

let bufTryGetBytes (d: VmDispatcher) (id: int) : byte[] option =
    if id <= 0 || id >= d.Buffers.Length then None
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 -> Some (copySlice e.Data 0 e.Data.Length)
        | _ -> None

let bufLength (d: VmDispatcher) (id: int) : int =
    if id <= 0 || id >= d.Buffers.Length then 0
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 -> e.Data.Length
        | _ -> 0

let bufU8 (d: VmDispatcher) (id: int) (offset: int) : int =
    if id <= 0 || id >= d.Buffers.Length || offset < 0 then 0
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 && offset < e.Data.Length -> int e.Data.[offset]
        | _ -> 0

let bufRetain (d: VmDispatcher) (id: int) : bool =
    if id <= 0 || id >= d.Buffers.Length then false
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 ->
            e.RefCount <- e.RefCount + 1
            true
        | _ -> false

let bufRelease (d: VmDispatcher) (id: int) : bool =
    if id <= 0 || id >= d.Buffers.Length then false
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 ->
            e.RefCount <- e.RefCount - 1
            if e.RefCount = 0 then d.Buffers.[id] <- None
            true
        | _ -> false

let bufSlice (d: VmDispatcher) (id: int) (offset: int) (length: int) : int =
    if id <= 0 || id >= d.Buffers.Length || offset < 0 || length < 0 then 0
    else
        match d.Buffers.[id] with
        | Some e when e.RefCount > 0 ->
            let avail = e.Data.Length - offset
            if avail < 0 then 0
            else
                let n = if length < avail then length else avail
                let sub = copySlice e.Data offset n
                let newId = d.NextBufId
                d.NextBufId <- newId + 1
                ensureBufSlot d newId
                d.Buffers.[newId] <- Some { Data = sub; RefCount = 1 }
                newId
        | _ -> 0

let bufAppend (d: VmDispatcher) (leftId: int) (rightId: int) : int =
    if leftId <= 0 || leftId >= d.Buffers.Length || rightId <= 0 || rightId >= d.Buffers.Length then 0
    else
        match d.Buffers.[leftId], d.Buffers.[rightId] with
        | Some l, Some r when l.RefCount > 0 && r.RefCount > 0 ->
            let combined = Array.zeroCreate<byte> (l.Data.Length + r.Data.Length)
            for i = 0 to l.Data.Length - 1 do combined.[i] <- l.Data.[i]
            for i = 0 to r.Data.Length - 1 do combined.[l.Data.Length + i] <- r.Data.[i]
            let newId = d.NextBufId
            d.NextBufId <- newId + 1
            ensureBufSlot d newId
            d.Buffers.[newId] <- Some { Data = combined; RefCount = 1 }
            newId
        | _ -> 0

let bufBuilderBegin (d: VmDispatcher) : int =
    let id = d.NextBuilderId
    d.NextBuilderId <- id + 1
    ensureBuilderSlot d id
    d.Builders.[id] <- Some { Data = Array.zeroCreate<byte> 64; Len = 0 }
    id

let private builderGrow (b: BufBuilder) (extra: int) =
    let needLen = b.Len + extra
    if needLen > b.Data.Length then
        let mutable nextCap = if b.Data.Length < 64 then 64 else b.Data.Length * 2
        while nextCap < needLen do nextCap <- nextCap * 2
        let grown = Array.zeroCreate<byte> nextCap
        for i = 0 to b.Len - 1 do grown.[i] <- b.Data.[i]
        b.Data <- grown

let bufBuilderByte (d: VmDispatcher) (builderId: int) (value: int) : bool =
    if builderId <= 0 || builderId >= d.Builders.Length then false
    else
        match d.Builders.[builderId] with
        | Some b ->
            builderGrow b 1
            b.Data.[b.Len] <- byte (value &&& 0xFF)
            b.Len <- b.Len + 1
            true
        | None -> false

let bufBuilderCodeUnit (d: VmDispatcher) (builderId: int) (codeUnit: int) : bool =
    if builderId <= 0 || builderId >= d.Builders.Length then false
    else
        match d.Builders.[builderId] with
        | Some b ->
            let u = codeUnit &&& 0xFFFF
            if u < 0x80 then
                builderGrow b 1
                b.Data.[b.Len] <- byte u
                b.Len <- b.Len + 1
            elif u < 0x800 then
                builderGrow b 2
                b.Data.[b.Len] <- byte (0xC0 ||| (u >>> 6))
                b.Data.[b.Len + 1] <- byte (0x80 ||| (u &&& 0x3F))
                b.Len <- b.Len + 2
            else
                builderGrow b 3
                b.Data.[b.Len] <- byte (0xE0 ||| (u >>> 12))
                b.Data.[b.Len + 1] <- byte (0x80 ||| ((u >>> 6) &&& 0x3F))
                b.Data.[b.Len + 2] <- byte (0x80 ||| (u &&& 0x3F))
                b.Len <- b.Len + 3
            true
        | None -> false

let bufBuilderCommit (d: VmDispatcher) (builderId: int) : int =
    if builderId <= 0 || builderId >= d.Builders.Length then 0
    else
        match d.Builders.[builderId] with
        | Some b ->
            d.Builders.[builderId] <- None
            let payload = copySlice b.Data 0 b.Len
            let newId = d.NextBufId
            d.NextBufId <- newId + 1
            ensureBufSlot d newId
            d.Buffers.[newId] <- Some { Data = payload; RefCount = 1 }
            newId
        | None -> 0

let bufBuilderAbort (d: VmDispatcher) (builderId: int) : bool =
    if builderId <= 0 || builderId >= d.Builders.Length then false
    else
        match d.Builders.[builderId] with
        | Some _ ->
            d.Builders.[builderId] <- None
            true
        | None -> false

let private recordUnimplemented (d: VmDispatcher) (slotId: int) (key: string) : int64 =
    d.UnimplementedCount <- d.UnimplementedCount + 1
    d.LastError <- "unimplemented import slot " + fmtInt (int64 slotId) + ": " + key
    d.Hooks.OnUnimplemented slotId key
    -1L

/// Dispatch a ring-3 ImportSlots syscall by slot index. Never panics on unknown
/// or unimplemented slots: records a diagnostic and returns -1L.
let dispatchSyscall (d: VmDispatcher) (slotId: int) (a0: int64) (a1: int64) (a2: int64) (a3: int64) : int64 =
    if slotId < 0 || slotId >= d.SlotKeys.Length then
        recordUnimplemented d slotId "<out-of-range>"
    else
        let rawKey = d.SlotKeys.[slotId]
        if rawKey = "" then
            recordUnimplemented d slotId "<empty>"
        elif strStartsWith rawKey "libm:" then
            let name = strAfterPrefix rawKey "libm:"
            match tryDispatchLibm name a0 a1 with
            | Some bits -> bits
            | None -> recordUnimplemented d slotId rawKey
        else
            let key = strAfterPrefix rawKey "managed:"
            match key with
            | "browser_engine_query" -> d.Hooks.EngineQuery a0 a1 a2 a3
            | "browser_buffer_from_string" ->
                match d.Hooks.ReadGuestString a0 with
                | Some bytes -> int64 (bufFromBytes d bytes)
                | None -> 0L
            | "browser_buffer_length" -> int64 (bufLength d (int a0))
            | "browser_buffer_u8" -> int64 (bufU8 d (int a0) (int a1))
            | "browser_buffer_retain" -> if bufRetain d (int a0) then 1L else 0L
            | "browser_buffer_slice" -> int64 (bufSlice d (int a0) (int a1) (int a2))
            | "browser_buffer_append" -> int64 (bufAppend d (int a0) (int a1))
            | "browser_buffer_release" -> if bufRelease d (int a0) then 1L else 0L
            | "browser_buffer_builder_begin" -> int64 (bufBuilderBegin d)
            | "browser_buffer_builder_code_unit" -> if bufBuilderCodeUnit d (int a0) (int a1) then 1L else 0L
            | "browser_buffer_builder_byte" -> if bufBuilderByte d (int a0) (int a1) then 1L else 0L
            | "browser_buffer_builder_commit" -> int64 (bufBuilderCommit d (int a0))
            | "browser_buffer_builder_abort" -> if bufBuilderAbort d (int a0) then 1L else 0L
            | "browser_host_now_ms"
            | "runtime_host_now_ms"
            | "runtime_host_date_now_ms" -> d.Hooks.NowMs ()
            | "browser_fetch_message_chain" -> d.Hooks.FetchMessageChain a0 a1 a2 a3
            | "browser_fetch_body_retain" -> d.Hooks.FetchBodyRetain a0
            | "browser_fetch_body_release" -> d.Hooks.FetchBodyRelease a0
            | _ ->
                match tryDispatchLibm key a0 a1 with
                | Some bits -> bits
                | None -> recordUnimplemented d slotId rawKey

// ============================================================================
// Boot orchestrator over VmHostOps (bound to UmSandbox by Track A3)
// ============================================================================

/// Parse a BLV4SNAP image, map its code segments RX via `ops`, relocate them to
/// their mapped bases, build and install the ring-3 syscall trampoline page for
/// all ImportSlots, and resolve the `engine-document-dispatch` entry point.
let bootWithOps (ops: VmHostOps) (snapBytes: byte[]) (preferredTrampolineVa: int64) : SnapResult<BootedVm> =
    match parseSnapshot snapBytes with
    | SnapErr e -> SnapErr e
    | SnapOk image ->
        let segCount = image.Segments.Length
        if segCount = 0 then
            SnapErr "snapshot contains no code segments"
        else
            let newBases = Array.zeroCreate<uint64> segCount
            let mutable err = None
            let mutable i = 0
            // Map segments first at their preferred ExecBase (or host-assigned base).
            // If a segment moves from its saved base, relocate before mapping final RX bytes.
            let trampPage, trampMappings = buildTrampolinePage image.ImportSlots preferredTrampolineVa
            match ops.AllocTrampolinePage trampPage with
            | SnapErr e -> SnapErr e
            | SnapOk actualTrampVa ->
                let finalPage, finalMappings =
                    if int64 actualTrampVa = preferredTrampolineVa then trampPage, trampMappings
                    else buildTrampolinePage image.ImportSlots (int64 actualTrampVa)
                let _ = finalPage
                // Record target bases (using saved ExecBase unless host chooses another).
                while err.IsNone && i < segCount do
                    let seg = image.Segments.[i]
                    match ops.MapCodeRx seg.ExecBase seg.Code with
                    | SnapErr e -> err <- Some e
                    | SnapOk mappedBase ->
                        newBases.[i] <- mappedBase
                    i <- i + 1
                match err with
                | Some e -> SnapErr e
                | None ->
                    let mutable moved = false
                    for j = 0 to segCount - 1 do
                        if newBases.[j] <> image.Segments.[j].ExecBase then moved <- true
                    let relocRes =
                        if moved then patchAllRelocations image.Relocations image.Segments newBases
                        else SnapOk 0
                    match relocRes with
                    | SnapErr e -> SnapErr e
                    | SnapOk _ ->
                        // If relocated, write the patched code bytes back to guest RX regions.
                        let mutable wErr = None
                        if moved then
                            let mutable j = 0
                            while wErr.IsNone && j < segCount do
                                match ops.WriteGuestBytes newBases.[j] image.Segments.[j].Code with
                                | SnapErr e -> wErr <- Some e
                                | SnapOk () -> ()
                                j <- j + 1
                        match wErr with
                        | Some e -> SnapErr e
                        | None ->
                            // Install every ImportSlots trampoline VA into the slot table.
                            let mutable sErr = None
                            let mutable s = 0
                            while sErr.IsNone && s < finalMappings.Length do
                                let (slotIdx, stubVa) = finalMappings.[s]
                                match ops.InstallImportSlot slotIdx (uint64 stubVa) with
                                | SnapErr e -> sErr <- Some e
                                | SnapOk () -> ()
                                s <- s + 1
                            match sErr with
                            | Some e -> SnapErr e
                            | None ->
                                let dispatchVa =
                                    match findThunk image engineDispatchLabel with
                                    | Some t -> relocateVa image.Segments newBases t.EntryValue
                                    | None -> 0UL
                                SnapOk {
                                    Image = image
                                    SegmentBases = newBases
                                    TrampolinePageVa = actualTrampVa
                                    TrampolineMappings = finalMappings
                                    DispatchEntryVa = dispatchVa
                                }
