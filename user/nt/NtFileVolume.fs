module NtFileVolume

// Mounts one CowFs volume as an NT file volume. The device belongs to the caller
// and stays open. Only the caller knows whether a volume was just provisioned, so
// a blank or damaged device is never taken as a reason to format it.
//
// A profile keeps four private subtrees in one CowFs root: W, D, P and Hives. Each
// is granted separately, and nothing ever grants the root which holds them. The
// layout belongs to a CowFs root, so every snapshot and branch carries its own.

let private openCow (device: BlockClient.Device) (fresh: bool) : CowFs.Volume option =
    // CowFs can open read-only media, but an NT volume must be writable.
    if not device.Writable then None
    else
        match (if fresh then CowFs.format device else CowFs.openVolume device) with
        | VfsScope.Err _ -> None
        | VfsScope.Ok cow -> Some cow

/// Pass fresh only for a volume the caller has just provisioned, zeroed, or for a
/// blank volatile device. CowFs.format itself refuses media which is not blank or
/// cannot be read. Otherwise the device must already hold a CowFs volume: anything
/// else, even a blank device, fails and is left as it was. now returns NT time:
/// 100 ns ticks since 1601. The caller owns the result, and must call the closure
/// once every client has been revoked. This is the bare root, without a layout.
let mount (device: BlockClient.Device) (fresh: bool) (now: unit -> uint64) : (NtFileService.Volume * (unit -> unit)) option =
    match openCow device fresh with
    | None -> None
    | Some cow ->
        match NtFileService.mount cow now with
        | Ok volume -> Some (volume, fun () -> CowFs.close cow)
        | Error _ ->
            CowFs.close cow
            None

// ---------------------------------------------------------------------------
// Layout
// ---------------------------------------------------------------------------

// Stored with exactly this spelling, which host tools match by case. The first
// one receives whatever an older volume kept in its root.
let private rootNames : string[] = [| "W"; "D"; "P"; "Hives" |]

// CowFs metadata on the root directory. No NT request can name a tag. The value is
// "NTROOTS" and the version of the layout.
[<Literal>]
let private LayoutTag = 0x50
let private layoutMark : byte[] = [| 78uy; 84uy; 82uy; 79uy; 79uy; 84uy; 83uy; 1uy |]

// All that NtFileService stores on a directory: its BasicTag and EaTag.
let private directoryTags : int[] = [| 0x4E; 0x4F |]

// One CowFs extent, so that a copy never takes more pages than its source.
[<Literal>]
let private CopyBytes = 4056

// A transaction stays on the heap until it commits, and copies are the only part of
// a migration whose size a client chose freely.
[<Literal>]
let private MaxCopied = 1048576L

let private wide (name: string) : byte[] =
    let units = Array.zeroCreate<byte> (2 * name.Length)
    for i = 0 to name.Length - 1 do units.[2 * i] <- byte (int name.[i])
    units

let private andThen (next: 'a -> Result<'b, VfsScope.ScopeError>) (r: Result<'a, VfsScope.ScopeError>)
    : Result<'b, VfsScope.ScopeError> =
    match r with
    | Ok x -> next x
    | Error e -> Error e

let private each (items: 'a[]) (action: 'a -> Result<unit, VfsScope.ScopeError>) : Result<unit, VfsScope.ScopeError> =
    let mutable problem : VfsScope.ScopeError option = None
    let mutable i = 0
    while i < items.Length && problem.IsNone do
        match action items.[i] with
        | Error e -> problem <- Some e
        | Ok () -> i <- i + 1
    match problem with
    | Some e -> Error e
    | None -> Ok ()

let private isZero (bytes: byte[]) : bool =
    let mutable i = 0
    while i < bytes.Length && bytes.[i] = 0uy do i <- i + 1
    i = bytes.Length

// The root holds the four directories and nothing else.
let private checkLayout (tx: CowFs.Tx) : Result<unit, VfsScope.ScopeError> =
    CowFs.entries tx CowFs.rootId
    |> andThen (fun (found: CowFs.Entry[]) ->
        if found.Length <> rootNames.Length then Error VfsScope.BackendError
        else
            each rootNames (fun name ->
                let expected = wide name
                match CowFs.lookupEntry tx CowFs.rootId expected NtFileNames.fold with
                | Error e -> Error e
                | Ok (Some entry) when entry.Info.Directory && NtFileNames.same entry.Name expected -> Ok ()
                | Ok _ -> Error VfsScope.BackendError))

// A name which none of count entries has: one of count + 1 candidates is free.
let private unusedName (tx: CowFs.Tx) (count: int) : Result<byte[], VfsScope.ScopeError> =
    let mutable result : Result<byte[], VfsScope.ScopeError> = Error VfsScope.BackendError
    let mutable searching = true
    let mutable i = 0
    while searching && i <= count do
        // "$" and eight letters from A to P. Folding does not change them.
        let name = Array.zeroCreate<byte> 18
        name.[0] <- 36uy
        for n = 0 to 7 do name.[2 + 2 * n] <- byte (65 + ((i >>> (4 * n)) &&& 15))
        match CowFs.lookupEntry tx CowFs.rootId name NtFileNames.fold with
        | Error e ->
            result <- Error e
            searching <- false
        | Ok None ->
            result <- Ok name
            searching <- false
        | Ok (Some _) -> i <- i + 1
    result

let private copyData (tx: CowFs.Tx) (source: CowFs.StreamInfo) (target: int64) : Result<unit, VfsScope.ScopeError> =
    let mutable problem : VfsScope.ScopeError option = None
    let mutable offset = 0L
    while problem.IsNone && offset < source.Length do
        match CowFs.readStream tx source.Id offset CopyBytes with
        | Error e -> problem <- Some e
        | Ok bytes when bytes.Length = 0 -> problem <- Some VfsScope.BackendError
        | Ok bytes ->
            // Leave holes as holes.
            if not (isZero bytes) then
                match CowFs.writeStream tx target offset bytes with
                | Error e -> problem <- Some e
                | Ok () -> ()
            offset <- offset + int64 bytes.Length
    match problem with
    | Some e -> Error e
    | None -> CowFs.resizeStream tx target source.Length

// Whether the lengths of all streams together are within MaxCopied.
let private canCopy (found: CowFs.StreamInfo[]) : bool =
    let mutable left = MaxCopied
    for i = 0 to found.Length - 1 do
        let length : int64 = found.[i].Length
        // Once negative it stays so, without wrapping.
        if left >= 0L then left <- left - length
    left >= 0L

// Named streams of the root directory. CowFs cannot give a stream another owner, so
// copy them. If they are too long, refuse, which leaves the volume as it was.
let private moveStreams (tx: CowFs.Tx) (home: int64) : Result<unit, VfsScope.ScopeError> =
    CowFs.streams tx CowFs.rootId
    |> andThen (fun (found: CowFs.StreamInfo[]) ->
        if not (canCopy found) then Error VfsScope.EntryLimitExceeded
        else
            each found (fun (source: CowFs.StreamInfo) ->
                CowFs.createStream tx home source.Name NtFileNames.fold
                |> andThen (fun (target: CowFs.StreamInfo) -> copyData tx source target.Id)
                |> andThen (fun () -> CowFs.unlinkStream tx CowFs.rootId source.Name NtFileNames.fold)))

let private moveTags (tx: CowFs.Tx) (home: int64) : Result<unit, VfsScope.ScopeError> =
    each directoryTags (fun tag ->
        match CowFs.getMeta tx CowFs.rootId tag with
        | Error e -> Error e
        | Ok None -> Ok ()
        | Ok (Some value) ->
            CowFs.setMeta tx home tag (Some value)
            |> andThen (fun () -> CowFs.setMeta tx CowFs.rootId tag None))

// Everything in the root becomes the contents of W, even entries which are called
// W, D, P or Hives themselves. Moving entries keeps object ids, and so hard links.
// W is built under a spare name, since its own may be taken until the root is empty.
let private migrate (tx: CowFs.Tx) : Result<unit, VfsScope.ScopeError> =
    let root = CowFs.rootId
    CowFs.entries tx root
    |> andThen (fun (found: CowFs.Entry[]) ->
        unusedName tx found.Length
        |> andThen (fun spare ->
            CowFs.createObject tx root spare NtFileNames.fold true
            |> andThen (fun (home: CowFs.ObjectInfo) ->
                each found (fun (entry: CowFs.Entry) ->
                    CowFs.moveEntry tx root entry.Name home.Id entry.Name NtFileNames.fold false)
                |> andThen (fun () -> moveStreams tx home.Id)
                |> andThen (fun () -> moveTags tx home.Id))
            |> andThen (fun () -> CowFs.moveEntry tx root spare root (wide rootNames.[0]) NtFileNames.fold false)))
    |> andThen (fun () ->
        each (Array.sub rootNames 1 (rootNames.Length - 1)) (fun name ->
            match CowFs.createObject tx root (wide name) NtFileNames.fold true with
            | Error e -> Error e
            | Ok _ -> Ok ()))
    |> andThen (fun () -> checkLayout tx)
    |> andThen (fun () -> CowFs.setMeta tx root LayoutTag (Some layoutMark))

// Whether the layout is there. A marker which is not ours, or one without its four
// directories, is an error and never a reason to migrate.
let private hasLayout (tx: CowFs.Tx) : Result<bool, VfsScope.ScopeError> =
    match CowFs.getMeta tx CowFs.rootId LayoutTag with
    | Error e -> Error e
    | Ok None -> Ok false
    | Ok (Some mark) when NtFileNames.same mark layoutMark ->
        checkLayout tx |> andThen (fun () -> Ok true)
    | Ok (Some _) -> Error VfsScope.BackendError

// An existing layout is only read, so that a snapshot can be mounted too.
let private ensureLayout (view: CowFs.Volume) : Result<unit, VfsScope.ScopeError> =
    CowFs.atomic view false hasLayout
    |> andThen (fun present -> if present then Ok () else CowFs.atomic view true migrate)

// The service refuses a subtree with a file that is also linked from outside. Ask it
// now, so that such a volume fails to mount rather than when its worker starts.
let private isSelfContained (volume: NtFileService.Volume) (root: byte[]) : bool =
    match NtFileService.grant volume 1UL 1UL (fun () -> true) root 0x80u with
    | Ok client ->
        NtFileService.revoke client
        true
    | Error _ -> false

/// The four roots of a CowFs volume, snapshot or branch, in the order W, D, P, Hives:
/// one shared service volume, and the path to pass to NtFileService.grant for each.
/// A view without the layout is first migrated, in one transaction. A snapshot must
/// already have the layout, and its files can only be read. On None nothing has been
/// changed, except that a completed migration stays. The view belongs to the caller.
let mountRoots (view: CowFs.Volume) (now: unit -> uint64) : (NtFileService.Volume * byte[])[] option =
    match ensureLayout view with
    | Error _ -> None
    | Ok () ->
        match NtFileService.mount view now with
        | Error _ -> None
        | Ok volume ->
            let mutable contained = true
            for i = 0 to rootNames.Length - 1 do
                if contained then contained <- isSelfContained volume (wide rootNames.[i])
            if contained then Some (Array.init rootNames.Length (fun i -> (volume, wide rootNames.[i]))) else None

/// As mount, but with the profile layout: see mountRoots.
let mountProfile (device: BlockClient.Device) (fresh: bool) (now: unit -> uint64)
    : ((NtFileService.Volume * byte[])[] * (unit -> unit)) option =
    match openCow device fresh with
    | None -> None
    | Some cow ->
        match mountRoots cow now with
        | Some roots -> Some (roots, fun () -> CowFs.close cow)
        | None ->
            CowFs.close cow
            None

// ---------------------------------------------------------------------------
// The tail of a desktop disk
// ---------------------------------------------------------------------------
//
//   legacy sectors | CowFs blocks of 4 KiB | trailer sector
//
// The trailer is the last sector of the disk: "RBTNTFS1", then as little endian
// u64 the number of legacy sectors and of CowFs blocks, then zeros. Only the legacy
// sectors may ever be shown to a guest.

[<Literal>]
let private SectorBytes = 512
[<Literal>]
let private BlockBytes = 4096
[<Literal>]
let private BlockSectors = 8L
[<Literal>]
let private DesktopSectors = 33793L
[<Literal>]
let private DesktopBlocks = 4096L
// A game disk adds its profile, and after that its installation.
[<Literal>]
let private GameSectors = 295937L // 33793 + 262144
[<Literal>]
let private GameBlocks = 49152L

let private trailerMagic : byte[] = [| 82uy; 66uy; 84uy; 78uy; 84uy; 70uy; 83uy; 49uy |]

let private get64 (b: byte[]) (at: int) : int64 =
    let mutable n = 0L
    for i = 7 downto 0 do n <- (n <<< 8) ||| int64 b.[at + i]
    n

/// The legacy sectors and CowFs blocks of a disk with this many sectors and this
/// trailer. None unless they are one of the two known shapes and fill it exactly.
let tailLayout (sectors: int64) (trailer: byte[]) : (int64 * int64) option =
    if trailer.Length <> SectorBytes then None
    else
        let mutable ok = true
        for i = 0 to trailerMagic.Length - 1 do
            if trailer.[i] <> trailerMagic.[i] then ok <- false
        for i = 24 to SectorBytes - 1 do
            if trailer.[i] <> 0uy then ok <- false
        // A value with its top bit set is negative, so it matches neither shape.
        let legacy = get64 trailer 8
        let blocks = get64 trailer 16
        let known =
            (blocks = DesktopBlocks && legacy = DesktopSectors) ||
            (blocks = GameBlocks && legacy >= GameSectors)
        // Subtract from the size, so that no sum can wrap.
        if ok && known && sectors > 0L && sectors - 1L - blocks * BlockSectors = legacy then Some (legacy, blocks)
        else None

/// A disk of 512-byte sectors. Load and Store move a whole array, of one sector or
/// one 4 KiB block, in a single transfer.
type SectorDisk = {
    Sectors: int64
    Load: int64 -> byte[] -> bool
    Store: int64 -> byte[] -> bool
    Sync: unit -> bool
}

type private Latch = { mutable Open: bool }

let private finished (ok: bool) : Result<unit, BlockClient.BlockError> =
    if ok then Ok () else Error BlockClient.IoError

let private tailDevice (disk: SectorDisk) (first: int64) (blocks: int64) (latch: Latch) : BlockClient.Device =
    let check (block: int64) (data: byte[]) : BlockClient.BlockError option =
        if not latch.Open then Some BlockClient.Revoked
        elif data.Length <> BlockBytes then Some BlockClient.InvalidArg
        elif block < 0L || block >= blocks then Some BlockClient.OutOfBounds
        else None
    { Capacity = blocks
      BlockSize = BlockBytes
      Writable = true
      IsLive = fun () -> latch.Open
      Read = fun block data ->
          match check block data with
          | Some error -> Error error
          | None -> finished (disk.Load (first + block * BlockSectors) data)
      Write = fun block data ->
          match check block data with
          | Some error -> Error error
          | None -> finished (disk.Store (first + block * BlockSectors) data)
      Flush = fun () -> if latch.Open then finished (disk.Sync ()) else Error BlockClient.Revoked }

/// Mount the CowFs volume at the end of a disk, which must already be formatted.
/// Returns its roots, the number of legacy sectors before it, and its close, after
/// which the disk is not used again. The disk belongs to the caller.
let mountTail (disk: SectorDisk) (now: unit -> uint64)
    : ((NtFileService.Volume * byte[])[] * int64 * (unit -> unit)) option =
    let trailer = Array.zeroCreate<byte> SectorBytes
    if disk.Sectors < 1L || not (disk.Load (disk.Sectors - 1L) trailer) then None
    else
        match tailLayout disk.Sectors trailer with
        | None -> None
        | Some (legacy, blocks) ->
            let latch : Latch = { Open = true }
            match mountProfile (tailDevice disk legacy blocks latch) false now with
            | None ->
                latch.Open <- false
                None
            | Some (roots, close) ->
                let finish () =
                    close ()
                    latch.Open <- false
                Some (roots, legacy, finish)

#if !HOST_TEST
// Milliseconds from the NT epoch, 1601, to the Unix epoch, 1970.
[<Literal>]
let private UnixEpochMs = 11644473600000L

[<Literal>]
let private TicksPerMs = 10000L

let private once (action: unit -> unit) : unit -> unit =
    let latch : Latch = { Open = true }
    fun () ->
        if latch.Open then
            latch.Open <- false
            action ()

/// Serve the four roots of a CowFs volume, snapshot or branch to one worker. close is
/// consumed: it runs exactly once, before this returns None or when the service
/// retires. It should close the view. live must hold until the service is unbound.
/// wallClock is Unix time at boot in milliseconds, as in Clock/1.
let bindRoot (wallClock: int64) (view: CowFs.Volume) (live: unit -> bool) (close: unit -> unit)
    : (NtFileWire.Service * NtFileWire.Grant) option =
    let now () : uint64 = uint64 ((UnixEpochMs + wallClock + int64 (nowMs ())) * TicksPerMs)
    let cleanup = once close
    match mountRoots view now with
    | None ->
        cleanup ()
        None
    | Some roots ->
        match NtFileWire.bindVolumes roots live cleanup with
        | Some bound -> Some bound
        | None ->
            // The service never took ownership.
            cleanup ()
            None

/// bindRoot for the primary root of a device. The service closes the volume when it
/// retires. Unbind it before ending the device's lease: delete-on-close files can be
/// deleted only while the device is live.
let bind (wallClock: int64) (device: BlockClient.Device) (fresh: bool) : (NtFileWire.Service * NtFileWire.Grant) option =
    match openCow device fresh with
    | None -> None
    | Some cow -> bindRoot wallClock cow device.IsLive (fun () -> CowFs.close cow)

// ---- direct mounts ----------------------------------------------------------

// Volatile blocks live in IPC buffers, not on this heap: the client decides how much
// is written, and a heap which cannot grow is fatal. A failed buffer allocation only
// fails the write.
[<Literal>]
let private RamChunkBlocks = 32

type private Ram = { Chunks: int[]; Power: Latch }

// Memory of a block, or null if its chunk was never written.
let private ramBlock (ram: Ram) (block: int) : KPtr =
    let chunk = ram.Chunks.[block / RamChunkBlocks]
    let start = if chunk = 0 then kptrNull else bufAddrPtr chunk
    if kIsNull start then kptrNull
    else kAdd start ((block % RamChunkBlocks) * BlockBytes * 1<bytes>)

let private addRamChunk (ram: Ram) (block: int) : bool =
    let bytes = RamChunkBlocks * BlockBytes
    let chunk = bufAllocTry bytes
    let start = if chunk = 0 then kptrNull else bufAddrPtr chunk
    if kIsNull start then
        if chunk <> 0 then bufRelease chunk
        false
    else
        kZero start (bytes * 1<bytes>)
        ram.Chunks.[block / RamChunkBlocks] <- chunk
        true

let private loadBytes (source: KPtr) (data: byte[]) : unit =
    for i = 0 to data.Length - 1 do data.[i] <- byte (kRd8 source (i * 1<bytes>))

let private ramDevice (ram: Ram) : BlockClient.Device =
    let check (block: int64) (data: byte[]) : BlockClient.BlockError option =
        if not ram.Power.Open then Some BlockClient.Revoked
        elif data.Length <> BlockBytes then Some BlockClient.InvalidArg
        elif block < 0L || block >= DesktopBlocks then Some BlockClient.OutOfBounds
        else None
    { Capacity = DesktopBlocks
      BlockSize = BlockBytes
      Writable = true
      IsLive = fun () -> ram.Power.Open
      Read = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              let at = ramBlock ram (int block)
              if kIsNull at then
                  for i = 0 to data.Length - 1 do data.[i] <- 0uy
              else loadBytes at data
              Ok ()
      Write = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              let number = int block
              if kIsNull (ramBlock ram number) && not (addRamChunk ram number) then Error BlockClient.IoError
              else
                  kCopyArrayBytes (ramBlock ram number) data 0 data.Length
                  Ok ()
      Flush = fun () -> if ram.Power.Open then Ok () else Error BlockClient.Revoked }

// Wipe before freeing.
let private freeBuffer (buf: int) (length: int) : unit =
    let start = bufAddrPtr buf
    if not (kIsNull start) then kZero start (length * 1<bytes>)
    bufRelease buf

let private closeRam (ram: Ram) : unit =
    if ram.Power.Open then
        ram.Power.Open <- false
        for i = 0 to ram.Chunks.Length - 1 do
            let chunk = ram.Chunks.[i]
            if chunk <> 0 then
                ram.Chunks.[i] <- 0
                freeBuffer chunk (RamChunkBlocks * BlockBytes)

let private mountRam (now: unit -> uint64) : ((NtFileService.Volume * byte[])[] * int64 * (unit -> unit)) option =
    let ram : Ram =
        { Chunks = Array.zeroCreate<int> (int DesktopBlocks / RamChunkBlocks); Power = { Open = true } }
    match mountProfile (ramDevice ram) true now with
    | None ->
        closeRam ram
        None
    | Some (roots, close) ->
        let finish () =
            close ()
            closeRam ram
        Some (roots, 0L, finish)

// Every transfer is one request, through a private buffer of one block.
let private portDisk (port: HvDiskPort) (stage: int) : SectorDisk =
    { Sectors = hvDiskCapacity port
      Load = fun sector data ->
          if hvDiskIo port HV_DISK_READ sector (data.Length / SectorBytes) stage then
              loadBytes (bufAddrPtr stage) data
              true
          else false
      Store = fun sector data ->
          kCopyArrayBytes (bufAddrPtr stage) data 0 data.Length
          hvDiskIo port HV_DISK_WRITE sector (data.Length / SectorBytes) stage
      Sync = fun () -> hvDiskIo port HV_DISK_FLUSH 0L 0 0 }

/// The roots for a launch which serves its own files, the number of legacy sectors
/// its guest may see, and the close. Without a disk the files are volatile, private
/// to this call, and there are no legacy sectors. A disk must already hold a formatted
/// volume at its end; it is never formatted here. Revoke every client before calling
/// close, and call close while the port still works. The port must stay with this
/// process, which must not use it for anything else during a file call.
let mountDesktop (diskPort: HvDiskPort option) (now: unit -> uint64)
    : ((NtFileService.Volume * byte[])[] * int64 * (unit -> unit)) option =
    match diskPort with
    | None -> mountRam now
    | Some port ->
        let stage = bufAllocTry BlockBytes
        if stage = 0 then None
        elif bufIsContig stage <> 1 || kIsNull (bufAddrPtr stage) then
            bufRelease stage
            None
        else
            match mountTail (portDisk port stage) now with
            | None ->
                freeBuffer stage BlockBytes
                None
            | Some (roots, legacy, close) ->
                let finish () =
                    close ()
                    freeBuffer stage BlockBytes
                Some (roots, legacy, once finish)
#endif
