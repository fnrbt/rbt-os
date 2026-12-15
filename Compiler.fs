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

/// Extract all function definitions from a linear CPS expression.
/// Iterates the linear body chain to avoid stack overflow on deeply nested
/// sequences (env tuple approach can create thousands of Let nodes).
/// Returns (list of function defs, main expression with LetRec bodies preserved)
let rec extractFuncs (root: L.LExpr) : FuncInfo list * L.LExpr =
    let mutable accFuncs : FuncInfo list = []
    let mutable accFrames : (L.LExpr -> L.LExpr) list = []
    let mutable current = root
    let mutable isDone = false

    while not isDone do
        match current with
        | L.LLetRec(defs, body) ->
            let funcsWithRewritten = defs |> List.map (fun d ->
                let (nested, rewrittenBody) = extractFuncs d.Body
                ({ Name = d.Name; Params = d.Params; Body = rewrittenBody }, nested))
            accFuncs <- accFuncs @ (funcsWithRewritten |> List.map fst) @ (funcsWithRewritten |> List.collect snd)
            current <- body
        | L.LLetVal(v, value, body) ->
            accFrames <- (fun b -> L.LLetVal(v, value, b)) :: accFrames
            current <- body
        | L.LLetPrim(v, op, args, body) ->
            accFrames <- (fun b -> L.LLetPrim(v, op, args, b)) :: accFrames
            current <- body
        | L.LLetDup(v1, v2, src, body) ->
            accFrames <- (fun b -> L.LLetDup(v1, v2, src, b)) :: accFrames
            current <- body
        | L.LDrop(v, body) ->
            accFrames <- (fun b -> L.LDrop(v, b)) :: accFrames
            current <- body
        | L.LLetCall(v, t, fn, ta, rt, args, body) ->
            accFrames <- (fun b -> L.LLetCall(v, t, fn, ta, rt, args, b)) :: accFrames
            current <- body
        | L.LLetClosureCall(v, c, args, rt, body) ->
            accFrames <- (fun b -> L.LLetClosureCall(v, c, args, rt, b)) :: accFrames
            current <- body
        | L.LLetBuiltin(v, bn, args, rt, body) ->
            accFrames <- (fun b -> L.LLetBuiltin(v, bn, args, rt, b)) :: accFrames
            current <- body
        | L.LLetAlloc(v, tn, tag, fields, body) ->
            accFrames <- (fun b -> L.LLetAlloc(v, tn, tag, fields, b)) :: accFrames
            current <- body
        | L.LLetField(v, obj, idx, body) ->
            accFrames <- (fun b -> L.LLetField(v, obj, idx, b)) :: accFrames
            current <- body
        | L.LLetTag(v, obj, body) ->
            accFrames <- (fun b -> L.LLetTag(v, obj, b)) :: accFrames
            current <- body
        | L.LLetNewArray(v, ty, elems, body) ->
            accFrames <- (fun b -> L.LLetNewArray(v, ty, elems, b)) :: accFrames
            current <- body
        | L.LLetNewObj(v, ty, args, body) ->
            accFrames <- (fun b -> L.LLetNewObj(v, ty, args, b)) :: accFrames
            current <- body
        | L.LLetMakeClosure(v, fn, env, body) ->
            accFrames <- (fun b -> L.LLetMakeClosure(v, fn, env, b)) :: accFrames
            current <- body
        | L.LLetCont(k, ps, cb, body) ->
            let (fs1, cb') = extractFuncs cb
            accFuncs <- accFuncs @ fs1
            accFrames <- (fun b -> L.LLetCont(k, ps, cb', b)) :: accFrames
            current <- body
        | L.LIf(c, t, e2) ->
            let (fs1, t') = extractFuncs t
            let (fs2, e2') = extractFuncs e2
            accFuncs <- accFuncs @ fs1 @ fs2
            current <- L.LIf(c, t', e2')
            isDone <- true
        | L.LLetTry(body, cv, cc, inExpr) ->
            let (fs1, b') = extractFuncs body
            accFuncs <- accFuncs @ fs1
            accFrames <- (fun ie -> L.LLetTry(b', cv, cc, ie)) :: accFrames
            current <- inExpr
        | L.LAppCont _ | L.LHalt _ | L.LThrow _ ->
            isDone <- true

    // Rebuild expression by applying accumulated frames (innermost first)
    let result = accFrames |> List.fold (fun b frame -> frame b) current
    (accFuncs, result)

// ============================================================================
// Compile all functions + main body
// ============================================================================

type CompiledModule = {
    Code: byte[]
    TypeDescs: ObjectLayout.TypeDescTable
    StackMaps: RtGc.StackMapEntry[]
    FuncTable: (string * int) list  // (name, offset in code buffer)
    FuncGcInfo: RtGc.FuncGcInfo[]   // per-function pointer slot info for caller frame scanning
    StringPool: System.Collections.Generic.Dictionary<string, nativeint>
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

    // Crypto routines (Crypto.fs) get ids after the user functions. Only the
    // ones an image calls (plus their callees) are linked in, after the user
    // code; they are not in the function table (never called indirectly).
    let cryptoBase = funcs.Length
    let cryptoNames = Fsc.Asm.Crypto.routines |> List.map (fun (n, _, _) -> n) |> Array.ofList
    let cryptoNames = Array.append cryptoNames (Fsc.Asm.Crypto.aliases |> List.map fst |> Array.ofList)
    cryptoNames |> Array.iteri (fun k n -> if n.StartsWith "crypto_" then funcIds.["$crypto." + n] <- cryptoBase + k)
    let cryptoIndex = cryptoNames |> Array.mapi (fun k n -> (n, cryptoBase + k)) |> dict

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
    builtinIds.["win32_putc"] <- 12   // Win32 PE: slot filled with rt_putc helper
    let typeDescs = ObjectLayout.TypeDescTable()
    let sharedStringPool = System.Collections.Generic.Dictionary<string, nativeint>()

    // 3. Compile main body first (safepoint IDs start at 0)
    let mainLow = Fsc.LowerToLowIR.lowerExpr mainExpr
    let (mainCode, mainStackMaps, mainPtrSlots, mainCalls) =
        CodeGen.compileFunction backend "main" mainLow [] funcIds builtinIds typeDescs true 0 (Some sharedStringPool)
    let mutable nextSmId = mainStackMaps.Length

    // 4. Compile each function body with globally unique safepoint IDs
    let compiledFuncs = funcs |> List.map (fun f ->
        if System.Environment.GetEnvironmentVariable("FSC_DUMP_FUNC") = f.Name then
            eprintfn "=== FSC_DUMP_FUNC %s ===\n%s" f.Name (Fsc.Linearize.prettyPrint f.Body)
        let (lowDef, paramVregs) = Fsc.LowerToLowIR.lowerFun f.Name f.Params f.Body
        if System.Environment.GetEnvironmentVariable("FSC_DUMP_FUNC") = f.Name then
            eprintfn "=== FSC_DUMP_FUNC low %s params=%A ===\n%s" f.Name paramVregs (Fsc.LowIR.prettyPrint lowDef.Body)
        let (code, stackMaps, ptrSlots, calls) =
            CodeGen.compileFunction backend f.Name lowDef.Body paramVregs funcIds builtinIds typeDescs false nextSmId (Some sharedStringPool)
        nextSmId <- nextSmId + stackMaps.Length
        (f.Name, code, stackMaps, ptrSlots, calls)
    )

    // 5. Layout: [main_code][func0_code][func1_code]...
    let mainOffset = 0
    let mutable currentOffset = mainCode.Length
    let funcOffsets = compiledFuncs |> List.map (fun (name, code, _, ptrSlots, _) ->
        let offset = currentOffset
        currentOffset <- currentOffset + code.Length
        (name, offset, code, ptrSlots))

    // 5b. Crypto routines referenced by the code (and their callees), 64-byte aligned
    let usedCrypto =
        [ for (_, id) in mainCalls do if id >= cryptoBase then yield cryptoNames.[id - cryptoBase]
          for (_, _, _, _, calls) in compiledFuncs do
              for (_, id) in calls do if id >= cryptoBase then yield cryptoNames.[id - cryptoBase] ]
        |> List.distinct
    let cryptoParts =
        if usedCrypto.IsEmpty then []
        else
            Fsc.Asm.Crypto.closure usedCrypto |> List.map (fun n ->
                currentOffset <- (currentOffset + 63) &&& ~~~63
                let (code, calls) = Fsc.Asm.Crypto.assembleCached n
                let off = currentOffset
                currentOffset <- currentOffset + code.Length
                (n, off, code, calls |> List.map (fun (pos, callee) -> (pos, cryptoIndex.[callee]))))

    // 6. Build combined code buffer
    let totalSize = currentOffset
    let combinedCode = Array.zeroCreate totalSize
    System.Array.Copy(mainCode, 0, combinedCode, mainOffset, mainCode.Length)
    for (_, offset, code, _) in funcOffsets do
        System.Array.Copy(code, 0, combinedCode, offset, code.Length)
    for (_, offset, code, _) in cryptoParts do
        System.Array.Copy(code, 0, combinedCode, offset, code.Length)

    // 6b. Link direct calls: patch each `call rel32` with the displacement from
    // the end of the call instruction to the target function. Position
    // independent: only relative offsets within this one code buffer are used,
    // so it holds wherever the loader/UEFI stub places the code. The function
    // table stays: closures store absolute function pointers read from it, and
    // the OS copies it into each process context.
    let funcStart =
        let a = Array.create (cryptoBase + cryptoNames.Length) -1
        funcOffsets |> List.iteri (fun i (_, offset, _, _) -> a.[i] <- offset)
        for (n, off, _, _) in cryptoParts do a.[cryptoIndex.[n]] <- off
        a
    let linkCalls (codeOffset: int) (calls: (int * int) list) =
        for (pos, funcId) in calls do
            let fieldAt = codeOffset + pos
            let rel = funcStart.[funcId] - (fieldAt + 4)
            let bytes = System.BitConverter.GetBytes(int32 rel)
            System.Array.Copy(bytes, 0, combinedCode, fieldAt, 4)
    linkCalls mainOffset mainCalls
    List.iter2 (fun (_, offset, _, _) (_, _, _, _, calls) -> linkCalls offset calls) funcOffsets compiledFuncs
    for (_, offset, _, calls) in cryptoParts do linkCalls offset calls

    // 7. Build function table (name → offset)
    let funcTable = funcOffsets |> List.map (fun (name, offset, _, _) -> (name, offset))

    // 8. Combine stack maps from all functions
    let allStackMaps = [|
        yield! mainStackMaps
        for (_, _, sms, _, _) in compiledFuncs do
            yield! sms
    |]

    // 9. Build per-function GC info for caller frame scanning
    let funcGcInfo : RtGc.FuncGcInfo[] = [|
        yield { CodeOffset = mainOffset; CodeSize = mainCode.Length; PointerSlots = mainPtrSlots }
        for (_, offset, code, ptrSlots) in funcOffsets do
            yield { CodeOffset = offset; CodeSize = code.Length; PointerSlots = ptrSlots }
        // crypto routines: no pointer slots (never on the stack during a GC); sorted, after user code
        for (_, offset, code, _) in cryptoParts do
            yield { CodeOffset = offset; CodeSize = code.Length; PointerSlots = [||] }
    |]

    {
        Code = combinedCode
        TypeDescs = typeDescs
        StackMaps = allStackMaps
        FuncTable = funcTable
        FuncGcInfo = funcGcInfo
        StringPool = sharedStringPool
    }
