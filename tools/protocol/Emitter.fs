module Emitter

open Schema

// Quote schema identifiers, including keywords. Never splice an unrepresentable
// name into generated source (even when it came from compiled metadata).
let private ident (name: string) =
    if name.Length = 0 || name.EndsWith('`') || name.Contains("``") || Seq.exists System.Char.IsControl name then
        failwithf "invalid F# wire identifier %A" name
    if System.Char.IsAsciiLetterUpper name.[0] && Seq.forall System.Char.IsAsciiLetterOrDigit name then name
    else "``" + name + "``"

// Build both directions together so nested fields use exactly the same offsets.
// A grant has a kind, but occupies no data word in Wire.Frame.
type private Layout =
    { Writes: ResizeArray<string>
      Count: int
      Guard: string
      Values: string list }

let private layout qualify sources shapes =
    let writes = ResizeArray<string>()
    let checks = ResizeArray<string>()
    let mutable count = 0
    let mutable kind = 0
    let slot value =
        let i = count
        count <- i + 1
        writes.Add(sprintf "Wire.put frame %d %s" i value)
        sprintf "(Wire.word frame %d)" i
    let channel source target =
        kind <- 2
        writes.Add("Wire.attachChannel frame " + source)
        "(Wire.channel<" + target + "> frame)"
    let rec field source = function
        | Buffer ->
            kind <- 1
            writes.Add("Wire.attachBuffer frame " + source)
            "(Wire.buffer frame)"
        | Channel capability -> channel source (qualify capability)
        | OpaqueChannel -> channel source "unit"
        | Record (name, fields) ->
            let members =
                fields |> List.map (fun (label, shape) ->
                    let label = ident label
                    label + " = " + field (source + "." + label) shape)
            "({ " + String.concat "; " members + " } : " + qualify name + ")"
        | Enum (name, cases) ->
            let qualified = qualify name
            let encodeCases =
                cases
                |> List.map (fun (caseName, tag) -> sprintf "| %s.%s -> %d" qualified (ident caseName) tag)
                |> String.concat " "
            let word = slot ("(match " + source + " with " + encodeCases + ")")
            let tags = cases |> List.map snd |> List.sort
            let contiguous =
                match tags with
                | [] -> false
                | first :: _ -> tags |> List.mapi (fun i t -> t = first + i) |> List.forall id
            if contiguous then
                let lo = List.head tags
                let hi = List.last tags
                if lo = hi then checks.Add(sprintf "%s = %d" word lo)
                else checks.Add(sprintf "%s >= %d && %s <= %d" word lo word hi)
            else
                let alts = tags |> List.map (sprintf "%s = %d" word) |> String.concat " || "
                checks.Add("(" + alts + ")")
            let decodeCases =
                cases
                |> List.map (fun (caseName, tag) -> sprintf "| %d -> %s.%s" tag qualified (ident caseName))
                |> String.concat " "
            sprintf "(match %s with %s | _ -> failwith \"invalid wire enum\")" word decodeCases
        | Scalar "int" -> slot source
        | Scalar "bool" ->
            let word = slot ("(if " + source + " then 1 else 0)")
            checks.Add(sprintf "(%s = 0 || %s = 1)" word word)
            "(" + word + " = 1)"
        | Scalar ("int64" | "uint64" as ty) ->
            let lo = slot ("(int " + source + ")")
            let hi = slot ("(int (" + source + " >>> 32))")
            sprintf "(%s (uint64 (uint32 %s) ||| (uint64 (uint32 %s) <<< 32)))" ty lo hi
        | Scalar ty ->
            let word = slot ("(int " + source + ")")
            let bounds low high = checks.Add(sprintf "%s >= %d && %s <= %d" word low word high)
            match ty with
            | "byte" -> bounds 0 255
            | "int16" -> bounds -32768 32767
            | "uint16" -> bounds 0 65535
            | "uint32" -> ()
            | _ -> failwithf "unsupported wire scalar %s" ty
            sprintf "(%s %s)" ty word
    let values = List.map2 field sources shapes
    // Short-circuit on length before reading any word, and check every scalar
    // before materializing an attachment or entering a provider method.
    let header = sprintf "Wire.count frame = %d && Wire.kind frame = %d" count kind
    { Writes = writes; Count = count; Values = values
      Guard = String.concat " && " (Seq.append [header] checks) }

let private args names = "(" + String.concat ", " names + ")"

let emit (schema: Schema.File) (fingerprint: Schema.Contract -> int64) : string =
    let source = System.Text.StringBuilder()
    let line level format =
        Printf.kprintf (fun (text: string) -> source.Append(' ', level * 4).Append(text).Append('\n') |> ignore) format
    let blank () = source.Append('\n') |> ignore
    let qualify = ident
    let encode level id payload =
        line level "let frame = Wire.create abi (%d) %d" id payload.Count
        for write in payload.Writes do line level "%s" write
    let decode signature rejected operations branch =
        blank ()
        line 1 "let %s =" signature
        line 2 "if Wire.abi frame <> abi then %s" rejected
        line 2 "else"
        line 3 "match Wire.id frame with"
        for op, _, request, reply in operations do
            line 3 "| %d when %s ->" op.Id request.Guard
            branch op request.Values reply
        line 3 "| _ -> %s" rejected
    for contract in schema.Contracts do
        let ty = qualify contract.Name
        let operations =
            contract.Operations |> List.map (fun op ->
                let names = op.Args |> List.mapi (fun i _ -> "arg" + string i)
                let request = layout qualify names op.Args
                let reply = op.Reply |> Option.map (fun shape -> layout qualify ["result"] [shape])
                op, names, request, reply)
        blank ()
        line 0 "module %s =" (ident (contract.Name + "Codec"))
        line 1 "let abi = %dL" (fingerprint contract)
        blank ()
        if contract.IsInterface then
            line 1 "type private Proxy(transport: Wire.Transport) ="
            line 2 "interface %s with" ty
            for op, names, request, reply in operations do
                line 3 "member _.%s%s =" (ident op.Name) (args names)
                encode 4 op.Id request
                match reply with
                | None ->
                    line 4 "if not (transport.Send frame) then failwith \"wire send rejected\""
                | Some response ->
                    line 4 "match transport.Request frame with"
                    line 4 "| Microsoft.FSharp.Core.Option.Some frame when Wire.abi frame = abi && Wire.id frame = %d && %s ->" (-op.Id) response.Guard
                    line 5 "%s" (List.exactlyOne response.Values)
                    line 4 "| Microsoft.FSharp.Core.Option.Some frame ->"
                    line 5 "transport.Discard frame"
                    line 5 "failwith \"invalid wire reply\""
                    line 4 "| Microsoft.FSharp.Core.Option.None -> failwith \"wire request rejected\""
            blank ()
            line 1 "let client transport = Proxy(transport) :> %s" ty
            let dispatch = sprintf "dispatch (provider: %s) (frame: Wire.Frame) : Wire.Dispatch" ty
            decode dispatch "Wire.Rejected" operations (fun op values reply ->
                let call = "provider." + ident op.Name + args values
                match reply with
                | None ->
                    line 4 "%s" call
                    line 4 "Wire.Delivered"
                | Some response ->
                    line 4 "let result = %s" call
                    encode 4 (-op.Id) response
                    line 4 "Wire.Reply frame")
        else
            let case name values = ty + "." + ident name + (if List.isEmpty values then "" else args values)
            line 1 "let encode (value: %s) : Wire.Frame =" ty
            line 2 "match value with"
            for op, names, request, _ in operations do
                line 2 "| %s ->" (case op.Name names)
                encode 3 op.Id request
                line 3 "frame"
            let tryDecode = sprintf "tryDecode (frame: Wire.Frame) : %s option" ty
            decode tryDecode "Microsoft.FSharp.Core.Option.None" operations (fun op values _ ->
                line 4 "Microsoft.FSharp.Core.Option.Some (%s)" (case op.Name values))
    source.ToString()
