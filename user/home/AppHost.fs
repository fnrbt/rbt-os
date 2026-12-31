module AppHost1

// ============================================================================
// AppHost/1 — Real In-OS App Host Capability Interface, Persisted App State
// Association Table (`RootAppHost`), Composable Interposition Wrappers
// (`bindCompositor`, `filterApps`, `injectApps`, `denyCapabilities`), and
// Shared-State Native Apps (`Notes`, `CapInspector`).
//
// 100% pure F#, zero BCL (`System.*`), zero C code, compiles directly into
// freestanding `BOOTX64.EFI` (`os/files_desktop.txt`).
//
// Architectural Invariants:
// 1. Neither `DesktopHome`, `MobileHome`, nor `ScopedRdpHome` ever holds raw
//    storage (`BlockPool`, `VfsScope` root, or `Packages.PackageStore`).
//    All shells receive ONLY an `AppHost/1` capability (`AppHostCap`) and
//    their own `CompositSlot` (`raw_storage_leak=0`).
// 2. `RootAppHost` lives strictly inside `profiles-provider` and owns the
//    private association table:
//    `app_id -> { persisted VfsScope doc, seq, live surfaces, attached slots,
//                 saved capability grants, revoked caps, VfsReadOnly flag }`.
// 3. Launching the same `app_id` (e.g. `notes`) from `DesktopHome` and then
//    from nested `MobileHome` attaches a second compositor surface in
//    `mobile-subsurface` to the EXACT SAME persisted app state (`shared_attach=1`).
// 4. `filterApps`, `injectApps`, `bindCompositor`, and `denyCapabilities` are
//    pure composable `AppHostCap -> AppHostCap` wrappers enforced fail-closed.
// ============================================================================

open Units
open Base
open Page
open Ipc
open Proc
open Rbt.Renderer
open Rbt.Renderer.Types

// Slot routing tags carried through AppManager launch argCode so
// `profiles-provider` records the exact compositor slot on multi-surface attach.
[<Literal>]
let SlotArgDesktop = 0
[<Literal>]
let SlotArgMobile = 101
[<Literal>]
let SlotArgScopedRdp = 102

let slotNameForArg (argCode: int) : string =
    if argCode = SlotArgMobile then "mobile-subsurface"
    elif argCode = SlotArgScopedRdp then "scoped-rdp-subsurface"
    else "desktop-composit"

[<Literal>]
let capMaskVfsRw = 1
[<Literal>]
let capMaskNet = 2
[<Literal>]
let capMaskClipboard = 4
[<Literal>]
let capMaskNotify = 8

/// Server-side policy check enforced inside `profiles-provider` / `RootAppHost`:
/// scoped slots NEVER launch disallowed apps even if a client sends a raw IPC launch.
let isAppAllowedForSlotArg (appId: string) (argCode: int) : bool =
    if argCode = SlotArgScopedRdp then
        appId = "notes" || appId = "cap-inspector"
    elif argCode = SlotArgMobile then
        appId <> "mobile-home" && appId <> "scoped-rdp" && appId <> "machines"
    else
        true

/// Server-side capability denial mask enforced per compositor slot.
let deniedCapMaskForSlotArg (argCode: int) : int =
    if argCode = SlotArgScopedRdp then capMaskClipboard ||| capMaskNet
    else 0

// ============================================================================
// Core `AppHost/1` Protocol Types
// ============================================================================

type AppCapKind =
    | VfsRwCap
    | VfsRoCap
    | NetCap
    | GpuCap
    | ClipboardCap
    | NotifyCap
    | PackageReadCap

let capLabel (c: AppCapKind) : string =
    match c with
    | VfsRwCap -> "Vfs/1[RW]"
    | VfsRoCap -> "Vfs/1[RO]"
    | NetCap -> "Net/1"
    | GpuCap -> "Gpu/1"
    | ClipboardCap -> "Clipboard"
    | NotifyCap -> "Notify/1"
    | PackageReadCap -> "PkgRead"

let isSameCapKind (a: AppCapKind) (b: AppCapKind) : bool =
    match a, b with
    | VfsRwCap, VfsRwCap
    | VfsRoCap, VfsRoCap
    | NetCap, NetCap
    | GpuCap, GpuCap
    | ClipboardCap, ClipboardCap
    | NotifyCap, NotifyCap
    | PackageReadCap, PackageReadCap -> true
    | _ -> false

let containsCap (caps: AppCapKind[]) (target: AppCapKind) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < caps.Length do
        if isSameCapKind caps.[i] target then found <- true
        i <- i + 1
    found

let removeCaps (caps: AppCapKind[]) (blocked: AppCapKind[]) : AppCapKind[] =
    let mutable count = 0
    for i = 0 to caps.Length - 1 do
        if not (containsCap blocked caps.[i]) then count <- count + 1
    let out = Array.zeroCreate<AppCapKind> count
    let mutable w = 0
    for i = 0 to caps.Length - 1 do
        if not (containsCap blocked caps.[i]) then
            out.[w] <- caps.[i]
            w <- w + 1
    out

let declaredCapsForProfile (id: string) : AppCapKind[] =
    match id with
    | "notes" -> [| VfsRwCap; GpuCap; ClipboardCap |]
    | "cap-inspector" -> [| VfsRoCap; GpuCap |]
    | "browser" -> [| NetCap; GpuCap; VfsRwCap; ClipboardCap |]
    | "ssh-term" -> [| NetCap; GpuCap; ClipboardCap |]
    | "containers" | "dinah-repl" | "app-store" -> [| NetCap; GpuCap; VfsRwCap |]
    | "mobile-home" | "scoped-rdp" -> [| GpuCap |]
    | _ -> [| GpuCap; VfsRoCap |]

type CompositSlot =
    { SlotId: string
      OwnerShell: string
      Width: int
      Height: int
      ArgCode: int }

type AppManifest =
    { AppId: string
      Label: string
      Badge: string
      DefaultW: int
      DefaultH: int
      WindowFactory: bool
      DeclaredCaps: AppCapKind[]
      IsLocalInjected: bool }

type AppHostError =
    | DeniedByFilter of appId: string
    | DeniedByCapAttenuation of capName: string
    | DeniedReadOnly of detail: string
    | UnknownApp of appId: string
    | LaunchFailed of appId: string

type AppSessionInfo =
    { AppId: string
      SlotId: string
      EffectiveCaps: AppCapKind[] }

/// `AppHost/1` Capability Interface — the ONLY handle given to `DesktopHome`,
/// `MobileHome`, and `ScopedRdpHome`. Holds ZERO raw storage pointers.
[<NoEquality; NoComparison>]
type AppHostCap =
    { HostId: string
      ListApps: unit -> AppManifest[]
      Launch: string -> CompositSlot -> GpuPort -> int -> int -> int -> Result<AppSessionInfo, AppHostError>
      QueueLaunch: string -> CompositSlot -> GpuPort -> int -> int -> int -> Result<AppSessionInfo, AppHostError>
      Activate: string -> int -> Result<unit, AppHostError>
      QueueActivate: string -> int -> Result<unit, AppHostError>
      IsActivationOnly: string -> bool
      WatchCatalog: int -> bool
      ReceiveCatalog: int -> bool
      RespEvent: unit -> Event
      Close: unit -> unit }

let private manifestFromProfile (p: AppManager.ProfileInfo) : AppManifest =
    { AppId = p.Id
      Label = p.Label
      Badge = p.Badge
      DefaultW = p.DefaultW
      DefaultH = p.DefaultH
      WindowFactory = p.WindowFactory
      DeclaredCaps = declaredCapsForProfile p.Id
      IsLocalInjected = false }

let private findManifest (apps: AppManifest[]) (appId: string) : AppManifest option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < apps.Length do
        if apps.[i].AppId = appId then found <- Some apps.[i]
        i <- i + 1
    found

/// Construct an unprivileged `AppHost/1` client capability backed by an
/// `AppManager.Client` IPC lane. Exposes ZERO raw storage handles.
let fromAppManager (hostId: string) (defaultSlot: CompositSlot) (client: AppManager.Client) : AppHostCap =
    let listApps () =
        let raw = AppManager.list client
        Array.init raw.Length (fun i -> manifestFromProfile raw.[i])
    let doLaunch queued (appId: string) (slot: CompositSlot) (port: GpuPort) (w: int) (h: int) (argCode: int) =
        let effectiveArg = if argCode <> 0 then argCode else slot.ArgCode
        let apps = listApps ()
        match findManifest apps appId with
        | None ->
            gpuClosePort port
            Error (UnknownApp appId)
        | Some m ->
            let ok =
                if queued then AppManager.queueLaunch client appId port w h effectiveArg
                else AppManager.launch client appId port w h
            if ok then
                Ok { AppId = appId; SlotId = slot.SlotId; EffectiveCaps = m.DeclaredCaps }
            else
                Error (LaunchFailed appId)
    { HostId = hostId
      ListApps = listApps
      Launch = fun appId slot port w h argCode ->
          let effectiveArg = if argCode <> 0 then argCode else slot.ArgCode
          let apps = listApps ()
          match findManifest apps appId with
          | None ->
              gpuClosePort port
              Error (UnknownApp appId)
          | Some m ->
              // Use queueLaunch when carrying a non-zero slot arg so the
              // provider receives exact slot routing metadata.
              let ok =
                  if effectiveArg <> 0 then AppManager.queueLaunch client appId port w h effectiveArg
                  else AppManager.launch client appId port w h
              if ok then Ok { AppId = appId; SlotId = slot.SlotId; EffectiveCaps = m.DeclaredCaps }
              else Error (LaunchFailed appId)
      QueueLaunch = doLaunch true
      Activate = fun appId argCode ->
          if AppManager.activate client appId argCode then Ok ()
          else Error (UnknownApp appId)
      QueueActivate = fun appId argCode ->
          if AppManager.queueActivate client appId argCode then Ok ()
          else Error (UnknownApp appId)
      IsActivationOnly = fun appId -> AppManager.activateOnly client appId
      WatchCatalog = fun gen -> AppManager.watchCatalog client gen
      ReceiveCatalog = fun len -> AppManager.receiveCatalog client len
      RespEvent = fun () -> endpointRecvEvent client.Resp
      Close = fun () -> AppManager.closeClient client }

// ============================================================================
// Composable `AppHost/1` Capability Interposition Wrappers
// ============================================================================

/// 1. `bindCompositor`: Forces EVERY surface launched through this capability
///    to bind strictly inside `forcedSlot` (`mobile-subsurface`, etc.).
let bindCompositor (forcedSlot: CompositSlot) (inner: AppHostCap) : AppHostCap =
    { inner with
        HostId = inner.HostId + "|slot:" + forcedSlot.SlotId
        Launch = fun appId _ignoredSlot port w h _arg ->
            let cw = if forcedSlot.Width > 0 then min w forcedSlot.Width else w
            let ch = if forcedSlot.Height > 0 then min h forcedSlot.Height else h
            putS "[APPHOST] bind_compositor app="; putS appId
            putS " slot="; putS forcedSlot.SlotId; nl ()
            inner.Launch appId forcedSlot port cw ch forcedSlot.ArgCode
        QueueLaunch = fun appId _ignoredSlot port w h _arg ->
            let cw = if forcedSlot.Width > 0 then min w forcedSlot.Width else w
            let ch = if forcedSlot.Height > 0 then min h forcedSlot.Height else h
            inner.QueueLaunch appId forcedSlot port cw ch forcedSlot.ArgCode }

/// 2. `filterApps`: Hides disallowed apps from `ListApps()` AND rejects
///    `Launch` / `QueueLaunch` / `Activate` fail-closed (`DeniedByFilter`).
let filterApps (predicate: AppManifest -> bool) (inner: AppHostCap) : AppHostCap =
    let visible () =
        let all = inner.ListApps ()
        let mutable cnt = 0
        for i = 0 to all.Length - 1 do
            if predicate all.[i] then cnt <- cnt + 1
        let out = Array.zeroCreate<AppManifest> cnt
        let mutable w = 0
        for i = 0 to all.Length - 1 do
            if predicate all.[i] then
                out.[w] <- all.[i]
                w <- w + 1
        out
    let isAllowed (appId: string) =
        let vis = visible ()
        let mutable ok = false
        let mutable i = 0
        while not ok && i < vis.Length do
            if vis.[i].AppId = appId then ok <- true
            i <- i + 1
        ok
    let deny (appId: string) (portOpt: GpuPort option) =
        match portOpt with
        | Some p -> gpuClosePort p
        | None -> ()
        putS "[APPHOST] filter_deny app="; putS appId
        putS " host="; putS inner.HostId
        putS " filtered_deny=1\n"
        Error (DeniedByFilter appId)
    { inner with
        HostId = inner.HostId + "|filtered"
        ListApps = visible
        Launch = fun appId slot port w h arg ->
            if not (isAllowed appId) then deny appId (Some port)
            else inner.Launch appId slot port w h arg
        QueueLaunch = fun appId slot port w h arg ->
            if not (isAllowed appId) then deny appId (Some port)
            else inner.QueueLaunch appId slot port w h arg
        Activate = fun appId arg ->
            if not (isAllowed appId) then deny appId None
            else inner.Activate appId arg
        QueueActivate = fun appId arg ->
            if not (isAllowed appId) then deny appId None
            else inner.QueueActivate appId arg }

/// 3. `injectApps`: Injects local/custom apps into `ListApps()` and routes
///    their launches locally while forwarding all other apps to `inner`.
let injectApps
    (extraApps: AppManifest[])
    (launchExtra: string -> CompositSlot -> GpuPort -> int -> int -> Result<AppSessionInfo, AppHostError>)
    (inner: AppHostCap) : AppHostCap =
    let isExtra (appId: string) = (findManifest extraApps appId).IsSome
    { inner with
        HostId = inner.HostId + "|injected"
        ListApps = fun () ->
            let baseApps = inner.ListApps ()
            let out = Array.zeroCreate<AppManifest> (baseApps.Length + extraApps.Length)
            for i = 0 to baseApps.Length - 1 do out.[i] <- baseApps.[i]
            for i = 0 to extraApps.Length - 1 do
                out.[baseApps.Length + i] <- { extraApps.[i] with IsLocalInjected = true }
            out
        Launch = fun appId slot port w h arg ->
            if isExtra appId then launchExtra appId slot port w h
            else inner.Launch appId slot port w h arg
        QueueLaunch = fun appId slot port w h arg ->
            if isExtra appId then launchExtra appId slot port w h
            else inner.QueueLaunch appId slot port w h arg }

/// 4. `denyCapabilities`: Strips denied capabilities from manifests and
///    launched session handles fail-closed.
let denyCapabilities (blocked: AppCapKind[]) (inner: AppHostCap) : AppHostCap =
    let attenuate (res: Result<AppSessionInfo, AppHostError>) =
        match res with
        | Error e -> Error e
        | Ok s -> Ok { s with EffectiveCaps = removeCaps s.EffectiveCaps blocked }
    { inner with
        HostId = inner.HostId + "|attenuated"
        ListApps = fun () ->
            let all = inner.ListApps ()
            Array.init all.Length (fun i ->
                { all.[i] with DeclaredCaps = removeCaps all.[i].DeclaredCaps blocked })
        Launch = fun appId slot port w h arg -> attenuate (inner.Launch appId slot port w h arg)
        QueueLaunch = fun appId slot port w h arg -> attenuate (inner.QueueLaunch appId slot port w h arg) }

// ============================================================================
// Private `RootAppHost` Persisted App State Association Table (Provider-Only)
// ============================================================================

type private AppStateEntry =
    { AppId: string
      Title: string
      mutable Text: string
      mutable Seq: int
      mutable LiveSurfaces: int
      Slots: ResizeArray<string>
      mutable VfsReadOnly: bool
      mutable NetRevoked: bool
      mutable DeniedCapMask: int
      NetRevokers: ResizeArray<unit -> unit> }

type PersistOutcome =
    | PersistOk of newSeq: int
    | PersistDeniedReadOnly of currentSeq: int
    | PersistConflict of currentSeq: int
    | PersistStorageError of currentSeq: int

[<NoEquality; NoComparison>]
type RootAppHost =
    private
        { VfsRoot: VfsScope.Grant option
          Entries: ResizeArray<AppStateEntry> }

let private encodeUtf8 (s: string) : byte[] =
    let n = int (strByteLen s)
    if n <= 0 then [||]
    else
        let out = Array.zeroCreate<byte> n
        for i = 0 to n - 1 do out.[i] <- byte (strByteAt s i)
        out

let private decodeUtf8 (data: byte[]) : string =
    if data.Length = 0 then ""
    else
        let pages = (data.Length + 4095) / 4096
        let tmp = pageAllocContiguousK pages
        if kIsNull tmp then ""
        else
            for i = 0 to data.Length - 1 do
                kWr8 tmp (i * 1<bytes>) (int data.[i])
            let s = strFromBytes tmp (data.Length * 1<bytes>)
            pageFreeContiguousK tmp (pages * 1<pages>)
            s

let private findEntry (host: RootAppHost) (appId: string) : AppStateEntry option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < host.Entries.Count do
        if host.Entries.[i].AppId = appId then found <- Some host.Entries.[i]
        i <- i + 1
    found

let private ensureEntry (host: RootAppHost) (appId: string) (title: string) (initialText: string) : AppStateEntry =
    match findEntry host appId with
    | Some e -> e
    | None ->
        // Persist into VfsScope inside provider if available (never exposed to shells!)
        let mutable text = initialText
        match host.VfsRoot with
        | Some root ->
            let dir = "profiles/" + appId
            VfsScope.mkdir root dir |> ignore
            let path = dir + "/note.txt"
            match VfsScope.read root path with
            | VfsScope.Ok bytes ->
                // Preserve intentionally cleared 0-byte notes instead of reverting to default text.
                text <- decodeUtf8 bytes
            | _ ->
                if text.Length > 0 then
                    VfsScope.write root path (encodeUtf8 text) |> ignore
        | None -> ()
        let entry =
            { AppId = appId
              Title = title
              Text = text
              Seq = 1
              LiveSurfaces = 0
              Slots = ResizeArray<string>()
              VfsReadOnly = false
              NetRevoked = false
              DeniedCapMask = 0
              NetRevokers = ResizeArray<unit -> unit>() }
        host.Entries.Add entry
        entry

let createRootHost (vfsRoot: VfsScope.Grant option) : RootAppHost =
    let host = { VfsRoot = vfsRoot; Entries = ResizeArray<AppStateEntry>() }
    ensureEntry host "notes" "Notes"
        "RBT-OS Notes (AppHost/1)\nShared persisted state across DesktopHome & MobileHome.\nType here and press Save or Ctrl+S."
        |> ignore
    ensureEntry host "cap-inspector" "Cap Inspector" "" |> ignore
    ensureEntry host "browser" "Browser" "" |> ignore
    ensureEntry host "mobile-home" "Mobile Home" "" |> ignore
    putS "[APPHOST] RootAppHost initialized entries="; putd host.Entries.Count
    putS " vfs_backed="; putd (if vfsRoot.IsSome then 1 else 0)
    putS " raw_storage_leak=0\n"
    host

/// Record a surface attachment in `RootAppHost`'s association table.
/// Returns `struct (sharedAttach, currentSeq)`.
let recordAttach (host: RootAppHost) (appId: string) (slotName: string) : struct (bool * int) =
    let e = ensureEntry host appId appId ""
    e.LiveSurfaces <- e.LiveSurfaces + 1
    let mutable hasSlot = false
    for i = 0 to e.Slots.Count - 1 do
        if e.Slots.[i] = slotName then hasSlot <- true
    if not hasSlot then e.Slots.Add slotName
    let shared = e.LiveSurfaces > 1
    putS "[APPHOST] launch app="; putS appId
    putS " slot="; putS slotName
    putS " shared_attach="; putd (if shared then 1 else 0)
    putS " surfaces="; putd e.LiveSurfaces
    putS " seq="; putd e.Seq
    putS " raw_storage_leak=0\n"
    struct (shared, e.Seq)

let private removeSlotName (slots: ResizeArray<string>) (slotName: string) =
    for i = slots.Count - 1 downto 0 do
        if slots.[i] = slotName then slots.RemoveAt i

let private recordDetachFromSlot (host: RootAppHost) (appId: string) (slotName: string) : unit =
    match findEntry host appId with
    | Some e ->
        if e.LiveSurfaces > 0 then e.LiveSurfaces <- e.LiveSurfaces - 1
        if e.LiveSurfaces = 0 then e.Slots.Clear ()
        else removeSlotName e.Slots slotName
    | None -> ()

/// Register a live kernel `Net/1` revocation hook (e.g. `endpointRevoke req/rsp`)
/// on an app. If `Net/1` was already revoked, invokes `revokeFn` immediately!
let registerNetRevoker (host: RootAppHost) (appId: string) (revokeFn: unit -> unit) : unit =
    let e = ensureEntry host appId appId ""
    if e.NetRevoked || (e.DeniedCapMask &&& capMaskNet) <> 0 then
        revokeFn ()
    else
        e.NetRevokers.Add revokeFn

let isNetRevoked (host: RootAppHost) (appId: string) : bool =
    match findEntry host appId with
    | Some e -> e.NetRevoked || (e.DeniedCapMask &&& capMaskNet) <> 0
    | None -> false

let applySlotDeniedCaps (host: RootAppHost) (appId: string) (deniedMask: int) : unit =
    if deniedMask <> 0 then
        let e = ensureEntry host appId appId ""
        e.DeniedCapMask <- e.DeniedCapMask ||| deniedMask
        if (deniedMask &&& capMaskNet) <> 0 then
            for i = 0 to e.NetRevokers.Count - 1 do e.NetRevokers.[i] ()
            e.NetRevokers.Clear ()

/// Immediately revoke live `Net/1` endpoints for `appId` (real kernel revocation,
/// NOT UI theater!) and deny all subsequent `Net/1` grants until explicitly restored.
let revokeAppNet (host: RootAppHost) (appId: string) (revoked: bool) : int =
    let e = ensureEntry host appId appId ""
    e.NetRevoked <- revoked
    let mutable severed = 0
    if revoked then
        for i = 0 to e.NetRevokers.Count - 1 do
            e.NetRevokers.[i] ()
            severed <- severed + 1
        e.NetRevokers.Clear ()
    putS "[APPHOST] revoke app="; putS appId
    putS " cap=Net/1 revoked="; putd (if e.NetRevoked then 1 else 0)
    putS " endpoints_severed="; putd severed; nl ()
    severed

let private readPersistedDoc (host: RootAppHost) (appId: string) : struct (int * bool * string) =
    let e = ensureEntry host appId appId ""
    struct (e.Seq, e.VfsReadOnly, e.Text)

/// Optimistic concurrency CAS write (`expectedSeq > 0` MUST match `e.Seq`) with
/// mandatory `VfsScope.write` error checking BEFORE mutating in-memory state.
let private writePersistedDocIfSeq (host: RootAppHost) (appId: string) (slotName: string) (expectedSeq: int) (text: string) : PersistOutcome =
    let e = ensureEntry host appId appId ""
    if e.VfsReadOnly then
        putS "[APPHOST] write_denied app="; putS appId
        putS " slot="; putS slotName; putS " reason=VfsReadOnly\n"
        PersistDeniedReadOnly e.Seq
    elif expectedSeq > 0 && expectedSeq <> e.Seq then
        putS "[APPHOST] write_conflict app="; putS appId
        putS " slot="; putS slotName
        putS " expected="; putd expectedSeq
        putS " actual="; putd e.Seq; nl ()
        PersistConflict e.Seq
    else
        let storageOk =
            match host.VfsRoot with
            | Some root ->
                let path = "profiles/" + appId + "/note.txt"
                match VfsScope.write root path (encodeUtf8 text) with
                | VfsScope.Ok () -> true
                | VfsScope.Err _ ->
                    putS "[APPHOST] write_storage_err app="; putS appId
                    putS " slot="; putS slotName; nl ()
                    false
            | None -> true
        if not storageOk then
            PersistStorageError e.Seq
        else
            e.Text <- text
            e.Seq <- e.Seq + 1
            putS "[APPHOST] persist app="; putS appId
            putS " slot="; putS slotName
            putS " seq="; putd e.Seq
            putS " bytes="; putd (int (strByteLen text))
            putS " raw_storage_leak=0\n"
            PersistOk e.Seq

let private formatInspectorReport (host: RootAppHost) : string =
    let mutable s = "AppHost/1 Live Authority · raw_storage_leak=0\n"
    for i = 0 to host.Entries.Count - 1 do
        let e = host.Entries.[i]
        let mutable slotList = ""
        for k = 0 to e.Slots.Count - 1 do
            if k > 0 then slotList <- slotList + "+"
            slotList <- slotList + e.Slots.[k]
        if slotList = "" then slotList <- "idle"
        let vfsTag = if e.VfsReadOnly then "Vfs[RO]" else "Vfs[RW]"
        let netTag = if e.NetRevoked then "Net[REVOKED]" else "Net[OK]"
        s <- s + e.AppId + " | surf=" + string e.LiveSurfaces + " | slots=" + slotList
             + " | seq=" + string e.Seq + " | " + vfsTag + " " + netTag + "\n"
    s

// ============================================================================
// Cross-Process Scoped State IPC (`StateServer` / `StateClient`)
// ============================================================================

[<Literal>]
let private stOpRead = 1
[<Literal>]
let private stOpStatus = 2
[<Literal>]
let private stOpAttenuateRo = 3
[<Literal>]
let private stOpRevokeNet = 4
[<Literal>]
let private stTagWrite = 0x415057 // 'APW'
[<Literal>]
let private stTagData = 0x415044  // 'APD'
[<Literal>]
let private stTagOk = 0x41504F    // 'APO'
[<Literal>]
let private stTagDeny = 0x415045  // 'APE'
[<Literal>]
let private stTagConflict = 0x415043 // 'APC'
[<Literal>]
let private stTagStorageErr = 0x415053 // 'APS'
[<Literal>]
let private stRecSize = 8

type StateClient =
    { Provider: ProcIdentity
      Req: SendEndpoint
      Resp: RecvEndpoint }

type StateLane =
    { AppId: string
      SlotName: string
      CanControl: bool
      Req: RecvEndpoint
      Resp: SendEndpoint
      mutable Closed: bool }

type StateServer =
    private
        { Provider: ProcIdentity
          Host: RootAppHost
          Lanes: ResizeArray<StateLane> }

let emptyStateClient : StateClient =
    { Provider = 0L<procidentity>; Req = 0L<sendendpoint>; Resp = 0L<recvendpoint> }

let stateClientAvailable (c: StateClient) : bool =
    int64 c.Provider <> 0L && int64 c.Req <> 0L && int64 c.Resp <> 0L

let closeStateClient (c: StateClient) =
    if int64 c.Req <> 0L then endpointCloseSend c.Req |> ignore
    if int64 c.Resp <> 0L then endpointCloseRecv c.Resp |> ignore

let moveStateClient (c: StateClient) (dest: ProcIdentity) : StateClient =
    if not (stateClientAvailable c) then emptyStateClient
    else
        let req = endpointMoveSend c.Req dest false
        let resp = endpointMoveRecv c.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then
            { Provider = c.Provider; Req = req; Resp = resp }
        else
            closeStateClient c
            emptyStateClient

let private closeStateLane (srv: StateServer) (l: StateLane) =
    if not l.Closed then
        l.Closed <- true
        recordDetachFromSlot srv.Host l.AppId l.SlotName
        if int64 l.Req <> 0L then endpointCloseRecv l.Req |> ignore
        if int64 l.Resp <> 0L then endpointCloseSend l.Resp |> ignore

let createStateServer (provider: ProcIdentity) (host: RootAppHost) : StateServer =
    { Provider = provider; Host = host; Lanes = ResizeArray<StateLane>() }

let closeStateServer (srv: StateServer) =
    for i = 0 to srv.Lanes.Count - 1 do
        closeStateLane srv srv.Lanes.[i]

/// Deterministically detach and close every child session attached to `slotName`
/// (e.g., when `MobileHome` or `ScopedRdpHome` exits), leaving zero leaked surfaces!
let revokeSlotSessions (host: RootAppHost) (srv: StateServer) (slotName: string) (shellAppId: string) : int =
    let mutable closed = 0
    for i = 0 to srv.Lanes.Count - 1 do
        let lane = srv.Lanes.[i]
        if not lane.Closed && lane.SlotName = slotName then
            closeStateLane srv lane
            closed <- closed + 1
    recordDetachFromSlot host shellAppId "desktop-composit"
    putS "[APPHOST] slot_revoked shell="; putS shellAppId
    putS " slot="; putS slotName
    putS " children_detached="; putd closed; nl ()
    closed

let private mintStateClientEx (srv: StateServer) (appId: string) (slotName: string) (canControl: bool) : StateClient =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 16
    let struct (respCtl, respTx, respRx) = endpointCreate 16
    if int64 reqTx = 0L || int64 respTx = 0L then
        if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
        if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
        emptyStateClient
    else
        srv.Lanes.Add
            { AppId = appId
              SlotName = slotName
              CanControl = canControl
              Req = reqRx
              Resp = respTx
              Closed = false }
        { Provider = srv.Provider; Req = reqTx; Resp = respRx }

/// Mint an unprivileged app state client (`CanControl = false`): can ONLY read/write
/// its own `appId` state — NEVER invoke `stOpStatus`, `stOpAttenuateRo`, or `stOpRevokeNet`!
let mintStateClient (srv: StateServer) (appId: string) (slotName: string) : StateClient =
    mintStateClientEx srv appId slotName false

/// Mint a privileged `CapInspector` control client (strictly desktop-composit authority).
let mintInspectorStateClient (srv: StateServer) (slotName: string) : StateClient =
    let allowControl = (slotName = "desktop-composit")
    mintStateClientEx srv "cap-inspector" slotName allowControl

let private sendTextReply (tx: SendEndpoint) (meta: int) (text: string) : bool =
    let bytes = encodeUtf8 text
    let fb = CapRpc.freezeBytes (if bytes.Length > 0 then bytes else [| 0uy |])
    let sent = fb <> noFrozenBuf && bufFrozenSend4 tx stTagData meta fb bytes.Length
    if fb <> noFrozenBuf then bufFrozenRelease fb
    sent

let private recvTextReply (rx: RecvEndpoint) : (int * string) option =
    let struct (ok, meta, handle, actualLen) = endpointTryRead3 rx
    let fb = if ok = 1 then bufFrozenReceive rx handle else noFrozenBuf
    let res =
        if fb <> noFrozenBuf && actualLen >= 0 && actualLen <= 65536 then
            if actualLen = 0 then Some (meta, "")
            else
                match bufFrozenBytes fb actualLen with
                | Some bytes -> Some (meta, decodeUtf8 bytes)
                | None -> None
        else None
    if fb <> noFrozenBuf then bufFrozenRelease fb
    res

let private sendStateOp (c: StateClient) (op: int) (arg: int) : int =
    if not (stateClientAvailable c) then 0
    else
        let receiver = endpointReceiverForSend c.Req
        let m = msgAlloc stRecSize
        if receiver <= 0 || m <= 0 then
            if m > 0 then msgRelease m
            0
        else
            let p = msgPayloadK m
            kWr32 p 0<bytes> op
            kWr32 p 4<bytes> arg
            let sent = endpointTrySendRecordTo c.Req receiver p (stRecSize * 1<bytes>)
            msgRelease m
            if sent <> 1 then 0
            else syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>)

/// Client-side: read persisted UTF-8 doc for this app's bound AppId.
/// Returns `Some (seq, isReadOnly, text)`.
let clientReadDoc (c: StateClient) : (int * bool * string) option =
    let reply = sendStateOp c stOpRead 0
    if reply = stTagData then
        match recvTextReply c.Resp with
        | Some (meta, text) ->
            let seq = meta >>> 1
            let ro = (meta &&& 1) <> 0
            Some (seq, ro, text)
        | None -> None
    else None

/// Client-side: CAS write persisted UTF-8 doc to `RootAppHost` requiring
/// `expectedSeq` (when > 0) to match current server `Seq` (blocks lost updates!).
let clientWriteDocIfSeq (c: StateClient) (expectedSeq: int) (text: string) : Result<int, string> =
    if not (stateClientAvailable c) then Error "disconnected"
    else
        let bytes = encodeUtf8 text
        let fb = CapRpc.freezeBytes (if bytes.Length > 0 then bytes else [| 0uy |])
        if fb = noFrozenBuf then Error "alloc failed"
        else
            let sent = bufFrozenSend4 c.Req stTagWrite bytes.Length fb expectedSeq
            bufFrozenRelease fb
            if not sent then Error "send failed"
            else
                let reply = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>)
                if reply = stTagDeny then Error "Vfs/1 [RO] write denied"
                elif reply = stTagConflict then Error "Conflict: doc updated remotely (click Sync)"
                elif reply = stTagStorageErr then Error "Storage write failed"
                elif reply >= stTagOk then Ok (reply - stTagOk)
                else Error "ipc error"

let clientWriteDoc (c: StateClient) (text: string) : Result<int, string> =
    clientWriteDocIfSeq c 0 text

let clientGetStatus (c: StateClient) : string option =
    let reply = sendStateOp c stOpStatus 0
    if reply = stTagData then
        match recvTextReply c.Resp with
        | Some (_, text) -> Some text
        | None -> None
    else None

let clientAttenuateNotesRo (c: StateClient) : bool =
    sendStateOp c stOpAttenuateRo 1 = stTagOk

let clientRestoreNotesRw (c: StateClient) : bool =
    sendStateOp c stOpAttenuateRo 0 = stTagOk

let clientRevokeBrowserNet (c: StateClient) : bool =
    sendStateOp c stOpRevokeNet 1 = stTagOk

let private serveStateLane (srv: StateServer) (lane: StateLane) (scratch: KPtr) (len: int) =
    if len = ENDPOINT_CLOSED then
        closeStateLane srv lane
    elif len = stTagWrite then
        let sender = endpointSenderForRecv lane.Req
        let struct (ok, actualLen, handle, expectedSeq) = endpointTryRead3 lane.Req
        let fb = if ok = 1 then bufFrozenReceive lane.Req handle else noFrozenBuf
        let reply =
            if sender > 0 && fb <> noFrozenBuf && actualLen >= 0 && actualLen <= 65536 then
                let text =
                    if actualLen = 0 then ""
                    else
                        match bufFrozenBytes fb actualLen with
                        | Some b -> decodeUtf8 b
                        | None -> ""
                match writePersistedDocIfSeq srv.Host lane.AppId lane.SlotName expectedSeq text with
                | PersistOk seq -> stTagOk + seq
                | PersistDeniedReadOnly _ -> stTagDeny
                | PersistConflict _ -> stTagConflict
                | PersistStorageError _ -> stTagStorageErr
            else stTagDeny
        if fb <> noFrozenBuf then bufFrozenRelease fb
        if sender > 0 then endpointTrySendTo lane.Resp sender reply |> ignore
    elif len = stRecSize then
        let sender = endpointSenderForRecv lane.Req
        let ok = endpointReadRecord lane.Req scratch (stRecSize * 1<bytes>)
        if ok = 1 && sender > 0 then
            let op = kRd32 scratch 0<bytes>
            let arg = kRd32 scratch 4<bytes>
            if op = stOpRead then
                let struct (seq, ro, text) = readPersistedDoc srv.Host lane.AppId
                let meta = (seq <<< 1) ||| (if ro then 1 else 0)
                if not (sendTextReply lane.Resp meta text) then
                    endpointTrySendTo lane.Resp sender stTagDeny |> ignore
            elif op = stOpStatus then
                if not lane.CanControl && lane.AppId <> "cap-inspector" then
                    putS "[APPHOST] control_denied app="; putS lane.AppId; putS " op=status\n"
                    endpointTrySendTo lane.Resp sender stTagDeny |> ignore
                else
                    let report = formatInspectorReport srv.Host
                    if not (sendTextReply lane.Resp 0 report) then
                        endpointTrySendTo lane.Resp sender stTagDeny |> ignore
            elif op = stOpAttenuateRo then
                if not lane.CanControl then
                    putS "[APPHOST] control_denied app="; putS lane.AppId; putS " op=attenuate_ro\n"
                    endpointTrySendTo lane.Resp sender stTagDeny |> ignore
                else
                    let e = ensureEntry srv.Host "notes" "Notes" ""
                    e.VfsReadOnly <- (arg <> 0)
                    putS "[APPHOST] attenuate app=notes vfs="; putS (if e.VfsReadOnly then "RO" else "RW"); nl ()
                    endpointTrySendTo lane.Resp sender stTagOk |> ignore
            elif op = stOpRevokeNet then
                if not lane.CanControl then
                    putS "[APPHOST] control_denied app="; putS lane.AppId; putS " op=revoke_net\n"
                    endpointTrySendTo lane.Resp sender stTagDeny |> ignore
                else
                    revokeAppNet srv.Host "browser" (arg <> 0) |> ignore
                    endpointTrySendTo lane.Resp sender stTagOk |> ignore
            else
                endpointTrySendTo lane.Resp sender stTagDeny |> ignore

let addStateRequests (srv: StateServer) (scratch: KPtr) (events: ResizeArray<Event>) =
    for i = 0 to srv.Lanes.Count - 1 do
        let lane = srv.Lanes.[i]
        if not lane.Closed && int64 lane.Req <> 0L then
            events.Add(Wrap(EndpointRecv lane.Req, fun len ->
                serveStateLane srv lane scratch len
                if lane.Closed then 1 else 0))

// ============================================================================
// Shared UI Helpers for Native `Notes` & `CapInspector` Apps
// ============================================================================

let private loadAppFonts (fontPack: FrozenBuf) : (Text.FontData list * Text.FontData list) =
    let fallback () =
        let r = NotoSans.regular ()
        let b = NotoSans.bold ()
        [ r; b ], [ b; r ]
    if fontPack = noFrozenBuf then fallback ()
    else
        match Fonts.openCatalog fontPack with
        | None -> fallback ()
        | Some cat ->
            let view = Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])
            match Fonts.desktopFace view false with
            | None -> fallback ()
            | Some regInfo ->
                match Fonts.readFace view regInfo.Handle with
                | None -> fallback ()
                | Some regBytes ->
                    let reg = WebFont.create ()
                    let rh = WebFont.register reg regBytes
                    if rh < 3 then fallback ()
                    else
                        match WebFont.scalableFace reg rh with
                        | None -> fallback ()
                        | Some regFace ->
                            let boldFace =
                                match Fonts.desktopFace view true with
                                | Some bi ->
                                    match Fonts.readFace view bi.Handle with
                                    | Some bb ->
                                        let bh = WebFont.register reg bb
                                        if bh >= 3 then WebFont.scalableFace reg bh |> Option.defaultValue regFace
                                        else regFace
                                    | None -> regFace
                                | None -> regFace
                            [ regFace; boldFace; NotoSans.regular () ], [ boldFace; regFace; NotoSans.bold () ]

let private emitTxt fonts size x baselineY color (text: string) =
    if text.Length = 0 then []
    else
        let runs = Text.layoutWithFallback fonts size text
        [ DrawGlyphs(vec2 x baselineY, runs, Solid color) ]

let private splitLines (s: string) (maxCols: int) : string[] =
    let out = ResizeArray<string>()
    let limit = max 16 maxCols
    let mutable start = 0
    for i = 0 to s.Length - 1 do
        if s.[i] = '\n' then
            let seg = s.Substring(start, i - start)
            if seg.Length <= limit then out.Add seg
            else
                let mutable p = 0
                while p < seg.Length do
                    let take = min limit (seg.Length - p)
                    out.Add (seg.Substring(p, take))
                    p <- p + take
            start <- i + 1
    let tail = if start <= s.Length then s.Substring(start, s.Length - start) else ""
    if tail.Length <= limit then out.Add tail
    else
        let mutable p = 0
        while p < tail.Length do
            let take = min limit (tail.Length - p)
            out.Add (tail.Substring(p, take))
            p <- p + take
    out.ToArray()

let private evdevToChar (code: int) (shift: bool) : char option =
    match code with
    | 2 -> Some (if shift then '!' else '1')
    | 3 -> Some (if shift then '@' else '2')
    | 4 -> Some (if shift then '#' else '3')
    | 5 -> Some (if shift then '$' else '4')
    | 6 -> Some (if shift then '%' else '5')
    | 7 -> Some (if shift then '^' else '6')
    | 8 -> Some (if shift then '&' else '7')
    | 9 -> Some (if shift then '*' else '8')
    | 10 -> Some (if shift then '(' else '9')
    | 11 -> Some (if shift then ')' else '0')
    | 12 -> Some (if shift then '_' else '-')
    | 13 -> Some (if shift then '+' else '=')
    | 16 -> Some (if shift then 'Q' else 'q')
    | 17 -> Some (if shift then 'W' else 'w')
    | 18 -> Some (if shift then 'E' else 'e')
    | 19 -> Some (if shift then 'R' else 'r')
    | 20 -> Some (if shift then 'T' else 't')
    | 21 -> Some (if shift then 'Y' else 'y')
    | 22 -> Some (if shift then 'U' else 'u')
    | 23 -> Some (if shift then 'I' else 'i')
    | 24 -> Some (if shift then 'O' else 'o')
    | 25 -> Some (if shift then 'P' else 'p')
    | 26 -> Some (if shift then '{' else '[')
    | 27 -> Some (if shift then '}' else ']')
    | 30 -> Some (if shift then 'A' else 'a')
    | 31 -> Some (if shift then 'S' else 's')
    | 32 -> Some (if shift then 'D' else 'd')
    | 33 -> Some (if shift then 'F' else 'f')
    | 34 -> Some (if shift then 'G' else 'g')
    | 35 -> Some (if shift then 'H' else 'h')
    | 36 -> Some (if shift then 'J' else 'j')
    | 37 -> Some (if shift then 'K' else 'k')
    | 38 -> Some (if shift then 'L' else 'l')
    | 39 -> Some (if shift then ':' else ';')
    | 40 -> Some (if shift then '"' else '\'')
    | 44 -> Some (if shift then 'Z' else 'z')
    | 45 -> Some (if shift then 'X' else 'x')
    | 46 -> Some (if shift then 'C' else 'c')
    | 47 -> Some (if shift then 'V' else 'v')
    | 48 -> Some (if shift then 'B' else 'b')
    | 49 -> Some (if shift then 'N' else 'n')
    | 50 -> Some (if shift then 'M' else 'm')
    | 51 -> Some (if shift then '<' else ',')
    | 52 -> Some (if shift then '>' else '.')
    | 53 -> Some (if shift then '?' else '/')
    | 57 -> Some ' '
    | _ -> None

// ============================================================================
// Built-In Shared-State `Notes` App (`AppHost/1` Multi-Surface Proof)
// ============================================================================

type private NotesArgs =
    { Port: GpuPort
      Width: int
      Height: int
      FontPack: FrozenBuf
      State: StateClient
      SlotName: string
      SharedAttach: bool }

let private notesRun (args: NotesArgs) =
    bufCapStrict ()
    let hasFonts = args.FontPack <> noFrozenBuf && bufFrozenTake args.FontPack
    let regFonts, boldFonts = loadAppFonts (if hasFonts then args.FontPack else noFrozenBuf)
    if hasFonts then bufFrozenRelease args.FontPack
    match RawSurface.openClient args.Port args.Width args.Height with
    | None ->
        closeStateClient args.State
    | Some surface ->
        let raster = Raster.create ()
        let w = args.Width
        let h = args.Height
        let isMobile = w <= 420
        let mutable docText = ""
        let mutable docSeq = 0
        let mutable vfsRo = false
        let mutable unsaved = false
        let mutable statusMsg = "Synced via AppHost/1"
        match clientReadDoc args.State with
        | Some (seq, ro, text) ->
            docSeq <- seq
            vfsRo <- ro
            docText <- text
        | None ->
            statusMsg <- "AppHost/1 state unavailable"
        putS "[APPHOST] notes_open slot="; putS args.SlotName
        putS " shared_attach="; putd (if args.SharedAttach then 1 else 0)
        putS " seq="; putd docSeq
        putS " bytes="; putd (int (strByteLen docText))
        putS " raw_storage_leak=0\n"

        // Save button geometry (shared between render & hit-test)
        let saveBtnW = 84
        let saveBtnH = 28
        let saveBtnX = w - saveBtnW - 16
        let saveBtnY = 14
        let syncBtnW = 74
        let syncBtnX = saveBtnX - syncBtnW - 8

        let render () =
            let bg = Color.rgb 15uy 21uy 36uy
            let headerBg = Color.rgb 22uy 31uy 54uy
            let cardBg = Color.rgb 20uy 28uy 48uy
            let cardBorder = Color.rgba 110uy 155uy 230uy 95uy
            let white = Color.rgb 244uy 247uy 255uy
            let muted = Color.rgb 155uy 172uy 208uy
            let accent = if args.SharedAttach then Color.rgb 52uy 211uy 153uy else Color.rgb 59uy 130uy 246uy
            let saveBg = if unsaved then Color.rgb 37uy 99uy 235uy else Color.rgb 16uy 150uy 108uy
            let mutable cmds =
                [ Clear bg
                  FillRect(rect 0.0 0.0 (float w) 56.0, headerBg)
                  FillRect(rect 0.0 55.0 (float w) 1.0, Color.rgba 120uy 156uy 225uy 70uy) ]
            cmds <- cmds @ emitTxt boldFonts 16.0 16.0 28.0 white "Notes"
            let slotBadge =
                if args.SharedAttach then "AppHost/1 · " + args.SlotName + " · shared_attach=1"
                else "AppHost/1 · " + args.SlotName
            cmds <- cmds @ emitTxt regFonts 10.5 16.0 46.0 accent slotBadge

            // Sync & Save buttons
            cmds <- cmds @
                [ FillRoundedRect(rect (float syncBtnX) (float saveBtnY) (float syncBtnW) (float saveBtnH), 8.0<px>, Color.rgb 36uy 49uy 78uy)
                  FillRoundedRect(rect (float saveBtnX) (float saveBtnY) (float saveBtnW) (float saveBtnH), 8.0<px>, saveBg) ]
            cmds <- cmds @ emitTxt boldFonts 11.5 (float (syncBtnX + 20)) (float (saveBtnY + 18)) white "Sync"
            cmds <- cmds @ emitTxt boldFonts 11.5 (float (saveBtnX + 24)) (float (saveBtnY + 18)) white "Save"

            // Editable document card
            let cardX = 14
            let cardY = 68
            let cardW = w - 28
            let cardH = h - 110
            cmds <- cmds @
                [ FillRoundedRect(rect (float cardX) (float cardY) (float cardW) (float cardH), 14.0<px>, cardBorder)
                  FillRoundedRect(rect (float (cardX + 1)) (float (cardY + 1)) (float (cardW - 2)) (float (cardH - 2)), 13.0<px>, cardBg) ]

            // Render text lines inside document card
            let maxCols = if isMobile then 38 else 56
            let lines = splitLines (docText + "|") maxCols
            let lineH = 22
            let maxRows = max 1 ((cardH - 28) / lineH)
            let startRow = if lines.Length > maxRows then lines.Length - maxRows else 0
            for r = startRow to lines.Length - 1 do
                let y = float (cardY + 28 + (r - startRow) * lineH)
                cmds <- cmds @ emitTxt regFonts 13.5 (float (cardX + 16)) y white lines.[r]

            // Footer status bar
            let footY = h - 32
            cmds <- cmds @
                [ FillRect(rect 0.0 (float footY) (float w) 32.0, headerBg)
                  FillCircle(vec2 18.0 (float (footY + 16)), 4.0<px>, if vfsRo then Color.rgb 245uy 158uy 11uy else Color.rgb 52uy 211uy 153uy) ]
            let footText =
                statusMsg + " · seq=" + string docSeq
                + (if vfsRo then " · Vfs[RO]" else " · Vfs[RW]")
                + " · leak=0"
            cmds <- cmds @ emitTxt regFonts 10.5 30.0 (float (footY + 20)) muted footText

            raster.Init w h
            raster.Submit cmds
            raster.Finish ()

        let present () =
            let fb = render ()
            RawSurface.presentWith surface (fun handle length ->
                RawSurface.copyPixels handle fb.Px (length / 4)) |> ignore

        let doSave () =
            match clientWriteDocIfSeq args.State docSeq docText with
            | Ok newSeq ->
                docSeq <- newSeq
                unsaved <- false
                statusMsg <- "Saved to AppHost/1"
            | Error e ->
                if e = "Vfs/1 [RO] write denied" then vfsRo <- true
                statusMsg <- e

        let doSync () =
            match clientReadDoc args.State with
            | Some (seq, ro, text) ->
                let changed = seq <> docSeq || ro <> vfsRo || (not unsaved && text <> docText)
                if seq > docSeq || not unsaved then
                    docText <- text
                    docSeq <- seq
                    unsaved <- false
                vfsRo <- ro
                if changed then statusMsg <- "Synced shared state"
                changed
            | None -> false

        present ()
        let mutable running = true
        let mutable lastPx = 0
        let mutable lastPy = 0
        let mutable nextPoll = deadlineInMs 400L<ms>
        while running do
            let ev = RawSurface.pollUntil surface nextPoll
            let s = ev.Scalar
            let mutable dirty = false
            if s < 0 || s = 0x06000000 then
                running <- false
            elif s <> 0 then
                let tag = s >>> 24
                if tag = 2 then
                    lastPx <- s &&& 0xFFF
                    lastPy <- (s >>> 12) &&& 0xFFF
                elif tag = 3 then
                    let code = s &&& 0xFFFF
                    let down = (s >>> 16) &&& 3
                    if down = 1 && code = 0x110 then
                        if lastPx >= saveBtnX && lastPx < saveBtnX + saveBtnW && lastPy >= saveBtnY && lastPy < saveBtnY + saveBtnH then
                            doSave ()
                            dirty <- true
                        elif lastPx >= syncBtnX && lastPx < syncBtnX + syncBtnW && lastPy >= saveBtnY && lastPy < saveBtnY + saveBtnH then
                            doSync () |> ignore
                            dirty <- true
                elif tag = 1 then
                    let code = s &&& 0xFFFF
                    let v = (s >>> 16) &&& 3
                    if v = 1 || v = 2 then
                        let ctrl = (ev.Mods &&& 0x11) <> 0
                        let shift = (ev.Mods &&& 0x22) <> 0
                        if ctrl && code = 31 then // Ctrl+S
                            doSave ()
                            dirty <- true
                        elif code = 14 then // Backspace
                            if docText.Length > 0 then
                                docText <- docText.Substring(0, docText.Length - 1)
                                unsaved <- true
                                statusMsg <- "Edited (Ctrl+S or Save)"
                                dirty <- true
                        elif code = 28 || code = 96 then // Enter
                            if docText.Length < 4096 then
                                docText <- docText + "\n"
                                unsaved <- true
                                statusMsg <- "Edited (Ctrl+S or Save)"
                                dirty <- true
                        elif not ctrl then
                            match evdevToChar code shift with
                            | Some ch when docText.Length < 4096 ->
                                docText <- docText + string ch
                                unsaved <- true
                                statusMsg <- "Edited (Ctrl+S or Save)"
                                dirty <- true
                            | _ -> ()
            if running && deadlinePassed nextPoll then
                nextPoll <- deadlineInMs 400L<ms>
                if not unsaved && doSync () then dirty <- true
            if running && dirty then present ()
        closeStateClient args.State
        RawSurface.retire surface

let startNotes (port: GpuPort) (w: int) (h: int) (fontPack: FrozenBuf) (stateClient: StateClient) (slotName: string) (sharedAttach: bool) : ProcIdentity =
    let abort child =
        endpointAbort child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    let id =
        spawnWithWiring "apphost-notes" 0 (heapSize 16777216L<bytes>) 262144L<bytes>
            (fun child ->
                let bound = gpuMovePort port child
                let movedState = moveStateClient stateClient child
                if not (gpuPortAvailable bound && stateClientAvailable movedState) then None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then None
                else
                    Some { Port = bound; Width = w; Height = h; FontPack = fontPack
                           State = movedState; SlotName = slotName; SharedAttach = sharedAttach })
            notesRun abort
    if int64 id = 0L then
        gpuClosePort port
        closeStateClient stateClient
    id

// ============================================================================
// Built-In Live `Cap Inspector` App (Capability & Slot Enforcement Proof)
// ============================================================================

type private InspectorArgs =
    { Port: GpuPort
      Width: int
      Height: int
      FontPack: FrozenBuf
      State: StateClient
      SlotName: string }

let private inspectorRun (args: InspectorArgs) =
    bufCapStrict ()
    let hasFonts = args.FontPack <> noFrozenBuf && bufFrozenTake args.FontPack
    let regFonts, boldFonts = loadAppFonts (if hasFonts then args.FontPack else noFrozenBuf)
    if hasFonts then bufFrozenRelease args.FontPack
    match RawSurface.openClient args.Port args.Width args.Height with
    | None ->
        closeStateClient args.State
    | Some surface ->
        let raster = Raster.create ()
        let w = args.Width
        let h = args.Height
        let mutable reportText = clientGetStatus args.State |> Option.defaultValue "Loading AppHost/1 status..."
        let mutable notesRo = false
        let roBtnX, roBtnY, roBtnW, roBtnH = 14, h - 42, 168, 28
        let netBtnX, netBtnY, netBtnW, netBtnH = 192, h - 42, 164, 28

        let render () =
            let bg = Color.rgb 13uy 19uy 33uy
            let cardBg = Color.rgb 20uy 29uy 50uy
            let white = Color.rgb 244uy 247uy 255uy
            let green = Color.rgb 52uy 211uy 153uy
            let amber = Color.rgb 251uy 191uy 36uy
            let muted = Color.rgb 156uy 174uy 210uy
            let mutable cmds =
                [ Clear bg
                  FillRect(rect 0.0 0.0 (float w) 48.0, Color.rgb 22uy 32uy 56uy) ]
            cmds <- cmds @ emitTxt boldFonts 15.0 16.0 24.0 white "Cap Inspector · AppHost/1"
            cmds <- cmds @ emitTxt regFonts 10.5 16.0 40.0 green ("slot=" + args.SlotName + " · raw_storage_leak=0")
            cmds <- cmds @
                [ FillRoundedRect(rect 14.0 58.0 (float (w - 28)) (float (h - 112)), 12.0<px>, cardBg) ]
            let lines = splitLines reportText (if w <= 420 then 44 else 68)
            for i = 0 to min (lines.Length - 1) 12 do
                let col = if i = 0 then green else white
                cmds <- cmds @ emitTxt regFonts 11.5 24.0 (float (82 + i * 20)) col lines.[i]

            cmds <- cmds @
                [ FillRoundedRect(rect (float roBtnX) (float roBtnY) (float roBtnW) (float roBtnH), 8.0<px>, if notesRo then Color.rgb 16uy 150uy 108uy else Color.rgb 217uy 119uy 6uy)
                  FillRoundedRect(rect (float netBtnX) (float netBtnY) (float netBtnW) (float netBtnH), 8.0<px>, Color.rgb 220uy 38uy 38uy) ]
            cmds <- cmds @ emitTxt boldFonts 11.0 (float (roBtnX + 14)) (float (roBtnY + 18)) white (if notesRo then "Restore Notes RW" else "Attenuate Notes RO")
            cmds <- cmds @ emitTxt boldFonts 11.0 (float (netBtnX + 16)) (float (netBtnY + 18)) white "Revoke Browser Net"
            cmds <- cmds @ emitTxt regFonts 10.0 (float (w - 110)) (float (roBtnY + 18)) muted "Live Poll"
            raster.Init w h
            raster.Submit cmds
            raster.Finish ()

        let present () =
            let fb = render ()
            RawSurface.presentWith surface (fun handle length ->
                RawSurface.copyPixels handle fb.Px (length / 4)) |> ignore

        present ()
        let mutable running = true
        let mutable lastPx = 0
        let mutable lastPy = 0
        let mutable nextPoll = deadlineInMs 500L<ms>
        while running do
            let ev = RawSurface.pollUntil surface nextPoll
            let s = ev.Scalar
            let mutable dirty = false
            if s < 0 || s = 0x06000000 then running <- false
            elif s <> 0 then
                let tag = s >>> 24
                if tag = 2 then
                    lastPx <- s &&& 0xFFF
                    lastPy <- (s >>> 12) &&& 0xFFF
                elif tag = 3 && (s &&& 0xFFFF) = 0x110 && ((s >>> 16) &&& 3) = 1 then
                    if lastPx >= roBtnX && lastPx < roBtnX + roBtnW && lastPy >= roBtnY && lastPy < roBtnY + roBtnH then
                        if notesRo then
                            if clientRestoreNotesRw args.State then notesRo <- false
                        else
                            if clientAttenuateNotesRo args.State then notesRo <- true
                        reportText <- clientGetStatus args.State |> Option.defaultValue reportText
                        dirty <- true
                    elif lastPx >= netBtnX && lastPx < netBtnX + netBtnW && lastPy >= netBtnY && lastPy < netBtnY + netBtnH then
                        clientRevokeBrowserNet args.State |> ignore
                        reportText <- clientGetStatus args.State |> Option.defaultValue reportText
                        dirty <- true
            if running && deadlinePassed nextPoll then
                nextPoll <- deadlineInMs 500L<ms>
                match clientGetStatus args.State with
                | Some next when next <> reportText ->
                    reportText <- next
                    dirty <- true
                | _ -> ()
            if running && dirty then present ()
        closeStateClient args.State
        RawSurface.retire surface

let startCapInspector (port: GpuPort) (w: int) (h: int) (fontPack: FrozenBuf) (stateClient: StateClient) (slotName: string) : ProcIdentity =
    let abort child =
        endpointAbort child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    let id =
        spawnWithWiring "cap-inspector" 0 (heapSize 16777216L<bytes>) 262144L<bytes>
            (fun child ->
                let bound = gpuMovePort port child
                let movedState = moveStateClient stateClient child
                if not (gpuPortAvailable bound && stateClientAvailable movedState) then None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then None
                else
                    Some { Port = bound; Width = w; Height = h; FontPack = fontPack
                           State = movedState; SlotName = slotName })
            inspectorRun abort
    if int64 id = 0L then
        gpuClosePort port
        closeStateClient stateClient
    id
