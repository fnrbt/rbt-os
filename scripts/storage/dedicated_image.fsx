// Host side of BlockDevices.openDedicated: one private GPT partition with equal
// padding on both sides, exposed as a partition-relative block backend.

open System
open System.Diagnostics
open System.IO

type Layout =
    { PartitionName: string
      // Partition type key in gptmake.py.
      PartitionType: string
      PaddingMiB: int64
      Blocks: int64 }

let partitionOffset layout = layout.PaddingMiB <<< 20
let partitionBytes layout = layout.Blocks * int64 BlockLease.BlockSize

// Same partition-relative view used by Desktop Home, never the GPT sectors.
let backend layout (disk: FileStream) : BlockLease.BlockBackend =
    let offset = partitionOffset layout
    let valid block = block >= 0L && block < layout.Blocks
    let pos block = offset + block * int64 BlockLease.BlockSize
    if disk.Length <> partitionBytes layout + 2L * offset then failwith "wrong image size"
    { TotalBlocks = layout.Blocks
      ReadBlock = fun block dst off ->
          if not (valid block) then false
          else
              disk.Position <- pos block
              disk.ReadExactly(dst, off, BlockLease.BlockSize)
              true
      WriteBlock = fun block src off ->
          if not (valid block) then false
          else
              disk.Position <- pos block
              disk.Write(src, off, BlockLease.BlockSize)
              true
      Flush = fun () -> disk.Flush(true); true }

/// Create a new image. `initialize` formats and verifies the partition and
/// throws on failure, in which case nothing is published at `path`.
let provision layout (initialize: BlockLease.BlockBackend -> unit) (path: string) =
    // gptmake may truncate its path. Give it only a fresh name in a private
    // directory and publish the finished image without replacing any target.
    if File.Exists path || Directory.Exists path then raise (IOException "destination already exists")
    let temp = Directory.CreateTempSubdirectory("rbt-image-")
    try
        let image = Path.Combine(temp.FullName, "disk.raw")
        let mib = partitionBytes layout >>> 20
        let command = ProcessStartInfo("python3", UseShellExecute = false)
        let padding = layout.PaddingMiB
        let partition = $"{layout.PartitionName}:{layout.PartitionType}:{padding}:{mib}"
        for arg in [Path.Combine(__SOURCE_DIRECTORY__, "gptmake.py"); image; string (mib + 2L * padding); "512"; partition] do
            command.ArgumentList.Add arg
        use child = Process.Start command
        child.WaitForExit()
        if child.ExitCode <> 0 then failwith "GPT creation failed"
        if not (OperatingSystem.IsWindows()) then File.SetUnixFileMode(image, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        do
            use disk = File.Open(image, FileMode.Open, FileAccess.ReadWrite)
            initialize (backend layout disk)
        File.Move(image, path, false)
    finally
        temp.Delete(true)
