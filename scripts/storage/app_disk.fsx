// Create a NEW private application store (requires .NET 10 and Python 3).
// dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx apps.raw
// Attach with -fw_cfg name=opt/fsc/app-blocks,string=1
//   -drive if=none,id=apps,file=apps.raw,format=raw -device nvme,drive=apps,serial=APPBLOCKS
// Omit the flag for temporary profiles. Never pass a system disk.
// The pool is 256 MiB, or 16 MiB with --legacy-app-pool before the image path.
#load "app_image.fsx"

let private create provision path =
    try
        provision path
        printfn "Application block image created: %s" path
    with :? System.IO.IOException as e ->
        eprintfn "Cannot create %s: %s" path e.Message
        exit 1

match fsi.CommandLineArgs with
| [| _; "--legacy-app-pool"; path |] -> create App_image.provisionLegacy path
| [| _; path |] when not (path.StartsWith "--") -> create App_image.provision path
| _ ->
    eprintfn "Usage: dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx [--legacy-app-pool] NEW_IMAGE"
    exit 2
