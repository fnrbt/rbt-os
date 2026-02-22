/// CLI entry point for the F# → IR compiler
module Fsc.Main

open System
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open Fsc.Lower
open Fsc.IR
open Fsc.Flatten


let private findFSharpCore () =
    // Find FSharp.Core.dll from the NuGet packages used by this tool
    let fscAsmPath = typeof<FSharpChecker>.Assembly.Location
    let fscDir = Path.GetDirectoryName(fscAsmPath)
    let candidate = Path.Combine(fscDir, "FSharp.Core.dll")
    if File.Exists candidate then Some candidate
    else
        // Try the runtime's FSharp.Core
        let fsharpCoreAsm = typeof<unit>.Assembly.Location
        if File.Exists fsharpCoreAsm then Some fsharpCoreAsm
        else None

[<EntryPoint>]
let main argv =
    if argv.Length < 1 then
        eprintfn "Usage: fsc <file.fsx>"
        1
    else
        let filePath = Path.GetFullPath(argv.[0])
        if not (File.Exists filePath) then
            eprintfn "Error: File not found: %s" filePath
            1
        else

        let checker = FSharpChecker.Create(keepAssemblyContents=true)
        let source = File.ReadAllText(filePath)

        // Get project options for the script file
        let projOptions, diagnostics =
            checker.GetProjectOptionsFromScript(
                filePath,
                SourceText.ofString source,
                assumeDotNetFramework=false,
                useSdkRefs=true)
            |> Async.RunSynchronously

        // If there are issues with FSharp.Core resolution, patch the options
        let projOptions =
            match findFSharpCore() with
            | Some fscorePath ->
                let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                if hasRef then projOptions
                else
                    { projOptions with
                        OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
            | None -> projOptions

        for d in diagnostics do
            eprintfn "%s" (d.ToString())

        // Parse and check the project
        let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously

        // Report diagnostics
        let mutable hasErrors = false
        for d in results.Diagnostics do
            if d.Severity = FSharpDiagnosticSeverity.Error then
                hasErrors <- true
            eprintfn "%s" (d.ToString())

        if hasErrors then
            eprintfn "Compilation failed with errors."
            1
        else

        let gen = NameGen()

        match results.AssemblyContents.ImplementationFiles with
        | [] ->
            eprintfn "No implementation files found."
            1
        | files ->
            for file in files do
                let m = lowerFile gen file
                printfn "%s" (prettyPrintModule m)
                printfn ""
                let flat = flattenModule m
                printfn "=== Flat: %s ===" m.Name
                printfn "%s" (prettyPrint flat)
                printfn ""
                let lir = Fsc.LowerData.lowerExpr flat
                printfn "=== LIR: %s ===" m.Name
                printfn "%s" (Fsc.LIR.prettyPrint lir)
                printfn ""

                let closed = Fsc.ClosureConvert.convert lir
                printfn "=== Closure-converted: %s ===" m.Name
                printfn "%s" (Fsc.LIR.prettyPrint closed)
                printfn ""

                let stx = Fsc.LIRToSTX.convert closed
                printfn "=== STX: %s ===" m.Name
                printfn "%s" (Fsc.STX.prettyTerm stx)
                printfn ""

                let cps = Fsc.CpsEmit.emitFromSTX stx
                printfn "=== CPS: %s ===" m.Name
                printfn "%s" (Fsc.CPS.prettyPrint cps)
                printfn ""

                let linear = Fsc.Linearize.linearizeExpr cps
                printfn "=== Linear CPS: %s ===" m.Name
                printfn "%s" (Fsc.Linearize.prettyPrint linear)
                printfn ""

                let lowir = Fsc.LowerToLowIR.lowerExpr linear
                printfn "=== LowIR: %s ===" m.Name
                printfn "%s" (Fsc.LowIR.prettyPrint lowir)
                printfn ""

                let (code, typeDescs, stackMaps) = Fsc.CodeGen.compileWithRuntime Fsc.Asm.X64Backend.x64Backend lowir
                printfn "=== x64: %s === (%d bytes)" m.Name code.Length
                // Print hex dump
                for i in 0 .. code.Length - 1 do
                    if i > 0 && i % 16 = 0 then printfn ""
                    printf "%02x " code.[i]
                printfn ""
                printfn ""

                // Run the generated code
                printfn "=== Running ==="
                let result = Fsc.Runner.run code typeDescs stackMaps
                printfn "Result: %d" result
                printfn ""
            0
