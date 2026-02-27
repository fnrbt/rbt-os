/// Boot image builder: PE/COFF + FAT32 disk image, all in F#
/// Produces a UEFI-bootable disk image from raw x86-64 code bytes
module Fsc.BootImage

open System
open System.IO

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
    let funcTableBytes = numFuncs * 8  // 8 bytes per function pointer
    // Align to 16 bytes for stack alignment
    let funcTableAligned = alignTo 16 funcTableBytes
    // Total stack: shadow(32) + context(224) + funcTable + extra(8 for alignment padding if needed)
    // We want RSP 16-byte aligned before the call.
    // After 4 pushes (32 bytes), RSP is still 16-byte aligned (assuming it was on entry).
    // We need sub rsp, N where N keeps alignment.
    let contextSize = 224
    let stackCtxOffset = 0x20  // context starts at rsp+0x20 (after shadow space)
    let stackFuncTableOffset = stackCtxOffset + contextSize  // rsp+0x100
    let totalStack = 0x20 + contextSize + funcTableAligned
    // Round up to multiple of 16
    let totalStack = alignTo 16 totalStack

    use ms = new MemoryStream()
    let w (bs: byte[]) = ms.Write(bs, 0, bs.Length)

    // Save MS ABI callee-saved registers that fsc may clobber
    w [| 0x57uy |]                              // push rdi
    w [| 0x56uy |]                              // push rsi
    w [| 0x41uy; 0x55uy |]                      // push r13
    w [| 0x41uy; 0x57uy |]                      // push r15

    // sub rsp, totalStack
    w [| 0x48uy; 0x81uy; 0xECuy |]
    w (BitConverter.GetBytes(int32 totalStack))

    // Save SystemTable (RDX) and ImageHandle (RCX) for potential later use
    // We stash them above the context area
    // mov [rsp+stackFuncTableOffset+funcTableAligned], rcx  -- not needed yet, skip

    // Zero the context + funcTable area using rep stosq
    // lea rdi, [rsp+0x20]
    w [| 0x48uy; 0x8Duy; 0x7Cuy; 0x24uy; 0x20uy |]
    // xor eax, eax
    w [| 0x31uy; 0xC0uy |]
    // mov ecx, qwords_to_zero
    let qwordsToZero = (contextSize + funcTableAligned) / 8
    w [| 0xB9uy |]
    w (BitConverter.GetBytes(int32 qwordsToZero))
    // rep stosq
    w [| 0xF3uy; 0x48uy; 0xABuy |]

    // --- Set up function table ---
    // We need the absolute address of the fsc code (which follows this stub).
    // Use: lea rbx, [rip + 0]  at a known position, then add the distance to code start.
    // The lea will be patched later once we know the stub size.

    // lea rbx, [rip + 0]  (7 bytes: 48 8D 1D 00 00 00 00)
    // This loads rbx = address of next instruction. We'll patch the rel32 to point to code start.
    let leaCodeBasePos = int ms.Position
    w [| 0x48uy; 0x8Duy; 0x1Duy; 0x00uy; 0x00uy; 0x00uy; 0x00uy |]  // lea rbx, [rip+?]

    // Now rbx = base of fsc code (after patching)
    // For each function: compute absolute addr and store in func table on stack
    // lea rsi, [rsp+stackFuncTableOffset]  -- rsi = func table base
    if numFuncs > 0 then
        // lea rsi, [rsp + stackFuncTableOffset]
        w [| 0x48uy; 0x8Duy; 0xB4uy; 0x24uy |]
        w (BitConverter.GetBytes(int32 stackFuncTableOffset))

        // For each function, emit: mov qword [rsi + i*8], rbx + offset
        // We use rax as scratch
        funcTable |> List.iteri (fun i (_, offset) ->
            if offset = 0 then
                // mov [rsi + i*8], rbx
                if i = 0 then
                    w [| 0x48uy; 0x89uy; 0x1Euy |]  // mov [rsi], rbx
                else
                    // mov [rsi + disp32], rbx
                    w [| 0x48uy; 0x89uy; 0x9Euy |]
                    w (BitConverter.GetBytes(int32 (i * 8)))
            else
                // lea rax, [rbx + offset]
                w [| 0x48uy; 0x8Duy; 0x83uy |]
                w (BitConverter.GetBytes(int32 offset))
                // mov [rsi + i*8], rax
                if i = 0 then
                    w [| 0x48uy; 0x89uy; 0x06uy |]  // mov [rsi], rax
                else
                    w [| 0x48uy; 0x89uy; 0x86uy |]
                    w (BitConverter.GetBytes(int32 (i * 8)))
        )

        // Write func table pointer into context[FuncTableBase] (offset 112)
        // mov [rsp+stackCtxOffset+112], rsi
        let ctxFuncTableOff = stackCtxOffset + 112
        w [| 0x48uy; 0x89uy; 0xB4uy; 0x24uy |]
        w (BitConverter.GetBytes(int32 ctxFuncTableOff))

        // Write func count into context[FuncTableCount] (offset 120)
        // mov qword [rsp+stackCtxOffset+120], numFuncs
        let ctxFuncCountOff = stackCtxOffset + 120
        // mov rax, numFuncs
        w [| 0x48uy; 0xC7uy; 0xC0uy |]
        w (BitConverter.GetBytes(int32 numFuncs))
        // mov [rsp+ctxFuncCountOff], rax
        w [| 0x48uy; 0x89uy; 0x84uy; 0x24uy |]
        w (BitConverter.GetBytes(int32 ctxFuncCountOff))

    // --- Set up heap at fixed physical address ---
    // On UEFI with QEMU, physical memory below the firmware is available.
    // We use 2MB..10MB (8MB total) split: 4MB young from-space, 4MB to-space.
    // This gives enough heap for kernel initialization without UEFI AllocatePages.
    let heapBase = 0x200000L       // 2MB
    let heapSize = 0x400000L       // 4MB per semispace
    let youngFromBase = heapBase
    let youngToBase = heapBase + heapSize
    let allocPtr = youngFromBase
    let allocEnd = youngFromBase + heapSize

    // lea rcx, [rsp+stackCtxOffset]  -- rcx = context base
    w [| 0x48uy; 0x8Duy; 0x8Cuy; 0x24uy |]
    w (BitConverter.GetBytes(int32 stackCtxOffset))

    // Helper: write a 64-bit immediate to context[offset]
    // Uses: mov rax, imm64; mov [rcx+disp8], rax
    let writeCtx64 (offset: int) (value: int64) =
        // mov rax, imm64
        w [| 0x48uy; 0xB8uy |]
        w (BitConverter.GetBytes(value))
        // mov [rcx + offset], rax
        if offset < 128 then
            w [| 0x48uy; 0x89uy; 0x41uy; byte offset |]
        else
            w [| 0x48uy; 0x89uy; 0x81uy |]
            w (BitConverter.GetBytes(int32 offset))

    writeCtx64 0 allocPtr       // AllocPtr
    writeCtx64 8 allocEnd       // AllocEnd
    writeCtx64 16 youngFromBase // YoungFromBase
    writeCtx64 24 youngToBase   // YoungToBase
    writeCtx64 32 heapSize      // YoungSize

    // Set RDI = context pointer for fsc code (System V ABI)
    // lea rdi, [rsp+0x20]
    w [| 0x48uy; 0x8Duy; 0x7Cuy; 0x24uy; 0x20uy |]

    // call fsc entry point (rel32, will be patched)
    let callPos = int ms.Position
    w [| 0xE8uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy |]

    // Cleanup: restore stack and callee-saved registers
    // add rsp, totalStack
    w [| 0x48uy; 0x81uy; 0xC4uy |]
    w (BitConverter.GetBytes(int32 totalStack))
    // pop r15
    w [| 0x41uy; 0x5Fuy |]
    // pop r13
    w [| 0x41uy; 0x5Duy |]
    // pop rsi
    w [| 0x5Euy |]
    // pop rdi
    w [| 0x5Fuy |]
    // xor eax, eax  (return EFI_SUCCESS = 0)
    w [| 0x31uy; 0xC0uy |]
    // ret
    w [| 0xC3uy |]

    let stubBytes = ms.ToArray()
    let stubSize = stubBytes.Length

    // Patch lea rbx, [rip + ?]:  target = stub end (where fsc code starts)
    // At leaCodeBasePos we have: 48 8D 1D [rel32]
    // RIP at that point = leaCodeBasePos + 7 (instruction is 7 bytes)
    // We want rbx = address of byte at stubSize, so rel32 = stubSize - (leaCodeBasePos + 7)
    let leaRel32 = stubSize - (leaCodeBasePos + 7)
    stubBytes.[leaCodeBasePos + 3] <- byte (leaRel32 &&& 0xFF)
    stubBytes.[leaCodeBasePos + 4] <- byte ((leaRel32 >>> 8) &&& 0xFF)
    stubBytes.[leaCodeBasePos + 5] <- byte ((leaRel32 >>> 16) &&& 0xFF)
    stubBytes.[leaCodeBasePos + 6] <- byte ((leaRel32 >>> 24) &&& 0xFF)

    // Patch call rel32: target is right after stub
    let callRel32 = stubSize - (callPos + 5)
    stubBytes.[callPos + 1] <- byte (callRel32 &&& 0xFF)
    stubBytes.[callPos + 2] <- byte ((callRel32 >>> 8) &&& 0xFF)
    stubBytes.[callPos + 3] <- byte ((callRel32 >>> 16) &&& 0xFF)
    stubBytes.[callPos + 4] <- byte ((callRel32 >>> 24) &&& 0xFF)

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
