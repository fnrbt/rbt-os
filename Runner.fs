/// Runner: executable memory allocation and entry point
module Fsc.Runner

open System
open System.Runtime.InteropServices
open Fsc.RtContext
open Fsc.ObjectLayout

// ============================================================================
// Runtime builtin delegates (called from generated x64 code via builtin table)
// ============================================================================

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BuiltinDelegate = delegate of int64 -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Builtin2Delegate = delegate of int64 * int64 -> int64

let private printIntLn (n: int64) : int64 =
    Console.WriteLine(n)
    0L

let private printInt (n: int64) : int64 =
    Console.Write(n)
    0L

let private printStrLn (n: int64) : int64 =
    // n is a pointer to a string object: [hdr:8][length:8][UTF-8 bytes...]
    if n <> 0L then
        let ptr = nativeint n
        let byteLen = int (Marshal.ReadInt64(ptr, 8))
        let bytes : byte[] = Array.zeroCreate byteLen
        Marshal.Copy(ptr + 16n, bytes, 0, byteLen)
        Console.WriteLine(System.Text.Encoding.UTF8.GetString(bytes))
    else
        Console.WriteLine("<null>")
    0L

let private printStr (n: int64) : int64 =
    // n is a pointer to a string object: [hdr:8][length:8][UTF-8 bytes...]
    if n <> 0L then
        let ptr = nativeint n
        let byteLen = int (Marshal.ReadInt64(ptr, 8))
        let bytes : byte[] = Array.zeroCreate byteLen
        Marshal.Copy(ptr + 16n, bytes, 0, byteLen)
        Console.Write(System.Text.Encoding.UTF8.GetString(bytes))
    else
        Console.Write("<null>")
    0L

let private printFloatLn (bits: int64) : int64 =
    let f = BitConverter.Int64BitsToDouble(bits)
    Console.WriteLine(f)
    0L

let private printFloat (bits: int64) : int64 =
    let f = BitConverter.Int64BitsToDouble(bits)
    Console.Write(f)
    0L

let private readStringBytes (ptr: nativeint) : byte[] =
    let byteLen = int (Marshal.ReadInt64(ptr, 8))
    let bytes : byte[] = Array.zeroCreate byteLen
    Marshal.Copy(ptr + 16n, bytes, 0, byteLen)
    bytes

let private stringEq (a: int64) (b: int64) : int64 =
    if a = b then 1L  // same pointer
    elif a = 0L || b = 0L then 0L
    else
        let ba = readStringBytes (nativeint a)
        let bb = readStringBytes (nativeint b)
        if ba.Length <> bb.Length then 0L
        else
            let mutable eq = true
            for i in 0 .. ba.Length - 1 do
                if ba.[i] <> bb.[i] then eq <- false
            if eq then 1L else 0L

let private stringCmp (a: int64) (b: int64) : int64 =
    if a = b then 0L
    elif a = 0L then -1L
    elif b = 0L then 1L
    else
        let ba = readStringBytes (nativeint a)
        let bb = readStringBytes (nativeint b)
        let minLen = min ba.Length bb.Length
        let mutable result = 0
        let mutable i = 0
        while i < minLen && result = 0 do
            result <- int ba.[i] - int bb.[i]
            i <- i + 1
        if result <> 0 then int64 result
        elif ba.Length < bb.Length then -1L
        elif ba.Length > bb.Length then 1L
        else 0L

// ============================================================================
// Heap-aware allocation helper (uses thread-local context)
// ============================================================================

let private allocOnHeap (totalSize: int) : nativeint =
    let ctx = RtContext.getActiveContextPtr()
    let allocPtr = Marshal.ReadInt64(ctx + nativeint CtxOff.AllocPtr)
    let allocEnd = Marshal.ReadInt64(ctx + nativeint CtxOff.AllocEnd)
    if allocPtr + int64 totalSize > allocEnd then 0n
    else
        let ptr = nativeint allocPtr
        Marshal.WriteInt64(ctx + nativeint CtxOff.AllocPtr, allocPtr + int64 totalSize)
        ptr

let private stringConcat (a: int64) (b: int64) : int64 =
    // Allocate a new string object from the heap's bump allocator
    let ba = if a <> 0L then readStringBytes (nativeint a) else [||]
    let bb = if b <> 0L then readStringBytes (nativeint b) else [||]
    let totalLen = ba.Length + bb.Length
    let paddedLen = (totalLen + 7) &&& ~~~7
    let totalSize = 16 + paddedLen  // header + length + bytes
    let ptr = allocOnHeap totalSize
    if ptr = 0n then 0L
    else
        // Write header: kind=4 (string), slotCount=0, typeId=0
        let header = 4L ||| (int64 0 <<< 16)
        Marshal.WriteInt64(ptr, header)
        Marshal.WriteInt64(ptr + 8n, int64 totalLen)
        Marshal.Copy(ba, 0, ptr + 16n, ba.Length)
        Marshal.Copy(bb, 0, ptr + 16n + nativeint ba.Length, bb.Length)
        // Zero-pad
        for i in totalLen .. paddedLen - 1 do
            Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
        int64 ptr

let private intToStr (a: int64) : int64 =
    let s = string a
    let bytes = System.Text.Encoding.UTF8.GetBytes(s)
    let totalLen = bytes.Length
    let paddedLen = (totalLen + 7) &&& ~~~7
    let totalSize = 16 + paddedLen
    let ptr = allocOnHeap totalSize
    if ptr = 0n then 0L
    else
        Marshal.WriteInt64(ptr, 4L)  // header: kind=4 (string)
        Marshal.WriteInt64(ptr + 8n, int64 totalLen)
        Marshal.Copy(bytes, 0, ptr + 16n, totalLen)
        for i in totalLen .. paddedLen - 1 do
            Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
        int64 ptr

let private stringSubstr3 (strPtr: int64) (startIdx: int64) (endIdx: int64) : int64 =
    if strPtr = 0L then 0L
    else
        let ba = readStringBytes (nativeint strPtr)
        let s = int startIdx
        let e = min (int endIdx + 1) ba.Length  // F# slicing is inclusive
        if s >= e || s >= ba.Length then
            // Return empty string
            let ptr = allocOnHeap 16
            if ptr = 0n then 0L
            else
                Marshal.WriteInt64(ptr, 4L)
                Marshal.WriteInt64(ptr + 8n, 0L)
                int64 ptr
        else
            let subBytes = ba.[s..e-1]
            let totalLen = subBytes.Length
            let paddedLen = (totalLen + 7) &&& ~~~7
            let totalSize = 16 + paddedLen
            let ptr = allocOnHeap totalSize
            if ptr = 0n then 0L
            else
                Marshal.WriteInt64(ptr, 4L)
                Marshal.WriteInt64(ptr + 8n, int64 totalLen)
                Marshal.Copy(subBytes, 0, ptr + 16n, totalLen)
                for i in totalLen .. paddedLen - 1 do
                    Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
                int64 ptr

let private stringContains (strPtr: int64) (subPtr: int64) : int64 =
    if strPtr = 0L || subPtr = 0L then 0L
    else
        let a = System.Text.Encoding.UTF8.GetString(readStringBytes (nativeint strPtr))
        let b = System.Text.Encoding.UTF8.GetString(readStringBytes (nativeint subPtr))
        if a.Contains(b) then 1L else 0L

// Keep delegate references alive to prevent GC collection
let private builtinDelegates1 : BuiltinDelegate[] = [|
    BuiltinDelegate(printIntLn)    // index 0: print_int_ln
    BuiltinDelegate(printInt)      // index 1: print_int
    BuiltinDelegate(printStrLn)    // index 2: print_str_ln
    BuiltinDelegate(printStr)      // index 3: print_str
    BuiltinDelegate(printFloatLn)  // index 4: print_float_ln
    BuiltinDelegate(printFloat)    // index 5: print_float
|]

let private builtinDelegates2 : Builtin2Delegate[] = [|
    Builtin2Delegate(stringEq)     // index 6: string_eq
    Builtin2Delegate(stringCmp)    // index 7: string_cmp
    Builtin2Delegate(stringConcat) // index 8: string_concat
|]

type private Builtin3Delegate = delegate of int64 * int64 * int64 -> int64

let private builtinDelegates3 : BuiltinDelegate[] = [|
    BuiltinDelegate(intToStr)      // index 9: int_to_str
|]

let private builtinDelegates4 : Builtin2Delegate[] = [|
    Builtin2Delegate(stringContains) // index 10: string_contains
|]

let private builtinDelegates5 : Builtin3Delegate[] = [|
    Builtin3Delegate(stringSubstr3)  // index 11: string_substr
|]

/// Build the builtin function pointer table (not wired to any context)
let private buildBuiltinTable () : nativeint * int =
    let numBuiltins = builtinDelegates1.Length + builtinDelegates2.Length + builtinDelegates3.Length + builtinDelegates4.Length + builtinDelegates5.Length
    let table = Marshal.AllocHGlobal(numBuiltins * 8)
    let mutable idx = 0
    let inline addDelegate (d: System.Delegate) =
        let fptr = Marshal.GetFunctionPointerForDelegate(d)
        Marshal.WriteInt64(table + nativeint (idx * 8), int64 fptr)
        idx <- idx + 1
    for d in builtinDelegates1 do addDelegate d
    for d in builtinDelegates2 do addDelegate d
    for d in builtinDelegates3 do addDelegate d
    for d in builtinDelegates4 do addDelegate d
    for d in builtinDelegates5 do addDelegate d
    (table, numBuiltins)

// ============================================================================
// Executable memory (Linux mmap)
// ============================================================================

[<DllImport("libc", SetLastError=true)>]
extern nativeint mmap(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)

[<DllImport("libc", SetLastError=true)>]
extern int munmap(nativeint addr, unativeint length)

let private PROT_READ = 1
let private PROT_WRITE = 2
let private PROT_EXEC = 4
let private MAP_PRIVATE = 0x02
let private MAP_ANONYMOUS = 0x20

let allocExecutable (size: int) : nativeint =
    let prot = PROT_READ ||| PROT_WRITE ||| PROT_EXEC
    let flags = MAP_PRIVATE ||| MAP_ANONYMOUS
    let ptr = mmap(0n, unativeint size, prot, flags, -1, 0L)
    if ptr = nativeint -1 then
        failwithf "mmap failed: %d" (Marshal.GetLastWin32Error())
    ptr

// ============================================================================
// Entry point delegate
// ============================================================================

/// Convention: RDI = context pointer. Returns int64 in RAX.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EntryDelegate = delegate of nativeint -> int64

// ============================================================================
// CompiledImage — shared, read-only compilation artifacts
// ============================================================================

type CompiledImage = {
    ExecMem: nativeint
    ExecSize: int
    FuncTable: nativeint        // array of int64 function pointers
    NumFuncs: int
    TypeDescPtr: nativeint
    TypeDescCount: int
    StackMapPtr: nativeint
    StackMapCount: int
    FuncGcInfoPtr: nativeint
    FuncGcInfoCount: int
    BuiltinTable: nativeint
    BuiltinCount: int
    GcTrampolineAddr: int64    // 0L if not found
    CodeBaseAddr: int64
}

// ============================================================================
// Write stack maps as flat native memory
// Layout: [numSlots:i64][slot0:i64][slot1:i64]... per entry, concatenated
// ============================================================================

let private writeStackMapsNative (stackMaps: RtGc.StackMapEntry[]) : nativeint * int =
    // Calculate total size
    let mutable totalSize = 0
    for sm in stackMaps do
        totalSize <- totalSize + 8 + sm.FrameSlots.Length * 8  // numSlots + slots
    if totalSize = 0 then (0n, 0)
    else
        let ptr = Marshal.AllocHGlobal(totalSize)
        let mutable offset = 0
        for sm in stackMaps do
            Marshal.WriteInt64(ptr + nativeint offset, int64 sm.FrameSlots.Length)
            offset <- offset + 8
            for slot in sm.FrameSlots do
                Marshal.WriteInt64(ptr + nativeint offset, int64 slot)
                offset <- offset + 8
        (ptr, stackMaps.Length)

// ============================================================================
// Write func GC info as flat native memory
// Layout per entry: [codeOffset:i64][codeSize:i64][numSlots:i64][slot0:i64]...
// ============================================================================

let private writeFuncGcInfoNative (funcGcInfo: RtGc.FuncGcInfo[]) : nativeint * int =
    let mutable totalSize = 0
    for fi in funcGcInfo do
        totalSize <- totalSize + 24 + fi.PointerSlots.Length * 8  // codeOffset + codeSize + numSlots + slots
    if totalSize = 0 then (0n, 0)
    else
        let ptr = Marshal.AllocHGlobal(totalSize)
        let mutable offset = 0
        for fi in funcGcInfo do
            Marshal.WriteInt64(ptr + nativeint offset, int64 fi.CodeOffset)
            offset <- offset + 8
            Marshal.WriteInt64(ptr + nativeint offset, int64 fi.CodeSize)
            offset <- offset + 8
            Marshal.WriteInt64(ptr + nativeint offset, int64 fi.PointerSlots.Length)
            offset <- offset + 8
            for slot in fi.PointerSlots do
                Marshal.WriteInt64(ptr + nativeint offset, int64 slot)
                offset <- offset + 8
        (ptr, funcGcInfo.Length)

// ============================================================================
// linkImage: compile/link a CompiledModule into a shared CompiledImage
// ============================================================================

let linkImage (m: Compiler.CompiledModule) : CompiledImage =
    let typeDescPtr = m.TypeDescs.WriteToNative()

    // Write stack maps as flat native arrays for native GC
    let (stackMapPtr, stackMapCount) = writeStackMapsNative m.StackMaps

    // Write func GC info as flat native arrays for native GC caller-frame scanning
    let (funcGcInfoPtr, funcGcInfoCount) = writeFuncGcInfoNative m.FuncGcInfo

    // Allocate executable memory and copy all code
    let execSize = max 4096 ((m.Code.Length + 4095) &&& ~~~4095)
    let execMem = allocExecutable execSize
    Marshal.Copy(m.Code, 0, execMem, m.Code.Length)
    let codeBaseAddr = int64 execMem

    // Build function pointer table: array of int64 (absolute addresses)
    let numFuncs = m.FuncTable.Length
    let funcTableMem =
        if numFuncs > 0 then
            let p = Marshal.AllocHGlobal(numFuncs * 8)
            for i in 0 .. numFuncs - 1 do
                Marshal.WriteInt64(p + nativeint (i * 8), 0L)
            p
        else 0n

    // Write function addresses to table
    m.FuncTable |> List.iteri (fun funcId (_, offset) ->
        let absAddr = int64 execMem + int64 offset
        Marshal.WriteInt64(funcTableMem + nativeint (funcId * 8), absAddr))

    // Debug: print function table and GC info
    eprintfn "[FuncTable]"
    m.FuncTable |> List.iteri (fun i (name, offset) ->
        eprintfn "  [%d] %s offset=%d" i name offset)
    eprintfn "[FuncGcInfo]"
    m.FuncGcInfo |> Array.iteri (fun i gi ->
        eprintfn "  [%d] off=%d sz=%d ptrSlots=%A" i gi.CodeOffset gi.CodeSize gi.PointerSlots)

    // Build builtin table
    let (builtinTable, builtinCount) = buildBuiltinTable()

    // Resolve GC trampoline address
    let gcFuncId = m.FuncTable |> List.tryFindIndex (fun (name, _) -> name = "$rt_cheneyCollect")
    let gcTrampolineAddr =
        match gcFuncId with
        | Some id ->
            let gcAddr = Marshal.ReadInt64(funcTableMem + nativeint (id * 8))
            eprintfn "[GC] Native GC trampoline at funcId=%d addr=0x%x" id gcAddr
            gcAddr
        | None ->
            eprintfn "[GC] WARNING: $rt_cheneyCollect not found, will use managed GC fallback"
            0L

    { ExecMem = execMem
      ExecSize = execSize
      FuncTable = funcTableMem
      NumFuncs = numFuncs
      TypeDescPtr = typeDescPtr
      TypeDescCount = m.TypeDescs.Count
      StackMapPtr = stackMapPtr
      StackMapCount = stackMapCount
      FuncGcInfoPtr = funcGcInfoPtr
      FuncGcInfoCount = funcGcInfoCount
      BuiltinTable = builtinTable
      BuiltinCount = builtinCount
      GcTrampolineAddr = gcTrampolineAddr
      CodeBaseAddr = codeBaseAddr }

/// Free all native memory owned by a CompiledImage
let disposeImage (img: CompiledImage) =
    munmap(img.ExecMem, unativeint img.ExecSize) |> ignore
    if img.FuncTable <> 0n then Marshal.FreeHGlobal(img.FuncTable)
    if img.TypeDescCount > 0 then Marshal.FreeHGlobal(img.TypeDescPtr)
    if img.StackMapPtr <> 0n then Marshal.FreeHGlobal(img.StackMapPtr)
    if img.FuncGcInfoPtr <> 0n then Marshal.FreeHGlobal(img.FuncGcInfoPtr)
    Marshal.FreeHGlobal(img.BuiltinTable)

// ============================================================================
// wireHeapToImage: connect a heap's context to a shared CompiledImage
// ============================================================================

let wireHeapToImage (heap: RtHeap.Heap) (image: CompiledImage) (stackMaps: RtGc.StackMapEntry[]) (funcGcInfo: RtGc.FuncGcInfo[]) =
    let ctx = heap.Context
    let w = HeapContext.write64 ctx
    w CtxOff.TypeDescTable (int64 image.TypeDescPtr)
    w CtxOff.TypeDescCount (int64 image.TypeDescCount)
    w CtxOff.StackMapTable (int64 image.StackMapPtr)
    w CtxOff.StackMapCount (int64 image.StackMapCount)
    w CtxOff.FuncGcInfoBase (int64 image.FuncGcInfoPtr)
    w CtxOff.FuncGcInfoCount (int64 image.FuncGcInfoCount)
    w CtxOff.FuncTableBase (int64 image.FuncTable)
    w CtxOff.FuncTableCount (int64 image.NumFuncs)
    w CtxOff.CodeBaseAddr image.CodeBaseAddr
    w CtxOff.BuiltinTableBase (int64 image.BuiltinTable)
    w CtxOff.BuiltinTableCount (int64 image.BuiltinCount)
    // GC trampoline
    if image.GcTrampolineAddr <> 0L then
        w CtxOff.GcTrampoline image.GcTrampolineAddr
    else
        // Fallback to managed GC delegate
        RtGc.initGcTrampolineFor ctx
        RtGc.stackMapTable <- stackMaps
        RtGc.funcGcInfoTable <- funcGcInfo
        RtGc.codeBaseAddr <- image.CodeBaseAddr
    // Card table
    RtGc.initCardTableFor ctx (heap.SpaceSize * 2) |> ignore
    // Cleaner table
    let cleanerCap = 4096
    let cleanerTable = Marshal.AllocHGlobal(cleanerCap * 16)
    for i in 0 .. cleanerCap * 16 - 1 do
        Marshal.WriteByte(cleanerTable + nativeint i, 0uy)
    w CtxOff.CleanerTableBase (int64 cleanerTable)
    w CtxOff.CleanerTableCount 0L
    w CtxOff.CleanerTableCap (int64 cleanerCap)
    cleanerTable

// ============================================================================
// Run compiled code (simple, no functions) — legacy
// ============================================================================

let run (code: byte[]) (typeDescs: TypeDescTable) (stackMaps: RtGc.StackMapEntry[]) : int64 =
    let heap = new RtHeap.Heap(RtHeap.DefaultYoungSize, RtHeap.DefaultOldSize)
    // Set both thread-local and legacy global
    setActiveContextPtr heap.ContextPtr
    contextPtr <- heap.ContextPtr

    let ctx = heap.Context
    let w = HeapContext.write64 ctx
    let typeDescPtr = typeDescs.WriteToNative()
    w CtxOff.TypeDescTable (int64 typeDescPtr)
    w CtxOff.TypeDescCount (int64 typeDescs.Count)

    RtGc.initGcTrampolineFor ctx
    RtGc.stackMapTable <- stackMaps
    RtGc.initCardTableFor ctx (heap.SpaceSize * 2) |> ignore

    w CtxOff.FuncTableBase 0L
    w CtxOff.FuncTableCount 0L
    let (builtinTable, builtinCount) = buildBuiltinTable()
    w CtxOff.BuiltinTableBase (int64 builtinTable)
    w CtxOff.BuiltinTableCount (int64 builtinCount)

    let execSize = max 4096 ((code.Length + 4095) &&& ~~~4095)
    let execMem = allocExecutable execSize
    Marshal.Copy(code, 0, execMem, code.Length)

    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(execMem)
    let result =
        try entry.Invoke(heap.ContextPtr)
        with ex ->
            eprintfn "[Runner] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            -1L

    munmap(execMem, unativeint execSize) |> ignore
    if typeDescs.Count > 0 then Marshal.FreeHGlobal(typeDescPtr)
    Marshal.FreeHGlobal(builtinTable)
    (heap :> IDisposable).Dispose()
    result

// ============================================================================
// Run compiled module (with function table)
// ============================================================================

let runModule (m: Compiler.CompiledModule) : int64 =
    let youngSize = match System.Environment.GetEnvironmentVariable("FSC_YOUNG_SIZE") with null -> RtHeap.DefaultYoungSize | s -> int s
    let oldSize = match System.Environment.GetEnvironmentVariable("FSC_OLD_SIZE") with null -> RtHeap.DefaultOldSize | s -> int s

    let image = linkImage m
    let heap = new RtHeap.Heap(youngSize, oldSize)
    let cleanerTable = wireHeapToImage heap image m.StackMaps m.FuncGcInfo

    // Set thread-local for builtins + legacy global
    setActiveContextPtr heap.ContextPtr
    contextPtr <- heap.ContextPtr
    // Set legacy managed GC globals
    RtGc.codeBaseAddr <- image.CodeBaseAddr

    // Entry point is at offset 0 (main code)
    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(image.ExecMem)
    let result =
        try entry.Invoke(heap.ContextPtr)
        with ex ->
            eprintfn "[Runner] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            -1L

    // Clean up
    Marshal.FreeHGlobal(cleanerTable)
    disposeImage image
    (heap :> IDisposable).Dispose()
    result

// ============================================================================
// Multi-heap API
// ============================================================================

/// Create a heap wired to a compiled image, ready for execution
let createHeap (image: CompiledImage) (stackMaps: RtGc.StackMapEntry[]) (funcGcInfo: RtGc.FuncGcInfo[]) (youngSize: int) (oldSize: int) : RtHeap.Heap * nativeint =
    let heap = new RtHeap.Heap(youngSize, oldSize)
    let cleanerTable = wireHeapToImage heap image stackMaps funcGcInfo
    (heap, cleanerTable)

/// Run compiled code on a specific heap. Sets thread-local context for builtins.
let runOnHeap (heap: RtHeap.Heap) (image: CompiledImage) : int64 =
    setActiveContextPtr heap.ContextPtr
    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(image.ExecMem)
    entry.Invoke(heap.ContextPtr)
