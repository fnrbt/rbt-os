// dotnet fsi -d:HOST_TEST scripts/test_block_tree.fsx
#load "test_shm_block_cap.fsx"
#load "../lib/storage/BlockClient.fs"
#load "../lib/storage/block_tree.fs"
#load "../services/storage/DatabaseAdapter.fs"

open System
open BlockTree

let format cap = DatabaseAdapter.withCap BlockTree.format cap
let openVolume cap = DatabaseAdapter.withCap BlockTree.openVolume cap

let ok = function
    | Ok x -> x
    | Error e -> failwithf "unexpected BlockTree error: %A" e

let expect name want = function
    | Error e when e = want -> ()
    | Error e -> failwithf "%s: expected %A, got %A" name want e
    | Ok _ -> failwithf "%s: expected %A, got success" name want

let block r = Test_shm_block_cap.expectBlkOk "BlockTree device" r
let bytes = Test_shm_block_cap.makeBytes
let page = 4096
let memory n = BlockCap.createMemory n page BlockCap.fullRights |> block
let read db = beginRead db |> ok
let write db = beginWrite db |> ok
let change db action =
    let tx = write db
    action tx
    commit tx |> ok

// A list, unlike an array, compares lexicographically even for differing lengths.
type Model = Map<byte list, byte[]>
let setRow key value (m: Model) = Map.add (Array.toList key) value m
let checkRange tx lower upper limit (m: Model) =
    let lo = Array.toList lower
    let hi = Option.map Array.toList upper
    let expected =
        m |> Map.toSeq
        |> Seq.filter (fun (k, _) -> k >= lo && Option.forall (fun endKey -> k < endKey) hi)
        |> Seq.truncate limit |> Seq.toArray
    let mutable count = 0
    scan tx lower upper (fun k v ->
        if count >= expected.Length then failwithf "scan returned extra row %A" k
        let key, value = expected.[count]
        if Array.toList k <> key || v <> value then failwithf "scan mismatch at row %d" count
        count <- count + 1
        count < limit) |> ok
    if count <> expected.Length then failwithf "scan returned %d of %d rows" count expected.Length

let checkRows tx m = checkRange tx [||] None System.Int32.MaxValue m
let checkDb db m =
    let tx = read db
    checkRows tx m
    finish tx

// Primary rows, plus every named root with its writability and rows.
type State = Model * Map<byte list, bool * Model>
let primary rows : State = rows, Map.empty
let withRoot name writable rows ((main, roots): State) : State =
    main, Map.add (Array.toList name) (writable, rows) roots
let withoutRoot name ((main, roots): State) : State = main, Map.remove (Array.toList name) roots
let checkState db ((main, roots): State) =
    checkDb db main
    let listed = listRoots db |> ok |> Array.map (fun (name, writable) -> Array.toList name, writable) |> Array.sort
    let expected = roots |> Map.toArray |> Array.map (fun (name, (writable, _)) -> name, writable)
    if listed <> expected then failwithf "wrong roots: expected %A, got %A" expected listed
    for KeyValue(name, (_, rows)) in roots do
        let tx = beginReadRoot db (List.toArray name) |> ok
        checkRows tx rows
        finish tx

let transact start mutate db =
    start db |> Result.bind (fun tx ->
        let result = mutate tx |> Result.bind (fun () -> commit tx)
        finish tx
        result)
let onRoot name mutate = transact (fun db -> beginWriteRoot db name) mutate

let checkGet tx key want =
    if (get tx key |> ok) <> want then failwithf "wrong value for key %A" key

// Writes update the controller cache, not necessarily stable storage. Failed
// operations may leave nothing, a torn page, or all bytes despite losing the ACK.
type Op = Write of int | Flush
type Failure = Drop | Tear | LostAck
let blank n = Array.init n (fun _ -> Array.zeroCreate<byte> page)

type Disk(image: byte[][], fault: (int * Failure) option, badRead: int option) =
    // Each write replaces a whole immutable page, so images can share pages.
    let stable = Array.copy image
    let cache = Array.copy image
    let trace = ResizeArray<Op>()
    let pending = ResizeArray<int>()
    let reads = System.Collections.Generic.HashSet<int>()
    let outcome op =
        trace.Add op
        match fault with
        | Some (i, failure) when i = trace.Count -> Some failure
        | _ -> None
    let tear i =
        // Split inside the changed region, even for short superblock headers.
        let old = stable.[i]
        let fresh = cache.[i]
        let mutable first = 0
        let mutable last = page - 1
        while first < page && fresh.[first] = old.[first] do first <- first + 1
        while last > first && fresh.[last] = old.[last] do last <- last - 1
        let torn = Array.copy old
        Array.blit fresh 0 torn 0 ((first + last) / 2 + 1)
        stable.[i] <- torn
    let backend: BlockCap.BlockBackend = {
        BlockSize = page
        TotalBlocks = int64 image.Length
        ReadBlock = fun lba dst off ->
            let i = int lba
            reads.Add i |> ignore
            if badRead = Some i then false
            else
                Array.blit cache.[i] 0 dst off page
                true
        WriteBlock = fun lba src off ->
            let i = int lba
            match outcome (Write i) with
            | Some Drop -> false
            | mode ->
                cache.[i] <- Array.sub src off page
                match mode with
                | Some Tear -> tear i; false
                | Some LostAck -> stable.[i] <- cache.[i]; false
                | _ -> pending.Add i; true
        Flush = fun () ->
            let mode = outcome Flush
            match mode with
            | Some Drop -> ()
            | Some Tear when pending.Count > 0 ->
                for j = 0 to pending.Count - 2 do
                    let i = pending.[j]
                    stable.[i] <- cache.[i]
                tear pending.[pending.Count - 1]
            | _ -> for i in pending do stable.[i] <- cache.[i]
            pending.Clear()
            mode.IsNone
    }
    member _.Cap = BlockCap.create backend BlockCap.fullRights |> block
    member _.Image = stable
    member _.Trace = trace.ToArray()
    member _.Reads = reads

let reopen image = openVolume (Disk(image, None, None).Cap) |> ok
let a, b, c = [|0uy|], [|0uy; 255uy|], [|255uy|]
// Force a root split; the next generation must keep untouched siblings live.
let sharedRows =
    [1..10] |> List.fold (fun m i ->
        setRow (Array.create 800 (byte i)) [|byte i|] m) Map.empty
let oldRows = sharedRows |> setRow a (bytes 1uy 5400) |> setRow b [||]
let changedRows = Map.empty |> setRow a (bytes 2uy 9500) |> setRow c (bytes 3uy 4600)
let newRows = Map.fold (fun m k v -> Map.add k v m) sharedRows changedRows
let store tx (rows: Model) =
    rows |> Map.fold (fun status k v ->
        status |> Result.bind (fun () -> put tx (List.toArray k) v)) (Ok ())
let seed tx = store tx oldRows |> ok
let update tx = remove tx b |> Result.bind (fun () -> store tx changedRows)

let ioError = Storage BlockClient.IoError
let cutOperation before slot (prior: State) run (after: State) =
    let healthy = Disk(before, None, None)
    let mounted = openVolume healthy.Cap |> ok
    run mounted |> ok
    checkState mounted after
    checkState (reopen healthy.Image) after
    let ops = healthy.Trace
    let publish = Array.findIndex ((=) (Write slot)) ops
    if ops.[0] <> Flush then failwith "warm reopen reused blocks before fencing the selected root"
    if publish < 1 || ops.[publish - 1] <> Flush || Array.last ops <> Flush || publish = ops.Length - 1 then
        failwithf "publication not fenced by flushes: %A" ops
    for index = 0 to ops.Length - 1 do
        for mode in [Drop; Tear; LostAck] do
            let disk = Disk(before, Some(index + 1, mode), None)
            let handle = openVolume disk.Cap |> ok
            let result = run handle
            let context = sprintf "%A at operation %d (%A)" mode index ops.[index]
            let publishing = index >= publish
            expect context (if publishing then Uncertain else ioError) result
            if publishing then
                expect context Uncertain (beginWrite handle)
                expect context Uncertain (beginRead handle)
                expect context Uncertain (listRoots handle)
                expect context Uncertain (createSnapshot handle None "poisoned"B)
            else checkState handle prior
            if disk.Trace.Length <> index + 1 then failwithf "%s: I/O continued after failure" context
            // Lose the controller cache, then open with a fresh provider. Even a
            // failed final flush may have made the entire generation durable.
            let recovered = reopen disk.Image
            let want = if publishing && mode = LostAck then after else prior
            checkState recovered want
            change recovered (fun w -> put w b [|42uy|] |> ok)
            checkState recovered (fst want |> setRow b [|42uy|], snd want)
    printfn "BlockTree: crash cuts at %d transaction operations (slot %d)" ops.Length slot
    healthy.Image

let cutCommit before slot prior mutate after =
    cutOperation before slot (primary prior) (transact beginWrite mutate) (primary after)

let snap, work = "snap"B, "work"B
let rootCrashes seeded =
    let base0 = primary oldRows
    let base1 = base0 |> withRoot snap false oldRows
    let base2 = base1 |> withRoot work true oldRows
    let base3 = base1 |> withRoot work true newRows
    let base4 = base3 |> withoutRoot snap
    let i1 = cutOperation seeded 0 base0 (fun db -> createSnapshot db None snap) base1
    let i2 = cutOperation i1 1 base1 (fun db -> createBranch db (Some snap) work) base2
    let i3 = cutOperation i2 0 base2 (onRoot work update) base3
    let i4 = cutOperation i3 1 base3 (fun db -> dropRoot db snap) base4
    cutOperation i4 0 base4 (fun db -> dropRoot db work) base0 |> ignore

let crashMatrix () =
    let initial = blank 48
    let clean = Disk(initial, None, None)
    format clean.Cap |> ok |> ignore
    let formatOps = clean.Trace
    checkDb (reopen clean.Image) Map.empty
    let publish = Array.findIndex ((=) (Write 0)) formatOps
    for i = 0 to formatOps.Length - 1 do
        for mode in [Drop; Tear; LostAck] do
            let disk = Disk(initial, Some(i + 1, mode), None)
            expect "format I/O failure" (if i >= publish then Uncertain else ioError) (format disk.Cap)
            let durable = i >= publish && mode = LostAck
            match openVolume (Disk(disk.Image, None, None).Cap) with
            | Ok recovered when durable -> checkDb recovered Map.empty
            | Error Corrupt when not durable -> ()
            | _ -> failwithf "wrong format recovery after %A at operation %d" mode i
    let seeded = cutCommit clean.Image 1 Map.empty (fun tx -> store tx oldRows) oldRows
    rootCrashes seeded
    cutCommit seeded 0 oldRows update newRows

let corruption (image: byte[][]) =
    let damage i offset (src: byte[][]) =
        let copy = Array.copy src
        copy.[i] <- Array.copy src.[i]
        copy.[i].[offset] <- copy.[i].[offset] ^^^ 1uy
        copy
    let broken = damage 0 0 image
    checkDb (reopen broken) oldRows
    let both = Disk(damage 1 0 broken, None, None)
    expect "no valid superblock" Corrupt (openVolume both.Cap)
    expect "preserve corrupt volume" Conflict (format both.Cap)
    if both.Trace.Length <> 0 then failwith "format wrote to nonblank volume"
    for i in [0; 1] do
        expect "superblock I/O failure" ioError (openVolume (Disk(image, None, Some i).Cap))
    let probe disk =
        match openVolume disk with
        | Error e -> Error e
        | Ok handle ->
            let tx = read handle
            let r = scan tx [||] None (fun _ _ -> true)
            finish tx
            r
    let healthy = Disk(image, None, None)
    probe healthy.Cap |> ok
    for i in healthy.Reads do
        if i >= 2 then
            expect "page read failed" ioError (probe (Disk(image, None, Some i).Cap))
            expect "corrupt tree page" Corrupt (probe (Disk(damage i 0 image, None, None).Cap))
    // Flip an actual value byte without touching the page header or pointers.
    let pattern = newRows.[Array.toList a]
    let blob, offset =
        healthy.Reads |> Seq.pick (fun i ->
            let pos = ReadOnlySpan<byte>(image.[i]).IndexOf(ReadOnlySpan<byte>(pattern, 0, 32))
            if pos < 0 then None else Some(i, pos))
    expect "value checksum" Corrupt (probe (Disk(damage blob offset image, None, None).Cap))

let modelStress () =
    let cap = memory 512
    let mutable db = format cap |> ok
    let mutable model = Map.empty
    let keys = Array.init 120 (fun i ->
        if i < 4 then Array.create (i + 1) 0uy
        elif i = 4 then Array.create 1024 255uy
        else Array.append [|byte (i % 3 * 127); byte i|] (bytes (byte i) (380 + i)))
    let batch ids deleting round =
        for chunk in Array.chunkBySize 24 ids do
            let tx = write db
            for i in chunk do
                let k = keys.[i]
                if deleting then
                    remove tx k |> ok
                    model <- Map.remove (Array.toList k) model
                    checkGet tx k None
                else
                    let v = bytes (byte (i + round)) (if i % 17 = 0 then 8281 else i * 7 % 503)
                    put tx k v |> ok
                    model <- setRow k v model
                    checkGet tx k (Some v)
            checkRows tx model
            commit tx |> ok
            db <- openVolume cap |> ok
            let snapshot = read db
            checkRows snapshot model
            checkRange snapshot keys.[9] (Some keys.[83]) 11 model
            checkRange snapshot keys.[1] (Some keys.[3]) 10 model
            checkRange snapshot [|128uy|] None 100 model
            for i in chunk do checkGet snapshot keys.[i] (Map.tryFind (Array.toList keys.[i]) model)
            finish snapshot
    let order = Array.init keys.Length (fun i -> (i * 73) % keys.Length)
    batch order false 0
    batch (Array.filter (fun i -> i % 3 <> 0) order) true 0
    batch (Array.rev order) false 1
    batch (Array.sortBy (fun i -> Array.toList keys.[i]) order) true 0
    batch order.[0..7] false 2

let snapshots () =
    let cap = memory 32
    let db = format cap |> ok
    let pins = ResizeArray<Transaction * byte[]>()
    let replace value =
        let tx = write db
        match put tx a value with
        | Ok () -> commit tx
        | Error e ->
            expect "failed mutation poisons commit" e (commit tx)
            Error e
    let mutable full = false
    while not full && pins.Count <= 32 do
        let value = bytes (byte pins.Count) 6200
        match replace value with
        | Ok () -> pins.Add(read db, value)
        | Error Full -> full <- true
        | Error e -> failwithf "pin pressure: %A" e
    if not full || pins.Count < 3 then failwithf "unexpected pin capacity: %d" pins.Count
    for tx, value in pins do checkGet tx a (Some value)
    let oldest, old = pins.[0]
    let newest, recent = pins.[pins.Count - 1]
    for i = 1 to pins.Count - 2 do finish (fst pins.[i])
    for i = 1 to 32 do
        replace (bytes (byte (100 + i)) 6200) |> ok
        checkGet oldest a (Some old)
        checkGet newest a (Some recent)
    finish oldest
    finish newest
    checkDb (openVolume cap |> ok) (Map.empty |> setRow a (bytes 132uy 6200))

let exhaustion () =
    let cap = memory 32
    let db = format cap |> ok
    change db seed
    let tx = write db
    put tx b [|1uy|] |> ok
    let value = bytes 9uy 6200
    let mutable status = Ok ()
    for i = 1 to 24 do
        status <- status |> Result.bind (fun () -> put tx [|byte i|] value)
    expect "out of space cannot publish a partial transaction" Full (commit tx)
    checkDb db oldRows
    change db (fun w -> update w |> ok)
    checkDb (openVolume cap |> ok) newRows

// Captured from the RTB1 writer before named roots existed. Never regenerate
// it with the current writer. Generation 1 is empty; generation 2 has one leaf.
let legacyMount () =
    let image = blank 32
    let page i (hex: string) =
        let data = Convert.FromHexString hex
        Array.blit data 0 image.[i] 0 data.Length
    page 0 "0E8D3F295254423100000000000000000100000000000000FEFFFFFF00000000000000000000000020"
    page 1 "A786BB5A5254423101000000000000000200000000000000FEFFFFFF00000000030000000000000020"
    page 2 "AD0DEC5B5254423102000000000000000200000000000000FFFFFFFF200300000000000000000000"
    Array.fill image.[2] 40 800 0x5Auy
    page 3 ("B088ABEE5254423103000000000000000200000000000000" + "00000000020000000000000000000000" +
            "010020030000020000000000000000" + "0300040000000000000000000000" + "6F6C6452544231")
    let rows = Map.empty |> setRow a (Array.create 800 0x5Auy) |> setRow "old"B "RTB1"B
    let disk = Disk(image, None, None)
    checkState (openVolume disk.Cap |> ok) (primary rows)
    if disk.Trace.Length <> 0 then failwith "mounting an old volume wrote to it"
    let upgraded = primary rows |> withRoot snap false rows
    cutOperation image 0 (primary rows) (fun db -> createSnapshot db None snap) upgraded |> ignore

let namedRoots () =
    let disk = Disk(blank 128, None, None)
    let db = format disk.Cap |> ok
    // A split tree whose overflow chain dwarfs any catalog update.
    let rows = oldRows |> setRow c (bytes 3uy 80000)
    change db (fun tx -> store tx rows |> ok)
    disk.Reads.Clear()
    checkDb db rows
    let shared = Set.ofSeq disk.Reads
    if shared.Count < 20 then failwithf "sharing fixture too small: %d pages" shared.Count
    let cheap name limit run =
        let start = disk.Trace.Length
        run db |> ok
        let writes = disk.Trace.[start..] |> Array.choose (function Write i -> Some i | Flush -> None)
        if writes.Length > limit || Array.exists shared.Contains writes then
            failwithf "%s cloned or overwrote shared pages: %A" name writes
    cheap "snapshot" 4 (fun db -> createSnapshot db None snap)
    cheap "branch" 4 (fun db -> createBranch db (Some snap) work)
    cheap "branch commit" 8 (onRoot work (fun tx -> put tx b [|7uy|]))
    let branched = rows |> setRow b [|7uy|]
    createBranch db (Some work) "nested"B |> ok
    createBranch db None "main"B |> ok
    let state =
        primary rows |> withRoot snap false rows |> withRoot work true branched
        |> withRoot "nested"B true branched |> withRoot "main"B true rows
    checkState db state

    for name in [snap; work] do
        expect "duplicate snapshot" Conflict (createSnapshot db None name)
        expect "duplicate branch" Conflict (createBranch db None name)
    let missing = "missing"B
    expect "missing snapshot source" Invalid (createSnapshot db (Some missing) "new"B)
    expect "missing branch source" Invalid (createBranch db (Some missing) "new"B)
    expect "missing drop" Invalid (dropRoot db missing)
    expect "missing read" Invalid (beginReadRoot db missing)
    expect "missing write" Invalid (beginWriteRoot db missing)
    expect "snapshot is immutable" ReadOnly (beginWriteRoot db snap)

    let reader = beginReadRoot db work |> ok
    let aborted = beginWriteRoot db work |> ok
    put aborted a [|1uy|] |> ok
    finish aborted
    checkState db state
    onRoot work update db |> ok
    checkRows reader branched
    finish reader
    change db (fun tx -> remove tx c |> ok)
    let after = Map.fold (fun m k v -> Map.add k v m) (Map.remove (Array.toList b) branched) changedRows
    let state = (Map.remove (Array.toList c) rows, snd state) |> withRoot work true after
    checkState db state
    checkState (reopen disk.Image) state

    // Dropping one owner must not release pages another root still shares.
    dropRoot db snap |> ok
    let mutable state = withoutRoot snap state
    for i = 1 to 40 do
        let value = bytes (byte i) 9000
        change db (fun tx -> put tx a value |> ok)
        state <- (fst state |> setRow a value, snd state)
    checkState db state
    checkState (reopen disk.Image) state

let pinnedRoots () =
    for create in [createSnapshot; createBranch] do
        let cap = memory 32
        let db = format cap |> ok
        // Ten overflow pages each: two generations fit, three do not.
        let value i = bytes (byte i) 40000
        let replace i = transact beginWrite (fun tx -> put tx a (value i)) db
        replace 1 |> ok
        create db None snap |> ok
        replace 2 |> ok
        expect "named root retains its pages" Full (replace 3)
        let reader = beginReadRoot db snap |> ok
        dropRoot db snap |> ok
        expect "dropped root is gone" Invalid (beginReadRoot db snap)
        expect "reader retains dropped pages" Full (replace 3)
        checkGet reader a (Some (value 1))
        finish reader
        for i = 3 to 12 do replace i |> ok
        let latest = primary (Map.empty |> setRow a (value 12))
        checkState db latest
        checkState (openVolume cap |> ok) latest

// Names this long fit at most four to a catalog page, so twenty or more of
// them need two branch levels. They differ only in their final byte.
let deepCatalog () =
    let name i = Array.append (Array.create 899 0x6Euy) [|byte i|]
    let patch seed = Map.empty |> setRow a (bytes (byte seed) 5000) |> setRow b [|byte seed|]
    let touch seed tx = store tx (patch seed)
    let touched seed rows = Map.fold (fun m k v -> Map.add k v m) rows (patch seed)
    let mutable disk = Disk(blank 512, None, None)
    let mutable db = format disk.Cap |> ok
    change db seed
    let mutable state = primary oldRows
    // The first pass creates every name; the second drops, replaces or overwrites it.
    for step = 0 to 59 do
        let key = name (step * 7 % 30)
        match Map.tryFind (Array.toList key) (snd state) with
        | Some _ when step % 3 = 0 ->
            dropRoot db key |> ok
            state <- withoutRoot key state
        | Some (true, _) -> ()
        | existing ->
            if existing.IsSome then
                expect "long-named snapshot" ReadOnly (beginWriteRoot db key)
                dropRoot db key |> ok
                state <- withoutRoot key state
            let source, rows =
                if step % 5 = 0 then None, fst state
                else
                    let others = Map.toArray (snd state)
                    let from, (_, rows) = others.[step * 11 % others.Length]
                    Some (List.toArray from), rows
            let writable = step % 2 = 0 || (step >= 30 && step % 4 = 1)
            (if writable then createBranch db source key else createSnapshot db source key) |> ok
            state <- withRoot key writable rows state
        match Map.tryFind (Array.toList key) (snd state) with
        | Some (true, rows) ->
            onRoot key (touch step) db |> ok
            state <- withRoot key true (touched step rows) state
        | _ -> ()
        if step % 10 = 9 then
            change db (fun tx -> touch (100 + step) tx |> ok)
            state <- (touched (100 + step) (fst state), snd state)
        if step % 7 = 6 then
            checkState db state
            disk <- Disk(disk.Image, None, None)
            db <- openVolume disk.Cap |> ok
            checkState db state

    // Replace a name while another thread is still scanning its old root.
    let db, before = db, state
    let pick writable =
        let key, (_, rows) = snd before |> Map.toArray |> Array.find (fun (_, (w, _)) -> w = writable)
        List.toArray key, rows
    let pinned, oldRoot = pick true
    let source, sourceRows = pick false
    let reader = beginReadRoot db pinned |> ok
    use gate = new System.Threading.Barrier(2)
    let meet () = if not (gate.SignalAndWait 30000) then failwith "reader and writer failed to meet"
    let reading = System.Threading.Tasks.Task.Run(Action(fun () ->
        let seen = ResizeArray<byte list * byte[]>()
        scan reader [||] None (fun k v ->
            if seen.Count = 0 then
                meet () // The cursor is open: let the writer replace the name.
                meet () // Replaced: continue alongside further commits.
            seen.Add((Array.toList k, v))
            true) |> ok
        if seen.ToArray() <> Map.toArray oldRoot then failwith "open cursor lost its dropped root"
        for _ = 1 to 20 do checkRows reader oldRoot))
    let writing = System.Threading.Tasks.Task.Run(Action(fun () ->
        meet ()
        dropRoot db pinned |> ok
        createBranch db (Some source) pinned |> ok
        onRoot pinned (touch 160) db |> ok
        meet ()
        // At seven pages a commit, allocation wraps past the pinned pages.
        for seed = 161 to 240 do onRoot pinned (touch seed) db |> ok))
    System.Threading.Tasks.Task.WaitAll(reading, writing)
    checkRows reader oldRoot
    finish reader
    let after = before |> withRoot pinned true (touched 240 sourceRows)
    checkState db after
    checkState (reopen disk.Image) after
    let newest = disk.Image.[0..1] |> Array.maxBy (fun p -> BitConverter.ToInt64(p, 16))
    let level = BitConverter.ToInt32(newest, 56)
    if level < 2 then failwithf "catalog fixture too shallow: level %d" level

let lifecycle () =
    expect "wrong sector size" Invalid (BlockCap.createMemory 32 512 BlockCap.fullRights |> block |> format)
    let cap = memory 32
    let noFlush = BlockCap.attenuate cap { BlockCap.fullRights with CanFlush = false } |> block
    expect "format requires flush" ReadOnly (format noFlush)
    let db = format cap |> ok
    let tx = write db
    expect "second writer" Busy (beginWrite db)
    seed tx
    checkDb db Map.empty
    finish tx
    expect "aborted transaction" Closed (commit tx)
    checkDb db Map.empty
    let cancelled = write db
    seed cancelled
    expect "cancel" Conflict (cancel cancelled Conflict)
    expect "poisoned commit" Conflict (commit cancelled)
    change db seed
    expect "preserve database" Conflict (format cap)
    expect "write requires flush" ReadOnly (beginWrite (openVolume noFlush |> ok))
    let ro = BlockCap.attenuateReadOnly cap |> block |> openVolume |> ok
    expect "read-only volume" ReadOnly (beginWrite ro)
    let reader = read ro
    checkRows reader oldRows
    expect "snapshot mutation" ReadOnly (put reader a [||])
    expect "empty key" Invalid (get reader [||])
    expect "key too long" Invalid (get reader (Array.zeroCreate 1025))
    finish reader
    expect "released reader" Closed (get reader a)
    let snapshot = read db
    let writer = write db
    let key = Array.copy a
    let value = [|4uy|]
    put writer key value |> ok
    key.[0] <- 1uy
    value.[0] <- 9uy
    checkGet writer a (Some [|4uy|])
    let copied = get writer a |> ok |> Option.get
    copied.[0] <- 2uy
    checkGet writer a (Some [|4uy|])
    BlockCap.revoke cap
    let revoked = Storage BlockClient.Revoked
    expect "revoked capability" revoked (openVolume cap)
    expect "revoked cached snapshot" revoked (get snapshot a)
    expect "revoked transaction" revoked (commit writer)
    finish snapshot

let leaseRevocation () =
    let ram = BlockLease.createRamBackend 64
    let owner =
        match BlockPool.formatAndOpen ram 4 with
        | BlockPool.Err e -> failwithf "pool: %A" e
        | BlockPool.Ok cat ->
            match BlockPool.provisionVolume cat "app/tree" 32 32 with
            | BlockPool.Ok grant -> grant
            | BlockPool.Err e -> failwithf "provision: %A" e
    let grant () =
        match BlockLease.delegateSession owner true with
        | BlockLease.Ok session -> BlockCap.ofLease session 1L 30L BlockCap.fullRights |> block
        | BlockLease.Err e -> failwithf "delegate: %A" e
    let cap = grant ()
    let db = format cap |> ok
    change db seed
    let reader = read db
    let tx = write db
    update tx |> ok
    let revoked = Storage BlockClient.Revoked
    let mutable delivered = 0
    scan reader [||] None (fun _ _ ->
        delivered <- delivered + 1
        match BlockLease.revokeSessions owner with
        | BlockLease.Err e -> failwithf "revoke: %A" e
        | BlockLease.Ok () -> true)
    |> expect "revocation in cursor" revoked
    if delivered <> 1 then failwith "cursor delivered cached rows after revocation"
    expect "lease revoked mid-transaction" revoked (commit tx)
    expect "revoked lease cannot reopen" revoked (openVolume cap)
    expect "revoked snapshot may not read cached rows" revoked (get reader b)
    finish reader
    checkDb (openVolume (grant ()) |> ok) oldRows

crashMatrix () |> corruption
legacyMount ()
namedRoots ()
pinnedRoots ()
deepCatalog ()
modelStress ()
lifecycle ()
leaseRevocation ()
exhaustion ()
snapshots ()
printfn "BlockTree: PASS"
