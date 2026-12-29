/// The policy of rbtshell.dll: which requests are well formed enough to reach the broker.
///
/// This grants nothing. The provider (ShellActivation.fs) checks every target again, against its
/// grants. tests/targets.txt keeps the two grammars in step. Nothing allocates.
module RbtShell

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"

/// ../resources/transport.S
[<CompilerIntrinsic("win64:RbtResourceCall")>]
let private resource (service: int64) (op: int64) (buffer: int64) (length: int64) : int64 = failwith "intrinsic"

// HomeActivation.fs: a target of 1 to 1024 ASCII bytes, without a terminator.
let [<Literal>] ServiceShell = 2L
let [<Literal>] OpOpen = 1L
let [<Literal>] Opened = 0L // Every other result, of either sign, is a refusal.

let [<Literal>] MaxTarget = 1024L // The buffer in rbtshell.c.
let [<Literal>] MaxAppId = 128L
let [<Literal>] MaxFileName = 128L
let [<Literal>] MaxHost = 253L
let [<Literal>] MaxLabel = 63L
let [<Literal>] NoUi = 0x400L // SEE_MASK_FLAG_NO_UI

// Prefixes and the extension, as little-endian words.
let [<Literal>] AppScheme = 0x3A7070612D746272L // "rbt-app:"
let [<Literal>] WebScheme = 0x2F2F3A7370747468L // "https://"
let [<Literal>] Folder0 = 0x6D75636F445C3A43L // "C:\Docum"
let [<Literal>] Folder8 = 0x73746E65L // "ents"
let [<Literal>] Extension = 0x7478742EL // ".txt"

let private unit16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL
let private byte8 (address: int64) : int64 = int64 (ptrRead8 address) &&& 0xFFL
let private word32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL

let private isDigit (c: int64) : bool = c >= 0x30L && c <= 0x39L
let private isLower (c: int64) : bool = c >= 0x61L && c <= 0x7AL
let private isAlnum (c: int64) : bool = isDigit c || isLower c || (c >= 0x41L && c <= 0x5AL)

/// L"open" in any case. Stops at the first difference, so it never reads past a terminator.
let private isOpen (verb: int64) : bool =
    verb <> 0L
    && (unit16 verb ||| 0x20L) = 0x6FL
    && (unit16 (verb + 2L) ||| 0x20L) = 0x70L
    && (unit16 (verb + 4L) ||| 0x20L) = 0x65L
    && (unit16 (verb + 6L) ||| 0x20L) = 0x6EL
    && unit16 (verb + 8L) = 0L

/// Copy a terminated string as printable ASCII, reading each unit once: another thread may change
/// the original. The length, or -1.
let private copyTarget (source: int64) (buffer: int64) : int64 =
    let mutable length = 0L
    let mutable c = if source = 0L then -1L else unit16 source
    while c > 0L do
        if c < 0x20L || c > 0x7EL || length = MaxTarget then c <- -1L
        else
            ptrWrite8 (buffer + length) (int c)
            length <- length + 1L
            c <- unit16 (source + length * 2L)
    if c < 0L then -1L else length

/// Letters and digits, with single '.', '-' or '_' between them.
let private isAppId (first: int64) (last: int64) : bool =
    let mutable ok = last > first && last - first <= MaxAppId
    let mutable separated = true
    let mutable p = first
    while ok && p < last do
        let c = byte8 p
        if isAlnum c then separated <- false
        elif (c = 0x2EL || c = 0x2DL || c = 0x5FL) && not separated then separated <- true
        else ok <- false
        p <- p + 1L
    ok && not separated

/// Whether [first, last) names a DOS device. Windows ignores case, everything from the first dot
/// on, and spaces before it.
let private isDevice (first: int64) (last: int64) : bool =
    let mutable stop = first
    while stop < last && byte8 stop <> 0x2EL do stop <- stop + 1L
    while stop > first && byte8 (stop - 1L) = 0x20L do stop <- stop - 1L
    let size = stop - first
    if size <> 3L && size <> 4L then false
    else
        let name =
            (((byte8 first <<< 16) ||| (byte8 (first + 1L) <<< 8)) ||| byte8 (first + 2L)) ||| 0x202020L
        if size = 3L then
            // con, prn, aux, nul
            name = 0x636F6EL || name = 0x70726EL || name = 0x617578L || name = 0x6E756CL
        else
            // com and lpt with a digit
            (name = 0x636F6DL || name = 0x6C7074L) && isDigit (byte8 (first + 3L))

/// A file name with the extension .txt and no path.
let private isFileName (first: int64) (last: int64) : bool =
    let stem = last - 4L
    if stem <= first || last - first > MaxFileName || word32 stem <> Extension then false
    else
        let mutable ok = true
        // The previous character: a dot must follow and precede something other than a dot or space.
        let mutable previous = 0x2EL
        let mutable p = first
        while ok && p < stem do
            let c = byte8 p
            if c = 0x2EL then ok <- previous <> 0x2EL && previous <> 0x20L
            elif c = 0x20L then ok <- previous <> 0x2EL
            else ok <- isAlnum c || c = 0x2DL || c = 0x5FL || c = 0x28L || c = 0x29L
            previous <- c
            p <- p + 1L
        ok && previous <> 0x2EL && previous <> 0x20L && not (isDevice first stem)

/// The end of a lowercase DNS name of two or more labels that starts at first, or 0. The last
/// label starts with a letter, which excludes every form of IPv4 address.
let private hostEnd (first: int64) (last: int64) : int64 =
    let mutable ok = true
    let mutable labels = 0L
    let mutable start = first
    let mutable p = first
    while ok && p < last && byte8 p <> 0x2FL do
        let c = byte8 p
        if c = 0x2EL then
            ok <- p > start && p - start <= MaxLabel && byte8 (p - 1L) <> 0x2DL
            labels <- labels + 1L
            start <- p + 1L
        elif c = 0x2DL then ok <- p > start
        else ok <- isLower c || isDigit c
        p <- p + 1L
    if ok && labels > 0L && p < last && p > start && p - start <= MaxLabel && byte8 (p - 1L) <> 0x2DL
       && isLower (byte8 start) && p - first <= MaxHost then p
    else 0L

/// RFC 3986 pchar without '%': an escape could hide a separator or a dot segment.
let private isPathChar (c: int64) : bool =
    isAlnum c || c = 0x21L || c = 0x24L || (c >= 0x26L && c <= 0x2EL) || c = 0x3AL || c = 0x3BL || c = 0x3DL
    || c = 0x40L || c = 0x5FL || c = 0x7EL

/// A path from its first '/', without dot segments, and with an empty segment only at the end.
let private isPath (first: int64) (last: int64) : bool =
    let mutable ok = true
    let mutable start = first + 1L
    let mutable p = start
    while ok && p <= last do
        if p = last || byte8 p = 0x2FL then
            let size = p - start
            if size = 0L then ok <- p = last
            elif byte8 start = 0x2EL then ok <- size > 2L || (size = 2L && byte8 (start + 1L) <> 0x2EL)
            start <- p + 1L
        else ok <- isPathChar (byte8 p)
        p <- p + 1L
    ok

let private isTarget (s: int64) (length: int64) : bool =
    if length <= 8L then false
    else
        let last = s + length
        let head = ptrRead64 s
        if head = AppScheme then isAppId (s + 8L) last
        elif head = WebScheme then
            let path = hostEnd (s + 8L) last
            path <> 0L && isPath path last
        else
            head = Folder0 && length > 13L && word32 (s + 8L) = Folder8 && byte8 (s + 12L) = 0x5CL
            && isFileName (s + 13L) last

/// 1 if the broker opened the target, otherwise 0. `buffer` holds MaxTarget bytes.
[<UnmanagedCallersOnly(EntryPoint = "RbtShellRequest")>]
let request (verb: int64) (file: int64) (parameters: int64) (directory: int64) (mask: int64) (buffer: int64) : int64 =
    if parameters <> 0L || directory <> 0L || (mask <> 0L && mask <> NoUi) || not (isOpen verb) then 0L
    else
        let length = copyTarget file buffer
        if isTarget buffer length && resource ServiceShell OpOpen buffer length = Opened then 1L else 0L
