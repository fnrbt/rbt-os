module LinuxCompartments

// ============================================================================
// LinuxRun/1: System Linux & Compartments Orchestrator
//
// Manages three Linux execution modes without Qubes-style TemplateVMs or
// bind-dirs:
//   - SystemLinux:   tightly maintained immutable system service (Podman + Flatpak
//                 only; rejects arbitrary shell / package mutations). Also acts
//                 as the isolated Nix closure fetcher/builder container.
//   - Persistent: dedicated Linux VM + persistent disk + enforced server-side
//                 title-bar marking (ForceSsd = true) + optional read-only
//                 /nix/store ClosureRoMount (Packages/1).
//   - Ephemeral:  dedicated Linux VM + volatile HvCow overlay auto-wiped on stop
//                 + enforced disposable title-bar marking (ForceSsd = true) +
//                 optional read-only /nix/store ClosureRoMount.
//
// Heap rule: ZERO module-level mutables and ZERO module-level reference arrays.
// All runtime state lives inside an explicit Store value created by createStore.
// Standalone under #if HOST_TEST (zero external OS dependencies).
// ============================================================================

type LrResult<'T> =
    | Ok of 'T
    | Err of string

type RuntimeMode =
    | SystemLinux
    | Persistent
    | Ephemeral

type CompartmentState =
    | Stopped
    | Starting
    | Running
    | Stopping
    | RolledBack
    | Faulted

type CacheStatus =
    | Cached
    | PendingPodmanFetch
    | Fetching

type Marking =
    { Label: string
      AccentRgb: uint32
      ForceSsd: bool }

type NetPolicy =
    | Off
    | Allowlist of string[]
    | Full

type VfsGrantEntry =
    { Tag: string
      Path: string
      ReadOnly: bool }

type ToolchainSpec =
    { Id: string
      DisplayName: string
      Version: string
      Category: string
      Description: string
      ClosureHash: string
      StorePaths: string[]
      ApproxSizeMb: int
      CacheStatus: CacheStatus }

type FlatpakProfile =
    { ProfileId: string
      DisplayName: string
      VfsGrants: VfsGrantEntry[]
      LaunchCount: int
      LastLaunchedSeq: int }

type FlatpakApp =
    { AppId: string
      DisplayName: string
      Category: string
      Runtime: string
      Profiles: FlatpakProfile[] }

type CatalogEntry =
    { AppId: string
      Name: string
      Origin: string
      Category: string
      Summary: string
      Version: string
      SizeMb: int
      Capabilities: string[]
      DefaultInstalled: bool }

type CompartmentSpec =
    { Id: string
      Name: string
      Mode: RuntimeMode
      State: CompartmentState
      Marking: Marking
      NetPolicy: NetPolicy
      ShareNix: bool
      Toolchains: string[]
      ClosureAllowlist: string[]
      DiskRef: string
      OverlayGen: int
      WipeCount: int
      VfsGrants: VfsGrantEntry[]
      Audio: bool
      Clipboard: bool
      // Names this machine with these grants. Taken from Store.Seq, so it is
      // positive and never reused. Start and stop alone do not change it.
      Generation: int
      CreatedAtSeq: int
      LastEvent: string }

type Store =
    { mutable Compartments: CompartmentSpec[]
      mutable Toolchains: ToolchainSpec[]
      mutable Flatpaks: FlatpakApp[]
      // False until System Linux has reported what is really installed.
      mutable FlatpaksLive: bool
      mutable Catalog: CatalogEntry[]
      mutable InstalledNative: string[]
      mutable Seq: int }

// ============================================================================
// Constants & Limits (scalar literals only)
// ============================================================================

[<Literal>]
let SystemLinuxId = "system-linux"

[<Literal>]
let SystemLinuxName = "system-linux"

[<Literal>]
let private MaxNameLen = 48

[<Literal>]
let private MaxLabelLen = 32

[<Literal>]
let private MaxPathLen = 256

[<Literal>]
let private MaxAppIdLen = 128

[<Literal>]
let private MaxToolchainIdLen = 32

[<Literal>]
let private MaxProfileIdLen = 32

[<Literal>]
let private MaxHostLen = 128

[<Literal>]
let private MaxCompartments = 64

[<Literal>]
let private MaxVfsGrantsPerComp = 16

[<Literal>]
let private MaxNetAllowlist = 32

[<Literal>]
let private MaxProfilesPerApp = 16

[<Literal>]
let private MaxRpcTextBytes = 4096

[<Literal>]
let private NixStorePrefix = "/nix/store/"

[<Literal>]
let DefaultSystemLinuxAccent = 0x2F4858u

[<Literal>]
let DefaultPersistentAccent = 0x2563EBu

[<Literal>]
let DefaultEphemeralAccent = 0xD97706u

// ============================================================================
// Pure String & Character Helpers (no System.Text / sprintf / regex)
// ============================================================================

let private isAsciiAlpha (c: int) : bool =
    (c >= 65 && c <= 90) || (c >= 97 && c <= 122)

let private isAsciiLower (c: int) : bool =
    c >= 97 && c <= 122

let private isAsciiDigit (c: int) : bool =
    c >= 48 && c <= 57

let private isAsciiAlnum (c: int) : bool =
    isAsciiAlpha c || isAsciiDigit c

let private isAsciiWs (c: char) : bool =
    c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private isShellMeta (c: int) : bool =
    // ; | & $ ` < > ( ) { } \ " ' * ? ~ ! # [ ]
    c = 59 || c = 124 || c = 38 || c = 36 || c = 96
    || c = 60 || c = 62 || c = 40 || c = 41
    || c = 123 || c = 125 || c = 92
    || c = 34 || c = 39 || c = 42 || c = 63 || c = 126
    || c = 33 || c = 35 || c = 91 || c = 93

let private hasControlOrDel (s: string) : bool =
    let n = s.Length
    let mutable bad = false
    let mutable i = 0
    while not bad && i < n do
        let c = int s.[i]
        if c < 32 || c >= 127 then bad <- true
        i <- i + 1
    bad

let private trimSpaces (s: string) : string =
    let n = s.Length
    let mutable a = 0
    while a < n && s.[a] = ' ' do a <- a + 1
    let mutable b = n
    while b > a && s.[b - 1] = ' ' do b <- b - 1
    if a = 0 && b = n then s
    elif b <= a then ""
    else s.Substring(a, b - a)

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

let private startsWith (s: string) (prefix: string) : bool =
    let pn = prefix.Length
    if s.Length < pn then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < pn do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private toLowerAscii (s: string) : string =
    let n = s.Length
    if n = 0 then ""
    else
        let chars = Array.zeroCreate<char> n
        for i = 0 to n - 1 do
            let c = int s.[i]
            chars.[i] <- if c >= 65 && c <= 90 then char (c + 32) else s.[i]
        System.String(chars)

let private containsSubstr (s: string) (sub: string) : bool =
    let sn = s.Length
    let subn = sub.Length
    if subn = 0 then true
    elif subn > sn then false
    else
        let mutable found = false
        let mutable i = 0
        while not found && i <= sn - subn do
            let mutable eq = true
            let mutable j = 0
            while eq && j < subn do
                if s.[i + j] <> sub.[j] then eq <- false
                j <- j + 1
            if eq then found <- true
            i <- i + 1
        found

let private splitOnChar (s: string) (sep: char) : string[] =
    let n = s.Length
    let mutable count = 1
    let mutable i = 0
    while i < n do
        if s.[i] = sep then count <- count + 1
        i <- i + 1
    let out = Array.create count ""
    let mutable idx = 0
    let mutable start = 0
    let mutable pos = 0
    while pos <= n do
        if pos = n || s.[pos] = sep then
            let len = pos - start
            out.[idx] <- if len > 0 then s.Substring(start, len) else ""
            idx <- idx + 1
            start <- pos + 1
        pos <- pos + 1
    out

let private joinWith (sep: string) (items: string[]) : string =
    if items.Length = 0 then ""
    else
        let mutable acc = items.[0]
        for i = 1 to items.Length - 1 do
            acc <- acc + sep + items.[i]
        acc

let private stringArrayContains (arr: string[]) (target: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < arr.Length do
        if arr.[i] = target then found <- true
        i <- i + 1
    found

let private sortAndDedupStrings (items: string[]) : string[] =
    if items.Length = 0 then [||]
    else
        let copy = Array.create items.Length ""
        for i = 0 to items.Length - 1 do
            copy.[i] <- items.[i]
        // Insertion sort (small curated lists; zero external sorter dependency)
        for i = 1 to copy.Length - 1 do
            let key = copy.[i]
            let mutable j = i - 1
            while j >= 0 && compareAscii copy.[j] key > 0 do
                copy.[j + 1] <- copy.[j]
                j <- j - 1
            copy.[j + 1] <- key
        let buf = Array.create copy.Length ""
        let mutable count = 0
        for i = 0 to copy.Length - 1 do
            if count = 0 || copy.[i] <> buf.[count - 1] then
                buf.[count] <- copy.[i]
                count <- count + 1
        if count = buf.Length then buf
        else Array.sub buf 0 count

let private intToDecimal (v: int) : string =
    if v = 0 then "0"
    else
        let neg = v < 0
        let mutable n = if neg then -(int64 v) else int64 v
        let digits = Array.zeroCreate<char> 24
        let mutable count = 0
        while n > 0L do
            let d = int (n % 10L)
            digits.[count] <- char (48 + d)
            count <- count + 1
            n <- n / 10L
        let mutable out = if neg then "-" else ""
        let mutable i = count - 1
        while i >= 0 do
            out <- out + string digits.[i]
            i <- i - 1
        out

let private hexDigitLower (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let uint32ToHex6 (v: uint32) : string =
    let masked = v &&& 0xFFFFFFu
    let mutable out = "0x"
    let mutable shift = 20
    while shift >= 0 do
        let nib = int ((masked >>> shift) &&& 0xFu)
        out <- out + string (hexDigitLower nib)
        shift <- shift - 4
    out

let private hexVal (c: int) : int =
    if c >= 48 && c <= 57 then c - 48
    elif c >= 65 && c <= 70 then c - 55
    elif c >= 97 && c <= 102 then c - 87
    else -1

let private parseHexRgb (s: string) : LrResult<uint32> =
    let t = trimSpaces s
    let raw =
        if startsWith t "0x" || startsWith t "0X" then t.Substring(2, t.Length - 2)
        elif startsWith t "#" then t.Substring(1, t.Length - 1)
        else t
    if raw.Length <> 6 then Err "invalid accent rgb"
    else
        let mutable ok = true
        let mutable v = 0u
        let mutable i = 0
        while ok && i < 6 do
            let hv = hexVal (int raw.[i])
            if hv < 0 then ok <- false
            else v <- (v <<< 4) ||| uint32 hv
            i <- i + 1
        if ok then Ok (v &&& 0xFFFFFFu) else Err "invalid accent rgb"

let private parseBoolStrict (s: string) : LrResult<bool> =
    let t = trimSpaces s
    if t = "true" || t = "1" then Ok true
    elif t = "false" || t = "0" then Ok false
    else Err "invalid boolean"

let private clampRpcText (s: string) : string =
    if s.Length <= MaxRpcTextBytes then s
    else s.Substring(0, MaxRpcTextBytes)

// ============================================================================
// Pure-F# FIPS 180-4 SHA-256 (content-addressed Nix closure hashes)
// Zero module-level reference arrays (K table constructed locally).
// ============================================================================

let private rotr32 (x: uint32) (n: int) : uint32 =
    (x >>> n) ||| (x <<< (32 - n))

let private makeSha256K () : uint32[] =
    [| 0x428a2f98u; 0x71374491u; 0xb5c0fbcfu; 0xe9b5dba5u; 0x3956c25bu; 0x59f111f1u; 0x923f82a4u; 0xab1c5ed5u
       0xd807aa98u; 0x12835b01u; 0x243185beu; 0x550c7dc3u; 0x72be5d74u; 0x80deb1feu; 0x9bdc06a7u; 0xc19bf174u
       0xe49b69c1u; 0xefbe4786u; 0x0fc19dc6u; 0x240ca1ccu; 0x2de92c6fu; 0x4a7484aau; 0x5cb0a9dcu; 0x76f988dau
       0x983e5152u; 0xa831c66du; 0xb00327c8u; 0xbf597fc7u; 0xc6e00bf3u; 0xd5a79147u; 0x06ca6351u; 0x14292967u
       0x27b70a85u; 0x2e1b2138u; 0x4d2c6dfcu; 0x53380d13u; 0x650a7354u; 0x766a0abbu; 0x81c2c92eu; 0x92722c85u
       0xa2bfe8a1u; 0xa81a664bu; 0xc24b8b70u; 0xc76c51a3u; 0xd192e819u; 0xd6990624u; 0xf40e3585u; 0x106aa070u
       0x19a4c116u; 0x1e376c08u; 0x2748774cu; 0x34b0bcb5u; 0x391c0cb3u; 0x4ed8aa4au; 0x5b9cca4fu; 0x682e6ff3u
       0x748f82eeu; 0x78a5636fu; 0x84c87814u; 0x8cc70208u; 0x90befffau; 0xa4506cebu; 0xbef9a3f7u; 0xc67178f2u |]

let private sha256AsciiHex (s: string) : string =
    let k = makeSha256K ()
    let msgLen = s.Length
    let bitLen = uint64 msgLen * 8UL
    let padBase = msgLen + 1 + 8
    let rem64 = padBase % 64
    let paddedLen = if rem64 = 0 then padBase else padBase + (64 - rem64)
    let buf = Array.zeroCreate<byte> paddedLen
    for i = 0 to msgLen - 1 do
        buf.[i] <- byte (int s.[i] &&& 0xFF)
    buf.[msgLen] <- 0x80uy
    for i = 0 to 7 do
        buf.[paddedLen - 1 - i] <- byte ((bitLen >>> (i * 8)) &&& 0xFFUL)

    let mutable h0 = 0x6a09e667u
    let mutable h1 = 0xbb67ae85u
    let mutable h2 = 0x3c6ef372u
    let mutable h3 = 0xa54ff53au
    let mutable h4 = 0x510e527fu
    let mutable h5 = 0x9b05688cu
    let mutable h6 = 0x1f83d9abu
    let mutable h7 = 0x5be0cd19u
    let w = Array.zeroCreate<uint32> 64

    let mutable off = 0
    while off < paddedLen do
        for i = 0 to 15 do
            let j = off + i * 4
            w.[i] <-
                (uint32 buf.[j] <<< 24)
                ||| (uint32 buf.[j + 1] <<< 16)
                ||| (uint32 buf.[j + 2] <<< 8)
                ||| uint32 buf.[j + 3]
        for i = 16 to 63 do
            let wm15 = w.[i - 15]
            let s0 = (rotr32 wm15 7) ^^^ (rotr32 wm15 18) ^^^ (wm15 >>> 3)
            let wm2 = w.[i - 2]
            let s1 = (rotr32 wm2 17) ^^^ (rotr32 wm2 19) ^^^ (wm2 >>> 10)
            w.[i] <- w.[i - 16] + s0 + w.[i - 7] + s1

        let mutable a = h0
        let mutable b = h1
        let mutable c = h2
        let mutable d = h3
        let mutable e = h4
        let mutable f = h5
        let mutable g = h6
        let mutable h = h7
        for r = 0 to 63 do
            let bigS1 = (rotr32 e 6) ^^^ (rotr32 e 11) ^^^ (rotr32 e 25)
            let ch = (e &&& f) ^^^ ((~~~e) &&& g)
            let temp1 = h + bigS1 + ch + k.[r] + w.[r]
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
        h0 <- h0 + a
        h1 <- h1 + b
        h2 <- h2 + c
        h3 <- h3 + d
        h4 <- h4 + e
        h5 <- h5 + f
        h6 <- h6 + g
        h7 <- h7 + h
        off <- off + 64

    let words = [| h0; h1; h2; h3; h4; h5; h6; h7 |]
    let mutable out = ""
    for wi = 0 to 7 do
        let v = words.[wi]
        let mutable sh = 28
        while sh >= 0 do
            out <- out + string (hexDigitLower (int ((v >>> sh) &&& 0xFu)))
            sh <- sh - 4
    out

let private computeClosureHash (id: string) (version: string) (storePaths: string[]) : string =
    let sorted = sortAndDedupStrings storePaths
    let canonical = "nix-closure-v1\n" + id + "\n" + version + "\n" + joinWith "\n" sorted
    sha256AsciiHex canonical

// ============================================================================
// Strict Input Validation
// ============================================================================

let isValidName (name: string) : bool =
    let n = name.Length
    if n = 0 || n > MaxNameLen then false
    elif hasControlOrDel name then false
    elif not (isAsciiAlnum (int name.[0])) then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int name.[i]
            let isPunct = c = 45 || c = 95 // '-' or '_'
            if not (isAsciiAlnum c || isPunct) then ok <- false
            i <- i + 1
        ok

let isValidProfileId (profileId: string) : bool =
    let n = profileId.Length
    if n = 0 || n > MaxProfileIdLen then false
    else isValidName profileId

let isValidToolchainId (id: string) : bool =
    let n = id.Length
    if n = 0 || n > MaxToolchainIdLen then false
    elif hasControlOrDel id then false
    elif not (isAsciiLower (int id.[0])) then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int id.[i]
            if not (isAsciiLower c || isAsciiDigit c || c = 45) then ok <- false
            i <- i + 1
        ok

let isValidLabel (label: string) : bool =
    let n = label.Length
    if n = 0 || n > MaxLabelLen then false
    elif hasControlOrDel label then false
    elif label.[0] = '-' || label.[0] = ' ' || label.[n - 1] = ' ' then false
    elif containsSubstr label ".." then false
    else
        let mutable ok = true
        let mutable hasNonSpace = false
        let mutable i = 0
        while ok && i < n do
            let c = int label.[i]
            if isShellMeta c then ok <- false
            if c <> 32 then hasNonSpace <- true
            i <- i + 1
        ok && hasNonSpace

// Strict reverse-DNS Flatpak App ID:
//   ^[a-zA-Z][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+){2,}$
let isValidAppId (appId: string) : bool =
    let n = appId.Length
    if n < 5 || n > MaxAppIdLen then false
    elif hasControlOrDel appId then false
    elif not (isAsciiAlpha (int appId.[0])) then false
    elif appId.[n - 1] = '.' then false
    else
        let parts = splitOnChar appId '.'
        if parts.Length < 3 then false
        else
            let mutable ok = true
            let mutable p = 0
            while ok && p < parts.Length do
                let seg = parts.[p]
                if seg.Length = 0 then ok <- false
                else
                    if p = 0 && not (isAsciiAlpha (int seg.[0])) then ok <- false
                    let mutable i = 0
                    while ok && i < seg.Length do
                        let c = int seg.[i]
                        let isPunct = c = 95 || c = 45 // '_' or '-'
                        if not (isAsciiAlnum c || isPunct) then ok <- false
                        i <- i + 1
                p <- p + 1
            ok

let isValidSearchQuery (query: string) : bool =
    let n = query.Length
    if n = 0 then true
    elif n > 64 then false
    elif hasControlOrDel query then false
    elif not (isAsciiAlnum (int query.[0])) then false
    elif query.[n - 1] = ' ' then false
    elif containsSubstr query ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int query.[i]
            let isAllowed = isAsciiAlnum c || c = 95 || c = 46 || c = 45 || c = 32
            if not isAllowed then ok <- false
            i <- i + 1
        ok

let isValidVfsPath (path: string) : bool =
    let n = path.Length
    if n = 0 || n > MaxPathLen then false
    elif hasControlOrDel path then false
    elif path = "/" || path = "." || path = ".." then false
    elif path.[0] = '-' || path.[0] = ' ' then false
    elif containsSubstr path "//" then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int path.[i]
            if isShellMeta c then ok <- false
            i <- i + 1
        if not ok then false
        else
            let raw = if path.[0] = '/' then path.Substring(1, n - 1) else path
            let stripped =
                if raw.Length > 0 && raw.[raw.Length - 1] = '/' then
                    raw.Substring(0, raw.Length - 1)
                else raw
            if stripped.Length = 0 then false
            else
                let segs = splitOnChar stripped '/'
                let mutable sOk = true
                let mutable si = 0
                while sOk && si < segs.Length do
                    let seg = segs.[si]
                    if seg.Length = 0 || seg = "." || seg = ".." then sOk <- false
                    si <- si + 1
                sOk

let isValidStorePath (path: string) : bool =
    let n = path.Length
    if n <= NixStorePrefix.Length || n > MaxPathLen then false
    elif hasControlOrDel path then false
    elif not (startsWith path NixStorePrefix) then false
    elif containsSubstr path ".." || containsSubstr path "//" then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int path.[i]
            if c = 32 || isShellMeta c then ok <- false
            i <- i + 1
        ok

let isValidHostOrEndpoint (entry: string) : bool =
    let n = entry.Length
    if n = 0 || n > MaxHostLen then false
    elif hasControlOrDel entry then false
    elif entry.[0] = '-' || entry.[0] = '.' || entry.[n - 1] = '.' then false
    elif containsSubstr entry ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int entry.[i]
            let isPunct = c = 45 || c = 46 || c = 58 // '-' '.' ':'
            if not (isAsciiAlnum c || isPunct) then ok <- false
            i <- i + 1
        ok

// ============================================================================
// Formatting Helpers
// ============================================================================

let modeToString (mode: RuntimeMode) : string =
    match mode with
    | SystemLinux -> "system-linux"
    | Persistent -> "persistent"
    | Ephemeral -> "ephemeral"

let stateToString (state: CompartmentState) : string =
    match state with
    | Stopped -> "stopped"
    | Starting -> "starting"
    | Running -> "running"
    | Stopping -> "stopping"
    | RolledBack -> "rolled_back"
    | Faulted -> "faulted"

let cacheStatusToString (st: CacheStatus) : string =
    match st with
    | Cached -> "cached"
    | PendingPodmanFetch -> "pending_podman_fetch"
    | Fetching -> "fetching"

let netPolicyToString (net: NetPolicy) : string =
    match net with
    | Off -> "off"
    | Full -> "full"
    | Allowlist hosts -> "allowlist:" + joinWith "," hosts

let formatVfsGrants (grants: VfsGrantEntry[]) : string =
    if grants.Length = 0 then "-"
    else
        let items = Array.create grants.Length ""
        for i = 0 to grants.Length - 1 do
            let g = grants.[i]
            let ro = if g.ReadOnly then "ro" else "rw"
            items.[i] <- g.Tag + "=" + g.Path + ":" + ro
        joinWith "," items

let formatCompartmentLine (c: CompartmentSpec) : string =
    let tc = if c.Toolchains.Length = 0 then "-" else joinWith "," c.Toolchains
    let nixFlag = if c.ShareNix then "1" else "0"
    let ssdFlag = if c.Marking.ForceSsd then "1" else "0"
    c.Id
    + "\t" + c.Name
    + "\t" + modeToString c.Mode
    + "\t" + stateToString c.State
    + "\t" + c.Marking.Label
    + "\t" + uint32ToHex6 c.Marking.AccentRgb
    + "\t" + ssdFlag
    + "\t" + netPolicyToString c.NetPolicy
    + "\t" + nixFlag
    + "\t" + tc
    + "\t" + intToDecimal c.ClosureAllowlist.Length
    + "\t" + c.DiskRef
    + "\t" + intToDecimal c.OverlayGen
    + "\t" + intToDecimal c.WipeCount
    + "\t" + formatVfsGrants c.VfsGrants
    + "\t" + c.LastEvent

let formatToolchainLine (t: ToolchainSpec) : string =
    t.Id
    + "\t" + t.DisplayName
    + "\t" + t.Version
    + "\t" + t.Category
    + "\t" + cacheStatusToString t.CacheStatus
    + "\t" + intToDecimal t.ApproxSizeMb
    + "\t" + t.ClosureHash
    + "\t" + intToDecimal t.StorePaths.Length

let formatFlatpakLine (app: FlatpakApp) : string =
    let profs = Array.create app.Profiles.Length ""
    for i = 0 to app.Profiles.Length - 1 do
        let p = app.Profiles.[i]
        profs.[i] <-
            p.ProfileId + ":" + intToDecimal p.LaunchCount
            + ":" + intToDecimal p.VfsGrants.Length
    app.AppId
    + "\t" + app.DisplayName
    + "\t" + app.Category
    + "\t" + app.Runtime
    + "\t" + joinWith "," profs

// ============================================================================
// Curated Nix Toolchain Catalog & Closure Allowlist Builder
// ============================================================================

let private makeToolchain
    (id: string)
    (displayName: string)
    (version: string)
    (category: string)
    (description: string)
    (sizeMb: int)
    (status: CacheStatus)
    (storePaths: string[])
    : ToolchainSpec =
    let sorted = sortAndDedupStrings storePaths
    { Id = id
      DisplayName = displayName
      Version = version
      Category = category
      Description = description
      ClosureHash = computeClosureHash id version sorted
      StorePaths = sorted
      ApproxSizeMb = sizeMb
      CacheStatus = status }

let defaultToolchains () : ToolchainSpec[] =
    [| makeToolchain
           "core-cli"
           "Core CLI"
           "24.11"
           "base"
           "POSIX coreutils, git, curl, ripgrep, jq, tmux"
           145
           Cached
           [| "/nix/store/0core0001rbt00000000000000000000-coreutils-9.5"
              "/nix/store/0core0002rbt00000000000000000000-bash-5.2p37"
              "/nix/store/0core0003rbt00000000000000000000-git-2.47.0"
              "/nix/store/0core0004rbt00000000000000000000-curl-8.11.0"
              "/nix/store/0core0005rbt00000000000000000000-ripgrep-14.1.1"
              "/nix/store/0core0006rbt00000000000000000000-jq-1.7.1" |]
       makeToolchain
           "gcc-clang"
           "C/C++ (GCC & Clang)"
           "14.2 / 19.1"
           "compiler"
           "gcc, clang, lld, binutils, cmake, ninja, pkg-config"
           620
           PendingPodmanFetch
           [| "/nix/store/0gcc00001rbt00000000000000000000-gcc-14.2.0"
              "/nix/store/0gcc00002rbt00000000000000000000-clang-19.1.4"
              "/nix/store/0gcc00003rbt00000000000000000000-lld-19.1.4"
              "/nix/store/0gcc00004rbt00000000000000000000-glibc-2.40-66"
              "/nix/store/0gcc00005rbt00000000000000000000-cmake-3.31.1"
              "/nix/store/0gcc00006rbt00000000000000000000-ninja-1.12.1" |]
       makeToolchain
           "rust"
           "Rust"
           "1.83.0"
           "compiler"
           "rustc, cargo, rustfmt, clippy, rust-analyzer"
           480
           PendingPodmanFetch
           [| "/nix/store/0rust0001rbt00000000000000000000-rustc-1.83.0"
              "/nix/store/0rust0002rbt00000000000000000000-cargo-1.83.0"
              "/nix/store/0rust0003rbt00000000000000000000-clippy-1.83.0"
              "/nix/store/0rust0004rbt00000000000000000000-rust-analyzer-2024-12" |]
       makeToolchain
           "python"
           "Python"
           "3.12.8"
           "runtime"
           "CPython 3.12, pip, venv, uv, pytest, ruff"
           290
           PendingPodmanFetch
           [| "/nix/store/0pyth0001rbt00000000000000000000-python3-3.12.8"
              "/nix/store/0pyth0002rbt00000000000000000000-uv-0.5.7"
              "/nix/store/0pyth0003rbt00000000000000000000-pytest-8.3.4"
              "/nix/store/0pyth0004rbt00000000000000000000-ruff-0.8.2" |]
       makeToolchain
           "node"
           "Node.js"
           "22.12.0"
           "runtime"
           "Node 22 LTS, npm, pnpm, typescript"
           240
           PendingPodmanFetch
           [| "/nix/store/0node0001rbt00000000000000000000-nodejs-22.12.0"
              "/nix/store/0node0002rbt00000000000000000000-pnpm-9.15.0"
              "/nix/store/0node0003rbt00000000000000000000-typescript-5.7.2" |]
       makeToolchain
           "go"
           "Go"
           "1.23.4"
           "compiler"
           "go toolchain, gopls, delve"
           265
           PendingPodmanFetch
           [| "/nix/store/0golang01rbt00000000000000000000-go-1.23.4"
              "/nix/store/0golang02rbt00000000000000000000-gopls-0.17.1" |]
       makeToolchain
           "firefox"
           "Firefox"
           "133.0"
           "desktop"
           "Mozilla Firefox Wayland-native browser closure"
           340
           PendingPodmanFetch
           [| "/nix/store/0ffox0001rbt00000000000000000000-firefox-133.0"
              "/nix/store/0ffox0002rbt00000000000000000000-mesa-24.2.8"
              "/nix/store/0ffox0003rbt00000000000000000000-fontconfig-2.15.0" |]
       makeToolchain
           "libreoffice"
           "LibreOffice"
           "24.8.3"
           "desktop"
           "LibreOffice Writer, Calc, Impress Wayland closure"
           710
           PendingPodmanFetch
           [| "/nix/store/0loff0001rbt00000000000000000000-libreoffice-24.8.3"
              "/nix/store/0loff0002rbt00000000000000000000-liberation-fonts-2.1.5"
              "/nix/store/0loff0003rbt00000000000000000000-harfbuzz-10.1.0" |] |]

let private findToolchainIndex (catalog: ToolchainSpec[]) (id: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < catalog.Length do
        if catalog.[i].Id = id then found <- i
        i <- i + 1
    found

let findToolchain (store: Store) (id: string) : ToolchainSpec option =
    let idx = findToolchainIndex store.Toolchains id
    if idx < 0 then None else Some store.Toolchains.[idx]

let buildClosureAllowlistWithCatalog
    (catalog: ToolchainSpec[])
    (shareNix: bool)
    (selected: string[])
    : string[] =
    if not shareNix || selected.Length = 0 then [||]
    else
        let mutable total = 0
        for i = 0 to selected.Length - 1 do
            let idx = findToolchainIndex catalog selected.[i]
            if idx >= 0 then
                total <- total + catalog.[idx].StorePaths.Length
        if total = 0 then [||]
        else
            let buf = Array.create total ""
            let mutable pos = 0
            for i = 0 to selected.Length - 1 do
                let idx = findToolchainIndex catalog selected.[i]
                if idx >= 0 then
                    let paths = catalog.[idx].StorePaths
                    for j = 0 to paths.Length - 1 do
                        let p = paths.[j]
                        if isValidStorePath p then
                            buf.[pos] <- p
                            pos <- pos + 1
            if pos = 0 then [||]
            else sortAndDedupStrings (if pos = buf.Length then buf else Array.sub buf 0 pos)

// Canonical ClosureRoMount allowlist builder for Track 2's virtio-fs backend.
let buildClosureAllowlist (shareNix: bool) (selected: string[]) : string[] =
    buildClosureAllowlistWithCatalog (defaultToolchains ()) shareNix selected

let private validateToolchainSelection (catalog: ToolchainSpec[]) (ids: string[]) : LrResult<string[]> =
    if ids.Length = 0 then Ok [||]
    else
        let mutable err = ""
        let mutable i = 0
        while err = "" && i < ids.Length do
            let id = ids.[i]
            if not (isValidToolchainId id) then
                err <- "invalid toolchain id"
            elif findToolchainIndex catalog id < 0 then
                err <- "unknown toolchain id"
            i <- i + 1
        if err <> "" then Err err
        else Ok (sortAndDedupStrings ids)

// ============================================================================
// Default Flatpak Registry (zero compartment label or fuss)
// ============================================================================

let private makeDefaultProfile () : FlatpakProfile =
    { ProfileId = "default"
      DisplayName = "Default"
      VfsGrants = [||]
      LaunchCount = 0
      LastLaunchedSeq = 0 }

let defaultFlatpaks () : FlatpakApp[] =
    [| { AppId = "org.mozilla.firefox"
         DisplayName = "Firefox"
         Category = "browser"
         Runtime = "org.freedesktop.Platform/x86_64/24.08"
         Profiles = [| makeDefaultProfile () |] }
       { AppId = "org.libreoffice.LibreOffice"
         DisplayName = "LibreOffice"
         Category = "office"
         Runtime = "org.freedesktop.Platform/x86_64/24.08"
         Profiles = [| makeDefaultProfile () |] }
       { AppId = "org.gimp.GIMP"
         DisplayName = "GIMP"
         Category = "graphics"
         Runtime = "org.gnome.Platform/x86_64/47"
         Profiles = [| makeDefaultProfile () |] }
       { AppId = "org.videolan.VLC"
         DisplayName = "VLC"
         Category = "media"
         Runtime = "org.kde.Platform/x86_64/6.7"
         Profiles = [| makeDefaultProfile () |] }
       { AppId = "org.gnome.TextEditor"
         DisplayName = "Text Editor"
         Category = "utility"
         Runtime = "org.gnome.Platform/x86_64/47"
         Profiles = [| makeDefaultProfile () |] } |]

// ============================================================================
// Store Creation & System Linux Guardrails
// ============================================================================

let private nextSeq (store: Store) : int =
    store.Seq <- store.Seq + 1
    store.Seq

let private makeSystemLinuxSpec () : CompartmentSpec =
    { Id = SystemLinuxId
      Name = SystemLinuxName
      Mode = SystemLinux
      State = Running
      Marking =
          { Label = "SYSTEM LINUX"
            AccentRgb = DefaultSystemLinuxAccent
            ForceSsd = true }
      NetPolicy = Off
      ShareNix = false
      Toolchains = [||]
      ClosureAllowlist = [||]
      DiskRef = "system-linux:immutable"
      OverlayGen = 1
      WipeCount = 0
      VfsGrants = [||]
      Audio = false
      Clipboard = false
      Generation = 1
      CreatedAtSeq = 0
      LastEvent = "boot:immutable-podman-flatpak" }

let defaultCatalog () : CatalogEntry[] =
    [| { AppId = "org.gnome.Calculator"
         Name = "GNOME Calculator"
         Origin = "Flathub"
         Category = "Utilities"
         Summary = "Fast desktop calculator with scientific and programmer modes"
         Version = "47.0"
         SizeMb = 14
         Capabilities = [| "Display"; "No Net"; "No Ambient FS" |]
         DefaultInstalled = false }
       { AppId = "org.gimp.GIMP"
         Name = "GIMP"
         Origin = "Flathub"
         Category = "Graphics"
         Summary = "GNU Image Manipulation Program for photo editing and design"
         Version = "2.10.38"
         SizeMb = 285
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         DefaultInstalled = true }
       { AppId = "org.mozilla.firefox"
         Name = "Firefox"
         Origin = "Flathub"
         Category = "Internet"
         Summary = "Fast, privacy-first Wayland web browser by Mozilla"
         Version = "133.0"
         SizeMb = 248
         Capabilities = [| "Display"; "Net"; "Portal:Files" |]
         DefaultInstalled = true }
       { AppId = "org.videolan.VLC"
         Name = "VLC"
         Origin = "Flathub"
         Category = "Media"
         Summary = "Open-source multimedia player for audio and video streams"
         Version = "3.0.21"
         SizeMb = 142
         Capabilities = [| "Display"; "Audio"; "Portal:Files"; "No Net" |]
         DefaultInstalled = true }
       { AppId = "org.libreoffice.LibreOffice"
         Name = "LibreOffice"
         Origin = "Flathub"
         Category = "Office"
         Summary = "Writer, Calc, and Impress productivity suite"
         Version = "24.8.3"
         SizeMb = 612
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         DefaultInstalled = true }
       { AppId = "md.obsidian.Obsidian"
         Name = "Obsidian"
         Origin = "Flathub"
         Category = "Productivity"
         Summary = "Private knowledge base over local Markdown vaults"
         Version = "1.7.7"
         SizeMb = 196
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         DefaultInstalled = false }
       { AppId = "com.visualstudio.code"
         Name = "VS Code"
         Origin = "Flathub"
         Category = "Developer"
         Summary = "Code editor with syntax highlighting and debugging"
         Version = "1.95.3"
         SizeMb = 384
         Capabilities = [| "Display"; "Net"; "Portal:Files" |]
         DefaultInstalled = false }
       { AppId = "org.gnome.TextEditor"
         Name = "Text Editor"
         Origin = "Flathub"
         Category = "Utilities"
         Summary = "Lightweight Wayland text editor for quick notes"
         Version = "47.1"
         SizeMb = 18
         Capabilities = [| "Display"; "Portal:Files"; "No Net" |]
         DefaultInstalled = true }
       { AppId = "rbt.os.Notes"
         Name = "Notes"
         Origin = "Packages/1"
         Category = "Productivity"
         Summary = "Signed .rbo native scratchpad backed by scoped storage"
         Version = "1.0.0"
         SizeMb = 2
         Capabilities = [| "Display"; "Scoped Storage"; "No Net" |]
         DefaultInstalled = true }
       { AppId = "rbt.os.DinahRepl"
         Name = "Dinah REPL"
         Origin = "Packages/1"
         Category = "Developer"
         Summary = "Interactive shape-cached CapRpc shell for OS services"
         Version = "1.0.0"
         SizeMb = 3
         Capabilities = [| "Display"; "CapRpc"; "No Ambient FS" |]
         DefaultInstalled = true }
       { AppId = "rbt.os.Machines"
         Name = "Machines"
         Origin = "Packages/1"
         Category = "System"
         Summary = "Manage virtual machines, their apps, and what they can access"
         Version = "1.0.0"
         SizeMb = 4
         Capabilities = [| "Display"; "Machines/1"; "No Ambient FS" |]
         DefaultInstalled = true } |]

let createStore () : Store =
    { Compartments = [| makeSystemLinuxSpec () |]
      Toolchains = defaultToolchains ()
      Flatpaks = defaultFlatpaks ()
      FlatpaksLive = false
      Catalog = defaultCatalog ()
      InstalledNative = [| "rbt.os.Notes"; "rbt.os.DinahRepl"; "rbt.os.Machines" |]
      Seq = 1 } // System Linux holds generation 1

let enforceMarking (mode: RuntimeMode) (m: Marking) : Marking =
    match mode with
    | SystemLinux -> { Label = m.Label; AccentRgb = m.AccentRgb; ForceSsd = true }
    | Persistent -> { Label = m.Label; AccentRgb = m.AccentRgb; ForceSsd = true }
    | Ephemeral -> { Label = m.Label; AccentRgb = m.AccentRgb; ForceSsd = true }

let isSystemLinuxActionAllowed (action: string) : bool =
    action = "podman_pull"
    || action = "podman_fetch_closure"
    || action = "podman_build"
    || action = "flatpak_run"
    || action = "flatpak_search"
    || action = "flatpak_install"
    || action = "flatpak_uninstall"
    || action = "flatpak_update"
    || action = "store_search"
    || action = "store_install"
    || action = "store_install_start"
    || action = "store_install_progress"
    || action = "store_uninstall"
    || action = "store_update"
    || action = "sync_nix_closures"
    || action = "list_flatpaks"
    || action = "list_toolchains"

let private findCompIndex (store: Store) (id: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < store.Compartments.Length do
        if store.Compartments.[i].Id = id then found <- i
        i <- i + 1
    found

// Flatpak profiles belong to System Linux, so their changes renew its generation.
let private renewSystemLinux (store: Store) : unit =
    let idx = findCompIndex store SystemLinuxId
    if idx >= 0 then
        store.Compartments.[idx] <- { store.Compartments.[idx] with Generation = nextSeq store }

// Stopping or rolling back a disposable machine revokes its grants.
let private generationWithoutGrants (store: Store) (c: CompartmentSpec) : int =
    if c.VfsGrants.Length > 0 then nextSeq store else c.Generation

let getCompartment (store: Store) (id: string) : CompartmentSpec option =
    let idx = findCompIndex store id
    if idx < 0 then None else Some store.Compartments.[idx]

let listCompartments (store: Store) : CompartmentSpec[] =
    Array.sub store.Compartments 0 store.Compartments.Length

let listToolchains (store: Store) : ToolchainSpec[] =
    Array.sub store.Toolchains 0 store.Toolchains.Length

let listFlatpaks (store: Store) : FlatpakApp[] =
    Array.sub store.Flatpaks 0 store.Flatpaks.Length

let listCatalog (store: Store) : CatalogEntry[] =
    Array.sub store.Catalog 0 store.Catalog.Length

let private findCatalogIndex (store: Store) (appId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < store.Catalog.Length do
        if store.Catalog.[i].AppId = appId then found <- i
        i <- i + 1
    found

let isCatalogInstalled (store: Store) (entry: CatalogEntry) : bool =
    if entry.Origin = "Packages/1" then
        stringArrayContains store.InstalledNative entry.AppId
    else
        let mutable found = false
        let mutable i = 0
        while not found && i < store.Flatpaks.Length do
            if store.Flatpaks.[i].AppId = entry.AppId then found <- true
            i <- i + 1
        found

let searchCatalog (store: Store) (query: string) : CatalogEntry[] =
    let q = toLowerAscii (trimSpaces query)
    if q.Length = 0 then listCatalog store
    else
        let buf = Array.create store.Catalog.Length store.Catalog.[0]
        let mutable count = 0
        for i = 0 to store.Catalog.Length - 1 do
            let e = store.Catalog.[i]
            let matched =
                containsSubstr (toLowerAscii e.AppId) q
                || containsSubstr (toLowerAscii e.Name) q
                || containsSubstr (toLowerAscii e.Category) q
                || containsSubstr (toLowerAscii e.Origin) q
                || containsSubstr (toLowerAscii e.Summary) q
            if matched then
                buf.[count] <- e
                count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let formatCatalogLine (store: Store) (e: CatalogEntry) : string =
    let inst = if isCatalogInstalled store e then "1" else "0"
    let caps = if e.Capabilities.Length = 0 then "-" else joinWith "," e.Capabilities
    e.AppId
    + "\t" + e.Name
    + "\t" + e.Origin
    + "\t" + e.Category
    + "\t" + e.Version
    + "\t" + intToDecimal e.SizeMb
    + "\t" + inst
    + "\t" + caps
    + "\t" + e.Summary

let private defaultRuntimeForCategory (category: string) : string =
    match toLowerAscii category with
    | "utilities" | "graphics" | "productivity" | "office" -> "org.gnome.Platform/x86_64/47"
    | "media" -> "org.kde.Platform/x86_64/6.7"
    | _ -> "org.freedesktop.Platform/x86_64/24.08"

// ============================================================================
// Compartment Policy & Lifecycle Operations
// ============================================================================

let private createVmCompartment
    (store: Store)
    (mode: RuntimeMode)
    (id: string)
    (name: string)
    (label: string)
    (accentRgb: uint32)
    (shareNix: bool)
    (toolchains: string[])
    : LrResult<CompartmentSpec> =
    if mode = SystemLinux then
        Err "System Linux is singleton immutable service"
    elif not (isValidName id) then
        Err "invalid compartment id"
    elif id = SystemLinuxId then
        Err "reserved compartment id"
    elif not (isValidName name) then
        Err "invalid compartment name"
    elif not (isValidLabel label) then
        Err "invalid marking label"
    elif store.Compartments.Length >= MaxCompartments then
        Err "compartment limit reached"
    elif findCompIndex store id >= 0 then
        Err "compartment already exists"
    else
        match validateToolchainSelection store.Toolchains toolchains with
        | Err e -> Err e
        | Ok validTc ->
            let seq = nextSeq store
            let allowlist = buildClosureAllowlistWithCatalog store.Toolchains shareNix validTc
            let diskRef =
                match mode with
                | Persistent -> "disk:" + id
                | Ephemeral -> "hvcow:" + id + ":gen1"
                | SystemLinux -> "system-linux:immutable"
            let marking =
                enforceMarking mode
                    { Label = label
                      AccentRgb = accentRgb &&& 0xFFFFFFu
                      ForceSsd = true }
            let spec : CompartmentSpec =
                { Id = id
                  Name = name
                  Mode = mode
                  State = Stopped
                  Marking = marking
                  NetPolicy = Off
                  ShareNix = shareNix
                  Toolchains = validTc
                  ClosureAllowlist = allowlist
                  DiskRef = diskRef
                  OverlayGen = 1
                  WipeCount = 0
                  VfsGrants = [||]
                  Audio = false
                  Clipboard = false
                  Generation = seq
                  CreatedAtSeq = seq
                  LastEvent = "created:" + modeToString mode }
            let next = Array.create (store.Compartments.Length + 1) spec
            for i = 0 to store.Compartments.Length - 1 do
                next.[i] <- store.Compartments.[i]
            next.[store.Compartments.Length] <- spec
            store.Compartments <- next
            Ok spec

let createPersistent
    (store: Store)
    (id: string)
    (name: string)
    (label: string)
    (accentRgb: uint32)
    (shareNix: bool)
    (toolchains: string[])
    : LrResult<CompartmentSpec> =
    createVmCompartment store Persistent id name label accentRgb shareNix toolchains

let createEphemeral
    (store: Store)
    (id: string)
    (name: string)
    (label: string)
    (accentRgb: uint32)
    (shareNix: bool)
    (toolchains: string[])
    : LrResult<CompartmentSpec> =
    createVmCompartment store Ephemeral id name label accentRgb shareNix toolchains

let startCompartment (store: Store) (id: string) : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                if c.State = Running then Ok c
                else Err "System Linux managed by host"
            elif c.State = Running then
                Ok c
            else
                let allowlist = buildClosureAllowlistWithCatalog store.Toolchains c.ShareNix c.Toolchains
                let updated =
                    { c with
                        State = Running
                        Marking = enforceMarking c.Mode c.Marking
                        ClosureAllowlist = allowlist
                        LastEvent = "started" }
                store.Compartments.[idx] <- updated
                Ok updated

let stopCompartment (store: Store) (id: string) : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "cannot stop System Linux"
            elif c.Mode = Ephemeral then
                // Auto-wipe volatile HvCow overlay and revoke all ephemeral VFS grants.
                let nextGen = c.OverlayGen + 1
                let updated =
                    { c with
                        State = Stopped
                        OverlayGen = nextGen
                        WipeCount = c.WipeCount + 1
                        DiskRef = "hvcow:" + c.Id + ":gen" + intToDecimal nextGen
                        VfsGrants = [||]
                        Generation = generationWithoutGrants store c
                        LastEvent = "stopped:overlay-wiped" }
                store.Compartments.[idx] <- updated
                Ok updated
            else
                let updated =
                    { c with
                        State = Stopped
                        LastEvent = "stopped" }
                store.Compartments.[idx] <- updated
                Ok updated

let rollbackCompartment (store: Store) (id: string) : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "cannot rollback System Linux"
            elif c.Mode = Ephemeral then
                let nextGen = c.OverlayGen + 1
                let updated =
                    { c with
                        State = RolledBack
                        OverlayGen = nextGen
                        WipeCount = c.WipeCount + 1
                        DiskRef = "hvcow:" + c.Id + ":gen" + intToDecimal nextGen
                        VfsGrants = [||]
                        Generation = generationWithoutGrants store c
                        LastEvent = "rolled_back:overlay-wiped" }
                store.Compartments.[idx] <- updated
                Ok updated
            else
                let nextGen = c.OverlayGen + 1
                let updated =
                    { c with
                        State = RolledBack
                        OverlayGen = nextGen
                        WipeCount = c.WipeCount + 1
                        LastEvent = "rolled_back:snapshot" }
                store.Compartments.[idx] <- updated
                Ok updated

let deleteCompartment (store: Store) (id: string) : LrResult<string> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "cannot delete System Linux"
            elif c.State = Running then
                Err "compartment must be stopped before delete"
            else
                let n = store.Compartments.Length
                let next = Array.create (n - 1) c
                let mutable pos = 0
                for i = 0 to n - 1 do
                    if i <> idx then
                        next.[pos] <- store.Compartments.[i]
                        pos <- pos + 1
                store.Compartments <- next
                Ok ("deleted:" + id)

let setToolchains
    (store: Store)
    (id: string)
    (shareNix: bool)
    (toolchains: string[])
    : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "System Linux rejects arbitrary toolchain mutation"
            else
                match validateToolchainSelection store.Toolchains toolchains with
                | Err e -> Err e
                | Ok validTc ->
                    let allowlist = buildClosureAllowlistWithCatalog store.Toolchains shareNix validTc
                    let updated =
                        { c with
                            ShareNix = shareNix
                            Toolchains = validTc
                            ClosureAllowlist = allowlist
                            Generation = nextSeq store
                            LastEvent = "toolchains:updated" }
                    store.Compartments.[idx] <- updated
                    Ok updated

let setNetPolicy (store: Store) (id: string) (policy: NetPolicy) : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "System Linux net policy is host-managed"
            else
                match policy with
                | Allowlist hosts ->
                    if hosts.Length > MaxNetAllowlist then
                        Err "net allowlist too large"
                    else
                        let mutable err = ""
                        let mutable i = 0
                        while err = "" && i < hosts.Length do
                            if not (isValidHostOrEndpoint hosts.[i]) then
                                err <- "invalid net allowlist entry"
                            i <- i + 1
                        if err <> "" then Err err
                        else
                            let normalized = sortAndDedupStrings hosts
                            let updated =
                                { c with
                                    NetPolicy = Allowlist normalized
                                    Generation = nextSeq store
                                    LastEvent = "net:allowlist" }
                            store.Compartments.[idx] <- updated
                            Ok updated
                | Off ->
                    let updated =
                        { c with
                            NetPolicy = Off
                            Generation = nextSeq store
                            LastEvent = "net:off" }
                    store.Compartments.[idx] <- updated
                    Ok updated
                | Full ->
                    let updated =
                        { c with
                            NetPolicy = Full
                            Generation = nextSeq store
                            LastEvent = "net:full" }
                    store.Compartments.[idx] <- updated
                    Ok updated

let setMarking
    (store: Store)
    (id: string)
    (label: string)
    (accentRgb: uint32)
    (forceSsd: bool)
    : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    elif not (isValidLabel label) then Err "invalid marking label"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "cannot modify System Linux marking"
            elif not forceSsd then
                // Persistent and Ephemeral MUST always enforce server-side decorations.
                Err "force_ssd cannot be disabled"
            else
                let updated =
                    { c with
                        Marking =
                            { Label = label
                              AccentRgb = accentRgb &&& 0xFFFFFFu
                              ForceSsd = true }
                        Generation = nextSeq store
                        LastEvent = "marking:updated" }
                store.Compartments.[idx] <- updated
                Ok updated

let grantVfs
    (store: Store)
    (id: string)
    (tag: string)
    (path: string)
    (readOnly: bool)
    : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    elif not (isValidName tag) then Err "invalid vfs tag"
    elif not (isValidVfsPath path) then Err "invalid vfs path"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "System Linux rejects arbitrary vfs grants"
            else
                // Reject mounting /nix/store read-write directly via grant_vfs.
                if (path = "/nix/store" || startsWith path NixStorePrefix) && not readOnly then
                    Err "nix store must remain read-only"
                else
                    let mutable existing = -1
                    for i = 0 to c.VfsGrants.Length - 1 do
                        if c.VfsGrants.[i].Tag = tag then existing <- i
                    let entry = { Tag = tag; Path = path; ReadOnly = readOnly }
                    let nextGrants =
                        if existing >= 0 then
                            let copy = Array.create c.VfsGrants.Length entry
                            for i = 0 to c.VfsGrants.Length - 1 do
                                copy.[i] <- if i = existing then entry else c.VfsGrants.[i]
                            Ok copy
                        elif c.VfsGrants.Length >= MaxVfsGrantsPerComp then
                            Err "vfs grant limit reached"
                        else
                            let copy = Array.create (c.VfsGrants.Length + 1) entry
                            for i = 0 to c.VfsGrants.Length - 1 do
                                copy.[i] <- c.VfsGrants.[i]
                            copy.[c.VfsGrants.Length] <- entry
                            Ok copy
                    match nextGrants with
                    | Err e -> Err e
                    | Ok grants ->
                        let updated =
                            { c with
                                VfsGrants = grants
                                Generation = nextSeq store
                                LastEvent = "vfs:granted:" + tag }
                        store.Compartments.[idx] <- updated
                        Ok updated

let revokeVfs (store: Store) (id: string) (tag: string) : LrResult<CompartmentSpec> =
    if not (isValidName id) then Err "invalid compartment id"
    elif not (isValidName tag) then Err "invalid vfs tag"
    else
        let idx = findCompIndex store id
        if idx < 0 then Err "compartment not found"
        else
            let c = store.Compartments.[idx]
            if c.Mode = SystemLinux then
                Err "System Linux rejects arbitrary vfs mutation"
            else
                let mutable found = -1
                for i = 0 to c.VfsGrants.Length - 1 do
                    if c.VfsGrants.[i].Tag = tag then found <- i
                if found < 0 then Err "vfs grant not found"
                else
                    let n = c.VfsGrants.Length
                    let next =
                        if n = 1 then [||]
                        else
                            let arr = Array.create (n - 1) c.VfsGrants.[0]
                            let mutable pos = 0
                            for i = 0 to n - 1 do
                                if i <> found then
                                    arr.[pos] <- c.VfsGrants.[i]
                                    pos <- pos + 1
                            arr
                    let updated =
                        { c with
                            VfsGrants = next
                            Generation = nextSeq store
                            LastEvent = "vfs:revoked:" + tag }
                    store.Compartments.[idx] <- updated
                    Ok updated

// Saved preferences only: private machines have no audio or clipboard endpoint yet.
let private setPreference (store: Store) (id: string) (change: CompartmentSpec -> CompartmentSpec) : LrResult<CompartmentSpec> =
    let idx = findCompIndex store id
    if idx < 0 then Err "compartment not found"
    elif store.Compartments.[idx].Mode = SystemLinux then Err "System Linux devices are host-managed"
    else
        let changed = change store.Compartments.[idx]
        let updated = { changed with Generation = nextSeq store }
        store.Compartments.[idx] <- updated
        Ok updated

let setAudio (store: Store) (id: string) (allowed: bool) : LrResult<CompartmentSpec> =
    setPreference store id (fun c -> { c with Audio = allowed; LastEvent = "audio:updated" })

let setClipboard (store: Store) (id: string) (allowed: bool) : LrResult<CompartmentSpec> =
    setPreference store id (fun c -> { c with Clipboard = allowed; LastEvent = "clipboard:updated" })

// Default machines shown by Machines on a new store (idempotent).
let seedDefaultCompartments (store: Store) : unit =
    if findCompIndex store "dev-work" < 0 then
        match createPersistent store "dev-work" "dev-work" "DEV-WORK" 0x2B6CB0u true [| "core-cli"; "gcc-clang"; "rust"; "python" |] with
        | Ok _ ->
            setNetPolicy store "dev-work" (Allowlist [| "localhost" |]) |> ignore
            grantVfs store "dev-work" "g1" "/shared/code" false |> ignore
            grantVfs store "dev-work" "g2" "/shared/docs" true |> ignore
        | Err _ -> ()
    if findCompIndex store "scratch-browse" < 0 then
        match createEphemeral store "scratch-browse" "scratch-browse" "SCRATCH" 0x2E8B57u true [| "core-cli"; "firefox" |] with
        | Ok _ ->
            setNetPolicy store "scratch-browse" Full |> ignore
            grantVfs store "scratch-browse" "g3" "/shared/downloads" false |> ignore
        | Err _ -> ()

// ============================================================================
// Nix Closure Fetch via System Linux Podman Service
// ============================================================================

let private refreshAllCompartmentAllowlists (store: Store) : unit =
    for i = 0 to store.Compartments.Length - 1 do
        let c = store.Compartments.[i]
        if c.ShareNix then
            let allowlist = buildClosureAllowlistWithCatalog store.Toolchains true c.Toolchains
            store.Compartments.[i] <- { c with ClosureAllowlist = allowlist }

let beginSyncNixClosures (store: Store) (ids: string[]) : LrResult<string[]> =
    let ckIdx = findCompIndex store SystemLinuxId
    if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
        Err "System Linux not running"
    else
        match validateToolchainSelection store.Toolchains ids with
        | Err e -> Err e
        | Ok validIds ->
            let targets =
                if validIds.Length > 0 then validIds
                else
                    let buf = Array.create store.Toolchains.Length ""
                    let mutable n = 0
                    for i = 0 to store.Toolchains.Length - 1 do
                        if store.Toolchains.[i].CacheStatus = PendingPodmanFetch then
                            buf.[n] <- store.Toolchains.[i].Id
                            n <- n + 1
                    if n = 0 then [||] else Array.sub buf 0 n
            let started = Array.create targets.Length ""
            let mutable count = 0
            for i = 0 to targets.Length - 1 do
                let idx = findToolchainIndex store.Toolchains targets.[i]
                if idx >= 0 && store.Toolchains.[idx].CacheStatus = PendingPodmanFetch then
                    store.Toolchains.[idx] <- { store.Toolchains.[idx] with CacheStatus = Fetching }
                    started.[count] <- targets.[i]
                    count <- count + 1
            Ok (if count = 0 then [||] else Array.sub started 0 count)

let syncNixClosures (store: Store) (ids: string[]) : LrResult<string[]> =
    let ckIdx = findCompIndex store SystemLinuxId
    if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
        Err "System Linux not running"
    else
        match validateToolchainSelection store.Toolchains ids with
        | Err e -> Err e
        | Ok validIds ->
            let targets =
                if validIds.Length > 0 then validIds
                else
                    let buf = Array.create store.Toolchains.Length ""
                    let mutable n = 0
                    for i = 0 to store.Toolchains.Length - 1 do
                        if store.Toolchains.[i].CacheStatus <> Cached then
                            buf.[n] <- store.Toolchains.[i].Id
                            n <- n + 1
                    if n = 0 then [||] else Array.sub buf 0 n
            let synced = Array.create targets.Length ""
            let mutable count = 0
            for i = 0 to targets.Length - 1 do
                let idx = findToolchainIndex store.Toolchains targets.[i]
                if idx >= 0 && store.Toolchains.[idx].CacheStatus <> Cached then
                    // Fetch inside the immutable SystemLinux Podman fetcher: PendingPodmanFetch -> Fetching -> Cached
                    store.Toolchains.[idx] <- { store.Toolchains.[idx] with CacheStatus = Fetching }
                    store.Toolchains.[idx] <- { store.Toolchains.[idx] with CacheStatus = Cached }
                    synced.[count] <- targets.[i]
                    count <- count + 1
            refreshAllCompartmentAllowlists store
            let ck = store.Compartments.[ckIdx]
            store.Compartments.[ckIdx] <- { ck with LastEvent = "nix:synced:" + intToDecimal count }
            Ok (if count = 0 then [||] else Array.sub synced 0 count)

// ============================================================================
// Flatpak App Registry & Profiles (no compartment label required)
// ============================================================================

let private findFlatpakIndex (store: Store) (appId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < store.Flatpaks.Length do
        if store.Flatpaks.[i].AppId = appId then found <- i
        i <- i + 1
    found

let private findProfileIndex (app: FlatpakApp) (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < app.Profiles.Length do
        if app.Profiles.[i].ProfileId = profileId then found <- i
        i <- i + 1
    found

let newFlatpakProfile
    (store: Store)
    (appId: string)
    (profileId: string)
    (displayName: string)
    : LrResult<FlatpakProfile> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    // The agent refuses every spelling of the default profile as a name.
    elif toLowerAscii profileId = "default" then Err "reserved profile id"
    elif not (isValidLabel displayName) then Err "invalid display name"
    else
        let ai = findFlatpakIndex store appId
        if ai < 0 then Err "flatpak app not found"
        else
            let app = store.Flatpaks.[ai]
            if findProfileIndex app profileId >= 0 then Err "profile already exists"
            elif app.Profiles.Length >= MaxProfilesPerApp then Err "profile limit reached"
            else
                let prof =
                    { ProfileId = profileId
                      DisplayName = displayName
                      VfsGrants = [||]
                      LaunchCount = 0
                      LastLaunchedSeq = 0 }
                let next = Array.create (app.Profiles.Length + 1) prof
                for i = 0 to app.Profiles.Length - 1 do
                    next.[i] <- app.Profiles.[i]
                next.[app.Profiles.Length] <- prof
                store.Flatpaks.[ai] <- { app with Profiles = next }
                renewSystemLinux store
                Ok prof

let grantFlatpakProfileVfs
    (store: Store)
    (appId: string)
    (profileId: string)
    (tag: string)
    (path: string)
    (readOnly: bool)
    : LrResult<FlatpakProfile> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    elif not (isValidName tag) then Err "invalid vfs tag"
    elif not (isValidVfsPath path) then Err "invalid vfs path"
    else
        let ai = findFlatpakIndex store appId
        if ai < 0 then Err "flatpak app not found"
        else
            let app = store.Flatpaks.[ai]
            let pi = findProfileIndex app profileId
            if pi < 0 then Err "profile not found"
            else
                let prof = app.Profiles.[pi]
                let entry = { Tag = tag; Path = path; ReadOnly = readOnly }
                let mutable existing = -1
                for i = 0 to prof.VfsGrants.Length - 1 do
                    if prof.VfsGrants.[i].Tag = tag then existing <- i
                let nextGrants =
                    if existing >= 0 then
                        let copy = Array.create prof.VfsGrants.Length entry
                        for i = 0 to prof.VfsGrants.Length - 1 do
                            copy.[i] <- if i = existing then entry else prof.VfsGrants.[i]
                        Ok copy
                    elif prof.VfsGrants.Length >= MaxVfsGrantsPerComp then
                        Err "vfs grant limit reached"
                    else
                        let copy = Array.create (prof.VfsGrants.Length + 1) entry
                        for i = 0 to prof.VfsGrants.Length - 1 do
                            copy.[i] <- prof.VfsGrants.[i]
                        copy.[prof.VfsGrants.Length] <- entry
                        Ok copy
                match nextGrants with
                | Err e -> Err e
                | Ok grants ->
                    let updated = { prof with VfsGrants = grants }
                    let profs = Array.create app.Profiles.Length updated
                    for i = 0 to app.Profiles.Length - 1 do
                        profs.[i] <- if i = pi then updated else app.Profiles.[i]
                    store.Flatpaks.[ai] <- { app with Profiles = profs }
                    renewSystemLinux store
                    Ok updated

let resetFlatpakProfile (store: Store) (appId: string) (profileId: string) : LrResult<FlatpakProfile> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    else
        let ai = findFlatpakIndex store appId
        if ai < 0 then Err "flatpak app not found"
        else
            let app = store.Flatpaks.[ai]
            let pi = findProfileIndex app profileId
            if pi < 0 then Err "profile not found"
            else
                let prof = app.Profiles.[pi]
                let updated =
                    { prof with
                        VfsGrants = [||]
                        LaunchCount = 0
                        LastLaunchedSeq = 0 }
                let profs = Array.create app.Profiles.Length updated
                for i = 0 to app.Profiles.Length - 1 do
                    profs.[i] <- if i = pi then updated else app.Profiles.[i]
                store.Flatpaks.[ai] <- { app with Profiles = profs }
                renewSystemLinux store
                Ok updated

let launchFlatpak (store: Store) (appId: string) (profileId: string) : LrResult<string> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    else
        let ckIdx = findCompIndex store SystemLinuxId
        if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
            Err "System Linux not running"
        else
            let ai = findFlatpakIndex store appId
            if ai < 0 then Err "flatpak app not found"
            else
                let app = store.Flatpaks.[ai]
                let pi = findProfileIndex app profileId
                if pi < 0 then Err "profile not found"
                else
                    let seq = nextSeq store
                    let prof = app.Profiles.[pi]
                    let updated =
                        { prof with
                            LaunchCount = prof.LaunchCount + 1
                            LastLaunchedSeq = seq }
                    let profs = Array.create app.Profiles.Length updated
                    for i = 0 to app.Profiles.Length - 1 do
                        profs.[i] <- if i = pi then updated else app.Profiles.[i]
                    store.Flatpaks.[ai] <- { app with Profiles = profs }
                    let ck = store.Compartments.[ckIdx]
                    store.Compartments.[ckIdx] <- { ck with LastEvent = "flatpak:" + appId }
                    Ok ("launched\t" + appId + "\t" + profileId + "\t" + intToDecimal updated.LaunchCount)

let installFlatpak (store: Store) (appId: string) : LrResult<FlatpakApp> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    else
        let ckIdx = findCompIndex store SystemLinuxId
        if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
            Err "System Linux not running"
        else
            let existing = findFlatpakIndex store appId
            if existing >= 0 then
                Ok store.Flatpaks.[existing]
            else
                let ci = findCatalogIndex store appId
                if ci < 0 then Err "catalog entry not found"
                else
                    let entry = store.Catalog.[ci]
                    if entry.Origin <> "Flathub" then Err "not a flatpak catalog entry"
                    else
                        let app : FlatpakApp =
                            { AppId = entry.AppId
                              DisplayName = entry.Name
                              Category = toLowerAscii entry.Category
                              Runtime = defaultRuntimeForCategory entry.Category
                              Profiles = [| makeDefaultProfile () |] }
                        let next = Array.create (store.Flatpaks.Length + 1) app
                        for i = 0 to store.Flatpaks.Length - 1 do
                            next.[i] <- store.Flatpaks.[i]
                        next.[store.Flatpaks.Length] <- app
                        store.Flatpaks <- next
                        let ck = store.Compartments.[ckIdx]
                        store.Compartments.[ckIdx] <- { ck with LastEvent = "flatpak-install:" + appId }
                        Ok app

let uninstallFlatpak (store: Store) (appId: string) : LrResult<string> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    else
        let ckIdx = findCompIndex store SystemLinuxId
        if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
            Err "System Linux not running"
        else
            let existing = findFlatpakIndex store appId
            if existing < 0 then Err "flatpak app not installed"
            else
                let n = store.Flatpaks.Length
                let next =
                    if n = 1 then [||]
                    else
                        let arr = Array.create (n - 1) store.Flatpaks.[0]
                        let mutable pos = 0
                        for i = 0 to n - 1 do
                            if i <> existing then
                                arr.[pos] <- store.Flatpaks.[i]
                                pos <- pos + 1
                        arr
                store.Flatpaks <- next
                renewSystemLinux store
                let ck = store.Compartments.[ckIdx]
                store.Compartments.[ckIdx] <- { ck with LastEvent = "flatpak-uninstall:" + appId }
                Ok ("uninstalled\t" + appId)

let updateFlatpak (store: Store) (appId: string) : LrResult<string> =
    let ckIdx = findCompIndex store SystemLinuxId
    if ckIdx < 0 || store.Compartments.[ckIdx].State <> Running then
        Err "System Linux not running"
    else
        let target = trimSpaces appId
        if target.Length = 0 || target = "all" then
            let ck = store.Compartments.[ckIdx]
            store.Compartments.[ckIdx] <- { ck with LastEvent = "flatpak-update:all" }
            Ok ("updated\tall\t" + intToDecimal store.Flatpaks.Length)
        elif not (isValidAppId target) then
            Err "invalid flatpak app id"
        else
            let existing = findFlatpakIndex store target
            if existing < 0 then Err "flatpak app not installed"
            else
                let ci = findCatalogIndex store target
                let ver = if ci >= 0 then store.Catalog.[ci].Version else "latest"
                let ck = store.Compartments.[ckIdx]
                store.Compartments.[ckIdx] <- { ck with LastEvent = "flatpak-update:" + target }
                Ok ("updated\t" + target + "\t" + ver)

// ============================================================================
// LinuxRun/1 RPC Command Dispatcher (all 18 commands)
// ============================================================================

let private parseCsvList (s: string) : string[] =
    let t = trimSpaces s
    if t = "" || t = "-" then [||]
    else
        let parts = splitOnChar t ','
        let buf = Array.create parts.Length ""
        let mutable n = 0
        for i = 0 to parts.Length - 1 do
            let p = trimSpaces parts.[i]
            if p.Length > 0 then
                buf.[n] <- p
                n <- n + 1
        if n = 0 then [||] else Array.sub buf 0 n

let private parseNetPolicyArg (s: string) : LrResult<NetPolicy> =
    let t = trimSpaces s
    if t = "off" then Ok Off
    elif t = "full" then Ok Full
    elif startsWith t "allowlist:" then
        let rest = t.Substring(10, t.Length - 10)
        let hosts = parseCsvList rest
        if hosts.Length = 0 then Err "empty net allowlist"
        else Ok (Allowlist hosts)
    else Err "invalid net policy"

let private parseRoFlag (s: string) : LrResult<bool> =
    let t = trimSpaces s
    if t = "ro" || t = "true" || t = "1" then Ok true
    elif t = "rw" || t = "false" || t = "0" then Ok false
    else Err "invalid vfs mode"

let private isRejectedSystemLinuxMutationOp (op: string) : bool =
    op = "shell"
    || op = "exec"
    || op = "exec_shell"
    || op = "apt"
    || op = "dnf"
    || op = "apk"
    || op = "pacman"
    || op = "pkg_install"
    || op = "nix_env_install"
    || op = "arbitrary_pkg"

let dispatchArgs (store: Store) (op: string) (args: string[]) : LrResult<string> =
    if hasControlOrDel op then Err "invalid command"
    elif isRejectedSystemLinuxMutationOp op then
        Err "System Linux allows Podman and Flatpak only"
    else
        match op with
        | "list" ->
            let items = store.Compartments
            let lines = Array.create items.Length ""
            for i = 0 to items.Length - 1 do
                lines.[i] <- formatCompartmentLine items.[i]
            Ok (joinWith "\n" lines)

        | "create_persistent" ->
            // args: id name label accentRgb shareNix toolchainsCsv
            if args.Length < 4 then Err "expected id name label accentRgb [shareNix] [toolchains]"
            else
                match parseHexRgb args.[3] with
                | Err e -> Err e
                | Ok rgb ->
                    let shareRes = if args.Length >= 5 then parseBoolStrict args.[4] else Ok true
                    match shareRes with
                    | Err e -> Err e
                    | Ok shareNix ->
                        let tcs = if args.Length >= 6 then parseCsvList args.[5] else [||]
                        match createPersistent store args.[0] args.[1] args.[2] rgb shareNix tcs with
                        | Ok c -> Ok (formatCompartmentLine c)
                        | Err e -> Err e

        | "create_ephemeral" ->
            // args: id name label accentRgb shareNix toolchainsCsv
            if args.Length < 4 then Err "expected id name label accentRgb [shareNix] [toolchains]"
            else
                match parseHexRgb args.[3] with
                | Err e -> Err e
                | Ok rgb ->
                    let shareRes = if args.Length >= 5 then parseBoolStrict args.[4] else Ok true
                    match shareRes with
                    | Err e -> Err e
                    | Ok shareNix ->
                        let tcs = if args.Length >= 6 then parseCsvList args.[5] else [||]
                        match createEphemeral store args.[0] args.[1] args.[2] rgb shareNix tcs with
                        | Ok c -> Ok (formatCompartmentLine c)
                        | Err e -> Err e

        | "start" ->
            if args.Length <> 1 then Err "expected id"
            else
                match startCompartment store args.[0] with
                | Ok c -> Ok (formatCompartmentLine c)
                | Err e -> Err e

        | "stop" ->
            if args.Length <> 1 then Err "expected id"
            else
                match stopCompartment store args.[0] with
                | Ok c -> Ok (formatCompartmentLine c)
                | Err e -> Err e

        | "rollback" ->
            if args.Length <> 1 then Err "expected id"
            else
                match rollbackCompartment store args.[0] with
                | Ok c -> Ok (formatCompartmentLine c)
                | Err e -> Err e

        | "delete" ->
            if args.Length <> 1 then Err "expected id"
            else deleteCompartment store args.[0]

        | "set_toolchains" ->
            // args: id shareNix toolchainsCsv
            if args.Length < 2 then Err "expected id shareNix [toolchains]"
            else
                match parseBoolStrict args.[1] with
                | Err e -> Err e
                | Ok shareNix ->
                    let tcs = if args.Length >= 3 then parseCsvList args.[2] else [||]
                    match setToolchains store args.[0] shareNix tcs with
                    | Ok c -> Ok (formatCompartmentLine c)
                    | Err e -> Err e

        | "set_net" ->
            // args: id off|full|allowlist:a,b
            if args.Length <> 2 then Err "expected id policy"
            else
                match parseNetPolicyArg args.[1] with
                | Err e -> Err e
                | Ok policy ->
                    match setNetPolicy store args.[0] policy with
                    | Ok c -> Ok (formatCompartmentLine c)
                    | Err e -> Err e

        | "set_marking" ->
            // args: id label accentRgb forceSsd
            if args.Length <> 4 then Err "expected id label accentRgb forceSsd"
            else
                match parseHexRgb args.[2] with
                | Err e -> Err e
                | Ok rgb ->
                    match parseBoolStrict args.[3] with
                    | Err e -> Err e
                    | Ok forceSsd ->
                        match setMarking store args.[0] args.[1] rgb forceSsd with
                        | Ok c -> Ok (formatCompartmentLine c)
                        | Err e -> Err e

        | "grant_vfs" ->
            // args: id tag path ro|rw
            if args.Length <> 4 then Err "expected id tag path ro|rw"
            else
                match parseRoFlag args.[3] with
                | Err e -> Err e
                | Ok ro ->
                    match grantVfs store args.[0] args.[1] args.[2] ro with
                    | Ok c -> Ok (formatCompartmentLine c)
                    | Err e -> Err e

        | "revoke_vfs" ->
            // args: id tag
            if args.Length <> 2 then Err "expected id tag"
            else
                match revokeVfs store args.[0] args.[1] with
                | Ok c -> Ok (formatCompartmentLine c)
                | Err e -> Err e

        | "list_toolchains" ->
            let items = store.Toolchains
            let lines = Array.create items.Length ""
            for i = 0 to items.Length - 1 do
                lines.[i] <- formatToolchainLine items.[i]
            Ok (joinWith "\n" lines)

        | "list_flatpaks" ->
            let items = store.Flatpaks
            let lines = Array.create items.Length ""
            for i = 0 to items.Length - 1 do
                lines.[i] <- formatFlatpakLine items.[i]
            Ok (joinWith "\n" lines)

        | "launch_flatpak"
        | "flatpak_run" ->
            // args: appId [profileId]
            if args.Length < 1 || args.Length > 2 then Err "expected appId [profileId]"
            else
                let profileId = if args.Length = 2 then args.[1] else "default"
                launchFlatpak store args.[0] profileId

        | "store_search" ->
            // args: [] or [query]
            let query = if args.Length = 0 then "" else joinWith " " args
            if not (isValidSearchQuery query) then Err "invalid search query"
            else
                let matches = searchCatalog store query
                let lines = Array.create matches.Length ""
                for i = 0 to matches.Length - 1 do
                    lines.[i] <- formatCatalogLine store matches.[i]
                Ok (joinWith "\n" lines)

        | "store_install" ->
            // args: appId
            if args.Length <> 1 then Err "expected appId"
            else
                match installFlatpak store args.[0] with
                | Ok app -> Ok ("installed\t" + app.AppId + "\t" + app.DisplayName)
                | Err e -> Err e

        | "store_install_start" ->
            if args.Length <> 1 then Err "expected appId"
            else
                match installFlatpak store args.[0] with
                | Ok app -> Ok ("started\t" + app.AppId)
                | Err e -> Err e

        | "store_install_progress" ->
            Ok "100\t1\t0\tInstalled"

        | "store_uninstall" ->
            // args: appId
            if args.Length <> 1 then Err "expected appId"
            else uninstallFlatpak store args.[0]

        | "store_update" ->
            // args: [] or [appId|all]
            if args.Length > 1 then Err "expected [appId]"
            else
                let target = if args.Length = 0 then "all" else args.[0]
                updateFlatpak store target

        | "new_flatpak_profile" ->
            // args: appId profileId displayName
            if args.Length <> 3 then Err "expected appId profileId displayName"
            else
                match newFlatpakProfile store args.[0] args.[1] args.[2] with
                | Ok p -> Ok ("profile_created\t" + args.[0] + "\t" + p.ProfileId + "\t" + p.DisplayName)
                | Err e -> Err e

        | "reset_flatpak_profile" ->
            // args: appId profileId
            if args.Length <> 2 then Err "expected appId profileId"
            else
                match resetFlatpakProfile store args.[0] args.[1] with
                | Ok p -> Ok ("profile_reset\t" + args.[0] + "\t" + p.ProfileId)
                | Err e -> Err e

        | "sync_nix_closures" ->
            // args: [] or [toolchainsCsv]
            let ids =
                if args.Length = 0 || (args.Length = 1 && (args.[0] = "" || args.[0] = "all")) then [||]
                elif args.Length = 1 then parseCsvList args.[0]
                else args
            match syncNixClosures store ids with
            | Ok synced ->
                Ok ("synced\t" + intToDecimal synced.Length + "\t"
                    + (if synced.Length = 0 then "-" else joinWith "," synced))
            | Err e -> Err e

        | _ -> Err "unknown command"

// Parse a single RPC line (tab-delimited preferred so labels may contain spaces;
// falls back to single-space splitting when no tab is present).
// Rejects all control chars < 0x20 (except '\t' field separator) and DEL >= 0x7F.
let dispatch (store: Store) (line: string) : LrResult<string> =
    if line.Length = 0 || line.Length > 1024 then Err "invalid command"
    else
        let mutable hasTab = false
        let mutable badChar = false
        let mutable i = 0
        while not badChar && i < line.Length do
            let c = int line.[i]
            if c = 9 then hasTab <- true
            elif c < 32 || c >= 127 then badChar <- true
            i <- i + 1
        if badChar then Err "invalid control character"
        else
            let rawParts =
                if hasTab then splitOnChar line '\t'
                else splitOnChar line ' '
            if rawParts.Length = 0 || rawParts.[0].Length = 0 then Err "invalid command"
            else
                let op = rawParts.[0]
                let args =
                    if rawParts.Length = 1 then [||]
                    else Array.sub rawParts 1 (rawParts.Length - 1)
                dispatchArgs store op args

// ============================================================================
// Portal (port 5001) & System Linux Agent (port 5002) RCT1 request handlers.
// Pure F# with zero external deps under #if HOST_TEST; zero module mutables.
// ============================================================================

type PortalVfsOps =
    { IsLive: unit -> bool
      IsWritable: unit -> bool
      Stat: string -> LrResult<bool * int64>
      ListDir: string -> LrResult<string[]>
      ReadFile: string -> LrResult<byte[]>
      WriteFile: string -> byte[] -> LrResult<unit> }

type PortalSession =
    { Vfs: PortalVfsOps
      mutable ClipboardMime: string
      mutable ClipboardData: string
      mutable LastUri: string
      mutable RequestsOk: int
      mutable RequestsErr: int }

type SystemLinuxSession =
    { Store: Store
      CompartmentId: string
      mutable Heartbeats: int
      mutable LastHeartbeatSeq: int
      mutable LastVerb: string
      mutable RequestsOk: int
      mutable RequestsErr: int }

let private jsonEscLocal (s: string) : string =
    let n = s.Length
    let mutable out = ""
    let mutable i = 0
    while i < n do
        let ch = s.[i]
        let c = int ch
        if ch = '"' then out <- out + "\\\""
        elif ch = '\\' then out <- out + "\\\\"
        elif ch = '\n' then out <- out + "\\n"
        elif ch = '\r' then out <- out + "\\r"
        elif ch = '\t' then out <- out + "\\t"
        elif c < 32 || c = 127 then out <- out + "?"
        else out <- out + string ch
        i <- i + 1
    out

let private kvFind (kv: (string * string)[]) (key: string) : string option =
    let mutable found = None
    let mutable i = 0
    while i < kv.Length && Option.isNone found do
        let (k, v) = kv.[i]
        if k = key then found <- Some v
        i <- i + 1
    found

let private kvHasOnlyKeys (kv: (string * string)[]) (allowed: string[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < kv.Length do
        let (k, _) = kv.[i]
        if not (stringArrayContains allowed k) then ok <- false
        i <- i + 1
    ok

let private asciiToBytesLocal (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- byte (int s.[i] &&& 0xFF)
        i <- i + 1
    out

let private bytesToJsonText (buf: byte[]) : LrResult<string> =
    let n = buf.Length
    let chars = Array.zeroCreate<char> n
    let mutable i = 0
    let mutable ok = true
    while ok && i < n do
        let b = int buf.[i] &&& 0xFF
        if b = 0 || b = 127 || b >= 128 then ok <- false
        elif b < 32 && b <> 9 && b <> 10 && b <> 13 then ok <- false
        else chars.[i] <- char b
        i <- i + 1
    if ok then Ok (System.String(chars))
    else Err "binary_content"

let private hasCtlChars (s: string) (allowWs: bool) : bool =
    let n = s.Length
    let mutable bad = false
    let mutable i = 0
    while not bad && i < n do
        let c = int s.[i]
        if c = 0 || c = 127 || c >= 128 then bad <- true
        elif c < 32 then
            if not (allowWs && (c = 9 || c = 10 || c = 13)) then bad <- true
        i <- i + 1
    bad

let validatePortalRelPath (path: string) : bool =
    let n = path.Length
    if n = 0 || n > 4096 || path.[0] = '/' || hasCtlChars path false then false
    else
        let mutable ok = true
        let mutable segStart = 0
        let mutable i = 0
        while ok && i <= n do
            let isEnd = (i = n)
            let ch = if isEnd then '/' else path.[i]
            if ch = '\\' then ok <- false
            elif ch = '/' then
                let segLen = i - segStart
                if segLen = 0 then ok <- false
                elif segLen = 2 && path.[segStart] = '.' && path.[segStart + 1] = '.' then ok <- false
                elif segLen = 1 && path.[segStart] = '.' then ok <- false
                segStart <- i + 1
            i <- i + 1
        ok

let validatePortalDefaultName (name: string) : bool =
    let n = name.Length
    if n = 0 || n > 255 || hasCtlChars name false || name = "." || name = ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            if name.[i] = '/' || name.[i] = '\\' then ok <- false
            i <- i + 1
        ok

let validatePortalUri (uri: string) : bool =
    let n = uri.Length
    if n = 0 || n > 2048 then false
    else
        let schemeLen =
            if startsWith uri "http://" then 7
            elif startsWith uri "https://" then 8
            else 0
        if schemeLen = 0 || n <= schemeLen then false
        else
            let first = uri.[schemeLen]
            if first = '/' || first = '?' || first = '#' || first = '@' then false
            else
                let mutable ok = true
                let mutable i = 0
                while ok && i < n do
                    let c = int uri.[i]
                    if c < 0x21 || c >= 0x7F then ok <- false
                    elif c = 96 || c = 36 || c = 59 || c = 124 || c = 60 || c = 62
                         || c = 34 || c = 39 || c = 92 || c = 40 || c = 41
                         || c = 123 || c = 125 then ok <- false
                    i <- i + 1
                ok

let createPortalSession (vfs: PortalVfsOps) : PortalSession =
    { Vfs = vfs
      ClipboardMime = "text/plain"
      ClipboardData = ""
      LastUri = ""
      RequestsOk = 0
      RequestsErr = 0 }

let private portalOk (sess: PortalSession) (json: string) : bool * string =
    sess.RequestsOk <- sess.RequestsOk + 1
    (true, json)

let private portalErr (sess: PortalSession) (reason: string) : bool * string =
    sess.RequestsErr <- sess.RequestsErr + 1
    (false, reason)

let private formatJsonStringArray (items: string[]) : string =
    let mutable acc = "["
    let mutable i = 0
    while i < items.Length do
        if i > 0 then acc <- acc + ","
        acc <- acc + "\"" + jsonEscLocal items.[i] + "\""
        i <- i + 1
    acc + "]"

let handlePortalRequest (sess: PortalSession) (msgType: uint16) (kv: (string * string)[]) : bool * string =
    if msgType = 0x0101us then // RBT_CTL_PORTAL_FILE_OPEN (open / read / list)
        if not (sess.Vfs.IsLive ()) then portalErr sess "revoked"
        elif not (kvHasOnlyKeys kv [| "title"; "default_name"; "path"; "op" |]) then portalErr sess "unexpected_key"
        else
            match kvFind kv "title" with
            | Some t when t.Length > 255 || hasCtlChars t false -> portalErr sess "invalid_title"
            | _ ->
                match kvFind kv "path" with
                | Some path ->
                    let op = match kvFind kv "op" with Some o -> o | None -> "open"
                    let isRootList = (op = "list" && (path = "" || path = "."))
                    if not isRootList && not (validatePortalRelPath path) then
                        portalErr sess "invalid_path"
                    elif op = "list" then
                        let target = if isRootList then "" else path
                        match sess.Vfs.ListDir target with
                        | Ok entries ->
                            portalOk sess ("{\"ok\":true,\"path\":\"" + jsonEscLocal target + "\",\"entries\":" + formatJsonStringArray entries + "}")
                        | Err e -> portalErr sess e
                    elif op = "read" then
                        match sess.Vfs.ReadFile path with
                        | Ok data ->
                            match bytesToJsonText data with
                            | Ok text ->
                                portalOk sess ("{\"ok\":true,\"path\":\"" + jsonEscLocal path + "\",\"bytes\":" + intToDecimal data.Length + ",\"data\":\"" + jsonEscLocal text + "\"}")
                            | Err e -> portalErr sess e
                        | Err e -> portalErr sess e
                    elif op = "open" then
                        match sess.Vfs.Stat path with
                        | Ok _ ->
                            portalOk sess ("{\"path\":\"" + jsonEscLocal path + "\"}")
                        | Err e -> portalErr sess e
                    else
                        portalErr sess "invalid_op"
                | None ->
                    match kvFind kv "default_name" with
                    | Some dn ->
                        if not (validatePortalDefaultName dn) then portalErr sess "invalid_default_name"
                        else
                            match sess.Vfs.Stat dn with
                            | Ok _ -> portalOk sess ("{\"path\":\"" + jsonEscLocal dn + "\"}")
                            | Err e -> portalErr sess e
                    | None ->
                        match sess.Vfs.ListDir "" with
                        | Ok entries when entries.Length > 0 ->
                            portalOk sess ("{\"path\":\"" + jsonEscLocal entries.[0] + "\"}")
                        | Ok _ -> portalErr sess "not_found"
                        | Err e -> portalErr sess e
    elif msgType = 0x0102us then // RBT_CTL_PORTAL_FILE_SAVE (save / write)
        if not (sess.Vfs.IsLive ()) then portalErr sess "revoked"
        elif not (sess.Vfs.IsWritable ()) then portalErr sess "read_only"
        elif not (kvHasOnlyKeys kv [| "title"; "default_name"; "path"; "data" |]) then portalErr sess "unexpected_key"
        else
            match kvFind kv "title" with
            | Some t when t.Length > 255 || hasCtlChars t false -> portalErr sess "invalid_title"
            | _ ->
                match kvFind kv "path" with
                | Some path ->
                    if not (validatePortalRelPath path) then portalErr sess "invalid_path"
                    else
                        match kvFind kv "data" with
                        | None -> portalErr sess "missing_data"
                        | Some text ->
                            let bytes = asciiToBytesLocal text
                            match sess.Vfs.WriteFile path bytes with
                            | Ok () ->
                                portalOk sess ("{\"ok\":true,\"path\":\"" + jsonEscLocal path + "\",\"bytes\":" + intToDecimal bytes.Length + "}")
                            | Err e -> portalErr sess e
                | None ->
                    match kvFind kv "default_name" with
                    | Some dn ->
                        if not (validatePortalDefaultName dn) then portalErr sess "invalid_default_name"
                        else portalOk sess ("{\"path\":\"" + jsonEscLocal dn + "\"}")
                    | None -> portalErr sess "missing_default_name"
    elif msgType = 0x0103us then // RBT_CTL_PORTAL_OPEN_URI
        if not (kvHasOnlyKeys kv [| "uri" |]) then portalErr sess "unexpected_key"
        else
            match kvFind kv "uri" with
            | Some uri when validatePortalUri uri ->
                sess.LastUri <- uri
                portalOk sess ("{\"ok\":true,\"uri\":\"" + jsonEscLocal uri + "\"}")
            | _ -> portalErr sess "invalid_uri"
    elif msgType = 0x0104us then // RBT_CTL_PORTAL_CLIPBOARD_GET
        if kv.Length <> 0 then portalErr sess "unexpected_key"
        else
            portalOk sess ("{\"mime\":\"" + jsonEscLocal sess.ClipboardMime + "\",\"data\":\"" + jsonEscLocal sess.ClipboardData + "\"}")
    elif msgType = 0x0105us then // RBT_CTL_PORTAL_CLIPBOARD_SET
        if not (kvHasOnlyKeys kv [| "mime"; "data" |]) then portalErr sess "unexpected_key"
        else
            match kvFind kv "mime", kvFind kv "data" with
            | Some mime, Some data when mime.Length > 0 && mime.Length <= 128 && not (hasCtlChars mime false)
                                        && data.Length <= 262144 && not (hasCtlChars data true) ->
                sess.ClipboardMime <- mime
                sess.ClipboardData <- data
                portalOk sess "{\"ok\":true}"
            | _ -> portalErr sess "invalid_clipboard"
    else
        portalErr sess "bad_msg_type"

let isValidContainerName (s: string) : bool =
    let n = s.Length
    if n < 1 || n > 64 then false
    else
        let c0 = int s.[0]
        if not (isAsciiAlnum c0) && c0 <> 95 then false
        else
            let mutable ok = true
            let mutable i = 0
            while ok && i < n do
                let c = int s.[i]
                if not (isAsciiAlnum c) && c <> 95 && c <> 46 && c <> 45 then ok <- false
                elif i > 0 && c = 46 && s.[i - 1] = '.' then ok <- false
                i <- i + 1
            ok

let isValidNixHash (s: string) : bool =
    let n = s.Length
    if n < 1 || n > 128 || s.[0] = '-' || s.[0] = '.' then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int s.[i]
            if not (isAsciiAlnum c) && c <> 46 && c <> 95 && c <> 45 then ok <- false
            elif i > 0 && c = 46 && s.[i - 1] = '.' then ok <- false
            i <- i + 1
        ok

let isValidTailCount (s: string) : bool =
    let n = s.Length
    if n < 1 || n > 5 then false
    else
        let mutable ok = true
        let mutable v = 0
        let mutable i = 0
        while ok && i < n do
            let c = int s.[i]
            if not (isAsciiDigit c) then ok <- false
            else v <- v * 10 + (c - 48)
            i <- i + 1
        ok && v >= 1 && v <= 10000

let createSystemLinuxSession (store: Store) (compartmentId: string) : SystemLinuxSession =
    { Store = store
      CompartmentId = compartmentId
      Heartbeats = 0
      LastHeartbeatSeq = 0
      LastVerb = ""
      RequestsOk = 0
      RequestsErr = 0 }

let private recordCompartmentEvent (store: Store) (compId: string) (ev: string) : CompartmentSpec option =
    let idx = findCompIndex store compId
    if idx < 0 then None
    else
        let seq = nextSeq store
        let cur = store.Compartments.[idx]
        let updated = { cur with LastEvent = ev }
        store.Compartments.[idx] <- updated
        ignore seq
        Some updated

let private ckOk (sess: SystemLinuxSession) (verb: string) (json: string) : bool * string =
    sess.LastVerb <- verb
    sess.RequestsOk <- sess.RequestsOk + 1
    (true, json)

let private ckErr (sess: SystemLinuxSession) (reason: string) : bool * string =
    sess.RequestsErr <- sess.RequestsErr + 1
    (false, reason)

let handleSystemLinuxRequest (sess: SystemLinuxSession) (msgType: uint16) (kv: (string * string)[]) : bool * string =
    if msgType <> 0x0201us then ckErr sess "bad_msg_type"
    elif not (kvHasOnlyKeys kv [| "verb"; "arg"; "tail" |]) then ckErr sess "unexpected_key"
    else
        match kvFind kv "verb" with
        | None -> ckErr sess "missing_verb"
        | Some verb ->
            let argOpt = kvFind kv "arg"
            let tailOpt = kvFind kv "tail"
            if verb = "health" || verb = "heartbeat" then
                if Option.isSome argOpt || Option.isSome tailOpt then ckErr sess "unexpected_argument"
                else
                    sess.Heartbeats <- sess.Heartbeats + 1
                    sess.LastHeartbeatSeq <- sess.Store.Seq + 1
                    let ev = "heartbeat:" + intToDecimal sess.Heartbeats
                    let compOpt = recordCompartmentEvent sess.Store sess.CompartmentId ev
                    let stateStr = match compOpt with Some c -> stateToString c.State | None -> "unknown"
                    ckOk sess verb
                        ("{\"ok\":true,\"verb\":\"" + verb
                         + "\",\"compartment\":\"" + jsonEscLocal sess.CompartmentId
                         + "\",\"state\":\"" + stateStr
                         + "\",\"heartbeats\":" + intToDecimal sess.Heartbeats + "}")
            elif verb = "status" then
                if Option.isSome argOpt || Option.isSome tailOpt then ckErr sess "unexpected_argument"
                else
                    let compOpt = getCompartment sess.Store sess.CompartmentId
                    match compOpt with
                    | None -> ckErr sess "unknown_compartment"
                    | Some c ->
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"status\",\"compartment\":\"" + jsonEscLocal c.Id
                             + "\",\"mode\":\"" + modeToString c.Mode
                             + "\",\"state\":\"" + stateToString c.State
                             + "\",\"label\":\"" + jsonEscLocal c.Marking.Label
                             + "\",\"heartbeats\":" + intToDecimal sess.Heartbeats
                             + ",\"last_event\":\"" + jsonEscLocal c.LastEvent + "\"}")
            elif verb = "podman-ps" then
                if Option.isSome argOpt || Option.isSome tailOpt then ckErr sess "unexpected_argument"
                else
                    recordCompartmentEvent sess.Store sess.CompartmentId "podman-ps" |> ignore
                    ckOk sess verb "{\"ok\":true,\"verb\":\"podman-ps\",\"argv\":[\"podman\",\"ps\",\"--format\",\"json\"]}"
            elif verb = "podman-logs" then
                match argOpt with
                | Some name when isValidContainerName name ->
                    let tailOk = match tailOpt with None -> true | Some t -> isValidTailCount t
                    if not tailOk then ckErr sess "invalid_tail_count"
                    else
                        let tail = match tailOpt with Some t -> t | None -> "100"
                        recordCompartmentEvent sess.Store sess.CompartmentId ("podman-logs:" + name) |> ignore
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"podman-logs\",\"argv\":[\"podman\",\"logs\",\"--tail\",\"" + tail + "\",\"" + jsonEscLocal name + "\"]}")
                | _ -> ckErr sess "invalid_container_name"
            elif verb = "podman-restart" then
                match argOpt, tailOpt with
                | Some name, None when isValidContainerName name ->
                    recordCompartmentEvent sess.Store sess.CompartmentId ("podman-restart:" + name) |> ignore
                    ckOk sess verb
                        ("{\"ok\":true,\"verb\":\"podman-restart\",\"argv\":[\"podman\",\"restart\",\"" + jsonEscLocal name + "\"]}")
                | _ -> ckErr sess "invalid_container_name"
            elif verb = "podman-nix-fetch" then
                match argOpt, tailOpt with
                | Some hash, None when isValidNixHash hash ->
                    recordCompartmentEvent sess.Store SystemLinuxId ("podman-nix-fetch:" + hash) |> ignore
                    ckOk sess verb
                        ("{\"ok\":true,\"verb\":\"podman-nix-fetch\",\"argv\":[\"podman\",\"pull\",\"" + jsonEscLocal hash + "\"]}")
                | _ -> ckErr sess "invalid_nix_hash"
            elif verb = "flatpak-list" then
                if Option.isSome argOpt || Option.isSome tailOpt then ckErr sess "unexpected_argument"
                else
                    let apps = listFlatpaks sess.Store
                    let ids = Array.init apps.Length (fun i -> apps.[i].AppId)
                    recordCompartmentEvent sess.Store SystemLinuxId "flatpak-list" |> ignore
                    ckOk sess verb
                        ("{\"ok\":true,\"verb\":\"flatpak-list\",\"apps\":" + formatJsonStringArray ids + ",\"argv\":[\"flatpak\",\"list\",\"--app\"]}")
            elif verb = "flatpak-info" then
                match argOpt, tailOpt with
                | Some appId, None when isValidAppId appId ->
                    let idx = findFlatpakIndex sess.Store appId
                    if idx < 0 then ckErr sess "unknown_flatpak_app"
                    else
                        let app = sess.Store.Flatpaks.[idx]
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"flatpak-info\",\"app\":\"" + jsonEscLocal app.AppId
                             + "\",\"runtime\":\"" + jsonEscLocal app.Runtime
                             + "\",\"argv\":[\"flatpak\",\"info\",\"" + jsonEscLocal app.AppId + "\"]}")
                | _ -> ckErr sess "invalid_flatpak_app_id"
            elif verb = "flatpak-run" then
                match argOpt, tailOpt with
                | Some appId, None when isValidAppId appId ->
                    match launchFlatpak sess.Store appId "default" with
                    | Ok _ ->
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"flatpak-run\",\"app\":\"" + jsonEscLocal appId
                             + "\",\"argv\":[\"flatpak\",\"run\",\"" + jsonEscLocal appId + "\"]}")
                    | Err e -> ckErr sess e
                | _ -> ckErr sess "invalid_flatpak_app_id"
            elif verb = "flatpak-search" then
                match argOpt, tailOpt with
                | Some q, None when q.Length > 0 && isValidSearchQuery q ->
                    let matches = searchCatalog sess.Store q
                    let ids = Array.init matches.Length (fun i -> matches.[i].AppId)
                    recordCompartmentEvent sess.Store SystemLinuxId ("flatpak-search:" + q) |> ignore
                    ckOk sess verb
                        ("{\"ok\":true,\"verb\":\"flatpak-search\",\"apps\":" + formatJsonStringArray ids
                         + ",\"argv\":[\"flatpak\",\"search\",\"--\",\"" + jsonEscLocal q + "\"]}")
                | _ -> ckErr sess "invalid_search_query"
            elif verb = "flatpak-install" then
                match argOpt, tailOpt with
                | Some appId, None when isValidAppId appId ->
                    match installFlatpak sess.Store appId with
                    | Ok app ->
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"flatpak-install\",\"app\":\"" + jsonEscLocal app.AppId
                             + "\",\"argv\":[\"flatpak\",\"install\",\"-y\",\"--noninteractive\",\"flathub\",\"" + jsonEscLocal app.AppId + "\"]}")
                    | Err e -> ckErr sess e
                | _ -> ckErr sess "invalid_flatpak_app_id"
            elif verb = "flatpak-uninstall" then
                match argOpt, tailOpt with
                | Some appId, None when isValidAppId appId ->
                    match uninstallFlatpak sess.Store appId with
                    | Ok _ ->
                        ckOk sess verb
                            ("{\"ok\":true,\"verb\":\"flatpak-uninstall\",\"app\":\"" + jsonEscLocal appId
                             + "\",\"argv\":[\"flatpak\",\"uninstall\",\"-y\",\"--noninteractive\",\"" + jsonEscLocal appId + "\"]}")
                    | Err e -> ckErr sess e
                | _ -> ckErr sess "invalid_flatpak_app_id"
            elif verb = "flatpak-update" then
                match tailOpt with
                | Some _ -> ckErr sess "unexpected_argument"
                | None ->
                    let target = match argOpt with Some a -> a | None -> "all"
                    if target <> "all" && not (isValidAppId target) then
                        ckErr sess "invalid_flatpak_app_id"
                    else
                        match updateFlatpak sess.Store target with
                        | Ok _ ->
                            let argvJson =
                                if target = "all" then "[\"flatpak\",\"update\",\"-y\",\"--noninteractive\"]"
                                else "[\"flatpak\",\"update\",\"-y\",\"--noninteractive\",\"" + jsonEscLocal target + "\"]"
                            ckOk sess verb
                                ("{\"ok\":true,\"verb\":\"flatpak-update\",\"app\":\"" + jsonEscLocal target
                                 + "\",\"argv\":" + argvJson + "}")
                        | Err e -> ckErr sess e
            else
                ckErr sess "verb_not_allowed"

// ============================================================================
// Pure Parsers for Real Guest `flatpak` Tab-Delimited Stdout & JSON Envelope
// Zero module-level mutables; standalone under HOST_TEST.
// ============================================================================

let private stripTrailingCr (s: string) : string =
    if s.Length > 0 && s.[s.Length - 1] = '\r' then s.Substring(0, s.Length - 1)
    else s

let private sanitizeTabField (s: string) : string =
    let trimmed = trimSpaces s
    let n = trimmed.Length
    if n = 0 then ""
    else
        let mutable needsFix = false
        let mutable i = 0
        while not needsFix && i < n do
            let c = int trimmed.[i]
            if c < 32 || c = 127 then needsFix <- true
            i <- i + 1
        if not needsFix then trimmed
        else
            let chars = Array.zeroCreate<char> n
            for j = 0 to n - 1 do
                let c = int trimmed.[j]
                chars.[j] <- if c < 32 || c = 127 then ' ' else trimmed.[j]
            trimSpaces (System.String(chars))

let parseFlatpakSearchOutput (stdout: string) : CatalogEntry[] =
    if stdout.Length = 0 then [||]
    else
        let lines = splitOnChar stdout '\n'
        let emptyEntry : CatalogEntry =
            { AppId = ""
              Name = ""
              Origin = "Flathub"
              Category = "Apps"
              Summary = ""
              Version = "latest"
              SizeMb = 0
              Capabilities = [| "wayland"; "portal" |]
              DefaultInstalled = false }
        let buf = Array.create lines.Length emptyEntry
        let mutable count = 0
        for i = 0 to lines.Length - 1 do
            let line = stripTrailingCr lines.[i]
            if line.Length > 0 then
                let cols = splitOnChar line '\t'
                if cols.Length >= 2 then
                    let appId = trimSpaces cols.[0]
                    if isValidAppId appId then
                        let mutable dup = false
                        let mutable j = 0
                        while not dup && j < count do
                            if buf.[j].AppId = appId then dup <- true
                            j <- j + 1
                        if not dup then
                            let nameRaw = sanitizeTabField cols.[1]
                            let summary =
                                if cols.Length >= 3 then sanitizeTabField cols.[2]
                                else ""
                            let verRaw =
                                if cols.Length >= 4 then sanitizeTabField cols.[3]
                                else ""
                            buf.[count] <-
                                { AppId = appId
                                  Name = if nameRaw.Length > 0 then nameRaw else appId
                                  Origin = "Flathub"
                                  Category = "Apps"
                                  Summary = summary
                                  Version = if verRaw.Length > 0 then verRaw else "latest"
                                  SizeMb = 0
                                  Capabilities = [| "wayland"; "portal" |]
                                  DefaultInstalled = false }
                            count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let parseFlatpakListOutput (stdout: string) : FlatpakApp[] =
    if stdout.Length = 0 then [||]
    else
        let lines = splitOnChar stdout '\n'
        let emptyApp : FlatpakApp =
            { AppId = ""
              DisplayName = ""
              Category = "Apps"
              Runtime = "flatpak"
              Profiles = [||] }
        let buf = Array.create lines.Length emptyApp
        let mutable count = 0
        for i = 0 to lines.Length - 1 do
            let line = stripTrailingCr lines.[i]
            if line.Length > 0 then
                let cols = splitOnChar line '\t'
                if cols.Length >= 1 then
                    let appId = trimSpaces cols.[0]
                    if isValidAppId appId then
                        let mutable dup = false
                        let mutable j = 0
                        while not dup && j < count do
                            if buf.[j].AppId = appId then dup <- true
                            j <- j + 1
                        if not dup then
                            let nameRaw =
                                if cols.Length >= 2 then sanitizeTabField cols.[1]
                                else ""
                            let verRaw =
                                if cols.Length >= 3 then sanitizeTabField cols.[2]
                                else ""
                            buf.[count] <-
                                { AppId = appId
                                  DisplayName = if nameRaw.Length > 0 then nameRaw else appId
                                  Category = "Apps"
                                  Runtime = if verRaw.Length > 0 then "flatpak/" + verRaw else "flatpak"
                                  Profiles = [| makeDefaultProfile () |] }
                            count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let extractSystemLinuxJsonString (json: string) (keyName: string) : LrResult<string> =
    let key = "\"" + keyName + "\""
    let kn = key.Length
    let n = json.Length
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i + kn < n do
        let mutable eq = true
        let mutable j = 0
        while eq && j < kn do
            if json.[i + j] <> key.[j] then eq <- false
            j <- j + 1
        if eq then found <- i + kn
        i <- i + 1
    if found < 0 then Err ("missing_" + keyName)
    else
        let mutable p = found
        while p < n && isAsciiWs json.[p] do p <- p + 1
        if p >= n || json.[p] <> ':' then Err "malformed_json"
        else
            p <- p + 1
            while p < n && isAsciiWs json.[p] do p <- p + 1
            if p >= n || json.[p] <> '"' then Err "malformed_json"
            else
                p <- p + 1
                let chars = Array.zeroCreate<char> (n - p)
                let mutable len = 0
                let mutable doneOk = false
                let mutable err = ""
                while not doneOk && err.Length = 0 && p < n do
                    let ch = json.[p]
                    p <- p + 1
                    if ch = '"' then
                        doneOk <- true
                    elif ch = '\\' then
                        if p >= n then
                            err <- "truncated_escape"
                        else
                            let esc = json.[p]
                            p <- p + 1
                            if esc = '"' then chars.[len] <- '"'; len <- len + 1
                            elif esc = '\\' then chars.[len] <- '\\'; len <- len + 1
                            elif esc = '/' then chars.[len] <- '/'; len <- len + 1
                            elif esc = 'n' then chars.[len] <- '\n'; len <- len + 1
                            elif esc = 'r' then chars.[len] <- '\r'; len <- len + 1
                            elif esc = 't' then chars.[len] <- '\t'; len <- len + 1
                            elif esc = 'u' then
                                if p + 4 > n then
                                    err <- "truncated_unicode"
                                else
                                    let h0 = hexVal (int json.[p])
                                    let h1 = hexVal (int json.[p + 1])
                                    let h2 = hexVal (int json.[p + 2])
                                    let h3 = hexVal (int json.[p + 3])
                                    if h0 < 0 || h1 < 0 || h2 < 0 || h3 < 0 then
                                        err <- "invalid_unicode"
                                    else
                                        let code = (h0 <<< 12) ||| (h1 <<< 8) ||| (h2 <<< 4) ||| h3
                                        chars.[len] <- if code >= 32 && code < 127 then char code else ' '
                                        len <- len + 1
                                        p <- p + 4
                            else
                                err <- "invalid_escape"
                    else
                        chars.[len] <- ch
                        len <- len + 1
                if err.Length > 0 then Err err
                elif not doneOk then Err "unterminated_string"
                else Ok (if len = 0 then "" else System.String(Array.sub chars 0 len))

let extractSystemLinuxJsonInt (json: string) (keyName: string) : LrResult<int> =
    let key = "\"" + keyName + "\""
    let kn = key.Length
    let n = json.Length
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i + kn < n do
        let mutable eq = true
        let mutable j = 0
        while eq && j < kn do
            if json.[i + j] <> key.[j] then eq <- false
            j <- j + 1
        if eq then found <- i + kn
        i <- i + 1
    if found < 0 then Err ("missing_" + keyName)
    else
        let mutable p = found
        while p < n && isAsciiWs json.[p] do p <- p + 1
        if p >= n || json.[p] <> ':' then Err "malformed_json"
        else
            p <- p + 1
            while p < n && isAsciiWs json.[p] do p <- p + 1
            let mutable neg = false
            if p < n && json.[p] = '-' then
                neg <- true
                p <- p + 1
            let start = p
            let mutable v = 0
            while p < n && isAsciiDigit (int json.[p]) do
                v <- v * 10 + (int json.[p] - 48)
                p <- p + 1
            if p = start then Err "malformed_int"
            else Ok (if neg then -v else v)

let extractSystemLinuxJsonOutput (json: string) : LrResult<string> =
    extractSystemLinuxJsonString json "output"

let parseSystemLinuxInstallProgress (json: string) : LrResult<string> =
    match extractSystemLinuxJsonInt json "percent" with
    | Err e -> Err e
    | Ok rawPct ->
        match extractSystemLinuxJsonInt json "done" with
        | Err e -> Err e
        | Ok doneFlag ->
            match extractSystemLinuxJsonInt json "exit_code" with
            | Err e -> Err e
            | Ok exitCode ->
                let detail =
                    match extractSystemLinuxJsonString json "detail" with
                    | Ok s -> sanitizeTabField s
                    | Err _ -> ""
                let pct =
                    if rawPct < 0 then 0
                    elif rawPct > 100 then 100
                    else rawPct
                Ok (intToDecimal pct + "\t" + intToDecimal doneFlag + "\t" + intToDecimal exitCode + "\t" + detail)

// LinuxRun/1 podman_build. Only an already scoped project capability is
// consumed here. Project IDs never cross the VM boundary, and the guest
// cannot select a host path, even in its response.
[<Literal>]
let private MaxBuildBytes = 16777216

let private uploadBuildProject (vfs: PortalVfsOps) (send: string -> LrResult<string>) =
    let mutable error = ""
    let mutable total = 0
    let mutable members = 0
    let push op =
        if error = "" then
            match send op with
            | Ok _ -> ()
            | Err reason -> error <- reason
    let upload path (data: byte[]) =
        if data.Length > MaxBuildBytes - total then error <- "project too large"
        else
            total <- total + data.Length
            push ("file:" + path)
            let mutable offset = 0
            while error = "" && offset < data.Length do
                // The RCT1 request ring holds 8 KiB, including JSON.
                let n = min 3584 (data.Length - offset)
                let chars = Array.zeroCreate<char> (n * 2)
                for i = 0 to n - 1 do
                    let value = int data.[offset + i]
                    chars.[2*i] <- hexDigitLower (value >>> 4)
                    chars.[2*i+1] <- hexDigitLower (value &&& 15)
                push ("data:" + System.String(chars))
                offset <- offset + n
    let rec visit (dir: string) =
        match vfs.ListDir dir with
        | Err reason -> error <- reason
        | Ok names ->
            let mutable i = 0
            while error = "" && i < names.Length do
                let name = names.[i]
                let path = if dir = "" then name else dir + "/" + name
                members <- members + 1
                if not (vfs.IsLive ()) then error <- "revoked"
                elif members > 4096 then error <- "project entry limit"
                elif path = "app.elf" || startsWith name "." then ()
                elif not (isValidContainerName name) || path.Length > 250 then error <- "invalid project member"
                else
                    match vfs.Stat path with
                    | Err reason -> error <- reason
                    | Ok (true, _) -> visit path
                    | Ok (false, size) ->
                        if size < 0L || size > int64 (MaxBuildBytes - total) then error <- "project too large"
                        else
                            match vfs.ReadFile path with
                            | Err reason -> error <- reason
                            | Ok data -> upload path data
                i <- i + 1
    visit ""
    if error <> "" then Err error else Ok ()

let private isBuildElf (data: byte[]) =
    let u16 i = int data.[i] ||| (int data.[i+1] <<< 8)
    let small64 i =
        let mutable value = 0L
        for j = 0 to 7 do value <- value ||| (int64 data.[i+j] <<< (8*j))
        if value < 0L || value > int64 data.Length then -1 else int value
    // Require an x86-64 executable with bounded file segments, no dynamic
    // interpreter and no writable executable loads. The loader remains the
    // authority for execution; a build never runs its result.
    if data.Length < 64 || u16 0 <> 0x457f || u16 2 <> 0x464c || u16 4 <> 0x0102
       || data.[6] <> 1uy || u16 16 <> 2 || u16 18 <> 62 || u16 54 <> 56 then false
    else
        let offset = small64 32
        let count = u16 56
        let mutable ok = offset >= 64 && offset + count * 56 <= data.Length
        let mutable executable = false
        let mutable i = 0
        while ok && i < count do
            let p = offset + i * 56
            if u16 (p+2) = 0 then
                if u16 p = 3 then ok <- false
                elif u16 p = 1 then
                    let start = small64 (p+8)
                    let size = small64 (p+32)
                    let flags = int data.[p+4]
                    if start < 0 || size < 0 || start + size > data.Length || flags &&& 3 = 3 then ok <- false
                    elif size > 0 && flags &&& 1 = 1 then executable <- true
            i <- i + 1
        ok && executable

let private receiveBuildElf (vfs: PortalVfsOps) (send: string -> LrResult<string>) (size: int) =
    if size < 64 || size > MaxBuildBytes then Err "invalid artifact size"
    else
        let data = Array.zeroCreate<byte> size
        let mutable offset = 0
        let mutable error = ""
        while offset < size && error = "" do
            match send "read" with
            | Err reason -> error <- reason
            | Ok reply ->
                match extractSystemLinuxJsonOutput reply with
                | Err reason -> error <- reason
                | Ok hex ->
                    let n = min 16384 (size - offset)
                    if hex.Length <> n * 2 then error <- "invalid artifact chunk"
                    else
                        for j = 0 to n - 1 do
                            let hi = hexVal (int hex.[2*j])
                            let lo = hexVal (int hex.[2*j+1])
                            if hi < 0 || lo < 0 then error <- "invalid artifact data"
                            else data.[offset+j] <- byte ((hi <<< 4) ||| lo)
                        offset <- offset + n
        if error <> "" then Err error
        elif not (isBuildElf data) then Err "invalid app.elf"
        elif not (vfs.IsLive () && vfs.IsWritable ()) then Err "project access revoked"
        else vfs.WriteFile "app.elf" data

let buildPodmanProject (openProject: string -> PortalVfsOps option) (connect: unit -> bool)
                       (transact: string -> int64 -> LrResult<string>) (projectId: string) =
    let send op =
        let request = "{\"verb\":\"podman-build\",\"arg\":\"" + op + "\"}"
        match transact request (if op = "run" then 150000L else 15000L) with
        | Ok reply -> Ok reply
        | Err reply ->
            match extractSystemLinuxJsonOutput reply with
            | Ok detail when detail.Length > 0 -> Err detail
            | _ -> Err reply
    if not (isValidContainerName projectId) then Err "invalid project id"
    else
        match openProject projectId with
        | None -> Err "project not granted"
        | Some vfs when not (vfs.IsLive () && vfs.IsWritable ()) -> Err "project not writable"
        | Some _ when not (connect ()) -> Err "System Linux offline"
        | Some vfs ->
            match send "begin" with
            | Err reason -> Err reason
            | Ok _ ->
                let result =
                    match uploadBuildProject vfs send with
                    | Err reason -> Err reason
                    | Ok () ->
                        match send "run" with
                        | Err reason -> Err reason
                        | Ok reply ->
                            match extractSystemLinuxJsonInt reply "size" with
                            | Err reason -> Err reason
                            | Ok size ->
                                match receiveBuildElf vfs send size with
                                | Err reason -> Err reason
                                | Ok () -> Ok ("built\t" + projectId + "\tapp.elf\t" + intToDecimal size)
                match result with
                | Err _ -> send "end" |> ignore
                | Ok _ -> () // Last read releases the guest transaction.
                result

// ============================================================================
// Live operations. LinuxRun/1 and the Machines provider share these, and the
// store changes only after the hypervisor or guest agent has confirmed.
// ============================================================================

type SystemLinuxHook =
    { EnsureConnected: unit -> bool
      Transact: string -> int64 -> LrResult<string>
      OpenBuildProject: string -> PortalVfsOps option
      SetVmRunning: CompartmentSpec -> bool -> bool
      // None means unknown, never stopped. Must not start or wake anything.
      IsVmRunning: CompartmentSpec -> bool option
      // Discards a persistent machine's disk changes. Its worker must be stopped.
      TryRollback: CompartmentSpec -> bool
      ArmInstall: unit -> bool
      TakeInstall: unit -> string option
      CloseWindow: unit -> bool }

// Agent failures are JSON; show the message inside, on one line.
let systemLinuxErrorText (reply: string) : string =
    let detail =
        match extractSystemLinuxJsonOutput reply with
        | Ok text when text.Length > 0 -> text
        | _ ->
            match extractSystemLinuxJsonString reply "error" with
            | Ok text when text.Length > 0 -> text
            | _ -> reply
    let line = sanitizeTabField detail
    if line.Length > 240 then line.Substring(0, 240) else line

let private liveVm (store: Store) (hookOpt: SystemLinuxHook option) (id: string) : LrResult<CompartmentSpec * SystemLinuxHook> =
    match getCompartment store id, hookOpt with
    | None, _ -> Err "compartment not found"
    | Some c, _ when c.Mode = SystemLinux -> Err "cannot control System Linux as a private machine"
    | Some _, None -> Err "cannot reach the virtual machine service"
    | Some c, Some hook -> Ok (c, hook)

// Checks a stored Running with the hypervisor. A machine which has exited is
// stopped here, so a disposable one loses its session and grants. An unknown
// status is an error and leaves the store alone.
let private reconcileVm (store: Store) (hook: SystemLinuxHook) (c: CompartmentSpec) : LrResult<CompartmentSpec> =
    if c.State <> Running then Ok c
    else
        match hook.IsVmRunning c with
        | Some true -> Ok c
        | Some false -> stopCompartment store c.Id
        | None -> Err "VM state could not be confirmed; try again"

// Returns the machine after reconciling it, or as stored if its status is unknown.
let refreshVmState (store: Store) (hookOpt: SystemLinuxHook option) (id: string) : CompartmentSpec option =
    match getCompartment store id, hookOpt with
    | Some c, Some hook when c.Mode <> SystemLinux ->
        match reconcileVm store hook c with
        | Ok live -> Some live
        | Err _ -> Some c
    | found, _ -> found

// A worker can exit while the store still says Running, so reconcile first: a
// new worker must not inherit the old session's grants. If that revoked any, the
// caller asked for a machine which no longer exists and must look again. The
// start is always acknowledged, and is harmless if the worker is running.
let startVm (store: Store) (hookOpt: SystemLinuxHook option) (id: string) : LrResult<CompartmentSpec> =
    match liveVm store hookOpt id with
    | Err e -> Err e
    | Ok (c, hook) ->
        match reconcileVm store hook c with
        | Err e -> Err e
        | Ok live when live.Generation <> c.Generation ->
            Err "VM had exited and its folder access was removed; refresh and try again"
        | Ok live ->
            if hook.SetVmRunning live true then startCompartment store id
            else Err "VM did not start; it may have no disk, or another machine of this kind may be running"

let stopVm (store: Store) (hookOpt: SystemLinuxHook option) (id: string) : LrResult<CompartmentSpec> =
    match liveVm store hookOpt id with
    | Err e -> Err e
    | Ok (c, hook) ->
        if c.State <> Running then Ok c
        elif hook.SetVmRunning c false then stopCompartment store id
        else Err "VM did not stop"

let rollbackVm (store: Store) (hookOpt: SystemLinuxHook option) (id: string) : LrResult<CompartmentSpec> =
    match liveVm store hookOpt id with
    | Err e -> Err e
    | Ok (c, hook) ->
        if c.State = Running && not (hook.SetVmRunning c false) then Err "VM did not stop"
        elif c.Mode = Ephemeral then rollbackCompartment store id
        else
            // The worker is gone even if the disk step then fails.
            if c.State = Running then stopCompartment store id |> ignore
            if hook.TryRollback c then rollbackCompartment store id
            else Err "VM disk was not rolled back"

let private isAppIdInstalled (apps: FlatpakApp[]) (appId: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < apps.Length do
        if apps.[i].AppId = appId then found <- true
        i <- i + 1
    found

// Replaces the cached inventory with what is installed, keeping local profiles.
let refreshFlatpaks (store: Store) (hook: SystemLinuxHook) : LrResult<int> =
    if not (hook.EnsureConnected ()) then Err "System Linux not connected"
    else
        match hook.Transact "{\"verb\":\"flatpak-list\"}" 15000L with
        | Err e -> Err e
        | Ok reply ->
            match extractSystemLinuxJsonOutput reply with
            | Err e -> Err e
            | Ok stdout ->
                let actual = parseFlatpakListOutput stdout
                for i = 0 to actual.Length - 1 do
                    let known = findFlatpakIndex store actual.[i].AppId
                    if known >= 0 then
                        let kept : FlatpakApp = { actual.[i] with Profiles = store.Flatpaks.[known].Profiles }
                        actual.[i] <- kept
                // An app which has gone may come back as a different install.
                let mutable lost = false
                if store.FlatpaksLive then
                    for i = 0 to store.Flatpaks.Length - 1 do
                        if not (isAppIdInstalled actual store.Flatpaks.[i].AppId) then lost <- true
                store.Flatpaks <- actual
                store.FlatpaksLive <- true
                if lost then renewSystemLinux store
                Ok actual.Length

// A live launch reports its process. A named one must also echo its profile: an
// agent too old to know the field would have used the default profile.
let private confirmLaunch (reply: string) (profileId: string) : LrResult<unit> =
    let profileOk =
        if profileId = "default" then true
        else
            match extractSystemLinuxJsonString reply "profile" with
            | Ok used -> used = profileId
            | Err _ -> false
    if not profileOk then Err "System Linux did not confirm the profile"
    else
        match extractSystemLinuxJsonInt reply "pid" with
        | Ok pid when pid > 0 -> Ok ()
        | _ -> Err "System Linux did not confirm the launch"

// The launch is counted only once the agent has started it. An app installed
// since the last refresh may still be run with its default profile.
let launchFlatpakLive (store: Store) (hook: SystemLinuxHook) (appId: string) (profileId: string) : LrResult<string> =
    if not (isValidAppId appId) then Err "invalid flatpak app id"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    else
        let ai = findFlatpakIndex store appId
        let known = ai >= 0 && findProfileIndex store.Flatpaks.[ai] profileId >= 0
        if not known && profileId <> "default" then Err "profile not found"
        elif not (hook.EnsureConnected ()) then Err "System Linux not connected"
        else
            // Both ids are validated and need no JSON escaping.
            let profile = if profileId = "default" then "" else ",\"profile\":\"" + profileId + "\""
            match hook.Transact ("{\"verb\":\"flatpak-run\",\"arg\":\"" + appId + "\"" + profile + "}") 15000L with
            | Err e -> Err e
            | Ok reply ->
                match confirmLaunch reply profileId with
                | Err e -> Err e
                | Ok () ->
                    if known then launchFlatpak store appId profileId |> ignore
                    Ok ("launched\t" + appId + "\t" + profileId)

// Fetches those of ids not cached yet, or every uncached toolchain if ids is
// empty. Each is marked Cached only after its own fetch has succeeded.
let syncNixClosuresLive (store: Store) (hook: SystemLinuxHook) (ids: string[]) : LrResult<string[]> =
    match validateToolchainSelection store.Toolchains ids with
    | Err e -> Err e
    | Ok valid ->
        let pending = Array.create store.Toolchains.Length ""
        let mutable count = 0
        for i = 0 to store.Toolchains.Length - 1 do
            let t = store.Toolchains.[i]
            if t.CacheStatus <> Cached && (valid.Length = 0 || stringArrayContains valid t.Id) then
                pending.[count] <- t.Id
                count <- count + 1
        if count = 0 then Ok [||]
        elif not (hook.EnsureConnected ()) then Err "System Linux not connected"
        else
            let mutable error = ""
            let mutable finished = 0
            while error = "" && finished < count do
                let id = pending.[finished]
                let hash = store.Toolchains.[findToolchainIndex store.Toolchains id].ClosureHash
                match hook.Transact ("{\"verb\":\"podman-nix-fetch\",\"arg\":\"" + hash + "\"}") 180000L with
                | Err e -> error <- id + ": " + systemLinuxErrorText e
                | Ok _ ->
                    match syncNixClosures store [| id |] with
                    | Err e -> error <- id + ": " + e
                    | Ok _ -> finished <- finished + 1
            if error <> "" then Err error else Ok (Array.sub pending 0 count)

#if !HOST_TEST
// ============================================================================
// VfsScope.Grant adapter for PortalSession (live kernel / non-HOST_TEST)
// ============================================================================

let private mapVfsScopeErrText (e: VfsScope.ScopeError) : string =
    match e with
    | VfsScope.Revoked -> "revoked"
    | VfsScope.InvalidPath -> "invalid_path"
    | VfsScope.Denied -> "denied"
    | VfsScope.QuotaExceeded -> "quota_exceeded"
    | VfsScope.EntryLimitExceeded -> "entry_limit_exceeded"
    | VfsScope.NotFound -> "not_found"
    | VfsScope.AlreadyExists -> "already_exists"
    | VfsScope.IsDirectory -> "is_directory"
    | VfsScope.NotDirectory -> "not_directory"
    | VfsScope.NotEmpty -> "not_empty"
    | VfsScope.BackendError -> "io_error"

let createPortalVfsFromScope (grant: VfsScope.Grant) : PortalVfsOps =
    { IsLive = fun () -> VfsScope.isLive grant
      IsWritable = fun () -> VfsScope.grantRights grant = VfsScope.ReadWrite
      Stat = fun path ->
          match VfsScope.stat grant path with
          | VfsScope.Ok s ->
              let isDir = match s.Kind with VfsScope.Dir -> true | VfsScope.File -> false
              Ok (isDir, s.Size)
          | VfsScope.Err e -> Err (mapVfsScopeErrText e)
      ListDir = fun path ->
          match VfsScope.list grant path with
          | VfsScope.Ok entries -> Ok (Array.init entries.Length (fun i -> entries.[i].Name))
          | VfsScope.Err e -> Err (mapVfsScopeErrText e)
      ReadFile = fun path ->
          match VfsScope.read grant path with
          | VfsScope.Ok data -> Ok data
          | VfsScope.Err e -> Err (mapVfsScopeErrText e)
      WriteFile = fun path data ->
          match VfsScope.write grant path data with
          | VfsScope.Ok () -> Ok ()
          | VfsScope.Err e -> Err (mapVfsScopeErrText e) }
// ============================================================================
// CapRpc "LinuxRun/1" Service Factory
// ============================================================================

let private rpcErr (msg: string) : CapRpc.Value =
    if startsWith msg "cannot " || startsWith msg "System Linux" || msg = "force_ssd cannot be disabled" then
        CapRpc.Error CapRpc.denied
    elif startsWith msg "VM " then
        CapRpc.Error CapRpc.closed
    elif msg = "unknown command" then
        CapRpc.Error CapRpc.unknown
    else
        CapRpc.Error CapRpc.badType

let private runTextArg (store: Store) (allowMutate: bool) (op: string) (arg: CapRpc.Value) : CapRpc.Value =
    if not allowMutate then CapRpc.Error CapRpc.denied
    else
        match arg with
        | CapRpc.Text payload ->
            let fullLine = if payload.Length = 0 then op else op + "\t" + payload
            match dispatch store fullLine with
            | Ok raw -> CapRpc.Text (clampRpcText raw)
            | Err e -> rpcErr e
        | _ -> CapRpc.Error CapRpc.badType

let private jsonEscapeStr (s: string) : string =
    let mutable extra = 0
    for i = 0 to s.Length - 1 do
        let c = s.[i]
        if c = '"' || c = '\\' || c = '\n' || c = '\r' || c = '\t' then extra <- extra + 1
    if extra = 0 then s
    else
        let out = Array.zeroCreate<char> (s.Length + extra)
        let mutable w = 0
        for i = 0 to s.Length - 1 do
            let c = s.[i]
            if c = '"' then out.[w] <- '\\'; out.[w + 1] <- '"'; w <- w + 2
            elif c = '\\' then out.[w] <- '\\'; out.[w + 1] <- '\\'; w <- w + 2
            elif c = '\n' then out.[w] <- '\\'; out.[w + 1] <- 'n'; w <- w + 2
            elif c = '\r' then out.[w] <- '\\'; out.[w + 1] <- 'r'; w <- w + 2
            elif c = '\t' then out.[w] <- '\\'; out.[w + 1] <- 't'; w <- w + 2
            else out.[w] <- c; w <- w + 1
        System.String(out)

let private formatCatalogLineInstalled (e: CatalogEntry) (installed: bool) : string =
    let inst = if installed then "1" else "0"
    let caps = if e.Capabilities.Length = 0 then "-" else joinWith "," e.Capabilities
    e.AppId
    + "\t" + e.Name
    + "\t" + e.Origin
    + "\t" + e.Category
    + "\t" + e.Version
    + "\t" + intToDecimal e.SizeMb
    + "\t" + inst
    + "\t" + caps
    + "\t" + e.Summary

let private runSystemLinuxOp (store: Store) (hook: SystemLinuxHook) (op: string) (payload: string) : LrResult<string> =
    if not (hook.EnsureConnected ()) then Err "System Linux not connected"
    else
        let runArg = if payload.Length = 0 then "" else (splitOnChar payload '\t').[0]
        match op with
        | "store_search" ->
            if not (isValidSearchQuery payload) then Err "invalid search query"
            else
                let req = "{\"verb\":\"flatpak-search\",\"arg\":\"" + jsonEscapeStr payload + "\"}"
                match hook.Transact req 30000L with
                | Err e -> Err e
                | Ok rawJson ->
                    match extractSystemLinuxJsonOutput rawJson with
                    | Err e -> Err e
                    | Ok stdout ->
                        let entries = parseFlatpakSearchOutput stdout
                        let installed =
                            match hook.Transact "{\"verb\":\"flatpak-list\"}" 15000L with
                            | Ok lj ->
                                match extractSystemLinuxJsonOutput lj with
                                | Ok lout -> parseFlatpakListOutput lout
                                | Err _ -> [||]
                            | Err _ -> [||]
                        let lines = Array.create entries.Length ""
                        for i = 0 to entries.Length - 1 do
                            let e = entries.[i]
                            lines.[i] <- formatCatalogLineInstalled e (isAppIdInstalled installed e.AppId)
                        Ok (joinWith "\n" lines)
        | "list_flatpaks" ->
            match refreshFlatpaks store hook with
            | Err e -> Err e
            | Ok _ -> dispatchArgs store "list_flatpaks" [||]
        | "sync_nix_closures" ->
            let ids = if payload = "all" then [||] else parseCsvList payload
            match syncNixClosuresLive store hook ids with
            | Err e -> Err e
            | Ok synced ->
                Ok ("synced\t" + intToDecimal synced.Length + "\t"
                    + (if synced.Length = 0 then "-" else joinWith "," synced))
        | "store_install" ->
            if runArg.Length = 0 then Err "expected appId"
            else
                let req = "{\"verb\":\"flatpak-install\",\"arg\":\"" + jsonEscapeStr runArg + "\"}"
                match hook.Transact req 180000L with
                | Err e -> Err e
                | Ok _ -> Ok ("installed\t" + runArg + "\t" + runArg)
        | "store_install_start" ->
            if runArg.Length = 0 || not (isValidAppId runArg) then Err "invalid appId"
            elif not (hook.ArmInstall ()) then Err "System Linux progress unavailable"
            else
                let req = "{\"verb\":\"flatpak-install-start\",\"arg\":\"" + jsonEscapeStr runArg + "\"}"
                match hook.Transact req 15000L with
                | Err e -> Err e
                | Ok json ->
                    match extractSystemLinuxJsonInt json "progress_type" with
                    | Ok 0x0202 -> Ok ("started\t" + runArg)
                    | _ -> Err "System Linux agent lacks progress events"
        | "store_uninstall" ->
            if runArg.Length = 0 then Err "expected appId"
            else
                let req = "{\"verb\":\"flatpak-uninstall\",\"arg\":\"" + jsonEscapeStr runArg + "\"}"
                match hook.Transact req 30000L with
                | Err e -> Err e
                | Ok _ ->
                    // Drops its profiles and every handle to them, if it was known.
                    uninstallFlatpak store runArg |> ignore
                    Ok ("uninstalled\t" + runArg)
        | "store_update" ->
            match hook.Transact "{\"verb\":\"flatpak-update\"}" 180000L with
            | Err e -> Err e
            | Ok rawJson ->
                match extractSystemLinuxJsonOutput rawJson with
                | Ok out -> Ok (if out.Length > 0 then out else "update ok")
                | Err _ -> Ok "update ok"
        | "flatpak_run"
        | "launch_flatpak" ->
            let cols = splitOnChar payload '\t'
            if runArg.Length = 0 || cols.Length > 2 then Err "expected appId [profileId]"
            else launchFlatpakLive store hook runArg (if cols.Length = 2 then cols.[1] else "default")
        | "system_linux_health" ->
            match hook.Transact "{\"verb\":\"health\"}" 15000L with
            | Err e -> Err e
            | Ok rawJson ->
                match extractSystemLinuxJsonOutput rawJson with
                | Ok out -> Ok (if out.Length > 0 then out else "ok")
                | Err _ -> Ok "ok"
        | _ -> Err "unknown System Linux op"

let private runTextArgHook (store: Store) (allowMutate: bool) (hookOpt: SystemLinuxHook option) (op: string) (arg: CapRpc.Value) : CapRpc.Value =
    if not allowMutate then CapRpc.Error CapRpc.denied
    else
        match arg with
        | CapRpc.Text payload ->
            match hookOpt with
            | _ when op = "start" || op = "stop" || op = "rollback" ->
                let result =
                    if op = "start" then startVm store hookOpt payload
                    elif op = "stop" then stopVm store hookOpt payload
                    else rollbackVm store hookOpt payload
                match result with
                | Ok c -> CapRpc.Text (clampRpcText (formatCompartmentLine c))
                | Err e -> rpcErr e
            | Some hook when op = "store_install_progress" ->
                match hook.TakeInstall () with
                | None -> CapRpc.Error CapRpc.closed
                | Some json ->
                    match parseSystemLinuxInstallProgress json with
                    | Ok row -> CapRpc.Text row
                    | Err e -> rpcErr e
            | Some hook when op = "store_search" || op = "store_install" || op = "store_install_start" || op = "store_uninstall" || op = "store_update" || op = "flatpak_run" || op = "launch_flatpak" || op = "sync_nix_closures" ->
                match runSystemLinuxOp store hook op payload with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Err e -> rpcErr e
            | _ ->
                let fullLine = if payload.Length = 0 then op else op + "\t" + payload
                match dispatch store fullLine with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Err e -> rpcErr e
        | _ -> CapRpc.Error CapRpc.badType

let createServiceWithSystemLinux (store: Store) (allowMutate: bool) (hookOpt: SystemLinuxHook option) : CapRpc.Value =
    CapRpc.service "LinuxRun/1" [|
        CapRpc.methodOf 2 "list" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match dispatchArgs store "list" [||] with
            | Ok raw -> CapRpc.Text (clampRpcText raw)
            | Err e -> rpcErr e)
        CapRpc.methodOf 3 "create_persistent" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "create_persistent")
        CapRpc.methodOf 4 "create_ephemeral" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "create_ephemeral")
        CapRpc.methodOf 5 "start" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "start")
        CapRpc.methodOf 6 "stop" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "stop")
        CapRpc.methodOf 7 "rollback" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "rollback")
        CapRpc.methodOf 8 "delete" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "delete")
        CapRpc.methodOf 9 "set_toolchains" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "set_toolchains")
        CapRpc.methodOf 10 "set_net" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "set_net")
        CapRpc.methodOf 11 "set_marking" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "set_marking")
        CapRpc.methodOf 12 "grant_vfs" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "grant_vfs")
        CapRpc.methodOf 13 "revoke_vfs" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "revoke_vfs")
        CapRpc.methodOf 14 "list_toolchains" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match dispatchArgs store "list_toolchains" [||] with
            | Ok raw -> CapRpc.Text (clampRpcText raw)
            | Err e -> rpcErr e)
        CapRpc.methodOf 15 "list_flatpaks" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match hookOpt with
            | Some hook ->
                match runSystemLinuxOp store hook "list_flatpaks" "" with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Err e -> rpcErr e
            | None ->
                match dispatchArgs store "list_flatpaks" [||] with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Err e -> rpcErr e)
        CapRpc.methodOf 16 "launch_flatpak" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "launch_flatpak")
        CapRpc.methodOf 17 "new_flatpak_profile" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "new_flatpak_profile")
        CapRpc.methodOf 18 "reset_flatpak_profile" CapRpc.textKind CapRpc.textKind (runTextArg store allowMutate "reset_flatpak_profile")
        CapRpc.methodOf 19 "sync_nix_closures" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "sync_nix_closures")
        CapRpc.methodOf 20 "store_search" CapRpc.textKind CapRpc.textKind (runTextArgHook store true hookOpt "store_search")
        CapRpc.methodOf 21 "store_install" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "store_install")
        CapRpc.methodOf 22 "store_uninstall" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "store_uninstall")
        CapRpc.methodOf 23 "store_update" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "store_update")
        CapRpc.methodOf 24 "flatpak_run" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "flatpak_run")
        CapRpc.methodOf 25 "store_install_start" CapRpc.textKind CapRpc.textKind (runTextArgHook store allowMutate hookOpt "store_install_start")
        CapRpc.methodOf 26 "store_install_progress" CapRpc.emptyKind CapRpc.textKind (fun _ -> runTextArgHook store allowMutate hookOpt "store_install_progress" (CapRpc.Text ""))
        CapRpc.methodOf 27 "system_linux_health" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match hookOpt with
            | Some hook ->
                match runSystemLinuxOp store hook "system_linux_health" "" with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Err e -> rpcErr e
            | None -> CapRpc.Text "offline")
        CapRpc.methodOf 28 "close_window" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            if not allowMutate then CapRpc.Error CapRpc.denied
            else
                match hookOpt with
                | Some hook ->
                    if hook.CloseWindow () then CapRpc.Text "closed"
                    else CapRpc.Text "no-window"
                | None -> CapRpc.Text "offline")
        CapRpc.methodOf 29 "podman_build" CapRpc.textKind CapRpc.textKind (fun arg ->
            if not allowMutate then CapRpc.Error CapRpc.denied
            else
                match hookOpt, arg with
                | None, _ -> CapRpc.Text "failed\tSystem Linux offline"
                | Some hook, CapRpc.Text id ->
                    match buildPodmanProject hook.OpenBuildProject hook.EnsureConnected hook.Transact id with
                    | Ok row -> CapRpc.Text row
                    | Err reason -> CapRpc.Text (clampRpcText ("failed\t" + sanitizeTabField reason))
                | _ -> CapRpc.Error CapRpc.badType)
    |]

let createService (store: Store) (allowMutate: bool) : CapRpc.Value =
    createServiceWithSystemLinux store allowMutate None

// ============================================================================
// Non-blocking multi-client CapRpc "LinuxRun/1" server for profiles-provider.
// Uses the exact CapRpc 4-word wire frame [method<<8|kind, target, lo, hi] and
// frozen text buffers. Only SendEndpoint/RecvEndpoint handles cross processes;
// the Store lives strictly inside the owning provider process.
// ============================================================================

type RpcClient =
    { Provider: ProcIdentity
      Channel: CapRpc.Channel }

type RpcLane =
    { Channel: CapRpc.Channel
      mutable Closed: bool }

type RpcServer =
    { Provider: ProcIdentity
      Store: Store
      AllowMutate: bool
      Service: CapRpc.Value
      mutable Installer: RecvEndpoint
      Lanes: ResizeArray<RpcLane> }

let emptyRpcClient : RpcClient =
    { Provider = 0L<procidentity>
      Channel = { Send = 0L<sendendpoint>; Receive = 0L<recvendpoint> } }

let rpcClientAvailable (c: RpcClient) : bool =
    int64 c.Provider <> 0L && int64 c.Channel.Send <> 0L && int64 c.Channel.Receive <> 0L

let closeRpcClient (c: RpcClient) =
    if int64 c.Channel.Send <> 0L then endpointCloseSend c.Channel.Send |> ignore
    if int64 c.Channel.Receive <> 0L then endpointCloseRecv c.Channel.Receive |> ignore

let moveRpcClient (c: RpcClient) (dest: ProcIdentity) : RpcClient =
    if not (rpcClientAvailable c) then emptyRpcClient
    else
        let tx = endpointMoveSend c.Channel.Send dest false
        let rx = endpointMoveRecv c.Channel.Receive dest false
        if int64 tx <> 0L && int64 rx <> 0L then
            { Provider = c.Provider; Channel = { Send = tx; Receive = rx } }
        else
            closeRpcClient c
            emptyRpcClient

let private closeRpcLane (lane: RpcLane) =
    if not lane.Closed then
        lane.Closed <- true
        if int64 lane.Channel.Send <> 0L then endpointCloseSend lane.Channel.Send |> ignore
        if int64 lane.Channel.Receive <> 0L then endpointCloseRecv lane.Channel.Receive |> ignore

let createRpcServerWithSystemLinux (provider: ProcIdentity) (store: Store) (allowMutate: bool) (hookOpt: SystemLinuxHook option) : RpcServer =
    { Provider = provider
      Store = store
      AllowMutate = allowMutate
      Service = createServiceWithSystemLinux store allowMutate hookOpt
      Installer = 0L<recvendpoint>
      Lanes = ResizeArray<RpcLane>() }

let createRpcServer (provider: ProcIdentity) (store: Store) (allowMutate: bool) : RpcServer =
    createRpcServerWithSystemLinux provider store allowMutate None

let mintRpcClient (srv: RpcServer) : RpcClient =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 16
    let struct (respCtl, respTx, respRx) = endpointCreate 16
    if int64 reqTx = 0L || int64 respTx = 0L then
        if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
        if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
        emptyRpcClient
    else
        srv.Lanes.Add { Channel = { Send = respTx; Receive = reqRx }; Closed = false }
        { Provider = srv.Provider; Channel = { Send = reqTx; Receive = respRx } }

let closeRpcServer (srv: RpcServer) =
    for i = 0 to srv.Lanes.Count - 1 do
        closeRpcLane srv.Lanes.[i]

let private sendRpcText (tx: SendEndpoint) (kindTag: int) (text: string) (extra: int) : bool =
    let n = strByteLen text
    let h = if n > 4096<bytes> then 0 else bufAllocPrivate n
    if h = 0 then false
    else
        strCopyBytes text (bufAddrPtr h) n |> ignore
        let grant = bufFreeze h
        if grant = noFrozenBuf then
            bufRelease h
            false
        else
            let sent = bufFrozenSend4 tx kindTag 0 grant extra
            bufFrozenRelease grant
            sent

let private sendRpcReply (tx: SendEndpoint) (value: CapRpc.Value) : bool =
    match value with
    | CapRpc.Empty -> endpointTrySend4 tx CapRpc.emptyKind 0 0 0 = 1
    | CapRpc.Word w -> endpointTrySend4 tx CapRpc.wordKind 0 (int w) (int (w >>> 32)) = 1
    | CapRpc.Text s -> sendRpcText tx CapRpc.textKind s 0
    | CapRpc.Description s ->
        sendRpcText tx 5 s.Name (s.Id ||| (s.Input <<< 16) ||| (s.Output <<< 24))
    | CapRpc.Error code -> endpointTrySend4 tx 6 0 code 0 = 1
    | CapRpc.Bytes b ->
        let ok = bufFrozenSend4 tx CapRpc.bytesKind 0 b 0
        bufFrozenRelease b
        ok
    | _ -> endpointTrySend4 tx 6 0 CapRpc.badType 0 = 1

let private decodeRpcArg (rx: RecvEndpoint) (tag: int) (lo: int) (hi: int) : CapRpc.Value * FrozenBuf =
    let k = tag &&& 255
    if k = CapRpc.emptyKind then CapRpc.Empty, noFrozenBuf
    elif k = CapRpc.wordKind then
        CapRpc.Word ((int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL)), noFrozenBuf
    elif k = CapRpc.textKind then
        let b = bufFrozenReceive rx lo
        if b = noFrozenBuf then CapRpc.Error CapRpc.badType, noFrozenBuf
        else
            match bufFrozenText b with
            | Some s -> CapRpc.Text s, b
            | None -> CapRpc.Error CapRpc.badType, b
    elif k = CapRpc.bytesKind then
        let b = bufFrozenReceive rx lo
        if b = noFrozenBuf then CapRpc.Error CapRpc.badType, noFrozenBuf
        else CapRpc.Bytes b, b
    else CapRpc.Error CapRpc.badType, noFrozenBuf

let private serveRpcLaneOnce (srv: RpcServer) (lane: RpcLane) : bool =
    if lane.Closed then false
    elif endpointReceiverForSend lane.Channel.Send <= 0 then
        closeRpcLane lane
        false
    else
        let tag = trySync (endpointRecvEvent lane.Channel.Receive)
        if tag = NOT_READY then false
        elif tag < 0 then
            closeRpcLane lane
            true
        else
            let struct (status, target, lo, hi) = endpointTryRead3 lane.Channel.Receive
            if status <> 1 then
                closeRpcLane lane
                true
            else
                let op = tag >>> 8
                let id = op &&& 65535
                let arg, heldBuf = decodeRpcArg lane.Channel.Receive tag lo hi
                let shouldClose = id = 1 && target = 0
                let reply =
                    if shouldClose then CapRpc.Empty
                    elif target <> 0 || op <> id then CapRpc.Error CapRpc.unknown
                    elif CapRpc.kind arg = 6 then arg
                    elif id = 25 && int64 srv.Installer <> 0L then CapRpc.Error CapRpc.exhausted
                    elif id = 26 && srv.Installer <> lane.Channel.Receive then CapRpc.Error CapRpc.denied
                    else
                        let result = CapRpc.invoke srv.Service id arg
                        match id, result with
                        | 25, CapRpc.Text _ -> srv.Installer <- lane.Channel.Receive
                        | 26, CapRpc.Text row ->
                            let cols = splitOnChar row '\t'
                            if cols.Length < 2 || cols.[1] <> "0" then srv.Installer <- 0L<recvendpoint>
                        | 26, _ -> srv.Installer <- 0L<recvendpoint>
                        | _ -> ()
                        result
                if heldBuf <> noFrozenBuf then bufFrozenRelease heldBuf
                if shouldClose then
                    closeRpcLane lane
                elif not (sendRpcReply lane.Channel.Send reply) then
                    closeRpcLane lane
                true

let addRpcRequests (srv: RpcServer) (events: ResizeArray<Event>) =
    for i = 0 to srv.Lanes.Count - 1 do
        let lane = srv.Lanes.[i]
        if not lane.Closed then
            events.Add(Wrap(EndpointReadable lane.Channel.Receive, fun _ ->
                serveRpcLaneOnce srv lane |> ignore
                if lane.Closed && srv.Installer = lane.Channel.Receive then srv.Installer <- 0L<recvendpoint>
                if lane.Closed then 1 else 0))
#endif
