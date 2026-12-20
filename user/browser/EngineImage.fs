// Link the browser's actual x64 snapshot and a freshly installed VM world into
// an ordinary static ELF. No document operation or page script runs at build time.
module EngineImage

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open Js.Runtime.Context
module C = Js.Runtime.Context.ContextOffsets
module L = Js.IR.RuntimeContextLayout
module Slots = Js.Asm.Memory.ImportSlots
module Wire = Browser.VmWire

let private page = 4096L
let private align n = (n + page - 1L) &&& -page
let private sideBase = 0x550000000000L
let private url = "https://tile.invalid/"

let private encode write =
    use stream = new MemoryStream()
    let writer = Wire.createWriter 4096 (1024 * 1024) (fun buffer n -> stream.Write(buffer, 0, n))
    write writer
    Wire.flushWriter writer
    stream.ToArray()

let private compileDocument html =
    let jit = Js.Program.ensureJitInitialized()
    // The page baseline embeds process-local stack maps and lazy compiler
    // callbacks. Use the same compiler's eager optimizing entry for AOT.
    let compile source =
        let thunk = Js.Compile.Compile.compileSource jit source
        let entry = int64 (Marshal.GetFunctionPointerForDelegate thunk)
        if not (jit.ContainsExecAddress entry) then failwith "Script is not native JIT code"
        entry
#if LIVE_BROWSER
    Baseline.export jit
#else
    let scripts = ResizeArray<string * int64>()
    let rec walk = function
        | Browser.Dom.Element ("script", _, attrs, children) ->
            let kind = attrs |> List.tryPick (fun (key, value) -> if key = "type" then Some value else None)
            match kind with
            | Some "module" -> failwith "Offline image requires inline classic scripts"
            | None | Some "" | Some "text/javascript" | Some "application/javascript" ->
                if attrs |> List.exists (fun (key, _) -> key = "src") then failwith "External scripts require a resource provider"
                let text = children |> List.map (function Browser.Dom.Text t -> t | _ -> failwith "Invalid script node") |> String.concat ""
                if text.Length > 0 then scripts.Add(text, compile text)
            | _ -> ()
        | Browser.Dom.Element (_, _, _, children) -> List.iter walk children
        | _ -> ()
    Browser.HtmlParser.parseStaticVmDocument html |> fst |> walk
    let restore = compile "document.getElementById('tile').classList.add('right')"
    let profile = compile "document.getElementById('tile').classList.contains('right')"
#endif
    let thunks = Js.Program.tryGetLoadedRuntimeThunkAddresses() |> Option.get |> Map.ofArray
    use h = File.CreateText "engine.h"
    let emit name (value: int64) = fprintfn h "#define %s 0x%xL" name value
    emit "CONTEXT" (int64 contextPtr)
    emit "DISPATCH" thunks.["engine-document-dispatch"]
    // VmEntry operation 1 sets __browserVmDomOperations. The installers
    // capture it, so they must run *in the guest* between operations 1 and 5.
    fprintfn h "static const long installers[] = {"
    for label in ["timer"; "promise"; "vm-dom"; "vm-turn"; "element-interfaces"; "fetch-xhr"; "fetch-transport"; "websocket"; "webrtc"] do
        fprintfn h "0x%xL," thunks.["quotelang-" + label + "-install"]
    fprintfn h "};"
#if !LIVE_BROWSER
    emit "RESTORE" restore
    emit "PROFILE" profile
    emit "JS_TRUE" Js.Value.Tagged.Tag.True
    emit "JS_FALSE" Js.Value.Tagged.Tag.False
#endif
    emit "INPUT" (int64 Browser.SharedMemory.EngineInputChainId)
    emit "SLOTS" Slots.TableBase
    emit "BLOCK_DATA" (int64 Js.QuoteLang.TypedPtr.Offsets.BlockData)
    emit "BLOCK_LENGTH" (int64 Js.QuoteLang.TypedPtr.Offsets.BlockLength)
    emit "BLOCK_TAG" (int64 Js.QuoteLang.TypedPtr.Offsets.BytesBlockTag)
    emit "STRING_DATA" (int64 Js.QuoteLang.TypedPtr.Sizes.StringHeader)
    emit "STRING_TAG" (int64 Js.Value.Tagged.HeapTag.String)
    emit "BASELINE_SITE" C.CurrentBaselineSite
    emit "STACK_LIMIT" C.StackLimit
    fprintfn h "static const int clear_fields[] = {"
    for off in [C.EntryRBP; C.ExceptionHandlerChain; C.ExceptionValue; C.GcRootSpillBase; C.GcRootSpillCount;
                C.AccessorGetterFn; C.AccessorThisObj; C.AccessorSetterFn; C.AccessorSetterThisObj;
                C.AccessorSetterValue; C.ProxyTarget; C.ProxyPropKey; C.ProxyReceiver] do fprintfn h "%d," off
    fprintfn h "};"
    let data name (bytes: byte[]) =
        fprintfn h "static const unsigned char %s[] = {" name
        for b in bytes do fprintf h "%d," b
        fprintfn h "};"
#if !LIVE_BROWSER
    data "open_request" (encode (fun w ->
        w.Byte 1; Wire.writeString w url; Wire.writeString w html
        for x in [320.; 200.; 1.] do Wire.writeFloat w x))
    data "tick_request" (encode (fun w ->
        w.Byte 2; for x in [320.; 200.; 1.; 0.; 0.] do Wire.writeFloat w x))
    for i = 0 to scripts.Count - 1 do data (sprintf "source%d" i) (Encoding.UTF8.GetBytes(fst scripts.[i]))
    fprintfn h "static const struct { const unsigned char *source; long size, entry; } scripts[] = {"
    for i = 0 to scripts.Count - 1 do fprintfn h "{source%d,sizeof source%d,0x%xL}," i i (snd scripts.[i])
    fprintfn h "};"
#endif
    fprintfn h "static const char *const imports[] = {"
    for (key, slot) in Slots.entries() do fprintfn h "[%d]=\"%s\"," slot key
    fprintfn h "};"
    fprintfn h "static void unavailable(const char *) __attribute__((noreturn));"
    for (_, slot) in Slots.entries() do fprintfn h "static void missing%d(void){ unavailable(imports[%d]); }" slot slot
    fprintfn h "static void (*const missing[])(void) = {"
    for (_, slot) in Slots.entries() do fprintfn h "missing%d," slot
    fprintfn h "};"

// Runtime-owned absolute reservations are part of the BLV4 ABI. The other
// native tables are pointed to by the context. Rebase those tables, never
// serialize a CLR allocation, malloc page, or delegate address around them.
let private tables () =
    let ctx off = readCtx64 (int off)
    let old = ctx C.OldGenEnd - ctx C.OldGenBase
    let count cap size = int64 cap * int64 size
    [ C.CardTableBase, int64 Js.Runtime.Gc.cardTableSize
      C.CardSummaryBase, ((ctx C.OldGenEnd - ctx C.HeapBase) >>> L.CardSummaryShift) + 16L
      L.GcObjectBitsBase, (old >>> 6) + 16L
      L.GcObjectCoverBase, ((old >>> L.CardShift) + 16L) * 4L
      C.ValidityCellBase, ctx C.ValidityCellLimit
      C.ConsoleOutputBase, 1048576L
      C.RegexScratchBase, ctx C.RegexScratchSize
      C.NativeRootTableBase, ctx C.NativeRootCount * 8L
      C.UcdBaseAddr, int64 Rbt.Unicode.UcdJit.dataLength
      C.NameTableBase, 64L <<< 20
      C.NameMapBase, 64L <<< 20
      C.ShapeTransitionBucketsBase, ShapePropPoolOffset + ShapePropPoolBytes
      C.ShapeTransitionEntriesBase, count NativeShapeTransitionEntryCapacity NativeShapeTransitionEntrySize
      C.HiddenShapeTransitionBucketsBase, count NativeHiddenShapeTransitionBucketCapacity NativeHiddenShapeTransitionBucketSize
      C.HiddenShapeEntriesBase, count NativeHiddenShapeEntryCapacity NativeHiddenShapeEntrySize + count NativeHiddenShapeTransitionEntryCapacity NativeHiddenShapeTransitionEntrySize
      C.HiddenSlotICEntriesBase, count NativeHiddenSlotICEntryCapacity NativeHiddenSlotICEntrySize
      C.AccessorSetterOverflowBucketsBase, count NativeAccessorSetterOverflowBucketCapacity NativeAccessorSetterOverflowBucketSize
      C.AccessorSetterOverflowEntriesBase, count NativeAccessorSetterOverflowEntryCapacity NativeAccessorSetterOverflowEntrySize ]

// ELF64 PT_LOADs, with zero tails for the VM's sparse address reservations.
// Linux can execute this exact file as well as the guest page-fault loader.
let private link (output: string) (jit: Js.Asm.Jit.JitCompiler) =
    let executable = File.ReadAllBytes "client"
    let u64 i = BitConverter.ToInt64(executable, i)
    let headers = ResizeArray<int * int64 * int64 * int64 * int64>()
    use file = File.Create output
    use writer = new BinaryWriter(file)
    file.Position <- 65536L
    let segment flags va memSize count write =
        if va % page <> 0L || count > memSize then failwith "Misaligned ELF segment"
        headers.Add(flags, file.Position, va, count, align memSize)
        write ()
        file.Position <- align file.Position
    for i = 0 to int (BitConverter.ToUInt16(executable, 56)) - 1 do
        let p = int (u64 32) + 56*i
        if BitConverter.ToInt32(executable,p) = 1 then
            let va = u64 (p+16)
            let prefix = va % page
            let count = u64 (p+32)
            segment (BitConverter.ToInt32(executable,p+4)) (va-prefix) (u64 (p+40)+prefix) (count+prefix) (fun () ->
                file.Position <- file.Position + prefix
                writer.Write(executable, int (u64 (p+8)), int count))
    let copy (address: int64) count = file.Write(ReadOnlySpan<byte>((nativeint address).ToPointer(), int count))
    for address, count in jit.CodeRanges do
        segment 5 (int64 address) (int64 count) (int64 count) (fun () -> copy (int64 address) count)
    let context = Array.zeroCreate<byte> ContextSize
    Marshal.Copy(contextPtr, context, 0, context.Length)
    let mutable next = sideBase
    let sides = tables() |> List.map (fun (field, bytes) ->
        let address = next
        next <- next + align bytes
        BitConverter.GetBytes(address).CopyTo(context,int field)
        address, readCtx64 (int field), bytes)
    BitConverter.GetBytes(int64 (Js.Runtime.Heap.get().FreePtr())).CopyTo(context,int C.AllocPtr)
    // Skip pages that have never been committed. Include swapped pages; a
    // residency-only probe (mincore) silently loses live data under pressure.
    use map = File.OpenRead "/proc/self/pagemap"
    let flags = Array.zeroCreate<byte> (65536*8)
    let sparse va source size =
        let mutable start = 0L
        let mutable used = 0L
        let flush finish =
            let count = used - start
            segment 6 (va+start) (finish-start) count (fun () ->
                if va + start = int64 contextPtr then
                    writer.Write context
                    copy (source + int64 ContextSize) (int (count - int64 ContextSize))
                else copy (source+start) (int count))
            start <- finish
            used <- finish
        if source % page <> 0L then used <- size
        elif va <> Slots.TableBase then
            map.Position <- source / page * 8L
            let mutable pos = 0L
            while pos < size do
                let n = int (min 65536L (align (size-pos) / page))
                map.ReadExactly(flags, 0, n*8)
                for i = 0 to n-1 do
                    if flags.[i*8+7] &&& 0xc0uy <> 0uy then
                        let len = min page (size-pos)
                        let span = ReadOnlySpan<byte>((nativeint (source+pos)).ToPointer(), int len)
                        if span.ContainsAnyExcept(0uy) then
                            if pos - used > 8192L then flush pos
                            used <- pos + len
                    pos <- pos + page
        flush (align size)
    // Admit only the compiler's fixed anonymous reservations. In particular
    // never include an adjacent CLR or application mapping in an image.
    let reserved lo hi =
        (lo = int64 contextPtr && hi <= lo + 0x80001000L) ||
        (lo >= 0x500100000000L && hi <= 0x500148000000L) ||
        (lo = 0x520000000000L && hi = lo + 0x100000000L) ||
        (lo = 0x528000000000L && hi = lo + 0x200000000L) ||
        (lo >= 0x530000000000L && hi <= Slots.TableBase) ||
        (lo = Slots.TableBase && hi = lo + int64 Slots.Capacity * 8L) ||
        (lo = 0x540000000000L && hi = lo + 0x400000000L)
    for line in File.ReadLines "/proc/self/maps" do
        let fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        let range = fields.[0].Split '-'
        let lo = Convert.ToInt64(range.[0],16)
        if lo >= int64 contextPtr && lo < sideBase then
            let hi = Convert.ToInt64(range.[1],16)
            if fields.Length <> 5 || fields.[1] <> "rw-p" || fields.[3] <> "00:00" || not (reserved lo hi) then
                failwithf "Unexpected VM reservation: %s" line
            sparse lo lo (hi-lo)
    for va, address, size in sides do sparse va address size
    // The optimizing backend embeds slot addresses as well as the arena
    // pointer in the context. Preserve the reservation's used prefix.
    let ic = Js.Compile.IcSlots.getICDataBase()
    let used = Js.Compile.IcSlots.getICSlotCount() * int64 ICDataSlotSize
    if used > 0L then sparse ic ic used
#if LIVE_BROWSER
    segment 6 (ic + align used) (32L <<< 20) 0L ignore
#endif
    if 64 + headers.Count*56 > 65536 then failwith "ELF program header limit exceeded"
    file.SetLength file.Position
    file.Position <- 0L
    writer.Write(executable, 0, 32)
    writer.Write 64L
    writer.Write 0L
    writer.Write 0
    writer.Write 64us
    writer.Write 56us
    writer.Write (uint16 headers.Count)
    writer.Write (Array.zeroCreate<byte> 6)
    for flags, offset, va, size, memory in headers do
        writer.Write 1
        writer.Write flags
        writer.Write offset
        writer.Write va
        writer.Write va
        writer.Write size
        writer.Write memory
        writer.Write page
    eprintfn "[engine-image] %d loads, %d bytes, %d import slots" headers.Count file.Length (Slots.entries().Length)

[<EntryPoint>]
let main args =
    let snapshot = Environment.GetEnvironmentVariable "JS_SNAPSHOT_LOAD"
    AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetDirectoryName snapshot)
    Environment.SetEnvironmentVariable("JS_DIRECT_OPTIMIZING", "1")
    Environment.SetEnvironmentVariable("JS_BASELINE_V4", "0")
    Environment.SetEnvironmentVariable("JS_LAZY_THRESHOLD", "2147483647")
    Environment.SetEnvironmentVariable("JS_HOT_TIER", "0")
    Js.Runtime.Snapshot.validateForPublication snapshot [| "engine-document-dispatch" |]
    App.EngineVm.Document.InitializeWorker()
    Js.Program.newWorldFromRuntimeImage()
#if LIVE_BROWSER
    compileDocument ""
#else
    compileDocument (File.ReadAllText args.[0])
#endif
    let cc = ProcessStartInfo("gcc")
    for arg in ["-std=gnu11"; "-O2"; "-ffreestanding"; "-fno-stack-protector"; "-fno-pie"; "-no-pie"; "-nostdlib";
                "-static"; "-mcmodel=large"; "-Wall"; "-Wextra"; "-Werror"; "-I."; "-Wl,-Ttext-segment=0x8000100000,--build-id=none";
                Path.Combine(__SOURCE_DIRECTORY__,"client.c")
#if LIVE_BROWSER
                "-DRBT_LIVE"; Path.Combine(__SOURCE_DIRECTORY__,"http/http.c"); "tls.a"
#endif
                "-o"; "client"] do cc.ArgumentList.Add arg
    use build = Process.Start cc
    build.WaitForExit()
    if build.ExitCode <> 0 then failwith "Native client link failed"
    link args.[1] (Js.Program.ensureJitInitialized())
    0
