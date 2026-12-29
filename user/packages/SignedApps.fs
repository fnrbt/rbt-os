module SignedApps

// The signed catalog of apps that an OS generation authorizes to run.
//
// The catalog is the single asset apps.bin of the data package rbt-apps, whose
// version is the first 24 hex digits of the catalog's SHA-256. It pins each app
// package by exact name, version and digest, in display order. This module only
// defines the format: a catalog has authority only if it comes from an
// authenticated generation, or matches a digest from one.
//
// Canonical encoding; integers are unsigned little-endian and text is ASCII:
//
//   4  "RBA1"
//   1  app count, 1..maxApps
//   then for each app, in order:
//     1  id length, then the id, which is also the package name
//     1  version length, then the package version
//     64 package digest, lowercase hex
//     1  label length, then the label
//     2  width
//     2  height
//     1  flags: bit 0 for a monospaced font rather than a sans one, bit 1 for a
//        render request; the other bits must be 0
//
// Nothing may follow the last app. Each valid catalog has exactly one encoding.
//
// A render request only records that the app asks for GPU rendering. It is signed
// with the rest, but grants nothing: policy belongs to whoever reads it.

[<Literal>]
let maxApps = 6

/// The package that holds the catalog, and its single asset.
[<Literal>]
let packageName = "rbt-apps"
[<Literal>]
let assetName = "apps.bin"

/// The single asset and entrypoint of every app package: an RBP1 bundle.
[<Literal>]
let appAsset = "app.rbo"
[<Literal>]
let maxAppBytes = 8388608 // 8 MiB

[<Literal>]
let maxIdLength = 56
[<Literal>]
let maxLabelLength = 32
[<Literal>]
let minWidth = 240
[<Literal>]
let maxWidth = 1280
[<Literal>]
let minHeight = 180
[<Literal>]
let maxHeight = 800

/// Sizes of the smallest and largest valid catalog.
[<Literal>]
let minCatalogBytes = 80 // 5 + 75
[<Literal>]
let maxCatalogBytes = 1157 // 5 + 6 * 192

[<Literal>]
let private Magic = "RBA1"
[<Literal>]
let private HeaderBytes = 5
[<Literal>]
let private DigestLength = 64
/// The bytes of an app besides its id, version and label.
[<Literal>]
let private FixedAppBytes = 72
[<Literal>]
let private VersionLength = 24
[<Literal>]
let private MonoFlag = 1
[<Literal>]
let private RenderFlag = 2

type App = {
    /// Its name is the app's id.
    Package: Packages.PackageRef
    Label: string
    Width: int
    Height: int
    Mono: bool
    /// The app asks for GPU rendering. A request only, never a grant.
    Render: bool
}

// ---- Validation -------------------------------------------------------------

let private isAlphanumeric (c: int) : bool =
    (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122)

/// 1..56 ASCII letters, digits, '-' and '_', starting with a letter or digit.
/// Names starting with "rbt-" are reserved for the system.
let isValidId (id: string) : bool =
    if isNull id || id.Length < 1 || id.Length > maxIdLength then false
    elif not (isAlphanumeric (int id.[0])) then false
    elif id.Length >= 4 && id.Substring(0, 4) = "rbt-" then false
    else
        let mutable ok = true
        let mutable i = 1
        while ok && i < id.Length do
            let c = int id.[i]
            if not (isAlphanumeric c || c = 45 || c = 95) then ok <- false
            i <- i + 1
        ok

/// 1..32 printable ASCII characters other than ':'.
let isValidLabel (label: string) : bool =
    if isNull label || label.Length < 1 || label.Length > maxLabelLength then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < label.Length do
            let c = int label.[i]
            if c < 32 || c > 126 || c = 58 then ok <- false
            i <- i + 1
        ok

let isValidSize (width: int) (height: int) : bool =
    width >= minWidth && width <= maxWidth && height >= minHeight && height <= maxHeight

let private isValidApp (app: App) : bool =
    isValidId app.Package.Name
    && Packages.isValidRef app.Package
    && isValidLabel app.Label
    && isValidSize app.Width app.Height

/// 1..maxApps valid apps with distinct ids.
let isValid (apps: App[]) : bool =
    if isNull apps || apps.Length < 1 || apps.Length > maxApps then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < apps.Length do
            if not (isValidApp apps.[i]) then ok <- false
            else
                let mutable j = 0
                while j < i do
                    if apps.[j].Package.Name = apps.[i].Package.Name then ok <- false
                    j <- j + 1
            i <- i + 1
        ok

// ---- Encoding ---------------------------------------------------------------

// Each put function returns the next offset.

let private putByte (buf: byte[]) (pos: int) (value: int) : int =
    buf.[pos] <- byte (value &&& 0xFF)
    pos + 1

let private putUInt16 (buf: byte[]) (pos: int) (value: int) : int =
    putByte buf (putByte buf pos value) (value >>> 8)

let private putText (buf: byte[]) (pos: int) (text: string) : int =
    let mutable i = 0
    while i < text.Length do
        buf.[pos + i] <- byte (int text.[i])
        i <- i + 1
    pos + text.Length

let private putShortText (buf: byte[]) (pos: int) (text: string) : int =
    putText buf (putByte buf pos text.Length) text

/// The canonical catalog of `apps`, or None if they are not valid.
let encode (apps: App[]) : byte[] option =
    if not (isValid apps) then None
    else
        let mutable size = HeaderBytes
        let mutable i = 0
        while i < apps.Length do
            let app = apps.[i]
            size <- size + FixedAppBytes + app.Package.Name.Length + app.Package.Version.Length + app.Label.Length
            i <- i + 1
        let buf = Array.zeroCreate<byte> size
        let mutable pos = putText buf 0 Magic
        pos <- putByte buf pos apps.Length
        i <- 0
        while i < apps.Length do
            let app = apps.[i]
            pos <- putShortText buf pos app.Package.Name
            pos <- putShortText buf pos app.Package.Version
            pos <- putText buf pos app.Package.DigestHex
            pos <- putShortText buf pos app.Label
            pos <- putUInt16 buf pos app.Width
            pos <- putUInt16 buf pos app.Height
            pos <- putByte buf pos ((if app.Mono then MonoFlag else 0) ||| (if app.Render then RenderFlag else 0))
            i <- i + 1
        Some buf

/// Lowercase hex SHA-256 of the canonical catalog, which covers every field and
/// the order. "" if `apps` are not valid.
let digest (apps: App[]) : string =
    match encode apps with
    | Some bytes -> Packages.sha256Hex bytes
    | None -> ""

/// The version that the catalog package of `apps` must have. "" if `apps` are not
/// valid.
let version (apps: App[]) : string =
    let hex = digest apps
    if hex = "" then "" else hex.Substring(0, VersionLength)

// ---- Decoding ---------------------------------------------------------------

/// Bounds-checked cursor. After a failure Good stays false and reads yield 0 or "".
type private Reader = {
    Raw: byte[]
    mutable Pos: int
    mutable Good: bool
}

let private getByte (r: Reader) : int =
    if not r.Good || r.Pos >= r.Raw.Length then
        r.Good <- false
        0
    else
        let value = int r.Raw.[r.Pos]
        r.Pos <- r.Pos + 1
        value

let private getUInt16 (r: Reader) : int =
    let low = getByte r
    let high = getByte r
    low ||| (high <<< 8)

let private getText (r: Reader) (length: int) : string =
    if not r.Good || length > r.Raw.Length - r.Pos then
        r.Good <- false
        ""
    else
        let mutable text = ""
        let mutable i = 0
        while i < length do
            text <- text + string (char (int r.Raw.[r.Pos + i]))
            i <- i + 1
        r.Pos <- r.Pos + length
        text

let private getShortText (r: Reader) : string =
    let length = getByte r
    getText r length

let private getApp (r: Reader) : App =
    let name = getShortText r
    let packageVersion = getShortText r
    let digestHex = getText r DigestLength
    let label = getShortText r
    let width = getUInt16 r
    let height = getUInt16 r
    let flags = getByte r
    if flags > (MonoFlag ||| RenderFlag) then r.Good <- false
    let package : Packages.PackageRef = { Name = name; Version = packageVersion; DigestHex = digestHex }
    { Package = package
      Label = label
      Width = width
      Height = height
      Mono = (flags &&& MonoFlag) <> 0
      Render = (flags &&& RenderFlag) <> 0 }

/// The apps of a canonical catalog. None for anything else.
let decode (raw: byte[]) : App[] option =
    if isNull raw || raw.Length < minCatalogBytes || raw.Length > maxCatalogBytes then None
    else
        let r : Reader = { Raw = raw; Pos = 0; Good = true }
        let magic = getText r Magic.Length
        let count = getByte r
        if not r.Good || magic <> Magic || count < 1 || count > maxApps then None
        else
            let apps = Array.zeroCreate<App> count
            let mutable i = 0
            while r.Good && i < count do
                apps.[i] <- getApp r
                i <- i + 1
            if r.Good && r.Pos = raw.Length && isValid apps then Some apps else None
