module AppRunner

// ============================================================================
// App / Profile / AppRunner — Generic Runner-Agnostic Capability Layer
//
// Three-layer separation:
//   1. AppManifest  — immutable declaration of an installed app (single install
//                     per AppId), the runner interface it requires, artifact
//                     reference, declared capability ceiling, and an optional
//                     strict origin allowlist.
//   2. ProfileSpec  — runner-agnostic per-profile state record: isolated VFS
//                     root, attenuated NetPolicy, granted capability subset,
//                     monotonic Generation counter, Active flag and instance
//                     mode. Any app on ANY runner can hold many profiles.
//   3. Runner       — a revocable AppRunner/1 capability. The provider closes
//                     over its real artifact and process authority; holding the
//                     Runner value is the only way to use it. The registry never
//                     looks a runner up by name: registerApp binds one to an app
//                     and launch invokes exactly that one.
//
// Each launch gets a LaunchRequest whose IsCurrent turns false for good once the
// profile is reset, reconfigured or uninstalled, or the runner is revoked.
// OnRevoke cleanups then run exactly once. OnProfileRevoke instead follows the
// profile generation, which only a reset or uninstall ends. The request's closures
// refer to the registry owner's heap: call them there, never from a spawned child.
//
// Failure is reported through ArResult only. Callbacks must not throw: rbtc has no
// exception handling, so nothing here catches.
//
// Heap rule: ZERO module-level mutables and ZERO module-level reference arrays.
// All mutable state lives inside an explicit Registry value from createRegistry
// or a Runner value from createRunner.
// Pure F#; compiles identically under `dotnet fsi --define:HOST_TEST` and
// `rbtc --kernel`.
// ============================================================================

type ArResult<'T> =
    | Ok of 'T
    | Err of string

type InstanceMode =
    | PrivatePersistent
    | Disposable

type AppManifest =
    { AppId: string
      Name: string
      Requirement: string
      ArtifactRef: string
      /// Exact version of the package that supplied the app, None when unversioned.
      /// Informational and opaque: grants nothing and is unrelated to the profile
      /// generation. The package store decides which versions are well formed.
      PackageVersion: string option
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
      Active: bool
      Mode: InstanceMode }

// Holds counts launches still starting or with cleanups outstanding, plus a reset or
// uninstall in progress; Watchers run when an ended life loses its last hold.
/// One profile generation, identified by this object and never by name. Opaque to
/// runners: compare with sameProfileToken. Shared by every launch of the generation
/// until reset or uninstall.
type ProfileToken =
    private
        { mutable Ended: bool
          mutable Holds: int
          mutable Watchers: (unit -> unit)[] }

/// One launch, as seen by a runner. App and Profile are private copies; for a
/// disposable launch Profile.Mode is Disposable and VfsRootPath is a fresh root.
type LaunchRequest =
    { App: AppManifest
      Profile: ProfileSpec
      /// Identity of the profile generation, unique across registries.
      ProfileToken: ProfileToken
      WinW: int
      WinH: int
      /// False permanently after revocation or Release.
      IsCurrent: unit -> bool
      /// Run a cleanup once on revocation or failed launch; immediately if the
      /// launch has already ended.
      OnRevoke: (unit -> unit) -> unit
      /// Run a callback once when this profile generation is reset or uninstalled,
      /// after the cleanups of all its launches. Outlives this launch: Release,
      /// launch failure, caps/policy/activity changes and runner revocation neither
      /// fire nor drop it. Ignored, never run, if the request is not current.
      /// Every accepted call adds a callback, so subscribe once per generation.
      OnProfileRevoke: (unit -> unit) -> unit
      /// The instance exited by itself: drop its cleanups without running them.
      Release: unit -> unit }

type FlatpakSettings =
    { XdgVfsRoot: string
      PortalGrantTag: string
      MarkingLabel: string
      MarkingRgb: uint32
      ForceSsd: bool }

type private Lease =
    { StillValid: unit -> bool
      Life: ProfileToken
      mutable Phase: int
      mutable Cleanups: (unit -> unit)[]
      Holders: LeaseTable[] }

// Only leases that registered a cleanup are held here.
and private LeaseTable =
    { mutable Leases: Lease[] }

type private RunnerGate =
    { mutable Revoked: bool
      RunnerLeases: LeaseTable }

type Runner<'Window, 'Pid> =
    private
        { Contract: string
          Check: AppManifest -> ArResult<AppManifest>
          Start: LaunchRequest -> 'Window -> ArResult<'Pid>
          Gate: RunnerGate }

type private AppEntry<'Window, 'Pid> =
    { Manifest: AppManifest
      Bound: Runner<'Window, 'Pid> }

// Stamp is unique per committed profile state, so any change (including
// uninstall + reinstall under the same ids) invalidates earlier launches. Life is
// shared by all states of one generation.
type private ProfileEntry =
    { Spec: ProfileSpec
      Stamp: int64
      Life: ProfileToken }

type Registry<'Window, 'Pid> =
    private
        { mutable Apps: AppEntry<'Window, 'Pid>[]
          mutable Profiles: ProfileEntry[]
          mutable WipedRoots: string[]
          mutable WipeCount: int
          mutable Seq: int64
          mutable RunSerial: int
          ProfileLeases: LeaseTable }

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
let private NetCapName = "Net"

[<Literal>]
let private LeaseLive = 0

[<Literal>]
let private LeaseRevoked = 1

[<Literal>]
let private LeaseReleased = 2

[<Literal>]
let AppRunnerInterface = "AppRunner/1"

[<Literal>]
let PwaHostInterface = "PwaHost/1"

// Interface an app requires of its runner. Compared for equality with the bound
// runner's contract only; never used to select behaviour.
[<Literal>]
let PwaRequirement = "PwaHost/1"

[<Literal>]
let NativeRequirement = "NativeHost/1"

[<Literal>]
let FlatpakRequirement = "FlatpakHost/1"

[<Literal>]
let DotnetAotRequirement = "DotnetAotHost/1"

[<Literal>]
let BeamRequirement = "BeamHost/1"

[<Literal>]
let JvmRequirement = "JvmHost/1"

[<Literal>]
let WasiRequirement = "WasiHost/1"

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

let private isSubset (items: string[]) (ceiling: string[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < items.Length do
        if not (stringArrayContains ceiling items.[i]) then ok <- false
        i <- i + 1
    ok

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
      Requirement = m.Requirement
      ArtifactRef = m.ArtifactRef
      PackageVersion = m.PackageVersion
      DeclaredCaps = copyStringArray m.DeclaredCaps
      OriginAllowlist = copyStringArray m.OriginAllowlist
      MinimalChrome = m.MinimalChrome }

// Matched by hand: rbtc has no structural equality on options.
let private samePackageVersion (a: string option) (b: string option) : bool =
    match a with
    | None ->
        match b with
        | None -> true
        | Some _ -> false
    | Some x ->
        match b with
        | None -> false
        | Some y -> x = y

let private copyProfile (p: ProfileSpec) : ProfileSpec =
    { ProfileId = p.ProfileId
      AppId = p.AppId
      DisplayName = p.DisplayName
      Generation = p.Generation
      VfsRootPath = p.VfsRootPath
      NetPolicy = p.NetPolicy
      GrantedCaps = copyStringArray p.GrantedCaps
      Active = p.Active
      Mode = p.Mode }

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
    if app.OriginAllowlist.Length > 0 then
        if policy = NetPolicyOff then Ok NetPolicyOff
        elif policy = NetPolicyFull then Err "net policy cannot be full for an origin-allowlisted app"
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
    else
        if policy = NetPolicyOff then Ok NetPolicyOff
        elif policy = NetPolicyFull then Ok NetPolicyFull
        elif startsWith policy NetPolicyOriginsPrefix then
            match parseNetOrigins policy with
            | Err e -> Err e
            | Ok normOrigins -> Ok (NetPolicyOriginsPrefix + joinWith "," normOrigins)
        else
            Err "invalid net policy"

// The full app id is one path segment (ids cannot contain '/' or ".."), so
// distinct (app, profile) pairs never share or nest roots.
let private profileDir (appId: string) (profileId: string) : string =
    "/profiles/" + appId + "/" + profileId + "/"

let private makeProfileVfsRoot (appId: string) (profileId: string) (gen: int) : string =
    profileDir appId profileId + "gen" + intToDecimal gen

// Disposable instances live beside, never inside, the persistent root.
let private makeDisposableVfsRoot (appId: string) (profileId: string) (serial: int) : string =
    profileDir appId profileId + "run" + intToDecimal serial

let private defaultNetPolicyForApp (app: AppManifest) : string =
    if app.OriginAllowlist.Length > 0 then NetPolicyOriginsPrefix + joinWith "," app.OriginAllowlist
    else NetPolicyOff

// A net policy only takes effect together with a Net grant.
let private effectiveNetPolicy (grantedCaps: string[]) (policy: string) : string =
    if stringArrayContains grantedCaps NetCapName then policy
    else NetPolicyOff

// ============================================================================
// Runner-Agnostic Manifest Validation
// ============================================================================

/// Checks and canonicalizes what every runner relies on. The bound runner's own
/// validator then decides which ids and artifact references it accepts.
let validateManifest (manifest: AppManifest) : ArResult<AppManifest> =
    let artifact = manifest.ArtifactRef
    if not (isValidGenericAppId manifest.AppId) then Err "invalid app id"
    elif not (isValidDisplayName manifest.Name) then Err "invalid app name"
    elif not (isValidCapName manifest.Requirement) then Err "invalid runner requirement"
    elif artifact.Length = 0 || artifact.Length > MaxUrlLen || artifact.[0] = '-'
         || hasControlOrDel artifact || hasWhitespace artifact then
        Err "invalid artifact ref"
    else
        match normalizeCaps manifest.DeclaredCaps with
        | Err e -> Err e
        | Ok normCaps ->
            match normalizeOrigins manifest.OriginAllowlist with
            | Err e -> Err e
            | Ok normOrigins ->
                Ok { AppId = manifest.AppId
                     Name = manifest.Name
                     Requirement = manifest.Requirement
                     ArtifactRef = artifact
                     PackageVersion = manifest.PackageVersion
                     DeclaredCaps = normCaps
                     OriginAllowlist = normOrigins
                     MinimalChrome = manifest.MinimalChrome }

let private isValidWindowSize (w: int) (h: int) : bool =
    w > 0 && h > 0 && w <= MaxWindowDim && h <= MaxWindowDim

// ============================================================================
// Profile Lifetimes & Launch Leases
// ============================================================================

let private createProfileToken () : ProfileToken =
    { Ended = false; Holds = 0; Watchers = [||] }

/// True only for the same generation of the same profile in the same registry.
let sameProfileToken (a: ProfileToken) (b: ProfileToken) : bool =
#if RBT
    Addr.kptrOfObj a = Addr.kptrOfObj b
#else
    System.Object.ReferenceEquals(a, b)
#endif

let private holdLife (life: ProfileToken) : unit =
    life.Holds <- life.Holds + 1

// Holds are only taken while a life is current or by whoever ends it, so an ended
// life reaches zero once. Watchers are detached first in case they re-enter.
let private releaseLife (life: ProfileToken) : unit =
    life.Holds <- life.Holds - 1
    if life.Ended && life.Holds = 0 then
        let watchers = life.Watchers
        life.Watchers <- [||]
        for i = 0 to watchers.Length - 1 do
            watchers.[i] ()

/// The caller must releaseLife once the affected launch cleanups have run.
let private endLife (life: ProfileToken) : unit =
    holdLife life
    life.Ended <- true

let private createLeaseTable () : LeaseTable = { Leases = [||] }

let private isLeaseCurrent (lease: Lease) : bool =
    lease.Phase = LeaseLive && lease.StillValid ()

let private dropEndedLeases (table: LeaseTable) : unit =
    let all = table.Leases
    let mutable live = 0
    for i = 0 to all.Length - 1 do
        if all.[i].Phase = LeaseLive then live <- live + 1
    if live = 0 then table.Leases <- [||]
    elif live < all.Length then
        let next = Array.create live all.[0]
        let mutable k = 0
        for i = 0 to all.Length - 1 do
            if all.[i].Phase = LeaseLive then
                next.[k] <- all.[i]
                k <- k + 1
        table.Leases <- next

// Detaches before running anything, so re-entrant calls find nothing to repeat.
let private finishLease (lease: Lease) (runCleanups: bool) : unit =
    let cleanups = lease.Cleanups
    lease.Cleanups <- [||]
    if cleanups.Length > 0 then
        for i = 0 to lease.Holders.Length - 1 do
            dropEndedLeases lease.Holders.[i]
        if runCleanups then
            for i = 0 to cleanups.Length - 1 do
                cleanups.[i] ()
        releaseLife lease.Life

let private endLease (lease: Lease) (phase: int) : unit =
    if lease.Phase = LeaseLive then
        lease.Phase <- phase
        finishLease lease (phase = LeaseRevoked)

// Every stale lease is marked before the first cleanup runs.
let private revokeStaleLeases (table: LeaseTable) : unit =
    let all = table.Leases
    for i = 0 to all.Length - 1 do
        if all.[i].Phase = LeaseLive && not (all.[i].StillValid ()) then
            all.[i].Phase <- LeaseRevoked
    for i = 0 to all.Length - 1 do
        if all.[i].Phase = LeaseRevoked then finishLease all.[i] true

let private addCleanup (lease: Lease) (cleanup: unit -> unit) : unit =
    if not (isLeaseCurrent lease) then cleanup ()
    else
        let old = lease.Cleanups
        let next = Array.create (old.Length + 1) cleanup
        for i = 0 to old.Length - 1 do
            next.[i] <- old.[i]
        lease.Cleanups <- next
        if old.Length = 0 then
            holdLife lease.Life
            for h = 0 to lease.Holders.Length - 1 do
                let table = lease.Holders.[h]
                let held = table.Leases
                let grown = Array.create (held.Length + 1) lease
                for i = 0 to held.Length - 1 do
                    grown.[i] <- held.[i]
                table.Leases <- grown

// An ended life has fired or is about to, so it accepts no more watchers.
let private addLifeWatcher (life: ProfileToken) (watcher: unit -> unit) : unit =
    if not life.Ended then
        let old = life.Watchers
        let next = Array.create (old.Length + 1) watcher
        for i = 0 to old.Length - 1 do
            next.[i] <- old.[i]
        life.Watchers <- next

// A stale request may refer to a retired generation, so it cannot subscribe.
let private addProfileWatcher (lease: Lease) (watcher: unit -> unit) : unit =
    if isLeaseCurrent lease then addLifeWatcher lease.Life watcher

// ============================================================================
// AppRunner/1 Capability
// ============================================================================

/// Mint a runner. `validate` may reject a manifest or narrow its capabilities and
/// origins; `start` performs the launch with authority it has closed over.
let createRunner
    (requirement: string)
    (validate: AppManifest -> ArResult<AppManifest>)
    (start: LaunchRequest -> 'Window -> ArResult<'Pid>)
    : Runner<'Window, 'Pid> =
    { Contract = requirement
      Check = validate
      Start = start
      Gate = { Revoked = false; RunnerLeases = createLeaseTable () } }

let runnerRequirement (runner: Runner<'Window, 'Pid>) : string =
    runner.Contract

/// Permanent. Ends every launch made through this runner, in any registry.
let revokeRunner (runner: Runner<'Window, 'Pid>) : unit =
    if not runner.Gate.Revoked then
        runner.Gate.Revoked <- true
        revokeStaleLeases runner.Gate.RunnerLeases

// The validator sees a copy and its answer is only trusted to narrow. An emptied
// allowlist is refused because "no allowlist" permits a wider net policy.
let private validateForRunner (runner: Runner<'Window, 'Pid>) (manifest: AppManifest) : ArResult<AppManifest> =
    match validateManifest manifest with
    | Err e -> Err e
    | Ok basis ->
        if basis.Requirement <> runner.Contract then Err "runner does not satisfy app requirement"
        else
            let verdict =
                match runner.Check (copyManifest basis) with
                | Err e -> Err e
                | Ok answer -> validateManifest answer
            match verdict with
            | Err e -> Err e
            | Ok valid ->
                if valid.AppId <> basis.AppId
                   || valid.Name <> basis.Name
                   || valid.Requirement <> basis.Requirement
                   || valid.ArtifactRef <> basis.ArtifactRef
                   || not (samePackageVersion valid.PackageVersion basis.PackageVersion) then
                    Err "runner changed app identity"
                elif not (isSubset valid.DeclaredCaps basis.DeclaredCaps)
                     || not (isSubset valid.OriginAllowlist basis.OriginAllowlist)
                     || (basis.OriginAllowlist.Length > 0 && valid.OriginAllowlist.Length = 0)
                     || (basis.MinimalChrome && not valid.MinimalChrome) then
                    Err "runner widened app manifest"
                else Ok valid

// ============================================================================
// Generic AppManager Registry Store
// ============================================================================

let createRegistry () : Registry<'Window, 'Pid> =
    { Apps = [||]
      Profiles = [||]
      WipedRoots = [||]
      WipeCount = 0
      Seq = 0L
      RunSerial = 0
      ProfileLeases = createLeaseTable () }

let private findAppIndex (reg: Registry<'Window, 'Pid>) (appId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < reg.Apps.Length do
        if reg.Apps.[i].Manifest.AppId = appId then found <- i
        i <- i + 1
    found

let private findProfileIndex (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < reg.Profiles.Length do
        let p = reg.Profiles.[i].Spec
        if p.AppId = appId && p.ProfileId = profileId then found <- i
        i <- i + 1
    found

let private countProfilesForApp (reg: Registry<'Window, 'Pid>) (appId: string) : int =
    let mutable count = 0
    for i = 0 to reg.Profiles.Length - 1 do
        if reg.Profiles.[i].Spec.AppId = appId then count <- count + 1
    count

let private recordWipe (reg: Registry<'Window, 'Pid>) (vfsRoot: string) =
    let n = reg.WipedRoots.Length
    let next = Array.create (n + 1) ""
    for i = 0 to n - 1 do
        next.[i] <- reg.WipedRoots.[i]
    next.[n] <- vfsRoot
    reg.WipedRoots <- next
    reg.WipeCount <- reg.WipeCount + 1

// A retired root is never handed out again, so a reinstalled profile resumes
// after the last generation used under the same ids.
let private firstUnusedGeneration (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) : int =
    let mutable gen = 1
    while stringArrayContains reg.WipedRoots (makeProfileVfsRoot appId profileId gen) do
        gen <- gen + 1
    gen

// Any committed change ends launches made under the previous state.
let private commitProfile
    (reg: Registry<'Window, 'Pid>)
    (idx: int)
    (updated: ProfileSpec)
    (life: ProfileToken)
    : ArResult<ProfileSpec> =
    reg.Seq <- reg.Seq + 1L
    reg.Profiles.[idx] <- { Spec = updated; Stamp = reg.Seq; Life = life }
    revokeStaleLeases reg.ProfileLeases
    Ok (copyProfile updated)

let registerApp
    (reg: Registry<'Window, 'Pid>)
    (runner: Runner<'Window, 'Pid>)
    (manifest: AppManifest)
    : ArResult<AppManifest> =
    match validateForRunner runner manifest with
    | Err e -> Err e
    | Ok valid ->
        // Checked after validation: the validator is foreign code and may have
        // re-entered the registry or revoked the runner.
        if runner.Gate.Revoked then Err "runner revoked"
        elif reg.Apps.Length >= MaxApps then Err "app registry full"
        elif findAppIndex reg valid.AppId >= 0 then Err "app already registered"
        else
            let n = reg.Apps.Length
            let next = Array.create (n + 1) { Manifest = valid; Bound = runner }
            for i = 0 to n - 1 do
                next.[i] <- reg.Apps.[i]
            reg.Apps <- next
            Ok (copyManifest valid)

let uninstallApp (reg: Registry<'Window, 'Pid>) (appId: string) : ArResult<int> =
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
            if reg.Profiles.[i].Spec.AppId = appId then
                removed <- removed + 1
        let endedLives =
            if removed = 0 then [||]
            else Array.create removed reg.Profiles.[0].Life
        if removed > 0 then
            let keepCount = reg.Profiles.Length - removed
            let nextProfs =
                if keepCount = 0 then [||]
                else Array.create keepCount reg.Profiles.[0]
            let mutable pi = 0
            let mutable ei = 0
            for i = 0 to reg.Profiles.Length - 1 do
                let p = reg.Profiles.[i]
                if p.Spec.AppId = appId then
                    recordWipe reg p.Spec.VfsRootPath
                    endLife p.Life
                    endedLives.[ei] <- p.Life
                    ei <- ei + 1
                else
                    nextProfs.[pi] <- p
                    pi <- pi + 1
            reg.Profiles <- nextProfs
        revokeStaleLeases reg.ProfileLeases
        for i = 0 to endedLives.Length - 1 do
            releaseLife endedLives.[i]
        Ok removed

let getApp (reg: Registry<'Window, 'Pid>) (appId: string) : AppManifest option =
    let idx = findAppIndex reg appId
    if idx < 0 then None else Some (copyManifest reg.Apps.[idx].Manifest)

let listApps (reg: Registry<'Window, 'Pid>) : AppManifest[] =
    if reg.Apps.Length = 0 then [||]
    else
        let out = Array.create reg.Apps.Length (copyManifest reg.Apps.[0].Manifest)
        for i = 1 to reg.Apps.Length - 1 do
            out.[i] <- copyManifest reg.Apps.[i].Manifest
        out

let private addProfile
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (displayName: string)
    (initialCaps: string[])
    (netPolicy: string)
    (mode: InstanceMode)
    : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    if aIdx < 0 then Err "app not found"
    elif not (isValidProfileId profileId) then Err "invalid profile id"
    elif not (isValidDisplayName displayName) then Err "invalid profile display name"
    elif findProfileIndex reg appId profileId >= 0 then Err "profile already exists"
    elif countProfilesForApp reg appId >= MaxProfilesPerApp then Err "profile limit reached"
    else
        let app = reg.Apps.[aIdx].Manifest
        match validateGrantedCaps app.DeclaredCaps initialCaps with
        | Err e -> Err e
        | Ok normCaps ->
            match validateNetPolicyForApp app netPolicy with
            | Err e -> Err e
            | Ok normNet ->
                let gen = firstUnusedGeneration reg app.AppId profileId
                let prof =
                    { ProfileId = profileId
                      AppId = app.AppId
                      DisplayName = displayName
                      Generation = gen
                      VfsRootPath = makeProfileVfsRoot app.AppId profileId gen
                      NetPolicy = normNet
                      GrantedCaps = normCaps
                      Active = true
                      Mode = mode }
                reg.Seq <- reg.Seq + 1L
                let n = reg.Profiles.Length
                let next = Array.create (n + 1) { Spec = prof; Stamp = reg.Seq; Life = createProfileToken () }
                for i = 0 to n - 1 do
                    next.[i] <- reg.Profiles.[i]
                reg.Profiles <- next
                Ok (copyProfile prof)

let createProfileWithPolicy
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (displayName: string)
    (initialCaps: string[])
    (netPolicy: string)
    : ArResult<ProfileSpec> =
    addProfile reg appId profileId displayName initialCaps netPolicy PrivatePersistent

/// Every launch of a Disposable profile gets a fresh root. No capability is granted
/// implicitly: an origin-constrained app starts with its allowlist as net policy,
/// which stays inert until Net is granted explicitly.
let createProfileWithMode
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (displayName: string)
    (mode: InstanceMode)
    : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    if aIdx < 0 then Err "app not found"
    else
        let app = reg.Apps.[aIdx].Manifest
        addProfile reg appId profileId displayName [||] (defaultNetPolicyForApp app) mode

let createProfile
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (displayName: string)
    : ArResult<ProfileSpec> =
    createProfileWithMode reg appId profileId displayName PrivatePersistent

let resetProfile (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx].Manifest
        let cur = reg.Profiles.[pIdx].Spec
        recordWipe reg cur.VfsRootPath
        let nextGen = cur.Generation + 1
        let nextRoot = makeProfileVfsRoot app.AppId cur.ProfileId nextGen
        let updated =
            { ProfileId = cur.ProfileId
              AppId = cur.AppId
              DisplayName = cur.DisplayName
              Generation = nextGen
              VfsRootPath = nextRoot
              NetPolicy = NetPolicyOff
              GrantedCaps = [||]
              Active = cur.Active; Mode = cur.Mode }
        let endedLife = reg.Profiles.[pIdx].Life
        endLife endedLife
        let result = commitProfile reg pIdx updated (createProfileToken ())
        releaseLife endedLife
        result

let setProfileCaps (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) (caps: string[]) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx].Manifest
        match validateGrantedCaps app.DeclaredCaps caps with
        | Err e -> Err e
        | Ok normCaps ->
            let cur = reg.Profiles.[pIdx].Spec
            let updated =
                { ProfileId = cur.ProfileId
                  AppId = cur.AppId
                  DisplayName = cur.DisplayName
                  Generation = cur.Generation
                  VfsRootPath = cur.VfsRootPath
                  NetPolicy = cur.NetPolicy
                  GrantedCaps = normCaps
                  Active = cur.Active; Mode = cur.Mode }
            commitProfile reg pIdx updated reg.Profiles.[pIdx].Life

let setProfileNetPolicy (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) (netPolicy: string) : ArResult<ProfileSpec> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    else
        let app = reg.Apps.[aIdx].Manifest
        match validateNetPolicyForApp app netPolicy with
        | Err e -> Err e
        | Ok normNet ->
            let cur = reg.Profiles.[pIdx].Spec
            let updated =
                { ProfileId = cur.ProfileId
                  AppId = cur.AppId
                  DisplayName = cur.DisplayName
                  Generation = cur.Generation
                  VfsRootPath = cur.VfsRootPath
                  NetPolicy = normNet
                  GrantedCaps = cur.GrantedCaps
                  Active = cur.Active; Mode = cur.Mode }
            commitProfile reg pIdx updated reg.Profiles.[pIdx].Life

let setProfileActive (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) (active: bool) : ArResult<ProfileSpec> =
    let pIdx = findProfileIndex reg appId profileId
    if pIdx < 0 then Err "profile not found"
    else
        let cur = reg.Profiles.[pIdx].Spec
        let updated =
            { ProfileId = cur.ProfileId
              AppId = cur.AppId
              DisplayName = cur.DisplayName
              Generation = cur.Generation
              VfsRootPath = cur.VfsRootPath
              NetPolicy = cur.NetPolicy
              GrantedCaps = cur.GrantedCaps
              Active = active; Mode = cur.Mode }
        commitProfile reg pIdx updated reg.Profiles.[pIdx].Life

let getProfile (reg: Registry<'Window, 'Pid>) (appId: string) (profileId: string) : ProfileSpec option =
    let pIdx = findProfileIndex reg appId profileId
    if pIdx < 0 then None else Some (copyProfile reg.Profiles.[pIdx].Spec)

/// For the registry owner only, never a runner: the current generation's spec and
/// token, plus a subscribe function that needs no launch. Lets the owner open durable
/// storage and arm its cleanup before the first launch. Callbacks follow the rules of
/// LaunchRequest.OnProfileRevoke: run once on reset or uninstall, after all launch
/// cleanups. Once this generation has ended, subscribing is ignored; call again to
/// arm the next one.
let profileLifetime
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    : (ProfileSpec * ProfileToken * ((unit -> unit) -> unit)) option =
    let pIdx = findProfileIndex reg appId profileId
    if pIdx < 0 then None
    else
        let life = reg.Profiles.[pIdx].Life
        let subscribe = fun (watcher: unit -> unit) -> addLifeWatcher life watcher
        Some (copyProfile reg.Profiles.[pIdx].Spec, life, subscribe)

/// For the registry owner only: permanently remove one profile, never "default". The
/// token must be that of its current generation, the profile already inactive, and no
/// launch still starting or awaiting cleanup. Err changes nothing. The caller must
/// first have seen every worker retire and release its storage: that cannot be checked
/// here. Generation callbacks run before this returns, and no longer find the profile.
/// A profile created later under the same id gets a new generation and root.
let retireProfile
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (token: ProfileToken)
    : ArResult<unit> =
    let pIdx = findProfileIndex reg appId profileId
    if profileId = "default" then Err "default profile cannot be retired"
    elif pIdx < 0 then Err "profile not found"
    else
        let entry = reg.Profiles.[pIdx]
        let life = entry.Life
        if not (sameProfileToken life token) then Err "profile generation is not current"
        elif entry.Spec.Active then Err "profile is active"
        elif life.Ended then Err "profile generation has ended"
        elif life.Holds <> 0 then Err "profile is still in use"
        else
            let keepCount = reg.Profiles.Length - 1
            let next =
                if keepCount = 0 then [||]
                else Array.create keepCount entry
            let mutable k = 0
            for i = 0 to reg.Profiles.Length - 1 do
                if i <> pIdx then
                    next.[k] <- reg.Profiles.[i]
                    k <- k + 1
            recordWipe reg entry.Spec.VfsRootPath
            endLife life
            reg.Profiles <- next
            // Without holds there were no launch cleanups to run first.
            releaseLife life
            Ok ()

let listProfiles (reg: Registry<'Window, 'Pid>) (appId: string) : ProfileSpec[] =
    let mutable count = 0
    for i = 0 to reg.Profiles.Length - 1 do
        if reg.Profiles.[i].Spec.AppId = appId then count <- count + 1
    if count = 0 then [||]
    else
        let out = Array.create count (copyProfile reg.Profiles.[0].Spec)
        let mutable idx = 0
        for i = 0 to reg.Profiles.Length - 1 do
            if reg.Profiles.[i].Spec.AppId = appId then
                out.[idx] <- copyProfile reg.Profiles.[i].Spec
                idx <- idx + 1
        out

let listAllProfiles (reg: Registry<'Window, 'Pid>) : ProfileSpec[] =
    if reg.Profiles.Length = 0 then [||]
    else
        let out = Array.create reg.Profiles.Length (copyProfile reg.Profiles.[0].Spec)
        for i = 1 to reg.Profiles.Length - 1 do
            out.[i] <- copyProfile reg.Profiles.[i].Spec
        out

let listWipedRoots (reg: Registry<'Window, 'Pid>) : string[] =
    copyStringArray reg.WipedRoots

let getWipeCount (reg: Registry<'Window, 'Pid>) : int =
    reg.WipeCount

let private startLaunch
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (winW: int)
    (winH: int)
    (window: 'Window)
    (forceDisposable: bool)
    : ArResult<'Pid> =
    let aIdx = findAppIndex reg appId
    let pIdx = findProfileIndex reg appId profileId
    if not (isValidWindowSize winW winH) then Err "invalid window dimensions"
    elif aIdx < 0 then Err "app not found"
    elif pIdx < 0 then Err "profile not found"
    elif not reg.Profiles.[pIdx].Spec.Active then Err "profile is inactive"
    elif reg.Apps.[aIdx].Bound.Gate.Revoked then Err "runner revoked"
    else
        let app = reg.Apps.[aIdx].Manifest
        let runner = reg.Apps.[aIdx].Bound
        let spec = reg.Profiles.[pIdx].Spec
        let stamp = reg.Profiles.[pIdx].Stamp
        let life = reg.Profiles.[pIdx].Life
        let mode =
            match spec.Mode with
            | Disposable -> Disposable
            | PrivatePersistent -> if forceDisposable then Disposable else PrivatePersistent
        let root =
            match mode with
            | PrivatePersistent -> spec.VfsRootPath
            | Disposable ->
                reg.RunSerial <- reg.RunSerial + 1
                makeDisposableVfsRoot appId profileId reg.RunSerial
        let stillValid () =
            if runner.Gate.Revoked then false
            else
                let i = findProfileIndex reg appId profileId
                i >= 0 && reg.Profiles.[i].Stamp = stamp
        let lease : Lease =
            { StillValid = stillValid
              Life = life
              Phase = LeaseLive
              Cleanups = [||]
              Holders = [| reg.ProfileLeases; runner.Gate.RunnerLeases |] }
        let request : LaunchRequest =
            { App = copyManifest app
              Profile =
                { ProfileId = spec.ProfileId
                  AppId = spec.AppId
                  DisplayName = spec.DisplayName
                  Generation = spec.Generation
                  VfsRootPath = root
                  NetPolicy = effectiveNetPolicy spec.GrantedCaps spec.NetPolicy
                  GrantedCaps = copyStringArray spec.GrantedCaps
                  Active = true
                  Mode = mode }
              ProfileToken = life
              WinW = winW
              WinH = winH
              IsCurrent = fun () -> isLeaseCurrent lease
              OnRevoke = fun cleanup -> addCleanup lease cleanup
              OnProfileRevoke = fun watcher -> addProfileWatcher lease watcher
              Release = fun () -> endLease lease LeaseReleased }
        // Held across start: if the profile is retired meanwhile, its watchers wait
        // until the runner has returned and this launch is cleaned up.
        holdLife life
        let result =
            match runner.Start request window with
            | Err e ->
                endLease lease LeaseRevoked
                Err e
            | Ok pid ->
                // Released during start means the instance already ran to completion.
                if lease.Phase = LeaseReleased || isLeaseCurrent lease then Ok pid
                else
                    endLease lease LeaseRevoked
                    Err "launch revoked during start"
        releaseLife life
        result

/// Launch through the runner bound at registration. On Err the caller still
/// owns closing `window`.
let launch
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (winW: int)
    (winH: int)
    (window: 'Window)
    : ArResult<'Pid> =
    startLaunch reg appId profileId winW winH window false

/// Launch on a root no other launch from this registry has used or will use.
/// Runners that cannot provide throwaway storage may refuse Mode = Disposable.
let launchDisposable
    (reg: Registry<'Window, 'Pid>)
    (appId: string)
    (profileId: string)
    (winW: int)
    (winH: int)
    (window: 'Window)
    : ArResult<'Pid> =
    startLaunch reg appId profileId winW winH window true

// ============================================================================
// Pluggable PwaHost/1 Contract (Host-Agnostic PWA Launch Dispatch)
// ============================================================================

let private validatePwaManifest (app: AppManifest) : ArResult<AppManifest> =
    if not (isValidPwaAppId app.AppId) then Err "invalid pwa app id"
    elif app.OriginAllowlist.Length = 0 then Err "pwa requires non-empty origin allowlist"
    else
        match parseUrlOriginStrict app.ArtifactRef with
        | Err e -> Err ("invalid pwa start url: " + e)
        | Ok startOrigin ->
            if not (stringArrayContains app.OriginAllowlist startOrigin) then
                Err "pwa start url origin must be in origin allowlist"
            else
                Ok { AppId = app.AppId
                     Name = app.Name
                     Requirement = app.Requirement
                     ArtifactRef = app.ArtifactRef
                     PackageVersion = app.PackageVersion
                     DeclaredCaps = app.DeclaredCaps
                     OriginAllowlist = app.OriginAllowlist
                     MinimalChrome = true }

// "run<serial>" with the serial in canonical decimal form.
let private isDisposableRoot (appId: string) (profileId: string) (root: string) : bool =
    let prefix = profileDir appId profileId + "run"
    if not (startsWith root prefix) then false
    else
        let digits = root.Substring(prefix.Length, root.Length - prefix.Length)
        let mutable ok = digits.Length > 0 && digits.Length <= 10 && digits.[0] <> '0'
        let mutable i = 0
        while ok && i < digits.Length do
            if not (isAsciiDigit (int digits.[i])) then ok <- false
            i <- i + 1
        ok

let private validateLaunchRoot (profile: ProfileSpec) : bool =
    isValidVfsRoot profile.VfsRootPath
    && (match profile.Mode with
        | PrivatePersistent ->
            profile.VfsRootPath = makeProfileVfsRoot profile.AppId profile.ProfileId profile.Generation
        | Disposable -> isDisposableRoot profile.AppId profile.ProfileId profile.VfsRootPath)

/// Re-derives everything from the request rather than trusting it, since a
/// request is an ordinary record that a holder can copy and alter.
let buildPwaLaunchRequest (req: LaunchRequest) : ArResult<PwaLaunchRequest> =
    let profile = req.Profile
    if not (isValidWindowSize req.WinW req.WinH) then Err "invalid window dimensions"
    elif req.App.Requirement <> PwaRequirement then Err "app is not a pwa"
    elif profile.AppId <> req.App.AppId then Err "profile app id mismatch"
    elif not (isValidProfileId profile.ProfileId) then Err "invalid profile id"
    elif not profile.Active then Err "profile is inactive"
    elif profile.Generation < 1 then Err "invalid profile generation"
    elif not (validateLaunchRoot profile) then Err "invalid storage vfs root"
    elif not (req.IsCurrent ()) then Err "launch request is no longer current"
    else
        let checkedApp =
            match validateManifest req.App with
            | Err e -> Err e
            | Ok basis -> validatePwaManifest basis
        match checkedApp with
        | Err e -> Err e
        | Ok app ->
            match validateGrantedCaps app.DeclaredCaps profile.GrantedCaps with
            | Err e -> Err e
            | Ok caps ->
                match validateNetPolicyForApp app profile.NetPolicy with
                | Err e -> Err e
                | Ok policy ->
                    match parseNetOrigins (effectiveNetPolicy caps policy) with
                    | Err e -> Err e
                    | Ok allowed ->
                        if allowed.Length > 0 && not (checkPwaOriginAllowed allowed app.ArtifactRef) then
                            Err "start url origin not allowed by net policy"
                        else
                            Ok { AppId = app.AppId
                                 Title = app.Name
                                 StartUrl = app.ArtifactRef
                                 AllowedOrigins = allowed
                                 StorageVfsRoot = profile.VfsRootPath + "/pwa-storage"
                                 MinimalChrome = true
                                 ProfileId = profile.ProfileId
                                 Generation = profile.Generation
                                 WinW = req.WinW
                                 WinH = req.WinH }

/// Adapts a PwaHost/1 provider. The host is checked on every launch. PwaHost/1
/// has no stop operation, so revocation blocks new launches but cannot end a
/// page that is already running.
let pwaRunner (host: IPwaHost<'Window, 'Pid>) : Runner<'Window, 'Pid> =
    createRunner PwaRequirement validatePwaManifest (fun (req: LaunchRequest) (window: 'Window) ->
        if host.HostId.Length = 0 || hasControlOrDel host.HostId || hasWhitespace host.HostId then
            Err "invalid pwa host id"
        // Required even offline: an empty allowlist means "deny every origin",
        // which only a host with an origin lock can enforce.
        elif not host.SupportsOriginLock then Err "pwa host does not support origin lock"
        elif not host.SupportsMinimalChrome then Err "pwa host does not support minimal chrome"
        else
            match buildPwaLaunchRequest req with
            | Err e -> Err e
            | Ok pwa -> Ok (host.LaunchPwa pwa window))

// ============================================================================
// Packaged-Artifact Runners
// ============================================================================

let private validatePackagedManifest (app: AppManifest) : ArResult<AppManifest> =
    if not (isValidArtifactRefNonUrl app.ArtifactRef) then Err "invalid artifact ref"
    elif app.OriginAllowlist.Length <> 0 then Err "origin allowlist not supported by runner"
    else Ok app

let private validateFlatpakManifest (app: AppManifest) : ArResult<AppManifest> =
    if not (isValidFlatpakAppId app.AppId) then Err "invalid flatpak app id"
    else validatePackagedManifest app

let nativeRunner (callback: LaunchRequest -> 'Window -> ArResult<'Pid>) : Runner<'Window, 'Pid> =
    createRunner NativeRequirement validatePackagedManifest callback

let private flatpakSettings (profile: ProfileSpec) : FlatpakSettings =
    // The tag names the storage instance, so disposable runs share no grants.
    let prefix = profileDir profile.AppId profile.ProfileId
    let instance = profile.VfsRootPath.Substring(prefix.Length, profile.VfsRootPath.Length - prefix.Length)
    { XdgVfsRoot = profile.VfsRootPath + "/xdg"
      PortalGrantTag = "portal:" + profile.AppId + ":" + profile.ProfileId + ":" + instance
      MarkingLabel = makeMarkingLabel profile.DisplayName
      MarkingRgb = DefaultFlatpakMarkingRgb
      ForceSsd = true }

let flatpakRunner
    (callback: LaunchRequest -> FlatpakSettings -> 'Window -> ArResult<'Pid>)
    : Runner<'Window, 'Pid> =
    createRunner FlatpakRequirement validateFlatpakManifest (fun (req: LaunchRequest) (window: 'Window) ->
        callback req (flatpakSettings req.Profile) window)

let private managedRuntimeRunner
    (requirement: string)
    (elfPath: string)
    (callback: LaunchRequest -> string -> string -> 'Window -> ArResult<'Pid>)
    : Runner<'Window, 'Pid> =
    createRunner requirement validatePackagedManifest (fun (req: LaunchRequest) (window: 'Window) ->
        callback req elfPath (req.Profile.VfsRootPath + "/cap") window)

let dotnetAotRunner (callback: LaunchRequest -> string -> string -> 'Window -> ArResult<'Pid>) : Runner<'Window, 'Pid> =
    managedRuntimeRunner DotnetAotRequirement "/runtimes/dotnet_aot_guest.elf" callback

let beamRunner (callback: LaunchRequest -> string -> string -> 'Window -> ArResult<'Pid>) : Runner<'Window, 'Pid> =
    managedRuntimeRunner BeamRequirement "/runtimes/beam_guest.elf" callback

let jvmRunner (callback: LaunchRequest -> string -> string -> 'Window -> ArResult<'Pid>) : Runner<'Window, 'Pid> =
    managedRuntimeRunner JvmRequirement "/runtimes/jvm_guest.elf" callback

let wasiRunner (callback: LaunchRequest -> string -> string -> 'Window -> ArResult<'Pid>) : Runner<'Window, 'Pid> =
    managedRuntimeRunner WasiRequirement "/runtimes/wasi_guest.elf" callback
