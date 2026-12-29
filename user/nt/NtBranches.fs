module NtBranches

// Named machines over one copy-on-write store, shared by every NT application.
//
// The store is one CowFs volume in a pool volume of its own. Each machine is one
// named root of it: a writable branch, or a read-only snapshot. The primary root
// only anchors the others, and nothing is ever written to it.
//
// A branch in use is mounted once, as one NtFileService.Volume which all of its
// applications share. Each application has at most one lease on a branch: grants
// over its own directories, made elsewhere, and a sparse disk in the file
// /disk-APPID, which lies outside every such directory.
//
// Call everything here, and use every view, volume and device, from the process
// that owns the pool. A lease whose holder has died counts as released: the next
// call which looks at leases ends it. The branch stays mounted, and in use, until its
// file service is quiescent too. If a lease ends inside a file request, that is later.

[<Literal>]
let private VolumeKey = "/machines/cow"

[<Literal>]
let private SectorBytes = 512

// The length of a disk file is an int64.
let private maxSectors = 0x7FFFFFFFFFFFFFFFL / 512L

[<Literal>]
let private MaxRootName = 64

// As in AppRunner.
[<Literal>]
let private MaxAppId = 128

[<Literal>]
let private DiskPrefix = "disk-"

/// One application's use of one branch. View and Disk die with this lease alone.
/// Volume is shared with the other applications of the branch, so every client
/// granted on it must take Live, or something narrower, as its own liveness.
[<NoEquality; NoComparison>]
type Lease =
    { View: CowFs.Volume
      Volume: NtFileService.Volume
      Disk: BlockClient.Device
      Live: unit -> bool
      /// Harmless when repeated or late: it cannot reach a newer lease.
      Release: unit -> unit }

[<NoEquality; NoComparison>]
type private Holder =
    { App: string
      Own: CowFs.Volume
      IsAlive: unit -> bool
      /// Permanent, even if IsAlive would change its mind.
      mutable Dead: bool
      mutable Ended: bool }

[<NoEquality; NoComparison>]
type private Mounted =
    { Branch: string
      Base: CowFs.Volume
      Files: NtFileService.Volume
      Holders: ResizeArray<Holder> }

[<NoEquality; NoComparison>]
type private Gate =
    { Session: BlockLease.SessionGrant
      mutable Up: bool }

[<NoEquality; NoComparison>]
type Store =
    private
        { Primary: CowFs.Volume
          Gate: Gate
          Clock: unit -> uint64
          /// The branches with a holder, and those whose file service was not yet
          /// quiescent when the last holder went. At most one for each name.
          Mounts: ResizeArray<Mounted> }

// ============================================================================
// Names and errors
// ============================================================================

let private isAlnum (c: int) : bool =
    (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122)

/// Letters, digits, '-', '_' and '.', starting with a letter or digit.
let private validRoot (name: string) : bool =
    if isNull name || name.Length < 1 || name.Length > MaxRootName then false
    else
        let mutable ok = isAlnum (int name.[0])
        for i = 0 to name.Length - 1 do
            let c = int name.[i]
            if not (isAlnum c || c = 45 || c = 95 || c = 46) then ok <- false
        ok

/// The ids which AppRunner accepts.
let private validApp (appId: string) : bool =
    if isNull appId || appId.Length < 1 || appId.Length > MaxAppId then false
    else
        let last = int appId.[appId.Length - 1]
        let mutable ok = isAlnum (int appId.[0]) && last <> 46 && last <> 58
        for i = 0 to appId.Length - 1 do
            let c = int appId.[i]
            if not (isAlnum c || c = 45 || c = 95 || c = 46 || c = 58) then ok <- false
            if c = 46 && i > 0 && int appId.[i - 1] = 46 then ok <- false
        ok

let private ascii (name: string) : byte[] =
    let bytes = Array.zeroCreate<byte> name.Length
    for i = 0 to name.Length - 1 do bytes.[i] <- byte (int name.[i])
    bytes

let private widen (name: string) : byte[] =
    let bytes = Array.zeroCreate<byte> (2 * name.Length)
    for i = 0 to name.Length - 1 do bytes.[2 * i] <- byte (int name.[i])
    bytes

let private describe (error: VfsScope.ScopeError) : string =
    match error with
    | VfsScope.Revoked -> "storage revoked"
    | VfsScope.InvalidPath -> "invalid name"
    | VfsScope.Denied -> "read-only"
    | VfsScope.QuotaExceeded -> "machine storage full"
    | VfsScope.EntryLimitExceeded -> "too many entries"
    | VfsScope.NotFound -> "no such machine"
    | VfsScope.AlreadyExists -> "machine already exists"
    | _ -> "machine storage damaged or failing"

let private describePool (error: BlockPool.CatalogError) : string =
    match error with
    | BlockPool.Lease BlockLease.PoolFull -> "no room for machine storage"
    | BlockPool.Lease BlockLease.InvalidArg -> "invalid machine storage size"
    | _ -> "machine storage unavailable"

// ============================================================================
// Leases
// ============================================================================

let private isUp (store: Store) : bool =
    store.Gate.Up && BlockLease.sessionLive store.Gate.Session

let private holderLive (store: Store) (holder: Holder) : bool =
    if holder.Dead then false
    elif not (isUp store) || not (holder.IsAlive ()) then
        holder.Dead <- true
        // The rest waits for finish: this can run inside a file request.
        CowFs.close holder.Own
        false
    // The callback may itself have released the lease.
    else not holder.Dead

let private findMount (store: Store) (name: string) : int =
    let mutable i = 0
    while i < store.Mounts.Count && store.Mounts.[i].Branch <> name do i <- i + 1
    if i < store.Mounts.Count then i else -1

let private findHolder (mounted: Mounted) (appId: string) : int =
    let mutable i = 0
    while i < mounted.Holders.Count && mounted.Holders.[i].App <> appId do i <- i + 1
    if i < mounted.Holders.Count then i else -1

/// Unmount a branch without holders whose file service was just found quiescent. It is
/// never quiescent once unmounted, so what is found by name here is always this mount.
let private unmount (store: Store) (mounted: Mounted) : unit =
    let at = findMount store mounted.Branch
    if at >= 0 then store.Mounts.RemoveAt at
    CowFs.close mounted.Base

/// End a lease, and unmount the branch with its last one if no file client is left.
/// Otherwise endLeases tries again. The holder stays listed until it is removed here,
/// so what is found by name is always this holder.
let private finish (store: Store) (mounted: Mounted) (holder: Holder) : unit =
    if not holder.Ended then
        holder.Ended <- true
        holder.Dead <- true
        // Even if other holders remain, this closes the handles of dead clients while the
        // volume can still carry out their deletions. Inside a file request it does
        // nothing: they are closed when that request ends, or by a later call.
        let quiet = NtFileService.quiescent mounted.Files
        CowFs.close holder.Own
        let index = findHolder mounted holder.App
        if index >= 0 then mounted.Holders.RemoveAt index
        if quiet && mounted.Holders.Count = 0 then unmount store mounted

/// End the leases whose holders have died or, with all, every lease. Then unmount what
/// is left without a holder, if it is quiescent by now.
let private endLeases (store: Store) (all: bool) : unit =
    // A liveness callback can end other leases meanwhile, so check every index again.
    // Going down, a removal never hides an entry which was not visited yet.
    let mutable i = store.Mounts.Count - 1
    while i >= 0 do
        if i < store.Mounts.Count then
            let mounted = store.Mounts.[i]
            let mutable j = mounted.Holders.Count - 1
            while j >= 0 do
                if j < mounted.Holders.Count then
                    let holder = mounted.Holders.[j]
                    if all || not (holderLive store holder) then finish store mounted holder
                j <- j - 1
            // False if finish has just unmounted it, as its view is closed.
            if mounted.Holders.Count = 0 then
                let quiet = NtFileService.quiescent mounted.Files
                if quiet && mounted.Holders.Count = 0 then unmount store mounted
        i <- i - 1

let private isActive (store: Store) (name: string) : bool =
    endLeases store false
    findMount store name >= 0

// ============================================================================
// Roots
// ============================================================================

let private readRoots (store: Store) : Result<(byte[] * bool)[], string> =
    if not (isUp store) then Error "machine storage closed"
    else
        match CowFs.listRoots store.Primary with
        | VfsScope.Ok roots -> Ok roots
        | VfsScope.Err e -> Error (describe e)

/// Whether a root exists and, if so, whether it is writable.
let private findRoot (store: Store) (name: string) : Result<bool option, string> =
    if not (validRoot name) then Error "invalid machine name"
    else
        match readRoots store with
        | Error e -> Error e
        | Ok roots ->
            let key = ascii name
            let mutable found : bool option = None
            for i = 0 to roots.Length - 1 do
                let (other, writable) = roots.[i]
                if NtFileNames.same key other then found <- Some writable
            Ok found

let private derive (store: Store) (sourceName: string) (targetName: string) (writable: bool) : Result<unit, string> =
    match findRoot store targetName with
    | Error e -> Error e
    | Ok (Some _) -> Error "machine already exists"
    | Ok None ->
        match findRoot store sourceName with
        | Error e -> Error e
        | Ok None -> Error "no such machine"
        | Ok (Some _) when isActive store sourceName -> Error "machine in use"
        | Ok (Some _) ->
            match CowFs.openRoot store.Primary (ascii sourceName) with
            | VfsScope.Err e -> Error (describe e)
            | VfsScope.Ok source ->
                let target = ascii targetName
                let result =
                    match (if writable then CowFs.clone source target else CowFs.snapshot source target) with
                    | VfsScope.Ok view ->
                        CowFs.close view
                        Ok ()
                    | VfsScope.Err e ->
                        // The new root can exist all the same. It is ours: the
                        // name was free above.
                        CowFs.dropRoot store.Primary target |> ignore
                        Error (describe e)
                CowFs.close source
                result

// ============================================================================
// Disks
// ============================================================================

type private Claim =
    | Claimed of file: int64
    | OtherSpelling
    | OtherSize

/// Find or create an application's disk file, in one transaction. Paths compare
/// names exactly but NT ignores case, so ids which differ only in case would share
/// their directories. The first spelling used in a branch therefore keeps it.
let private claimDisk (view: CowFs.Volume) (appId: string) (bytes: int64) : Result<int64, string> =
    let name = widen (DiskPrefix + appId)
    let folded = NtFileNames.fold name
    // As paths do, so that the file can also be reached by its path.
    let exact (key: byte[]) : byte[] = key
    let result =
        CowFs.atomic view true (fun (tx: CowFs.Tx) ->
            match CowFs.entries tx CowFs.rootId with
            | Error e -> Error e
            | Ok entries ->
                let mutable claim : Claim option = None
                for i = 0 to entries.Length - 1 do
                    let entry : CowFs.Entry = entries.[i]
                    if NtFileNames.same (NtFileNames.fold entry.Name) folded then
                        let sound = not entry.Info.Directory && entry.Info.Length = bytes
                        if not (NtFileNames.same entry.Name name) then claim <- Some OtherSpelling
                        elif claim.IsNone then claim <- Some (if sound then Claimed entry.Info.Id else OtherSize)
                match claim with
                | Some found -> Ok found
                | None ->
                    match CowFs.createObject tx CowFs.rootId name exact false with
                    | Error e -> Error e
                    | Ok (made: CowFs.ObjectInfo) ->
                        match CowFs.resizeStream tx made.Id bytes with
                        | Error e -> Error e
                        | Ok () -> Ok (Claimed made.Id))
    match result with
    | Error e -> Error (describe e)
    | Ok (Claimed file) -> Ok file
    | Ok OtherSpelling -> Error "application id differs only in case from another"
    | Ok OtherSize -> Error "application disk has another size"

let private diskError (error: VfsScope.ScopeError) : BlockClient.BlockError =
    match error with
    | VfsScope.Revoked -> BlockClient.Revoked
    | VfsScope.Denied -> BlockClient.Denied
    | _ -> BlockClient.IoError

/// Single sectors of a file whose length is exactly the capacity. Holes read as
/// zeros. Every write is durable once it returns.
let private createDisk (view: CowFs.Volume) (file: int64) (sectors: int64) (live: unit -> bool) : BlockClient.Device =
    let check (sector: int64) (data: byte[]) : BlockClient.BlockError option =
        if not (live ()) then Some BlockClient.Revoked
        elif isNull data || data.Length <> SectorBytes then Some BlockClient.InvalidArg
        elif sector < 0L || sector >= sectors then Some BlockClient.OutOfBounds
        else None
    { Capacity = sectors
      BlockSize = SectorBytes
      Writable = true
      IsLive = live
      Read = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None ->
              let offset = sector * int64 SectorBytes
              match CowFs.atomic view false (fun (tx: CowFs.Tx) -> CowFs.readStream tx file offset SectorBytes) with
              | Error e -> Error (diskError e)
              // The holder may have died during the read.
              | Ok _ when not (live ()) -> Error BlockClient.Revoked
              | Ok found when found.Length <> SectorBytes -> Error BlockClient.IoError
              | Ok found ->
                  Array.blit found 0 data 0 SectorBytes
                  Ok ()
      Write = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None ->
              let offset = sector * int64 SectorBytes
              match CowFs.atomic view true (fun (tx: CowFs.Tx) -> CowFs.writeStream tx file offset data) with
              | Error e -> Error (diskError e)
              | Ok () -> Ok ()
      Flush = fun () ->
          if not (live ()) then Error BlockClient.Revoked
          else
              match CowFs.flush view with
              | Error e -> Error (diskError e)
              | Ok () -> Ok () }

// ============================================================================
// Mounting a branch
// ============================================================================

/// The application's disk file, once its directories exist too. The disk comes
/// first: it is what refuses an id which would share another's directories.
let private prepare (view: CowFs.Volume) (appId: string) (sectors: int64) : Result<int64, string> =
    match claimDisk view appId (sectors * int64 SectorBytes) with
    | Error e -> Error e
    | Ok file ->
        if NtFileVolume.prepareRoot view appId then Ok file
        else Error "cannot prepare application directories"

/// The branch's one mount, created if it has none. The caller must add a holder.
let private mountBranch (store: Store) (name: string) : Result<Mounted, string> =
    let at = findMount store name
    if at >= 0 then Ok store.Mounts.[at]
    else
        // A view of its own, as the lease which causes the mount may end first.
        match CowFs.openRoot store.Primary (ascii name) with
        | VfsScope.Err e -> Error (describe e)
        | VfsScope.Ok shared ->
            match NtFileService.mount shared store.Clock with
            | Error _ ->
                CowFs.close shared
                Error "cannot mount machine files"
            | Ok files ->
                let mounted : Mounted =
                    { Branch = name; Base = shared; Files = files; Holders = ResizeArray<Holder>() }
                store.Mounts.Add mounted
                Ok mounted

// ============================================================================
// Opening the store
// ============================================================================

let private openSession (owner: BlockLease.OwnerGrant) (blocks: int) : BlockLease.SessionGrant option =
    // Fences an earlier store over the same volume, with all of its leases.
    match BlockLease.revokeSessions owner with
    | BlockLease.Err _ -> None
    | BlockLease.Ok () ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err _ -> None
        | BlockLease.Ok session ->
            match BlockLease.capacity session with
            | BlockLease.Ok found when found = blocks -> Some session
            | _ -> None

let private mountStore (clock: unit -> uint64) (owner: BlockLease.OwnerGrant) (blocks: int) (fresh: bool) : Result<Store, string> =
    match openSession owner blocks with
    | None -> Error "machine storage unavailable or of another size"
    | Some session ->
        let gate : Gate = { Session = session; Up = true }
        let device =
            NtProfile.createFileDevice blocks session (fun () -> gate.Up && BlockLease.sessionLive session)
        match (if fresh then CowFs.format device else CowFs.openVolume device) with
        | VfsScope.Ok primary ->
            Ok { Primary = primary; Gate = gate; Clock = clock; Mounts = ResizeArray<Mounted>() }
        | VfsScope.Err e ->
            gate.Up <- false
            Error (describe e)

let private logStore (what: string) : unit =
#if !HOST_TEST
    putS "[NT-BRANCH] store "; putS what; nl ()
#else
    ignore what
#endif

/// As openStore, with a clock for file times: 100 ns ticks since 1601.
let openStoreAt (clock: unit -> uint64) (pool: BlockPool.Catalog) (blocks: int) : Result<Store, string> =
    if blocks <= 0 then Error "invalid machine storage size"
    else
        match BlockPool.openOwner pool VolumeKey with
        // Never formatted, whatever it holds.
        | BlockPool.Ok owner ->
            match mountStore clock owner blocks false with
            | Error e -> Error e
            | Ok store ->
                logStore "reopened"
                Ok store
        | BlockPool.Err BlockPool.NotFound ->
            match BlockPool.provisionVolume pool VolumeKey blocks blocks with
            | BlockPool.Err e -> Error (describePool e)
            | BlockPool.Ok owner ->
                match mountStore clock owner blocks true with
                | Ok store ->
                    logStore "provisioned"
                    Ok store
                | Error e ->
                    // Provisioned just now, so nothing can be lost. Otherwise the
                    // next attempt would find a volume it must not format.
                    BlockPool.uninstallVolume pool VolumeKey |> ignore
                    Error e
        | BlockPool.Err e -> Error (describePool e)

#if HOST_TEST
let private systemClock () : unit -> uint64 =
    fun () -> uint64 (System.DateTime.UtcNow.ToFileTimeUtc ())
#else
// Milliseconds from the NT epoch, 1601, to the Unix epoch, 1970.
[<Literal>]
let private UnixEpochMs = 11644473600000L

// The clock which a direct NT desktop uses.
let private systemClock () : unit -> uint64 =
    let boot = UnixEpochMs + Rtc.bootClock (ioPortOf 0x70)
    fun () -> uint64 ((boot + int64 (nowMs ())) * 10000L)
#endif

// ============================================================================
// Public API
// ============================================================================

/// Open the pool's one machine store, or provision it with the given number of
/// 4 KiB blocks. An existing store must have that size and be intact: anything
/// else is an error and is left as it was. Opening it again ends an earlier Store.
let openStore (pool: BlockPool.Catalog) (blocks: int) : Result<Store, string> =
    openStoreAt (systemClock ()) pool blocks

/// End every lease and close the store. The pool stays open. Harmless when repeated.
let close (store: Store) : unit =
    if store.Gate.Up then
        endLeases store true
        // What is still mounted has a file request in progress, or storage which fails.
        // It has no holder left, and closing the store ends all access to it anyway.
        for i = 0 to store.Mounts.Count - 1 do CowFs.close store.Mounts.[i].Base
        store.Mounts.Clear ()
        CowFs.close store.Primary
        BlockLease.flush store.Gate.Session |> ignore
        store.Gate.Up <- false

/// Create an empty writable machine.
let create (store: Store) (name: string) : Result<unit, string> =
    match findRoot store name with
    | Error e -> Error e
    | Ok (Some _) -> Error "machine already exists"
    | Ok None ->
        match CowFs.createRoot store.Primary (ascii name) with
        | VfsScope.Err e -> Error (describe e)
        | VfsScope.Ok view ->
            CowFs.close view
            Ok ()

/// Keep the contents of an idle machine or snapshot as a new read-only snapshot.
let snapshot (store: Store) (sourceName: string) (targetName: string) : Result<unit, string> =
    derive store sourceName targetName false

/// Create a writable machine with the contents of an idle machine or snapshot. The
/// two share all storage until either changes.
let clone (store: Store) (sourceName: string) (targetName: string) : Result<unit, string> =
    derive store sourceName targetName true

/// Delete an idle machine or snapshot, and free what no other one shares. Succeeds
/// if there is none of that name.
let drop (store: Store) (name: string) : Result<unit, string> =
    match findRoot store name with
    | Error e -> Error e
    | Ok None -> Ok ()
    | Ok (Some _) when isActive store name -> Error "machine in use"
    | Ok (Some _) ->
        match CowFs.dropRoot store.Primary (ascii name) with
        | VfsScope.Ok () | VfsScope.Err VfsScope.NotFound -> Ok ()
        | VfsScope.Err e -> Error (describe e)

/// All machines, true, and snapshots, false.
let list (store: Store) : Result<(string * bool)[], string> =
    match readRoots store with
    | Error e -> Error e
    | Ok roots ->
        let names = ResizeArray<string * bool>()
        for i = 0 to roots.Length - 1 do
            let (key, writable) = roots.[i]
            let name = System.String(Array.init key.Length (fun at -> char (int key.[at])))
            names.Add ((name, writable))
        Ok (names.ToArray ())

/// Whether a writable machine of this name exists.
let available (store: Store) (name: string) : bool =
    match findRoot store name with
    | Ok (Some writable) -> writable
    | _ -> false

/// Whether no application holds this name and none of its file clients is left, even if
/// nothing of the name exists. False if the store is closed or the name invalid.
let idle (store: Store) (name: string) : bool =
    validRoot name && isUp store && not (isActive store name)

/// Use a writable machine for one application, until Release or until live is
/// false. Refused while the same application already holds it. The application's
/// directories and disk are created on first use; later leases must ask for the
/// same number of 512-byte sectors.
let acquire (store: Store) (name: string) (appId: string) (sectors: int64) (live: unit -> bool) : Result<Lease, string> =
    if not (validApp appId) then Error "invalid application id"
    elif sectors <= 0L || sectors > maxSectors then Error "invalid disk size"
    else
        match findRoot store name with
        | Error e -> Error e
        | Ok None -> Error "no such machine"
        | Ok (Some false) -> Error "machine is read-only"
        | Ok (Some true) ->
            endLeases store false
            if not (live ()) then Error "application has ended"
            else
                let at = findMount store name
                if at >= 0 && findHolder store.Mounts.[at] appId >= 0 then Error "application already uses this machine"
                else
                    match CowFs.openRoot store.Primary (ascii name) with
                    | VfsScope.Err e -> Error (describe e)
                    | VfsScope.Ok own ->
                        match prepare own appId sectors with
                        | Error e ->
                            CowFs.close own
                            Error e
                        | Ok file ->
                            match mountBranch store name with
                            | Error e ->
                                CowFs.close own
                                Error e
                            | Ok branch ->
                                let holder : Holder =
                                    { App = appId; Own = own; IsAlive = live; Dead = false; Ended = false }
                                branch.Holders.Add holder
                                let isLive () : bool = holderLive store holder
                                if isLive () then
                                    let lease : Lease =
                                        { View = own
                                          Volume = branch.Files
                                          Disk = createDisk own file sectors isLive
                                          Live = isLive
                                          Release = fun () -> finish store branch holder }
                                    Ok lease
                                else
                                    finish store branch holder
                                    Error "application has ended"
