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
let functions = 32
let literalBytes = 4096
let modules = [| "App"; "Library"; "First"; "Second" |]
let literalOffset id = PermanentAreaOffset + int64 (id * literalBytes)
let artifact folder id = Path.Combine(folder, modules.[id] + ".rbo")

// One fresh compiler process per output. Use the normal frontend and AOT backend,
// but install the host's table allocator and keep scalar globals on the heap.
let emit folder stdlib id =
    let source, args =
        match modules.[id] with
        | "App" -> [ "App.fs" ], [ 0L ]
        | "Library" -> [ stdlib; "Library.fs" ], [ 1L ]
        | "First" -> [ "Policy.fs" ], [ 3L; 0L ]
        | "Second" -> [ "Policy.fs" ], [ 4L; 1L ]
        | name -> failwithf "Unknown module %s" name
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
        if count = functions then failwith "Function range exhausted"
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
    if literals.Length > literalBytes then failwith "Literal range exhausted"
    let m = compileLowered opts { Program = low; Table = table; Literals = literals; Statics = TL.lastStaticsLayout (); Roots = TL.lastHeapEntryRoots () }
    File.WriteAllBytes(artifact folder id, writeModule m)
    printfn "%s: text=%d functions=%d literals=%d safepoints=%d" modules.[id] m.Text.Length count literals.Length (m.GcTable |> Array.sumBy (fun g -> g.Safepoints.Length))
