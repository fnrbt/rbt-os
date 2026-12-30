// Run: dotnet fsi --quiet --define:HOST_TEST --exec service.fsx ABSOLUTE_LIVE_FILE
//
// The real NT file service over a fresh CowFs volume in RAM, for abi_test.py. Standard
// input and output carry NtFileWire frames and nothing else. The only grant lasts while
// ABSOLUTE_LIVE_FILE exists. At the end of input the volume must become quiescent.
#load "../../../../lib/storage/BlockClient.fs" "../../../../lib/storage/block_tree.fs" "../../../../lib/storage/VfsScope.fs" "../../../../lib/storage/CowFs.fs"
#load "../../../../services/storage/block_lease.fs"
#load "../../../nt/NtFileNames.fs" "../../../nt/NtFileService.fs" "../../../nt/NtFileWire.fs"

open System
open System.IO

let liveFile =
    match fsi.CommandLineArgs with
    | [| _; path |] when Path.IsPathFullyQualified path -> path
    | _ -> failwith "usage: service.fsx ABSOLUTE_LIVE_FILE"

let device : BlockClient.Device =
    let ram = BlockLease.createRamBackend 1024
    let transfer (index: int64) (data: byte[]) (move: unit -> bool) : Result<unit, BlockClient.BlockError> =
        if data.Length <> BlockLease.BlockSize then Error BlockClient.InvalidArg
        elif index < 0L || index >= ram.TotalBlocks then Error BlockClient.OutOfBounds
        elif move () then Ok ()
        else Error BlockClient.IoError
    { Capacity = ram.TotalBlocks
      BlockSize = BlockLease.BlockSize
      Writable = true
      IsLive = fun () -> true
      Read = fun index data -> transfer index data (fun () -> ram.ReadBlock index data 0)
      Write = fun index data -> transfer index data (fun () -> ram.WriteBlock index data 0)
      Flush = fun () -> if ram.Flush () then Ok () else Error BlockClient.IoError }

let granted what (result: Result<'a, uint32>) : 'a =
    match result with
    | Ok value -> value
    | Error status -> failwithf "%s: status %08X" what status

let volume : NtFileService.Volume =
    let cow =
        match CowFs.format device with
        | VfsScope.Ok value -> value
        | VfsScope.Err e -> failwithf "format: %A" e
    NtFileService.mount cow (fun () -> uint64 (DateTime.UtcNow.ToFileTimeUtc ())) |> granted "mount"

/// FILE_READ_DATA, FILE_WRITE_DATA and SYNCHRONIZE.
let dataAccess = 0x00100003u

let client : NtFileService.Client =
    let root = Text.Encoding.Unicode.GetBytes "\\"
    NtFileService.grant volume 1UL 1UL (fun () -> File.Exists liveFile) root dataAccess |> granted "grant"

let input = Console.OpenStandardInput ()
let output = Console.OpenStandardOutput ()

let rec serve () : unit =
    let frame = Array.zeroCreate<byte> NtFileWire.FrameBytes
    let count = input.ReadAtLeast(Span<byte>(frame), frame.Length, false)
    if count <> 0 then
        if count <> frame.Length then failwithf "input ended after %d bytes of a frame" count
        if not (NtFileWire.transact client frame) then failwith "frame was not answered"
        output.Write(frame, 0, frame.Length)
        output.Flush ()
        serve ()

try serve ()
finally NtFileService.revoke client

if not (NtFileService.quiescent volume) then failwith "volume is not quiescent after revocation"
