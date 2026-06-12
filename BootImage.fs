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
let generateUefiStub (funcTable: (string * int) list) : byte[] =
    let numFuncs = funcTable.Length
    let funcTableBytes = numFuncs * 8
    let funcTableAligned = alignTo 16 funcTableBytes
    let contextSize = 224
    let stackCtxOffset = 0x20  // context starts at rsp+0x20 (after shadow space)
    let stackFuncTableOffset = stackCtxOffset + contextSize  // rsp+0x100
    let totalStack = alignTo 16 (0x20 + contextSize + funcTableAligned)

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
    let qwordsToZero = (contextSize + funcTableAligned) / 8
    w (X64.movImm32 Reg.RCX (uint32 qwordsToZero))
    w (repStosq ())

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

    // --- Query UEFI GOP and store at physical 0x1000 ---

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

    // Store FrameBufferBase (Mode+24) at 0x1000
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x18y)
    w (movabsStoreRax 0x1000L)

    // Store FrameBufferSize (Mode+32) at 0x1008
    w (movRegMemDisp8 Reg.RAX Reg.RDI 0x20y)
    w (movabsStoreRax 0x1008L)

    // Load Info pointer (Mode+8)
    w (movRegMemDisp8 Reg.RSI Reg.RDI 0x08y)

    // Store HorizontalResolution (Info+4) at 0x1010
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 4y)
    w (X64.movImm32 Reg.RCX 0x1010u)
    w (movMemReg32 Reg.RCX Reg.RAX)

    // Store VerticalResolution (Info+8) at 0x1014
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 8y)
    w (X64.movImm32 Reg.RCX 0x1014u)
    w (movMemReg32 Reg.RCX Reg.RAX)

    // Store PixelsPerScanLine (Info+32) at 0x1018
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x20y)
    w (X64.movImm32 Reg.RCX 0x1018u)
    w (movMemReg32 Reg.RCX Reg.RAX)

    // Store PixelFormat (Info+12) at 0x101C
    w (movReg32MemDisp8 Reg.RAX Reg.RSI 0x0Cy)
    w (X64.movImm32 Reg.RCX 0x101Cu)
    w (movMemReg32 Reg.RCX Reg.RAX)

    // Write signature 0x474F5021 ("GOP!") at 0x1020
    w (X64.movImm32 Reg.RAX 0x474F5021u)
    w (X64.movImm32 Reg.RCX 0x1020u)
    w (movMemReg32 Reg.RCX Reg.RAX)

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
    // Keep the compiled SysV callee entry stack at 8 mod 16.
    w (X64.subImm32 Reg.RSP 8)
    let callPos = int ms.Position
    w (X64.callRel32 0)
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
// Win32 PE32 builder — produces a user-mode Windows .exe (x86, 32-bit)
// ============================================================================
//
// Layout of the single RWX .text section (mapped at RVA 0x1000):
//   [stub] [rt_putc] [rt_gc_abort] [compiled code] [string blob]
//   [func table] [builtin table] [context(224)] [hStdOut(4)]
//   [import descriptors] [ILT] [IAT] [hint/name table] [dll name]
//
// ImageBase is fixed (0x400000) and no base relocations are emitted, so every
// in-image address is known at build time. The compiler assigns string
// literals "virtual" addresses inside the blob (CodeGen.stringVirtualBase), so
// the MOV imm32 it emits is already the correct VA — no code patching needed.

module Win32 =
    let imageBase = 0x00400000L
    let textRVA = 0x1000

    /// Imported functions grouped by DLL. The flat index of a function (its
    /// position when all groups are concatenated) is its stable "import id",
    /// shared with the userPrelude W32_* constants in Main.fs — keep in sync.
    let importGroups = [
        "kernel32.dll", [| "ExitProcess"; "VirtualAlloc"; "GetStdHandle"; "WriteFile"; "Sleep"; "GetModuleHandleA" |]
        "user32.dll",   [| "MessageBoxA"; "RegisterClassA"; "CreateWindowExA"; "DefWindowProcA"; "ShowWindow"; "UpdateWindow"; "GetDC"; "ReleaseDC"; "PeekMessageA"; "TranslateMessage"; "DispatchMessageA"; "FillRect"; "InvalidateRect"; "GetMessageA"; "PostQuitMessage"; "IsWindow"; "LoadCursorA"; "GetAsyncKeyState"; "BeginPaint"; "EndPaint"; "SetTimer"; "KillTimer"; "GetClientRect"; "SetWindowTextA"; "GetWindowTextA"; "SendMessageA"; "EnableWindow"; "MoveWindow" |]
        "gdi32.dll",    [| "CreateSolidBrush"; "Rectangle"; "TextOutA"; "SetTextColor"; "SetBkColor"; "SetBkMode"; "SelectObject"; "DeleteObject"; "GetStockObject"; "CreateCompatibleDC"; "CreateCompatibleBitmap"; "BitBlt"; "DeleteDC" |]
        // comctl32 v5: InitCommonControls registers the classic Win95 control
        // classes (progress bar, trackbar, ...). Appended last so existing
        // flat import ids stay stable.
        "comctl32.dll", [| "InitCommonControls" |]
        // Late additions go in NEW groups at the end (flat ids must not shift).
        // A repeated DLL name is fine: each group gets its own import
        // descriptor with its own ILT/IAT run, which loaders accept.
        "user32.dll",   [| "DestroyWindow"; "GetFocus" |]
        "user32.dll",   [| "CreateMenu"; "CreatePopupMenu"; "AppendMenuA"; "SetMenu"; "GetWindowRect" |]
    ]
    let imports = importGroups |> List.collect (fun (_, fns) -> List.ofArray fns) |> List.toArray
    let numImports = imports.Length
    let numDlls = importGroups.Length

    let idxExitProcess = 0
    let idxVirtualAlloc = 1
    let idxGetStdHandle = 2
    let idxWriteFile = 3

    /// Thunk index of each flat import, accounting for the null terminator that
    /// ends each DLL's ILT/IAT run, plus the total thunk-slot count.
    let thunkIndex, totalThunks =
        let arr = Array.zeroCreate numImports
        let mutable g = 0
        let mutable t = 0
        for (_, fns) in importGroups do
            for _ in fns do arr.[g] <- t; g <- g + 1; t <- t + 1
            t <- t + 1   // null terminator after this DLL
        arr, t

    let heapSize = 0x00400000L   // 4 MB per semispace
    /// Builtin-table index that holds the rt_putc helper (matches Compiler.fs).
    let putcBuiltinId = 12
    /// Static scratch region (bytes) for building Win32 structs (WNDCLASS, MSG, RECT).
    let scratchSize = 1024

    let private align n v = ((v + n - 1) / n) * n

    // --- small x86 instruction helpers (arch64 must be false) ---
    let private pushImm32 (v: int64) = Array.append [| 0x68uy |] (BitConverter.GetBytes(int32 v))
    let private pushImm8 (v: int) = [| 0x6Auy; byte v |]
    let private callAbs (slotVA: int64) =       // call dword [slotVA]
        Array.append [| 0xFFuy; 0x15uy |] (BitConverter.GetBytes(int32 slotVA))
    let private storeAbsReg (reg: Reg) (va: int64) =   // mov [va], reg
        Array.append [| 0x89uy; modrm 0b00 (Reg.low3 reg) 0b101 |] (BitConverter.GetBytes(int32 va))

    /// rt_putc(charCode): WriteFile(hStdOut, &charByte, 1, &written, NULL)
    let genPutc (hStdOutVA: int64) (writeFileSlotVA: int64) : byte[] =
        use ms = new MemoryStream()
        let w (b: byte[]) = ms.Write(b, 0, b.Length)
        w (X64.push Reg.RBP)
        w (X64.movRegReg Reg.RBP Reg.RSP)
        w (X64.subImm32 Reg.RSP 4)
        w (pushImm8 0)                              // lpOverlapped
        w (leaRegMemDisp8 Reg.RAX Reg.RBP -4y)      // &written
        w (X64.push Reg.RAX)
        w (pushImm8 1)                              // nNumberOfBytesToWrite
        w (leaRegMemDisp8 Reg.RAX Reg.RBP 8y)       // &char (low byte of pushed arg)
        w (X64.push Reg.RAX)
        w (movabsLoadRax hStdOutVA)                 // EAX = hStdOut
        w (X64.push Reg.RAX)
        w (callAbs writeFileSlotVA)
        w (X64.xorRegReg Reg.RAX Reg.RAX)           // return unit (0)
        w (X64.movRegReg Reg.RSP Reg.RBP)
        w (X64.pop Reg.RBP)
        w (X64.ret ())
        ms.ToArray()

    /// rt_gc_abort: ExitProcess(0xFFFFFFFF) — heap exhausted, no GC on x86
    let genGcAbort (exitProcessSlotVA: int64) : byte[] =
        Array.concat [ pushImm8 0xFF; callAbs exitProcessSlotVA; [| 0xC3uy |] ]

    /// Scratch offset holding the WndProc closure pointer (set by the program
    /// before CreateWindowExA).
    let wndProcSlot = 296

    /// WndProc bridge. Windows calls this stdcall:
    ///   LRESULT WndProc(HWND, UINT msg, WPARAM, LPARAM)   (callee cleans, ret 16)
    /// It loads a *closure* pointer from a fixed scratch slot and invokes it in
    /// our closure ABI: (env, hwnd, msg, wparam, lparam) with env first. A
    /// closure is used (not a top-level function) because closures have a stable
    /// env-first parameter shape, whereas a top-level function's hidden captured
    /// params are unpredictable. ESI=context; EBX/ESI/EDI/EBP are preserved for
    /// the Windows caller.
    let genWndProcThunk (ctxVA: int64) (wndProcSlotVA: int64) : byte[] =
        use ms = new MemoryStream()
        let w (b: byte[]) = ms.Write(b, 0, b.Length)
        let pushMem (disp: byte) = w [| 0xFFuy; 0x75uy; disp |]   // push dword [ebp+disp]
        w (X64.push Reg.RBP)
        w (X64.movRegReg Reg.RBP Reg.RSP)
        w (X64.push Reg.RBX)
        w (X64.push Reg.RSI)
        w (X64.push Reg.RDI)
        w (X64.movImm64 Reg.RSI (uint64 (uint32 ctxVA)))   // mov esi, ctxVA
        w (movabsLoadRax wndProcSlotVA)                    // mov eax, [slot] = closure
        // push closure-call args: lparam, wparam, msg, hwnd, env(closure)
        pushMem 0x14uy   // lparam
        pushMem 0x10uy   // wparam
        pushMem 0x0Cuy   // msg
        pushMem 0x08uy   // hwnd
        w (X64.push Reg.RAX)                               // env (closure) — first param
        w (movRegMemDisp32 Reg.RAX Reg.RAX 8)              // EAX = funcPtr (= [closure+8])
        w (callReg Reg.RAX)
        w (X64.addImm32 Reg.RSP 20)
        w (X64.pop Reg.RDI)
        w (X64.pop Reg.RSI)
        w (X64.pop Reg.RBX)
        w (X64.pop Reg.RBP)
        w [| 0xC2uy; 0x10uy; 0x00uy |]   // ret 16
        ms.ToArray()

    /// Entry stub: allocate heap, init context heap fields, get stdout handle,
    /// call main(ctxVA), ExitProcess(result).
    let genStub (mainVA: int64) (ctxVA: int64) (hStdOutVA: int64)
                (slot: int -> int64) (stubStartVA: int64) : byte[] =
        use ms = new MemoryStream()
        let w (b: byte[]) = ms.Write(b, 0, b.Length)
        // VirtualAlloc(NULL, 2*heapSize, MEM_COMMIT|MEM_RESERVE, PAGE_READWRITE)
        w (pushImm8 4)                              // PAGE_READWRITE
        w (pushImm32 0x3000L)                       // MEM_COMMIT|MEM_RESERVE
        w (pushImm32 (heapSize * 2L))
        w (pushImm8 0)                              // lpAddress = NULL
        w (callAbs (slot idxVirtualAlloc))          // EAX = heap base
        w (storeAbsReg Reg.RAX (ctxVA + int64 Ctx.CtxOff.AllocPtr))
        w (storeAbsReg Reg.RAX (ctxVA + int64 Ctx.CtxOff.YoungFromBase))
        w (X64.movRegReg Reg.RCX Reg.RAX)
        w (X64.addImm32 Reg.RCX (int32 heapSize))
        w (storeAbsReg Reg.RCX (ctxVA + int64 Ctx.CtxOff.AllocEnd))
        w (storeAbsReg Reg.RCX (ctxVA + int64 Ctx.CtxOff.YoungToBase))
        // GetStdHandle(STD_OUTPUT_HANDLE = -11)
        w (pushImm8 0xF5)                           // -11 sign-extended
        w (callAbs (slot idxGetStdHandle))
        w (storeAbsReg Reg.RAX hStdOutVA)
        // call main(ctxVA)
        w (pushImm32 ctxVA)
        let callPos = int ms.Position
        w (X64.callRel32 0)                         // patched below
        w (X64.addImm32 Reg.RSP 4)
        // ExitProcess(eax)
        w (X64.push Reg.RAX)
        w (callAbs (slot idxExitProcess))
        w (X64.ret ())
        let bytes = ms.ToArray()
        // Patch call main rel32: target = mainVA, from (stubStartVA + callPos + 5)
        let rel = mainVA - (stubStartVA + int64 callPos + 5L)
        let rb = BitConverter.GetBytes(int32 rel)
        Array.blit rb 0 bytes (callPos + 1) 4
        bytes

    // Sizes are constant regardless of the (4-byte) addresses baked in, so we
    // can compute them up front with placeholder VAs.
    let stubSize = (genStub 0L 0L 0L (fun _ -> 0L) 0L).Length
    let putcSize = (genPutc 0L 0L).Length
    let gcAbortSize = (genGcAbort 0L).Length
    let thunkSize = (genWndProcThunk 0L 0L).Length
    let helpersSize = putcSize + gcAbortSize + thunkSize

    /// Resolved byte offsets (within .text) and derived VAs for one program.
    type Layout = {
        StubOff: int; PutcOff: int; GcAbortOff: int; ThunkOff: int; CodeOff: int
        StrBlobOff: int; FuncTableOff: int; BuiltinTableOff: int
        CtxOff: int; HStdOutOff: int; ScratchOff: int; IatPtrTableOff: int
        ImportDirOff: int; IltOff: int; IatOff: int
        NameOffsets: int[]; DllNameOffsets: int[]; TextSize: int
    }

    let private nameEntrySize (s: string) = align 2 (2 + s.Length + 1)

    /// Compute the full section layout. Depends only on sizes the compiler knows
    /// after a first pass, so Main and buildWin32PE derive identical layouts.
    let computeLayout (codeLen: int) (blobLen: int) (numFuncs: int) (numBuiltins: int) : Layout =
        let stubOff = 0
        let putcOff = stubOff + stubSize
        let gcAbortOff = putcOff + putcSize
        let thunkOff = gcAbortOff + gcAbortSize
        let codeOff = thunkOff + thunkSize
        let strBlobOff = align 8 (codeOff + codeLen)
        let funcTableOff = align 8 (strBlobOff + blobLen)
        let builtinTableOff = funcTableOff + numFuncs * 8
        let ctxOff = align 8 (builtinTableOff + numBuiltins * 8)
        let hStdOutOff = ctxOff + Ctx.CtxOff.ContextSize
        let scratchOff = align 16 (hStdOutOff + 8)
        // contiguous id -> IAT-slot-VA table, so win32_call works with a runtime id
        let iatPtrTableOff = scratchOff + scratchSize
        let importDirOff = align 4 (iatPtrTableOff + numImports * 4)
        let iltOff = importDirOff + 20 * (numDlls + 1)
        let iatOff = iltOff + totalThunks * 4
        let namesOff = iatOff + totalThunks * 4
        let nameOffsets =
            let mutable o = namesOff
            imports |> Array.map (fun s -> let r = o in o <- o + nameEntrySize s; r)
        let dllNamesStart = namesOff + (imports |> Array.sumBy nameEntrySize)
        let dllNameOffsets =
            let mutable o = dllNamesStart
            importGroups |> List.map (fun (dll, _) -> let r = o in o <- o + dll.Length + 1; r)
            |> List.toArray
        let textSize = dllNamesStart + (importGroups |> List.sumBy (fun (dll, _) -> dll.Length + 1))
        { StubOff = stubOff; PutcOff = putcOff; GcAbortOff = gcAbortOff; ThunkOff = thunkOff; CodeOff = codeOff
          StrBlobOff = strBlobOff; FuncTableOff = funcTableOff; BuiltinTableOff = builtinTableOff
          CtxOff = ctxOff; HStdOutOff = hStdOutOff; ScratchOff = scratchOff; IatPtrTableOff = iatPtrTableOff
          ImportDirOff = importDirOff; IltOff = iltOff; IatOff = iatOff
          NameOffsets = nameOffsets; DllNameOffsets = dllNameOffsets; TextSize = textSize }

    let vaOfOff (off: int) = imageBase + int64 textRVA + int64 off
    /// Absolute VA of import g's IAT slot (where the loader writes its address).
    let iatSlotVA (lay: Layout) (g: int) = vaOfOff (lay.IatOff + thunkIndex.[g] * 4)
    let scratchVA (lay: Layout) = vaOfOff lay.ScratchOff
    let wndProcThunkVA (lay: Layout) = vaOfOff lay.ThunkOff
    /// VA of the contiguous table mapping import id -> its IAT slot VA.
    let iatPtrTableVA (lay: Layout) = vaOfOff lay.IatPtrTableOff

    /// VA of the string blob given the compiled code length (8-aligned).
    let strBlobVA (codeLen: int) : int64 =
        imageBase + int64 textRVA + int64 (align 8 (stubSize + helpersSize + codeLen))

/// Build an x86 Win32 PE32 executable.
///   code:        compiled x86 machine code (main first), strings already
///                addressed at (Win32.strBlobVA code.Length).
///   stringBlob:  the string objects concatenated in VA order.
///   funcTable:   (name, offset-in-code) pairs.
///   numBuiltins: size of the builtin table (slot 0 = rt_putc).
let buildWin32PE (code: byte[]) (stringBlob: byte[]) (funcTable: (string * int) list) (numBuiltins: int) : byte[] =
    let align n v = ((v + n - 1) / n) * n
    let ib = Win32.imageBase
    let textRVA = Win32.textRVA
    let lay = Win32.computeLayout code.Length stringBlob.Length funcTable.Length numBuiltins
    let textSize = lay.TextSize

    let rvaOf off = textRVA + off
    let vaOf off = ib + int64 (textRVA + off)

    // --- Resolve VAs used by stub/helpers ---
    let ctxVA = vaOf lay.CtxOff
    let hStdOutVA = vaOf lay.HStdOutOff
    let mainVA = vaOf lay.CodeOff
    let iatSlotVA i = Win32.iatSlotVA lay i
    let stubStartVA = vaOf lay.StubOff

    // --- Build the section image ---
    let text = Array.zeroCreate<byte> textSize
    let put (off: int) (bytes: byte[]) = Array.blit bytes 0 text off bytes.Length

    put lay.StubOff (Win32.genStub mainVA ctxVA hStdOutVA iatSlotVA stubStartVA)
    put lay.PutcOff (Win32.genPutc hStdOutVA (iatSlotVA Win32.idxWriteFile))
    put lay.GcAbortOff (Win32.genGcAbort (iatSlotVA Win32.idxExitProcess))
    // WndProc bridge → calls the closure whose pointer the program stores in
    // the fixed scratch slot before creating its window.
    let wndProcSlotVA = vaOf (lay.ScratchOff + Win32.wndProcSlot)
    put lay.ThunkOff (Win32.genWndProcThunk ctxVA wndProcSlotVA)
    put lay.CodeOff code
    put lay.StrBlobOff stringBlob

    // Func table: each slot = VA of (codeVA + offset). 8-byte slots, low dword used.
    funcTable |> List.iteri (fun i (_, offset) ->
        writeU32 text (lay.FuncTableOff + i * 8) (uint32 (vaOf (lay.CodeOff + offset))))
    // Builtin table: rt_putc at the win32_putc slot
    if numBuiltins > Win32.putcBuiltinId then
        writeU32 text (lay.BuiltinTableOff + Win32.putcBuiltinId * 8) (uint32 (vaOf lay.PutcOff))

    // Context static fields (heap fields filled at runtime by the stub).
    writeU32 text (lay.CtxOff + Ctx.CtxOff.GcTrampoline) (uint32 (vaOf lay.GcAbortOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncTableBase) (uint32 (vaOf lay.FuncTableOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncTableCount) (uint32 funcTable.Length)
    writeU32 text (lay.CtxOff + Ctx.CtxOff.BuiltinTableBase) (uint32 (vaOf lay.BuiltinTableOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.BuiltinTableCount) (uint32 numBuiltins)
    writeU32 text (lay.CtxOff + Ctx.CtxOff.CodeBaseAddr) (uint32 mainVA)

    // Import descriptors — one per DLL, plus a null terminator descriptor.
    Win32.importGroups |> List.iteri (fun d (_, fns) ->
        // global index of this DLL's first function = thunk run start
        let firstG = Win32.imports |> Array.findIndex ((=) fns.[0])
        let runStart = Win32.thunkIndex.[firstG]
        let descOff = lay.ImportDirOff + d * 20
        writeU32 text descOff (uint32 (rvaOf (lay.IltOff + runStart * 4)))        // OriginalFirstThunk
        writeU32 text (descOff + 12) (uint32 (rvaOf lay.DllNameOffsets.[d]))      // Name
        writeU32 text (descOff + 16) (uint32 (rvaOf (lay.IatOff + runStart * 4))) // FirstThunk
        writeStr text lay.DllNameOffsets.[d] (fst Win32.importGroups.[d]) (fst Win32.importGroups.[d]).Length)
    // ILT + IAT thunks (per-import hint/name RVA); null terminators stay zero.
    Win32.imports |> Array.iteri (fun g _ ->
        let t = Win32.thunkIndex.[g]
        writeU32 text (lay.IltOff + t * 4) (uint32 (rvaOf lay.NameOffsets.[g]))
        writeU32 text (lay.IatOff + t * 4) (uint32 (rvaOf lay.NameOffsets.[g])))
    // Hint/name entries
    Win32.imports |> Array.iteri (fun g s ->
        writeStr text (lay.NameOffsets.[g] + 2) s s.Length)

    // Contiguous id -> IAT-slot-VA table (lets win32_call dispatch with a runtime id)
    Win32.imports |> Array.iteri (fun g _ ->
        writeU32 text (lay.IatPtrTableOff + g * 4) (uint32 (Win32.iatSlotVA lay g)))

    // --- PE headers ---
    let fileAlignment = 0x200
    let sectionAlignment = 0x1000
    let dosHeaderSize = 64
    let dosStubSize = 64
    let peSignatureSize = 4
    let coffHeaderSize = 20
    let optHeaderStdSize = 28          // PE32 standard fields (includes BaseOfData)
    let optHeaderWinSize = 68          // PE32 windows-specific (32-bit fields)
    let dataDirSize = 8 * 16
    let sectionHeaderSize = 40
    let optionalHeaderSize = optHeaderStdSize + optHeaderWinSize + dataDirSize  // 224
    let totalHeaderSize = dosHeaderSize + dosStubSize + peSignatureSize + coffHeaderSize + optionalHeaderSize + sectionHeaderSize
    let alignedHeaderSize = align fileAlignment totalHeaderSize
    let textRawSize = align fileAlignment textSize
    let textVirtualSize = align sectionAlignment textSize
    let imageSize = align sectionAlignment (alignedHeaderSize + textVirtualSize)

    let pe = Array.zeroCreate (alignedHeaderSize + textRawSize)
    let mutable p = 0
    let peOffset = dosHeaderSize + dosStubSize
    writeU16 pe 0 0x5A4Dus
    writeU32 pe 60 (uint32 peOffset)
    p <- peOffset
    pe.[p] <- 0x50uy; pe.[p+1] <- 0x45uy; p <- p + 4   // "PE\0\0"

    // COFF header
    writeU16 pe p 0x014Cus                              // Machine: i386
    writeU16 pe (p+2) 1us                               // NumberOfSections
    writeU16 pe (p+16) (uint16 optionalHeaderSize)
    writeU16 pe (p+18) 0x0102us                         // EXECUTABLE_IMAGE | 32BIT_MACHINE
    p <- p + coffHeaderSize

    // Optional header — standard (PE32)
    writeU16 pe p 0x010Bus                              // Magic: PE32
    pe.[p+2] <- 14uy
    writeU32 pe (p+4) (uint32 textSize)                 // SizeOfCode
    writeU32 pe (p+16) (uint32 (rvaOf lay.StubOff))     // AddressOfEntryPoint = stub
    writeU32 pe (p+20) (uint32 textRVA)                 // BaseOfCode
    writeU32 pe (p+24) (uint32 textRVA)                 // BaseOfData
    p <- p + optHeaderStdSize

    // Optional header — windows-specific (PE32, 32-bit fields)
    writeU32 pe p (uint32 ib)                           // +0  ImageBase
    writeU32 pe (p+4) (uint32 sectionAlignment)         // +4  SectionAlignment
    writeU32 pe (p+8) (uint32 fileAlignment)            // +8  FileAlignment
    writeU16 pe (p+12) 4us                              // +12 MajorOSVersion
    writeU16 pe (p+20) 4us                              // +20 MajorSubsystemVersion
    writeU32 pe (p+28) (uint32 imageSize)               // +28 SizeOfImage
    writeU32 pe (p+32) (uint32 alignedHeaderSize)       // +32 SizeOfHeaders
    writeU16 pe (p+40) 3us                              // +40 Subsystem: WINDOWS_CUI
    writeU32 pe (p+44) 0x100000u                        // +44 SizeOfStackReserve
    writeU32 pe (p+48) 0x1000u                          // +48 SizeOfStackCommit
    writeU32 pe (p+52) 0x100000u                        // +52 SizeOfHeapReserve
    writeU32 pe (p+56) 0x1000u                          // +56 SizeOfHeapCommit
    writeU32 pe (p+64) 16u                              // +64 NumberOfRvaAndSizes
    p <- p + optHeaderWinSize

    // Data directories: [1] Import, [12] IAT
    let dd = p
    writeU32 pe (dd + 1*8) (uint32 (rvaOf lay.ImportDirOff))
    writeU32 pe (dd + 1*8 + 4) (uint32 ((Win32.numDlls + 1) * 20))
    writeU32 pe (dd + 12*8) (uint32 (rvaOf lay.IatOff))
    writeU32 pe (dd + 12*8 + 4) (uint32 (Win32.totalThunks * 4))
    p <- p + dataDirSize

    // Section header: .text (RWX so the runtime can fill tables/context/heap ptrs)
    writeStr pe p ".text" 8
    writeU32 pe (p+8) (uint32 textVirtualSize)
    writeU32 pe (p+12) (uint32 textRVA)
    writeU32 pe (p+16) (uint32 textRawSize)
    writeU32 pe (p+20) (uint32 alignedHeaderSize)
    writeU32 pe (p+36) 0xE0000020u                      // CODE|EXECUTE|READ|WRITE

    Array.blit text 0 pe alignedHeaderSize text.Length
    pe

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
