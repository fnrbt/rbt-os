// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_cow_sem_storage.fsx
//
// Empty named roots and sparse streams of CowFs, over a RAM disk with a volatile
// cache which counts reads and can fail or lose any write.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"

open System
open System.Text

let equal what expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let sameBytes what (expected: byte[]) (actual: byte[]) =
    equal (what + " length") expected.Length actual.Length
    match Seq.tryFindIndex id (Seq.map2 (<>) expected actual) with
    | Some i -> failwithf "%s: byte %d is %d, expected %d" what i actual.[i] expected.[i]
    | None -> ()

let scoped what (result: VfsScope.ScopeResult<'a>) : 'a =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "%s: %A" what e

let denied what expected (result: VfsScope.ScopeResult<'a>) =
    match result with
    | VfsScope.Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | VfsScope.Err e -> equal what expected e

let good what (result: Result<'a, VfsScope.ScopeError>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: %A" what e

let refused what expected (result: Result<'a, VfsScope.ScopeError>) =
    match result with
    | Ok _ -> failwithf "%s: unexpectedly succeeded" what
    | Error e -> equal what expected e

let u16 (s: string) = Encoding.Unicode.GetBytes s
let ascii (s: string) = Encoding.ASCII.GetBytes s
/// Never zero, so stale data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed) % 255))

let page = 4096
let width = 4056
let wide = int64 width
let huge = Int64.MaxValue

type Disk(image: Map<int64, byte[]>, writable: bool) =
    let mutable durable = image
    let mutable cache = image
    let capacity = 8192L
    member val Reads = 0 with get, set
    /// Writes and flushes still allowed; negative means no limit.
    member val Fuel = -1 with get, set
    member val Steps = 0 with get, set
    member val Live = true with get, set
    member _.Durable = durable
    member _.Cache = cache
    member private d.Step () : Result<unit, BlockClient.BlockError> =
        d.Steps <- d.Steps + 1
        if d.Fuel = 0 then Error BlockClient.IoError
        else
            if d.Fuel > 0 then d.Fuel <- d.Fuel - 1
            Ok ()
    member d.Device : BlockClient.Device =
        { Capacity = capacity
          BlockSize = page
          Writable = writable
          IsLive = fun () -> d.Live
          Read = fun index data ->
            d.Reads <- d.Reads + 1
            match Map.tryFind index cache with
            | Some block -> Array.blit block 0 data 0 page
            | None -> Array.fill data 0 page 0uy
            Ok ()
          Write = fun index data ->
            match d.Step () with
            | Error e -> Error e
            | Ok () ->
                cache <- Map.add index (Array.copy data) cache
                Ok ()
          Flush = fun () ->
            match d.Step () with
            | Error e -> Error e
            | Ok () ->
                durable <- cache
                Ok () }

let fresh () =
    let disk = Disk(Map.empty, true)
    disk, CowFs.format disk.Device |> scoped "format"

/// Reopening audits the whole tree. Also check that no page leaked meanwhile.
let reopen (disk: Disk) (volume: CowFs.Volume) =
    let before = CowFs.space volume |> good "space before"
    let next = Disk(disk.Durable, true)
    let again = CowFs.openVolume next.Device |> scoped "reopen"
    equal "free pages after a remount" before (CowFs.space again |> good "space after")
    next, again

let read volume body = CowFs.atomic volume false body
let edit volume body = CowFs.atomic volume true body

let create volume name : int64 =
    (edit volume (fun tx -> CowFs.createObject tx CowFs.rootId (u16 name) id false) |> good ("create " + name)).Id
let write volume stream offset data =
    edit volume (fun tx -> CowFs.writeStream tx stream offset data) |> good "write"
let resize volume stream size = edit volume (fun tx -> CowFs.resizeStream tx stream size) |> good "resize"
let load volume stream offset count = read volume (fun tx -> CowFs.readStream tx stream offset count) |> good "read"
let length volume stream = (read volume (fun tx -> CowFs.streamInfo tx stream) |> good "stream info").Length
let tryZero volume stream offset count = edit volume (fun tx -> CowFs.zeroRange tx stream offset count)
let zero volume stream offset count = tryZero volume stream offset count |> good "zero"
let tryRanges volume stream offset count limit = read volume (fun tx -> CowFs.allocatedRanges tx stream offset count limit)
let ranges volume stream offset count limit = tryRanges volume stream offset count limit |> good "ranges"
let allRanges volume stream = ranges volume stream 0L huge 1000
let allocated volume stream =
    let bytes = read volume (fun tx -> CowFs.allocatedBytes tx stream) |> good "allocated bytes"
    equal "allocation agrees" bytes (read volume (fun tx -> CowFs.allocation tx stream) |> good "allocation")
    bytes
let pages n = 4096L * int64 n

let rootNames volume =
    CowFs.listRoots volume |> scoped "roots" |> Array.map (fun (name, writes) -> Encoding.ASCII.GetString name, writes)

// ---- Named roots ----

let emptyRoots () =
    let disk, volume = fresh ()
    CowFs.writeFile volume [| "primary" |] (pattern 1 50000) |> scoped "write primary"
    let _, before = CowFs.space volume |> good "space"
    let name = ascii "empty"
    let root = CowFs.createRoot volume name |> scoped "create root"
    name.[0] <- 0uy // the caller keeps its array
    let _, after = CowFs.space volume |> good "space"
    if before - after > 2L then failwithf "an empty root took %d pages" (before - after)
    equal "listed as writable" [| "empty", true |] (rootNames volume)
    equal "root is empty" 0 (CowFs.list root [||] |> scoped "list").Length

    // Ids start afresh, and neither root sees the edits of the other.
    equal "first id" (CowFs.rootId + 1L) (create root "f")
    write root 2L 0L (pattern 2 9000)
    equal "primary unchanged" [| "primary" |] (CowFs.list volume [||] |> scoped "list" |> Array.map (fun e -> e.Name))
    sameBytes "primary data" (pattern 1 50000) (CowFs.readFile volume [| "primary" |] |> scoped "read")
    CowFs.unlink volume [| "primary" |] |> scoped "unlink"
    sameBytes "root data" (pattern 2 9000) (load root 2L 0L 9000)

    let _, again = reopen disk volume
    let found = CowFs.openRoot again (ascii "empty") |> scoped "open root"
    sameBytes "root data after a remount" (pattern 2 9000) (load found 2L 0L 9000)
    denied "stays taken" VfsScope.AlreadyExists (CowFs.createRoot again (ascii "empty"))

    // Version 2 from the start, even if never edited.
    CowFs.createRoot again (ascii "idle") |> scoped "idle root" |> CowFs.close
    let idle = CowFs.openRoot again (ascii "idle") |> scoped "open idle"
    equal "idle root is empty" 0 (CowFs.list idle [||] |> scoped "list").Length
    equal "idle first id" (CowFs.rootId + 1L) (create idle "g")

let refusedRoots () =
    let disk, volume = fresh ()
    denied "no name" VfsScope.InvalidPath (CowFs.createRoot volume [||])
    denied "long name" VfsScope.InvalidPath (CowFs.createRoot volume (Array.create 1025 65uy))
    let longest = CowFs.createRoot volume (Array.create 1024 65uy) |> scoped "longest name"
    CowFs.dropRoot volume (Array.create 1024 65uy) |> scoped "drop longest"
    denied "dropped view" VfsScope.Revoked (CowFs.list longest [||])

    let root = CowFs.createRoot volume (ascii "a") |> scoped "a"
    let snap = CowFs.snapshot root (ascii "s") |> scoped "s"
    denied "name of a root" VfsScope.AlreadyExists (CowFs.createRoot volume (ascii "a"))
    denied "name of a snapshot" VfsScope.AlreadyExists (CowFs.createRoot volume (ascii "s"))
    denied "a view has no such right" VfsScope.Denied (CowFs.createRoot root (ascii "b"))
    denied "nor a snapshot" VfsScope.Denied (CowFs.createRoot snap (ascii "b"))
    equal "refusals leave no roots" [| "a", true; "s", false |] (rootNames volume)
    // A refusal must also have given up the writer.
    CowFs.mkdir volume [| "d" |] |> scoped "write after refusals"

    // A writer in progress excludes creation, and survives the refusal.
    edit volume (fun _ ->
        denied "busy" VfsScope.BackendError (CowFs.createRoot volume (ascii "b"))
        Ok ())
    |> good "outer transaction"
    CowFs.createRoot volume (ascii "b") |> scoped "b" |> ignore

    let still = CowFs.openVolume (Disk(disk.Durable, false).Device) |> scoped "read-only volume"
    denied "read-only device" VfsScope.Denied (CowFs.createRoot still (ascii "c"))
    disk.Live <- false
    denied "revoked device" VfsScope.Revoked (CowFs.createRoot volume (ascii "c"))
    denied "revoked view" VfsScope.Revoked (CowFs.list root [||])
    disk.Live <- true
    CowFs.close volume
    denied "closed volume" VfsScope.Revoked (CowFs.createRoot volume (ascii "c"))
    denied "view of a closed volume" VfsScope.Revoked (CowFs.list root [||])

let derivedRoots () =
    let disk, volume = fresh ()
    let root = CowFs.createRoot volume (ascii "base") |> scoped "base"
    let f = create root "f"
    write root f 0L (pattern 1 (4 * width))
    let snap = CowFs.snapshot root (ascii "snap") |> scoped "snap"
    let copy = CowFs.clone root (ascii "copy") |> scoped "copy"

    // Punching shared extents affects only the root it is done in.
    zero root f wide (2L * wide)
    zero copy f 0L 10L
    let whole = [| 0L, 4L * wide |], false
    equal "base ranges" ([| 0L, wide; 3L * wide, wide |], false) (allRanges root f)
    equal "snapshot ranges" whole (allRanges snap f)
    equal "clone ranges" whole (allRanges copy f)
    sameBytes "snapshot data" (pattern 1 (4 * width)) (load snap f 0L (4 * width))
    refused "snapshot is immutable" VfsScope.Denied (tryZero snap f 0L 1L)
    refused "read transaction" VfsScope.Denied (read root (fun tx -> CowFs.zeroRange tx f 0L 1L))

    // An old view never binds to a new root of the same name.
    CowFs.dropRoot volume (ascii "base") |> scoped "drop"
    let next = CowFs.createRoot volume (ascii "base") |> scoped "base again"
    denied "old view" VfsScope.Revoked (CowFs.list root [||])
    refused "old view zero" VfsScope.Revoked (tryZero root f 0L 1L)
    equal "new root is empty" 0 (CowFs.list next [||] |> scoped "list").Length
    sameBytes "snapshot outlives its source" (pattern 1 (4 * width)) (load snap f 0L (4 * width))

    for name in [ "base"; "copy"; "snap" ] do CowFs.dropRoot volume (ascii name) |> scoped name
    reopen disk volume |> ignore

/// Stop at every write and flush of a creation. The root is there completely or
/// not at all, whether or not the volatile cache survives.
let interruptedRoots () =
    let disk, volume = fresh ()
    CowFs.writeFile volume [| "f" |] (pattern 3 9000) |> scoped "write"
    let image = disk.Durable
    let probe = Disk(image, true)
    let mounted = CowFs.openVolume probe.Device |> scoped "probe"
    let from = probe.Steps
    CowFs.createRoot mounted (ascii "r") |> scoped "probe root" |> ignore
    let steps = probe.Steps - from
    if steps < 4 then failwithf "only %d steps" steps
    let mutable absent = 0
    for fuel = 0 to steps do
        let victim = Disk(image, true)
        let target = CowFs.openVolume victim.Device |> scoped "victim"
        victim.Fuel <- fuel
        let result = CowFs.createRoot target (ascii "r")
        equal (sprintf "success with %d steps" fuel) (fuel = steps) (match result with VfsScope.Ok _ -> true | _ -> false)
        for survivor in [ victim.Durable; victim.Cache ] do
            let after = CowFs.openVolume (Disk(survivor, true).Device) |> scoped "after"
            sameBytes "primary survives" (pattern 3 9000) (CowFs.readFile after [| "f" |] |> scoped "read")
            match rootNames after with
            | [||] ->
                absent <- absent + 1
                if fuel = steps then failwith "a created root was lost"
                CowFs.createRoot after (ascii "r") |> scoped "retry" |> ignore
            | found ->
                equal "roots" [| "r", true |] found
                let root = CowFs.openRoot after (ascii "r") |> scoped "open"
                equal "complete" (CowFs.rootId + 1L) (create root "x")
    if absent = 0 then failwith "no interruption was exercised"

// ---- Sparse streams ----

let punching () =
    let disk, volume = fresh ()
    let f = create volume "f"
    let size = 5 * width + 100
    let model = pattern 4 size
    write volume f 0L model
    let check what =
        equal (what + " length") (int64 size) (length volume f)
        sameBytes what model (load volume f 0L size)
    let punch what offset count =
        zero volume f (int64 offset) (int64 count)
        for i = offset to min size (offset + count) - 1 do model.[i] <- 0uy
        check what
    equal "dense" ([| 0L, int64 size |], false) (allRanges volume f)
    equal "dense pages" (pages 6) (allocated volume f)

    punch "inside one extent" 10 20
    punch "nothing" 50 0
    punch "across a boundary" (width - 5) 10
    equal "partial extents stay" (pages 6) (allocated volume f)
    punch "one whole extent" (2 * width) width
    equal "one hole" ([| 0L, 2L * wide; 3L * wide, 2L * wide + 100L |], false) (allRanges volume f)
    // Two halves of an extent free it together.
    punch "first half" (3 * width) 2000
    punch "second half" (3 * width + 2000) (width - 2000)
    equal "halves" ([| 0L, 2L * wide; 4L * wide, wide + 100L |], false) (allRanges volume f)
    punch "unaligned over whole extents" 100 (4 * width + 100)
    equal "unaligned" ([| 0L, wide; 4L * wide, wide + 100L |], false) (allRanges volume f)
    punch "again, now only holes" 100 (4 * width + 100)
    zero volume f (int64 size) 1L
    zero volume f huge huge
    check "beyond the end"
    punch "past the end" (5 * width) 1000000
    equal "tail freed" ([| 0L, wide; 4L * wide, wide |], false) (allRanges volume f)
    zero volume f 1L huge
    Array.fill model 1 (size - 1) 0uy
    check "clipped without overflow"
    equal "one byte left" (pages 1) (allocated volume f)
    zero volume f 0L (int64 size)
    model.[0] <- 0uy
    check "all"
    equal "nothing left" (([||] : (int64 * int64)[]), false) (allRanges volume f)
    equal "no pages left" 0L (allocated volume f)

    // Growth after a punch exposes nothing, and a hole can be filled again.
    write volume f 7L [| 9uy |]
    model.[7] <- 9uy
    check "refilled"
    let _, again = reopen disk volume
    sameBytes "after a remount" model (load again f 0L size)

let randomEdits () =
    let disk, volume = fresh ()
    let f = create volume "f"
    let random = Random 12345
    let model : byte[] = Array.zeroCreate (12 * width)
    let mutable size = 0
    for step = 1 to 400 do
        let offset = random.Next (11 * width)
        let count = random.Next (if random.Next 2 = 0 then 300 else 3 * width)
        match random.Next 5 with
        | 0 | 1 ->
            let data = pattern step (min count (model.Length - offset))
            write volume f (int64 offset) data
            Array.blit data 0 model offset data.Length
            if data.Length > 0 then size <- max size (offset + data.Length)
        | 2 | 3 ->
            zero volume f (int64 offset) (int64 count)
            Array.fill model offset (min count (model.Length - offset)) 0uy
        | _ ->
            resize volume f (int64 offset)
            size <- offset
            Array.fill model size (model.Length - size) 0uy
        equal "size" (int64 size) (length volume f)
        sameBytes (sprintf "step %d" step) (Array.sub model 0 size) (load volume f 0L model.Length)
        let found, more = allRanges volume f
        equal "complete" false more
        let covered : bool[] = Array.zeroCreate model.Length
        let mutable last = -1L
        for start, count in found do
            if start <= last || count <= 0L || start + count > int64 size then failwithf "step %d: bad ranges %A" step found
            last <- start + count
            Array.fill covered (int start) (int count) true
        for i = 0 to size - 1 do
            if model.[i] <> 0uy && not covered.[i] then failwithf "step %d: byte %d is not covered" step i
        // Any window gives the same coverage, clipped.
        let from, count = random.Next model.Length, 1 + random.Next model.Length
        let window, _ = ranges volume f (int64 from) (int64 count) 1000
        let seen : bool[] = Array.zeroCreate model.Length
        for start, n in window do Array.fill seen (int start) (int n) true
        for i = 0 to model.Length - 1 do
            equal "window" (covered.[i] && i >= from && i < from + count) seen.[i]
    reopen disk volume |> ignore

let rangeQueries () =
    let _, volume = fresh ()
    let f = create volume "f"
    equal "empty file" (([||] : (int64 * int64)[]), false) (allRanges volume f)
    // Extents 0 and 1, 3, and 5, each barely used.
    for n in [ 0L; 1L; 3L; 5L ] do write volume f (n * wide + 10L) [| 1uy |]
    let size = 5L * wide + 11L
    let a, b, c = (0L, 2L * wide), (3L * wide, wide), (5L * wide, 11L)
    equal "joined and clipped to the end" ([| a; b; c |], false) (ranges volume f 0L size 3)
    equal "exact limit" ([| a; b; c |], false) (ranges volume f 0L huge 3)
    equal "limited" ([| a; b |], true) (ranges volume f 0L huge 2)
    equal "a joined range counts once" ([| a |], true) (ranges volume f 0L huge 1)
    equal "no room" (([||] : (int64 * int64)[]), true) (ranges volume f 0L huge 0)
    equal "no room, none needed" (([||] : (int64 * int64)[]), false) (ranges volume f (2L * wide) wide 0)
    equal "limit within the query" ([| a |], false) (ranges volume f 0L (3L * wide) 1)
    equal "clipped to the query" ([| 5L, wide |], false) (ranges volume f 5L wide 9)
    equal "one byte" ([| 3L * wide, 1L |], false) (ranges volume f (2L * wide) (wide + 1L) 9)
    equal "inside a hole" (([||] : (int64 * int64)[]), false) (ranges volume f (2L * wide + 1L) 5L 9)
    equal "no length" (([||] : (int64 * int64)[]), false) (ranges volume f 0L 0L 9)
    equal "at the end" (([||] : (int64 * int64)[]), false) (ranges volume f size huge 9)
    equal "far beyond" (([||] : (int64 * int64)[]), false) (ranges volume f huge huge 9)
    equal "pages" (pages 4) (allocated volume f)

let badInputs () =
    let _, volume = fresh ()
    let f = create volume "f"
    write volume f 0L (pattern 5 100)
    let bad = VfsScope.BackendError
    for offset, count in [ -1L, 1L; 0L, -1L; Int64.MinValue, Int64.MinValue; huge, -1L ] do
        refused "zero" bad (tryZero volume f offset count)
        refused "ranges" bad (tryRanges volume f offset count 1)
    refused "negative limit" bad (tryRanges volume f 0L 1L -1)
    for stream, expected in
        [ (CowFs.rootId, VfsScope.IsDirectory)
          (999L, VfsScope.NotFound)
          (0L, VfsScope.NotFound)
          (Int64.MinValue, VfsScope.NotFound)
          (huge, VfsScope.NotFound) ] do
        refused "zero stream" expected (tryZero volume stream 0L 1L)
        refused "ranges stream" expected (tryRanges volume stream 0L 1L 1)
        refused "bytes stream" expected (read volume (fun tx -> CowFs.allocatedBytes tx stream))
    sameBytes "untouched" (pattern 5 100) (load volume f 0L 100)
    // An error of the callback takes the punch back.
    refused "rolled back" VfsScope.Denied (edit volume (fun tx ->
        CowFs.zeroRange tx f 0L 100L |> good "zero"
        equal "seen inside" 0L (CowFs.allocatedBytes tx f |> good "bytes")
        (Error VfsScope.Denied : Result<unit, VfsScope.ScopeError>)))
    sameBytes "restored" (pattern 5 100) (load volume f 0L 100)

let hugeStreams () =
    let disk, volume = fresh ()
    let f = create volume "f"
    let other = create volume "other"
    write volume other 0L (pattern 9 (2 * width))
    let four = 0x100000000L
    let near = huge - 10L
    write volume f 0L [| 1uy |]
    write volume f (four - 1L) [| 2uy; 3uy |]
    write volume f near (pattern 6 10)
    equal "largest length" huge (length volume f)
    let tail = near / wide * wide
    let middle = (four - 1L) / wide * wide
    // Whether the bytes around 4 GB share an extent depends on its width.
    let middleEnd = (four / wide + 1L) * wide
    let expected = [| 0L, wide; middle, middleEnd - middle; tail, huge - tail |]
    equal "huge ranges" (expected, false) (ranges volume f 0L huge 3)
    equal "huge last range" ([| near, 10L |], false) (ranges volume f near huge 3)
    equal "huge last byte" ([| huge - 1L, 1L |], false) (ranges volume f (huge - 1L) 1L 3)

    // Holes cost nothing: a query reads a few pages, not the range.
    disk.Reads <- 0
    ranges volume f 0L huge 9 |> ignore
    allocated volume f |> ignore
    if disk.Reads > 40 then failwithf "a sparse query took %d reads" disk.Reads

    zero volume f four huge
    equal "still largest" huge (length volume f)
    equal "below 4 GB kept" [| 2uy; 0uy |] (load volume f (four - 1L) 2)
    equal "tail zero" (Array.zeroCreate<byte> 10) (load volume f near 100)
    write volume f (huge - 1L) [| 7uy |]
    zero volume f 0L (huge - 1L)
    equal "only the last byte" [| 0uy; 7uy |] (load volume f (huge - 2L) 5)
    equal "one extent" ([| tail, huge - tail |], false) (allRanges volume f)
    zero volume f 0L huge
    equal "empty" 0L (allocated volume f)
    equal "length kept" huge (length volume f)
    sameBytes "neighbour stream" (pattern 9 (2 * width)) (load volume other 0L (2 * width))
    reopen disk volume |> ignore

/// Queries and whole-extent punches must not read the data of a dense stream.
let denseCosts () =
    let disk, volume = fresh ()
    let count = 1000
    let f = create volume "f"
    write volume f 0L (pattern 7 (count * width))
    disk.Reads <- 0
    equal "dense range" ([| 0L, int64 count * wide |], false) (allRanges volume f)
    equal "dense pages" (pages count) (allocated volume f)
    if disk.Reads > count / 5 then failwithf "queries of %d extents took %d reads" count disk.Reads
    let _, before = CowFs.space volume |> good "space"
    zero volume f wide (int64 (count - 2) * wide)
    equal "ends left" ([| 0L, wide; int64 (count - 1) * wide, wide |], false) (allRanges volume f)
    let _, after = CowFs.space volume |> good "space"
    if after - before < int64 (count - 2) then failwithf "only %d pages came back" (after - before)
    reopen disk volume |> ignore

let namedStreams () =
    let _, volume = fresh ()
    let f = create volume "f"
    write volume f 0L (pattern 1 width)
    let s = (edit volume (fun tx -> CowFs.createStream tx f (u16 "s") id) |> good "stream").Id
    write volume s 0L (pattern 2 (3 * width))
    zero volume s wide wide
    equal "stream ranges" ([| 0L, wide; 2L * wide, wide |], false) (allRanges volume s)
    equal "stream pages" (pages 2) (allocated volume s)
    equal "default stream" (pages 1) (allocated volume f)
    sameBytes "default data" (pattern 1 width) (load volume f 0L width)

for name, test in
    [ "empty roots", emptyRoots
      "refused roots", refusedRoots
      "derived roots", derivedRoots
      "interrupted roots", interruptedRoots
      "punching", punching
      "random edits", randomEdits
      "range queries", rangeQueries
      "bad inputs", badInputs
      "huge streams", hugeStreams
      "dense costs", denseCosts
      "named streams", namedStreams ] do
    test ()
    printfn "ok %s" name
printfn "CowFs sparse storage: PASS"
