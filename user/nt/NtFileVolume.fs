module NtFileVolume

// Mounts one CowFs volume as an NT file volume. The device belongs to the caller
// and stays open. Only the caller knows whether a volume was just provisioned, so
// a blank or damaged device is never taken as a reason to format it.
//
// A profile keeps four private subtrees in one CowFs root: W, D, P and Hives. Each
// is granted separately, and nothing ever grants the root which holds them. The
// layout belongs to a CowFs root, so every snapshot and branch carries its own.
//
// A machine is one CowFs root shared by several applications. There the same four
// subtrees are in Apps/<application>, one set for each. The root also holds the
// applications' disk files, so it is not granted either. A root has one of the two
// layouts for good: its marker makes the functions for the other refuse it.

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
let private subRootNames : string[] = [| "D"; "P"; "Hives" |]

// CowFs metadata on the root directory. No NT request can name a tag. The value is
// "NTROOTS" and the version of the layout.
[<Literal>]
let private LayoutTag = 0x50
let private layoutMark : byte[] = [| 78uy; 84uy; 82uy; 79uy; 79uy; 84uy; 83uy; 1uy |]

// "NTAPPS", zero and the version: the same tag, on the root of a machine. Each
// application's directory in Apps has layoutMark.
let private machineMark : byte[] = [| 78uy; 84uy; 65uy; 80uy; 80uy; 83uy; 0uy; 1uy |]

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

// The directory holds the four directories and nothing else.
let private checkLayout (tx: CowFs.Tx) (dir: int64) : Result<unit, VfsScope.ScopeError> =
    CowFs.entries tx dir
    |> andThen (fun (found: CowFs.Entry[]) ->
        if found.Length <> rootNames.Length then Error VfsScope.BackendError
        else
            each rootNames (fun name ->
                let expected = wide name
                match CowFs.lookupEntry tx dir expected NtFileNames.fold with
                | Error e -> Error e
                | Ok (Some entry) when entry.Info.Directory && NtFileNames.same entry.Name expected -> Ok ()
                | Ok _ -> Error VfsScope.BackendError))

// A name which none of the count entries of dir has: one of count + 1 candidates is free.
let private unusedName (tx: CowFs.Tx) (dir: int64) (count: int) : Result<byte[], VfsScope.ScopeError> =
    let mutable result : Result<byte[], VfsScope.ScopeError> = Error VfsScope.BackendError
    let mutable searching = true
    let mutable i = 0
    while searching && i <= count do
        // "$" and eight letters from A to P. Folding does not change them.
        let name = Array.zeroCreate<byte> 18
        name.[0] <- 36uy
        for n = 0 to 7 do name.[2 + 2 * n] <- byte (65 + ((i >>> (4 * n)) &&& 15))
        match CowFs.lookupEntry tx dir name NtFileNames.fold with
        | Error e ->
            result <- Error e
            searching <- false
        | Ok None ->
            result <- Ok name
            searching <- false
        | Ok (Some _) -> i <- i + 1
    result

let private exact (name: byte[]) : byte[] = name

// The path functions of CowFs, and its upgrade from version 1, index an entry by its
// exact name. NT looks it up by its folded name, and would not find it. Move it to
// the folded key, by way of a spare name, which is the same under both. The spelling
// stays. If the folded key is taken, this fails: two names would become one.
let private refoldEntry (tx: CowFs.Tx) (dir: int64) (count: int) (name: byte[]) : Result<unit, VfsScope.ScopeError> =
    if NtFileNames.same (NtFileNames.fold name) name then Ok ()
    else
        match CowFs.lookupEntry tx dir name exact with
        | Error e -> Error e
        | Ok None -> Ok ()
        | Ok (Some _) ->
            unusedName tx dir count
            |> andThen (fun spare ->
                CowFs.moveEntry tx dir name dir spare exact false
                |> andThen (fun () -> CowFs.moveEntry tx dir spare dir name NtFileNames.fold false))

// Every entry of the volume. Paths cannot make named streams.
let private refoldAll (tx: CowFs.Tx) : Result<unit, VfsScope.ScopeError> =
    let folders = ResizeArray<int64>()
    folders.Add CowFs.rootId
    let mutable result : Result<unit, VfsScope.ScopeError> = Ok ()
    let mutable walking = true
    while walking && folders.Count > 0 do
        let dir = folders.[folders.Count - 1]
        folders.RemoveAt (folders.Count - 1)
        result <-
            CowFs.entries tx dir
            |> andThen (fun (found: CowFs.Entry[]) ->
                each found (fun (entry: CowFs.Entry) ->
                    refoldEntry tx dir found.Length entry.Name
                    |> andThen (fun () -> if entry.Info.Directory then CowFs.parent tx entry.Info.Id else Ok dir)
                    |> andThen (fun (above: int64) ->
                        // A corrupt cycle would never end.
                        if above <> dir then Error VfsScope.BackendError
                        else
                            if entry.Info.Directory then folders.Add entry.Info.Id
                            Ok ())))
        match result with
        | Error _ -> walking <- false
        | Ok () -> ()
    result

let private createFolders (tx: CowFs.Tx) (dir: int64) (names: string[]) : Result<unit, VfsScope.ScopeError> =
    each names (fun name ->
        match CowFs.createObject tx dir (wide name) NtFileNames.fold true with
        | Error e -> Error e
        | Ok _ -> Ok ())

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
    // There is no marker to remove, but any edit first upgrades a version 1 root. That
    // must come before the walk, since version 1 has no index of its objects.
    CowFs.setMeta tx root LayoutTag None
    |> andThen (fun () -> refoldAll tx)
    |> andThen (fun () -> CowFs.entries tx root)
    |> andThen (fun (found: CowFs.Entry[]) ->
        unusedName tx root found.Length
        |> andThen (fun spare ->
            CowFs.createObject tx root spare NtFileNames.fold true
            |> andThen (fun (home: CowFs.ObjectInfo) ->
                each found (fun (entry: CowFs.Entry) ->
                    CowFs.moveEntry tx root entry.Name home.Id entry.Name NtFileNames.fold false)
                |> andThen (fun () -> moveStreams tx home.Id)
                |> andThen (fun () -> moveTags tx home.Id))
            |> andThen (fun () -> CowFs.moveEntry tx root spare root (wide rootNames.[0]) NtFileNames.fold false)))
    |> andThen (fun () -> createFolders tx root subRootNames)
    |> andThen (fun () -> checkLayout tx root)
    |> andThen (fun () -> CowFs.setMeta tx root LayoutTag (Some layoutMark))

// Whether the layout is there. A marker which is not ours, or one without its four
// directories, is an error and never a reason to migrate.
let private hasLayout (tx: CowFs.Tx) : Result<bool, VfsScope.ScopeError> =
    match CowFs.getMeta tx CowFs.rootId LayoutTag with
    | Error e -> Error e
    | Ok None -> Ok false
    | Ok (Some mark) when NtFileNames.same mark layoutMark ->
        checkLayout tx CowFs.rootId |> andThen (fun () -> Ok true)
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

// One shared volume with each of these paths, if every one can be granted.
let private grantable (volume: NtFileService.Volume) (paths: byte[][]) : (NtFileService.Volume * byte[])[] option =
    let mutable contained = true
    for i = 0 to paths.Length - 1 do
        if contained then contained <- isSelfContained volume paths.[i]
    if contained then Some (Array.init paths.Length (fun i -> (volume, paths.[i]))) else None

/// The four roots of a CowFs volume, snapshot or branch, in the order W, D, P, Hives:
/// one shared service volume, and the path to pass to NtFileService.grant for each.
/// A view without the layout is first migrated, in one transaction. A snapshot must
/// already have the layout, and its files can only be read. A view with names that
/// differ only in case is refused, and so is that of a machine. On None nothing has
/// been changed, except that a completed migration stays. The view belongs to the
/// caller.
let mountRoots (view: CowFs.Volume) (now: unit -> uint64) : (NtFileService.Volume * byte[])[] option =
    match ensureLayout view with
    | Error _ -> None
    | Ok () ->
        match NtFileService.mount view now with
        | Error _ -> None
        | Ok volume -> grantable volume (Array.init rootNames.Length (fun i -> wide rootNames.[i]))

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
// The applications of a machine
// ---------------------------------------------------------------------------

let private appsName : byte[] = wide "Apps"

// As in AppRunner.
[<Literal>]
let private MaxAppId = 128

// The directory of an application, or None for an id which AppRunner would refuse.
// NT ignores case and has no ':' in names. So ':' becomes '+' and capitals become small
// letters. If there were any, '~' and a hex digit for every four characters tell which.
// No id has '+' or '~', so different ids differ here even without case. At most 161
// characters.
let private appFolder (appId: string) : byte[] option =
    if isNull appId || appId.Length < 1 || appId.Length > MaxAppId then None
    else
        let length = appId.Length
        let capital (c: int) : bool = c >= 65 && c <= 90
        let alnum (c: int) : bool = (c >= 48 && c <= 57) || capital c || (c >= 97 && c <= 122)
        let last = int appId.[length - 1]
        let mutable ok = alnum (int appId.[0]) && last <> 46 && last <> 58
        let mutable capitals = false
        for i = 0 to length - 1 do
            let c = int appId.[i]
            if not (alnum c || c = 45 || c = 95 || c = 46 || c = 58) then ok <- false
            if c = 46 && i > 0 && int appId.[i - 1] = 46 then ok <- false
            if capital c then capitals <- true
        if not ok then None
        else
            let digits = (length + 3) / 4
            let folder = Array.zeroCreate<byte> (2 * (if capitals then length + 1 + digits else length))
            for i = 0 to length - 1 do
                let c = int appId.[i]
                folder.[2 * i] <- byte (if capital c then c + 32 elif c = 58 then 43 else c)
            if capitals then
                folder.[2 * length] <- 126uy
                for d = 0 to digits - 1 do
                    let mutable bits = 0
                    for n = 0 to 3 do
                        let i = 4 * d + n
                        if i < length && capital (int appId.[i]) then bits <- bits ||| (1 <<< n)
                    folder.[2 * (length + 1 + d)] <- byte (if bits < 10 then 48 + bits else 55 + bits)
            Some folder

// The directory of this name, or None if no entry has the name in any case. There must
// be only one such entry, spelled exactly so, and where NT will find it.
let private findFolder (tx: CowFs.Tx) (parent: int64) (name: byte[]) : Result<int64 option, VfsScope.ScopeError> =
    let folded = NtFileNames.fold name
    CowFs.entries tx parent
    |> andThen (fun (found: CowFs.Entry[]) ->
        let mutable matches = 0
        let mutable id = 0L
        for i = 0 to found.Length - 1 do
            if NtFileNames.same (NtFileNames.fold found.[i].Name) folded then
                matches <- matches + 1
                id <- found.[i].Info.Id
        if matches = 0 then Ok None
        elif matches > 1 then Error VfsScope.BackendError
        else
            match CowFs.lookupEntry tx parent name NtFileNames.fold with
            | Error e -> Error e
            | Ok (Some entry) when entry.Info.Id = id && entry.Info.Directory && NtFileNames.same entry.Name name ->
                Ok (Some id)
            | Ok _ -> Error VfsScope.BackendError)

// Apps, or None in a root which has no layout yet. Without the marker, an Apps which is
// there already is not ours to use.
let private findApps (tx: CowFs.Tx) : Result<int64 option, VfsScope.ScopeError> =
    match CowFs.getMeta tx CowFs.rootId LayoutTag with
    | Error e -> Error e
    | Ok mark ->
        findFolder tx CowFs.rootId appsName
        |> andThen (fun (apps: int64 option) ->
            match mark with
            | None when apps.IsNone -> Ok None
            | Some value when apps.IsSome && NtFileNames.same value machineMark -> Ok apps
            | _ -> Error VfsScope.BackendError)

// Whether an application has its directories. Incomplete ones are an error.
let private hasApp (tx: CowFs.Tx) (folder: byte[]) : Result<bool, VfsScope.ScopeError> =
    findApps tx
    |> andThen (fun (apps: int64 option) ->
        match apps with
        | None -> Ok None
        | Some parent -> findFolder tx parent folder)
    |> andThen (fun (app: int64 option) ->
        match app with
        | None -> Ok false
        | Some home ->
            match CowFs.getMeta tx home LayoutTag with
            | Error e -> Error e
            | Ok (Some mark) when NtFileNames.same mark layoutMark ->
                checkLayout tx home |> andThen (fun () -> Ok true)
            | Ok _ -> Error VfsScope.BackendError)

let private createApp (tx: CowFs.Tx) (folder: byte[]) : Result<unit, VfsScope.ScopeError> =
    findApps tx
    |> andThen (fun (apps: int64 option) ->
        match apps with
        | Some parent -> Ok parent
        | None ->
            CowFs.createObject tx CowFs.rootId appsName NtFileNames.fold true
            |> andThen (fun (made: CowFs.ObjectInfo) ->
                CowFs.setMeta tx CowFs.rootId LayoutTag (Some machineMark)
                |> andThen (fun () -> Ok made.Id)))
    |> andThen (fun (parent: int64) -> CowFs.createObject tx parent folder NtFileNames.fold true)
    |> andThen (fun (home: CowFs.ObjectInfo) ->
        createFolders tx home.Id rootNames
        |> andThen (fun () -> checkLayout tx home.Id)
        |> andThen (fun () -> CowFs.setMeta tx home.Id LayoutTag (Some layoutMark)))

/// Make sure that an application has its four directories in a machine, creating them
/// in one transaction if it has none. Everything else in the root stays as it is, and
/// other applications may be using it. False, with nothing changed, if the id is
/// invalid, the layout is damaged or that of a profile, or the view cannot be used.
let prepareRoot (view: CowFs.Volume) (appId: string) : bool =
    match appFolder appId with
    | None -> false
    | Some folder ->
        let ready =
            CowFs.atomic view false (fun tx -> hasApp tx folder)
            |> andThen (fun present -> if present then Ok () else CowFs.atomic view true (fun tx -> createApp tx folder))
        match ready with
        | Ok () -> true
        | Error _ -> false

/// The roots of an application in a machine's one mounted volume, as mountRoots gives
/// those of a profile. Creates nothing: prepareRoot must have succeeded. None if a
/// directory is missing, or has a file which is also linked from outside it.
let machineRoots (volume: NtFileService.Volume) (appId: string) : (NtFileService.Volume * byte[])[] option =
    match appFolder appId with
    | None -> None
    | Some folder ->
        let separator : byte[] = [| 92uy; 0uy |]
        let home = Array.append (Array.append appsName separator) (Array.append folder separator)
        grantable volume (Array.init rootNames.Length (fun i -> Array.append home (wide rootNames.[i])))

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

/// Serve an application's four roots, in a machine which is already mounted, to one
/// worker. prepareRoot must have succeeded for it. All applications of the machine must
/// be given the same volume, which serializes their calls. Neither it nor its view is
/// closed here. close is consumed as in bindRoot, and live must hold until the service
/// is unbound. The volume keeps the clock it was mounted with: wallClock is not used.
let bindMachine (wallClock: int64) (volume: NtFileService.Volume) (appId: string) (live: unit -> bool) (close: unit -> unit)
    : (NtFileWire.Service * NtFileWire.Grant) option =
    let cleanup = once close
    let bound =
        if not (live ()) then None
        else
            match machineRoots volume appId with
            | None -> None
            | Some roots -> NtFileWire.bindVolumes roots live cleanup
    // Without a service, nothing took ownership.
    if Option.isNone bound then cleanup ()
    bound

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

// 64-bit word transfer from raw kernel KPtr into byte[] (8x fewer loads than kRd8).
let private loadBytes (source: KPtr) (data: byte[]) : unit =
    let len = data.Length
    let mutable i = 0
    let n8 = len &&& ~~~7
    while i < n8 do
        let w = kRd64 source (i * 1<bytes>)
        data.[i]     <- byte (w &&& 0xFFL)
        data.[i + 1] <- byte ((w >>> 8) &&& 0xFFL)
        data.[i + 2] <- byte ((w >>> 16) &&& 0xFFL)
        data.[i + 3] <- byte ((w >>> 24) &&& 0xFFL)
        data.[i + 4] <- byte ((w >>> 32) &&& 0xFFL)
        data.[i + 5] <- byte ((w >>> 40) &&& 0xFFL)
        data.[i + 6] <- byte ((w >>> 48) &&& 0xFFL)
        data.[i + 7] <- byte ((w >>> 56) &&& 0xFFL)
        i <- i + 8
    while i < len do
        data.[i] <- byte (kRd8 source (i * 1<bytes>))
        i <- i + 1

let private zeroBytes (data: byte[]) : unit =
    let len = data.Length
    let mutable i = 0
    let n8 = len &&& ~~~7
    while i < n8 do
        data.[i]     <- 0uy
        data.[i + 1] <- 0uy
        data.[i + 2] <- 0uy
        data.[i + 3] <- 0uy
        data.[i + 4] <- 0uy
        data.[i + 5] <- 0uy
        data.[i + 6] <- 0uy
        data.[i + 7] <- 0uy
        i <- i + 8
    while i < len do
        data.[i] <- 0uy
        i <- i + 1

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
              if kIsNull at then zeroBytes data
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
