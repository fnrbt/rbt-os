module NtFileNames

// NT file names and extended attributes, as counted bytes from an untrusted
// client. Pure functions: no state, host calls or exceptions. Names are UTF-16LE
// and are never normalized. An unpaired surrogate is an ordinary code unit.

[<Literal>]
let private ObjectNameInvalid = 0xC0000033u
[<Literal>]
let private NameTooLong = 0xC0000106u
[<Literal>]
let private InvalidEaName = 0x80000013u
[<Literal>]
let private EaListInconsistent = 0x80000014u
[<Literal>]
let private EaTooLarge = 0xC0000050u
[<Literal>]
let private EaCorrupt = 0xC0000053u

// ---------------------------------------------------------------------------
// Case folding
// ---------------------------------------------------------------------------

// Simple uppercase mappings of Unicode 16.0.0 (UnicodeData.txt field 12) for the
// BMP, as sorted ranges: first; last; delta; stride. Names are compared on disk
// under this table, so changing it can make stored names collide: keep it frozen.
let private upperRanges : int[] = [|
    0x0061; 0x007A; -32; 1; 0x00B5; 0x00B5; 743; 1; 0x00E0; 0x00F6; -32; 1; 0x00F8; 0x00FE; -32; 1;
    0x00FF; 0x00FF; 121; 1; 0x0101; 0x012F; -1; 2; 0x0131; 0x0131; -232; 1; 0x0133; 0x0137; -1; 2;
    0x013A; 0x0148; -1; 2; 0x014B; 0x0177; -1; 2; 0x017A; 0x017E; -1; 2; 0x017F; 0x017F; -300; 1;
    0x0180; 0x0180; 195; 1; 0x0183; 0x0185; -1; 2; 0x0188; 0x0188; -1; 1; 0x018C; 0x018C; -1; 1;
    0x0192; 0x0192; -1; 1; 0x0195; 0x0195; 97; 1; 0x0199; 0x0199; -1; 1; 0x019A; 0x019A; 163; 1;
    0x019B; 0x019B; 42561; 1; 0x019E; 0x019E; 130; 1; 0x01A1; 0x01A5; -1; 2; 0x01A8; 0x01A8; -1; 1;
    0x01AD; 0x01AD; -1; 1; 0x01B0; 0x01B0; -1; 1; 0x01B4; 0x01B6; -1; 2; 0x01B9; 0x01B9; -1; 1;
    0x01BD; 0x01BD; -1; 1; 0x01BF; 0x01BF; 56; 1; 0x01C5; 0x01C5; -1; 1; 0x01C6; 0x01C6; -2; 1;
    0x01C8; 0x01C8; -1; 1; 0x01C9; 0x01C9; -2; 1; 0x01CB; 0x01CB; -1; 1; 0x01CC; 0x01CC; -2; 1;
    0x01CE; 0x01DC; -1; 2; 0x01DD; 0x01DD; -79; 1; 0x01DF; 0x01EF; -1; 2; 0x01F2; 0x01F2; -1; 1;
    0x01F3; 0x01F3; -2; 1; 0x01F5; 0x01F5; -1; 1; 0x01F9; 0x021F; -1; 2; 0x0223; 0x0233; -1; 2;
    0x023C; 0x023C; -1; 1; 0x023F; 0x0240; 10815; 1; 0x0242; 0x0242; -1; 1; 0x0247; 0x024F; -1; 2;
    0x0250; 0x0250; 10783; 1; 0x0251; 0x0251; 10780; 1; 0x0252; 0x0252; 10782; 1; 0x0253; 0x0253; -210; 1;
    0x0254; 0x0254; -206; 1; 0x0256; 0x0257; -205; 1; 0x0259; 0x0259; -202; 1; 0x025B; 0x025B; -203; 1;
    0x025C; 0x025C; 42319; 1; 0x0260; 0x0260; -205; 1; 0x0261; 0x0261; 42315; 1; 0x0263; 0x0263; -207; 1;
    0x0264; 0x0264; 42343; 1; 0x0265; 0x0265; 42280; 1; 0x0266; 0x0266; 42308; 1; 0x0268; 0x0268; -209; 1;
    0x0269; 0x0269; -211; 1; 0x026A; 0x026A; 42308; 1; 0x026B; 0x026B; 10743; 1; 0x026C; 0x026C; 42305; 1;
    0x026F; 0x026F; -211; 1; 0x0271; 0x0271; 10749; 1; 0x0272; 0x0272; -213; 1; 0x0275; 0x0275; -214; 1;
    0x027D; 0x027D; 10727; 1; 0x0280; 0x0280; -218; 1; 0x0282; 0x0282; 42307; 1; 0x0283; 0x0283; -218; 1;
    0x0287; 0x0287; 42282; 1; 0x0288; 0x0288; -218; 1; 0x0289; 0x0289; -69; 1; 0x028A; 0x028B; -217; 1;
    0x028C; 0x028C; -71; 1; 0x0292; 0x0292; -219; 1; 0x029D; 0x029D; 42261; 1; 0x029E; 0x029E; 42258; 1;
    0x0345; 0x0345; 84; 1; 0x0371; 0x0373; -1; 2; 0x0377; 0x0377; -1; 1; 0x037B; 0x037D; 130; 1;
    0x03AC; 0x03AC; -38; 1; 0x03AD; 0x03AF; -37; 1; 0x03B1; 0x03C1; -32; 1; 0x03C2; 0x03C2; -31; 1;
    0x03C3; 0x03CB; -32; 1; 0x03CC; 0x03CC; -64; 1; 0x03CD; 0x03CE; -63; 1; 0x03D0; 0x03D0; -62; 1;
    0x03D1; 0x03D1; -57; 1; 0x03D5; 0x03D5; -47; 1; 0x03D6; 0x03D6; -54; 1; 0x03D7; 0x03D7; -8; 1;
    0x03D9; 0x03EF; -1; 2; 0x03F0; 0x03F0; -86; 1; 0x03F1; 0x03F1; -80; 1; 0x03F2; 0x03F2; 7; 1;
    0x03F3; 0x03F3; -116; 1; 0x03F5; 0x03F5; -96; 1; 0x03F8; 0x03F8; -1; 1; 0x03FB; 0x03FB; -1; 1;
    0x0430; 0x044F; -32; 1; 0x0450; 0x045F; -80; 1; 0x0461; 0x0481; -1; 2; 0x048B; 0x04BF; -1; 2;
    0x04C2; 0x04CE; -1; 2; 0x04CF; 0x04CF; -15; 1; 0x04D1; 0x052F; -1; 2; 0x0561; 0x0586; -48; 1;
    0x10D0; 0x10FA; 3008; 1; 0x10FD; 0x10FF; 3008; 1; 0x13F8; 0x13FD; -8; 1; 0x1C80; 0x1C80; -6254; 1;
    0x1C81; 0x1C81; -6253; 1; 0x1C82; 0x1C82; -6244; 1; 0x1C83; 0x1C84; -6242; 1; 0x1C85; 0x1C85; -6243; 1;
    0x1C86; 0x1C86; -6236; 1; 0x1C87; 0x1C87; -6181; 1; 0x1C88; 0x1C88; 35266; 1; 0x1C8A; 0x1C8A; -1; 1;
    0x1D79; 0x1D79; 35332; 1; 0x1D7D; 0x1D7D; 3814; 1; 0x1D8E; 0x1D8E; 35384; 1; 0x1E01; 0x1E95; -1; 2;
    0x1E9B; 0x1E9B; -59; 1; 0x1EA1; 0x1EFF; -1; 2; 0x1F00; 0x1F07; 8; 1; 0x1F10; 0x1F15; 8; 1;
    0x1F20; 0x1F27; 8; 1; 0x1F30; 0x1F37; 8; 1; 0x1F40; 0x1F45; 8; 1; 0x1F51; 0x1F57; 8; 2;
    0x1F60; 0x1F67; 8; 1; 0x1F70; 0x1F71; 74; 1; 0x1F72; 0x1F75; 86; 1; 0x1F76; 0x1F77; 100; 1;
    0x1F78; 0x1F79; 128; 1; 0x1F7A; 0x1F7B; 112; 1; 0x1F7C; 0x1F7D; 126; 1; 0x1F80; 0x1F87; 8; 1;
    0x1F90; 0x1F97; 8; 1; 0x1FA0; 0x1FA7; 8; 1; 0x1FB0; 0x1FB1; 8; 1; 0x1FB3; 0x1FB3; 9; 1;
    0x1FBE; 0x1FBE; -7205; 1; 0x1FC3; 0x1FC3; 9; 1; 0x1FD0; 0x1FD1; 8; 1; 0x1FE0; 0x1FE1; 8; 1;
    0x1FE5; 0x1FE5; 7; 1; 0x1FF3; 0x1FF3; 9; 1; 0x214E; 0x214E; -28; 1; 0x2170; 0x217F; -16; 1;
    0x2184; 0x2184; -1; 1; 0x24D0; 0x24E9; -26; 1; 0x2C30; 0x2C5F; -48; 1; 0x2C61; 0x2C61; -1; 1;
    0x2C65; 0x2C65; -10795; 1; 0x2C66; 0x2C66; -10792; 1; 0x2C68; 0x2C6C; -1; 2; 0x2C73; 0x2C73; -1; 1;
    0x2C76; 0x2C76; -1; 1; 0x2C81; 0x2CE3; -1; 2; 0x2CEC; 0x2CEE; -1; 2; 0x2CF3; 0x2CF3; -1; 1;
    0x2D00; 0x2D25; -7264; 1; 0x2D27; 0x2D27; -7264; 1; 0x2D2D; 0x2D2D; -7264; 1; 0xA641; 0xA66D; -1; 2;
    0xA681; 0xA69B; -1; 2; 0xA723; 0xA72F; -1; 2; 0xA733; 0xA76F; -1; 2; 0xA77A; 0xA77C; -1; 2;
    0xA77F; 0xA787; -1; 2; 0xA78C; 0xA78C; -1; 1; 0xA791; 0xA793; -1; 2; 0xA794; 0xA794; 48; 1;
    0xA797; 0xA7A9; -1; 2; 0xA7B5; 0xA7C3; -1; 2; 0xA7C8; 0xA7CA; -1; 2; 0xA7CD; 0xA7CD; -1; 1;
    0xA7D1; 0xA7D1; -1; 1; 0xA7D7; 0xA7DB; -1; 2; 0xA7F6; 0xA7F6; -1; 1; 0xAB53; 0xAB53; -928; 1;
    0xAB70; 0xABBF; -38864; 1; 0xFF41; 0xFF5A; -32; 1
|]

let private upperUnit (c: int) : int =
    if c < 0x80 then (if c >= 0x61 && c <= 0x7A then c - 32 else c)
    else
        // Find the last range which starts at or before c. The first starts at 0x61.
        let mutable low = 0
        let mutable high = upperRanges.Length / 4 - 1
        while low < high do
            let middle = (low + high + 1) / 2
            if upperRanges.[middle * 4] <= c then low <- middle else high <- middle - 1
        let r = low * 4
        if c <= upperRanges.[r + 1] && (c - upperRanges.[r]) % upperRanges.[r + 3] = 0
        then c + upperRanges.[r + 2]
        else c

let private unitAt (b: byte[]) (index: int) : int =
    int b.[2 * index] ||| (int b.[2 * index + 1] <<< 8)

/// Uppercase each UTF-16LE code unit. The length never changes; the last byte
/// of an odd length is copied. Two names match without case if their folds do.
let fold (name: byte[]) : byte[] =
    let folded = Array.zeroCreate<byte> name.Length
    let units = name.Length / 2
    for i = 0 to units - 1 do
        let c = upperUnit (unitAt name i)
        folded.[2 * i] <- byte (c &&& 255)
        folded.[2 * i + 1] <- byte (c >>> 8)
    if units * 2 < name.Length then folded.[name.Length - 1] <- name.[name.Length - 1]
    folded

/// Exact byte equality.
let same (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        while i < a.Length && a.[i] = b.[i] do i <- i + 1
        i = a.Length

// ---------------------------------------------------------------------------
// Paths
// ---------------------------------------------------------------------------

/// Parts and Stream keep their original case.
/// Absolute: a leading backslash. Trailing: a backslash after the last part, so
///   the target must be a directory. The root "\" itself is not Trailing.
/// ExplicitStream: a colon was present. Stream is then empty for "::$DATA", the
///   default stream. With no Parts, the stream is of the directory or file to
///   which the path is relative, or of the root.
type Path = {
    Absolute: bool
    Parts: byte[][]
    Stream: byte[]
    ExplicitStream: bool
    Trailing: bool
}

[<Literal>]
let private MaxUnits = 255

// The longest even length of a UNICODE_STRING.
[<Literal>]
let private MaxPathBytes = 65534

// Not a control, nor any of " * / : < > ? \ |
let private legalUnit (c: int) : bool =
    c >= 32 && c <> 34 && c <> 42 && c <> 47 && c <> 58 && c <> 60 &&
    c <> 62 && c <> 63 && c <> 92 && c <> 124

// Whether units [start, finish) are one file or stream name.
let private validName (path: byte[]) (start: int) (finish: int) : bool =
    let length = finish - start
    let mutable ok = length >= 1 && length <= MaxUnits
    let mutable i = start
    while ok && i < finish do
        ok <- legalUnit (unitAt path i)
        i <- i + 1
    let dots =
        ok && unitAt path start = 46 && (length = 1 || (length = 2 && unitAt path (start + 1) = 46))
    ok && not dots

// The first index in [start, finish) of a code unit, or finish.
let private find (path: byte[]) (start: int) (finish: int) (c: int) : int =
    let mutable i = start
    while i < finish && unitAt path i <> c do i <- i + 1
    i

// Whether units [start, finish) are "$DATA" in any ASCII case.
let private isDataType (path: byte[]) (start: int) (finish: int) : bool =
    finish - start = 5 && unitAt path start = 36 &&
    (unitAt path (start + 1) ||| 32) = 100 && (unitAt path (start + 2) ||| 32) = 97 &&
    (unitAt path (start + 3) ||| 32) = 116 && (unitAt path (start + 4) ||| 32) = 97

let private slice (path: byte[]) (start: int) (finish: int) : byte[] =
    Array.sub path (2 * start) (2 * (finish - start))

/// Parse the counted UTF-16LE name of a create request.
let parse (path: byte[]) : Result<Path, uint32> =
    if path.Length > MaxPathBytes then Error NameTooLong
    elif path.Length % 2 <> 0 then Error ObjectNameInvalid
    else
        let units = path.Length / 2
        let absolute = units > 0 && unitAt path 0 = 92
        let start = if absolute then 1 else 0
        let trailing = units > start && unitAt path (units - 1) = 92
        let finish = if trailing then units - 1 else units

        // Everything from the first colon is the stream. A backslash there is
        // not legal in a name, so the colon must be in the last component.
        let colon = find path start finish 58
        let hasColon = colon < finish
        let nameEnd = find path (colon + 1) finish 58
        let mutable ok =
            if hasColon then
                not trailing &&
                (if nameEnd < finish then
                    isDataType path (nameEnd + 1) finish &&
                    (nameEnd = colon + 1 || validName path (colon + 1) nameEnd)
                 else validName path (colon + 1) nameEnd)
            else
                // "\\" has an empty component between its two backslashes.
                not trailing || finish > start

        let mutable count = 0
        let mutable from = start
        if colon > start then
            while ok && from <= colon do
                let next = find path from colon 92
                if validName path from next then count <- count + 1 else ok <- false
                from <- next + 1
        if not ok then Error ObjectNameInvalid
        else
            let parts = Array.init count (fun _ -> Array.zeroCreate<byte> 0)
            from <- start
            for i = 0 to count - 1 do
                let next = find path from colon 92
                parts.[i] <- slice path from next
                from <- next + 1
            let stream =
                if hasColon then slice path (colon + 1) nameEnd else Array.zeroCreate<byte> 0
            Ok { Absolute = absolute; Parts = parts; Stream = stream
                 ExplicitStream = hasColon; Trailing = trailing }

// ---------------------------------------------------------------------------
// Reparse points
// ---------------------------------------------------------------------------

// REPARSE_DATA_BUFFER, little endian:
//   u32 tag    u16 bytes after this header    u16 reserved
//   u16 offset and length of the substitute name, then of the print name
//   u32 flags, for a symbolic link only       the text the offsets point into

[<Literal>]
let private ReparseTagInvalid = 0xC0000276u
[<Literal>]
let private ReparseDataInvalid = 0xC0000278u
[<Literal>]
let private ReparseTagNotHandled = 0xC0000279u

[<Literal>]
let MountPointTag = 0xA0000003u
[<Literal>]
let SymlinkTag = 0xA000000Cu

[<Literal>]
let private MaxReparseBytes = 16384

/// Where a mount point or symbolic link leads: up so many directories, then down
/// through Names. It starts at the root of a scope if Rooted, and otherwise at
/// the directory which holds the link. A Rooted target never goes up.
type Reparse = { Tag: uint32; Rooted: bool; Up: int; Names: byte[][] }

let private get16 (b: byte[]) (at: int) : int = int b.[at] ||| (int b.[at + 1] <<< 8)

// Whether units [start, finish) are this many dots and nothing else.
let private isDots (path: byte[]) (start: int) (finish: int) (count: int) : bool =
    finish - start = count && unitAt path start = 46 && unitAt path (finish - 1) = 46

// The substitute name in units [start, last). Dots are resolved by name alone, as
// in NT. A drive, device or server is refused, since none of ? : and the empty
// name is legal in a component.
let private parseTarget (raw: byte[]) (start: int) (last: int) (tag: uint32) (relative: bool) : Result<Reparse, uint32> =
    let rooted = unitAt raw start = 92
    let mutable from = if rooted then start + 1 else start
    let finish = if last - 1 > from && unitAt raw (last - 1) = 92 then last - 1 else last
    let names = ResizeArray<byte[]>()
    let mutable up = 0
    let mutable ok = (rooted || relative) && (from = finish || unitAt raw (finish - 1) <> 92)
    while ok && from < finish do
        let next = find raw from finish 92
        if isDots raw from next 2 then
            if names.Count > 0 then names.RemoveAt (names.Count - 1)
            elif rooted then ok <- false
            else up <- up + 1
        elif not (isDots raw from next 1) then
            if validName raw from next then names.Add (slice raw from next) else ok <- false
        from <- next + 1
    if ok then Ok { Tag = tag; Rooted = rooted; Up = up; Names = names.ToArray () }
    else Error ReparseDataInvalid

/// Validate the buffer of a set-reparse request. Only mount points and symbolic
/// links are known, and their targets must be paths within one volume.
let parseReparse (raw: byte[]) : Result<Reparse, uint32> =
    if raw.Length < 8 || raw.Length > MaxReparseBytes || raw.Length <> 8 + get16 raw 4 then Error ReparseDataInvalid
    else
        let tag = uint32 (get16 raw 0) ||| (uint32 (get16 raw 2) <<< 16)
        let text = if tag = SymlinkTag then 20 else 16
        if tag <= 1u then Error ReparseTagInvalid
        elif tag <> MountPointTag && tag <> SymlinkTag then Error ReparseTagNotHandled
        elif raw.Length < text then Error ReparseDataInvalid
        else
            let room = raw.Length - text
            let at = get16 raw 8
            let size = get16 raw 10
            let shownAt = get16 raw 12
            let shown = get16 raw 14
            let flags = if tag = SymlinkTag then get16 raw 16 ||| (get16 raw 18 <<< 16) else 0
            let odd = ((at ||| size ||| shownAt ||| shown) &&& 1) <> 0
            if odd || size = 0 || at + size > room || shownAt + shown > room || (flags <> 0 && flags <> 1) then
                Error ReparseDataInvalid
            else parseTarget raw ((text + at) / 2) ((text + at + size) / 2) tag (flags = 1)

// ---------------------------------------------------------------------------
// Extended attributes
// ---------------------------------------------------------------------------

// FILE_FULL_EA_INFORMATION, little endian:
//   u32 offset of the next entry, or zero    u8 flags
//   u8 name length    u16 value length       name, NUL, value
// Each entry but the last is padded to four bytes. Only client data belongs in
// this list: a server must keep security descriptors and its own metadata out.

[<Literal>]
let private EaHeader = 8

// The smallest padded entry: a header and the NUL of an empty name.
[<Literal>]
let private MinEaStride = 12

[<Literal>]
let private NeedEa = 0x80

[<Literal>]
let private MaxEaName = 254

[<Literal>]
let private MaxEaBytes = 65535

let private eaNameLength (b: byte[]) (at: int) : int = int b.[at + 5]
let private eaValueLength (b: byte[]) (at: int) : int = int b.[at + 6] ||| (int b.[at + 7] <<< 8)
let private eaSize (b: byte[]) (at: int) : int = EaHeader + eaNameLength b at + 1 + eaValueLength b at
let private align4 (n: int) : int = (n + 3) &&& ~~~3

// More than the number of entries which can fit.
let private eaSlots (length: int) : int = length / MinEaStride + 1

// The checks of IoCheckEaBufferValidity, which ignores bytes after the last
// entry. Store the offset of each entry in starts, and return their number, or
// -1 for a malformed list. An empty buffer is an empty list.
let private walkEa (b: byte[]) (starts: int[]) : int =
    let mutable count = 0
    let mutable at = 0
    let mutable more = b.Length > 0
    while more do
        let left = b.Length - at
        if left < EaHeader || left < eaSize b at || b.[at + EaHeader + eaNameLength b at] <> 0uy then
            count <- -1
            more <- false
        else
            starts.[count] <- at
            count <- count + 1
            // An offset with its top bit set is negative, so never matches.
            let next = int b.[at] ||| (int b.[at + 1] <<< 8) |||
                       (int b.[at + 2] <<< 16) ||| (int b.[at + 3] <<< 24)
            if next = 0 then more <- false
            elif next <> align4 (eaSize b at) || next > left then
                count <- -1
                more <- false
            else at <- at + next
    count

let private upperAscii (c: byte) : byte =
    if c >= 97uy && c <= 122uy then c - 32uy else c

// ASCII, except controls and " * + , / : ; < = > ? [ \ ] |
let private legalEaByte (c: byte) : bool =
    let n = int c
    n >= 32 && n < 128 && n <> 34 && n <> 42 && n <> 43 && n <> 44 && n <> 47 &&
    not (n >= 58 && n <= 63) && not (n >= 91 && n <= 93) && n <> 124

let private validEa (b: byte[]) (at: int) : bool =
    let length = eaNameLength b at
    let flags = int b.[at + 4]
    let mutable ok = length >= 1 && length <= MaxEaName && (flags = 0 || flags = NeedEa)
    let mutable i = 0
    while ok && i < length do
        ok <- legalEaByte b.[at + EaHeader + i]
        i <- i + 1
    ok

let private allValidEa (b: byte[]) (starts: int[]) (count: int) : bool =
    let mutable i = 0
    while i < count && validEa b starts.[i] do i <- i + 1
    i = count

let private sameEaName (a: byte[]) (x: int) (b: byte[]) (y: int) : bool =
    let length = eaNameLength a x
    if length <> eaNameLength b y then false
    else
        let mutable i = 0
        while i < length &&
              upperAscii a.[x + EaHeader + i] = upperAscii b.[y + EaHeader + i] do i <- i + 1
        i = length

// Whether any entry from index first on has the name of the entry at x in a.
let private namedIn (a: byte[]) (x: int) (b: byte[]) (starts: int[]) (first: int) (count: int) : bool =
    let mutable i = first
    while i < count && not (sameEaName a x b starts.[i]) do i <- i + 1
    i < count

// Append the entry at x in a to output, whose last entry is at last (or -1) and
// ends at used. Padding is already zero. Return the new entry's offset.
let private appendEa (output: byte[]) (last: int) (used: int) (a: byte[]) (x: int) : int =
    let at = align4 used
    if last >= 0 then
        let next = at - last
        for i = 0 to 3 do output.[last + i] <- byte ((next >>> (8 * i)) &&& 255)
    let size = eaSize a x
    Array.blit a (x + 4) output (at + 4) (size - 4)
    for i = 0 to eaNameLength a x - 1 do
        output.[at + EaHeader + i] <- upperAscii a.[x + EaHeader + i]
    at

/// Apply a set-EA request to a stored list. An empty value removes its name. As
/// in NT, a replaced attribute moves to the end, and later entries win. The
/// result has uppercase names, zero padding between entries and none at the end.
/// A bad current list is EaCorrupt, whatever its fault. NT reports bad flags as
/// InvalidEaName. Neither argument is changed.
let mergeEa (current: byte[]) (patch: byte[]) : Result<byte[], uint32> =
    if current.Length > MaxEaBytes then Error EaCorrupt
    elif patch.Length > MaxEaBytes then Error EaTooLarge
    else
        let oldStarts = Array.zeroCreate<int> (eaSlots current.Length)
        let newStarts = Array.zeroCreate<int> (eaSlots patch.Length)
        let oldCount = walkEa current oldStarts
        let newCount = walkEa patch newStarts
        if oldCount < 0 || not (allValidEa current oldStarts oldCount) then Error EaCorrupt
        elif newCount < 0 then Error EaListInconsistent
        elif not (allValidEa patch newStarts newCount) then Error InvalidEaName
        else
            // An entry survives if it has a value and no later one has its name.
            // Both inputs are bounded, so this always fits.
            let output = Array.zeroCreate<byte> (align4 current.Length + patch.Length)
            let mutable last = -1
            let mutable used = 0
            for i = 0 to oldCount - 1 do
                let x = oldStarts.[i]
                if eaValueLength current x > 0 &&
                   not (namedIn current x current oldStarts (i + 1) oldCount) &&
                   not (namedIn current x patch newStarts 0 newCount) then
                    last <- appendEa output last used current x
                    used <- last + eaSize current x
            for i = 0 to newCount - 1 do
                let x = newStarts.[i]
                if eaValueLength patch x > 0 && not (namedIn patch x patch newStarts (i + 1) newCount) then
                    last <- appendEa output last used patch x
                    used <- last + eaSize patch x
            if used > MaxEaBytes then Error EaTooLarge else Ok (Array.sub output 0 used)

/// Whether any attribute has FILE_NEED_EA, so that a client which does not
/// understand EAs must be refused. The list should come from mergeEa; a
/// malformed one returns true, which refuses the client.
let needsEa (data: byte[]) : bool =
    let starts = Array.zeroCreate<int> (eaSlots data.Length)
    let count = walkEa data starts
    let mutable i = 0
    while i < count && (int data.[starts.[i] + 4] &&& NeedEa) = 0 do i <- i + 1
    count < 0 || i < count
