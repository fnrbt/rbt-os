/// Multi-function compilation orchestrator
/// Extracts function definitions, compiles each separately, builds function table
module Fsc.Compiler

open System.Runtime.InteropServices
open Fsc.Types
module L = Fsc.Linearize
module Low = Fsc.LowIR
module SA = Fsc.Asm.StructuredAsm
module BI = Fsc.Asm.BackendInterface

// ============================================================================
// Extract function definitions from linear CPS
// ============================================================================

type FuncInfo = {
    Name: string
    Params: string list
    Body: L.LExpr
}

/// Recursively extract all function definitions from a linear CPS expression
/// Returns (list of function defs, main expression with LetRec bodies preserved)
let rec extractFuncs (e: L.LExpr) : FuncInfo list * L.LExpr =
    match e with
    | L.LLetRec(defs, body) ->
        // Extract from function bodies AND get rewritten bodies
        let funcsWithRewritten = defs |> List.map (fun d ->
            let (nested, rewrittenBody) = extractFuncs d.Body
            ({ Name = d.Name; Params = d.Params; Body = rewrittenBody }, nested))
        let funcs = funcsWithRewritten |> List.map fst
        let nestedFuncs = funcsWithRewritten |> List.collect snd
        // Extract from the continuation body
        let (bodyFuncs, mainBody) = extractFuncs body
        (funcs @ nestedFuncs @ bodyFuncs, mainBody)

    // Walk through other nodes looking for nested LetRecs
    | L.LLetVal(v, value, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetVal(v, value, b))
    | L.LLetPrim(v, op, args, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetPrim(v, op, args, b))
    | L.LLetDup(v1, v2, src, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetDup(v1, v2, src, b))
    | L.LDrop(v, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LDrop(v, b))
    | L.LLetCall(v, t, fn, ta, rt, args, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetCall(v, t, fn, ta, rt, args, b))
    | L.LLetClosureCall(v, c, args, rt, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetClosureCall(v, c, args, rt, b))
    | L.LLetBuiltin(v, bn, args, rt, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetBuiltin(v, bn, args, rt, b))
    | L.LLetAlloc(v, tn, tag, fields, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetAlloc(v, tn, tag, fields, b))
    | L.LLetField(v, obj, idx, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetField(v, obj, idx, b))
    | L.LLetTag(v, obj, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetTag(v, obj, b))
    | L.LLetNewArray(v, ty, elems, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetNewArray(v, ty, elems, b))
    | L.LLetNewObj(v, ty, args, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetNewObj(v, ty, args, b))
    | L.LLetMakeClosure(v, fn, env, body) ->
        let (fs, b) = extractFuncs body
        (fs, L.LLetMakeClosure(v, fn, env, b))
    | L.LLetCont(k, ps, cb, body) ->
        let (fs1, cb') = extractFuncs cb
        let (fs2, b') = extractFuncs body
        (fs1 @ fs2, L.LLetCont(k, ps, cb', b'))
    | L.LIf(c, t, e2) ->
        let (fs1, t') = extractFuncs t
        let (fs2, e2') = extractFuncs e2
        (fs1 @ fs2, L.LIf(c, t', e2'))
    | L.LLetTry(body, cv, cc, inExpr) ->
        let (fs1, b') = extractFuncs body
        let (fs2, ie') = extractFuncs inExpr
        (fs1 @ fs2, L.LLetTry(b', cv, cc, ie'))
    // Terminal nodes
    | L.LAppCont _ | L.LHalt _ | L.LThrow _ -> ([], e)

// ============================================================================
// Compile all functions + main body
// ============================================================================

type CompiledModule = {
    Code: byte[]
    TypeDescs: ObjectLayout.TypeDescTable
    StackMaps: RtGc.StackMapEntry[]
    FuncTable: (string * int) list  // (name, offset in code buffer)
    FuncGcInfo: RtGc.FuncGcInfo[]   // per-function pointer slot info for caller frame scanning
}

/// Compile a linear CPS expression to a complete module
/// Extracts function definitions, compiles each, builds combined code buffer
let compileModule (backend: BI.IBackend) (runtimeFuncs: FuncInfo list) (linear: L.LExpr) : CompiledModule =
    // 1. Extract function definitions
    let (userFuncs, mainExpr) = extractFuncs linear
    let funcs = runtimeFuncs @ userFuncs

    // 2. Assign function IDs
    let funcIds = System.Collections.Generic.Dictionary<string, int>()
    funcs |> List.iteri (fun i f -> funcIds.[f.Name] <- i)

    let builtinIds = System.Collections.Generic.Dictionary<string, int>()
    // Register known runtime builtins
    builtinIds.["print_int_ln"] <- 0
    builtinIds.["print_int"] <- 1
    builtinIds.["print_str_ln"] <- 2
    builtinIds.["print_str"] <- 3
    builtinIds.["print_float_ln"] <- 4
    builtinIds.["print_float"] <- 5
    builtinIds.["string_eq"] <- 6
    builtinIds.["string_cmp"] <- 7
    builtinIds.["string_concat"] <- 8
    builtinIds.["int_to_str"] <- 9
    builtinIds.["string_contains"] <- 10
    builtinIds.["string_substr"] <- 11
    let typeDescs = ObjectLayout.TypeDescTable()

    // 3. Compile main body first (safepoint IDs start at 0)
    let mainLow = Fsc.LowerToLowIR.lowerExpr mainExpr
    eprintfn "[LOWIR main] %s" (Fsc.LowIR.prettyPrint mainLow)
    let (mainCode, mainStackMaps, mainPtrSlots) =
        CodeGen.compileFunction backend "main" mainLow [] funcIds builtinIds typeDescs true 0
    let mutable nextSmId = mainStackMaps.Length

    // 4. Compile each function body with globally unique safepoint IDs
    let compiledFuncs = funcs |> List.map (fun f ->
        let (lowDef, paramVregs) = Fsc.LowerToLowIR.lowerFun f.Name f.Params f.Body
        let (code, stackMaps, ptrSlots) =
            CodeGen.compileFunction backend f.Name lowDef.Body paramVregs funcIds builtinIds typeDescs false nextSmId
        nextSmId <- nextSmId + stackMaps.Length
        (f.Name, code, stackMaps, ptrSlots)
    )

    // 5. Layout: [main_code][func0_code][func1_code]...
    let mainOffset = 0
    let mutable currentOffset = mainCode.Length
    let funcOffsets = compiledFuncs |> List.map (fun (name, code, _, ptrSlots) ->
        let offset = currentOffset
        currentOffset <- currentOffset + code.Length
        (name, offset, code, ptrSlots))

    // 6. Build combined code buffer
    let totalSize = currentOffset
    let combinedCode = Array.zeroCreate totalSize
    System.Array.Copy(mainCode, 0, combinedCode, mainOffset, mainCode.Length)
    for (_, offset, code, _) in funcOffsets do
        System.Array.Copy(code, 0, combinedCode, offset, code.Length)

    // 7. Build function table (name → offset)
    let funcTable = funcOffsets |> List.map (fun (name, offset, _, _) -> (name, offset))

    // 8. Combine stack maps from all functions
    let allStackMaps = [|
        yield! mainStackMaps
        for (_, _, sms, _) in compiledFuncs do
            yield! sms
    |]

    // 9. Build per-function GC info for caller frame scanning
    let funcGcInfo : RtGc.FuncGcInfo[] = [|
        yield { CodeOffset = mainOffset; CodeSize = mainCode.Length; PointerSlots = mainPtrSlots }
        for (_, offset, code, ptrSlots) in funcOffsets do
            yield { CodeOffset = offset; CodeSize = code.Length; PointerSlots = ptrSlots }
    |]

    {
        Code = combinedCode
        TypeDescs = typeDescs
        StackMaps = allStackMaps
        FuncTable = funcTable
        FuncGcInfo = funcGcInfo
    }
