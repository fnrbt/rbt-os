/// Runner: executable memory allocation and entry point
module Fsc.Runner

open System
open System.Runtime.InteropServices
open Fsc.RtContext
open Fsc.ObjectLayout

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
// Run compiled code
// ============================================================================

/// Run compiled code with the runtime.
/// code: machine code bytes
/// typeDescs: type descriptor table
/// stackMaps: stack map entries for GC safepoints
/// Returns: value in RAX
let run (code: byte[]) (typeDescs: TypeDescTable) (stackMaps: RtGc.StackMapEntry[]) : int64 =
    // Set up heap (4 MB young gen per semispace, 1 MB old gen)
    let heap = new RtHeap.Heap(RtHeap.DefaultYoungSize, RtHeap.DefaultOldSize)

    // Set up type descriptor table
    let typeDescPtr = typeDescs.WriteToNative()
    writeCtx64 CtxOff.TypeDescTable (int64 typeDescPtr)
    writeCtx64 CtxOff.TypeDescCount (int64 typeDescs.Count)

    // Set up GC trampoline
    RtGc.initGcTrampoline()

    // Set up stack maps
    RtGc.stackMapTable <- stackMaps

    // Set up card table
    RtGc.initCardTable(heap.SpaceSize * 2)

    // Function table (empty for now)
    writeCtx64 CtxOff.FuncTableBase 0L
    writeCtx64 CtxOff.FuncTableCount 0L

    // Allocate executable memory and copy code
    let execSize = max 4096 ((code.Length + 4095) &&& ~~~4095)
    let execMem = allocExecutable execSize
    Marshal.Copy(code, 0, execMem, code.Length)

    // Create entry delegate and call
    let entry = Marshal.GetDelegateForFunctionPointer<EntryDelegate>(execMem)
    let result =
        try
            entry.Invoke(contextPtr)
        with ex ->
            eprintfn "[Runner] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            -1L

    // Clean up
    munmap(execMem, unativeint execSize) |> ignore
    if typeDescs.Count > 0 then
        Marshal.FreeHGlobal(typeDescPtr)
    (heap :> IDisposable).Dispose()

    result
