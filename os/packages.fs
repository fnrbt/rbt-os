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
//
// Digest calculation (pure-F# FIPS 180-4 SHA-256):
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

type PackageStore = private {
    Catalog: BlockPool.Catalog
    MaxPackages: int
    mutable Seq: int64
    mutable ActiveSlot: int
    mutable Packages: InstalledRecord[]
    mutable Profiles: ProfileState[]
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
// Pure-F# FIPS 180-4 SHA-256
// (zero System.Security.Cryptography; identical on host FSI and rbtc --kernel)
// ============================================================================

let private sha256K =
    [| 0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u; 0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
       0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u; 0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
       0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu; 0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
       0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u; 0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
       0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u; 0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
       0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u; 0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
       0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u; 0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
       0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u; 0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u |]

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n)
    else char (87 + n) // 'a'..'f'

let private rotr32 (x: uint32) (n: int) : uint32 =
    (x >>> n) ||| (x <<< (32 - n))

type private Sha256Ctx = {
    mutable H0: uint32
    mutable H1: uint32
    mutable H2: uint32
    mutable H3: uint32
    mutable H4: uint32
    mutable H5: uint32
    mutable H6: uint32
    mutable H7: uint32
    Buf: byte[]
    mutable BufLen: int
    mutable TotalBytes: int64
    W: uint32[]
}

let private sha256Init () : Sha256Ctx =
    { H0 = 0x6a09e667u
      H1 = 0xbb67ae85u
      H2 = 0x3c6ef372u
      H3 = 0xa54ff53au
      H4 = 0x510e527fu
      H5 = 0x9b05688cu
      H6 = 0x1f83d9abu
      H7 = 0x5be0cd19u
      Buf = Array.zeroCreate<byte> 64
      BufLen = 0
      TotalBytes = 0L
      W = Array.zeroCreate<uint32> 64 }

let private sha256Compress (ctx: Sha256Ctx) (block: byte[]) (off: int) : unit =
    let w = ctx.W
    let mutable i = 0
    while i < 16 do
        let j = off + i * 4
        w.[i] <-
            (uint32 block.[j] <<< 24)
            ||| (uint32 block.[j + 1] <<< 16)
            ||| (uint32 block.[j + 2] <<< 8)
            ||| uint32 block.[j + 3]
        i <- i + 1
    while i < 64 do
        let wm15 = w.[i - 15]
        let s0 = (rotr32 wm15 7) ^^^ (rotr32 wm15 18) ^^^ (wm15 >>> 3)
        let wm2 = w.[i - 2]
        let s1 = (rotr32 wm2 17) ^^^ (rotr32 wm2 19) ^^^ (wm2 >>> 10)
        w.[i] <- w.[i - 16] + s0 + w.[i - 7] + s1
        i <- i + 1

    let mutable a = ctx.H0
    let mutable b = ctx.H1
    let mutable c = ctx.H2
    let mutable d = ctx.H3
    let mutable e = ctx.H4
    let mutable f = ctx.H5
    let mutable g = ctx.H6
    let mutable h = ctx.H7

    let mutable r = 0
    while r < 64 do
        let bigS1 = (rotr32 e 6) ^^^ (rotr32 e 11) ^^^ (rotr32 e 25)
        let ch = (e &&& f) ^^^ ((~~~e) &&& g)
        let temp1 = h + bigS1 + ch + sha256K.[r] + w.[r]
        let bigS0 = (rotr32 a 2) ^^^ (rotr32 a 13) ^^^ (rotr32 a 22)
        let maj = (a &&& b) ^^^ (a &&& c) ^^^ (b &&& c)
        let temp2 = bigS0 + maj
        h <- g
        g <- f
        f <- e
        e <- d + temp1
        d <- c
        c <- b
        b <- a
        a <- temp1 + temp2
        r <- r + 1

    ctx.H0 <- ctx.H0 + a
    ctx.H1 <- ctx.H1 + b
    ctx.H2 <- ctx.H2 + c
    ctx.H3 <- ctx.H3 + d
    ctx.H4 <- ctx.H4 + e
    ctx.H5 <- ctx.H5 + f
    ctx.H6 <- ctx.H6 + g
    ctx.H7 <- ctx.H7 + h

let private sha256Update (ctx: Sha256Ctx) (data: byte[]) (off: int) (len: int) : unit =
    let mutable pos = off
    let mutable remLen = len
    ctx.TotalBytes <- ctx.TotalBytes + int64 len
    if ctx.BufLen > 0 then
        let need = 64 - ctx.BufLen
        let take = if remLen < need then remLen else need
        copyBytes data pos ctx.Buf ctx.BufLen take
        ctx.BufLen <- ctx.BufLen + take
        pos <- pos + take
        remLen <- remLen - take
        if ctx.BufLen = 64 then
            sha256Compress ctx ctx.Buf 0
            ctx.BufLen <- 0
    while remLen >= 64 do
        sha256Compress ctx data pos
        pos <- pos + 64
        remLen <- remLen - 64
    if remLen > 0 then
        copyBytes data pos ctx.Buf 0 remLen
        ctx.BufLen <- remLen

let private sha256UpdateByte (ctx: Sha256Ctx) (b: byte) : unit =
    ctx.TotalBytes <- ctx.TotalBytes + 1L
    ctx.Buf.[ctx.BufLen] <- b
    ctx.BufLen <- ctx.BufLen + 1
    if ctx.BufLen = 64 then
        sha256Compress ctx ctx.Buf 0
        ctx.BufLen <- 0

let private sha256UpdateU32LE (ctx: Sha256Ctx) (v: uint32) : unit =
    sha256UpdateByte ctx (byte (v &&& 0xFFu))
    sha256UpdateByte ctx (byte ((v >>> 8) &&& 0xFFu))
    sha256UpdateByte ctx (byte ((v >>> 16) &&& 0xFFu))
    sha256UpdateByte ctx (byte ((v >>> 24) &&& 0xFFu))

let private sha256UpdateAscii (ctx: Sha256Ctx) (s: string) : unit =
    let n = s.Length
    sha256UpdateU32LE ctx (uint32 n)
    let mutable i = 0
    while i < n do
        sha256UpdateByte ctx (byte (int s.[i]))
        i <- i + 1

let private writeU32BE (dst: byte[]) (off: int) (v: uint32) : unit =
    dst.[off] <- byte ((v >>> 24) &&& 0xFFu)
    dst.[off + 1] <- byte ((v >>> 16) &&& 0xFFu)
    dst.[off + 2] <- byte ((v >>> 8) &&& 0xFFu)
    dst.[off + 3] <- byte (v &&& 0xFFu)

let private sha256FinalBytes (ctx: Sha256Ctx) : byte[] =
    let bitLen = ctx.TotalBytes * 8L
    ctx.Buf.[ctx.BufLen] <- 0x80uy
    ctx.BufLen <- ctx.BufLen + 1
    if ctx.BufLen > 56 then
        while ctx.BufLen < 64 do
            ctx.Buf.[ctx.BufLen] <- 0uy
            ctx.BufLen <- ctx.BufLen + 1
        sha256Compress ctx ctx.Buf 0
        ctx.BufLen <- 0
    while ctx.BufLen < 56 do
        ctx.Buf.[ctx.BufLen] <- 0uy
        ctx.BufLen <- ctx.BufLen + 1
    let hi = uint32 ((bitLen >>> 32) &&& 0xFFFFFFFFL)
    let lo = uint32 (bitLen &&& 0xFFFFFFFFL)
    writeU32BE ctx.Buf 56 hi
    writeU32BE ctx.Buf 60 lo
    sha256Compress ctx ctx.Buf 0

    let out = Array.zeroCreate<byte> 32
    writeU32BE out 0 ctx.H0
    writeU32BE out 4 ctx.H1
    writeU32BE out 8 ctx.H2
    writeU32BE out 12 ctx.H3
    writeU32BE out 16 ctx.H4
    writeU32BE out 20 ctx.H5
    writeU32BE out 24 ctx.H6
    writeU32BE out 28 ctx.H7
    out

let private bytesToHexLower (data: byte[]) : string =
    let mutable s = ""
    let mutable i = 0
    while i < data.Length do
        let b = int data.[i]
        s <- s + string (hexDigit ((b >>> 4) &&& 0xF)) + string (hexDigit (b &&& 0xF))
        i <- i + 1
    s

let private sha256FinalHex (ctx: Sha256Ctx) : string =
    bytesToHexLower (sha256FinalBytes ctx)

/// Compute lowercase FIPS 180-4 SHA-256 hex digest of a byte array.
let sha256Hex (data: byte[]) : string =
    let ctx = sha256Init ()
    sha256Update ctx data 0 data.Length
    sha256FinalHex ctx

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

let private isValidProfileId (profileId: string) : bool =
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

let private isValidRef (r: PackageRef) : bool =
    isValidPkgName r.Name && isValidVersion r.Version && isValidDigestHex r.DigestHex

/// Strictly validate a package-relative asset path.
/// Rejects empty, leading '/', trailing '/', '//', '.', '..', '\\', NUL,
/// control chars, DEL, non-ASCII, segment len > 56, or depth > 32.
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

let private blocksForBytes (byteLen: int) : int =
    if byteLen <= 0 then 1
    else (byteLen + BlockSize - 1) / BlockSize

let private indexVolName (slot: int) : string =
    if slot = 0 then IndexVolName0 else IndexVolName1

let private writeVolumeBytes (cat: BlockPool.Catalog) (scratch: byte[]) (zeroBuf: byte[]) (volName: string) (data: byte[]) (maxBlocksQuota: int) : PackageResult<unit> =
    let needBlocks = blocksForBytes data.Length
    let maxBlks = if maxBlocksQuota > needBlocks then maxBlocksQuota else needBlocks
    let ownerRes =
        match BlockPool.openOwner cat volName with
        | BlockPool.Ok o -> Ok o
        | BlockPool.Err BlockPool.NotFound ->
            match BlockPool.provisionVolume cat volName needBlocks maxBlks with
            | BlockPool.Ok o -> Ok o
            | BlockPool.Err e -> Err (mapCatalogErr e)
        | BlockPool.Err e -> Err (mapCatalogErr e)
    match ownerRes with
    | Err e -> Err e
    | Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err e -> Err (Lease e)
        | BlockLease.Ok sess ->
            match BlockLease.capacity sess with
            | BlockLease.Err e -> Err (Lease e)
            | BlockLease.Ok curBlocks ->
                let resizeRes =
                    if curBlocks = needBlocks then BlockLease.Ok ()
                    else BlockLease.resize owner needBlocks
                match resizeRes with
                | BlockLease.Err e -> Err (Lease e)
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
                    | Some e -> Err e
                    | None ->
                        match BlockLease.flush sess with
                        | BlockLease.Ok () -> Ok ()
                        | BlockLease.Err e -> Err (Lease e)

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

let private writeNewImmutableVolume (cat: BlockPool.Catalog) (scratch: byte[]) (zeroBuf: byte[]) (volName: string) (data: byte[]) : PackageResult<unit> =
    let needBlocks = blocksForBytes data.Length
    match BlockPool.provisionVolume cat volName needBlocks needBlocks with
    | BlockPool.Err e -> Err (mapCatalogErr e)
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err e ->
            BlockPool.uninstallVolume cat volName |> ignore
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
                BlockPool.uninstallVolume cat volName |> ignore
                Err e
            | None ->
                match BlockLease.flush sess with
                | BlockLease.Ok () -> Ok ()
                | BlockLease.Err e ->
                    BlockPool.uninstallVolume cat volName |> ignore
                    Err (Lease e)

// ============================================================================
// Double-buffered package store index serialization
// ============================================================================

let private serializeIndex (seq: int64) (maxPackages: int) (packages: InstalledRecord[]) (profiles: ProfileState[]) : byte[] =
    let mutable bodySize = 8 // pkgCount (4) + profCount (4)
    let mutable i = 0
    while i < packages.Length do
        let p = packages.[i]
        bodySize <- bodySize + (4 + p.Ref.Name.Length) + (4 + p.Ref.Version.Length) + (4 + p.Ref.DigestHex.Length) + 8
        i <- i + 1
    let mutable j = 0
    while j < profiles.Length do
        let pr = profiles.[j]
        bodySize <- bodySize + (4 + pr.ProfileId.Length) + 8 + 4
        let mutable k = 0
        while k < pr.Refs.Length do
            let r = pr.Refs.[k]
            bodySize <- bodySize + (4 + r.Name.Length) + (4 + r.Version.Length) + (4 + r.DigestHex.Length)
            k <- k + 1
        j <- j + 1

    let buf = Array.zeroCreate<byte> (IndexHeaderBytes + bodySize)
    let mutable pos = IndexHeaderBytes
    writeI32LE buf pos packages.Length; pos <- pos + 4
    writeI32LE buf pos profiles.Length; pos <- pos + 4

    i <- 0
    while i < packages.Length do
        let p = packages.[i]
        pos <- writeAsciiBytes buf pos p.Ref.Name
        pos <- writeAsciiBytes buf pos p.Ref.Version
        pos <- writeAsciiBytes buf pos p.Ref.DigestHex
        writeI32LE buf pos (provenanceToInt p.Provenance); pos <- pos + 4
        writeI32LE buf pos p.BlobBytes; pos <- pos + 4
        i <- i + 1

    j <- 0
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
            if pkgCount < 0 || pkgCount > maxPkgs || profCount < 0 || profCount > 4096 then None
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
                        if not (isValidProfileId profId) || p1 > limit - 12 then ok <- false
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

let private commitIndex (store: PackageStore) (nextPackages: InstalledRecord[]) (nextProfiles: ProfileState[]) : PackageResult<unit> =
    let nextSeq = store.Seq + 1L
    let nextSlot = int (store.Seq % 2L)
    let encoded = serializeIndex nextSeq store.MaxPackages nextPackages nextProfiles
    match writeVolumeBytes store.Catalog store.Scratch store.ZeroBuf (indexVolName nextSlot) encoded IndexMaxBlocks with
    | Err e -> Err e
    | Ok () ->
        store.Seq <- nextSeq
        store.ActiveSlot <- nextSlot
        store.Packages <- nextPackages
        store.Profiles <- nextProfiles
        Ok ()

// ============================================================================
// Package blob serialization, hashing & verification
// ============================================================================

let private computePackageDigest (name: string) (version: string) (deps: PackageRef[]) (entrypoints: string[]) (assets: StagedAsset[]) : string =
    let ctx = sha256Init ()
    sha256UpdateAscii ctx "RBTPKG1"
    sha256UpdateAscii ctx name
    sha256UpdateAscii ctx version
    sha256UpdateU32LE ctx (uint32 deps.Length)
    let mutable i = 0
    while i < deps.Length do
        sha256UpdateAscii ctx deps.[i].Name
        sha256UpdateAscii ctx deps.[i].Version
        sha256UpdateAscii ctx deps.[i].DigestHex
        i <- i + 1
    sha256UpdateU32LE ctx (uint32 entrypoints.Length)
    i <- 0
    while i < entrypoints.Length do
        sha256UpdateAscii ctx entrypoints.[i]
        i <- i + 1
    sha256UpdateU32LE ctx (uint32 assets.Length)
    i <- 0
    while i < assets.Length do
        sha256UpdateAscii ctx assets.[i].Path
        sha256UpdateU32LE ctx (uint32 assets.[i].Data.Length)
        if assets.[i].Data.Length > 0 then
            sha256Update ctx assets.[i].Data 0 assets.[i].Data.Length
        i <- i + 1
    sha256FinalHex ctx

let private serializeBlob (name: string) (version: string) (provenance: Provenance) (deps: PackageRef[]) (entrypoints: string[]) (assets: StagedAsset[]) : byte[] =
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
                                            if aCount <> assetCount then Err CorruptStore
                                            else
                                                let assets = Array.zeroCreate<StagedAsset> aCount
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

let private isGrantLive (grant: ClosureGrant) : bool =
    grant.Profile.RevokeEpoch = grant.RevokeEpoch

let private isViewLive (view: PackageView) : bool =
    view.Profile.RevokeEpoch = view.RevokeEpoch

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
            match writeVolumeBytes cat scratch zeroBuf IndexVolName0 initIndex IndexMaxBlocks with
            | Err e -> Err e
            | Ok () ->
                Ok {
                    Catalog = cat
                    MaxPackages = maxPackages
                    Seq = 1L
                    ActiveSlot = 0
                    Packages = emptyPkgs
                    Profiles = emptyProfs
                    Scratch = scratch
                    ZeroBuf = zeroBuf
                }

/// Mount an existing package store without ever auto-formatting.
let mountStore (backend: BlockLease.BlockBackend) : PackageResult<PackageStore> =
    match BlockPool.mountAndOpen backend with
    | BlockPool.Err e -> Err (mapCatalogErr e)
    | BlockPool.Ok cat ->
        let scratch = Array.zeroCreate<byte> BlockSize
        let zeroBuf = Array.zeroCreate<byte> BlockSize
        // Cap index read to 64 MiB sanity limit.
        let maxIndexBytes = 64 * 1024 * 1024
        let s0 =
            match readVolumeBytes cat scratch IndexVolName0 maxIndexBytes with
            | Ok raw -> decodeIndexSlot 0 raw
            | Err _ -> None
        let s1 =
            match readVolumeBytes cat scratch IndexVolName1 maxIndexBytes with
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
            elif store.Packages.Length >= store.MaxPackages then
                Err QuotaExceeded
            else
                let blob = serializeBlob st.Name st.Version st.Provenance st.Deps st.Entrypoints assets
                match writeNewImmutableVolume store.Catalog store.Scratch store.ZeroBuf digestHex blob with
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
                        Provenance = st.Provenance
                        BlobBytes = blob.Length
                    }
                    match commitIndex store nextPkgs store.Profiles with
                    | Err e ->
                        BlockPool.uninstallVolume store.Catalog digestHex |> ignore
                        Err e
                    | Ok () ->
                        st.Committed <- true
                        Ok pkgRef

/// Atomically bind a profile to a validated package closure and bump its
/// binding generation (supports both upgrade and rollback).
let bindProfile (store: PackageStore) (profileId: string) (allowedRefs: PackageRef[]) : PackageResult<int64> =
    if not (isValidProfileId profileId) then Err InvalidName
    elif isNull allowedRefs then Err InvalidAsset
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
            let idx = findProfileIndex store.Profiles profileId
            let nextProfs = Array.zeroCreate<ProfileState> (if idx >= 0 then store.Profiles.Length else store.Profiles.Length + 1)
            let mutable k = 0
            while k < store.Profiles.Length do
                if k = idx then
                    let p = store.Profiles.[k]
                    nextProfs.[k] <- {
                        ProfileId = p.ProfileId
                        BindingGen = p.BindingGen + 1L
                        RevokeEpoch = p.RevokeEpoch
                        Refs = refs
                    }
                else
                    nextProfs.[k] <- store.Profiles.[k]
                k <- k + 1
            let newGen =
                if idx >= 0 then
                    nextProfs.[idx].BindingGen
                else
                    nextProfs.[store.Profiles.Length] <- {
                        ProfileId = profileId
                        BindingGen = 1L
                        RevokeEpoch = 0L
                        Refs = refs
                    }
                    1L
            let savedOld = if idx >= 0 then Some store.Profiles.[idx] else None
            match commitIndex store store.Packages nextProfs with
            | Err e -> Err e
            | Ok () ->
                // Preserve the original ProfileState object for existing profiles so
                // previously issued grants/views stay linked to revokeProfileGrants.
                match savedOld with
                | Some live ->
                    live.BindingGen <- newGen
                    live.Refs <- refs
                    store.Profiles.[idx] <- live
                | None -> ()
                Ok newGen

/// Uninstall all packages not referenced by any live profile closure and
/// reclaim their BlockPool volumes and physical blocks.
let gcUnreferenced (store: PackageStore) : PackageResult<int> =
    let isReferenced (r: PackageRef) : bool =
        let mutable used = false
        let mutable pi = 0
        while not used && pi < store.Profiles.Length do
            let refs = store.Profiles.[pi].Refs
            let mutable ri = 0
            while not used && ri < refs.Length do
                if sameRef refs.[ri] r then used <- true
                ri <- ri + 1
            pi <- pi + 1
        used

    let keep = Array.zeroCreate<InstalledRecord> store.Packages.Length
    let remove = Array.zeroCreate<string> store.Packages.Length
    let mutable keepCount = 0
    let mutable remCount = 0
    let mutable i = 0
    while i < store.Packages.Length do
        let pkg = store.Packages.[i]
        if isReferenced pkg.Ref then
            keep.[keepCount] <- pkg
            keepCount <- keepCount + 1
        else
            remove.[remCount] <- pkg.Ref.DigestHex
            remCount <- remCount + 1
        i <- i + 1

    if remCount = 0 then Ok 0
    else
        let nextPkgs = Array.sub keep 0 keepCount
        // Commit the index FIRST so a crash never leaves the index pointing at deleted blobs.
        match commitIndex store nextPkgs store.Profiles with
        | Err e -> Err e
        | Ok () ->
            let mutable j = 0
            while j < remCount do
                BlockPool.uninstallVolume store.Catalog remove.[j] |> ignore
                j <- j + 1
            Ok remCount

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
            }

/// Immediately invalidate all ClosureGrants and PackageViews issued for `profileId`.
let revokeProfileGrants (store: PackageStore) (profileId: string) : unit =
    let idx = findProfileIndex store.Profiles profileId
    if idx >= 0 then
        let prof = store.Profiles.[idx]
        prof.RevokeEpoch <- prof.RevokeEpoch + 1L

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
        else
            let r = grant.AllowedRefs.[foundIdx]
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
                let checkLive () =
                    isViewLive view && findInstalledByRef view.Store.Packages view.Ref >= 0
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

/// Project a PackageView as a read-only VfsScope.BackingStore with synthesized
/// subdirectories. WriteFile, Delete, and Mkdir always return VfsScope.Err VfsScope.Denied.
let asReadOnlyVfs (view: PackageView) : VfsScope.BackingStore =
    let mapErr (e: PackageError) : VfsScope.ScopeError =
        match e with
        | Revoked -> VfsScope.Revoked
        | NotFound -> VfsScope.NotFound
        | InvalidAsset -> VfsScope.InvalidPath
        | Denied -> VfsScope.Denied
        | _ -> VfsScope.BackendError

    let statPath (segs: string[]) : VfsScope.ScopeResult<VfsScope.Stat> =
        if not (isViewLive view) then VfsScope.Err VfsScope.Revoked
        elif not (areValidSegments segs) then VfsScope.Err VfsScope.InvalidPath
        elif segs.Length = 0 then VfsScope.Ok { Kind = VfsScope.Dir; Size = 0L }
        else
            match listAssets view with
            | Err e -> VfsScope.Err (mapErr e)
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
            | Err e -> VfsScope.Err (mapErr e)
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
                | Err e -> VfsScope.Err (mapErr e)

    { Stat = statPath
      List = listPath
      ReadFile = readPath
      WriteFile = fun _ _ -> VfsScope.Err VfsScope.Denied
      Delete = fun _ -> VfsScope.Err VfsScope.Denied
      Mkdir = fun _ -> VfsScope.Err VfsScope.Denied }
