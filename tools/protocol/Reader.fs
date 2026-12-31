module Reader

open System.Collections.Generic
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Schema

// The signature alone loses both the distinction between an implicit and
// explicit module and some parameter attributes (including [<Out>]).
let private checkSyntax = function
    | ParsedInput.ImplFile (ParsedImplFileInput(contents =
        [SynModuleOrNamespace(longId = [_]; kind = SynModuleOrNamespaceKind.NamedModule; decls = decls)])) ->
        for decl in decls do
            match decl with
            | SynModuleDecl.Open _ -> ()
            | SynModuleDecl.Types(types, _) ->
                for SynTypeDefn(typeRepr = repr; members = extra) in types do
                    if not extra.IsEmpty then failwith "Schema types cannot define extra members"
                    match repr with
                    | SynTypeDefnRepr.ObjectModel(_, members, _) ->
                        for memberDef in members do
                            match memberDef with
                            | SynMemberDefn.AbstractSlot(slotSig = SynValSig(arity = SynValInfo(groups, result))) ->
                                let check (SynArgInfo(attrs, optional, _)) =
                                    if optional || not attrs.IsEmpty then
                                        failwithf "Line %d: optional or attributed parameters are not supported" memberDef.Range.StartLine
                                groups |> List.iter (List.iter check)
                                check result
                            | _ -> failwithf "Line %d: expected only abstract methods, without inheritance" memberDef.Range.StartLine
                    | _ -> ()
            | _ -> failwithf "Line %d: expected only opens and schema type declarations" decl.Range.StartLine
    | _ -> failwith "Expected a single named top-level module (module Foo)"

let private checkFiles (wirePath: string) (schemaPath: string) =
    if Path.GetExtension schemaPath <> ".fs" || Path.GetExtension wirePath <> ".fs" then
        failwith "Expected ordinary .fs source files, not scripts"
    let checker = FSharpChecker.Create()
    let options =
        checker.GetProjectOptionsFromCommandLineArgs(schemaPath + ".fsproj",
            [| "--target:library"; "--targetprofile:netcore"; "--warnaserror+"; "-r:" + typeof<unit>.Assembly.Location |])
    let project = { options with SourceFiles = [|wirePath; schemaPath|] }
    let result = checker.ParseAndCheckProject project |> Async.RunSynchronously
    match result.Diagnostics |> Array.tryFind (fun d -> d.Severity = FSharpDiagnosticSeverity.Error) with
    | Some diagnostic -> failwith (string diagnostic)
    | None -> ()
    let parsing, _ = checker.GetParsingOptionsFromProjectOptions project
    let source = File.ReadAllText schemaPath |> SourceText.ofString
    let parsed = checker.ParseFile(schemaPath, source, parsing) |> Async.RunSynchronously
    checkSyntax parsed.ParseTree
    match result.AssemblySignature.Entities |> List.ofSeq |> List.partition (fun e -> e.DeclarationLocation.FileName = wirePath) with
    | [wire], [schema] when wire.LogicalName = "Wire" && schema.IsFSharpModule -> wire, schema
    | _ -> failwith "Expected Wire and one top-level schema module"

let private identifier name =
    if not (PrettyNaming.IsIdentifierName name) || PrettyNaming.DoesIdentifierNeedBackticks name then
        failwithf "Expected a plain F# identifier, got '%s'" name
    name

let private publicType (entity: FSharpEntity) =
    if not entity.Accessibility.IsPublic || not entity.RepresentationAccessibility.IsPublic ||
       entity.GenericParameters.Count <> 0 || entity.IsFSharpAbbreviation then
        failwithf "%s: expected a public non-generic type with public representation" entity.DisplayName
    identifier entity.LogicalName

let private frameworkName (entity: FSharpEntity) =
    // No user references are supplied. Never classify a source definition by
    // spelling alone, even if it shadows a framework namespace or type.
    if entity.Assembly.FileName.IsSome then entity.TryFullName else None

let private isUnitType (t: FSharpType) =
    t.HasTypeDefinition && frameworkName t.TypeDefinition = Some "Microsoft.FSharp.Core.Unit"

let private scalar = function
    | Some "System.Int32" -> Some "int"
    | Some "System.UInt32" -> Some "uint32"
    | Some "System.Int64" -> Some "int64"
    | Some "System.UInt64" -> Some "uint64"
    | Some "System.Boolean" -> Some "bool"
    | Some "System.Byte" -> Some "byte"
    | Some "System.Int16" -> Some "int16"
    | Some "System.UInt16" -> Some "uint16"
    | _ -> None

let private attributes where allowed (attrs: seq<FSharpAttribute>) =
    let seen = Dictionary<FSharpEntity, FSharpAttribute>()
    for attr in attrs do
        let kind = attr.AttributeType
        if not (List.contains kind allowed) then
            failwithf "%s: unsupported or misplaced attribute %s" where kind.DisplayName
        if not (seen.TryAdd(kind, attr)) then failwithf "%s: duplicate %s" where kind.DisplayName
    seen

let private operationId name index kind (attrs: Dictionary<FSharpEntity, FSharpAttribute>) =
    match attrs.TryGetValue kind with
    | false, _ -> index + 1
    | true, attr ->
        match List.ofSeq attr.ConstructorArguments with
        | [_, (:? int as id)] when id > 0 -> id
        | _ -> failwithf "%s: WireId must be in 1..2147483647" name

let private ordered (members: seq<FSharpMemberOrFunctionOrValue>) =
    // FCS enumerates methods by name; default wire IDs follow source order.
    members |> Seq.sortBy (fun m -> m.DeclarationLocation.StartLine, m.DeclarationLocation.StartColumn)

let read (wirePath: string) (schemaPath: string) : Schema.File =
    let wire, schema = checkFiles (Path.GetFullPath wirePath) (Path.GetFullPath schemaPath)
    let moduleName = publicType schema
    if List.contains moduleName ["Wire"; "System"; "Microsoft"] then failwithf "Reserved module name %s" moduleName
    attributes moduleName [] schema.Attributes |> ignore
    let wireType name = wire.NestedEntities |> Seq.find (fun t -> t.LogicalName = name)
    let protocol = wireType "ProtocolAttribute"
    let capability = wireType "CapabilityAttribute"
    let requestReply = wireType "RequestReplyAttribute"
    let wireId = wireType "WireIdAttribute"
    let buffer = wireType "SharedBuffer"
    let channel = wireType "Channel`1"
    let records = HashSet<FSharpEntity>()
    let enums = HashSet<FSharpEntity>()
    let capabilities = HashSet<FSharpEntity>()
    let contracts = ResizeArray<FSharpEntity>()
    for entity in schema.NestedEntities do
        let name = publicType entity
        match name with
        | "Wire" | "SharedBuffer" | "Channel" | "unit" | "int" | "int32" | "uint" | "uint32"
        | "int64" | "uint64" | "bool" | "byte" | "int16" | "uint16" ->
            failwithf "%s: schema declarations cannot shadow wire types" name
        | _ -> ()
        let markers =
            entity.Attributes |> Seq.filter (fun a ->
                match frameworkName a.AttributeType with
                | Some "Microsoft.FSharp.Core.StructAttribute"
                | Some "Microsoft.FSharp.Core.InterfaceAttribute"
                | Some "Microsoft.FSharp.Core.RequireQualifiedAccessAttribute"
                | Some "Microsoft.FSharp.Core.NoEqualityAttribute"
                | Some "Microsoft.FSharp.Core.NoComparisonAttribute" -> false
                | _ -> true)
            |> attributes name [protocol; capability]
        match markers.ContainsKey protocol, markers.ContainsKey capability with
        | true, false when entity.IsFSharpUnion -> contracts.Add entity
        | false, true when entity.IsInterface && entity.DeclaredInterfaces.Count = 0 ->
            capabilities.Add entity |> ignore
            contracts.Add entity
        | false, false when entity.IsFSharpRecord -> records.Add entity |> ignore
        | false, false when entity.IsFSharpUnion -> enums.Add entity |> ignore
        | _ -> failwithf "%s: expected a [<Protocol>] union, a [<Capability>] interface without inheritance, a fieldless enum union, or an immutable record" name
    if contracts.Count = 0 then failwith "No [<Protocol>] or [<Capability>] contracts found"

    let resolved = Dictionary<FSharpEntity, Shape>()
    let visiting = HashSet<FSharpEntity>()
    let rec shape where (source: FSharpType) =
        let t = source.StripAbbreviations()
        let unsupported () = failwithf "%s: unsupported wire %O" where source
        if not t.HasTypeDefinition || t.HasNullAnnotation then unsupported ()
        let entity = t.TypeDefinition
        if entity = channel then
            let argument = t.GenericArguments[0]
            let target = argument.StripAbbreviations()
            if isUnitType target && not argument.HasNullAnnotation && not target.HasNullAnnotation then OpaqueChannel
            elif target.HasTypeDefinition && capabilities.Contains target.TypeDefinition then
                Channel target.TypeDefinition.LogicalName
            else failwithf "%s: Channel requires unit or a [<Capability>] interface from this schema" where
        elif t.GenericArguments.Count <> 0 then unsupported ()
        elif entity = buffer then Buffer
        elif enums.Contains entity then enumShape entity
        elif records.Contains entity then record entity
        else
            match scalar (frameworkName entity) with
            | Some name -> Scalar name
            | None -> unsupported ()
    and enumShape (entity: FSharpEntity) =
        match resolved.TryGetValue entity with
        | true, value -> value
        | _ ->
            let name = entity.LogicalName
            if entity.UnionCases.Count = 0 then failwithf "%s: empty enum union" name
            let seenIds = HashSet<int>()
            let cases =
                entity.UnionCases
                |> Seq.mapi (fun index u ->
                    let caseName = identifier u.Name
                    if u.Fields.Count <> 0 then
                        failwithf "%s.%s: data-carrying unions must be marked [<Protocol>]; only fieldless enum unions are allowed as wire values" name caseName
                    let attrs = attributes (name + "." + caseName) [wireId] u.Attributes
                    let tag =
                        match attrs.TryGetValue wireId with
                        | false, _ -> index
                        | true, attr ->
                            match List.ofSeq attr.ConstructorArguments with
                            | [_, (:? int as id)] when id >= 0 -> id
                            | _ -> failwithf "%s.%s: enum WireId must be in 0..2147483647" name caseName
                    if not (seenIds.Add tag) then
                        failwithf "%s: duplicate enum WireId %d" name tag
                    caseName, tag)
                |> List.ofSeq
            let value = Enum(name, cases)
            resolved.Add(entity, value)
            value
    and field where (f: FSharpField) =
        let path = where + "." + f.Name
        if f.IsMutable || f.IsStatic || not f.Accessibility.IsPublic then failwithf "%s: expected an immutable public field" path
        if f.FieldAttributes.Count <> 0 || f.PropertyAttributes.Count <> 0 then failwithf "%s: field attributes are unsupported" path
        shape path f.FieldType
    and record (entity: FSharpEntity) =
        match resolved.TryGetValue entity with
        | true, value -> value
        | _ ->
            let name = entity.LogicalName
            if not (visiting.Add entity) then failwithf "%s: recursive records are unsupported" name
            let value = Record(name, [for f in entity.FSharpFields -> identifier f.Name, field name f])
            visiting.Remove entity |> ignore
            resolved.Add(entity, value)
            value
    for entity in enums do enumShape entity |> ignore
    for entity in records do record entity |> ignore

    let case index (u: FSharpUnionCase) =
        let name = identifier u.Name
        let attrs = attributes name [wireId] u.Attributes
        { Name = name; Id = operationId name index wireId attrs; Reply = None
          Args = [for f in u.Fields -> field name f]
          Labels = [for f in u.Fields -> if f.IsNameGenerated then "" else identifier f.Name] }

    let methodOp index (m: FSharpMemberOrFunctionOrValue) =
        let name = identifier m.LogicalName
        if not (m.IsMethod && m.IsDispatchSlot && m.IsInstanceMember && m.Accessibility.IsPublic) ||
           m.IsPropertyGetterMethod || m.IsPropertySetterMethod || m.GenericParameters.Count <> 0 ||
           m.CurriedParameterGroups.Count <> 1 then
            failwithf "%s: expected an abstract instance method, non-generic, with unit or tupled parameters" name
        let attrs = attributes name [wireId; requestReply] m.Attributes
        let args = m.CurriedParameterGroups[0]
        for p in args do
            if p.IsOptionalArg || p.IsInArg || p.IsOutArg || p.IsParamArrayArg || p.Attributes.Count <> 0 then
                failwithf "%s: optional, byref and attributed arguments are unsupported" name
        let result = m.ReturnParameter.Type.StripAbbreviations()
        let isUnit = isUnitType result
        if attrs.ContainsKey requestReply = isUnit then
            failwithf "%s: [<RequestReply>] is required exactly for non-unit results" name
        { Name = name; Id = operationId name index wireId attrs
          Args = [for p in args -> shape name p.Type]
          Labels = [for p in args -> p.Name |> Option.map identifier |> Option.defaultValue ""]
          Reply = if isUnit then None else Some (shape name result) }

    let contract (entity: FSharpEntity) =
        let operations =
            if entity.IsInterface then entity.MembersFunctionsAndValues |> ordered |> Seq.mapi methodOp |> List.ofSeq
            else entity.UnionCases |> Seq.mapi case |> List.ofSeq
        if operations.IsEmpty then failwithf "%s: empty contract" entity.LogicalName
        let names, ids = HashSet<string>(), HashSet<int>()
        for op in operations do
            if not (names.Add op.Name) then failwithf "%s: overloaded methods are unsupported" op.Name
            if not (ids.Add op.Id) then failwithf "%s: duplicate WireId %d" entity.LogicalName op.Id
        { Name = entity.LogicalName; IsInterface = entity.IsInterface; Operations = operations }
    { ModuleName = moduleName; Contracts = [for c in contracts -> contract c] }
