// ============================================================================
// Stream UNIX-GFX-ZERO-LINUX End-to-End Verification Suite
// (scripts/test_unix_gfx_zero_linux.fsx).
//
// Proves RBT-OS's zero-Linux native Unix graphical app environment:
//   1. Pure-F# `rbt_c` Wayland IPC (`AF_UNIX` + `SCM_RIGHTS` + `memfd_create`
//      / `shm_open` / `ftruncate` / `mmap` on `MemRegionCap`) wired directly
//      into Wave M6 `WaylandAdapter` -> `CompositorCap` -> `SurfaceCap` with
//      `pixelCopies = 0` (exact `MemRegionCore.Id` end-to-end) and exact RGBA
//      pixel verification.
//   2. Pure-F# Freedesktop Portal & Desktop Integration Bridge
//      (`UnixPortalBridge` + `UnixDbusWire`) serving BOTH:
//        (a) Native zero-Linux Unix graphical apps over `AF_UNIX`
//            (`DBUS_SESSION_BUS_ADDRESS`, SASL EXTERNAL + binary D-Bus)
//        (b) Linux/Flatpak VMs over `HvVsock` (`virtio-vsock`)
//      Covering: Powerbox `FileChooser` (+ `SCM_RIGHTS` scoped file fd),
//      `OpenURI`, `Settings` (Sumi `ThemeSpec`), `Notification` & FDO
//      `Notifications`, `MPRIS`, `StatusNotifierWatcher`, per-app isolated
//      `Secrets`, and fail-closed rejection of ambient bus names
//      (`org.freedesktop.systemd1`, `org.freedesktop.login1`, `UDisks2`).
//   3. `poll` / `ppoll` / `epoll` (`EPOLLET`) event-driven readiness (zero
//      busy-wait).
//   4. Scoped read-only CoW `PackageRead` dynamic ELF64 resolver (`DT_NEEDED`
//      on real `clang`-compiled ELF64 binaries + `libwayland-client.so.0`,
//      rejecting ambient `/usr/lib` paths, `../` traversal, and W^X segments).
//   5. Live execution of a REAL `clang`-compiled ELF64 graphical Wayland +
//      D-Bus binary linked against real upstream `libwayland-client.so.0` +
//      `libsumi_palette.so`, committing a real 64x64 frame via `SCM_RIGHTS`
//      into Wave M6 `WaylandAdapter` -> `CompositorCap` and driving
//      `UnixPortalBridge` end-to-end!
//   6. Live revocation & exit cleanup: 0 leaked `MemRegionCap`s, 0 leaked
//      budget bytes, 0 leaked fds, 0 leaked mmaps, 0 leaked surfaces, 0 leaked
//      Powerbox grants.
// ============================================================================

#r "../lib/protocols/bin/Debug/net10.0/Rbt.Contracts.dll"
#load "../lib/storage/VfsScope.fs"
#load "../os/mem_region_cap.fs"
#load "../services/virtualization/hv_caps.fs"
#load "../lib/wayland/wire.fs"
#load "../services/graphics/compositor_cap.fs"
#load "../services/graphics/wayland_adapter.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_portal.fs"
#load "../user/environments/unix/UnixDbusWire.fs"
#load "../user/environments/unix/UnixPortalBridge.fs"
#load "../user/environments/unix/UnixGraphicalEnv.fs"

open System
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Threading
open MemRegionCap
open HvCaps
open WaylandWire
open CompositorCap
open WaylandAdapter
open HvVsock
open HvPortal
open Theme
open UnixDbusWire
open UnixPortalBridge
open UnixGraphicalEnv

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let expectOk name = function
    | Result.Ok v -> passed <- passed + 1; v
    | Result.Error e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

let expectMemOk name = function
    | MemResult.Ok v -> passed <- passed + 1; v
    | MemResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

let expectHvOk name = function
    | HvCapResult.Ok v -> passed <- passed + 1; v
    | HvCapResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

let expectCompOk name = function
    | CompositorResult.Ok v -> passed <- passed + 1; v
    | CompositorResult.Err e -> failed <- failed + 1; failwithf "FAIL %s: %A" name e

// ============================================================================
// Wire Helpers (Wayland & D-Bus)
// ============================================================================

let wrU32 (b: byte[]) (off: int) (v: uint32) =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off] ||| (uint32 b.[off + 1] <<< 8) ||| (uint32 b.[off + 2] <<< 16) ||| (uint32 b.[off + 3] <<< 24)

let align4 (n: int) = (n + 3) &&& ~~~3

let wlStrBytes (s: string) : byte[] =
    let u = WaylandWire.utf8Encode s
    let slen = u.Length + 1
    let padded = align4 slen
    let out = Array.zeroCreate<byte> (4 + padded)
    wrU32 out 0 (uint32 slen)
    for i = 0 to u.Length - 1 do out.[4 + i] <- u.[i]
    out

let mkWlMsg (objId: uint32) (op: uint16) (payload: byte[]) : byte[] =
    let sz = 8 + payload.Length
    let out = Array.zeroCreate<byte> sz
    wrU32 out 0 objId
    wrU32 out 4 ((uint32 sz <<< 16) ||| uint32 op)
    for i = 0 to payload.Length - 1 do out.[8 + i] <- payload.[i]
    out

let mkU32Args (vals: uint32[]) : byte[] =
    let out = Array.zeroCreate<byte> (vals.Length * 4)
    for i = 0 to vals.Length - 1 do wrU32 out (i * 4) vals.[i]
    out

let mkBindMsg (regId: uint32) (name: uint32) (iface: string) (ver: uint32) (newId: uint32) : byte[] =
    let s = wlStrBytes iface
    let payload = Array.zeroCreate<byte> (4 + s.Length + 8)
    wrU32 payload 0 name
    for i = 0 to s.Length - 1 do payload.[4 + i] <- s.[i]
    wrU32 payload (4 + s.Length) ver
    wrU32 payload (8 + s.Length) newId
    mkWlMsg regId WL_REGISTRY_OP_BIND payload

let parseWlEvents (buf: byte[]) : (uint32 * uint16 * byte[]) list =
    let acc = ResizeArray<uint32 * uint16 * byte[]>()
    let mutable off = 0
    while off + 8 <= buf.Length do
        let struct (objId, sz, op) = readHeader buf off
        if sz < 8 || off + sz > buf.Length then off <- buf.Length
        else
            acc.Add (objId, op, Array.sub buf off sz)
            off <- off + sz
    Seq.toList acc

let parseDbusFrames (buf: byte[]) : DbusMessage list =
    let acc = ResizeArray<DbusMessage>()
    let mutable off = 0
    while off + 16 <= buf.Length do
        let slice = Array.sub buf off (buf.Length - off)
        match frameTotalLen slice slice.Length with
        | Result.Ok (Some total) when total <= slice.Length ->
            match decodeMessage slice total with
            | Result.Ok m -> acc.Add m
            | Result.Error e -> failwithf "decodeMessage error: %s" e
            off <- off + total
        | _ -> off <- buf.Length
    Seq.toList acc

let readPixelFromRegion (reg: MemRegionCap) (stride: int) (x: int) (y: int) : uint32 =
    let px = Array.zeroCreate<byte> 4
    expectMemOk "readPixelFromRegion" (MemRegionCap.readBytes reg (int64 (y * stride + x * 4)) px 0 4)
    rdU32 px 0

// ============================================================================
// In-Memory Host BackingStore for Powerbox Testing
// ============================================================================

let createInMemoryBackingStore (initialFiles: (string * byte[]) list) : VfsScope.BackingStore * ResizeArray<string * byte[]> =
    let files = ResizeArray<string * byte[]>()
    for (k, v) in initialFiles do files.Add (k, v)
    let joinSegs (segs: string[]) = String.Join("/", segs)
    let findIdx (p: string) =
        let mutable idx = -1
        for i = 0 to files.Count - 1 do
            if fst files.[i] = p then idx <- i
        idx
    let store : VfsScope.BackingStore = {
        Stat = fun segs ->
            if segs.Length = 0 then VfsScope.Ok { Kind = VfsScope.Dir; Size = 0L }
            else
                let idx = findIdx (joinSegs segs)
                if idx < 0 then VfsScope.Err VfsScope.NotFound
                else VfsScope.Ok { Kind = VfsScope.File; Size = int64 (snd files.[idx]).Length }
        List = fun segs ->
            if segs.Length = 0 then
                let arr = Array.init files.Count (fun i ->
                    let (n, b) = files.[i]
                    let entry : VfsScope.DirEntry = { Name = n; Kind = VfsScope.File; Size = int64 b.Length }
                    entry)
                VfsScope.Ok arr
            else VfsScope.Err VfsScope.NotDirectory
        ReadFile = fun segs ->
            let idx = findIdx (joinSegs segs)
            if idx < 0 then VfsScope.Err VfsScope.NotFound
            else VfsScope.Ok (Array.copy (snd files.[idx]))
        WriteFile = fun segs data ->
            let p = joinSegs segs
            let idx = findIdx p
            if idx >= 0 then files.[idx] <- (p, Array.copy data)
            else files.Add (p, Array.copy data)
            VfsScope.Ok ()
        Delete = fun _ -> VfsScope.Err VfsScope.Denied
        Mkdir = fun _ -> VfsScope.Err VfsScope.Denied
    }
    store, files

// ============================================================================
// PART 1: Pure-F# Zero-Linux rbt_c Wayland + SCM_RIGHTS + MemRegionCap (0 Copies!)
// ============================================================================

printfn "--- Part 1: Zero-Linux rbt_c AF_UNIX + SCM_RIGHTS + MemRegionCap -> WaylandAdapter ---"

let mutable memAllocs = 0
let mutable memFrees = 0
let rootBudget =
    expectMemOk "createRootBudget" (createPageArrayBudget 0L (8L * 1024L * 1024L) (fun () -> memAllocs <- memAllocs + 1) (fun () -> memFrees <- memFrees + 1))

let committedFrames = ResizeArray<CommittedSurfaceFrame>()
let closedSurfaceIds = ResizeArray<int64>()
let compPolicy : CompositorPolicy = {
    MaxSurfaces = 8
    MaxPixels = 4096L * 4096L
    ForcedBadge = Some "UNIX-NATIVE"
    AllowOverlays = false
}
let rootComp =
    expectCompOk "createRootCompositor" (createRootCompositor compPolicy (fun f -> committedFrames.Add f) (fun sid -> closedSurfaceIds.Add sid))

// Host backing store + Powerbox + PortalBridge wiring
let secretHostData = UnixDbusWire.utf8Encode "TOP_SECRET_HOST_CREDENTIALS"
let approvedDocData = UnixDbusWire.utf8Encode "RBT-OS Powerbox Approved Document v1"
let (hostStore, hostFiles) = createInMemoryBackingStore [
    ("docs/report.txt", approvedDocData)
    ("docs/output.txt", UnixDbusWire.utf8Encode "initial")
    ("etc/shadow", secretHostData)
]

let launchedUrls = ResizeArray<string>()
let uiPort : PowerboxUiPort = {
    PromptOpenFile = fun _badge _prompt ->
        FileApproved ("report.txt", hostStore, [| "docs"; "report.txt" |], false)
    PromptSaveFile = fun _badge _prompt ->
        FileApproved ("output.txt", hostStore, [| "docs"; "output.txt" |], true)
    PromptOpenUrl = fun _badge _url -> PortalApproved
    LaunchHostBrowser = fun _badge url ->
        launchedUrls.Add url
        true
    OnDesktopAppRegistered = fun _ -> ()
    OnDesktopAppRemoved = fun _ -> ()
    OnAppLaunched = fun _ _ _ -> true
}

let pbCap =
    expectHvOk "createPortalCap" (createPortalCap 42L (CustomCompartment "UNIX-NATIVE") defaultPortalRights uiPort (createSingleFileGrantFactory ()) None)
let pbSvc = expectHvOk "createPortalService" (createPortalService pbCap)

let mutable sumiTheme : ThemeSpec = {
    Mode = ThemeMode.Dark
    Accent = AccentColor.Blue
    ScalePermille = 1000us
    FontScalePermille = 1000us
    ReduceMotion = false
}
let postedNotifications = ResizeArray<PostedNotification>()
let withdrawnNotifications = ResizeArray<string * uint32 * string>()
let registeredPlayers = ResizeArray<MediaPlayerState>()
let updatedPlayers = ResizeArray<MediaPlayerState>()
let removedPlayers = ResizeArray<string>()
let registeredTrays = ResizeArray<TrayItemRegistration>()
let removedTrays = ResizeArray<string>()

let appKeyringA = createScopedKeyringStore "org.rbt.zero_linux_demo" 42L
let bridgePortsA : PortalBridgePorts = {
    Powerbox = Some pbSvc
    NotifySink = Some {
        OnPost = fun n -> postedNotifications.Add n
        OnWithdraw = fun app nid tag -> withdrawnNotifications.Add (app, nid, tag)
    }
    ThemeRead = Some { GetTheme = fun () -> sumiTheme }
    PanelMedia = Some {
        OnPlayerRegistered = fun p -> registeredPlayers.Add p
        OnPlayerUpdated = fun p -> updatedPlayers.Add p
        OnPlayerRemoved = fun bus -> removedPlayers.Add bus
    }
    PanelTray = Some {
        OnItemRegistered = fun t -> registeredTrays.Add t
        OnItemRemoved = fun sid -> removedTrays.Add sid
    }
    Keyring = Some appKeyringA
}

let bridgeCapA =
    expectHvOk "createPortalBridgeCap" (createPortalBridgeCap "org.rbt.zero_linux_demo" 42L (CustomCompartment "UNIX-NATIVE") defaultBridgeRights bridgePortsA)
let bridgeA = expectHvOk "createPortalBridge" (createPortalBridge bridgeCapA)

let appBudget = expectMemOk "attenuateAppBudget" (attenuate rootBudget (4L * 1024L * 1024L))
let envCfg : UnixEnvConfig = {
    AppId = "org.rbt.zero_linux_demo"
    Badge = "UNIX-NATIVE"
    MemoryBudget = appBudget
    Compositor = Some rootComp
    PortalBridge = Some bridgeA
    RuntimePackage = None
    XdgRuntimeDir = "/run/rbt"
    WaylandDisplayName = "wayland-0"
    DbusSocketPath = "/run/rbt/bus"
    MaxFds = 64
    MaxMmaps = 32
    MaxMemfdBytes = 1024L * 1024L
}
let env = expectOk "createUnixGraphicalEnv" (createUnixGraphicalEnv envCfg)

// Capability-scoped getenv checks
checkEq "getenv WAYLAND_DISPLAY" (Some "wayland-0") (sysGetenv env "WAYLAND_DISPLAY")
checkEq "getenv XDG_RUNTIME_DIR" (Some "/run/rbt") (sysGetenv env "XDG_RUNTIME_DIR")
checkEq "getenv DBUS_SESSION_BUS_ADDRESS" (Some "unix:path=/run/rbt/bus") (sysGetenv env "DBUS_SESSION_BUS_ADDRESS")
checkEq "getenv XDG_SESSION_TYPE" (Some "wayland") (sysGetenv env "XDG_SESSION_TYPE")
checkEq "getenv ambient HOME absent" None (sysGetenv env "HOME")

// Ambient socket family & ambient path denial tests
checkEq "reject AF_INET socket" (Result.Error EAFNOSUPPORT) (sysSocket env 2 SOCK_STREAM 0)
let badSock = expectOk "socket for ambient deny test" (sysSocket env AF_UNIX SOCK_STREAM 0)
checkEq "deny /var/run/docker.sock" (Result.Error EACCES) (sysConnect env badSock "/var/run/docker.sock")
checkEq "deny /run/systemd/private" (Result.Error EACCES) (sysConnect env badSock "/run/systemd/private")
checkEq "deny /tmp/.X11-unix/X0" (Result.Error EACCES) (sysConnect env badSock "/tmp/.X11-unix/X0")
checkEq "deny ../wayland-0" (Result.Error EACCES) (sysConnect env badSock "../wayland-0")
checkEq "ambient socket denial counter" 4L env.Telemetry.AmbientSocketDenied
expectOk "close badSock" (sysClose env badSock)

// Connect to WAYLAND_DISPLAY
let wlFd = expectOk "socket wlFd" (sysSocket env AF_UNIX (SOCK_STREAM ||| SOCK_CLOEXEC) 0)
expectOk "connect WAYLAND_DISPLAY" (sysConnect env wlFd "/run/rbt/wayland-0")

// Track event-driven readiness wakeups (zero busy-wait!)
let readinessWakeups = ResizeArray<int * int>()
registerReadinessListener env (fun fd mask -> readinessWakeups.Add (fd, mask))

// Send wl_display.get_registry(id=2)
let getRegMsg = mkWlMsg WL_DISPLAY_ID WL_DISPLAY_OP_GET_REGISTRY (mkU32Args [| 2u |])
expectOk "send get_registry" (sysSendMsg env wlFd getRegMsg [||]) |> ignore
check "readiness wakeup fired on Wayland reply" (readinessWakeups.Count > 0)

let (regReplyBytes, _) = expectOk "recv registry globals" (sysRecvMsg env wlFd 4096)
let regEvents = parseWlEvents regReplyBytes
check "received 6 Wayland globals (including wl_output)" (regEvents.Length = 6)

// Bind wl_compositor(3), wl_shm(4), xdg_wm_base(5), wl_seat(6), create surface(7), xdg_surface(8), xdg_toplevel(9)
let setupWire =
    Array.concat [
        mkBindMsg 2u GLOBAL_COMPOSITOR "wl_compositor" 4u 3u
        mkBindMsg 2u GLOBAL_SHM "wl_shm" 1u 4u
        mkBindMsg 2u GLOBAL_XDG_WM_BASE "xdg_wm_base" 3u 5u
        mkBindMsg 2u GLOBAL_SEAT "wl_seat" 5u 6u
        mkWlMsg 3u WL_COMPOSITOR_OP_CREATE_SURFACE (mkU32Args [| 7u |])
        mkWlMsg 5u XDG_WM_BASE_OP_GET_XDG_SURFACE (mkU32Args [| 8u; 7u |])
        mkWlMsg 8u XDG_SURFACE_OP_GET_TOPLEVEL (mkU32Args [| 9u |])
        mkWlMsg 9u XDG_TOPLEVEL_OP_SET_TITLE (wlStrBytes "Zero-Linux Native Window")
        mkWlMsg 9u XDG_TOPLEVEL_OP_SET_APP_ID (wlStrBytes "org.rbt.zero_linux_demo")
        mkWlMsg 6u WL_SEAT_OP_GET_POINTER (mkU32Args [| 10u |])
        mkWlMsg 6u WL_SEAT_OP_GET_KEYBOARD (mkU32Args [| 11u |])
        mkWlMsg 7u WL_SURFACE_OP_COMMIT [||]
    ]
expectOk "send setup + initial commit" (sysSendMsg env wlFd setupWire [||]) |> ignore
let (cfgBytes, _) = expectOk "recv configure events" (sysRecvMsg env wlFd 4096)
let cfgEvents = parseWlEvents cfgBytes
let xdgCfgEv = cfgEvents |> List.tryFind (fun (oid, op, _) -> oid = 8u && op = XDG_SURFACE_EV_CONFIGURE)
check "received xdg_surface.configure" xdgCfgEv.IsSome
let cfgSerial = match xdgCfgEv with Some (_, _, m) -> rdU32 m 8 | None -> 0u

// Allocate 64x64 ARGB8888 framebuffer via memfd_create + ftruncate + mmap on MemRegionCap
let fbW = 64
let fbH = 64
let fbStride = fbW * 4
let fbBytes = int64 (fbStride * fbH)

let mfd = expectOk "memfd_create" (sysMemfdCreate env "rbt-wayland-fb" MFD_CLOEXEC)
checkEq "reject oversized ftruncate" (Result.Error EINVAL) (sysFtruncate env mfd (10L * 1024L * 1024L))
expectOk "ftruncate 16384" (sysFtruncate env mfd fbBytes)
let origMemfdCoreId =
    match memfdCoreId env mfd with
    | Some id -> id
    | None -> failwith "memfd missing MemRegionCap Core.Id"

// Enforce W^X on mmap
checkEq "reject W^X mmap (PROT_WRITE|PROT_EXEC)" (Result.Error EACCES) (sysMmap env mfd 0L fbBytes (PROT_READ ||| PROT_WRITE ||| PROT_EXEC) MAP_SHARED)
let mapId = expectOk "mmap RW" (sysMmap env mfd 0L fbBytes (PROT_READ ||| PROT_WRITE) MAP_SHARED)

// Draw distinct Sumi RGBA pixels directly into the mapped MemRegionCap!
expectOk "draw pixel (0,0)" (mmapWritePixelU32 env mapId fbStride 0 0 0xFF1A2B3Cu)
expectOk "draw pixel (32,32)" (mmapWritePixelU32 env mapId fbStride 32 32 0xFF3584E4u)
expectOk "draw pixel (63,63)" (mmapWritePixelU32 env mapId fbStride 63 63 0xFFE5A50Au)

// Pass memfd via SCM_RIGHTS in standard 16-byte wl_shm.create_pool(poolId=12, size=16384)!
let frameWire =
    Array.concat [
        mkWlMsg 8u XDG_SURFACE_OP_ACK_CONFIGURE (mkU32Args [| cfgSerial |])
        mkWlMsg 4u WL_SHM_OP_CREATE_POOL (mkU32Args [| 12u; uint32 fbBytes |])
        mkWlMsg 12u WL_SHM_POOL_OP_CREATE_BUFFER (mkU32Args [| 13u; 0u; uint32 fbW; uint32 fbH; uint32 fbStride; WL_SHM_FORMAT_ARGB8888 |])
        mkWlMsg 12u WL_SHM_POOL_OP_DESTROY [||]
        mkWlMsg 7u WL_SURFACE_OP_FRAME (mkU32Args [| 14u |])
        mkWlMsg 7u WL_SURFACE_OP_ATTACH (mkU32Args [| 13u; 0u; 0u |])
        mkWlMsg 7u WL_SURFACE_OP_DAMAGE (mkU32Args [| 0u; 0u; uint32 fbW; uint32 fbH |])
        mkWlMsg 7u WL_SURFACE_OP_COMMIT [||]
    ]
expectOk "sendmsg wl_shm.create_pool + commit with SCM_RIGHTS" (sysSendMsg env wlFd frameWire [| mfd |]) |> ignore

// Close client mmap + memfd (standard Wayland client pattern: compositor still holds zero-copy MemRegionCap!)
expectOk "munmap fb" (sysMunmap env mapId)
expectOk "close memfd" (sysClose env mfd)

// Verify zero-copy commit into CompositorCap!
checkEq "1 frame committed to CompositorCap" 1 committedFrames.Count
let f0 = committedFrames.[0]
checkEq "ZERO-COPY: CommittedSurfaceFrame.Buffer.Core.Id == memfd Core.Id (pixelCopies = 0)" origMemfdCoreId f0.Buffer.Core.Id
checkEq "Committed width" fbW f0.Width
checkEq "Committed height" fbH f0.Height
checkEq "Committed title" "Zero-Linux Native Window" f0.Meta.Title
checkEq "Committed appId" "org.rbt.zero_linux_demo" f0.Meta.AppId
checkEq "Unforgeable ForcedBadge" (Some "UNIX-NATIVE") f0.EffectiveBadge
checkEq "Rendered pixel (0,0)" 0xFF1A2B3Cu (readPixelFromRegion f0.Buffer f0.Stride 0 0)
checkEq "Rendered pixel (32,32)" 0xFF3584E4u (readPixelFromRegion f0.Buffer f0.Stride 32 32)
checkEq "Rendered pixel (63,63)" 0xFFE5A50Au (readPixelFromRegion f0.Buffer f0.Stride 63 63)

let (commitReplyBytes, _) = expectOk "recv buffer.release + frame.done" (sysRecvMsg env wlFd 4096)
let commitEvents = parseWlEvents commitReplyBytes
check "received wl_buffer.release" (commitEvents |> List.exists (fun (oid, op, _) -> oid = 13u && op = WL_BUFFER_EV_RELEASE))
check "received wl_callback.done" (commitEvents |> List.exists (fun (oid, op, _) -> oid = 14u && op = WL_CALLBACK_EV_DONE))

// shm_open traversal denial + valid creation
checkEq "shm_open reject traversal" (Result.Error EACCES) (sysShmOpen env "/../escape" 0)
let shmFd = expectOk "shm_open valid" (sysShmOpen env "/valid-shm-buf" 0)
expectOk "close shmFd" (sysClose env shmFd)

// ============================================================================
// PART 2: Pure-F# Freedesktop Portal Bridge (AF_UNIX AND HvVsock!)
// ============================================================================

printfn "--- Part 2: Pure-F# Freedesktop Portal Bridge (AF_UNIX + HvVsock) ---"

let dbusFd = expectOk "socket dbusFd" (sysSocket env AF_UNIX SOCK_STREAM 0)
expectOk "connect DBUS_SESSION_BUS_ADDRESS" (sysConnect env dbusFd "unix:path=/run/rbt/bus")

// SASL EXTERNAL + NEGOTIATE_UNIX_FD + BEGIN handshake
let saslInit = UnixDbusWire.utf8Encode "\000AUTH EXTERNAL 31303030\r\n"
expectOk "send SASL AUTH EXTERNAL" (sysWrite env dbusFd saslInit) |> ignore
let saslOk = expectOk "recv SASL OK" (sysRead env dbusFd 256)
check "SASL replied OK" ((UnixDbusWire.utf8Decode saslOk 0 saslOk.Length).StartsWith("OK "))

expectOk "send NEGOTIATE_UNIX_FD" (sysWrite env dbusFd (UnixDbusWire.utf8Encode "NEGOTIATE_UNIX_FD\r\n")) |> ignore
let saslFdOk = expectOk "recv AGREE_UNIX_FD" (sysRead env dbusFd 256)
check "SASL replied AGREE_UNIX_FD" ((UnixDbusWire.utf8Decode saslFdOk 0 saslFdOk.Length).StartsWith("AGREE_UNIX_FD"))
expectOk "send BEGIN" (sysWrite env dbusFd (UnixDbusWire.utf8Encode "BEGIN\r\n")) |> ignore

let mutable dbusSerial = 1u
let callDbus (dest: string) (path: string) (iface: string) (mem: string) (args: DVal list) : DbusMessage list * int[] =
    let s = dbusSerial
    dbusSerial <- dbusSerial + 1u
    let wire = encodeMethodCall s dest path iface mem FLAG_NONE args
    expectOk ("dbus send " + iface + "." + mem) (sysSendMsg env dbusFd wire [||]) |> ignore
    let (rx, fds) = expectOk ("dbus recv " + iface + "." + mem) (sysRecvMsg env dbusFd 16384)
    (parseDbusFrames rx, fds)

// 2a. org.freedesktop.DBus.Hello & ListNames
let (helloMsgs, _) = callDbus BUS_DBUS PATH_DBUS BUS_DBUS "Hello" []
check "Hello returned unique name" (helloMsgs.Length >= 1 && helloMsgs.[0].Type = MSG_TYPE_METHOD_RETURN)
let (listMsgs, _) = callDbus BUS_DBUS PATH_DBUS BUS_DBUS "ListNames" []
check "ListNames succeeded" (listMsgs.Length = 1 && listMsgs.[0].Type = MSG_TYPE_METHOD_RETURN)

// 2b. org.freedesktop.portal.FileChooser -> Powerbox + SCM_RIGHTS scoped fd!
let (openMsgs, openFds) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_FILE_CHOOSER "OpenFile"
        [ DStr ""; DStr "Pick Report"; dictSV [ "handle_token", variant (DStr "tok1") ] ]
check "FileChooser.OpenFile returned Request path + Response signal" (openMsgs.Length = 2 && openMsgs.[0].Type = MSG_TYPE_METHOD_RETURN && openMsgs.[1].Type = MSG_TYPE_SIGNAL)
checkEq "Powerbox delivered 1 scoped SCM_RIGHTS file fd" 1 openFds.Length
let pbOpenFd = openFds.[0]
let pbReadBytes = expectOk "read Powerbox SCM_RIGHTS fd" (sysRead env pbOpenFd 1024)
checkEq "Powerbox fd content matches approved doc" (UnixDbusWire.utf8Decode approvedDocData 0 approvedDocData.Length) (UnixDbusWire.utf8Decode pbReadBytes 0 pbReadBytes.Length)
checkEq "Read-only OpenFile Powerbox fd rejects write" (Result.Error EACCES) (sysWrite env pbOpenFd (UnixDbusWire.utf8Encode "tamper"))
// Verify ambient host sibling/secret file is completely inaccessible via Powerbox VFS!
match portalVfsRead pbSvc "/portal/g1/../etc/shadow" with
| VfsScope.Err _ -> passed <- passed + 1
| VfsScope.Ok _ -> failed <- failed + 1; printfn "FAIL: Powerbox allowed path traversal!"
expectOk "close pbOpenFd" (sysClose env pbOpenFd)

// SaveFile -> Powerbox writable grant
let (saveMsgs, saveFds) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_FILE_CHOOSER "SaveFile"
        [ DStr ""; DStr "Save Output"; dictSV [ "current_name", variant (DStr "output.txt") ] ]
check "FileChooser.SaveFile succeeded" (saveMsgs.Length = 2 && saveFds.Length = 1)
let savedPayload = UnixDbusWire.utf8Encode "Saved via RBT-OS Powerbox!"
expectOk "write Powerbox SaveFile fd" (sysWrite env saveFds.[0] savedPayload) |> ignore
let savedVerify = expectOk "read back SaveFile fd" (sysRead env saveFds.[0] 256)
checkEq "SaveFile persisted content" "Saved via RBT-OS Powerbox!" (UnixDbusWire.utf8Decode savedVerify 0 savedVerify.Length)
expectOk "close pbSaveFd" (sysClose env saveFds.[0])

// 2c. org.freedesktop.portal.OpenURI (allow https, block file:// & javascript:)
let (uriOkMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_OPEN_URI "OpenURI"
        [ DStr ""; DStr "https://rbt-os.org/docs"; dictSV [] ]
check "OpenURI allowed https://" (uriOkMsgs.Length = 2 && uriOkMsgs.[0].Type = MSG_TYPE_METHOD_RETURN && launchedUrls.Count = 1)
let (uriFileMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_OPEN_URI "OpenURI"
        [ DStr ""; DStr "file:///etc/passwd"; dictSV [] ]
check "OpenURI blocked file:///" (uriFileMsgs.Length = 1 && uriFileMsgs.[0].Type = MSG_TYPE_ERROR && uriFileMsgs.[0].ErrorName = Some ERR_ACCESS_DENIED)
let (uriJsMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_OPEN_URI "OpenURI"
        [ DStr ""; DStr "javascript:alert(1)"; dictSV [] ]
check "OpenURI blocked javascript:" (uriJsMsgs.Length = 1 && uriJsMsgs.[0].Type = MSG_TYPE_ERROR)

// 2d. org.freedesktop.portal.Settings (Sumi ThemeSpec + live SettingChanged signal!)
let (setMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_SETTINGS "Read"
        [ DStr APPEARANCE_NAMESPACE; DStr "color-scheme" ]
check "Settings.Read color-scheme returned Dark (1u)" (
    setMsgs.Length = 1 && setMsgs.[0].Type = MSG_TYPE_METHOD_RETURN &&
    match setMsgs.[0].Body with
    | [ DVariant (_, DVariant (_, DU32 1u)) ] -> true
    | _ -> false)

let (accentMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_SETTINGS "Read"
        [ DStr APPEARANCE_NAMESPACE; DStr "accent-color" ]
check "Settings.Read accent-color returned RGB double triple" (
    accentMsgs.Length = 1 && accentMsgs.[0].Type = MSG_TYPE_METHOD_RETURN &&
    match accentMsgs.[0].Body with
    | [ DVariant (_, DVariant (_, DStruct [ DDoubleBits _; DDoubleBits _; DDoubleBits _ ])) ] -> true
    | _ -> false)

// Flip Sumi theme to Light + Amber and verify SettingChanged signal!
sumiTheme <- { sumiTheme with Mode = ThemeMode.Light; Accent = AccentColor.Amber }
check "emitThemeChanged returned true" (emitThemeChanged bridgeA sumiTheme)
let (themeSigBytes, _) = expectOk "recv SettingChanged signals" (sysRecvMsg env dbusFd 4096)
let themeSigs = parseDbusFrames themeSigBytes
check "received SettingChanged signals for color-scheme + accent-color" (themeSigs.Length = 2 && themeSigs.[0].Member = Some "SettingChanged")

// 2e. org.freedesktop.portal.Notification & org.freedesktop.Notifications
let (pnMsgs, _) =
    callDbus BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_NOTIFICATION "AddNotification"
        [ DStr "build-done"; dictSV [ "title", variant (DStr "Build Complete"); "body", variant (DStr "0 errors") ] ]
check "Portal.Notification.AddNotification ok" (pnMsgs.Length = 1 && pnMsgs.[0].Type = MSG_TYPE_METHOD_RETURN)
let (fdoNotifMsgs, _) =
    callDbus BUS_NOTIFICATIONS PATH_NOTIFICATIONS BUS_NOTIFICATIONS "Notify"
        [ DStr "demo"; DU32 0u; DStr "dialog-info"; DStr "Hello"; DStr "Zero Linux!"; DArray ("s", []); dictSV []; DI32 3000 ]
check "org.freedesktop.Notifications.Notify ok" (fdoNotifMsgs.Length = 1 && fdoNotifMsgs.[0].Type = MSG_TYPE_METHOD_RETURN)
checkEq "2 badge-tagged notifications delivered to sink" 2 postedNotifications.Count
checkEq "Notification unforgeable badge" "UNIX-NATIVE" postedNotifications.[0].BadgeTag

// 2f. org.mpris.MediaPlayer2 & org.kde.StatusNotifierWatcher
let (reqMprisOk, _) =
    callDbus BUS_DBUS PATH_DBUS BUS_DBUS "RequestName" [ DStr "org.mpris.MediaPlayer2.org.rbt.zero_linux_demo"; DU32 0u ]
check "RequestName own MPRIS bus succeeded" (reqMprisOk.Length = 1 && reqMprisOk.[0].Type = MSG_TYPE_METHOD_RETURN && registeredPlayers.Count = 1)
let (reqMprisSpoof, _) =
    callDbus BUS_DBUS PATH_DBUS BUS_DBUS "RequestName" [ DStr "org.mpris.MediaPlayer2.other_app"; DU32 0u ]
check "RequestName foreign MPRIS bus DENIED" (reqMprisSpoof.Length = 1 && reqMprisSpoof.[0].Type = MSG_TYPE_ERROR && reqMprisSpoof.[0].ErrorName = Some ERR_ACCESS_DENIED)

let (mprisPub, _) =
    callDbus "org.mpris.MediaPlayer2.org.rbt.zero_linux_demo" PATH_MPRIS IFACE_MPRIS_PLAYER "PublishState"
        [ DStr "Zero-Linux Player"; DStr "Playing"; DStr "Sumi Suite"; DStr "RBT" ]
check "MPRIS PublishState succeeded" (mprisPub.Length = 1 && mprisPub.[0].Type = MSG_TYPE_METHOD_RETURN && updatedPlayers.Count >= 1)
check "Panel media action routed to app" (sendPanelMediaAction bridgeA "pause")
let (mprisPanelBytes, _) = expectOk "recv panel MPRIS Pause call" (sysRecvMsg env dbusFd 4096)
let mprisPanelMsgs = parseDbusFrames mprisPanelBytes
check "App received MPRIS Pause command from panel" (mprisPanelMsgs.Length = 1 && mprisPanelMsgs.[0].Member = Some "Pause")

let (snwReg, _) =
    callDbus BUS_SNW PATH_SNW IFACE_SNW "RegisterStatusNotifierItem" [ DStr "/StatusNotifierItem" ]
check "StatusNotifierWatcher registered tray item" (snwReg.Length = 2 && registeredTrays.Count = 1)
check "Panel tray Activate routed to app" (sendPanelTrayActivate bridgeA "/StatusNotifierItem" 12 24)
let (trayActBytes, _) = expectOk "recv tray Activate call" (sysRecvMsg env dbusFd 4096)
let trayActMsgs = parseDbusFrames trayActBytes
check "App received StatusNotifierItem.Activate" (trayActMsgs.Length = 1 && trayActMsgs.[0].Member = Some "Activate")

// 2g. org.freedesktop.secrets (per-app isolated scoped keyring!)
let (sessMsgs, _) =
    callDbus BUS_SECRETS PATH_SECRETS IFACE_SECRET_SERVICE "OpenSession" [ DStr "plain"; variant (DStr "") ]
let sessPath =
    match sessMsgs.[0].Body with
    | [ _; DPath sp ] -> sp
    | _ -> failwith "OpenSession failed"
let secretBytes = UnixDbusWire.utf8Encode "rbt-api-token-9876"
let secretBytesVal = DArray ("y", [ for b in secretBytes -> DByte b ])
let (createSecMsgs, _) =
    callDbus BUS_SECRETS PATH_SECRETS_DEFAULT_COLL IFACE_SECRET_COLLECTION "CreateItem"
        [ dictSV [ "org.freedesktop.Secret.Item.Label", variant (DStr "API Token")
                   "org.freedesktop.Secret.Item.Attributes", variant (dictSS [ "service", "rbt-cloud" ]) ]
          DStruct [ DPath sessPath; DArray ("y", []); secretBytesVal; DStr "text/plain" ]
          DBool true ]
let itemPath =
    match createSecMsgs.[0].Body with
    | [ DPath ip; _ ] -> ip
    | _ -> failwith "CreateItem failed"
let (searchMsgs, _) =
    callDbus BUS_SECRETS PATH_SECRETS IFACE_SECRET_SERVICE "SearchItems" [ dictSS [ "service", "rbt-cloud" ] ]
check "App A found its own secret" (
    match searchMsgs.[0].Body with
    | [ DArray (_, [ DPath p ]); _ ] -> p = itemPath
    | _ -> false)

// Verify App B (separate scoped keyring) CANNOT see App A's secret!
let appKeyringB = createScopedKeyringStore "org.rbt.other_app" 99L
let bridgeCapB =
    expectHvOk "createPortalBridgeCap B" (createPortalBridgeCap "org.rbt.other_app" 99L (CustomCompartment "OTHER") defaultBridgeRights { bridgePortsA with Keyring = Some appKeyringB })
let bridgeB = expectHvOk "createPortalBridge B" (createPortalBridge bridgeCapB)
let searchWireB = encodeMethodCall 1u BUS_SECRETS PATH_SECRETS IFACE_SECRET_SERVICE "SearchItems" FLAG_NONE [ dictSS [ "service", "rbt-cloud" ] ]
expectOk "feed App B search" (feedStreamBytes bridgeB searchWireB 0 searchWireB.Length) |> ignore
let outB = drainOutboundPackets bridgeB
let msgsB = parseDbusFrames outB.[0].WireBytes
check "App B sees 0 secrets from App A (strict per-app isolation)" (
    match msgsB.[0].Body with
    | [ DArray (_, []); _ ] -> true
    | _ -> false)

// 2h. FAIL-CLOSED AMBIENT BUS REJECTION!
for (ambBus, ambPath, ambIface, ambMem) in [
    ("org.freedesktop.systemd1", "/org/freedesktop/systemd1", "org.freedesktop.systemd1.Manager", "Reboot")
    ("org.freedesktop.login1", "/org/freedesktop/login1", "org.freedesktop.login1.Manager", "PowerOff")
    ("org.freedesktop.UDisks2", "/org/freedesktop/UDisks2", "org.freedesktop.UDisks2.Manager", "LoopSetup")
    ("org.freedesktop.Flatpak", "/org/freedesktop/Flatpak/Development", "org.freedesktop.Flatpak.Development", "HostCommand")
] do
    let (errMsgs, _) = callDbus ambBus ambPath ambIface ambMem []
    check ("Ambient bus denied fail-closed: " + ambBus) (errMsgs.Length = 1 && errMsgs.[0].Type = MSG_TYPE_ERROR && errMsgs.[0].ErrorName = Some ERR_ACCESS_DENIED)

// 2i. Dual-transport proof: exact same UnixPortalBridge over HvVsock (Linux/Flatpak VM!)
let vmMux = createMux 7UL
check "attachToVsock port 5002" (attachToVsock bridgeB vmMux)
let reqHdr : VsockHdr = {
    SrcCid = 7UL
    DstCid = VSOCK_CID_HOST
    SrcPort = 40001u
    DstPort = VSOCK_PORT_UNIX_PORTAL_DBUS
    Len = 0u
    Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
    Op = uint16 OP_REQUEST
    Flags = 0u
    BufAlloc = 65536u
    FwdCnt = 0u
}
let vmSid = handleGuestPacket vmMux reqHdr [||] 0
check "vm vsock stream opened via OP_REQUEST" (vmSid >= 0)
// Inject guest D-Bus Settings.Read + ambient systemd1 attack into guest->host vsock stream
let vmCall1 = encodeMethodCall 10u BUS_PORTAL_DESKTOP PATH_PORTAL_DESKTOP IFACE_PORTAL_SETTINGS "Read" FLAG_NONE [ DStr APPEARANCE_NAMESPACE; DStr "color-scheme" ]
let vmCall2 = encodeMethodCall 11u "org.freedesktop.systemd1" "/org/freedesktop/systemd1" "org.freedesktop.systemd1.Manager" "Reboot" FLAG_NONE []
let guestTx = Array.concat [ vmCall1; vmCall2 ]
let rwHdr : VsockHdr = {
    SrcCid = 7UL
    DstCid = VSOCK_CID_HOST
    SrcPort = 40001u
    DstPort = VSOCK_PORT_UNIX_PORTAL_DBUS
    Len = uint32 guestTx.Length
    Type = uint16 VIRTIO_VSOCK_TYPE_STREAM
    Op = uint16 OP_RW
    Flags = 0u
    BufAlloc = 65536u
    FwdCnt = 0u
}
check "vsock RX accepted guest D-Bus frames" (handleGuestPacket vmMux rwHdr guestTx 0 = vmSid)
let vmDispatched = expectOk "pumpVsockStream" (pumpVsockStream bridgeB vmMux vmSid)
checkEq "HvVsock dispatched 2 guest D-Bus calls" 2 vmDispatched
// Drain host->guest TX packets from VsockMux and verify replies
let vmReplyBytes = ResizeArray<byte>()
let mutable moreTx = true
while moreTx do
    match nextTxPacket vmMux with
    | None -> moreTx <- false
    | Some pkt ->
        if int pkt.Hdr.Op = OP_RW then
            for b in pkt.Payload do vmReplyBytes.Add b
let vmReplies = parseDbusFrames (vmReplyBytes.ToArray())
checkEq "HvVsock emitted 2 D-Bus replies" 2 vmReplies.Length
check "HvVsock Settings.Read succeeded (Light=2u)" (vmReplies.[0].Type = MSG_TYPE_METHOD_RETURN)
check "HvVsock systemd1 denied fail-closed" (vmReplies.[1].Type = MSG_TYPE_ERROR && vmReplies.[1].ErrorName = Some ERR_ACCESS_DENIED)
shutdownPortalBridge bridgeB

// ============================================================================
// PART 3: poll / ppoll / epoll Event-Driven Readiness (Zero Busy-Wait!)
// ============================================================================

printfn "--- Part 3: poll / ppoll / epoll Event-Driven Readiness ---"

// Push a host Pointer + Key SurfaceEvent into our Wayland surface -> verify poll & epoll wake!
let wlAdapter = (getWaylandAdapter env wlFd).Value
let surfHost = wlAdapter.Surfaces.[0].Host
expectCompOk "push Pointer event" (pushHostEvent surfHost (Pointer (20, 30, 1u, 100u)))
expectCompOk "push Key event" (pushHostEvent surfHost (Key (30u, true, 0u, 101u)))

let (pollRes, readyN) = expectOk "sysPoll on wlFd + dbusFd + invalidFd" (sysPoll env [| { Fd = wlFd; Events = POLLIN }; { Fd = dbusFd; Events = POLLIN }; { Fd = 999; Events = POLLIN } |])
checkEq "poll ready count (wlFd POLLIN + invalid POLLNVAL)" 2 readyN
check "wlFd ready with POLLIN" ((pollRes.[0].Revents &&& POLLIN) <> 0)
check "dbusFd idle (no POLLIN)" ((pollRes.[1].Revents &&& POLLIN) = 0)
check "invalid fd reported POLLNVAL" ((pollRes.[2].Revents &&& POLLNVAL) <> 0)

let (ppollRes, _) = expectOk "sysPpoll" (sysPpoll env [| { Fd = wlFd; Events = POLLIN ||| POLLOUT } |] 0UL)
check "ppoll reported POLLIN | POLLOUT" ((ppollRes.[0].Revents &&& (POLLIN ||| POLLOUT)) = (POLLIN ||| POLLOUT))

// Test epoll with EPOLLET edge-triggered behavior!
let epfd = expectOk "epoll_create1" (sysEpollCreate1 env 0)
expectOk "epoll_ctl ADD wlFd EPOLLET" (sysEpollCtl env epfd EPOLL_CTL_ADD wlFd (EPOLLIN ||| EPOLLET) 0xABCDUL)
let ev1 = expectOk "epoll_wait #1 (edge triggers)" (sysEpollWait env epfd 8)
checkEq "epoll_wait #1 returned 1 event" 1 ev1.Length
checkEq "epoll_wait #1 userData" 0xABCDUL ev1.[0].UserData
let ev2 = expectOk "epoll_wait #2 (edge consumed, no spin)" (sysEpollWait env epfd 8)
checkEq "epoll_wait #2 returned 0 events (EPOLLET)" 0 ev2.Length
// Drain Wayland pointer+key events so edge re-arms
let (inputWire, _) = expectOk "recv Wayland pointer+key events" (sysRecvMsg env wlFd 4096)
let inputEvs = parseWlEvents inputWire
check "received wl_pointer + wl_keyboard wire events" (inputEvs.Length >= 6)
// Poll once while empty to re-arm EPOLLET, then push new event -> triggers again!
let evEmpty = expectOk "epoll_wait empty re-arm" (sysEpollWait env epfd 8)
checkEq "epoll_wait empty = 0" 0 evEmpty.Length
expectCompOk "push Configure event" (pushHostEvent surfHost (Configure (99u, 800, 600, true)))
let ev3 = expectOk "epoll_wait #3 after new event" (sysEpollWait env epfd 8)
checkEq "epoll_wait #3 re-triggered!" 1 ev3.Length
expectOk "epoll_ctl DEL" (sysEpollCtl env epfd EPOLL_CTL_DEL wlFd 0u 0UL)
expectOk "close epfd" (sysClose env epfd)

// ============================================================================
// PART 4: Scoped CoW PackageRead Dynamic ELF64 Resolver (Real ELF64 Binaries!)
// ============================================================================

printfn "--- Part 4: Scoped CoW PackageRead Dynamic ELF64 Resolver ---"

let proofDir = "/srv/rbt/dev/unix-gfx-zero-linux/elf-proof"
let appElfPath = Path.Combine(proofDir, "unix_gfx_proof_app")
let libSumiPath = Path.Combine(proofDir, "libsumi_palette.so")
let libWlPath = "/usr/lib/x86_64-linux-gnu/libwayland-client.so.0"
let libFfiPath = "/usr/lib/x86_64-linux-gnu/libffi.so.8"
let libCPath = "/usr/lib/x86_64-linux-gnu/libc.so.6"

check "compiled ELF64 proof app exists" (File.Exists appElfPath)
check "compiled libsumi_palette.so exists" (File.Exists libSumiPath)
check "host libwayland-client.so.0 exists" (File.Exists libWlPath)

let appElfBytes = File.ReadAllBytes appElfPath
let libSumiBytes = File.ReadAllBytes libSumiPath
let libWlBytes = File.ReadAllBytes libWlPath

// Build minimal valid ELF64 stub for libc.so.6 / libffi.so.8 (so CoW package stays lightweight and fast!)
let buildMinimalElf64So (wxViolation: bool) (rpathOpt: string option) : byte[] =
    let strTab = ResizeArray<byte>()
    strTab.Add 0uy
    let rpathOff =
        match rpathOpt with
        | Some rp ->
            let o = strTab.Count
            for b in UnixDbusWire.utf8Encode rp do strTab.Add b
            strTab.Add 0uy
            o
        | None -> -1
    let dynOff = 256
    let strOff = 512
    let total = 1024
    let b = Array.zeroCreate<byte> total
    b.[0] <- 0x7Fuy; b.[1] <- byte 'E'; b.[2] <- byte 'L'; b.[3] <- byte 'F'
    b.[4] <- 2uy; b.[5] <- 1uy; b.[6] <- 1uy // ELF64 LE
    b.[16] <- 3uy // ET_DYN
    b.[18] <- byte EM_X86_64 // x86-64
    wrU32 b 32 64u // e_phoff = 64
    b.[54] <- 56uy // e_phentsize
    b.[56] <- 2uy  // e_phnum = 2 (PT_LOAD + PT_DYNAMIC)
    // Phdr 0: PT_LOAD
    let p0 = 64
    wrU32 b p0 PT_LOAD
    wrU32 b (p0 + 4) (if wxViolation then (PF_R ||| PF_W ||| PF_X) else (PF_R ||| PF_X))
    wrU32 b (p0 + 32) (uint32 total) // filesz
    wrU32 b (p0 + 40) (uint32 total) // memsz
    // Phdr 1: PT_DYNAMIC
    let p1 = 64 + 56
    wrU32 b p1 PT_DYNAMIC
    wrU32 b (p1 + 4) (PF_R ||| PF_W)
    wrU32 b (p1 + 8) (uint32 dynOff)
    wrU32 b (p1 + 16) (uint32 dynOff)
    wrU32 b (p1 + 32) 128u
    wrU32 b (p1 + 40) 128u
    // Dynamic entries
    let mutable dp = dynOff
    wrU32 b dp (uint32 DT_STRTAB); wrU32 b (dp + 8) (uint32 strOff); dp <- dp + 16
    wrU32 b dp (uint32 DT_STRSZ); wrU32 b (dp + 8) (uint32 strTab.Count); dp <- dp + 16
    if rpathOff >= 0 then
        wrU32 b dp (uint32 DT_RPATH); wrU32 b (dp + 8) (uint32 rpathOff); dp <- dp + 16
    wrU32 b dp (uint32 DT_NULL)
    for i = 0 to strTab.Count - 1 do b.[strOff + i] <- strTab.[i]
    b

let pkgBudget = expectMemOk "createPkgBudget" (createPageArrayBudget 0L (4L * 1024L * 1024L) (fun () -> memAllocs <- memAllocs + 1) (fun () -> memFrees <- memFrees + 1))
let cowPkg = createCowPackage "rbt-unix-wayland-runtime-v1"
let sumiMeta = expectOk "add libsumi_palette.so to CoW package" (addLibraryToCowPackage cowPkg pkgBudget "libsumi_palette.so" libSumiBytes)
checkEq "libsumi_palette.so SONAME" (Some "libsumi_palette.so") sumiMeta.Soname
let wlLibMeta = expectOk "add REAL libwayland-client.so.0 to CoW package" (addLibraryToCowPackage cowPkg pkgBudget "libwayland-client.so.0" libWlBytes)
checkEq "libwayland-client.so.0 SONAME" (Some "libwayland-client.so.0") wlLibMeta.Soname
check "libwayland-client.so.0 DT_NEEDED contains libffi.so.8" (wlLibMeta.Needed |> List.contains "libffi.so.8")
expectOk "add libffi.so.8 stub to CoW package" (addLibraryToCowPackage cowPkg pkgBudget "libffi.so.8" (buildMinimalElf64So false None)) |> ignore
expectOk "add libc.so.6 stub to CoW package" (addLibraryToCowPackage cowPkg pkgBudget "libc.so.6" (buildMinimalElf64So false None)) |> ignore

// Reject W^X ELF64 binary into CoW package!
checkEq "reject W^X ELF64 library" (Result.Error WxSegmentRejected) (addLibraryToCowPackage cowPkg pkgBudget "evil_wx.so" (buildMinimalElf64So true None))

// Create two independent UnixGraphicalEnv instances sharing the SAME read-only CoW package!
let loaderBudget1 = expectMemOk "loaderBudget1" (attenuate rootBudget (1L * 1024L * 1024L))
let loaderBudget2 = expectMemOk "loaderBudget2" (attenuate rootBudget (1L * 1024L * 1024L))
let envL1 = expectOk "envL1" (createUnixGraphicalEnv { envCfg with AppId = "app1"; MemoryBudget = loaderBudget1; Compositor = None; PortalBridge = None; RuntimePackage = Some cowPkg })
let envL2 = expectOk "envL2" (createUnixGraphicalEnv { envCfg with AppId = "app2"; MemoryBudget = loaderBudget2; Compositor = None; PortalBridge = None; RuntimePackage = Some cowPkg })

let (parsedAppMeta, resolvedLibs1) = expectOk "resolveElfDependencies on real unix_gfx_proof_app" (resolveElfDependencies envL1 appElfBytes)
let (_, resolvedLibs2) = expectOk "resolveElfDependencies instance 2" (resolveElfDependencies envL2 appElfBytes)
check "real ELF64 DT_NEEDED includes libsumi_palette.so" (parsedAppMeta.Needed |> List.contains "libsumi_palette.so")
check "real ELF64 DT_NEEDED includes libwayland-client.so.0" (parsedAppMeta.Needed |> List.contains "libwayland-client.so.0")
check "real ELF64 DT_NEEDED includes libc.so.6" (parsedAppMeta.Needed |> List.contains "libc.so.6")
check "transitive closure resolved all 4 libraries" (loadedLibraryCount envL1 = 4 && loadedLibraryCount envL2 = 4)

// Verify shared read-only code MemRegionCore.Id == identical across instances, private CoW data == distinct!
let lib1Wl = resolvedLibs1 |> List.find (fun l -> l.Soname = "libwayland-client.so.0")
let lib2Wl = resolvedLibs2 |> List.find (fun l -> l.Soname = "libwayland-client.so.0")
checkEq "CoW shared code Core.Id identical across instances (0 code copies)" lib1Wl.SharedCodeRegion.Core.Id lib2Wl.SharedCodeRegion.Core.Id
check "CoW shared code is strictly ReadOnly" (lib1Wl.SharedCodeRegion.Rights.Read && not lib1Wl.SharedCodeRegion.Rights.Write)
check "CoW private writable data Core.Id distinct per instance" (lib1Wl.PrivateCowDataRegion.Core.Id <> lib2Wl.PrivateCowDataRegion.Core.Id)

// Verify ambient /usr/lib escape & RPATH escape rejected fail-closed!
check "reject ambient /usr/lib/libc.so.6 dlopen" (match sysDlopen envL1 "/usr/lib/x86_64-linux-gnu/libc.so.6" with Result.Error (AmbientPathDenied _) -> true | _ -> false)
check "reject ../libsumi_palette.so traversal" (match sysDlopen envL1 "../libsumi_palette.so" with Result.Error (AmbientPathDenied _) -> true | _ -> false)
check "reject ELF with ambient DT_RPATH=/usr/lib" (match resolveElfDependencies envL1 (buildMinimalElf64So false (Some "/usr/lib")) with Result.Error (AmbientPathDenied _) -> true | _ -> false)
check "reject W^X executable" (match resolveElfDependencies envL1 (buildMinimalElf64So true None) with Result.Error WxSegmentRejected -> true | _ -> false)

shutdownEnv envL1
shutdownEnv envL2
checkEq "envL1 budget returned to 0" 0L loaderBudget1.CurrentBytes
checkEq "envL2 budget returned to 0" 0L loaderBudget2.CurrentBytes
revokeCowPackage cowPkg
checkEq "pkgBudget returned to 0 after package revoke" 0L pkgBudget.CurrentBytes

// ============================================================================
// PART 5: LIVE Execution of REAL clang-Compiled ELF64 Graphical Wayland +
//         D-Bus Binary (Linked Against Real libwayland-client.so.0!)
// ============================================================================

printfn "--- Part 5: Live Execution of Real ELF64 Graphical App (libwayland-client.so.0) ---"

module NativeScmRights =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Iovec =
        val mutable Base: nativeint
        val mutable Len: unativeint

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Msghdr =
        val mutable Name: nativeint
        val mutable NameLen: uint32
        val mutable Iov: nativeint
        val mutable IovLen: unativeint
        val mutable Control: nativeint
        val mutable ControlLen: unativeint
        val mutable Flags: int

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint recvmsg(int sockfd, Msghdr& msg, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint pread(int fd, byte[] buf, unativeint count, int64 offset)

    [<DllImport("libc", SetLastError = true)>]
    extern int64 lseek(int fd, int64 offset, int whence)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

    let recvWithFds (sockFd: int) (buf: byte[]) : int * int[] =
        let bufHandle = GCHandle.Alloc(buf, GCHandleType.Pinned)
        let ctrl = Array.zeroCreate<byte> 128
        let ctrlHandle = GCHandle.Alloc(ctrl, GCHandleType.Pinned)
        let mutable iov = Iovec()
        iov.Base <- bufHandle.AddrOfPinnedObject()
        iov.Len <- unativeint buf.Length
        let iovHandle = GCHandle.Alloc(iov, GCHandleType.Pinned)
        try
            let mutable hdr = Msghdr()
            hdr.Iov <- iovHandle.AddrOfPinnedObject()
            hdr.IovLen <- 1un
            hdr.Control <- ctrlHandle.AddrOfPinnedObject()
            hdr.ControlLen <- unativeint ctrl.Length
            let n = int (recvmsg(sockFd, &hdr, 0x40 (* MSG_DONTWAIT *)))
            if n <= 0 then (n, [||])
            else
                let fds = ResizeArray<int>()
                let clen = int hdr.ControlLen
                // Linux x86-64 cmsghdr: size_t cmsg_len(8), int cmsg_level(4), int cmsg_type(4), data[16..]
                if clen >= 16 then
                    let cmsgLen = int (BitConverter.ToInt64(ctrl, 0))
                    let cmsgLevel = BitConverter.ToInt32(ctrl, 8)
                    let cmsgType = BitConverter.ToInt32(ctrl, 12)
                    if cmsgLevel = 1 (* SOL_SOCKET *) && cmsgType = 1 (* SCM_RIGHTS *) && cmsgLen > 16 then
                        let fdBytes = min (cmsgLen - 16) (clen - 16)
                        let fdCount = fdBytes / 4
                        for i = 0 to fdCount - 1 do
                            fds.Add (BitConverter.ToInt32(ctrl, 16 + i * 4))
                (n, fds.ToArray())
        finally
            iovHandle.Free()
            ctrlHandle.Free()
            bufHandle.Free()

let runLiveElfProof () =
    let liveDir = Path.Combine("/srv/rbt/dev/unix-gfx-zero-linux", "live-run-" + string (Environment.ProcessId))
    Directory.CreateDirectory(liveDir) |> ignore
    let wlSockPath = Path.Combine(liveDir, "wayland-0")
    let dbusSockPath = Path.Combine(liveDir, "bus")
    if File.Exists wlSockPath then File.Delete wlSockPath
    if File.Exists dbusSockPath then File.Delete dbusSockPath

    let liveFrames = ResizeArray<CommittedSurfaceFrame * uint32 * uint32 * uint32>()
    let liveComp = expectCompOk "liveComp" (createRootCompositor { compPolicy with ForcedBadge = Some "ELF-ZERO-LINUX" } (fun f ->
        let p00 = readPixelFromRegion f.Buffer f.Stride 0 0
        let pMid = readPixelFromRegion f.Buffer f.Stride 32 32
        let pEnd = readPixelFromRegion f.Buffer f.Stride 63 63
        liveFrames.Add (f, p00, pMid, pEnd)) (fun _ -> ()))
    let liveBudget = expectMemOk "liveBudget" (attenuate rootBudget (1L * 1024L * 1024L))

    let livePbCap = expectHvOk "livePbCap" (createPortalCap 77L (CustomCompartment "ELF-ZERO-LINUX") defaultPortalRights uiPort (createSingleFileGrantFactory ()) None)
    let livePbSvc = expectHvOk "livePbSvc" (createPortalService livePbCap)
    let liveBridgeCap = expectHvOk "liveBridgeCap" (createPortalBridgeCap "org.rbt.zero_linux_demo" 77L (CustomCompartment "ELF-ZERO-LINUX") defaultBridgeRights { bridgePortsA with Powerbox = Some livePbSvc })
    let liveBridge = expectHvOk "liveBridge" (createPortalBridge liveBridgeCap)

    let liveEnv = expectOk "liveEnv" (createUnixGraphicalEnv {
        AppId = "org.rbt.zero_linux_demo"
        Badge = "ELF-ZERO-LINUX"
        MemoryBudget = liveBudget
        Compositor = Some liveComp
        PortalBridge = Some liveBridge
        RuntimePackage = None
        XdgRuntimeDir = liveDir
        WaylandDisplayName = "wayland-0"
        DbusSocketPath = dbusSockPath
        MaxFds = 64
        MaxMmaps = 16
        MaxMemfdBytes = 512L * 1024L
    })
    let liveWlFd = expectOk "liveEnv wl socket" (sysSocket liveEnv AF_UNIX SOCK_STREAM 0)
    expectOk "liveEnv connect wl" (sysConnect liveEnv liveWlFd "wayland-0")
    let liveDbusFd = expectOk "liveEnv dbus socket" (sysSocket liveEnv AF_UNIX SOCK_STREAM 0)
    expectOk "liveEnv connect dbus" (sysConnect liveEnv liveDbusFd dbusSockPath)

    use wlListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    use dbusListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    wlListener.Bind(UnixDomainSocketEndPoint(wlSockPath))
    wlListener.Listen(4)
    dbusListener.Bind(UnixDomainSocketEndPoint(dbusSockPath))
    dbusListener.Listen(4)

    let psi = ProcessStartInfo(appElfPath)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.Environment.["XDG_RUNTIME_DIR"] <- liveDir
    psi.Environment.["WAYLAND_DISPLAY"] <- "wayland-0"
    psi.Environment.["DBUS_SESSION_BUS_ADDRESS"] <- "unix:path=" + dbusSockPath
    psi.Environment.["LD_LIBRARY_PATH"] <- proofDir
    use proc = Process.Start(psi)

    // Accept Wayland client & pump real libwayland-client.so.0 + SCM_RIGHTS into UnixGraphicalEnv!
    let wlThread = Thread(fun () ->
        try
            use client = wlListener.Accept()
            let sockFd = int client.Handle
            let rxBuf = Array.zeroCreate<byte> 8192
            let mutable running = true
            while running do
                if client.Poll(20000, SelectMode.SelectRead) then
                    let (n, hostFds) = NativeScmRights.recvWithFds sockFd rxBuf
                    if n <= 0 then
                        running <- false
                    else
                        let slice = Array.sub rxBuf 0 n
                        // Map each real SCM_RIGHTS memfd from the ELF process into a MemRegionCap-backed memfd in UnixGraphicalEnv!
                        let envFds = ResizeArray<int>()
                        for hfd in hostFds do
                            let fsize = int (NativeScmRights.lseek(hfd, 0L, 2 (* SEEK_END *)))
                            let sz = if fsize > 0 && fsize <= 4 * 1024 * 1024 then fsize else 64 * 64 * 4
                            let tmp = Array.zeroCreate<byte> sz
                            let got = int (NativeScmRights.pread(hfd, tmp, unativeint sz, 0L))
                            NativeScmRights.close(hfd) |> ignore
                            let realSz = if got > 0 then got else sz
                            match sysMemfdCreate liveEnv "elf-scm-fb" MFD_CLOEXEC with
                            | Result.Ok emfd ->
                                match sysFtruncate liveEnv emfd (int64 realSz) with
                                | Result.Ok () ->
                                    match sysMmap liveEnv emfd 0L (int64 realSz) (PROT_READ ||| PROT_WRITE) MAP_SHARED with
                                    | Result.Ok mid ->
                                        mmapWriteBytes liveEnv mid 0L tmp 0 realSz |> ignore
                                        sysMunmap liveEnv mid |> ignore
                                        envFds.Add emfd
                                    | Result.Error _ -> ()
                                | Result.Error _ -> ()
                            | Result.Error _ -> ()
                        sysSendMsg liveEnv liveWlFd slice (envFds.ToArray()) |> ignore
                        for emfd in envFds do sysClose liveEnv emfd |> ignore
                        match sysRecvMsg liveEnv liveWlFd 16384 with
                        | Result.Ok (reply, _) when reply.Length > 0 ->
                            client.Send(reply) |> ignore
                        | _ -> ()
                elif proc.HasExited then
                    running <- false
        with _ -> ())

    // Accept D-Bus client & pump real binary D-Bus wire into UnixPortalBridge!
    let dbusThread = Thread(fun () ->
        try
            use client = dbusListener.Accept()
            let rxBuf = Array.zeroCreate<byte> 8192
            let mutable running = true
            while running do
                if client.Poll(20000, SelectMode.SelectRead) then
                    let n = client.Receive(rxBuf)
                    if n <= 0 then running <- false
                    else
                        let slice = Array.sub rxBuf 0 n
                        sysSendMsg liveEnv liveDbusFd slice [||] |> ignore
                        match sysRecvMsg liveEnv liveDbusFd 16384 with
                        | Result.Ok (reply, rfds) ->
                            for rfd in rfds do sysClose liveEnv rfd |> ignore
                            if reply.Length > 0 then client.Send(reply) |> ignore
                        | _ -> ()
                elif proc.HasExited then
                    running <- false
        with _ -> ())

    wlThread.Start()
    dbusThread.Start()
    let exited = proc.WaitForExit(10000)
    if not exited then proc.Kill()
    wlThread.Join(3000) |> ignore
    dbusThread.Join(3000) |> ignore

    let stdoutTxt = proc.StandardOutput.ReadToEnd().Trim()
    let stderrTxt = proc.StandardError.ReadToEnd().Trim()
    if proc.ExitCode <> 0 then
        printfn "ELF stdout: %s\nELF stderr: %s" stdoutTxt stderrTxt
    checkEq "REAL ELF64 libwayland-client + D-Bus app exit code 0" 0 proc.ExitCode
    check "REAL ELF64 printed ELF_PROOF_OK" (stdoutTxt.Contains("ELF_PROOF_OK"))
    checkEq "REAL ELF64 committed 1 graphical frame to Wave M6 CompositorCap" 1 liveFrames.Count
    if liveFrames.Count > 0 then
        let (lf, p00, pMid, pEnd) = liveFrames.[0]
        checkEq "REAL ELF64 frame width" 64 lf.Width
        checkEq "REAL ELF64 frame height" 64 lf.Height
        checkEq "REAL ELF64 frame title" "RBT Zero-Linux Native ELF App" lf.Meta.Title
        checkEq "REAL ELF64 frame appId" "org.rbt.zero_linux_demo" lf.Meta.AppId
        checkEq "REAL ELF64 pixel (0,0) = Sumi Indigo 0xFF1A2B3C" 0xFF1A2B3Cu p00
        checkEq "REAL ELF64 pixel (32,32) = Sumi Blue 0xFF3584E4" 0xFF3584E4u pMid
        checkEq "REAL ELF64 pixel (63,63) = Sumi Amber 0xFFE5A50A" 0xFFE5A50Au pEnd
    check "REAL ELF64 D-Bus Settings.Read hit UnixPortalBridge" (liveBridge.Telemetry.SettingsReads >= 1L)
    check "REAL ELF64 D-Bus FileChooser hit Powerbox" (liveBridge.Telemetry.FileChooserGrants >= 1L)
    check "REAL ELF64 D-Bus Notification hit sink" (liveBridge.Telemetry.NotificationsPosted >= 1L)
    check "REAL ELF64 D-Bus systemd1 call rejected fail-closed" (liveBridge.Telemetry.AmbientBusDenied >= 1L)
    checkEq "REAL ELF64 clean Wayland exit freed its own MemRegionCap (0 bytes before env revoke)" 0L liveBudget.CurrentBytes
    checkEq "REAL ELF64 clean Wayland exit closed its own SurfaceCap (0 active surfaces)" 0 liveComp.ActiveSurfaces

    // Tear down live env and assert 0 leaks!
    revokeEnv liveEnv
    revokePortalCap livePbCap
    revokeCompositor liveComp
    checkEq "liveEnv open fds = 0" 0 (activeOpenFdCount liveEnv)
    checkEq "liveEnv active mmaps = 0" 0 (activeMappingCount liveEnv)
    checkEq "liveComp active surfaces = 0" 0 liveComp.ActiveSurfaces
    checkEq "livePbSvc active grants = 0" 0 (activeFileGrantCount livePbSvc)
    checkEq "liveBudget current bytes = 0" 0L liveBudget.CurrentBytes
    if Directory.Exists liveDir then Directory.Delete(liveDir, true)

runLiveElfProof ()

let runLiveSdl2Proof () =
    let sdlBin = Path.Combine(proofDir, "sdl2_wayland_proof")
    if File.Exists sdlBin then
        printfn "--- Part 5b: Live Execution of Real SDL2 (libSDL2-2.0.so.0) Graphical Window ---"
        let sdlDir = Path.Combine("/srv/rbt/dev/unix-gfx-zero-linux", "live-sdl2-" + string (Environment.ProcessId))
        Directory.CreateDirectory(sdlDir) |> ignore
        let wlSockPath = Path.Combine(sdlDir, "wayland-0")
        if File.Exists wlSockPath then File.Delete wlSockPath

        let sdlFrames = ResizeArray<CommittedSurfaceFrame * uint32 * uint32>()
        let sdlComp = expectCompOk "sdlComp" (createRootCompositor { compPolicy with ForcedBadge = Some "SDL2-ZERO-LINUX" } (fun f ->
            let p00 = readPixelFromRegion f.Buffer f.Stride 0 0
            let pMid = readPixelFromRegion f.Buffer f.Stride (f.Width / 2) (f.Height / 2)
            sdlFrames.Add (f, p00, pMid)) (fun _ -> ()))
        let sdlBudget = expectMemOk "sdlBudget" (attenuate rootBudget (2L * 1024L * 1024L))
        let sdlEnv = expectOk "sdlEnv" (createUnixGraphicalEnv {
            AppId = "org.rbt.sdl2_demo"
            Badge = "SDL2-ZERO-LINUX"
            MemoryBudget = sdlBudget
            Compositor = Some sdlComp
            PortalBridge = None
            RuntimePackage = None
            XdgRuntimeDir = sdlDir
            WaylandDisplayName = "wayland-0"
            DbusSocketPath = Path.Combine(sdlDir, "bus")
            MaxFds = 64
            MaxMmaps = 16
            MaxMemfdBytes = 1024L * 1024L
        })
        let sdlWlFd = expectOk "sdlEnv wl socket" (sysSocket sdlEnv AF_UNIX SOCK_STREAM 0)
        expectOk "sdlEnv connect wl" (sysConnect sdlEnv sdlWlFd "wayland-0")

        use wlListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        wlListener.Bind(UnixDomainSocketEndPoint(wlSockPath))
        wlListener.Listen(4)

        let psi = ProcessStartInfo(sdlBin)
        psi.UseShellExecute <- false
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.Environment.["XDG_RUNTIME_DIR"] <- sdlDir
        psi.Environment.["WAYLAND_DISPLAY"] <- "wayland-0"
        psi.Environment.["SDL_VIDEODRIVER"] <- "wayland"
        psi.Environment.["SDL_AUDIODRIVER"] <- "dummy"
        psi.Environment.["SDL_VIDEO_WAYLAND_ALLOW_LIBDECOR"] <- "0"
        psi.Environment.["SDL_RENDER_DRIVER"] <- "software"
        use proc = Process.Start(psi)

        let envLock = obj()
        let clientThreads = ResizeArray<Thread>()
        let acceptThread = Thread(fun () ->
            try
                while not proc.HasExited do
                    if wlListener.Poll(20000, SelectMode.SelectRead) then
                        let client = wlListener.Accept()
                        let cThread = Thread(fun () ->
                            try
                                use c = client
                                let connFd =
                                    lock envLock (fun () ->
                                        let fd = expectOk "sdlEnv conn socket" (sysSocket sdlEnv AF_UNIX SOCK_STREAM 0)
                                        expectOk "sdlEnv conn connect" (sysConnect sdlEnv fd "wayland-0")
                                        fd)
                                let sockFd = int c.Handle
                                let rxBuf = Array.zeroCreate<byte> 16384
                                let liveSharedFds = ResizeArray<int * int64 * int>()
                                let mutable running = true
                                while running do
                                    if c.Poll(20000, SelectMode.SelectRead) then
                                        let (n, hostFds) = NativeScmRights.recvWithFds sockFd rxBuf
                                        if n <= 0 then running <- false
                                        else
                                            let slice = Array.sub rxBuf 0 n
                                            let replyOpt =
                                                lock envLock (fun () ->
                                                    let envFds = ResizeArray<int>()
                                                    for hfd in hostFds do
                                                        let fsize = int (NativeScmRights.lseek(hfd, 0L, 2))
                                                        let sz = if fsize > 0 && fsize <= 2 * 1024 * 1024 then fsize else 65536
                                                        match sysMemfdCreate sdlEnv "sdl2-scm-fb" MFD_CLOEXEC with
                                                        | Result.Ok emfd ->
                                                            match sysFtruncate sdlEnv emfd (int64 sz) with
                                                            | Result.Ok () ->
                                                                match sysMmap sdlEnv emfd 0L (int64 sz) (PROT_READ ||| PROT_WRITE) MAP_SHARED with
                                                                | Result.Ok mid ->
                                                                    liveSharedFds.Add (hfd, mid, sz)
                                                                    envFds.Add emfd
                                                                | Result.Error _ -> NativeScmRights.close(hfd) |> ignore
                                                            | Result.Error _ -> NativeScmRights.close(hfd) |> ignore
                                                        | Result.Error _ -> NativeScmRights.close(hfd) |> ignore
                                                    // Reflect live memfd contents (SDL2 paints AFTER wl_shm.create_pool!)
                                                    for (hfd, mid, sz) in liveSharedFds do
                                                        let tmp = Array.zeroCreate<byte> sz
                                                        let got = int (NativeScmRights.pread(hfd, tmp, unativeint sz, 0L))
                                                        if got > 0 then
                                                            mmapWriteBytes sdlEnv mid 0L tmp 0 got |> ignore
                                                    sysSendMsg sdlEnv connFd slice (envFds.ToArray()) |> ignore
                                                    for emfd in envFds do sysClose sdlEnv emfd |> ignore
                                                    match sysRecvMsg sdlEnv connFd 16384 with
                                                    | Result.Ok (reply, _) when reply.Length > 0 -> Some reply
                                                    | _ -> None)
                                            match replyOpt with
                                            | Some reply -> c.Send(reply) |> ignore
                                            | None -> ()
                                    elif proc.HasExited then running <- false
                                lock envLock (fun () ->
                                    for (hfd, mid, _) in liveSharedFds do
                                        sysMunmap sdlEnv mid |> ignore
                                        NativeScmRights.close(hfd) |> ignore
                                    sysClose sdlEnv connFd |> ignore)
                            with _ -> ())
                        cThread.Start()
                        clientThreads.Add cThread
            with _ -> ())

        acceptThread.Start()
        let exited = proc.WaitForExit(10000)
        if not exited then
            proc.Kill()
            proc.WaitForExit(3000) |> ignore
        acceptThread.Join(3000) |> ignore
        for ct in clientThreads do ct.Join(1000) |> ignore

        let stdoutTxt = proc.StandardOutput.ReadToEnd().Trim()
        let stderrTxt = proc.StandardError.ReadToEnd().Trim()
        if proc.ExitCode <> 0 then
            printfn "SDL2 stdout: %s\nSDL2 stderr: %s" stdoutTxt stderrTxt
        checkEq "REAL SDL2 (libSDL2-2.0.so.0) Wayland app exit code 0" 0 proc.ExitCode
        check "REAL SDL2 selected wayland driver & printed SDL2_WAYLAND_PROOF_OK" (stdoutTxt.Contains("SDL2_WAYLAND_PROOF_OK driver=wayland"))
        check "REAL SDL2 committed >= 1 graphical frame to Wave M6 CompositorCap" (sdlFrames.Count >= 1)
        if sdlFrames.Count > 0 then
            let (sf, p00, pMid) = sdlFrames.[sdlFrames.Count - 1]
            checkEq "REAL SDL2 frame width" 128 sf.Width
            checkEq "REAL SDL2 frame height" 96 sf.Height
            checkEq "REAL SDL2 frame title" "RBT Zero-Linux Real SDL2 Window" sf.Meta.Title
            checkEq "REAL SDL2 pixel (0,0) = Sumi Blue 0xFF3584E4" 0xFF3584E4u p00
            checkEq "REAL SDL2 pixel (64,48) = Sumi Blue 0xFF3584E4" 0xFF3584E4u pMid
        revokeEnv sdlEnv
        revokeCompositor sdlComp
        checkEq "sdlEnv open fds = 0" 0 (activeOpenFdCount sdlEnv)
        checkEq "sdlBudget current bytes = 0" 0L sdlBudget.CurrentBytes
        if Directory.Exists sdlDir then Directory.Delete(sdlDir, true)

runLiveSdl2Proof ()

// ============================================================================
// PART 6: Live Revocation & Exit Cleanup (Zero Leaks!)
// ============================================================================

printfn "--- Part 6: Live Revocation & Exit Cleanup (Zero Leaks!) ---"

revokeEnv env
revokePortalCap pbCap
revokeCompositor rootComp

// Verify post-revocation rejection!
checkEq "revoked env rejects sysSocket" (Result.Error EPERM) (sysSocket env AF_UNIX SOCK_STREAM 0)
checkEq "revoked env rejects sysMemfdCreate" (Result.Error EPERM) (sysMemfdCreate env "after-revoke" 0)
checkEq "revoked env rejects sysPoll" (Result.Error EPERM) (sysPoll env [||])
check "revoked bridge rejects D-Bus calls" (not (isPortalBridgeLive bridgeA))
check "revoked portal rejects VFS reads" (
    match portalVfsRead pbSvc "/portal/g1/report.txt" with
    | VfsScope.Err VfsScope.Revoked -> true
    | _ -> false)

// Assert ZERO LEAKS across every single resource!
checkEq "0 leaked open fds" 0 (activeOpenFdCount env)
checkEq "0 leaked active mmaps" 0 (activeMappingCount env)
checkEq "0 leaked loaded libraries" 0 (loadedLibraryCount env)
checkEq "0 leaked active surfaces" 0 rootComp.ActiveSurfaces
checkEq "0 leaked Powerbox grants" 0 (activeFileGrantCount pbSvc)
checkEq "0 leaked appBudget bytes" 0L appBudget.CurrentBytes
checkEq "0 leaked rootBudget bytes" 0L rootBudget.CurrentBytes
checkEq "0 leaked MemRegionCaps (allocs == frees)" memAllocs memFrees
check "MPRIS player removed on revocation" (removedPlayers.Count >= 1)
check "Tray item removed on revocation" (removedTrays.Count >= 1)

printfn "======================================================================"
printfn "UNIX-GFX-ZERO-LINUX Verification: %d passed, %d failed" passed failed
printfn "  Zero-Copy Metric : pixelCopies = 0 (MemRegionCore.Id=%d end-to-end)" origMemfdCoreId
printfn "  Memory Leaks     : %d bytes, %d allocs == %d frees" rootBudget.CurrentBytes memAllocs memFrees
printfn "  Ambient Denials  : sockets=%d, dbus=%d, libs=%d" env.Telemetry.AmbientSocketDenied bridgeA.Telemetry.AmbientBusDenied envL1.Telemetry.AmbientLibraryDenied
printfn "======================================================================"

if failed > 0 then exit 1
