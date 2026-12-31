module Schema

// Names in a schema are local to a single top-level F# module. Record fields
// are flattened in declaration order. Grant slots never contain handle bits.
type Shape =
    | Scalar of string // int, uint32, int64, uint64, bool, byte, int16, uint16
    | Enum of name:string * cases:(string * int) list
    | Record of name:string * fields:(string * Shape) list
    | Buffer
    | Channel of capabilityName:string
    | OpaqueChannel // exactly Channel<unit>: a moved service grant with no known contract

type Operation = { Name: string; Id: int; Args: Shape list; Labels: string list; Reply: Shape option }
type Contract = { Name: string; IsInterface: bool; Operations: Operation list }
type File = { ModuleName: string; Contracts: Contract list }

let rec private size = function
    | Scalar "int64" | Scalar "uint64" -> 2, 0
    | Scalar _ | Enum _ -> 1, 0
    | Buffer -> 0, 1
    | Channel _ | OpaqueChannel -> 2, 1
    | Record (_, fields) -> total (fields |> List.map snd)
and private total args =
    (0, 0) |> List.foldBack (fun shape (words, grants) ->
        let w, g = size shape
        words + w, grants + g) args

let validate file =
    let check name args =
        let words, grants = total args
        if words > 13 then failwithf "%s: record exceeds 64 bytes including its 12-byte header" name
        if grants > 1 then failwithf "%s: only one attachment per record" name
    for c in file.Contracts do
        for op in c.Operations do
            let name = c.Name + "." + op.Name
            check name op.Args
            op.Reply |> Option.iter (fun shape -> check (name + " reply") [shape])

// Names are length-prefixed, never delimiter-joined. Follow only referenced
// capabilities; an unrelated declaration must not break a deployed peer.
let fingerprint file contract =
    use bytes = new System.IO.MemoryStream()
    use writer = new System.IO.BinaryWriter(bytes)
    let text (s: string) = writer.Write s
    let number (n: int) = writer.Write n
    let seen = System.Collections.Generic.HashSet<string>()
    let rec shape = function
        | Scalar name -> text name
        | Enum (name, cases) ->
            text "enum"
            text name
            number cases.Length
            for caseName, tag in List.sortBy snd cases do
                number tag
                text caseName
        | Buffer -> text "buffer"
        | Channel name ->
            text "channel"
            describe (file.Contracts |> List.find (fun c -> c.Name = name && c.IsInterface))
        | OpaqueChannel -> text "opaque-channel"
        | Record (name, fields) ->
            text "record"
            text name
            number fields.Length
            for label, field in fields do text label; shape field
    and describe (c: Contract) =
        text c.Name
        if seen.Add c.Name then
            text (if c.IsInterface then "capability" else "protocol")
            number c.Operations.Length
            for op in List.sortBy (fun op -> op.Id) c.Operations do
                number op.Id
                text op.Name
                number op.Args.Length
                List.iter2 (fun label arg -> text label; shape arg) op.Labels op.Args
                match op.Reply with
                | None -> text "oneway"
                | Some reply -> text "reply"; shape reply
        else text "reference"
    text "rbt-wire-v1"
    text file.ModuleName
    describe contract
    writer.Flush()
    bytes.Position <- 0L
    let digest = System.Security.Cryptography.SHA256.HashData bytes
    System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(System.ReadOnlySpan<byte>(digest))
