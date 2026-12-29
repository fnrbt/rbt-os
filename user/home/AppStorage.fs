module AppStorage

// Shared with the host image provisioner. The catalog itself occupies one
// volume; quotas are in BlockLease's 4 KiB logical blocks.
[<Literal>]
let PartitionName = "FSCAPP-BLOCKS"

[<Literal>]
let PaddingMiB = 1L

// New pools are 256 MiB.
[<Literal>]
let AppPoolBlocks = 65536

// Existing 16 MiB pools still mount, at their own size.
[<Literal>]
let LegacyAppPoolBlocks = 4096

[<Literal>]
let AppPoolVolumes = 32

[<Literal>]
let AppVolumeBlocks = 64

/// The pool must fill a backend of exactly one supported size.
let mountAppStore (backend: BlockLease.BlockBackend) =
    let blocks = backend.TotalBlocks
    if blocks = int64 AppPoolBlocks || blocks = int64 LegacyAppPoolBlocks then
        BlockPool.mountExclusive backend blocks AppPoolVolumes
    else BlockPool.Err (BlockPool.Lease BlockLease.InvalidArg)

// Stable across boots. Reset removes the binding; a new VolumeId keeps
// outstanding sessions from following the replacement.
let defaultName (id: string) = id + "/default"
let extraId (index: int) = "extra-" + string index

let private provision cat name =
    BlockPool.provisionVolume cat name AppVolumeBlocks AppVolumeBlocks

/// Never resize, format or replace an existing grant on open.
let openAppVolume cat name =
    match BlockPool.openOwner cat name with
    | BlockPool.Err BlockPool.NotFound -> provision cat name
    | result -> result

let removeDefault pool profileId =
    match pool with
    | None -> false
    | Some cat ->
        // Reset can be the first operation after reboot.
        match BlockPool.uninstallVolume cat (defaultName profileId) with
        | BlockPool.Ok () | BlockPool.Err BlockPool.NotFound -> true
        | BlockPool.Err _ -> false

let createExtra cat (profileId: string) (last: int) =
    let mutable next = last + 1
    let mutable searching = true
    let mutable created = None
    while searching do
        match provision cat (profileId + "/" + extraId next) with
        | BlockPool.Err BlockPool.AlreadyExists -> next <- next + 1
        | BlockPool.Err _ -> searching <- false
        | BlockPool.Ok _ ->
            created <- Some next
            searching <- false
    created

#if !HOST_TEST
// Sample fw_cfg once before scheduler startup; it has a shared selector.
let private persistent = fwcfgFind "opt/fsc/app-blocks" <> 0

// GPT type 31425041-4252-4B54-8169-532B48613337 in on-disk byte order.
let private isStore pi =
    partMatchesGpt pi PartitionName 0x31425041 0x4B544252 0x2B536981 0x37336148

let openDiskAdmin () =
    // bdevOpenRaw refuses installed disks outright; reserve them here as well.
    StorageDevices.openDiskAdmin (fun pi ->
        isStore pi || PackageStorage.isStore pi || bdevInstalledDisk (partDev pi))

// GPT entry of FSCAPP-BLOCKS on an installed disk.
[<Literal>]
let private InstalledEntry = 6

// openDedicated requires a unique match before it checks geometry, so the
// second attempt cannot pick an old store over a new one.
let private openDedicated () =
    let openSize blocks = BlockDevices.openDedicated isStore (PaddingMiB <<< 20) (int64 blocks)
    match openSize AppPoolBlocks with
    | None -> openSize LegacyAppPoolBlocks
    | opened -> opened

let private mountPartition () =
    if not (partWaitScan (deadlineInMs 10000L<ms>)) then None
    else
        cpuMfence ()
        let opened =
            if bdevInstalledMode then BlockDevices.openInstalled InstalledEntry
            else openDedicated ()
        match opened with
        | None -> None
        | Some (backend, close) ->
            match mountAppStore backend with
            | BlockPool.Ok cat -> Some (cat, close)
            | BlockPool.Err _ ->
                close ()
                None

/// Mount the enrolled persistent store, never a RAM pool. None if it is not
/// enrolled or unavailable. The caller owns the connection and must close it;
/// use either this or openPool, not both.
let openPersistentPool () : (BlockPool.Catalog * (unit -> unit)) option =
    if persistent then mountPartition () else None

/// Only the profile provider owns this connection. An unavailable persistent
/// store must not look like a fresh temporary profile.
let openPool () =
    if persistent then
        match openPersistentPool () with
        | Some (cat, close) ->
            putS "[APP-MGR] BlockPool ready (persistent FSCAPP-BLOCKS)\n"
            Some cat, Some close
        | None ->
            putS "[APP-MGR] persistent BlockPool unavailable; app blocks disabled\n"
            None, None
    else
        let blocks = AppPoolVolumes * AppVolumeBlocks
        match BlockPool.formatAndOpen (BlockLease.createRamBackend blocks) AppPoolVolumes with
        | BlockPool.Ok cat ->
            putS "[APP-MGR] BlockPool ready (temporary RAM)\n"
            Some cat, None
        | BlockPool.Err _ ->
            putS "[APP-MGR] WARN BlockPool init failed\n"
            None, None
#endif
