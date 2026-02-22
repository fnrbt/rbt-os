/// Two-space copying collector heap
/// Memory layout: [Context:144][YoungFrom:N][YoungTo:N][OldGen:M]
module Fsc.RtHeap

open System
open System.Runtime.InteropServices
open Fsc.RtContext

/// Default sizes
let DefaultYoungSize = 4 * 1024 * 1024   // 4 MB per semispace
let DefaultOldSize = 1 * 1024 * 1024     // 1 MB old gen

type Heap(youngSize: int, oldSize: int) =
    let totalAlloc = CtxOff.ContextSize + youngSize * 2 + oldSize
    let rawMemory = Marshal.AllocHGlobal(nativeint totalAlloc)

    // Zero everything
    do for i in 0 .. totalAlloc - 1 do
        Marshal.WriteByte(rawMemory + nativeint i, 0uy)

    // Layout
    let ctxBase = rawMemory
    let fromBase = rawMemory + nativeint CtxOff.ContextSize
    let toBase = fromBase + nativeint youngSize
    let oldBase = toBase + nativeint youngSize

    do
        // Migrate context into heap-allocated block
        let oldCtx = contextPtr
        for i in 0 .. CtxOff.ContextSize - 1 do
            Marshal.WriteByte(ctxBase + nativeint i, Marshal.ReadByte(oldCtx + nativeint i))
        contextPtr <- ctxBase
        if oldCtx <> ctxBase then Marshal.FreeHGlobal(oldCtx)

        // Initialize context fields
        writeCtx64 CtxOff.AllocPtr (int64 fromBase)
        writeCtx64 CtxOff.AllocEnd (int64 fromBase + int64 youngSize)
        writeCtx64 CtxOff.YoungFromBase (int64 fromBase)
        writeCtx64 CtxOff.YoungToBase (int64 toBase)
        writeCtx64 CtxOff.YoungSize (int64 youngSize)
        writeCtx64 CtxOff.OldGenBase (int64 oldBase)
        writeCtx64 CtxOff.OldAllocPtr (int64 oldBase)
        writeCtx64 CtxOff.OldGenEnd (int64 oldBase + int64 oldSize)

    member _.ContextBase = ctxBase
    member _.FromSpaceBase = fromBase
    member _.ToSpaceBase = toBase
    member _.SpaceSize = youngSize
    member _.OldGenBase = oldBase

    /// Allocate from managed side (for setup, not JIT)
    member _.AllocRaw(bytes: int) : nativeint =
        let aligned = (bytes + 7) &&& ~~~7
        let allocPtr = readCtx64 CtxOff.AllocPtr
        let newPtr = allocPtr + int64 aligned
        let allocEnd = readCtx64 CtxOff.AllocEnd
        if newPtr > allocEnd then
            failwith "Heap overflow - need GC"
        let ptr = nativeint allocPtr
        writeCtx64 CtxOff.AllocPtr newPtr
        ptr

    /// Sync with JIT's allocation pointer (R12 saved to context)
    member _.SyncWithAllocPtr(ptr: int64) =
        writeCtx64 CtxOff.AllocPtr ptr

    interface IDisposable with
        member _.Dispose() = Marshal.FreeHGlobal(rawMemory)
