/// Runtime context: offset constants and pinned native buffer
/// R14 points to this structure in generated code
module Fsc.RtContext

open System.Runtime.InteropServices

// ============================================================================
// Context field offsets
// ============================================================================

module CtxOff =
    let AllocPtr = 0         // [0:8]   bump pointer (cached in R12)
    let AllocEnd = 8         // [8:8]   end of from-space (GC trigger)
    let YoungFromBase = 16   // [16:8]
    let YoungToBase = 24     // [24:8]
    let YoungSize = 32       // [32:8]
    let OldGenBase = 40      // [40:8]
    let OldAllocPtr = 48     // [48:8]
    let OldGenEnd = 56       // [56:8]
    let CardTableBase = 64   // [64:8]
    let GcTrampoline = 72    // [72:8]  function pointer for GC
    let TypeDescTable = 80   // [80:8]
    let TypeDescCount = 88   // [88:8]
    let StackMapTable = 96   // [96:8]  pointer to stack map table
    let StackMapCount = 104  // [104:8]
    let FuncTableBase = 112  // [112:8] named function pointer table
    let FuncTableCount = 120 // [120:8]
    let ExnChain = 128       // [128:8] exception handler chain
    let ExnValue = 136       // [136:8]
    let BuiltinTableBase = 144 // [144:8] builtin function pointer table
    let BuiltinTableCount = 152 // [152:8]
    let ContextSize = 160

// ============================================================================
// Global pinned context buffer
// ============================================================================

/// Native context buffer. Initially standalone; migrated into heap prefix
/// when the heap is initialized.
let mutable contextPtr : nativeint =
    let p = Marshal.AllocHGlobal(CtxOff.ContextSize)
    for i in 0 .. CtxOff.ContextSize - 1 do
        Marshal.WriteByte(p + nativeint i, 0uy)
    p

// ============================================================================
// Accessors
// ============================================================================

let readCtx64 (offset: int) : int64 =
    Marshal.ReadInt64(contextPtr + nativeint offset)

let writeCtx64 (offset: int) (value: int64) =
    Marshal.WriteInt64(contextPtr + nativeint offset, value)
