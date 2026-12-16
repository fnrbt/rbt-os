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
// GENERATED by scripts/hv_stubs.sh from scripts/hv_stubs.S
let hvStubOff_hv_cpuid = 0x3BE
let hvStubOff_hv_end = 0x5A8
let hvStubOff_hv_invept = 0x45A
let hvStubOff_hv_sysregs = 0x3D8
let hvStubOff_hv_tguest = 0x477
let hvStubOff_hv_vmclear = 0x454
let hvStubOff_hv_vmptrld = 0x44F
let hvStubOff_hv_vmread = 0x43A
let hvStubOff_hv_vmwrite = 0x42E
let hvStubOff_hv_vmxon = 0x449
let hvStubOff_hv_xgetbv = 0x40F
let hvStubOff_hv_xsetbv = 0x41C
let hvStubOff_svm_run = 0x0
let hvStubOff_vmx_exit = 0x2F5
let hvStubOff_vmx_run = 0x19C
let hvStubBytes = [|
    83; 85; 65; 84; 65; 85; 65; 86; 65; 87; 156; 15; 1; 221; 251; 72; 131; 190; 208; 0; 0; 0; 0; 116;
    72; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33;
    72; 139; 134; 168; 0; 0; 0; 72; 59; 134; 176; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49;
    201; 15; 1; 209; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72;
    15; 174; 41; 235; 22; 72; 139; 142; 200; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 192; 0; 0; 0; 72;
    15; 174; 9; 72; 139; 134; 136; 0; 0; 0; 15; 1; 219; 72; 139; 134; 128; 0; 0; 0; 15; 1; 218; 72;
    139; 14; 72; 137; 136; 248; 5; 0; 0; 86; 72; 139; 78; 8; 72; 139; 86; 16; 72; 139; 94; 24; 72; 139;
    110; 40; 72; 139; 126; 56; 76; 139; 70; 64; 76; 139; 78; 72; 76; 139; 86; 80; 76; 139; 94; 88; 76;
    139; 102; 96; 76; 139; 110; 104; 76; 139; 118; 112; 76; 139; 126; 120; 72; 139; 118; 48; 15; 1;
    216; 72; 135; 52; 36; 72; 137; 78; 8; 72; 137; 86; 16; 72; 137; 94; 24; 72; 137; 110; 40; 72; 137;
    126; 56; 76; 137; 70; 64; 76; 137; 78; 72; 76; 137; 86; 80; 76; 137; 94; 88; 76; 137; 102; 96; 76;
    137; 110; 104; 76; 137; 118; 112; 76; 137; 126; 120; 143; 70; 48; 72; 139; 136; 248; 5; 0; 0; 72;
    137; 14; 15; 1; 219; 72; 139; 134; 136; 0; 0; 0; 15; 1; 218; 72; 131; 190; 208; 0; 0; 0; 0; 116;
    72; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33;
    72; 139; 134; 176; 0; 0; 0; 72; 59; 134; 168; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49;
    201; 15; 1; 209; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72;
    15; 174; 41; 235; 22; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 200; 0; 0; 0; 72;
    15; 174; 9; 15; 1; 220; 157; 49; 192; 65; 95; 65; 94; 65; 93; 65; 92; 93; 91; 195; 83; 85; 65; 84;
    65; 85; 65; 86; 65; 87; 156; 250; 72; 131; 190; 208; 0; 0; 0; 0; 116; 72; 72; 139; 142; 200; 0; 0;
    0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33; 72; 139; 134; 168; 0; 0; 0;
    72; 59; 134; 176; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49; 201; 15; 1; 209; 72; 139;
    142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 41; 235; 22; 72;
    139; 142; 200; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 9; 72; 139; 134;
    144; 0; 0; 0; 15; 34; 208; 86; 72; 199; 192; 20; 108; 0; 0; 15; 121; 196; 72; 131; 190; 160; 0; 0;
    0; 0; 72; 139; 6; 72; 139; 78; 8; 72; 139; 86; 16; 72; 139; 94; 24; 72; 139; 110; 40; 72; 139; 126;
    56; 76; 139; 70; 64; 76; 139; 78; 72; 76; 139; 86; 80; 76; 139; 94; 88; 76; 139; 102; 96; 76; 139;
    110; 104; 76; 139; 118; 112; 76; 139; 126; 120; 72; 139; 118; 48; 117; 5; 15; 1; 194; 235; 3; 15;
    1; 195; 156; 72; 139; 116; 36; 8; 143; 134; 184; 0; 0; 0; 72; 131; 196; 8; 72; 131; 190; 208; 0; 0;
    0; 0; 116; 72; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72;
    15; 174; 33; 72; 139; 134; 176; 0; 0; 0; 72; 59; 134; 168; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193;
    234; 32; 49; 201; 15; 1; 209; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255;
    255; 255; 72; 15; 174; 41; 235; 22; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 200;
    0; 0; 0; 72; 15; 174; 9; 157; 184; 1; 0; 0; 0; 233; 190; 0; 0; 0; 72; 135; 52; 36; 72; 137; 6; 72;
    137; 78; 8; 72; 137; 86; 16; 72; 137; 94; 24; 72; 137; 110; 40; 72; 137; 126; 56; 76; 137; 70; 64;
    76; 137; 78; 72; 76; 137; 86; 80; 76; 137; 94; 88; 76; 137; 102; 96; 76; 137; 110; 104; 76; 137;
    118; 112; 76; 137; 126; 120; 143; 70; 48; 15; 32; 208; 72; 137; 134; 144; 0; 0; 0; 72; 199; 134;
    160; 0; 0; 0; 1; 0; 0; 0; 72; 131; 190; 208; 0; 0; 0; 0; 116; 72; 72; 139; 142; 192; 0; 0; 0; 184;
    255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33; 72; 139; 134; 176; 0; 0; 0; 72; 59;
    134; 168; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49; 201; 15; 1; 209; 72; 139; 142; 200;
    0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 41; 235; 22; 72; 139; 142;
    192; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 200; 0; 0; 0; 72; 15; 174; 9; 157; 49; 192; 65; 95; 65;
    94; 65; 93; 65; 92; 93; 91; 195; 83; 139; 6; 139; 78; 8; 15; 162; 72; 137; 70; 16; 72; 137; 94; 24;
    72; 137; 78; 32; 72; 137; 86; 40; 91; 195; 15; 1; 6; 15; 1; 78; 16; 49; 192; 102; 15; 0; 200; 72;
    137; 70; 32; 102; 140; 208; 72; 137; 70; 40; 102; 140; 216; 72; 137; 70; 48; 102; 140; 192; 72;
    137; 70; 56; 102; 140; 224; 72; 137; 70; 64; 102; 140; 232; 72; 137; 70; 72; 49; 192; 195; 49; 201;
    15; 1; 208; 72; 193; 226; 32; 72; 9; 208; 195; 72; 137; 240; 72; 137; 242; 72; 193; 234; 32; 49;
    201; 15; 1; 209; 49; 192; 195; 72; 139; 6; 72; 139; 78; 8; 15; 121; 193; 235; 41; 72; 139; 14; 15;
    120; 200; 72; 199; 70; 8; 0; 0; 0; 0; 195; 243; 15; 199; 54; 235; 20; 15; 199; 54; 235; 15; 102;
    15; 199; 54; 235; 9; 72; 139; 6; 102; 15; 56; 128; 70; 8; 184; 0; 0; 0; 0; 115; 5; 184; 1; 0; 0; 0;
    117; 5; 184; 2; 0; 0; 0; 195; 72; 141; 53; 234; 0; 0; 0; 232; 205; 0; 0; 0; 185; 0; 0; 0; 128; 15;
    162; 72; 141; 5; 165; 0; 0; 0; 72; 199; 199; 0; 148; 0; 0; 102; 137; 7; 102; 199; 71; 2; 16; 0;
    102; 199; 71; 4; 0; 142; 72; 193; 232; 16; 102; 137; 71; 6; 72; 193; 232; 16; 137; 71; 8; 199; 71;
    12; 0; 0; 0; 0; 15; 1; 29; 154; 0; 0; 0; 185; 15; 8; 0; 0; 184; 255; 1; 0; 0; 49; 210; 15; 48; 185;
    50; 8; 0; 0; 184; 64; 0; 4; 0; 15; 48; 15; 49; 72; 193; 226; 32; 72; 9; 208; 72; 5; 0; 45; 49; 1;
    72; 137; 194; 72; 193; 234; 32; 185; 224; 6; 0; 0; 15; 48; 251; 244; 128; 61; 89; 0; 0; 0; 0; 116;
    246; 184; 0; 0; 192; 254; 199; 0; 1; 0; 0; 0; 139; 88; 16; 129; 251; 17; 0; 23; 0; 117; 12; 72;
    141; 53; 89; 0; 0; 0; 232; 40; 0; 0; 0; 72; 141; 53; 100; 0; 0; 0; 232; 28; 0; 0; 0; 250; 244; 198;
    5; 32; 0; 0; 0; 1; 80; 81; 82; 185; 11; 8; 0; 0; 49; 192; 49; 210; 15; 48; 90; 89; 88; 72; 207;
    102; 186; 248; 3; 172; 132; 192; 116; 3; 238; 235; 248; 195; 0; 255; 15; 0; 144; 0; 0; 0; 0; 0; 0;
    72; 86; 84; 69; 83; 84; 32; 103; 117; 101; 115; 116; 32; 97; 108; 105; 118; 101; 10; 0; 72; 86; 84;
    69; 83; 84; 32; 105; 111; 97; 112; 105; 99; 32; 109; 109; 105; 111; 32; 79; 75; 10; 0; 72; 86; 84;
    69; 83; 84; 32; 116; 105; 109; 101; 114; 32; 105; 114; 113; 32; 79; 75; 10; 0    |]

// ============================================================================
// Stub page: fake closures at +0x00.. (header, code ptr), code at +0x100
// ============================================================================

let STUB_SVMRUN = 0x00
let STUB_VMXRUN = 0x10
let STUB_VMWRITE = 0x20
let STUB_VMREAD = 0x30
let STUB_VMXON = 0x40
let STUB_VMPTRLD = 0x50
let STUB_CPUID = 0x60
let STUB_VMCLEAR = 0x70
let STUB_INVEPT = 0x80
let STUB_XGETBV = 0x90
let STUB_XSETBV = 0xA0
let STUB_SYSREGS = 0xB0

let hvStubSet (page: int) (slot: int) (off: int) =
    ptrWrite64 (page + slot) 0
    ptrWrite64 (page + slot + 8) (page + 0x100 + off)

let hvStubInstall (page: int) =
    let n = Array.length hvStubBytes
    let mutable i = 0
    while i < n do
        ptrWrite8 (page + 0x100 + i) hvStubBytes.[i]
        i <- i + 1
    hvStubSet page STUB_SVMRUN hvStubOff_svm_run
    hvStubSet page STUB_VMXRUN hvStubOff_vmx_run
    hvStubSet page STUB_VMWRITE hvStubOff_hv_vmwrite
    hvStubSet page STUB_VMREAD hvStubOff_hv_vmread
    hvStubSet page STUB_VMXON hvStubOff_hv_vmxon
    hvStubSet page STUB_VMPTRLD hvStubOff_hv_vmptrld
    hvStubSet page STUB_CPUID hvStubOff_hv_cpuid
    hvStubSet page STUB_VMCLEAR hvStubOff_hv_vmclear
    hvStubSet page STUB_INVEPT hvStubOff_hv_invept
    hvStubSet page STUB_XGETBV hvStubOff_hv_xgetbv
    hvStubSet page STUB_XSETBV hvStubOff_hv_xsetbv
    hvStubSet page STUB_SYSREGS hvStubOff_hv_sysregs

let hvVmxAddrOp (stubs: int) (slot: int) (pa: int) : int =
    ptrWrite64 (stubs + 0xF00) pa
    callClosure1 (stubs + slot) (stubs + 0xF00)

let vmw (stubs: int) (field: int) (value: int) =
    ptrWrite64 (stubs + 0xF40) field
    ptrWrite64 (stubs + 0xF48) value
    let _ = callClosure1 (stubs + STUB_VMWRITE) (stubs + 0xF40)
    ()

let vmr (stubs: int) (field: int) : int =
    ptrWrite64 (stubs + 0xF40) field
    callClosure1 (stubs + STUB_VMREAD) (stubs + 0xF40)

let hvXgetbv (stubs: int) = callRaw0 (stubs + STUB_XGETBV)
let hvXsetbv (stubs: int) (v: int) =
    let _ = callClosure1 (stubs + STUB_XSETBV) v
    ()

// ============================================================================
// Per-CPU enable (lazy: on whatever CPU a vCPU is about to run)
// ============================================================================

let hvCpuTableEnsure () =
    if hvCpuTable = 0 then
        spinLock (hvCpuLock ())
        if hvCpuTable = 0 then
            let t = pageAllocContiguous 2
            if t <> 0 then memzero t 8192
            hvCpuTable <- t
        spinUnlock (hvCpuLock ())

let hvCpuEntry () = hvCpuTable + getLapicId () * 32

// XSAVE on (CR4.OSXSAVE) with XCR0 = x87|SSE|AVX as supported. Returns the
// host XCR0, or 0 when the CPU has no XSAVE (stubs then use FXSAVE).
let hvCpuXsaveEnable (stubs: int) : int =
    hvCpuidRaw stubs 1 0
    let c = hvCpuidC stubs
    if c &&& (1 <<< 26) = 0 then 0
    else
        let cr4 = cpuReadCr4 ()
        if cr4 &&& (1 <<< 18) = 0 then cpuWriteCr4 (cr4 ||| (1 <<< 18))
        hvCpuidRaw stubs 0xD 0
        let sup = hvCpuidA stubs &&& 7
        let cur = hvXgetbv stubs
        if cur &&& sup <> sup then hvXsetbv stubs (cur ||| sup)
        hvXgetbv stubs

let hvSvmCpuEnable (stubs: int) : int =
    let e = hvCpuEntry ()
    if ptrRead64 e = 1 then 1
    else
        let vmcr = cpuReadMsr hvMsrVmCr
        if vmcr &&& (1 <<< 4) <> 0 then 0
        else
            let hs = pageAlloc ()
            if hs = 0 then 0
            else
                memzero hs 4096
                let efer = cpuReadMsr hvMsrEfer
                cpuWriteMsr hvMsrEfer (efer ||| (1 <<< 12))
                cpuWriteMsr hvMsrHsavePa hs
                ptrWrite64 (e + 8) hs
                ptrWrite64 e 1
                1

let hvVmxRevision () = cpuReadMsr 0x480 &&& 0x7FFFFFFF

let hvVmxCpuEnable (stubs: int) : int =
    let e = hvCpuEntry ()
    if ptrRead64 e = 1 then 1
    else
        let fc = cpuReadMsr 0x3A
        if fc &&& 1 = 1 && fc &&& 4 = 0 then 0
        else
            if fc &&& 1 = 0 then cpuWriteMsr 0x3A (fc ||| 5)
            let cr0 = cpuReadCr0 ()
            let cr0f = (cr0 ||| (cpuReadMsr 0x486 &&& hvM32)) &&& (cpuReadMsr 0x487 &&& hvM32)
            cpuWriteCr0 cr0f
            let cr4 = cpuReadCr4 () ||| (1 <<< 13)
            let cr4f = (cr4 ||| (cpuReadMsr 0x488 &&& hvM32)) &&& (cpuReadMsr 0x489 &&& hvM32)
            cpuWriteCr4 cr4f
            let r = pageAlloc ()
            if r = 0 then 0
            else
                memzero r 4096
                ptrWrite32 r (hvVmxRevision ())
                let rc = hvVmxAddrOp stubs STUB_VMXON r
                if rc <> 0 then
                    putS "[HV] VMXON failed rc="
                    putd rc
                    nl ()
                    0
                else
                    ptrWrite64 (e + 8) r
                    ptrWrite64 e 1
                    1

// ============================================================================
// Nested page table entries (EPT and NPT use the x86-64 radix layout)
// ============================================================================

// Leaf / table entries: NPT = P|RW|US (+PS); EPT = R|W|X, WB memtype on leaves.
let hvNptTable (vendor: int) (pa: int) = pa ||| 7
let hvNptLeaf4K (vendor: int) (pa: int) =
    if vendor = HV_VMX then pa ||| (6 <<< 3) ||| 7 else pa ||| 7
let hvNptLeaf2M (vendor: int) (pa: int) = hvNptLeaf4K vendor pa ||| (1 <<< 7)

// Next level of an NPT walk, allocating a zeroed table. 0 = out of memory.
let hvNptNext (vendor: int) (entryAddr: int) : int =
    let e = ptrRead64 entryAddr
    if e &&& 7 <> 0 then e &&& ~~~0xFFF &&& ((1 <<< 52) - 1)
    else
        let t = pageAlloc ()
        if t = 0 then 0
        else
            memzero t 4096
            ptrWrite64 entryAddr (hvNptTable vendor t)
            t

// Map one 2 MiB guest-physical page. Returns 0 on allocation failure.
let hvNptMap2M (vendor: int) (root: int) (gpa: int) (hpa: int) : int =
    let pdpt = hvNptNext vendor (root + ((gpa >>> 39) &&& 511) * 8)
    if pdpt = 0 then 0
    else
        let pd = hvNptNext vendor (pdpt + ((gpa >>> 30) &&& 511) * 8)
        if pd = 0 then 0
        else
            ptrWrite64 (pd + ((gpa >>> 21) &&& 511) * 8) (hvNptLeaf2M vendor hpa)
            1

// Map one 4 KiB page (the 2 MiB slot must not be a large leaf).
let hvNptMap4K (vendor: int) (root: int) (gpa: int) (hpa: int) : int =
    let pdpt = hvNptNext vendor (root + ((gpa >>> 39) &&& 511) * 8)
    if pdpt = 0 then 0
    else
        let pd = hvNptNext vendor (pdpt + ((gpa >>> 30) &&& 511) * 8)
        if pd = 0 then 0
        else
            let pt = hvNptNext vendor (pd + ((gpa >>> 21) &&& 511) * 8)
            if pt = 0 then 0
            else
                ptrWrite64 (pt + ((gpa >>> 12) &&& 511) * 8) (hvNptLeaf4K vendor hpa)
                1

// ============================================================================
// vCPU allocation
// ============================================================================

let hvSvmSegOff (seg: int) =
    if seg < 6 then 0x400 + seg * 16
    elif seg = SEG_LDTR then 0x470
    else 0x490

let hvMsrPermClear (map: int) (msr: int) =
    let lo = msr &&& 0x1FFF
    let hi = (msr >>> 13) &&& 0x7FFFF
    let baseByte = if hi = 0 then 0 elif hi = 0x60000 then 0x800 else 0x1000
    let bit = lo * 2
    let a = map + baseByte + bit / 8
    let m = 3 <<< (bit &&& 7)
    ptrWrite8 a (ptrRead8 a &&& ~~~m)

let hvVmxMsrPermClear (map: int) (msr: int) =
    let lo = msr &&& 0x1FFF
    let hi = if msr >>> 13 = 0 then 0 else 0x400
    let a = map + hi + lo / 8
    let m = 1 <<< (lo &&& 7)
    ptrWrite8 a (ptrRead8 a &&& ~~~m)
    let w = a + 0x800
    ptrWrite8 w (ptrRead8 w &&& ~~~m)

let hvFill (a: int) (bytes: int) (v: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (a + i) v
        i <- i + 8

// MSRs that are part of the switched guest state (VMCB / VMLOAD on SVM,
// guest-state fields and MSR areas on VMX): guest access needs no exit.
let hvPassMsrs (vendor: int) (map: int) =
    let mutable i = 0
    while i < 10 do
        let m =
            if i = 0 then hvMsrStar elif i = 1 then hvMsrLstar
            elif i = 2 then hvMsrCstar elif i = 3 then hvMsrSfmask
            elif i = 4 then hvMsrKgsBase elif i = 5 then hvMsrFsBase
            elif i = 6 then hvMsrGsBase elif i = 7 then 0x174
            elif i = 8 then 0x175 else 0x176
        if vendor = HV_SVM then hvMsrPermClear map m else hvVmxMsrPermClear map m
        i <- i + 1
    // PAT: SVM g_PAT / VMX guest PAT field
    if vendor = HV_SVM then hvMsrPermClear map 0x277 else hvVmxMsrPermClear map 0x277

let hvSvmSetSegRaw (v: int) (seg: int) (sel: int) (bse: int) (limit: int) (attr: int) =
    let o = vcVmcb v + hvSvmSegOff seg
    ptrWrite16 o sel
    ptrWrite16 (o + 2) attr
    ptrWrite32 (o + 4) limit
    ptrWrite64 (o + 8) bse

let hvSvmInit (v: int) =
    let b = vcVmcb v
    memzero b 4096
    // misc1: INTR NMI SMI VINTR? (window) CPUID INVD HLT IOIO MSR SHUTDOWN
    // + PAUSE (bit 23) with a filter count: spinning vCPUs give up their turn
    let m1 = 1 ||| 2 ||| 4 ||| (1 <<< 18) ||| (1 <<< 22) ||| (1 <<< 23) ||| (1 <<< 24) ||| (1 <<< 27) ||| (1 <<< 28) ||| (1 <<< 31)
    ptrWrite32 (b + 0x0C) m1
    ptrWrite16 (b + 0x3E) 4000
    // misc2: VMRUN VMMCALL VMLOAD VMSAVE STGI CLGI SKINIT RDTSCP ICEBP MONITOR MWAIT MWAIT_COND XSETBV
    let m2 = 1 ||| 2 ||| 4 ||| 8 ||| 16 ||| 32 ||| 64 ||| 128 ||| 256 ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 13)
    ptrWrite32 (b + 0x10) m2
    ptrWrite32 (b + 0x08) (1 <<< 18)          // #MC
    hvFill (vcIoMap v) 12288 (-1)
    hvFill (vcMsrMap v) 8192 (-1)
    hvPassMsrs HV_SVM (vcMsrMap v)
    ptrWrite64 (b + 0x40) (vcIoMap v)
    ptrWrite64 (b + 0x48) (vcMsrMap v)
    ptrWrite32 (b + 0x58) 1                   // ASID
    ptrWrite8 (b + 0x5C) 1                    // flush all on the first run
    ptrWrite64 (b + 0x60) (1 <<< 24)          // V_INTR_MASKING
    ptrWrite64 (b + 0x90) 1                   // nested paging
    ptrWrite64 (b + 0xB0) (ptrRead64 (v + VC_NPTROOT))
    ptrWrite64 (b + 0x668) ((0x0007_0406 <<< 32) ||| 0x0007_0406)   // g_PAT power-on value
    ptrWrite64 (b + 0x568) ((0xFFFF <<< 16) ||| 0x0FF0)            // DR6
    ptrWrite64 (b + 0x560) 0x400                                     // DR7
    ptrWrite64 (v + VC_STUB_VMCB) b
    ptrWrite64 (v + VC_STUB_HSAVE) (vcAux v)
    memzero (vcAux v) 4096

// --- VMX ---------------------------------------------------------------------

// Allowed-0/1 adjust against a capability MSR (low = must be 1, high = may be 1)
let hvVmxAdj (want: int) (msr: int) =
    let cap = cpuReadMsr msr
    (want ||| (cap &&& hvM32)) &&& ((cap >>> 32) &&& hvM32)

let hvVmxTrue () = (cpuReadMsr 0x480 >>> 55) &&& 1

let VMX_PROC_IRQWIN = 1 <<< 2

// MSR area entries: index (u32), reserved, value (u64). Guest area (entry
// load + exit store) at aux+0, host area (exit load) at aux+0x800.
let hvVmxMsrList (i: int) =
    if i = 0 then hvMsrStar elif i = 1 then hvMsrLstar
    elif i = 2 then hvMsrCstar elif i = 3 then hvMsrSfmask
    else hvMsrKgsBase

let hvVmxSetSegRaw (v: int) (seg: int) (sel: int) (bse: int) (limit: int) (attr: int) =
    let s = ptrRead64 (v + VC_STUBS)
    let unusable = if attr &&& 0x80 = 0 && seg <> SEG_TR then 1 <<< 16 else 0
    let ar = (attr &&& 0xFF) ||| (((attr >>> 8) &&& 0xF) <<< 12) ||| unusable
    vmw s (0x800 + seg * 2) sel
    vmw s (0x6806 + seg * 2) bse
    vmw s (0x4800 + seg * 2) limit
    vmw s (0x4814 + seg * 2) ar

// Host-state fields that depend on the CPU (done at every load).
let hvVmxHostState (v: int) =
    let s = ptrRead64 (v + VC_STUBS)
    let blk = s + 0xF80
    let _ = callClosure1 (s + STUB_SYSREGS) blk
    let gdtBase = ptrRead64 (blk + 2)
    let idtBase = ptrRead64 (blk + 18)
    let tr = ptrRead64 (blk + 32) &&& 0xFFF8
    let d = gdtBase + tr
    let lo = ptrRead64 d
    let hi = ptrRead64 (d + 8)
    let trBase = ((lo >>> 16) &&& 0xFFFFFF) ||| (((lo >>> 56) &&& 0xFF) <<< 24) ||| ((hi &&& hvM32) <<< 32)
    vmw s 0x6C00 (cpuReadCr0 ())
    vmw s 0x6C02 (cpuReadCr3 ())
    vmw s 0x6C04 (cpuReadCr4 ())
    vmw s 0xC02 (cpuReadCS () &&& 0xFFF8)
    vmw s 0xC04 (ptrRead64 (blk + 40) &&& 0xFFF8)
    vmw s 0xC06 (ptrRead64 (blk + 48) &&& 0xFFF8)
    vmw s 0xC00 (ptrRead64 (blk + 56) &&& 0xFFF8)
    vmw s 0xC08 (ptrRead64 (blk + 64) &&& 0xFFF8)
    vmw s 0xC0A (ptrRead64 (blk + 72) &&& 0xFFF8)
    vmw s 0xC0C tr
    vmw s 0x6C06 (cpuReadMsr hvMsrFsBase)
    vmw s 0x6C08 (cpuReadMsr hvMsrGsBase)
    vmw s 0x6C0A trBase
    vmw s 0x6C0C gdtBase
    vmw s 0x6C0E idtBase
    vmw s 0x4C00 (cpuReadMsr 0x174)
    vmw s 0x6C10 (cpuReadMsr 0x175)
    vmw s 0x6C12 (cpuReadMsr 0x176)
    vmw s 0x2C00 (cpuReadMsr 0x277)
    vmw s 0x2C02 (cpuReadMsr hvMsrEfer)
    vmw s 0x6C16 (s + 0x100 + hvStubOff_vmx_exit)
    // host MSR values restored on exit
    let ha = vcAux v + 0x800
    let mutable i = 0
    while i < 5 do
        ptrWrite64 (ha + i * 16 + 8) (cpuReadMsr (hvVmxMsrList i))
        i <- i + 1

let hvVmxControls (v: int) =
    let s = ptrRead64 (v + VC_STUBS)
    let tru = hvVmxTrue ()
    let pinM = if tru = 1 then 0x48D else 0x481
    let procM = if tru = 1 then 0x48E else 0x482
    let exitM = if tru = 1 then 0x48F else 0x483
    let entM = if tru = 1 then 0x490 else 0x484
    // pin: external-interrupt exiting, NMI exiting, preemption timer
    let pin = hvVmxAdj (1 ||| 8 ||| 64) pinM
    vmw s 0x4000 pin
    let misc = cpuReadMsr 0x485
    ptrWrite64 (v + VC_PREEMPT) (if pin &&& 64 <> 0 then (misc &&& 31) + 1 else 0)
    // proc: HLT, MWAIT, RDPMC?, unconditional... I/O bitmaps, MSR bitmaps, MONITOR, secondary
    let proc = hvVmxAdj ((1 <<< 7) ||| (1 <<< 10) ||| (1 <<< 25) ||| (1 <<< 28) ||| (1 <<< 29) ||| (1 <<< 31)) procM
    vmw s 0x4002 (proc &&& ~~~((1 <<< 15) ||| (1 <<< 16)))
    // proc2: EPT, VPID, unrestricted guest
    let p2 = hvVmxAdj (2 ||| 32 ||| 128) 0x48B
    vmw s 0x401E p2
    vmw s 0x0000 1                            // VPID
    // exit: host 64-bit, save/load PAT, save/load EFER, save preemption timer
    let ex = hvVmxAdj ((1 <<< 9) ||| (1 <<< 18) ||| (1 <<< 19) ||| (1 <<< 20) ||| (1 <<< 21) ||| (1 <<< 22)) exitM
    vmw s 0x400C ex
    // entry: load PAT, load EFER (IA-32e bit set per entry)
    let en = hvVmxAdj ((1 <<< 14) ||| (1 <<< 15)) entM
    vmw s 0x4012 en
    vmw s 0x4004 (1 <<< 18)                   // #MC
    vmw s 0x2000 (vcIoMap v)
    vmw s 0x2002 (vcIoMap v + 4096)
    vmw s 0x2004 (vcMsrMap v)
    vmw s 0x201A (ptrRead64 (v + VC_NPTROOT) ||| 6 ||| (3 <<< 3))
    vmw s 0x2800 (-1)
    // MSR areas
    let ga = vcAux v
    let ha = vcAux v + 0x800
    let mutable i = 0
    while i < 5 do
        ptrWrite32 (ga + i * 16) (hvVmxMsrList i)
        ptrWrite32 (ha + i * 16) (hvVmxMsrList i)
        i <- i + 1
    vmw s 0x2006 ga
    vmw s 0x400E 5
    vmw s 0x200A ga
    vmw s 0x4014 5
    vmw s 0x2008 ha
    vmw s 0x4010 5
    // CR0: PG, PE, NE, CD, NW owned by us; CR4: VMXE, PAE
    vmw s 0x6000 ((1 <<< 31) ||| 1 ||| 32 ||| (1 <<< 29) ||| (1 <<< 30))
    vmw s 0x6002 ((1 <<< 13) ||| (1 <<< 5))
    vmw s 0x2804 ((0x0007_0406 <<< 32) ||| 0x0007_0406)
    vmw s 0x681A 0x400

let hvVmxInit (v: int) =
    let s = ptrRead64 (v + VC_STUBS)
    let vmcs = vcVmcb v
    memzero vmcs 4096
    ptrWrite32 vmcs (hvVmxRevision ())
    memzero (vcAux v) 4096
    hvFill (vcIoMap v) 8192 (-1)
    hvFill (vcMsrMap v) 4096 (-1)
    hvPassMsrs HV_VMX (vcMsrMap v)
    ptrWrite64 (v + VC_LOADED) 0
    ptrWrite64 (v + VC_LAUNCHED) 0

// ============================================================================
// Allocate a vCPU. NPT root must be built already. Returns 0 on failure.
// ============================================================================

let hvVcpuAlloc (vendor: int) (vm: int) (id: int) (nptRoot: int) : int =
    let raw = pageAllocContiguous VCPU_PAGES
    if raw = 0 then 0
    else
        let v = raw
        memzero v (VCPU_PAGES * 4096)
        hvStubInstall (vcStubPage v)
        ptrWrite64 (v + VC_STUBS) (vcStubPage v)
        ptrWrite64 (v + VC_VENDOR) vendor
        ptrWrite64 (v + VC_ID) id
        ptrWrite64 (v + VC_VM) vm
        ptrWrite64 (v + VC_NPTROOT) nptRoot
        ptrWrite64 (v + VC_GXSAVE) (v + 0x3000)
        ptrWrite64 (v + VC_HXSAVE) (v + 0x4000)
        // guest FPU init state: MXCSR 0x1F80, FCW 0x37F (XSTATE_BV = 0 -> init)
        ptrWrite16 (v + 0x3000) 0x37F
        ptrWrite32 (v + 0x3000 + 24) 0x1F80
        ptrWrite64 (v + VC_GXCR0) 1
        if vendor = HV_SVM then hvSvmInit v else hvVmxInit v
        v

// ============================================================================
// Guest register state (vendor-neutral accessors)
// ============================================================================

let hvGpr (v: int) (i: int) = ptrRead64 (v + i * 8)
let hvSetGpr (v: int) (i: int) (x: int) = ptrWrite64 (v + i * 8) x

let hvIsSvm (v: int) = ptrRead64 (v + VC_VENDOR) = HV_SVM
let hvS (v: int) = ptrRead64 (v + VC_STUBS)

let hvRip (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x578) else vmr (hvS v) 0x681E
let hvSetRip (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x578) x else vmw (hvS v) 0x681E x
let hvRsp (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x5D8) else vmr (hvS v) 0x681C
let hvSetRsp (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x5D8) x else vmw (hvS v) 0x681C x
let hvRflags (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x570) else vmr (hvS v) 0x6820
let hvSetRflags (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x570) x else vmw (hvS v) 0x6820 x
let hvCr0 (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x558) else ptrRead64 (v + VC_CR0SH)
let hvCr3 (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x550) else vmr (hvS v) 0x6802
let hvCr4 (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x548) else ptrRead64 (v + VC_CR4SH)
let hvCr2 (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x640) else ptrRead64 (v + VC_CR2)
// EFER as the guest sees it (SVME hidden on SVM)
let hvEfer (v: int) =
    if hvIsSvm v then ptrRead64 (vcVmcb v + 0x4D0) &&& ~~~(1 <<< 12) else ptrRead64 (v + VC_EFER)
let hvCpl (v: int) =
    if hvIsSvm v then ptrRead8 (vcVmcb v + 0x4CB)
    else (vmr (hvS v) 0x4818 >>> 5) &&& 3
let hvCsL (v: int) =
    if hvIsSvm v then (ptrRead16 (vcVmcb v + 0x412) >>> 9) &&& 1
    else (vmr (hvS v) 0x4816 >>> 13) &&& 1
let hvCsBase (v: int) = if hvIsSvm v then ptrRead64 (vcVmcb v + 0x418) else vmr (hvS v) 0x6808

// VMX: real CR0/CR4 = guest view + the bits VMX operation needs.
let hvVmxRealCr0 (x: int) =
    let f0 = cpuReadMsr 0x486 &&& hvM32
    let ug = ~~~((1 <<< 31) ||| 1)              // unrestricted guest: PG/PE free
    ((x ||| (f0 &&& ug)) ||| 32) &&& ~~~((1 <<< 29) ||| (1 <<< 30))

let hvVmxSyncEntryCtl (v: int) =
    let s = hvS v
    let en = vmr s 0x4012
    let lma = (ptrRead64 (v + VC_EFER) >>> 10) &&& 1
    let en2 = if lma = 1 then en ||| (1 <<< 9) else en &&& ~~~(1 <<< 9)
    vmw s 0x4012 en2
    // real EFER: LMA as computed, LME only while paging (VMX checks)
    vmw s 0x2806 (ptrRead64 (v + VC_EFER))

let hvSetCr0 (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x558) x
    else
        let s = hvS v
        ptrWrite64 (v + VC_CR0SH) x
        vmw s 0x6004 x
        vmw s 0x6800 (hvVmxRealCr0 x)
        let efer = ptrRead64 (v + VC_EFER)
        let pg = (x >>> 31) &&& 1
        let lme = (efer >>> 8) &&& 1
        let efer2 = if pg = 1 && lme = 1 then efer ||| (1 <<< 10) else efer &&& ~~~(1 <<< 10)
        ptrWrite64 (v + VC_EFER) efer2
        hvVmxSyncEntryCtl v

let hvSetCr3 (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x550) x else vmw (hvS v) 0x6802 x

let hvSetCr4 (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x548) x
    else
        let s = hvS v
        ptrWrite64 (v + VC_CR4SH) x
        vmw s 0x6006 x
        let f0 = cpuReadMsr 0x488 &&& hvM32
        vmw s 0x6804 (x ||| f0 ||| (1 <<< 13))

let hvSetEfer (v: int) (x: int) =
    if hvIsSvm v then
        // LMA is the CPU's; keep it, force SVME
        let cur = ptrRead64 (vcVmcb v + 0x4D0)
        let x2 = (x &&& ~~~(1 <<< 10)) ||| (cur &&& (1 <<< 10)) ||| (1 <<< 12)
        ptrWrite64 (vcVmcb v + 0x4D0) x2
    else
        let cur = ptrRead64 (v + VC_EFER)
        ptrWrite64 (v + VC_EFER) ((x &&& ~~~(1 <<< 10)) ||| (cur &&& (1 <<< 10)))
        hvVmxSyncEntryCtl v

// Full EFER (incl. LMA) for state set-up.
let hvSetEferRaw (v: int) (x: int) =
    if hvIsSvm v then ptrWrite64 (vcVmcb v + 0x4D0) (x ||| (1 <<< 12))
    else
        ptrWrite64 (v + VC_EFER) x
        hvVmxSyncEntryCtl v

let hvSetSeg (v: int) (seg: int) (sel: int) (bse: int) (limit: int) (attr: int) =
    if hvIsSvm v then hvSvmSetSegRaw v seg sel bse limit attr
    else hvVmxSetSegRaw v seg sel bse limit attr

// isIdt = 0: GDTR, 1: IDTR
let hvSetDtr (v: int) (isIdt: int) (bse: int) (limit: int) =
    if hvIsSvm v then
        let o = vcVmcb v + (if isIdt = 1 then 0x480 else 0x460)
        ptrWrite32 (o + 4) limit
        ptrWrite64 (o + 8) bse
    else
        let s = hvS v
        vmw s (if isIdt = 1 then 0x6818 else 0x6816) bse
        vmw s (if isIdt = 1 then 0x4812 else 0x4810) limit

// VMX: the remaining guest-state fields a fresh VMCS needs.
let hvVmxGuestMisc (v: int) =
    let s = hvS v
    vmw s 0x4824 0
    vmw s 0x4826 0
    vmw s 0x482A 0
    vmw s 0x6824 0
    vmw s 0x6826 0
    vmw s 0x6822 0
    vmw s 0x2802 0

// ============================================================================
// Loading on a CPU, run, exits
// ============================================================================

// Make the vCPU runnable on the current CPU. Returns 0 if virtualization
// cannot be enabled here.
let hvVcpuLoad (v: int) : int =
    let cpu0 = getLapicId () + 1
    // fast path: still on the CPU it was last loaded on (SVM: nothing to do;
    // VMX: the VMCS is still current unless hvVcpuPut cleared it)
    if ptrRead64 (v + VC_CPU) = cpu0 && (hvIsSvm v || ptrRead64 (v + VC_LOADED) = 1) then 1
    else
    hvCpuTableEnsure ()
    let s = hvS v
    let cpu = cpu0
    let hx = hvCpuXsaveEnable s
    ptrWrite64 (v + VC_HXCR0) hx
    ptrWrite64 (v + VC_USEXSAVE) (if hx <> 0 then 1 else 0)
    if ptrRead64 (v + VC_GXCR0) = 0 then ptrWrite64 (v + VC_GXCR0) 1
    if hvIsSvm v then
        let ok = hvSvmCpuEnable s
        if ok = 1 && ptrRead64 (v + VC_CPU) <> cpu then
            ptrWrite8 (vcVmcb v + 0x5C) 1     // new CPU: flush this ASID
            ptrWrite64 (v + VC_CPU) cpu
        ok
    else
        let ok = hvVmxCpuEnable s
        if ok = 0 then 0
        else
            if ptrRead64 (v + VC_LOADED) = 0 then
                let rc = hvVmxAddrOp s STUB_VMPTRLD (vcVmcb v)
                if rc = 0 then
                    if ptrRead64 (v + VC_CPU) = 0 then hvVmxControls v
                    hvVmxHostState v
                    ptrWrite64 (v + VC_LOADED) 1
                    ptrWrite64 (v + VC_CPU) cpu
            ptrRead64 (v + VC_LOADED)

// Before the VMM proc yields (it may resume on another CPU): VMX must
// VMCLEAR on the CPU that holds the VMCS. SVM needs nothing.
let hvVcpuPut (v: int) =
    if hvIsSvm v = false && ptrRead64 (v + VC_LOADED) = 1 then
        let _ = hvVmxAddrOp (hvS v) STUB_VMCLEAR (vcVmcb v)
        ptrWrite64 (v + VC_LOADED) 0
        ptrWrite64 (v + VC_LAUNCHED) 0

// --- Event injection ---------------------------------------------------------

// Can an external interrupt be delivered now (IF=1, no STI/MOV-SS shadow,
// nothing already queued for injection)?
let hvInterruptible (v: int) : int =
    if hvIsSvm v then
        let b = vcVmcb v
        if ptrRead64 (b + 0x570) &&& 0x200 = 0 then 0
        elif ptrRead64 (b + 0x68) &&& 1 <> 0 then 0
        elif ptrRead64 (b + 0xA8) &&& (1 <<< 31) <> 0 then 0
        else 1
    else
        let s = hvS v
        if vmr s 0x6820 &&& 0x200 = 0 then 0
        elif vmr s 0x4824 &&& 3 <> 0 then 0
        elif vmr s 0x4016 &&& (1 <<< 31) <> 0 then 0
        else 1

let hvEventPending (v: int) : int =
    if hvIsSvm v then (if ptrRead64 (vcVmcb v + 0xA8) &&& (1 <<< 31) <> 0 then 1 else 0)
    else (if vmr (hvS v) 0x4016 &&& (1 <<< 31) <> 0 then 1 else 0)

// type: 0 = external interrupt, 2 = NMI, 3 = exception
let hvInject (v: int) (vector: int) (typ: int) (hasErr: int) (err: int) =
    let info = (vector &&& 0xFF) ||| (typ <<< 8) ||| (hasErr <<< 11) ||| (1 <<< 31)
    if hvIsSvm v then
        ptrWrite64 (vcVmcb v + 0xA8) (info ||| ((err &&& hvM32) <<< 32))
    else
        let s = hvS v
        vmw s 0x4016 info
        if hasErr = 1 then vmw s 0x4018 err
        // a halted VMX guest must be made active to take the event
        vmw s 0x4826 0

let hvInjectIrq (v: int) (vector: int) = hvInject v vector 0 0 0
let hvInjectGp (v: int) = hvInject v 13 3 1 0
let hvInjectUd (v: int) = hvInject v 6 3 0 0

// Exit when the guest can take an interrupt.
let hvIrqWindow (v: int) (on: int) =
    if ptrRead64 (v + VC_IRQWIN) <> on then
        ptrWrite64 (v + VC_IRQWIN) on
        if hvIsSvm v then
            let b = vcVmcb v
            let m1 = ptrRead32 (b + 0x0C)
            let vi = ptrRead64 (b + 0x60)
            if on = 1 then
                ptrWrite32 (b + 0x0C) (m1 ||| 16)
                ptrWrite64 (b + 0x60) (vi ||| 256 ||| (15 <<< 16) ||| (1 <<< 20))
            else
                ptrWrite32 (b + 0x0C) (m1 &&& ~~~16)
                ptrWrite64 (b + 0x60) (vi &&& ~~~(256 ||| (15 <<< 16) ||| (1 <<< 20)))
        else
            let s = hvS v
            let p = vmr s 0x4002
            vmw s 0x4002 (if on = 1 then p ||| VMX_PROC_IRQWIN else p &&& ~~~VMX_PROC_IRQWIN)

// --- Exit decoding ---------------------------------------------------------

let hvSetExit (v: int) (code: int) (q1: int) (q2: int) =
    ptrWrite64 (v + VC_EXIT) code
    ptrWrite64 (v + VC_Q1) q1
    ptrWrite64 (v + VC_Q2) q2

// An event interrupted by the exit is re-queued for the next entry.
let hvSvmReinject (b: int) =
    let ii = ptrRead64 (b + 0x88)
    if ii &&& (1 <<< 31) <> 0 then ptrWrite64 (b + 0xA8) ii

let hvSvmDecode (v: int) =
    let b = vcVmcb v
    let code = ptrRead64 (b + 0x70)
    let i1 = ptrRead64 (b + 0x78)
    let i2 = ptrRead64 (b + 0x80)
    ptrWrite64 (v + VC_RAW) code
    ptrWrite64 (v + VC_NRIP) (ptrRead64 (b + 0xC8))
    hvSvmReinject b
    if ptrRead8 (b + 0x5C) <> 0 then ptrWrite8 (b + 0x5C) 0
    if code = 0x78 then hvSetExit v HX_HLT 0 0
    elif code = 0x7B then
        let sz = (i1 >>> 4) &&& 7
        let isIn = i1 &&& 1
        let str = (i1 >>> 2) &&& 1
        let rep = (i1 >>> 3) &&& 1
        hvSetExit v HX_IO ((i1 >>> 16) &&& 0xFFFF) (sz ||| (isIn <<< 8) ||| (str <<< 9) ||| (rep <<< 10))
    elif code = 0x7C then
        let msr = ptrRead64 (v + 8) &&& hvM32
        hvSetExit v (if i1 = 1 then HX_WRMSR else HX_RDMSR) msr 0
    elif code = 0x72 then hvSetExit v HX_CPUID 0 0
    elif code = 0x400 then
        let w = (i1 >>> 1) &&& 1
        let f = (i1 >>> 4) &&& 1
        hvSetExit v HX_NPF i2 (w ||| (f <<< 1))
    elif code = 0x60 then hvSetExit v HX_INTR 0 0
    elif code = 0x64 then hvSetExit v HX_IRQWIN 0 0
    elif code = 0x7F then hvSetExit v HX_SHUTDOWN 0 0
    elif code = 0x8D then hvSetExit v HX_XSETBV 0 0
    elif code = 0x81 then hvSetExit v HX_VMCALL 0 0
    elif code = 0x61 then hvSetExit v HX_NMI 0 0
    elif code = 0x62 then hvSetExit v HX_INTR 0 0
    elif code = 0x76 then hvSetExit v HX_INVD 0 0
    elif code = 0x77 then hvSetExit v HX_PAUSE 0 0
    elif code >= 0x80 && code <= 0x8C then hvSetExit v HX_UD code 0
    elif code >= 0x40 && code < 0x60 then hvSetExit v HX_EXC (code - 0x40) i1
    elif code = -1 then hvSetExit v HX_FAIL 0 0
    else hvSetExit v HX_OTHER code i1

// VMX: re-queue an event cut short by the exit.
let hvVmxReinject (s: int) =
    let idt = vmr s 0x4408
    if idt &&& (1 <<< 31) <> 0 then
        vmw s 0x4016 (idt &&& ~~~(1 <<< 12))
        if idt &&& (1 <<< 11) <> 0 then vmw s 0x4018 (vmr s 0x440A)
        let typ = (idt >>> 8) &&& 7
        if typ = 4 || typ = 5 || typ = 6 then vmw s 0x401A (vmr s 0x440C)

let hvVmxDecode (v: int) =
    let s = hvS v
    let reason = vmr s 0x4402
    let basic = reason &&& 0xFFFF
    let q = vmr s 0x6400
    ptrWrite64 (v + VC_RAW) reason
    ptrWrite64 (v + VC_RAWQUAL) q
    ptrWrite64 (v + VC_NRIP) (vmr s 0x681E + vmr s 0x440C)
    hvVmxReinject s
    if reason &&& (1 <<< 31) <> 0 then hvSetExit v HX_FAIL basic q
    elif basic = 12 then hvSetExit v HX_HLT 0 0
    elif basic = 30 then
        let sz = (q &&& 7) + 1
        let isIn = (q >>> 3) &&& 1
        let str = (q >>> 4) &&& 1
        let rep = (q >>> 5) &&& 1
        hvSetExit v HX_IO ((q >>> 16) &&& 0xFFFF) (sz ||| (isIn <<< 8) ||| (str <<< 9) ||| (rep <<< 10))
    elif basic = 31 then hvSetExit v HX_RDMSR (ptrRead64 (v + 8) &&& hvM32) 0
    elif basic = 32 then hvSetExit v HX_WRMSR (ptrRead64 (v + 8) &&& hvM32) 0
    elif basic = 10 then hvSetExit v HX_CPUID 0 0
    elif basic = 48 then
        let w = (q >>> 1) &&& 1
        let f = (q >>> 2) &&& 1
        hvSetExit v HX_NPF (vmr s 0x2400) (w ||| (f <<< 1))
    elif basic = 1 then hvSetExit v HX_INTR 0 0
    elif basic = 7 then hvSetExit v HX_IRQWIN 0 0
    elif basic = 2 then hvSetExit v HX_SHUTDOWN 0 0
    elif basic = 55 then hvSetExit v HX_XSETBV 0 0
    elif basic = 18 then hvSetExit v HX_VMCALL 0 0
    elif basic = 52 then hvSetExit v HX_PREEMPT 0 0
    elif basic = 28 then hvSetExit v HX_CR (q &&& 0xFFFF) ((q >>> 16) &&& 0xFFFF)
    elif basic = 3 then hvSetExit v HX_INIT 0 0
    elif basic = 4 then hvSetExit v HX_SIPI (q &&& 0xFF) 0
    elif basic = 40 then hvSetExit v HX_PAUSE 0 0
    elif basic = 13 then hvSetExit v HX_INVD 0 0
    elif (basic >= 19 && basic <= 27) || basic = 36 || basic = 39 || basic = 51 || basic = 50 || basic = 53 then hvSetExit v HX_UD basic 0
    elif basic = 0 then
        let ii = vmr s 0x4404
        if (ii >>> 8) &&& 7 = 2 then hvSetExit v HX_NMI 0 0
        else hvSetExit v HX_EXC (ii &&& 0xFF) (vmr s 0x4406)
    else hvSetExit v HX_OTHER basic q

// VMX MOV to/from CR0/CR4 for the owned bits: emulated here, never seen by
// the VMM. Returns 1 if handled.
let hvVmxCrAccess (v: int) : int =
    let q = ptrRead64 (v + VC_Q1)
    let cr = q &&& 15
    let typ = (q >>> 4) &&& 3
    let gpr = (q >>> 8) &&& 15
    let rip = hvRip v
    let nrip = ptrRead64 (v + VC_NRIP)
    if typ = 0 then
        let x = if gpr = GR_RSP then hvRsp v else hvGpr v gpr
        if cr = 0 then hvSetCr0 v x
        elif cr = 4 then hvSetCr4 v x
        else ()
        hvSetRip v nrip
        1
    elif typ = 1 then
        let x = if cr = 0 then hvCr0 v elif cr = 4 then hvCr4 v else 0
        if gpr = GR_RSP then hvSetRsp v x else hvSetGpr v gpr x
        hvSetRip v nrip
        1
    elif typ = 2 then
        hvSetCr0 v (hvCr0 v &&& ~~~8)
        hvSetRip v nrip
        1
    else
        let src = (ptrRead64 (v + VC_Q2)) &&& 15
        hvSetCr0 v ((hvCr0 v &&& ~~~14) ||| (src &&& 15) ||| (hvCr0 v &&& 1))
        hvSetRip v nrip
        if rip = 0 then 0 else 1

// Run the guest until an exit the VMM must see. tscLimit (absolute TSC, 0 =
// none) bounds the run: VMX uses the preemption timer, SVM a host LAPIC
// one-shot (vector 48; its ISR only EOIs when it interrupts kernel code)
// which forces an INTR exit. Returns the HX_* code.
let hvVcpuRun (v: int) (tscLimit: int) : int =
    let s = hvS v
    let mutable code = HX_NONE
    while code = HX_NONE do
        if hvIsSvm v then
            if tscLimit > 0 then
                let d = tscLimit - cpuRdtsc ()
                let cnt = if d <= 0 then 1 else tscToLapic d
                lapicOneShot (if cnt < 1 then 1 elif cnt > 0x7FFFFFFF then 0x7FFFFFFF else cnt)
            let _ = callClosure1 (s + STUB_SVMRUN) v
            if tscLimit > 0 then ptrWrite32 lapicInitCount 0
            ptrWrite64 (v + VC_EXITS) (ptrRead64 (v + VC_EXITS) + 1)
            hvSvmDecode v
            code <- ptrRead64 (v + VC_EXIT)
        else
            let shift = ptrRead64 (v + VC_PREEMPT)
            if shift > 0 then
                let d = if tscLimit > 0 then tscLimit - cpuRdtsc () else (1 <<< 40)
                let t = if d <= 0 then 0 else d >>> (shift - 1)
                vmw s 0x482E (if t > 0x7FFFFFFF then 0x7FFFFFFF else t)
            let rc = callClosure1 (s + STUB_VMXRUN) v
            ptrWrite64 (v + VC_EXITS) (ptrRead64 (v + VC_EXITS) + 1)
            if rc <> 0 then
                ptrWrite64 (v + VC_ENTRYFAIL) (vmr s 0x4400)
                hvSetExit v HX_FAIL (vmr s 0x4400) (ptrRead64 (v + VC_FAILFL))
                code <- HX_FAIL
            else
                hvVmxDecode v
                let c = ptrRead64 (v + VC_EXIT)
                if c = HX_CR then
                    if hvVmxCrAccess v = 0 then code <- HX_CR
                else code <- c
    code

// Advance RIP past the exiting instruction.
let hvSkip (v: int) =
    let n = ptrRead64 (v + VC_NRIP)
    if n <> 0 then hvSetRip v n
    // the STI / MOV SS shadow ends with the emulated instruction
    if hvIsSvm v then
        let b = vcVmcb v
        ptrWrite64 (b + 0x68) (ptrRead64 (b + 0x68) &&& ~~~1)
    else
        let s = hvS v
        let ib = vmr s 0x4824
        if ib &&& 3 <> 0 then vmw s 0x4824 (ib &&& ~~~3)

// Guest XCR0 for XSETBV exits (validated by the VMM).
let hvSetXcr0 (v: int) (x: int) = ptrWrite64 (v + VC_GXCR0) x

// --- Initial CPU states ----------------------------------------------------

// 64-bit long mode, flat segments per the Linux 64-bit boot protocol:
// CS = 0x10, DS/ES/SS = 0x18, paging on with guest page tables at cr3.
let hvSetupLongMode (v: int) (rip: int) (rsp: int) (cr3: int) (gdt: int) =
    let code64 = 0x9B ||| (1 <<< 9) ||| (1 <<< 11)
    let data = 0x93 ||| (1 <<< 10) ||| (1 <<< 11)
    hvSetSeg v SEG_CS 0x10 0 hvM32 code64
    hvSetSeg v SEG_DS 0x18 0 hvM32 data
    hvSetSeg v SEG_ES 0x18 0 hvM32 data
    hvSetSeg v SEG_SS 0x18 0 hvM32 data
    hvSetSeg v SEG_FS 0x18 0 hvM32 data
    hvSetSeg v SEG_GS 0x18 0 hvM32 data
    hvSetSeg v SEG_TR 0 0 0x67 0x8B
    hvSetSeg v SEG_LDTR 0 0 0xFFFF 0x82
    hvSetDtr v 0 gdt 0x1F
    hvSetDtr v 1 0 0
    if hvIsSvm v = false then hvVmxGuestMisc v
    hvSetEferRaw v ((1 <<< 8) ||| (1 <<< 10))
    hvSetCr4 v 0x20
    hvSetCr3 v cr3
    hvSetCr0 v ((1 <<< 31) ||| 0x33)
    hvSetRip v rip
    hvSetRsp v rsp
    hvSetRflags v 2

// Real mode at cs:ip (AP start after SIPI: cs = vector << 8, ip = 0).
let hvSetupRealMode (v: int) (csSel: int) (ip: int) =
    let dataRm = 0x93
    hvSetSeg v SEG_CS csSel (csSel <<< 4) 0xFFFF 0x9B
    hvSetSeg v SEG_DS 0 0 0xFFFF dataRm
    hvSetSeg v SEG_ES 0 0 0xFFFF dataRm
    hvSetSeg v SEG_SS 0 0 0xFFFF dataRm
    hvSetSeg v SEG_FS 0 0 0xFFFF dataRm
    hvSetSeg v SEG_GS 0 0 0xFFFF dataRm
    hvSetSeg v SEG_TR 0 0 0xFFFF 0x8B
    hvSetSeg v SEG_LDTR 0 0 0xFFFF 0x82
    hvSetDtr v 0 0 0xFFFF
    hvSetDtr v 1 0 0xFFFF
    if hvIsSvm v = false then hvVmxGuestMisc v
    hvSetEferRaw v 0
    hvSetCr4 v 0
    hvSetCr3 v 0
    hvSetCr0 v 0x10
    hvSetRip v ip
    hvSetRsp v 0
    hvSetRflags v 2

// Guest reset (reboot): drop pending events, interrupt shadow, GPRs, XCR0.
let hvVcpuResetState (v: int) =
    let mutable i = 0
    while i < 16 do
        ptrWrite64 (v + i * 8) 0
        i <- i + 1
    ptrWrite64 (v + VC_GXCR0) 1
    // FPU back to init state: XRSTOR would #GP on XSTATE_BV bits beyond XCR0 = 1
    let gx = ptrRead64 (v + VC_GXSAVE)
    memzero gx 4096
    ptrWrite16 gx 0x37F
    ptrWrite32 (gx + 24) 0x1F80
    hvIrqWindow v 0
    if hvIsSvm v then
        ptrWrite64 (vcVmcb v + 0xA8) 0
        ptrWrite64 (vcVmcb v + 0x68) 0
    else
        let s = hvS v
        vmw s 0x4016 0
        vmw s 0x4824 0

// Free a vCPU block (VMX: VMCLEAR first, on the CPU that holds it)
let hvVcpuFree (v: int) =
    hvVcpuPut v
    let mutable i = 0
    while i < VCPU_PAGES do
        pageFree (v + i * 4096)
        i <- i + 1

// Free an NPT/EPT tree (not the memory it maps)
let hvNptPresent (e: int) = e &&& 7 <> 0
let hvNptAddr (e: int) = e &&& ((1 <<< 52) - 4096)
let hvNptFreePd (pd: int) =
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (pd + i * 8)
        if hvNptPresent e && e &&& 0x80 = 0 then pageFree (hvNptAddr e)
        i <- i + 1
    pageFree pd
let hvNptFree (root: int) =
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (root + i * 8)
        if hvNptPresent e then
            let pdpt = hvNptAddr e
            let mutable j = 0
            while j < 512 do
                let f = ptrRead64 (pdpt + j * 8)
                if hvNptPresent f && f &&& 0x80 = 0 then hvNptFreePd (hvNptAddr f)
                j <- j + 1
            pageFree pdpt
        i <- i + 1
    pageFree root
