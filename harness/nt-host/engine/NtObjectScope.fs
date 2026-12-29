/// Which NT object names a grant may use, and where the leaf starts in each.
///
/// The one policy for named synchronization objects, private sections and their directories. The
/// caller captures the name first, handles anonymous objects itself, and looks the leaf up in the
/// grant's own directory, where OB decides about case. Nothing here allocates or keeps state.
module NtObjectScope

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"

let [<Literal>] Denied = -1L
let [<Literal>] MaxPrivate = 4095L // A client's private group is 1..4095.
let [<Literal>] MinShared = 4097L // A group its trusted parent shares with it is 4097..8191.
let [<Literal>] MaxShared = 8191L
let [<Literal>] MaxBytes = 65532L // The longest UNICODE_STRING that leaves room for a terminator.
let [<Literal>] MaxSession = 0xFFFFFFFFL
let [<Literal>] Separator = 0x5CL

// Lowercase UTF-16, as little-endian words.
let [<Literal>] Base0 = 0x0065007300610062L // "base"
let [<Literal>] Base1 = 0x0065006D0061006EL // "name"
let [<Literal>] Base2 = 0x006A0062006F0064L // "dobj"
let [<Literal>] Base3 = 0x0073007400630065L // "ects"
let [<Literal>] Sessions0 = 0x0073007300650073L // "sess"
let [<Literal>] Sessions1 = 0x0073006E006F0069L // "ions"
let [<Literal>] Global0 = 0x0062006F006C0067L // "glob"
let [<Literal>] Global1 = 0x006C0061L // "al"
let [<Literal>] Local0 = 0x00610063006F006CL // "loca"
let [<Literal>] Local1 = 0x6CL // "l"

let [<Literal>] BaseBytes = 34L // \BaseNamedObjects
let [<Literal>] SessionsBytes = 20L // \Sessions\ with both separators
let [<Literal>] MaxDigitBytes = 20L

let private isGrant (grant: int64) : bool =
    (grant >= 1L && grant <= MaxPrivate) || (grant >= MinShared && grant <= MaxShared)

let private unit16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL

// Setting bit 5 folds ASCII letters exactly, but it would also make '\' equal to '|'. These are
// therefore compared with letters only, and separators with unit16.
let private letters1 (address: int64) : int64 = unit16 address ||| 0x20L
let private letters2 (address: int64) : int64 =
    (int64 (ptrRead32 address) &&& 0xFFFFFFFFL) ||| 0x00200020L
let private letters4 (address: int64) : int64 = ptrRead64 address ||| 0x0020002000200020L

let private isSeparator (at: int64) (last: int64) : bool = at < last && unit16 at = Separator

let private isBase (at: int64) (last: int64) : bool =
    last - at >= BaseBytes
    && unit16 at = Separator
    && letters4 (at + 2L) = Base0
    && letters4 (at + 10L) = Base1
    && letters4 (at + 18L) = Base2
    && letters4 (at + 26L) = Base3

let private isSessions (at: int64) (last: int64) : bool =
    last - at >= SessionsBytes
    && unit16 at = Separator
    && letters4 (at + 2L) = Sessions0
    && letters4 (at + 10L) = Sessions1
    && unit16 (at + 18L) = Separator

/// The end of this session's number at first, or last if another number or none is there. Zeros
/// may pad it, as in policy_session. Ten digits cannot overflow, and an eleventh is left over,
/// where the caller needs a separator.
let private sessionEnd (first: int64) (last: int64) (session: int64) : int64 =
    let limit = if last - first > MaxDigitBytes then first + MaxDigitBytes else last
    let mutable value = 0L
    let mutable p = first
    let mutable digit = if p < limit then unit16 p - 0x30L else -1L
    while digit >= 0L && digit <= 9L do
        value <- value * 10L + digit
        p <- p + 2L
        digit <- if p < limit then unit16 p - 0x30L else -1L
    if p > first && value = session then p else last

/// The bytes of Global or Local at the given place, or 0. More of the component may follow.
let private aliasBytes (at: int64) (last: int64) : int64 =
    let room = last - at
    if room >= 12L && letters4 at = Global0 && letters2 (at + 8L) = Global1 then 12L
    elif room >= 10L && letters4 at = Local0 && letters1 (at + 8L) = Local1 then 10L
    else 0L

let private isLeaf (first: int64) (last: int64) : bool =
    let mutable ok = first < last
    let mutable p = first
    while ok && p < last do
        let c = unit16 p
        ok <- c <> 0L && c <> Separator
        p <- p + 2L
    ok

/// Resolve what follows the base directory: an alias if a directory is wanted, else one leaf,
/// which an alias may precede.
let private resolveTail (directory: int64) (address: int64) (first: int64) (last: int64) : int64 =
    let alias = aliasBytes first last
    if directory = 1L then
        if alias <> 0L && first + alias = last then last - address else Denied
    else
        let leaf =
            if alias <> 0L && isSeparator (first + alias) last then first + alias + 2L else first
        if isLeaf leaf last then leaf - address else Denied

/// The byte offset of the leaf in the captured UTF-16 name of `bytes` bytes at `address`, or -1.
/// The offset is `bytes` if the name is the grant's directory itself.
///
/// `grant` is the private or shared group whose directory is used. The caller vouches that the
/// client holds it.
/// `root` is 0 for an absolute name, or the group that owns the root directory. `directory` is 1
/// for a directory, 0 for a synchronization object or section. `session` is the caller's own.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="RbtResolveObjectName")>]
let resolveObjectName (grant: int64) (root: int64) (directory: int64)
                      (address: int64) (bytes: int64) (session: int64) : int64 =
    if not (isGrant grant) || (root <> 0L && root <> grant)
       || (directory <> 0L && directory <> 1L)
       || address = 0L || bytes <= 0L || bytes > MaxBytes || (bytes &&& 1L) <> 0L
       || session < 0L || session > MaxSession then Denied
    else
        let last = address + bytes
        if root <> 0L then resolveTail directory address address last
        else
            let start =
                if isSessions address last then sessionEnd (address + SessionsBytes) last session
                else address
            if not (isBase start last) then Denied
            else
                let stop = start + BaseBytes
                if stop = last then (if directory = 1L then bytes else Denied)
                elif isSeparator stop last then resolveTail directory address (stop + 2L) last
                else Denied
