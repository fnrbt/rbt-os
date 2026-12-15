[<AutoOpen>]
module Vmx

// ============================================================================
// Hypervisor — supports both Intel VMX and AMD SVM
// Provides: VMXON/VMRUN, EPT/NPT, VM-exit handler, MMIO logger
// ============================================================================

// --- Hypervisor type: 0=none, 1=Intel VMX, 2=AMD SVM ---
let mutable hvType = 0
let mutable hvEnabled = 0
let mutable hvExitCount = 0

// Guest GPR save area — VMRUN only saves RAX to VMCB, other regs must be saved manually
// Layout: 16 × 8 bytes = 128 bytes: RAX,RCX,RDX,RBX,RSP,RBP,RSI,RDI,R8..R15
// Our VMRUN codegen saves host callee-saved regs and restores them after.
// But guest RCX,RDX,RSI,RDI,R8-R11 (caller-saved) are clobbered.
// We save them HERE before VMRUN restores host regs, so exit handlers can read them.
let mutable hvGuestRegs = 0  // pointer to 128-byte save area

// ============================================================================
// VMCS field encodings (Intel VMX)
// ============================================================================

let GUEST_CS_SEL       = 0x0802
let GUEST_SS_SEL       = 0x0804
let GUEST_DS_SEL       = 0x0806
let GUEST_ES_SEL       = 0x0800
let GUEST_FS_SEL       = 0x0808
let GUEST_GS_SEL       = 0x080A
let GUEST_TR_SEL       = 0x080E
let GUEST_LDTR_SEL     = 0x080C
let HOST_CS_SEL        = 0x0C02
let HOST_SS_SEL        = 0x0C04
let HOST_DS_SEL        = 0x0C06
let HOST_ES_SEL        = 0x0C00
let HOST_FS_SEL        = 0x0C08
let HOST_GS_SEL        = 0x0C0A
let HOST_TR_SEL        = 0x0C0C
let PIN_BASED_EXEC     = 0x4000
let PROC_BASED_EXEC    = 0x4002
let VM_EXIT_CONTROLS   = 0x400C
let VM_ENTRY_CONTROLS  = 0x4012
let PROC_BASED_EXEC2   = 0x401E
let VM_EXIT_REASON     = 0x4402
let VM_EXIT_INSTR_LEN  = 0x440C
let VM_INSTR_ERROR     = 0x4400
let GUEST_CS_LIMIT     = 0x4802
let GUEST_SS_LIMIT     = 0x4804
let GUEST_DS_LIMIT     = 0x4806
let GUEST_ES_LIMIT     = 0x4800
let GUEST_FS_LIMIT     = 0x4808
let GUEST_GS_LIMIT     = 0x480A
let GUEST_TR_LIMIT     = 0x480E
let GUEST_LDTR_LIMIT   = 0x480C
let GUEST_GDTR_LIMIT   = 0x4810
let GUEST_IDTR_LIMIT   = 0x4812
let GUEST_CS_ACCESS    = 0x4816
let GUEST_SS_ACCESS    = 0x4818
let GUEST_DS_ACCESS    = 0x481A
let GUEST_ES_ACCESS    = 0x4814
let GUEST_FS_ACCESS    = 0x481C
let GUEST_GS_ACCESS    = 0x481E
let GUEST_TR_ACCESS    = 0x4822
let GUEST_LDTR_ACCESS  = 0x4820
let GUEST_ACTIVITY     = 0x4826
let GUEST_INTERRUPTIBILITY = 0x4824
let GUEST_SYSENTER_CS  = 0x482A
let VMCS_EPTP          = 0x201A
let MSR_BITMAP_ADDR    = 0x2004
let GUEST_VMCS_LINK    = 0x2800
let GUEST_IA32_EFER_   = 0x2806
let HOST_IA32_EFER_    = 0x2C02
let CR0_GUEST_HOST_MASK = 0x6000
let CR4_GUEST_HOST_MASK = 0x6002
let CR0_READ_SHADOW     = 0x6004
let CR4_READ_SHADOW     = 0x6006
let VMCS_GUEST_CR0     = 0x6800
let VMCS_GUEST_CR3     = 0x6802
let VMCS_GUEST_CR4     = 0x6804
let GUEST_CS_BASE      = 0x6808
let GUEST_SS_BASE      = 0x680A
let GUEST_DS_BASE      = 0x680C
let GUEST_ES_BASE      = 0x6806
let GUEST_FS_BASE      = 0x680E
let GUEST_GS_BASE      = 0x6810
let GUEST_TR_BASE      = 0x6814
let GUEST_LDTR_BASE    = 0x6812
let GUEST_GDTR_BASE    = 0x6816
let GUEST_IDTR_BASE    = 0x6818
let GUEST_DR7          = 0x681A
let VMCS_GUEST_RSP     = 0x681C
let VMCS_GUEST_RIP     = 0x681E
let VMCS_GUEST_RFLAGS  = 0x6820
let GUEST_SYSENTER_ESP = 0x6824
let GUEST_SYSENTER_EIP = 0x6826
let HOST_CR0           = 0x6C00
let HOST_CR3           = 0x6C02
let HOST_CR4           = 0x6C04
let HOST_FS_BASE       = 0x6C06
let HOST_GS_BASE       = 0x6C08
let HOST_TR_BASE       = 0x6C0A
let HOST_GDTR_BASE     = 0x6C0C
let HOST_IDTR_BASE     = 0x6C0E
let HOST_SYSENTER_ESP  = 0x6C10
let HOST_SYSENTER_EIP  = 0x6C12
let HOST_RSP           = 0x6C14
let HOST_RIP           = 0x6C16
let VMCS_GUEST_PHYS    = 0x2400
let VMCS_EXIT_QUAL     = 0x6400

// ============================================================================
// VMCB offsets (AMD SVM)
// ============================================================================

// Control area
let VMCB_CR_INTERCEPTS    = 0x000
let VMCB_DR_INTERCEPTS    = 0x004
let VMCB_EXC_INTERCEPTS   = 0x008
let VMCB_MISC1_INTERCEPTS = 0x00C
let VMCB_MISC2_INTERCEPTS = 0x010
let VMCB_IOPM_BASE        = 0x040
let VMCB_MSRPM_BASE       = 0x048
let VMCB_GUEST_ASID       = 0x058
let VMCB_TLB_CONTROL      = 0x05C
let VMCB_EXITCODE         = 0x070
let VMCB_EXITINFO1        = 0x078
let VMCB_EXITINFO2        = 0x080
let VMCB_NP_ENABLE        = 0x090
let VMCB_NCR3             = 0x0B0
let VMCB_CLEAN            = 0x0C0
let VMCB_NRIP             = 0x0C8

// State save area (segment: selector[2]+attrib[2]+limit[4]+base[8] = 16 bytes each)
let VMCB_ES   = 0x400
let VMCB_CS   = 0x410
let VMCB_SS   = 0x420
let VMCB_DS   = 0x430
let VMCB_FS   = 0x440
let VMCB_GS   = 0x450
let VMCB_GDTR = 0x460
let VMCB_LDTR = 0x470
let VMCB_IDTR = 0x480
let VMCB_TR   = 0x490
let VMCB_EFER = 0x4D0
let VMCB_CR4  = 0x548
let VMCB_CR3  = 0x550
let VMCB_CR0  = 0x558
let VMCB_DR7  = 0x560
let VMCB_DR6  = 0x568
let VMCB_RFLAGS = 0x570
let VMCB_RIP  = 0x578
let VMCB_RSP  = 0x5D8
let VMCB_RAX  = 0x5F8

// SVM exit codes
let SVM_EXIT_CR0_READ  = 0x000
let SVM_EXIT_CPUID     = 0x072
let SVM_EXIT_HLT       = 0x078
let SVM_EXIT_IOIO      = 0x07B
let SVM_EXIT_MSR       = 0x07C
let SVM_EXIT_VMMCALL   = 0x081
let SVM_EXIT_NPF       = 0x400

// SVM intercept bit positions (MISC1 at offset 0x0C)
let SVM_INTERCEPT_HLT   = 1 <<< 24
let SVM_INTERCEPT_CPUID  = 1 <<< 18
let SVM_INTERCEPT_IOIO   = 1 <<< 27
let SVM_INTERCEPT_MSR    = 1 <<< 28
// MISC2 at offset 0x10
let SVM_INTERCEPT_VMRUN   = 1 <<< 0
let SVM_INTERCEPT_VMMCALL = 1 <<< 1

// MSR numbers
let IA32_VMX_BASIC         = 0x480
let IA32_VMX_PINBASED_CTLS = 0x481
let IA32_VMX_PROCBASED_CTLS = 0x482
let IA32_VMX_EXIT_CTLS     = 0x483
let IA32_VMX_ENTRY_CTLS    = 0x484
let IA32_VMX_PROCBASED_CTLS2 = 0x48B
let IA32_VMX_CR0_FIXED0    = 0x486
let IA32_VMX_CR0_FIXED1    = 0x487
let IA32_VMX_CR4_FIXED0    = 0x488
let IA32_VMX_CR4_FIXED1    = 0x489
let IA32_EFER              = 0xC0000080
let IA32_FEATURE_CONTROL   = 0x3A
let MSR_VM_CR              = 0xC0010114
let MSR_VM_HSAVE_PA        = 0xC0010117

// ============================================================================
// MMIO log
// ============================================================================

let mutable hvTimerActive = 0
let mutable hvTimerVector = 0x20

// ============================================================================
// Virtio-MMIO block device emulation
// ============================================================================

let VMMIO_ADDR = 0x40000000  // physical address of virtio-mmio device (1GB, < 2^31)
let VMMIO_IRQ  = 5

// Device state
let mutable vmmioStatus     = 0     // device status register
let mutable vmmioFeaturesSel = 0    // which feature word guest is reading
let mutable vmmioDriverFeatures = 0
let mutable vmmioQueueSel   = 0     // selected queue index
let mutable vmmioQueueNum   = 0     // queue size set by guest
let mutable vmmioQueueReady = 0
let mutable vmmioQueueDescLo = 0    // descriptor table physical address
let mutable vmmioQueueDescHi = 0
let mutable vmmioQueueDriverLo = 0  // available ring physical address
let mutable vmmioQueueDriverHi = 0
let mutable vmmioQueueDeviceLo = 0  // used ring physical address
let mutable vmmioQueueDeviceHi = 0
let mutable vmmioIntStatus  = 0

// RAM disk backing store
let mutable ramdiskBase     = 0     // physical address of RAM disk data
let ramdiskSectors          = 8192 // 4MB disk

// Virtio-MMIO register read
let vmmioRead (regOff: int) : int =
    if regOff = 0x000 then 0x74726976     // MagicValue "virt"
    elif regOff = 0x004 then 2             // Version 2 (modern)
    elif regOff = 0x008 then 2             // DeviceID = 2 (block)
    elif regOff = 0x00C then 0x554D4551   // VendorID "QEMU" (standard)
    elif regOff = 0x010 then               // DeviceFeatures
        if vmmioFeaturesSel = 0 then 0     // no special features
        elif vmmioFeaturesSel = 1 then 1   // VIRTIO_F_VERSION_1 (bit 32 = word1 bit0)
        else 0
    elif regOff = 0x034 then 128           // QueueNumMax
    elif regOff = 0x044 then vmmioQueueReady
    elif regOff = 0x060 then vmmioIntStatus // InterruptStatus
    elif regOff = 0x0FC then 0              // ConfigGeneration
    // Device-specific config: virtio_blk_config at 0x100+
    elif regOff = 0x100 then ramdiskSectors &&& 0xFFFFFFFF  // capacity low (in 512-byte sectors)
    elif regOff = 0x104 then 0              // capacity high
    else 0

// Process a virtio-blk request from the virtqueue
let vmmioProcessQueue () =
    if vmmioQueueReady = 0 || vmmioQueueNum = 0 then ()
    else
    let descBase = vmmioQueueDescLo   // descriptor table (identity mapped via NPT)
    let availBase = vmmioQueueDriverLo // available ring
    let usedBase = vmmioQueueDeviceLo  // used ring

    // Available ring: [flags:u16][idx:u16][ring:u16*queueNum]
    let availIdx = ptrRead16 (availBase + 2) &&& 0xFFFF
    // We track our own last-seen index
    let mutable lastUsed = ptrRead16 (usedBase + 2) &&& 0xFFFF

    // Process all available entries
    let mutable ai = lastUsed
    while ai <> availIdx do
        let ringEntry = ptrRead16 (availBase + 4 + (ai &&& (vmmioQueueNum - 1)) * 2) &&& 0xFFFF
        // Follow the descriptor chain
        // Descriptor: [addr:u64][len:u32][flags:u16][next:u16] = 16 bytes
        let descOff = descBase + ringEntry * 16
        let hdrAddr = ptrRead64 descOff
        let hdrLen  = ptrRead32 (descOff + 8)
        let hdrFlags = ptrRead16 (descOff + 12)
        let hdrNext = ptrRead16 (descOff + 14)

        // Parse virtio_blk_req header: type(4) + reserved(4) + sector(8)
        let reqType = ptrRead32 hdrAddr
        let reqSector = ptrRead64 (hdrAddr + 8)

        // Second descriptor: data buffer
        let dataDescOff = descBase + (hdrNext &&& 0xFFFF) * 16
        let dataAddr = ptrRead64 dataDescOff
        let dataLen  = ptrRead32 (dataDescOff + 8)
        let dataFlags = ptrRead16 (dataDescOff + 12)
        let dataNext = ptrRead16 (dataDescOff + 14)

        // Third descriptor: status byte
        let statDescOff = descBase + (dataNext &&& 0xFFFF) * 16
        let statAddr = ptrRead64 statDescOff

        // Process request
        let status =
            if reqType = 0 then
                // READ: copy from ramdisk to data buffer
                let srcOff = reqSector * 512
                if srcOff + dataLen > ramdiskSectors * 512 then 1  // IOERR
                else
                    let mutable bi = 0
                    while bi < dataLen do
                        ptrWrite8 (dataAddr + bi) (ptrRead8 (ramdiskBase + srcOff + bi))
                        bi <- bi + 1
                    0  // OK
            elif reqType = 1 then
                // WRITE: copy from data buffer to ramdisk
                let dstOff = reqSector * 512
                if dstOff + dataLen > ramdiskSectors * 512 then 1
                else
                    let mutable bi = 0
                    while bi < dataLen do
                        ptrWrite8 (ramdiskBase + dstOff + bi) (ptrRead8 (dataAddr + bi))
                        bi <- bi + 1
                    0
            elif reqType = 4 then 0  // GET_ID: return OK
            else 2  // UNSUPP

        // Write status byte
        ptrWrite8 statAddr status

        // Add to used ring: [id:u32][len:u32]
        let usedIdx = lastUsed &&& (vmmioQueueNum - 1)
        ptrWrite32 (usedBase + 4 + usedIdx * 8) ringEntry
        ptrWrite32 (usedBase + 4 + usedIdx * 8 + 4) 1  // written length
        lastUsed <- lastUsed + 1

        ai <- ai + 1

    // Update used ring index
    ptrWrite16 (usedBase + 2) lastUsed
    // Set interrupt status (used buffer notification)
    vmmioIntStatus <- vmmioIntStatus ||| 1

// Virtio-MMIO register write
let vmmioWrite (regOff: int) (value: int) =
    if regOff = 0x014 then vmmioFeaturesSel <- value
    elif regOff = 0x020 then vmmioDriverFeatures <- value
    elif regOff = 0x024 then ()  // DriverFeaturesSel
    elif regOff = 0x030 then vmmioQueueSel <- value
    elif regOff = 0x038 then vmmioQueueNum <- value
    elif regOff = 0x044 then vmmioQueueReady <- value
    elif regOff = 0x050 then vmmioProcessQueue ()
    elif regOff = 0x064 then vmmioIntStatus <- vmmioIntStatus &&& ~~~value
    elif regOff = 0x070 then
        if value = 0 then vmmioStatus <- 0; vmmioQueueReady <- 0
        else vmmioStatus <- value
    elif regOff = 0x080 then vmmioQueueDescLo <- value
    elif regOff = 0x084 then vmmioQueueDescHi <- value
    elif regOff = 0x090 then vmmioQueueDriverLo <- value
    elif regOff = 0x094 then vmmioQueueDriverHi <- value
    elif regOff = 0x0A0 then vmmioQueueDeviceLo <- value
    elif regOff = 0x0A4 then vmmioQueueDeviceHi <- value
    else ()

let mutable mmioLogBuf = 0
let mutable mmioLogIdx = 0
let mmioLogSize        = 4096  // entries, each 32 bytes

let mmioLogEntry (addr: int) (value: int) (size: int) (isWrite: int) (rip: int) =
    if mmioLogBuf <> 0 then
        let idx = mmioLogIdx &&& (mmioLogSize - 1)
        let off = mmioLogBuf + idx * 32
        ptrWrite64 off addr
        ptrWrite64 (off + 8) value
        ptrWrite32 (off + 16) size
        ptrWrite32 (off + 20) isWrite
        ptrWrite64 (off + 24) rip
        mmioLogIdx <- mmioLogIdx + 1

let hvDumpLog (maxEntries: int) =
    let count = if mmioLogIdx < maxEntries then mmioLogIdx else maxEntries
    putS "[HV] MMIO log ("
    putd mmioLogIdx
    putS " total):\n"
    let mutable i = 0
    while i < count do
        let off = mmioLogBuf + i * 32
        let addr = ptrRead64 off
        let value = ptrRead64 (off + 8)
        let isW = ptrRead32 (off + 20)
        if isW = 1 then putS "  W " else putS "  R "
        putx32 addr
        putS "="
        putx32 value
        nl ()
        i <- i + 1

// ============================================================================
// Nested page tables (shared between EPT and NPT — same format)
// ============================================================================

let mutable nptRoot = 0  // PML4 physical address

let nptAllocPage () =
    let p = pageAlloc ()
    if p <> 0 then memzero p 4096
    p

// Identity-map first 4GB using 2MB large pages
let nptInit () =
    nptRoot <- nptAllocPage ()
    if nptRoot = 0 then
        putS "[HV] NPT alloc fail\n"
    else
    let pdpt = nptAllocPage ()
    // For Intel EPT: entry = phys | 7 (RWX)
    // For AMD NPT: entry = phys | 7 (P+RW+US) — same bits work
    ptrWrite64 nptRoot (pdpt ||| 7)
    let mutable gi = 0
    while gi < 4 do
        let pd = nptAllocPage ()
        ptrWrite64 (pdpt + gi * 8) (pd ||| 7)
        let mutable pdi = 0
        while pdi < 512 do
            let phys = (gi * 512 + pdi) * 0x200000
            // Large page: bit 7, WB cache (EPT: bits[5:3]=6), RWX/Present+RW+US
            let entry =
                if hvType = 1 then
                    phys ||| (1 <<< 7) ||| (6 <<< 3) ||| 7  // EPT format
                else
                    phys ||| (1 <<< 7) ||| 7  // NPT format (standard paging)
            ptrWrite64 (pd + pdi * 8) entry
            pdi <- pdi + 1
        gi <- gi + 1
    putS "[HV] NPT 4GB mapped\n"

// Split 2MB large page into 4KB pages and clear permissions on target
let nptTrapPage (gpa: int) =
    if nptRoot = 0 then ()
    else
    let pml4i = (gpa >>> 39) &&& 0x1FF
    let pdpti = (gpa >>> 30) &&& 0x1FF
    let pdi   = (gpa >>> 21) &&& 0x1FF
    let pti   = (gpa >>> 12) &&& 0x1FF
    putS "[NPT] gpa="
    putx32 gpa
    putS " idx="
    putd pml4i; putc 46; putd pdpti; putc 46; putd pdi; putc 46; putd pti
    let pml4e = ptrRead64 (nptRoot + pml4i * 8)
    let pdpt  = pml4e &&& ~~~0xFFF
    let pdpte = ptrRead64 (pdpt + pdpti * 8)
    let pd    = pdpte &&& ~~~0xFFF
    let pde   = ptrRead64 (pd + pdi * 8)
    putS " pde="
    putx32 pde
    nl ()
    if pde &&& (1 <<< 7) <> 0 then
        let pt = nptAllocPage ()
        if pt <> 0 then
            let basePhys = pde &&& ~~~0x1FFFFF
            let mutable i = 0
            while i < 512 do
                let pagePhys = basePhys + i * 4096
                let entry =
                    if hvType = 1 then pagePhys ||| (6 <<< 3) ||| 7
                    else pagePhys ||| 7
                ptrWrite64 (pt + i * 8) entry
                i <- i + 1
            ptrWrite64 (pd + pdi * 8) (pt ||| 7)
            ptrWrite64 (pt + pti * 8) ((ptrRead64 (pt + pti * 8)) &&& ~~~7)
    else
        let pt = pde &&& ~~~0xFFF
        ptrWrite64 (pt + pti * 8) ((ptrRead64 (pt + pti * 8)) &&& ~~~7)

let nptTrapRange (base_: int) (size: int) =
    let mutable off = 0
    while off < size do
        nptTrapPage (base_ + off)
        off <- off + 4096
    putS "[HV] Trapped "
    putx32 base_
    putS ".."
    putx32 (base_ + size)
    nl ()

// ============================================================================
// Simple x86 instruction decoder (for MMIO emulation)
// ============================================================================

// Returns packed: regIdx | (accSize << 8) | (isWrite << 16) | (instrLen << 24)
// Returns -1 on failure
let hvDecodeInsn (rip: int) : int =
    let mutable pos = 0
    let mutable rexW = 0
    let mutable rexR = 0
    let mutable rexB = 0
    let mutable opSize = 4

    // Parse prefixes
    let mutable scanning = 1
    while scanning = 1 do
        let b = ptrRead8 (rip + pos)
        if b >= 0x40 && b <= 0x4F then
            rexW <- (b >>> 3) &&& 1
            rexR <- (b >>> 2) &&& 1
            rexB <- b &&& 1
            if rexW = 1 then opSize <- 8
            pos <- pos + 1
        elif b = 0x66 then
            opSize <- 2
            pos <- pos + 1
        elif b = 0xF2 || b = 0xF3 || b = 0xF0 then
            pos <- pos + 1
        else scanning <- 0

    let opcode = ptrRead8 (rip + pos)
    pos <- pos + 1
    let modrm = ptrRead8 (rip + pos)
    let md = (modrm >>> 6) &&& 3
    let regField = ((modrm >>> 3) &&& 7) ||| (rexR <<< 3)
    pos <- pos + 1

    // Skip SIB
    if md <> 3 && (modrm &&& 7) = 4 then pos <- pos + 1
    // Skip displacement
    if md = 1 then pos <- pos + 1
    elif md = 2 then pos <- pos + 4
    elif md = 0 && (modrm &&& 7) = 5 then pos <- pos + 4

    if opcode = 0x89 then
        regField ||| (opSize <<< 8) ||| (1 <<< 16) ||| (pos <<< 24)
    elif opcode = 0x8B then
        regField ||| (opSize <<< 8) ||| (pos <<< 24)
    elif opcode = 0xC7 then
        pos <- pos + 4  // skip imm32
        16 ||| (opSize <<< 8) ||| (1 <<< 16) ||| (pos <<< 24)
    else -1

// ============================================================================
// Intel VMX path
// ============================================================================

let mutable vmxonRegion = 0
let mutable vmcsRegion  = 0

let vmxAdjust (value: int) (msr: int) : int =
    let lo = msr &&& 0xFFFFFFFF
    let hi = (msr >>> 32) &&& 0xFFFFFFFF
    (value ||| lo) &&& hi

let vmxInitIntel () =
    let featCtl = cpuReadMsr IA32_FEATURE_CONTROL
    if featCtl &&& 1 = 1 && (featCtl >>> 2) &&& 1 = 0 then
        putS "[HV] VMX locked out\n"
    else

    if featCtl &&& 1 = 0 then
        cpuWriteMsr IA32_FEATURE_CONTROL (featCtl ||| 5)

    let vmxBasic = cpuReadMsr IA32_VMX_BASIC
    let revId = vmxBasic &&& 0x7FFFFFFF
    putS "[HV] VMX rev="
    putx32 revId
    nl ()

    let cr4 = cpuReadCr4 ()
    cpuWriteCr4 (cr4 ||| (1 <<< 13))

    let cr0f0 = cpuReadMsr IA32_VMX_CR0_FIXED0
    let cr0f1 = cpuReadMsr IA32_VMX_CR0_FIXED1
    let cr0 = cpuReadCr0 ()
    cpuWriteCr0 ((cr0 ||| cr0f0) &&& cr0f1)

    let cr4f0 = cpuReadMsr IA32_VMX_CR4_FIXED0
    let cr4f1 = cpuReadMsr IA32_VMX_CR4_FIXED1
    let cr4v = cpuReadCr4 ()
    cpuWriteCr4 ((cr4v ||| cr4f0) &&& cr4f1)

    vmxonRegion <- pageAlloc ()
    if vmxonRegion = 0 then putS "[HV] VMXON alloc fail\n"
    else
    memzero vmxonRegion 4096
    ptrWrite32 vmxonRegion revId
    let rc = cpuVmxon vmxonRegion
    if rc <> 0 then
        putS "[HV] VMXON fail\n"
    else
    vmcsRegion <- pageAlloc ()
    if vmcsRegion = 0 then putS "[HV] VMCS alloc fail\n"
    else
    memzero vmcsRegion 4096
    ptrWrite32 vmcsRegion revId
    let _ = cpuVmclear vmcsRegion
    let _ = cpuVmptrld vmcsRegion
    hvEnabled <- 1
    putS "[HV] VMX OK\n"

// ============================================================================
// AMD SVM path
// ============================================================================

let mutable svmVmcb     = 0
let mutable svmHsaveArea = 0

let svmInitAmd () =
    // Check VM_CR.SVMDIS
    let vmcr = cpuReadMsr MSR_VM_CR
    if vmcr &&& (1 <<< 4) <> 0 then
        putS "[HV] SVM disabled in BIOS\n"
    else

    // Enable EFER.SVME (bit 12)
    let efer = cpuReadMsr IA32_EFER
    cpuWriteMsr IA32_EFER (efer ||| (1 <<< 12))
    putS "[HV] EFER.SVME set\n"

    // Allocate host save area
    svmHsaveArea <- pageAlloc ()
    if svmHsaveArea = 0 then
        putS "[HV] HSAVE alloc fail\n"
    else
    memzero svmHsaveArea 4096
    cpuWriteMsr MSR_VM_HSAVE_PA svmHsaveArea

    // Allocate VMCB
    svmVmcb <- pageAlloc ()
    if svmVmcb = 0 then
        putS "[HV] VMCB alloc fail\n"
    else
    memzero svmVmcb 4096
    hvEnabled <- 1
    putS "[HV] SVM OK vmcb="
    putx32 svmVmcb
    nl ()

// ============================================================================
// Unified hypervisor init
// ============================================================================

let hvInit () =
    // Check Intel VMX: CPUID.1:ECX bit 5
    let ecx1 = cpuCpuid 1
    if ecx1 &&& (1 <<< 5) <> 0 then
        hvType <- 1
        putS "[HV] Intel VMX detected\n"
        vmxInitIntel ()
    else
        // Check AMD SVM: CPUID.8000_0001:ECX bit 2
        let ecx2 = cpuCpuid 0x80000001
        if ecx2 &&& (1 <<< 2) <> 0 then
            hvType <- 2
            putS "[HV] AMD SVM detected\n"
            svmInitAmd ()
        else
            putS "[HV] No hardware virtualization\n"

    if hvEnabled = 1 then
        nptInit ()
        // Guest GPR save area (16 x 8 bytes), passed to cpuVmrunRegs directly
        // (no more page-0 pointer at 0xE00).
        hvGuestRegs <- pageAlloc ()
        if hvGuestRegs <> 0 then
            memzero hvGuestRegs 4096
            putS "[HV] Guest regs @"
            putx32 hvGuestRegs
            nl ()
        // Allocate MMIO log
        let logPages = (mmioLogSize * 32 + 4095) / 4096
        mmioLogBuf <- pageAllocContiguous logPages
        if mmioLogBuf <> 0 then
            memzero mmioLogBuf (logPages * 4096)
            putS "[HV] Log ready\n"

// ============================================================================
// VMCB helpers for AMD SVM
// ============================================================================

let svmSetSeg (segOff: int) (sel: int) (attrib: int) (limit: int) (baseAddr: int) =
    ptrWrite16 (svmVmcb + segOff) sel
    ptrWrite16 (svmVmcb + segOff + 2) attrib
    ptrWrite32 (svmVmcb + segOff + 4) limit
    ptrWrite64 (svmVmcb + segOff + 8) baseAddr

// ============================================================================
// SVM VM-exit loop
// ============================================================================

// Read/write guest GPR by index (0=RAX from VMCB, 1=RCX..15=R15 from save area)
let hvGetGuestReg (v: int) (idx: int) : int =
    if idx = 0 then ptrRead64 (v + VMCB_RAX)
    else ptrRead64 (hvGuestRegs + idx * 8)

let hvSetGuestReg (v: int) (idx: int) (value: int) =
    if idx = 0 then ptrWrite64 (v + VMCB_RAX) value
    else ptrWrite64 (hvGuestRegs + idx * 8) value

let svmHandleExit (v: int) : int =
    let exitCode = ptrRead64 (v + VMCB_EXITCODE)
    hvExitCount <- hvExitCount + 1

    if exitCode = SVM_EXIT_HLT then
        // Don't stop on HLT — inject timer tick to wake guest
        0  // continue

    elif exitCode = SVM_EXIT_CPUID then
        // Execute CPUID on host and return all 4 results
        let leaf = ptrRead64 (v + VMCB_RAX) &&& 0xFFFFFFFF
        // CPUID returns all results in physical registers — just let it execute
        // We need to advance RIP past the CPUID (2 bytes)
        // For passthrough: execute CPUID with guest's leaf, capture all results
        // Our cpuCpuid intrinsic only returns ECX, so provide partial results
        let ecx = cpuCpuid leaf
        ptrWrite64 (v + VMCB_RAX) 0     // EAX (TODO: pass through)
        hvSetGuestReg v 3 0              // EBX
        hvSetGuestReg v 1 ecx            // ECX
        hvSetGuestReg v 2 0              // EDX
        ptrWrite64 (v + VMCB_RIP) (ptrRead64 (v + VMCB_RIP) + 2)
        // Inject timer tick on every 100th CPUID
        if hvExitCount &&& 0x3F = 0 && hvExitCount > 64 then
            ptrWrite32 (v + 0x0A8) ((1 <<< 31) ||| 0xEC)
        0

    elif exitCode = SVM_EXIT_IOIO then
        // I/O intercept — exitinfo1 has port/direction/size info
        let info1 = ptrRead64 (v + VMCB_EXITINFO1)
        let isIn = (info1 >>> 0) &&& 1     // bit 0: 1=IN, 0=OUT
        let port = (info1 >>> 16) &&& 0xFFFF
        let sz = if info1 &&& (1 <<< 4) <> 0 then 1
                 elif info1 &&& (1 <<< 5) <> 0 then 2
                 else 4
        let guestRax = ptrRead64 (v + VMCB_RAX)

        if isIn = 0 then
            // OUT — guest writing to port
            if port = 0x3F8 then
                // COM1 serial — forward to host serial
                putc (guestRax &&& 0xFF)
            // else: silently drop other port writes
        else
            // IN — guest reading from port
            if port = 0x3F8 then
                ptrWrite64 (v + VMCB_RAX) 0  // no data available
            elif port = 0x3FD then
                // Line status register: transmitter empty + THR empty
                ptrWrite64 (v + VMCB_RAX) 0x60
            else
                ptrWrite64 (v + VMCB_RAX) 0xFF  // default: all bits set

        // Advance RIP
        let nrip = ptrRead64 (v + VMCB_NRIP)
        if nrip <> 0 then
            ptrWrite64 (v + VMCB_RIP) nrip
        else
            // Estimate instruction length (IN/OUT are 1-2 bytes)
            ptrWrite64 (v + VMCB_RIP) (ptrRead64 (v + VMCB_RIP) + 2)
        0  // continue

    elif exitCode = SVM_EXIT_NPF then
        let gpa = ptrRead64 (v + VMCB_EXITINFO2)
        putS "[HV] NPF @"
        putx32 gpa
        putS " rip="
        putx32 (ptrRead64 (v + VMCB_RIP))
        nl ()
        // Check if this is virtio-mmio device
        if gpa >= VMMIO_ADDR && gpa < VMMIO_ADDR + 0x1000 then
            let regOff = (gpa - VMMIO_ADDR) &&& 0xFFF
            let errCode = ptrRead64 (v + VMCB_EXITINFO1)
            let isWrite = (errCode >>> 1) &&& 1
            let guestRip = ptrRead64 (v + VMCB_RIP)
            let decoded = hvDecodeInsn guestRip
            if decoded >= 0 then
                let regIdx  = decoded &&& 0xFF
                let iLen    = (decoded >>> 24) &&& 0xFF
                if isWrite = 1 then
                    let value = hvGetGuestReg v regIdx
                    vmmioWrite regOff value
                else
                    let value = vmmioRead regOff
                    hvSetGuestReg v regIdx value
                ptrWrite64 (v + VMCB_RIP) (guestRip + iLen)
                0
            else
                putS "[HV] vmmio decode fail @"
                putx32 (ptrRead64 (v + VMCB_RIP))
                nl ()
                1
        // Check if this is LAPIC MMIO (0xFEE00000-0xFEE00FFF)
        else
        if gpa >= 0xFEE00000 && gpa < 0xFEE01000 then
            let regOff = (gpa - 0xFEE00000) &&& 0xFFF
            let errCode = ptrRead64 (v + VMCB_EXITINFO1)
            let isWrite = (errCode >>> 1) &&& 1
            let guestRip = ptrRead64 (v + VMCB_RIP)
            // Decode instruction to get register and size
            let decoded = hvDecodeInsn guestRip
            if decoded >= 0 then
                let regIdx  = decoded &&& 0xFF
                let accSize = (decoded >>> 8) &&& 0xFF
                let iLen    = (decoded >>> 24) &&& 0xFF
                if isWrite = 1 then
                    let value = hvGetGuestReg v regIdx
                    // Handle LAPIC writes
                    if regOff = 0x0B0 then ()  // EOI — ignore
                    elif regOff = 0x0F0 then ()  // SVR — ignore (keep host value)
                    elif regOff = 0x320 then
                        // LVT Timer — extract vector
                        hvTimerVector <- value &&& 0xFF
                    elif regOff = 0x380 then
                        // Timer initial count — start/stop periodic injection
                        if value > 0 then
                            hvTimerActive <- 1
                        else
                            hvTimerActive <- 0
                    else ()  // other LAPIC writes: silently drop
                else
                    // Handle LAPIC reads
                    let value =
                        if regOff = 0x020 then 0          // LAPIC ID = 0
                        elif regOff = 0x030 then 0x50014  // Version: integrated APIC
                        elif regOff = 0x0F0 then 0x1FF    // SVR: enabled
                        elif regOff = 0x390 then 0         // Current count = 0
                        else 0
                    hvSetGuestReg v regIdx value
                ptrWrite64 (v + VMCB_RIP) (guestRip + iLen)
                0  // continue
            else
                putS "[HV] LAPIC decode fail @"
                putx32 (ptrRead64 (v + VMCB_RIP))
                nl ()
                1  // stop
        else
        let gpa = ptrRead64 (v + VMCB_EXITINFO2)
        let errCode = ptrRead64 (v + VMCB_EXITINFO1)
        let guestRip = ptrRead64 (v + VMCB_RIP)
        let isWrite = (errCode >>> 1) &&& 1

        // Decode instruction at guest RIP
        let decoded = hvDecodeInsn guestRip
        if decoded = -1 then
            putS "[HV] NPF decode fail @"
            putx32 guestRip
            putS " gpa="
            putx32 gpa
            nl ()
            1  // stop
        else
        let regIdx  = decoded &&& 0xFF
        let accSize = (decoded >>> 8) &&& 0xFF
        let iLen    = (decoded >>> 24) &&& 0xFF

        if isWrite = 1 then
            // Get value from guest register (look up in VMCB save area)
            // Register mapping: 0=RAX is at VMCB_RAX, others need offset table
            let value =
                if regIdx = 0 then ptrRead64 (v + VMCB_RAX)
                else 0  // TODO: map other regs
            mmioLogEntry gpa value accSize 1 guestRip
            if accSize = 1 then ptrWrite8 gpa value
            elif accSize = 2 then ptrWrite16 gpa value
            elif accSize = 4 then ptrWrite32 gpa value
            else ptrWrite64 gpa value
        else
            let value =
                if accSize = 1 then ptrRead8 gpa
                elif accSize = 2 then ptrRead16 gpa
                elif accSize = 4 then ptrRead32 gpa
                else ptrRead64 gpa
            mmioLogEntry gpa value accSize 0 guestRip
            if regIdx = 0 then ptrWrite64 (v + VMCB_RAX) value
            // TODO: write to other guest regs

        ptrWrite64 (v + VMCB_RIP) (guestRip + iLen)
        0  // continue

    elif exitCode = SVM_EXIT_MSR then
        // MSR access — exitinfo1: 0=RDMSR, 1=WRMSR
        let info1 = ptrRead64 (v + VMCB_EXITINFO1)
        let msrNum = hvGetGuestReg v 1  // RCX (index 1) = MSR number

        if info1 = 0 then
            // RDMSR: pass through to host, return in EDX:EAX
            let msrVal = cpuReadMsr msrNum
            ptrWrite64 (v + VMCB_RAX) (msrVal &&& 0xFFFFFFFF)  // EAX = low 32
            hvSetGuestReg v 2 ((msrVal >>> 32) &&& 0xFFFFFFFF)  // EDX = high 32
        else
            // WRMSR: get value from EDX:EAX, write to host MSR
            let eax = ptrRead64 (v + VMCB_RAX) &&& 0xFFFFFFFF
            let edx = hvGetGuestReg v 2 &&& 0xFFFFFFFF
            let msrVal = (edx <<< 32) ||| eax
            cpuWriteMsr msrNum msrVal

        // RDMSR/WRMSR are 2 bytes (0F 32 / 0F 30)
        ptrWrite64 (v + VMCB_RIP) (ptrRead64 (v + VMCB_RIP) + 2)
        // Re-set TF for single-step tracing
        let rf = ptrRead64 (v + VMCB_RFLAGS)
        ptrWrite64 (v + VMCB_RFLAGS) (rf ||| (1 <<< 8))
        0

    elif exitCode = SVM_EXIT_VMMCALL then
        // VMMCALL is 3 bytes (0F 01 D9)
        ptrWrite64 (v + VMCB_RIP) (ptrRead64 (v + VMCB_RIP) + 3)
        0

    elif exitCode = 0x6E then
        // RDTSC intercept — pass through real TSC and inject timer periodically
        let tsc = cpuRdtsc ()
        ptrWrite64 (v + VMCB_RAX) (tsc &&& 0xFFFFFFFF)  // EAX = low 32
        hvSetGuestReg v 2 ((tsc >>> 32) &&& 0xFFFFFFFF)  // EDX = high 32
        // Advance past RDTSC (2 bytes: 0F 31)
        ptrWrite64 (v + VMCB_RIP) (ptrRead64 (v + VMCB_RIP) + 2)
        // Inject timer tick every 1000th RDTSC
        if hvExitCount &&& 0x3FF = 0 && hvExitCount > 0 then
            ptrWrite32 (v + 0x0A8) ((1 <<< 31) ||| 0xEC)
        0

    elif exitCode = 0x7F then
        // Shutdown (triple fault)
        putS "[HV] Triple fault @"
        putx32 (ptrRead64 (v + VMCB_RIP))
        nl ()
        1

    elif exitCode = 0x41 then
        // #DB (single-step) — log RIP and continue
        let rip = ptrRead64 (v + VMCB_RIP)
        if hvExitCount <= 200 then
            putS " @"
            putx32 rip
        // Re-set TF for next step
        let rflags = ptrRead64 (v + VMCB_RFLAGS)
        ptrWrite64 (v + VMCB_RFLAGS) (rflags ||| (1 <<< 8))
        if hvExitCount > 200 then
            putS "\n[HV] 200 steps, last="
            putx32 rip
            nl ()
            1  // stop after 50
        else 0

    elif exitCode >= 0x40 && exitCode <= 0x5F then
        let vec = exitCode - 0x40
        putS "[HV] #"
        putd vec
        putS " @"
        putx32 (ptrRead64 (v + VMCB_RIP))
        putS " err="
        putx32 (ptrRead64 (v + VMCB_EXITINFO1))
        putS " cr2="
        putx32 (ptrRead64 (v + 0x640))
        nl ()
        1

    else
        putS "[HV] Unhandled exit="
        putx32 exitCode
        putS " @"
        putx32 (ptrRead64 (v + VMCB_RIP))
        nl ()
        1  // stop

// SVM run loop: VMRUN → handle exit → repeat
let svmRunLoop (vmcbAddr: int) (maxExits: int) =
    let mutable stop = 0
    let mutable count = 0
    while stop = 0 && count < maxExits do
        // Timer injection handled in RDTSC exit handler
        cpuClgi ()
        cpuVmrunRegs vmcbAddr hvGuestRegs
        cpuStgi ()
        let exitCode = ptrRead64 (vmcbAddr + VMCB_EXITCODE)
        if exitCode <> SVM_EXIT_HLT && exitCode <> SVM_EXIT_IOIO then
            putS "[HV] exit="
            putx32 exitCode
            putS " rip="
            putx32 (ptrRead64 (vmcbAddr + VMCB_RIP))
            nl ()
        stop <- svmHandleExit vmcbAddr
        count <- count + 1
    if count >= maxExits then
        putS "[HV] Hit max exits="
        putd maxExits
        putS " last_exit="
        putx32 (ptrRead64 (vmcbAddr + VMCB_EXITCODE))
        nl ()
    else
        putS "[HV] Stopped after "
        putd count
        putS " exits\n"

// ============================================================================
// Configure and run guest
// ============================================================================

// Linux-guest test memory. It used to load vmlinux at FIXED physical 16MB
// (+ ramdisk at 32MB) and tell the guest (e820) that 1MB-256MB was its RAM,
// all behind an identity NPT: that is page-allocator memory, so it overwrote
// live kernel pages and the kernel triple-faulted once the scheduler ran.
// Now the guest gets a 2MB-aligned 64MB window from the page allocator;
// vmlinux goes at its start (startup_64 handles a physical load offset on a
// CONFIG_RELOCATABLE kernel, 2MB aligned), the ramdisk 16MB in, and e820
// lists only that window (+ low 640K, where boot params/cmdline live).
let mutable hvLinuxTest = 1
let hvGuestWinSize = 0x4000000          // 64MB guest RAM
let hvLinkBase = 0x1000000              // vmlinux link (load) address
let mutable hvGuestWin = 0

let hvAllocGuestWindow () : int =
    let raw = pageAllocContiguous ((hvGuestWinSize + 0x200000) / 4096)
    if raw = 0 then 0
    else (raw + 0x1FFFFF) &&& ~~~0x1FFFFF

// (Kept out of hvTestHlt: a 3-way || inline there made fsc die with
// "VReg ... is not in VRegLoc".)
let hvLinuxTestReady () : int =
    if vblkFound = 0 then 0
    elif hvLinuxTest = 0 then 0
    else 1

// Is there a vmlinux on the disk? Reads the first sector of .text (raw
// sector 2048 + 0x200000/512) and checks it is not all zero. Without an
// image the guest just executes zeros and never exits, hanging boot (that
// is what the stock os/disk.img, a blank FAT16 image, does).
let hvProbeLinuxImage () : int =
    let buf = pageAlloc ()
    if buf = 0 then 0
    else
        let rc = virtioBlkRead (2048 + 0x200000 / 512) buf
        let mutable nz = 0
        let mutable i = 0
        while i < 512 do
            if ptrRead8 (buf + i) <> 0 then nz <- 1
            i <- i + 1
        pageFree buf
        if rc = 1 && nz = 1 then 1 else 0

let hvTestHlt () =
    if hvEnabled = 0 then
        putS "[HV] Not enabled\n"
    else

    // --- Load Linux bzImage from virtio-blk disk ---
    // Kernel is at raw sector offset 2048 on the blk disk
    if hvLinuxTestReady () = 0 then
        putS "[HV] Linux guest test skipped (needs virtio-blk and hvLinuxTest=1)\n"
    else

    if hvProbeLinuxImage () = 0 then
        putS "[HV] Linux guest test skipped (no vmlinux at virtio-blk sector 2048)\n"
    else

    hvGuestWin <- hvAllocGuestWindow ()
    if hvGuestWin = 0 then
        putS "[HV] Linux guest test skipped (no 64MB window)\n"
    else
    putS "[HV] guest RAM window="
    putx32 hvGuestWin
    putS "+64MB\n"
    let win = hvGuestWin

    let hdrBuf = pageAlloc ()
    if hdrBuf = 0 then () else
    memzero hdrBuf 4096

    // Load vmlinux ELF segments from disk at sector 2048
    // Seg 0: file 0x200000, phys 0x1000000, size 0x4350D8 (.text+.rodata)
    // Seg 1: file 0x800000, phys 0x1600000, size 0x0BB000 (.data)
    // Seg 2: file 0x8BB000, phys 0x16BB000, filesz 0x7A178, memsz 0x15B000 (.init+.bss)
    let kernelBase = win
    let mutable readOk = 1

    let loadSeg (fileOff: int) (physAddr: int) (size: int) =
        let diskSect = 2048 + fileOff / 512
        let sectors = (size + 511) / 512
        putS "[HV] seg "
        putx32 physAddr
        putS " "
        putd sectors
        putS "s "
        let mutable s = 0
        while s < sectors && readOk = 1 do
            let rc = virtioBlkRead (diskSect + s) (physAddr + s * 512)
            if rc <> 1 then readOk <- 0
            s <- s + 1
            if s &&& 0x7FF = 0 then putS "."
        if readOk = 1 then putS "ok\n" else putS "FAIL\n"

    loadSeg 0x200000 (win + 0x1000000 - hvLinkBase) 0x44A134
    loadSeg 0x800000 (win + 0x1600000 - hvLinkBase) 0x0C0000
    loadSeg 0x8C0000 (win + 0x16C0000 - hvLinkBase) 0x07EF38

    if readOk <> 1 then
        putS "[HV] Load failed\n"
    else
    // Zero BSS
    let bssStart = win + 0x16C0000 - hvLinkBase + 0x07EF38
    let bssEnd   = win + 0x16C0000 - hvLinkBase + 0x156000
    memzero bssStart (bssEnd - bssStart)
    putS "[HV] BSS zeroed\n"

    // Load initramfs from disk at sector 24576
    let ramdiskAddr = win + 0x1000000  // 16MB into the window, after the kernel
    let ramdiskDiskSect = 24576
    let ramdiskSize = 1270925  // bytes
    let ramdiskSectors = (ramdiskSize + 511) / 512
    putS "[HV] initramfs "
    putd ramdiskSectors
    putS "s "
    let mutable rs = 0
    while rs < ramdiskSectors && readOk = 1 do
        let rc = virtioBlkRead (ramdiskDiskSect + rs) (ramdiskAddr + rs * 512)
        if rc <> 1 then readOk <- 0
        rs <- rs + 1
    if readOk = 1 then putS "ok\n" else putS "FAIL\n"

    // Entry point: 0x1000000 for raw vmlinux, or +0x200 for bzImage
    let guestRipDirect = kernelBase  // raw vmlinux entry

    // --- (boot params code kept for future bzImage loading) ---
    // --- Set up boot params (zero page) at 0x10000 ---
    let bootParams = 0x10000
    memzero bootParams 4096

    // Copy setup header from bzImage to boot_params (offsets 0x1F1-0x290)
    let mutable si = 0x1F1
    while si < 0x290 do
        ptrWrite8 (bootParams + si) (ptrRead8 (hdrBuf + si))
        si <- si + 1

    // Set type_of_loader (required, must be non-zero)
    ptrWrite8 (bootParams + 0x210) 0xFF

    // Set loadflags: LOADED_HIGH | CAN_USE_HEAP | KEEP_SEGMENTS
    ptrWrite8 (bootParams + 0x211) 0x81  // LOADED_HIGH | CAN_USE_HEAP

    // Command line at 0x20000
    let cmdLine = 0x20000
    // Write command line string byte by byte
    let cmdStr = "earlyprintk=serial console=ttyS0 rdinit=/init idle=poll"
    let cmdLen = 55
    let mutable ci = 0
    while ci < cmdLen do
        let ch =
            ptrRead8 (objAddr cmdStr + 16 + ci)
        ptrWrite8 (cmdLine + ci) ch
        ci <- ci + 1
    ptrWrite8 (cmdLine + cmdLen) 0  // null terminate
    ptrWrite32 (bootParams + 0x228) cmdLine

    // E820 memory map: 0-640KB usable + the guest window. (It used
    // to claim 1MB-256MB, i.e. all of the host kernel's memory.)
    let e820Base = bootParams + 0x2D0
    // Entry 0: 0 - 0x9FC00 (639KB) type 1 (usable)
    ptrWrite64 e820Base 0                    // base
    ptrWrite64 (e820Base + 8) 0x9FC00        // size
    ptrWrite32 (e820Base + 16) 1             // type = usable
    // Entry 1: the guest window [win, win + 64MB), type 1
    ptrWrite64 (e820Base + 20) win
    ptrWrite64 (e820Base + 28) hvGuestWinSize
    ptrWrite32 (e820Base + 36) 1
    ptrWrite8 (bootParams + 0x1E8) 2        // e820_entries = 2

    // Heap end pointer
    ptrWrite16 (bootParams + 0x224) 0xDE00

    // Initramfs location
    ptrWrite32 (bootParams + 0x218) ramdiskAddr   // ramdisk_image
    ptrWrite32 (bootParams + 0x21C) ramdiskSize   // ramdisk_size

    // --- Guest page tables (identity-mapped 4GB) ---
    // PML4 → PDPT → PD (2MB pages)
    let guestPml4 = pageAlloc ()
    let guestPdpt = pageAlloc ()
    if guestPml4 = 0 || guestPdpt = 0 then
        putS "[HV] Guest PT alloc fail\n"
    else
    memzero guestPml4 4096
    memzero guestPdpt 4096
    // PML4[0] → PDPT (identity map first 4GB)
    ptrWrite64 guestPml4 (guestPdpt ||| 3)

    // 4 PDPT entries → 4 PDs for 4GB
    let mutable gi = 0
    while gi < 4 do
        let guestPd = pageAlloc ()
        if guestPd <> 0 then
            memzero guestPd 4096
            ptrWrite64 (guestPdpt + gi * 8) (guestPd ||| 3)
            let mutable pdi = 0
            while pdi < 512 do
                let phys = (gi * 512 + pdi) * 0x200000
                ptrWrite64 (guestPd + pdi * 8) (phys ||| 0x83)  // present + writable + large
                pdi <- pdi + 1
        gi <- gi + 1

    // PML4[511] for kernel high mapping (0xFFFFFFFF80000000 → physical 0)
    let highPdpt = pageAlloc ()
    if highPdpt <> 0 then
        memzero highPdpt 4096
        // PDPT[510] → same PD as low 0-1GB (now populated)
        let lowPd0 = ptrRead64 guestPdpt &&& ~~~0xFFF
        ptrWrite64 (highPdpt + 510 * 8) (lowPd0 ||| 3)
        // PDPT[511] → same PD as low 1-2GB
        let lowPd1 = ptrRead64 (guestPdpt + 8) &&& ~~~0xFFF
        ptrWrite64 (highPdpt + 511 * 8) (lowPd1 ||| 3)
    ptrWrite64 (guestPml4 + 511 * 8) ((if highPdpt <> 0 then highPdpt else 0) ||| 3)

    // Guest GDT (null, code64, data)
    let guestGdtAddr = pageAlloc ()
    if guestGdtAddr <> 0 then
        memzero guestGdtAddr 4096
        ptrWrite32 (guestGdtAddr + 8) 0
        ptrWrite32 (guestGdtAddr + 12) 0x00209A00  // code64
        ptrWrite32 (guestGdtAddr + 16) 0
        ptrWrite32 (guestGdtAddr + 20) 0x00CF9200  // data32 (4GB, ring 0)

    // Trampoline + guest stack (trampoline first so stack doesn't overlap)
    let trampoline = pageAlloc ()
    let guestStack = pageAllocContiguous 16
    if trampoline = 0 || guestStack = 0 then () else
    memzero trampoline 4096
    let mutable tp = 0
    // MOV RSI, imm64 (48 BE + 8 bytes)
    ptrWrite8 (trampoline + tp) 0x48
    ptrWrite8 (trampoline + tp + 1) 0xBE
    ptrWrite64 (trampoline + tp + 2) bootParams
    tp <- tp + 10
    // MOV RAX, imm64 (48 B8 + 8 bytes) — kernel entry
    let kernelEntry = kernelBase  // raw vmlinux: entry at base; bzImage: + 0x200
    ptrWrite8 (trampoline + tp) 0x48
    ptrWrite8 (trampoline + tp + 1) 0xB8
    ptrWrite64 (trampoline + tp + 2) kernelEntry
    tp <- tp + 10
    // JMP RAX (FF E0)
    ptrWrite8 (trampoline + tp) 0xFF
    ptrWrite8 (trampoline + tp + 1) 0xE0

    // Enter kernel directly — set RSI=boot_params via guest GPR save area
    if hvGuestRegs <> 0 then
        ptrWrite64 (hvGuestRegs + 48) bootParams  // RSI at index 6 = offset 48
    let guestRip = kernelBase
    let guestRsp = guestStack + 16 * 4096

    putS "[HV] Linux entry="
    putx32 guestRip
    putS " rsp="
    putx32 guestRsp
    putS " cr3="
    putx32 guestPml4
    putS " bp="
    putx32 bootParams
    nl ()

    if hvType = 1 then
        // --- Intel VMX guest setup ---
        let pinMsr = cpuReadMsr IA32_VMX_PINBASED_CTLS
        let procMsr = cpuReadMsr IA32_VMX_PROCBASED_CTLS
        let exitMsr = cpuReadMsr IA32_VMX_EXIT_CTLS
        let entryMsr = cpuReadMsr IA32_VMX_ENTRY_CTLS

        let _ = cpuVmwrite PIN_BASED_EXEC (vmxAdjust 1 pinMsr)
        let _ = cpuVmwrite PROC_BASED_EXEC (vmxAdjust ((1 <<< 7) ||| (1 <<< 31)) procMsr)
        let _ = cpuVmwrite VM_EXIT_CONTROLS (vmxAdjust (1 <<< 9) exitMsr)
        let _ = cpuVmwrite VM_ENTRY_CONTROLS (vmxAdjust (1 <<< 9) entryMsr)

        // EPTP
        let eptp = nptRoot ||| 6 ||| (3 <<< 3)
        let _ = cpuVmwrite VMCS_EPTP eptp
        let _ = cpuVmwrite GUEST_VMCS_LINK (-1)

        // Guest state
        let _ = cpuVmwrite VMCS_GUEST_CR0 (cpuReadCr0 ())
        let _ = cpuVmwrite VMCS_GUEST_CR3 (cpuReadCr3 ())
        let _ = cpuVmwrite VMCS_GUEST_CR4 (cpuReadCr4 ())
        let _ = cpuVmwrite GUEST_DR7 0x400
        let _ = cpuVmwrite VMCS_GUEST_RIP guestRip
        let _ = cpuVmwrite VMCS_GUEST_RSP guestRsp
        let _ = cpuVmwrite VMCS_GUEST_RFLAGS 2

        let _ = cpuVmwrite GUEST_CS_SEL 0x08
        let _ = cpuVmwrite GUEST_CS_BASE 0
        let _ = cpuVmwrite GUEST_CS_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_CS_ACCESS 0xA09B
        let da = 0xC093
        let _ = cpuVmwrite GUEST_DS_SEL 0x10
        let _ = cpuVmwrite GUEST_DS_BASE 0
        let _ = cpuVmwrite GUEST_DS_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_DS_ACCESS da
        let _ = cpuVmwrite GUEST_ES_SEL 0x10
        let _ = cpuVmwrite GUEST_ES_BASE 0
        let _ = cpuVmwrite GUEST_ES_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_ES_ACCESS da
        let _ = cpuVmwrite GUEST_SS_SEL 0x10
        let _ = cpuVmwrite GUEST_SS_BASE 0
        let _ = cpuVmwrite GUEST_SS_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_SS_ACCESS da
        let _ = cpuVmwrite GUEST_FS_SEL 0
        let _ = cpuVmwrite GUEST_FS_BASE 0
        let _ = cpuVmwrite GUEST_FS_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_FS_ACCESS 0x10000
        let _ = cpuVmwrite GUEST_GS_SEL 0
        let _ = cpuVmwrite GUEST_GS_BASE 0
        let _ = cpuVmwrite GUEST_GS_LIMIT 0xFFFFFFFF
        let _ = cpuVmwrite GUEST_GS_ACCESS 0x10000
        let _ = cpuVmwrite GUEST_TR_SEL 0
        let _ = cpuVmwrite GUEST_TR_BASE 0
        let _ = cpuVmwrite GUEST_TR_LIMIT 0xFFFF
        let _ = cpuVmwrite GUEST_TR_ACCESS 0x8B
        let _ = cpuVmwrite GUEST_LDTR_SEL 0
        let _ = cpuVmwrite GUEST_LDTR_BASE 0
        let _ = cpuVmwrite GUEST_LDTR_LIMIT 0xFFFF
        let _ = cpuVmwrite GUEST_LDTR_ACCESS 0x10000
        let _ = cpuVmwrite GUEST_GDTR_BASE 0
        let _ = cpuVmwrite GUEST_GDTR_LIMIT 0
        let _ = cpuVmwrite GUEST_IDTR_BASE 0
        let _ = cpuVmwrite GUEST_IDTR_LIMIT 0
        let _ = cpuVmwrite GUEST_IA32_EFER_ ((1 <<< 8) ||| (1 <<< 10) ||| (1 <<< 11))
        let _ = cpuVmwrite GUEST_ACTIVITY 0
        let _ = cpuVmwrite GUEST_INTERRUPTIBILITY 0
        let _ = cpuVmwrite GUEST_SYSENTER_CS 0
        let _ = cpuVmwrite GUEST_SYSENTER_ESP 0
        let _ = cpuVmwrite GUEST_SYSENTER_EIP 0
        let _ = cpuVmwrite CR0_GUEST_HOST_MASK 0
        let _ = cpuVmwrite CR4_GUEST_HOST_MASK 0
        let _ = cpuVmwrite CR0_READ_SHADOW (cpuReadCr0 ())
        let _ = cpuVmwrite CR4_READ_SHADOW (cpuReadCr4 ())

        // Host state
        let _ = cpuVmwrite HOST_CR0 (cpuReadCr0 ())
        let _ = cpuVmwrite HOST_CR3 (cpuReadCr3 ())
        let _ = cpuVmwrite HOST_CR4 (cpuReadCr4 ())
        let cs = cpuReadCS ()
        let _ = cpuVmwrite HOST_CS_SEL (cs &&& 0xFFFF)
        let _ = cpuVmwrite HOST_SS_SEL 0x10
        let _ = cpuVmwrite HOST_DS_SEL 0x10
        let _ = cpuVmwrite HOST_ES_SEL 0x10
        let _ = cpuVmwrite HOST_FS_SEL 0
        let _ = cpuVmwrite HOST_GS_SEL 0
        let _ = cpuVmwrite HOST_TR_SEL 0x28
        let _ = cpuVmwrite HOST_FS_BASE 0
        let _ = cpuVmwrite HOST_GS_BASE 0
        let _ = cpuVmwrite HOST_TR_BASE 0
        let _ = cpuVmwrite HOST_GDTR_BASE 0
        let _ = cpuVmwrite HOST_IDTR_BASE 0
        let _ = cpuVmwrite HOST_IA32_EFER_ (cpuReadMsr IA32_EFER)
        let _ = cpuVmwrite HOST_SYSENTER_ESP 0
        let _ = cpuVmwrite HOST_SYSENTER_EIP 0

        let exitStack = pageAllocContiguous 4
        if exitStack <> 0 then
            let _ = cpuVmwrite HOST_RSP (exitStack + 4 * 4096)
            ()

        putS "[HV] VMX launching HLT guest...\n"
        let rc = cpuVmlaunch ()
        if rc = 0 then
            let reason = cpuVmread VM_EXIT_REASON
            putS "[HV] Exit="
            putd (reason &&& 0xFFFF)
            nl ()
        else
            putS "[HV] VMLAUNCH fail err="
            putd (cpuVmread VM_INSTR_ERROR)
            nl ()

    elif hvType = 2 then
        // --- AMD SVM guest setup ---
        let v = svmVmcb

        // Intercepts: HLT, CPUID, MSR, VMRUN, VMMCALL + exceptions for debugging
        // Minimal intercepts: just HLT + SHUTDOWN
        let SVM_INTERCEPT_SHUTDOWN = 1 <<< 31
        // Intercept HLT + SHUTDOWN only (CPUID/RDTSC don't work in nested KVM)
        ptrWrite32 (v + VMCB_MISC1_INTERCEPTS) (SVM_INTERCEPT_HLT ||| SVM_INTERCEPT_SHUTDOWN)
        ptrWrite32 (v + VMCB_MISC2_INTERCEPTS) (SVM_INTERCEPT_VMRUN ||| SVM_INTERCEPT_VMMCALL)
        // No exception intercepts

        // ASID (must be non-zero) + flush TLB on every VMRUN
        ptrWrite32 (v + VMCB_GUEST_ASID) 1
        ptrWrite8 (v + VMCB_TLB_CONTROL) 1

        // MSRPM: 8KB (2 pages) — all zeros = pass through all MSRs
        let msrpm = pageAllocContiguous 2
        if msrpm <> 0 then memzero msrpm 8192
        ptrWrite64 (v + VMCB_MSRPM_BASE) msrpm

        // IOPM: 12KB (3 pages) — all zeros = pass through all IO
        let iopm = pageAllocContiguous 3
        if iopm <> 0 then memzero iopm 12288
        ptrWrite64 (v + VMCB_IOPM_BASE) iopm

        // NPT: identity-mapped (enables unrestricted guest execution)
        ptrWrite64 (v + VMCB_NP_ENABLE) 1
        ptrWrite64 (v + VMCB_NCR3) nptRoot

        // Event injection: none (clear field)
        ptrWrite64 (v + 0x0A8) 0

        // Guest state: 64-bit long mode with guest page tables
        let hostEfer = cpuReadMsr IA32_EFER ||| (1 <<< 12)
        ptrWrite64 (v + VMCB_EFER) hostEfer
        ptrWrite64 (v + VMCB_CR0) (cpuReadCr0 ())
        ptrWrite64 (v + VMCB_CR3) guestPml4  // guest's own page tables
        ptrWrite64 (v + VMCB_CR4) (cpuReadCr4 ())
        ptrWrite64 (v + VMCB_DR7) 0x400
        ptrWrite64 (v + VMCB_DR6) 0

        ptrWrite64 (v + VMCB_RIP) guestRip
        ptrWrite64 (v + VMCB_RSP) guestRsp
        ptrWrite64 (v + VMCB_RFLAGS) 2
        ptrWrite64 (v + VMCB_RAX) 0

        // Linux boot protocol: RSI = pointer to boot_params
        // RSI is saved at hvGuestRegs offset 48 (idx 6)
        if hvGuestRegs <> 0 then
            ptrWrite64 (hvGuestRegs + 48) bootParams

        // CS: 64-bit code (L=1, D=0, P=1, DPL=0, S=1, type=0xB=code+read+accessed)
        svmSetSeg VMCB_CS 0x08 0x029B 0xFFFFFFFF 0
        // DS/ES/SS: flat data (P=1, DPL=0, S=1, type=0x3=data+write+accessed)
        svmSetSeg VMCB_DS 0x10 0x0093 0xFFFFFFFF 0
        svmSetSeg VMCB_ES 0x10 0x0093 0xFFFFFFFF 0
        svmSetSeg VMCB_SS 0x10 0x0093 0xFFFFFFFF 0
        svmSetSeg VMCB_FS 0 0x0093 0xFFFFFFFF 0
        svmSetSeg VMCB_GS 0 0x0093 0xFFFFFFFF 0
        // TR
        svmSetSeg VMCB_TR 0 0x008B 0xFFFF 0
        // LDTR
        svmSetSeg VMCB_LDTR 0 0x0082 0xFFFF 0
        // VMCB GDTR: use guest GDT allocated earlier
        ptrWrite32 (v + VMCB_GDTR + 4) 23
        ptrWrite64 (v + VMCB_GDTR + 8) guestGdtAddr
        ptrWrite32 (v + VMCB_IDTR + 4) 0
        ptrWrite64 (v + VMCB_IDTR + 8) 0

        // Verify loaded kernel bytes
        putS "[HV] @guest kernel: "
        let mutable di = 0
        while di < 16 do
            putx8 (ptrRead8 (hvGuestWin + di))
            putc 32
            di <- di + 1
        nl ()
        putS "[HV] int1="
        putx32 (ptrRead32 (svmVmcb + VMCB_MISC1_INTERCEPTS))
        putS " exc="
        putx32 (ptrRead32 (svmVmcb + VMCB_EXC_INTERCEPTS))
        nl ()
        // Don't trap page 0 (test showed NPF doesn't work in nested KVM)
        // Trap virtio-mmio device page (for bare metal use)
        nptTrapPage VMMIO_ADDR
        ()
        // Allocate RAM disk (16MB)
        let rdPages = ramdiskSectors * 512 / 4096
        ramdiskBase <- pageAllocContiguous rdPages
        if ramdiskBase <> 0 then
            memzero ramdiskBase (rdPages * 4096)
            putS "[HV] virtio-blk ramdisk "
            putd (ramdiskSectors / 2)
            putS "K @"
            putx32 ramdiskBase
            nl ()
        else
            putS "[HV] ramdisk alloc fail\n"

        putS "[HV] Launching Linux...\n"
        svmRunLoop svmVmcb 1000000

        putS "[HV] Total exits="
        putd hvExitCount
        nl ()
