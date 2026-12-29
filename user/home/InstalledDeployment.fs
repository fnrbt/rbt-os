module InstalledDeployment

// A/B updates of an installed disk. Version 1 disks hold one EFI image and one
// package store per slot. Version 2 disks have the same boot records and EFI
// partitions, but one shared package store; see "Shared store" below. The exact
// size of partition 7 tells them apart, and neither is ever tried as the other.
//
// The boot selector persists `tried` before it starts a trial image, so the
// running slot is Good while stable or pending, and the other slot once tried.
// Nothing here writes the running slot's EFI image. Its package store belongs to
// the caller, so it is never opened a second time.
//
// `openPartition` maps a GPT partition number to a backend of 4 KiB blocks and
// its close function. Partitions: 2 boot records, 3/4 EFI A/B, 5/7 packages A/B;
// on version 2, 5 is private state (never opened here) and 7 the shared store.
// Calls must be serial. After a failure the boot records may or may not hold the
// new state, so every action starts by reading both of them again.

[<Literal>]
let private BootPartition = 2

[<Literal>]
let private BlockBytes = 4096

[<Literal>]
let private SectorsPerBlock = 8L

[<Literal>]
let private ChunkBytes = 1048576

/// Boot state as seen from the running slot. Trial is the generation of a
/// pending or tried image, or 0.
type View =
    { Slot: int // 0 = A, 1 = B
      Active: int64
      Trial: int64
      HighWater: int64
      Phase: int }

type Running =
    { Store: Packages.PackageStore
      Close: unit -> unit
      View: View }

/// Signed generation numbers of a version 2 disk; 0 means unavailable.
type Generations =
    { Current: int64
      Previous: int64
      Candidate: int64 }

// ---- Helpers ----------------------------------------------------------------

/// Unsigned decimal text; 0 for a negative value.
let digits (value: int64) : string =
    if value <= 0L then "0"
    else
        let mutable text = ""
        let mutable rest = value
        while rest > 0L do
            text <- string (char (48 + int (rest % 10L))) + text
            rest <- rest / 10L
        text

let private efiPartition (slot: int) : int = 3 + slot
let private packagePartition (slot: int) : int = 5 + 2 * slot

let private runningSlot (state: BootState.State) : int =
    if state.Phase = BootState.PhaseTried then 1 - state.Good else state.Good

let private viewOf (state: BootState.State) : View =
    let slot = runningSlot state
    let active : BootState.Image = BootState.image state slot
    let trial : BootState.Image = BootState.image state (1 - state.Good)
    { Slot = slot
      Active = active.Generation
      Trial = (if state.Phase = BootState.PhaseStable then 0L else trial.Generation)
      HighWater = state.HighWater
      Phase = state.Phase }

/// Package storage and hashing can raise; that is a failure like any other.
let private guarded (action: unit -> 'T option) : 'T option =
    try action ()
    with ex -> None

/// Run `body` on a partition of exactly `blocks` blocks, then close it.
let private withPartition
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (number: int)
    (blocks: int64)
    (body: BlockLease.BlockBackend -> 'T option)
    : 'T option =
    match openPartition number with
    | None -> None
    | Some (backend, close) ->
        try
            if backend.TotalBlocks <> blocks then None else body backend
        finally
            close ()

// ---- Boot records -----------------------------------------------------------

/// None on any read error: the readable record might be the stale one.
let private readState (backend: BlockLease.BlockBackend) : BootState.State option =
    let block0 = Array.zeroCreate<byte> BlockBytes
    let block1 = Array.zeroCreate<byte> BlockBytes
    if not (backend.ReadBlock 0L block0 0) || not (backend.ReadBlock 1L block1 0) then None
    else
        BootState.choose
            (Array.sub block0 0 BootState.SectorBytes)
            (Array.sub block1 0 BootState.SectorBytes)

/// Flush first: after an earlier failed flush, a record can be readable without
/// being durable, and acting on it could destroy an image that still counts.
let private readFlushed (backend: BlockLease.BlockBackend) : BootState.State option =
    if backend.Flush () then readState backend else None

/// readFlushed, provided `slot` is still the running slot.
let private readDurable (slot: int) (backend: BlockLease.BlockBackend) : BootState.State option =
    match readFlushed backend with
    | Some state when runningSlot state = slot -> Some state
    | _ -> None

let private withBoot
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (body: BlockLease.BlockBackend -> BootState.State option)
    : BootState.State option =
    withPartition openPartition BootPartition (BootState.BootSectors / SectorsPerBlock) body

/// Write one record at its own sector, then flush and read it back. It must then
/// be the newest one.
let private writeRecord (backend: BlockLease.BlockBackend) (next: BootState.State) : BootState.State option =
    let record = BootState.encode next
    if record.Length <> BootState.SectorBytes then None
    else
        let number = BootState.sector next / SectorsPerBlock
        let block = Array.zeroCreate<byte> BlockBytes
        for i = 0 to record.Length - 1 do
            block.[i] <- record.[i]
        if not (backend.WriteBlock number block 0) || not (backend.Flush ()) then None
        else
            let back = Array.zeroCreate<byte> BlockBytes
            if not (backend.ReadBlock number back 0) then None
            else
                let mutable same = true
                for i = 0 to BlockBytes - 1 do
                    if back.[i] <> block.[i] then same <- false
                if not same then None
                else
                    match readState backend with
                    | Some state when state.Sequence = next.Sequence -> Some state
                    | _ -> None

/// Overwrite the older record, then flush and read it back.
let private writeState
    (backend: BlockLease.BlockBackend)
    (current: BootState.State)
    (next: BootState.State)
    : BootState.State option =
    if next.Sequence <= current.Sequence || BootState.sector next = BootState.sector current then None
    else writeRecord backend next

/// Persist one transition, provided the records still hold `expected`. `journal`
/// runs a body on the block device that holds the records.
let private transitionIn
    (journal: (BlockLease.BlockBackend -> BootState.State option) -> BootState.State option)
    (slot: int)
    (expected: BootState.State)
    (step: BootState.State -> BootState.State option)
    : BootState.State option =
    journal (fun backend ->
        match readDurable slot backend with
        | None -> None
        | Some current ->
            if current.Sequence <> expected.Sequence then None
            else
                match step current with
                | None -> None
                | Some next -> writeState backend current next)

let private transition
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (slot: int)
    (expected: BootState.State)
    (step: BootState.State -> BootState.State option)
    : BootState.State option =
    transitionIn (withBoot openPartition) slot expected step

// ---- Package closures -------------------------------------------------------

let private allZero (bytes: byte[]) : bool =
    let mutable zero = true
    for i = 0 to bytes.Length - 1 do
        if bytes.[i] <> 0uy then zero <- false
    zero

/// Only the bootstrap image, generation 1 in slot A, may have no closure. Its
/// store must then never have held a release.
let private closureValid
    (store: Packages.PackageStore)
    (target: string)
    (slot: int)
    (image: BootState.Image)
    : bool =
    if allZero image.Closure then
        if slot <> 0 || image.Generation <> 1L then false
        else
            match Packages.releaseHighWater store target, Packages.profileRefs store target with
            | Packages.Ok highWater, Packages.Err Packages.NotFound -> highWater = 0L
            | _ -> false
    else PackageRelease.verifyInstalled store target image.Generation image.Closure

/// Mount from the backend, so that only what was really written is checked.
let private packagesValid
    (backend: BlockLease.BlockBackend)
    (target: string)
    (slot: int)
    (image: BootState.Image)
    : bool =
    match PackageStorage.mountPackageStore backend with
    | Packages.Err _ -> false
    | Packages.Ok store -> closureValid store target slot image

/// Format an inactive package partition and import the release's closure.
let private installPackages
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (fetch: string -> int -> byte[] option)
    (release: PackageRelease.BootRelease)
    (image: BootState.Image)
    : bool =
    let installed =
        withPartition openPartition (packagePartition slot) (int64 PackageStorage.PackagePoolBlocks) (fun backend ->
            match Packages.createStore backend PackageStorage.MaxPackages with
            | Packages.Err _ -> None
            | Packages.Ok store ->
                if PackageRelease.importBoot store fetch release
                   && backend.Flush ()
                   && packagesValid backend target slot image
                then Some true
                else None)
    installed.IsSome

// ---- EFI images -------------------------------------------------------------

/// Lowercase SHA-256 of what `feed` absorbs, or None if it returns false.
let private hashWith (feed: (byte[] -> int -> unit) -> bool) : string option =
#if RBT
    Sha256Stream.withHash None (fun hash ->
        if feed (fun data count -> Sha256Stream.update hash data 0 count) then Sha256Stream.finishHex hash
        else None)
#else
    use hash =
        System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256)
    if feed (fun data count -> hash.AppendData(data, 0, count)) then
        Some (System.Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant())
    else None
#endif

let private hexValue (c: int) : int = if c <= 57 then c - 48 else c - 87

let private digestMatches (hex: string) (digest: byte[]) : bool =
    if digest.Length <> BootState.HashBytes || hex.Length <> 2 * digest.Length then false
    else
        let mutable same = true
        for i = 0 to digest.Length - 1 do
            let value = (hexValue (int hex.[2 * i]) <<< 4) ||| hexValue (int hex.[2 * i + 1])
            if value <> int digest.[i] then same <- false
        same

/// Read back exactly image.Length bytes and compare their digest.
let private efiValid (backend: BlockLease.BlockBackend) (image: BootState.Image) : bool =
    if image.Length < 1 || image.Length > BootState.MaxImageBytes then false
    else
        let digest =
            hashWith (fun absorb ->
                let block = Array.zeroCreate<byte> BlockBytes
                let mutable ok = true
                let mutable at = 0
                while ok && at < image.Length do
                    if not (backend.ReadBlock (int64 (at / BlockBytes)) block 0) then ok <- false
                    else
                        let count = min BlockBytes (image.Length - at)
                        absorb block count
                        at <- at + count
                ok)
        match digest with
        | None -> false
        | Some hex -> digestMatches hex image.Digest

/// `start` is the chunk's block-aligned offset. Only the last chunk can end
/// within a block; the rest of that block is zero.
let private writeChunk (backend: BlockLease.BlockBackend) (start: int) (chunk: byte[]) : bool =
    let mutable ok = true
    let mutable at = 0
    while ok && at < chunk.Length do
        let number = int64 ((start + at) / BlockBytes)
        if chunk.Length - at >= BlockBytes then ok <- backend.WriteBlock number chunk at
        else
            let tail = Array.zeroCreate<byte> BlockBytes
            for i = 0 to chunk.Length - at - 1 do
                tail.[i] <- chunk.[at + i]
            ok <- backend.WriteBlock number tail 0
        at <- at + BlockBytes
    ok

let private withEfi
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (slot: int)
    (body: BlockLease.BlockBackend -> bool)
    : bool =
    let result =
        withPartition openPartition (efiPartition slot) (BootState.ImageSectors / SectorsPerBlock) (fun backend ->
            if body backend then Some true else None)
    result.IsSome

/// Write an image, then flush it and check its digest from the device.
/// `read offset count` returns exactly `count` bytes; offsets are whole chunks.
let private writeEfi
    (backend: BlockLease.BlockBackend)
    (read: int -> int -> byte[] option)
    (image: BootState.Image)
    : bool =
    if image.Length < 1 || image.Length > BootState.MaxImageBytes then false
    else
        let mutable ok = true
        let mutable at = 0
        while ok && at < image.Length do
            let expected = min ChunkBytes (image.Length - at)
            match read at expected with
            | None -> ok <- false
            | Some chunk ->
                ok <- chunk.Length = expected && writeChunk backend at chunk
                at <- at + expected
        ok && backend.Flush () && efiValid backend image

let private installEfi
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (slot: int)
    (fetch: string -> int -> byte[] option)
    (image: BootState.Image)
    : bool =
    if image.Length < 1 || image.Length > BootState.MaxImageBytes then false
    else
        withEfi openPartition slot (fun backend ->
            writeEfi backend (fun at expected -> fetch ("boot/" + digits (int64 (at / ChunkBytes))) expected) image)

// ---- API --------------------------------------------------------------------

/// Current boot state, without changing or verifying anything.
let view (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option) : View option =
    guarded (fun () ->
        match withBoot openPartition readState with
        | None -> None
        | Some state -> Some (viewOf state))

/// Mount the running slot's packages after verifying their closure. The caller
/// owns the result and must call Close. Never writes, formats or confirms.
let openRunning
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    : Running option =
    guarded (fun () ->
        match withBoot openPartition readState with
        | None -> None
        | Some state ->
            let slot = runningSlot state
            match openPartition (packagePartition slot) with
            | None -> None
            | Some (backend, close) ->
                let mutable keep = false
                try
                    match PackageStorage.mountPackageStore backend with
                    | Packages.Err _ -> None
                    | Packages.Ok store ->
                        if not (closureValid store target slot (BootState.image state slot)) then None
                        else
                            let running : Running = { Store = store; Close = close; View = viewOf state }
                            keep <- true
                            Some running
                finally
                    if not keep then close ())

/// Stable only: install a newer signed release in the inactive slot and stage it
/// for one trial boot. `store` is the running slot's store. Both signatures are
/// checked before any write; the verifiers must use distinct keys.
let update
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : View option =
    guarded (fun () ->
        match withBoot openPartition (readDurable slot) with
        | None -> None
        | Some start ->
            if start.Phase <> BootState.PhaseStable then None
            else
                match PackageRelease.authenticateBoot target start.HighWater verifyPackage verifyBoot fetch with
                | None -> None
                | Some release ->
                    let next : BootState.Image =
                        { Generation = release.Generation
                          Length = release.Length
                          Digest = release.Digest
                          Closure = release.Closure }
                    let inactive = 1 - slot
                    let previous : BootState.Image = BootState.image start inactive
                    // The old backup must stop being a rollback target before
                    // any part of it is overwritten.
                    let cleared =
                        if previous.Generation = 0L then Some start
                        else transition openPartition slot start BootState.clearInactive
                    match cleared with
                    | None -> None
                    | Some state ->
                        let objects = PackageRelease.reusing store release fetch
                        if not (installPackages openPartition target inactive objects release next) then None
                        elif not (installEfi openPartition inactive fetch next) then None
                        else
                            match transition openPartition slot state (fun current -> BootState.stage current next) with
                            | None -> None
                            | Some staged -> Some (viewOf staged))

/// Stable only: stage the retained previous image for one trial boot, after
/// verifying its packages and EFI image. Needs no network, and keeps the
/// high-water mark.
let rollback
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    : View option =
    guarded (fun () ->
        match withBoot openPartition (readDurable slot) with
        | None -> None
        | Some state ->
            let inactive = 1 - slot
            let previous : BootState.Image = BootState.image state inactive
            if state.Phase <> BootState.PhaseStable || previous.Generation = 0L then None
            else
                let packages =
                    withPartition openPartition (packagePartition inactive) (int64 PackageStorage.PackagePoolBlocks) (fun backend ->
                        if packagesValid backend target inactive previous then Some true else None)
                if packages.IsNone then None
                elif not (withEfi openPartition inactive (fun backend -> efiValid backend previous)) then None
                else
                    match transition openPartition slot state BootState.rollback with
                    | None -> None
                    | Some staged -> Some (viewOf staged))

/// Tried only: make the running trial image the good one. Call this once the
/// system is known to be healthy; `store` is the running slot's store.
let confirm
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    : View option =
    guarded (fun () ->
        match withBoot openPartition (readDurable slot) with
        | None -> None
        | Some state ->
            if state.Phase <> BootState.PhaseTried then None
            elif not (closureValid store target slot (BootState.image state slot)) then None
            else
                match transition openPartition slot state BootState.confirm with
                | None -> None
                | Some confirmed -> Some (viewOf confirmed))

// ---- Shared store (version 2) -----------------------------------------------
//
// Each machine owns three fixed roots in the shared store: enough for both boot
// slots and one retained candidate. A root is not tied to a slot. It belongs to
// the slot whose record matches its signed generation, length, image digest and
// closure; a newer unmatched root is the candidate, and any other is reclaimable.
// So a transition never moves a root, and there is nothing to repair after a
// crash: one record write changes what every root means. Roots are told apart by
// their signed metadata alone; the one selected is then verified in full. A root
// whose metadata cannot be verified is never overwritten: it may be a slot's only
// copy, or a candidate that sets the replay floor.
//
// Promotion therefore does not clear the old backup first. If power fails while
// its EFI partition is being overwritten, the records still name the backup, and
// rollback rewrites that partition from the backup's root.
//
// The host keeps its records in partition 2 and copies images to partitions 3/4.
// A guest keeps the same records in a private lease and reads its image straight
// from the store. All else is common to both.

type OsGeneration = PackageRelease.OsGeneration

/// Signed generation number, or 0 when closed.
let generation (os: OsGeneration) : int64 = PackageRelease.generation os

/// Lease of the signed packages, or None when closed.
let closure (os: OsGeneration) : Packages.ClosureGrant option = PackageRelease.closure os

/// Exact EFI bytes, or 0 when closed.
let payloadLength (os: OsGeneration) : int = PackageRelease.payloadLength os

/// Exactly `count` (at most 1 MiB) verified EFI bytes at `offset`, or None.
let readPayload (os: OsGeneration) (offset: int) (count: int) : byte[] option =
    PackageRelease.readPayload os offset count

/// Whoever opened a generation must close it. Closing it again does nothing.
let closeGeneration (os: OsGeneration) : unit = PackageRelease.closeGeneration os

[<Literal>]
let private SharedPartition = 7

[<Literal>]
let private RootCount = 3

[<Literal>]
let private HostPrefix = "os"

/// One set of boot records with its roots. Materialize makes a slot bootable from
/// a verified generation, and must not return true before that is durable.
type private Machine =
    { Journal: (BlockLease.BlockBackend -> BootState.State option) -> BootState.State option
      Materialize: int -> PackageRelease.OsGeneration -> BootState.Image -> bool
      Prefix: string
      Shared: Packages.PackageStore
      Target: string
      VerifyPackage: byte[] -> byte[] -> bool
      VerifyBoot: byte[] -> byte[] -> bool }

/// What the roots hold beside the running generation. Indexes are -1 if there is
/// no such root. Floor is the newest generation staged or retained so far.
type private Survey =
    { AbsentRoot: int
      ObsoleteRoot: int
      CandidateRoot: int // the older one, if there are two
      CandidateNumber: int64
      Floor: int64
      FloorKnown: bool } // false if an unreadable root might be a candidate

/// The suffix has a fixed length, so distinct prefixes never share a key.
let private rootKey (prefix: string) (index: int) : string = prefix + ".g" + digits (int64 index)

let private sameBytes (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        for i = 0 to a.Length - 1 do
            if a.[i] <> b.[i] then same <- false
        same

let private describes (release: PackageRelease.BootRelease) (image: BootState.Image) : bool =
    release.Generation = image.Generation
    && release.Length = image.Length
    && sameBytes release.Digest image.Digest
    && sameBytes release.Closure image.Closure

let private holds (os: PackageRelease.OsGeneration) (image: BootState.Image) : bool =
    match PackageRelease.generationRelease os with
    | None -> false
    | Some release -> describes release image

let private imageOf (release: PackageRelease.BootRelease) : BootState.Image =
    { Generation = release.Generation
      Length = release.Length
      Digest = release.Digest
      Closure = release.Closure }

/// Both signatures, every package and the whole image are checked on each open.
let private openRoot (machine: Machine) (index: int) : PackageRelease.OsGeneration option =
    PackageRelease.openGeneration
        machine.Shared (rootKey machine.Prefix index) machine.Target machine.VerifyPackage machine.VerifyBoot

/// Signed metadata only: enough to tell roots apart, not to run or select one.
let private describeRoot (machine: Machine) (index: int) : PackageRelease.BootRelease option =
    PackageRelease.describeGeneration
        machine.Shared (rootKey machine.Prefix index) machine.Target machine.VerifyPackage machine.VerifyBoot

/// The root that holds exactly `image`, opened.
let private openImage (machine: Machine) (image: BootState.Image) : PackageRelease.OsGeneration option =
    let mutable found : PackageRelease.OsGeneration option = None
    if image.Generation > 0L then
        let mutable i = 0
        while found.IsNone && i < RootCount do
            match describeRoot machine i with
            | Some release when describes release image ->
                match openRoot machine i with
                | None -> ()
                | Some os -> if holds os image then found <- Some os else PackageRelease.closeGeneration os
            | _ -> ()
            i <- i + 1
    found

/// The newest root above `highWater`, opened. None if that one is damaged.
let private openNewest (machine: Machine) (highWater: int64) : PackageRelease.OsGeneration option =
    let mutable best = -1
    let mutable newest = highWater
    let mutable i = 0
    while i < RootCount do
        match describeRoot machine i with
        | Some release when release.Generation > newest ->
            best <- i
            newest <- release.Generation
        | _ -> ()
        i <- i + 1
    if best < 0 then None else openRoot machine best

/// The root that holds exactly the refs of the live handle `os`, or -1.
let private rootOf (machine: Machine) (os: PackageRelease.OsGeneration) : int =
    let mutable index = -1
    let mutable i = 0
    while index < 0 && i < RootCount do
        if PackageRelease.matchesRoot machine.Shared (rootKey machine.Prefix i) os then index <- i
        i <- i + 1
    index

/// The records without a flush, for callers that must not touch the disk.
let private peek (machine: Machine) (slot: int) : BootState.State option =
    machine.Journal (fun backend ->
        match readState backend with
        | Some state when runningSlot state = slot -> Some state
        | _ -> None)

/// Classify every root. None if the running generation's root is not found.
let private surveyRoots (machine: Machine) (state: BootState.State) : Survey option =
    let slot = runningSlot state
    let running : BootState.Image = BootState.image state slot
    let other : BootState.Image = BootState.image state (1 - slot)
    let mutable runningFound = false
    let mutable otherFound = other.Generation = 0L
    let mutable absent = -1
    let mutable obsolete = -1
    let mutable unreadable = 0
    let mutable candidate = -1
    let mutable candidateNumber = 0L
    let mutable floor = state.HighWater
    let mutable ok = true
    let mutable i = 0
    while ok && i < RootCount do
        match Packages.rootRefs machine.Shared (rootKey machine.Prefix i) with
        | Packages.Err Packages.NotFound -> absent <- i
        | Packages.Err _ -> ok <- false
        | Packages.Ok _ ->
            match describeRoot machine i with
            | None -> unreadable <- unreadable + 1
            | Some release ->
                if not runningFound && describes release running then runningFound <- true
                elif not otherFound && describes release other then otherFound <- true
                elif release.Generation > state.HighWater then
                    if candidate < 0 || release.Generation < candidateNumber then
                        candidate <- i
                        candidateNumber <- release.Generation
                    if release.Generation > floor then floor <- release.Generation
                else obsolete <- i
        i <- i + 1
    if not ok || not runningFound then None
    else
        // One unreadable root can be the other slot's, whose generation the
        // records still hold. Any further one has an unknown generation.
        let explained = if otherFound then 0 else 1
        let survey : Survey =
            { AbsentRoot = absent
              ObsoleteRoot = obsolete
              CandidateRoot = candidate
              CandidateNumber = candidateNumber
              Floor = floor
              FloorKnown = unreadable <= explained }
        Some survey

/// Best effort: whatever is left over is collected next time.
let private collect (store: Packages.PackageStore) : unit =
    try Packages.gcUnreferenced store |> ignore
    with ex -> ()

/// Remove roots in one index commit. An absent root counts as removed.
let private dropRoots (store: Packages.PackageStore) (keys: string[]) : bool =
    let nothing : Packages.PackageRef[] = [||]
    let closures = Array.zeroCreate<Packages.PackageRef[]> keys.Length
    for i = 0 to keys.Length - 1 do
        closures.[i] <- nothing
    match Packages.replaceRoots store keys closures with
    | Packages.Ok () -> true
    | Packages.Err _ -> false

/// Position of a signed input of a release, or -1 for any other path.
let private signedInput (path: string) : int =
    if path = "boot.manifest" then 0
    elif path = "boot.sig" then 1
    elif path = "manifest" then 2
    elif path = "manifest.sig" then 3
    else -1

/// Authenticate a release newer than `floor`, touching no storage. The result is
/// `fetch` with the four signed inputs replaced by private copies of exactly the
/// bytes that were authenticated, so the origin cannot swap them afterwards.
let private admit
    (target: string)
    (floor: int64)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : (string -> int -> byte[] option) option =
    let kept = Array.zeroCreate<byte[]> 4
    let replay (index: int) (maxBytes: int) : byte[] option =
        let bytes = kept.[index]
        if isNull bytes || bytes.Length > maxBytes then None
        else Some (Array.sub bytes 0 bytes.Length)
    let capture (path: string) (maxBytes: int) : byte[] option =
        let index = signedInput path
        if index < 0 then None
        else
            match fetch path maxBytes with
            | None -> None
            | Some raw ->
                if not (isNull raw) && raw.Length <= maxBytes then
                    kept.[index] <- Array.sub raw 0 raw.Length
                replay index maxBytes
    match PackageRelease.authenticateBoot target floor verifyPackage verifyBoot capture with
    | None -> None
    | Some _ ->
        let admitted (path: string) (maxBytes: int) : byte[] option =
            let index = signedInput path
            if index < 0 then fetch path maxBytes else replay index maxBytes
        Some admitted

/// Nothing is written, reclaimed or collected before the release is authenticated.
let private retainIn
    (machine: Machine)
    (slot: int)
    (fetch: string -> int -> byte[] option)
    : bool =
    let retained =
        guarded (fun () ->
            match machine.Journal (readDurable slot) with
            | None -> None
            | Some state ->
                match surveyRoots machine state with
                | None -> None
                | Some survey ->
                    // Prefer the current candidate, which its root replaces atomically.
                    let index =
                        if survey.CandidateRoot >= 0 then survey.CandidateRoot
                        elif survey.AbsentRoot >= 0 then survey.AbsentRoot
                        else survey.ObsoleteRoot
                    if index < 0 || not survey.FloorKnown then None
                    else
                        match admit machine.Target survey.Floor machine.VerifyPackage machine.VerifyBoot fetch with
                        | None -> None
                        | Some admitted ->
                            let key = rootKey machine.Prefix index
                            // Make room before the download, not after it.
                            if index = survey.ObsoleteRoot && not (dropRoots machine.Shared [| key |]) then None
                            else
                                // Required on every attempt, not only after a drop: a
                                // volume change cut by a power failure blocks any new
                                // import until this has finished it.
                                match Packages.gcUnreferenced machine.Shared with
                                | Packages.Err _ -> None
                                | Packages.Ok _ ->
                                    let ok =
                                        PackageRelease.retainGeneration
                                            machine.Shared key machine.Target survey.Floor
                                            machine.VerifyPackage machine.VerifyBoot admitted
                                    // The outcome is settled, so this one is best effort:
                                    // free a replaced candidate or a failed import now.
                                    collect machine.Shared
                                    if ok then Some true else None)
    retained.IsSome

/// How a pending state is persisted: as a trial for the boot selector ...
let private onTrial (pending: BootState.State) : BootState.State option = Some pending

/// ... or already confirmed. This takes three sequence numbers but one record
/// write. The parity still alternates, so the current record stays intact.
let private atOnce (pending: BootState.State) : BootState.State option =
    match BootState.consume pending with
    | None -> None
    | Some tried -> BootState.confirm tried

/// Verify root `index` in full, then stage it if it holds exactly `release`.
let private selectRoot
    (machine: Machine)
    (slot: int)
    (state: BootState.State)
    (index: int)
    (release: PackageRelease.BootRelease)
    (settle: BootState.State -> BootState.State option)
    : View option =
    match openRoot machine index with
    | None -> None
    | Some fresh ->
        try
            let next = imageOf release
            if not (holds fresh next) then None
            elif not (machine.Materialize (1 - slot) fresh next) then None
            else
                let step (current: BootState.State) : BootState.State option =
                    match BootState.stage current next with
                    | None -> None
                    | Some pending -> settle pending
                match transitionIn machine.Journal slot state step with
                | None -> None
                | Some selected -> Some (viewOf selected)
        finally
            PackageRelease.closeGeneration fresh

/// Stage the exact generation behind the live handle `os`.
let private promoteIn (machine: Machine) (slot: int) (os: PackageRelease.OsGeneration) : View option =
    guarded (fun () ->
        match machine.Journal (readDurable slot) with
        | None -> None
        | Some state ->
            match PackageRelease.generationRelease os with
            | None -> None
            | Some release ->
                if state.Phase <> BootState.PhaseStable || release.Generation <= state.HighWater then None
                else
                    // The handle can be old, so selectRoot checks everything again.
                    let index = rootOf machine os
                    if index < 0 then None else selectRoot machine slot state index release onTrial)

let private rollbackIn
    (machine: Machine)
    (slot: int)
    (settle: BootState.State -> BootState.State option)
    : View option =
    guarded (fun () ->
        match machine.Journal (readDurable slot) with
        | None -> None
        | Some state ->
            let previous : BootState.Image = BootState.image state (1 - slot)
            if state.Phase <> BootState.PhaseStable then None
            else
                match openImage machine previous with
                | None -> None
                | Some os ->
                    try
                        if not (machine.Materialize (1 - slot) os previous) then None
                        else
                            let step (current: BootState.State) : BootState.State option =
                                match BootState.rollback current with
                                | None -> None
                                | Some pending -> settle pending
                            match transitionIn machine.Journal slot state step with
                            | None -> None
                            | Some selected -> Some (viewOf selected)
                    finally
                        PackageRelease.closeGeneration os)

let private confirmIn (machine: Machine) (slot: int) : View option =
    guarded (fun () ->
        match machine.Journal (readDurable slot) with
        | None -> None
        | Some state ->
            if state.Phase <> BootState.PhaseTried then None
            else
                match openImage machine (BootState.image state slot) with
                | None -> None
                | Some os ->
                    PackageRelease.closeGeneration os
                    match transitionIn machine.Journal slot state BootState.confirm with
                    | None -> None
                    | Some confirmed -> Some (viewOf confirmed))

let private currentIn (machine: Machine) (slot: int) : PackageRelease.OsGeneration option =
    guarded (fun () ->
        match peek machine slot with
        | None -> None
        | Some state -> openImage machine (BootState.image state slot))

/// While pending, the other slot holds the next image, not the previous one.
let private previousIn (machine: Machine) (slot: int) : PackageRelease.OsGeneration option =
    guarded (fun () ->
        match peek machine slot with
        | None -> None
        | Some state ->
            if state.Phase = BootState.PhasePending then None
            else openImage machine (BootState.image state (1 - slot)))

let private candidateIn (machine: Machine) (slot: int) : PackageRelease.OsGeneration option =
    guarded (fun () ->
        match peek machine slot with
        | None -> None
        | Some state -> openNewest machine state.HighWater)

/// The numbers that currentIn, previousIn and candidateIn would offer, going by
/// signed metadata alone.
let private numbersIn (machine: Machine) (slot: int) : Generations option =
    guarded (fun () ->
        match peek machine slot with
        | None -> None
        | Some state ->
            let running : BootState.Image = BootState.image state slot
            let other : BootState.Image = BootState.image state (1 - slot)
            let mutable current = 0L
            let mutable previous = 0L
            let mutable candidate = 0L
            for i = 0 to RootCount - 1 do
                match describeRoot machine i with
                | None -> ()
                | Some release ->
                    if describes release running then current <- release.Generation
                    elif describes release other then
                        if state.Phase <> BootState.PhasePending then previous <- release.Generation
                    elif release.Generation > state.HighWater && release.Generation > candidate then
                        candidate <- release.Generation
            let numbers : Generations = { Current = current; Previous = previous; Candidate = candidate }
            Some numbers)

/// Write both records of a new machine, so that either one alone is enough.
let private initializeRecords (image: BootState.Image) (backend: BlockLease.BlockBackend) : BootState.State option =
    match BootState.initial image with
    | None -> None
    | Some first ->
        match writeRecord backend first with
        | None -> None
        | Some _ ->
            let second : BootState.State =
                { Sequence = first.Sequence + 1L
                  HighWater = first.HighWater
                  Good = first.Good
                  Phase = first.Phase
                  A = first.A
                  B = first.B }
            writeState backend first second

/// Verify, materialize and select root 0 of a new machine. The records come last.
let private selectFirst (machine: Machine) : View option =
    match openRoot machine 0 with
    | None -> None
    | Some os ->
        try
            match PackageRelease.generationRelease os with
            | None -> None
            | Some release ->
                let image = imageOf release
                if not (machine.Materialize 0 os image) then None
                else
                    match machine.Journal (initializeRecords image) with
                    | None -> None
                    | Some state -> Some (viewOf state)
        finally
            PackageRelease.closeGeneration os

let private provisionIn (machine: Machine) (fetch: string -> int -> byte[] option) : View option =
    if not (PackageRelease.retainGeneration
                machine.Shared (rootKey machine.Prefix 0) machine.Target 0L
                machine.VerifyPackage machine.VerifyBoot fetch) then None
    else selectFirst machine

/// True when the first `count` blocks are readable and zero.
let private blank (backend: BlockLease.BlockBackend) (count: int64) : bool =
    let block = Array.zeroCreate<byte> BlockBytes
    let mutable ok = true
    let mutable at = 0L
    while ok && at < count do
        ok <- backend.ReadBlock at block 0 && allZero block
        at <- at + 1L
    ok

// ---- Shared store: this machine ---------------------------------------------

/// Bring an EFI partition to exactly `image`. Flush before trusting what is
/// already there: a failed flush can leave bytes readable but not durable.
let private materializeEfi
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (slot: int)
    (os: PackageRelease.OsGeneration)
    (image: BootState.Image)
    : bool =
    withEfi openPartition slot (fun backend ->
        if backend.Flush () && efiValid backend image then true
        else writeEfi backend (fun at count -> PackageRelease.readPayload os at count) image)

let private hostMachine
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : Machine =
    { Journal = (fun body -> withBoot openPartition body)
      Materialize = (fun slot os image -> materializeEfi openPartition slot os image)
      Prefix = HostPrefix
      Shared = store
      Target = target
      VerifyPackage = verifyPackage
      VerifyBoot = verifyBoot }

/// Some true for a version 2 disk, Some false for version 1, and None if that
/// cannot be determined. Call it before partition 7 is in use.
let sharedLayout (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option) : bool option =
    guarded (fun () ->
        match openPartition SharedPartition with
        | None -> None
        | Some (backend, close) ->
            let blocks = backend.TotalBlocks
            close ()
            if blocks = int64 PackageStorage.CasPoolBlocks then Some true
            elif blocks = int64 PackageStorage.PackagePoolBlocks then Some false
            else None)

/// Install the first generation on a blank version 2 disk. Partitions 2 and 7
/// must be entirely zero, so an attempt that fails after formatting must be erased
/// before a retry. A release that is not authentic is refused before any write.
let provisionGeneration
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : View option =
    guarded (fun () ->
        match admit target 0L verifyPackage verifyBoot fetch with
        | None -> None
        | Some admitted ->
            withPartition openPartition SharedPartition (int64 PackageStorage.CasPoolBlocks) (fun backend ->
                let records =
                    withPartition openPartition BootPartition (BootState.BootSectors / SectorsPerBlock) (fun boot ->
                        if blank boot boot.TotalBlocks then Some true else None)
                if records.IsNone || not (blank backend backend.TotalBlocks) then None
                else
                    match Packages.createStore backend PackageStorage.CasMaxPackages with
                    | Packages.Err _ -> None
                    | Packages.Ok store ->
                        provisionIn (hostMachine openPartition target store verifyPackage verifyBoot) admitted))

/// Mount the shared store after verifying the running signed generation in it.
/// The caller owns the result and must call Close. Never writes or formats.
let openShared
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : Running option =
    guarded (fun () ->
        match withBoot openPartition readState with
        | None -> None
        | Some state ->
            match openPartition SharedPartition with
            | None -> None
            | Some (backend, close) ->
                let mutable keep = false
                try
                    if backend.TotalBlocks <> int64 PackageStorage.CasPoolBlocks then None
                    else
                        match Packages.mountStore backend with
                        | Packages.Err _ -> None
                        | Packages.Ok store ->
                            let machine = hostMachine openPartition target store verifyPackage verifyBoot
                            match openImage machine (BootState.image state (runningSlot state)) with
                            | None -> None
                            | Some os ->
                                PackageRelease.closeGeneration os
                                let running : Running = { Store = store; Close = close; View = viewOf state }
                                keep <- true
                                Some running
                finally
                    if not keep then close ())

// `slot` is the running slot and `store` its shared store, both from openShared.

/// Open the running generation. Never writes.
let openCurrent
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : OsGeneration option =
    currentIn (hostMachine openPartition target store verifyPackage verifyBoot) slot

/// Open the retained good generation of the other slot. None while an image is
/// pending. Never writes.
let openPrevious
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : OsGeneration option =
    previousIn (hostMachine openPartition target store verifyPackage verifyBoot) slot

/// Open the retained generation that no boot record has named yet. Never writes.
let openCandidate
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : OsGeneration option =
    candidateIn (hostMachine openPartition target store verifyPackage verifyBoot) slot

/// Numbers of the generations that openCurrent, openPrevious and openCandidate
/// would open, for display. Checks signatures, but not packages or images, so
/// opening one can still fail. Never writes.
let sharedGenerations
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : Generations option =
    numbersIn (hostMachine openPartition target store verifyPackage verifyBoot) slot

/// Download a generation newer than every one staged or retained so far, and
/// keep it as the candidate. Changes neither the boot records nor an EFI image.
let retain
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetch: string -> int -> byte[] option)
    : bool =
    retainIn (hostMachine openPartition target store verifyPackage verifyBoot) slot fetch

/// Stable only: stage the open candidate `os` for one trial boot. Needs no
/// network. The caller still closes `os`.
let promote
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (os: OsGeneration)
    : View option =
    promoteIn (hostMachine openPartition target store verifyPackage verifyBoot) slot os

/// Stable only: stage the previous generation for one trial boot, rewriting its
/// EFI partition if an interrupted promotion damaged it.
let rollbackShared
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : View option =
    rollbackIn (hostMachine openPartition target store verifyPackage verifyBoot) slot onTrial

/// Tried only: make the running trial generation the good one.
let confirmShared
    (openPartition: int -> (BlockLease.BlockBackend * (unit -> unit)) option)
    (target: string)
    (slot: int)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : View option =
    confirmIn (hostMachine openPartition target store verifyPackage verifyBoot) slot

// ---- Shared store: a guest --------------------------------------------------
//
// A guest has its own generations, selection and high-water mark. Its authority
// is the lease: a key names roots but proves nothing. Only the trusted owner may
// hold a GuestDeployment. A preview gets an OsGeneration, or less.

/// Administrative authority over one guest's updates, and over nothing else.
type GuestDeployment = private { Admin: Machine }

type GuestRun =
    { Boot: View
      Os: OsGeneration }

/// Bind a private lease, whose first two blocks hold the boot records, to a CAS
/// key prefix. The owner must pair each lease with one prefix, permanently, and
/// use neither for anything else. None for the host's own prefix.
let openGuest
    (lease: BlockLease.BlockBackend)
    (prefix: string)
    (target: string)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : GuestDeployment option =
    if isNull prefix || prefix.Length = 0 || prefix = HostPrefix then None
    elif not (Packages.isValidProfileId (rootKey prefix 0)) || lease.TotalBlocks < 2L then None
    else
        let machine : Machine =
            { Journal = (fun body -> body lease)
              Materialize = (fun _ _ _ -> true)
              Prefix = prefix
              Shared = store
              Target = target
              VerifyPackage = verifyPackage
              VerifyBoot = verifyBoot }
        let guest : GuestDeployment = { Admin = machine }
        Some guest

/// True when both records are blank and every key is unused.
let private isUnused (machine: Machine) : bool =
    let mutable unused = true
    for i = 0 to RootCount - 1 do
        match Packages.rootRefs machine.Shared (rootKey machine.Prefix i) with
        | Packages.Err Packages.NotFound -> ()
        | _ -> unused <- false
    if not unused then false
    else
        // The journal can only return a state, so note the check on the side.
        let blankRecords : bool ref = ref false
        machine.Journal (fun backend ->
            blankRecords.Value <- blank backend 2L
            None)
        |> ignore
        blankRecords.Value

/// Give a new guest its first generation. Its records must be blank and its keys
/// unused, so a mistaken prefix cannot take over another guest's roots.
let provisionGuest (guest: GuestDeployment) (fetch: string -> int -> byte[] option) : View option =
    guarded (fun () -> if isUnused guest.Admin then provisionIn guest.Admin fetch else None)

/// Current state, without changing or verifying anything.
let guestView (guest: GuestDeployment) : View option =
    guarded (fun () ->
        match guest.Admin.Journal readState with
        | None -> None
        | Some state -> Some (viewOf state))

/// Choose what a guest runs next, as the boot selector does for the host. Call
/// exactly once per guest start: a pending generation gets this one attempt, and
/// one still unconfirmed from the last start is rejected. The caller closes Os.
let startGuest (guest: GuestDeployment) : GuestRun option =
    let machine = guest.Admin
    let step (state: BootState.State) (change: BootState.State -> BootState.State option) : BootState.State option =
        transitionIn machine.Journal (runningSlot state) state change
    let run (state: BootState.State) : GuestRun option =
        match openImage machine (BootState.image state (runningSlot state)) with
        | None -> None
        | Some os ->
            let started : GuestRun = { Boot = viewOf state; Os = os }
            Some started
    let rejectAndRun (state: BootState.State) : GuestRun option =
        match step state BootState.reject with
        | None -> None
        | Some good -> run good
    guarded (fun () ->
        match machine.Journal readFlushed with
        | None -> None
        | Some state ->
            if state.Phase = BootState.PhaseStable then run state
            elif state.Phase = BootState.PhaseTried then rejectAndRun state
            else
                match step state BootState.consume with
                | None -> None
                | Some tried ->
                    match run tried with
                    | Some started -> Some started
                    | None -> rejectAndRun tried)

// `slot` is the slot the guest runs from, as reported by startGuest.

let guestCurrent (guest: GuestDeployment) (slot: int) : OsGeneration option = currentIn guest.Admin slot
let guestPrevious (guest: GuestDeployment) (slot: int) : OsGeneration option = previousIn guest.Admin slot
let guestCandidate (guest: GuestDeployment) (slot: int) : OsGeneration option = candidateIn guest.Admin slot

let retainGuest (guest: GuestDeployment) (slot: int) (fetch: string -> int -> byte[] option) : bool =
    retainIn guest.Admin slot fetch

let promoteGuest (guest: GuestDeployment) (slot: int) (os: OsGeneration) : View option =
    promoteIn guest.Admin slot os

let rollbackGuest (guest: GuestDeployment) (slot: int) : View option = rollbackIn guest.Admin slot onTrial
let confirmGuest (guest: GuestDeployment) (slot: int) : View option = confirmIn guest.Admin slot

// ---- Shared store: a machine history ----------------------------------------
//
// A guest whose generations are pinned from ones already open in the same store,
// instead of downloaded. Its owner chooses each one explicitly, so a change takes
// effect at once: the records go from stable to stable in one write. These calls
// refuse a guest that has a trial in progress.

[<Literal>]
let private MaxMachineKey = 48

/// openGuest for a machine history. `key` must be a valid profile ID of at most 48
/// characters. The owner must never reuse it for another machine.
let openMachine
    (journal: BlockLease.BlockBackend)
    (key: string)
    (target: string)
    (store: Packages.PackageStore)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    : GuestDeployment option =
    if not (Packages.isValidProfileId key) || key.Length > MaxMachineKey then None
    else openGuest journal key target store verifyPackage verifyBoot

let private stableState
    (machine: Machine)
    (read: BlockLease.BlockBackend -> BootState.State option)
    : BootState.State option =
    match machine.Journal read with
    | Some state when state.Phase = BootState.PhaseStable -> Some state
    | _ -> None

/// Active, previous, revision and high-water mark, from the records alone. The
/// revision grows with every change. All zero if there is no valid stable state.
let machineIds (journal: BlockLease.BlockBackend) : struct (int64 * int64 * int64 * int64) =
    let found =
        guarded (fun () -> if journal.TotalBlocks < 2L then None else readState journal)
    match found with
    | Some state when state.Phase = BootState.PhaseStable ->
        let active : BootState.Image = BootState.image state state.Good
        let previous : BootState.Image = BootState.image state (1 - state.Good)
        struct (active.Generation, previous.Generation, state.Sequence, state.HighWater)
    | _ -> struct (0L, 0L, 0L, 0L)

/// Pin the open generation `os` as the first one of an unused machine. After a
/// failure, call deleteMachine before trying again.
let createMachine (guest: GuestDeployment) (os: OsGeneration) : View option =
    let machine = guest.Admin
    guarded (fun () ->
        if PackageRelease.generation os = 0L || not (isUnused machine) then None
        elif not (PackageRelease.pinGeneration machine.Shared (rootKey machine.Prefix 0) os) then None
        else selectFirst machine)

/// Open the active generation, verified in full. Never writes.
let openMachineGeneration (guest: GuestDeployment) : OsGeneration option =
    let machine = guest.Admin
    guarded (fun () ->
        match stableState machine readState with
        | None -> None
        | Some state -> openImage machine (BootState.image state state.Good))

/// Switch to exactly the open generation `os`, which must be newer than the
/// high-water mark. The active one becomes the previous one. If this is
/// interrupted, the root it pinned is an unselected candidate, reused by a retry.
let updateMachine (guest: GuestDeployment) (os: OsGeneration) : View option =
    let machine = guest.Admin
    guarded (fun () ->
        match stableState machine readFlushed with
        | None -> None
        | Some state ->
            match PackageRelease.generationRelease os with
            | None -> None
            | Some release ->
                if release.Generation <= state.HighWater then None
                else
                    match surveyRoots machine state with
                    | None -> None
                    | Some survey ->
                        let held = rootOf machine os
                        // A candidate gives way only to a newer generation, so
                        // the replay floor never drops.
                        let index =
                            if held >= 0 then held
                            elif survey.AbsentRoot >= 0 then survey.AbsentRoot
                            elif survey.ObsoleteRoot >= 0 then survey.ObsoleteRoot
                            elif survey.CandidateNumber < release.Generation then survey.CandidateRoot
                            else -1
                        if index < 0 then None
                        elif held < 0
                             && not (PackageRelease.pinGeneration machine.Shared (rootKey machine.Prefix index) os) then None
                        else
                            let selected = selectRoot machine state.Good state index release atOnce
                            // The pin may have replaced a root's last use of its packages.
                            if selected.IsSome && held < 0 && index <> survey.AbsentRoot then collect machine.Shared
                            selected)

/// Switch back to the previous generation, which becomes the active one. The
/// high-water mark stays.
let rollbackMachine (guest: GuestDeployment) : View option =
    let machine = guest.Admin
    guarded (fun () ->
        match stableState machine readFlushed with
        | None -> None
        | Some state -> rollbackIn machine state.Good atOnce)

/// Zero both records. The current one goes last, so an interruption leaves either
/// the current state or none, never an older one.
let private eraseRecords (journal: BlockLease.BlockBackend) : bool =
    let last =
        match readState journal with
        | Some state -> BootState.sector state / SectorsPerBlock
        | None -> 0L
    let zero = Array.zeroCreate<byte> BlockBytes
    journal.WriteBlock (1L - last) zero 0
    && journal.Flush ()
    && journal.WriteBlock last zero 0
    && journal.Flush ()
    && blank journal 2L

/// Forget a machine: durably erase its records, then remove its roots together.
/// Generations still open stay usable until closed. Also cleans up after an
/// interrupted create or delete, and may be repeated until it returns true.
let deleteMachine (guest: GuestDeployment) : bool =
    let machine = guest.Admin
    let deleted =
        guarded (fun () ->
            // The journal can only return a state, so note the result on the side.
            let erased : bool ref = ref false
            machine.Journal (fun backend ->
                erased.Value <- eraseRecords backend
                None)
            |> ignore
            if not erased.Value then None
            else
                let keys = Array.zeroCreate<string> RootCount
                for i = 0 to RootCount - 1 do
                    keys.[i] <- rootKey machine.Prefix i
                if not (dropRoots machine.Shared keys) then None
                else
                    collect machine.Shared
                    Some true)
    deleted.IsSome
