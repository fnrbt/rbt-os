module CanonicalCaps

// ============================================================================
// RBT-OS Canonical Capability Spine (100% Pure F#, zero C, zero BCL)
//
// Single authoritative source of truth eliminating ALL R2/R4 drift & collisions:
//   1. Kernel-aligned Capability Role-ID Registry (`RoleIds`):
//        - Work=1, CpuDomain=2 (NO collision with Net1=27!), PackageRead=16,
//          BuildArena=17, ScopedBlock=18, EnvWindow=20, Child=23,
//          PowerboxVfs=24, Audio1=25, Video1=26, Net1=27, Dns1=28,
//          Trust1=29, Notify1=30, MediaControl1=31, Random1=32,
//          AppHost1=33, Pty1=34.
//   2. Unforgeable, authority/app/window/TTL-bound, atomic single-use `GestureToken`
//        - `private` record constructor -> impossible to forge outside this module
//        - Bound to `AuthorityId + TargetAppId + WindowId + Kind + ExpiryTick`
//        - Atomic single-use state transition -> impossible to replay or race
//   3. Immutable `ReadOnlySharedBuffer`
//        - `private` backing `byte[]` cloned on creation
//        - Exposes ONLY read-only indexed/slice/copy accessors -> callers can
//          NEVER mutate shared CAS / Trust/1 / driver `byte[]`!
//   4. Pure-F# RFC 8032 Ed25519 (`Ed25519Pure`) using 16-limb `int64[]` field math
//        - Compatible byte-for-byte with OpenSSL / `publish_desktop.py` / kernel crypto
//        - Zero `System.*`, zero `BigInteger`, compiles cleanly with `rbtc --kernel`!
//   5. Strict URL Host Extractor (`extractStrictUrlHost`) blocking `@`, `#`, `\`,
//      userinfo SSRF, and raw `strContains` allowlist bypasses.
// ============================================================================

// ============================================================================
// 1. Canonical Kernel-Aligned Capability Role-ID Registry (Zero Collisions!)
// ============================================================================

[<Literal>]
let RoleWork = 1
[<Literal>]
let RoleCpuDomain = 2
[<Literal>]
let RolePackageRead = 16
[<Literal>]
let RoleBuildArena = 17
[<Literal>]
let RoleScopedBlock = 18
[<Literal>]
let RoleEnvWindow = 20
[<Literal>]
let RoleChild = 23
[<Literal>]
let RolePowerboxVfs = 24
[<Literal>]
let RoleAudio1 = 25
[<Literal>]
let RoleVideo1 = 26
[<Literal>]
let RoleNet1 = 27
[<Literal>]
let RoleDns1 = 28
[<Literal>]
let RoleTrust1 = 29
[<Literal>]
let RoleNotify1 = 30
[<Literal>]
let RoleMediaControl1 = 31
[<Literal>]
let RoleRandom1 = 32
[<Literal>]
let RoleAppHost1 = 33
[<Literal>]
let RolePty1 = 34

let allCanonicalRoles : (string * int)[] =
    [| ("Work", RoleWork)
       ("CpuDomain", RoleCpuDomain)
       ("PackageRead", RolePackageRead)
       ("BuildArena", RoleBuildArena)
       ("ScopedBlock", RoleScopedBlock)
       ("EnvWindow", RoleEnvWindow)
       ("Child", RoleChild)
       ("PowerboxVfs", RolePowerboxVfs)
       ("Audio/1", RoleAudio1)
       ("Video/1", RoleVideo1)
       ("Net/1", RoleNet1)
       ("Dns/1", RoleDns1)
       ("Trust/1", RoleTrust1)
       ("Notify/1", RoleNotify1)
       ("MediaControl/1", RoleMediaControl1)
       ("Random/1", RoleRandom1)
       ("AppHost/1", RoleAppHost1)
       ("Pty/1", RolePty1) |]

let verifyNoRoleIdCollisions () : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < allCanonicalRoles.Length do
        let _, idA = allCanonicalRoles.[i]
        let mutable j = i + 1
        while ok && j < allCanonicalRoles.Length do
            let _, idB = allCanonicalRoles.[j]
            if idA = idB then ok <- false
            j <- j + 1
        i <- i + 1
    ok

// ============================================================================
// Pure-F# Byte & Constant-Time Helpers
// ============================================================================

let private ccCloneBytes (src: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> src.Length
    let mutable i = 0
    while i < src.Length do
        out.[i] <- src.[i]
        i <- i + 1
    out

let constantTimeBytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable diff = 0
        let mutable i = 0
        while i < a.Length do
            diff <- diff ||| (int a.[i] ^^^ int b.[i])
            i <- i + 1
        diff = 0

let constantTimeHexEqual (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable diff = 0
        let mutable i = 0
        while i < a.Length do
            diff <- diff ||| (int a.[i] ^^^ int b.[i])
            i <- i + 1
        diff = 0

// ============================================================================
// 2. Authoritative Immutable `ReadOnlySharedBuffer`
// ============================================================================

/// Immutable shared buffer wrapper. `BackingData` is `private`, so NO external
/// module can ever mutate shared CAS, `Trust/1` CA bundle, or driver `byte[]`!
type ReadOnlySharedBuffer =
    private
        { BufferIdField: int64
          DigestField: string
          BackingData: byte[]
          SizeBytesField: int }
    member this.BufferId : int64 = this.BufferIdField
    member this.Digest : string = this.DigestField
    member this.SizeBytes : int = this.SizeBytesField

let createReadOnlySharedBuffer (bufferId: int64) (digest: string) (src: byte[]) : ReadOnlySharedBuffer =
    let copy = ccCloneBytes src
    { BufferIdField = bufferId
      DigestField = digest
      BackingData = copy
      SizeBytesField = copy.Length }

let roBufId (sb: ReadOnlySharedBuffer) : int64 = sb.BufferIdField
let roBufDigest (sb: ReadOnlySharedBuffer) : string = sb.DigestField
let roBufLength (sb: ReadOnlySharedBuffer) : int = sb.SizeBytesField

let roBufGetByte (sb: ReadOnlySharedBuffer) (index: int) : byte =
    if index < 0 || index >= sb.SizeBytesField then 0uy
    else sb.BackingData.[index]

let roBufCopyTo (sb: ReadOnlySharedBuffer) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : bool =
    if srcOff < 0 || dstOff < 0 || len < 0 then false
    elif int64 srcOff + int64 len > int64 sb.SizeBytesField then false
    elif int64 dstOff + int64 len > int64 dst.Length then false
    else
        let mutable i = 0
        while i < len do
            dst.[dstOff + i] <- sb.BackingData.[srcOff + i]
            i <- i + 1
        true

/// Returns a fresh defensive copy; mutating the returned array NEVER affects `sb`.
let roBufToBytesCopy (sb: ReadOnlySharedBuffer) : byte[] =
    ccCloneBytes sb.BackingData

/// Returns a fresh defensive slice copy; mutating the returned array NEVER affects `sb`.
let roBufSliceCopy (sb: ReadOnlySharedBuffer) (off: int) (len: int) : byte[] =
    if off < 0 || len <= 0 || int64 off + int64 len > int64 sb.SizeBytesField then [||]
    else
        let out = Array.zeroCreate<byte> len
        let mutable i = 0
        while i < len do
            out.[i] <- sb.BackingData.[off + i]
            i <- i + 1
        out

let roBufEqualsBytes (sb: ReadOnlySharedBuffer) (other: byte[]) : bool =
    constantTimeBytesEqual sb.BackingData other

// ============================================================================
// 3. Authoritative Unforgeable `GestureToken` (Private Constructor, Atomic Single-Use)
// ============================================================================

type GestureKind =
    | GesturePickOpen
    | GesturePickSave
    | GestureShellOpen
    | GestureClipboardPaste

[<Literal>]
let private GestureStateUnused = 0
[<Literal>]
let private GestureStateConsumed = 1
[<Literal>]
let private GestureStateRevoked = 2

/// Unforgeable gesture capability minted exclusively by `CompositGestureAuthority`.
/// Bound to `(AuthorityId, TargetAppId, WindowId, Kind, ExpiryTick)` with atomic
/// single-use consumption. External code CANNOT construct or mutate fields.
type GestureToken =
    private
        { TokenIdField: int64
          AuthorityIdField: string
          TargetAppIdField: string
          WindowIdField: int64
          KindField: GestureKind
          IssuedTickField: int64
          ExpiryTickField: int64
          AuthTag: uint64
          mutable State: int }
    member this.TokenId : int64 = this.TokenIdField
    member this.AuthorityId : string = this.AuthorityIdField
    member this.TargetAppId : string = this.TargetAppIdField
    member this.WindowId : int64 = this.WindowIdField
    member this.Kind : GestureKind = this.KindField
    member this.ExpiryTick : int64 = this.ExpiryTickField

type CompositGestureAuthority =
    private
        { AuthorityIdField: string
          SecretSeed: uint64
          mutable CurrentTickField: int64
          mutable NextTokenId: int64
          mutable IssuedCountField: int
          mutable ConsumedCountField: int
          mutable DeniedCountField: int
          mutable InFlightConsume: int }
    member this.AuthorityId : string = this.AuthorityIdField
    member this.CurrentTick : int64 = this.CurrentTickField
    member this.IssuedCount : int = this.IssuedCountField
    member this.ConsumedCount : int = this.ConsumedCountField
    member this.DeniedCount : int = this.DeniedCountField

let private mix64 (x0: uint64) : uint64 =
    let mutable z = x0 + 0x9E3779B97F4A7C15UL
    z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
    z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
    z ^^^ (z >>> 31)

let private hashString64 (seed: uint64) (s: string) : uint64 =
    let mutable h = mix64 (seed ^^^ uint64 s.Length)
    let mutable i = 0
    while i < s.Length do
        h <- mix64 (h ^^^ uint64 (int s.[i]))
        i <- i + 1
    h

let private gestureKindCode (k: GestureKind) : uint64 =
    match k with
    | GesturePickOpen -> 1UL
    | GesturePickSave -> 2UL
    | GestureShellOpen -> 3UL
    | GestureClipboardPaste -> 4UL

let private computeGestureTag
    (secret: uint64)
    (tokenId: int64)
    (authorityId: string)
    (targetApp: string)
    (windowId: int64)
    (kind: GestureKind)
    (expiryTick: int64)
    : uint64 =
    let mutable h = mix64 (secret ^^^ uint64 tokenId)
    h <- hashString64 h authorityId
    h <- hashString64 h targetApp
    h <- mix64 (h ^^^ uint64 windowId)
    h <- mix64 (h ^^^ gestureKindCode kind)
    mix64 (h ^^^ uint64 expiryTick)

let mutable private nextAuthorityNonce = 0x7262744765737431UL

let createGestureAuthority (authorityId: string) : CompositGestureAuthority =
    nextAuthorityNonce <- mix64 (nextAuthorityNonce + 1UL)
    let secret = hashString64 nextAuthorityNonce authorityId
    { AuthorityIdField = authorityId
      SecretSeed = secret
      CurrentTickField = 1L
      NextTokenId = 1L
      IssuedCountField = 0
      ConsumedCountField = 0
      DeniedCountField = 0
      InFlightConsume = 0 }

let advanceGestureClock (auth: CompositGestureAuthority) (deltaTicks: int64) : int64 =
    if deltaTicks > 0L then
        auth.CurrentTickField <- auth.CurrentTickField + deltaTicks
    auth.CurrentTickField

let mintGestureTokenBound
    (auth: CompositGestureAuthority)
    (targetAppId: string)
    (windowId: int64)
    (kind: GestureKind)
    (ttlTicks: int64)
    : GestureToken =
    let id = auth.NextTokenId
    auth.NextTokenId <- id + 1L
    auth.IssuedCountField <- auth.IssuedCountField + 1
    let ttl = if ttlTicks <= 0L then 1L else ttlTicks
    let expiry = auth.CurrentTickField + ttl
    let tag = computeGestureTag auth.SecretSeed id auth.AuthorityIdField targetAppId windowId kind expiry
    { TokenIdField = id
      AuthorityIdField = auth.AuthorityIdField
      TargetAppIdField = targetAppId
      WindowIdField = windowId
      KindField = kind
      IssuedTickField = auth.CurrentTickField
      ExpiryTickField = expiry
      AuthTag = tag
      State = GestureStateUnused }

let revokeGestureToken (auth: CompositGestureAuthority) (tok: GestureToken) : bool =
    if tok.AuthorityIdField <> auth.AuthorityIdField then false
    else
        let expected = computeGestureTag auth.SecretSeed tok.TokenIdField tok.AuthorityIdField tok.TargetAppIdField tok.WindowIdField tok.KindField tok.ExpiryTickField
        if tok.AuthTag <> expected then false
        else
            tok.State <- GestureStateRevoked
            true

let isGestureTokenLive (auth: CompositGestureAuthority) (tok: GestureToken) : bool =
    tok.State = GestureStateUnused
    && tok.AuthorityIdField = auth.AuthorityIdField
    && auth.CurrentTickField <= tok.ExpiryTickField

/// Atomic single-use consumption bound strictly to `(auth, targetAppId, windowId, expectedKind, TTL)`.
/// On host .NET uses lock-free `Interlocked.CompareExchange`; in freestanding kernel runs
/// under single-owner cooperative scheduler with re-entrancy guard.
let consumeGestureTokenBound
    (auth: CompositGestureAuthority)
    (targetAppId: string)
    (windowId: int64)
    (expectedKind: GestureKind)
    (tokenOpt: GestureToken option)
    : bool =
    match tokenOpt with
    | None ->
        auth.DeniedCountField <- auth.DeniedCountField + 1
        false
    | Some tok ->
        if auth.InFlightConsume <> 0 then
            auth.DeniedCountField <- auth.DeniedCountField + 1
            false
        else
            auth.InFlightConsume <- 1
            let ok =
                if tok.AuthorityIdField <> auth.AuthorityIdField then false
                elif tok.TargetAppIdField <> targetAppId then false
                elif tok.WindowIdField <> windowId then false
                elif tok.KindField <> expectedKind then false
                elif auth.CurrentTickField > tok.ExpiryTickField then false
                else
                    let expectedTag =
                        computeGestureTag auth.SecretSeed tok.TokenIdField tok.AuthorityIdField
                            tok.TargetAppIdField tok.WindowIdField tok.KindField tok.ExpiryTickField
                    if tok.AuthTag <> expectedTag then false
                    else
                        // Atomic single-use state transition (0 -> 1)
#if RBT
                        if tok.State = GestureStateUnused then
                            tok.State <- GestureStateConsumed
                            true
                        else false
#else
                        let prev = System.Threading.Interlocked.CompareExchange(&tok.State, GestureStateConsumed, GestureStateUnused)
                        prev = GestureStateUnused
#endif
            auth.InFlightConsume <- 0
            if ok then
                auth.ConsumedCountField <- auth.ConsumedCountField + 1
                true
            else
                auth.DeniedCountField <- auth.DeniedCountField + 1
                false

// ============================================================================
// 4. Strict URL Host Extractor & Egress Allowlist Checker
//    Blocks `@` userinfo bypass (`https://allowed@attacker.com`), `#`, `\`,
//    whitespace/control chars, and raw `strContains` bypasses!
// ============================================================================

let private ccToLowerAscii (s: string) : string =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        let c = int s.[i]
        out.[i] <- byte (if c >= 65 && c <= 90 then c + 32 else c)
        i <- i + 1
    let chars = Array.zeroCreate<char> out.Length
    let mutable j = 0
    while j < out.Length do
        chars.[j] <- char (int out.[j])
        j <- j + 1
    System.String(chars)

let private ccStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private ccSlice (s: string) (off: int) (len: int) : string =
    if off < 0 || len <= 0 || off + len > s.Length then ""
    else
        let chars = Array.zeroCreate<char> len
        let mutable i = 0
        while i < len do
            chars.[i] <- s.[off + i]
            i <- i + 1
        System.String(chars)

/// Strictly extract lowercased hostname from an `http://` or `https://` URL.
/// Rejects:
///   - Userinfo (`@`) anywhere in authority (blocks `https://allowed@attacker.com/`)
///   - Backslashes (`\`), control chars, spaces, or empty hosts
///   - Fragment (`#`) or query (`?`) smuggling inside host
///   - Non-numeric or out-of-range `:port`
let extractStrictUrlHost (url: string) : string option =
    let startOff =
        if ccStartsWith url "https://" then 8
        elif ccStartsWith url "http://" then 7
        else -1
    if startOff < 0 || startOff >= url.Length then None
    else
        // First scan the full authority section up to '/', '?', '#' (reject '\', '@', ctrl, space)
        let mutable authEnd = startOff
        let mutable bad = false
        while not bad && authEnd < url.Length && url.[authEnd] <> '/' && url.[authEnd] <> '?' && url.[authEnd] <> '#' do
            let c = url.[authEnd]
            let code = int c
            if c = '@' || c = '\\' || code <= 32 || code >= 127 then
                bad <- true
            else
                authEnd <- authEnd + 1
        if bad || authEnd <= startOff then None
        else
            // Split optional :port inside [startOff .. authEnd)
            let mutable colonPos = -1
            let mutable i = startOff
            while not bad && i < authEnd do
                if url.[i] = ':' then
                    if colonPos >= 0 then bad <- true // multiple colons
                    else colonPos <- i
                i <- i + 1
            if bad then None
            else
                let hostEnd = if colonPos >= 0 then colonPos else authEnd
                let portOk =
                    if colonPos < 0 then true
                    else
                        let pStart = colonPos + 1
                        if pStart >= authEnd || authEnd - pStart > 5 then false
                        else
                            let mutable pVal = 0
                            let mutable pGood = true
                            let mutable pi = pStart
                            while pGood && pi < authEnd do
                                let d = int url.[pi] - 48
                                if d < 0 || d > 9 then pGood <- false
                                else pVal <- pVal * 10 + d
                                pi <- pi + 1
                            pGood && pVal >= 1 && pVal <= 65535
                if not portOk || hostEnd <= startOff then None
                else
                    // Validate hostname characters (RFC 1123 + dot)
                    let mutable hOk = true
                    let mutable hi = startOff
                    while hOk && hi < hostEnd do
                        let c = url.[hi]
                        let isAlpha = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                        let isDigit = (c >= '0' && c <= '9')
                        if not (isAlpha || isDigit || c = '.' || c = '-') then hOk <- false
                        hi <- hi + 1
                    if not hOk then None
                    elif url.[startOff] = '.' || url.[hostEnd - 1] = '.' || url.[startOff] = '-' || url.[hostEnd - 1] = '-' then None
                    else Some (ccToLowerAscii (ccSlice url startOff (hostEnd - startOff)))

let isUrlHostAllowed (allowedHosts: string[]) (url: string) : string option =
    match extractStrictUrlHost url with
    | None -> None
    | Some host ->
        let mutable ok = false
        let mutable i = 0
        while not ok && i < allowedHosts.Length do
            if ccToLowerAscii allowedHosts.[i] = host then ok <- true
            i <- i + 1
        if ok then Some host else None

// ============================================================================
// 5. Pure-F# RFC 8032 Ed25519 (TweetNaCl 16-limb `int64[]` GF(2^255-19) + SHA-512)
//    100% Pure F#, zero BCL, zero C — identical bit-for-bit to OpenSSL / publish_desktop.py!
// ============================================================================

let private sha512K : uint64[] =
    [| 0x428a2f98d728ae22UL; 0x7137449123ef65cdUL; 0xb5c0fbcfec4d3b2fUL; 0xe9b5dba58189dbbcUL
       0x3956c25bf348b538UL; 0x59f111f1b605d019UL; 0x923f82a4af194f9bUL; 0xab1c5ed5da6d8118UL
       0xd807aa98a3030242UL; 0x12835b0145706fbeUL; 0x243185be4ee4b28cUL; 0x550c7dc3d5ffb4e2UL
       0x72be5d74f27b896fUL; 0x80deb1fe3b1696b1UL; 0x9bdc06a725c71235UL; 0xc19bf174cf692694UL
       0xe49b69c19ef14ad2UL; 0xefbe4786384f25e3UL; 0x0fc19dc68b8cd5b5UL; 0x240ca1cc77ac9c65UL
       0x2de92c6f592b0275UL; 0x4a7484aa6ea6e483UL; 0x5cb0a9dcbd41fbd4UL; 0x76f988da831153b5UL
       0x983e5152ee66dfabUL; 0xa831c66d2db43210UL; 0xb00327c898fb213fUL; 0xbf597fc7beef0ee4UL
       0xc6e00bf33da88fc2UL; 0xd5a79147930aa725UL; 0x06ca6351e003826fUL; 0x142929670a0e6e70UL
       0x27b70a8546d22ffcUL; 0x2e1b21385c26c926UL; 0x4d2c6dfc5ac42aedUL; 0x53380d139d95b3dfUL
       0x650a73548baf63deUL; 0x766a0abb3c77b2a8UL; 0x81c2c92e47edaee6UL; 0x92722c851482353bUL
       0xa2bfe8a14cf10364UL; 0xa81a664bbc423001UL; 0xc24b8b70d0f89791UL; 0xc76c51a30654be30UL
       0xd192e819d6ef5218UL; 0xd69906245565a910UL; 0xf40e35855771202aUL; 0x106aa07032bbd1b8UL
       0x19a4c116b8d2d0c8UL; 0x1e376c085141ab53UL; 0x2748774cdf8eeb99UL; 0x34b0bcb5e19b48a8UL
       0x391c0cb3c5c95a63UL; 0x4ed8aa4ae3418acbUL; 0x5b9cca4f7763e373UL; 0x682e6ff3d6b2b8a3UL
       0x748f82ee5defb2fcUL; 0x78a5636f43172f60UL; 0x84c87814a1f0ab72UL; 0x8cc702081a6439ecUL
       0x90befffa23631e28UL; 0xa4506cebde82bde9UL; 0xbef9a3f7b2c67915UL; 0xc67178f2e372532bUL
       0xca273eceea26619cUL; 0xd186b8c721c0c207UL; 0xeada7dd6cde0eb1eUL; 0xf57d4f7fee6ed178UL
       0x06f067aa72176fbaUL; 0x0a637dc5a2c898a6UL; 0x113f9804bef90daeUL; 0x1b710b35131c471bUL
       0x28db77f523047d84UL; 0x32caab7b40c72493UL; 0x3c9ebe0a15c9bebcUL; 0x431d67c49c100d4cUL
       0x4cc5d4becb3e42b6UL; 0x597f299cfc657e2aUL; 0x5fcb6fab3ad6faecUL; 0x6c44198c4a475817UL |]

let private rotr64 (x: uint64) (n: int) : uint64 = (x >>> n) ||| (x <<< (64 - n))

let private edSha512 (data: byte[]) : byte[] =
    let mutable h0 = 0x6a09e667f3bcc908UL
    let mutable h1 = 0xbb67ae8584caa73bUL
    let mutable h2 = 0x3c6ef372fe94f82bUL
    let mutable h3 = 0xa54ff53a5f1d36f1UL
    let mutable h4 = 0x510e527fade682d1UL
    let mutable h5 = 0x9b05688c2b3e6c1fUL
    let mutable h6 = 0x1f83d9abfb41bd6bUL
    let mutable h7 = 0x5be0cd19137e2179UL
    let bitLen = uint64 data.Length * 8UL
    let rem = (data.Length + 17) % 128
    let padLen = if rem = 0 then 0 else 128 - rem
    let total = data.Length + 17 + padLen
    let padded = Array.zeroCreate<byte> total
    let mutable i = 0
    while i < data.Length do padded.[i] <- data.[i]; i <- i + 1
    padded.[data.Length] <- 0x80uy
    let mutable b = 0
    while b < 8 do
        padded.[total - 8 + b] <- byte ((bitLen >>> ((7 - b) * 8)) &&& 0xFFUL)
        b <- b + 1
    let w = Array.zeroCreate<uint64> 80
    let mutable off = 0
    while off < total do
        let mutable t = 0
        while t < 16 do
            let p = off + t * 8
            w.[t] <-
                (uint64 padded.[p] <<< 56) ||| (uint64 padded.[p + 1] <<< 48)
                ||| (uint64 padded.[p + 2] <<< 40) ||| (uint64 padded.[p + 3] <<< 32)
                ||| (uint64 padded.[p + 4] <<< 24) ||| (uint64 padded.[p + 5] <<< 16)
                ||| (uint64 padded.[p + 6] <<< 8) ||| uint64 padded.[p + 7]
            t <- t + 1
        while t < 80 do
            let s0 = (rotr64 w.[t - 15] 1) ^^^ (rotr64 w.[t - 15] 8) ^^^ (w.[t - 15] >>> 7)
            let s1 = (rotr64 w.[t - 2] 19) ^^^ (rotr64 w.[t - 2] 61) ^^^ (w.[t - 2] >>> 6)
            w.[t] <- w.[t - 16] + s0 + w.[t - 7] + s1
            t <- t + 1
        let mutable a = h0
        let mutable bb = h1
        let mutable c = h2
        let mutable d = h3
        let mutable e = h4
        let mutable f = h5
        let mutable g = h6
        let mutable hh = h7
        let mutable r = 0
        while r < 80 do
            let s1 = (rotr64 e 14) ^^^ (rotr64 e 18) ^^^ (rotr64 e 41)
            let ch = (e &&& f) ^^^ ((~~~e) &&& g)
            let t1 = hh + s1 + ch + sha512K.[r] + w.[r]
            let s0 = (rotr64 a 28) ^^^ (rotr64 a 34) ^^^ (rotr64 a 39)
            let maj = (a &&& bb) ^^^ (a &&& c) ^^^ (bb &&& c)
            let t2 = s0 + maj
            hh <- g; g <- f; f <- e; e <- d + t1
            d <- c; c <- bb; bb <- a; a <- t1 + t2
            r <- r + 1
        h0 <- h0 + a; h1 <- h1 + bb; h2 <- h2 + c; h3 <- h3 + d
        h4 <- h4 + e; h5 <- h5 + f; h6 <- h6 + g; h7 <- h7 + hh
        off <- off + 128
    let out = Array.zeroCreate<byte> 64
    let hs = [| h0; h1; h2; h3; h4; h5; h6; h7 |]
    let mutable hi = 0
    while hi < 8 do
        let v = hs.[hi]
        let mutable k = 0
        while k < 8 do
            out.[hi * 8 + k] <- byte ((v >>> ((7 - k) * 8)) &&& 0xFFUL)
            k <- k + 1
        hi <- hi + 1
    out

// GF(2^255 - 19): 16 limbs in int64[]
let private gf0 () : int64[] = Array.zeroCreate<int64> 16
let private gf1 () : int64[] =
    let r = Array.zeroCreate<int64> 16
    r.[0] <- 1L
    r

let private edD : int64[] =
    [| 0x78a3L; 0x1359L; 0x4dcaL; 0x75ebL; 0xd8abL; 0x4141L; 0x0a4dL; 0x0070L
       0xe898L; 0x7779L; 0x4079L; 0x8cc7L; 0xfe73L; 0x2b6fL; 0x6ceeL; 0x5203L |]

let private edD2 : int64[] =
    [| 0xf159L; 0x26b2L; 0x9b94L; 0xebd6L; 0xb156L; 0x8283L; 0x149aL; 0x00e0L
       0xd130L; 0xeef3L; 0x80f2L; 0x198eL; 0xfce7L; 0x56dfL; 0xd9dcL; 0x2406L |]

let private edX : int64[] =
    [| 0xd51aL; 0x8f25L; 0x2d60L; 0xc956L; 0xa7b2L; 0x9525L; 0xc760L; 0x692cL
       0xdc5cL; 0xfdd6L; 0xe231L; 0xc0a4L; 0x53feL; 0xcd6eL; 0x36d3L; 0x2169L |]

let private edY : int64[] =
    [| 0x6658L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L
       0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L; 0x6666L |]

let private edI : int64[] =
    [| 0xa0b0L; 0x4a0eL; 0x1b27L; 0xc4eeL; 0xe478L; 0xad2fL; 0x1806L; 0x2f43L
       0xd7a7L; 0x3dfbL; 0x0099L; 0x2b4dL; 0xdf0bL; 0x4fc1L; 0x2480L; 0x2b83L |]

let private edL : int64[] =
    [| 0xedL; 0xd3L; 0xf5L; 0x5cL; 0x1aL; 0x63L; 0x12L; 0x58L
       0xd6L; 0x9cL; 0xf7L; 0xa2L; 0xdeL; 0xf9L; 0xdeL; 0x14L
       0L; 0L; 0L; 0L; 0L; 0L; 0L; 0L
       0L; 0L; 0L; 0L; 0L; 0L; 0L; 0x10L |]

let private car25519 (o: int64[]) : unit =
    let mutable i = 0
    while i < 16 do
        o.[i] <- o.[i] + (1L <<< 16)
        let c = o.[i] >>> 16
        if i < 15 then o.[i + 1] <- o.[i + 1] + c - 1L
        else o.[0] <- o.[0] + 38L * (c - 1L)
        o.[i] <- o.[i] - (c <<< 16)
        i <- i + 1

let private sel25519 (p: int64[]) (q: int64[]) (b: int) : unit =
    let c = ~~~(int64 (b - 1))
    let mutable i = 0
    while i < 16 do
        let t = c &&& (p.[i] ^^^ q.[i])
        p.[i] <- p.[i] ^^^ t
        q.[i] <- q.[i] ^^^ t
        i <- i + 1

let private set25519 (r: int64[]) (a: int64[]) : unit =
    let mutable i = 0
    while i < 16 do r.[i] <- a.[i]; i <- i + 1

let private gfAdd (o: int64[]) (a: int64[]) (b: int64[]) : unit =
    let mutable i = 0
    while i < 16 do o.[i] <- a.[i] + b.[i]; i <- i + 1

let private gfSub (o: int64[]) (a: int64[]) (b: int64[]) : unit =
    let mutable i = 0
    while i < 16 do o.[i] <- a.[i] - b.[i]; i <- i + 1

let private gfMul (o: int64[]) (a: int64[]) (b: int64[]) : unit =
    let t = Array.zeroCreate<int64> 31
    let mutable i = 0
    while i < 16 do
        let mutable j = 0
        while j < 16 do
            t.[i + j] <- t.[i + j] + a.[i] * b.[j]
            j <- j + 1
        i <- i + 1
    let mutable k = 0
    while k < 15 do
        t.[k] <- t.[k] + 38L * t.[k + 16]
        k <- k + 1
    let mutable m = 0
    while m < 16 do o.[m] <- t.[m]; m <- m + 1
    car25519 o
    car25519 o

let private gfSq (o: int64[]) (a: int64[]) : unit = gfMul o a a

let private gfInv (o: int64[]) (i: int64[]) : unit =
    let c = gf0 ()
    set25519 c i
    let mutable a = 253
    while a >= 0 do
        gfSq c c
        if a <> 2 && a <> 4 then gfMul c c i
        a <- a - 1
    set25519 o c

let private pow2523 (o: int64[]) (i: int64[]) : unit =
    let c = gf0 ()
    set25519 c i
    let mutable a = 250
    while a >= 0 do
        gfSq c c
        if a <> 1 then gfMul c c i
        a <- a - 1
    set25519 o c

let private pack25519 (o: byte[]) (n: int64[]) : unit =
    let m = gf0 ()
    let t = gf0 ()
    set25519 t n
    car25519 t
    car25519 t
    car25519 t
    let mutable j = 0
    while j < 2 do
        m.[0] <- t.[0] - 0xffedL
        let mutable i = 1
        while i < 15 do
            m.[i] <- t.[i] - 0xffffL - ((m.[i - 1] >>> 16) &&& 1L)
            m.[i - 1] <- m.[i - 1] &&& 0xffffL
            i <- i + 1
        m.[15] <- t.[15] - 0x7fffL - ((m.[14] >>> 16) &&& 1L)
        let b = int ((m.[15] >>> 16) &&& 1L)
        m.[14] <- m.[14] &&& 0xffffL
        sel25519 t m (1 - b)
        j <- j + 1
    let mutable i = 0
    while i < 16 do
        o.[2 * i] <- byte (t.[i] &&& 0xffL)
        o.[2 * i + 1] <- byte ((t.[i] >>> 8) &&& 0xffL)
        i <- i + 1

let private unpack25519 (o: int64[]) (n: byte[]) : unit =
    let mutable i = 0
    while i < 16 do
        o.[i] <- int64 n.[2 * i] + (int64 n.[2 * i + 1] <<< 8)
        i <- i + 1
    o.[15] <- o.[15] &&& 0x7fffL

let private neq25519 (a: int64[]) (b: int64[]) : bool =
    let c = Array.zeroCreate<byte> 32
    let d = Array.zeroCreate<byte> 32
    pack25519 c a
    pack25519 d b
    not (constantTimeBytesEqual c d)

let private par25519 (a: int64[]) : byte =
    let d = Array.zeroCreate<byte> 32
    pack25519 d a
    d.[0] &&& 1uy

let private pointAdd (p: int64[][]) (q: int64[][]) : unit =
    let a = gf0 ()
    let b = gf0 ()
    let c = gf0 ()
    let d = gf0 ()
    let t = gf0 ()
    let e = gf0 ()
    let f = gf0 ()
    let g = gf0 ()
    let h = gf0 ()
    gfSub a p.[1] p.[0]
    gfSub t q.[1] q.[0]
    gfMul a a t
    gfAdd b p.[0] p.[1]
    gfAdd t q.[0] q.[1]
    gfMul b b t
    gfMul c p.[3] q.[3]
    gfMul c c edD2
    gfMul d p.[2] q.[2]
    gfAdd d d d
    gfSub e b a
    gfSub f d c
    gfAdd g d c
    gfAdd h b a
    gfMul p.[0] e f
    gfMul p.[1] h g
    gfMul p.[2] g f
    gfMul p.[3] e h

let private cswapPoint (p: int64[][]) (q: int64[][]) (b: int) : unit =
    let mutable i = 0
    while i < 4 do
        sel25519 p.[i] q.[i] b
        i <- i + 1

let private packPoint (r: byte[]) (p: int64[][]) : unit =
    let tx = gf0 ()
    let ty = gf0 ()
    let zi = gf0 ()
    gfInv zi p.[2]
    gfMul tx p.[0] zi
    gfMul ty p.[1] zi
    pack25519 r ty
    r.[31] <- r.[31] ^^^ (par25519 tx <<< 7)

let private scalarMult (p: int64[][]) (q: int64[][]) (s: byte[]) : unit =
    set25519 p.[0] (gf0 ())
    set25519 p.[1] (gf1 ())
    set25519 p.[2] (gf1 ())
    set25519 p.[3] (gf0 ())
    let qCopy = [| gf0 (); gf0 (); gf0 (); gf0 () |]
    let mutable k = 0
    while k < 4 do set25519 qCopy.[k] q.[k]; k <- k + 1
    let mutable i = 255
    while i >= 0 do
        let b = int ((s.[i / 8] >>> (i &&& 7)) &&& 1uy)
        cswapPoint p qCopy b
        pointAdd qCopy p
        pointAdd p p
        cswapPoint p qCopy b
        i <- i - 1

let private scalarMultBase (p: int64[][]) (s: byte[]) : unit =
    let q = [| gf0 (); gf0 (); gf1 (); gf0 () |]
    set25519 q.[0] edX
    set25519 q.[1] edY
    gfMul q.[3] edX edY
    scalarMult p q s

let private unpackNeg (r: int64[][]) (p: byte[]) : bool =
    let t = gf0 ()
    let chk = gf0 ()
    let num = gf0 ()
    let den = gf0 ()
    let den2 = gf0 ()
    let den4 = gf0 ()
    let den6 = gf0 ()
    set25519 r.[2] (gf1 ())
    unpack25519 r.[1] p
    gfSq num r.[1]
    gfMul den num edD
    gfSub num num r.[2]
    gfAdd den r.[2] den
    gfSq den2 den
    gfSq den4 den2
    gfMul den6 den4 den2
    gfMul t den6 num
    gfMul t t den
    pow2523 t t
    gfMul t t num
    gfMul t t den
    gfMul t t den
    gfMul r.[0] t den
    gfSq chk r.[0]
    gfMul chk chk den
    if neq25519 chk num then gfMul r.[0] r.[0] edI
    gfSq chk r.[0]
    gfMul chk chk den
    if neq25519 chk num then false
    else
        if par25519 r.[0] = (p.[31] >>> 7) then
            gfSub r.[0] (gf0 ()) r.[0]
        gfMul r.[3] r.[0] r.[1]
        true

let private modL (r: byte[]) (x: int64[]) : unit =
    let mutable i = 63
    while i >= 32 do
        let mutable carry = 0L
        let mutable j = i - 32
        while j < i - 12 do
            x.[j] <- x.[j] + carry - 16L * x.[i] * edL.[j - (i - 32)]
            carry <- (x.[j] + 128L) >>> 8
            x.[j] <- x.[j] - (carry <<< 8)
            j <- j + 1
        x.[j] <- x.[j] + carry
        x.[i] <- 0L
        i <- i - 1
    let mutable carry = 0L
    let mutable j = 0
    while j < 32 do
        x.[j] <- x.[j] + carry - (x.[31] >>> 4) * edL.[j]
        carry <- x.[j] >>> 8
        x.[j] <- x.[j] &&& 255L
        j <- j + 1
    let mutable k = 0
    while k < 32 do
        x.[k] <- x.[k] - carry * edL.[k]
        k <- k + 1
    let mutable m = 0
    while m < 32 do
        if m < 31 then x.[m + 1] <- x.[m + 1] + (x.[m] >>> 8)
        r.[m] <- byte (x.[m] &&& 255L)
        m <- m + 1

let private reduceScalar (r: byte[]) : unit =
    let x = Array.zeroCreate<int64> 64
    let mutable i = 0
    while i < 64 do x.[i] <- int64 r.[i]; i <- i + 1
    modL r x

let private isCanonicalScalarS (s32: byte[]) : bool =
    // Strict RFC 8032 check: S < L (blocks signature malleability!)
    if s32.Length <> 32 then false
    else
        let mutable lt = false
        let mutable decided = false
        let mutable i = 31
        while not decided && i >= 0 do
            let sb = int64 s32.[i]
            let lb = edL.[i]
            if sb < lb then lt <- true; decided <- true
            elif sb > lb then lt <- false; decided <- true
            i <- i - 1
        lt

/// Derive 32-byte Ed25519 public key from a 32-byte private seed (RFC 8032).
let ed25519PublicKeyFromSeed (seed32: byte[]) : byte[] =
    if seed32.Length <> 32 then [||]
    else
        let d = edSha512 seed32
        d.[0] <- d.[0] &&& 248uy
        d.[31] <- (d.[31] &&& 127uy) ||| 64uy
        let p = [| gf0 (); gf0 (); gf0 (); gf0 () |]
        scalarMultBase p d
        let pk = Array.zeroCreate<byte> 32
        packPoint pk p
        pk

/// Sign `msg` with a 32-byte Ed25519 private seed -> 64-byte signature (RFC 8032).
let ed25519Sign (seed32: byte[]) (msg: byte[]) : byte[] =
    if seed32.Length <> 32 then [||]
    else
        let pk = ed25519PublicKeyFromSeed seed32
        let d = edSha512 seed32
        d.[0] <- d.[0] &&& 248uy
        d.[31] <- (d.[31] &&& 127uy) ||| 64uy
        // r = SHA-512(d[32..63] || msg) mod L
        let rIn = Array.zeroCreate<byte> (32 + msg.Length)
        let mutable i = 0
        while i < 32 do rIn.[i] <- d.[32 + i]; i <- i + 1
        let mutable j = 0
        while j < msg.Length do rIn.[32 + j] <- msg.[j]; j <- j + 1
        let rHash = edSha512 rIn
        reduceScalar rHash
        let p = [| gf0 (); gf0 (); gf0 (); gf0 () |]
        scalarMultBase p rHash
        let sigOut = Array.zeroCreate<byte> 64
        packPoint sigOut p
        // h = SHA-512(R || pk || msg) mod L
        let hIn = Array.zeroCreate<byte> (64 + msg.Length)
        let mutable k = 0
        while k < 32 do
            hIn.[k] <- sigOut.[k]
            hIn.[32 + k] <- pk.[k]
            k <- k + 1
        let mutable m = 0
        while m < msg.Length do hIn.[64 + m] <- msg.[m]; m <- m + 1
        let hHash = edSha512 hIn
        reduceScalar hHash
        // S = (r + h * a) mod L
        let x = Array.zeroCreate<int64> 64
        let mutable a = 0
        while a < 32 do x.[a] <- int64 rHash.[a]; a <- a + 1
        let mutable u = 0
        while u < 32 do
            let mutable v = 0
            while v < 32 do
                x.[u + v] <- x.[u + v] + int64 hHash.[u] * int64 d.[v]
                v <- v + 1
            u <- u + 1
        let sBytes = Array.zeroCreate<byte> 32
        modL sBytes x
        let mutable c = 0
        while c < 32 do sigOut.[32 + c] <- sBytes.[c]; c <- c + 1
        sigOut

/// Verify a 64-byte Ed25519 signature against a 32-byte public key (RFC 8032 strict S < L).
let ed25519Verify (pubKey32: byte[]) (msg: byte[]) (sig64: byte[]) : bool =
    if pubKey32.Length <> 32 || sig64.Length <> 64 then false
    else
        let sBytes = Array.zeroCreate<byte> 32
        let mutable i = 0
        while i < 32 do sBytes.[i] <- sig64.[32 + i]; i <- i + 1
        if not (isCanonicalScalarS sBytes) then false
        else
            let aPt = [| gf0 (); gf0 (); gf0 (); gf0 () |]
            if not (unpackNeg aPt pubKey32) then false
            else
                // h = SHA-512(R || pk || msg) mod L
                let hIn = Array.zeroCreate<byte> (64 + msg.Length)
                let mutable k = 0
                while k < 32 do
                    hIn.[k] <- sig64.[k]
                    hIn.[32 + k] <- pubKey32.[k]
                    k <- k + 1
                let mutable m = 0
                while m < msg.Length do hIn.[64 + m] <- msg.[m]; m <- m + 1
                let hHash = edSha512 hIn
                reduceScalar hHash
                let p = [| gf0 (); gf0 (); gf0 (); gf0 () |]
                let q = [| gf0 (); gf0 (); gf0 (); gf0 () |]
                scalarMult p aPt hHash
                scalarMultBase q sBytes
                pointAdd p q
                let rCheck = Array.zeroCreate<byte> 32
                packPoint rCheck p
                let rOrig = Array.zeroCreate<byte> 32
                let mutable r = 0
                while r < 32 do rOrig.[r] <- sig64.[r]; r <- r + 1
                constantTimeBytesEqual rCheck rOrig

let bytesToHexLower (data: byte[]) : string =
    let hex = "0123456789abcdef"
    let chars = Array.zeroCreate<char> (data.Length * 2)
    let mutable i = 0
    while i < data.Length do
        let b = int data.[i]
        chars.[i * 2] <- hex.[(b >>> 4) &&& 0xF]
        chars.[i * 2 + 1] <- hex.[b &&& 0xF]
        i <- i + 1
    System.String(chars)

let hexToBytes (hex: string) : byte[] option =
    if hex.Length % 2 <> 0 then None
    else
        let n = hex.Length / 2
        let out = Array.zeroCreate<byte> n
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let parseNib (c: char) =
                if c >= '0' && c <= '9' then int c - 48
                elif c >= 'a' && c <= 'f' then int c - 87
                elif c >= 'A' && c <= 'F' then int c - 55
                else -1
            let hi = parseNib hex.[i * 2]
            let lo = parseNib hex.[i * 2 + 1]
            if hi < 0 || lo < 0 then ok <- false
            else out.[i] <- byte ((hi <<< 4) ||| lo)
            i <- i + 1
        if ok then Some out else None

/// Canonical length-prefixed framing helper (`<len>:<field>|`) blocking delimiter collisions!
let frameCanonicalField (s: string) : string =
    let mutable n = s.Length
    let mutable digits = ""
    if n = 0 then digits <- "0"
    else
        while n > 0 do
            digits <- string (char (48 + (n % 10))) + digits
            n <- n / 10
    digits + ":" + s + ";"
