// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_file_wire.fsx
//
// Drives the NT file service as its consumers do: 4 KiB wire frames, over a volume
// on a device leased from a real BlockPool, by a launch from a real AppRunner
// registry. The same launch also leases the profile's system disk. A cold mount
// reopens the pool from its blocks with a new catalog and a new registry.
//
// Frames are encoded and decoded here from the documented offsets, not with the
// service's own codec.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs"
#load "NtProfile.fs" "NtFileNames.fs" "NtFileService.fs" "NtFileWire.fs" "NtFileVolume.fs"

open System
open System.Buffers.Binary
open System.Text

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let equalBytes name (expected: byte[]) (actual: byte[]) =
    equal (name + ", length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d: expected %d, got %d" name i expected.[i] actual.[i]
    | None -> ()

let accepted name (result: AppRunner.ArResult<'T>) : 'T =
    match result with
    | AppRunner.Ok value -> value
    | AppRunner.Err e -> failwithf "%s: unexpected error: %s" name e

let opened name (result: BlockPool.CatalogResult<'T>) : 'T =
    match result with
    | BlockPool.Ok value -> value
    | BlockPool.Err e -> failwithf "%s: unexpected error: %A" name e

let run name test =
    test ()
    printfn "%s PASS" name

/// Nonzero bytes with a period of 251, which no block or frame size shares.
let pattern (seed: int) (length: int) : byte[] =
    Array.init length (fun i -> byte (1 + (seed * 37 + i) % 251))

// ============================================================================
// Pool, registry and launches
// ============================================================================

let systemSectors = 17L
// Sector 16 is alone in the last block of the system disk.
let lastSector = systemSectors - 1L
let blockBytes = 4096
let fileBlocks = 128
// Room for both volumes and the pool's own metadata.
let poolBlocks = 160
let poolVolumes = 8

let app = "nt.files"
let profile = "default"
let requirement = "NtFileWireTest/1"

/// What the launcher offers its runner.
[<NoEquality; NoComparison>]
type Bindings =
    { SystemBinding: NtProfile.Binding
      FileBinding: NtProfile.Binding }

/// What the runner holds for one running instance.
[<NoEquality; NoComparison>]
type Session =
    { Request: AppRunner.LaunchRequest
      System: BlockClient.Device
      Files: BlockClient.Device
      Fresh: bool
      Detach: unit -> unit }

[<NoEquality; NoComparison>]
type World =
    { Catalog: BlockPool.Catalog
      Registry: AppRunner.Registry<Bindings, Session>
      Bindings: Bindings }

let volumeCount (catalog: BlockPool.Catalog) = (BlockPool.listEntries catalog).Length

/// Runs inside the runner's callback, where a failure must be a result.
let attachBoth (catalog: BlockPool.Catalog) (req: AppRunner.LaunchRequest) (bindings: Bindings) : AppRunner.ArResult<Session> =
    // First, while neither binding is leased, so only the kind can refuse. If a
    // wrong attach provisioned anything, the right one would not report it fresh.
    let before = volumeCount catalog
    if Option.isSome (NtProfile.attach bindings.FileBinding req) then
        AppRunner.Err "a file binding attached as the system disk"
    elif Option.isSome (NtProfile.attachFiles bindings.SystemBinding req) then
        AppRunner.Err "a system binding attached as the file volume"
    elif volumeCount catalog <> before then
        AppRunner.Err "a refused attach provisioned a volume"
    else
        match NtProfile.attach bindings.SystemBinding req with
        | None -> AppRunner.Err "system disk refused"
        | Some (system, detachSystem) ->
            match NtProfile.attachFiles bindings.FileBinding req with
            | None ->
                detachSystem ()
                AppRunner.Err "file volume refused"
            | Some (files, fresh, detachFiles) ->
                AppRunner.Ok
                    { Request = req
                      System = system
                      Files = files
                      Fresh = fresh
                      Detach = fun () ->
                          detachFiles ()
                          detachSystem () }

let world (catalog: BlockPool.Catalog) : World =
    let reg : AppRunner.Registry<Bindings, Session> = AppRunner.createRegistry ()
    let runner : AppRunner.Runner<Bindings, Session> =
        AppRunner.createRunner requirement (fun manifest -> AppRunner.Ok manifest) (attachBoth catalog)
    let manifest : AppRunner.AppManifest =
        { AppId = app
          Name = "Test app"
          Requirement = requirement
          ArtifactRef = app
          PackageVersion = None
          DeclaredCaps = [||]
          OriginAllowlist = [||]
          MinimalChrome = false }
    AppRunner.registerApp reg runner manifest |> accepted "register" |> ignore
    AppRunner.createProfile reg app profile "Test profile" |> accepted "create profile" |> ignore
    let bound name (binding: NtProfile.Binding option) =
        match binding with
        | Some value -> value
        | None -> failwithf "%s returned None" name
    { Catalog = catalog
      Registry = reg
      Bindings =
        { SystemBinding = NtProfile.bind systemSectors reg catalog app profile |> bound "bind"
          FileBinding = NtProfile.bindFiles fileBlocks reg catalog app profile |> bound "bindFiles" } }

let newPool () : BlockLease.BlockBackend * World =
    let backend = BlockLease.createRamBackend poolBlocks
    backend, world (BlockPool.formatAndOpen backend poolVolumes |> opened "format")

let coldMount (backend: BlockLease.BlockBackend) : World =
    world (BlockPool.mountExclusive backend (int64 poolBlocks) poolVolumes |> opened "cold mount")

let start name (w: World) : Session =
    let session = AppRunner.launch w.Registry app profile 640 480 w.Bindings |> accepted name
    equal (name + ", system capacity") systemSectors session.System.Capacity
    equal (name + ", file capacity") (int64 fileBlocks) session.Files.Capacity
    equal (name + ", file block size") blockBytes session.Files.BlockSize
    session

let finish (session: Session) =
    session.Detach ()
    session.Request.Release ()

let deviceOk name (result: Result<unit, BlockClient.BlockError>) = equal name (Ok ()) result

let stampSystem name (session: Session) sector seed =
    deviceOk name (session.System.Write sector (pattern seed 512))

let expectSystem name (session: Session) sector (expected: byte[]) =
    // Start dirty, so that an untouched buffer cannot pass as zeros.
    let actual = Array.create 512 0xFFuy
    deviceOk name (session.System.Read sector actual)
    equalBytes (sprintf "%s, system sector %d" name sector) expected actual

let expectRevoked name (device: BlockClient.Device) =
    equal (name + ", live") false (device.IsLive ())
    let buffer = Array.create device.BlockSize 0xFFuy
    equal (name + ", stale read") (Error BlockClient.Revoked) (device.Read 0L buffer)
    equalBytes (name + ", stale read bytes") (Array.create device.BlockSize 0xFFuy) buffer
    equal (name + ", stale write") (Error BlockClient.Revoked) (device.Write 0L buffer)

// ============================================================================
// Volumes
// ============================================================================

/// NT time, advancing one millisecond with each look at the clock.
let mutable clock = 133000000000000000UL
let now () : uint64 =
    clock <- clock + 10000UL
    clock

/// A mounted volume and every client it was opened to.
[<NoEquality; NoComparison>]
type Mounted =
    { Service: NtFileService.Volume
      Clients: ResizeArray<NtFileService.Client>
      Close: unit -> unit }

let mount name (device: BlockClient.Device) (fresh: bool) : Mounted =
    match NtFileVolume.mount device fresh now with
    | Some (volume, close) ->
        { Service = volume; Clients = ResizeArray<NtFileService.Client> (); Close = close }
    | None -> failwithf "%s: mount returned None" name

/// Clients must go before their volume does. Revoking one again is harmless.
let unmount (volume: Mounted) =
    for client in volume.Clients do NtFileService.revoke client
    volume.Close ()

/// End the volume, then the launch, then its provider, as before a restart.
let shutdown (w: World) (session: Session) (volume: Mounted) =
    unmount volume
    finish session
    NtProfile.close w.Bindings.FileBinding
    NtProfile.close w.Bindings.SystemBinding

/// The mount must fail without writing one block to the device it was given.
let mountRefused name (device: BlockClient.Device) (fresh: bool) =
    let writes = ref 0
    let watched : BlockClient.Device =
        { device with
            Write = fun block data ->
                writes.Value <- writes.Value + 1
                device.Write block data }
    equal (name + ", refused") true (Option.isNone (NtFileVolume.mount watched fresh now))
    equal (name + ", writes") 0 writes.Value

/// The same device, except that one block cannot be read.
let unreadable (device: BlockClient.Device) (bad: int64) : BlockClient.Device =
    { device with
        Read = fun block data ->
            if block = bad then Error BlockClient.IoError else device.Read block data }

let allRights = 0x001F01FFu

let grantLive name (volume: Mounted) (holder: uint64) (generation: uint64) (live: unit -> bool) : NtFileService.Client =
    match NtFileService.grant volume.Service holder generation live [||] allRights with
    | Ok client ->
        volume.Clients.Add client
        client
    | Error status -> failwithf "%s: grant failed with %08X" name status

let grant name volume holder generation = grantLive name volume holder generation (fun () -> true)

// ============================================================================
// Wire frames
// ============================================================================

let frameBytes = 4096
let payloadStart = 128
let maxPayload = 3968
let magic = 0x3146544Eu

let opOpen = 1u
let opQuery = 2u
let opRead = 3u
let opWrite = 4u
let opFlush = 5u
let opSetEof = 6u
let opCleanup = 12u
let opClose = 13u
let opSpace = 18u
let firstUnknownOp = 19u

// Request fields which the malformed cases overwrite.
let atMagic = 0
let atOp = 4
let atNameBytes = 24
let atDataBytes = 28
let atFlag = 52
let atLength = 96

let invalidParameter = 0xC000000Du
let nameNotFound = 0xC0000034u
let fileOpened = 1u
let fileCreated = 2u

type Request =
    { Op: uint32
      Handle: uint64
      Related: uint64
      Name: byte[]
      Data: byte[]
      Disposition: uint32
      Options: uint32
      Offset: uint64
      Length: uint32 }

type Reply =
    { Status: uint32
      Information: uint32
      Handle: uint64
      Size: uint64
      Allocation: uint64
      Creation: uint64
      Data: byte[] }

let put32 (frame: byte[]) at (value: uint32) = BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> (frame, at, 4), value)
let put64 (frame: byte[]) at (value: uint64) = BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> (frame, at, 8), value)
let get32 (frame: byte[]) at : uint32 = BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (frame, at, 4))
let get64 (frame: byte[]) at : uint64 = BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte> (frame, at, 8))

let request (op: uint32) (handle: uint64) : Request =
    { Op = op; Handle = handle; Related = 0UL; Name = [||]; Data = [||]
      Disposition = 0u; Options = 0u; Offset = 0UL; Length = 0u }

/// Times stay zero. A client reuses its page, so whatever follows the payload is
/// filled as if by an earlier reply.
let encode (r: Request) : byte[] =
    let frame = Array.zeroCreate<byte> frameBytes
    Array.fill frame payloadStart maxPayload 0xA5uy
    put32 frame atMagic magic
    put32 frame atOp r.Op
    put64 frame 8 r.Handle
    put64 frame 16 r.Related
    put32 frame atNameBytes (uint32 r.Name.Length)
    put32 frame atDataBytes (uint32 r.Data.Length)
    if r.Op = opOpen then
        put32 frame 32 0x0012019Fu
        put32 frame 36 7u
    put32 frame 40 r.Disposition
    put32 frame 44 r.Options
    put64 frame 88 r.Offset
    put32 frame atLength r.Length
    Array.blit r.Name 0 frame payloadStart r.Name.Length
    Array.blit r.Data 0 frame (payloadStart + r.Name.Length) r.Data.Length
    frame

let patched (fields: (int * uint32) list) (r: Request) : byte[] =
    let frame = encode r
    for at, value in fields do put32 frame at value
    frame

/// Bytes which a reply does not declare must be zero, whatever the page held.
let expectZero name (frame: byte[]) first last =
    for i in first .. last do
        if frame.[i] <> 0uy then failwithf "%s: undeclared reply byte %d is %d" name i frame.[i]

let decode name (frame: byte[]) : Reply =
    equal (name + ", reply magic") magic (get32 frame 0)
    let status = get32 frame 4
    let nameBytes = uint64 (get32 frame 88)
    let dataBytes = uint64 (get32 frame 92)
    if nameBytes + dataBytes > uint64 maxPayload then
        failwithf "%s: reply declares %d and %d bytes" name nameBytes dataBytes
    if status >= 0xC0000000u then equal (name + ", payload of a failure") 0UL (nameBytes + dataBytes)
    let dataStart = payloadStart + int nameBytes
    expectZero name frame 96 (payloadStart - 1)
    expectZero name frame (dataStart + int dataBytes) (frameBytes - 1)
    { Status = status
      Information = get32 frame 8
      Handle = get64 frame 16
      Size = get64 frame 32
      Allocation = get64 frame 40
      Creation = get64 frame 48
      Data = Array.sub frame dataStart (int dataBytes) }

/// Leaves the reply page in frame.
let transact name (client: NtFileService.Client) (frame: byte[]) : Reply =
    if not (NtFileWire.transact client frame) then failwithf "%s: frame was not answered" name
    decode name frame

let succeed name client (r: Request) : Reply =
    let reply = transact name client (encode r)
    equal (name + ", status") 0u reply.Status
    reply

/// For well-formed requests: which error it is belongs to the service's own test.
let refused name client (r: Request) =
    let reply = transact name client (encode r)
    if reply.Status < 0xC0000000u then failwithf "%s: accepted with status %08X" name reply.Status

/// A malformed frame is answered with one status, and opens nothing. decode checks
/// that there is no payload, and that every undeclared byte is zero.
let rejected name client (frame: byte[]) =
    let reply = transact name client frame
    equal (name + ", rejection") invalidParameter reply.Status
    equal (name + ", rejection handle") 0UL reply.Handle

// ============================================================================
// File operations
// ============================================================================

/// FILE_OPEN_IF, FILE_NON_DIRECTORY_FILE.
let openRequest (path: string) : Request =
    { request opOpen 0UL with Name = Encoding.Unicode.GetBytes path; Disposition = 3u; Options = 64u }

/// FILE_OPEN: never creates.
let existing (path: string) : Request = { openRequest path with Disposition = 1u }

let openFile name client path (information: uint32) : uint64 =
    let reply = succeed name client (openRequest path)
    equal (name + ", create result") information reply.Information
    reply.Handle

let absent name client path =
    let label = sprintf "%s, %s is absent" name path
    equal label nameNotFound (transact label client (encode (existing path))).Status

let writeRequest handle (offset: int) (data: byte[]) : Request =
    { request opWrite handle with Data = data; Offset = uint64 offset }

let readRequest handle (offset: int) (length: int) : Request =
    { request opRead handle with Offset = uint64 offset; Length = uint32 length }

let write name client handle offset (data: byte[]) =
    let reply = succeed (name + " write") client (writeRequest handle offset data)
    equal (name + ", bytes written") (uint32 data.Length) reply.Information

let expectRead name client handle offset length (expected: byte[]) =
    let reply = succeed (name + " read") client (readRequest handle offset length)
    equal (name + ", bytes read") (uint32 expected.Length) reply.Information
    equalBytes name expected reply.Data

let expectSize name client handle (size: int) =
    equal (name + ", size") (uint64 size) (succeed (name + " query") client (request opQuery handle)).Size

/// The offset and contents of each frame needed to transfer data.
let inFrames (data: byte[]) : (int * byte[]) list =
    [ for offset in 0 .. maxPayload .. data.Length - 1 ->
        offset, Array.sub data offset (min maxPayload (data.Length - offset)) ]

let expectFile name client handle (expected: byte[]) =
    expectSize name client handle expected.Length
    for offset, part in inFrames expected do
        expectRead (sprintf "%s at %d" name offset) client handle offset maxPayload part

/// Total and free bytes. The reply has no payload; its other metadata is undefined.
let space name client : uint64 * uint64 =
    let frame = encode (request opSpace 0UL)
    let reply = transact name client frame
    equal (name + ", space status") 0u reply.Status
    equal (name + ", space name bytes") 0u (get32 frame 88)
    equal (name + ", space data bytes") 0u (get32 frame 92)
    let device = uint64 fileBlocks * uint64 blockBytes
    // The volume may keep some blocks for itself, but not a quarter of them.
    if reply.Size > device || reply.Size <= device / 4UL * 3UL then
        failwithf "%s: %d usable bytes on a device of %d" name reply.Size device
    if reply.Allocation = 0UL || reply.Allocation > reply.Size then
        failwithf "%s: %d bytes free of %d" name reply.Allocation reply.Size
    reply.Size, reply.Allocation

let closeFile name client handle =
    succeed (name + " cleanup") client (request opCleanup handle) |> ignore
    succeed (name + " close") client (request opClose handle) |> ignore

// ============================================================================
// Cases
// ============================================================================

/// Only the caller's word that a volume is new may format it, and only if it is.
let provisioning () =
    let _, w = newPool ()
    let first = start "first attach" w
    equal "first attach is fresh" true first.Fresh
    finish first
    // Still blank, but nobody can say any longer that it was just provisioned.
    let session = start "second attach" w
    equal "second attach is fresh" false session.Fresh
    let device = session.Files

    let refuseUnreadable name =
        for slot in [ 0L; 1L ] do
            for fresh in [ true; false ] do
                mountRefused (sprintf "%s, fresh=%b, block %d unreadable" name fresh slot) (unreadable device slot) fresh

    mountRefused "blank, not fresh" device false
    refuseUnreadable "blank"
    // One surviving superblock slot is enough to make a volume somebody's data.
    for slot in [ 0L; 1L ] do
        let name = sprintf "only block %d in use" slot
        let remnant = Array.zeroCreate<byte> blockBytes
        remnant.[blockBytes - 1] <- 1uy
        deviceOk name (device.Write slot remnant)
        for fresh in [ true; false ] do mountRefused (sprintf "%s, fresh=%b" name fresh) device fresh
        deviceOk name (device.Write slot (Array.zeroCreate blockBytes))

    let contents = pattern 3 100
    let volume = mount "blank, fresh" device true
    let client = grant "formatted" volume 1UL 1UL
    let handle = openFile "formatted" client "\\kept" fileCreated
    write "formatted" client handle 0 contents
    closeFile "formatted" client handle
    unmount volume
    // Closed for good, although its device is still live.
    equal "device outlives its volume" true (device.IsLive ())
    match NtFileService.grant volume.Service 2UL 1UL (fun () -> true) [||] allRights with
    | Ok late -> refused "open on a closed volume" late (existing "\\kept")
    | Error _ -> ()

    mountRefused "formatted, fresh" device true
    refuseUnreadable "formatted"
    let volume = mount "formatted, not fresh" device false
    let again = grant "reopened" volume 1UL 2UL
    expectFile "reopened" again (openFile "reopened" again "\\kept" fileOpened) contents
    shutdown w session volume

/// Full frames in both directions, across a restart of everything but the blocks.
let persistence () =
    let backend, w = newPool ()
    let session = start "first run" w
    equal "first run is fresh" true session.Fresh
    let marker = pattern 91 512
    stampSystem "marker" session lastSector 91

    let volume = mount "first run" session.Files true
    let client = grant "first run" volume 1UL 1UL
    // Frames do not line up with blocks, and the last one is short.
    let contents = pattern 5 (8 * maxPayload + 5)
    let handle = openFile "big" client "\\big" fileCreated
    for offset, part in inFrames contents do write "big" client handle offset part
    expectFile "big" client handle contents
    expectSystem "after file writes" session lastSector marker

    // The other direction: fill the whole system disk, then restore the marker.
    for sector in 0L .. lastSector do stampSystem "fill" session sector (100 + int sector)
    expectFile "after system writes" client handle contents
    stampSystem "marker" session lastSector 91

    let creation = (succeed "query" client (request opQuery handle)).Creation
    if creation = 0UL || creation > clock then failwithf "creation time %d is not from the clock" creation
    succeed "flush" client (request opFlush handle) |> ignore
    deviceOk "system flush" (session.System.Flush ())
    closeFile "big" client handle
    refused "read after close" client (readRequest handle 0 16)
    shutdown w session volume

    let cold = coldMount backend
    let next = start "second run" cold
    equal "second run is fresh" false next.Fresh
    expectSystem "second run" next lastSector marker
    expectSystem "second run" next 0L (pattern 100 512)
    let volume = mount "second run" next.Files false
    let reader = grant "second run" volume 1UL 2UL
    let reopened = openFile "second run" reader "\\big" fileOpened
    expectFile "second run" reader reopened contents
    equal "creation time survives" creation (succeed "second query" reader (request opQuery reopened)).Creation

    // A client may ask for more than a frame holds, but gets one frame of it.
    for length in [ maxPayload + 1; Int32.MaxValue ] do
        expectRead (sprintf "read of %d" length) reader reopened 0 length (Array.sub contents 0 maxPayload)
    shutdown cold next volume

let volumeSpace () =
    let _, w = newPool ()
    let session = start "space" w
    let volume = mount "space" session.Files session.Fresh
    // Neither client holds a handle yet.
    let client = grant "space" volume 1UL 1UL
    let other = grant "other" volume 2UL 1UL
    let total, free = space "empty volume" client
    if free <= total / 2UL then failwithf "empty volume: only %d bytes free of %d" free total

    let handle = openFile "space" client "\\fill" fileCreated
    let _, before = space "before writing" client
    let data = pattern 51 (8 * maxPayload)
    for offset, part in inFrames data do write "space" client handle offset part
    let after = space "after writing" client
    equal "total is fixed" total (fst after)
    // Rewritten metadata may give back a little of what the data takes.
    if snd after + uint64 (data.Length / 4 * 3) > before then
        failwithf "%d bytes written, but free space went from %d to %d" data.Length before (snd after)
    equal "same for every client" after (space "other client" other)
    unmount volume

    let volume = mount "space, reopened" session.Files false
    let total2, _ = space "reopened" (grant "reopened" volume 1UL 2UL)
    equal "total survives" total total2
    shutdown w session volume

/// Every reply here follows a page full of another client's data. decode checks the
/// undeclared rest of each one.
let staleBytes () =
    let _, w = newPool ()
    let session = start "stale" w
    let volume = mount "stale" session.Files session.Fresh
    let owner = grant "owner" volume 1UL 1UL
    let other = grant "other" volume 2UL 1UL
    let secret = pattern 9 maxPayload
    let handle = openFile "secret" owner "\\secret" fileCreated
    write "secret" owner handle 0 secret
    let small = openFile "small" other "\\small" fileCreated
    write "small" other small 0 [| 1uy; 2uy; 3uy; 4uy; 5uy |]

    let checks : (unit -> unit) list =
        [ (fun () -> expectRead "short read" other small 0 maxPayload [| 1uy; 2uy; 3uy; 4uy; 5uy |])
          (fun () -> expectRead "inner read" other small 1 3 [| 2uy; 3uy; 4uy |])
          (fun () -> refused "read at the end" other (readRequest small 5 maxPayload))
          (fun () -> expectSize "query" other small 5)
          (fun () -> space "space" other |> ignore)
          (fun () -> absent "failed open" other "\\nothing")
          (fun () -> refused "unknown handle" other (readRequest 0x7FFFFFFFFFFFFFF0UL 0 maxPayload))
          (fun () -> rejected "malformed" other (patched [ atDataBytes, 0xFFFFFFFFu ] (readRequest small 0 maxPayload))) ]
    for check in checks do
        expectRead "secret" owner handle 0 maxPayload secret
        check ()

    // Bytes cut off a file must not come back when it grows again.
    let setEof (size: int) =
        succeed "set end of file" owner { request opSetEof handle with Offset = uint64 size } |> ignore
    setEof 10
    expectSize "truncated" owner handle 10
    setEof maxPayload
    expectFile "regrown" owner handle (Array.append (Array.sub secret 0 10) (Array.zeroCreate (maxPayload - 10)))
    shutdown w session volume

let malformed () =
    let _, w = newPool ()
    let session = start "malformed" w
    let volume = mount "malformed" session.Files session.Fresh
    let client = grant "malformed" volume 1UL 1UL
    let guard = pattern 21 64
    let handle = openFile "guard" client "\\guard" fileCreated
    write "guard" client handle 0 guard
    let overwrite = writeRequest handle 0 [| 0xEEuy; 0xEEuy |]

    for size in [ 0; 1; payloadStart - 1; payloadStart; frameBytes - 1; frameBytes + 1 ] do
        let name = sprintf "frame of %d bytes" size
        // A valid write as far as it goes, so only its size is wrong.
        let full = encode overwrite
        let frame = Array.init size (fun i -> if i < full.Length then full.[i] else 0uy)
        let sent = Array.copy frame
        equal name false (NtFileWire.transact client frame)
        equalBytes (name + ", untouched") sent frame
        expectFile name client handle guard

    let limit = uint32 maxPayload
    let payloads =
        [ "data one over", 0u, limit + 1u
          "data negative", 0u, 0x80000000u
          "data all ones", 0u, 0xFFFFFFFFu
          "name two over", limit + 2u, 0u
          "name negative", 0x80000000u, 0u
          "sum two over", 2u, limit
          "sum over, each within", limit / 2u + 2u, limit / 2u
          "sum wraps to zero", 0xFFFFFFFEu, 2u
          "sum wraps to two", 0x80000000u, 0x80000002u ]
    let fields =
        [ yield "wrong magic", [ atMagic, magic + 1u ]
          yield "first unknown operation", [ atOp, firstUnknownOp ]
          yield "last unknown operation", [ atOp, 0xFFFFFFFFu ]
          yield "flag of two", [ atFlag, 2u ]
          yield "flag all ones", [ atFlag, 0xFFFFFFFFu ]
          yield "length negative", [ atLength, 0x80000000u ]
          yield "length all ones", [ atLength, 0xFFFFFFFFu ]
          for name, nameBytes, dataBytes in payloads do
              yield name, [ atNameBytes, nameBytes; atDataBytes, dataBytes ] ]

    // Any of these which got through would change the file, or create one.
    for name, patch in fields do
        rejected ("read, " + name) client (patched patch (readRequest handle 0 maxPayload))
        rejected ("space, " + name) client (patched patch (request opSpace 0UL))
        rejected ("write, " + name) client (patched patch overwrite)
        expectFile ("after write, " + name) client handle guard

    // An odd length could be cut to "\ab" or rounded up to "\abc".
    let odd = [ for n in [ 1u; 3u; 5u; 7u ] -> sprintf "name of %d bytes" n, [ atNameBytes, n ] ]
    for name, patch in fields @ odd do
        rejected ("open, " + name) client (patched patch (openRequest "\\abc"))
        for path in [ "\\a"; "\\ab"; "\\abc" ] do absent ("after open, " + name) client path

    // The names above were refused for their frames, not for themselves.
    openFile "well formed" client "\\abc" fileCreated |> ignore
    shutdown w session volume

let isolation () =
    let _, w = newPool ()
    let session = start "isolation" w
    let volume = mount "isolation" session.Files session.Fresh
    let contents = pattern 31 200
    let live = ref true
    let owner = grantLive "owner" volume 1UL 1UL (fun () -> live.Value)
    let other = grant "other" volume 2UL 1UL
    let handle = openFile "owned" owner "\\owned" fileCreated
    write "owned" owner handle 0 contents
    // FILE_DIRECTORY_FILE
    let directory = (succeed "directory" owner { openRequest "\\dir" with Options = 1u }).Handle
    let under name = { openRequest name with Related = directory }

    // The other client has no handles yet, so none of its own can match by number.
    let everything =
        [ "query", request opQuery handle
          "read", readRequest handle 0 maxPayload
          "write", writeRequest handle 0 [| 0xEEuy |]
          "set end of file", request opSetEof handle
          "flush", request opFlush handle
          "cleanup", request opCleanup handle
          "close", request opClose handle
          "relative open", under "intruder" ]
    for name, r in everything do refused ("other client, " + name) other r
    expectFile "after other client" owner handle contents
    succeed "owner's relative open" owner (under "child") |> ignore
    absent "after other client" owner "\\dir\\intruder"
    // It has the same rights to the file itself, through a handle of its own.
    let own = openFile "other's own" other "\\owned" fileOpened
    expectFile "other's own" other own contents

    let expectStale name client =
        // These two need no handle, only a live client.
        for step, r in everything @ [ "open", openRequest "\\late"; "space", request opSpace 0UL ] do
            refused (name + ", " + step) client r
        absent name other "\\late"
        absent name other "\\dir\\intruder"
        expectFile name other own contents

    // The holder may die before anyone revokes its grant.
    live.Value <- false
    expectStale "holder is gone" owner
    NtFileService.revoke owner
    // Revocation is final, whatever the holder claims.
    live.Value <- true
    expectStale "revoked" owner

    // The holder's next generation neither inherits handles nor revives old ones.
    let successor = grant "successor" volume 1UL 2UL
    refused "inherited handle" successor (readRequest handle 0 16)
    let fresh = openFile "successor" successor "\\owned" fileOpened
    expectFile "successor" successor fresh contents
    expectStale "revoked, with a successor" owner
    expectFile "successor, after stale requests" successor fresh contents
    shutdown w session volume

let revocation () =
    let backend, w = newPool ()
    let first = start "exit" w
    equal "exit, fresh" true first.Fresh
    stampSystem "exit" first lastSector 41
    let firstVolume = mount "exit" first.Files true
    let client = grant "exit" firstVolume 1UL 1UL
    let handle = openFile "exit" client "\\old" fileCreated
    write "exit" client handle 0 (pattern 42 maxPayload)
    // The launch ends by itself: it detaches neither device and closes no volume.
    first.Request.Release ()
    expectRevoked "system after exit" first.System
    expectRevoked "files after exit" first.Files
    refused "read after exit" client (readRequest handle 0 16)
    unmount firstVolume

    let old = start "relaunch" w
    equal "relaunch, fresh" false old.Fresh
    let oldVolume = mount "relaunch" old.Files false
    let oldClient = grant "relaunch" oldVolume 1UL 2UL
    let oldHandle = openFile "relaunch" oldClient "\\old" fileOpened
    expectSystem "relaunch" old lastSector (pattern 41 512)

    AppRunner.resetProfile w.Registry app profile |> accepted "reset" |> ignore
    expectRevoked "system after reset" old.System
    expectRevoked "files after reset" old.Files
    refused "read after reset" oldClient (readRequest oldHandle 0 16)
    refused "write after reset" oldClient (writeRequest oldHandle 0 [| 0xEEuy |])

    let session = start "after reset" w
    equal "after reset, fresh" true session.Fresh
    for sector in 0L .. lastSector do expectSystem "after reset" session sector (Array.zeroCreate 512)
    for index in 0L .. session.Files.Capacity - 1L do
        let block = Array.create blockBytes 0xFFuy
        deviceOk "after reset, files" (session.Files.Read index block)
        equalBytes (sprintf "after reset, file block %d" index) (Array.zeroCreate blockBytes) block

    let volume = mount "after reset" session.Files true
    let newClient = grant "after reset" volume 1UL 3UL
    absent "after reset" newClient "\\old"
    let contents = pattern 43 77
    let newHandle = openFile "after reset" newClient "\\new" fileCreated
    write "after reset" newClient newHandle 0 contents
    refused "old client, new volume" oldClient (readRequest newHandle 0 16)

    // The old worker lets go late, which must not end the new leases or volume.
    unmount oldVolume
    old.Detach ()
    equal "new system live" true (session.System.IsLive ())
    equal "new files live" true (session.Files.IsLive ())
    expectFile "after old release" newClient newHandle contents
    stampSystem "after reset" session lastSector 44
    shutdown w session volume

    let cold = coldMount backend
    let next = start "after reset, cold" cold
    equal "after reset, cold, fresh" false next.Fresh
    expectSystem "after reset, cold" next lastSector (pattern 44 512)
    let volume = mount "after reset, cold" next.Files false
    let reader = grant "after reset, cold" volume 1UL 4UL
    absent "after reset, cold" reader "\\old"
    expectFile "after reset, cold" reader (openFile "after reset, cold" reader "\\new" fileOpened) contents
    shutdown cold next volume

run "blank, formatted and unreadable volumes" provisioning
run "full frames across a cold mount" persistence
run "volume space" volumeSpace
run "no stale bytes in replies" staleBytes
run "malformed frames" malformed
run "clients are isolated and revocable" isolation
run "exit and reset revoke both devices" revocation

printfn "nt file wire: all PASS"
