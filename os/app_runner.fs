module AppRunner

// ============================================================================
// App / Profile / AppRunner — Generic Runner-Agnostic Capability Layer
//
// Three-layer separation:
//   1. AppManifest  — immutable declaration of an installed app (single install
//                     per AppId), its RunnerKind, artifact reference, declared
//                     capability ceiling, and (for PWAs) strict origin allowlist.
//   2. ProfileSpec  — runner-agnostic per-profile state record: isolated VFS
//                     root, attenuated NetPolicy, granted capability subset,
//                     monotonic Generation counter, and Active flag. Any app
//                     on ANY runner can hold multiple independent profiles.
//   3. LaunchPlan   — concrete capability-projected launch plan produced by
//                     projectLaunch / Registry.resolveLaunch for a runner:
//                       - NativeLaunch       (.rbo / Packages/1)
//                       - FlatpakLaunch      (1 immutable install + isolated
//                                             XDG_* root + VfsScope portal tag
//                                             + enforced server-side marking)
//                       - PwaLaunch          (strict http(s) start URL +
//                                             origin-attenuated Net allowlist
//                                             + isolated storage + minimal chrome)
//                       - Ring3RuntimeLaunch (.NET NativeAOT / BEAM / JVM / WASI)
//
// Heap rule: ZERO module-level mutables and ZERO module-level reference arrays.
// All mutable state lives inside an explicit Registry value from createRegistry.
// Pure F#; compiles identically under `dotnet fsi --define:HOST_TEST` and
// `rbtc --kernel`.
// ============================================================================

type ArResult<'T> =
    | Ok of 'T
    | Err of string

type RunnerKind =
    | Native
    | Flatpak
    | Pwa
    | DotnetAot
    | Beam
    | Jvm
    | Wasi

type AppManifest =
    { AppId: string
      Name: string
      Runner: RunnerKind
      ArtifactRef: string
      DeclaredCaps: string[]
      OriginAllowlist: string[]
      MinimalChrome: bool }

type ProfileSpec =
    { ProfileId: string
      AppId: string
      DisplayName: string
      Generation: int
      VfsRootPath: string
      NetPolicy: string
      GrantedCaps: string[]
      Active: bool }

type LaunchPlan =
    | NativeLaunch of pkgRef: string * profileId: string * gen: int
    | FlatpakLaunch of
        flatpakAppId: string
        * profileId: string
        * xdgVfsRoot: string
        * portalGrantTag: string
        * markingLabel: string
        * markingRgb: uint32
        * forceSsd: bool
    | PwaLaunch of
        startUrl: string
        * allowedOrigins: string[]
        * storageVfsRoot: string
        * minimalChrome: bool
        * profileId: string
        * gen: int
    | Ring3RuntimeLaunch of
        runtimeKind: RunnerKind
        * elfArtifact: string
        * pkgRef: string
        * vfsCapRoot: string
        * profileId: string
        * gen: int

type Registry =
    { mutable Apps: AppManifest[]
      mutable Profiles: ProfileSpec[]
      mutable WipedRoots: string[]
      mutable WipeCount: int
      mutable Seq: int }

// ============================================================================
// Constants (scalar literals only)
// ============================================================================

[<Literal>]
let private MaxApps = 128

[<Literal>]
let private MaxProfilesPerApp = 32

[<Literal>]
let private MaxAppIdLen = 128

[<Literal>]
let private MaxProfileIdLen = 32

[<Literal>]
let private MaxNameLen = 64

[<Literal>]
let private MaxCapLen = 64

[<Literal>]
let private MaxCapsPerApp = 32

[<Literal>]
let private MaxPathLen = 256

[<Literal>]
let private MaxUrlLen = 512

[<Literal>]
let private MaxHostLen = 253

[<Literal>]
let private MaxHostLabelLen = 63

[<Literal>]
let private MaxOrigins = 32

[<Literal>]
let private MaxWindowDim = 16384

[<Literal>]
let private MaxLabelLen = 32

[<Literal>]
let DefaultFlatpakMarkingRgb = 0x2F4858u

[<Literal>]
let private NetPolicyOff = "off"

[<Literal>]
let private NetPolicyFull = "full"

[<Literal>]
let private NetPolicyOriginsPrefix = "origins:"

[<Literal>]
let private PwaIdPrefix = "pwa:"

[<Literal>]
let PwaHostInterface = "PwaHost/1"

type PwaLaunchRequest =
    { AppId: string
      Title: string
      StartUrl: string
      AllowedOrigins: string[]
      StorageVfsRoot: string
      MinimalChrome: bool
      ProfileId: string
      Generation: int
      WinW: int
      WinH: int }

type IPwaHost<'WindowCap, 'ProcId> =
    { HostId: string
      LaunchPwa: PwaLaunchRequest -> 'WindowCap -> 'ProcId
      SupportsMinimalChrome: bool
      SupportsOriginLock: bool }

// ============================================================================
// Pure String & Character Helpers (no System.Text / System.Uri / sprintf)
// ============================================================================

let private isAsciiUpper (c: int) : bool =
    c >= 65 && c <= 90

let private isAsciiLower (c: int) : bool =
    c >= 97 && c <= 122

let private isAsciiAlpha (c: int) : bool =
    isAsciiUpper c || isAsciiLower c

let private isAsciiDigit (c: int) : bool =
    c >= 48 && c <= 57

let private isAsciiHex (c: int) : bool =
    isAsciiDigit c || (c >= 65 && c <= 70) || (c >= 97 && c <= 102)

let private isAsciiAlnum (c: int) : bool =
    isAsciiAlpha c || isAsciiDigit c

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

let private hasWhitespace (s: string) : bool =
    let n = s.Length
    let mutable bad = false
    let mutable i = 0
    while not bad && i < n do
        let c = int s.[i]
        if c = 32 || c = 9 || c = 10 || c = 13 || c = 11 || c = 12 then bad <- true
        i <- i + 1
    bad

let private toLowerAscii (s: string) : string =
    let n = s.Length
    let mutable needsLower = false
    let mutable i = 0
    while not needsLower && i < n do
        if isAsciiUpper (int s.[i]) then needsLower <- true
        i <- i + 1
    if not needsLower then s
    else
        let mutable out = ""
        for j = 0 to n - 1 do
            let c = int s.[j]
            if isAsciiUpper c then out <- out + string (char (c + 32))
            else out <- out + string s.[j]
        out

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

let private containsChar (s: string) (ch: char) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < s.Length do
        if s.[i] = ch then found <- true
        i <- i + 1
    found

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

let private intersectSorted (a: string[]) (b: string[]) : string[] =
    let buf = Array.create (if a.Length < b.Length then a.Length else b.Length) ""
    let mutable count = 0
    for i = 0 to a.Length - 1 do
        if stringArrayContains b a.[i] && not (stringArrayContains (Array.sub buf 0 count) a.[i]) then
            buf.[count] <- a.[i]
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

let private copyStringArray (arr: string[]) : string[] =
    if arr.Length = 0 then [||]
    else Array.sub arr 0 arr.Length

let private copyManifest (m: AppManifest) : AppManifest =
    { AppId = m.AppId
      Name = m.Name
      Runner = m.Runner
      ArtifactRef = m.ArtifactRef
      DeclaredCaps = copyStringArray m.DeclaredCaps
      OriginAllowlist = copyStringArray m.OriginAllowlist
      MinimalChrome = m.MinimalChrome }

let private copyProfile (p: ProfileSpec) : ProfileSpec =
    { ProfileId = p.ProfileId
      AppId = p.AppId
      DisplayName = p.DisplayName
      Generation = p.Generation
      VfsRootPath = p.VfsRootPath
      NetPolicy = p.NetPolicy
      GrantedCaps = copyStringArray p.GrantedCaps
      Active = p.Active }

// ============================================================================
// Runner Helpers
// ============================================================================

let runnerToString (r: RunnerKind) : string =
    match r with
    | Native -> "native"
    | Flatpak -> "flatpak"
    | Pwa -> "pwa"
    | DotnetAot -> "dotnet-aot"
    | Beam -> "beam"
    | Jvm -> "jvm"
    | Wasi -> "wasi"

let isRing3Runtime (r: RunnerKind) : bool =
    match r with
    | DotnetAot | Beam | Jvm | Wasi -> true
    | Native | Flatpak | Pwa -> false

let defaultRuntimeElf (r: RunnerKind) : ArResult<string> =
    match r with
    | DotnetAot -> Ok "/runtimes/dotnet_aot_guest.elf"
    | Beam -> Ok "/runtimes/beam_guest.elf"
    | Jvm -> Ok "/runtimes/jvm_guest.elf"
    | Wasi -> Ok "/runtimes/wasi_guest.elf"
    | Native -> Err "native runner does not use a ring-3 runtime ELF"
    | Flatpak -> Err "flatpak runner does not use a ring-3 runtime ELF"
    | Pwa -> Err "pwa runner does not use a ring-3 runtime ELF"

let flatpakXdgDirs (xdgVfsRoot: string) : string[] =
    [| xdgVfsRoot + "/config"
       xdgVfsRoot + "/data"
       xdgVfsRoot + "/cache"
       xdgVfsRoot + "/state" |]

// ============================================================================
// Strict Input Validation
// ============================================================================

let isValidProfileId (profileId: string) : bool =
    let n = profileId.Length
    if n = 0 || n > MaxProfileIdLen then false
    elif hasControlOrDel profileId then false
    elif not (isAsciiAlnum (int profileId.[0])) then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int profileId.[i]
            let isPunct = c = 45 || c = 95 // '-' or '_'
            if not (isAsciiAlnum c || isPunct) then ok <- false
            i <- i + 1
        ok

let isValidDisplayName (name: string) : bool =
    let n = name.Length
    if n = 0 || n > MaxNameLen then false
    elif hasControlOrDel name then false
    elif name.[0] = '-' || name.[0] = ' ' || name.[n - 1] = ' ' then false
    elif containsSubstr name ".." then false
    else
        let mutable ok = true
        let mutable hasNonSpace = false
        let mutable i = 0
        while ok && i < n do
            let c = int name.[i]
            if isShellMeta c then ok <- false
            if c <> 32 then hasNonSpace <- true
            i <- i + 1
        ok && hasNonSpace

let private makeMarkingLabel (displayName: string) : string =
    let raw = "FLATPAK:" + displayName
    if raw.Length <= MaxLabelLen then raw
    else raw.Substring(0, MaxLabelLen)

// Strict reverse-DNS Flatpak App ID:
//   ^[a-zA-Z][a-zA-Z0-9_-]*(\.[a-zA-Z0-9_-]+){2,}$
let isValidFlatpakAppId (appId: string) : bool =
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

let private isValidHostName (host: string) : bool =
    let n = host.Length
    if n = 0 || n > MaxHostLen then false
    elif host.[0] = '.' || host.[n - 1] = '.' then false
    elif host.[0] = '-' || host.[n - 1] = '-' then false
    elif containsSubstr host ".." then false
    else
        let labels = splitOnChar host '.'
        let mutable ok = true
        let mutable li = 0
        while ok && li < labels.Length do
            let lbl = labels.[li]
            if lbl.Length = 0 || lbl.Length > MaxHostLabelLen then ok <- false
            elif lbl.[0] = '-' || lbl.[lbl.Length - 1] = '-' then ok <- false
            else
                let mutable i = 0
                while ok && i < lbl.Length do
                    let c = int lbl.[i]
                    if not (isAsciiAlnum c || c = 45) then ok <- false
                    i <- i + 1
            li <- li + 1
        ok

let private isValidIpv6Literal (inside: string) : bool =
    let n = inside.Length
    if n = 0 || n > 64 then false
    elif not (containsChar inside ':') then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int inside.[i]
            if not (isAsciiHex c || c = 58 || c = 46) then ok <- false
            i <- i + 1
        ok

let isValidPwaAppId (appId: string) : bool =
    let n = appId.Length
    if n <= PwaIdPrefix.Length || n > MaxAppIdLen then false
    elif hasControlOrDel appId || hasWhitespace appId then false
    elif not (startsWith appId PwaIdPrefix) then false
    else
        let slug = appId.Substring(PwaIdPrefix.Length, n - PwaIdPrefix.Length)
        isValidHostName slug

let private isValidGenericAppId (appId: string) : bool =
    let n = appId.Length
    if n = 0 || n > MaxAppIdLen then false
    elif hasControlOrDel appId || hasWhitespace appId then false
    elif not (isAsciiAlnum (int appId.[0])) then false
    elif containsSubstr appId ".." then false
    elif appId.[n - 1] = '.' || appId.[n - 1] = ':' then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int appId.[i]
            let isPunct = c = 45 || c = 95 || c = 46 || c = 58 // '-' '_' '.' ':'
            if not (isAsciiAlnum c || isPunct) then ok <- false
            i <- i + 1
        ok

let isValidAppIdForRunner (runner: RunnerKind) (appId: string) : bool =
    match runner with
    | Flatpak -> isValidFlatpakAppId appId
    | Pwa -> isValidPwaAppId appId
    | Native | DotnetAot | Beam | Jvm | Wasi -> isValidGenericAppId appId

let isValidVfsRoot (path: string) : bool =
    let n = path.Length
    if n < 2 || n > MaxPathLen then false
    elif hasControlOrDel path then false
    elif path.[0] <> '/' then false
    elif path.[n - 1] = '/' then false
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
            let raw = path.Substring(1, n - 1)
            let segs = splitOnChar raw '/'
            let mutable sOk = true
            let mutable si = 0
            while sOk && si < segs.Length do
                let seg = segs.[si]
                if seg.Length = 0 || seg = "." || seg = ".." then sOk <- false
                si <- si + 1
            sOk

let isValidCapName (cap: string) : bool =
    let n = cap.Length
    if n = 0 || n > MaxCapLen then false
    elif hasControlOrDel cap || hasWhitespace cap then false
    elif not (isAsciiAlpha (int cap.[0])) then false
    elif containsSubstr cap ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int cap.[i]
            let isPunct = c = 45 || c = 46 || c = 47 || c = 58 || c = 95 // '-' '.' '/' ':' '_'
            if not (isAsciiAlnum c || isPunct) then ok <- false
            i <- i + 1
        ok

let private isValidArtifactRefNonUrl (artifactRef: string) : bool =
    let n = artifactRef.Length
    if n = 0 || n > MaxPathLen then false
    elif hasControlOrDel artifactRef || hasWhitespace artifactRef then false
    elif artifactRef.[0] = '-' then false
    elif containsSubstr artifactRef ".." || containsSubstr artifactRef "//" then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int artifactRef.[i]
            if isShellMeta c then ok <- false
            i <- i + 1
        ok

// ============================================================================
// Strict HTTP(S) Origin & URL Parsing (Fail-Closed)
//
// Rejects:
//   - empty / overlong strings
//   - control chars (< 0x20), DEL (>= 0x7F), any ASCII whitespace
//   - backslashes ('\') anywhere (prevents parser-differential authority bypass)
//   - any scheme other than http or https (javascript:, data:, file:, ftp:, ...)
//   - protocol-relative URLs (//evil.com) and relative paths (/inbox)
//   - userinfo in authority (https://good.com@evil.com, user:pass@host)
//   - percent-encoding ('%') inside authority
//   - invalid hosts, malformed ports, port 0 or > 65535
//
// Canonicalizes scheme and host to lowercase and elides default ports (:80 / :443).
// ============================================================================

let private parsePortDigits (portStr: string) : ArResult<int> =
    let n = portStr.Length
    if n = 0 || n > 5 then Err "invalid port"
    else
        let mutable ok = true
        let mutable acc = 0
        let mutable i = 0
        while ok && i < n do
            let c = int portStr.[i]
            if not (isAsciiDigit c) then ok <- false
            else acc <- acc * 10 + (c - 48)
            i <- i + 1
        if not ok || acc < 1 || acc > 65535 then Err "invalid port"
        else Ok acc

let private parseUrlPartsStrict (rawUrl: string) (requireBareOrigin: bool) : ArResult<string> =
    let n = rawUrl.Length
    if n = 0 || n > MaxUrlLen then Err "invalid url length"
    elif hasControlOrDel rawUrl || hasWhitespace rawUrl then Err "url contains control or whitespace"
    elif containsChar rawUrl '\\' then Err "url contains backslash"
    else
        let mutable schemeEnd = -1
        let mutable i = 0
        while schemeEnd < 0 && i < n do
            let ch = rawUrl.[i]
            if ch = ':' then schemeEnd <- i
            elif ch = '/' || ch = '?' || ch = '#' then i <- n
            i <- i + 1
        if schemeEnd <= 0 then Err "missing url scheme"
        else
            let scheme = toLowerAscii (rawUrl.Substring(0, schemeEnd))
            if scheme <> "http" && scheme <> "https" then Err "unsupported url scheme"
            elif schemeEnd + 3 > n then Err "missing authority separator"
            elif rawUrl.[schemeEnd + 1] <> '/' || rawUrl.[schemeEnd + 2] <> '/' then
                Err "missing authority separator"
            else
                let authStart = schemeEnd + 3
                let mutable authEnd = n
                let mutable k = authStart
                while authEnd = n && k < n do
                    let ch = rawUrl.[k]
                    if ch = '/' || ch = '?' || ch = '#' then authEnd <- k
                    k <- k + 1
                if requireBareOrigin && authEnd < n then
                    Err "origin must not include path, query, or fragment"
                elif authEnd <= authStart then
                    Err "missing url authority"
                else
                    let auth = rawUrl.Substring(authStart, authEnd - authStart)
                    if containsChar auth '@' then Err "userinfo not allowed in url"
                    elif containsChar auth '%' then Err "percent-encoding not allowed in authority"
                    else
                        let mutable hostRes = Err "invalid host"
                        let mutable portRes = Ok 0
                        if auth.[0] = '[' then
                            let mutable closeIdx = -1
                            let mutable bi = 1
                            while closeIdx < 0 && bi < auth.Length do
                                if auth.[bi] = ']' then closeIdx <- bi
                                bi <- bi + 1
                            if closeIdx <= 1 then
                                hostRes <- Err "malformed ipv6 literal"
                            else
                                let inside = auth.Substring(1, closeIdx - 1)
                                if not (isValidIpv6Literal inside) then
                                    hostRes <- Err "malformed ipv6 literal"
                                else
                                    hostRes <- Ok ("[" + toLowerAscii inside + "]")
                                    if closeIdx + 1 < auth.Length then
                                        if auth.[closeIdx + 1] <> ':' then
                                            portRes <- Err "invalid authority suffix"
                                        else
                                            let pStr = auth.Substring(closeIdx + 2, auth.Length - (closeIdx + 2))
                                            portRes <- parsePortDigits pStr
                        else
                            let mutable colonIdx = -1
                            let mutable colonCount = 0
                            for ci = 0 to auth.Length - 1 do
                                if auth.[ci] = ':' then
                                    colonIdx <- ci
                                    colonCount <- colonCount + 1
                            if colonCount > 1 then
                                hostRes <- Err "malformed authority"
                            else
                                let rawHost =
                                    if colonIdx < 0 then auth
                                    else auth.Substring(0, colonIdx)
                                let normHost = toLowerAscii rawHost
                                if not (isValidHostName normHost) then
                                    hostRes <- Err "invalid hostname"
                                else
                                    hostRes <- Ok normHost
                                    if colonIdx >= 0 then
                                        let pStr = auth.Substring(colonIdx + 1, auth.Length - (colonIdx + 1))
                                        portRes <- parsePortDigits pStr
                        match hostRes, portRes with
                        | Err e, _ -> Err e
                        | _, Err e -> Err e
                        | Ok host, Ok port ->
                            let isDefaultPort =
                                port = 0
                                || (scheme = "http" && port = 80)
                                || (scheme = "https" && port = 443)
                            let origin =
                                if isDefaultPort then scheme + "://" + host
                                else scheme + "://" + host + ":" + intToDecimal port
                            Ok origin

let parseOriginStrict (rawOrigin: string) : ArResult<string> =
    parseUrlPartsStrict rawOrigin true

let parseUrlOriginStrict (rawUrl: string) : ArResult<string> =
    parseUrlPartsStrict rawUrl false

let extractOrigin (rawUrl: string) : ArResult<string> =
    parseUrlOriginStrict rawUrl

let checkPwaOriginAllowed (allowedOrigins: string[]) (candidateUrl: string) : bool =
    if allowedOrigins.Length = 0 then false
    else
        match parseUrlOriginStrict candidateUrl with
        | Err _ -> false
        | Ok candidateOrigin ->
            let mutable matched = false
            let mutable i = 0
            while not matched && i < allowedOrigins.Length do
                match parseOriginStrict allowedOrigins.[i] with
                | Ok allowed when allowed = candidateOrigin -> matched <- true
                | _ -> ()
                i <- i + 1
            matched

let checkPwaPlanUrlAllowed (plan: LaunchPlan) (candidateUrl: string) : bool =
    match plan with
    | PwaLaunch (_, allowedOrigins, _, _, _, _) -> checkPwaOriginAllowed allowedOrigins candidateUrl
    | NativeLaunch _
    | FlatpakLaunch _
    | Ring3RuntimeLaunch _ -> false

// ============================================================================
// Capability & NetPolicy Validation / Attenuation
// ============================================================================

let private normalizeCaps (caps: string[]) : ArResult<string[]> =
    if caps.Length > MaxCapsPerApp then Err "too many capabilities"
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < caps.Length do
            if not (isValidCapName caps.[i]) then ok <- false
            i <- i + 1
        if not ok then Err "invalid capability name"
        else Ok (sortAndDedupStrings caps)

let private normalizeOrigins (origins: string[]) : ArResult<string[]> =
    if origins.Length > MaxOrigins then Err "too many origins"
    else
        let out = Array.create origins.Length ""
        let mutable err = ""
        let mutable i = 0
        while err = "" && i < origins.Length do
            match parseOriginStrict origins.[i] with
            | Ok norm -> out.[i] <- norm
            | Err e -> err <- "invalid origin: " + e
            i <- i + 1
        if err <> "" then Err err
        else Ok (sortAndDedupStrings out)

let private validateGrantedCaps (declared: string[]) (requested: string[]) : ArResult<string[]> =
    match normalizeCaps requested with
    | Err e -> Err e
    | Ok normReq ->
        let mutable badCap = ""
        let mutable i = 0
        while badCap = "" && i < normReq.Length do
            if not (stringArrayContains declared normReq.[i]) then
                badCap <- normReq.[i]
            i <- i + 1
        if badCap <> "" then Err ("capability not declared by app: " + badCap)
        else Ok normReq

let private parseNetOrigins (policy: string) : ArResult<string[]> =
    if policy = NetPolicyOff then Ok [||]
    elif not (startsWith policy NetPolicyOriginsPrefix) then
        Err "net policy must be off or origins:<list>"
    else
        let rest = policy.Substring(NetPolicyOriginsPrefix.Length, policy.Length - NetPolicyOriginsPrefix.Length)
        if rest.Length = 0 then Err "empty origins net policy"
        else
            let rawItems = splitOnChar rest ','
            normalizeOrigins rawItems

let private validateNetPolicyForApp (app: AppManifest) (policy: string) : ArResult<string> =
    match app.Runner with
    | Pwa ->
        if policy = NetPolicyOff then Ok NetPolicyOff
        elif policy = NetPolicyFull then Err "pwa net policy cannot be full"
        else
            match parseNetOrigins policy with
            | Err e -> Err e
            | Ok reqOrigins ->
                let mutable bad = ""
                let mutable i = 0
                while bad = "" && i < reqOrigins.Length do
                    if not (stringArrayContains app.OriginAllowlist reqOrigins.[i]) then
                        bad <- reqOrigins.[i]
                    i <- i + 1
                if bad <> "" then Err ("origin not in app allowlist: " + bad)
                else Ok (NetPolicyOriginsPrefix + joinWith "," reqOrigins)
    | Native | Flatpak | DotnetAot | Beam | Jvm | Wasi ->
        if policy = NetPolicyOff then Ok NetPolicyOff
        elif policy = NetPolicyFull then Ok NetPolicyFull
        elif startsWith policy NetPolicyOriginsPrefix then
            match parseNetOrigins policy with
            | Err e -> Err e
            | Ok normOrigins -> Ok (NetPolicyOriginsPrefix + joinWith "," normOrigins)
        else
            Err "invalid net policy"

let private makeProfileVfsRoot (runner: RunnerKind) (appId: string) (profileId: string) (gen: int) : string =
    let appSeg =
        match runner with
        | Pwa when startsWith appId PwaIdPrefix ->
            appId.Substring(PwaIdPrefix.Length, appId.Length - PwaIdPrefix.Length)
        | _ -> appId
    "/profiles/" + runnerToString runner + "/" + appSeg + "/" + profileId + "/gen" + intToDecimal gen

let private defaultNetPolicyForApp (app: AppManifest) : string =
    match app.Runner with
    | Pwa -> NetPolicyOriginsPrefix + joinWith "," app.OriginAllowlist
    | Native | Flatpak | DotnetAot | Beam | Jvm | Wasi -> NetPolicyOff

// ============================================================================
// Pure Manifest Validation & Stateless Launch Projection
// ============================================================================

let validateManifest (manifest: AppManifest) : ArResult<AppManifest> =
    if not (isValidAppIdForRunner manifest.Runner manifest.AppId) then
        Err "invalid app id for runner"
    elif not (isValidDisplayName manifest.Name) then
        Err "invalid app name"
    else
        match normalizeCaps manifest.DeclaredCaps with
        | Err e -> Err e
        | Ok normCaps ->
            match manifest.Runner with
            | Pwa ->
                match parseUrlOriginStrict manifest.ArtifactRef with
                | Err e -> Err ("invalid pwa start url: " + e)
                | Ok startOrigin ->
                    if manifest.OriginAllowlist.Length = 0 then
                        Err "pwa requires non-empty origin allowlist"
                    else
                        match normalizeOrigins manifest.OriginAllowlist with
                        | Err e -> Err e
                        | Ok normOrigins ->
                            if not (stringArrayContains normOrigins startOrigin) then
                                Err "pwa start url origin must be in origin allowlist"
                            else
                                Ok { AppId = manifest.AppId
                                     Name = manifest.Name
                                     Runner = Pwa
                                     ArtifactRef = manifest.ArtifactRef
                                     DeclaredCaps = normCaps
                                     OriginAllowlist = normOrigins
                                     MinimalChrome = true }
            | Native | Flatpak | DotnetAot | Beam | Jvm | Wasi ->
                if not (isValidArtifactRefNonUrl manifest.ArtifactRef) then
                    Err "invalid artifact ref"
                elif manifest.OriginAllowlist.Length <> 0 then
                    Err "origin allowlist only applies to pwa apps"
                else
                    Ok { AppId = manifest.AppId
                         Name = manifest.Name
                         Runner = manifest.Runner
                         ArtifactRef = manifest.ArtifactRef
                         DeclaredCaps = normCaps
                         OriginAllowlist = [||]
                         MinimalChrome = manifest.MinimalChrome }

let projectLaunch (app: AppManifest) (profile: ProfileSpec) (windowW: int) (windowH: int) : ArResult<LaunchPlan> =
    if windowW <= 0 || windowH <= 0 || windowW > MaxWindowDim || windowH > MaxWindowDim then
        Err "invalid window dimensions"
    elif not profile.Active then
        Err "profile is inactive"
    elif profile.AppId <> app.AppId then
        Err "profile app id mismatch"
    elif not (isValidProfileId profile.ProfileId) then
        Err "invalid profile id"
    elif profile.Generation < 1 then
        Err "invalid profile generation"
    elif not (isValidVfsRoot profile.VfsRootPath) then
        Err "invalid profile vfs root"
    else
        match validateManifest app with
        | Err e -> Err e
        | Ok validApp ->
            match validateGrantedCaps validApp.DeclaredCaps profile.GrantedCaps with
            | Err e -> Err e
            | Ok _ ->
                match validApp.Runner with
                | Native ->
                    Ok (NativeLaunch (validApp.ArtifactRef, profile.ProfileId, profile.Generation))
                | Flatpak ->
                    let xdgRoot = profile.VfsRootPath + "/xdg"
                    let portalTag =
                        "portal:" + validApp.AppId + ":" + profile.ProfileId + ":gen" + intToDecimal profile.Generation
                    let label = makeMarkingLabel profile.DisplayName
                    Ok (FlatpakLaunch (validApp.AppId, profile.ProfileId, xdgRoot, portalTag, label, DefaultFlatpakMarkingRgb, true))
                | Pwa ->
                    let storageRoot = profile.VfsRootPath + "/pwa-storage"
                    if profile.NetPolicy = NetPolicyOff then
                        Ok (PwaLaunch (validApp.ArtifactRef, [||], storageRoot, true, profile.ProfileId, profile.Generation))
                    else
                        match validateNetPolicyForApp validApp profile.NetPolicy with
                        | Err e -> Err e
                        | Ok normPolicy ->
                            match parseNetOrigins normPolicy with
                            | Err e -> Err e
                            | Ok reqOrigins ->
                                let effOrigins = intersectSorted validApp.OriginAllowlist reqOrigins
                                Ok (PwaLaunch (validApp.ArtifactRef, effOrigins, storageRoot, true, profile.ProfileId, profile.Generation))
                | DotnetAot | Beam | Jvm | Wasi ->
                    match defaultRuntimeElf validApp.Runner with
                    | Err e -> Err e
                    | Ok elfPath ->
                        let vfsCapRoot = profile.VfsRootPath + "/cap"
                        Ok (Ring3RuntimeLaunch (validApp.Runner, elfPath, validApp.ArtifactRef, vfsCapRoot, profile.ProfileId, profile.Generation))

// ============================================================================
// Generic AppManager Registry Store
// ============================================================================

let createRegistry () : Registry =
    { Apps = [||]
      Profiles = [||]
      WipedRoots = [||]
      WipeCount = 0
      Seq = 0 }

let private findAppIndex (reg: Registry) (appId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < reg.Apps.Length do
        if reg.Apps.[i].AppId = appId then found <- i
        i <- i + 1
    found

let private findProfileIndex (reg: Registry) (appId: string) (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < reg.Profiles.Length do
        let p = reg.Profiles.[i]
        if p.AppId = appId && p.ProfileId = profileId then found <- i
        i <- i + 1
    found

let private countProfilesForApp (reg: Registry) (appId: string) : int =
    let mutable count = 0
    for i = 0 to reg.Profiles.Length - 1 do
        if reg.Profiles.[i].AppId = appId then count <- count + 1
    count

let private recordWipe (reg: Registry) (vfsRoot: string) =
    let n = reg.WipedRoots.Length
    let next = Array.create (n + 1) ""
    for i = 0 to n - 1 do
        next.[i] <- reg.WipedRoots.[i]
    next.[n] <- vfsRoot
    reg.WipedRoots <- next
    reg.WipeCount <- reg.WipeCount + 1

let registerApp (reg: Registry) (manifest: AppManifest) : ArResult<AppManifest> =
    if reg.Apps.Length >= MaxApps then
        Err "app registry full"
    else
        match validateManifest manifest with
        | Err e -> Err e
        | Ok valid ->
            if findAppIndex reg valid.AppId >= 0 then
                Err "app already registered"
            else
                let n = reg.Apps.Length
                let next = Array.create (n + 1) valid
                for i = 0 to n - 1 do
                    next.[i] <- reg.Apps.[i]
                next.[n] <- valid
                reg.Apps <- next
                reg.Seq <- reg.Seq + 1
                Ok (copyManifest valid)

let uninstallApp (reg: Registry) (appId: string) : ArResult<int> =
    let idx = findAppIndex reg appId
    if idx < 0 then
        Err "app not found"
    else
        let nextApps = Array.create (reg.Apps.Length - 1) reg.Apps.[0]
        let mutable ai = 0
        for i = 0 to reg.Apps.Length - 1 do
            if i <> idx then
                nextApps.[ai] <- reg.Apps.[i]
                ai <- ai + 1
        reg.Apps <- nextApps

        let mutable removed = 0
        for i = 0 to reg.Profiles.Length - 1 do
            if reg.Profiles.[i].AppId = appId then
                removed <- removed + 1
        if removed > 0 then
            let keepCount = reg.Profiles.Length - removed
            let nextProfs =
                if keepCount = 0 then [||]
                else Array.create keepCount reg.Profiles.[0]
            let mutable pi = 0
            for i = 0 to reg.Profiles.Length - 1 do
                let p = reg.Profiles.[i]
                if p.AppId = appId then
                    recordWipe reg p.VfsRootPath
                else
                    nextProfs.[pi] <- p
                    pi <- pi + 1
            reg.Profiles <- nextProfs
        reg.Seq <- reg.Seq + 1
        Ok removed

let getApp (reg: Registry) (appId: string) : AppManifest option =
    let idx = findAppIndex reg appId
    if idx < 0 then None else Some (copyManifest reg.Apps.[idx])

let listApps (reg: Registry) : AppManifest[] =
    if reg.Apps.Length = 0 then [||]
    else
        let out = Array.create reg.Apps.Length (copyManifest reg.Apps.[0])
        for i = 1 to reg.Apps.Length - 1 do
            out.[i] <- copyManifest reg.Apps.[i]
        out

let createProfileWithPolicy
    (reg: Registry)
    (appId: string)
    (profileId: string)
    (displayName: string)
    (initialCaps: string[])
    (netPolicy: string)
    : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    if aIdx < 0 then Err "app not found"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    elif not (isValidDisplayName displayName) then Err "invalid profile display name"
    elif findProfileIndex reg appId profileId >= 0 then Err "profile already exists"
    elif countProfilesForApp reg appId >= MaxProfilesPerApp then Err "profile limit reached"
    else
        let app = reg.Apps.[aIdx]
        match validateGrantedCaps app.DeclaredCaps initialCaps with
        | Err e -> Err e
        | Ok normCaps ->
            match validateNetPolicyForApp app netPolicy with
            | Err e -> Err e
            | Ok normNet ->
                let vfsRoot = makeProfileVfsRoot app.Runner app.AppId profileId 1
                let prof =
                    { ProfileId = profileId
                      AppId = app.AppId
                      DisplayName = displayName
                      Generation = 1
                      VfsRootPath = vfsRoot
                      NetPolicy = normNet
                      GrantedCaps = normCaps
                      Active = true }
                let n = reg.Profiles.Length
                let next = Array.create (n + 1) prof
                for i = 0 to n - 1 do
                    next.[i] <- reg.Profiles.[i]
                next.[n] <- prof
                reg.Profiles <- next
                reg.Seq <- reg.Seq + 1
                Ok (copyProfile prof)

let createProfile
    (reg: Registry)
    (appId: string)
    (profileId: string)
    (displayName: string)
    : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    if aIdx < 0 then Err "app not found"
    else
        let app = reg.Apps.[aIdx]
        createProfileWithPolicy reg appId profileId displayName [||] (defaultNetPolicyForApp app)

let resetProfile (reg: Registry) (appId: string) (profileId: string) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx]
        let cur = reg.Profiles.[pIdx]
        recordWipe reg cur.VfsRootPath
        let nextGen = cur.Generation + 1
        let nextRoot = makeProfileVfsRoot app.Runner app.AppId cur.ProfileId nextGen
        let updated =
            { ProfileId = cur.ProfileId
              AppId = cur.AppId
              DisplayName = cur.DisplayName
              Generation = nextGen
              VfsRootPath = nextRoot
              NetPolicy = NetPolicyOff
              GrantedCaps = [||]
              Active = cur.Active }
        reg.Profiles.[pIdx] <- updated
        reg.Seq <- reg.Seq + 1
        Ok (copyProfile updated)

let setProfileCaps (reg: Registry) (appId: string) (profileId: string) (caps: string[]) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx]
        match validateGrantedCaps app.DeclaredCaps caps with
        | Err e -> Err e
        | Ok normCaps ->
            let cur = reg.Profiles.[pIdx]
            let updated =
                { ProfileId = cur.ProfileId
                  AppId = cur.AppId
                  DisplayName = cur.DisplayName
                  Generation = cur.Generation
                  VfsRootPath = cur.VfsRootPath
                  NetPolicy = cur.NetPolicy
                  GrantedCaps = normCaps
                  Active = cur.Active }
            reg.Profiles.[pIdx] <- updated
            reg.Seq <- reg.Seq + 1
            Ok (copyProfile updated)

let setProfileNetPolicy (reg: Registry) (appId: string) (profileId: string) (netPolicy: string) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx]
        match validateNetPolicyForApp app netPolicy with
        | Err e -> Err e
        | Ok normNet ->
            let cur = reg.Profiles.[pIdx]
            let updated =
                { ProfileId = cur.ProfileId
                  AppId = cur.AppId
                  DisplayName = cur.DisplayName
                  Generation = cur.Generation
                  VfsRootPath = cur.VfsRootPath
                  NetPolicy = normNet
                  GrantedCaps = cur.GrantedCaps
                  Active = cur.Active }
            reg.Profiles.[pIdx] <- updated
            reg.Seq <- reg.Seq + 1
            Ok (copyProfile updated)

let setProfileActive (reg: Registry) (appId: string) (profileId: string) (active: bool) : ArResult<ProfileSpec> =
    let pIdx = findProfileIndex reg appId profileId
    if pIdx < 0 then Err "profile not found"
    else
        let cur = reg.Profiles.[pIdx]
        let updated =
            { ProfileId = cur.ProfileId
              AppId = cur.AppId
              DisplayName = cur.DisplayName
              Generation = cur.Generation
              VfsRootPath = cur.VfsRootPath
              NetPolicy = cur.NetPolicy
              GrantedCaps = cur.GrantedCaps
              Active = active }
        reg.Profiles.[pIdx] <- updated
        reg.Seq <- reg.Seq + 1
        Ok (copyProfile updated)

let getProfile (reg: Registry) (appId: string) (profileId: string) : ProfileSpec option =
    let pIdx = findProfileIndex reg appId profileId
    if pIdx < 0 then None else Some (copyProfile reg.Profiles.[pIdx])

let listProfiles (reg: Registry) (appId: string) : ProfileSpec[] =
    let mutable count = 0
    for i = 0 to reg.Profiles.Length - 1 do
        if reg.Profiles.[i].AppId = appId then count <- count + 1
    if count = 0 then [||]
    else
        let out = Array.create count (copyProfile reg.Profiles.[0])
        let mutable idx = 0
        for i = 0 to reg.Profiles.Length - 1 do
            if reg.Profiles.[i].AppId = appId then
                out.[idx] <- copyProfile reg.Profiles.[i]
                idx <- idx + 1
        out

let listAllProfiles (reg: Registry) : ProfileSpec[] =
    if reg.Profiles.Length = 0 then [||]
    else
        let out = Array.create reg.Profiles.Length (copyProfile reg.Profiles.[0])
        for i = 1 to reg.Profiles.Length - 1 do
            out.[i] <- copyProfile reg.Profiles.[i]
        out

let listWipedRoots (reg: Registry) : string[] =
    copyStringArray reg.WipedRoots

let getWipeCount (reg: Registry) : int =
    reg.WipeCount

let resolveLaunch
    (reg: Registry)
    (appId: string)
    (profileId: string)
    (windowW: int)
    (windowH: int)
    : ArResult<LaunchPlan> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        projectLaunch reg.Apps.[aIdx] reg.Profiles.[pIdx] windowW windowH

// ============================================================================
// Pluggable PwaHost/1 Contract (Host-Agnostic PWA Launch Dispatch)
// ============================================================================

let buildPwaLaunchRequest
    (app: AppManifest)
    (plan: LaunchPlan)
    (winW: int)
    (winH: int)
    : ArResult<PwaLaunchRequest> =
    if winW <= 0 || winH <= 0 || winW > MaxWindowDim || winH > MaxWindowDim then
        Err "invalid window dimensions"
    elif app.Runner <> Pwa then
        Err "app is not a pwa"
    elif not (isValidAppIdForRunner Pwa app.AppId) then
        Err "invalid pwa app id"
    elif not (isValidDisplayName app.Name) then
        Err "invalid app name"
    else
        match plan with
        | NativeLaunch _
        | FlatpakLaunch _
        | Ring3RuntimeLaunch _ ->
            Err "launch plan is not a pwa launch"
        | PwaLaunch (startUrl, allowedOrigins, storageVfsRoot, minimalChrome, profileId, gen) ->
            if not (isValidProfileId profileId) then
                Err "invalid profile id"
            elif gen < 1 then
                Err "invalid profile generation"
            elif not (isValidVfsRoot storageVfsRoot) then
                Err "invalid storage vfs root"
            else
                match parseUrlOriginStrict startUrl with
                | Err e -> Err ("invalid pwa start url: " + e)
                | Ok _ ->
                    match normalizeOrigins allowedOrigins with
                    | Err e -> Err e
                    | Ok normAllowed ->
                        if normAllowed.Length > 0 && not (checkPwaOriginAllowed normAllowed startUrl) then
                            Err "start url origin not allowed by launch plan"
                        else
                            Ok { AppId = app.AppId
                                 Title = app.Name
                                 StartUrl = startUrl
                                 AllowedOrigins = normAllowed
                                 StorageVfsRoot = storageVfsRoot
                                 MinimalChrome = minimalChrome
                                 ProfileId = profileId
                                 Generation = gen
                                 WinW = winW
                                 WinH = winH }

let launchPwaViaHost
    (host: IPwaHost<'WindowCap, 'ProcId>)
    (app: AppManifest)
    (plan: LaunchPlan)
    (windowCap: 'WindowCap)
    (winW: int)
    (winH: int)
    : ArResult<'ProcId> =
    if host.HostId.Length = 0 || hasControlOrDel host.HostId || hasWhitespace host.HostId then
        Err "invalid pwa host id"
    else
        match buildPwaLaunchRequest app plan winW winH with
        | Err e -> Err e
        | Ok req ->
            if req.AllowedOrigins.Length > 0 && not host.SupportsOriginLock then
                Err "pwa host does not support origin lock"
            elif req.MinimalChrome && not host.SupportsMinimalChrome then
                Err "pwa host does not support minimal chrome"
            else
                Ok (host.LaunchPwa req windowCap)
