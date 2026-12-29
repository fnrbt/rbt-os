// Block geometry/encryption adapters, alone and stacked beneath BlockTree.
// Run: dotnet fsi -d:HOST_TEST scripts/test_block_geom.fsx
#load "../os/cap_rpc.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../os/user_process.fs"
#load "../os/shm.fs"
#load "../os/chan.fs"
#load "../services/storage/block_cap.fs"
#load "../lib/storage/BlockClient.fs"
#load "../lib/storage/BlockGeom.fs"
#load "../lib/storage/BlockXts.fs"
#load "../lib/storage/BlockCrypt.fs"
#load "../lib/storage/block_tree.fs"
#load "../services/storage/DatabaseAdapter.fs"

open System
open System.Text
open System.Security.Cryptography
open BlockClient

let size = 4096
let maxBlocks = Int64.MaxValue

let check name cond = if not cond then failwithf "FAIL: %s" name

let ok name (r: Result<'a, 'e>) : 'a =
    match r with
    | Ok v -> v
    | Error e -> failwithf "FAIL: %s: unexpected %A" name e

let fails name (want: BlockError) (r: Result<'a, BlockError>) =
    match r with
    | Error e when e = want -> ()
    | Error e -> failwithf "FAIL: %s: wanted %A, got %A" name want e
    | Ok _ -> failwithf "FAIL: %s: wanted %A, got Ok" name want

// Construction errors: the refusal is the contract, not its exact code.
let rejects name (r: Result<'a, BlockError>) =
    match r with
    | Error _ -> ()
    | Ok _ -> failwithf "FAIL: %s: accepted" name

let page (seed: int) = Array.init size (fun i -> byte (seed * 37 + i * 11 + (i >>> 8)))
let blockOf (raw: byte[]) i = Array.sub raw (i * size) size

let read name (d: Device) index =
    let b = Array.zeroCreate<byte> size
    ok name (d.Read index b)
    b

/// Private bytes behind a real grant.
let grant (raw: byte[]) : BlockCap.BlockCap * Device =
    match BlockCap.ofMemory raw size BlockCap.fullRights with
    | BlockCap.Ok cap -> cap, ok "grant" (DatabaseAdapter.withCap (fun device -> Ok device) cap)
    | BlockCap.Err e -> failwithf "FAIL: ofMemory: %A" e

/// Fresh memory whose block i holds page (seed + i).
let memory seed blocks =
    let raw = Array.concat [ for i in 0 .. blocks - 1 -> page (seed + i) ]
    let cap, device = grant raw
    raw, cap, device

/// A device of any declared capacity which only records what reaches it.
let phantom (trace: ResizeArray<string * int64>) name capacity : Device =
    let note index (_: byte[]) : Result<unit, BlockError> =
        trace.Add((name, index))
        Ok ()
    { Capacity = capacity; BlockSize = size; Writable = true
      IsLive = (fun () -> true); Read = note; Write = note; Flush = (fun () -> Ok ()) }

let newKey () = RandomNumberGenerator.GetBytes(64)

let testConstruction () =
    let trace = ResizeArray<string * int64>()
    let good = phantom trace "good" 8L
    let bad =
        [ "zero capacity", { good with Capacity = 0L }
          "negative capacity", { good with Capacity = -1L }
          "zero block size", { good with BlockSize = 0 }
          "negative block size", { good with BlockSize = -size } ]
    for name, d in bad do
        rejects ("slice " + name) (BlockGeom.slice d 0L 1L)
        rejects ("readOnly " + name) (BlockGeom.readOnly d)
        rejects ("concat " + name) (BlockGeom.concat [| d |])
        rejects ("concat good + " + name) (BlockGeom.concat [| good; d |])
        rejects ("crypt " + name) (BlockCrypt.create d (newKey ()))
    for start, count in
        [ 0L, 0L; 0L, -1L; -1L, 1L; 8L, 1L; 7L, 2L; 0L, 9L
          1L, maxBlocks; maxBlocks, 1L; maxBlocks, maxBlocks; Int64.MinValue, 1L; 0L, Int64.MinValue ] do
        rejects (sprintf "slice %d+%d" start count) (BlockGeom.slice good start count)
    rejects "concat empty" (BlockGeom.concat [||])
    rejects "concat size mismatch" (BlockGeom.concat [| good; { good with BlockSize = 512 } |])
    rejects "concat overflow" (BlockGeom.concat [| phantom trace "a" maxBlocks; phantom trace "b" 1L |])

    // The largest representable geometry is legal and routes exactly.
    let whole = ok "concat max" (BlockGeom.concat [| phantom trace "a" (maxBlocks - 1L); phantom trace "b" 1L |])
    check "max capacity" (whole.Capacity = maxBlocks && whole.BlockSize = size && whole.Writable)
    let last = ok "slice max" (BlockGeom.slice whole (maxBlocks - 1L) 1L)
    check "last capacity" (last.Capacity = 1L)
    read "read a's last" whole (maxBlocks - 2L) |> ignore
    read "read b via whole" whole (maxBlocks - 1L) |> ignore
    read "read b via slice" last 0L |> ignore
    check "max routing" (List.ofSeq trace = [ "a", maxBlocks - 2L; "b", 0L; "b", 0L ])
    trace.Clear ()
    let b = Array.zeroCreate<byte> size
    fails "whole past max" OutOfBounds (whole.Read maxBlocks b)
    for index in [ -1L; 1L; maxBlocks ] do fails (sprintf "last %d" index) OutOfBounds (last.Read index b)
    check "bad indices never reach a parent" (trace.Count = 0)

let testBoundsAndBuffers () =
    let rawA, _, a = memory 1 4
    let rawB, _, b = memory 10 4
    let before = Array.append rawA rawB
    let joined = ok "join" (BlockGeom.concat [| a; b |])
    let crypt, close = ok "crypt" (BlockCrypt.create joined (newKey ()))
    let buffer = Array.zeroCreate<byte> size
    for name, d in
        [ "slice", ok "slice" (BlockGeom.slice a 1L 2L); "concat", joined
          "readOnly", ok "ro" (BlockGeom.readOnly a); "crypt", crypt ] do
        for index in [ -1L; d.Capacity; maxBlocks; Int64.MinValue ] do
            fails (sprintf "%s read %d" name index) OutOfBounds (d.Read index buffer)
            if d.Writable then fails (sprintf "%s write %d" name index) OutOfBounds (d.Write index buffer)
        let sized = [ for n in [ 0; size - 1; size + 1; 2 * size ] -> sprintf "%d-byte" n, Array.zeroCreate<byte> n ]
        for kind, wrong in ("null", null) :: sized do
            fails (sprintf "%s read into %s buffer" name kind) InvalidArg (d.Read 0L wrong)
            if d.Writable then fails (sprintf "%s write of %s buffer" name kind) InvalidArg (d.Write 0L wrong)
    check "refused I/O changed nothing" (Array.append rawA rawB = before)
    close ()

let testRouting () =
    let rawA, _, a = memory 1 4
    let rawB, _, b = memory 10 4
    let _, _, other = memory 50 4
    let parts = [| ok "sa" (BlockGeom.slice a 1L 2L); ok "sb" (BlockGeom.slice b 1L 2L) |]
    let joined = ok "join" (BlockGeom.concat parts)
    parts.[0] <- other
    parts.[1] <- other
    // joined = a1 a2 b1 b2; window = a2 b1, straddling the boundary.
    let window = ok "window" (BlockGeom.slice joined 1L 2L)
    check "capacities" (joined.Capacity = 4L && window.Capacity = 2L)
    check "joined reads" ([ for i in 0L .. 3L -> read "joined" joined i ] = [ page 2; page 3; page 11; page 12 ])
    check "window reads" (read "w0" window 0L = page 3 && read "w1" window 1L = page 11)
    ok "write a2" (window.Write 0L (page 100))
    ok "write b1" (window.Write 1L (page 101))
    ok "flush window" (window.Flush ())
    check "a: only block 2 changed" (rawA = Array.concat [ page 1; page 2; page 100; page 4 ])
    check "b: only block 1 changed" (rawB = Array.concat [ page 10; page 101; page 12; page 13 ])
    check "read back" (read "w0'" window 0L = page 100 && read "j2'" joined 2L = page 101)

let testRights () =
    let rawA, _, a = memory 1 2
    let rawB, _, b = memory 10 2
    let before = Array.append rawA rawB
    let ro = ok "ro" (BlockGeom.readOnly a)
    let denied name (d: Device) =
        check (name + " not writable") (not d.Writable)
        for i in 0L .. d.Capacity - 1L do fails (name + " write") Denied (d.Write i (page 99))
        fails (name + " flush") Denied (d.Flush ())
        check (name + " reads") (d.IsLive () && (read name d 0L).Length = size)
    denied "readOnly" ro
    denied "slice of readOnly" (ok "ro slice" (BlockGeom.slice ro 0L 2L))
    denied "concat ro+rw" (ok "ro+rw" (BlockGeom.concat [| ro; b |]))
    denied "concat rw+ro" (ok "rw+ro" (BlockGeom.concat [| b; ro |]))
    let crypt, close = ok "ro crypt" (BlockCrypt.create ro (newKey ()))
    denied "crypt of readOnly" crypt
    close ()
    check "denied writes changed nothing" (Array.append rawA rawB = before)
    check "source stays writable" (a.Writable && a.Write 0L (page 1) = Ok ())

let testFailuresAndFlush () =
    let _, _, a = memory 1 2
    let _, _, b = memory 10 2
    let _, _, c = memory 20 2
    let broken =
        { b with
            Read = (fun _ _ -> Error IoError)
            Write = (fun _ _ -> Error IoError)
            Flush = (fun () -> Error IoError) }
    let joined = ok "join broken" (BlockGeom.concat [| a; broken |])
    let crypt, close = ok "crypt broken" (BlockCrypt.create broken (newKey ()))
    for name, d, index in
        [ "slice", ok "slice broken" (BlockGeom.slice broken 0L 1L), 0L; "concat", joined, 2L; "crypt", crypt, 0L ] do
        fails (name + " read error") IoError (d.Read index (page 0))
        fails (name + " write error") IoError (d.Write index (page 0))
        fails (name + " flush error") IoError (d.Flush ())
    fails "readOnly read error" IoError ((ok "ro broken" (BlockGeom.readOnly broken)).Read 0L (page 0))
    check "healthy component still reads" (read "a" joined 0L = page 1)
    close ()

    let trace = ResizeArray<string>()
    let traced name (d: Device) =
        let flush () =
            trace.Add name
            d.Flush ()
        { d with Flush = flush }
    let flushes parts =
        trace.Clear ()
        let result = (ok "join traced" (BlockGeom.concat parts)).Flush ()
        result, List.ofSeq trace
    check "flush in order" (flushes [| traced "a" a; traced "b" b; traced "c" c |] = (Ok (), [ "a"; "b"; "c" ]))
    check "flush stops at first error"
        (flushes [| traced "a" a; traced "b" broken; traced "c" c |] = (Error IoError, [ "a"; "b" ]))

let testRevocation () =
    let rawA, _, a = memory 1 2
    let _, capB, b = memory 10 2
    let joined = ok "join" (BlockGeom.concat [| a; b |])
    let onlyA = ok "slice over a" (BlockGeom.slice joined 0L 2L)
    let ro = ok "ro" (BlockGeom.readOnly onlyA)
    check "live before" (joined.IsLive () && onlyA.IsLive () && ro.IsLive ())
    let before = Array.copy rawA
    BlockCap.revoke capB
    // Every index below selects a, whose own grant is still good.
    for name, d in [ "concat", joined; "slice", onlyA; "readOnly", ro ] do
        check (name + " dead") (not (d.IsLive ()))
        fails (name + " read revoked") Revoked (d.Read 0L (page 0))
    for name, d in [ "concat", joined; "slice", onlyA ] do
        fails (name + " write revoked") Revoked (d.Write 0L (page 99))
        fails (name + " flush revoked") Revoked (d.Flush ())
    fails "slice over revoked" Revoked (BlockGeom.slice b 0L 1L)
    fails "readOnly over revoked" Revoked (BlockGeom.readOnly b)
    fails "concat over revoked" Revoked (BlockGeom.concat [| a; b |])
    fails "crypt over revoked" Revoked (BlockCrypt.create b (newKey ()))
    check "a untouched and live" (rawA = before && a.IsLive () && read "a" a 0L = page 1)

let testCrypt () =
    let raw, _, d = memory 1 4
    for length in [ 0; 32; 63; 65 ] do
        rejects (sprintf "%d-byte key" length) (BlockCrypt.create d (Array.init length byte))
    rejects "equal key halves" (BlockCrypt.create d (Array.init 64 (fun i -> byte (i % 32))))
    let crypt, close = ok "crypt" (BlockCrypt.create d (newKey ()))
    let plain = page 7
    ok "write 0" (crypt.Write 0L plain)
    ok "write 1" (crypt.Write 1L plain)
    check "caller's buffer intact" (plain = page 7)
    check "round trip" (read "c0" crypt 0L = plain && read "c1" crypt 1L = plain)
    check "ciphertext differs per block"
        (blockOf raw 0 <> plain && blockOf raw 1 <> plain && blockOf raw 0 <> blockOf raw 1)
    close ()
    check "closed crypt dead, parent live" (not (crypt.IsLive ()) && d.IsLive ())
    rejects "closed read" (crypt.Read 0L (page 0))
    rejects "closed write" (crypt.Write 0L plain)

// Each 40-block backing delegates blocks 4..35. The encrypted 64-block disk
// is narrowed to blocks 2..61: a's 6..35 followed by b's 4..33.
let testNestedDatabase () =
    let childBlocks = 60L
    let inA i = i >= 6 && i <= 35
    let inB i = i >= 4 && i <= 33
    let backing seed inside = Array.concat [ for i in 0 .. 39 -> if inside i then Array.zeroCreate size else page (seed + i) ]
    let rawA = backing 1 inA
    let rawB = backing 101 inB
    let key = newKey ()
    let build () =
        let capA, a = grant rawA
        let capB, b = grant rawB
        let joined =
            ok "join" (BlockGeom.concat [| ok "slice a" (BlockGeom.slice a 4L 32L); ok "slice b" (BlockGeom.slice b 4L 32L) |])
        let disk, close = ok "encrypt" (BlockCrypt.create joined key)
        let child = ok "narrow" (BlockGeom.slice disk 2L childBlocks)
        {| CapA = capA; CapB = capB; B = b; Joined = joined; Disk = disk; Child = child; Close = close |}

    let marker = "TOP-SECRET-PLAINTEXT-"
    let name = Encoding.ASCII.GetBytes "TOP-SECRET-KEYNAME"
    // About 42 overflow pages, so the chain must cross child block 30.
    let value = Encoding.ASCII.GetBytes(String.init 5600 (fun i -> sprintf "%s%08d;" marker i))
    let leaks (text: string) (raw: byte[]) = Encoding.Latin1.GetString(raw).Contains(text, StringComparison.Ordinal)
    check "leak detector works" (leaks marker value && leaks "TOP-SECRET-KEYNAME" name)

    let first = build ()
    let sibling = ok "sibling" (BlockGeom.slice first.Disk 62L 1L)
    let siblingData = Array.sub value 0 size
    ok "write sibling" (sibling.Write 0L siblingData)
    let beforeA, beforeB = Array.copy rawA, Array.copy rawB

    // Raw zeros decrypt to garbage, so the volume is not blank until zeros
    // are written through the encrypted view.
    match BlockTree.format first.Child with
    | Error BlockTree.Conflict -> ()
    | Error e -> failwithf "FAIL: format over raw zeros: %A" e
    | Ok _ -> failwith "FAIL: raw zeros formatted as blank"
    for slot in 0L .. 1L do ok "blank slot" (first.Child.Write slot (Array.zeroCreate size))
    let db = ok "format" (BlockTree.format first.Child)
    let writer = ok "beginWrite" (BlockTree.beginWrite db)
    ok "put" (BlockTree.put writer name value)
    ok "commit" (BlockTree.commit writer)

    let changed (before: byte[]) (raw: byte[]) = [ for i in 0 .. 39 do if blockOf before i <> blockOf raw i then i ]
    let changedA, changedB = changed beforeA rawA, changed beforeB rawB
    check "both backings changed" (not changedA.IsEmpty && not changedB.IsEmpty)
    check "guards and siblings unchanged" (List.forall inA changedA && List.forall inB changedB)
    check "sibling still decrypts" (read "sibling" sibling 0L = siblingData)
    for raw in [ rawA; rawB ] do
        check "no plaintext on disk" (not (leaks marker raw) && not (leaks "TOP-SECRET-KEYNAME" raw))

    first.Close ()
    check "crypto close kills child, not parent" (not (first.Child.IsLive ()) && first.Joined.IsLive ())
    BlockCap.close first.CapA
    BlockCap.close first.CapB
    check "grants closed" (not (first.Joined.IsLive ()))

    // Only the private bytes and the key survive.
    let storedA, storedB = Array.copy rawA, Array.copy rawB
    let second = build ()
    Array.Clear key
    let ro = ok "ro child" (BlockGeom.readOnly second.Child)
    let db = ok "reopen" (BlockTree.openVolume ro)
    let reader = ok "beginRead" (BlockTree.beginRead db)
    check "value survives" (ok "get" (BlockTree.get reader name) = Some value)
    BlockTree.finish reader
    match BlockTree.beginWrite db with
    | Error BlockTree.ReadOnly -> ()
    | Error e -> failwithf "FAIL: read-only beginWrite: %A" e
    | Ok _ -> failwith "FAIL: read-only beginWrite accepted"
    check "read-only mount wrote nothing" (rawA = storedA && rawB = storedB)

    BlockCap.revoke second.CapA
    // Each index selects b, so only a's revocation can explain the refusal.
    for name, d, index in
        [ "joined", second.Joined, 40L; "disk", second.Disk, 40L; "child", second.Child, 38L; "ro", ro, 38L ] do
        check (name + " dead") (not (d.IsLive ()))
        fails (name + " read") Revoked (d.Read index (page 0))
    match BlockTree.beginRead db with
    | Error (BlockTree.Storage Revoked) -> ()
    | Error e -> failwithf "FAIL: beginRead after revoke: %A" e
    | Ok _ -> failwith "FAIL: beginRead after revoke accepted"
    check "b's grant still live" (second.B.IsLive () && read "b" second.B 4L = blockOf rawB 4)
    second.Close ()
    BlockCap.close second.CapA
    BlockCap.close second.CapB

for name, test in
    [ "construction", testConstruction
      "bounds and buffers", testBoundsAndBuffers
      "routing", testRouting
      "rights", testRights
      "failures and flush", testFailuresAndFlush
      "revocation", testRevocation
      "crypt", testCrypt
      "nested database", testNestedDatabase ] do
    test ()
    printfn "ok: %s" name
printfn "RESULT: all block geometry tests passed"
