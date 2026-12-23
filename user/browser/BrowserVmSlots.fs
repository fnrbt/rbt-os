module BrowserVmSlots

// ============================================================================
// Browser Document VM host slot implementation (BLV4SNAP protocol).
//
// Keeps all browser-specific import slots (`browser_engine_query`,
// `browser_buffer_*`, `browser_host_*`, `browser_vm_*`, `browser_compile_*`,
// `error:engine_type_error`, `libm:*`) and JS-VM heap header/VA constants
// strictly inside user/browser/.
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

let private mathPow (x: float) (y: float) : float =
    if System.Double.IsNaN y then System.Double.NaN
    elif y = 0.0 then 1.0
    elif System.Double.IsNaN x then System.Double.NaN
    elif System.Double.IsInfinity y then
        let ax = abs x
        if ax = 1.0 then System.Double.NaN
        elif (ax > 1.0 && y > 0.0) || (ax < 1.0 && y < 0.0) then System.Double.PositiveInfinity
        else 0.0
    elif x > 0.0 then
        if y = 1.0 then x
        elif y = 2.0 then x * x
        elif y = 0.5 then sqrt x
        else Rbt.Stdlib.Trig.pow x y
    elif x = 0.0 then
        if y < 0.0 then System.Double.PositiveInfinity else 0.0
    else
        // x < 0.0: defined for finite integer exponents per IEEE-754 / ECMA-262
        let ay = abs y
        let isInt = ay >= 4503599627370496.0 || float (int64 y) = y
        if not isInt then System.Double.NaN
        else
            let isOdd = ay < 4503599627370496.0 && (int64 y &&& 1L) <> 0L
            let mag =
                if y = 1.0 then -x
                elif y = 2.0 then x * x
                else Rbt.Stdlib.Trig.pow (-x) y
            if isOdd then -mag else mag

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
    | "pow" -> boxF (mathPow x y)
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

let attachFull
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    (timerHints: TimerHintState)
    (fetchAsync: (string -> string -> Result<int * string * byte[], string>) option)
    : unit =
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
            if strStartsWith norm "libm:" then
                let fnName = norm.Substring(5)
                dispatchLibm fnName rdi rsi
            else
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
