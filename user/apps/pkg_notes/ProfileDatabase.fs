module ProfileDatabase

// Notes owns this schema, including the existing catalog and row keys.
let private counters = Database.table "counters" Database.text Database.intCodec []

type Operation = Load | Increment | Set of int

let private lookup tx =
    match Database.get tx counters "launches" with
    | Error e -> Error e
    | Ok None -> Ok 0
    | Ok (Some n) -> Ok n

let private update op tx =
    match lookup tx with
    | Error e -> Error e
    | Ok n ->
        match op with
        | Increment when n >= 0x7ffffffe -> Error BlockTree.Invalid
        | _ ->
            let value = match op with Set v -> v | _ -> n + 1
            match Database.put tx counters "launches" value with
            | Error e -> Error e
            | Ok () -> Ok value

// Remount for each event: another lane may have published since the paint.
let run device op =
    match BlockTree.tryOpenVolume device with
    | Error e -> Error e
    | Ok None ->
        match op with
        | Load -> Ok 0
        | _ ->
            match BlockTree.format device with
            | Error e -> Error e
            | Ok db -> Database.write db (update op)
    | Ok (Some db) ->
        match op with
        | Load -> Database.read db lookup
        | _ -> Database.write db (update op)
