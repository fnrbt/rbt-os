#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../lib/storage/VfsScope.fs"
#load "../user/nt/nt_vfs_bridge.fs"

open System
open BlockLease
open BlockPool

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectCatOk (name: string) (r: CatalogResult<'T>) : 'T =
    match r with
    | CatalogResult.Ok v ->
        passed <- passed + 1
        v
    | CatalogResult.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectCatErr (name: string) (want: CatalogError) (r: CatalogResult<'T>) =
    match r with
    | CatalogResult.Err e when e = want ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Err %A, got %A" name want other

let expectLeaseOk (name: string) (r: BlockResult<'T>) : 'T =
    match r with
    | BlockLease.Ok v ->
        passed <- passed + 1
        v
    | BlockLease.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectLeaseErr (name: string) (want: BlockError) (r: BlockResult<'T>) =
    match r with
    | BlockLease.Err e when e = want ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Err %A, got %A" name want other

let makePattern (seed: byte) : byte[] =
    let b = Array.zeroCreate<byte> BlockSize
    for i = 0 to BlockSize - 1 do
        b.[i] <- byte ((int seed * 37 + i * 19 + (i >>> 8) * 11) &&& 0xFF)
    b

let bytesEqual (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) : bool =
    let mutable ok = true
    for i = 0 to len - 1 do
        if a.[aOff + i] <> b.[bOff + i] then ok <- false
    ok

// Inspectable raw disk wrapper for corruption & fault-injection tests.
type InspectableDisk(totalBlocks: int) =
    let blocks = Array.init totalBlocks (fun _ -> Array.zeroCreate<byte> BlockSize)
    let mutable failWriteOnRange : (int64 * int64) option = None
    let mutable failWritesRemaining = 0

    member _.Blocks = blocks
    member _.ArmRangeWriteFailure(lo: int64, hi: int64, count: int) =
        failWriteOnRange <- Some (lo, hi)
        failWritesRemaining <- count
    member _.ClearFaults() =
        failWriteOnRange <- None
        failWritesRemaining <- 0

    member _.Backend : BlockBackend = {
        TotalBlocks = int64 totalBlocks
        ReadBlock = fun blk dst dstOff ->
            if blk < 0L || blk >= int64 totalBlocks || dstOff < 0 || dstOff > dst.Length - BlockSize then
                false
            else
                Array.blit blocks.[int blk] 0 dst dstOff BlockSize
                true
        WriteBlock = fun blk src srcOff ->
            if blk < 0L || blk >= int64 totalBlocks || srcOff < 0 || srcOff > src.Length - BlockSize then
                false
            else
                match failWriteOnRange with
                | Some (lo, hi) when blk >= lo && blk <= hi && failWritesRemaining > 0 ->
                    failWritesRemaining <- failWritesRemaining - 1
                    false
                | _ ->
                    Array.blit src srcOff blocks.[int blk] 0 BlockSize
                    true
        Flush = fun () -> true
    }

// Minimal in-memory VfsScope.BackingStore for NtVfsBridge integration tests.
type MemNode =
    | MemDir of children: (string * MemNode) list ref
    | MemFile of data: byte[] ref

type MemFs() =
    let root = MemDir (ref [])
    let lookup (segs: string[]) =
        let mutable cur = Some root
        let mutable i = 0
        while i < segs.Length && cur.IsSome do
            match cur.Value with
            | MemDir cs ->
                cur <- cs.Value |> List.tryFind (fun (k, _) -> k = segs.[i]) |> Option.map snd
            | MemFile _ -> cur <- None
            i <- i + 1
        cur
    let lookupParent (segs: string[]) =
        if segs.Length = 0 then None
        else
            match lookup (Array.sub segs 0 (segs.Length - 1)) with
            | Some (MemDir cs) -> Some (cs, segs.[segs.Length - 1])
            | _ -> None
    member _.SeedDir(segs: string[]) =
        let mutable cur = root
        for seg in segs do
            match cur with
            | MemDir cs ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = seg) with
                | Some (_, MemDir sub) -> cur <- MemDir sub
                | None ->
                    let sub = ref []
                    cs.Value <- (seg, MemDir sub) :: cs.Value
                    cur <- MemDir sub
                | Some _ -> failwithf "collision at %s" seg
            | MemFile _ -> failwithf "not a dir at %s" seg
    member _.Store : VfsScope.BackingStore = {
        Stat = fun segs ->
            match lookup segs with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some (MemDir _) -> VfsScope.Ok { VfsScope.Kind = VfsScope.Dir; Size = 0L }
            | Some (MemFile d) -> VfsScope.Ok { VfsScope.Kind = VfsScope.File; Size = int64 d.Value.Length }
        List = fun segs ->
            match lookup segs with
            | Some (MemDir cs) ->
                let arr =
                    cs.Value
                    |> List.map (fun (n, node) ->
                        let e : VfsScope.DirEntry =
                            match node with
                            | MemDir _ -> { Name = n; Kind = VfsScope.Dir; Size = 0L }
                            | MemFile d -> { Name = n; Kind = VfsScope.File; Size = int64 d.Value.Length }
                        e)
                    |> List.toArray
                VfsScope.Ok arr
            | Some (MemFile _) -> VfsScope.Err VfsScope.NotDirectory
            | None -> VfsScope.Err VfsScope.NotFound
        ReadFile = fun segs ->
            match lookup segs with
            | Some (MemFile d) -> VfsScope.Ok (Array.copy d.Value)
            | Some (MemDir _) -> VfsScope.Err VfsScope.IsDirectory
            | None -> VfsScope.Err VfsScope.NotFound
        WriteFile = fun segs data ->
            match lookupParent segs with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | Some (_, MemDir _) -> VfsScope.Err VfsScope.IsDirectory
                | Some (_, MemFile d) ->
                    d.Value <- Array.copy data
                    VfsScope.Ok ()
                | None ->
                    cs.Value <- (name, MemFile (ref (Array.copy data))) :: cs.Value
                    VfsScope.Ok ()
        Mkdir = fun segs ->
            match lookupParent segs with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some (cs, name) ->
                match cs.Value |> List.tryFind (fun (k, _) -> k = name) with
                | Some _ -> VfsScope.Err VfsScope.AlreadyExists
                | None ->
                    cs.Value <- (name, MemDir (ref [])) :: cs.Value
                    VfsScope.Ok ()
        Delete = fun segs ->
            match lookupParent segs with
            | None -> VfsScope.Err VfsScope.NotFound
            | Some (cs, name) ->
                if cs.Value |> List.exists (fun (k, _) -> k = name) then
                    cs.Value <- cs.Value |> List.filter (fun (k, _) -> k <> name)
                    VfsScope.Ok ()
                else
                    VfsScope.Err VfsScope.NotFound
    }

// Helper: find physical blocks backing a volume ID in a mounted BlockLease pool.
// (We inspect via a disk wrapper comparing changed blocks after writes.)
let findChangedBlockIndices (before: byte[][]) (after: byte[][]) : int[] =
    let hits = ResizeArray<int>()
    for i = 0 to before.Length - 1 do
        if not (bytesEqual before.[i] 0 after.[i] 0 BlockSize) then
            hits.Add(i)
    hits.ToArray()

printfn "=== BlockPool Test Suite ==="

// ----------------------------------------------------------------------------
// 1. Format, catalog creation, multi-volume provisioning, invalid/dup names
// ----------------------------------------------------------------------------
let disk = InspectableDisk(128)
expectCatErr "mountAndOpen unformatted fails" (Lease CorruptMetadata) (mountAndOpen disk.Backend)

let rawPool = expectLeaseOk "raw format" (BlockLease.format disk.Backend 16)
expectCatErr "mountAndOpen pool without catalog returns NotFound" NotFound (mountAndOpen disk.Backend)

let cat = expectCatOk "openOrCreateCatalog creates volume 1L" (openOrCreateCatalog rawPool 16)
check "initial catalog empty" ((listEntries cat).Length = 0)

let badNames = [| ""; null; String('a', 65); "bad\x00name"; "bad\nname"; "bad\tname"; "bad\x7fname"; "caf\u00e9" |]
for idx = 0 to badNames.Length - 1 do
    expectCatErr (sprintf "reject invalid name #%d" idx) InvalidName (provisionVolume cat badNames.[idx] 1 4)
    expectCatErr (sprintf "openOwner invalid name #%d" idx) InvalidName (openOwner cat badNames.[idx])
    expectCatErr (sprintf "uninstall invalid name #%d" idx) InvalidName (uninstallVolume cat badNames.[idx])

let maxLenName = String('x', 64)
let profOwner = expectCatOk "provision browser-default/profile" (provisionVolume cat "browser-default/profile" 2 8)
let cacheOwner = expectCatOk "provision browser-default/cache" (provisionVolume cat "browser-default/cache" 3 8)
let ntOwner = expectCatOk "provision nt-disk/system" (provisionVolume cat "nt-disk/system" 2 8)
let maxNameOwner = expectCatOk "provision 64-byte name" (provisionVolume cat maxLenName 1 4)

let profId = BlockLease.volumeId profOwner
let cacheId = BlockLease.volumeId cacheOwner
let ntId = BlockLease.volumeId ntOwner
check "catalog volume reserved 1L so first user volume is 2L" (profId = 2L)
check "second user volume is 3L" (cacheId = 3L)
check "third user volume is 4L" (ntId = 4L)
check "distinct volume IDs" (BlockLease.volumeId maxNameOwner = 5L)

expectCatErr "duplicate name rejected" AlreadyExists (provisionVolume cat "browser-default/profile" 1 4)
expectCatErr "openOwner missing" NotFound (openOwner cat "does-not-exist")
expectCatErr "uninstall missing" NotFound (uninstallVolume cat "does-not-exist")

let snap = listEntries cat
check "listEntries returns 4 entries" (snap.Length = 4)
check "entry 0 metadata" (snap.[0].Name = "browser-default/profile" && snap.[0].VolumeId = 2L && snap.[0].CreatedSeq = 1L && snap.[0].MaxBlocks = 8)
check "entry 1 metadata" (snap.[1].Name = "browser-default/cache" && snap.[1].VolumeId = 3L && snap.[1].CreatedSeq = 2L && snap.[1].MaxBlocks = 8)
check "entry 2 metadata" (snap.[2].Name = "nt-disk/system" && snap.[2].VolumeId = 4L && snap.[2].CreatedSeq = 3L && snap.[2].MaxBlocks = 8)
// Snapshot isolation
snap.[0] <- { Name = "tampered"; VolumeId = 99L; CreatedSeq = 99L; MaxBlocks = 1 }
check "listEntries snapshot isolated" ((listEntries cat).[0].Name = "browser-default/profile")

// Write distinct data patterns to each volume.
let pProf0 = makePattern 11uy
let pProf1 = makePattern 12uy
let pCache0 = makePattern 21uy
let pNt0 = makePattern 31uy
let profSess = expectLeaseOk "prof session" (delegateSession profOwner true)
let cacheSess = expectLeaseOk "cache session" (delegateSession cacheOwner true)
let ntSess = expectLeaseOk "nt session" (delegateSession ntOwner true)

expectLeaseOk "write prof 0" (writeBlock profSess 0 pProf0 0)
expectLeaseOk "write prof 1" (writeBlock profSess 1 pProf1 0)
expectLeaseOk "write cache 0" (writeBlock cacheSess 0 pCache0 0)
expectLeaseOk "write nt 0" (writeBlock ntSess 0 pNt0 0)
expectLeaseOk "flush prof" (flush profSess)

// ----------------------------------------------------------------------------
// 2. Simulated reboot via BlockLease.mount + openOrCreateCatalog
// ----------------------------------------------------------------------------
let poolAfterReboot = expectLeaseOk "remount pool" (BlockLease.mount disk.Backend)
let catAfterReboot = expectCatOk "openOrCreateCatalog remount" (openOrCreateCatalog poolAfterReboot 16)
let entries2 = listEntries catAfterReboot
check "reboot preserves 4 entries" (entries2.Length = 4)
check "reboot preserves profile entry" (entries2.[0].Name = "browser-default/profile" && entries2.[0].VolumeId = profId && entries2.[0].CreatedSeq = 1L && entries2.[0].MaxBlocks = 8)
check "reboot preserves cache entry" (entries2.[1].Name = "browser-default/cache" && entries2.[1].VolumeId = cacheId && entries2.[1].CreatedSeq = 2L && entries2.[1].MaxBlocks = 8)
check "reboot preserves nt entry" (entries2.[2].Name = "nt-disk/system" && entries2.[2].VolumeId = ntId && entries2.[2].CreatedSeq = 3L && entries2.[2].MaxBlocks = 8)
check "reboot preserves 64-byte name" (entries2.[3].Name = maxLenName)

let rBuf = Array.zeroCreate<byte> BlockSize
let profOwner2 = expectCatOk "reopen profile owner" (openOwner catAfterReboot "browser-default/profile")
let profSess2 = expectLeaseOk "reopen profile session" (delegateSession profOwner2 false)
expectLeaseOk "read prof 0 after reboot" (readBlock profSess2 0 rBuf 0)
check "prof block 0 data intact" (bytesEqual rBuf 0 pProf0 0 BlockSize)
expectLeaseOk "read prof 1 after reboot" (readBlock profSess2 1 rBuf 0)
check "prof block 1 data intact" (bytesEqual rBuf 0 pProf1 0 BlockSize)

let cacheOwner2 = expectCatOk "reopen cache owner" (openOwner catAfterReboot "browser-default/cache")
let cacheSess2 = expectLeaseOk "reopen cache session" (delegateSession cacheOwner2 false)
expectLeaseOk "read cache 0 after reboot" (readBlock cacheSess2 0 rBuf 0)
check "cache block 0 data intact" (bytesEqual rBuf 0 pCache0 0 BlockSize)

// ----------------------------------------------------------------------------
// 3. Uninstall revokes sessions, reclaims ALL physical blocks, persists removal
// ----------------------------------------------------------------------------
let tightDisk = InspectableDisk(24)
let tightCat = expectCatOk "tight formatAndOpen" (formatAndOpen tightDisk.Backend 8)
// Data blocks left after pool metadata + 2 catalog blocks:
//   superblocks(2) + tables(2 * 1 = 2) + catalog(2) = 6 -> 18 free data blocks
let vA = expectCatOk "provision volA filling all 18 free blocks" (provisionVolume tightCat "app/a" 18 18)
expectCatErr "pool now full" (Lease PoolFull) (provisionVolume tightCat "app/b" 1 1)
let sA = expectLeaseOk "delegate sA" (delegateSession vA true)
expectLeaseOk "write volA block 0" (writeBlock sA 0 (makePattern 77uy) 0)

expectCatOk "uninstall app/a" (uninstallVolume tightCat "app/a")
expectLeaseErr "sA capacity revoked immediately" Revoked (capacity sA)
expectLeaseErr "sA read revoked immediately" Revoked (readBlock sA 0 rBuf 0)
expectLeaseErr "sA write revoked immediately" Revoked (writeBlock sA 0 (makePattern 88uy) 0)
expectLeaseErr "sA flush revoked immediately" Revoked (flush sA)
expectCatErr "openOwner after uninstall NotFound" NotFound (openOwner tightCat "app/a")
check "catalog empty after uninstall" ((listEntries tightCat).Length = 0)

// Reclaim verification: new volume can allocate ALL 18 blocks again!
let vB = expectCatOk "reclaim all 18 blocks in app/b" (provisionVolume tightCat "app/b" 18 18)
check "app/b gets fresh volume ID" (BlockLease.volumeId vB > BlockLease.volumeId vA)
expectLeaseOk "read reclaimed block is zeroed" (readBlock (expectLeaseOk "sB" (delegateSession vB false)) 0 rBuf 0)
check "reclaimed block zeroed on reallocation" (bytesEqual rBuf 0 (Array.zeroCreate<byte> BlockSize) 0 BlockSize)

// Reboot tight disk and confirm uninstall & new volume persisted.
let tightCat2 = expectCatOk "mountAndOpen tight disk after uninstall" (mountAndOpen tightDisk.Backend)
let tightEntries = listEntries tightCat2
check "only app/b survives reboot" (tightEntries.Length = 1 && tightEntries.[0].Name = "app/b")
expectCatErr "app/a stays gone after reboot" NotFound (openOwner tightCat2 "app/a")

// Reinstall same name "app/a" after freeing "app/b".
expectCatOk "uninstall app/b" (uninstallVolume tightCat2 "app/b")
let vAReinstall = expectCatOk "reinstall app/a" (provisionVolume tightCat2 "app/a" 4 8)
check "reinstalled app/a gets new volumeId" (BlockLease.volumeId vAReinstall > BlockLease.volumeId vB)

// ----------------------------------------------------------------------------
// 4. Cross-block record boundary (> 42 entries spanning multiple catalog blocks)
// ----------------------------------------------------------------------------
let bigDisk = InspectableDisk(256)
let bigCat = expectCatOk "big formatAndOpen" (formatAndOpen bigDisk.Backend 64)
for i = 0 to 49 do
    let name = sprintf "svc/vol-%03d" i
    let o = expectCatOk (sprintf "provision %s" name) (provisionVolume bigCat name 1 4)
    let s = expectLeaseOk (sprintf "sess %s" name) (delegateSession o true)
    expectLeaseOk (sprintf "write %s" name) (writeBlock s 0 (makePattern (byte (i + 1))) 0)

let bigCat2 = expectCatOk "remount big catalog" (mountAndOpen bigDisk.Backend)
let bigEntries = listEntries bigCat2
check "all 50 entries survive reboot" (bigEntries.Length = 50)
let mutable allMatch = true
for i = 0 to 49 do
    let name = sprintf "svc/vol-%03d" i
    if bigEntries.[i].Name <> name || bigEntries.[i].CreatedSeq <> int64 (i + 1) then
        allMatch <- false
    let o = expectCatOk (sprintf "reopen %s" name) (openOwner bigCat2 name)
    let s = expectLeaseOk (sprintf "resess %s" name) (delegateSession o false)
    expectLeaseOk (sprintf "reread %s" name) (readBlock s 0 rBuf 0)
    if not (bytesEqual rBuf 0 (makePattern (byte (i + 1))) 0 BlockSize) then
        allMatch <- false
check "all 50 entry names & data across block boundary intact" allMatch

// ----------------------------------------------------------------------------
// 5. Double-buffer crash recovery & corrupt catalog detection
// ----------------------------------------------------------------------------
let recDisk = InspectableDisk(32)
let recCat = expectCatOk "rec formatAndOpen" (formatAndOpen recDisk.Backend 8)
// Provision 1st volume -> Seq = 2, Slot 1 active
expectCatOk "rec provision v1" (provisionVolume recCat "rec/v1" 1 4) |> ignore
let snapBeforeV2 = recDisk.Blocks |> Array.map Array.copy
// Provision 2nd volume -> Seq = 3, Slot 0 active
expectCatOk "rec provision v2" (provisionVolume recCat "rec/v2" 1 4) |> ignore
let changed = findChangedBlockIndices snapBeforeV2 recDisk.Blocks

// Flip a byte in every block that changed for the catalog update of v2?
// Wait: BlockLease superblock + table also changed! Find the catalog slot 0
// block specifically by checking for "RBCT" magic (0x52, 0x42, 0x43, 0x54).
let catSlotBlocks = ResizeArray<int>()
for i = 0 to recDisk.Blocks.Length - 1 do
    let b = recDisk.Blocks.[i]
    if b.[0] = 0x52uy && b.[1] = 0x42uy && b.[2] = 0x43uy && b.[3] = 0x54uy then
        catSlotBlocks.Add(i)
check "found 2 catalog slot blocks (double-buffered)" (catSlotBlocks.Count = 2)
check "v2 update wrote blocks" (changed.Length > 0)

// Find the higher-seq slot (seq is i64 at offset 8, low byte is at index 8).
let slotA = catSlotBlocks.[0]
let slotB = catSlotBlocks.[1]
let seqA = int recDisk.Blocks.[slotA].[8]
let seqB = int recDisk.Blocks.[slotB].[8]
let primarySlot, backupSlot = if seqA > seqB then slotA, slotB else slotB, slotA

// Corrupt a byte in the PRIMARY slot body -> must recover to backup slot (only rec/v1)!
recDisk.Blocks.[primarySlot].[200] <- recDisk.Blocks.[primarySlot].[200] ^^^ 0xFFuy
let recMounted = expectCatOk "recover to prior valid catalog slot" (mountAndOpen recDisk.Backend)
let recEntries = listEntries recMounted
check "recovery rolled back to v1 cleanly" (recEntries.Length = 1 && recEntries.[0].Name = "rec/v1")

// Now corrupt BOTH catalog slots -> must return CorruptCatalog!
recDisk.Blocks.[backupSlot].[200] <- recDisk.Blocks.[backupSlot].[200] ^^^ 0xFFuy
expectCatErr "both catalog slots corrupt returns CorruptCatalog" CorruptCatalog (mountAndOpen recDisk.Backend)

// ----------------------------------------------------------------------------
// 6. Rollback on catalog write failure during provisionVolume (no block leak)
// ----------------------------------------------------------------------------
let faultDisk = InspectableDisk(24)
let faultCat = expectCatOk "fault formatAndOpen" (formatAndOpen faultDisk.Backend 8)
// Locate both catalog slot blocks so we can fault the next catalog slot write.
let fcSlots = ResizeArray<int>()
for i = 0 to faultDisk.Blocks.Length - 1 do
    let b = faultDisk.Blocks.[i]
    if b.[0] = 0x52uy && b.[1] = 0x42uy && b.[2] = 0x43uy && b.[3] = 0x54uy then
        fcSlots.Add(i)
// Catalog volume allocates 2 blocks; first slot is written, second is next inactive.
let dataStart = 4
// Block 0..3 = superblocks + metadata tables; catalog is at 2 contiguous blocks >= 4.
let faultLo = int64 dataStart
let faultHi = int64 (dataStart + 1)
faultDisk.ArmRangeWriteFailure(faultLo, faultHi, 1)
let failRes = provisionVolume faultCat "fault/vol" 18 18
match failRes with
| CatalogResult.Err _ -> passed <- passed + 1
| CatalogResult.Ok _ ->
    failed <- failed + 1
    printfn "FAIL: provisionVolume should fail when catalog write fails"
faultDisk.ClearFaults()
check "catalog still empty after failed provision" ((listEntries faultCat).Length = 0)
// If rollback worked, ALL 18 blocks are still free and usable!
let recoveredOwner = expectCatOk "all 18 blocks reclaimed after rollback" (provisionVolume faultCat "ok/vol" 18 18)
check "ok/vol provisioned cleanly" (BlockLease.volumeId recoveredOwner >= 2L)

// ----------------------------------------------------------------------------
// 7. Integration: BlockPool -> BlockLease -> NtVfsBridge.diskFromBlockOps
//    + NtVfsBridge scoped session lifecycle
// ----------------------------------------------------------------------------
let ntOwnerRe = expectCatOk "reopen nt-disk/system" (openOwner catAfterReboot "nt-disk/system")
let ntSessWr = expectLeaseOk "nt-disk writable session" (delegateSession ntOwnerRe true)
let read4k blk dst off =
    match readBlock ntSessWr (int blk) dst off with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false
let write4k blk src off =
    match writeBlock ntSessWr (int blk) src off with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false
let flush4k () =
    match flush ntSessWr with
    | BlockLease.Ok () -> true
    | BlockLease.Err _ -> false

let capBlocks = expectLeaseOk "nt-disk capacity" (capacity ntSessWr)
let sectorDisk = NtVfsBridge.diskFromBlockOps (int64 capBlocks) read4k write4k flush4k
check "sectorDisk exposes 8 sectors per 4 KiB block" (sectorDisk.SectorCount = int64 capBlocks * 8L)

let sWrite = Array.init 512 (fun i -> byte ((i * 7 + 13) &&& 0xFF))
let sRead = Array.zeroCreate<byte> 512
// Write sector 7 (last sector of block 0) and sector 8 (first sector of block 1).
check "write sector 7" (sectorDisk.WriteSector 7L sWrite 0)
check "write sector 8" (sectorDisk.WriteSector 8L sWrite 0)
check "flush sectorDisk" (sectorDisk.Flush ())

// Reboot and verify sectors survived via BlockPool catalog lookup!
let catReboot2 = expectCatOk "remount for sector verify" (mountAndOpen disk.Backend)
let ntOwnerRe2 = expectCatOk "reopen nt-disk/system after sector write" (openOwner catReboot2 "nt-disk/system")
let ntSessRd2 = expectLeaseOk "nt-disk readonly session" (delegateSession ntOwnerRe2 false)
let sectorDisk2 =
    NtVfsBridge.diskFromBlockOps
        (int64 (expectLeaseOk "cap2" (capacity ntSessRd2)))
        (fun blk dst off -> match readBlock ntSessRd2 (int blk) dst off with BlockLease.Ok () -> true | _ -> false)
        (fun blk src off -> match writeBlock ntSessRd2 (int blk) src off with BlockLease.Ok () -> true | _ -> false)
        (fun () -> match flush ntSessRd2 with BlockLease.Ok () -> true | _ -> false)

check "read sector 7 after reboot" (sectorDisk2.ReadSector 7L sRead 0)
check "sector 7 bytes match" (bytesEqual sRead 0 sWrite 0 512)
check "read sector 8 after reboot" (sectorDisk2.ReadSector 8L sRead 0)
check "sector 8 bytes match" (bytesEqual sRead 0 sWrite 0 512)
check "read-only sectorDisk rejects write" (not (sectorDisk2.WriteSector 7L sWrite 0))

// NtVfsBridge scoped session lifecycle (mirrors NtServices.desktopAttachVfs / desktopCloseVfs)
let memFs = MemFs()
memFs.SeedDir [| "nt" |]
let scopeProvider = VfsScope.createProvider memFs.Store
let grant =
    match VfsScope.issueRootGrant scopeProvider 1L "nt" VfsScope.ReadWrite 65536L 64 with
    | VfsScope.Ok g -> g
    | VfsScope.Err e -> failwithf "issueRootGrant failed: %A" e
let vfsSess =
    match NtVfsBridge.createSession grant with
    | NtVfsBridge.NtOk s -> s
    | NtVfsBridge.NtErr e -> failwithf "createSession failed: %A" e
let fh =
    match NtVfsBridge.openFile vfsSess @"\??\config.bin" NtVfsBridge.OpenReadWrite with
    | NtVfsBridge.NtOk h -> h
    | NtVfsBridge.NtErr e -> failwithf "openFile failed: %A" e
check "1 open handle before closeSession" (NtVfsBridge.openHandleCount vfsSess = 1)
match NtVfsBridge.writeAt vfsSess fh 0L [| 1uy; 2uy; 3uy; 4uy |] with
| NtVfsBridge.NtOk 4 -> passed <- passed + 1
| other ->
    failed <- failed + 1
    printfn "FAIL: writeAt expected NtOk 4, got %A" other
NtVfsBridge.closeSession vfsSess
check "0 open handles after closeSession" (NtVfsBridge.openHandleCount vfsSess = 0)
match NtVfsBridge.readAt vfsSess fh 0L 4 with
| NtVfsBridge.NtErr NtVfsBridge.HandleClosed -> passed <- passed + 1
| other ->
    failed <- failed + 1
    printfn "FAIL: readAt after closeSession expected HandleClosed, got %A" other
match NtVfsBridge.stat vfsSess "config.bin" with
| NtVfsBridge.NtErr (NtVfsBridge.Scope VfsScope.Revoked) -> passed <- passed + 1
| other ->
    failed <- failed + 1
    printfn "FAIL: stat after closeSession expected Scope Revoked, got %A" other

printfn "BlockPool tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
