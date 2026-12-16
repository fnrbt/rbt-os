/// Two-space copying collector heap
/// Memory layout: [Context:232][YoungFrom:N][YoungTo:N][OldGen:M]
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
        // Initialize context fields directly — NO global contextPtr mutation
        let w off v = Marshal.WriteInt64(ctxBase + nativeint off, v)
        w CtxOff.AllocPtr (int64 fromBase)
        w CtxOff.AllocEnd (int64 fromBase + int64 youngSize)
        w CtxOff.YoungFromBase (int64 fromBase)
        w CtxOff.YoungToBase (int64 toBase)
        w CtxOff.YoungSize (int64 youngSize)
        w CtxOff.OldGenBase (int64 oldBase)
        w CtxOff.OldAllocPtr (int64 oldBase)
        w CtxOff.OldGenEnd (int64 oldBase + int64 oldSize)

    member _.Context : HeapContext = { ContextPtr = ctxBase }
    member _.ContextPtr = ctxBase
    member _.FromSpaceBase = fromBase
    member _.ToSpaceBase = toBase
    member _.SpaceSize = youngSize
    member _.OldGenBase = oldBase

    /// Allocate from managed side (for setup, not JIT)
    member _.AllocRaw(bytes: int) : nativeint =
        let aligned = (bytes + 7) &&& ~~~7
        let allocPtr = Marshal.ReadInt64(ctxBase + nativeint CtxOff.AllocPtr)
        let newPtr = allocPtr + int64 aligned
        let allocEnd = Marshal.ReadInt64(ctxBase + nativeint CtxOff.AllocEnd)
        if newPtr > allocEnd then
            failwith "Heap overflow - need GC"
        let ptr = nativeint allocPtr
        Marshal.WriteInt64(ctxBase + nativeint CtxOff.AllocPtr, newPtr)
        ptr

    interface IDisposable with
        member _.Dispose() = Marshal.FreeHGlobal(rawMemory)
