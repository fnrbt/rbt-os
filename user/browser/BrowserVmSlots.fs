module BrowserVmSlots

// ============================================================================
// Browser Document VM host slot implementation (BLV4SNAP protocol).
//
// Keeps all browser-specific import slots (`browser_engine_query`,
// `browser_buffer_*`, `browser_host_*`, `browser_vm_*`, `browser_compile_*`,
// `error:engine_type_error`) and JS-VM heap header/VA constants strictly
// inside user/browser/. All `libm:*` slots bind directly to `Rbt.Stdlib.rbo`
// (`NoAllocSysV`) inside ring 3 with zero host syscalls.
// ============================================================================

open VmProbe

[<Literal>]
let private maxInputLen = 64 * 1024 * 1024

[<Literal>]
let private maxBuilderBytes = 16 * 1024 * 1024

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

// ---- Small pure-F# formatting & LE helpers ---------------------------------

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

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

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readI32Le (buf: byte[]) (off: int) : int =
    int (readU32Le buf off)

let private readI64Le (buf: byte[]) (off: int) : int64 =
    let lo = uint64 (readU32Le buf off)
    let hi = uint64 (readU32Le buf (off + 4))
    int64 (lo ||| (hi <<< 32))

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

// ---- UTF-8 encoder helpers for guest UTF-16LE strings ----------------------

let private appendUtf8Scalar (out: ResizeArray<byte>) (scalar: int) : bool =
    if scalar <= 0x7F then
        if out.Count + 1 > maxBuilderBytes then false
        else
            out.Add(byte scalar)
            true
    elif scalar <= 0x7FF then
        if out.Count + 2 > maxBuilderBytes then false
        else
            out.Add(byte (0xC0 ||| (scalar >>> 6)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true
    elif scalar <= 0xFFFF then
        if out.Count + 3 > maxBuilderBytes then false
        else
            out.Add(byte (0xE0 ||| (scalar >>> 12)))
            out.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true
    else
        if out.Count + 4 > maxBuilderBytes then false
        else
            out.Add(byte (0xF0 ||| (scalar >>> 18)))
            out.Add(byte (0x80 ||| ((scalar >>> 12) &&& 0x3F)))
            out.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true

let private appendUtf8Replacement (out: ResizeArray<byte>) : bool =
    appendUtf8Scalar out 0xFFFD

// ---- Browser VM heap helpers -----------------------------------------------

let private tryReadBytesBlockLength (state: RunState) (blockVa: int64) (maxLen: int) : int option =
    if blockVa = 0L then None
    else
        let hdr = Array.zeroCreate<byte> bytesBlockHeaderSize
        if not (state.ReadGuest blockVa hdr 0 bytesBlockHeaderSize) then None
        elif int hdr.[0] <> heapTagBytesBlock || int hdr.[1] <> bytesBlockWidthByte then None
        else
            let len = readI32Le hdr 4
            if len < 0 || len > maxLen then None
            else Some len

let private bufferFromGuestString (state: RunState) (blockVa: int64) : int64 =
    if blockVa = 0L then -1L
    else
        let hdr = Array.zeroCreate<byte> stringHeaderSize
        if not (state.ReadGuest blockVa hdr 0 stringHeaderSize) then -1L
        elif int hdr.[0] <> heapTagString then -1L
        else
            let rawHdr = readU32Le hdr 0
            let units = int (rawHdr >>> 8)
            if units = 0 then 0L
            elif units < 0 || units > maxBuilderBytes / 2 then -1L
            else
                let rawBytes = Array.zeroCreate<byte> (units * 2)
                if not (state.ReadGuest (blockVa + int64 stringHeaderSize) rawBytes 0 (units * 2)) then -1L
                else
                    let tmp = ResizeArray<byte>()
                    let mutable overflowed = false
                    let mutable pendingHigh = 0
                    let mutable i = 0
                    while i < units && not overflowed do
                        let cu = int rawBytes.[i * 2] ||| (int rawBytes.[i * 2 + 1] <<< 8)
                        if pendingHigh <> 0 then
                            let high = pendingHigh
                            pendingHigh <- 0
                            if cu >= 0xDC00 && cu <= 0xDFFF then
                                let scalar = 0x10000 + ((high - 0xD800) <<< 10) + (cu - 0xDC00)
                                if not (appendUtf8Scalar tmp scalar) then overflowed <- true
                            else
                                if not (appendUtf8Replacement tmp) then overflowed <- true
                                elif cu >= 0xD800 && cu <= 0xDBFF then
                                    pendingHigh <- cu
                                elif cu >= 0xDC00 && cu <= 0xDFFF then
                                    if not (appendUtf8Replacement tmp) then overflowed <- true
                                else
                                    if not (appendUtf8Scalar tmp cu) then overflowed <- true
                        elif cu >= 0xD800 && cu <= 0xDBFF then
                            pendingHigh <- cu
                        elif cu >= 0xDC00 && cu <= 0xDFFF then
                            if not (appendUtf8Replacement tmp) then overflowed <- true
                        else
                            if not (appendUtf8Scalar tmp cu) then overflowed <- true
                        i <- i + 1
                    if not overflowed && pendingHigh <> 0 then
                        if not (appendUtf8Replacement tmp) then overflowed <- true
                    if overflowed then -1L
                    else int64 (bufferAlloc state.Buffers (tmp.ToArray()))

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

let private readGuestU64 (state: RunState) (va: int64) : int64 =
    let buf = Array.zeroCreate<byte> 8
    if state.ReadGuest va buf 0 8 then
        readI64Le buf 0
    else 0L

/// Attach all browser Document VM import slots (`browser_*`, `runtime_host_*`,
/// `error:engine_type_error`, `libm:*`, and optional script compiler callback)
/// to a generic `VmProbe.RunState`.
[<Literal>]
let private numFormatTextVa = 0x500110000040L

let private radixDigits = "0123456789abcdefghijklmnopqrstuvwxyz"

let private repeatChar (c: char) (n: int) : string =
    let mutable s = ""
    for _ = 0 to n - 1 do
        s <- s + string c
    s

let private pow10Float (e: int) : float =
    let mutable r = 1.0
    if e >= 0 then
        for _ = 0 to e - 1 do
            r <- r * 10.0
    else
        for _ = 0 to (-e) - 1 do
            r <- r / 10.0
    r

let private floorLog10Pos (v: float) : int =
    let mutable e = 0
    let mutable x = v
    while x >= 10.0 && e < 310 do
        x <- x / 10.0
        e <- e + 1
    while x < 1.0 && e > -325 do
        x <- x * 10.0
        e <- e - 1
    e

let private formatIntDigits (n: int64) (radix: int) : string =
    if n = 0L then "0"
    else
        let r = int64 radix
        let mutable x = n
        let mutable s = ""
        while x > 0L do
            let d = int (x % r)
            s <- string radixDigits.[d] + s
            x <- x / r
        s

let private formatFixedPos (mag: float) (fracDigits: int) : string =
    let fd = if fracDigits < 0 then 0 elif fracDigits > 100 then 100 else fracDigits
    if mag = 0.0 then
        if fd = 0 then "0" else "0." + repeatChar '0' fd
    elif mag >= 1e18 then
        // Beyond int64 integer precision: emit scaled digits with trailing zeros.
        let e = floorLog10Pos mag
        let mutable x = mag / pow10Float (e - 14)
        let mutable scaled = int64 (x + 0.5)
        let ds = formatIntDigits scaled 10
        let intPart = ds + repeatChar '0' (max 0 (e - 14))
        if fd = 0 then intPart else intPart + "." + repeatChar '0' fd
    else
        let scale = pow10Float fd
        let scaled = int64 (mag * scale + 0.5)
        let intPart = int64 (mag)
        if fd <= 12 && mag * scale < 9e18 then
            let ds = formatIntDigits scaled 10
            if fd = 0 then ds
            else
                let padded = if ds.Length <= fd then repeatChar '0' (fd + 1 - ds.Length) + ds else ds
                let cut = padded.Length - fd
                padded.Substring(0, cut) + "." + padded.Substring(cut)
        else
            let intStr = formatIntDigits intPart 10
            let mutable frac = mag - float intPart
            let mutable fs = ""
            for _ = 0 to fd - 1 do
                frac <- frac * 10.0
                let d = int frac
                let cd = if d < 0 then 0 elif d > 9 then 9 else d
                fs <- fs + string radixDigits.[cd]
                frac <- frac - float cd
            if fd = 0 then intStr else intStr + "." + fs

let private formatExpPos (mag: float) (fracDigits: int) : string =
    let fd = if fracDigits < 0 then 0 elif fracDigits > 100 then 100 else fracDigits
    if mag = 0.0 then
        let mant = if fd = 0 then "0" else "0." + repeatChar '0' fd
        mant + "e+0"
    else
        let mutable e = floorLog10Pos mag
        let mutable m = mag / pow10Float e
        // Round to fd fractional digits (capped at 15 significant digits of IEEE-754 double).
        let rfd = if fd > 15 then 15 else fd
        let scale = pow10Float rfd
        let mutable rounded = int64 (m * scale + 0.5)
        let limit = int64 (scale * 10.0 + 0.5)
        if rounded >= limit then
            rounded <- rounded / 10L
            e <- e + 1
        let ds = formatIntDigits rounded 10
        let mant =
            if fd = 0 then ds.Substring(0, 1)
            else
                let fracSrc = if ds.Length > 1 then ds.Substring(1) else ""
                let frac =
                    if fracSrc.Length < fd then fracSrc + repeatChar '0' (fd - fracSrc.Length)
                    elif fracSrc.Length > fd then fracSrc.Substring(0, fd)
                    else fracSrc
                ds.Substring(0, 1) + "." + frac
        let sign = if e >= 0 then "+" else "-"
        let absE = if e >= 0 then e else -e
        mant + "e" + sign + intToDec absE

let private formatShortestPos (mag: float) : string =
    if mag = 0.0 then "0"
    else
        let e = floorLog10Pos mag
        // Check exact integer fast-path
        if mag < 9e15 && float (int64 mag) = mag then
            formatIntDigits (int64 mag) 10
        elif e < -6 || e >= 21 then
            // Strip trailing zeros from exponential mantissa.
            let raw = formatExpPos mag 14
            let mutable eIdx = -1
            for i = 0 to raw.Length - 1 do
                if raw.[i] = 'e' then eIdx <- i
            if eIdx < 0 then raw
            else
                let mutable mEnd = eIdx
                while mEnd > 1 && raw.[mEnd - 1] = '0' do
                    mEnd <- mEnd - 1
                if mEnd > 1 && raw.[mEnd - 1] = '.' then
                    mEnd <- mEnd - 1
                raw.Substring(0, mEnd) + raw.Substring(eIdx)
        else
            let fd =
                if e >= 0 then max 0 (14 - e)
                else min 20 (14 - e)
            let raw = formatFixedPos mag fd
            let mutable hasDot = false
            for i = 0 to raw.Length - 1 do
                if raw.[i] = '.' then hasDot <- true
            if not hasDot then raw
            else
                let mutable mEnd = raw.Length
                while mEnd > 1 && raw.[mEnd - 1] = '0' do
                    mEnd <- mEnd - 1
                if mEnd > 1 && raw.[mEnd - 1] = '.' then
                    mEnd <- mEnd - 1
                raw.Substring(0, mEnd)

let private formatRadixPos (mag: float) (radix: int) : string =
    let r = if radix < 2 || radix > 36 then 10 else radix
    if r = 10 then formatShortestPos mag
    elif mag = 0.0 then "0"
    else
        let rf = float r
        // Integer part
        let intStr =
            if mag < 9e18 then
                formatIntDigits (int64 mag) r
            else
                let mutable x = mag
                let mutable s = ""
                let mutable guard = 0
                while x >= 1.0 && guard < 1200 do
                    let q = float (int64 (x / rf))
                    let d = int (x - q * rf)
                    let cd = if d < 0 then 0 elif d >= r then r - 1 else d
                    s <- string radixDigits.[cd] + s
                    x <- q
                    guard <- guard + 1
                if s = "" then "0" else s
        // Fractional part
        let intVal = if mag < 9e18 then float (int64 mag) else mag
        let mutable frac = mag - intVal
        if frac <= 0.0 then intStr
        else
            let nextBits = System.BitConverter.DoubleToInt64Bits mag + 1L
            let nextVal = System.BitConverter.Int64BitsToDouble nextBits
            let mutable delta = 0.5 * (nextVal - mag)
            if delta < 1e-300 then delta <- 1e-300
            let mutable fs = ""
            let mutable count = 0
            while frac >= delta && count < 64 do
                frac <- frac * rf
                delta <- delta * rf
                let d = int frac
                let cd = if d < 0 then 0 elif d >= r then r - 1 else d
                fs <- fs + string radixDigits.[cd]
                frac <- frac - float cd
                count <- count + 1
            if fs.Length = 0 then intStr else intStr + "." + fs

/// Pure-F# IEEE-754 Number::toString/toFixed/toPrecision/toExponential formatter
/// matching Js.QuoteLang.JsHeap.NumFormatMode (0..5) with zero BCL globalization deps.
let formatNumberHost (bits: int64) (mode: int64) (arg: int64) : string =
    let expBits = int ((bits >>> 52) &&& 0x7FFL)
    let mantBits = bits &&& 0x000FFFFFFFFFFFFFL
    let isNeg = bits < 0L
    if expBits = 0x7FF then
        if mantBits <> 0L then "NaN"
        elif isNeg then "-Infinity"
        else "Infinity"
    else
        let magBits = bits &&& 0x7FFFFFFFFFFFFFFFL
        let mag = System.BitConverter.Int64BitsToDouble magBits
        let sign = if isNeg && mag <> 0.0 then "-" else ""
        let a = int arg
        if mode = 1L then sign + formatRadixPos mag a
        elif mode = 2L then sign + formatFixedPos mag a
        elif mode = 3L then
            let prec = if a < 1 then 1 elif a > 100 then 100 else a
            if mag = 0.0 then
                if prec = 1 then "0" else "0." + repeatChar '0' (prec - 1)
            else
                let e = floorLog10Pos mag
                if e < -6 || e >= prec then
                    sign + formatExpPos mag (prec - 1)
                else
                    sign + formatFixedPos mag (max 0 (prec - 1 - e))
        elif mode = 4L then sign + formatExpPos mag a
        elif mode = 5L then
            let raw = formatExpPos mag 14
            let mutable eIdx = -1
            for i = 0 to raw.Length - 1 do
                if raw.[i] = 'e' then eIdx <- i
            if eIdx < 0 then sign + raw
            else
                let mutable mEnd = eIdx
                while mEnd > 1 && raw.[mEnd - 1] = '0' do
                    mEnd <- mEnd - 1
                if mEnd > 1 && raw.[mEnd - 1] = '.' then mEnd <- mEnd - 1
                sign + raw.Substring(0, mEnd) + raw.Substring(eIdx)
        else
            sign + formatShortestPos mag

let private asciiUpperCu (cu: int) : int =
    if cu >= 97 && cu <= 122 then cu - 32
    elif cu >= 224 && cu <= 254 && cu <> 247 then cu - 32
    else cu

let private asciiLowerCu (cu: int) : int =
    if cu >= 65 && cu <= 90 then cu + 32
    elif cu >= 192 && cu <= 222 && cu <> 215 then cu + 32
    else cu

let private localeCaseMapGuest (state: RunState) (upper: bool) (srcVa: int64) (dstVa: int64) : int64 =
    if srcVa = 0L then -1L
    else
        let hdr = Array.zeroCreate<byte> 4
        if not (state.ReadGuest srcVa hdr 0 4) then -1L
        else
            let len = readI32Le hdr 0
            if len < 0 || len > 1048576 then -1L
            elif dstVa = 0L || len = 0 then int64 len
            else
                let byteLen = len * 2
                let buf = Array.zeroCreate<byte> byteLen
                if not (state.ReadGuest (srcVa + 4L) buf 0 byteLen) then -1L
                else
                    for i = 0 to len - 1 do
                        let lo = int buf.[i * 2] &&& 0xFF
                        let hi = int buf.[i * 2 + 1] &&& 0xFF
                        let cu = lo ||| (hi <<< 8)
                        let outCu = if upper then asciiUpperCu cu else asciiLowerCu cu
                        buf.[i * 2] <- byte (outCu &&& 0xFF)
                        buf.[i * 2 + 1] <- byte ((outCu >>> 8) &&& 0xFF)
                    if state.WriteGuest (dstVa + 4L) buf 0 byteLen then int64 len else -1L

type TimerHintState =
    { mutable Count: int
      mutable MinDeadlineMs: int64
      mutable MinBrowserTaskMs: int64
      mutable PausedMs: int64
      mutable PendingAsyncCount: int }

let createTimerHintState () : TimerHintState =
    { Count = 0
      MinDeadlineMs = -1L
      MinBrowserTaskMs = -1L
      PausedMs = 0L
      PendingAsyncCount = 0 }

let hostNowMs (state: RunState) (hints: TimerHintState) : int64 =
    state.NowMs () - hints.PausedMs

let nextTimerDueInMs (state: RunState) (hints: TimerHintState) : int64 option =
    if hints.MinDeadlineMs < 0L then None
    else Some (hints.MinDeadlineMs - hostNowMs state hints)

let hasOverdueTimer (state: RunState) (hints: TimerHintState) : bool =
    hints.MinDeadlineMs >= 0L && hints.MinDeadlineMs <= hostNowMs state hints

let turnReady (state: RunState) (hints: TimerHintState) more =
    more || hints.PendingAsyncCount > 0 || hasOverdueTimer state hints

// RunState.NowMs is the monotonic clock rounded down to ms. Translate the
// VM's paused clock back to that clock, not a fresh interval per input.
let nextWakeDelayUs (hints: TimerHintState) more frameDueUs nowUs =
    if more || hints.PendingAsyncCount > 0 then 0L
    else
        let frame = if frameDueUs < 0L then -1L else max 0L (frameDueUs - nowUs)
        if hints.MinDeadlineMs < 0L then frame
        else
            let remaining = hints.MinDeadlineMs - (nowUs / 1000L - hints.PausedMs)
            // Bound guest-supplied delays before conversion to microseconds.
            let timer =
                if remaining <= 0L then 0L
                else min remaining 2147483647L * 1000L - nowUs % 1000L
            if frame < 0L then timer else min timer frame

[<Literal>]
let fetchResponseEventType = 96

type private PendingVmEvent =
    { EventType: int
      Payload: byte[]
      HostBodyChain: int }

let private writeU16Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)

let private tryParseIntAscii (s: string) : int option =
    if s.Length = 0 then None
    else
        let mutable i = 0
        let mutable neg = false
        if s.[0] = '-' then
            neg <- true
            i <- 1
        if i >= s.Length then None
        else
            let mutable acc = 0L
            let mutable ok = true
            while ok && i < s.Length do
                let c = int s.[i]
                if c >= 48 && c <= 57 then
                    acc <- acc * 10L + int64 (c - 48)
                    if acc > 2147483648L then ok <- false
                else
                    ok <- false
                i <- i + 1
            if not ok then None
            else
                let signed = if neg then -acc else acc
                if signed < -2147483648L || signed > 2147483647L then None
                else Some (int signed)

let private readMsgLine (msg: string) (pos: int) : (string * int) option =
    if pos < 0 || pos > msg.Length then None
    else
        let mutable nl = -1
        let mutable i = pos
        while nl < 0 && i < msg.Length do
            if msg.[i] = '\n' then nl <- i
            i <- i + 1
        if nl < 0 then None
        else Some (msg.Substring(pos, nl - pos), nl + 1)

let private readMsgField (msg: string) (pos: int) : (string * int) option =
    match readMsgLine msg pos with
    | None -> None
    | Some (lenStr, nextPos) ->
        match tryParseIntAscii lenStr with
        | Some len when len >= 0 && nextPos + len <= msg.Length ->
            Some (msg.Substring(nextPos, len), nextPos + len)
        | _ -> None

/// Parse a BRHTTP1/BRHTTP2 abstract HTTP request message into (method, url, bodyChainIdToRelease).
let parseAbstractHttpRequest (msg: string) : (string * string * int) option =
    if msg.Length = 0 || msg.Length > maxInputLen then None
    else
        match readMsgLine msg 0 with
        | Some (version, afterVersion) when version = "BRHTTP1" || version = "BRHTTP2" ->
            match readMsgField msg afterVersion with
            | None -> None
            | Some (methodRaw, pos1) ->
                match readMsgField msg pos1 with
                | None -> None
                | Some (url, pos2) when url.Length > 0 ->
                    match readMsgLine msg pos2 with
                    | None -> None
                    | Some (hdrCountStr, pos3) ->
                        match tryParseIntAscii hdrCountStr with
                        | Some hdrCount when hdrCount >= 0 && hdrCount <= 4096 ->
                            let mutable curPos = pos3
                            let mutable ok = true
                            let mutable h = 0
                            while ok && h < hdrCount do
                                match readMsgField msg curPos with
                                | Some (name, pName) when name.Length > 0 ->
                                    match readMsgField msg pName with
                                    | Some (_value, pVal) -> curPos <- pVal
                                    | None -> ok <- false
                                | _ -> ok <- false
                                h <- h + 1
                            if not ok then None
                            else
                                let methodName = if methodRaw.Length = 0 then "GET" else methodRaw
                                match readMsgLine msg curPos with
                                | Some ("-1", bodyEnd) when bodyEnd = msg.Length ->
                                    Some (methodName, url, 0)
                                | Some (bodyLine, bodyStart) when version = "BRHTTP2" && strStartsWith bodyLine "chain:" && bodyStart = msg.Length ->
                                    match tryParseIntAscii (bodyLine.Substring(6)) with
                                    | Some ch when ch > 0 -> Some (methodName, url, ch)
                                    | _ -> None
                                | Some (bodyLenStr, bodyStart) ->
                                    match tryParseIntAscii bodyLenStr with
                                    | Some bodyLen when bodyLen >= 0 && bodyStart + bodyLen = msg.Length ->
                                        Some (methodName, url, 0)
                                    | _ -> None
                                | None -> None
                        | _ -> None
                | _ -> None
        | _ -> None

let private encodeUtf8Bounded (s: string) (maxBytes: int) : byte[] =
    let out = ResizeArray<byte>()
    let mutable i = 0
    let mutable stop = false
    while not stop && i < s.Length do
        let cu = int s.[i]
        let mutable scalar = cu
        let mutable step = 1
        if cu >= 0xD800 && cu <= 0xDBFF && i + 1 < s.Length then
            let lo = int s.[i + 1]
            if lo >= 0xDC00 && lo <= 0xDFFF then
                scalar <- 0x10000 + ((cu - 0xD800) <<< 10) + (lo - 0xDC00)
                step <- 2
            else
                scalar <- 0xFFFD
        elif cu >= 0xD800 && cu <= 0xDFFF then
            scalar <- 0xFFFD
        let needed =
            if scalar <= 0x7F then 1
            elif scalar <= 0x7FF then 2
            elif scalar <= 0xFFFF then 3
            else 4
        if out.Count + needed > maxBytes then
            stop <- true
        else
            appendUtf8Scalar out scalar |> ignore
            i <- i + step
    out.ToArray()

/// Encode EventType.FetchResponse (0x60 / 96) payload matching browser/engine/NativeBridge.fs:1107-1132.
let encodeFetchResponsePayload (fetchId: int) (status: int) (jsBodyChainId: int) (contentType: string) (errMsg: string) : byte[] =
    let ctBytes = encodeUtf8Bounded contentType 65535
    let errBytes = encodeUtf8Bounded errMsg 65535
    let out = Array.zeroCreate<byte> (16 + ctBytes.Length + errBytes.Length)
    writeI32Le out 0 fetchId
    writeI32Le out 4 status
    writeI32Le out 8 jsBodyChainId
    writeU16Le out 12 ctBytes.Length
    for i = 0 to ctBytes.Length - 1 do
        out.[14 + i] <- ctBytes.[i]
    let errOff = 14 + ctBytes.Length
    writeU16Le out errOff errBytes.Length
    for i = 0 to errBytes.Length - 1 do
        out.[errOff + 2 + i] <- errBytes.[i]
    out

// ---- Pluggable WebGL2 / WebGPU / WebAudio Host Builtin Bridge ---------------

type GpuHostContext =
    { ReadGuest: int64 -> byte[] -> int -> int -> bool
      WriteGuest: int64 -> byte[] -> int -> int -> bool
      ReadBuffer: int -> byte[] option
      WriteBuffer: int -> byte[] -> bool
      PresentCanvas: int -> int -> byte[] -> int }

type GpuHostBackend =
    { WebGlCreate: int -> int -> int
      WebGlStage: int -> byte[] -> int
      WebGlCall: int -> int -> int64 -> GpuHostContext -> int64
      WebGpuStage: int -> byte[] -> int
      WebGpuCall: int -> int64 -> int64 -> GpuHostContext -> int64
      AudioOp: int -> byte[] -> byte[] }

let private readF64ArgsFrom (ctx: GpuHostContext) (arg: int64) (count: int) : float[] =
    let out = Array.zeroCreate<float> count
    if count <= 0 || arg = 0L then out
    else
        let byteLen = count * 8
        let rawOpt =
            if arg > 0L && arg < 65536L then
                match ctx.ReadBuffer (int arg) with
                | Some bs when bs.Length >= byteLen -> Some bs
                | _ -> None
            else None
        let bytes =
            match rawOpt with
            | Some bs -> bs
            | None ->
                let tmp = Array.zeroCreate<byte> byteLen
                if ctx.ReadGuest arg tmp 0 byteLen then tmp else [||]
        if bytes.Length >= byteLen then
            for i = 0 to count - 1 do
                let bits = readI64Le bytes (i * 8)
                out.[i] <- System.BitConverter.Int64BitsToDouble bits
        out

let private readBytesFromArg (ctx: GpuHostContext) (arg: int64) (byteLen: int) : byte[] =
    if byteLen <= 0 || arg = 0L then [||]
    else
        let fromBuf =
            if arg > 0L && arg < 65536L then
                match ctx.ReadBuffer (int arg) with
                | Some bs ->
                    let take = min byteLen bs.Length
                    if take = bs.Length then Some bs
                    else
                        let slice = Array.zeroCreate<byte> take
                        for i = 0 to take - 1 do slice.[i] <- bs.[i]
                        Some slice
                | None -> None
            else None
        match fromBuf with
        | Some bs -> bs
        | None ->
            let tmp = Array.zeroCreate<byte> byteLen
            if ctx.ReadGuest arg tmp 0 byteLen then tmp else [||]

let private writeBytesToArg (ctx: GpuHostContext) (arg: int64) (src: byte[]) : int =
    if src.Length = 0 || arg = 0L then 0
    elif arg > 0L && arg < 65536L && ctx.WriteBuffer (int arg) src then src.Length
    elif ctx.WriteGuest arg src 0 src.Length then src.Length
    else 0

let private readUtf8Bytes (s: string) : byte[] =
    let out = ResizeArray<byte>()
    let mutable i = 0
    while i < s.Length do
        let cu = int s.[i]
        appendUtf8Scalar out cu |> ignore
        i <- i + 1
    out.ToArray()

let private readUtf8String (bs: byte[]) : string =
    Platform.RjsAbi.utf8Decode bs 0 bs.Length

let private f32BitsToFloat (bits: int) : float =
    let u = uint32 bits
    let sign = uint64 (u >>> 31) <<< 63
    let exp = int ((u >>> 23) &&& 0xFFu)
    let mant = uint64 (u &&& 0x7FFFFFu)
    let f64Bits =
        if exp = 0xFF then
            sign ||| (0x7FFUL <<< 52) ||| (mant <<< 29)
        elif exp = 0 then
            if mant = 0UL then sign
            else
                let mutable m = mant
                let mutable e = 897 // 1 - 127 + 1023
                while (m &&& 0x800000UL) = 0UL do
                    m <- m <<< 1
                    e <- e - 1
                sign ||| (uint64 e <<< 52) ||| ((m &&& 0x7FFFFFUL) <<< 29)
        else
            sign ||| (uint64 (exp + 896) <<< 52) ||| (mant <<< 29)
    System.BitConverter.Int64BitsToDouble (int64 f64Bits)

let private f32OfBytes (bs: byte[]) (off: int) : float =
    if off < 0 || off + 4 > bs.Length then 0.0
    else f32BitsToFloat (readI32Le bs off)

let private clampByte01 (v: float) : byte =
    if v <= 0.0 then 0uy
    elif v >= 1.0 then 255uy
    else byte (int (v * 255.0 + 0.5))

let private edgeFn (ax: float) (ay: float) (bx: float) (by: float) (px: float) (py: float) : float =
    (px - ax) * (by - ay) - (py - ay) * (bx - ax)

let private rasterizeTriangleRgba
    (fb: byte[]) (fbW: int) (fbH: int)
    (vpX: int) (vpY: int) (vpW: int) (vpH: int)
    (scEnabled: bool) (scX: int) (scY: int) (scW: int) (scH: int)
    (x0: float) (y0: float) (r0: float) (g0: float) (b0: float) (a0: float)
    (x1: float) (y1: float) (r1: float) (g1: float) (b1: float) (a1: float)
    (x2: float) (y2: float) (r2: float) (g2: float) (b2: float) (a2: float)
    : unit =
    let sx0 = float vpX + (x0 * 0.5 + 0.5) * float vpW
    let sy0 = float vpY + (y0 * 0.5 + 0.5) * float vpH
    let sx1 = float vpX + (x1 * 0.5 + 0.5) * float vpW
    let sy1 = float vpY + (y1 * 0.5 + 0.5) * float vpH
    let sx2 = float vpX + (x2 * 0.5 + 0.5) * float vpW
    let sy2 = float vpY + (y2 * 0.5 + 0.5) * float vpH
    let area = edgeFn sx0 sy0 sx1 sy1 sx2 sy2
    if area <> 0.0 then
        let minXf = min sx0 (min sx1 sx2)
        let maxXf = max sx0 (max sx1 sx2)
        let minYf = min sy0 (min sy1 sy2)
        let maxYf = max sy0 (max sy1 sy2)
        let mutable xMin = max 0 (int minXf)
        let mutable xMax = min (fbW - 1) (int maxXf)
        let mutable yMin = max 0 (int minYf)
        let mutable yMax = min (fbH - 1) (int maxYf)
        if scEnabled then
            xMin <- max xMin scX
            yMin <- max yMin scY
            xMax <- min xMax (scX + scW - 1)
            yMax <- min yMax (scY + scH - 1)
        let invArea = 1.0 / area
        let sign = if area > 0.0 then 1.0 else -1.0
        for py = yMin to yMax do
            let cy = float py + 0.5
            for px = xMin to xMax do
                let cx = float px + 0.5
                let w0 = edgeFn sx1 sy1 sx2 sy2 cx cy * sign
                let w1 = edgeFn sx2 sy2 sx0 sy0 cx cy * sign
                let w2 = edgeFn sx0 sy0 sx1 sy1 cx cy * sign
                if w0 >= 0.0 && w1 >= 0.0 && w2 >= 0.0 then
                    let bW0 = (w0 * sign) * invArea
                    let bW1 = (w1 * sign) * invArea
                    let bW2 = (w2 * sign) * invArea
                    let cr = bW0 * r0 + bW1 * r1 + bW2 * r2
                    let cg = bW0 * g0 + bW1 * g1 + bW2 * g2
                    let cb = bW0 * b0 + bW1 * b1 + bW2 * b2
                    let ca = bW0 * a0 + bW1 * a1 + bW2 * a2
                    let off = (py * fbW + px) * 4
                    fb.[off] <- clampByte01 cr
                    fb.[off + 1] <- clampByte01 cg
                    fb.[off + 2] <- clampByte01 cb
                    fb.[off + 3] <- clampByte01 ca

type private SwGlBuffer = { Id: int; mutable Data: byte[] }
type private SwGlShader = { Id: int; Stage: int; mutable Source: string; mutable Compiled: bool }
type private SwGlProgram = { Id: int; mutable VsId: int; mutable FsId: int; mutable Linked: bool; Uniforms: ResizeArray<string * float * float * float * float> }
type private SwGlAttrib = { mutable Enabled: bool; mutable Size: int; mutable Stride: int; mutable Offset: int; mutable BufferId: int }
type private SwGlContext =
    { Id: int
      mutable W: int
      mutable H: int
      mutable Pixels: byte[]
      mutable Staged: byte[]
      mutable LastErr: int
      mutable VpX: int
      mutable VpY: int
      mutable VpW: int
      mutable VpH: int
      mutable ScEnabled: bool
      mutable ScX: int
      mutable ScY: int
      mutable ScW: int
      mutable ScH: int
      mutable ClearR: float
      mutable ClearG: float
      mutable ClearB: float
      mutable ClearA: float
      mutable BoundArrayBuf: int
      mutable BoundElemBuf: int
      mutable CurrentProg: int
      mutable NextObjId: int
      Buffers: ResizeArray<SwGlBuffer>
      Shaders: ResizeArray<SwGlShader>
      Programs: ResizeArray<SwGlProgram>
      Attribs: SwGlAttrib[] }

type private SwGpuBuffer = { Id: int; mutable Data: byte[] }
type private SwGpuTexture = { Id: int; W: int; H: int; Pixels: byte[] }
type private SwGpuView = { Id: int; TexId: int }
type private SwGpuRenderCmd =
    | SwGpuBeginRender of viewId: int * loadClear: bool * cr: float * cg: float * cb: float * ca: float
    | SwGpuSetVertexBuf of slot: int * bufId: int * off: int
    | SwGpuDraw of vertexCount: int * firstVertex: int
    | SwGpuCopyTexToBuf of texId: int * dstBufId: int * dstOff: int * bytesPerRow: int * w: int * h: int
    | SwGpuCopyBufToBuf of srcBufId: int * srcOff: int * dstBufId: int * dstOff: int * size: int

type private SwGpuEncoder = { Id: int; Cmds: ResizeArray<SwGpuRenderCmd> }
type private SwGpuCmdBuf = { Id: int; Cmds: ResizeArray<SwGpuRenderCmd> }

/// Pure-F# software WebGL2 & WebGPU fallback backend (zero BCL deps beyond ResizeArray).
/// Supports full JS-driven clear, scissor, buffer, shader/program, vertex draw, readPixels,
/// copyTextureToBuffer, and top-down canvas presentation under both rbtc and HOST_TEST.
let createSoftwareGpuBackendWithAudio (audioOp: (int -> byte[] -> byte[]) option) : GpuHostBackend =
    let glContexts = ResizeArray<SwGlContext>()
    let mutable nextGlCtxId = 1
    let findGlCtx id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < glContexts.Count do
            if glContexts.[i].Id = id then found <- Some glContexts.[i]
            i <- i + 1
        found
    let findGlBuf (c: SwGlContext) id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < c.Buffers.Count do
            if c.Buffers.[i].Id = id then found <- Some c.Buffers.[i]
            i <- i + 1
        found
    let findGlShader (c: SwGlContext) id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < c.Shaders.Count do
            if c.Shaders.[i].Id = id then found <- Some c.Shaders.[i]
            i <- i + 1
        found
    let findGlProg (c: SwGlContext) id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < c.Programs.Count do
            if c.Programs.[i].Id = id then found <- Some c.Programs.[i]
            i <- i + 1
        found
    let allocGlObj (c: SwGlContext) =
        let id = c.NextObjId
        c.NextObjId <- id + 1
        id

    let mutable gpuStaged : byte[] = [||]
    let mutable nextGpuId = 1
    let allocGpuId () =
        let id = nextGpuId
        nextGpuId <- id + 1
        id
    let gpuBuffers = ResizeArray<SwGpuBuffer>()
    let gpuTextures = ResizeArray<SwGpuTexture>()
    let gpuViews = ResizeArray<SwGpuView>()
    let gpuEncoders = ResizeArray<SwGpuEncoder>()
    let gpuCmdBufs = ResizeArray<SwGpuCmdBuf>()
    let findGpuBuf id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < gpuBuffers.Count do
            if gpuBuffers.[i].Id = id then found <- Some gpuBuffers.[i]
            i <- i + 1
        found
    let findGpuTex id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < gpuTextures.Count do
            if gpuTextures.[i].Id = id then found <- Some gpuTextures.[i]
            i <- i + 1
        found
    let findGpuView id =
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < gpuViews.Count do
            if gpuViews.[i].Id = id then found <- Some gpuViews.[i]
            i <- i + 1
        found
    let findGpuEnc id =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < gpuEncoders.Count do
            if gpuEncoders.[i].Id = id then found <- i
            i <- i + 1
        found
    let findGpuCmdBuf id =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < gpuCmdBufs.Count do
            if gpuCmdBufs.[i].Id = id then found <- i
            i <- i + 1
        found

    let clearRgba (px: byte[]) (w: int) (h: int) (scEn: bool) (sx: int) (sy: int) (sw: int) (sh: int) (r: float) (g: float) (b: float) (a: float) =
        let cr, cg, cb, ca = clampByte01 r, clampByte01 g, clampByte01 b, clampByte01 a
        let x0 = if scEn then max 0 sx else 0
        let y0 = if scEn then max 0 sy else 0
        let x1 = if scEn then min w (sx + sw) else w
        let y1 = if scEn then min h (sy + sh) else h
        for y = y0 to y1 - 1 do
            for x = x0 to x1 - 1 do
                let off = (y * w + x) * 4
                px.[off] <- cr
                px.[off + 1] <- cg
                px.[off + 2] <- cb
                px.[off + 3] <- ca

    let readVec4From (bs: byte[]) (stride: int) (off: int) (size: int) (vIdx: int) (defX: float) (defY: float) (defZ: float) (defW: float) =
        let actualStride = if stride > 0 then stride else size * 4
        let baseOff = off + vIdx * actualStride
        let x = if size >= 1 then f32OfBytes bs baseOff else defX
        let y = if size >= 2 then f32OfBytes bs (baseOff + 4) else defY
        let z = if size >= 3 then f32OfBytes bs (baseOff + 8) else defZ
        let w = if size >= 4 then f32OfBytes bs (baseOff + 12) else defW
        struct (x, y, z, w)

    let glCreate (w: int) (h: int) =
        let cw = max 1 w
        let ch = max 1 h
        let id = nextGlCtxId
        nextGlCtxId <- id + 1
        let attribs = Array.init 16 (fun _ -> { Enabled = false; Size = 4; Stride = 0; Offset = 0; BufferId = 0 })
        glContexts.Add
            { Id = id; W = cw; H = ch; Pixels = Array.zeroCreate<byte> (cw * ch * 4); Staged = [||]; LastErr = 0
              VpX = 0; VpY = 0; VpW = cw; VpH = ch; ScEnabled = false; ScX = 0; ScY = 0; ScW = cw; ScH = ch
              ClearR = 0.0; ClearG = 0.0; ClearB = 0.0; ClearA = 1.0
              BoundArrayBuf = 0; BoundElemBuf = 0; CurrentProg = 0; NextObjId = 1
              Buffers = ResizeArray(); Shaders = ResizeArray(); Programs = ResizeArray(); Attribs = attribs }
        id

    let glStage (ctxId: int) (data: byte[]) =
        match findGlCtx ctxId with
        | None -> -1
        | Some c ->
            c.Staged <- data
            data.Length

    let glCall (ctxId: int) (op: int) (arg: int64) (ctx: GpuHostContext) : int64 =
        if op = 999 then
            let mutable i = glContexts.Count - 1
            while i >= 0 do
                if glContexts.[i].Id = ctxId then glContexts.RemoveAt i
                i <- i - 1
            0L
        else
        match findGlCtx ctxId with
        | None -> -1L
        | Some c ->
            match op with
            | 101 -> int64 (writeBytesToArg ctx arg c.Staged)
            | 102 ->
                let bs = readBytesFromArg ctx arg 65536
                c.Staged <- bs
                0L
            | 1 ->
                let e = c.LastErr
                c.LastErr <- 0
                int64 e
            | 2 ->
                let a = readF64ArgsFrom ctx arg 1
                let pname = int a.[0]
                if pname = 0x0D33 then 4096L // MAX_TEXTURE_SIZE
                elif pname = 0x8869 then 16L // MAX_VERTEX_ATTRIBS
                elif pname = 0x8B8D then int64 c.CurrentProg
                else 0L
            | 3 ->
                let a = readF64ArgsFrom ctx arg 1
                let s =
                    match int a.[0] with
                    | 0x1F00 -> "rbt-os"
                    | 0x1F01 -> "rbt-os software WebGL2"
                    | 0x1F02 -> "OpenGL ES 3.0 (WebGL 2.0 SW)"
                    | 0x8B8C -> "OpenGL ES GLSL ES 3.00"
                    | _ -> ""
                let bs = readUtf8Bytes s
                c.Staged <- bs
                int64 bs.Length
            | 4 ->
                let a = readF64ArgsFrom ctx arg 2
                let nw, nh = max 1 (int a.[0]), max 1 (int a.[1])
                if nw <> c.W || nh <> c.H then
                    c.W <- nw; c.H <- nh
                    c.Pixels <- Array.zeroCreate<byte> (nw * nh * 4)
                    c.VpX <- 0; c.VpY <- 0; c.VpW <- nw; c.VpH <- nh
                    c.ScX <- 0; c.ScY <- 0; c.ScW <- nw; c.ScH <- nh
                0L
            | 5 ->
                let a = readF64ArgsFrom ctx arg 4
                c.VpX <- int a.[0]; c.VpY <- int a.[1]; c.VpW <- max 1 (int a.[2]); c.VpH <- max 1 (int a.[3])
                0L
            | 6 ->
                let a = readF64ArgsFrom ctx arg 4
                c.ScX <- int a.[0]; c.ScY <- int a.[1]; c.ScW <- max 0 (int a.[2]); c.ScH <- max 0 (int a.[3])
                0L
            | 7 ->
                let a = readF64ArgsFrom ctx arg 4
                c.ClearR <- a.[0]; c.ClearG <- a.[1]; c.ClearB <- a.[2]; c.ClearA <- a.[3]
                0L
            | 10 ->
                let a = readF64ArgsFrom ctx arg 1
                if (int a.[0] &&& 0x4000) <> 0 then
                    clearRgba c.Pixels c.W c.H c.ScEnabled c.ScX c.ScY c.ScW c.ScH c.ClearR c.ClearG c.ClearB c.ClearA
                0L
            | 11 ->
                let a = readF64ArgsFrom ctx arg 1
                if int a.[0] = 0x0C11 then c.ScEnabled <- true
                0L
            | 12 ->
                let a = readF64ArgsFrom ctx arg 1
                if int a.[0] = 0x0C11 then c.ScEnabled <- false
                0L
            | 30 ->
                let id = allocGlObj c
                c.Buffers.Add { Id = id; Data = [||] }
                int64 id
            | 32 ->
                let a = readF64ArgsFrom ctx arg 2
                let tgt = int a.[0]
                if tgt = 0x8892 then c.BoundArrayBuf <- int a.[1]
                elif tgt = 0x8893 then c.BoundElemBuf <- int a.[1]
                0L
            | 33 ->
                let a = readF64ArgsFrom ctx arg 4
                let tgt = int a.[0]
                let bid = if tgt = 0x8893 then c.BoundElemBuf else c.BoundArrayBuf
                match findGlBuf c bid with
                | Some b ->
                    if a.[3] <> 0.0 then
                        let copy = Array.zeroCreate<byte> c.Staged.Length
                        for i = 0 to c.Staged.Length - 1 do copy.[i] <- c.Staged.[i]
                        b.Data <- copy
                    else
                        b.Data <- Array.zeroCreate<byte> (max 0 (int a.[1]))
                | None -> ()
                0L
            | 34 ->
                let a = readF64ArgsFrom ctx arg 2
                let tgt = int a.[0]
                let off = max 0 (int a.[1])
                let bid = if tgt = 0x8893 then c.BoundElemBuf else c.BoundArrayBuf
                match findGlBuf c bid with
                | Some b ->
                    let take = min c.Staged.Length (max 0 (b.Data.Length - off))
                    for i = 0 to take - 1 do b.Data.[off + i] <- c.Staged.[i]
                | None -> ()
                0L
            | 40 -> int64 (allocGlObj c) // VAO
            | 42 -> 0L // bindVertexArray
            | 43 ->
                let loc = int arg
                if loc >= 0 && loc < c.Attribs.Length then c.Attribs.[loc].Enabled <- true
                0L
            | 44 ->
                let loc = int arg
                if loc >= 0 && loc < c.Attribs.Length then c.Attribs.[loc].Enabled <- false
                0L
            | 45 ->
                let a = readF64ArgsFrom ctx arg 6
                let loc = int a.[0]
                if loc >= 0 && loc < c.Attribs.Length then
                    let at = c.Attribs.[loc]
                    at.Size <- max 1 (min 4 (int a.[1]))
                    at.Stride <- max 0 (int a.[4])
                    at.Offset <- max 0 (int a.[5])
                    at.BufferId <- c.BoundArrayBuf
                0L
            | 50 ->
                let id = allocGlObj c
                c.Shaders.Add { Id = id; Stage = int arg; Source = ""; Compiled = false }
                int64 id
            | 52 ->
                match findGlShader c (int arg) with
                | Some sh -> sh.Source <- readUtf8String c.Staged
                | None -> ()
                0L
            | 53 ->
                match findGlShader c (int arg) with
                | Some sh -> sh.Compiled <- sh.Source.Length > 0
                | None -> ()
                0L
            | 54 ->
                match findGlShader c (int arg) with
                | Some sh when sh.Compiled -> 1L
                | _ -> 0L
            | 55 -> c.Staged <- [||]; 0L
            | 56 ->
                let id = allocGlObj c
                c.Programs.Add { Id = id; VsId = 0; FsId = 0; Linked = false; Uniforms = ResizeArray() }
                int64 id
            | 58 ->
                let a = readF64ArgsFrom ctx arg 2
                match findGlProg c (int a.[0]), findGlShader c (int a.[1]) with
                | Some p, Some sh ->
                    if sh.Stage = 0x8B31 then p.VsId <- sh.Id
                    else p.FsId <- sh.Id
                | _ -> ()
                0L
            | 60 ->
                match findGlProg c (int arg) with
                | Some p -> p.Linked <- p.VsId > 0 && p.FsId > 0
                | None -> ()
                0L
            | 61 ->
                match findGlProg c (int arg) with
                | Some p when p.Linked -> 1L
                | _ -> 0L
            | 62 -> c.Staged <- [||]; 0L
            | 63 -> c.CurrentProg <- int arg; 0L
            | 64 ->
                let name = readUtf8String c.Staged
                if name = "aColor" || name = "color" || name = "vColor" then 1L else 0L
            | 65 -> 1L
            | 70 ->
                let a = readF64ArgsFrom ctx arg 2
                match findGlProg c c.CurrentProg with
                | Some p -> p.Uniforms.Add("u", a.[1], 0.0, 0.0, 1.0)
                | None -> ()
                0L
            | 73 ->
                let a = readF64ArgsFrom ctx arg 5
                match findGlProg c c.CurrentProg with
                | Some p ->
                    p.Uniforms.Clear()
                    p.Uniforms.Add("u", a.[1], a.[2], a.[3], a.[4])
                | None -> ()
                0L
            | 120 ->
                let a = readF64ArgsFrom ctx arg 3
                let mode, first, count = int a.[0], int a.[1], int a.[2]
                if mode = 4 && count >= 3 then // GL_TRIANGLES
                    let posAttr = c.Attribs.[0]
                    let colAttr = c.Attribs.[1]
                    let uR, uG, uB, uA =
                        match findGlProg c c.CurrentProg with
                        | Some p when p.Uniforms.Count > 0 ->
                            let (_, r, g, b, al) = p.Uniforms.[p.Uniforms.Count - 1]
                            r, g, b, al
                        | _ -> 1.0, 0.0, 0.0, 1.0
                    let posBufOpt = if posAttr.Enabled then findGlBuf c posAttr.BufferId else None
                    let colBufOpt = if colAttr.Enabled then findGlBuf c colAttr.BufferId else None
                    match posBufOpt with
                    | Some pb ->
                        let mutable t = 0
                        while t + 2 < count do
                            let i0, i1, i2 = first + t, first + t + 1, first + t + 2
                            let struct (x0, y0, _, _) = readVec4From pb.Data posAttr.Stride posAttr.Offset posAttr.Size i0 0.0 0.0 0.0 1.0
                            let struct (x1, y1, _, _) = readVec4From pb.Data posAttr.Stride posAttr.Offset posAttr.Size i1 0.0 0.0 0.0 1.0
                            let struct (x2, y2, _, _) = readVec4From pb.Data posAttr.Stride posAttr.Offset posAttr.Size i2 0.0 0.0 0.0 1.0
                            let struct (r0, g0, b0, al0), struct (r1, g1, b1, al1), struct (r2, g2, b2, al2) =
                                match colBufOpt with
                                | Some cb ->
                                    readVec4From cb.Data colAttr.Stride colAttr.Offset colAttr.Size i0 uR uG uB uA,
                                    readVec4From cb.Data colAttr.Stride colAttr.Offset colAttr.Size i1 uR uG uB uA,
                                    readVec4From cb.Data colAttr.Stride colAttr.Offset colAttr.Size i2 uR uG uB uA
                                | None ->
                                    struct (uR, uG, uB, uA), struct (uR, uG, uB, uA), struct (uR, uG, uB, uA)
                            rasterizeTriangleRgba c.Pixels c.W c.H c.VpX c.VpY c.VpW c.VpH c.ScEnabled c.ScX c.ScY c.ScW c.ScH
                                x0 y0 r0 g0 b0 al0 x1 y1 r1 g1 b1 al1 x2 y2 r2 g2 b2 al2
                            t <- t + 3
                    | None -> ()
                0L
            | 124 ->
                let a = readF64ArgsFrom ctx arg 6
                let rx, ry, rw, rh = max 0 (int a.[0]), max 0 (int a.[1]), max 0 (int a.[2]), max 0 (int a.[3])
                let out = Array.zeroCreate<byte> (rw * rh * 4)
                for row = 0 to rh - 1 do
                    let sy = ry + row
                    if sy >= 0 && sy < c.H then
                        for col = 0 to rw - 1 do
                            let sx = rx + col
                            if sx >= 0 && sx < c.W then
                                let srcOff = (sy * c.W + sx) * 4
                                let dstOff = (row * rw + col) * 4
                                out.[dstOff] <- c.Pixels.[srcOff]
                                out.[dstOff + 1] <- c.Pixels.[srcOff + 1]
                                out.[dstOff + 2] <- c.Pixels.[srcOff + 2]
                                out.[dstOff + 3] <- c.Pixels.[srcOff + 3]
                c.Staged <- out
                int64 out.Length
            | 125 ->
                let rowBytes = c.W * 4
                let topDown = Array.zeroCreate<byte> (rowBytes * c.H)
                for y = 0 to c.H - 1 do
                    let srcRow = (c.H - 1 - y) * rowBytes
                    let dstRow = y * rowBytes
                    for i = 0 to rowBytes - 1 do
                        topDown.[dstRow + i] <- c.Pixels.[srcRow + i]
                int64 (ctx.PresentCanvas c.W c.H topDown)
            | 24 | 25 -> 0L // finish / flush
            | _ -> 0L

    let gpuStage (_reserved: int) (data: byte[]) =
        gpuStaged <- data
        data.Length

    let gpuCall (op: int) (arg: int64) (extra: int64) (ctx: GpuHostContext) : int64 =
        match op with
        | 1 -> 1L // requestAdapter -> available
        | 2 ->
            gpuStaged <- readBytesFromArg ctx arg 65536
            0L
        | 3 -> int64 (writeBytesToArg ctx arg gpuStaged)
        | 10 ->
            let a = readF64ArgsFrom ctx arg 2
            let id = allocGpuId ()
            gpuBuffers.Add { Id = id; Data = Array.zeroCreate<byte> (max 1 (int a.[0])) }
            int64 id
        | 11 ->
            let mutable i = gpuBuffers.Count - 1
            while i >= 0 do
                if gpuBuffers.[i].Id = int arg then gpuBuffers.RemoveAt i
                i <- i - 1
            0L
        | 12 ->
            let a = readF64ArgsFrom ctx arg 2
            let off = max 0 (int a.[1])
            match findGpuBuf (int a.[0]) with
            | Some b ->
                let take = min gpuStaged.Length (max 0 (b.Data.Length - off))
                for i = 0 to take - 1 do b.Data.[off + i] <- gpuStaged.[i]
            | None -> ()
            0L
        | 13 ->
            let a = readF64ArgsFrom ctx arg 3
            let off = max 0 (int a.[1])
            let sz = max 0 (int a.[2])
            match findGpuBuf (int a.[0]) with
            | Some b ->
                let out = Array.zeroCreate<byte> sz
                let take = min sz (max 0 (b.Data.Length - off))
                for i = 0 to take - 1 do out.[i] <- b.Data.[off + i]
                gpuStaged <- out
                int64 sz
            | None -> 0L
        | 20 ->
            let a = readF64ArgsFrom ctx arg 4
            let w, h = max 1 (int a.[0]), max 1 (int a.[1])
            let id = allocGpuId ()
            gpuTextures.Add { Id = id; W = w; H = h; Pixels = Array.zeroCreate<byte> (w * h * 4) }
            int64 id
        | 21 ->
            let id = allocGpuId ()
            gpuViews.Add { Id = id; TexId = int arg }
            int64 id
        | 22 ->
            let a = readF64ArgsFrom ctx arg 4
            match findGpuTex (int a.[0]) with
            | Some t ->
                let take = min gpuStaged.Length t.Pixels.Length
                for i = 0 to take - 1 do t.Pixels.[i] <- gpuStaged.[i]
            | None -> ()
            0L
        | 23 ->
            let mutable i = gpuTextures.Count - 1
            while i >= 0 do
                if gpuTextures.[i].Id = int arg then gpuTextures.RemoveAt i
                i <- i - 1
            0L
        | 24 | 30 | 40 | 41 | 50 | 51 | 52 ->
            int64 (allocGpuId ())
        | 60 ->
            let id = allocGpuId ()
            gpuEncoders.Add { Id = id; Cmds = ResizeArray() }
            int64 id
        | 61 ->
            let a = readF64ArgsFrom ctx arg 9
            let ei = findGpuEnc (int a.[0])
            if ei >= 0 then
                gpuEncoders.[ei].Cmds.Add(SwGpuBeginRender(int a.[1], a.[2] <> 0.0, a.[3], a.[4], a.[5], a.[6]))
            0L
        | 64 ->
            let a = readF64ArgsFrom ctx arg 4
            let ei = findGpuEnc (int a.[0])
            if ei >= 0 then
                gpuEncoders.[ei].Cmds.Add(SwGpuSetVertexBuf(int a.[1], int a.[2], max 0 (int a.[3])))
            0L
        | 66 ->
            let a = readF64ArgsFrom ctx arg 5
            let ei = findGpuEnc (int a.[0])
            if ei >= 0 then
                gpuEncoders.[ei].Cmds.Add(SwGpuDraw(int a.[1], int a.[3]))
            0L
        | 75 ->
            let a = readF64ArgsFrom ctx arg 6
            let ei = findGpuEnc (int a.[0])
            if ei >= 0 then
                gpuEncoders.[ei].Cmds.Add(SwGpuCopyBufToBuf(int a.[1], int a.[2], int a.[3], int a.[4], int a.[5]))
            0L
        | 76 ->
            let a = readF64ArgsFrom ctx arg 7
            let ei = findGpuEnc (int a.[0])
            if ei >= 0 then
                gpuEncoders.[ei].Cmds.Add(SwGpuCopyTexToBuf(int a.[1], int a.[2], int a.[3], int a.[4], int a.[5], int a.[6]))
            0L
        | 77 ->
            let ei = findGpuEnc (int arg)
            if ei >= 0 then
                let enc = gpuEncoders.[ei]
                gpuEncoders.RemoveAt ei
                let cid = allocGpuId ()
                gpuCmdBufs.Add { Id = cid; Cmds = enc.Cmds }
                int64 cid
            else 0L
        | 78 ->
            let n = max 0 (int extra)
            let ids = readF64ArgsFrom ctx arg n
            for k = 0 to n - 1 do
                let ci = findGpuCmdBuf (int ids.[k])
                if ci >= 0 then
                    let cmds = gpuCmdBufs.[ci].Cmds
                    gpuCmdBufs.RemoveAt ci
                    let mutable curTex : SwGpuTexture option = None
                    let mutable curVb : (SwGpuBuffer * int) option = None
                    for j = 0 to cmds.Count - 1 do
                        match cmds.[j] with
                        | SwGpuBeginRender(viewId, loadClear, cr, cg, cb, ca) ->
                            match findGpuView viewId with
                            | Some v ->
                                match findGpuTex v.TexId with
                                | Some t ->
                                    curTex <- Some t
                                    if loadClear then clearRgba t.Pixels t.W t.H false 0 0 t.W t.H cr cg cb ca
                                | None -> curTex <- None
                            | None -> curTex <- None
                        | SwGpuSetVertexBuf(_slot, bufId, off) ->
                            match findGpuBuf bufId with
                            | Some b -> curVb <- Some (b, off)
                            | None -> curVb <- None
                        | SwGpuDraw(vc, firstV) ->
                            match curTex, curVb with
                            | Some t, Some (vb, off) when vc >= 3 ->
                                let mutable idx = 0
                                while idx + 2 < vc do
                                    let i0, i1, i2 = firstV + idx, firstV + idx + 1, firstV + idx + 2
                                    let struct (x0, y0, _, _) = readVec4From vb.Data 32 off 4 i0 0.0 0.0 0.0 1.0
                                    let struct (r0, g0, b0, a0) = readVec4From vb.Data 32 (off + 16) 4 i0 1.0 0.0 0.0 1.0
                                    let struct (x1, y1, _, _) = readVec4From vb.Data 32 off 4 i1 0.0 0.0 0.0 1.0
                                    let struct (r1, g1, b1, a1) = readVec4From vb.Data 32 (off + 16) 4 i1 0.0 1.0 0.0 1.0
                                    let struct (x2, y2, _, _) = readVec4From vb.Data 32 off 4 i2 0.0 0.0 0.0 1.0
                                    let struct (r2, g2, b2, a2) = readVec4From vb.Data 32 (off + 16) 4 i2 0.0 0.0 1.0 1.0
                                    rasterizeTriangleRgba t.Pixels t.W t.H 0 0 t.W t.H false 0 0 t.W t.H
                                        x0 (-y0) r0 g0 b0 a0 x1 (-y1) r1 g1 b1 a1 x2 (-y2) r2 g2 b2 a2
                                    idx <- idx + 3
                            | _ -> ()
                        | SwGpuCopyBufToBuf(sId, sOff, dId, dOff, sz) ->
                            match findGpuBuf sId, findGpuBuf dId with
                            | Some sb, Some db ->
                                let take = min sz (min (max 0 (sb.Data.Length - sOff)) (max 0 (db.Data.Length - dOff)))
                                for i = 0 to take - 1 do db.Data.[dOff + i] <- sb.Data.[sOff + i]
                            | _ -> ()
                        | SwGpuCopyTexToBuf(tId, dId, dOff, bpr, w, h) ->
                            match findGpuTex tId, findGpuBuf dId with
                            | Some t, Some db ->
                                let rowBytes = min (t.W * 4) (min bpr (w * 4))
                                let rows = min t.H h
                                for r = 0 to rows - 1 do
                                    let srcOff = r * t.W * 4
                                    let dstOff = dOff + r * bpr
                                    if dstOff + rowBytes <= db.Data.Length then
                                        for i = 0 to rowBytes - 1 do
                                            db.Data.[dstOff + i] <- t.Pixels.[srcOff + i]
                            | _ -> ()
            0L
        | 80 ->
            match findGpuTex (int arg) with
            | Some t -> int64 (ctx.PresentCanvas t.W t.H t.Pixels)
            | None -> -1L
        | _ -> 0L

    let defaultAudio =
        match audioOp with
        | Some fn -> fn
        | None -> fun _ _ -> [| 0uy; 0uy; 0uy; 0uy |]

    { WebGlCreate = glCreate
      WebGlStage = glStage
      WebGlCall = glCall
      WebGpuStage = gpuStage
      WebGpuCall = gpuCall
      AudioOp = defaultAudio }

let createSoftwareGpuBackend () : GpuHostBackend =
    createSoftwareGpuBackendWithAudio None

let attachWithGpuAndPresent
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    (timerHints: TimerHintState)
    (fetchAsync: (string -> string -> Result<int * string * byte[], string>) option)
    (gpuBackend: GpuHostBackend option)
    (presentCanvas: (int -> int -> byte[] -> int) option)
    : unit =
    let gpu =
        match gpuBackend with
        | Some b -> b
        | None -> createSoftwareGpuBackend ()
    let presentFn =
        match presentCanvas with
        | Some fn -> fn
        | None -> fun _w _h _rgba -> 0
    let gpuCtx : GpuHostContext =
        { ReadGuest = fun va dst off len -> state.ReadGuest va dst off len
          WriteGuest = fun va src off len -> state.WriteGuest va src off len
          ReadBuffer = fun handle -> bufferTryGetBytes state.Buffers handle
          WriteBuffer = fun handle src ->
              match bufferTryGetBytes state.Buffers handle with
              | Some dst when dst.Length >= src.Length ->
                  for i = 0 to src.Length - 1 do dst.[i] <- src.[i]
                  true
              | _ -> false
          PresentCanvas = presentFn }
    let mutable typeErrorCount = 0
    let pendingEvents = ResizeArray<PendingVmEvent>()
    let mutable currentEventType = 0
    let mutable currentPayload : byte[] = [||]
    let mutable currentHostBodyChain = 0

    let clearCurrentEvent () =
        currentEventType <- 0
        currentPayload <- [||]
        currentHostBodyChain <- 0

    let enqueueEvent (evType: int) (payload: byte[]) (hostBodyChain: int) =
        pendingEvents.Add { EventType = evType; Payload = payload; HostBodyChain = hostBodyChain }
        timerHints.PendingAsyncCount <- pendingEvents.Count

    let handleEngineQuery (reqHandle: int) : int64 =
        match bufferTryGetBytes state.Buffers reqHandle with
        | None ->
            state.Log ("[VM-PROBE] browser_engine_query missing handle=" + intToDec reqHandle)
            int64 (bufferAlloc state.Buffers (makeErrorQueryReply "missing request"))
        | Some payload ->
            if payload.Length = 0 then
                int64 (bufferAlloc state.Buffers (makeErrorQueryReply "empty request"))
            else
                let tag = int payload.[0]
                let hostHandled =
                    match engineQuery with
                    | Some fn ->
                        let t0 = state.NowMs ()
                        let res = fn payload
                        let dt = state.NowMs () - t0
                        if dt > 0L then timerHints.PausedMs <- timerHints.PausedMs + dt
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
                        | 21 | 19 | 20 when fontQuery.IsSome ->
                            let (replyBytes, extraChunk) = fontQuery.Value payload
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
                                    let c = readI32Le payload 1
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
                        | 30 -> // batched pollImage: all pending
                            let count =
                                if payload.Length >= 5 then
                                    let c = readI32Le payload 1
                                    if c < 0 then 0 elif c > 64 then 64 else c
                                else 0
                            let out = Array.zeroCreate<byte> (5 + count)
                            out.[0] <- 30uy
                            writeI32Le out 1 count
                            for i = 0 to count - 1 do out.[5 + i] <- 12uy
                            out
                        | 31 -> // batched fontFace: all pending
                            let count =
                                if payload.Length >= 5 then
                                    let c = readI32Le payload 1
                                    if c < 0 then 0 elif c > 64 then 64 else c
                                else 0
                            let out = Array.zeroCreate<byte> (5 + count)
                            out.[0] <- 31uy
                            writeI32Le out 1 count
                            for i = 0 to count - 1 do out.[5 + i] <- 12uy
                            out
                        | 10 -> [| 11uy; 1uy; 0uy; 0uy; 0uy |] // mediaResource id=1
                        | 205 -> // CookieQuery: read=empty string (tag 1 + len 0), write=ack (tag 9)
                            if payload.Length >= 2 && payload.[1] = 0uy then
                                [| 1uy; 0uy; 0uy; 0uy; 0uy |]
                            else
                                [| 9uy |]
                        | 204 -> // RandomBytesQuery
                            let count =
                                if payload.Length >= 5 then
                                    let c = readI32Le payload 1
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

    let handleEngineTypeError (stackPtr: int64) (isNullVal: int64) : int64 =
        typeErrorCount <- typeErrorCount + 1
        if typeErrorCount <= 8 then
            let retAddr = readGuestU64 state 0x500100000000L
            let ftIdx = readGuestU64 state 0x500100000008L
            let stkCaller = readGuestU64 state (stackPtr + 24L)
            state.Log (
                "[VM-PROBE] TYPE_ERROR #" + intToDec typeErrorCount +
                " ret=0x" + u64ToHex retAddr +
                " stk=0x" + u64ToHex stkCaller +
                " ft=" + int64ToDec ftIdx +
                " isNull=" + (if isNullVal <> 0L then "1" else "0"))
        let slotOff = if isNullVal <> 0L then 232L else 240L
        readGuestU64 state (0x500000000000L + slotOff)

    state.CustomSlot <-
        Some (fun norm rdi rsi rdx ->
                match norm with
                | "browser_engine_query" -> Some (handleEngineQuery (int rdi))
                | "browser_buffer_from_string" -> Some (bufferFromGuestString state rdi)
                | "browser_buffer_length" -> Some (int64 (bufferLength state.Buffers (int rdi)))
                | "browser_buffer_u8" -> Some (int64 (bufferU8 state.Buffers (int rdi) (int rsi)))
                | "browser_buffer_copy_bytes" ->
                    let chain = int rdi
                    let blockVa = rsi
                    let offset = int rdx
                    match bufferTryGetBytes state.Buffers chain, tryReadBytesBlockLength state blockVa maxInputLen with
                    | Some bytes, Some blockLen when offset >= 0 && blockLen > 0 && offset < bytes.Length ->
                        let avail = bytes.Length - offset
                        let n = if blockLen < avail then blockLen else avail
                        if state.WriteGuest (blockVa + int64 bytesBlockHeaderSize) bytes offset n then
                            Some (int64 n)
                        else
                            state.Log ("[VM-PROBE] browser_buffer_copy_bytes writeGuest failed va=0x" + u64ToHex blockVa + " n=" + intToDec n)
                            Some 0L
                    | _ -> Some 0L
                | "browser_buffer_copy_utf16" ->
                    let chain = int rdi
                    let blockVa = rsi
                    let offset = int rdx
                    if blockVa = 0L then Some 0L
                    else
                        let hdr = Array.zeroCreate<byte> stringHeaderSize
                        if not (state.ReadGuest blockVa hdr 0 stringHeaderSize) then Some 0L
                        elif int hdr.[0] <> heapTagString then Some 0L
                        else
                            let units = int (readU32Le hdr 0 >>> 8)
                            if units <= 0 || units > maxInputLen / 2 then Some 0L
                            else
                                let byteLen = units * 2
                                let dst = Array.zeroCreate<byte> byteLen
                                let copied =
                                    match bufferTryGetBytes state.Buffers chain with
                                    | Some bytes when offset >= 0 && offset < bytes.Length ->
                                        let avail = (bytes.Length - offset) &&& ~~~1
                                        let n = if byteLen < avail then byteLen else avail
                                        if n > 0 then Array.blit bytes offset dst 0 n
                                        n
                                    | _ -> 0
                                if state.WriteGuest (blockVa + int64 stringHeaderSize) dst 0 byteLen then
                                    Some (int64 copied)
                                else
                                    state.Log ("[VM-PROBE] browser_buffer_copy_utf16 writeGuest failed va=0x" + u64ToHex blockVa + " n=" + intToDec byteLen)
                                    Some 0L
                | "browser_buffer_retain" -> Some (int64 (bufferRetain state.Buffers (int rdi)))
                | "browser_buffer_slice" -> Some (int64 (bufferSlice state.Buffers (int rdi) (int rsi) (int rdx)))
                | "browser_buffer_append" -> Some (int64 (bufferAppend state.Buffers (int rdi) (int rsi)))
                | "browser_buffer_release" -> Some (int64 (bufferRelease state.Buffers (int rdi)))
                | "browser_buffer_builder_begin" -> Some (int64 (builderBegin state.Builders))
                | "browser_buffer_builder_code_unit" -> Some (int64 (builderCodeUnit state.Builders (int rdi) (int rsi)))
                | "browser_buffer_builder_byte" -> Some (int64 (builderByte state.Builders (int rdi) (int rsi)))
                | "browser_buffer_builder_bytes" ->
                    let builderId = int rdi
                    let blockVa = rsi
                    let count = int rdx
                    match tryReadBytesBlockLength state blockVa maxBuilderBytes with
                    | Some blockLen ->
                        if count < 0 || count > blockLen then
                            Some (int64 (builderAppendRawBytes state.Builders builderId [||] (maxBuilderBytes + 1)))
                        elif count = 0 then
                            Some (int64 (builderAppendRawBytes state.Builders builderId [||] 0))
                        else
                            let tmp = Array.zeroCreate<byte> count
                            if not (state.ReadGuest (blockVa + int64 bytesBlockHeaderSize) tmp 0 count) then
                                state.Log ("[VM-PROBE] browser_buffer_builder_bytes readGuest failed va=0x" + u64ToHex blockVa + " count=" + intToDec count)
                                Some 0L
                            else
                                Some (int64 (builderAppendRawBytes state.Builders builderId tmp count))
                    | None -> Some 0L
                | "browser_buffer_builder_commit" -> Some (int64 (builderCommit state.Builders state.Buffers (int rdi)))
                | "browser_buffer_builder_abort" -> Some (int64 (builderAbort state.Builders (int rdi)))
                | "browser_host_now_ms"
                | "runtime_host_now_ms"
                | "runtime_host_date_now_ms" -> Some (hostNowMs state timerHints)
                | "browser_host_timer_publish_hints" ->
                    timerHints.Count <- int rdi
                    timerHints.MinDeadlineMs <- rsi
                    timerHints.MinBrowserTaskMs <- rdx
                    Some 1L
                | "browser_host_timer_callback_enter"
                | "browser_host_timer_callback_leave" -> Some 1L
                | "browser_fetch_message_chain" ->
                    let fetchId = int rdi
                    let chainId = int rsi
                    let msgOpt = if chainId > 0 then bufferTryGetBytes state.Buffers chainId else None
                    if chainId > 0 then bufferRelease state.Buffers chainId |> ignore
                    if fetchId <= 0 then
                        Some 0L
                    else
                        match msgOpt with
                        | None -> Some 0L
                        | Some msgBytes ->
                            let msgText = Platform.RjsAbi.utf8Decode msgBytes 0 msgBytes.Length
                            match parseAbstractHttpRequest msgText with
                            | None ->
                                enqueueEvent fetchResponseEventType (encodeFetchResponsePayload fetchId 0 0 "" "invalid fetch request") 0
                                Some 1L
                            | Some (methodName, url, reqBodyChain) ->
                                if reqBodyChain > 0 then bufferRelease state.Buffers reqBodyChain |> ignore
                                match fetchAsync with
                                | None ->
                                    enqueueEvent fetchResponseEventType (encodeFetchResponsePayload fetchId 0 0 "" "offline") 0
                                | Some doFetch ->
                                    let t0 = state.NowMs ()
                                    let res = doFetch methodName url
                                    let dt = state.NowMs () - t0
                                    if dt > 0L then timerHints.PausedMs <- timerHints.PausedMs + dt
                                    match res with
                                    | Error e ->
                                        enqueueEvent fetchResponseEventType (encodeFetchResponsePayload fetchId 0 0 "" e) 0
                                    | Ok (status, contentType, body) ->
                                        let jsChain, hostChain =
                                            if body.Length > 0 then
                                                let ch = bufferAlloc state.Buffers body
                                                if ch > 0 && bufferRetain state.Buffers ch > 0 then ch, ch
                                                elif ch > 0 then
                                                    bufferRelease state.Buffers ch |> ignore
                                                    0, 0
                                                else 0, 0
                                            else 0, 0
                                        enqueueEvent fetchResponseEventType (encodeFetchResponsePayload fetchId status jsChain contentType "") hostChain
                                Some 1L
                | "browser_fetch_body_retain" ->
                    let ch = int rdi
                    if ch > 0 && bufferRetain state.Buffers ch > 0 then Some rdi else Some 0L
                | "browser_fetch_body_release" ->
                    Some (int64 (bufferRelease state.Buffers (int rdi)))
                | "browser_host_async_ready"
                | "browser_vm_sweep_async" ->
                    Some (if pendingEvents.Count > 0 then 1L else 0L)
                | "browser_vm_next_event" ->
                    if pendingEvents.Count > 0 then
                        let ev = pendingEvents.[0]
                        pendingEvents.RemoveAt 0
                        timerHints.PendingAsyncCount <- pendingEvents.Count
                        currentEventType <- ev.EventType
                        currentPayload <- ev.Payload
                        currentHostBodyChain <- ev.HostBodyChain
                        Some (int64 currentEventType)
                    else
                        clearCurrentEvent ()
                        Some 0L
                | "browser_vm_finish_event" ->
                    if currentHostBodyChain > 0 then
                        bufferRelease state.Buffers currentHostBodyChain |> ignore
                    clearCurrentEvent ()
                    Some 1L
                | "browser_event_current_type" -> Some (int64 currentEventType)
                | "browser_event_i32" ->
                    let off = int rdi
                    if off >= 0 && off + 4 <= currentPayload.Length then Some (int64 (readI32Le currentPayload off))
                    else Some 0L
                | "browser_event_u16" ->
                    let off = int rdi
                    if off >= 0 && off + 2 <= currentPayload.Length then
                        let v = (int currentPayload.[off] &&& 0xFF) ||| ((int currentPayload.[off + 1] &&& 0xFF) <<< 8)
                        Some (int64 v)
                    else Some 0L
                | "browser_event_u8" ->
                    let off = int rdi
                    if off >= 0 && off < currentPayload.Length then Some (int64 (int currentPayload.[off] &&& 0xFF))
                    else Some 0L
                | "error:engine_type_error" -> Some (handleEngineTypeError rdi rsi)
                | "browser_compile_page_script"
                | "browser_compile_classic_script" ->
                    let handle = int rdi
                    let srcOpt = if handle > 0 then bufferTryGetBytes state.Buffers handle else None
                    if handle > 0 then bufferRelease state.Buffers handle |> ignore
                    match compileScript, srcOpt with
                    | Some compileFn, Some srcBytes when srcBytes.Length > 0 ->
                        let kind = if norm = "browser_compile_page_script" then 1 else 0
                        match compileFn kind srcBytes with
                        | Ok entryVa -> Some entryVa
                        | Error msg ->
                            state.Log ("[RJS1] compile error: " + msg)
                            Some 0L
                    | _ -> Some 0L
                | "browser_execute_module_script_resolve"
                | "browser_execute_dynamic_module_script_resolve" ->
                    let handle = int rdi
                    let srcOpt = if handle > 0 then bufferTryGetBytes state.Buffers handle else None
                    if handle > 0 then bufferRelease state.Buffers handle |> ignore
                    match moduleResolver, srcOpt with
                    | Some resolver, Some bytes when bytes.Length > 0 ->
                        let text = Platform.RjsAbi.utf8Decode bytes 0 bytes.Length
                        let tokOpt =
                            if norm = "browser_execute_module_script_resolve" then
                                Platform.VmDocumentSession.resolveStaticModule resolver text
                            else
                                Platform.VmDocumentSession.resolveDynamicModule resolver text
                        match tokOpt with
                        | Some tok -> Some (int64 (tok + 1))
                        | None -> Some 0L
                    | _ -> Some 0L
                | "browser_execute_module_script_compile"
                | "browser_execute_dynamic_module_script_compile" ->
                    match moduleResolver with
                    | Some resolver -> Some (Platform.VmDocumentSession.compilePreparedModule resolver (int rdi))
                    | None -> Some 0L
                | "browser_take_resolved_modules" ->
                    match moduleResolver with
                    | Some resolver ->
                        let bytes = Platform.VmDocumentSession.takeResolvedModulesBytes resolver
                        if bytes.Length > 0 then Some (int64 (bufferAlloc state.Buffers bytes))
                        else Some 0L
                    | None -> Some 0L
                | "num_format_host" ->
                    let text = formatNumberHost rdi rsi rdx
                    if text.Length = 0 then Some 0L
                    else
                        let out = Array.zeroCreate<byte> (text.Length * 2)
                        for i = 0 to text.Length - 1 do
                            let cu = int text.[i]
                            out.[i * 2] <- byte (cu &&& 0xFF)
                            out.[i * 2 + 1] <- byte ((cu >>> 8) &&& 0xFF)
                        if state.WriteGuest numFormatTextVa out 0 out.Length then
                            Some (int64 text.Length)
                        else
                            state.Log "[VM-PROBE] num_format_host writeGuest failed"
                            Some 0L
                | "runtime_host_locale_tag_valid" ->
                    if rdi = 0L then Some 0L
                    else
                        let hdr = Array.zeroCreate<byte> 4
                        if state.ReadGuest rdi hdr 0 4 && readI32Le hdr 0 > 0 then Some 1L else Some 0L
                | "runtime_host_locale_upper" -> Some (localeCaseMapGuest state true rdi rdx)
                | "runtime_host_locale_lower" -> Some (localeCaseMapGuest state false rdi rdx)
                | "browser_webgl_create" -> Some (int64 (gpu.WebGlCreate (int rdi) (int rsi)))
                | "browser_webgl_stage" ->
                    let bs = readBytesFromArg gpuCtx rsi (int rdx)
                    Some (int64 (gpu.WebGlStage (int rdi) bs))
                | "browser_webgl_call" -> Some (gpu.WebGlCall (int rdi) (int rsi) rdx gpuCtx)
                | "browser_webgpu_stage" ->
                    let bs = readBytesFromArg gpuCtx rsi (int rdx)
                    Some (int64 (gpu.WebGpuStage (int rdi) bs))
                | "browser_webgpu_call" -> Some (gpu.WebGpuCall (int rdi) rsi rdx gpuCtx)
                | "browser_webaudio_call" ->
                    let req = readBytesFromArg gpuCtx rsi (int rdx)
                    let rep = gpu.AudioOp (int rdi) req
                    if rep.Length > 0 then Some (int64 (bufferAlloc state.Buffers rep))
                    else Some 0L
                | "browser_begin_page_script_execution"
                | "browser_end_page_script_execution"
                | "browser_begin_classic_script_execution"
                | "browser_end_classic_script_execution"
                | "browser_execute_module_script_begin"
                | "browser_execute_module_script_end"
                | "browser_execute_dynamic_module_script_begin"
                | "browser_execute_dynamic_module_script_end"
                | "browser_host_timer_callback_debug_enabled"
                | "browser_host_wait_ms"
                | "browser_vm_yield_active"
                | "browser_vm_has_navigation"
                | "script_source_url"
                | "error_capture_stack"
                | "engine_error_frames"
                | "error:engine_error_frames" -> Some 0L
                | _ -> None)

let attachWithGpu
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    (timerHints: TimerHintState)
    (fetchAsync: (string -> string -> Result<int * string * byte[], string>) option)
    (gpuBackend: GpuHostBackend option)
    : unit =
    attachWithGpuAndPresent state fontQuery engineQuery compileScript moduleResolver timerHints fetchAsync gpuBackend None

let attachFull
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    (timerHints: TimerHintState)
    (fetchAsync: (string -> string -> Result<int * string * byte[], string>) option)
    : unit =
    attachWithGpu state fontQuery engineQuery compileScript moduleResolver timerHints fetchAsync None

let attach
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    : unit =
    attachFull state fontQuery engineQuery compileScript moduleResolver (createTimerHintState ()) None

#if !HOST_TEST
let runProbe (gate: Ring3Gate) : unit =
    VmProbe.runWithSetup gate (fun sess -> attach sess.State None None None None)
#endif
