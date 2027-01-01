[<AutoOpen>]
module Vmx

// ============================================================================
// Hypervisor CPU layer (track H): AMD SVM and Intel VMX behind one vCPU
// interface. Nothing vendor-specific leaks above this file: services/virtualization/hv_vmm.fs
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
// World switches use raw entry stubs from scripts/hv_stubs.S.
// ============================================================================

// --- 64-bit constants (hex >= 0x80000000 would sign-extend as an int32
// literal, so they are built from halves) ---
let hvM32 = 0xFFFFFFFFL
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
let VC_PREEMPT = 0x1A8    // VMX: admitted preemption-timer rate shift
let VC_TIMER_END = 0x1B8  // SVM: armed host one-shot deadline, zero when unloaded
let private VC_TSC_OFFSET = 0x1C0<bytes>
let private VC_DR_ADDR = 0x280<bytes>    // DR0..DR3, switched by the entry stubs
let private VC_DR6 = 0x2A0<bytes>        // VMX DR6 (SVM uses the VMCB)
let private VC_EXIT_HISTOGRAM = 0x300<bytes>
let VC_SCR = 0xF00        // scratch for helper stubs (64 bytes)

let VCPU_PAGES = 11
let vcVmcb (v: KPtr) = kAdd v 0x1000<bytes>
let vcAux (v: KPtr) = kAdd v 0x2000<bytes>
let vcMsrMap (v: KPtr) = kAdd v 0x5000<bytes>
let vcIoMap (v: KPtr) = kAdd v 0x7000<bytes>
let vcStubPage (v: KPtr) = kAdd v 0xA000<bytes>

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
let HX_REASON_COUNT = HX_UD + 1

let hvVcpuExitReason (v: KPtr) (code: int) =
    kRd64 v (VC_EXIT_HISTOGRAM + code * 8<bytes>)

let hvVcpuResetExitStats (v: KPtr) =
    kWr64 v (VC_EXITS * 1<bytes>) 0L
    kZero (kAdd v VC_EXIT_HISTOGRAM) (HX_REASON_COUNT * 8<bytes>)

let private hvCountExit (v: KPtr) (code: int) =
    let off = VC_EXIT_HISTOGRAM + code * 8<bytes>
    kWr64 v off (kRd64 v off + 1L)
    kWr64 v (VC_EXITS * 1<bytes>) (kRd64 v (VC_EXITS * 1<bytes>) + 1L)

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
let HV_ARM64_EL2 = 3

// Per-CPU virtualization state, one 32-byte entry per LAPIC ID (256):
// +0 enabled (1), +8 SVM HSAVE / VMX VMXON region, +16 VMX: current vCPU.
// CPU state, not a device: shared by all VMM procs,
// published once under the page allocator lock.
let mutable hvCpuTable : KPtr = kptrNull

// The stubs expect their argument in RSI on both compiler ABIs.
let hvInvoke (slot: KPtr) (arg: int64) : int64 =
    callCode2 (codeOf (kRd64 slot 8<bytes>)) 0L arg

// CPUID through a private stub page (block at stub page + 0xF00).
let hvCpuidRaw (stubs: KPtr) (leaf: int) (sub: int) =
    let b = kAdd stubs 0xF00<bytes>
    kWr64 b 0<bytes> (int64 leaf)
    kWr64 b 8<bytes> (int64 sub)
    let _ = hvInvoke (kAdd stubs 0x60<bytes>) (int64 b)
    ()
let hvCpuidA (stubs: KPtr) = kRd64 stubs 0xF10<bytes> &&& hvM32
let hvCpuidB (stubs: KPtr) = kRd64 stubs 0xF18<bytes> &&& hvM32
let hvCpuidC (stubs: KPtr) = kRd64 stubs 0xF20<bytes> &&& hvM32
let hvCpuidD (stubs: KPtr) = kRd64 stubs 0xF28<bytes> &&& hvM32

// Which extension this CPU has (static; needs no stub page): ARM64 EL2 is checked
// first, then Intel VMX / AMD SVM via CPUID on x86_64.
let hvEl2Available () = ArchHv.el2Available ()

let hvHwVendor () =
    if ArchHv.el2Available () then HV_ARM64_EL2
    else
        let ecx1 = cpuCpuid 1
        if ecx1 &&& (1 <<< 5) <> 0 then HV_VMX
        else
            let ecx2 = cpuCpuid ((0x8000 <<< 16) ||| 1)
            if ecx2 &&& (1 <<< 2) <> 0 then HV_SVM else HV_NONE

let hvSupported () = hvHwVendor () <> HV_NONE
// GENERATED by scripts/hv_stubs.sh from scripts/hv_stubs.S
let hvStubOff_hv_cpuid = 0x52C
let hvStubOff_hv_end = 0x716
let hvStubOff_hv_invept = 0x5C8
let hvStubOff_hv_sysregs = 0x546
let hvStubOff_hv_tguest = 0x5E5
let hvStubOff_hv_vmclear = 0x5C2
let hvStubOff_hv_vmptrld = 0x5BD
let hvStubOff_hv_vmread = 0x5A8
let hvStubOff_hv_vmwrite = 0x59C
let hvStubOff_hv_vmxon = 0x5B7
let hvStubOff_hv_xgetbv = 0x57D
let hvStubOff_hv_xsetbv = 0x58A
let hvStubOff_svm_run = 0x0
let hvStubOff_vmx_exit = 0x419
let hvStubOff_vmx_run = 0x224
let hvStubBytes = [|
    83; 85; 65; 84; 65; 85; 65; 86; 65; 87; 156; 15; 1; 221; 251; 72; 131; 190; 208; 0; 0; 0; 0; 116;
    72; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33;
    72; 139; 134; 168; 0; 0; 0; 72; 59; 134; 176; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49;
    201; 15; 1; 209; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72;
    15; 174; 41; 235; 22; 72; 139; 142; 200; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 192; 0; 0; 0; 72;
    15; 174; 9; 15; 33; 249; 81; 185; 0; 4; 0; 0; 15; 35; 249; 15; 33; 241; 81; 15; 33; 193; 81; 72;
    139; 142; 128; 2; 0; 0; 15; 35; 193; 15; 33; 201; 81; 72; 139; 142; 136; 2; 0; 0; 15; 35; 201; 15;
    33; 209; 81; 72; 139; 142; 144; 2; 0; 0; 15; 35; 209; 15; 33; 217; 81; 72; 139; 142; 152; 2; 0; 0;
    15; 35; 217; 72; 139; 134; 136; 0; 0; 0; 15; 1; 219; 72; 139; 134; 128; 0; 0; 0; 15; 1; 218; 72;
    139; 14; 72; 137; 136; 248; 5; 0; 0; 86; 72; 139; 78; 8; 72; 139; 86; 16; 72; 139; 94; 24; 72; 139;
    110; 40; 72; 139; 126; 56; 76; 139; 70; 64; 76; 139; 78; 72; 76; 139; 86; 80; 76; 139; 94; 88; 76;
    139; 102; 96; 76; 139; 110; 104; 76; 139; 118; 112; 76; 139; 126; 120; 72; 139; 118; 48; 15; 1;
    216; 72; 135; 52; 36; 72; 137; 78; 8; 72; 137; 86; 16; 72; 137; 94; 24; 72; 137; 110; 40; 72; 137;
    126; 56; 76; 137; 70; 64; 76; 137; 78; 72; 76; 137; 86; 80; 76; 137; 94; 88; 76; 137; 102; 96; 76;
    137; 110; 104; 76; 137; 118; 112; 76; 137; 126; 120; 143; 70; 48; 72; 139; 136; 248; 5; 0; 0; 72;
    137; 14; 15; 1; 219; 72; 139; 134; 136; 0; 0; 0; 15; 1; 218; 15; 33; 217; 72; 137; 142; 152; 2; 0;
    0; 89; 15; 35; 217; 15; 33; 209; 72; 137; 142; 144; 2; 0; 0; 89; 15; 35; 209; 15; 33; 201; 72; 137;
    142; 136; 2; 0; 0; 89; 15; 35; 201; 15; 33; 193; 72; 137; 142; 128; 2; 0; 0; 89; 15; 35; 193; 89;
    15; 35; 241; 89; 15; 35; 249; 72; 131; 190; 208; 0; 0; 0; 0; 116; 72; 72; 139; 142; 192; 0; 0; 0;
    184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33; 72; 139; 134; 176; 0; 0; 0; 72;
    59; 134; 168; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49; 201; 15; 1; 209; 72; 139; 142;
    200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 41; 235; 22; 72; 139;
    142; 192; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 200; 0; 0; 0; 72; 15; 174; 9; 15; 1; 220; 157; 49;
    192; 65; 95; 65; 94; 65; 93; 65; 92; 93; 91; 195; 83; 85; 65; 84; 65; 85; 65; 86; 65; 87; 156; 250;
    72; 131; 190; 208; 0; 0; 0; 0; 116; 72; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186;
    255; 255; 255; 255; 72; 15; 174; 33; 72; 139; 134; 168; 0; 0; 0; 72; 59; 134; 176; 0; 0; 0; 116;
    12; 72; 137; 194; 72; 193; 234; 32; 49; 201; 15; 1; 209; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255;
    255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 41; 235; 22; 72; 139; 142; 200; 0; 0; 0; 72; 15;
    174; 1; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 9; 15; 33; 249; 81; 185; 0; 4; 0; 0; 15; 35; 249;
    15; 33; 241; 81; 72; 139; 142; 160; 2; 0; 0; 15; 35; 241; 15; 33; 193; 81; 72; 139; 142; 128; 2; 0;
    0; 15; 35; 193; 15; 33; 201; 81; 72; 139; 142; 136; 2; 0; 0; 15; 35; 201; 15; 33; 209; 81; 72; 139;
    142; 144; 2; 0; 0; 15; 35; 209; 15; 33; 217; 81; 72; 139; 142; 152; 2; 0; 0; 15; 35; 217; 72; 139;
    134; 144; 0; 0; 0; 15; 34; 208; 86; 72; 199; 192; 20; 108; 0; 0; 15; 121; 196; 72; 131; 190; 160;
    0; 0; 0; 0; 72; 139; 6; 72; 139; 78; 8; 72; 139; 86; 16; 72; 139; 94; 24; 72; 139; 110; 40; 72;
    139; 126; 56; 76; 139; 70; 64; 76; 139; 78; 72; 76; 139; 86; 80; 76; 139; 94; 88; 76; 139; 102; 96;
    76; 139; 110; 104; 76; 139; 118; 112; 76; 139; 126; 120; 72; 139; 118; 48; 117; 5; 15; 1; 194; 235;
    3; 15; 1; 195; 156; 72; 139; 116; 36; 8; 143; 134; 184; 0; 0; 0; 72; 131; 196; 8; 15; 33; 217; 72;
    137; 142; 152; 2; 0; 0; 89; 15; 35; 217; 15; 33; 209; 72; 137; 142; 144; 2; 0; 0; 89; 15; 35; 209;
    15; 33; 201; 72; 137; 142; 136; 2; 0; 0; 89; 15; 35; 201; 15; 33; 193; 72; 137; 142; 128; 2; 0; 0;
    89; 15; 35; 193; 15; 33; 241; 72; 137; 142; 160; 2; 0; 0; 89; 15; 35; 241; 89; 15; 35; 249; 72;
    131; 190; 208; 0; 0; 0; 0; 116; 72; 72; 139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255;
    255; 255; 255; 72; 15; 174; 33; 72; 139; 134; 176; 0; 0; 0; 72; 59; 134; 168; 0; 0; 0; 116; 12; 72;
    137; 194; 72; 193; 234; 32; 49; 201; 15; 1; 209; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255;
    255; 186; 255; 255; 255; 255; 72; 15; 174; 41; 235; 22; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 1;
    72; 139; 142; 200; 0; 0; 0; 72; 15; 174; 9; 157; 184; 1; 0; 0; 0; 233; 8; 1; 0; 0; 72; 135; 52; 36;
    72; 137; 6; 72; 137; 78; 8; 72; 137; 86; 16; 72; 137; 94; 24; 72; 137; 110; 40; 72; 137; 126; 56;
    76; 137; 70; 64; 76; 137; 78; 72; 76; 137; 86; 80; 76; 137; 94; 88; 76; 137; 102; 96; 76; 137; 110;
    104; 76; 137; 118; 112; 76; 137; 126; 120; 143; 70; 48; 15; 32; 208; 72; 137; 134; 144; 0; 0; 0;
    72; 199; 134; 160; 0; 0; 0; 1; 0; 0; 0; 15; 33; 217; 72; 137; 142; 152; 2; 0; 0; 89; 15; 35; 217;
    15; 33; 209; 72; 137; 142; 144; 2; 0; 0; 89; 15; 35; 209; 15; 33; 201; 72; 137; 142; 136; 2; 0; 0;
    89; 15; 35; 201; 15; 33; 193; 72; 137; 142; 128; 2; 0; 0; 89; 15; 35; 193; 15; 33; 241; 72; 137;
    142; 160; 2; 0; 0; 89; 15; 35; 241; 89; 15; 35; 249; 72; 131; 190; 208; 0; 0; 0; 0; 116; 72; 72;
    139; 142; 192; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174; 33; 72; 139;
    134; 176; 0; 0; 0; 72; 59; 134; 168; 0; 0; 0; 116; 12; 72; 137; 194; 72; 193; 234; 32; 49; 201; 15;
    1; 209; 72; 139; 142; 200; 0; 0; 0; 184; 255; 255; 255; 255; 186; 255; 255; 255; 255; 72; 15; 174;
    41; 235; 22; 72; 139; 142; 192; 0; 0; 0; 72; 15; 174; 1; 72; 139; 142; 200; 0; 0; 0; 72; 15; 174;
    9; 157; 49; 192; 65; 95; 65; 94; 65; 93; 65; 92; 93; 91; 195; 83; 139; 6; 139; 78; 8; 15; 162; 72;
    137; 70; 16; 72; 137; 94; 24; 72; 137; 78; 32; 72; 137; 86; 40; 91; 195; 15; 1; 6; 15; 1; 78; 16;
    49; 192; 102; 15; 0; 200; 72; 137; 70; 32; 102; 140; 208; 72; 137; 70; 40; 102; 140; 216; 72; 137;
    70; 48; 102; 140; 192; 72; 137; 70; 56; 102; 140; 224; 72; 137; 70; 64; 102; 140; 232; 72; 137; 70;
    72; 49; 192; 195; 49; 201; 15; 1; 208; 72; 193; 226; 32; 72; 9; 208; 195; 72; 137; 240; 72; 137;
    242; 72; 193; 234; 32; 49; 201; 15; 1; 209; 49; 192; 195; 72; 139; 6; 72; 139; 78; 8; 15; 121; 193;
    235; 41; 72; 139; 14; 15; 120; 200; 72; 199; 70; 8; 0; 0; 0; 0; 195; 243; 15; 199; 54; 235; 20; 15;
    199; 54; 235; 15; 102; 15; 199; 54; 235; 9; 72; 139; 6; 102; 15; 56; 128; 70; 8; 184; 0; 0; 0; 0;
    115; 5; 184; 1; 0; 0; 0; 117; 5; 184; 2; 0; 0; 0; 195; 72; 141; 53; 234; 0; 0; 0; 232; 205; 0; 0;
    0; 185; 0; 0; 0; 128; 15; 162; 72; 141; 5; 165; 0; 0; 0; 72; 199; 199; 0; 148; 0; 0; 102; 137; 7;
    102; 199; 71; 2; 16; 0; 102; 199; 71; 4; 0; 142; 72; 193; 232; 16; 102; 137; 71; 6; 72; 193; 232;
    16; 137; 71; 8; 199; 71; 12; 0; 0; 0; 0; 15; 1; 29; 154; 0; 0; 0; 185; 15; 8; 0; 0; 184; 255; 1; 0;
    0; 49; 210; 15; 48; 185; 50; 8; 0; 0; 184; 64; 0; 4; 0; 15; 48; 15; 49; 72; 193; 226; 32; 72; 9;
    208; 72; 5; 0; 45; 49; 1; 72; 137; 194; 72; 193; 234; 32; 185; 224; 6; 0; 0; 15; 48; 251; 244; 128;
    61; 89; 0; 0; 0; 0; 116; 246; 184; 0; 0; 192; 254; 199; 0; 1; 0; 0; 0; 139; 88; 16; 129; 251; 17;
    0; 23; 0; 117; 12; 72; 141; 53; 89; 0; 0; 0; 232; 40; 0; 0; 0; 72; 141; 53; 100; 0; 0; 0; 232; 28;
    0; 0; 0; 250; 244; 198; 5; 32; 0; 0; 0; 1; 80; 81; 82; 185; 11; 8; 0; 0; 49; 192; 49; 210; 15; 48;
    90; 89; 88; 72; 207; 102; 186; 248; 3; 172; 132; 192; 116; 3; 238; 235; 248; 195; 0; 255; 15; 0;
    144; 0; 0; 0; 0; 0; 0; 72; 86; 84; 69; 83; 84; 32; 103; 117; 101; 115; 116; 32; 97; 108; 105; 118;
    101; 10; 0; 72; 86; 84; 69; 83; 84; 32; 105; 111; 97; 112; 105; 99; 32; 109; 109; 105; 111; 32; 79;
    75; 10; 0; 72; 86; 84; 69; 83; 84; 32; 116; 105; 109; 101; 114; 32; 105; 114; 113; 32; 79; 75; 10; 0    |]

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

let hvStubSet (page: KPtr) (slot: int) (off: int) =
    kWr64 page (slot * 1<bytes>) 0L
    kWrPtr page ((slot + 8) * 1<bytes>) (kAdd page ((0x100 + off) * 1<bytes>))

let hvStubInstall (page: KPtr) =
    let n = Array.length hvStubBytes
    let mutable i = 0
    while i < n do
        kWr8 page ((0x100 + i) * 1<bytes>) hvStubBytes.[i]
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

let hvVmxAddrOp (stubs: KPtr) (slot: int) (pa: PAddr) : int =
    kWr64 stubs 0xF00<bytes> (int64 pa)
    int (hvInvoke (kAdd stubs (slot * 1<bytes>)) (int64 (kAdd stubs 0xF00<bytes>)))

let vmw (stubs: KPtr) (field: int) (value: int64) =
    kWr64 stubs 0xF40<bytes> (int64 field)
    kWr64 stubs 0xF48<bytes> value
    if hvInvoke (kAdd stubs (STUB_VMWRITE * 1<bytes>)) (int64 (kAdd stubs 0xF40<bytes>)) <> 0L then
        kernelPanic "HV: VMWRITE failed"

let vmr (stubs: KPtr) (field: int) : int64 =
    kWr64 stubs 0xF40<bytes> (int64 field)
    hvInvoke (kAdd stubs (STUB_VMREAD * 1<bytes>)) (int64 (kAdd stubs 0xF40<bytes>))

let vmrI (stubs: KPtr) (field: int) : int = int (vmr stubs field &&& hvM32)

let hvXgetbv (stubs: KPtr) = hvInvoke (kAdd stubs (STUB_XGETBV * 1<bytes>)) 0L
let hvXsetbv (stubs: KPtr) (v: int64) =
    let _ = hvInvoke (kAdd stubs (STUB_XSETBV * 1<bytes>)) v
    ()

// ============================================================================
// Per-CPU enable (lazy: on whatever CPU a vCPU is about to run)
// ============================================================================

let hvCpuTableEnsure () =
    if kIsNull hvCpuTable then
        let t = pageAllocContiguousK 2
        if not (kIsNull t) then
            kZero t 8192<bytes>
            // The allocator lock serializes publication; allocation itself must
            // happen outside it because pageAllocContiguousK takes that lock.
            pageLockTake ()
            let installed = kIsNull hvCpuTable
            if installed then hvCpuTable <- t
            pageLockDrop ()
            if not installed then
                pageFreeK t
                pageFreeK (kAdd t 4096<bytes>)

let hvCpuEntry () = kAdd hvCpuTable (getLapicId () * 32<bytes>)

// Count retained host resources from their owners, not the number of vCPUs.
// Each CPU that successfully entered virtualization owns one HSAVE or VMXON
// page across guest lifetimes. Sample only before spawn and after retirement.
let hvResidentCpuPages () =
    if kIsNull hvCpuTable then 0
    else
        let mutable pages = 2
        for i = 0 to 255 do
            if kRd64 hvCpuTable (i * 32<bytes>) = 1L then pages <- pages + 1
        pages

// XSAVE on (CR4.OSXSAVE) with XCR0 = x87|SSE|AVX as supported. Returns the
// host XCR0, or 0 when the CPU has no XSAVE (stubs then use FXSAVE).
let hvCpuXsaveEnable (stubs: KPtr) : int64 =
    hvCpuidRaw stubs 1 0
    let c = hvCpuidC stubs
    if c &&& (1L <<< 26) = 0L then 0L
    else
        let cr4 = hwReadCr4 ()
        if cr4 &&& (1L <<< 18) = 0L then hwWriteCr4 (cr4 ||| (1L <<< 18))
        hvCpuidRaw stubs 0xD 0
        let sup = hvCpuidA stubs &&& 7L
        let cur = hvXgetbv stubs
        if cur &&& sup <> sup then hvXsetbv stubs (cur ||| sup)
        hvXgetbv stubs

let private hvSvmFeatures (features: int64) (asids: int64) =
    // NP and NRIPS; ASID 0 is reserved, and the VMCB uses ASID 1.
    features &&& 9L = 9L && asids > 1L

let private hvExtCpuid = 0x8000 <<< 16

let private hvHasPatNx (stubs: KPtr) =
    hvCpuidRaw stubs 1 0
    let pat = hvCpuidD stubs &&& (1L <<< 16) <> 0L
    hvCpuidRaw stubs (hvExtCpuid + 1) 0
    pat && hvCpuidD stubs &&& (1L <<< 20) <> 0L

let private hvSvmAdmit (stubs: KPtr) =
    hvCpuidRaw stubs hvExtCpuid 0
    if hvCpuidA stubs < (int64 (hvExtCpuid + 0xA) &&& hvM32) || not (hvHasPatNx stubs) then false
    else
        hvCpuidRaw stubs (hvExtCpuid + 0xA) 0
        hvSvmFeatures (hvCpuidD stubs) (hvCpuidB stubs)

let private hvSvmCpuEnable (stubs: KPtr) =
    let e = hvCpuEntry ()
    if kRd64 e 0<bytes> = 1L then true
    elif not (hvSvmAdmit stubs) then
        putS "[HV] SVM requires NPT, nRIP, PAT, NX and a guest ASID\n"
        false
    elif hwReadMsr hvMsrVmCr &&& (1L <<< 4) <> 0L then false
    else
        let hs = pageAllocK ()
        if kIsNull hs then false
        else
            kZero hs 4096<bytes>
            let efer = hwReadMsr hvMsrEfer
            hwWriteMsr hvMsrEfer (efer ||| (1L <<< 12))
            hwWriteMsr hvMsrHsavePa (int64 (paddrOfKva hs))
            kWrPtr e 8<bytes> hs
            kWr64 e 0<bytes> 1L
            true

let private hvVmxFixed (value: int64) (mustOneMsr: int) (mayOneMsr: int) =
    value &&& hwReadMsr mustOneMsr = hwReadMsr mustOneMsr &&
    value &&& ~~~(hwReadMsr mayOneMsr) = 0L

let private hvVmxCpuEnable (stubs: KPtr) (revision: int) =
    let e = hvCpuEntry ()
    if kRd64 e 0<bytes> = 1L then true
    else
        let fc = hwReadMsr 0x3A
        let cr4 = hwReadCr4 ()
        let vmxe = cr4 ||| (1L <<< 13)
        if fc &&& 5L = 1L ||
           not (hvVmxFixed (hwReadCr0 ()) 0x486 0x487 && hvVmxFixed vmxe 0x488 0x489) then false
        else
            let r = pageAllocK ()
            if kIsNull r then false
            else
                if fc &&& 1L = 0L then hwWriteMsr 0x3A (fc ||| 5L)
                if vmxe <> cr4 then hwWriteCr4 vmxe
                kZero r 4096<bytes>
                kWr32 r 0<bytes> revision
                let rc = hvVmxAddrOp stubs STUB_VMXON (paddrOfKva r)
                if rc <> 0 then
                    if vmxe <> cr4 then hwWriteCr4 cr4
                    pageFreeK r
                    putS "[HV] VMXON failed rc="
                    putd rc
                    nl ()
                    false
                else
                    kWrPtr e 8<bytes> r
                    kWr64 e 0<bytes> 1L
                    true

// ============================================================================
// Nested page table entries (EPT and NPT use the x86-64 radix layout)
// ============================================================================

// Leaf / table entries: NPT = P|RW|US (+PS); EPT = R|W|X, WB memtype on leaves.
let hvNptTable (vendor: int) (pa: PAddr) = int64 pa ||| 7L
let hvNptLeaf4K (vendor: int) (pa: PAddr) =
    if vendor = HV_VMX then int64 pa ||| (6L <<< 3) ||| 7L else int64 pa ||| 7L
let hvNptLeaf4KRo (vendor: int) (pa: PAddr) =
    // Read-only WB leaf: VMX EPT R|X (Write=0, WB memtype=6); AMD NPT P|US (RW=0).
    if vendor = HV_VMX then int64 pa ||| (6L <<< 3) ||| 5L else int64 pa ||| 5L
let hvNptLeaf2M (vendor: int) (pa: PAddr) = hvNptLeaf4K vendor pa ||| (1L <<< 7)

// Next level of an NPT walk, allocating a zeroed table.
// Never walk a 2 MiB / 1 GiB leaf (PS bit 7 = 0x80L) as a page-table pointer!
let hvNptNext (vendor: int) (entryAddr: KPtr) : KPtr =
    let e = kRd64 entryAddr 0<bytes>
    if e &&& 7L <> 0L then
        if (e &&& 0x80L) <> 0L then kptrNull
        else kvaOfPaddr (paddrOf (e &&& 0x000FFFFFFFFFF000L))
    else
        let t = pageAllocK ()
        if kIsNull t then kptrNull
        else
            kZero t 4096<bytes>
            kWr64 entryAddr 0<bytes> (hvNptTable vendor (paddrOfKva t))
            t

// Split an existing 2 MiB NPT/EPT leaf into a 4 KiB page table preserving its HPA/flags.
let private hvNptSplit2M (vendor: int) (entryAddr: KPtr) : KPtr =
    let e = kRd64 entryAddr 0<bytes>
    if (e &&& 7L) = 0L || (e &&& 0x80L) = 0L then kptrNull
    else
        let pt = pageAllocK ()
        if kIsNull pt then kptrNull
        else
            let baseHpa = e &&& 0x000FFFFFFFE00000L
            let leafFlags = e &&& ~~~(0x000FFFFFFFFFF000L ||| 0x80L)
            for i in 0 .. 511 do
                kWr64 pt (i * 8<bytes>) ((baseHpa + int64 i * 4096L) ||| leafFlags)
            kWr64 entryAddr 0<bytes> (hvNptTable vendor (paddrOfKva pt))
            pt

// Map one 2 MiB guest-physical page. Returns 0 on invalid range, existing PT, or OOM.
let hvNptMap2M (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) : int =
    if vendor = HV_ARM64_EL2 then ArchHv.s2MapBlock2M root gpa hpa
    else
    let hpaRaw = int64 hpa
    if gpa < 0L || gpa >= (1L <<< 48) || (gpa &&& 0x1FFFFFL) <> 0L ||
       hpaRaw < 0L || (hpaRaw &&& 0xFFF00000001FFFFFL) <> 0L then 0
    else
        let pdpt = hvNptNext vendor (kAdd root (int ((gpa >>> 39) &&& 511L) * 8<bytes>))
        if kIsNull pdpt then 0
        else
            let pd = hvNptNext vendor (kAdd pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>))
            if kIsNull pd then 0
            else
                let slot = kAdd pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                let old = kRd64 slot 0<bytes>
                // Refuse to overwrite an existing 4 KiB PT (would leak PT page).
                if (old &&& 7L) <> 0L && (old &&& 0x80L) = 0L then 0
                else
                    kWr64 slot 0<bytes> (hvNptLeaf2M vendor hpa)
                    1

// Resolve a span through the NPT/EPT/Stage-2 only when one leaf contains it.
// Adjacent guest leaves need not be adjacent in host memory.
let hvNptHostRange (root: KPtr) (gpa: int64) (len: int64<bytes>) : KPtr =
    if ArchHw.isArm64 then ArchHv.s2HostRange root gpa len
    elif kIsNull root || gpa < 0L || gpa >= (1L <<< 48) || len <= 0L<bytes> then kptrNull
    else
        let mutable table = root
        let mutable level = 3
        let mutable result = kptrNull
        let mutable walking = true
        while walking do
            let shift = 12 + 9 * level
            let e = kRd64 table (int ((gpa >>> shift) &&& 511L) * 8<bytes>)
            if e &&& 7L = 0L then walking <- false
            elif level = 0 || (level < 3 && e &&& 0x80L <> 0L) then
                let span = 1L <<< shift
                let offset = gpa &&& (span - 1L)
                if int64 len <= span - offset then
                    let pa = (e &&& 0x000FFFFFFFFFF000L &&& ~~~(span - 1L)) ||| offset
                    result <- kvaOfPaddr (paddrOf pa)
                walking <- false
            else
                table <- kvaOfPaddr (paddrOf (e &&& 0x000FFFFFFFFFF000L))
                level <- level - 1
        result

let hvNptHost (root: KPtr) (gpa: int64) : KPtr =
    hvNptHostRange root gpa 1L<bytes>

// Map one 4 KiB page; if the 2 MiB slot is a large leaf, split it safely first
// instead of treating guest RAM as a page table.
let private hvNptInstall4K (vendor: int) (root: KPtr) (gpa: int64) (leaf: int64) : int =
    if kIsNull root || gpa < 0L || gpa >= (1L <<< 48) || (gpa &&& 0xFFFL) <> 0L then 0
    else
        let pdpt = hvNptNext vendor (kAdd root (int ((gpa >>> 39) &&& 511L) * 8<bytes>))
        if kIsNull pdpt then 0
        else
            let pd = hvNptNext vendor (kAdd pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>))
            if kIsNull pd then 0
            else
                let pdEntry = kAdd pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                let pde = kRd64 pdEntry 0<bytes>
                let pt =
                    if (pde &&& 7L) <> 0L && (pde &&& 0x80L) <> 0L then hvNptSplit2M vendor pdEntry
                    else hvNptNext vendor pdEntry
                if kIsNull pt then 0
                else
                    kWr64 pt (int ((gpa >>> 12) &&& 511L) * 8<bytes>) leaf
                    1

let hvNptMap4K (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) =
    if vendor = HV_ARM64_EL2 then ArchHv.s2MapPage4K root gpa hpa
    else
        let hpaRaw = int64 hpa
        if hpaRaw < 0L || (hpaRaw &&& 0xFFF0000000000FFFL) <> 0L then 0
        else hvNptInstall4K vendor root gpa (hvNptLeaf4K vendor hpa)

let hvNptMap4KRo (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) =
    let hpaRaw = int64 hpa
    if hpaRaw < 0L || (hpaRaw &&& 0xFFF0000000000FFFL) <> 0L then 0
    else hvNptInstall4K vendor root gpa (hvNptLeaf4KRo vendor hpa)

// Portable guest page mapping seam across VMX EPT, SVM NPT, and ARM64 Stage-2.
let hvMapGuest (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) (is2M: bool) =
    if is2M then hvNptMap2M vendor root gpa hpa else hvNptMap4K vendor root gpa hpa

// EPT UC (type 0), NPT PCD|PWT (PAT index 3), or ARM64 Stage-2 Device-nGnRE. No instruction fetch.
let hvNptMapMmio (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) =
    if vendor = HV_ARM64_EL2 then ArchHv.s2MapMmio4K root gpa hpa
    else
        let hpaRaw = int64 hpa
        if gpa < 0L || gpa >= (1L <<< 48) || (gpa &&& 0xFFFL) <> 0L ||
           hpaRaw < 0L || (hpaRaw &&& 0xFFF0000000000FFFL) <> 0L then 0
        else
            let flags = if vendor = HV_VMX then 3L else (1L <<< 63) ||| 0x1FL
            hvNptInstall4K vendor root gpa ((hpaRaw &&& 0x000FFFFFFFFFF000L) ||| flags)

// Unmap one 4 KiB guest-physical page, splitting a 2 MiB leaf first if needed.
// Returns the previously mapped host physical address, or 0 if not mapped.
let hvNptUnmap4K (vendor: int) (root: KPtr) (gpa: int64) : PAddr =
    if kIsNull root || gpa < 0L || gpa >= (1L <<< 48) || (gpa &&& 0xFFFL) <> 0L then paddrOf 0L
    else
        let pml4e = kRd64 root (int ((gpa >>> 39) &&& 511L) * 8<bytes>)
        if (pml4e &&& 7L) = 0L then paddrOf 0L
        else
            let pdpt = kvaOfPaddr (paddrOf (pml4e &&& 0x000FFFFFFFFFF000L))
            let pdpte = kRd64 pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>)
            if (pdpte &&& 7L) = 0L || (pdpte &&& 0x80L) <> 0L then paddrOf 0L
            else
                let pd = kvaOfPaddr (paddrOf (pdpte &&& 0x000FFFFFFFFFF000L))
                let pdEntry = kAdd pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                let pde = kRd64 pdEntry 0<bytes>
                if (pde &&& 7L) = 0L then paddrOf 0L
                else
                    let pt =
                        if (pde &&& 0x80L) <> 0L then hvNptSplit2M vendor pdEntry
                        else kvaOfPaddr (paddrOf (pde &&& 0x000FFFFFFFFFF000L))
                    if kIsNull pt then paddrOf 0L
                    else
                        let pteAddr = kAdd pt (int ((gpa >>> 12) &&& 511L) * 8<bytes>)
                        let old = kRd64 pteAddr 0<bytes>
                        if (old &&& 7L) = 0L then paddrOf 0L
                        else
                            kWr64 pteAddr 0<bytes> 0L
                            paddrOf (old &&& 0x000FFFFFFFFFF000L)

// Unmap one whole 2 MiB guest-physical hugepage leaf without splitting.
// Returns the 2 MiB-aligned host physical address, or 0 if not mapped as a 2 MiB leaf.
let hvNptUnmap2M (_vendor: int) (root: KPtr) (gpa: int64) : PAddr =
    if kIsNull root || gpa < 0L || gpa >= (1L <<< 48) || (gpa &&& 0x1FFFFFL) <> 0L then paddrOf 0L
    else
        let pml4e = kRd64 root (int ((gpa >>> 39) &&& 511L) * 8<bytes>)
        if (pml4e &&& 7L) = 0L then paddrOf 0L
        else
            let pdpt = kvaOfPaddr (paddrOf (pml4e &&& 0x000FFFFFFFFFF000L))
            let pdpte = kRd64 pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>)
            if (pdpte &&& 7L) = 0L || (pdpte &&& 0x80L) <> 0L then paddrOf 0L
            else
                let pd = kvaOfPaddr (paddrOf (pdpte &&& 0x000FFFFFFFFFF000L))
                let pdEntry = kAdd pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                let pde = kRd64 pdEntry 0<bytes>
                if (pde &&& 7L) = 0L || (pde &&& 0x80L) = 0L then paddrOf 0L
                else
                    kWr64 pdEntry 0<bytes> 0L
                    paddrOf (pde &&& 0x000FFFFFFFE00000L)

// True iff the 2 MiB PDE slot covering `gpa` is completely unmapped.
let hvNptIsUnmapped2M (root: KPtr) (gpa: int64) : bool =
    if kIsNull root || gpa < 0L || gpa >= (1L <<< 48) then false
    else
        let pml4e = kRd64 root (int ((gpa >>> 39) &&& 511L) * 8<bytes>)
        if (pml4e &&& 7L) = 0L then true
        else
            let pdpt = kvaOfPaddr (paddrOf (pml4e &&& 0x000FFFFFFFFFF000L))
            let pdpte = kRd64 pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>)
            if (pdpte &&& 7L) = 0L then true
            elif (pdpte &&& 0x80L) <> 0L then false
            else
                let pd = kvaOfPaddr (paddrOf (pdpte &&& 0x000FFFFFFFFFF000L))
                let pde = kRd64 pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                (pde &&& 7L) = 0L

// If the 2 MiB slot for `gpa` is a 4 KiB PT whose 512 PTEs are all empty,
// clear the PDE and free the PT page so the slot returns to an unmapped 2 MiB hole.
let hvNptPruneEmptyPt (root: KPtr) (gpa: int64) : bool =
    if kIsNull root || gpa < 0L || gpa >= (1L <<< 48) then false
    else
        let pml4e = kRd64 root (int ((gpa >>> 39) &&& 511L) * 8<bytes>)
        if (pml4e &&& 7L) = 0L then false
        else
            let pdpt = kvaOfPaddr (paddrOf (pml4e &&& 0x000FFFFFFFFFF000L))
            let pdpte = kRd64 pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>)
            if (pdpte &&& 7L) = 0L || (pdpte &&& 0x80L) <> 0L then false
            else
                let pd = kvaOfPaddr (paddrOf (pdpte &&& 0x000FFFFFFFFFF000L))
                let pdEntry = kAdd pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                let pde = kRd64 pdEntry 0<bytes>
                if (pde &&& 7L) = 0L || (pde &&& 0x80L) <> 0L then false
                else
                    let pt = kvaOfPaddr (paddrOf (pde &&& 0x000FFFFFFFFFF000L))
                    let mutable i = 0
                    let mutable anyPresent = false
                    while i < 512 && not anyPresent do
                        if (kRd64 pt (i * 8<bytes>) &&& 7L) <> 0L then anyPresent <- true
                        i <- i + 1
                    if anyPresent then false
                    else
                        kWr64 pdEntry 0<bytes> 0L
                        pageFreeK pt
                        true

// Release host physical RAM backing one 2 MiB guest RAM slot during VM teardown.
// Handles unmapped holes (reclaimed by balloon/virtio-mem), intact 2 MiB leaves,
// and 2 MiB slots previously split into 4 KiB pages without double-free or leak.
let hvNptReleaseGuestChunk (root: KPtr) (gpa: int64) : unit =
    if not (kIsNull root) && gpa >= 0L && gpa < (1L <<< 48) then
        let pml4e = kRd64 root (int ((gpa >>> 39) &&& 511L) * 8<bytes>)
        if (pml4e &&& 7L) <> 0L then
            let pdpt = kvaOfPaddr (paddrOf (pml4e &&& 0x000FFFFFFFFFF000L))
            let pdpte = kRd64 pdpt (int ((gpa >>> 30) &&& 511L) * 8<bytes>)
            if (pdpte &&& 7L) <> 0L && (pdpte &&& 0x80L) = 0L then
                let pd = kvaOfPaddr (paddrOf (pdpte &&& 0x000FFFFFFFFFF000L))
                let pde = kRd64 pd (int ((gpa >>> 21) &&& 511L) * 8<bytes>)
                if (pde &&& 7L) <> 0L then
                    if (pde &&& 0x80L) <> 0L then
                        pageFreeGuestRamP (paddrOf (pde &&& 0x000FFFFFFFE00000L))
                    else
                        let pt = kvaOfPaddr (paddrOf (pde &&& 0x000FFFFFFFFFF000L))
                        let mutable i = 0
                        while i < 512 do
                            let pte = kRd64 pt (i * 8<bytes>)
                            if (pte &&& 7L) <> 0L then
                                let pa = pte &&& 0x000FFFFFFFFFF000L
                                if not (pageTryFreeK (kvaOfPaddr (paddrOf pa))) then
                                    pageFreeGuestRamP (paddrOf (pa &&& ~~~0x1FFFFFL))
                            i <- i + 1

// ============================================================================
// vCPU allocation
// ============================================================================

let hvSvmSegOff (seg: int) =
    if seg < 6 then 0x400 + seg * 16
    elif seg = SEG_LDTR then 0x470
    else 0x490

let hvMsrPermClear (map: KPtr) (msr: int) =
    let lo = msr &&& 0x1FFF
    let hi = (msr >>> 13) &&& 0x7FFFF          // MSR numbers >= 0x80000000 are negative ints
    let baseByte = if hi = 0 then 0 elif hi = 0x60000 then 0x800 else 0x1000
    let bit = lo * 2
    let a = kAdd map ((baseByte + bit / 8) * 1<bytes>)
    let m = 3 <<< (bit &&& 7)
    kWr8 a (0 * 1<bytes>) (kRd8 a (0 * 1<bytes>) &&& ~~~m)

let hvVmxMsrPermClear (map: KPtr) (msr: int) =
    let lo = msr &&& 0x1FFF
    let hi = if msr >>> 13 = 0 then 0 else 0x400
    let a = kAdd map ((hi + lo / 8) * 1<bytes>)
    let m = 1 <<< (lo &&& 7)
    kWr8 a (0 * 1<bytes>) (kRd8 a (0 * 1<bytes>) &&& ~~~m)
    let w = kAdd a (0x800 * 1<bytes>)
    kWr8 w (0 * 1<bytes>) (kRd8 w (0 * 1<bytes>) &&& ~~~m)

let hvFill (a: KPtr) (bytes: int) (v: int64) =
    let mutable i = 0
    while i < bytes do
        kWr64 a (i * 1<bytes>) v
        i <- i + 8

// MSRs that are part of the switched guest state (VMCB / VMLOAD on SVM,
// guest-state fields and MSR areas on VMX): guest access needs no exit.
let hvPassMsrs (vendor: int) (map: KPtr) =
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

// limit is a 32-bit value (0xFFFFFFFF = -1 as an int)
let hvSvmSetSegRaw (v: KPtr) (seg: int) (sel: int) (bse: int64) (limit: int) (attr: int) =
    let o = kAdd (vcVmcb v) ((hvSvmSegOff seg) * 1<bytes>)
    kWr16 o (0 * 1<bytes>) sel
    kWr16 o (2 * 1<bytes>) attr
    kWr32 o (4 * 1<bytes>) limit
    kWr64 o (8 * 1<bytes>) bse

let private DR6_RESET = 0xFFFF0FF0L
let private DR7_RESET = 0x400L

let hvSvmInit (v: KPtr) =
    let b = vcVmcb v
    kZero b (4096 * 1<bytes>)
    // INTR, NMI, SMI, CPUID, INVD, HLT, IOIO, MSR, SHUTDOWN.
    // PAUSE executes natively: nested SVM can report the current RIP as
    // nRIP on interception. The host one-shot still bounds a guest spin.
    let m1 = 1 ||| 2 ||| 4 ||| (1 <<< 18) ||| (1 <<< 22) ||| (1 <<< 24) ||| (1 <<< 27) ||| (1 <<< 28) ||| (1 <<< 31)
    kWr32 b (0x0C * 1<bytes>) m1
    // misc2: VMRUN VMMCALL VMLOAD VMSAVE STGI CLGI SKINIT RDTSCP ICEBP MONITOR MWAIT MWAIT_COND XSETBV
    let m2 = 1 ||| 2 ||| 4 ||| 8 ||| 16 ||| 32 ||| 64 ||| 128 ||| 256 ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 13)
    kWr32 b (0x10 * 1<bytes>) m2
    kWr32 b (0x08 * 1<bytes>) (1 <<< 18)          // #MC
    hvFill (vcIoMap v) 12288 (-1L)
    hvFill (vcMsrMap v) 8192 (-1L)
    hvPassMsrs HV_SVM (vcMsrMap v)
    kWr64 b (0x40 * 1<bytes>) (int64 (paddrOfKva (vcIoMap v)))
    kWr64 b (0x48 * 1<bytes>) (int64 (paddrOfKva (vcMsrMap v)))
    kWr32 b (0x58 * 1<bytes>) 1                   // ASID
    kWr8 b (0x5C * 1<bytes>) 1                    // flush all on the first run
    kWr64 b (0x60 * 1<bytes>) (1L <<< 24)         // V_INTR_MASKING
    kWr64 b (0x90 * 1<bytes>) 1L                  // nested paging
    kWr64 b (0xB0 * 1<bytes>) (kRd64 v (VC_NPTROOT * 1<bytes>))
    kWr64 b (0x668 * 1<bytes>) ((0x0007_0406L <<< 32) ||| 0x0007_0406L)   // g_PAT power-on value
    kWr64 b 0x568<bytes> DR6_RESET
    kWr64 b 0x560<bytes> DR7_RESET
    kWr64 v (VC_STUB_VMCB * 1<bytes>) (int64 (paddrOfKva b))
    kWr64 v (VC_STUB_HSAVE * 1<bytes>) (int64 (paddrOfKva (vcAux v)))
    kZero (vcAux v) (4096 * 1<bytes>)

// --- VMX ---------------------------------------------------------------------

let private VMX_PROC_IRQWIN = 1 <<< 2
let private VMX_ENTRY_LONG = 1 <<< 9

// Pin: external interrupt, NMI, preemption timer. Primary: TSC offset,
// HLT, MWAIT, I/O bitmap, MSR bitmap, MONITOR, enable secondary.
let private VMX_PIN_REQ = 1 ||| 8 ||| 64
let private VMX_PROC_REQ = (1 <<< 3) ||| (1 <<< 7) ||| (1 <<< 10) ||| (1 <<< 25) ||| (1 <<< 28) ||| (1 <<< 29) ||| (1 <<< 31)
let private VMX_SECONDARY_REQ = 2 ||| 128
// Save/load debug controls, PAT and EFER; exit to a 64-bit host and save the timer.
let private VMX_EXIT_REQ = (1 <<< 2) ||| (1 <<< 9) ||| (1 <<< 18) ||| (1 <<< 19) ||| (1 <<< 20) ||| (1 <<< 21) ||| (1 <<< 22)
let private VMX_ENTRY_REQ = (1 <<< 2) ||| (1 <<< 14) ||| (1 <<< 15)
let private VMX_EPT_REQ = (1L <<< 6) ||| (1L <<< 14) ||| (1L <<< 16) ||| (1L <<< 20) ||| (1L <<< 25)

let private hvVmxControlOk (cap: int64) (required: int) (toggle: int) (defaultOne: int) =
    let mustOne = int (cap &&& hvM32)
    let mayOne = int ((cap >>> 32) &&& hvM32)
    (required ||| toggle ||| mustOne) &&& ~~~mayOne = 0 &&
    mustOne &&& ~~~(required ||| defaultOne) = 0

let private hvVmxBasicOk (basic: int64) =
    let size = (basic >>> 32) &&& 0x1FFFL
    size > 0L && size <= 4096L &&
    (basic >>> 50) &&& 15L = 6L &&       // VMX structures use WB pages
    basic &&& (1L <<< 48) = 0L &&       // no restriction to 32-bit addresses
    basic &&& (1L <<< 55) <> 0L         // true control MSRs

let private hvVmxEptOk (cap: int64) =
    // Four-level walk, WB, 2 MiB leaves and single-context INVEPT.
    cap &&& VMX_EPT_REQ = VMX_EPT_REQ

let private hvVmxEptp (v: KPtr) = kRd64 v (VC_NPTROOT * 1<bytes>) ||| 6L ||| (3L <<< 3)

// a 32-bit VMCS field (controls, limits, access rights): bit 31 may be set
let vmw32 (stubs: KPtr) (field: int) (value: int) = vmw stubs field (int64 value &&& hvM32)

// MSR area entries: index (u32), reserved, value (u64). Guest area (entry
// load + exit store) at aux+0, host area (exit load) at aux+0x800.
let hvVmxMsrList (i: int) =
    if i = 0 then hvMsrStar elif i = 1 then hvMsrLstar
    elif i = 2 then hvMsrCstar elif i = 3 then hvMsrSfmask
    else hvMsrKgsBase

let hvS (v: KPtr) = kRdPtr v (VC_STUBS * 1<bytes>)

let hvVmxSetSegRaw (v: KPtr) (seg: int) (sel: int) (bse: int64) (limit: int) (attr: int) =
    let s = hvS v
    let unusable = if attr &&& 0x80 = 0 && seg <> SEG_TR then 1 <<< 16 else 0
    let ar = (attr &&& 0xFF) ||| (((attr >>> 8) &&& 0xF) <<< 12) ||| unusable
    vmw32 s (0x800 + seg * 2) sel
    vmw s (0x6806 + seg * 2) bse
    vmw32 s (0x4800 + seg * 2) limit
    vmw32 s (0x4814 + seg * 2) ar

// Host-state fields that depend on the CPU (done at every load).
let hvVmxHostState (v: KPtr) =
    let s = hvS v
    let blk = kAdd s (0xF80 * 1<bytes>)
    let _ = hvInvoke (kAdd s (STUB_SYSREGS * 1<bytes>)) (int64 blk)
    let gdtBase = kRd64 blk (2 * 1<bytes>)
    let idtBase = kRd64 blk (18 * 1<bytes>)
    let tr = (int (kRd64 blk (32 * 1<bytes>))) &&& 0xFFF8
    let d = kAdd (kptrOf gdtBase) (tr * 1<bytes>)
    let lo = kRd64 d (0 * 1<bytes>)
    let hi = kRd64 d (8 * 1<bytes>)
    let trBase = ((lo >>> 16) &&& 0xFFFFFFL) ||| (((lo >>> 56) &&& 0xFFL) <<< 24) ||| ((hi &&& hvM32) <<< 32)
    vmw s 0x6C00 (hwReadCr0 ())
    vmw s 0x6C02 (hwReadCr3 ())
    vmw s 0x6C04 (hwReadCr4 ())
    vmw32 s 0xC02 (cpuReadCS () &&& 0xFFF8)
    vmw32 s 0xC04 ((int (kRd64 blk (40 * 1<bytes>))) &&& 0xFFF8)
    vmw32 s 0xC06 ((int (kRd64 blk (48 * 1<bytes>))) &&& 0xFFF8)
    vmw32 s 0xC00 ((int (kRd64 blk (56 * 1<bytes>))) &&& 0xFFF8)
    vmw32 s 0xC08 ((int (kRd64 blk (64 * 1<bytes>))) &&& 0xFFF8)
    vmw32 s 0xC0A ((int (kRd64 blk (72 * 1<bytes>))) &&& 0xFFF8)
    vmw32 s 0xC0C tr
    vmw s 0x6C06 (hwReadMsr hvMsrFsBase)
    vmw s 0x6C08 (hwReadMsr hvMsrGsBase)
    vmw s 0x6C0A trBase
    vmw s 0x6C0C gdtBase
    vmw s 0x6C0E idtBase
    vmw s 0x4C00 (hwReadMsr 0x174)
    vmw s 0x6C10 (hwReadMsr 0x175)
    vmw s 0x6C12 (hwReadMsr 0x176)
    vmw s 0x2C00 (hwReadMsr 0x277)
    vmw s 0x2C02 (hwReadMsr hvMsrEfer)
    vmw s 0x6C16 (int64 (kAdd s ((0x100 + hvStubOff_vmx_exit) * 1<bytes>)))
    // host MSR values restored on exit
    let ha = kAdd (vcAux v) (0x800 * 1<bytes>)
    let mutable i = 0
    while i < 5 do
        kWr64 ha ((i * 16 + 8) * 1<bytes>) (hwReadMsr (hvVmxMsrList i))
        i <- i + 1


let private hvVmxControls (v: KPtr) (pin: int64) (primary: int64) (secondary: int64) (exit: int64) (entry: int64) =
    let s = hvS v
    vmw32 s 0x4000 (VMX_PIN_REQ ||| int (pin &&& hvM32))
    vmw32 s 0x4002 (VMX_PROC_REQ ||| int (primary &&& hvM32))
    vmw32 s 0x401E (VMX_SECONDARY_REQ ||| int (secondary &&& hvM32))
    vmw32 s 0x400C (VMX_EXIT_REQ ||| int (exit &&& hvM32))
    vmw32 s 0x4012 (VMX_ENTRY_REQ ||| int (entry &&& hvM32))
    vmw32 s 0x4004 (1 <<< 18)                 // #MC
    vmw s 0x2000 ((int64 (paddrOfKva (vcIoMap v))))
    vmw s 0x2002 ((int64 (paddrOfKva (kAdd (vcIoMap v) (4096 * 1<bytes>)))))
    vmw s 0x2004 ((int64 (paddrOfKva (vcMsrMap v))))
    vmw s 0x201A (hvVmxEptp v)
    vmw s 0x2800 (-1L)
    // MSR areas
    let ga = vcAux v
    let ha = kAdd (vcAux v) (0x800 * 1<bytes>)
    let mutable i = 0
    while i < 5 do
        kWr32 ga ((i * 16) * 1<bytes>) (hvVmxMsrList i)
        kWr32 ha ((i * 16) * 1<bytes>) (hvVmxMsrList i)
        i <- i + 1
    vmw s 0x2006 ((int64 (paddrOfKva ga)))
    vmw32 s 0x400E 5
    vmw s 0x200A ((int64 (paddrOfKva ga)))
    vmw32 s 0x4014 5
    vmw s 0x2008 ((int64 (paddrOfKva ha)))
    vmw32 s 0x4010 5
    // CR0: PG, PE, NE, CD, NW owned by us; CR4: VMXE, PAE
    vmw s 0x6000 ((1L <<< 31) ||| 1L ||| 32L ||| (1L <<< 29) ||| (1L <<< 30))
    vmw s 0x6002 ((1L <<< 13) ||| (1L <<< 5))
    vmw s 0x2804 ((0x0007_0406L <<< 32) ||| 0x0007_0406L)
    vmw s 0x681A DR7_RESET
    vmw s 0x2802 0L                     // IA32_DEBUGCTL

let private hvVmxInit (v: KPtr) =
    hvFill (vcIoMap v) 8192 (-1L)
    hvFill (vcMsrMap v) 4096 (-1L)
    hvPassMsrs HV_VMX (vcMsrMap v)

// ============================================================================
// Allocate a vCPU. NPT root must be built already. Returns 0 on failure.
// ============================================================================

// nptRoot: physical address of the NPT/EPT root (written into the VMCB/VMCS)
let hvVcpuAlloc (vendor: int) (vm: KPtr) (id: int) (nptRoot: KPtr) : KPtr =
    let v = pageAllocContiguousK VCPU_PAGES
    if kIsNull v then kptrNull
    else
        kZero v ((VCPU_PAGES * 4096) * 1<bytes>)
        hvStubInstall (vcStubPage v)
        kWrPtr v (VC_STUBS * 1<bytes>) (vcStubPage v)
        kWr64 v (VC_VENDOR * 1<bytes>) (int64 vendor)
        kWr64 v (VC_ID * 1<bytes>) (int64 id)
        kWrPtr v (VC_VM * 1<bytes>) vm
        kWr64 v (VC_NPTROOT * 1<bytes>) (int64 (paddrOfKva nptRoot))
        kWrPtr v (VC_GXSAVE * 1<bytes>) (kAdd v (0x3000 * 1<bytes>))
        kWrPtr v (VC_HXSAVE * 1<bytes>) (kAdd v (0x4000 * 1<bytes>))
        // guest FPU init state: MXCSR 0x1F80, FCW 0x37F (XSTATE_BV = 0 -> init)
        kWr16 v (0x3000 * 1<bytes>) 0x37F
        kWr32 v ((0x3000 + 24) * 1<bytes>) 0x1F80
        kWr64 v (VC_GXCR0 * 1<bytes>) 1L
        if vendor = HV_SVM then hvSvmInit v else hvVmxInit v
        v

// ============================================================================
// Guest register state (vendor-neutral accessors)
// ============================================================================

let hvGpr (v: KPtr) (i: int) : int64 = kRd64 v ((i * 8) * 1<bytes>)
let hvSetGpr (v: KPtr) (i: int) (x: int64) = kWr64 v ((i * 8) * 1<bytes>) x

let hvIsSvm (v: KPtr) = (int (kRd64 v (VC_VENDOR * 1<bytes>))) = HV_SVM

// Guest registers are int64 (natural width)
let hvRip (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x578 * 1<bytes>) else vmr (hvS v) 0x681E
let hvSetRip (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x578 * 1<bytes>) x else vmw (hvS v) 0x681E x
let hvRsp (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x5D8 * 1<bytes>) else vmr (hvS v) 0x681C
let hvSetRsp (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x5D8 * 1<bytes>) x else vmw (hvS v) 0x681C x
let hvRflags (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x570 * 1<bytes>) else vmr (hvS v) 0x6820
let hvSetRflags (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x570 * 1<bytes>) x else vmw (hvS v) 0x6820 x
// RFLAGS.IF (0/1)
let hvIf (v: KPtr) : int = int ((hvRflags v >>> 9) &&& 1L)
let hvCr0 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x558 * 1<bytes>) else kRd64 v (VC_CR0SH * 1<bytes>)
let hvCr3 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x550 * 1<bytes>) else vmr (hvS v) 0x6802
let hvCr4 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x548 * 1<bytes>) else kRd64 v (VC_CR4SH * 1<bytes>)
let hvCr2 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x640 * 1<bytes>) else kRd64 v (VC_CR2 * 1<bytes>)
// EFER as the guest sees it (SVME hidden on SVM)
let hvEfer (v: KPtr) : int64 =
    if hvIsSvm v then kRd64 (vcVmcb v) (0x4D0 * 1<bytes>) &&& ~~~(1L <<< 12) else kRd64 v (VC_EFER * 1<bytes>)
let hvCpl (v: KPtr) : int =
    if hvIsSvm v then kRd8 (vcVmcb v) (0x4CB * 1<bytes>)
    else (vmrI (hvS v) 0x4818 >>> 5) &&& 3
let hvCsL (v: KPtr) : int =
    if hvIsSvm v then (kRd16 (vcVmcb v) (0x412 * 1<bytes>) >>> 9) &&& 1
    else (vmrI (hvS v) 0x4816 >>> 13) &&& 1
let hvCsBase (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) (0x418 * 1<bytes>) else vmr (hvS v) 0x6808

// VMX: real CR0/CR4 = guest view + the bits VMX operation needs.
let hvVmxRealCr0 (x: int64) : int64 =
    let f0 = hwReadMsr 0x486 &&& hvM32
    let ug = ~~~((1L <<< 31) ||| 1L)            // unrestricted guest: PG/PE free
    ((x ||| (f0 &&& ug)) ||| 32L) &&& ~~~((1L <<< 29) ||| (1L <<< 30))

let hvVmxSyncEntryCtl (v: KPtr) =
    let s = hvS v
    let en = vmrI s 0x4012
    let lma = int ((kRd64 v (VC_EFER * 1<bytes>) >>> 10) &&& 1L)
    let en2 = if lma = 1 then en ||| VMX_ENTRY_LONG else en &&& ~~~VMX_ENTRY_LONG
    vmw32 s 0x4012 en2
    // real EFER: LMA as computed, LME only while paging (VMX checks)
    vmw s 0x2806 (kRd64 v (VC_EFER * 1<bytes>))

let hvSetCr0 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x558 * 1<bytes>) x
    else
        let s = hvS v
        kWr64 v (VC_CR0SH * 1<bytes>) x
        vmw s 0x6004 x
        vmw s 0x6800 (hvVmxRealCr0 x)
        let efer = kRd64 v (VC_EFER * 1<bytes>)
        let pg = (x >>> 31) &&& 1L
        let lme = (efer >>> 8) &&& 1L
        let efer2 = if pg = 1L && lme = 1L then efer ||| (1L <<< 10) else efer &&& ~~~(1L <<< 10)
        kWr64 v (VC_EFER * 1<bytes>) efer2
        hvVmxSyncEntryCtl v

let hvSetCr3 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x550 * 1<bytes>) x else vmw (hvS v) 0x6802 x

let hvSetCr4 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x548 * 1<bytes>) x
    else
        let s = hvS v
        kWr64 v (VC_CR4SH * 1<bytes>) x
        vmw s 0x6006 x
        let f0 = hwReadMsr 0x488 &&& hvM32
        vmw s 0x6804 (x ||| f0 ||| (1L <<< 13))

let hvSetEfer (v: KPtr) (x: int64) =
    if hvIsSvm v then
        // LMA is the CPU's; keep it, force SVME
        let cur = kRd64 (vcVmcb v) (0x4D0 * 1<bytes>)
        let x2 = (x &&& ~~~(1L <<< 10)) ||| (cur &&& (1L <<< 10)) ||| (1L <<< 12)
        kWr64 (vcVmcb v) (0x4D0 * 1<bytes>) x2
    else
        let cur = kRd64 v (VC_EFER * 1<bytes>)
        kWr64 v (VC_EFER * 1<bytes>) ((x &&& ~~~(1L <<< 10)) ||| (cur &&& (1L <<< 10)))
        hvVmxSyncEntryCtl v

// Full EFER (incl. LMA) for state set-up.
let hvSetEferRaw (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) (0x4D0 * 1<bytes>) (x ||| (1L <<< 12))
    else
        kWr64 v (VC_EFER * 1<bytes>) x
        hvVmxSyncEntryCtl v

let hvSetSeg (v: KPtr) (seg: int) (sel: int) (bse: int64) (limit: int) (attr: int) =
    if hvIsSvm v then hvSvmSetSegRaw v seg sel bse limit attr
    else hvVmxSetSegRaw v seg sel bse limit attr

// isIdt = 0: GDTR, 1: IDTR
let hvSetDtr (v: KPtr) (isIdt: int) (bse: int64) (limit: int) =
    if hvIsSvm v then
        let o = kAdd (vcVmcb v) ((if isIdt = 1 then 0x480 else 0x460) * 1<bytes>)
        kWr32 o (4 * 1<bytes>) limit
        kWr64 o (8 * 1<bytes>) bse
    else
        let s = hvS v
        vmw s (if isIdt = 1 then 0x6818 else 0x6816) bse
        vmw32 s (if isIdt = 1 then 0x4812 else 0x4810) limit

// VMX: the remaining guest-state fields a fresh VMCS needs.
let hvVmxGuestMisc (v: KPtr) =
    let s = hvS v
    vmw s 0x4824 0L
    vmw s 0x4826 0L
    vmw s 0x482A 0L
    vmw s 0x6824 0L
    vmw s 0x6826 0L
    vmw s 0x6822 0L
    vmw s 0x2802 0L

// ============================================================================
// Loading on a CPU, run, exits
// ============================================================================

let private hvVcpuXsave (v: KPtr) =
    let hx = hvCpuXsaveEnable (hvS v)
    kWr64 v (VC_HXCR0 * 1<bytes>) hx
    kWr64 v (VC_USEXSAVE * 1<bytes>) (if hx <> 0L then 1L else 0L)

let private hvVmxCurrent (v: KPtr) =
    kRd64 v (VC_LOADED * 1<bytes>) = 1L && kRdPtr (hvCpuEntry ()) 16<bytes> = v

let private hvVmxActivate (v: KPtr) =
    let e = hvCpuEntry ()
    if not (kIsNull (kRdPtr e 16<bytes>)) then kernelPanic "HV: VMCS already current on this CPU"
    let rc = hvVmxAddrOp (hvS v) STUB_VMPTRLD (paddrOfKva (vcVmcb v))
    if rc <> 0 then
        putS "[HV] VMPTRLD failed rc="
        putd rc
        nl ()
        false
    else
        kWrPtr e 16<bytes> v
        kWr64 v (VC_LOADED * 1<bytes>) 1L
        true

let private hvVmxFirstLoad (v: KPtr) =
    let s = hvS v
    let basic = hwReadMsr 0x480
    if not (hvVmxBasicOk basic && hvHasPatNx s) then false
    else
        let pin = hwReadMsr 0x48D
        let primary = hwReadMsr 0x48E
        let exit = hwReadMsr 0x48F
        let entry = hwReadMsr 0x490
        // Allow legacy default-1 bits (including the debug controls whose
        // state we initialize), but not CR3 exiting or unimplemented features.
        if not (hvVmxControlOk pin VMX_PIN_REQ 0 0x16 &&
                hvVmxControlOk primary VMX_PROC_REQ VMX_PROC_IRQWIN 0x04006172 &&
                hvVmxControlOk exit VMX_EXIT_REQ 0 0x00036DFF &&
                hvVmxControlOk entry VMX_ENTRY_REQ VMX_ENTRY_LONG 0x11FF) then false
        else
            // These MSRs need secondary controls and EPT respectively.
            let secondary = hwReadMsr 0x48B
            if not (hvVmxControlOk secondary VMX_SECONDARY_REQ 0 0 &&
                    hvVmxEptOk (hwReadMsr 0x48C)) then false
            else
                let revision = int (basic &&& 0x7FFFFFFFL)
                if not (hvVmxCpuEnable s revision) then false
                else
                    kWr32 (vcVmcb v) 0<bytes> revision
                    if hvVmxAddrOp s STUB_VMCLEAR (paddrOfKva (vcVmcb v)) <> 0 then
                        kernelPanic "HV: initial VMCLEAR failed"
                    if not (hvVmxActivate v) then false
                    else
                        kWr64 v (VC_PREEMPT * 1<bytes>) (hwReadMsr 0x485 &&& 31L)
                        hvVmxControls v pin primary secondary exit entry
                        vmw s 0x2010 0L
                        true

// Initial admission is on the worker's pinned CPU. It stays bound to the
// admitted CPU (VMCS revision, timer rate and control masks are local).
let hvVcpuLoad (v: KPtr) : int =
    let cpu = int64 (getLapicId () + 1)
    let bound = kRd64 v (VC_CPU * 1<bytes>)
    let svm = hvIsSvm v
    if bound = cpu then
        if svm then 1
        elif kRd64 v (VC_LOADED * 1<bytes>) = 1L then
            if not (hvVmxCurrent v) then kernelPanic "HV: lost current VMCS on load"
            1
        elif hvVmxActivate v then
            hvVmxHostState v
            1
        else 0
    elif bound <> 0L || hvHwVendor () <> int (kRd64 v (VC_VENDOR * 1<bytes>)) then 0
    else
        hvCpuTableEnsure ()
        if kIsNull hvCpuTable then 0
        elif (if svm then hvSvmCpuEnable (hvS v) else hvVmxFirstLoad v) then
            hvVcpuXsave v
            if not svm then hvVmxHostState v
            kWr64 v (VC_CPU * 1<bytes>) cpu
            1
        else 0

// Hardware adds the same offset that backs device time and RDMSR(TSC).
// The caller owns the loaded vCPU. Its hardware control block starts at 0.
let hvVcpuSetTscOffset (v: KPtr) (offset: int64) =
    if kRd64 v VC_TSC_OFFSET <> offset then
        if hvIsSvm v then kWr64 (vcVmcb v) 0x50<bytes> offset
        else vmw (hvS v) 0x2010 offset
        kWr64 v VC_TSC_OFFSET offset

let private hvSvmStopTimer (v: KPtr) =
    if kRd64 v (VC_TIMER_END * 1<bytes>) <> 0L then
        procTimerStop ()
        kWr64 v (VC_TIMER_END * 1<bytes>) 0L

let private hvVmxInvalidate (v: KPtr) =
    let s = hvS v
    kWr64 s 0xF00<bytes> 1L               // single-context INVEPT
    kWr64 s 0xF08<bytes> (hvVmxEptp v)
    kWr64 s 0xF10<bytes> 0L
    hvInvoke (kAdd s (STUB_INVEPT * 1<bytes>)) (int64 (kAdd s 0xF00<bytes>))

// Release hardware ownership before yielding or acknowledging PARKED.
// A failed invalidation or VMCLEAR is fatal: leave ownership recorded and
// never let the worker retire, so neither its pages nor its EPT can be freed.
let hvVcpuPut (v: KPtr) =
    if hvIsSvm v then
        hvSvmStopTimer v
        kWr8 (vcVmcb v) 0x5C<bytes> 1
    elif kRd64 v (VC_LOADED * 1<bytes>) = 1L then
        if kRd64 v (VC_CPU * 1<bytes>) <> int64 (getLapicId () + 1) || not (hvVmxCurrent v) then
            kernelPanic "HV: VMCS is not current on put"
        if kRd64 v (VC_LAUNCHED * 1<bytes>) <> 0L && hvVmxInvalidate v <> 0L then
            kernelPanic "HV: INVEPT failed"
        if hvVmxAddrOp (hvS v) STUB_VMCLEAR (paddrOfKva (vcVmcb v)) <> 0 then
            kernelPanic "HV: VMCLEAR failed"
        kWrPtr (hvCpuEntry ()) 16<bytes> kptrNull
        kWr64 v (VC_LOADED * 1<bytes>) 0L
        kWr64 v (VC_LAUNCHED * 1<bytes>) 0L

// --- Event injection ---------------------------------------------------------

// Can an external interrupt be delivered now (IF=1, no STI/MOV-SS shadow,
// nothing already queued for injection)?
let hvInterruptible (v: KPtr) : int =
    if hvIsSvm v then
        let b = vcVmcb v
        if kRd64 b (0x570 * 1<bytes>) &&& 0x200L = 0L then 0
        elif kRd64 b (0x68 * 1<bytes>) &&& 1L <> 0L then 0
        elif kRd64 b (0xA8 * 1<bytes>) &&& (1L <<< 31) <> 0L then 0
        else 1
    else
        let s = hvS v
        if vmr s 0x6820 &&& 0x200L = 0L then 0
        elif vmrI s 0x4824 &&& 3 <> 0 then 0
        elif vmrI s 0x4016 &&& (1 <<< 31) <> 0 then 0
        else 1

let hvEventPending (v: KPtr) : int =
    if hvIsSvm v then (if kRd64 (vcVmcb v) (0xA8 * 1<bytes>) &&& (1L <<< 31) <> 0L then 1 else 0)
    else (if vmrI (hvS v) 0x4016 &&& (1 <<< 31) <> 0 then 1 else 0)

// type: 0 = external interrupt, 2 = NMI, 3 = exception
let hvInject (v: KPtr) (vector: int) (typ: int) (hasErr: int) (err: int) =
    let info = (vector &&& 0xFF) ||| (typ <<< 8) ||| (hasErr <<< 11) ||| (1 <<< 31)
    if hvIsSvm v then
        kWr64 (vcVmcb v) (0xA8 * 1<bytes>) ((int64 info &&& hvM32) ||| ((int64 err &&& hvM32) <<< 32))
    else
        let s = hvS v
        vmw32 s 0x4016 info
        if hasErr = 1 then vmw32 s 0x4018 err
        // a halted VMX guest must be made active to take the event
        vmw s 0x4826 0L

let hvInjectIrq (v: KPtr) (vector: int) = hvInject v vector 0 0 0
let hvInjectGp (v: KPtr) = hvInject v 13 3 1 0
let hvInjectUd (v: KPtr) = hvInject v 6 3 0 0

// Exit when the guest can take an interrupt.
let hvIrqWindow (v: KPtr) (on: int) =
    if (int (kRd64 v (VC_IRQWIN * 1<bytes>))) <> on then
        kWr64 v (VC_IRQWIN * 1<bytes>) (int64 on)
        if hvIsSvm v then
            let b = vcVmcb v
            let m1 = kRd32 b (0x0C * 1<bytes>)
            let vi = kRd64 b (0x60 * 1<bytes>)
            let bits = 256L ||| (15L <<< 16) ||| (1L <<< 20)
            if on = 1 then
                kWr32 b (0x0C * 1<bytes>) (m1 ||| 16)
                kWr64 b (0x60 * 1<bytes>) (vi ||| bits)
            else
                kWr32 b (0x0C * 1<bytes>) (m1 &&& ~~~16)
                kWr64 b (0x60 * 1<bytes>) (vi &&& ~~~bits)
        else
            let s = hvS v
            let p = vmrI s 0x4002
            vmw32 s 0x4002 (if on = 1 then p ||| VMX_PROC_IRQWIN else p &&& ~~~VMX_PROC_IRQWIN)

// --- Exit decoding ---------------------------------------------------------

// Q1/Q2 are int64 (a guest-physical address for NPF); HX_* codes are int
let hvSetExit (v: KPtr) (code: int) (q1: int64) (q2: int64) =
    kWr64 v (VC_EXIT * 1<bytes>) (int64 code)
    kWr64 v (VC_Q1 * 1<bytes>) q1
    kWr64 v (VC_Q2 * 1<bytes>) q2
let hvExitQ1 (v: KPtr) : int64 = kRd64 v (VC_Q1 * 1<bytes>)
let hvExitQ2 (v: KPtr) : int64 = kRd64 v (VC_Q2 * 1<bytes>)

// An event interrupted by the exit is re-queued for the next entry.
let hvSvmReinject (b: KPtr) =
    let ii = kRd64 b (0x88 * 1<bytes>)
    if ii &&& (1L <<< 31) <> 0L then kWr64 b (0xA8 * 1<bytes>) ii

let hvSvmDecode (v: KPtr) =
    let b = vcVmcb v
    let code = int (kRd64 b (0x70 * 1<bytes>))                 // -1 = VMEXIT_INVALID
    let i1 = kRd64 b (0x78 * 1<bytes>)
    let i2 = kRd64 b (0x80 * 1<bytes>)
    kWr64 v (VC_RAW * 1<bytes>) (int64 code)
    kWr64 v (VC_NRIP * 1<bytes>) (kRd64 b (0xC8 * 1<bytes>))
    hvSvmReinject b
    if kRd8 b (0x5C * 1<bytes>) <> 0 then kWr8 b (0x5C * 1<bytes>) 0
    if code = 0x78 then hvSetExit v HX_HLT 0L 0L
    elif code = 0x7B then
        let q = int (i1 &&& hvM32)
        let sz = (q >>> 4) &&& 7
        let isIn = q &&& 1
        let str = (q >>> 2) &&& 1
        let rep = (q >>> 3) &&& 1
        hvSetExit v HX_IO (int64 ((q >>> 16) &&& 0xFFFF)) (int64 (sz ||| (isIn <<< 8) ||| (str <<< 9) ||| (rep <<< 10)))
    elif code = 0x7C then
        let msr = kRd64 v (8 * 1<bytes>) &&& hvM32
        hvSetExit v (if i1 = 1L then HX_WRMSR else HX_RDMSR) msr 0L
    elif code = 0x72 then hvSetExit v HX_CPUID 0L 0L
    elif code = 0x400 then
        let w = (i1 >>> 1) &&& 1L
        let f = (i1 >>> 4) &&& 1L
        hvSetExit v HX_NPF i2 (w ||| (f <<< 1))
    elif code = 0x60 then hvSetExit v HX_INTR 0L 0L
    elif code = 0x64 then hvSetExit v HX_IRQWIN 0L 0L
    elif code = 0x7F then hvSetExit v HX_SHUTDOWN 0L 0L
    elif code = 0x8D then hvSetExit v HX_XSETBV 0L 0L
    elif code = 0x81 then hvSetExit v HX_VMCALL 0L 0L
    elif code = 0x61 then hvSetExit v HX_NMI 0L 0L
    elif code = 0x62 then hvSetExit v HX_INTR 0L 0L
    elif code = 0x76 then hvSetExit v HX_INVD 0L 0L
    elif code >= 0x80 && code <= 0x8C then hvSetExit v HX_UD (int64 code) 0L
    elif code >= 0x40 && code < 0x60 then hvSetExit v HX_EXC (int64 (code - 0x40)) i1
    elif code = -1 then hvSetExit v HX_FAIL 0L 0L
    else hvSetExit v HX_OTHER (int64 code) i1

// VMX: re-queue an event cut short by the exit.
let hvVmxReinject (s: KPtr) =
    let idt = vmrI s 0x4408
    if idt &&& (1 <<< 31) <> 0 then
        vmw32 s 0x4016 (idt &&& ~~~(1 <<< 12))
        if idt &&& (1 <<< 11) <> 0 then vmw32 s 0x4018 (vmrI s 0x440A)
        let typ = (idt >>> 8) &&& 7
        if typ = 4 || typ = 5 || typ = 6 then vmw32 s 0x401A (vmrI s 0x440C)

let hvVmxDecode (v: KPtr) =
    let s = hvS v
    let reason = vmrI s 0x4402
    let basic = reason &&& 0xFFFF
    let q = vmr s 0x6400
    kWr64 v (VC_RAW * 1<bytes>) (int64 reason)
    kWr64 v (VC_RAWQUAL * 1<bytes>) q
    kWr64 v (VC_NRIP * 1<bytes>) (vmr s 0x681E + int64 (vmrI s 0x440C))
    hvVmxReinject s
    let qi = int (q &&& hvM32)
    if reason &&& (1 <<< 31) <> 0 then hvSetExit v HX_FAIL (int64 basic) q
    elif basic = 12 then hvSetExit v HX_HLT 0L 0L
    elif basic = 30 then
        let sz = (qi &&& 7) + 1
        let isIn = (qi >>> 3) &&& 1
        let str = (qi >>> 4) &&& 1
        let rep = (qi >>> 5) &&& 1
        hvSetExit v HX_IO (int64 ((qi >>> 16) &&& 0xFFFF)) (int64 (sz ||| (isIn <<< 8) ||| (str <<< 9) ||| (rep <<< 10)))
    elif basic = 31 then hvSetExit v HX_RDMSR (kRd64 v (8 * 1<bytes>) &&& hvM32) 0L
    elif basic = 32 then hvSetExit v HX_WRMSR (kRd64 v (8 * 1<bytes>) &&& hvM32) 0L
    elif basic = 10 then hvSetExit v HX_CPUID 0L 0L
    elif basic = 48 then
        let w = (q >>> 1) &&& 1L
        let f = (q >>> 2) &&& 1L
        hvSetExit v HX_NPF (vmr s 0x2400) (w ||| (f <<< 1))
    elif basic = 1 then hvSetExit v HX_INTR 0L 0L
    elif basic = 7 then hvSetExit v HX_IRQWIN 0L 0L
    elif basic = 2 then hvSetExit v HX_SHUTDOWN 0L 0L
    elif basic = 55 then hvSetExit v HX_XSETBV 0L 0L
    elif basic = 18 then hvSetExit v HX_VMCALL 0L 0L
    elif basic = 52 then hvSetExit v HX_PREEMPT 0L 0L
    elif basic = 28 then hvSetExit v HX_CR (int64 (qi &&& 0xFFFF)) (int64 ((qi >>> 16) &&& 0xFFFF))
    elif basic = 3 then hvSetExit v HX_INIT 0L 0L
    elif basic = 4 then hvSetExit v HX_SIPI (int64 (qi &&& 0xFF)) 0L
    elif basic = 40 then hvSetExit v HX_PAUSE 0L 0L
    elif basic = 13 then hvSetExit v HX_INVD 0L 0L
    elif (basic >= 19 && basic <= 27) || basic = 36 || basic = 39 || basic = 51 || basic = 50 || basic = 53 then hvSetExit v HX_UD (int64 basic) 0L
    elif basic = 0 then
        let ii = vmrI s 0x4404
        if (ii >>> 8) &&& 7 = 2 then hvSetExit v HX_NMI 0L 0L
        else hvSetExit v HX_EXC (int64 (ii &&& 0xFF)) (int64 (vmrI s 0x4406))
    else hvSetExit v HX_OTHER (int64 basic) q

// VMX MOV to/from CR0/CR4 for the owned bits: emulated here, never seen by
// the VMM. Returns 1 if handled.
let hvVmxCrAccess (v: KPtr) : int =
    let q = int (hvExitQ1 v)
    let cr = q &&& 15
    let typ = (q >>> 4) &&& 3
    let gpr = (q >>> 8) &&& 15
    let rip = hvRip v
    let nrip = kRd64 v (VC_NRIP * 1<bytes>)
    if typ = 0 then
        let x = if gpr = GR_RSP then hvRsp v else hvGpr v gpr
        if cr = 0 then hvSetCr0 v x
        elif cr = 4 then hvSetCr4 v x
        else ()
        hvSetRip v nrip
        1
    elif typ = 1 then
        let x = if cr = 0 then hvCr0 v elif cr = 4 then hvCr4 v else 0L
        if gpr = GR_RSP then hvSetRsp v x else hvSetGpr v gpr x
        hvSetRip v nrip
        1
    elif typ = 2 then
        hvSetCr0 v (hvCr0 v &&& ~~~8L)
        hvSetRip v nrip
        1
    else
        let src = hvExitQ2 v &&& 15L
        hvSetCr0 v ((hvCr0 v &&& ~~~14L) ||| src ||| (hvCr0 v &&& 1L))
        hvSetRip v nrip
        if rip = 0L then 0 else 1

// Run the guest until an exit the VMM must see or the absolute slice
// deadline: VMX uses the preemption timer, SVM a host LAPIC one-shot
// (vector 48) which forces an INTR exit. Returns the HX_* code.
let hvVcpuRun (v: KPtr) (tscLimit: int64<tsc>) : int =
    let s = hvS v
    let svm = hvIsSvm v
    if kRd64 v (VC_CPU * 1<bytes>) <> int64 (getLapicId () + 1) || not (svm || hvVmxCurrent v) then
        kernelPanic "HV: guest entry without a loaded vCPU"
    let mutable code = HX_NONE
    while code = HX_NONE do
        if svm then
            // Keep the local one-shot across short exits. A different
            // host CPU's timer has no bearing on this vCPU's deadline.
            let wasEnabled = irqSaveDisable ()
            let now = cycles ()
            let armed = kRd64 v (VC_TIMER_END * 1<bytes>) * 1L<tsc>
            if armed <= now || tscLimit < armed then
                procTimerArm (tscLimit - now)
                kWr64 v (VC_TIMER_END * 1<bytes>) (int64 tscLimit)
            let _ = hvInvoke (kAdd s (STUB_SVMRUN * 1<bytes>)) (int64 v)
            irqRestore wasEnabled
            hvSvmDecode v
            code <- int (kRd64 v (VC_EXIT * 1<bytes>))
            hvCountExit v code
            // INTR may have consumed the one-shot before its nominal
            // absolute deadline (the LAPIC count rounds down).
            if code = HX_INTR then hvSvmStopTimer v
        else
            let shift = int (kRd64 v (VC_PREEMPT * 1<bytes>))
            let d = int64 (tscLimit - cycles ())
            let t = if d <= 0L then 0L else d >>> shift
            vmw32 s 0x482E (int (min hvM32 t))
            let rc = hvInvoke (kAdd s (STUB_VMXRUN * 1<bytes>)) (int64 v)
            if rc <> 0L then
                kWr64 v (VC_ENTRYFAIL * 1<bytes>) (int64 (vmrI s 0x4400))
                hvSetExit v HX_FAIL (int64 (vmrI s 0x4400)) (kRd64 v (VC_FAILFL * 1<bytes>))
                hvCountExit v HX_FAIL
                code <- HX_FAIL
            else
                hvVmxDecode v
                let c = int (kRd64 v (VC_EXIT * 1<bytes>))
                hvCountExit v c
                if c = HX_CR then
                    if hvVmxCrAccess v = 0 then code <- HX_CR
                    elif cycles () >= tscLimit then code <- HX_PREEMPT
                else code <- c
    code

// Advance RIP past the exiting instruction.
let hvSkip (v: KPtr) =
    let n = kRd64 v (VC_NRIP * 1<bytes>)
    if n <> 0L then hvSetRip v n
    // the STI / MOV SS shadow ends with the emulated instruction
    if hvIsSvm v then
        let b = vcVmcb v
        kWr64 b (0x68 * 1<bytes>) (kRd64 b (0x68 * 1<bytes>) &&& ~~~1L)
    else
        let s = hvS v
        let ib = vmrI s 0x4824
        if ib &&& 3 <> 0 then vmw32 s 0x4824 (ib &&& ~~~3)

// Guest XCR0 for XSETBV exits (validated by the VMM).
let hvSetXcr0 (v: KPtr) (x: int64) = kWr64 v (VC_GXCR0 * 1<bytes>) x

// --- Initial CPU states ----------------------------------------------------

// 64-bit long mode, flat segments per the Linux 64-bit boot protocol:
// CS = 0x10, DS/ES/SS = 0x18, paging on with guest page tables at cr3.
// Addresses are guest-physical / guest-linear (int64).
let hvSetupLongMode (v: KPtr) (rip: int64) (rsp: int64) (cr3: int64) (gdt: int64) =
    let code64 = 0x9B ||| (1 <<< 9) ||| (1 <<< 11)
    let data = 0x93 ||| (1 <<< 10) ||| (1 <<< 11)
    hvSetSeg v SEG_CS 0x10 0L (-1) code64
    hvSetSeg v SEG_DS 0x18 0L (-1) data
    hvSetSeg v SEG_ES 0x18 0L (-1) data
    hvSetSeg v SEG_SS 0x18 0L (-1) data
    hvSetSeg v SEG_FS 0x18 0L (-1) data
    hvSetSeg v SEG_GS 0x18 0L (-1) data
    hvSetSeg v SEG_TR 0 0L 0x67 0x8B
    hvSetSeg v SEG_LDTR 0 0L 0xFFFF 0x82
    hvSetDtr v 0 gdt 0x1F
    hvSetDtr v 1 0L 0
    if hvIsSvm v = false then hvVmxGuestMisc v
    hvSetEferRaw v ((1L <<< 8) ||| (1L <<< 10))
    hvSetCr4 v 0x20L
    hvSetCr3 v cr3
    hvSetCr0 v ((1L <<< 31) ||| 0x33L)
    hvSetRip v rip
    hvSetRsp v rsp
    hvSetRflags v 2L

// Real mode at cs:ip (AP start after SIPI: cs = vector << 8, ip = 0).
let hvSetupRealMode (v: KPtr) (csSel: int) (ip: int) =
    let dataRm = 0x93
    hvSetSeg v SEG_CS csSel (int64 (csSel <<< 4)) 0xFFFF 0x9B
    hvSetSeg v SEG_DS 0 0L 0xFFFF dataRm
    hvSetSeg v SEG_ES 0 0L 0xFFFF dataRm
    hvSetSeg v SEG_SS 0 0L 0xFFFF dataRm
    hvSetSeg v SEG_FS 0 0L 0xFFFF dataRm
    hvSetSeg v SEG_GS 0 0L 0xFFFF dataRm
    hvSetSeg v SEG_TR 0 0L 0xFFFF 0x8B
    hvSetSeg v SEG_LDTR 0 0L 0xFFFF 0x82
    hvSetDtr v 0 0L 0xFFFF
    hvSetDtr v 1 0L 0xFFFF
    if hvIsSvm v = false then hvVmxGuestMisc v
    hvSetEferRaw v 0L
    hvSetCr4 v 0L
    hvSetCr3 v 0L
    hvSetCr0 v 0x10L
    hvSetRip v (int64 ip)
    hvSetRsp v 0L
    hvSetRflags v 2L

// Guest reset (reboot or SIPI): drop pending events, debug state, GPRs and XCR0.
let hvVcpuResetState (v: KPtr) =
    let mutable i = 0
    while i < 16 do
        kWr64 v ((i * 8) * 1<bytes>) 0L
        i <- i + 1
    kWr64 v (VC_GXCR0 * 1<bytes>) 1L
    kZero (kAdd v VC_DR_ADDR) 32<bytes>
    // FPU back to init state: XRSTOR would #GP on XSTATE_BV bits beyond XCR0 = 1
    let gx = kRdPtr v (VC_GXSAVE * 1<bytes>)
    kZero gx (4096 * 1<bytes>)
    kWr16 gx (0 * 1<bytes>) 0x37F
    kWr32 gx (24 * 1<bytes>) 0x1F80
    hvIrqWindow v 0
    if hvIsSvm v then
        let b = vcVmcb v
        kWr8 b 0x5C<bytes> 1
        kWr64 b 0xA8<bytes> 0L
        kWr64 b 0x68<bytes> 0L
        kWr64 b 0x568<bytes> DR6_RESET
        kWr64 b 0x560<bytes> DR7_RESET
    else
        let s = hvS v
        kWr64 v VC_DR6 DR6_RESET
        vmw s 0x681A DR7_RESET
        vmw s 0x2802 0L
        vmw s 0x4016 0L
        vmw s 0x4824 0L
        vmw s 0x6822 0L

// The worker has already released this vCPU before retiring it.
let hvVcpuFree (v: KPtr) =
    if kRd64 v (VC_LOADED * 1<bytes>) <> 0L || kRd64 v (VC_TIMER_END * 1<bytes>) <> 0L then
        kernelPanic "HV: freeing a vCPU before release"
    let mutable i = 0
    while i < VCPU_PAGES do
        pageFreeK (kAdd v ((i * 4096) * 1<bytes>))
        i <- i + 1

// Free an NPT/EPT tree (not the memory it maps)
let hvNptPresent (e: int64) = e &&& 7L <> 0L
let hvNptAddr (e: int64) = kvaOfPaddr (paddrOf (e &&& 0x000FFFFFFFFFF000L))
let hvNptFreePd (pd: KPtr) =
    let mutable i = 0
    while i < 512 do
        let e = kRd64 pd (i * 8<bytes>)
        if hvNptPresent e && e &&& 0x80L = 0L then pageFreeK (hvNptAddr e)
        i <- i + 1
    pageFreeK pd
let hvNptFree (root: KPtr) =
    if ArchHw.isArm64 then ArchHv.s2FreeTree root
    else
    let mutable i = 0
    while i < 512 do
        let e = kRd64 root (i * 8<bytes>)
        if hvNptPresent e then
            let pdpt = hvNptAddr e
            let mutable j = 0
            while j < 512 do
                let f = kRd64 pdpt (j * 8<bytes>)
                if hvNptPresent f && f &&& 0x80L = 0L then hvNptFreePd (hvNptAddr f)
                j <- j + 1
            pageFreeK pdpt
        i <- i + 1
    pageFreeK root
