module MachinesNt

// NT machines for the machine manager. A machine is a set of AppRunner profiles, one
// for each installed app, which share an id, a name and a mark. No storage, window or
// other authority is shared between the apps of a machine, or between machines.
//
// A private machine has one metadata block in the durable pool. Its id comes from the
// volume id of that block, which the pool never reuses, so neither are the keys of its
// app volumes. NtRunner owns those volumes; they are never opened here.
//
// With a branch store, a new private machine is instead one writable root of that store,
// which holds the files, hives and raw disks of all its apps. It can have one snapshot,
// an immutable root. Older machines keep their volumes, and have no snapshot controls,
// until a reset moves them to the store.
//
// The metadata names the machine's roots. A root is complete before the metadata names
// it, and is deleted only once the metadata no longer does. Its number is the metadata
// revision that first names it, so no number is used twice. Roots which nothing names
// are left by an interruption, and are deleted when the provider is next created.
//
// Reset and delete are recorded before anything is erased. If interrupted, they are
// completed when the provider is next created; until then no app of the machine opens.

open MachineProtocol

/// One installed app, with the host operations for it and nothing else.
[<NoEquality; NoComparison>]
type Installed =
    { Manifest: AppRunner.AppManifest
      /// Identifies the exact installed medium across restarts. Without it the app
      /// opens, but cannot be pinned.
      MediaId: string option
      /// Give a private profile its durable volumes.
      Bind: string -> bool
      /// Instead serve every launch of a private profile, disposable ones too, from what
      /// the callback leases for it, given the size of the app's disk in sectors.
      BindMachine: string -> (AppRunner.LaunchRequest -> int64 -> Result<NtBranches.Lease, string>) -> bool
      /// Those volumes belong to the current generation and nothing awaits deletion.
      Ready: string -> bool
      /// Drop the volume bindings of a profile that was just retired from the registry.
      Forget: string -> unit
      /// Running and stopping workers of exactly this profile generation.
      Workers: AppRunner.ProfileToken -> struct (int * int)
      Stop: AppRunner.ProfileToken -> unit }

/// The one branch store of a provider. It is opened on first need and then kept.
[<NoEquality; NoComparison>]
type Branches =
    private
        { OpenStore: unit -> Result<NtBranches.Store, string>
          mutable Store: NtBranches.Store option
          mutable Ended: bool
          /// Roots which nothing names, but which could not be deleted yet.
          Litter: ResizeArray<string>
          /// Numbers the copies made for disposable runs.
          mutable Runs: int64 }

[<Literal>]
let private KeyPrefix = "/machines/nt/"

/// Where NtBranches keeps its store in the pool.
[<Literal>]
let private StoreKey = "/machines/cow"

[<Literal>]
let private MaxText = 32

// Pending operation, as stored.
[<Literal>]
let private Settled = 0
[<Literal>]
let private Resetting = 1
[<Literal>]
let private Deleting = 2

[<NoEquality; NoComparison>]
type private Slot =
    { Item: Installed
      /// The profile generation this provider itself last created or reset. Any other
      /// profile under the same id is not ours, whatever its labels say.
      mutable Owned: AppRunner.ProfileToken option
      mutable Bound: bool
      /// Bound to the machine's root, not to volumes of its own.
      mutable Shared: bool
      /// Leases of the machine's own root, until their workers have retired. Disposable
      /// runs are not counted, as they have a root each.
      mutable Leases: int }

[<NoEquality; NoComparison>]
type private Vm =
    { /// The profile id. Those of disposable machines repeat after a restart.
      VmId: string
      /// Instance.Id, which never repeats if VmLasting.
      VmPublicId: string
      VmLasting: bool
      VmName: string
      /// The metadata volume. None for a disposable machine.
      VmOwner: BlockLease.OwnerGrant option
      VmSlots: Slot[]
      mutable VmGeneration: int64
      mutable VmMark: string
      mutable VmPending: int
      mutable VmRevision: int64
      /// Has roots in the branch store, and so version 2 metadata.
      mutable VmBranched: bool
      /// The writable root. Zero if there is none yet.
      mutable VmRoot: int64
      /// The snapshot. Zero if there is none.
      mutable VmSnap: int64
      /// A failed write may have reached the disk, so it is not known which state a
      /// restart would find. Nothing may run or be deleted until a write succeeds.
      mutable VmDoubt: bool
      /// The root which that write would have named, or "".
      mutable VmStaged: string
      /// Everything but the metadata has been deleted.
      mutable VmCleared: bool
      mutable VmGone: bool
      /// Counts Stop requests. Each cancels the windows then being opened.
      mutable VmStops: int64
      /// Stop was requested and has not been seen to finish.
      mutable VmHalting: bool }

[<NoEquality; NoComparison>]
type private Counter = { mutable Last: int64 }

type private Meta =
    { MetaRevision: int64
      MetaGeneration: int64
      MetaPending: int
      MetaMark: string
      MetaBranched: bool
      MetaRoot: int64
      MetaSnap: int64 }

// ============================================================================
// Text
// ============================================================================

let private decimal64 (value: int64) : string =
    if value <= 0L then "0"
    else
        let mutable left: int64 = value
        let mutable text: string = ""
        while left > 0L do
            text <- string (char (48 + int (left % 10L))) + text
            left <- left / 10L
        text

/// Printable ASCII without shell metacharacters or '/', so it is safe in a volume
/// key, a profile name and a window mark.
let private validText (text: string) : bool =
    if isNull text || text.Length > MaxText || not (AppRunner.isValidDisplayName text) then false
    else
        let mutable ok: bool = true
        let mutable i: int = 0
        while ok && i < text.Length do
            if text.[i] = '/' then ok <- false
            i <- i + 1
        ok

let private startsWith (text: string) (prefix: string) : bool =
    text.Length >= prefix.Length && text.Substring(0, prefix.Length) = prefix

let private endsWith (text: string) (suffix: string) : bool =
    text.Length >= suffix.Length
    && text.Substring(text.Length - suffix.Length, suffix.Length) = suffix

let private leaseError (error: BlockLease.BlockError) : string =
    match error with
    | BlockLease.PoolFull | BlockLease.QuotaExceeded -> "Storage is full"
    | BlockLease.ReadOnly -> "Storage is read-only"
    | BlockLease.Revoked -> "Storage access was revoked"
    | BlockLease.CorruptMetadata -> "Storage is damaged"
    | BlockLease.IoError -> "Storage could not be read or written"
    | _ -> "Storage refused the request"

let private poolError (error: BlockPool.CatalogError) : string =
    match error with
    | BlockPool.AlreadyExists -> "That name is already used in storage"
    | BlockPool.NotFound -> "The machine's storage is missing"
    | BlockPool.CorruptCatalog -> "The storage catalog is damaged"
    | BlockPool.InvalidName -> "Storage does not accept that name"
    | BlockPool.Lease inner -> leaseError inner

let private log (what: string) (id: string) : unit =
#if !HOST_TEST
    putS "[MACHINES-NT] "; putS what; putS " "; putS id; nl ()
#else
    ignore what
    ignore id
#endif

/// An app was leased this root. For a disposable run it is the copy.
let private logRoot (appId: string) (profileId: string) (root: string) : unit =
#if !HOST_TEST
    putS "[NT-BRANCH] acquired "; putS appId; putS "/"; putS profileId
    putS " root="; putS root; nl ()
#else
    ignore appId
    ignore profileId
    ignore root
#endif

// ============================================================================
// Metadata block
// ============================================================================
// The block holds two copies, at 0 and 2048, written in turn, so a torn write leaves
// the previous copy intact. Little-endian:
//   +0 u32 magic   +4 u32 version   +8 i64 volume id   +16 i64 generation
//   +24 i64 revision   +32 u32 pending   +36 u32 mark length   +40 mark[32], zero-padded
//   +72 u32 CRC-32 of bytes 0..71
// Version 2, for a machine in the branch store, differs from +72 on:
//   +72 i64 root   +80 i64 snapshot, or 0   +88 u32 CRC-32 of bytes 0..87

[<Literal>]
let private Magic = 0x434D544Eu // "NTMC"
[<Literal>]
let private Version = 1u
[<Literal>]
let private BranchVersion = 2u
[<Literal>]
let private CopyBytes = 2048
[<Literal>]
let private MarkOffset = 40
[<Literal>]
let private CrcOffset = 72
[<Literal>]
let private RootOffset = 72
[<Literal>]
let private SnapOffset = 80
[<Literal>]
let private BranchCrcOffset = 88

let private get32 (data: byte[]) (at: int) : uint32 =
    uint32 data.[at]
    ||| (uint32 data.[at + 1] <<< 8)
    ||| (uint32 data.[at + 2] <<< 16)
    ||| (uint32 data.[at + 3] <<< 24)

let private put32 (data: byte[]) (at: int) (value: uint32) : unit =
    data.[at] <- byte (value &&& 0xFFu)
    data.[at + 1] <- byte ((value >>> 8) &&& 0xFFu)
    data.[at + 2] <- byte ((value >>> 16) &&& 0xFFu)
    data.[at + 3] <- byte ((value >>> 24) &&& 0xFFu)

let private get64 (data: byte[]) (at: int) : int64 =
    int64 (get32 data at) ||| (int64 (get32 data (at + 4)) <<< 32)

let private put64 (data: byte[]) (at: int) (value: int64) : unit =
    put32 data at (uint32 (value &&& 0xFFFFFFFFL))
    put32 data (at + 4) (uint32 ((value >>> 32) &&& 0xFFFFFFFFL))

let private crc32 (data: byte[]) (start: int) (count: int) : uint32 =
    let mutable crc: uint32 = 0xFFFFFFFFu
    let mutable i: int = 0
    while i < count do
        crc <- crc ^^^ uint32 data.[start + i]
        let mutable bit: int = 0
        while bit < 8 do
            if (crc &&& 1u) <> 0u then crc <- (crc >>> 1) ^^^ 0xEDB88320u
            else crc <- crc >>> 1
            bit <- bit + 1
        i <- i + 1
    crc ^^^ 0xFFFFFFFFu

let private encodeMeta (data: byte[]) (at: int) (volumeId: int64) (meta: Meta) : unit =
    let mutable i: int = 0
    while i < CopyBytes do
        data.[at + i] <- 0uy
        i <- i + 1
    put32 data at Magic
    put32 data (at + 4) (if meta.MetaBranched then BranchVersion else Version)
    put64 data (at + 8) volumeId
    put64 data (at + 16) meta.MetaGeneration
    put64 data (at + 24) meta.MetaRevision
    put32 data (at + 32) (uint32 meta.MetaPending)
    put32 data (at + 36) (uint32 meta.MetaMark.Length)
    i <- 0
    while i < meta.MetaMark.Length do
        data.[at + MarkOffset + i] <- byte (int meta.MetaMark.[i])
        i <- i + 1
    if meta.MetaBranched then
        put64 data (at + RootOffset) meta.MetaRoot
        put64 data (at + SnapOffset) meta.MetaSnap
        put32 data (at + BranchCrcOffset) (crc32 data at BranchCrcOffset)
    else put32 data (at + CrcOffset) (crc32 data at CrcOffset)

/// The volume id ties a copy to its own machine: one from elsewhere is ignored.
let private decodeMeta (data: byte[]) (at: int) (volumeId: int64) : Meta option =
    let generation: int64 = get64 data (at + 16)
    let revision: int64 = get64 data (at + 24)
    let pending: uint32 = get32 data (at + 32)
    let length: uint32 = get32 data (at + 36)
    let version: uint32 = get32 data (at + 4)
    let branched: bool = version = BranchVersion
    let crcOffset: int = if branched then BranchCrcOffset else CrcOffset
    let root: int64 = if branched then get64 data (at + RootOffset) else 0L
    let snap: int64 = if branched then get64 data (at + SnapOffset) else 0L
    // Only a machine still being created, or being deleted, may have no root.
    let sound: bool =
        not branched
        || (root >= 0L && snap >= 0L && root <= revision && snap <= revision
            && (snap = 0L || snap <> root)
            && (root > 0L || (snap = 0L && pending = uint32 Deleting)))
    if get32 data at <> Magic || (version <> Version && not branched) || not sound
       || get32 data (at + crcOffset) <> crc32 data at crcOffset
       || get64 data (at + 8) <> volumeId
       || generation < 1L || revision < 1L
       || pending > 2u || length > uint32 MaxText then None
    else
        let count: int = int length
        let mutable mark: string = ""
        let mutable clean: bool = true
        let mutable i: int = 0
        while i < MaxText do
            let value: int = int data.[at + MarkOffset + i]
            if i < count then
                if value < 32 || value > 126 then clean <- false
                else mark <- mark + string (char value)
            elif value <> 0 then clean <- false
            i <- i + 1
        if not clean || (count > 0 && not (validText mark)) then None
        else
            Some { MetaRevision = revision
                   MetaGeneration = generation
                   MetaPending = int pending
                   MetaMark = mark
                   MetaBranched = branched
                   MetaRoot = root
                   MetaSnap = snap }

let private isBlank (data: byte[]) (at: int) : bool =
    let mutable blank: bool = true
    let mutable i: int = 0
    while blank && i < CopyBytes do
        if data.[at + i] <> 0uy then blank <- false
        i <- i + 1
    blank

/// The newest intact copy, and whether it is known to be the newest ever written: not
/// if the other copy is damaged, which may be a torn write or a later state.
let private readMeta (owner: BlockLease.OwnerGrant) : (Meta * bool) option =
    match BlockLease.delegateSession owner false with
    | BlockLease.Err _ -> None
    | BlockLease.Ok session ->
        match BlockLease.capacity session with
        | BlockLease.Ok blocks when blocks = 1 ->
            let data: byte[] = Array.zeroCreate<byte> BlockLease.BlockSize
            match BlockLease.readBlock session 0 data 0 with
            | BlockLease.Err _ -> None
            | BlockLease.Ok () ->
                let id: int64 = BlockLease.volumeId owner
                match decodeMeta data 0 id, decodeMeta data CopyBytes id with
                | Some a, Some b -> Some ((if a.MetaRevision >= b.MetaRevision then a else b), true)
                | Some a, None -> Some (a, isBlank data CopyBytes)
                | None, Some b -> Some (b, isBlank data 0)
                | None, None -> None
        | _ -> None

let private writeMeta (owner: BlockLease.OwnerGrant) (meta: Meta) : Result<unit, string> =
    match BlockLease.delegateSession owner true with
    | BlockLease.Err e -> Error (leaseError e)
    | BlockLease.Ok session ->
        let data: byte[] = Array.zeroCreate<byte> BlockLease.BlockSize
        match BlockLease.readBlock session 0 data 0 with
        | BlockLease.Err e -> Error (leaseError e)
        | BlockLease.Ok () ->
            let at: int = int (meta.MetaRevision % 2L) * CopyBytes
            encodeMeta data at (BlockLease.volumeId owner) meta
            match BlockLease.writeBlock session 0 data 0 with
            | BlockLease.Err e -> Error (leaseError e)
            | BlockLease.Ok () ->
                match BlockLease.flush session with
                | BlockLease.Err e -> Error (leaseError e)
                | BlockLease.Ok () -> Ok ()

let private current (vm: Vm) : Meta =
    { MetaRevision = vm.VmRevision
      MetaGeneration = vm.VmGeneration
      MetaPending = vm.VmPending
      MetaMark = vm.VmMark
      MetaBranched = vm.VmBranched
      MetaRoot = vm.VmRoot
      MetaSnap = vm.VmSnap }

let private adopt (vm: Vm) (meta: Meta) : unit =
    vm.VmRevision <- meta.MetaRevision
    vm.VmGeneration <- meta.MetaGeneration
    vm.VmPending <- meta.MetaPending
    vm.VmMark <- meta.MetaMark
    vm.VmBranched <- meta.MetaBranched
    vm.VmRoot <- meta.MetaRoot
    vm.VmSnap <- meta.MetaSnap

/// The machine changes only if its metadata did. A disposable machine has none. The
/// revision in next is ignored. After an error the old state holds, on the disk too
/// unless the machine is left in doubt.
let private save (vm: Vm) (next: Meta) : Result<unit, string> =
    let revision: int64 = vm.VmRevision + 1L
    let changed: Meta = { next with MetaRevision = revision }
    match vm.VmOwner with
    | None ->
        adopt vm changed
        Ok ()
    | Some owner ->
        match writeMeta owner changed with
        | Ok () ->
            adopt vm changed
            vm.VmDoubt <- false
            Ok ()
        | Error e ->
            if vm.VmRevision > 0L then
                // Put the old state where the new one may have landed.
                let old: Meta = { current vm with MetaRevision = revision }
                match writeMeta owner old with
                | Ok () ->
                    vm.VmRevision <- revision
                    vm.VmDoubt <- false
                | Error _ -> vm.VmDoubt <- true
            Error e

/// Repeatable: the name may already be gone although freeing its block failed.
let private dropMeta (pool: BlockPool.Catalog option) (vm: Vm) : Result<unit, string> =
    match pool, vm.VmOwner with
    | Some cat, Some owner ->
        let key: string = KeyPrefix + vm.VmName
        match BlockPool.uninstallVolume cat key with
        | BlockPool.Ok () -> Ok ()
        | BlockPool.Err error ->
            match BlockPool.openOwner cat key with
            | BlockPool.Err BlockPool.NotFound ->
                match BlockLease.deleteVolume owner with
                | BlockLease.Ok () | BlockLease.Err BlockLease.Revoked -> Ok ()
                | BlockLease.Err e -> Error (leaseError e)
            | _ -> Error (poolError error)
    | _ -> Ok ()

/// Delete app volumes that no binding deleted, such as those of an app which is no
/// longer installed. Call only when every bound profile has already been erased.
/// Profile ids of private machines are never reused, so the match is exact. Volumes
/// of an app whose live profile is foreign belong to that profile and are left alone.
let private dropLeftovers (pool: BlockPool.Catalog option) (foreign: string -> bool) (vm: Vm) : Result<unit, string> =
    match pool, vm.VmOwner with
    | Some cat, Some _ ->
        let entries: BlockPool.CatalogEntry[] = BlockPool.listEntries cat
        let suffix: string = "/" + vm.VmId
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < entries.Length do
            let name: string = entries.[i].Name
            // The prefixes NtProfile gives to disks and private files.
            if (startsWith name "/nt/" || startsWith name "/wf/") && endsWith name suffix
               && name.Length > 4 + suffix.Length
               && not (foreign (name.Substring(4, name.Length - 4 - suffix.Length))) then
                match BlockPool.uninstallVolume cat name with
                | BlockPool.Ok () -> ()
                | BlockPool.Err e -> problem <- poolError e
            i <- i + 1
        if problem = "" then Ok () else Error problem
    | _ -> Ok ()

// ============================================================================
// Branch store
// ============================================================================

/// openStore is called when a machine first needs the store, and again only after it
/// failed. It may create the store, but must never replace one that it cannot read.
let branches (openStore: unit -> Result<NtBranches.Store, string>) : Branches =
    { OpenStore = openStore
      Store = None
      Ended = false
      Litter = ResizeArray<string>()
      Runs = 0L }

let private unlitter (owner: Branches) (name: string) : unit =
    let mutable i: int = owner.Litter.Count - 1
    while i >= 0 do
        if owner.Litter.[i] = name then owner.Litter.RemoveAt i
        i <- i - 1

/// Delete a root which no metadata names. After an error it is tried again later.
let private discard (owner: Branches) (name: string) : Result<unit, string> =
    let dropped: Result<unit, string> =
        match owner.Store with
        | Some store -> NtBranches.drop store name
        | None -> Error "Its storage is unavailable"
    unlitter owner name
    match dropped with
    | Ok () -> Ok ()
    | Error e ->
        owner.Litter.Add name
        Error e

let private tidy (owner: Branches) : unit =
    let names: string[] = owner.Litter.ToArray()
    let mutable i: int = 0
    while i < names.Length do
        discard owner names.[i] |> ignore
        i <- i + 1

/// Permanent, and harmless to repeat. Call it once every worker has retired, and
/// before the pool closes.
let closeBranches (owner: Branches) : unit =
    if not owner.Ended then
        owner.Ended <- true
        match owner.Store with
        | Some store ->
            tidy owner
            owner.Store <- None
            NtBranches.close store
        | None -> ()

/// Make a root which nothing names yet, or leave nothing of it.
let private stage (owner: Branches) (name: string) (make: unit -> Result<unit, string>) : Result<unit, string> =
    // An earlier attempt may have left one.
    match discard owner name with
    | Error e -> Error e
    | Ok () ->
        match make () with
        | Ok () -> Ok ()
        | Error e ->
            discard owner name |> ignore
            Error e

/// Machine ids are letters and digits, so no machine's prefix starts another's.
let private rootPrefix (vm: Vm) : string = vm.VmId + "-"

let private rootName (vm: Vm) (number: int64) : string = rootPrefix vm + decimal64 number

/// Delete every root of the machine that its metadata does not name, or every one if
/// it is being deleted. The metadata must be known to be the newest.
let private sweep (owner: Branches) (store: NtBranches.Store) (vm: Vm) : Result<unit, string> =
    match NtBranches.list store with
    | Error e -> Error e
    | Ok roots ->
        let keep: bool = vm.VmPending <> Deleting
        let root: string = if keep && vm.VmRoot > 0L then rootName vm vm.VmRoot else ""
        let snap: string = if keep && vm.VmSnap > 0L then rootName vm vm.VmSnap else ""
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < roots.Length do
            let (name, _) = roots.[i]
            if startsWith name (rootPrefix vm) && name <> root && name <> snap then
                match discard owner name with
                | Ok () -> ()
                | Error e -> problem <- e
            i <- i + 1
        if problem = "" then Ok () else Error problem

/// The machine id in a root name: 'm' and digits before a '-'. "" for any other name.
let private rootMachine (name: string) : string =
    let mutable at: int = 1
    while at < name.Length && name.[at] >= '0' && name.[at] <= '9' do at <- at + 1
    if at > 1 && at < name.Length && name.[0] = 'm' && name.[at] = '-' then name.Substring(0, at) else ""

/// Delete the roots of machines whose metadata volume is gone. One that is there but
/// cannot be read still protects its roots.
let private dropStrangers (owner: Branches) (store: NtBranches.Store) (entries: BlockPool.CatalogEntry[]) : unit =
    match NtBranches.list store with
    | Error _ -> ()
    | Ok roots ->
        let mutable i: int = 0
        while i < roots.Length do
            let (name, _) = roots.[i]
            let id: string = rootMachine name
            let mutable known: bool = (id = "")
            let mutable k: int = 0
            while not known && k < entries.Length do
                if startsWith entries.[k].Name KeyPrefix && "m" + decimal64 entries.[k].VolumeId = id then known <- true
                k <- k + 1
            if not known then discard owner name |> ignore
            i <- i + 1

// ============================================================================
// Provider
// ============================================================================

let private textField (label: string) (value: string) (least: int) : Field =
    { Key = "text"; Label = label; Kind = Text; Value = value; Choices = [||]; Min = least; Max = MaxText }

/// Private machines are recovered here. pool must be durable; without one, private
/// machines are refused rather than kept in memory. nonce must differ for every
/// provider ever created; without one, disposable machines cannot be pinned.
/// With store, new private machines are roots of it, and are refused while it cannot be
/// opened. It must lie in pool under StoreKey, and is opened here only if already there.
/// The caller keeps store, and closes it after every worker. Without it, new private
/// machines get volumes of their own, and existing roots stay unavailable.
let provide
    (reg: AppRunner.Registry<'W, 'P>)
    (pool: BlockPool.Catalog option)
    (apps: Installed[])
    (nonce: string option)
    (store: Branches option)
    (live: unit -> bool)
    (openWindow: string -> (int -> int -> 'W -> AppRunner.ArResult<'P>) -> Result<string, string>)
    : Provider =
    let machines: ResizeArray<Vm> = ResizeArray<Vm>()
    let serial: Counter = { Last = 0L }
    let owner: Branches =
        match store with
        | Some given -> given
        | None -> branches (fun () -> Error "There is no branch store")

    let openStore () : Result<NtBranches.Store, string> =
        match owner.Store with
        | Some opened -> Ok opened
        | None ->
            if owner.Ended then Error "NT is closed"
            else
                match owner.OpenStore () with
                | Error e -> Error e
                | Ok opened ->
                    owner.Store <- Some opened
                    Ok opened

    let makeVm (id: string) (name: string) (owner: BlockLease.OwnerGrant option) : Vm =
        // Volume ids are never reused, but a disposable machine's serial number is.
        let struct (publicId, lasting) =
            match owner, nonce with
            | Some _, _ -> struct (id, true)
            | None, Some fresh when fresh <> "" -> struct (id + "-" + fresh, true)
            | _ -> struct (id, false)
        { VmId = id
          VmPublicId = publicId
          VmLasting = lasting
          VmName = name
          VmOwner = owner
          VmSlots =
            Array.init apps.Length (fun (i: int) ->
                ({ Item = apps.[i]; Owned = None; Bound = false; Shared = false; Leases = 0 } : Slot))
          VmGeneration = 1L
          VmMark = ""
          VmPending = Settled
          VmRevision = 0L
          VmBranched = false
          VmRoot = 0L
          VmSnap = 0L
          VmDoubt = false
          VmStaged = ""
          VmCleared = false
          VmGone = false
          VmStops = 0L
          VmHalting = false }

    /// The slot's own profile, if it is still the registry's current one.
    let tokenOf (vm: Vm) (slot: Slot) : AppRunner.ProfileToken option =
        match slot.Owned, AppRunner.profileLifetime reg slot.Item.Manifest.AppId vm.VmId with
        | Some mine, Some (_, current, _) when AppRunner.sameProfileToken mine current -> Some mine
        | _ -> None

    /// Call only with the result of this provider's own create or reset.
    let own (vm: Vm) (slot: Slot) (made: AppRunner.ProfileSpec) : unit =
        slot.Owned <-
            match AppRunner.profileLifetime reg slot.Item.Manifest.AppId vm.VmId with
            // Reset callbacks may have changed the profile again. Generations never repeat.
            | Some (spec, token, _) when spec.Generation = made.Generation -> Some token
            | _ -> None

    /// The app has a live profile under this machine's id which is not the machine's.
    let foreignProfile (vm: Vm) (appId: string) : bool =
        if Option.isNone (AppRunner.profileLifetime reg appId vm.VmId) then false
        else
            let mutable mine: bool = false
            let mutable i: int = 0
            while i < vm.VmSlots.Length do
                let slot: Slot = vm.VmSlots.[i]
                if slot.Item.Manifest.AppId = appId && Option.isSome (tokenOf vm slot) then mine <- true
                i <- i + 1
            not mine

    // By the exact token, so workers that outlive their profile still count.
    let slotWorkers (slot: Slot) : struct (int * int) =
        match slot.Owned with
        | Some token -> slot.Item.Workers token
        | None -> struct (0, 0)

    let workers (vm: Vm) : struct (int * int) =
        let mutable running: int = 0
        let mutable stopping: int = 0
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            let struct (r, s) = slotWorkers vm.VmSlots.[i]
            running <- running + r
            stopping <- stopping + s
            i <- i + 1
        struct (running, stopping)

    // ---- Roots ----

    /// End any doubt about what the disk holds, by writing the current state again.
    let certain (vm: Vm) : Result<unit, string> =
        if not vm.VmDoubt then Ok ()
        else
            match save vm (current vm) with
            | Error e -> Error ("This machine's state could not be recorded. " + e)
            | Ok () ->
                let staged: string = vm.VmStaged
                vm.VmStaged <- ""
                if staged <> "" then discard owner staged |> ignore
                Ok ()

    /// Save a state which names a newly staged root. Only when this succeeds may a root
    /// that the state no longer names be deleted.
    let publish (vm: Vm) (staged: string) (next: Meta) : Result<unit, string> =
        match save vm next with
        | Ok () ->
            // Update the other copy too. Until then, losing the first would bring back
            // the earlier state, whose roots may be gone.
            save vm (current vm) |> ignore
            Ok ()
        | Error e ->
            // In doubt, the disk may name the new root, so both must stay.
            if vm.VmDoubt then vm.VmStaged <- staged
            elif staged <> "" then discard owner staged |> ignore
            Error e

    /// The machine's published root is there and may be used.
    let rootReady (vm: Vm) : bool =
        match owner.Store with
        | Some opened -> not vm.VmDoubt && vm.VmRoot > 0L && NtBranches.available opened (rootName vm vm.VmRoot)
        | None -> false

    let snapReady (vm: Vm) : bool =
        match owner.Store with
        | Some opened when vm.VmSnap > 0L ->
            match NtBranches.list opened with
            | Error _ -> false
            | Ok roots ->
                let name: string = rootName vm vm.VmSnap
                let mutable found: bool = false
                let mutable i: int = 0
                while i < roots.Length do
                    let (other, writable) = roots.[i]
                    if other = name && not writable then found <- true
                    i <- i + 1
                found
        | _ -> false

    let storageReady (vm: Vm) (slot: Slot) : bool =
        Option.isNone vm.VmOwner
        || (slot.Bound && slot.Item.Ready vm.VmId && (not vm.VmBranched || (slot.Shared && rootReady vm)))

    /// Some app may still be writing to the machine's own root.
    let rootLeased (vm: Vm) : bool =
        let mutable leased: bool = false
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            if vm.VmSlots.[i].Leases > 0 then leased <- true
            i <- i + 1
        leased

    /// Empty if this is a current launch of exactly the profile that the machine owns.
    /// A request is a record that its holder can alter, so its labels must agree too.
    let admission (vm: Vm) (slot: Slot) (req: AppRunner.LaunchRequest) : string =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        if not (live ()) then "NT is closed"
        elif vm.VmGone || vm.VmPending <> Settled || not vm.VmBranched then "this machine has changed"
        elif not (rootReady vm) then "this machine's storage is unavailable"
        elif not (req.IsCurrent ()) then "the launch has ended"
        else
            match tokenOf vm slot, AppRunner.getProfile reg app.AppId vm.VmId with
            | Some mine, Some spec when AppRunner.sameProfileToken mine req.ProfileToken ->
                let kept: bool =
                    match spec.Mode with
                    | AppRunner.PrivatePersistent -> true
                    | AppRunner.Disposable -> false
                let ownPath: bool = req.Profile.VfsRootPath = spec.VfsRootPath
                let pathFits: bool =
                    match req.Profile.Mode with
                    | AppRunner.PrivatePersistent -> ownPath
                    | AppRunner.Disposable -> not ownPath
                if kept && pathFits && spec.Active && req.Profile.Active
                   && req.App.AppId = app.AppId && req.Profile.AppId = app.AppId
                   && req.Profile.ProfileId = vm.VmId && req.Profile.Generation = spec.Generation then ""
                else "the launch does not match its profile"
            | _ -> "the launch is not of this machine's profile"

    /// Run after once, when the lease is first released.
    let releasing (lease: NtBranches.Lease) (after: unit -> unit) : NtBranches.Lease =
        let released: Counter = { Last = 0L }
        { lease with
            Release = fun () ->
                if released.Last = 0L then
                    released.Last <- 1L
                    lease.Release ()
                    after () }

    /// Lease the machine's root to one launch, or a copy of it to a disposable one. The
    /// copy is deleted when its lease is released, and at once if there is none.
    let acquire (vm: Vm) (slot: Slot) (req: AppRunner.LaunchRequest) (sectors: int64) : Result<NtBranches.Lease, string> =
        let refusal: string = admission vm slot req
        match owner.Store with
        | None -> Error "this machine's storage is unavailable"
        | Some _ when refusal <> "" -> Error refusal
        | Some opened ->
            let appId: string = slot.Item.Manifest.AppId
            let root: string = rootName vm vm.VmRoot
            match req.Profile.Mode with
            | AppRunner.PrivatePersistent ->
                if slot.Leases > 0 then Error "the app is still using this machine"
                else
                    match NtBranches.acquire opened root appId sectors req.IsCurrent with
                    | Error e -> Error e
                    | Ok lease ->
                        logRoot appId vm.VmId root
                        slot.Leases <- slot.Leases + 1
                        Ok (releasing lease (fun () -> slot.Leases <- slot.Leases - 1))
            | AppRunner.Disposable ->
                if rootLeased vm then Error "the machine is in use"
                else
                    tidy owner
                    owner.Runs <- owner.Runs + 1L
                    let copy: string = rootPrefix vm + "t" + decimal64 owner.Runs
                    match stage owner copy (fun () -> NtBranches.clone opened root copy) with
                    | Error e -> Error e
                    | Ok () ->
                        match NtBranches.acquire opened copy appId sectors req.IsCurrent with
                        | Error e ->
                            discard owner copy |> ignore
                            Error e
                        | Ok lease ->
                            logRoot appId vm.VmId copy
                            Ok (releasing lease (fun () -> discard owner copy |> ignore))

    // ---- Profiles ----

    /// Create and bind whatever is missing. One app's failure does not stop the others.
    let arm (vm: Vm) : Result<unit, string> =
        let mode: AppRunner.InstanceMode =
            if Option.isSome vm.VmOwner then AppRunner.PrivatePersistent else AppRunner.Disposable
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            let slot: Slot = vm.VmSlots.[i]
            let app: AppRunner.AppManifest = slot.Item.Manifest
            if Option.isNone (tokenOf vm slot) then
                // Fails if the id is taken: an existing profile is never adopted.
                match AppRunner.createProfileWithMode reg app.AppId vm.VmId vm.VmName mode with
                | AppRunner.Ok made ->
                    own vm slot made
                    slot.Bound <- false
                | AppRunner.Err e -> problem <- app.Name + ": " + e
            if Option.isSome vm.VmOwner && not slot.Bound && Option.isSome (tokenOf vm slot) then
                slot.Bound <-
                    if vm.VmBranched then slot.Item.BindMachine vm.VmId (acquire vm slot)
                    else slot.Item.Bind vm.VmId
                slot.Shared <- slot.Bound && vm.VmBranched
                if not slot.Bound then problem <- app.Name + ": durable storage is unavailable"
            i <- i + 1
        if problem = "" then Ok () else Error problem

    let retireSlot (vm: Vm) (slot: Slot) : Result<unit, string> =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        match tokenOf vm slot with
        | None -> Ok ()
        | Some token ->
            match AppRunner.setProfileActive reg app.AppId vm.VmId false with
            | AppRunner.Err e -> Error (app.Name + ": " + e)
            | AppRunner.Ok _ ->
                match AppRunner.retireProfile reg app.AppId vm.VmId token with
                | AppRunner.Err e -> Error (app.Name + ": " + e)
                | AppRunner.Ok () ->
                    slot.Owned <- None
                    slot.Bound <- false
                    slot.Shared <- false
                    slot.Item.Forget vm.VmId
                    Ok ()

    /// Give a new profile, which has no capabilities, another one's limits.
    let limit (vm: Vm) (slot: Slot) (netPolicy: string) (active: bool) : Result<unit, string> =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        match AppRunner.setProfileNetPolicy reg app.AppId vm.VmId netPolicy with
        | AppRunner.Err e -> Error (app.Name + ": " + e)
        | AppRunner.Ok _ ->
            if active then Ok ()
            else
                match AppRunner.setProfileActive reg app.AppId vm.VmId false with
                | AppRunner.Err e -> Error (app.Name + ": " + e)
                | AppRunner.Ok _ -> Ok ()

    /// Limit each app of a branch as in the machine it came from.
    let limitAs (source: Vm) (vm: Vm) : Result<unit, string> =
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            if Option.isSome (tokenOf source source.VmSlots.[i]) then
                match AppRunner.getProfile reg apps.[i].Manifest.AppId source.VmId with
                | None -> ()
                | Some spec ->
                    match limit vm vm.VmSlots.[i] spec.NetPolicy spec.Active with
                    | Ok () -> ()
                    | Error e -> problem <- e
            i <- i + 1
        if problem = "" then Ok () else Error problem

    /// Replace a profile that is bound to its own volumes, which deletes them, by one
    /// that can be bound to the machine's root. A binding cannot be changed.
    let convertSlot (vm: Vm) (slot: Slot) : Result<unit, string> =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        let active: bool =
            match AppRunner.getProfile reg app.AppId vm.VmId with
            | Some spec -> spec.Active
            | None -> true
        match retireSlot vm slot with
        | Error e -> Error e
        | Ok () ->
            match AppRunner.createProfileWithMode reg app.AppId vm.VmId vm.VmName AppRunner.PrivatePersistent with
            | AppRunner.Err e -> Error (app.Name + ": " + e)
            | AppRunner.Ok made ->
                own vm slot made
                // As after a reset.
                limit vm slot "off" active

    /// Remove the machine's own profiles from the registry, never a foreign one. The
    /// machine is gone only once all are removed; after an error, call it again.
    let retire (vm: Vm) : Result<unit, string> =
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            match retireSlot vm vm.VmSlots.[i] with
            | Ok () -> ()
            | Error e -> problem <- e
            i <- i + 1
        if problem <> "" then Error problem
        else
            vm.VmGone <- true
            Ok ()

    /// End the current generation of every app, with its entries, pins and launches. The
    /// machine's root is not touched.
    let renew (vm: Vm) : Result<unit, string> =
        let mutable problem: string = ""
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            let slot: Slot = vm.VmSlots.[i]
            let app: AppRunner.AppManifest = slot.Item.Manifest
            // Without its own profile there is nothing to end, only leftovers.
            if Option.isSome (tokenOf vm slot) && vm.VmBranched && not slot.Shared then
                match convertSlot vm slot with
                | Ok () -> ()
                | Error e -> problem <- e
            elif Option.isSome (tokenOf vm slot) then
                match AppRunner.resetProfile reg app.AppId vm.VmId with
                | AppRunner.Err e -> problem <- app.Name + ": " + e
                | AppRunner.Ok made ->
                    own vm slot made
                    if slot.Bound && not (slot.Item.Ready vm.VmId) then
                        problem <- app.Name + ": old storage could not be deleted"
            i <- i + 1
        if problem <> "" then Error problem else Ok ()

    /// End every generation and verify that all storage is gone, except the roots that
    /// the metadata names.
    let wipe (vm: Vm) : Result<unit, string> =
        match renew vm with
        | Error e -> Error e
        | Ok () ->
            match dropLeftovers pool (foreignProfile vm) vm with
            | Error e -> Error e
            | Ok () ->
                match owner.Store with
                | Some opened -> sweep owner opened vm
                | None -> if vm.VmBranched then Error "Its storage is unavailable" else Ok ()

    // ---- Transitions ----
    // The pending operation has been saved before either of these runs.

    let finishReset (vm: Vm) : Result<unit, string> =
        let wiped: Result<unit, string> =
            // Its new root was complete before the reset was recorded.
            if vm.VmBranched && not (rootReady vm) then Error "Its storage is unavailable" else wipe vm
        match wiped with
        | Error e -> Error e
        | Ok () ->
            match arm vm with
            | Error e -> Error e
            | Ok () ->
                match save vm { current vm with MetaPending = Settled } with
                | Error e -> Error e
                | Ok () ->
                    log "reset" vm.VmId
                    Ok ()

    let finishDelete (vm: Vm) : Result<unit, string> =
        let wiped: Result<unit, string> = if vm.VmCleared then Ok () else wipe vm
        match wiped with
        | Error e -> Error e
        | Ok () ->
            vm.VmCleared <- true
            match dropMeta pool vm with
            | Error e -> Error e
            | Ok () ->
                match retire vm with
                // Still listed, so that Delete can try again.
                | Error e -> Error e
                | Ok () ->
                    let mutable i: int = machines.Count - 1
                    while i >= 0 do
                        if machines.[i].VmId = vm.VmId then machines.RemoveAt i
                        i <- i - 1
                    log "deleted" vm.VmId
                    Ok ()

    let whenIdle (vm: Vm) (run: unit -> Result<string, string>) : Result<string, string> =
        let struct (running, stopping) = workers vm
        if running > 0 then Error "Stop this machine first"
        elif stopping > 0 then Error "This machine is still stopping"
        else run ()

    /// Record a reset. In the branch store that needs an empty root first, and an older
    /// machine moves there now. If it cannot, it is reset where it is.
    let beginReset (vm: Vm) : Result<unit, string> =
        let next: Meta = { current vm with MetaGeneration = vm.VmGeneration + 1L; MetaPending = Resetting }
        let target: Result<NtBranches.Store, string> =
            if Option.isSome vm.VmOwner && Option.isSome store then openStore ()
            else Error "Its storage is unavailable"
        match target with
        | Error e -> if vm.VmBranched then Error e else save vm next
        | Ok opened ->
            let number: int64 = vm.VmRevision + 1L
            let root: string = rootName vm number
            match stage owner root (fun () -> NtBranches.create opened root) with
            | Error e -> if vm.VmBranched then Error e else save vm next
            | Ok () -> publish vm root { next with MetaBranched = true; MetaRoot = number; MetaSnap = 0L }

    let reset (vm: Vm) : Result<string, string> =
        whenIdle vm (fun () ->
            let mutable replaced: bool = false
            let mutable i: int = 0
            while i < vm.VmSlots.Length do
                if foreignProfile vm vm.VmSlots.[i].Item.Manifest.AppId then replaced <- true
                i <- i + 1
            // Refused before anything is recorded, as such a reset could not finish.
            if replaced then Error "An app profile was replaced outside this machine, so it can only be deleted"
            else
                match certain vm with
                | Error e -> Error e
                | Ok () ->
                    // The new generation revokes every earlier entry, action and pin.
                    match beginReset vm with
                    | Error e -> Error e
                    | Ok () ->
                        match finishReset vm with
                        | Error e -> Error ("Reset is incomplete. " + e)
                        | Ok () ->
                            if Option.isSome store && Option.isSome vm.VmOwner && not vm.VmBranched then
                                Ok ("Reset " + vm.VmName + ". There is no room for snapshots, or their storage is unavailable")
                            else Ok ("Reset " + vm.VmName))

    let delete (vm: Vm) : Result<string, string> =
        whenIdle vm (fun () ->
            let marked: Result<unit, string> =
                // Its metadata may be gone already.
                if vm.VmCleared then Ok ()
                elif vm.VmBranched && Option.isNone owner.Store then Error "This machine's storage is unavailable"
                else
                    match certain vm with
                    | Error e -> Error e
                    | Ok () ->
                        save vm { current vm with MetaGeneration = vm.VmGeneration + 1L; MetaPending = Deleting }
            match marked with
            | Error e -> Error e
            | Ok () ->
                match finishDelete vm with
                | Ok () -> Ok ("Deleted " + vm.VmName)
                | Error e -> Error ("Delete is incomplete. " + e))

    let stop (vm: Vm) : Result<string, string> =
        // First, so that no window still being opened can start an app afterwards.
        vm.VmStops <- vm.VmStops + 1L
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            match vm.VmSlots.[i].Owned with
            | Some token -> vm.VmSlots.[i].Item.Stop token
            | None -> ()
            i <- i + 1
        let struct (running, stopping) = workers vm
        if running > 0 then Error "Some apps could not be stopped"
        elif stopping > 0 then
            vm.VmHalting <- true
            Ok ("Stopping " + vm.VmName)
        else
            vm.VmHalting <- false
            log "stopped" vm.VmId
            Ok ("Stopped " + vm.VmName)

    // ---- Creation ----

    let nameProblem (name: string) : string =
        let mutable used: bool = false
        let mutable i: int = 0
        while i < machines.Count do
            if machines.[i].VmName = name then used <- true
            i <- i + 1
        if used then "A machine with that name already exists" else ""

    let badText: string = "Use up to 32 letters, digits, spaces, dots or dashes"

    /// Undo a creation that failed with e, before anything of it could run.
    let abandon (vm: Vm) (e: string) : Result<string, string> =
        let undone: Result<unit, string> =
            match dropMeta pool vm with
            | Error undo -> Error undo
            | Ok () ->
                vm.VmCleared <- true
                retire vm
        match undone with
        | Ok () -> Error e
        | Error undo ->
            // Keep it in view so that Delete can try again.
            vm.VmPending <- Deleting
            machines.Add vm
            Error (e + ". The new machine could not be removed: " + undo)

    /// As abandon, for a machine that may already have a root.
    let abandonBranched (vm: Vm) (e: string) : Result<string, string> =
        // Recorded first, so that a restart does not find a machine without its root.
        let marked: Result<unit, string> =
            if vm.VmRevision = 0L || (vm.VmPending = Deleting && not vm.VmDoubt) then Ok ()
            else save vm { current vm with MetaPending = Deleting }
        vm.VmPending <- Deleting
        let undone: Result<unit, string> =
            match marked with
            | Error undo -> Error undo
            | Ok () -> finishDelete vm
        match undone with
        | Ok () -> Error e
        | Error undo ->
            machines.Add vm
            Error (e + ". The new machine could not be removed: " + undo)

    /// A new machine whose root is what make puts under the name it is given. limits
    /// runs once its profiles exist, before anything can start in them.
    let createBranched (cat: BlockPool.Catalog) (name: string) (mark: string)
                       (make: string -> Result<unit, string>) (limits: Vm -> Result<unit, string>)
                       : Result<string, string> =
        match BlockPool.provisionVolume cat (KeyPrefix + name) 1 1 with
        | BlockPool.Err e -> Error (poolError e)
        | BlockPool.Ok grant ->
            let vm: Vm = makeVm ("m" + decimal64 (BlockLease.volumeId grant)) name (Some grant)
            let rooted: Result<unit, string> =
                // Until its root is published, a restart deletes whatever there is of it.
                match save vm { current vm with MetaMark = mark; MetaPending = Deleting; MetaBranched = true } with
                | Error e -> Error e
                | Ok () ->
                    let number: int64 = vm.VmRevision + 1L
                    let root: string = rootName vm number
                    match stage owner root (fun () -> make root) with
                    | Error e -> Error e
                    | Ok () -> publish vm root { current vm with MetaPending = Settled; MetaRoot = number }
            let made: Result<unit, string> =
                match rooted with
                | Error e -> Error e
                | Ok () ->
                    match arm vm with
                    | Error e -> Error e
                    | Ok () -> limits vm
            match made with
            | Ok () ->
                machines.Add vm
                Ok ("Created " + name)
            | Error e -> abandonBranched vm e

    let createPrivate (name: string) : Result<string, string> =
        match pool with
        | None -> Error "Private machines need durable storage, which is unavailable"
        | Some cat when Option.isSome store ->
            // Never volumes of its own instead, nor anything in memory.
            match openStore () with
            | Error e -> Error ("Private machines are unavailable: " + e)
            | Ok opened -> createBranched cat name "" (NtBranches.create opened) (fun (_: Vm) -> Ok ())
        | Some cat ->
            match BlockPool.provisionVolume cat (KeyPrefix + name) 1 1 with
            | BlockPool.Err e -> Error (poolError e)
            | BlockPool.Ok grant ->
                let vm: Vm = makeVm ("m" + decimal64 (BlockLease.volumeId grant)) name (Some grant)
                let made: Result<unit, string> =
                    match save vm (current vm) with
                    | Error e -> Error e
                    | Ok () -> arm vm
                match made with
                | Ok () ->
                    machines.Add vm
                    Ok ("Created " + name)
                | Error e -> abandon vm e

    let createDisposable (name: string) : Result<string, string> =
        serial.Last <- serial.Last + 1L
        let vm: Vm = makeVm ("d" + decimal64 serial.Last) name None
        match arm vm with
        | Ok () ->
            machines.Add vm
            Ok ("Created " + name)
        | Error e -> abandon vm e

    let createAction (label: string) (detail: string) (make: string -> Result<string, string>) : Action =
        { Label = label
          Detail = detail
          Section = "New"
          Destructive = false
          Fields = [| textField "Name" "" 1 |]
          Invoke = fun (values: string[]) ->
              if not (live ()) then Error "NT is closed"
              elif values.Length <> 1 || not (validText values.[0]) then Error badText
              else
                  let problem: string = nameProblem values.[0]
                  if problem <> "" then Error problem else make values.[0] }

    // ---- Snapshots and branches ----

    /// An app's profile was replaced or removed by someone else.
    let disowned (vm: Vm) : bool =
        let mutable lost: bool = false
        let mutable i: int = 0
        while i < vm.VmSlots.Length do
            let slot: Slot = vm.VmSlots.[i]
            if foreignProfile vm slot.Item.Manifest.AppId
               || (Option.isSome slot.Owned && Option.isNone (tokenOf vm slot)) then lost <- true
            i <- i + 1
        lost

    /// Run something on the machine's roots while nothing else can use them.
    let onRoots (vm: Vm) (run: BlockPool.Catalog -> NtBranches.Store -> Result<string, string>) : Result<string, string> =
        whenIdle vm (fun () ->
            if vm.VmPending <> Settled then Error "This machine must be reset or deleted first"
            elif disowned vm then Error "An app profile was replaced outside this machine"
            else
                match certain vm with
                | Error e -> Error e
                | Ok () ->
                    match pool, owner.Store with
                    | Some cat, Some opened when vm.VmBranched && rootReady vm ->
                        if rootLeased vm || not (NtBranches.idle opened (rootName vm vm.VmRoot)) then
                            Error "This machine's storage is still in use"
                        else
                            tidy owner
                            run cat opened
                    | _ -> Error "This machine's storage is unavailable")

    let takeSnapshot (vm: Vm) : Result<string, string> =
        onRoots vm (fun (_: BlockPool.Catalog) (opened: NtBranches.Store) ->
            let old: int64 = vm.VmSnap
            let number: int64 = vm.VmRevision + 1L
            let snap: string = rootName vm number
            match stage owner snap (fun () -> NtBranches.snapshot opened (rootName vm vm.VmRoot) snap) with
            | Error e -> Error e
            | Ok () ->
                match publish vm snap { current vm with MetaSnap = number } with
                | Error e -> Error e
                | Ok () ->
                    if old > 0L then discard owner (rootName vm old) |> ignore
                    log "snapshot of" vm.VmId
                    Ok ("Saved a snapshot of " + vm.VmName))

    let onSnapshot (vm: Vm) (run: BlockPool.Catalog -> NtBranches.Store -> string -> Result<string, string>) : Result<string, string> =
        onRoots vm (fun (cat: BlockPool.Catalog) (opened: NtBranches.Store) ->
            if not (snapReady vm) then Error "The snapshot is unavailable"
            else run cat opened (rootName vm vm.VmSnap))

    let rollBack (vm: Vm) : Result<string, string> =
        onSnapshot vm (fun (_: BlockPool.Catalog) (opened: NtBranches.Store) (snap: string) ->
            let old: string = rootName vm vm.VmRoot
            let number: int64 = vm.VmRevision + 1L
            let root: string = rootName vm number
            match stage owner root (fun () -> NtBranches.clone opened snap root) with
            | Error e -> Error e
            | Ok () ->
                match publish vm root { current vm with MetaGeneration = vm.VmGeneration + 1L; MetaRoot = number } with
                | Error e -> Error e
                | Ok () ->
                    // Published, so from here on it can only go forward.
                    let renewed: Result<unit, string> =
                        match renew vm with
                        | Error e -> Error e
                        | Ok () -> arm vm
                    discard owner old |> ignore
                    log "rolled back" vm.VmId
                    match renewed with
                    | Ok () -> Ok ("Rolled back " + vm.VmName)
                    | Error e -> Error ("Rolled back, but some apps are unavailable. " + e))

    let dropSnapshot (vm: Vm) : Result<string, string> =
        // Not onSnapshot: a snapshot that cannot be read can still be given up.
        onRoots vm (fun (_: BlockPool.Catalog) (_: NtBranches.Store) ->
            let old: string = rootName vm vm.VmSnap
            if vm.VmSnap = 0L then Error "There is no snapshot"
            else
                match publish vm "" { current vm with MetaSnap = 0L } with
                | Error e -> Error e
                | Ok () ->
                    match discard owner old with
                    | Ok () -> Ok ("Deleted the snapshot of " + vm.VmName)
                    | Error e -> Error ("The snapshot was given up, but its data is not erased yet. " + e))

    /// A new machine with the contents of one of this machine's roots. It gets the mark
    /// and the limits of this one, as it holds the same data.
    let branchOff (vm: Vm) (cat: BlockPool.Catalog) (opened: NtBranches.Store) (source: string) (name: string) : Result<string, string> =
        if not (validText name) then Error badText
        else
            let problem: string = nameProblem name
            if problem <> "" then Error problem
            else
                createBranched cat name vm.VmMark (NtBranches.clone opened source) (fun (made: Vm) ->
                    match limitAs vm made with
                    | Error e -> Error e
                    | Ok () ->
                        // The last step, so the new machine is complete.
                        log ("branched " + source + " to") made.VmId
                        Ok ())

    let branch (vm: Vm) (name: string) : Result<string, string> =
        onRoots vm (fun (cat: BlockPool.Catalog) (opened: NtBranches.Store) ->
            branchOff vm cat opened (rootName vm vm.VmRoot) name)

    let branchSnapshot (vm: Vm) (name: string) : Result<string, string> =
        onSnapshot vm (fun (cat: BlockPool.Catalog) (opened: NtBranches.Store) (snap: string) ->
            branchOff vm cat opened snap name)

    // ---- Machine view ----

    /// Empty if this exact machine generation is still current.
    let staleness (vm: Vm) (generation: int64) : string =
        if not (live ()) then "NT is closed"
        elif vm.VmGone || vm.VmGeneration <> generation then "This machine has changed"
        else ""

    let vmAction (vm: Vm) (label: string) (detail: string) (section: string) (destructive: bool)
                 (fields: Field[]) (run: string[] -> Result<string, string>) : Action =
        let generation: int64 = vm.VmGeneration
        // A new snapshot keeps the generation, and so the pins. But whoever chose an
        // action saw the old one, which it could now lose, replace or bring back.
        let snap: int64 = vm.VmSnap
        { Label = label
          Detail = detail
          Section = section
          Destructive = destructive
          Fields = fields
          Invoke = fun (values: string[]) ->
              let stale: string = staleness vm generation
              if stale <> "" then Error stale
              elif vm.VmSnap <> snap then Error "This machine's snapshot has changed"
              elif values.Length <> fields.Length then Error "Invalid request"
              else run values }

    let setMark (vm: Vm) (mark: string) : Result<string, string> =
        if mark <> "" && not (validText mark) then Error badText
        elif vm.VmPending <> Settled then Error "This machine must be reset or deleted first"
        else
            match certain vm with
            | Error e -> Error e
            | Ok () ->
                match save vm { current vm with MetaMark = mark } with
                | Error e -> Error e
                | Ok () -> Ok "Mark saved. It applies to windows opened from now on"

    let vmActions (vm: Vm) (running: int) (stopping: int) : Action[] =
        let list: ResizeArray<Action> = ResizeArray<Action>()
        let idle: bool = running = 0 && stopping = 0
        if running > 0 then
            list.Add (vmAction vm "Stop" "Stop every app in this machine" "Overview" false [||]
                          (fun (_: string[]) -> stop vm))
        if vm.VmPending = Settled then
            list.Add (vmAction vm "Mark" "Text shown on this machine's new windows" "Overview" false
                          [| textField "Mark" vm.VmMark 0 |]
                          (fun (values: string[]) -> setMark vm values.[0]))
        // Offered only if it could run now.
        if idle && vm.VmPending = Settled && vm.VmBranched && rootReady vm && not (rootLeased vm) && not (disowned vm) then
            let replaces: bool = vm.VmSnap > 0L
            list.Add (vmAction vm "Snapshot"
                          (if replaces then "Replace the snapshot with the machine as it is now"
                           else "Keep the machine as it is now, to return to later")
                          "Snapshots" replaces [||]
                          (fun (_: string[]) -> takeSnapshot vm))
            let readable: bool = snapReady vm
            if readable then
                list.Add (vmAction vm "Rollback" "Return every app to the snapshot, and erase all changes since" "Snapshots" true [||]
                              (fun (_: string[]) -> rollBack vm))
            list.Add (vmAction vm "Branch" "Copy the machine as it is now to a new private machine" "Snapshots" false
                          [| textField "Name" "" 1 |]
                          (fun (values: string[]) -> branch vm values.[0]))
            if readable then
                list.Add (vmAction vm "Branch snapshot" "Copy the snapshot to a new private machine" "Snapshots" false
                              [| textField "Name" "" 1 |]
                              (fun (values: string[]) -> branchSnapshot vm values.[0]))
            if replaces then
                list.Add (vmAction vm "Delete snapshot" "Erase the snapshot and keep the machine" "Snapshots" true [||]
                              (fun (_: string[]) -> dropSnapshot vm))
        let erasable: bool = idle && (not vm.VmBranched || Option.isSome owner.Store)
        if erasable && vm.VmPending <> Deleting then
            list.Add (vmAction vm "Reset"
                          (if vm.VmSnap > 0L then "Erase the data of every app in this machine, and its snapshot"
                           else "Erase the data of every app in this machine")
                          "Storage" true [||]
                          (fun (_: string[]) -> reset vm))
        if erasable then
            list.Add (vmAction vm "Delete" "Erase this machine and all its data" "Storage" true [||]
                          (fun (_: string[]) -> delete vm))
        list.ToArray()

    /// Empty if an app may start now, in exactly the profile its entry was made for.
    let unready (vm: Vm) (slot: Slot) (token: AppRunner.ProfileToken) (generation: int64) : string =
        let stale: string = staleness vm generation
        if stale <> "" then stale
        elif vm.VmPending <> Settled then "This machine must be reset or deleted first"
        else
            match certain vm with
            | Error e -> e
            | Ok () ->
                match tokenOf vm slot with
                | None -> "This app's profile is no longer available"
                | Some mine ->
                    if not (AppRunner.sameProfileToken mine token) then "This app's profile has changed"
                    elif not (storageReady vm slot) then "This app's storage is not ready"
                    else ""

    /// Open a window and start an app in it, unless blocked gives a reason not to.
    let openApp (vm: Vm) (title: string) (blocked: unit -> string)
                (start: int -> int -> 'W -> AppRunner.ArResult<'P>) : Result<string, string> =
        let stops: int64 = vm.VmStops
        let problem: string = blocked ()
        if problem <> "" then Error problem
        else
            // Marks cannot contain brackets, so a mark cannot imitate this layout.
            let mark: string = if vm.VmMark = "" then "" else " [" + vm.VmMark + "]"
            openWindow ("NT " + vm.VmName + mark + " - " + title) (fun (w: int) (h: int) (window: 'W) ->
                // Anything may have changed before the window was ready.
                let late: string =
                    if vm.VmStops <> stops then "This machine was stopped" else blocked ()
                if late <> "" then AppRunner.Err late
                else
                    match start w h window with
                    | AppRunner.Err e -> AppRunner.Err e
                    | AppRunner.Ok pid ->
                        log "opened" vm.VmId
                        AppRunner.Ok pid)

    /// Runs an app in a copy of the machine that is deleted when the app ends. It uses
    /// the app's own profile, so it is limited in the same way.
    let tryEntry (vm: Vm) (slot: Slot) (token: AppRunner.ProfileToken) : Entry =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        let generation: int64 = vm.VmGeneration
        let blocked () : string =
            let problem: string = unready vm slot token generation
            if problem <> "" then problem
            // Workers also ends the leases of those that have retired.
            else
                workers vm |> ignore
                if rootLeased vm then "Close the apps of this machine first" else ""
        { Id = "try/" + app.AppId
          Label = "Try " + app.Name
          Detail = "Runs in a copy of this machine. All changes are lost when it closes"
          Pinnable = false
          Open = fun () ->
              openApp vm ("Try " + app.Name) blocked (fun (w: int) (h: int) (window: 'W) ->
                  AppRunner.launchDisposable reg app.AppId vm.VmId w h window) }

    let vmEntry (vm: Vm) (slot: Slot) (token: AppRunner.ProfileToken) : Entry =
        let app: AppRunner.AppManifest = slot.Item.Manifest
        let generation: int64 = vm.VmGeneration
        let isPrivate: bool = Option.isSome vm.VmOwner
        // Without the runs of tryEntry, which have the same token, if only those are left.
        let ownWorkers () : struct (int * int) =
            let struct (running, stopping) = slot.Item.Workers token
            if vm.VmBranched && slot.Leases = 0 then struct (0, 0) else struct (running, stopping)
        let blocked () : string =
            let problem: string = unready vm slot token generation
            if problem <> "" then problem
            else
                let struct (running, _) = ownWorkers ()
                if isPrivate && running > 0 then "This app is already running" else ""
        let struct (running, stopping) = ownWorkers ()
        // Pins outlive the installation, so they name the medium and not just the app.
        let struct (entryId, identified) =
            match slot.Item.MediaId with
            | Some digest when digest <> "" -> struct (app.AppId + "/" + digest, true)
            | _ -> struct (app.AppId, false)
        { Id = entryId
          Label = app.Name
          Detail =
            if running > 0 then "Running"
            elif stopping > 0 then "Stopping"
            elif not (storageReady vm slot) then "Storage is not ready"
            else ""
          Pinnable = identified && vm.VmLasting
          Open = fun () ->
              openApp vm app.Name blocked (fun (w: int) (h: int) (window: 'W) ->
                  AppRunner.launch reg app.AppId vm.VmId w h window) }

    let describe (vm: Vm) : Instance =
        let struct (running, stopping) = workers vm
        if vm.VmHalting && running = 0 && stopping = 0 then
            vm.VmHalting <- false
            log "stopped" vm.VmId
        let entries: ResizeArray<Entry> = ResizeArray<Entry>()
        if vm.VmPending = Settled then
            let mutable i: int = 0
            while i < vm.VmSlots.Length do
                match tokenOf vm vm.VmSlots.[i] with
                | Some token -> entries.Add (vmEntry vm vm.VmSlots.[i] token)
                | None -> ()
                i <- i + 1
            if vm.VmBranched && not (rootLeased vm) then
                i <- 0
                while i < vm.VmSlots.Length do
                    match tokenOf vm vm.VmSlots.[i] with
                    | Some token when storageReady vm vm.VmSlots.[i] ->
                        entries.Add (tryEntry vm vm.VmSlots.[i] token)
                    | _ -> ()
                    i <- i + 1
        let isPrivate: bool = Option.isSome vm.VmOwner
        { Id = vm.VmPublicId
          Generation = vm.VmGeneration
          Label = vm.VmName
          Mode = if isPrivate then "Persistent" else "Disposable"
          State =
            if running > 0 then "Running"
            elif stopping > 0 then "Stopping"
            elif vm.VmPending = Resetting then "Reset incomplete"
            elif vm.VmPending = Deleting then "Delete incomplete"
            elif vm.VmDoubt || (vm.VmBranched && not (rootReady vm)) then "Storage unavailable"
            else "Stopped"
          Mark = vm.VmMark
          Detail =
            if vm.VmSnap > 0L then "Each app keeps its own private data. The machine has a snapshot"
            elif isPrivate then "Each app keeps its own private data"
            else "Each app starts fresh every time"
          Actions = vmActions vm running stopping
          Entries = entries.ToArray() }

    /// Information only: it grants nothing and starts nothing.
    let describeSystem () : Instance =
        let mutable count: int = 0
        let mutable i: int = 0
        while i < apps.Length do
            if Option.isSome (AppRunner.getApp reg apps.[i].Manifest.AppId) then count <- count + 1
            i <- i + 1
        { Id = "system"
          Generation = 1L
          Label = "System NT"
          Mode = "System"
          State = if count > 0 then "Available" else "No apps installed"
          Mark = ""
          Detail =
            "System utility. Each app runs in its own isolated worker, and apps share no state. Installed apps: "
            + decimal64 (int64 count)
          Actions = [||]
          Entries = [||] }

    // ---- Recovery ----

    /// Anything that is not intact metadata for its own volume is left untouched.
    let recover (cat: BlockPool.Catalog) (entry: BlockPool.CatalogEntry) : unit =
        let name: string = entry.Name.Substring(KeyPrefix.Length, entry.Name.Length - KeyPrefix.Length)
        if validText name && entry.MaxBlocks = 1 then
            match BlockPool.openOwner cat entry.Name with
            | BlockPool.Err _ -> ()
            | BlockPool.Ok grant ->
                match readMeta grant with
                | None -> log "ignored unreadable metadata for" entry.Name
                | Some (meta, newest) ->
                    let vm: Vm = makeVm ("m" + decimal64 (BlockLease.volumeId grant)) name (Some grant)
                    adopt vm meta
                    machines.Add vm
                    // Replace a damaged copy, which also moves the revision past any root
                    // that it may have named. Such a root is kept until the next restart,
                    // and so is a machine that is perhaps no longer being deleted.
                    let doubtful: bool = not newest && Option.isSome store
                    if doubtful then save vm (current vm) |> ignore
                    // Not bound yet, so an interrupted wipe finds all volumes as leftovers.
                    let result: Result<unit, string> =
                        if meta.MetaPending <> Settled && doubtful && vm.VmBranched then
                            Error "Its metadata was damaged"
                        elif meta.MetaPending = Resetting then finishReset vm
                        elif meta.MetaPending = Deleting then finishDelete vm
                        else
                            match owner.Store with
                            | Some opened when not doubtful -> sweep owner opened vm |> ignore
                            | _ -> ()
                            arm vm
                    match result with
                    | Ok () -> ()
                    | Error _ -> log "not fully recovered" vm.VmId

    match pool with
    | None -> ()
    | Some cat ->
        let entries: BlockPool.CatalogEntry[] = BlockPool.listEntries cat
        let mutable i: int = 0
        let mutable stored: bool = false
        while i < entries.Length do
            if entries.[i].Name = StoreKey then stored <- true
            i <- i + 1
        // Opening it could otherwise create it, which waits until a machine needs it.
        if stored && Option.isSome store then
            match openStore () with
            | Ok opened -> dropStrangers owner opened entries
            | Error e -> log "branch store unavailable:" e
        i <- 0
        while i < entries.Length do
            if startsWith entries.[i].Name KeyPrefix then recover cat entries.[i]
            i <- i + 1

    { Label = "NT"
      Actions = fun () ->
          if not (live ()) || apps.Length = 0 then [||]
          else
              [| createAction "New private" "Each app keeps its data until you reset or delete the machine" createPrivate
                 createAction "New disposable" "Each app starts fresh every time and keeps nothing" createDisposable |]
      Instances = fun () ->
          if not (live ()) then [||]
          else
              let list: ResizeArray<Instance> = ResizeArray<Instance>()
              list.Add (describeSystem ())
              let mutable i: int = 0
              while i < machines.Count do
                  list.Add (describe machines.[i])
                  i <- i + 1
              list.ToArray() }

#if !HOST_TEST
/// 96 MiB in 4 KiB blocks, shared by all machines, which share what they have in common.
/// A store that already exists must have this size.
[<Literal>]
let private StoreBlocks = 24576

/// 128 random bits as hex. None without memory or a working generator.
let private createNonce () : string option =
    let scratch: KPtr = pageAllocK ()
    if kIsNull scratch then None
    else
        let filled: bool = cryptoRandom scratch 16 = 1
        let chars: char[] = Array.zeroCreate<char> 32
        if filled then
            let hexDigit (n: int) : char = if n < 10 then char (48 + n) else char (87 + n)
            for i = 0 to 15 do
                let value: int = kRd8 scratch (i * 1<bytes>)
                chars.[i * 2] <- hexDigit (value >>> 4)
                chars.[i * 2 + 1] <- hexDigit (value &&& 0xF)
        pageFreeK scratch
        if filled then Some (System.String(chars)) else None

/// Call in the process that owns the menu, registry and pool, after the menu's apps
/// are installed. Pass only a durable pool. The machines last until the menu closes.
/// Call the second result after RunnerMenu.close, which retires every worker, and
/// before the pool closes. It closes the branch store and the game installation.
/// game adds its installation to every branch launch of the one app it names. That app's
/// medium and the installation are read whole here, before any app runs. If they are not
/// the ones that game names, the app's branch launches are refused. Machines with volumes
/// of their own, and disposable machines, never get the installation.
let create
    (menu: RunnerMenu.Menu)
    (appReg: AppRunner.Registry<GpuPort, ProcIdentity>)
    (durablePool: BlockPool.Catalog option)
    (game: NtGameGrant.Plan option)
    (openWindow: string -> (int -> int -> GpuPort -> AppRunner.ArResult<ProcIdentity>) -> Result<string, string>)
    : MachineProtocol.Provider * (unit -> unit) =
    let store: Branches option =
        match durablePool with
        | Some cat -> Some (branches (fun () -> NtBranches.openStore cat StoreBlocks))
        | None -> None
    // At most one, as app ids are unique.
    let games: ResizeArray<NtGameGrant.Grant> = ResizeArray<NtGameGrant.Grant>()
    let installed (i: int) : Installed =
        let source: RunnerMenu.Provider = menu.Providers.[i]
        let host: NtRunner.Provider = source.Host
        let appId: string = source.Manifest.AppId
        // Reads the whole medium, so only here, once per provider.
        let medium: string option = NtRunner.mediaDigest host
        // None if this app was not selected. Without branches nothing could use the game.
        let selected: Result<NtGameGrant.Grant, string> option =
            match game with
            | Some plan when Option.isSome store && NtGameGrant.selects plan appId ->
                Some (NtGameGrant.resolve plan medium)
            | _ -> None
        match selected with
        | Some (Ok grant) -> games.Add grant
        | _ -> ()
        { Manifest = source.Manifest
          MediaId =
              match selected with
              | None -> medium
              | Some (Ok grant) -> Some (NtGameGrant.identity grant)
              | Some (Error _) -> None
          Bind = fun (profileId: string) ->
              match durablePool with
              | Some cat -> NtRunner.bindProfile host appReg cat appId profileId
              | None -> false
          BindMachine = fun (profileId: string) (acquire: AppRunner.LaunchRequest -> int64 -> Result<NtBranches.Lease, string>) ->
              match selected with
              | None -> NtRunner.bindMachine host appId profileId acquire
              | Some result -> NtRunner.bindMachine host appId profileId (NtGameGrant.attach result acquire)
          Ready = fun (profileId: string) -> NtRunner.profileReady host profileId
          Forget = fun (profileId: string) -> NtRunner.forgetRetiredProfile host appReg profileId
          Workers = fun (token: AppRunner.ProfileToken) -> NtRunner.profileWorkers host token
          Stop = fun (token: AppRunner.ProfileToken) -> NtRunner.stopProfile host token }
    let provider: MachineProtocol.Provider =
        provide appReg durablePool (Array.init menu.Providers.Length installed) (createNonce ()) store
            (fun () -> not menu.Closed) openWindow
    let close () : unit =
        match store with
        | Some opened -> closeBranches opened
        | None -> ()
        for i = 0 to games.Count - 1 do NtGameGrant.close games.[i]
    (provider, close)
#endif
