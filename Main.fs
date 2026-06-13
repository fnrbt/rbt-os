/// CLI entry point for the F# → IR compiler
module Fsc.Main

open System
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open Fsc.Lower
open Fsc.IR
open Fsc.Flatten
module L = Fsc.Linearize


let private findFSharpCore () =
    // Find FSharp.Core.dll from the NuGet packages used by this tool
    let fscAsmPath = typeof<FSharpChecker>.Assembly.Location
    let fscDir = Path.GetDirectoryName(fscAsmPath)
    let candidate = Path.Combine(fscDir, "FSharp.Core.dll")
    if File.Exists candidate then Some candidate
    else
        // Try the runtime's FSharp.Core
        let fsharpCoreAsm = typeof<unit>.Assembly.Location
        if File.Exists fsharpCoreAsm then Some fsharpCoreAsm
        else None

// ============================================================================
// Runtime F# source — compiled through the same pipeline as user code
// ============================================================================

let private runtimeSource = """
let rec listRev acc xs =
    match xs with
    | [] -> acc
    | h :: t -> listRev (h :: acc) t

let rec listMapGo f acc xs =
    match xs with
    | [] -> listRev [] acc
    | h :: t -> listMapGo f (f h :: acc) t

let listMap f xs = listMapGo f [] xs

let rec listAppendGo acc rest =
    match rest with
    | [] -> acc
    | h :: t -> listAppendGo (h :: acc) t

let listAppend xs ys =
    let rxs = listRev [] xs
    listAppendGo ys rxs

let rec listFilterGo f acc xs =
    match xs with
    | [] -> listRev [] acc
    | h :: t ->
        if f h then listFilterGo f (h :: acc) t
        else listFilterGo f acc t

let listFilter f xs = listFilterGo f [] xs

let rec listFold f acc xs =
    match xs with
    | [] -> acc
    | h :: t -> listFold f (f acc h) t

let rec listLengthGo n xs =
    match xs with
    | [] -> n
    | _ :: t -> listLengthGo (n + 1) t

let listLength xs = listLengthGo 0 xs

let rec listExists f xs =
    match xs with
    | [] -> false
    | h :: t -> if f h then true else listExists f t

let rec listForall f xs =
    match xs with
    | [] -> true
    | h :: t -> if f h then listForall f t else false

let rec listIter f xs =
    match xs with
    | [] -> ()
    | h :: t -> f h; listIter f t

let listCollect f xs =
    listFold (fun acc x -> listAppend acc (f x)) [] xs

let rec listRange lo hi acc =
    if lo > hi then acc
    else listRange lo (hi - 1) (hi :: acc)

// ============================================================================
// Compiler intrinsic attribute — marks functions for inline codegen
// ============================================================================

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

// ============================================================================
// Memory intrinsics — bodies are placeholders, replaced by compiler
// ============================================================================

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_read32_off")>]
let ptrRead32Off (baseAddr: int) (offset: int) : int = 0
[<CompilerIntrinsic("ptr_read32_idx")>]
let ptrRead32Idx (baseAddr: int) (offset: int) (index: int) (scale: int) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_off")>]
let ptrWrite32Off (baseAddr: int) (offset: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_idx")>]
let ptrWrite32Idx (baseAddr: int) (offset: int) (index: int) (scale: int) (value: int) : unit = ()
/// Bytes per heap-object slot on the target arch (8 on x64, 4 on x86). Lets the
/// shared copying collector stride objects correctly for either word size.
[<CompilerIntrinsic("gc_slot_bytes")>]
let gcSlotBytes () : int = 8
[<CompilerIntrinsic("port_in8")>]
let portIn8 (port: int) : int = 0
[<CompilerIntrinsic("port_out8")>]
let portOut8 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in16")>]
let portIn16 (port: int) : int = 0
[<CompilerIntrinsic("port_out16")>]
let portOut16 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in32")>]
let portIn32 (port: int) : int = 0
[<CompilerIntrinsic("port_out32")>]
let portOut32 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("cpu_hlt")>]
let cpuHlt () : unit = ()
[<CompilerIntrinsic("cpu_sti")>]
let cpuSti () : unit = ()
[<CompilerIntrinsic("cpu_cli")>]
let cpuCli () : unit = ()
[<CompilerIntrinsic("cpu_pause")>]
let cpuPause () : unit = ()
[<CompilerIntrinsic("cpu_mfence")>]
let cpuMfence () : unit = ()
[<CompilerIntrinsic("obj_addr")>]
let objAddr (x: int) : int = 0
[<CompilerIntrinsic("ctx_read64")>]
let ctxRead64 (offset: int) : int = 0
[<CompilerIntrinsic("ctx_write64")>]
let ctxWrite64 (offset: int) (value: int) : unit = ()
[<CompilerIntrinsic("reload_alloc_ptr")>]
let reloadAllocPtr () : unit = ()
[<CompilerIntrinsic("call_closure0")>]
let callClosure0 (closurePtr: int) : int = 0
[<CompilerIntrinsic("call_closure1")>]
let callClosure1 (closurePtr: int) (arg: int) : int = 0
[<CompilerIntrinsic("cpu_rdtsc")>]
let cpuRdtsc () : int = 0
[<CompilerIntrinsic("cpu_read_rsp")>]
let cpuReadRsp () : int = 0
[<CompilerIntrinsic("cpu_lidt")>]
let cpuLidt (addr: int) : unit = ()
[<CompilerIntrinsic("cpu_lgdt")>]
let cpuLgdt (addr: int) : unit = ()
[<CompilerIntrinsic("cpu_ltr")>]
let cpuLtr (selector: int) : unit = ()
[<CompilerIntrinsic("cpu_swapgs")>]
let cpuSwapgs () : unit = ()
[<CompilerIntrinsic("process_switch")>]
let processSwitch (saveArea: int) (loadArea: int) (newCtx: int) : unit = ()
[<CompilerIntrinsic("ctx_self_addr")>]
let ctxSelfAddr () : int = 0
[<CompilerIntrinsic("cpu_read_cs")>]
let cpuReadCS () : int = 0
[<CompilerIntrinsic("cpu_xchg64")>]
let cpuXchg64 (addr: int) (value: int) : int = 0
[<CompilerIntrinsic("cpu_read_cr3")>]
let cpuReadCr3 () : int = 0
[<CompilerIntrinsic("cpu_write_cr3")>]
let cpuWriteCr3 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_cr0")>]
let cpuReadCr0 () : int = 0
[<CompilerIntrinsic("cpu_write_cr0")>]
let cpuWriteCr0 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_cr4")>]
let cpuReadCr4 () : int = 0
[<CompilerIntrinsic("cpu_write_cr4")>]
let cpuWriteCr4 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_msr")>]
let cpuReadMsr (msr: int) : int = 0
[<CompilerIntrinsic("cpu_write_msr")>]
let cpuWriteMsr (msr: int) (v: int) : unit = ()
[<CompilerIntrinsic("cpu_cpuid")>]
let cpuCpuid (leaf: int) : int = 0
[<CompilerIntrinsic("cpu_vmxon")>]
let cpuVmxon (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmptrld")>]
let cpuVmptrld (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmclear")>]
let cpuVmclear (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmwrite")>]
let cpuVmwrite (field: int) (value: int) : int = 0
[<CompilerIntrinsic("cpu_vmread")>]
let cpuVmread (field: int) : int = 0
[<CompilerIntrinsic("cpu_vmlaunch")>]
let cpuVmlaunch () : int = 0
[<CompilerIntrinsic("cpu_vmresume")>]
let cpuVmresume () : int = 0
[<CompilerIntrinsic("cpu_invept")>]
let cpuInvept (type_: int) (desc: int) : int = 0
[<CompilerIntrinsic("cpu_vmrun")>]
let cpuVmrun (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmload")>]
let cpuVmload (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmsave")>]
let cpuVmsave (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_clgi")>]
let cpuClgi () : unit = ()
[<CompilerIntrinsic("cpu_stgi")>]
let cpuStgi () : unit = ()

[<CompilerIntrinsic("struct_at")>]
let structAt<'T> (addr: int) : 'T = Unchecked.defaultof<'T>

// ============================================================================
// Context offsets (must match RtContext.CtxOff)
// ============================================================================

[<Literal>]
let ctxAllocPtr = 0
[<Literal>]
let ctxAllocEnd = 8
[<Literal>]
let ctxYoungFromBase = 16
[<Literal>]
let ctxYoungToBase = 24
[<Literal>]
let ctxYoungSize = 32
[<Literal>]
let ctxTypeDescTable = 80
[<Literal>]
let ctxStackMapTable = 96
[<Literal>]
let ctxStackMapCount = 104
[<Literal>]
let ctxGcActive = 160
[<Literal>]
let ctxGcFreePtr = 168
[<Literal>]
let ctxFuncGcInfoBase = 176
[<Literal>]
let ctxFuncGcInfoCount = 184
[<Literal>]
let ctxCodeBaseAddr = 192
[<Literal>]
let ctxCleanerTableBase = 200
[<Literal>]
let ctxCleanerTableCount = 208
[<Literal>]
let ctxCleanerTableCap = 216

// ============================================================================
// Cleaner registration
// ============================================================================

let registerCleaner (obj: int) (callback: int) : unit =
    let tableBase = ctxRead64 ctxCleanerTableBase
    let count = ctxRead64 ctxCleanerTableCount
    let cap = ctxRead64 ctxCleanerTableCap
    if count < cap then
        ptrWrite64 (tableBase + count * 16) obj
        ptrWrite64 (tableBase + count * 16 + 8) callback
        ctxWrite64 ctxCleanerTableCount (count + 1)

let cleanerCount () : int =
    ctxRead64 ctxCleanerTableCount

let cleanerCap () : int =
    ctxRead64 ctxCleanerTableCap

// ============================================================================
// Header helpers
// ============================================================================

let headerKind h = h &&& 0xFF
let headerSlotCount h = (h >>> 16) &&& 0xFFFF
let headerGcBits h = (h >>> 32) &&& 0xFF
let headerTypeId h = (h >>> 40) &&& 0xFFFF

// Address-based header field reads. The header is 8 bytes regardless of arch,
// but on x86 a value is only 32 bits, so the high-dword fields (gcBits @ bit
// 32, typeId @ bit 40) can't be reached by loading the header into a value and
// shifting. Reading the bytes directly works on both arches.
//   byte 0    = kind          byte 1    = tag
//   bytes 2-3 = slotCount     byte 4    = gcBits
//   bytes 5-6 = typeId        byte 7    = reserved
let hdrKind a = ptrRead8 a
let hdrSlotCount a = ptrRead16 (a + 2)
let hdrGcBits a = ptrRead8 (a + 4)
let hdrTypeId a = ptrRead16 (a + 5)
let hdrSetForwarded a = ptrWrite8 (a + 4) 1   // gcBits := 1

let objectSize header =
    let kind = headerKind header
    let slots = headerSlotCount header
    if kind = 4 then
        let raw = 16 + ((slots + 8) &&& ~~~7)   // +8: always leave a NUL terminator
        if raw < 16 then 16 else raw
    else
        let raw = 8 + slots * 8
        if raw < 16 then 16 else raw

/// Object size read directly from the header bytes, with the arch's slot width.
/// (objectSize above is value-based — fine on x64, broken on x86.)
let objectSizeAt a =
    let kind = hdrKind a
    let slots = hdrSlotCount a
    if kind = 4 then
        let raw = 16 + ((slots + 8) &&& ~~~7)
        if raw < 16 then 16 else raw
    else
        let w = gcSlotBytes ()
        let raw = 8 + slots * w
        let minSize = 8 + w
        if raw < minSize then minSize else raw

// ============================================================================
// GC helpers — top-level to avoid closure allocation
// Context offsets use [<Literal>] so F# inlines them, preventing closure
// conversion from capturing them as extra function parameters.
// ============================================================================

/// Copy or forward a single object. Returns new address or original.
let gcCopyObject (ptr: int) (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    if ptr = 0 then 0
    elif ptr < fromBase then ptr
    elif ptr >= fromEnd then ptr
    else
        // header read by address (works on x86 where a value is only 32 bits)
        if hdrGcBits ptr = 1 then
            ptrRead64 (ptr + 8)               // already forwarded: slot 0 = new addr
        else
            let kind = hdrKind ptr
            if kind > 5 then ptr
            else
            let size = objectSizeAt ptr
            if size <= 0 then ptr
            elif size > 65536 then ptr
            else
            let fp = ctxRead64 ctxGcFreePtr
            if fp + size > toBase + toSize then ptr
            else
                let mutable i = 0
                while i < size do
                    ptrWrite8 (fp + i) (ptrRead8 (ptr + i))
                    i <- i + 1
                ctxWrite64 ctxGcFreePtr (fp + size)
                hdrSetForwarded ptr               // mark gcBits=1 in byte 4
                ptrWrite64 (ptr + 8) fp           // slot 0 = forwarding pointer
                fp

/// Forward pointer slots from a stack map entry.
let gcForwardSlots (frameRbp: int) (mapAddr: int) (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    let numSlots = ptrRead64 mapAddr
    let mutable si = 0
    while si < numSlots do
        let slotOffset = ptrRead64 (mapAddr + 8 + si * 8)
        let slotAddr = frameRbp + slotOffset
        let slotVal = ptrRead64 slotAddr
        if slotVal <> 0 then
            if slotVal >= fromBase then
                if slotVal < fromEnd then
                    let newVal = gcCopyObject slotVal fromBase fromEnd toBase toSize
                    if newVal <> slotVal then
                        ptrWrite64 slotAddr newVal
        si <- si + 1
    0

/// Find func GC info for a return address. Returns pointer to the entry or 0.
let gcFindFuncInfo (retAddr: int) : int =
    let codeBase = ctxRead64 ctxCodeBaseAddr
    if codeBase = 0 then 0
    else
    let offset = retAddr - codeBase
    let infoBase = ctxRead64 ctxFuncGcInfoBase
    let infoCount = ctxRead64 ctxFuncGcInfoCount
    let mutable ptr = infoBase
    let mutable idx = 0
    let mutable found = 0
    while idx < infoCount do
        if found = 0 then
            let codeOff = ptrRead64 ptr
            let codeSz = ptrRead64 (ptr + 8)
            let numSlots = ptrRead64 (ptr + 16)
            if offset >= codeOff then
                if offset < codeOff + codeSz then
                    found <- ptr
            ptr <- ptr + 24 + numSlots * 8
        else
            idx <- infoCount
        idx <- idx + 1
    found

/// Forward pointer slots from a func GC info entry for a caller frame.
let gcForwardCallerSlots (frameRbp: int) (infoPtr: int) (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    let numSlots = ptrRead64 (infoPtr + 16)
    let mutable si = 0
    while si < numSlots do
        let slotOffset = ptrRead64 (infoPtr + 24 + si * 8)
        let slotAddr = frameRbp + slotOffset
        let slotVal = ptrRead64 slotAddr
        if slotVal <> 0 then
            if slotVal >= fromBase then
                if slotVal < fromEnd then
                    let newVal = gcCopyObject slotVal fromBase fromEnd toBase toSize
                    if newVal <> slotVal then
                        ptrWrite64 slotAddr newVal
        si <- si + 1
    0

/// Scan a single to-space object's slots, forwarding any from-space pointers.
let gcScanObject (scanPtr: int) (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    let kind = hdrKind scanPtr
    let slotCount = hdrSlotCount scanPtr
    let typeId = hdrTypeId scanPtr

    let typeDescBase = ctxRead64 ctxTypeDescTable
    let bitmask =
        if typeDescBase <> 0 then
            if typeId >= 0 then ptrRead64 (typeDescBase + typeId * 8)
            else 0
        else 0

    let startSlot =
        if kind = 2 then 1
        elif kind = 3 then 1
        else 0
    let scanCount =
        if kind = 4 then 0
        elif kind = 2 then (if slotCount > 1 then slotCount - 1 else 0)
        elif kind = 3 then (if slotCount > 1 then slotCount - 1 else 0)
        else slotCount

    let mutable si = startSlot
    while si < startSlot + scanCount do
        let shouldScan =
            if bitmask = 0 then true
            else (bitmask >>> si) &&& 1 <> 0
        if shouldScan then
            let slotAddr = scanPtr + 8 + si * gcSlotBytes ()
            let slotVal = ptrRead64 slotAddr       // pointer-width (32-bit on x86)
            if slotVal <> 0 then
                if slotVal >= fromBase then
                    if slotVal < fromEnd then
                        let newVal = gcCopyObject slotVal fromBase fromEnd toBase toSize
                        if newVal <> slotVal then
                            ptrWrite64 slotAddr newVal
        si <- si + 1

    objectSizeAt scanPtr

// ============================================================================
// Cheney copying collector (native) — no closures, no heap allocation
// ============================================================================

/// Forward cleaner callback closures as strong roots (Phase 1.5)
let gcForwardCleanerCallbacks (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    let cleanerBase = ctxRead64 ctxCleanerTableBase
    let cleanerCount = ctxRead64 ctxCleanerTableCount
    let mutable ci = 0
    while ci < cleanerCount do
        let cbAddr = cleanerBase + ci * 16 + 8
        let cb = ptrRead64 cbAddr
        if cb <> 0 then
            let newCb = gcCopyObject cb fromBase fromEnd toBase toSize
            if newCb <> cb then ptrWrite64 cbAddr newCb
        ci <- ci + 1
    0

/// Detect dead cleaner objects after Cheney scan (Phase 2.5)
let gcDetectDeadCleaners (fromBase: int) (fromEnd: int) : int =
    let cleanerBase = ctxRead64 ctxCleanerTableBase
    let cleanerCount = ctxRead64 ctxCleanerTableCount
    let mutable ci = 0
    while ci < cleanerCount do
        let objAddr = cleanerBase + ci * 16
        let obj = ptrRead64 objAddr
        if obj >= fromBase then
            if obj < fromEnd then
                if hdrGcBits obj = 1 then
                    ptrWrite64 objAddr (ptrRead64 (obj + 8))
                else
                    ptrWrite64 objAddr 0
        ci <- ci + 1
    0

/// Invoke dead-object cleaner callbacks and compact table (Phase 4)
let gcRunCleaners () : int =
    let cleanerBase = ctxRead64 ctxCleanerTableBase
    let cleanerCount = ctxRead64 ctxCleanerTableCount
    // Invoke dead-object callbacks
    let mutable ci = 0
    while ci < cleanerCount do
        let obj = ptrRead64 (cleanerBase + ci * 16)
        if obj = 0 then
            let cb = ptrRead64 (cleanerBase + ci * 16 + 8)
            if cb <> 0 then
                let _ = callClosure0 cb
                ()
        ci <- ci + 1
    // Compact: remove dead entries
    let mutable wi = 0
    let mutable ri = 0
    while ri < cleanerCount do
        let obj = ptrRead64 (cleanerBase + ri * 16)
        if obj <> 0 then
            if wi <> ri then
                ptrWrite64 (cleanerBase + wi * 16) obj
                ptrWrite64 (cleanerBase + wi * 16 + 8) (ptrRead64 (cleanerBase + ri * 16 + 8))
            wi <- wi + 1
        ri <- ri + 1
    ctxWrite64 ctxCleanerTableCount wi
    0

let cheneyCollect (stackMapId: int) (rbpVal: int) : int =
    if ctxRead64 ctxGcActive <> 0 then 0
    else
    ctxWrite64 ctxGcActive 1

    let youngFromBase = ctxRead64 ctxYoungFromBase
    let youngToBase = ctxRead64 ctxYoungToBase
    let youngSize = ctxRead64 ctxYoungSize
    let rawAllocPtr = ctxRead64 ctxAllocPtr
    let allocLimit = youngFromBase + youngSize
    let allocPtr = if rawAllocPtr < allocLimit then rawAllocPtr else allocLimit

    // Initialize freePtr in context
    ctxWrite64 ctxGcFreePtr youngToBase

    // --- Phase 1: Scan stack roots via stack maps ---
    let stackMapTablePtr = ctxRead64 ctxStackMapTable
    let stackMapCountVal = ctxRead64 ctxStackMapCount

    if stackMapId >= 0 then
        if stackMapId < stackMapCountVal then
            let mutable mapAddr = stackMapTablePtr
            let mutable idx = 0
            while idx < stackMapId do
                let n = ptrRead64 mapAddr
                mapAddr <- mapAddr + 8 + n * 8
                idx <- idx + 1
            let _ = gcForwardSlots rbpVal mapAddr youngFromBase allocPtr youngToBase youngSize
            ()

    // Walk caller frames via RBP chain with func GC info
    let mutable retAddr = ptrRead64 (rbpVal + 8)
    let mutable frameRbp = ptrRead64 rbpVal
    let mutable depth = 0
    while frameRbp <> 0 do
        if depth >= 256 then
            frameRbp <- 0
        else
            let infoPtr = gcFindFuncInfo retAddr
            if infoPtr <> 0 then
                let _ = gcForwardCallerSlots frameRbp infoPtr youngFromBase allocPtr youngToBase youngSize
                ()
            retAddr <- ptrRead64 (frameRbp + 8)
            frameRbp <- ptrRead64 frameRbp
            depth <- depth + 1

    // --- Phase 1.5: Forward cleaner callback closures as strong roots ---
    let _ = gcForwardCleanerCallbacks youngFromBase allocPtr youngToBase youngSize

    // --- Phase 2: Cheney scan (process to-space) ---
    let mutable scanPtr = youngToBase
    let mutable keepScanning = 1
    while keepScanning <> 0 do
        let fp = ctxRead64 ctxGcFreePtr
        if scanPtr >= fp then
            keepScanning <- 0
        else
            let objSize = gcScanObject scanPtr youngFromBase allocPtr youngToBase youngSize
            scanPtr <- scanPtr + objSize

    // --- Phase 2.5: Detect dead cleaner objects ---
    let _ = gcDetectDeadCleaners youngFromBase allocPtr

    // --- Phase 3: Flip semispaces ---
    let finalFreePtr = ctxRead64 ctxGcFreePtr
    ctxWrite64 ctxYoungFromBase youngToBase
    ctxWrite64 ctxYoungToBase youngFromBase
    ctxWrite64 ctxAllocPtr finalFreePtr
    ctxWrite64 ctxAllocEnd (youngToBase + youngSize)
    reloadAllocPtr()

    // --- Phase 4: Run cleaner callbacks and compact table ---
    ctxWrite64 ctxGcActive 0
    let _ = gcRunCleaners ()

    finalFreePtr - youngToBase
"""

// ============================================================================
// Runtime compilation pipeline
// ============================================================================

/// Rename all function references in an LExpr (function call targets and closure func names)
let rec private renameFuncs (nameMap: Map<string, string>) (e: L.LExpr) : L.LExpr =
    let r = renameFuncs nameMap
    let rn name = match Map.tryFind name nameMap with Some n -> n | None -> name
    match e with
    | L.LLetVal(v, value, body) -> L.LLetVal(v, value, r body)
    | L.LLetPrim(v, op, args, body) -> L.LLetPrim(v, op, args, r body)
    | L.LLetDup(v1, v2, src, body) -> L.LLetDup(v1, v2, src, r body)
    | L.LDrop(v, body) -> L.LDrop(v, r body)
    | L.LLetCall(v, t, fn, ta, rt, args, body) -> L.LLetCall(v, t, rn fn, ta, rt, args, r body)
    | L.LLetClosureCall(v, c, args, rt, body) -> L.LLetClosureCall(v, c, args, rt, r body)
    | L.LLetBuiltin(v, bn, args, rt, body) -> L.LLetBuiltin(v, bn, args, rt, r body)
    | L.LLetAlloc(v, tn, tag, fields, body) -> L.LLetAlloc(v, tn, tag, fields, r body)
    | L.LLetField(v, obj, idx, body) -> L.LLetField(v, obj, idx, r body)
    | L.LLetTag(v, obj, body) -> L.LLetTag(v, obj, r body)
    | L.LLetNewArray(v, ty, elems, body) -> L.LLetNewArray(v, ty, elems, r body)
    | L.LLetNewObj(v, ty, args, body) -> L.LLetNewObj(v, ty, args, r body)
    | L.LLetMakeClosure(v, fn, env, body) -> L.LLetMakeClosure(v, rn fn, env, r body)
    | L.LLetCont(k, ps, cb, body) -> L.LLetCont(k, ps, r cb, r body)
    | L.LLetRec(defs, body) ->
        let defs' = defs |> List.map (fun d -> { d with Name = rn d.Name; Body = r d.Body })
        L.LLetRec(defs', r body)
    | L.LIf(c, t, e2) -> L.LIf(c, r t, r e2)
    | L.LLetTry(body, cv, cc, ie) -> L.LLetTry(r body, cv, cc, r ie)
    | L.LAppCont _ | L.LHalt _ | L.LThrow _ -> e

/// Check a script source through FCS, returning typed implementation files
let private checkScript (checker: FSharpChecker) (filePath: string) (source: string) =
    let projOptions, _ =
        checker.GetProjectOptionsFromScript(
            filePath,
            SourceText.ofString source,
            assumeDotNetFramework=false,
            useSdkRefs=true)
        |> Async.RunSynchronously
    let projOptions =
        match findFSharpCore() with
        | Some fscorePath ->
            let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
            if hasRef then projOptions
            else
                { projOptions with
                    OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
        | None -> projOptions
    let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
    let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
    if hasErrors then
        for d in results.Diagnostics do
            if d.Severity = FSharpDiagnosticSeverity.Error then
                eprintfn "Runtime compilation error: %s" (d.ToString())
        failwith "Failed to compile runtime library"
    results.AssemblyContents.ImplementationFiles

/// Lower an FCS implementation file through the full pipeline to linear CPS
let private lowerThroughPipeline (gen: NameGen) (file: FSharp.Compiler.Symbols.FSharpImplementationFileContents) : L.LExpr =
    let m = lowerFile gen file
    let flat = flattenModule m
    let lir = Fsc.LowerData.lowerExpr flat
    let closed = Fsc.ClosureConvert.convert lir
    let stx = Fsc.LIRToSTX.convert closed
    let cps = Fsc.CpsEmit.emitFromSTX stx
    Fsc.Linearize.linearizeExpr cps

/// Compile the runtime source and extract function definitions with $rt_ prefix
let private compileRuntime (checker: FSharpChecker) (gen: NameGen) : Fsc.Compiler.FuncInfo list =
    // Write runtime source to a temp file for FCS
    let tmpPath = Path.Combine(Path.GetTempPath(), "fsc_runtime.fsx")
    File.WriteAllText(tmpPath, runtimeSource)
    try
        let files = checkScript checker tmpPath runtimeSource
        match files with
        | [] -> failwith "Runtime compilation produced no files"
        | file :: _ ->
            let linear = lowerThroughPipeline gen file
            let (funcs, _mainExpr) = Fsc.Compiler.extractFuncs linear
            // Build rename map: all extracted function names get $rt_ prefix
            let nameMap =
                funcs
                |> List.map (fun f -> (f.Name, "$rt_" + f.Name))
                |> Map.ofList
            // Apply rename to definitions and bodies
            funcs |> List.map (fun f ->
                { f with
                    Name = "$rt_" + f.Name
                    Body = renameFuncs nameMap f.Body })
    finally
        try File.Delete(tmpPath) with _ -> ()

// ============================================================================
// User-visible prelude — prepended to user source for FCS type checking
// ============================================================================

let private userPrelude = """
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
type BitsAttribute(n: int) =
    inherit System.Attribute()
let registerCleaner (_obj: 'a) (_callback: unit -> unit) : unit = ()
let cleanerCount () : int = 0
let cleanerCap () : int = 0
[<CompilerIntrinsic("obj_addr")>]
let objAddr (_x: 'a) : int = 0
[<CompilerIntrinsic("win32_putc")>]
let win32Putc (charCode: int) : unit = ()
[<CompilerIntrinsic("win32_call0")>]
let win32Call0 (importId: int) : int = 0
[<CompilerIntrinsic("win32_call1")>]
let win32Call1 (importId: int) (a0: int) : int = 0
[<CompilerIntrinsic("win32_call2")>]
let win32Call2 (importId: int) (a0: int) (a1: int) : int = 0
[<CompilerIntrinsic("win32_call3")>]
let win32Call3 (importId: int) (a0: int) (a1: int) (a2: int) : int = 0
[<CompilerIntrinsic("win32_call4")>]
let win32Call4 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) : int = 0
[<CompilerIntrinsic("win32_call5")>]
let win32Call5 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) (a4: int) : int = 0
[<CompilerIntrinsic("win32_call6")>]
let win32Call6 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) (a4: int) (a5: int) : int = 0
[<CompilerIntrinsic("win32_call7")>]
let win32Call7 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) (a4: int) (a5: int) (a6: int) : int = 0
[<CompilerIntrinsic("win32_call9")>]
let win32Call9 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) (a4: int) (a5: int) (a6: int) (a7: int) (a8: int) : int = 0
[<CompilerIntrinsic("win32_call12")>]
let win32Call12 (importId: int) (a0: int) (a1: int) (a2: int) (a3: int) (a4: int) (a5: int) (a6: int) (a7: int) (a8: int) (a9: int) (a10: int) (a11: int) : int = 0
[<CompilerIntrinsic("win32_iat_ptr")>]
let win32IatPtr (importId: int) : int = 0
[<CompilerIntrinsic("win32_scratch")>]
let win32Scratch () : int = 0
[<CompilerIntrinsic("win32_wndproc_thunk")>]
let win32WndProcThunk () : int = 0
[<CompilerIntrinsic("win32_thread_thunk")>]
let win32ThreadThunk () : int = 0
/// Bytes allocated from the bump heap so far (no GC on x86: only grows).
[<CompilerIntrinsic("win32_heap_used")>]
let win32HeapUsed () : int = 0
// Win32 import ids (must match Win32PE.importGroups order).
// [<Literal>] so they lower to constants — win32_call requires a literal id.
[<Literal>]
let W32_ExitProcess = 0
[<Literal>]
let W32_VirtualAlloc = 1
[<Literal>]
let W32_GetStdHandle = 2
[<Literal>]
let W32_WriteFile = 3
[<Literal>]
let W32_Sleep = 4
[<Literal>]
let W32_GetModuleHandleA = 5
[<Literal>]
let W32_MessageBoxA = 6
[<Literal>]
let W32_RegisterClassA = 7
[<Literal>]
let W32_CreateWindowExA = 8
[<Literal>]
let W32_DefWindowProcA = 9
[<Literal>]
let W32_ShowWindow = 10
[<Literal>]
let W32_UpdateWindow = 11
[<Literal>]
let W32_GetDC = 12
[<Literal>]
let W32_ReleaseDC = 13
[<Literal>]
let W32_PeekMessageA = 14
[<Literal>]
let W32_TranslateMessage = 15
[<Literal>]
let W32_DispatchMessageA = 16
[<Literal>]
let W32_FillRect = 17
[<Literal>]
let W32_InvalidateRect = 18
[<Literal>]
let W32_GetMessageA = 19
[<Literal>]
let W32_PostQuitMessage = 20
[<Literal>]
let W32_IsWindow = 21
[<Literal>]
let W32_LoadCursorA = 22
[<Literal>]
let W32_GetAsyncKeyState = 23
[<Literal>]
let W32_BeginPaint = 24
[<Literal>]
let W32_EndPaint = 25
[<Literal>]
let W32_SetTimer = 26
[<Literal>]
let W32_KillTimer = 27
[<Literal>]
let W32_GetClientRect = 28
[<Literal>]
let W32_SetWindowTextA = 29
[<Literal>]
let W32_GetWindowTextA = 30
[<Literal>]
let W32_SendMessageA = 31
[<Literal>]
let W32_EnableWindow = 32
[<Literal>]
let W32_MoveWindow = 33
[<Literal>]
let W32_CreateSolidBrush = 34
[<Literal>]
let W32_Rectangle = 35
[<Literal>]
let W32_TextOutA = 36
[<Literal>]
let W32_SetTextColor = 37
[<Literal>]
let W32_SetBkColor = 38
[<Literal>]
let W32_SetBkMode = 39
[<Literal>]
let W32_SelectObject = 40
[<Literal>]
let W32_DeleteObject = 41
[<Literal>]
let W32_GetStockObject = 42
[<Literal>]
let W32_CreateCompatibleDC = 43
[<Literal>]
let W32_CreateCompatibleBitmap = 44
[<Literal>]
let W32_BitBlt = 45
[<Literal>]
let W32_DeleteDC = 46
[<Literal>]
let W32_InitCommonControls = 47
[<Literal>]
let W32_DestroyWindow = 48
[<Literal>]
let W32_GetFocus = 49
[<Literal>]
let W32_CreateMenu = 50
[<Literal>]
let W32_CreatePopupMenu = 51
[<Literal>]
let W32_AppendMenuA = 52
[<Literal>]
let W32_SetMenu = 53
[<Literal>]
let W32_GetWindowRect = 54
[<Literal>]
let W32_IsDialogMessageA = 55
[<Literal>]
let W32_CreateAcceleratorTableA = 56
[<Literal>]
let W32_TranslateAcceleratorA = 57
[<Literal>]
let W32_GetOpenFileNameA = 58
[<Literal>]
let W32_GetSaveFileNameA = 59
[<Literal>]
let W32_CreateFileA = 60
[<Literal>]
let W32_ReadFile = 61
[<Literal>]
let W32_CloseHandle = 62
[<Literal>]
let W32_GetPrivateProfileStringA = 63
[<Literal>]
let W32_WritePrivateProfileStringA = 64
[<Literal>]
let W32_CreateFontA = 65
[<Literal>]
let W32_GetTextExtentPoint32A = 66
[<Literal>]
let W32_CreateThread = 67
[<Literal>]
let W32_PostMessageA = 68
// more window messages
[<Literal>]
let WM_COMMAND = 273
[<Literal>]
let WM_CTLCOLORSTATIC = 312
[<Literal>]
let WM_CTLCOLOREDIT = 307
[<Literal>]
let WM_CTLCOLORBTN = 309
// Window message ids
[<Literal>]
let WM_DESTROY = 2
[<Literal>]
let WM_PAINT = 15
[<Literal>]
let WM_TIMER = 275
[<Literal>]
let WM_HSCROLL = 276
[<Literal>]
let WM_SIZE = 5
[<Literal>]
let WM_NOTIFY = 78
[<Literal>]
let WM_APP = 32768
[<Literal>]
let WM_LBUTTONDOWN = 513
[<Literal>]
let WM_KEYDOWN = 256
/// Pointer to a string's UTF-8 bytes (NUL-terminated by header padding).
let strData (s: string) : int = objAddr s + 16
let win32MessageBox (text: string) (caption: string) (flags: int) : int =
    win32Call4 W32_MessageBoxA 0 (strData text) (strData caption) flags
let win32Sleep (ms: int) : int = win32Call1 W32_Sleep ms
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int) : int = 0
[<CompilerIntrinsic("ptr_read32_off")>]
let ptrRead32Off (baseAddr: int) (offset: int) : int = 0
[<CompilerIntrinsic("ptr_read32_idx")>]
let ptrRead32Idx (baseAddr: int) (offset: int) (index: int) (scale: int) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (addr: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_off")>]
let ptrWrite32Off (baseAddr: int) (offset: int) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write32_idx")>]
let ptrWrite32Idx (baseAddr: int) (offset: int) (index: int) (scale: int) (value: int) : unit = ()
/// Bytes per heap-object slot on the target arch (8 on x64, 4 on x86). Lets the
/// shared copying collector stride objects correctly for either word size.
[<CompilerIntrinsic("gc_slot_bytes")>]
let gcSlotBytes () : int = 8
[<CompilerIntrinsic("port_in8")>]
let portIn8 (port: int) : int = 0
[<CompilerIntrinsic("port_out8")>]
let portOut8 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in16")>]
let portIn16 (port: int) : int = 0
[<CompilerIntrinsic("port_out16")>]
let portOut16 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("port_in32")>]
let portIn32 (port: int) : int = 0
[<CompilerIntrinsic("port_out32")>]
let portOut32 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("cpu_hlt")>]
let cpuHlt () : unit = ()
[<CompilerIntrinsic("cpu_sti")>]
let cpuSti () : unit = ()
[<CompilerIntrinsic("cpu_cli")>]
let cpuCli () : unit = ()
[<CompilerIntrinsic("cpu_pause")>]
let cpuPause () : unit = ()
[<CompilerIntrinsic("cpu_mfence")>]
let cpuMfence () : unit = ()
[<CompilerIntrinsic("cpu_rdtsc")>]
let cpuRdtsc () : int = 0
[<CompilerIntrinsic("cpu_read_rsp")>]
let cpuReadRsp () : int = 0
[<CompilerIntrinsic("cpu_lidt")>]
let cpuLidt (addr: int) : unit = ()
[<CompilerIntrinsic("cpu_lgdt")>]
let cpuLgdt (addr: int) : unit = ()
[<CompilerIntrinsic("cpu_ltr")>]
let cpuLtr (selector: int) : unit = ()
[<CompilerIntrinsic("cpu_swapgs")>]
let cpuSwapgs () : unit = ()
[<CompilerIntrinsic("process_switch")>]
let processSwitch (saveArea: int) (loadArea: int) (newCtx: int) : unit = ()
[<CompilerIntrinsic("ctx_self_addr")>]
let ctxSelfAddr () : int = 0
[<CompilerIntrinsic("ctx_read64")>]
let ctxRead64 (offset: int) : int = 0
[<CompilerIntrinsic("ctx_write64")>]
let ctxWrite64 (offset: int) (value: int) : unit = ()
[<CompilerIntrinsic("reload_alloc_ptr")>]
let reloadAllocPtr () : unit = ()
[<CompilerIntrinsic("call_closure0")>]
let callClosure0 (closurePtr: int) : int = 0
[<CompilerIntrinsic("call_closure1")>]
let callClosure1 (closurePtr: int) (arg: int) : int = 0
[<CompilerIntrinsic("cpu_read_cs")>]
let cpuReadCS () : int = 0
[<CompilerIntrinsic("cpu_xchg64")>]
let cpuXchg64 (addr: int) (value: int) : int = 0
[<CompilerIntrinsic("cpu_read_cr3")>]
let cpuReadCr3 () : int = 0
[<CompilerIntrinsic("cpu_write_cr3")>]
let cpuWriteCr3 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_cr0")>]
let cpuReadCr0 () : int = 0
[<CompilerIntrinsic("cpu_write_cr0")>]
let cpuWriteCr0 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_cr4")>]
let cpuReadCr4 () : int = 0
[<CompilerIntrinsic("cpu_write_cr4")>]
let cpuWriteCr4 (v: int) : unit = ()
[<CompilerIntrinsic("cpu_read_msr")>]
let cpuReadMsr (msr: int) : int = 0
[<CompilerIntrinsic("cpu_write_msr")>]
let cpuWriteMsr (msr: int) (v: int) : unit = ()
[<CompilerIntrinsic("cpu_cpuid")>]
let cpuCpuid (leaf: int) : int = 0
[<CompilerIntrinsic("cpu_vmxon")>]
let cpuVmxon (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmptrld")>]
let cpuVmptrld (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmclear")>]
let cpuVmclear (addr: int) : int = 0
[<CompilerIntrinsic("cpu_vmwrite")>]
let cpuVmwrite (field: int) (value: int) : int = 0
[<CompilerIntrinsic("cpu_vmread")>]
let cpuVmread (field: int) : int = 0
[<CompilerIntrinsic("cpu_vmlaunch")>]
let cpuVmlaunch () : int = 0
[<CompilerIntrinsic("cpu_vmresume")>]
let cpuVmresume () : int = 0
[<CompilerIntrinsic("cpu_invept")>]
let cpuInvept (type_: int) (desc: int) : int = 0
[<CompilerIntrinsic("cpu_vmrun")>]
let cpuVmrun (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmload")>]
let cpuVmload (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmsave")>]
let cpuVmsave (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_clgi")>]
let cpuClgi () : unit = ()
[<CompilerIntrinsic("cpu_stgi")>]
let cpuStgi () : unit = ()
[<CompilerIntrinsic("struct_at")>]
let structAt<'T> (addr: int) : 'T = Unchecked.defaultof<'T>
"""

// ============================================================================
// Multi-file project support
// ============================================================================

/// Check multiple .fs files as a project using FCS.
/// Writes userPrelude as a temp _prelude.fs, gets base options from a dummy script,
/// then overrides SourceFiles with the prelude + real .fs files.
let private checkProject (checker: FSharpChecker) (sourceFiles: string list) =
    // Write userPrelude to a temp file as first source
    let preludePath = Path.Combine(Path.GetTempPath(), "_prelude.fs")
    File.WriteAllText(preludePath, "[<AutoOpen>]\nmodule Prelude\n" + userPrelude)

    // Get base options from a dummy script (for FSharp.Core refs etc.)
    let dummyOpts, _ =
        checker.GetProjectOptionsFromScript(
            "dummy.fsx", SourceText.ofString "let x = 1",
            assumeDotNetFramework=false, useSdkRefs=true)
        |> Async.RunSynchronously

    // Override SourceFiles with our real .fs files
    let allFiles = preludePath :: sourceFiles |> Array.ofList
    let projOptions = { dummyOpts with SourceFiles = allFiles }
    let projOptions =
        match findFSharpCore() with
        | Some fscorePath ->
            let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
            if hasRef then projOptions
            else { projOptions with OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
        | None -> projOptions

    let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
    let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
    if hasErrors then
        for d in results.Diagnostics do
            if d.Severity = FSharpDiagnosticSeverity.Error then
                eprintfn "%s" (d.ToString())
        try File.Delete(preludePath) with _ -> ()
        None
    else
        try File.Delete(preludePath) with _ -> ()
        Some results

/// Unwrap FCS module entities to get inner declarations.
/// For [<AutoOpen>] module Foo, the file has one Entity wrapping the real decls.
let rec private unwrapModuleDecls (decls: FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration list) =
    decls |> List.collect (fun d ->
        match d with
        | FSharp.Compiler.Symbols.FSharpImplementationFileDeclaration.Entity(entity, subDecls) when entity.IsFSharpModule ->
            unwrapModuleDecls subDecls
        | other -> [other])

/// Lower multiple implementation files by merging all declarations into one Module
let private lowerMultiFile (gen: NameGen) (results: FSharp.Compiler.CodeAnalysis.FSharpCheckProjectResults) : L.LExpr =
    let allDecls =
        results.AssemblyContents.ImplementationFiles
        |> List.collect (fun f -> unwrapModuleDecls f.Declarations)
    let merged : Fsc.IR.Module =
        { Name = "Merged"
          Decls = allDecls |> List.collect (lowerDeclaration gen) }
    let flat = flattenModule merged
    let lir = Fsc.LowerData.lowerExpr flat
    let closed = Fsc.ClosureConvert.convert lir
    let stx = Fsc.LIRToSTX.convert closed
    let cps = Fsc.CpsEmit.emitFromSTX stx
    Fsc.Linearize.linearizeExpr cps

/// Expand #load "file.fsx" directives by inlining referenced file contents.
/// Resolves paths relative to the directory of the file containing the directive.
/// Tracks loaded files to prevent duplicate inclusion and cycles.
let private expandLoads (baseDir: string) (source: string) =
    let loaded = System.Collections.Generic.HashSet<string>()
    let rec expand (dir: string) (text: string) =
        let lines = text.Split('\n')
        let sb = System.Text.StringBuilder()
        for line in lines do
            let trimmed = line.TrimStart()
            if trimmed.StartsWith("#load ") then
                // Extract filename from #load "filename"
                let rest = trimmed.Substring(6).Trim()
                if rest.Length >= 2 && rest.[0] = '"' then
                    let endQuote = rest.IndexOf('"', 1)
                    if endQuote > 1 then
                        let relPath = rest.Substring(1, endQuote - 1)
                        let fullPath = Path.GetFullPath(Path.Combine(dir, relPath))
                        if loaded.Add(fullPath) then
                            if File.Exists(fullPath) then
                                let childDir = Path.GetDirectoryName(fullPath)
                                let childSource = File.ReadAllText(fullPath)
                                let expanded = expand childDir childSource
                                sb.AppendLine(sprintf "// --- #load \"%s\" ---" relPath) |> ignore
                                sb.Append(expanded : string) |> ignore
                                sb.AppendLine(sprintf "// --- end #load \"%s\" ---" relPath) |> ignore
                            else
                                eprintfn "Warning: #load file not found: %s" fullPath
                                sb.AppendLine(line) |> ignore
                        // else: already loaded, skip duplicate
                    else sb.AppendLine(line) |> ignore
                else sb.AppendLine(line) |> ignore
            else sb.AppendLine(line) |> ignore
        sb.ToString()
    expand baseDir source

/// Read source file with #load expansion
let private readSource (filePath: string) =
    let baseDir = Path.GetDirectoryName(filePath)
    let raw = File.ReadAllText(filePath)
    expandLoads baseDir raw

let private emitBin (argv: string[]) =
    // --emit-bin <output.bin> <input1.fs> [input2.fs ...]
    if argv.Length < 3 then
        eprintfn "Usage: fsc --emit-bin <output.bin> <input1.fs> [input2.fs ...]"
        1
    else
    let outPath = argv.[1]
    let sourceFiles = argv.[2..] |> Array.toList |> List.map Path.GetFullPath
    let isMultiFile = sourceFiles.Length > 1 || sourceFiles |> List.forall (fun f -> f.EndsWith(".fs"))

    let missing = sourceFiles |> List.filter (fun f -> not (File.Exists f))
    if missing.Length > 0 then
        for f in missing do eprintfn "Error: File not found: %s" f
        1
    else

    let checker = FSharpChecker.Create(keepAssemblyContents=true)

    let resultsOpt =
        if isMultiFile then
            checkProject checker sourceFiles
        else
            let filePath = sourceFiles.Head
            let source = userPrelude + readSource filePath
            let tmpUserPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            let projOptions, _ =
                checker.GetProjectOptionsFromScript(
                    tmpUserPath, SourceText.ofString source,
                    assumeDotNetFramework=false, useSdkRefs=true)
                |> Async.RunSynchronously
            let projOptions =
                match findFSharpCore() with
                | Some fscorePath ->
                    let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                    if hasRef then projOptions
                    else { projOptions with OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
                | None -> projOptions
            let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
            let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
            if hasErrors then
                for d in results.Diagnostics do
                    if d.Severity = FSharpDiagnosticSeverity.Error then
                        eprintfn "%s" (d.ToString())
                eprintfn "Compilation failed."
                try File.Delete(tmpUserPath) with _ -> ()
                None
            else
                try File.Delete(tmpUserPath) with _ -> ()
                Some results

    match resultsOpt with
    | None -> 1
    | Some results ->

    let gen = NameGen()
    let runtimeFuncs = compileRuntime checker gen
    eprintfn "Runtime: %d functions compiled" runtimeFuncs.Length

    if results.AssemblyContents.ImplementationFiles.IsEmpty then
        eprintfn "No implementation files found."; 1
    else
        let linear =
            if isMultiFile then lowerMultiFile gen results
            else lowerThroughPipeline gen results.AssemblyContents.ImplementationFiles.Head
        let compiled = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear

        // Write raw code bytes
        File.WriteAllBytes(outPath, compiled.Code)
        eprintfn "Wrote %d bytes to %s" compiled.Code.Length outPath

        // Write function table metadata alongside
        let metaPath = outPath + ".meta"
        use w = new StreamWriter(metaPath)
        w.WriteLine(sprintf "code_size=%d" compiled.Code.Length)
        w.WriteLine(sprintf "func_count=%d" compiled.FuncTable.Length)
        for (name, offset) in compiled.FuncTable do
            w.WriteLine(sprintf "func=%s:%d" name offset)
        eprintfn "Wrote metadata to %s" metaPath

        0

let private emitUefi (argv: string[]) =
    // --emit-uefi <output.img> <input1.fs> [input2.fs ...]
    if argv.Length < 3 then
        eprintfn "Usage: fsc --emit-uefi <output.img> <input1.fs> [input2.fs ...]"
        1
    else
    let outPath = argv.[1]
    let sourceFiles = argv.[2..] |> Array.toList |> List.map Path.GetFullPath
    let isMultiFile = sourceFiles.Length > 1 || sourceFiles |> List.forall (fun f -> f.EndsWith(".fs"))

    let missing = sourceFiles |> List.filter (fun f -> not (File.Exists f))
    if missing.Length > 0 then
        for f in missing do eprintfn "Error: File not found: %s" f
        1
    else

    let checker = FSharpChecker.Create(keepAssemblyContents=true)

    let resultsOpt =
        if isMultiFile then
            checkProject checker sourceFiles
        else
            let filePath = sourceFiles.Head
            let source = userPrelude + readSource filePath
            let tmpUserPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            let projOptions, _ =
                checker.GetProjectOptionsFromScript(
                    tmpUserPath, SourceText.ofString source,
                    assumeDotNetFramework=false, useSdkRefs=true)
                |> Async.RunSynchronously
            let projOptions =
                match findFSharpCore() with
                | Some fscorePath ->
                    let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                    if hasRef then projOptions
                    else { projOptions with OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
                | None -> projOptions
            let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
            let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
            if hasErrors then
                for d in results.Diagnostics do
                    if d.Severity = FSharpDiagnosticSeverity.Error then
                        eprintfn "%s" (d.ToString())
                eprintfn "Compilation failed."
                try File.Delete(tmpUserPath) with _ -> ()
                None
            else
                try File.Delete(tmpUserPath) with _ -> ()
                Some results

    match resultsOpt with
    | None -> 1
    | Some results ->

    let gen = NameGen()
    let runtimeFuncs = compileRuntime checker gen
    eprintfn "Runtime: %d functions compiled" runtimeFuncs.Length

    if results.AssemblyContents.ImplementationFiles.IsEmpty then
        eprintfn "No implementation files found."; 1
    else
        let linear =
            if isMultiFile then lowerMultiFile gen results
            else lowerThroughPipeline gen results.AssemblyContents.ImplementationFiles.Head
        let compiled = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear
        eprintfn "Compiled %d bytes of x86-64 code (%d functions)" compiled.Code.Length compiled.FuncTable.Length

        // Build bootable UEFI disk image
        let diskImage = Fsc.BootImage.buildBootableImage compiled.Code compiled.FuncTable
        File.WriteAllBytes(outPath, diskImage)
        eprintfn "Wrote %d byte UEFI disk image to %s" diskImage.Length outPath

        0

let private emitPE (argv: string[]) =
    // --emit-pe <output.efi> <input1.fs> [input2.fs ...]
    // Also supports legacy single .fsx file
    if argv.Length < 3 then
        eprintfn "Usage: fsc --emit-pe <output.efi> <input1.fs> [input2.fs ...]"
        1
    else
    let outPath = argv.[1]
    let sourceFiles = argv.[2..] |> Array.toList |> List.map Path.GetFullPath
    let isMultiFile = sourceFiles.Length > 1 || sourceFiles |> List.forall (fun f -> f.EndsWith(".fs"))

    // Validate all source files exist
    let missing = sourceFiles |> List.filter (fun f -> not (File.Exists f))
    if missing.Length > 0 then
        for f in missing do eprintfn "Error: File not found: %s" f
        1
    else

    let checker = FSharpChecker.Create(keepAssemblyContents=true)

    let resultsOpt =
        if isMultiFile then
            // Multi-file .fs project mode
            checkProject checker sourceFiles
        else
            // Legacy single .fsx file mode
            let filePath = sourceFiles.Head
            let source = userPrelude + readSource filePath
            let tmpUserPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            let projOptions, _ =
                checker.GetProjectOptionsFromScript(
                    tmpUserPath, SourceText.ofString source,
                    assumeDotNetFramework=false, useSdkRefs=true)
                |> Async.RunSynchronously
            let projOptions =
                match findFSharpCore() with
                | Some fscorePath ->
                    let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                    if hasRef then projOptions
                    else { projOptions with OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
                | None -> projOptions
            let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
            let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
            if hasErrors then
                for d in results.Diagnostics do
                    if d.Severity = FSharpDiagnosticSeverity.Error then
                        eprintfn "%s" (d.ToString())
                eprintfn "Compilation failed."
                try File.Delete(tmpUserPath) with _ -> ()
                None
            else
                try File.Delete(tmpUserPath) with _ -> ()
                Some results

    match resultsOpt with
    | None -> 1
    | Some results ->

    let gen = NameGen()
    let runtimeFuncs = compileRuntime checker gen
    eprintfn "Runtime: %d functions compiled" runtimeFuncs.Length

    if results.AssemblyContents.ImplementationFiles.IsEmpty then
        eprintfn "No implementation files found."; 1
    else
        let linear =
            if isMultiFile then lowerMultiFile gen results
            else lowerThroughPipeline gen results.AssemblyContents.ImplementationFiles.Head
        let compiled = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear
        eprintfn "Compiled %d bytes of x86-64 code (%d functions)" compiled.Code.Length compiled.FuncTable.Length

        for (name, offset) in compiled.FuncTable do
            eprintfn "  func[%s] = %d" name offset

        // Relocate string literals into code section for PE
        let code = compiled.Code
        let codeLen = code.Length
        if compiled.StringPool.Count > 0 then
            // Build set of host pointers for fast lookup
            let hostPtrs = System.Collections.Generic.Dictionary<uint64, int>() // hostPtr → offset in blob
            let blobParts = ResizeArray<byte[]>()
            let mutable blobOffset = 0
            for kvp in compiled.StringPool do
                let ptr = kvp.Value
                let header = System.Runtime.InteropServices.Marshal.ReadInt64(ptr)
                let objSize = Fsc.ObjectLayout.objectSize header
                let objBytes : byte[] = Array.zeroCreate objSize
                System.Runtime.InteropServices.Marshal.Copy(ptr, objBytes, 0, objSize)
                hostPtrs.[uint64 (int64 ptr)] <- blobOffset
                blobParts.Add(objBytes)
                blobOffset <- blobOffset + objSize
            let stringBlob = Array.zeroCreate blobOffset
            let mutable pos = 0
            for part in blobParts do
                System.Array.Copy(part, 0, stringBlob, pos, part.Length)
                pos <- pos + part.Length
            // Scan code for movImm64 with string host pointers and replace with lea [rip+rel32]
            let mutable i = 0
            while i <= codeLen - 10 do
                let b0 = code.[i]
                if (b0 = 0x48uy || b0 = 0x49uy) && code.[i+1] >= 0xB8uy && code.[i+1] <= 0xBFuy then
                    let imm = System.BitConverter.ToUInt64(code, i + 2)
                    match hostPtrs.TryGetValue(imm) with
                    | true, strOff ->
                        // REX: preserve REX.B bit from original
                        let rexB = int (b0 &&& 0x01uy)
                        let low3 = int (code.[i+1]) - 0xB8
                        // LEA reg, [rip+rel32]: REX.W [0x8D] [modrm]
                        code.[i]   <- byte (0x48 ||| rexB)  // REX.W (+ REX.B if needed)
                        code.[i+1] <- 0x8Duy                // LEA opcode
                        code.[i+2] <- byte ((low3 <<< 3) ||| 0x05) // ModRM: reg, [rip+disp32]
                        // rel32 = target - (instrAddr + 7), target = codeLen + strOff
                        let target = codeLen + strOff
                        let rel = target - (i + 7)
                        let relBytes = System.BitConverter.GetBytes(int32 rel)
                        code.[i+3] <- relBytes.[0]
                        code.[i+4] <- relBytes.[1]
                        code.[i+5] <- relBytes.[2]
                        code.[i+6] <- relBytes.[3]
                        // 3-byte NOP
                        code.[i+7] <- 0x0Fuy
                        code.[i+8] <- 0x1Fuy
                        code.[i+9] <- 0x00uy
                        i <- i + 10
                    | _ -> i <- i + 1
                else
                    i <- i + 1
            let relocatedCode = Array.append code stringBlob
            eprintfn "Relocated %d strings (%d bytes) into code section" compiled.StringPool.Count stringBlob.Length
            let stub = Fsc.BootImage.generateUefiStub(compiled.FuncTable)
            let combined = Array.append stub relocatedCode
            let pe = Fsc.BootImage.buildPE combined
            File.WriteAllBytes(outPath, pe)
            eprintfn "Wrote %d byte UEFI PE to %s (stub=%d, code=%d, funcs=%d)" pe.Length outPath stub.Length relocatedCode.Length compiled.FuncTable.Length
        else
            let stub = Fsc.BootImage.generateUefiStub(compiled.FuncTable)
            let combined = Array.append stub code
            let pe = Fsc.BootImage.buildPE combined
            File.WriteAllBytes(outPath, pe)
            eprintfn "Wrote %d byte UEFI PE to %s (stub=%d, code=%d, funcs=%d)" pe.Length outPath stub.Length code.Length compiled.FuncTable.Length

        0

let private emitWin32 (argv: string[]) =
    // --emit-win32 <output.exe> <input1.fs> [input2.fs ...]
    if argv.Length < 3 then
        eprintfn "Usage: fsc --emit-win32 <output.exe> <input1.fs> [input2.fs ...]"
        1
    else
    let outPath = argv.[1]
    let sourceFiles = argv.[2..] |> Array.toList |> List.map Path.GetFullPath
    let isMultiFile = sourceFiles.Length > 1 || sourceFiles |> List.forall (fun f -> f.EndsWith(".fs"))

    let missing = sourceFiles |> List.filter (fun f -> not (File.Exists f))
    if missing.Length > 0 then
        for f in missing do eprintfn "Error: File not found: %s" f
        1
    else

    let checker = FSharpChecker.Create(keepAssemblyContents=true)

    let resultsOpt =
        if isMultiFile then
            checkProject checker sourceFiles
        else
            let filePath = sourceFiles.Head
            let source = userPrelude + readSource filePath
            let tmpUserPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            let projOptions, _ =
                checker.GetProjectOptionsFromScript(
                    tmpUserPath, SourceText.ofString source,
                    assumeDotNetFramework=false, useSdkRefs=true)
                |> Async.RunSynchronously
            let projOptions =
                match findFSharpCore() with
                | Some fscorePath ->
                    let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                    if hasRef then projOptions
                    else { projOptions with OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
                | None -> projOptions
            let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously
            let hasErrors = results.Diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
            if hasErrors then
                for d in results.Diagnostics do
                    if d.Severity = FSharpDiagnosticSeverity.Error then eprintfn "%s" (d.ToString())
                eprintfn "Compilation failed."
                try File.Delete(tmpUserPath) with _ -> ()
                None
            else
                try File.Delete(tmpUserPath) with _ -> ()
                Some results

    match resultsOpt with
    | None -> 1
    | Some results ->

    // Switch the whole toolchain to 32-bit x86 codegen.
    Fsc.Asm.Encoding.arch64 <- false
    Fsc.CodeGen.arch <- Fsc.CodeGen.x86Cfg

    let gen = NameGen()
    // Compile the GC/cleaner runtime for x86 too (cheneyCollect, gcCopyObject,
    // ...). It's wired into the image's context so the bump allocator can
    // collect instead of aborting on heap exhaustion.
    let runtimeFuncs = compileRuntime checker gen
    eprintfn "Runtime: %d functions compiled (x86)" runtimeFuncs.Length

    if results.AssemblyContents.ImplementationFiles.IsEmpty then
        eprintfn "No implementation files found."; 1
    else
        let linear =
            if isMultiFile then lowerMultiFile gen results
            else lowerThroughPipeline gen results.AssemblyContents.ImplementationFiles.Head

        let numBuiltins = Fsc.Win32PE.putcBuiltinId + 1

        // Pass 1: compile with placeholder bases to learn code/string sizes.
        Fsc.CodeGen.resetStringVirtual 0x40000000L
        let pass1 = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear
        let blobLen1 =
            Fsc.CodeGen.stringVirtualMap
            |> Seq.sumBy (fun kvp ->
                Fsc.ObjectLayout.objectSize (System.Runtime.InteropServices.Marshal.ReadInt64(kvp.Value)))

        // Resolve the full image layout, then point codegen at the real VAs.
        let layout = Fsc.Win32PE.computeLayout pass1.Code.Length blobLen1 pass1.FuncTable.Length numBuiltins
        Fsc.CodeGen.win32IatSlotVA <- Fsc.Win32PE.iatSlotVA layout
        Fsc.CodeGen.win32ScratchVA <- Fsc.Win32PE.scratchVA layout
        Fsc.CodeGen.win32WndProcThunkVA <- Fsc.Win32PE.wndProcThunkVA layout
        Fsc.CodeGen.win32ThreadThunkVA <- Fsc.Win32PE.threadThunkVA layout
        Fsc.CodeGen.win32IatTableVA <- Fsc.Win32PE.iatPtrTableVA layout
        Fsc.CodeGen.resetStringVirtual (Fsc.Win32PE.strBlobVA pass1.Code.Length)

        // Pass 2: recompile with real string/IAT/scratch VAs (identical sizes).
        let compiled = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear
        eprintfn "Compiled %d bytes of x86 code (%d functions)" compiled.Code.Length compiled.FuncTable.Length

        // Extract the string blob in VA order.
        let blob =
            let entries =
                Fsc.CodeGen.stringVirtualMap
                |> Seq.sortBy (fun kvp -> kvp.Key)
                |> Seq.map (fun kvp ->
                    let host = kvp.Value
                    let header = System.Runtime.InteropServices.Marshal.ReadInt64(host)
                    let size = Fsc.ObjectLayout.objectSize header
                    let bytes : byte[] = Array.zeroCreate size
                    System.Runtime.InteropServices.Marshal.Copy(host, bytes, 0, size)
                    bytes)
                |> Seq.toArray
            Array.concat entries

        // Serialize the GC tables (flat 8-byte-int format, matching the JIT
        // path in Runner.fs) and locate the collector entry.
        let i64 (acc: System.Collections.Generic.List<byte>) (v: int) =
            acc.AddRange(System.BitConverter.GetBytes(int64 v))
        let typeDescBytes =
            let acc = System.Collections.Generic.List<byte>()
            for i in 0 .. compiled.TypeDescs.Count - 1 do
                acc.AddRange(System.BitConverter.GetBytes(compiled.TypeDescs.GetBitmask(i)))
            acc.ToArray()
        let stackMapBytes =
            let acc = System.Collections.Generic.List<byte>()
            for sm in compiled.StackMaps do
                i64 acc sm.FrameSlots.Length
                for s in sm.FrameSlots do i64 acc s
            acc.ToArray()
        let funcGcInfoBytes =
            let acc = System.Collections.Generic.List<byte>()
            for fi in compiled.FuncGcInfo do
                i64 acc fi.CodeOffset; i64 acc fi.CodeSize; i64 acc fi.PointerSlots.Length
                for s in fi.PointerSlots do i64 acc s
            acc.ToArray()
        let cheneyOff =
            compiled.FuncTable
            |> List.tryPick (fun (n, o) -> if n = "$rt_cheneyCollect" then Some o else None)
            |> Option.defaultValue -1
        let gcImage : Fsc.Win32PE.GcImage =
            { TypeDescBytes = typeDescBytes
              StackMapBytes = stackMapBytes; StackMapCount = compiled.StackMaps.Length
              FuncGcInfoBytes = funcGcInfoBytes; FuncGcInfoCount = compiled.FuncGcInfo.Length
              CheneyOffset = cheneyOff }
        eprintfn "GC: cheney@%d, %d typedescs, %d stackmaps, %d funcgcinfo"
                 cheneyOff compiled.TypeDescs.Count compiled.StackMaps.Length compiled.FuncGcInfo.Length

        let pe = Fsc.Win32PE.buildWin32PE compiled.Code blob compiled.FuncTable numBuiltins gcImage
        File.WriteAllBytes(outPath, pe)
        eprintfn "Wrote %d byte Win32 PE32 to %s (strings=%d bytes)" pe.Length outPath blob.Length
        0

let mainImpl (argv: string[]) =
    if argv.Length >= 1 && argv.[0] = "--emit-win32" then
        emitWin32 argv
    elif argv.Length >= 1 && argv.[0] = "--emit-pe" then
        emitPE argv
    elif argv.Length >= 1 && argv.[0] = "--emit-uefi" then
        emitUefi argv
    elif argv.Length >= 1 && argv.[0] = "--emit-bin" then
        emitBin argv
    elif argv.Length < 1 then
        eprintfn "Usage: fsc <file.fsx>"
        1
    else
        let filePath = Path.GetFullPath(argv.[0])
        if not (File.Exists filePath) then
            eprintfn "Error: File not found: %s" filePath
            1
        else

        let checker = FSharpChecker.Create(keepAssemblyContents=true)
        let userPrelude = userPrelude
        let source = userPrelude + readSource filePath

        // Write modified source to temp file so FCS can read it
        let tmpUserPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(filePath))
        File.WriteAllText(tmpUserPath, source)

        // Get project options for the script file
        let projOptions, diagnostics =
            checker.GetProjectOptionsFromScript(
                tmpUserPath,
                SourceText.ofString source,
                assumeDotNetFramework=false,
                useSdkRefs=true)
            |> Async.RunSynchronously

        // If there are issues with FSharp.Core resolution, patch the options
        let projOptions =
            match findFSharpCore() with
            | Some fscorePath ->
                let hasRef = projOptions.OtherOptions |> Array.exists (fun o -> o.Contains("FSharp.Core.dll"))
                if hasRef then projOptions
                else
                    { projOptions with
                        OtherOptions = Array.append projOptions.OtherOptions [| "-r:" + fscorePath |] }
            | None -> projOptions

        for d in diagnostics do
            eprintfn "%s" (d.ToString())

        // Parse and check the project
        let results = checker.ParseAndCheckProject(projOptions) |> Async.RunSynchronously

        // Report diagnostics
        let mutable hasErrors = false
        for d in results.Diagnostics do
            if d.Severity = FSharpDiagnosticSeverity.Error then
                hasErrors <- true
            eprintfn "%s" (d.ToString())

        if hasErrors then
            eprintfn "Compilation failed with errors."
            1
        else

        let gen = NameGen()

        // Compile the runtime library
        let runtimeFuncs = compileRuntime checker gen
        eprintfn "Runtime: %d functions compiled" runtimeFuncs.Length

        match results.AssemblyContents.ImplementationFiles with
        | [] ->
            eprintfn "No implementation files found."
            1
        | files ->
            for file in files do
                let m = lowerFile gen file
                printfn "%s" (prettyPrintModule m)
                printfn ""
                let flat = flattenModule m
                printfn "=== Flat: %s ===" m.Name
                printfn "%s" (prettyPrint flat)
                printfn ""
                let lir = Fsc.LowerData.lowerExpr flat
                printfn "=== LIR: %s ===" m.Name
                printfn "%s" (Fsc.LIR.prettyPrint lir)
                printfn ""

                let closed = Fsc.ClosureConvert.convert lir
                printfn "=== Closure-converted: %s ===" m.Name
                printfn "%s" (Fsc.LIR.prettyPrint closed)
                printfn ""

                let stx = Fsc.LIRToSTX.convert closed
                printfn "=== STX: %s ===" m.Name
                printfn "%s" (Fsc.STX.prettyTerm stx)
                printfn ""

                let cps = Fsc.CpsEmit.emitFromSTX stx
                printfn "=== CPS: %s ===" m.Name
                printfn "%s" (Fsc.CPS.prettyPrint cps)
                printfn ""

                let linear = Fsc.Linearize.linearizeExpr cps
                printfn "=== Linear CPS: %s ===" m.Name
                printfn "%s" (Fsc.Linearize.prettyPrint linear)
                printfn ""

                // Compile and run via multi-function pipeline
                let compiled = Fsc.Compiler.compileModule Fsc.Asm.X64Backend.x64Backend runtimeFuncs linear
                printfn "=== x64: %s === (%d bytes, %d functions)" m.Name compiled.Code.Length compiled.FuncTable.Length
                // Print hex dump
                for i in 0 .. compiled.Code.Length - 1 do
                    if i > 0 && i % 16 = 0 then printfn ""
                    printf "%02x " compiled.Code.[i]
                printfn ""
                printfn ""

                // Run the generated code
                printfn "=== Running ==="
                let result = Fsc.Runner.runModule compiled
                printfn "Result: %d" result
                printfn ""
            try File.Delete(tmpUserPath) with _ -> ()
            0

[<EntryPoint>]
let main (argv: string[]) =
    mainImpl argv
