module WasiP2

// ============================================================================
// WASI Preview 1 & Preview 2 Capability Runtime for rbt-os.
//
// Zero POSIX emulation. Zero ambient authority. Zero global mutable state.
// Every authority is injected explicitly via Capabilities and bound to a
// monotonic generation-tagged WIT-style descriptor table:
//
//   - wasi:cli/stdout            bounded capture / granted output sink
//   - wasi:cli/stderr            bounded capture / granted output sink
//   - wasi:clocks/monotonic-clock monotonic nanosecond clock callback
//   - wasi:clocks/wall-clock     wall nanosecond clock callback
//   - wasi:random/random         injected RNG callback (+ explicit SplitMix64)
//   - wasi:filesystem/types      capability-scoped FsCap matching VfsScope
//                                (strict containment, .. / symlink / absolute
//                                rejection, RO attenuation, byte quotas,
//                                generation revocation)
//   - wasi:sockets/tcp           capability-scoped NetCap with explicit
//                                host:port allowlist, conn & byte quotas
//   - rbt:cap/fonts              attenuated Fonts/1 list/match/default/read
//   - rbt:cap/kv                 scoped immutable/mutable KV store with quotas
//
// Includes:
//   - Pure-F# Wasm v1 binary (.wasm) parser & stack-machine interpreter
//     (fuel-metered, bounds-checked, zero host recursion, fail-closed imports)
//   - Adapters connecting cleanly to user/boxes/WasmProgram.fs and WasmMemory.fs
//   - Self-contained bootProbe () suitable for running on vst KVM
// ============================================================================

#if !HOST_TEST
open Base
open Time
#endif

// ============================================================================
// Limits & constants
// ============================================================================

[<Literal>]
let maxSegmentLen = 56

[<Literal>]
let maxPathDepth = 32

[<Literal>]
let maxKeyLen = 64

[<Literal>]
let maxRandomRequestBytes = 65536

[<Literal>]
let defaultMaxHandles = 64

[<Literal>]
let defaultMaxWasmPages = 4

[<Literal>]
let defaultMaxFuel = 1000000

[<Literal>]
let maxCallDepth = 32

[<Literal>]
let maxStackDepth = 256

[<Literal>]
let maxCodeBytes = 65536

[<Literal>]
let maxFunctions = 64

[<Literal>]
let maxTableSize = 1024

[<Literal>]
let maxTypes = 64

[<Literal>]
let maxImports = 64

[<Literal>]
let maxExports = 64

[<Literal>]
let maxGlobals = 32

[<Literal>]
let maxLocalsPerFunc = 64

[<Literal>]
let maxControlDepth = 32

[<Literal>]
let maxPollables = 32

[<Literal>]
let maxStreamChunkBytes = 65536

[<Literal>]
let maxUtf8Bytes = 65536

[<Literal>]
let maxListElems = 4096

[<Literal>]
let maxCabiDepth = 8

[<Literal>]
let maxCabiRecordFields = 32

[<Literal>]
let maxCabiVariantCases = 65540

[<Literal>]
let maxCabiEnumCases = 65540

[<Literal>]
let maxCabiFlags = 64

[<Literal>]
let maxComponentDepth = 4

[<Literal>]
let maxComponentBytes = 1048576

[<Literal>]
let maxComponentSections = 128

[<Literal>]
let maxComponentCoreModules = 8

[<Literal>]
let maxComponentCoreInstances = 32

[<Literal>]
let maxComponentCoreTypes = 64

[<Literal>]
let maxComponentInstances = 32

[<Literal>]
let maxComponentAliases = 64

[<Literal>]
let maxComponentTypes = 64

[<Literal>]
let maxComponentImports = 64

[<Literal>]
let maxComponentExports = 64

[<Literal>]
let maxComponentCanons = 64

[<Literal>]
let maxComponentDecls = 256

[<Literal>]
let maxComponentValues = 64

[<Literal>]
let maxComponentOwners = 64

[<Literal>]
let maxGuestResources = 256

[<Literal>]
let maxTotalWasmInstances = 64

[<Literal>]
let maxNestedComponents = 16

[<Literal>]
let maxCoreTypeDepth = 4

[<Literal>]
let maxComponentNameLen = 256

[<Literal>]
let maxCustomSectionBytes = 65536

// ============================================================================
// WASI Preview 1 & Preview 2 Error Codes (exact WASI Preview 1 values)
// ============================================================================

type WasiErrno =
    | Success
    | Again
    | Access
    | BadF
    | Busy
    | ConnRefused
    | Exist
    | Fault
    | Inval
    | Io
    | IsDir
    | Loop
    | NoEnt
    | NoSpc
    | NoSys
    | NotDir
    | NotEmpty
    | Overflow
    | Perm
    | Rofs

let errnoToInt (e: WasiErrno) : int =
    match e with
    | Success -> 0
    | Again -> 6
    | Access -> 2
    | BadF -> 8
    | Busy -> 10
    | ConnRefused -> 14
    | Exist -> 20
    | Fault -> 21
    | Inval -> 28
    | Io -> 29
    | IsDir -> 31
    | Loop -> 32
    | NoEnt -> 44
    | NoSys -> 52
    | NotDir -> 54
    | NotEmpty -> 55
    | NoSpc -> 58
    | Overflow -> 61
    | Perm -> 63
    | Rofs -> 69

let errnoName (e: WasiErrno) : string =
    match e with
    | Success -> "success"
    | Again -> "again"
    | Access -> "access"
    | BadF -> "badf"
    | Busy -> "busy"
    | ConnRefused -> "connrefused"
    | Exist -> "exist"
    | Fault -> "fault"
    | Inval -> "inval"
    | Io -> "io"
    | IsDir -> "isdir"
    | Loop -> "loop"
    | NoEnt -> "noent"
    | NoSys -> "nosys"
    | NotDir -> "notdir"
    | NotEmpty -> "notempty"
    | NoSpc -> "nospc"
    | Overflow -> "overflow"
    | Perm -> "perm"
    | Rofs -> "rofs"

type WasiResult<'T> =
    | Ok of 'T
    | Err of WasiErrno

// ============================================================================
// Pure-F# byte, LE, ASCII & SplitMix64 helpers (zero System.* imports)
// ============================================================================

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private cloneBytes (src: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> src.Length
    copyBytes src 0 out 0 src.Length
    out

let private sliceBytes (src: byte[]) (off: int) (len: int) : byte[] =
    let out = Array.zeroCreate<byte> len
    copyBytes src off out 0 len
    out

let private encodeAscii (s: string) : byte[] =
    let n = s.Length
    let out = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        out.[i] <- byte (int s.[i] &&& 0x7F)
        i <- i + 1
    out

let private decodeAscii (src: byte[]) (off: int) (len: int) : string =
    let mutable s = ""
    let mutable i = 0
    while i < len do
        s <- s + string (char (int src.[off + i]))
        i <- i + 1
    s

let private bytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if a.[i] <> b.[i] then same <- false
            i <- i + 1
        same

let private lowerAscii (c: char) : char =
    if c >= 'A' && c <= 'Z' then char (int c + 32) else c

let private strEqCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if lowerAscii a.[i] <> lowerAscii b.[i] then same <- false
            i <- i + 1
        same

let private readU16LE (buf: byte[]) (off: int) : int =
    int buf.[off] ||| (int buf.[off + 1] <<< 8)

let private readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private readI32LE (buf: byte[]) (off: int) : int =
    int (readU32LE buf off)

let private writeU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeI32LE (buf: byte[]) (off: int) (v: int) : unit =
    writeU32LE buf off (uint32 v)

let private writeU64LE (buf: byte[]) (off: int) (v: uint64) : unit =
    writeU32LE buf off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32LE buf (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private readU64LE (buf: byte[]) (off: int) : uint64 =
    let lo = uint64 (readU32LE buf off)
    let hi = uint64 (readU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private writeI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    writeU64LE buf off (uint64 v)

let private readI64LE (buf: byte[]) (off: int) : int64 =
    int64 (readU64LE buf off)

// Pure integer IEEE-754 bit helpers (zero FPU/libm dependency)
let private isF32NaN (bits: uint32) : bool =
    (bits &&& 0x7F800000u) = 0x7F800000u && (bits &&& 0x007FFFFFu) <> 0u

let private isF64NaN (bits: uint64) : bool =
    (bits &&& 0x7FF0000000000000UL) = 0x7FF0000000000000UL && (bits &&& 0x000FFFFFFFFFFFFFUL) <> 0UL

let private f32OrderKey (bits: uint32) : uint32 =
    let mag = bits &&& 0x7FFFFFFFu
    if mag = 0u then 0x80000000u
    elif (bits &&& 0x80000000u) <> 0u then 0xFFFFFFFFu ^^^ bits
    else bits ||| 0x80000000u

let private f64OrderKey (bits: uint64) : uint64 =
    let mag = bits &&& 0x7FFFFFFFFFFFFFFFUL
    if mag = 0UL then 0x8000000000000000UL
    elif (bits &&& 0x8000000000000000UL) <> 0UL then 0xFFFFFFFFFFFFFFFFUL ^^^ bits
    else bits ||| 0x8000000000000000UL

// Safe linear-memory bounds helpers (overflow-free using int64 arithmetic)
let private memRangeOk (memLen: int) (off: int) (len: int) : bool =
    off >= 0 && len >= 0 && int64 off + int64 len <= int64 memLen

let private memReadBytes (mem: byte[]) (memLen: int) (off: int) (len: int) : WasiResult<byte[]> =
    if not (memRangeOk memLen off len) then Err Fault
    else Ok (sliceBytes mem off len)

let private memWriteBytes (mem: byte[]) (memLen: int) (off: int) (data: byte[]) (srcOff: int) (len: int) : WasiResult<unit> =
    if not (memRangeOk memLen off len) || not (memRangeOk data.Length srcOff len) then Err Fault
    else
        copyBytes data srcOff mem off len
        Ok ()

let private memReadAscii (mem: byte[]) (memLen: int) (off: int) (len: int) : WasiResult<string> =
    if not (memRangeOk memLen off len) then Err Fault
    else Ok (decodeAscii mem off len)

let private memReadI32 (mem: byte[]) (memLen: int) (off: int) : WasiResult<int> =
    if not (memRangeOk memLen off 4) then Err Fault
    else Ok (readI32LE mem off)

let private memWriteI32 (mem: byte[]) (memLen: int) (off: int) (v: int) : WasiResult<unit> =
    if not (memRangeOk memLen off 4) then Err Fault
    else
        writeI32LE mem off v
        Ok ()

let private memWriteI64 (mem: byte[]) (memLen: int) (off: int) (v: int64) : WasiResult<unit> =
    if not (memRangeOk memLen off 8) then Err Fault
    else
        writeI64LE mem off v
        Ok ()

let private memReadI64 (mem: byte[]) (memLen: int) (off: int) : WasiResult<int64> =
    if not (memRangeOk memLen off 8) then Err Fault
    else Ok (readI64LE mem off)

// Strict RFC 3629 UTF-8 validation (zero System.* imports).
// Rejects overlong encodings, UTF-16 surrogates (U+D800..U+DFFF),
// code points > U+10FFFF, stray continuation bytes, and truncated sequences.
let validateUtf8 (src: byte[]) (off: int) (len: int) : WasiResult<unit> =
    if not (memRangeOk src.Length off len) then Err Fault
    elif len > maxUtf8Bytes then Err NoSpc
    else
        let stop = off + len
        let mutable i = off
        let mutable ok = true
        while ok && i < stop do
            let b0 = int src.[i]
            if b0 <= 0x7F then
                i <- i + 1
            elif b0 >= 0xC2 && b0 <= 0xDF then
                if i + 1 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    if b1 < 0x80 || b1 > 0xBF then ok <- false
                    else i <- i + 2
            elif b0 = 0xE0 then
                if i + 2 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    if b1 < 0xA0 || b1 > 0xBF || b2 < 0x80 || b2 > 0xBF then ok <- false
                    else i <- i + 3
            elif (b0 >= 0xE1 && b0 <= 0xEC) || (b0 >= 0xEE && b0 <= 0xEF) then
                if i + 2 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    if b1 < 0x80 || b1 > 0xBF || b2 < 0x80 || b2 > 0xBF then ok <- false
                    else i <- i + 3
            elif b0 = 0xED then
                if i + 2 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    if b1 < 0x80 || b1 > 0x9F || b2 < 0x80 || b2 > 0xBF then ok <- false
                    else i <- i + 3
            elif b0 = 0xF0 then
                if i + 3 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    let b3 = int src.[i + 3]
                    if b1 < 0x90 || b1 > 0xBF || b2 < 0x80 || b2 > 0xBF || b3 < 0x80 || b3 > 0xBF then ok <- false
                    else i <- i + 4
            elif b0 >= 0xF1 && b0 <= 0xF3 then
                if i + 3 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    let b3 = int src.[i + 3]
                    if b1 < 0x80 || b1 > 0xBF || b2 < 0x80 || b2 > 0xBF || b3 < 0x80 || b3 > 0xBF then ok <- false
                    else i <- i + 4
            elif b0 = 0xF4 then
                if i + 3 >= stop then ok <- false
                else
                    let b1 = int src.[i + 1]
                    let b2 = int src.[i + 2]
                    let b3 = int src.[i + 3]
                    if b1 < 0x80 || b1 > 0x8F || b2 < 0x80 || b2 > 0xBF || b3 < 0x80 || b3 > 0xBF then ok <- false
                    else i <- i + 4
            else
                ok <- false
        if ok then Ok () else Err Inval

let decodeUtf8Strict (src: byte[]) (off: int) (len: int) : WasiResult<string> =
    match validateUtf8 src off len with
    | Err e -> Err e
    | Ok () ->
        let stop = off + len
        let mutable i = off
        let mutable s = ""
        while i < stop do
            let b0 = int src.[i]
            if b0 <= 0x7F then
                s <- s + string (char b0)
                i <- i + 1
            elif b0 <= 0xDF then
                let b1 = int src.[i + 1]
                let cp = ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
                s <- s + string (char cp)
                i <- i + 2
            elif b0 <= 0xEF then
                let b1 = int src.[i + 1]
                let b2 = int src.[i + 2]
                let cp = ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
                s <- s + string (char cp)
                i <- i + 3
            else
                let b1 = int src.[i + 1]
                let b2 = int src.[i + 2]
                let b3 = int src.[i + 3]
                let cp = ((b0 &&& 0x07) <<< 18) ||| ((b1 &&& 0x3F) <<< 12) ||| ((b2 &&& 0x3F) <<< 6) ||| (b3 &&& 0x3F)
                let u = cp - 0x10000
                let hi = 0xD800 + (u >>> 10)
                let lo = 0xDC00 + (u &&& 0x3FF)
                s <- s + string (char hi) + string (char lo)
                i <- i + 4
        Ok s

let encodeUtf8Strict (s: string) : WasiResult<byte[]> =
    let n = s.Length
    if n > maxUtf8Bytes then Err NoSpc
    else
        let tmp = Array.zeroCreate<byte> (n * 4)
        let mutable outLen = 0
        let mutable i = 0
        let mutable ok = true
        while ok && i < n do
            let c = int s.[i]
            if c <= 0x7F then
                tmp.[outLen] <- byte c
                outLen <- outLen + 1
                i <- i + 1
            elif c <= 0x7FF then
                tmp.[outLen] <- byte (0xC0 ||| (c >>> 6))
                tmp.[outLen + 1] <- byte (0x80 ||| (c &&& 0x3F))
                outLen <- outLen + 2
                i <- i + 1
            elif c >= 0xD800 && c <= 0xDBFF then
                if i + 1 >= n then ok <- false
                else
                    let lo = int s.[i + 1]
                    if lo < 0xDC00 || lo > 0xDFFF then ok <- false
                    else
                        let cp = 0x10000 + (((c - 0xD800) <<< 10) ||| (lo - 0xDC00))
                        tmp.[outLen] <- byte (0xF0 ||| (cp >>> 18))
                        tmp.[outLen + 1] <- byte (0x80 ||| ((cp >>> 12) &&& 0x3F))
                        tmp.[outLen + 2] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
                        tmp.[outLen + 3] <- byte (0x80 ||| (cp &&& 0x3F))
                        outLen <- outLen + 4
                        i <- i + 2
            elif c >= 0xDC00 && c <= 0xDFFF then
                ok <- false // lone low surrogate
            else
                tmp.[outLen] <- byte (0xE0 ||| (c >>> 12))
                tmp.[outLen + 1] <- byte (0x80 ||| ((c >>> 6) &&& 0x3F))
                tmp.[outLen + 2] <- byte (0x80 ||| (c &&& 0x3F))
                outLen <- outLen + 3
                i <- i + 1
        if not ok then Err Inval
        elif outLen > maxUtf8Bytes then Err NoSpc
        else Ok (sliceBytes tmp 0 outLen)

let private splitMix64Next (state: uint64) : struct (uint64 * uint64) =
    let s = state + 0x9E3779B97F4A7C15UL
    let mutable z = s
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z <- z ^^^ (z >>> 31)
    struct (s, z)

let private intToDec (v: int) : string =
    if v = 0 then "0"
    else
        let mutable n = v
        let neg = n < 0
        if neg then n <- -n
        let buf = Array.zeroCreate<byte> 16
        let mutable i = 16
        while n > 0 && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48 + (n % 10))
            n <- n / 10
        if neg && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        decodeAscii buf i (16 - i)

// ============================================================================
// Path & Key Validation (defense in depth matching VfsScope)
// ============================================================================

/// Strictly validate and normalize a relative path within a capability subtree.
/// Rejects: empty (when allowRoot = false), leading '/', trailing '/', '//',
/// '..', '\', NUL, control chars (< 0x20), DEL (>= 0x7F), segment > 56 bytes,
/// depth > 32. Normalizes '.' strictly inside the subtree.
let validateRelPath (allowRoot: bool) (path: string) : WasiResult<string[]> =
    let n = path.Length
    if n = 0 then
        if allowRoot then Ok [||] else Err Inval
    else
        let buf = Array.zeroCreate<string> maxPathDepth
        let mutable count = 0
        let mutable pos = 0
        let mutable ok = true
        if int path.[0] = 47 then ok <- false
        if ok && int path.[n - 1] = 47 then ok <- false
        while ok && pos < n do
            let start = pos
            while ok && pos < n && int path.[pos] <> 47 do
                let c = int path.[pos]
                if c < 32 || c >= 127 || c = 92 then ok <- false
                pos <- pos + 1
            if ok then
                let segLen = pos - start
                if segLen <= 0 || segLen > maxSegmentLen then
                    ok <- false
                else
                    let seg = path.Substring(start, segLen)
                    if seg = ".." then
                        ok <- false
                    elif seg = "." then
                        ()
                    else
                        if count >= maxPathDepth then ok <- false
                        else
                            buf.[count] <- seg
                            count <- count + 1
                if pos < n then
                    pos <- pos + 1
                    if pos >= n || int path.[pos] = 47 then ok <- false
        if not ok then Err Inval
        elif count = 0 then
            if allowRoot then Ok [||] else Err Inval
        else Ok (Array.sub buf 0 count)

let private joinSegments (segs: string[]) : string =
    if segs.Length = 0 then ""
    else
        let mutable s = segs.[0]
        let mutable i = 1
        while i < segs.Length do
            s <- s + "/" + segs.[i]
            i <- i + 1
        s

let private isValidKvKey (key: string) : bool =
    let n = key.Length
    if n < 1 || n > maxKeyLen || key = "." || key = ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int key.[i]
            if c < 33 || c >= 127 || c = 47 || c = 92 then ok <- false
            i <- i + 1
        ok

let private isValidHost (host: string) : bool =
    let n = host.Length
    if n < 1 || n > 128 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int host.[i]
            let validChar =
                (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) ||
                c = 45 || c = 46 || c = 58 // '-', '.', ':' (for IPv6 literals)
            if not validChar then ok <- false
            i <- i + 1
        ok

// ============================================================================
// Capability Interfaces
// ============================================================================

// --- wasi:cli/stdout & wasi:cli/stderr ---

type OutputSink = {
    Write: byte[] -> int -> int -> WasiResult<int>
    ReadCaptured: unit -> byte[]
    BytesWritten: unit -> int
    MaxBytes: int
}

let createCaptureSink (maxBytes: int) : OutputSink =
    let cap = if maxBytes < 0 then 0 else maxBytes
    let buf = Array.zeroCreate<byte> cap
    let mutable used = 0
    { Write = fun data off len ->
        if not (memRangeOk data.Length off len) then Err Inval
        elif len = 0 then Ok 0
        elif used + len > cap then Err NoSpc
        else
            copyBytes data off buf used len
            used <- used + len
            Ok len
      ReadCaptured = fun () ->
        sliceBytes buf 0 used
      BytesWritten = fun () -> used
      MaxBytes = cap }

let createCallbackSink (maxBytes: int) (cb: byte[] -> int -> int -> WasiResult<int>) : OutputSink =
    let cap = if maxBytes < 0 then 0 else maxBytes
    let mutable used = 0
    { Write = fun data off len ->
        if not (memRangeOk data.Length off len) then Err Inval
        elif len = 0 then Ok 0
        elif used + len > cap then Err NoSpc
        else
            match cb data off len with
            | Err e -> Err e
            | Ok n ->
                if n < 0 || n > len then Err Io
                else
                    used <- used + n
                    Ok n
      ReadCaptured = fun () -> [||]
      BytesWritten = fun () -> used
      MaxBytes = cap }

// --- wasi:clocks/monotonic-clock & wasi:clocks/wall-clock ---

type MonotonicClockCap = {
    NowNs: unit -> WasiResult<int64>
    ResolutionNs: unit -> WasiResult<int64>
}

type WallClockCap = {
    NowNs: unit -> WasiResult<int64>
    ResolutionNs: unit -> WasiResult<int64>
}

let createMonotonicClockCap (nowFn: unit -> int64) (resNs: int64) : MonotonicClockCap =
    { NowNs = fun () -> Ok (nowFn ())
      ResolutionNs = fun () -> Ok resNs }

let createMonotonicClockCapChecked (nowFn: unit -> WasiResult<int64>) (resFn: unit -> WasiResult<int64>) : MonotonicClockCap =
    { NowNs = nowFn
      ResolutionNs = resFn }

let createWallClockCap (nowFn: unit -> int64) (resNs: int64) : WallClockCap =
    { NowNs = fun () -> Ok (nowFn ())
      ResolutionNs = fun () -> Ok resNs }

let createWallClockCapChecked (nowFn: unit -> WasiResult<int64>) (resFn: unit -> WasiResult<int64>) : WallClockCap =
    { NowNs = nowFn
      ResolutionNs = resFn }

/// Safe ungranted monotonic-clock stub (zero ambient time access).
let ungrantedMonotonicClockCap : MonotonicClockCap =
    { NowNs = fun () -> Err Perm
      ResolutionNs = fun () -> Err Perm }

/// Safe ungranted wall-clock stub (zero ambient RTC/wall-time access).
let ungrantedWallClockCap : WallClockCap =
    { NowNs = fun () -> Err Perm
      ResolutionNs = fun () -> Err Perm }

type ClockCap = {
    NowMonotonicNs: unit -> int64
    ResolutionMonotonicNs: unit -> int64
    NowWallNs: unit -> int64
    ResolutionWallNs: unit -> int64
}

let createClockCap (monoFn: unit -> int64) (monoResNs: int64) (wallFn: unit -> int64) (wallResNs: int64) : ClockCap =
    { NowMonotonicNs = monoFn
      ResolutionMonotonicNs = fun () -> monoResNs
      NowWallNs = wallFn
      ResolutionWallNs = fun () -> wallResNs }

#if !HOST_TEST
let kernelClockCap (wallBaseNs: int64) : ClockCap =
    let mono () = int64 (nowUs ()) * 1000L
    let wall () = wallBaseNs + mono ()
    createClockCap mono 1000L wall 1000L
#endif

// --- wasi:random/random ---

type RngCap = {
    FillBytes: byte[] -> int -> int -> WasiResult<unit>
}

let createRngCap (fill: byte[] -> int -> int -> WasiResult<unit>) : RngCap =
    { FillBytes = fill }

/// Safe ungranted RNG stub (zero ambient entropy access).
let ungrantedRngCap : RngCap =
    { FillBytes = fun _ _ _ -> Err Perm }

/// Explicit deterministic SplitMix64 RNG (zero global state).
let deterministicRng (seed: uint64) : RngCap =
    let mutable st = seed
    { FillBytes = fun dst off len ->
        if not (memRangeOk dst.Length off len) || len > maxRandomRequestBytes then Err Inval
        else
            let mutable i = 0
            while i < len do
                let struct (ns, z) = splitMix64Next st
                st <- ns
                let mutable b = 0
                while b < 8 && i < len do
                    dst.[off + i] <- byte ((z >>> (b * 8)) &&& 0xFFUL)
                    i <- i + 1
                    b <- b + 1
            Ok () }

// --- wasi:filesystem/types (abstract FsCap matching VfsScope) ---

type FsRights =
    | FsReadOnly
    | FsReadWrite

type FsEntryKind =
    | FsFile
    | FsDir
    | FsSymlink

type FsStat = {
    Kind: FsEntryKind
    Size: int64
}

type FsDirEntry = {
    Name: string
    Kind: FsEntryKind
    Size: int64
}

type FsCap = {
    IsLive: unit -> bool
    Rights: unit -> FsRights
    ByteQuota: unit -> int64
    Stat: string -> WasiResult<FsStat>
    List: string -> WasiResult<FsDirEntry[]>
    ReadFile: string -> WasiResult<byte[]>
    WriteFile: string -> byte[] -> WasiResult<unit>
    Delete: string -> WasiResult<unit>
    Mkdir: string -> WasiResult<unit>
    Revoke: unit -> unit
}

type private MemFsEntry = {
    mutable Path: string
    mutable Kind: FsEntryKind
    mutable Data: byte[]
}

/// Self-contained in-memory FsCap with strict containment, symlink rejection,
/// read-only attenuation, byte quota, entry quota, and generation revocation.
/// Useful for unit tests, isolated ephemeral sandboxes, and bootProbe ().
let createMemFsCap
    (rights: FsRights)
    (byteQuota: int64)
    (entryQuota: int)
    (seed: (string * FsEntryKind * byte[])[])
    : FsCap =
    let mutable entries : MemFsEntry[] = Array.zeroCreate<MemFsEntry> seed.Length
    let mutable count = 0
    for i = 0 to seed.Length - 1 do
        let (p, k, d) = seed.[i]
        match validateRelPath true p with
        | Ok segs ->
            let norm = joinSegments segs
            entries.[count] <- { Path = norm; Kind = k; Data = cloneBytes d }
            count <- count + 1
        | Err _ -> ()
    let mutable revoked = false
    let mutable curRights = rights

    let findIdx (norm: string) : int =
        let mutable found = -1
        let mutable i = 0
        while i < count && found < 0 do
            if entries.[i].Path = norm then found <- i
            i <- i + 1
        found

    let totalUsedBytes () : int64 =
        let mutable used = 0L
        for i = 0 to count - 1 do
            if entries.[i].Kind = FsFile then
                used <- used + int64 entries.[i].Data.Length
        used

    let checkNoSymlinkPrefix (segs: string[]) : bool =
        let mutable ok = true
        let mutable prefix = ""
        let mutable i = 0
        while ok && i < segs.Length do
            prefix <- if i = 0 then segs.[i] else prefix + "/" + segs.[i]
            let idx = findIdx prefix
            if idx >= 0 && entries.[idx].Kind = FsSymlink then ok <- false
            i <- i + 1
        ok

    let ensureRoom (extra: int) =
        if count + extra > entries.Length then
            let newCap = max (entries.Length * 2) (max 8 (count + extra))
            let grown = Array.zeroCreate<MemFsEntry> newCap
            for i = 0 to count - 1 do grown.[i] <- entries.[i]
            entries <- grown

    let normAndCheck (allowRoot: bool) (path: string) : WasiResult<string> =
        if revoked then Err Perm
        else
            match validateRelPath allowRoot path with
            | Err e -> Err e
            | Ok segs ->
                if not (checkNoSymlinkPrefix segs) then Err Loop
                else Ok (joinSegments segs)

    let statImpl (path: string) : WasiResult<FsStat> =
        match normAndCheck true path with
        | Err e -> Err e
        | Ok "" -> Ok { Kind = FsDir; Size = 0L }
        | Ok norm ->
            let idx = findIdx norm
            if idx < 0 then Err NoEnt
            else
                let e = entries.[idx]
                match e.Kind with
                | FsSymlink -> Err Loop
                | FsDir -> Ok { Kind = FsDir; Size = 0L }
                | FsFile -> Ok { Kind = FsFile; Size = int64 e.Data.Length }

    let listImpl (path: string) : WasiResult<FsDirEntry[]> =
        match normAndCheck true path with
        | Err e -> Err e
        | Ok norm ->
            let mutable dirOk = norm = ""
            if not dirOk then
                let idx = findIdx norm
                if idx < 0 then dirOk <- false
                elif entries.[idx].Kind = FsSymlink then dirOk <- false
                else dirOk <- entries.[idx].Kind = FsDir
            if not dirOk then
                if norm <> "" then
                    let idx = findIdx norm
                    if idx < 0 then Err NoEnt
                    elif entries.[idx].Kind = FsSymlink then Err Loop
                    else Err NotDir
                else Err NotDir
            else
                let prefix = if norm = "" then "" else norm + "/"
                let plen = prefix.Length
                let tmp = Array.zeroCreate<FsDirEntry> count
                let mutable nOut = 0
                for i = 0 to count - 1 do
                    let ep = entries.[i].Path
                    if ep.Length > plen && (plen = 0 || ep.Substring(0, plen) = prefix) then
                        let rest = ep.Substring(plen)
                        // Direct child only (no '/')
                        let mutable hasSlash = false
                        let mutable j = 0
                        while j < rest.Length && not hasSlash do
                            if rest.[j] = '/' then hasSlash <- true
                            j <- j + 1
                        if not hasSlash then
                            let e = entries.[i]
                            let sz = if e.Kind = FsFile then int64 e.Data.Length else 0L
                            tmp.[nOut] <- { Name = rest; Kind = e.Kind; Size = sz }
                            nOut <- nOut + 1
                Ok (Array.sub tmp 0 nOut)

    let readImpl (path: string) : WasiResult<byte[]> =
        match normAndCheck false path with
        | Err e -> Err e
        | Ok norm ->
            let idx = findIdx norm
            if idx < 0 then Err NoEnt
            else
                match entries.[idx].Kind with
                | FsSymlink -> Err Loop
                | FsDir -> Err IsDir
                | FsFile -> Ok (cloneBytes entries.[idx].Data)

    let writeImpl (path: string) (data: byte[]) : WasiResult<unit> =
        if revoked then Err Perm
        elif curRights <> FsReadWrite then Err Rofs
        else
            match normAndCheck false path with
            | Err e -> Err e
            | Ok norm ->
                // Check parent exists and is a dir if nested
                let mutable lastSlash = -1
                for i = 0 to norm.Length - 1 do
                    if norm.[i] = '/' then lastSlash <- i
                let parentOk =
                    if lastSlash < 0 then true
                    else
                        let pIdx = findIdx (norm.Substring(0, lastSlash))
                        pIdx >= 0 && entries.[pIdx].Kind = FsDir
                if not parentOk then Err NoEnt
                else
                    let idx = findIdx norm
                    let used = totalUsedBytes ()
                    if idx >= 0 then
                        match entries.[idx].Kind with
                        | FsSymlink -> Err Loop
                        | FsDir -> Err IsDir
                        | FsFile ->
                            let oldSz = int64 entries.[idx].Data.Length
                            let newTotal = used - oldSz + int64 data.Length
                            if newTotal > byteQuota then Err NoSpc
                            else
                                entries.[idx].Data <- cloneBytes data
                                Ok ()
                    else
                        if count >= entryQuota then Err NoSpc
                        elif used + int64 data.Length > byteQuota then Err NoSpc
                        else
                            ensureRoom 1
                            entries.[count] <- { Path = norm; Kind = FsFile; Data = cloneBytes data }
                            count <- count + 1
                            Ok ()

    let deleteImpl (path: string) : WasiResult<unit> =
        if revoked then Err Perm
        elif curRights <> FsReadWrite then Err Rofs
        else
            match normAndCheck false path with
            | Err e -> Err e
            | Ok norm ->
                let idx = findIdx norm
                if idx < 0 then Err NoEnt
                elif entries.[idx].Kind = FsDir then
                    let prefix = norm + "/"
                    let mutable nonEmpty = false
                    for i = 0 to count - 1 do
                        let ep = entries.[i].Path
                        if ep.Length > prefix.Length && ep.Substring(0, prefix.Length) = prefix then
                            nonEmpty <- true
                    if nonEmpty then Err NotEmpty
                    else
                        count <- count - 1
                        entries.[idx] <- entries.[count]
                        Ok ()
                else
                    count <- count - 1
                    entries.[idx] <- entries.[count]
                    Ok ()

    let mkdirImpl (path: string) : WasiResult<unit> =
        if revoked then Err Perm
        elif curRights <> FsReadWrite then Err Rofs
        else
            match normAndCheck false path with
            | Err e -> Err e
            | Ok norm ->
                if findIdx norm >= 0 then Err Exist
                elif count >= entryQuota then Err NoSpc
                else
                    ensureRoom 1
                    entries.[count] <- { Path = norm; Kind = FsDir; Data = [||] }
                    count <- count + 1
                    Ok ()

    { IsLive = fun () -> not revoked
      Rights = fun () -> curRights
      ByteQuota = fun () -> byteQuota
      Stat = statImpl
      List = listImpl
      ReadFile = readImpl
      WriteFile = writeImpl
      Delete = deleteImpl
      Mkdir = mkdirImpl
      Revoke = fun () ->
        revoked <- true
        curRights <- FsReadOnly }

#if !HOST_TEST
/// Bridge an existing VfsScope.Grant directly into a WASI Preview 2 FsCap.
let fsCapOfVfsScope (grant: VfsScope.Grant) : FsCap =
    let mapErr (e: VfsScope.ScopeError) : WasiErrno =
        match e with
        | VfsScope.Revoked -> Perm
        | VfsScope.InvalidPath -> Inval
        | VfsScope.Denied -> Access
        | VfsScope.QuotaExceeded -> NoSpc
        | VfsScope.EntryLimitExceeded -> NoSpc
        | VfsScope.NotFound -> NoEnt
        | VfsScope.AlreadyExists -> Exist
        | VfsScope.IsDirectory -> IsDir
        | VfsScope.NotDirectory -> NotDir
        | VfsScope.NotEmpty -> NotEmpty
        | VfsScope.BackendError -> Io
    let mapKind (k: VfsScope.EntryKind) : FsEntryKind =
        match k with
        | VfsScope.File -> FsFile
        | VfsScope.Dir -> FsDir
    { IsLive = fun () -> VfsScope.isLive grant
      Rights = fun () ->
        match VfsScope.grantRights grant with
        | VfsScope.ReadOnly -> FsReadOnly
        | VfsScope.ReadWrite -> FsReadWrite
      ByteQuota = fun () -> VfsScope.grantByteQuota grant
      Stat = fun path ->
        match VfsScope.stat grant path with
        | VfsScope.Ok s -> Ok { Kind = mapKind s.Kind; Size = s.Size }
        | VfsScope.Err e -> Err (mapErr e)
      List = fun path ->
        match VfsScope.list grant path with
        | VfsScope.Ok arr ->
            let out = Array.zeroCreate<FsDirEntry> arr.Length
            for i = 0 to arr.Length - 1 do
                out.[i] <- { Name = arr.[i].Name; Kind = mapKind arr.[i].Kind; Size = arr.[i].Size }
            Ok out
        | VfsScope.Err e -> Err (mapErr e)
      ReadFile = fun path ->
        match VfsScope.read grant path with
        | VfsScope.Ok b -> Ok b
        | VfsScope.Err e -> Err (mapErr e)
      WriteFile = fun path data ->
        match VfsScope.write grant path data with
        | VfsScope.Ok () -> Ok ()
        | VfsScope.Err e -> Err (mapErr e)
      Delete = fun path ->
        match VfsScope.delete grant path with
        | VfsScope.Ok () -> Ok ()
        | VfsScope.Err e -> Err (mapErr e)
      Mkdir = fun path ->
        match VfsScope.mkdir grant path with
        | VfsScope.Ok () -> Ok ()
        | VfsScope.Err e -> Err (mapErr e)
      Revoke = fun () -> VfsScope.revoke grant }
#endif

// --- wasi:sockets/tcp (capability-scoped NetCap with explicit allowlist) ---

type TcpAllowRule = {
    Host: string
    Port: int
}

type TcpSocketOps = {
    Connect: string -> int -> WasiResult<int>
    Send: int -> byte[] -> WasiResult<int>
    Recv: int -> int -> WasiResult<byte[]>
    Close: int -> unit
}

type NetCap = {
    Allowlist: TcpAllowRule[]
    MaxConnections: int
    MaxBytesTx: int64
    MaxBytesRx: int64
    Ops: TcpSocketOps
    mutable ActiveConnections: int
    mutable BytesTx: int64
    mutable BytesRx: int64
    mutable Revoked: bool
}

let createNetCap
    (allowlist: TcpAllowRule[])
    (maxConnections: int)
    (maxBytesTx: int64)
    (maxBytesRx: int64)
    (ops: TcpSocketOps)
    : NetCap =
    let rules = Array.zeroCreate<TcpAllowRule> allowlist.Length
    for i = 0 to allowlist.Length - 1 do rules.[i] <- allowlist.[i]
    { Allowlist = rules
      MaxConnections = max 0 maxConnections
      MaxBytesTx = max 0L maxBytesTx
      MaxBytesRx = max 0L maxBytesRx
      Ops = ops
      ActiveConnections = 0
      BytesTx = 0L
      BytesRx = 0L
      Revoked = false }

let isTcpAllowed (net: NetCap) (host: string) (port: int) : bool =
    if net.Revoked || port <= 0 || port > 65535 || not (isValidHost host) then false
    else
        let mutable ok = false
        let mutable i = 0
        while not ok && i < net.Allowlist.Length do
            let r = net.Allowlist.[i]
            if r.Port = port && strEqCI r.Host host then ok <- true
            i <- i + 1
        ok

/// Pure in-memory loopback TCP backend for tests and bootProbe ().
let createMockTcpOps (echo: bool) : TcpSocketOps =
    let maxSocks = 16
    let openFlags = Array.zeroCreate<bool> maxSocks
    let rxBufs : byte[][] = Array.init maxSocks (fun _ -> [||])
    { Connect = fun _host _port ->
        let mutable slot = -1
        let mutable i = 0
        while i < maxSocks && slot < 0 do
            if not openFlags.[i] then slot <- i
            i <- i + 1
        if slot < 0 then Err NoSpc
        else
            openFlags.[slot] <- true
            rxBufs.[slot] <- [||]
            Ok (slot + 1)
      Send = fun sockId data ->
        let idx = sockId - 1
        if idx < 0 || idx >= maxSocks || not openFlags.[idx] then Err BadF
        else
            if echo then
                let prev = rxBufs.[idx]
                let merged = Array.zeroCreate<byte> (prev.Length + data.Length)
                copyBytes prev 0 merged 0 prev.Length
                copyBytes data 0 merged prev.Length data.Length
                rxBufs.[idx] <- merged
            Ok data.Length
      Recv = fun sockId maxLen ->
        let idx = sockId - 1
        if idx < 0 || idx >= maxSocks || not openFlags.[idx] then Err BadF
        elif maxLen < 0 then Err Inval
        else
            let cur = rxBufs.[idx]
            let take = min maxLen cur.Length
            let out = sliceBytes cur 0 take
            rxBufs.[idx] <- sliceBytes cur take (cur.Length - take)
            Ok out
      Close = fun sockId ->
        let idx = sockId - 1
        if idx >= 0 && idx < maxSocks then
            openFlags.[idx] <- false
            rxBufs.[idx] <- [||] }

// --- rbt:cap/fonts (attenuated Fonts/1 list/match/default/read) ---

type FontsCap = {
    IsLive: unit -> bool
    Default: unit -> WasiResult<int>
    List: unit -> WasiResult<string>
    Match: string -> WasiResult<string>
    Read: int -> WasiResult<byte[]>
    Revoke: unit -> unit
}

type FontCatalogEntry = {
    Handle: int
    Family: string
    Weight: int
    Italic: bool
    Data: byte[]
}

let private formatFontLine (e: FontCatalogEntry) : string =
    intToDec e.Handle + "|" + e.Family + "|" + intToDec e.Weight + "|" + (if e.Italic then "1" else "0")

/// Pure in-memory attenuated Fonts/1 capability (for host tests & bootProbe).
let createMemFontsCap (entries: FontCatalogEntry[]) (allowedFamilies: string[] option) (maxWeight: int option) (allowItalic: bool) : FontsCap =
    let cloned = Array.zeroCreate<FontCatalogEntry> entries.Length
    for i = 0 to entries.Length - 1 do
        let e = entries.[i]
        cloned.[i] <- { Handle = e.Handle; Family = e.Family; Weight = e.Weight; Italic = e.Italic; Data = cloneBytes e.Data }
    let mutable revoked = false
    let isAllowed (e: FontCatalogEntry) : bool =
        if revoked then false
        else
            let famOk =
                match allowedFamilies with
                | None -> true
                | Some fams ->
                    let mutable found = false
                    let mutable i = 0
                    while not found && i < fams.Length do
                        if strEqCI fams.[i] e.Family then found <- true
                        i <- i + 1
                    found
            let wtOk =
                match maxWeight with
                | None -> true
                | Some mw -> e.Weight <= mw
            let itOk = allowItalic || not e.Italic
            famOk && wtOk && itOk
    { IsLive = fun () -> not revoked
      Default = fun () ->
        if revoked then Err Perm
        else
            let mutable best = 0
            let mutable i = 0
            while best = 0 && i < cloned.Length do
                if isAllowed cloned.[i] then best <- cloned.[i].Handle
                i <- i + 1
            Ok best
      List = fun () ->
        if revoked then Err Perm
        else
            let mutable s = ""
            let mutable first = true
            for i = 0 to cloned.Length - 1 do
                if isAllowed cloned.[i] then
                    if not first then s <- s + "\n"
                    s <- s + formatFontLine cloned.[i]
                    first <- false
            Ok s
      Match = fun spec ->
        if revoked then Err Perm
        else
            let mutable target = spec
            let mutable wantItalic = false
            let mutable wantWeight = 400
            if target.Length > 7 && strEqCI (target.Substring(target.Length - 7)) ":italic" then
                wantItalic <- true
                target <- target.Substring(0, target.Length - 7)
            if target.Length > 5 && strEqCI (target.Substring(target.Length - 5)) ":bold" then
                wantWeight <- 700
                target <- target.Substring(0, target.Length - 5)
            let mutable bestIdx = -1
            let mutable bestScore = -1
            for i = 0 to cloned.Length - 1 do
                let e = cloned.[i]
                if isAllowed e then
                    let tier = if strEqCI e.Family target then 2 else 1
                    let itBonus = if e.Italic = wantItalic then 500 else 0
                    let wtDiff = if e.Weight >= wantWeight then e.Weight - wantWeight else wantWeight - e.Weight
                    let score = tier * 10000 + itBonus + max 0 (999 - wtDiff)
                    if score > bestScore then
                        bestScore <- score
                        bestIdx <- i
            if bestIdx < 0 then Ok "" else Ok (formatFontLine cloned.[bestIdx])
      Read = fun h ->
        if revoked then Err Perm
        else
            let mutable found : byte[] option = None
            let mutable i = 0
            while found.IsNone && i < cloned.Length do
                let e = cloned.[i]
                if e.Handle = h && isAllowed e then found <- Some (cloneBytes e.Data)
                i <- i + 1
            match found with
            | Some d -> Ok d
            | None -> Err Access
      Revoke = fun () -> revoked <- true }

#if !HOST_TEST
/// Bridge an existing attenuated Fonts.View directly into rbt:cap/fonts.
let fontsCapOfView (view: Fonts.View) : FontsCap =
    { IsLive = fun () -> not (Fonts.isRevoked view)
      Default = fun () ->
        if Fonts.isRevoked view then Err Perm
        else
            match Fonts.defaultFace view with
            | Some info -> Ok info.Handle
            | None -> Ok 0
      List = fun () ->
        if Fonts.isRevoked view then Err Perm
        else Ok (Fonts.formatList view)
      Match = fun spec ->
        if Fonts.isRevoked view then Err Perm
        else Ok (Fonts.formatMatch view spec)
      Read = fun h ->
        if Fonts.isRevoked view then Err Perm
        else
            match Fonts.readFace view h with
            | Some bytes -> Ok bytes
            | None -> Err Access
      Revoke = fun () -> Fonts.revoke view }
#endif

// --- rbt:cap/kv (scoped immutable/mutable KV store) ---

type KvRights =
    | KvReadOnly
    | KvReadWrite

type private KvEntry = {
    mutable Key: string
    mutable Value: byte[]
}

type KvCap = {
    IsLive: unit -> bool
    Rights: unit -> KvRights
    Get: string -> WasiResult<byte[]>
    Set: string -> byte[] -> WasiResult<unit>
    Delete: string -> WasiResult<unit>
    Exists: string -> WasiResult<bool>
    ListKeys: unit -> WasiResult<string[]>
    AttenuateReadOnly: unit -> KvCap
    Revoke: unit -> unit
}

let createKvCap (rights: KvRights) (maxKeys: int) (maxBytes: int64) (seed: (string * byte[])[]) : KvCap =
    let keyCap = max 0 maxKeys
    let byteCap = max 0L maxBytes
    let mutable items = Array.zeroCreate<KvEntry> (max 1 seed.Length)
    let mutable count = 0
    let mutable usedBytes = 0L
    for i = 0 to seed.Length - 1 do
        let (k, v) = seed.[i]
        if isValidKvKey k && count < keyCap && usedBytes + int64 v.Length <= byteCap then
            items.[count] <- { Key = k; Value = cloneBytes v }
            count <- count + 1
            usedBytes <- usedBytes + int64 v.Length
    let mutable revoked = false

    let findIdx (key: string) : int =
        let mutable found = -1
        let mutable i = 0
        while i < count && found < 0 do
            if items.[i].Key = key then found <- i
            i <- i + 1
        found

    let ensureRoom () =
        if count >= items.Length then
            let grown = Array.zeroCreate<KvEntry> (max 8 (items.Length * 2))
            for i = 0 to count - 1 do grown.[i] <- items.[i]
            items <- grown

    let rec makeView (viewRights: KvRights) (parentRevoked: unit -> bool) : KvCap =
        let mutable viewRev = false
        let live () = not revoked && not viewRev && not (parentRevoked ())
        { IsLive = live
          Rights = fun () -> viewRights
          Get = fun key ->
            if not (live ()) then Err Perm
            elif not (isValidKvKey key) then Err Inval
            else
                let idx = findIdx key
                if idx < 0 then Err NoEnt else Ok (cloneBytes items.[idx].Value)
          Set = fun key value ->
            if not (live ()) then Err Perm
            elif viewRights <> KvReadWrite then Err Rofs
            elif not (isValidKvKey key) then Err Inval
            else
                let idx = findIdx key
                if idx >= 0 then
                    let newTotal = usedBytes - int64 items.[idx].Value.Length + int64 value.Length
                    if newTotal > byteCap then Err NoSpc
                    else
                        usedBytes <- newTotal
                        items.[idx].Value <- cloneBytes value
                        Ok ()
                else
                    if count >= keyCap || usedBytes + int64 value.Length > byteCap then Err NoSpc
                    else
                        ensureRoom ()
                        items.[count] <- { Key = key; Value = cloneBytes value }
                        count <- count + 1
                        usedBytes <- usedBytes + int64 value.Length
                        Ok ()
          Delete = fun key ->
            if not (live ()) then Err Perm
            elif viewRights <> KvReadWrite then Err Rofs
            elif not (isValidKvKey key) then Err Inval
            else
                let idx = findIdx key
                if idx < 0 then Err NoEnt
                else
                    usedBytes <- usedBytes - int64 items.[idx].Value.Length
                    count <- count - 1
                    items.[idx] <- items.[count]
                    Ok ()
          Exists = fun key ->
            if not (live ()) then Err Perm
            elif not (isValidKvKey key) then Err Inval
            else Ok (findIdx key >= 0)
          ListKeys = fun () ->
            if not (live ()) then Err Perm
            else
                let out = Array.zeroCreate<string> count
                for i = 0 to count - 1 do out.[i] <- items.[i].Key
                Ok out
          AttenuateReadOnly = fun () ->
            makeView KvReadOnly (fun () -> not (live ()))
          Revoke = fun () ->
            viewRev <- true }

    let root = makeView rights (fun () -> false)
    { root with Revoke = fun () -> revoked <- true }

// ============================================================================
// WIT-Style Generation-Tagged Descriptor Table & Host Instance
// ============================================================================

type Handle = {
    Id: int
    Generation: int64
}

let packHandle (h: Handle) : int64 =
    let slotPart = int64 (h.Id &&& 0xFFFF)
    let genPart = (h.Generation &&& 0xFFFFFFFFFFFFL) <<< 16
    slotPart ||| genPart

let unpackHandle (raw: int64) : Handle =
    let id = int (raw &&& 0xFFFFL)
    let gen = int64 ((uint64 raw) >>> 16)
    { Id = id; Generation = gen }

// --- wasi:io/poll & wasi:io/streams resource interfaces ---

type IoInputStream = {
    Read: int -> WasiResult<byte[]>
    Skip: int -> WasiResult<int>
    IsReady: unit -> bool
    IsClosed: unit -> bool
    Close: unit -> unit
}

type IoOutputStream = {
    CheckWrite: unit -> WasiResult<int>
    Write: byte[] -> WasiResult<int>
    Flush: unit -> WasiResult<unit>
    IsReady: unit -> bool
    IsClosed: unit -> bool
    Close: unit -> unit
}

type IoPollable = {
    Ready: unit -> bool
    IsLive: unit -> bool
    Close: unit -> unit
}

/// Pure in-memory input stream backed by a cloned byte slice.
let createMemInputStream (data: byte[]) : IoInputStream =
    let buf = cloneBytes data
    let mutable pos = 0
    let mutable closed = false
    { Read = fun maxLen ->
        if closed then Err BadF
        elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
        else
            let avail = buf.Length - pos
            if avail <= 0 then Ok [||]
            else
                let take = min maxLen avail
                let out = sliceBytes buf pos take
                pos <- pos + take
                Ok out
      Skip = fun maxLen ->
        if closed then Err BadF
        elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
        else
            let avail = buf.Length - pos
            let take = if avail <= 0 then 0 else min maxLen avail
            pos <- pos + take
            Ok take
      IsReady = fun () -> not closed && pos < buf.Length
      IsClosed = fun () -> closed
      Close = fun () -> closed <- true }

/// Output stream backed by an existing capability-scoped OutputSink.
let createSinkOutputStream (sink: OutputSink) : IoOutputStream =
    let mutable closed = false
    { CheckWrite = fun () ->
        if closed then Err BadF
        else
            let rem = sink.MaxBytes - sink.BytesWritten ()
            if rem <= 0 then Ok 0
            else Ok (min rem maxStreamChunkBytes)
      Write = fun data ->
        if closed then Err BadF
        elif data.Length > maxStreamChunkBytes then Err Inval
        else sink.Write data 0 data.Length
      Flush = fun () ->
        if closed then Err BadF else Ok ()
      IsReady = fun () -> not closed && sink.BytesWritten () < sink.MaxBytes
      IsClosed = fun () -> closed
      Close = fun () -> closed <- true }

/// Bounded non-blocking ring-buffer pipe returning (input-stream, output-stream).
let createRingPipe (capacity: int) : struct (IoInputStream * IoOutputStream) =
    let cap = max 1 (min maxStreamChunkBytes capacity)
    let buf = Array.zeroCreate<byte> cap
    let mutable head = 0
    let mutable tail = 0
    let mutable used = 0
    let mutable rdClosed = false
    let mutable wrClosed = false
    let inStream : IoInputStream = {
        Read = fun maxLen ->
            if rdClosed then Err BadF
            elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
            elif used = 0 then Ok [||]
            else
                let take = min maxLen used
                let out = Array.zeroCreate<byte> take
                let mutable i = 0
                while i < take do
                    out.[i] <- buf.[head]
                    head <- (head + 1) % cap
                    i <- i + 1
                used <- used - take
                Ok out
        Skip = fun maxLen ->
            if rdClosed then Err BadF
            elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
            else
                let take = min maxLen used
                head <- (head + take) % cap
                used <- used - take
                Ok take
        IsReady = fun () -> not rdClosed && (used > 0 || wrClosed)
        IsClosed = fun () -> rdClosed
        Close = fun () -> rdClosed <- true
    }
    let outStream : IoOutputStream = {
        CheckWrite = fun () ->
            if wrClosed || rdClosed then Err BadF
            else Ok (cap - used)
        Write = fun data ->
            if wrClosed || rdClosed then Err BadF
            elif data.Length > maxStreamChunkBytes then Err Inval
            else
                let space = cap - used
                if data.Length > space then Err NoSpc
                else
                    let mutable i = 0
                    while i < data.Length do
                        buf.[tail] <- data.[i]
                        tail <- (tail + 1) % cap
                        i <- i + 1
                    used <- used + data.Length
                    Ok data.Length
        Flush = fun () ->
            if wrClosed || rdClosed then Err BadF else Ok ()
        IsReady = fun () -> not wrClosed && not rdClosed && used < cap
        IsClosed = fun () -> wrClosed
        Close = fun () -> wrClosed <- true
    }
    struct (inStream, outStream)

type DescResource =
    | ResNone
    | ResStdout
    | ResStderr
    | ResDir of path: string
    | ResFile of path: string * canWrite: bool * append: bool * mutablePos: int * mutableData: byte[] * dirty: bool
    | ResTcp of sockId: int * host: string * port: int
    | ResInputStream of stream: IoInputStream
    | ResOutputStream of stream: IoOutputStream
    | ResPollable of pollable: IoPollable

type private DescSlot = {
    mutable Active: bool
    mutable Generation: int64
    mutable Resource: DescResource
    mutable Cleanup: (unit -> unit) option
    mutable OwnerId: int
}

type ResourceOpKind =
    | ResOpNew
    | ResOpDrop
    | ResOpRep

type GuestResourceDtor =
    | ResDtorNone
    | ResDtorCallback of fn: (int64 -> WasiResult<unit>)
    | ResDtorWasm of instIdx: int * funcIdx: int

type private GuestResourceEntry = {
    mutable Active: bool
    mutable Handle: int
    mutable OwnerId: int
    mutable ResourceType: int
    mutable Rep: int64
    mutable Dtor: GuestResourceDtor
    mutable DtorOwnerId: int
    mutable IsBorrow: bool
    mutable LendCount: int
    mutable SourceHandle: int
}

type Capabilities = {
    Stdout: OutputSink option
    Stderr: OutputSink option
    Clock: ClockCap option
    MonotonicClock: MonotonicClockCap option
    WallClock: WallClockCap option
    Rng: RngCap option
    Fs: FsCap option
    Net: NetCap option
    Fonts: FontsCap option
    Kv: KvCap option
}

let emptyCapabilities : Capabilities = {
    Stdout = None
    Stderr = None
    Clock = None
    MonotonicClock = None
    WallClock = None
    Rng = None
    Fs = None
    Net = None
    Fonts = None
    Kv = None
}

type Host = private {
    Caps: Capabilities
    MaxHandles: int
    Slots: DescSlot[]
    mutable NextGen: int64
    mutable ActiveCount: int
    mutable Revoked: bool
    mutable ExitCode: int option
    mutable AllowMonotonicClock: bool
    mutable AllowWallClock: bool
    mutable AllowRandom: bool
    MonotonicClock: MonotonicClockCap
    WallClock: WallClockCap
    Rng: RngCap
    OwnerParents: int[]
    OwnerRevoked: bool[]
    OwnerDtorHooks: (int -> int -> int64 -> WasiResult<unit>) option[]
    mutable NextOwnerId: int
    GuestResources: GuestResourceEntry[]
    mutable NextGuestResourceHandle: int
    mutable NextGuestResourceTypeId: int
    mutable GuestResourceCount: int
    mutable InCallbackDropDrain: bool
    PendingCbReps: int64[]
    PendingCbFns: (int64 -> WasiResult<unit>) option[]
    mutable PendingCbHead: int
    mutable PendingCbTail: int
}

let private emptyGuestResourceEntry () : GuestResourceEntry =
    { Active = false; Handle = 0; OwnerId = 0; ResourceType = 0; Rep = 0L; Dtor = ResDtorNone; DtorOwnerId = 0; IsBorrow = false; LendCount = 0; SourceHandle = 0 }

let private nextGen (h: Host) : int64 =
    let g = h.NextGen
    h.NextGen <- g + 1L
    g

let private emptySlot () : DescSlot =
    { Active = false; Generation = 0L; Resource = ResNone; Cleanup = None; OwnerId = 0 }

/// Check whether a component resource owner scope is still live.
let isOwnerLive (host: Host) (ownerId: int) : bool =
    not host.Revoked
    && ownerId >= 0
    && ownerId < host.NextOwnerId
    && not host.OwnerRevoked.[ownerId]

/// Allocate a child resource ownership scope nested under `parentOwnerId`.
let private createChildOwner (host: Host) (parentOwnerId: int) : WasiResult<int> =
    if host.Revoked then Err Perm
    elif parentOwnerId < 0 || parentOwnerId >= host.NextOwnerId then Err Inval
    elif host.OwnerRevoked.[parentOwnerId] then Err Perm
    elif host.NextOwnerId >= maxComponentOwners then Err NoSpc
    else
        let id = host.NextOwnerId
        host.NextOwnerId <- id + 1
        host.OwnerParents.[id] <- parentOwnerId
        host.OwnerRevoked.[id] <- false
        Ok id

let private allocSlotAt (host: Host) (slotIdx: int) (res: DescResource) (cleanup: (unit -> unit) option) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif slotIdx < 0 || slotIdx >= host.MaxHandles then Err BadF
    elif host.Slots.[slotIdx].Active then Err Exist
    else
        let g = nextGen host
        let s = host.Slots.[slotIdx]
        s.Active <- true
        s.Generation <- g
        s.Resource <- res
        s.Cleanup <- cleanup
        s.OwnerId <- 0
        host.ActiveCount <- host.ActiveCount + 1
        Ok { Id = slotIdx; Generation = g }

let private allocSlot (host: Host) (res: DescResource) (cleanup: (unit -> unit) option) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif host.ActiveCount >= host.MaxHandles then Err NoSpc
    else
        let mutable free = -1
        let mutable i = 4 // reserve 0..3 for well-known preopens
        while i < host.MaxHandles && free < 0 do
            if not host.Slots.[i].Active then free <- i
            i <- i + 1
        if free < 0 then Err NoSpc
        else allocSlotAt host free res cleanup

let private lookupSlot (host: Host) (handle: Handle) : WasiResult<DescSlot> =
    if host.Revoked then Err Perm
    elif handle.Id < 0 || handle.Id >= host.MaxHandles || handle.Generation <= 0L then Err BadF
    else
        let s = host.Slots.[handle.Id]
        if not s.Active || s.Generation <> handle.Generation then Err BadF
        elif s.OwnerId < 0 || s.OwnerId >= host.NextOwnerId || host.OwnerRevoked.[s.OwnerId] then Err Perm
        else Ok s

let private lookupFdCompat (host: Host) (fd: int) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif fd < 0 || fd >= host.MaxHandles then Err BadF
    else
        let s = host.Slots.[fd]
        if not s.Active then Err BadF
        elif s.OwnerId < 0 || s.OwnerId >= host.NextOwnerId || host.OwnerRevoked.[s.OwnerId] then Err Perm
        else Ok { Id = fd; Generation = s.Generation }

let createHostWithMax (maxHandles: int) (caps: Capabilities) : Host =
    let mh = max 8 maxHandles
    let monoCap =
        match caps.MonotonicClock with
        | Some m -> m
        | None ->
            match caps.Clock with
            | Some c ->
                createMonotonicClockCapChecked
                    (fun () -> Ok (c.NowMonotonicNs ()))
                    (fun () -> Ok (c.ResolutionMonotonicNs ()))
            | None -> ungrantedMonotonicClockCap
    let wallCap =
        match caps.WallClock with
        | Some w -> w
        | None ->
            match caps.Clock with
            | Some c ->
                createWallClockCapChecked
                    (fun () -> Ok (c.NowWallNs ()))
                    (fun () -> Ok (c.ResolutionWallNs ()))
            | None -> ungrantedWallClockCap
    let rngCap =
        match caps.Rng with
        | Some r -> r
        | None -> ungrantedRngCap
    let host = {
        Caps = caps
        MaxHandles = mh
        Slots = Array.init mh (fun _ -> emptySlot ())
        NextGen = 1L
        ActiveCount = 0
        Revoked = false
        ExitCode = None
        AllowMonotonicClock = caps.MonotonicClock.IsSome || caps.Clock.IsSome
        AllowWallClock = caps.WallClock.IsSome || caps.Clock.IsSome
        AllowRandom = caps.Rng.IsSome
        MonotonicClock = monoCap
        WallClock = wallCap
        Rng = rngCap
        OwnerParents = Array.create maxComponentOwners -1
        OwnerRevoked = Array.zeroCreate<bool> maxComponentOwners
        OwnerDtorHooks = Array.create maxComponentOwners None
        NextOwnerId = 1 // owner 0 = root Host
        GuestResources = Array.init maxGuestResources (fun _ -> emptyGuestResourceEntry ())
        NextGuestResourceHandle = 1
        NextGuestResourceTypeId = 1
        GuestResourceCount = 0
        InCallbackDropDrain = false
        PendingCbReps = Array.zeroCreate<int64> maxGuestResources
        PendingCbFns = Array.create maxGuestResources None
        PendingCbHead = 0
        PendingCbTail = 0
    }
    // Pre-register well-known handles when explicitly granted:
    // fd 1 = stdout, fd 2 = stderr, fd 3 = preopened FsCap root directory.
    if caps.Stdout.IsSome then allocSlotAt host 1 ResStdout None |> ignore
    if caps.Stderr.IsSome then allocSlotAt host 2 ResStderr None |> ignore
    if caps.Fs.IsSome then allocSlotAt host 3 (ResDir "") None |> ignore
    host

let hasMonotonicClockGrant (host: Host) : bool =
    not host.Revoked && host.AllowMonotonicClock

let hasWallClockGrant (host: Host) : bool =
    not host.Revoked && host.AllowWallClock

let hasRandomGrant (host: Host) : bool =
    not host.Revoked && host.AllowRandom

let revokeClocks (host: Host) : unit =
    host.AllowMonotonicClock <- false
    host.AllowWallClock <- false

let revokeRandom (host: Host) : unit =
    host.AllowRandom <- false

/// Allocate a fresh monotonic guest resource type ID scoped to this Host.
let allocGuestResourceType (host: Host) : WasiResult<int> =
    if host.Revoked then Err Perm
    elif host.NextGuestResourceTypeId <= 0 || host.NextGuestResourceTypeId >= 0x7FFFFFFF then Err Overflow
    else
        let id = host.NextGuestResourceTypeId
        host.NextGuestResourceTypeId <- id + 1
        Ok id

/// Count all currently active guest-defined resource entries on this Host.
let activeGuestResourceCount (host: Host) : int = host.GuestResourceCount

/// Count active guest-defined resource entries owned by a specific `OwnerId`.
let activeOwnedResourceCount (host: Host) (ownerId: int) : int =
    if ownerId < 0 || ownerId >= host.NextOwnerId then 0
    else
        let mutable cnt = 0
        for i = 0 to maxGuestResources - 1 do
            let e = host.GuestResources.[i]
            if e.Active && e.OwnerId = ownerId then cnt <- cnt + 1
        cnt

let private clearGuestResourceEntry (e: GuestResourceEntry) : unit =
    e.Active <- false
    e.Handle <- 0
    e.OwnerId <- 0
    e.ResourceType <- 0
    e.Rep <- 0L
    e.Dtor <- ResDtorNone
    e.DtorOwnerId <- 0
    e.IsBorrow <- false
    e.LendCount <- 0
    e.SourceHandle <- 0

let private findGuestResourceIdx (host: Host) (handle: int) : int =
    if handle <= 0 then -1
    else
        let mutable found = -1
        let mutable i = 0
        while i < maxGuestResources && found < 0 do
            let e = host.GuestResources.[i]
            if e.Active && e.Handle = handle then found <- i
            i <- i + 1
        found

let private decrementSourceLend (host: Host) (sourceHandle: int) : unit =
    let sIdx = findGuestResourceIdx host sourceHandle
    if sIdx >= 0 then
        let s = host.GuestResources.[sIdx]
        if s.LendCount > 0 then s.LendCount <- s.LendCount - 1

/// Return the active borrow count (`LendCount`) on a live guest resource handle.
let guestResourceBorrowCount (host: Host) (handle: int) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        let idx = findGuestResourceIdx host handle
        if idx < 0 then Err BadF
        else Ok host.GuestResources.[idx].LendCount

/// Create a guest resource entry under `(ownerId, resourceType)` with a strictly
/// monotonic handle (> 0, never reused). Fails closed with `Err Perm` when
/// host or owner is revoked.
let guestResourceNew
    (host: Host)
    (ownerId: int)
    (resourceType: int)
    (rep: int64)
    (dtor: GuestResourceDtor)
    : WasiResult<int> =
    if host.Revoked || not (isOwnerLive host ownerId) then Err Perm
    elif resourceType <= 0 then Err Inval
    elif host.GuestResourceCount >= maxGuestResources then Err NoSpc
    elif host.NextGuestResourceHandle <= 0 || host.NextGuestResourceHandle >= 0x7FFFFFFF then Err Overflow
    else
        let mutable free = -1
        let mutable i = 0
        while i < maxGuestResources && free < 0 do
            if not host.GuestResources.[i].Active then free <- i
            i <- i + 1
        if free < 0 then Err NoSpc
        else
            let h = host.NextGuestResourceHandle
            host.NextGuestResourceHandle <- h + 1
            let e = host.GuestResources.[free]
            e.Active <- true
            e.Handle <- h
            e.OwnerId <- ownerId
            e.ResourceType <- resourceType
            e.Rep <- rep
            e.Dtor <- dtor
            e.DtorOwnerId <- ownerId
            e.IsBorrow <- false
            e.LendCount <- 0
            e.SourceHandle <- 0
            host.GuestResourceCount <- host.GuestResourceCount + 1
            Ok h

/// Transfer an `own<T>` handle from `srcOwnerId` to `dstOwnerId`.
/// Atomically invalidates `srcHandle`, allocates a fresh destination handle owned by
/// `dstOwnerId`, and preserves `rep`, `ResourceTypeId`, and destructor ownership.
/// Rejects wrong-type/wrong-owner/borrow-as-own with `Err Perm`, stale handles with
/// `Err BadF`, and currently-borrowed handles with `Err Busy`.
let guestResourceTransferOwn
    (host: Host)
    (srcOwnerId: int)
    (dstOwnerId: int)
    (expectedResourceType: int)
    (srcHandle: int)
    : WasiResult<int> =
    if host.Revoked || not (isOwnerLive host srcOwnerId) || not (isOwnerLive host dstOwnerId) then Err Perm
    elif expectedResourceType <= 0 then Err Inval
    elif srcHandle <= 0 then Err BadF
    elif host.NextGuestResourceHandle <= 0 || host.NextGuestResourceHandle >= 0x7FFFFFFF then Err Overflow
    else
        let idx = findGuestResourceIdx host srcHandle
        if idx < 0 then Err BadF
        else
            let e = host.GuestResources.[idx]
            if e.OwnerId <> srcOwnerId || e.ResourceType <> expectedResourceType || e.IsBorrow then Err Perm
            elif e.LendCount > 0 then Err Busy
            else
                let rep = e.Rep
                let resType = e.ResourceType
                let dtor = e.Dtor
                let dtorOwner = e.DtorOwnerId
                clearGuestResourceEntry e
                // Reuse the just-cleared slot for the fresh destination handle.
                let dstH = host.NextGuestResourceHandle
                host.NextGuestResourceHandle <- dstH + 1
                e.Active <- true
                e.Handle <- dstH
                e.OwnerId <- dstOwnerId
                e.ResourceType <- resType
                e.Rep <- rep
                e.Dtor <- dtor
                e.DtorOwnerId <- dtorOwner
                e.IsBorrow <- false
                e.LendCount <- 0
                e.SourceHandle <- 0
                Ok dstH

/// Lend a live handle (owned or borrowed) from `srcOwnerId` to `dstOwnerId` as a
/// scoped `borrow<T>` handle, incrementing the source handle's `LendCount`.
let guestResourceBorrowBegin
    (host: Host)
    (srcOwnerId: int)
    (dstOwnerId: int)
    (expectedResourceType: int)
    (srcHandle: int)
    : WasiResult<int> =
    if host.Revoked || not (isOwnerLive host srcOwnerId) || not (isOwnerLive host dstOwnerId) then Err Perm
    elif expectedResourceType <= 0 then Err Inval
    elif srcHandle <= 0 then Err BadF
    elif host.GuestResourceCount >= maxGuestResources then Err NoSpc
    elif host.NextGuestResourceHandle <= 0 || host.NextGuestResourceHandle >= 0x7FFFFFFF then Err Overflow
    else
        let srcIdx = findGuestResourceIdx host srcHandle
        if srcIdx < 0 then Err BadF
        else
            let src = host.GuestResources.[srcIdx]
            if src.OwnerId <> srcOwnerId || src.ResourceType <> expectedResourceType then Err Perm
            elif src.LendCount >= 0x7FFFFFFF then Err Overflow
            else
                let mutable free = -1
                let mutable i = 0
                while i < maxGuestResources && free < 0 do
                    if not host.GuestResources.[i].Active then free <- i
                    i <- i + 1
                if free < 0 then Err NoSpc
                else
                    let bh = host.NextGuestResourceHandle
                    host.NextGuestResourceHandle <- bh + 1
                    src.LendCount <- src.LendCount + 1
                    let e = host.GuestResources.[free]
                    e.Active <- true
                    e.Handle <- bh
                    e.OwnerId <- dstOwnerId
                    e.ResourceType <- expectedResourceType
                    e.Rep <- src.Rep
                    e.Dtor <- ResDtorNone
                    e.DtorOwnerId <- src.DtorOwnerId
                    e.IsBorrow <- true
                    e.LendCount <- 0
                    e.SourceHandle <- srcHandle
                    host.GuestResourceCount <- host.GuestResourceCount + 1
                    Ok bh

/// End a scoped `borrow<T>` handle (idempotent if already dropped explicitly):
/// invalidates the borrow handle and decrements `LendCount` on its source handle.
let guestResourceBorrowEnd (host: Host) (borrowHandle: int) : unit =
    let idx = findGuestResourceIdx host borrowHandle
    if idx >= 0 then
        let e = host.GuestResources.[idx]
        if e.IsBorrow then
            let srcH = e.SourceHandle
            clearGuestResourceEntry e
            host.GuestResourceCount <- host.GuestResourceCount - 1
            if srcH > 0 then decrementSourceLend host srcH

/// Read the `rep` value of a live guest resource, enforcing exact
/// `(ownerId, resourceType)` ownership isolation and rejecting stale/dropped handles.
let guestResourceRep (host: Host) (ownerId: int) (resourceType: int) (handle: int) : WasiResult<int64> =
    if host.Revoked || not (isOwnerLive host ownerId) then Err Perm
    elif handle <= 0 then Err BadF
    else
        let found = findGuestResourceIdx host handle
        if found < 0 then Err BadF
        else
            let e = host.GuestResources.[found]
            if e.OwnerId <> ownerId || e.ResourceType <> resourceType then Err Perm
            else Ok e.Rep

/// Atomically remove a live guest resource entry BEFORE invoking any destructor,
/// preventing double-drop and use-after-drop. Rejects dropping a handle with live
/// borrows (`Err Busy`). Dropping a `borrow<T>` handle ends the borrow cleanly
/// without invoking the destructor.
let private guestResourceTake
    (host: Host)
    (ownerId: int)
    (resourceType: int)
    (handle: int)
    : WasiResult<struct (int64 * int * GuestResourceDtor)> =
    if host.Revoked || not (isOwnerLive host ownerId) then Err Perm
    elif handle <= 0 then Err BadF
    else
        let found = findGuestResourceIdx host handle
        if found < 0 then Err BadF
        else
            let e = host.GuestResources.[found]
            if e.OwnerId <> ownerId || e.ResourceType <> resourceType then Err Perm
            elif e.LendCount > 0 then Err Busy
            elif e.IsBorrow then
                let rep = e.Rep
                let dtorOwner = e.DtorOwnerId
                let srcH = e.SourceHandle
                clearGuestResourceEntry e
                host.GuestResourceCount <- host.GuestResourceCount - 1
                if srcH > 0 then decrementSourceLend host srcH
                Ok (struct (rep, dtorOwner, ResDtorNone))
            else
                let rep = e.Rep
                let dtorOwner = e.DtorOwnerId
                let dtor = e.Dtor
                clearGuestResourceEntry e
                host.GuestResourceCount <- host.GuestResourceCount - 1
                Ok (struct (rep, dtorOwner, dtor))

let private enqueueCallbackDtor (host: Host) (rep: int64) (fn: int64 -> WasiResult<unit>) : WasiResult<unit> =
    if host.PendingCbTail >= maxGuestResources then Err Overflow
    else
        host.PendingCbReps.[host.PendingCbTail] <- rep
        host.PendingCbFns.[host.PendingCbTail] <- Some fn
        host.PendingCbTail <- host.PendingCbTail + 1
        Ok ()

let private drainCallbackDtors (host: Host) : WasiResult<unit> =
    if host.InCallbackDropDrain then Ok ()
    else
        host.InCallbackDropDrain <- true
        let mutable firstErr : WasiErrno option = None
        while host.PendingCbHead < host.PendingCbTail do
            let idx = host.PendingCbHead
            host.PendingCbHead <- idx + 1
            let rep = host.PendingCbReps.[idx]
            let fnOpt = host.PendingCbFns.[idx]
            host.PendingCbFns.[idx] <- None
            match fnOpt with
            | Some fn ->
                match fn rep with
                | Ok () -> ()
                | Err e -> if firstErr.IsNone then firstErr <- Some e
            | None -> ()
        host.PendingCbHead <- 0
        host.PendingCbTail <- 0
        host.InCallbackDropDrain <- false
        match firstErr with
        | Some e -> Err e
        | None -> Ok ()

/// Explicitly drop a guest resource handle owned by `(ownerId, resourceType)`
/// and invoke its optional destructor iteratively (zero host recursion).
let guestResourceDrop (host: Host) (ownerId: int) (resourceType: int) (handle: int) : WasiResult<unit> =
    match guestResourceTake host ownerId resourceType handle with
    | Err e -> Err e
    | Ok (struct (rep, dtorOwnerId, dtor)) ->
        match dtor with
        | ResDtorNone -> Ok ()
        | ResDtorCallback fn ->
            match enqueueCallbackDtor host rep fn with
            | Err e -> Err e
            | Ok () -> drainCallbackDtors host
        | ResDtorWasm (instIdx, funcIdx) ->
            if dtorOwnerId < 0 || dtorOwnerId >= host.NextOwnerId then Err NoSys
            else
                match host.OwnerDtorHooks.[dtorOwnerId] with
                | Some runner -> runner instIdx funcIdx rep
                | None -> Err NoSys

let createHost (caps: Capabilities) : Host =
    createHostWithMax defaultMaxHandles caps

let isHostRevoked (host: Host) : bool = host.Revoked

let activeHandleCount (host: Host) : int = host.ActiveCount

/// Count active handles owned by a specific component instance ownership scope.
let activeOwnedHandleCount (host: Host) (ownerId: int) : int =
    if ownerId < 0 || ownerId >= host.NextOwnerId then 0
    else
        let mutable cnt = 0
        for i = 0 to host.MaxHandles - 1 do
            let s = host.Slots.[i]
            if s.Active && s.OwnerId = ownerId then cnt <- cnt + 1
        cnt

/// Bind a live handle to a specific component instance resource ownership table.
let transferHandleOwner (host: Host) (handle: Handle) (ownerId: int) : WasiResult<unit> =
    match lookupSlot host handle with
    | Err e -> Err e
    | Ok slot ->
        if not (isOwnerLive host ownerId) then Err Perm
        else
            slot.OwnerId <- ownerId
            Ok ()

let lastExitCode (host: Host) : int option = host.ExitCode

let closeHandle (host: Host) (handle: Handle) : WasiResult<unit> =
    match lookupSlot host handle with
    | Err e -> Err e
    | Ok slot ->
        let cleanup = slot.Cleanup
        slot.Active <- false
        slot.Generation <- nextGen host
        slot.Resource <- ResNone
        slot.Cleanup <- None
        slot.OwnerId <- 0
        host.ActiveCount <- host.ActiveCount - 1
        match cleanup with
        | Some fn -> fn ()
        | None -> ()
        Ok ()

/// Immediately revoke the host and every attached capability & descriptor.
/// Every generation token is bumped so even reallocated slots reject stale handles.
let revokeAll (host: Host) : unit =
    if not host.Revoked then
        host.Revoked <- true
        host.AllowMonotonicClock <- false
        host.AllowWallClock <- false
        host.AllowRandom <- false
        for oid = 0 to host.NextOwnerId - 1 do
            host.OwnerRevoked.[oid] <- true
        let cleanups : (unit -> unit) option[] = Array.create host.MaxHandles None
        for i = 0 to host.MaxHandles - 1 do
            let s = host.Slots.[i]
            if s.Active then
                cleanups.[i] <- s.Cleanup
                s.Active <- false
            s.Generation <- nextGen host
            s.Resource <- ResNone
            s.Cleanup <- None
            s.OwnerId <- 0
        host.ActiveCount <- 0
        let dtorReps = Array.zeroCreate<int64> maxGuestResources
        let dtorKinds = Array.create maxGuestResources ResDtorNone
        let mutable dtorCnt = 0
        for i = 0 to maxGuestResources - 1 do
            let e = host.GuestResources.[i]
            if e.Active then
                match e.Dtor with
                | ResDtorCallback _ ->
                    dtorReps.[dtorCnt] <- e.Rep
                    dtorKinds.[dtorCnt] <- e.Dtor
                    dtorCnt <- dtorCnt + 1
                | _ -> ()
                clearGuestResourceEntry e
        host.GuestResourceCount <- 0
        for oid = 0 to host.NextOwnerId - 1 do
            host.OwnerDtorHooks.[oid] <- None
        for i = 0 to cleanups.Length - 1 do
            match cleanups.[i] with
            | Some fn -> fn ()
            | None -> ()
        let mutable di = 0
        while di < dtorCnt do
            match dtorKinds.[di] with
            | ResDtorCallback fn -> fn dtorReps.[di] |> ignore
            | _ -> ()
            di <- di + 1
        match host.Caps.Fs with Some fs -> fs.Revoke () | None -> ()
        match host.Caps.Net with Some net -> net.Revoked <- true | None -> ()
        match host.Caps.Fonts with Some f -> f.Revoke () | None -> ()
        match host.Caps.Kv with Some kv -> kv.Revoke () | None -> ()

/// Revoke a single component resource owner scope and cascade iteratively to all
/// child scopes, dropping ONLY handles and guest resources owned by those scopes
/// and invoking their destructors iteratively (zero host recursion). Sibling and
/// parent handles remain live and uncorrupted.
let revokeOwner (host: Host) (ownerId: int) : unit =
    if ownerId = 0 then
        revokeAll host
    elif ownerId > 0 && ownerId < host.NextOwnerId && not host.OwnerRevoked.[ownerId] then
        host.OwnerRevoked.[ownerId] <- true
        // Owner IDs are strictly monotonic (parent < child), so one forward pass
        // marks every transitive descendant without recursion.
        for id = ownerId + 1 to host.NextOwnerId - 1 do
            let p = host.OwnerParents.[id]
            if p >= 0 && host.OwnerRevoked.[p] then
                host.OwnerRevoked.[id] <- true
        let cleanups : (unit -> unit) option[] = Array.create host.MaxHandles None
        for i = 0 to host.MaxHandles - 1 do
            let s = host.Slots.[i]
            if s.Active && s.OwnerId >= 0 && s.OwnerId < host.NextOwnerId && host.OwnerRevoked.[s.OwnerId] then
                cleanups.[i] <- s.Cleanup
                s.Active <- false
                s.Generation <- nextGen host
                s.Resource <- ResNone
                s.Cleanup <- None
                s.OwnerId <- 0
                host.ActiveCount <- host.ActiveCount - 1
        let dtorOwners = Array.zeroCreate<int> maxGuestResources
        let dtorReps = Array.zeroCreate<int64> maxGuestResources
        let dtorKinds = Array.create maxGuestResources ResDtorNone
        let borrowSources = Array.zeroCreate<int> maxGuestResources
        let mutable dtorCnt = 0
        let mutable borrowSrcCnt = 0
        for i = 0 to maxGuestResources - 1 do
            let e = host.GuestResources.[i]
            if e.Active && e.OwnerId >= 0 && e.OwnerId < host.NextOwnerId && host.OwnerRevoked.[e.OwnerId] then
                if e.IsBorrow && e.SourceHandle > 0 then
                    borrowSources.[borrowSrcCnt] <- e.SourceHandle
                    borrowSrcCnt <- borrowSrcCnt + 1
                match e.Dtor with
                | ResDtorNone -> ()
                | _ ->
                    dtorOwners.[dtorCnt] <- e.DtorOwnerId
                    dtorReps.[dtorCnt] <- e.Rep
                    dtorKinds.[dtorCnt] <- e.Dtor
                    dtorCnt <- dtorCnt + 1
                clearGuestResourceEntry e
                host.GuestResourceCount <- host.GuestResourceCount - 1
        for bi = 0 to borrowSrcCnt - 1 do
            decrementSourceLend host borrowSources.[bi]
        for i = 0 to cleanups.Length - 1 do
            match cleanups.[i] with
            | Some fn -> fn ()
            | None -> ()
        // Drain collected guest resource destructors iteratively (zero host recursion).
        let mutable di = 0
        while di < dtorCnt do
            match dtorKinds.[di] with
            | ResDtorNone -> ()
            | ResDtorCallback fn ->
                match enqueueCallbackDtor host dtorReps.[di] fn with
                | Ok () -> drainCallbackDtors host |> ignore
                | Err _ -> ()
            | ResDtorWasm (instIdx, funcIdx) ->
                if not host.Revoked then
                    let oid = dtorOwners.[di]
                    if oid >= 0 && oid < host.NextOwnerId then
                        match host.OwnerDtorHooks.[oid] with
                        | Some runner -> runner instIdx funcIdx dtorReps.[di] |> ignore
                        | None -> ()
            di <- di + 1
        // Clear destructor hooks for all revoked owners after cleanup drain.
        for oid = ownerId to host.NextOwnerId - 1 do
            if host.OwnerRevoked.[oid] then
                host.OwnerDtorHooks.[oid] <- None

// ============================================================================
// Direct WASI Preview 2 Capability Operations
// ============================================================================

// --- wasi:cli ---

let cliStdoutWrite (host: Host) (data: byte[]) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Stdout with
        | None -> Err NoSys
        | Some sink -> sink.Write data 0 data.Length

let cliStderrWrite (host: Host) (data: byte[]) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Stderr with
        | None -> Err NoSys
        | Some sink -> sink.Write data 0 data.Length

let readStdout (host: Host) : byte[] =
    match host.Caps.Stdout with Some s -> s.ReadCaptured () | None -> [||]

let readStderr (host: Host) : byte[] =
    match host.Caps.Stderr with Some s -> s.ReadCaptured () | None -> [||]

// --- wasi:clocks ---

let clockMonotonicNow (host: Host) : WasiResult<int64> =
    if host.Revoked || not host.AllowMonotonicClock then Err Perm
    else host.MonotonicClock.NowNs ()

let clockMonotonicResolution (host: Host) : WasiResult<int64> =
    if host.Revoked || not host.AllowMonotonicClock then Err Perm
    else host.MonotonicClock.ResolutionNs ()

let clockWallNow (host: Host) : WasiResult<int64> =
    if host.Revoked || not host.AllowWallClock then Err Perm
    else host.WallClock.NowNs ()

let clockWallResolution (host: Host) : WasiResult<int64> =
    if host.Revoked || not host.AllowWallClock then Err Perm
    else host.WallClock.ResolutionNs ()

// --- wasi:random ---

let randomBytes (host: Host) (len: int) : WasiResult<byte[]> =
    if host.Revoked || not host.AllowRandom then Err Perm
    elif len < 0 || len > maxRandomRequestBytes then Err Inval
    else
        let out = Array.zeroCreate<byte> len
        match host.Rng.FillBytes out 0 len with
        | Ok () -> Ok out
        | Err e -> Err e

let randomU64 (host: Host) : WasiResult<int64> =
    match randomBytes host 8 with
    | Err e -> Err e
    | Ok b -> Ok (readI64LE b 0)

// --- wasi:filesystem/types ---

let fsPreopenDir (host: Host) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif host.Caps.Fs.IsNone then Err NoSys
    else
        let s = host.Slots.[3]
        if s.Active then Ok { Id = 3; Generation = s.Generation }
        else Err BadF

let private resolveUnderDir (baseDir: string) (relPath: string) : WasiResult<string> =
    match validateRelPath true relPath with
    | Err e -> Err e
    | Ok relSegs ->
        if baseDir = "" then Ok (joinSegments relSegs)
        elif relSegs.Length = 0 then Ok baseDir
        else Ok (baseDir + "/" + joinSegments relSegs)

let fsOpen (host: Host) (dirHandle: Handle) (relPath: string) (wantWrite: bool) (create: bool) (truncate: bool) (followSymlinks: bool) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif followSymlinks then Err Loop // rbt-os never follows symlinks inside capability scopes
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            elif wantWrite && fs.Rights () <> FsReadWrite then Err Rofs
            else
                match lookupSlot host dirHandle with
                | Err e -> Err e
                | Ok dirSlot ->
                    match dirSlot.Resource with
                    | ResDir baseDir ->
                        match resolveUnderDir baseDir relPath with
                        | Err e -> Err e
                        | Ok fullPath when fullPath = "" -> Err IsDir
                        | Ok fullPath ->
                            match fs.Stat fullPath with
                            | Err Loop -> Err Loop
                            | Err NoEnt ->
                                if create && wantWrite then
                                    match fs.WriteFile fullPath [||] with
                                    | Err e -> Err e
                                    | Ok () ->
                                        allocSlot host (ResFile (fullPath, true, false, 0, [||], false)) None
                                else Err NoEnt
                            | Err e -> Err e
                            | Ok st ->
                                match st.Kind with
                                | FsSymlink -> Err Loop
                                | FsDir ->
                                    if wantWrite then Err IsDir
                                    else allocSlot host (ResDir fullPath) None
                                | FsFile ->
                                    if truncate && wantWrite then
                                        match fs.WriteFile fullPath [||] with
                                        | Err e -> Err e
                                        | Ok () ->
                                            allocSlot host (ResFile (fullPath, true, false, 0, [||], false)) None
                                    else
                                        match fs.ReadFile fullPath with
                                        | Err e -> Err e
                                        | Ok data ->
                                            allocSlot host (ResFile (fullPath, wantWrite, false, 0, data, false)) None
                    | _ -> Err NotDir

let fsStat (host: Host) (handle: Handle) : WasiResult<FsStat> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            else
                match lookupSlot host handle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResDir p -> fs.Stat p
                    | ResFile (p, _, _, _, _, _) -> fs.Stat p
                    | _ -> Err BadF

let fsStatAt (host: Host) (dirHandle: Handle) (relPath: string) : WasiResult<FsStat> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            else
                match lookupSlot host dirHandle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResDir baseDir ->
                        match resolveUnderDir baseDir relPath with
                        | Err e -> Err e
                        | Ok fullPath -> fs.Stat fullPath
                    | _ -> Err NotDir

let fsRead (host: Host) (handle: Handle) (maxLen: int) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    elif maxLen < 0 then Err Inval
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            else
                match lookupSlot host handle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResFile (path, canWrite, append, pos, data, dirty) ->
                        let avail = data.Length - pos
                        let take = if avail <= 0 then 0 else min maxLen avail
                        let out = if take = 0 then [||] else sliceBytes data pos take
                        s.Resource <- ResFile (path, canWrite, append, pos + take, data, dirty)
                        Ok out
                    | ResDir _ -> Err IsDir
                    | _ -> Err BadF

let fsWrite (host: Host) (handle: Handle) (payload: byte[]) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            elif fs.Rights () <> FsReadWrite then Err Rofs
            else
                match lookupSlot host handle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResFile (path, canWrite, append, pos, data, _) ->
                        if not canWrite then Err Rofs
                        else
                            let writeAt = if append then data.Length else pos
                            let newLen = max data.Length (writeAt + payload.Length)
                            let updated = Array.zeroCreate<byte> newLen
                            copyBytes data 0 updated 0 data.Length
                            copyBytes payload 0 updated writeAt payload.Length
                            // Write through immediately so quota & revocation are authoritative.
                            match fs.WriteFile path updated with
                            | Err e -> Err e
                            | Ok () ->
                                s.Resource <- ResFile (path, canWrite, append, writeAt + payload.Length, updated, false)
                                Ok payload.Length
                    | ResDir _ -> Err IsDir
                    | _ -> Err BadF

let fsListDir (host: Host) (dirHandle: Handle) (relPath: string) : WasiResult<FsDirEntry[]> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            else
                match lookupSlot host dirHandle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResDir baseDir ->
                        match resolveUnderDir baseDir relPath with
                        | Err e -> Err e
                        | Ok fullPath -> fs.List fullPath
                    | _ -> Err NotDir

let fsMkdir (host: Host) (dirHandle: Handle) (relPath: string) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            elif fs.Rights () <> FsReadWrite then Err Rofs
            else
                match lookupSlot host dirHandle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResDir baseDir ->
                        match resolveUnderDir baseDir relPath with
                        | Err e -> Err e
                        | Ok "" -> Err Exist
                        | Ok fullPath -> fs.Mkdir fullPath
                    | _ -> Err NotDir

let fsUnlink (host: Host) (dirHandle: Handle) (relPath: string) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fs with
        | None -> Err NoSys
        | Some fs ->
            if not (fs.IsLive ()) then Err Perm
            elif fs.Rights () <> FsReadWrite then Err Rofs
            else
                match lookupSlot host dirHandle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResDir baseDir ->
                        match resolveUnderDir baseDir relPath with
                        | Err e -> Err e
                        | Ok "" -> Err Inval
                        | Ok fullPath -> fs.Delete fullPath
                    | _ -> Err NotDir

let fsRevoke (host: Host) : unit =
    match host.Caps.Fs with
    | Some fs -> fs.Revoke ()
    | None -> ()
    for i = 0 to host.MaxHandles - 1 do
        let s = host.Slots.[i]
        if s.Active then
            match s.Resource with
            | ResDir _ | ResFile _ ->
                s.Active <- false
                s.Generation <- nextGen host
                s.Resource <- ResNone
                s.Cleanup <- None
                host.ActiveCount <- host.ActiveCount - 1
            | _ -> ()

// --- wasi:sockets/tcp ---

let tcpConnect (host: Host) (targetHost: string) (port: int) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Net with
        | None -> Err NoSys
        | Some net ->
            if net.Revoked then Err Perm
            elif not (isTcpAllowed net targetHost port) then Err ConnRefused
            elif net.ActiveConnections >= net.MaxConnections then Err NoSpc
            else
                match net.Ops.Connect targetHost port with
                | Err e -> Err e
                | Ok sockId ->
                    net.ActiveConnections <- net.ActiveConnections + 1
                    let cleanup () =
                        net.Ops.Close sockId
                        if net.ActiveConnections > 0 then
                            net.ActiveConnections <- net.ActiveConnections - 1
                    match allocSlot host (ResTcp (sockId, targetHost, port)) (Some cleanup) with
                    | Ok h -> Ok h
                    | Err e ->
                        cleanup ()
                        Err e

let tcpSend (host: Host) (handle: Handle) (data: byte[]) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Net with
        | None -> Err NoSys
        | Some net ->
            if net.Revoked then Err Perm
            elif net.BytesTx + int64 data.Length > net.MaxBytesTx then Err NoSpc
            else
                match lookupSlot host handle with
                | Err e -> Err e
                | Ok s ->
                    match s.Resource with
                    | ResTcp (sockId, _, _) ->
                        match net.Ops.Send sockId data with
                        | Err e -> Err e
                        | Ok sent ->
                            net.BytesTx <- net.BytesTx + int64 sent
                            Ok sent
                    | _ -> Err BadF

let tcpRecv (host: Host) (handle: Handle) (maxLen: int) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    elif maxLen < 0 then Err Inval
    else
        match host.Caps.Net with
        | None -> Err NoSys
        | Some net ->
            if net.Revoked then Err Perm
            else
                let remaining = net.MaxBytesRx - net.BytesRx
                if remaining <= 0L && maxLen > 0 then Err NoSpc
                else
                    let capped = int (min (int64 maxLen) remaining)
                    match lookupSlot host handle with
                    | Err e -> Err e
                    | Ok s ->
                        match s.Resource with
                        | ResTcp (sockId, _, _) ->
                            match net.Ops.Recv sockId capped with
                            | Err e -> Err e
                            | Ok got ->
                                net.BytesRx <- net.BytesRx + int64 got.Length
                                Ok got
                        | _ -> Err BadF

let tcpRevoke (host: Host) : unit =
    match host.Caps.Net with
    | Some net -> net.Revoked <- true
    | None -> ()
    for i = 0 to host.MaxHandles - 1 do
        let s = host.Slots.[i]
        if s.Active then
            match s.Resource with
            | ResTcp _ ->
                let c = s.Cleanup
                s.Active <- false
                s.Generation <- nextGen host
                s.Resource <- ResNone
                s.Cleanup <- None
                host.ActiveCount <- host.ActiveCount - 1
                match c with Some fn -> fn () | None -> ()
            | _ -> ()

// --- rbt:cap/fonts ---

let fontsDefault (host: Host) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fonts with
        | None -> Err NoSys
        | Some f -> f.Default ()

let fontsList (host: Host) : WasiResult<string> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fonts with
        | None -> Err NoSys
        | Some f -> f.List ()

let fontsMatch (host: Host) (spec: string) : WasiResult<string> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fonts with
        | None -> Err NoSys
        | Some f -> f.Match spec

let fontsRead (host: Host) (fontHandle: int) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Fonts with
        | None -> Err NoSys
        | Some f -> f.Read fontHandle

// --- rbt:cap/kv ---

let kvGet (host: Host) (key: string) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Kv with
        | None -> Err NoSys
        | Some kv -> kv.Get key

let kvSet (host: Host) (key: string) (value: byte[]) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Kv with
        | None -> Err NoSys
        | Some kv -> kv.Set key value

let kvDelete (host: Host) (key: string) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Kv with
        | None -> Err NoSys
        | Some kv -> kv.Delete key

let kvKeys (host: Host) : WasiResult<string[]> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Kv with
        | None -> Err NoSys
        | Some kv -> kv.ListKeys ()

// --- wasi:io/streams & wasi:io/poll ---

let ioCreateInputStream (host: Host) (stream: IoInputStream) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        let cleanup () = stream.Close ()
        match allocSlot host (ResInputStream stream) (Some cleanup) with
        | Ok h -> Ok h
        | Err e ->
            stream.Close ()
            Err e

let ioCreateOutputStream (host: Host) (stream: IoOutputStream) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        let cleanup () = stream.Close ()
        match allocSlot host (ResOutputStream stream) (Some cleanup) with
        | Ok h -> Ok h
        | Err e ->
            stream.Close ()
            Err e

let ioGetStdoutStream (host: Host) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Stdout with
        | None -> Err NoSys
        | Some sink -> ioCreateOutputStream host (createSinkOutputStream sink)

let ioGetStderrStream (host: Host) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Stderr with
        | None -> Err NoSys
        | Some sink -> ioCreateOutputStream host (createSinkOutputStream sink)

let ioInputStreamRead (host: Host) (handle: Handle) (maxLen: int) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
    else
        match lookupSlot host handle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResInputStream st -> st.Read maxLen
            | _ -> Err BadF

let ioInputStreamSkip (host: Host) (handle: Handle) (maxLen: int) : WasiResult<int> =
    if host.Revoked then Err Perm
    elif maxLen < 0 || maxLen > maxStreamChunkBytes then Err Inval
    else
        match lookupSlot host handle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResInputStream st -> st.Skip maxLen
            | _ -> Err BadF

let ioOutputStreamCheckWrite (host: Host) (handle: Handle) : WasiResult<int> =
    if host.Revoked then Err Perm
    else
        match lookupSlot host handle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResOutputStream st -> st.CheckWrite ()
            | _ -> Err BadF

let ioOutputStreamWrite (host: Host) (handle: Handle) (data: byte[]) : WasiResult<int> =
    if host.Revoked then Err Perm
    elif data.Length > maxStreamChunkBytes then Err Inval
    else
        match lookupSlot host handle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResOutputStream st -> st.Write data
            | _ -> Err BadF

let ioOutputStreamFlush (host: Host) (handle: Handle) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        match lookupSlot host handle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResOutputStream st -> st.Flush ()
            | _ -> Err BadF

let ioSubscribeStream (host: Host) (streamHandle: Handle) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    else
        match lookupSlot host streamHandle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResInputStream _ | ResOutputStream _ ->
                let mutable closed = false
                let checkLive () =
                    if closed || host.Revoked then false
                    else
                        match lookupSlot host streamHandle with
                        | Ok slot ->
                            match slot.Resource with
                            | ResInputStream ist -> not (ist.IsClosed ())
                            | ResOutputStream ost -> not (ost.IsClosed ())
                            | _ -> false
                        | Err _ -> false
                let p : IoPollable = {
                    Ready = fun () ->
                        if not (checkLive ()) then false
                        else
                            match lookupSlot host streamHandle with
                            | Ok slot ->
                                match slot.Resource with
                                | ResInputStream ist -> ist.IsReady ()
                                | ResOutputStream ost -> ost.IsReady ()
                                | _ -> false
                            | Err _ -> false
                    IsLive = checkLive
                    Close = fun () -> closed <- true
                }
                allocSlot host (ResPollable p) (Some p.Close)
            | _ -> Err BadF

/// Monotonic timer pollable backed strictly by MonotonicClockCap (zero raw rdtsc).
let ioClockSubscribeInstant (host: Host) (whenNs: int64) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif whenNs < 0L then Err Inval
    elif not host.AllowMonotonicClock then Err NoSys
    else
        let mutable closed = false
        let p : IoPollable = {
            Ready = fun () ->
                if closed || host.Revoked || not host.AllowMonotonicClock then false
                else
                    match host.MonotonicClock.NowNs () with
                    | Ok cur -> cur >= whenNs
                    | Err _ -> false
            IsLive = fun () -> not closed && not host.Revoked && host.AllowMonotonicClock
            Close = fun () -> closed <- true
        }
        allocSlot host (ResPollable p) (Some p.Close)

/// Relative monotonic duration pollable backed strictly by MonotonicClockCap (overflow-free).
let ioClockSubscribeDuration (host: Host) (durationNs: int64) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif durationNs < 0L then Err Inval
    elif not host.AllowMonotonicClock then Err NoSys
    else
        match host.MonotonicClock.NowNs () with
        | Err e -> Err e
        | Ok now ->
            let maxI64 = 0x7FFFFFFFFFFFFFFFL
            let deadline =
                if durationNs > maxI64 - max 0L now then maxI64
                else now + durationNs
            ioClockSubscribeInstant host deadline

let ioPollableReady (host: Host) (pollHandle: Handle) : WasiResult<bool> =
    if host.Revoked then Err Perm
    else
        match lookupSlot host pollHandle with
        | Err e -> Err e
        | Ok s ->
            match s.Resource with
            | ResPollable p ->
                if not (p.IsLive ()) then Err BadF
                else Ok (p.Ready ())
            | _ -> Err BadF

/// Bounded non-blocking poll returning indices of all ready pollables.
/// Rejects empty/oversized lists, revoked hosts, stale handles, and closed streams.
let ioPoll (host: Host) (handles: Handle[]) : WasiResult<int[]> =
    if host.Revoked then Err Perm
    elif handles.Length = 0 || handles.Length > maxPollables then Err Inval
    else
        let readyTmp = Array.zeroCreate<int> handles.Length
        let mutable readyCount = 0
        let mutable pollErr : WasiErrno option = None
        let mutable i = 0
        while i < handles.Length && pollErr.IsNone do
            match lookupSlot host handles.[i] with
            | Err e -> pollErr <- Some e
            | Ok s ->
                match s.Resource with
                | ResPollable p ->
                    if not (p.IsLive ()) then pollErr <- Some BadF
                    elif p.Ready () then
                        readyTmp.[readyCount] <- i
                        readyCount <- readyCount + 1
                | _ -> pollErr <- Some BadF
            i <- i + 1
        match pollErr with
        | Some e -> Err e
        | None -> Ok (Array.sub readyTmp 0 readyCount)

// ============================================================================
// WASI Preview 1 Linear-Memory ABI Shims
// ============================================================================

/// wasi_snapshot_preview1::fd_write(fd, iovsOff, iovsLen, nwrittenOff) -> errno
let p1FdWrite (host: Host) (mem: byte[]) (memLen: int) (fd: int) (iovsOff: int) (iovsLen: int) (nwrittenOff: int) : int =
    if iovsLen < 0 then errnoToInt Inval
    elif not (memRangeOk memLen iovsOff (iovsLen * 8)) || not (memRangeOk memLen nwrittenOff 4) then
        errnoToInt Fault
    else
        match lookupFdCompat host fd with
        | Err e -> errnoToInt e
        | Ok handle ->
            match lookupSlot host handle with
            | Err e -> errnoToInt e
            | Ok slot ->
                let mutable total = 0
                let mutable errno = 0
                let mutable i = 0
                while i < iovsLen && errno = 0 do
                    let bufOff = readI32LE mem (iovsOff + i * 8)
                    let bufLen = readI32LE mem (iovsOff + i * 8 + 4)
                    if not (memRangeOk memLen bufOff bufLen) then
                        errno <- errnoToInt Fault
                    else
                        let chunk = sliceBytes mem bufOff bufLen
                        match slot.Resource with
                        | ResStdout ->
                            match cliStdoutWrite host chunk with
                            | Ok n -> total <- total + n
                            | Err e -> errno <- errnoToInt e
                        | ResStderr ->
                            match cliStderrWrite host chunk with
                            | Ok n -> total <- total + n
                            | Err e -> errno <- errnoToInt e
                        | ResFile _ ->
                            match fsWrite host handle chunk with
                            | Ok n -> total <- total + n
                            | Err e -> errno <- errnoToInt e
                        | ResTcp _ ->
                            match tcpSend host handle chunk with
                            | Ok n -> total <- total + n
                            | Err e -> errno <- errnoToInt e
                        | _ -> errno <- errnoToInt BadF
                    i <- i + 1
                if errno = 0 then
                    writeI32LE mem nwrittenOff total
                errno

/// wasi_snapshot_preview1::fd_read(fd, iovsOff, iovsLen, nreadOff) -> errno
let p1FdRead (host: Host) (mem: byte[]) (memLen: int) (fd: int) (iovsOff: int) (iovsLen: int) (nreadOff: int) : int =
    if iovsLen < 0 then errnoToInt Inval
    elif not (memRangeOk memLen iovsOff (iovsLen * 8)) || not (memRangeOk memLen nreadOff 4) then
        errnoToInt Fault
    else
        match lookupFdCompat host fd with
        | Err e -> errnoToInt e
        | Ok handle ->
            match lookupSlot host handle with
            | Err e -> errnoToInt e
            | Ok slot ->
                let mutable total = 0
                let mutable errno = 0
                let mutable i = 0
                while i < iovsLen && errno = 0 do
                    let bufOff = readI32LE mem (iovsOff + i * 8)
                    let bufLen = readI32LE mem (iovsOff + i * 8 + 4)
                    if not (memRangeOk memLen bufOff bufLen) then
                        errno <- errnoToInt Fault
                    else
                        let res =
                            match slot.Resource with
                            | ResFile _ -> fsRead host handle bufLen
                            | ResTcp _ -> tcpRecv host handle bufLen
                            | _ -> Err BadF
                        match res with
                        | Err e -> errno <- errnoToInt e
                        | Ok got ->
                            copyBytes got 0 mem bufOff got.Length
                            total <- total + got.Length
                    i <- i + 1
                if errno = 0 then
                    writeI32LE mem nreadOff total
                errno

/// wasi_snapshot_preview1::fd_close(fd) -> errno
let p1FdClose (host: Host) (fd: int) : int =
    match lookupFdCompat host fd with
    | Err e -> errnoToInt e
    | Ok h ->
        match closeHandle host h with
        | Ok () -> errnoToInt Success
        | Err e -> errnoToInt e

/// wasi_snapshot_preview1::clock_time_get(clockId, precision, outOff) -> errno
/// clockId: 0 = realtime (wall-clock), 1 = monotonic-clock.
let p1ClockTimeGet (host: Host) (mem: byte[]) (memLen: int) (clockId: int) (outOff: int) : int =
    if not (memRangeOk memLen outOff 8) then errnoToInt Fault
    else
        let res =
            if clockId = 0 then clockWallNow host
            elif clockId = 1 then clockMonotonicNow host
            else Err Inval
        match res with
        | Err e -> errnoToInt e
        | Ok ns ->
            writeI64LE mem outOff ns
            errnoToInt Success

/// wasi_snapshot_preview1::random_get(bufOff, bufLen) -> errno
let p1RandomGet (host: Host) (mem: byte[]) (memLen: int) (bufOff: int) (bufLen: int) : int =
    if not (memRangeOk memLen bufOff bufLen) then errnoToInt Fault
    else
        match randomBytes host bufLen with
        | Err e -> errnoToInt e
        | Ok bytes ->
            copyBytes bytes 0 mem bufOff bufLen
            errnoToInt Success

// ============================================================================
// Pure-F# Core WebAssembly Binary (.wasm v1) Parser & Interpreter
//
// Zero host recursion, strict fuel metering, bounded stack/frames/memory,
// fail-closed import validation (unknown imports fail instantiation before
// executing a single instruction).
// ============================================================================

type WasmFuncType = {
    Params: byte[]   // 0x7F = i32, 0x7E = i64
    Results: byte[]
}

type private WasmImport = {
    Module: string
    Name: string
    TypeIdx: int
}

type private WasmExport = {
    Name: string
    Kind: byte
    Index: int
}

type private WasmDataSeg = {
    Offset: int
    Bytes: byte[]
}

type private WasmElemSeg = {
    Offset: int
    FuncIdxs: int[]
}

type private WasmModule = {
    Types: WasmFuncType[]
    Imports: WasmImport[]
    FuncTypeIdxs: int[]
    HasTable: bool
    TableMin: int
    TableMax: int
    MinPages: int
    MaxPages: int
    HasMemory: bool
    GlobalInits: int64[]
    GlobalTypes: byte[]
    GlobalMuts: byte[]
    Exports: WasmExport[]
    ElemSegs: WasmElemSeg[]
    CodeBodies: byte[][]
    DataSegs: WasmDataSeg[]
}

type WasmRunResult = {
    ReturnValue: int64
    Memory: byte[]
    MemorySize: int
    StepsUsed: int
    ExitCode: int option
}

type private Reader = {
    Bytes: byte[]
    mutable Pos: int
    Limit: int
}

let private rdU8 (r: Reader) : WasiResult<int> =
    if r.Pos >= r.Limit then Err Inval
    else
        let v = int r.Bytes.[r.Pos]
        r.Pos <- r.Pos + 1
        Ok v

let private rdLebU32 (r: Reader) : WasiResult<uint32> =
    let mutable result = 0u
    let mutable shift = 0
    let mutable doneRead = false
    let mutable err = false
    while not doneRead && not err do
        if r.Pos >= r.Limit || shift >= 35 then err <- true
        else
            let b = uint32 r.Bytes.[r.Pos]
            r.Pos <- r.Pos + 1
            if shift = 28 && (b &&& 0xF0u) <> 0u then err <- true
            else
                result <- result ||| ((b &&& 0x7Fu) <<< shift)
                if (b &&& 0x80u) = 0u then doneRead <- true
                else shift <- shift + 7
    if err then Err Inval else Ok result

let private rdLebI32 (r: Reader) : WasiResult<int> =
    let mutable result = 0
    let mutable shift = 0
    let mutable lastByte = 0
    let mutable doneRead = false
    let mutable err = false
    while not doneRead && not err do
        if r.Pos >= r.Limit || shift >= 35 then err <- true
        else
            let b = int r.Bytes.[r.Pos]
            r.Pos <- r.Pos + 1
            lastByte <- b
            result <- result ||| ((b &&& 0x7F) <<< shift)
            shift <- shift + 7
            if (b &&& 0x80) = 0 then doneRead <- true
    if err then Err Inval
    else
        if shift < 32 && (lastByte &&& 0x40) <> 0 then
            result <- result ||| ((-1) <<< shift)
        Ok result

let private rdLebI64 (r: Reader) : WasiResult<int64> =
    let mutable result = 0L
    let mutable shift = 0
    let mutable lastByte = 0
    let mutable doneRead = false
    let mutable err = false
    while not doneRead && not err do
        if r.Pos >= r.Limit || shift >= 70 then err <- true
        else
            let b = int r.Bytes.[r.Pos]
            r.Pos <- r.Pos + 1
            lastByte <- b
            result <- result ||| (int64 (b &&& 0x7F) <<< shift)
            shift <- shift + 7
            if (b &&& 0x80) = 0 then doneRead <- true
    if err then Err Inval
    else
        if shift < 64 && (lastByte &&& 0x40) <> 0 then
            result <- result ||| ((-1L) <<< shift)
        Ok result

let private rdNameWithLimit (r: Reader) (maxLen: int) : WasiResult<string> =
    match rdLebU32 r with
    | Err e -> Err e
    | Ok ulen ->
        if int64 ulen > int64 maxLen || int64 r.Pos + int64 ulen > int64 r.Limit then Err Inval
        else
            let len = int ulen
            match decodeUtf8Strict r.Bytes r.Pos len with
            | Err e -> Err e
            | Ok s ->
                r.Pos <- r.Pos + len
                Ok s

let private rdName (r: Reader) : WasiResult<string> =
    match rdLebU32 r with
    | Err e -> Err e
    | Ok ulen ->
        if int64 ulen > 256L || int64 r.Pos + int64 ulen > int64 r.Limit then Err Inval
        else
            let len = int ulen
            let s = decodeAscii r.Bytes r.Pos len
            r.Pos <- r.Pos + len
            Ok s

let private parseConstI32Expr (r: Reader) : WasiResult<int> =
    match rdU8 r with
    | Ok 0x41 ->
        match rdLebI32 r with
        | Err e -> Err e
        | Ok v ->
            match rdU8 r with
            | Ok 0x0B -> Ok v
            | _ -> Err Inval
    | _ -> Err Inval

let private parseGlobalInitExpr
    (r: Reader)
    (valType: int)
    (definedCount: int)
    (gTypes: byte[])
    (gMuts: byte[])
    (gInits: int64[])
    : WasiResult<int64> =
    match rdU8 r with
    | Err e -> Err e
    | Ok op ->
        if op = 0x41 && valType = 0x7F then // i32.const
            match rdLebI32 r with
            | Err e -> Err e
            | Ok v ->
                match rdU8 r with
                | Ok 0x0B -> Ok (int64 v)
                | _ -> Err Inval
        elif op = 0x42 && valType = 0x7E then // i64.const
            match rdLebI64 r with
            | Err e -> Err e
            | Ok v ->
                match rdU8 r with
                | Ok 0x0B -> Ok v
                | _ -> Err Inval
        elif op = 0x43 && valType = 0x7D then // f32.const (4-byte fixed LE IEEE-754 bits)
            if r.Limit - r.Pos < 4 then Err Inval
            else
                let v = readU32LE r.Bytes r.Pos
                r.Pos <- r.Pos + 4
                match rdU8 r with
                | Ok 0x0B -> Ok (int64 v)
                | _ -> Err Inval
        elif op = 0x44 && valType = 0x7C then // f64.const (8-byte fixed LE IEEE-754 bits)
            if r.Limit - r.Pos < 8 then Err Inval
            else
                let v = readU64LE r.Bytes r.Pos
                r.Pos <- r.Pos + 8
                match rdU8 r with
                | Ok 0x0B -> Ok (int64 v)
                | _ -> Err Inval
        elif op = 0x23 then // global.get (prior immutable global of matching valtype only)
            match rdLebU32 r with
            | Err e -> Err e
            | Ok idxU ->
                if idxU >= uint32 definedCount then Err Inval
                else
                    let idx = int idxU
                    if int gTypes.[idx] <> valType || gMuts.[idx] <> 0uy then Err Inval
                    else
                        match rdU8 r with
                        | Ok 0x0B -> Ok gInits.[idx]
                        | _ -> Err Inval
        else Err Inval

let private parseWasmModule (wasm: byte[]) (maxPagesCap: int) : WasiResult<WasmModule> =
    if wasm.Length < 8 then Err Inval
    elif wasm.[0] <> 0x00uy || wasm.[1] <> 0x61uy || wasm.[2] <> 0x73uy || wasm.[3] <> 0x6Duy then Err Inval
    elif wasm.[4] <> 0x01uy || wasm.[5] <> 0x00uy || wasm.[6] <> 0x00uy || wasm.[7] <> 0x00uy then Err Inval
    else
        let r = { Bytes = wasm; Pos = 8; Limit = wasm.Length }
        let mutable types : WasmFuncType[] = [||]
        let mutable imports : WasmImport[] = [||]
        let mutable funcTypes : int[] = [||]
        let mutable hasTable = false
        let mutable tableMin = 0
        let mutable tableMax = maxTableSize
        let mutable hasMem = false
        let mutable minPages = 0
        let mutable maxPages = maxPagesCap
        let mutable globalInits : int64[] = [||]
        let mutable globalTypes : byte[] = [||]
        let mutable globalMuts : byte[] = [||]
        let mutable exports : WasmExport[] = [||]
        let mutable elemSegs : WasmElemSeg[] = [||]
        let mutable codeBodies : byte[][] = [||]
        let mutable dataSegs : WasmDataSeg[] = [||]
        let mutable dataCountOpt : int64 option = None
        let mutable parseErr : WasiErrno option = None

        while r.Pos < r.Limit && parseErr.IsNone do
            match rdU8 r with
            | Err e -> parseErr <- Some e
            | Ok secId ->
                match rdLebU32 r with
                | Err e -> parseErr <- Some e
                | Ok secLenU ->
                    if int64 r.Pos + int64 secLenU > int64 r.Limit then
                        parseErr <- Some Inval
                    else
                        let secLen = int secLenU
                        let secEnd = r.Pos + secLen
                        let sr = { Bytes = wasm; Pos = r.Pos; Limit = secEnd }
                        match secId with
                        | 1 -> // Type section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > maxTypes then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<WasmFuncType> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdU8 sr with
                                        | Ok 0x60 ->
                                            match rdLebU32 sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok pCntU ->
                                                let pCnt = int pCntU
                                                if pCnt < 0 || pCnt > 16 || sr.Pos + pCnt > sr.Limit then parseErr <- Some Inval
                                                else
                                                    let ps = sliceBytes sr.Bytes sr.Pos pCnt
                                                    sr.Pos <- sr.Pos + pCnt
                                                    match rdLebU32 sr with
                                                    | Err e -> parseErr <- Some e
                                                    | Ok rCntU ->
                                                        let rCnt = int rCntU
                                                        if rCnt < 0 || rCnt > 4 || sr.Pos + rCnt > sr.Limit then parseErr <- Some Inval
                                                        else
                                                            let rs = sliceBytes sr.Bytes sr.Pos rCnt
                                                            sr.Pos <- sr.Pos + rCnt
                                                            arr.[i] <- { Params = ps; Results = rs }
                                        | _ -> parseErr <- Some Inval
                                        i <- i + 1
                                    types <- arr
                        | 2 -> // Import section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > maxImports then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<WasmImport> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdName sr with
                                        | Err e -> parseErr <- Some e
                                        | Ok modName ->
                                            match rdName sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok fieldName ->
                                                match rdU8 sr with
                                                | Ok 0x00 -> // func import
                                                    match rdLebU32 sr with
                                                    | Err e -> parseErr <- Some e
                                                    | Ok tIdxU ->
                                                        let tIdx = int tIdxU
                                                        if tIdx < 0 || tIdx >= types.Length then parseErr <- Some Inval
                                                        else arr.[i] <- { Module = modName; Name = fieldName; TypeIdx = tIdx }
                                                | _ -> parseErr <- Some NoSys
                                        i <- i + 1
                                    imports <- arr
                        | 3 -> // Function section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > maxFunctions then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<int> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdLebU32 sr with
                                        | Err e -> parseErr <- Some e
                                        | Ok tIdxU ->
                                            let tIdx = int tIdxU
                                            if tIdx < 0 || tIdx >= types.Length then parseErr <- Some Inval
                                            else arr.[i] <- tIdx
                                        i <- i + 1
                                    funcTypes <- arr
                        | 4 -> // Table section (single funcref table with bounded limits)
                            if hasTable then parseErr <- Some Inval
                            else
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if cntU <> 1u then parseErr <- Some Inval
                                    else
                                        match rdU8 sr with
                                        | Err e -> parseErr <- Some e
                                        | Ok elemType ->
                                            if elemType <> 0x70 then parseErr <- Some Inval // funcref only
                                            else
                                                match rdU8 sr with
                                                | Err e -> parseErr <- Some e
                                                | Ok flags ->
                                                    if flags <> 0 && flags <> 1 then parseErr <- Some Inval
                                                    else
                                                        match rdLebU32 sr with
                                                        | Err e -> parseErr <- Some e
                                                        | Ok minU ->
                                                            if int64 minU > int64 maxTableSize then
                                                                parseErr <- Some NoSpc
                                                            else
                                                                let minT = int minU
                                                                let maxT =
                                                                    if (flags &&& 1) <> 0 then
                                                                        match rdLebU32 sr with
                                                                        | Ok mxU ->
                                                                            if int64 mxU < int64 minT then -1
                                                                            elif int64 mxU > int64 maxTableSize then maxTableSize
                                                                            else int mxU
                                                                        | Err _ -> -1
                                                                    else maxTableSize
                                                                if maxT < minT then
                                                                    parseErr <- Some Inval
                                                                elif sr.Pos <> sr.Limit then
                                                                    parseErr <- Some Inval
                                                                else
                                                                    hasTable <- true
                                                                    tableMin <- minT
                                                                    tableMax <- maxT
                        | 5 -> // Memory section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                if cntU <> 1u then parseErr <- Some Inval
                                else
                                    match rdU8 sr with
                                    | Err e -> parseErr <- Some e
                                    | Ok flags ->
                                        match rdLebU32 sr with
                                        | Err e -> parseErr <- Some e
                                        | Ok minU ->
                                            let minP = int minU
                                            let maxP =
                                                if (flags &&& 1) <> 0 then
                                                    match rdLebU32 sr with
                                                    | Ok mx -> min maxPagesCap (int mx)
                                                    | Err _ -> -1
                                                else maxPagesCap
                                            if minP < 0 || minP > maxPagesCap || maxP < minP then
                                                parseErr <- Some NoSpc
                                            else
                                                hasMem <- true
                                                minPages <- minP
                                                maxPages <- maxP
                        | 6 -> // Global section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > maxGlobals then parseErr <- Some Inval
                                else
                                    let inits = Array.zeroCreate<int64> cnt
                                    let gTypes = Array.zeroCreate<byte> cnt
                                    let gMuts = Array.zeroCreate<byte> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdU8 sr, rdU8 sr with
                                        | Ok valType, Ok mutFlag ->
                                            if (valType <> 0x7F && valType <> 0x7E && valType <> 0x7D && valType <> 0x7C)
                                               || (mutFlag <> 0 && mutFlag <> 1) then
                                                parseErr <- Some Inval
                                            else
                                                gTypes.[i] <- byte valType
                                                gMuts.[i] <- byte mutFlag
                                                match parseGlobalInitExpr sr valType i gTypes gMuts inits with
                                                | Ok v -> inits.[i] <- v
                                                | Err e -> parseErr <- Some e
                                        | _ -> parseErr <- Some Inval
                                        i <- i + 1
                                    globalInits <- inits
                                    globalTypes <- gTypes
                                    globalMuts <- gMuts
                        | 7 -> // Export section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > maxExports then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<WasmExport> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdName sr, rdU8 sr, rdLebU32 sr with
                                        | Ok name, Ok kind, Ok idxU ->
                                            arr.[i] <- { Name = name; Kind = byte kind; Index = int idxU }
                                        | _ -> parseErr <- Some Inval
                                        i <- i + 1
                                    exports <- arr
                        | 9 -> // Element section (active table-0 funcref segments with strict i32.const offset)
                            if elemSegs.Length > 0 then parseErr <- Some Inval
                            else
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    let cnt = int cntU
                                    if int64 cntU > 64L then parseErr <- Some Inval
                                    elif cnt > 0 && not hasTable then parseErr <- Some Inval
                                    else
                                        let totalFuncs = int64 imports.Length + int64 funcTypes.Length
                                        let arr = Array.zeroCreate<WasmElemSeg> cnt
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match rdU8 sr with
                                            | Ok 0x00 ->
                                                match parseConstI32Expr sr, rdLebU32 sr with
                                                | Ok off, Ok fCntU ->
                                                    if off < 0 || int64 fCntU > int64 maxTableSize || int64 off + int64 fCntU > int64 tableMin then
                                                        parseErr <- Some Inval
                                                    else
                                                        let fCnt = int fCntU
                                                        let fIdxs = Array.zeroCreate<int> fCnt
                                                        let mutable j = 0
                                                        while j < fCnt && parseErr.IsNone do
                                                            match rdLebU32 sr with
                                                            | Err e -> parseErr <- Some e
                                                            | Ok fIdxU ->
                                                                if int64 fIdxU >= totalFuncs then
                                                                    parseErr <- Some Inval
                                                                else
                                                                    fIdxs.[j] <- int fIdxU
                                                            j <- j + 1
                                                        if parseErr.IsNone then
                                                            arr.[i] <- { Offset = off; FuncIdxs = fIdxs }
                                                | _ -> parseErr <- Some Inval
                                            | _ -> parseErr <- Some Inval
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                                        elif parseErr.IsNone then
                                            elemSegs <- arr
                        | 10 -> // Code section
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt <> funcTypes.Length then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<byte[]> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdLebU32 sr with
                                        | Err e -> parseErr <- Some e
                                        | Ok bLenU ->
                                            let bLen = int bLenU
                                            if bLen < 0 || bLen > maxCodeBytes || sr.Pos + bLen > sr.Limit then
                                                parseErr <- Some Inval
                                            else
                                                arr.[i] <- sliceBytes sr.Bytes sr.Pos bLen
                                                sr.Pos <- sr.Pos + bLen
                                        i <- i + 1
                                    codeBodies <- arr
                        | 11 -> // Data section (active segments strictly require i32.const offset; elem/data offsets stay i32)
                            match rdLebU32 sr with
                            | Err e -> parseErr <- Some e
                            | Ok cntU ->
                                let cnt = int cntU
                                if cnt < 0 || cnt > 64 then parseErr <- Some Inval
                                else
                                    let arr = Array.zeroCreate<WasmDataSeg> cnt
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdU8 sr with
                                        | Ok 0x00 ->
                                            match parseConstI32Expr sr, rdLebU32 sr with
                                            | Ok off, Ok dLenU ->
                                                let dLen = int dLenU
                                                if off < 0 || dLen < 0 || sr.Pos + dLen > sr.Limit then
                                                    parseErr <- Some Inval
                                                else
                                                    arr.[i] <- { Offset = off; Bytes = sliceBytes sr.Bytes sr.Pos dLen }
                                                    sr.Pos <- sr.Pos + dLen
                                            | _ -> parseErr <- Some Inval
                                        | _ -> parseErr <- Some Inval
                                        i <- i + 1
                                    dataSegs <- arr
                        | 12 -> // DataCount section (optional single u32; validated against section 11)
                            match rdLebU32 sr with
                            | Ok dcU when sr.Pos = sr.Limit ->
                                dataCountOpt <- Some (int64 dcU)
                            | _ -> parseErr <- Some Inval
                        | 0 -> () // custom section ignored
                        | _ -> () // skip unsupported non-essential sections
                        r.Pos <- secEnd

        if parseErr.IsNone then
            match dataCountOpt with
            | Some dc when dc <> int64 dataSegs.Length -> parseErr <- Some Inval
            | _ -> ()

        match parseErr with
        | Some e -> Err e
        | None ->
            Ok { Types = types
                 Imports = imports
                 FuncTypeIdxs = funcTypes
                 HasTable = hasTable
                 TableMin = tableMin
                 TableMax = tableMax
                 MinPages = minPages
                 MaxPages = maxPages
                 HasMemory = hasMem
                 GlobalInits = globalInits
                 GlobalTypes = globalTypes
                 GlobalMuts = globalMuts
                 Exports = exports
                 ElemSegs = elemSegs
                 CodeBodies = codeBodies
                 DataSegs = dataSegs }

// Skip a structured block body starting immediately after block/loop/if header.
let private findMatchingElseOrEnd (code: byte[]) (startPos: int) (codeLen: int) (stopAtElse: bool) : WasiResult<struct (int * bool)> =
    let mutable p = startPos
    let mutable depth = 0
    let mutable found = -1
    let mutable isElse = false
    let mutable err = false
    while p < codeLen && found < 0 && not err do
        let op = int code.[p]
        p <- p + 1
        match op with
        | 0x02 | 0x03 | 0x04 -> // block, loop, if
            if p >= codeLen then err <- true
            else
                p <- p + 1 // blocktype byte
                depth <- depth + 1
        | 0x05 -> // else
            if depth = 0 && stopAtElse then
                found <- p
                isElse <- true
        | 0x0B -> // end
            if depth = 0 then
                found <- p
                isElse <- false
            else depth <- depth - 1
        | 0x0C | 0x0D | 0x10 | 0x20 | 0x21 | 0x22 | 0x23 | 0x24 | 0x3F | 0x40 ->
            // single LEB immediate
            let mutable doneLeb = false
            while p < codeLen && not doneLeb do
                let b = int code.[p]
                p <- p + 1
                if (b &&& 0x80) = 0 then doneLeb <- true
        | 0x41 | 0x42 ->
            let mutable doneLeb = false
            while p < codeLen && not doneLeb do
                let b = int code.[p]
                p <- p + 1
                if (b &&& 0x80) = 0 then doneLeb <- true
        | 0x28 | 0x29 | 0x2A | 0x2B | 0x2C | 0x2D | 0x2E | 0x2F | 0x36 | 0x37 | 0x38 | 0x39 | 0x3A | 0x3B ->
            // two LEB immediates (align, offset)
            for _k = 0 to 1 do
                let mutable doneLeb = false
                while p < codeLen && not doneLeb do
                    let b = int code.[p]
                    p <- p + 1
                    if (b &&& 0x80) = 0 then doneLeb <- true
        | 0x11 -> // call_indirect (typeIdx, tableIdx)
            for _k = 0 to 1 do
                let mutable doneLeb = false
                let mutable shift = 0
                while p < codeLen && not doneLeb && not err do
                    if shift >= 35 then err <- true
                    else
                        let b = int code.[p]
                        p <- p + 1
                        if shift = 28 && (b &&& 0xF0) <> 0 then err <- true
                        elif (b &&& 0x80) = 0 then doneLeb <- true
                        else shift <- shift + 7
                if not doneLeb then err <- true
        | 0x43 -> // f32.const (4-byte fixed LE immediate)
            if codeLen - p < 4 then err <- true
            else p <- p + 4
        | 0x44 -> // f64.const (8-byte fixed LE immediate)
            if codeLen - p < 8 then err <- true
            else p <- p + 8
        | 0xFC -> // misc / bulk-memory prefix (sub-opcode u32 + immediates)
            let sr = { Bytes = code; Pos = p; Limit = codeLen }
            match rdLebU32 sr with
            | Err _ -> err <- true
            | Ok subOp ->
                p <- sr.Pos
                let skipLeb () =
                    let lr = { Bytes = code; Pos = p; Limit = codeLen }
                    match rdLebU32 lr with
                    | Ok _ -> p <- lr.Pos
                    | Err _ -> err <- true
                match subOp with
                | 0u | 1u | 2u | 3u | 4u | 5u | 6u | 7u -> () // saturating truncations
                | 8u -> // memory.init (dataidx u32, reserved 0x00)
                    skipLeb ()
                    if not err then
                        if p >= codeLen then err <- true
                        else p <- p + 1
                | 9u | 13u | 15u | 16u | 17u -> // data.drop, elem.drop, table.grow, table.size, table.fill
                    skipLeb ()
                | 10u -> // memory.copy (dst memidx byte, src memidx byte)
                    if codeLen - p < 2 then err <- true
                    else p <- p + 2
                | 11u -> // memory.fill (dst memidx byte)
                    if codeLen - p < 1 then err <- true
                    else p <- p + 1
                | 12u | 14u -> // table.init, table.copy (two u32 immediates)
                    skipLeb ()
                    if not err then skipLeb ()
                | _ -> err <- true
        | _ -> ()
    if err || found < 0 then Err Inval
    else Ok (struct (found, isElse))

// ============================================================================
// WASI Import Dispatcher (fail-closed: unknown imports rejected at load time)
// ============================================================================

let private isKnownImport (modName: string) (fieldName: string) : bool =
    match modName, fieldName with
    | "wasi_snapshot_preview1", "fd_write"
    | "wasi_snapshot_preview1", "fd_read"
    | "wasi_snapshot_preview1", "fd_close"
    | "wasi_snapshot_preview1", "clock_time_get"
    | "wasi_snapshot_preview1", "random_get"
    | "wasi_snapshot_preview1", "proc_exit"
    | "wasi:cli/stdout", "write"
    | "wasi:cli/stdout", "get-stdout"
    | "wasi:cli/stderr", "write"
    | "wasi:cli/stderr", "get-stderr"
    | "wasi:clocks/monotonic-clock", "now"
    | "wasi:clocks/monotonic-clock", "resolution"
    | "wasi:clocks/monotonic-clock", "subscribe-duration"
    | "wasi:clocks/monotonic-clock", "subscribe-instant"
    | "wasi:clocks/wall-clock", "now"
    | "wasi:clocks/wall-clock", "resolution"
    | "wasi:io/poll", "poll-ready"
    | "wasi:io/poll", "poll"
    | "wasi:io/poll", "drop-pollable"
    | "wasi:io/streams", "read"
    | "wasi:io/streams", "skip"
    | "wasi:io/streams", "check-write"
    | "wasi:io/streams", "write"
    | "wasi:io/streams", "flush"
    | "wasi:io/streams", "subscribe"
    | "wasi:io/streams", "drop-input-stream"
    | "wasi:io/streams", "drop-output-stream"
    | "wasi:random/random", "get-random-bytes"
    | "wasi:random/random", "get-random-u64"
    | "wasi:filesystem/types", "preopen-dir"
    | "wasi:filesystem/types", "open-at"
    | "wasi:filesystem/types", "read"
    | "wasi:filesystem/types", "write"
    | "wasi:filesystem/types", "stat-at"
    | "wasi:filesystem/types", "list-dir"
    | "wasi:filesystem/types", "mkdir"
    | "wasi:filesystem/types", "unlink"
    | "wasi:filesystem/types", "close"
    | "wasi:sockets/tcp", "connect"
    | "wasi:sockets/tcp", "send"
    | "wasi:sockets/tcp", "recv"
    | "wasi:sockets/tcp", "close"
    | "rbt:cap/fonts", "default"
    | "rbt:cap/fonts", "list"
    | "rbt:cap/fonts", "match"
    | "rbt:cap/kv", "get"
    | "rbt:cap/kv", "set"
    | "rbt:cap/kv", "delete" -> true
    | _ -> false

/// Resolve the expected core Wasm function signature for a known host import,
/// matching `dispatchImport`. Returns `None` for unknown imports.
let private hostImportCoreTypeOpt (modName: string) (fieldName: string) : WasmFuncType option =
    match modName, fieldName with
    // --- WASI Preview 1 ---
    | "wasi_snapshot_preview1", "fd_write"
    | "wasi_snapshot_preview1", "fd_read" -> Some { Params = [| 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi_snapshot_preview1", "fd_close" -> Some { Params = [| 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi_snapshot_preview1", "clock_time_get" -> Some { Params = [| 0x7Fuy; 0x7Euy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi_snapshot_preview1", "random_get" -> Some { Params = [| 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi_snapshot_preview1", "proc_exit" -> Some { Params = [| 0x7Fuy |]; Results = [||] }
    // --- wasi:cli ---
    | "wasi:cli/stdout", "write"
    | "wasi:cli/stderr", "write" -> Some { Params = [| 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:cli/stdout", "get-stdout"
    | "wasi:cli/stderr", "get-stderr" -> Some { Params = [||]; Results = [| 0x7Euy |] }
    // --- wasi:io/poll & wasi:io/streams ---
    | "wasi:io/poll", "poll-ready"
    | "wasi:io/poll", "drop-pollable" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Fuy |] }
    | "wasi:io/poll", "poll" -> Some { Params = [| 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:io/streams", "read"
    | "wasi:io/streams", "write" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:io/streams", "skip" -> Some { Params = [| 0x7Euy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:io/streams", "check-write"
    | "wasi:io/streams", "flush"
    | "wasi:io/streams", "drop-input-stream"
    | "wasi:io/streams", "drop-output-stream" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Fuy |] }
    | "wasi:io/streams", "subscribe" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Euy |] }
    // --- wasi:clocks ---
    | "wasi:clocks/monotonic-clock", "now"
    | "wasi:clocks/monotonic-clock", "resolution"
    | "wasi:clocks/wall-clock", "now"
    | "wasi:clocks/wall-clock", "resolution" -> Some { Params = [||]; Results = [| 0x7Euy |] }
    | "wasi:clocks/monotonic-clock", "subscribe-duration"
    | "wasi:clocks/monotonic-clock", "subscribe-instant" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Euy |] }
    // --- wasi:random ---
    | "wasi:random/random", "get-random-bytes" -> Some { Params = [| 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:random/random", "get-random-u64" -> Some { Params = [||]; Results = [| 0x7Euy |] }
    // --- wasi:filesystem/types ---
    | "wasi:filesystem/types", "preopen-dir" -> Some { Params = [||]; Results = [| 0x7Euy |] }
    | "wasi:filesystem/types", "open-at" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Euy |] }
    | "wasi:filesystem/types", "read"
    | "wasi:filesystem/types", "write"
    | "wasi:filesystem/types", "mkdir"
    | "wasi:filesystem/types", "unlink" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:filesystem/types", "stat-at" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Euy |] }
    | "wasi:filesystem/types", "list-dir" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:filesystem/types", "close" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Fuy |] }
    // --- wasi:sockets/tcp ---
    | "wasi:sockets/tcp", "connect" -> Some { Params = [| 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Euy |] }
    | "wasi:sockets/tcp", "send"
    | "wasi:sockets/tcp", "recv" -> Some { Params = [| 0x7Euy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "wasi:sockets/tcp", "close" -> Some { Params = [| 0x7Euy |]; Results = [| 0x7Fuy |] }
    // --- rbt:cap/fonts & rbt:cap/kv ---
    | "rbt:cap/fonts", "default" -> Some { Params = [||]; Results = [| 0x7Fuy |] }
    | "rbt:cap/fonts", "list" -> Some { Params = [| 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "rbt:cap/fonts", "match"
    | "rbt:cap/kv", "get"
    | "rbt:cap/kv", "set" -> Some { Params = [| 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | "rbt:cap/kv", "delete" -> Some { Params = [| 0x7Fuy; 0x7Fuy |]; Results = [| 0x7Fuy |] }
    | _ -> None

let private wasmTypesMatch (a: WasmFuncType) (b: WasmFuncType) : bool =
    if a.Params.Length <> b.Params.Length || a.Results.Length <> b.Results.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.Params.Length do
            if a.Params.[i] <> b.Params.[i] then ok <- false
            i <- i + 1
        let mutable j = 0
        while ok && j < a.Results.Length do
            if a.Results.[j] <> b.Results.[j] then ok <- false
            j <- j + 1
        ok

let private dispatchImport
    (host: Host)
    (mem: byte[])
    (memLen: int)
    (imp: WasmImport)
    (args: int64[])
    : WasiResult<int64 option> =
    if host.Revoked then Err Perm
    else
        match imp.Module, imp.Name with
        // --- WASI Preview 1 ---
        | "wasi_snapshot_preview1", "fd_write" when args.Length = 4 ->
            Ok (Some (int64 (p1FdWrite host mem memLen (int args.[0]) (int args.[1]) (int args.[2]) (int args.[3]))))
        | "wasi_snapshot_preview1", "fd_read" when args.Length = 4 ->
            Ok (Some (int64 (p1FdRead host mem memLen (int args.[0]) (int args.[1]) (int args.[2]) (int args.[3]))))
        | "wasi_snapshot_preview1", "fd_close" when args.Length = 1 ->
            Ok (Some (int64 (p1FdClose host (int args.[0]))))
        | "wasi_snapshot_preview1", "clock_time_get" when args.Length = 3 ->
            Ok (Some (int64 (p1ClockTimeGet host mem memLen (int args.[0]) (int args.[2]))))
        | "wasi_snapshot_preview1", "random_get" when args.Length = 2 ->
            Ok (Some (int64 (p1RandomGet host mem memLen (int args.[0]) (int args.[1]))))
        | "wasi_snapshot_preview1", "proc_exit" when args.Length = 1 ->
            host.ExitCode <- Some (int args.[0])
            Ok None

        // --- wasi:cli ---
        | "wasi:cli/stdout", "write" when args.Length = 2 ->
            match memReadBytes mem memLen (int args.[0]) (int args.[1]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok data ->
                match cliStdoutWrite host data with
                | Ok n -> Ok (Some (int64 n))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:cli/stderr", "write" when args.Length = 2 ->
            match memReadBytes mem memLen (int args.[0]) (int args.[1]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok data ->
                match cliStderrWrite host data with
                | Ok n -> Ok (Some (int64 n))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:cli/stdout", "get-stdout" when args.Length = 0 ->
            match ioGetStdoutStream host with
            | Ok h -> Ok (Some (packHandle h))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:cli/stderr", "get-stderr" when args.Length = 0 ->
            match ioGetStderrStream host with
            | Ok h -> Ok (Some (packHandle h))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))

        // --- wasi:io/poll & wasi:io/streams ---
        | "wasi:io/poll", "poll-ready" when args.Length = 1 ->
            match ioPollableReady host (unpackHandle args.[0]) with
            | Ok true -> Ok (Some 1L)
            | Ok false -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/poll", "poll" when args.Length = 4 ->
            // (handlesOff: i32, count: i32, outOff: i32, outCap: i32) -> i32 readyCount or -errno
            let hOff = int args.[0]
            let cnt = int args.[1]
            let oOff = int args.[2]
            let oCap = int args.[3]
            if cnt <= 0 || cnt > maxPollables || oCap < 0 then Ok (Some (int64 -(errnoToInt Inval)))
            elif not (memRangeOk memLen hOff (cnt * 8)) || not (memRangeOk memLen oOff (oCap * 4)) then
                Ok (Some (int64 -(errnoToInt Fault)))
            else
                let hs = Array.zeroCreate<Handle> cnt
                for i = 0 to cnt - 1 do
                    hs.[i] <- unpackHandle (readI64LE mem (hOff + i * 8))
                match ioPoll host hs with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok ready ->
                    if ready.Length > oCap then Ok (Some (int64 -(errnoToInt NoSpc)))
                    else
                        for i = 0 to ready.Length - 1 do
                            writeI32LE mem (oOff + i * 4) ready.[i]
                        Ok (Some (int64 ready.Length))
        | "wasi:io/poll", "drop-pollable" when args.Length = 1 ->
            match closeHandle host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "read" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            let oOff = int args.[1]
            let maxL = int args.[2]
            if not (memRangeOk memLen oOff maxL) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match ioInputStreamRead host h maxL with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok data ->
                    copyBytes data 0 mem oOff data.Length
                    Ok (Some (int64 data.Length))
        | "wasi:io/streams", "skip" when args.Length = 2 ->
            match ioInputStreamSkip host (unpackHandle args.[0]) (int args.[1]) with
            | Ok n -> Ok (Some (int64 n))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "check-write" when args.Length = 1 ->
            match ioOutputStreamCheckWrite host (unpackHandle args.[0]) with
            | Ok n -> Ok (Some (int64 n))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "write" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            match memReadBytes mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok data ->
                match ioOutputStreamWrite host h data with
                | Ok n -> Ok (Some (int64 n))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "flush" when args.Length = 1 ->
            match ioOutputStreamFlush host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "subscribe" when args.Length = 1 ->
            match ioSubscribeStream host (unpackHandle args.[0]) with
            | Ok ph -> Ok (Some (packHandle ph))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "drop-input-stream" when args.Length = 1 ->
            match closeHandle host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:io/streams", "drop-output-stream" when args.Length = 1 ->
            match closeHandle host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))

        // --- wasi:clocks ---
        | "wasi:clocks/monotonic-clock", "now" when args.Length = 0 ->
            match clockMonotonicNow host with
            | Ok ns -> Ok (Some ns)
            | Err e -> Err e
        | "wasi:clocks/monotonic-clock", "resolution" when args.Length = 0 ->
            match clockMonotonicResolution host with
            | Ok ns -> Ok (Some ns)
            | Err e -> Err e
        | "wasi:clocks/monotonic-clock", "subscribe-duration" when args.Length = 1 ->
            match ioClockSubscribeDuration host args.[0] with
            | Ok ph -> Ok (Some (packHandle ph))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:clocks/monotonic-clock", "subscribe-instant" when args.Length = 1 ->
            match ioClockSubscribeInstant host args.[0] with
            | Ok ph -> Ok (Some (packHandle ph))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:clocks/wall-clock", "now" when args.Length = 0 ->
            match clockWallNow host with
            | Ok ns -> Ok (Some ns)
            | Err e -> Err e
        | "wasi:clocks/wall-clock", "resolution" when args.Length = 0 ->
            match clockWallResolution host with
            | Ok ns -> Ok (Some ns)
            | Err e -> Err e

        // --- wasi:random ---
        | "wasi:random/random", "get-random-bytes" when args.Length = 2 ->
            let errno = p1RandomGet host mem memLen (int args.[0]) (int args.[1])
            Ok (Some (int64 errno))
        | "wasi:random/random", "get-random-u64" when args.Length = 0 ->
            match randomU64 host with
            | Ok v -> Ok (Some v)
            | Err e -> Err e

        // --- wasi:filesystem/types ---
        // Handles are passed as packed int64: low 16 bits = slot, high 48 bits = gen.
        | "wasi:filesystem/types", "preopen-dir" when args.Length = 0 ->
            match fsPreopenDir host with
            | Ok h -> Ok (Some (packHandle h))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "open-at" when args.Length = 4 ->
            // (dirHandle: i64, pathOff: i32, pathLen: i32, flags: i32) -> i64 handle or -errno
            // flags bit 0 = write, bit 1 = create, bit 2 = truncate, bit 3 = followSymlinks
            let dirH = unpackHandle args.[0]
            let flags = int args.[3]
            match memReadAscii mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok path ->
                let res = fsOpen host dirH path ((flags &&& 1) <> 0) ((flags &&& 2) <> 0) ((flags &&& 4) <> 0) ((flags &&& 8) <> 0)
                match res with
                | Ok h -> Ok (Some (packHandle h))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "read" when args.Length = 3 ->
            // (fileHandle: i64, outOff: i32, maxLen: i32) -> i32 bytesRead or -errno
            let h = unpackHandle args.[0]
            let outOff = int args.[1]
            let maxLen = int args.[2]
            if not (memRangeOk memLen outOff maxLen) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match fsRead host h maxLen with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok data ->
                    copyBytes data 0 mem outOff data.Length
                    Ok (Some (int64 data.Length))
        | "wasi:filesystem/types", "write" when args.Length = 3 ->
            // (fileHandle: i64, dataOff: i32, dataLen: i32) -> i32 bytesWritten or -errno
            let h = unpackHandle args.[0]
            match memReadBytes mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok data ->
                match fsWrite host h data with
                | Ok n -> Ok (Some (int64 n))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "stat-at" when args.Length = 3 ->
            // (dirHandle: i64, pathOff: i32, pathLen: i32) -> i64 size or -errno
            let h = unpackHandle args.[0]
            match memReadAscii mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok path ->
                match fsStatAt host h path with
                | Ok st -> Ok (Some st.Size)
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "list-dir" when args.Length = 5 ->
            // (dirHandle: i64, pathOff: i32, pathLen: i32, outOff: i32, outCap: i32) -> i32 bytesWritten or -errno
            let h = unpackHandle args.[0]
            let outOff = int args.[3]
            let outCap = int args.[4]
            if not (memRangeOk memLen outOff outCap) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match memReadAscii mem memLen (int args.[1]) (int args.[2]) with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok path ->
                    match fsListDir host h path with
                    | Err e -> Ok (Some (int64 -(errnoToInt e)))
                    | Ok entries ->
                        let mutable s = ""
                        for i = 0 to entries.Length - 1 do
                            if i > 0 then s <- s + "\n"
                            s <- s + entries.[i].Name
                        let b = encodeAscii s
                        if b.Length > outCap then Ok (Some (int64 -(errnoToInt NoSpc)))
                        else
                            copyBytes b 0 mem outOff b.Length
                            Ok (Some (int64 b.Length))
        | "wasi:filesystem/types", "mkdir" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            match memReadAscii mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok path ->
                match fsMkdir host h path with
                | Ok () -> Ok (Some 0L)
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "unlink" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            match memReadAscii mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok path ->
                match fsUnlink host h path with
                | Ok () -> Ok (Some 0L)
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:filesystem/types", "close" when args.Length = 1 ->
            match closeHandle host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))

        // --- wasi:sockets/tcp ---
        | "wasi:sockets/tcp", "connect" when args.Length = 3 ->
            // (hostOff: i32, hostLen: i32, port: i32) -> i64 handle or -errno
            match memReadAscii mem memLen (int args.[0]) (int args.[1]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok targetHost ->
                match tcpConnect host targetHost (int args.[2]) with
                | Ok h -> Ok (Some (packHandle h))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:sockets/tcp", "send" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            match memReadBytes mem memLen (int args.[1]) (int args.[2]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok data ->
                match tcpSend host h data with
                | Ok n -> Ok (Some (int64 n))
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "wasi:sockets/tcp", "recv" when args.Length = 3 ->
            let h = unpackHandle args.[0]
            let outOff = int args.[1]
            let maxLen = int args.[2]
            if not (memRangeOk memLen outOff maxLen) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match tcpRecv host h maxLen with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok data ->
                    copyBytes data 0 mem outOff data.Length
                    Ok (Some (int64 data.Length))
        | "wasi:sockets/tcp", "close" when args.Length = 1 ->
            match closeHandle host (unpackHandle args.[0]) with
            | Ok () -> Ok (Some 0L)
            | Err e -> Ok (Some (int64 -(errnoToInt e)))

        // --- rbt:cap/fonts ---
        | "rbt:cap/fonts", "default" when args.Length = 0 ->
            match fontsDefault host with
            | Ok h -> Ok (Some (int64 h))
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "rbt:cap/fonts", "list" when args.Length = 2 ->
            let outOff = int args.[0]
            let outCap = int args.[1]
            if not (memRangeOk memLen outOff outCap) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match fontsList host with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok s ->
                    let b = encodeAscii s
                    if b.Length > outCap then Ok (Some (int64 -(errnoToInt NoSpc)))
                    else
                        copyBytes b 0 mem outOff b.Length
                        Ok (Some (int64 b.Length))
        | "rbt:cap/fonts", "match" when args.Length = 4 ->
            // (specOff, specLen, outOff, outCap) -> i32 bytesWritten or -errno
            let outOff = int args.[2]
            let outCap = int args.[3]
            if not (memRangeOk memLen outOff outCap) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match memReadAscii mem memLen (int args.[0]) (int args.[1]) with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok spec ->
                    match fontsMatch host spec with
                    | Err e -> Ok (Some (int64 -(errnoToInt e)))
                    | Ok s ->
                        let b = encodeAscii s
                        if b.Length > outCap then Ok (Some (int64 -(errnoToInt NoSpc)))
                        else
                            copyBytes b 0 mem outOff b.Length
                            Ok (Some (int64 b.Length))

        // --- rbt:cap/kv ---
        | "rbt:cap/kv", "get" when args.Length = 4 ->
            // (keyOff, keyLen, outOff, outCap) -> i32 bytesRead or -errno
            let outOff = int args.[2]
            let outCap = int args.[3]
            if not (memRangeOk memLen outOff outCap) then Ok (Some (int64 -(errnoToInt Fault)))
            else
                match memReadAscii mem memLen (int args.[0]) (int args.[1]) with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok key ->
                    match kvGet host key with
                    | Err e -> Ok (Some (int64 -(errnoToInt e)))
                    | Ok v ->
                        if v.Length > outCap then Ok (Some (int64 -(errnoToInt NoSpc)))
                        else
                            copyBytes v 0 mem outOff v.Length
                            Ok (Some (int64 v.Length))
        | "rbt:cap/kv", "set" when args.Length = 4 ->
            // (keyOff, keyLen, valOff, valLen) -> i32 0 or -errno
            match memReadAscii mem memLen (int args.[0]) (int args.[1]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok key ->
                match memReadBytes mem memLen (int args.[2]) (int args.[3]) with
                | Err e -> Ok (Some (int64 -(errnoToInt e)))
                | Ok value ->
                    match kvSet host key value with
                    | Ok () -> Ok (Some 0L)
                    | Err e -> Ok (Some (int64 -(errnoToInt e)))
        | "rbt:cap/kv", "delete" when args.Length = 2 ->
            match memReadAscii mem memLen (int args.[0]) (int args.[1]) with
            | Err e -> Ok (Some (int64 -(errnoToInt e)))
            | Ok key ->
                match kvDelete host key with
                | Ok () -> Ok (Some 0L)
                | Err e -> Ok (Some (int64 -(errnoToInt e)))

        | _ -> Err NoSys

let private stripInterfaceVersion (name: string) : string =
    let mutable atPos = -1
    let mutable i = 0
    while i < name.Length && atPos < 0 do
        if name.[i] = '@' then atPos <- i
        i <- i + 1
    if atPos < 0 then name else name.Substring(0, atPos)

/// Check whether a component-level import interface is explicitly granted on `host`.
let isGrantedComponentImport (host: Host) (importName: string) : bool =
    if host.Revoked then false
    else
        let iface = stripInterfaceVersion importName
        match iface with
        | "wasi:cli/stdout" -> host.Caps.Stdout.IsSome
        | "wasi:cli/stderr" -> host.Caps.Stderr.IsSome
        | "wasi:clocks/monotonic-clock" -> host.AllowMonotonicClock
        | "wasi:clocks/wall-clock" -> host.AllowWallClock
        | "wasi:random/random" -> host.AllowRandom
        | "wasi:filesystem/types" -> host.Caps.Fs.IsSome
        | "wasi:sockets/tcp" -> host.Caps.Net.IsSome
        | "wasi:io/poll" -> true
        | "wasi:io/streams" -> true
        | "rbt:cap/fonts" -> host.Caps.Fonts.IsSome
        | "rbt:cap/kv" -> host.Caps.Kv.IsSome
        | _ -> false

/// Check whether a core-module import is both known AND explicitly granted on `host`.
let isGrantedCoreImport (host: Host) (modName: string) (fieldName: string) : bool =
    if host.Revoked then false
    else
        let stripped = stripInterfaceVersion modName
        if not (isKnownImport stripped fieldName) then false
        else
            match stripped with
            | "wasi_snapshot_preview1" ->
                match fieldName with
                | "clock_time_get" -> host.AllowMonotonicClock || host.AllowWallClock
                | "random_get" -> host.AllowRandom
                | "fd_write" | "fd_read" | "fd_close" | "proc_exit" -> true
                | _ -> false
            | _ -> isGrantedComponentImport host stripped

// ============================================================================
// Pure-F# Wasm Stack-Machine Interpreter (no host recursion, multi-module)
// ============================================================================

type private CtrlFrame = {
    mutable IsLoop: bool
    mutable StartPos: int
    mutable EndPos: int
    mutable StackHeight: int
    mutable HasResult: bool
}

type private CallFrame = {
    mutable InstIdx: int
    mutable FuncIdx: int
    mutable IsBridge: bool
    mutable Body: byte[]
    mutable BodyLen: int
    mutable Pc: int
    mutable LocalBase: int
    mutable CtrlBase: int
    mutable CtrlDepth: int
    mutable StackBase: int
    mutable ResultCount: int
}

type private LinkedImportBinding =
    | BindHost of modName: string * fieldName: string
    | BindCoreFunc of instIdx: int * funcIdx: int * isBridge: bool
    | BindTypedBridge of bridgeIdx: int
    | BindResourceOp of op: ResourceOpKind * ownerId: int * resourceTypeId: int * dtor: GuestResourceDtor

type private LinkedWasmInst = {
    OwnerId: int
    Mod: WasmModule
    Mem: byte[]
    mutable MemLen: int
    Table: int[]
    Globals: int64[]
    BoundImports: LinkedImportBinding[]
}

type private ExecChunkState = {
    Stack: int64[]
    mutable Sp: int
    Locals: int64[]
    Ctrls: CtrlFrame[]
    Frames: CallFrame[]
    mutable CallDepth: int
    mutable Fuel: int
    mutable Steps: int
    EntryInstIdx: int
}

type private ExecOutcome =
    | ExecDone of result: WasmRunResult
    | ExecYieldBridge of bridgeIdx: int * args: int64[] * hasResult: bool * state: ExecChunkState
    | ExecYieldResourceDrop of ownerId: int * resourceTypeId: int * rep: int64 * dtorInstIdx: int * dtorFuncIdx: int * state: ExecChunkState
    | ExecTrap of errno: WasiErrno

type WasmInstance = private {
    Host: Host
    Mod: WasmModule
    Mem: byte[]
    mutable MemLen: int
    Table: int[]
    Globals: int64[]
    BoundImports: LinkedImportBinding[]
}

let private instantiateParsedModuleOwned
    (ownerId: int)
    (m: WasmModule)
    (bindings: LinkedImportBinding[])
    : WasiResult<LinkedWasmInst> =
    if bindings.Length <> m.Imports.Length then Err Inval
    else
        let memPages = if m.HasMemory then m.MinPages else 0
        let maxBytes = m.MaxPages * 65536
        let mem = Array.zeroCreate<byte> maxBytes
        let memLen = memPages * 65536
        let mutable dataErr = false
        for i = 0 to m.DataSegs.Length - 1 do
            let seg = m.DataSegs.[i]
            if not (memRangeOk memLen seg.Offset seg.Bytes.Length) then dataErr <- true
            else copyBytes seg.Bytes 0 mem seg.Offset seg.Bytes.Length
        if dataErr then Err Fault
        else
            let table = if m.HasTable then Array.create m.TableMin -1 else [||]
            let totalFuncs = m.Imports.Length + m.FuncTypeIdxs.Length
            let mutable elemErr = false
            for i = 0 to m.ElemSegs.Length - 1 do
                let seg = m.ElemSegs.[i]
                if not m.HasTable || seg.Offset < 0 || int64 seg.Offset + int64 seg.FuncIdxs.Length > int64 table.Length then
                    elemErr <- true
                else
                    for j = 0 to seg.FuncIdxs.Length - 1 do
                        let fi = seg.FuncIdxs.[j]
                        if fi < 0 || fi >= totalFuncs then elemErr <- true
                        else table.[seg.Offset + j] <- fi
            if elemErr then Err Inval
            else
                let globals = Array.zeroCreate<int64> m.GlobalInits.Length
                for i = 0 to m.GlobalInits.Length - 1 do globals.[i] <- m.GlobalInits.[i]
                Ok { OwnerId = ownerId; Mod = m; Mem = mem; MemLen = memLen; Table = table; Globals = globals; BoundImports = bindings }

let private instantiateParsedModule
    (m: WasmModule)
    (bindings: LinkedImportBinding[])
    : WasiResult<LinkedWasmInst> =
    instantiateParsedModuleOwned 0 m bindings

/// Instantiate a WebAssembly v1 (.wasm) binary module with fail-closed import
/// validation and bounded linear memory allocation (before running any code).
let instantiateModule
    (host: Host)
    (wasm: byte[])
    (maxPagesCap: int)
    : WasiResult<WasmInstance> =
    if host.Revoked then Err Perm
    else
        match parseWasmModule wasm (max 1 maxPagesCap) with
        | Err e -> Err e
        | Ok m ->
            // Fail-closed import check BEFORE running any code.
            let mutable linkErr : WasiErrno option = None
            let bindings = Array.zeroCreate<LinkedImportBinding> m.Imports.Length
            let mutable i = 0
            while i < m.Imports.Length && linkErr.IsNone do
                let imp = m.Imports.[i]
                let impType = m.Types.[imp.TypeIdx]
                if not (isGrantedCoreImport host imp.Module imp.Name) then
                    linkErr <- Some NoSys
                else
                    match hostImportCoreTypeOpt (stripInterfaceVersion imp.Module) imp.Name with
                    | Some ct when wasmTypesMatch impType ct ->
                        bindings.[i] <- BindHost (imp.Module, imp.Name)
                    | _ ->
                        linkErr <- Some Inval
                i <- i + 1
            match linkErr with
            | Some e -> Err e
            | None ->
                match instantiateParsedModule m bindings with
                | Err e -> Err e
                | Ok lwi ->
                    Ok { Host = host; Mod = lwi.Mod; Mem = lwi.Mem; MemLen = lwi.MemLen; Table = lwi.Table; Globals = lwi.Globals; BoundImports = lwi.BoundImports }

let instanceMemory (inst: WasmInstance) : byte[] = inst.Mem
let instanceMemorySize (inst: WasmInstance) : int = inst.MemLen

/// Shared zero-recursion multi-module Wasm execution loop.
/// Dispatches cross-module core calls and canon lift/lower bridges on one
/// bounded frame stack with a shared fuel budget and per-module memory/globals.
let private initExecChunkStateWithMode
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (entryInstIdx: int)
    (entryFunc: int)
    (entryArgs: int64[])
    (fuelLimit: int)
    (entryIsBridge: bool)
    (allowRevokedOwner: bool)
    : WasiResult<ExecChunkState> =
    if host.Revoked then Err Perm
    elif entryInstIdx < 0 || entryInstIdx >= wasmInsts.Length then Err NoEnt
    elif not allowRevokedOwner && not (isOwnerLive host wasmInsts.[entryInstIdx].OwnerId) then Err Perm
    else
        let entryInst = wasmInsts.[entryInstIdx]
        let entryMod = entryInst.Mod
        if entryFunc < entryMod.Imports.Length || entryFunc >= entryMod.Imports.Length + entryMod.FuncTypeIdxs.Length then
            Err NoEnt
        else
            let localIdx = entryFunc - entryMod.Imports.Length
            let body = entryMod.CodeBodies.[localIdx]
            let fType = entryMod.Types.[entryMod.FuncTypeIdxs.[localIdx]]
            if entryArgs.Length <> fType.Params.Length then Err Inval
            else
                let br = { Bytes = body; Pos = 0; Limit = body.Length }
                match rdLebU32 br with
                | Err e -> Err e
                | Ok declCntU ->
                    let mutable extraLocals = 0
                    let mutable lErr = false
                    let mutable di = 0u
                    while di < declCntU && not lErr do
                        match rdLebU32 br, rdU8 br with
                        | Ok cU, Ok _vt -> extraLocals <- extraLocals + int cU
                        | _ -> lErr <- true
                        di <- di + 1u
                    if lErr || fType.Params.Length + extraLocals > maxLocalsPerFunc then Err Inval
                    else
                        let stack = Array.zeroCreate<int64> maxStackDepth
                        let locals = Array.zeroCreate<int64> (maxCallDepth * maxLocalsPerFunc)
                        for i = 0 to entryArgs.Length - 1 do locals.[i] <- entryArgs.[i]
                        let ctrls = Array.zeroCreate<CtrlFrame> (maxCallDepth * maxControlDepth)
                        for i = 0 to ctrls.Length - 1 do
                            ctrls.[i] <- { IsLoop = false; StartPos = 0; EndPos = 0; StackHeight = 0; HasResult = false }
                        ctrls.[0].IsLoop <- false
                        ctrls.[0].StartPos <- br.Pos
                        ctrls.[0].EndPos <- body.Length
                        ctrls.[0].StackHeight <- 0
                        ctrls.[0].HasResult <- fType.Results.Length > 0
                        let frames : CallFrame[] = Array.zeroCreate<CallFrame> maxCallDepth
                        frames.[0] <- {
                            InstIdx = entryInstIdx
                            FuncIdx = entryFunc
                            IsBridge = entryIsBridge
                            Body = body
                            BodyLen = body.Length
                            Pc = br.Pos
                            LocalBase = 0
                            CtrlBase = 0
                            CtrlDepth = 1
                            StackBase = 0
                            ResultCount = fType.Results.Length
                        }
                        Ok { Stack = stack
                             Sp = 0
                             Locals = locals
                             Ctrls = ctrls
                             Frames = frames
                             CallDepth = 0
                             Fuel = max 1 fuelLimit
                             Steps = 0
                             EntryInstIdx = entryInstIdx }

let private initExecChunkState
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (entryInstIdx: int)
    (entryFunc: int)
    (entryArgs: int64[])
    (fuelLimit: int)
    (entryIsBridge: bool)
    : WasiResult<ExecChunkState> =
    initExecChunkStateWithMode host wasmInsts entryInstIdx entryFunc entryArgs fuelLimit entryIsBridge false

/// Shared zero-recursion multi-module Wasm execution loop.
/// When `allowBridgeYield` is true, calling a `BindTypedBridge` or a `canon resource.drop`
/// with a guest Wasm destructor yields control cleanly to the iterative outer trampoline.
let private execLinkedResumeWithMode
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (st: ExecChunkState)
    (allowBridgeYield: bool)
    (allowRevokedOwner: bool)
    : ExecOutcome =
    if host.Revoked then ExecTrap Perm
    elif st.EntryInstIdx < 0 || st.EntryInstIdx >= wasmInsts.Length then ExecTrap NoEnt
    elif not (isOwnerLive host wasmInsts.[st.EntryInstIdx].OwnerId) then ExecTrap Perm
    else
        let stack = st.Stack
        let mutable sp = st.Sp
        let locals = st.Locals
        let ctrls = st.Ctrls
        let frames = st.Frames
        let mutable callDepth = st.CallDepth
        let mutable fuel = st.Fuel
        let mutable steps = st.Steps
        let mutable halted = false
        let mutable yielded : ExecOutcome option = None
        let mutable trapErr : WasiErrno option = None
        let mutable retVal = 0L

        let setupFrame (depth: int) (instIdx: int) (funcIdx: int) (args: int64[]) (isBridge: bool) : WasiResult<CallFrame> =
            if instIdx < 0 || instIdx >= wasmInsts.Length then Err Inval
            elif not allowRevokedOwner && not (isOwnerLive host wasmInsts.[instIdx].OwnerId) then Err Perm
            else
                let cm = wasmInsts.[instIdx].Mod
                let localIdx = funcIdx - cm.Imports.Length
                if localIdx < 0 || localIdx >= cm.FuncTypeIdxs.Length then Err Inval
                else
                    let body = cm.CodeBodies.[localIdx]
                    let fType = cm.Types.[cm.FuncTypeIdxs.[localIdx]]
                    if args.Length <> fType.Params.Length then Err Inval
                    else
                        let br = { Bytes = body; Pos = 0; Limit = body.Length }
                        match rdLebU32 br with
                        | Err e -> Err e
                        | Ok declCntU ->
                            let mutable extraLocals = 0
                            let mutable lErr = false
                            let mutable di = 0u
                            while di < declCntU && not lErr do
                                match rdLebU32 br, rdU8 br with
                                | Ok cU, Ok _vt -> extraLocals <- extraLocals + int cU
                                | _ -> lErr <- true
                                di <- di + 1u
                            if lErr || fType.Params.Length + extraLocals > maxLocalsPerFunc then Err Inval
                            else
                                let lBase = depth * maxLocalsPerFunc
                                for i = 0 to fType.Params.Length + extraLocals - 1 do locals.[lBase + i] <- 0L
                                for i = 0 to args.Length - 1 do locals.[lBase + i] <- args.[i]
                                let cBase = depth * maxControlDepth
                                ctrls.[cBase].IsLoop <- false
                                ctrls.[cBase].StartPos <- br.Pos
                                ctrls.[cBase].EndPos <- body.Length
                                ctrls.[cBase].StackHeight <- sp
                                ctrls.[cBase].HasResult <- fType.Results.Length > 0
                                Ok { InstIdx = instIdx
                                     FuncIdx = funcIdx
                                     IsBridge = isBridge
                                     Body = body
                                     BodyLen = body.Length
                                     Pc = br.Pos
                                     LocalBase = lBase
                                     CtrlBase = cBase
                                     CtrlDepth = 1
                                     StackBase = sp
                                     ResultCount = fType.Results.Length }

        let push v =
            if sp >= maxStackDepth then trapErr <- Some Overflow
            else
                stack.[sp] <- v
                sp <- sp + 1

        let pop () =
            if sp <= 0 then
                trapErr <- Some Inval
                0L
            else
                sp <- sp - 1
                stack.[sp]

        let readUImm (fr: CallFrame) : uint32 =
            let rr = { Bytes = fr.Body; Pos = fr.Pc; Limit = fr.BodyLen }
            match rdLebU32 rr with
            | Ok v ->
                fr.Pc <- rr.Pos
                v
            | Err _ ->
                trapErr <- Some Inval
                0u

        let readI32Imm (fr: CallFrame) : int =
            let rr = { Bytes = fr.Body; Pos = fr.Pc; Limit = fr.BodyLen }
            match rdLebI32 rr with
            | Ok v ->
                fr.Pc <- rr.Pos
                v
            | Err _ ->
                trapErr <- Some Inval
                0

        let readI64Imm (fr: CallFrame) : int64 =
            let rr = { Bytes = fr.Body; Pos = fr.Pc; Limit = fr.BodyLen }
            match rdLebI64 rr with
            | Ok v ->
                fr.Pc <- rr.Pos
                v
            | Err _ ->
                trapErr <- Some Inval
                0L

        let readF32Imm (fr: CallFrame) : uint32 =
            if fr.BodyLen - fr.Pc < 4 then
                trapErr <- Some Inval
                0u
            else
                let v = readU32LE fr.Body fr.Pc
                fr.Pc <- fr.Pc + 4
                v

        let readF64Imm (fr: CallFrame) : uint64 =
            if fr.BodyLen - fr.Pc < 8 then
                trapErr <- Some Inval
                0UL
            else
                let v = readU64LE fr.Body fr.Pc
                fr.Pc <- fr.Pc + 8
                v

        let doBranch (fr: CallFrame) (relDepth: int) =
            let targetIdx = fr.CtrlDepth - 1 - relDepth
            if targetIdx < 0 then trapErr <- Some Inval
            else
                let cf = ctrls.[fr.CtrlBase + targetIdx]
                let carry = cf.HasResult && not cf.IsLoop
                let carryVal = if carry then pop () else 0L
                sp <- cf.StackHeight
                if carry then push carryVal
                if cf.IsLoop then
                    fr.CtrlDepth <- targetIdx + 1
                    fr.Pc <- cf.StartPos
                elif targetIdx = 0 then
                    let hasRet = fr.ResultCount > 0
                    let rv = if hasRet then carryVal else 0L
                    if callDepth = 0 then
                        retVal <- rv
                        halted <- true
                    else
                        sp <- fr.StackBase
                        if hasRet then push rv
                        callDepth <- callDepth - 1
                else
                    fr.CtrlDepth <- targetIdx
                    fr.Pc <- cf.EndPos

        let dispatchCallTarget (fr: CallFrame) (curInst: LinkedWasmInst) (m: WasmModule) (mem: byte[]) (target: int) : unit =
            if target < 0 then
                trapErr <- Some Inval
            elif target < m.Imports.Length then
                let imp = m.Imports.[target]
                let fType = m.Types.[imp.TypeIdx]
                let argc = fType.Params.Length
                let callArgs = Array.zeroCreate<int64> argc
                for k = argc - 1 downto 0 do callArgs.[k] <- pop ()
                if trapErr.IsNone then
                    match curInst.BoundImports.[target] with
                    | BindHost (hMod, hField) ->
                        let strippedMod = stripInterfaceVersion hMod
                        let dispImp = { Module = strippedMod; Name = hField; TypeIdx = imp.TypeIdx }
                        match dispatchImport host mem curInst.MemLen dispImp callArgs with
                        | Err e -> trapErr <- Some e
                        | Ok None -> halted <- true
                        | Ok (Some v) ->
                            if fType.Results.Length > 0 then push v
                    | BindCoreFunc (targetInstIdx, targetFuncIdx, isBridge) ->
                        let mutable cycleHit = false
                        if isBridge then
                            let mutable ci = 0
                            while ci <= callDepth && not cycleHit do
                                if frames.[ci].InstIdx = targetInstIdx && frames.[ci].FuncIdx = targetFuncIdx && frames.[ci].IsBridge then
                                    cycleHit <- true
                                ci <- ci + 1
                        if cycleHit then trapErr <- Some Loop
                        elif callDepth + 1 >= maxCallDepth then trapErr <- Some Overflow
                        else
                            match setupFrame (callDepth + 1) targetInstIdx targetFuncIdx callArgs isBridge with
                            | Err e -> trapErr <- Some e
                            | Ok nf ->
                                callDepth <- callDepth + 1
                                frames.[callDepth] <- nf
                    | BindTypedBridge bridgeIdx ->
                        if not allowBridgeYield then
                            trapErr <- Some Loop
                        else
                            st.Sp <- sp
                            st.CallDepth <- callDepth
                            st.Fuel <- fuel
                            st.Steps <- steps
                            yielded <- Some (ExecYieldBridge (bridgeIdx, callArgs, fType.Results.Length > 0, st))
                    | BindResourceOp (op, ownerId, resTypeId, dtor) ->
                        match op with
                        | ResOpNew ->
                            if callArgs.Length <> 1 then trapErr <- Some Inval
                            else
                                match guestResourceNew host ownerId resTypeId callArgs.[0] dtor with
                                | Ok h ->
                                    if fType.Results.Length > 0 then push (int64 h)
                                | Err e -> trapErr <- Some e
                        | ResOpRep ->
                            if callArgs.Length <> 1 then trapErr <- Some Inval
                            else
                                match guestResourceRep host ownerId resTypeId (int callArgs.[0]) with
                                | Ok rep ->
                                    if fType.Results.Length > 0 then push rep
                                | Err e -> trapErr <- Some e
                        | ResOpDrop ->
                            if callArgs.Length <> 1 then trapErr <- Some Inval
                            else
                                match guestResourceTake host ownerId resTypeId (int callArgs.[0]) with
                                | Err e -> trapErr <- Some e
                                | Ok (struct (rep, _dtorOwnerId, entryDtor)) ->
                                    match entryDtor with
                                    | ResDtorNone -> ()
                                    | ResDtorCallback fn ->
                                        match enqueueCallbackDtor host rep fn with
                                        | Err e -> trapErr <- Some e
                                        | Ok () ->
                                            match drainCallbackDtors host with
                                            | Ok () -> ()
                                            | Err e -> trapErr <- Some e
                                    | ResDtorWasm (di, df) ->
                                        if not allowBridgeYield then
                                            trapErr <- Some Loop
                                        else
                                            st.Sp <- sp
                                            st.CallDepth <- callDepth
                                            st.Fuel <- fuel
                                            st.Steps <- steps
                                            yielded <- Some (ExecYieldResourceDrop (ownerId, resTypeId, rep, di, df, st))
            elif target < m.Imports.Length + m.FuncTypeIdxs.Length then
                if callDepth + 1 >= maxCallDepth then trapErr <- Some Overflow
                else
                    let fType = m.Types.[m.FuncTypeIdxs.[target - m.Imports.Length]]
                    let argc = fType.Params.Length
                    let callArgs = Array.zeroCreate<int64> argc
                    for k = argc - 1 downto 0 do callArgs.[k] <- pop ()
                    if trapErr.IsNone then
                        match setupFrame (callDepth + 1) fr.InstIdx target callArgs false with
                        | Err e -> trapErr <- Some e
                        | Ok nf ->
                            callDepth <- callDepth + 1
                            frames.[callDepth] <- nf
            else trapErr <- Some Inval

        while not halted && yielded.IsNone && trapErr.IsNone && fuel > 0 do
            fuel <- fuel - 1
            steps <- steps + 1
            let fr = frames.[callDepth]
            let curInst = wasmInsts.[fr.InstIdx]
            let m = curInst.Mod
            let mem = curInst.Mem
            let globals = curInst.Globals
            if fr.Pc >= fr.BodyLen then
                trapErr <- Some Inval
            else
                let op = int fr.Body.[fr.Pc]
                fr.Pc <- fr.Pc + 1
                match op with
                | 0x00 -> trapErr <- Some Inval // unreachable
                | 0x01 -> () // nop
                | 0x02 | 0x03 -> // block / loop
                    if fr.Pc >= fr.BodyLen then trapErr <- Some Inval
                    else
                        let bt = int fr.Body.[fr.Pc]
                        fr.Pc <- fr.Pc + 1
                        if fr.CtrlDepth >= maxControlDepth then trapErr <- Some Overflow
                        else
                            match findMatchingElseOrEnd fr.Body fr.Pc fr.BodyLen false with
                            | Err e -> trapErr <- Some e
                            | Ok (struct (endPos, _)) ->
                                let cf = ctrls.[fr.CtrlBase + fr.CtrlDepth]
                                cf.IsLoop <- (op = 0x03)
                                cf.StartPos <- fr.Pc
                                cf.EndPos <- endPos
                                cf.StackHeight <- sp
                                cf.HasResult <- (bt <> 0x40)
                                fr.CtrlDepth <- fr.CtrlDepth + 1
                | 0x04 -> // if
                    if fr.Pc >= fr.BodyLen then trapErr <- Some Inval
                    else
                        let bt = int fr.Body.[fr.Pc]
                        fr.Pc <- fr.Pc + 1
                        let cond = pop ()
                        if trapErr.IsNone then
                            match findMatchingElseOrEnd fr.Body fr.Pc fr.BodyLen true with
                            | Err e -> trapErr <- Some e
                            | Ok (struct (midPos, hasElse)) ->
                                let endPos =
                                    if hasElse then
                                        match findMatchingElseOrEnd fr.Body midPos fr.BodyLen false with
                                        | Ok (struct (ep, _)) -> ep
                                        | Err _ -> -1
                                    else midPos
                                if endPos < 0 then trapErr <- Some Inval
                                elif fr.CtrlDepth >= maxControlDepth then trapErr <- Some Overflow
                                else
                                    let cf = ctrls.[fr.CtrlBase + fr.CtrlDepth]
                                    cf.IsLoop <- false
                                    cf.StartPos <- fr.Pc
                                    cf.EndPos <- endPos
                                    cf.StackHeight <- sp
                                    cf.HasResult <- (bt <> 0x40)
                                    fr.CtrlDepth <- fr.CtrlDepth + 1
                                    if cond = 0L then
                                        if hasElse then fr.Pc <- midPos
                                        else
                                            fr.CtrlDepth <- fr.CtrlDepth - 1
                                            fr.Pc <- endPos
                | 0x05 -> // else (reached at end of taken if branch -> jump to end)
                    if fr.CtrlDepth <= 1 then trapErr <- Some Inval
                    else
                        let cf = ctrls.[fr.CtrlBase + fr.CtrlDepth - 1]
                        fr.CtrlDepth <- fr.CtrlDepth - 1
                        fr.Pc <- cf.EndPos
                | 0x0B -> // end
                    if fr.CtrlDepth <= 0 then trapErr <- Some Inval
                    elif fr.CtrlDepth = 1 then
                        let hasRet = fr.ResultCount > 0
                        let rv = if hasRet then pop () else 0L
                        if trapErr.IsNone then
                            if callDepth = 0 then
                                retVal <- rv
                                halted <- true
                            else
                                sp <- fr.StackBase
                                if hasRet then push rv
                                callDepth <- callDepth - 1
                    else
                        fr.CtrlDepth <- fr.CtrlDepth - 1
                | 0x0C -> // br
                    let depth = int (readUImm fr)
                    if trapErr.IsNone then doBranch fr depth
                | 0x0D -> // br_if
                    let depth = int (readUImm fr)
                    let cond = pop ()
                    if trapErr.IsNone && cond <> 0L then doBranch fr depth
                | 0x0F -> // return
                    let hasRet = fr.ResultCount > 0
                    let rv = if hasRet then pop () else 0L
                    if trapErr.IsNone then
                        if callDepth = 0 then
                            retVal <- rv
                            halted <- true
                        else
                            sp <- fr.StackBase
                            if hasRet then push rv
                            callDepth <- callDepth - 1
                | 0x10 -> // call
                    let targetU = readUImm fr
                    if trapErr.IsNone then
                        if int64 targetU >= int64 (m.Imports.Length + m.FuncTypeIdxs.Length) then
                            trapErr <- Some Inval
                        else
                            dispatchCallTarget fr curInst m mem (int targetU)
                | 0x11 -> // call_indirect (typeIdx, tableIdx)
                    let typeIdxU = readUImm fr
                    let tableIdxU = readUImm fr
                    if trapErr.IsNone then
                        if tableIdxU <> 0u || not m.HasTable || int64 typeIdxU >= int64 m.Types.Length then
                            trapErr <- Some Inval
                        else
                            let elemIdxU = uint32 (pop ())
                            if trapErr.IsNone then
                                if int64 elemIdxU >= int64 curInst.Table.Length then
                                    trapErr <- Some Fault
                                else
                                    let target = curInst.Table.[int elemIdxU]
                                    if target < 0 || target >= m.Imports.Length + m.FuncTypeIdxs.Length then
                                        trapErr <- Some Inval
                                    else
                                        let expectedType = m.Types.[int typeIdxU]
                                        let actualTypeIdx =
                                            if target < m.Imports.Length then m.Imports.[target].TypeIdx
                                            else m.FuncTypeIdxs.[target - m.Imports.Length]
                                        let actualType = m.Types.[actualTypeIdx]
                                        if not (wasmTypesMatch expectedType actualType) then
                                            trapErr <- Some Inval
                                        else
                                            dispatchCallTarget fr curInst m mem target
                | 0x1A -> pop () |> ignore // drop
                | 0x1B -> // select
                    let c = pop ()
                    let v2 = pop ()
                    let v1 = pop ()
                    if trapErr.IsNone then push (if c <> 0L then v1 else v2)
                | 0x20 -> // local.get
                    let idx = int (readUImm fr)
                    if idx < 0 || idx >= maxLocalsPerFunc then trapErr <- Some Inval
                    else push locals.[fr.LocalBase + idx]
                | 0x21 -> // local.set
                    let idx = int (readUImm fr)
                    let v = pop ()
                    if idx < 0 || idx >= maxLocalsPerFunc then trapErr <- Some Inval
                    elif trapErr.IsNone then locals.[fr.LocalBase + idx] <- v
                | 0x22 -> // local.tee
                    let idx = int (readUImm fr)
                    if sp <= 0 || idx < 0 || idx >= maxLocalsPerFunc then trapErr <- Some Inval
                    else locals.[fr.LocalBase + idx] <- stack.[sp - 1]
                | 0x23 -> // global.get
                    let idx = int (readUImm fr)
                    if idx < 0 || idx >= globals.Length then trapErr <- Some Inval
                    else push globals.[idx]
                | 0x24 -> // global.set
                    let idx = int (readUImm fr)
                    let v = pop ()
                    if idx < 0 || idx >= globals.Length || idx >= m.GlobalMuts.Length || m.GlobalMuts.[idx] <> 1uy then trapErr <- Some Inval
                    elif trapErr.IsNone then globals.[idx] <- v
                | 0x28 | 0x29 | 0x2A | 0x2B | 0x2C | 0x2D | 0x2E | 0x2F -> // loads
                    let _align = readUImm fr
                    let memOff = int (readUImm fr)
                    let baseOff = int (uint32 (pop ()))
                    let width =
                        if op = 0x28 || op = 0x2A then 4
                        elif op = 0x29 || op = 0x2B then 8
                        elif op = 0x2C || op = 0x2D then 1
                        else 2
                    if trapErr.IsNone then
                        let at = int64 (uint32 baseOff) + int64 (uint32 memOff)
                        if at < 0L || at + int64 width > int64 curInst.MemLen then trapErr <- Some Fault
                        else
                            let p = int at
                            let v =
                                match op with
                                | 0x28 -> int64 (readI32LE mem p)
                                | 0x29 | 0x2B -> readI64LE mem p
                                | 0x2A -> int64 (readU32LE mem p)
                                | 0x2C -> (int64 mem.[p] <<< 56) >>> 56
                                | 0x2D -> int64 mem.[p]
                                | 0x2E -> (int64 (readU16LE mem p) <<< 48) >>> 48
                                | _ -> int64 (readU16LE mem p)
                            push v
                | 0x36 | 0x37 | 0x38 | 0x39 | 0x3A | 0x3B -> // stores
                    let _align = readUImm fr
                    let memOff = int (readUImm fr)
                    let v = pop ()
                    let baseOff = int (uint32 (pop ()))
                    let width =
                        if op = 0x36 || op = 0x38 then 4
                        elif op = 0x37 || op = 0x39 then 8
                        elif op = 0x3A then 1
                        else 2
                    if trapErr.IsNone then
                        let at = int64 (uint32 baseOff) + int64 (uint32 memOff)
                        if at < 0L || at + int64 width > int64 curInst.MemLen then trapErr <- Some Fault
                        else
                            let p = int at
                            match op with
                            | 0x36 -> writeI32LE mem p (int v)
                            | 0x37 | 0x39 -> writeI64LE mem p v
                            | 0x38 -> writeU32LE mem p (uint32 v)
                            | 0x3A -> mem.[p] <- byte (v &&& 0xFFL)
                            | _ ->
                                mem.[p] <- byte (v &&& 0xFFL)
                                mem.[p + 1] <- byte ((v >>> 8) &&& 0xFFL)
                | 0x3F -> // memory.size
                    let _z = readUImm fr
                    push (int64 (curInst.MemLen >>> 16))
                | 0x40 -> // memory.grow
                    let _z = readUImm fr
                    let delta = int (pop ())
                    let curPages = curInst.MemLen >>> 16
                    if delta < 0 || curPages + delta > m.MaxPages then push -1L
                    else
                        curInst.MemLen <- (curPages + delta) * 65536
                        push (int64 curPages)
                | 0x41 -> // i32.const
                    let v = readI32Imm fr
                    if trapErr.IsNone then push (int64 v)
                | 0x42 -> // i64.const
                    let v = readI64Imm fr
                    if trapErr.IsNone then push v
                | 0x43 -> // f32.const (raw IEEE-754 bits, zero-extended in int64)
                    let v = readF32Imm fr
                    if trapErr.IsNone then push (int64 v)
                | 0x44 -> // f64.const (raw IEEE-754 bits)
                    let v = readF64Imm fr
                    if trapErr.IsNone then push (int64 v)
                | 0x45 -> // i32.eqz
                    let v = int (pop ())
                    if trapErr.IsNone then push (if v = 0 then 1L else 0L)
                | 0x46 | 0x47 | 0x48 | 0x49 | 0x4A | 0x4B | 0x4C | 0x4D | 0x4E | 0x4F ->
                    let b = int (pop ())
                    let a = int (pop ())
                    if trapErr.IsNone then
                        let r =
                            match op with
                            | 0x46 -> a = b
                            | 0x47 -> a <> b
                            | 0x48 -> a < b
                            | 0x49 -> uint32 a < uint32 b
                            | 0x4A -> a > b
                            | 0x4B -> uint32 a > uint32 b
                            | 0x4C -> a <= b
                            | 0x4D -> uint32 a <= uint32 b
                            | 0x4E -> a >= b
                            | _ -> uint32 a >= uint32 b
                        push (if r then 1L else 0L)
                | 0x51 | 0x52 -> // i64.eq / i64.ne
                    let b = pop ()
                    let a = pop ()
                    if trapErr.IsNone then
                        push (if (if op = 0x51 then a = b else a <> b) then 1L else 0L)
                | 0x5B | 0x5C | 0x5D | 0x5E | 0x5F | 0x60 -> // f32 comparisons (pure integer IEEE-754)
                    let b = uint32 (pop ())
                    let a = uint32 (pop ())
                    if trapErr.IsNone then
                        let r =
                            if isF32NaN a || isF32NaN b then op = 0x5C
                            else
                                let ka = f32OrderKey a
                                let kb = f32OrderKey b
                                match op with
                                | 0x5B -> ka = kb
                                | 0x5C -> ka <> kb
                                | 0x5D -> ka < kb
                                | 0x5E -> ka > kb
                                | 0x5F -> ka <= kb
                                | _ -> ka >= kb
                        push (if r then 1L else 0L)
                | 0x61 | 0x62 | 0x63 | 0x64 | 0x65 | 0x66 -> // f64 comparisons (pure integer IEEE-754)
                    let b = uint64 (pop ())
                    let a = uint64 (pop ())
                    if trapErr.IsNone then
                        let r =
                            if isF64NaN a || isF64NaN b then op = 0x62
                            else
                                let ka = f64OrderKey a
                                let kb = f64OrderKey b
                                match op with
                                | 0x61 -> ka = kb
                                | 0x62 -> ka <> kb
                                | 0x63 -> ka < kb
                                | 0x64 -> ka > kb
                                | 0x65 -> ka <= kb
                                | _ -> ka >= kb
                        push (if r then 1L else 0L)
                | 0x6A | 0x6B | 0x6C | 0x6D | 0x6E | 0x6F | 0x70
                | 0x71 | 0x72 | 0x73 | 0x74 | 0x75 | 0x76 | 0x77 | 0x78 ->
                    let b = int (pop ())
                    let a = int (pop ())
                    if trapErr.IsNone then
                        if (op = 0x6D || op = 0x6E || op = 0x6F || op = 0x70) && b = 0 then
                            trapErr <- Some Inval
                        elif op = 0x6D && a = -2147483648 && b = -1 then
                            trapErr <- Some Overflow
                        else
                            let res =
                                match op with
                                | 0x6A -> a + b
                                | 0x6B -> a - b
                                | 0x6C -> a * b
                                | 0x6D -> a / b
                                | 0x6E -> int (uint32 a / uint32 b)
                                | 0x6F -> a % b
                                | 0x70 -> int (uint32 a % uint32 b)
                                | 0x71 -> a &&& b
                                | 0x72 -> a ||| b
                                | 0x73 -> a ^^^ b
                                | 0x74 -> a <<< (b &&& 31)
                                | 0x75 -> a >>> (b &&& 31)
                                | 0x76 -> int (uint32 a >>> (b &&& 31))
                                | 0x77 -> (a <<< (b &&& 31)) ||| int (uint32 a >>> (-b &&& 31))
                                | _ -> int (uint32 a >>> (b &&& 31)) ||| (a <<< (-b &&& 31))
                            push (int64 res)
                | 0x7C | 0x7D | 0x83 | 0x84 | 0x85 | 0x86 | 0x88 -> // i64 binops
                    let b = pop ()
                    let a = pop ()
                    if trapErr.IsNone then
                        let res =
                            match op with
                            | 0x7C -> a + b
                            | 0x7D -> a - b
                            | 0x83 -> a &&& b
                            | 0x84 -> a ||| b
                            | 0x85 -> a ^^^ b
                            | 0x86 -> a <<< (int b &&& 63)
                            | _ -> int64 ((uint64 a) >>> (int b &&& 63))
                        push res
                | 0x8B -> // f32.abs (bit-exact sign clear, pure integer)
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (uint32 v &&& 0x7FFFFFFFu))
                | 0x8C -> // f32.neg (bit-exact sign flip, pure integer)
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (uint32 v ^^^ 0x80000000u))
                | 0x98 -> // f32.copysign (bit-exact sign copy from z2 to z1, pure integer)
                    let b = pop ()
                    let a = pop ()
                    if trapErr.IsNone then
                        push (int64 ((uint32 a &&& 0x7FFFFFFFu) ||| (uint32 b &&& 0x80000000u)))
                | 0x99 -> // f64.abs (bit-exact sign clear, pure integer)
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (uint64 v &&& 0x7FFFFFFFFFFFFFFFUL))
                | 0x9A -> // f64.neg (bit-exact sign flip, pure integer)
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (uint64 v ^^^ 0x8000000000000000UL))
                | 0xA6 -> // f64.copysign (bit-exact sign copy from z2 to z1, pure integer)
                    let b = pop ()
                    let a = pop ()
                    if trapErr.IsNone then
                        push (int64 ((uint64 a &&& 0x7FFFFFFFFFFFFFFFUL) ||| (uint64 b &&& 0x8000000000000000UL)))
                | 0xA7 -> // i32.wrap_i64
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (int v))
                | 0xAC -> // i64.extend_i32_s
                    let v = int (pop ())
                    if trapErr.IsNone then push (int64 v)
                | 0xAD -> // i64.extend_i32_u
                    let v = uint32 (int (pop ()))
                    if trapErr.IsNone then push (int64 v)
                | 0xBC -> // i32.reinterpret_f32
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (int (uint32 v)))
                | 0xBD -> // i64.reinterpret_f64
                    let v = pop ()
                    if trapErr.IsNone then push v
                | 0xBE -> // f32.reinterpret_i32
                    let v = pop ()
                    if trapErr.IsNone then push (int64 (uint32 (int v)))
                | 0xBF -> // f64.reinterpret_i64
                    let v = pop ()
                    if trapErr.IsNone then push v
                | 0xFC -> // bulk memory prefix (memory.copy / memory.fill)
                    let subOp = readUImm fr
                    if trapErr.IsNone then
                        match subOp with
                        | 10u -> // memory.copy (0xFC 0x0A 0x00 0x00)
                            if fr.BodyLen - fr.Pc < 2 then
                                trapErr <- Some Inval
                            else
                                let dstMem = fr.Body.[fr.Pc]
                                let srcMem = fr.Body.[fr.Pc + 1]
                                fr.Pc <- fr.Pc + 2
                                if dstMem <> 0uy || srcMem <> 0uy then
                                    trapErr <- Some Inval
                                else
                                    let n = int64 (uint32 (pop ()))
                                    let src = int64 (uint32 (pop ()))
                                    let dst = int64 (uint32 (pop ()))
                                    if trapErr.IsNone then
                                        if not m.HasMemory then
                                            trapErr <- Some Inval
                                        elif src + n > int64 curInst.MemLen || dst + n > int64 curInst.MemLen then
                                            trapErr <- Some Fault
                                        elif n > 0L && dst <> src then
                                            let d = int dst
                                            let s = int src
                                            let len = int n
                                            if d < s then
                                                let mutable i = 0
                                                while i < len do
                                                    mem.[d + i] <- mem.[s + i]
                                                    i <- i + 1
                                            else
                                                let mutable i = len - 1
                                                while i >= 0 do
                                                    mem.[d + i] <- mem.[s + i]
                                                    i <- i - 1
                        | 11u -> // memory.fill (0xFC 0x0B 0x00)
                            if fr.BodyLen - fr.Pc < 1 then
                                trapErr <- Some Inval
                            else
                                let dstMem = fr.Body.[fr.Pc]
                                fr.Pc <- fr.Pc + 1
                                if dstMem <> 0uy then
                                    trapErr <- Some Inval
                                else
                                    let n = int64 (uint32 (pop ()))
                                    let fillVal = byte (int (pop ()) &&& 0xFF)
                                    let dst = int64 (uint32 (pop ()))
                                    if trapErr.IsNone then
                                        if not m.HasMemory then
                                            trapErr <- Some Inval
                                        elif dst + n > int64 curInst.MemLen then
                                            trapErr <- Some Fault
                                        elif n > 0L then
                                            let d = int dst
                                            let len = int n
                                            let mutable i = 0
                                            while i < len do
                                                mem.[d + i] <- fillVal
                                                i <- i + 1
                        | _ -> trapErr <- Some NoSys
                | _ -> trapErr <- Some NoSys

        st.Sp <- sp
        st.CallDepth <- callDepth
        st.Fuel <- fuel
        st.Steps <- steps
        match yielded with
        | Some y -> y
        | None ->
            match trapErr with
            | Some e -> ExecTrap e
            | None when not halted -> ExecTrap NoSpc // out of fuel
            | None ->
                let entryInst = wasmInsts.[st.EntryInstIdx]
                ExecDone { ReturnValue = retVal
                           Memory = entryInst.Mem
                           MemorySize = entryInst.MemLen
                           StepsUsed = steps
                           ExitCode = host.ExitCode }

let private execLinkedResume
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (st: ExecChunkState)
    (allowBridgeYield: bool)
    : ExecOutcome =
    execLinkedResumeWithMode host wasmInsts st allowBridgeYield false

/// Execute a core Wasm entry point on a single bounded frame stack with no
/// typed bridge yielding (strictly non-recursive; safe for cabi_realloc and post-return).
let private execLinkedEntry
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (entryInstIdx: int)
    (entryFunc: int)
    (entryArgs: int64[])
    (fuelLimit: int)
    (entryIsBridge: bool)
    : WasiResult<WasmRunResult> =
    match initExecChunkState host wasmInsts entryInstIdx entryFunc entryArgs fuelLimit entryIsBridge with
    | Err e -> Err e
    | Ok st ->
        match execLinkedResume host wasmInsts st false with
        | ExecDone r -> Ok r
        | ExecTrap e -> Err e
        | ExecYieldBridge _ | ExecYieldResourceDrop _ -> Err Loop

/// Call an exported function on an already-instantiated WasmInstance.
/// Zero host recursion, strict fuel metering, bounded stack/frames/memory.
let callInstanceFunc
    (inst: WasmInstance)
    (entryExport: string)
    (entryArgs: int64[])
    (fuelLimit: int)
    : WasiResult<WasmRunResult> =
    if inst.Host.Revoked then Err Perm
    else
        let m = inst.Mod
        let mutable entryFunc = -1
        for i = 0 to m.Exports.Length - 1 do
            let ex = m.Exports.[i]
            if ex.Kind = 0x00uy && ex.Name = entryExport then entryFunc <- ex.Index
        if entryFunc < m.Imports.Length || entryFunc >= m.Imports.Length + m.FuncTypeIdxs.Length then
            Err NoEnt
        elif inst.BoundImports.Length <> m.Imports.Length then
            Err Inval
        else
            let lwi : LinkedWasmInst =
                { OwnerId = 0; Mod = m; Mem = inst.Mem; MemLen = inst.MemLen; Table = inst.Table; Globals = inst.Globals; BoundImports = inst.BoundImports }
            let res = execLinkedEntry inst.Host [| lwi |] 0 entryFunc entryArgs fuelLimit false
            inst.MemLen <- lwi.MemLen
            res

/// Execute an exported function of a real WebAssembly v1 (.wasm) binary module
/// under strict capability isolation, fuel metering, and bounds checks.
let runModule
    (host: Host)
    (wasm: byte[])
    (entryExport: string)
    (entryArgs: int64[])
    (fuelLimit: int)
    (maxPagesCap: int)
    : WasiResult<WasmRunResult> =
    match instantiateModule host wasm maxPagesCap with
    | Err e -> Err e
    | Ok inst -> callInstanceFunc inst entryExport entryArgs fuelLimit

// ============================================================================
// Canonical ABI Memory Adapter
// (cabi_realloc, retptr multi-value lowering, strict UTF-8, list/option/result)
//
// Zero host recursion. All pointer arithmetic uses overflow-free int64 checks.
// ============================================================================

let private isPow2Align (a: int) : bool =
    a = 1 || a = 2 || a = 4 || a = 8 || a = 16

let private cabiAlignUp (n: int64) (a: int) : int64 =
    let mask = int64 (a - 1)
    (n + mask) &&& (~~~mask)

/// Validate a guest linear-memory offset returned by cabi_realloc or passed in.
let cabiAllocValidatePtr (memLen: int) (off: int) (align: int) (size: int) : WasiResult<int> =
    if not (isPow2Align align) || off < 0 || size < 0 then Err Inval
    elif size > 0 && (off % align) <> 0 then Err Inval
    elif not (memRangeOk memLen off size) then Err Fault
    else Ok off

type CabiBumpAllocator = {
    Base: int
    Limit: int
    mutable Cursor: int
}

/// Create an explicit bounded bump allocator inside guest linear memory.
let createCabiBump (baseOff: int) (size: int) (memLen: int) : WasiResult<CabiBumpAllocator> =
    if not (memRangeOk memLen baseOff size) then Err Fault
    else Ok { Base = baseOff; Limit = baseOff + size; Cursor = baseOff }

/// Bounded bump-adapter implementing canonical ABI cabi_realloc semantics
/// with overflow-free int64 arithmetic.
let cabiBumpRealloc
    (alloc: CabiBumpAllocator)
    (mem: byte[])
    (memLen: int)
    (oldOff: int)
    (oldSize: int)
    (align: int)
    (newSize: int)
    : WasiResult<int> =
    if not (isPow2Align align) || oldOff < 0 || oldSize < 0 || newSize < 0 then Err Inval
    elif oldSize > 0 && not (memRangeOk memLen oldOff oldSize) then Err Fault
    elif newSize = 0 then
        if align <= memLen then Ok align else Ok 0
    else
        let aligned = cabiAlignUp (int64 alloc.Cursor) align
        let nextEnd = aligned + int64 newSize
        if aligned < int64 alloc.Base || nextEnd > int64 alloc.Limit || nextEnd > int64 memLen then
            Err NoSpc
        else
            let dst = int aligned
            if oldSize > 0 then
                let copyLen = min oldSize newSize
                copyBytes mem oldOff mem dst copyLen
            alloc.Cursor <- int nextEnd
            Ok dst

type CabiAlloc = {
    Realloc: byte[] -> int -> int -> int -> int -> int -> WasiResult<int>
    MemLen: int -> int
}

/// Wrap an explicit bounded bump allocator as a CabiAlloc.
let cabiAllocOfBump (alloc: CabiBumpAllocator) : CabiAlloc =
    { Realloc = fun mem memLen oldPtr oldSize align newSize ->
        cabiBumpRealloc alloc mem memLen oldPtr oldSize align newSize
      MemLen = fun fallback -> fallback }

/// Wrap a guest-exported `cabi_realloc(i32, i32, i32, i32) -> i32` function on
/// an instantiated core Wasm module as a CabiAlloc (bounded fuel, strict bounds).
let cabiAllocOfInstance (inst: WasmInstance) (reallocExport: string) (fuelLimit: int) : CabiAlloc =
    { Realloc = fun _mem _memLen oldPtr oldSize align newSize ->
        if not (isPow2Align align) || oldPtr < 0 || oldSize < 0 || newSize < 0 then Err Inval
        elif oldSize > 0 && not (memRangeOk inst.MemLen oldPtr oldSize) then Err Fault
        else
            let args = [| int64 oldPtr; int64 oldSize; int64 align; int64 newSize |]
            match callInstanceFunc inst reallocExport args fuelLimit with
            | Err e -> Err e
            | Ok res ->
                let ptr = int (uint32 res.ReturnValue)
                if newSize = 0 then
                    if ptr < 0 || ptr > inst.MemLen then Err Fault else Ok ptr
                else
                    cabiAllocValidatePtr inst.MemLen ptr align newSize
      MemLen = fun _ -> inst.MemLen }

/// Strict Unicode scalar check per Canonical ABI spec:
/// accepts U+0000..U+D7FF and U+E000..U+10FFFF; rejects surrogates and > U+10FFFF.
let isValidUnicodeScalar (cp: uint32) : bool =
    cp <= 0xD7FFu || (cp >= 0xE000u && cp <= 0x10FFFFu)

type CabiField = {
    Name: string
    Ty: CabiType
}

and CabiCase = {
    Name: string
    Payload: CabiType option
}

and CabiType =
    | CabiBool
    | CabiU8
    | CabiS8
    | CabiU16
    | CabiS16
    | CabiU32
    | CabiS32
    | CabiU64
    | CabiS64
    | CabiF32
    | CabiF64
    | CabiChar
    | CabiString
    | CabiOwn of resourceTypeId: int
    | CabiBorrow of resourceTypeId: int
    | CabiList of elem: CabiType
    | CabiOption of inner: CabiType
    | CabiResult of okType: CabiType option * errType: CabiType option
    | CabiTuple of elems: CabiType[]
    | CabiRecord of fields: CabiField[]
    | CabiVariant of cases: CabiCase[]
    | CabiEnum of labels: string[]
    | CabiFlags of labels: string[]

type CabiFieldVal = {
    Name: string
    Value: CabiVal
}

and CabiVal =
    | CValBool of bool
    | CValU8 of byte
    | CValS8 of int
    | CValU16 of int
    | CValS16 of int
    | CValU32 of uint32
    | CValS32 of int
    | CValU64 of uint64
    | CValS64 of int64
    | CValF32 of uint32
    | CValF64 of uint64
    | CValChar of uint32
    | CValString of string
    | CValOwn of handle: int
    | CValBorrow of handle: int
    | CValList of CabiVal[]
    | CValOption of CabiVal option
    | CValResultOk of CabiVal option
    | CValResultErr of CabiVal option
    | CValTuple of CabiVal[]
    | CValRecord of fields: CabiFieldVal[]
    | CValVariant of caseIdx: int * payload: CabiVal option
    | CValEnum of caseIdx: int
    | CValFlags of bits: uint64

/// Deterministic IEEE-754 `f32` NaN canonicalization per Component Model Canonical ABI:
/// any NaN bit pattern normalizes to canonical quiet NaN `0x7FC00000u`.
/// All non-NaN bit patterns (including `-0.0`, `+0.0`, `+-inf`, subnormals) are preserved bit-exact.
let canonicalizeF32Bits (bits: uint32) : uint32 =
    if isF32NaN bits then 0x7FC00000u
    else bits

/// Deterministic IEEE-754 `f64` NaN canonicalization per Component Model Canonical ABI:
/// any NaN bit pattern normalizes to canonical quiet NaN `0x7FF8000000000000UL`.
/// All non-NaN bit patterns (including `-0.0`, `+0.0`, `+-inf`, subnormals) are preserved bit-exact.
let canonicalizeF64Bits (bits: uint64) : uint64 =
    if isF64NaN bits then 0x7FF8000000000000UL
    else bits

let private cabiDiscWidth (numCases: int) : int =
    if numCases <= 256 then 1
    elif numCases <= 65536 then 2
    else 4

let private cabiFlagsLayout (numFlags: int) : WasiResult<struct (int * int)> =
    if numFlags <= 0 || numFlags > maxCabiFlags then Err Inval
    elif numFlags <= 8 then Ok (struct (1, 1))
    elif numFlags <= 16 then Ok (struct (2, 2))
    elif numFlags <= 32 then Ok (struct (4, 4))
    else Ok (struct (4, 8))

let private cabiFlagsMask (numFlags: int) : uint64 =
    if numFlags >= 64 then 0xFFFFFFFFFFFFFFFFUL
    else (1UL <<< numFlags) - 1UL

let private cabiReadDisc (mem: byte[]) (memLen: int) (at: int) (discW: int) : WasiResult<uint64> =
    if not (memRangeOk memLen at discW) then Err Fault
    elif (at % discW) <> 0 then Err Inval
    elif discW = 1 then Ok (uint64 mem.[at])
    elif discW = 2 then Ok (uint64 (readU16LE mem at))
    elif discW = 4 then Ok (uint64 (readU32LE mem at))
    else Err Inval

let private cabiWriteDisc (mem: byte[]) (memLen: int) (at: int) (discW: int) (tag: uint32) : WasiResult<unit> =
    if not (memRangeOk memLen at discW) then Err Fault
    elif (at % discW) <> 0 then Err Inval
    elif discW = 1 then
        if tag > 0xFFu then Err Inval
        else
            mem.[at] <- byte tag
            Ok ()
    elif discW = 2 then
        if tag > 0xFFFFu then Err Inval
        else
            mem.[at] <- byte (tag &&& 0xFFu)
            mem.[at + 1] <- byte ((tag >>> 8) &&& 0xFFu)
            Ok ()
    elif discW = 4 then
        writeU32LE mem at tag
        Ok ()
    else Err Inval

type private LayoutWork =
    | LWorkType of ty: CabiType * depth: int
    | LWorkOption
    | LWorkResult of hasOk: bool * hasErr: bool
    | LWorkTupleStep of elems: CabiType[] * idx: int * curOff: int64 * maxA: int * depth: int
    | LWorkRecordStep of fields: CabiField[] * idx: int * curOff: int64 * maxA: int * depth: int
    | LWorkVariantStep of cases: CabiCase[] * idx: int * maxPA: int * maxPSz: int64 * depth: int

/// Compute canonical ABI (align, byteSize) iteratively (zero host recursion,
/// bounded nesting depth maxCabiDepth, overflow-free int64 checks).
/// Covers primitives, char, string, list, option, result, tuple, record, variant, enum, flags.
let cabiLayout (ty: CabiType) : WasiResult<struct (int * int)> =
    let maxW = maxCabiDepth * 4 + 16
    let work = Array.zeroCreate<LayoutWork> maxW
    let alignStack = Array.zeroCreate<int> maxW
    let sizeStack = Array.zeroCreate<int64> maxW
    let mutable wp = 0
    let mutable vp = 0
    let mutable err : WasiErrno option = None
    work.[wp] <- LWorkType (ty, 0)
    wp <- wp + 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        match work.[wp] with
        | LWorkType (t, d) ->
            if d > maxCabiDepth then err <- Some Inval
            else
                match t with
                | CabiBool | CabiU8 | CabiS8 ->
                    alignStack.[vp] <- 1; sizeStack.[vp] <- 1L; vp <- vp + 1
                | CabiU16 | CabiS16 ->
                    alignStack.[vp] <- 2; sizeStack.[vp] <- 2L; vp <- vp + 1
                | CabiU32 | CabiS32 | CabiF32 | CabiChar | CabiOwn _ | CabiBorrow _ ->
                    alignStack.[vp] <- 4; sizeStack.[vp] <- 4L; vp <- vp + 1
                | CabiU64 | CabiS64 | CabiF64 ->
                    alignStack.[vp] <- 8; sizeStack.[vp] <- 8L; vp <- vp + 1
                | CabiString | CabiList _ ->
                    alignStack.[vp] <- 4; sizeStack.[vp] <- 8L; vp <- vp + 1
                | CabiOption inner ->
                    if wp + 2 > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkOption; wp <- wp + 1
                        work.[wp] <- LWorkType (inner, d + 1); wp <- wp + 1
                | CabiResult (okT, errT) ->
                    let need = 1 + (if okT.IsSome then 1 else 0) + (if errT.IsSome then 1 else 0)
                    if wp + need > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkResult (okT.IsSome, errT.IsSome); wp <- wp + 1
                        match errT with
                        | Some et -> work.[wp] <- LWorkType (et, d + 1); wp <- wp + 1
                        | None -> ()
                        match okT with
                        | Some ot -> work.[wp] <- LWorkType (ot, d + 1); wp <- wp + 1
                        | None -> ()
                | CabiTuple elems ->
                    if elems.Length = 0 || elems.Length > maxCabiRecordFields then err <- Some Inval
                    elif wp + 2 > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkTupleStep (elems, 0, 0L, 1, d); wp <- wp + 1
                        work.[wp] <- LWorkType (elems.[0], d + 1); wp <- wp + 1
                | CabiRecord fields ->
                    if fields.Length = 0 || fields.Length > maxCabiRecordFields then err <- Some Inval
                    elif wp + 2 > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkRecordStep (fields, 0, 0L, 1, d); wp <- wp + 1
                        work.[wp] <- LWorkType (fields.[0].Ty, d + 1); wp <- wp + 1
                | CabiVariant cases ->
                    if cases.Length = 0 || cases.Length > maxCabiVariantCases then err <- Some Inval
                    else
                        let mutable firstIdx = -1
                        let mutable ci = 0
                        while ci < cases.Length && firstIdx < 0 do
                            if cases.[ci].Payload.IsSome then firstIdx <- ci
                            ci <- ci + 1
                        let discW = cabiDiscWidth cases.Length
                        if firstIdx < 0 then
                            alignStack.[vp] <- discW; sizeStack.[vp] <- int64 discW; vp <- vp + 1
                        elif wp + 2 > maxW then err <- Some Overflow
                        else
                            match cases.[firstIdx].Payload with
                            | Some pt ->
                                work.[wp] <- LWorkVariantStep (cases, firstIdx, 1, 0L, d); wp <- wp + 1
                                work.[wp] <- LWorkType (pt, d + 1); wp <- wp + 1
                            | None -> err <- Some Inval
                | CabiEnum labels ->
                    if labels.Length = 0 || labels.Length > maxCabiEnumCases then err <- Some Inval
                    else
                        let discW = cabiDiscWidth labels.Length
                        alignStack.[vp] <- discW; sizeStack.[vp] <- int64 discW; vp <- vp + 1
                | CabiFlags labels ->
                    match cabiFlagsLayout labels.Length with
                    | Err e -> err <- Some e
                    | Ok (struct (fa, fsz)) ->
                        alignStack.[vp] <- fa; sizeStack.[vp] <- int64 fsz; vp <- vp + 1
        | LWorkOption ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                let ia = alignStack.[vp]
                let isz = sizeStack.[vp]
                let a = max 1 ia
                let pOff = cabiAlignUp 1L ia
                let total = cabiAlignUp (pOff + isz) a
                if total > 0x7FFFFFFFL then err <- Some Overflow
                else
                    alignStack.[vp] <- a; sizeStack.[vp] <- total; vp <- vp + 1
        | LWorkResult (hasOk, hasErr) ->
            let mutable pa = 1
            let mutable psz = 0L
            if hasErr then
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    pa <- max pa alignStack.[vp]
                    psz <- max psz sizeStack.[vp]
            if hasOk && err.IsNone then
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    pa <- max pa alignStack.[vp]
                    psz <- max psz sizeStack.[vp]
            if err.IsNone then
                let pOff = cabiAlignUp 1L pa
                let total = cabiAlignUp (pOff + psz) pa
                if total > 0x7FFFFFFFL then err <- Some Overflow
                else
                    alignStack.[vp] <- pa; sizeStack.[vp] <- total; vp <- vp + 1
        | LWorkTupleStep (elems, idx, curOff, maxA, d) ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                let fa = alignStack.[vp]
                let fsz = sizeStack.[vp]
                let nextMaxA = max maxA fa
                let aligned = cabiAlignUp curOff fa
                let nextOff = aligned + fsz
                if nextOff > 0x7FFFFFFFL then err <- Some Overflow
                elif idx + 1 < elems.Length then
                    if wp + 2 > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkTupleStep (elems, idx + 1, nextOff, nextMaxA, d); wp <- wp + 1
                        work.[wp] <- LWorkType (elems.[idx + 1], d + 1); wp <- wp + 1
                else
                    let total = cabiAlignUp nextOff nextMaxA
                    if total > 0x7FFFFFFFL then err <- Some Overflow
                    else
                        alignStack.[vp] <- nextMaxA; sizeStack.[vp] <- total; vp <- vp + 1
        | LWorkRecordStep (fields, idx, curOff, maxA, d) ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                let fa = alignStack.[vp]
                let fsz = sizeStack.[vp]
                let nextMaxA = max maxA fa
                let aligned = cabiAlignUp curOff fa
                let nextOff = aligned + fsz
                if nextOff > 0x7FFFFFFFL then err <- Some Overflow
                elif idx + 1 < fields.Length then
                    if wp + 2 > maxW then err <- Some Overflow
                    else
                        work.[wp] <- LWorkRecordStep (fields, idx + 1, nextOff, nextMaxA, d); wp <- wp + 1
                        work.[wp] <- LWorkType (fields.[idx + 1].Ty, d + 1); wp <- wp + 1
                else
                    let total = cabiAlignUp nextOff nextMaxA
                    if total > 0x7FFFFFFFL then err <- Some Overflow
                    else
                        alignStack.[vp] <- nextMaxA; sizeStack.[vp] <- total; vp <- vp + 1
        | LWorkVariantStep (cases, idx, maxPA, maxPSz, d) ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                let ca = alignStack.[vp]
                let csz = sizeStack.[vp]
                let nextMaxPA = max maxPA ca
                let nextMaxPSz = max maxPSz csz
                let mutable nextIdx = -1
                let mutable ci = idx + 1
                while ci < cases.Length && nextIdx < 0 do
                    if cases.[ci].Payload.IsSome then nextIdx <- ci
                    ci <- ci + 1
                if nextIdx >= 0 then
                    if wp + 2 > maxW then err <- Some Overflow
                    else
                        match cases.[nextIdx].Payload with
                        | Some pt ->
                            work.[wp] <- LWorkVariantStep (cases, nextIdx, nextMaxPA, nextMaxPSz, d); wp <- wp + 1
                            work.[wp] <- LWorkType (pt, d + 1); wp <- wp + 1
                        | None -> err <- Some Inval
                else
                    let discW = cabiDiscWidth cases.Length
                    let va = max discW nextMaxPA
                    let pOff = cabiAlignUp (int64 discW) nextMaxPA
                    let total = cabiAlignUp (pOff + nextMaxPSz) va
                    if total > 0x7FFFFFFFL then err <- Some Overflow
                    else
                        alignStack.[vp] <- va; sizeStack.[vp] <- total; vp <- vp + 1
    match err with
    | Some e -> Err e
    | None when vp <> 1 -> Err Inval
    | None -> Ok (struct (alignStack.[0], int sizeStack.[0]))

let cabiAlign (ty: CabiType) : WasiResult<int> =
    match cabiLayout ty with
    | Ok (struct (a, _)) -> Ok a
    | Err e -> Err e

let cabiSize (ty: CabiType) : WasiResult<int> =
    match cabiLayout ty with
    | Ok (struct (_, sz)) -> Ok sz
    | Err e -> Err e

/// Compute canonical tuple/retptr layout: (maxAlign, totalSize, fieldOffsets).
let cabiTupleLayout (fields: CabiType[]) : WasiResult<struct (int * int * int[])> =
    if fields.Length = 0 || fields.Length > maxCabiRecordFields then Err Inval
    else
        let offs = Array.zeroCreate<int> fields.Length
        let mutable maxA = 1
        let mutable cur = 0L
        let mutable err : WasiErrno option = None
        let mutable i = 0
        while i < fields.Length && err.IsNone do
            match cabiLayout fields.[i] with
            | Err e -> err <- Some e
            | Ok (struct (a, sz)) ->
                maxA <- max maxA a
                cur <- cabiAlignUp cur a
                if cur + int64 sz > 0x7FFFFFFFL then err <- Some Overflow
                else
                    offs.[i] <- int cur
                    cur <- cur + int64 sz
            i <- i + 1
        match err with
        | Some e -> Err e
        | None ->
            let total = cabiAlignUp cur maxA
            if total > 0x7FFFFFFFL then Err Overflow
            else Ok (struct (maxA, int total, offs))

/// Compute canonical record layout: (maxAlign, totalSize, fieldOffsets).
let cabiRecordLayout (fields: CabiField[]) : WasiResult<struct (int * int * int[])> =
    if fields.Length = 0 || fields.Length > maxCabiRecordFields then Err Inval
    else
        let offs = Array.zeroCreate<int> fields.Length
        let mutable maxA = 1
        let mutable cur = 0L
        let mutable err : WasiErrno option = None
        let mutable i = 0
        while i < fields.Length && err.IsNone do
            match cabiLayout fields.[i].Ty with
            | Err e -> err <- Some e
            | Ok (struct (a, sz)) ->
                maxA <- max maxA a
                cur <- cabiAlignUp cur a
                if cur + int64 sz > 0x7FFFFFFFL then err <- Some Overflow
                else
                    offs.[i] <- int cur
                    cur <- cur + int64 sz
            i <- i + 1
        match err with
        | Some e -> Err e
        | None ->
            let total = cabiAlignUp cur maxA
            if total > 0x7FFFFFFFL then Err Overflow
            else Ok (struct (maxA, int total, offs))

/// Compute canonical variant layout: (maxAlign, totalSize, discWidth, payloadOff).
let cabiVariantLayout (cases: CabiCase[]) : WasiResult<struct (int * int * int * int)> =
    if cases.Length = 0 || cases.Length > maxCabiVariantCases then Err Inval
    else
        let discW = cabiDiscWidth cases.Length
        let mutable maxPA = 1
        let mutable maxPSz = 0L
        let mutable err : WasiErrno option = None
        let mutable i = 0
        while i < cases.Length && err.IsNone do
            match cases.[i].Payload with
            | None -> ()
            | Some pt ->
                match cabiLayout pt with
                | Err e -> err <- Some e
                | Ok (struct (ca, csz)) ->
                    maxPA <- max maxPA ca
                    maxPSz <- max maxPSz (int64 csz)
            i <- i + 1
        match err with
        | Some e -> Err e
        | None ->
            let va = max discW maxPA
            let pOff = cabiAlignUp (int64 discW) maxPA
            let total = cabiAlignUp (pOff + maxPSz) va
            if total > 0x7FFFFFFFL then Err Overflow
            else Ok (struct (va, int total, discW, int pOff))

type private LiftTask =
    | LtRead of ty: CabiType * off: int * depth: int
    | LtWrapOption
    | LtWrapResultOk
    | LtWrapResultErr
    | LtWrapList of count: int
    | LtWrapTuple of count: int
    | LtWrapRecord of fields: CabiField[]
    | LtWrapVariant of caseIdx: int

[<Literal>]
let private maxCabiWorkItems = 8192

/// Lift a typed Canonical ABI value from guest linear memory at `off`.
/// Enforces strict UTF-8 validation, valid discriminants (1/2/4-byte),
/// unused flag-bit rejection, alignment, overflow-free bounds checks,
/// and zero host recursion.
let cabiLift (mem: byte[]) (memLen: int) (ty: CabiType) (off: int) : WasiResult<CabiVal> =
    let work = Array.zeroCreate<LiftTask> maxCabiWorkItems
    let vals = Array.zeroCreate<CabiVal> maxCabiWorkItems
    let mutable wp = 0
    let mutable vp = 0
    let mutable err : WasiErrno option = None
    work.[wp] <- LtRead (ty, off, 0)
    wp <- wp + 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        match work.[wp] with
        | LtWrapOption ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValOption (Some vals.[vp])
                vp <- vp + 1
        | LtWrapResultOk ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValResultOk (Some vals.[vp])
                vp <- vp + 1
        | LtWrapResultErr ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValResultErr (Some vals.[vp])
                vp <- vp + 1
        | LtWrapList count ->
            if vp < count then err <- Some Inval
            else
                let arr = Array.zeroCreate<CabiVal> count
                let mutable i = count - 1
                while i >= 0 do
                    vp <- vp - 1
                    arr.[i] <- vals.[vp]
                    i <- i - 1
                vals.[vp] <- CValList arr
                vp <- vp + 1
        | LtWrapTuple count ->
            if vp < count then err <- Some Inval
            else
                let arr = Array.zeroCreate<CabiVal> count
                let mutable i = count - 1
                while i >= 0 do
                    vp <- vp - 1
                    arr.[i] <- vals.[vp]
                    i <- i - 1
                vals.[vp] <- CValTuple arr
                vp <- vp + 1
        | LtWrapRecord fields ->
            let count = fields.Length
            if vp < count then err <- Some Inval
            else
                let arr = Array.zeroCreate<CabiFieldVal> count
                let mutable i = count - 1
                while i >= 0 do
                    vp <- vp - 1
                    arr.[i] <- { Name = fields.[i].Name; Value = vals.[vp] }
                    i <- i - 1
                vals.[vp] <- CValRecord arr
                vp <- vp + 1
        | LtWrapVariant caseIdx ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValVariant (caseIdx, Some vals.[vp])
                vp <- vp + 1
        | LtRead (t, at, d) ->
            if d > maxCabiDepth then err <- Some Inval
            elif vp >= maxCabiWorkItems then err <- Some NoSpc
            else
                match t with
                | CabiBool ->
                    if not (memRangeOk memLen at 1) then err <- Some Fault
                    else
                        let b = mem.[at]
                        if b = 0uy then vals.[vp] <- CValBool false; vp <- vp + 1
                        elif b = 1uy then vals.[vp] <- CValBool true; vp <- vp + 1
                        else err <- Some Inval
                | CabiU8 ->
                    if not (memRangeOk memLen at 1) then err <- Some Fault
                    else vals.[vp] <- CValU8 mem.[at]; vp <- vp + 1
                | CabiS8 ->
                    if not (memRangeOk memLen at 1) then err <- Some Fault
                    else
                        let raw = int mem.[at]
                        let sv = if raw >= 128 then raw - 256 else raw
                        vals.[vp] <- CValS8 sv; vp <- vp + 1
                | CabiU16 ->
                    if not (memRangeOk memLen at 2) then err <- Some Fault
                    elif (at % 2) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValU16 (readU16LE mem at); vp <- vp + 1
                | CabiS16 ->
                    if not (memRangeOk memLen at 2) then err <- Some Fault
                    elif (at % 2) <> 0 then err <- Some Inval
                    else
                        let raw = readU16LE mem at
                        let sv = if raw >= 32768 then raw - 65536 else raw
                        vals.[vp] <- CValS16 sv; vp <- vp + 1
                | CabiU32 ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValU32 (readU32LE mem at); vp <- vp + 1
                | CabiS32 ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValS32 (readI32LE mem at); vp <- vp + 1
                | CabiU64 ->
                    if not (memRangeOk memLen at 8) then err <- Some Fault
                    elif (at % 8) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValU64 (readU64LE mem at); vp <- vp + 1
                | CabiS64 ->
                    if not (memRangeOk memLen at 8) then err <- Some Fault
                    elif (at % 8) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValS64 (readI64LE mem at); vp <- vp + 1
                | CabiF32 ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValF32 (canonicalizeF32Bits (readU32LE mem at)); vp <- vp + 1
                | CabiF64 ->
                    if not (memRangeOk memLen at 8) then err <- Some Fault
                    elif (at % 8) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValF64 (canonicalizeF64Bits (readU64LE mem at)); vp <- vp + 1
                | CabiOwn _ ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValOwn (readI32LE mem at); vp <- vp + 1
                | CabiBorrow _ ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else vals.[vp] <- CValBorrow (readI32LE mem at); vp <- vp + 1
                | CabiChar ->
                    if not (memRangeOk memLen at 4) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else
                        let cp = readU32LE mem at
                        if not (isValidUnicodeScalar cp) then err <- Some Inval
                        else vals.[vp] <- CValChar cp; vp <- vp + 1
                | CabiString ->
                    if not (memRangeOk memLen at 8) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else
                        let ptrU = uint64 (readU32LE mem at)
                        let lenU = uint64 (readU32LE mem (at + 4))
                        if lenU > uint64 maxUtf8Bytes then err <- Some NoSpc
                        elif ptrU + lenU > uint64 memLen then err <- Some Fault
                        else
                            match decodeUtf8Strict mem (int ptrU) (int lenU) with
                            | Err e -> err <- Some e
                            | Ok s -> vals.[vp] <- CValString s; vp <- vp + 1
                | CabiOption inner ->
                    match cabiLayout t, cabiLayout inner with
                    | Ok (struct (oa, osz)), Ok (struct (ia, _)) ->
                        if not (memRangeOk memLen at osz) then err <- Some Fault
                        elif (at % oa) <> 0 then err <- Some Inval
                        else
                            let tag = mem.[at]
                            if tag = 0uy then
                                vals.[vp] <- CValOption None; vp <- vp + 1
                            elif tag = 1uy then
                                if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                                else
                                    let pOff = int (cabiAlignUp (int64 at + 1L) ia)
                                    work.[wp] <- LtWrapOption; wp <- wp + 1
                                    work.[wp] <- LtRead (inner, pOff, d + 1); wp <- wp + 1
                            else err <- Some Inval
                    | Err e, _ | _, Err e -> err <- Some e
                | CabiResult (okT, errT) ->
                    match cabiLayout t with
                    | Err e -> err <- Some e
                    | Ok (struct (ra, rsz)) ->
                        if not (memRangeOk memLen at rsz) then err <- Some Fault
                        elif (at % ra) <> 0 then err <- Some Inval
                        else
                            let tag = mem.[at]
                            let pOff = int (cabiAlignUp (int64 at + 1L) ra)
                            if tag = 0uy then
                                match okT with
                                | None -> vals.[vp] <- CValResultOk None; vp <- vp + 1
                                | Some ot ->
                                    if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        work.[wp] <- LtWrapResultOk; wp <- wp + 1
                                        work.[wp] <- LtRead (ot, pOff, d + 1); wp <- wp + 1
                            elif tag = 1uy then
                                match errT with
                                | None -> vals.[vp] <- CValResultErr None; vp <- vp + 1
                                | Some et ->
                                    if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        work.[wp] <- LtWrapResultErr; wp <- wp + 1
                                        work.[wp] <- LtRead (et, pOff, d + 1); wp <- wp + 1
                            else err <- Some Inval
                | CabiList elem ->
                    if not (memRangeOk memLen at 8) then err <- Some Fault
                    elif (at % 4) <> 0 then err <- Some Inval
                    else
                        let ptrU = uint64 (readU32LE mem at)
                        let cntU = uint64 (readU32LE mem (at + 4))
                        if cntU > uint64 maxListElems then err <- Some NoSpc
                        else
                            match cabiLayout elem with
                            | Err e -> err <- Some e
                            | Ok (struct (ea, esz)) ->
                                let cnt = int cntU
                                let totalBytes = int64 cntU * int64 esz
                                if cnt = 0 then
                                    if ptrU > uint64 memLen then err <- Some Fault
                                    else vals.[vp] <- CValList [||]; vp <- vp + 1
                                elif (ptrU % uint64 ea) <> 0UL then err <- Some Inval
                                elif int64 ptrU + totalBytes > int64 memLen then err <- Some Fault
                                elif wp + 1 + cnt > maxCabiWorkItems then err <- Some NoSpc
                                else
                                    work.[wp] <- LtWrapList cnt; wp <- wp + 1
                                    let mutable i = cnt - 1
                                    while i >= 0 do
                                        let eOff = int (int64 ptrU + int64 i * int64 esz)
                                        work.[wp] <- LtRead (elem, eOff, d + 1); wp <- wp + 1
                                        i <- i - 1
                | CabiTuple elems ->
                    match cabiTupleLayout elems with
                    | Err e -> err <- Some e
                    | Ok (struct (ta, tsz, offs)) ->
                        if not (memRangeOk memLen at tsz) then err <- Some Fault
                        elif (at % ta) <> 0 then err <- Some Inval
                        elif wp + 1 + elems.Length > maxCabiWorkItems then err <- Some NoSpc
                        else
                            work.[wp] <- LtWrapTuple elems.Length; wp <- wp + 1
                            let mutable i = elems.Length - 1
                            while i >= 0 do
                                work.[wp] <- LtRead (elems.[i], at + offs.[i], d + 1); wp <- wp + 1
                                i <- i - 1
                | CabiRecord fields ->
                    match cabiRecordLayout fields with
                    | Err e -> err <- Some e
                    | Ok (struct (ra, rsz, offs)) ->
                        if not (memRangeOk memLen at rsz) then err <- Some Fault
                        elif (at % ra) <> 0 then err <- Some Inval
                        elif wp + 1 + fields.Length > maxCabiWorkItems then err <- Some NoSpc
                        else
                            work.[wp] <- LtWrapRecord fields; wp <- wp + 1
                            let mutable i = fields.Length - 1
                            while i >= 0 do
                                work.[wp] <- LtRead (fields.[i].Ty, at + offs.[i], d + 1); wp <- wp + 1
                                i <- i - 1
                | CabiVariant cases ->
                    match cabiVariantLayout cases with
                    | Err e -> err <- Some e
                    | Ok (struct (va, vsz, discW, pOff)) ->
                        if not (memRangeOk memLen at vsz) then err <- Some Fault
                        elif (at % va) <> 0 then err <- Some Inval
                        else
                            match cabiReadDisc mem memLen at discW with
                            | Err e -> err <- Some e
                            | Ok tagU ->
                                if tagU >= uint64 cases.Length then err <- Some Inval
                                else
                                    let idx = int tagU
                                    match cases.[idx].Payload with
                                    | None ->
                                        vals.[vp] <- CValVariant (idx, None); vp <- vp + 1
                                    | Some pt ->
                                        if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                                        else
                                            work.[wp] <- LtWrapVariant idx; wp <- wp + 1
                                            work.[wp] <- LtRead (pt, at + pOff, d + 1); wp <- wp + 1
                | CabiEnum labels ->
                    if labels.Length = 0 || labels.Length > maxCabiEnumCases then err <- Some Inval
                    else
                        let discW = cabiDiscWidth labels.Length
                        match cabiReadDisc mem memLen at discW with
                        | Err e -> err <- Some e
                        | Ok tagU ->
                            if tagU >= uint64 labels.Length then err <- Some Inval
                            else vals.[vp] <- CValEnum (int tagU); vp <- vp + 1
                | CabiFlags labels ->
                    match cabiFlagsLayout labels.Length with
                    | Err e -> err <- Some e
                    | Ok (struct (fa, fsz)) ->
                        if not (memRangeOk memLen at fsz) then err <- Some Fault
                        elif (at % fa) <> 0 then err <- Some Inval
                        else
                            let rawBits =
                                if fsz = 1 then uint64 mem.[at]
                                elif fsz = 2 then uint64 (readU16LE mem at)
                                elif fsz = 4 then uint64 (readU32LE mem at)
                                else
                                    let lo = uint64 (readU32LE mem at)
                                    let hi = uint64 (readU32LE mem (at + 4))
                                    lo ||| (hi <<< 32)
                            let mask = cabiFlagsMask labels.Length
                            if (rawBits &&& (~~~mask)) <> 0UL then err <- Some Inval
                            else vals.[vp] <- CValFlags rawBits; vp <- vp + 1
    match err with
    | Some e -> Err e
    | None when vp <> 1 -> Err Inval
    | None -> Ok vals.[0]

type private LowerTask = {
    Ty: CabiType
    Val: CabiVal
    Off: int
    Depth: int
}

/// Lower a typed Canonical ABI value into guest linear memory at `off` using
/// `alloc` (guest cabi_realloc or bounded bump adapter).
/// Zero host recursion, strict UTF-8 encoding, discriminant/flag validation,
/// and overflow-free bounds checks.
let cabiLower (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (ty: CabiType) (value: CabiVal) (off: int) : WasiResult<unit> =
    let work = Array.zeroCreate<LowerTask> maxCabiWorkItems
    let mutable wp = 0
    let mutable curMemLen = memLen
    let mutable err : WasiErrno option = None
    work.[wp] <- { Ty = ty; Val = value; Off = off; Depth = 0 }
    wp <- wp + 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        let item = work.[wp]
        let t = item.Ty
        let v = item.Val
        let at = item.Off
        let d = item.Depth
        if d > maxCabiDepth then err <- Some Inval
        else
            match t, v with
            | CabiBool, CValBool b ->
                if not (memRangeOk curMemLen at 1) then err <- Some Fault
                else mem.[at] <- if b then 1uy else 0uy
            | CabiU8, CValU8 b ->
                if not (memRangeOk curMemLen at 1) then err <- Some Fault
                else mem.[at] <- b
            | CabiS8, CValS8 sv ->
                if not (memRangeOk curMemLen at 1) then err <- Some Fault
                elif sv < -128 || sv > 127 then err <- Some Inval
                else mem.[at] <- byte (sv &&& 0xFF)
            | CabiU16, CValU16 uv ->
                if not (memRangeOk curMemLen at 2) then err <- Some Fault
                elif (at % 2) <> 0 || uv < 0 || uv > 65535 then err <- Some Inval
                else
                    mem.[at] <- byte (uv &&& 0xFF)
                    mem.[at + 1] <- byte ((uv >>> 8) &&& 0xFF)
            | CabiS16, CValS16 sv ->
                if not (memRangeOk curMemLen at 2) then err <- Some Fault
                elif (at % 2) <> 0 || sv < -32768 || sv > 32767 then err <- Some Inval
                else
                    mem.[at] <- byte (sv &&& 0xFF)
                    mem.[at + 1] <- byte ((sv >>> 8) &&& 0xFF)
            | CabiU32, CValU32 uv ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else writeU32LE mem at uv
            | CabiS32, CValS32 sv ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else writeI32LE mem at sv
            | CabiU64, CValU64 uv ->
                if not (memRangeOk curMemLen at 8) then err <- Some Fault
                elif (at % 8) <> 0 then err <- Some Inval
                else writeU64LE mem at uv
            | CabiS64, CValS64 sv ->
                if not (memRangeOk curMemLen at 8) then err <- Some Fault
                elif (at % 8) <> 0 then err <- Some Inval
                else writeI64LE mem at sv
            | CabiF32, CValF32 bits ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else writeU32LE mem at (canonicalizeF32Bits bits)
            | CabiF64, CValF64 bits ->
                if not (memRangeOk curMemLen at 8) then err <- Some Fault
                elif (at % 8) <> 0 then err <- Some Inval
                else writeU64LE mem at (canonicalizeF64Bits bits)
            | CabiOwn _, CValOwn h ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else writeI32LE mem at h
            | CabiBorrow _, CValBorrow h ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else writeI32LE mem at h
            | CabiChar, CValChar cp ->
                if not (memRangeOk curMemLen at 4) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                elif not (isValidUnicodeScalar cp) then err <- Some Inval
                else writeU32LE mem at cp
            | CabiString, CValString s ->
                if not (memRangeOk curMemLen at 8) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                else
                    match encodeUtf8Strict s with
                    | Err e -> err <- Some e
                    | Ok bytes ->
                        match alloc.Realloc mem curMemLen 0 0 1 bytes.Length with
                        | Err e -> err <- Some e
                        | Ok allocOff ->
                            curMemLen <- alloc.MemLen curMemLen
                            match cabiAllocValidatePtr curMemLen allocOff 1 bytes.Length with
                            | Err e -> err <- Some e
                            | Ok vOff ->
                                if bytes.Length > 0 then copyBytes bytes 0 mem vOff bytes.Length
                                writeU32LE mem at (uint32 vOff)
                                writeU32LE mem (at + 4) (uint32 bytes.Length)
            | CabiOption inner, CValOption optV ->
                match cabiLayout t, cabiLayout inner with
                | Ok (struct (oa, osz)), Ok (struct (ia, _)) ->
                    if not (memRangeOk curMemLen at osz) then err <- Some Fault
                    elif (at % oa) <> 0 then err <- Some Inval
                    else
                        match optV with
                        | None -> mem.[at] <- 0uy
                        | Some iv ->
                            if wp >= maxCabiWorkItems then err <- Some NoSpc
                            else
                                mem.[at] <- 1uy
                                let pOff = int (cabiAlignUp (int64 at + 1L) ia)
                                work.[wp] <- { Ty = inner; Val = iv; Off = pOff; Depth = d + 1 }
                                wp <- wp + 1
                | Err e, _ | _, Err e -> err <- Some e
            | CabiResult (okT, _), CValResultOk optV ->
                match cabiLayout t with
                | Err e -> err <- Some e
                | Ok (struct (ra, rsz)) ->
                    if not (memRangeOk curMemLen at rsz) then err <- Some Fault
                    elif (at % ra) <> 0 then err <- Some Inval
                    else
                        mem.[at] <- 0uy
                        let pOff = int (cabiAlignUp (int64 at + 1L) ra)
                        match okT, optV with
                        | None, None -> ()
                        | Some ot, Some ov ->
                            if wp >= maxCabiWorkItems then err <- Some NoSpc
                            else
                                work.[wp] <- { Ty = ot; Val = ov; Off = pOff; Depth = d + 1 }
                                wp <- wp + 1
                        | _ -> err <- Some Inval
            | CabiResult (_, errT), CValResultErr optV ->
                match cabiLayout t with
                | Err e -> err <- Some e
                | Ok (struct (ra, rsz)) ->
                    if not (memRangeOk curMemLen at rsz) then err <- Some Fault
                    elif (at % ra) <> 0 then err <- Some Inval
                    else
                        mem.[at] <- 1uy
                        let pOff = int (cabiAlignUp (int64 at + 1L) ra)
                        match errT, optV with
                        | None, None -> ()
                        | Some et, Some ev ->
                            if wp >= maxCabiWorkItems then err <- Some NoSpc
                            else
                                work.[wp] <- { Ty = et; Val = ev; Off = pOff; Depth = d + 1 }
                                wp <- wp + 1
                        | _ -> err <- Some Inval
            | CabiList elem, CValList elems ->
                if not (memRangeOk curMemLen at 8) then err <- Some Fault
                elif (at % 4) <> 0 then err <- Some Inval
                elif elems.Length > maxListElems then err <- Some NoSpc
                else
                    match cabiLayout elem with
                    | Err e -> err <- Some e
                    | Ok (struct (ea, esz)) ->
                        if elems.Length = 0 then
                            let emptyOff = if ea <= curMemLen then ea else 0
                            writeU32LE mem at (uint32 emptyOff)
                            writeU32LE mem (at + 4) 0u
                        else
                            let totalBytes = int64 elems.Length * int64 esz
                            if totalBytes > int64 curMemLen then err <- Some Fault
                            elif wp + elems.Length > maxCabiWorkItems then err <- Some NoSpc
                            else
                                match alloc.Realloc mem curMemLen 0 0 ea (int totalBytes) with
                                | Err e -> err <- Some e
                                | Ok allocOff ->
                                    curMemLen <- alloc.MemLen curMemLen
                                    match cabiAllocValidatePtr curMemLen allocOff ea (int totalBytes) with
                                    | Err e -> err <- Some e
                                    | Ok vOff ->
                                        writeU32LE mem at (uint32 vOff)
                                        writeU32LE mem (at + 4) (uint32 elems.Length)
                                        let mutable i = elems.Length - 1
                                        while i >= 0 do
                                            let eOff = int (int64 vOff + int64 i * int64 esz)
                                            work.[wp] <- { Ty = elem; Val = elems.[i]; Off = eOff; Depth = d + 1 }
                                            wp <- wp + 1
                                            i <- i - 1
            | CabiTuple elems, CValTuple tvals ->
                if tvals.Length <> elems.Length then err <- Some Inval
                else
                    match cabiTupleLayout elems with
                    | Err e -> err <- Some e
                    | Ok (struct (ta, tsz, offs)) ->
                        if not (memRangeOk curMemLen at tsz) then err <- Some Fault
                        elif (at % ta) <> 0 then err <- Some Inval
                        elif wp + elems.Length > maxCabiWorkItems then err <- Some NoSpc
                        else
                            let mutable i = elems.Length - 1
                            while i >= 0 do
                                work.[wp] <- { Ty = elems.[i]; Val = tvals.[i]; Off = at + offs.[i]; Depth = d + 1 }
                                wp <- wp + 1
                                i <- i - 1
            | CabiRecord fields, CValRecord fvals ->
                if fvals.Length <> fields.Length then err <- Some Inval
                else
                    match cabiRecordLayout fields with
                    | Err e -> err <- Some e
                    | Ok (struct (ra, rsz, offs)) ->
                        if not (memRangeOk curMemLen at rsz) then err <- Some Fault
                        elif (at % ra) <> 0 then err <- Some Inval
                        elif wp + fields.Length > maxCabiWorkItems then err <- Some NoSpc
                        else
                            let mutable namesOk = true
                            let mutable ni = 0
                            while ni < fields.Length && namesOk do
                                if fields.[ni].Name <> fvals.[ni].Name then namesOk <- false
                                ni <- ni + 1
                            if not namesOk then err <- Some Inval
                            else
                                let mutable i = fields.Length - 1
                                while i >= 0 do
                                    work.[wp] <- { Ty = fields.[i].Ty; Val = fvals.[i].Value; Off = at + offs.[i]; Depth = d + 1 }
                                    wp <- wp + 1
                                    i <- i - 1
            | CabiVariant cases, CValVariant (caseIdx, payloadOpt) ->
                if caseIdx < 0 || caseIdx >= cases.Length then err <- Some Inval
                else
                    match cabiVariantLayout cases with
                    | Err e -> err <- Some e
                    | Ok (struct (va, vsz, discW, pOff)) ->
                        if not (memRangeOk curMemLen at vsz) then err <- Some Fault
                        elif (at % va) <> 0 then err <- Some Inval
                        else
                            match cabiWriteDisc mem curMemLen at discW (uint32 caseIdx) with
                            | Err e -> err <- Some e
                            | Ok () ->
                                match cases.[caseIdx].Payload, payloadOpt with
                                | None, None -> ()
                                | Some pt, Some pv ->
                                    if wp >= maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        work.[wp] <- { Ty = pt; Val = pv; Off = at + pOff; Depth = d + 1 }
                                        wp <- wp + 1
                                | _ -> err <- Some Inval
            | CabiEnum labels, CValEnum caseIdx ->
                if labels.Length = 0 || labels.Length > maxCabiEnumCases then err <- Some Inval
                elif caseIdx < 0 || caseIdx >= labels.Length then err <- Some Inval
                else
                    let discW = cabiDiscWidth labels.Length
                    match cabiWriteDisc mem curMemLen at discW (uint32 caseIdx) with
                    | Ok () -> ()
                    | Err e -> err <- Some e
            | CabiFlags labels, CValFlags bits ->
                match cabiFlagsLayout labels.Length with
                | Err e -> err <- Some e
                | Ok (struct (fa, fsz)) ->
                    if not (memRangeOk curMemLen at fsz) then err <- Some Fault
                    elif (at % fa) <> 0 then err <- Some Inval
                    else
                        let mask = cabiFlagsMask labels.Length
                        if (bits &&& (~~~mask)) <> 0UL then err <- Some Inval
                        elif fsz = 1 then mem.[at] <- byte bits
                        elif fsz = 2 then
                            mem.[at] <- byte (bits &&& 0xFFUL)
                            mem.[at + 1] <- byte ((bits >>> 8) &&& 0xFFUL)
                        elif fsz = 4 then writeU32LE mem at (uint32 bits)
                        else
                            writeU32LE mem at (uint32 (bits &&& 0xFFFFFFFFUL))
                            writeU32LE mem (at + 4) (uint32 ((bits >>> 32) &&& 0xFFFFFFFFUL))
            | _ -> err <- Some Inval
    match err with
    | Some e -> Err e
    | None -> Ok ()

/// Multi-value `retptr` lowering: writes a tuple of Canonical ABI values into
/// guest linear memory starting at `retptr` with canonical field alignment.
let cabiLowerRetPtr
    (alloc: CabiAlloc)
    (mem: byte[])
    (memLen: int)
    (fieldTypes: CabiType[])
    (values: CabiVal[])
    (retOff: int)
    : WasiResult<int> =
    if fieldTypes.Length <> values.Length then Err Inval
    else
        match cabiTupleLayout fieldTypes with
        | Err e -> Err e
        | Ok (struct (maxA, totalSz, offs)) ->
            match cabiAllocValidatePtr memLen retOff maxA totalSz with
            | Err e -> Err e
            | Ok _ ->
                let mutable err : WasiErrno option = None
                let mutable i = 0
                while i < fieldTypes.Length && err.IsNone do
                    let curLen = alloc.MemLen memLen
                    match cabiLower alloc mem curLen fieldTypes.[i] values.[i] (retOff + offs.[i]) with
                    | Ok () -> ()
                    | Err e -> err <- Some e
                    i <- i + 1
                match err with
                | Some e -> Err e
                | None -> Ok totalSz

/// Lift a multi-value `retptr` tuple back from guest linear memory.
let cabiLiftRetPtr
    (mem: byte[])
    (memLen: int)
    (fieldTypes: CabiType[])
    (retOff: int)
    : WasiResult<CabiVal[]> =
    match cabiTupleLayout fieldTypes with
    | Err e -> Err e
    | Ok (struct (maxA, totalSz, offs)) ->
        match cabiAllocValidatePtr memLen retOff maxA totalSz with
        | Err e -> Err e
        | Ok _ ->
            let out = Array.zeroCreate<CabiVal> fieldTypes.Length
            let mutable err : WasiErrno option = None
            let mutable i = 0
            while i < fieldTypes.Length && err.IsNone do
                match cabiLift mem memLen fieldTypes.[i] (retOff + offs.[i]) with
                | Ok v -> out.[i] <- v
                | Err e -> err <- Some e
                i <- i + 1
            match err with
            | Some e -> Err e
            | None -> Ok out

// Convenience typed lift/lower helpers
let cabiLiftString (mem: byte[]) (memLen: int) (off: int) : WasiResult<string> =
    match cabiLift mem memLen CabiString off with
    | Ok (CValString s) -> Ok s
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerString (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (s: string) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen CabiString (CValString s) off

let cabiLiftList (mem: byte[]) (memLen: int) (elemType: CabiType) (off: int) : WasiResult<CabiVal[]> =
    match cabiLift mem memLen (CabiList elemType) off with
    | Ok (CValList arr) -> Ok arr
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerList (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (elemType: CabiType) (elems: CabiVal[]) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiList elemType) (CValList elems) off

let cabiLiftOption (mem: byte[]) (memLen: int) (innerType: CabiType) (off: int) : WasiResult<CabiVal option> =
    match cabiLift mem memLen (CabiOption innerType) off with
    | Ok (CValOption o) -> Ok o
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerOption (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (innerType: CabiType) (opt: CabiVal option) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiOption innerType) (CValOption opt) off

let cabiLiftResult
    (mem: byte[])
    (memLen: int)
    (okType: CabiType option)
    (errType: CabiType option)
    (off: int)
    : WasiResult<CabiVal> =
    cabiLift mem memLen (CabiResult (okType, errType)) off

let cabiLowerResult
    (alloc: CabiAlloc)
    (mem: byte[])
    (memLen: int)
    (okType: CabiType option)
    (errType: CabiType option)
    (value: CabiVal)
    (off: int)
    : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiResult (okType, errType)) value off

let cabiLiftRecord (mem: byte[]) (memLen: int) (fields: CabiField[]) (off: int) : WasiResult<CabiFieldVal[]> =
    match cabiLift mem memLen (CabiRecord fields) off with
    | Ok (CValRecord fs) -> Ok fs
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerRecord (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (fields: CabiField[]) (values: CabiFieldVal[]) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiRecord fields) (CValRecord values) off

let cabiLiftVariant (mem: byte[]) (memLen: int) (cases: CabiCase[]) (off: int) : WasiResult<struct (int * CabiVal option)> =
    match cabiLift mem memLen (CabiVariant cases) off with
    | Ok (CValVariant (ci, po)) -> Ok (struct (ci, po))
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerVariant (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (cases: CabiCase[]) (caseIdx: int) (payload: CabiVal option) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiVariant cases) (CValVariant (caseIdx, payload)) off

let cabiLiftEnum (mem: byte[]) (memLen: int) (labels: string[]) (off: int) : WasiResult<int> =
    match cabiLift mem memLen (CabiEnum labels) off with
    | Ok (CValEnum ci) -> Ok ci
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerEnum (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (labels: string[]) (caseIdx: int) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiEnum labels) (CValEnum caseIdx) off

let cabiLiftFlags (mem: byte[]) (memLen: int) (labels: string[]) (off: int) : WasiResult<uint64> =
    match cabiLift mem memLen (CabiFlags labels) off with
    | Ok (CValFlags bits) -> Ok bits
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerFlags (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (labels: string[]) (bits: uint64) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiFlags labels) (CValFlags bits) off

let cabiLiftF32 (mem: byte[]) (memLen: int) (off: int) : WasiResult<uint32> =
    match cabiLift mem memLen CabiF32 off with
    | Ok (CValF32 bits) -> Ok bits
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerF32 (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (bits: uint32) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen CabiF32 (CValF32 bits) off

let cabiLiftF64 (mem: byte[]) (memLen: int) (off: int) : WasiResult<uint64> =
    match cabiLift mem memLen CabiF64 off with
    | Ok (CValF64 bits) -> Ok bits
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerF64 (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (bits: uint64) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen CabiF64 (CValF64 bits) off

let cabiLiftChar (mem: byte[]) (memLen: int) (off: int) : WasiResult<uint32> =
    match cabiLift mem memLen CabiChar off with
    | Ok (CValChar cp) -> Ok cp
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerChar (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (cp: uint32) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen CabiChar (CValChar cp) off

let cabiLiftTuple (mem: byte[]) (memLen: int) (elems: CabiType[]) (off: int) : WasiResult<CabiVal[]> =
    match cabiLift mem memLen (CabiTuple elems) off with
    | Ok (CValTuple arr) -> Ok arr
    | Ok _ -> Err Inval
    | Err e -> Err e

let cabiLowerTuple (alloc: CabiAlloc) (mem: byte[]) (memLen: int) (elems: CabiType[]) (values: CabiVal[]) (off: int) : WasiResult<unit> =
    cabiLower alloc mem memLen (CabiTuple elems) (CValTuple values) off

// ============================================================================
// Canonical ABI Flattening & Automatic Lift/Lower Marshaling Helpers
// (zero host recursion; strict bounds, alignment, UTF-8, scalar, flag checks)
// ============================================================================

type private CabiTypeScan =
    | CtsType of ty: CabiType * depth: int
    | CtsVariant of cases: CabiCase[] * nextIdx: int * depth: int

/// Iterative O(depth) scanner over `CabiType`.
/// `mode`: 0 = `cabiNeedsMem`, 1 = `cabiHasHandle`, 2 = `cabiHasBorrow`.
/// Fails closed by returning true on depth or work-stack overflow. Uses an index
/// cursor for `CabiVariant` so large variants up to `maxCabiVariantCases` scan
/// in O(depth) stack space without truncation or false-positive overflow.
let private cabiTypeScanAny (mode: int) (ty: CabiType) : bool =
    let maxW = maxCabiDepth * 32 + 16
    let work = Array.zeroCreate<CabiTypeScan> maxW
    let mutable wp = 0
    let mutable found = false
    work.[0] <- CtsType (ty, 0)
    wp <- 1
    while wp > 0 && not found do
        wp <- wp - 1
        match work.[wp] with
        | CtsVariant (cases, startIdx, d) ->
            let mutable ni = startIdx
            while ni < cases.Length && cases.[ni].Payload.IsNone do
                ni <- ni + 1
            if ni < cases.Length then
                if wp + 2 > maxW then found <- true
                else
                    if ni + 1 < cases.Length then
                        work.[wp] <- CtsVariant (cases, ni + 1, d); wp <- wp + 1
                    match cases.[ni].Payload with
                    | Some pt -> work.[wp] <- CtsType (pt, d + 1); wp <- wp + 1
                    | None -> ()
        | CtsType (t, d) ->
            if d > maxCabiDepth then found <- true
            else
                match t with
                | CabiString ->
                    if mode = 0 then found <- true
                | CabiOwn _ ->
                    if mode = 1 then found <- true
                | CabiBorrow _ ->
                    if mode = 1 || mode = 2 then found <- true
                | CabiList inner ->
                    if mode = 0 then found <- true
                    elif wp >= maxW then found <- true
                    else work.[wp] <- CtsType (inner, d + 1); wp <- wp + 1
                | CabiOption inner ->
                    if wp >= maxW then found <- true
                    else work.[wp] <- CtsType (inner, d + 1); wp <- wp + 1
                | CabiResult (okT, errT) ->
                    match okT with
                    | Some ot ->
                        if wp >= maxW then found <- true
                        else work.[wp] <- CtsType (ot, d + 1); wp <- wp + 1
                    | None -> ()
                    match errT with
                    | Some et ->
                        if not found then
                            if wp >= maxW then found <- true
                            else work.[wp] <- CtsType (et, d + 1); wp <- wp + 1
                    | None -> ()
                | CabiTuple elems ->
                    for i = 0 to elems.Length - 1 do
                        if not found then
                            if wp >= maxW then found <- true
                            else work.[wp] <- CtsType (elems.[i], d + 1); wp <- wp + 1
                | CabiRecord fields ->
                    for i = 0 to fields.Length - 1 do
                        if not found then
                            if wp >= maxW then found <- true
                            else work.[wp] <- CtsType (fields.[i].Ty, d + 1); wp <- wp + 1
                | CabiVariant cases ->
                    if wp >= maxW then found <- true
                    else work.[wp] <- CtsVariant (cases, 0, d); wp <- wp + 1
                | _ -> ()
    found

/// Returns true if `ty` contains any `string` or `list<T>` anywhere inside it
/// (requiring linear `memory` and, on lower, `cabi_realloc`). Fails closed on
/// depth or work-stack overflow; scans `CabiVariant` in O(depth) stack space.
let cabiNeedsMem (ty: CabiType) : bool = cabiTypeScanAny 0 ty

/// Returns true if `ty` contains any `own<T>` or `borrow<T>` handle anywhere inside it
/// (requiring typed bridge handle transfer / scoped borrow tracking). Fails closed on
/// depth or work-stack overflow; scans `CabiVariant` in O(depth) stack space.
let cabiHasHandle (ty: CabiType) : bool = cabiTypeScanAny 1 ty

/// Returns true if `ty` contains any `borrow<T>` handle anywhere inside it.
/// Fails closed by returning true on depth or work-stack overflow. Uses an index
/// cursor for `CabiVariant` so large variants up to `maxCabiVariantCases` scan
/// in O(depth) stack space without false-positive overflow. Iterative.
let cabiHasBorrow (ty: CabiType) : bool = cabiTypeScanAny 2 ty

type private FlatWork =
    | FwType of ty: CabiType * depth: int
    | FwJoinFold
    | FwJoinNext of cases: CabiCase[] * nextIdx: int * depth: int
    | FwConcatFold
    | FwConcatTuple of elems: CabiType[] * nextIdx: int * depth: int
    | FwConcatRecord of fields: CabiField[] * nextIdx: int * depth: int

let private joinFlatValType (a: byte) (b: byte) : byte =
    if a = 0uy then b
    elif b = 0uy then a
    elif a = b then a
    elif (a = 0x7Fuy && b = 0x7Duy) || (a = 0x7Duy && b = 0x7Fuy) then 0x7Fuy
    else 0x7Euy

/// Fold a single branch payload flat signature into `acc` (where `acc.[0] = 0x7Fuy`
/// is the leading i32 discriminant and `acc.[1..]` are accumulated payload slots).
/// Mutates `acc` in place when `sub.Length <= acc.Length - 1` so large variants up
/// to `maxCabiVariantCases` allocate O(1) times.
let private joinFlatPayloadInPlace (acc: byte[]) (sub: byte[]) : byte[] =
    let accPLen = acc.Length - 1
    let out =
        if sub.Length <= accPLen then acc
        else
            let grown = Array.zeroCreate<byte> (1 + sub.Length)
            copyBytes acc 0 grown 0 acc.Length
            grown
    for j = 0 to sub.Length - 1 do
        out.[1 + j] <- joinFlatValType out.[1 + j] sub.[j]
    out

/// Compute core Wasm flattened representation of `ty`
/// (0x7F=i32, 0x7E=i64, 0x7D=f32, 0x7C=f64)
/// iteratively in O(depth) stack space (zero host recursion, bounded by
/// maxCabiDepth and maxCabiVariantCases). Supports nested option/result/variant
/// inside tuples and records identically to cabiLiftFlatValue/cabiLowerFlatValue.
let cabiFlatType (ty: CabiType) : WasiResult<byte[]> =
    let maxW = maxCabiDepth * 4 + 32
    let maxFlatLen = 128
    let work = Array.zeroCreate<FlatWork> maxW
    let res = Array.zeroCreate<byte[]> maxW
    let mutable wp = 0
    let mutable rp = 0
    let mutable err : WasiErrno option = None
    work.[0] <- FwType (ty, 0)
    wp <- 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        match work.[wp] with
        | FwJoinFold ->
            if rp < 2 then err <- Some Inval
            else
                let sub = res.[rp - 1]
                let acc = res.[rp - 2]
                res.[rp - 2] <- joinFlatPayloadInPlace acc sub
                rp <- rp - 1
        | FwJoinNext (cases, startIdx, d) ->
            let mutable nextIdx = startIdx
            while nextIdx < cases.Length && cases.[nextIdx].Payload.IsNone do
                nextIdx <- nextIdx + 1
            if nextIdx < cases.Length then
                if wp + 3 > maxW then err <- Some Overflow
                else
                    if nextIdx + 1 < cases.Length then
                        work.[wp] <- FwJoinNext (cases, nextIdx + 1, d); wp <- wp + 1
                    work.[wp] <- FwJoinFold; wp <- wp + 1
                    match cases.[nextIdx].Payload with
                    | Some pt -> work.[wp] <- FwType (pt, d + 1); wp <- wp + 1
                    | None -> err <- Some Inval
        | FwConcatFold ->
            if rp < 2 then err <- Some Inval
            else
                let sub = res.[rp - 1]
                let acc = res.[rp - 2]
                if acc.Length + sub.Length > maxFlatLen then err <- Some Overflow
                else
                    let merged = Array.zeroCreate<byte> (acc.Length + sub.Length)
                    if acc.Length > 0 then copyBytes acc 0 merged 0 acc.Length
                    if sub.Length > 0 then copyBytes sub 0 merged acc.Length sub.Length
                    res.[rp - 2] <- merged
                    rp <- rp - 1
        | FwConcatTuple (elems, idx, d) ->
            if wp + 3 > maxW then err <- Some Overflow
            else
                if idx + 1 < elems.Length then
                    work.[wp] <- FwConcatTuple (elems, idx + 1, d); wp <- wp + 1
                work.[wp] <- FwConcatFold; wp <- wp + 1
                work.[wp] <- FwType (elems.[idx], d + 1); wp <- wp + 1
        | FwConcatRecord (fields, idx, d) ->
            if wp + 3 > maxW then err <- Some Overflow
            else
                if idx + 1 < fields.Length then
                    work.[wp] <- FwConcatRecord (fields, idx + 1, d); wp <- wp + 1
                work.[wp] <- FwConcatFold; wp <- wp + 1
                work.[wp] <- FwType (fields.[idx].Ty, d + 1); wp <- wp + 1
        | FwType (t, d) ->
            if d > maxCabiDepth then err <- Some Inval
            elif rp >= maxW then err <- Some Overflow
            else
                match t with
                | CabiBool | CabiU8 | CabiS8 | CabiU16 | CabiS16
                | CabiU32 | CabiS32 | CabiChar | CabiEnum _ | CabiOwn _ | CabiBorrow _ ->
                    res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                | CabiU64 | CabiS64 ->
                    res.[rp] <- [| 0x7Euy |]; rp <- rp + 1
                | CabiF32 ->
                    res.[rp] <- [| 0x7Duy |]; rp <- rp + 1
                | CabiF64 ->
                    res.[rp] <- [| 0x7Cuy |]; rp <- rp + 1
                | CabiFlags labels ->
                    if labels.Length <= 0 || labels.Length > maxCabiFlags then err <- Some Inval
                    elif labels.Length <= 32 then res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                    else res.[rp] <- [| 0x7Fuy; 0x7Fuy |]; rp <- rp + 1
                | CabiString | CabiList _ ->
                    res.[rp] <- [| 0x7Fuy; 0x7Fuy |]; rp <- rp + 1
                | CabiOption inner ->
                    if wp + 2 > maxW then err <- Some Overflow
                    else
                        res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                        work.[wp] <- FwJoinFold; wp <- wp + 1
                        work.[wp] <- FwType (inner, d + 1); wp <- wp + 1
                | CabiResult (okT, errT) ->
                    match okT, errT with
                    | None, None ->
                        res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                    | Some ot, None ->
                        if wp + 2 > maxW then err <- Some Overflow
                        else
                            res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                            work.[wp] <- FwJoinFold; wp <- wp + 1
                            work.[wp] <- FwType (ot, d + 1); wp <- wp + 1
                    | None, Some et ->
                        if wp + 2 > maxW then err <- Some Overflow
                        else
                            res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                            work.[wp] <- FwJoinFold; wp <- wp + 1
                            work.[wp] <- FwType (et, d + 1); wp <- wp + 1
                    | Some ot, Some et ->
                        if wp + 4 > maxW then err <- Some Overflow
                        else
                            res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                            work.[wp] <- FwJoinFold; wp <- wp + 1
                            work.[wp] <- FwType (et, d + 1); wp <- wp + 1
                            work.[wp] <- FwJoinFold; wp <- wp + 1
                            work.[wp] <- FwType (ot, d + 1); wp <- wp + 1
                | CabiVariant cases ->
                    if cases.Length = 0 || cases.Length > maxCabiVariantCases then err <- Some Inval
                    else
                        let mutable firstIdx = 0
                        while firstIdx < cases.Length && cases.[firstIdx].Payload.IsNone do
                            firstIdx <- firstIdx + 1
                        if firstIdx >= cases.Length then
                            res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                        elif wp + 3 > maxW then err <- Some Overflow
                        else
                            res.[rp] <- [| 0x7Fuy |]; rp <- rp + 1
                            if firstIdx + 1 < cases.Length then
                                work.[wp] <- FwJoinNext (cases, firstIdx + 1, d); wp <- wp + 1
                            work.[wp] <- FwJoinFold; wp <- wp + 1
                            match cases.[firstIdx].Payload with
                            | Some pt -> work.[wp] <- FwType (pt, d + 1); wp <- wp + 1
                            | None -> err <- Some Inval
                | CabiTuple elems ->
                    if elems.Length = 0 || elems.Length > maxCabiRecordFields then err <- Some Inval
                    elif wp + 2 > maxW then err <- Some Overflow
                    else
                        if elems.Length > 1 then
                            work.[wp] <- FwConcatTuple (elems, 1, d); wp <- wp + 1
                        work.[wp] <- FwType (elems.[0], d + 1); wp <- wp + 1
                | CabiRecord fields ->
                    if fields.Length = 0 || fields.Length > maxCabiRecordFields then err <- Some Inval
                    elif wp + 2 > maxW then err <- Some Overflow
                    else
                        if fields.Length > 1 then
                            work.[wp] <- FwConcatRecord (fields, 1, d); wp <- wp + 1
                        work.[wp] <- FwType (fields.[0].Ty, d + 1); wp <- wp + 1
    match err with
    | Some e -> Err e
    | None when rp <> 1 -> Err Inval
    | None -> Ok res.[0]

let private cabiPrimTagToType (tag: byte) : CabiType option =
    match int tag with
    | 0x7F -> Some CabiBool
    | 0x7E -> Some CabiS8
    | 0x7D -> Some CabiU8
    | 0x7C -> Some CabiS16
    | 0x7B -> Some CabiU16
    | 0x7A -> Some CabiS32
    | 0x79 -> Some CabiU32
    | 0x78 -> Some CabiS64
    | 0x77 -> Some CabiU64
    | 0x76 -> Some CabiF32
    | 0x75 -> Some CabiF64
    | 0x74 -> Some CabiChar
    | 0x73 -> Some CabiString
    | _ -> None

let private cabiOptFlatLen (tyOpt: CabiType option) : WasiResult<int> =
    match tyOpt with
    | None -> Ok 0
    | Some t ->
        match cabiFlatType t with
        | Ok fp -> Ok fp.Length
        | Err e -> Err e

let private cabiVariantMaxFlatLen (cases: CabiCase[]) : WasiResult<int> =
    if cases.Length = 0 || cases.Length > maxCabiVariantCases then Err Inval
    else
        let mutable maxPLen = 0
        let mutable i = 0
        let mutable err : WasiErrno option = None
        while i < cases.Length && err.IsNone do
            match cases.[i].Payload with
            | None -> ()
            | Some pt ->
                match cabiFlatType pt with
                | Ok fp ->
                    if fp.Length > maxPLen then maxPLen <- fp.Length
                | Err e -> err <- Some e
            i <- i + 1
        match err with
        | Some e -> Err e
        | None -> Ok maxPLen

type private FlatLiftTask =
    | FlRead of ty: CabiType * depth: int
    | FlWrapTuple of count: int
    | FlWrapRecord of fields: CabiField[]
    | FlWrapOption
    | FlWrapResultOk
    | FlWrapResultErr
    | FlWrapVariant of caseIdx: int
    | FlSetPos of nextPos: int

/// Lift a single typed value from flattened core arguments + linear memory.
/// Zero host recursion; strict bounds, alignment, UTF-8, Unicode scalar, flag checks.
let cabiLiftFlatValue
    (memOpt: (struct (byte[] * int)) option)
    (ty: CabiType)
    (flat: int64[])
    (startPos: int)
    : WasiResult<struct (CabiVal * int)> =
    let work = Array.zeroCreate<FlatLiftTask> maxCabiWorkItems
    let vals = Array.zeroCreate<CabiVal> maxCabiWorkItems
    let mutable wp = 0
    let mutable vp = 0
    let mutable pos = startPos
    let mutable err : WasiErrno option = None
    work.[0] <- FlRead (ty, 0)
    wp <- 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        match work.[wp] with
        | FlWrapTuple count ->
            if vp < count then err <- Some Inval
            else
                let arr = Array.zeroCreate<CabiVal> count
                let mutable i = count - 1
                while i >= 0 do
                    vp <- vp - 1
                    arr.[i] <- vals.[vp]
                    i <- i - 1
                vals.[vp] <- CValTuple arr
                vp <- vp + 1
        | FlWrapRecord fields ->
            let count = fields.Length
            if vp < count then err <- Some Inval
            else
                let arr = Array.zeroCreate<CabiFieldVal> count
                let mutable i = count - 1
                while i >= 0 do
                    vp <- vp - 1
                    arr.[i] <- { Name = fields.[i].Name; Value = vals.[vp] }
                    i <- i - 1
                vals.[vp] <- CValRecord arr
                vp <- vp + 1
        | FlWrapOption ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValOption (Some vals.[vp])
                vp <- vp + 1
        | FlWrapResultOk ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValResultOk (Some vals.[vp])
                vp <- vp + 1
        | FlWrapResultErr ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValResultErr (Some vals.[vp])
                vp <- vp + 1
        | FlWrapVariant caseIdx ->
            if vp < 1 then err <- Some Inval
            else
                vp <- vp - 1
                vals.[vp] <- CValVariant (caseIdx, Some vals.[vp])
                vp <- vp + 1
        | FlSetPos nextPos ->
            if nextPos < 0 || nextPos > flat.Length then err <- Some Inval
            else pos <- nextPos
        | FlRead (t, d) ->
            if d > maxCabiDepth then err <- Some Inval
            elif vp >= maxCabiWorkItems then err <- Some NoSpc
            else
                match t with
                | CabiBool ->
                    if pos >= flat.Length then err <- Some Inval
                    else
                        let v = uint32 flat.[pos]
                        pos <- pos + 1
                        if v = 0u then vals.[vp] <- CValBool false; vp <- vp + 1
                        elif v = 1u then vals.[vp] <- CValBool true; vp <- vp + 1
                        else err <- Some Inval
                | CabiU8 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValU8 (byte (uint32 flat.[pos] &&& 0xFFu)); pos <- pos + 1; vp <- vp + 1
                | CabiS8 ->
                    if pos >= flat.Length then err <- Some Inval
                    else
                        let raw = int (uint32 flat.[pos] &&& 0xFFu)
                        let sv = if raw >= 128 then raw - 256 else raw
                        vals.[vp] <- CValS8 sv; pos <- pos + 1; vp <- vp + 1
                | CabiU16 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValU16 (int (uint32 flat.[pos] &&& 0xFFFFu)); pos <- pos + 1; vp <- vp + 1
                | CabiS16 ->
                    if pos >= flat.Length then err <- Some Inval
                    else
                        let raw = int (uint32 flat.[pos] &&& 0xFFFFu)
                        let sv = if raw >= 32768 then raw - 65536 else raw
                        vals.[vp] <- CValS16 sv; pos <- pos + 1; vp <- vp + 1
                | CabiU32 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValU32 (uint32 flat.[pos]); pos <- pos + 1; vp <- vp + 1
                | CabiS32 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValS32 (int (uint32 flat.[pos])); pos <- pos + 1; vp <- vp + 1
                | CabiU64 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValU64 (uint64 flat.[pos]); pos <- pos + 1; vp <- vp + 1
                | CabiS64 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValS64 flat.[pos]; pos <- pos + 1; vp <- vp + 1
                | CabiF32 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValF32 (canonicalizeF32Bits (uint32 flat.[pos])); pos <- pos + 1; vp <- vp + 1
                | CabiF64 ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValF64 (canonicalizeF64Bits (uint64 flat.[pos])); pos <- pos + 1; vp <- vp + 1
                | CabiOwn _ ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValOwn (int (uint32 flat.[pos])); pos <- pos + 1; vp <- vp + 1
                | CabiBorrow _ ->
                    if pos >= flat.Length then err <- Some Inval
                    else vals.[vp] <- CValBorrow (int (uint32 flat.[pos])); pos <- pos + 1; vp <- vp + 1
                | CabiChar ->
                    if pos >= flat.Length then err <- Some Inval
                    else
                        let cp = uint32 flat.[pos]
                        pos <- pos + 1
                        if not (isValidUnicodeScalar cp) then err <- Some Inval
                        else vals.[vp] <- CValChar cp; vp <- vp + 1
                | CabiEnum labels ->
                    if pos >= flat.Length || labels.Length = 0 || labels.Length > maxCabiEnumCases then err <- Some Inval
                    else
                        let tag = uint32 flat.[pos]
                        pos <- pos + 1
                        if uint64 tag >= uint64 labels.Length then err <- Some Inval
                        else vals.[vp] <- CValEnum (int tag); vp <- vp + 1
                | CabiFlags labels ->
                    if labels.Length <= 0 || labels.Length > maxCabiFlags then err <- Some Inval
                    elif labels.Length <= 32 then
                        if pos >= flat.Length then err <- Some Inval
                        else
                            let raw = uint64 (uint32 flat.[pos])
                            pos <- pos + 1
                            if (raw &&& (~~~(cabiFlagsMask labels.Length))) <> 0UL then err <- Some Inval
                            else vals.[vp] <- CValFlags raw; vp <- vp + 1
                    else
                        if pos + 1 >= flat.Length then err <- Some Inval
                        else
                            let lo = uint64 (uint32 flat.[pos])
                            let hi = uint64 (uint32 flat.[pos + 1])
                            pos <- pos + 2
                            let raw = lo ||| (hi <<< 32)
                            if (raw &&& (~~~(cabiFlagsMask labels.Length))) <> 0UL then err <- Some Inval
                            else vals.[vp] <- CValFlags raw; vp <- vp + 1
                | CabiString ->
                    if pos + 1 >= flat.Length then err <- Some Inval
                    else
                        match memOpt with
                        | None -> err <- Some Inval
                        | Some (struct (mem, memLen)) ->
                            let ptrU = uint64 (uint32 flat.[pos])
                            let lenU = uint64 (uint32 flat.[pos + 1])
                            pos <- pos + 2
                            if lenU > uint64 maxUtf8Bytes then err <- Some NoSpc
                            elif ptrU + lenU > uint64 memLen then err <- Some Fault
                            else
                                match decodeUtf8Strict mem (int ptrU) (int lenU) with
                                | Err e -> err <- Some e
                                | Ok s -> vals.[vp] <- CValString s; vp <- vp + 1
                | CabiList elem ->
                    if pos + 1 >= flat.Length then err <- Some Inval
                    else
                        match memOpt with
                        | None -> err <- Some Inval
                        | Some (struct (mem, memLen)) ->
                            let ptrU = uint64 (uint32 flat.[pos])
                            let cntU = uint64 (uint32 flat.[pos + 1])
                            pos <- pos + 2
                            if cntU > uint64 maxListElems then err <- Some NoSpc
                            else
                                match cabiLayout elem with
                                | Err e -> err <- Some e
                                | Ok (struct (ea, esz)) ->
                                    let cnt = int cntU
                                    if cnt = 0 then
                                        if ptrU > uint64 memLen then err <- Some Fault
                                        else vals.[vp] <- CValList [||]; vp <- vp + 1
                                    elif (ptrU % uint64 ea) <> 0UL then err <- Some Inval
                                    elif int64 ptrU + int64 cntU * int64 esz > int64 memLen then err <- Some Fault
                                    else
                                        let arr = Array.zeroCreate<CabiVal> cnt
                                        let mutable i = 0
                                        while i < cnt && err.IsNone do
                                            let eOff = int (int64 ptrU + int64 i * int64 esz)
                                            match cabiLift mem memLen elem eOff with
                                            | Ok ev -> arr.[i] <- ev
                                            | Err e -> err <- Some e
                                            i <- i + 1
                                        if err.IsNone then
                                            vals.[vp] <- CValList arr; vp <- vp + 1
                | CabiTuple elems ->
                    if elems.Length = 0 || elems.Length > maxCabiRecordFields || wp + 1 + elems.Length > maxCabiWorkItems then
                        err <- Some Inval
                    else
                        work.[wp] <- FlWrapTuple elems.Length; wp <- wp + 1
                        for i = elems.Length - 1 downto 0 do
                            work.[wp] <- FlRead (elems.[i], d + 1); wp <- wp + 1
                | CabiOption inner ->
                    match cabiFlatType inner with
                    | Err e -> err <- Some e
                    | Ok innerFlat ->
                        let pLen = innerFlat.Length
                        if pos + 1 + pLen > flat.Length then err <- Some Inval
                        else
                            let tag = uint32 flat.[pos]
                            let endPos = pos + 1 + pLen
                            if tag = 0u then
                                pos <- endPos
                                vals.[vp] <- CValOption None
                                vp <- vp + 1
                            elif tag = 1u then
                                if wp + 3 > maxCabiWorkItems then err <- Some NoSpc
                                else
                                    pos <- pos + 1
                                    work.[wp] <- FlSetPos endPos; wp <- wp + 1
                                    work.[wp] <- FlWrapOption; wp <- wp + 1
                                    work.[wp] <- FlRead (inner, d + 1); wp <- wp + 1
                            else err <- Some Inval
                | CabiResult (okT, errT) ->
                    match cabiOptFlatLen okT, cabiOptFlatLen errT with
                    | Err e, _ | _, Err e -> err <- Some e
                    | Ok okLen, Ok errLen ->
                        let maxPLen = max okLen errLen
                        if pos + 1 + maxPLen > flat.Length then err <- Some Inval
                        else
                            let tag = uint32 flat.[pos]
                            let endPos = pos + 1 + maxPLen
                            if tag = 0u then
                                match okT with
                                | None ->
                                    pos <- endPos
                                    vals.[vp] <- CValResultOk None
                                    vp <- vp + 1
                                | Some ot ->
                                    if wp + 3 > maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        pos <- pos + 1
                                        work.[wp] <- FlSetPos endPos; wp <- wp + 1
                                        work.[wp] <- FlWrapResultOk; wp <- wp + 1
                                        work.[wp] <- FlRead (ot, d + 1); wp <- wp + 1
                            elif tag = 1u then
                                match errT with
                                | None ->
                                    pos <- endPos
                                    vals.[vp] <- CValResultErr None
                                    vp <- vp + 1
                                | Some et ->
                                    if wp + 3 > maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        pos <- pos + 1
                                        work.[wp] <- FlSetPos endPos; wp <- wp + 1
                                        work.[wp] <- FlWrapResultErr; wp <- wp + 1
                                        work.[wp] <- FlRead (et, d + 1); wp <- wp + 1
                            else err <- Some Inval
                | CabiVariant cases ->
                    match cabiVariantMaxFlatLen cases with
                    | Err e -> err <- Some e
                    | Ok maxPLen ->
                        if pos + 1 + maxPLen > flat.Length then err <- Some Inval
                        else
                            let tag = uint32 flat.[pos]
                            let endPos = pos + 1 + maxPLen
                            if uint64 tag >= uint64 cases.Length then err <- Some Inval
                            else
                                let ci = int tag
                                match cases.[ci].Payload with
                                | None ->
                                    pos <- endPos
                                    vals.[vp] <- CValVariant (ci, None)
                                    vp <- vp + 1
                                | Some pt ->
                                    if wp + 3 > maxCabiWorkItems then err <- Some NoSpc
                                    else
                                        pos <- pos + 1
                                        work.[wp] <- FlSetPos endPos; wp <- wp + 1
                                        work.[wp] <- FlWrapVariant ci; wp <- wp + 1
                                        work.[wp] <- FlRead (pt, d + 1); wp <- wp + 1
                | CabiRecord fields ->
                    if fields.Length = 0 || fields.Length > maxCabiRecordFields || wp + 1 + fields.Length > maxCabiWorkItems then
                        err <- Some Inval
                    else
                        work.[wp] <- FlWrapRecord fields; wp <- wp + 1
                        for i = fields.Length - 1 downto 0 do
                            work.[wp] <- FlRead (fields.[i].Ty, d + 1); wp <- wp + 1
    match err with
    | Some e -> Err e
    | None when vp <> 1 -> Err Inval
    | None -> Ok (struct (vals.[0], pos))

type private FlatLowerTask =
    | FlwLower of ty: CabiType * value: CabiVal * depth: int
    | FlwPadTo of targetPos: int

/// Lower a single typed value into flattened core arguments + linear memory.
/// Zero host recursion; clean `Err Inval` if memory or cabi_realloc is missing.
let cabiLowerFlatValue
    (allocOpt: CabiAlloc option)
    (memOpt: (struct (byte[] * int)) option)
    (ty: CabiType)
    (value: CabiVal)
    (outFlat: int64[])
    (startPos: int)
    : WasiResult<int> =
    let work = Array.zeroCreate<FlatLowerTask> maxCabiWorkItems
    let mutable wp = 0
    let mutable pos = startPos
    let mutable curMemLen =
        match memOpt with
        | Some (struct (_, ml)) -> ml
        | None -> 0
    let mutable err : WasiErrno option = None
    work.[0] <- FlwLower (ty, value, 0)
    wp <- 1
    while wp > 0 && err.IsNone do
        wp <- wp - 1
        match work.[wp] with
        | FlwPadTo targetPos ->
            if targetPos < pos || targetPos > outFlat.Length then err <- Some Inval
            else
                while pos < targetPos do
                    outFlat.[pos] <- 0L
                    pos <- pos + 1
        | FlwLower (itemTy, itemVal, itemDepth) ->
          if itemDepth > maxCabiDepth then err <- Some Inval
          else
            match itemTy, itemVal with
            | CabiBool, CValBool b ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- (if b then 1L else 0L); pos <- pos + 1
            | CabiU8, CValU8 b ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 b; pos <- pos + 1
            | CabiS8, CValS8 sv ->
                if pos >= outFlat.Length || sv < -128 || sv > 127 then err <- Some Inval
                else outFlat.[pos] <- int64 sv; pos <- pos + 1
            | CabiU16, CValU16 uv ->
                if pos >= outFlat.Length || uv < 0 || uv > 65535 then err <- Some Inval
                else outFlat.[pos] <- int64 uv; pos <- pos + 1
            | CabiS16, CValS16 sv ->
                if pos >= outFlat.Length || sv < -32768 || sv > 32767 then err <- Some Inval
                else outFlat.[pos] <- int64 sv; pos <- pos + 1
            | CabiU32, CValU32 uv ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 uv; pos <- pos + 1
            | CabiS32, CValS32 sv ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 sv; pos <- pos + 1
            | CabiU64, CValU64 uv ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 uv; pos <- pos + 1
            | CabiS64, CValS64 sv ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- sv; pos <- pos + 1
            | CabiF32, CValF32 bits ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 (uint32 (canonicalizeF32Bits bits)); pos <- pos + 1
            | CabiF64, CValF64 bits ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 (canonicalizeF64Bits bits); pos <- pos + 1
            | CabiOwn _, CValOwn h ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 (uint32 h); pos <- pos + 1
            | CabiBorrow _, CValBorrow h ->
                if pos >= outFlat.Length then err <- Some Inval
                else outFlat.[pos] <- int64 (uint32 h); pos <- pos + 1
            | CabiChar, CValChar cp ->
                if pos >= outFlat.Length || not (isValidUnicodeScalar cp) then err <- Some Inval
                else outFlat.[pos] <- int64 cp; pos <- pos + 1
            | CabiEnum labels, CValEnum ci ->
                if pos >= outFlat.Length || ci < 0 || ci >= labels.Length then err <- Some Inval
                else outFlat.[pos] <- int64 ci; pos <- pos + 1
            | CabiFlags labels, CValFlags bits ->
                if labels.Length <= 0 || labels.Length > maxCabiFlags then err <- Some Inval
                elif (bits &&& (~~~(cabiFlagsMask labels.Length))) <> 0UL then err <- Some Inval
                elif labels.Length <= 32 then
                    if pos >= outFlat.Length then err <- Some Inval
                    else outFlat.[pos] <- int64 (uint32 bits); pos <- pos + 1
                else
                    if pos + 1 >= outFlat.Length then err <- Some Inval
                    else
                        outFlat.[pos] <- int64 (uint32 (bits &&& 0xFFFFFFFFUL))
                        outFlat.[pos + 1] <- int64 (uint32 ((bits >>> 32) &&& 0xFFFFFFFFUL))
                        pos <- pos + 2
            | CabiString, CValString s ->
                if pos + 1 >= outFlat.Length then err <- Some Inval
                else
                    match memOpt, allocOpt with
                    | None, _ | _, None -> err <- Some Inval
                    | Some (struct (mem, _)), Some alloc ->
                        match encodeUtf8Strict s with
                        | Err e -> err <- Some e
                        | Ok bytes ->
                            match alloc.Realloc mem curMemLen 0 0 1 bytes.Length with
                            | Err e -> err <- Some e
                            | Ok allocOff ->
                                curMemLen <- alloc.MemLen curMemLen
                                match cabiAllocValidatePtr curMemLen allocOff 1 bytes.Length with
                                | Err e -> err <- Some e
                                | Ok vOff ->
                                    if bytes.Length > 0 then copyBytes bytes 0 mem vOff bytes.Length
                                    outFlat.[pos] <- int64 (uint32 vOff)
                                    outFlat.[pos + 1] <- int64 (uint32 bytes.Length)
                                    pos <- pos + 2
            | CabiList elem, CValList elems ->
                if pos + 1 >= outFlat.Length then err <- Some Inval
                elif elems.Length > maxListElems then err <- Some NoSpc
                else
                    match memOpt, allocOpt with
                    | None, _ | _, None -> err <- Some Inval
                    | Some (struct (mem, _)), Some alloc ->
                        match cabiLayout elem with
                        | Err e -> err <- Some e
                        | Ok (struct (ea, esz)) ->
                            if elems.Length = 0 then
                                let emptyOff = if ea <= curMemLen then ea else 0
                                outFlat.[pos] <- int64 (uint32 emptyOff)
                                outFlat.[pos + 1] <- 0L
                                pos <- pos + 2
                            else
                                let totalBytes = int64 elems.Length * int64 esz
                                if totalBytes > 0x7FFFFFFFL then err <- Some Fault
                                else
                                    match alloc.Realloc mem curMemLen 0 0 ea (int totalBytes) with
                                    | Err e -> err <- Some e
                                    | Ok allocOff ->
                                        curMemLen <- alloc.MemLen curMemLen
                                        match cabiAllocValidatePtr curMemLen allocOff ea (int totalBytes) with
                                        | Err e -> err <- Some e
                                        | Ok vOff ->
                                            let mutable i = 0
                                            while i < elems.Length && err.IsNone do
                                                let eOff = int (int64 vOff + int64 i * int64 esz)
                                                curMemLen <- alloc.MemLen curMemLen
                                                match cabiLower alloc mem curMemLen elem elems.[i] eOff with
                                                | Ok () -> ()
                                                | Err e -> err <- Some e
                                                i <- i + 1
                                            if err.IsNone then
                                                outFlat.[pos] <- int64 (uint32 vOff)
                                                outFlat.[pos + 1] <- int64 (uint32 elems.Length)
                                                pos <- pos + 2
            | CabiOption inner, CValOption optV ->
                match cabiFlatType inner with
                | Err e -> err <- Some e
                | Ok innerFlat ->
                    let pLen = innerFlat.Length
                    if pos + 1 + pLen > outFlat.Length then err <- Some Inval
                    else
                        let endPos = pos + 1 + pLen
                        match optV with
                        | None ->
                            outFlat.[pos] <- 0L
                            pos <- pos + 1
                            while pos < endPos do
                                outFlat.[pos] <- 0L
                                pos <- pos + 1
                        | Some iv ->
                            if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                            else
                                outFlat.[pos] <- 1L
                                pos <- pos + 1
                                work.[wp] <- FlwPadTo endPos; wp <- wp + 1
                                work.[wp] <- FlwLower (inner, iv, itemDepth + 1); wp <- wp + 1
            | CabiResult (okT, errT), CValResultOk optV ->
                match cabiOptFlatLen okT, cabiOptFlatLen errT with
                | Err e, _ | _, Err e -> err <- Some e
                | Ok okLen, Ok errLen ->
                    let maxPLen = max okLen errLen
                    if pos + 1 + maxPLen > outFlat.Length then err <- Some Inval
                    else
                        let endPos = pos + 1 + maxPLen
                        outFlat.[pos] <- 0L
                        pos <- pos + 1
                        match okT, optV with
                        | None, None ->
                            while pos < endPos do
                                outFlat.[pos] <- 0L
                                pos <- pos + 1
                        | Some ot, Some ov ->
                            if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                            else
                                work.[wp] <- FlwPadTo endPos; wp <- wp + 1
                                work.[wp] <- FlwLower (ot, ov, itemDepth + 1); wp <- wp + 1
                        | _ -> err <- Some Inval
            | CabiResult (okT, errT), CValResultErr optV ->
                match cabiOptFlatLen okT, cabiOptFlatLen errT with
                | Err e, _ | _, Err e -> err <- Some e
                | Ok okLen, Ok errLen ->
                    let maxPLen = max okLen errLen
                    if pos + 1 + maxPLen > outFlat.Length then err <- Some Inval
                    else
                        let endPos = pos + 1 + maxPLen
                        outFlat.[pos] <- 1L
                        pos <- pos + 1
                        match errT, optV with
                        | None, None ->
                            while pos < endPos do
                                outFlat.[pos] <- 0L
                                pos <- pos + 1
                        | Some et, Some ev ->
                            if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                            else
                                work.[wp] <- FlwPadTo endPos; wp <- wp + 1
                                work.[wp] <- FlwLower (et, ev, itemDepth + 1); wp <- wp + 1
                        | _ -> err <- Some Inval
            | CabiVariant cases, CValVariant (caseIdx, payloadOpt) ->
                match cabiVariantMaxFlatLen cases with
                | Err e -> err <- Some e
                | Ok maxPLen ->
                    if caseIdx < 0 || caseIdx >= cases.Length then err <- Some Inval
                    elif pos + 1 + maxPLen > outFlat.Length then err <- Some Inval
                    else
                        let endPos = pos + 1 + maxPLen
                        outFlat.[pos] <- int64 caseIdx
                        pos <- pos + 1
                        match cases.[caseIdx].Payload, payloadOpt with
                        | None, None ->
                            while pos < endPos do
                                outFlat.[pos] <- 0L
                                pos <- pos + 1
                        | Some pt, Some pv ->
                            if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                            else
                                work.[wp] <- FlwPadTo endPos; wp <- wp + 1
                                work.[wp] <- FlwLower (pt, pv, itemDepth + 1); wp <- wp + 1
                        | _ -> err <- Some Inval
            | CabiTuple elems, CValTuple tvals ->
                if tvals.Length <> elems.Length || wp + elems.Length > maxCabiWorkItems then err <- Some Inval
                else
                    for i = elems.Length - 1 downto 0 do
                        work.[wp] <- FlwLower (elems.[i], tvals.[i], itemDepth + 1)
                        wp <- wp + 1
            | CabiRecord fields, CValRecord fvals ->
                if fvals.Length <> fields.Length || wp + fields.Length > maxCabiWorkItems then err <- Some Inval
                else
                    let mutable namesOk = true
                    let mutable ni = 0
                    while ni < fields.Length && namesOk do
                        if fields.[ni].Name <> fvals.[ni].Name then namesOk <- false
                        ni <- ni + 1
                    if not namesOk then err <- Some Inval
                    else
                        for i = fields.Length - 1 downto 0 do
                            work.[wp] <- FlwLower (fields.[i].Ty, fvals.[i].Value, itemDepth + 1)
                            wp <- wp + 1
            | _ -> err <- Some Inval
    match err with
    | Some e -> Err e
    | None -> Ok pos

/// Wrap a linked core Wasm module's `cabi_realloc` export as a CabiAlloc,
/// executing strictly non-recursively on the shared fuel budget.
let private cabiAllocOfLinked
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (instIdx: int)
    (funcIdx: int)
    (remFuelRef: int[])
    (stepsRef: int[])
    : CabiAlloc =
    { Realloc = fun _mem _memLen oldPtr oldSize align newSize ->
        if not (isPow2Align align) || oldPtr < 0 || oldSize < 0 || newSize < 0 then Err Inval
        elif instIdx < 0 || instIdx >= wasmInsts.Length then Err Inval
        elif not (isOwnerLive host wasmInsts.[instIdx].OwnerId) then Err Perm
        else
            let inst = wasmInsts.[instIdx]
            if oldSize > 0 && not (memRangeOk inst.MemLen oldPtr oldSize) then Err Fault
            elif remFuelRef.[0] <= 0 then Err NoSpc
            else
                let args = [| int64 oldPtr; int64 oldSize; int64 align; int64 newSize |]
                match execLinkedEntry host wasmInsts instIdx funcIdx args remFuelRef.[0] false with
                | Err e -> Err e
                | Ok res ->
                    remFuelRef.[0] <- max 0 (remFuelRef.[0] - res.StepsUsed)
                    stepsRef.[0] <- stepsRef.[0] + res.StepsUsed
                    let ptr = int (uint32 res.ReturnValue)
                    if newSize = 0 then
                        if ptr < 0 || ptr > inst.MemLen then Err Fault else Ok ptr
                    else
                        cabiAllocValidatePtr inst.MemLen ptr align newSize
      MemLen = fun fallback ->
        if instIdx >= 0 && instIdx < wasmInsts.Length then wasmInsts.[instIdx].MemLen
        else fallback }

// ============================================================================
// WebAssembly Component Model Binary Parser & Multi-Module Linker (Layer 0x0d)
//
// Preamble: 0x00 0x61 0x73 0x6d 0x0d 0x00 0x01 0x00
// Sections: custom (0), core:module (1), core:instance (2), core:type (3),
//           component (4), instance (5), alias (6), type (7), canon (8),
//           start (9), import (10), export (11).
// Zero host recursion: nested components and core:type definitions use explicit
// bounded stacks; cross-module canon lift/lower executes on one bounded frame
// stack with shared fuel metering and static+runtime cycle detection.
// Fail-closed: rejects malformed LEB128/lengths/truncation, exceeded nesting
// depth, invalid UTF-8 names, bad/forward indices, cycles, and unknown or
// ungranted imports BEFORE executing any instruction.
// ============================================================================

type ComponentExternKind =
    | CompExtCoreModule
    | CompExtFunc
    | CompExtValue
    | CompExtType
    | CompExtComponent
    | CompExtInstance

type ComponentImport = {
    IsInterface: bool
    Name: string
    Kind: ComponentExternKind
    TypeIdx: int
}

type ComponentExport = {
    IsInterface: bool
    Name: string
    Sort: byte
    CoreSort: byte
    Index: int
}

type ComponentCanonOpt =
    | CanonUtf8
    | CanonUtf16
    | CanonCompactUtf16
    | CanonMemory of memIdx: int
    | CanonRealloc of funcIdx: int
    | CanonPostReturn of funcIdx: int

type ComponentCanonKind =
    | CanonLift of coreFuncIdx: int * typeIdx: int
    | CanonLower of funcIdx: int
    | CanonResourceNew of typeIdx: int
    | CanonResourceDrop of typeIdx: int
    | CanonResourceRep of typeIdx: int

type ComponentCanon = {
    Kind: ComponentCanonKind
    Options: ComponentCanonOpt[]
}

type CompValType =
    | CvtPrim of tag: byte
    | CvtTypeIdx of idx: int

type CompFieldDef = {
    FieldName: string
    FieldTy: CompValType
}

type CompCaseDef = {
    CaseName: string
    CasePayload: CompValType option
}

type CompFuncSigDef = {
    Params: CompFieldDef[]
    Result: CompValType option
}

type CompTypeDef =
    | CtDefNone
    | CtDefPrim of tag: byte
    | CtDefFunc of sigDef: CompFuncSigDef
    | CtDefList of elem: CompValType
    | CtDefOption of inner: CompValType
    | CtDefResult of okTy: CompValType option * errTy: CompValType option
    | CtDefTuple of elems: CompValType[]
    | CtDefRecord of fields: CompFieldDef[]
    | CtDefVariant of cases: CompCaseDef[]
    | CtDefEnum of labels: string[]
    | CtDefFlags of labels: string[]
    | CtDefOwn of typeIdx: int
    | CtDefBorrow of typeIdx: int
    | CtDefResource of rep: byte * dtorFuncIdx: int option

type ComponentTypeKind =
    | CompTypePrim of tag: byte
    | CompTypeFunc
    | CompTypeDefined of tag: byte
    | CompTypeResource
    | CompTypeComponent
    | CompTypeInstance

type ComponentType = {
    Kind: ComponentTypeKind
    Def: CompTypeDef
}

type CoreInstArg = {
    Name: string
    InstanceIdx: int
}

type CoreInlineExport = {
    Name: string
    CoreSort: byte
    Index: int
}

type ComponentCoreInstance =
    | CoreInstInstantiate of modIdx: int * args: CoreInstArg[]
    | CoreInstFromExports of exports: CoreInlineExport[]

type ComponentCoreTypeKind =
    | CoreTypeFunc of paramCount: int * resultCount: int
    | CoreTypeModule of declCount: int

type ComponentCoreType = {
    Kind: ComponentCoreTypeKind
}

type CompInstArg = {
    Name: string
    Sort: byte
    CoreSort: byte
    Index: int
}

type CompInlineExport = {
    IsInterface: bool
    Name: string
    Sort: byte
    CoreSort: byte
    Index: int
}

type ComponentInstance =
    | CompInstInstantiate of compIdx: int * args: CompInstArg[]
    | CompInstFromExports of exports: CompInlineExport[]

type ComponentAliasTarget =
    | AliasExport of instIdx: int * name: string
    | AliasCoreExport of coreInstIdx: int * name: string
    | AliasOuter of outerCount: int * index: int

type ComponentAlias = {
    Sort: byte
    CoreSort: byte
    Target: ComponentAliasTarget
}

type ComponentStart = {
    FuncIdx: int
    ArgValueIdxs: int[]
    ResultCount: int
}

type ComponentDecl =
    | DeclCoreModule of modIdx: int
    | DeclCoreInstance of ciIdx: int
    | DeclCoreType of ctIdx: int
    | DeclInstance of instIdx: int
    | DeclAlias of aliasIdx: int
    | DeclType of typeIdx: int
    | DeclCanon of canonIdx: int
    | DeclStart
    | DeclImport of impIdx: int
    | DeclExport of expIdx: int
    | DeclNestedComponent

type ParsedComponent = {
    CoreModules: byte[][]
    Types: ComponentType[]
    Imports: ComponentImport[]
    Exports: ComponentExport[]
    Canons: ComponentCanon[]
    CoreInstances: ComponentCoreInstance[]
    CoreTypes: ComponentCoreType[]
    Instances: ComponentInstance[]
    Aliases: ComponentAlias[]
    Start: ComponentStart option
    RootDecls: ComponentDecl[]
    NestedComponents: byte[][]
    NestedCount: int
    CustomSectionsSkipped: int
    MaxDepthSeen: int
}

/// Detect WebAssembly Component Model binary preamble (layer 0x0d, version 0x0001).
let isComponentBinary (bin: byte[]) : bool =
    bin.Length >= 8
    && bin.[0] = 0x00uy && bin.[1] = 0x61uy && bin.[2] = 0x73uy && bin.[3] = 0x6Duy
    && bin.[4] = 0x0Duy && bin.[5] = 0x00uy && bin.[6] = 0x01uy && bin.[7] = 0x00uy

let private isValidCoreSort (cs: int) : bool =
    cs = 0x00 || cs = 0x01 || cs = 0x02 || cs = 0x03 || cs = 0x10 || cs = 0x11 || cs = 0x12

let private isValidCoreValType (vt: int) : bool =
    vt = 0x7F || vt = 0x7E || vt = 0x7D || vt = 0x7C || vt = 0x7B || vt = 0x70 || vt = 0x6F

let private rdComponentSort (r: Reader) : WasiResult<struct (byte * byte)> =
    match rdU8 r with
    | Err e -> Err e
    | Ok 0x00 ->
        match rdU8 r with
        | Ok cs when isValidCoreSort cs -> Ok (struct (0x00uy, byte cs))
        | _ -> Err Inval
    | Ok s when s >= 0x01 && s <= 0x05 -> Ok (struct (byte s, 0uy))
    | _ -> Err Inval

let private rdComponentName (r: Reader) : WasiResult<struct (bool * string)> =
    match rdU8 r with
    | Ok tag when tag = 0x00 || tag = 0x01 ->
        match rdNameWithLimit r maxComponentNameLen with
        | Err e -> Err e
        | Ok s ->
            if s.Length = 0 then Err Inval
            else Ok (struct (tag = 0x01, s))
    | _ -> Err Inval

let private skipCoreLimits (r: Reader) : WasiResult<unit> =
    match rdU8 r with
    | Ok 0x00 ->
        match rdLebU32 r with
        | Ok _ -> Ok ()
        | Err e -> Err e
    | Ok 0x01 ->
        match rdLebU32 r, rdLebU32 r with
        | Ok minV, Ok maxV when maxV >= minV -> Ok ()
        | _ -> Err Inval
    | _ -> Err Inval

let private skipCoreImportDesc (r: Reader) : WasiResult<unit> =
    match rdU8 r with
    | Ok 0x00 ->
        match rdLebU32 r with
        | Ok _ -> Ok ()
        | Err e -> Err e
    | Ok 0x01 ->
        match rdU8 r with
        | Ok rt when rt = 0x70 || rt = 0x6F -> skipCoreLimits r
        | _ -> Err Inval
    | Ok 0x02 -> skipCoreLimits r
    | Ok 0x03 ->
        match rdU8 r, rdU8 r with
        | Ok vt, Ok mutFlag when isValidCoreValType vt && (mutFlag = 0 || mutFlag = 1) -> Ok ()
        | _ -> Err Inval
    | _ -> Err Inval

/// Parse a core:deftype (0x60 functype or 0x50 moduletype) iteratively using
/// an explicit bounded stack (zero host recursion, maxCoreTypeDepth = 4).
let private parseCoreTypeEntry (r: Reader) : WasiResult<ComponentCoreType> =
    let maxS = maxCoreTypeDepth + 2
    let remDecls = Array.zeroCreate<int> maxS
    let mutable sp = 0
    let mutable err : WasiErrno option = None
    let mutable result : ComponentCoreType option = None

    let parseOneHeader (isTop: bool) : WasiResult<bool> =
        match rdU8 r with
        | Err e -> Err e
        | Ok 0x60 ->
            match rdLebU32 r with
            | Err e -> Err e
            | Ok pCntU when pCntU > 32u -> Err Inval
            | Ok pCntU ->
                let mutable i = 0u
                let mutable pe : WasiErrno option = None
                while i < pCntU && pe.IsNone do
                    match rdU8 r with
                    | Ok vt when isValidCoreValType vt -> ()
                    | _ -> pe <- Some Inval
                    i <- i + 1u
                if pe.IsSome then Err pe.Value
                else
                    match rdLebU32 r with
                    | Err e -> Err e
                    | Ok rCntU when rCntU > 16u -> Err Inval
                    | Ok rCntU ->
                        let mutable j = 0u
                        while j < rCntU && pe.IsNone do
                            match rdU8 r with
                            | Ok vt when isValidCoreValType vt -> ()
                            | _ -> pe <- Some Inval
                            j <- j + 1u
                        if pe.IsSome then Err pe.Value
                        else
                            if isTop then result <- Some { Kind = CoreTypeFunc (int pCntU, int rCntU) }
                            Ok false
        | Ok 0x50 ->
            match rdLebU32 r with
            | Err e -> Err e
            | Ok dCntU when dCntU > 128u -> Err Inval
            | Ok dCntU ->
                if isTop then result <- Some { Kind = CoreTypeModule (int dCntU) }
                if sp >= maxCoreTypeDepth then Err Overflow
                else
                    remDecls.[sp] <- int dCntU
                    sp <- sp + 1
                    Ok true
        | _ -> Err Inval

    match parseOneHeader true with
    | Err e -> Err e
    | Ok _ ->
        while sp > 0 && err.IsNone do
            let top = sp - 1
            if remDecls.[top] <= 0 then
                sp <- sp - 1
            else
                remDecls.[top] <- remDecls.[top] - 1
                match rdU8 r with
                | Err e -> err <- Some e
                | Ok 0x00 -> // core:import
                    match rdNameWithLimit r maxComponentNameLen, rdNameWithLimit r maxComponentNameLen with
                    | Ok _, Ok _ ->
                        match skipCoreImportDesc r with
                        | Ok () -> ()
                        | Err e -> err <- Some e
                    | Err e, _ | _, Err e -> err <- Some e
                | Ok 0x01 -> // nested core:deftype
                    match parseOneHeader false with
                    | Ok _ -> ()
                    | Err e -> err <- Some e
                | Ok 0x02 -> // core:alias
                    match rdU8 r with
                    | Ok cs when isValidCoreSort cs ->
                        match rdU8 r with
                        | Ok 0x00 ->
                            match rdLebU32 r, rdNameWithLimit r maxComponentNameLen with
                            | Ok _, Ok _ -> ()
                            | _ -> err <- Some Inval
                        | Ok 0x02 ->
                            match rdLebU32 r, rdLebU32 r with
                            | Ok ct, Ok _ when ct <= uint32 sp -> ()
                            | _ -> err <- Some Inval
                        | _ -> err <- Some Inval
                    | _ -> err <- Some Inval
                | Ok 0x03 -> // core:export
                    match rdNameWithLimit r maxComponentNameLen with
                    | Ok _ ->
                        match skipCoreImportDesc r with
                        | Ok () -> ()
                        | Err e -> err <- Some e
                    | Err e -> err <- Some e
                | _ -> err <- Some Inval
        match err, result with
        | Some e, _ -> Err e
        | None, Some ct -> Ok ct
        | None, None -> Err Inval

let private parseCoreInstanceEntry (r: Reader) : WasiResult<ComponentCoreInstance> =
    match rdU8 r with
    | Err e -> Err e
    | Ok 0x00 -> // instantiate core module
        match rdLebU32 r, rdLebU32 r with
        | Ok modIdxU, Ok argCntU ->
            if argCntU > 64u then Err Inval
            else
                let cnt = int argCntU
                let args = Array.zeroCreate<CoreInstArg> cnt
                let mutable i = 0
                let mutable err : WasiErrno option = None
                while i < cnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen, rdU8 r, rdLebU32 r with
                    | Ok name, Ok 0x12, Ok instIdxU ->
                        if name.Length = 0 then err <- Some Inval
                        else args.[i] <- { Name = name; InstanceIdx = int instIdxU }
                    | Err e, _, _ -> err <- Some e
                    | _ -> err <- Some Inval
                    i <- i + 1
                match err with
                | Some e -> Err e
                | None -> Ok (CoreInstInstantiate (int modIdxU, args))
        | _ -> Err Inval
    | Ok 0x01 -> // from-exports
        match rdLebU32 r with
        | Err e -> Err e
        | Ok expCntU when expCntU > 64u -> Err Inval
        | Ok expCntU ->
            let cnt = int expCntU
            let exps = Array.zeroCreate<CoreInlineExport> cnt
            let mutable i = 0
            let mutable err : WasiErrno option = None
            while i < cnt && err.IsNone do
                match rdNameWithLimit r maxComponentNameLen, rdU8 r, rdLebU32 r with
                | Ok name, Ok cs, Ok idxU when isValidCoreSort cs ->
                    if name.Length = 0 then err <- Some Inval
                    else exps.[i] <- { Name = name; CoreSort = byte cs; Index = int idxU }
                | Err e, _, _ -> err <- Some e
                | _ -> err <- Some Inval
                i <- i + 1
            match err with
            | Some e -> Err e
            | None -> Ok (CoreInstFromExports exps)
    | _ -> Err Inval

let private parseCompInstanceEntry (r: Reader) : WasiResult<ComponentInstance> =
    match rdU8 r with
    | Err e -> Err e
    | Ok 0x00 -> // instantiate nested component
        match rdLebU32 r, rdLebU32 r with
        | Ok compIdxU, Ok argCntU ->
            if argCntU > 64u then Err Inval
            else
                let cnt = int argCntU
                let args = Array.zeroCreate<CompInstArg> cnt
                let mutable i = 0
                let mutable err : WasiErrno option = None
                while i < cnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen, rdComponentSort r, rdLebU32 r with
                    | Ok name, Ok (struct (s, cs)), Ok idxU ->
                        if name.Length = 0 then err <- Some Inval
                        else args.[i] <- { Name = name; Sort = s; CoreSort = cs; Index = int idxU }
                    | Err e, _, _ | _, Err e, _ -> err <- Some e
                    | _ -> err <- Some Inval
                    i <- i + 1
                match err with
                | Some e -> Err e
                | None -> Ok (CompInstInstantiate (int compIdxU, args))
        | _ -> Err Inval
    | Ok 0x01 -> // from-exports
        match rdLebU32 r with
        | Err e -> Err e
        | Ok expCntU when expCntU > 64u -> Err Inval
        | Ok expCntU ->
            let cnt = int expCntU
            let exps = Array.zeroCreate<CompInlineExport> cnt
            let mutable i = 0
            let mutable err : WasiErrno option = None
            while i < cnt && err.IsNone do
                match rdComponentName r, rdComponentSort r, rdLebU32 r with
                | Ok (struct (isIf, name)), Ok (struct (s, cs)), Ok idxU ->
                    exps.[i] <- { IsInterface = isIf; Name = name; Sort = s; CoreSort = cs; Index = int idxU }
                | Err e, _, _ | _, Err e, _ -> err <- Some e
                | _ -> err <- Some Inval
                i <- i + 1
            match err with
            | Some e -> Err e
            | None -> Ok (CompInstFromExports exps)
    | _ -> Err Inval

let private parseAliasEntry (r: Reader) (curDepth: int) : WasiResult<ComponentAlias> =
    match rdComponentSort r with
    | Err e -> Err e
    | Ok (struct (s, cs)) ->
        match rdU8 r with
        | Ok 0x00 -> // export from component instance (component sort only)
            if s = 0x00uy then Err Inval
            else
                match rdLebU32 r, rdNameWithLimit r maxComponentNameLen with
                | Ok instIdxU, Ok name when name.Length > 0 ->
                    Ok { Sort = s; CoreSort = cs; Target = AliasExport (int instIdxU, name) }
                | Err e, _ | _, Err e -> Err e
                | _ -> Err Inval
        | Ok 0x01 -> // core:export from core instance (core sort only)
            if s <> 0x00uy then Err Inval
            else
                match rdLebU32 r, rdNameWithLimit r maxComponentNameLen with
                | Ok ciIdxU, Ok name when name.Length > 0 ->
                    Ok { Sort = s; CoreSort = cs; Target = AliasCoreExport (int ciIdxU, name) }
                | Err e, _ | _, Err e -> Err e
                | _ -> Err Inval
        | Ok 0x02 -> // outer alias
            match rdLebU32 r, rdLebU32 r with
            | Ok ctU, Ok idxU ->
                if ctU > uint32 curDepth then Err Inval
                else Ok { Sort = s; CoreSort = cs; Target = AliasOuter (int ctU, int idxU) }
            | Err e, _ | _, Err e -> Err e
        | _ -> Err Inval

let private parseValType (r: Reader) : WasiResult<CompValType> =
    match rdU8 r with
    | Err e -> Err e
    | Ok tag ->
        // Primitive value types: 0x73 (string), 0x74 (char), 0x75..0x76 (f32/f64),
        // 0x77..0x7E (s64/u64/s32/u32/s16/u16/s8/u8), 0x7F (bool)
        if tag >= 0x73 && tag <= 0x7F then Ok (CvtPrim (byte tag))
        else
            // Type index (s33 encoded as LEB128 i64)
            r.Pos <- r.Pos - 1
            match rdLebI64 r with
            | Ok v when v >= 0L && v <= 0x7FFFFFFFL -> Ok (CvtTypeIdx (int v))
            | _ -> Err Inval

let private skipValType (r: Reader) : WasiResult<unit> =
    match parseValType r with
    | Ok _ -> Ok ()
    | Err e -> Err e

let private skipExternDesc (r: Reader) : WasiResult<struct (ComponentExternKind * int)> =
    match rdU8 r with
    | Err e -> Err e
    | Ok 0x00 ->
        match rdU8 r, rdLebU32 r with
        | Ok 0x11, Ok idx -> Ok (struct (CompExtCoreModule, int idx))
        | _ -> Err Inval
    | Ok 0x01 ->
        match rdLebU32 r with
        | Ok idx -> Ok (struct (CompExtFunc, int idx))
        | Err e -> Err e
    | Ok 0x02 ->
        match rdU8 r with
        | Ok 0x00 ->
            match rdLebU32 r with
            | Ok idx -> Ok (struct (CompExtValue, int idx))
            | Err e -> Err e
        | Ok 0x01 ->
            match skipValType r with
            | Ok () -> Ok (struct (CompExtValue, 0))
            | Err e -> Err e
        | _ -> Err Inval
    | Ok 0x03 ->
        match rdU8 r with
        | Ok 0x00 ->
            match rdLebU32 r with
            | Ok idx -> Ok (struct (CompExtType, int idx))
            | Err e -> Err e
        | Ok 0x01 -> Ok (struct (CompExtType, 0))
        | _ -> Err Inval
    | Ok 0x04 ->
        match rdLebU32 r with
        | Ok idx -> Ok (struct (CompExtComponent, int idx))
        | Err e -> Err e
    | Ok 0x05 ->
        match rdLebU32 r with
        | Ok idx -> Ok (struct (CompExtInstance, int idx))
        | Err e -> Err e
    | _ -> Err Inval

let private parseCanonOpts (r: Reader) : WasiResult<ComponentCanonOpt[]> =
    match rdLebU32 r with
    | Err e -> Err e
    | Ok cntU ->
        if cntU > 16u then Err Inval
        else
            let cnt = int cntU
            let arr = Array.zeroCreate<ComponentCanonOpt> cnt
            let mutable i = 0
            let mutable err : WasiErrno option = None
            while i < cnt && err.IsNone do
                match rdU8 r with
                | Ok 0x00 -> arr.[i] <- CanonUtf8
                | Ok 0x01 -> arr.[i] <- CanonUtf16
                | Ok 0x02 -> arr.[i] <- CanonCompactUtf16
                | Ok 0x03 ->
                    match rdLebU32 r with
                    | Ok idx -> arr.[i] <- CanonMemory (int idx)
                    | Err e -> err <- Some e
                | Ok 0x04 ->
                    match rdLebU32 r with
                    | Ok idx -> arr.[i] <- CanonRealloc (int idx)
                    | Err e -> err <- Some e
                | Ok 0x05 ->
                    match rdLebU32 r with
                    | Ok idx -> arr.[i] <- CanonPostReturn (int idx)
                    | Err e -> err <- Some e
                | _ -> err <- Some Inval
                i <- i + 1
            match err with
            | Some e -> Err e
            | None -> Ok arr

let private parseComponentTypeEntry (r: Reader) : WasiResult<ComponentType> =
    match rdU8 r with
    | Err e -> Err e
    | Ok tag ->
        if tag >= 0x73 && tag <= 0x7F then
            Ok { Kind = CompTypePrim (byte tag); Def = CtDefPrim (byte tag) }
        elif tag = 0x40 then
            // functype ::= 0x40 paramlist resultlist
            match rdLebU32 r with
            | Err e -> Err e
            | Ok pCntU when pCntU > 32u -> Err Inval
            | Ok pCntU ->
                let pCnt = int pCntU
                let prms = Array.zeroCreate<CompFieldDef> pCnt
                let mutable err : WasiErrno option = None
                let mutable pi = 0
                while pi < pCnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen, parseValType r with
                    | Ok pName, Ok pTy -> prms.[pi] <- { FieldName = pName; FieldTy = pTy }
                    | Err e, _ | _, Err e -> err <- Some e
                    pi <- pi + 1
                if err.IsSome then Err err.Value
                else
                    match rdU8 r with
                    | Ok 0x00 ->
                        match parseValType r with
                        | Ok rTy -> Ok { Kind = CompTypeFunc; Def = CtDefFunc { Params = prms; Result = Some rTy } }
                        | Err e -> Err e
                    | Ok 0x01 ->
                        match rdU8 r with
                        | Ok 0x00 -> Ok { Kind = CompTypeFunc; Def = CtDefFunc { Params = prms; Result = None } }
                        | _ -> Err Inval
                    | _ -> Err Inval
        elif tag = 0x70 then
            // list(valtype)
            match parseValType r with
            | Ok elem -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefList elem }
            | Err e -> Err e
        elif tag = 0x6B then
            // option(valtype)
            match parseValType r with
            | Ok inner -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefOption inner }
            | Err e -> Err e
        elif tag = 0x6A then
            // result(opt(valtype), opt(valtype))
            let mutable err : WasiErrno option = None
            let mutable okTy : CompValType option = None
            let mutable errTy : CompValType option = None
            for k = 0 to 1 do
                if err.IsNone then
                    match rdU8 r with
                    | Ok 0x00 -> ()
                    | Ok 0x01 ->
                        match parseValType r with
                        | Ok vt ->
                            if k = 0 then okTy <- Some vt else errTy <- Some vt
                        | Err e -> err <- Some e
                    | _ -> err <- Some Inval
            match err with
            | Some e -> Err e
            | None -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefResult (okTy, errTy) }
        elif tag = 0x69 then
            // own(typeidx)
            match rdLebU32 r with
            | Ok ti -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefOwn (int ti) }
            | Err e -> Err e
        elif tag = 0x68 then
            // borrow(typeidx)
            match rdLebU32 r with
            | Ok ti -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefBorrow (int ti) }
            | Err e -> Err e
        elif tag = 0x6E then
            // tuple(vec(valtype))
            match rdLebU32 r with
            | Err e -> Err e
            | Ok cntU when cntU > 32u -> Err Inval
            | Ok cntU ->
                let cnt = int cntU
                let elems = Array.zeroCreate<CompValType> cnt
                let mutable err : WasiErrno option = None
                let mutable k = 0
                while k < cnt && err.IsNone do
                    match parseValType r with
                    | Ok vt -> elems.[k] <- vt
                    | Err e -> err <- Some e
                    k <- k + 1
                match err with
                | Some e -> Err e
                | None -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefTuple elems }
        elif tag = 0x72 then
            // record(vec(label, valtype))
            match rdLebU32 r with
            | Err e -> Err e
            | Ok cntU when cntU > 32u -> Err Inval
            | Ok cntU ->
                let cnt = int cntU
                let fields = Array.zeroCreate<CompFieldDef> cnt
                let mutable err : WasiErrno option = None
                let mutable k = 0
                while k < cnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen, parseValType r with
                    | Ok fname, Ok fty -> fields.[k] <- { FieldName = fname; FieldTy = fty }
                    | Err e, _ | _, Err e -> err <- Some e
                    k <- k + 1
                match err with
                | Some e -> Err e
                | None -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefRecord fields }
        elif tag = 0x6D || tag = 0x6C then
            // flags(vec(label)) / enum(vec(label))
            match rdLebU32 r with
            | Err e -> Err e
            | Ok cntU when cntU > 64u -> Err Inval
            | Ok cntU ->
                let cnt = int cntU
                let labels = Array.zeroCreate<string> cnt
                let mutable err : WasiErrno option = None
                let mutable k = 0
                while k < cnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen with
                    | Ok lbl -> labels.[k] <- lbl
                    | Err e -> err <- Some e
                    k <- k + 1
                match err with
                | Some e -> Err e
                | None ->
                    let def = if tag = 0x6D then CtDefFlags labels else CtDefEnum labels
                    Ok { Kind = CompTypeDefined (byte tag); Def = def }
        elif tag = 0x71 then
            // variant(vec(label, opt(valtype), opt(u32)))
            match rdLebU32 r with
            | Err e -> Err e
            | Ok cntU when cntU > 64u -> Err Inval
            | Ok cntU ->
                let cnt = int cntU
                let cases = Array.zeroCreate<CompCaseDef> cnt
                let mutable err : WasiErrno option = None
                let mutable k = 0
                while k < cnt && err.IsNone do
                    match rdNameWithLimit r maxComponentNameLen with
                    | Err e -> err <- Some e
                    | Ok cname ->
                        let mutable payload : CompValType option = None
                        match rdU8 r with
                        | Ok 0x00 -> ()
                        | Ok 0x01 ->
                            match parseValType r with
                            | Ok vt -> payload <- Some vt
                            | Err e -> err <- Some e
                        | _ -> err <- Some Inval
                        if err.IsNone then
                            match rdU8 r with
                            | Ok 0x00 -> ()
                            | Ok 0x01 ->
                                match rdLebU32 r with
                                | Ok _ -> ()
                                | Err e -> err <- Some e
                            | _ -> err <- Some Inval
                        if err.IsNone then
                            cases.[k] <- { CaseName = cname; CasePayload = payload }
                    k <- k + 1
                match err with
                | Some e -> Err e
                | None -> Ok { Kind = CompTypeDefined (byte tag); Def = CtDefVariant cases }
        elif tag = 0x3F then
            // resourcetype ::= 0x3F rep:valtype dtor:opt(funcidx)
            match rdU8 r with
            | Err e -> Err e
            | Ok rep ->
                match rdU8 r with
                | Ok 0x00 -> Ok { Kind = CompTypeResource; Def = CtDefResource (byte rep, None) }
                | Ok 0x01 ->
                    match rdLebU32 r with
                    | Ok dtorIdx -> Ok { Kind = CompTypeResource; Def = CtDefResource (byte rep, Some (int dtorIdx)) }
                    | Err e -> Err e
                | _ -> Err Inval
        else
            Err Inval

/// Parse and structurally validate a WebAssembly Component Model (layer 0x0d) binary.
/// Decodes sections 0..11 (including core:instance 2, core:type 3, instance 5,
/// alias 6, and start 9). Uses explicit bounded stacks (zero host recursion).
let private parseComponentAtDepth (bin: byte[]) (baseDepth: int) : WasiResult<ParsedComponent> =
    if bin.Length > maxComponentBytes then Err NoSpc
    elif not (isComponentBinary bin) then Err Inval
    elif baseDepth < 0 || baseDepth >= maxComponentDepth then Err Overflow
    else
        let stack = Array.zeroCreate<Reader> maxComponentDepth
        let depths = Array.zeroCreate<int> maxComponentDepth
        let startSeen = Array.zeroCreate<bool> maxComponentDepth
        let mutable sp = 0
        stack.[0] <- { Bytes = bin; Pos = 8; Limit = bin.Length }
        depths.[0] <- baseDepth
        startSeen.[0] <- false

        let coreMods = Array.zeroCreate<byte[]> maxComponentCoreModules
        let mutable coreModCount = 0
        let coreInsts = Array.zeroCreate<ComponentCoreInstance> maxComponentCoreInstances
        let mutable coreInstCount = 0
        let coreTypes = Array.zeroCreate<ComponentCoreType> maxComponentCoreTypes
        let mutable coreTypeCount = 0
        let compInsts = Array.zeroCreate<ComponentInstance> maxComponentInstances
        let mutable compInstCount = 0
        let compAliases = Array.zeroCreate<ComponentAlias> maxComponentAliases
        let mutable aliasCount = 0
        let compTypes = Array.zeroCreate<ComponentType> maxComponentTypes
        let mutable typeCount = 0
        let compImports = Array.zeroCreate<ComponentImport> maxComponentImports
        let mutable importCount = 0
        let compExports = Array.zeroCreate<ComponentExport> maxComponentExports
        let mutable exportCount = 0
        let compCanons = Array.zeroCreate<ComponentCanon> maxComponentCanons
        let mutable canonCount = 0
        let mutable rootStart : ComponentStart option = None
        let rootDecls = Array.zeroCreate<ComponentDecl> maxComponentDecls
        let mutable declCount = 0
        let nestedBins = Array.zeroCreate<byte[]> maxNestedComponents
        let mutable nestedBinCount = 0
        let mutable nestedCount = 0
        let mutable customSkipped = 0
        let mutable customBytesTotal = 0L
        let mutable sectionCount = 0
        let mutable maxDepthSeen = baseDepth
        let mutable parseErr : WasiErrno option = None

        let addDecl (d: ComponentDecl) =
            if declCount >= maxComponentDecls then parseErr <- Some NoSpc
            else
                rootDecls.[declCount] <- d
                declCount <- declCount + 1

        while sp >= 0 && parseErr.IsNone do
            let r = stack.[sp]
            let depth = depths.[sp]
            if r.Pos >= r.Limit then
                sp <- sp - 1
            else
                sectionCount <- sectionCount + 1
                if sectionCount > maxComponentSections then
                    parseErr <- Some NoSpc
                else
                    match rdU8 r, rdLebU32 r with
                    | Err e, _ | _, Err e -> parseErr <- Some e
                    | Ok secId, Ok secLenU ->
                        if int64 r.Pos + int64 secLenU > int64 r.Limit then
                            parseErr <- Some Inval
                        else
                            let secStart = r.Pos
                            let secLen = int secLenU
                            let secEnd = secStart + secLen
                            let sr = { Bytes = r.Bytes; Pos = secStart; Limit = secEnd }
                            r.Pos <- secEnd
                            match secId with
                            | 0 -> // Custom section (bounded skip with strict UTF-8 name check)
                                customBytesTotal <- customBytesTotal + int64 secLen
                                if customBytesTotal > int64 maxCustomSectionBytes then
                                    parseErr <- Some NoSpc
                                else
                                    match rdNameWithLimit sr maxComponentNameLen with
                                    | Err e -> parseErr <- Some e
                                    | Ok _ -> customSkipped <- customSkipped + 1
                            | 1 -> // core:module section
                                if coreModCount >= maxComponentCoreModules then
                                    parseErr <- Some NoSpc
                                elif secLen < 8 then
                                    parseErr <- Some Inval
                                else
                                    let modBytes = sliceBytes r.Bytes secStart secLen
                                    match parseWasmModule modBytes defaultMaxWasmPages with
                                    | Err e -> parseErr <- Some e
                                    | Ok _ ->
                                        let idx = coreModCount
                                        coreMods.[idx] <- modBytes
                                        coreModCount <- coreModCount + 1
                                        if depth = baseDepth then addDecl (DeclCoreModule idx)
                            | 2 -> // core:instance section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 coreInstCount + int64 cntU > int64 maxComponentCoreInstances then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match parseCoreInstanceEntry sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok ci ->
                                                let idx = coreInstCount
                                                coreInsts.[idx] <- ci
                                                coreInstCount <- coreInstCount + 1
                                                if depth = baseDepth then addDecl (DeclCoreInstance idx)
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 3 -> // core:type section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 coreTypeCount + int64 cntU > int64 maxComponentCoreTypes then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match parseCoreTypeEntry sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok ct ->
                                                let idx = coreTypeCount
                                                coreTypes.[idx] <- ct
                                                coreTypeCount <- coreTypeCount + 1
                                                if depth = baseDepth then addDecl (DeclCoreType idx)
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 4 -> // Nested component section
                                if depth + 1 >= maxComponentDepth then
                                    parseErr <- Some Overflow
                                elif secLen < 8 then
                                    parseErr <- Some Inval
                                else
                                    let nb = r.Bytes
                                    if nb.[secStart] <> 0x00uy || nb.[secStart + 1] <> 0x61uy
                                       || nb.[secStart + 2] <> 0x73uy || nb.[secStart + 3] <> 0x6Duy
                                       || nb.[secStart + 4] <> 0x0Duy || nb.[secStart + 5] <> 0x00uy
                                       || nb.[secStart + 6] <> 0x01uy || nb.[secStart + 7] <> 0x00uy then
                                        parseErr <- Some Inval
                                    else
                                        if depth = baseDepth then
                                            if nestedBinCount >= maxNestedComponents then
                                                parseErr <- Some NoSpc
                                            else
                                                nestedBins.[nestedBinCount] <- sliceBytes nb secStart secLen
                                                nestedBinCount <- nestedBinCount + 1
                                                addDecl DeclNestedComponent
                                        if parseErr.IsNone then
                                            sp <- sp + 1
                                            stack.[sp] <- { Bytes = nb; Pos = secStart + 8; Limit = secEnd }
                                            depths.[sp] <- depth + 1
                                            startSeen.[sp] <- false
                                            nestedCount <- nestedCount + 1
                                            if depth + 1 > maxDepthSeen then maxDepthSeen <- depth + 1
                            | 5 -> // instance section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 compInstCount + int64 cntU > int64 maxComponentInstances then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match parseCompInstanceEntry sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok ci ->
                                                let idx = compInstCount
                                                compInsts.[idx] <- ci
                                                compInstCount <- compInstCount + 1
                                                if depth = baseDepth then addDecl (DeclInstance idx)
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 6 -> // alias section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 aliasCount + int64 cntU > int64 maxComponentAliases then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match parseAliasEntry sr depth with
                                            | Err e -> parseErr <- Some e
                                            | Ok al ->
                                                let idx = aliasCount
                                                compAliases.[idx] <- al
                                                aliasCount <- aliasCount + 1
                                                if depth = baseDepth then addDecl (DeclAlias idx)
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 7 -> // Type section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 typeCount + int64 cntU > int64 maxComponentTypes then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match parseComponentTypeEntry sr with
                                            | Err e -> parseErr <- Some e
                                            | Ok ct ->
                                                let idx = typeCount
                                                compTypes.[idx] <- ct
                                                typeCount <- typeCount + 1
                                                if depth = baseDepth then addDecl (DeclType idx)
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 8 -> // Canon section (canon lift / canon lower / resource ops)
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 canonCount + int64 cntU > int64 maxComponentCanons then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            let idx = canonCount
                                            match rdU8 sr with
                                            | Ok 0x00 ->
                                                match rdU8 sr with
                                                | Ok 0x00 ->
                                                    match rdLebU32 sr, parseCanonOpts sr, rdLebU32 sr with
                                                    | Ok coreFn, Ok opts, Ok tIdx ->
                                                        compCanons.[idx] <- { Kind = CanonLift (int coreFn, int tIdx); Options = opts }
                                                        canonCount <- canonCount + 1
                                                        if depth = baseDepth then addDecl (DeclCanon idx)
                                                    | _ -> parseErr <- Some Inval
                                                | _ -> parseErr <- Some Inval
                                            | Ok 0x01 ->
                                                match rdU8 sr with
                                                | Ok 0x00 ->
                                                    match rdLebU32 sr, parseCanonOpts sr with
                                                    | Ok fnIdx, Ok opts ->
                                                        compCanons.[idx] <- { Kind = CanonLower (int fnIdx); Options = opts }
                                                        canonCount <- canonCount + 1
                                                        if depth = baseDepth then addDecl (DeclCanon idx)
                                                    | _ -> parseErr <- Some Inval
                                                | _ -> parseErr <- Some Inval
                                            | Ok 0x02 ->
                                                match rdLebU32 sr with
                                                | Ok tIdx ->
                                                    compCanons.[idx] <- { Kind = CanonResourceNew (int tIdx); Options = [||] }
                                                    canonCount <- canonCount + 1
                                                    if depth = baseDepth then addDecl (DeclCanon idx)
                                                | Err e -> parseErr <- Some e
                                            | Ok 0x03 ->
                                                match rdLebU32 sr with
                                                | Ok tIdx ->
                                                    compCanons.[idx] <- { Kind = CanonResourceDrop (int tIdx); Options = [||] }
                                                    canonCount <- canonCount + 1
                                                    if depth = baseDepth then addDecl (DeclCanon idx)
                                                | Err e -> parseErr <- Some e
                                            | Ok 0x04 ->
                                                match rdLebU32 sr with
                                                | Ok tIdx ->
                                                    compCanons.[idx] <- { Kind = CanonResourceRep (int tIdx); Options = [||] }
                                                    canonCount <- canonCount + 1
                                                    if depth = baseDepth then addDecl (DeclCanon idx)
                                                | Err e -> parseErr <- Some e
                                            | _ -> parseErr <- Some Inval
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 9 -> // start section (single start definition per component)
                                if startSeen.[sp] then
                                    parseErr <- Some Inval
                                else
                                    startSeen.[sp] <- true
                                    match rdLebU32 sr, rdLebU32 sr with
                                    | Ok fnIdxU, Ok argCntU when argCntU <= 32u ->
                                        let aCnt = int argCntU
                                        let argIdxs = Array.zeroCreate<int> aCnt
                                        let mutable ai = 0
                                        while ai < aCnt && parseErr.IsNone do
                                            match rdLebU32 sr with
                                            | Ok vIdxU -> argIdxs.[ai] <- int vIdxU
                                            | Err e -> parseErr <- Some e
                                            ai <- ai + 1
                                        if parseErr.IsNone then
                                            match rdLebU32 sr with
                                            | Ok resCntU when resCntU <= 16u ->
                                                if sr.Pos <> sr.Limit then parseErr <- Some Inval
                                                elif depth = baseDepth then
                                                    rootStart <- Some { FuncIdx = int fnIdxU; ArgValueIdxs = argIdxs; ResultCount = int resCntU }
                                                    addDecl DeclStart
                                            | _ -> parseErr <- Some Inval
                                    | _ -> parseErr <- Some Inval
                            | 10 -> // Import section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 importCount + int64 cntU > int64 maxComponentImports then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match rdComponentName sr, skipExternDesc sr with
                                            | Ok (struct (isIf, name)), Ok (struct (kind, tIdx)) ->
                                                let idx = importCount
                                                compImports.[idx] <- { IsInterface = isIf; Name = name; Kind = kind; TypeIdx = tIdx }
                                                importCount <- importCount + 1
                                                if depth = baseDepth then addDecl (DeclImport idx)
                                            | _ -> parseErr <- Some Inval
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | 11 -> // Export section
                                match rdLebU32 sr with
                                | Err e -> parseErr <- Some e
                                | Ok cntU ->
                                    if int64 exportCount + int64 cntU > int64 maxComponentExports then
                                        parseErr <- Some NoSpc
                                    else
                                        let cnt = int cntU
                                        let mutable i = 0
                                        while i < cnt && parseErr.IsNone do
                                            match rdComponentName sr, rdU8 sr with
                                            | Ok (struct (isIf, name)), Ok sort ->
                                                let mutable coreSort = 0uy
                                                let mutable sortOk = true
                                                if sort = 0x00 then
                                                    match rdU8 sr with
                                                    | Ok cs when isValidCoreSort cs -> coreSort <- byte cs
                                                    | _ -> sortOk <- false
                                                elif sort > 0x05 then
                                                    sortOk <- false
                                                if not sortOk then parseErr <- Some Inval
                                                else
                                                    match rdLebU32 sr, rdU8 sr with
                                                    | Ok idxU, Ok optDesc ->
                                                        let eIdx = exportCount
                                                        if optDesc = 0x00 then
                                                            compExports.[eIdx] <- { IsInterface = isIf; Name = name; Sort = byte sort; CoreSort = coreSort; Index = int idxU }
                                                            exportCount <- exportCount + 1
                                                            if depth = baseDepth then addDecl (DeclExport eIdx)
                                                        elif optDesc = 0x01 then
                                                            match skipExternDesc sr with
                                                            | Ok _ ->
                                                                compExports.[eIdx] <- { IsInterface = isIf; Name = name; Sort = byte sort; CoreSort = coreSort; Index = int idxU }
                                                                exportCount <- exportCount + 1
                                                                if depth = baseDepth then addDecl (DeclExport eIdx)
                                                            | Err e -> parseErr <- Some e
                                                        else parseErr <- Some Inval
                                                    | _ -> parseErr <- Some Inval
                                            | _ -> parseErr <- Some Inval
                                            i <- i + 1
                                        if parseErr.IsNone && sr.Pos <> sr.Limit then
                                            parseErr <- Some Inval
                            | _ ->
                                parseErr <- Some Inval

        match parseErr with
        | Some e -> Err e
        | None ->
            Ok { CoreModules = Array.sub coreMods 0 coreModCount
                 Types = Array.sub compTypes 0 typeCount
                 Imports = Array.sub compImports 0 importCount
                 Exports = Array.sub compExports 0 exportCount
                 Canons = Array.sub compCanons 0 canonCount
                 CoreInstances = Array.sub coreInsts 0 coreInstCount
                 CoreTypes = Array.sub coreTypes 0 coreTypeCount
                 Instances = Array.sub compInsts 0 compInstCount
                 Aliases = Array.sub compAliases 0 aliasCount
                 Start = rootStart
                 RootDecls = Array.sub rootDecls 0 declCount
                 NestedComponents = Array.sub nestedBins 0 nestedBinCount
                 NestedCount = nestedCount
                 CustomSectionsSkipped = customSkipped
                 MaxDepthSeen = maxDepthSeen }

/// Parse and structurally validate a WebAssembly Component Model (layer 0x0d) binary.
/// Decodes sections 0..11 (including core:instance 2, core:type 3, instance 5,
/// alias 6, and start 9). Uses explicit bounded stacks (zero host recursion).
let parseComponent (bin: byte[]) : WasiResult<ParsedComponent> =
    parseComponentAtDepth bin 0

// ============================================================================
// Multi-Module Component Linker & Executor
// (nested component instantiation, outer-alias propagation, per-instance
//  resource ownership, automatic typed canon lift/lower marshaling, start)
// Zero host recursion: nested instantiation uses an explicit LinkFrame stack;
// cross-module typed canon bridges execute on an iterative trampoline.
// ============================================================================

type private CompFuncSig = {
    Params: CabiType[]
    Result: CabiType option
    FlatParams: byte[]
    FlatResult: byte[]
    IsIndirectParams: bool
    IsIndirectResult: bool
    ParamsNeedMem: bool
    ResultNeedMem: bool
    ParamsHaveHandle: bool
    ResultHaveHandle: bool
    ResultHasBorrow: bool
    NeedsMarshal: bool
}

type private CompTypeEntry = {
    CabiTy: CabiType option
    FuncSig: CompFuncSig option
    ResourceId: int
    ResourceDtor: GuestResourceDtor
}

type private LinkedCoreMem = {
    InstIdx: int
    MemIdx: int
}

type private TypedBridge = {
    Sig: CompFuncSig
    CallerOwnerId: int
    CalleeOwnerId: int
    CallerMem: LinkedCoreMem option
    CallerRealloc: (struct (int * int)) option
    CalleeInstIdx: int
    CalleeFuncIdx: int
    CalleeMem: LinkedCoreMem option
    CalleeRealloc: (struct (int * int)) option
    CalleePostReturn: (struct (int * int)) option
}

type private LinkedCompFunc =
    | LCompFuncHost of iface: string * field: string * sigOpt: CompFuncSig option
    | LCompFuncLift of
        instIdx: int *
        funcIdx: int *
        postReturn: (struct (int * int)) option *
        sigOpt: CompFuncSig option *
        memOpt: LinkedCoreMem option *
        reallocOpt: (struct (int * int)) option

type private LinkedCoreFunc =
    | LCoreFuncHost of iface: string * field: string
    | LCoreFuncExport of instIdx: int * funcIdx: int
    | LCoreFuncBridgeExport of instIdx: int * funcIdx: int
    | LCoreFuncLowered of
        compFn: LinkedCompFunc *
        memOpt: LinkedCoreMem option *
        reallocOpt: (struct (int * int)) option
    | LCoreFuncResourceOp of op: ResourceOpKind * ownerId: int * resourceTypeId: int * dtor: GuestResourceDtor

type private LinkedCoreInstance =
    | LCoreInstModule of wasmInstIdx: int
    | LCoreInstFromExports of exports: CoreInlineExport[]

type private LinkedNestedComp = {
    OwnerId: int
    CompTypes: CompTypeEntry[]
    CompFuncs: LinkedCompFunc[]
    CompInstances: LinkedCompInstance[]
    CompValues: int64[]
    Exports: ComponentExport[]
    StartExecuted: bool
    mutable Revoked: bool
}

and private LinkedCompInstance =
    | LCompInstHost of iface: string
    | LCompInstFromExports of exports: CompInlineExport[]
    | LCompInstNested of child: LinkedNestedComp

type LinkedComponent = private {
    Host: Host
    OwnerId: int
    Parsed: ParsedComponent
    WasmInstances: LinkedWasmInst[]
    Bridges: TypedBridge[]
    CoreFuncs: LinkedCoreFunc[]
    CompFuncs: LinkedCompFunc[]
    CompInstances: LinkedCompInstance[]
    CompValues: int64[]
    Exports: ComponentExport[]
    StartExecuted: bool
    mutable Revoked: bool
}

let private emptyCompTypeEntry : CompTypeEntry =
    { CabiTy = None; FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }

let private resolveValTypeFromTable (ctTable: CompTypeEntry[]) (ctCnt: int) (vt: CompValType) : CabiType option =
    match vt with
    | CvtPrim tag -> cabiPrimTagToType tag
    | CvtTypeIdx idx ->
        if idx >= 0 && idx < ctCnt then ctTable.[idx].CabiTy
        else None

let private buildCompFuncSig (ctTable: CompTypeEntry[]) (ctCnt: int) (sigDef: CompFuncSigDef) : CompFuncSig option =
    let pLen = sigDef.Params.Length
    let pTypes = Array.zeroCreate<CabiType> pLen
    let mutable ok = true
    let mutable pi = 0
    while pi < pLen && ok do
        match resolveValTypeFromTable ctTable ctCnt sigDef.Params.[pi].FieldTy with
        | Some ct -> pTypes.[pi] <- ct
        | None -> ok <- false
        pi <- pi + 1
    let mutable rTypeOpt : CabiType option = None
    if ok then
        match sigDef.Result with
        | None -> ()
        | Some rvt ->
            match resolveValTypeFromTable ctTable ctCnt rvt with
            | Some rt -> rTypeOpt <- Some rt
            | None -> ok <- false
    if not ok then None
    else
        let flatPBuf = Array.zeroCreate<byte> 128
        let mutable fpLen = 0
        let mutable pNeedsMem = false
        let mutable pHasHandle = false
        for i = 0 to pLen - 1 do
            if not pNeedsMem && cabiNeedsMem pTypes.[i] then pNeedsMem <- true
            if not pHasHandle && cabiHasHandle pTypes.[i] then pHasHandle <- true
            if ok then
                match cabiFlatType pTypes.[i] with
                | Err _ -> ok <- false
                | Ok fp ->
                    if fpLen + fp.Length > flatPBuf.Length then ok <- false
                    else
                        copyBytes fp 0 flatPBuf fpLen fp.Length
                        fpLen <- fpLen + fp.Length
        let mutable flatR : byte[] = [||]
        let mutable rNeedsMem = false
        let mutable rHasHandle = false
        let mutable rHasBorrow = false
        if ok then
            match rTypeOpt with
            | None -> ()
            | Some rt ->
                rNeedsMem <- cabiNeedsMem rt
                rHasHandle <- cabiHasHandle rt
                rHasBorrow <- cabiHasBorrow rt
                match cabiFlatType rt with
                | Err _ -> ok <- false
                | Ok fr -> flatR <- fr
        if not ok then None
        else
            let flatParams = sliceBytes flatPBuf 0 fpLen
            let isIndirectParams = flatParams.Length > 16
            let isIndirectResult = flatR.Length > 1
            let needsMarshal = pNeedsMem || rNeedsMem || pHasHandle || rHasHandle || isIndirectParams || isIndirectResult
            Some { Params = pTypes
                   Result = rTypeOpt
                   FlatParams = flatParams
                   FlatResult = flatR
                   IsIndirectParams = isIndirectParams
                   IsIndirectResult = isIndirectResult
                   ParamsNeedMem = pNeedsMem
                   ResultNeedMem = rNeedsMem
                   ParamsHaveHandle = pHasHandle
                   ResultHaveHandle = rHasHandle
                   ResultHasBorrow = rHasBorrow
                   NeedsMarshal = needsMarshal }

let private resolveCompTypeDef (ctTable: CompTypeEntry[]) (ctCnt: int) (def: CompTypeDef) : CompTypeEntry =
    match def with
    | CtDefNone | CtDefResource _ -> emptyCompTypeEntry
    | CtDefOwn targetTypeIdx ->
        if targetTypeIdx >= 0 && targetTypeIdx < ctCnt && ctTable.[targetTypeIdx].ResourceId > 0 then
            let rid = ctTable.[targetTypeIdx].ResourceId
            { CabiTy = Some (CabiOwn rid); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
        else emptyCompTypeEntry
    | CtDefBorrow targetTypeIdx ->
        if targetTypeIdx >= 0 && targetTypeIdx < ctCnt && ctTable.[targetTypeIdx].ResourceId > 0 then
            let rid = ctTable.[targetTypeIdx].ResourceId
            { CabiTy = Some (CabiBorrow rid); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
        else emptyCompTypeEntry
    | CtDefPrim tag ->
        { CabiTy = cabiPrimTagToType tag; FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
    | CtDefFunc sigDef ->
        { CabiTy = None; FuncSig = buildCompFuncSig ctTable ctCnt sigDef; ResourceId = 0; ResourceDtor = ResDtorNone }
    | CtDefList elem ->
        match resolveValTypeFromTable ctTable ctCnt elem with
        | Some et -> { CabiTy = Some (CabiList et); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
        | None -> emptyCompTypeEntry
    | CtDefOption inner ->
        match resolveValTypeFromTable ctTable ctCnt inner with
        | Some it -> { CabiTy = Some (CabiOption it); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
        | None -> emptyCompTypeEntry
    | CtDefResult (okVt, errVt) ->
        let mutable ok = true
        let okT =
            match okVt with
            | None -> None
            | Some vt ->
                match resolveValTypeFromTable ctTable ctCnt vt with
                | Some t -> Some t
                | None -> ok <- false; None
        let errT =
            match errVt with
            | None -> None
            | Some vt ->
                match resolveValTypeFromTable ctTable ctCnt vt with
                | Some t -> Some t
                | None -> ok <- false; None
        if ok then { CabiTy = Some (CabiResult (okT, errT)); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
        else emptyCompTypeEntry
    | CtDefTuple elems ->
        if elems.Length = 0 || elems.Length > maxCabiRecordFields then emptyCompTypeEntry
        else
            let arr = Array.zeroCreate<CabiType> elems.Length
            let mutable ok = true
            let mutable i = 0
            while i < elems.Length && ok do
                match resolveValTypeFromTable ctTable ctCnt elems.[i] with
                | Some t -> arr.[i] <- t
                | None -> ok <- false
                i <- i + 1
            if ok then { CabiTy = Some (CabiTuple arr); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
            else emptyCompTypeEntry
    | CtDefRecord fields ->
        if fields.Length = 0 || fields.Length > maxCabiRecordFields then emptyCompTypeEntry
        else
            let arr = Array.zeroCreate<CabiField> fields.Length
            let mutable ok = true
            let mutable i = 0
            while i < fields.Length && ok do
                match resolveValTypeFromTable ctTable ctCnt fields.[i].FieldTy with
                | Some t -> arr.[i] <- { Name = fields.[i].FieldName; Ty = t }
                | None -> ok <- false
                i <- i + 1
            if ok then { CabiTy = Some (CabiRecord arr); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
            else emptyCompTypeEntry
    | CtDefVariant cases ->
        if cases.Length = 0 || cases.Length > maxCabiVariantCases then emptyCompTypeEntry
        else
            let arr = Array.zeroCreate<CabiCase> cases.Length
            let mutable ok = true
            let mutable i = 0
            while i < cases.Length && ok do
                match cases.[i].CasePayload with
                | None -> arr.[i] <- { Name = cases.[i].CaseName; Payload = None }
                | Some vt ->
                    match resolveValTypeFromTable ctTable ctCnt vt with
                    | Some pt -> arr.[i] <- { Name = cases.[i].CaseName; Payload = Some pt }
                    | None -> ok <- false
                i <- i + 1
            if ok then { CabiTy = Some (CabiVariant arr); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
            else emptyCompTypeEntry
    | CtDefEnum labels ->
        if labels.Length = 0 || labels.Length > maxCabiEnumCases then emptyCompTypeEntry
        else { CabiTy = Some (CabiEnum labels); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }
    | CtDefFlags labels ->
        if labels.Length = 0 || labels.Length > maxCabiFlags then emptyCompTypeEntry
        else { CabiTy = Some (CabiFlags labels); FuncSig = None; ResourceId = 0; ResourceDtor = ResDtorNone }

let private expectedCoreSig (fs: CompFuncSig) (isLowered: bool) : WasmFuncType =
    let prms =
        if fs.IsIndirectParams then
            if isLowered && fs.IsIndirectResult then [| 0x7Fuy; 0x7Fuy |]
            else [| 0x7Fuy |]
        elif isLowered && fs.IsIndirectResult then
            let out = Array.zeroCreate<byte> (fs.FlatParams.Length + 1)
            copyBytes fs.FlatParams 0 out 0 fs.FlatParams.Length
            out.[fs.FlatParams.Length] <- 0x7Fuy
            out
        else
            fs.FlatParams
    let ress =
        if fs.IsIndirectResult then
            if isLowered then [||] else [| 0x7Fuy |]
        else
            fs.FlatResult
    { Params = prms; Results = ress }

let private isReallocSig (ft: WasmFuncType) : bool =
    ft.Params.Length = 4
    && ft.Params.[0] = 0x7Fuy && ft.Params.[1] = 0x7Fuy && ft.Params.[2] = 0x7Fuy && ft.Params.[3] = 0x7Fuy
    && ft.Results.Length = 1 && ft.Results.[0] = 0x7Fuy

let private findCoreModuleExport (m: WasmModule) (name: string) (kind: byte) : int =
    let mutable found = -1
    let mutable i = 0
    while i < m.Exports.Length && found < 0 do
        let ex = m.Exports.[i]
        if ex.Kind = kind && ex.Name = name then found <- ex.Index
        i <- i + 1
    found

let private checkCoreCallGraphAcyclic (wasmInsts: LinkedWasmInst[]) (bridges: TypedBridge[]) (count: int) : WasiResult<unit> =
    // Iterative 3-color DFS (0=white, 1=gray, 2=black); zero host recursion.
    let color = Array.zeroCreate<int> count
    let stackNode = Array.zeroCreate<int> (count + 4)
    let stackEdge = Array.zeroCreate<int> (count + 4)
    let mutable err : WasiErrno option = None
    let mutable s = 0
    while s < count && err.IsNone do
        if color.[s] = 0 then
            let mutable sp = 0
            stackNode.[sp] <- s
            stackEdge.[sp] <- 0
            color.[s] <- 1
            sp <- sp + 1
            while sp > 0 && err.IsNone do
                let top = sp - 1
                let u = stackNode.[top]
                let eIdx = stackEdge.[top]
                let bindings = wasmInsts.[u].BoundImports
                if eIdx >= bindings.Length then
                    color.[u] <- 2
                    sp <- sp - 1
                else
                    stackEdge.[top] <- eIdx + 1
                    let targetOpt =
                        match bindings.[eIdx] with
                        | BindHost _ | BindResourceOp _ -> None
                        | BindCoreFunc (v, _, _) -> Some v
                        | BindTypedBridge bIdx ->
                            if bIdx >= 0 && bIdx < bridges.Length then Some bridges.[bIdx].CalleeInstIdx
                            else None
                    match targetOpt with
                    | None -> ()
                    | Some v ->
                        if v < 0 || v >= count then err <- Some Inval
                        elif color.[v] = 1 then err <- Some Loop
                        elif color.[v] = 0 then
                            if sp >= stackNode.Length then err <- Some Overflow
                            else
                                stackNode.[sp] <- v
                                stackEdge.[sp] <- 0
                                color.[v] <- 1
                                sp <- sp + 1
        s <- s + 1
    match err with
    | Some e -> Err e
    | None -> Ok ()

[<Literal>]
let private maxBridgeBorrows = 64

let private releaseBridgeBorrows (host: Host) (borrows: int[]) (count: int) : unit =
    let mutable i = count - 1
    while i >= 0 do
        guestResourceBorrowEnd host borrows.[i]
        i <- i - 1

type private HandleXferTask =
    | HxtVisit of ty: CabiType * valIn: CabiVal * depth: int
    | HxtWrapOption
    | HxtWrapResultOk
    | HxtWrapResultErr
    | HxtWrapList of count: int
    | HxtWrapTuple of count: int
    | HxtWrapRecord of fields: CabiField[]
    | HxtWrapVariant of caseIdx: int

let private rollbackOwnTransfers (host: Host) (undoDst: int[]) (undoSrc: int[]) (undoOwner: int[]) (count: int) : unit =
    let mutable i = count - 1
    while i >= 0 do
        let idx = findGuestResourceIdx host undoDst.[i]
        if idx >= 0 then
            let e = host.GuestResources.[idx]
            e.Handle <- undoSrc.[i]
            e.OwnerId <- undoOwner.[i]
        i <- i - 1

/// Iteratively transfer `own<T>` handles (invalidating source, issuing fresh handle
/// owned by `dstOwnerId`) and begin scoped `borrow<T>` lends (recording each borrow
/// handle in `borrowsOut` so it is released cleanly on return or trap). Any failure
/// atomically rolls back all `own<T>` transfers recorded in `undo*`. Zero recursion.
let private transferHandlesInValueWithUndo
    (host: Host)
    (srcOwnerId: int)
    (dstOwnerId: int)
    (allowBorrow: bool)
    (ty: CabiType)
    (value: CabiVal)
    (borrowsOut: int[])
    (borrowCntRef: int[])
    (undoDst: int[])
    (undoSrc: int[])
    (undoOwner: int[])
    (undoCntRef: int[])
    : WasiResult<CabiVal> =
    if not (cabiHasHandle ty) then Ok value
    else
        let work = Array.zeroCreate<HandleXferTask> maxCabiWorkItems
        let vals = Array.zeroCreate<CabiVal> maxCabiWorkItems
        let mutable wp = 0
        let mutable vp = 0
        let mutable err : WasiErrno option = None
        work.[0] <- HxtVisit (ty, value, 0)
        wp <- 1
        while wp > 0 && err.IsNone do
            wp <- wp - 1
            match work.[wp] with
            | HxtWrapOption ->
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    vals.[vp] <- CValOption (Some vals.[vp]); vp <- vp + 1
            | HxtWrapResultOk ->
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    vals.[vp] <- CValResultOk (Some vals.[vp]); vp <- vp + 1
            | HxtWrapResultErr ->
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    vals.[vp] <- CValResultErr (Some vals.[vp]); vp <- vp + 1
            | HxtWrapList count ->
                if vp < count then err <- Some Inval
                else
                    let arr = Array.zeroCreate<CabiVal> count
                    for i = count - 1 downto 0 do
                        vp <- vp - 1
                        arr.[i] <- vals.[vp]
                    vals.[vp] <- CValList arr; vp <- vp + 1
            | HxtWrapTuple count ->
                if vp < count then err <- Some Inval
                else
                    let arr = Array.zeroCreate<CabiVal> count
                    for i = count - 1 downto 0 do
                        vp <- vp - 1
                        arr.[i] <- vals.[vp]
                    vals.[vp] <- CValTuple arr; vp <- vp + 1
            | HxtWrapRecord fields ->
                let count = fields.Length
                if vp < count then err <- Some Inval
                else
                    let arr = Array.zeroCreate<CabiFieldVal> count
                    for i = count - 1 downto 0 do
                        vp <- vp - 1
                        arr.[i] <- { Name = fields.[i].Name; Value = vals.[vp] }
                    vals.[vp] <- CValRecord arr; vp <- vp + 1
            | HxtWrapVariant caseIdx ->
                if vp < 1 then err <- Some Inval
                else
                    vp <- vp - 1
                    vals.[vp] <- CValVariant (caseIdx, Some vals.[vp]); vp <- vp + 1
            | HxtVisit (t, v, d) ->
                if d > maxCabiDepth then err <- Some Inval
                elif vp >= maxCabiWorkItems then err <- Some NoSpc
                else
                    match t, v with
                    | CabiOwn resTypeId, CValOwn h ->
                        if undoCntRef.[0] >= undoDst.Length then err <- Some Overflow
                        else
                            match guestResourceTransferOwn host srcOwnerId dstOwnerId resTypeId h with
                            | Ok dstH ->
                                let k = undoCntRef.[0]
                                undoDst.[k] <- dstH
                                undoSrc.[k] <- h
                                undoOwner.[k] <- srcOwnerId
                                undoCntRef.[0] <- k + 1
                                vals.[vp] <- CValOwn dstH; vp <- vp + 1
                            | Err e -> err <- Some e
                    | CabiBorrow resTypeId, CValBorrow h ->
                        if not allowBorrow then err <- Some Inval
                        else
                            match guestResourceBorrowBegin host srcOwnerId dstOwnerId resTypeId h with
                            | Err e -> err <- Some e
                            | Ok bh ->
                                if borrowCntRef.[0] >= borrowsOut.Length then
                                    guestResourceBorrowEnd host bh
                                    err <- Some Overflow
                                else
                                    borrowsOut.[borrowCntRef.[0]] <- bh
                                    borrowCntRef.[0] <- borrowCntRef.[0] + 1
                                    vals.[vp] <- CValBorrow bh; vp <- vp + 1
                    | CabiOwn _, _ | CabiBorrow _, _ -> err <- Some Inval
                    | CabiOption inner, CValOption (Some iv) ->
                        if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                        else
                            work.[wp] <- HxtWrapOption; wp <- wp + 1
                            work.[wp] <- HxtVisit (inner, iv, d + 1); wp <- wp + 1
                    | CabiResult (Some okT, _), CValResultOk (Some ov) ->
                        if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                        else
                            work.[wp] <- HxtWrapResultOk; wp <- wp + 1
                            work.[wp] <- HxtVisit (okT, ov, d + 1); wp <- wp + 1
                    | CabiResult (_, Some errT), CValResultErr (Some ev) ->
                        if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                        else
                            work.[wp] <- HxtWrapResultErr; wp <- wp + 1
                            work.[wp] <- HxtVisit (errT, ev, d + 1); wp <- wp + 1
                    | CabiResult (Some _, _), CValResultOk None
                    | CabiResult (_, Some _), CValResultErr None
                    | CabiResult (None, _), CValResultOk (Some _)
                    | CabiResult (_, None), CValResultErr (Some _) ->
                        err <- Some Inval
                    | CabiList elem, CValList elems ->
                        if elems.Length > maxListElems || wp + 1 + elems.Length > maxCabiWorkItems then err <- Some NoSpc
                        elif elems.Length = 0 then
                            vals.[vp] <- CValList [||]; vp <- vp + 1
                        else
                            work.[wp] <- HxtWrapList elems.Length; wp <- wp + 1
                            for i = elems.Length - 1 downto 0 do
                                work.[wp] <- HxtVisit (elem, elems.[i], d + 1); wp <- wp + 1
                    | CabiTuple elems, CValTuple tvals ->
                        if tvals.Length <> elems.Length || wp + 1 + elems.Length > maxCabiWorkItems then err <- Some Inval
                        else
                            work.[wp] <- HxtWrapTuple elems.Length; wp <- wp + 1
                            for i = elems.Length - 1 downto 0 do
                                work.[wp] <- HxtVisit (elems.[i], tvals.[i], d + 1); wp <- wp + 1
                    | CabiRecord fields, CValRecord fvals ->
                        if fvals.Length <> fields.Length || wp + 1 + fields.Length > maxCabiWorkItems then err <- Some Inval
                        else
                            let mutable namesOk = true
                            let mutable ni = 0
                            while ni < fields.Length && namesOk do
                                if fields.[ni].Name <> fvals.[ni].Name then namesOk <- false
                                ni <- ni + 1
                            if not namesOk then err <- Some Inval
                            else
                                work.[wp] <- HxtWrapRecord fields; wp <- wp + 1
                                for i = fields.Length - 1 downto 0 do
                                    work.[wp] <- HxtVisit (fields.[i].Ty, fvals.[i].Value, d + 1); wp <- wp + 1
                    | CabiVariant cases, CValVariant (caseIdx, Some pv) ->
                        if caseIdx < 0 || caseIdx >= cases.Length then err <- Some Inval
                        else
                            match cases.[caseIdx].Payload with
                            | None -> err <- Some Inval
                            | Some pt ->
                                if wp + 2 > maxCabiWorkItems then err <- Some NoSpc
                                else
                                    work.[wp] <- HxtWrapVariant caseIdx; wp <- wp + 1
                                    work.[wp] <- HxtVisit (pt, pv, d + 1); wp <- wp + 1
                    | CabiVariant cases, CValVariant (caseIdx, None) ->
                        if caseIdx < 0 || caseIdx >= cases.Length then err <- Some Inval
                        elif cases.[caseIdx].Payload.IsSome then err <- Some Inval
                        else
                            vals.[vp] <- v; vp <- vp + 1
                    | _ ->
                        vals.[vp] <- v; vp <- vp + 1
        match err with
        | Some e ->
            rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
            undoCntRef.[0] <- 0
            Err e
        | None when vp <> 1 ->
            rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
            undoCntRef.[0] <- 0
            Err Inval
        | None -> Ok vals.[0]

let private transferHandlesInValue
    (host: Host)
    (srcOwnerId: int)
    (dstOwnerId: int)
    (allowBorrow: bool)
    (ty: CabiType)
    (value: CabiVal)
    (borrowsOut: int[])
    (borrowCntRef: int[])
    : WasiResult<CabiVal> =
    if not (cabiHasHandle ty) then Ok value
    else
        let undoDst = Array.zeroCreate<int> maxGuestResources
        let undoSrc = Array.zeroCreate<int> maxGuestResources
        let undoOwner = Array.zeroCreate<int> maxGuestResources
        let undoCntRef = [| 0 |]
        transferHandlesInValueWithUndo host srcOwnerId dstOwnerId allowBorrow ty value borrowsOut borrowCntRef undoDst undoSrc undoOwner undoCntRef

let private transferCallArgsHandlesWithUndo
    (host: Host)
    (srcOwnerId: int)
    (dstOwnerId: int)
    (paramTypes: CabiType[])
    (vals: CabiVal[])
    (borrowsOut: int[])
    (borrowCntRef: int[])
    (undoDst: int[])
    (undoSrc: int[])
    (undoOwner: int[])
    (undoCntRef: int[])
    : WasiResult<CabiVal[]> =
    if vals.Length <> paramTypes.Length then Err Inval
    else
        let out = Array.zeroCreate<CabiVal> vals.Length
        let mutable i = 0
        let mutable err : WasiErrno option = None
        while i < vals.Length && err.IsNone do
            match transferHandlesInValueWithUndo host srcOwnerId dstOwnerId true paramTypes.[i] vals.[i] borrowsOut borrowCntRef undoDst undoSrc undoOwner undoCntRef with
            | Ok tv -> out.[i] <- tv
            | Err e -> err <- Some e
            i <- i + 1
        match err with
        | Some e ->
            rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
            undoCntRef.[0] <- 0
            releaseBridgeBorrows host borrowsOut borrowCntRef.[0]
            borrowCntRef.[0] <- 0
            Err e
        | None -> Ok out

type private BridgeFrame = {
    BridgeIdx: int
    CallerRetOff: int option
    CallerHasResult: bool
    BorrowHandles: int[]
    BorrowCount: int
    ResumeState: ExecChunkState
}

type private TrampolineFrame =
    | TfBridge of BridgeFrame
    | TfResourceDtor of dtorInstIdx: int * dtorFuncIdx: int * resumeState: ExecChunkState

let private memViewOfLinked (wasmInsts: LinkedWasmInst[]) (memOpt: LinkedCoreMem option) : (struct (byte[] * int)) option =
    match memOpt with
    | None -> None
    | Some cm ->
        if cm.InstIdx >= 0 && cm.InstIdx < wasmInsts.Length then
            let wi = wasmInsts.[cm.InstIdx]
            Some (struct (wi.Mem, wi.MemLen))
        else None

/// Lift typed Canonical ABI arguments from a caller's flat args + memory.
let private liftCallArgs
    (memOpt: (struct (byte[] * int)) option)
    (fs: CompFuncSig)
    (flatArgs: int64[])
    : WasiResult<CabiVal[]> =
    if fs.IsIndirectParams then
        if flatArgs.Length < 1 then Err Inval
        else
            match memOpt with
            | None -> Err Inval
            | Some (struct (mem, memLen)) ->
                let ptr = int (uint32 flatArgs.[0])
                match cabiLiftTuple mem memLen fs.Params ptr with
                | Ok vals -> Ok vals
                | Err e -> Err e
    else
        let out = Array.zeroCreate<CabiVal> fs.Params.Length
        let mutable pos = 0
        let mutable i = 0
        let mutable err : WasiErrno option = None
        while i < fs.Params.Length && err.IsNone do
            match cabiLiftFlatValue memOpt fs.Params.[i] flatArgs pos with
            | Ok (struct (v, nextPos)) ->
                out.[i] <- v
                pos <- nextPos
            | Err e -> err <- Some e
            i <- i + 1
        match err with
        | Some e -> Err e
        | None -> Ok out

/// Lower typed Canonical ABI arguments into a callee's flat args + memory.
let private lowerCallArgs
    (allocOpt: CabiAlloc option)
    (memOpt: (struct (byte[] * int)) option)
    (fs: CompFuncSig)
    (vals: CabiVal[])
    : WasiResult<int64[]> =
    if vals.Length <> fs.Params.Length then Err Inval
    elif fs.IsIndirectParams then
        match memOpt, allocOpt with
        | None, _ | _, None -> Err Inval
        | Some (struct (mem, memLen)), Some alloc ->
            match cabiTupleLayout fs.Params with
            | Err e -> Err e
            | Ok (struct (ta, tsz, _)) ->
                match alloc.Realloc mem memLen 0 0 ta tsz with
                | Err e -> Err e
                | Ok ptr ->
                    let curLen = alloc.MemLen memLen
                    match cabiLowerTuple alloc mem curLen fs.Params vals ptr with
                    | Err e -> Err e
                    | Ok () -> Ok [| int64 (uint32 ptr) |]
    else
        let out = Array.zeroCreate<int64> fs.FlatParams.Length
        let mutable pos = 0
        let mutable i = 0
        let mutable err : WasiErrno option = None
        while i < fs.Params.Length && err.IsNone do
            match cabiLowerFlatValue allocOpt memOpt fs.Params.[i] vals.[i] out pos with
            | Ok nextPos -> pos <- nextPos
            | Err e -> err <- Some e
            i <- i + 1
        match err with
        | Some e -> Err e
        | None -> Ok out

/// Lift a typed Canonical ABI result from a callee's return value + memory.
let private liftCallResult
    (memOpt: (struct (byte[] * int)) option)
    (fs: CompFuncSig)
    (retVal: int64)
    : WasiResult<CabiVal option> =
    match fs.Result with
    | None -> Ok None
    | Some rt ->
        if fs.IsIndirectResult then
            match memOpt with
            | None -> Err Inval
            | Some (struct (mem, memLen)) ->
                match cabiLift mem memLen rt (int (uint32 retVal)) with
                | Ok v -> Ok (Some v)
                | Err e -> Err e
        else
            match cabiLiftFlatValue memOpt rt [| retVal |] 0 with
            | Ok (struct (v, _)) -> Ok (Some v)
            | Err e -> Err e

/// Iterative trampoline executing a core entry point across any number of
/// typed `canon lift`/`canon lower` bridges and `canon resource.drop` guest
/// destructors with ZERO host recursion, shared fuel metering, runtime cycle
/// detection, and strict bounds/alignment.
let private runWithTypedBridgesFromState
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (bridges: TypedBridge[])
    (entryInstIdx: int)
    (entryFunc: int)
    (initial: ExecChunkState)
    (fuelLimit: int)
    (allowRevokedOwner: bool)
    : WasiResult<WasmRunResult> =
            let remFuelRef = [| max 1 fuelLimit |]
            let totalStepsRef = [| 0 |]
            let pending = Array.zeroCreate<TrampolineFrame> maxCallDepth
            let mutable bsp = 0
            let mutable curState = initial
            let mutable curOwnerInstIdx = entryInstIdx
            let mutable curOwnerFuncIdx = entryFunc
            let mutable doneRes : WasmRunResult option = None
            let mutable err : WasiErrno option = None

            while doneRes.IsNone && err.IsNone do
                curState.Fuel <- remFuelRef.[0]
                match execLinkedResumeWithMode host wasmInsts curState true allowRevokedOwner with
                | ExecTrap e ->
                    err <- Some e
                | ExecYieldResourceDrop (_ownerId, _resTypeId, rep, di, df, resumeState) ->
                    totalStepsRef.[0] <- totalStepsRef.[0] + (resumeState.Steps - curState.Steps)
                    remFuelRef.[0] <- resumeState.Fuel
                    if di < 0 || di >= wasmInsts.Length then err <- Some Inval
                    elif bsp >= maxCallDepth then err <- Some Overflow
                    elif not allowRevokedOwner && not (isOwnerLive host wasmInsts.[di].OwnerId) then err <- Some Perm
                    elif remFuelRef.[0] <= 0 then err <- Some NoSpc
                    else
                        match initExecChunkStateWithMode host wasmInsts di df [| rep |] remFuelRef.[0] false allowRevokedOwner with
                        | Err e -> err <- Some e
                        | Ok dtorState ->
                            pending.[bsp] <- TfResourceDtor (di, df, resumeState)
                            bsp <- bsp + 1
                            curState <- dtorState
                            curOwnerInstIdx <- di
                            curOwnerFuncIdx <- df
                | ExecYieldBridge (bIdx, callArgs, hasRes, resumeState) ->
                    totalStepsRef.[0] <- totalStepsRef.[0] + (resumeState.Steps - curState.Steps)
                    remFuelRef.[0] <- resumeState.Fuel
                    if bIdx < 0 || bIdx >= bridges.Length then err <- Some Inval
                    elif bsp >= maxCallDepth then err <- Some Overflow
                    else
                        let br = bridges.[bIdx]
                        if not allowRevokedOwner && not (isOwnerLive host wasmInsts.[br.CalleeInstIdx].OwnerId) then
                            err <- Some Perm
                        else
                            // Runtime cycle check on active typed bridge stack
                            let mutable cycle = false
                            for ci = 0 to bsp - 1 do
                                match pending.[ci] with
                                | TfBridge bf ->
                                    let pb = bridges.[bf.BridgeIdx]
                                    if pb.CalleeInstIdx = br.CalleeInstIdx && pb.CalleeFuncIdx = br.CalleeFuncIdx then
                                        cycle <- true
                                | TfResourceDtor _ -> ()
                            if curOwnerInstIdx = br.CalleeInstIdx && curOwnerFuncIdx = br.CalleeFuncIdx && bsp > 0 then
                                cycle <- true
                            if cycle then err <- Some Loop
                            else
                                let fs = br.Sig
                                let callerRetOff =
                                    if fs.IsIndirectResult then
                                        if callArgs.Length < 1 then None
                                        else Some (int (uint32 callArgs.[callArgs.Length - 1]))
                                    else None
                                let flatArgCount = if fs.IsIndirectResult then callArgs.Length - 1 else callArgs.Length
                                let flatArgSlice =
                                    if flatArgCount >= 0 && flatArgCount <= callArgs.Length then
                                        Array.sub callArgs 0 flatArgCount
                                    else [||]
                                let callerMemView = memViewOfLinked wasmInsts br.CallerMem
                                let calleeMemView = memViewOfLinked wasmInsts br.CalleeMem
                                let calleeAlloc =
                                    match br.CalleeRealloc with
                                    | Some (struct (ri, rf)) -> Some (cabiAllocOfLinked host wasmInsts ri rf remFuelRef totalStepsRef)
                                    | None -> None
                                match liftCallArgs callerMemView fs flatArgSlice with
                                | Err e -> err <- Some e
                                | Ok rawTypedArgs ->
                                    let borrowHandles = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxBridgeBorrows else [||]
                                    let borrowCntRef = [| 0 |]
                                    let undoDst = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                                    let undoSrc = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                                    let undoOwner = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                                    let undoCntRef = [| 0 |]
                                    let xferRes =
                                        if fs.ParamsHaveHandle then
                                            transferCallArgsHandlesWithUndo host br.CallerOwnerId br.CalleeOwnerId fs.Params rawTypedArgs borrowHandles borrowCntRef undoDst undoSrc undoOwner undoCntRef
                                        else Ok rawTypedArgs
                                    match xferRes with
                                    | Err e -> err <- Some e
                                    | Ok typedArgs ->
                                        match lowerCallArgs calleeAlloc calleeMemView fs typedArgs with
                                        | Err e ->
                                            if undoCntRef.[0] > 0 then
                                                rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                                undoCntRef.[0] <- 0
                                            if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                            err <- Some e
                                        | Ok calleeFlatArgs ->
                                            if remFuelRef.[0] <= 0 then
                                                if undoCntRef.[0] > 0 then
                                                    rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                                    undoCntRef.[0] <- 0
                                                if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                                err <- Some NoSpc
                                            else
                                                match initExecChunkStateWithMode host wasmInsts br.CalleeInstIdx br.CalleeFuncIdx calleeFlatArgs remFuelRef.[0] true allowRevokedOwner with
                                                | Err e ->
                                                    if undoCntRef.[0] > 0 then
                                                        rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                                        undoCntRef.[0] <- 0
                                                    if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                                    err <- Some e
                                                | Ok calleeState ->
                                                    pending.[bsp] <- TfBridge {
                                                        BridgeIdx = bIdx
                                                        CallerRetOff = callerRetOff
                                                        CallerHasResult = hasRes
                                                        BorrowHandles = borrowHandles
                                                        BorrowCount = borrowCntRef.[0]
                                                        ResumeState = resumeState
                                                    }
                                                    bsp <- bsp + 1
                                                    curState <- calleeState
                                                    curOwnerInstIdx <- br.CalleeInstIdx
                                                    curOwnerFuncIdx <- br.CalleeFuncIdx
                | ExecDone res ->
                    totalStepsRef.[0] <- totalStepsRef.[0] + res.StepsUsed
                    remFuelRef.[0] <- max 0 (curState.Fuel - res.StepsUsed)
                    if bsp = 0 then
                        doneRes <- Some { res with StepsUsed = totalStepsRef.[0]; ExitCode = host.ExitCode }
                    else
                        bsp <- bsp - 1
                        match pending.[bsp] with
                        | TfResourceDtor (_, _, rs) ->
                            curState <- rs
                            curOwnerInstIdx <- rs.EntryInstIdx
                        | TfBridge bf ->
                            // Always release scoped borrow<T> handles immediately on callee return
                            // (even if result lifting, post-return, or lowering subsequently fails).
                            if bf.BorrowCount > 0 then releaseBridgeBorrows host bf.BorrowHandles bf.BorrowCount
                            let br = bridges.[bf.BridgeIdx]
                            let fs = br.Sig
                            let calleeMemView = memViewOfLinked wasmInsts br.CalleeMem
                            let callerMemView = memViewOfLinked wasmInsts br.CallerMem
                            let liftedRes =
                                match liftCallResult calleeMemView fs res.ReturnValue with
                                | Err e -> Err e
                                | Ok rawResOpt ->
                                    match fs.Result, rawResOpt with
                                    | Some rt, Some rv when fs.ResultHaveHandle ->
                                        match transferHandlesInValue host br.CalleeOwnerId br.CallerOwnerId false rt rv [||] [| 0 |] with
                                        | Ok tv -> Ok (Some tv)
                                        | Err e -> Err e
                                    | _ -> Ok rawResOpt
                            match liftedRes with
                            | Err e -> err <- Some e
                            | Ok resValOpt ->
                                // Invoke callee post-return hook (if configured) strictly non-recursively.
                                match br.CalleePostReturn with
                                | None -> ()
                                | Some (struct (prInst, prFunc)) ->
                                    if remFuelRef.[0] <= 0 then err <- Some NoSpc
                                    else
                                        let prMod = wasmInsts.[prInst].Mod
                                        let prLocal = prFunc - prMod.Imports.Length
                                        let prArgs =
                                            if prLocal >= 0 && prLocal < prMod.FuncTypeIdxs.Length then
                                                let pt = prMod.Types.[prMod.FuncTypeIdxs.[prLocal]]
                                                if pt.Params.Length = 1 then [| res.ReturnValue |] else [||]
                                            else [||]
                                        match execLinkedEntry host wasmInsts prInst prFunc prArgs remFuelRef.[0] false with
                                        | Err e -> err <- Some e
                                        | Ok prRes ->
                                            remFuelRef.[0] <- max 0 (remFuelRef.[0] - prRes.StepsUsed)
                                            totalStepsRef.[0] <- totalStepsRef.[0] + prRes.StepsUsed
                                if err.IsNone then
                                    let rs = bf.ResumeState
                                    match fs.Result, resValOpt with
                                    | None, _ ->
                                        curState <- rs
                                        curOwnerInstIdx <- rs.EntryInstIdx
                                    | Some rt, Some rv ->
                                        if fs.IsIndirectResult then
                                            match bf.CallerRetOff, callerMemView with
                                            | None, _ | _, None -> err <- Some Inval
                                            | Some retOff, Some (struct (cMem, _)) ->
                                                let callerAlloc =
                                                    match br.CallerRealloc with
                                                    | Some (struct (ri, rf)) -> Some (cabiAllocOfLinked host wasmInsts ri rf remFuelRef totalStepsRef)
                                                    | None -> None
                                                match callerAlloc with
                                                | None when cabiNeedsMem rt -> err <- Some Inval
                                                | _ ->
                                                    let allocToUse =
                                                        match callerAlloc with
                                                        | Some a -> a
                                                        | None ->
                                                            { Realloc = fun _ _ _ _ _ sz -> if sz = 0 then Ok 0 else Err Inval
                                                              MemLen = fun fb -> fb }
                                                    let curML =
                                                        match br.CallerMem with
                                                        | Some cm -> wasmInsts.[cm.InstIdx].MemLen
                                                        | None -> cMem.Length
                                                    match cabiLower allocToUse cMem curML rt rv retOff with
                                                    | Err e -> err <- Some e
                                                    | Ok () ->
                                                        curState <- rs
                                                        curOwnerInstIdx <- rs.EntryInstIdx
                                        else
                                            let outFlat = [| 0L |]
                                            let callerAlloc =
                                                match br.CallerRealloc with
                                                | Some (struct (ri, rf)) -> Some (cabiAllocOfLinked host wasmInsts ri rf remFuelRef totalStepsRef)
                                                | None -> None
                                            match cabiLowerFlatValue callerAlloc callerMemView rt rv outFlat 0 with
                                            | Err e -> err <- Some e
                                            | Ok _ ->
                                                if bf.CallerHasResult then
                                                    if rs.Sp >= maxStackDepth then err <- Some Overflow
                                                    else
                                                        rs.Stack.[rs.Sp] <- outFlat.[0]
                                                        rs.Sp <- rs.Sp + 1
                                                if err.IsNone then
                                                    curState <- rs
                                                    curOwnerInstIdx <- rs.EntryInstIdx
                                    | Some _, None -> err <- Some Inval
            // Unwind any remaining active bridge frames on trap/error so scoped
            // borrow<T> counts are always decremented cleanly.
            while bsp > 0 do
                bsp <- bsp - 1
                match pending.[bsp] with
                | TfBridge bf ->
                    if bf.BorrowCount > 0 then releaseBridgeBorrows host bf.BorrowHandles bf.BorrowCount
                | TfResourceDtor _ -> ()
            match err, doneRes with
            | Some e, _ -> Err e
            | None, Some r -> Ok r
            | None, None -> Err Inval

let private runWithTypedBridgesWithMode
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (bridges: TypedBridge[])
    (entryInstIdx: int)
    (entryFunc: int)
    (entryArgs: int64[])
    (fuelLimit: int)
    (entryIsBridge: bool)
    (allowRevokedOwner: bool)
    : WasiResult<WasmRunResult> =
    if host.Revoked then Err Perm
    elif entryInstIdx < 0 || entryInstIdx >= wasmInsts.Length then Err NoEnt
    elif not allowRevokedOwner && not (isOwnerLive host wasmInsts.[entryInstIdx].OwnerId) then Err Perm
    else
        match initExecChunkStateWithMode host wasmInsts entryInstIdx entryFunc entryArgs fuelLimit entryIsBridge allowRevokedOwner with
        | Err e -> Err e
        | Ok initial ->
            runWithTypedBridgesFromState host wasmInsts bridges entryInstIdx entryFunc initial fuelLimit allowRevokedOwner

let private runWithTypedBridges
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (bridges: TypedBridge[])
    (entryInstIdx: int)
    (entryFunc: int)
    (entryArgs: int64[])
    (fuelLimit: int)
    (entryIsBridge: bool)
    : WasiResult<WasmRunResult> =
    runWithTypedBridgesWithMode host wasmInsts bridges entryInstIdx entryFunc entryArgs fuelLimit entryIsBridge false

let private execLinkedCompFunc
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (bridges: TypedBridge[])
    (cf: LinkedCompFunc)
    (args: int64[])
    (fuelLimit: int)
    : WasiResult<WasmRunResult> =
    match cf with
    | LCompFuncHost _ -> Err NoSys
    | LCompFuncLift (instIdx, funcIdx, postRetOpt, _, _, _) ->
        if not (isOwnerLive host wasmInsts.[instIdx].OwnerId) then Err Perm
        else
            match runWithTypedBridges host wasmInsts bridges instIdx funcIdx args fuelLimit true with
            | Err e -> Err e
            | Ok res ->
                match postRetOpt with
                | None -> Ok res
                | Some (struct (prInstIdx, prFuncIdx)) ->
                    let remFuel = max 1 (fuelLimit - res.StepsUsed)
                    let prMod = wasmInsts.[prInstIdx].Mod
                    let prLocal = prFuncIdx - prMod.Imports.Length
                    let prArgs =
                        if prLocal >= 0 && prLocal < prMod.FuncTypeIdxs.Length then
                            let pt = prMod.Types.[prMod.FuncTypeIdxs.[prLocal]]
                            if pt.Params.Length = 1 then [| res.ReturnValue |] else [||]
                        else [||]
                    match execLinkedEntry host wasmInsts prInstIdx prFuncIdx prArgs remFuel false with
                    | Err e -> Err e
                    | Ok prRes ->
                        Ok { res with StepsUsed = res.StepsUsed + prRes.StepsUsed; ExitCode = host.ExitCode }

let private execLinkedCompFuncTyped
    (host: Host)
    (wasmInsts: LinkedWasmInst[])
    (bridges: TypedBridge[])
    (cf: LinkedCompFunc)
    (typedArgs: CabiVal[])
    (fuelLimit: int)
    : WasiResult<CabiVal option> =
    match cf with
    | LCompFuncHost _ -> Err NoSys
    | LCompFuncLift (instIdx, funcIdx, postRetOpt, sigOpt, memOpt, reallocOpt) ->
        if instIdx < 0 || instIdx >= wasmInsts.Length then Err Inval
        elif not (isOwnerLive host wasmInsts.[instIdx].OwnerId) then Err Perm
        else
            match sigOpt with
            | None -> Err NoSys
            | Some fs ->
                if typedArgs.Length <> fs.Params.Length then Err Inval
                else
                    let remFuelRef = [| max 1 fuelLimit |]
                    let totalStepsRef = [| 0 |]
                    let calleeMemView = memViewOfLinked wasmInsts memOpt
                    let calleeAlloc =
                        match reallocOpt with
                        | Some (struct (ri, rf)) -> Some (cabiAllocOfLinked host wasmInsts ri rf remFuelRef totalStepsRef)
                        | None -> None
                    if (fs.ParamsNeedMem || fs.IsIndirectParams) && (calleeMemView.IsNone || calleeAlloc.IsNone) then
                        Err Inval
                    elif (fs.ResultNeedMem || fs.IsIndirectResult) && calleeMemView.IsNone then
                        Err Inval
                    else
                        let calleeOwnerId = wasmInsts.[instIdx].OwnerId
                        let borrowHandles = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxBridgeBorrows else [||]
                        let borrowCntRef = [| 0 |]
                        let undoDst = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                        let undoSrc = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                        let undoOwner = if fs.ParamsHaveHandle then Array.zeroCreate<int> maxGuestResources else [||]
                        let undoCntRef = [| 0 |]
                        let xferRes =
                            if fs.ParamsHaveHandle then
                                transferCallArgsHandlesWithUndo host 0 calleeOwnerId fs.Params typedArgs borrowHandles borrowCntRef undoDst undoSrc undoOwner undoCntRef
                            else Ok typedArgs
                        match xferRes with
                        | Err e -> Err e
                        | Ok xferredArgs ->
                            match lowerCallArgs calleeAlloc calleeMemView fs xferredArgs with
                            | Err e ->
                                if undoCntRef.[0] > 0 then
                                    rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                    undoCntRef.[0] <- 0
                                if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                Err e
                            | Ok flatArgs ->
                                if remFuelRef.[0] <= 0 then
                                    if undoCntRef.[0] > 0 then
                                        rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                        undoCntRef.[0] <- 0
                                    if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                    Err NoSpc
                                else
                                    match initExecChunkStateWithMode host wasmInsts instIdx funcIdx flatArgs remFuelRef.[0] true false with
                                    | Err e ->
                                        if undoCntRef.[0] > 0 then
                                            rollbackOwnTransfers host undoDst undoSrc undoOwner undoCntRef.[0]
                                            undoCntRef.[0] <- 0
                                        if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                        Err e
                                    | Ok initial ->
                                        let runRes = runWithTypedBridgesFromState host wasmInsts bridges instIdx funcIdx initial remFuelRef.[0] false
                                        // Always release scoped borrows on return OR trap/error!
                                        if borrowCntRef.[0] > 0 then releaseBridgeBorrows host borrowHandles borrowCntRef.[0]
                                        match runRes with
                                        | Err e -> Err e
                                        | Ok res ->
                                            remFuelRef.[0] <- max 0 (remFuelRef.[0] - res.StepsUsed)
                                            totalStepsRef.[0] <- totalStepsRef.[0] + res.StepsUsed
                                            let liftedRes =
                                                match liftCallResult calleeMemView fs res.ReturnValue with
                                                | Err e -> Err e
                                                | Ok rawResOpt ->
                                                    match fs.Result, rawResOpt with
                                                    | Some rt, Some rv when fs.ResultHaveHandle ->
                                                        match transferHandlesInValue host calleeOwnerId 0 false rt rv [||] [| 0 |] with
                                                        | Ok tv -> Ok (Some tv)
                                                        | Err e -> Err e
                                                    | _ -> Ok rawResOpt
                                            match liftedRes with
                                            | Err e -> Err e
                                            | Ok finalRes ->
                                                match postRetOpt with
                                                | None -> Ok finalRes
                                                | Some (struct (prInstIdx, prFuncIdx)) ->
                                                    if remFuelRef.[0] <= 0 then Err NoSpc
                                                    else
                                                        let prMod = wasmInsts.[prInstIdx].Mod
                                                        let prLocal = prFuncIdx - prMod.Imports.Length
                                                        let prArgs =
                                                            if prLocal >= 0 && prLocal < prMod.FuncTypeIdxs.Length then
                                                                let pt = prMod.Types.[prMod.FuncTypeIdxs.[prLocal]]
                                                                if pt.Params.Length = 1 then [| res.ReturnValue |] else [||]
                                                            else [||]
                                                        match execLinkedEntry host wasmInsts prInstIdx prFuncIdx prArgs remFuelRef.[0] false with
                                                        | Err e -> Err e
                                                        | Ok _ -> Ok finalRes

type private ResolvedCompBinding =
    | RbCompInst of LinkedCompInstance
    | RbCompFunc of LinkedCompFunc
    | RbCompVal of int64
    | RbCompType of CompTypeEntry
    | RbNestedComp of byte[]
    | RbCoreMod of WasmModule
    | RbCoreFunc of LinkedCoreFunc
    | RbCoreMem of LinkedCoreMem
    | RbCoreInst of LinkedCoreInstance
    | RbCoreUnit

type private ResolvedInstArg = {
    Name: string
    Binding: ResolvedCompBinding
}

type private LinkFrame = {
    Comp: ParsedComponent
    Depth: int
    OwnerId: int
    ParentFrameIdx: int
    InstArgs: ResolvedInstArg[]
    mutable DeclIdx: int
    mutable NestedDeclIdx: int
    CoreMods: WasmModule[]
    mutable CoreModCnt: int
    CoreInsts: LinkedCoreInstance[]
    mutable CoreInstCnt: int
    CoreFuncs: LinkedCoreFunc[]
    mutable CoreFuncCnt: int
    CoreMems: LinkedCoreMem[]
    mutable CoreMemCnt: int
    mutable CoreTableCnt: int
    mutable CoreGlobalCnt: int
    mutable CoreTypeCnt: int
    CompTypes: CompTypeEntry[]
    mutable CompTypeCnt: int
    CompFuncs: LinkedCompFunc[]
    mutable CompFuncCnt: int
    CompInsts: LinkedCompInstance[]
    mutable CompInstCnt: int
    CompValues: int64[]
    mutable CompValueCnt: int
    NestedComps: byte[][]
    mutable NestedCompCnt: int
    Exports: ComponentExport[]
    mutable ExportCnt: int
    mutable StartExecuted: bool
}

let private newLinkFrame (comp: ParsedComponent) (depth: int) (ownerId: int) (parentIdx: int) (instArgs: ResolvedInstArg[]) : LinkFrame =
    { Comp = comp
      Depth = depth
      OwnerId = ownerId
      ParentFrameIdx = parentIdx
      InstArgs = instArgs
      DeclIdx = 0
      NestedDeclIdx = 0
      CoreMods = Array.zeroCreate<WasmModule> maxComponentCoreModules
      CoreModCnt = 0
      CoreInsts = Array.zeroCreate<LinkedCoreInstance> maxComponentCoreInstances
      CoreInstCnt = 0
      CoreFuncs = Array.zeroCreate<LinkedCoreFunc> (maxComponentCanons + maxComponentAliases)
      CoreFuncCnt = 0
      CoreMems = Array.zeroCreate<LinkedCoreMem> (maxComponentAliases + maxComponentCoreInstances)
      CoreMemCnt = 0
      CoreTableCnt = 0
      CoreGlobalCnt = 0
      CoreTypeCnt = 0
      CompTypes = Array.create maxComponentTypes emptyCompTypeEntry
      CompTypeCnt = 0
      CompFuncs = Array.zeroCreate<LinkedCompFunc> (maxComponentImports + maxComponentCanons + maxComponentAliases)
      CompFuncCnt = 0
      CompInsts = Array.zeroCreate<LinkedCompInstance> (maxComponentImports + maxComponentInstances + maxComponentAliases)
      CompInstCnt = 0
      CompValues = Array.zeroCreate<int64> maxComponentValues
      CompValueCnt = 0
      NestedComps = Array.zeroCreate<byte[]> (maxNestedComponents + maxComponentAliases)
      NestedCompCnt = 0
      Exports = Array.zeroCreate<ComponentExport> maxComponentExports
      ExportCnt = 0
      StartExecuted = false }

let private findInstArg (args: ResolvedInstArg[]) (impName: string) : ResolvedInstArg option =
    let stripped = stripInterfaceVersion impName
    let mutable found : ResolvedInstArg option = None
    let mutable i = 0
    while i < args.Length && found.IsNone do
        if args.[i].Name = impName || stripInterfaceVersion args.[i].Name = stripped then
            found <- Some args.[i]
        i <- i + 1
    found

/// Parse, link all core modules/instances/nested components/aliases/canon lifts
/// & lowers, verify import grants, memory/realloc requirements, and acyclicity
/// (failing closed BEFORE executing any code), and automatically run section 9
/// (`start`) if present. Zero host recursion.
let instantiateComponent
    (host: Host)
    (bin: byte[])
    (fuelLimit: int)
    (maxPagesCap: int)
    : WasiResult<LinkedComponent> =
    if host.Revoked then Err Perm
    else
        match parseComponentAtDepth bin 0 with
        | Err e -> Err e
        | Ok rootComp ->
            match createChildOwner host 0 with
            | Err e -> Err e
            | Ok rootOwnerId ->
                let pageCap = max 1 maxPagesCap
                let wasmInsts = Array.zeroCreate<LinkedWasmInst> maxTotalWasmInstances
                let mutable wasmInstCnt = 0
                let bridges = Array.zeroCreate<TypedBridge> (maxComponentCanons * 2)
                let mutable bridgeCnt = 0
                let dtorFuel = max 1 fuelLimit
                let runOwnerDtor (instIdx: int) (funcIdx: int) (rep: int64) : WasiResult<unit> =
                    if instIdx < 0 || instIdx >= wasmInstCnt then Err Inval
                    else
                        let activeInsts = Array.sub wasmInsts 0 wasmInstCnt
                        let activeBridges = Array.sub bridges 0 bridgeCnt
                        match runWithTypedBridgesWithMode host activeInsts activeBridges instIdx funcIdx [| rep |] dtorFuel false true with
                        | Ok _ -> Ok ()
                        | Err e -> Err e
                host.OwnerDtorHooks.[rootOwnerId] <- Some runOwnerDtor
                let frameStack = Array.zeroCreate<LinkFrame> (maxComponentDepth + 1)
                frameStack.[0] <- newLinkFrame rootComp 0 rootOwnerId -1 [||]
                let mutable fsp = 0
                let mutable rootResult : LinkedComponent option = None
                let mutable linkErr : WasiErrno option = None

                let coreFuncTypeOpt (instCnt: int) (wIdx: int) (fIdx: int) : WasmFuncType option =
                    if wIdx < 0 || wIdx >= instCnt || fIdx < 0 then None
                    else
                        let tMod = wasmInsts.[wIdx].Mod
                        if fIdx < tMod.Imports.Length then
                            let ti = tMod.Imports.[fIdx].TypeIdx
                            if ti >= 0 && ti < tMod.Types.Length then Some tMod.Types.[ti]
                            else None
                        else
                            let localIdx = fIdx - tMod.Imports.Length
                            if localIdx >= 0 && localIdx < tMod.FuncTypeIdxs.Length then
                                let ti = tMod.FuncTypeIdxs.[localIdx]
                                if ti >= 0 && ti < tMod.Types.Length then Some tMod.Types.[ti]
                                else None
                            else None

                let validateCompFuncLiftSig (instCnt: int) (wIdx: int) (fIdx: int) (lSigOpt: CompFuncSig option) (expectedSigOpt: CompFuncSig option) : bool =
                    let effSig = if expectedSigOpt.IsSome then expectedSigOpt else lSigOpt
                    let coreOk =
                        match effSig with
                        | None -> true
                        | Some fs ->
                            match coreFuncTypeOpt instCnt wIdx fIdx with
                            | Some ct -> wasmTypesMatch (expectedCoreSig fs false) ct
                            | None -> false
                    let pairOk =
                        match expectedSigOpt, lSigOpt with
                        | Some eFs, Some lFs ->
                            wasmTypesMatch (expectedCoreSig eFs false) (expectedCoreSig lFs false)
                            && wasmTypesMatch (expectedCoreSig eFs true) (expectedCoreSig lFs true)
                        | _ -> true
                    coreOk && pairOk

                let validateHostFuncSig (iface: string) (field: string) (sigOpt: CompFuncSig option) : bool =
                    match sigOpt with
                    | None -> true
                    | Some fs ->
                        match hostImportCoreTypeOpt (stripInterfaceVersion iface) field with
                        | Some ct -> wasmTypesMatch (expectedCoreSig fs false) ct
                        | None -> false

                let resolveCoreFuncToTarget (fr: LinkFrame) (cfIdx: int) : WasiResult<struct (int * int * bool)> =
                    if cfIdx < 0 || cfIdx >= fr.CoreFuncCnt then Err Inval
                    else
                        match fr.CoreFuncs.[cfIdx] with
                        | LCoreFuncExport (wIdx, fIdx) -> Ok (struct (wIdx, fIdx, false))
                        | LCoreFuncBridgeExport (wIdx, fIdx) -> Ok (struct (wIdx, fIdx, true))
                        | LCoreFuncLowered (LCompFuncLift (wIdx, fIdx, _, _, _, _), _, _) -> Ok (struct (wIdx, fIdx, true))
                        | _ -> Err Inval

                let resolveReallocFunc (fr: LinkFrame) (rIdx: int) : WasiResult<struct (int * int)> =
                    if rIdx < 0 || rIdx >= fr.CoreFuncCnt then Err Inval
                    else
                        match fr.CoreFuncs.[rIdx] with
                        | LCoreFuncExport (wIdx, fIdx) ->
                            let tMod = wasmInsts.[wIdx].Mod
                            let localIdx = fIdx - tMod.Imports.Length
                            if localIdx < 0 || localIdx >= tMod.FuncTypeIdxs.Length then Err Inval
                            elif not (isReallocSig tMod.Types.[tMod.FuncTypeIdxs.[localIdx]]) then Err Inval
                            else Ok (struct (wIdx, fIdx))
                        | _ -> Err Inval

                let validateCanonOpts (fr: LinkFrame) (opts: ComponentCanonOpt[]) (allowPostReturn: bool)
                    : WasiResult<struct (LinkedCoreMem option * (struct (int * int)) option * (struct (int * int)) option)> =
                    let mutable memOpt : LinkedCoreMem option = None
                    let mutable reallocOpt : (struct (int * int)) option = None
                    let mutable prOpt : (struct (int * int)) option = None
                    let mutable err : WasiErrno option = None
                    let mutable i = 0
                    while i < opts.Length && err.IsNone do
                        match opts.[i] with
                        | CanonUtf8 | CanonUtf16 | CanonCompactUtf16 -> ()
                        | CanonMemory mIdx ->
                            if mIdx < 0 || mIdx >= fr.CoreMemCnt then err <- Some Inval
                            else memOpt <- Some fr.CoreMems.[mIdx]
                        | CanonRealloc rIdx ->
                            match resolveReallocFunc fr rIdx with
                            | Ok pair -> reallocOpt <- Some pair
                            | Err e -> err <- Some e
                        | CanonPostReturn prIdx ->
                            if not allowPostReturn then err <- Some Inval
                            else
                                match resolveCoreFuncToTarget fr prIdx with
                                | Ok (struct (wIdx, fIdx, _)) -> prOpt <- Some (struct (wIdx, fIdx))
                                | Err e -> err <- Some e
                        i <- i + 1
                    match err with
                    | Some e -> Err e
                    | None -> Ok (struct (memOpt, reallocOpt, prOpt))

                let resolveCoreFuncBinding (callerOwnerId: int) (cf: LinkedCoreFunc) (impType: WasmFuncType) : WasiResult<LinkedImportBinding> =
                    match cf with
                    | LCoreFuncHost (iface, field) ->
                        if not (isGrantedCoreImport host iface field) then Err NoSys
                        else
                            match hostImportCoreTypeOpt (stripInterfaceVersion iface) field with
                            | Some ct when wasmTypesMatch impType ct -> Ok (BindHost (iface, field))
                            | _ -> Err Inval
                    | LCoreFuncLowered (LCompFuncHost (iface, field, sigOpt), _, _) ->
                        if not (isGrantedCoreImport host iface field) then Err NoSys
                        elif not (validateHostFuncSig iface field sigOpt) then Err Inval
                        else
                            match sigOpt with
                            | Some fs when not (wasmTypesMatch impType (expectedCoreSig fs false)) -> Err Inval
                            | None ->
                                match hostImportCoreTypeOpt (stripInterfaceVersion iface) field with
                                | Some ct when wasmTypesMatch impType ct -> Ok (BindHost (iface, field))
                                | _ -> Err Inval
                            | _ -> Ok (BindHost (iface, field))
                    | LCoreFuncExport (wIdx, fIdx) ->
                        let tMod = wasmInsts.[wIdx].Mod
                        let localIdx = fIdx - tMod.Imports.Length
                        if localIdx < 0 || localIdx >= tMod.FuncTypeIdxs.Length then Err Inval
                        elif not (wasmTypesMatch impType tMod.Types.[tMod.FuncTypeIdxs.[localIdx]]) then Err Inval
                        else Ok (BindCoreFunc (wIdx, fIdx, false))
                    | LCoreFuncBridgeExport (wIdx, fIdx) ->
                        let tMod = wasmInsts.[wIdx].Mod
                        let localIdx = fIdx - tMod.Imports.Length
                        if localIdx < 0 || localIdx >= tMod.FuncTypeIdxs.Length then Err Inval
                        elif not (wasmTypesMatch impType tMod.Types.[tMod.FuncTypeIdxs.[localIdx]]) then Err Inval
                        else Ok (BindCoreFunc (wIdx, fIdx, true))
                    | LCoreFuncLowered (LCompFuncLift (wIdx, fIdx, prOpt, sigOpt, calleeMem, calleeRealloc), callerMem, callerRealloc) ->
                        if not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx sigOpt sigOpt) then Err Inval
                        else
                        match sigOpt with
                        | Some fs when fs.NeedsMarshal ->
                            let expTy = expectedCoreSig fs true
                            if not (wasmTypesMatch impType expTy) then Err Inval
                            elif (fs.ParamsNeedMem || fs.ResultNeedMem || fs.IsIndirectParams || fs.IsIndirectResult) && calleeMem.IsNone then Err Inval
                            elif (fs.ParamsNeedMem || fs.IsIndirectParams) && calleeRealloc.IsNone then Err Inval
                            elif (fs.ParamsNeedMem || fs.ResultNeedMem || fs.IsIndirectParams || fs.IsIndirectResult) && callerMem.IsNone then Err Inval
                            elif fs.ResultNeedMem && callerRealloc.IsNone then Err Inval
                            elif bridgeCnt >= bridges.Length then Err NoSpc
                            else
                                let bIdx = bridgeCnt
                                bridges.[bIdx] <- {
                                    Sig = fs
                                    CallerOwnerId = callerOwnerId
                                    CalleeOwnerId = wasmInsts.[wIdx].OwnerId
                                    CallerMem = callerMem
                                    CallerRealloc = callerRealloc
                                    CalleeInstIdx = wIdx
                                    CalleeFuncIdx = fIdx
                                    CalleeMem = calleeMem
                                    CalleeRealloc = calleeRealloc
                                    CalleePostReturn = prOpt
                                }
                                bridgeCnt <- bridgeCnt + 1
                                Ok (BindTypedBridge bIdx)
                        | _ ->
                            match coreFuncTypeOpt wasmInstCnt wIdx fIdx with
                            | None -> Err Inval
                            | Some ct ->
                                if not (wasmTypesMatch impType ct) then Err Inval
                                else Ok (BindCoreFunc (wIdx, fIdx, true))
                    | LCoreFuncResourceOp (op, ownerId, resTypeId, dtor) ->
                        let sigOk =
                            match op with
                            | ResOpNew ->
                                impType.Params.Length = 1 && impType.Params.[0] = 0x7Fuy
                                && impType.Results.Length = 1 && impType.Results.[0] = 0x7Fuy
                            | ResOpRep ->
                                impType.Params.Length = 1 && impType.Params.[0] = 0x7Fuy
                                && impType.Results.Length = 1 && impType.Results.[0] = 0x7Fuy
                            | ResOpDrop ->
                                impType.Params.Length = 1 && impType.Params.[0] = 0x7Fuy
                                && impType.Results.Length = 0
                        if not sigOk then Err Inval
                        else Ok (BindResourceOp (op, ownerId, resTypeId, dtor))

                while fsp >= 0 && linkErr.IsNone do
                    let fr = frameStack.[fsp]
                    if fr.DeclIdx >= fr.Comp.RootDecls.Length then
                        // Current frame finished linking all declarations!
                        if fsp = 0 then
                            match checkCoreCallGraphAcyclic wasmInsts bridges wasmInstCnt with
                            | Err e -> linkErr <- Some e
                            | Ok () ->
                                rootResult <- Some {
                                    Host = host
                                    OwnerId = fr.OwnerId
                                    Parsed = fr.Comp
                                    WasmInstances = Array.sub wasmInsts 0 wasmInstCnt
                                    Bridges = Array.sub bridges 0 bridgeCnt
                                    CoreFuncs = Array.sub fr.CoreFuncs 0 fr.CoreFuncCnt
                                    CompFuncs = Array.sub fr.CompFuncs 0 fr.CompFuncCnt
                                    CompInstances = Array.sub fr.CompInsts 0 fr.CompInstCnt
                                    CompValues = Array.sub fr.CompValues 0 fr.CompValueCnt
                                    Exports = Array.sub fr.Exports 0 fr.ExportCnt
                                    StartExecuted = fr.StartExecuted
                                    Revoked = false
                                }
                                fsp <- -1
                        else
                            let childObj : LinkedNestedComp = {
                                OwnerId = fr.OwnerId
                                CompTypes = Array.sub fr.CompTypes 0 fr.CompTypeCnt
                                CompFuncs = Array.sub fr.CompFuncs 0 fr.CompFuncCnt
                                CompInstances = Array.sub fr.CompInsts 0 fr.CompInstCnt
                                CompValues = Array.sub fr.CompValues 0 fr.CompValueCnt
                                Exports = Array.sub fr.Exports 0 fr.ExportCnt
                                StartExecuted = fr.StartExecuted
                                Revoked = false
                            }
                            fsp <- fsp - 1
                            let parent = frameStack.[fsp]
                            if parent.CompInstCnt >= parent.CompInsts.Length then
                                linkErr <- Some NoSpc
                            else
                                parent.CompInsts.[parent.CompInstCnt] <- LCompInstNested childObj
                                parent.CompInstCnt <- parent.CompInstCnt + 1
                    else
                        let decl = fr.Comp.RootDecls.[fr.DeclIdx]
                        fr.DeclIdx <- fr.DeclIdx + 1
                        match decl with
                        | DeclCoreType _ ->
                            fr.CoreTypeCnt <- fr.CoreTypeCnt + 1
                        | DeclType tIdx ->
                            if fr.CompTypeCnt >= fr.CompTypes.Length then linkErr <- Some NoSpc
                            else
                                let tDef = fr.Comp.Types.[tIdx].Def
                                match tDef with
                                | CtDefResource (_, dtorOpt) ->
                                    match allocGuestResourceType host with
                                    | Err e -> linkErr <- Some e
                                    | Ok resTypeId ->
                                        let mutable dtorResolved = ResDtorNone
                                        match dtorOpt with
                                        | None -> ()
                                        | Some dtorCoreFnIdx ->
                                            if dtorCoreFnIdx < 0 || dtorCoreFnIdx >= fr.CoreFuncCnt then
                                                linkErr <- Some Inval
                                            else
                                                match fr.CoreFuncs.[dtorCoreFnIdx] with
                                                | LCoreFuncExport (wIdx, fIdx) ->
                                                    let tMod = wasmInsts.[wIdx].Mod
                                                    let localIdx = fIdx - tMod.Imports.Length
                                                    if localIdx < 0 || localIdx >= tMod.FuncTypeIdxs.Length then
                                                        linkErr <- Some Inval
                                                    else
                                                        let ft = tMod.Types.[tMod.FuncTypeIdxs.[localIdx]]
                                                        if ft.Params.Length <> 1 || ft.Params.[0] <> 0x7Fuy || ft.Results.Length <> 0 then
                                                            linkErr <- Some Inval
                                                        else
                                                            dtorResolved <- ResDtorWasm (wIdx, fIdx)
                                                | _ -> linkErr <- Some Inval
                                        if linkErr.IsNone then
                                            fr.CompTypes.[fr.CompTypeCnt] <- {
                                                CabiTy = None
                                                FuncSig = None
                                                ResourceId = resTypeId
                                                ResourceDtor = dtorResolved
                                            }
                                            fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                | _ ->
                                    let entry = resolveCompTypeDef fr.CompTypes fr.CompTypeCnt tDef
                                    fr.CompTypes.[fr.CompTypeCnt] <- entry
                                    fr.CompTypeCnt <- fr.CompTypeCnt + 1
                        | DeclNestedComponent ->
                            if fr.NestedDeclIdx >= fr.Comp.NestedComponents.Length then linkErr <- Some Inval
                            elif fr.NestedCompCnt >= fr.NestedComps.Length then linkErr <- Some NoSpc
                            else
                                fr.NestedComps.[fr.NestedCompCnt] <- fr.Comp.NestedComponents.[fr.NestedDeclIdx]
                                fr.NestedCompCnt <- fr.NestedCompCnt + 1
                                fr.NestedDeclIdx <- fr.NestedDeclIdx + 1
                        | DeclCoreModule mIdx ->
                            match parseWasmModule fr.Comp.CoreModules.[mIdx] pageCap with
                            | Err e -> linkErr <- Some e
                            | Ok pm ->
                                if fr.CoreModCnt >= fr.CoreMods.Length then linkErr <- Some NoSpc
                                else
                                    fr.CoreMods.[fr.CoreModCnt] <- pm
                                    fr.CoreModCnt <- fr.CoreModCnt + 1
                        | DeclImport impIdx ->
                            let imp = fr.Comp.Imports.[impIdx]
                            let impBorrowRet =
                                match imp.Kind with
                                | CompExtFunc when imp.TypeIdx >= 0 && imp.TypeIdx < fr.CompTypeCnt ->
                                    match fr.CompTypes.[imp.TypeIdx].FuncSig with
                                    | Some fs -> fs.ResultHasBorrow
                                    | None -> false
                                | _ -> false
                            if impBorrowRet then linkErr <- Some Inval
                            else
                            match findInstArg fr.InstArgs imp.Name with
                            | Some matched ->
                                match imp.Kind, matched.Binding with
                                | CompExtInstance, RbCompInst ci ->
                                    if fr.CompInstCnt >= fr.CompInsts.Length then linkErr <- Some NoSpc
                                    else fr.CompInsts.[fr.CompInstCnt] <- ci; fr.CompInstCnt <- fr.CompInstCnt + 1
                                | CompExtFunc, RbCompFunc cf ->
                                    if fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                    else
                                        let impSigOpt =
                                            if imp.TypeIdx >= 0 && imp.TypeIdx < fr.CompTypeCnt then fr.CompTypes.[imp.TypeIdx].FuncSig
                                            else None
                                        match cf with
                                        | LCompFuncLift (wIdx, fIdx, prOpt, lSigOpt, lMem, lRealloc) ->
                                            if not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx lSigOpt impSigOpt) then
                                                linkErr <- Some Inval
                                            else
                                                let effSig = if lSigOpt.IsSome then lSigOpt else impSigOpt
                                                fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncLift (wIdx, fIdx, prOpt, effSig, lMem, lRealloc)
                                                fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                        | LCompFuncHost (iface, field, lSigOpt) ->
                                            let effSig = if lSigOpt.IsSome then lSigOpt else impSigOpt
                                            let pairOk =
                                                match impSigOpt, lSigOpt with
                                                | Some eFs, Some lFs ->
                                                    wasmTypesMatch (expectedCoreSig eFs false) (expectedCoreSig lFs false)
                                                    && wasmTypesMatch (expectedCoreSig eFs true) (expectedCoreSig lFs true)
                                                | _ -> true
                                            if not pairOk || not (validateHostFuncSig iface field effSig) then
                                                linkErr <- Some Inval
                                            else
                                                fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncHost (iface, field, effSig)
                                                fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                | CompExtValue, RbCompVal v ->
                                    if fr.CompValueCnt >= fr.CompValues.Length then linkErr <- Some NoSpc
                                    else fr.CompValues.[fr.CompValueCnt] <- v; fr.CompValueCnt <- fr.CompValueCnt + 1
                                | CompExtType, RbCompType ct ->
                                    if fr.CompTypeCnt >= fr.CompTypes.Length then linkErr <- Some NoSpc
                                    else fr.CompTypes.[fr.CompTypeCnt] <- ct; fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                | CompExtCoreModule, RbCoreMod cm ->
                                    if fr.CoreModCnt >= fr.CoreMods.Length then linkErr <- Some NoSpc
                                    else fr.CoreMods.[fr.CoreModCnt] <- cm; fr.CoreModCnt <- fr.CoreModCnt + 1
                                | CompExtComponent, RbNestedComp nb ->
                                    if fr.NestedCompCnt >= fr.NestedComps.Length then linkErr <- Some NoSpc
                                    else fr.NestedComps.[fr.NestedCompCnt] <- nb; fr.NestedCompCnt <- fr.NestedCompCnt + 1
                                | _ -> linkErr <- Some Inval
                            | None ->
                                let mutable impHashPos = -1
                                let mutable impHi = 0
                                while impHi < imp.Name.Length && impHashPos < 0 do
                                    if imp.Name.[impHi] = '#' then impHashPos <- impHi
                                    impHi <- impHi + 1
                                let impGranted =
                                    match imp.Kind with
                                    | CompExtFunc when impHashPos > 0 && impHashPos + 1 < imp.Name.Length ->
                                        isGrantedCoreImport host (stripInterfaceVersion (imp.Name.Substring(0, impHashPos))) (imp.Name.Substring(impHashPos + 1))
                                    | _ -> isGrantedComponentImport host imp.Name
                                if not impGranted then
                                    linkErr <- Some NoSys
                                else
                                    let stripped = stripInterfaceVersion imp.Name
                                    match imp.Kind with
                                    | CompExtInstance ->
                                        if fr.CompInstCnt >= fr.CompInsts.Length then linkErr <- Some NoSpc
                                        else
                                            fr.CompInsts.[fr.CompInstCnt] <- LCompInstHost stripped
                                            fr.CompInstCnt <- fr.CompInstCnt + 1
                                    | CompExtFunc ->
                                        if fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                        else
                                            let iface, field =
                                                if impHashPos > 0 && impHashPos + 1 < imp.Name.Length then
                                                    stripInterfaceVersion (imp.Name.Substring(0, impHashPos)), imp.Name.Substring(impHashPos + 1)
                                                else stripped, ""
                                            let impSigOpt =
                                                if imp.TypeIdx >= 0 && imp.TypeIdx < fr.CompTypeCnt then fr.CompTypes.[imp.TypeIdx].FuncSig
                                                else None
                                            fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncHost (iface, field, impSigOpt)
                                            fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                    | CompExtCoreModule -> linkErr <- Some NoSys
                                    | CompExtType ->
                                        if fr.CompTypeCnt >= fr.CompTypes.Length then linkErr <- Some NoSpc
                                        else
                                            fr.CompTypes.[fr.CompTypeCnt] <- emptyCompTypeEntry
                                            fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                    | CompExtValue ->
                                        if fr.CompValueCnt >= fr.CompValues.Length then linkErr <- Some NoSpc
                                        else
                                            fr.CompValues.[fr.CompValueCnt] <- 0L
                                            fr.CompValueCnt <- fr.CompValueCnt + 1
                                    | CompExtComponent -> linkErr <- Some NoSys
                        | DeclCoreInstance ciIdx ->
                            match fr.Comp.CoreInstances.[ciIdx] with
                            | CoreInstFromExports exps ->
                                let mutable ei = 0
                                while ei < exps.Length && linkErr.IsNone do
                                    let ex = exps.[ei]
                                    let valid =
                                        match int ex.CoreSort with
                                        | 0x00 -> ex.Index >= 0 && ex.Index < fr.CoreFuncCnt
                                        | 0x01 -> ex.Index >= 0 && ex.Index < fr.CoreTableCnt
                                        | 0x02 -> ex.Index >= 0 && ex.Index < fr.CoreMemCnt
                                        | 0x03 -> ex.Index >= 0 && ex.Index < fr.CoreGlobalCnt
                                        | 0x10 -> ex.Index >= 0 && ex.Index < fr.CoreTypeCnt
                                        | 0x11 -> ex.Index >= 0 && ex.Index < fr.CoreModCnt
                                        | 0x12 ->
                                            if ex.Index = fr.CoreInstCnt then linkErr <- Some Loop
                                            ex.Index >= 0 && ex.Index < fr.CoreInstCnt
                                        | _ -> false
                                    if linkErr.IsNone && not valid then linkErr <- Some Inval
                                    ei <- ei + 1
                                if linkErr.IsNone then
                                    if fr.CoreInstCnt >= fr.CoreInsts.Length then linkErr <- Some NoSpc
                                    else
                                        fr.CoreInsts.[fr.CoreInstCnt] <- LCoreInstFromExports exps
                                        fr.CoreInstCnt <- fr.CoreInstCnt + 1
                            | CoreInstInstantiate (modIdx, args) ->
                                if modIdx < 0 || modIdx >= fr.CoreModCnt then linkErr <- Some Inval
                                else
                                    let mutable ai = 0
                                    while ai < args.Length && linkErr.IsNone do
                                        let aIdx = args.[ai].InstanceIdx
                                        if aIdx = fr.CoreInstCnt then linkErr <- Some Loop
                                        elif aIdx < 0 || aIdx >= fr.CoreInstCnt then linkErr <- Some Inval
                                        ai <- ai + 1
                                    if linkErr.IsNone then
                                        let pm = fr.CoreMods.[modIdx]
                                        let bindings = Array.zeroCreate<LinkedImportBinding> pm.Imports.Length
                                        let mutable ii = 0
                                        while ii < pm.Imports.Length && linkErr.IsNone do
                                            let imp = pm.Imports.[ii]
                                            let impType = pm.Types.[imp.TypeIdx]
                                            let mutable argInstIdx = -1
                                            let mutable k = 0
                                            while k < args.Length && argInstIdx < 0 do
                                                if args.[k].Name = imp.Module then argInstIdx <- args.[k].InstanceIdx
                                                k <- k + 1
                                            if argInstIdx < 0 then
                                                if not (isGrantedCoreImport host imp.Module imp.Name) then
                                                    linkErr <- Some NoSys
                                                else
                                                    match hostImportCoreTypeOpt (stripInterfaceVersion imp.Module) imp.Name with
                                                    | Some ct when wasmTypesMatch impType ct ->
                                                        bindings.[ii] <- BindHost (imp.Module, imp.Name)
                                                    | _ ->
                                                        linkErr <- Some Inval
                                            else
                                                match fr.CoreInsts.[argInstIdx] with
                                                | LCoreInstFromExports exps ->
                                                    let mutable exMatch : CoreInlineExport option = None
                                                    let mutable ek = 0
                                                    while ek < exps.Length && exMatch.IsNone do
                                                        if exps.[ek].CoreSort = 0x00uy && exps.[ek].Name = imp.Name then
                                                            exMatch <- Some exps.[ek]
                                                        ek <- ek + 1
                                                    match exMatch with
                                                    | None -> linkErr <- Some NoEnt
                                                    | Some ex ->
                                                        if ex.Index < 0 || ex.Index >= fr.CoreFuncCnt then linkErr <- Some Inval
                                                        else
                                                            match resolveCoreFuncBinding fr.OwnerId fr.CoreFuncs.[ex.Index] impType with
                                                            | Ok b -> bindings.[ii] <- b
                                                            | Err e -> linkErr <- Some e
                                                | LCoreInstModule wIdx ->
                                                    let fIdx = findCoreModuleExport wasmInsts.[wIdx].Mod imp.Name 0x00uy
                                                    if fIdx < 0 then linkErr <- Some NoEnt
                                                    else
                                                        let tMod = wasmInsts.[wIdx].Mod
                                                        let localIdx = fIdx - tMod.Imports.Length
                                                        if localIdx < 0 || localIdx >= tMod.FuncTypeIdxs.Length then
                                                            if fIdx < tMod.Imports.Length then
                                                                let impTi = tMod.Imports.[fIdx].TypeIdx
                                                                if impTi < 0 || impTi >= tMod.Types.Length || not (wasmTypesMatch impType tMod.Types.[impTi]) then
                                                                    linkErr <- Some Inval
                                                                else
                                                                    let b = wasmInsts.[wIdx].BoundImports.[fIdx]
                                                                    match b with
                                                                    | BindHost (hm, hf) ->
                                                                        if not (isGrantedCoreImport host hm hf) then linkErr <- Some NoSys
                                                                        else
                                                                            match hostImportCoreTypeOpt (stripInterfaceVersion hm) hf with
                                                                            | Some ct when wasmTypesMatch impType ct -> bindings.[ii] <- b
                                                                            | _ -> linkErr <- Some Inval
                                                                    | BindCoreFunc _ | BindTypedBridge _ | BindResourceOp _ -> bindings.[ii] <- b
                                                            else linkErr <- Some Inval
                                                        elif not (wasmTypesMatch impType tMod.Types.[tMod.FuncTypeIdxs.[localIdx]]) then
                                                            linkErr <- Some Inval
                                                        else
                                                            bindings.[ii] <- BindCoreFunc (wIdx, fIdx, false)
                                            ii <- ii + 1
                                        if linkErr.IsNone then
                                            if wasmInstCnt >= wasmInsts.Length || fr.CoreInstCnt >= fr.CoreInsts.Length then
                                                linkErr <- Some NoSpc
                                            else
                                                match instantiateParsedModuleOwned fr.OwnerId pm bindings with
                                                | Err e -> linkErr <- Some e
                                                | Ok lwi ->
                                                    let wIdx = wasmInstCnt
                                                    wasmInsts.[wIdx] <- lwi
                                                    wasmInstCnt <- wasmInstCnt + 1
                                                    fr.CoreInsts.[fr.CoreInstCnt] <- LCoreInstModule wIdx
                                                    fr.CoreInstCnt <- fr.CoreInstCnt + 1
                        | DeclInstance instIdx ->
                            match fr.Comp.Instances.[instIdx] with
                            | CompInstFromExports exps ->
                                let mutable ei = 0
                                while ei < exps.Length && linkErr.IsNone do
                                    let ex = exps.[ei]
                                    let valid =
                                        match int ex.Sort with
                                        | 0x00 ->
                                            match int ex.CoreSort with
                                            | 0x00 -> ex.Index >= 0 && ex.Index < fr.CoreFuncCnt
                                            | 0x01 -> ex.Index >= 0 && ex.Index < fr.CoreTableCnt
                                            | 0x02 -> ex.Index >= 0 && ex.Index < fr.CoreMemCnt
                                            | 0x03 -> ex.Index >= 0 && ex.Index < fr.CoreGlobalCnt
                                            | 0x10 -> ex.Index >= 0 && ex.Index < fr.CoreTypeCnt
                                            | 0x11 -> ex.Index >= 0 && ex.Index < fr.CoreModCnt
                                            | 0x12 -> ex.Index >= 0 && ex.Index < fr.CoreInstCnt
                                            | _ -> false
                                        | 0x01 -> ex.Index >= 0 && ex.Index < fr.CompFuncCnt
                                        | 0x02 -> ex.Index >= 0 && ex.Index < fr.CompValueCnt
                                        | 0x03 -> ex.Index >= 0 && ex.Index < fr.CompTypeCnt
                                        | 0x04 -> ex.Index >= 0 && ex.Index < fr.NestedCompCnt
                                        | 0x05 ->
                                            if ex.Index = fr.CompInstCnt then linkErr <- Some Loop
                                            ex.Index >= 0 && ex.Index < fr.CompInstCnt
                                        | _ -> false
                                    if linkErr.IsNone && not valid then linkErr <- Some Inval
                                    ei <- ei + 1
                                if linkErr.IsNone then
                                    if fr.CompInstCnt >= fr.CompInsts.Length then linkErr <- Some NoSpc
                                    else
                                        fr.CompInsts.[fr.CompInstCnt] <- LCompInstFromExports exps
                                        fr.CompInstCnt <- fr.CompInstCnt + 1
                            | CompInstInstantiate (cIdx, args) ->
                                if cIdx < 0 || cIdx >= fr.NestedCompCnt then linkErr <- Some Inval
                                elif fsp + 1 >= maxComponentDepth then linkErr <- Some Overflow
                                else
                                    let resolvedArgs = Array.zeroCreate<ResolvedInstArg> args.Length
                                    let mutable ai = 0
                                    while ai < args.Length && linkErr.IsNone do
                                        let a = args.[ai]
                                        let bOpt : ResolvedCompBinding option =
                                            match int a.Sort with
                                            | 0x00 ->
                                                match int a.CoreSort with
                                                | 0x00 -> if a.Index >= 0 && a.Index < fr.CoreFuncCnt then Some (RbCoreFunc fr.CoreFuncs.[a.Index]) else None
                                                | 0x01 -> if a.Index >= 0 && a.Index < fr.CoreTableCnt then Some RbCoreUnit else None
                                                | 0x02 -> if a.Index >= 0 && a.Index < fr.CoreMemCnt then Some (RbCoreMem fr.CoreMems.[a.Index]) else None
                                                | 0x03 -> if a.Index >= 0 && a.Index < fr.CoreGlobalCnt then Some RbCoreUnit else None
                                                | 0x10 -> if a.Index >= 0 && a.Index < fr.CoreTypeCnt then Some RbCoreUnit else None
                                                | 0x11 -> if a.Index >= 0 && a.Index < fr.CoreModCnt then Some (RbCoreMod fr.CoreMods.[a.Index]) else None
                                                | 0x12 -> if a.Index >= 0 && a.Index < fr.CoreInstCnt then Some (RbCoreInst fr.CoreInsts.[a.Index]) else None
                                                | _ -> None
                                            | 0x01 -> if a.Index >= 0 && a.Index < fr.CompFuncCnt then Some (RbCompFunc fr.CompFuncs.[a.Index]) else None
                                            | 0x02 -> if a.Index >= 0 && a.Index < fr.CompValueCnt then Some (RbCompVal fr.CompValues.[a.Index]) else None
                                            | 0x03 -> if a.Index >= 0 && a.Index < fr.CompTypeCnt then Some (RbCompType fr.CompTypes.[a.Index]) else None
                                            | 0x04 -> if a.Index >= 0 && a.Index < fr.NestedCompCnt then Some (RbNestedComp fr.NestedComps.[a.Index]) else None
                                            | 0x05 ->
                                                if a.Index = fr.CompInstCnt then linkErr <- Some Loop; None
                                                elif a.Index >= 0 && a.Index < fr.CompInstCnt then Some (RbCompInst fr.CompInsts.[a.Index])
                                                else None
                                            | _ -> None
                                        match bOpt with
                                        | Some rb -> resolvedArgs.[ai] <- { Name = a.Name; Binding = rb }
                                        | None -> if linkErr.IsNone then linkErr <- Some Inval
                                        ai <- ai + 1
                                    if linkErr.IsNone then
                                        let childBin = fr.NestedComps.[cIdx]
                                        match parseComponentAtDepth childBin (fr.Depth + 1) with
                                        | Err e -> linkErr <- Some e
                                        | Ok childParsed ->
                                            match createChildOwner host fr.OwnerId with
                                            | Err e -> linkErr <- Some e
                                            | Ok childOwnerId ->
                                                host.OwnerDtorHooks.[childOwnerId] <- Some runOwnerDtor
                                                let childFrame = newLinkFrame childParsed (fr.Depth + 1) childOwnerId fsp resolvedArgs
                                                fsp <- fsp + 1
                                                frameStack.[fsp] <- childFrame
                        | DeclAlias alIdx ->
                            let al = fr.Comp.Aliases.[alIdx]
                            match al.Target with
                            | AliasCoreExport (ciIdx, name) ->
                                if ciIdx < 0 || ciIdx >= fr.CoreInstCnt then linkErr <- Some Inval
                                else
                                    match int al.CoreSort with
                                    | 0x00 -> // core:func
                                        match fr.CoreInsts.[ciIdx] with
                                        | LCoreInstModule wIdx ->
                                            let fIdx = findCoreModuleExport wasmInsts.[wIdx].Mod name 0x00uy
                                            if fIdx < 0 then linkErr <- Some NoEnt
                                            elif fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                let tMod = wasmInsts.[wIdx].Mod
                                                if fIdx < tMod.Imports.Length then
                                                    match wasmInsts.[wIdx].BoundImports.[fIdx] with
                                                    | BindHost (hm, hf) ->
                                                        fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncHost (hm, hf)
                                                        fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                                                    | BindCoreFunc (tw, tf, isBridge) ->
                                                        if isBridge then
                                                            fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncBridgeExport (tw, tf)
                                                        else
                                                            fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncExport (tw, tf)
                                                        fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                                                    | BindTypedBridge _ ->
                                                        // Never unwrap a typed bridge directly to its raw callee export,
                                                        // which would bypass canonical ABI marshaling and handle transfer.
                                                        linkErr <- Some Inval
                                                    | BindResourceOp (op, oid, rtid, dtor) ->
                                                        fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncResourceOp (op, oid, rtid, dtor)
                                                        fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                                                else
                                                    fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncExport (wIdx, fIdx)
                                                    fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                                        | LCoreInstFromExports exps ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < exps.Length && foundIdx < 0 do
                                                if exps.[ek].CoreSort = 0x00uy && exps.[ek].Name = name then
                                                    foundIdx <- exps.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= fr.CoreFuncCnt then linkErr <- Some NoEnt
                                            elif fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CoreFuncs.[fr.CoreFuncCnt] <- fr.CoreFuncs.[foundIdx]
                                                fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                                    | 0x02 -> // core:memory
                                        match fr.CoreInsts.[ciIdx] with
                                        | LCoreInstModule wIdx ->
                                            let mIdx = findCoreModuleExport wasmInsts.[wIdx].Mod name 0x02uy
                                            if mIdx < 0 then linkErr <- Some NoEnt
                                            elif fr.CoreMemCnt >= fr.CoreMems.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CoreMems.[fr.CoreMemCnt] <- { InstIdx = wIdx; MemIdx = mIdx }
                                                fr.CoreMemCnt <- fr.CoreMemCnt + 1
                                        | LCoreInstFromExports exps ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < exps.Length && foundIdx < 0 do
                                                if exps.[ek].CoreSort = 0x02uy && exps.[ek].Name = name then
                                                    foundIdx <- exps.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= fr.CoreMemCnt then linkErr <- Some NoEnt
                                            elif fr.CoreMemCnt >= fr.CoreMems.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CoreMems.[fr.CoreMemCnt] <- fr.CoreMems.[foundIdx]
                                                fr.CoreMemCnt <- fr.CoreMemCnt + 1
                                    | 0x01 -> fr.CoreTableCnt <- fr.CoreTableCnt + 1
                                    | 0x03 -> fr.CoreGlobalCnt <- fr.CoreGlobalCnt + 1
                                    | 0x10 -> fr.CoreTypeCnt <- fr.CoreTypeCnt + 1
                                    | 0x11 -> fr.CoreModCnt <- fr.CoreModCnt + 1
                                    | 0x12 -> fr.CoreInstCnt <- fr.CoreInstCnt + 1
                                    | _ -> linkErr <- Some Inval
                            | AliasExport (instIdx, name) ->
                                if instIdx < 0 || instIdx >= fr.CompInstCnt then linkErr <- Some Inval
                                else
                                    match int al.Sort with
                                    | 0x01 -> // comp:func
                                        match fr.CompInsts.[instIdx] with
                                        | LCompInstHost iface ->
                                            let stripped = stripInterfaceVersion iface
                                            if not (isGrantedCoreImport host stripped name) then linkErr <- Some NoSys
                                            elif fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncHost (stripped, name, None)
                                                fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                        | LCompInstFromExports exps ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < exps.Length && foundIdx < 0 do
                                                if exps.[ek].Sort = 0x01uy && exps.[ek].Name = name then
                                                    foundIdx <- exps.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= fr.CompFuncCnt then linkErr <- Some NoEnt
                                            elif fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CompFuncs.[fr.CompFuncCnt] <- fr.CompFuncs.[foundIdx]
                                                fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                        | LCompInstNested child ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < child.Exports.Length && foundIdx < 0 do
                                                if child.Exports.[ek].Sort = 0x01uy && child.Exports.[ek].Name = name then
                                                    foundIdx <- child.Exports.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= child.CompFuncs.Length then linkErr <- Some NoEnt
                                            elif fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CompFuncs.[fr.CompFuncCnt] <- child.CompFuncs.[foundIdx]
                                                fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                    | 0x02 ->
                                        if fr.CompValueCnt >= fr.CompValues.Length then linkErr <- Some NoSpc
                                        else
                                            match fr.CompInsts.[instIdx] with
                                            | LCompInstNested child ->
                                                let mutable foundIdx = -1
                                                let mutable ek = 0
                                                while ek < child.Exports.Length && foundIdx < 0 do
                                                    if child.Exports.[ek].Sort = 0x02uy && child.Exports.[ek].Name = name then
                                                        foundIdx <- child.Exports.[ek].Index
                                                    ek <- ek + 1
                                                if foundIdx < 0 || foundIdx >= child.CompValues.Length then linkErr <- Some NoEnt
                                                else
                                                    fr.CompValues.[fr.CompValueCnt] <- child.CompValues.[foundIdx]
                                                    fr.CompValueCnt <- fr.CompValueCnt + 1
                                            | _ ->
                                                fr.CompValues.[fr.CompValueCnt] <- 0L
                                                fr.CompValueCnt <- fr.CompValueCnt + 1
                                    | 0x03 ->
                                        if fr.CompTypeCnt >= fr.CompTypes.Length then linkErr <- Some NoSpc
                                        else
                                            match fr.CompInsts.[instIdx] with
                                            | LCompInstNested child ->
                                                let mutable foundIdx = -1
                                                let mutable ek = 0
                                                while ek < child.Exports.Length && foundIdx < 0 do
                                                    if child.Exports.[ek].Sort = 0x03uy && child.Exports.[ek].Name = name then
                                                        foundIdx <- child.Exports.[ek].Index
                                                    ek <- ek + 1
                                                if foundIdx < 0 || foundIdx >= child.CompTypes.Length then linkErr <- Some NoEnt
                                                else
                                                    fr.CompTypes.[fr.CompTypeCnt] <- child.CompTypes.[foundIdx]
                                                    fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                            | LCompInstFromExports exps ->
                                                let mutable foundIdx = -1
                                                let mutable ek = 0
                                                while ek < exps.Length && foundIdx < 0 do
                                                    if exps.[ek].Sort = 0x03uy && exps.[ek].Name = name then
                                                        foundIdx <- exps.[ek].Index
                                                    ek <- ek + 1
                                                if foundIdx < 0 || foundIdx >= fr.CompTypeCnt then linkErr <- Some NoEnt
                                                else
                                                    fr.CompTypes.[fr.CompTypeCnt] <- fr.CompTypes.[foundIdx]
                                                    fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                            | _ ->
                                                fr.CompTypes.[fr.CompTypeCnt] <- emptyCompTypeEntry
                                                fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                    | 0x04 -> fr.NestedCompCnt <- fr.NestedCompCnt + 1
                                    | 0x05 ->
                                        match fr.CompInsts.[instIdx] with
                                        | LCompInstFromExports exps ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < exps.Length && foundIdx < 0 do
                                                if exps.[ek].Sort = 0x05uy && exps.[ek].Name = name then
                                                    foundIdx <- exps.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= fr.CompInstCnt then linkErr <- Some NoEnt
                                            elif fr.CompInstCnt >= fr.CompInsts.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CompInsts.[fr.CompInstCnt] <- fr.CompInsts.[foundIdx]
                                                fr.CompInstCnt <- fr.CompInstCnt + 1
                                        | LCompInstNested child ->
                                            let mutable foundIdx = -1
                                            let mutable ek = 0
                                            while ek < child.Exports.Length && foundIdx < 0 do
                                                if child.Exports.[ek].Sort = 0x05uy && child.Exports.[ek].Name = name then
                                                    foundIdx <- child.Exports.[ek].Index
                                                ek <- ek + 1
                                            if foundIdx < 0 || foundIdx >= child.CompInstances.Length then linkErr <- Some NoEnt
                                            elif fr.CompInstCnt >= fr.CompInsts.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CompInsts.[fr.CompInstCnt] <- child.CompInstances.[foundIdx]
                                                fr.CompInstCnt <- fr.CompInstCnt + 1
                                        | _ -> linkErr <- Some NoSys
                                    | _ -> linkErr <- Some Inval
                            | AliasOuter (outerCt, idx) ->
                                // Walk `outerCt` enclosing frames iteratively (zero host recursion).
                                let mutable tgtIdx = fsp
                                let mutable steps = 0
                                while steps < outerCt && tgtIdx >= 0 do
                                    tgtIdx <- frameStack.[tgtIdx].ParentFrameIdx
                                    steps <- steps + 1
                                if tgtIdx < 0 then linkErr <- Some Inval
                                else
                                    let tgt = frameStack.[tgtIdx]
                                    match int al.Sort with
                                    | 0x00 when al.CoreSort = 0x10uy ->
                                        if idx < 0 || idx >= tgt.CoreTypeCnt then linkErr <- Some Inval
                                        else fr.CoreTypeCnt <- fr.CoreTypeCnt + 1
                                    | 0x00 when al.CoreSort = 0x11uy ->
                                        if idx < 0 || idx >= tgt.CoreModCnt then linkErr <- Some Inval
                                        elif fr.CoreModCnt >= fr.CoreMods.Length then linkErr <- Some NoSpc
                                        else
                                            fr.CoreMods.[fr.CoreModCnt] <- tgt.CoreMods.[idx]
                                            fr.CoreModCnt <- fr.CoreModCnt + 1
                                    | 0x03 ->
                                        if idx < 0 || idx >= tgt.CompTypeCnt then linkErr <- Some Inval
                                        elif fr.CompTypeCnt >= fr.CompTypes.Length then linkErr <- Some NoSpc
                                        else
                                            fr.CompTypes.[fr.CompTypeCnt] <- tgt.CompTypes.[idx]
                                            fr.CompTypeCnt <- fr.CompTypeCnt + 1
                                    | 0x04 ->
                                        if idx < 0 || idx >= tgt.NestedCompCnt then linkErr <- Some Inval
                                        elif fr.NestedCompCnt >= fr.NestedComps.Length then linkErr <- Some NoSpc
                                        else
                                            fr.NestedComps.[fr.NestedCompCnt] <- tgt.NestedComps.[idx]
                                            fr.NestedCompCnt <- fr.NestedCompCnt + 1
                                    | _ -> linkErr <- Some Inval
                        | DeclCanon canIdx ->
                            let can = fr.Comp.Canons.[canIdx]
                            match can.Kind with
                            | CanonLift (coreFnIdx, tIdx) ->
                                if tIdx < 0 || tIdx >= fr.CompTypeCnt then linkErr <- Some Inval
                                elif coreFnIdx < 0 || coreFnIdx >= fr.CoreFuncCnt then linkErr <- Some Inval
                                else
                                    match validateCanonOpts fr can.Options true with
                                    | Err e -> linkErr <- Some e
                                    | Ok (struct (memOpt, reallocOpt, prOpt)) ->
                                        if fr.CompFuncCnt >= fr.CompFuncs.Length then linkErr <- Some NoSpc
                                        else
                                            let sigOpt = fr.CompTypes.[tIdx].FuncSig
                                            let checkLiftOpts () : WasiResult<unit> =
                                                match sigOpt with
                                                | None -> Ok ()
                                                | Some fs ->
                                                    if fs.ResultHasBorrow then Err Inval
                                                    elif (fs.ParamsNeedMem || fs.ResultNeedMem || fs.IsIndirectParams || fs.IsIndirectResult) && memOpt.IsNone then Err Inval
                                                    elif (fs.ParamsNeedMem || fs.IsIndirectParams) && reallocOpt.IsNone then Err Inval
                                                    else Ok ()
                                            match checkLiftOpts () with
                                            | Err e -> linkErr <- Some e
                                            | Ok () ->
                                                match fr.CoreFuncs.[coreFnIdx] with
                                                | LCoreFuncExport (wIdx, fIdx) ->
                                                    if not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx None sigOpt) then linkErr <- Some Inval
                                                    else
                                                        fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncLift (wIdx, fIdx, prOpt, sigOpt, memOpt, reallocOpt)
                                                        fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                                | LCoreFuncBridgeExport (wIdx, fIdx) ->
                                                    if not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx None sigOpt) then linkErr <- Some Inval
                                                    else
                                                        fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncLift (wIdx, fIdx, prOpt, sigOpt, memOpt, reallocOpt)
                                                        fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                                | LCoreFuncLowered (LCompFuncLift (wIdx, fIdx, _, lSig, lMem, lRealloc), _, _) ->
                                                    let effSig = if sigOpt.IsSome then sigOpt else lSig
                                                    let effBorrowOk =
                                                        match effSig with
                                                        | Some fs -> not fs.ResultHasBorrow
                                                        | None -> true
                                                    if not effBorrowOk then linkErr <- Some Inval
                                                    elif not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx lSig sigOpt) then linkErr <- Some Inval
                                                    else
                                                        let effMem = if memOpt.IsSome then memOpt else lMem
                                                        let effRealloc = if reallocOpt.IsSome then reallocOpt else lRealloc
                                                        fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncLift (wIdx, fIdx, prOpt, effSig, effMem, effRealloc)
                                                        fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                                | LCoreFuncHost (iface, field) ->
                                                    if not (validateHostFuncSig iface field sigOpt) then linkErr <- Some Inval
                                                    else
                                                        fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncHost (iface, field, sigOpt)
                                                        fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                                | LCoreFuncLowered (LCompFuncHost (iface, field, lSig), _, _) ->
                                                    let effSig = if sigOpt.IsSome then sigOpt else lSig
                                                    let effBorrowOk =
                                                        match effSig with
                                                        | Some fs -> not fs.ResultHasBorrow
                                                        | None -> true
                                                    let pairOk =
                                                        match sigOpt, lSig with
                                                        | Some eFs, Some lFs ->
                                                            wasmTypesMatch (expectedCoreSig eFs false) (expectedCoreSig lFs false)
                                                            && wasmTypesMatch (expectedCoreSig eFs true) (expectedCoreSig lFs true)
                                                        | _ -> true
                                                    if not effBorrowOk || not pairOk || not (validateHostFuncSig iface field effSig) then linkErr <- Some Inval
                                                    else
                                                        fr.CompFuncs.[fr.CompFuncCnt] <- LCompFuncHost (iface, field, effSig)
                                                        fr.CompFuncCnt <- fr.CompFuncCnt + 1
                                                | LCoreFuncResourceOp _ -> linkErr <- Some NoSys
                            | CanonLower fnIdx ->
                                if fnIdx < 0 || fnIdx >= fr.CompFuncCnt then linkErr <- Some Inval
                                else
                                    match validateCanonOpts fr can.Options false with
                                    | Err e -> linkErr <- Some e
                                    | Ok (struct (memOpt, reallocOpt, _)) ->
                                        let targetCf = fr.CompFuncs.[fnIdx]
                                        let optsOk =
                                            match targetCf with
                                            | LCompFuncLift (wIdx, fIdx, _, Some fs, _, _) ->
                                                if not (validateCompFuncLiftSig wasmInstCnt wIdx fIdx (Some fs) (Some fs)) then Err Inval
                                                elif fs.ResultHasBorrow then Err Inval
                                                elif fs.NeedsMarshal && (fs.ParamsNeedMem || fs.ResultNeedMem || fs.IsIndirectParams || fs.IsIndirectResult) && memOpt.IsNone then Err Inval
                                                elif fs.NeedsMarshal && fs.ResultNeedMem && reallocOpt.IsNone then Err Inval
                                                else Ok ()
                                            | LCompFuncHost (iface, field, Some fs) ->
                                                if not (validateHostFuncSig iface field (Some fs)) then Err Inval
                                                elif fs.ResultHasBorrow then Err Inval
                                                elif fs.NeedsMarshal && (fs.ParamsNeedMem || fs.ResultNeedMem || fs.IsIndirectParams || fs.IsIndirectResult) && memOpt.IsNone then Err Inval
                                                elif fs.NeedsMarshal && fs.ResultNeedMem && reallocOpt.IsNone then Err Inval
                                                else Ok ()
                                            | _ -> Ok ()
                                        match optsOk with
                                        | Err e -> linkErr <- Some e
                                        | Ok () ->
                                            if fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                            else
                                                fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncLowered (targetCf, memOpt, reallocOpt)
                                                fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                            | CanonResourceNew tIdx ->
                                if tIdx < 0 || tIdx >= fr.CompTypeCnt then linkErr <- Some Inval
                                elif fr.CompTypes.[tIdx].ResourceId <= 0 then linkErr <- Some Inval
                                elif fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                else
                                    let ct = fr.CompTypes.[tIdx]
                                    fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncResourceOp (ResOpNew, fr.OwnerId, ct.ResourceId, ct.ResourceDtor)
                                    fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                            | CanonResourceDrop tIdx ->
                                if tIdx < 0 || tIdx >= fr.CompTypeCnt then linkErr <- Some Inval
                                elif fr.CompTypes.[tIdx].ResourceId <= 0 then linkErr <- Some Inval
                                elif fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                else
                                    let ct = fr.CompTypes.[tIdx]
                                    fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncResourceOp (ResOpDrop, fr.OwnerId, ct.ResourceId, ct.ResourceDtor)
                                    fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                            | CanonResourceRep tIdx ->
                                if tIdx < 0 || tIdx >= fr.CompTypeCnt then linkErr <- Some Inval
                                elif fr.CompTypes.[tIdx].ResourceId <= 0 then linkErr <- Some Inval
                                elif fr.CoreFuncCnt >= fr.CoreFuncs.Length then linkErr <- Some NoSpc
                                else
                                    let ct = fr.CompTypes.[tIdx]
                                    fr.CoreFuncs.[fr.CoreFuncCnt] <- LCoreFuncResourceOp (ResOpRep, fr.OwnerId, ct.ResourceId, ct.ResourceDtor)
                                    fr.CoreFuncCnt <- fr.CoreFuncCnt + 1
                        | DeclExport expIdx ->
                            let ex = fr.Comp.Exports.[expIdx]
                            let valid =
                                match int ex.Sort with
                                | 0x00 ->
                                    match int ex.CoreSort with
                                    | 0x00 -> ex.Index >= 0 && ex.Index < fr.CoreFuncCnt
                                    | 0x01 -> ex.Index >= 0 && ex.Index < fr.CoreTableCnt
                                    | 0x02 -> ex.Index >= 0 && ex.Index < fr.CoreMemCnt
                                    | 0x03 -> ex.Index >= 0 && ex.Index < fr.CoreGlobalCnt
                                    | 0x10 -> ex.Index >= 0 && ex.Index < fr.CoreTypeCnt
                                    | 0x11 -> ex.Index >= 0 && ex.Index < fr.CoreModCnt
                                    | 0x12 -> ex.Index >= 0 && ex.Index < fr.CoreInstCnt
                                    | _ -> false
                                | 0x01 -> ex.Index >= 0 && ex.Index < fr.CompFuncCnt
                                | 0x02 -> ex.Index >= 0 && ex.Index < fr.CompValueCnt
                                | 0x03 -> ex.Index >= 0 && ex.Index < fr.CompTypeCnt
                                | 0x04 -> ex.Index >= 0 && ex.Index < fr.NestedCompCnt
                                | 0x05 -> ex.Index >= 0 && ex.Index < fr.CompInstCnt
                                | _ -> false
                            if not valid then linkErr <- Some Inval
                            elif fr.ExportCnt >= fr.Exports.Length then linkErr <- Some NoSpc
                            else
                                fr.Exports.[fr.ExportCnt] <- ex
                                fr.ExportCnt <- fr.ExportCnt + 1
                        | DeclStart ->
                            match fr.Comp.Start with
                            | None -> linkErr <- Some Inval
                            | Some st ->
                                if st.FuncIdx < 0 || st.FuncIdx >= fr.CompFuncCnt then linkErr <- Some Inval
                                elif st.ResultCount > 1 then linkErr <- Some Inval
                                else
                                    let sArgs = Array.zeroCreate<int64> st.ArgValueIdxs.Length
                                    let mutable ai = 0
                                    while ai < st.ArgValueIdxs.Length && linkErr.IsNone do
                                        let vi = st.ArgValueIdxs.[ai]
                                        if vi < 0 || vi >= fr.CompValueCnt then linkErr <- Some Inval
                                        else sArgs.[ai] <- fr.CompValues.[vi]
                                        ai <- ai + 1
                                    if linkErr.IsNone then
                                        match checkCoreCallGraphAcyclic wasmInsts bridges wasmInstCnt with
                                        | Err e -> linkErr <- Some e
                                        | Ok () ->
                                            match execLinkedCompFunc host wasmInsts bridges fr.CompFuncs.[st.FuncIdx] sArgs fuelLimit with
                                            | Err e -> linkErr <- Some e
                                            | Ok sr ->
                                                fr.StartExecuted <- true
                                                if st.ResultCount = 1 then
                                                    if fr.CompValueCnt >= fr.CompValues.Length then linkErr <- Some NoSpc
                                                    else
                                                        fr.CompValues.[fr.CompValueCnt] <- sr.ReturnValue
                                                        fr.CompValueCnt <- fr.CompValueCnt + 1

                match linkErr, rootResult with
                | Some e, _ ->
                    revokeOwner host rootOwnerId
                    Err e
                | None, Some lc -> Ok lc
                | None, None ->
                    revokeOwner host rootOwnerId
                    Err Inval

/// Execute a named function export (component func or core:func) on a linked
/// multi-module component with shared fuel budget and zero host recursion.
let callComponentExport
    (lc: LinkedComponent)
    (exportName: string)
    (args: int64[])
    (fuelLimit: int)
    : WasiResult<WasmRunResult> =
    if lc.Host.Revoked || lc.Revoked || not (isOwnerLive lc.Host lc.OwnerId) then Err Perm
    else
        let mutable found : ComponentExport option = None
        let mutable i = 0
        while i < lc.Exports.Length && found.IsNone do
            if lc.Exports.[i].Name = exportName then found <- Some lc.Exports.[i]
            i <- i + 1
        match found with
        | None -> Err NoEnt
        | Some ex ->
            if ex.Sort = 0x01uy then
                if ex.Index < 0 || ex.Index >= lc.CompFuncs.Length then Err Inval
                else execLinkedCompFunc lc.Host lc.WasmInstances lc.Bridges lc.CompFuncs.[ex.Index] args fuelLimit
            elif ex.Sort = 0x00uy && ex.CoreSort = 0x00uy then
                if ex.Index < 0 || ex.Index >= lc.CoreFuncs.Length then Err Inval
                else
                    match lc.CoreFuncs.[ex.Index] with
                    | LCoreFuncHost _ -> Err NoSys
                    | LCoreFuncExport (wIdx, fIdx) ->
                        runWithTypedBridges lc.Host lc.WasmInstances lc.Bridges wIdx fIdx args fuelLimit false
                    | LCoreFuncBridgeExport (wIdx, fIdx) ->
                        runWithTypedBridges lc.Host lc.WasmInstances lc.Bridges wIdx fIdx args fuelLimit true
                    | LCoreFuncLowered (cf, _, _) ->
                        execLinkedCompFunc lc.Host lc.WasmInstances lc.Bridges cf args fuelLimit
                    | LCoreFuncResourceOp (op, ownerId, resTypeId, dtor) ->
                        if args.Length <> 1 then Err Inval
                        else
                            match op with
                            | ResOpNew ->
                                match guestResourceNew lc.Host ownerId resTypeId args.[0] dtor with
                                | Ok h -> Ok { ReturnValue = int64 h; Memory = [||]; MemorySize = 0; StepsUsed = 1; ExitCode = lc.Host.ExitCode }
                                | Err e -> Err e
                            | ResOpRep ->
                                match guestResourceRep lc.Host ownerId resTypeId (int args.[0]) with
                                | Ok rep -> Ok { ReturnValue = rep; Memory = [||]; MemorySize = 0; StepsUsed = 1; ExitCode = lc.Host.ExitCode }
                                | Err e -> Err e
                            | ResOpDrop ->
                                match guestResourceTake lc.Host ownerId resTypeId (int args.[0]) with
                                | Err e -> Err e
                                | Ok (struct (rep, _dtorOwnerId, entryDtor)) ->
                                    match entryDtor with
                                    | ResDtorNone ->
                                        Ok { ReturnValue = 0L; Memory = [||]; MemorySize = 0; StepsUsed = 1; ExitCode = lc.Host.ExitCode }
                                    | ResDtorCallback fn ->
                                        match enqueueCallbackDtor lc.Host rep fn with
                                        | Err e -> Err e
                                        | Ok () ->
                                            match drainCallbackDtors lc.Host with
                                            | Ok () -> Ok { ReturnValue = 0L; Memory = [||]; MemorySize = 0; StepsUsed = 1; ExitCode = lc.Host.ExitCode }
                                            | Err e -> Err e
                                    | ResDtorWasm (di, df) ->
                                        match runWithTypedBridges lc.Host lc.WasmInstances lc.Bridges di df [| rep |] fuelLimit false with
                                        | Ok r -> Ok { r with ReturnValue = 0L }
                                        | Err e -> Err e
            else Err NoEnt

/// Execute a named component function export with automatic Canonical ABI
/// argument lowering and result lifting using the module's `CanonMemory` and
/// `CanonRealloc` options.
let callComponentExportTyped
    (lc: LinkedComponent)
    (exportName: string)
    (args: CabiVal[])
    (fuelLimit: int)
    : WasiResult<CabiVal option> =
    if lc.Host.Revoked || lc.Revoked || not (isOwnerLive lc.Host lc.OwnerId) then Err Perm
    else
        let mutable found : ComponentExport option = None
        let mutable i = 0
        while i < lc.Exports.Length && found.IsNone do
            if lc.Exports.[i].Name = exportName then found <- Some lc.Exports.[i]
            i <- i + 1
        match found with
        | None -> Err NoEnt
        | Some ex ->
            if ex.Sort = 0x01uy then
                if ex.Index < 0 || ex.Index >= lc.CompFuncs.Length then Err Inval
                else execLinkedCompFuncTyped lc.Host lc.WasmInstances lc.Bridges lc.CompFuncs.[ex.Index] args fuelLimit
            else Err NoEnt

let private findCompInstanceFunc
    (lc: LinkedComponent)
    (instExportName: string)
    (funcName: string)
    : WasiResult<LinkedCompFunc> =
    if lc.Host.Revoked || lc.Revoked || not (isOwnerLive lc.Host lc.OwnerId) then Err Perm
    else
        let mutable foundInst : ComponentExport option = None
        let mutable i = 0
        while i < lc.Exports.Length && foundInst.IsNone do
            let ex = lc.Exports.[i]
            if ex.Sort = 0x05uy && ex.Name = instExportName then foundInst <- Some ex
            i <- i + 1
        match foundInst with
        | None -> Err NoEnt
        | Some ex ->
            match lc.CompInstances.[ex.Index] with
            | LCompInstFromExports members ->
                let mutable fIdx = -1
                let mutable j = 0
                while j < members.Length && fIdx < 0 do
                    if members.[j].Sort = 0x01uy && members.[j].Name = funcName then
                        fIdx <- members.[j].Index
                    j <- j + 1
                if fIdx < 0 || fIdx >= lc.CompFuncs.Length then Err NoEnt
                else Ok lc.CompFuncs.[fIdx]
            | LCompInstNested child ->
                if child.Revoked || not (isOwnerLive lc.Host child.OwnerId) then Err Perm
                else
                    let mutable fIdx = -1
                    let mutable j = 0
                    while j < child.Exports.Length && fIdx < 0 do
                        if child.Exports.[j].Sort = 0x01uy && child.Exports.[j].Name = funcName then
                            fIdx <- child.Exports.[j].Index
                        j <- j + 1
                    if fIdx < 0 || fIdx >= child.CompFuncs.Length then Err NoEnt
                    else Ok child.CompFuncs.[fIdx]
            | LCompInstHost _ -> Err NoSys

/// Execute a named function inside an exported component instance (interface
/// or instantiated nested component) on a linked multi-module component.
let callComponentInstanceExport
    (lc: LinkedComponent)
    (instExportName: string)
    (funcName: string)
    (args: int64[])
    (fuelLimit: int)
    : WasiResult<WasmRunResult> =
    match findCompInstanceFunc lc instExportName funcName with
    | Err e -> Err e
    | Ok cf -> execLinkedCompFunc lc.Host lc.WasmInstances lc.Bridges cf args fuelLimit

/// Execute a named function inside an exported component instance with
/// automatic Canonical ABI argument/result marshaling.
let callComponentInstanceExportTyped
    (lc: LinkedComponent)
    (instExportName: string)
    (funcName: string)
    (args: CabiVal[])
    (fuelLimit: int)
    : WasiResult<CabiVal option> =
    match findCompInstanceFunc lc instExportName funcName with
    | Err e -> Err e
    | Ok cf -> execLinkedCompFuncTyped lc.Host lc.WasmInstances lc.Bridges cf args fuelLimit

let componentStartExecuted (lc: LinkedComponent) : bool = lc.StartExecuted
let componentWasmInstanceCount (lc: LinkedComponent) : int = lc.WasmInstances.Length
let componentOwnerId (lc: LinkedComponent) : int = lc.OwnerId

/// Return the isolated resource ownership ID of an exported nested component instance.
let componentInstanceOwnerId (lc: LinkedComponent) (instExportName: string) : WasiResult<int> =
    let mutable foundInst : ComponentExport option = None
    let mutable i = 0
    while i < lc.Exports.Length && foundInst.IsNone do
        let ex = lc.Exports.[i]
        if ex.Sort = 0x05uy && ex.Name = instExportName then foundInst <- Some ex
        i <- i + 1
    match foundInst with
    | None -> Err NoEnt
    | Some ex ->
        match lc.CompInstances.[ex.Index] with
        | LCompInstNested child -> Ok child.OwnerId
        | _ -> Err NoEnt

/// Revoke an exported nested component instance and drop ONLY its owned handles
/// (and any descendants), leaving sibling and parent instances live and intact.
let revokeComponentInstance (lc: LinkedComponent) (instExportName: string) : WasiResult<unit> =
    let mutable foundInst : ComponentExport option = None
    let mutable i = 0
    while i < lc.Exports.Length && foundInst.IsNone do
        let ex = lc.Exports.[i]
        if ex.Sort = 0x05uy && ex.Name = instExportName then foundInst <- Some ex
        i <- i + 1
    match foundInst with
    | None -> Err NoEnt
    | Some ex ->
        match lc.CompInstances.[ex.Index] with
        | LCompInstNested child ->
            child.Revoked <- true
            revokeOwner lc.Host child.OwnerId
            Ok ()
        | _ -> Err NoEnt

/// Revoke a linked component and cascade revocation to all child nested
/// component instances and all handles owned by them (leaving host owner-0
/// handles and sibling root components intact).
let revokeComponent (lc: LinkedComponent) : unit =
    lc.Revoked <- true
    revokeOwner lc.Host lc.OwnerId

/// Validate all component imports AND all embedded core module imports against
/// `host`'s explicit capability grants BEFORE executing any core instruction.
/// For linked components using sections 2/5/6/9, validates via full linking.
let validateComponentForHost (host: Host) (comp: ParsedComponent) (maxPagesCap: int) : WasiResult<unit> =
    if host.Revoked then Err Perm
    else
        let mutable err : WasiErrno option = None
        let mutable i = 0
        while i < comp.Imports.Length && err.IsNone do
            if not (isGrantedComponentImport host comp.Imports.[i].Name) then
                err <- Some NoSys
            i <- i + 1
        let hasLinking =
            comp.CoreInstances.Length > 0 || comp.Instances.Length > 0 || comp.Aliases.Length > 0 || comp.Start.IsSome
        if err.IsNone && not hasLinking then
            let mutable mIdx = 0
            while mIdx < comp.CoreModules.Length && err.IsNone do
                match parseWasmModule comp.CoreModules.[mIdx] (max 1 maxPagesCap) with
                | Err e -> err <- Some e
                | Ok cm ->
                    let mutable j = 0
                    while j < cm.Imports.Length && err.IsNone do
                        let imp = cm.Imports.[j]
                        if not (isGrantedCoreImport host imp.Module imp.Name) then
                            err <- Some NoSys
                        j <- j + 1
                mIdx <- mIdx + 1
        match err with
        | Some e -> Err e
        | None -> Ok ()

/// Parse, validate all capability grants (failing closed before running a single
/// instruction), and execute an exported function of an embedded core module in
/// a WebAssembly Component Model (layer 0x0d) binary.
let runComponent
    (host: Host)
    (bin: byte[])
    (coreModuleIdx: int)
    (entryExport: string)
    (entryArgs: int64[])
    (fuelLimit: int)
    (maxPagesCap: int)
    : WasiResult<WasmRunResult> =
    if host.Revoked then Err Perm
    else
        match parseComponent bin with
        | Err e -> Err e
        | Ok comp ->
            let hasLinking =
                comp.CoreInstances.Length > 0 || comp.Instances.Length > 0 || comp.Aliases.Length > 0 || comp.Start.IsSome
            if hasLinking then
                match instantiateComponent host bin fuelLimit maxPagesCap with
                | Err e -> Err e
                | Ok lc -> callComponentExport lc entryExport entryArgs fuelLimit
            else
                match validateComponentForHost host comp maxPagesCap with
                | Err e -> Err e
                | Ok () ->
                    if coreModuleIdx < 0 || coreModuleIdx >= comp.CoreModules.Length then Err NoEnt
                    else runModule host comp.CoreModules.[coreModuleIdx] entryExport entryArgs fuelLimit maxPagesCap

// ============================================================================
// Adapters for rbt-os existing user/boxes/WasmProgram.fs & WasmMemory.fs
// ============================================================================

#if !HOST_TEST
/// Back WasmProgram.run's unary `rbt.read(index) -> byte option` import with a
/// capability-scoped FsCap file read. Returns None on revocation/denial so the
/// Wasm guest traps immediately before performing any subsequent effects.
let runWasmProgramWithFs
    (host: Host)
    (path: string)
    (entry: int)
    (initial: int)
    (offset: int)
    (dataHex: string)
    (imageHex: string)
    : WasiResult<WasmProgram.Result> =
    match fsPreopenDir host with
    | Err e -> Err e
    | Ok dirH ->
        match fsOpen host dirH path false false false false with
        | Err e -> Err e
        | Ok fileH ->
            match fsRead host fileH 1048576 with
            | Err e ->
                closeHandle host fileH |> ignore
                Err e
            | Ok bytes ->
                let readByte i =
                    if host.Revoked || i < 0 || i >= bytes.Length then None
                    else
                        match host.Caps.Fs with
                        | Some fs when fs.IsLive () -> Some bytes.[i]
                        | _ -> None
                let result = WasmProgram.run entry initial offset dataHex imageHex readByte bytes.Length
                closeHandle host fileH |> ignore
                match result with
                | Some r -> Ok r
                | None -> Err Perm

/// Back WasmMemory.run's `call(word) -> int64 option` import with capability-
/// scoped WASI dispatch (0 = monotonic clock ms, 1 = random u32, 2 = stdout byte).
let runWasmMemoryWithHost (host: Host) (memory: byte[]) (word: int64) : WasiResult<int64> =
    let dispatch (arg: int64) : int64 option =
        if host.Revoked then None
        else
            let op = int ((uint64 arg) >>> 32)
            let payload = int (arg &&& 0xFFFFFFFFL)
            match op with
            | 0 ->
                match clockMonotonicNow host with
                | Ok ns -> Some (ns / 1000000L)
                | Err _ -> None
            | 1 ->
                match randomU64 host with
                | Ok r -> Some (r &&& 0xFFFFFFFFL)
                | Err _ -> None
            | 2 ->
                match cliStdoutWrite host [| byte (payload &&& 0xFF) |] with
                | Ok n -> Some (int64 n)
                | Err _ -> None
            | _ -> None
    match WasmMemory.run memory dispatch word with
    | Some v -> Ok v
    | None -> Err Perm
#endif

// ============================================================================
// Self-contained Wasm Probe Builder & bootProbe () (suitable for vst KVM)
// ============================================================================

let private emitLebU32 (v: int) : byte[] =
    let tmp = Array.zeroCreate<byte> 5
    let mutable n = uint32 v
    let mutable i = 0
    let mutable go = true
    while go do
        let b = byte (n &&& 0x7Fu)
        n <- n >>> 7
        if n <> 0u then tmp.[i] <- b ||| 0x80uy
        else
            tmp.[i] <- b
            go <- false
        i <- i + 1
    sliceBytes tmp 0 i

let private concatBytes (parts: byte[][]) : byte[] =
    let mutable total = 0
    for i = 0 to parts.Length - 1 do total <- total + parts.[i].Length
    let out = Array.zeroCreate<byte> total
    let mutable off = 0
    for i = 0 to parts.Length - 1 do
        copyBytes parts.[i] 0 out off parts.[i].Length
        off <- off + parts.[i].Length
    out

let private sectionBytes (id: byte) (payload: byte[]) : byte[] =
    concatBytes [| [| id |]; emitLebU32 payload.Length; payload |]

let private nameBytes (s: string) : byte[] =
    let b = encodeAscii s
    concatBytes [| emitLebU32 b.Length; b |]

let private probeLog (msg: string) : unit =
#if !HOST_TEST
    putS "[WASI] "
    putS msg
    nl ()
#else
    ignore msg
#endif

/// Run a self-contained WASI Preview 1 & 2 capability probe executing real
/// embedded .wasm bytecode modules. Returns 1 on full pass, 0 on any failure.
let bootProbe () : int =
    let mutable passed = 0
    let mutable failed = 0
    let check name ok =
        if ok then passed <- passed + 1
        else
            failed <- failed + 1
            probeLog ("FAIL " + name)

    let fs = createMemFsCap FsReadWrite 1024L 8 [| ("hello.txt", FsFile, encodeAscii "rbt-os") |]
    let net = createNetCap [| { Host = "allowed.rbt"; Port = 443 } |] 2 256L 256L (createMockTcpOps true)
    let fonts =
        createMemFontsCap
            [| { Handle = 3; Family = "Liberation Sans"; Weight = 400; Italic = false; Data = [| 1uy; 2uy; 3uy; 4uy |] }
               { Handle = 4; Family = "Liberation Mono"; Weight = 400; Italic = false; Data = [| 5uy; 6uy; 7uy; 8uy |] } |]
            (Some [| "Liberation Mono" |]) None false
    let kv = createKvCap KvReadWrite 4 128L [| ("mode", encodeAscii "cap") |]
    let mutable tick = 1000000L
    let clock = createClockCap (fun () -> tick <- tick + 500000L; tick) 1000L (fun () -> 1700000000000000000L) 1000L
    let host =
        createHost {
            Stdout = Some (createCaptureSink 256)
            Stderr = Some (createCaptureSink 256)
            Clock = Some clock
            MonotonicClock = None
            WallClock = None
            Rng = Some (deterministicRng 0x51A7BEEF12345678UL)
            Fs = Some fs
            Net = Some net
            Fonts = Some fonts
            Kv = Some kv
        }

    // Build a minimal real .wasm module importing wasi:cli/stdout.write(i32,i32)->i32
    // and writing "ok" from linear memory offset 0.
    let wasmStdout =
        let impSec =
            sectionBytes 2uy (concatBytes [| emitLebU32 1; nameBytes "wasi:cli/stdout"; nameBytes "write"; [| 0x00uy; 0x00uy |] |])
        let typeSec2 =
            sectionBytes 1uy (concatBytes [|
                emitLebU32 2
                [| 0x60uy; 2uy; 0x7Fuy; 0x7Fuy; 1uy; 0x7Fuy |]
                [| 0x60uy; 0uy; 1uy; 0x7Fuy |]
            |])
        let funcSec = sectionBytes 3uy (concatBytes [| emitLebU32 1; [| 0x01uy |] |])
        let memSec = sectionBytes 5uy (concatBytes [| emitLebU32 1; [| 0x01uy; 0x01uy; 0x01uy |] |])
        let expSec = sectionBytes 7uy (concatBytes [| emitLebU32 1; nameBytes "run"; [| 0x00uy; 0x01uy |] |])
        let body = [| 0x00uy; 0x41uy; 0x00uy; 0x41uy; 0x02uy; 0x10uy; 0x00uy; 0x0Buy |]
        let codeSec = sectionBytes 10uy (concatBytes [| emitLebU32 1; emitLebU32 body.Length; body |])
        let dataSec = sectionBytes 11uy (concatBytes [| emitLebU32 1; [| 0x00uy; 0x41uy; 0x00uy; 0x0Buy; 0x02uy |]; encodeAscii "ok" |])
        concatBytes [| [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]; typeSec2; impSec; funcSec; memSec; expSec; codeSec; dataSec |]

    match runModule host wasmStdout "run" [||] 10000 2 with
    | Ok r -> check "wasm-stdout" (r.ReturnValue = 2L && decodeAscii (readStdout host) 0 2 = "ok")
    | Err _ -> check "wasm-stdout" false

    // Clock & RNG
    check "clock-mono" (match clockMonotonicNow host with Ok v -> v > 1000000L | Err _ -> false)
    check "rng-u64" (match randomU64 host, randomU64 host with Ok a, Ok b -> a <> b | _ -> false)

    // FS read, traversal denial, stale handle rejection
    match fsPreopenDir host with
    | Err _ -> check "fs-preopen" false
    | Ok dirH ->
        check "fs-deny-dotdot" (match fsOpen host dirH "../secret" false false false false with Err Inval -> true | _ -> false)
        check "fs-deny-abs" (match fsOpen host dirH "/etc/passwd" false false false false with Err Inval -> true | _ -> false)
        check "fs-deny-symlink" (match fsOpen host dirH "hello.txt" false false false true with Err Loop -> true | _ -> false)
        match fsOpen host dirH "hello.txt" false false false false with
        | Err _ -> check "fs-read" false
        | Ok fh ->
            check "fs-read" (match fsRead host fh 64 with Ok b -> decodeAscii b 0 b.Length = "rbt-os" | Err _ -> false)
            check "fs-close" (match closeHandle host fh with Ok () -> true | Err _ -> false)
            check "fs-stale-handle" (match fsRead host fh 8 with Err BadF -> true | _ -> false)

    // TCP allowlist allow & deny
    check "tcp-deny" (match tcpConnect host "evil.example" 443 with Err ConnRefused -> true | _ -> false)
    match tcpConnect host "allowed.rbt" 443 with
    | Err _ -> check "tcp-allow" false
    | Ok sh ->
        check "tcp-echo" (match tcpSend host sh (encodeAscii "hi"), tcpRecv host sh 8 with Ok 2, Ok b -> decodeAscii b 0 b.Length = "hi" | _ -> false)
        closeHandle host sh |> ignore

    // rbt:cap/fonts attenuation (only Liberation Mono allowed)
    check "fonts-list" (match fontsList host with Ok s -> s = "4|Liberation Mono|400|0" | Err _ -> false)
    // rbt:cap/kv
    check "kv-get" (match kvGet host "mode" with Ok b -> decodeAscii b 0 b.Length = "cap" | Err _ -> false)
    check "kv-set" (match kvSet host "k2" (encodeAscii "v2") with Ok () -> true | Err _ -> false)

    // Wave 1: strict UTF-8 rejection (overlong, surrogate, >0x10FFFF)
    check "utf8-overlong" (match validateUtf8 [| 0xC0uy; 0xAFuy |] 0 2 with Err Inval -> true | _ -> false)
    check "utf8-surrogate" (match validateUtf8 [| 0xEDuy; 0xA0uy; 0x80uy |] 0 3 with Err Inval -> true | _ -> false)
    check "utf8-gt-max" (match validateUtf8 [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |] 0 4 with Err Inval -> true | _ -> false)

    // Wave 1: Canonical ABI bump allocator + list/option/result round-trip
    let cabiMem = Array.zeroCreate<byte> 256
    match createCabiBump 64 128 256 with
    | Err _ -> check "cabi-bump" false
    | Ok bump ->
        let alloc = cabiAllocOfBump bump
        let resTy = CabiResult (Some (CabiList CabiU32), Some CabiU8)
        let v = CValResultOk (Some (CValList [| CValU32 10u; CValU32 20u |]))
        match cabiLower alloc cabiMem 256 resTy v 0, cabiLift cabiMem 256 resTy 0 with
        | Ok (), Ok (CValResultOk (Some (CValList xs))) ->
            check "cabi-roundtrip" (xs.Length = 2 && xs.[0] = CValU32 10u && xs.[1] = CValU32 20u)
        | _ -> check "cabi-roundtrip" false

    // Wave 1: wasi:io/streams + monotonic timer pollable + stale handle rejection
    let struct (pin, pout) = createRingPipe 16
    match ioCreateInputStream host pin, ioCreateOutputStream host pout, ioClockSubscribeDuration host 0L with
    | Ok ih, Ok oh, Ok th ->
        check "io-write" (match ioOutputStreamWrite host oh (encodeAscii "hi") with Ok 2 -> true | _ -> false)
        check "io-read" (match ioInputStreamRead host ih 8 with Ok b -> decodeAscii b 0 b.Length = "hi" | _ -> false)
        check "io-timer-poll" (match ioPoll host [| th |] with Ok r -> r.Length = 1 && r.[0] = 0 | _ -> false)
        closeHandle host ih |> ignore
        check "io-stale-read" (match ioInputStreamRead host ih 4 with Err BadF -> true | _ -> false)
        closeHandle host oh |> ignore
        closeHandle host th |> ignore
    | _ -> check "io-streams" false

    // Wave 1: layer-0x0d component preamble & embedded core module execution
    let compBin =
        concatBytes [|
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x0Duy; 0x00uy; 0x01uy; 0x00uy |]
            sectionBytes 1uy wasmStdout
        |]
    check "comp-detect" (isComponentBinary compBin)
    match runComponent host compBin 0 "run" [||] 10000 2 with
    | Ok r -> check "comp-run" (r.ReturnValue = 2L)
    | Err _ -> check "comp-run" false

    // Wave 2: Canonical ABI record / variant / enum / flags smoke check
    let w2Fields = [| { Name = "k"; Ty = CabiU8 }; { Name = "v"; Ty = CabiU32 } |]
    let w2Vals = [| { Name = "k"; Value = CValU8 7uy }; { Name = "v"; Value = CValU32 0x12345678u } |]
    let w2Cases = [| { Name = "a"; Payload = None }; { Name = "b"; Payload = Some CabiU16 } |]
    let w2Enum = [| "x"; "y"; "z" |]
    let w2Flags = [| "r"; "w"; "x" |]
    match createCabiBump 192 64 256 with
    | Err _ -> check "cabi-w2" false
    | Ok bump2 ->
        let alloc2 = cabiAllocOfBump bump2
        let recOk =
            match cabiLowerRecord alloc2 cabiMem 256 w2Fields w2Vals 128, cabiLiftRecord cabiMem 256 w2Fields 128 with
            | Ok (), Ok got -> got.Length = 2 && got.[0].Value = CValU8 7uy && got.[1].Value = CValU32 0x12345678u
            | _ -> false
        let varOk =
            match cabiLowerVariant alloc2 cabiMem 256 w2Cases 1 (Some (CValU16 513)) 144, cabiLiftVariant cabiMem 256 w2Cases 144 with
            | Ok (), Ok (struct (1, Some (CValU16 513))) -> true
            | _ -> false
        let enumOk =
            match cabiLowerEnum alloc2 cabiMem 256 w2Enum 2 152, cabiLiftEnum cabiMem 256 w2Enum 152 with
            | Ok (), Ok 2 -> true
            | _ -> false
        let flOk =
            match cabiLowerFlags alloc2 cabiMem 256 w2Flags 5UL 156, cabiLiftFlags cabiMem 256 w2Flags 156 with
            | Ok (), Ok 5UL -> true
            | _ -> false
        check "cabi-w2" (recOk && varOk && enumOk && flOk)

    // Wave 2: Component core:instance + alias + canon lift + export smoke check
    let linkedProbeComp =
        concatBytes [|
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x0Duy; 0x00uy; 0x01uy; 0x00uy |]
            sectionBytes 7uy [| 1uy; 0x40uy; 0x00uy; 0x00uy; 0x7Auy |] // type 0: func()->s32
            sectionBytes 1uy wasmStdout // core:module 0
            sectionBytes 2uy [| 1uy; 0x00uy; 0x00uy; 0x00uy |] // core:instance 0: instantiate mod 0 []
            sectionBytes 6uy (concatBytes [| [| 1uy; 0x00uy; 0x00uy; 0x01uy; 0x00uy |]; nameBytes "run" |]) // alias core:export 0 "run"
            sectionBytes 8uy [| 1uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy |] // canon lift 0 [] 0
            sectionBytes 11uy (concatBytes [| [| 1uy; 0x00uy |]; nameBytes "run"; [| 0x01uy; 0x00uy; 0x00uy |] |]) // export "run" func 0
        |]
    check "comp-link-run" (
        match instantiateComponent host linkedProbeComp 10000 2 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 10000 with
            | Ok r -> r.ReturnValue = 2L
            | Err _ -> false
        | Err _ -> false)

    // Revoke all and confirm denial
    revokeAll host
    check "revoked-fs" (match fsPreopenDir host with Err Perm -> true | _ -> false)
    check "revoked-kv" (match kvGet host "mode" with Err Perm -> true | _ -> false)

    if failed = 0 then
        probeLog ("PASS " + intToDec passed + "/" + intToDec (passed + failed) + " checks")
        1
    else
        probeLog ("FAIL " + intToDec failed + " failed, " + intToDec passed + " passed")
        0
