module VmProbe

// ============================================================================
// Format-agnostic RVM1 ring-3 segment runner over os/um_sandbox.fs.
//
// Zero knowledge of BLV4SNAP, HTTP, TLS, .NET, or Browser internals.
// Loads an RVM1 segment pack (code/data/stack regions, import slot key table,
// and pre-seeded input buffer handle 1), enforces hardware W^X via DualCodeWx
// -> sealRegionRx before entering ring-3, and dispatches minimal host buffer /
// engine-query / clock / math syscalls with complete unknown-slot tracing.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Time
open Ipc
open HvBoot
open UmSandbox
#else
open UmSandbox
#endif

[<Literal>]
let private pageSize = 4096

[<Literal>]
let private pageSize64 = 4096L

[<Literal>]
let private pageMask = 4095L

[<Literal>]
let private maxRegions = 4096

[<Literal>]
let private maxSlots = 65536

[<Literal>]
let private maxKeyLen = 4096

[<Literal>]
let private maxInputLen = 64 * 1024 * 1024

[<Literal>]
let private maxBuilderBytes = 16 * 1024 * 1024

[<Literal>]
let private maxSyscalls = 2000000

[<Literal>]
let private maxUniqueLoggedKeys = 24

[<Literal>]
let private lastKeysRingSize = 10

[<Literal>]
let private exitSyscall = 60L

[<Literal>]
let private vmYieldSyscall = 0xFFFFL

[<Literal>]
let private flagCodeRx = 0

[<Literal>]
let private flagPrivateRwNx = 1

[<Literal>]
let private headerSize = 28

[<Literal>]
let private regionHeaderSize = 20

[<Literal>]
let private slotHeaderSize = 8

[<Literal>]
let private maxRegionPages = 1048576 // 4 GiB cap per image

[<Literal>]
let private vmImageMaxPages = 32768 // 128 MiB firmware boot image limit

[<Literal>]
let private extraDomainPages = 768

[<Literal>]
let private stackExtPages = 256

[<Literal>]
let private exitDumpMaxBytes = 256

/// Reserved input buffer handle alias mapped to pre-seeded buffer handle 1.
[<Literal>]
let inputAliasHandle = 0x0FFFFF01

[<Literal>]
let private heapTagString = 1

[<Literal>]
let private heapTagBytesBlock = 13

[<Literal>]
let private bytesBlockWidthByte = 1

[<Literal>]
let private bytesBlockHeaderSize = 8

[<Literal>]
let private stringHeaderSize = 4

// ---- Public types ----------------------------------------------------------

type RvmError =
    | Truncated
    | BadMagic
    | BadVersion of uint32
    | InvalidHeader of string
    | InvalidRegion of string
    | InvalidSlot of string
    | InvalidInput of string

type RvmResult<'a> =
    | RvmOk of 'a
    | RvmErr of RvmError

type RvmRegion = {
    UserVa: int64
    Pages: int
    Flags: int
    DataOffset: int
    DataLen: int
}

type RvmSlot = {
    SlotId: int
    Key: string
}

type RvmImage = {
    EntryVa: int64
    StackVa: int64
    Regions: RvmRegion[]
    Slots: RvmSlot[]
    InputOffset: int
    InputLen: int
    InputBytes: byte[]
    TotalPages: int
    StackCovered: bool
}

type BufferEntry = {
    mutable Bytes: byte[]
    mutable RefCount: int
    mutable Alive: bool
}

type BufferTable = {
    Entries: ResizeArray<BufferEntry>
}

type BuilderEntry = {
    Bytes: ResizeArray<byte>
    mutable Overflowed: bool
    mutable PendingHighSurrogate: int
    mutable Active: bool
}

type BuilderTable = {
    Entries: ResizeArray<BuilderEntry>
}

type RunState = {
    Buffers: BufferTable
    Builders: BuilderTable
    UniqueKeys: ResizeArray<string>
    UniqueKeyHits: ResizeArray<int>
    UnknownKeys: ResizeArray<string>
    LastKeys: string[]
    mutable LastKeyPos: int
    mutable LastKeyCount: int
    mutable TotalSyscalls: int
    mutable TypeErrorCount: int
    mutable ClockMs: int64
    mutable PausedMs: int64
    NowMs: unit -> int64
    Log: string -> unit
    ReadGuest: int64 -> byte[] -> int -> int -> bool
    WriteGuest: int64 -> byte[] -> int -> int -> bool
    FillRandom: byte[] -> int -> bool
    FontQuery: (byte[] -> (byte[] * byte[] option)) option
    EngineQuery: (byte[] -> (byte[] * byte[] option) option) option
}

// ---- Small pure-F# formatting & string helpers -----------------------------

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private stripManagedPrefix (key: string) : string =
    if strStartsWith key "managed:" then key.Substring(8) else key

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let private u64ToHex (v: int64) : string =
    let u = uint64 v
    let buf = Array.zeroCreate<char> 16
    let mutable started = false
    let mutable len = 0
    for shift = 60 downto 0 do
        if shift % 4 = 0 then
            let d = int ((u >>> shift) &&& 0xFUL)
            if d <> 0 || started || shift = 0 then
                started <- true
                buf.[len] <- hexDigit d
                len <- len + 1
    let mutable out = ""
    for i = 0 to len - 1 do
        out <- out + string buf.[i]
    out

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let neg = v < 0L
        let mutable u = if neg then 0UL - uint64 v else uint64 v
        let digits = Array.zeroCreate<char> 20
        let mutable n = 0
        while u > 0UL do
            digits.[n] <- char (48 + int (u % 10UL))
            u <- u / 10UL
            n <- n + 1
        let mutable out = if neg then "-" else ""
        for i = n - 1 downto 0 do
            out <- out + string digits.[i]
        out

let private intToDec (v: int) : string = int64ToDec (int64 v)

let private blitBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

// ---- Pure-F# little-endian readers over an arbitrary byte source -----------

let private readU32Le (readU8: int -> int) (off: int) : uint32 =
    let b0 = uint32 (readU8 off &&& 0xFF)
    let b1 = uint32 (readU8 (off + 1) &&& 0xFF)
    let b2 = uint32 (readU8 (off + 2) &&& 0xFF)
    let b3 = uint32 (readU8 (off + 3) &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readI32Le (readU8: int -> int) (off: int) : int =
    int (readU32Le readU8 off)

let private readI64Le (readU8: int -> int) (off: int) : int64 =
    let lo = uint64 (readU32Le readU8 off)
    let hi = uint64 (readU32Le readU8 (off + 4))
    int64 (lo ||| (hi <<< 32))

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageSize64
    let bEnd = bStart + int64 bPages * pageSize64
    aStart < bEnd && bStart < aEnd

let private isAllowedVa (userVa: int64) (pages: int) : bool =
#if HOST_TEST
    UmSandbox.isAllowedUserVaRange 0n userVa pages
#else
    UmSandbox.isAllowedUserVaRange kptrNull userVa pages
#endif

// ---- Strict RVM1 parser ----------------------------------------------------

let private parseRvm1FromSource
    (totalLen: int)
    (readU8: int -> int)
    (readString: int -> int -> string)
    (readInput: int -> int -> byte[])
    : RvmResult<RvmImage> =
    if totalLen < headerSize then
        RvmErr Truncated
    else
        let m0 = readU8 0 &&& 0xFF
        let m1 = readU8 1 &&& 0xFF
        let m2 = readU8 2 &&& 0xFF
        let m3 = readU8 3 &&& 0xFF
        if m0 <> 0x52 || m1 <> 0x56 || m2 <> 0x4D || m3 <> 0x31 then
            RvmErr BadMagic
        else
            let version = readU32Le readU8 4
            if version <> 1u then
                RvmErr (BadVersion version)
            else
                let entryVa = readI64Le readU8 8
                let stackVa = readI64Le readU8 16
                let regionCountU = readU32Le readU8 24
                if (stackVa &&& pageMask) <> 0L || not (isAllowedVa stackVa 1) then
                    RvmErr (InvalidHeader "stackVa unaligned or outside allowed user VA range")
                elif entryVa < UmSandbox.minCanonicalUserVa || entryVa > UmSandbox.maxCanonicalUserVa + pageSize64 - 1L ||
                     not (isAllowedVa (entryVa &&& ~~~pageMask) 1) then
                    RvmErr (InvalidHeader "entryVa outside allowed user VA range")
                elif uint64 regionCountU > uint64 maxRegions then
                    RvmErr (InvalidRegion "regionCount exceeds limit")
                else
                    let regionCount = int regionCountU
                    let mutable pos = headerSize
                    if int64 regionCount * int64 regionHeaderSize > int64 (totalLen - pos) then
                        RvmErr Truncated
                    else
                        let regions = ResizeArray<RvmRegion>()
                        let mutable segPages = 0
                        let mutable hasEntry = false
                        let mutable stackCovered = false
                        let mutable err : RvmError option = None
                        let mutable i = 0
                        while i < regionCount && err = None do
                            if totalLen - pos < regionHeaderSize then
                                err <- Some Truncated
                            else
                                let userVa = readI64Le readU8 pos
                                let pages = readI32Le readU8 (pos + 8)
                                let flags = readI32Le readU8 (pos + 12)
                                let dataLen = readI32Le readU8 (pos + 16)
                                pos <- pos + regionHeaderSize
                                if pages < 1 then
                                    err <- Some (InvalidRegion "pages must be >= 1")
                                elif (userVa &&& pageMask) <> 0L then
                                    err <- Some (InvalidRegion "userVa not page-aligned")
                                elif flags <> flagCodeRx && flags <> flagPrivateRwNx then
                                    err <- Some (InvalidRegion "flags must be 0 (CodeRx) or 1 (PrivateRwNx)")
                                elif not (isAllowedVa userVa pages) then
                                    err <- Some (InvalidRegion "region outside allowed user VA range")
                                elif int64 segPages + int64 pages > int64 maxRegionPages then
                                    err <- Some (InvalidRegion "total pages exceed limit")
                                elif dataLen < 0 || int64 dataLen > int64 pages * pageSize64 then
                                    err <- Some (InvalidRegion "dataLen out of region bounds")
                                elif int64 dataLen > int64 (totalLen - pos) then
                                    err <- Some Truncated
                                else
                                    // Overlap check against earlier regions.
                                    let mutable j = 0
                                    while j < regions.Count && err = None do
                                        let prev = regions.[j]
                                        if rangesOverlap userVa pages prev.UserVa prev.Pages then
                                            err <- Some (InvalidRegion "overlapping regions")
                                        j <- j + 1
                                    // Stack overlap check: allowed only inside PrivateRwNx.
                                    if err = None && rangesOverlap userVa pages stackVa 1 then
                                        if flags = flagPrivateRwNx then
                                            stackCovered <- true
                                        else
                                            err <- Some (InvalidRegion "stackVa overlaps executable region")
                                    // Entry containment check: must lie inside CodeRx.
                                    if err = None then
                                        let segEnd = userVa + int64 pages * pageSize64
                                        if entryVa >= userVa && entryVa < segEnd then
                                            if flags = flagCodeRx then
                                                hasEntry <- true
                                            else
                                                err <- Some (InvalidRegion "entryVa lies inside non-executable region")
                                    if err = None then
                                        regions.Add {
                                            UserVa = userVa
                                            Pages = pages
                                            Flags = flags
                                            DataOffset = pos
                                            DataLen = dataLen
                                        }
                                        segPages <- segPages + pages
                                        pos <- pos + dataLen
                            i <- i + 1
                        match err with
                        | Some e -> RvmErr e
                        | None when not hasEntry ->
                            RvmErr (InvalidRegion "entryVa not covered by any CodeRx region")
                        | None ->
                            if totalLen - pos < 4 then
                                RvmErr Truncated
                            else
                                let slotCountU = readU32Le readU8 pos
                                pos <- pos + 4
                                if uint64 slotCountU > uint64 maxSlots then
                                    RvmErr (InvalidSlot "slotCount exceeds limit")
                                elif int64 slotCountU * int64 slotHeaderSize > int64 (totalLen - pos) then
                                    RvmErr Truncated
                                else
                                    let slotCount = int slotCountU
                                    let slots = ResizeArray<RvmSlot>()
                                    let mutable s = 0
                                    while s < slotCount && err = None do
                                        if totalLen - pos < slotHeaderSize then
                                            err <- Some Truncated
                                        else
                                            let slotId = readI32Le readU8 pos
                                            let keyLen = readI32Le readU8 (pos + 4)
                                            pos <- pos + slotHeaderSize
                                            if slotId < 0 then
                                                err <- Some (InvalidSlot "slotId must be >= 0")
                                            elif keyLen < 0 || keyLen > maxKeyLen then
                                                err <- Some (InvalidSlot "keyLen out of bounds")
                                            elif int64 keyLen > int64 (totalLen - pos) then
                                                err <- Some Truncated
                                            else
                                                let key = if keyLen = 0 then "" else readString pos keyLen
                                                slots.Add { SlotId = slotId; Key = key }
                                                pos <- pos + keyLen
                                        s <- s + 1
                                    match err with
                                    | Some e -> RvmErr e
                                    | None ->
                                        if totalLen - pos < 4 then
                                            RvmErr Truncated
                                        else
                                            let inputLen = readI32Le readU8 pos
                                            pos <- pos + 4
                                            if inputLen < 0 || inputLen > maxInputLen then
                                                RvmErr (InvalidInput "inputLen out of bounds")
                                            elif int64 inputLen > int64 (totalLen - pos) then
                                                RvmErr Truncated
                                            else
                                                let inputBytes =
                                                    if inputLen = 0 then [||]
                                                    else readInput pos inputLen
                                                let totalPages = if stackCovered then segPages else segPages + 1
                                                // Trailing bytes after input are permitted (e.g. page-alignment padding).
                                                RvmOk {
                                                    EntryVa = entryVa
                                                    StackVa = stackVa
                                                    Regions = regions.ToArray()
                                                    Slots = slots.ToArray()
                                                    InputOffset = pos
                                                    InputLen = inputLen
                                                    InputBytes = inputBytes
                                                    TotalPages = totalPages
                                                    StackCovered = stackCovered
                                                }

let parseRvm1 (bytes: byte[]) : RvmResult<RvmImage> =
    if isNull bytes then
        RvmErr Truncated
    else
        let readU8 off = int bytes.[off]
        let readString off len =
#if HOST_TEST
            System.Text.Encoding.UTF8.GetString(bytes, off, len)
#else
            let tmp = pageAllocK ()
            if kIsNull tmp then
                ""
            else
                let mutable i = 0
                while i < len do
                    kWr8 tmp (i * 1<bytes>) (int bytes.[off + i])
                    i <- i + 1
                let s = strFromBytes tmp (len * 1<bytes>)
                pageFreeK tmp
                s
#endif
        let readInput off len =
            let out = Array.zeroCreate<byte> len
            blitBytes bytes off out 0 len
            out
        parseRvm1FromSource bytes.Length readU8 readString readInput

// ---- Per-run immutable buffer handle table ---------------------------------

let createBufferTable (inputBytes: byte[]) : BufferTable =
    let entries = ResizeArray<BufferEntry>()
    let seed =
        if isNull inputBytes || inputBytes.Length = 0 then [||]
        else
            let copy = Array.zeroCreate<byte> inputBytes.Length
            blitBytes inputBytes 0 copy 0 inputBytes.Length
            copy
    // Handle 1 is pre-seeded with the RVM1 input bytes.
    entries.Add { Bytes = seed; RefCount = 1; Alive = true }
    { Entries = entries }

let bufferSetInput (t: BufferTable) (inputBytes: byte[]) : unit =
    let seed =
        if isNull inputBytes || inputBytes.Length = 0 then [||]
        else
            let copy = Array.zeroCreate<byte> inputBytes.Length
            blitBytes inputBytes 0 copy 0 inputBytes.Length
            copy
    if t.Entries.Count = 0 then
        t.Entries.Add { Bytes = seed; RefCount = 1; Alive = true }
    else
        let e = t.Entries.[0]
        e.Bytes <- seed
        e.RefCount <- 1
        e.Alive <- true

let private resolveBufferId (id: int) : int =
    if id = inputAliasHandle then 1 else id

let private tryGetBuffer (t: BufferTable) (id: int) : BufferEntry option =
    let resolved = resolveBufferId id
    if resolved <= 0 || resolved > t.Entries.Count then None
    else
        let e = t.Entries.[resolved - 1]
        if e.Alive then Some e else None

let bufferAlloc (t: BufferTable) (data: byte[]) : int =
    let arr = if isNull data then [||] else data
    t.Entries.Add { Bytes = arr; RefCount = 1; Alive = true }
    t.Entries.Count

let bufferLength (t: BufferTable) (id: int) : int =
    match tryGetBuffer t id with
    | Some e -> e.Bytes.Length
    | None -> 0

let bufferU8 (t: BufferTable) (id: int) (offset: int) : int =
    match tryGetBuffer t id with
    | Some e when offset >= 0 && offset < e.Bytes.Length -> int e.Bytes.[offset]
    | _ -> 0

let bufferRetain (t: BufferTable) (id: int) : int =
    match tryGetBuffer t id with
    | Some e ->
        e.RefCount <- e.RefCount + 1
        1
    | None -> 0

let bufferSlice (t: BufferTable) (id: int) (offset: int) (length: int) : int =
    match tryGetBuffer t id with
    | Some e when offset >= 0 && length >= 0 && offset <= e.Bytes.Length && length <= e.Bytes.Length - offset ->
        if length = 0 then
            0
        elif offset = 0 && length = e.Bytes.Length then
            e.RefCount <- e.RefCount + 1
            resolveBufferId id
        else
            let out = Array.zeroCreate<byte> length
            blitBytes e.Bytes offset out 0 length
            bufferAlloc t out
    | _ -> 0

let bufferAppend (t: BufferTable) (leftId: int) (rightId: int) : int =
    let leftOpt = tryGetBuffer t leftId
    let rightOpt = tryGetBuffer t rightId
    match leftOpt, rightOpt with
    | Some l, Some r when l.Bytes.Length > 0 && r.Bytes.Length > 0 ->
        if l.Bytes.Length > 0x7FFFFFFF - r.Bytes.Length then
            0
        else
            let out = Array.zeroCreate<byte> (l.Bytes.Length + r.Bytes.Length)
            blitBytes l.Bytes 0 out 0 l.Bytes.Length
            blitBytes r.Bytes 0 out l.Bytes.Length r.Bytes.Length
            bufferAlloc t out
    | Some l, _ when l.Bytes.Length > 0 ->
        l.RefCount <- l.RefCount + 1
        resolveBufferId leftId
    | _, Some r when r.Bytes.Length > 0 ->
        r.RefCount <- r.RefCount + 1
        resolveBufferId rightId
    | _ -> 0

let bufferRelease (t: BufferTable) (id: int) : int =
    match tryGetBuffer t id with
    | Some e ->
        e.RefCount <- e.RefCount - 1
        if e.RefCount <= 0 then
            e.Alive <- false
            e.Bytes <- [||]
        1
    | None -> 0

let bufferTryGetBytes (t: BufferTable) (id: int) : byte[] option =
    match tryGetBuffer t id with
    | Some e -> Some e.Bytes
    | None -> None

// ---- Per-run UTF-8/raw byte buffer builder table ---------------------------

let createBuilderTable () : BuilderTable =
    { Entries = ResizeArray<BuilderEntry>() }

let private tryGetBuilder (bt: BuilderTable) (id: int) : BuilderEntry option =
    if id <= 0 || id > bt.Entries.Count then None
    else
        let b = bt.Entries.[id - 1]
        if b.Active then Some b else None

let private appendBuilderByteRaw (b: BuilderEntry) (v: int) : unit =
    if b.Bytes.Count + 1 > maxBuilderBytes then
        b.Overflowed <- true
    else
        b.Bytes.Add(byte (v &&& 0xFF))

let private appendUtf8Scalar (b: BuilderEntry) (scalar: int) : unit =
    if scalar <= 0x7F then
        appendBuilderByteRaw b scalar
    elif scalar <= 0x7FF then
        if b.Bytes.Count + 2 > maxBuilderBytes then b.Overflowed <- true
        else
            b.Bytes.Add(byte (0xC0 ||| (scalar >>> 6)))
            b.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))
    elif scalar <= 0xFFFF then
        if b.Bytes.Count + 3 > maxBuilderBytes then b.Overflowed <- true
        else
            b.Bytes.Add(byte (0xE0 ||| (scalar >>> 12)))
            b.Bytes.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            b.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))
    else
        if b.Bytes.Count + 4 > maxBuilderBytes then b.Overflowed <- true
        else
            b.Bytes.Add(byte (0xF0 ||| (scalar >>> 18)))
            b.Bytes.Add(byte (0x80 ||| ((scalar >>> 12) &&& 0x3F)))
            b.Bytes.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            b.Bytes.Add(byte (0x80 ||| (scalar &&& 0x3F)))

let private appendUtf8Replacement (b: BuilderEntry) : unit =
    appendUtf8Scalar b 0xFFFD

let builderBegin (bt: BuilderTable) : int =
    bt.Entries.Add {
        Bytes = ResizeArray<byte>()
        Overflowed = false
        PendingHighSurrogate = 0
        Active = true
    }
    bt.Entries.Count

let builderCodeUnit (bt: BuilderTable) (id: int) (codeUnit: int) : int =
    match tryGetBuilder bt id with
    | None -> 0
    | Some b ->
        if codeUnit < 0 || codeUnit > 0xFFFF then
            b.Overflowed <- true
            0
        else
            let appendCurrent () =
                if codeUnit >= 0xD800 && codeUnit <= 0xDBFF then
                    b.PendingHighSurrogate <- codeUnit
                elif codeUnit >= 0xDC00 && codeUnit <= 0xDFFF then
                    appendUtf8Replacement b
                else
                    appendUtf8Scalar b codeUnit
            if b.PendingHighSurrogate <> 0 then
                let high = b.PendingHighSurrogate
                b.PendingHighSurrogate <- 0
                if codeUnit >= 0xDC00 && codeUnit <= 0xDFFF then
                    let scalar = 0x10000 + ((high - 0xD800) <<< 10) + (codeUnit - 0xDC00)
                    appendUtf8Scalar b scalar
                else
                    appendUtf8Replacement b
                    appendCurrent ()
            else
                appendCurrent ()
            if b.Overflowed then 0 else 1

let builderByte (bt: BuilderTable) (id: int) (value: int) : int =
    match tryGetBuilder bt id with
    | None -> 0
    | Some b ->
        if b.Bytes.Count + 1 > maxBuilderBytes then
            b.Overflowed <- true
            0
        else
            b.Bytes.Add(byte (value &&& 0xFF))
            1

let builderCommit (bt: BuilderTable) (buffers: BufferTable) (id: int) : int =
    match tryGetBuilder bt id with
    | None -> 0
    | Some b ->
        b.Active <- false
        if b.PendingHighSurrogate <> 0 then
            b.PendingHighSurrogate <- 0
            appendUtf8Replacement b
        if b.Overflowed then
            b.Bytes.Clear()
            0
        else
            let arr = b.Bytes.ToArray()
            b.Bytes.Clear()
            bufferAlloc buffers arr

let builderAbort (bt: BuilderTable) (id: int) : int =
    match tryGetBuilder bt id with
    | None -> 0
    | Some b ->
        b.Active <- false
        b.Bytes.Clear()
        1

// ---- Pure-F# libm helpers (built on Rbt.Stdlib.Trig) -----------------------

let private mathLn2 = 0.69314718055994530942
let private mathLn10 = 2.30258509299404568402
let private mathEulerE = 2.71828182845904523536

let private mathLn (x: float) : float =
    if System.Double.IsNaN x || x < 0.0 then System.Double.NaN
    elif x = 0.0 then System.Double.NegativeInfinity
    elif System.Double.IsInfinity x then x
    else
        let mutable m = x
        let mutable e = 0
        while m < 0.5 do
            m <- m * 2.0
            e <- e - 1
        while m >= 1.5 do
            m <- m * 0.5
            e <- e + 1
        let t = (m - 1.0) / (m + 1.0)
        let z = t * t
        let mutable p = 1.0 / 21.0
        for i = 9 downto 0 do
            p <- 1.0 / float (2 * i + 1) + z * p
        float e * mathLn2 + 2.0 * t * p

let private mathExp (x: float) : float =
    Rbt.Stdlib.Trig.pow mathEulerE x

let private mathExpm1 (x: float) : float =
    if abs x < 1e-4 then
        let x2 = x * x
        x + x2 * (0.5 + x * (1.0 / 6.0 + x * (1.0 / 24.0)))
    else
        mathExp x - 1.0

let private mathLog1p (x: float) : float =
    if x < -1.0 then System.Double.NaN
    elif x = -1.0 then System.Double.NegativeInfinity
    elif abs x < 1e-4 then
        let x2 = x * x
        x - x2 * (0.5 - x * (1.0 / 3.0 - x * 0.25))
    else
        mathLn (1.0 + x)

let private mathSinh (x: float) : float =
    if abs x < 1e-4 then x + x * x * x / 6.0
    else 0.5 * (mathExp x - mathExp (-x))

let private mathCosh (x: float) : float =
    0.5 * (mathExp x + mathExp (-x))

let private mathTanh (x: float) : float =
    if x > 20.0 then 1.0
    elif x < -20.0 then -1.0
    else mathSinh x / mathCosh x

let private mathHypot (x: float) (y: float) : float =
    let ax = abs x
    let ay = abs y
    if System.Double.IsInfinity ax || System.Double.IsInfinity ay then System.Double.PositiveInfinity
    elif System.Double.IsNaN ax || System.Double.IsNaN ay then System.Double.NaN
    else
        let hi = if ax >= ay then ax else ay
        let lo = if ax >= ay then ay else ax
        if hi = 0.0 then 0.0
        else
            let r = lo / hi
            hi * sqrt (1.0 + r * r)

let private mathCbrt (x: float) : float =
    if System.Double.IsNaN x || System.Double.IsInfinity x || x = 0.0 then x
    else
        let neg = x < 0.0
        let a = if neg then -x else x
        let mutable g = mathExp (mathLn a / 3.0)
        for _ = 1 to 3 do
            g <- (2.0 * g + a / (g * g)) / 3.0
        if neg then -g else g

let private dispatchLibm (name: string) (rdi: int64) (rsi: int64) : int64 option =
    let x = System.BitConverter.Int64BitsToDouble rdi
    let y = System.BitConverter.Int64BitsToDouble rsi
    let boxF (v: float) = Some (System.BitConverter.DoubleToInt64Bits v)
    match name with
    | "sin" -> boxF (Rbt.Stdlib.Trig.sin x)
    | "cos" -> boxF (Rbt.Stdlib.Trig.cos x)
    | "tan" -> boxF (Rbt.Stdlib.Trig.sin x / Rbt.Stdlib.Trig.cos x)
    | "asin" -> boxF (Rbt.Stdlib.Trig.atan2 x (sqrt ((1.0 - x) * (1.0 + x))))
    | "acos" -> boxF (Rbt.Stdlib.Trig.acos x)
    | "atan" -> boxF (Rbt.Stdlib.Trig.atan2 x 1.0)
    | "atan2" -> boxF (Rbt.Stdlib.Trig.atan2 x y)
    | "pow" -> boxF (Rbt.Stdlib.Trig.pow x y)
    | "exp" -> boxF (mathExp x)
    | "expm1" -> boxF (mathExpm1 x)
    | "log" -> boxF (mathLn x)
    | "log2" -> boxF (mathLn x / mathLn2)
    | "log10" -> boxF (mathLn x / mathLn10)
    | "log1p" -> boxF (mathLog1p x)
    | "sinh" -> boxF (mathSinh x)
    | "cosh" -> boxF (mathCosh x)
    | "tanh" -> boxF (mathTanh x)
    | "asinh" ->
        if x >= 0.0 then boxF (mathLn (x + sqrt (x * x + 1.0)))
        else boxF (-mathLn (-x + sqrt (x * x + 1.0)))
    | "acosh" -> boxF (mathLn (x + sqrt (x * x - 1.0)))
    | "atanh" -> boxF (0.5 * mathLn ((1.0 + x) / (1.0 - x)))
    | "hypot" -> boxF (mathHypot x y)
    | "cbrt" -> boxF (mathCbrt x)
    | _ -> None

// ---- RunState & slot dispatch ----------------------------------------------

let createRunStateWithGuestMemAndRng
    (inputBytes: byte[])
    (nowMsFn: unit -> int64)
    (logFn: string -> unit)
    (readGuestFn: int64 -> byte[] -> int -> int -> bool)
    (writeGuestFn: int64 -> byte[] -> int -> int -> bool)
    (fillRandomFn: byte[] -> int -> bool)
    : RunState =
    {
        Buffers = createBufferTable inputBytes
        Builders = createBuilderTable ()
        UniqueKeys = ResizeArray<string>()
        UniqueKeyHits = ResizeArray<int>()
        UnknownKeys = ResizeArray<string>()
        LastKeys = Array.create lastKeysRingSize ""
        LastKeyPos = 0
        LastKeyCount = 0
        TotalSyscalls = 0
        TypeErrorCount = 0
        ClockMs = 0L
        PausedMs = 0L
        NowMs = nowMsFn
        Log = logFn
        ReadGuest = readGuestFn
        WriteGuest = writeGuestFn
        FillRandom = fillRandomFn
        FontQuery = None
        EngineQuery = None
    }

let createRunStateWithGuestMem
    (inputBytes: byte[])
    (nowMsFn: unit -> int64)
    (logFn: string -> unit)
    (readGuestFn: int64 -> byte[] -> int -> int -> bool)
    (writeGuestFn: int64 -> byte[] -> int -> int -> bool)
    : RunState =
    let defaultRng (dst: byte[]) (n: int) =
        for i = 0 to n - 1 do
            dst.[i] <- byte ((i * 73 + 19) &&& 0xFF)
        true
    createRunStateWithGuestMemAndRng inputBytes nowMsFn logFn readGuestFn writeGuestFn defaultRng

let createRunState (inputBytes: byte[]) (nowMsFn: unit -> int64) (logFn: string -> unit) : RunState =
    createRunStateWithGuestMem inputBytes nowMsFn logFn (fun _ _ _ _ -> false) (fun _ _ _ _ -> false)

let private tryReadBytesBlockLength (state: RunState) (blockVa: int64) (maxLen: int) : int option =
    if blockVa = 0L then None
    else
        let hdr = Array.zeroCreate<byte> bytesBlockHeaderSize
        if not (state.ReadGuest blockVa hdr 0 bytesBlockHeaderSize) then None
        elif int hdr.[0] <> heapTagBytesBlock || int hdr.[1] <> bytesBlockWidthByte then None
        else
            let len = readI32Le (fun i -> int hdr.[i]) 4
            if len < 0 || len > maxLen then None
            else Some len

let private bufferFromGuestString (state: RunState) (blockVa: int64) : int64 =
    if blockVa = 0L then -1L
    else
        let hdr = Array.zeroCreate<byte> stringHeaderSize
        if not (state.ReadGuest blockVa hdr 0 stringHeaderSize) then -1L
        elif int hdr.[0] <> heapTagString then -1L
        else
            let rawHdr = readU32Le (fun i -> int hdr.[i]) 0
            let units = int (rawHdr >>> 8)
            if units = 0 then 0L
            elif units < 0 || units > maxBuilderBytes / 2 then -1L
            else
                let rawBytes = Array.zeroCreate<byte> (units * 2)
                if not (state.ReadGuest (blockVa + int64 stringHeaderSize) rawBytes 0 (units * 2)) then -1L
                else
                    let tmp : BuilderEntry = {
                        Bytes = ResizeArray<byte>()
                        Overflowed = false
                        PendingHighSurrogate = 0
                        Active = true
                    }
                    let mutable i = 0
                    while i < units && not tmp.Overflowed do
                        let cu = int rawBytes.[i * 2] ||| (int rawBytes.[i * 2 + 1] <<< 8)
                        if tmp.PendingHighSurrogate <> 0 then
                            let high = tmp.PendingHighSurrogate
                            tmp.PendingHighSurrogate <- 0
                            if cu >= 0xDC00 && cu <= 0xDFFF then
                                let scalar = 0x10000 + ((high - 0xD800) <<< 10) + (cu - 0xDC00)
                                appendUtf8Scalar tmp scalar
                            else
                                appendUtf8Replacement tmp
                                if cu >= 0xD800 && cu <= 0xDBFF then
                                    tmp.PendingHighSurrogate <- cu
                                elif cu >= 0xDC00 && cu <= 0xDFFF then
                                    appendUtf8Replacement tmp
                                else
                                    appendUtf8Scalar tmp cu
                        elif cu >= 0xD800 && cu <= 0xDBFF then
                            tmp.PendingHighSurrogate <- cu
                        elif cu >= 0xDC00 && cu <= 0xDFFF then
                            appendUtf8Replacement tmp
                        else
                            appendUtf8Scalar tmp cu
                        i <- i + 1
                    if tmp.PendingHighSurrogate <> 0 then
                        tmp.PendingHighSurrogate <- 0
                        appendUtf8Replacement tmp
                    if tmp.Overflowed then -1L
                    else int64 (bufferAlloc state.Buffers (tmp.Bytes.ToArray()))

let private recordKeyHit (state: RunState) (key: string) : unit =
    state.LastKeys.[state.LastKeyPos] <- key
    state.LastKeyPos <- (state.LastKeyPos + 1) % lastKeysRingSize
    if state.LastKeyCount < lastKeysRingSize then
        state.LastKeyCount <- state.LastKeyCount + 1
    let mutable found = -1
    let mutable i = 0
    while i < state.UniqueKeys.Count && found < 0 do
        if state.UniqueKeys.[i] = key then found <- i
        i <- i + 1
    if found >= 0 then
        state.UniqueKeyHits.[found] <- state.UniqueKeyHits.[found] + 1
    else
        state.UniqueKeys.Add key
        state.UniqueKeyHits.Add 1
        if state.UniqueKeys.Count <= maxUniqueLoggedKeys then
            state.Log ("[VM-PROBE] SLOT #" + intToDec state.UniqueKeys.Count + ": " + key)

let private recordUnknownKey (state: RunState) (key: string) (rdi: int64) (rsi: int64) : unit =
    let mutable exists = false
    let mutable i = 0
    while i < state.UnknownKeys.Count && not exists do
        if state.UnknownKeys.[i] = key then exists <- true
        i <- i + 1
    if not exists then
        state.UnknownKeys.Add key
        state.Log ("[VM-PROBE] UNIMPL SLOT: " + key + " rdi=0x" + u64ToHex rdi + " rsi=0x" + u64ToHex rsi)

let getLastKeys (state: RunState) : string[] =
    let count = state.LastKeyCount
    let out = Array.create count ""
    let start =
        if count < lastKeysRingSize then 0
        else state.LastKeyPos
    for i = 0 to count - 1 do
        out.[i] <- state.LastKeys.[(start + i) % lastKeysRingSize]
    out

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private makeErrorQueryReply (msg: string) : byte[] =
    let n = msg.Length
    let out = Array.zeroCreate<byte> (5 + n * 2)
    out.[0] <- 2uy
    writeI32Le out 1 n
    for i = 0 to n - 1 do
        let cu = int msg.[i]
        out.[5 + i * 2] <- byte (cu &&& 0xFF)
        out.[6 + i * 2] <- byte ((cu >>> 8) &&& 0xFF)
    out

let private handleEngineQuery (state: RunState) (reqHandle: int) : int64 =
    match tryGetBuffer state.Buffers reqHandle with
    | None ->
        state.Log ("[VM-PROBE] browser_engine_query missing handle=" + intToDec reqHandle)
        int64 (bufferAlloc state.Buffers (makeErrorQueryReply "missing request"))
    | Some entry ->
        let payload = entry.Bytes
        if payload.Length = 0 then
            int64 (bufferAlloc state.Buffers (makeErrorQueryReply "empty request"))
        else
            let tag = int payload.[0]
            let hostHandled =
                match state.EngineQuery with
                | Some fn ->
                    let t0 = state.NowMs ()
                    let res = fn payload
                    let dt = state.NowMs () - t0
                    if dt > 0L then state.PausedMs <- state.PausedMs + dt
                    res
                | None -> None
            let reply =
                match hostHandled with
                | Some (replyBytes, extraChunk) ->
                    match extraChunk with
                    | Some chunk when replyBytes.Length >= 5 ->
                        let ch = bufferAlloc state.Buffers chunk
                        writeI32Le replyBytes 1 ch
                    | _ -> ()
                    replyBytes
                | None ->
                    match tag with
                    | 200 | 201 | 202 | 203 -> [| 0uy |] // mark, diagnostics, traceLayout, captureScrollbar
                    | 21 | 19 | 20 when state.FontQuery.IsSome ->
                        let (replyBytes, extraChunk) = state.FontQuery.Value payload
                        match extraChunk with
                        | Some chunk when replyBytes.Length >= 5 ->
                            let ch = bufferAlloc state.Buffers chunk
                            writeI32Le replyBytes 1 ch
                        | _ -> ()
                        replyBytes
                    | 21 -> [| 21uy; 0uy; 0uy; 0uy; 0uy |] // fontCatalog: none
                    | 19 -> // fontMatch: count entries, each (handle=0, families=0)
                        let count =
                            if payload.Length >= 5 then
                                let c = readI32Le (fun i -> int payload.[i]) 1
                                if c < 0 then 0 elif c > 64 then 64 else c
                            else 0
                        let out = Array.zeroCreate<byte> (5 + count * 8)
                        out.[0] <- 19uy
                        writeI32Le out 1 count
                        out
                    | 20 -> // fontFaceBytes: unavailable (chain=0, total=-1)
                        [| 10uy; 0uy; 0uy; 0uy; 0uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
                    | 22 | 23 -> [| 9uy |] // prefetchSheets, submitForm ack
                    | 7 | 9 | 15 -> [| 12uy |] // pollImage, fontFace, fetchScript: pending/absent
                    | 10 -> [| 11uy; 1uy; 0uy; 0uy; 0uy |] // mediaResource id=1
                    | 205 -> // CookieQuery: read=empty string (tag 1 + len 0), write=ack (tag 9)
                        if payload.Length >= 2 && payload.[1] = 0uy then
                            [| 1uy; 0uy; 0uy; 0uy; 0uy |]
                        else
                            [| 9uy |]
                    | 204 -> // RandomBytesQuery
                        let count =
                            if payload.Length >= 5 then
                                let c = readI32Le (fun i -> int payload.[i]) 1
                                if c < 0 then 0 elif c > 65536 then 65536 else c
                            else 0
                        let rnd = Array.zeroCreate<byte> count
                        if count = 0 || state.FillRandom rnd count then
                            let ch = bufferAlloc state.Buffers rnd
                            let out = Array.zeroCreate<byte> 5
                            out.[0] <- 10uy
                            writeI32Le out 1 ch
                            out
                        else
                            makeErrorQueryReply "rng unavailable"
                    | 2 -> // fetch subresource (not serviced inline)
                        makeErrorQueryReply "offline"
                    | 42 -> // DedicatedWorkerQuery (not supported yet)
                        makeErrorQueryReply "no worker"
                    | _ ->
                        state.Log ("[VM-PROBE] UNIMPL QUERY tag=" + intToDec tag + " len=" + intToDec payload.Length)
                        [| 0uy |]
            // Release request chain now that it has been consumed.
            bufferRelease state.Buffers reqHandle |> ignore
            int64 (bufferAlloc state.Buffers reply)

let private readGuestU64 (state: RunState) (va: int64) : int64 =
    let buf = Array.zeroCreate<byte> 8
    if state.ReadGuest va buf 0 8 then
        readI64Le (fun i -> int buf.[i]) 0
    else 0L

let private handleEngineTypeError (state: RunState) (stackPtr: int64) (isNullVal: int64) : int64 =
    state.TypeErrorCount <- state.TypeErrorCount + 1
    if state.TypeErrorCount <= 8 then
        let retAddr = readGuestU64 state 0x500100000000L
        let ftIdx = readGuestU64 state 0x500100000008L
        let stkCaller = readGuestU64 state (stackPtr + 24L)
        state.Log (
            "[VM-PROBE] TYPE_ERROR #" + intToDec state.TypeErrorCount +
            " ret=0x" + u64ToHex retAddr +
            " stk=0x" + u64ToHex stkCaller +
            " ft=" + int64ToDec ftIdx +
            " isNull=" + (if isNullVal <> 0L then "1" else "0"))
    let slotOff = if isNullVal <> 0L then 232L else 240L
    readGuestU64 state (0x500000000000L + slotOff)

let dispatchSlot
    (state: RunState)
    (key: string)
    (rdi: int64)
    (rsi: int64)
    (rdx: int64)
    (_r10: int64)
    (_r8: int64)
    (_r9: int64)
    : int64 =
    state.TotalSyscalls <- state.TotalSyscalls + 1
    recordKeyHit state key
    let norm = stripManagedPrefix key
    if strStartsWith norm "libm:" then
        let fnName = norm.Substring(5)
        match dispatchLibm fnName rdi rsi with
        | Some res -> res
        | None ->
            recordUnknownKey state key rdi rsi
            0L
    else
        match norm with
        | "browser_engine_query" -> handleEngineQuery state (int rdi)
        | "browser_buffer_from_string" -> bufferFromGuestString state rdi
        | "browser_buffer_length" -> int64 (bufferLength state.Buffers (int rdi))
        | "browser_buffer_u8" -> int64 (bufferU8 state.Buffers (int rdi) (int rsi))
        | "browser_buffer_copy_bytes" ->
            let chain = int rdi
            let blockVa = rsi
            let offset = int rdx
            match tryGetBuffer state.Buffers chain, tryReadBytesBlockLength state blockVa maxInputLen with
            | Some entry, Some blockLen when offset >= 0 && blockLen > 0 && offset < entry.Bytes.Length ->
                let avail = entry.Bytes.Length - offset
                let n = if blockLen < avail then blockLen else avail
                if state.WriteGuest (blockVa + int64 bytesBlockHeaderSize) entry.Bytes offset n then
                    int64 n
                else
                    state.Log ("[VM-PROBE] browser_buffer_copy_bytes writeGuest failed va=0x" + u64ToHex blockVa + " n=" + intToDec n)
                    0L
            | _ -> 0L
        | "browser_buffer_retain" -> int64 (bufferRetain state.Buffers (int rdi))
        | "browser_buffer_slice" -> int64 (bufferSlice state.Buffers (int rdi) (int rsi) (int rdx))
        | "browser_buffer_append" -> int64 (bufferAppend state.Buffers (int rdi) (int rsi))
        | "browser_buffer_release" -> int64 (bufferRelease state.Buffers (int rdi))
        | "browser_buffer_builder_begin" -> int64 (builderBegin state.Builders)
        | "browser_buffer_builder_code_unit" -> int64 (builderCodeUnit state.Builders (int rdi) (int rsi))
        | "browser_buffer_builder_byte" -> int64 (builderByte state.Builders (int rdi) (int rsi))
        | "browser_buffer_builder_bytes" ->
            let builderId = int rdi
            let blockVa = rsi
            let count = int rdx
            match tryGetBuilder state.Builders builderId, tryReadBytesBlockLength state blockVa maxBuilderBytes with
            | Some b, Some blockLen ->
                if count < 0 || count > blockLen || b.Bytes.Count + count > maxBuilderBytes then
                    b.Overflowed <- true
                    0L
                elif count = 0 then
                    1L
                else
                    let tmp = Array.zeroCreate<byte> count
                    if not (state.ReadGuest (blockVa + int64 bytesBlockHeaderSize) tmp 0 count) then
                        state.Log ("[VM-PROBE] browser_buffer_builder_bytes readGuest failed va=0x" + u64ToHex blockVa + " count=" + intToDec count)
                        0L
                    else
                        for i = 0 to count - 1 do
                            b.Bytes.Add tmp.[i]
                        1L
            | _ -> 0L
        | "browser_buffer_builder_commit" -> int64 (builderCommit state.Builders state.Buffers (int rdi))
        | "browser_buffer_builder_abort" -> int64 (builderAbort state.Builders (int rdi))
        | "browser_host_now_ms"
        | "runtime_host_now_ms"
        | "runtime_host_date_now_ms" -> state.NowMs () - state.PausedMs
        | "error:engine_type_error" -> handleEngineTypeError state rdi rsi
        | "browser_compile_page_script"
        | "browser_compile_classic_script" ->
            if rdi > 0L then bufferRelease state.Buffers (int rdi) |> ignore
            0L
        | "browser_begin_page_script_execution"
        | "browser_end_page_script_execution"
        | "browser_begin_classic_script_execution"
        | "browser_end_classic_script_execution"
        | "browser_execute_dynamic_module_script_end"
        | "browser_host_timer_publish_hints"
        | "browser_host_async_ready"
        | "browser_host_timer_callback_debug_enabled"
        | "browser_host_wait_ms"
        | "browser_vm_sweep_async"
        | "browser_vm_next_event"
        | "browser_vm_finish_event"
        | "browser_vm_yield_active"
        | "browser_vm_has_navigation"
        | "browser_take_resolved_modules"
        | "script_source_url"
        | "error_capture_stack"
        | "engine_error_frames"
        | "error:engine_error_frames" -> 0L
        | _ ->
            recordUnknownKey state key rdi rsi
            0L

// ---- Kernel ring-3 runner --------------------------------------------------

#if !HOST_TEST
let private logLine (s: string) : unit =
    putS s
    nl ()

let private findSlotKey (slots: RvmSlot[]) (slotId: int) : string option =
    let mutable found : string option = None
    let mutable i = 0
    while i < slots.Length && found = None do
        if slots.[i].SlotId = slotId then
            found <- Some slots.[i].Key
        i <- i + 1
    found

let private dumpExitBuffer (state: RunState) (handle: int) (scratch: KPtr) : unit =
    match bufferTryGetBytes state.Buffers handle with
    | None ->
        logLine ("[VM-PROBE] exit buffer handle=" + intToDec handle + " (not present)")
    | Some bytes ->
        let take = if bytes.Length < exitDumpMaxBytes then bytes.Length else exitDumpMaxBytes
        logLine ("[VM-PROBE] exit buffer len=" + intToDec bytes.Length + " dump=" + intToDec take)
        if take > 0 && not (kIsNull scratch) then
            for i = 0 to take - 1 do
                let b = int bytes.[i]
                let safe = if b >= 32 && b <= 126 then b else 46 // '.'
                kWr8 scratch (i * 1<bytes>) safe
            let preview = strFromBytes scratch (take * 1<bytes>)
            logLine ("[VM-PROBE] exit preview: " + preview)

let private describeError (e: RvmError) : string =
    match e with
    | Truncated -> "truncated"
    | BadMagic -> "bad magic"
    | BadVersion v -> "bad version " + int64ToDec (int64 v)
    | InvalidHeader m -> "invalid header: " + m
    | InvalidRegion m -> "invalid region: " + m
    | InvalidSlot m -> "invalid slot: " + m
    | InvalidInput m -> "invalid input: " + m

let private copyFrozenRegion (media: FrozenBuf) (sb: Sandbox) (regionIdx: int) (region: RvmRegion) (scratch: KPtr) (pageBuf: byte[]) : bool =
    let mutable copied = 0
    let mutable ok = true
    while ok && copied < region.DataLen do
        let remain = region.DataLen - copied
        let chunk = if remain < pageSize then remain else pageSize
        let srcOff = (region.DataOffset + copied) * 1<bytes>
        if not (bufFrozenCopyOut media srcOff scratch (chunk * 1<bytes>)) then
            ok <- false
        else
            let dstArr = if chunk = pageSize then pageBuf else Array.zeroCreate<byte> chunk
            for k = 0 to chunk - 1 do
                dstArr.[k] <- byte (kRd8 scratch (k * 1<bytes>))
            if region.Flags = flagCodeRx then
                match writeDualCode sb regionIdx copied dstArr with
                | Ok () -> ()
                | Error _ -> ok <- false
            else
                match writeGuest sb (region.UserVa + int64 copied) dstArr 0 chunk with
                | Ok () -> ()
                | Error _ -> ok <- false
        copied <- copied + chunk
    ok

/// Reusable ring-3 VM execution session (supports sequential calls over a
/// looping entry shim while preserving the guest's live heap/DOM world).
type RvmSession = {
    Gate: Ring3Gate
    Root: Domain
    Sandbox: Sandbox
    Slots: RvmSlot[]
    State: RunState
    DefaultInput: byte[]
    Scratch: KPtr
    mutable Closed: bool
}

/// Read the optional `opt/fsc/vm-image` boot object via `fwBootPages`/`fwBootObject`.
let readImage () : FrozenBuf =
    let struct (pgMedia, pgSize) = fwBootPages "opt/fsc/vm-image" (vmImageMaxPages * 1<pages>)
    if pgMedia <> noFrozenBuf then pgMedia
    elif pgSize = -1<bytes> then fwBootObject "opt/fsc/vm-image" (vmImageMaxPages * pageSize)
    else noFrozenBuf

/// Close a reusable ring-3 VM session, releasing its domain and scratch page.
let closeSession (sess: RvmSession) : unit =
    if not sess.Closed then
        sess.Closed <- true
        revokeDomain sess.Root
        if not (kIsNull sess.Scratch) then
            pageFreeK sess.Scratch

/// Parse an RVM1 image from a FrozenBuf, spawn its isolated ring-3 sandbox with
/// W^X sealing on code segments, and return a reusable `RvmSession`.
/// Note: borrows `media` without releasing it so callers retain ownership.
let openSessionWithHost
    (gate: Ring3Gate)
    (media: FrozenBuf)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (logFn: string -> unit)
    : Result<RvmSession, string> =
    if media = noFrozenBuf then
        Error "missing or invalid vm-image"
    else
        let totalLen = bufFrozenLength media
        let scratch = pageAllocK ()
        if totalLen <= 0 || kIsNull scratch then
            if not (kIsNull scratch) then pageFreeK scratch
            Error "empty vm-image or scratch page unavailable"
        else
            let readU8 off = bufFrozenRd8 media (off * 1<bytes>)
            let readString off len =
                if not (bufFrozenCopyOut media (off * 1<bytes>) scratch (len * 1<bytes>)) then ""
                else strFromBytes scratch (len * 1<bytes>)
            let readInput off len =
                let out = Array.zeroCreate<byte> len
                let mutable copied = 0
                let mutable ok = true
                while ok && copied < len do
                    let remain = len - copied
                    let chunk = if remain < pageSize then remain else pageSize
                    if not (bufFrozenCopyOut media ((off + copied) * 1<bytes>) scratch (chunk * 1<bytes>)) then
                        ok <- false
                    else
                        for k = 0 to chunk - 1 do
                            out.[copied + k] <- byte (kRd8 scratch (k * 1<bytes>))
                    copied <- copied + chunk
                if ok then out else [||]
            match parseRvm1FromSource totalLen readU8 readString readInput with
            | RvmErr err ->
                pageFreeK scratch
                Error ("parse error: " + describeError err)
            | RvmOk img ->
                logFn (
                    "[VM-PROBE] loaded RVM1 regions=" + intToDec img.Regions.Length +
                    " slots=" + intToDec img.Slots.Length +
                    " pages=" + intToDec img.TotalPages +
                    " input=" + intToDec img.InputLen +
                    " entry=0x" + u64ToHex img.EntryVa +
                    " stack=0x" + u64ToHex img.StackVa)
                let root = createRootWithGate gate (img.TotalPages + extraDomainPages) 1
                // Extend the RVM1 stack downward by 1 MiB (256 pages) if free so
                // deeply nested HTML/CSS layouts (e.g. HN tables) never overflow the 64 KiB initial stack.
                let mutable stackExtVa = 0L
                let mutable stackExtCount = 0
                for i = 0 to img.Regions.Length - 1 do
                    let r = img.Regions.[i]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    if stackExtVa = 0L && r.Flags = flagPrivateRwNx && img.StackVa >= r.UserVa && img.StackVa <= rEnd then
                        let cand = max userWindowBase (r.UserVa - int64 stackExtPages * pageSize64)
                        let candEnd = r.UserVa
                        let pages = int ((candEnd - cand) / pageSize64)
                        if pages > 0 then
                            let mutable overlaps = false
                            for j = 0 to img.Regions.Length - 1 do
                                let o = img.Regions.[j]
                                let oEnd = o.UserVa + int64 o.Pages * pageSize64
                                if oEnd > cand && o.UserVa < candEnd then overlaps <- true
                            if not overlaps then
                                stackExtVa <- cand
                                stackExtCount <- pages
                let segCount = if stackExtVa <> 0L then img.Regions.Length + 1 else img.Regions.Length
                let segSpecs = Array.zeroCreate<SegmentSpec> segCount
                for i = 0 to img.Regions.Length - 1 do
                    let r = img.Regions.[i]
                    let kind = if r.Flags = flagCodeRx then DualCodeWx else PrivateRwNx
                    segSpecs.[i] <- { UserVa = r.UserVa; Pages = r.Pages; Kind = kind; InitialBytes = None }
                if stackExtVa <> 0L then
                    segSpecs.[img.Regions.Length] <- { UserVa = stackExtVa; Pages = stackExtCount; Kind = PrivateRwNx; InitialBytes = None }
                match spawn root segSpecs img.EntryVa img.StackVa with
                | Error err ->
                    let reason =
                        match err with
                        | Revoked -> "revoked"
                        | Denied -> "denied"
                        | BudgetExceeded -> "budget"
                        | SandboxLimitExceeded -> "sandbox-limit"
                        | InvalidSegment -> "invalid-seg"
                        | InvalidAddress -> "invalid-addr"
                        | NotDirectChild -> "not-direct-child"
                        | CycleDetected -> "cycle"
                        | AlreadyExists -> "exists"
                        | NotFound -> "not-found"
                        | BackendError -> "backend"
                    revokeDomain root
                    pageFreeK scratch
                    Error ("sandbox spawn failed: " + reason + " ext=0x" + u64ToHex stackExtVa + " pages=" + intToDec stackExtCount)
                | Ok sb ->
                    let pageBuf = Array.zeroCreate<byte> pageSize
                    let mutable loadOk = true
                    let mutable ri = 0
                    while loadOk && ri < img.Regions.Length do
                        let r = img.Regions.[ri]
                        if not (copyFrozenRegion media sb ri r scratch pageBuf) then
                            loadOk <- false
                        elif r.Flags = flagCodeRx then
                            match sealRegionRx sb ri with
                            | Ok () -> ()
                            | Error _ -> loadOk <- false
                        ri <- ri + 1
                    if not loadOk then
                        revokeDomain root
                        pageFreeK scratch
                        Error "region stream or W^X seal failed"
                    else
                        let readGuestFn va dst off len =
                            match readGuest sb va dst off len with
                            | Ok () -> true
                            | Error _ -> false
                        let writeGuestFn va src off len =
                            match writeGuest sb va src off len with
                            | Ok () -> true
                            | Error _ -> false
                        let fillRandomFn (dst: byte[]) (n: int) =
                            let mutable off = 0
                            let mutable ok = true
                            while ok && off < n do
                                let chunk = min pageSize (n - off)
                                if cryptoRandom scratch chunk <> 1 then
                                    ok <- false
                                else
                                    for k = 0 to chunk - 1 do
                                        dst.[off + k] <- byte (kRd8 scratch (k * 1<bytes>))
                                    off <- off + chunk
                            ok
                        let state = { createRunStateWithGuestMemAndRng img.InputBytes (fun () -> int64 (nowMs ())) logFn readGuestFn writeGuestFn fillRandomFn with EngineQuery = engineQuery }
                        Ok {
                            Gate = gate
                            Root = root
                            Sandbox = sb
                            Slots = img.Slots
                            State = state
                            DefaultInput = img.InputBytes
                            Scratch = scratch
                            Closed = false
                        }

let openSessionWithFonts
    (gate: Ring3Gate)
    (media: FrozenBuf)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (logFn: string -> unit)
    : Result<RvmSession, string> =
    let eq = Option.map (fun fn (payload: byte[]) ->
        if payload.Length > 0 then
            let t = int payload.[0]
            if t = 19 || t = 20 || t = 21 then Some (fn payload) else None
        else None) fontQuery
    openSessionWithHost gate media eq logFn

let openSession (gate: Ring3Gate) (media: FrozenBuf) (logFn: string -> unit) : Result<RvmSession, string> =
    openSessionWithFonts gate media None logFn

/// Execute one request against a live `RvmSession` by updating handle 1 (aliased
/// by `0x0FFFFF01`) and resuming until the guest yields via syscall `0xFFFF` or `60`.
/// Returns `Ok (replyBytes, syscallsUsed)` on clean return.
let callSession (sess: RvmSession) (inputBytes: byte[]) (syscallLimit: int) : Result<byte[] * int, string> =
    if sess.Closed then
        Error "session closed"
    else
        bufferSetInput sess.State.Buffers inputBytes
        let startSyscalls = sess.State.TotalSyscalls
        let mutable running = true
        let mutable outcome : Result<byte[] * int, string> = Error "timeout"
        while running && (sess.State.TotalSyscalls - startSyscalls) < syscallLimit do
            let mutable sawYield = false
            let mutable yieldChain = 0L
            let handler rax rdi rsi rdx r10 r8 r9 =
                if rax = exitSyscall || rax = vmYieldSyscall then
                    sess.State.TotalSyscalls <- sess.State.TotalSyscalls + 1
                    sawYield <- true
                    yieldChain <- rdi
                    rdi
                else
                    let slotId = int rax
                    let key =
                        match findSlotKey sess.Slots slotId with
                        | Some k -> k
                        | None -> "slot:" + intToDec slotId
                    dispatchSlot sess.State key rdi rsi rdx r10 r8 r9
            match resumeWithGate sess.Gate sess.Sandbox handler with
            | SyscallReturn _ when sawYield ->
                running <- false
                let used = sess.State.TotalSyscalls - startSyscalls
                if yieldChain < 0L then
                    outcome <- Error ("guest returned negative chain=" + int64ToDec yieldChain + " syscalls=" + intToDec used)
                elif yieldChain = 0L then
                    outcome <- Ok ([||], used)
                else
                    let h = int yieldChain
                    match bufferTryGetBytes sess.State.Buffers h with
                    | Some bytes ->
                        bufferRelease sess.State.Buffers h |> ignore
                        outcome <- Ok (bytes, used)
                    | None ->
                        outcome <- Error ("missing output buffer handle=" + intToDec h + " syscalls=" + intToDec used)
            | SyscallReturn _ -> ()
            | Exited code ->
                running <- false
                let used = sess.State.TotalSyscalls - startSyscalls
                outcome <- Error ("guest exited code=" + int64ToDec code + " syscalls=" + intToDec used)
            | Faulted (vec, err, faultLocation) ->
                running <- false
                let used = sess.State.TotalSyscalls - startSyscalls
                let st = sess.Sandbox.State
                let rip = if kIsNull st then 0L else kRd64 st 128<bytes>
                let rax = if kIsNull st then 0L else kRd64 st 0<bytes>
                let rdi = if kIsNull st then 0L else kRd64 st 40<bytes>
                let rsi = if kIsNull st then 0L else kRd64 st 32<bytes>
                let rdx = if kIsNull st then 0L else kRd64 st 24<bytes>
                let rcx = if kIsNull st then 0L else kRd64 st 8<bytes>
                let rbp = if kIsNull st then 0L else kRd64 st 48<bytes>
                let mutable msg =
                    "FAULT vec=" + intToDec vec +
                    " err=" + int64ToDec err +
                    " va=0x" + u64ToHex faultLocation +
                    " rip=0x" + u64ToHex rip +
                    " rax=0x" + u64ToHex rax +
                    " rcx=0x" + u64ToHex rcx +
                    " rdx=0x" + u64ToHex rdx +
                    " rdi=0x" + u64ToHex rdi +
                    " rsi=0x" + u64ToHex rsi +
                    " rbp=0x" + u64ToHex rbp +
                    " syscalls=" + intToDec used
                let last = getLastKeys sess.State
                for k = 0 to last.Length - 1 do
                    msg <- msg + " | last[" + intToDec k + "]=" + last.[k]
                outcome <- Error msg
            | Killed ->
                running <- false
                outcome <- Error ("KILLED syscalls=" + intToDec (sess.State.TotalSyscalls - startSyscalls))
        if running then
            let mutable msg = "timeout syscalls=" + intToDec (sess.State.TotalSyscalls - startSyscalls)
            let last = getLastKeys sess.State
            for k = 0 to last.Length - 1 do
                msg <- msg + " | last[" + intToDec k + "]=" + last.[k]
            outcome <- Error msg
        outcome

let run (gate: Ring3Gate) : unit =
    let media = readImage ()
    if media = noFrozenBuf then
        logLine "[VM-PROBE] FAIL: missing or invalid opt/fsc/vm-image"
    else
        let opened = openSession gate media logLine
        bufFrozenRelease media
        match opened with
        | Error err ->
            logLine ("[VM-PROBE] FAIL: " + err)
        | Ok sess ->
            match callSession sess sess.DefaultInput maxSyscalls with
            | Error err ->
                logLine ("[VM-PROBE] " + err)
                logLine "[VM-PROBE] FAIL"
            | Ok (bytes, used) ->
                logLine ("[VM-PROBE] EXIT chain=2 syscalls=" + intToDec used)
                let take = if bytes.Length < exitDumpMaxBytes then bytes.Length else exitDumpMaxBytes
                logLine ("[VM-PROBE] exit buffer len=" + intToDec bytes.Length + " dump=" + intToDec take)
                if take > 0 then
                    for i = 0 to take - 1 do
                        let b = int bytes.[i]
                        let safe = if b >= 32 && b <= 126 then b else 46
                        kWr8 sess.Scratch (i * 1<bytes>) safe
                    putS "[VM-PROBE] exit preview: "
                    putS (strFromBytes sess.Scratch (take * 1<bytes>))
                    nl ()
                logLine "[VM-PROBE] PASS"
            closeSession sess
#endif
