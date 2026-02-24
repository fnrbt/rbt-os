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

let private stringConcat (a: int64) (b: int64) : int64 =
    // Allocate a new string object from the heap's bump allocator
    let ba = if a <> 0L then readStringBytes (nativeint a) else [||]
    let bb = if b <> 0L then readStringBytes (nativeint b) else [||]
    let totalLen = ba.Length + bb.Length
    let paddedLen = (totalLen + 7) &&& ~~~7
    let totalSize = 16 + paddedLen  // header + length + bytes
    // Read allocPtr from context
    let allocPtr = RtContext.readCtx64 RtContext.CtxOff.AllocPtr
    let allocEnd = RtContext.readCtx64 RtContext.CtxOff.AllocEnd
    if allocPtr + int64 totalSize > allocEnd then
        // TODO: trigger GC
        0L
    else
        let ptr = nativeint allocPtr
        // Write header: kind=4 (string), slotCount=0, typeId=0
        let header = 4L ||| (int64 0 <<< 16)
        Marshal.WriteInt64(ptr, header)
        Marshal.WriteInt64(ptr + 8n, int64 totalLen)
        Marshal.Copy(ba, 0, ptr + 16n, ba.Length)
        Marshal.Copy(bb, 0, ptr + 16n + nativeint ba.Length, bb.Length)
        // Zero-pad
        for i in totalLen .. paddedLen - 1 do
            Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
        // Update allocPtr
        RtContext.writeCtx64 RtContext.CtxOff.AllocPtr (allocPtr + int64 totalSize)
        int64 ptr

let private intToStr (a: int64) : int64 =
    let s = string a
    let bytes = System.Text.Encoding.UTF8.GetBytes(s)
    let totalLen = bytes.Length
    let paddedLen = (totalLen + 7) &&& ~~~7
    let totalSize = 16 + paddedLen
    let allocPtr = RtContext.readCtx64 RtContext.CtxOff.AllocPtr
    let allocEnd = RtContext.readCtx64 RtContext.CtxOff.AllocEnd
    if allocPtr + int64 totalSize > allocEnd then 0L
    else
        let ptr = nativeint allocPtr
        Marshal.WriteInt64(ptr, 4L)  // header: kind=4 (string)
        Marshal.WriteInt64(ptr + 8n, int64 totalLen)
        Marshal.Copy(bytes, 0, ptr + 16n, totalLen)
        for i in totalLen .. paddedLen - 1 do
            Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
        RtContext.writeCtx64 RtContext.CtxOff.AllocPtr (allocPtr + int64 totalSize)
        int64 ptr

let private stringSubstr (strPtr: int64) (startIdx: int64) : int64 =
    // Third arg (endIdx) is passed in RDX — we use a wrapper below
    0L

let private stringSubstr3 (strPtr: int64) (startIdx: int64) (endIdx: int64) : int64 =
    if strPtr = 0L then 0L
    else
        let ba = readStringBytes (nativeint strPtr)
        let s = int startIdx
        let e = min (int endIdx + 1) ba.Length  // F# slicing is inclusive
        if s >= e || s >= ba.Length then
            // Return empty string
            let totalSize = 16
            let allocPtr = RtContext.readCtx64 RtContext.CtxOff.AllocPtr
            let allocEnd = RtContext.readCtx64 RtContext.CtxOff.AllocEnd
            if allocPtr + int64 totalSize > allocEnd then 0L
            else
                let ptr = nativeint allocPtr
                Marshal.WriteInt64(ptr, 4L)
                Marshal.WriteInt64(ptr + 8n, 0L)
                RtContext.writeCtx64 RtContext.CtxOff.AllocPtr (allocPtr + int64 totalSize)
                int64 ptr
        else
            let subBytes = ba.[s..e-1]
            let totalLen = subBytes.Length
            let paddedLen = (totalLen + 7) &&& ~~~7
            let totalSize = 16 + paddedLen
            let allocPtr = RtContext.readCtx64 RtContext.CtxOff.AllocPtr
            let allocEnd = RtContext.readCtx64 RtContext.CtxOff.AllocEnd
            if allocPtr + int64 totalSize > allocEnd then 0L
            else
                let ptr = nativeint allocPtr
                Marshal.WriteInt64(ptr, 4L)
                Marshal.WriteInt64(ptr + 8n, int64 totalLen)
                Marshal.Copy(subBytes, 0, ptr + 16n, totalLen)
                for i in totalLen .. paddedLen - 1 do
                    Marshal.WriteByte(ptr + 16n + nativeint i, 0uy)
                RtContext.writeCtx64 RtContext.CtxOff.AllocPtr (allocPtr + int64 totalSize)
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

let private setupBuiltinTable () : nativeint =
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
    writeCtx64 CtxOff.BuiltinTableBase (int64 table)
    writeCtx64 CtxOff.BuiltinTableCount (int64 numBuiltins)
    table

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
// Run compiled code (simple, no functions)
// ============================================================================

let run (code: byte[]) (typeDescs: TypeDescTable) (stackMaps: RtGc.StackMapEntry[]) : int64 =
    let heap = new RtHeap.Heap(RtHeap.DefaultYoungSize, RtHeap.DefaultOldSize)

    let typeDescPtr = typeDescs.WriteToNative()
    writeCtx64 CtxOff.TypeDescTable (int64 typeDescPtr)
    writeCtx64 CtxOff.TypeDescCount (int64 typeDescs.Count)

    RtGc.initGcTrampoline()
    RtGc.stackMapTable <- stackMaps
    RtGc.initCardTable(heap.SpaceSize * 2)

    writeCtx64 CtxOff.FuncTableBase 0L
    writeCtx64 CtxOff.FuncTableCount 0L
    let builtinTable = setupBuiltinTable()

    let execSize = max 4096 ((code.Length + 4095) &&& ~~~4095)
    let execMem = allocExecutable execSize
    Marshal.Copy(code, 0, execMem, code.Length)

    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(execMem)
    let result =
        try entry.Invoke(contextPtr)
        with ex ->
            eprintfn "[Runner] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            -1L

    munmap(execMem, unativeint execSize) |> ignore
    if typeDescs.Count > 0 then Marshal.FreeHGlobal(typeDescPtr)
    Marshal.FreeHGlobal(builtinTable)
    (heap :> IDisposable).Dispose()
    result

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
// Run compiled module (with function table)
// ============================================================================

let runModule (m: Compiler.CompiledModule) : int64 =
    let youngSize = match System.Environment.GetEnvironmentVariable("FSC_YOUNG_SIZE") with null -> RtHeap.DefaultYoungSize | s -> int s
    let oldSize = match System.Environment.GetEnvironmentVariable("FSC_OLD_SIZE") with null -> RtHeap.DefaultOldSize | s -> int s
    let heap = new RtHeap.Heap(youngSize, oldSize)

    let typeDescPtr = m.TypeDescs.WriteToNative()
    writeCtx64 CtxOff.TypeDescTable (int64 typeDescPtr)
    writeCtx64 CtxOff.TypeDescCount (int64 m.TypeDescs.Count)

    RtGc.initCardTable(heap.SpaceSize * 2)

    // Write stack maps as flat native arrays for native GC
    let (stackMapPtr, stackMapCount) = writeStackMapsNative m.StackMaps
    writeCtx64 CtxOff.StackMapTable (int64 stackMapPtr)
    writeCtx64 CtxOff.StackMapCount (int64 stackMapCount)

    // Write func GC info as flat native arrays for native GC caller-frame scanning
    let (funcGcInfoPtr, funcGcInfoCount) = writeFuncGcInfoNative m.FuncGcInfo
    writeCtx64 CtxOff.FuncGcInfoBase (int64 funcGcInfoPtr)
    writeCtx64 CtxOff.FuncGcInfoCount (int64 funcGcInfoCount)

    // Allocate executable memory and copy all code
    let execSize = max 4096 ((m.Code.Length + 4095) &&& ~~~4095)
    let execMem = allocExecutable execSize
    Marshal.Copy(m.Code, 0, execMem, m.Code.Length)
    RtGc.codeBaseAddr <- int64 execMem
    writeCtx64 CtxOff.CodeBaseAddr (int64 execMem)

    // Build function pointer table: array of int64 (absolute addresses)
    let numFuncs = m.FuncTable.Length
    let funcTableMem =
        if numFuncs > 0 then
            let p = Marshal.AllocHGlobal(numFuncs * 8)
            for i in 0 .. numFuncs - 1 do
                Marshal.WriteInt64(p, 0L)
            p
        else 0n

    // Write function addresses to table
    // FuncTable is (name, offset) — we need to map name → funcId (index)
    // The funcIds were assigned in order during compilation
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

    writeCtx64 CtxOff.FuncTableBase (int64 funcTableMem)
    writeCtx64 CtxOff.FuncTableCount (int64 numFuncs)
    let builtinTable = setupBuiltinTable()

    // Set GC trampoline to native compiled $rt_cheneyCollect
    let gcFuncId = m.FuncTable |> List.tryFindIndex (fun (name, _) -> name = "$rt_cheneyCollect")
    match gcFuncId with
    | Some id ->
        let gcAddr = Marshal.ReadInt64(funcTableMem + nativeint (id * 8))
        writeCtx64 CtxOff.GcTrampoline gcAddr
        eprintfn "[GC] Native GC trampoline at funcId=%d addr=0x%x" id gcAddr
    | None ->
        // Fallback to managed GC delegate
        eprintfn "[GC] WARNING: $rt_cheneyCollect not found, falling back to managed GC"
        RtGc.initGcTrampoline()
        RtGc.stackMapTable <- m.StackMaps
        RtGc.funcGcInfoTable <- m.FuncGcInfo
        RtGc.codeBaseAddr <- int64 execMem

    // Allocate cleaner table
    let cleanerCap = 4096
    let cleanerTable = Marshal.AllocHGlobal(cleanerCap * 16)
    for i in 0 .. cleanerCap * 16 - 1 do
        Marshal.WriteByte(cleanerTable + nativeint i, 0uy)
    writeCtx64 CtxOff.CleanerTableBase (int64 cleanerTable)
    writeCtx64 CtxOff.CleanerTableCount 0L
    writeCtx64 CtxOff.CleanerTableCap (int64 cleanerCap)

    // Entry point is at offset 0 (main code)
    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(execMem)
    let result =
        try entry.Invoke(contextPtr)
        with ex ->
            eprintfn "[Runner] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            -1L

    // Clean up
    munmap(execMem, unativeint execSize) |> ignore
    if funcTableMem <> 0n then Marshal.FreeHGlobal(funcTableMem)
    if m.TypeDescs.Count > 0 then Marshal.FreeHGlobal(typeDescPtr)
    if stackMapPtr <> 0n then Marshal.FreeHGlobal(stackMapPtr)
    if funcGcInfoPtr <> 0n then Marshal.FreeHGlobal(funcGcInfoPtr)
    Marshal.FreeHGlobal(builtinTable)
    Marshal.FreeHGlobal(cleanerTable)
    (heap :> IDisposable).Dispose()
    result
