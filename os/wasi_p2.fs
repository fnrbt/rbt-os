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

// ============================================================================
// WASI Preview 1 & Preview 2 Error Codes (exact WASI Preview 1 values)
// ============================================================================

type WasiErrno =
    | Success
    | Again
    | Access
    | BadF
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

type DescResource =
    | ResNone
    | ResStdout
    | ResStderr
    | ResDir of path: string
    | ResFile of path: string * canWrite: bool * append: bool * mutablePos: int * mutableData: byte[] * dirty: bool
    | ResTcp of sockId: int * host: string * port: int

type private DescSlot = {
    mutable Active: bool
    mutable Generation: int64
    mutable Resource: DescResource
    mutable Cleanup: (unit -> unit) option
}

type Capabilities = {
    Stdout: OutputSink option
    Stderr: OutputSink option
    Clock: ClockCap option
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
}

let private nextGen (h: Host) : int64 =
    let g = h.NextGen
    h.NextGen <- g + 1L
    g

let private emptySlot () : DescSlot =
    { Active = false; Generation = 0L; Resource = ResNone; Cleanup = None }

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
        else Ok s

let private lookupFdCompat (host: Host) (fd: int) : WasiResult<Handle> =
    if host.Revoked then Err Perm
    elif fd < 0 || fd >= host.MaxHandles then Err BadF
    else
        let s = host.Slots.[fd]
        if not s.Active then Err BadF
        else Ok { Id = fd; Generation = s.Generation }

let createHostWithMax (maxHandles: int) (caps: Capabilities) : Host =
    let mh = max 8 maxHandles
    let host = {
        Caps = caps
        MaxHandles = mh
        Slots = Array.init mh (fun _ -> emptySlot ())
        NextGen = 1L
        ActiveCount = 0
        Revoked = false
        ExitCode = None
    }
    // Pre-register well-known handles when explicitly granted:
    // fd 1 = stdout, fd 2 = stderr, fd 3 = preopened FsCap root directory.
    if caps.Stdout.IsSome then allocSlotAt host 1 ResStdout None |> ignore
    if caps.Stderr.IsSome then allocSlotAt host 2 ResStderr None |> ignore
    if caps.Fs.IsSome then allocSlotAt host 3 (ResDir "") None |> ignore
    host

let createHost (caps: Capabilities) : Host =
    createHostWithMax defaultMaxHandles caps

let isHostRevoked (host: Host) : bool = host.Revoked

let activeHandleCount (host: Host) : int = host.ActiveCount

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
        let cleanups : (unit -> unit) option[] = Array.create host.MaxHandles None
        for i = 0 to host.MaxHandles - 1 do
            let s = host.Slots.[i]
            if s.Active then
                cleanups.[i] <- s.Cleanup
                s.Active <- false
            s.Generation <- nextGen host
            s.Resource <- ResNone
            s.Cleanup <- None
        host.ActiveCount <- 0
        for i = 0 to cleanups.Length - 1 do
            match cleanups.[i] with
            | Some fn -> fn ()
            | None -> ()
        match host.Caps.Fs with Some fs -> fs.Revoke () | None -> ()
        match host.Caps.Net with Some net -> net.Revoked <- true | None -> ()
        match host.Caps.Fonts with Some f -> f.Revoke () | None -> ()
        match host.Caps.Kv with Some kv -> kv.Revoke () | None -> ()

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
    if host.Revoked then Err Perm
    else
        match host.Caps.Clock with
        | None -> Err NoSys
        | Some clk -> Ok (clk.NowMonotonicNs ())

let clockMonotonicResolution (host: Host) : WasiResult<int64> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Clock with
        | None -> Err NoSys
        | Some clk -> Ok (clk.ResolutionMonotonicNs ())

let clockWallNow (host: Host) : WasiResult<int64> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Clock with
        | None -> Err NoSys
        | Some clk -> Ok (clk.NowWallNs ())

let clockWallResolution (host: Host) : WasiResult<int64> =
    if host.Revoked then Err Perm
    else
        match host.Caps.Clock with
        | None -> Err NoSys
        | Some clk -> Ok (clk.ResolutionWallNs ())

// --- wasi:random ---

let randomBytes (host: Host) (len: int) : WasiResult<byte[]> =
    if host.Revoked then Err Perm
    elif len < 0 || len > maxRandomRequestBytes then Err Inval
    else
        match host.Caps.Rng with
        | None -> Err NoSys
        | Some rng ->
            let out = Array.zeroCreate<byte> len
            match rng.FillBytes out 0 len with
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

type private WasmModule = {
    Types: WasmFuncType[]
    Imports: WasmImport[]
    FuncTypeIdxs: int[]
    MinPages: int
    MaxPages: int
    HasMemory: bool
    GlobalInits: int64[]
    GlobalTypes: byte[]
    Exports: WasmExport[]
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

let private rdName (r: Reader) : WasiResult<string> =
    match rdLebU32 r with
    | Err e -> Err e
    | Ok ulen ->
        let len = int ulen
        if len < 0 || len > 256 || int64 r.Pos + int64 len > int64 r.Limit then Err Inval
        else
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

let private parseConstI64Expr (r: Reader) : WasiResult<int64> =
    match rdU8 r with
    | Ok 0x42 ->
        match rdLebI64 r with
        | Err e -> Err e
        | Ok v ->
            match rdU8 r with
            | Ok 0x0B -> Ok v
            | _ -> Err Inval
    | _ -> Err Inval

let private parseWasmModule (wasm: byte[]) (maxPagesCap: int) : WasiResult<WasmModule> =
    if wasm.Length < 8 then Err Inval
    elif wasm.[0] <> 0x00uy || wasm.[1] <> 0x61uy || wasm.[2] <> 0x73uy || wasm.[3] <> 0x6Duy then Err Inval
    elif wasm.[4] <> 0x01uy || wasm.[5] <> 0x00uy || wasm.[6] <> 0x00uy || wasm.[7] <> 0x00uy then Err Inval
    else
        let r = { Bytes = wasm; Pos = 8; Limit = wasm.Length }
        let mutable types : WasmFuncType[] = [||]
        let mutable imports : WasmImport[] = [||]
        let mutable funcTypes : int[] = [||]
        let mutable hasMem = false
        let mutable minPages = 0
        let mutable maxPages = maxPagesCap
        let mutable globalInits : int64[] = [||]
        let mutable globalTypes : byte[] = [||]
        let mutable exports : WasmExport[] = [||]
        let mutable codeBodies : byte[][] = [||]
        let mutable dataSegs : WasmDataSeg[] = [||]
        let mutable parseErr : WasiErrno option = None

        while r.Pos < r.Limit && parseErr.IsNone do
            match rdU8 r with
            | Err e -> parseErr <- Some e
            | Ok secId ->
                match rdLebU32 r with
                | Err e -> parseErr <- Some e
                | Ok secLenU ->
                    let secLen = int secLenU
                    if secLen < 0 || int64 r.Pos + int64 secLen > int64 r.Limit then
                        parseErr <- Some Inval
                    else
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
                                    let mutable i = 0
                                    while i < cnt && parseErr.IsNone do
                                        match rdU8 sr, rdU8 sr with
                                        | Ok valType, Ok _mut ->
                                            gTypes.[i] <- byte valType
                                            if valType = 0x7F then
                                                match parseConstI32Expr sr with
                                                | Ok v -> inits.[i] <- int64 v
                                                | Err e -> parseErr <- Some e
                                            elif valType = 0x7E then
                                                match parseConstI64Expr sr with
                                                | Ok v -> inits.[i] <- v
                                                | Err e -> parseErr <- Some e
                                            else parseErr <- Some Inval
                                        | _ -> parseErr <- Some Inval
                                        i <- i + 1
                                    globalInits <- inits
                                    globalTypes <- gTypes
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
                        | 11 -> // Data section (active segments with i32.const offset)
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
                        | 0 -> () // custom section ignored
                        | _ -> () // skip unsupported non-essential sections
                        r.Pos <- secEnd

        match parseErr with
        | Some e -> Err e
        | None ->
            Ok { Types = types
                 Imports = imports
                 FuncTypeIdxs = funcTypes
                 MinPages = minPages
                 MaxPages = maxPages
                 HasMemory = hasMem
                 GlobalInits = globalInits
                 GlobalTypes = globalTypes
                 Exports = exports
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
        | 0x28 | 0x29 | 0x2C | 0x2D | 0x2E | 0x2F | 0x36 | 0x37 | 0x3A | 0x3B ->
            // two LEB immediates (align, offset)
            for _k = 0 to 1 do
                let mutable doneLeb = false
                while p < codeLen && not doneLeb do
                    let b = int code.[p]
                    p <- p + 1
                    if (b &&& 0x80) = 0 then doneLeb <- true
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
    | "wasi:cli/stderr", "write"
    | "wasi:clocks/monotonic-clock", "now"
    | "wasi:clocks/wall-clock", "now"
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

        // --- wasi:clocks ---
        | "wasi:clocks/monotonic-clock", "now" when args.Length = 0 ->
            match clockMonotonicNow host with
            | Ok ns -> Ok (Some ns)
            | Err e -> Err e
        | "wasi:clocks/wall-clock", "now" when args.Length = 0 ->
            match clockWallNow host with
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

// ============================================================================
// Pure-F# Wasm Stack-Machine Interpreter (no host recursion)
// ============================================================================

type private CtrlFrame = {
    mutable IsLoop: bool
    mutable StartPos: int
    mutable EndPos: int
    mutable StackHeight: int
    mutable HasResult: bool
}

type private CallFrame = {
    mutable FuncIdx: int
    mutable Body: byte[]
    mutable BodyLen: int
    mutable Pc: int
    mutable LocalBase: int
    mutable CtrlBase: int
    mutable CtrlDepth: int
    mutable StackBase: int
    mutable ResultCount: int
}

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
    if host.Revoked then Err Perm
    else
        match parseWasmModule wasm (max 1 maxPagesCap) with
        | Err e -> Err e
        | Ok m ->
            // Fail-closed import check BEFORE running any code.
            let mutable badImport = false
            for i = 0 to m.Imports.Length - 1 do
                let imp = m.Imports.[i]
                if not (isKnownImport imp.Module imp.Name) then badImport <- true
            if badImport then Err NoSys
            else
                // Find exported function.
                let mutable entryFunc = -1
                for i = 0 to m.Exports.Length - 1 do
                    let ex = m.Exports.[i]
                    if ex.Kind = 0x00uy && ex.Name = entryExport then entryFunc <- ex.Index
                if entryFunc < m.Imports.Length || entryFunc >= m.Imports.Length + m.FuncTypeIdxs.Length then
                    Err NoEnt
                else
                    // Allocate linear memory (bounded).
                    let memPages = if m.HasMemory then m.MinPages else 0
                    let maxBytes = m.MaxPages * 65536
                    let mem = Array.zeroCreate<byte> maxBytes
                    let mutable memLen = memPages * 65536
                    let mutable dataErr = false
                    for i = 0 to m.DataSegs.Length - 1 do
                        let seg = m.DataSegs.[i]
                        if not (memRangeOk memLen seg.Offset seg.Bytes.Length) then dataErr <- true
                        else copyBytes seg.Bytes 0 mem seg.Offset seg.Bytes.Length
                    if dataErr then Err Fault
                    else
                        let globals = Array.zeroCreate<int64> m.GlobalInits.Length
                        for i = 0 to m.GlobalInits.Length - 1 do globals.[i] <- m.GlobalInits.[i]

                        let stack = Array.zeroCreate<int64> maxStackDepth
                        let mutable sp = 0
                        let locals = Array.zeroCreate<int64> (maxCallDepth * maxLocalsPerFunc)
                        let ctrls = Array.zeroCreate<CtrlFrame> (maxCallDepth * maxControlDepth)
                        for i = 0 to ctrls.Length - 1 do
                            ctrls.[i] <- { IsLoop = false; StartPos = 0; EndPos = 0; StackHeight = 0; HasResult = false }
                        let frames : CallFrame[] = Array.zeroCreate<CallFrame> maxCallDepth

                        let setupFrame (depth: int) (funcIdx: int) (args: int64[]) : WasiResult<CallFrame> =
                            let localIdx = funcIdx - m.Imports.Length
                            let body = m.CodeBodies.[localIdx]
                            let fType = m.Types.[m.FuncTypeIdxs.[localIdx]]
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
                                        Ok { FuncIdx = funcIdx
                                             Body = body
                                             BodyLen = body.Length
                                             Pc = br.Pos
                                             LocalBase = lBase
                                             CtrlBase = cBase
                                             CtrlDepth = 1
                                             StackBase = sp
                                             ResultCount = fType.Results.Length }

                        match setupFrame 0 entryFunc entryArgs with
                        | Err e -> Err e
                        | Ok f0 ->
                            frames.[0] <- f0
                            let mutable callDepth = 0
                            let mutable fuel = max 1 fuelLimit
                            let mutable steps = 0
                            let mutable halted = false
                            let mutable trapErr : WasiErrno option = None
                            let mutable retVal = 0L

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
                                        // Return from function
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

                            while not halted && trapErr.IsNone && fuel > 0 do
                                fuel <- fuel - 1
                                steps <- steps + 1
                                let fr = frames.[callDepth]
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
                                        let target = int (readUImm fr)
                                        if trapErr.IsNone then
                                            if target < m.Imports.Length then
                                                let imp = m.Imports.[target]
                                                let fType = m.Types.[imp.TypeIdx]
                                                let argc = fType.Params.Length
                                                let callArgs = Array.zeroCreate<int64> argc
                                                for k = argc - 1 downto 0 do callArgs.[k] <- pop ()
                                                if trapErr.IsNone then
                                                    match dispatchImport host mem memLen imp callArgs with
                                                    | Err e -> trapErr <- Some e
                                                    | Ok None ->
                                                        halted <- true
                                                    | Ok (Some v) ->
                                                        if fType.Results.Length > 0 then push v
                                            elif target < m.Imports.Length + m.FuncTypeIdxs.Length then
                                                if callDepth + 1 >= maxCallDepth then trapErr <- Some Overflow
                                                else
                                                    let fType = m.Types.[m.FuncTypeIdxs.[target - m.Imports.Length]]
                                                    let argc = fType.Params.Length
                                                    let callArgs = Array.zeroCreate<int64> argc
                                                    for k = argc - 1 downto 0 do callArgs.[k] <- pop ()
                                                    if trapErr.IsNone then
                                                        match setupFrame (callDepth + 1) target callArgs with
                                                        | Err e -> trapErr <- Some e
                                                        | Ok nf ->
                                                            callDepth <- callDepth + 1
                                                            frames.[callDepth] <- nf
                                            else trapErr <- Some Inval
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
                                        if idx < 0 || idx >= globals.Length then trapErr <- Some Inval
                                        elif trapErr.IsNone then globals.[idx] <- v
                                    | 0x28 | 0x29 | 0x2C | 0x2D | 0x2E | 0x2F -> // loads
                                        let _align = readUImm fr
                                        let memOff = int (readUImm fr)
                                        let baseOff = int (uint32 (pop ()))
                                        let width =
                                            if op = 0x28 then 4
                                            elif op = 0x29 then 8
                                            elif op = 0x2C || op = 0x2D then 1
                                            else 2
                                        if trapErr.IsNone then
                                            let at = int64 (uint32 baseOff) + int64 (uint32 memOff)
                                            if at < 0L || at + int64 width > int64 memLen then trapErr <- Some Fault
                                            else
                                                let p = int at
                                                let v =
                                                    match op with
                                                    | 0x28 -> int64 (readI32LE mem p)
                                                    | 0x29 -> readI64LE mem p
                                                    | 0x2C -> (int64 mem.[p] <<< 56) >>> 56
                                                    | 0x2D -> int64 mem.[p]
                                                    | 0x2E -> (int64 (readU16LE mem p) <<< 48) >>> 48
                                                    | _ -> int64 (readU16LE mem p)
                                                push v
                                    | 0x36 | 0x37 | 0x3A | 0x3B -> // stores
                                        let _align = readUImm fr
                                        let memOff = int (readUImm fr)
                                        let v = pop ()
                                        let baseOff = int (uint32 (pop ()))
                                        let width =
                                            if op = 0x36 then 4
                                            elif op = 0x37 then 8
                                            elif op = 0x3A then 1
                                            else 2
                                        if trapErr.IsNone then
                                            let at = int64 (uint32 baseOff) + int64 (uint32 memOff)
                                            if at < 0L || at + int64 width > int64 memLen then trapErr <- Some Fault
                                            else
                                                let p = int at
                                                match op with
                                                | 0x36 -> writeI32LE mem p (int v)
                                                | 0x37 -> writeI64LE mem p v
                                                | 0x3A -> mem.[p] <- byte (v &&& 0xFFL)
                                                | _ ->
                                                    mem.[p] <- byte (v &&& 0xFFL)
                                                    mem.[p + 1] <- byte ((v >>> 8) &&& 0xFFL)
                                    | 0x3F -> // memory.size
                                        let _z = readUImm fr
                                        push (int64 (memLen >>> 16))
                                    | 0x40 -> // memory.grow
                                        let _z = readUImm fr
                                        let delta = int (pop ())
                                        let curPages = memLen >>> 16
                                        if delta < 0 || curPages + delta > m.MaxPages then push -1L
                                        else
                                            memLen <- (curPages + delta) * 65536
                                            push (int64 curPages)
                                    | 0x41 -> // i32.const
                                        let v = readI32Imm fr
                                        if trapErr.IsNone then push (int64 v)
                                    | 0x42 -> // i64.const
                                        let v = readI64Imm fr
                                        if trapErr.IsNone then push v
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
                                    | 0xA7 -> // i32.wrap_i64
                                        let v = pop ()
                                        if trapErr.IsNone then push (int64 (int v))
                                    | 0xAC -> // i64.extend_i32_s
                                        let v = int (pop ())
                                        if trapErr.IsNone then push (int64 v)
                                    | 0xAD -> // i64.extend_i32_u
                                        let v = uint32 (int (pop ()))
                                        if trapErr.IsNone then push (int64 v)
                                    | _ -> trapErr <- Some NoSys

                            match trapErr with
                            | Some e -> Err e
                            | None when not halted -> Err NoSpc // out of fuel
                            | None ->
                                Ok { ReturnValue = retVal
                                     Memory = mem
                                     MemorySize = memLen
                                     StepsUsed = steps
                                     ExitCode = host.ExitCode }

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
