// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_branches.fsx
//
// Drives NtBranches over a real BlockPool and CowFs on a RAM disk. A cold mount
// reads the same disk through a new catalog, with nothing closed first.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs"
#load "NtProfile.fs" "NtFileNames.fs" "NtFileService.fs" "NtFileVolume.fs" "NtBranches.fs"

open System
open System.Text

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    equal (what + " length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let good what (result: Result<'a, string>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: %s" what e

let refused what (result: Result<'a, string>) =
    match result with
    | Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | Error _ -> ()

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e

let pooled what (result: BlockPool.CatalogResult<'a>) : 'a =
    match result with
    | BlockPool.Ok value -> value
    | BlockPool.Err e -> failwithf "%s: %A" what e

let leased what (result: BlockLease.BlockResult<'a>) : 'a =
    match result with
    | BlockLease.Ok value -> value
    | BlockLease.Err e -> failwithf "%s: %A" what e

let run name test =
    test ()
    printfn "%s PASS" name

let blocks = 1024
let sectors = 40000L
let key = "/machines/cow"
let alpha = "nt.alpha"
let beta = "nt.beta"
let always () = true

let newDisk () = BlockLease.createRamBackend 4096
let formatPool backend = BlockPool.formatAndOpen backend 8 |> pooled "format pool"
let mountPool backend = BlockPool.mountAndOpen backend |> pooled "mount pool"
let openStore pool = NtBranches.openStore pool blocks |> good "open store"
let fresh () = openStore (formatPool (newDisk ()))

let create store name = NtBranches.create store name |> good ("create " + name)
let clone store source target = NtBranches.clone store source target |> good ("clone " + target)
let snapshot store source target = NtBranches.snapshot store source target |> good ("snapshot " + target)
let drop store name = NtBranches.drop store name |> good ("drop " + name)
let acquire store name app = NtBranches.acquire store name app sectors always |> good ("acquire " + name + " " + app)
let roots store = NtBranches.list store |> good "list" |> Array.sort

// ---- Sectors ----

let pattern (seed: int) (size: int) = Array.init size (fun i -> byte (1 + (seed * 37 + i * 31 + i / 256 * 7) % 255))
let zeros (size: int) : byte[] = Array.zeroCreate size

let write (lease: NtBranches.Lease) sector seed =
    equal (sprintf "write sector %d" sector) (Ok ()) (lease.Disk.Write sector (pattern seed 512))

let expect what (lease: NtBranches.Lease) sector (expected: byte[]) =
    // Start dirty, so a read that leaves the buffer alone cannot pass as zeros.
    let data = Array.create 512 0xEEuy
    equal (what + " read") (Ok ()) (lease.Disk.Read sector data)
    sameBytes what expected data

let dead what (lease: NtBranches.Lease) =
    equal (what + " live") false (lease.Live ())
    equal (what + " device live") false (lease.Disk.IsLive ())
    let data = Array.create 512 0xEEuy
    equal (what + " read") (Error BlockClient.Revoked) (lease.Disk.Read 0L data)
    sameBytes (what + " buffer") (Array.create 512 0xEEuy) data
    equal (what + " write") (Error BlockClient.Revoked) (lease.Disk.Write 0L (pattern 9 512))
    equal (what + " flush") (Error BlockClient.Revoked) (lease.Disk.Flush ())
    match CowFs.flush lease.View with
    | Error VfsScope.Revoked -> ()
    | other -> failwithf "%s: view answered %A" what other

// ---- NT clients. Uppercase names, since paths do not fold ----

let u16 (s: string) = Encoding.Unicode.GetBytes s
let allRights = 0x001F01FFu

let client (lease: NtBranches.Lease) holder root =
    match NtFileService.grant lease.Volume holder 1UL lease.Live (u16 root) allRights with
    | Ok found -> found
    | Error status -> failwithf "grant %s: %08X" root status

/// disposition 1 opens and 2 creates.
let openNt (user: NtFileService.Client) path disposition options : NtFileService.Reply =
    let request : NtFileService.Request =
        { NtFileService.request 1 with
            Name = u16 path; Access = 0x001F01FFu; Share = 7u; Disposition = disposition; Options = options }
    NtFileService.dispatch user request

let handle what (reply: NtFileService.Reply) : uint64 =
    equal (what + " status") 0u reply.Status
    reply.Handle

// ---- Tests ----

run "roots" (fun () ->
    let store = fresh ()
    equal "no machines" [||] (roots store)
    create store "base"
    refused "create twice" (NtBranches.create store "base")
    snapshot store "base" "saved"
    clone store "saved" "copy"
    snapshot store "saved" "saved.2"
    equal "listed" [| "base", true; "copy", true; "saved", false; "saved.2", false |] (roots store)

    equal "machine available" true (NtBranches.available store "base")
    equal "snapshot not available" false (NtBranches.available store "saved")
    equal "missing not available" false (NtBranches.available store "nothing")
    equal "idle" true (NtBranches.idle store "base")

    refused "clone onto a machine" (NtBranches.clone store "base" "copy")
    refused "snapshot onto itself" (NtBranches.snapshot store "base" "base")
    refused "clone of nothing" (NtBranches.clone store "nothing" "new")
    refused "acquire nothing" (NtBranches.acquire store "nothing" alpha sectors always)
    refused "acquire a snapshot" (NtBranches.acquire store "saved" alpha sectors always)

    for name in [ ""; "."; ".."; "a/b"; "/a"; "a\\b"; "-a"; "a b"; "a\000"; "caf\u00E9"; String('a', 65) ] do
        refused (sprintf "create %A" name) (NtBranches.create store name)
        refused (sprintf "drop %A" name) (NtBranches.drop store name)
        refused (sprintf "clone to %A" name) (NtBranches.clone store "base" name)
        equal (sprintf "available %A" name) false (NtBranches.available store name)
        equal (sprintf "idle %A" name) false (NtBranches.idle store name)
    create store (String('a', 64))
    drop store (String('a', 64))

    drop store "base"
    drop store "base"
    drop store "never"
    equal "after drops" [| "copy", true; "saved", false; "saved.2", false |] (roots store)

    NtBranches.close store
    NtBranches.close store
    refused "list when closed" (NtBranches.list store)
    refused "create when closed" (NtBranches.create store "late")
    refused "drop when closed" (NtBranches.drop store "copy")
    refused "acquire when closed" (NtBranches.acquire store "copy" alpha sectors always)
    equal "available when closed" false (NtBranches.available store "copy")
    equal "idle when closed" false (NtBranches.idle store "copy"))

run "bad applications" (fun () ->
    let store = fresh ()
    create store "m"
    for app in [ ""; "."; "../x"; "a/b"; "a..b"; "a."; "a:"; "-a"; "a b"; "a\\b"; "\u00E9"; String('a', 129) ] do
        refused (sprintf "acquire %A" app) (NtBranches.acquire store "m" app sectors always)
    for size in [ 0L; -1L; Int64.MinValue; Int64.MaxValue; Int64.MaxValue / 512L + 1L ] do
        refused (sprintf "acquire %d sectors" size) (NtBranches.acquire store "m" alpha size always)
    refused "acquire for the dead" (NtBranches.acquire store "m" alpha sectors (fun () -> false))
    equal "nothing held" true (NtBranches.idle store "m"))

run "leases" (fun () ->
    let store = fresh ()
    create store "m"
    create store "other"
    let a = acquire store "m" alpha
    let b = acquire store "m" beta
    equal "one file volume" true (Object.ReferenceEquals (a.Volume, b.Volume))
    refused "same application" (NtBranches.acquire store "m" alpha sectors always)
    refused "same application but for case" (NtBranches.acquire store "m" "NT.Alpha" sectors always)

    // The same application may use two machines at once.
    let elsewhere = acquire store "other" alpha
    equal "another file volume" false (Object.ReferenceEquals (a.Volume, elsewhere.Volume))
    write a 0L 1
    write b 0L 2
    write elsewhere 0L 3
    expect "alpha" a 0L (pattern 1 512)
    expect "beta" b 0L (pattern 2 512)
    expect "alpha elsewhere" elsewhere 0L (pattern 3 512)
    elsewhere.Release ()

    let busy what =
        equal (what + " idle") false (NtBranches.idle store "m")
        refused (what + " snapshot") (NtBranches.snapshot store "m" "s")
        refused (what + " clone") (NtBranches.clone store "m" "c")
        refused (what + " drop") (NtBranches.drop store "m")
        equal (what + " roots") [| "m", true; "other", true |] (roots store)
    busy "two leases"
    a.Release ()
    a.Release ()
    dead "released" a
    busy "one lease"
    expect "beta goes on" b 0L (pattern 2 512)

    // A late release cannot end the next lease of the same application.
    let again = acquire store "m" alpha
    a.Release ()
    equal "newer lease" true (again.Live ())
    expect "alpha again" again 0L (pattern 1 512)
    b.Release ()
    again.Release ()
    equal "idle at last" true (NtBranches.idle store "m")
    snapshot store "m" "s"
    drop store "m"
    again.Release ()
    dead "of a dropped machine" again)

run "dead holders" (fun () ->
    let store = fresh ()
    create store "m"
    // A closure cannot capture a mutable local.
    let state = ref true
    let old = NtBranches.acquire store "m" alpha sectors (fun () -> state.Value) |> good "acquire"
    write old 5L 1
    state.Value <- false
    dead "died" old
    state.Value <- true
    dead "stays dead" old
    let next = acquire store "m" alpha
    old.Release ()
    expect "successor" next 5L (pattern 1 512)
    next.Release ()

    // Nobody has to ask the lease before its machine counts as idle.
    state.Value <- true
    let unasked = NtBranches.acquire store "m" beta sectors (fun () -> state.Value) |> good "acquire"
    refused "drop while alive" (NtBranches.drop store "m")
    state.Value <- false
    drop store "m"
    dead "machine gone" unasked)

run "file clients" (fun () ->
    let store = fresh ()
    create store "m"
    let a = acquire store "m" alpha
    let b = acquire store "m" beta
    CowFs.mkdir a.View [| "TESTA" |] |> scoped "mkdir"
    CowFs.mkdir a.View [| "TESTB" |] |> scoped "mkdir"
    let userA = client a 11UL "\\TESTA"
    let userB = client b 12UL "\\TESTB"
    let file = openNt userA "\\KEPT" 2u 0x40u |> handle "create"
    let request : NtFileService.Request =
        { NtFileService.request 4 with Handle = file; Data = pattern 4 5000 }
    equal "write" 0u (NtFileService.dispatch userA request).Status
    equal "other application's file" 0xC0000034u (openNt userB "\\KEPT" 1u 0u).Status
    openNt userA "\\TEMP" 2u 0x1040u |> handle "delete on close" |> ignore

    // Its client dies with the lease, and its pending deletion happens.
    a.Release ()
    equal "dead client" 0xC000026Eu (openNt userA "\\KEPT" 1u 0u).Status
    openNt userB "\\MINE" 2u 0x40u |> handle "other client" |> ignore
    let names = CowFs.list b.View [| "TESTA" |] |> scoped "list" |> Array.map (fun entry -> entry.Name)
    equal "temporary file deleted" [| "KEPT" |] names
    openNt userB "\\TEMP" 2u 0x1040u |> handle "delete on close" |> ignore

    // Likewise when the release is the last, and unmounts the machine.
    b.Release ()
    equal "unmounted client" 0xC000026Eu (openNt userB "\\MINE" 1u 0u).Status
    let c = acquire store "m" alpha
    let left = CowFs.list c.View [| "TESTB" |] |> scoped "list" |> Array.map (fun entry -> entry.Name)
    equal "last temporary file deleted" [| "MINE" |] left
    sameBytes "file data" (pattern 4 5000) (CowFs.readFile c.View [| "TESTA"; "KEPT" |] |> scoped "read")
    c.Release ())

run "disk" (fun () ->
    let store = fresh ()
    create store "m"
    let a = acquire store "m" alpha
    let disk = a.Disk
    equal "capacity" sectors disk.Capacity
    equal "sector size" 512 disk.BlockSize
    equal "writable" true disk.Writable
    let path = [| "disk-" + alpha |]
    let stat = CowFs.stat a.View path |> scoped "stat"
    equal "file size" (sectors * 512L) stat.Size
    let _, before = match CowFs.space a.View with Ok space -> space | Error e -> failwithf "space: %A" e

    // Neighbours within one extent, across extents, and the very last sector.
    expect "first hole" a 0L (zeros 512)
    expect "last hole" a (sectors - 1L) (zeros 512)
    for sector in [ 0L; 7L; 8L; 20000L; sectors - 1L ] do write a sector (int sector % 97 + 1)
    for sector in [ 0L; 7L; 8L; 20000L; sectors - 1L ] do
        expect (sprintf "sector %d" sector) a sector (pattern (int sector % 97 + 1) 512)
    for sector in [ 1L; 6L; 9L; 19999L; 20001L; sectors - 2L ] do
        expect (sprintf "hole %d" sector) a sector (zeros 512)
    let _, after = match CowFs.space a.View with Ok space -> space | Error e -> failwithf "space: %A" e
    if before - after > 32L then failwithf "five sectors took %d pages" (before - after)

    for sector in [ -1L; Int64.MinValue; sectors; Int64.MaxValue ] do
        equal "read out of bounds" (Error BlockClient.OutOfBounds) (disk.Read sector (zeros 512))
        equal "write out of bounds" (Error BlockClient.OutOfBounds) (disk.Write sector (zeros 512))
    for size in [ 0; 511; 513; 4096 ] do
        equal "read size" (Error BlockClient.InvalidArg) (disk.Read 0L (zeros size))
        equal "write size" (Error BlockClient.InvalidArg) (disk.Write 0L (zeros size))
    equal "flush" (Ok ()) (disk.Flush ())
    equal "size kept" (sectors * 512L) (CowFs.stat a.View path |> scoped "stat").Size
    a.Release ()
    refused "another size" (NtBranches.acquire store "m" alpha (sectors + 1L) always)
    equal "refusal holds nothing" true (NtBranches.idle store "m")
    let same = acquire store "m" alpha
    expect "kept" same 20000L (pattern (20000 % 97 + 1) 512)
    same.Release ())

run "branches and remounts" (fun () ->
    let backend = newDisk ()
    let store = openStore (formatPool backend)
    create store "base"
    let a = acquire store "base" alpha
    write a 1L 1
    write a 2L 2
    a.Release ()
    snapshot store "base" "saved"
    clone store "base" "copy"
    let source = acquire store "base" alpha
    let copy = acquire store "copy" alpha
    write source 1L 11
    write copy 2L 22

    // A crash: neither lease was released, nor the store closed.
    let store = openStore (mountPool backend)
    equal "machines" [| "base", true; "copy", true; "saved", false |] (roots store)
    let source = acquire store "base" alpha
    let copy = acquire store "copy" alpha
    expect "base 1" source 1L (pattern 11 512)
    expect "base 2" source 2L (pattern 2 512)
    expect "copy 1" copy 1L (pattern 1 512)
    expect "copy 2" copy 2L (pattern 22 512)
    source.Release ()

    // Reset the machine to its snapshot.
    drop store "base"
    clone store "saved" "base"
    let reset = acquire store "base" alpha
    expect "reset 1" reset 1L (pattern 1 512)
    expect "reset 2" reset 2L (pattern 2 512)
    expect "copy unaffected" copy 2L (pattern 22 512)

    // Closing ends every lease.
    NtBranches.close store
    dead "store closed" reset
    dead "store closed" copy
    reset.Release ()

    // Nothing was ever written to the primary root.
    let pool = mountPool backend
    let owner = BlockPool.openOwner pool key |> pooled "owner"
    let session = BlockLease.delegateSession owner true |> leased "session"
    let primary = CowFs.openVolume (NtProfile.createFileDevice blocks session always) |> scoped "primary"
    equal "primary is empty" 0 (CowFs.list primary [||] |> scoped "list primary").Length
    CowFs.close primary)

run "second store" (fun () ->
    let pool = formatPool (newDisk ())
    let first = openStore pool
    create first "m"
    let old = acquire first "m" alpha
    write old 0L 1
    let second = openStore pool
    dead "fenced" old
    refused "fenced store" (NtBranches.create first "n")
    let next = acquire second "m" alpha
    old.Release ()
    NtBranches.close first
    expect "second store" next 0L (pattern 1 512)
    next.Release ()
    NtBranches.close second)

run "never reformats" (fun () ->
    refused "no blocks" (NtBranches.openStore (formatPool (newDisk ())) 0)
    refused "no room" (NtBranches.openStore (formatPool (newDisk ())) 5000)

    let pool = formatPool (newDisk ())
    let store = openStore pool
    create store "m"
    NtBranches.close store
    refused "another size" (NtBranches.openStore pool (blocks + 1))
    let store = openStore pool
    equal "still there" [| "m", true |] (roots store)
    NtBranches.close store

    let owner = BlockPool.openOwner pool key |> pooled "owner"
    let session = BlockLease.delegateSession owner true |> leased "session"
    let junk = pattern 3 4096
    for block in 0 .. 1 do BlockLease.writeBlock session block junk 0 |> leased "damage"
    for attempt in 1 .. 2 do refused (sprintf "damaged %d" attempt) (NtBranches.openStore pool blocks)
    let again = BlockLease.delegateSession owner true |> leased "session"
    let found = zeros 4096
    for block in 0 .. 1 do
        BlockLease.readBlock again block found 0 |> leased "read"
        sameBytes "damage left alone" junk found

    // Blank is no excuse: the volume may have lost its contents.
    let pool = formatPool (newDisk ())
    BlockPool.provisionVolume pool key blocks blocks |> pooled "provision" |> ignore
    refused "blank" (NtBranches.openStore pool blocks))

run "shared assets beyond 4 GiB" (fun () ->
    let store = fresh ()
    create store "probe"
    let probe = acquire store "probe" beta
    let free () = match CowFs.space probe.View with Ok (_, pages) -> pages | Error e -> failwithf "space: %A" e
    let empty = free ()

    let size = 13L * 1024L * 1024L * 1024L
    let chunk = 100000
    let offsets = [ 0L; 0x100000000L - 50000L; 9L * 1024L * 1024L * 1024L + 123L; size - int64 chunk ]
    let asset = [| "GAME.PAK" |]
    let check what (lease: NtBranches.Lease) offset (expected: byte[]) =
        sameBytes (sprintf "%s at %d" what offset) expected
            (CowFs.readRange lease.View asset offset expected.Length |> scoped what)

    create store "base"
    let install = acquire store "base" alpha
    CowFs.writeFile install.View asset [||] |> scoped "create asset"
    CowFs.truncate install.View asset size |> scoped "size asset"
    offsets |> List.iteri (fun i offset ->
        CowFs.writeRange install.View asset offset (pattern i chunk) |> scoped "write asset" |> equal "written" chunk)
    install.Release ()
    let installed = free ()
    if empty - installed < int64 (offsets.Length * chunk / 4096) then failwith "the asset takes no space"

    // Cloning a 13 GiB file costs only a new name, and changing it only the change.
    clone store "base" "copy"
    let cloned = free ()
    if installed - cloned > 8L then failwithf "a clone took %d pages" (installed - cloned)
    let source = acquire store "base" alpha
    let copy = acquire store "copy" alpha
    let patchAt = offsets.[2] + 5000L
    CowFs.writeRange copy.View asset patchAt (pattern 50 1000) |> scoped "patch copy" |> equal "written" 1000
    CowFs.writeRange source.View asset offsets.[1] (pattern 60 1000) |> scoped "patch base" |> equal "written" 1000
    if cloned - free () > 64L then failwithf "two patches took %d pages" (cloned - free ())

    let patched at (data: byte[]) (original: byte[]) =
        let result = Array.copy original
        Array.blit data 0 result at data.Length
        result
    let verify what lease (second: byte[]) (third: byte[]) =
        check what lease offsets.[0] (pattern 0 chunk)
        check what lease offsets.[1] second
        check what lease offsets.[2] third
        check what lease offsets.[3] (pattern 3 chunk)
        check (what + " hole") lease (6L * 1024L * 1024L * 1024L) (zeros 5000)
        equal (what + " size") size (CowFs.stat lease.View asset |> scoped "stat").Size
    let newSecond = patched 0 (pattern 60 1000) (pattern 1 chunk)
    let newThird = patched 5000 (pattern 50 1000) (pattern 2 chunk)
    verify "base" source newSecond (pattern 2 chunk)
    verify "copy" copy (pattern 1 chunk) newThird

    // What the copy still shares outlives the base; the rest goes with the last user.
    source.Release ()
    drop store "base"
    verify "copy alone" copy (pattern 1 chunk) newThird
    copy.Release ()
    drop store "copy"
    if empty - free () > 4L then failwithf "%d pages were not reclaimed" (empty - free ())
    probe.Release ()
    NtBranches.close store)

printfn "nt branches: all PASS"
