module RjsAbi

// ============================================================================
// Pure rbtc-compatible RJS1 flat little-endian binary ABI codec (v1).
//
// Byte-for-byte mirror of rbt-compiler/js/CompilerWorker/RjsAbi.fs:
//   - Request  ("RJSR", 0x52534A52, version 1, 272-byte header)
//   - Response ("RJSP", 0x50534A52, version 1, 208-byte header)
// Zero reflection, zero Marshal, zero Buffer.BlockCopy, zero Encoding.UTF8.
// Uses int/int64/byte[]/string only so both rbtc and dotnet fsi compile it.
// ============================================================================

[<Literal>]
let RequestMagic = 0x52534A52 // "RJSR"

[<Literal>]
let ResponseMagic = 0x50534A52 // "RJSP"

[<Literal>]
let AbiVersion = 1

[<Literal>]
let RequestHeaderSize = 272

[<Literal>]
let ResponseHeaderSize = 208

// Request kinds
[<Literal>]
let KindClassicScript = 0
[<Literal>]
let KindPageScript = 1
[<Literal>]
let KindEsModuleGraph = 2
[<Literal>]
let KindLazyFunctionBody = 3

// Request flags
[<Literal>]
let ReqFlagDeferFunctionBodies = 1
[<Literal>]
let ReqFlagCacheEntry = 2
[<Literal>]
let ReqFlagEmitActivationStubs = 4
[<Literal>]
let ReqFlagEmitSourcePositions = 8
[<Literal>]
let ReqFlagFailOnUnsupported = 16
[<Literal>]
let ReqFlagStackCacheEnabled = 32
[<Literal>]
let ReqFlagResetCaches = 64

// Response status codes
[<Literal>]
let StatusOk = 0
[<Literal>]
let StatusBadRequest = 1
[<Literal>]
let StatusParseError = 2
[<Literal>]
let StatusModuleError = 3
[<Literal>]
let StatusUnsupportedJsIr = 4
[<Literal>]
let StatusMissingBuiltin = 5
[<Literal>]
let StatusInternalError = 6

// Target architectures
[<Literal>]
let ArchX86_64 = 0
[<Literal>]
let ArchArm64 = 1

// Record sizes (bytes)
[<Literal>]
let ModuleEntrySize = 32
[<Literal>]
let ModuleEdgeSize = 16
[<Literal>]
let BuiltinEntrySize = 24
[<Literal>]
let ImportSlotEntrySize = 16
[<Literal>]
let NameSymbolInSize = 24
[<Literal>]
let WordCacheEntrySize = 16
[<Literal>]
let GlobalIcEntrySize = 16

[<Literal>]
let RelocSize = 24
[<Literal>]
let FuncSlotPatchSize = 32
[<Literal>]
let NameSymbolOutSize = 24
[<Literal>]
let IcSlotPatchSize = 24
[<Literal>]
let ShapeHeaderPatchSize = 32
[<Literal>]
let ShapePropPatchSize = 24
[<Literal>]
let LazyStubMetaSize = 32
[<Literal>]
let CodeBlockPosSize = 24
[<Literal>]
let PosEntrySize = 16
[<Literal>]
let ModuleExportSize = 24

type RjsModuleEntry = {
    Url: string
    BaseUrl: string
    SourceUtf8: byte[]
    SourceId: int
}

type RjsModuleEdge = {
    ImporterIdx: int
    TargetIdx: int
    Specifier: string
}

type RjsBuiltinEntry = {
    Name: string
    Flags: int
    AddressVa: int64
}

type RjsImportSlotEntry = {
    Key: string
    SlotIndex: int
}

type RjsNameSymbolIn = {
    SymbolId: int
    StringBits: int
    Hash: int64
    Name: string
}

type RjsWordCacheEntry = {
    WordKey: int64
    WordVa: int64
}

type RjsGlobalIcEntry = {
    Name: string
    IcSlotVa: int64
}

type RjsCompileRequest = {
    Kind: int
    Flags: int
    TargetArch: int
    CodeVaCursor: int64
    DataVaCursor: int64
    HeapBaseVa: int64
    PermBaseVa: int64
    PermFreeCursor: int
    NextFuncIdx: int
    NextSourceId: int
    NextIcSlotIndex: int
    NextShapeCounter: int64
    FuncTableBaseVa: int64
    FuncMetaBaseVa: int64
    ActivationCountVa: int64
    IcDataBaseVa: int64
    ShapeTableBaseVa: int64
    ImportTableBaseVa: int64
    GlobalLexicalEpochVa: int64
    IcSlowGetVa: int64
    TypeErrorThrowVa: int64
    GcTrampolineVa: int64
    TypeErrorDiagBaseVa: int64
    ComputedKeyWriteFlagVa: int64
    TypedArrayFastCacheVa: int64
    NextSymbolId: int
    EntryModuleIndex: int
    Modules: RjsModuleEntry[]
    Edges: RjsModuleEdge[]
    Builtins: RjsBuiltinEntry[]
    ImportSlots: RjsImportSlotEntry[]
    NameSymbols: RjsNameSymbolIn[]
    WordCache: RjsWordCacheEntry[]
    GlobalIcs: RjsGlobalIcEntry[]
}

type RjsReloc = {
    SiteKind: byte
    TargetKind: byte
    CodeOffset: int
    TargetValue: int64
}

type RjsFuncSlotPatch = {
    FtIdx: int
    FormalLenFlags: int
    CodeVa: int64
    SourceLenUnits: int
    SourceVa: int64
}

type RjsNameSymbolOut = {
    SymbolId: int
    StringBits: int
    Hash: int64
    Flags: int
}

type RjsIcSlotPatch = {
    SlotIndex: int
    NameMagic: int
    NameStrBits: int
    PropHash: int64
}

type RjsShapeHeaderPatch = {
    ShapeId: int64
    TableIndex: int
    Flags: int
    SlotCount: int
    PropCount: int
    FirstPropIdx: int
    OverflowStart: int
}

type RjsShapePropPatch = {
    NameHash: int64
    SlotIndex: int
    NameStrBits: int
    NameSymbol: int
}

type RjsLazyStubMeta = {
    FtIdx: int
    SourceId: int
    SourceStart: int
    SourceEnd: int
    Flags: int
    Name: string
    StubCodeOffset: int
}

type RjsCodeBlockPos = {
    StartVa: int64
    Length: int
    Name: string
    FirstPosIdx: int
}

type RjsPosEntry = {
    CodeOffset: int
    SourceId: int
    Line: int
    Column: int
}

type RjsModuleExport = {
    ModuleIdx: int
    ExtName: string
    LocalName: string
}

type RjsCompileResponse = {
    Status: int
    ErrorMessage: string
    UnsupportedCount: int
    WordCount: int
    EntryVa: int64
    EntryCodeOffset: int
    NewPermFreeCursor: int
    NewNextFuncIdx: int
    NewNextSourceId: int
    NewNextIcSlotIndex: int
    NewNextSymbolId: int
    NewNextShapeCounter: int64
    CodeBytes: byte[]
    RoDataBytes: byte[]
    PermBytes: byte[]
    Relocs: RjsReloc[]
    FuncSlots: RjsFuncSlotPatch[]
    NameSymbols: RjsNameSymbolOut[]
    IcSlots: RjsIcSlotPatch[]
    Shapes: RjsShapeHeaderPatch[]
    ShapeProps: RjsShapePropPatch[]
    ImportSlots: RjsImportSlotEntry[]
    WordCache: RjsWordCacheEntry[]
    GlobalIcs: RjsGlobalIcEntry[]
    LazyStubs: RjsLazyStubMeta[]
    CodeBlocks: RjsCodeBlockPos[]
    PosEntries: RjsPosEntry[]
    ModuleExports: RjsModuleExport[]
}

// ---- Low-level LE binary helpers -------------------------------------------

let private align8 (n: int) : int = (n + 7) &&& (~~~7)

let private writeI32 (buf: byte[]) (off: int) (v: int) : unit =
    buf.[off]     <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private writeI64 (buf: byte[]) (off: int) (v: int64) : unit =
    writeI32 buf off (int (v &&& 0xFFFFFFFFL))
    writeI32 buf (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

let private readI32 (buf: byte[]) (off: int) : int =
    (int buf.[off] &&& 0xFF)
    ||| ((int buf.[off + 1] &&& 0xFF) <<< 8)
    ||| ((int buf.[off + 2] &&& 0xFF) <<< 16)
    ||| ((int buf.[off + 3] &&& 0xFF) <<< 24)

let private readU32AsI64 (buf: byte[]) (off: int) : int64 =
    int64 (readI32 buf off) &&& 0xFFFFFFFFL

let private readI64 (buf: byte[]) (off: int) : int64 =
    readU32AsI64 buf off ||| (readU32AsI64 buf (off + 4) <<< 32)

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

// Pure UTF-8 encode (handles BMP + ASCII; surrogate pairs encode as 4-byte UTF-8).
let utf8Encode (s: string) : byte[] =
    if s.Length = 0 then [||]
    else
        let mutable cap = 0
        let mutable i = 0
        while i < s.Length do
            let c = int s.[i]
            if c < 0x80 then
                cap <- cap + 1
                i <- i + 1
            elif c < 0x800 then
                cap <- cap + 2
                i <- i + 1
            elif c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length then
                let lo = int s.[i + 1]
                if lo >= 0xDC00 && lo <= 0xDFFF then
                    cap <- cap + 4
                    i <- i + 2
                else
                    cap <- cap + 3
                    i <- i + 1
            else
                cap <- cap + 3
                i <- i + 1
        let out = Array.zeroCreate<byte> cap
        let mutable p = 0
        i <- 0
        while i < s.Length do
            let c = int s.[i]
            if c < 0x80 then
                out.[p] <- byte c
                p <- p + 1
                i <- i + 1
            elif c < 0x800 then
                out.[p] <- byte (0xC0 ||| (c >>> 6))
                out.[p + 1] <- byte (0x80 ||| (c &&& 0x3F))
                p <- p + 2
                i <- i + 1
            elif c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length then
                let lo = int s.[i + 1]
                if lo >= 0xDC00 && lo <= 0xDFFF then
                    let cp = 0x10000 + (((c - 0xD800) <<< 10) ||| (lo - 0xDC00))
                    out.[p] <- byte (0xF0 ||| (cp >>> 18))
                    out.[p + 1] <- byte (0x80 ||| ((cp >>> 12) &&& 0x3F))
                    out.[p + 2] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
                    out.[p + 3] <- byte (0x80 ||| (cp &&& 0x3F))
                    p <- p + 4
                    i <- i + 2
                else
                    out.[p] <- byte (0xE0 ||| (c >>> 12))
                    out.[p + 1] <- byte (0x80 ||| ((c >>> 6) &&& 0x3F))
                    out.[p + 2] <- byte (0x80 ||| (c &&& 0x3F))
                    p <- p + 3
                    i <- i + 1
            else
                out.[p] <- byte (0xE0 ||| (c >>> 12))
                out.[p + 1] <- byte (0x80 ||| ((c >>> 6) &&& 0x3F))
                out.[p + 2] <- byte (0x80 ||| (c &&& 0x3F))
                p <- p + 3
                i <- i + 1
        out

// Pure UTF-8 decode to F# string (handles ASCII + multi-byte UTF-8).
let utf8Decode (buf: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
        let chars = Array.zeroCreate<char> len
        let mutable ci = 0
        let mutable p = off
        let stop = off + len
        while p < stop do
            let b0 = int buf.[p] &&& 0xFF
            if b0 < 0x80 then
                chars.[ci] <- char b0
                ci <- ci + 1
                p <- p + 1
            elif (b0 &&& 0xE0) = 0xC0 && p + 1 < stop then
                let b1 = int buf.[p + 1] &&& 0x3F
                chars.[ci] <- char (((b0 &&& 0x1F) <<< 6) ||| b1)
                ci <- ci + 1
                p <- p + 2
            elif (b0 &&& 0xF0) = 0xE0 && p + 2 < stop then
                let b1 = int buf.[p + 1] &&& 0x3F
                let b2 = int buf.[p + 2] &&& 0x3F
                chars.[ci] <- char (((b0 &&& 0x0F) <<< 12) ||| (b1 <<< 6) ||| b2)
                ci <- ci + 1
                p <- p + 3
            elif (b0 &&& 0xF8) = 0xF0 && p + 3 < stop then
                let b1 = int buf.[p + 1] &&& 0x3F
                let b2 = int buf.[p + 2] &&& 0x3F
                let b3 = int buf.[p + 3] &&& 0x3F
                let cp = ((b0 &&& 0x07) <<< 18) ||| (b1 <<< 12) ||| (b2 <<< 6) ||| b3
                let v = cp - 0x10000
                if ci + 1 < len then
                    chars.[ci] <- char (0xD800 + (v >>> 10))
                    chars.[ci + 1] <- char (0xDC00 + (v &&& 0x3FF))
                    ci <- ci + 2
                p <- p + 4
            else
                chars.[ci] <- char 0xFFFD
                ci <- ci + 1
                p <- p + 1
        let finalChars =
            if ci = len then chars
            else
                let trimmed = Array.zeroCreate<char> ci
                let mutable k = 0
                while k < ci do
                    trimmed.[k] <- chars.[k]
                    k <- k + 1
                trimmed
        System.String(finalChars)

let private checkSection (bufLen: int) (headerSize: int) (secOff: int64) (secCount: int64) (recSize: int) (label: string) : Result<int * int, string> =
    if secCount = 0L then
        if secOff = 0L then Ok (0, 0)
        elif secOff > int64 bufLen || secOff < int64 headerSize then
            Error (label + ": invalid offset for empty section")
        else Ok (int secOff, 0)
    else
        if secCount < 0L || secOff < int64 headerSize || secOff > int64 bufLen then
            Error (label + ": section offset out of bounds")
        elif (secOff &&& 7L) <> 0L then
            Error (label + ": section offset not 8-byte aligned")
        elif secCount > (int64 bufLen - secOff) / int64 recSize then
            Error (label + ": section length overflows buffer")
        else
            Ok (int secOff, int secCount)

let private checkBlob (bufLen: int) (headerSize: int) (secOff: int64) (secLen: int64) (label: string) : Result<int * int, string> =
    if secLen = 0L then
        if secOff = 0L then Ok (0, 0)
        elif secOff > int64 bufLen || secOff < int64 headerSize then
            Error (label + ": invalid offset for empty blob")
        else Ok (int secOff, 0)
    else
        if secLen < 0L || secOff < int64 headerSize || secOff > int64 bufLen then
            Error (label + ": blob offset out of bounds")
        elif (secOff &&& 7L) <> 0L then
            Error (label + ": blob offset not 8-byte aligned")
        elif secLen > int64 bufLen - secOff then
            Error (label + ": blob length overflows buffer")
        else
            Ok (int secOff, int secLen)

let private readSliceStr (buf: byte[]) (strBase: int) (strLen: int) (relOff: int64) (len: int64) (label: string) : Result<string, string> =
    if len = 0L then Ok ""
    elif relOff < 0L || len < 0L || relOff > int64 strLen || len > int64 strLen - relOff then
        Error (label + ": string slice out of bounds")
    else
        Ok (utf8Decode buf (strBase + int relOff) (int len))

let private copyBlob (buf: byte[]) (off: int) (len: int) : byte[] =
    if len <= 0 then [||]
    else
        let dst = Array.zeroCreate<byte> len
        copyBytes buf off dst 0 len
        dst

// ---- Request encoder -------------------------------------------------------

let encodeRequest (req: RjsCompileRequest) : byte[] =
    let mods = req.Modules
    let edges = req.Edges
    let builtins = req.Builtins
    let imports = req.ImportSlots
    let syms = req.NameSymbols
    let words = req.WordCache
    let gics = req.GlobalIcs

    let mutable strCap = 0
    let modUrlB = Array.zeroCreate<byte[]> mods.Length
    let modBaseB = Array.zeroCreate<byte[]> mods.Length
    for i = 0 to mods.Length - 1 do
        modUrlB.[i] <- utf8Encode mods.[i].Url
        modBaseB.[i] <- utf8Encode mods.[i].BaseUrl
        strCap <- strCap + modUrlB.[i].Length + modBaseB.[i].Length + mods.[i].SourceUtf8.Length
    let edgeSpecB = Array.zeroCreate<byte[]> edges.Length
    for i = 0 to edges.Length - 1 do
        edgeSpecB.[i] <- utf8Encode edges.[i].Specifier
        strCap <- strCap + edgeSpecB.[i].Length
    let builtinNameB = Array.zeroCreate<byte[]> builtins.Length
    for i = 0 to builtins.Length - 1 do
        builtinNameB.[i] <- utf8Encode builtins.[i].Name
        strCap <- strCap + builtinNameB.[i].Length
    let importKeyB = Array.zeroCreate<byte[]> imports.Length
    for i = 0 to imports.Length - 1 do
        importKeyB.[i] <- utf8Encode imports.[i].Key
        strCap <- strCap + importKeyB.[i].Length
    let symNameB = Array.zeroCreate<byte[]> syms.Length
    for i = 0 to syms.Length - 1 do
        symNameB.[i] <- utf8Encode syms.[i].Name
        strCap <- strCap + symNameB.[i].Length
    let gicNameB = Array.zeroCreate<byte[]> gics.Length
    for i = 0 to gics.Length - 1 do
        gicNameB.[i] <- utf8Encode gics.[i].Name
        strCap <- strCap + gicNameB.[i].Length

    let mutable cur = RequestHeaderSize
    let modsOff = if mods.Length = 0 then 0 else let o = align8 cur in cur <- o + mods.Length * ModuleEntrySize; o
    let edgesOff = if edges.Length = 0 then 0 else let o = align8 cur in cur <- o + edges.Length * ModuleEdgeSize; o
    let builtinsOff = if builtins.Length = 0 then 0 else let o = align8 cur in cur <- o + builtins.Length * BuiltinEntrySize; o
    let importsOff = if imports.Length = 0 then 0 else let o = align8 cur in cur <- o + imports.Length * ImportSlotEntrySize; o
    let symsOff = if syms.Length = 0 then 0 else let o = align8 cur in cur <- o + syms.Length * NameSymbolInSize; o
    let wordsOff = if words.Length = 0 then 0 else let o = align8 cur in cur <- o + words.Length * WordCacheEntrySize; o
    let gicsOff = if gics.Length = 0 then 0 else let o = align8 cur in cur <- o + gics.Length * GlobalIcEntrySize; o
    let stringsOff = if strCap = 0 then 0 else let o = align8 cur in cur <- o + strCap; o
    let totalBytes = align8 cur

    let buf = Array.zeroCreate<byte> totalBytes
    let mutable sp = 0
    let addBlob (src: byte[]) : int * int =
        if src.Length = 0 then (0, 0)
        else
            let off = sp
            copyBytes src 0 buf (stringsOff + off) src.Length
            sp <- sp + src.Length
            (off, src.Length)

    writeI32 buf 0x00 RequestMagic
    writeI32 buf 0x04 AbiVersion
    writeI32 buf 0x08 totalBytes
    writeI32 buf 0x0C req.Kind
    writeI32 buf 0x10 req.Flags
    writeI32 buf 0x14 req.TargetArch
    writeI64 buf 0x18 req.CodeVaCursor
    writeI64 buf 0x20 req.DataVaCursor
    writeI64 buf 0x28 req.HeapBaseVa
    writeI64 buf 0x30 req.PermBaseVa
    writeI32 buf 0x38 req.PermFreeCursor
    writeI32 buf 0x3C req.NextFuncIdx
    writeI32 buf 0x40 req.NextSourceId
    writeI32 buf 0x44 req.NextIcSlotIndex
    writeI64 buf 0x48 req.NextShapeCounter
    writeI64 buf 0x50 req.FuncTableBaseVa
    writeI64 buf 0x58 req.FuncMetaBaseVa
    writeI64 buf 0x60 req.ActivationCountVa
    writeI64 buf 0x68 req.IcDataBaseVa
    writeI64 buf 0x70 req.ShapeTableBaseVa
    writeI64 buf 0x78 req.ImportTableBaseVa
    writeI64 buf 0x80 req.GlobalLexicalEpochVa
    writeI64 buf 0x88 req.IcSlowGetVa
    writeI64 buf 0x90 req.TypeErrorThrowVa
    writeI64 buf 0x98 req.GcTrampolineVa
    writeI64 buf 0xA0 req.TypeErrorDiagBaseVa
    writeI64 buf 0xA8 req.ComputedKeyWriteFlagVa
    writeI64 buf 0xB0 req.TypedArrayFastCacheVa
    writeI32 buf 0xB8 req.NextSymbolId
    writeI32 buf 0xBC req.EntryModuleIndex
    writeI32 buf 0xC0 modsOff
    writeI32 buf 0xC4 mods.Length
    writeI32 buf 0xC8 edgesOff
    writeI32 buf 0xCC edges.Length
    writeI32 buf 0xD0 builtinsOff
    writeI32 buf 0xD4 builtins.Length
    writeI32 buf 0xD8 importsOff
    writeI32 buf 0xDC imports.Length
    writeI32 buf 0xE0 symsOff
    writeI32 buf 0xE4 syms.Length
    writeI32 buf 0xE8 wordsOff
    writeI32 buf 0xEC words.Length
    writeI32 buf 0xF0 gicsOff
    writeI32 buf 0xF4 gics.Length
    writeI32 buf 0xF8 stringsOff
    writeI32 buf 0xFC strCap

    for i = 0 to mods.Length - 1 do
        let p = modsOff + i * ModuleEntrySize
        let (uO, uL) = addBlob modUrlB.[i]
        let (bO, bL) = addBlob modBaseB.[i]
        let (sO, sL) = addBlob mods.[i].SourceUtf8
        writeI32 buf p uO
        writeI32 buf (p + 4) uL
        writeI32 buf (p + 8) bO
        writeI32 buf (p + 12) bL
        writeI32 buf (p + 16) sO
        writeI32 buf (p + 20) sL
        writeI32 buf (p + 24) mods.[i].SourceId
        writeI32 buf (p + 28) 0

    for i = 0 to edges.Length - 1 do
        let p = edgesOff + i * ModuleEdgeSize
        let (sO, sL) = addBlob edgeSpecB.[i]
        writeI32 buf p edges.[i].ImporterIdx
        writeI32 buf (p + 4) edges.[i].TargetIdx
        writeI32 buf (p + 8) sO
        writeI32 buf (p + 12) sL

    for i = 0 to builtins.Length - 1 do
        let p = builtinsOff + i * BuiltinEntrySize
        let (nO, nL) = addBlob builtinNameB.[i]
        writeI32 buf p nO
        writeI32 buf (p + 4) nL
        writeI32 buf (p + 8) builtins.[i].Flags
        writeI32 buf (p + 12) 0
        writeI64 buf (p + 16) builtins.[i].AddressVa

    for i = 0 to imports.Length - 1 do
        let p = importsOff + i * ImportSlotEntrySize
        let (kO, kL) = addBlob importKeyB.[i]
        writeI32 buf p kO
        writeI32 buf (p + 4) kL
        writeI32 buf (p + 8) imports.[i].SlotIndex
        writeI32 buf (p + 12) 0

    for i = 0 to syms.Length - 1 do
        let p = symsOff + i * NameSymbolInSize
        let (nO, nL) = addBlob symNameB.[i]
        writeI32 buf p syms.[i].SymbolId
        writeI32 buf (p + 4) syms.[i].StringBits
        writeI64 buf (p + 8) syms.[i].Hash
        writeI32 buf (p + 16) nO
        writeI32 buf (p + 20) nL

    for i = 0 to words.Length - 1 do
        let p = wordsOff + i * WordCacheEntrySize
        writeI64 buf p words.[i].WordKey
        writeI64 buf (p + 8) words.[i].WordVa

    for i = 0 to gics.Length - 1 do
        let p = gicsOff + i * GlobalIcEntrySize
        let (nO, nL) = addBlob gicNameB.[i]
        writeI32 buf p nO
        writeI32 buf (p + 4) nL
        writeI64 buf (p + 8) gics.[i].IcSlotVa

    buf

// ---- Request decoder -------------------------------------------------------

let decodeRequest (buf: byte[]) : Result<RjsCompileRequest, string> =
    if buf.Length < RequestHeaderSize then
        Error "RJSR: buffer truncated (< 272 bytes)"
    elif readI32 buf 0x00 <> RequestMagic then
        Error "RJSR: bad magic"
    elif readI32 buf 0x04 <> AbiVersion then
        Error "RJSR: unsupported ABI version"
    else
        let total = readU32AsI64 buf 0x08
        if total < int64 RequestHeaderSize || total > int64 buf.Length then
            Error "RJSR: totalBytes out of bounds"
        else
            let tLen = int total
            let checks = [|
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xC0) (readU32AsI64 buf 0xC4) ModuleEntrySize "modules"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xC8) (readU32AsI64 buf 0xCC) ModuleEdgeSize "edges"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xD0) (readU32AsI64 buf 0xD4) BuiltinEntrySize "builtins"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xD8) (readU32AsI64 buf 0xDC) ImportSlotEntrySize "importSlots"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xE0) (readU32AsI64 buf 0xE4) NameSymbolInSize "nameSymbols"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xE8) (readU32AsI64 buf 0xEC) WordCacheEntrySize "wordCache"
                checkSection tLen RequestHeaderSize (readU32AsI64 buf 0xF0) (readU32AsI64 buf 0xF4) GlobalIcEntrySize "globalIcs"
                checkBlob    tLen RequestHeaderSize (readU32AsI64 buf 0xF8) (readU32AsI64 buf 0xFC) "strings"
            |]
            let mutable firstErr : string option = None
            for i = 0 to checks.Length - 1 do
                match checks.[i] with
                | Error e -> if firstErr = None then firstErr <- Some ("RJSR: " + e)
                | Ok _ -> ()
            match firstErr with
            | Some e -> Error e
            | None ->
                let unwrap c = match c with Ok v -> v | Error _ -> (0, 0)
                let (modsO, modsN) = unwrap checks.[0]
                let (edgesO, edgesN) = unwrap checks.[1]
                let (builtinsO, builtinsN) = unwrap checks.[2]
                let (importsO, importsN) = unwrap checks.[3]
                let (symsO, symsN) = unwrap checks.[4]
                let (wordsO, wordsN) = unwrap checks.[5]
                let (gicsO, gicsN) = unwrap checks.[6]
                let (strBase, strLen) = unwrap checks.[7]

                let mutable err : string option = None
                let mods = Array.zeroCreate<RjsModuleEntry> modsN
                let mutable i = 0
                while i < modsN && err = None do
                    let p = modsO + i * ModuleEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "module.url" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok u ->
                        match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 8)) (readU32AsI64 buf (p + 12)) "module.baseUrl" with
                        | Error e -> err <- Some ("RJSR: " + e)
                        | Ok b ->
                            let sO = readU32AsI64 buf (p + 16)
                            let sL = readU32AsI64 buf (p + 20)
                            if sL < 0L || sO < 0L || sO > int64 strLen || sL > int64 strLen - sO then
                                err <- Some "RJSR: module.source out of bounds"
                            else
                                let src = copyBlob buf (strBase + int sO) (int sL)
                                mods.[i] <- { Url = u; BaseUrl = b; SourceUtf8 = src; SourceId = readI32 buf (p + 24) }
                    i <- i + 1

                let edges = Array.zeroCreate<RjsModuleEdge> edgesN
                i <- 0
                while i < edgesN && err = None do
                    let p = edgesO + i * ModuleEdgeSize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 8)) (readU32AsI64 buf (p + 12)) "edge.spec" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok sp ->
                        edges.[i] <- { ImporterIdx = readI32 buf p; TargetIdx = readI32 buf (p + 4); Specifier = sp }
                    i <- i + 1

                let builtins = Array.zeroCreate<RjsBuiltinEntry> builtinsN
                i <- 0
                while i < builtinsN && err = None do
                    let p = builtinsO + i * BuiltinEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "builtin.name" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok nm ->
                        builtins.[i] <- { Name = nm; Flags = readI32 buf (p + 8); AddressVa = readI64 buf (p + 16) }
                    i <- i + 1

                let imports = Array.zeroCreate<RjsImportSlotEntry> importsN
                i <- 0
                while i < importsN && err = None do
                    let p = importsO + i * ImportSlotEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "importSlot.key" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok k ->
                        imports.[i] <- { Key = k; SlotIndex = readI32 buf (p + 8) }
                    i <- i + 1

                let syms = Array.zeroCreate<RjsNameSymbolIn> symsN
                i <- 0
                while i < symsN && err = None do
                    let p = symsO + i * NameSymbolInSize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 16)) (readU32AsI64 buf (p + 20)) "nameSymbol.name" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok nm ->
                        syms.[i] <- { SymbolId = readI32 buf p; StringBits = readI32 buf (p + 4); Hash = readI64 buf (p + 8); Name = nm }
                    i <- i + 1

                let words = Array.zeroCreate<RjsWordCacheEntry> wordsN
                for j = 0 to wordsN - 1 do
                    let p = wordsO + j * WordCacheEntrySize
                    words.[j] <- { WordKey = readI64 buf p; WordVa = readI64 buf (p + 8) }

                let gics = Array.zeroCreate<RjsGlobalIcEntry> gicsN
                i <- 0
                while i < gicsN && err = None do
                    let p = gicsO + i * GlobalIcEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "globalIc.name" with
                    | Error e -> err <- Some ("RJSR: " + e)
                    | Ok nm ->
                        gics.[i] <- { Name = nm; IcSlotVa = readI64 buf (p + 8) }
                    i <- i + 1

                match err with
                | Some e -> Error e
                | None ->
                    Ok {
                        Kind = readI32 buf 0x0C
                        Flags = readI32 buf 0x10
                        TargetArch = readI32 buf 0x14
                        CodeVaCursor = readI64 buf 0x18
                        DataVaCursor = readI64 buf 0x20
                        HeapBaseVa = readI64 buf 0x28
                        PermBaseVa = readI64 buf 0x30
                        PermFreeCursor = readI32 buf 0x38
                        NextFuncIdx = readI32 buf 0x3C
                        NextSourceId = readI32 buf 0x40
                        NextIcSlotIndex = readI32 buf 0x44
                        NextShapeCounter = readI64 buf 0x48
                        FuncTableBaseVa = readI64 buf 0x50
                        FuncMetaBaseVa = readI64 buf 0x58
                        ActivationCountVa = readI64 buf 0x60
                        IcDataBaseVa = readI64 buf 0x68
                        ShapeTableBaseVa = readI64 buf 0x70
                        ImportTableBaseVa = readI64 buf 0x78
                        GlobalLexicalEpochVa = readI64 buf 0x80
                        IcSlowGetVa = readI64 buf 0x88
                        TypeErrorThrowVa = readI64 buf 0x90
                        GcTrampolineVa = readI64 buf 0x98
                        TypeErrorDiagBaseVa = readI64 buf 0xA0
                        ComputedKeyWriteFlagVa = readI64 buf 0xA8
                        TypedArrayFastCacheVa = readI64 buf 0xB0
                        NextSymbolId = readI32 buf 0xB8
                        EntryModuleIndex = readI32 buf 0xBC
                        Modules = mods
                        Edges = edges
                        Builtins = builtins
                        ImportSlots = imports
                        NameSymbols = syms
                        WordCache = words
                        GlobalIcs = gics
                    }

// ---- Response decoder ------------------------------------------------------

let decodeResponse (buf: byte[]) : Result<RjsCompileResponse, string> =
    if buf.Length < ResponseHeaderSize then
        Error "RJSP: buffer truncated (< 208 bytes)"
    elif readI32 buf 0x00 <> ResponseMagic then
        Error "RJSP: bad magic"
    elif readI32 buf 0x04 <> AbiVersion then
        Error "RJSP: unsupported ABI version"
    else
        let total = readU32AsI64 buf 0x08
        if total < int64 ResponseHeaderSize || total > int64 buf.Length then
            Error "RJSP: totalBytes out of bounds"
        else
            let tLen = int total
            let checks = [|
                checkBlob    tLen ResponseHeaderSize (readU32AsI64 buf 0x48) (readU32AsI64 buf 0x4C) "code"
                checkBlob    tLen ResponseHeaderSize (readU32AsI64 buf 0x50) (readU32AsI64 buf 0x54) "roData"
                checkBlob    tLen ResponseHeaderSize (readU32AsI64 buf 0x58) (readU32AsI64 buf 0x5C) "perm"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x60) (readU32AsI64 buf 0x64) RelocSize "relocs"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x68) (readU32AsI64 buf 0x6C) FuncSlotPatchSize "funcSlots"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x70) (readU32AsI64 buf 0x74) NameSymbolOutSize "nameSymbols"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x78) (readU32AsI64 buf 0x7C) IcSlotPatchSize "icSlots"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x80) (readU32AsI64 buf 0x84) ShapeHeaderPatchSize "shapes"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x88) (readU32AsI64 buf 0x8C) ShapePropPatchSize "shapeProps"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x90) (readU32AsI64 buf 0x94) ImportSlotEntrySize "importSlots"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0x98) (readU32AsI64 buf 0x9C) WordCacheEntrySize "wordCache"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0xA0) (readU32AsI64 buf 0xA4) GlobalIcEntrySize "globalIcs"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0xA8) (readU32AsI64 buf 0xAC) LazyStubMetaSize "lazyStubs"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0xB0) (readU32AsI64 buf 0xB4) CodeBlockPosSize "codeBlocks"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0xB8) (readU32AsI64 buf 0xBC) PosEntrySize "posEntries"
                checkSection tLen ResponseHeaderSize (readU32AsI64 buf 0xC0) (readU32AsI64 buf 0xC4) ModuleExportSize "moduleExports"
                checkBlob    tLen ResponseHeaderSize (readU32AsI64 buf 0xC8) (readU32AsI64 buf 0xCC) "strings"
            |]
            let mutable firstErr : string option = None
            for i = 0 to checks.Length - 1 do
                match checks.[i] with
                | Error e -> if firstErr = None then firstErr <- Some ("RJSP: " + e)
                | Ok _ -> ()
            match firstErr with
            | Some e -> Error e
            | None ->
                let unwrap c = match c with Ok v -> v | Error _ -> (0, 0)
                let (codeO, codeL) = unwrap checks.[0]
                let (roO, roL) = unwrap checks.[1]
                let (permO, permL) = unwrap checks.[2]
                let (relocsO, relocsN) = unwrap checks.[3]
                let (funcsO, funcsN) = unwrap checks.[4]
                let (symsO, symsN) = unwrap checks.[5]
                let (icsO, icsN) = unwrap checks.[6]
                let (shapesO, shapesN) = unwrap checks.[7]
                let (spropsO, spropsN) = unwrap checks.[8]
                let (importsO, importsN) = unwrap checks.[9]
                let (wordsO, wordsN) = unwrap checks.[10]
                let (gicsO, gicsN) = unwrap checks.[11]
                let (stubsO, stubsN) = unwrap checks.[12]
                let (blocksO, blocksN) = unwrap checks.[13]
                let (possO, possN) = unwrap checks.[14]
                let (expsO, expsN) = unwrap checks.[15]
                let (strBase, strLen) = unwrap checks.[16]

                let mutable err : string option = None
                let errMsg =
                    match readSliceStr buf strBase strLen (readU32AsI64 buf 0x10) (readU32AsI64 buf 0x14) "error" with
                    | Ok s -> s
                    | Error e -> err <- Some ("RJSP: " + e); ""

                let relocs = Array.zeroCreate<RjsReloc> relocsN
                for i = 0 to relocsN - 1 do
                    let p = relocsO + i * RelocSize
                    relocs.[i] <- { SiteKind = buf.[p]; TargetKind = buf.[p + 1]; CodeOffset = readI32 buf (p + 4); TargetValue = readI64 buf (p + 8) }

                let funcs = Array.zeroCreate<RjsFuncSlotPatch> funcsN
                for i = 0 to funcsN - 1 do
                    let p = funcsO + i * FuncSlotPatchSize
                    funcs.[i] <- { FtIdx = readI32 buf p; FormalLenFlags = readI32 buf (p + 4); CodeVa = readI64 buf (p + 8); SourceLenUnits = readI32 buf (p + 16); SourceVa = readI64 buf (p + 24) }

                let syms = Array.zeroCreate<RjsNameSymbolOut> symsN
                for i = 0 to symsN - 1 do
                    let p = symsO + i * NameSymbolOutSize
                    syms.[i] <- { SymbolId = readI32 buf p; StringBits = readI32 buf (p + 4); Hash = readI64 buf (p + 8); Flags = readI32 buf (p + 16) }

                let ics = Array.zeroCreate<RjsIcSlotPatch> icsN
                for i = 0 to icsN - 1 do
                    let p = icsO + i * IcSlotPatchSize
                    ics.[i] <- { SlotIndex = readI32 buf p; NameMagic = readI32 buf (p + 4); NameStrBits = readI32 buf (p + 8); PropHash = readI64 buf (p + 16) }

                let shapes = Array.zeroCreate<RjsShapeHeaderPatch> shapesN
                for i = 0 to shapesN - 1 do
                    let p = shapesO + i * ShapeHeaderPatchSize
                    shapes.[i] <- { ShapeId = readI64 buf p; TableIndex = readI32 buf (p + 8); Flags = readI32 buf (p + 12); SlotCount = readI32 buf (p + 16); PropCount = readI32 buf (p + 20); FirstPropIdx = readI32 buf (p + 24); OverflowStart = readI32 buf (p + 28) }

                let sprops = Array.zeroCreate<RjsShapePropPatch> spropsN
                for i = 0 to spropsN - 1 do
                    let p = spropsO + i * ShapePropPatchSize
                    sprops.[i] <- { NameHash = readI64 buf p; SlotIndex = readI32 buf (p + 8); NameStrBits = readI32 buf (p + 12); NameSymbol = readI32 buf (p + 16) }

                let imports = Array.zeroCreate<RjsImportSlotEntry> importsN
                let mutable i = 0
                while i < importsN && err = None do
                    let p = importsO + i * ImportSlotEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "importSlot.key" with
                    | Ok k -> imports.[i] <- { Key = k; SlotIndex = readI32 buf (p + 8) }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let words = Array.zeroCreate<RjsWordCacheEntry> wordsN
                for j = 0 to wordsN - 1 do
                    let p = wordsO + j * WordCacheEntrySize
                    words.[j] <- { WordKey = readI64 buf p; WordVa = readI64 buf (p + 8) }

                let gics = Array.zeroCreate<RjsGlobalIcEntry> gicsN
                i <- 0
                while i < gicsN && err = None do
                    let p = gicsO + i * GlobalIcEntrySize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf p) (readU32AsI64 buf (p + 4)) "globalIc.name" with
                    | Ok nm -> gics.[i] <- { Name = nm; IcSlotVa = readI64 buf (p + 8) }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let stubs = Array.zeroCreate<RjsLazyStubMeta> stubsN
                i <- 0
                while i < stubsN && err = None do
                    let p = stubsO + i * LazyStubMetaSize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 20)) (readU32AsI64 buf (p + 24)) "lazyStub.name" with
                    | Ok nm ->
                        stubs.[i] <- {
                            FtIdx = readI32 buf p
                            SourceId = readI32 buf (p + 4)
                            SourceStart = readI32 buf (p + 8)
                            SourceEnd = readI32 buf (p + 12)
                            Flags = readI32 buf (p + 16)
                            Name = nm
                            StubCodeOffset = readI32 buf (p + 28)
                        }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let blocks = Array.zeroCreate<RjsCodeBlockPos> blocksN
                i <- 0
                while i < blocksN && err = None do
                    let p = blocksO + i * CodeBlockPosSize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 12)) (readU32AsI64 buf (p + 16)) "codeBlock.name" with
                    | Ok nm ->
                        blocks.[i] <- {
                            StartVa = readI64 buf p
                            Length = readI32 buf (p + 8)
                            Name = nm
                            FirstPosIdx = readI32 buf (p + 20)
                        }
                    | Error e -> err <- Some ("RJSP: " + e)
                    i <- i + 1

                let poss = Array.zeroCreate<RjsPosEntry> possN
                for j = 0 to possN - 1 do
                    let p = possO + j * PosEntrySize
                    poss.[j] <- { CodeOffset = readI32 buf p; SourceId = readI32 buf (p + 4); Line = readI32 buf (p + 8); Column = readI32 buf (p + 12) }

                let exps = Array.zeroCreate<RjsModuleExport> expsN
                i <- 0
                while i < expsN && err = None do
                    let p = expsO + i * ModuleExportSize
                    match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 4)) (readU32AsI64 buf (p + 8)) "export.extName" with
                    | Error e -> err <- Some ("RJSP: " + e)
                    | Ok en ->
                        match readSliceStr buf strBase strLen (readU32AsI64 buf (p + 12)) (readU32AsI64 buf (p + 16)) "export.localName" with
                        | Error e -> err <- Some ("RJSP: " + e)
                        | Ok ln ->
                            exps.[i] <- { ModuleIdx = readI32 buf p; ExtName = en; LocalName = ln }
                    i <- i + 1

                match err with
                | Some e -> Error e
                | None ->
                    Ok {
                        Status = readI32 buf 0x0C
                        ErrorMessage = errMsg
                        UnsupportedCount = readI32 buf 0x18
                        WordCount = readI32 buf 0x1C
                        EntryVa = readI64 buf 0x20
                        EntryCodeOffset = readI32 buf 0x28
                        NewPermFreeCursor = readI32 buf 0x2C
                        NewNextFuncIdx = readI32 buf 0x30
                        NewNextSourceId = readI32 buf 0x34
                        NewNextIcSlotIndex = readI32 buf 0x38
                        NewNextSymbolId = readI32 buf 0x3C
                        NewNextShapeCounter = readI64 buf 0x40
                        CodeBytes = copyBlob buf codeO codeL
                        RoDataBytes = copyBlob buf roO roL
                        PermBytes = copyBlob buf permO permL
                        Relocs = relocs
                        FuncSlots = funcs
                        NameSymbols = syms
                        IcSlots = ics
                        Shapes = shapes
                        ShapeProps = sprops
                        ImportSlots = imports
                        WordCache = words
                        GlobalIcs = gics
                        LazyStubs = stubs
                        CodeBlocks = blocks
                        PosEntries = poss
                        ModuleExports = exps
                    }
