// dotnet fsi --define:HOST_TEST scripts/storage/test_app_disk.fsx
#load "../../os/cap_rpc.fs"
#load "app_image.fsx"
#load "../../os/user_process.fs"
#load "../../os/shm.fs"
#load "../../os/chan.fs"
#load "../../services/storage/block_cap.fs"
#load "../../lib/storage/BlockClient.fs"
#load "../../lib/storage/block_tree.fs"
#load "../../services/storage/DatabaseAdapter.fs"
#load "../../lib/database/database.fs"
#load "../../user/apps/pkg_notes/ProfileDatabase.fs"

open System
open System.IO
open System.Security.Cryptography
open App_image

let catalog = function BlockPool.Ok x -> x | BlockPool.Err e -> failwithf "catalog: %A" e
let lease = function BlockLease.Ok x -> x | BlockLease.Err e -> failwithf "lease: %A" e
let require ok reason = if not ok then failwith reason
let name = "pkg-notes/default"
let payload = Array.init BlockLease.BlockSize (fun i -> byte (17 * i + 3))
let session owner = BlockLease.delegateSession owner true |> lease
let read grant block =
    let buf = Array.zeroCreate<byte> BlockLease.BlockSize
    BlockLease.readBlock grant block buf 0 |> lease
    buf

let counter session op =
    DatabaseAdapter.withSession session (fun device -> ProfileDatabase.run device op)

let readCounter session = counter session ProfileDatabase.Load
let writeCounter session n = counter session (ProfileDatabase.Set n) = Ok n

let openDisk (path: string) = File.Open(path, FileMode.Open, FileAccess.ReadWrite)

let withStore view path f =
    use disk = openDisk path
    AppStorage.mountAppStore (view disk) |> catalog |> f

// Images are large: read only the padding around the partition, and hash the rest.
let guards path =
    use disk = openDisk path
    let readAt offset =
        let buf = Array.zeroCreate<byte> (int partitionOffset)
        disk.Position <- offset
        disk.ReadExactly(buf, 0, buf.Length)
        buf
    readAt 0L, readAt (disk.Length - partitionOffset)

let hash path =
    use disk = openDisk path
    SHA256.HashData(disk :> Stream)

let requireRejected store reason =
    match AppStorage.mountAppStore store with
    | BlockPool.Err _ -> ()
    | BlockPool.Ok _ -> failwith reason

let largeBlocks = 4225

let requirePoolFull cat volume blocks =
    let before = BlockPool.listEntries cat
    match BlockPool.provisionVolume cat volume blocks blocks with
    | BlockPool.Err (BlockPool.Lease BlockLease.PoolFull) -> ()
    | _ -> failwith "oversized grant was not refused with PoolFull"
    match BlockPool.openOwner cat volume with
    | BlockPool.Err BlockPool.NotFound -> ()
    | _ -> failwith "refused grant left a catalog entry"
    require (BlockPool.listEntries cat = before) "refused grant changed the catalog"

let runWrongSizes () =
    let unused : BlockLease.BlockBackend =
        { TotalBlocks = 0L
          ReadBlock = fun _ _ _ -> failwith "read from a wrong-size backend"
          WriteBlock = fun _ _ _ -> failwith "write to a wrong-size backend"
          Flush = fun () -> failwith "flush of a wrong-size backend" }
    for size in [AppStorage.LegacyAppPoolBlocks; AppStorage.AppPoolBlocks] do
        for total in [size - 1; size + 1] do
            match AppStorage.mountAppStore { unused with TotalBlocks = int64 total } with
            | BlockPool.Err (BlockPool.Lease BlockLease.InvalidArg) -> ()
            | _ -> failwithf "accepted a backend of %d blocks" total

let runLarge path =
    provision path
    let high = largeBlocks - 1
    let volumes =
        [ "pkg-notes/large", payload
          "other/large", Array.map (fun b -> b ^^^ 0xFFuy) payload ]
    withStore backend path (fun cat ->
        for volume, data in volumes do
            let grant = BlockPool.provisionVolume cat volume largeBlocks largeBlocks |> catalog |> session
            BlockLease.writeBlock grant high data 0 |> lease
            BlockLease.flush grant |> lease)
    let verify cat =
        require ((BlockPool.listEntries cat).Length = volumes.Length) "wrong number of large volumes"
        for volume, data in volumes do
            let grant = BlockPool.openOwner cat volume |> catalog |> session
            require (lease (BlockLease.capacity grant) = largeBlocks && read grant high = data)
                "large volume lost its size or data"
    withStore backend path (fun cat ->
        verify cat
        requirePoolFull cat "too/large" AppStorage.AppPoolBlocks
        verify cat)
    withStore backend path verify

let runLegacy path =
    provisionLegacy path
    let firstId =
        withStore legacyBackend path (fun cat ->
            let owner = AppStorage.openAppVolume cat name |> catalog
            let grant = session owner
            require (lease (BlockLease.capacity grant) = AppStorage.AppVolumeBlocks) "legacy profile size"
            require (writeCounter grant 29) "legacy DB write failed"
            BlockLease.volumeId owner)
    let verify cat =
        let owner = AppStorage.openAppVolume cat name |> catalog
        require (BlockLease.volumeId owner = firstId && readCounter (session owner) = Ok 29) "legacy profile lost"
    withStore legacyBackend path (fun cat ->
        verify cat
        requirePoolFull cat "other/large" largeBlocks
        verify cat)
    withStore legacyBackend path verify
    use disk = openDisk path
    requireRejected { legacyBackend disk with TotalBlocks = int64 AppStorage.AppPoolBlocks } "resized a legacy pool"

let run path =
    let temporary () =
        let ram = BlockLease.createRamBackend 128
        let cat = BlockPool.formatAndOpen ram AppStorage.AppPoolVolumes |> catalog
        let original = BlockPool.provisionVolume cat name 4 16 |> catalog
        let reopened = AppStorage.openAppVolume cat name |> catalog
        require (BlockLease.volumeId original = BlockLease.volumeId reopened &&
                 lease (BlockLease.capacity (session reopened)) = 4) "existing app volume replaced or resized"
        session reopened
    let ephemeral = temporary ()
    BlockLease.writeBlock ephemeral 0 payload 0 |> lease
    require (read (temporary ()) 0 = Array.zeroCreate 4096) "temporary state survived restart"
    provision path
    let before = guards path
    let image = fst before
    require (Guid(image.[1024..1039]) = Guid("31425041-4252-4B54-8169-532B48613337")) "wrong GPT type"
    require (Text.Encoding.Unicode.GetString(image, 1080, 26) = "FSCAPP-BLOCKS") "wrong GPT name"
    require (BitConverter.ToInt64(image, 1056) * 512L = partitionOffset &&
             (BitConverter.ToInt64(image, 1064) + 1L) * 512L = partitionOffset + partitionBytes) "GPT extent"
    let firstId =
        use disk = openDisk path
        let cat = AppStorage.mountAppStore (backend disk) |> catalog
        let owner = AppStorage.openAppVolume cat name |> catalog
        let grant = session owner
        require (lease (BlockLease.capacity grant) >= 64) "profile too small"
        require (writeCounter grant 73) "initial DB write failed"
        BlockLease.volumeId owner
    try
        provision path
        failwith "existing destination replaced"
    with :? IOException -> ()
    do
        use disk = openDisk path
        for total in [AppStorage.AppPoolBlocks - 1; AppStorage.LegacyAppPoolBlocks] do
            requireRejected { backend disk with TotalBlocks = int64 total } "accepted truncated partition"
        let store = backend disk
        let cat = AppStorage.mountAppStore store |> catalog
        let owner = AppStorage.openAppVolume cat name |> catalog
        let grant = session owner
        require (firstId = BlockLease.volumeId owner && readCounter grant = Ok 73) "lost profile after reopen"
        let other = AppStorage.openAppVolume cat "other/default" |> catalog |> session
        require (readCounter other = Ok 0 && read other 63 = Array.zeroCreate 4096) "data leaked to other profile"
        BlockLease.writeBlock other 0 payload 0 |> lease
        require (not (writeCounter other 81) && read other 0 = payload) "unknown volume reformatted"
        BlockPool.uninstallVolume cat name |> catalog
        require (BlockLease.capacity grant = BlockLease.Err BlockLease.Revoked) "reset did not revoke session"
        let next = AppStorage.openAppVolume cat name |> catalog
        let replacement = session next
        require (firstId <> BlockLease.volumeId next && readCounter replacement = Ok 0) "stale profile after reset"
        require (not (writeCounter grant 42) && writeCounter replacement 17 &&
                 readCounter replacement = Ok 17) "reset failed to isolate stale grant"
        // Simulate an interrupted provision: volume exists but catalog commit is missing.
        let pool = BlockLease.mount store |> lease
        BlockLease.createVolume pool 1 1 |> lease |> ignore
        match AppStorage.mountAppStore store with
        | BlockPool.Err BlockPool.CorruptCatalog -> ()
        | _ -> failwith "accepted unaccounted volume"
    require (guards path = before) "write outside GPT partition"
    // Unknown or damaged metadata must not trigger format or repair writes.
    do
        use disk = openDisk path
        disk.Position <- partitionOffset
        disk.Write(Array.create 8192 0xA5uy, 0, 8192)
    let damaged = hash path
    do
        use disk = openDisk path
        match AppStorage.mountAppStore (backend disk) with
        | BlockPool.Err (BlockPool.Lease BlockLease.CorruptMetadata) -> ()
        | _ -> failwith "accepted damaged pool"
    require (hash path = damaged) "mount modified damaged pool"

let tmp = Directory.CreateTempSubdirectory("rbt-app-test-")
try
    let file name = Path.Combine(tmp.FullName, name)
    run (file "apps.raw")
    runWrongSizes ()
    runLarge (file "large.raw")
    runLegacy (file "legacy.raw")
    printfn "App store: provisioning, reopen, isolation, reset, GPT bounds, damaged media, large grants and legacy pool passed"
finally tmp.Delete(true)
