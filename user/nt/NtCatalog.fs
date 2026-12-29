module NtCatalog

// Boot parent only: fw_cfg has one shared cursor, and each package is a large
// allocation. Compile after hv_boot.fs. No state is kept here.
//
// harness/nt-host/engine/catalog.py writes the index, opt/fsc/home-nt:
//   "RNTC", u8 version = 1, u8 count (1-8), u16 zero
//   per package: u32 little-endian page count, u8 id length, u8 label length,
//                id bytes, label bytes
// The file ends with the last record. Package N is opt/fsc/home-nt-N.
// The host checks every image's digest before the launch. The boot parent
// trusts fw_cfg, so this module checks only framing, names and sizes.

[<Literal>]
let private IndexKey = "opt/fsc/home-nt"

[<Literal>]
let private MaxPackages = 8

[<Literal>]
let private HeaderBytes = 8

[<Literal>]
let private RecordBytes = 6

[<Literal>]
let private MaxText = 63

// HeaderBytes + MaxPackages * (RecordBytes + 2 * MaxText)
[<Literal>]
let private MaxIndexBytes = 1064

// The engine loader's image limit: 64 MiB of pages and an eight-page header.
[<Literal>]
let private MaxPages = 16392

type private Package = { Id: string; Label: string; Pages: int }

let private at (data: byte[]) offset = int data.[offset]

// AppRunner allows neither ".." nor a final '.' in an app ID.
let private idValid (data: byte[]) start length =
    let mutable ok = length >= 1 && length <= MaxText
    let mutable i = 0
    while ok && i < length do
        let c = at data (start + i)
        let letter = c >= 97 && c <= 122
        let dot = (c = 46 && i + 1 < length && at data (start + i + 1) <> 46)
        ok <- letter || (i > 0 && ((c >= 48 && c <= 57) || c = 45 || dot))
        i <- i + 1
    ok

let private labelValid (data: byte[]) start length =
    let mutable ok = length >= 1 && length <= MaxText
    let mutable i = 0
    while ok && i < length do
        let c = at data (start + i)
        ok <- c >= 32 && c <= 126
        i <- i + 1
    ok

let private text (data: byte[]) start length : string =
    System.String(Array.init length (fun i -> char (at data (start + i))))

let private lower (c: char) : int =
    let n = int c
    if n >= 65 && n <= 90 then n + 32 else n

let private sameTitle (a: string) (b: string) : bool =
    let mutable same = (a.Length = b.Length)
    let mutable i = 0
    while same && i < a.Length do
        same <- (lower a.[i] = lower b.[i])
        i <- i + 1
    same

// RunnerMenu lists each package as its label and as "Fresh " + label.
let private ambiguous (a: string) (b: string) : bool =
    sameTitle a b || sameTitle a ("Fresh " + b) || sameTitle ("Fresh " + a) b

let private headerValid (data: byte[]) =
    data.Length >= HeaderBytes &&
    at data 0 = 0x52 && at data 1 = 0x4E && at data 2 = 0x54 && at data 3 = 0x43 &&
    at data 4 = 1 && at data 5 >= 1 && at data 5 <= MaxPackages &&
    at data 6 = 0 && at data 7 = 0

// An empty result means that the index is malformed: a valid one has a package.
let private parse (data: byte[]) : Package[] =
    if not (headerValid data) then [||]
    else
        let count = at data 5
        let packages = Array.init count (fun _ -> { Id = ""; Label = ""; Pages = 0 })
        let mutable ok = true
        let mutable offset = HeaderBytes
        let mutable n = 0
        while ok && n < count do
            if data.Length - offset < RecordBytes then ok <- false
            else
                // A page count with its top bit set is negative, so also invalid.
                let pages = at data offset ||| (at data (offset + 1) <<< 8) |||
                            (at data (offset + 2) <<< 16) ||| (at data (offset + 3) <<< 24)
                let idLength = at data (offset + 4)
                let labelLength = at data (offset + 5)
                let start = offset + RecordBytes
                if pages < 2 || pages > MaxPages ||
                   data.Length - start < idLength + labelLength ||
                   not (idValid data start idLength) ||
                   not (labelValid data (start + idLength) labelLength) then ok <- false
                else
                    let id = text data start idLength
                    let label = text data (start + idLength) labelLength
                    let mutable earlier = 0
                    while ok && earlier < n do
                        if packages.[earlier].Id = id || ambiguous packages.[earlier].Label label then ok <- false
                        earlier <- earlier + 1
                    packages.[n] <- { Id = id; Label = label; Pages = pages }
                    offset <- start + idLength + labelLength
            n <- n + 1
        if ok && offset = data.Length then packages else [||]

let private packageKey (index: int) : string = IndexKey + "-" + string index

/// Load every package, or none. The caller owns one reference to each returned
/// grant and must release it. An absent index is an ordinary empty catalog.
let load () : (string * string * FrozenBuf) array =
    let file = hvFwcfgFile IndexKey
    if file = 0L then [||]
    else
        let length = file >>> 16
        let packages =
            if length < int64 HeaderBytes || length > int64 MaxIndexBytes then [||]
            else
                // Finish with the shared cursor before the package reads move it.
                fwcfgSel (int (file &&& 0xFFFFL))
                parse (Array.init (int length) (fun _ -> byte (fwcfgByte ())))
        if packages.Length = 0 then
            putS "[NT] invalid package index\n"
            [||]
        else
            let grants = Array.init packages.Length (fun _ -> noFrozenBuf)
            let mutable ok = true
            let mutable n = 0
            while ok && n < packages.Length do
                let struct (media, size) = fwBootPages (packageKey n) (packages.[n].Pages * 1<pages>)
                // Store the grant first, so that a wrong size is released below.
                grants.[n] <- media
                if media = noFrozenBuf || int size <> packages.[n].Pages * int pageBytes then
                    putS "[NT] missing or invalid package "; putd n; nl ()
                    ok <- false
                n <- n + 1
            if ok then
                Array.init packages.Length (fun i -> ("nt:" + packages.[i].Id, packages.[i].Label, grants.[i]))
            else
                for i = 0 to grants.Length - 1 do bufFrozenRelease grants.[i]
                [||]
