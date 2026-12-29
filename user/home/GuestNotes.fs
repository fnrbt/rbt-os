module GuestNotes

// Runs the signed generation's Notes bundle as a native app inside an RBT guest,
// and starts the generation's compositor.
//
// The package connection is only a source of bytes. What authorizes them is the
// launcher's commitment to one exact package ref. In a VM that is the boot page,
// with one generation number and one digest per package. In a managed desktop it
// is the ref that the launcher admitted from the signed generation. GenerationRead
// checks that the received bytes hash to the digest of the returned ref; nothing
// is loaded unless that ref is the committed one.
//
// An App belongs to the proc that opened it and never leaves its heap. That proc
// serves addRequests in its event loop. A Notes window receives only its own
// GpuPort and one ProfileStore/1 client for the Notes volume.

open Units
open Base
open Page
open Ipc
open Proc

[<Literal>]
let private NotesPackage = "pkg-notes"
[<Literal>]
let private CompositorPackage = "rbt-compositor"
[<Literal>]
let private DigestBytes = 32
/// The Notes volume is never reset here, so its store generation is constant.
[<Literal>]
let private StoreGeneration = 1

type App =
    private
        { Ref: Packages.PackageRef
          /// Private sealed copy of the authenticated bundle, relinked per start.
          Code: TrustedRbo
          Grant: BlockLease.SessionGrant
          Server: ProfileServices.Server
          Scratch: KPtr
          mutable Open: bool }

let private refuse (reason: string) : 'T option =
    putS "[GUEST-NOTES] FAIL "
    putS reason
    putS "\n"
    None

let private refusePackage (name: string) (reason: string) : 'T option =
    putS "[GUEST-NOTES] FAIL "
    putS name
    putS ": "
    putS reason
    putS "\n"
    None

// ---- authentication ---------------------------------------------------------

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

/// A boot page digest as lowercase hex. None if it is absent: not exactly 32
/// bytes, or all zero.
let private digestHex (digest: byte[]) : string option =
    if digest.Length <> DigestBytes then None
    else
        let chars = Array.zeroCreate<char> (DigestBytes * 2)
        let mutable any = 0
        for i = 0 to DigestBytes - 1 do
            let b = int digest.[i]
            any <- any ||| b
            chars.[i * 2] <- hexDigit (b >>> 4)
            chars.[i * 2 + 1] <- hexDigit (b &&& 0xF)
        if any = 0 then None else Some (System.String(chars))

/// The ref to which this VM's boot page commits.
let private committed (name: string) (digest: byte[]) : Packages.PackageRef option =
    let generation = RtBoot.bootNativeGeneration ()
    match digestHex digest with
    | Some hex when generation > 0L ->
        let package : Packages.PackageRef =
            { Name = name; Version = InstalledDeployment.digits generation; DigestHex = hex }
        Some package
    | _ -> refusePackage name "no commitment in the boot page"

/// Receive a package and accept only the exact ref the launcher committed to.
/// `receive` must be a GenerationRead receiver: it has already checked the
/// manifest, the image format, and that the returned private bytes hash to
/// ref.DigestHex. Comparing that digest therefore authenticates the bytes without
/// hashing them again.
let private receiveAuthentic
    (expected: Packages.PackageRef)
    (receive: Wire.Transport -> (Packages.PackageRef * byte[]) option)
    (packages: Wire.Transport)
    : (Packages.PackageRef * byte[]) option =
    match receive packages with
    | None -> refusePackage expected.Name "no valid bundle received"
    | Some (package, bytes) ->
        if package.Name = expected.Name
           && package.Version = expected.Version
           && package.DigestHex = expected.DigestHex then Some (package, bytes)
        else refusePackage expected.Name "bundle does not match the commitment"

// ---- storage ----------------------------------------------------------------

/// A writable session on pkg-notes/default. AppStorage creates the volume only if
/// the catalog has no such name; one of another size is refused, never resized.
let private openStore (catalog: BlockPool.Catalog) : BlockLease.SessionGrant option =
    match AppStorage.openAppVolume catalog (AppStorage.defaultName NotesPackage) with
    | BlockPool.Err _ -> refuse "Notes volume unavailable"
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err _ -> refuse "Notes volume session"
        | BlockLease.Ok grant ->
            match BlockLease.capacity grant with
            | BlockLease.Ok blocks when blocks = AppStorage.AppVolumeBlocks -> Some grant
            | _ -> refuse "Notes volume size"

// ---- profile lanes ----------------------------------------------------------

/// Forget lanes whose window has gone. Lanes only ever grow otherwise.
let private dropClosedLanes (server: ProfileServices.Server) : unit =
    let mutable i = server.Lanes.Count - 1
    while i >= 0 do
        if server.Lanes.[i].Closed then server.Lanes.RemoveAt i
        i <- i - 1

/// Undo every lane added since there were `count`.
let private dropLanesFrom (server: ProfileServices.Server) (count: int) : unit =
    while server.Lanes.Count > count do
        let last = server.Lanes.Count - 1
        ProfileServices.closeLane server.Lanes.[last]
        server.Lanes.RemoveAt last

// ---- API --------------------------------------------------------------------

/// Fetch, authenticate and start the compositor with exactly the ref `expected`,
/// which must come from the trusted launcher, never from `packages`. Blocks on
/// `packages`, which is borrowed and not used afterwards. There is no fallback
/// desktop. The instance belongs to the calling proc, which must close it with
/// CompositImage.close. None leaves nothing allocated.
let openDesktopAs (expected: Packages.PackageRef) (packages: Wire.Transport) : CompositImage.Instance option =
    match receiveAuthentic expected GenerationRead.receiveCompositor packages with
    | None -> None
    | Some (_, bytes) ->
        // start owns the loaded image and releases it on failure.
        match CompositImage.loadBytes bytes |> Option.bind CompositImage.start with
        | None -> refusePackage CompositorPackage "cannot start"
        | desktop -> desktop

/// openDesktopAs with the commitment in this VM's boot page.
let openDesktop (packages: Wire.Transport) : CompositImage.Instance option =
    match committed CompositorPackage (RtBoot.bootNativeCompositorDigest ()) with
    | None -> None
    | Some expected -> openDesktopAs expected packages

/// Open the Notes volume, then take the sealed bundle of `package` from `seal`.
let private openWith (package: Packages.PackageRef) (catalog: BlockPool.Catalog) (seal: unit -> TrustedRbo option) : App option =
    match openStore catalog with
    | None -> None
    | Some grant ->
        let scratch = pageAllocK ()
        if kIsNull scratch then refuse "no scratch page"
        else
            // Last, so that no later failure has a sealed handle to release.
            match seal () with
            | None ->
                pageFreeK scratch
                refuse "cannot seal Notes"
            | Some code ->
                Some { Ref = package
                       Code = code
                       Grant = grant
                       Server = ProfileServices.createServer (currentProcIdentity ())
                       Scratch = scratch
                       Open = true }

/// Fetch, authenticate and seal Notes, and open its volume. Blocks on `packages`,
/// which is borrowed and not used afterwards. None leaves nothing allocated,
/// except that a newly created volume stays in the catalog.
let openApp (gate: RboMinter) (catalog: BlockPool.Catalog) (packages: Wire.Transport) : App option =
    match committed NotesPackage (RtBoot.bootNativeNotesDigest ()) with
    | None -> None
    | Some expected ->
        match receiveAuthentic expected GenerationRead.receiveNotes packages with
        | None -> None
        | Some (package, bytes) -> openWith package catalog (fun () -> rboMintFromBytes gate bytes)

/// openApp for a proc without minting authority. `code` is the bundle `package`
/// which its launcher admitted and sealed, already taken by this proc. Consumes
/// that reference: the App holds it, or it is released on None.
let openSealed (package: Packages.PackageRef) (code: TrustedRbo) (catalog: BlockPool.Catalog) : App option =
    let app = openWith package catalog (fun () -> Some code)
    if app.IsNone then rboRelease code
    app

/// The authenticated version: the generation number in decimal.
let version (app: App) : string = app.Ref.Version

/// Start one Notes window. Always consumes `window`. Returns 0 on failure, with
/// the image and profile lane of the attempt released. Windows share the volume;
/// ProfileServices serializes their storage transactions. Rebuild the event list
/// afterwards: it must include the new window's lane.
let start (app: App) (window: GpuPort) (width: int) (height: int) : ProcIdentity =
    let fail (reason: string) : ProcIdentity =
        putS "[GUEST-NOTES] FAIL "
        putS reason
        putS "\n"
        gpuClosePort window
        0L<procidentity>
    if not app.Open then fail "closed"
    elif not (gpuPortAvailable window) then fail "no window"
    else
        dropClosedLanes app.Server
        match PkgAppHost.loadTrusted app.Code with
        | None -> fail "RBP1 link rejected"
        | Some image ->
            let lanes = app.Server.Lanes.Count
            let store = ProfileServices.mintClient app.Server NotesPackage StoreGeneration (Some app.Grant) None None
            if not (ProfileServices.clientAvailable store) then
                ProfileServices.closeClient store
                dropLanesFrom app.Server lanes
                PkgAppHost.release image
                fail "no profile lane"
            else
                // On failure this closes the window and client and releases the image.
                let id = PkgAppHost.start window width height image app.Ref store
                if id = 0L<procidentity> then dropLanesFrom app.Server lanes
                else
                    // The child was granted its own reference; this drops ours.
                    PkgAppHost.release image
                id

/// Add the storage requests of all windows to the owner's event loop. An event
/// yields 1 when the list must be rebuilt, else 0.
let addRequests (app: App) (events: ResizeArray<Event>) : unit =
    if app.Open then ProfileServices.addRequests app.Server app.Scratch events

/// Close the store server and release the sealed bundle and scratch page.
/// Idempotent. Running windows keep their own image but lose storage; the volume
/// and its contents stay.
let close (app: App) : unit =
    if app.Open then
        app.Open <- false
        ProfileServices.closeAll app.Server
        app.Server.Lanes.Clear ()
        rboRelease app.Code
        pageFreeK app.Scratch
