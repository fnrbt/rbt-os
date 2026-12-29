#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../user/home/AppStorage.fs"
#load "dedicated_image.fsx"

open System.IO

let private layoutOf blocks : Dedicated_image.Layout =
    { PartitionName = AppStorage.PartitionName
      PartitionType = "app-blocks"
      PaddingMiB = AppStorage.PaddingMiB
      Blocks = int64 blocks }

let private layout = layoutOf AppStorage.AppPoolBlocks
let private legacyLayout = layoutOf AppStorage.LegacyAppPoolBlocks

let partitionOffset = Dedicated_image.partitionOffset layout
let partitionBytes = Dedicated_image.partitionBytes layout

let backend (disk: FileStream) : BlockLease.BlockBackend = Dedicated_image.backend layout disk
let legacyBackend (disk: FileStream) : BlockLease.BlockBackend = Dedicated_image.backend legacyLayout disk

let private initialize store =
    match BlockPool.formatAndOpen store AppStorage.AppPoolVolumes with
    | BlockPool.Err e -> failwithf "pool creation failed: %A" e
    | BlockPool.Ok _ -> ()
    match AppStorage.mountAppStore store with
    | BlockPool.Err e -> failwithf "pool verification failed: %A" e
    | BlockPool.Ok _ -> ()

let provision (path: string) = Dedicated_image.provision layout initialize path

/// Create an image with the old 16 MiB pool.
let provisionLegacy (path: string) = Dedicated_image.provision legacyLayout initialize path
