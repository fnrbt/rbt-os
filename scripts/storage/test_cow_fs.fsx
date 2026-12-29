// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_cow_fs.fsx
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/BlockXts.fs" "../../lib/storage/BlockCrypt.fs"
#load "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"

open System
open System.Text

// VfsScope and BlockClient stay qualified: both define Revoked and Denied, and
// VfsScope.Ok would shadow the Result.Ok that devices return.
let ok what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: unexpected %A" what e

let expect what want (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err e when e = want -> ()
    | VfsScope.Err e -> failwithf "%s: expected %A, got %A" what want e
    | VfsScope.Ok _ -> failwithf "%s: expected %A, got success" what want

/// For failures whose exact error code is not part of the contract.
let rejected what (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Err _ -> ()
    | VfsScope.Ok _ -> failwithf "%s: unexpectedly succeeded" what

let same what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    same (what + " length") expected.Length actual.Length
    let mutable i = 0
    while i < expected.Length && expected.[i] = actual.[i] do i <- i + 1
    if i < expected.Length then failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]

let page = 4096
/// File bytes per CowFs extent.
let extent = 4056
let ascii (s: string) = Encoding.ASCII.GetBytes s
let at (path: string) = path.Split '/'
/// Never zero, so stale data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

// ---- Device: a volatile cache in front of durable blocks ----

type Mutation = Write of int64 | Flush
type Image = Map<int64, byte[]>

let mutable malformedTransfers = 0
let block index (image: Image) =
    match Map.tryFind index image with
    | Some data -> data
    | None -> Array.zeroCreate<byte> page

type Disk(capacity: int64, image: Image, writable: bool) =
    let mutable live = true
    let mutable durable = image
    let mutable cache = image
    let mutable failAt : (int * bool) option = None
    let mutable readsLeft = 0
    let pending = ResizeArray<int64 * byte[]>()
    let trace = ResizeArray<Mutation>()

    let check index (data: byte[]) : Result<unit, BlockClient.BlockError> =
        if not live then Error BlockClient.Revoked
        elif isNull data || data.Length <> page then
            malformedTransfers <- malformedTransfers + 1
            Error BlockClient.InvalidArg
        elif index < 0L || index >= capacity then
            malformedTransfers <- malformedTransfers + 1
            Error BlockClient.OutOfBounds
        else Ok ()

    /// Run one mutation; an injected fault loses the acknowledgement and,
    /// unless `applied`, the effect as well.
    let mutate op effect : Result<unit, BlockClient.BlockError> =
        let index = trace.Count
        trace.Add op
        match failAt with
        | Some (n, applied) when n = index ->
            if applied then effect ()
            Error BlockClient.IoError
        | _ ->
            effect ()
            Ok ()

    member _.Live with get () = live and set value = live <- value
    /// Trace index of the mutation to fail, and whether it still takes effect.
    member _.FailAt with set (value: int * bool) = failAt <- Some value
    /// Revoke the device just after its nth read from now succeeds; 0 disarms.
    member _.RevokeAfterReads with set (value: int) = readsLeft <- value
    member _.Trace = trace.ToArray()
    member _.Durable = durable

    /// Possible contents after power loss: any unflushed write may or may not
    /// have reached the medium, and the last one may be torn.
    member _.Survivors : Image list =
        let writes = pending.ToArray()
        let apply (chosen: (int64 * byte[])[]) =
            chosen |> Array.fold (fun image (i, data) -> Map.add i data image) durable
        let parity n = writes |> Array.indexed |> Array.filter (fun (i, _) -> i % 2 = n) |> Array.map snd
        let torn =
            if writes.Length = 0 then durable
            else
                let earlier = apply (Array.take (writes.Length - 1) writes)
                let index, fresh = Array.last writes
                let old = block index earlier
                // Tear inside the changed bytes, even when only a header differs.
                let changed = [| for i in 0 .. page - 1 do if old.[i] <> fresh.[i] then yield i |]
                if changed.Length = 0 then earlier
                else
                    let cut = changed.[changed.Length / 2]
                    Map.add index (Array.append (Array.take cut fresh) (Array.skip cut old)) earlier
        [ durable; apply writes; apply (parity 0); apply (parity 1); torn ]

    member _.Device : BlockClient.Device =
        { Capacity = capacity
          BlockSize = page
          Writable = writable
          IsLive = fun () -> live
          Read = fun index data ->
            match check index data with
            | Error e -> Error e
            | Ok () ->
                Array.blit (block index cache) 0 data 0 page
                if readsLeft > 0 then
                    readsLeft <- readsLeft - 1
                    if readsLeft = 0 then live <- false
                Ok ()
          Write = fun index data ->
            match check index data with
            | Error e -> Error e
            | Ok () when not writable -> Error BlockClient.Denied
            | Ok () ->
                let copy = Array.copy data
                mutate (Write index) (fun () ->
                    cache <- Map.add index copy cache
                    pending.Add((index, copy)))
          Flush = fun () ->
            if not live then Error BlockClient.Revoked
            elif not writable then Error BlockClient.Denied
            else
                mutate Flush (fun () ->
                    durable <- cache
                    pending.Clear()) }

let capacity = 4096L
let mount (disk: Disk) = CowFs.openVolume disk.Device |> ok "open volume"
/// Power loss with only acknowledged flushes surviving, then a fresh mount.
let remount (disk: Disk) =
    let next = Disk(capacity, disk.Durable, true)
    next, mount next
let fresh () =
    let disk = Disk(capacity, Map.empty, true)
    disk, CowFs.format disk.Device |> ok "format"

let put volume path data = CowFs.writeFile volume (at path) data |> ok ("write " + path)
let get volume path = CowFs.readFile volume (at path) |> ok ("read " + path)
let sizeOf volume path =
    let stat : VfsScope.Stat = CowFs.stat volume (at path) |> ok ("stat " + path)
    stat.Size
let patch volume path offset (data: byte[]) =
    same "range write count" data.Length (CowFs.writeRange volume (at path) offset data |> ok "range write")
let window volume path offset count = CowFs.readRange volume (at path) offset count |> ok "range read"

/// Every path with its contents, checking that list, stat and data agree.
let rec treeAt (volume: CowFs.Volume) (path: string[]) : (string * byte[] option) list =
    CowFs.list volume path |> ok "list"
    |> Array.sortBy (fun (e: VfsScope.DirEntry) -> e.Name)
    |> Array.toList
    |> List.collect (fun e ->
        let child = Array.append path [| e.Name |]
        let key = String.concat "/" child
        let stat : VfsScope.Stat = CowFs.stat volume child |> ok key
        same (key + " kind") e.Kind stat.Kind
        match e.Kind with
        | VfsScope.Dir -> (key, None) :: treeAt volume child
        | VfsScope.File ->
            let data = CowFs.readFile volume child |> ok key
            same (key + " listed size") (int64 data.Length) e.Size
            same (key + " stat size") (int64 data.Length) stat.Size
            [ key, Some data ])
let tree volume = treeAt volume [||]

// ---- Files ----

let ranges () =
    let disk, volume = fresh ()
    rejected "format over a volume" (CowFs.format disk.Device)
    // Sized for the final edit, which extends the file across EOF.
    let model = Array.append (pattern 1 300000) (Array.zeroCreate 40)
    put volume "data" (Array.take 300000 model)
    let edit offset (data: byte[]) =
        patch volume "data" (int64 offset) data
        Array.blit data 0 model offset data.Length
    for boundary in [ 4096; 8192; 65536; 131072; 262144 ] do
        edit (boundary - 37) (pattern boundary 91)
        // Include untouched bytes on both sides of the patch.
        sameBytes "patch and neighbours" (Array.sub model (boundary - 48) 113)
            (window volume "data" (int64 (boundary - 48)) 113)
    edit 4000 (pattern 77 140001)
    edit 299990 (pattern 99 50)
    // The start of an extent, one whole extent, then two between partial ones.
    edit 0 (pattern 11 10)
    let aligned = pattern 12 extent
    edit extent aligned
    Array.fill aligned 0 extent 0uy
    edit (5 * extent - 1) (pattern 13 (2 * extent + 2))
    sameBytes "patched file" model (get volume "data")
    for size in [ extent - 1; extent; extent + 1; 2 * extent; 3 * extent + 1 ] do
        let data = pattern size size
        put volume "sized" data
        sameBytes "extent-sized file" data (get volume "sized")
        // Appending extends a short last extent, or starts a new one.
        patch volume "sized" (int64 size) [| 7uy; 8uy |]
        sameBytes "appended file" (Array.append data [| 7uy; 8uy |]) (get volume "sized")

    let size = int64 model.Length
    same "grown size" size (sizeOf volume "data")
    sameBytes "short read at EOF" (Array.skip (model.Length - 7) model) (window volume "data" (size - 7L) 100)
    sameBytes "read at EOF" [||] (window volume "data" size 10)
    sameBytes "empty read" [||] (window volume "data" 5L 0)
    patch volume "data" 5L [||]
    expect "range write to missing file" VfsScope.NotFound (CowFs.writeRange volume (at "missing") 0L [| 1uy |])
    let _, again = remount disk
    sameBytes "remounted file" model (get again "data")

let sparse () =
    let disk, volume = fresh ()
    let far = (5L <<< 30) + 123L
    let tail = pattern 5 9000
    put volume "big" (ascii "head")
    patch volume "big" far tail
    let limit = Int64.MaxValue
    put volume "max" (ascii "low")
    patch volume "max" (limit - 4L) (ascii "last")
    put volume "hole" (ascii "low")
    CowFs.truncate volume (at "hole") limit |> ok "grow to maximum"
    // A 5 GiB hole cannot be materialized on this 16 MiB device.
    let check volume =
        same "sparse size" (far + int64 tail.Length) (sizeOf volume "big")
        sameBytes "sparse head" (Array.append (ascii "head") (Array.zeroCreate 20)) (window volume "big" 0L 24)
        for offset in [ far &&& 0xffffffffL; (1L <<< 32) - 10L; 1L <<< 32 ] do
            sameBytes "hole" (Array.zeroCreate 20) (window volume "big" offset 20)
        sameBytes "hole then tail" (Array.append (Array.zeroCreate 9) tail)
            (window volume "big" (far - 9L) (9 + tail.Length))
        same "maximum size" limit (sizeOf volume "max")
        sameBytes "clamped read at maximum" (Array.append [| 0uy |] (ascii "last")) (window volume "max" (limit - 5L) 100)
        // A huge count is fine when little of the file remains, but not when
        // the result itself would exceed the longest possible array.
        sameBytes "huge count at maximum" (ascii "last") (window volume "max" (limit - 4L) Int32.MaxValue)
        sameBytes "huge count in final hole" (Array.zeroCreate 20) (window volume "hole" (limit - 20L) Int32.MaxValue)
        for count in [ System.Array.MaxLength + 1; Int32.MaxValue ] do
            expect "impossible allocation" VfsScope.BackendError (CowFs.readRange volume (at "hole") 0L count)
    check volume
    let refuse what result =
        rejected what result
        same (what + " leaves size") limit (sizeOf volume "max")
    refuse "write past maximum" (CowFs.writeRange volume (at "max") (limit - 3L) (ascii "last"))
    refuse "write at maximum" (CowFs.writeRange volume (at "max") limit [| 1uy |])
    refuse "negative write" (CowFs.writeRange volume (at "max") -1L [| 1uy |])
    refuse "negative truncate" (CowFs.truncate volume (at "max") -1L)
    rejected "negative read offset" (CowFs.readRange volume (at "max") -1L 1)
    rejected "negative read count" (CowFs.readRange volume (at "max") 0L -1)
    rejected "whole read beyond array limits" (CowFs.readFile volume (at "max"))
    let _, volume = remount disk
    check volume
    CowFs.truncate volume (at "max") 3L |> ok "shrink from maximum"
    sameBytes "shrunk from maximum" (ascii "low") (get volume "max")
    CowFs.unlink volume (at "big") |> ok "unlink sparse"
    expect "unlinked" VfsScope.NotFound (CowFs.stat volume (at "big"))

let truncation () =
    let disk, volume = fresh ()
    // 131 extents. Extents are removed in batches of 64: cutting to nothing
    // takes three batches, and cutting to 67 extents removes exactly one.
    let full = pattern 3 (130 * extent + 17)
    let cuts = [ 0; 1; extent - 1; extent; extent + 1; 4095; 4096; 4097; 65535; 65536; 65537
                 67 * extent - 1; 67 * extent; 67 * extent + 1 ]
    let zeroTail cut = Array.append (Array.take cut full) (Array.zeroCreate (full.Length - cut))
    for cut in cuts do
        let name = sprintf "cut%d" cut
        put volume name full
        CowFs.truncate volume (at name) (int64 cut) |> ok "shrink"
        sameBytes "shrunk" (Array.take cut full) (get volume name)
        CowFs.truncate volume (at name) (int64 full.Length) |> ok "grow"
        sameBytes "no stale bytes after growth" (zeroTail cut) (get volume name)
    put volume "gap" full
    CowFs.truncate volume (at "gap") 10L |> ok "shrink"
    patch volume "gap" 5000L [| 9uy |]
    let gap = Array.concat [ Array.take 10 full; Array.zeroCreate 4990; [| 9uy |] ]
    sameBytes "no stale bytes in write gap" gap (get volume "gap")
    let _, volume = remount disk
    for cut in cuts do sameBytes "remounted growth" (zeroTail cut) (get volume (sprintf "cut%d" cut))
    sameBytes "remounted gap" gap (get volume "gap")

let namespaces () =
    let disk, volume = fresh ()
    let mkdir path = CowFs.mkdir volume (at path) |> ok ("mkdir " + path)
    let rename a b = CowFs.rename volume (at a) (at b)
    let replace a b = CowFs.replace volume (at a) (at b)
    mkdir "a"
    mkdir "a/b"
    mkdir "empty"
    put volume "a/b/f" (ascii "one")
    put volume "g" (ascii "two")
    put volume "zero" [||]
    same "tree" [ "a", None; "a/b", None; "a/b/f", Some (ascii "one"); "empty", None
                  "g", Some (ascii "two"); "zero", Some [||] ] (tree volume)

    let before = tree volume
    expect "existing directory" VfsScope.AlreadyExists (CowFs.mkdir volume (at "a"))
    expect "missing parent" VfsScope.NotFound (CowFs.mkdir volume (at "missing/x"))
    expect "list file" VfsScope.NotDirectory (CowFs.list volume (at "g"))
    expect "read directory" VfsScope.IsDirectory (CowFs.readFile volume (at "a"))
    expect "unlink missing" VfsScope.NotFound (CowFs.unlink volume (at "missing"))
    rejected "file as parent" (CowFs.writeFile volume (at "g/x") [| 1uy |])
    rejected "unlink non-empty directory" (CowFs.unlink volume (at "a"))
    expect "rename missing" VfsScope.NotFound (rename "missing" "x")
    expect "rename must not clobber" VfsScope.AlreadyExists (rename "g" "a/b/f")
    rejected "move into itself" (rename "a" "a/inside")
    rejected "move into descendant" (rename "a" "a/b/inside")
    rejected "replace directory with file" (replace "g" "empty")
    rejected "replace into missing parent" (replace "g" "missing/x")
    same "failed operations change nothing" before (tree volume)

    // A shared name prefix is not a cycle.
    rename "a" "ab" |> ok "rename directory"
    rename "ab/b" "empty/b" |> ok "move directory"
    replace "g" "empty/b/f" |> ok "atomic replace"
    CowFs.unlink volume (at "zero") |> ok "unlink"
    let expected = [ "ab", None; "empty", None; "empty/b", None; "empty/b/f", Some (ascii "two") ]
    same "moved tree" expected (tree volume)
    same "remounted tree" expected (tree (snd (remount disk)))

// ---- Stored format ----

let must (result: Result<'a, BlockTree.ErrorCode>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "raw tree: %A" e
/// The record under key 00: "CowFs", two reserved bytes, version, next id.
let signature version next =
    Array.concat [ ascii "CowFs"; [| 0uy; 0uy; version |]; Array.zeroCreate 7; [| next |] ]

/// Listing must refuse stored names which no path could have created.
let storedNames () =
    let listing (name: byte[]) =
        // format no longer writes version 1, so build such a volume by hand.
        // Id 2 is taken by the entry below, so the next one is 3.
        let disk = Disk(capacity, Map.empty, true)
        let tx = BlockTree.format disk.Device |> must |> BlockTree.beginWrite |> must
        BlockTree.put tx [| 0uy |] (signature 1uy 3uy) |> must
        BlockTree.commit tx |> must
        // An empty file, inode 2, in the root directory, inode 1.
        let key = Array.append [| 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy |] name
        let node = Array.init 17 (fun i -> if i = 8 then 2uy else 0uy)
        let tx = BlockTree.openVolume disk.Device |> must |> BlockTree.beginWrite |> must
        BlockTree.put tx key node |> must
        BlockTree.commit tx |> must
        CowFs.list (snd (remount disk)) [||]
    for name in [ "good"; String('x', 255) ] do
        let entries = listing (ascii name) |> ok "list stored name"
        same "stored name" [| name |] (entries |> Array.map (fun (e: VfsScope.DirEntry) -> e.Name))
    for name in [ [||]; ascii "."; ascii ".."; ascii "a/b"; ascii "a\\b"; [| 31uy |]; [| 127uy |]; [| 200uy |]
                  Array.create 256 97uy ] do
        expect "malformed stored name" VfsScope.BackendError (listing name)

// ---- Named streams ----

let wide (name: string) = Encoding.Unicode.GetBytes name
let upper (name: byte[]) = wide ((Encoding.Unicode.GetString name).ToUpperInvariant())
let good what (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected %A" what e

let newFile volume name : int64 =
    let info : CowFs.ObjectInfo =
        CowFs.atomic volume true (fun tx -> CowFs.createObject tx CowFs.rootId (wide name) upper false) |> good "create file"
    info.Id
let writeTo volume id offset (data: byte[]) =
    CowFs.atomic volume true (fun tx -> CowFs.writeStream tx id offset data) |> good "write stream"
let addStream volume file name data : int64 =
    let info : CowFs.StreamInfo =
        CowFs.atomic volume true (fun tx -> CowFs.createStream tx file (wide name) upper) |> good "create stream"
    writeTo volume info.Id 0L data
    info.Id
let moveStream volume file oldName targetName replace =
    CowFs.atomic volume true (fun tx -> CowFs.moveStream tx file (wide oldName) (wide targetName) upper replace)
let allocated volume id = CowFs.atomic volume false (fun tx -> CowFs.allocation tx id)
let readFrom volume id offset count : byte[] =
    CowFs.atomic volume false (fun tx -> CowFs.readStream tx id offset count) |> good "read stream"
let streamsOf volume file : (string * int64 * byte[]) list =
    let found : CowFs.StreamInfo[] = CowFs.atomic volume false (fun tx -> CowFs.streams tx file) |> good "streams"
    [ for s in found do
        let data = readFrom volume s.Id 0L (int s.Length)
        same "stream length" s.Length (int64 data.Length)
        yield Encoding.Unicode.GetString s.Name, s.Id, data ]

let streamMoves () =
    let disk, volume = fresh ()
    let file = newFile volume "file"
    let main, other = pattern 1 9000, pattern 2 5000
    let a = addStream volume file "Alpha" main
    let b = addStream volume file "beta" other
    // Every check includes the default stream, which no move may touch.
    let check what volume named = same what (("", file, [||]) :: named) (streamsOf volume file)
    let refuse what want source target replace =
        same what (Error want) (moveStream volume file source target replace)
        check (what + " changes nothing") volume [ "Alpha", a, main; "beta", b, other ]
    refuse "missing source" VfsScope.NotFound "none" "beta" true
    refuse "collision" VfsScope.AlreadyExists "Alpha" "beta" false
    refuse "folded collision" VfsScope.AlreadyExists "alpha" "BETA" false
    refuse "default stream as source" VfsScope.InvalidPath "" "new" true
    refuse "default stream as target" VfsScope.InvalidPath "alpha" "" true

    // A new spelling of its own name is no collision, and displaces nothing.
    moveStream volume file "alpha" "ALPHA" false |> good "case-only rename"
    check "case-only rename" volume [ "ALPHA", a, main; "beta", b, other ]
    moveStream volume file "alpha" "aLPHa" true |> good "case-only replace"
    let respelled = [ "aLPHa", a, main; "beta", b, other ]
    check "case-only replace" volume respelled
    check "remounted spelling" (snd (remount disk)) respelled

    // A retained victim loses its name, but lives until its last release.
    CowFs.retain volume b
    CowFs.retain volume b
    moveStream volume file "alpha" "Beta" true |> good "replace retained"
    let replaced = [ "Beta", a, main ]
    check "replace retained" volume replaced
    same "old name is gone" (Error VfsScope.NotFound) (moveStream volume file "alpha" "new" false)
    let victim what =
        sameBytes (what + " victim data") other (readFrom volume b 0L 6000)
        same (what + " victim allocation") (Ok 8192L) (allocated volume b)
    victim "displaced"
    let _, crashed = remount disk
    check "remount while retained" crashed replaced
    same "a remount reclaims the victim" (Error VfsScope.NotFound) (allocated crashed b)
    CowFs.release volume b |> good "first release"
    victim "half released"
    CowFs.release volume b |> good "last release"
    same "released victim" (Error VfsScope.NotFound) (allocated volume b)
    check "after release" volume replaced

    // Nothing keeps an unretained victim.
    let c = addStream volume file "gamma" other
    moveStream volume file "GAMMA" "beta" true |> good "replace unretained"
    same "unretained victim" (Error VfsScope.NotFound) (allocated volume a)
    moveStream volume file "beta" "Delta" false |> good "rename"
    check "renamed" volume [ "Delta", c, other ]
    check "remounted streams" (snd (remount disk)) [ "Delta", c, other ]

let allocations () =
    let disk, volume = fresh ()
    let file = newFile volume "file"
    let id = addStream volume file "sparse" [||]
    let extents what volume count = same what (Ok (count * 4096L)) (allocated volume id)
    let resize size = CowFs.atomic volume true (fun tx -> CowFs.resizeStream tx id size) |> good "resize stream"
    let far = (5L <<< 30) + 123L
    extents "empty" volume 0L
    writeTo volume id far [| 1uy |]
    extents "beyond 4 GiB" volume 1L
    writeTo volume id 0L [| 2uy |]
    extents "short extent" volume 2L
    writeTo volume id (int64 (10 * extent - 1)) [| 3uy; 4uy |]
    extents "across a boundary" volume 4L
    writeTo volume id 0L (pattern 6 extent)
    extents "overwritten" volume 4L
    same "default stream is separate" (Ok 0L) (allocated volume file)
    same "unknown stream" (Error VfsScope.NotFound) (allocated volume 1000L)

    moveStream volume file "sparse" "moved" false |> good "move sparse"
    let check what volume =
        extents what volume 4L
        sameBytes (what + " tail") [| 0uy; 1uy |] (readFrom volume id (far - 1L) 10)
        sameBytes (what + " hole") (Array.zeroCreate 20) (readFrom volume id ((1L <<< 32) - 10L) 20)
    check "moved" volume
    check "remounted" (snd (remount disk))

    resize (8L <<< 30)
    extents "grown" volume 4L
    resize (1L <<< 32)
    extents "cut to 4 GiB" volume 3L
    resize (int64 (10 * extent))
    extents "cut at a boundary" volume 2L
    // What is left of a partly cut extent still takes its page.
    resize (int64 (10 * extent - 1))
    extents "cut inside an extent" volume 2L
    resize 1L
    extents "cut to one byte" volume 1L
    extents "remounted cut" (snd (remount disk)) 1L
    resize 0L
    extents "cut to nothing" volume 0L
    resize far
    extents "regrown" volume 0L
    extents "remounted hole" (snd (remount disk)) 0L

/// Revoke after each device read in turn: no read may then report success,
/// even when the last page it needed did arrive.
let revocation () =
    let disk, volume = fresh ()
    // Enough long names that a lookup reads a leaf below the root page.
    for i in 1 .. 40 do put volume (String('n', 253) + sprintf "%02d" i) [| 1uy |]
    put volume "doc" (pattern 1 9000)
    same "long names" 41 (List.length (tree volume))
    let check what (read: unit -> VfsScope.ScopeResult<unit>) =
        let mutable reads = 1
        let mutable finished = false
        while not finished do
            disk.RevokeAfterReads <- reads
            let result = read ()
            if disk.Live then
                ok what result
                finished <- true
            else
                expect (sprintf "%s revoked after read %d" what reads) VfsScope.Revoked result
                disk.Live <- true
                reads <- reads + 1
        disk.RevokeAfterReads <- 0
        same (what + " takes several reads") true (reads > 2)
    let ignoring (result: VfsScope.ScopeResult<'a>) : VfsScope.ScopeResult<unit> =
        match result with
        | VfsScope.Ok _ -> VfsScope.Ok ()
        | VfsScope.Err e -> VfsScope.Err e
    check "stat" (fun () -> ignoring (CowFs.stat volume (at "doc")))
    check "list" (fun () -> ignoring (CowFs.list volume [||]))
    check "read" (fun () -> ignoring (CowFs.readFile volume (at "doc")))
    check "range read" (fun () -> ignoring (CowFs.readRange volume (at "doc") 5000L 10))

// ---- Named roots ----

let readOnly what volume path =
    let before = tree volume
    expect (what + " write") VfsScope.Denied (CowFs.writeFile volume (at path) [| 1uy |])
    expect (what + " range write") VfsScope.Denied (CowFs.writeRange volume (at path) 0L [| 1uy |])
    expect (what + " truncate") VfsScope.Denied (CowFs.truncate volume (at path) 0L)
    expect (what + " mkdir") VfsScope.Denied (CowFs.mkdir volume (at "new"))
    expect (what + " unlink") VfsScope.Denied (CowFs.unlink volume (at path))
    expect (what + " rename") VfsScope.Denied (CowFs.rename volume (at path) (at "new"))
    expect (what + " replace") VfsScope.Denied (CowFs.replace volume (at path) (at "new"))
    same (what + " unchanged") before (tree volume)

let roots () =
    let disk, primary = fresh ()
    let snapName, branchName, forkName = ascii "snap", [| 98uy; 0uy; 255uy |], ascii "fork"
    let original = pattern 1 20000
    put primary "doc" original
    put primary "gone" (ascii "kept by snapshot")
    let snap = CowFs.snapshot primary snapName |> ok "snapshot"
    let branch = CowFs.clone primary branchName |> ok "clone"
    let fork = CowFs.clone snap forkName |> ok "clone snapshot"
    expect "duplicate root" VfsScope.AlreadyExists (CowFs.clone primary snapName)

    let edited seed =
        let data = Array.copy original
        Array.blit (pattern seed 5000) 0 data 3000 5000
        data
    for volume, seed in [ primary, 20; branch, 30; fork, 40 ] do patch volume "doc" 3000L (pattern seed 5000)
    CowFs.unlink primary (at "gone") |> ok "unlink in primary"
    let gone = "gone", Some (ascii "kept by snapshot")
    let checkAll primary snap branch fork =
        same "primary" [ "doc", Some (edited 20) ] (tree primary)
        same "snapshot" [ "doc", Some original; gone ] (tree snap)
        same "branch" [ "doc", Some (edited 30); gone ] (tree branch)
        same "fork" [ "doc", Some (edited 40); gone ] (tree fork)
    checkAll primary snap branch fork
    readOnly "snapshot" snap "doc"

    let disk, primary = remount disk
    let openRoot name = CowFs.openRoot primary name |> ok "open root"
    let snap, branch, fork = openRoot snapName, openRoot branchName, openRoot forkName
    checkAll primary snap branch fork
    readOnly "remounted snapshot" snap "doc"
    let kind name =
        CowFs.listRoots primary |> ok "list roots" |> Array.tryFind (fun (n, _) -> n = name) |> Option.map snd
    same "all roots listed" true (List.forall (fun n -> (kind n).IsSome) [ snapName; branchName; forkName ])
    same "branches share a kind" (kind branchName) (kind forkName)
    same "snapshots are distinguished" false (kind snapName = kind branchName)

    // Closing a view affects neither another view of the root nor the primary.
    let view = openRoot forkName
    CowFs.close view
    expect "closed view" VfsScope.Revoked (CowFs.readFile view (at "doc"))
    checkAll primary snap branch fork

    // Neither a drop nor a new root of the same name may revive an old handle.
    let stale what =
        rejected (what + " read") (CowFs.readFile branch (at "doc"))
        rejected (what + " write") (CowFs.writeFile branch (at "doc") [| 1uy |])
    CowFs.dropRoot primary branchName |> ok "drop branch"
    stale "dropped"
    expect "open dropped root" VfsScope.NotFound (CowFs.openRoot primary branchName)
    same "dropped root not listed" None (kind branchName)
    let recreated = CowFs.clone primary branchName |> ok "recreate branch"
    stale "recreated"
    same "recreated data" (tree primary) (tree recreated)
    CowFs.dropRoot primary snapName |> ok "drop snapshot"
    same "clone outlives its snapshot" [ "doc", Some (edited 40); gone ] (tree fork)

    // A read-only device permits reads through every root, and no mutation.
    let sealedDisk = Disk(capacity, disk.Durable, false)
    let readPrimary = mount sealedDisk
    readOnly "read-only primary" readPrimary "doc"
    readOnly "read-only branch" (CowFs.openRoot readPrimary branchName |> ok "read-only root") "doc"
    rejected "read-only snapshot" (CowFs.snapshot readPrimary (ascii "new"))
    rejected "read-only drop" (CowFs.dropRoot readPrimary forkName)
    same "read-only mutations" [||] sealedDisk.Trace

    CowFs.close primary
    for volume in [ primary; fork; recreated ] do
        expect "closed with primary" VfsScope.Revoked (CowFs.stat volume (at "doc"))
    expect "open root through closed primary" VfsScope.Revoked (CowFs.openRoot primary forkName)

    let disk, primary = remount disk
    let fork = CowFs.openRoot primary forkName |> ok "open fork"
    disk.Live <- false
    for volume in [ primary; fork ] do
        expect "revoked read" VfsScope.Revoked (CowFs.readFile volume (at "doc"))
        expect "revoked write" VfsScope.Revoked (CowFs.writeFile volume (at "doc") [| 1uy |])

/// Root names are caller-owned arrays: changing one after a call, or changing
/// a listing, must not retarget a view or alter its rights.
let rootNames () =
    let disk, primary = fresh ()
    put primary "doc" (ascii "base")
    let name = ascii "snap"
    let rename (text: string) = Array.blit (ascii text) 0 name 0 name.Length
    let snap = CowFs.snapshot primary name |> ok "snapshot"
    rename "fork"
    let fork = CowFs.clone primary name |> ok "clone"
    rename "snap"
    put primary "doc" (ascii "primary")
    put fork "doc" (ascii "fork 1")

    let roots = [ ascii "fork", true; ascii "snap", false ]
    let listed volume = CowFs.listRoots volume |> ok "list roots" |> Array.toList
    let check what snap fork (text: string) =
        same (what + " listing") roots (listed primary)
        sameBytes (what + " snapshot") (ascii "base") (get snap "doc")
        sameBytes (what + " fork") (ascii text) (get fork "doc")
        sameBytes (what + " primary") (ascii "primary") (get primary "doc")
        expect (what + " snapshot write") VfsScope.Denied (CowFs.writeFile snap (at "doc") [| 1uy |])
    check "created" snap fork "fork 1"

    // Swap the names in one listing, and the flags in another.
    let names = CowFs.listRoots primary |> ok "list roots"
    Array.blit (ascii "snap") 0 (fst names.[0]) 0 4
    Array.blit (ascii "fork") 0 (fst names.[1]) 0 4
    let flags = CowFs.listRoots primary |> ok "list roots"
    for i = 0 to flags.Length - 1 do flags.[i] <- (fst flags.[i], not (snd flags.[i]))
    check "edited listing" snap fork "fork 1"

    // With no other view open, opening a root must keep its own copy too.
    CowFs.close snap
    CowFs.close fork
    let snap = CowFs.openRoot primary name |> ok "open snapshot"
    rename "fork"
    let fork = CowFs.openRoot primary name |> ok "open fork"
    rename "none"
    put fork "doc" (ascii "fork 2")
    check "opened" snap fork "fork 2"

    // BlockTree bounds the length of a name.
    let longest = Array.create 1024 122uy
    CowFs.snapshot primary longest |> ok "longest name" |> ignore
    CowFs.dropRoot primary longest |> ok "drop longest name"
    for bad in [ [||]; Array.create 1025 122uy ] do
        expect "bad snapshot name" VfsScope.InvalidPath (CowFs.snapshot primary bad)
        expect "bad clone name" VfsScope.InvalidPath (CowFs.clone primary bad)
        expect "bad open name" VfsScope.NotFound (CowFs.openRoot primary bad)
    check "refused names" snap fork "fork 2"

    rename "fork"
    CowFs.dropRoot primary name |> ok "drop fork"
    rename "snap"
    expect "dropped fork" VfsScope.Revoked (CowFs.readFile fork (at "doc"))
    sameBytes "snapshot after drop" (ascii "base") (get snap "doc")
    same "remounted listing" [ ascii "snap", false ] (listed (snd (remount disk)))

// ---- Provider ----

let provider () =
    let disk, volume = fresh ()
    let issue volume =
        VfsScope.issueRootGrant (CowFs.provider volume) 7L "" VfsScope.ReadWrite 1000000L 20 |> ok "grant"
    let grant = issue volume
    VfsScope.mkdir grant "app" |> ok "mkdir"
    VfsScope.write grant "app/f" (pattern 1 9000) |> ok "write"
    let reader = VfsScope.narrow grant 8L "app" VfsScope.ReadOnly 10000L 5 |> ok "read-only grant"
    let writer = VfsScope.narrow grant 9L "app" VfsScope.ReadWrite 10000L 5 |> ok "quota grant"
    same "range writes supported" true (VfsScope.supportsRangeWrites writer)
    sameBytes "scoped range" (Array.sub (pattern 1 9000) 4090 20) (VfsScope.readRange reader "f" 4090L 20 |> ok "read")
    sameBytes "read beyond EOF" [||] (VfsScope.readRange reader "f" 50000L 20 |> ok "read beyond EOF")
    expect "read-only grant" VfsScope.Denied (VfsScope.writeRange reader "f" 0L [| 1uy |])
    expect "escape" VfsScope.InvalidPath (VfsScope.read reader "../app/f")
    expect "sparse growth is charged" VfsScope.QuotaExceeded (VfsScope.writeRange writer "f" 10000L [| 1uy |])
    same "refused growth" 9000L (sizeOf volume "app/f")

    same "range write" 4 (VfsScope.writeRange writer "f" 4094L (ascii "edge") |> ok "range write")
    VfsScope.truncate writer "f" 4098L |> ok "truncate"
    VfsScope.write writer "g" (ascii "old") |> ok "write second"
    expect "no clobber" VfsScope.AlreadyExists (VfsScope.rename writer "f" "g")
    VfsScope.renameReplace writer "f" "g" |> ok "replace"
    VfsScope.rename writer "g" "h" |> ok "rename"
    VfsScope.flush writer |> ok "flush"
    let expected = [ "app", None; "app/h", Some (Array.append (Array.take 4094 (pattern 1 9000)) (ascii "edge")) ]
    same "provider result" expected (tree volume)
    same "durable after flush" expected (tree (snd (remount disk)))

    let snap = CowFs.snapshot volume (ascii "snap") |> ok "snapshot"
    expect "grant cannot widen a snapshot" VfsScope.Denied (VfsScope.write (issue snap) "app/h" [| 1uy |])
    VfsScope.revoke writer
    expect "revoked grant" VfsScope.Revoked (VfsScope.read writer "h")
    VfsScope.read reader "h" |> ok "sibling survives" |> ignore
    CowFs.close volume
    expect "grant on closed volume" VfsScope.Revoked (VfsScope.read reader "h")
    rejected "flush closed volume" (VfsScope.flush grant)

// ---- Power loss ----

let crashes () =
    let disk, volume = fresh ()
    CowFs.mkdir volume (at "dir") |> ok "mkdir"
    put volume "dir/file" (pattern 1 70000)
    put volume "neighbour" (pattern 2 5000)
    let before = tree volume
    CowFs.close volume
    let image = disk.Durable
    // Crosses pages and grows the file, so data and metadata must agree.
    let edit volume = CowFs.writeRange volume (at "dir/file") 60000L (pattern 3 12000)

    let healthy = Disk(capacity, image, true)
    let volume = mount healthy
    let first = healthy.Trace.Length
    same "healthy edit" 12000 (edit volume |> ok "healthy edit")
    let ops = healthy.Trace
    let last = ops.Length - 1
    let after = tree volume
    same "edit is visible" false (before = after)
    same "edit writes" true (Array.exists (fun op -> op <> Flush) (Array.skip first ops))
    same "acknowledgement follows a flush" Flush ops.[last]
    same "acknowledged edit is durable" after (tree (snd (remount healthy)))

    let recoverNew context image =
        let disk = Disk(capacity, image, true)
        let volume = mount disk
        let found = tree volume
        if found <> before && found <> after then failwithf "%s: recovered a mixed state" context
        // The recovered volume must accept and retain further work.
        put volume "probe" (ascii "alive")
        same (context + " after recovery") (found @ [ "probe", Some (ascii "alive") ]) (tree (snd (remount disk)))
        found = after

    let mutable sawOld, sawNew = false, false
    for index in first .. last do
        for applied in [ false; true ] do
            let context = sprintf "%A at mutation %d, applied=%b" ops.[index] index applied
            let disk = Disk(capacity, image, true)
            let volume = mount disk
            disk.FailAt <- (index, applied)
            rejected context (edit volume)
            same (context + " fault reached") true (disk.Trace.Length > index)
            let outcomes = disk.Survivors |> List.map (recoverNew context)
            let mayBeNew = List.contains true outcomes
            sawNew <- sawNew || mayBeNew
            sawOld <- sawOld || List.contains false outcomes
            if index = last && applied then same (context + " is durable") false (List.contains false outcomes)

            // Once the new state may be durable, the handle cannot know which
            // state it holds and must refuse all work, though the device recovered.
            match CowFs.stat volume (at "dir/file") with
            | VfsScope.Ok _ ->
                if mayBeNew || index = last then failwithf "%s: uncertain volume still serves requests" context
                same (context + " kept the old state") before (tree volume)
                edit volume |> ok (context + " retry") |> ignore
                same (context + " retried") after (tree (snd (remount disk)))
            | VfsScope.Err _ ->
                let count = disk.Trace.Length
                rejected (context + " poisoned read") (CowFs.readFile volume (at "neighbour"))
                rejected (context + " poisoned list") (CowFs.list volume [||])
                rejected (context + " poisoned write") (CowFs.writeFile volume (at "neighbour") [| 1uy |])
                rejected (context + " poisoned snapshot") (CowFs.snapshot volume (ascii "late"))
                same (context + " poisoned volume is silent") count disk.Trace.Length
    same "both outcomes exercised" (true, true) (sawOld, sawNew)
    printfn "   %d mutation boundaries" (last - first + 1)

// ---- Encryption ----

let encrypted () =
    let openCrypt seed (disk: Disk) =
        match BlockCrypt.create disk.Device (Array.init 64 (fun i -> byte (i + seed))) with
        | Ok opened -> opened
        | Error e -> failwithf "create cipher: %A" e
    let device what (result: Result<unit, BlockClient.BlockError>) = same what (Ok ()) result
    let disk = Disk(capacity, Map.empty, true)
    let cipher, closeCipher = openCrypt 0 disk
    // Raw zeros decrypt to junk; an unused volume needs encrypted zero slots.
    for slot in 0L .. 1L do device "blank slot" (cipher.Write slot (Array.zeroCreate page))
    device "blank slots" (cipher.Flush ())
    let volume = CowFs.format cipher |> ok "format encrypted"
    let marker = ascii "plaintext-marker-0123456789abcdef"
    let secret = Array.concat (Array.create 400 marker)
    put volume "secret-file-name" secret

    let contains (needle: byte[]) (data: byte[]) = ReadOnlySpan<byte>(data).IndexOf(ReadOnlySpan<byte>(needle)) >= 0
    let raw = disk.Durable |> Map.toArray
    let clear =
        raw |> Array.map (fun (index, _) ->
            let data = Array.zeroCreate page
            device "decrypt" (cipher.Read index data)
            data)
    for needle in [ marker; ascii "secret-file-name" ] do
        same "search finds decrypted text" true (Array.exists (contains needle) clear)
        same "medium holds no plaintext" false (Array.exists (fun (_, data) -> contains needle data) raw)

    closeCipher ()
    expect "closed cipher read" VfsScope.Revoked (CowFs.readFile volume (at "secret-file-name"))
    expect "closed cipher write" VfsScope.Revoked (CowFs.writeFile volume (at "new") [| 1uy |])

    let disk = Disk(capacity, disk.Durable, true)
    let wrong, closeWrong = openCrypt 1 disk
    rejected "wrong key" (CowFs.openVolume wrong)
    closeWrong ()
    let cipher, closeCipher = openCrypt 0 disk
    let volume = CowFs.openVolume cipher |> ok "reopen encrypted"
    sameBytes "recovered secret" secret (get volume "secret-file-name")
    patch volume "secret-file-name" 4000L (pattern 1 200)
    disk.Live <- false
    expect "revoked parent" VfsScope.Revoked (CowFs.readFile volume (at "secret-file-name"))
    closeCipher ()

for name, test in
    [ "ranges", ranges
      "sparse files", sparse
      "truncate", truncation
      "namespace", namespaces
      "stored names", storedNames
      "stream moves", streamMoves
      "stream allocation", allocations
      "read revocation", revocation
      "named roots", roots
      "root names", rootNames
      "provider", provider
      "power loss", crashes
      "encrypted device", encrypted ] do
    test ()
    same (name + ": malformed device transfers") 0 malformedTransfers
    printfn "ok %s" name
printfn "CowFs: PASS"
