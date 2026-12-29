// Create a NEW private package store (requires .NET 10 and Python 3).
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/package_disk.fsx packages.raw
// Attach with
//   -drive if=none,id=packages,file=packages.raw,format=raw -device nvme,drive=packages,serial=PKGBLOCKS
// The guest finds it by GPT type and name, and never formats it.
#load "../../os/rbo.fs"
#load "../../os/managed_link.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../user/packages/packages.fs"
#load "../../user/home/PackageStorage.fs"
#load "dedicated_image.fsx"

let private layout : Dedicated_image.Layout =
    { PartitionName = PackageStorage.PartitionName
      PartitionType = "package-blocks"
      PaddingMiB = PackageStorage.PaddingMiB
      Blocks = int64 PackageStorage.PackagePoolBlocks }

let private initialize store =
    match Packages.createStore store PackageStorage.MaxPackages with
    | Packages.Err e -> failwithf "package store creation failed: %A" e
    | Packages.Ok _ -> ()
    match PackageStorage.mountPackageStore store with
    | Packages.Err e -> failwithf "package store verification failed: %A" e
    | Packages.Ok _ -> ()

match fsi.CommandLineArgs with
| [| _; path |] ->
    try
        Dedicated_image.provision layout initialize path
        printfn "Package store image created: %s" path
    with :? System.IO.IOException as e ->
        eprintfn "Cannot create %s: %s" path e.Message
        exit 1
| _ ->
    eprintfn "Usage: dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/package_disk.fsx NEW_IMAGE"
    exit 2
