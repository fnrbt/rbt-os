module DatabaseChecks

// Run against the native F# compiler as well as FSI. The two independently
// mounted stores share only the backend, not transaction or catalog state.
let private profile cat name writable =
    match AppStorage.openAppVolume cat name with
    | BlockPool.Err _ -> None
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner writable with
        | BlockLease.Ok session -> Some session
        | BlockLease.Err _ -> None

let private run session op =
    DatabaseAdapter.withSession session (fun device -> ProfileDatabase.run device op)

let private save session n =
    match run session (ProfileDatabase.Set n) with
    | Ok saved -> saved = n
    | Error _ -> false

let private readRoot db name items key =
    match BlockTree.beginReadRoot db name with
    | Error e -> Error e
    | Ok tx ->
        let result = Database.get tx items key
        BlockTree.finish tx
        result

// Changing the value also moves its secondary index entry on the branch.
let private checkRoots cap db (items: Database.Table<int, int>) =
    let snapshot = [|115uy|]
    let branch = [|98uy|]
    let edited =
        match BlockTree.createSnapshot db None snapshot with
        | Error e -> Error e
        | Ok () ->
            match BlockTree.createBranch db (Some snapshot) branch with
            | Error e -> Error e
            | Ok () ->
                match BlockTree.beginWriteRoot db branch with
                | Error e -> Error e
                | Ok tx ->
                    let result =
                        match Database.put tx items 1 999 with
                        | Error e -> Error e
                        | Ok () -> BlockTree.commit tx
                    BlockTree.finish tx
                    result
    match edited, BlockTree.openVolume cap with
    | Ok (), Ok reopened ->
        match readRoot reopened branch items 1, readRoot reopened snapshot items 1 with
        | Ok (Some 999), Ok (Some 4) -> true
        | _ -> false
    | _ -> false

let private checkIndex cap =
    let byGroup = Database.index "group" Database.intCodec (fun (v: int) -> v % 3)
    let items = Database.table "items" Database.intCodec Database.intCodec [Database.secondary byGroup]
    match BlockTree.format cap with
    | Error _ -> false
    | Ok db ->
        let saved = Database.write db (fun tx ->
            let mutable status = Ok ()
            for i = 0 to 179 do
                match status with
                | Ok () -> status <- Database.put tx items i (i + 3)
                | Error _ -> ()
            status)
        match saved, BlockTree.openVolume cap with
        | Ok (), Ok db2 ->
            let mutable next = 1
            let mutable valid = true
            let check k i v =
                valid <- k = 1 && i = next && v = i + 3
                next <- next + 3
                valid
            match Database.read db2 (fun tx -> Database.scanIndex tx items byGroup (Some 1) (Some 2) check) with
            | Ok () -> valid && next = 181 && checkRoots cap db2 items
            | Error _ -> false
        | _ -> false

let main () : int64 =
    let medium = BlockLease.createRamBackend 256
    match BlockPool.formatAndOpen medium 4 with
    | BlockPool.Err _ -> 1L
    | BlockPool.Ok first ->
        match profile first "a/state" true, profile first "b/state" true with
        | Some a, Some b ->
            if not (save a 14 && save b 19 && save a 23) then 2L
            else
                match BlockPool.mountAndOpen medium with
                | BlockPool.Err _ -> 3L
                | BlockPool.Ok second ->
                    match profile second "a/state" false, profile second "b/state" true with
                    | Some x, Some y ->
                        if save x 99 then 4L
                        else
                            match run x ProfileDatabase.Load, run y ProfileDatabase.Load with
                            | Ok 23, Ok 19 ->
                                match BlockCap.createMemory 64 4096 BlockCap.fullRights with
                                | BlockCap.Ok cap ->
                                    match DatabaseAdapter.withCap (fun device -> Ok (checkIndex device)) cap with
                                    | Ok true -> 42L
                                    | _ -> 5L
                                | _ -> 5L
                            | _ -> 6L
                    | _ -> 7L
        | _ -> 8L
