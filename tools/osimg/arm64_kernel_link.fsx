// dotnet fsi --reference:$bin/FSharp.Core.dll --reference:$bin/Asm.dll tools/osimg/arm64_kernel_link.fsx
//   [--export-native NAME]... [--actor ID ACTOR.rbo]... INPUT.rbo OUTPUT.S
//
// Combine a freestanding AArch64 --kernel program (INPUT.rbo + .kernel.rbo + .runtime.rbo)
// and zero or more separately compiled private actors (each with its own .rbo + .kernel.rbo + .runtime.rbo)
// into one self-contained assembly file for `clang --target=aarch64-none-elf -c` and ld.lld.
// Exports: rt_kernel_start, arm_runtime_main, arm_actor_directory (consumed by os/rt_heap.fs).
open System
open System.Collections.Generic
open System.IO
open System.Text
open Js.Asm
open Js.Asm.AotObject
open Js.Asm.BackendInterface

let mainSymbol = "<main>"
let closureEntrySymbol = "rt_closure_entry"
let heapLiteralsSymbol = "__rbt_heap_literals"
let sectionNames = [ ".text"; ".rodata"; ".data" ]

type Definition = { Label: string; Def: SymbolDef }

type Input =
    { Path: string
      Module: AotModule
      Definitions: Dictionary<string, Definition> }

let mangle (prefix: string) (index: int) (name: string) =
    let b = StringBuilder(".L" + prefix + string index + "_")
    for c in name do
        if Char.IsAsciiLetterOrDigit c then b.Append c |> ignore
        else b.Append('_').Append((int c).ToString("X4")) |> ignore
    b.ToString()

let sectionBytes (m: AotModule) (section: string) =
    match section with
    | ".text" -> m.Text
    | ".rodata" -> m.Rodata
    | ".data" -> m.Data
    | other -> failwithf "unsupported section '%s'" other

let load (prefix: string) (index: int) (path: string) : Input =
    if not (File.Exists path) then failwithf "%s: module not found" path
    let m =
        try readModule (File.ReadAllBytes path)
        with ex -> failwithf "%s: %s" path ex.Message
    if m.Arch <> Target.Arm64 then failwithf "%s: target is %A, expected Arm64" path m.Arch
    if m.Text.Length % 4 <> 0 then failwithf "%s: .text size %d is not a multiple of 4" path m.Text.Length
    let definitions = Dictionary<string, Definition>(StringComparer.Ordinal)
    for s in m.Symbols do
        if not (List.contains s.Section sectionNames) then
            failwithf "%s: symbol '%s' is in unsupported section '%s'" path s.Name s.Section
        let size = (sectionBytes m s.Section).Length
        if s.Size < 0 || s.Offset < 0 || s.Offset > size - s.Size then
            failwithf "%s: symbol '%s' lies outside %s" path s.Name s.Section
        if s.Align < 0 || (s.Align &&& (s.Align - 1)) <> 0 || (s.Align > 1 && s.Offset % s.Align <> 0)
           || (s.Section = ".text" && s.Offset % 4 <> 0) then
            failwithf "%s: symbol '%s' is misaligned (%s+%d, alignment %d)" path s.Name s.Section s.Offset s.Align
        if not (definitions.TryAdd(s.Name, { Label = mangle prefix index s.Name; Def = s })) then
            failwithf "%s: ambiguous symbol '%s': defined twice" path s.Name
    for r in m.DataRelocations do
        if r.Section <> ".rodata" && r.Section <> ".data" then
            failwithf "%s: pointer relocation to '%s' in unsupported section '%s'" path r.Symbol r.Section
    { Path = path; Module = m; Definitions = definitions }

let collectExports (inputs: Input list) =
    let exports = Dictionary<string, struct (string * Definition)>(StringComparer.Ordinal)
    for input in inputs do
        for s in input.Module.Symbols do
            if s.IsExported && s.Name <> mainSymbol then
                match exports.TryGetValue s.Name with
                | true, struct (other, _) ->
                    failwithf "ambiguous symbol '%s': exported by %s and %s" s.Name other input.Path
                | _ -> exports.Add(s.Name, struct (input.Path, input.Definitions[s.Name]))
    exports

let tryResolve (exports: Dictionary<string, struct (string * Definition)>) (input: Input) (name: string) =
    match input.Definitions.TryGetValue name with
    | true, d -> Some d
    | _ ->
        match exports.TryGetValue name with
        | true, struct (_, d) -> Some d
        | _ when name.StartsWith("rbt_libm_", StringComparison.Ordinal) ->
            // Resolved by ld.lld against os/arch/arm64/virt.S + os/arch/arm64/libm.fs.
            Some
                { Label = name
                  Def =
                    { Name = name; Section = ".text"; Offset = 0; Size = 4
                      IsExported = true; IsNoAllocSysV = false; IsNoAllocSysVHelper = false; Align = 4 } }
        | _ -> None

let address (d: Definition) (addend: int64) =
    if addend = 0L then d.Label
    elif addend > 0L then d.Label + "+" + string addend
    else d.Label + string addend

let textPatch (input: Input) (resolve: string -> Definition) (r: SymbolReloc) : struct (int * int * string) =
    let code = input.Module.Text
    let pos = r.Site.Pos
    let reject (why: string) =
        failwithf "%s: %s: %A/%A site at .text+%d (symbol '%s')" input.Path why r.Kind r.Site.Kind pos r.Symbol
    let checkExtent size =
        if pos < 0 || pos % 4 <> 0 || pos > code.Length - size then reject "misaligned or out-of-bounds relocation"
    let target = resolve r.Symbol
    let value = address target r.Addend
    match r.Kind, r.Site.Kind with
    | CallRel, LongBranch ->
        checkExtent 4
        if target.Def.Section <> ".text" then reject ("branch into " + target.Def.Section)
        match Arm64Asm.readWord code pos &&& 0xFC000000u with
        | 0x94000000u -> struct (pos, 4, "bl " + value)
        | 0x14000000u -> struct (pos, 4, "b " + value)
        | _ -> reject "expected B or BL"
    | LeaRel, AddressOf ->
        checkExtent 4
        let word = Arm64Asm.readWord code pos
        let reg = int (word &&& 31u)
        if (word &&& 0x9F000000u) <> 0x10000000u || reg = 31 then reject "expected ADR"
        struct (pos, 4, sprintf "adr x%d, %s" reg value)
    | Abs64, Imm64 ->
        checkExtent Arm64Asm.MovImm64FixedSize
        let reg = int (Arm64Asm.readWord code pos &&& 31u)
        let isSequence =
            Arm64Asm.movImm64Fixed reg 0UL
            |> Array.indexed
            |> Array.forall (fun (i, expected) ->
                (Arm64Asm.readWord code (pos + 4 * i) &&& ~~~(0xFFFFu <<< 5)) = expected)
        if not isSequence || reg = 31 then reject "expected MOVZ, MOVK, MOVK, MOVK"
        let lines =
            [ sprintf "movz x%d, #:abs_g0_nc:%s" reg value
              sprintf "movk x%d, #:abs_g1_nc:%s" reg value
              sprintf "movk x%d, #:abs_g2_nc:%s" reg value
              sprintf "movk x%d, #:abs_g3:%s" reg value ]
        struct (pos, Arm64Asm.MovImm64FixedSize, String.concat "\n" lines)
    | _ -> reject "unsupported relocation"

let emitWords (b: StringBuilder) (code: byte[]) start finish =
    for line in start .. 32 .. finish - 1 do
        b.Append ".inst " |> ignore
        for pos in line .. 4 .. min finish (line + 32) - 1 do
            if pos > line then b.Append ',' |> ignore
            b.Append("0x").Append((Arm64Asm.readWord code pos).ToString("x8")) |> ignore
        b.Append '\n' |> ignore

let emitBytes (b: StringBuilder) (bytes: byte[]) start finish =
    let mutable i = start
    while i < finish do
        let mutable zeros = i
        while zeros < finish && bytes[zeros] = 0uy do zeros <- zeros + 1
        if zeros - i >= 16 then
            b.Append(".zero ").Append(zeros - i).Append('\n') |> ignore
            i <- zeros
        else
            let next = min finish (i + 32)
            b.Append(".byte ").Append(bytes[i]) |> ignore
            for j in i + 1 .. next - 1 do b.Append(',').Append(bytes[j]) |> ignore
            b.Append '\n' |> ignore
            i <- next

let emitSection (b: StringBuilder) (input: Input) (resolve: string -> Definition) (section: string) =
    let m = input.Module
    let bytes = sectionBytes m section
    let isText = section = ".text"
    let symbols = m.Symbols |> Array.filter (fun s -> s.Section = section)
    let patches = ResizeArray<struct (int * int * string)>()
    for s in symbols do patches.Add(struct (s.Offset, 0, input.Definitions[s.Name].Label + ":"))
    if isText then
        for r in m.Relocations do patches.Add(textPatch input resolve r)
    else
        for r in m.DataRelocations do
            if r.Section = section then
                patches.Add(struct (r.Offset, 8, ".xword " + address (resolve r.Symbol) r.Addend))
    if bytes.Length > 0 || patches.Count > 0 then
        let align = symbols |> Array.fold (fun a s -> max a s.Align) (if isText then 16 else 8)
        let directive = if section = ".rodata" then ".section .rodata,\"a\",%progbits" else section
        b.Append(directive).Append("\n.balign ").Append(align).Append('\n') |> ignore
        let emitRaw = if isText then emitWords else emitBytes
        let mutable cursor = 0
        for struct (offset, width, text) in patches |> Seq.sortBy (fun struct (offset, width, _) -> struct (offset, width)) do
            if offset < cursor || offset > bytes.Length - width then
                failwithf "%s: overlapping or out-of-bounds relocation at %s+%d: %s" input.Path section offset text
            emitRaw b bytes cursor offset
            b.Append(text).Append('\n') |> ignore
            cursor <- offset + width
        emitRaw b bytes cursor bytes.Length

let emitEntry (b: StringBuilder) (input: Input) (symbol: string) (name: string) =
    match input.Definitions.TryGetValue symbol with
    | true, d when d.Def.IsExported && d.Def.Section = ".text" && d.Def.Size > 0 ->
        b.Append(sprintf ".globl %s\n.type %s, %%function\n.set %s, %s\n.size %s, %d\n" name name name d.Label name d.Def.Size)
        |> ignore
    | _ -> failwithf "%s: missing exported function '%s'" input.Path symbol

let loadGroup (prefix: string) (inputPath: string) =
    let program = Path.GetFullPath inputPath
    let kernel = Path.ChangeExtension(program, ".kernel.rbo")
    let runtime = Path.ChangeExtension(program, ".runtime.rbo")
    let paths = [ program; kernel; runtime ]
    let inputs = paths |> List.mapi (load prefix)
    let exports = collectExports inputs
    let missing =
        [ for input in inputs do
            let referenced =
                Seq.append
                    (input.Module.Relocations |> Seq.map (fun r -> r.Symbol))
                    (input.Module.DataRelocations |> Seq.map (fun r -> r.Symbol))
            for name in Seq.distinct referenced do
                if (tryResolve exports input name).IsNone then sprintf "  '%s' (referenced by %s)" name input.Path ]
    if not missing.IsEmpty then failwithf "%s: missing symbols:\n%s" prefix (String.concat "\n" missing)
    inputs, exports

let link (actors: (uint64 * string) list) (inputPath: string) (outputPath: string) =
    let output = Path.GetFullPath outputPath
    let kernelInputs, kernelExports = loadGroup "rbt" inputPath
    let actorGroups =
        actors
        |> List.map (fun (id, path) ->
            let inputs, exports = loadGroup (sprintf "act%d_" id) path
            let mainDef =
                match inputs[0].Definitions.TryGetValue mainSymbol with
                | true, d -> d
                | _ -> failwithf "actor %d (%s): missing %s" id path mainSymbol
            let closureDef =
                match tryResolve exports inputs[1] closureEntrySymbol with
                | Some d -> d
                | None -> failwithf "actor %d (%s): missing %s" id path closureEntrySymbol
            let literalsDef =
                match inputs[0].Definitions.TryGetValue heapLiteralsSymbol with
                | true, d -> d
                | _ -> failwithf "actor %d (%s): missing %s" id path heapLiteralsSymbol
            id, inputs, exports, mainDef, closureDef, literalsDef)

    let b = StringBuilder("// Generated by tools/osimg/arm64_kernel_link.fsx.\n")
    for section in sectionNames do
        for input in kernelInputs do
            emitSection b input (fun name -> (tryResolve kernelExports input name).Value) section
        for _, inputs, exports, _, _, _ in actorGroups do
            for input in inputs do
                emitSection b input (fun name -> (tryResolve exports input name).Value) section

    // Actor directory for os/rt_heap.fs (rtActorOpen)
    b.Append(".section .rodata,\"a\",%progbits\n.balign 8\n.globl arm_actor_directory\narm_actor_directory:\n") |> ignore
    b.Append(sprintf ".xword %d\n" actorGroups.Length) |> ignore
    for id, _, _, mainDef, closureDef, literalsDef in actorGroups do
        b.Append(sprintf ".xword %d\n.xword %s\n.xword %s\n.xword %s\n" id mainDef.Label closureDef.Label literalsDef.Label) |> ignore

    emitEntry b kernelInputs[1] "rt_kernel_start" "rt_kernel_start"
    emitEntry b kernelInputs[0] mainSymbol "arm_runtime_main"
    b.Append ".section .note.GNU-stack,\"\",%progbits\n" |> ignore
    File.WriteAllText(output, b.ToString())
    let allInputs = kernelInputs @ (actorGroups |> List.collect (fun (_, ins, _, _, _, _) -> ins))
    let total section = allInputs |> List.sumBy (fun input -> (sectionBytes input.Module section).Length)
    printfn "%s: text=%d rodata=%d data=%d actors=%d" output (total ".text") (total ".rodata") (total ".data") actorGroups.Length

let rec parse actors = function
    | "--actor" :: id :: path :: rest ->
        parse ((UInt64.Parse id, path) :: actors) rest
    | [ input; output ] -> link (List.rev actors) input output
    | _ ->
        eprintfn "usage: arm64_kernel_link.fsx [--actor ID ACTOR.rbo]... INPUT.rbo OUTPUT.S"
        exit 2

try parse [] (fsi.CommandLineArgs |> Array.skip 1 |> Array.toList)
with ex ->
    eprintfn "arm64_kernel_link: error: %s" ex.Message
    exit 1
