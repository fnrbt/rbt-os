/// Boot image builder: PE/COFF + FAT32 disk image, all in F#
/// Produces a UEFI-bootable disk image from raw x86-64 code bytes
module Fsc.BootImage

open System
open System.IO
open Fsc.Asm.Encoding
open Fsc.Asm.X64Codec
module Ctx = Fsc.RtContext

// ============================================================================
// Binary writing helpers
// ============================================================================

let private writeU16 (buf: byte[]) (offset: int) (v: uint16) =
    buf.[offset]   <- byte (v &&& 0xFFus)
    buf.[offset+1] <- byte (v >>> 8)

let private writeU32 (buf: byte[]) (offset: int) (v: uint32) =
    buf.[offset]   <- byte (v &&& 0xFFu)
    buf.[offset+1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[offset+2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[offset+3] <- byte (v >>> 24)

let private writeU64 (buf: byte[]) (offset: int) (v: uint64) =
    writeU32 buf offset (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32 buf (offset+4) (uint32 (v >>> 32))

let private writeStr (buf: byte[]) (offset: int) (s: string) (maxLen: int) =
    let bytes = Text.Encoding.ASCII.GetBytes(s)
    let len = min bytes.Length maxLen
    Array.Copy(bytes, 0, buf, offset, len)

let private alignTo boundary value =
    ((value + boundary - 1) / boundary) * boundary

// ============================================================================
// UEFI entry stub: bridges MS ABI (UEFI) → System V ABI (fsc code)
// ============================================================================

/// Generate a stub that receives UEFI entry (RCX=ImageHandle, RDX=SystemTable)
/// and calls fsc code with RDI = context pointer (stack-allocated, zeroed).
/// Sets up the function table so indirect calls through [R14+FuncTableBase] work.
/// funcTable: list of (name, offset) pairs from compiled module.
/// Tables appended after the code (and string blob) in a UEFI image. All
/// offsets are relative to the code base (= the stub's end = func offset 0).
type UefiImageTables = {
    TypeDescOff: int; TypeDescCount: int
    StackMapOff: int; StackMapCount: int
    FuncGcInfoOff: int; FuncGcInfoCount: int
    /// code offset of $rt_cheneyCollect; -1 = no collector (ctx[72] stays 0)
    CheneyOffset: int
    /// symbol table offset; -1 = none
    SymTabOff: int
}

let rec generateUefiStub (funcTable: (string * int) list) : byte[] =
    generateUefiStubEx funcTable None

/// UEFI entry stub. With tables: wires the process GC (ctx[72] = collector,
/// ctx[80/88] type descs, ctx[96/104] stack maps, ctx[176/184] func GC info)
/// and publishes the symbol table in the boot-info page. ctx[192] is always
/// the code base, and kernel main is entered with RBP = 0 (end of the frame
/// chain for the GC's and the panic handler's stack walks).
and generateUefiStubEx (funcTable: (string * int) list) (tables: UefiImageTables option) : byte[] =
    let numFuncs = funcTable.Length
    let funcTableBytes = numFuncs * 8
    let funcTableAligned = alignTo 16 funcTableBytes
    let contextSize = Fsc.RtContext.CtxOff.ContextSize
    let stackCtxOffset = 0x20  // context starts at rsp+0x20 (after shadow space)
    let stackFuncTableOffset = stackCtxOffset + contextSize
    // FSC_PERPROC_GLOBALS: PID 0's globals block after the func table
    let globalsBytes =
        if Fsc.Globals.lastNTotal > 0 then alignTo 16 (Fsc.Globals.HeaderBytes + 8 * Fsc.Globals.lastNTotal)
        else 0
    let stackGlobalsOffset = stackFuncTableOffset + funcTableAligned
    let totalStack = alignTo 16 (0x20 + contextSize + funcTableAligned + globalsBytes)

    use ms = new MemoryStream()
    let w (bs: byte[]) = ms.Write(bs, 0, bs.Length)

    // Save MS ABI callee-saved registers
    w (X64.push Reg.RDI)
    w (X64.push Reg.RSI)
    w (X64.push Reg.RBX)
    w (X64.push Reg.R12)
    w (X64.push Reg.R13)
    w (X64.push Reg.R15)

    w (X64.subImm32 Reg.RSP (int32 totalStack))

    // Zero context + funcTable via rep stosq
    w (leaRegMemDisp32 Reg.RDI Reg.RSP 0x20)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    let qwordsToZero = (contextSize + funcTableAligned + globalsBytes) / 8
    w (X64.movImm32 Reg.RCX (uint32 qwordsToZero))
    w (repStosq ())
    if globalsBytes > 0 then
        // block header (reference slots, slots) and ctx[1024] = block
        w (leaRegMemDisp32 Reg.RSI Reg.RSP stackGlobalsOffset)
        w (X64.movImm32 Reg.RAX (uint32 Fsc.Globals.lastNRef))
        w (movMemReg Reg.RSI Reg.RAX)
        w (X64.movImm32 Reg.RAX (uint32 Fsc.Globals.lastNTotal))
        w (movMemDisp32Reg Reg.RSI 8 Reg.RAX)
        w (movMemDisp32Reg Reg.RSP (int32 (stackCtxOffset + Fsc.Globals.GlobalsCtxOff)) Reg.RSI)

    // --- Function table setup ---
    // lea rbx, [rip + 0] — patched later to point to fsc code start
    let leaCodeBasePos = int ms.Position
    w (leaRipRel32 Reg.RBX 0)

    if numFuncs > 0 then
        w (leaRegMemDisp32 Reg.RSI Reg.RSP stackFuncTableOffset)

        funcTable |> List.iteri (fun i (_, offset) ->
            if offset = 0 then
                if i = 0 then w (movMemReg Reg.RSI Reg.RBX)
                else w (movMemDisp32Reg Reg.RSI (int32 (i * 8)) Reg.RBX)
            else
                w (leaRegMemDisp32 Reg.RAX Reg.RBX offset)
                if i = 0 then w (movMemReg Reg.RSI Reg.RAX)
                else w (movMemDisp32Reg Reg.RSI (int32 (i * 8)) Reg.RAX)
        )

        // Write func table pointer into context[FuncTableBase] (offset 112)
        let ctxFuncTableOff = stackCtxOffset + 112
        w (movMemDisp32Reg Reg.RSP (int32 ctxFuncTableOff) Reg.RSI)

        // Write func count into context[FuncTableCount] (offset 120)
        let ctxFuncCountOff = stackCtxOffset + 120
        w (X64.movImm32 Reg.RAX (uint32 numFuncs))
        w (movMemDisp32Reg Reg.RSP (int32 ctxFuncCountOff) Reg.RAX)

    // Save SystemTable into R13
    w (X64.movRegReg Reg.R13 Reg.RDX)
    // Save ImageHandle for ExitBootServices.
    w (X64.movRegReg Reg.R12 Reg.RCX)

    // Context pointer in R15 for boot handoff setup.
    w (leaRegMemDisp32 Reg.R15 Reg.RSP stackCtxOffset)

    // RBX = code base here. ctx[192] = code base; GC tables + collector.
    w (movMemDisp32Reg Reg.R15 192 Reg.RBX)
    match tables with
    | Some t when t.CheneyOffset >= 0 ->
        let ctxPtr (ctxOff: int) (codeOff: int) =
            w (leaRegMemDisp32 Reg.RAX Reg.RBX codeOff)
            w (movMemDisp32Reg Reg.R15 ctxOff Reg.RAX)
        let ctxImm (ctxOff: int) (v: int) =
            w (X64.movImm32 Reg.RAX (uint32 v))
            w (movMemDisp32Reg Reg.R15 ctxOff Reg.RAX)
        if t.TypeDescCount > 0 then ctxPtr 80 t.TypeDescOff
        ctxImm 88 t.TypeDescCount
        ctxPtr 96 t.StackMapOff
        ctxImm 104 t.StackMapCount
        ctxPtr 176 t.FuncGcInfoOff
        ctxImm 184 t.FuncGcInfoCount
        ctxPtr 72 t.CheneyOffset
    | _ -> ()

    // Helper: write RAX to context[offset].
    let writeCtxRax (offset: int) =
        if offset < 128 then
            w (movMemDisp8Reg Reg.R15 (int8 offset) Reg.RAX)
        else
            w (movMemDisp32Reg Reg.R15 (int32 offset) Reg.RAX)

    // Helper: write a 64-bit immediate to context[offset].
    let writeCtx64 (offset: int) (value: int64) =
        w (X64.movImm64 Reg.RAX (uint64 value))
        writeCtxRax offset

    // --- Boot-info page (AllocatePages, EfiLoaderData), pointer in ctx[64] ---
    // Layout (all little-endian), version 1:
    //   +0x00 u64 GOP FrameBufferBase      +0x08 u64 GOP FrameBufferSize
    //   +0x10 u32 HorizontalResolution     +0x14 u32 VerticalResolution
    //   +0x18 u32 PixelsPerScanLine        +0x1C u32 PixelFormat
    //   +0x20 u32 0x474F5021 "GOP!" if the GOP fields are valid, else 0
    //   +0x28 u64 EFI_SYSTEM_TABLE*  (ConfigurationTable stays valid after
    //             ExitBootServices: use it to find ACPI/SMBIOS)
    //   +0x30 u64 EFI ImageHandle
    //   +0x38 u64 version (= 2; 1 had no +0x40/+0x48)
    //   +0x40 u64 symbol table address, 0 if none (format: Main.fs
    //             buildSymTab; also written as a sidecar <image>.map)
    //   +0x48 u64 code base: address of code offset 0 (same as ctx[192]);
    //             a return address A is in function code offset A - base
    // The final UEFI memory map is in ctx[40] (base), ctx[48] (descriptor
    // count) and ctx[56] (descriptor size), as before. If the allocation
    // fails ctx[64] is 0.
    // (Legacy: unless FSC_LEGACY_GOP_1000=0, the GOP fields are also written
    // to physical 0x1000..0x1023 for OS code that still reads them there.
    // That memory is not ours on real firmware: migrate to ctx[64].)
    let legacyGop = Environment.GetEnvironmentVariable("FSC_LEGACY_GOP_1000") <> "0"
    w (X64.subImm32 Reg.RSP 40)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (X64.xorRegReg Reg.RCX Reg.RCX)               // AllocateAnyPages
    w (X64.movImm32 Reg.RDX 2u)                     // EfiLoaderData
    w (X64.movImm32 Reg.R8 1u)                      // 1 page
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x28)
    w (X64.movRegReg Reg.RCX Reg.RAX)               // EFI_STATUS: nonzero = error
    w (movRegMemDisp32 Reg.RAX Reg.RSP 32)
    w (X64.addImm32 Reg.RSP 40)
    w (X64.testRegReg Reg.RCX Reg.RCX)              // (after the add: it sets flags)
    let jzBootOkPos = int ms.Position
    w (X64.jeRel32 0)
    w (X64.xorRegReg Reg.RAX Reg.RAX)               // failed: ctx[64] = 0
    let bootOkTarget = int ms.Position
    let jeLen = (X64.jeRel32 0).Length
    let patchedJe = X64.jeRel32 (int32 (bootOkTarget - (jzBootOkPos + jeLen)))
    ms.Seek(int64 jzBootOkPos, SeekOrigin.Begin) |> ignore
    ms.Write(patchedJe, 0, patchedJe.Length)
    ms.Seek(int64 bootOkTarget, SeekOrigin.Begin) |> ignore
    writeCtxRax 64
    // Zero it and fill the non-GOP fields (skipped when ctx[64] = 0).
    w (X64.testRegReg Reg.RAX Reg.RAX)
    let jzSkipFillPos = int ms.Position
    w (X64.jeRel32 0)
    w (X64.movRegReg Reg.RDI Reg.RAX)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (X64.movImm32 Reg.RCX 512u)
    w (repStosq ())
    w (movRegMemDisp8 Reg.RCX Reg.R15 64y)
    w (movMemDisp8Reg Reg.RCX 0x28y Reg.R13)        // SystemTable
    w (movMemDisp8Reg Reg.RCX 0x30y Reg.R12)        // ImageHandle
    w (X64.movImm32 Reg.RAX 2u)
    w (movMemDisp8Reg Reg.RCX 0x38y Reg.RAX)        // version
    w (movRegMemDisp32 Reg.RAX Reg.R15 192)
    w (movMemDisp8Reg Reg.RCX 0x48y Reg.RAX)        // code base
    match tables with
    | Some t when t.SymTabOff >= 0 ->
        w (X64.addImm32 Reg.RAX t.SymTabOff)
        w (movMemDisp8Reg Reg.RCX 0x40y Reg.RAX)    // symbol table
    | _ -> ()
    let skipFillTarget = int ms.Position
    let patchedJe2 = X64.jeRel32 (int32 (skipFillTarget - (jzSkipFillPos + jeLen)))
    ms.Seek(int64 jzSkipFillPos, SeekOrigin.Begin) |> ignore
    ms.Write(patchedJe2, 0, patchedJe2.Length)
    ms.Seek(int64 skipFillTarget, SeekOrigin.Begin) |> ignore

    // Store a GOP field: RAX = value. Goes to boot-info page (if any) and,
    // in legacy mode, to physical 0x1000 + off.
    let storeGop (off: int) (is32: bool) =
        w (movRegMemDisp8 Reg.RCX Reg.R15 64y)
        w (X64.testRegReg Reg.RCX Reg.RCX)
        let skip = if is32 then (movMemDisp32Reg32 Reg.RCX (int32 off) Reg.RAX) else (movMemDisp32Reg Reg.RCX (int32 off) Reg.RAX)
        w (X64.jeRel32 (int32 skip.Length))
        w skip
        if legacyGop then
            w (X64.movImm32 Reg.RCX (uint32 (0x1000 + off)))
            if is32 then w (movMemReg32 Reg.RCX Reg.RAX) else w (movMemReg Reg.RCX Reg.RAX)

    // --- Query UEFI GOP and store it in the boot-info page ---

    // Build GOP GUID on stack (16 bytes)
    // GUID: 9042a9de-23dc-4a38-96fb-7aded080516a
    // As two qwords: [rsp+0]=0x4a3823dc_9042a9de, [rsp+8]=0x6a5180d0_de7afb96
    w (X64.subImm32 Reg.RSP 16)
    w (X64.movImm64 Reg.RAX 0x4a3823dc9042a9deUL)
    w (movMemReg Reg.RSP Reg.RAX)
    w (X64.movImm64 Reg.RAX 0x6a5180d0de7afb96UL)
    w (movMemDisp8Reg Reg.RSP 8y Reg.RAX)

    // Allocate shadow space (32) + interface result (8) = 40 bytes
    w (X64.subImm32 Reg.RSP 40)

    // Load BootServices from SystemTable: mov rax, [r13 + 0x60]
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)

    // LocateProtocol(guid, NULL, &interface) — MS ABI
    w (leaRegMemDisp8 Reg.RCX Reg.RSP 40y)      // RCX = &guid
    w (X64.xorRegReg Reg.RDX Reg.RDX)            // RDX = NULL
    w (leaRegMemDisp8 Reg.R8 Reg.RSP 32y)        // R8 = &interface
    w (callMemDisp32 Reg.RAX 0x140)              // call [rax + 320]

    // Check result
    w (X64.testRegReg Reg.RAX Reg.RAX)
    let jnzGopPos = int ms.Position
    w (X64.jneRel32 0)  // jnz skip_gop — patched later

    // Success: read GOP info
    w (movRegMemDisp32 Reg.RSI Reg.RSP 32)       // rsi = GOP* from [rsp+32]

    // GOP->Mode (+24)
    w (movRegMemDisp8 Reg.RDI Reg.RSI 0x18y)     // rdi = Mode*

    // FrameBufferBase (Mode+24) -> +0x00
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x18y)
    storeGop 0x00 false

    // FrameBufferSize (Mode+32) -> +0x08
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x20y)
    storeGop 0x08 false

    // Load Info pointer (Mode+8)
    w (movRegMemDisp8 Reg.RSI Reg.RDI 0x08y)

    // Store HorizontalResolution (Info+4) at 0x1010
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 4y)
    storeGop 0x10 true

    // Store VerticalResolution (Info+8) at 0x1014
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 8y)
    storeGop 0x14 true

    // Store PixelsPerScanLine (Info+32) at 0x1018
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x20y)
    storeGop 0x18 true

    // Store PixelFormat (Info+12) at 0x101C
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x0Cy)
    storeGop 0x1C true

    // Write signature 0x474F5021 ("GOP!") at 0x1020
    w (X64.movImm32 Reg.RAX 0x474F5021u)
    storeGop 0x20 true

    // Patch jnz to skip GOP on failure
    let skipGopTarget = int ms.Position
    let jnzBytes = X64.jneRel32 0  // get the instruction size
    let jnzLen = jnzBytes.Length
    let jnzRel = skipGopTarget - (jnzGopPos + jnzLen)
    let patchedJnz = X64.jneRel32 (int32 jnzRel)
    ms.Seek(int64 jnzGopPos, SeekOrigin.Begin) |> ignore
    ms.Write(patchedJnz, 0, patchedJnz.Length)
    ms.Seek(int64 skipGopTarget, SeekOrigin.Begin) |> ignore

    // Clean up GOP stack: GUID(16) + shadow+result(40) = 56
    w (X64.addImm32 Reg.RSP 56)

    // --- Allocate GC heap through UEFI BootServices.AllocatePages ---
    let heapSize = 0x400000L       // 4MB per semispace
    let heapPages = int ((heapSize * 2L + 4095L) / 4096L)

    // AllocateAnyPages(0), EfiLoaderData(2), heapPages, &result
    w (X64.subImm32 Reg.RSP 40)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (X64.xorRegReg Reg.RCX Reg.RCX)
    w (X64.movImm32 Reg.RDX 2u)
    w (X64.movImm32 Reg.R8 (uint32 heapPages))
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x28)
    w (movRegMemDisp32 Reg.RAX Reg.RSP 32)
    w (X64.addImm32 Reg.RSP 40)

    // RAX = heap base. Store context allocation fields from the allocated range.
    writeCtxRax 0       // AllocPtr
    w (X64.movRegReg Reg.RCX Reg.RAX)
    w (X64.addImm32 Reg.RCX (int32 heapSize))
    w (X64.movRegReg Reg.RAX Reg.RCX)
    writeCtxRax 8       // AllocEnd
    w (movRegMemDisp8 Reg.RAX Reg.R15 0y)
    writeCtxRax 16      // YoungFromBase
    w (movRegMemDisp8 Reg.RAX Reg.R15 0y)
    w (X64.addImm32 Reg.RAX (int32 heapSize))
    writeCtxRax 24      // YoungToBase
    writeCtx64 32 heapSize

    // --- Allocate a memory-map buffer and hand UEFI descriptors to the kernel ---
    let mmapPages = 32
    let mmapBytes = mmapPages * 4096

    // AllocateAnyPages(0), EfiLoaderData(2), mmapPages, &result
    w (X64.subImm32 Reg.RSP 40)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX)
    w (X64.xorRegReg Reg.RCX Reg.RCX)
    w (X64.movImm32 Reg.RDX 2u)
    w (X64.movImm32 Reg.R8 (uint32 mmapPages))
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 32y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x28)
    w (movRegMemDisp32 Reg.RBX Reg.RSP 32)  // RBX = memory-map buffer
    w (X64.addImm32 Reg.RSP 40)

    // GetMemoryMap(&size, map, &key, &descSize, &descVersion)
    // Stack: shadow[0..31], arg5[32], size[40], key[48], descSize[56], descVersion[64]
    w (X64.subImm32 Reg.RSP 80)
    w (X64.movImm64 Reg.RAX (uint64 mmapBytes))
    w (movMemDisp32Reg Reg.RSP 40 Reg.RAX)
    w (X64.xorRegReg Reg.RAX Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 48 Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 56 Reg.RAX)
    w (movMemDisp32Reg Reg.RSP 64 Reg.RAX)
    w (leaRegMemDisp8 Reg.RCX Reg.RSP 40y)
    w (X64.movRegReg Reg.RDX Reg.RBX)
    w (leaRegMemDisp8 Reg.R8 Reg.RSP 48y)
    w (leaRegMemDisp8 Reg.R9 Reg.RSP 56y)
    w (leaRegMemDisp8 Reg.RAX Reg.RSP 64y)
    w (movMemDisp32Reg Reg.RSP 32 Reg.RAX) // 5th arg above shadow space
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0x38)

    // Context offsets 40/48/56 are unused by the bare-metal OS and carry:
    // MemoryMapBase, MemoryMapCount, MemoryMapDescriptorSize.
    w (X64.movRegReg Reg.RAX Reg.RBX)
    writeCtxRax 40
    w (movRegMemDisp8 Reg.RAX Reg.RSP 40y) // size in bytes
    w (movRegMemDisp8 Reg.RCX Reg.RSP 56y) // descriptor size
    w (X64.xorRegReg Reg.RDX Reg.RDX)
    w (idivReg Reg.RCX)
    writeCtxRax 48
    w (movRegMemDisp8 Reg.RAX Reg.RSP 56y)
    writeCtxRax 56

    // ExitBootServices(ImageHandle, MapKey). No BootServices calls after this.
    w (X64.movRegReg Reg.RCX Reg.R12)
    w (movRegMemDisp8 Reg.RDX Reg.RSP 48y)
    w (movRegMemDisp8 Reg.RAX Reg.R13 0x60y)
    w (callMemDisp32 Reg.RAX 0xE8)
    w (X64.addImm32 Reg.RSP 80)

    // Set RDI = context pointer for fsc code
    w (X64.movRegReg Reg.RDI Reg.R15)

    // call fsc entry point (rel32, patched later)
    // Keep the compiled SysV callee entry stack at 8 mod 16. The firmware's
    // RBP is kept in that slot and RBP = 0 terminates the frame chain.
    w (X64.subImm32 Reg.RSP 8)
    w (movMemDisp32Reg Reg.RSP 0 Reg.RBP)
    w (X64.xorRegReg Reg.RBP Reg.RBP)
    let callPos = int ms.Position
    w (X64.callRel32 0)
    w (movRegMemDisp32 Reg.RBP Reg.RSP 0)
    w (X64.addImm32 Reg.RSP 8)

    // Epilogue: restore stack and callee-saved registers
    w (X64.addImm32 Reg.RSP (int32 totalStack))
    w (X64.pop Reg.R15)
    w (X64.pop Reg.R13)
    w (X64.pop Reg.R12)
    w (X64.pop Reg.RBX)
    w (X64.pop Reg.RSI)
    w (X64.pop Reg.RDI)
    w (X64.xorRegReg Reg.RAX Reg.RAX)  // return EFI_SUCCESS = 0
    w (X64.ret ())

    let stubBytes = ms.ToArray()
    let stubSize = stubBytes.Length

    // Patch lea rbx, [rip + ?] to point to fsc code start (= stub end)
    let leaInstrLen = (leaRipRel32 Reg.RBX 0).Length  // 7 bytes
    let leaRel = stubSize - (leaCodeBasePos + leaInstrLen)
    let patchedLea = leaRipRel32 Reg.RBX (int32 leaRel)
    Array.Copy(patchedLea, 0, stubBytes, leaCodeBasePos, patchedLea.Length)

    // Patch call rel32 to point to fsc code start (= stub end)
    let callInstrLen = (X64.callRel32 0).Length  // 5 bytes
    let callRel = stubSize - (callPos + callInstrLen)
    let patchedCall = X64.callRel32 (int32 callRel)
    Array.Copy(patchedCall, 0, stubBytes, callPos, patchedCall.Length)

    stubBytes

// ============================================================================
// PE/COFF builder — creates a UEFI application PE executable
// ============================================================================

/// Build a PE32+ (64-bit) UEFI application from raw code bytes.
/// Entry point is at RVA 0x1000 (start of .text section).
let buildPE (code: byte[]) : byte[] =
    let fileAlignment = 0x200    // 512 bytes
    let sectionAlignment = 0x1000 // 4KB

    // Header layout
    let dosHeaderSize = 64
    let dosStubSize = 64
    let peSignatureSize = 4
    let coffHeaderSize = 20
    let optHeaderStdSize = 24
    let optHeaderWinSize = 88
    let dataDirSize = 8 * 16     // 16 data directory entries
    let sectionHeaderSize = 40
    let optionalHeaderSize = optHeaderStdSize + optHeaderWinSize + dataDirSize  // 240

    let totalHeaderSize = dosHeaderSize + dosStubSize + peSignatureSize + coffHeaderSize + optionalHeaderSize + sectionHeaderSize
    let alignedHeaderSize = alignTo fileAlignment totalHeaderSize

    let codeRawSize = alignTo fileAlignment code.Length
    let codeVirtualSize = alignTo sectionAlignment code.Length
    let imageSize = alignTo sectionAlignment (alignedHeaderSize + codeVirtualSize)

    let pe = Array.zeroCreate (alignedHeaderSize + codeRawSize)
    let mutable p = 0

    // --- DOS Header (64 bytes) ---
    let peOffset = dosHeaderSize + dosStubSize
    writeU16 pe 0 0x5A4Dus           // e_magic = "MZ"
    writeU16 pe 2 0x0090us           // e_cblp
    writeU16 pe 4 0x0003us           // e_cp
    writeU16 pe 8 0x0004us           // e_cparhdr
    writeU16 pe 12 0xFFFFus          // e_maxalloc
    writeU16 pe 16 0x00B8us          // e_sp
    writeU16 pe 24 0x0040us          // e_lfarlc
    writeU32 pe 60 (uint32 peOffset) // e_lfanew (pointer to PE header)
    p <- dosHeaderSize

    // --- DOS Stub (64 bytes, all zeros is fine) ---
    p <- p + dosStubSize

    // --- PE Signature ---
    pe.[p] <- 0x50uy; pe.[p+1] <- 0x45uy; pe.[p+2] <- 0uy; pe.[p+3] <- 0uy  // "PE\0\0"
    p <- p + 4

    // --- COFF Header (20 bytes) ---
    writeU16 pe p 0x8664us           // Machine: AMD64
    writeU16 pe (p+2) 1us           // NumberOfSections: 1
    writeU32 pe (p+4) 0u            // TimeDateStamp
    writeU32 pe (p+8) 0u            // PointerToSymbolTable
    writeU32 pe (p+12) 0u           // NumberOfSymbols
    writeU16 pe (p+16) (uint16 optionalHeaderSize)  // SizeOfOptionalHeader: 240
    writeU16 pe (p+18) 0x0022us     // Characteristics: EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE
    p <- p + coffHeaderSize

    // --- Optional Header: Standard Fields (24 bytes) ---
    writeU16 pe p 0x020Bus           // Magic: PE32+ (64-bit)
    pe.[p+2] <- 14uy                // MajorLinkerVersion
    pe.[p+3] <- 0uy                 // MinorLinkerVersion
    writeU32 pe (p+4) (uint32 code.Length)  // SizeOfCode
    writeU32 pe (p+8) 0u            // SizeOfInitializedData
    writeU32 pe (p+12) 0u           // SizeOfUninitializedData
    writeU32 pe (p+16) (uint32 sectionAlignment)  // AddressOfEntryPoint: 0x1000
    writeU32 pe (p+20) (uint32 sectionAlignment)  // BaseOfCode: 0x1000
    p <- p + optHeaderStdSize

    // --- Optional Header: Windows-Specific Fields (88 bytes) ---
    writeU64 pe p 0UL               // +0:  ImageBase: 0 (UEFI relocates)
    writeU32 pe (p+8) (uint32 sectionAlignment)    // +8:  SectionAlignment: 0x1000
    writeU32 pe (p+12) (uint32 fileAlignment)       // +12: FileAlignment: 0x200
    // +16: MajorOperatingSystemVersion: 0
    // +18: MinorOperatingSystemVersion: 0
    // +20: MajorImageVersion: 0
    // +22: MinorImageVersion: 0
    // +24: MajorSubsystemVersion: 0
    // +26: MinorSubsystemVersion: 0
    // +28: Win32VersionValue: 0
    writeU32 pe (p+32) (uint32 imageSize)           // +32: SizeOfImage
    writeU32 pe (p+36) (uint32 alignedHeaderSize)   // +36: SizeOfHeaders
    // +40: CheckSum: 0
    writeU16 pe (p+44) 10us                         // +44: Subsystem: EFI_APPLICATION (10)
    // +46: DllCharacteristics: 0
    writeU64 pe (p+48) 0x100000UL                   // +48: SizeOfStackReserve
    writeU64 pe (p+56) 0x1000UL                     // +56: SizeOfStackCommit
    writeU64 pe (p+64) 0x100000UL                   // +64: SizeOfHeapReserve
    writeU64 pe (p+72) 0x1000UL                     // +72: SizeOfHeapCommit
    // +80: LoaderFlags: 0
    writeU32 pe (p+84) 16u                          // +84: NumberOfRvaAndSizes: 16
    p <- p + optHeaderWinSize

    // --- Data Directories (128 bytes, all zeros) ---
    p <- p + dataDirSize

    // --- Section Header: .text (40 bytes) ---
    writeStr pe p ".text" 8
    writeU32 pe (p+8)  (uint32 codeVirtualSize)   // VirtualSize
    writeU32 pe (p+12) (uint32 sectionAlignment)   // VirtualAddress: 0x1000
    writeU32 pe (p+16) (uint32 codeRawSize)        // SizeOfRawData
    writeU32 pe (p+20) (uint32 alignedHeaderSize)  // PointerToRawData
    writeU32 pe (p+36) 0x60000020u  // Characteristics: CODE | EXECUTE | READ

    // --- Code section ---
    Array.Copy(code, 0, pe, alignedHeaderSize, code.Length)

    pe

// ============================================================================
// FAT32 image builder — creates a bootable FAT32 "superfloppy" disk image
// ============================================================================

/// Build a minimal FAT32 disk image containing EFI/BOOT/BOOTX64.EFI.
/// Returns the complete disk image bytes.
let buildFAT32Image (efiApp: byte[]) : byte[] =
    // Image geometry
    let bytesPerSector = 512
    let sectorsPerCluster = 8     // 4KB clusters
    let bytesPerCluster = bytesPerSector * sectorsPerCluster
    let reservedSectors = 32
    let numberOfFATs = 2
    let totalSectors = 65536      // 32MB image
    let fatSizeSectors = 128      // sectors per FAT (enough for 32MB)
    let dataStartSector = reservedSectors + numberOfFATs * fatSizeSectors  // 32 + 256 = 288
    let totalClusters = (totalSectors - dataStartSector) / sectorsPerCluster

    let imageSize = totalSectors * bytesPerSector
    let img = Array.zeroCreate imageSize

    // --- Boot Sector (sector 0) ---
    let bs = 0
    // Jump boot code
    img.[bs] <- 0xEBuy; img.[bs+1] <- 0x58uy; img.[bs+2] <- 0x90uy  // jmp short 0x5A; nop
    // OEM name
    writeStr img (bs+3) "FSCBOOT " 8
    // BIOS Parameter Block
    writeU16 img (bs+11) (uint16 bytesPerSector)
    img.[bs+13] <- byte sectorsPerCluster
    writeU16 img (bs+14) (uint16 reservedSectors)
    img.[bs+16] <- byte numberOfFATs
    // rootEntryCount = 0 for FAT32
    writeU16 img (bs+17) 0us
    // totalSectors16 = 0 (use 32-bit field)
    writeU16 img (bs+19) 0us
    img.[bs+21] <- 0xF8uy  // media descriptor (hard disk)
    // fatSize16 = 0 (use FAT32 field)
    writeU16 img (bs+22) 0us
    writeU16 img (bs+24) 63us   // sectorsPerTrack
    writeU16 img (bs+26) 255us  // numberOfHeads
    writeU32 img (bs+28) 0u     // hiddenSectors
    writeU32 img (bs+32) (uint32 totalSectors)  // totalSectors32

    // FAT32-specific fields (offset 36+)
    writeU32 img (bs+36) (uint32 fatSizeSectors)  // FATSz32
    writeU16 img (bs+40) 0us    // extFlags
    writeU16 img (bs+42) 0us    // fsVer
    writeU32 img (bs+44) 2u     // rootCluster = 2 (first data cluster)
    writeU16 img (bs+48) 1us    // fsInfoSector = 1
    writeU16 img (bs+50) 6us    // backupBootSector = 6

    // Extended boot record
    img.[bs+64] <- 0x80uy       // driveNumber
    img.[bs+66] <- 0x29uy       // extBootSig
    writeU32 img (bs+67) 0x12345678u  // volumeSerialNumber
    writeStr img (bs+71) "FSC OS     " 11  // volumeLabel
    writeStr img (bs+82) "FAT32   " 8      // fileSystemType

    // Boot sector signature
    img.[bs+510] <- 0x55uy; img.[bs+511] <- 0xAAuy

    // --- FSInfo Sector (sector 1) ---
    let fsinfo = bytesPerSector
    writeU32 img fsinfo 0x41615252u        // leadSig
    writeU32 img (fsinfo+484) 0x61417272u  // strucSig
    writeU32 img (fsinfo+488) (uint32 (totalClusters - 5))  // freeCount (approximate)
    writeU32 img (fsinfo+492) 3u           // nextFree hint
    img.[fsinfo+510] <- 0x55uy; img.[fsinfo+511] <- 0xAAuy  // trailSig

    // --- Backup Boot Sector (sector 6) ---
    Array.Copy(img, 0, img, 6 * bytesPerSector, bytesPerSector)

    // --- Helper: write cluster chain to FAT ---
    let writeFATEntry cluster value =
        let fatOffset = reservedSectors * bytesPerSector + cluster * 4
        writeU32 img fatOffset value
        // Second FAT copy
        let fat2Offset = (reservedSectors + fatSizeSectors) * bytesPerSector + cluster * 4
        writeU32 img fat2Offset value

    // FAT entries: cluster 0 and 1 are reserved
    writeFATEntry 0 0x0FFFFFF8u  // media type
    writeFATEntry 1 0x0FFFFFFFu  // end of chain marker

    // --- Build directory structure ---
    // Cluster 2: root directory (contains "EFI" subdirectory entry)
    // Cluster 3: EFI directory (contains "BOOT" subdirectory entry)
    // Cluster 4: BOOT directory (contains "BOOTX64.EFI" file entry)
    // Clusters 5+: BOOTX64.EFI file data

    let clusterToOffset cluster =
        dataStartSector * bytesPerSector + (cluster - 2) * bytesPerCluster

    // Root directory: mark cluster 2 as end-of-chain
    writeFATEntry 2 0x0FFFFFFFu

    // Write "EFI" directory entry in root directory (cluster 2)
    let rootOff = clusterToOffset 2
    writeStr img rootOff "EFI        " 11        // 8.3 name (space padded)
    img.[rootOff + 11] <- 0x10uy                 // attribute: directory
    writeU16 img (rootOff + 20) 0us              // firstClusterHi
    writeU16 img (rootOff + 26) 3us              // firstClusterLo = 3

    // EFI directory: cluster 3, end-of-chain
    writeFATEntry 3 0x0FFFFFFFu
    let efiOff = clusterToOffset 3
    // "." entry
    writeStr img efiOff ".          " 11
    img.[efiOff + 11] <- 0x10uy
    writeU16 img (efiOff + 26) 3us
    // ".." entry
    writeStr img (efiOff + 32) "..         " 11
    img.[efiOff + 32 + 11] <- 0x10uy
    writeU16 img (efiOff + 32 + 26) 0us         // parent = root (cluster 0 means root)
    // "BOOT" entry
    writeStr img (efiOff + 64) "BOOT       " 11
    img.[efiOff + 64 + 11] <- 0x10uy
    writeU16 img (efiOff + 64 + 26) 4us         // firstClusterLo = 4

    // BOOT directory: cluster 4, end-of-chain
    writeFATEntry 4 0x0FFFFFFFu
    let bootOff = clusterToOffset 4
    // "." entry
    writeStr img bootOff ".          " 11
    img.[bootOff + 11] <- 0x10uy
    writeU16 img (bootOff + 26) 4us
    // ".." entry
    writeStr img (bootOff + 32) "..         " 11
    img.[bootOff + 32 + 11] <- 0x10uy
    writeU16 img (bootOff + 32 + 26) 3us
    // "BOOTX64.EFI" entry
    writeStr img (bootOff + 64) "BOOTX64 EFI" 11
    img.[bootOff + 64 + 11] <- 0x20uy           // attribute: archive
    let fileStartCluster = 5
    writeU16 img (bootOff + 64 + 20) (uint16 (fileStartCluster >>> 16))  // firstClusterHi
    writeU16 img (bootOff + 64 + 26) (uint16 (fileStartCluster &&& 0xFFFF))  // firstClusterLo
    writeU32 img (bootOff + 64 + 28) (uint32 efiApp.Length)  // fileSize

    // Write BOOTX64.EFI file data starting at cluster 5
    let clustersNeeded = (efiApp.Length + bytesPerCluster - 1) / bytesPerCluster
    for i in 0 .. clustersNeeded - 1 do
        let cluster = fileStartCluster + i
        let offset = clusterToOffset cluster
        let copyStart = i * bytesPerCluster
        let copyLen = min bytesPerCluster (efiApp.Length - copyStart)
        Array.Copy(efiApp, copyStart, img, offset, copyLen)
        // FAT chain: point to next cluster, or end-of-chain for last
        if i < clustersNeeded - 1 then
            writeFATEntry cluster (uint32 (cluster + 1))
        else
            writeFATEntry cluster 0x0FFFFFFFu

    img

// ============================================================================
// Top-level: compile fsc code → bootable UEFI disk image
// ============================================================================

/// Build a complete bootable UEFI disk image from fsc-compiled code bytes.
let buildBootableImage (fscCode: byte[]) (funcTable: (string * int) list) : byte[] =
    // 1. Generate UEFI stub that bridges MS ABI → System V ABI
    let stub = generateUefiStub(funcTable)

    // 2. Combine stub + fsc code
    let combined = Array.append stub fscCode

    // 3. Wrap in PE executable
    let pe = buildPE combined

    // 4. Build FAT32 disk image
    let diskImage = buildFAT32Image pe

    diskImage
