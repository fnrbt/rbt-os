/// Cheney copying collector with stack map support
module Fsc.RtGc

open System.Runtime.InteropServices
open Fsc.RtContext
open Fsc.ObjectLayout

// ============================================================================
// Stack map types
// ============================================================================

type StackMapEntry = {
    CodeOffset: int       // byte offset relative to function start
    FrameSlots: int[]     // RBP-relative offsets of pointer slots
}

let mutable stackMapTable : StackMapEntry[] = [||]

// ============================================================================
// Per-function GC info (for caller frame scanning)
// ============================================================================

type FuncGcInfo = {
    CodeOffset: int       // start of function in code buffer
    CodeSize: int         // size of function code in bytes
    PointerSlots: int[]   // RBP-relative offsets of all pointer stack slots
}

let mutable funcGcInfoTable : FuncGcInfo[] = [||]
let mutable codeBaseAddr : int64 = 0L

// ============================================================================
// Cheney copying collector
// ============================================================================

let mutable gcCount = 0

/// Managed Cheney collect — called from .NET when JIT triggers GC
/// stackMapId: identifies the safepoint (index into stackMapTable)
/// rbpVal: RBP value of the current function frame
/// Returns bytes survived
let managedCheneyCollect (stackMapId: int64) (rbpVal: int64) : int64 =
    gcCount <- gcCount + 1
    let gcNum = gcCount
    let youngFromBase = readCtx64 CtxOff.YoungFromBase
    let youngToBase = readCtx64 CtxOff.YoungToBase
    let youngSize = readCtx64 CtxOff.YoungSize
    let allocPtr = min (readCtx64 CtxOff.AllocPtr) (youngFromBase + youngSize)

    let mutable freePtr = youngToBase
    let mutable copyCount = 0
    let mutable skipCount = 0

    // --- Helper: copy/forward a 64-bit pointer ---
    let copyOrForward (ptr: int64) : int64 =
        if ptr = 0L then 0L
        // Check if in young from-space
        elif ptr < youngFromBase || ptr >= allocPtr then ptr
        else
            let headerAddr = nativeint ptr
            let header = Marshal.ReadInt64(headerAddr)
            if headerGcBits header = 1 then
                // Already forwarded — read new pointer from offset 8
                Marshal.ReadInt64(headerAddr + 8n)
            else
                let kind = headerKind header
                // Validate: kind must be 0-5 for a real object header
                if kind > 5 then
                    skipCount <- skipCount + 1
                    ptr  // not a valid object, leave pointer unchanged
                else
                let size = objectSize header
                if size <= 0 || size > 65536 then
                    skipCount <- skipCount + 1
                    ptr  // don't copy bad objects
                elif freePtr + int64 size > youngToBase + youngSize then
                    skipCount <- skipCount + 1
                    ptr  // don't copy, to-space is full
                else
                copyCount <- copyCount + 1
                let newAddr = freePtr
                // Copy object bytes
                for i in 0 .. size - 1 do
                    Marshal.WriteByte(nativeint newAddr + nativeint i,
                        Marshal.ReadByte(headerAddr + nativeint i))
                freePtr <- freePtr + int64 size
                // Install forwarding marker (set GC bits = 1 in header)
                let fwdHeader = header ||| (1L <<< 32)
                Marshal.WriteInt64(headerAddr, fwdHeader)
                // Store new address at offset 8
                Marshal.WriteInt64(headerAddr + 8n, newAddr)
                newAddr

    // --- Phase 1: Scan stack roots via stack maps ---
    // Scan the current frame (identified by stackMapId) using precise safepoint
    // stack maps, then walk the RBP chain to scan caller frames.
    let smId = int stackMapId

    let forwardSlots (frameRbp: int64) (entry: StackMapEntry) =
        for slotOffset in entry.FrameSlots do
            let slotAddr = nativeint (frameRbp + int64 slotOffset)
            let slotVal = Marshal.ReadInt64(slotAddr)
            if slotVal <> 0L && slotVal >= youngFromBase && slotVal < allocPtr then
                let newVal = copyOrForward slotVal
                if newVal <> slotVal then
                    Marshal.WriteInt64(slotAddr, newVal)

    // Scan current frame using precise safepoint stack map
    if smId >= 0 && smId < stackMapTable.Length then
        forwardSlots rbpVal stackMapTable.[smId]

    // Walk caller frames via RBP chain with precise per-function pointer slots
    let findFuncInfo (retAddr: int64) =
        if codeBaseAddr = 0L then None
        else
            let offset = int (retAddr - codeBaseAddr)
            funcGcInfoTable |> Array.tryFind (fun f ->
                offset >= f.CodeOffset && offset < f.CodeOffset + f.CodeSize)

    let mutable retAddr = Marshal.ReadInt64(nativeint rbpVal + 8n)  // ret addr into caller
    let mutable rbp = Marshal.ReadInt64(nativeint rbpVal)           // caller's RBP
    let mutable depth = 0
    while rbp <> 0L && depth < 256 do
        match findFuncInfo retAddr with
        | Some funcInfo ->
            for slotOffset in funcInfo.PointerSlots do
                let slotAddr = nativeint (rbp + int64 slotOffset)
                let slotVal = Marshal.ReadInt64(slotAddr)
                if slotVal <> 0L && slotVal >= youngFromBase && slotVal < allocPtr then
                    let newVal = copyOrForward slotVal
                    if newVal <> slotVal then
                        Marshal.WriteInt64(slotAddr, newVal)
        | None -> ()
        retAddr <- Marshal.ReadInt64(nativeint rbp + 8n)
        rbp <- Marshal.ReadInt64(nativeint rbp)
        depth <- depth + 1

    // --- Phase 2: Cheney scan (process to-space) ---
    let mutable scanPtr = youngToBase
    while scanPtr < freePtr do
        let header = Marshal.ReadInt64(nativeint scanPtr)
        let kind = headerKind header
        let slotCount = headerSlotCount header
        let typeId = headerTypeId header

        // Get pointer bitmask from type descriptor table
        let typeDescBase = readCtx64 CtxOff.TypeDescTable
        let bitmask =
            if typeDescBase <> 0L && typeId >= 0 then
                let addr = nativeint (typeDescBase + int64 (typeId * 8))
                uint64 (Marshal.ReadInt64(addr))
            else 0UL

        // Determine which slots to scan based on kind
        let startSlot, scanCount =
            match kind with
            | 2 -> 1, max 0 (slotCount - 1)   // Closure: skip slot 0 (funcPtr)
            | 3 -> 1, max 0 (slotCount - 1)   // Array: skip slot 0 (length)
            | 4 -> 0, 0                        // String: no pointers
            | _ -> 0, slotCount                // Product/Union: scan all slots

        for i in startSlot .. startSlot + scanCount - 1 do
            // Check bitmask if available, otherwise scan all
            let shouldScan = bitmask = 0UL || (bitmask &&& (1UL <<< i) <> 0UL)
            if shouldScan then
                let slotAddr = nativeint scanPtr + nativeint (8 + i * 8)
                let slotVal = Marshal.ReadInt64(slotAddr)
                if slotVal <> 0L && slotVal >= youngFromBase && slotVal < allocPtr then
                    let newVal = copyOrForward slotVal
                    if newVal <> slotVal then
                        Marshal.WriteInt64(slotAddr, newVal)

        scanPtr <- scanPtr + int64 (objectSize header)

    // --- Phase 3: Flip semispaces ---
    writeCtx64 CtxOff.YoungFromBase youngToBase
    writeCtx64 CtxOff.YoungToBase youngFromBase
    writeCtx64 CtxOff.AllocPtr freePtr
    writeCtx64 CtxOff.AllocEnd (youngToBase + youngSize)

    let survived = freePtr - youngToBase
    eprintfn "[GC#%d] collected: survived=%d freed=%d copied=%d skipped=%d" gcNum survived (youngSize - survived) copyCount skipCount
    survived

// ============================================================================
// GC trampoline (callable from JIT code)
// ============================================================================

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GcDelegate = delegate of int64 * int64 -> int64

/// Pin the delegate so it isn't collected
let mutable private gcDelegateHandle : GcDelegate = null

/// Initialize the GC trampoline and write function pointer to context (legacy global)
let initGcTrampoline () =
    gcDelegateHandle <- GcDelegate(fun stackMapId stackBottom ->
        try
            managedCheneyCollect stackMapId stackBottom
        with ex ->
            eprintfn "[GC] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            0L
    )
    let gcPtr = Marshal.GetFunctionPointerForDelegate(gcDelegateHandle)
    writeCtx64 CtxOff.GcTrampoline (int64 gcPtr)

/// Initialize the GC trampoline for a specific HeapContext
let initGcTrampolineFor (ctx: HeapContext) =
    gcDelegateHandle <- GcDelegate(fun stackMapId stackBottom ->
        try
            managedCheneyCollect stackMapId stackBottom
        with ex ->
            eprintfn "[GC] EXCEPTION: %s\n%s" ex.Message ex.StackTrace
            0L
    )
    let gcPtr = Marshal.GetFunctionPointerForDelegate(gcDelegateHandle)
    HeapContext.write64 ctx CtxOff.GcTrampoline (int64 gcPtr)

// ============================================================================
// Card table
// ============================================================================

let mutable cardTableSize = 0
let mutable cardTableBase = 0n

/// Initialize card table using legacy global context
let initCardTable (heapSize: int) =
    let numCards = (heapSize + 511) / 512
    cardTableSize <- numCards
    if cardTableBase <> 0n then Marshal.FreeHGlobal(cardTableBase)
    cardTableBase <- Marshal.AllocHGlobal(numCards)
    for i in 0 .. numCards - 1 do
        Marshal.WriteByte(cardTableBase + nativeint i, 0uy)
    writeCtx64 CtxOff.CardTableBase (int64 cardTableBase)

/// Initialize card table for a specific HeapContext
let initCardTableFor (ctx: HeapContext) (heapSize: int) : nativeint =
    let numCards = (heapSize + 511) / 512
    let ct = Marshal.AllocHGlobal(numCards)
    for i in 0 .. numCards - 1 do
        Marshal.WriteByte(ct + nativeint i, 0uy)
    HeapContext.write64 ctx CtxOff.CardTableBase (int64 ct)
    ct
