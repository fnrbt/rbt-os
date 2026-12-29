// dotnet fsi --define:HOST_TEST scripts/test_database.fsx
#load "test_shm_block_cap.fsx"
#load "../lib/storage/BlockClient.fs"
#load "../lib/storage/block_tree.fs"
#load "../services/storage/DatabaseAdapter.fs"
#load "../lib/database/database.fs"

open Database

let expect label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

let unwrap = function Ok x -> x | Error e -> failwithf "unexpected database error: %A" e

let roundTrips codec values =
    let mutable prev = None
    for x in values do
        let raw = encode codec x
        expect "round-trip" (Some x) (decode codec raw)
        match prev with
        | Some p when Array.compareWith compare p raw >= 0 -> failwithf "encoded out of order: %A >= %A" p raw
        | _ -> prev <- Some raw

roundTrips intCodec [System.Int32.MinValue; -65537; -2; -1; 0; 1; 256; System.Int32.MaxValue]
roundTrips int64Codec [System.Int64.MinValue; -4294967297L; -1L; 0L; 4294967296L; System.Int64.MaxValue]
roundTrips text [""; "\000"; "\000a"; "a"; "a\000"; "ä"; "λ"; "\U00010348"; "\uFFFF"]
roundTrips (pair bytes bytes)
    [ [||], [|0uy; 255uy|]; [|0uy|], [|255uy|]; [|0uy; 255uy|], [||]; [|255uy|], [||] ]
roundTrips (pair text (pair intCodec text))
    [ "", (99, ""); "a", (-2, "z"); "a", (-1, ""); "a\000", (-2, ""); "aa", (0, "z") ]
expect "truncated integer" None (decode int64Codec [|0uy|])
expect "trailing integer bytes" None (decode intCodec (Array.zeroCreate 5))
expect "odd UTF-16" None (decode text [|42uy|])
for raw in [ [||]; [|0uy|]; [|0uy; 1uy; 0uy; 0uy|]; [|0uy; 255uy|] ] do
    expect "bad pair escape/terminator" None (decode (pair bytes bytes) raw)
expect "truncated pair payload" None (decode (pair bytes intCodec) [|0uy; 0uy; 42uy|])

let device =
    match BlockCap.createMemory 512 4096 BlockCap.fullRights with
    | BlockCap.Ok cap -> cap
    | BlockCap.Err e -> failwithf "memory device: %A" e
let db = unwrap (DatabaseAdapter.withCap BlockTree.format device)

type Item = { City: string; Rank: int }
let payload = pair text intCodec
let item = codec "item/v1" (fun x -> encode payload (x.City, x.Rank)) (fun raw ->
    match decode payload raw with
    | None -> None
    | Some (city, rank) -> Some { City = city; Rank = rank })
let city = index "by" text (fun x -> x.City)
let rank = index "by\000" intCodec (fun x -> x.Rank)
let key = pair text int64Codec
let catalog = table "books" key item [secondary city; secondary rank]
let counts = table "books\000" key int64Codec []
let a = "a", -1L
let b = "a", 1L
let c = "a\000", -9L
let d = "aa", 0L
let rows = [a, "X", 1; b, "X", -1; c, "X\000", 1; d, "", 2]

let cities tx lo hi =
    let mutable result = []
    scanIndex tx catalog city lo hi (fun s k v ->
        expect "city projection" v.City s
        result <- (s, k) :: result
        true) |> unwrap
    List.rev result
let ranks tx =
    let mutable result = []
    scanIndex tx catalog rank None None (fun s k v ->
        expect "rank projection" v.Rank s
        result <- (s, k) :: result
        true) |> unwrap
    List.rev result
let initial = ["", d; "X", a; "X", b; "X\000", c]

write db (fun tx ->
    for k, cityName, n in List.rev rows do
        put tx catalog k { City = cityName; Rank = n } |> unwrap
    expect "own index writes" initial (cities tx None None)
    put tx counts a 4L) |> unwrap

let snapshot = unwrap (BlockTree.beginRead db)
expect "index lower inclusive, upper exclusive" ["X", a; "X", b] (cities snapshot (Some "X") (Some "X\000"))
expect "rank ties" [-1, b; 1, a; 1, c; 2, d] (ranks snapshot)
let mutable keys = []
scan snapshot catalog (Some b) (Some d) (fun k _ -> keys <- k :: keys; true) |> unwrap
expect "primary range" [b; c] (List.rev keys)
let mutable first = []
scanIndex snapshot catalog rank None None (fun _ k _ -> first <- k :: first; false) |> unwrap
expect "early stop" [b] first
expect "read only" (Error BlockTree.ReadOnly) (put snapshot counts a 0L)

write db (fun tx ->
    put tx catalog a { City = "Y"; Rank = 1 } |> unwrap
    put tx catalog b { City = "X"; Rank = 3 } |> unwrap
    remove tx catalog c |> unwrap
    put tx counts a 3L) |> unwrap
expect "pinned index" initial (cities snapshot None None)
expect "pinned counter" (Ok (Some 4L)) (get snapshot counts a)
BlockTree.finish snapshot
expect "released snapshot" (Error BlockTree.Closed) (get snapshot catalog a)

let updated = ["", d; "X", b; "Y", a]
let checkUpdated handle =
    read handle (fun tx ->
        expect "updated index" updated (cities tx None None)
        expect "removed old rank" [1, a; 2, d; 3, b] (ranks tx)
        expect "deleted row" (Ok None) (get tx catalog c)
        expect "same key in distinct table" (Ok (Some 3L)) (get tx counts a)
        Ok ()) |> unwrap
checkUpdated db

let aborted : Result<unit, BlockTree.ErrorCode> =
    write db (fun tx ->
        remove tx catalog a |> unwrap
        put tx counts a 0L |> unwrap
        Error BlockTree.Conflict)
expect "abort two tables" (Error BlockTree.Conflict) aborted
checkUpdated db

// Validation errors must abort the whole writer, even if the caller ignores
// one after some index removals or other table writes have already succeeded.
let ignored = write db (fun tx ->
    put tx counts a 99L |> unwrap
    expect "oversize secondary" (Error BlockTree.Invalid)
        (put tx catalog a { City = System.String('x', 1024); Rank = 2 })
    Ok ())
expect "cancelled commit" (Error BlockTree.Invalid) ignored
checkUpdated db

let noIndex = table "books" key item []
let duplicate = table "bad" key item [secondary city; secondary city]
let wrongKey = table "books\000" text int64Codec []
let wrongValue = table "books\000" key bytes []
let otherCity = index "by" intCodec (fun (x: Item) -> x.Rank)
let wrongIndex = table "books" key item [secondary otherCity; secondary rank]
let changed = index "by" text (fun (x: Item) -> x.City + "!")
let wrongProjection = table "books" key item [secondary changed; secondary rank]
let reopened = unwrap (DatabaseAdapter.withCap BlockTree.openVolume device)
checkUpdated reopened
expect "catalog survives reopen" (Error BlockTree.Conflict) (write reopened (fun tx -> remove tx noIndex a))
expect "duplicate index names" (Error BlockTree.Invalid) (write reopened (fun tx -> remove tx duplicate a))
expect "key schema" (Error BlockTree.Conflict) (read reopened (fun tx -> get tx wrongKey "a"))
expect "value schema" (Error BlockTree.Conflict) (read reopened (fun tx -> get tx wrongValue a))
expect "index codec" (Error BlockTree.Conflict) (read reopened (fun tx -> get tx wrongIndex a))
expect "wrong query handle" (Error BlockTree.Invalid)
    (read reopened (fun tx -> scanIndex tx catalog otherCity None None (fun _ _ _ -> true)))
expect "changed projection cannot orphan old index" (Error BlockTree.Corrupt)
    (write reopened (fun tx -> remove tx wrongProjection a))
checkUpdated reopened

// Corrupt a persisted value through the raw API, then verify point reads,
// both kinds of cursor and update/delete all propagate the decoder failure.
write reopened (fun tx ->
    let mutable target = None
    let encoded = encode item { City = "Y"; Rank = 1 }
    BlockTree.scan tx [||] None (fun k raw ->
        if raw = encoded then target <- Some k
        target.IsNone) |> unwrap
    match target with
    | None -> failwith "missing row to damage"
    | Some row -> BlockTree.put tx row [|0uy|]) |> unwrap
expect "bad row" (Error BlockTree.Corrupt) (read reopened (fun tx -> get tx catalog a))
expect "bad scan" (Error BlockTree.Corrupt) (read reopened (fun tx -> scan tx catalog None None (fun _ _ -> true)))
expect "bad indexed row" (Error BlockTree.Corrupt)
    (read reopened (fun tx -> scanIndex tx catalog city None None (fun _ _ _ -> true)))
expect "no blind delete" (Error BlockTree.Corrupt) (write reopened (fun tx -> remove tx catalog a))
expect "no blind update" (Error BlockTree.Corrupt)
    (write reopened (fun tx -> put tx catalog a { City = "Z"; Rank = 0 }))
// A long read does not own the writer lock. Abort also releases it when
// application code throws rather than returning a Result.
let concurrent = table "concurrent" intCodec bytes []
let firstValue = Array.create 9000 42uy
write reopened (fun tx -> put tx concurrent 1 firstValue) |> unwrap
read reopened (fun snapshot ->
    let publish = System.Threading.Tasks.Task.Run(fun () ->
        for i = 1 to 12 do
            write reopened (fun tx -> put tx concurrent 1 (Array.create 9000 (byte i))) |> unwrap)
    if not (publish.Wait(10000)) then failwith "snapshot blocked writer"
    expect "old blob pinned" (Ok (Some firstValue)) (get snapshot concurrent 1)
    Ok ()) |> unwrap
exception AbortEdit
try
    write reopened (fun tx ->
        remove tx concurrent 1 |> unwrap
        raise AbortEdit) |> ignore
    failwith "exception swallowed"
with AbortEdit -> ()
write reopened (fun tx -> get tx concurrent 1) |> unwrap
|> expect "aborted removal" (Some (Array.create 9000 12uy))

printfn "Typed database tests passed"
