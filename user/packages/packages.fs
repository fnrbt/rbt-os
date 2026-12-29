module Packages

// ============================================================================
// Content-addressed, immutable package store (Packages/1 + PackageStoreAdmin/1).
//
// Owned by Home (never the kernel), layered over BlockPool + BlockLease
// (or an ephemeral RAM BlockBackend for tests and isolated sessions).
//
// Provenance separation:
//   - TrustedManagedRbo: attested by rbt-compiler; eligible for native ring-0
//     loading via requireTrustedRbo -> ManagedLink.
//   - UntrustedArtifact: rejected by requireTrustedRbo (Err UntrustedForNative)
//     and restricted to ring-3 user processes (UserProcess).
//
// On-pool layout (inside BlockPool catalog on reserved VolumeId 1L):
//   - "__pkg/idx0": double-buffered index slot 0 (CRC-32-protected)
//   - "__pkg/idx1": double-buffered index slot 1 (CRC-32-protected)
//   - "<digestHex>": immutable package blob volume (64-char lowercase SHA-256)
//   - "__pkg/pending": BlockPool's intent for one volume being created or
//     deleted. While it exists, no volume can be; only gcUnreferenced clears it.
//
// Digest calculation (SHA-256; lib/crypto/sha256_stream.fs on RBT, .NET on host):
//   Canonical hash over domain tag, name, version, canonically sorted
//   dependencies, entrypoints, and canonically sorted assets (paths + bytes).
//   Provenance is intentionally excluded from the digest so that re-staging
//   identical bytes with conflicting provenance is detected and rejected.
// ============================================================================

[<Literal>]
let private BlockSize = 4096

[<Literal>]
let private IndexMagic = 0x494B5052u // "RPKI"

[<Literal>]
let private IndexVersion = 1

[<Literal>]
let private IndexHeaderBytes = 32

[<Literal>]
let private IndexHeaderCrcOff = 28

[<Literal>]
let private BlobMagic = 0x50544252u // "RBTP"

[<Literal>]
let private BlobVersion = 1

[<Literal>]
let private BlobHeaderBytes = 24

[<Literal>]
let private MaxPackagesLimit = 1024

[<Literal>]
let private MaxNameLen = 64

[<Literal>]
let private MaxVersionLen = 32

[<Literal>]
let private MaxProfileIdLen = 64

[<Literal>]
let private MaxProfilesLimit = 4096

/// Live leases and imports per mounted store.
[<Literal>]
let private MaxLivePins = 1024

[<Literal>]
let private DigestHexLen = 64

[<Literal>]
let private IndexVolName0 = "__pkg/idx0"

[<Literal>]
let private IndexVolName1 = "__pkg/idx1"

type Provenance =
    | TrustedManagedRbo
    | UntrustedArtifact

type PackageError =
    | AlreadyExists
    | NotFound
    | Denied
    | Revoked
    | InvalidName
    | InvalidAsset
    | UntrustedForNative
    | CorruptStore
    | QuotaExceeded
    | Lease of BlockLease.BlockError

type PackageResult<'T> =
    | Ok of 'T
    | Err of PackageError

type PackageRef = {
    Name: string
    Version: string
    DigestHex: string
}

type AssetInfo = {
    Path: string
    Size: int
}

type PackageManifest = {
    Ref: PackageRef
    Provenance: Provenance
    Dependencies: PackageRef[]
    Entrypoints: string[]
    Assets: AssetInfo[]
}

type private InstalledRecord = {
    Ref: PackageRef
    Provenance: Provenance
    BlobBytes: int
}

type private ProfileState = {
    ProfileId: string
    mutable BindingGen: int64
    mutable RevokeEpoch: int64
    mutable Refs: PackageRef[]
}

/// In-memory GC pin of one live lease or import. The store holds only live pins;
/// holders refer to them by id, and ids are never reused within a mount.
type private PinState = {
    Id: int64
    mutable PinnedRefs: PackageRef[]
}

/// Owned by one serialized service per mount; no operation is reentrant.
type PackageStore = private {
    Catalog: BlockPool.Catalog
    MaxPackages: int
    mutable Seq: int64
    mutable ActiveSlot: int
    mutable Packages: InstalledRecord[]
    mutable Profiles: ProfileState[]
    mutable Pins: PinState[]
    mutable NextPinId: int64
    /// Scratch cell for sameStore; its value has no meaning between calls.
    mutable IdentityProbe: int64
    /// Set by an uncertain index commit or an I/O failure while creating or
    /// deleting a volume: the disk may be ahead of memory, so every later
    /// mutation fails with this error until the store is remounted.
    mutable RemountRequired: PackageError option
    Scratch: byte[]
    ZeroBuf: byte[]
}

type private StagedAsset = {
    Path: string
    Data: byte[]
}

type Staging = private {
    Store: PackageStore
    Name: string
    Version: string
    Provenance: Provenance
    Deps: PackageRef[]
    Entrypoints: string[]
    mutable Assets: StagedAsset[]
    mutable Committed: bool
}

type ClosureGrant = private {
    Store: PackageStore
    Profile: ProfileState
    RevokeEpoch: int64
    BindingGen: int64
    AllowedRefs: PackageRef[]
    /// GC pin of a lease; 0L for a delegateClosure grant, which has none.
    PinId: int64
}

/// Keeps exact refs, installed or still to be imported, from being collected.
type ImportPin = private {
    Store: PackageStore
    ImportPinId: int64
}

type PackageView = private {
    Store: PackageStore
    Profile: ProfileState
    RevokeEpoch: int64
    Ref: PackageRef
    Provenance: Provenance
    BlobBytes: int
}

// ============================================================================
// Pure little-endian serialization, byte helpers & IEEE 802.3 CRC-32
// (zero System.* dependencies; identical on host FSI and rbtc --kernel)
// ============================================================================

let private crc32Update (crc0: uint32) (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable crc = crc0
    let mutable i = 0
    while i < len do
        crc <- crc ^^^ uint32 buf.[off + i]
        let mutable bit = 0
        while bit < 8 do
            if (crc &&& 1u) <> 0u then
                crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else
                crc <- crc >>> 1
            bit <- bit + 1
        i <- i + 1
    crc

let private crc32Bytes (buf: byte[]) (off: int) (len: int) : uint32 =
    (crc32Update 0xFFFFFFFFu buf off len) ^^^ 0xFFFFFFFFu

let private readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private readI32LE (buf: byte[]) (off: int) : int =
    int (readU32LE buf off)

let private writeI32LE (buf: byte[]) (off: int) (v: int) : unit =
    writeU32LE buf off (uint32 v)

let private readI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (readU32LE buf off)
    let hi = int64 (readU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private writeI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    writeU32LE buf off (uint32 (v &&& 0xFFFFFFFFL))
    writeU32LE buf (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFL))

let private zeroArray (buf: byte[]) : unit =
    let n = buf.Length
    let mutable i = 0
    while i < n do
        buf.[i] <- 0uy
        i <- i + 1

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        dst.[dstOff + i] <- src.[srcOff + i]
        i <- i + 1

let private cloneBytes (src: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> src.Length
    copyBytes src 0 out 0 src.Length
    out

let private encodeAscii (s: string) (dst: byte[]) (off: int) : unit =
    let n = s.Length
    let mutable i = 0
    while i < n do
        dst.[off + i] <- byte (int s.[i])
        i <- i + 1

let private decodeAscii (src: byte[]) (off: int) (len: int) : string =
    let mutable s = ""
    let mutable i = 0
    while i < len do
        s <- s + string (char (int src.[off + i]))
        i <- i + 1
    s

let private compareAscii (a: string) (b: string) : int =
    let na = a.Length
    let nb = b.Length
    let limit = if na < nb then na else nb
    let mutable i = 0
    let mutable cmp = 0
    while cmp = 0 && i < limit do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then cmp <- -1
        elif ca > cb then cmp <- 1
        i <- i + 1
    if cmp <> 0 then cmp
    elif na < nb then -1
    elif na > nb then 1
    else 0

let private comparePackageRef (a: PackageRef) (b: PackageRef) : int =
    let c1 = compareAscii a.Name b.Name
    if c1 <> 0 then c1
    else
        let c2 = compareAscii a.Version b.Version
        if c2 <> 0 then c2
        else compareAscii a.DigestHex b.DigestHex

let private sameRef (a: PackageRef) (b: PackageRef) : bool =
    a.Name = b.Name && a.Version = b.Version && a.DigestHex = b.DigestHex

let private provenanceToInt (p: Provenance) : int =
    match p with
    | UntrustedArtifact -> 0
    | TrustedManagedRbo -> 1

let private provenanceFromInt (v: int) : Provenance option =
    match v with
    | 0 -> Some UntrustedArtifact
    | 1 -> Some TrustedManagedRbo
    | _ -> None

// ============================================================================
// SHA-256 (RBT: Sha256Stream; host: .NET, so scripts can load this file alone)
// ============================================================================

/// Batches the digest's small fields so each one is not its own hash update.
type private DigestWriter = {
#if RBT
    Hash: Sha256Stream.Context
#else
    Hash: System.Security.Cryptography.IncrementalHash
#endif
    Pending: byte[]
    mutable PendingLen: int
}

#if RBT
let private hashUpdate (hash: Sha256Stream.Context) (data: byte[]) (count: int) : unit =
    Sha256Stream.update hash data 0 count

/// Lowercase hex digest of everything `feed` absorbs; raises if hashing fails.
let private hashWith (feed: Sha256Stream.Context -> unit) : string =
    Sha256Stream.requireHex (Sha256Stream.withHash None (fun hash ->
        feed hash
        Sha256Stream.finishHex hash))

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array.
let sha256Hex (data: byte[]) : string = Sha256Stream.hashHex data
#else
let private hashUpdate (hash: System.Security.Cryptography.IncrementalHash) (data: byte[]) (count: int) : unit =
    hash.AppendData(data, 0, count)

/// Lowercase hex digest of everything `feed` absorbs; raises if hashing fails.
let private hashWith (feed: System.Security.Cryptography.IncrementalHash -> unit) : string =
    use hash =
        System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256)
    feed hash
    System.Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array.
let sha256Hex (data: byte[]) : string =
    System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant()
#endif

let private digestFlush (w: DigestWriter) : unit =
    hashUpdate w.Hash w.Pending w.PendingLen
    w.PendingLen <- 0

let private digestU32LE (w: DigestWriter) (v: uint32) : unit =
    if w.Pending.Length - w.PendingLen < 4 then digestFlush w
    writeU32LE w.Pending w.PendingLen v
    w.PendingLen <- w.PendingLen + 4

/// Length-prefixed string, one byte per char.
let private digestAscii (w: DigestWriter) (s: string) : unit =
    digestU32LE w (uint32 s.Length)
    let mutable i = 0
    while i < s.Length do
        if w.PendingLen = w.Pending.Length then digestFlush w
        w.Pending.[w.PendingLen] <- byte (int s.[i])
        w.PendingLen <- w.PendingLen + 1
        i <- i + 1

/// Length-prefixed bytes, hashed straight from the source array.
let private digestBytes (w: DigestWriter) (data: byte[]) : unit =
    digestU32LE w (uint32 data.Length)
    digestFlush w
    hashUpdate w.Hash data data.Length

// ============================================================================
// Validation helpers
// ============================================================================

let private isPkgNameChar (c: int) : bool =
    (c >= 48 && c <= 57)   // '0'..'9'
    || (c >= 65 && c <= 90) // 'A'..'Z'
    || (c >= 97 && c <= 122) // 'a'..'z'
    || c = 45               // '-'
    || c = 46               // '.'
    || c = 95               // '_'

let private isValidPkgName (name: string) : bool =
    if isNull name then false
    else
        let n = name.Length
        if n < 1 || n > MaxNameLen || name = "." || name = ".." then false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < n do
                if not (isPkgNameChar (int name.[i])) then ok <- false
                i <- i + 1
            ok

let private isValidVersion (ver: string) : bool =
    if isNull ver then false
    else
        let n = ver.Length
        if n < 1 || n > MaxVersionLen then false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < n do
                let c = int ver.[i]
                if c < 33 || c > 126 || c = 47 || c = 92 then ok <- false
                i <- i + 1
            ok

/// True for a public profile id: 1..64 printable ASCII characters.
let isValidProfileId (profileId: string) : bool =
    if isNull profileId then false
    else
        let n = profileId.Length
        if n < 1 || n > MaxProfileIdLen then false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < n do
                let c = int profileId.[i]
                if c < 32 || c > 126 then ok <- false
                i <- i + 1
            ok

/// Internal per-profile release record id. The SOH prefix is rejected by
/// isValidProfileId, so no public API can name this record.
let private releaseRecordId (profileId: string) : string =
    string (char 1) + profileId

/// Internal record id of a named root. Like release records, the STX prefix
/// keeps it out of reach of every public profile API.
let private rootRecordId (key: string) : string =
    string (char 2) + key

let private isRootRecordId (storedId: string) : bool =
    storedId.Length > 0 && int storedId.[0] = 2

/// Profile ids accepted from the on-disk index: ordinary ids, release records,
/// and named roots.
let private isValidStoredProfileId (storedId: string) : bool =
    if isValidProfileId storedId then true
    elif isNull storedId || storedId.Length < 2 then false
    elif int storedId.[0] <> 1 && int storedId.[0] <> 2 then false
    else isValidProfileId (storedId.Substring(1, storedId.Length - 1))

let private isValidDigestHex (hex: string) : bool =
    if isNull hex || hex.Length <> DigestHexLen then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < DigestHexLen do
            let c = int hex.[i]
            let isHex = (c >= 48 && c <= 57) || (c >= 97 && c <= 102)
            if not isHex then ok <- false
            i <- i + 1
        ok

/// True when name, version, and digest are all well formed (not a lookup).
let isValidRef (r: PackageRef) : bool =
    isValidPkgName r.Name && isValidVersion r.Version && isValidDigestHex r.DigestHex

/// Strictly validate a package-relative asset path.
/// Rejects empty, leading '/', trailing '/', '//', '.', '..', '\\', NUL,
/// control chars, DEL, non-ASCII, segment len > 255, or depth > 32.
let private validateAssetPath (path: string) : PackageResult<string[]> =
    if isNull path then Err InvalidAsset
    else
        let n = path.Length
        if n = 0 then Err InvalidAsset
        elif int path.[0] = 47 || int path.[n - 1] = 47 then Err InvalidAsset
        else
            let buf = Array.zeroCreate<string> VfsScope.maxPathDepth
            let mutable count = 0
            let mutable pos = 0
            let mutable ok = true
            while ok && pos < n do
                let start = pos
                while ok && pos < n && int path.[pos] <> 47 do
                    let c = int path.[pos]
                    if c < 32 || c >= 127 || c = 92 then ok <- false
                    pos <- pos + 1
                if ok then
                    let segLen = pos - start
                    if segLen <= 0 || segLen > VfsScope.maxSegmentLen then
                        ok <- false
                    else
                        let seg = path.Substring(start, segLen)
                        if seg = "." || seg = ".." then
                            ok <- false
                        elif count >= VfsScope.maxPathDepth then
                            ok <- false
                        else
                            buf.[count] <- seg
                            count <- count + 1
                    if pos < n then
                        pos <- pos + 1
                        if pos >= n || int path.[pos] = 47 then ok <- false
            if not ok || count = 0 then Err InvalidAsset
            else Ok (Array.sub buf 0 count)

let private joinSegments (segs: string[]) : string =
    if segs.Length = 0 then ""
    else
        let mutable s = segs.[0]
        let mutable i = 1
        while i < segs.Length do
            s <- s + "/" + segs.[i]
            i <- i + 1
        s

let private isValidSegment (seg: string) : bool =
    if isNull seg then false
    else
        let n = seg.Length
        if n <= 0 || n > VfsScope.maxSegmentLen || seg = "." || seg = ".." then false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < n do
                let c = int seg.[i]
                if c < 32 || c >= 127 || c = 47 || c = 92 then ok <- false
                i <- i + 1
            ok

let private areValidSegments (segs: string[]) : bool =
    if isNull segs || segs.Length > VfsScope.maxPathDepth then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < segs.Length do
            if not (isValidSegment segs.[i]) then ok <- false
            i <- i + 1
        ok

let private splitValidatedPath (path: string) : string[] =
    match validateAssetPath path with
    | Ok segs -> segs
    | Err _ -> [||]

let private hasPrefix (segs: string[]) (prefix: string[]) : bool =
    if prefix.Length >= segs.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if segs.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private exactSegments (a: string[]) (b: string[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.Length do
            if a.[i] <> b.[i] then ok <- false
            i <- i + 1
        ok

let private copyRefs (refs: PackageRef[]) : PackageRef[] =
    let out = Array.zeroCreate<PackageRef> refs.Length
    let mutable i = 0
    while i < refs.Length do
        out.[i] <- refs.[i]
        i <- i + 1
    out

let private copyStrings (arr: string[]) : string[] =
    let out = Array.zeroCreate<string> arr.Length
    let mutable i = 0
    while i < arr.Length do
        out.[i] <- arr.[i]
        i <- i + 1
    out

let private sortAssetsInPlace (assets: StagedAsset[]) : unit =
    let n = assets.Length
    let mutable i = 1
    while i < n do
        let cur = assets.[i]
        let mutable j = i - 1
        while j >= 0 && compareAscii assets.[j].Path cur.Path > 0 do
            assets.[j + 1] <- assets.[j]
            j <- j - 1
        assets.[j + 1] <- cur
        i <- i + 1

let private sortRefsInPlace (refs: PackageRef[]) : unit =
    let n = refs.Length
    let mutable i = 1
    while i < n do
        let cur = refs.[i]
        let mutable j = i - 1
        while j >= 0 && comparePackageRef refs.[j] cur > 0 do
            refs.[j + 1] <- refs.[j]
            j <- j - 1
        refs.[j + 1] <- cur
        i <- i + 1

// ============================================================================
// Binary byte-buffer writer / reader helpers
// ============================================================================

let private writeAsciiBytes (buf: byte[]) (off: int) (s: string) : int =
    let n = s.Length
    writeI32LE buf off n
    encodeAscii s buf (off + 4)
    off + 4 + n

let private readAsciiBytes (buf: byte[]) (limit: int) (pos: int) : (string * int) option =
    if pos < 0 || pos > limit - 4 then None
    else
        let n = readI32LE buf pos
        if n < 0 || n > limit - (pos + 4) then None
        // No valid field exceeds a maximal asset path; bound untrusted decoding.
        elif n > VfsScope.maxPathDepth * (VfsScope.maxSegmentLen + 1) then None
        else
            let s = decodeAscii buf (pos + 4) n
            Some (s, pos + 4 + n)

// ============================================================================
// BlockPool volume I/O helpers
// ============================================================================

let private mapCatalogErr (e: BlockPool.CatalogError) : PackageError =
    match e with
    | BlockPool.AlreadyExists -> AlreadyExists
    | BlockPool.NotFound -> NotFound
    | BlockPool.CorruptCatalog -> CorruptStore
    | BlockPool.InvalidName -> InvalidName
    | BlockPool.Lease le -> Lease le

/// True if a failed volume creation, deletion or recovery may have reached the
/// disk. All other errors are refusals that leave memory and disk in step.
let private isUncertainVolumeErr (e: PackageError) : bool =
    match e with
    | Lease BlockLease.IoError -> true
    | _ -> false

/// Map an error of a dedicated catalog call, poisoning the store if uncertain.
let private noteVolumeErr (store: PackageStore) (e: BlockPool.CatalogError) : PackageError =
    let mapped = mapCatalogErr e
    if isUncertainVolumeErr mapped then store.RemountRequired <- Some mapped
    mapped

let private uninstallBlob (store: PackageStore) (digestHex: string) : PackageResult<unit> =
    match BlockPool.uninstallDedicated store.Catalog digestHex with
    | BlockPool.Ok () -> Ok ()
    | BlockPool.Err e -> Err (noteVolumeErr store e)

let private hasPendingVolume (entries: BlockPool.CatalogEntry[]) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < entries.Length do
        if entries.[i].Name = BlockPool.PendingVolumeName then found <- true
        i <- i + 1
    found

let private blocksForBytes (byteLen: int) : int =
    if byteLen <= 0 then 1
    else (byteLen + BlockSize - 1) / BlockSize

let private indexVolName (slot: int) : string =
    if slot = 0 then IndexVolName0 else IndexVolName1

type private IndexWrite =
    | IndexWritten
    /// Failed, and the new index cannot appear on remount.
    | IndexRejected of PackageError
    /// Failed, but the new index, or a volume created for it, may still appear
    /// on remount.
    | IndexUncertain of PackageError

/// A failed write or flush may still have persisted the whole new index, so
/// zero this slot's header block. The original error is always reported.
let private invalidateIndexSlot (sess: BlockLease.SessionGrant) (zeroBuf: byte[]) (original: PackageError) : IndexWrite =
    match BlockLease.writeBlock sess 0 zeroBuf 0 with
    | BlockLease.Err _ -> IndexUncertain original
    | BlockLease.Ok () ->
        match BlockLease.flush sess with
        | BlockLease.Err _ -> IndexUncertain original
        | BlockLease.Ok () -> IndexRejected original

/// Write an index slot volume. `volName` must never be the active slot.
let private writeIndexVolume (cat: BlockPool.Catalog) (scratch: byte[]) (zeroBuf: byte[]) (volName: string) (data: byte[]) (maxBlocksQuota: int) : IndexWrite =
    let needBlocks = blocksForBytes data.Length
    let maxBlks = if maxBlocksQuota > needBlocks then maxBlocksQuota else needBlocks
    let ownerRes =
        match BlockPool.openOwner cat volName with
        | BlockPool.Ok o -> Ok o
        | BlockPool.Err BlockPool.NotFound ->
            match BlockPool.provisionDedicated cat volName needBlocks maxBlks with
            | BlockPool.Ok o -> Ok o
            | BlockPool.Err e -> Err (mapCatalogErr e)
        | BlockPool.Err e -> Err (mapCatalogErr e)
    match ownerRes with
    // No index was written, but the catalog itself is now uncertain.
    | Err e when isUncertainVolumeErr e -> IndexUncertain e
    | Err e -> IndexRejected e
    | Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err e -> IndexRejected (Lease e)
        | BlockLease.Ok sess ->
            match BlockLease.capacity sess with
            | BlockLease.Err e -> IndexRejected (Lease e)
            | BlockLease.Ok curBlocks ->
                let resizeRes =
                    if curBlocks = needBlocks then BlockLease.Ok ()
                    else BlockLease.resize owner needBlocks
                match resizeRes with
                // The slot may still hold an earlier uncertain index.
                | BlockLease.Err e -> invalidateIndexSlot sess zeroBuf (Lease e)
                | BlockLease.Ok () ->
                    let mutable blk = 0
                    let mutable err : PackageError option = None
                    while blk < needBlocks && err.IsNone do
                        let srcOff = blk * BlockSize
                        let remLen = data.Length - srcOff
                        if remLen >= BlockSize then
                            copyBytes data srcOff scratch 0 BlockSize
                        else
                            copyBytes zeroBuf 0 scratch 0 BlockSize
                            if remLen > 0 then
                                copyBytes data srcOff scratch 0 remLen
                        match BlockLease.writeBlock sess blk scratch 0 with
                        | BlockLease.Ok () -> blk <- blk + 1
                        | BlockLease.Err e -> err <- Some (Lease e)
                    match err with
                    | Some e -> invalidateIndexSlot sess zeroBuf e
                    | None ->
                        match BlockLease.flush sess with
                        | BlockLease.Ok () -> IndexWritten
                        | BlockLease.Err e -> invalidateIndexSlot sess zeroBuf (Lease e)

let private readVolumeBytes (cat: BlockPool.Catalog) (scratch: byte[]) (volName: string) (maxBytes: int) : PackageResult<byte[]> =
    match BlockPool.openOwner cat volName with
    | BlockPool.Err e -> Err (mapCatalogErr e)
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner false with
        | BlockLease.Err e -> Err (Lease e)
        | BlockLease.Ok sess ->
            match BlockLease.capacity sess with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok blocks ->
                if blocks < 0 then Err CorruptStore
                elif int64 blocks * int64 BlockSize > int64 maxBytes then Err CorruptStore
                else
                    let totalBytes = blocks * BlockSize
                    let out = Array.zeroCreate<byte> totalBytes
                    let mutable blk = 0
                    let mutable err : PackageError option = None
                    while blk < blocks && err.IsNone do
                        match BlockLease.readBlock sess blk scratch 0 with
                        | BlockLease.Ok () ->
                            copyBytes scratch 0 out (blk * BlockSize) BlockSize
                            blk <- blk + 1
                        | BlockLease.Err e -> err <- Some (Lease e)
                    match err with
                    | Some e -> Err e
                    | None -> Ok out

/// Write a new blob volume. A failed write removes the volume again and reports
/// the write error; if that removal is itself uncertain, the store is poisoned.
let private writeNewImmutableVolume (store: PackageStore) (volName: string) (data: byte[]) : PackageResult<unit> =
    let scratch = store.Scratch
    let zeroBuf = store.ZeroBuf
    let needBlocks = blocksForBytes data.Length
    match BlockPool.provisionDedicated store.Catalog volName needBlocks needBlocks with
    | BlockPool.Err e -> Err (noteVolumeErr store e)
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err e ->
            uninstallBlob store volName |> ignore
            Err (Lease e)
        | BlockLease.Ok sess ->
            let mutable blk = 0
            let mutable err : PackageError option = None
            while blk < needBlocks && err.IsNone do
                let srcOff = blk * BlockSize
                let remLen = data.Length - srcOff
                if remLen >= BlockSize then
                    copyBytes data srcOff scratch 0 BlockSize
                else
                    copyBytes zeroBuf 0 scratch 0 BlockSize
                    if remLen > 0 then
                        copyBytes data srcOff scratch 0 remLen
                match BlockLease.writeBlock sess blk scratch 0 with
                | BlockLease.Ok () -> blk <- blk + 1
                | BlockLease.Err e -> err <- Some (Lease e)
            match err with
            | Some e ->
                uninstallBlob store volName |> ignore
                Err e
            | None ->
                match BlockLease.flush sess with
                | BlockLease.Ok () -> Ok ()
                | BlockLease.Err e ->
                    uninstallBlob store volName |> ignore
                    Err (Lease e)

// ============================================================================
// Lookup helpers
// ============================================================================

let private findInstalledByDigest (pkgs: InstalledRecord[]) (digestHex: string) : int =
    let mutable found = -1
    let mutable i = 0
    while i < pkgs.Length && found < 0 do
        if pkgs.[i].Ref.DigestHex = digestHex then found <- i
        i <- i + 1
    found

let private findInstalledByRef (pkgs: InstalledRecord[]) (r: PackageRef) : int =
    let mutable found = -1
    let mutable i = 0
    while i < pkgs.Length && found < 0 do
        if sameRef pkgs.[i].Ref r then found <- i
        i <- i + 1
    found

let private findProfileIndex (profiles: ProfileState[]) (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while i < profiles.Length && found < 0 do
        if profiles.[i].ProfileId = profileId then found <- i
        i <- i + 1
    found

// ============================================================================
// Double-buffered package store index serialization
// ============================================================================

/// Exact encoded index size, header included.
let private indexBytes (packages: InstalledRecord[]) (profiles: ProfileState[]) : int64 =
    let mutable size = int64 (IndexHeaderBytes + 8) // pkgCount (4) + profCount (4)
    let mutable i = 0
    while i < packages.Length do
        let p = packages.[i]
        size <- size + int64 ((4 + p.Ref.Name.Length) + (4 + p.Ref.Version.Length) + (4 + p.Ref.DigestHex.Length) + 8)
        i <- i + 1
    let mutable j = 0
    while j < profiles.Length do
        let pr = profiles.[j]
        size <- size + int64 ((4 + pr.ProfileId.Length) + 8 + 4)
        let mutable k = 0
        while k < pr.Refs.Length do
            let r = pr.Refs.[k]
            size <- size + int64 ((4 + r.Name.Length) + (4 + r.Version.Length) + (4 + r.DigestHex.Length))
            k <- k + 1
        j <- j + 1
    size

let private serializeIndex (seq: int64) (maxPackages: int) (packages: InstalledRecord[]) (profiles: ProfileState[]) : byte[] =
    let totalBytes = int (indexBytes packages profiles)
    let bodySize = totalBytes - IndexHeaderBytes
    let buf = Array.zeroCreate<byte> totalBytes
    let mutable pos = IndexHeaderBytes
    writeI32LE buf pos packages.Length; pos <- pos + 4
    writeI32LE buf pos profiles.Length; pos <- pos + 4

    let mutable i = 0
    while i < packages.Length do
        let p = packages.[i]
        pos <- writeAsciiBytes buf pos p.Ref.Name
        pos <- writeAsciiBytes buf pos p.Ref.Version
        pos <- writeAsciiBytes buf pos p.Ref.DigestHex
        writeI32LE buf pos (provenanceToInt p.Provenance); pos <- pos + 4
        writeI32LE buf pos p.BlobBytes; pos <- pos + 4
        i <- i + 1

    let mutable j = 0
    while j < profiles.Length do
        let pr = profiles.[j]
        pos <- writeAsciiBytes buf pos pr.ProfileId
        writeI64LE buf pos pr.BindingGen; pos <- pos + 8
        writeI32LE buf pos pr.Refs.Length; pos <- pos + 4
        let mutable k = 0
        while k < pr.Refs.Length do
            let r = pr.Refs.[k]
            pos <- writeAsciiBytes buf pos r.Name
            pos <- writeAsciiBytes buf pos r.Version
            pos <- writeAsciiBytes buf pos r.DigestHex
            k <- k + 1
        j <- j + 1

    let bodyCrc = crc32Bytes buf IndexHeaderBytes bodySize
    writeU32LE buf 0 IndexMagic
    writeI32LE buf 4 IndexVersion
    writeI64LE buf 8 seq
    writeI32LE buf 16 maxPackages
    writeI32LE buf 20 bodySize
    writeU32LE buf 24 bodyCrc
    let hdrCrc = crc32Bytes buf 0 IndexHeaderCrcOff
    writeU32LE buf IndexHeaderCrcOff hdrCrc
    buf

type private DecodedIndex = {
    Slot: int
    Seq: int64
    MaxPackages: int
    Packages: InstalledRecord[]
    Profiles: ProfileState[]
}

/// A decoded root must have an id unused by the `count` profiles before it and
/// a nonempty set of installed UntrustedArtifact refs with unique names.
let private isValidDecodedRoot (pkgs: InstalledRecord[]) (profs: ProfileState[]) (count: int) (rootId: string) (refs: PackageRef[]) : bool =
    let mutable ok = refs.Length > 0
    let mutable i = 0
    while ok && i < count do
        if profs.[i].ProfileId = rootId then ok <- false
        i <- i + 1
    i <- 0
    while ok && i < refs.Length do
        let idx = findInstalledByRef pkgs refs.[i]
        if idx < 0 then ok <- false
        elif pkgs.[idx].Provenance <> UntrustedArtifact then ok <- false
        else
            let mutable j = 0
            while ok && j < i do
                if refs.[j].Name = refs.[i].Name then ok <- false
                j <- j + 1
        i <- i + 1
    ok

let private decodeIndexSlot (slot: int) (raw: byte[]) : DecodedIndex option =
    if raw.Length < IndexHeaderBytes then None
    else
        let magic = readU32LE raw 0
        let ver = readI32LE raw 4
        let seq = readI64LE raw 8
        let maxPkgs = readI32LE raw 16
        let bodyLen = readI32LE raw 20
        let bodyCrc = readU32LE raw 24
        let storedHdrCrc = readU32LE raw IndexHeaderCrcOff
        let computedHdrCrc = crc32Bytes raw 0 IndexHeaderCrcOff
        if magic <> IndexMagic || ver <> IndexVersion || storedHdrCrc <> computedHdrCrc then None
        elif seq < 1L || maxPkgs < 1 || maxPkgs > MaxPackagesLimit then None
        elif bodyLen < 8 || bodyLen > raw.Length - IndexHeaderBytes then None
        elif crc32Bytes raw IndexHeaderBytes bodyLen <> bodyCrc then None
        else
            let limit = IndexHeaderBytes + bodyLen
            let pkgCount = readI32LE raw IndexHeaderBytes
            let profCount = readI32LE raw (IndexHeaderBytes + 4)
            if pkgCount < 0 || pkgCount > maxPkgs || profCount < 0 || profCount > MaxProfilesLimit then None
            else
                let mutable pos = IndexHeaderBytes + 8
                let mutable ok = true
                let pkgs = Array.zeroCreate<InstalledRecord> pkgCount
                let mutable i = 0
                while ok && i < pkgCount do
                    match readAsciiBytes raw limit pos with
                    | None -> ok <- false
                    | Some (name, p1) ->
                        match readAsciiBytes raw limit p1 with
                        | None -> ok <- false
                        | Some (verStr, p2) ->
                            match readAsciiBytes raw limit p2 with
                            | None -> ok <- false
                            | Some (digestHex, p3) ->
                                if p3 > limit - 8 then ok <- false
                                else
                                    let provInt = readI32LE raw p3
                                    let blobBytes = readI32LE raw (p3 + 4)
                                    pos <- p3 + 8
                                    let ref = { Name = name; Version = verStr; DigestHex = digestHex }
                                    match provenanceFromInt provInt with
                                    | None -> ok <- false
                                    | Some prov ->
                                        if not (isValidRef ref) || blobBytes < BlobHeaderBytes then
                                            ok <- false
                                        else
                                            // Reject duplicate digest entries.
                                            let mutable d = 0
                                            while ok && d < i do
                                                if pkgs.[d].Ref.DigestHex = digestHex then ok <- false
                                                d <- d + 1
                                            if ok then
                                                pkgs.[i] <- { Ref = ref; Provenance = prov; BlobBytes = blobBytes }
                    i <- i + 1

                let profs = Array.zeroCreate<ProfileState> profCount
                let mutable j = 0
                while ok && j < profCount do
                    match readAsciiBytes raw limit pos with
                    | None -> ok <- false
                    | Some (profId, p1) ->
                        if not (isValidStoredProfileId profId) || p1 > limit - 12 then ok <- false
                        else
                            let bindGen = readI64LE raw p1
                            let refCount = readI32LE raw (p1 + 8)
                            pos <- p1 + 12
                            if bindGen < 1L || refCount < 0 || refCount > maxPkgs then ok <- false
                            else
                                let refs = Array.zeroCreate<PackageRef> refCount
                                let mutable k = 0
                                while ok && k < refCount do
                                    match readAsciiBytes raw limit pos with
                                    | None -> ok <- false
                                    | Some (name, q1) ->
                                        match readAsciiBytes raw limit q1 with
                                        | None -> ok <- false
                                        | Some (verStr, q2) ->
                                            match readAsciiBytes raw limit q2 with
                                            | None -> ok <- false
                                            | Some (digestHex, q3) ->
                                                let r = { Name = name; Version = verStr; DigestHex = digestHex }
                                                if not (isValidRef r) then ok <- false
                                                else
                                                    refs.[k] <- r
                                                    pos <- q3
                                    k <- k + 1
                                if ok && isRootRecordId profId && not (isValidDecodedRoot pkgs profs j profId refs) then
                                    ok <- false
                                if ok then
                                    profs.[j] <- {
                                        ProfileId = profId
                                        BindingGen = bindGen
                                        RevokeEpoch = 0L
                                        Refs = refs
                                    }
                    j <- j + 1

                if not ok || pos <> limit then None
                else
                    Some {
                        Slot = slot
                        Seq = seq
                        MaxPackages = maxPkgs
                        Packages = pkgs
                        Profiles = profs
                    }

[<Literal>]
let private IndexMaxBlocks = 1024

/// Sanity limit on index reads: 64 MiB.
[<Literal>]
let private MaxIndexBytes = 67108864

let private tryCommitIndex (store: PackageStore) (nextPackages: InstalledRecord[]) (nextProfiles: ProfileState[]) : IndexWrite =
    match store.RemountRequired with
    | Some e -> IndexUncertain e
    | None ->
        let nextSeq = store.Seq + 1L
        let nextSlot = 1 - store.ActiveSlot
        let encoded = serializeIndex nextSeq store.MaxPackages nextPackages nextProfiles
        let res = writeIndexVolume store.Catalog store.Scratch store.ZeroBuf (indexVolName nextSlot) encoded IndexMaxBlocks
        match res with
        | IndexWritten ->
            store.Seq <- nextSeq
            store.ActiveSlot <- nextSlot
            store.Packages <- nextPackages
            store.Profiles <- nextProfiles
        | IndexRejected _ -> ()
        | IndexUncertain e -> store.RemountRequired <- Some e
        res

let private commitIndex (store: PackageStore) (nextPackages: InstalledRecord[]) (nextProfiles: ProfileState[]) : PackageResult<unit> =
    match tryCommitIndex store nextPackages nextProfiles with
    | IndexWritten -> Ok ()
    | IndexRejected e | IndexUncertain e -> Err e

// ============================================================================
// Package blob serialization, hashing & verification
// ============================================================================

let private computePackageDigest (name: string) (version: string) (deps: PackageRef[]) (entrypoints: string[]) (assets: StagedAsset[]) : string =
    // Raises if hashing fails, so no caller can commit or accept a bad digest.
    hashWith (fun hash ->
        let w = { Hash = hash; Pending = Array.zeroCreate<byte> 512; PendingLen = 0 }
        digestAscii w "RBTPKG1"
        digestAscii w name
        digestAscii w version
        digestU32LE w (uint32 deps.Length)
        let mutable i = 0
        while i < deps.Length do
            digestAscii w deps.[i].Name
            digestAscii w deps.[i].Version
            digestAscii w deps.[i].DigestHex
            i <- i + 1
        digestU32LE w (uint32 entrypoints.Length)
        i <- 0
        while i < entrypoints.Length do
            digestAscii w entrypoints.[i]
            i <- i + 1
        digestU32LE w (uint32 assets.Length)
        i <- 0
        while i < assets.Length do
            digestAscii w assets.[i].Path
            digestBytes w assets.[i].Data
            i <- i + 1
        digestFlush w)

/// Digest of an immutable package without dependencies whose only asset is its
/// single entrypoint. Pure: touches no store. Inputs must already be validated
/// (name, version, and asset path/data as staging requires); they are not
/// checked here. The digest excludes provenance, so the caller must verify
/// provenance separately.
let singleEntrypointDigest (name: string) (version: string) (path: string) (data: byte[]) : string =
    computePackageDigest name version [||] [| path |] [| { Path = path; Data = data } |]

/// As singleEntrypointDigest, for a plain data package: one asset, with no
/// dependencies and no entrypoints.
let singleAssetDigest (name: string) (version: string) (path: string) (data: byte[]) : string =
    computePackageDigest name version [||] [||] [| { Path = path; Data = data } |]

let private serializeBlob(name: string) (version: string) (provenance: Provenance) (deps: PackageRef[]) (entrypoints: string[]) (assets: StagedAsset[]) : byte[] =
    let mutable payloadLen = (4 + name.Length) + (4 + version.Length) + 4 + 4 + 4
    let mutable i = 0
    while i < deps.Length do
        payloadLen <- payloadLen + (4 + deps.[i].Name.Length) + (4 + deps.[i].Version.Length) + (4 + deps.[i].DigestHex.Length)
        i <- i + 1
    i <- 0
    while i < entrypoints.Length do
        payloadLen <- payloadLen + (4 + entrypoints.[i].Length)
        i <- i + 1
    i <- 0
    while i < assets.Length do
        payloadLen <- payloadLen + (4 + assets.[i].Path.Length) + 4 + assets.[i].Data.Length
        i <- i + 1

    let buf = Array.zeroCreate<byte> (BlobHeaderBytes + payloadLen)
    let mutable pos = BlobHeaderBytes
    pos <- writeAsciiBytes buf pos name
    pos <- writeAsciiBytes buf pos version

    writeI32LE buf pos deps.Length; pos <- pos + 4
    i <- 0
    while i < deps.Length do
        pos <- writeAsciiBytes buf pos deps.[i].Name
        pos <- writeAsciiBytes buf pos deps.[i].Version
        pos <- writeAsciiBytes buf pos deps.[i].DigestHex
        i <- i + 1

    writeI32LE buf pos entrypoints.Length; pos <- pos + 4
    i <- 0
    while i < entrypoints.Length do
        pos <- writeAsciiBytes buf pos entrypoints.[i]
        i <- i + 1

    writeI32LE buf pos assets.Length; pos <- pos + 4
    i <- 0
    while i < assets.Length do
        pos <- writeAsciiBytes buf pos assets.[i].Path
        writeI32LE buf pos assets.[i].Data.Length; pos <- pos + 4
        if assets.[i].Data.Length > 0 then
            copyBytes assets.[i].Data 0 buf pos assets.[i].Data.Length
            pos <- pos + assets.[i].Data.Length
        i <- i + 1

    let crc = crc32Bytes buf BlobHeaderBytes payloadLen
    writeU32LE buf 0 BlobMagic
    writeI32LE buf 4 BlobVersion
    writeI32LE buf 8 (provenanceToInt provenance)
    writeI32LE buf 12 payloadLen
    writeI32LE buf 16 assets.Length
    writeU32LE buf 20 crc
    buf

type private DecodedBlob = {
    Manifest: PackageManifest
    Assets: StagedAsset[]
}

let private decodeAndVerifyBlob (expectedRef: PackageRef) (expectedProv: Provenance) (expectedBytes: int) (raw: byte[]) : PackageResult<DecodedBlob> =
    if expectedBytes < BlobHeaderBytes || expectedBytes > raw.Length then Err CorruptStore
    else
        let magic = readU32LE raw 0
        let ver = readI32LE raw 4
        let provInt = readI32LE raw 8
        let payloadLen = readI32LE raw 12
        let assetCount = readI32LE raw 16
        let storedCrc = readU32LE raw 20
        if magic <> BlobMagic || ver <> BlobVersion then Err CorruptStore
        elif payloadLen < 0 || BlobHeaderBytes + payloadLen <> expectedBytes then Err CorruptStore
        elif assetCount < 0 then Err CorruptStore
        elif crc32Bytes raw BlobHeaderBytes payloadLen <> storedCrc then Err CorruptStore
        else
            match provenanceFromInt provInt with
            | None -> Err CorruptStore
            | Some prov when prov <> expectedProv -> Err CorruptStore
            | Some prov ->
                let limit = BlobHeaderBytes + payloadLen
                let mutable pos = BlobHeaderBytes
                let mutable ok = true
                let nameOpt = readAsciiBytes raw limit pos
                match nameOpt with
                | None -> Err CorruptStore
                | Some (name, p1) ->
                    match readAsciiBytes raw limit p1 with
                    | None -> Err CorruptStore
                    | Some (verStr, p2) ->
                        if name <> expectedRef.Name || verStr <> expectedRef.Version || p2 > limit - 4 then Err CorruptStore
                        else
                            let depCount = readI32LE raw p2
                            pos <- p2 + 4
                            if depCount < 0 || depCount > 4096 then Err CorruptStore
                            else
                                let deps = Array.zeroCreate<PackageRef> depCount
                                let mutable i = 0
                                while ok && i < depCount do
                                    match readAsciiBytes raw limit pos with
                                    | None -> ok <- false
                                    | Some (dn, d1) ->
                                        match readAsciiBytes raw limit d1 with
                                        | None -> ok <- false
                                        | Some (dv, d2) ->
                                            match readAsciiBytes raw limit d2 with
                                            | None -> ok <- false
                                            | Some (dh, d3) ->
                                                let dr = { Name = dn; Version = dv; DigestHex = dh }
                                                if not (isValidRef dr) then ok <- false
                                                else
                                                    deps.[i] <- dr
                                                    pos <- d3
                                    i <- i + 1
                                if not ok || pos > limit - 4 then Err CorruptStore
                                else
                                    let epCount = readI32LE raw pos
                                    pos <- pos + 4
                                    if epCount < 0 || epCount > 4096 then Err CorruptStore
                                    else
                                        let eps = Array.zeroCreate<string> epCount
                                        i <- 0
                                        while ok && i < epCount do
                                            match readAsciiBytes raw limit pos with
                                            | None -> ok <- false
                                            | Some (ep, e1) ->
                                                match validateAssetPath ep with
                                                | Err _ -> ok <- false
                                                | Ok _ ->
                                                    eps.[i] <- ep
                                                    pos <- e1
                                            i <- i + 1
                                        if not ok || pos > limit - 4 then Err CorruptStore
                                        else
                                            let aCount = readI32LE raw pos
                                            pos <- pos + 4
                                            // Each asset needs at least 9 bytes: path length, 1-char path, data length.
                                            if aCount <> assetCount || aCount > (limit - pos) / 9 then Err CorruptStore
                                            else
                                                let assets =Array.zeroCreate<StagedAsset> aCount
                                                let infos = Array.zeroCreate<AssetInfo> aCount
                                                i <- 0
                                                while ok && i < aCount do
                                                    match readAsciiBytes raw limit pos with
                                                    | None -> ok <- false
                                                    | Some (apath, a1) ->
                                                        match validateAssetPath apath with
                                                        | Err _ -> ok <- false
                                                        | Ok _ ->
                                                            if a1 > limit - 4 then ok <- false
                                                            else
                                                                let dlen = readI32LE raw a1
                                                                let dstart = a1 + 4
                                                                if dlen < 0 || dlen > limit - dstart then ok <- false
                                                                else
                                                                    let data = Array.zeroCreate<byte> dlen
                                                                    if dlen > 0 then
                                                                        copyBytes raw dstart data 0 dlen
                                                                    assets.[i] <- { Path = apath; Data = data }
                                                                    infos.[i] <- { Path = apath; Size = dlen }
                                                                    pos <- dstart + dlen
                                                    i <- i + 1
                                                if not ok || pos <> limit then Err CorruptStore
                                                else
                                                    let computedDigest = computePackageDigest name verStr deps eps assets
                                                    if computedDigest <> expectedRef.DigestHex then Err CorruptStore
                                                    else
                                                        Ok {
                                                            Manifest = {
                                                                Ref = expectedRef
                                                                Provenance = prov
                                                                Dependencies = deps
                                                                Entrypoints = eps
                                                                Assets = infos
                                                            }
                                                            Assets = assets
                                                        }

// ============================================================================
// Installed blob access
// ============================================================================

/// Read an installed blob volume, including block padding, without verifying it.
let private readInstalledRaw (store: PackageStore) (record: InstalledRecord) : PackageResult<byte[]> =
    if record.BlobBytes > 0x7FFFFFFF - BlockSize then Err CorruptStore
    else
        match readVolumeBytes store.Catalog store.Scratch record.Ref.DigestHex (record.BlobBytes + BlockSize) with
        | Err NotFound -> Err CorruptStore // indexed blob has no volume
        | Err e -> Err e
        | Ok raw ->
            if raw.Length < record.BlobBytes then Err CorruptStore
            else Ok raw

/// Decoded blobs must match what staging produces: sorted dependencies,
/// strictly sorted assets, and unique entrypoints that name an asset.
let private isCanonicalBlob (blob: DecodedBlob) : bool =
    let deps = blob.Manifest.Dependencies
    let eps = blob.Manifest.Entrypoints
    let assets = blob.Assets
    let mutable ok = true
    let mutable i = 1
    while ok && i < deps.Length do
        if comparePackageRef deps.[i - 1] deps.[i] > 0 then ok <- false
        i <- i + 1
    i <- 1
    while ok && i < assets.Length do
        if compareAscii assets.[i - 1].Path assets.[i].Path >= 0 then ok <- false
        i <- i + 1
    i <- 0
    while ok && i < eps.Length do
        let mutable j = 0
        while ok && j < i do
            if eps.[j] = eps.[i] then ok <- false
            j <- j + 1
        // Assets are known to be strictly sorted here.
        let mutable lo = 0
        let mutable hi = assets.Length
        let mutable found = false
        while ok && not found && lo < hi do
            let mid = lo + (hi - lo) / 2
            let c = compareAscii assets.[mid].Path eps.[i]
            if c = 0 then found <- true
            elif c < 0 then lo <- mid + 1
            else hi <- mid
        if not found then ok <- false
        i <- i + 1
    ok

let private isGrantLive (grant: ClosureGrant) : bool =
    grant.Profile.RevokeEpoch = grant.RevokeEpoch

let private isViewLive (view: PackageView) : bool =
    view.Profile.RevokeEpoch = view.RevokeEpoch

/// Live, and its exact package has not been garbage-collected.
let private isViewInstalled (view: PackageView) : bool =
    isViewLive view && findInstalledByRef view.Store.Packages view.Ref >= 0

let private loadViewBlob (view: PackageView) : PackageResult<DecodedBlob> =
    if not (isViewLive view) then Err Revoked
    else
        let idx = findInstalledByRef view.Store.Packages view.Ref
        if idx < 0 then Err Revoked
        else
            match readVolumeBytes view.Store.Catalog view.Store.Scratch view.Ref.DigestHex (view.BlobBytes + BlockSize) with
            | Err e -> Err e
            | Ok raw -> decodeAndVerifyBlob view.Ref view.Provenance view.BlobBytes raw

/// On-demand range read from a BlockPool volume without allocating or reading
/// blocks outside `[byteOffset, byteOffset + byteLen)`.
let private readVolumeRange (cat: BlockPool.Catalog) (scratch: byte[]) (volName: string) (byteOffset: int64) (byteLen: int) (maxVolumeBytes: int64) : PackageResult<byte[]> =
    if byteOffset < 0L || byteLen < 0 then Err InvalidAsset
    elif byteLen = 0 then Ok [||]
    else
        match BlockPool.openOwner cat volName with
        | BlockPool.Err e -> Err (mapCatalogErr e)
        | BlockPool.Ok owner ->
            match BlockLease.delegateSession owner false with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok sess ->
                match BlockLease.capacity sess with
                | BlockLease.Err e -> Err (Lease e)
                | BlockLease.Ok blocks ->
                    if blocks < 0 then Err CorruptStore
                    else
                        let totalBytes = int64 blocks * int64 BlockSize
                        if byteOffset > maxVolumeBytes || int64 byteLen > maxVolumeBytes - byteOffset ||
                           byteOffset > totalBytes || int64 byteLen > totalBytes - byteOffset then
                            Err CorruptStore
                        else
                            let out = Array.zeroCreate<byte> byteLen
                            let bs64 = int64 BlockSize
                            let mutable copied = 0
                            let mutable err : PackageError option = None
                            while copied < byteLen && err.IsNone do
                                let curPos = byteOffset + int64 copied
                                let blk = int (curPos / bs64)
                                let inBlk = int (curPos % bs64)
                                let avail = BlockSize - inBlk
                                let take = if byteLen - copied < avail then byteLen - copied else avail
                                match BlockLease.readBlock sess blk scratch 0 with
                                | BlockLease.Ok () ->
                                    copyBytes scratch inBlk out copied take
                                    copied <- copied + take
                                | BlockLease.Err e -> err <- Some (Lease e)
                            match err with
                            | Some e -> Err e
                            | None -> Ok out

/// Scan a package volume's metadata header block-by-block using a single 4 KiB
/// scratch buffer (skipping asset payloads without reading payload blocks) to
/// find an asset's exact `(dataOffsetInVolume, dataSize)`.
let private locateAssetInVolume (view: PackageView) (path: string) : PackageResult<struct (int64 * int64)> =
    if not (isViewLive view) then Err Revoked
    elif findInstalledByRef view.Store.Packages view.Ref < 0 then Err Revoked
    else
        match BlockPool.openOwner view.Store.Catalog view.Ref.DigestHex with
        | BlockPool.Err e -> Err (mapCatalogErr e)
        | BlockPool.Ok owner ->
            match BlockLease.delegateSession owner false with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok sess ->
                match BlockLease.capacity sess with
                | BlockLease.Err e -> Err (Lease e)
                | BlockLease.Ok blocks ->
                    let expectedBytes = view.BlobBytes
                    if blocks < 0 || expectedBytes < BlobHeaderBytes ||
                       int64 expectedBytes > int64 blocks * int64 BlockSize then
                        Err CorruptStore
                    else
                        let scratch = view.Store.Scratch
                        let mutable cachedBlk = -1
                        let bs64 = int64 BlockSize
                        let ensureBlk blk =
                            if cachedBlk = blk then Ok ()
                            else
                                match BlockLease.readBlock sess blk scratch 0 with
                                | BlockLease.Ok () ->
                                    cachedBlk <- blk
                                    Ok ()
                                | BlockLease.Err e -> Err (Lease e)
                        let readExact (pos: int64) (dst: byte[]) (len: int) : PackageResult<unit> =
                            if pos < 0L || len < 0 || pos > int64 expectedBytes - int64 len then Err CorruptStore
                            else
                                let mutable copied = 0
                                let mutable err : PackageError option = None
                                while copied < len && err.IsNone do
                                    let cur = pos + int64 copied
                                    let blk = int (cur / bs64)
                                    let inBlk = int (cur % bs64)
                                    let avail = BlockSize - inBlk
                                    let take = if len - copied < avail then len - copied else avail
                                    match ensureBlk blk with
                                    | Err e -> err <- Some e
                                    | Ok () ->
                                        copyBytes scratch inBlk dst copied take
                                        copied <- copied + take
                                match err with
                                | Some e -> Err e
                                | None -> Ok ()
                        let hdr = Array.zeroCreate<byte> BlobHeaderBytes
                        match readExact 0L hdr BlobHeaderBytes with
                        | Err e -> Err e
                        | Ok () ->
                            let magic = readU32LE hdr 0
                            let ver = readI32LE hdr 4
                            let provInt = readI32LE hdr 8
                            let payloadLen = readI32LE hdr 12
                            let assetCount = readI32LE hdr 16
                            if magic <> BlobMagic || ver <> BlobVersion ||
                               payloadLen < 0 || BlobHeaderBytes + payloadLen <> expectedBytes ||
                               assetCount < 0 then
                                Err CorruptStore
                            else
                                match provenanceFromInt provInt with
                                | None -> Err CorruptStore
                                | Some prov when prov <> view.Provenance -> Err CorruptStore
                                | Some _ ->
                                    let limit = int64 (BlobHeaderBytes + payloadLen)
                                    let lenBuf = Array.zeroCreate<byte> 4
                                    let readI32At pos =
                                        match readExact pos lenBuf 4 with
                                        | Err e -> Err e
                                        | Ok () -> Ok (readI32LE lenBuf 0)
                                    let readStrAt pos =
                                        match readI32At pos with
                                        | Err e -> Err e
                                        | Ok slen ->
                                            if slen < 0 || pos + 4L + int64 slen > limit then Err CorruptStore
                                            else
                                                let sbuf = Array.zeroCreate<byte> slen
                                                match readExact (pos + 4L) sbuf slen with
                                                | Err e -> Err e
                                                | Ok () -> Ok (decodeAscii sbuf 0 slen, pos + 4L + int64 slen)
                                    let skipStrAt pos =
                                        match readI32At pos with
                                        | Err e -> Err e
                                        | Ok slen ->
                                            if slen < 0 || pos + 4L + int64 slen > limit then Err CorruptStore
                                            else Ok (pos + 4L + int64 slen)
                                    let mutable pos = int64 BlobHeaderBytes
                                    let mutable err : PackageError option = None
                                    let nameRes = readStrAt pos
                                    match nameRes with
                                    | Err e -> err <- Some e
                                    | Ok (name, p1) ->
                                        match readStrAt p1 with
                                        | Err e -> err <- Some e
                                        | Ok (verStr, p2) ->
                                            if name <> view.Ref.Name || verStr <> view.Ref.Version then
                                                err <- Some CorruptStore
                                            else
                                                match readI32At p2 with
                                                | Err e -> err <- Some e
                                                | Ok depCount ->
                                                    if depCount < 0 || depCount > 4096 then err <- Some CorruptStore
                                                    else
                                                        pos <- p2 + 4L
                                                        let mutable di = 0
                                                        while di < depCount && err.IsNone do
                                                            match skipStrAt pos with
                                                            | Err e -> err <- Some e
                                                            | Ok q1 ->
                                                                match skipStrAt q1 with
                                                                | Err e -> err <- Some e
                                                                | Ok q2 ->
                                                                    match skipStrAt q2 with
                                                                    | Err e -> err <- Some e
                                                                    | Ok q3 -> pos <- q3
                                                            di <- di + 1
                                    if err.IsNone then
                                        match readI32At pos with
                                        | Err e -> err <- Some e
                                        | Ok epCount ->
                                            if epCount < 0 || epCount > 4096 then err <- Some CorruptStore
                                            else
                                                pos <- pos + 4L
                                                let mutable ei = 0
                                                while ei < epCount && err.IsNone do
                                                    match skipStrAt pos with
                                                    | Err e -> err <- Some e
                                                    | Ok q1 -> pos <- q1
                                                    ei <- ei + 1
                                    match err with
                                    | Some e -> Err e
                                    | None ->
                                        match readI32At pos with
                                        | Err e -> Err e
                                        | Ok aCount ->
                                            if aCount <> assetCount then Err CorruptStore
                                            else
                                                pos <- pos + 4L
                                                let mutable found : struct (int64 * int64) option = None
                                                let mutable ai = 0
                                                while ai < aCount && err.IsNone && found.IsNone do
                                                    match readStrAt pos with
                                                    | Err e -> err <- Some e
                                                    | Ok (apath, a1) ->
                                                        match validateAssetPath apath with
                                                        | Err _ -> err <- Some CorruptStore
                                                        | Ok _ ->
                                                            match readI32At a1 with
                                                            | Err e -> err <- Some e
                                                            | Ok dlen ->
                                                                let dstart = a1 + 4L
                                                                if dlen < 0 || dstart + int64 dlen > limit then
                                                                    err <- Some CorruptStore
                                                                else
                                                                    if apath = path then
                                                                        found <- Some (struct (dstart, int64 dlen))
                                                                    pos <- dstart + int64 dlen
                                                    ai <- ai + 1
                                                match err with
                                                | Some e -> Err e
                                                | None ->
                                                    match found with
                                                    | Some loc -> Ok loc
                                                    | None -> Err NotFound


// ============================================================================
// Admin / Installer API (PackageStoreAdmin/1 — Home / installer only)
// ============================================================================

/// Format a BlockBackend as a new content-addressed package store.
let createStore (backend: BlockLease.BlockBackend) (maxPackages: int) : PackageResult<PackageStore> =
    if maxPackages < 1 || maxPackages > MaxPackagesLimit then
        Err (Lease BlockLease.InvalidArg)
    else
        // Volumes: 1 (catalog) + 2 (double-buffered index) + maxPackages blobs.
        let maxVolumes = maxPackages + 3
        match BlockPool.formatAndOpen backend maxVolumes with
        | BlockPool.Err e -> Err (mapCatalogErr e)
        | BlockPool.Ok cat ->
            let scratch = Array.zeroCreate<byte> BlockSize
            let zeroBuf = Array.zeroCreate<byte> BlockSize
            let emptyPkgs : InstalledRecord[] = [||]
            let emptyProfs : ProfileState[] = [||]
            let initIndex = serializeIndex 1L maxPackages emptyPkgs emptyProfs
            match writeIndexVolume cat scratch zeroBuf IndexVolName0 initIndex IndexMaxBlocks with
            | IndexRejected e | IndexUncertain e -> Err e
            | IndexWritten ->
                Ok {
                    Catalog = cat
                    MaxPackages = maxPackages
                    Seq = 1L
                    ActiveSlot = 0
                    Packages = emptyPkgs
                    Profiles = emptyProfs
                    Pins = [||]
                    NextPinId = 1L
                    IdentityProbe = 0L
                    RemountRequired = None
                    Scratch = scratch
                    ZeroBuf = zeroBuf
                }

/// Mount an existing package store without ever auto-formatting. Writes nothing:
/// an interrupted volume change stays pending until gcUnreferenced.
let mountStore (backend: BlockLease.BlockBackend) : PackageResult<PackageStore> =
    match BlockPool.mountAndOpen backend with
    | BlockPool.Err e -> Err (mapCatalogErr e)
    | BlockPool.Ok cat ->
        let scratch = Array.zeroCreate<byte> BlockSize
        let zeroBuf = Array.zeroCreate<byte> BlockSize
        let s0 =
            match readVolumeBytes cat scratch IndexVolName0 MaxIndexBytes with
            | Ok raw -> decodeIndexSlot 0 raw
            | Err _ -> None
        let s1 =
            match readVolumeBytes cat scratch IndexVolName1 MaxIndexBytes with
            | Ok raw -> decodeIndexSlot 1 raw
            | Err _ -> None
        let chosen =
            match s0, s1 with
            | None, None -> None
            | Some a, None -> Some a
            | None, Some b -> Some b
            | Some a, Some b -> if a.Seq >= b.Seq then Some a else Some b
        match chosen with
        | None -> Err CorruptStore
        | Some idx ->
            Ok {
                Catalog = cat
                MaxPackages = idx.MaxPackages
                Seq = idx.Seq
                ActiveSlot = idx.Slot
                Packages = idx.Packages
                Profiles = idx.Profiles
                Pins = [||]
                NextPinId = 1L
                IdentityProbe = 0L
                RemountRequired = None
                Scratch = scratch
                ZeroBuf = zeroBuf
            }

/// Begin staging a new package manifest with explicit provenance.
let beginStage
    (store: PackageStore)
    (name: string)
    (version: string)
    (provenance: Provenance)
    (deps: PackageRef[])
    (entrypoints: string[])
    : PackageResult<Staging> =
    if not (isValidPkgName name) || not (isValidVersion version) then
        Err InvalidName
    elif isNull deps || isNull entrypoints then
        Err InvalidAsset
    else
        let mutDeps = copyRefs deps
        let mutable ok = true
        let mutable i = 0
        while ok && i < mutDeps.Length do
            if not (isValidRef mutDeps.[i]) then ok <- false
            i <- i + 1
        if not ok then Err InvalidName
        else
            sortRefsInPlace mutDeps
            let eps = copyStrings entrypoints
            i <- 0
            while ok && i < eps.Length do
                match validateAssetPath eps.[i] with
                | Err _ -> ok <- false
                | Ok _ ->
                    let mutable j = 0
                    while ok && j < i do
                        if eps.[j] = eps.[i] then ok <- false
                        j <- j + 1
                i <- i + 1
            if not ok then Err InvalidAsset
            else
                Ok {
                    Store = store
                    Name = name
                    Version = version
                    Provenance = provenance
                    Deps = mutDeps
                    Entrypoints = eps
                    Assets = [||]
                    Committed = false
                }

/// Add a validated relative asset to a staged package.
let addAsset (st: Staging) (path: string) (data: byte[]) : PackageResult<unit> =
    if st.Committed then Err AlreadyExists
    elif isNull data then Err InvalidAsset
    else
        match validateAssetPath path with
        | Err e -> Err e
        | Ok _ ->
            let mutable dup = false
            let mutable i = 0
            while i < st.Assets.Length && not dup do
                if st.Assets.[i].Path = path then dup <- true
                i <- i + 1
            if dup then Err AlreadyExists
            else
                let oldLen = st.Assets.Length
                let next = Array.zeroCreate<StagedAsset> (oldLen + 1)
                let mutable j = 0
                while j < oldLen do
                    next.[j] <- st.Assets.[j]
                    j <- j + 1
                next.[oldLen] <- { Path = path; Data = cloneBytes data }
                st.Assets <- next
                Ok ()

/// Write a new immutable blob volume, then index it. The caller must already
/// have checked that the digest is not indexed; any volume with that name is
/// therefore an orphan of an interrupted install and is replaced.
let private persistNewPackage (store: PackageStore) (pkgRef: PackageRef) (provenance: Provenance) (blob: byte[]) : PackageResult<unit> =
    // Checked before touching volumes: an apparent orphan may be indexed on disk.
    if store.RemountRequired.IsSome then
        Err store.RemountRequired.Value
    elif store.Packages.Length >= store.MaxPackages || blob.Length > 0x7FFFFFFF - BlockSize then
        Err QuotaExceeded
    // Every volume change would be refused with this error until GC recovers;
    // refuse before the orphan path below writes an index for nothing.
    elif hasPendingVolume (BlockPool.listEntries store.Catalog) then
        Err (Lease BlockLease.PoolFull)
    else
        let digestHex = pkgRef.DigestHex
        let written =
            match writeNewImmutableVolume store digestHex blob with
            | Err AlreadyExists ->
                // The inactive slot may be an older index that still names this
                // volume: overwrite it with the current state before deleting.
                match commitIndex store store.Packages store.Profiles with
                | Err e -> Err e
                | Ok () ->
                    match uninstallBlob store digestHex with
                    | Err e -> Err e
                    | Ok () -> writeNewImmutableVolume store digestHex blob
            | res -> res
        match written with
        | Err e -> Err e
        | Ok () ->
            let oldLen = store.Packages.Length
            let nextPkgs = Array.zeroCreate<InstalledRecord> (oldLen + 1)
            let mutable k = 0
            while k < oldLen do
                nextPkgs.[k] <- store.Packages.[k]
                k <- k + 1
            nextPkgs.[oldLen] <- {
                Ref = pkgRef
                Provenance = provenance
                BlobBytes = blob.Length
            }
            match tryCommitIndex store nextPkgs store.Profiles with
            | IndexWritten -> Ok ()
            | IndexRejected e ->
                uninstallBlob store digestHex |> ignore
                Err e
            // A persisted index may reference the blob: keep it. After a remount
            // it is either indexed or an orphan that a retry replaces.
            | IndexUncertain e -> Err e

/// Canonically sort assets, compute SHA-256 over manifest+assets, and commit
/// the immutable blob volume and store index.
/// Idempotent if the same digest exists with matching provenance; returns
/// Err Denied if the same digest exists with conflicting provenance.
let commitStage (st: Staging) : PackageResult<PackageRef> =
    if st.Committed then Err AlreadyExists
    else
        let assets = Array.zeroCreate<StagedAsset> st.Assets.Length
        let mutable i = 0
        while i < st.Assets.Length do
            assets.[i] <- st.Assets.[i]
            i <- i + 1
        sortAssetsInPlace assets

        // Every declared entrypoint must be present as a staged asset.
        let mutable epsOk = true
        i <- 0
        while epsOk && i < st.Entrypoints.Length do
            let ep = st.Entrypoints.[i]
            let mutable found = false
            let mutable j = 0
            while not found && j < assets.Length do
                if assets.[j].Path = ep then found <- true
                j <- j + 1
            if not found then epsOk <- false
            i <- i + 1
        if not epsOk then Err InvalidAsset
        else
            let digestHex = computePackageDigest st.Name st.Version st.Deps st.Entrypoints assets
            let pkgRef = { Name = st.Name; Version = st.Version; DigestHex = digestHex }
            let store = st.Store
            let existingIdx = findInstalledByDigest store.Packages digestHex
            if existingIdx >= 0 then
                let existing = store.Packages.[existingIdx]
                if existing.Provenance <> st.Provenance then
                    Err Denied
                else
                    st.Committed <- true
                    Ok existing.Ref
            else
                let blob = serializeBlob st.Name st.Version st.Provenance st.Deps st.Entrypoints assets
                match persistNewPackage store pkgRef st.Provenance blob with
                | Err e -> Err e
                | Ok () ->
                    st.Committed <- true
                    Ok pkgRef

/// Export the exact encoded bytes of an installed package (no block padding)
/// after full CRC, digest, and structure verification.
let exportBlob (store: PackageStore) (r: PackageRef) : PackageResult<byte[]> =
    if not (isValidRef r) then Err InvalidName
    else
        let idx = findInstalledByRef store.Packages r
        if idx < 0 then Err NotFound
        else
            let record = store.Packages.[idx]
            match readInstalledRaw store record with
            | Err e -> Err e
            | Ok raw ->
                match decodeAndVerifyBlob record.Ref record.Provenance record.BlobBytes raw with
                | Err e -> Err e
                | Ok _ -> Ok (Array.sub raw 0 record.BlobBytes)

/// Release eligibility check: true when `r` is installed with exactly `length`
/// encoded bytes and verifies. False only when the digest is not installed; a
/// TrustedManagedRbo package is Err Denied, a name, version, or size mismatch
/// is Err InvalidAsset, and a damaged blob is Err CorruptStore.
let hasVerifiedBlob (store: PackageStore) (r: PackageRef) (length: int) : PackageResult<bool> =
    if not (isValidRef r) then Err InvalidName
    else
        let idx = findInstalledByDigest store.Packages r.DigestHex
        if idx < 0 then Ok false
        else
            let record = store.Packages.[idx]
            if record.Provenance = TrustedManagedRbo then Err Denied
            elif not (sameRef record.Ref r) || record.BlobBytes <> length then Err InvalidAsset
            else
                match readInstalledRaw store record with
                | Err e -> Err e
                | Ok raw ->
                    match decodeAndVerifyBlob record.Ref record.Provenance record.BlobBytes raw with
                    | Err e -> Err e
                    | Ok _ -> Ok true

/// Indexed encoded length of the installed release blob that is exactly `r`.
/// Reads no volume, so the blob itself is not verified: follow with
/// hasVerifiedBlob. Err NotFound unless name, version, and digest all match,
/// and Err Denied for a TrustedManagedRbo package.
let releaseBlobLength (store: PackageStore) (r: PackageRef) : PackageResult<int> =
    if not (isValidRef r) then Err InvalidName
    else
        let idx = findInstalledByRef store.Packages r
        if idx < 0 then Err NotFound
        else
            let record = store.Packages.[idx]
            if record.Provenance <> UntrustedArtifact then Err Denied
            else Ok record.BlobBytes

/// Export the exact encoded bytes of an installed release blob by digest, for
/// reuse in an inactive installed slot. Grants no trust and changes no state.
/// The provenance and `length` checks precede any volume read: Err NotFound if
/// the digest is not installed, Err Denied for a TrustedManagedRbo package,
/// Err InvalidAsset on a size mismatch, and Err CorruptStore if the stored blob
/// is damaged or not canonical.
let exportReleaseBlob (store: PackageStore) (digestHex: string) (length: int) : PackageResult<byte[]> =
    if not (isValidDigestHex digestHex) then Err InvalidName
    else
        let idx = findInstalledByDigest store.Packages digestHex
        if idx < 0 then Err NotFound
        else
            let record = store.Packages.[idx]
            if record.Provenance <> UntrustedArtifact then Err Denied
            elif record.BlobBytes <> length then Err InvalidAsset
            else
                match readInstalledRaw store record with
                | Err e -> Err e
                | Ok raw ->
                    match decodeAndVerifyBlob record.Ref UntrustedArtifact record.BlobBytes raw with
                    | Err e -> Err e
                    | Ok decoded ->
                        if not (isCanonicalBlob decoded) then Err CorruptStore
                        // `raw` is a private buffer; copy only to drop block padding.
                        elif raw.Length = record.BlobBytes then Ok raw
                        else Ok (Array.sub raw 0 record.BlobBytes)

/// Install an encoded blob received from an untrusted source. Only canonical
/// UntrustedArtifact blobs matching `r` are accepted. Re-importing an installed
/// blob verifies the input and compares it to the stored bytes, writing nothing.
let importBlob (store: PackageStore) (r: PackageRef) (raw: byte[]) : PackageResult<unit> =
    if isNull raw then Err InvalidAsset
    elif not (isValidRef r) then Err InvalidName
    elif raw.Length < BlobHeaderBytes then Err CorruptStore
    elif readI32LE raw 8 = provenanceToInt TrustedManagedRbo then Err Denied
    else
        match decodeAndVerifyBlob r UntrustedArtifact raw.Length raw with
        | Err e -> Err e
        | Ok decoded ->
            if not (isCanonicalBlob decoded) then Err CorruptStore
            else
                let idx = findInstalledByDigest store.Packages r.DigestHex
                if idx < 0 then persistNewPackage store r UntrustedArtifact raw
                else
                    let record = store.Packages.[idx]
                    if record.Provenance <> UntrustedArtifact then Err Denied
                    elif not (sameRef record.Ref r) || record.BlobBytes <> raw.Length then Err CorruptStore
                    else
                        match readInstalledRaw store record with
                        | Err e -> Err e
                        | Ok stored ->
                            let mutable same = true
                            let mutable i = 0
                            while same && i < raw.Length do
                                if stored.[i] <> raw.[i] then same <- false
                                i <- i + 1
                            if same then Ok () else Err CorruptStore

let private profileUpdate (profileId: string) (bindingGen: int64) (refs: PackageRef[]) : ProfileState =
    { ProfileId = profileId
      BindingGen = bindingGen
      RevokeEpoch = 0L
      Refs = refs }

/// Next binding generation of a profile (1 when it does not exist yet).
let private nextBindingGen (store: PackageStore) (profileId: string) : int64 =
    let idx = findProfileIndex store.Profiles profileId
    if idx >= 0 then store.Profiles.[idx].BindingGen + 1L else 1L

/// Insert or replace profiles (distinct ids) in a single index commit. Live
/// state changes only after the commit succeeds, and existing ProfileState
/// objects are kept so issued grants/views stay linked to revokeProfileGrants.
let private commitProfileUpdates (store: PackageStore) (updates: ProfileState[]) : PackageResult<unit> =
    let old = store.Profiles
    let mutable total = old.Length
    let mutable i = 0
    while i < updates.Length do
        if findProfileIndex old updates.[i].ProfileId < 0 then total <- total + 1
        i <- i + 1
    if total > MaxProfilesLimit then Err QuotaExceeded
    else
        let next = Array.zeroCreate<ProfileState> total
        i <- 0
        while i < old.Length do
            next.[i] <- old.[i]
            i <- i + 1
        let mutable tail = old.Length
        i <- 0
        while i < updates.Length do
            let idx = findProfileIndex old updates.[i].ProfileId
            if idx >= 0 then next.[idx] <- updates.[i]
            else
                next.[tail] <- updates.[i]
                tail <- tail + 1
            i <- i + 1
        match commitIndex store store.Packages next with
        | Err e -> Err e
        | Ok () ->
            i <- 0
            while i < updates.Length do
                let idx = findProfileIndex old updates.[i].ProfileId
                if idx >= 0 then
                    let live = old.[idx]
                    live.BindingGen <- updates.[i].BindingGen
                    live.Refs <- updates.[i].Refs
                    next.[idx] <- live
                i <- i + 1
            Ok ()

/// Atomically bind a profile to a validated package closure and bump its
/// binding generation (supports both upgrade and rollback).
/// Release-managed profiles are Err Denied; use activateRelease/rollbackRelease.
let bindProfile (store: PackageStore) (profileId: string) (allowedRefs: PackageRef[]) : PackageResult<int64> =
    if not (isValidProfileId profileId) then Err InvalidName
    elif isNull allowedRefs then Err InvalidAsset
    elif findProfileIndex store.Profiles (releaseRecordId profileId) >= 0 then Err Denied
    else
        let refs = copyRefs allowedRefs
        let mutable ok = true
        let mutable err = NotFound
        let mutable i = 0
        while ok && i < refs.Length do
            let r = refs.[i]
            if not (isValidRef r) then
                ok <- false
                err <- InvalidName
            elif findInstalledByRef store.Packages r < 0 then
                ok <- false
                err <- NotFound
            else
                let mutable j = 0
                while ok && j < i do
                    if refs.[j].Name = r.Name then
                        ok <- false
                        err <- AlreadyExists
                    j <- j + 1
            i <- i + 1
        if not ok then Err err
        else
            sortRefsInPlace refs
            let newGen = nextBindingGen store profileId
            match commitProfileUpdates store [| profileUpdate profileId newGen refs |] with
            | Err e -> Err e
            | Ok () -> Ok newGen

/// Verify that `refs` is an exact closure: nonempty, unique names, every blob
/// installed and intact (with the given lengths, if any), and every dependency
/// itself a member. Any TrustedManagedRbo member is Err Denied: being installed
/// is not approval for release selection, and no local allowlist exists.
let private verifyReleaseClosure (store: PackageStore) (refs: PackageRef[]) (lengths: int[] option) : PackageResult<unit> =
    let mutable err : PackageError option = None
    if refs.Length = 0 then err <- Some InvalidAsset
    // Check all metadata before reading any blob.
    let mutable i = 0
    while err.IsNone && i < refs.Length do
        let r = refs.[i]
        if not (isValidRef r) then err <- Some InvalidName
        else
            let idx = findInstalledByRef store.Packages r
            if idx < 0 then err <- Some NotFound
            elif store.Packages.[idx].Provenance = TrustedManagedRbo then err <- Some Denied
            else
                match lengths with
                | Some ls ->
                    if ls.[i] <> store.Packages.[idx].BlobBytes then err <- Some InvalidAsset
                | None -> ()
                let mutable j = 0
                while err.IsNone && j < i do
                    if refs.[j].Name = r.Name then err <- Some AlreadyExists
                    j <- j + 1
        i <- i + 1
    i <- 0
    while err.IsNone && i < refs.Length do
        let record = store.Packages.[findInstalledByRef store.Packages refs.[i]]
        match readInstalledRaw store record with
        | Err e -> err <- Some e
        | Ok raw ->
            match decodeAndVerifyBlob record.Ref record.Provenance record.BlobBytes raw with
            | Err e -> err <- Some e
            | Ok decoded ->
                let deps = decoded.Manifest.Dependencies
                let mutable d = 0
                while err.IsNone && d < deps.Length do
                    let mutable found = false
                    let mutable j = 0
                    while not found && j < refs.Length do
                        if sameRef refs.[j] deps.[d] then found <- true
                        j <- j + 1
                    if not found then err <- Some NotFound
                    d <- d + 1
        i <- i + 1
    match err with
    | Some e -> Err e
    | None -> Ok ()

/// Sorted snapshot of a profile's currently bound refs. Internal release
/// records are not nameable here (their ids are Err InvalidName).
let profileRefs (store: PackageStore) (profileId: string) : PackageResult<PackageRef[]> =
    if not (isValidProfileId profileId) then Err InvalidName
    else
        let idx = findProfileIndex store.Profiles profileId
        if idx < 0 then Err NotFound
        else
            let refs = copyRefs store.Profiles.[idx].Refs
            sortRefsInPlace refs
            Ok refs

let private sameRefs (a: PackageRef[]) (b: PackageRef[]) : bool =
    let mutable same = a.Length = b.Length
    let mutable i = 0
    while same && i < a.Length do
        if not (sameRef a.[i] b.[i]) then same <- false
        i <- i + 1
    same

/// Highest release generation ever activated for a profile (0 if none).
let releaseHighWater (store: PackageStore) (profileId: string) : PackageResult<int64> =
    if not (isValidProfileId profileId) then Err InvalidName
    else
        let idx = findProfileIndex store.Profiles (releaseRecordId profileId)
        if idx < 0 then Ok 0L
        else Ok store.Profiles.[idx].BindingGen

/// Atomically activate a fully verified release closure. `generation` must
/// exceed the high-water mark (Err Denied otherwise). A profile already bound
/// by bindProfile is never taken over (Err Denied). The closure of the
/// previously active release is retained for rollbackRelease; reactivating the
/// same closure keeps the existing rollback target.
let activateRelease (store: PackageStore) (profileId: string) (generation: int64) (refs: PackageRef[]) (lengths: int[]) : PackageResult<unit> =
    if not (isValidProfileId profileId) then Err InvalidName
    elif isNull refs || isNull lengths || refs.Length <> lengths.Length then Err InvalidAsset
    else
        let recordId = releaseRecordId profileId
        let recordIdx = findProfileIndex store.Profiles recordId
        let activeIdx = findProfileIndex store.Profiles profileId
        let highWater = if recordIdx >= 0 then store.Profiles.[recordIdx].BindingGen else 0L
        if generation <= highWater then Err Denied
        elif recordIdx < 0 && activeIdx >= 0 then Err Denied
        else
            let nextRefs = copyRefs refs
            // Verify before sorting: lengths are parallel to the caller's order.
            match verifyReleaseClosure store nextRefs (Some lengths) with
            | Err e -> Err e
            | Ok () ->
                sortRefsInPlace nextRefs
                let emptyRefs : PackageRef[] = [||]
                let prior =
                    if recordIdx < 0 || activeIdx < 0 then emptyRefs
                    elif sameRefs store.Profiles.[activeIdx].Refs nextRefs then store.Profiles.[recordIdx].Refs
                    else store.Profiles.[activeIdx].Refs
                commitProfileUpdates store [|
                    profileUpdate profileId (nextBindingGen store profileId) nextRefs
                    profileUpdate recordId generation prior
                |]

/// Restore the retained previous release closure after re-verifying it. This is
/// one-shot: the retained closure is cleared and the high-water mark is kept.
let rollbackRelease (store: PackageStore) (profileId: string) : PackageResult<unit> =
    if not (isValidProfileId profileId) then Err InvalidName
    else
        let recordId = releaseRecordId profileId
        let recordIdx = findProfileIndex store.Profiles recordId
        if recordIdx < 0 || store.Profiles.[recordIdx].Refs.Length = 0 then Err NotFound
        else
            let record = store.Profiles.[recordIdx]
            match verifyReleaseClosure store record.Refs None with
            | Err e -> Err e
            | Ok () ->
                let emptyRefs : PackageRef[] = [||]
                commitProfileUpdates store [|
                    profileUpdate profileId (nextBindingGen store profileId) record.Refs
                    profileUpdate recordId record.BindingGen emptyRefs
                |]

let private containsRef (refs: PackageRef[]) (r: PackageRef) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < refs.Length do
        if sameRef refs.[i] r then found <- true
        i <- i + 1
    found

/// Sorted private copy of caller-supplied refs, bounded and well formed.
let private copyValidRefs (store: PackageStore) (refs: PackageRef[]) : PackageResult<PackageRef[]> =
    if isNull refs then Err InvalidAsset
    elif refs.Length > store.MaxPackages then Err QuotaExceeded
    else
        let copy = copyRefs refs
        let mutable ok = true
        let mutable i = 0
        while ok && i < copy.Length do
            if not (isValidRef copy.[i]) then ok <- false
            i <- i + 1
        if not ok then Err InvalidName
        else
            sortRefsInPlace copy
            Ok copy

/// Atomically replace several named roots in a single index commit. Each
/// closure is verified as in pinRoot, except that an empty one removes its root
/// (a no-op when absent). Nothing is written if no root changes.
let replaceRoots (store: PackageStore) (keys: string[]) (closures: PackageRef[][]) : PackageResult<unit> =
    if store.RemountRequired.IsSome then Err store.RemountRequired.Value
    elif isNull keys || isNull closures || keys.Length <> closures.Length then Err InvalidAsset
    elif keys.Length > MaxProfilesLimit then Err QuotaExceeded
    else
        let updates = Array.zeroCreate<ProfileState> keys.Length
        let mutable err : PackageError option = None
        let mutable i = 0
        while err.IsNone && i < keys.Length do
            if not (isValidProfileId keys.[i]) then err <- Some InvalidName
            else
                let recordId = rootRecordId keys.[i]
                let mutable j = 0
                while err.IsNone && j < i do
                    if updates.[j].ProfileId = recordId then err <- Some AlreadyExists
                    j <- j + 1
                if err.IsNone then
                    match copyValidRefs store closures.[i] with
                    | Err e -> err <- Some e
                    | Ok refs -> updates.[i] <- profileUpdate recordId (nextBindingGen store recordId) refs
            i <- i + 1
        match err with
        | Some e -> Err e
        | None ->
            // No grant links to a root's ProfileState, so records are replaced whole.
            let old = store.Profiles
            let next = Array.zeroCreate<ProfileState> (old.Length + updates.Length)
            let mutable count = 0
            let mutable changed = false
            i <- 0
            while i < old.Length do
                let u = findProfileIndex updates old.[i].ProfileId
                if u < 0 || sameRefs updates.[u].Refs old.[i].Refs then
                    next.[count] <- old.[i]
                    count <- count + 1
                else
                    changed <- true
                    if updates.[u].Refs.Length > 0 then
                        next.[count] <- updates.[u]
                        count <- count + 1
                i <- i + 1
            i <- 0
            while i < updates.Length do
                if updates.[i].Refs.Length > 0 && findProfileIndex old updates.[i].ProfileId < 0 then
                    next.[count] <- updates.[i]
                    count <- count + 1
                    changed <- true
                i <- i + 1
            let nextProfiles = Array.sub next 0 count
            if count > MaxProfilesLimit then Err QuotaExceeded
            elif indexBytes store.Packages nextProfiles > int64 IndexMaxBlocks * int64 BlockSize then Err QuotaExceeded
            else
                i <- 0
                while err.IsNone && i < updates.Length do
                    if updates.[i].Refs.Length > 0 then
                        match verifyReleaseClosure store updates.[i].Refs None with
                        | Err e -> err <- Some e
                        | Ok () -> ()
                    i <- i + 1
                match err with
                | Some e -> Err e
                | None ->
                    if changed then commitIndex store store.Packages nextProfiles
                    else Ok ()

/// Persistently protect an exact, verified, nonempty UntrustedArtifact closure
/// from GC under `key`, replacing any previous closure of that key. Roots are
/// separate from profiles: this selects nothing and changes no rollback state.
let pinRoot (store: PackageStore) (key: string) (refs: PackageRef[]) : PackageResult<unit> =
    if isNull refs || refs.Length = 0 then Err InvalidAsset
    else replaceRoots store [| key |] [| refs |]

/// Remove a named root. Removing an absent root succeeds.
let dropRoot (store: PackageStore) (key: string) : PackageResult<unit> =
    let emptyRefs : PackageRef[] = [||]
    replaceRoots store [| key |] [| emptyRefs |]

/// Sorted copy of a named root's refs.
let rootRefs (store: PackageStore) (key: string) : PackageResult<PackageRef[]> =
    if not (isValidProfileId key) then Err InvalidName
    else
        let idx = findProfileIndex store.Profiles (rootRecordId key)
        if idx < 0 then Err NotFound
        else
            let refs = copyRefs store.Profiles.[idx].Refs
            sortRefsInPlace refs
            Ok refs

let private findPin (store: PackageStore) (pinId: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < store.Pins.Length && found < 0 do
        if store.Pins.[i].Id = pinId then found <- i
        i <- i + 1
    found

/// Register a live pin. `refs` must be private to the store.
let private addPin (store: PackageStore) (refs: PackageRef[]) : PackageResult<int64> =
    let oldLen = store.Pins.Length
    if oldLen >= MaxLivePins then Err QuotaExceeded
    else
        let pinId = store.NextPinId
        let next = Array.zeroCreate<PinState> (oldLen + 1)
        let mutable i = 0
        while i < oldLen do
            next.[i] <- store.Pins.[i]
            i <- i + 1
        next.[oldLen] <- { Id = pinId; PinnedRefs = refs }
        store.NextPinId <- pinId + 1L
        store.Pins <- next
        Ok pinId

/// Forget a pin; a no-op if it was already released.
let private releasePin (store: PackageStore) (pinId: int64) : unit =
    let idx = findPin store pinId
    if idx >= 0 then
        let next = Array.zeroCreate<PinState> (store.Pins.Length - 1)
        let mutable src = 0
        let mutable dst = 0
        while src < store.Pins.Length do
            if src <> idx then
                next.[dst] <- store.Pins.[src]
                dst <- dst + 1
            src <- src + 1
        store.Pins <- next

/// True when `a` and `b` are the same serialized owner, i.e. one mount instance.
/// This is not disk identity: two mounts of the same disk are different stores.
/// Object identity without pointers: a write through `a` is visible through `b`
/// only when both are the same store. The probe writes in-memory scratch state,
/// so call it only from the service that owns the stores.
let sameStore(a: PackageStore) (b: PackageStore) : bool =
    let before = b.IdentityProbe
    a.IdentityProbe <- before + 1L
    b.IdentityProbe <> before

/// Protect exact refs from GC until endImport, whether they are installed yet or
/// not. `refs` may be empty when commitPinned will supply them. The pin lives in
/// memory only: it does not survive a remount.
let beginImport (store: PackageStore) (refs: PackageRef[]) : PackageResult<ImportPin> =
    if store.RemountRequired.IsSome then Err store.RemountRequired.Value
    else
        match copyValidRefs store refs with
        | Err e -> Err e
        | Ok pinned ->
            match addPin store pinned with
            | Err e -> Err e
            | Ok pinId -> Ok { Store = store; ImportPinId = pinId }

/// Release an import's protection. Idempotent.
let endImport (pin: ImportPin) : unit =
    releasePin pin.Store pin.ImportPinId

/// commitStage, then protect the result with a live import pin of the same store.
/// Err Revoked after endImport; Err Denied if the stage belongs to another store.
let commitPinned (pin: ImportPin) (st: Staging) : PackageResult<PackageRef> =
    if not (sameStore pin.Store st.Store) then Err Denied
    else
        let idx = findPin pin.Store pin.ImportPinId
        if idx < 0 then Err Revoked
        else
            match commitStage st with
            | Err e -> Err e
            | Ok r ->
                let state = pin.Store.Pins.[idx]
                if not (containsRef state.PinnedRefs r) then
                    let oldLen = state.PinnedRefs.Length
                    let next = Array.zeroCreate<PackageRef> (oldLen + 1)
                    let mutable i = 0
                    while i < oldLen do
                        next.[i] <- state.PinnedRefs.[i]
                        i <- i + 1
                    next.[oldLen] <- r
                    state.PinnedRefs <- next
                Ok r

/// True if a profile, release rollback record, named root, lease, or import
/// refers to `r`.
let private isRetained (store: PackageStore) (r: PackageRef) : bool =
    let mutable used = false
    let mutable i = 0
    while not used && i < store.Profiles.Length do
        if containsRef store.Profiles.[i].Refs r then used <- true
        i <- i + 1
    i <- 0
    while not used && i < store.Pins.Length do
        if containsRef store.Pins.[i].PinnedRefs r then used <- true
        i <- i + 1
    used

/// True if every record has a cataloged volume large enough for its blob. Blob
/// contents are not read.
let private allBacked (store: PackageStore) (records: InstalledRecord[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < records.Length do
        match BlockPool.openOwner store.Catalog records.[i].Ref.DigestHex with
        | BlockPool.Err _ -> ok <- false
        | BlockPool.Ok owner ->
            match BlockLease.delegateSession owner false with
            | BlockLease.Err _ -> ok <- false
            | BlockLease.Ok sess ->
                match BlockLease.capacity sess with
                | BlockLease.Err _ -> ok <- false
                | BlockLease.Ok blocks ->
                    if int64 blocks * int64 BlockSize < int64 records.[i].BlobBytes then ok <- false
        i <- i + 1
    ok

/// Read-only check that GC understands the whole store: only known catalog
/// names, each with a volume; every package of the active index backed; and an
/// inactive index that is absent, invalid, or older and fully backed as well.
/// Returns whether the inactive index volume exists.
let private checkGcLayout (store: PackageStore) (entries: BlockPool.CatalogEntry[]) : PackageResult<bool> =
    let mutable ok = true
    let mutable i = 0
    while ok && i < entries.Length do
        let name = entries.[i].Name
        // The pending volume may legitimately be absent; BlockPool checks it.
        if name <> BlockPool.PendingVolumeName then
            if name <> IndexVolName0 && name <> IndexVolName1 && not (isValidDigestHex name) then ok <- false
            else
                match BlockPool.openOwner store.Catalog name with
                | BlockPool.Ok _ -> ()
                | BlockPool.Err _ -> ok <- false
        i <- i + 1
    if not ok || not (allBacked store store.Packages) then Err CorruptStore
    else
        let slot = 1 - store.ActiveSlot
        match readVolumeBytes store.Catalog store.Scratch (indexVolName slot) MaxIndexBytes with
        | Err NotFound -> Ok false
        | Err e -> Err e
        | Ok raw ->
            match decodeIndexSlot slot raw with
            | None -> Ok true
            | Some other ->
                // A newer index was unreadable at mount: `store` is out of date.
                if other.Seq >= store.Seq || other.MaxPackages <> store.MaxPackages then Err CorruptStore
                elif not (allBacked store other.Packages) then Err CorruptStore
                else Ok true

/// Finish the interrupted volume change recorded in the catalog, if `needed`.
let private recoverPending (store: PackageStore) (needed: bool) : PackageResult<unit> =
    if not needed then Ok ()
    else
        // Same volume count as createStore.
        match BlockPool.recoverDedicated store.Catalog (store.MaxPackages + 3) with
        | BlockPool.Ok () -> Ok ()
        | BlockPool.Err e -> Err (noteVolumeErr store e)

/// Uninstall every package that isRetained rejects, along with blob volumes left
/// unindexed by an interrupted install or GC, and finish any interrupted volume
/// change. Returns the number of blob volumes deleted, not counting the
/// interrupted one. Stops at the first failed deletion; a later call retries the
/// rest. Err CorruptStore, deleting nothing, if the store holds anything GC
/// cannot account for.
let gcUnreferenced (store: PackageStore) : PackageResult<int> =
    if store.RemountRequired.IsSome then Err store.RemountRequired.Value
    else
      let entries : BlockPool.CatalogEntry[] = BlockPool.listEntries store.Catalog
      match checkGcLayout store entries with
      | Err e -> Err e
      | Ok hasInactiveIndex ->
        let pending = hasPendingVolume entries
        let keep = Array.zeroCreate<InstalledRecord> store.Packages.Length
        let mutable keepCount = 0
        let mutable i = 0
        while i < store.Packages.Length do
            let pkg = store.Packages.[i]
            if isRetained store pkg.Ref then
                keep.[keepCount] <- pkg
                keepCount <- keepCount + 1
            i <- i + 1
        let nextPkgs = Array.sub keep 0 keepCount

        // Dropped packages and orphans alike: blob volumes the next index omits.
        let remove = Array.zeroCreate<string> entries.Length
        let mutable remCount = 0
        i <- 0
        while i < entries.Length do
            let name = entries.[i].Name
            if isValidDigestHex name && findInstalledByDigest nextPkgs name < 0 then
                remove.[remCount] <- name
                remCount <- remCount + 1
            i <- i + 1

        if not pending && remCount = 0 && keepCount = store.Packages.Length then Ok 0
        else
            // A new store cut during its first import has no inactive index, and
            // the pending volume blocks creating one, so recover before the
            // fence. That is safe only here: the active index is the only one,
            // and checkGcLayout found all of its packages under their own names.
            match recoverPending store (pending && not hasInactiveIndex) with
            | Err e -> Err e
            | Ok () ->
                // Commit to BOTH slots before deleting, so that neither index can
                // name a deleted blob if a crash or damage makes mount fall back.
                match commitIndex store nextPkgs store.Profiles with
                | Err e -> Err e
                | Ok () ->
                    match commitIndex store nextPkgs store.Profiles with
                    | Err e -> Err e
                    | Ok () ->
                        match recoverPending store (pending && hasInactiveIndex) with
                        | Err e -> Err e
                        | Ok () ->
                            let mutable err : PackageError option = None
                            let mutable j = 0
                            while err.IsNone && j < remCount do
                                match uninstallBlob store remove.[j] with
                                | Ok () -> j <- j + 1
                                | Err e -> err <- Some e
                            match err with
                            | Some e -> Err e
                            | None -> Ok remCount

// ============================================================================
// Runtime Read-Only API (Packages/1 — handed to running apps & loaders)
// ============================================================================

/// Issue a read-only ClosureGrant scoped strictly to a profile's current closure.
let delegateClosure (store: PackageStore) (profileId: string) : PackageResult<ClosureGrant> =
    if not (isValidProfileId profileId) then Err InvalidName
    else
        let idx = findProfileIndex store.Profiles profileId
        if idx < 0 then Err NotFound
        else
            let prof = store.Profiles.[idx]
            Ok {
                Store = store
                Profile = prof
                RevokeEpoch = prof.RevokeEpoch
                BindingGen = prof.BindingGen
                AllowedRefs = copyRefs prof.Refs
                PinId = 0L
            }

/// Immediately invalidate all ClosureGrants and PackageViews issued for
/// `profileId` by delegateClosure. Leases are unaffected; see closeLease.
let revokeProfileGrants (store: PackageStore) (profileId: string) : unit =
    if isValidProfileId profileId then
        let idx = findProfileIndex store.Profiles profileId
        if idx >= 0 then
            let prof = store.Profiles.[idx]
            prof.RevokeEpoch <- prof.RevokeEpoch + 1L

/// Lease an exact, verified, nonempty UntrustedArtifact closure. The lease is an
/// immutable snapshot that keeps its packages installed until closeLease,
/// whatever happens to roots and profiles. It does not survive a remount.
let leaseRefs (store: PackageStore) (refs: PackageRef[]) : PackageResult<ClosureGrant> =
    match copyValidRefs store refs with
    | Err e -> Err e
    | Ok snapshot ->
        match verifyReleaseClosure store snapshot None with
        | Err e -> Err e
        | Ok () ->
            match addPin store snapshot with
            | Err e -> Err e
            | Ok pinId ->
                // A ProfileState of its own, never indexed, makes this lease
                // and its views revocable independently of all others.
                let life = profileUpdate "" 1L snapshot
                Ok {
                    Store = store
                    Profile = life
                    RevokeEpoch = life.RevokeEpoch
                    BindingGen = life.BindingGen
                    AllowedRefs = snapshot
                    PinId = pinId
                }

/// Lease the current closure of a named root, as leaseRefs does.
let leaseRoot (store: PackageStore) (key: string) : PackageResult<ClosureGrant> =
    match rootRefs store key with
    | Err e -> Err e
    | Ok refs -> leaseRefs store refs

/// End a lease: revoke its views and blobs and release its GC pin. Idempotent,
/// and a no-op for delegateClosure grants, which revokeProfileGrants ends.
let closeLease (grant: ClosureGrant) : unit =
    if grant.PinId <> 0L then
        if isGrantLive grant then
            grant.Profile.RevokeEpoch <- grant.Profile.RevokeEpoch + 1L
        releasePin grant.Store grant.PinId

/// View of a ref already known to be in the live grant's closure.
let private viewAllowedRef (grant: ClosureGrant) (r: PackageRef) : PackageResult<PackageView> =
    let instIdx = findInstalledByRef grant.Store.Packages r
    if instIdx < 0 then Err Revoked
    else
        let rec_ = grant.Store.Packages.[instIdx]
        Ok {
            Store = grant.Store
            Profile = grant.Profile
            RevokeEpoch = grant.RevokeEpoch
            Ref = rec_.Ref
            Provenance = rec_.Provenance
            BlobBytes = rec_.BlobBytes
        }

/// Resolve the package that is exactly `r` within a ClosureGrant. Returns
/// Err Denied unless name, version, and digest all match a closure member.
let resolveRef (grant: ClosureGrant) (r: PackageRef) : PackageResult<PackageView> =
    if not (isGrantLive grant) then Err Revoked
    elif not (isValidRef r) then Err InvalidName
    elif not (containsRef grant.AllowedRefs r) then Err Denied
    else viewAllowedRef grant r

/// Resolve a package by name within a ClosureGrant. Returns Err Denied for any
/// package not present in this grant's closure.
let resolve (grant: ClosureGrant) (name: string) : PackageResult<PackageView> =
    if not (isGrantLive grant) then Err Revoked
    elif not (isValidPkgName name) then Err InvalidName
    else
        let mutable foundIdx = -1
        let mutable i = 0
        while i < grant.AllowedRefs.Length && foundIdx < 0 do
            if grant.AllowedRefs.[i].Name = name then foundIdx <- i
            i <- i + 1
        if foundIdx < 0 then Err Denied
        else viewAllowedRef grant grant.AllowedRefs.[foundIdx]

/// Return a verified copy of the package manifest.
let manifest (view: PackageView) : PackageResult<PackageManifest> =
    match loadViewBlob view with
    | Err e -> Err e
    | Ok decoded -> Ok decoded.Manifest

/// Return a verified copy of the canonically sorted asset list.
let listAssets (view: PackageView) : PackageResult<AssetInfo[]> =
    match loadViewBlob view with
    | Err e -> Err e
    | Ok decoded -> Ok decoded.Manifest.Assets

/// Read a verified asset's bytes by validated relative path.
let openAsset (view: PackageView) (path: string) : PackageResult<byte[]> =
    if not (isViewLive view) then Err Revoked
    else
        match validateAssetPath path with
        | Err e -> Err e
        | Ok _ ->
            match loadViewBlob view with
            | Err e -> Err e
            | Ok decoded ->
                let mutable found = -1
                let mutable i = 0
                while i < decoded.Assets.Length && found < 0 do
                    if decoded.Assets.[i].Path = path then found <- i
                    i <- i + 1
                if found < 0 then Err NotFound
                else Ok decoded.Assets.[found].Data

#if RBT || BLOB_HOST || CAPRPC_HOST
let private mapPkgErrToBlob (e: PackageError) : Blob.BlobError =
    match e with
    | Revoked -> Blob.Revoked
    | NotFound -> Blob.NotFound
    | Denied | UntrustedForNative -> Blob.Denied
    | InvalidName | InvalidAsset -> Blob.InvalidArg
    | CorruptStore -> Blob.Corrupt
    | _ -> Blob.BackendError

/// Open a package asset as a non-RAM-pinned read-only Blob/1 capability.
/// Reads ONLY the BlockPool blocks overlapping each requested range without
/// pinning the full package or asset in RAM.
/// NOTE: Does NOT confer TrustedManagedRbo / TrustedRbo authority; ring-0
/// native object loading must continue using requireTrustedRbo / requireTrustedRboHandle.
let openAssetBlob (view: PackageView) (path: string) : PackageResult<Blob.Blob> =
    if not (isViewLive view) then Err Revoked
    else
        match validateAssetPath path with
        | Err e -> Err e
        | Ok _ ->
            match locateAssetInVolume view path with
            | Err e -> Err e
            | Ok (struct (assetOff, assetSize)) ->
                let ct = "application/octet-stream"
                let maxVolBytes = int64 (view.BlobBytes + BlockSize)
                let checkLive () = isViewInstalled view
                let statFn () =
                    if not (checkLive ()) then Blob.Err Blob.Revoked
                    else Blob.Ok ({ Size = assetSize; DigestHex = ""; ContentType = ct; ReadOnly = true } : Blob.BlobStat)
                let readAt (offset: int64) (take: int) =
                    if not (checkLive ()) then Blob.Err Blob.Revoked
                    else
                        match readVolumeRange view.Store.Catalog view.Store.Scratch view.Ref.DigestHex (assetOff + offset) take maxVolBytes with
                        | Ok bytes -> Blob.Ok bytes
                        | Err e -> Blob.Err (mapPkgErrToBlob e)
                match Blob.createWithHooks assetSize ct statFn None readAt with
                | Blob.Ok b -> Ok b
                | Blob.Err _ -> Err CorruptStore
#endif

#if RBT || CAPRPC_HOST
let private mapPkgErrToCapRpc (e: PackageError) : int =
    match e with
    | Revoked | Denied | UntrustedForNative -> CapRpc.denied
    | NotFound -> CapRpc.unknown
    | InvalidName | InvalidAsset -> CapRpc.badType
    | QuotaExceeded -> CapRpc.exhausted
    | CorruptStore | Lease _ -> CapRpc.closed
    | AlreadyExists -> CapRpc.denied

#if CAPRPC_HOST && !RBT
let private pkgInt64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let mutable n = if v < 0L then -v else v
        let buf = Array.zeroCreate<byte> 24
        let mutable i = 24
        while n > 0L && i > 0 do
            i <- i - 1
            buf.[i] <- byte (48L + (n % 10L))
            n <- n / 10L
        if v < 0L && i > 0 then
            i <- i - 1
            buf.[i] <- 45uy
        let mutable s = ""
        let mutable j = i
        while j < 24 do
            s <- s + string (char (int buf.[j]))
            j <- j + 1
        s

let private pkgParseOffsetLen (s: string) : (int64 * int64) option =
    if isNull s || s.Length = 0 then None
    else
        let mutable colon = -1
        let mutable i = 0
        while i < s.Length && colon < 0 do
            if s.[i] = ':' then colon <- i
            i <- i + 1
        if colon <= 0 || colon >= s.Length - 1 then None
        else
            let parsePart startIdx endIdx =
                let mutable v = 0L
                let mutable ok = endIdx > startIdx
                let mutable k = startIdx
                while ok && k < endIdx do
                    let c = int s.[k]
                    if c < 48 || c > 57 then ok <- false
                    else
                        let d = int64 (c - 48)
                        if v > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                        else v <- v * 10L + d
                    k <- k + 1
                if ok then Some v else None
            match parsePart 0 colon, parsePart (colon + 1) s.Length with
            | Some off, Some len -> Some (off, len)
            | _ -> None

let private mapPkgBlobErrToCapRpc (e: Blob.BlobError) : int =
    match e with
    | Blob.Revoked | Blob.Denied -> CapRpc.denied
    | Blob.InvalidArg | Blob.OutOfRange -> CapRpc.badType
    | Blob.NotFound -> CapRpc.unknown
    | Blob.BackendError | Blob.Corrupt -> CapRpc.closed

let rec private pkgBlobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    CapRpc.service "Blob/1" [|
        CapRpc.methodOf 2 "size" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            match Blob.size blob with
            | Blob.Ok sz -> CapRpc.Word sz
            | Blob.Err e -> CapRpc.Error (mapPkgBlobErrToCapRpc e))
        CapRpc.methodOf 3 "stat" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.stat blob with
            | Blob.Ok s ->
                let ro = if s.ReadOnly then "1" else "0"
                CapRpc.Text (pkgInt64ToDec s.Size + "|" + s.DigestHex + "|" + s.ContentType + "|" + ro)
            | Blob.Err e -> CapRpc.Error (mapPkgBlobErrToCapRpc e))
        CapRpc.methodOf 4 "digest" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match Blob.digest blob with
            | Blob.Ok d -> CapRpc.Text (d.Algorithm + ":" + d.Hex)
            | Blob.Err e -> CapRpc.Error (mapPkgBlobErrToCapRpc e))
        CapRpc.methodOf 5 "read" CapRpc.textKind CapRpc.bytesKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match pkgParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    if len64 < 0L || len64 > int64 Blob.MaxRpcReadBytes then
                        CapRpc.Error CapRpc.badType
                    else
                        match Blob.read blob off (int len64) with
                        | Blob.Ok bytes ->
                            let fb = CapRpc.freezeBytes bytes
                            if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                            else CapRpc.Bytes fb
                        | Blob.Err e -> CapRpc.Error (mapPkgBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "slice" CapRpc.textKind CapRpc.objectKind (fun arg ->
            match arg with
            | CapRpc.Text spec ->
                match pkgParseOffsetLen spec with
                | None -> CapRpc.Error CapRpc.badType
                | Some (off, len64) ->
                    match Blob.slice blob off len64 with
                    | Blob.Ok sub -> pkgBlobToCapRpc sub
                    | Blob.Err e -> CapRpc.Error (mapPkgBlobErrToCapRpc e)
            | _ -> CapRpc.Error CapRpc.badType)
    |]
#else
let private pkgBlobToCapRpc (blob: Blob.Blob) : CapRpc.Value =
    Blob.capRpcService blob
#endif

/// Expose a read-only Packages ClosureGrant as a "Packages/1" CapRpc service.
/// Methods:
///   2 "list"       (Text pkgName -> List[Record]):
///       "" lists packages in the closure ({ name; version; digest; size=0; is_package=true });
///       pkgName lists assets in that package ({ path; size; is_package=false }).
///   3 "stat"       (Tuple[Text pkgName; Text assetPath] -> Record{ package; version; digest; path; size })
///   4 "open_asset" (Tuple[Text pkgName; Text assetPath] -> Object "Blob/1")
///   5 "read_asset" (Tuple[Text pkgName; Text assetPath; Word offset; Word len] -> Bytes)
/// NOTE: Strictly read-only data capability; confers ZERO TrustedRbo / ring-0
/// native execution authority. Native loading must continue using
/// requireTrustedRbo / requireTrustedRboHandle.
let capRpcService (grant: ClosureGrant) : CapRpc.Value =
    CapRpc.service "Packages/1" [|
        CapRpc.methodOf 2 "list" CapRpc.textKind CapRpc.listKind (fun arg ->
            if not (isGrantLive grant) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Text pkgName ->
                    if pkgName = "" then
                        let out = Array.zeroCreate<CapRpc.Value> grant.AllowedRefs.Length
                        let mutable i = 0
                        while i < grant.AllowedRefs.Length do
                            let r = grant.AllowedRefs.[i]
                            out.[i] <- CapRpc.Record [|
                                ("name", CapRpc.Text r.Name)
                                ("version", CapRpc.Text r.Version)
                                ("digest", CapRpc.Text r.DigestHex)
                                ("size", CapRpc.Word 0L)
                                ("is_package", CapRpc.Bool true)
                            |]
                            i <- i + 1
                        CapRpc.List out
                    else
                        match resolve grant pkgName with
                        | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                        | Ok view ->
                            match listAssets view with
                            | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                            | Ok assets ->
                                let out = Array.zeroCreate<CapRpc.Value> assets.Length
                                let mutable i = 0
                                while i < assets.Length do
                                    let a = assets.[i]
                                    out.[i] <- CapRpc.Record [|
                                        ("path", CapRpc.Text a.Path)
                                        ("size", CapRpc.Word (int64 a.Size))
                                        ("is_package", CapRpc.Bool false)
                                    |]
                                    i <- i + 1
                                CapRpc.List out
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 3 "stat" CapRpc.tupleKind CapRpc.recordKind (fun arg ->
            if not (isGrantLive grant) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text pkgName, CapRpc.Text assetPath ->
                        match resolve grant pkgName with
                        | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                        | Ok view ->
                            match validateAssetPath assetPath with
                            | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                            | Ok _ ->
                                match locateAssetInVolume view assetPath with
                                | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                                | Ok (struct (_, assetSize)) ->
                                    CapRpc.Record [|
                                        ("package", CapRpc.Text view.Ref.Name)
                                        ("version", CapRpc.Text view.Ref.Version)
                                        ("digest", CapRpc.Text view.Ref.DigestHex)
                                        ("path", CapRpc.Text assetPath)
                                        ("size", CapRpc.Word assetSize)
                                    |]
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 4 "open_asset" CapRpc.tupleKind CapRpc.objectKind (fun arg ->
            if not (isGrantLive grant) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 2 ->
                    match items.[0], items.[1] with
                    | CapRpc.Text pkgName, CapRpc.Text assetPath ->
                        match resolve grant pkgName with
                        | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                        | Ok view ->
                            match openAssetBlob view assetPath with
                            | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                            | Ok blob -> pkgBlobToCapRpc blob
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)

        CapRpc.methodOf 5 "read_asset" CapRpc.tupleKind CapRpc.bytesKind (fun arg ->
            if not (isGrantLive grant) then CapRpc.Error CapRpc.denied
            else
                match arg with
                | CapRpc.Tuple items when items.Length = 4 ->
                    match items.[0], items.[1], items.[2], items.[3] with
                    | CapRpc.Text pkgName, CapRpc.Text assetPath, CapRpc.Word offset, CapRpc.Word len64 ->
                        if offset < 0L || len64 < 0L || len64 > int64 Blob.MaxRpcReadBytes then
                            CapRpc.Error CapRpc.badType
                        else
                            match resolve grant pkgName with
                            | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                            | Ok view ->
                                match openAssetBlob view assetPath with
                                | Err e -> CapRpc.Error (mapPkgErrToCapRpc e)
                                | Ok blob ->
                                    match Blob.read blob offset (int len64) with
                                    | Blob.Err Blob.Revoked | Blob.Err Blob.Denied -> CapRpc.Error CapRpc.denied
                                    | Blob.Err Blob.InvalidArg | Blob.Err Blob.OutOfRange -> CapRpc.Error CapRpc.badType
                                    | Blob.Err Blob.NotFound -> CapRpc.Error CapRpc.unknown
                                    | Blob.Err Blob.BackendError | Blob.Err Blob.Corrupt -> CapRpc.Error CapRpc.closed
                                    | Blob.Ok bytes ->
                                        let fb = CapRpc.freezeBytes bytes
                                        if fb = noFrozenBuf then CapRpc.Error CapRpc.exhausted
                                        else CapRpc.Bytes fb
                    | _ -> CapRpc.Error CapRpc.badType
                | _ -> CapRpc.Error CapRpc.badType)
    |]
#endif

/// Strict native ring-0 provenance gate: returns asset bytes ONLY when the
/// package carries TrustedManagedRbo provenance; otherwise Err UntrustedForNative.
let requireTrustedRbo (view: PackageView) (path: string) : PackageResult<byte[]> =
    if not (isViewLive view) then Err Revoked
    elif view.Provenance <> TrustedManagedRbo then Err UntrustedForNative
    else openAsset view path

#if RBT
/// Unforgeable ring-0 provenance gate: verifies live view and TrustedManagedRbo
/// provenance, reads verified asset bytes, and seals them with the boot-once
/// RboMinter into an unforgeable TrustedRbo capability.
let requireTrustedRboHandle (minter: RboMinter) (view: PackageView) (path: string) : PackageResult<TrustedRbo> =
    if not (isViewLive view) then Err Revoked
    elif view.Provenance <> TrustedManagedRbo then Err UntrustedForNative
    else
        match openAsset view path with
        | Err e -> Err e
        | Ok bytes ->
            match rboMintFromBytes minter bytes with
            | Some rbo -> Ok rbo
            | None -> Err CorruptStore
#endif

let private mapPkgErrToVfs (e: PackageError) : VfsScope.ScopeError =
    match e with
    | Revoked -> VfsScope.Revoked
    | NotFound -> VfsScope.NotFound
    | InvalidAsset -> VfsScope.InvalidPath
    | Denied -> VfsScope.Denied
    | _ -> VfsScope.BackendError

/// Project a PackageView as a read-only VfsScope.BackingStore with synthesized
/// subdirectories. WriteFile, Delete, and Mkdir always return VfsScope.Err VfsScope.Denied.
let asReadOnlyVfs (view: PackageView) : VfsScope.BackingStore =
    let statPath (segs: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
        if not (isViewLive view) then VfsScope.Err VfsScope.Revoked
        elif not (areValidSegments segs) then VfsScope.Err VfsScope.InvalidPath
        elif segs.Length = 0 then VfsScope.Ok { Kind = VfsScope.Dir; Size = 0L }
        else
            match listAssets view with
            | Err e -> VfsScope.Err (mapPkgErrToVfs e)
            | Ok assets ->
                let mutable isDir = false
                let mutable fileSize = -1L
                let mutable i = 0
                while i < assets.Length && fileSize < 0L do
                    let aSegs = splitValidatedPath assets.[i].Path
                    if exactSegments aSegs segs then
                        fileSize <- int64 assets.[i].Size
                    elif hasPrefix aSegs segs then
                        isDir <- true
                    i <- i + 1
                if fileSize >= 0L then VfsScope.Ok { Kind = VfsScope.File; Size = fileSize }
                elif isDir then VfsScope.Ok { Kind = VfsScope.Dir; Size = 0L }
                else VfsScope.Err VfsScope.NotFound

    let listPath (segs: string[]) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
        if not (isViewLive view) then VfsScope.Err VfsScope.Revoked
        elif not (areValidSegments segs) then VfsScope.Err VfsScope.InvalidPath
        else
            match listAssets view with
            | Err e -> VfsScope.Err (mapPkgErrToVfs e)
            | Ok assets ->
                let tmp = Array.zeroCreate<VfsScope.DirEntry> assets.Length
                let mutable count = 0
                let mutable isFile = false
                let mutable i = 0
                while i < assets.Length && not isFile do
                    let aSegs = splitValidatedPath assets.[i].Path
                    if segs.Length > 0 && exactSegments aSegs segs then
                        isFile <- true
                    elif segs.Length = 0 || hasPrefix aSegs segs then
                        let childName = aSegs.[segs.Length]
                        let isChildFile = (aSegs.Length = segs.Length + 1)
                        let mutable exists = false
                        let mutable j = 0
                        while j < count && not exists do
                            if tmp.[j].Name = childName then exists <- true
                            j <- j + 1
                        if not exists then
                            let entry : VfsScope.DirEntry =
                                if isChildFile then
                                    { Name = childName; Kind = VfsScope.File; Size = int64 assets.[i].Size }
                                else
                                    { Name = childName; Kind = VfsScope.Dir; Size = 0L }
                            tmp.[count] <- entry
                            count <- count + 1
                    i <- i + 1
                if isFile then VfsScope.Err VfsScope.NotDirectory
                elif segs.Length > 0 && count = 0 then VfsScope.Err VfsScope.NotFound
                else VfsScope.Ok (Array.sub tmp 0 count)

    let readPath (segs: string[]) : VfsScope.ScopeResult<byte[]> =
        if not (isViewLive view) then VfsScope.Err VfsScope.Revoked
        elif not (areValidSegments segs) then VfsScope.Err VfsScope.InvalidPath
        elif segs.Length = 0 then VfsScope.Err VfsScope.IsDirectory
        else
            let relPath = joinSegments segs
            match statPath segs with
            | VfsScope.Err e -> VfsScope.Err e
            | VfsScope.Ok s when s.Kind = VfsScope.Dir -> VfsScope.Err VfsScope.IsDirectory
            | VfsScope.Ok _ ->
                match openAsset view relPath with
                | Ok bytes -> VfsScope.Ok bytes
                | Err e -> VfsScope.Err (mapPkgErrToVfs e)

    { Stat = statPath
      List = listPath
      ReadFile = readPath
      WriteFile = fun _ _ -> VfsScope.Err VfsScope.Denied
      Delete = fun _ -> VfsScope.Err VfsScope.Denied
      Mkdir = fun _ -> VfsScope.Err VfsScope.Denied }

/// Project a PackageView as a read-only VfsScope.Provider over asReadOnlyVfs.
/// Its grants die with the view or once the package is uninstalled. Assets can
/// be imported as bounded blobs; live files, documents and saves are unsupported.
/// Like openAssetBlob, an import reads only the package's metadata and the
/// asset's own blocks, so it does not verify the package digest.
let asReadOnlyProvider (view: PackageView) : VfsScope.Provider =
    let store = asReadOnlyVfs view
    let live () = isViewInstalled view

    // Packages are immutable, so a directory stays the same one while `live`.
    let anchorDirectory (segs: string[]) : VfsScope.ScopeResult<unit -> bool> =
        match store.Stat segs with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok s when s.Kind = VfsScope.Dir -> VfsScope.Ok live
        | VfsScope.Ok _ -> VfsScope.Err VfsScope.NotDirectory

    let importAsset (segs: string[]) (maxBytes: int) : VfsScope.ScopeResult<byte[]> =
        if not (live ()) then VfsScope.Err VfsScope.Revoked
        elif not (areValidSegments segs) then VfsScope.Err VfsScope.InvalidPath
        elif segs.Length = 0 then VfsScope.Err VfsScope.IsDirectory
        else
            match locateAssetInVolume view (joinSegments segs) with
            | Err e -> VfsScope.Err (mapPkgErrToVfs e)
            | Ok (struct (assetOff, assetSize)) ->
                // Checked before the read allocates; also makes the narrowing safe.
                if assetSize > int64 maxBytes then VfsScope.Err VfsScope.QuotaExceeded
                else
                    match readVolumeRange view.Store.Catalog view.Store.Scratch view.Ref.DigestHex assetOff (int assetSize) (int64 view.BlobBytes) with
                    | Err e -> VfsScope.Err (mapPkgErrToVfs e)
                    | Ok _ when not (live ()) -> VfsScope.Err VfsScope.Revoked
                    | Ok bytes -> VfsScope.Ok bytes

    let hooks =
        { VfsScope.noDocumentHooks with
            VfsScope.Capabilities = (fun _ -> { VfsScope.noDocumentCapabilities with VfsScope.ImportBlob = true })
            VfsScope.Import = importAsset }

    VfsScope.createProvider store
    |> VfsScope.withWritePolicy (fun _ -> false)
    |> VfsScope.withLiveness live
    |> VfsScope.withDirectoryAnchor anchorDirectory
    |> VfsScope.withDocumentHooks hooks
