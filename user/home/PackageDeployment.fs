module PackageDeployment

open Net

// Boot policy for the root package store. Enrollment is an explicit local
// fw_cfg grant (QEMU only):
//   opt/fsc/package-key       raw 32-byte Ed25519 release key; enrolls
//   opt/fsc/package-source    raw IPv4 address + big-endian port; absent = offline
//   opt/fsc/package-rollback  restore the previous release; offline only
//   opt/fsc/package-probe     read back the active release
//   opt/fsc/boot-key          raw 32-byte Ed25519 boot key; enrolls an installed
//                             A/B disk and also requires a different package-key
// Once a key is present, nothing falls back to the temporary RAM store. With a
// boot key, package-source only names the origin for `update`, and
// package-rollback is ignored: nothing is pulled, staged or confirmed at startup.
//
// Version 1 installed disks update in one step: `update` downloads and stages.
// Version 2 disks keep signed generations in one shared store: `update` only
// retains a candidate, and nothing is staged until an explicit `promote`.

[<Literal>]
let private Target = "desktop-dev"

[<Literal>]
let private KeyBytes = 32

[<Literal>]
let private SourceBytes = 6

// Bounds each transfer to the largest object a boot release may contain.
[<Literal>]
let private MaxFetchBytes = PackageRelease.MaxBootObjectBytes

// Sample fw_cfg once before scheduler startup; it has a shared selector. Only
// scalars are kept: an array made here would belong to the boot heap.
let private keyFile = hvFwcfgFile "opt/fsc/package-key"
let private bootKeyFile = hvFwcfgFile "opt/fsc/boot-key"
let private sourceFile = hvFwcfgFile "opt/fsc/package-source"
let private rollbackRequested = fwcfgFind "opt/fsc/package-rollback" <> 0
let private probe = fwcfgFind "opt/fsc/package-probe" <> 0

let private hasSize (file: int64) (size: int) = file >>> 16 = int64 size

/// Big-endian 64-bit word `index` of a key, or 0 unless the size is exact.
let private sampleKeyWord (file: int64) (index: int) : int64 =
    if not (hasSize file KeyBytes) then 0L
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        for _ = 1 to index * 8 do
            fwcfgByte () |> ignore
        let high = fwcfgBE 4
        let low = fwcfgBE 4
        (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)

/// Address in bits 16-47 and port in bits 0-15, or 0 if malformed.
let private sampleSource () : int64 =
    if not (hasSize sourceFile SourceBytes) then 0L
    else
        fwcfgSel (int (sourceFile &&& 0xFFFFL))
        let address = fwcfgBE 4
        let port = fwcfgBE 2
        if address = 0 || port = 0 then 0L
        else ((int64 address &&& 0xFFFFFFFFL) <<< 16) ||| int64 port

let private key0 = sampleKeyWord keyFile 0
let private key1 = sampleKeyWord keyFile 1
let private key2 = sampleKeyWord keyFile 2
let private key3 = sampleKeyWord keyFile 3
let private bootKey0 = sampleKeyWord bootKeyFile 0
let private bootKey1 = sampleKeyWord bootKeyFile 1
let private bootKey2 = sampleKeyWord bootKeyFile 2
let private bootKey3 = sampleKeyWord bootKeyFile 3
let private sourceWord = sampleSource ()

/// Write the low `count` bytes of `value`, most significant first.
let private putBE (dst: byte[]) (offset: int) (count: int) (value: int64) =
    for i = 0 to count - 1 do
        dst.[offset + i] <- byte (int ((value >>> (8 * (count - 1 - i))) &&& 0xFFL))

/// None for an all-zero key, which is also how a malformed one was sampled.
let private keyFromWords (word0: int64) (word1: int64) (word2: int64) (word3: int64) : byte[] option =
    if (word0 ||| word1 ||| word2 ||| word3) = 0L then None
    else
        let key = Array.zeroCreate<byte> KeyBytes
        putBE key 0 8 word0
        putBE key 8 8 word1
        putBE key 16 8 word2
        putBE key 24 8 word3
        Some key

let private releaseKey () : byte[] option = keyFromWords key0 key1 key2 key3
let private bootKey () : byte[] option = keyFromWords bootKey0 bootKey1 bootKey2 bootKey3

/// The package key and the boot key, if both are valid and they differ.
let private installedKeys () : (byte[] * byte[]) option =
    if key0 = bootKey0 && key1 = bootKey1 && key2 = bootKey2 && key3 = bootKey3 then None
    else
        match releaseKey (), bootKey () with
        | Some packageKey, Some imageKey -> Some (packageKey, imageKey)
        | _ -> None

/// Run `run` with bounded transfers from the configured origin, if there is one.
let private withFetch (factory: WebFactory) (run: (string -> int -> byte[] option) -> unit) =
    if sourceWord <> 0L then
        let source = Array.zeroCreate<byte> SourceBytes
        putBE source 0 SourceBytes sourceWord
        PackageTransport.withSource factory source (fun fetch ->
            run (fun (path: string) (maxBytes: int) ->
                if maxBytes > MaxFetchBytes then None else fetch path maxBytes))
        |> ignore

let private rejected () = putS "[PKG-RELEASE] rejected\n"

let private pullRelease (factory: WebFactory) (store: Packages.PackageStore) (key: byte[]) =
    // Holds the committed result even if closing the transport then fails.
    let applied : PackageRelease.Stats option ref = ref None
    withFetch factory (fun fetch ->
        match PackageRelease.pull store Target (PackageTransport.verify key) fetch with
        | PackageRelease.Applied stats -> applied.Value <- Some stats
        | PackageRelease.Rejected _ -> ())
    match applied.Value with
    | None -> rejected ()
    | Some stats ->
        putS "[PKG-RELEASE] applied generation="
        putdU stats.Generation
        putS " downloaded="
        putd stats.Downloaded
        putS " reused="
        putd stats.Reused
        putS " bytes="
        putdU stats.ObjectBytes
        nl ()

// The store keeps its high-water mark, so a rollback never permits a replay.
let private rollbackRelease (store: Packages.PackageStore) =
    match Packages.rollbackRelease store Target with
    | Packages.Ok () -> putS "[PKG-RELEASE] rollback\n"
    | Packages.Err _ -> rejected ()

/// Reads only; nothing from the release is admitted or executed.
let private probeClosure (grant: Packages.ClosureGrant) (high: Packages.PackageResult<int64>) =
    let failed () = putS "[PKG-RELEASE] probe failed\n"
    match Packages.resolve grant "demo" with
    | Packages.Err _ -> failed ()
    | Packages.Ok view ->
        match Packages.manifest view with
        | Packages.Ok manifest when manifest.Provenance = Packages.UntrustedArtifact ->
            // openAsset checks the contents against the signed digest.
            match Packages.openAsset view "demo.bin", high with
            | Packages.Ok data, Packages.Ok highWater when data.Length > 0 ->
                putS "[PKG-RELEASE] probe version="
                putS manifest.Ref.Version
                putS " bytes="
                putd data.Length
                putS " first="
                putd (int data.[0])
                putS " high="
                putdU highWater
                nl ()
            | _ -> failed ()
        | _ -> failed ()

let private probeRelease (store: Packages.PackageStore) =
    match Packages.delegateClosure store Target with
    | Packages.Err _ -> putS "[PKG-RELEASE] probe absent\n"
    | Packages.Ok grant -> probeClosure grant (Packages.releaseHighWater store Target)

let private openEnrolled (factory: WebFactory) =
    match releaseKey () with
    | None ->
        putS "[PACKAGES] invalid release key; packages disabled\n"
        None, None
    | Some key ->
        match PackageStorage.openStore () with
        | None ->
            putS "[PACKAGES] persistent store unavailable; packages disabled\n"
            None, None
        | Some (store, close) ->
            // A failed pull or rollback leaves the active release in place.
            if sourceFile <> 0L then pullRelease factory store key
            elif rollbackRequested then rollbackRelease store
            if probe then probeRelease store
            Some store, Some close

// ---- Installed A/B disk -----------------------------------------------------

[<Literal>]
let private Unavailable = 0
[<Literal>]
let private Ready = 1
[<Literal>]
let private Staged = 2
[<Literal>]
let private Trial = 3
[<Literal>]
let private Failed = 4
[<Literal>]
let private Confirmed = 5
[<Literal>]
let private RolledBack = 6

// Globals outlive the provider's heap, so they hold only scalars.
let mutable private bootCondition = Unavailable
let mutable private bootSlot = -1 // running slot while its store is open
let mutable private bootActive = 0L
let mutable private bootTrial = 0L
let mutable private bootHigh = 0L

// Version 2 generation numbers for display, 0 if unavailable; see refreshIds.
let mutable private currentId = 0L
let mutable private previousId = 0L
let mutable private candidateId = 0L

[<Literal>]
let private LayoutUnknown = 0
[<Literal>]
let private LayoutSlots = 1 // version 1: a package store per slot
[<Literal>]
let private LayoutShared = 2 // version 2: signed generations in one store

let mutable private bootLayout = LayoutUnknown

/// True if a boot key is present, even an invalid one.
let enrolled () : bool = bootKeyFile <> 0L

/// Sample the layout once, before either store is open. If it cannot be read it
/// stays unknown, and an unknown disk is never treated as version 1.
let private detectLayout () =
    if bootLayout = LayoutUnknown && enrolled () then
        match InstalledDeployment.sharedLayout PackageStorage.openInstalled with
        | Some shared -> bootLayout <- (if shared then LayoutShared else LayoutSlots)
        | None -> ()

/// True if native code may come only from a verified signed generation: on every
/// version 2 disk, even a damaged one, and on an installed disk whose version
/// cannot be determined. False on version 1 and without a boot key.
let requiresGeneration () : bool =
    detectLayout ()
    enrolled () && bootLayout <> LayoutSlots

/// "active=1 trial=0 high=1 state=ready", "disabled" or "unavailable".
let status () : string =
    if not (enrolled ()) then "disabled"
    elif bootCondition = Unavailable then "unavailable"
    else
        let condition =
            if bootCondition = Ready then "ready"
            elif bootCondition = Staged then "staged"
            elif bootCondition = Trial then "trial"
            elif bootCondition = Confirmed then "confirmed"
            elif bootCondition = RolledBack then "rollback"
            else "failed"
        "active=" + InstalledDeployment.digits bootActive
        + " trial=" + InstalledDeployment.digits bootTrial
        + " high=" + InstalledDeployment.digits bootHigh
        + " state=" + condition

let private report () =
    putS "[BOOT] "
    putS (status ())
    putS "\n"

let private publish (view: InstalledDeployment.View) (condition: int) =
    bootActive <- view.Active
    bootTrial <- view.Trial
    bootHigh <- view.HighWater
    bootCondition <- condition
    report ()

/// Publish an action's result. A failed action can still have changed the boot
/// records, so read the numbers again.
let private finish (result: InstalledDeployment.View option) (condition: int) : bool =
    match result with
    | Some view ->
        publish view condition
        true
    | None ->
        if bootSlot >= 0 then
            match InstalledDeployment.view PackageStorage.openInstalled with
            | Some view when view.Slot = bootSlot -> publish view Failed
            | _ ->
                bootCondition <- Failed
                report ()
        false

let private clearIds () =
    currentId <- 0L
    previousId <- 0L
    candidateId <- 0L

/// Read the generation numbers again. This checks signatures, so it runs once
/// after each action that can change them, not for each display.
let private refreshIds (store: Packages.PackageStore) =
    clearIds ()
    if bootSlot >= 0 && bootLayout = LayoutShared then
        match installedKeys () with
        | None -> ()
        | Some (packageKey, imageKey) ->
            match InstalledDeployment.sharedGenerations PackageStorage.openInstalled Target bootSlot store
                      (PackageTransport.verify packageKey) (PackageTransport.verify imageKey) with
            | None -> ()
            | Some numbers ->
                currentId <- numbers.Current
                previousId <- numbers.Previous
                candidateId <- numbers.Candidate

/// `finish`, then refresh the generation numbers whatever the result.
let private settle (store: Packages.PackageStore) (result: InstalledDeployment.View option) (condition: int) : bool =
    let ok = finish result condition
    refreshIds store
    ok

/// Numbers of the current, previous and candidate generations of an open version 2
/// disk; 0 means unavailable. Cached: reads no storage and checks no signature.
let generationIds () : struct (int64 * int64 * int64) = struct (currentId, previousId, candidateId)

let private conditionOf (view: InstalledDeployment.View) : int =
    if view.Phase = BootState.PhaseStable then Ready
    elif view.Phase = BootState.PhasePending then Staged
    else Trial

// Each opens and fully verifies one signed generation of a version 2 disk; None
// on version 1. The caller must close it with InstalledDeployment.closeGeneration.
// They never write, so a preview may use the result, but not the store.

let runningGeneration (store: Packages.PackageStore) : InstalledDeployment.OsGeneration option =
    if bootSlot < 0 || bootLayout <> LayoutShared then None
    else
        match installedKeys () with
        | None -> None
        | Some (packageKey, imageKey) ->
            InstalledDeployment.openCurrent PackageStorage.openInstalled Target bootSlot store
                (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)

/// The good generation that `rollback` would restore. None while one is pending.
let previousGeneration (store: Packages.PackageStore) : InstalledDeployment.OsGeneration option =
    if bootSlot < 0 || bootLayout <> LayoutShared then None
    else
        match installedKeys () with
        | None -> None
        | Some (packageKey, imageKey) ->
            InstalledDeployment.openPrevious PackageStorage.openInstalled Target bootSlot store
                (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)

/// The retained generation that `promote` accepts.
let candidateGeneration (store: Packages.PackageStore) : InstalledDeployment.OsGeneration option =
    if bootSlot < 0 || bootLayout <> LayoutShared then None
    else
        match installedKeys () with
        | None -> None
        | Some (packageKey, imageKey) ->
            InstalledDeployment.openCandidate PackageStorage.openInstalled Target bootSlot store
                (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)

let private probeRunning (store: Packages.PackageStore) (highWater: int64) =
    match runningGeneration store with
    | None -> putS "[PKG-RELEASE] probe absent\n"
    | Some os ->
        try
            match InstalledDeployment.closure os with
            | None -> putS "[PKG-RELEASE] probe absent\n"
            | Some grant -> probeClosure grant (Packages.Ok highWater)
        finally
            InstalledDeployment.closeGeneration os

let private openInstalled () : Packages.PackageStore option * (unit -> unit) option =
    let running =
        match installedKeys () with
        | None ->
            putS "[PACKAGES] invalid boot or release key; packages disabled\n"
            None
        | Some (packageKey, imageKey) ->
            detectLayout ()
            if bootLayout = LayoutShared then
                InstalledDeployment.openShared PackageStorage.openInstalled Target
                    (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)
            elif bootLayout = LayoutSlots then
                InstalledDeployment.openRunning PackageStorage.openInstalled Target
            else
                putS "[PACKAGES] unknown installed disk layout; packages disabled\n"
                None
    match running with
    | None ->
        bootSlot <- -1
        bootCondition <- Unavailable
        clearIds ()
        report ()
        None, None
    | Some installed ->
        let view = installed.View
        bootSlot <- view.Slot
        publish view (conditionOf view)
        refreshIds installed.Store
        if probe then
            if bootLayout = LayoutShared then probeRunning installed.Store view.HighWater
            else probeRelease installed.Store
        let closeStore = installed.Close
        let close () =
            bootSlot <- -1
            bootCondition <- Unavailable
            clearIds ()
            closeStore ()
        Some installed.Store, Some close

// The provider that owns the store calls these serially, and passes that store.

/// Version 2 only: download a newer signed generation and keep it as the
/// candidate. True once it is durable. The boot selection does not change.
let retain (factory: WebFactory) (store: Packages.PackageStore) : bool =
    if bootLayout <> LayoutShared then false
    else
        // Holds the result even if closing the transport then fails.
        let retained : bool ref = ref false
        if bootSlot >= 0 then
            match installedKeys () with
            | None -> ()
            | Some (packageKey, imageKey) ->
                withFetch factory (fun fetch ->
                    retained.Value <-
                        InstalledDeployment.retain PackageStorage.openInstalled Target bootSlot store
                            (PackageTransport.verify packageKey) (PackageTransport.verify imageKey) fetch)
        if not retained.Value then settle store None Failed
        else
            match InstalledDeployment.view PackageStorage.openInstalled with
            | Some view when view.Slot = bootSlot -> publish view (conditionOf view)
            | _ -> ()
            refreshIds store
            true

/// Version 2 only: stage exactly this open candidate for the next boot. Uses no
/// network. The caller still closes the generation.
let promote (store: Packages.PackageStore) (g: InstalledDeployment.OsGeneration) : bool =
    if bootLayout <> LayoutShared then false
    else
        let result =
            if bootSlot < 0 then None
            else
                match installedKeys () with
                | None -> None
                | Some (packageKey, imageKey) ->
                    InstalledDeployment.promote PackageStorage.openInstalled Target bootSlot store
                        (PackageTransport.verify packageKey) (PackageTransport.verify imageKey) g
        settle store result Staged

let private updateSlots (factory: WebFactory) (store: Packages.PackageStore) : bool =
    // Holds the staged result even if closing the transport then fails.
    let staged : InstalledDeployment.View option ref = ref None
    if bootSlot >= 0 then
        match installedKeys () with
        | None -> ()
        | Some (packageKey, imageKey) ->
            withFetch factory (fun fetch ->
                staged.Value <-
                    InstalledDeployment.update PackageStorage.openInstalled Target bootSlot store
                        (PackageTransport.verify packageKey) (PackageTransport.verify imageKey) fetch)
    finish staged.Value Staged

/// Version 1: download a newer signed release into the inactive slot and stage it
/// for the next boot. True once the staged state is durable. Version 2: `retain`.
let update (factory: WebFactory) (store: Packages.PackageStore) : bool =
    if bootLayout = LayoutShared then retain factory store
    else updateSlots factory store

/// Stage the retained previous release for the next boot. Uses no network.
let rollback (store: Packages.PackageStore) : bool =
    let result =
        if bootSlot < 0 then None
        elif bootLayout = LayoutShared then
            match installedKeys () with
            | None -> None
            | Some (packageKey, imageKey) ->
                InstalledDeployment.rollbackShared PackageStorage.openInstalled Target bootSlot store
                    (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)
        else InstalledDeployment.rollback PackageStorage.openInstalled Target bootSlot
    settle store result RolledBack

/// Keep the running trial release. Call only after the system proved healthy.
let confirm (store: Packages.PackageStore) : bool =
    let result =
        if bootSlot < 0 then None
        elif bootLayout = LayoutShared then
            match installedKeys () with
            | None -> None
            | Some (packageKey, imageKey) ->
                InstalledDeployment.confirmShared PackageStorage.openInstalled Target bootSlot store
                    (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)
        else InstalledDeployment.confirm PackageStorage.openInstalled Target bootSlot store
    settle store result Confirmed

// ---- Guests -----------------------------------------------------------------
//
// A persistent guest updates on its own. Its selection lives in the private lease
// that its trusted owner supplies here; the host's records are out of reach, and
// nothing falls back to them. The other operations are in InstalledDeployment.
// Never hand a GuestDeployment to a guest or to a preview.

/// Bind a guest's lease and unique key prefix to the shared store, trusting the
/// enrolled release keys. None on anything but an open version 2 disk.
let openGuest
    (lease: BlockLease.BlockBackend)
    (prefix: string)
    (store: Packages.PackageStore)
    : InstalledDeployment.GuestDeployment option =
    if bootSlot < 0 || bootLayout <> LayoutShared then None
    else
        match installedKeys () with
        | None -> None
        | Some (packageKey, imageKey) ->
            InstalledDeployment.openGuest lease prefix Target store
                (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)

/// Give a new guest its first generation from the configured origin.
let provisionGuest (factory: WebFactory) (guest: InstalledDeployment.GuestDeployment) : bool =
    let provisioned : bool ref = ref false
    withFetch factory (fun fetch ->
        provisioned.Value <- (InstalledDeployment.provisionGuest guest fetch).IsSome)
    provisioned.Value

/// Retain a newer candidate for a guest that runs from `slot`.
let retainGuest (factory: WebFactory) (guest: InstalledDeployment.GuestDeployment) (slot: int) : bool =
    let retained : bool ref = ref false
    withFetch factory (fun fetch ->
        retained.Value <- InstalledDeployment.retainGuest guest slot fetch)
    retained.Value

// ---- Machine histories ------------------------------------------------------
//
// A machine keeps its own OS history, pinned from generations already open in the
// shared store. `key` and `journal` (at least two blocks) are private to it, paired
// permanently, and come only from the trusted owner. Only the provider that owns
// `store` calls these, serially. The rules are in InstalledDeployment.

/// Active, previous, revision and high-water mark; all zero if invalid. Reads the
/// journal only, and checks no signature.
let machineIds (journal: BlockLease.BlockBackend) : struct (int64 * int64 * int64 * int64) =
    InstalledDeployment.machineIds journal

/// None on anything but an open version 2 disk, or for an unusable key or journal.
let private openMachine
    (store: Packages.PackageStore)
    (key: string)
    (journal: BlockLease.BlockBackend)
    : InstalledDeployment.GuestDeployment option =
    if bootSlot < 0 || bootLayout <> LayoutShared then None
    else
        match installedKeys () with
        | None -> None
        | Some (packageKey, imageKey) ->
            InstalledDeployment.openMachine journal key Target store
                (PackageTransport.verify packageKey) (PackageTransport.verify imageKey)

/// Start an unused machine on exactly the open generation `g`. After false, call
/// deleteMachine before trying again. The caller still closes `g`.
let createMachine
    (store: Packages.PackageStore)
    (key: string)
    (journal: BlockLease.BlockBackend)
    (g: InstalledDeployment.OsGeneration)
    : bool =
    match openMachine store key journal with
    | None -> false
    | Some machine -> (InstalledDeployment.createMachine machine g).IsSome

/// Open and fully verify a machine's active generation. The caller must close it.
let openMachineGeneration
    (store: Packages.PackageStore)
    (key: string)
    (journal: BlockLease.BlockBackend)
    : InstalledDeployment.OsGeneration option =
    match openMachine store key journal with
    | None -> None
    | Some machine -> InstalledDeployment.openMachineGeneration machine

/// Switch a machine to exactly the open generation `g`, at once. It must be newer
/// than every generation the machine has used. The caller still closes `g`.
let updateMachine
    (store: Packages.PackageStore)
    (key: string)
    (journal: BlockLease.BlockBackend)
    (g: InstalledDeployment.OsGeneration)
    : bool =
    match openMachine store key journal with
    | None -> false
    | Some machine -> (InstalledDeployment.updateMachine machine g).IsSome

/// Switch a machine back to its previous generation, at once.
let rollbackMachine (store: Packages.PackageStore) (key: string) (journal: BlockLease.BlockBackend) : bool =
    match openMachine store key journal with
    | None -> false
    | Some machine -> (InstalledDeployment.rollbackMachine machine).IsSome

/// Erase a machine's records, then its roots. True once both are gone, also when
/// they already were. After false, call it again before reusing the journal.
let deleteMachine (store: Packages.PackageStore) (key: string) (journal: BlockLease.BlockBackend) : bool =
    match openMachine store key journal with
    | None -> false
    | Some machine -> InstalledDeployment.deleteMachine machine

/// The root package store and, if persistent, its close function. Call once,
/// from the provider process that will own the store.
let openStore (factory: WebFactory) : Packages.PackageStore option * (unit -> unit) option =
    if enrolled () then openInstalled ()
    elif keyFile <> 0L then openEnrolled factory
    else
        match Packages.createStore (BlockLease.createRamBackend 1280) 16 with
        | Packages.Ok store -> Some store, None
        | Packages.Err _ ->
            putS "[PACKAGES] WARN Packages/1 init failed\n"
            None, None
