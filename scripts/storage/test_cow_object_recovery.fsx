// Run: dotnet fsi --define:HOST_TEST --exec scripts/storage/test_cow_object_recovery.fsx
// Crash atomicity, retention and space recovery of CowFs object transactions.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs"
#load "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs" "cow_fault_device.fsx"

open System
open System.Text

type Disk = CowFaultDevice.Disk
type Outcome<'a> = Result<'a, VfsScope.ScopeError>

/// Sequences object operations, stopping at the first error.
type Steps() =
    member _.Bind(r: Outcome<'a>, next: 'a -> Outcome<'b>) : Outcome<'b> = Result.bind next r
    member _.Return(value: 'a) : Outcome<'a> = Ok value
    member _.ReturnFrom(r: Outcome<'a>) : Outcome<'a> = r
    member _.Zero() : Outcome<unit> = Ok ()
    member _.Delay(f: unit -> Outcome<'a>) = f
    member _.Run(f: unit -> Outcome<'a>) : Outcome<'a> = f ()
    member _.Combine(first: Outcome<unit>, rest: unit -> Outcome<'a>) : Outcome<'a> = Result.bind rest first
    member _.For(items: seq<'a>, body: 'a -> Outcome<unit>) : Outcome<unit> =
        items |> Seq.fold (fun state item -> Result.bind (fun () -> body item) state) (Ok ())
let steps = Steps()

let must what (result: Outcome<'a>) = match result with Ok v -> v | Error e -> failwithf "%s: unexpected %A" what e
let mount what (disk: Disk) =
    match CowFs.openVolume disk.Device with
    | VfsScope.Ok volume -> volume
    | VfsScope.Err e -> failwithf "%s: open failed: %A" what e
let same what expected actual = if expected <> actual then failwithf "%s: expected %A, got %A" what expected actual

let extent = 4056
let root = 1L
let utf16 (name: string) = Encoding.Unicode.GetBytes name
let exact (name: byte[]) = name
/// Never zero, so lost data cannot pass for a hole.
let pattern seed n = Array.init n (fun i -> byte (1 + (i * 31 + i / 256 * 7 + seed * 13) % 255))

// ---- Oracle: everything reachable from the root, compared exactly ----

type Stream = { Key: int64; Data: byte[] }
/// The default stream is named "". Lists are sorted; duplicates stay visible.
type Node = { IsDir: bool; Links: int; Streams: (string * Stream) list; Meta: (int * byte[]) list; Entries: (string * int64) list }
type State = Map<int64, Node>

let expectState what (want: State) (got: State) =
    if want <> got then
        let digest (data: byte[]) = data.Length, (Convert.ToHexString(Security.Cryptography.SHA256.HashData data)).Substring(0, 8)
        let brief (state: State) =
            [ for KeyValue(id, n) in state ->
                sprintf "%d dir=%b links=%d entries=%A streams=%A meta=%A" id n.IsDir n.Links n.Entries
                    [ for name, s in n.Streams -> name, s.Key, digest s.Data ] [ for tag, data in n.Meta -> tag, digest data ] ]
            |> String.concat "\n  "
        failwithf "%s: wrong state\nexpected\n  %s\ngot\n  %s" what (brief want) (brief got)

let observe volume : State =
    CowFs.atomic volume false (fun tx ->
        let rec walk (state: State) id : State =
            if state.ContainsKey id then state
            else
                let info : CowFs.ObjectInfo = CowFs.info tx id |> must "info"
                same "object id" id info.Id
                let entries : CowFs.Entry[] = if info.Directory then CowFs.entries tx id |> must "entries" else [||]
                for e in entries do same "entry info" (CowFs.info tx e.Info.Id |> must "entry target") e.Info
                if info.Directory then
                    same "directory length" 0L info.Length
                    for name in [ "a"; "b"; "c"; "d"; "a2"; "probe"; "fit"; "big" ] do
                        let listed = entries |> Array.tryFind (fun e -> e.Name = utf16 name) |> Option.map (fun e -> e.Info)
                        let found = CowFs.lookupEntry tx id (utf16 name) exact |> must "lookup"
                        same ("lookup " + name) listed (found |> Option.map (fun e -> e.Info))
                let load key (length: int64) =
                    let data = CowFs.readStream tx key 0L (int length) |> must "read stream"
                    same "stream length" length (int64 data.Length)
                    { Key = key; Data = data }
                let streams =
                    if info.Directory then []
                    else
                        let listed : CowFs.StreamInfo[] = CowFs.streams tx id |> must "streams"
                        let named = [ for s in listed -> Encoding.Unicode.GetString s.Name, s.Id, s.Length ]
                        same "default stream" [ "", id, info.Length ] (named |> List.filter (fun (name, key, _) -> name = "" || key = id))
                        [ for name, key, length in named -> name, load key length ]
                let meta =
                    [ for tag in 1 .. 4 do
                        match CowFs.getMeta tx id tag |> must "metadata" with
                        | Some data -> yield tag, data
                        | None -> () ]
                let node =
                    { IsDir = info.Directory; Links = info.Links; Streams = List.sortBy fst streams; Meta = meta
                      Entries = [ for e in entries -> Encoding.Unicode.GetString e.Name, e.Info.Id ] |> List.sort }
                entries |> Array.fold (fun state e -> walk state e.Info.Id) (Map.add id node state)
        Ok (walk Map.empty root))
    |> must "observe"

// Pure edits of an expected state.
let update id change (state: State) : State = Map.add id (change state.[id]) state
let enter parent name id = update parent (fun n -> { n with Entries = List.sort ((name, id) :: n.Entries) })
let leave parent name = update parent (fun n -> { n with Entries = List.filter (fun (other, _) -> other <> name) n.Entries })
let plusFile name id data state =
    if Map.containsKey id state then failwithf "%s: reused live id %d" name id
    let node = { IsDir = false; Links = 1; Streams = [ "", { Key = id; Data = data } ]; Meta = []; Entries = [] }
    state |> Map.add id node |> enter root name id
let overlay at (bytes: byte[]) (data: byte[]) =
    let result = Array.zeroCreate (max data.Length (at + bytes.Length))
    Array.blit data 0 result 0 data.Length
    Array.blit bytes 0 result at bytes.Length
    result

let opened (image: byte[]) action =
    use disk = new Disk(image, true)
    let volume = mount "open image" disk
    let result = action disk volume
    CowFs.close volume
    result

// ---- Seed: files a and b in the root, c in directory d ----

let blocks = 96
let image, (a, b, c, d), initial =
    use disk = new Disk(Array.zeroCreate (blocks * 4096), true)
    let volume = match CowFs.format disk.Device with VfsScope.Ok v -> v | VfsScope.Err e -> failwithf "format: %A" e
    let ids, state =
        CowFs.atomic volume true (fun tx -> steps {
            let build parent name salt = steps {
                let! file = CowFs.createObject tx parent (utf16 name) exact false
                let! s = CowFs.createStream tx file.Id (utf16 "s") exact
                let! t = CowFs.createStream tx file.Id (utf16 "t") exact
                let streams =
                    [ "", { Key = file.Id; Data = pattern salt (extent + 900) }
                      "s", { Key = s.Id; Data = pattern (salt + 1) (extent + 1200) }
                      "t", { Key = t.Id; Data = pattern (salt + 2) (extent + 800) } ]
                for _, stream in streams do
                    do! CowFs.writeStream tx stream.Key 0L stream.Data
                let meta = [ 1, pattern (salt + 3) 5000; 2, pattern (salt + 4) 40 ]
                for tag, data in meta do
                    do! CowFs.setMeta tx file.Id tag (Some data)
                return file.Id, { IsDir = false; Links = 1; Streams = streams; Meta = meta; Entries = [] } }
            let! dir = CowFs.createObject tx root (utf16 "d") exact true
            let! a, nodeA = build root "a" 1
            let! b, nodeB = build root "b" 11
            let! c, nodeC = build dir.Id "c" 21
            // The contract does not define directory link counts, only that these edits keep them.
            let! top = CowFs.info tx root
            let! sub = CowFs.info tx dir.Id
            let folder links entries = { IsDir = true; Links = links; Streams = []; Meta = []; Entries = entries }
            let state : State =
                Map.ofList [ root, folder top.Links [ "a", a; "b", b; "d", dir.Id ]; dir.Id, folder sub.Links [ "c", c ]
                             a, nodeA; b, nodeB; c, nodeC ]
            return (a, b, c, dir.Id), state })
        |> must "seed"
    CowFs.close volume
    disk.Image(), ids, state

let keysOf id = [ for _, s in initial.[id].Streams -> s.Key ]
let stream id name = initial.[id].Streams |> List.find (fun (n, _) -> n = name) |> snd
let unlinked = initial |> leave root "a" |> Map.remove a

/// The object, or stream, no longer exists under its id.
let gone what volume key =
    let absent kind (result: Outcome<unit>) = same (sprintf "%s: %s %d" what kind key) (Error VfsScope.NotFound) result
    absent "stream" (CowFs.atomic volume false (fun tx -> CowFs.readStream tx key 0L 1 |> Result.map ignore))
    if initial.ContainsKey key then absent "object" (CowFs.atomic volume false (fun tx -> CowFs.info tx key |> Result.map ignore))

let create what volume name data =
    CowFs.atomic volume true (fun tx -> steps {
        let! file = CowFs.createObject tx root (utf16 name) exact false
        do! CowFs.writeStream tx file.Id 0L data
        return file.Id })
    |> must (what + ": create " + name)
let unlink what volume name = CowFs.atomic volume true (fun tx -> CowFs.unlinkEntry tx root (utf16 name) exact) |> must (what + ": unlink " + name)

// ---- Fault sweeps ----

/// Fail every write and flush of one transaction. Recovery must find exactly
/// the old or new state, accept work, and in the new state reclaim `dead` ids.
let sweep what setup change (after: unit -> State) dead =
    let prepare (disk: Disk) =
        let volume = mount what disk
        setup volume
        fun () ->
            match CowFs.atomic volume true change with
            | Ok () -> true
            | Error e when not disk.Hit -> failwithf "%s: failed without a fault: %A" what e
            | Error _ -> false // The injected fault; the sweep requires this failure.
    let check mustBeNew (disk: Disk) =
        let volume = mount what disk
        let found, next = observe volume, after ()
        if mustBeNew || found <> initial then expectState what next found
        let data = pattern 90 (extent + 77)
        let probe = create what volume "probe" data
        CowFs.close volume
        opened (disk.Image()) (fun _ volume ->
            expectState (what + ": after recovery") (plusFile "probe" probe data found) (observe volume)
            if found = next then for key in dead do gone what volume key)
    CowFaultDevice.sweep what image prepare check

let hardlink () =
    let after = initial |> enter d "a2" a |> update a (fun n -> { n with Links = 2 })
    sweep "hardlink" ignore (fun tx -> CowFs.linkObject tx a d (utf16 "a2") exact false) (fun () -> after) []

let renameOver () =
    let after = initial |> leave root "a" |> leave d "c" |> enter d "c" a |> Map.remove c
    sweep "rename over" ignore (fun tx -> CowFs.moveEntry tx root (utf16 "a") d (utf16 "c") exact true) (fun () -> after) (keysOf c)

let manyStreams () =
    let edge, tail, fresh, whole = pattern 40 40, pattern 41 5000, pattern 42 (extent + 850), pattern 43 (2 * extent + 900)
    let s, t, bs = stream a "s", stream a "t", stream b "s"
    let large, small, other = pattern 44 9000, pattern 45 30, pattern 46 6000
    let added = ref 0L
    let change tx = steps {
        do! CowFs.writeStream tx a (int64 (extent - 20)) edge
        do! CowFs.writeStream tx s.Key (int64 s.Data.Length) tail
        do! CowFs.resizeStream tx t.Key (int64 (extent - 7))
        let! n = CowFs.createStream tx a (utf16 "n") exact
        added.Value <- n.Id
        do! CowFs.writeStream tx n.Id 0L fresh
        do! CowFs.setMeta tx a 1 (Some large)
        do! CowFs.setMeta tx a 2 None
        do! CowFs.setMeta tx a 3 (Some small)
        do! CowFs.writeStream tx b 0L whole
        do! CowFs.unlinkStream tx b (utf16 "s") exact
        do! CowFs.setMeta tx b 1 (Some other) }
    let after () =
        let streamsA =
            [ "", { Key = a; Data = overlay (extent - 20) edge (stream a "").Data }; "n", { Key = added.Value; Data = fresh }
              "s", { s with Data = Array.append s.Data tail }; "t", { t with Data = Array.take (extent - 7) t.Data } ]
        initial
        |> update a (fun n -> { n with Streams = streamsA; Meta = [ 1, large; 3, small ] })
        |> update b (fun n -> { n with Streams = [ "", { Key = b; Data = whole }; "t", stream b "t" ]; Meta = [ 1, other; n.Meta.[1] ] })
    sweep "streams and metadata" ignore change after [ bs.Key ]

let retain volume = for key in [ a; (stream a "s").Key ] do CowFs.retain volume key

let retainedUnlink () =
    sweep "retained unlink" retain (fun tx -> CowFs.unlinkEntry tx root (utf16 "a") exact) (fun () -> unlinked) (keysOf a)

/// Fail every write and flush of the mount that reaps a crashed holder's orphan.
let orphanCleanup () =
    let what = "orphan cleanup"
    // Snapshot while still retained: the holder never releases.
    let crashed =
        opened image (fun disk volume ->
            retain volume
            unlink what volume "a"
            disk.Image())
    let reaped volume = for key in keysOf a do gone what volume key
    let prepare (disk: Disk) () =
        match CowFs.openVolume disk.Device with
        | VfsScope.Ok volume ->
            reaped volume // Before any second mount could hide a leftover.
            true
        | VfsScope.Err e when not disk.Hit -> failwithf "%s: failed without a fault: %A" what e
        | VfsScope.Err _ -> false
    let check _ (disk: Disk) =
        let volume = mount what disk
        reaped volume
        expectState what unlinked (observe volume)
    CowFaultDevice.sweep what crashed prepare check

// ---- Retention, capacity and abort without faults ----

let retention () =
    let named = stream a "s"
    for fileFirst in [ true; false ] do
        let what = sprintf "retention, file released first=%b" fileFirst
        let release volume key = CowFs.release volume key |> must (what + ": release")
        opened image (fun disk volume ->
            let readStreams (streams: Stream list) =
                CowFs.atomic volume false (fun tx -> steps {
                    for s in streams do
                        let! data = CowFs.readStream tx s.Key 0L s.Data.Length
                        same (what + ": stream data") s.Data data })
                |> must (what + ": read stream")
            let readFile () =
                let info, meta =
                    CowFs.atomic volume false (fun tx -> steps {
                        let! info = CowFs.info tx a
                        let! meta = CowFs.getMeta tx a 1
                        return info, meta })
                    |> must (what + ": read orphan")
                same (what + ": orphan") (a, false, 0, int64 (stream a "").Data.Length) (info.Id, info.Directory, info.Links, info.Length)
                same (what + ": orphan metadata") (Some (snd initial.[a].Meta.[0])) meta
                readStreams (List.map snd initial.[a].Streams)
            retain volume
            unlink what volume "a"
            expectState what unlinked (observe volume)
            readFile ()
            release volume (if fileFirst then a else named.Key)
            if fileFirst then readStreams [ named ] else readFile ()
            release volume (if fileFirst then named.Key else a)
            for key in keysOf a do gone what volume key
            opened (disk.Image()) (fun _ again ->
                expectState (what + ": remounted") unlinked (observe again)
                for key in keysOf a do gone (what + ": remounted") again key))

let capacity () =
    let big, fit = pattern 60 (40 * extent), pattern 61 (20 * extent)
    let refused =
        opened image (fun disk volume ->
            for _ in 1 .. 3 do
                CowFs.atomic volume true (fun tx -> steps {
                    let! file = CowFs.createObject tx root (utf16 "big") exact false
                    for key in [ a; (stream a "s").Key; file.Id ] do
                        do! CowFs.writeStream tx key 0L big
                    for id in [ a; file.Id ] do
                        do! CowFs.setMeta tx id 1 (Some (pattern 62 9000)) })
                |> same "exhausted device" (Error VfsScope.QuotaExceeded)
                expectState "refused transaction" initial (observe volume)
            disk.Image())
    // Each run of cycles writes more than the device holds, so any leak exhausts it.
    // Abandoned orphans are never released: only a remount can reclaim them.
    let session image (mode, cycles) =
        opened image (fun disk volume ->
            expectState (mode + ": opened") initial (observe volume)
            for _ in 1 .. cycles do
                let id = create mode volume "fit" fit
                expectState (mode + ": written") (plusFile "fit" id fit initial) (observe volume)
                if mode <> "plain" then CowFs.retain volume id
                unlink mode volume "fit"
                if mode = "released" then CowFs.release volume id |> must "release fit"
                expectState (mode + ": unlinked") initial (observe volume)
            disk.Image())
    let final = List.fold session refused ([ "plain", 6; "released", 6 ] @ List.replicate 6 ("abandoned", 1))
    opened final (fun disk volume ->
        let id = create "final" volume "fit" fit
        opened (disk.Image()) (fun _ again -> expectState "final remount" (plusFile "fit" id fit initial) (observe again)))

let abort () =
    let data = pattern 70 (20 * extent)
    opened image (fun disk volume ->
        for _ in 1 .. 6 do
            let staged = ref 0L
            CowFs.atomic volume true (fun tx -> steps {
                let! file = CowFs.createObject tx root (utf16 "big") exact false
                staged.Value <- file.Id
                do! CowFs.writeStream tx file.Id 0L data
                do! CowFs.writeStream tx a 0L data
                do! CowFs.resizeStream tx (stream a "s").Key 1L
                do! CowFs.setMeta tx a 1 (Some (pattern 71 9000))
                do! CowFs.moveEntry tx root (utf16 "a") d (utf16 "c") exact true
                let! seen = CowFs.readStream tx file.Id 0L data.Length
                same "staged data" data seen
                return! (Error VfsScope.EntryLimitExceeded : Outcome<unit>) })
            |> same "aborted transaction" (Error VfsScope.EntryLimitExceeded)
            expectState "aborted" initial (observe volume)
            gone "aborted" volume staged.Value
        opened (disk.Image()) (fun _ again -> expectState "aborted: remounted" initial (observe again))
        // Six leaked transactions would leave no room for this one.
        let large = pattern 72 (40 * extent)
        let id = create "after aborts" volume "fit" large
        opened (disk.Image()) (fun _ again -> expectState "after aborts" (plusFile "fit" id large initial) (observe again)))

opened image (fun _ volume -> expectState "seed" initial (observe volume))
for name, test in
    [ "hardlink", hardlink; "rename over a file", renameOver; "streams and metadata", manyStreams
      "retained unlink", retainedUnlink; "orphan cleanup", orphanCleanup; "retention", retention; "capacity", capacity; "abort", abort ] do
    test ()
    printfn "ok %s" name
printfn "CowFs object recovery: PASS"
