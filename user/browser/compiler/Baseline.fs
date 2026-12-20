/// Image-time part of the freestanding JS compiler. Publish BaselineV4's real
/// threaded words in this image's JIT, not delegates into the build process.
module Baseline

open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open Microsoft.FSharp.Reflection
open Js.Asm
open Js.Asm.Machine
open Js.Asm.Jit
open Js.Runtime.Context
open Js.Lang.Lexer
module C = ContextOffsets
module FT = Js.Runtime.FuncTable
module B = Js.Compile.BaselineV4

// These are private to the compiler assembly. Resolve them only here, against
// the exact Js.dll from which the snapshot is loaded. A changed ABI fails the
// link, never the first guest use of a word.
let private flags = BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic
let private methodOf (t: Type) name =
    match t.GetMethod(name, flags) with
    | null -> failwithf "Missing compiler method %s.%s" t.FullName name
    | m -> m
let private baseline = typeof<B.CompileResult>.DeclaringType
let private parser = typeof<Token>.Assembly.GetType("Js.Lang.Parser", true)

let private grammar (h: TextWriter) binaryWord =
    let cases = FSharpType.GetUnionCases typeof<Token>
    fprintfn h "enum js_token {"
    for c in cases do fprintfn h "%s = %d," c.Name c.Tag
    fprintfn h "};"
    let spellings =
        [ "( ) [ ] { } . ... , : ; = == === ! != !== => + - * ** / % < > <= >= ? ?. ??"
          "++ -- & | ^ ~ && || << >> >>> += -= *= **= /= %= &= |= ^= <<= >>= >>>= &&= ||= ??=" ]
        |> String.concat " " |> fun s -> s.Split ' '
    let emitTokens name (strings: string seq) =
        fprintfn h "static const struct js_spelling %s[] = {" name
        for s in strings |> Seq.sortByDescending String.length do
            let tok = nextToken (create s)
            match tok.Token with
            | TIdent _ -> ()
            | t ->
                if tok.EndOffset <> s.Length then failwithf "Incomplete JS token: %s" s
                fprintfn h "{\"%s\",%d,%A}," (s.Replace("?", "\\?")) s.Length t
        fprintfn h "};"
    emitTokens "js_punctuation" spellings
    emitTokens "js_keywords" (cases |> Seq.map (fun c -> c.Name.Substring(1).ToLowerInvariant()))
    let op = (methodOf parser "tryBinaryOp").CreateDelegate<Func<Token,struct(Js.Lang.Ast.BinOp * int) voption>>()
    fprintfn h "static const struct js_binary js_ops[] = {"
    for c in cases do
        if c.GetFields().Length = 0 then
            let tok = FSharpValue.MakeUnion(c, [||]) :?> Token
            let spec = if tok = TStarStar then ValueSome(struct(Js.Lang.Ast.Exp, 11)) else op.Invoke tok
            match spec with
            | ValueSome(struct(kind, precedence)) ->
                let word = match tok with TAnd | TOr | TQuestionQuestion -> 0L | _ -> binaryWord kind
                fprintfn h "[%s]={%d,0x%xL}," c.Name (precedence + 4) word
            | ValueNone -> ()
    fprintfn h "[TEof]={0,0}};"
    fprintfn h "static const unsigned char js_assign_op[] = {"
    for c in cases do
        if c.Name.EndsWith("Assign") && c.Name <> "TAssign" then
            fprintfn h "[%s]=%s," c.Name (c.Name.Substring(0,c.Name.Length-6))
    fprintfn h "[TEof]=0};"
    // Generate the non-ASCII IdentifierStart/Part ranges from the lexer, not
    // the build machine's locale or the guest's C library.
    let lex = typeof<Token>.DeclaringType
    let start = (methodOf lex "isIdStart").CreateDelegate<Func<int,bool>>()
    let part = (methodOf lex "isIdPart").CreateDelegate<Func<int,bool>>()
    fprintfn h "static const struct { unsigned last, kind; } js_id_ranges[] = {"
    let mutable prev = -1
    for i = 128 to 0x10ffff do
        let kind = if start.Invoke i then 2 elif part.Invoke i then 1 else 0
        if kind <> prev && prev >= 0 then fprintfn h "{%d,%d}," (i-1) prev
        prev <- kind
    fprintfn h "{1114111,%d}};" prev

let export (jit: JitCompiler) =
    use h = File.CreateText "baseline_words.h"
    let emit name (value: int64) = fprintfn h "#define B4_%s 0x%xL" name value
    let word name args =
        let call = methodOf baseline name
        let addr = call.Invoke(null, Array.append [|box jit|] args) :?> int64
        if not (jit.ContainsExecAddress addr) then failwithf "Not an image word: %s" name
        addr
    let heap = Js.Runtime.Heap.get()
    // The global-binding words contain two absolute reads of a process-local
    // epoch each. Relocate just these generated blocks to a permanent VM cell.
    let epoch = heap.AllocPermanent 8
    Marshal.WriteInt64(epoch,1L)
    emit "Epoch" (int64 epoch)
    let old = baseline.GetProperty("globalLexicalEpochAddr", flags).GetValue(null) :?> int64
    for name in ["GlobalBindingReadIC"; "GlobalBindingTypeofReadIC"; "SemanticGlobalNamedWriteIC"] do
        let addr = word ("get" + name + "Word") [||]
        let _, stop = jit.CodeRanges |> Array.map (fun (p,n) -> int64 p,int64 p + int64 n) |> Array.find (fun (p,e) -> addr >= p && addr < e)
        let mutable patched = 0
        for at in addr .. stop - 8L do
            if Marshal.ReadInt64(nativeint at) = old then
                if not (jit.TryPatchExecAddress(at, BitConverter.GetBytes(int64 epoch))) then failwith "Epoch relocation failed"
                patched <- patched + 1
        if patched <> 2 then failwithf "Unexpected BLV4 epoch relocation count: %s: %d" name patched
        emit name addr
    for name in ["SemanticNamedReadIC"; "MethodNamedReadIC"; "SemanticNamedWriteIC"; "StrictNamedWriteIC"
                 "SemanticRead"; "MethodValueRead"; "SemanticWriteIC"; "StrictWriteIC"; "PropertyDeleteKey"
                 "GlobalVarDeclare"; "GlobalLexicalInit"; "GlobalBindingDelete"; "LoadEnvSlot"; "FunctionObject"
                 "CallFromStack"; "CallNoThisFromStack"; "ConstructNoThisFromStack"; "ArrayFromStack"
                 "SemanticObject"; "PushNumber"; "PushGlobalThis"; "SemanticThrow"; "Typeof"] do
        emit name (word ("get" + name + "Word") [||])
    for mode = 0 to 4 do emit ("Declaration" + string mode) (word "getGlobalDeclarationWord" [|box mode|])
    for name in ["js_not"; "js_bitnot"; "js_neg_runtime"; "to_number_runtime"; "to_numeric"; "to_string"; "js_increment"; "js_decrement"; "js_sloppy_this"] do
        emit name (word "getUnaryBuiltinWord" [|box name|])
    emit "StackOverflow" (word "getNullaryBuiltinWord" [|box "js_throw_stack_overflow"|])
    let throw = methodOf baseline "emitThrowBindingError"
    let signature = throw.GetParameters()
    let createWord = methodOf signature.[0].ParameterType "Word"
    for kind in FSharpType.GetUnionCases(signature.[1].ParameterType, flags) do
        let buf = createWord.Invoke(null, [|box true|])
        throw.Invoke(null, [|buf; FSharpValue.MakeUnion(kind,[||],flags)|]) |> ignore
        emit kind.Name (word "writePerfMappedBuffer" [|box kind.Name; buf|])
    emit "Collect" (word "compileCollectForInlineAllocationWord" [|box true|])
    emit "CollectPage" (word "compileCollectForInlineAllocationWord" [|box false|])
    emit "Define" (word "getMultiArgBuiltinWord" [|box "obj_define_own_data_by_name"; box 3|])
    emit "Create" (word "getUnaryBuiltinWord" [|box "obj_create"|])
    let runtimeSlot name intrinsic =
        let slot = Js.Compile.JsIR.intrinsicSlot intrinsic
        emit name (Js.IR.RuntimeContextLayout.RuntimeContextHeapSlotsBase + 8L*slot)
    runtimeSlot "Realm" Js.Lang.Ast.DirectEval
    runtimeSlot "DefineAccessor" Js.Lang.Ast.DefineAccessor
    runtimeSlot "DefineData" Js.Lang.Ast.DefineData
    runtimeSlot "SpreadAppend" Js.Lang.Ast.SpreadAppend
    runtimeSlot "ArrayAppend" Js.Lang.Ast.ArrayAppend
    emit "CopyDataProperties" Js.QuoteLang.JsHeap.IteratorIntrinsic.copyDataProperties
    emit "ObjectLiteralProto" Js.QuoteLang.JsHeap.IteratorIntrinsic.objectLiteralProto
    emit "EvaluateModule" Js.QuoteLang.JsHeap.IteratorIntrinsic.evaluateModule
    emit "DynamicImport" Js.QuoteLang.JsHeap.IteratorIntrinsic.dynamicImport
    let landing = createWord.Invoke(null, [|box false|])
    (methodOf baseline "emitB4CatchRestoreStub").Invoke(null,[|landing|]) |> ignore
    emit "Catch" (word "writePerfMappedBuffer" [|box "b4_catch"; landing|])
    grammar h (fun kind -> word "slowBinaryWordForOp" [|box kind|])
    let bytes name (code: byte[]) =
        fprintf h "static const unsigned char b4_%s[] = {" name
        for b in code do fprintf h "%d," b
        fprintfn h "};"
    let barrier = Masm.Asm()
    Js.IR.HeapCodegen.Barrier.emit barrier Reg.R2 Reg.R15 Reg.R15
    barrier.CheckResolved()
    bytes "barrier" (barrier.Buffer.ToArray())
    let saved = Js.IR.JitConvention.managedPreserved
    bytes "entry" (Array.concat [Masm.enterFrame(); Masm.push saved; Masm.load W64 false Reg.R14 (Mem.at Reg.R7 (int C.HeapBase)); Masm.load W64 false Reg.R12 (Mem.at Reg.R7 (int C.AllocPtr))])
    bytes "exit" (Array.concat [Masm.pop saved; Masm.leaveFrame(); Masm.ret()])
    let frame = [Reg.R12; Reg.R13; Reg.R14; Reg.R15]
    bytes "frame" (Array.append (Masm.enterFrame()) (Masm.push frame))
    bytes "return" (Array.concat [Masm.lea Reg.SP (Mem.at Reg.FP -(Abi.pushSize frame.Length)); Masm.pop frame; Masm.leaveFrame(); Masm.ret()])
    emit "True" Js.Value.Tagged.Tag.True
    emit "False" Js.Value.Tagged.Tag.False
    emit "Heap" (int64 heap.HeapBase)
    emit "Strings" (int64 heap.PermanentBase + int64 heap.PermanentUsed)
    let size = int64 (heap.PermanentBase - heap.HeapBase)
    emit "Limit" (int64 heap.PermanentBase + max 32768L (min (size/10L) (80L <<< 20)))
    emit "Functions" (int64 (FT.baseAddress()))
    emit "Metadata" FT.metaBaseAddress
    emit "FirstFunction" (int64 (FT.allocSlot()))
    emit "Arrow" (int64 (FT.metaPresent ||| FT.metaNoPrototype))
    emit "Ordinary" (int64 (FT.metaPresent ||| FT.metaConstructor))
    emit "Sloppy" (int64 FT.metaSloppyOrdinary)
    emit "ICSize" (int64 ICDataSlotSize)
    emit "ICLimit" (Js.Compile.IcSlots.getICSlotCount() + (32L <<< 20) / int64 ICDataSlotSize)
    emit "Intervals" (int64 JitCompiler.ExecIntervalTableAddress)
    emit "IntervalCount" (int64 JitCompiler.ExecIntervalCountAddress)
    for name,off in ["ICBase", C.ICDataBase; "ICCount", C.ICSlotCount; "Names", C.NameTableBase; "NameCount", C.NameTableCount
                     "NameCapacity", C.NameTableCapacity; "Map", C.NameMapBase; "MapCapacity", C.NameMapCapacity
                     "AllocPtr", C.AllocPtr; "AllocEnd", C.AllocEnd; "EntryRBP", C.EntryRBP; "Current", C.CurrentBaselineFtIdx
                     "StackLimit", C.StackLimit; "Handler", C.ExceptionHandlerChain; "Roots", C.GcRootSpillBase; "Exception", C.ExceptionValue] do
        emit name (int64 contextPtr + off)
