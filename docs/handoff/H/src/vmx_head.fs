[<AutoOpen>]
module Vmx

// ============================================================================
// Hypervisor CPU layer (track H): AMD SVM and Intel VMX behind one vCPU
// interface. Nothing vendor-specific leaks above this file: os/hv_vmm.fs
// only sees hvVcpu* calls and normalized exits (HX_*).
//
// A vCPU is a block of raw pages (never in a GC heap) owned by one VMM proc:
//   +0x0000  vCPU block: guest GPRs + stub fields (see scripts/hv_stubs.S)
//            and the normalized exit fields below
//   +0x1000  VMCB (SVM) / VMCS (VMX)
//   +0x2000  host VMSAVE area (SVM) / MSR load-store areas (VMX)
//   +0x3000  guest XSAVE area      +0x4000  host XSAVE area
//   +0x5000  MSR permission map (SVM 2 pages, VMX 1 page)
//   +0x7000  I/O permission map (SVM 3 pages, VMX 2 pages)
//   +0xA000  stub code page (+0 fake closures, +0x100 code)
// World switches are raw stubs (scripts/hv_stubs.S) called through a fake
// closure, like proc.fs' cpuidStub. The fsc cpu_vm*/cpu_vmrun_regs
// intrinsics are not used (cpu_vmwrite swaps field/value, cpu_vmrun_regs
// does not load most guest GPRs).
// ============================================================================

// --- 64-bit constants (hex >= 0x80000000 would sign-extend as an int32
// literal, so they are built from halves) ---
let hvM32 = (1 <<< 32) - 1
let hvMsrEfer = (0xC000 <<< 16) ||| 0x0080
let hvMsrStar = (0xC000 <<< 16) ||| 0x0081
let hvMsrLstar = (0xC000 <<< 16) ||| 0x0082
let hvMsrCstar = (0xC000 <<< 16) ||| 0x0083
let hvMsrSfmask = (0xC000 <<< 16) ||| 0x0084
let hvMsrFsBase = (0xC000 <<< 16) ||| 0x0100
let hvMsrGsBase = (0xC000 <<< 16) ||| 0x0101
let hvMsrKgsBase = (0xC000 <<< 16) ||| 0x0102
let hvMsrTscAux = (0xC000 <<< 16) ||| 0x0103
let hvMsrVmCr = (0xC001 <<< 16) ||| 0x0114
let hvMsrHsavePa = (0xC001 <<< 16) ||| 0x0117

// --- vCPU block layout ---
let VC_STUB_VMCB = 0x80
let VC_STUB_HSAVE = 0x88
let VC_CR2 = 0x90
let VC_LAUNCHED = 0xA0
let VC_GXCR0 = 0xA8
let VC_HXCR0 = 0xB0
let VC_FAILFL = 0xB8
let VC_GXSAVE = 0xC0
let VC_HXSAVE = 0xC8
let VC_USEXSAVE = 0xD0
let VC_VENDOR = 0x100
let VC_ID = 0x108
let VC_EXIT = 0x110
let VC_Q1 = 0x118
let VC_Q2 = 0x120
let VC_NRIP = 0x128
let VC_RAW = 0x130
let VC_VM = 0x138
let VC_CPU = 0x140        // LAPIC ID + 1 of the CPU it last ran on (0 = none)
let VC_IRQWIN = 0x158
let VC_STUBS = 0x160      // stub page
let VC_EXITS = 0x168
let VC_EFER = 0x170       // VMX: guest EFER shadow
let VC_CR0SH = 0x178      // VMX: CR0 as the guest sees it
let VC_CR4SH = 0x180      // VMX: CR4 as the guest sees it
let VC_NPTROOT = 0x188
let VC_LOADED = 0x190     // VMX: VMCS current on VC_CPU
let VC_RAWQUAL = 0x198
let VC_ENTRYFAIL = 0x1A0
let VC_PREEMPT = 0x1A8    // VMX: preemption timer supported (rate shift + 1)
let VC_HOSTMSR = 0x1B0    // VMX: host MSR load count
let VC_SCR = 0xF00        // scratch for helper stubs (64 bytes)

let VCPU_PAGES = 11
let vcVmcb (v: int) = v + 0x1000
let vcAux (v: int) = v + 0x2000
let vcMsrMap (v: int) = v + 0x5000
let vcIoMap (v: int) = v + 0x7000
let vcStubPage (v: int) = v + 0xA000

// --- Guest GPR indices (x86 encoding order) ---
let GR_RAX = 0
let GR_RCX = 1
let GR_RDX = 2
let GR_RBX = 3
let GR_RSP = 4
let GR_RSI = 6
let GR_RDI = 7

// --- Normalized exits ---
let HX_NONE = 0
let HX_HLT = 1
let HX_IO = 2          // Q1 = port, Q2 = size | isIn << 8 | string << 9 | rep << 10
let HX_RDMSR = 3       // Q1 = msr
let HX_WRMSR = 4       // Q1 = msr (value in RDX:RAX)
let HX_CPUID = 5
let HX_NPF = 6         // Q1 = gpa, Q2 = isWrite | fetch << 1
let HX_INTR = 7        // host interrupt (taken after the exit)
let HX_IRQWIN = 8      // guest became interruptible
let HX_SHUTDOWN = 9    // triple fault
let HX_XSETBV = 10
let HX_VMCALL = 11
let HX_PREEMPT = 12    // run-time bound reached (VMX preemption timer)
let HX_EXC = 13        // Q1 = vector, Q2 = error code
let HX_CR = 14         // VMX CR access: Q1 = cr | write << 4 | gpr << 8
let HX_INIT = 15
let HX_SIPI = 16       // Q1 = vector
let HX_NMI = 17
let HX_FAIL = 18       // VM entry failed (bad state)
let HX_OTHER = 19      // RAW holds the vendor code
let HX_PAUSE = 20
let HX_INVD = 21
let HX_UD = 22          // instruction the guest must see as invalid

// --- Segment indices for hvSetSeg (SVM attribute format: type | S << 4 |
// DPL << 5 | P << 7 | AVL << 8 | L << 9 | DB << 10 | G << 11) ---
let SEG_ES = 0
let SEG_CS = 1
let SEG_SS = 2
let SEG_DS = 3
let SEG_FS = 4
let SEG_GS = 5
let SEG_LDTR = 6
let SEG_TR = 7

// ============================================================================
// Detection and the per-CPU enable table
// ============================================================================

let HV_NONE = 0
let HV_VMX = 1
let HV_SVM = 2

// Per-CPU virtualization state, one 32-byte entry per LAPIC ID (256):
// +0 enabled (1), +8 SVM HSAVE / VMX VMXON region, +16 VMX: pa of the VMCS
// current on that CPU. CPU state, not a device: shared by all VMM procs,
// allocated once under hvCpuLock.
let mutable hvCpuTable = 0
let hvCpuLockWord : int[] = Array.zeroCreate 1
let hvCpuLock () = objAddr hvCpuLockWord + 16

// CPUID through a private stub page (block at stub page + 0xF00).
let hvCpuidRaw (stubs: int) (leaf: int) (sub: int) =
    let b = stubs + 0xF00
    ptrWrite64 b leaf
    ptrWrite64 (b + 8) sub
    let _ = callClosure1 (stubs + 0x60) b
    ()
let hvCpuidA (stubs: int) = ptrRead64 (stubs + 0xF10) &&& hvM32
let hvCpuidB (stubs: int) = ptrRead64 (stubs + 0xF18) &&& hvM32
let hvCpuidC (stubs: int) = ptrRead64 (stubs + 0xF20) &&& hvM32
let hvCpuidD (stubs: int) = ptrRead64 (stubs + 0xF28) &&& hvM32

// Which extension this CPU has (static; needs no stub page): cpuCpuid
// returns ECX of a leaf.
let hvHwVendor () =
    let ecx1 = cpuCpuid 1
    if ecx1 &&& (1 <<< 5) <> 0 then HV_VMX
    else
        let ecx2 = cpuCpuid ((0x8000 <<< 16) ||| 1)
        if ecx2 &&& (1 <<< 2) <> 0 then HV_SVM else HV_NONE
