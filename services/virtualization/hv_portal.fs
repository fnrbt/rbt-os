module HvPortal

// ============================================================================
// Pure-F# virtio-portal (garcon-style guest integration over HvVsock port 5001).
//
// Built strictly on non-special capabilities (os/ARCHITECTURE.md):
//   - Attenuated, revocable PowerboxPortalCap (bound to an unforgeable
//     CompartmentBadge: CO-KERNEL / ANDROID / WINDOWS / custom)
//   - Explicit VfsScopeGrantFactory (mints narrow single-file VfsScope.Grant
//     objects exposed ONLY under the guest's virtio-fs `/portal/` subtree)
//   - Explicit trusted PowerboxUiPort (file picker, URL confirmation, browser
//     handoff, desktop app registration & launch)
//
// ZERO ambient filesystem, browser, or launcher authority.
// ZERO global mutable state, ZERO [<NoAlloc>], ZERO manual free/bail paths.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVsock

// ============================================================================
// Unforgeable Compartment Badge & Portal Rights (Monotonically Attenuable)
// ============================================================================

type CompartmentBadge =
    | CoKernel of label: string
    | Android of label: string
    | Windows of label: string
    | CustomCompartment of label: string

let badgeTag (badge: CompartmentBadge) : string =
    match badge with
    | CoKernel label -> if label.Length > 0 then label else "CO-KERNEL"
    | Android label -> if label.Length > 0 then label else "ANDROID"
    | Windows label -> if label.Length > 0 then label else "WINDOWS"
    | CustomCompartment label -> if label.Length > 0 then label else "GUEST"

type PowerboxPortalRights = {
    AllowOpenFile: bool
    AllowSaveFile: bool
    AllowOpenUrl: bool
    AllowRegisterDesktopApp: bool
    AllowLaunchApp: bool
    MaxActiveFileGrants: int
    MaxRegisteredApps: int
    MaxIconBytes: int
    MaxUrlLength: int
    MaxFileGrantBytes: int64
}

let defaultPortalRights : PowerboxPortalRights = {
    AllowOpenFile = true
    AllowSaveFile = true
    AllowOpenUrl = true
    AllowRegisterDesktopApp = true
    AllowLaunchApp = true
    MaxActiveFileGrants = 16
    MaxRegisteredApps = 32
    MaxIconBytes = 65536
    MaxUrlLength = 2048
    MaxFileGrantBytes = 64L * 1024L * 1024L
}

let portalRightsSubset (sub: PowerboxPortalRights) (parent: PowerboxPortalRights) : bool =
    (not sub.AllowOpenFile || parent.AllowOpenFile) &&
    (not sub.AllowSaveFile || parent.AllowSaveFile) &&
    (not sub.AllowOpenUrl || parent.AllowOpenUrl) &&
    (not sub.AllowRegisterDesktopApp || parent.AllowRegisterDesktopApp) &&
    (not sub.AllowLaunchApp || parent.AllowLaunchApp) &&
    sub.MaxActiveFileGrants >= 0 && sub.MaxActiveFileGrants <= parent.MaxActiveFileGrants &&
    sub.MaxRegisteredApps >= 0 && sub.MaxRegisteredApps <= parent.MaxRegisteredApps &&
    sub.MaxIconBytes >= 0 && sub.MaxIconBytes <= parent.MaxIconBytes &&
    sub.MaxUrlLength >= 0 && sub.MaxUrlLength <= parent.MaxUrlLength &&
    sub.MaxFileGrantBytes >= 0L && sub.MaxFileGrantBytes <= parent.MaxFileGrantBytes

// ============================================================================
// Portal Error / Approval / UI Port / Single-File VfsScope Grant Factory Types
// ============================================================================

type PortalError =
    | PortalRevoked
    | PortalDenied
    | PortalCancelled
    | PortalInvalidUrl of string
    | PortalInvalidArg of string
    | PortalQuotaExceeded
    | PortalNotFound
    | PortalGrantFailed of VfsScope.ScopeError

type PortalResult<'T> =
    | PortalOk of 'T
    | PortalErr of PortalError

type PortalApproval =
    | PortalApproved
    | PortalUserCancelled
    | PortalUiDenied of string

type FileDialogPrompt = {
    Title: string
    SuggestedName: string
    IsSave: bool
}

/// Result returned solely by the trusted host Powerbox UI after user interaction.
/// Guest code can NEVER construct or supply a host file selection.
type PowerboxFileSelection =
    | FileApproved of leafName: string * hostBacking: VfsScope.BackingStore * hostFileSegments: string[] * writable: bool
    | FileCancelled
    | FileDenied of string

type RegisteredDesktopApp = {
    AppId: string
    Name: string
    DisplayName: string
    CompartmentId: int64
    Badge: CompartmentBadge
    BadgeTag: string
    IconLength: int
    IconRegion: MemRegionCap option
}

type PowerboxUiPort = {
    PromptOpenFile: CompartmentBadge -> FileDialogPrompt -> PowerboxFileSelection
    PromptSaveFile: CompartmentBadge -> FileDialogPrompt -> PowerboxFileSelection
    PromptOpenUrl: CompartmentBadge -> string -> PortalApproval
    LaunchHostBrowser: CompartmentBadge -> string -> bool
    OnDesktopAppRegistered: RegisteredDesktopApp -> unit
    OnDesktopAppRemoved: string -> unit
    OnAppLaunched: CompartmentBadge -> string -> string -> bool
}

/// Narrow single-file VfsScope grant factory.
/// Given a trusted Powerbox UI selection, mints an isolated VfsScope.Grant
/// whose backing store exposes ONLY that single approved file (never siblings,
/// never parent directories, never host paths).
type VfsScopeGrantFactory = {
    MintSingleFileGrant:
        int64 ->                  // holderId
        VfsScope.BackingStore ->  // trusted host backing store
        string[] ->               // trusted host file path segments
        string ->                 // exposed single leaf name inside /portal/<token>/
        VfsScope.Rights ->        // ReadOnly (Open) or ReadWrite (Save)
        int64 ->                  // max byte quota
        VfsScope.ScopeResult<VfsScope.Grant>
}

let private isSafeLeafName (name: string) : bool =
    if name.Length = 0 || name.Length > 128 || name = "." || name = ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < name.Length do
            let c = int name.[i]
            if c < 0x20 || c >= 0x7F || name.[i] = '/' || name.[i] = '\\' then ok <- false
            i <- i + 1
        ok

/// Build a canonical single-file VfsScopeGrantFactory that wraps any host
/// BackingStore in a strict 1-file projection before calling VfsScope.createProvider.
let createSingleFileGrantFactory () : VfsScopeGrantFactory = {
    MintSingleFileGrant = fun holderId hostBacking hostFileSegs leafName rights byteQuota ->
        if not (isSafeLeafName leafName) || hostFileSegs.Length = 0 then
            VfsScope.Err VfsScope.InvalidPath
        else
            let singleFileStore : VfsScope.BackingStore = {
                Stat = fun segs ->
                    if segs.Length = 0 then
                        let dirStat : VfsScope.Stat = { Kind = VfsScope.Dir; Size = 0L }
                        VfsScope.Ok dirStat
                    elif segs.Length = 1 && segs.[0] = leafName then
                        hostBacking.Stat hostFileSegs
                    else
                        VfsScope.Err VfsScope.NotFound
                List = fun segs ->
                    if segs.Length = 0 then
                        match hostBacking.Stat hostFileSegs with
                        | VfsScope.Ok st when st.Kind = VfsScope.File ->
                            let entry : VfsScope.DirEntry = { Name = leafName; Kind = VfsScope.File; Size = st.Size }
                            VfsScope.Ok [| entry |]
                        | VfsScope.Err VfsScope.NotFound ->
                            VfsScope.Ok [||]
                        | VfsScope.Ok _ ->
                            VfsScope.Err VfsScope.Denied
                        | VfsScope.Err e -> VfsScope.Err e
                    else
                        VfsScope.Err VfsScope.NotDirectory
                ReadFile = fun segs ->
                    if segs.Length = 1 && segs.[0] = leafName then
                        hostBacking.ReadFile hostFileSegs
                    else
                        VfsScope.Err VfsScope.NotFound
                WriteFile = fun segs data ->
                    if segs.Length = 1 && segs.[0] = leafName then
                        hostBacking.WriteFile hostFileSegs data
                    else
                        VfsScope.Err VfsScope.Denied
                Delete = fun _ -> VfsScope.Err VfsScope.Denied
                Mkdir = fun _ -> VfsScope.Err VfsScope.Denied
            }
            let provider = VfsScope.createProvider singleFileStore
            VfsScope.issueRootGrant provider holderId "" rights byteQuota 1
}

// ============================================================================
// PowerboxPortalCap (Attenuable, Revocable, Badge-Bound Capability)
// ============================================================================

type PowerboxPortalCap = {
    CompartmentId: int64
    Badge: CompartmentBadge
    Rights: PowerboxPortalRights
    UiPort: PowerboxUiPort
    GrantFactory: VfsScopeGrantFactory
    IconBudget: MemBudgetCap option
    RevNode: RevocationNode
}

let portalCapIsLive (cap: PowerboxPortalCap) : bool =
    isNodeLive cap.RevNode

let createPortalCap
    (compartmentId: int64)
    (badge: CompartmentBadge)
    (rights: PowerboxPortalRights)
    (uiPort: PowerboxUiPort)
    (grantFactory: VfsScopeGrantFactory)
    (iconBudget: MemBudgetCap option)
    : HvCapResult<PowerboxPortalCap> =
    if compartmentId <= 0L then Err InvalidArg
    else
        Ok {
            CompartmentId = compartmentId
            Badge = badge
            Rights = rights
            UiPort = uiPort
            GrantFactory = grantFactory
            IconBudget = iconBudget
            RevNode = createRootRevocation ()
        }

/// Monotonically attenuate a PowerboxPortalCap: narrower rights/quotas + independent child revocation.
let attenuatePortalCap (parent: PowerboxPortalCap) (subRights: PowerboxPortalRights) : HvCapResult<PowerboxPortalCap> =
    if not (portalCapIsLive parent) then Err Revoked
    elif not (portalRightsSubset subRights parent.Rights) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok { parent with Rights = subRights; RevNode = childRev }

/// Atomically revoke a PowerboxPortalCap and fire all teardown hooks.
let revokePortalCap (cap: PowerboxPortalCap) : unit =
    revokeNode cap.RevNode

// ============================================================================
// Strict Input Validation (URLs, App IDs, Display Names, Args, Hex)
// ============================================================================

let private toLowerAscii (c: char) : char =
    let n = int c
    if n >= 65 && n <= 90 then char (n + 32) else c

let private startsWithCaseInsensitive (s: string) (prefixLower: string) : bool =
    if s.Length < prefixLower.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefixLower.Length do
            if toLowerAscii s.[i] <> prefixLower.[i] then ok <- false
            i <- i + 1
        ok

/// Strictly validate a guest-supplied URL for OpenUrl:
///   - ONLY `https://` or `http://` schemes (case-insensitive)
///   - Rejects `file://`, `javascript:`, `data:`, `vbscript:`, `ftp://`, `about:`, etc.
///   - Rejects ALL ASCII control characters (< 0x20, 0x7F), non-ASCII (>= 0x80),
///     whitespace, backslashes, NUL, empty host, and `@` authority spoofing.
let validateHttpUrl (maxLen: int) (url: string) : PortalResult<string> =
    let limit = if maxLen <= 0 then 2048 else maxLen
    if url.Length = 0 || url.Length > limit then
        PortalErr (PortalInvalidUrl "invalid_url_length")
    else
        let mutable badChar = false
        let mutable i = 0
        while not badChar && i < url.Length do
            let c = int url.[i]
            if c <= 0x20 || c >= 0x7F || url.[i] = '\\' then badChar <- true
            i <- i + 1
        if badChar then
            PortalErr (PortalInvalidUrl "forbidden_url_char")
        else
            let schemeLen =
                if startsWithCaseInsensitive url "https://" then 8
                elif startsWithCaseInsensitive url "http://" then 7
                else 0
            if schemeLen = 0 then
                PortalErr (PortalInvalidUrl "disallowed_scheme")
            else
                // Extract host authority up to first '/', '?', or '#'
                let mutable endAuth = schemeLen
                while endAuth < url.Length && url.[endAuth] <> '/' && url.[endAuth] <> '?' && url.[endAuth] <> '#' do
                    endAuth <- endAuth + 1
                let authLen = endAuth - schemeLen
                if authLen <= 0 then
                    PortalErr (PortalInvalidUrl "empty_host")
                else
                    // Validate authority characters (reject '@' credential spoofing and invalid host chars)
                    let mutable authOk = true
                    let mutable j = schemeLen
                    while authOk && j < endAuth do
                        let ch = url.[j]
                        let okCh =
                            (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                            (ch >= '0' && ch <= '9') || ch = '.' || ch = '-' || ch = ':' || ch = '[' || ch = ']'
                        if not okCh then authOk <- false
                        j <- j + 1
                    if not authOk || url.[schemeLen] = '.' || url.[schemeLen] = '-' then
                        PortalErr (PortalInvalidUrl "invalid_host")
                    else
                        PortalOk url

let validateAppId (appId: string) : bool =
    if appId.Length = 0 || appId.Length > 128 then false
    else
        let mutable ok = true
        let mutable prevDot = false
        let mutable i = 0
        while ok && i < appId.Length do
            let ch = appId.[i]
            let valid =
                (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                (ch >= '0' && ch <= '9') || ch = '.' || ch = '_' || ch = '-'
            if not valid then ok <- false
            elif ch = '.' && prevDot then ok <- false // reject ".."
            prevDot <- (ch = '.')
            i <- i + 1
        ok && appId.[0] <> '.' && appId.[appId.Length - 1] <> '.'

let validatePrintableAscii (maxLen: int) (allowEmpty: bool) (s: string) : bool =
    if s.Length > maxLen then false
    elif s.Length = 0 then allowEmpty
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < s.Length do
            let c = int s.[i]
            if c < 0x20 || c >= 0x7F then ok <- false
            i <- i + 1
        ok

let private hexVal (ch: char) : int =
    let c = int ch
    if c >= 48 && c <= 57 then c - 48
    elif c >= 97 && c <= 102 then c - 87
    elif c >= 65 && c <= 70 then c - 55
    else -1

let private decodeHexBytes (maxBytes: int) (hex: string) : byte[] option =
    if hex.Length = 0 then Some [||]
    elif (hex.Length &&& 1) <> 0 || (hex.Length / 2) > maxBytes then None
    else
        let n = hex.Length / 2
        let out = Array.zeroCreate<byte> n
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let hi = hexVal hex.[i * 2]
            let lo = hexVal hex.[i * 2 + 1]
            if hi < 0 || lo < 0 then ok <- false
            else out.[i] <- byte ((hi <<< 4) ||| lo)
            i <- i + 1
        if ok then Some out else None

let private formatDecI64 (v: int64) : string =
    if v = 0L then "0"
    else
        let neg = v < 0L
        let mutable cur = if neg then -v else v
        let digits = ResizeArray<char>()
        while cur > 0L do
            digits.Add (char (48 + int (cur % 10L)))
            cur <- cur / 10L
        if neg then digits.Add '-'
        let arr = Array.zeroCreate<char> digits.Count
        for i = 0 to digits.Count - 1 do
            arr.[i] <- digits.[digits.Count - 1 - i]
        System.String(arr)

// ============================================================================
// Portal Session State (/portal/ Grants + Tagged .desktop Registry + Vsock RCT1)
// ============================================================================

type PortalFileGrantEntry = {
    Token: string
    LeafName: string
    GuestPath: string
    Writable: bool
    Grant: VfsScope.Grant
    mutable Active: bool
}

type PortalTelemetry = {
    mutable FileGrantsMinted: int64
    mutable FileGrantsRevoked: int64
    mutable UrlsApproved: int64
    mutable UrlsBlocked: int64
    mutable AppsRegistered: int64
    mutable AppsLaunched: int64
    mutable RevokedOpsRejected: int64
}

type PortalService = {
    Cap: PowerboxPortalCap
    FileGrants: ResizeArray<PortalFileGrantEntry>
    DesktopApps: ResizeArray<RegisteredDesktopApp>
    Decoder: Rct1Decoder
    Telemetry: PortalTelemetry
    mutable NextGrantSeq: int64
    mutable ShutDown: bool
    mutable AttachedMux: (VsockMux * int) option
}

let activeFileGrantCount (svc: PortalService) : int =
    let mutable n = 0
    for i = 0 to svc.FileGrants.Count - 1 do
        if svc.FileGrants.[i].Active && VfsScope.isLive svc.FileGrants.[i].Grant then n <- n + 1
    n

let registeredAppCount (svc: PortalService) : int =
    svc.DesktopApps.Count

let private revokeAllGrantsInternal (svc: PortalService) : unit =
    let mutable i = svc.FileGrants.Count - 1
    while i >= 0 do
        let g = svc.FileGrants.[i]
        if g.Active then
            g.Active <- false
            VfsScope.revoke g.Grant
            svc.Telemetry.FileGrantsRevoked <- svc.Telemetry.FileGrantsRevoked + 1L
        i <- i - 1
    svc.FileGrants.Clear ()

let private clearAllDesktopAppsInternal (svc: PortalService) : unit =
    let mutable i = svc.DesktopApps.Count - 1
    while i >= 0 do
        let app = svc.DesktopApps.[i]
        svc.Cap.UiPort.OnDesktopAppRemoved app.AppId
        match app.IconRegion with
        | Some reg -> MemRegionCap.release reg
        | None -> ()
        i <- i - 1
    svc.DesktopApps.Clear ()

/// Clean compartment shutdown / live portal revocation: atomically revokes every
/// minted `/portal/` VfsScope.Grant, unregisters every tagged `.desktop` app,
/// releases all icon MemRegionCaps, and resets any bound vsock stream.
let shutdownPortalService (svc: PortalService) : unit =
    if not svc.ShutDown then
        svc.ShutDown <- true
        revokeAllGrantsInternal svc
        clearAllDesktopAppsInternal svc
        resetRct1Decoder svc.Decoder
        match svc.AttachedMux with
        | Some (mux, sid) ->
            svc.AttachedMux <- None
            hostReset mux sid |> ignore
        | None -> ()

/// Create a virtio-portal service wired strictly to an attenuated PowerboxPortalCap.
let createPortalService (cap: PowerboxPortalCap) : HvCapResult<PortalService> =
    if not (portalCapIsLive cap) then Err Revoked
    else
        let svc : PortalService = {
            Cap = cap
            FileGrants = ResizeArray<PortalFileGrantEntry>()
            DesktopApps = ResizeArray<RegisteredDesktopApp>()
            Decoder = createRct1Decoder 131072
            Telemetry = {
                FileGrantsMinted = 0L
                FileGrantsRevoked = 0L
                UrlsApproved = 0L
                UrlsBlocked = 0L
                AppsRegistered = 0L
                AppsLaunched = 0L
                RevokedOpsRejected = 0L
            }
            NextGrantSeq = 1L
            ShutDown = false
            AttachedMux = None
        }
        match registerRevocationHook cap.RevNode (fun () -> shutdownPortalService svc) with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () -> Ok svc

let private checkPortalLive (svc: PortalService) : bool =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then
        shutdownPortalService svc
        svc.Telemetry.RevokedOpsRejected <- svc.Telemetry.RevokedOpsRejected + 1L
        false
    else true

// ============================================================================
// Core Portal Operations (OpenFileDialog, SaveFileDialog, OpenUrl, Apps)
// ============================================================================

let private runFileDialog (svc: PortalService) (isSave: bool) (title: string) (suggestedName: string) : PortalResult<PortalFileGrantEntry> =
    if not (checkPortalLive svc) then PortalErr PortalRevoked
    elif (isSave && not svc.Cap.Rights.AllowSaveFile) || (not isSave && not svc.Cap.Rights.AllowOpenFile) then
        PortalErr PortalDenied
    elif not (validatePrintableAscii 128 true title) || not (validatePrintableAscii 128 true suggestedName) then
        PortalErr (PortalInvalidArg "invalid_dialog_text")
    elif activeFileGrantCount svc >= svc.Cap.Rights.MaxActiveFileGrants then
        PortalErr PortalQuotaExceeded
    else
        let prompt : FileDialogPrompt = { Title = title; SuggestedName = suggestedName; IsSave = isSave }
        let selection =
            if isSave then svc.Cap.UiPort.PromptSaveFile svc.Cap.Badge prompt
            else svc.Cap.UiPort.PromptOpenFile svc.Cap.Badge prompt
        // Re-check liveness in case the compartment was revoked while UI prompt ran!
        if not (checkPortalLive svc) then PortalErr PortalRevoked
        else
            match selection with
            | FileCancelled -> PortalErr PortalCancelled
            | FileDenied _ -> PortalErr PortalDenied
            | FileApproved (leafName, hostBacking, hostFileSegs, writableFlag) ->
                if not (isSafeLeafName leafName) then
                    PortalErr (PortalInvalidArg "unsafe_leaf_name")
                else
                    // OpenFileDialog is ALWAYS ReadOnly regardless of UI flag; SaveFileDialog is ReadWrite if approved.
                    let grantRights = if isSave && writableFlag then VfsScope.ReadWrite else VfsScope.ReadOnly
                    match svc.Cap.GrantFactory.MintSingleFileGrant svc.Cap.CompartmentId hostBacking hostFileSegs leafName grantRights svc.Cap.Rights.MaxFileGrantBytes with
                    | VfsScope.Err e -> PortalErr (PortalGrantFailed e)
                    | VfsScope.Ok vfsGrant ->
                        let seq = svc.NextGrantSeq
                        svc.NextGrantSeq <- seq + 1L
                        let token = "g" + formatDecI64 seq
                        let guestPath = "/portal/" + token + "/" + leafName
                        let entry : PortalFileGrantEntry = {
                            Token = token
                            LeafName = leafName
                            GuestPath = guestPath
                            Writable = (grantRights = VfsScope.ReadWrite)
                            Grant = vfsGrant
                            Active = true
                        }
                        svc.FileGrants.Add entry
                        svc.Telemetry.FileGrantsMinted <- svc.Telemetry.FileGrantsMinted + 1L
                        PortalOk entry

let openFileDialog (svc: PortalService) (title: string) (suggestedName: string) : PortalResult<PortalFileGrantEntry> =
    runFileDialog svc false title suggestedName

let saveFileDialog (svc: PortalService) (title: string) (suggestedName: string) : PortalResult<PortalFileGrantEntry> =
    runFileDialog svc true title suggestedName

let revokeFileGrant (svc: PortalService) (token: string) : PortalResult<unit> =
    let mutable found = -1
    let mutable i = 0
    while i < svc.FileGrants.Count && found < 0 do
        if svc.FileGrants.[i].Token = token && svc.FileGrants.[i].Active then found <- i
        i <- i + 1
    if found < 0 then PortalErr PortalNotFound
    else
        let g = svc.FileGrants.[found]
        g.Active <- false
        VfsScope.revoke g.Grant
        svc.Telemetry.FileGrantsRevoked <- svc.Telemetry.FileGrantsRevoked + 1L
        PortalOk ()

/// Validate URL scheme/characters and ask trusted Powerbox UI before launching host browser.
let openUrl (svc: PortalService) (url: string) : PortalResult<unit> =
    if not (checkPortalLive svc) then PortalErr PortalRevoked
    elif not svc.Cap.Rights.AllowOpenUrl then
        svc.Telemetry.UrlsBlocked <- svc.Telemetry.UrlsBlocked + 1L
        PortalErr PortalDenied
    else
        match validateHttpUrl svc.Cap.Rights.MaxUrlLength url with
        | PortalErr e ->
            svc.Telemetry.UrlsBlocked <- svc.Telemetry.UrlsBlocked + 1L
            PortalErr e
        | PortalOk cleanUrl ->
            match svc.Cap.UiPort.PromptOpenUrl svc.Cap.Badge cleanUrl with
            | PortalUserCancelled ->
                svc.Telemetry.UrlsBlocked <- svc.Telemetry.UrlsBlocked + 1L
                PortalErr PortalCancelled
            | PortalUiDenied _ ->
                svc.Telemetry.UrlsBlocked <- svc.Telemetry.UrlsBlocked + 1L
                PortalErr PortalDenied
            | PortalApproved ->
                if not (checkPortalLive svc) then PortalErr PortalRevoked
                elif svc.Cap.UiPort.LaunchHostBrowser svc.Cap.Badge cleanUrl then
                    svc.Telemetry.UrlsApproved <- svc.Telemetry.UrlsApproved + 1L
                    PortalOk ()
                else
                    PortalErr PortalDenied

/// Register a guest `.desktop` entry strictly tagged with the compartment's unforgeable badge.
let registerDesktopApp (svc: PortalService) (appId: string) (name: string) (iconBuf: byte[]) : PortalResult<RegisteredDesktopApp> =
    if not (checkPortalLive svc) then PortalErr PortalRevoked
    elif not svc.Cap.Rights.AllowRegisterDesktopApp then PortalErr PortalDenied
    elif not (validateAppId appId) then PortalErr (PortalInvalidArg "invalid_app_id")
    elif not (validatePrintableAscii 128 false name) then PortalErr (PortalInvalidArg "invalid_app_name")
    elif iconBuf.Length > svc.Cap.Rights.MaxIconBytes then PortalErr PortalQuotaExceeded
    else
        // Check if updating an existing appId or adding a new one within quota.
        let mutable existingIdx = -1
        let mutable i = 0
        while i < svc.DesktopApps.Count && existingIdx < 0 do
            if svc.DesktopApps.[i].AppId = appId then existingIdx <- i
            i <- i + 1
        if existingIdx < 0 && svc.DesktopApps.Count >= svc.Cap.Rights.MaxRegisteredApps then
            PortalErr PortalQuotaExceeded
        else
            let iconRegResult : PortalResult<MemRegionCap option> =
                if iconBuf.Length = 0 then PortalOk None
                else
                    match svc.Cap.IconBudget with
                    | None -> PortalOk None
                    | Some budget ->
                        let allocLen = ((int64 iconBuf.Length + PageSize64 - 1L) / PageSize64) * PageSize64
                        match allocRegion budget allocLen rightsReadWrite with
                        | MemResult.Err MemError.QuotaExceeded -> PortalErr PortalQuotaExceeded
                        | MemResult.Err _ -> PortalErr PortalDenied
                        | MemResult.Ok reg ->
                            match writeBytes reg 0L iconBuf 0 iconBuf.Length with
                            | MemResult.Err _ ->
                                MemRegionCap.release reg
                                PortalErr PortalDenied
                            | MemResult.Ok () -> PortalOk (Some reg)
            match iconRegResult with
            | PortalErr e -> PortalErr e
            | PortalOk iconReg ->
                let tag = badgeTag svc.Cap.Badge
                let entry : RegisteredDesktopApp = {
                    AppId = appId
                    Name = name
                    DisplayName = "[" + tag + "] " + name
                    CompartmentId = svc.Cap.CompartmentId
                    Badge = svc.Cap.Badge
                    BadgeTag = tag
                    IconLength = iconBuf.Length
                    IconRegion = iconReg
                }
                if existingIdx >= 0 then
                    match svc.DesktopApps.[existingIdx].IconRegion with
                    | Some oldReg -> MemRegionCap.release oldReg
                    | None -> ()
                    svc.DesktopApps.[existingIdx] <- entry
                else
                    svc.DesktopApps.Add entry
                svc.Cap.UiPort.OnDesktopAppRegistered entry
                svc.Telemetry.AppsRegistered <- svc.Telemetry.AppsRegistered + 1L
                PortalOk entry

let unregisterDesktopApp (svc: PortalService) (appId: string) : PortalResult<unit> =
    if not (checkPortalLive svc) then PortalErr PortalRevoked
    else
        let mutable found = -1
        let mutable i = 0
        while i < svc.DesktopApps.Count && found < 0 do
            if svc.DesktopApps.[i].AppId = appId then found <- i
            i <- i + 1
        if found < 0 then PortalErr PortalNotFound
        else
            let app = svc.DesktopApps.[found]
            svc.DesktopApps.RemoveAt found
            svc.Cap.UiPort.OnDesktopAppRemoved app.AppId
            match app.IconRegion with
            | Some reg -> MemRegionCap.release reg
            | None -> ()
            PortalOk ()

/// Launch an app strictly registered within THIS compartment, carrying its unforgeable badge.
let launchApp (svc: PortalService) (appId: string) (args: string) : PortalResult<unit> =
    if not (checkPortalLive svc) then PortalErr PortalRevoked
    elif not svc.Cap.Rights.AllowLaunchApp then PortalErr PortalDenied
    elif not (validateAppId appId) || not (validatePrintableAscii 512 true args) then
        PortalErr (PortalInvalidArg "invalid_launch_args")
    else
        let mutable found = false
        let mutable i = 0
        while i < svc.DesktopApps.Count && not found do
            if svc.DesktopApps.[i].AppId = appId then found <- true
            i <- i + 1
        if not found then PortalErr PortalNotFound
        elif svc.Cap.UiPort.OnAppLaunched svc.Cap.Badge appId args then
            svc.Telemetry.AppsLaunched <- svc.Telemetry.AppsLaunched + 1L
            PortalOk ()
        else
            PortalErr PortalDenied

// ============================================================================
// Guest virtio-fs `/portal/` Subtree Projection (Strictly via VfsScope.Grant!)
// ============================================================================

let private findGrantByToken (svc: PortalService) (token: string) : PortalFileGrantEntry option =
    let mutable found = None
    let mutable i = 0
    while i < svc.FileGrants.Count && found.IsNone do
        let g = svc.FileGrants.[i]
        if g.Token = token then found <- Some g
        i <- i + 1
    found

/// Parse a guest path relative to `/portal/` (e.g. `g1/budget.pdf` or `/portal/g1/budget.pdf`).
/// Note: traversal segments (`..`), leading `/` outside `/portal/`, or NUL are forwarded
/// straight into VfsScope.validatePath or rejected immediately here!
let private parsePortalSubpath (guestPath: string) : (string * string) option =
    let rel =
        if guestPath.Length >= 8 && guestPath.Substring(0, 8) = "/portal/" then
            guestPath.Substring(8)
        else guestPath
    let mutable slash = -1
    let mutable i = 0
    while i < rel.Length && slash < 0 do
        if rel.[i] = '/' then slash <- i
        i <- i + 1
    if slash <= 0 then None
    else
        let token = rel.Substring(0, slash)
        let inner = rel.Substring(slash + 1)
        Some (token, inner)

let portalVfsRead (svc: PortalService) (guestPath: string) : VfsScope.ScopeResult<byte[]> =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then VfsScope.Err VfsScope.Revoked
    else
        match parsePortalSubpath guestPath with
        | None -> VfsScope.Err VfsScope.InvalidPath
        | Some (token, innerPath) ->
            match findGrantByToken svc token with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some entry ->
                if not entry.Active then VfsScope.Err VfsScope.Revoked
                else VfsScope.read entry.Grant innerPath

let portalVfsWrite (svc: PortalService) (guestPath: string) (data: byte[]) : VfsScope.ScopeResult<unit> =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then VfsScope.Err VfsScope.Revoked
    else
        match parsePortalSubpath guestPath with
        | None -> VfsScope.Err VfsScope.InvalidPath
        | Some (token, innerPath) ->
            match findGrantByToken svc token with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some entry ->
                if not entry.Active then VfsScope.Err VfsScope.Revoked
                else VfsScope.write entry.Grant innerPath data

let portalVfsStat (svc: PortalService) (guestPath: string) : VfsScope.ScopeResult<VfsScope.Stat> =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then VfsScope.Err VfsScope.Revoked
    else
        match parsePortalSubpath guestPath with
        | None -> VfsScope.Err VfsScope.InvalidPath
        | Some (token, innerPath) ->
            match findGrantByToken svc token with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some entry ->
                if not entry.Active then VfsScope.Err VfsScope.Revoked
                else VfsScope.stat entry.Grant innerPath

let portalVfsList (svc: PortalService) (token: string) : VfsScope.ScopeResult<VfsScope.DirEntry[]> =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then VfsScope.Err VfsScope.Revoked
    else
        match findGrantByToken svc token with
        | None -> VfsScope.Err VfsScope.NotFound
        | Some entry ->
            if not entry.Active then VfsScope.Err VfsScope.Revoked
            else VfsScope.list entry.Grant ""

// ============================================================================
// RCT1-over-Vsock Wire Dispatch (HvVsock port VSOCK_PORT_PORTAL = 5001)
// ============================================================================

let private findJsonField (fields: (string * string)[]) (key: string) : string =
    let mutable v = ""
    let mutable i = 0
    while i < fields.Length do
        let (k, fv) = fields.[i]
        if k = key then v <- fv
        i <- i + 1
    v

let private portalErrorReason (e: PortalError) : string =
    match e with
    | PortalRevoked -> "revoked"
    | PortalDenied -> "denied"
    | PortalCancelled -> "cancelled"
    | PortalInvalidUrl reason -> reason
    | PortalInvalidArg reason -> reason
    | PortalQuotaExceeded -> "quota_exceeded"
    | PortalNotFound -> "not_found"
    | PortalGrantFailed _ -> "grant_failed"

let dispatchRct1Frame (svc: PortalService) (frame: Rct1Frame) : byte[] =
    let encodeReply (ok: bool) (body: string) : byte[] =
        let opt = if ok then rct1EncodeOk body else rct1EncodeErr body
        match opt with
        | Some b -> b
        | None -> [||]
    if not (checkPortalLive svc) then
        encodeReply false "revoked"
    else
        match rct1ParseFlatStringJson frame.Payload false with
        | Result.Error reason -> encodeReply false reason
        | Result.Ok fields ->
            if frame.MsgType = RCT1_PORTAL_FILE_OPEN then
                let title = findJsonField fields "title"
                let suggested = findJsonField fields "suggested"
                match openFileDialog svc title suggested with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk g ->
                    let json =
                        "{\"status\":\"granted\",\"token\":\"" + rct1JsonEscape g.Token +
                        "\",\"guest_path\":\"" + rct1JsonEscape g.GuestPath +
                        "\",\"writable\":\"0\"}"
                    encodeReply true json

            elif frame.MsgType = RCT1_PORTAL_FILE_SAVE then
                let title = findJsonField fields "title"
                let suggested = findJsonField fields "suggested"
                match saveFileDialog svc title suggested with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk g ->
                    let json =
                        "{\"status\":\"granted\",\"token\":\"" + rct1JsonEscape g.Token +
                        "\",\"guest_path\":\"" + rct1JsonEscape g.GuestPath +
                        "\",\"writable\":\"" + (if g.Writable then "1" else "0") + "\"}"
                    encodeReply true json

            elif frame.MsgType = RCT1_PORTAL_REVOKE_GRANT then
                let token = findJsonField fields "token"
                match revokeFileGrant svc token with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk () -> encodeReply true "{\"status\":\"revoked\"}"

            elif frame.MsgType = RCT1_PORTAL_OPEN_URI then
                let url = findJsonField fields "url"
                let uri = if url.Length > 0 then url else findJsonField fields "uri"
                match openUrl svc uri with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk () -> encodeReply true "{\"status\":\"opened\"}"

            elif frame.MsgType = RCT1_PORTAL_REGISTER_APP then
                // Note: any guest-supplied "badge" or "compartment" field is IGNORED!
                // The desktop entry is strictly tagged with svc.Cap.Badge.
                let appId = findJsonField fields "app_id"
                let name = findJsonField fields "name"
                let iconHex = findJsonField fields "icon_hex"
                match decodeHexBytes svc.Cap.Rights.MaxIconBytes iconHex with
                | None -> encodeReply false "invalid_icon"
                | Some iconBytes ->
                    match registerDesktopApp svc appId name iconBytes with
                    | PortalErr e -> encodeReply false (portalErrorReason e)
                    | PortalOk app ->
                        let json =
                            "{\"status\":\"registered\",\"app_id\":\"" + rct1JsonEscape app.AppId +
                            "\",\"badge\":\"" + rct1JsonEscape app.BadgeTag +
                            "\",\"display_name\":\"" + rct1JsonEscape app.DisplayName + "\"}"
                        encodeReply true json

            elif frame.MsgType = RCT1_PORTAL_UNREGISTER_APP then
                let appId = findJsonField fields "app_id"
                match unregisterDesktopApp svc appId with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk () -> encodeReply true "{\"status\":\"unregistered\"}"

            elif frame.MsgType = RCT1_PORTAL_LAUNCH_APP then
                let appId = findJsonField fields "app_id"
                let args = findJsonField fields "args"
                match launchApp svc appId args with
                | PortalErr e -> encodeReply false (portalErrorReason e)
                | PortalOk () ->
                    let json =
                        "{\"status\":\"launched\",\"app_id\":\"" + rct1JsonEscape appId +
                        "\",\"badge\":\"" + rct1JsonEscape (badgeTag svc.Cap.Badge) + "\"}"
                    encodeReply true json

            elif frame.MsgType = RCT1_PORTAL_LIST_APPS then
                let mutable sb = "{\"badge\":\"" + rct1JsonEscape (badgeTag svc.Cap.Badge) + "\",\"count\":\"" + formatDecI64 (int64 svc.DesktopApps.Count) + "\"}"
                encodeReply true sb

            else
                encodeReply false "unsupported"

/// Feed raw bytes from a vsock portal stream (port 5001) and emit encoded RCT1 replies.
let feedPortalBytes (svc: PortalService) (chunk: byte[]) (off: int) (len: int) (emitReply: byte[] -> unit) : bool =
    if svc.ShutDown || not (portalCapIsLive svc.Cap) then
        shutdownPortalService svc
        match rct1EncodeErr "revoked" with
        | Some b -> emitReply b
        | None -> ()
        false
    else
        match rct1Feed svc.Decoder chunk off len with
        | Result.Error reason ->
            match rct1EncodeErr reason with
            | Some b -> emitReply b
            | None -> ()
            false
        | Result.Ok frames ->
            let mutable i = 0
            while i < frames.Length do
                let reply = dispatchRct1Frame svc frames.[i]
                if reply.Length > 0 then emitReply reply
                i <- i + 1
            not svc.ShutDown

/// Listen on VSOCK_PORT_PORTAL (5001) in `mux` and pump any connected portal stream
/// directly through `svc`, sending encoded RCT1 replies back over `mux`.
let listenPortalPort (mux: VsockMux) : bool =
    listenPort mux VSOCK_PORT_PORTAL

let pumpPortalMux (mux: VsockMux) (svc: PortalService) : int =
    let mutable framesHandled = 0
    let rxScratch = Array.zeroCreate<byte> 16384
    let mutable sid = 0
    while sid < maxStreams do
        if streamState mux sid = Connected && streamHostPort mux sid = VSOCK_PORT_PORTAL then
            svc.AttachedMux <- Some (mux, sid)
            let got = hostRecv mux sid rxScratch 0 rxScratch.Length
            if got > 0 then
                let ok =
                    feedPortalBytes svc rxScratch 0 got (fun reply ->
                        hostSend mux sid reply 0 reply.Length |> ignore
                        framesHandled <- framesHandled + 1)
                if not ok then
                    hostReset mux sid |> ignore
        sid <- sid + 1
    framesHandled
