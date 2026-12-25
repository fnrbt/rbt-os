#load "../../rbt-compiler/ipc/MemPipe.fs"
#load "../../rbt-compiler/ipc/LinuxMemPipe.fs"
#load "../../browser/platform/src/RjsAbi.fs"

open System
open System.Diagnostics
open Platform.RjsAbi
open Rbt.Ipc.MemPipe
open Rbt.Ipc.LinuxMemPipe

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// 1. UTF-8 round-trip (ASCII + 2-byte + 3-byte + surrogate pair)
let sample = "hello \u00e9 \u4e2d \U0001F600"
let enc = utf8Encode sample
let dec = utf8Decode enc 0 enc.Length
check "utf8 roundtrip" (dec = sample)

// 2. End-to-end binary interop against Linux NativeAOT Js.CompilerWorker over RMP1 MemPipe
let worker = "/home/dave/Dev/rbt-os/.cache/dotnet-aot-musl/rjs-linux-x64/Js.CompilerWorker"
let pipe, childFd =
    match createPair "test-rjs-abi" 65536 64 with
    | Ok (p, cfd) -> p, cfd
    | Error e -> failwith ("createPair failed: " + e)
let psi = ProcessStartInfo(worker, "--mempipe-fd " + string childFd)
psi.UseShellExecute <- false
let proc = Process.Start(psi)
closeChildFd childFd

let runWorker (req: RjsCompileRequest) =
    match writeMessageBytes pipe.Endpoint 1u (encodeRequest req) with
    | Error e -> Error ("mempipe write: " + e)
    | Ok _ ->
        match readMessageBytes pipe.Endpoint 15000 with
        | Error e -> Error ("mempipe read: " + e)
        | Ok None -> Error "mempipe EOF"
        | Ok (Some (_k, respBytes)) -> decodeResponse respBytes

let builtinNames = [|
    "baseline_global_decl_check"; "baseline_global_decl_install"
    "baseline_global_lex_cell"; "baseline_global_lex_store"; "baseline_global_var_create"
    "baseline_named_get"; "baseline_named_set"; "baseline_named_set_strict"
    "computed_string_dynmap_get_ic"; "coro_save_frame"; "for_in_present"
    "gc_collect_minor"; "gc_heap_exhausted"
    "ic_populate_own_data"; "ic_populate_own_dynmap_key"; "ic_try_get_own_dynmap"
    "ic_try_set_own_dynmap"; "ic_try_set_own_dynmap_key"; "invoke_accessor_getter"
    "js_add_slow"; "js_add_slow_runtime"; "js_sub_slow"; "js_sub_slow_runtime"
    "js_mul_slow"; "js_mul_slow_runtime"; "js_div_slow"; "js_div_slow_runtime"
    "js_mod_slow_runtime"; "js_neg_runtime"; "js_not"; "js_bitand"; "js_bitnot"
    "js_bitor"; "js_bitxor"; "js_shl"; "js_shr"; "js_ushr"; "js_in"; "js_instanceof"
    "js_typeof"; "js_increment"; "js_decrement"; "js_construct_apply"; "js_sloppy_this"
    "js_throw_range_error"; "js_throw_stack_overflow"; "loose_eq"; "math_pow"
    "normalize_heap_value"; "num_from_f64_bits"; "objGetFunctionByName"; "obj_create"
    "obj_define_own_data_by_name"; "obj_get_by_name"; "obj_get_by_val"
    "obj_set_by_val"; "obj_set_by_val_strict"; "obj_integrity_level"
    "obj_keys_enum_proto"; "obj_set_prop"; "promise_get_state_any"; "promise_get_value_any"
    "reflect_delete_property"; "strictEqual"; "to_number"; "to_number_runtime"; "to_numeric"
    "to_boolean"; "to_string"; "num_format_host"; "num_format"
    "b4:call-rooted-stack"; "jsLessThan"; "jsLessOrEqual"
|]

let builtins =
    builtinNames
    |> Array.mapi (fun i nm -> { Name = nm; Flags = 0; AddressVa = 0x460000010000L + int64 i * 0x100L })

let mkReq kind mods edges entryIdx = {
    Kind = kind
    Flags = 0
    TargetArch = ArchX86_64
    CodeVaCursor = 0x460004000000L
    DataVaCursor = 0x560008000000L
    HeapBaseVa = 0x500000000620L
    PermBaseVa = 0x500040000000L
    PermFreeCursor = 0
    NextFuncIdx = 16
    NextSourceId = 1
    NextIcSlotIndex = 0
    NextShapeCounter = 1L
    FuncTableBaseVa = 0x520000000000L
    FuncMetaBaseVa = 0x528000000000L
    ActivationCountVa = 0x500100014000L
    IcDataBaseVa = 0x560070000000L
    ShapeTableBaseVa = 0x560080000000L
    ImportTableBaseVa = 0x530000400000L
    GlobalLexicalEpochVa = 0x560090000000L
    IcSlowGetVa = 0x460001001000L
    TypeErrorThrowVa = 0x460001002000L
    GcTrampolineVa = 0x460001003000L
    TypeErrorDiagBaseVa = 0x500100000000L
    ComputedKeyWriteFlagVa = 0x500100800130L
    TypedArrayFastCacheVa = 0x500122000000L
    NextSymbolId = 1
    EntryModuleIndex = entryIdx
    SourceShmBytes = 0
    Modules = mods
    Edges = edges
    Builtins = builtins
    ImportSlots = [||]
    NameSymbols = [||]
    WordCache = [||]
    GlobalIcs = [||]
}

// 2a. Classic script over MemPipe
let classicSrc =
    "function add(a, b) { return a + b; }\n" +
    "var o = { x: 20, y: 22 };\n" +
    "var sum = 0;\n" +
    "for (var i = 0; i < 4; i++) { sum = add(sum, o.x + o.y); }\n" +
    "sum;\n"
match runWorker (mkReq KindClassicScript [| { Url = "inline:test.js"; BaseUrl = "inline:"; SourceUtf8 = utf8Encode classicSrc; SourceId = 1; ShmSourceOffset = 0; ShmSourceLength = 0 } |] [||] 0) with
| Error e ->
    failed <- failed + 1
    printfn "FAIL classic decode: %s" e
| Ok r ->
    check "classic status ok" (r.Status = StatusOk)
    check "classic code=17441" (r.CodeBytes.Length = 17441)
    check "classic rodata=336" (r.RoDataBytes.Length = 336)

// 2b. ES module graph over the SAME persistent MemPipe worker
let depSrc = "export const base = 40; export function bump(n) { return n + base; }"
let entrySrc = "import { bump } from './dep.js'; export const answer = bump(2);"
let mods = [|
    { Url = "https://example.test/dep.js"; BaseUrl = "https://example.test/dep.js"; SourceUtf8 = utf8Encode depSrc; SourceId = 1; ShmSourceOffset = 0; ShmSourceLength = 0 }
    { Url = "https://example.test/entry.js"; BaseUrl = "https://example.test/entry.js"; SourceUtf8 = utf8Encode entrySrc; SourceId = 2; ShmSourceOffset = 0; ShmSourceLength = 0 }
|]
let edges = [| { ImporterIdx = 1; TargetIdx = 0; Specifier = "./dep.js" } |]
match runWorker (mkReq KindEsModuleGraph mods edges 1) with
| Error e ->
    failed <- failed + 1
    printfn "FAIL esm decode: %s" e
| Ok r ->
    check "esm status ok" (r.Status = StatusOk)
    check "esm code > 5000" (r.CodeBytes.Length > 5000)
    check "esm exports >= 1" (r.ModuleExports.Length >= 1)

// Shutdown worker cleanly over MemPipe
writeMessageBytes pipe.Endpoint 0u [||] |> ignore
pipe.Dispose()
proc.WaitForExit(3000) |> ignore
check "worker exited cleanly" (proc.HasExited && proc.ExitCode = 0)

printfn "[RJS-ABI-MEMPIPE] PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
