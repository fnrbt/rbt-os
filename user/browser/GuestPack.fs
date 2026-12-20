// Host-only compiler. Parse, but never evaluate, the page. Import the engine's
// slot assignment verbatim; no heap pointers or executable pages are shipped.
module GuestPack

open System
open System.Collections.Generic
open System.IO
open System.Text
open Js.Compile.JsIR
open GuestJs
module A = Js.Lang.Ast
module Css = Browser.CssParser
module Dom = Browser.Dom

let private names = eventImports ()

let private category (key: string) =
    let has (prefix: string) = key.StartsWith(prefix, StringComparison.Ordinal)
    if Array.contains key names then "bound guest events"
    elif has "os:" || key.EndsWith("_now_ms") || has "managed:browser_host_wait_ms" ||
         has "managed:js_atomic_wait" || has "managed:js_atomic_notify" || has "managed:js_sab_" then "OS memory/clock/wait"
    elif has "managed:browser_fetch_" || has "managed:browser_ws_" || has "managed:browser_rtc_" ||
         has "managed:browser_shared_" || has "managed:browser_engine_query" || has "managed:browser_media_" ||
         has "managed:browser_dom_" || has "managed:browser_view_stage_" then "delegated services"
    elif has "libm:" || has "managed:runtime_host_locale" || has "managed:runtime_host_collate" ||
         has "managed:num_format" || has "managed:browser_url_parse" then "ordinary libraries"
    else "engine/compiler runtime"

let private snapshot path (output: BinaryWriter) =
    AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetDirectoryName(path: string))
    Js.Runtime.Snapshot.validateForPublication path [||]
    use stream = File.OpenRead path
    use reader = new BinaryReader(stream)
    if Encoding.ASCII.GetString(reader.ReadBytes(8)) <> "BLV4SNAP" || reader.ReadInt32() <> 15 then
        failwith "Guest packer requires the BLV4 v15 relocation and import format"
    let align n = (n + 4095L) &&& ~~~4095L
    stream.Position <- 52L // magic, version, creation time and build key
    let mutable code = 0L
    for _ = 1 to reader.ReadInt32() do
        reader.ReadInt64() |> ignore
        code <- code + align (reader.ReadInt64())
    let codeEnd = align stream.Position + code
    stream.Position <- codeEnd
    let relocations = reader.ReadInt32()
    stream.Position <- stream.Position + int64 relocations * 26L
    let start = stream.Position
    let keys = Array.init (reader.ReadInt32()) (fun _ ->
        let key = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()))
        reader.ReadInt32() |> ignore // dense slot order checked by validateForPublication
        key)
    let size = int (stream.Position - start)
    stream.Position <- start
    output.Write(reader.ReadBytes(size))
    for name in names do output.Write(Array.findIndex ((=) name) keys)
    for label, count in Array.countBy category keys do eprintfn "[imports] %s: %d" label count

let private document html =
    let nodes = ResizeArray<string * string>()
    let styles = ResizeArray<Css.StyleSheetItem>()
    let scripts = ResizeArray<Program>()
    let rec walk node =
        match node with
        | Dom.Element ("style", _, [], [Dom.Text css]) -> styles.AddRange(Css.parse css)
        | Dom.Element ("script", _, [], [Dom.Text js]) ->
            scripts.Add(Js.Lang.Parser.parse js |> Js.Compile.JsAstToJsIR.compileProgram)
        | Dom.Element (("html" | "head" | "body"), _, [], children) -> List.iter walk children
        | Dom.Element (("main" | "div") as tag, _, attrs, children) ->
            let id = match attrs with [] -> "" | ["id", id] -> id | _ -> failwithf "Unsupported attributes: %A" attrs
            nodes.Add(tag, id)
            List.iter walk children
        | Dom.Text text when String.IsNullOrWhiteSpace text -> ()
        | _ -> failwithf "Unsupported document node: %A" node
    Browser.HtmlParser.parseStaticVmDocument html |> fst |> walk
    if nodes.Count > maxNodes || scripts.Count <> 1 then failwith "Need a bounded document with one classic script"
    nodes, styles, scripts.[0]

// node:class tokens are local to this document. Class 0 means unconditional.
let private selectors (nodes: ResizeArray<string * string>) =
    let classes = Dictionary<string,int>()
    let lookup id =
        if id = "" then failwith "Empty element id"
        nodes |> Seq.findIndex (fun (_, name) -> name = id)
    fun id name ->
        let node = lookup id
        if not (classes.ContainsKey name) then
            if classes.Count >= 31 || String.IsNullOrEmpty name || Seq.exists Char.IsWhiteSpace name then
                failwithf "Invalid or excessive DOM class: %s" name
            classes.Add(name, classes.Count + 1)
        (node <<< 8) ||| classes.[name]

let private stylesheet nodes styles token =
    let rules = ResizeArray<int * int * int[]>()
    for item in styles do
        match item with
        | Css.NormalRule { Selectors = [Css.Element "body"]; Declarations = [{ Property = "margin"; Value = Css.Length (0., _) }] } -> ()
        | Css.NormalRule rule ->
            let fields = Array.zeroCreate<int> 6
            for decl in rule.Declarations do
                if decl.Important then failwith "Unsupported !important declaration"
                let field i n = fields.[0] <- fields.[0] ||| (1 <<< (i-1)); fields.[i] <- n
                match decl.Property, decl.Value with
                | "position", Css.Keyword "absolute" -> ()
                | ("left" | "top" | "width" | "height") as name, Css.Length (n, "px") when n = floor n && n >= 0. && n < 65536. ->
                    field (match name with "left" -> 1 | "top" -> 2 | "width" -> 3 | _ -> 4) (int n)
                | ("background" | "background-color"), Css.Color (r,g,b,a) ->
                    field 5 (int r ||| (int g <<< 8) ||| (int b <<< 16) ||| (int a <<< 24))
                | _ -> failwithf "Unsupported CSS declaration: %A" decl
            for selector in rule.Selectors do
                for index, (tag, id) in Seq.indexed nodes do
                    let add rank value = if fields.[0] <> 0 then rules.Add(index * 3 + rank, value, fields)
                    match selector with
                    | Css.Element name -> if name = tag then add 0 (index <<< 8)
                    | Css.Id name -> if name = id then add 1 (index <<< 8)
                    | Css.Compound (Css.Id name, Css.Class cls) -> if name = id then add 2 (token id cls)
                    | _ -> failwithf "Unsupported CSS selector: %A" selector
        | _ -> failwithf "Unsupported stylesheet item: %A" item
    rules |> Seq.sortBy (fun (rank,_,_) -> rank) |> Seq.toArray

let private script (program: Program) token =
    let symbols = Dictionary<string,int>()
    let bindings = Dictionary<string,int * BindingKind>()
    let handlers = ResizeArray<string * FuncDef>()
    let code = ResizeArray<int>()
    let emit op arg = code.Add(op ||| (arg <<< 8))
    let simple op = emit op 0
    let forward op =
        let pos = code.Count
        simple op
        fun () -> code.[pos] <- op ||| ((code.Count - pos - 1) <<< 8)
    let intern (s: string) =
        if s = "" then atom
        elif s.Length = 1 && int s.[0] < 128 && s.[0] <> '\000' then atom + int s.[0]
        else
            if not (symbols.ContainsKey s) then symbols.Add(s, atom + 128 + symbols.Count)
            symbols.[s]
    let mutable parameter = None
    let rec expression expr =
        let unary value op = expression value; simple op
        let binary left right op = expression left; expression right; simple op
        match expr with
        | ELiteral (LString s) -> emit Op.Push (intern s)
        | ELiteral (LBool b) -> emit Op.Push (if b then jsTrue else jsFalse)
        | ELiteral (LNumber n) when n = floor n && n >= -32768. && n <= 32767. -> emit Op.Push (int n)
        | EVar name when Some name <> parameter -> emit Op.Read (fst bindings.[name])
        | EAssign (EVar name, value) when Some name <> parameter && snd bindings.[name] = Let ->
            expression value
            emit Op.Write (fst bindings.[name])
        | EUnary (A.Not, value) -> unary value Op.Not
        | EBinary (A.StrictEq, a, b) -> binary a b Op.Equal
        | EBinary (A.StrictNe, a, b) -> binary a b Op.Equal; simple Op.Not
        | EBinary (A.Add, a, b) -> binary a b Op.Plus
        | EBinary (A.Sub, a, b) -> binary a b Op.Minus
        | EBinary (A.Mul, a, b) -> binary a b Op.Times
        | EBinary ((A.Or | A.And) as op, a, b) ->
            expression a
            let finish = forward (if op = A.Or then Op.Or else Op.And)
            expression b
            finish ()
        | EConditional (test, yes, no) -> branch test (fun () -> expression yes) (fun () -> expression no)
        | ERead (EVar name, Named prop, false) when Some name = parameter ->
            match prop with
            | "key" -> simple Op.Key
            | "shiftKey" -> simple Op.Shift
            | "defaultPrevented" -> simple Op.Prevented
            | _ -> failwithf "Unsupported event property: %s" prop
        | ECall (ERead (EVar name, Named "preventDefault", false), Some _, [], Method, false) when Some name = parameter -> simple Op.Prevent
        | ECall (ERead (ERead (ECall (ERead (EVar "document", Named "getElementById", false), Some _,
                            [ELiteral (LString id)], Method, false), Named "classList", false), Named meth, false),
                   Some _, [ELiteral (LString cls)], Method, false) when parameter <> Some "document" ->
            let op =
                match meth with
                | "toggle" -> Op.Toggle | "add" -> Op.Add | "remove" -> Op.Remove | "contains" -> Op.Contains
                | _ -> failwithf "Unsupported classList method: %s" meth
            emit op (token id cls)
        | _ -> failwithf "Unsupported JsIR expression: %A" expr
    and branch test yes no =
        expression test
        let otherwise = forward Op.BranchFalse
        yes ()
        let finish = forward Op.Jump
        otherwise ()
        no ()
        finish ()
    let rec statement stmt =
        match stmt with
        | SBlock body -> List.iter statement body
        | SIf (test, yes, no) -> branch test (fun () -> List.iter statement yes) (fun () -> Option.iter (List.iter statement) no)
        | SExpr value -> expression value; simple Op.Drop
        | _ -> failwithf "Unsupported JsIR statement: %A" stmt
    for stmt in program.Body do
        match stmt with
        | SVarDecl decls ->
            for d in decls do
                if d.Kind = Var || d.Name = "document" || bindings.Count = maxVariables then failwithf "Unsupported binding: %A" d
                let slot = bindings.Count
                Option.iter (fun v -> expression v; emit Op.Write slot; simple Op.Drop) d.Value
                bindings.Add(d.Name, (slot, d.Kind))
        | SExpr (ECall (ERead (EVar "document", Named "addEventListener", false), Some _,
                        [ELiteral (LString (("keydown" | "keyup") as event)); EFunction fn], Method, false))
            when fn.Kind = Ordinary && fn.Parameters.Length = 1 && fn.RestParameter.IsNone ->
            handlers.Add(event, materializeFunction fn)
        | _ -> statement stmt
    let emitHandlers event =
        for name, fn in handlers do
            if name = event then
                parameter <- Some fn.Parameters.Head
                List.iter statement fn.Body
    let init = code.Count
    emitHandlers "keydown"
    let down = code.Count - init
    emitHandlers "keyup"
    bindings.Count, init, down, code

let pack path html =
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream)
    let word (v: int) = writer.Write(v)
    word magic
    snapshot path writer
    let nodes, styles, program = document html
    let token = selectors nodes
    let profile = token "tile" "right"
    let rules = stylesheet nodes styles token
    let variables, init, down, code = script program token
    word nodes.Count; word profile; word rules.Length; word variables; word init; word down; word code.Count
    for _, selector, fields in rules do word selector; Array.iter word fields
    for instruction in code do word instruction
    let image = stream.ToArray()
    if not (validate image) then failwith "Invalid or oversized guest JS image"
    eprintfn "[guest-js] %d instructions, %d CSS rules, %d bytes" code.Count rules.Length image.Length
    image

[<EntryPoint>]
let main args =
    match args with
    | [| snapshot; html; output |] -> File.WriteAllBytes(output, pack snapshot (File.ReadAllText html)); 0
    | _ -> invalidArg "args" "Expected SNAPSHOT HTML OUTPUT"
