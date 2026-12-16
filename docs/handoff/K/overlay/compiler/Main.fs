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
[<CompilerIntrinsic("mem_copy_words")>]
let memCopyWords (dst: int) (src: int) (nWords: int) : unit = ()
[<CompilerIntrinsic("cpu_ud2")>]
let cpuUd2 () : unit = ()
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
/// lock cmpxchg [addr], desired if [addr] = expected; returns the old value
[<CompilerIntrinsic("cpu_cmpxchg64")>]
let cpuCmpxchg64 (addr: int) (expected: int) (desired: int) : int = 0
/// RFLAGS (pushfq; pop)
[<CompilerIntrinsic("cpu_read_flags")>]
let cpuReadFlags () : int = 0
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
/// SVM VMRUN with guest GPR save/restore through saveArea (16 x 8 bytes:
/// [0]=RAX [8]=RCX [16]=RDX [24]=RBX [32]=RSP [40]=RBP [48]=RSI [56]=RDI
/// [64..120]=R8..R15). Guest RSI/RDI are loaded from it before VMRUN; all
/// GPRs except RAX/RSP are stored back after #VMEXIT (guest RAX/RSP live in
/// the VMCB). Prefer this over cpuVmrun, which reads the save-area pointer
/// from physical 0xE00 (page 0, unmapped under NULL-pointer protection).
[<CompilerIntrinsic("cpu_vmrun_regs")>]
let cpuVmrunRegs (vmcbAddr: int) (saveArea: int) : unit = ()
[<CompilerIntrinsic("cpu_vmload")>]
let cpuVmload (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmsave")>]
let cpuVmsave (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_clgi")>]
let cpuClgi () : unit = ()
[<CompilerIntrinsic("cpu_stgi")>]
let cpuStgi () : unit = ()

/// Byte span of a [<Struct>] layout record (max field offset + width, no tail
/// padding), a compile-time constant: overlaySizeOf<MyRegs> ()
[<CompilerIntrinsic("overlay_size_of")>]
let overlaySizeOf<'T> () : int = 0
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

// A full table traps (UD2) rather than silently dropping the cleaner (a
// dropped cleaner leaks whatever it would have released). Callers that may
// exceed the capacity check cleanerCount() < cleanerCap() and grow the table
// first with cleanerTableGrow.
let registerCleaner (obj: int) (callback: int) : unit =
    let tableBase = ctxRead64 ctxCleanerTableBase
    let count = ctxRead64 ctxCleanerTableCount
    let cap = ctxRead64 ctxCleanerTableCap
    if count >= cap then cpuUd2 ()
    ptrWrite64 (tableBase + count * 16) obj
    ptrWrite64 (tableBase + count * 16 + 8) callback
    ctxWrite64 ctxCleanerTableCount (count + 1)

/// Move the cleaner table to newBase (newCap 16-byte entries, caller-owned
/// memory outside the GC heap). Returns the old base for the caller to free,
/// or 0 (and changes nothing) if newCap is smaller than the current count.
let cleanerTableGrow (newBase: int) (newCap: int) : int =
    let oldBase = ctxRead64 ctxCleanerTableBase
    let count = ctxRead64 ctxCleanerTableCount
    if newCap < count then 0
    else
        let mutable i = 0
        while i < count * 16 do
            ptrWrite64 (newBase + i) (ptrRead64 (oldBase + i))
            i <- i + 8
        ctxWrite64 ctxCleanerTableBase newBase
        ctxWrite64 ctxCleanerTableCap newCap
        oldBase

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
/// slotCount = 0xFFFF is an escape (count does not fit 16 bits): arrays then
/// take their size from the length word at +8, strings from the byte length.
let objectSizeAt a =
    let kind = hdrKind a
    let slots0 = hdrSlotCount a
    let slots =
        if slots0 <> 0xFFFF then slots0
        elif kind = 3 then 1 + ptrRead64 (a + 8)
        elif kind = 4 then ptrRead64 (a + 8)
        else slots0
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
            // Any size is copied (objects over 64 KiB used to be left in
            // from-space, dangling after the flip). A size that cannot fit
            // to-space can only come from a non-object, so leave it alone.
            if size <= 0 then ptr
            elif size > toSize then ptr
            else
            let fp = ctxRead64 ctxGcFreePtr
            if fp + size > toBase + toSize then ptr
            else
                // Word copy (sizes are multiples of the pointer width on
                // both arches); rep movs past 64 bytes
                let w = gcSlotBytes ()
                if size > 64 then memCopyWords fp ptr (size / w)
                else
                    let mutable i = 0
                    while i < size do
                        ptrWrite64 (fp + i) (ptrRead64 (ptr + i))
                        i <- i + w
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

/// Find the pointer-slot list ([n][slot..], same shape as a stack-map
/// entry) of the function containing a return address, or 0. Binary search
/// over the sorted 24-byte records (codeOffset, codeSize, listOffset).
let gcFindFuncInfo (retAddr: int) : int =
    let codeBase = ctxRead64 ctxCodeBaseAddr
    if codeBase = 0 then 0
    else
    let offset = retAddr - codeBase
    let infoBase = ctxRead64 ctxFuncGcInfoBase
    let mutable lo = 0
    let mutable hi = ctxRead64 ctxFuncGcInfoCount - 1
    let mutable found = 0
    while lo <= hi do
        let mid = (lo + hi) / 2
        let rec0 = infoBase + mid * 24
        let codeOff = ptrRead64 rec0
        if offset < codeOff then hi <- mid - 1
        elif offset >= codeOff + ptrRead64 (rec0 + 8) then lo <- mid + 1
        else
            found <- infoBase + ptrRead64 (rec0 + 16)
            lo <- hi + 1
    found

/// Scan a single to-space object's slots, forwarding any from-space pointers.
let gcScanObject (scanPtr: int) (fromBase: int) (fromEnd: int) (toBase: int) (toSize: int) : int =
    let kind = hdrKind scanPtr
    let slotCount0 = hdrSlotCount scanPtr
    let slotCount =
        if slotCount0 = 0xFFFF then
            if kind = 3 then 1 + ptrRead64 (scanPtr + 8) else slotCount0
        else slotCount0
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

    let w = gcSlotBytes ()
    let mutable si = startSlot
    while si < startSlot + scanCount do
        // the bitmask value only covers slots 0..(bits per word - 1)
        // (64 on x64, 32 on x86); scan the rest conservatively
        let shouldScan =
            if bitmask = 0 then true
            elif si >= w * 8 then true
            else (bitmask >>> si) &&& 1 <> 0
        if shouldScan then
            let slotAddr = scanPtr + 8 + si * w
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

// ---------------------------------------------------------------------------
// ctx[72] (GcTrampoline) entry contract — what the allocation slow path
// guarantees to whatever ctx[72] points at, and what it expects back.
// (x64; x86 is the same with cdecl stack args instead of RDI/RSI.)
//
//  Entry:  RDI = safepoint id (index into the ctx[96] stack-map table);
//                + 0x40000000 for FSC_GC_TORTURE forced pre-collections
//          RSI = RBP of the allocating frame (start of the RBP-chain walk)
//          R14 = this context, R12 = allocation pointer, ctx[0] = R12 (synced)
//          RSP = 8 mod 16 (16-aligned at the CALL, SysV)
//          The allocating code has already pushed every register that can
//          hold a live value (R8-R11, RSI, RDI, RBX) and holds no heap
//          pointer in RAX/RCX/RDX.
//  May clobber: RAX, RCX, RDX, RSI, RDI, R8-R11, flags, and R12 (reloaded).
//  Must preserve: RBX, RBP, RSP, R13, R14, R15 (SysV callee-saved).
//  Exit:   ctx[0]/ctx[8] (AllocPtr/AllocEnd) describe the space to retry in.
//          The caller reloads R12 from ctx[0] and retries the bump; if it
//          still does not fit it calls ctx[72] again (no limit), so a hook
//          that cannot make room must trap, not return.
//  A shim that runs its own code and then chains to cheneyCollect must pass
//  RDI/RSI through unchanged and keep an RBP frame chain (push rbp; mov
//  rbp,rsp) so the walk can continue past it; the collector scans only
//  frames whose return address is in a function with FuncGcInfo, so heap
//  pointers held by the shim itself are NOT roots and go stale.
//  Caller frames: each fsc frame keeps the stack-map id of the call it is
//  making in the dword at [rbp-32] (0xFFFFFFFF before its first call, which
//  selects the whole-function slot list; those slots are zeroed in the
//  prologue). Hand-written frames that the walk passes through must keep
//  [rbp-32] = 0xFFFFFFFF or not appear in FuncGcInfo.
//  Allocation inside the hook: NOT allowed before the collection — the heap
//  is full by definition, so the first allocation re-enters ctx[72]; with
//  ctx[160] (GcActive) clear that is unbounded recursion (stack overflow,
//  #DF/triple fault on a guard-less stack), and while cheneyCollect is
//  running it returns 0 at once and the allocation retries forever. Note
//  that `let mutable` locals captured by a closure, closures, options,
//  tuples, strings and printf all allocate. After cheneyCollect returns it
//  is allowed if the code first reloads R12 from ctx[0] (reloadAllocPtr)
//  and the alloc pointer is written back to ctx[0] before returning (fsc
//  code does both around callClosure0/1, as gcRunCleaners does).
//  Cleaner callbacks run inside cheneyCollect after the flip with GcActive
//  clear: they may allocate, but a collection they trigger nests.
// ---------------------------------------------------------------------------
let cheneyCollect (stackMapId0: int) (rbpVal: int) : int =
    if ctxRead64 ctxGcActive <> 0 then 0
    else
    ctxWrite64 ctxGcActive 1
    // FSC_GC_TORTURE builds add 0x40000000 to the id for the forced
    // pre-allocation collections (not an allocation failure)
    let torture = if stackMapId0 >= 0x40000000 then 1 else 0
    let stackMapId = if torture = 1 then stackMapId0 - 0x40000000 else stackMapId0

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
            // indexed table: entry offset at [table + id*8]
            let mapAddr = stackMapTablePtr + ptrRead64 (stackMapTablePtr + stackMapId * 8)
            let _ = gcForwardSlots rbpVal mapAddr youngFromBase allocPtr youngToBase youngSize
            ()

    // Walk every caller frame via the RBP chain (ends at RBP = 0; a chain
    // that stops growing upward is treated as the end). Each frame costs one
    // binary search, so root scanning is O(depth * log functions).
    let mutable retAddr = ptrRead64 (rbpVal + 8)
    let mutable frameRbp = ptrRead64 rbpVal
    let mutable prevRbp = rbpVal
    // one-entry cache: recursive frames share a return address
    let mutable lastRet = 0
    let mutable lastList = 0
    while frameRbp <> 0 do
        if frameRbp <= prevRbp then
            frameRbp <- 0
        else
            if retAddr <> lastRet then
                lastList <- gcFindFuncInfo retAddr
                lastRet <- retAddr
            let listPtr = lastList
            if listPtr <> 0 then
                // Precise: the frame's current call-site map id ([rbp-32],
                // dword) names exactly the slots live across that call.
                // Out of range (0xFFFFFFFF = no call-site map) falls back to
                // the function's whole pointer-slot set (zeroed in the
                // prologue, so never-written slots hold 0).
                let siteId = ptrRead32 (frameRbp - 32)
                let mapAddr =
                    if siteId >= 0 && siteId < stackMapCountVal then
                        stackMapTablePtr + ptrRead64 (stackMapTablePtr + siteId * 8)
                    else listPtr
                let _ = gcForwardSlots frameRbp mapAddr youngFromBase allocPtr youngToBase youngSize
                ()
            prevRbp <- frameRbp
            retAddr <- ptrRead64 (frameRbp + 8)
            frameRbp <- ptrRead64 frameRbp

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
    // Out of memory: everything in from-space survived, so the allocation
    // that triggered this collection still cannot fit and the slow path would
    // retry (collect, retry, ...) forever. Trap instead of hanging.
    if torture = 0 then
        if finalFreePtr - youngToBase >= allocPtr - youngFromBase then
            cpuUd2 ()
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
/// [<NoAlloc>] check on the closure-converted program; exits on violations
let private noAllocGate (closed: Fsc.LIR.Expr) =
    try Fsc.NoAllocCheck.check Fsc.Lower.noAllocFuncs closed
    with Fsc.NoAllocCheck.NoAllocError msg ->
        eprintfn "Compilation failed: %s" msg
        exit 1

let private lowerThroughPipeline (gen: NameGen) (file: FSharp.Compiler.Symbols.FSharpImplementationFileContents) : L.LExpr =
    Fsc.Lower.setFileOrder [ file.FileName ]
    Fsc.Lower.setTopLevelDecls file.Declarations
    Fsc.Lower.setNoAllocDecls file.Declarations
    let m = lowerFile gen file
    let flat = flattenModule m
    let lir = Fsc.LowerData.lowerExpr flat
    let closed = Fsc.ClosureConvert.convert lir
    noAllocGate closed
    let stx = Fsc.LIRToSTX.convert closed
    let cps = Fsc.CpsEmit.emitFromSTX stx
    Fsc.Linearize.linearizeExpr cps

/// Per-invocation scratch directory under $TMPDIR: "fsc-<pid>-<random>",
/// created on first use and deleted when the process exits. Every temp file
/// the compiler writes (prelude, runtime source, .fsx copies) goes here, so
/// concurrent fsc runs sharing a TMPDIR never collide, and a TMPDIR equal to
/// the source folder can no longer overwrite the source.
let private fscTmpDirLazy =
    lazy (
        let dir =
            Path.Combine(Path.GetTempPath(),
                         sprintf "fsc-%d-%s" Environment.ProcessId (Guid.NewGuid().ToString("N").Substring(0, 12)))
        Directory.CreateDirectory(dir) |> ignore
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            try Directory.Delete(dir, true) with _ -> ())
        dir)
let private fscTmpDir () = fscTmpDirLazy.Force()

/// Compile the runtime source and extract function definitions with $rt_ prefix
let private compileRuntime (checker: FSharpChecker) (gen: NameGen) : Fsc.Compiler.FuncInfo list =
    // Write runtime source to a temp file for FCS
    let tmpPath = Path.Combine(fscTmpDir(), "fsc_runtime.fsx")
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

let private userPrelude64 = """
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
type BitsAttribute(n: int) =
    inherit System.Attribute()
/// fsc rejects any heap allocation in this function or anything it calls
type NoAllocAttribute() =
    inherit System.Attribute()
let registerCleaner (_obj: 'a) (_callback: unit -> unit) : unit = ()
let cleanerCount () : int = 0
let cleanerCap () : int = 0
/// Move the cleaner table to a bigger caller-owned buffer (16 bytes/entry);
/// returns the old buffer (to free), or 0 if newCap < cleanerCount().
let cleanerTableGrow (_newBase: int) (_newCap: int) : int = 0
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
[<CompilerIntrinsic("cpu_sfence")>]
let cpuSfence () : unit = ()
[<CompilerIntrinsic("cpu_wbinvd")>]
let cpuWbinvd () : unit = ()
[<CompilerIntrinsic("cpu_clflush")>]
let cpuClflush (addr: int) : unit = ()
[<CompilerIntrinsic("cpu_clflushopt")>]
let cpuClflushopt (addr: int) : unit = ()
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
/// Copy nWords pointer-width words from src to dst (rep movsq / movsd).
[<CompilerIntrinsic("mem_copy_words")>]
let memCopyWords (dst: int) (src: int) (nWords: int) : unit = ()
// Raw-pointer calls. Contract (x64): closurePtr points at a closure-shaped
// block whose word at +8 is the code address. On entry RDI = closurePtr and,
// for the 1-arg forms, RSI = arg; R14 = context. All allocatable registers
// are treated as clobbered (spilled around the call); the alloc pointer is
// synced to the context before and reloaded after.
//   callClosure0 ptr     : result is ALWAYS 0 (unit). RAX is deliberately
//                          zeroed after the call, so the callee's RAX is lost.
//   callRaw0 ptr         : same call, result = the callee's RAX.
//   callClosure1 ptr arg : result = the callee's RAX (guaranteed).
//   callRaw1 ptr arg     : alias of callClosure1, for symmetry with callRaw0.
// (x86 Win32: cdecl, closure then arg pushed on the stack, result in EAX.)
[<CompilerIntrinsic("call_closure0")>]
let callClosure0 (closurePtr: int) : int = 0
[<CompilerIntrinsic("call_raw0")>]
let callRaw0 (closurePtr: int) : int = 0
[<CompilerIntrinsic("call_closure1")>]
let callClosure1 (closurePtr: int) (arg: int) : int = 0
[<CompilerIntrinsic("call_closure1")>]
let callRaw1 (closurePtr: int) (arg: int) : int = 0
/// UD2 (invalid-opcode trap). The GC uses this on heap exhaustion.
[<CompilerIntrinsic("cpu_ud2")>]
let cpuUd2 () : unit = ()
[<CompilerIntrinsic("cpu_read_cs")>]
let cpuReadCS () : int = 0
[<CompilerIntrinsic("cpu_xchg64")>]
let cpuXchg64 (addr: int) (value: int) : int = 0
/// lock cmpxchg [addr], desired if [addr] = expected; returns the old value
[<CompilerIntrinsic("cpu_cmpxchg64")>]
let cpuCmpxchg64 (addr: int) (expected: int) (desired: int) : int = 0
/// RFLAGS (pushfq; pop)
[<CompilerIntrinsic("cpu_read_flags")>]
let cpuReadFlags () : int = 0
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
[<CompilerIntrinsic("cpu_read_msr")>]
let cpuRdmsr (msr: int) : int = 0
[<CompilerIntrinsic("cpu_write_msr")>]
let cpuWrmsr (msr: int) (v: int) : unit = ()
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
/// SVM VMRUN with guest GPR save/restore through saveArea (16 x 8 bytes:
/// [0]=RAX [8]=RCX [16]=RDX [24]=RBX [32]=RSP [40]=RBP [48]=RSI [56]=RDI
/// [64..120]=R8..R15). Guest RSI/RDI are loaded from it before VMRUN; all
/// GPRs except RAX/RSP are stored back after #VMEXIT (guest RAX/RSP live in
/// the VMCB). Prefer this over cpuVmrun, which reads the save-area pointer
/// from physical 0xE00 (page 0, unmapped under NULL-pointer protection).
[<CompilerIntrinsic("cpu_vmrun_regs")>]
let cpuVmrunRegs (vmcbAddr: int) (saveArea: int) : unit = ()
[<CompilerIntrinsic("cpu_vmload")>]
let cpuVmload (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_vmsave")>]
let cpuVmsave (vmcbAddr: int) : unit = ()
[<CompilerIntrinsic("cpu_clgi")>]
let cpuClgi () : unit = ()
[<CompilerIntrinsic("cpu_stgi")>]
let cpuStgi () : unit = ()
/// Byte span of a [<Struct>] layout record (max field offset + width, no tail
/// padding), a compile-time constant: overlaySizeOf<MyRegs> ()
[<CompilerIntrinsic("overlay_size_of")>]
let overlaySizeOf<'T> () : int = 0
[<CompilerIntrinsic("struct_at")>]
let structAt<'T> (addr: int) : 'T = Unchecked.defaultof<'T>
/// Type id carried in the header of every object of record type 'T
[<CompilerIntrinsic("type_id_of")>]
let typeIdOf<'T> () : int = 0

// Crypto intrinsics (Crypto*.fs). Pointer + length API over caller memory
// (bufs / stack); `feat` = cryptoCpuFeatures () mask (1 AES-NI, 2 PCLMULQDQ,
// 4 SHA-NI, 8 RDRAND, 16 RDSEED), or less to force the software paths.
// Hash algs: 1 SHA-1, 2 SHA-224, 3 SHA-256, 4 SHA-384, 5 SHA-512.
// Context sizes: hash 224, hmac 448, aes 1472 bytes. x86-64 only.
[<CompilerIntrinsic("crypto_cpu_features")>]
let cryptoCpuFeatures () : int = 0
[<CompilerIntrinsic("crypto_ct_eq")>]
let cryptoCtEq (a: int) (b: int) (len: int) : int = 0
[<CompilerIntrinsic("crypto_rand_fill")>]
let cryptoRandFill (out: int) (len: int) (useSeed: int) : int = 0
[<CompilerIntrinsic("crypto_hash")>]
let cryptoHash (alg: int) (out: int) (data: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hash_init")>]
let cryptoHashInit (ctx: int) (alg: int) : int = 0
[<CompilerIntrinsic("crypto_hash_update")>]
let cryptoHashUpdate (ctx: int) (data: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hash_final")>]
let cryptoHashFinal (ctx: int) (out: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac")>]
let cryptoHmac (alg: int) (out: int) (key: int) (keyLen: int) (msg: int) (msgLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_init")>]
let cryptoHmacInit (ctx: int) (alg: int) (key: int) (keyLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_update")>]
let cryptoHmacUpdate (ctx: int) (data: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hmac_final")>]
let cryptoHmacFinal (ctx: int) (out: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hkdf_extract")>]
let cryptoHkdfExtract (alg: int) (prk: int) (salt: int) (saltLen: int) (ikm: int) (ikmLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_hkdf_expand")>]
let cryptoHkdfExpand (alg: int) (okm: int) (okmLen: int) (prk: int) (prkLen: int) (info: int) (infoLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_pbkdf2")>]
let cryptoPbkdf2 (alg: int) (out: int) (outLen: int) (pass: int) (passLen: int) (salt: int) (saltLen: int) (iters: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_wlan_prf")>]
let cryptoWlanPrf (out: int) (outLen: int) (key: int) (keyLen: int) (label: int) (labelLen: int) (data: int) (dataLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_wlan_kdf")>]
let cryptoWlanKdf (alg: int) (out: int) (outBits: int) (key: int) (keyLen: int) (label: int) (labelLen: int) (context: int) (contextLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_init")>]
let cryptoAesInit (ctx: int) (key: int) (keyLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ecb_encrypt")>]
let cryptoAesEcbEncrypt (ctx: int) (inp: int) (out: int) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ecb_decrypt")>]
let cryptoAesEcbDecrypt (ctx: int) (inp: int) (out: int) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ctr")>]
let cryptoAesCtr (ctx: int) (ctr: int) (inp: int) (out: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cbc_encrypt")>]
let cryptoAesCbcEncrypt (ctx: int) (iv: int) (inp: int) (out: int) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cbc_decrypt")>]
let cryptoAesCbcDecrypt (ctx: int) (iv: int) (inp: int) (out: int) (nblocks: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_gcm_encrypt")>]
let cryptoAesGcmEncrypt (ctx: int) (iv: int) (ivLen: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_gcm_decrypt")>]
let cryptoAesGcmDecrypt (ctx: int) (iv: int) (ivLen: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ccm_encrypt")>]
let cryptoAesCcmEncrypt (ctx: int) (nonce: int) (nonceLen: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_ccm_decrypt")>]
let cryptoAesCcmDecrypt (ctx: int) (nonce: int) (nonceLen: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) (tagLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_xts_encrypt")>]
let cryptoAesXtsEncrypt (ctx1: int) (ctx2: int) (tweak: int) (inp: int) (out: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_xts_decrypt")>]
let cryptoAesXtsDecrypt (ctx1: int) (ctx2: int) (tweak: int) (inp: int) (out: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_cmac")>]
let cryptoAesCmac (ctx: int) (out: int) (msg: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_keywrap")>]
let cryptoAesKeyWrap (ctx: int) (out: int) (inp: int) (inLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_aes_keyunwrap")>]
let cryptoAesKeyUnwrap (ctx: int) (out: int) (inp: int) (inLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_chacha20")>]
let cryptoChacha20 (key: int) (nonce: int) (counter: int) (inp: int) (out: int) (len: int) : int = 0
[<CompilerIntrinsic("crypto_poly1305")>]
let cryptoPoly1305 (tag: int) (key: int) (msg: int) (len: int) : int = 0
[<CompilerIntrinsic("crypto_chacha20_poly1305_encrypt")>]
let cryptoChacha20Poly1305Encrypt (key: int) (nonce: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) : int = 0
[<CompilerIntrinsic("crypto_chacha20_poly1305_decrypt")>]
let cryptoChacha20Poly1305Decrypt (key: int) (nonce: int) (aad: int) (aadLen: int) (inp: int) (out: int) (len: int) (tag: int) : int = 0
// Public key (CryptoEc.fs): P-256 points are 64 bytes x||y big-endian, scalars
// 32 bytes big-endian; X25519/Ed25519 use the RFC 7748/8032 encodings. Return 1/0.
[<CompilerIntrinsic("crypto_x25519")>]
let cryptoX25519 (out: int) (scalar: int) (u: int) : int = 0
[<CompilerIntrinsic("crypto_x25519_base")>]
let cryptoX25519Base (out: int) (scalar: int) : int = 0
[<CompilerIntrinsic("crypto_p256_mul")>]
let cryptoP256Mul (out: int) (scalar: int) (point: int) : int = 0
[<CompilerIntrinsic("crypto_p256_base_mul")>]
let cryptoP256BaseMul (out: int) (scalar: int) : int = 0
[<CompilerIntrinsic("crypto_p256_add")>]
let cryptoP256Add (out: int) (p: int) (q: int) : int = 0
[<CompilerIntrinsic("crypto_p256_neg")>]
let cryptoP256Neg (out: int) (p: int) : int = 0
[<CompilerIntrinsic("crypto_p256_y_from_x")>]
let cryptoP256YFromX (out: int) (x: int) (parity: int) : int = 0
[<CompilerIntrinsic("crypto_p256_sswu")>]
let cryptoP256Sswu (out: int) (u: int) : int = 0
[<CompilerIntrinsic("crypto_p256_reduce")>]
let cryptoP256Reduce (out: int) (inp: int) (inLen: int) (which: int) : int = 0
[<CompilerIntrinsic("crypto_p256_scalar_add")>]
let cryptoP256ScalarAdd (out: int) (a: int) (b: int) : int = 0
[<CompilerIntrinsic("crypto_p256_scalar_check")>]
let cryptoP256ScalarCheck (s: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pwe_hnp")>]
let cryptoSaePweHnp (out: int) (pw: int) (pwLen: int) (addr1: int) (addr2: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pt")>]
let cryptoSaePt (out: int) (ssid: int) (ssidLen: int) (pw: int) (pwLen: int) (pwid: int) (pwidLen: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_sae_pwe_h2e")>]
let cryptoSaePweH2e (out: int) (pt: int) (addr1: int) (addr2: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_pubkey")>]
let cryptoEd25519Pubkey (pub: int) (sk: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_sign")>]
let cryptoEd25519Sign (sigOut: int) (sk: int) (msg: int) (len: int) (feat: int) : int = 0
[<CompilerIntrinsic("crypto_ed25519_verify")>]
let cryptoEd25519Verify (sigIn: int) (pub: int) (msg: int) (len: int) (feat: int) : int = 0
"""

/// fsc --int32 (FSC_INT32=1): standard F# int32 semantics. Uses the int32
/// prelude (Int32Prelude.fs, the same signatures as os/rbt_prelude.fs) and
/// defines ADDR64 for the checked sources.
let private int32Mode () = Environment.GetEnvironmentVariable "FSC_INT32" = "1"
let private userPreludeText () = if int32Mode () then Fsc.Int32Prelude.text else userPrelude64
let private withInt32Opts (o: FSharp.Compiler.CodeAnalysis.FSharpProjectOptions) =
    if int32Mode () then { o with OtherOptions = Array.append o.OtherOptions [| "--define:ADDR64" |] }
    else o


// ============================================================================
// Multi-file project support
// ============================================================================

/// Check multiple .fs files as a project using FCS.
/// Writes (userPreludeText ()) as a temp _prelude.fs, gets base options from a dummy script,
/// then overrides SourceFiles with the prelude + real .fs files.
/// FSC_INT32_REPORT=<path> (or --int32-report <path>): write the int32
/// porting worklist for the checked files; compilation is unchanged.
let private int32Report (results: FSharp.Compiler.CodeAnalysis.FSharpCheckProjectResults) =
    match Environment.GetEnvironmentVariable "FSC_INT32_REPORT" with
    | null | "" -> ()
    | path -> Fsc.Int32Report.run results.AssemblyContents.ImplementationFiles path |> ignore

let private checkProject (checker: FSharpChecker) (sourceFiles: string list) =
    // Write (userPreludeText ()) to a temp file as first source
    let preludePath = Path.Combine(fscTmpDir(), "_prelude.fs")
    File.WriteAllText(preludePath, "[<AutoOpen>]\nmodule Prelude\n" + (userPreludeText ()))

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

    let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously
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
    Fsc.Lower.setFileOrder (results.AssemblyContents.ImplementationFiles |> List.map (fun f -> f.FileName))
    Fsc.Lower.setTopLevelDecls
        (results.AssemblyContents.ImplementationFiles |> List.collect (fun f -> f.Declarations))
    Fsc.Lower.setNoAllocDecls
        (results.AssemblyContents.ImplementationFiles |> List.collect (fun f -> f.Declarations))
    let merged : Fsc.IR.Module =
        { Name = "Merged"
          Decls = allDecls |> List.collect (lowerDeclaration gen) }
    let flat = flattenModule merged
    let lir = Fsc.LowerData.lowerExpr flat
    let closed = Fsc.ClosureConvert.convert lir
    noAllocGate closed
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
            let source = (userPreludeText ()) + readSource filePath
            let tmpUserPath = Path.Combine(fscTmpDir(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            Fsc.NoAllocCheck.setSourceMap tmpUserPath filePath ((userPreludeText ()) |> Seq.filter ((=) '\n') |> Seq.length)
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
            let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously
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
    int32Report results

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
            let source = (userPreludeText ()) + readSource filePath
            let tmpUserPath = Path.Combine(fscTmpDir(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            Fsc.NoAllocCheck.setSourceMap tmpUserPath filePath ((userPreludeText ()) |> Seq.filter ((=) '\n') |> Seq.length)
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
            let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously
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
    int32Report results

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

/// GC tables in the flat 8-byte-int format the JIT path uses (Runner.fs):
/// (typeDescs, stackMaps, funcGcInfo, cheneyCollect code offset or -1).
let private serializeGcTables (compiled: Fsc.Compiler.CompiledModule) =
    let i64 (acc: System.Collections.Generic.List<byte>) (v: int) =
        acc.AddRange(System.BitConverter.GetBytes(int64 v))
    let typeDescBytes =
        let acc = System.Collections.Generic.List<byte>()
        for i in 0 .. compiled.TypeDescs.Count - 1 do
            acc.AddRange(System.BitConverter.GetBytes(compiled.TypeDescs.GetBitmask(i)))
        acc.ToArray()
    let stackMapBytes = Fsc.RtGc.serializeStackMaps compiled.StackMaps
    let funcGcInfoBytes = Fsc.RtGc.serializeFuncGcInfo compiled.FuncGcInfo
    let cheneyOff =
        compiled.FuncTable
        |> List.tryPick (fun (n, o) -> if n = "$rt_cheneyCollect" then Some o else None)
        |> Option.defaultValue -1
    (typeDescBytes, stackMapBytes, funcGcInfoBytes, cheneyOff)

/// Symbol table for panic backtraces (in-image copy; boot-info +0x40).
/// All fields little-endian:
///   +0  u64 magic 0x314D5953435346 ("FSCSYM1\0")
///   +8  u64 N (entries)
///   +16 N x 24-byte entries, sorted by code offset:
///         u32 codeOffset  u32 codeSize  u32 nameOffset (from table start)
///         u32 nameLength  u32 funcIndex (ctx[112] function-table slot;
///         0xFFFFFFFF for the top-level body "$main" at offset 0)  u32 0
///   then the names (UTF-8, not NUL-terminated).
/// codeOffset is relative to the code base (boot-info +0x48 / ctx[192]).
/// Also returns the matching sidecar .map text.
let private buildSymTab (funcTable: (string * int) list) (codeLen: int) : byte[] * string =
    let entries = funcTable |> List.mapi (fun i (n, o) -> (o, i, n))
    // The top-level body (kernel main) sits at offset 0 and has no table
    // slot: index 0xFFFFFFFF (-1 in the .map).
    let entries =
        if entries |> List.exists (fun (o, _, _) -> o = 0) then entries
        else (0, -1, "$main") :: entries
    let sorted = entries |> List.sortBy (fun (o, i, _) -> (o, i)) |> Array.ofList
    let n = sorted.Length
    let names = sorted |> Array.map (fun (_, _, nm) -> System.Text.Encoding.UTF8.GetBytes(nm: string))
    let hdr = 16 + n * 24
    let total = hdr + (names |> Array.sumBy (fun b -> b.Length))
    let buf = Array.zeroCreate<byte> ((total + 7) / 8 * 8)
    let put32 (off: int) (v: int) = System.Array.Copy(System.BitConverter.GetBytes(uint32 v), 0, buf, off, 4)
    System.Array.Copy(System.BitConverter.GetBytes(0x314D5953435346UL), 0, buf, 0, 8)
    System.Array.Copy(System.BitConverter.GetBytes(uint64 n), 0, buf, 8, 8)
    let sb = System.Text.StringBuilder()
    sb.AppendLine("# fsc symbol map: offsets relative to the code base (boot-info +0x48, ctx[192])") |> ignore
    sb.AppendLine("# offset   size     index  name") |> ignore
    let mutable namePos = hdr
    for k in 0 .. n - 1 do
        let (o, i, nm) = sorted.[k]
        // size: up to the next distinct offset (last function: end of code)
        let next = seq { k + 1 .. n - 1 } |> Seq.map (fun j -> let (o2, _, _) = sorted.[j] in o2) |> Seq.tryFind (fun o2 -> o2 > o)
        let size = (defaultArg next codeLen) - o
        let e = 16 + k * 24
        put32 e o; put32 (e + 4) size; put32 (e + 8) namePos; put32 (e + 12) names.[k].Length; put32 (e + 16) i
        System.Array.Copy(names.[k], 0, buf, namePos, names.[k].Length)
        namePos <- namePos + names.[k].Length
        sb.AppendFormat("{0:x8} {1:x8} {2,5}  {3}\n", o, size, i, nm) |> ignore
    (buf, sb.ToString())

/// Append the GC tables and symbol table to a UEFI code blob (code at
/// offset 0, then strings), build the stub and the PE, write the image and
/// the sidecar <outPath>.map.
let private writeUefiImage (outPath: string) (compiled: Fsc.Compiler.CompiledModule) (body: byte[]) =
    let (td, sm, fg, cheney) = serializeGcTables compiled
    let (symTab, mapText) = buildSymTab compiled.FuncTable compiled.Code.Length
    let parts = ResizeArray<byte[]>([ body ])
    let mutable pos = body.Length
    let place (b: byte[]) =
        let pad = (8 - pos % 8) % 8
        if pad > 0 then parts.Add(Array.zeroCreate pad); pos <- pos + pad
        let at = pos
        parts.Add b; pos <- pos + b.Length
        at
    // FSC_UEFI_GC=0 leaves ctx[72] = 0 (no collector) as before.
    let gcOn = cheney >= 0 && Environment.GetEnvironmentVariable("FSC_UEFI_GC") <> "0"
    let tdOff = if gcOn then place td else 0
    let smOff = if gcOn then place sm else 0
    let fgOff = if gcOn then place fg else 0
    let symOff = place symTab
    let tables : Fsc.BootImage.UefiImageTables =
        { TypeDescOff = tdOff; TypeDescCount = (if gcOn then compiled.TypeDescs.Count else 0)
          StackMapOff = smOff; StackMapCount = (if gcOn then compiled.StackMaps.Length else 0)
          FuncGcInfoOff = fgOff; FuncGcInfoCount = (if gcOn then compiled.FuncGcInfo.Length else 0)
          CheneyOffset = (if gcOn then cheney else -1)
          SymTabOff = symOff }
    let blob = Array.concat parts
    let stub = Fsc.BootImage.generateUefiStubEx compiled.FuncTable (Some tables)
    let pe = Fsc.BootImage.buildPE (Array.append stub blob)
    File.WriteAllBytes(outPath, pe)
    File.WriteAllText(outPath + ".map", mapText)
    eprintfn "GC: %s (cheney@%d, %d typedescs, %d stackmaps, %d funcgcinfo); symtab @code+0x%x (%d funcs), map %s.map"
             (if gcOn then "wired" else "off") cheney compiled.TypeDescs.Count compiled.StackMaps.Length
             compiled.FuncGcInfo.Length symOff compiled.FuncTable.Length outPath
    eprintfn "Wrote %d byte UEFI PE to %s (stub=%d, code=%d, funcs=%d)" pe.Length outPath stub.Length blob.Length compiled.FuncTable.Length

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
            let source = (userPreludeText ()) + readSource filePath
            let tmpUserPath = Path.Combine(fscTmpDir(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            Fsc.NoAllocCheck.setSourceMap tmpUserPath filePath ((userPreludeText ()) |> Seq.filter ((=) '\n') |> Seq.length)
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
            let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously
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
    int32Report results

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
                        // MOV r64,imm64 names r8-r15 with REX.B (register in
                        // the opcode byte); LEA names its destination in
                        // ModRM.reg, which REX.R extends. Copying REX.B over
                        // turned `mov r11, str` into `lea rbx, str`.
                        let rexB = int (b0 &&& 0x01uy)
                        let low3 = int (code.[i+1]) - 0xB8
                        // LEA reg, [rip+rel32]: REX.W(+R) [0x8D] [modrm]
                        code.[i]   <- byte (0x48 ||| (rexB <<< 2))  // REX.W + REX.R for r8-r15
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
            writeUefiImage outPath compiled relocatedCode
        else
            writeUefiImage outPath compiled code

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
            let source = (userPreludeText ()) + readSource filePath
            let tmpUserPath = Path.Combine(fscTmpDir(), Path.GetFileName(filePath))
            File.WriteAllText(tmpUserPath, source)
            Fsc.NoAllocCheck.setSourceMap tmpUserPath filePath ((userPreludeText ()) |> Seq.filter ((=) '\n') |> Seq.length)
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
            let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously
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
    int32Report results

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
        let stackMapBytes = Fsc.RtGc.serializeStackMaps compiled.StackMaps
        let funcGcInfoBytes = Fsc.RtGc.serializeFuncGcInfo compiled.FuncGcInfo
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
        let userPrelude = userPreludeText ()
        let source = (userPreludeText ()) + readSource filePath

        // Write modified source to temp file so FCS can read it
        let tmpUserPath = Path.Combine(fscTmpDir(), Path.GetFileName(filePath))
        File.WriteAllText(tmpUserPath, source)
        Fsc.NoAllocCheck.setSourceMap tmpUserPath filePath ((userPreludeText ()) |> Seq.filter ((=) '\n') |> Seq.length)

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
        let results = checker.ParseAndCheckProject(withInt32Opts projOptions) |> Async.RunSynchronously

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
                Fsc.Lower.setFileOrder [ file.FileName ]
                Fsc.Lower.setTopLevelDecls file.Declarations
                Fsc.Lower.setNoAllocDecls file.Declarations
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
                noAllocGate closed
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

/// The front/middle passes recurse over the program's nesting depth, and a
/// whole-OS build nests thousands of top-level declarations. Run the pipeline
/// on a thread with a large stack so a stock `ulimit -s` (8 MiB) is enough.
/// Set FSC_NO_BIG_STACK=1 to run on the main thread (for testing the passes'
/// own stack usage).
let private compilerStackBytes = 512 * 1024 * 1024

[<EntryPoint>]
let main (argv: string[]) =
    // --int32 (anywhere on the command line) = FSC_INT32=1
    let argv =
        if Array.contains "--int32" argv then
            Environment.SetEnvironmentVariable("FSC_INT32", "1")
            argv |> Array.filter ((<>) "--int32")
        else argv
    // --int32-report <out.tsv> (anywhere on the command line) = FSC_INT32_REPORT
    let argv =
        match Array.tryFindIndex ((=) "--int32-report") argv with
        | Some i when i + 1 < argv.Length ->
            Environment.SetEnvironmentVariable("FSC_INT32_REPORT", Path.GetFullPath argv.[i + 1])
            Array.append argv.[.. i - 1] argv.[i + 2 ..]
        | _ -> argv
    let argv =
        match Array.tryFindIndex ((=) "--int32-report-files") argv with
        | Some i when i + 1 < argv.Length ->
            Environment.SetEnvironmentVariable("FSC_INT32_REPORT_FILES", argv.[i + 1])
            Array.append argv.[.. i - 1] argv.[i + 2 ..]
        | _ -> argv
    if Environment.GetEnvironmentVariable("FSC_NO_BIG_STACK") = "1" then
        mainImpl argv
    else
        let rc = ref 1
        // An exception escaping the worker thread is unhandled and terminates
        // the process with the usual stack trace, same as on the main thread.
        let worker = System.Threading.Thread((fun () -> rc.Value <- mainImpl argv), compilerStackBytes)
        worker.Start()
        worker.Join()
        rc.Value
