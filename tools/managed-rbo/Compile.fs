module ManagedRbo.Compile

open System.IO
open Js.IR
open Js.Asm.AotObject
open Js.Native.AotFrontDoor
open Js.Runtime.NativeHostLayout
module TL = Rbt.Compiler.FSharpFrontend.TypedLower
module HL = Js.IR.HighLang

// This host ABI assigns disjoint ranges before independent compilation. Both a
// closure's Smi table index and a literal's heap offset are *immediates*, not
// RBO relocations. Never decode instruction bytes to try to rebase those values.
open ManagedLink
let names = files ()
let guestCount = names.Length - 2
let literalOffset id = PermanentAreaOffset + int64 (id * literalBytes)
let artifact folder id = Path.Combine(folder, names.[id])

// One fresh compiler process per output. Use the normal frontend and AOT backend,
// but install the host's table allocator and keep scalar globals on the heap.
let private buildGuest label id alias slots literalLimit source args =
    let opts =
        { defaultOptions ("Api.fs" :: source) "main" with
            LiteralAreaOffset = literalOffset id
            EntryArgs = args }
    installPacks ()
    TL.setSourcePaths opts.Sources
    TL.staticScalarGlobals <- false
    TL.publishModuleRecord <- false // exported closures keep their own record alive
    let main = TL.buildEntryMain opts.Entry (opts.EntryArgs |> List.map (fun x -> HL.Lit(HL.LInt x)))
    let pool = LiteralPool(opts.LiteralAreaOffset, Js.QuoteLang.TypedPtr.StringObject.encode)
    CpsEmit.allocPermanentString <- pool.Intern
    LowerToLowIR.allocPermanentString <- pool.Intern
    CpsEmit.allocPermanentNumber <- fun f -> failwithf "No permanent number area for %g" f
    let first = id * functions
    let mutable count = 0
    LowerToLowIR.funcTableSymbol <- Some FunctionTableSymbol
    LowerToLowIR.funcTableRegister <- fun _ ->
        if count = slots then failwith "Function range exhausted"
        count <- count + 1
        first + count - 1
    let low =
        HighLangOptimize.optimizeModule { Main = main }
        |> Pipeline.compile
        |> Linearity.linearizeProgram
        |> fun x -> LowerToLowIR.lowerProgram x false false
    let table = Array.create count ""
    for KeyValue(name, index) in LowerToLowIR.getLinearityFuncTableIndices () do
        table.[index - first] <- name
    let literals = pool.Bytes
    if literals.Length + 8 > literalLimit then failwith "Literal range exhausted"
    let m = compileLowered opts { Program = low; Table = table; Literals = literals; Statics = TL.lastStaticsLayout (); Roots = TL.lastHeapEntryRoots () }
    let entry = m.Symbols |> Array.find (fun s -> s.Name = EntrySymbol)
    let tag = { entry with Name = alias }
    printfn "%s: text=%d functions=%d literals=%d safepoints=%d" label m.Text.Length count literals.Length (m.GcTable |> Array.sumBy (fun g -> g.Safepoints.Length))
    { m with Symbols = Array.append m.Symbols [| tag |] }

let private compile (output: string) id source args =
    let m = buildGuest (Path.GetFileName output) id (identity id) functions literalBytes source args
    File.WriteAllBytes(output, writeModule m)

// The compiler repeats each generated name in the symbol directory, GC
// table and closure relocations. Give private code short, deterministic
// names so the desktop package fits the 4 MiB JFS buffer class. Preserve
// the entry, ABI tag, data and imports; all relocations remain symbolic.
let appPkgEntry = "__managed_v1_app_pkg_1"

let private compactEntry entryName (m: AotModule) =
    let names = System.Collections.Generic.Dictionary<string, string>()
    let symbols = m.Symbols |> Array.mapi (fun i s ->
        if s.Section <> ".text" || s.Name = EntrySymbol || s.Name = entryName then s
        else
            let key = "$" + i.ToString("x")
            names.Add(s.Name, key)
            { s with Name = key })
    let rename key =
        match names.TryGetValue key with
        | true, value -> value
        | _ -> key
    { m with
        Symbols = symbols
        Relocations = m.Relocations |> Array.map (fun r -> { r with Symbol = rename r.Symbol })
        DataRelocations = m.DataRelocations |> Array.map (fun r -> { r with Symbol = rename r.Symbol })
        GcTable = m.GcTable |> Array.map (fun g -> { g with Name = rename g.Name }) }

let private compactDesktop m = compactEntry CompositImage.entryName m

let compositor sources =
    Rbt.Compiler.FSharpFrontend.TypedFrontend.defines <- [ CompilerDefine; "ADDR64" ]
    buildGuest "Composit.rbo" 0 CompositImage.entryName singleFunctions singleBytes sources [ 0L ]
    |> compactDesktop

let appPkg sources =
    Rbt.Compiler.FSharpFrontend.TypedFrontend.defines <- [ CompilerDefine; "ADDR64" ]
    buildGuest "AppPkg.rbo" 0 appPkgEntry singleFunctions singleBytes sources [ 0L ]
    |> compactEntry appPkgEntry

let emit folder stdlib id =
    let build = compile (artifact folder id) id
    match id with
    | 0 -> build [ "App.fs" ] [ 0L ]
    | 1 -> build [ stdlib; "Library.fs" ] [ int64 stdlibRoot ]
    | 2 -> build [ "Policy.fs" ] [ 3L; 0L ]
    | 3 -> build [ "Policy.fs" ] [ 4L; 1L ]
    | _ -> failwithf "Unknown module %d" id

let emitScene output =
    compile output 0 [ "../../../rbt-renderer/PixelRaster.fs"; "../../../rbt-wisp/Checkbox.fs"
                       "../../user/boxes/Widget.fs"; "Scene.fs" ] [ 0L ]
