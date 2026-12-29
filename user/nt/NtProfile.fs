module NtProfile

// Durable storage for one NT application profile, held by the registry owner.
//
// A binding ties one profile to one named volume in the parent's block pool: its
// disk of 512-byte sectors, or its private files as whole 4 KiB blocks. The
// volume is opened, or provisioned, by the first attach. It survives restarts,
// policy changes and close; only a reset or uninstall of the profile deletes it.
// The exception is a volume provisioned by attachPair, until that pair is committed.
//
// Call everything here, and use every device, from the process that owns the pool
// and the registry. Keep one open binding of each kind per profile. A second one
// cannot share the volume: its attach fails, or fences off the first one's lease.

[<Literal>]
let private SectorBytes = 512

[<Literal>]
let private SectorsPerBlock = 8

// Other pool names start with an app or profile id, which never contains '/'.
[<Literal>]
let private KeyPrefix = "/nt/"

// As long as KeyPrefix, so both kinds accept exactly the same ids.
[<Literal>]
let private FilesKeyPrefix = "/wf/"

/// Fixed by the bind function, and decides which attach function works.
type private Kind =
    | SectorDisk of sectors: int64
    | FileBlocks

[<NoEquality; NoComparison>]
type private Lease =
    { Session: BlockLease.SessionGrant
      /// False permanently once the launch holding this lease has ended.
      IsCurrent: unit -> bool
      mutable Open: bool }

/// One side of an attachPair call, and the volume that call provisioned, if any.
[<NoEquality; NoComparison>]
type private Trial =
    { TrialToken: AppRunner.ProfileToken
      /// None if nothing was provisioned, and for good once kept or condemned.
      mutable TrialVolume: BlockLease.OwnerGrant option }

[<NoEquality; NoComparison>]
type Binding =
    private
        { AppId: string
          ProfileId: string
          Key: string
          Kind: Kind
          Blocks: int
          Pool: BlockPool.Catalog
          /// The bound profile's current lifetime, from the bound registry only.
          Observe: unit -> (AppRunner.ProfileSpec * AppRunner.ProfileToken * ((unit -> unit) -> unit)) option
          /// The armed generation. None while a condemned volume awaits deletion.
          mutable Token: AppRunner.ProfileToken option
          /// The generation last subscribed to. Arming it again adds no callback.
          mutable Watched: AppRunner.ProfileToken option
          /// The last pair to provision a volume here. It may be settled already.
          mutable Trial: Trial option
          /// This generation's volume. None until one exists.
          mutable Volume: BlockLease.OwnerGrant option
          mutable Opened: bool
          /// Removed from the catalog, but its blocks are not freed yet.
          mutable Orphan: BlockLease.OwnerGrant option
          mutable Lease: Lease option
          mutable Closed: bool }

let private log (what: string) (binding: Binding) : unit =
#if !HOST_TEST
    putS (match binding.Kind with SectorDisk _ -> "[NT-PROFILE] " | FileBlocks -> "[NT-FILES] ")
    putS what; putS " "
    putS binding.AppId; putS "/"; putS binding.ProfileId; nl ()
#else
    ignore what
    ignore binding
#endif

// ============================================================================
// Leases
// ============================================================================

// Touches only its own lease, so a late call cannot reach a newer one.
let private endLease (lease: Lease) : unit =
    if lease.Open then
        lease.Open <- false
        BlockLease.flush lease.Session |> ignore

let private endCurrent (binding: Binding) : unit =
    match binding.Lease with
    | Some lease -> endLease lease
    | None -> ()
    binding.Lease <- None

let private isArmed (binding: Binding) (token: AppRunner.ProfileToken) : bool =
    match binding.Token with
    | Some armed -> AppRunner.sameProfileToken armed token
    | None -> false

// ============================================================================
// Generations
// ============================================================================

let private freeOrphan (binding: Binding) (owner: BlockLease.OwnerGrant) : bool =
    match BlockLease.deleteVolume owner with
    | BlockLease.Ok () | BlockLease.Err BlockLease.Revoked ->
        binding.Orphan <- None
        true
    | BlockLease.Err _ ->
        binding.Orphan <- Some owner
        false

/// Delete the condemned volume. True once nothing of it remains. A volume
/// this binding does not recognise may belong to a newer owner, so it is left alone.
let private purge (binding: Binding) : bool =
    match binding.Orphan with
    | Some owner -> freeOrphan binding owner
    | None ->
        match BlockPool.openOwner binding.Pool binding.Key with
        | BlockPool.Err BlockPool.NotFound -> true
        | BlockPool.Err _ -> false
        | BlockPool.Ok found ->
            match binding.Volume with
            | Some mine when BlockLease.volumeId mine = BlockLease.volumeId found ->
                match BlockPool.uninstallVolume binding.Pool binding.Key with
                | BlockPool.Ok () -> true
                | BlockPool.Err _ ->
                    // The name may be gone although freeing the blocks failed. The
                    // pool will not mount again until such a volume is freed.
                    match BlockPool.openOwner binding.Pool binding.Key with
                    | BlockPool.Err BlockPool.NotFound -> freeOrphan binding found
                    | _ -> false
            | _ -> false

/// Adopt the registry's current generation and subscribe to its end.
let private arm (binding: Binding) (ended: unit -> unit) : bool =
    match binding.Observe () with
    | None -> false
    | Some (spec, token, subscribe) ->
        let durable =
            match spec.Mode with
            | AppRunner.PrivatePersistent -> true
            | AppRunner.Disposable -> false
        if not durable || spec.Generation < 1
           || spec.AppId <> binding.AppId || spec.ProfileId <> binding.ProfileId then false
        else
            let adopt (volume: BlockLease.OwnerGrant option) : bool =
                binding.Volume <- volume
                binding.Opened <- false
                binding.Token <- Some token
                let watched =
                    match binding.Watched with
                    | Some last -> AppRunner.sameProfileToken last token
                    | None -> false
                if not watched then
                    binding.Watched <- Some token
                    subscribe (fun () ->
                        // Unarmed here means that a rollback could not delete its
                        // volume. The reset must delete it too, so try again.
                        if not binding.Closed && (Option.isNone binding.Token || isArmed binding token) then
                            binding.Token <- None
                            endCurrent binding
                            ended ())
                true
            // Recorded now so that a reset before the first attach can delete it.
            match BlockPool.openOwner binding.Pool binding.Key with
            | BlockPool.Ok owner -> adopt (Some owner)
            | BlockPool.Err BlockPool.NotFound -> adopt None
            | BlockPool.Err _ -> false

/// Delete the condemned volume, then arm the current generation. After a failed
/// deletion the binding stays unarmed and refuses to attach until a retry succeeds.
let rec private renew (binding: Binding) : unit =
    if purge binding then
        // Uninstalled: a reinstalled application needs a binding of its own.
        if not (arm binding (fun () -> renew binding)) then binding.Closed <- true

// ============================================================================
// Rollback
// ============================================================================

/// Settle a trial. If its volume was never committed and is still the binding's, of
/// the same generation, unarm the binding so that purge deletes it. True if so. The
/// next lease of a binding condemns an abandoned trial before it opens anything, so
/// an unsettled trial's volume has never been leased to another launch.
let private condemn (binding: Binding) (trial: Trial) : bool =
    match trial.TrialVolume with
    | None -> false
    | Some fresh ->
        trial.TrialVolume <- None
        let own =
            isArmed binding trial.TrialToken
            && (match binding.Volume with
                | Some volume -> BlockLease.volumeId volume = BlockLease.volumeId fresh
                | None -> false)
        if own then binding.Token <- None
        own

let private condemnLast (binding: Binding) : unit =
    match binding.Trial with
    | Some trial -> condemn binding trial |> ignore
    | None -> ()

/// Delete what the trial provisioned, unless kept. The trial's own lease must have
/// ended. Tried once: after a failure, the next attach, reset or close tries again.
let private rollBack (binding: Binding) (trial: Trial) : unit =
    if condemn binding trial then
        renew binding
        log (if Option.isNone binding.Token && not binding.Closed then "rollback pending" else "rolled back") binding

// ============================================================================
// Volume
// ============================================================================

/// The generation's volume, provisioned if it has none, and whether this call did
/// so. Never resizes, replaces or adopts a volume that appeared after arming. Only a
/// volume provisioned here is recorded in the trial.
let private openVolume (binding: Binding) (trial: Trial option) : (BlockLease.OwnerGrant * bool) option =
    match binding.Volume with
    | Some owner -> Some (owner, false)
    | None ->
        match BlockPool.provisionVolume binding.Pool binding.Key binding.Blocks binding.Blocks with
        | BlockPool.Err _ -> None
        | BlockPool.Ok owner ->
            binding.Volume <- Some owner
            binding.Opened <- true
            match trial with
            | Some current ->
                current.TrialVolume <- Some owner
                binding.Trial <- trial
            | None -> ()
            log "provisioned" binding
            Some (owner, true)

let private openSession (binding: Binding) (owner: BlockLease.OwnerGrant) : BlockLease.SessionGrant option =
    // Fences every earlier session of the volume, whoever holds it.
    match BlockLease.revokeSessions owner with
    | BlockLease.Err _ -> None
    | BlockLease.Ok () ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err _ -> None
        | BlockLease.Ok session ->
            match BlockLease.capacity session with
            | BlockLease.Ok blocks when blocks = binding.Blocks ->
                if not binding.Opened then
                    binding.Opened <- true
                    log "reopened" binding
                Some session
            | _ -> None

// ============================================================================
// Device
// ============================================================================

let private blockError (error: BlockLease.BlockError) : BlockClient.BlockError =
    match error with
    | BlockLease.Revoked | BlockLease.NotFound -> BlockClient.Revoked
    | BlockLease.ReadOnly -> BlockClient.Denied
    | BlockLease.OutOfBounds -> BlockClient.OutOfBounds
    | BlockLease.InvalidArg -> BlockClient.InvalidArg
    | _ -> BlockClient.IoError

let private createDevice (sectors: int64) (session: BlockLease.SessionGrant) (isLive: unit -> bool) : BlockClient.Device =
    let block = Array.zeroCreate<byte> BlockLease.BlockSize
    let check (sector: int64) (data: byte[]) : BlockClient.BlockError option =
        if not (isLive ()) then Some BlockClient.Revoked
        elif isNull data || data.Length <> SectorBytes then Some BlockClient.InvalidArg
        elif sector < 0L || sector >= sectors then Some BlockClient.OutOfBounds
        else None
    // Both are in range once the sector has been checked.
    let blockOf (sector: int64) : int = int (sector / int64 SectorsPerBlock)
    let offsetOf (sector: int64) : int = int (sector % int64 SectorsPerBlock) * SectorBytes
    { Capacity = sectors
      BlockSize = SectorBytes
      Writable = true
      IsLive = isLive
      Read = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None ->
              match BlockLease.readBlock session (blockOf sector) block 0 with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () ->
                  Array.blit block (offsetOf sector) data 0 SectorBytes
                  Ok ()
      Write = fun sector data ->
          match check sector data with
          | Some error -> Error error
          | None ->
              match BlockLease.readBlock session (blockOf sector) block 0 with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () ->
                  Array.blit data 0 block (offsetOf sector) SectorBytes
                  match BlockLease.writeBlock session (blockOf sector) block 0 with
                  | BlockLease.Err error -> Error (blockError error)
                  | BlockLease.Ok () -> Ok ()
      Flush = fun () ->
          if not (isLive ()) then Error BlockClient.Revoked
          else
              match BlockLease.flush session with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () -> Ok () }

// Whole blocks go straight to the lease.
let createFileDevice (blocks: int) (session: BlockLease.SessionGrant) (isLive: unit -> bool) : BlockClient.Device =
    let check (block: int64) (data: byte[]) : BlockClient.BlockError option =
        if not (isLive ()) then Some BlockClient.Revoked
        elif isNull data || data.Length <> BlockLease.BlockSize then Some BlockClient.InvalidArg
        elif block < 0L || block >= int64 blocks then Some BlockClient.OutOfBounds
        else None
    { Capacity = int64 blocks
      BlockSize = BlockLease.BlockSize
      Writable = true
      IsLive = isLive
      Read = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              match BlockLease.readBlock session (int block) data 0 with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () -> Ok ()
      Write = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              match BlockLease.writeBlock session (int block) data 0 with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () -> Ok ()
      Flush = fun () ->
          if not (isLive ()) then Error BlockClient.Revoked
          else
              match BlockLease.flush session with
              | BlockLease.Err error -> Error (blockError error)
              | BlockLease.Ok () -> Ok () }

// ============================================================================
// Admission
// ============================================================================

/// The armed generation is still the registry's current one, and is the token's.
let private isCurrentToken (binding: Binding) (token: AppRunner.ProfileToken) : bool =
    not binding.Closed
    && isArmed binding token
    && (match binding.Observe () with
        | Some (_, current, _) -> AppRunner.sameProfileToken current token
        | None -> false)

// A request is an ordinary record that a holder can copy and alter, so its labels
// must agree with the registry. A disposable launch shares its profile's token but
// has another mode and root.
let private admits (binding: Binding) (req: AppRunner.LaunchRequest) : bool =
    if not (isCurrentToken binding req.ProfileToken) then false
    else
        match binding.Observe () with
        | None -> false
        | Some (spec, _, _) ->
            let durable =
                match req.Profile.Mode with
                | AppRunner.PrivatePersistent -> true
                | AppRunner.Disposable -> false
            durable
            && spec.Active
            && req.Profile.Active
            && req.App.AppId = binding.AppId
            && req.Profile.AppId = binding.AppId
            && req.Profile.ProfileId = binding.ProfileId
            && req.Profile.Generation = spec.Generation
            && req.Profile.VfsRootPath = spec.VfsRootPath
            && req.IsCurrent ()

let private isLeased (binding: Binding) : bool =
    match binding.Lease with
    | Some lease -> lease.Open && lease.IsCurrent ()
    | None -> false

// ============================================================================
// Binding and leasing
// ============================================================================

let private bindVolume
    (kind: Kind)
    (prefix: string)
    (blocks: int)
    (reg: AppRunner.Registry<'Window, 'Pid>)
    (pool: BlockPool.Catalog)
    (appId: string)
    (profileId: string)
    : Binding option =
    let key = prefix + appId + "/" + profileId
    if not (BlockPool.isValidName key) then None
    else
        let binding : Binding =
            { AppId = appId
              ProfileId = profileId
              Key = key
              Kind = kind
              Blocks = blocks
              Pool = pool
              Observe = fun () -> AppRunner.profileLifetime reg appId profileId
              Token = None
              Watched = None
              Trial = None
              Volume = None
              Opened = false
              Orphan = None
              Lease = None
              Closed = false }
        if arm binding (fun () -> renew binding) then Some binding else None

/// The device, whether this call provisioned the volume, and the end of the lease.
let private leaseVolume
    (binding: Binding)
    (trial: Trial option)
    (req: AppRunner.LaunchRequest)
    (create: BlockLease.SessionGrant -> (unit -> bool) -> BlockClient.Device)
    : (BlockClient.Device * bool * (unit -> unit)) option =
    // A launch that ended without committing must not leave its volume to this one.
    if not (isLeased binding) then condemnLast binding
    // An earlier deletion failed or is due. Try it before anything else.
    if not binding.Closed && Option.isNone binding.Token then renew binding
    if not (admits binding req) || isLeased binding then None
    else
        // A launch that exited by itself may not have ended its lease.
        endCurrent binding
        match openVolume binding trial with
        | None -> None
        | Some (owner, fresh) ->
            match openSession binding owner with
            | None -> None
            | Some session ->
                let lease : Lease = { Session = session; IsCurrent = req.IsCurrent; Open = true }
                binding.Lease <- Some lease
                // Runs at once if the launch has ended meanwhile.
                req.OnRevoke (fun () -> endLease lease)
                let isLive () =
                    lease.Open
                    && req.IsCurrent ()
                    && isCurrentToken binding req.ProfileToken
                    && BlockLease.sessionLive session
                if isLive () then
                    Some (create session isLive, fresh, fun () -> endLease lease)
                else
                    endLease lease
                    None

// ============================================================================
// Public API
// ============================================================================

/// Bind an installed profile to its volume. Reads the catalog but provisions
/// nothing. None if the profile is missing or disposable, if the size or the volume
/// name is invalid, or if an existing volume cannot be opened. A pool without room
/// still binds: the first attach is what finds out, and returns None.
let bind
    (sectors: int64)
    (reg: AppRunner.Registry<'Window, 'Pid>)
    (pool: BlockPool.Catalog)
    (appId: string)
    (profileId: string)
    : Binding option =
    if sectors <= 0L || sectors > 0x7FFFFFFFL * int64 SectorsPerBlock then None
    else
        let blocks = int ((sectors - 1L) / int64 SectorsPerBlock) + 1
        bindVolume (SectorDisk sectors) KeyPrefix blocks reg pool appId profileId

/// Bind the same profile to its separate volume of private files, under the same
/// rules as bind. Both accept the same ids.
let bindFiles
    (blocks: int)
    (reg: AppRunner.Registry<'Window, 'Pid>)
    (pool: BlockPool.Catalog)
    (appId: string)
    (profileId: string)
    : Binding option =
    if blocks <= 0 then None
    else bindVolume FileBlocks FilesKeyPrefix blocks reg pool appId profileId

/// True if the binding is armed for the registry's current generation and no volume
/// of an ended generation or a failed launch still awaits deletion. Changes nothing and never retries a deletion;
/// the next attach does. Check it right after a reset, which itself reports success
/// even if the old volume could not be deleted. False once closed or uninstalled.
/// Says nothing about free space: provisioning can still fail at attach.
let ready (binding: Binding) : bool =
    match binding.Token with
    | Some token -> Option.isNone binding.Orphan && isCurrentToken binding token
    | None -> false

/// Lease the volume to one launch. None if the request is not a current launch of
/// the bound profile, if another current launch holds the volume, or on any storage
/// error. The device dies with the launch. The second value flushes and ends this
/// lease only; repeating it is harmless. None for a binding made by bindFiles.
let attach (binding: Binding) (req: AppRunner.LaunchRequest) : (BlockClient.Device * (unit -> unit)) option =
    match binding.Kind with
    | FileBlocks -> None
    | SectorDisk sectors ->
        match leaseVolume binding None req (fun session isLive -> createDevice sectors session isLive) with
        | Some (device, _, finish) -> Some (device, finish)
        | None -> None

/// As attach, for a binding made by bindFiles only: the device transfers whole
/// 4 KiB blocks. The flag is true only if this call provisioned the volume, which
/// is then zeroed. An existing volume is never fresh, even if blank or damaged. A
/// volume provisioned by a call that then returned None is not fresh later either.
let attachFiles (binding: Binding) (req: AppRunner.LaunchRequest) : (BlockClient.Device * bool * (unit -> unit)) option =
    match binding.Kind with
    | SectorDisk _ -> None
    | FileBlocks -> leaseVolume binding None req (fun session isLive -> createFileDevice binding.Blocks session isLive)

/// Both volumes of a profile, leased to one launch that has not started yet.
[<NoEquality; NoComparison>]
type Pair =
    { Disk: BlockClient.Device
      Files: BlockClient.Device
      /// This call provisioned the files volume, so format it. As for attachFiles.
      Fresh: bool
      /// End both leases, files first. Unless committed, then delete each volume that
      /// this call provisioned. Unbind every service from the devices before this.
      /// Repeating it is harmless, and it cannot reach a later launch or generation.
      EndLease: unit -> unit
      /// The launch succeeded: keep both volumes from now on. Call it at once, before
      /// anything else can run. It does nothing once the pair has been rolled back.
      Commit: unit -> unit }

/// Lease a profile's disk, from bind, and its files, from bindFiles, to one launch, or
/// neither. Each is subject to the rules of attach, so both must belong to the profile
/// and generation of the request. None also rolls back whatever this call provisioned.
/// A volume that already existed is never deleted, even if blank or damaged.
/// If a rollback cannot delete a volume, that binding is not ready and refuses to
/// attach until the next attach, reset or close has deleted it.
let attachPair (diskBinding: Binding) (filesBinding: Binding) (req: AppRunner.LaunchRequest) : Pair option =
    match diskBinding.Kind, filesBinding.Kind with
    | SectorDisk sectors, FileBlocks ->
        let diskTrial : Trial = { TrialToken = req.ProfileToken; TrialVolume = None }
        let filesTrial : Trial = { TrialToken = req.ProfileToken; TrialVolume = None }
        let rollBackBoth () =
            rollBack filesBinding filesTrial
            rollBack diskBinding diskTrial
        match leaseVolume diskBinding (Some diskTrial) req (fun session isLive -> createDevice sectors session isLive) with
        | None ->
            // It may have been provisioned and then not opened.
            rollBackBoth ()
            None
        | Some (disk, _, endDisk) ->
            match leaseVolume filesBinding (Some filesTrial) req (fun session isLive -> createFileDevice filesBinding.Blocks session isLive) with
            | None ->
                endDisk ()
                rollBackBoth ()
                None
            | Some (files, fresh, endFiles) ->
                Some
                    { Disk = disk
                      Files = files
                      Fresh = fresh
                      EndLease = fun () ->
                          endFiles ()
                          endDisk ()
                          rollBackBoth ()
                      Commit = fun () ->
                          diskTrial.TrialVolume <- None
                          filesTrial.TrialVolume <- None }
    | _ -> None

/// Provider shutdown: flush and end any lease and stop following the profile. The
/// contents stay, except those of an uncommitted pair. A later reset no longer
/// deletes them, so stop resets first.
let close (binding: Binding) : unit =
    if not binding.Closed then
        endCurrent binding
        condemnLast binding
        // Last chance to delete what has already been condemned.
        if Option.isNone binding.Token then purge binding |> ignore
        binding.Token <- None
        binding.Closed <- true
