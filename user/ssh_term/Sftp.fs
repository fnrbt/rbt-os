module Sftp

// ============================================================================
// Pure-F# SFTP v3 (draft-ietf-secsh-filexfer-02) wire codec and client.
//
// Designed for both rbt-os (compiled by rbtc) and host unit tests
// (dotnet fsi --define:HOST_TEST): no System.IO, no System.String(char[]),
// no lazy, no Span<T>, no System.Text.Encoding, no ambient globals.
//
// Transport is abstracted behind SftpStream so the exact same client runs
// over an rbt-ssh "sftp" subsystem channel inside rbt-os and over an
// in-memory or real loopback SFTP server during testing.
// ============================================================================

/// Abstract byte-stream transport (e.g. an rbt-ssh "sftp" subsystem channel).
type SftpStream = {
    /// Send buf.[offset .. offset + count - 1]. Returns true iff all bytes were sent.
    Send: byte[] -> int -> int -> bool
    /// Read up to count bytes into buf.[offset ..]. Returns >0 bytes read, 0 EOF, <0 error.
    Recv: byte[] -> int -> int -> int
    /// Close the underlying stream.
    Close: unit -> unit
}

// Protocol version and hard resource bounds.
[<Literal>]
let sftpVersion = 3u

[<Literal>]
let maxPacketBytes = 262144

[<Literal>]
let maxReadChunk = 32768

[<Literal>]
let maxWriteChunk = 32768

[<Literal>]
let maxHandleBytes = 256

[<Literal>]
let maxNameEntries = 16384

[<Literal>]
let maxExtendedAttrs = 256

// SFTP v3 packet types.
[<Literal>]
let SSH_FXP_INIT = 1uy
[<Literal>]
let SSH_FXP_VERSION = 2uy
[<Literal>]
let SSH_FXP_OPEN = 3uy
[<Literal>]
let SSH_FXP_CLOSE = 4uy
[<Literal>]
let SSH_FXP_READ = 5uy
[<Literal>]
let SSH_FXP_WRITE = 6uy
[<Literal>]
let SSH_FXP_LSTAT = 7uy
[<Literal>]
let SSH_FXP_FSTAT = 8uy
[<Literal>]
let SSH_FXP_SETSTAT = 9uy
[<Literal>]
let SSH_FXP_FSETSTAT = 10uy
[<Literal>]
let SSH_FXP_OPENDIR = 11uy
[<Literal>]
let SSH_FXP_READDIR = 12uy
[<Literal>]
let SSH_FXP_REMOVE = 13uy
[<Literal>]
let SSH_FXP_MKDIR = 14uy
[<Literal>]
let SSH_FXP_RMDIR = 15uy
[<Literal>]
let SSH_FXP_REALPATH = 16uy
[<Literal>]
let SSH_FXP_STAT = 17uy
[<Literal>]
let SSH_FXP_RENAME = 18uy
[<Literal>]
let SSH_FXP_STATUS = 101uy
[<Literal>]
let SSH_FXP_HANDLE = 102uy
[<Literal>]
let SSH_FXP_DATA = 103uy
[<Literal>]
let SSH_FXP_NAME = 104uy
[<Literal>]
let SSH_FXP_ATTRS = 105uy

// SFTP v3 open flags (pflags).
[<Literal>]
let SSH_FXF_READ = 0x00000001u
[<Literal>]
let SSH_FXF_WRITE = 0x00000002u
[<Literal>]
let SSH_FXF_APPEND = 0x00000004u
[<Literal>]
let SSH_FXF_CREAT = 0x00000008u
[<Literal>]
let SSH_FXF_TRUNC = 0x00000010u
[<Literal>]
let SSH_FXF_EXCL = 0x00000020u

// SFTP v3 file attribute flags.
[<Literal>]
let SSH_FILEXFER_ATTR_SIZE = 0x00000001u
[<Literal>]
let SSH_FILEXFER_ATTR_UIDGID = 0x00000002u
[<Literal>]
let SSH_FILEXFER_ATTR_PERMISSIONS = 0x00000004u
[<Literal>]
let SSH_FILEXFER_ATTR_ACMODTIME = 0x00000008u
[<Literal>]
let SSH_FILEXFER_ATTR_EXTENDED = 0x80000000u

// SFTP v3 status codes.
[<Literal>]
let SSH_FX_OK = 0u
[<Literal>]
let SSH_FX_EOF = 1u
[<Literal>]
let SSH_FX_NO_SUCH_FILE = 2u
[<Literal>]
let SSH_FX_PERMISSION_DENIED = 3u
[<Literal>]
let SSH_FX_FAILURE = 4u
[<Literal>]
let SSH_FX_BAD_MESSAGE = 5u
[<Literal>]
let SSH_FX_NO_CONNECTION = 6u
[<Literal>]
let SSH_FX_CONNECTION_LOST = 7u
[<Literal>]
let SSH_FX_OP_UNSUPPORTED = 8u

// POSIX file mode type bits.
[<Literal>]
let S_IFMT = 0xF000u
[<Literal>]
let S_IFDIR = 0x4000u
[<Literal>]
let S_IFREG = 0x8000u
[<Literal>]
let S_IFLNK = 0xA000u

type FileAttrs = {
    Flags: uint32
    Size: uint64
    Uid: uint32
    Gid: uint32
    Permissions: uint32
    Atime: uint32
    Mtime: uint32
}

let emptyAttrs : FileAttrs = {
    Flags = 0u
    Size = 0UL
    Uid = 0u
    Gid = 0u
    Permissions = 0u
    Atime = 0u
    Mtime = 0u
}

let hasSize (a: FileAttrs) = (a.Flags &&& SSH_FILEXFER_ATTR_SIZE) <> 0u
let hasPermissions (a: FileAttrs) = (a.Flags &&& SSH_FILEXFER_ATTR_PERMISSIONS) <> 0u
let isDir (a: FileAttrs) = hasPermissions a && ((a.Permissions &&& S_IFMT) = S_IFDIR)
let isFile (a: FileAttrs) = hasPermissions a && ((a.Permissions &&& S_IFMT) = S_IFREG)
let isSymlink (a: FileAttrs) = hasPermissions a && ((a.Permissions &&& S_IFMT) = S_IFLNK)

type NameEntry = {
    Filename: string
    Longname: string
    Attrs: FileAttrs
}

type StatusInfo = {
    Code: uint32
    Message: string
    Language: string
}

type Packet =
    | Init of version: uint32
    | Version of version: uint32
    | Open of requestId: uint32 * filename: string * pflags: uint32 * attrs: FileAttrs
    | Close of requestId: uint32 * handle: byte[]
    | Read of requestId: uint32 * handle: byte[] * offset: uint64 * len: uint32
    | Write of requestId: uint32 * handle: byte[] * offset: uint64 * data: byte[]
    | Lstat of requestId: uint32 * path: string
    | Fstat of requestId: uint32 * handle: byte[]
    | Stat of requestId: uint32 * path: string
    | OpenDir of requestId: uint32 * path: string
    | ReadDir of requestId: uint32 * handle: byte[]
    | Remove of requestId: uint32 * filename: string
    | Mkdir of requestId: uint32 * path: string * attrs: FileAttrs
    | Rmdir of requestId: uint32 * path: string
    | Rename of requestId: uint32 * oldPath: string * newPath: string
    | Status of requestId: uint32 * status: StatusInfo
    | Handle of requestId: uint32 * handle: byte[]
    | Data of requestId: uint32 * data: byte[]
    | Name of requestId: uint32 * entries: NameEntry[]
    | Attrs of requestId: uint32 * attrs: FileAttrs

type Client = {
    Stream: SftpStream
    mutable NextRequestId: uint32
    mutable ServerVersion: uint32
    mutable Closed: bool
}

/// Outcome of an exclusive create (WRITE | CREAT | EXCL).
type ExclusiveOpenResult =
    /// The server returned an open handle to the newly created file.
    | ExclusiveOpened of handle: byte[]
    /// The server answered with a definite failure status. SFTP v3 has no
    /// "already exists" code, so FAILURE must not be reported as a conflict.
    | ExclusiveRejected of status: StatusInfo
    /// The request never reached the transport (client closed or not encodable).
    | ExclusiveNotSent of message: string
    /// The request may have reached the server; the file may or may not exist.
    | ExclusiveUncertain of message: string

// ============================================================================
// Pure-F# formatting and UTF-8 helpers (no System.String(char[]), no sprintf)
// ============================================================================

[<Literal>]
let private printableAscii =
    " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~"

let private ctrlCharStr (b: int) : string =
    match b with
    | 0 -> "\000" | 1 -> "\001" | 2 -> "\002" | 3 -> "\003"
    | 4 -> "\004" | 5 -> "\005" | 6 -> "\006" | 7 -> "\007"
    | 8 -> "\008" | 9 -> "\t"   | 10 -> "\n"  | 11 -> "\011"
    | 12 -> "\012"| 13 -> "\r"  | 14 -> "\014"| 15 -> "\015"
    | 16 -> "\016"| 17 -> "\017"| 18 -> "\018"| 19 -> "\019"
    | 20 -> "\020"| 21 -> "\021"| 22 -> "\022"| 23 -> "\023"
    | 24 -> "\024"| 25 -> "\025"| 26 -> "\026"| 27 -> "\027"
    | 28 -> "\028"| 29 -> "\029"| 30 -> "\030"| 31 -> "\031"
    | 127 -> "\127"
    | _ -> "?"

let private asciiCharStr (b: int) : string =
    if b >= 32 && b <= 126 then printableAscii.Substring(b - 32, 1)
    elif b >= 0 && b < 32 then ctrlCharStr b
    elif b = 127 then "\127"
    else "?"

let rec private joinParts (parts: string[]) (lo: int) (hi: int) : string =
    let n = hi - lo
    if n <= 0 then ""
    elif n = 1 then parts.[lo]
    elif n = 2 then parts.[lo] + parts.[lo + 1]
    else
        let mid = lo + (n >>> 1)
        joinParts parts lo mid + joinParts parts mid hi

let u32ToDec (v: uint32) : string =
    if v = 0u then "0"
    else
        let digits = Array.zeroCreate<string> 10
        let mutable x = v
        let mutable pos = 10
        while x > 0u do
            pos <- pos - 1
            let d = int (x % 10u)
            digits.[pos] <- printableAscii.Substring(16 + d, 1)
            x <- x / 10u
        joinParts digits pos 10

let i64ToDec (v: int64) : string =
    if v = 0L then "0"
    elif v < 0L then
        if v = -9223372036854775808L then "-9223372036854775808"
        else
            let digits = Array.zeroCreate<string> 20
            let mutable x = -v
            let mutable pos = 20
            while x > 0L do
                pos <- pos - 1
                let d = int (x % 10L)
                digits.[pos] <- printableAscii.Substring(16 + d, 1)
                x <- x / 10L
            "-" + joinParts digits pos 20
    else
        let digits = Array.zeroCreate<string> 20
        let mutable x = v
        let mutable pos = 20
        while x > 0L do
            pos <- pos - 1
            let d = int (x % 10L)
            digits.[pos] <- printableAscii.Substring(16 + d, 1)
            x <- x / 10L
        joinParts digits pos 20

let statusName (code: uint32) : string =
    match code with
    | SSH_FX_OK -> "OK"
    | SSH_FX_EOF -> "EOF"
    | SSH_FX_NO_SUCH_FILE -> "NO_SUCH_FILE"
    | SSH_FX_PERMISSION_DENIED -> "PERMISSION_DENIED"
    | SSH_FX_FAILURE -> "FAILURE"
    | SSH_FX_BAD_MESSAGE -> "BAD_MESSAGE"
    | SSH_FX_NO_CONNECTION -> "NO_CONNECTION"
    | SSH_FX_CONNECTION_LOST -> "CONNECTION_LOST"
    | SSH_FX_OP_UNSUPPORTED -> "OP_UNSUPPORTED"
    | _ -> "STATUS_" + u32ToDec code

let formatStatusError (st: StatusInfo) : string =
    let baseMsg = "SFTP status " + u32ToDec st.Code + " (" + statusName st.Code + ")"
    if st.Message.Length = 0 then baseMsg else baseMsg + ": " + st.Message

let utf8ByteLen (s: string) : int =
    let n = s.Length
    let mutable total = 0
    let mutable i = 0
    while i < n do
        let c = int s.[i]
        if c < 0x80 then
            total <- total + 1
            i <- i + 1
        elif c < 0x800 then
            total <- total + 2
            i <- i + 1
        elif c >= 0xD800 && c < 0xDC00 && i + 1 < n then
            let lo = int s.[i + 1]
            if lo >= 0xDC00 && lo < 0xE000 then
                total <- total + 4
                i <- i + 2
            else
                total <- total + 3 // U+FFFD
                i <- i + 1
        else
            total <- total + 3
            i <- i + 1
    total

let utf8Encode (s: string) : byte[] =
    let n = s.Length
    let out = Array.zeroCreate<byte> (utf8ByteLen s)
    let mutable i = 0
    let mutable p = 0
    while i < n do
        let mutable cp = int s.[i]
        if cp >= 0xD800 && cp < 0xDC00 && i + 1 < n then
            let lo = int s.[i + 1]
            if lo >= 0xDC00 && lo < 0xE000 then
                cp <- 0x10000 + ((cp - 0xD800) <<< 10) + (lo - 0xDC00)
                i <- i + 2
            else
                cp <- 0xFFFD
                i <- i + 1
        elif cp >= 0xD800 && cp < 0xE000 then
            cp <- 0xFFFD
            i <- i + 1
        else
            i <- i + 1
        if cp < 0x80 then
            out.[p] <- byte cp
            p <- p + 1
        elif cp < 0x800 then
            out.[p] <- byte (0xC0 ||| (cp >>> 6))
            out.[p + 1] <- byte (0x80 ||| (cp &&& 0x3F))
            p <- p + 2
        elif cp < 0x10000 then
            out.[p] <- byte (0xE0 ||| (cp >>> 12))
            out.[p + 1] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            out.[p + 2] <- byte (0x80 ||| (cp &&& 0x3F))
            p <- p + 3
        else
            out.[p] <- byte (0xF0 ||| (cp >>> 18))
            out.[p + 1] <- byte (0x80 ||| ((cp >>> 12) &&& 0x3F))
            out.[p + 2] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            out.[p + 3] <- byte (0x80 ||| (cp &&& 0x3F))
            p <- p + 4
    out

let utf8DecodeRange (src: byte[]) (offset: int) (length: int) : string =
    if length <= 0 then ""
    else
        let parts = Array.zeroCreate<string> length
        let limit = offset + length
        let mutable i = offset
        let mutable count = 0
        while i < limit do
            let b0 = int src.[i]
            if b0 < 0x80 then
                parts.[count] <- asciiCharStr b0
                count <- count + 1
                i <- i + 1
            elif (b0 &&& 0xE0) = 0xC0 && i + 1 < limit then
                let b1 = int src.[i + 1]
                if (b1 &&& 0xC0) = 0x80 then
                    let cp = ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
                    parts.[count] <- if cp >= 0x80 then string (char cp) else "?"
                    i <- i + 2
                else
                    parts.[count] <- "?"
                    i <- i + 1
                count <- count + 1
            elif (b0 &&& 0xF0) = 0xE0 && i + 2 < limit then
                let b1 = int src.[i + 1]
                let b2 = int src.[i + 2]
                if (b1 &&& 0xC0) = 0x80 && (b2 &&& 0xC0) = 0x80 then
                    let cp = ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
                    if cp >= 0x800 && (cp < 0xD800 || cp >= 0xE000) then
                        parts.[count] <- string (char cp)
                    else
                        parts.[count] <- "?"
                    i <- i + 3
                else
                    parts.[count] <- "?"
                    i <- i + 1
                count <- count + 1
            elif (b0 &&& 0xF8) = 0xF0 && i + 3 < limit then
                let b1 = int src.[i + 1]
                let b2 = int src.[i + 2]
                let b3 = int src.[i + 3]
                if (b1 &&& 0xC0) = 0x80 && (b2 &&& 0xC0) = 0x80 && (b3 &&& 0xC0) = 0x80 then
                    let cp = ((b0 &&& 0x07) <<< 18) ||| ((b1 &&& 0x3F) <<< 12) ||| ((b2 &&& 0x3F) <<< 6) ||| (b3 &&& 0x3F)
                    if cp >= 0x10000 && cp <= 0x10FFFF then
                        let v = cp - 0x10000
                        parts.[count] <- string (char (0xD800 + (v >>> 10))) + string (char (0xDC00 + (v &&& 0x3FF)))
                    else
                        parts.[count] <- "?"
                    i <- i + 4
                else
                    parts.[count] <- "?"
                    i <- i + 1
                count <- count + 1
            else
                parts.[count] <- "?"
                count <- count + 1
                i <- i + 1
        joinParts parts 0 count

let utf8Decode (src: byte[]) : string = utf8DecodeRange src 0 src.Length

// ============================================================================
// Big-endian primitive wire helpers (bounds-checked)
// ============================================================================

let writeU32 (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v >>> 24)
    buf.[off + 1] <- byte (v >>> 16)
    buf.[off + 2] <- byte (v >>> 8)
    buf.[off + 3] <- byte v

let readU32 (buf: byte[]) (off: int) : uint32 =
    (uint32 buf.[off] <<< 24)
    ||| (uint32 buf.[off + 1] <<< 16)
    ||| (uint32 buf.[off + 2] <<< 8)
    ||| uint32 buf.[off + 3]

let writeU64 (buf: byte[]) (off: int) (v: uint64) : unit =
    writeU32 buf off (uint32 (v >>> 32))
    writeU32 buf (off + 4) (uint32 v)

let readU64 (buf: byte[]) (off: int) : uint64 =
    (uint64 (readU32 buf off) <<< 32) ||| uint64 (readU32 buf (off + 4))

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

// Dynamic byte writer backed by a single resizable byte[] (no List<T>).
type private ByteWriter(initialCap: int) =
    let mutable buf = Array.zeroCreate<byte> (if initialCap < 64 then 64 else initialCap)
    let mutable pos = 0

    let ensure (need: int) =
        if need > buf.Length then
            let mutable cap = buf.Length * 2
            while cap < need do cap <- cap * 2
            let grown = Array.zeroCreate<byte> cap
            copyBytes buf 0 grown 0 pos
            buf <- grown

    member _.Length = pos

    member _.WriteByte(b: byte) =
        ensure (pos + 1)
        buf.[pos] <- b
        pos <- pos + 1

    member _.WriteU32(v: uint32) =
        ensure (pos + 4)
        writeU32 buf pos v
        pos <- pos + 4

    member _.WriteU64(v: uint64) =
        ensure (pos + 8)
        writeU64 buf pos v
        pos <- pos + 8

    member _.WriteRawRange(src: byte[], srcOff: int, len: int) =
        if len > 0 then
            ensure (pos + len)
            copyBytes src srcOff buf pos len
            pos <- pos + len

    member this.WriteBytesSlice(src: byte[], srcOff: int, len: int) =
        this.WriteU32(uint32 len)
        this.WriteRawRange(src, srcOff, len)

    member this.WriteBytes(src: byte[]) =
        this.WriteBytesSlice(src, 0, src.Length)

    member this.WriteString(s: string) =
        this.WriteBytes(utf8Encode s)

    member _.ToArray() : byte[] =
        let out = Array.zeroCreate<byte> pos
        copyBytes buf 0 out 0 pos
        out

// Bounds-checked big-endian reader returning Result<_, string>.
type private ByteReader(data: byte[], offset: int, length: int) =
    let mutable pos = offset
    let limit = offset + length

    member _.Position = pos
    member _.Remaining = limit - pos

    member _.ReadByte() : Result<byte, string> =
        if limit - pos < 1 then Error "SFTP truncated byte"
        else
            let b = data.[pos]
            pos <- pos + 1
            Ok b

    member _.ReadU32() : Result<uint32, string> =
        if limit - pos < 4 then Error "SFTP truncated uint32"
        else
            let v = readU32 data pos
            pos <- pos + 4
            Ok v

    member _.ReadU64() : Result<uint64, string> =
        if limit - pos < 8 then Error "SFTP truncated uint64"
        else
            let v = readU64 data pos
            pos <- pos + 8
            Ok v

    member this.ReadBytes(maxAllowed: int) : Result<byte[], string> =
        match this.ReadU32() with
        | Error e -> Error e
        | Ok ulen ->
            if ulen > uint32 maxAllowed then Error "SFTP field exceeds maximum length"
            elif int ulen > limit - pos then Error "SFTP truncated byte string"
            else
                let n = int ulen
                let out = Array.zeroCreate<byte> n
                copyBytes data pos out 0 n
                pos <- pos + n
                Ok out

    member this.ReadString(maxAllowed: int) : Result<string, string> =
        match this.ReadU32() with
        | Error e -> Error e
        | Ok ulen ->
            if ulen > uint32 maxAllowed then Error "SFTP string exceeds maximum length"
            elif int ulen > limit - pos then Error "SFTP truncated string"
            else
                let n = int ulen
                let s = utf8DecodeRange data pos n
                pos <- pos + n
                Ok s

    /// ReadString for names later used as paths: malformed UTF-8 is an error,
    /// since its '?' replacement could name a different file. The decoder never
    /// consumes a raw '?' inside a malformed sequence, so the name is exact iff
    /// every decoded '?' has a raw one.
    member this.ReadFilename(maxAllowed: int) : Result<string, string> =
        let start = pos + 4 // past the length prefix
        match this.ReadString maxAllowed with
        | Error e -> Error e
        | Ok s ->
            let mutable unmatched = 0
            for i = 0 to s.Length - 1 do
                if s.[i] = '?' then unmatched <- unmatched + 1
            if unmatched > 0 then
                for i = start to pos - 1 do
                    if data.[i] = 0x3Fuy then unmatched <- unmatched - 1
            if unmatched <> 0 then Error "SFTP filename is not valid UTF-8"
            else Ok s

    member this.SkipBytes(maxAllowed: int) : Result<unit, string> =
        match this.ReadU32() with
        | Error e -> Error e
        | Ok ulen ->
            if ulen > uint32 maxAllowed then Error "SFTP field exceeds maximum length"
            elif int ulen > limit - pos then Error "SFTP truncated extension field"
            else
                pos <- pos + int ulen
                Ok ()

let private writeAttrs (w: ByteWriter) (a: FileAttrs) =
    let flags = a.Flags &&& (~~~SSH_FILEXFER_ATTR_EXTENDED)
    w.WriteU32 flags
    if (flags &&& SSH_FILEXFER_ATTR_SIZE) <> 0u then w.WriteU64 a.Size
    if (flags &&& SSH_FILEXFER_ATTR_UIDGID) <> 0u then
        w.WriteU32 a.Uid
        w.WriteU32 a.Gid
    if (flags &&& SSH_FILEXFER_ATTR_PERMISSIONS) <> 0u then w.WriteU32 a.Permissions
    if (flags &&& SSH_FILEXFER_ATTR_ACMODTIME) <> 0u then
        w.WriteU32 a.Atime
        w.WriteU32 a.Mtime

let private readAttrs (r: ByteReader) : Result<FileAttrs, string> =
    match r.ReadU32() with
    | Error e -> Error e
    | Ok flags ->
        let mutable size = 0UL
        let mutable uid = 0u
        let mutable gid = 0u
        let mutable perms = 0u
        let mutable atime = 0u
        let mutable mtime = 0u
        let mutable err : string option = None
        if (flags &&& SSH_FILEXFER_ATTR_SIZE) <> 0u then
            match r.ReadU64() with
            | Ok v -> size <- v
            | Error e -> err <- Some e
        if err = None && (flags &&& SSH_FILEXFER_ATTR_UIDGID) <> 0u then
            match r.ReadU32() with
            | Error e -> err <- Some e
            | Ok u ->
                uid <- u
                match r.ReadU32() with
                | Ok g -> gid <- g
                | Error e -> err <- Some e
        if err = None && (flags &&& SSH_FILEXFER_ATTR_PERMISSIONS) <> 0u then
            match r.ReadU32() with
            | Ok p -> perms <- p
            | Error e -> err <- Some e
        if err = None && (flags &&& SSH_FILEXFER_ATTR_ACMODTIME) <> 0u then
            match r.ReadU32() with
            | Error e -> err <- Some e
            | Ok a ->
                atime <- a
                match r.ReadU32() with
                | Ok m -> mtime <- m
                | Error e -> err <- Some e
        if err = None && (flags &&& SSH_FILEXFER_ATTR_EXTENDED) <> 0u then
            match r.ReadU32() with
            | Error e -> err <- Some e
            | Ok count ->
                if count > uint32 maxExtendedAttrs then
                    err <- Some "SFTP too many extended attributes"
                else
                    let mutable i = 0u
                    while err = None && i < count do
                        match r.SkipBytes maxPacketBytes with
                        | Error e -> err <- Some e
                        | Ok () ->
                            match r.SkipBytes maxPacketBytes with
                            | Error e -> err <- Some e
                            | Ok () -> i <- i + 1u
        match err with
        | Some e -> Error e
        | None ->
            Ok {
                Flags = flags &&& (~~~SSH_FILEXFER_ATTR_EXTENDED)
                Size = size
                Uid = uid
                Gid = gid
                Permissions = perms
                Atime = atime
                Mtime = mtime
            }

// ============================================================================
// Pure SFTP v3 packet codec (payload without 4-byte frame length prefix)
// ============================================================================

let encodePacket (pkt: Packet) : Result<byte[], string> =
    let w = ByteWriter(64)
    let mutable err : string option = None
    match pkt with
    | Init ver ->
        w.WriteByte SSH_FXP_INIT
        w.WriteU32 ver
    | Version ver ->
        w.WriteByte SSH_FXP_VERSION
        w.WriteU32 ver
    | Open (id, filename, pflags, attrs) ->
        w.WriteByte SSH_FXP_OPEN
        w.WriteU32 id
        w.WriteString filename
        w.WriteU32 pflags
        writeAttrs w attrs
    | Close (id, handle) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_CLOSE
            w.WriteU32 id
            w.WriteBytes handle
    | Read (id, handle, offset, len) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_READ
            w.WriteU32 id
            w.WriteBytes handle
            w.WriteU64 offset
            w.WriteU32 len
    | Write (id, handle, offset, data) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_WRITE
            w.WriteU32 id
            w.WriteBytes handle
            w.WriteU64 offset
            w.WriteBytes data
    | Lstat (id, path) ->
        w.WriteByte SSH_FXP_LSTAT
        w.WriteU32 id
        w.WriteString path
    | Fstat (id, handle) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_FSTAT
            w.WriteU32 id
            w.WriteBytes handle
    | Stat (id, path) ->
        w.WriteByte SSH_FXP_STAT
        w.WriteU32 id
        w.WriteString path
    | OpenDir (id, path) ->
        w.WriteByte SSH_FXP_OPENDIR
        w.WriteU32 id
        w.WriteString path
    | ReadDir (id, handle) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_READDIR
            w.WriteU32 id
            w.WriteBytes handle
    | Remove (id, filename) ->
        w.WriteByte SSH_FXP_REMOVE
        w.WriteU32 id
        w.WriteString filename
    | Mkdir (id, path, attrs) ->
        w.WriteByte SSH_FXP_MKDIR
        w.WriteU32 id
        w.WriteString path
        writeAttrs w attrs
    | Rmdir (id, path) ->
        w.WriteByte SSH_FXP_RMDIR
        w.WriteU32 id
        w.WriteString path
    | Rename (id, oldPath, newPath) ->
        w.WriteByte SSH_FXP_RENAME
        w.WriteU32 id
        w.WriteString oldPath
        w.WriteString newPath
    | Status (id, st) ->
        w.WriteByte SSH_FXP_STATUS
        w.WriteU32 id
        w.WriteU32 st.Code
        w.WriteString st.Message
        w.WriteString st.Language
    | Handle (id, handle) ->
        if handle.Length > maxHandleBytes then err <- Some "SFTP handle too long"
        else
            w.WriteByte SSH_FXP_HANDLE
            w.WriteU32 id
            w.WriteBytes handle
    | Data (id, data) ->
        w.WriteByte SSH_FXP_DATA
        w.WriteU32 id
        w.WriteBytes data
    | Name (id, entries) ->
        if entries.Length > maxNameEntries then err <- Some "SFTP too many name entries"
        else
            w.WriteByte SSH_FXP_NAME
            w.WriteU32 id
            w.WriteU32 (uint32 entries.Length)
            for i = 0 to entries.Length - 1 do
                let e = entries.[i]
                w.WriteString e.Filename
                w.WriteString e.Longname
                writeAttrs w e.Attrs
    | Attrs (id, attrs) ->
        w.WriteByte SSH_FXP_ATTRS
        w.WriteU32 id
        writeAttrs w attrs
    match err with
    | Some e -> Error e
    | None ->
        if w.Length > maxPacketBytes then Error "SFTP packet exceeds maximum length"
        else Ok (w.ToArray())

let decodePacket (payload: byte[]) : Result<Packet, string> =
    if payload.Length < 1 || payload.Length > maxPacketBytes then
        Error "SFTP invalid packet payload length"
    else
        let r = ByteReader(payload, 0, payload.Length)
        match r.ReadByte() with
        | Error e -> Error e
        | Ok pktType ->
            match pktType with
            | SSH_FXP_INIT ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok ver -> Ok (Init ver)
            | SSH_FXP_VERSION ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok ver ->
                    // Validate and skip optional extension name/value pairs.
                    let mutable err : string option = None
                    let mutable extCount = 0
                    while err = None && r.Remaining > 0 do
                        if extCount >= maxExtendedAttrs then
                            err <- Some "SFTP too many version extensions"
                        else
                            match r.SkipBytes maxPacketBytes with
                            | Error e -> err <- Some e
                            | Ok () ->
                                match r.SkipBytes maxPacketBytes with
                                | Error e -> err <- Some e
                                | Ok () -> extCount <- extCount + 1
                    match err with
                    | Some e -> Error e
                    | None -> Ok (Version ver)
            | SSH_FXP_OPEN ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok name ->
                        match r.ReadU32() with
                        | Error e -> Error e
                        | Ok pflags ->
                            match readAttrs r with
                            | Error e -> Error e
                            | Ok attrs -> Ok (Open (id, name, pflags, attrs))
            | SSH_FXP_CLOSE ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle -> Ok (Close (id, handle))
            | SSH_FXP_READ ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle ->
                        match r.ReadU64() with
                        | Error e -> Error e
                        | Ok offset ->
                            match r.ReadU32() with
                            | Error e -> Error e
                            | Ok len -> Ok (Read (id, handle, offset, len))
            | SSH_FXP_WRITE ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle ->
                        match r.ReadU64() with
                        | Error e -> Error e
                        | Ok offset ->
                            match r.ReadBytes maxPacketBytes with
                            | Error e -> Error e
                            | Ok data -> Ok (Write (id, handle, offset, data))
            | SSH_FXP_LSTAT ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok path -> Ok (Lstat (id, path))
            | SSH_FXP_FSTAT ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle -> Ok (Fstat (id, handle))
            | SSH_FXP_STAT ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok path -> Ok (Stat (id, path))
            | SSH_FXP_OPENDIR ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok path -> Ok (OpenDir (id, path))
            | SSH_FXP_READDIR ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle -> Ok (ReadDir (id, handle))
            | SSH_FXP_REMOVE ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok name -> Ok (Remove (id, name))
            | SSH_FXP_MKDIR ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok path ->
                        match readAttrs r with
                        | Error e -> Error e
                        | Ok attrs -> Ok (Mkdir (id, path, attrs))
            | SSH_FXP_RMDIR ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok path -> Ok (Rmdir (id, path))
            | SSH_FXP_RENAME ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadString maxPacketBytes with
                    | Error e -> Error e
                    | Ok oldPath ->
                        match r.ReadString maxPacketBytes with
                        | Error e -> Error e
                        | Ok newPath -> Ok (Rename (id, oldPath, newPath))
            | SSH_FXP_STATUS ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadU32() with
                    | Error e -> Error e
                    | Ok code ->
                        if r.Remaining = 0 then
                            Ok (Status (id, { Code = code; Message = ""; Language = "" }))
                        else
                            match r.ReadString maxPacketBytes with
                            | Error e -> Error e
                            | Ok msg ->
                                if r.Remaining = 0 then
                                    Ok (Status (id, { Code = code; Message = msg; Language = "" }))
                                else
                                    match r.ReadString maxPacketBytes with
                                    | Error e -> Error e
                                    | Ok lang -> Ok (Status (id, { Code = code; Message = msg; Language = lang }))
            | SSH_FXP_HANDLE ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxHandleBytes with
                    | Error e -> Error e
                    | Ok handle -> Ok (Handle (id, handle))
            | SSH_FXP_DATA ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadBytes maxPacketBytes with
                    | Error e -> Error e
                    | Ok data -> Ok (Data (id, data))
            | SSH_FXP_NAME ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match r.ReadU32() with
                    | Error e -> Error e
                    | Ok count ->
                        if count > uint32 maxNameEntries then Error "SFTP too many directory entries"
                        else
                            let n = int count
                            let entries = Array.zeroCreate<NameEntry> n
                            let mutable i = 0
                            let mutable err : string option = None
                            while err = None && i < n do
                                match r.ReadFilename maxPacketBytes with
                                | Error e -> err <- Some e
                                | Ok fname ->
                                    match r.ReadString maxPacketBytes with
                                    | Error e -> err <- Some e
                                    | Ok lname ->
                                        match readAttrs r with
                                        | Error e -> err <- Some e
                                        | Ok attrs ->
                                            entries.[i] <- { Filename = fname; Longname = lname; Attrs = attrs }
                                            i <- i + 1
                            match err with
                            | Some e -> Error e
                            | None -> Ok (Name (id, entries))
            | SSH_FXP_ATTRS ->
                match r.ReadU32() with
                | Error e -> Error e
                | Ok id ->
                    match readAttrs r with
                    | Error e -> Error e
                    | Ok attrs -> Ok (Attrs (id, attrs))
            | other ->
                Error ("SFTP unsupported packet type " + u32ToDec (uint32 other))

// ============================================================================
// Framed SftpStream I/O (4-byte big-endian length prefix + hard cap)
// ============================================================================

let recvExact (stream: SftpStream) (dst: byte[]) (offset: int) (count: int) : Result<unit, string> =
    if offset < 0 || count < 0 || offset > dst.Length - count then
        Error "SFTP receive buffer bounds error"
    else
        let mutable got = 0
        let mutable err : string option = None
        while err = None && got < count do
            let n = stream.Recv dst (offset + got) (count - got)
            if n <= 0 then
                err <- Some (if n = 0 then "SFTP unexpected EOF" else "SFTP stream read error")
            elif n > count - got then
                err <- Some "SFTP stream returned excessive byte count"
            else
                got <- got + n
        match err with
        | Some e -> Error e
        | None -> Ok ()

let writeFrame (stream: SftpStream) (payload: byte[]) : Result<unit, string> =
    if payload.Length < 1 || payload.Length > maxPacketBytes then
        Error "SFTP outbound packet length out of bounds"
    else
        let frame = Array.zeroCreate<byte> (4 + payload.Length)
        writeU32 frame 0 (uint32 payload.Length)
        copyBytes payload 0 frame 4 payload.Length
        if stream.Send frame 0 frame.Length then Ok ()
        else Error "SFTP stream write failed"

let readFrame (stream: SftpStream) : Result<byte[], string> =
    let hdr = Array.zeroCreate<byte> 4
    match recvExact stream hdr 0 4 with
    | Error e -> Error e
    | Ok () ->
        let len = readU32 hdr 0
        if len < 1u || len > uint32 maxPacketBytes then
            Error ("SFTP packet length out of bounds: " + u32ToDec len)
        else
            let payload = Array.zeroCreate<byte> (int len)
            match recvExact stream payload 0 (int len) with
            | Error e -> Error e
            | Ok () -> Ok payload

let sendPacket (stream: SftpStream) (pkt: Packet) : Result<unit, string> =
    match encodePacket pkt with
    | Error e -> Error e
    | Ok payload -> writeFrame stream payload

let recvPacket (stream: SftpStream) : Result<Packet, string> =
    match readFrame stream with
    | Error e -> Error e
    | Ok payload -> decodePacket payload

// ============================================================================
// Client operations with strict request-id matching
// ============================================================================

let private nextId (c: Client) : uint32 =
    let id = c.NextRequestId
    c.NextRequestId <- id + 1u
    id

/// Mark the client closed and close its stream (at most once).
let closeClient (client: Client) : unit =
    if not client.Closed then
        client.Closed <- true
        client.Stream.Close ()

type private RequestFailure =
    | RequestNotSent of string
    | RequestUncertain of string

// The stream position can no longer be trusted: drop the transport so a late
// or partial reply is never matched against a later request.
let private failTransport (c: Client) (msg: string) : Result<Packet, RequestFailure> =
    closeClient c
    Error (RequestUncertain msg)

let private isConnectionStatus (code: uint32) : bool =
    code = SSH_FX_NO_CONNECTION || code = SSH_FX_CONNECTION_LOST

let private exchange (c: Client) (reqId: uint32) (pkt: Packet) : Result<Packet, RequestFailure> =
    if c.Closed then Error (RequestNotSent "SFTP client closed")
    else
        match encodePacket pkt with
        | Error e -> Error (RequestNotSent e)
        | Ok payload ->
            match writeFrame c.Stream payload with
            | Error e -> failTransport c e
            | Ok () ->
                match recvPacket c.Stream with
                | Error e -> failTransport c e
                | Ok reply ->
                    let replyId =
                        match reply with
                        | Status (id, _) | Handle (id, _) | Data (id, _) | Name (id, _) | Attrs (id, _) -> Some id
                        | _ -> None
                    match replyId with
                    | None -> failTransport c "SFTP unexpected reply packet type"
                    | Some id when id <> reqId ->
                        failTransport c ("SFTP request-id mismatch: expected " + u32ToDec reqId + ", got " + u32ToDec id)
                    | Some _ ->
                        match reply with
                        | Status (_, st) when isConnectionStatus st.Code -> closeClient c
                        | _ -> ()
                        Ok reply

let private roundTrip (c: Client) (reqId: uint32) (pkt: Packet) : Result<Packet, string> =
    match exchange c reqId pkt with
    | Ok reply -> Ok reply
    | Error (RequestNotSent e) -> Error e
    | Error (RequestUncertain e) -> Error e

let private expectOkStatus (reply: Packet) : Result<unit, string> =
    match reply with
    | Status (_, st) ->
        if st.Code = SSH_FX_OK then Ok ()
        else Error (formatStatusError st)
    | _ -> Error "SFTP expected SSH_FXP_STATUS"

let private expectHandle (reply: Packet) : Result<byte[], string> =
    match reply with
    | Handle (_, h) ->
        if h.Length > maxHandleBytes then Error "SFTP handle too long"
        else Ok h
    | Status (_, st) -> Error (formatStatusError st)
    | _ -> Error "SFTP expected SSH_FXP_HANDLE"

let private expectAttrs (reply: Packet) : Result<FileAttrs, string> =
    match reply with
    | Attrs (_, a) -> Ok a
    | Status (_, st) -> Error (formatStatusError st)
    | _ -> Error "SFTP expected SSH_FXP_ATTRS"

/// Perform SFTP v3 SSH_FXP_INIT / SSH_FXP_VERSION handshake over stream.
let init (stream: SftpStream) : Result<Client, string> =
    match sendPacket stream (Init sftpVersion) with
    | Error e -> Error e
    | Ok () ->
        match recvPacket stream with
        | Error e -> Error e
        | Ok (Version ver) ->
            if ver < sftpVersion then
                Error ("SFTP server version too old: " + u32ToDec ver)
            else
                Ok {
                    Stream = stream
                    NextRequestId = 1u
                    ServerVersion = ver
                    Closed = false
                }
        | Ok _ -> Error "SFTP expected SSH_FXP_VERSION"

let openFile (client: Client) (path: string) (pflags: uint32) (attrs: FileAttrs) : Result<byte[], string> =
    let id = nextId client
    match roundTrip client id (Open (id, path, pflags, attrs)) with
    | Error e -> Error e
    | Ok reply -> expectHandle reply

// Statuses that definitely fail an OPEN. OK without a handle, EOF, BAD_MESSAGE,
// connection statuses, and unknown codes do not settle whether it took effect.
let private isDefiniteOpenFailure (code: uint32) : bool =
    code = SSH_FX_NO_SUCH_FILE ||
    code = SSH_FX_PERMISSION_DENIED ||
    code = SSH_FX_FAILURE ||
    code = SSH_FX_OP_UNSUPPORTED

/// Create a new file for writing with a single OPEN (WRITE | CREAT | EXCL).
/// Never truncates, stats, renames, or retries.
let openExclusive (client: Client) (path: string) (attrs: FileAttrs) : ExclusiveOpenResult =
    let id = nextId client
    let pflags = SSH_FXF_WRITE ||| SSH_FXF_CREAT ||| SSH_FXF_EXCL
    match exchange client id (Open (id, path, pflags, attrs)) with
    | Error (RequestNotSent e) -> ExclusiveNotSent e
    | Error (RequestUncertain e) -> ExclusiveUncertain e
    | Ok (Handle (_, handle)) -> ExclusiveOpened handle
    | Ok (Status (_, st)) ->
        if isDefiniteOpenFailure st.Code then ExclusiveRejected st
        else ExclusiveUncertain (formatStatusError st)
    | Ok _ -> ExclusiveUncertain "SFTP expected SSH_FXP_HANDLE or SSH_FXP_STATUS"

let closeHandle (client: Client) (handle: byte[]) : Result<unit, string> =
    let id = nextId client
    match roundTrip client id (Close (id, handle)) with
    | Error e -> Error e
    | Ok reply -> expectOkStatus reply

/// Read up to len bytes at offset (capped at maxReadChunk); never returns more.
/// For len > 0, Ok [||] means SSH_FX_EOF only: an empty DATA reply is an error.
let readChunk (client: Client) (handle: byte[]) (offset: uint64) (len: uint32) : Result<byte[], string> =
    let capped = if len > uint32 maxReadChunk then uint32 maxReadChunk else len
    let id = nextId client
    match roundTrip client id (Read (id, handle, offset, capped)) with
    | Error e -> Error e
    | Ok (Data (_, data)) ->
        if uint32 data.Length > capped then Error "SFTP server returned more data than requested"
        elif data.Length = 0 && capped > 0u then Error "SFTP server returned empty data without EOF"
        else Ok data
    | Ok (Status (_, st)) when st.Code = SSH_FX_EOF -> Ok [||]
    | Ok (Status (_, st)) -> Error (formatStatusError st)
    | Ok _ -> Error "SFTP expected SSH_FXP_DATA or SSH_FXP_STATUS"

let writeChunk (client: Client) (handle: byte[]) (offset: uint64) (data: byte[]) (dataOff: int) (dataLen: int) : Result<unit, string> =
    if dataOff < 0 || dataLen < 0 || dataOff > data.Length - dataLen then
        Error "SFTP write slice out of bounds"
    elif dataLen > maxWriteChunk then
        Error "SFTP write chunk exceeds maximum size"
    else
        let slice =
            if dataOff = 0 && dataLen = data.Length then data
            else
                let tmp = Array.zeroCreate<byte> dataLen
                copyBytes data dataOff tmp 0 dataLen
                tmp
        let id = nextId client
        match roundTrip client id (Write (id, handle, offset, slice)) with
        | Error e -> Error e
        | Ok reply -> expectOkStatus reply

let openDir (client: Client) (path: string) : Result<byte[], string> =
    let id = nextId client
    match roundTrip client id (OpenDir (id, path)) with
    | Error e -> Error e
    | Ok reply -> expectHandle reply

/// Read a batch of directory entries.
/// Ok [||] means SSH_FX_EOF only: an empty NAME reply is an error.
let readDir (client: Client) (handle: byte[]) : Result<NameEntry[], string> =
    let id = nextId client
    match roundTrip client id (ReadDir (id, handle)) with
    | Error e -> Error e
    | Ok (Name (_, entries)) ->
        if entries.Length = 0 then Error "SFTP server returned empty name batch without EOF"
        else Ok entries
    | Ok (Status (_, st)) when st.Code = SSH_FX_EOF -> Ok [||]
    | Ok (Status (_, st)) -> Error (formatStatusError st)
    | Ok _ -> Error "SFTP expected SSH_FXP_NAME or SSH_FXP_STATUS"

let stat (client: Client) (path: string) : Result<FileAttrs, string> =
    let id = nextId client
    match roundTrip client id (Stat (id, path)) with
    | Error e -> Error e
    | Ok reply -> expectAttrs reply

let lstat (client: Client) (path: string) : Result<FileAttrs, string> =
    let id = nextId client
    match roundTrip client id (Lstat (id, path)) with
    | Error e -> Error e
    | Ok reply -> expectAttrs reply

/// Stat an open handle. The server may omit fields; check hasSize / hasPermissions.
let fstat (client: Client) (handle: byte[]) : Result<FileAttrs, string> =
    let id = nextId client
    match roundTrip client id (Fstat (id, handle)) with
    | Error e -> Error e
    | Ok reply -> expectAttrs reply

let mkdir (client: Client) (path: string) (attrs: FileAttrs) : Result<unit, string> =
    let id = nextId client
    match roundTrip client id (Mkdir (id, path, attrs)) with
    | Error e -> Error e
    | Ok reply -> expectOkStatus reply

let remove (client: Client) (path: string) : Result<unit, string> =
    let id = nextId client
    match roundTrip client id (Remove (id, path)) with
    | Error e -> Error e
    | Ok reply -> expectOkStatus reply

let rmdir (client: Client) (path: string) : Result<unit, string> =
    let id = nextId client
    match roundTrip client id (Rmdir (id, path)) with
    | Error e -> Error e
    | Ok reply -> expectOkStatus reply

let rename (client: Client) (oldPath: string) (newPath: string) : Result<unit, string> =
    let id = nextId client
    match roundTrip client id (Rename (id, oldPath, newPath)) with
    | Error e -> Error e
    | Ok reply -> expectOkStatus reply

// Largest byte[] length readAll may assemble (host array limit, below int max).
[<Literal>]
let private maxReadAllBytes = 0x7FFFFFC7L

/// Open, read entire file up to maxBytes (failing cleanly if larger), and close handle.
let readAll (client: Client) (path: string) (maxBytes: int64) : Result<byte[], string> =
    if maxBytes < 0L then Error "SFTP negative maxBytes"
    else
        match openFile client path SSH_FXF_READ emptyAttrs with
        | Error e -> Error e
        | Ok handle ->
            let mutable cap = 256
            let mutable buf = Array.zeroCreate<byte> cap
            let mutable total = 0L
            let mutable offset = 0UL
            let mutable doneRead = false
            let mutable err : string option = None
            while not doneRead && err = None do
                match readChunk client handle offset (uint32 maxReadChunk) with
                | Error e -> err <- Some e
                | Ok chunk ->
                    if chunk.Length = 0 then doneRead <- true
                    elif int64 chunk.Length > maxBytes - total then
                        err <- Some "SFTP file exceeds maxBytes limit"
                    elif int64 chunk.Length > maxReadAllBytes - total then
                        err <- Some "SFTP file exceeds maximum buffer size"
                    else
                        let newTotal = int (total + int64 chunk.Length)
                        if newTotal > cap then
                            while cap < newTotal do
                                cap <- if cap > 0x3FFFFFFF then int maxReadAllBytes else cap * 2
                            let grown = Array.zeroCreate<byte> cap
                            copyBytes buf 0 grown 0 (int total)
                            buf <- grown
                        copyBytes chunk 0 buf (int total) chunk.Length
                        total <- total + int64 chunk.Length
                        offset <- offset + uint64 chunk.Length
            let closeRes = closeHandle client handle
            match err with
            | Some e -> Error e
            | None ->
                match closeRes with
                | Error e -> Error e
                | Ok () ->
                    let out = Array.zeroCreate<byte> (int total)
                    copyBytes buf 0 out 0 (int total)
                    Ok out

/// Open (create/truncate), write entire buffer in bounded chunks, and close handle.
let writeAll (client: Client) (path: string) (data: byte[]) : Result<unit, string> =
    let flags = SSH_FXF_WRITE ||| SSH_FXF_CREAT ||| SSH_FXF_TRUNC
    match openFile client path flags emptyAttrs with
    | Error e -> Error e
    | Ok handle ->
        let mutable off = 0
        let mutable err : string option = None
        while err = None && off < data.Length do
            let n =
                let rem = data.Length - off
                if rem > maxWriteChunk then maxWriteChunk else rem
            match writeChunk client handle (uint64 off) data off n with
            | Error e -> err <- Some e
            | Ok () -> off <- off + n
        let closeRes = closeHandle client handle
        match err with
        | Some e -> Error e
        | None -> closeRes

/// Open directory, read all batches until EOF, and close handle.
let listDir (client: Client) (path: string) : Result<NameEntry[], string> =
    match openDir client path with
    | Error e -> Error e
    | Ok handle ->
        let mutable cap = 16
        let mutable out = Array.zeroCreate<NameEntry> cap
        let mutable count = 0
        let mutable doneList = false
        let mutable err : string option = None
        while not doneList && err = None do
            match readDir client handle with
            | Error e -> err <- Some e
            | Ok batch ->
                if batch.Length = 0 then doneList <- true
                elif count + batch.Length > maxNameEntries then
                    err <- Some "SFTP directory exceeds maximum entry count"
                else
                    if count + batch.Length > cap then
                        while cap < count + batch.Length do cap <- cap * 2
                        let grown = Array.zeroCreate<NameEntry> cap
                        for i = 0 to count - 1 do grown.[i] <- out.[i]
                        out <- grown
                    for i = 0 to batch.Length - 1 do
                        out.[count] <- batch.[i]
                        count <- count + 1
        let closeRes = closeHandle client handle
        match err with
        | Some e -> Error e
        | None ->
            match closeRes with
            | Error e -> Error e
            | Ok () ->
                let trimmed = Array.zeroCreate<NameEntry> count
                for i = 0 to count - 1 do trimmed.[i] <- out.[i]
                Ok trimmed
