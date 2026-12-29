module ManagedDocument

// One text document per volume. The operation is deterministic and touches
// only the device it is given, so ManagedBlocks can replay it.
let private documents = Database.table "document" Database.text Database.text []

[<Literal>]
let private Key = "text"

type Operation = Load | Save of string

let private lookup tx = Database.get tx documents Key

let private store text tx =
    match Database.put tx documents Key text with
    | Error e -> Error e
    | Ok () -> Ok (Some text)

/// Ok None means only that no document was ever saved; an empty document is
/// Ok (Some ""). Remounts for each call: another lane may have published since.
let run (device: BlockClient.Device) (op: Operation) : Result<string option, BlockTree.ErrorCode> =
    match BlockTree.tryOpenVolume device with
    | Error e -> Error e
    | Ok None ->
        match op with
        | Load -> Ok None
        | Save text ->
            match BlockTree.format device with
            | Error e -> Error e
            | Ok db -> Database.write db (store text)
    | Ok (Some db) ->
        match op with
        | Load -> Database.read db lookup
        | Save text -> Database.write db (store text)
