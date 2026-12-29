module Database

// A volume belongs to one BlockTree provider. Every table, schema and index
// lives in that tree, so the tree's single root commits all of them together.
open BlockTree

let private transact start save db (body: Transaction -> Result<'a, ErrorCode>) =
    match start db with
    | Error e -> Error e
    | Ok tx ->
        let apply () =
            match body tx with
            | Ok value when save ->
                match commit tx with
                | Error e -> Error e
                | Ok () -> Ok value
            | result -> result
#if RBT
        let result = apply ()
        finish tx
        result
#else
        try apply () finally finish tx
#endif

let read db body = transact beginRead false db body
let write db body = transact beginWrite true db body

// Keys compare as unsigned bytes. Escape zero as 00 FF and terminate the
// first component with 00 00: a strict prefix sorts before all extensions.
let private framedSize (a: byte[]) =
    let mutable n = a.Length + 2
    for i = 0 to a.Length - 1 do
        if a.[i] = 0uy then n <- n + 1
    n

// Write into fresh zero-filled storage, including the two-byte terminator.
let private frameInto (dst: byte[]) start (a: byte[]) =
    let mutable pos = start
    for i = 0 to a.Length - 1 do
        dst.[pos] <- a.[i]
        pos <- pos + 1
        if a.[i] = 0uy then
            dst.[pos] <- 255uy
            pos <- pos + 1
    pos + 2

let private join (prefix: byte[]) (a: byte[]) (b: byte[]) =
    let size = prefix.Length + framedSize a
    let dst = Array.zeroCreate<byte> (size + b.Length)
    Array.blit prefix 0 dst 0 prefix.Length
    frameInto dst prefix.Length a |> ignore
    Array.blit b 0 dst size b.Length
    dst

let private split (a: byte[]) start =
    let mutable pos = start
    let mutable count = 0
    let mutable valid = true
    let mutable ended = false
    while pos < a.Length && valid && not ended do
        if a.[pos] <> 0uy then pos <- pos + 1
        elif pos + 1 >= a.Length then valid <- false
        else
            match a.[pos + 1] with
            | 0uy -> ended <- true
            | 255uy -> pos <- pos + 2
            | _ -> valid <- false
        if not ended then count <- count + 1
    if not ended then None
    else
        let first = Array.zeroCreate<byte> count
        let mutable p = start
        for i = 0 to count - 1 do
            first.[i] <- a.[p]
            p <- p + (if a.[p] = 0uy then 2 else 1)
        Some (first, Array.sub a (pos + 2) (a.Length - pos - 2))

let private append (a: byte[]) (b: byte[]) =
    let dst = Array.zeroCreate<byte> (a.Length + b.Length)
    Array.blit a 0 dst 0 a.Length
    Array.blit b 0 dst a.Length b.Length
    dst

let private equal (a: byte[]) (b: byte[]) =
    let mutable i = 0
    if a.Length <> b.Length then false
    else
        while i < a.Length && a.[i] = b.[i] do i <- i + 1
        i = a.Length

// A codec is a deterministic bijection onto its accepted encodings. Decode
// returns None for malformed input. Bytes are borrowed, never mutated here.
type Codec<'a> = private {
    Id: byte[]
    Encode: 'a -> byte[]
    Decode: byte[] -> 'a option
}

let encode (c: Codec<'a>) value = c.Encode value
let decode (c: Codec<'a>) raw = c.Decode raw

let bytes : Codec<byte[]> =
    { Id = [|1uy|]; Encode = (fun a -> a); Decode = (fun a -> Some a) }

// Big-endian UTF-16 code units, in ordinal order (including embedded NUL).
let private encodeText (s: string) =
    let buf = Array.zeroCreate<byte> (s.Length * 2)
    for i = 0 to s.Length - 1 do
        let n = int s.[i]
        buf.[2*i] <- byte (n >>> 8)
        buf.[2*i+1] <- byte (n &&& 255)
    buf

let private decodeText (buf: byte[]) =
    if buf.Length % 2 <> 0 then None
    else
        let chars = Array.zeroCreate<char> (buf.Length / 2)
        for i = 0 to chars.Length - 1 do
            chars.[i] <- char ((int buf.[2*i] <<< 8) ||| int buf.[2*i+1])
        Some (System.String(chars))

let text : Codec<string> = { Id = [|2uy|]; Encode = encodeText; Decode = decodeText }

// Bias the sign bit so negative keys precede non-negative keys.
let private signed width (n: int64) =
    let buf = Array.zeroCreate<byte> width
    for i = 0 to width - 1 do
        buf.[width - i - 1] <- byte ((n >>> (8*i)) &&& 255L)
    buf.[0] <- buf.[0] ^^^ 128uy
    buf

let private number (buf: byte[]) =
    let mutable n = int64 buf.[0] - 128L
    for i = 1 to buf.Length - 1 do
        n <- (n <<< 8) ||| int64 buf.[i]
    n

let intCodec : Codec<int> =
    { Id = [|3uy|]
      Encode = (fun n -> signed 4 (int64 n))
      Decode = (fun buf -> if buf.Length = 4 then Some (int (number buf)) else None) }

let int64Codec : Codec<int64> =
    { Id = [|4uy|]
      Encode = (fun n -> signed 8 n)
      Decode = (fun buf -> if buf.Length = 8 then Some (number buf) else None) }

let pair (a: Codec<'a>) (b: Codec<'b>) : Codec<'a * 'b> =
    { Id = join [|5uy|] a.Id b.Id
      Encode = (fun (x, y) -> join [||] (a.Encode x) (b.Encode y))
      Decode = (fun buf ->
          match split buf 0 with
          | None -> None
          | Some (left, right) ->
              match a.Decode left, b.Decode right with
              | Some x, Some y -> Some (x, y)
              | _ -> None) }

// The application owns the stable, versioned ID for a custom wire format.
let codec name encodeValue decodeValue : Codec<'a> =
    { Id = append [|6uy|] (encodeText name); Encode = encodeValue; Decode = decodeValue }

// Erase just the secondary key type in a table's heterogeneous index list.
// Keep the typed handle for range queries; use the table's own projection.
type Secondary<'v> = private {
    Name: string
    KeyId: byte[]
    Project: 'v -> byte[]
}

type Index<'v,'s> = private {
    Definition: Secondary<'v>
    Ordering: Codec<'s>
}

let index name (ordering: Codec<'s>) project : Index<'v,'s> =
    { Definition = { Name = name; KeyId = ordering.Id; Project = (fun v -> ordering.Encode (project v)) }
      Ordering = ordering }

let secondary (idx: Index<'v,'s>) = idx.Definition

type private Path<'v> = { Spec: Secondary<'v>; Prefix: byte[] }

type Table<'k,'v> = private {
    Key: Codec<'k>
    Value: Codec<'v>
    Catalog: byte[]
    Schema: byte[]
    Rows: byte[]
    Paths: Path<'v>[]
    Valid: bool
}

// Catalog key = format tag + terminated table name. Its children are
// 01 + primary key and 02 + terminated index name + (secondary, primary).
// Compare the whole schema, not a hash; declaration order is significant.
let table (name: string) (key: Codec<'k>) (value: Codec<'v>) (indexes: Secondary<'v> list) =
    let catalog = join [|68uy; 1uy|] (encodeText name) [||]
    let rows = append catalog [|1uy|]
    let paths = Array.zeroCreate<Path<'v>> (List.length indexes)
    let mutable valid = name.Length > 0 && rows.Length <= 1024
    let mutable size = framedSize key.Id + framedSize value.Id
    List.iteri (fun i spec ->
        for j = 0 to i - 1 do
            if paths.[j].Spec.Name = spec.Name then valid <- false
        let prefix = join (append catalog [|2uy|]) (encodeText spec.Name) [||]
        if spec.Name.Length = 0 || prefix.Length + 2 > 1024 then valid <- false
        paths.[i] <- { Spec = spec; Prefix = prefix }
        size <- size + prefix.Length - rows.Length + framedSize spec.KeyId) indexes
    let schema = Array.zeroCreate<byte> size
    let mutable pos = frameInto schema 0 key.Id
    pos <- frameInto schema pos value.Id
    for j = 0 to paths.Length - 1 do
        let path = paths.[j]
        let len = path.Prefix.Length - rows.Length
        Array.blit path.Prefix rows.Length schema pos len
        pos <- pos + len
        pos <- frameInto schema pos path.Spec.KeyId
    { Key = key; Value = value; Catalog = catalog; Schema = schema; Rows = rows; Paths = paths; Valid = valid }

let private checkSchema tx (t: Table<'k,'v>) =
    if not t.Valid then Error Invalid
    else
        match BlockTree.get tx t.Catalog with
        | Error e -> Error e
        | Ok None -> Ok false
        | Ok (Some schema) -> if equal schema t.Schema then Ok true else Error Conflict

let private lookup tx (t: Table<'k,'v>) row =
    match BlockTree.get tx row with
    | Error e -> Error e
    | Ok None -> Ok None
    | Ok (Some raw) ->
        match t.Value.Decode raw with
        | Some v -> Ok (Some v)
        | None -> Error Corrupt

let get tx (t: Table<'k,'v>) key =
    match checkSchema tx t with
    | Error e -> Error e
    | Ok false -> Ok None
    | Ok true -> lookup tx t (append t.Rows (t.Key.Encode key))

let private maintain tx (path: Path<'v>) pk oldValue newValue =
    let insert value = BlockTree.put tx (join path.Prefix (path.Spec.Project value) pk) [||]
    match oldValue with
    | None ->
        match newValue with
        | Some value -> insert value
        | None -> Ok ()
    | Some old ->
        let before = path.Spec.Project old
        let entry = join path.Prefix before pk
        // Never silently orphan an entry if projection code changed under
        // the same name, even when the new secondary key compares equal.
        match BlockTree.get tx entry with
        | Error e -> Error e
        | Ok (Some marker) when marker.Length = 0 ->
            match newValue with
            | None -> BlockTree.remove tx entry
            | Some value ->
                let after = path.Spec.Project value
                if equal before after then Ok ()
                else
                    match BlockTree.remove tx entry with
                    | Error e -> Error e
                    | Ok () -> BlockTree.put tx (join path.Prefix after pk) [||]
        | _ -> Error Corrupt

let private change tx (t: Table<'k,'v>) key newValue =
    let result =
        match checkSchema tx t with
        | Error e -> Error e
        | Ok exists ->
            let pk = t.Key.Encode key
            let row = append t.Rows pk
            let previous =
                if not exists || t.Paths.Length = 0 then Ok None
                else lookup tx t row
            match previous with
            | Error e -> Error e
            | Ok oldValue ->
                let mutable status =
                    if exists then Ok () else BlockTree.put tx t.Catalog t.Schema
                let mutable i = 0
                while i < t.Paths.Length do
                    match status with
                    | Error _ -> i <- t.Paths.Length
                    | Ok () ->
                        status <- maintain tx t.Paths.[i] pk oldValue newValue
                        i <- i + 1
                match status with
                | Error e -> Error e
                | Ok () ->
                    match newValue with
                    | Some v -> BlockTree.put tx row (t.Value.Encode v)
                    | None -> BlockTree.remove tx row
    // Poison on any error, including errors outside the tree, so an ignored
    // failure can never commit a subset of the edits above.
    match result with
    | Ok () -> Ok ()
    | Error e -> BlockTree.cancel tx e

let put tx t key value = change tx t key (Some value)
let remove tx t key = change tx t key None

// All namespaces end in a byte below FF. End just beyond the prefix, not
// prefix + FF, which would miss keys beginning with FF.
let private range tx (prefix: byte[]) bound low high visit =
    let start = match low with Some x -> bound x | None -> prefix
    let stop =
        match high with
        | Some x -> bound x
        | None ->
            let next = Array.sub prefix 0 prefix.Length
            let last = next.Length - 1
            next.[last] <- next.[last] + 1uy
            next
    let mutable status = Ok ()
    let result = BlockTree.scan tx start (Some stop) (fun key value ->
        match visit key value with
        | Ok more -> more
        | Error e ->
            status <- Error e
            false)
    match result with Error e -> Error e | Ok () -> status

/// Ascending [low, high); None is unbounded. Return false to stop.
let scan tx (t: Table<'k,'v>) low high visit =
    match checkSchema tx t with
    | Error e -> Error e
    | Ok false -> Ok ()
    | Ok true ->
        let bound x = append t.Rows (t.Key.Encode x)
        range tx t.Rows bound low high (fun key raw ->
            let pk = Array.sub key t.Rows.Length (key.Length - t.Rows.Length)
            match t.Key.Decode pk, t.Value.Decode raw with
            | Some k, Some v -> Ok (visit k v)
            | _ -> Error Corrupt)

/// Non-unique: ties ordered by primary key. Resolve and verify each entry
/// against the same transaction, never a fresh read of the current root.
let scanIndex tx (t: Table<'k,'v>) (idx: Index<'v,'s>) low high visit =
    let mutable found = -1
    for i = 0 to t.Paths.Length - 1 do
        let spec = t.Paths.[i].Spec
        if spec.Name = idx.Definition.Name && equal spec.KeyId idx.Ordering.Id then found <- i
    if found < 0 then Error Invalid
    else
        match checkSchema tx t with
        | Error e -> Error e
        | Ok false -> Ok ()
        | Ok true ->
            let path = t.Paths.[found]
            let bound x = join path.Prefix (idx.Ordering.Encode x) [||]
            range tx path.Prefix bound low high (fun key marker ->
                match split key path.Prefix.Length with
                | Some (sk, pk) when marker.Length = 0 ->
                    match idx.Ordering.Decode sk, t.Key.Decode pk with
                    | Some s, Some k ->
                        match lookup tx t (append t.Rows pk) with
                        | Error e -> Error e
                        | Ok (Some v) when equal sk (path.Spec.Project v) -> Ok (visit s k v)
                        | _ -> Error Corrupt
                    | _ -> Error Corrupt
                | _ -> Error Corrupt)
