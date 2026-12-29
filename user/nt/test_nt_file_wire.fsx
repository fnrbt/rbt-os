// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_file_wire.fsx
//
// Drives the NT file service as its consumers do: 4 KiB wire frames, over a volume
// on a device leased from a real BlockPool, by a launch from a real AppRunner
// registry. The same launch also leases the profile's system disk. A cold mount
// reopens the pool from its blocks with a new catalog and a new registry.
//
// The production ring consumer, NtFileWire.serve, runs here too, over a window which is
// a byte array. Only what carries a doorbell between processes needs the OS.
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

/// A profile whose file volume has so many blocks.
let worldOf (blocks: int) (catalog: BlockPool.Catalog) : World =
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
          FileBinding = NtProfile.bindFiles blocks reg catalog app profile |> bound "bindFiles" } }

let world (catalog: BlockPool.Catalog) : World = worldOf fileBlocks catalog

let newPool () : BlockLease.BlockBackend * World =
    let backend = BlockLease.createRamBackend poolBlocks
    backend, world (BlockPool.formatAndOpen backend poolVolumes |> opened "format")

let coldMount (backend: BlockLease.BlockBackend) : World =
    world (BlockPool.mountExclusive backend (int64 poolBlocks) poolVolumes |> opened "cold mount")

let startOf (blocks: int) name (w: World) : Session =
    let session = AppRunner.launch w.Registry app profile 640 480 w.Bindings |> accepted name
    equal (name + ", system capacity") systemSectors session.System.Capacity
    equal (name + ", file capacity") (int64 blocks) session.Files.Capacity
    equal (name + ", file block size") blockBytes session.Files.BlockSize
    session

let start name (w: World) : Session = startOf fileBlocks name w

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
let opLock = 19u
let opSetAllocation = 32u
let opPin = 40u
let opUnpin = 41u
let opPageIn = 42u
let opPageOut = 43u
let firstUnknownOp = 33u
/// Both sides of each gap in the operations, 1 to 32 and 40 to 43.
let unknownOps = [ 0u; firstUnknownOp; 39u; 44u; 0xFFFFFFFFu ]

// Request fields which the malformed cases overwrite.
let atMagic = 0
let atOp = 4
let atNameBytes = 24
let atDataBytes = 28
let atAccess = 32
let atFlag = 52
let atLength = 96
let atVolume = 100
let atBulk = 104
let atBulkBytes = 108
let atCookie = 112

let bufferOverflow = 0x80000005u
let invalidHandle = 0xC0000008u
let invalidParameter = 0xC000000Du
let endOfFile = 0xC0000011u
let notMappedView = 0xC0000019u
let lockConflict = 0xC0000054u
let diskFull = 0xC000007Fu
let volumeDismounted = 0xC000026Eu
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

/// The header fields which both transports share. Times stay zero.
let putHeader (frame: byte[]) (r: Request) =
    put32 frame atMagic magic
    put32 frame atOp r.Op
    put64 frame 8 r.Handle
    put64 frame 16 r.Related
    put32 frame atNameBytes (uint32 r.Name.Length)
    put32 frame atDataBytes (uint32 r.Data.Length)
    if r.Op = opOpen then
        put32 frame atAccess 0x0012019Fu
        put32 frame 36 7u
    put32 frame 40 r.Disposition
    put32 frame 44 r.Options
    put64 frame 88 r.Offset
    put32 frame atLength r.Length

/// A client reuses its page, so whatever follows the payload is filled as if by an
/// earlier reply.
let encode (r: Request) : byte[] =
    let frame = Array.zeroCreate<byte> frameBytes
    Array.fill frame payloadStart maxPayload 0xA5uy
    putHeader frame r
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

/// The reply header of either transport. Its payload is in store, from start on, and
/// may have limit bytes.
let decodeAt name (header: byte[]) (store: byte[]) (start: uint32) (limit: uint32) : Reply =
    equal (name + ", reply magic") magic (get32 header 0)
    let status = get32 header 4
    let nameBytes = uint64 (get32 header 88)
    let dataBytes = uint64 (get32 header 92)
    if nameBytes + dataBytes > uint64 limit then
        failwithf "%s: reply declares %d and %d bytes" name nameBytes dataBytes
    if status >= 0xC0000000u then equal (name + ", payload of a failure") 0UL (nameBytes + dataBytes)
    // A refused call may have named a range which does not exist.
    let data = if dataBytes = 0UL then [||] else Array.sub store (int start + int nameBytes) (int dataBytes)
    { Status = status
      Information = get32 header 8
      Handle = get64 header 16
      Size = get64 header 32
      Allocation = get64 header 40
      Creation = get64 header 48
      Data = data }

let decode name (frame: byte[]) : Reply =
    let reply = decodeAt name frame frame (uint32 payloadStart) (uint32 maxPayload)
    expectZero name frame 96 (payloadStart - 1)
    expectZero name frame (payloadStart + int (get32 frame 88) + int (get32 frame 92)) (frameBytes - 1)
    reply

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

/// Header fields which spoil any request whose payload may have limit bytes.
let malformedFields (limit: uint32) : (string * (int * uint32) list) list =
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
    [ yield "wrong magic", [ atMagic, magic + 1u ]
      for op in unknownOps do
          yield sprintf "unknown operation %d" op, [ atOp, op ]
      yield "flag of two", [ atFlag, 2u ]
      yield "flag all ones", [ atFlag, 0xFFFFFFFFu ]
      yield "length negative", [ atLength, 0x80000000u ]
      yield "length all ones", [ atLength, 0xFFFFFFFFu ]
      for name, nameBytes, dataBytes in payloads do
          yield name, [ atNameBytes, nameBytes; atDataBytes, dataBytes ] ]

// An odd length could be cut to "\ab" or rounded up to "\abc".
let oddNames : (string * (int * uint32) list) list =
    [ for n in [ 1u; 3u; 5u; 7u ] -> sprintf "name of %d bytes" n, [ atNameBytes, n ] ]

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

    // A frame reaches one volume only.
    let fields = ("another volume", [ atVolume, 1u ]) :: malformedFields (uint32 maxPayload)

    // Any of these which got through would change the file, or create one.
    for name, patch in fields do
        rejected ("read, " + name) client (patched patch (readRequest handle 0 maxPayload))
        rejected ("space, " + name) client (patched patch (request opSpace 0UL))
        rejected ("write, " + name) client (patched patch overwrite)
        expectFile ("after write, " + name) client handle guard

    for name, patch in fields @ oddNames do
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
          "set allocation", request opSetAllocation handle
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

// ============================================================================
// Rings
// ============================================================================

let submitTailAt = 64
let submitHeadAt = 128
let completeTailAt = 192
let completeHeadAt = 256
let submitRingAt = 4096
let completeRingAt = 8192
let bulkStart = 12288
let ringEntries = 32u
/// Most file data in one call, and the window which has room for just that.
let mostBytes = 2097152
let wholeWindow = 2109440

/// Without a period, so that no misplaced part can pass.
let noise (seed: int) (length: int) : byte[] =
    let mutable state = uint64 seed * 0x9E3779B97F4A7C15UL + 0x2545F4914F6CDD1DUL
    let data = Array.zeroCreate<byte> length
    for i in 0 .. length - 1 do
        state <- state ^^^ (state <<< 13)
        state <- state ^^^ (state >>> 7)
        state <- state ^^^ (state <<< 17)
        data.[i] <- byte (state >>> 32)
    data

let sameBytes (a: byte[]) (b: byte[]) : bool =
    MemoryExtensions.SequenceEqual (ReadOnlySpan<byte> (a), ReadOnlySpan<byte> (b))

type Call = { Cookie: uint64; Bulk: uint32; Capacity: uint32 }

/// The guest's end of a window. Only NtFileWire.serve acts for the service.
[<NoEquality; NoComparison>]
type Ring =
    { Memory: byte[]
      Window: NtFileWire.Window
      Cursor: NtFileWire.Cursor
      Members: NtFileService.Client[]
      RingLive: unit -> bool
      Largest: int ref // bytes in the consumer's largest copy
      Sent: ResizeArray<Call> // in flight, oldest first
      mutable Tail: uint32
      mutable Head: uint32
      mutable NextCookie: uint64
      mutable Serves: int }

/// All four indices begin at first.
let ringFrom (first: uint32) (bytes: int) (members: NtFileService.Client[]) (live: unit -> bool) : Ring =
    let memory = Array.zeroCreate<byte> bytes
    put32 memory 0 0x3252544Eu
    put32 memory 4 2u
    put32 memory 8 ringEntries
    put32 memory 12 (uint32 bulkStart)
    put32 memory 16 (uint32 bytes)
    for at in [ submitTailAt; submitHeadAt; completeTailAt; completeHeadAt ] do put32 memory at first
    Array.fill memory bulkStart (bytes - bulkStart) 0xA5uy
    let largest = ref 0
    let copied count = if count > largest.Value then largest.Value <- count
    let window : NtFileWire.Window =
        { Bytes = bytes
          Load = fun at -> get32 memory at
          Publish = fun at value -> put32 memory at value
          Fetch = fun at count ->
              copied count
              Array.sub memory at count
          Store = fun at data ->
              copied data.Length
              Array.blit data 0 memory at data.Length }
    let cursor = NtFileWire.newCursor ()
    cursor.Submitted <- first
    cursor.Completed <- first
    { Memory = memory; Window = window; Cursor = cursor; Members = members; RingLive = live
      Largest = largest; Sent = ResizeArray<Call> ()
      Tail = first; Head = first; NextCookie = 0xC00C1E0000000001UL; Serves = 0 }

let newRing (bytes: int) (members: NtFileService.Client[]) : Ring = ringFrom 0u bytes members (fun () -> true)

/// Queue only a header. Its range need not exist, and fields may spoil any of it.
let submitHeader (fields: (int * uint32) list) (ring: Ring) (volume: uint32) (bulk: uint32) (capacity: uint32) (r: Request) =
    let header = Array.zeroCreate<byte> payloadStart
    putHeader header r
    put32 header atVolume volume
    put32 header atBulk bulk
    put32 header atBulkBytes capacity
    put64 header atCookie ring.NextCookie
    for at, value in fields do put32 header at value
    Array.blit header 0 ring.Memory (submitRingAt + int (ring.Tail % ringEntries) * payloadStart) payloadStart
    ring.Sent.Add { Cookie = ring.NextCookie; Bulk = bulk; Capacity = capacity }
    ring.NextCookie <- ring.NextCookie + 1UL
    ring.Tail <- ring.Tail + 1u
    put32 ring.Memory submitTailAt ring.Tail

/// Queue a call with its payload, some of its header fields overwritten.
let submitPatched (fields: (int * uint32) list) (ring: Ring) (volume: uint32) (bulk: int) (capacity: int) (r: Request) =
    Array.blit r.Name 0 ring.Memory bulk r.Name.Length
    Array.blit r.Data 0 ring.Memory (bulk + r.Name.Length) r.Data.Length
    submitHeader fields ring volume (uint32 bulk) (uint32 capacity) r

let submit (ring: Ring) (volume: uint32) (bulk: int) (capacity: int) (r: Request) =
    submitPatched [] ring volume bulk capacity r

let doorbell (ring: Ring) : bool =
    ring.Serves <- ring.Serves + 1
    NtFileWire.serve ring.Window ring.Cursor ring.Members ring.RingLive

/// One doorbell, which must complete every call in flight.
let ringUp name (ring: Ring) =
    equal (name + ", doorbell") true (doorbell ring)
    equal (name + ", calls taken") ring.Tail (get32 ring.Memory submitHeadAt)
    equal (name + ", calls completed") (uint32 ring.Sent.Count) (get32 ring.Memory completeTailAt - ring.Head)

/// The oldest completion, which must be for the oldest call in flight.
let consume name (ring: Ring) : Reply =
    if get32 ring.Memory completeTailAt = ring.Head then failwithf "%s: no completion" name
    let call = ring.Sent.[0]
    ring.Sent.RemoveAt 0
    let header = Array.sub ring.Memory (completeRingAt + int (ring.Head % ringEntries) * payloadStart) payloadStart
    ring.Head <- ring.Head + 1u
    put32 ring.Memory completeHeadAt ring.Head
    equal (name + ", cookie") call.Cookie (get64 header atCookie)
    expectZero name header 96 (atCookie - 1)
    expectZero name header (atCookie + 8) (payloadStart - 1)
    decodeAt name header ring.Memory call.Bulk call.Capacity

let consumeStatus name (status: uint32) (ring: Ring) : Reply =
    let reply = consume name ring
    if reply.Status <> status then failwithf "%s: expected status %08X, got %08X" name status reply.Status
    reply

let consumeMoved name (bytes: int) (ring: Ring) : Reply =
    let reply = consumeStatus name 0u ring
    equal (name + ", bytes moved") (uint32 bytes) reply.Information
    reply

let consumeRead name (expected: byte[]) (ring: Ring) =
    let reply = consumeMoved name expected.Length ring
    equalBytes name expected reply.Data

/// A refused call reports nothing but its status.
let consumeRefused name (status: uint32) (ring: Ring) =
    let reply = consumeStatus name status ring
    equal (name + ", refused") (0u, 0UL, 0UL) (reply.Information, reply.Handle, reply.Size)

/// A volume for one case, with one client of all of it.
let withVolume name (body: Mounted -> NtFileService.Client -> unit) =
    let _, w = newPool ()
    let session = start name w
    let volume = mount name session.Files session.Fresh
    body volume (grant name volume 1UL 1UL)
    shutdown w session volume

/// The same with 8 MiB. The body also gets the number of publications so far, which are
/// the writes to either superblock.
let withLargeVolume name (body: NtFileService.Client -> int ref -> unit) =
    let blocks = 2048
    let backend = BlockLease.createRamBackend (blocks + 256)
    let w = worldOf blocks (BlockPool.formatAndOpen backend poolVolumes |> opened "format")
    let session = startOf blocks name w
    let published = ref 0
    let watched : BlockClient.Device =
        { session.Files with
            Write = fun block data ->
                if block < 2L then published.Value <- published.Value + 1
                session.Files.Write block data }
    let volume = mount name watched session.Fresh
    body (grant name volume 1UL 1UL) published
    shutdown w session volume

/// Allocation above the end of a file does not move the end, on either transport.
let allocation () =
    withVolume "allocation" (fun _ client ->
        let contents = pattern 57 5000
        let handle = openFile "allocation" client "\\allocated" fileCreated
        for offset, part in inFrames contents do write "allocation" client handle offset part
        let setTo (bytes: uint64) = { request opSetAllocation handle with Offset = bytes }
        let expect name (allocated: uint64) (expected: byte[]) =
            let reply = succeed (name + " query") client (request opQuery handle)
            equal (name + ", allocation") allocated reply.Allocation
            expectFile name client handle expected

        // Rounded up to whole blocks.
        let grown = succeed "grow" client (setTo 20001UL)
        equal "grow, size in reply" 5000UL grown.Size
        expect "grow" 20480UL contents

        let ring = newRing 131072 [| client |]
        submit ring 0u bulkStart 0 (setTo 40960UL)
        submit ring 0u bulkStart 0 (setTo UInt64.MaxValue)
        ringUp "ring allocation" ring
        equal "ring allocation, size" 5000UL (consumeStatus "ring allocation" 0u ring).Size
        consumeRefused "ring, negative allocation" invalidParameter ring
        expect "ring allocation" 40960UL contents

        // Negative as NT has it, or too large to round up.
        for bytes in [ UInt64.MaxValue; 0x8000000000000000UL; 0x7FFFFFFFFFFFFFFFUL ] do
            let name = sprintf "allocation of %X" bytes
            rejected name client (encode (setTo bytes))
            expect name 40960UL contents
        // Any of these which got through would truncate the file.
        for name, patch in malformedFields (uint32 maxPayload) do
            rejected ("allocation, " + name) client (patched patch (setTo 0UL))
            expect ("allocation, " + name) 40960UL contents

        // Only an allocation below the end truncates.
        succeed "shrink" client (setTo 4096UL) |> ignore
        expect "shrink" 4096UL (Array.sub contents 0 4096))

// ============================================================================
// Ring cases
// ============================================================================

let ringAbi () =
    equal "window magic" 0x3252544Eu NtFileWire.WindowMagic
    equal "window version" 2u NtFileWire.WindowVersion
    equal "ring entries" (int ringEntries) NtFileWire.RingEntries
    equal "bulk start" bulkStart NtFileWire.BulkStart
    equal "least window" 131072 NtFileWire.MinWindowBytes
    equal "largest transfer" mostBytes NtFileWire.MaxTransferBytes
    equal "largest window" wholeWindow NtFileWire.MaxWindowBytes
    equal "room in the largest window" mostBytes (wholeWindow - bulkStart)
    equal "volumes" 4 NtFileWire.MaxVolumes

/// Writes and reads of many blocks, each pair of them with one doorbell.
let ringBulk () =
    withVolume "bulk" (fun _ client ->
        let ring = newRing 524288 [| client |]
        let handle = openFile "bulk" client "\\bulk" fileCreated
        let out = bulkStart
        let back = bulkStart + 131072 + 8192
        let mutable contents : byte[] = [||]
        // The last one starts and ends inside a block.
        for seed, offset, length in [ 1, 0, 65536; 2, 0, 131072; 3, 1234, 131072 ] do
            let name = sprintf "%d bytes at %d" length offset
            let data = noise seed length
            let grown = Array.zeroCreate<byte> (max contents.Length (offset + length))
            Array.blit contents 0 grown 0 contents.Length
            Array.blit data 0 grown offset length
            contents <- grown
            Array.fill ring.Memory bulkStart (ring.Memory.Length - bulkStart) 0xA5uy
            let before = ring.Serves
            submit ring 0u out length (writeRequest handle offset data)
            submit ring 0u back length (readRequest handle offset length)
            ringUp name ring
            equal (name + ", doorbells") (before + 1) ring.Serves
            let written = consumeMoved (name + ", write") length ring
            equal (name + ", new size") (uint64 contents.Length) written.Size
            consumeRead (name + ", read") data ring
            for at in [ back - 64; back + length ] do
                equalBytes (name + ", beside the range") (Array.create 64 0xA5uy) (Array.sub ring.Memory at 64)
            // The other transport must see the same file.
            expectFile name client handle contents
        // Each transfer is copied whole, as it is one transaction.
        equal "largest copy" 131072 ring.Largest.Value

        // Reads which end early, and transfers of nothing.
        let size = contents.Length
        submit ring 0u out 5000 (readRequest handle 10 Int32.MaxValue)
        submit ring 0u back 131072 (readRequest handle (size - 70000) 131072)
        submit ring 0u (out + 5000) 16 (readRequest handle size 16)
        submit ring 0u out 0 (writeRequest handle 0 [||])
        submit ring 0u out 0 (readRequest handle 0 0)
        ringUp "short transfers" ring
        consumeRead "length above the capacity" (Array.sub contents 10 5000) ring
        consumeRead "read across the end" (Array.sub contents (size - 70000) 70000) ring
        consumeStatus "read at the end" endOfFile ring |> ignore
        consumeMoved "empty write" 0 ring |> ignore
        consumeRead "empty read" [||] ring

        // Data follows the name, even one which means nothing. Offset -1 appends.
        let tail = noise 4 70000
        let head = noise 5 10
        submit ring 0u out 16 { writeRequest handle 0 head with Name = Encoding.Unicode.GetBytes "abc" }
        submit ring 0u back tail.Length { writeRequest handle 0 tail with Offset = UInt64.MaxValue }
        ringUp "append" ring
        consumeMoved "data after a name" head.Length ring |> ignore
        let appended = consumeMoved "append" tail.Length ring
        equal "size after append" (uint64 (size + tail.Length)) appended.Size
        Array.blit head 0 contents 0 head.Length
        expectFile "after append" client handle (Array.append contents tail)
        succeed "make room" client (request opSetEof handle) |> ignore

        // Sections page through the same path, but never extend the file.
        let paged = openFile "paged" client "\\paged" fileCreated
        let length = 100000
        let update = noise 7 131072
        let second = bulkStart + 131072
        let third = second + 131072
        let writable = [ atAccess, 1u ]
        submit ring 0u bulkStart length (writeRequest paged 0 (noise 6 length))
        submitPatched writable ring 0u bulkStart 0 (request opPin paged)
        submit ring 0u bulkStart 0 (request opFlush paged)
        submitPatched writable ring 0u second 131072 { writeRequest paged 0 update with Op = opPageOut }
        submitPatched writable ring 0u third 131072 { readRequest paged 0 131072 with Op = opPageIn }
        submitPatched writable ring 0u bulkStart 0 (request opUnpin paged)
        submitPatched writable ring 0u bulkStart 0 { readRequest paged 0 16 with Op = opPageIn }
        ringUp "paging" ring
        consumeMoved "before paging" length ring |> ignore
        let pinned = consumeStatus "pin" 0u ring
        equal "section size" (uint64 length) pinned.Size
        consumeStatus "flush" 0u ring |> ignore
        consumeMoved "page out" length ring |> ignore
        consumeRead "page in" (Array.sub update 0 length) ring
        consumeStatus "unpin" 0u ring |> ignore
        consumeRefused "page in without a section" notMappedView ring
        expectFile "after paging" client paged (Array.sub update 0 length)
        equal "largest copy at the end" 131072 ring.Largest.Value)

/// The largest transfers: each is one call, one copy, one publication, one completion,
/// and leaves nothing behind when it is refused.
let ringWhole () =
    withLargeVolume "whole" (fun client published ->
        let plain = newRing wholeWindow [| client |]
        let fetched = ref 0
        let counting : NtFileWire.Window =
            { plain.Window with
                Fetch = fun at count ->
                    if at >= bulkStart && count > 0 then fetched.Value <- fetched.Value + 1
                    plain.Window.Fetch at count }
        let ring = { plain with Window = counting }
        let handle = openFile "whole" client "\\whole" fileCreated
        let expectPublished name (count: int) (action: unit -> unit) =
            published.Value <- 0
            action ()
            equal (name + ", publications") count published.Value
        // Read back through the rings, and never publishes.
        let expectWhole name (expected: byte[]) =
            expectPublished (name + ", reading") 0 (fun () ->
                for offset in 0 .. mostBytes .. expected.Length - 1 do
                    let count = min mostBytes (expected.Length - offset)
                    Array.fill ring.Memory bulkStart mostBytes 0xA5uy
                    submit ring 0u bulkStart mostBytes (readRequest handle offset mostBytes)
                    ringUp name ring
                    let reply = consumeMoved name count ring
                    equal (name + ", size") (uint64 expected.Length) reply.Size
                    let part = Array.sub expected offset count
                    if not (sameBytes part reply.Data) then equalBytes name part reply.Data)

        let data = noise 101 mostBytes
        expectPublished "write" 1 (fun () ->
            submit ring 0u bulkStart mostBytes (writeRequest handle 0 data)
            ringUp "write" ring
            let written = consumeMoved "write" mostBytes ring
            equal "write, size" (uint64 mostBytes) written.Size)
        equal "write, payload copies" 1 fetched.Value
        equal "write, largest copy" mostBytes ring.Largest.Value
        equal "write, doorbells" 1 ring.Serves
        expectWhole "after write" data

        // Only the end of the file makes a transfer short.
        submit ring 0u bulkStart mostBytes (readRequest handle (mostBytes - 1000) mostBytes)
        ringUp "across the end" ring
        consumeRead "across the end" (Array.sub data (mostBytes - 1000) 1000) ring
        submit ring 0u bulkStart mostBytes (readRequest handle mostBytes mostBytes)
        ringUp "at the end" ring
        consumeStatus "at the end" endOfFile ring |> ignore

        // One byte too many, in the payload, the range or its place.
        let most = uint32 mostBytes
        let first = uint32 bulkStart
        fetched.Value <- 0
        let excess =
            [ "payload over", first, most, most + 1u
              "range over", first, most + 1u, most + 1u
              "range past the window", first + 1u, most, most ]
        for name, bulk, capacity, dataBytes in excess do
            submitHeader [ atDataBytes, dataBytes ] ring 0u bulk capacity (request opWrite handle)
            expectPublished name 0 (fun () -> ringUp name ring)
            consumeRefused name invalidParameter ring
        equal "excess, payload copies" 0 fetched.Value
        expectWhole "after excess" data

        // Paging has a limit of its own, below that of the window.
        let pagingBytes = 1048576
        let writable = [ atAccess, 1u ]
        let update = noise 102 pagingBytes
        let pageOut = { writeRequest handle 0 update with Op = opPageOut }
        submitPatched writable ring 0u bulkStart 0 (request opPin handle)
        ringUp "pin" ring
        consumeStatus "pin" 0u ring |> ignore
        submitHeader (writable @ [ atDataBytes, uint32 pagingBytes + 1u ]) ring 0u first most
            { request opWrite handle with Op = opPageOut }
        ringUp "page out over" ring
        consumeRefused "page out over" invalidParameter ring
        expectPublished "page out" 1 (fun () ->
            submitPatched writable ring 0u bulkStart mostBytes pageOut
            ringUp "page out" ring
            consumeMoved "page out" pagingBytes ring |> ignore)
        Array.blit update 0 data 0 pagingBytes
        submitPatched writable ring 0u bulkStart mostBytes { readRequest handle 0 mostBytes with Op = opPageIn }
        ringUp "page in" ring
        consumeRead "page in" update ring
        submitPatched writable ring 0u bulkStart 0 (request opUnpin handle)
        ringUp "unpin" ring
        consumeStatus "unpin" 0u ring |> ignore
        expectWhole "after paging" data

        // Another handle locks one byte, the last that the write would reach.
        let locked name (at: int) (body: unit -> unit) =
            let other = openFile name client "\\whole" fileOpened
            // Exclusive, or fail at once. The length is where Creation is.
            let lock = { request opLock other with Offset = uint64 at; Options = 3u }
            submitPatched [ 56, 1u ] ring 0u bulkStart 0 lock
            ringUp (name + ", lock") ring
            consumeStatus (name + ", lock") 0u ring |> ignore
            body ()
            closeFile name client other
        let next = noise 103 mostBytes
        let append = { writeRequest handle 0 next with Offset = UInt64.MaxValue }
        for name, last, r in [ "locked write", mostBytes - 1, writeRequest handle 0 next
                               "locked append", 2 * mostBytes - 1, append ] do
            locked name last (fun () ->
                expectPublished name 0 (fun () ->
                    submit ring 0u bulkStart mostBytes r
                    ringUp name ring
                    consumeRefused name lockConflict ring)
                expectSize name client handle mostBytes)
            expectWhole ("after " + name) data
        // It was only the lock.
        expectPublished "append" 1 (fun () ->
            submit ring 0u bulkStart mostBytes append
            ringUp "append" ring
            equal "append, size" (uint64 (2 * mostBytes)) (consumeMoved "append" mostBytes ring).Size)
        expectWhole "after append" (Array.append data next)

        // Two appends in one doorbell, in both of the ways to ask for one.
        let half = mostBytes / 2
        let head = Array.sub data 0 1000
        succeed "make room" client { request opSetEof handle with Offset = uint64 head.Length } |> ignore
        let one = noise 104 half
        let two = noise 105 half
        expectPublished "two appends" 2 (fun () ->
            submit ring 0u bulkStart half { writeRequest handle 0 one with Offset = UInt64.MaxValue }
            submitPatched [ atFlag, 1u ] ring 0u (bulkStart + half) half (writeRequest handle 0 two)
            ringUp "two appends" ring
            equal "first append, size" (uint64 (1000 + half)) (consumeMoved "first append" half ring).Size
            equal "second append, size" (uint64 (1000 + mostBytes)) (consumeMoved "second append" half ring).Size)
        expectWhole "after two appends" (Array.concat [ head; one; two ]))

/// Slots and ranges are reused while newer completions still wait, and the indices
/// pass 2^32.
let ringWrap () =
    withVolume "wrap" (fun _ client ->
        let first = 0xFFFFFFE9u
        let ring = ringFrom first 131072 [| client |] (fun () -> true)
        let handle = openFile "wrap" client "\\cells" fileCreated
        let slots = int ringEntries
        let cell = 1000
        let range = (131072 - bulkStart) / slots
        let model = Array.zeroCreate<byte> (slots * cell)
        let checks = System.Collections.Generic.Queue<unit -> unit> ()
        let sent = ref 0

        // Each even call writes a cell, and the next one reads it back.
        let sendOne () =
            let n = sent.Value
            sent.Value <- n + 1
            let name = sprintf "wrap, call %d" n
            let offset = ((n / 2) % slots) * cell
            let data = noise (100 + n / 2) cell
            // At most 32 are in flight, oldest first, so this range is free again.
            let bulk = bulkStart + (n % slots) * range
            if n % 2 = 0 then
                Array.blit data 0 model offset cell
                submit ring 0u bulk range (writeRequest handle offset data)
                checks.Enqueue (fun () -> consumeMoved name cell ring |> ignore)
            else
                submit ring 0u bulk range (readRequest handle offset cell)
                checks.Enqueue (fun () -> consumeRead name data ring)

        ringUp "nothing submitted" ring
        // Calls to submit, then completions to consume.
        for calls, reads in [ 32, 10; 10, 32; 5, 0; 27, 1; 1, 32; 32, 32 ] do
            for _ in 1 .. calls do sendOne ()
            ringUp "wrap" ring
            for _ in 1 .. reads do
                let check = checks.Dequeue ()
                check ()
        equal "nothing in flight" (0, 0) (ring.Sent.Count, checks.Count)
        equal "last index" (first + uint32 sent.Value) ring.Head
        if ring.Head >= first then failwithf "index %08X has not wrapped" ring.Head
        expectFile "wrap" client handle model)

/// Indices which no correct guest can produce end the service before any call.
let ringIndices () =
    withVolume "indices" (fun _ client ->
        let guard = pattern 61 64
        let handle = openFile "indices" client "\\guard" fileCreated
        write "indices" client handle 0 guard
        // One call submitted, while all 32 completions are unread.
        let crowd (ring: Ring) =
            ring.Cursor.Submitted <- 32u
            ring.Cursor.Completed <- 32u
            put32 ring.Memory submitTailAt 33u
        let cases : (string * (Ring -> unit)) list =
            [ "33 calls", (fun ring -> put32 ring.Memory submitTailAt 33u)
              "tail behind", (fun ring -> put32 ring.Memory submitTailAt 0xFFFFFFFFu)
              "completion read early", (fun ring -> put32 ring.Memory completeHeadAt 1u)
              "no room for a completion", crowd ]
        for name, spoil in cases do
            let ring = newRing 131072 [| client |]
            submit ring 0u bulkStart 16 (writeRequest handle 0 [| 0xEEuy |])
            spoil ring
            let before = Array.copy ring.Memory
            equal name false (doorbell ring)
            equalBytes (name + ", window") before ring.Memory
            expectFile name client handle guard)

/// Every bad call sits between good ones in the same doorbell, which must not notice.
let ringMalformed () =
    withVolume "ring malformed" (fun _ client ->
        let guard = pattern 71 64
        let handle = openFile "guard" client "\\guard" fileCreated
        write "guard" client handle 0 guard
        let bytes = 131072
        let ring = newRing bytes [| client |]
        let capacity = 1024
        let range n = bulkStart + n * capacity
        let read = readRequest handle 0 guard.Length
        let overwrite = writeRequest handle 0 [| 0xEEuy; 0xEEuy |]
        let four = List.indexed [ read; overwrite; request opSpace 0UL; openRequest "\\abc" ]

        let surrounded name (bad: (unit -> unit) list) =
            submit ring 0u (range 0) capacity read
            for send in bad do send ()
            submit ring 0u (range 1) capacity read
            // But for the good replies, neither the bulk area nor the constants change.
            let expected = Array.copy ring.Memory
            for n in [ 0; 1 ] do Array.blit guard 0 expected (range n) guard.Length
            ringUp name ring
            for first, count in [ 0, submitTailAt; bulkStart, bytes - bulkStart ] do
                let wanted = Array.sub expected first count
                let found = Array.sub ring.Memory first count
                if not (sameBytes wanted found) then equalBytes (sprintf "%s, window from %d" name first) wanted found
            consumeRead (name + ", call before") guard ring
            for _ in bad do consumeRefused name invalidParameter ring
            consumeRead (name + ", call after") guard ring
            expectFile name client handle guard

        for name, patch in malformedFields (uint32 capacity) do
            surrounded name [ for n, r in four -> (fun () -> submitPatched patch ring 0u (range (n + 2)) capacity r) ]
            absent name client "\\abc"
        for name, patch in oddNames do
            surrounded name [ (fun () -> submitPatched patch ring 0u (range 2) capacity (openRequest "\\abc")) ]
            for path in [ "\\a"; "\\ab"; "\\abc" ] do absent name client path
        for volume in [ 1u; 4u; 0x80000000u; 0xFFFFFFFFu ] do
            let name = sprintf "volume %u" volume
            surrounded name [ for n, r in four -> (fun () -> submit ring volume (range (n + 2)) capacity r) ]
            absent name client "\\abc"

        let limit = uint32 bytes
        let first = uint32 bulkStart
        let ranges =
            [ 0u, 16u
              uint32 completeRingAt, 128u
              first - 1u, 16u
              first - 16u, 16u
              limit - 15u, 16u
              limit, 1u
              limit + 1u, 0u
              0xFFFFFFFFu, 2u
              0xFFFFFFF0u, 16u
              first, limit - first + 1u
              first, 0x80000000u
              first, 0xFFFFFFFFu ]
        let either = [ { read with Length = 0x7FFFFFFFu }; request opFlush handle ]
        for bulk, size in ranges do
            surrounded (sprintf "range of %u at %u" size bulk)
                [ for r in either -> (fun () -> submitHeader [] ring 0u bulk size r) ]

        // Ranges may touch the end, and a call without payload needs none.
        submitHeader [] ring 0u (limit - 16u) 16u { read with Length = 16u }
        submitHeader [] ring 0u limit 0u (request opFlush handle)
        // A reply which does not fit keeps its fixed fields, and has no payload.
        submitHeader [] ring 0u limit 0u (request opQuery handle)
        ringUp "ranges at the end" ring
        consumeRead "last bytes of the window" (Array.sub guard 0 16) ring
        consumeStatus "empty range" 0u ring |> ignore
        let cut = consumeStatus "reply overflow" bufferOverflow ring
        equal "reply overflow, fields" (0u, uint64 guard.Length, 0) (cut.Information, cut.Size, cut.Data.Length)

        // A large range does not raise the limits of calls which move no file data,
        // nor that of any name.
        let large = newRing 262144 [| client |]
        let send (fields: (int * uint32) list) (r: Request) = submitHeader fields large 0u first 70000u r
        send [ atDataBytes, 65536u ] (request opFlush handle)
        send [ atDataBytes, 65537u ] (request opFlush handle)
        send [ atNameBytes, 65538u; atDataBytes, 2u ] overwrite
        ringUp "call limits" large
        consumeStatus "most call data" 0u large |> ignore
        consumeRefused "call data over" invalidParameter large
        consumeRefused "name over" invalidParameter large
        expectFile "call limits" client handle guard)

/// The bulk area bounds the work of one doorbell, and the disk that of all of them.
let ringQuotas () =
    withVolume "quotas" (fun _ client ->
        let handle = openFile "quotas" client "\\fill" fileCreated
        let guard = pattern 81 500
        let other = openFile "quotas" client "\\guard" fileCreated
        write "quotas" client other 0 guard

        let small = newRing 131072 [| client |]
        let whole = 131072 - bulkStart
        let flushIn (size: int) = submit small 0u bulkStart size (request opFlush other)
        for size in [ whole / 2; whole / 2; whole / 2; 1; 0 ] do flushIn size
        ringUp "overlapping ranges" small
        consumeStatus "first half" 0u small |> ignore
        consumeStatus "second half" 0u small |> ignore
        consumeRefused "third half" invalidParameter small
        consumeRefused "one byte over" invalidParameter small
        consumeStatus "no bytes over" 0u small |> ignore
        flushIn whole
        ringUp "next doorbell" small
        consumeStatus "whole area again" 0u small |> ignore

        // More than the device holds. The error comes late, but none of it is kept.
        let ring = newRing 1048576 [| client |]
        let data = noise 82 614400
        let overfull name (r: Request) =
            let before = space (name + ", before") client
            submit ring 0u bulkStart data.Length r
            submit ring 0u (bulkStart + data.Length) 500 (readRequest other 0 500)
            ringUp name ring
            consumeRefused name diskFull ring
            consumeRead (name + ", other file") guard ring
            equal (name + ", space") before (space (name + ", after") client)
        overfull "overfull write" (writeRequest handle 0 data)
        expectSize "overfull write" client handle 0

        // What fits is written as usual, and survives the next refusal.
        let part = Array.sub data 0 65536
        submit ring 0u bulkStart part.Length (writeRequest handle 0 part)
        ringUp "after overfull" ring
        consumeMoved "after overfull" part.Length ring |> ignore
        overfull "overfull append" { writeRequest handle 0 data with Offset = UInt64.MaxValue }
        overfull "overfull overwrite" (writeRequest handle 100 data)
        expectFile "after overfull" client handle part)

/// Two volumes behind one window, each a client of its own.
let ringVolumes () =
    withVolume "volumes" (fun volume setup ->
        for path in [ "\\W"; "\\D" ] do
            let made = succeed path setup { openRequest path with Options = 1u }
            closeFile path setup made.Handle
        let root (path: string) : NtFileService.Volume * byte[] = volume.Service, Encoding.Unicode.GetBytes path
        let granted (generation: uint64) (live: unit -> bool) (roots: (NtFileService.Volume * byte[])[]) =
            let result = NtFileWire.grantVolumes false roots 9UL generation live
            match result with
            | Some clients -> volume.Clients.AddRange clients
            | None -> ()
            result
        let always () = true
        let refusals : (string * (NtFileService.Volume * byte[])[]) list =
            [ "no volumes", [||]
              "five volumes", Array.create 5 (root "\\W")
              "a missing root", [| root "\\W"; root "\\missing" |] ]
        for name, roots in refusals do
            equal name true (Option.isNone (granted 1UL always roots))
        let pair name generation live : NtFileService.Client[] =
            match granted generation live [| root "\\W"; root "\\D" |] with
            | Some clients -> clients
            | None -> failwithf "%s: grant failed" name

        let members = pair "first" 1UL always
        let inW = noise 91 300
        let inD = noise 92 300
        let w = openFile "W" members.[0] "\\same" fileCreated
        let d = openFile "D" members.[1] "\\same" fileCreated
        write "W" members.[0] w 0 inW
        write "D" members.[1] d 0 inD

        let handles = newRing 131072 members
        let slot n = bulkStart + n * 1024
        let bad : (string * uint32 * Request) list =
            [ "unknown handle", 0u, readRequest 0x7FFFFFFFFFFFFFF0UL 0 300
              "D's handle in W", 0u, readRequest d 0 300
              "W's handle in D", 1u, readRequest w 0 300
              "write", 1u, writeRequest w 0 [| 0xEEuy |]
              "set end of file", 1u, request opSetEof w
              "close", 1u, request opClose w
              "relative open", 1u, { openRequest "child" with Related = w } ]
        submit handles 0u (slot 0) 1024 (readRequest w 0 300)
        for n, (_, index, r) in List.indexed bad do submit handles index (slot (n + 2)) 1024 r
        submit handles 1u (slot 1) 1024 (readRequest d 0 300)
        ringUp "handles" handles
        consumeRead "W" inW handles
        for name, _, _ in bad do consumeRefused name invalidHandle handles
        consumeRead "D" inD handles

        // W is revoked while the payload of its write is copied, so before dispatch.
        // Nothing is written, and D goes on in the same doorbell.
        let plain = newRing 262144 members
        let data = noise 93 131072
        let revoking : NtFileWire.Window =
            { plain.Window with
                Fetch = fun at count ->
                    if count = data.Length then NtFileService.revoke members.[0]
                    plain.Window.Fetch at count }
        let ring = { plain with Window = revoking }
        let after = bulkStart + data.Length
        submit ring 0u bulkStart data.Length (writeRequest w 0 data)
        submit ring 0u after 1024 (readRequest w 0 300)
        submit ring 0u (after + 1024) 1024 (openRequest "\\late")
        submit ring 1u (after + 2048) 1024 (readRequest d 0 300)
        ringUp "revocation" ring
        consumeRefused "revoked before dispatch" volumeDismounted ring
        consumeRefused "read after revocation" volumeDismounted ring
        consumeRefused "open after revocation" volumeDismounted ring
        consumeRead "D after W's revocation" inD ring
        let kept = openFile "kept" setup "\\W\\same" fileOpened
        expectFile "kept" setup kept inW
        absent "after revocation" setup "\\W\\late"

        // A new generation inherits no handle, and ends when its holder does.
        let live = ref true
        let next = pair "second" 2UL (fun () -> live.Value)
        let ring = newRing 131072 next
        let own = openFile "second" next.[1] "\\same" fileOpened
        submit ring 0u (slot 0) 1024 (readRequest w 0 300)
        submit ring 1u (slot 1) 1024 (readRequest d 0 300)
        submit ring 1u (slot 2) 1024 (readRequest own 0 300)
        ringUp "second generation" ring
        consumeRefused "inherited W handle" invalidHandle ring
        consumeRefused "inherited D handle" invalidHandle ring
        consumeRead "second generation" inD ring
        live.Value <- false
        submit ring 0u (slot 0) 1024 (openRequest "\\late")
        submit ring 1u (slot 1) 1024 (readRequest own 0 300)
        ringUp "holder is gone" ring
        consumeRefused "holder is gone, W" volumeDismounted ring
        consumeRefused "holder is gone, D" volumeDismounted ring
        expectFile "first generation's D" members.[1] d inD)

/// Once the service has ended, no call reaches the volume, not even one already taken.
let ringEnd () =
    withVolume "end" (fun _ client ->
        // True for so many looks, and never again. serve looks once at the start, then
        // before the dispatch of each call and after it.
        let liveFor (looks: int) : unit -> bool =
            let left = ref looks
            fun () ->
                left.Value <- left.Value - 1
                left.Value >= 0
        let handle = openFile "end" client "\\end" fileCreated

        let ring = ringFrom 0u 131072 [| client |] (liveFor 0)
        submit ring 0u bulkStart 16 (writeRequest handle 0 [| 1uy |])
        equal "ended before" false (doorbell ring)
        equal "ended before, calls taken" 0u (get32 ring.Memory submitHeadAt)
        expectSize "ended before" client handle 0

        let ring = ringFrom 0u 131072 [| client |] (liveFor 2)
        submit ring 0u bulkStart 16 (writeRequest handle 0 [| 1uy |])
        submit ring 0u (bulkStart + 16) 16 (writeRequest handle 0 [| 2uy; 2uy |])
        equal "ended between calls" false (doorbell ring)
        equal "ended between calls, calls taken" 1u (get32 ring.Memory submitHeadAt)
        equal "ended between calls, completions" 1u (get32 ring.Memory completeTailAt)
        consumeMoved "ended between calls" 1 ring |> ignore
        expectFile "ended between calls" client handle [| 1uy |]

        let ring = ringFrom 0u 262144 [| client |] (liveFor 1)
        let data = noise 95 131072
        submit ring 0u bulkStart data.Length (writeRequest handle 0 data)
        equal "ended before dispatch" false (doorbell ring)
        equal "ended before dispatch, completions" 1u (get32 ring.Memory completeTailAt)
        consumeRefused "ended before dispatch" volumeDismounted ring
        expectFile "ended before dispatch" client handle [| 1uy |])

/// Two processes with one file object. The process id in Related must reach the
/// service whole, on both transports, for every call which locks concern.
let processLocks () =
    withVolume "process locks" (fun _ client ->
        let opUnlock, opPoll, opZero = 20u, 24u, 30u
        let rangeNotLocked = 0xC000007Eu
        let ring = newRing 131072 [| client |]
        let contents = pattern 63 64
        let handle = openFile "process locks" client "\\locked" fileCreated
        write "process locks" client handle 0 contents

        // Creation, at 56, is the length of a range.
        let ranged op (length: uint32) (r: Request) = { r with Op = op }, [ 56, length ]
        let lock options = ranged opLock 8u { request opLock handle with Options = options }
        let unlock = ranged opUnlock 8u (request opUnlock handle)
        let zero = ranged opZero 1u (request opZero handle)
        let read = readRequest handle 0 8, []
        let overwrite = writeRequest handle 0 [| contents.[0] |], []

        let byFrame name (r: Request) (fields: (int * uint32) list) : uint32 * uint64 * byte[] =
            let frame = patched fields r
            let reply = transact name client frame
            reply.Status, get64 frame 24, reply.Data
        let byRing name (r: Request) (fields: (int * uint32) list) : uint32 * uint64 * byte[] =
            // Where the completion will be, which has the ticket.
            let at = completeRingAt + int (ring.Head % ringEntries) * payloadStart
            submitPatched fields ring 0u bulkStart 1024 r
            ringUp name ring
            let reply = consume name ring
            reply.Status, get64 ring.Memory (at + 24), reply.Data

        for transport, call in [ "frame", byFrame; "ring", byRing ] do
            let ask what (user: uint64) (r: Request, fields: (int * uint32) list) =
                call (sprintf "%s, %s" transport what) { r with Related = user } fields
            let expect what (status: uint32) user r =
                let (found, _, _) = ask what user r
                equal (sprintf "%s, %s, status" transport what) status found
            // Each differs from the owner in one half only.
            let owner = 0x0000000100001234UL
            let others = [ 0x0000000100005678UL; 0x0000000200001234UL; 0UL ]
            expect "lock" 0u owner (lock 3u)
            for other in others do
                expect "other reads" lockConflict other read
                expect "other writes" lockConflict other overwrite
                expect "other zeroes" lockConflict other zero
                expect "other unlocks" rangeNotLocked other unlock
            let (status, _, data) = ask "owner reads" owner read
            equal (transport + ", owner reads, status") 0u status
            equalBytes (transport + ", owner reads") (Array.sub contents 0 8) data
            expect "owner zeroes" 0u owner zero
            expect "owner writes" 0u owner overwrite

            // Handed over to another process by the same handle. Related of the poll is
            // the ticket.
            let next = others.Head
            let (status, ticket, _) = ask "wait" next (lock 2u)
            equal (transport + ", wait, status") 0x103u status
            expect "poll" 0x103u ticket (request opPoll handle, [])
            expect "owner unlocks" 0u owner unlock
            expect "handed over" 0u ticket (request opPoll handle, [])
            expect "old owner reads" lockConflict owner read
            expect "new owner reads" 0u next read
            expect "new owner unlocks" 0u next unlock
            expectFile transport client handle contents)

/// The consumer's own throughput over a RAM disk. It asserts bytes and calls, never
/// times. A native guest hands off once for each serve call counted here.
let ringBenchmark () =
    withVolume "benchmark" (fun _ client ->
        let ring = newRing 524288 [| client |]
        let handle = openFile "benchmark" client "\\bench" fileCreated
        let length = 131072
        let back = bulkStart + length
        let data = [| noise 96 length; noise 97 length |]
        let writing = System.Diagnostics.Stopwatch ()
        let reading = System.Diagnostics.Stopwatch ()
        // Only the doorbell is timed.
        let ringTimed (watch: System.Diagnostics.Stopwatch) =
            watch.Start ()
            let served = doorbell ring
            watch.Stop ()
            equal "benchmark, doorbell" true served
        let round (n: int) =
            let part = data.[n % 2]
            submit ring 0u bulkStart length (writeRequest handle 0 part)
            ringTimed writing
            consumeMoved "benchmark, write" length ring |> ignore
            submit ring 0u back length (readRequest handle 0 length)
            ringTimed reading
            let reply = consumeMoved "benchmark, read" length ring
            if not (sameBytes part reply.Data) then equalBytes "benchmark, read" part reply.Data

        for n in 0 .. 7 do round n
        writing.Reset ()
        reading.Reset ()
        let before = ring.Serves
        let rounds = 16
        for n in 0 .. rounds - 1 do round n
        let serves = ring.Serves - before
        equal "benchmark, serve calls" (2 * rounds) serves
        let bytes = rounds * length
        let report (what: string) (watch: System.Diagnostics.Stopwatch) =
            let seconds = watch.Elapsed.TotalSeconds
            let speed = float bytes / 1048576.0 / seconds
            printfn "  ring %s: %d bytes in %.2f ms, %.1f MiB/s, %d serve calls" what bytes (seconds * 1000.0) speed rounds
        report "write" writing
        report "read" reading
        printfn "  ring total: %d bytes, %d serve calls, %d bytes each" (2 * bytes) serves length)

run "blank, formatted and unreadable volumes" provisioning
run "full frames across a cold mount" persistence
run "volume space" volumeSpace
run "no stale bytes in replies" staleBytes
run "malformed frames" malformed
run "allocation without growth" allocation
run "clients are isolated and revocable" isolation
run "exit and reset revoke both devices" revocation
run "ring layout" ringAbi
run "ring bulk transfers and paging" ringBulk
run "ring transfers of 2 MiB are single transactions" ringWhole
run "ring wrap and slot reuse" ringWrap
run "ring indices out of range" ringIndices
run "malformed ring calls" ringMalformed
run "ring and disk quotas" ringQuotas
run "ring volumes are isolated and revocable" ringVolumes
run "ring service ends before and between calls" ringEnd
run "locks of processes sharing a file object" processLocks
run "ring benchmark" ringBenchmark

printfn "nt file wire: all PASS"
