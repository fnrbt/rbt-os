module UnixDbusWire

// ============================================================================
// Pure-F# Freestanding D-Bus Wire Protocol & SASL EXTERNAL Codec
// (user/environments/unix/UnixDbusWire.fs).
//
// Wire-compatible with Rbt.Dbus.Types / Rbt.Dbus.Wire and standard D-Bus v1:
//   - Alignment-aware LE/BE unmarshalling and LE marshalling (all alignment
//     computed relative to byte 0 of the D-Bus message).
//   - Full `h` (UNIX_FD) + header field 9 (UNIX_FDS) support for SCM_RIGHTS
//     fd passing (e.g. Powerbox-scoped file handles).
//   - Standard D-Bus SASL EXTERNAL + NEGOTIATE_UNIX_FD + BEGIN handshake
//     state machine so native libdbus / GDBus / ELF clients connect seamlessly.
//   - Zero BCL dependencies (no System.Buffers.Binary, no System.Text.Encoding,
//     no Dictionary, no exceptions on hostile input): compiles identically under
//     both `rbtc --kernel --define RBT` and `dotnet fsi --define:HOST_TEST`.
//   - Zero global mutable state, zero [<NoAlloc>], zero manual free/bail paths.
// ============================================================================

[<Literal>]
let MSG_TYPE_INVALID = 0uy
[<Literal>]
let MSG_TYPE_METHOD_CALL = 1uy
[<Literal>]
let MSG_TYPE_METHOD_RETURN = 2uy
[<Literal>]
let MSG_TYPE_ERROR = 3uy
[<Literal>]
let MSG_TYPE_SIGNAL = 4uy

[<Literal>]
let FLAG_NONE = 0uy
[<Literal>]
let FLAG_NO_REPLY_EXPECTED = 1uy
[<Literal>]
let FLAG_NO_AUTO_START = 2uy

[<Literal>]
let FIELD_PATH = 1uy
[<Literal>]
let FIELD_INTERFACE = 2uy
[<Literal>]
let FIELD_MEMBER = 3uy
[<Literal>]
let FIELD_ERROR_NAME = 4uy
[<Literal>]
let FIELD_REPLY_SERIAL = 5uy
[<Literal>]
let FIELD_DESTINATION = 6uy
[<Literal>]
let FIELD_SENDER = 7uy
[<Literal>]
let FIELD_SIGNATURE = 8uy
[<Literal>]
let FIELD_UNIX_FDS = 9uy

[<Literal>]
let MAX_DBUS_MESSAGE_BYTES = 262144

[<Literal>]
let MAX_DBUS_DEPTH = 16

type DVal =
    | DByte of byte
    | DBool of bool
    | DI16 of int16
    | DU16 of uint16
    | DI32 of int32
    | DU32 of uint32
    | DI64 of int64
    | DU64 of uint64
    | DDoubleBits of uint64
    | DStr of string
    | DPath of string
    | DSig of string
    | DFd of uint32
    | DArray of elemSig: string * items: DVal list
    | DStruct of DVal list
    | DDictEntry of DVal * DVal
    | DVariant of signature: string * value: DVal

type DbusMessage = {
    Type: byte
    Flags: byte
    Serial: uint32
    Path: string option
    Interface: string option
    Member: string option
    ErrorName: string option
    ReplySerial: uint32 option
    Destination: string option
    Sender: string option
    Signature: string
    UnixFds: int
    Body: DVal list
}

// ============================================================================
// Pure UTF-8 / ASCII & IEEE-754 Helpers (Freestanding, zero BCL deps)
// ============================================================================

let utf8Encode (s: string) : byte[] =
    let out = ResizeArray<byte>(s.Length)
    let mutable i = 0
    while i < s.Length do
        let c = int s.[i]
        if c < 0x80 then
            out.Add (byte c)
        elif c < 0x800 then
            out.Add (byte (0xC0 ||| (c >>> 6)))
            out.Add (byte (0x80 ||| (c &&& 0x3F)))
        else
            out.Add (byte (0xE0 ||| (c >>> 12)))
            out.Add (byte (0x80 ||| ((c >>> 6) &&& 0x3F)))
            out.Add (byte (0x80 ||| (c &&& 0x3F)))
        i <- i + 1
    let arr = Array.zeroCreate<byte> out.Count
    let mutable j = 0
    while j < out.Count do
        arr.[j] <- out.[j]
        j <- j + 1
    arr

let utf8Decode (data: byte[]) (start: int) (len: int) : string =
    if len <= 0 then ""
    else
        let chars = ResizeArray<char>(len)
        let mutable i = start
        let stop = start + len
        while i < stop do
            let b0 = int data.[i] &&& 0xFF
            if b0 < 0x80 then
                chars.Add (char b0)
                i <- i + 1
            elif (b0 &&& 0xE0) = 0xC0 && i + 1 < stop then
                let b1 = int data.[i + 1] &&& 0x3F
                chars.Add (char (((b0 &&& 0x1F) <<< 6) ||| b1))
                i <- i + 2
            elif (b0 &&& 0xF0) = 0xE0 && i + 2 < stop then
                let b1 = int data.[i + 1] &&& 0x3F
                let b2 = int data.[i + 2] &&& 0x3F
                chars.Add (char (((b0 &&& 0x0F) <<< 12) ||| (b1 <<< 6) ||| b2))
                i <- i + 3
            else
                chars.Add '?'
                i <- i + 1
        let arr = Array.zeroCreate<char> chars.Count
        let mutable j = 0
        while j < chars.Count do
            arr.[j] <- chars.[j]
            j <- j + 1
        System.String(arr)

/// Common exact IEEE-754 double bit patterns for Freedesktop accent colors & UI metrics.
let IEEE754_ZERO = 0x0000000000000000UL
let IEEE754_ONE = 0x3FF0000000000000UL
let IEEE754_HALF = 0x3FE0000000000000UL

/// Encode an integer fraction (num / 255.0) as exact IEEE-754 binary64 bits
/// without relying on System.BitConverter (freestanding rbtc --kernel clean).
let ieee754OfByteRatio (channelByte: int) : uint64 =
    if channelByte <= 0 then IEEE754_ZERO
    elif channelByte >= 255 then IEEE754_ONE
    else
        // Compute binary64 for channelByte / 255.0 using pure integer long division.
        // Value is strictly in (0, 1). Find highest 1-bit at position -k (k >= 1).
        let mutable rem = uint64 channelByte
        let den = 255UL
        let mutable expShift = 0
        while rem < den do
            rem <- rem <<< 1
            expShift <- expShift + 1
        // Now rem / den is in [1.0, 2.0), exponent = 1023 - expShift.
        rem <- rem - den
        let mutable mant = 0UL
        let mutable bit = 51
        while bit >= 0 do
            rem <- rem <<< 1
            if rem >= den then
                rem <- rem - den
                mant <- mant ||| (1UL <<< bit)
            bit <- bit - 1
        // Round to nearest even on bit -1.
        rem <- rem <<< 1
        if rem > den || (rem = den && (mant &&& 1UL) = 1UL) then
            mant <- mant + 1UL
        let exp = uint64 (1023 - expShift)
        (exp <<< 52) ||| (mant &&& 0x000FFFFFFFFFFFFFUL)

// ============================================================================
// Type Signature & Alignment Helpers
// ============================================================================

let alignOf (c: char) : int =
    match c with
    | 'y' | 'g' | 'v' -> 1
    | 'n' | 'q' -> 2
    | 'b' | 'i' | 'u' | 's' | 'o' | 'a' | 'h' -> 4
    | 'x' | 't' | 'd' | '(' | '{' -> 8
    | _ -> 1

let rec sigOf (v: DVal) : string =
    match v with
    | DByte _ -> "y"
    | DBool _ -> "b"
    | DI16 _ -> "n"
    | DU16 _ -> "q"
    | DI32 _ -> "i"
    | DU32 _ -> "u"
    | DI64 _ -> "x"
    | DU64 _ -> "t"
    | DDoubleBits _ -> "d"
    | DStr _ -> "s"
    | DPath _ -> "o"
    | DSig _ -> "g"
    | DFd _ -> "h"
    | DVariant _ -> "v"
    | DArray (es, _) -> "a" + es
    | DDictEntry (k, vv) -> "{" + sigOf k + sigOf vv + "}"
    | DStruct xs ->
        let mutable acc = "("
        for x in xs do
            acc <- acc + sigOf x
        acc + ")"

let bodySig (args: DVal list) : string =
    let mutable acc = ""
    for a in args do
        acc <- acc + sigOf a
    acc

let tryCompleteType (sg: string) (i: int) : Result<string, string> =
    if i < 0 || i >= sg.Length then Result.Error "dbus_sig_oob"
    else
        let mutable j = i
        while j < sg.Length && sg.[j] = 'a' do
            j <- j + 1
        if j >= sg.Length then Result.Error "dbus_sig_truncated_array"
        else
            let ch = sg.[j]
            if ch = '(' || ch = '{' then
                let mutable depth = 1
                let mutable k = j + 1
                while k < sg.Length && depth > 0 do
                    let c = sg.[k]
                    if c = '(' || c = '{' then depth <- depth + 1
                    elif c = ')' || c = '}' then depth <- depth - 1
                    k <- k + 1
                if depth <> 0 then Result.Error "dbus_sig_unbalanced"
                else Result.Ok (sg.Substring(i, k - i))
            else
                Result.Ok (sg.Substring(i, j - i + 1))

let variant (v: DVal) : DVal =
    DVariant (sigOf v, v)

let dictSV (entries: (string * DVal) list) : DVal =
    let mutable items = []
    let arr = Array.ofList entries
    let mutable i = arr.Length - 1
    while i >= 0 do
        let (k, v) = arr.[i]
        items <- DDictEntry (DStr k, v) :: items
        i <- i - 1
    DArray ("{sv}", items)

let dictSS (entries: (string * string) list) : DVal =
    let mutable items = []
    let arr = Array.ofList entries
    let mutable i = arr.Length - 1
    while i >= 0 do
        let (k, v) = arr.[i]
        items <- DDictEntry (DStr k, DStr v) :: items
        i <- i - 1
    DArray ("{ss}", items)

// ============================================================================
// Pure-F# Wire Writer (Little-Endian)
// ============================================================================

type private WireWriter = {
    Buf: ResizeArray<byte>
}

let private newWriter () : WireWriter =
    { Buf = ResizeArray<byte>(128) }

let private wByte (w: WireWriter) (b: byte) : unit =
    w.Buf.Add b

let private wPad (w: WireWriter) (align: int) : unit =
    while (w.Buf.Count % align) <> 0 do
        w.Buf.Add 0uy

let private wU16 (w: WireWriter) (v: uint16) : unit =
    wPad w 2
    w.Buf.Add (byte (v &&& 0xFFus))
    w.Buf.Add (byte ((v >>> 8) &&& 0xFFus))

let private wU32 (w: WireWriter) (v: uint32) : unit =
    wPad w 4
    w.Buf.Add (byte (v &&& 0xFFu))
    w.Buf.Add (byte ((v >>> 8) &&& 0xFFu))
    w.Buf.Add (byte ((v >>> 16) &&& 0xFFu))
    w.Buf.Add (byte ((v >>> 24) &&& 0xFFu))

let private wU64 (w: WireWriter) (v: uint64) : unit =
    wPad w 8
    w.Buf.Add (byte (v &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 8) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 16) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 24) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 32) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 40) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 48) &&& 0xFFUL))
    w.Buf.Add (byte ((v >>> 56) &&& 0xFFUL))

let private wPatchU32 (w: WireWriter) (pos: int) (v: uint32) : unit =
    w.Buf.[pos] <- byte (v &&& 0xFFu)
    w.Buf.[pos + 1] <- byte ((v >>> 8) &&& 0xFFu)
    w.Buf.[pos + 2] <- byte ((v >>> 16) &&& 0xFFu)
    w.Buf.[pos + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wBytes (w: WireWriter) (bs: byte[]) : unit =
    let mutable i = 0
    while i < bs.Length do
        w.Buf.Add bs.[i]
        i <- i + 1

let private wStr (w: WireWriter) (s: string) : unit =
    let bs = utf8Encode s
    wU32 w (uint32 bs.Length)
    wBytes w bs
    wByte w 0uy

let private wSigStr (w: WireWriter) (s: string) : unit =
    let bs = utf8Encode s
    wByte w (byte (bs.Length &&& 0xFF))
    wBytes w bs
    wByte w 0uy

let private wToArray (w: WireWriter) : byte[] =
    let out = Array.zeroCreate<byte> w.Buf.Count
    let mutable i = 0
    while i < w.Buf.Count do
        out.[i] <- w.Buf.[i]
        i <- i + 1
    out

let rec private writeVal (w: WireWriter) (v: DVal) : unit =
    match v with
    | DByte b -> wByte w b
    | DBool b -> wU32 w (if b then 1u else 0u)
    | DI16 x -> wU16 w (uint16 x)
    | DU16 x -> wU16 w x
    | DI32 x -> wU32 w (uint32 x)
    | DU32 x -> wU32 w x
    | DI64 x -> wU64 w (uint64 x)
    | DU64 x -> wU64 w x
    | DDoubleBits bits -> wU64 w bits
    | DStr s -> wStr w s
    | DPath s -> wStr w s
    | DSig s -> wSigStr w s
    | DFd fdIdx -> wU32 w fdIdx
    | DVariant (sg, inner) ->
        wSigStr w sg
        writeVal w inner
    | DStruct xs ->
        wPad w 8
        for x in xs do writeVal w x
    | DDictEntry (k, vv) ->
        wPad w 8
        writeVal w k
        writeVal w vv
    | DArray (elemSig, items) ->
        wPad w 4
        let lenPos = w.Buf.Count
        wU32 w 0u
        if elemSig.Length > 0 then
            wPad w (alignOf elemSig.[0])
        let startPos = w.Buf.Count
        for it in items do writeVal w it
        wPatchU32 w lenPos (uint32 (w.Buf.Count - startPos))

let rec private countFdRefsInVal (v: DVal) : int =
    match v with
    | DFd _ -> 1
    | DVariant (_, inner) -> countFdRefsInVal inner
    | DDictEntry (k, vv) -> countFdRefsInVal k + countFdRefsInVal vv
    | DStruct xs ->
        let mutable n = 0
        for x in xs do n <- n + countFdRefsInVal x
        n
    | DArray (_, xs) ->
        let mutable n = 0
        for x in xs do n <- n + countFdRefsInVal x
        n
    | _ -> 0

let private countFdRefs (args: DVal list) : int =
    let mutable n = 0
    for a in args do n <- n + countFdRefsInVal a
    n

let private makeField (code: byte) (v: DVal) : DVal =
    DStruct [ DByte code; DVariant (sigOf v, v) ]

let private encodeMessage
    (msgType: byte)
    (flags: byte)
    (serial: uint32)
    (fields: DVal list)
    (args: DVal list)
    : byte[] =
    let bw = newWriter ()
    for a in args do writeVal bw a
    let body = wToArray bw
    let w = newWriter ()
    wByte w (byte 'l')
    wByte w msgType
    wByte w flags
    wByte w 1uy
    wU32 w (uint32 body.Length)
    wU32 w serial
    writeVal w (DArray ("(yv)", fields))
    wPad w 8
    wBytes w body
    wToArray w

let encodeMethodCall
    (serial: uint32)
    (dest: string)
    (path: string)
    (iface: string)
    (mem: string)
    (flags: byte)
    (args: DVal list)
    : byte[] =
    let sg = bodySig args
    let fds = countFdRefs args
    let fields = ResizeArray<DVal>()
    fields.Add (makeField FIELD_PATH (DPath path))
    if iface.Length > 0 then fields.Add (makeField FIELD_INTERFACE (DStr iface))
    fields.Add (makeField FIELD_MEMBER (DStr mem))
    if dest.Length > 0 then fields.Add (makeField FIELD_DESTINATION (DStr dest))
    if sg.Length > 0 then fields.Add (makeField FIELD_SIGNATURE (DSig sg))
    if fds > 0 then fields.Add (makeField FIELD_UNIX_FDS (DU32 (uint32 fds)))
    let mutable fieldList = []
    let mutable i = fields.Count - 1
    while i >= 0 do
        fieldList <- fields.[i] :: fieldList
        i <- i - 1
    encodeMessage MSG_TYPE_METHOD_CALL flags serial fieldList args

let encodeMethodReturn
    (serial: uint32)
    (replySerial: uint32)
    (dest: string)
    (args: DVal list)
    : byte[] =
    let sg = bodySig args
    let fds = countFdRefs args
    let fields = ResizeArray<DVal>()
    fields.Add (makeField FIELD_REPLY_SERIAL (DU32 replySerial))
    if dest.Length > 0 then fields.Add (makeField FIELD_DESTINATION (DStr dest))
    if sg.Length > 0 then fields.Add (makeField FIELD_SIGNATURE (DSig sg))
    if fds > 0 then fields.Add (makeField FIELD_UNIX_FDS (DU32 (uint32 fds)))
    let mutable fieldList = []
    let mutable i = fields.Count - 1
    while i >= 0 do
        fieldList <- fields.[i] :: fieldList
        i <- i - 1
    encodeMessage MSG_TYPE_METHOD_RETURN FLAG_NONE serial fieldList args

let encodeError
    (serial: uint32)
    (replySerial: uint32)
    (dest: string)
    (errorName: string)
    (message: string)
    : byte[] =
    let fields = ResizeArray<DVal>()
    fields.Add (makeField FIELD_REPLY_SERIAL (DU32 replySerial))
    if dest.Length > 0 then fields.Add (makeField FIELD_DESTINATION (DStr dest))
    fields.Add (makeField FIELD_ERROR_NAME (DStr errorName))
    fields.Add (makeField FIELD_SIGNATURE (DSig "s"))
    let mutable fieldList = []
    let mutable i = fields.Count - 1
    while i >= 0 do
        fieldList <- fields.[i] :: fieldList
        i <- i - 1
    encodeMessage MSG_TYPE_ERROR FLAG_NONE serial fieldList [ DStr message ]

let encodeSignal
    (serial: uint32)
    (path: string)
    (iface: string)
    (mem: string)
    (args: DVal list)
    : byte[] =
    let sg = bodySig args
    let fds = countFdRefs args
    let fields = ResizeArray<DVal>()
    fields.Add (makeField FIELD_PATH (DPath path))
    fields.Add (makeField FIELD_INTERFACE (DStr iface))
    fields.Add (makeField FIELD_MEMBER (DStr mem))
    if sg.Length > 0 then fields.Add (makeField FIELD_SIGNATURE (DSig sg))
    if fds > 0 then fields.Add (makeField FIELD_UNIX_FDS (DU32 (uint32 fds)))
    let mutable fieldList = []
    let mutable i = fields.Count - 1
    while i >= 0 do
        fieldList <- fields.[i] :: fieldList
        i <- i - 1
    encodeMessage MSG_TYPE_SIGNAL FLAG_NONE serial fieldList args

// ============================================================================
// Pure-F# Wire Reader (LE/BE, bounds-checked, zero exceptions)
// ============================================================================

type private WireReader = {
    Data: byte[]
    Limit: int
    LittleEndian: bool
    mutable Pos: int
}

let private rAlign (r: WireReader) (a: int) : Result<unit, string> =
    let rem = r.Pos % a
    if rem <> 0 then
        let next = r.Pos + (a - rem)
        if next > r.Limit then Result.Error "dbus_align_oob"
        else
            r.Pos <- next
            Result.Ok ()
    else Result.Ok ()

let private rByte (r: WireReader) : Result<byte, string> =
    if r.Pos >= r.Limit then Result.Error "dbus_eof_byte"
    else
        let b = r.Data.[r.Pos]
        r.Pos <- r.Pos + 1
        Result.Ok b

let private rU16 (r: WireReader) : Result<uint16, string> =
    match rAlign r 2 with
    | Result.Error e -> Result.Error e
    | Result.Ok () ->
        if r.Pos + 2 > r.Limit then Result.Error "dbus_eof_u16"
        else
            let b0 = uint16 (int r.Data.[r.Pos] &&& 0xFF)
            let b1 = uint16 (int r.Data.[r.Pos + 1] &&& 0xFF)
            r.Pos <- r.Pos + 2
            if r.LittleEndian then Result.Ok (b0 ||| (b1 <<< 8))
            else Result.Ok ((b0 <<< 8) ||| b1)

let private rU32 (r: WireReader) : Result<uint32, string> =
    match rAlign r 4 with
    | Result.Error e -> Result.Error e
    | Result.Ok () ->
        if r.Pos + 4 > r.Limit then Result.Error "dbus_eof_u32"
        else
            let b0 = uint32 (int r.Data.[r.Pos] &&& 0xFF)
            let b1 = uint32 (int r.Data.[r.Pos + 1] &&& 0xFF)
            let b2 = uint32 (int r.Data.[r.Pos + 2] &&& 0xFF)
            let b3 = uint32 (int r.Data.[r.Pos + 3] &&& 0xFF)
            r.Pos <- r.Pos + 4
            if r.LittleEndian then
                Result.Ok (b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24))
            else
                Result.Ok ((b0 <<< 24) ||| (b1 <<< 16) ||| (b2 <<< 8) ||| b3)

let private rU64 (r: WireReader) : Result<uint64, string> =
    match rAlign r 8 with
    | Result.Error e -> Result.Error e
    | Result.Ok () ->
        if r.Pos + 8 > r.Limit then Result.Error "dbus_eof_u64"
        else
            let mutable v = 0UL
            if r.LittleEndian then
                let mutable i = 0
                while i < 8 do
                    v <- v ||| (uint64 (int r.Data.[r.Pos + i] &&& 0xFF) <<< (i * 8))
                    i <- i + 1
            else
                let mutable i = 0
                while i < 8 do
                    v <- (v <<< 8) ||| uint64 (int r.Data.[r.Pos + i] &&& 0xFF)
                    i <- i + 1
            r.Pos <- r.Pos + 8
            Result.Ok v

let private rStr (r: WireReader) : Result<string, string> =
    match rU32 r with
    | Result.Error e -> Result.Error e
    | Result.Ok ulen ->
        let len = int ulen
        if len < 0 || r.Pos + len + 1 > r.Limit then Result.Error "dbus_eof_str"
        elif r.Data.[r.Pos + len] <> 0uy then Result.Error "dbus_str_missing_nul"
        else
            let s = utf8Decode r.Data r.Pos len
            r.Pos <- r.Pos + len + 1
            Result.Ok s

let private rSigStr (r: WireReader) : Result<string, string> =
    match rByte r with
    | Result.Error e -> Result.Error e
    | Result.Ok blen ->
        let len = int blen
        if r.Pos + len + 1 > r.Limit then Result.Error "dbus_eof_sig"
        elif r.Data.[r.Pos + len] <> 0uy then Result.Error "dbus_sig_missing_nul"
        else
            let s = utf8Decode r.Data r.Pos len
            r.Pos <- r.Pos + len + 1
            Result.Ok s

let rec private readVal (r: WireReader) (sg: string) (i: int) (depth: int) : Result<DVal * int, string> =
    if depth > MAX_DBUS_DEPTH then Result.Error "dbus_nesting_too_deep"
    elif i < 0 || i >= sg.Length then Result.Error "dbus_sig_oob"
    else
        match sg.[i] with
        | 'y' ->
            match rByte r with
            | Result.Ok b -> Result.Ok (DByte b, i + 1)
            | Result.Error e -> Result.Error e
        | 'b' ->
            match rU32 r with
            | Result.Ok u -> Result.Ok (DBool (u <> 0u), i + 1)
            | Result.Error e -> Result.Error e
        | 'n' ->
            match rU16 r with
            | Result.Ok u -> Result.Ok (DI16 (int16 u), i + 1)
            | Result.Error e -> Result.Error e
        | 'q' ->
            match rU16 r with
            | Result.Ok u -> Result.Ok (DU16 u, i + 1)
            | Result.Error e -> Result.Error e
        | 'i' ->
            match rU32 r with
            | Result.Ok u -> Result.Ok (DI32 (int32 u), i + 1)
            | Result.Error e -> Result.Error e
        | 'u' ->
            match rU32 r with
            | Result.Ok u -> Result.Ok (DU32 u, i + 1)
            | Result.Error e -> Result.Error e
        | 'x' ->
            match rU64 r with
            | Result.Ok u -> Result.Ok (DI64 (int64 u), i + 1)
            | Result.Error e -> Result.Error e
        | 't' ->
            match rU64 r with
            | Result.Ok u -> Result.Ok (DU64 u, i + 1)
            | Result.Error e -> Result.Error e
        | 'd' ->
            match rU64 r with
            | Result.Ok u -> Result.Ok (DDoubleBits u, i + 1)
            | Result.Error e -> Result.Error e
        | 's' ->
            match rStr r with
            | Result.Ok s -> Result.Ok (DStr s, i + 1)
            | Result.Error e -> Result.Error e
        | 'o' ->
            match rStr r with
            | Result.Ok s -> Result.Ok (DPath s, i + 1)
            | Result.Error e -> Result.Error e
        | 'g' ->
            match rSigStr r with
            | Result.Ok s -> Result.Ok (DSig s, i + 1)
            | Result.Error e -> Result.Error e
        | 'h' ->
            match rU32 r with
            | Result.Ok u -> Result.Ok (DFd u, i + 1)
            | Result.Error e -> Result.Error e
        | 'v' ->
            match rSigStr r with
            | Result.Error e -> Result.Error e
            | Result.Ok vs ->
                match readVal r vs 0 (depth + 1) with
                | Result.Error e -> Result.Error e
                | Result.Ok (inner, _) -> Result.Ok (DVariant (vs, inner), i + 1)
        | 'a' ->
            match tryCompleteType sg (i + 1) with
            | Result.Error e -> Result.Error e
            | Result.Ok elemSig ->
                match rU32 r with
                | Result.Error e -> Result.Error e
                | Result.Ok ulen ->
                    let byteLen = int ulen
                    if byteLen < 0 || byteLen > MAX_DBUS_MESSAGE_BYTES then Result.Error "dbus_array_len_invalid"
                    else
                        match rAlign r (alignOf elemSig.[0]) with
                        | Result.Error e -> Result.Error e
                        | Result.Ok () ->
                            let endPos = r.Pos + byteLen
                            if endPos > r.Limit then Result.Error "dbus_array_oob"
                            else
                                let items = ResizeArray<DVal>()
                                let mutable err : string option = None
                                while err.IsNone && r.Pos < endPos do
                                    let prevPos = r.Pos
                                    match readVal r sg (i + 1) (depth + 1) with
                                    | Result.Ok (it, _) ->
                                        items.Add it
                                        if r.Pos <= prevPos then err <- Some "dbus_array_no_progress"
                                    | Result.Error e -> err <- Some e
                                match err with
                                | Some e -> Result.Error e
                                | None ->
                                    if r.Pos <> endPos then Result.Error "dbus_array_trailing"
                                    else
                                        let mutable xs = []
                                        let mutable k = items.Count - 1
                                        while k >= 0 do
                                            xs <- items.[k] :: xs
                                            k <- k - 1
                                        Result.Ok (DArray (elemSig, xs), i + 1 + elemSig.Length)
        | '(' ->
            match rAlign r 8 with
            | Result.Error e -> Result.Error e
            | Result.Ok () ->
                let mutable j = i + 1
                let fields = ResizeArray<DVal>()
                let mutable err : string option = None
                while err.IsNone && j < sg.Length && sg.[j] <> ')' do
                    match readVal r sg j (depth + 1) with
                    | Result.Ok (fv, nj) ->
                        fields.Add fv
                        j <- nj
                    | Result.Error e -> err <- Some e
                match err with
                | Some e -> Result.Error e
                | None ->
                    if j >= sg.Length || sg.[j] <> ')' then Result.Error "dbus_struct_unterminated"
                    else
                        let mutable xs = []
                        let mutable k = fields.Count - 1
                        while k >= 0 do
                            xs <- fields.[k] :: xs
                            k <- k - 1
                        Result.Ok (DStruct xs, j + 1)
        | '{' ->
            match rAlign r 8 with
            | Result.Error e -> Result.Error e
            | Result.Ok () ->
                match readVal r sg (i + 1) (depth + 1) with
                | Result.Error e -> Result.Error e
                | Result.Ok (kv, j1) ->
                    match readVal r sg j1 (depth + 1) with
                    | Result.Error e -> Result.Error e
                    | Result.Ok (vv, j2) ->
                        if j2 >= sg.Length || sg.[j2] <> '}' then Result.Error "dbus_dict_unterminated"
                        else Result.Ok (DDictEntry (kv, vv), j2 + 1)
        | _ -> Result.Error "dbus_bad_sig_char"

let private readArgs (r: WireReader) (sg: string) : Result<DVal list, string> =
    let items = ResizeArray<DVal>()
    let mutable i = 0
    let mutable err : string option = None
    while err.IsNone && i < sg.Length do
        match readVal r sg i 0 with
        | Result.Ok (v, ni) ->
            items.Add v
            i <- ni
        | Result.Error e -> err <- Some e
    match err with
    | Some e -> Result.Error e
    | None ->
        let mutable xs = []
        let mutable k = items.Count - 1
        while k >= 0 do
            xs <- items.[k] :: xs
            k <- k - 1
        Result.Ok xs

let frameTotalLen (data: byte[]) (count: int) : Result<int option, string> =
    if count < 16 then Result.Ok None
    else
        let endian = data.[0]
        if endian <> byte 'l' && endian <> byte 'B' then Result.Error "dbus_bad_endian"
        else
            let le = endian = byte 'l'
            let rd32 off =
                let b0 = uint32 (int data.[off] &&& 0xFF)
                let b1 = uint32 (int data.[off + 1] &&& 0xFF)
                let b2 = uint32 (int data.[off + 2] &&& 0xFF)
                let b3 = uint32 (int data.[off + 3] &&& 0xFF)
                if le then b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)
                else (b0 <<< 24) ||| (b1 <<< 16) ||| (b2 <<< 8) ||| b3
            let bodyLen = int64 (rd32 4)
            let fieldsLen = int64 (rd32 12)
            let headerLen = 16L + fieldsLen
            let padded = (headerLen + 7L) &&& ~~~7L
            let total = padded + bodyLen
            if total < 16L || total > int64 MAX_DBUS_MESSAGE_BYTES then
                Result.Error "dbus_frame_too_large"
            else
                Result.Ok (Some (int total))

let decodeMessage (data: byte[]) (length: int) : Result<DbusMessage, string> =
    if length < 16 || length > data.Length then Result.Error "dbus_truncated"
    else
        let endian = data.[0]
        if endian <> byte 'l' && endian <> byte 'B' then Result.Error "dbus_bad_endian"
        else
            let r : WireReader = {
                Data = data
                Limit = length
                LittleEndian = (endian = byte 'l')
                Pos = 1
            }
            let mtype = data.[1]
            let flags = data.[2]
            let ver = data.[3]
            if ver <> 1uy then Result.Error "dbus_bad_version"
            else
                r.Pos <- 4
                match rU32 r, rU32 r, rU32 r with
                | Result.Ok bodyLen, Result.Ok serial, Result.Ok fieldsLen ->
                    let endFields = r.Pos + int fieldsLen
                    if endFields > length then Result.Error "dbus_fields_oob"
                    else
                        let mutable path : string option = None
                        let mutable iface : string option = None
                        let mutable mem : string option = None
                        let mutable errName : string option = None
                        let mutable replySerial : uint32 option = None
                        let mutable dest : string option = None
                        let mutable sender : string option = None
                        let mutable signature = ""
                        let mutable unixFds = 0
                        let mutable err : string option = None
                        while err.IsNone && r.Pos < endFields do
                            match rAlign r 8 with
                            | Result.Error e -> err <- Some e
                            | Result.Ok () ->
                                match rByte r, rSigStr r with
                                | Result.Ok code, Result.Ok vsig ->
                                    match readVal r vsig 0 0 with
                                    | Result.Error e -> err <- Some e
                                    | Result.Ok (v, _) ->
                                        match code, v with
                                        | c, DPath s when c = FIELD_PATH -> path <- Some s
                                        | c, DStr s when c = FIELD_INTERFACE -> iface <- Some s
                                        | c, DStr s when c = FIELD_MEMBER -> mem <- Some s
                                        | c, DStr s when c = FIELD_ERROR_NAME -> errName <- Some s
                                        | c, DU32 n when c = FIELD_REPLY_SERIAL -> replySerial <- Some n
                                        | c, DStr s when c = FIELD_DESTINATION -> dest <- Some s
                                        | c, DStr s when c = FIELD_SENDER -> sender <- Some s
                                        | c, DSig s when c = FIELD_SIGNATURE -> signature <- s
                                        | c, DU32 n when c = FIELD_UNIX_FDS -> unixFds <- int n
                                        | _ -> ()
                                | Result.Error e, _ | _, Result.Error e -> err <- Some e
                        match err with
                        | Some e -> Result.Error e
                        | None ->
                            match rAlign r 8 with
                            | Result.Error e -> Result.Error e
                            | Result.Ok () ->
                                if r.Pos + int bodyLen > length then Result.Error "dbus_body_oob"
                                else
                                    let bodyResult =
                                        if signature.Length = 0 then Result.Ok []
                                        else readArgs r signature
                                    match bodyResult with
                                    | Result.Error e -> Result.Error e
                                    | Result.Ok body ->
                                        Result.Ok {
                                            Type = mtype
                                            Flags = flags
                                            Serial = serial
                                            Path = path
                                            Interface = iface
                                            Member = mem
                                            ErrorName = errName
                                            ReplySerial = replySerial
                                            Destination = dest
                                            Sender = sender
                                            Signature = signature
                                            UnixFds = unixFds
                                            Body = body
                                        }
                | _ -> Result.Error "dbus_header_truncated"

// ============================================================================
// Dict Lookup Helpers
// ============================================================================

let tryFindDictEntry (entries: DVal list) (key: string) : DVal option =
    let mutable found : DVal option = None
    for e in entries do
        if found.IsNone then
            match e with
            | DDictEntry (DStr k, DVariant (_, v)) when k = key -> found <- Some v
            | DDictEntry (DStr k, v) when k = key -> found <- Some v
            | _ -> ()
    found

let tryFindDictStr (entries: DVal list) (key: string) : string option =
    match tryFindDictEntry entries key with
    | Some (DStr s) -> Some s
    | _ -> None

let tryFindDictU32 (entries: DVal list) (key: string) : uint32 option =
    match tryFindDictEntry entries key with
    | Some (DU32 u) -> Some u
    | _ -> None

// ============================================================================
// Standard D-Bus SASL EXTERNAL + NEGOTIATE_UNIX_FD Handshake Machine
// ============================================================================

type SaslPhase =
    | AwaitingNulByte
    | Authenticating
    | Ready

type SaslState = {
    ServerGuid: string
    mutable Phase: SaslPhase
    mutable Authenticated: bool
    mutable UnixFdAgreed: bool
    LineBuf: ResizeArray<byte>
}

let createSaslState (serverGuid: string) : SaslState =
    { ServerGuid = serverGuid
      Phase = AwaitingNulByte
      Authenticated = false
      UnixFdAgreed = false
      LineBuf = ResizeArray<byte>(64) }

let private asciiStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

/// Process one SASL line (without trailing CRLF) and return optional ASCII reply
/// plus whether SASL transitioned to binary D-Bus Ready phase.
let private handleSaslLine (st: SaslState) (line: string) : string option =
    if asciiStartsWith line "AUTH EXTERNAL" || asciiStartsWith line "AUTH ANONYMOUS" then
        st.Authenticated <- true
        Some ("OK " + st.ServerGuid + "\r\n")
    elif line = "AUTH" then
        Some "REJECTED EXTERNAL\r\n"
    elif line = "NEGOTIATE_UNIX_FD" then
        if st.Authenticated then
            st.UnixFdAgreed <- true
            Some "AGREE_UNIX_FD\r\n"
        else
            Some "ERROR \"Not authenticated\"\r\n"
    elif line = "BEGIN" then
        if st.Authenticated then
            st.Phase <- Ready
            None
        else
            Some "ERROR \"Not authenticated\"\r\n"
    elif line = "CANCEL" then
        st.Authenticated <- false
        Some "REJECTED EXTERNAL\r\n"
    else
        Some "ERROR \"Unsupported SASL command\"\r\n"

/// Feed bytes into SASL handshake; returns `(consumedBytes, replyBytes list)`.
/// Once `st.Phase = Ready`, remaining bytes starting at `consumedBytes` are binary D-Bus wire frames.
let feedSasl (st: SaslState) (chunk: byte[]) (offset: int) (count: int) : int * byte[] list =
    let replies = ResizeArray<byte[]>()
    let mutable idx = offset
    let stop = offset + count
    while idx < stop && st.Phase <> Ready do
        let b = chunk.[idx]
        idx <- idx + 1
        match st.Phase with
        | AwaitingNulByte ->
            if b = 0uy then
                st.Phase <- Authenticating
            else
                // Allow direct binary D-Bus frame when client skips SASL over internal IPC
                if b = byte 'l' || b = byte 'B' then
                    st.Authenticated <- true
                    st.UnixFdAgreed <- true
                    st.Phase <- Ready
                    idx <- idx - 1
                else
                    st.LineBuf.Add b
                    st.Phase <- Authenticating
        | Authenticating ->
            if b = byte '\n' then
                let mutable len = st.LineBuf.Count
                if len > 0 && st.LineBuf.[len - 1] = byte '\r' then len <- len - 1
                let arr = Array.zeroCreate<byte> len
                let mutable k = 0
                while k < len do
                    arr.[k] <- st.LineBuf.[k]
                    k <- k + 1
                st.LineBuf.Clear ()
                let line = utf8Decode arr 0 len
                match handleSaslLine st line with
                | Some reply -> replies.Add (utf8Encode reply)
                | None -> ()
            else
                if st.LineBuf.Count < 1024 then st.LineBuf.Add b
        | Ready -> ()
    let mutable outList = []
    let mutable i = replies.Count - 1
    while i >= 0 do
        outList <- replies.[i] :: outList
        i <- i - 1
    (idx - offset, outList)
