/// tools/hostbuild/gen: the host build's overlay generator.
///
///   gen OUTDIR FILE...
///
/// Every `[<RawOverlay>]` record declared in FILE... becomes, in a host copy of its file under OUTDIR (same
/// relative path), a class over a raw address: each field is a property whose get/set is a load/store at
/// the field's offset (HostLayer.OverlayAccess), with the layout rules of rbt's RawOverlay (declaration
/// order, natural alignment, [<Bits N>] packed in 32-bit containers) and a static `Size`. Only the type
/// DECLARATION text is replaced; code that uses the overlay is untouched. Files without overlays are not
/// copied. Writes OUTDIR/overlays.tsv (file, type, field, offset, width, bitOffset, bitWidth) and
/// OUTDIR/rewritten.txt (the files it rewrote). Parse-only: field base types are resolved from
/// primitive names plus the type abbreviations declared in FILE... (`type KPtr = int64<kva>`).
module Gen

open System
open System.IO
open System.Text
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

let checker = FSharpChecker.Create()

let parse (path: string) =
    let src = File.ReadAllText path
    let opts = { FSharpParsingOptions.Default with SourceFiles = [| path |]; ConditionalDefines = [ "HOST" ] }
    let res = checker.ParseFile(path, SourceText.ofString src, opts) |> Async.RunSynchronously
    if res.ParseHadErrors then
        for d in res.Diagnostics do eprintfn "gen: %s: %s" path d.Message
    src, res.ParseTree

let rec decls (d: SynModuleDecl) : SynModuleDecl list =
    match d with
    | SynModuleDecl.NestedModule(decls = ds) -> d :: List.collect decls ds
    | _ -> [ d ]

let moduleDecls (tree: ParsedInput) =
    match tree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
        modules |> List.collect (fun (SynModuleOrNamespace(decls = ds)) -> List.collect decls ds)
    | _ -> []

let attrNames (attrs: SynAttributes) =
    attrs |> List.collect (fun l -> l.Attributes) |> List.map (fun a -> (List.last a.TypeName.LongIdent).idText)

let isOverlayAttr (n: string) = n = "RawOverlay" || n = "RawOverlayAttribute"
let bitsOf (attrs: SynAttributes) =
    attrs |> List.collect (fun l -> l.Attributes) |> List.tryPick (fun a ->
        let n = (List.last a.TypeName.LongIdent).idText
        if n = "Bits" || n = "BitsAttribute" then
            match a.ArgExpr with
            | SynExpr.Paren(SynExpr.Const(SynConst.Int32 v, _), _, _, _)
            | SynExpr.Const(SynConst.Int32 v, _) -> Some v
            | _ -> failwithf "gen: [<Bits>] takes one int literal (%A)" a.Range
        else None)

/// Base primitive of a type: (primitive name, measured?)
let primitives =
    dict [ "byte", "byte"; "uint8", "byte"; "sbyte", "sbyte"; "int8", "sbyte"; "bool", "bool"
           "int16", "int16"; "uint16", "uint16"; "char", "char"; "int", "int32"; "int32", "int32"
           "uint32", "uint32"; "uint", "uint32"; "int64", "int64"; "uint64", "uint64"; "nativeint", "nativeint"
           "unativeint", "unativeint"; "float", "float"; "double", "float"
           "Byte", "byte"; "SByte", "sbyte"; "Boolean", "bool"; "Int16", "int16"; "UInt16", "uint16"; "Char", "char"
           "Int32", "int32"; "UInt32", "uint32"; "Int64", "int64"; "UInt64", "uint64"; "Double", "float" ]

let rec baseOf (abbrevs: Collections.Generic.IDictionary<string, SynType>) (t: SynType) : string * bool =
    match t with
    | SynType.LongIdent(SynLongIdent(id = ids)) ->
        let n = (List.last ids).idText
        match primitives.TryGetValue n with
        | true, p -> p, false
        | _ ->
            match abbrevs.TryGetValue n with
            | true, t' -> baseOf abbrevs t'
            | _ -> failwithf "gen: overlay field type '%s' is not a primitive or a known abbreviation" n
    | SynType.App(SynType.LongIdent(SynLongIdent(id = ids)), _, [ _measure ], _, _, _, _) ->
        let p, _ = baseOf abbrevs (SynType.LongIdent(SynLongIdent(ids, [], [])))
        p, true
    | SynType.Paren(t, _) -> baseOf abbrevs t
    | _ -> failwithf "gen: unsupported overlay field type %A" t

let widthOf = function
    | "byte" | "sbyte" | "bool" -> 1
    | "int16" | "uint16" | "char" -> 2
    | "int32" | "uint32" -> 4
    | _ -> 8

/// rbt RawOverlay.computeLayout, verbatim rules.
let layout (fields: (string * int * int option) list) =
    let alignUp n a = (n + a - 1) / a * a
    let mutable off = 0
    let mutable bitAccum = 0
    [ for name, width, bits in fields do
        match bits with
        | Some n ->
            if n < 1 || n > 32 then failwithf "gen: field '%s' has [<Bits %d>]" name n
            if bitAccum > 0 && bitAccum + n > 32 then
                off <- alignUp (off + 4) 4
                bitAccum <- 0
            elif bitAccum = 0 then off <- alignUp off 4
            yield name, off, 4, bitAccum, n
            bitAccum <- bitAccum + n
        | None ->
            if bitAccum > 0 then
                off <- off + 4
                bitAccum <- 0
            let at = alignUp off width
            yield name, at, width, 0, 0
            off <- at + width ]

/// Expression converting the raw zero-extended int64 `r` to a value of the field's type.
let fromRaw (prim: string) (measured: bool) (r: string) =
    let r = "(" + r + ")"
    let v =
        match prim with
        | "byte" -> sprintf "byte %s" r
        | "sbyte" -> sprintf "sbyte (int8 %s)" r
        | "bool" -> sprintf "(%s <> 0L)" r
        | "int16" -> sprintf "int16 %s" r
        | "uint16" -> sprintf "uint16 %s" r
        | "char" -> sprintf "char %s" r
        | "int32" -> sprintf "int32 %s" r
        | "uint32" -> sprintf "uint32 %s" r
        | "int64" -> r
        | "uint64" -> sprintf "uint64 %s" r
        | "nativeint" -> sprintf "nativeint %s" r
        | "unativeint" -> sprintf "unativeint %s" r
        | "float" -> sprintf "System.BitConverter.Int64BitsToDouble %s" r
        | p -> failwithf "gen: %s" p
    if not measured then "(" + v + ")"
    else
        match prim with
        | "int32" -> sprintf "(LanguagePrimitives.Int32WithMeasure (%s))" v
        | "int64" -> sprintf "(LanguagePrimitives.Int64WithMeasure (%s))" v
        | "float" -> sprintf "(LanguagePrimitives.FloatWithMeasure (%s))" v
        | "int16" -> sprintf "(LanguagePrimitives.Int16WithMeasure (%s))" v
        | "sbyte" -> sprintf "(LanguagePrimitives.SByteWithMeasure (%s))" v
        | p -> failwithf "gen: a measured %s overlay field is not supported" p

/// Expression converting value `v` of the field's type to int64 (low bits are what gets stored).
let toRaw (prim: string) (v: string) =
    match prim with
    | "bool" -> sprintf "(if %s then 1L else 0L)" v
    | "float" -> sprintf "System.BitConverter.DoubleToInt64Bits (float %s)" v
    | "char" -> sprintf "int64 (int %s)" v
    | _ -> sprintf "int64 %s" v

let generate (indent: string) (name: string) (fields: (string * string * string * bool * bool * int option) list) (tsv: StringBuilder) (file: string) =
    // fields: name, type text, prim, measured, mutable, bits
    let lay = layout (fields |> List.map (fun (n, _, p, _, _, b) -> n, widthOf p, b))
    let size = lay |> List.fold (fun acc (_, off, w, _, _) -> max acc (off + w)) 0
    let sb = StringBuilder()
    sb.AppendLine(sprintf "/// HOST BUILD (tools/hostbuild/gen): overlay %s as a class over a raw address; layout = rbt RawOverlay." name) |> ignore
    sb.AppendLine(sprintf "type %s(__address: int64) =" name) |> ignore
    sb.AppendLine("    member _.HostAddress = __address") |> ignore
    for ((fname, tyText, prim, measured, isMut, _), (_, off, w, bo, bw)) in List.zip fields lay do
        tsv.AppendLine(sprintf "%s\t%s\t%s\t%d\t%d\t%d\t%d" file name fname off w bo bw) |> ignore
        let read =
            if bw = 0 then sprintf "HostLayer.OverlayAccess.read __address %d %d" off w
            else sprintf "HostLayer.OverlayAccess.readBits __address %d %d %d" off bo bw
        let getter = sprintf "%s : %s = %s" "get ()" tyText (fromRaw prim measured read)
        if isMut then
            let write =
                if bw = 0 then sprintf "HostLayer.OverlayAccess.write __address %d %d (%s)" off w (toRaw prim "__v")
                else sprintf "HostLayer.OverlayAccess.writeBits __address %d %d %d (%s)" off bo bw (toRaw prim "__v")
            sb.AppendLine(sprintf "    member _.%s with %s and set (__v: %s) = %s" fname getter tyText write) |> ignore
        else
            sb.AppendLine(sprintf "    member _.%s with %s" fname getter) |> ignore
    sb.AppendLine(sprintf "    static member Size : int = %d" size) |> ignore
    // the declaration keeps the column of the `type` it replaces (nested modules)
    sb.ToString().TrimEnd().Split('\n') |> Array.mapi (fun i l -> if i = 0 then l else indent + l) |> String.concat "\n"

let textOfRange (src: string) (lineStarts: int[]) (r: range) =
    let a = lineStarts[r.StartLine - 1] + r.StartColumn
    let b = lineStarts[r.EndLine - 1] + r.EndColumn
    src.Substring(a, b - a)

[<EntryPoint>]
let main argv =
    // --tolerant (the meter): a file the generator cannot rewrite is reported and left as it is
    let tolerant = argv.Length > 0 && argv[0] = "--tolerant"
    let argv = if tolerant then argv[1..] else argv
    match List.ofArray argv with
    | outDir :: (_ :: _ as files) ->
        let root = Directory.GetCurrentDirectory()
        let parsed = files |> List.map (fun f -> let p = Path.GetFullPath f in p, parse p)
        // type abbreviations across all files: type X = T
        let abbrevs = Collections.Generic.Dictionary<string, SynType>()
        for (_, (_, tree)) in parsed do
            for d in moduleDecls tree do
                match d with
                | SynModuleDecl.Types(defs, _) ->
                    for SynTypeDefn(typeInfo = SynComponentInfo(longId = ids); typeRepr = repr) in defs do
                        match repr with
                        | SynTypeDefnRepr.Simple(SynTypeDefnSimpleRepr.TypeAbbrev(_, t, _), _) -> abbrevs[(List.last ids).idText] <- t
                        | _ -> ()
                | _ -> ()
        let tsv = StringBuilder("file\ttype\tfield\toffset\twidth\tbitOffset\tbitWidth\n")
        let rewritten = ResizeArray<string>()
        for (path, (src, tree)) in parsed do
            let lineStarts =
                let l = ResizeArray [ 0 ]
                src |> String.iteri (fun i c -> if c = '\n' then l.Add(i + 1))
                l.ToArray()
            let offset (line: int) (col: int) = lineStarts[line - 1] + col
            let edits = ResizeArray<int * int * string>()
            let rel = Path.GetRelativePath(root, path)
            try
             for d in moduleDecls tree do
                match d with
                | SynModuleDecl.Types(defs, declRange) ->
                    let overlays =
                        defs |> List.filter (fun (SynTypeDefn(typeInfo = SynComponentInfo(attributes = attrs))) ->
                            attrNames attrs |> List.exists isOverlayAttr)
                    if not overlays.IsEmpty then
                        if defs.Length > 1 then failwithf "gen: %s(%d): an overlay in a recursive `type .. and ..` group is not supported" rel declRange.StartLine
                        let def = defs.Head
                        let (SynTypeDefn(typeInfo = SynComponentInfo(attributes = attrs; longId = ids); typeRepr = repr; range = defRange)) = def
                        let name = (List.last ids).idText
                        let fields =
                            match repr with
                            | SynTypeDefnRepr.Simple(SynTypeDefnSimpleRepr.Record(_, fs, _), _) ->
                                fs |> List.map (fun (SynField(attributes = fattrs; idOpt = id; fieldType = ty; isMutable = isMut; range = _)) ->
                                    let fname = (Option.get id).idText
                                    let prim, measured = baseOf abbrevs ty
                                    fname, textOfRange src lineStarts ty.Range, prim, measured, isMut, bitsOf fattrs)
                            | _ -> failwithf "gen: %s: [<RawOverlay>] %s is not a record" rel name
                        let indent = String(' ', declRange.StartColumn)
                        let startPos =
                            match attrs with
                            | first :: _ -> min (offset first.Range.StartLine first.Range.StartColumn) (offset declRange.StartLine declRange.StartColumn)
                            | [] -> offset declRange.StartLine declRange.StartColumn
                        let endPos = offset defRange.EndLine defRange.EndColumn
                        edits.Add(startPos, endPos, generate indent name fields tsv rel)
                | _ -> ()
            with e when tolerant ->
                eprintfn "gen: %s: not rewritten: %s" rel e.Message
                edits.Clear()
            if edits.Count > 0 then
                let sb = StringBuilder(src)
                for (a, b, text) in edits |> Seq.sortByDescending (fun (a, _, _) -> a) do
                    sb.Remove(a, b - a).Insert(a, text) |> ignore
                let out = Path.Combine(outDir, rel)
                Directory.CreateDirectory(Path.GetDirectoryName out) |> ignore
                File.WriteAllText(out, sb.ToString())
                rewritten.Add rel
                eprintfn "gen: %s: %d overlay(s)" rel edits.Count
        Directory.CreateDirectory outDir |> ignore
        File.WriteAllText(Path.Combine(outDir, "overlays.tsv"), tsv.ToString())
        File.WriteAllLines(Path.Combine(outDir, "rewritten.txt"), rewritten)
        0
    | _ ->
        eprintfn "usage: gen OUTDIR FILE..."
        2
