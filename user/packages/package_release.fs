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
// Remote layout, beside the package release: boot.manifest, boot.sig, and
// boot/0..boot/255 holding BootChunkBytes each, except an exact last chunk.

[<Literal>]
let private BootMagic = "RBT-BOOT:"

[<Literal>]
let private BootVersion = 1

[<Literal>]
let private HashBytes = 32

[<Literal>]
let private BootManifestBytes = 81

[<Literal>]
let BootChunkBytes = 1048576 // 1 MiB

[<Literal>]
let MaxBootBytes = 268435456 // 256 MiB: 256 chunks

// Guest bounds on the package closure of a boot release. Ordinary package
// releases keep the wider v1 limits.
[<Literal>]
let private MaxBootPackages = 128

[<Literal>]
let MaxBootObjectBytes = 9437184 // 9 MiB encoded: 8 MiB executable plus packaging

type BootRelease = {
    Generation: int64
    Length: int      // exact EFI bytes
    Digest: byte[]   // raw SHA-256 of the EFI image
    Closure: byte[]  // raw SHA-256 of Manifest
    Manifest: byte[] // exact package manifest
}

let private hexDigit (c: int) : int = if c <= 57 then c - 48 else c - 87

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
    | Some hex ->
        let out = Array.zeroCreate<byte> HashBytes
        let mutable i = 0
        while i < HashBytes do
            out.[i] <- byte ((hexDigit (int hex.[2 * i]) <<< 4) ||| hexDigit (int hex.[2 * i + 1]))
            i <- i + 1
        Some out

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

let private putHash (buf: byte[]) (pos: int) (hash: byte[]) : int =
    let mutable i = 0
    while i < HashBytes do
        buf.[pos + i] <- hash.[i]
        i <- i + 1
    pos + HashBytes

let private getHash (r: Reader) : byte[] =
    let out = Array.zeroCreate<byte> HashBytes
    let at = advance r HashBytes
    if at >= 0 then
        let mutable i = 0
        while i < HashBytes do
            out.[i] <- r.Raw.[at + i]
            i <- i + 1
    out

/// Encode the exact envelope to sign with the boot key. `manifest` is the exact
/// package manifest and `digest` the raw SHA-256 of the EFI image.
let encodeBoot (manifest: byte[]) (length: int) (digest: byte[]) : byte[] option =
    if isNull manifest || isNull digest || digest.Length <> HashBytes then None
    elif length < 1 || length > MaxBootBytes then None
    else
        match sha256 manifest with
        | None -> None
        | Some closure ->
            let buf = Array.zeroCreate<byte> BootManifestBytes
            let mutable pos = putText buf 0 BootMagic
            pos <- putInt buf pos 4 (int64 BootVersion)
            pos <- putHash buf pos closure
            pos <- putHash buf pos digest
            pos <- putInt buf pos 4 (int64 length)
            if pos = BootManifestBytes then Some buf else None

/// Match an authenticated envelope to an authenticated package manifest.
let private pairBoot (target: string) (highWater: int64) (manifest: byte[]) (envelope: byte[]) : BootRelease option =
    let r : Reader = { Raw = envelope; Pos = 0; Good = true }
    let magic = getText r BootMagic.Length
    let version = getBounded r 4 BootVersion
    let closure = getHash r
    let digest = getHash r
    let length = getBounded r 4 MaxBootBytes
    if not r.Good || r.Pos <> envelope.Length then None
    elif magic <> BootMagic || version <> BootVersion || length < 1 then None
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
    match fetch "boot.manifest" BootManifestBytes with
    | None -> None
    | Some envelope ->
        if envelope.Length <> BootManifestBytes then None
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
//   - rbt-os.boot.000 ...: the EFI image, BootChunkBytes each except the last.
// Internal packages are UntrustedArtifact, and their fixed version lets equal
// chunks of different generations share storage. The root is pinned only after
// all of it has been verified from the store. Nothing here activates a profile,
// and opening a generation checks both signatures again. Calls must be serial.

/// No signed package may use this prefix.
[<Literal>]
let private ReservedPrefix = "rbt-os."

[<Literal>]
let private MetaPackage = "rbt-os.meta"

[<Literal>]
let private ChunkPrefix = "rbt-os.boot."

[<Literal>]
let private InternalVersion = "1"

[<Literal>]
let private ChunkAsset = "data"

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
    RootLease: Packages.ClosureGrant    // everything, never handed out
    PackageLease: Packages.ClosureGrant // signed packages only
    mutable IsOpen: bool
    /// The last verified EFI chunk of a partial read, or -1 and no bytes. The
    /// array never leaves this module; readers get copies.
    mutable CachedIndex: int
    mutable CachedChunk: byte[]
}

/// Package storage, hashing and callbacks can raise; that is a failure like any
/// other.
let private guarded (action: unit -> 'T option) : 'T option =
    try action ()
    with ex -> None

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
    match read "boot.manifest" BootManifestBytes with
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

let private chunkCount (length: int) : int = (length + BootChunkBytes - 1) / BootChunkBytes

let private chunkLength (length: int) (index: int) : int =
    let rest = length - index * BootChunkBytes
    if rest < BootChunkBytes then rest else BootChunkBytes

let private chunkName (index: int) : string = ChunkPrefix + decimal index 3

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

/// Install every part of a generation under `pin`; returns the refs of its root.
/// `fetch` must return private arrays.
let private importGeneration
    (store: Packages.PackageStore)
    (pin: Packages.ImportPin)
    (fetch: string -> int -> byte[] option)
    (evidence: Evidence)
    (boot: BootRelease)
    (packages: Release)
    : Packages.PackageRef[] option =
    match importObjects store fetch packages evidence.PackageEnvelope.Length with
    | Rejected _ -> None
    | Applied _ ->
        match commitInternal store pin MetaPackage (metaAssets evidence) with
        | None -> None
        | Some meta ->
            let chunks = chunkCount boot.Length
            let signed = packages.Refs.Length
            let refs = Array.zeroCreate<Packages.PackageRef> (signed + 1 + chunks)
            let mutable i = 0
            while i < signed do
                refs.[i] <- packages.Refs.[i]
                i <- i + 1
            refs.[signed] <- meta
            let mutable ok = true
            i <- 0
            while ok && i < chunks do
                let expected = chunkLength boot.Length i
                match fetch ("boot/" + decimal i 1) expected with
                | None -> ok <- false
                | Some data ->
                    if data.Length <> expected then ok <- false
                    else
                        let assets : (string * byte[])[] = [| (ChunkAsset, data) |]
                        match commitInternal store pin (chunkName i) assets with
                        | None -> ok <- false
                        | Some pkg -> refs.[signed + 1 + i] <- pkg
                i <- i + 1
            if ok then Some refs else None

/// Read one asset through a lease; Packages checks the whole package digest.
let private leasedAsset (lease: Packages.ClosureGrant) (name: string) (path: string) : byte[] option =
    match Packages.resolve lease name with
    | Packages.Err _ -> None
    | Packages.Ok view ->
        match Packages.openAsset view path with
        | Packages.Err _ -> None
        | Packages.Ok data -> Some data

let private leasedChunk (lease: Packages.ClosureGrant) (length: int) (index: int) : byte[] option =
    match leasedAsset lease (chunkName index) ChunkAsset with
    | None -> None
    | Some data -> if data.Length = chunkLength length index then Some data else None

let private sameRef (a: Packages.PackageRef) (b: Packages.PackageRef) : bool =
    a.Name = b.Name && a.Version = b.Version && a.DigestHex = b.DigestHex

let private containsRef (refs: Packages.PackageRef[]) (pkg: Packages.PackageRef) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < refs.Length do
        if sameRef refs.[i] pkg then found <- true
        i <- i + 1
    found

/// True when both hold the same refs in any order. `expected` has unique names.
let private sameRoot (expected: Packages.PackageRef[]) (actual: Packages.PackageRef[]) : bool =
    let mutable same = actual.Length = expected.Length
    let mutable i = 0
    while same && i < expected.Length do
        if not (containsRef actual expected.[i]) then same <- false
        i <- i + 1
    same

/// Index of the package called `name` in `refs`, or -1.
let private indexOfName (refs: Packages.PackageRef[]) (name: string) : int =
    let mutable at = -1
    let mutable i = 0
    while at < 0 && i < refs.Length do
        if refs.[i].Name = name then at <- i
        i <- i + 1
    at

/// True when `refs` holds internal package `name` with exactly `length` encoded
/// bytes. Reads no blob.
let private hasInternal (store: Packages.PackageStore) (refs: Packages.PackageRef[]) (name: string) (length: int) : bool =
    let at = indexOfName refs name
    if at < 0 || refs.[at].Version <> InternalVersion then false
    else
        match Packages.releaseBlobLength store refs.[at] with
        | Packages.Ok actual -> actual = length
        | Packages.Err _ -> false

/// True when `refs` is exactly the root of this release. The expected names are
/// distinct, so equal counts rule out additions. Reads no blob.
let private exactRoot
    (store: Packages.PackageStore)
    (refs: Packages.PackageRef[])
    (evidence: Evidence)
    (boot: BootRelease)
    (packages: Release)
    : bool =
    let chunks = chunkCount boot.Length
    let mutable ok = refs.Length = packages.Refs.Length + 1 + chunks
    let mutable i = 0
    while ok && i < packages.Refs.Length do
        if not (containsRef refs packages.Refs.[i]) then ok <- false
        else
            match Packages.releaseBlobLength store packages.Refs.[i] with
            | Packages.Ok length -> if length <> packages.Lengths.[i] then ok <- false
            | Packages.Err _ -> ok <- false
        i <- i + 1
    if ok then ok <- hasInternal store refs MetaPackage (metaBytes evidence)
    i <- 0
    while ok && i < chunks do
        let assets = assetBytes ChunkAsset (chunkLength boot.Length i)
        let name = chunkName i
        ok <- hasInternal store refs name (internalBytes name assets)
        i <- i + 1
    ok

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

/// Stream the stored EFI image, one chunk at a time, against its signed digest.
let private payloadIntact (lease: Packages.ClosureGrant) (boot: BootRelease) : bool =
    let digest =
        sha256With (fun absorb ->
            let chunks = chunkCount boot.Length
            let mutable ok = true
            let mutable i = 0
            while ok && i < chunks do
                match leasedChunk lease boot.Length i with
                | None -> ok <- false
                | Some data -> absorb data data.Length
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
            match readEvidence (fun (path: string) (_: int) -> leasedAsset root MetaPackage path) with
            | None -> None
            | Some evidence ->
                match authenticateEvidence target 0L verifyPackage verifyBoot evidence with
                | None -> None
                | Some (boot, packages) ->
                    if not (exactRoot store refs evidence boot packages) then None
                    elif not (packagesIntact root packages) || not (payloadIntact root boot) then None
                    else
                        match Packages.leaseRefs store packages.Refs with
                        | Packages.Err _ -> None
                        | Packages.Ok closure ->
                            let opened : OsGeneration = {
                                Owner = store
                                Boot = boot
                                RootRefs = refs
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
                    match Packages.beginImport store packages.Refs with
                    | Packages.Err _ -> None
                    | Packages.Ok pin ->
                        try
                            match importGeneration store pin captured evidence boot packages with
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
                        match readEvidence (fun (path: string) (_: int) -> leasedAsset lease MetaPackage path) with
                        | None -> None
                        | Some evidence ->
                            match authenticateEvidence target 0L verifyPackage verifyBoot evidence with
                            | None -> None
                            | Some (boot, packages) ->
                                if exactRoot store refs evidence boot packages then Some boot else None
                    finally
                        Packages.closeLease lease)

/// Signed generation number, or 0 when closed.
let generation (g: OsGeneration) : int64 = if g.IsOpen then g.Boot.Generation else 0L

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
        match Packages.resolve g.RootLease (chunkName index) with
        | Packages.Err _ -> None
        | Packages.Ok _ -> Some g.CachedChunk
    else
        dropCachedChunk g // so that at most one chunk is ever held
        match leasedChunk g.RootLease g.Boot.Length index with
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
                if whole && g.CachedIndex <> index then leasedChunk g.RootLease g.Boot.Length index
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
