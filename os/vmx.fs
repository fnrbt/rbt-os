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
let SVM_INTERCEPT_VMRUN  = 1 <<< 0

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
    let pml4e = ptrRead64 (nptRoot + pml4i * 8)
    let pdpt  = pml4e &&& ~~~0xFFF
    let pdpte = ptrRead64 (pdpt + pdpti * 8)
    let pd    = pdpte &&& ~~~0xFFF
    let pde   = ptrRead64 (pd + pdi * 8)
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
// Configure and run a minimal HLT guest (test)
// ============================================================================

let hvTestHlt () =
    if hvEnabled = 0 then
        putS "[HV] Not enabled\n"
    else

    // Allocate guest code page: just HLT
    let guestCode = pageAlloc ()
    if guestCode = 0 then () else
    memzero guestCode 4096
    ptrWrite8 guestCode 0xF4  // HLT

    // Allocate guest stack
    let guestStack = pageAllocContiguous 4
    if guestStack = 0 then () else

    let guestRip = guestCode
    let guestRsp = guestStack + 4 * 4096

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

        // Intercepts: HLT, CPUID, VMRUN
        ptrWrite32 (v + VMCB_MISC1_INTERCEPTS) (SVM_INTERCEPT_HLT ||| SVM_INTERCEPT_CPUID)
        ptrWrite32 (v + VMCB_MISC2_INTERCEPTS) SVM_INTERCEPT_VMRUN

        // ASID (must be non-zero) + flush TLB on every VMRUN
        ptrWrite32 (v + VMCB_GUEST_ASID) 1
        ptrWrite8 (v + VMCB_TLB_CONTROL) 1

        // MSRPM: 8KB (2 pages) — REQUIRED even if MSR intercept not set
        let msrpm = pageAllocContiguous 2
        if msrpm <> 0 then memzero msrpm 8192
        ptrWrite64 (v + VMCB_MSRPM_BASE) msrpm

        // IOPM: 12KB (3 pages) — REQUIRED even if IO intercept not set
        let iopm = pageAllocContiguous 3
        if iopm <> 0 then memzero iopm 12288
        ptrWrite64 (v + VMCB_IOPM_BASE) iopm

        // NPT: identity-mapped (enables unrestricted guest execution)
        ptrWrite64 (v + VMCB_NP_ENABLE) 1
        ptrWrite64 (v + VMCB_NCR3) nptRoot

        // Event injection: none (clear field)
        ptrWrite64 (v + 0x0A8) 0

        // Guest state: clone host — ensure EFER.SVME set
        let hostEfer = cpuReadMsr IA32_EFER ||| (1 <<< 12)
        ptrWrite64 (v + VMCB_EFER) hostEfer
        ptrWrite64 (v + VMCB_CR0) (cpuReadCr0 ())
        ptrWrite64 (v + VMCB_CR3) (cpuReadCr3 ())
        ptrWrite64 (v + VMCB_CR4) (cpuReadCr4 ())
        ptrWrite64 (v + VMCB_DR7) 0x400
        ptrWrite64 (v + VMCB_DR6) 0

        ptrWrite64 (v + VMCB_RIP) guestRip
        ptrWrite64 (v + VMCB_RSP) guestRsp
        ptrWrite64 (v + VMCB_RFLAGS) 2
        ptrWrite64 (v + VMCB_RAX) 0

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
        // Debug: dump VMCB state before launch
        putS "[HV] VMCB asid="
        putd (ptrRead32 (v + VMCB_GUEST_ASID))
        putS " np="
        putx32 (ptrRead64 (v + VMCB_NP_ENABLE))
        putS " ncr3="
        putx32 (ptrRead64 (v + VMCB_NCR3))
        nl ()
        putS "[HV] gCR0="
        putx32 (ptrRead64 (v + VMCB_CR0))
        putS " gCR3="
        putx32 (ptrRead64 (v + VMCB_CR3))
        putS " gCR4="
        putx32 (ptrRead64 (v + VMCB_CR4))
        putS " gEFER="
        putx32 (ptrRead64 (v + VMCB_EFER))
        nl ()
        putS "[HV] gRIP="
        putx32 (ptrRead64 (v + VMCB_RIP))
        putS " gRSP="
        putx32 (ptrRead64 (v + VMCB_RSP))
        putS " gCS="
        putx32 (ptrRead16 (v + VMCB_CS))
        putS " int1="
        putx32 (ptrRead32 (v + VMCB_MISC1_INTERCEPTS))
        putS " int2="
        putx32 (ptrRead32 (v + VMCB_MISC2_INTERCEPTS))
        nl ()

        // Guest GDT
        let guestGdt = pageAlloc ()
        if guestGdt <> 0 then
            memzero guestGdt 4096
            // Entry 1 (0x08): 64-bit code — high32=0x00209A00, low32=0
            ptrWrite32 (guestGdt + 8) 0
            ptrWrite32 (guestGdt + 12) 0x00209A00
            // Entry 2 (0x10): data — high32=0x00009200, low32=0
            ptrWrite32 (guestGdt + 16) 0
            ptrWrite32 (guestGdt + 20) 0x00009200
        // VMCB GDTR: selector(2)+attrib(2)+limit(4)+base(8)
        ptrWrite32 (v + VMCB_GDTR + 4) 23
        ptrWrite64 (v + VMCB_GDTR + 8) (if guestGdt <> 0 then guestGdt else 0)
        ptrWrite32 (v + VMCB_IDTR + 4) 0
        ptrWrite64 (v + VMCB_IDTR + 8) 0

        // Write a sentinel to exit code before VMRUN to verify it gets modified
        ptrWrite32 (v + 0x70) 0x12345678
        ptrWrite32 (v + 0x74) 0

        putS "[HV] iopm="
        putx32 (ptrRead64 (v + VMCB_IOPM_BASE))
        putS " msrpm="
        putx32 (ptrRead64 (v + VMCB_MSRPM_BASE))
        nl ()
        putS "[HV] vmcb="
        putx32 svmVmcb
        putS " SVM running HLT guest...\n"

        // CLGI disables interrupts globally (required before VMRUN)
        cpuClgi ()

        // VMRUN: RAX = physical address of VMCB
        cpuVmrun svmVmcb

        // Back from #VMEXIT
        cpuStgi ()

        // Hex dump VMCB control area around exit info (0x60-0x90)
        putS "[HV] VMCB dump:\n"
        let mutable di = 0x60
        while di <= 0x90 do
            putS "  "
            putx32 di
            putS ": "
            putx32 (ptrRead32 (v + di))
            putS " "
            putx32 (ptrRead32 (v + di + 4))
            nl ()
            di <- di + 8

        // Read exit info from VMCB
        let exitCode = ptrRead64 (v + VMCB_EXITCODE)
        let exitInfo1 = ptrRead64 (v + VMCB_EXITINFO1)
        let exitInfo2 = ptrRead64 (v + VMCB_EXITINFO2)
        putS "[HV] Exit="
        putx32 exitCode
        if exitCode = SVM_EXIT_HLT then
            putS " (HLT)\n"
        elif exitCode = SVM_EXIT_NPF then
            putS " (NPF gpa="
            putx32 exitInfo2
            putS " err="
            putx32 exitInfo1
            putS ")\n"
        elif exitCode = SVM_EXIT_CPUID then
            putS " (CPUID)\n"
        else
            putS " info1="
            putx32 exitInfo1
            putS " info2="
            putx32 exitInfo2
            nl ()
