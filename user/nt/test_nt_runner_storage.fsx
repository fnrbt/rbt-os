// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_runner_storage.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/SparseRam.fs"

open System
open BlockClient

let sectorBytes = 512
let maxSector = Int64.MaxValue

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let ok name (result: Result<unit, BlockError>) = equal name (Ok ()) result

let create name (sectors: int64) (budgetPages: int) : Device * (unit -> unit) =
    match SparseRam.create sectors budgetPages with
    | Some store -> store
    | None -> failwithf "%s: create %d sectors, %d pages returned None" name sectors budgetPages

/// Distinct, nonzero contents for each seed.
let pattern (seed: int) =
    Array.init sectorBytes (fun i -> byte (1 + (seed * 37 + i) % 251))

let zero () : byte[] = Array.zeroCreate sectorBytes

let write name (device: Device) sector data = ok name (device.Write sector data)

let expect name (device: Device) sector (expected: byte[]) =
    // Start dirty, so a read that leaves the buffer alone cannot pass as zeros.
    let actual = Array.create sectorBytes 0xFFuy
    ok (name + " read") (device.Read sector actual)
    if actual <> expected then
        let i = Seq.findIndex id (Seq.map2 (<>) actual expected)
        failwithf "%s: sector %d byte %d: expected %d, got %d" name sector i expected.[i] actual.[i]

let run name test =
    test ()
    printfn "%s PASS" name

run "geometry and round trip" (fun () ->
    let device, _ = create "round trip" 64L 8
    equal "capacity" 64L device.Capacity
    equal "block size" sectorBytes device.BlockSize
    equal "writable" true device.Writable
    equal "live" true (device.IsLive ())
    for sector in [ 0; 1; 7; 8; 63 ] do
        write "round trip write" device (int64 sector) (pattern sector)
    ok "flush" (device.Flush ())
    for sector in [ 0; 1; 7; 8; 63 ] do
        expect "round trip" device (int64 sector) (pattern sector))

run "untouched sectors" (fun () ->
    let device, _ = create "untouched" 64L 8
    expect "fresh store" device 0L (zero ())
    write "untouched write" device 9L (pattern 1)
    expect "same page, before" device 8L (zero ())
    expect "same page, after" device 10L (zero ())
    expect "other page" device 40L (zero ()))

run "store isolation" (fun () ->
    let a, _ = create "store a" 64L 8
    let b, _ = create "store b" 64L 8
    write "a write" a 3L (pattern 1)
    expect "b unaffected by a" b 3L (zero ())
    write "b write" b 3L (pattern 2)
    expect "a keeps its bytes" a 3L (pattern 1)
    expect "b has its bytes" b 3L (pattern 2))

run "buffer independence" (fun () ->
    let device, _ = create "buffers" 64L 8
    let source = pattern 1
    write "staged write" device 5L source
    Array.fill source 0 source.Length 0xAAuy
    expect "write buffer mutated" device 5L (pattern 1)
    let target = zero ()
    ok "staged read" (device.Read 5L target)
    Array.fill target 0 target.Length 0xBBuy
    expect "read buffer mutated" device 5L (pattern 1)
    let hole = zero ()
    ok "hole read" (device.Read 20L hole)
    Array.fill hole 0 hole.Length 0xCCuy
    expect "hole buffer mutated" device 20L (zero ())
    expect "other hole" device 30L (zero ()))

run "bounds" (fun () ->
    let device, _ = create "bounds" 64L 8
    write "bounds seed first" device 0L (pattern 1)
    write "bounds seed last" device 63L (pattern 2)
    for sector in [ -1L; Int64.MinValue; 64L; 65L; maxSector - 1L; maxSector ] do
        equal (sprintf "read %d" sector) (Error OutOfBounds) (device.Read sector (zero ()))
        equal (sprintf "write %d" sector) (Error OutOfBounds) (device.Write sector (pattern 3))
    expect "first after rejected writes" device 0L (pattern 1)
    expect "last after rejected writes" device 63L (pattern 2))

run "transfer size" (fun () ->
    let device, _ = create "size" 64L 8
    write "size seed" device 2L (pattern 1)
    for size in [ 0; 1; 511; 513; 1024; 4096 ] do
        equal (sprintf "read %d bytes" size) (Error InvalidArg) (device.Read 2L (Array.zeroCreate size))
        equal (sprintf "write %d bytes" size) (Error InvalidArg) (device.Write 2L (Array.create size 9uy))
    expect "after rejected sizes" device 2L (pattern 1)
    expect "next sector after rejected sizes" device 3L (zero ()))

run "page budget" (fun () ->
    let device, _ = create "budget" 64L 1
    // One page holds sectors 0 to 7.
    for sector in 0 .. 7 do
        write "within budget" device (int64 sector) (pattern sector)
    // The contract does not name the exhaustion error, so accept any.
    match device.Write 8L (pattern 8) with
    | Error _ -> ()
    | Ok () -> failwith "budget: write to sector 8 needed a second page but succeeded"
    expect "rejected sector stays zero" device 8L (zero ())
    write "overwrite at full budget" device 7L (pattern 20)
    expect "overwritten sector" device 7L (pattern 20)
    for sector in 0 .. 6 do
        expect "page intact at full budget" device (int64 sector) (pattern sector)
    ok "flush at full budget" (device.Flush ()))

run "unaligned capacity" (fun () ->
    // Eleven sectors: one full page, then a page with three.
    let device, _ = create "unaligned" 11L 2
    equal "unaligned capacity" 11L device.Capacity
    expect "last sector fresh" device 10L (zero ())
    write "last sector write" device 10L (pattern 1)
    expect "last sector" device 10L (pattern 1)
    equal "read past end in last page" (Error OutOfBounds) (device.Read 11L (zero ()))
    equal "write past end in last page" (Error OutOfBounds) (device.Write 11L (pattern 2)))

run "revocation and recreation" (fun () ->
    let a, revokeA = create "revoke a" 64L 8
    let b, _ = create "revoke b" 64L 8
    write "a before revoke" a 4L (pattern 1)
    write "b before revoke" b 4L (pattern 2)
    for pass in 1 .. 2 do
        revokeA ()
        equal (sprintf "live after revoke %d" pass) false (a.IsLive ())
        equal (sprintf "flush after revoke %d" pass) (Error Revoked) (a.Flush ())
        let buffer = zero ()
        equal (sprintf "read after revoke %d" pass) (Error Revoked) (a.Read 4L buffer)
        equal (sprintf "no bytes after revoke %d" pass) (zero ()) buffer
        equal (sprintf "write after revoke %d" pass) (Error Revoked) (a.Write 4L (pattern 3))
    equal "b live" true (b.IsLive ())
    expect "b after a revoked" b 4L (pattern 2)
    write "b write after a revoked" b 5L (pattern 4)
    expect "b new write" b 5L (pattern 4)
    ok "b flush" (b.Flush ())
    let c, _ = create "recreate" 64L 8
    expect "recreated store is zero" c 4L (zero ())
    write "recreated write" c 4L (pattern 5)
    expect "recreated store" c 4L (pattern 5)
    expect "b unaffected by recreation" b 4L (pattern 2)
    equal "a stays revoked" (Error Revoked) (a.Read 4L (zero ())))

printfn "nt runner storage: all PASS"
