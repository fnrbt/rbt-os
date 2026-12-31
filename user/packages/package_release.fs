module PackageRelease

// Signed package releases: one manifest pins a profile's complete closure.
//
// Manifest v1 (integers little-endian, text ASCII, no padding or trailing bytes):
//   "RBT-RELEASE:"  u32 version=1  i64 generation>0
//   u8 targetLen, target (profile ID)  u32 count (1..1024)
//   count * { u8 nameLen, name  u8 versionLen, version
//             64-byte lowercase digestHex  u32 blobLength }
// Entries are strictly ascending by ordinal name. The detached 64-byte signature
// covers every manifest byte. Remote layout: manifest, manifest.sig, objects/<digestHex>.
//
// A valid signature authenticates the release only; it grants no native-code trust.

[<Literal>]
let private Magic = "RBT-RELEASE:"

[<Literal>]
let private FormatVersion = 1

[<Literal>]
let private SignatureBytes = 64

[<Literal>]
let private MaxManifestBytes = 262144 // 256 KiB; the largest valid v1 manifest is smaller

[<Literal>]
let private MinObjectBytes = 24 // Packages blob header

[<Literal>]
let private MaxObjectBytes = 67108864 // 64 MiB

// These limits mirror the private limits in Packages.
[<Literal>]
let private MaxPackages = 1024

[<Literal>]
let private MaxTargetLen = 64

[<Literal>]
let private MaxNameLen = 64

[<Literal>]
let private MaxVersionLen = 32

[<Literal>]
let private DigestHexLen = 64

[<Literal>]
let private ObjectPrefix = "objects/"

type ReleaseError =
    | TransferFailed of string // relative path; fetch returned None
    | WrongLength of string    // relative path; oversized or not the exact length
    | BadSignature
    | InvalidManifest
    | WrongTarget
    | Replay                   // generation <= the profile's high-water mark
    | StoreError of Packages.PackageError

type Stats = {
    Generation: int64
    Downloaded: int     // objects fetched and imported
    Reused: int         // objects already verified in the store
    ObjectBytes: int64  // downloaded object bytes
    ManifestBytes: int  // manifest plus signature
}

type ReleaseResult =
    | Applied of Stats
    | Rejected of ReleaseError

type private Release = {
    Target: string
    ReleaseGen: int64
    Refs: Packages.PackageRef[]
    Lengths: int[]
}

// ---- Validation shared by encode and parse ---------------------------------

let private ordinalLess (a: string) (b: string) : bool =
    let limit = if a.Length < b.Length then a.Length else b.Length
    let mutable i = 0
    while i < limit && int a.[i] = int b.[i] do
        i <- i + 1
    if i < limit then int a.[i] < int b.[i] else a.Length < b.Length

let private validRelease (target: string) (generation: int64) (refs: Packages.PackageRef[]) (lengths: int[]) : bool =
    if generation < 1L || not (Packages.isValidProfileId target) then false
    elif isNull refs || isNull lengths || refs.Length <> lengths.Length then false
    elif refs.Length < 1 || refs.Length > MaxPackages then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < refs.Length do
            if not (Packages.isValidRef refs.[i]) then ok <- false
            elif lengths.[i] < MinObjectBytes || lengths.[i] > MaxObjectBytes then ok <- false
            elif i > 0 && not (ordinalLess refs.[i - 1].Name refs.[i].Name) then ok <- false
            i <- i + 1
        ok

// ---- Encoding ---------------------------------------------------------------

/// Write the low `width` bytes of `v`; returns the next offset.
let private putInt (buf: byte[]) (pos: int) (width: int) (v: int64) : int =
    let mutable i = 0
    while i < width do
        buf.[pos + i] <- byte (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1
    pos + width

let private putText (buf: byte[]) (pos: int) (s: string) : int =
    let mutable i = 0
    while i < s.Length do
        buf.[pos + i] <- byte (int s.[i])
        i <- i + 1
    pos + s.Length

let private putShortText (buf: byte[]) (pos: int) (s: string) : int =
    putText buf (putInt buf pos 1 (int64 s.Length)) s

/// Encode the exact bytes to sign. Returns None for invalid or unsorted input.
let encode (target: string) (generation: int64) (refs: Packages.PackageRef[]) (lengths: int[]) : byte[] option =
    if not (validRelease target generation refs lengths) then None
    else
        let mutable size = Magic.Length + 4 + 8 + 1 + target.Length + 4
        let mutable i = 0
        while i < refs.Length do
            size <- size + 1 + refs.[i].Name.Length + 1 + refs.[i].Version.Length + DigestHexLen + 4
            i <- i + 1
        let buf = Array.zeroCreate<byte> size
        let mutable pos = putText buf 0 Magic
        pos <- putInt buf pos 4 (int64 FormatVersion)
        pos <- putInt buf pos 8 generation
        pos <- putShortText buf pos target
        pos <- putInt buf pos 4 (int64 refs.Length)
        i <- 0
        while i < refs.Length do
            pos <- putShortText buf pos refs.[i].Name
            pos <- putShortText buf pos refs.[i].Version
            pos <- putText buf pos refs.[i].DigestHex
            pos <- putInt buf pos 4 (int64 lengths.[i])
            i <- i + 1
        Some buf

// ---- Parsing ----------------------------------------------------------------

/// Bounds-checked cursor. After a failure Good stays false and reads yield 0 or "".
type private Reader = {
    Raw: byte[]
    mutable Pos: int
    mutable Good: bool
}

/// Reserve `n` bytes; returns their offset, or -1 on failure.
let private advance (r: Reader) (n: int) : int =
    if n > r.Raw.Length - r.Pos then r.Good <- false
    if not r.Good then -1
    else
        let at = r.Pos
        r.Pos <- at + n
        at

let private getInt (r: Reader) (width: int) : int64 =
    let at = advance r width
    let mutable v = 0L
    if at >= 0 then
        let mutable i = width - 1
        while i >= 0 do
            v <- (v <<< 8) ||| int64 r.Raw.[at + i]
            i <- i - 1
    v

/// Read an unsigned field, checking its bound before narrowing to int.
let private getBounded (r: Reader) (width: int) (max: int) : int =
    let v = getInt r width
    if v > int64 max then
        r.Good <- false
        0
    else int v

let private getText (r: Reader) (len: int) : string =
    let at = advance r len
    let mutable s = ""
    if at >= 0 then
        let mutable i = 0
        while i < len do
            s <- s + string (char (int r.Raw.[at + i]))
            i <- i + 1
    s

let private parse (raw: byte[]) : Release option =
    let r : Reader = { Raw = raw; Pos = 0; Good = true }
    let magic = getText r Magic.Length
    let version = getBounded r 4 FormatVersion
    if not r.Good || magic <> Magic || version <> FormatVersion then None
    else
        let generation = getInt r 8
        let targetLen = getBounded r 1 MaxTargetLen
        let target = getText r targetLen
        let count = getBounded r 4 MaxPackages
        if not r.Good then None
        else
            let refs = Array.zeroCreate<Packages.PackageRef> count
            let lengths = Array.zeroCreate<int> count
            let mutable i = 0
            while r.Good && i < count do
                let nameLen = getBounded r 1 MaxNameLen
                let name = getText r nameLen
                let verLen = getBounded r 1 MaxVersionLen
                let ver = getText r verLen
                let digest = getText r DigestHexLen
                let entry : Packages.PackageRef = { Name = name; Version = ver; DigestHex = digest }
                refs.[i] <- entry
                lengths.[i] <- getBounded r 4 MaxObjectBytes
                i <- i + 1
            if not r.Good || r.Pos <> raw.Length then None
            elif not (validRelease target generation refs lengths) then None
            else
                let release : Release = { Target = target; ReleaseGen = generation; Refs = refs; Lengths = lengths }
                Some release

// ---- Pull -------------------------------------------------------------------

/// Import every absent object without activating anything. `Applied` here means
/// only that every object is installed and verified.
let private importObjects
    (store: Packages.PackageStore)
    (fetch: string -> int -> byte[] option)
    (release: Release)
    (manifestBytes: int)
    : ReleaseResult =
    let mutable err : ReleaseError option = None
    let mutable downloaded = 0
    let mutable reused = 0
    let mutable objectBytes = 0L
    let mutable i = 0
    while err.IsNone && i < release.Refs.Length do
        let pkg = release.Refs.[i]
        let length = release.Lengths.[i]
        match Packages.hasVerifiedBlob store pkg length with
        | Packages.Err e -> err <- Some (StoreError e)
        | Packages.Ok present ->
            if present then reused <- reused + 1
            else
                let path = ObjectPrefix + pkg.DigestHex
                match fetch path length with
                | None -> err <- Some (TransferFailed path)
                | Some raw ->
                    if raw.Length <> length then err <- Some (WrongLength path)
                    else
                        match Packages.importBlob store pkg raw with
                        | Packages.Err e -> err <- Some (StoreError e)
                        | Packages.Ok () ->
                            downloaded <- downloaded + 1
                            objectBytes <- objectBytes + int64 length
        i <- i + 1
    match err with
    | Some e -> Rejected e
    | None ->
        let stats : Stats = {
            Generation = release.ReleaseGen
            Downloaded = downloaded
            Reused = reused
            ObjectBytes = objectBytes
            ManifestBytes = manifestBytes
        }
        Applied stats

/// Import every absent object, then activate once. A failure leaves the active
/// closure untouched; objects already imported are reused by the next pull.
let private apply
    (store: Packages.PackageStore)
    (fetch: string -> int -> byte[] option)
    (release: Release)
    (manifestBytes: int)
    : ReleaseResult =
    match importObjects store fetch release manifestBytes with
    | Rejected e -> Rejected e
    | Applied stats ->
        match Packages.activateRelease store release.Target release.ReleaseGen release.Refs release.Lengths with
        | Packages.Err e -> Rejected (StoreError e)
        | Packages.Ok () -> Applied stats

/// Fetch, authenticate and activate a release for `target`.
/// `verify message signature` runs before any parsing or store access;
/// `fetch relativePath maxBytes` returns None on transfer failure.
let pull
    (store: Packages.PackageStore)
    (target: string)
    (verify: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : ReleaseResult =
    match fetch "manifest" MaxManifestBytes with
    | None -> Rejected (TransferFailed "manifest")
    | Some raw ->
        if raw.Length > MaxManifestBytes then Rejected (WrongLength "manifest")
        else
            match fetch "manifest.sig" SignatureBytes with
            | None -> Rejected (TransferFailed "manifest.sig")
            | Some signature ->
                if signature.Length <> SignatureBytes then Rejected (WrongLength "manifest.sig")
                elif not (verify raw signature) then Rejected BadSignature
                else
                    match parse raw with
                    | None -> Rejected InvalidManifest
                    | Some release ->
                        if release.Target <> target then Rejected WrongTarget
                        else
                            match Packages.releaseHighWater store target with
                            | Packages.Err e -> Rejected (StoreError e)
                            | Packages.Ok highWater ->
                                if release.ReleaseGen <= highWater then Rejected Replay
                                else apply store fetch release (raw.Length + signature.Length)

// ---- Boot releases ----------------------------------------------------------
//
// A boot release pairs one EFI image with one package release. Its envelope is
// signed by a separate boot key. Envelope v1 (81 bytes, integers little-endian):
//   "RBT-BOOT:"  u32 version=1
//   32-byte SHA-256 of the exact package manifest (which holds target and generation)
//   32-byte SHA-256 of the EFI image  u32 EFI length (1..256 MiB)
// Envelope v2 is the same 81 bytes with version=2, then one 64-byte index entry
// per EFI chunk, in image order:
//   32-byte SHA-256 of the raw chunk
//   32-byte Packages digest of the chunk's internal package (see chunkCommitment)
// Equal chunks have equal entries, so they share one package at any position.
// Remote layout, beside the package release: boot.manifest, boot.sig, and
// boot/0..boot/255 holding BootChunkBytes each, except an exact last chunk.

[<Literal>]
let private BootMagic = "RBT-BOOT:"

[<Literal>]
let private BootVersion = 1

[<Literal>]
let private IndexedBootVersion = 2

[<Literal>]
let private HashBytes = 32

[<Literal>]
let private BootManifestBytes = 81 // all of v1, and the fixed part of v2

[<Literal>]
let private IndexEntryBytes = 64

[<Literal>]
let private MaxBootManifestBytes = 16465 // BootManifestBytes + 256 * IndexEntryBytes

// A v2 chunk package is named ChunkPrefix + the first 52 hex digits of the raw
// chunk digest, which fills the 64 characters a name may have.
[<Literal>]
let private ChunkPrefix = "rbt-os.boot."

[<Literal>]
let private ChunkNameHashBytes = 26

[<Literal>]
let private InternalVersion = "1"

[<Literal>]
let private ChunkAsset = "data"

[<Literal>]
let BootChunkBytes = 1048576 // 1 MiB

[<Literal>]
let MaxBootBytes = 268435456 // 256 MiB: 256 chunks

// Guest bounds on the package closure of a boot release. Ordinary package
// releases keep the wider v1 limits.
[<Literal>]
let private MaxBootPackages = 128

[<Literal>]
let MaxBootObjectBytes = 13631488 // 13 MiB encoded: up to 12 MiB executable/Rbt.Gpu.rbo plus packaging

type BootRelease = {
    Generation: int64
    Length: int      // exact EFI bytes
    Digest: byte[]   // raw SHA-256 of the EFI image
    Closure: byte[]  // raw SHA-256 of Manifest
    Manifest: byte[] // exact package manifest
    BootIndex: byte[] // signed v2 index entries, concatenated; empty for v1
}

let private chunkCount (length: int) : int = (length + BootChunkBytes - 1) / BootChunkBytes

let private chunkLength (length: int) (index: int) : int =
    let rest = length - index * BootChunkBytes
    if rest < BootChunkBytes then rest else BootChunkBytes

/// Package storage, hashing and callbacks can raise; that is a failure like any
/// other.
let private guarded (action: unit -> 'T option) : 'T option =
    try action ()
    with ex -> None

let private hexDigit (c: int) : int = if c <= 57 then c - 48 else c - 87

/// Raw bytes of valid lowercase hex.
let private fromHex (hex: string) : byte[] =
    let out = Array.zeroCreate<byte> (hex.Length / 2)
    let mutable i = 0
    while i < out.Length do
        out.[i] <- byte ((hexDigit (int hex.[2 * i]) <<< 4) ||| hexDigit (int hex.[2 * i + 1]))
        i <- i + 1
    out

let private hexChar (n: int) : char = if n < 10 then char (48 + n) else char (87 + n)

/// Lowercase hex of `count` bytes at `at`.
let private toHex (data: byte[]) (at: int) (count: int) : string =
    let chars = Array.zeroCreate<char> (2 * count)
    let mutable i = 0
    while i < count do
        let b = int data.[at + i]
        chars.[2 * i] <- hexChar (b >>> 4)
        chars.[2 * i + 1] <- hexChar (b &&& 0xF)
        i <- i + 1
    System.String(chars)

/// Lowercase hex SHA-256 of what `feed` absorbs, or None if it returns false or
/// hashing is unavailable.
let private hashWith (feed: (byte[] -> int -> unit) -> bool) : string option =
#if RBT
    Sha256Stream.withHash None (fun hash ->
        if feed (fun data count -> Sha256Stream.update hash data 0 count) then Sha256Stream.finishHex hash
        else None)
#else
    use hash =
        System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256)
    if feed (fun data count -> hash.AppendData(data, 0, count)) then
        Some (System.Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant())
    else None
#endif

/// Raw SHA-256 of what `feed` absorbs, with the failures of hashWith.
let private sha256With (feed: (byte[] -> int -> unit) -> bool) : byte[] option =
    match hashWith feed with
    | None -> None
    | Some hex -> Some (fromHex hex)

/// Raw SHA-256, or None for null data or if hashing is unavailable.
let private sha256 (data: byte[]) : byte[] option =
    if isNull data then None
    else
        sha256With (fun absorb ->
            absorb data data.Length
            true)

let private sameBytes (a: byte[]) (b: byte[]) : bool =
    if isNull a || isNull b || a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if a.[i] <> b.[i] then same <- false
            i <- i + 1
        same

/// True when `data` has the raw SHA-256 `expected`; false if hashing fails.
let private hasHash (expected: byte[]) (data: byte[]) : bool =
    match sha256 data with
    | None -> false
    | Some actual -> sameBytes expected actual

/// Parse the package manifest of a boot release, enforcing the guest bounds.
let private parseBootPackages (manifest: byte[]) : Release option =
    match parse manifest with
    | None -> None
    | Some release ->
        let mutable ok = release.Refs.Length <= MaxBootPackages
        let mutable i = 0
        while ok && i < release.Lengths.Length do
            if release.Lengths.[i] > MaxBootObjectBytes then ok <- false
            i <- i + 1
        if ok then Some release else None

let private putBytes (buf: byte[]) (pos: int) (data: byte[]) : int =
    let mutable i = 0
    while i < data.Length do
        buf.[pos + i] <- data.[i]
        i <- i + 1
    pos + data.Length

/// A copy of the next `count` bytes; zeros after a failure.
let private getBytes (r: Reader) (count: int) : byte[] =
    let out = Array.zeroCreate<byte> count
    let at = advance r count
    if at >= 0 then
        let mutable i = 0
        while i < count do
            out.[i] <- r.Raw.[at + i]
            i <- i + 1
    out

let private sameSpan (data: byte[]) (a: int) (b: int) (count: int) : bool =
    let mutable same = true
    let mutable i = 0
    while same && i < count do
        if data.[a + i] <> data.[b + i] then same <- false
        i <- i + 1
    same

/// True when `index` has one entry for each chunk of an image of `length` bytes,
/// and any two entries that share a package name or package digest are the same
/// entry for chunks of the same length.
let private validIndex (length: int) (index: byte[]) : bool =
    let chunks = chunkCount length
    let mutable ok = index.Length = chunks * IndexEntryBytes
    let mutable i = 1
    while ok && i < chunks do
        let a = i * IndexEntryBytes
        let mutable j = 0
        while ok && j < i do
            let b = j * IndexEntryBytes
            if sameSpan index a b ChunkNameHashBytes || sameSpan index (a + HashBytes) (b + HashBytes) HashBytes then
                ok <- sameSpan index a b IndexEntryBytes && chunkLength length i = chunkLength length j
            j <- j + 1
        i <- i + 1
    ok

/// The package manifest and EFI digest must be non-null here, and `index` valid.
let private encodeEnvelope (version: int) (manifest: byte[]) (length: int) (digest: byte[]) (index: byte[]) : byte[] option =
    match sha256 manifest with
    | None -> None
    | Some closure ->
        let buf = Array.zeroCreate<byte> (BootManifestBytes + index.Length)
        let mutable pos = putText buf 0 BootMagic
        pos <- putInt buf pos 4 (int64 version)
        pos <- putBytes buf pos closure
        pos <- putBytes buf pos digest
        pos <- putInt buf pos 4 (int64 length)
        pos <- putBytes buf pos index
        if pos = buf.Length then Some buf else None

let private validBootInput (manifest: byte[]) (length: int) (digest: byte[]) : bool =
    not (isNull manifest) && not (isNull digest) && digest.Length = HashBytes && length >= 1 && length <= MaxBootBytes

/// Encode the exact v1 envelope to sign with the boot key. `manifest` is the exact
/// package manifest and `digest` the raw SHA-256 of the EFI image.
let encodeBoot (manifest: byte[]) (length: int) (digest: byte[]) : byte[] option =
    if not (validBootInput manifest length digest) then None
    else encodeEnvelope BootVersion manifest length digest (Array.zeroCreate<byte> 0)

/// The 64-byte v2 index entry of one EFI chunk of 1..BootChunkBytes bytes, or None
/// if its size is wrong or hashing is unavailable. The package digest is that of
/// the UntrustedArtifact package which stores the chunk: its only content is the
/// asset "data", and its name is derived from the raw digest, not the position.
let chunkCommitment (data: byte[]) : byte[] option =
    if isNull data || data.Length < 1 || data.Length > BootChunkBytes then None
    else
        guarded (fun () ->
            match sha256 data with
            | None -> None
            | Some raw ->
                let name = ChunkPrefix + toHex raw 0 ChunkNameHashBytes
                let package = fromHex (Packages.singleAssetDigest name InternalVersion ChunkAsset data)
                let entry = Array.zeroCreate<byte> IndexEntryBytes
                let pos = putBytes entry 0 raw
                if putBytes entry pos package = IndexEntryBytes then Some entry else None)

/// As encodeBoot, for a v2 envelope. `entries` holds the chunkCommitment of every
/// BootChunkBytes of the image in order; the last chunk may be shorter. None if
/// their number or sizes are wrong or two entries conflict. Whether they match the
/// image is not checked here.
let encodeBootIndexed (manifest: byte[]) (length: int) (digest: byte[]) (entries: byte[][]) : byte[] option =
    if not (validBootInput manifest length digest) then None
    elif isNull entries || entries.Length <> chunkCount length then None
    else
        let index = Array.zeroCreate<byte> (entries.Length * IndexEntryBytes)
        let mutable ok = true
        let mutable i = 0
        while ok && i < entries.Length do
            if isNull entries.[i] || entries.[i].Length <> IndexEntryBytes then ok <- false
            else putBytes index (i * IndexEntryBytes) entries.[i] |> ignore
            i <- i + 1
        if not ok || not (validIndex length index) then None
        else encodeEnvelope IndexedBootVersion manifest length digest index

/// Match an authenticated envelope to an authenticated package manifest.
let private pairBoot (target: string) (highWater: int64) (manifest: byte[]) (envelope: byte[]) : BootRelease option =
    let r : Reader = { Raw = envelope; Pos = 0; Good = true }
    let magic = getText r BootMagic.Length
    let version = getBounded r 4 IndexedBootVersion
    let closure = getBytes r HashBytes
    let digest = getBytes r HashBytes
    let length = getBounded r 4 MaxBootBytes
    let index = getBytes r (if version = IndexedBootVersion then chunkCount length * IndexEntryBytes else 0)
    if not r.Good || r.Pos <> envelope.Length then None
    elif magic <> BootMagic || version < BootVersion || length < 1 then None
    elif version = IndexedBootVersion && not (validIndex length index) then None
    elif not (hasHash closure manifest) then None
    else
        match parseBootPackages manifest with
        | None -> None
        | Some release ->
            if release.Target <> target || release.ReleaseGen <= highWater then None
            else
                let boot : BootRelease = {
                    Generation = release.ReleaseGen
                    Length = length
                    Digest = digest
                    Closure = closure
                    Manifest = manifest
                    BootIndex = index
                }
                Some boot

/// Fetch and authenticate a boot release for `target` newer than `highWater`.
/// Both signatures are checked before any parsing. The caller must guarantee
/// that the two verifiers use distinct keys, and must check the EFI chunks
/// against Length and Digest itself.
let authenticateBoot
    (target: string)
    (highWater: int64)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : BootRelease option =
    match fetch "boot.manifest" MaxBootManifestBytes with
    | None -> None
    | Some envelope ->
        if envelope.Length < BootManifestBytes || envelope.Length > MaxBootManifestBytes then None
        else
            match fetch "boot.sig" SignatureBytes with
            | None -> None
            | Some bootSignature ->
                if bootSignature.Length <> SignatureBytes || not (verifyBoot envelope bootSignature) then None
                else
                    match fetch "manifest" MaxManifestBytes with
                    | None -> None
                    | Some manifest ->
                        if manifest.Length > MaxManifestBytes then None
                        else
                            match fetch "manifest.sig" SignatureBytes with
                            | None -> None
                            | Some signature ->
                                if signature.Length <> SignatureBytes || not (verifyPackage manifest signature) then None
                                else pairBoot target highWater manifest envelope

/// The packages of a release from authenticateBoot. Its arrays are mutable, so
/// this checks that they still match.
let private bootPackages (release: BootRelease) : Release option =
    if not (hasHash release.Closure release.Manifest) then None
    else
        match parseBootPackages release.Manifest with
        | None -> None
        | Some packages ->
            if packages.ReleaseGen <> release.Generation then None else Some packages

/// Wrap `fetch` so that objects of `release` already installed in `active` are
/// read locally. Only objects/<digest> requests with that package's exact
/// signed length are intercepted. An object that is absent or unusable locally
/// is fetched instead; importBoot verifies the bytes from either source.
let reusing
    (active: Packages.PackageStore)
    (release: BootRelease)
    (fetch: string -> int -> byte[] option)
    : string -> int -> byte[] option =
    match bootPackages release with
    | None -> fetch // importBoot rejects this release
    | Some packages ->
        fun (path: string) (length: int) ->
            let mutable found = -1
            let mutable i = 0
            while found < 0 && i < packages.Refs.Length do
                if packages.Lengths.[i] = length && path = ObjectPrefix + packages.Refs.[i].DigestHex then found <- i
                i <- i + 1
            if found < 0 then fetch path length
            else
                match Packages.exportReleaseBlob active packages.Refs.[found].DigestHex length with
                | Packages.Ok raw -> Some raw
                | Packages.Err _ -> fetch path length

/// Import and activate the package closure of a release from authenticateBoot.
/// `store` must be the freshly formatted store of the inactive slot. After a
/// failure its closure is not active.
let importBoot
    (store: Packages.PackageStore)
    (fetch: string -> int -> byte[] option)
    (release: BootRelease)
    : bool =
    match bootPackages release with
    | None -> false
    | Some packages ->
        match apply store fetch packages release.Manifest.Length with
        | Applied _ -> true
        | Rejected _ -> false

/// Indexed lengths of `refs`, or None if any is missing, trusted or oversized.
/// Reads no blob.
let private installedLengths (store: Packages.PackageStore) (refs: Packages.PackageRef[]) : int[] option =
    let lengths = Array.zeroCreate<int> refs.Length
    let mutable ok = true
    let mutable i = 0
    while ok && i < refs.Length do
        match Packages.releaseBlobLength store refs.[i] with
        | Packages.Err _ -> ok <- false
        | Packages.Ok length ->
            if length > MaxBootObjectBytes then ok <- false
            else lengths.[i] <- length
        i <- i + 1
    if ok then Some lengths else None

/// True when the active packages of `target` are intact and are exactly the
/// closure whose manifest, at `generation`, has the raw SHA-256 `closure`.
/// `store` belongs to one boot slot, so its generation must match exactly.
/// Metadata is checked first; then every package is read once, one at a time.
let verifyInstalled (store: Packages.PackageStore) (target: string) (generation: int64) (closure: byte[]) : bool =
    if isNull closure || closure.Length <> HashBytes || generation < 1L then false
    else
        match Packages.releaseHighWater store target with
        | Packages.Err _ -> false
        | Packages.Ok highWater ->
            if highWater <> generation then false
            else
                match Packages.profileRefs store target with
                | Packages.Err _ -> false
                | Packages.Ok refs ->
                    if refs.Length > MaxBootPackages then false
                    else
                        match installedLengths store refs with
                        | None -> false
                        | Some lengths ->
                            match encode target generation refs lengths with
                            | None -> false
                            | Some manifest ->
                                let mutable ok = hasHash closure manifest
                                let mutable i = 0
                                while ok && i < refs.Length do
                                    match Packages.hasVerifiedBlob store refs.[i] lengths.[i] with
                                    | Packages.Ok true -> ()
                                    | _ -> ok <- false
                                    i <- i + 1
                                ok

// ---- Retained generations ---------------------------------------------------
//
// A retained generation is one durable root in the package store. It holds
// exactly:
//   - the packages of the signed package manifest,
//   - rbt-os.meta: both signed envelopes and their signatures,
//   - the EFI image, BootChunkBytes per package except the last. For a v1
//     envelope these are rbt-os.boot.000 ..., so equal chunks of different
//     generations share storage only at the same position. For v2 they are the
//     distinct packages that the signed index names.
// Internal packages are UntrustedArtifact and have a fixed version. The root is
// pinned only after all of it has been verified from the store. Nothing here
// activates a profile, and opening a generation checks both signatures again.
// Calls must be serial.

/// No signed package may use this prefix.
[<Literal>]
let private ReservedPrefix = "rbt-os."

[<Literal>]
let private MetaPackage = "rbt-os.meta"

/// Private copies of the four signed inputs of a boot release.
type private Evidence = {
    BootEnvelope: byte[]
    BootSignature: byte[]
    PackageEnvelope: byte[]
    PackageSignature: byte[]
}

/// An open, verified generation. Close it with closeGeneration.
type OsGeneration = private {
    Owner: Packages.PackageStore
    Boot: BootRelease
    RootRefs: Packages.PackageRef[]
    ChunkRefs: Packages.PackageRef[]    // one per EFI chunk, in image order
    RootLease: Packages.ClosureGrant    // everything, never handed out
    PackageLease: Packages.ClosureGrant // signed packages only
    mutable IsOpen: bool
    /// The last verified EFI chunk of a partial read, or -1 and no bytes. The
    /// array never leaves this module; readers get copies.
    mutable CachedIndex: int
    mutable CachedChunk: byte[]
}

let private copyOf (data: byte[]) : byte[] = Array.sub data 0 data.Length

/// Wrap `fetch` so that its caller can no longer change a returned array. Null
/// and oversized results become transfer failures.
let private capturing (fetch: string -> int -> byte[] option) : string -> int -> byte[] option =
    fun (path: string) (maxBytes: int) ->
        match fetch path maxBytes with
        | None -> None
        | Some raw -> if isNull raw || raw.Length > maxBytes then None else Some (copyOf raw)

/// Read all four signed inputs. `read` must return private arrays.
let private readEvidence (read: string -> int -> byte[] option) : Evidence option =
    match read "boot.manifest" MaxBootManifestBytes with
    | None -> None
    | Some bootEnvelope ->
        match read "boot.sig" SignatureBytes with
        | None -> None
        | Some bootSignature ->
            match read "manifest" MaxManifestBytes with
            | None -> None
            | Some packageEnvelope ->
                match read "manifest.sig" SignatureBytes with
                | None -> None
                | Some packageSignature ->
                    let evidence : Evidence = {
                        BootEnvelope = bootEnvelope
                        BootSignature = bootSignature
                        PackageEnvelope = packageEnvelope
                        PackageSignature = packageSignature
                    }
                    Some evidence

let private hasReservedName (refs: Packages.PackageRef[]) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < refs.Length do
        let name = refs.[i].Name
        if name.Length >= ReservedPrefix.Length && name.Substring(0, ReservedPrefix.Length) = ReservedPrefix then
            found <- true
        i <- i + 1
    found

/// Authenticate captured inputs with authenticateBoot. The verifiers get copies,
/// so they cannot change what is parsed or stored.
let private authenticateEvidence
    (target: string)
    (highWater: int64)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (evidence: Evidence)
    : (BootRelease * Release) option =
    let read (path: string) (_: int) : byte[] option =
        if path = "boot.manifest" then Some evidence.BootEnvelope
        elif path = "boot.sig" then Some evidence.BootSignature
        elif path = "manifest" then Some evidence.PackageEnvelope
        elif path = "manifest.sig" then Some evidence.PackageSignature
        else None
    let checkPackage (message: byte[]) (signature: byte[]) : bool = verifyPackage (copyOf message) (copyOf signature)
    let checkBoot (message: byte[]) (signature: byte[]) : bool = verifyBoot (copyOf message) (copyOf signature)
    match authenticateBoot target highWater checkPackage checkBoot read with
    | None -> None
    | Some boot ->
        match bootPackages boot with
        | None -> None
        | Some packages -> if hasReservedName packages.Refs then None else Some (boot, packages)

/// Decimal text of a non-negative value, zero-padded to at least `width` digits.
let private decimal (value: int) (width: int) : string =
    let mutable text = ""
    let mutable rest = value
    while rest > 0 || text.Length < width do
        text <- string (char (48 + rest % 10)) + text
        rest <- rest / 10
    text

/// Package name of a v1 chunk.
let private chunkName (index: int) : string = ChunkPrefix + decimal index 3

let private sameRef (a: Packages.PackageRef) (b: Packages.PackageRef) : bool =
    a.Name = b.Name && a.Version = b.Version && a.DigestHex = b.DigestHex

let private containsRef (refs: Packages.PackageRef[]) (pkg: Packages.PackageRef) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < refs.Length do
        if sameRef refs.[i] pkg then found <- true
        i <- i + 1
    found

/// Index of the package called `name` in `refs`, or -1.
let private indexOfName (refs: Packages.PackageRef[]) (name: string) : int =
    let mutable at = -1
    let mutable i = 0
    while at < 0 && i < refs.Length do
        if refs.[i].Name = name then at <- i
        i <- i + 1
    at

/// The refs named by the signed v2 index, in image order, with repeats; empty for
/// v1. validIndex guarantees that refs with equal names are equal.
let private indexedChunks (boot: BootRelease) : Packages.PackageRef[] =
    let refs = Array.zeroCreate<Packages.PackageRef> (boot.BootIndex.Length / IndexEntryBytes)
    let mutable i = 0
    while i < refs.Length do
        let at = i * IndexEntryBytes
        let pkg : Packages.PackageRef = {
            Name = ChunkPrefix + toHex boot.BootIndex at ChunkNameHashBytes
            Version = InternalVersion
            DigestHex = toHex boot.BootIndex (at + HashBytes) HashBytes
        }
        refs.[i] <- pkg
        i <- i + 1
    refs

/// `refs` without repeated names, in order of first appearance.
let private distinctRefs (refs: Packages.PackageRef[]) : Packages.PackageRef[] =
    let kept = Array.zeroCreate<Packages.PackageRef> refs.Length
    let mutable count = 0
    let mutable i = 0
    while i < refs.Length do
        if indexOfName refs refs.[i].Name = i then
            kept.[count] <- refs.[i]
            count <- count + 1
        i <- i + 1
    Array.sub kept 0 count

/// True when `data` has the raw digest that a v2 index signs for chunk `index`.
/// A v1 envelope signs none, so any data passes; the image digest still applies.
let private matchesIndex (boot: BootRelease) (index: int) (data: byte[]) : bool =
    if boot.BootIndex.Length = 0 then true
    else hasHash (Array.sub boot.BootIndex (index * IndexEntryBytes) HashBytes) data

let private metaAssets (evidence: Evidence) : (string * byte[])[] =
    [|
        ("boot.manifest", evidence.BootEnvelope)
        ("boot.sig", evidence.BootSignature)
        ("manifest", evidence.PackageEnvelope)
        ("manifest.sig", evidence.PackageSignature)
    |]

/// Encoded bytes of one asset in a package blob.
let private assetBytes (path: string) (length: int) : int = 4 + path.Length + 4 + length

/// Exact encoded length of an internal package whose assets take `assets` bytes:
/// blob header, name, version and three counts. If the expected assets are also
/// present, this length leaves no room for any other content.
let private internalBytes (name: string) (assets: int) : int =
    MinObjectBytes + 4 + name.Length + 4 + InternalVersion.Length + 12 + assets

let private metaBytes (evidence: Evidence) : int =
    let assets = metaAssets evidence
    let mutable total = 0
    let mutable i = 0
    while i < assets.Length do
        let (path, data) = assets.[i]
        total <- total + assetBytes path data.Length
        i <- i + 1
    internalBytes MetaPackage total

let private commitInternal
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (name: string)
    (assets: (string * byte[])[])
    : Packages.PackageRef option =
    let deps : Packages.PackageRef[] = [||]
    let entrypoints : string[] = [||]
    match Packages.beginStage store name InternalVersion Packages.UntrustedArtifact deps entrypoints with
    | Packages.Err _ -> None
    | Packages.Ok staging ->
        let mutable ok = true
        let mutable i = 0
        while ok && i < assets.Length do
            let (path, data) = assets.[i]
            match Packages.addAsset staging path data with
            | Packages.Err _ -> ok <- false
            | Packages.Ok () -> ()
            i <- i + 1
        if not ok then None
        else
            match Packages.commitPinned pin staging with
            | Packages.Err _ -> None
            | Packages.Ok pkg -> Some pkg

/// Exact encoded length of a chunk package called `name` that holds `length` bytes.
let private chunkBlobBytes (name: string) (length: int) : int =
    internalBytes name (assetBytes ChunkAsset length)

/// Fetch EFI chunk `index`, check it against any signed index, and store it as
/// package `name`.
let private downloadChunk
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (fetch: string -> int -> byte[] option)
    (boot: BootRelease)
    (index: int)
    (name: string)
    : Packages.PackageRef option =
    let expected = chunkLength boot.Length index
    match fetch ("boot/" + decimal index 1) expected with
    | None -> None
    | Some data ->
        if data.Length <> expected || not (matchesIndex boot index data) then None
        else
            let assets : (string * byte[])[] = [| (ChunkAsset, data) |]
            commitInternal store pin name assets

/// Make the signed v2 chunk `pkg` present, fetching it only if it is not
/// installed. A damaged installed copy is a failure, not a reason to fetch.
let private importIndexedChunk
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (fetch: string -> int -> byte[] option)
    (boot: BootRelease)
    (index: int)
    (pkg: Packages.PackageRef)
    : bool =
    match Packages.hasVerifiedBlob store pkg (chunkBlobBytes pkg.Name (chunkLength boot.Length index)) with
    | Packages.Err _ -> false
    | Packages.Ok present ->
        if present then true
        else
            // The commit computes the package digest, so compare it afterwards
            // rather than hash twice. Only a wrongly signed index can fail here;
            // the package it leaves behind is unreferenced, for GC to collect.
            match downloadChunk store pin fetch boot index pkg.Name with
            | None -> false
            | Some stored -> sameRef stored pkg

/// Install the EFI image under `pin`; returns its distinct packages. `indexed` is
/// the result of indexedChunks.
let private importChunks
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (fetch: string -> int -> byte[] option)
    (boot: BootRelease)
    (indexed: Packages.PackageRef[])
    : Packages.PackageRef[] option =
    let chunks = chunkCount boot.Length
    let mutable ok = true
    let mutable i = 0
    if indexed.Length > 0 then
        while ok && i < chunks do
            // validIndex makes a repeat identical to its first appearance.
            if indexOfName indexed indexed.[i].Name = i then
                ok <- importIndexedChunk store pin fetch boot i indexed.[i]
            i <- i + 1
        if ok then Some (distinctRefs indexed) else None
    else
        let refs = Array.zeroCreate<Packages.PackageRef> chunks
        while ok && i < chunks do
            match downloadChunk store pin fetch boot i (chunkName i) with
            | None -> ok <- false
            | Some pkg -> refs.[i] <- pkg
            i <- i + 1
        if ok then Some refs else None

/// Install every part of a generation under `pin`; returns the refs of its root.
/// `fetch` must return private arrays.
let private importGeneration
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (fetch: string -> int -> byte[] option)
    (evidence: Evidence)
    (boot: BootRelease)
    (packages: Release)
    (indexed: Packages.PackageRef[])
    : Packages.PackageRef[] option =
    match importObjects store fetch packages evidence.PackageEnvelope.Length with
    | Rejected _ -> None
    | Applied _ ->
        match commitInternal store pin MetaPackage (metaAssets evidence) with
        | None -> None
        | Some meta ->
            match importChunks store pin fetch boot indexed with
            | None -> None
            | Some chunks -> Some (Array.append (Array.append packages.Refs [| meta |]) chunks)

/// Read one asset of a resolved package; Packages checks the whole package digest.
let private viewedAsset (resolved: Packages.PackageResult<Packages.PackageView>) (path: string) : byte[] option =
    match resolved with
    | Packages.Err _ -> None
    | Packages.Ok view ->
        match Packages.openAsset view path with
        | Packages.Err _ -> None
        | Packages.Ok data -> Some data

let private leasedMeta (lease: Packages.ClosureGrant) (path: string) : byte[] option =
    viewedAsset (Packages.resolve lease MetaPackage) path

/// Read chunk `index`, stored as `pkg`, of an EFI image of `length` bytes.
let private leasedChunk (lease: Packages.ClosureGrant) (pkg: Packages.PackageRef) (length: int) (index: int) : byte[] option =
    match viewedAsset (Packages.resolveRef lease pkg) ChunkAsset with
    | None -> None
    | Some data -> if data.Length = chunkLength length index then Some data else None

/// True when both hold the same refs in any order. `expected` has unique names.
let private sameRoot (expected: Packages.PackageRef[]) (actual: Packages.PackageRef[]) : bool =
    let mutable same = actual.Length = expected.Length
    let mutable i = 0
    while same && i < expected.Length do
        if not (containsRef actual expected.[i]) then same <- false
        i <- i + 1
    same

/// True when `refs` holds `pkg`, installed with exactly `length` encoded bytes.
/// Reads no blob.
let private hasMember (store: Packages.PackageStore) (refs: Packages.PackageRef[]) (pkg: Packages.PackageRef) (length: int) : bool =
    if not (containsRef refs pkg) then false
    else
        match Packages.releaseBlobLength store pkg with
        | Packages.Ok actual -> actual = length
        | Packages.Err _ -> false

/// The internal package `name` in `refs`, or None if absent or of another version.
let private internalRef (refs: Packages.PackageRef[]) (name: string) : Packages.PackageRef option =
    let at = indexOfName refs name
    if at < 0 || refs.[at].Version <> InternalVersion then None else Some refs.[at]

/// The package of every EFI chunk in image order: as signed by a v2 index, or
/// found in the root `refs` by its v1 name.
let private orderedChunks (refs: Packages.PackageRef[]) (boot: BootRelease) : Packages.PackageRef[] option =
    if boot.BootIndex.Length > 0 then Some (indexedChunks boot)
    else
        let chunks = Array.zeroCreate<Packages.PackageRef> (chunkCount boot.Length)
        let mutable ok = true
        let mutable i = 0
        while ok && i < chunks.Length do
            match internalRef refs (chunkName i) with
            | None -> ok <- false
            | Some pkg -> chunks.[i] <- pkg
            i <- i + 1
        if ok then Some chunks else None

/// The package of every EFI chunk in image order if `refs` is exactly the root of
/// this release, otherwise None. The expected names are distinct, so equal counts
/// rule out additions. Reads no blob.
let private rootChunks
    (store: Packages.PackageStore)
    (refs: Packages.PackageRef[])
    (evidence: Evidence)
    (boot: BootRelease)
    (packages: Release)
    : Packages.PackageRef[] option =
    match internalRef refs MetaPackage with
    | None -> None
    | Some meta ->
        match orderedChunks refs boot with
        | None -> None
        | Some chunks ->
            let mutable ok = refs.Length = packages.Refs.Length + 1 + (distinctRefs chunks).Length
            let mutable i = 0
            while ok && i < packages.Refs.Length do
                ok <- hasMember store refs packages.Refs.[i] packages.Lengths.[i]
                i <- i + 1
            if ok then ok <- hasMember store refs meta (metaBytes evidence)
            i <- 0
            while ok && i < chunks.Length do
                ok <- hasMember store refs chunks.[i] (chunkBlobBytes chunks.[i].Name (chunkLength boot.Length i))
                i <- i + 1
            if ok then Some chunks else None

/// Verify every signed package, and that its dependencies are signed too.
let private packagesIntact (lease: Packages.ClosureGrant) (packages: Release) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < packages.Refs.Length do
        match Packages.resolve lease packages.Refs.[i].Name with
        | Packages.Err _ -> ok <- false
        | Packages.Ok view ->
            match Packages.manifest view with
            | Packages.Err _ -> ok <- false
            | Packages.Ok manifest ->
                if not (sameRef manifest.Ref packages.Refs.[i]) then ok <- false
                let mutable d = 0
                while ok && d < manifest.Dependencies.Length do
                    if not (containsRef packages.Refs manifest.Dependencies.[d]) then ok <- false
                    d <- d + 1
        i <- i + 1
    ok

/// Stream the stored EFI image, one chunk at a time, against its signed digest and
/// any signed index. Later reads then need only check each package digest.
let private payloadIntact (lease: Packages.ClosureGrant) (boot: BootRelease) (chunks: Packages.PackageRef[]) : bool =
    let digest =
        sha256With (fun absorb ->
            let mutable ok = true
            let mutable i = 0
            while ok && i < chunks.Length do
                match leasedChunk lease chunks.[i] boot.Length i with
                | None -> ok <- false
                | Some data ->
                    if matchesIndex boot i data then absorb data data.Length
                    else ok <- false
                i <- i + 1
            ok)
    match digest with
    | None -> false
    | Some actual -> sameBytes boot.Digest actual

/// Lease `refs`, then authenticate and verify them as one complete generation.
let private openRefs
    (store: Packages.PackageStore)
    (refs: Packages.PackageRef[])
    (target: string)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : OsGeneration option =
    match Packages.leaseRefs store refs with
    | Packages.Err _ -> None
    | Packages.Ok root ->
        let mutable keep = false
        try
            match readEvidence (fun (path: string) (_: int) -> leasedMeta root path) with
            | None -> None
            | Some evidence ->
                match authenticateEvidence target 0L verifyPackage verifyBoot evidence with
                | None -> None
                | Some (boot, packages) ->
                    match rootChunks store refs evidence boot packages with
                    | None -> None
                    | Some chunks ->
                        if not (packagesIntact root packages) || not (payloadIntact root boot chunks) then None
                        else
                            match Packages.leaseRefs store packages.Refs with
                            | Packages.Err _ -> None
                            | Packages.Ok closure ->
                                let opened : OsGeneration = {
                                    Owner = store
                                    Boot = boot
                                    RootRefs = refs
                                    ChunkRefs = chunks
                                    RootLease = root
                                    PackageLease = closure
                                    IsOpen = true
                                    CachedIndex = -1
                                    CachedChunk = Array.zeroCreate<byte> 0
                                }
                                keep <- true
                                Some opened
        finally
            if not keep then Packages.closeLease root

let private dropCachedChunk (g: OsGeneration) : unit =
    g.CachedIndex <- -1
    g.CachedChunk <- Array.zeroCreate<byte> 0

/// Revoke both leases of a generation and drop its cached chunk. Closing it
/// again does nothing.
let closeGeneration (g: OsGeneration) : unit =
    if g.IsOpen then
        g.IsOpen <- false
        dropCachedChunk g
        try Packages.closeLease g.PackageLease
        finally Packages.closeLease g.RootLease

/// Fetch, authenticate and store a boot release for `target` newer than
/// `highWater`, then pin all of it as the durable root `key`. The caller must
/// guarantee that the two verifiers use distinct keys. On false this call has not
/// moved the root, unless pinRoot itself failed with an uncertain index commit;
/// objects already imported are then unpinned and reusable.
let retainGeneration
    (store: Packages.PackageStore)
    (key: string)
    (target: string)
    (highWater: int64)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : bool =
    let retained =
        guarded (fun () ->
            let captured = capturing fetch
            match readEvidence captured with
            | None -> None
            | Some evidence ->
                match authenticateEvidence target highWater verifyPackage verifyBoot evidence with
                | None -> None
                | Some (boot, packages) ->
                    // Pin every signed ref first, including chunks already installed.
                    let indexed = indexedChunks boot
                    match Packages.beginImport store (Array.append packages.Refs (distinctRefs indexed)) with
                    | Packages.Err _ -> None
                    | Packages.Ok pin ->
                        try
                            match importGeneration store pin captured evidence boot packages indexed with
                            | None -> None
                            | Some refs ->
                                // Check what was stored exactly as a later open will.
                                match openRefs store refs target verifyPackage verifyBoot with
                                | None -> None
                                | Some opened ->
                                    closeGeneration opened
                                    match Packages.pinRoot store key refs with
                                    | Packages.Err _ -> None
                                    | Packages.Ok () -> Some true
                        finally
                            Packages.endImport pin)
    retained.IsSome

/// Open the generation retained as `key` after verifying all of it again: both
/// signatures, the exact root, every package and the whole EFI image.
let openGeneration
    (store: Packages.PackageStore)
    (key: string)
    (target: string)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : OsGeneration option =
    guarded (fun () ->
        match Packages.rootRefs store key with
        | Packages.Err _ -> None
        | Packages.Ok refs -> openRefs store refs target verifyPackage verifyBoot)

/// Describe the generation retained as `key`, for display and for matching roots
/// only. Both signatures are checked, and the root must list exactly the signed
/// packages and internal packages of the right names and lengths. Only the
/// metadata package is read: signed packages and the EFI image may be damaged, so
/// this does not show that the generation can boot. Use openGeneration for that.
let describeGeneration
    (store: Packages.PackageStore)
    (key: string)
    (target: string)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : BootRelease option =
    guarded (fun () ->
        match Packages.rootRefs store key with
        | Packages.Err _ -> None
        | Packages.Ok refs ->
            let at = indexOfName refs MetaPackage
            if at < 0 then None
            else
                // Leasing verifies every leased blob, so lease the metadata alone.
                let metaRefs : Packages.PackageRef[] = [| refs.[at] |]
                match Packages.leaseRefs store metaRefs with
                | Packages.Err _ -> None
                | Packages.Ok lease ->
                    try
                        match readEvidence (fun (path: string) (_: int) -> leasedMeta lease path) with
                        | None -> None
                        | Some evidence ->
                            match authenticateEvidence target 0L verifyPackage verifyBoot evidence with
                            | None -> None
                            | Some (boot, packages) ->
                                match rootChunks store refs evidence boot packages with
                                | None -> None
                                | Some _ -> Some boot
                    finally
                        Packages.closeLease lease)

/// Signed generation number, or 0 when closed.
let generation (g: OsGeneration) : int64 = if g.IsOpen then g.Boot.Generation else 0L

/// True when `os` is open and its boot envelope is v2, with a signed chunk index.
let indexedGeneration (os: OsGeneration) : bool = os.IsOpen && os.Boot.BootIndex.Length > 0

/// Lease of the signed packages only, or None when closed. closeGeneration
/// revokes it.
let closure (g: OsGeneration) : Packages.ClosureGrant option = if g.IsOpen then Some g.PackageLease else None

/// Exact EFI bytes, or 0 when closed.
let payloadLength (g: OsGeneration) : int = if g.IsOpen then g.Boot.Length else 0

/// Chunk `index` from the cache, or verified through the lease and then cached.
/// The result is the cache's own array: copy from it, never return it to a caller.
let private sharedChunk (g: OsGeneration) (index: int) : byte[] option =
    if g.CachedIndex = index then
        // Reads no blob, but still requires a live lease.
        match Packages.resolveRef g.RootLease g.ChunkRefs.[index] with
        | Packages.Err _ -> None
        | Packages.Ok _ -> Some g.CachedChunk
    else
        dropCachedChunk g // so that at most one chunk is ever held
        match leasedChunk g.RootLease g.ChunkRefs.[index] g.Boot.Length index with
        | None -> None
        | Some data ->
            // Closed during the read: neither keep nor deliver the bytes.
            if not g.IsOpen then None
            else
                g.CachedChunk <- data
                g.CachedIndex <- index
                Some data

let private copyPayload (g: OsGeneration) (offset: int) (count: int) : byte[] option =
    let out = Array.zeroCreate<byte> count
    let mutable ok = true
    let mutable copied = 0
    while ok && copied < count do
        let at = offset + copied
        let start = at % BootChunkBytes
        match sharedChunk g (at / BootChunkBytes) with
        | None -> ok <- false
        | Some data ->
            let rest = count - copied
            let take = if data.Length - start < rest then data.Length - start else rest
            let mutable i = 0
            while i < take do
                out.[copied + i] <- data.[start + i]
                i <- i + 1
            copied <- copied + take
    if ok then Some out else None

/// Read exactly `count` (0..BootChunkBytes) EFI bytes at `offset`, or None. Every
/// chunk touched is read through the lease and checked against its digest, except
/// that partial reads reuse the last chunk so verified while `g` stays open. The
/// caller owns the returned array.
let readPayload (g: OsGeneration) (offset: int) (count: int) : byte[] option =
    if not g.IsOpen || offset < 0 || count < 0 || count > BootChunkBytes then None
    elif offset > g.Boot.Length - count then None
    else
        guarded (fun () ->
            let index = offset / BootChunkBytes
            let whole = count > 0 && offset % BootChunkBytes = 0 && count = chunkLength g.Boot.Length index
            let result =
                // openAsset returns a fresh array, so an uncached whole chunk
                // needs no copy. It is not cached, since the caller may change it.
                if whole && g.CachedIndex <> index then leasedChunk g.RootLease g.ChunkRefs.[index] g.Boot.Length index
                else copyPayload g offset count
            if g.IsOpen then result else None)

/// A copy of the authenticated release, or None when closed. Changing its arrays
/// does not affect the generation.
let generationRelease (g: OsGeneration) : BootRelease option =
    if not g.IsOpen then None
    else
        let release : BootRelease = {
            Generation = g.Boot.Generation
            Length = g.Boot.Length
            Digest = copyOf g.Boot.Digest
            Closure = copyOf g.Boot.Closure
            Manifest = copyOf g.Boot.Manifest
            BootIndex = copyOf g.Boot.BootIndex
        }
        Some release

/// True when `g` is open, came from this very `store` object, and root `key` still
/// holds exactly its refs.
let matchesRoot (store: Packages.PackageStore) (key: string) (g: OsGeneration) : bool =
    if not g.IsOpen || not (Packages.sameStore store g.Owner) then false
    else
        let matched =
            guarded (fun () ->
                match Packages.rootRefs store key with
                | Packages.Err _ -> None
                | Packages.Ok refs -> if sameRoot g.RootRefs refs then Some true else None)
        matched.IsSome

/// Make root `key` hold exactly the refs `g` was opened with, replacing any
/// previous root of that key. No package is copied. `g` must be open and come from
/// this very `store` object. The root it was opened from may have changed or gone
/// since, because its lease keeps every package installed. pinRoot verifies all
/// stored packages again. On false the root has not moved, unless the index commit
/// was uncertain. The caller chooses `key` and must keep it out of untrusted hands.
let pinGeneration (store: Packages.PackageStore) (key: string) (g: OsGeneration) : bool =
    if not g.IsOpen || not (Packages.sameStore store g.Owner) then false
    else
        let pinned =
            guarded (fun () ->
                match Packages.pinRoot store key g.RootRefs with
                | Packages.Err _ -> None
                | Packages.Ok () -> Some true)
        pinned.IsSome
