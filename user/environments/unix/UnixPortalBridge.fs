module UnixPortalBridge

// ============================================================================
// Pure-F# Transport-Agnostic Freedesktop Portal & Desktop Integration Bridge
// (user/environments/unix/UnixPortalBridge.fs).
//
// Aligned with Rbt.Dbus + Rbt.Freedesktop (Portal, PortalFileChooser,
// PortalOpenURI, PortalNotification, Notifications, Mpris, StatusNotifier,
// Secrets) and RBT-OS Wave M6 capabilities (HvPortal, VfsScope, MemRegionCap,
// Theme.protocol.fs, HvVsock).
//
// Serves BOTH identically via a transport-agnostic D-Bus wire boundary:
//   1. Native zero-Linux Unix graphical apps over AF_UNIX
//      (DBUS_SESSION_BUS_ADDRESS in UnixGraphicalEnv)
//   2. Linux/Flatpak VMs over virtio-vsock (HvVsock / HvPortal)
//
// Security & Architectural Invariants (os/ARCHITECTURE.md):
//   - Strict fail-closed bus-name and interface allowlist: ANY ambient or
//     unlisted bus name (e.g. org.freedesktop.systemd1, org.freedesktop.login1,
//     org.freedesktop.UDisks2, arbitrary peer names) is rejected immediately
//     with `org.freedesktop.DBus.Error.AccessDenied`.
//   - Per-app unforgeable CompartmentBadge + monotonic PortalBridgeRights
//     attenuation + cascading RevocationNode teardown.
//   - FileChooser routes strictly through RBT-OS Powerbox (HvPortal) minting
//     narrow single-file VfsScope.Grant handles (never ambient host paths).
//   - Secrets service is strictly per-app isolated (App A cannot read App B).
//   - Zero global mutable state, zero [<NoAlloc>], zero manual free/bail paths.
//   - Compiles cleanly under both `rbtc --kernel --define RBT` and
//     `dotnet fsi --define:HOST_TEST`.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVsock
open HvPortal
open Theme
open UnixDbusWire

// ============================================================================
// Well-Known Allowlisted Bus Names, Object Paths & Interfaces
// ============================================================================

[<Literal>]
let BUS_DBUS = "org.freedesktop.DBus"
[<Literal>]
let PATH_DBUS = "/org/freedesktop/DBus"

[<Literal>]
let BUS_PORTAL_DESKTOP = "org.freedesktop.portal.Desktop"
[<Literal>]
let BUS_PORTAL_IMPL = "org.freedesktop.impl.portal.desktop.composit"
[<Literal>]
let PATH_PORTAL_DESKTOP = "/org/freedesktop/portal/desktop"

[<Literal>]
let IFACE_PORTAL_FILE_CHOOSER = "org.freedesktop.portal.FileChooser"
[<Literal>]
let IFACE_IMPL_FILE_CHOOSER = "org.freedesktop.impl.portal.FileChooser"
[<Literal>]
let IFACE_PORTAL_OPEN_URI = "org.freedesktop.portal.OpenURI"
[<Literal>]
let IFACE_IMPL_OPEN_URI = "org.freedesktop.impl.portal.OpenURI"
[<Literal>]
let IFACE_PORTAL_NOTIFICATION = "org.freedesktop.portal.Notification"
[<Literal>]
let IFACE_IMPL_NOTIFICATION = "org.freedesktop.impl.portal.Notification"
[<Literal>]
let IFACE_PORTAL_SETTINGS = "org.freedesktop.portal.Settings"
[<Literal>]
let IFACE_IMPL_SETTINGS = "org.freedesktop.impl.portal.Settings"
[<Literal>]
let IFACE_PORTAL_REQUEST = "org.freedesktop.portal.Request"
[<Literal>]
let APPEARANCE_NAMESPACE = "org.freedesktop.appearance"

[<Literal>]
let BUS_NOTIFICATIONS = "org.freedesktop.Notifications"
[<Literal>]
let PATH_NOTIFICATIONS = "/org/freedesktop/Notifications"

[<Literal>]
let PREFIX_MPRIS = "org.mpris.MediaPlayer2."
[<Literal>]
let PATH_MPRIS = "/org/mpris/MediaPlayer2"
[<Literal>]
let IFACE_MPRIS_ROOT = "org.mpris.MediaPlayer2"
[<Literal>]
let IFACE_MPRIS_PLAYER = "org.mpris.MediaPlayer2.Player"

[<Literal>]
let BUS_SNW = "org.kde.StatusNotifierWatcher"
[<Literal>]
let PATH_SNW = "/StatusNotifierWatcher"
[<Literal>]
let IFACE_SNW = "org.kde.StatusNotifierWatcher"
[<Literal>]
let IFACE_SNI = "org.kde.StatusNotifierItem"

[<Literal>]
let BUS_SECRETS = "org.freedesktop.secrets"
[<Literal>]
let PATH_SECRETS = "/org/freedesktop/secrets"
[<Literal>]
let PATH_SECRETS_DEFAULT_COLL = "/org/freedesktop/secrets/collection/default"
[<Literal>]
let PATH_SECRETS_DEFAULT_ALIAS = "/org/freedesktop/secrets/aliases/default"
[<Literal>]
let IFACE_SECRET_SERVICE = "org.freedesktop.Secret.Service"
[<Literal>]
let IFACE_SECRET_COLLECTION = "org.freedesktop.Secret.Collection"
[<Literal>]
let IFACE_SECRET_ITEM = "org.freedesktop.Secret.Item"
[<Literal>]
let IFACE_SECRET_SESSION = "org.freedesktop.Secret.Session"

[<Literal>]
let IFACE_DBUS_PROPERTIES = "org.freedesktop.DBus.Properties"

[<Literal>]
let ERR_ACCESS_DENIED = "org.freedesktop.DBus.Error.AccessDenied"
[<Literal>]
let ERR_UNKNOWN_METHOD = "org.freedesktop.DBus.Error.UnknownMethod"
[<Literal>]
let ERR_INVALID_ARGS = "org.freedesktop.DBus.Error.InvalidArgs"
[<Literal>]
let ERR_NOT_FOUND = "org.freedesktop.portal.Error.NotFound"
[<Literal>]
let ERR_FAILED = "org.freedesktop.DBus.Error.Failed"

[<Literal>]
let VSOCK_PORT_UNIX_PORTAL_DBUS = 5002u

// ============================================================================
// Capability Rights, Sinks, & Scoped Keyring Port (Zero Globals)
// ============================================================================

type PortalBridgeRights = {
    AllowFileChooser: bool
    AllowOpenUri: bool
    AllowNotifications: bool
    AllowSettingsRead: bool
    AllowMpris: bool
    AllowStatusNotifier: bool
    AllowSecrets: bool
    MaxNotifications: int
    MaxSecrets: int
    MaxTrayItems: int
}

let defaultBridgeRights : PortalBridgeRights = {
    AllowFileChooser = true
    AllowOpenUri = true
    AllowNotifications = true
    AllowSettingsRead = true
    AllowMpris = true
    AllowStatusNotifier = true
    AllowSecrets = true
    MaxNotifications = 64
    MaxSecrets = 32
    MaxTrayItems = 8
}

let bridgeRightsSubset (sub: PortalBridgeRights) (parent: PortalBridgeRights) : bool =
    (not sub.AllowFileChooser || parent.AllowFileChooser) &&
    (not sub.AllowOpenUri || parent.AllowOpenUri) &&
    (not sub.AllowNotifications || parent.AllowNotifications) &&
    (not sub.AllowSettingsRead || parent.AllowSettingsRead) &&
    (not sub.AllowMpris || parent.AllowMpris) &&
    (not sub.AllowStatusNotifier || parent.AllowStatusNotifier) &&
    (not sub.AllowSecrets || parent.AllowSecrets) &&
    sub.MaxNotifications >= 0 && sub.MaxNotifications <= parent.MaxNotifications &&
    sub.MaxSecrets >= 0 && sub.MaxSecrets <= parent.MaxSecrets &&
    sub.MaxTrayItems >= 0 && sub.MaxTrayItems <= parent.MaxTrayItems

type PostedNotification = {
    NotifyId: uint32
    PortalTag: string
    AppId: string
    BadgeTag: string
    Summary: string
    Body: string
    Icon: string
    ExpireMs: int
}

type NotifySinkPort = {
    OnPost: PostedNotification -> unit
    OnWithdraw: string -> uint32 -> string -> unit
}

type ThemeReadPort = {
    GetTheme: unit -> ThemeSpec
}

type MediaPlayerState = {
    BusName: string
    AppId: string
    BadgeTag: string
    mutable Identity: string
    mutable PlaybackStatus: string
    mutable TrackTitle: string
    mutable TrackArtist: string
}

type PanelMediaPort = {
    OnPlayerRegistered: MediaPlayerState -> unit
    OnPlayerUpdated: MediaPlayerState -> unit
    OnPlayerRemoved: string -> unit
}

type TrayItemRegistration = {
    ServiceId: string
    AppId: string
    BadgeTag: string
    mutable Title: string
    mutable Status: string
}

type PanelTrayPort = {
    OnItemRegistered: TrayItemRegistration -> unit
    OnItemRemoved: string -> unit
}

/// Scoped per-app secret record (isolated strictly to the owning AppId/CompartmentId).
type ScopedSecretItem = {
    ObjectPath: string
    AppId: string
    Label: string
    Attributes: (string * string) list
    mutable SecretValue: byte[]
    mutable ContentType: string
}

type ScopedKeyringStore = {
    OwnerAppId: string
    OwnerCompartmentId: int64
    Items: ResizeArray<ScopedSecretItem>
    Sessions: ResizeArray<string>
    mutable NextItemSeq: int
    mutable NextSessionSeq: int
}

let createScopedKeyringStore (ownerAppId: string) (ownerCompartmentId: int64) : ScopedKeyringStore =
    { OwnerAppId = ownerAppId
      OwnerCompartmentId = ownerCompartmentId
      Items = ResizeArray<ScopedSecretItem>()
      Sessions = ResizeArray<string>()
      NextItemSeq = 1
      NextSessionSeq = 1 }

type PortalBridgePorts = {
    Powerbox: PortalService option
    NotifySink: NotifySinkPort option
    ThemeRead: ThemeReadPort option
    PanelMedia: PanelMediaPort option
    PanelTray: PanelTrayPort option
    Keyring: ScopedKeyringStore option
}

type PortalBridgeCap = {
    AppId: string
    CompartmentId: int64
    Badge: CompartmentBadge
    Rights: PortalBridgeRights
    Ports: PortalBridgePorts
    RevNode: RevocationNode
}

let isPortalBridgeCapLive (cap: PortalBridgeCap) : bool =
    isNodeLive cap.RevNode

let createPortalBridgeCap
    (appId: string)
    (compartmentId: int64)
    (badge: CompartmentBadge)
    (rights: PortalBridgeRights)
    (ports: PortalBridgePorts)
    : HvCapResult<PortalBridgeCap> =
    if not (validateAppId appId) || compartmentId <= 0L then Err InvalidArg
    else
        Ok {
            AppId = appId
            CompartmentId = compartmentId
            Badge = badge
            Rights = rights
            Ports = ports
            RevNode = createRootRevocation ()
        }

let attenuatePortalBridgeCap
    (parent: PortalBridgeCap)
    (subRights: PortalBridgeRights)
    : HvCapResult<PortalBridgeCap> =
    if not (isPortalBridgeCapLive parent) then Err Revoked
    elif not (bridgeRightsSubset subRights parent.Rights) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok { parent with Rights = subRights; RevNode = childRev }

let revokePortalBridgeCap (cap: PortalBridgeCap) : unit =
    revokeNode cap.RevNode

// ============================================================================
// Transport-Agnostic D-Bus Reply Envelope (wire bytes + optional VfsScope grants)
// ============================================================================

/// Outbound packet emitted by PortalBridge.
/// When FileChooser mints a Powerbox VfsScope.Grant, `AttachedGrants` carries
/// the exact scoped grants so a native AF_UNIX transport can optionally deliver
/// scoped file fds via SCM_RIGHTS without ever exposing host paths.
type DbusOutboundPacket = {
    WireBytes: byte[]
    AttachedGrants: PortalFileGrantEntry list
}

type PortalBridgeTelemetry = {
    mutable MessagesHandled: int64
    mutable CallsAllowed: int64
    mutable AmbientBusDenied: int64
    mutable FileChooserGrants: int64
    mutable OpenUriAllowed: int64
    mutable OpenUriBlocked: int64
    mutable NotificationsPosted: int64
    mutable SettingsReads: int64
    mutable MprisActions: int64
    mutable TrayRegistrations: int64
    mutable SecretOps: int64
    mutable RevokedCallsRejected: int64
}

type PortalBridge = {
    Cap: PortalBridgeCap
    UniqueName: string
    AllowedMprisBus: string
    AllowedTrayBus: string
    Sasl: SaslState
    StreamBuf: ResizeArray<byte>
    Outbound: ResizeArray<DbusOutboundPacket>
    RegisteredMedia: ResizeArray<MediaPlayerState>
    RegisteredTray: ResizeArray<TrayItemRegistration>
    ActiveNotificationIds: ResizeArray<uint32 * string>
    Telemetry: PortalBridgeTelemetry
    mutable NextSerial: uint32
    mutable NextNotifyId: uint32
    mutable NextRequestSeq: int
    mutable ShutDown: bool
    mutable AttachedVsock: (VsockMux * int) option
}

// ============================================================================
// Helper Functions (Pure F#, freestanding)
// ============================================================================

let private formatDecU32 (v: uint32) : string =
    if v = 0u then "0"
    else
        let mutable cur = v
        let digits = ResizeArray<char>()
        while cur > 0u do
            digits.Add (char (48 + int (cur % 10u)))
            cur <- cur / 10u
        let arr = Array.zeroCreate<char> digits.Count
        let mutable i = 0
        while i < digits.Count do
            arr.[i] <- digits.[digits.Count - 1 - i]
            i <- i + 1
        System.String(arr)

let private formatDecInt (v: int) : string =
    if v < 0 then "-" + formatDecU32 (uint32 (-v))
    else formatDecU32 (uint32 v)

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private nextSerial (b: PortalBridge) : uint32 =
    let s = b.NextSerial
    b.NextSerial <- s + 1u
    s

let private enqueueWire (b: PortalBridge) (wire: byte[]) (grants: PortalFileGrantEntry list) : unit =
    b.Outbound.Add { WireBytes = wire; AttachedGrants = grants }

let private emitErrorReply (b: PortalBridge) (callSerial: uint32) (errName: string) (msg: string) : unit =
    let w = encodeError (nextSerial b) callSerial b.UniqueName errName msg
    enqueueWire b w []

let private emitReturnReply (b: PortalBridge) (callSerial: uint32) (args: DVal list) (grants: PortalFileGrantEntry list) : unit =
    let w = encodeMethodReturn (nextSerial b) callSerial b.UniqueName args
    enqueueWire b w grants

let private emitSignalMsg (b: PortalBridge) (path: string) (iface: string) (mem: string) (args: DVal list) : unit =
    let w = encodeSignal (nextSerial b) path iface mem args
    enqueueWire b w []

// ============================================================================
// Sumi ThemeSpec -> Freedesktop org.freedesktop.appearance Mapping
// ============================================================================

let colorSchemeOfTheme (spec: ThemeSpec) : uint32 =
    match spec.Mode with
    | ThemeMode.Dark -> 1u          // prefer-dark
    | ThemeMode.Light -> 2u         // prefer-light
    | ThemeMode.HighContrast -> 1u  // prefer-dark + high contrast flag

let contrastOfTheme (spec: ThemeSpec) : uint32 =
    match spec.Mode with
    | ThemeMode.HighContrast -> 1u
    | _ -> 0u

let accentRgbBitsOfTheme (spec: ThemeSpec) : uint64 * uint64 * uint64 =
    match spec.Accent with
    | AccentColor.Blue -> (ieee754OfByteRatio 53, ieee754OfByteRatio 132, ieee754OfByteRatio 228)
    | AccentColor.Teal -> (ieee754OfByteRatio 33, ieee754OfByteRatio 144, ieee754OfByteRatio 164)
    | AccentColor.Amber -> (ieee754OfByteRatio 229, ieee754OfByteRatio 165, ieee754OfByteRatio 10)
    | AccentColor.Rose -> (ieee754OfByteRatio 224, ieee754OfByteRatio 27, ieee754OfByteRatio 36)
    | AccentColor.Violet -> (ieee754OfByteRatio 145, ieee754OfByteRatio 65, ieee754OfByteRatio 172)
    | AccentColor.Graphite -> (ieee754OfByteRatio 119, ieee754OfByteRatio 118, ieee754OfByteRatio 123)

let private currentThemeSpec (b: PortalBridge) : ThemeSpec =
    match b.Cap.Ports.ThemeRead with
    | Some tr -> tr.GetTheme ()
    | None ->
        { Mode = ThemeMode.Light
          Accent = AccentColor.Blue
          ScalePermille = 1000us
          FontScalePermille = 1000us
          ReduceMotion = false }

let private buildAppearanceDict (spec: ThemeSpec) : DVal =
    let (rBits, gBits, bBits) = accentRgbBitsOfTheme spec
    dictSV [
        "color-scheme", variant (DU32 (colorSchemeOfTheme spec))
        "accent-color", variant (DStruct [ DDoubleBits rBits; DDoubleBits gBits; DDoubleBits bBits ])
        "contrast", variant (DU32 (contrastOfTheme spec))
    ]

// ============================================================================
// Bridge Lifecycle & Cascading Revocation Teardown
// ============================================================================

let shutdownPortalBridge (b: PortalBridge) : unit =
    if not b.ShutDown then
        b.ShutDown <- true
        // Remove all registered MPRIS players from panel
        match b.Cap.Ports.PanelMedia with
        | Some pm ->
            let mutable i = b.RegisteredMedia.Count - 1
            while i >= 0 do
                pm.OnPlayerRemoved b.RegisteredMedia.[i].BusName
                i <- i - 1
        | None -> ()
        b.RegisteredMedia.Clear ()
        // Remove all registered tray items from panel
        match b.Cap.Ports.PanelTray with
        | Some pt ->
            let mutable i = b.RegisteredTray.Count - 1
            while i >= 0 do
                pt.OnItemRemoved b.RegisteredTray.[i].ServiceId
                i <- i - 1
        | None -> ()
        b.RegisteredTray.Clear ()
        // Withdraw active notifications
        match b.Cap.Ports.NotifySink with
        | Some ns ->
            let mutable i = b.ActiveNotificationIds.Count - 1
            while i >= 0 do
                let (nid, tag) = b.ActiveNotificationIds.[i]
                ns.OnWithdraw b.Cap.AppId nid tag
                i <- i - 1
        | None -> ()
        b.ActiveNotificationIds.Clear ()
        // Close attached vsock stream if bound
        match b.AttachedVsock with
        | Some (mux, sid) ->
            b.AttachedVsock <- None
            hostReset mux sid |> ignore
        | None -> ()
        b.StreamBuf.Clear ()

let createPortalBridge (cap: PortalBridgeCap) : HvCapResult<PortalBridge> =
    if not (isPortalBridgeCapLive cap) then Err Revoked
    else
        let uniqueName = ":1." + formatDecInt (int (cap.CompartmentId &&& 0x7FFFFFFFL))
        let bridge : PortalBridge = {
            Cap = cap
            UniqueName = uniqueName
            AllowedMprisBus = PREFIX_MPRIS + cap.AppId
            AllowedTrayBus = "org.kde.StatusNotifierItem-" + cap.AppId
            Sasl = createSaslState "7262746f73706f7274616c6272696467"
            StreamBuf = ResizeArray<byte>(256)
            Outbound = ResizeArray<DbusOutboundPacket>()
            RegisteredMedia = ResizeArray<MediaPlayerState>()
            RegisteredTray = ResizeArray<TrayItemRegistration>()
            ActiveNotificationIds = ResizeArray<uint32 * string>()
            Telemetry = {
                MessagesHandled = 0L
                CallsAllowed = 0L
                AmbientBusDenied = 0L
                FileChooserGrants = 0L
                OpenUriAllowed = 0L
                OpenUriBlocked = 0L
                NotificationsPosted = 0L
                SettingsReads = 0L
                MprisActions = 0L
                TrayRegistrations = 0L
                SecretOps = 0L
                RevokedCallsRejected = 0L
            }
            NextSerial = 1u
            NextNotifyId = 1u
            NextRequestSeq = 1
            ShutDown = false
            AttachedVsock = None
        }
        match registerRevocationHook cap.RevNode (fun () -> shutdownPortalBridge bridge) with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () -> Ok bridge

let isPortalBridgeLive (b: PortalBridge) : bool =
    not b.ShutDown && isPortalBridgeCapLive b.Cap

/// Push a Sumi theme change notification (`SettingChanged` signal) to the app.
let emitThemeChanged (b: PortalBridge) (spec: ThemeSpec) : bool =
    if not (isPortalBridgeLive b) || not b.Cap.Rights.AllowSettingsRead then false
    else
        let (rBits, gBits, bBits) = accentRgbBitsOfTheme spec
        emitSignalMsg b PATH_PORTAL_DESKTOP IFACE_PORTAL_SETTINGS "SettingChanged"
            [ DStr APPEARANCE_NAMESPACE; DStr "color-scheme"; variant (DU32 (colorSchemeOfTheme spec)) ]
        emitSignalMsg b PATH_PORTAL_DESKTOP IFACE_PORTAL_SETTINGS "SettingChanged"
            [ DStr APPEARANCE_NAMESPACE; DStr "accent-color"; variant (DStruct [ DDoubleBits rBits; DDoubleBits gBits; DDoubleBits bBits ]) ]
        true

/// Route a panel media-control action (`Play`, `Pause`, `PlayPause`, `Next`,
/// `Previous`, `Stop`) down to the app's MPRIS player endpoint as a D-Bus method call.
let sendPanelMediaAction (b: PortalBridge) (action: string) : bool =
    if not (isPortalBridgeLive b) || not b.Cap.Rights.AllowMpris || b.RegisteredMedia.Count = 0 then false
    else
        let memberName =
            if action = "play" || action = "Play" then "Play"
            elif action = "pause" || action = "Pause" then "Pause"
            elif action = "next" || action = "Next" then "Next"
            elif action = "previous" || action = "Previous" then "Previous"
            elif action = "stop" || action = "Stop" then "Stop"
            else "PlayPause"
        let player = b.RegisteredMedia.[0]
        let call = encodeMethodCall (nextSerial b) player.BusName PATH_MPRIS IFACE_MPRIS_PLAYER memberName FLAG_NO_REPLY_EXPECTED []
        enqueueWire b call []
        b.Telemetry.MprisActions <- b.Telemetry.MprisActions + 1L
        true

/// Route a panel tray left-click (`Activate(x, y)`) down to the app's tray item.
let sendPanelTrayActivate (b: PortalBridge) (serviceId: string) (x: int) (y: int) : bool =
    if not (isPortalBridgeLive b) || not b.Cap.Rights.AllowStatusNotifier then false
    else
        let mutable found = false
        let mutable i = 0
        while i < b.RegisteredTray.Count && not found do
            if b.RegisteredTray.[i].ServiceId = serviceId then found <- true
            i <- i + 1
        if not found then false
        else
            let call = encodeMethodCall (nextSerial b) serviceId "/StatusNotifierItem" IFACE_SNI "Activate" FLAG_NO_REPLY_EXPECTED [ DI32 x; DI32 y ]
            enqueueWire b call []
            true

// ============================================================================
// Strict Allowlist Authorization (Fail-Closed on Ambient Bus Names!)
// ============================================================================

let isBusNameAllowlisted (b: PortalBridge) (dest: string) : bool =
    if dest = BUS_DBUS then true
    elif dest = BUS_PORTAL_DESKTOP || dest = BUS_PORTAL_IMPL then true
    elif dest = BUS_NOTIFICATIONS then b.Cap.Rights.AllowNotifications
    elif dest = BUS_SNW then b.Cap.Rights.AllowStatusNotifier
    elif dest = BUS_SECRETS then b.Cap.Rights.AllowSecrets
    elif dest = b.AllowedMprisBus || dest = IFACE_MPRIS_ROOT then b.Cap.Rights.AllowMpris
    elif dest = b.AllowedTrayBus then b.Cap.Rights.AllowStatusNotifier
    elif dest = b.UniqueName then true
    else false

let private allowlistedBusNames (b: PortalBridge) : DVal list =
    let xs = ResizeArray<DVal>()
    xs.Add (DStr BUS_DBUS)
    xs.Add (DStr b.UniqueName)
    if b.Cap.Rights.AllowFileChooser || b.Cap.Rights.AllowOpenUri || b.Cap.Rights.AllowSettingsRead || b.Cap.Rights.AllowNotifications then
        xs.Add (DStr BUS_PORTAL_DESKTOP)
    if b.Cap.Rights.AllowNotifications then xs.Add (DStr BUS_NOTIFICATIONS)
    if b.Cap.Rights.AllowStatusNotifier then xs.Add (DStr BUS_SNW)
    if b.Cap.Rights.AllowSecrets then xs.Add (DStr BUS_SECRETS)
    if b.Cap.Rights.AllowMpris then
        let mutable i = 0
        while i < b.RegisteredMedia.Count do
            xs.Add (DStr b.RegisteredMedia.[i].BusName)
            i <- i + 1
    let mutable out = []
    let mutable k = xs.Count - 1
    while k >= 0 do
        out <- xs.[k] :: out
        k <- k - 1
    out

// ============================================================================
// Interface Handlers (Strictly Capability-Gated)
// ============================================================================

let private handleDbusDaemon (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    match mem, msg.Body with
    | "Hello", _ ->
        emitReturnReply b msg.Serial [ DStr b.UniqueName ] []
        emitSignalMsg b PATH_DBUS BUS_DBUS "NameAcquired" [ DStr b.UniqueName ]
    | "ListNames", _ ->
        emitReturnReply b msg.Serial [ DArray ("s", allowlistedBusNames b) ] []
    | "NameHasOwner", [ DStr name ] ->
        emitReturnReply b msg.Serial [ DBool (isBusNameAllowlisted b name) ] []
    | "GetNameOwner", [ DStr name ] ->
        if isBusNameAllowlisted b name then
            emitReturnReply b msg.Serial [ DStr b.UniqueName ] []
        else
            b.Telemetry.AmbientBusDenied <- b.Telemetry.AmbientBusDenied + 1L
            emitErrorReply b msg.Serial ERR_ACCESS_DENIED ("Bus name denied: " + name)
    | "RequestName", (DStr name :: _) ->
        // An app may ONLY claim its own scoped MPRIS or StatusNotifier name!
        if (name = b.AllowedMprisBus && b.Cap.Rights.AllowMpris)
           || (name = b.AllowedTrayBus && b.Cap.Rights.AllowStatusNotifier) then
            if name = b.AllowedMprisBus && b.RegisteredMedia.Count = 0 then
                let st : MediaPlayerState = {
                    BusName = name
                    AppId = b.Cap.AppId
                    BadgeTag = badgeTag b.Cap.Badge
                    Identity = b.Cap.AppId
                    PlaybackStatus = "Stopped"
                    TrackTitle = ""
                    TrackArtist = ""
                }
                b.RegisteredMedia.Add st
                match b.Cap.Ports.PanelMedia with
                | Some pm -> pm.OnPlayerRegistered st
                | None -> ()
            emitReturnReply b msg.Serial [ DU32 1u ] [] // DBUS_REQUEST_NAME_REPLY_PRIMARY_OWNER
        else
            b.Telemetry.AmbientBusDenied <- b.Telemetry.AmbientBusDenied + 1L
            emitErrorReply b msg.Serial ERR_ACCESS_DENIED ("Cannot claim ambient bus name: " + name)
    | "AddMatch", _ ->
        emitReturnReply b msg.Serial [] []
    | "RemoveMatch", _ ->
        emitReturnReply b msg.Serial [] []
    | _ ->
        emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD ("Unknown org.freedesktop.DBus method: " + mem)

let private handleFileChooser (b: PortalBridge) (msg: DbusMessage) (iface: string) (mem: string) : unit =
    if not b.Cap.Rights.AllowFileChooser then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "FileChooser capability denied"
    else
        match b.Cap.Ports.Powerbox with
        | None -> emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Powerbox capability not wired"
        | Some pb ->
            let isImpl = (iface = IFACE_IMPL_FILE_CHOOSER)
            let isSave = (mem = "SaveFile")
            if mem <> "OpenFile" && mem <> "SaveFile" && mem <> "SelectFolder" then
                emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD mem
            else
                // Portal frontend: (s parent_window, s title, a{sv} options) -> o request_handle + Response signal
                // Portal impl:     (o handle, s app_id, s parent, s title, a{sv} options) -> (u response, a{sv} results)
                let (title, suggested, handleToken) =
                    if isImpl then
                        match msg.Body with
                        | _ :: _ :: _ :: DStr t :: DArray (_, opts) :: _ ->
                            let cur = match tryFindDictStr opts "current_name" with Some n -> n | None -> "untitled"
                            (t, cur, "")
                        | _ :: _ :: _ :: DStr t :: _ -> (t, "", "")
                        | _ -> ("Open", "", "")
                    else
                        match msg.Body with
                        | DStr _ :: DStr t :: DArray (_, opts) :: _ ->
                            let cur = match tryFindDictStr opts "current_name" with Some n -> n | None -> "untitled"
                            let tok = match tryFindDictStr opts "handle_token" with Some tk -> tk | None -> ""
                            (t, cur, tok)
                        | DStr _ :: DStr t :: _ -> (t, "", "")
                        | _ -> ("Open", "", "")
                let res =
                    if isSave then saveFileDialog pb title suggested
                    else openFileDialog pb title suggested
                let reqSeq = b.NextRequestSeq
                b.NextRequestSeq <- reqSeq + 1
                let reqTok = if handleToken.Length > 0 then handleToken else "r" + formatDecInt reqSeq
                let reqPath = "/org/freedesktop/portal/desktop/request/" + b.Cap.AppId + "/" + reqTok
                match res with
                | PortalOk grantEntry ->
                    b.Telemetry.FileChooserGrants <- b.Telemetry.FileChooserGrants + 1L
                    let uri = "file://" + grantEntry.GuestPath
                    let resultsDict = dictSV [
                        "uris", variant (DArray ("s", [ DStr uri ]))
                        "writable", variant (DBool grantEntry.Writable)
                        "grant_token", variant (DStr grantEntry.Token)
                    ]
                    if isImpl then
                        emitReturnReply b msg.Serial [ DU32 0u; resultsDict ] [ grantEntry ]
                    else
                        emitReturnReply b msg.Serial [ DPath reqPath ] [ grantEntry ]
                        emitSignalMsg b reqPath IFACE_PORTAL_REQUEST "Response" [ DU32 0u; resultsDict ]
                | PortalErr PortalCancelled ->
                    if isImpl then
                        emitReturnReply b msg.Serial [ DU32 1u; dictSV [] ] []
                    else
                        emitReturnReply b msg.Serial [ DPath reqPath ] []
                        emitSignalMsg b reqPath IFACE_PORTAL_REQUEST "Response" [ DU32 1u; dictSV [] ]
                | PortalErr PortalRevoked ->
                    b.Telemetry.RevokedCallsRejected <- b.Telemetry.RevokedCallsRejected + 1L
                    emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Powerbox revoked"
                | PortalErr _ ->
                    emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Powerbox denied"

let private handleOpenUri (b: PortalBridge) (msg: DbusMessage) (iface: string) (mem: string) : unit =
    if not b.Cap.Rights.AllowOpenUri then
        b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "OpenURI capability denied"
    elif mem <> "OpenURI" then
        emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD mem
    else
        match b.Cap.Ports.Powerbox with
        | None ->
            b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
            emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Launcher capability not wired"
        | Some pb ->
            let isImpl = (iface = IFACE_IMPL_OPEN_URI)
            let uriOpt =
                if isImpl then
                    match msg.Body with
                    | _ :: _ :: _ :: DStr u :: _ -> Some u
                    | _ -> None
                else
                    match msg.Body with
                    | DStr _ :: DStr u :: _ -> Some u
                    | _ -> None
            match uriOpt with
            | None ->
                b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
                emitErrorReply b msg.Serial ERR_INVALID_ARGS "OpenURI missing uri"
            | Some uri ->
                let reqSeq = b.NextRequestSeq
                b.NextRequestSeq <- reqSeq + 1
                let reqPath = "/org/freedesktop/portal/desktop/request/" + b.Cap.AppId + "/uri" + formatDecInt reqSeq
                match openUrl pb uri with
                | PortalOk () ->
                    b.Telemetry.OpenUriAllowed <- b.Telemetry.OpenUriAllowed + 1L
                    if isImpl then emitReturnReply b msg.Serial [ DU32 0u; dictSV [] ] []
                    else
                        emitReturnReply b msg.Serial [ DPath reqPath ] []
                        emitSignalMsg b reqPath IFACE_PORTAL_REQUEST "Response" [ DU32 0u; dictSV [] ]
                | PortalErr (PortalInvalidUrl reason) ->
                    b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
                    emitErrorReply b msg.Serial ERR_ACCESS_DENIED ("Blocked URI: " + reason)
                | PortalErr PortalCancelled ->
                    b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
                    if isImpl then emitReturnReply b msg.Serial [ DU32 1u; dictSV [] ] []
                    else
                        emitReturnReply b msg.Serial [ DPath reqPath ] []
                        emitSignalMsg b reqPath IFACE_PORTAL_REQUEST "Response" [ DU32 1u; dictSV [] ]
                | PortalErr _ ->
                    b.Telemetry.OpenUriBlocked <- b.Telemetry.OpenUriBlocked + 1L
                    emitErrorReply b msg.Serial ERR_ACCESS_DENIED "OpenURI denied"

let private handleSettings (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    if not b.Cap.Rights.AllowSettingsRead then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Settings capability denied"
    else
        let spec = currentThemeSpec b
        match mem, msg.Body with
        | "ReadAll", _ ->
            b.Telemetry.SettingsReads <- b.Telemetry.SettingsReads + 1L
            let allDict = DArray ("{sa{sv}}", [ DDictEntry (DStr APPEARANCE_NAMESPACE, buildAppearanceDict spec) ])
            emitReturnReply b msg.Serial [ allDict ] []
        | "Read", [ DStr ns; DStr key ] when ns = APPEARANCE_NAMESPACE ->
            b.Telemetry.SettingsReads <- b.Telemetry.SettingsReads + 1L
            if key = "color-scheme" then
                emitReturnReply b msg.Serial [ variant (variant (DU32 (colorSchemeOfTheme spec))) ] []
            elif key = "accent-color" then
                let (rB, gB, bB) = accentRgbBitsOfTheme spec
                emitReturnReply b msg.Serial [ variant (variant (DStruct [ DDoubleBits rB; DDoubleBits gB; DDoubleBits bB ])) ] []
            elif key = "contrast" then
                emitReturnReply b msg.Serial [ variant (variant (DU32 (contrastOfTheme spec))) ] []
            else
                emitErrorReply b msg.Serial ERR_NOT_FOUND ("Unknown appearance key: " + key)
        | "Read", [ DStr ns; _ ] ->
            emitErrorReply b msg.Serial ERR_NOT_FOUND ("Namespace denied/absent: " + ns)
        | _ ->
            emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD mem

let private postNotificationInternal
    (b: PortalBridge)
    (portalTag: string)
    (replacesId: uint32)
    (icon: string)
    (summary: string)
    (body: string)
    (expireMs: int)
    : Result<uint32, string> =
    if b.ActiveNotificationIds.Count >= b.Cap.Rights.MaxNotifications then
        Result.Error "notification_quota_exceeded"
    else
        let nid =
            if replacesId <> 0u then replacesId
            else
                let n = b.NextNotifyId
                b.NextNotifyId <- n + 1u
                n
        let entry : PostedNotification = {
            NotifyId = nid
            PortalTag = portalTag
            AppId = b.Cap.AppId
            BadgeTag = badgeTag b.Cap.Badge
            Summary = summary
            Body = body
            Icon = icon
            ExpireMs = expireMs
        }
        b.ActiveNotificationIds.Add (nid, portalTag)
        b.Telemetry.NotificationsPosted <- b.Telemetry.NotificationsPosted + 1L
        match b.Cap.Ports.NotifySink with
        | Some sink -> sink.OnPost entry
        | None -> ()
        Result.Ok nid

let private handlePortalNotification (b: PortalBridge) (msg: DbusMessage) (iface: string) (mem: string) : unit =
    if not b.Cap.Rights.AllowNotifications then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Notification capability denied"
    else
        let isImpl = (iface = IFACE_IMPL_NOTIFICATION)
        match mem, msg.Body with
        | "AddNotification", [ DStr id; DArray (_, entries) ] when not isImpl ->
            let title = match tryFindDictStr entries "title" with Some s -> s | None -> ""
            let body = match tryFindDictStr entries "body" with Some s -> s | None -> ""
            match postNotificationInternal b id 0u "" title body 5000 with
            | Result.Ok _ -> emitReturnReply b msg.Serial [] []
            | Result.Error e -> emitErrorReply b msg.Serial ERR_FAILED e
        | "AddNotification", [ DStr _appId; DStr id; DArray (_, entries) ] when isImpl ->
            let title = match tryFindDictStr entries "title" with Some s -> s | None -> ""
            let body = match tryFindDictStr entries "body" with Some s -> s | None -> ""
            match postNotificationInternal b id 0u "" title body 5000 with
            | Result.Ok _ -> emitReturnReply b msg.Serial [] []
            | Result.Error e -> emitErrorReply b msg.Serial ERR_FAILED e
        | "RemoveNotification", [ DStr id ] when not isImpl ->
            let mutable i = b.ActiveNotificationIds.Count - 1
            while i >= 0 do
                let (nid, tag) = b.ActiveNotificationIds.[i]
                if tag = id then
                    b.ActiveNotificationIds.RemoveAt i
                    match b.Cap.Ports.NotifySink with
                    | Some sink -> sink.OnWithdraw b.Cap.AppId nid tag
                    | None -> ()
                i <- i - 1
            emitReturnReply b msg.Serial [] []
        | "RemoveNotification", [ DStr _; DStr id ] when isImpl ->
            let mutable i = b.ActiveNotificationIds.Count - 1
            while i >= 0 do
                let (nid, tag) = b.ActiveNotificationIds.[i]
                if tag = id then
                    b.ActiveNotificationIds.RemoveAt i
                    match b.Cap.Ports.NotifySink with
                    | Some sink -> sink.OnWithdraw b.Cap.AppId nid tag
                    | None -> ()
                i <- i - 1
            emitReturnReply b msg.Serial [] []
        | _ ->
            emitErrorReply b msg.Serial ERR_INVALID_ARGS ("Bad portal notification call: " + mem)

let private handleFdoNotifications (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    if not b.Cap.Rights.AllowNotifications then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Notification capability denied"
    else
        match mem, msg.Body with
        | "GetServerInformation", _ ->
            emitReturnReply b msg.Serial [ DStr "rbt-sumi"; DStr "RBT-OS"; DStr "1.0"; DStr "1.2" ] []
        | "GetCapabilities", _ ->
            emitReturnReply b msg.Serial [ DArray ("s", [ DStr "body"; DStr "actions"; DStr "icon-static" ]) ] []
        | "Notify", [ DStr _app; DU32 replacesId; DStr icon; DStr summary; DStr body; DArray _; DArray _; DI32 expire ] ->
            match postNotificationInternal b "" replacesId icon summary body (int expire) with
            | Result.Ok nid -> emitReturnReply b msg.Serial [ DU32 nid ] []
            | Result.Error e -> emitErrorReply b msg.Serial ERR_FAILED e
        | "CloseNotification", [ DU32 nid ] ->
            let mutable i = b.ActiveNotificationIds.Count - 1
            while i >= 0 do
                let (id, tag) = b.ActiveNotificationIds.[i]
                if id = nid then
                    b.ActiveNotificationIds.RemoveAt i
                    match b.Cap.Ports.NotifySink with
                    | Some sink -> sink.OnWithdraw b.Cap.AppId id tag
                    | None -> ()
                i <- i - 1
            emitSignalMsg b PATH_NOTIFICATIONS BUS_NOTIFICATIONS "NotificationClosed" [ DU32 nid; DU32 3u ]
            emitReturnReply b msg.Serial [] []
        | _ ->
            emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD mem

let private handleMpris (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    if not b.Cap.Rights.AllowMpris then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "MPRIS capability denied"
    else
        let ensurePlayer () =
            if b.RegisteredMedia.Count > 0 then b.RegisteredMedia.[0]
            else
                let st : MediaPlayerState = {
                    BusName = b.AllowedMprisBus
                    AppId = b.Cap.AppId
                    BadgeTag = badgeTag b.Cap.Badge
                    Identity = b.Cap.AppId
                    PlaybackStatus = "Stopped"
                    TrackTitle = ""
                    TrackArtist = ""
                }
                b.RegisteredMedia.Add st
                match b.Cap.Ports.PanelMedia with
                | Some pm -> pm.OnPlayerRegistered st
                | None -> ()
                st
        let player = ensurePlayer ()
        b.Telemetry.MprisActions <- b.Telemetry.MprisActions + 1L
        match mem, msg.Body with
        | "PublishState", [ DStr identity; DStr status; DStr title; DStr artist ] ->
            player.Identity <- identity
            player.PlaybackStatus <- status
            player.TrackTitle <- title
            player.TrackArtist <- artist
            match b.Cap.Ports.PanelMedia with
            | Some pm -> pm.OnPlayerUpdated player
            | None -> ()
            emitReturnReply b msg.Serial [] []
        | "Play", _ ->
            player.PlaybackStatus <- "Playing"
            match b.Cap.Ports.PanelMedia with Some pm -> pm.OnPlayerUpdated player | None -> ()
            emitReturnReply b msg.Serial [] []
        | "Pause", _ ->
            player.PlaybackStatus <- "Paused"
            match b.Cap.Ports.PanelMedia with Some pm -> pm.OnPlayerUpdated player | None -> ()
            emitReturnReply b msg.Serial [] []
        | "Stop", _ ->
            player.PlaybackStatus <- "Stopped"
            match b.Cap.Ports.PanelMedia with Some pm -> pm.OnPlayerUpdated player | None -> ()
            emitReturnReply b msg.Serial [] []
        | "Get", [ DStr _; DStr prop ] ->
            if prop = "PlaybackStatus" then emitReturnReply b msg.Serial [ variant (DStr player.PlaybackStatus) ] []
            elif prop = "Identity" then emitReturnReply b msg.Serial [ variant (DStr player.Identity) ] []
            else emitErrorReply b msg.Serial ERR_NOT_FOUND ("Unknown MPRIS prop: " + prop)
        | "GetAll", _ ->
            let d = dictSV [
                "Identity", variant (DStr player.Identity)
                "PlaybackStatus", variant (DStr player.PlaybackStatus)
                "Metadata", variant (dictSV [
                    "xesam:title", variant (DStr player.TrackTitle)
                    "xesam:artist", variant (DArray ("s", [ DStr player.TrackArtist ]))
                ])
            ]
            emitReturnReply b msg.Serial [ d ] []
        | _ ->
            emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD ("Unknown MPRIS method: " + mem)

let private handleStatusNotifier (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    if not b.Cap.Rights.AllowStatusNotifier then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "StatusNotifier capability denied"
    else
        match mem, msg.Body with
        | "RegisterStatusNotifierItem", [ DStr serviceId ] ->
            if b.RegisteredTray.Count >= b.Cap.Rights.MaxTrayItems then
                emitErrorReply b msg.Serial ERR_FAILED "tray_quota_exceeded"
            else
                // Scope tray registration strictly to this app's identity
                let scopedId =
                    if strStartsWith serviceId b.AllowedTrayBus || serviceId = b.UniqueName || strStartsWith serviceId "/" then serviceId
                    else b.AllowedTrayBus + "/" + serviceId
                let item : TrayItemRegistration = {
                    ServiceId = scopedId
                    AppId = b.Cap.AppId
                    BadgeTag = badgeTag b.Cap.Badge
                    Title = b.Cap.AppId
                    Status = "Active"
                }
                b.RegisteredTray.Add item
                b.Telemetry.TrayRegistrations <- b.Telemetry.TrayRegistrations + 1L
                match b.Cap.Ports.PanelTray with
                | Some pt -> pt.OnItemRegistered item
                | None -> ()
                emitSignalMsg b PATH_SNW IFACE_SNW "StatusNotifierItemRegistered" [ DStr scopedId ]
                emitReturnReply b msg.Serial [] []
        | "RegisterStatusNotifierHost", _ ->
            emitSignalMsg b PATH_SNW IFACE_SNW "StatusNotifierHostRegistered" []
            emitReturnReply b msg.Serial [] []
        | "Get", [ DStr _; DStr prop ] ->
            if prop = "IsStatusNotifierHostRegistered" then
                emitReturnReply b msg.Serial [ variant (DBool true) ] []
            elif prop = "RegisteredStatusNotifierItems" then
                let mutable xs = []
                let mutable i = b.RegisteredTray.Count - 1
                while i >= 0 do
                    xs <- DStr b.RegisteredTray.[i].ServiceId :: xs
                    i <- i - 1
                emitReturnReply b msg.Serial [ variant (DArray ("s", xs)) ] []
            elif prop = "ProtocolVersion" then
                emitReturnReply b msg.Serial [ variant (DI32 0) ] []
            else emitErrorReply b msg.Serial ERR_NOT_FOUND prop
        | _ ->
            emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD mem

let private bytesOfDVal (v: DVal) : byte[] =
    match v with
    | DArray (_, xs) ->
        let out = ResizeArray<byte>()
        for x in xs do
            match x with
            | DByte by -> out.Add by
            | _ -> ()
        let arr = Array.zeroCreate<byte> out.Count
        let mutable i = 0
        while i < out.Count do
            arr.[i] <- out.[i]
            i <- i + 1
        arr
    | _ -> [||]

let private dvalOfBytes (bs: byte[]) : DVal =
    let mutable xs = []
    let mutable i = bs.Length - 1
    while i >= 0 do
        xs <- DByte bs.[i] :: xs
        i <- i - 1
    DArray ("y", xs)

let private parseStringAttrs (v: DVal) : (string * string) list =
    match v with
    | DArray (_, entries) ->
        let res = ResizeArray<string * string>()
        for e in entries do
            match e with
            | DDictEntry (DStr k, DStr vv) -> res.Add (k, vv)
            | _ -> ()
        let mutable out = []
        let mutable i = res.Count - 1
        while i >= 0 do
            out <- res.[i] :: out
            i <- i - 1
        out
    | _ -> []

let private attrsMatch (query: (string * string) list) (itemAttrs: (string * string) list) : bool =
    let mutable allOk = true
    for (qk, qv) in query do
        if allOk then
            let mutable hit = false
            for (ik, iv) in itemAttrs do
                if ik = qk && iv = qv then hit <- true
            if not hit then allOk <- false
    allOk

let private handleSecrets (b: PortalBridge) (msg: DbusMessage) (mem: string) : unit =
    if not b.Cap.Rights.AllowSecrets then
        emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Secrets capability denied"
    else
        match b.Cap.Ports.Keyring with
        | None -> emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Scoped keyring capability not wired"
        | Some store ->
            // Enforce strict per-app keyring isolation!
            if store.OwnerAppId <> b.Cap.AppId || store.OwnerCompartmentId <> b.Cap.CompartmentId then
                b.Telemetry.AmbientBusDenied <- b.Telemetry.AmbientBusDenied + 1L
                emitErrorReply b msg.Serial ERR_ACCESS_DENIED "Keyring owner mismatch"
            else
                b.Telemetry.SecretOps <- b.Telemetry.SecretOps + 1L
                match mem, msg.Body with
                | "OpenSession", [ DStr algo; _ ] ->
                    if algo = "plain" then
                        let sid = store.NextSessionSeq
                        store.NextSessionSeq <- sid + 1
                        let sp = "/org/freedesktop/secrets/session/s" + formatDecInt sid
                        store.Sessions.Add sp
                        emitReturnReply b msg.Serial [ variant (DStr ""); DPath sp ] []
                    else
                        emitErrorReply b msg.Serial ERR_INVALID_ARGS ("Unsupported session algo: " + algo)
                | "CreateItem", [ DArray (_, props); DStruct [ DPath _sess; _parms; valBytes; DStr ct ]; DBool replace ] ->
                    let label = match tryFindDictStr props "org.freedesktop.Secret.Item.Label" with Some s -> s | None -> "secret"
                    let attrs =
                        match tryFindDictEntry props "org.freedesktop.Secret.Item.Attributes" with
                        | Some a -> parseStringAttrs a
                        | None -> []
                    let secretBytes = bytesOfDVal valBytes
                    let mutable existingIdx = -1
                    let mutable i = 0
                    while i < store.Items.Count && existingIdx < 0 do
                        if attrsMatch attrs store.Items.[i].Attributes && attrs.Length > 0 then existingIdx <- i
                        i <- i + 1
                    if existingIdx >= 0 && replace then
                        store.Items.[existingIdx].SecretValue <- secretBytes
                        store.Items.[existingIdx].ContentType <- ct
                        emitReturnReply b msg.Serial [ DPath store.Items.[existingIdx].ObjectPath; DPath "/" ] []
                    elif store.Items.Count >= b.Cap.Rights.MaxSecrets then
                        emitErrorReply b msg.Serial ERR_FAILED "keyring_quota_exceeded"
                    else
                        let id = store.NextItemSeq
                        store.NextItemSeq <- id + 1
                        let itemPath = PATH_SECRETS_DEFAULT_COLL + "/" + formatDecInt id
                        store.Items.Add {
                            ObjectPath = itemPath
                            AppId = b.Cap.AppId
                            Label = label
                            Attributes = attrs
                            SecretValue = secretBytes
                            ContentType = ct
                        }
                        emitReturnReply b msg.Serial [ DPath itemPath; DPath "/" ] []
                | "SearchItems", [ attrsVal ] ->
                    let query = parseStringAttrs attrsVal
                    let mutable unlocked = []
                    let mutable i = store.Items.Count - 1
                    while i >= 0 do
                        if attrsMatch query store.Items.[i].Attributes then
                            unlocked <- DPath store.Items.[i].ObjectPath :: unlocked
                        i <- i - 1
                    emitReturnReply b msg.Serial [ DArray ("o", unlocked); DArray ("o", []) ] []
                | "GetSecrets", [ DArray (_, paths); DPath sessPath ] ->
                    let mutable dictEntries = []
                    for p in paths do
                        match p with
                        | DPath op ->
                            let mutable i = 0
                            while i < store.Items.Count do
                                let it = store.Items.[i]
                                if it.ObjectPath = op then
                                    let secStruct = DStruct [ DPath sessPath; dvalOfBytes [||]; dvalOfBytes it.SecretValue; DStr it.ContentType ]
                                    dictEntries <- DDictEntry (DPath op, secStruct) :: dictEntries
                                i <- i + 1
                        | _ -> ()
                    emitReturnReply b msg.Serial [ DArray ("{o(oayays)}", dictEntries) ] []
                | "Unlock", [ DArray (_, objs) ] ->
                    emitReturnReply b msg.Serial [ DArray ("o", objs); DPath "/" ] []
                | "Close", _ ->
                    emitReturnReply b msg.Serial [] []
                | _ ->
                    emitErrorReply b msg.Serial ERR_UNKNOWN_METHOD ("Unknown secrets method: " + mem)

// ============================================================================
// Core D-Bus Message Dispatch (Transport-Agnostic!)
// ============================================================================

let dispatchMessage (b: PortalBridge) (msg: DbusMessage) : unit =
    b.Telemetry.MessagesHandled <- b.Telemetry.MessagesHandled + 1L
    if not (isPortalBridgeLive b) then
        b.Telemetry.RevokedCallsRejected <- b.Telemetry.RevokedCallsRejected + 1L
        if msg.Type = MSG_TYPE_METHOD_CALL && (msg.Flags &&& FLAG_NO_REPLY_EXPECTED) = 0uy then
            emitErrorReply b msg.Serial ERR_ACCESS_DENIED "PortalBridge revoked"
    elif msg.Type = MSG_TYPE_METHOD_CALL then
        let dest = match msg.Destination with Some d -> d | None -> ""
        let iface = match msg.Interface with Some i -> i | None -> ""
        let mem = match msg.Member with Some m -> m | None -> ""
        let path = match msg.Path with Some p -> p | None -> ""
        // FAIL-CLOSED ALLOWLIST CHECK!
        if dest.Length > 0 && not (isBusNameAllowlisted b dest) then
            b.Telemetry.AmbientBusDenied <- b.Telemetry.AmbientBusDenied + 1L
            emitErrorReply b msg.Serial ERR_ACCESS_DENIED ("Ambient/unlisted bus destination denied: " + dest)
        else
            b.Telemetry.CallsAllowed <- b.Telemetry.CallsAllowed + 1L
            if dest = BUS_DBUS || iface = BUS_DBUS || path = PATH_DBUS then
                handleDbusDaemon b msg mem
            elif iface = IFACE_PORTAL_FILE_CHOOSER || iface = IFACE_IMPL_FILE_CHOOSER then
                handleFileChooser b msg iface mem
            elif iface = IFACE_PORTAL_OPEN_URI || iface = IFACE_IMPL_OPEN_URI then
                handleOpenUri b msg iface mem
            elif iface = IFACE_PORTAL_SETTINGS || iface = IFACE_IMPL_SETTINGS then
                handleSettings b msg mem
            elif iface = IFACE_PORTAL_NOTIFICATION || iface = IFACE_IMPL_NOTIFICATION then
                handlePortalNotification b msg iface mem
            elif dest = BUS_NOTIFICATIONS || iface = BUS_NOTIFICATIONS || path = PATH_NOTIFICATIONS then
                handleFdoNotifications b msg mem
            elif dest = b.AllowedMprisBus || iface = IFACE_MPRIS_ROOT || iface = IFACE_MPRIS_PLAYER || path = PATH_MPRIS then
                handleMpris b msg mem
            elif dest = BUS_SNW || iface = IFACE_SNW || path = PATH_SNW then
                handleStatusNotifier b msg mem
            elif dest = BUS_SECRETS || iface = IFACE_SECRET_SERVICE || iface = IFACE_SECRET_COLLECTION || iface = IFACE_SECRET_ITEM || iface = IFACE_SECRET_SESSION || strStartsWith path PATH_SECRETS then
                handleSecrets b msg mem
            else
                b.Telemetry.AmbientBusDenied <- b.Telemetry.AmbientBusDenied + 1L
                emitErrorReply b msg.Serial ERR_ACCESS_DENIED ("Unlisted portal interface denied: " + iface)
    elif msg.Type = MSG_TYPE_SIGNAL then
        // Handle MPRIS PropertiesChanged signals emitted by media apps
        let iface = match msg.Interface with Some i -> i | None -> ""
        let mem = match msg.Member with Some m -> m | None -> ""
        let path = match msg.Path with Some p -> p | None -> ""
        if b.Cap.Rights.AllowMpris && path = PATH_MPRIS && iface = IFACE_DBUS_PROPERTIES && mem = "PropertiesChanged" then
            match msg.Body with
            | DStr targetIface :: DArray (_, changed) :: _ when targetIface = IFACE_MPRIS_PLAYER ->
                if b.RegisteredMedia.Count > 0 then
                    let p = b.RegisteredMedia.[0]
                    match tryFindDictStr changed "PlaybackStatus" with
                    | Some st -> p.PlaybackStatus <- st
                    | None -> ()
                    b.Telemetry.MprisActions <- b.Telemetry.MprisActions + 1L
                    match b.Cap.Ports.PanelMedia with Some pm -> pm.OnPlayerUpdated p | None -> ()
            | _ -> ()

// ============================================================================
// Transport Adapter 1: Native AF_UNIX Stream (SASL EXTERNAL + Binary D-Bus)
// ============================================================================

/// Feed raw bytes from a native AF_UNIX socket (or vsock stream) into the bridge.
/// Handles SASL EXTERNAL negotiation automatically and dispatches every complete
/// D-Bus binary frame. Returns the number of D-Bus messages dispatched.
let feedStreamBytes (b: PortalBridge) (chunk: byte[]) (offset: int) (count: int) : Result<int, string> =
    if count <= 0 then Result.Ok 0
    else
        let mutable pos = offset
        let mutable rem = count
        if b.Sasl.Phase <> Ready then
            let (consumed, saslReplies) = feedSasl b.Sasl chunk pos rem
            for r in saslReplies do
                enqueueWire b r []
            pos <- pos + consumed
            rem <- rem - consumed
        if rem > 0 then
            let mutable i = 0
            while i < rem do
                b.StreamBuf.Add chunk.[pos + i]
                i <- i + 1
        let mutable dispatched = 0
        let mutable err : string option = None
        let mutable keepGoing = true
        while keepGoing && err.IsNone && b.StreamBuf.Count >= 16 do
            let raw = Array.zeroCreate<byte> b.StreamBuf.Count
            let mutable k = 0
            while k < b.StreamBuf.Count do
                raw.[k] <- b.StreamBuf.[k]
                k <- k + 1
            match frameTotalLen raw raw.Length with
            | Result.Error e -> err <- Some e
            | Result.Ok None -> keepGoing <- false
            | Result.Ok (Some totalLen) ->
                if totalLen > raw.Length then
                    keepGoing <- false
                else
                    match decodeMessage raw totalLen with
                    | Result.Error e -> err <- Some e
                    | Result.Ok msg ->
                        // Consume totalLen bytes from StreamBuf
                        let remaining = raw.Length - totalLen
                        b.StreamBuf.Clear ()
                        let mutable m = 0
                        while m < remaining do
                            b.StreamBuf.Add raw.[totalLen + m]
                            m <- m + 1
                        dispatchMessage b msg
                        dispatched <- dispatched + 1
        match err with
        | Some e -> Result.Error e
        | None -> Result.Ok dispatched

let hasPendingOutbound (b: PortalBridge) : bool =
    b.Outbound.Count > 0

let drainOutboundPackets (b: PortalBridge) : DbusOutboundPacket[] =
    let arr = Array.zeroCreate<DbusOutboundPacket> b.Outbound.Count
    let mutable i = 0
    while i < b.Outbound.Count do
        arr.[i] <- b.Outbound.[i]
        i <- i + 1
    b.Outbound.Clear ()
    arr

// ============================================================================
// Transport Adapter 2: virtio-vsock (HvVsock) for Linux / Flatpak VMs!
// ============================================================================

/// Attach the exact same transport-agnostic `PortalBridge` onto a `HvVsock.VsockMux`
/// stream (`VSOCK_PORT_UNIX_PORTAL_DBUS = 5002u`) so Linux/Flatpak VMs share the
/// exact same capability-gated D-Bus portal & desktop integration bridge!
let attachToVsock (b: PortalBridge) (mux: VsockMux) : bool =
    if not (isPortalBridgeLive b) then false
    else
        listenPort mux VSOCK_PORT_UNIX_PORTAL_DBUS

let pumpVsockStream (b: PortalBridge) (mux: VsockMux) (streamId: int) : Result<int, string> =
    if not (isPortalBridgeLive b) then
        hostReset mux streamId |> ignore
        Result.Error "portal_bridge_revoked"
    else
        b.AttachedVsock <- Some (mux, streamId)
        let rxChunk = Array.zeroCreate<byte> 4096
        let mutable totalDispatched = 0
        let mutable feedErr : string option = None
        let mutable more = true
        while more && feedErr.IsNone do
            let n = hostRecv mux streamId rxChunk 0 rxChunk.Length
            if n <= 0 then more <- false
            else
                match feedStreamBytes b rxChunk 0 n with
                | Result.Ok d -> totalDispatched <- totalDispatched + d
                | Result.Error e -> feedErr <- Some e
        let packets = drainOutboundPackets b
        let mutable i = 0
        while i < packets.Length do
            let wire = packets.[i].WireBytes
            if wire.Length > 0 then
                hostSend mux streamId wire 0 wire.Length |> ignore
            i <- i + 1
        match feedErr with
        | Some e -> Result.Error e
        | None -> Result.Ok totalDispatched
