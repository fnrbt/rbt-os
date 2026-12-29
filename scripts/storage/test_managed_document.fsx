// dotnet fsi --define:HOST_TEST scripts/storage/test_managed_document.fsx
#load "../../lib/storage/BlockClient.fs"
#load "../../lib/storage/block_tree.fs"
#load "../../lib/database/database.fs"
#load "../../lib/storage/ManagedDocument.fs"

open ManagedDocument

let expect label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

let expectError label (actual: Result<string option, BlockTree.ErrorCode>) =
    match actual with
    | Error _ -> ()
    | Ok value -> failwithf "%s: expected an error, got %A" label value

let blank () = Array.init 64 (fun _ -> Array.zeroCreate<byte> 4096)

// Every call returns a fresh client, so each run is a reopen of the same blocks.
let device (disk: byte[][]) : BlockClient.Device =
    let transfer id action =
        if id < 0L || id >= int64 disk.Length then Error BlockClient.OutOfBounds
        else
            action disk.[int id]
            Ok ()
    { Capacity = int64 disk.Length
      BlockSize = 4096
      Writable = true
      IsLive = fun () -> true
      Read = fun id dst -> transfer id (fun block -> Array.blit block 0 dst 0 4096)
      Write = fun id src -> transfer id (fun block -> Array.blit src 0 block 0 4096)
      Flush = fun () -> Ok () }

let load disk = run (device disk) Load
let save disk text = run (device disk) (Save text)

let first, second = blank (), blank ()

// Absence, and that loading does not format the volume.
expect "blank load" (Ok None) (load first)
expect "load leaves the volume blank" true (first |> Array.forall (Array.forall ((=) 0uy)))

// An empty document is present.
expect "save empty" (Ok (Some "")) (save first "")
expect "reopen empty" (Ok (Some "")) (load first)

// Volumes are independent.
expect "second volume still absent" (Ok None) (load second)
expect "save second" (Ok (Some "second")) (save second "second")
expect "first unchanged" (Ok (Some "")) (load first)

// Replacement, non-ASCII text and overflow pages.
let long = String.replicate 1000 "line \u03bb \U00010348\n"
for text in [ "hello"; long; "a\000b"; "" ; "last" ] do
    expect "save" (Ok (Some text)) (save first text)
    expect "reopen" (Ok (Some text)) (load first)
expect "second unchanged" (Ok (Some "second")) (load second)

// Equal inputs give equal blocks, as replay requires.
let left, right = Array.map Array.copy first, Array.map Array.copy first
expect "left save" (Ok (Some long)) (save left long)
expect "right save" (Ok (Some long)) (save right long)
expect "deterministic blocks" true (left = right)

// A failed save is reported and leaves the last document readable.
let failing = Error BlockClient.IoError
expectError "failed write" (run { device first with Write = fun _ _ -> failing } (Save "lost"))
expect "after failed write" (Ok (Some "last")) (load first)
expectError "failed flush" (run { device first with Flush = fun () -> failing } (Save "lost"))
expect "after failed flush" (Ok (Some "last")) (load first)

// Errors are never reported as absence.
let ioError = Error (BlockTree.Storage BlockClient.IoError)
let revoked = Error (BlockTree.Storage BlockClient.Revoked)
expect "failed read" ioError (run { device first with Read = fun _ _ -> failing } Load)
expect "failed read of a blank volume" ioError (run { device (blank ()) with Read = fun _ _ -> failing } Load)
expect "revoked" revoked (run { device first with IsLive = fun () -> false } Load)
expect "read-only blank save" (Error BlockTree.ReadOnly) (run { device (blank ()) with Writable = false } (Save "x"))

for slot in 0 .. 1 do first.[slot].[0] <- first.[slot].[0] ^^^ 1uy
let damaged = Array.map Array.copy first
expect "corrupt load" (Error BlockTree.Corrupt) (load first)
expect "corrupt save" (Error BlockTree.Corrupt) (save first "overwrite")
expect "corrupt volume is not reformatted" true (damaged = first)

printfn "managed document: ok"
