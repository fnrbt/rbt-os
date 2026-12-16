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

// --- int32 port (os/addr.fs): raw memory is KPtr, 64-bit quantities
// (guest registers, guest-physical addresses, TSC, MSR values) are int64.
// The fsc intrinsics below still take and return int (64-bit under fsc):
// every crossing goes through these wrappers, so the rbt pack only changes
// them. ---
let hvM32 = (1L <<< 32) - 1L
let hvTsc () : int64 = int64 (cpuRdtsc ())
let hvRdMsr (msr: int) : int64 = int64 (cpuReadMsr msr)
let hvWrMsr (msr: int) (x: int64) = cpuWriteMsr msr (int x)
let hvRdCr0 () : int64 = int64 (cpuReadCr0 ())
let hvRdCr3 () : int64 = int64 (cpuReadCr3 ())
let hvRdCr4 () : int64 = int64 (cpuReadCr4 ())
let hvWrCr0 (x: int64) = cpuWriteCr0 (int x)
let hvWrCr4 (x: int64) = cpuWriteCr4 (int x)
// A raw stub (scripts/hv_stubs.S) through a fake closure: RSI = arg, result RAX
let hvCall1 (clo: KPtr) (arg: int64) : int64 = int64 (callClosure1 (int clo) (int arg))
let hvCall1K (clo: KPtr) (arg: KPtr) : int64 = int64 (callClosure1 (int clo) (int arg))
let hvCall0 (clo: KPtr) : int64 = int64 (callRaw0 (int clo))
// 64-bit slot holding a small int / a KPtr
let hvRdI (k: KPtr) (off: int) : int = int (kRd64 k off)
let hvWrI (k: KPtr) (off: int) (x: int) = kWr64 k off (int64 x)
let hvZero (k: KPtr) (bytes: int) = memzero (int k) bytes
let hvPageFree (k: KPtr) = pageFree (int k)
let hvNull (k: KPtr) = int64 k = 0L
let hvCopy (dst: KPtr) (src: KPtr) (bytes: int) = memCopy (int dst) (int src) bytes
// 64-bit msg fields (msgs stay int handles until M's MsgH change; only these
// two wrappers know the msg API's value width)
let hvMsgRdL (m: int) (off: int) : int64 = int64 (msgReadI64 m off)
let hvMsgWrL (m: int) (off: int) (x: int64) = msgWriteI64 m off (int x)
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
let vcVmcb (v: KPtr) = kAdd v 0x1000
let vcAux (v: KPtr) = kAdd v 0x2000
let vcMsrMap (v: KPtr) = kAdd v 0x5000
let vcIoMap (v: KPtr) = kAdd v 0x7000
let vcStubPage (v: KPtr) = kAdd v 0xA000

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
let mutable hvCpuTable : KPtr = kptrNull
let hvCpuLockWord : int[] = Array.zeroCreate 1
let hvCpuLock () = objAddr hvCpuLockWord + 16

// CPUID through a private stub page (block at stub page + 0xF00).
let hvCpuidRaw (stubs: KPtr) (leaf: int) (sub: int) =
    let b = kAdd stubs 0xF00
    hvWrI b 0 leaf
    hvWrI b 8 sub
    let _ = hvCall1K (kAdd stubs 0x60) b
    ()
// CPUID output registers (32-bit values; bit tests only)
let hvCpuidA (stubs: KPtr) = int (kRd64 stubs 0xF10 &&& hvM32)
let hvCpuidB (stubs: KPtr) = int (kRd64 stubs 0xF18 &&& hvM32)
let hvCpuidC (stubs: KPtr) = int (kRd64 stubs 0xF20 &&& hvM32)
let hvCpuidD (stubs: KPtr) = int (kRd64 stubs 0xF28 &&& hvM32)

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

let hvStubSet (page: KPtr) (slot: int) (off: int) =
    kWr64 page slot 0L
    kWrPtr page (slot + 8) (kAdd page (0x100 + off))

let hvStubInstall (page: KPtr) =
    let n = Array.length hvStubBytes
    let mutable i = 0
    while i < n do
        kWr8 page (0x100 + i) hvStubBytes.[i]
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

// VMXON / VMPTRLD / VMCLEAR of a physical page: 0 = ok
let hvVmxAddrOp (stubs: KPtr) (slot: int) (pa: PAddr) : int =
    kWr64 stubs 0xF00 (int64 pa)
    int (hvCall1K (kAdd stubs slot) (kAdd stubs 0xF00))

// VMCS fields are up to 64 bits wide: values are int64
let vmw (stubs: KPtr) (field: int) (value: int64) =
    hvWrI stubs 0xF40 field
    kWr64 stubs 0xF48 value
    let _ = hvCall1K (kAdd stubs STUB_VMWRITE) (kAdd stubs 0xF40)
    ()
let vmwI (stubs: KPtr) (field: int) (value: int) = vmw stubs field (int64 value)

let vmr (stubs: KPtr) (field: int) : int64 =
    hvWrI stubs 0xF40 field
    hvCall1K (kAdd stubs STUB_VMREAD) (kAdd stubs 0xF40)
// a VMCS field of at most 32 bits
let vmrI (stubs: KPtr) (field: int) : int = int (vmr stubs field &&& hvM32)

let hvXgetbv (stubs: KPtr) : int64 = hvCall0 (kAdd stubs STUB_XGETBV)
let hvXsetbv (stubs: KPtr) (x: int64) =
    let _ = hvCall1 (kAdd stubs STUB_XSETBV) x
    ()

// ============================================================================
// Per-CPU enable (lazy: on whatever CPU a vCPU is about to run)
// ============================================================================

let hvCpuTableEnsure () =
    if hvNull hvCpuTable then
        spinLock (hvCpuLock ())
        if hvNull hvCpuTable then
            let t = pageAllocContiguousK 2
            if not (hvNull t) then hvZero t 8192
            hvCpuTable <- t
        spinUnlock (hvCpuLock ())

let hvCpuEntry () = kAdd hvCpuTable (getLapicId () * 32)

// XSAVE on (CR4.OSXSAVE) with XCR0 = x87|SSE|AVX as supported. Returns the
// host XCR0, or 0 when the CPU has no XSAVE (stubs then use FXSAVE).
let hvCpuXsaveEnable (stubs: KPtr) : int64 =
    hvCpuidRaw stubs 1 0
    let c = hvCpuidC stubs
    if c &&& (1 <<< 26) = 0 then 0L
    else
        let cr4 = hvRdCr4 ()
        if cr4 &&& (1L <<< 18) = 0L then hvWrCr4 (cr4 ||| (1L <<< 18))
        hvCpuidRaw stubs 0xD 0
        let sup = int64 (hvCpuidA stubs &&& 7)
        let cur = hvXgetbv stubs
        if cur &&& sup <> sup then hvXsetbv stubs (cur ||| sup)
        hvXgetbv stubs

let hvSvmCpuEnable (stubs: KPtr) : int =
    let e = hvCpuEntry ()
    if hvRdI e 0 = 1 then 1
    else
        let vmcr = hvRdMsr hvMsrVmCr
        if vmcr &&& (1L <<< 4) <> 0L then 0
        else
            let hs = pageAllocK ()
            if hvNull hs then 0
            else
                hvZero hs 4096
                let efer = hvRdMsr hvMsrEfer
                hvWrMsr hvMsrEfer (efer ||| (1L <<< 12))
                hvWrMsr hvMsrHsavePa (int64 (paddrOfKva hs))
                kWrPtr e 8 hs
                hvWrI e 0 1
                1

let hvVmxRevision () = int (hvRdMsr 0x480 &&& 0x7FFFFFFFL)

let hvVmxCpuEnable (stubs: KPtr) : int =
    let e = hvCpuEntry ()
    if hvRdI e 0 = 1 then 1
    else
        let fc = hvRdMsr 0x3A
        if fc &&& 1L = 1L && fc &&& 4L = 0L then 0
        else
            if fc &&& 1L = 0L then hvWrMsr 0x3A (fc ||| 5L)
            let cr0 = hvRdCr0 ()
            let cr0f = (cr0 ||| (hvRdMsr 0x486 &&& hvM32)) &&& (hvRdMsr 0x487 &&& hvM32)
            hvWrCr0 cr0f
            let cr4 = hvRdCr4 () ||| (1L <<< 13)
            let cr4f = (cr4 ||| (hvRdMsr 0x488 &&& hvM32)) &&& (hvRdMsr 0x489 &&& hvM32)
            hvWrCr4 cr4f
            let r = pageAllocK ()
            if hvNull r then 0
            else
                hvZero r 4096
                kWr32 r 0 (hvVmxRevision ())
                let rc = hvVmxAddrOp stubs STUB_VMXON (paddrOfKva r)
                if rc <> 0 then
                    putS "[HV] VMXON failed rc="
                    putd rc
                    nl ()
                    0
                else
                    kWrPtr e 8 r
                    hvWrI e 0 1
                    1

// ============================================================================
// Nested page table entries (EPT and NPT use the x86-64 radix layout)
// ============================================================================

// Leaf / table entries: NPT = P|RW|US (+PS); EPT = R|W|X, WB memtype on leaves.
// Entries hold host-physical addresses (PAddr); the tables are host pages.
let hvNptPaMask = (1L <<< 52) - 4096L
let hvNptTable (vendor: int) (pa: PAddr) = int64 pa ||| 7L
let hvNptLeaf4K (vendor: int) (pa: PAddr) =
    if vendor = HV_VMX then int64 pa ||| (6L <<< 3) ||| 7L else int64 pa ||| 7L
let hvNptLeaf2M (vendor: int) (pa: PAddr) = hvNptLeaf4K vendor pa ||| (1L <<< 7)
// Index of a guest-physical address at a table level (0 = PT .. 3 = PML4)
let hvNptIdx (gpa: int64) (level: int) = int ((gpa >>> (12 + 9 * level)) &&& 511L)

// Next level of an NPT walk, allocating a zeroed table. kptrNull = out of memory.
let hvNptNext (vendor: int) (table: KPtr) (idx: int) : KPtr =
    let e = kRd64 table (idx * 8)
    if e &&& 7L <> 0L then kvaOfPaddr (paddrOf (e &&& hvNptPaMask))
    else
        let t = pageAllocK ()
        if hvNull t then kptrNull
        else
            hvZero t 4096
            kWr64 table (idx * 8) (hvNptTable vendor (paddrOfKva t))
            t

// Map one 2 MiB guest-physical page. Returns 0 on allocation failure.
let hvNptMap2M (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) : int =
    let pdpt = hvNptNext vendor root (hvNptIdx gpa 3)
    if hvNull pdpt then 0
    else
        let pd = hvNptNext vendor pdpt (hvNptIdx gpa 2)
        if hvNull pd then 0
        else
            kWr64 pd (hvNptIdx gpa 1 * 8) (hvNptLeaf2M vendor hpa)
            1

// Map one 4 KiB page (the 2 MiB slot must not be a large leaf).
let hvNptMap4K (vendor: int) (root: KPtr) (gpa: int64) (hpa: PAddr) : int =
    let pdpt = hvNptNext vendor root (hvNptIdx gpa 3)
    if hvNull pdpt then 0
    else
        let pd = hvNptNext vendor pdpt (hvNptIdx gpa 2)
        if hvNull pd then 0
        else
            let pt = hvNptNext vendor pd (hvNptIdx gpa 1)
            if hvNull pt then 0
            else
                kWr64 pt (hvNptIdx gpa 0 * 8) (hvNptLeaf4K vendor hpa)
                1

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
    let a = kAdd map (baseByte + bit / 8)
    let m = 3 <<< (bit &&& 7)
    kWr8 a 0 (kRd8 a 0 &&& ~~~m)

let hvVmxMsrPermClear (map: KPtr) (msr: int) =
    let lo = msr &&& 0x1FFF
    let hi = if msr >>> 13 = 0 then 0 else 0x400
    let a = kAdd map (hi + lo / 8)
    let m = 1 <<< (lo &&& 7)
    kWr8 a 0 (kRd8 a 0 &&& ~~~m)
    let w = kAdd a 0x800
    kWr8 w 0 (kRd8 w 0 &&& ~~~m)

let hvFill (a: KPtr) (bytes: int) (v: int64) =
    let mutable i = 0
    while i < bytes do
        kWr64 a i v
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
    let o = kAdd (vcVmcb v) (hvSvmSegOff seg)
    kWr16 o 0 sel
    kWr16 o 2 attr
    kWr32 o 4 limit
    kWr64 o 8 bse

let hvSvmInit (v: KPtr) =
    let b = vcVmcb v
    hvZero b 4096
    // misc1: INTR NMI SMI VINTR? (window) CPUID INVD HLT IOIO MSR SHUTDOWN
    // + PAUSE (bit 23) with a filter count: spinning vCPUs give up their turn
    let m1 = 1 ||| 2 ||| 4 ||| (1 <<< 18) ||| (1 <<< 22) ||| (1 <<< 23) ||| (1 <<< 24) ||| (1 <<< 27) ||| (1 <<< 28) ||| (1 <<< 31)
    kWr32 b 0x0C m1
    kWr16 b 0x3E 4000
    // misc2: VMRUN VMMCALL VMLOAD VMSAVE STGI CLGI SKINIT RDTSCP ICEBP MONITOR MWAIT MWAIT_COND XSETBV
    let m2 = 1 ||| 2 ||| 4 ||| 8 ||| 16 ||| 32 ||| 64 ||| 128 ||| 256 ||| (1 <<< 10) ||| (1 <<< 11) ||| (1 <<< 12) ||| (1 <<< 13)
    kWr32 b 0x10 m2
    kWr32 b 0x08 (1 <<< 18)          // #MC
    hvFill (vcIoMap v) 12288 (-1L)
    hvFill (vcMsrMap v) 8192 (-1L)
    hvPassMsrs HV_SVM (vcMsrMap v)
    kWr64 b 0x40 (int64 (paddrOfKva (vcIoMap v)))
    kWr64 b 0x48 (int64 (paddrOfKva (vcMsrMap v)))
    kWr32 b 0x58 1                   // ASID
    kWr8 b 0x5C 1                    // flush all on the first run
    kWr64 b 0x60 (1L <<< 24)         // V_INTR_MASKING
    kWr64 b 0x90 1L                  // nested paging
    kWr64 b 0xB0 (kRd64 v VC_NPTROOT)
    kWr64 b 0x668 ((0x0007_0406L <<< 32) ||| 0x0007_0406L)   // g_PAT power-on value
    kWr64 b 0x568 ((0xFFFFL <<< 16) ||| 0x0FF0L)            // DR6
    kWr64 b 0x560 0x400L                                      // DR7
    kWr64 v VC_STUB_VMCB (int64 (paddrOfKva b))
    kWr64 v VC_STUB_HSAVE (int64 (paddrOfKva (vcAux v)))
    hvZero (vcAux v) 4096

// --- VMX ---------------------------------------------------------------------

// Allowed-0/1 adjust against a capability MSR (low = must be 1, high = may be 1)
let hvVmxAdj (want: int) (msr: int) : int =
    let cap = hvRdMsr msr
    int ((int64 want ||| (cap &&& hvM32)) &&& ((cap >>> 32) &&& hvM32))

let hvVmxTrue () = int ((hvRdMsr 0x480 >>> 55) &&& 1L)

let VMX_PROC_IRQWIN = 1 <<< 2

// a 32-bit VMCS field (controls, limits, access rights): bit 31 may be set
let vmw32 (stubs: KPtr) (field: int) (value: int) = vmw stubs field (int64 value &&& hvM32)

// MSR area entries: index (u32), reserved, value (u64). Guest area (entry
// load + exit store) at aux+0, host area (exit load) at aux+0x800.
let hvVmxMsrList (i: int) =
    if i = 0 then hvMsrStar elif i = 1 then hvMsrLstar
    elif i = 2 then hvMsrCstar elif i = 3 then hvMsrSfmask
    else hvMsrKgsBase

let hvS (v: KPtr) = kRdPtr v VC_STUBS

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
    let blk = kAdd s 0xF80
    let _ = hvCall1K (kAdd s STUB_SYSREGS) blk
    let gdtBase = kRd64 blk 2
    let idtBase = kRd64 blk 18
    let tr = hvRdI blk 32 &&& 0xFFF8
    let d = kAdd (kptrOf gdtBase) tr
    let lo = kRd64 d 0
    let hi = kRd64 d 8
    let trBase = ((lo >>> 16) &&& 0xFFFFFFL) ||| (((lo >>> 56) &&& 0xFFL) <<< 24) ||| ((hi &&& hvM32) <<< 32)
    vmw s 0x6C00 (hvRdCr0 ())
    vmw s 0x6C02 (hvRdCr3 ())
    vmw s 0x6C04 (hvRdCr4 ())
    vmw32 s 0xC02 (cpuReadCS () &&& 0xFFF8)
    vmw32 s 0xC04 (hvRdI blk 40 &&& 0xFFF8)
    vmw32 s 0xC06 (hvRdI blk 48 &&& 0xFFF8)
    vmw32 s 0xC00 (hvRdI blk 56 &&& 0xFFF8)
    vmw32 s 0xC08 (hvRdI blk 64 &&& 0xFFF8)
    vmw32 s 0xC0A (hvRdI blk 72 &&& 0xFFF8)
    vmw32 s 0xC0C tr
    vmw s 0x6C06 (hvRdMsr hvMsrFsBase)
    vmw s 0x6C08 (hvRdMsr hvMsrGsBase)
    vmw s 0x6C0A trBase
    vmw s 0x6C0C gdtBase
    vmw s 0x6C0E idtBase
    vmw s 0x4C00 (hvRdMsr 0x174)
    vmw s 0x6C10 (hvRdMsr 0x175)
    vmw s 0x6C12 (hvRdMsr 0x176)
    vmw s 0x2C00 (hvRdMsr 0x277)
    vmw s 0x2C02 (hvRdMsr hvMsrEfer)
    vmw s 0x6C16 (int64 (kAdd s (0x100 + hvStubOff_vmx_exit)))
    // host MSR values restored on exit
    let ha = kAdd (vcAux v) 0x800
    let mutable i = 0
    while i < 5 do
        kWr64 ha (i * 16 + 8) (hvRdMsr (hvVmxMsrList i))
        i <- i + 1

let hvPa (k: KPtr) : int64 = int64 (paddrOfKva k)

let hvVmxControls (v: KPtr) =
    let s = hvS v
    let tru = hvVmxTrue ()
    let pinM = if tru = 1 then 0x48D else 0x481
    let procM = if tru = 1 then 0x48E else 0x482
    let exitM = if tru = 1 then 0x48F else 0x483
    let entM = if tru = 1 then 0x490 else 0x484
    // pin: external-interrupt exiting, NMI exiting, preemption timer
    let pin = hvVmxAdj (1 ||| 8 ||| 64) pinM
    vmw32 s 0x4000 pin
    let misc = hvRdMsr 0x485
    hvWrI v VC_PREEMPT (if pin &&& 64 <> 0 then int (misc &&& 31L) + 1 else 0)
    // proc: HLT, MWAIT, RDPMC?, unconditional... I/O bitmaps, MSR bitmaps, MONITOR, secondary
    let proc = hvVmxAdj ((1 <<< 7) ||| (1 <<< 10) ||| (1 <<< 25) ||| (1 <<< 28) ||| (1 <<< 29) ||| (1 <<< 31)) procM
    vmw32 s 0x4002 (proc &&& ~~~((1 <<< 15) ||| (1 <<< 16)))
    // proc2: EPT, VPID, unrestricted guest
    let p2 = hvVmxAdj (2 ||| 32 ||| 128) 0x48B
    vmw32 s 0x401E p2
    vmw32 s 0x0000 1                          // VPID
    // exit: host 64-bit, save/load PAT, save/load EFER, save preemption timer
    let ex = hvVmxAdj ((1 <<< 9) ||| (1 <<< 18) ||| (1 <<< 19) ||| (1 <<< 20) ||| (1 <<< 21) ||| (1 <<< 22)) exitM
    vmw32 s 0x400C ex
    // entry: load PAT, load EFER (IA-32e bit set per entry)
    let en = hvVmxAdj ((1 <<< 14) ||| (1 <<< 15)) entM
    vmw32 s 0x4012 en
    vmw32 s 0x4004 (1 <<< 18)                 // #MC
    vmw s 0x2000 (hvPa (vcIoMap v))
    vmw s 0x2002 (hvPa (kAdd (vcIoMap v) 4096))
    vmw s 0x2004 (hvPa (vcMsrMap v))
    vmw s 0x201A (kRd64 v VC_NPTROOT ||| 6L ||| (3L <<< 3))
    vmw s 0x2800 (-1L)
    // MSR areas
    let ga = vcAux v
    let ha = kAdd (vcAux v) 0x800
    let mutable i = 0
    while i < 5 do
        kWr32 ga (i * 16) (hvVmxMsrList i)
        kWr32 ha (i * 16) (hvVmxMsrList i)
        i <- i + 1
    vmw s 0x2006 (hvPa ga)
    vmw32 s 0x400E 5
    vmw s 0x200A (hvPa ga)
    vmw32 s 0x4014 5
    vmw s 0x2008 (hvPa ha)
    vmw32 s 0x4010 5
    // CR0: PG, PE, NE, CD, NW owned by us; CR4: VMXE, PAE
    vmw s 0x6000 ((1L <<< 31) ||| 1L ||| 32L ||| (1L <<< 29) ||| (1L <<< 30))
    vmw s 0x6002 ((1L <<< 13) ||| (1L <<< 5))
    vmw s 0x2804 ((0x0007_0406L <<< 32) ||| 0x0007_0406L)
    vmw s 0x681A 0x400L

let hvVmxInit (v: KPtr) =
    let vmcs = vcVmcb v
    hvZero vmcs 4096
    kWr32 vmcs 0 (hvVmxRevision ())
    hvZero (vcAux v) 4096
    hvFill (vcIoMap v) 8192 (-1L)
    hvFill (vcMsrMap v) 4096 (-1L)
    hvPassMsrs HV_VMX (vcMsrMap v)
    hvWrI v VC_LOADED 0
    hvWrI v VC_LAUNCHED 0

// ============================================================================
// Allocate a vCPU. NPT root must be built already. Returns 0 on failure.
// ============================================================================

// nptRoot: physical address of the NPT/EPT root (written into the VMCB/VMCS)
let hvVcpuAlloc (vendor: int) (vm: KPtr) (id: int) (nptRoot: PAddr) : KPtr =
    let v = pageAllocContiguousK VCPU_PAGES
    if hvNull v then kptrNull
    else
        hvZero v (VCPU_PAGES * 4096)
        hvStubInstall (vcStubPage v)
        kWrPtr v VC_STUBS (vcStubPage v)
        hvWrI v VC_VENDOR vendor
        hvWrI v VC_ID id
        kWrPtr v VC_VM vm
        kWr64 v VC_NPTROOT (int64 nptRoot)
        kWrPtr v VC_GXSAVE (kAdd v 0x3000)
        kWrPtr v VC_HXSAVE (kAdd v 0x4000)
        // guest FPU init state: MXCSR 0x1F80, FCW 0x37F (XSTATE_BV = 0 -> init)
        kWr16 v 0x3000 0x37F
        kWr32 v (0x3000 + 24) 0x1F80
        kWr64 v VC_GXCR0 1L
        if vendor = HV_SVM then hvSvmInit v else hvVmxInit v
        v

// ============================================================================
// Guest register state (vendor-neutral accessors)
// ============================================================================

let hvGpr (v: KPtr) (i: int) : int64 = kRd64 v (i * 8)
let hvSetGpr (v: KPtr) (i: int) (x: int64) = kWr64 v (i * 8) x

let hvIsSvm (v: KPtr) = hvRdI v VC_VENDOR = HV_SVM

// Guest registers are int64 (natural width)
let hvRip (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x578 else vmr (hvS v) 0x681E
let hvSetRip (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x578 x else vmw (hvS v) 0x681E x
let hvRsp (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x5D8 else vmr (hvS v) 0x681C
let hvSetRsp (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x5D8 x else vmw (hvS v) 0x681C x
let hvRflags (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x570 else vmr (hvS v) 0x6820
let hvSetRflags (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x570 x else vmw (hvS v) 0x6820 x
// RFLAGS.IF (0/1)
let hvIf (v: KPtr) : int = int ((hvRflags v >>> 9) &&& 1L)
let hvCr0 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x558 else kRd64 v VC_CR0SH
let hvCr3 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x550 else vmr (hvS v) 0x6802
let hvCr4 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x548 else kRd64 v VC_CR4SH
let hvCr2 (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x640 else kRd64 v VC_CR2
// EFER as the guest sees it (SVME hidden on SVM)
let hvEfer (v: KPtr) : int64 =
    if hvIsSvm v then kRd64 (vcVmcb v) 0x4D0 &&& ~~~(1L <<< 12) else kRd64 v VC_EFER
let hvCpl (v: KPtr) : int =
    if hvIsSvm v then kRd8 (vcVmcb v) 0x4CB
    else (vmrI (hvS v) 0x4818 >>> 5) &&& 3
let hvCsL (v: KPtr) : int =
    if hvIsSvm v then (kRd16 (vcVmcb v) 0x412 >>> 9) &&& 1
    else (vmrI (hvS v) 0x4816 >>> 13) &&& 1
let hvCsBase (v: KPtr) : int64 = if hvIsSvm v then kRd64 (vcVmcb v) 0x418 else vmr (hvS v) 0x6808

// VMX: real CR0/CR4 = guest view + the bits VMX operation needs.
let hvVmxRealCr0 (x: int64) : int64 =
    let f0 = hvRdMsr 0x486 &&& hvM32
    let ug = ~~~((1L <<< 31) ||| 1L)            // unrestricted guest: PG/PE free
    ((x ||| (f0 &&& ug)) ||| 32L) &&& ~~~((1L <<< 29) ||| (1L <<< 30))

let hvVmxSyncEntryCtl (v: KPtr) =
    let s = hvS v
    let en = vmrI s 0x4012
    let lma = int ((kRd64 v VC_EFER >>> 10) &&& 1L)
    let en2 = if lma = 1 then en ||| (1 <<< 9) else en &&& ~~~(1 <<< 9)
    vmw32 s 0x4012 en2
    // real EFER: LMA as computed, LME only while paging (VMX checks)
    vmw s 0x2806 (kRd64 v VC_EFER)

let hvSetCr0 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x558 x
    else
        let s = hvS v
        kWr64 v VC_CR0SH x
        vmw s 0x6004 x
        vmw s 0x6800 (hvVmxRealCr0 x)
        let efer = kRd64 v VC_EFER
        let pg = (x >>> 31) &&& 1L
        let lme = (efer >>> 8) &&& 1L
        let efer2 = if pg = 1L && lme = 1L then efer ||| (1L <<< 10) else efer &&& ~~~(1L <<< 10)
        kWr64 v VC_EFER efer2
        hvVmxSyncEntryCtl v

let hvSetCr3 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x550 x else vmw (hvS v) 0x6802 x

let hvSetCr4 (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x548 x
    else
        let s = hvS v
        kWr64 v VC_CR4SH x
        vmw s 0x6006 x
        let f0 = hvRdMsr 0x488 &&& hvM32
        vmw s 0x6804 (x ||| f0 ||| (1L <<< 13))

let hvSetEfer (v: KPtr) (x: int64) =
    if hvIsSvm v then
        // LMA is the CPU's; keep it, force SVME
        let cur = kRd64 (vcVmcb v) 0x4D0
        let x2 = (x &&& ~~~(1L <<< 10)) ||| (cur &&& (1L <<< 10)) ||| (1L <<< 12)
        kWr64 (vcVmcb v) 0x4D0 x2
    else
        let cur = kRd64 v VC_EFER
        kWr64 v VC_EFER ((x &&& ~~~(1L <<< 10)) ||| (cur &&& (1L <<< 10)))
        hvVmxSyncEntryCtl v

// Full EFER (incl. LMA) for state set-up.
let hvSetEferRaw (v: KPtr) (x: int64) =
    if hvIsSvm v then kWr64 (vcVmcb v) 0x4D0 (x ||| (1L <<< 12))
    else
        kWr64 v VC_EFER x
        hvVmxSyncEntryCtl v

let hvSetSeg (v: KPtr) (seg: int) (sel: int) (bse: int64) (limit: int) (attr: int) =
    if hvIsSvm v then hvSvmSetSegRaw v seg sel bse limit attr
    else hvVmxSetSegRaw v seg sel bse limit attr

// isIdt = 0: GDTR, 1: IDTR
let hvSetDtr (v: KPtr) (isIdt: int) (bse: int64) (limit: int) =
    if hvIsSvm v then
        let o = kAdd (vcVmcb v) (if isIdt = 1 then 0x480 else 0x460)
        kWr32 o 4 limit
        kWr64 o 8 bse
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

// Make the vCPU runnable on the current CPU. Returns 0 if virtualization
// cannot be enabled here.
let hvVcpuLoad (v: KPtr) : int =
    let cpu0 = getLapicId () + 1
    // fast path: still on the CPU it was last loaded on (SVM: nothing to do;
    // VMX: the VMCS is still current unless hvVcpuPut cleared it)
    if hvRdI v VC_CPU = cpu0 && (hvIsSvm v || hvRdI v VC_LOADED = 1) then 1
    else
    hvCpuTableEnsure ()
    let s = hvS v
    let cpu = cpu0
    let hx = hvCpuXsaveEnable s
    kWr64 v VC_HXCR0 hx
    hvWrI v VC_USEXSAVE (if hx <> 0L then 1 else 0)
    if kRd64 v VC_GXCR0 = 0L then kWr64 v VC_GXCR0 1L
    if hvIsSvm v then
        let ok = hvSvmCpuEnable s
        if ok = 1 && hvRdI v VC_CPU <> cpu then
            kWr8 (vcVmcb v) 0x5C 1     // new CPU: flush this ASID
            hvWrI v VC_CPU cpu
        ok
    else
        let ok = hvVmxCpuEnable s
        if ok = 0 then 0
        else
            if hvRdI v VC_LOADED = 0 then
                let rc = hvVmxAddrOp s STUB_VMPTRLD (paddrOfKva (vcVmcb v))
                if rc = 0 then
                    if hvRdI v VC_CPU = 0 then hvVmxControls v
                    hvVmxHostState v
                    hvWrI v VC_LOADED 1
                    hvWrI v VC_CPU cpu
            hvRdI v VC_LOADED

// Before the VMM proc yields (it may resume on another CPU): VMX must
// VMCLEAR on the CPU that holds the VMCS. SVM needs nothing.
let hvVcpuPut (v: KPtr) =
    if hvIsSvm v = false && hvRdI v VC_LOADED = 1 then
        let _ = hvVmxAddrOp (hvS v) STUB_VMCLEAR (paddrOfKva (vcVmcb v))
        hvWrI v VC_LOADED 0
        hvWrI v VC_LAUNCHED 0

// --- Event injection ---------------------------------------------------------

// Can an external interrupt be delivered now (IF=1, no STI/MOV-SS shadow,
// nothing already queued for injection)?
let hvInterruptible (v: KPtr) : int =
    if hvIsSvm v then
        let b = vcVmcb v
        if kRd64 b 0x570 &&& 0x200L = 0L then 0
        elif kRd64 b 0x68 &&& 1L <> 0L then 0
        elif kRd64 b 0xA8 &&& (1L <<< 31) <> 0L then 0
        else 1
    else
        let s = hvS v
        if vmr s 0x6820 &&& 0x200L = 0L then 0
        elif vmrI s 0x4824 &&& 3 <> 0 then 0
        elif vmrI s 0x4016 &&& (1 <<< 31) <> 0 then 0
        else 1

let hvEventPending (v: KPtr) : int =
    if hvIsSvm v then (if kRd64 (vcVmcb v) 0xA8 &&& (1L <<< 31) <> 0L then 1 else 0)
    else (if vmrI (hvS v) 0x4016 &&& (1 <<< 31) <> 0 then 1 else 0)

// type: 0 = external interrupt, 2 = NMI, 3 = exception
let hvInject (v: KPtr) (vector: int) (typ: int) (hasErr: int) (err: int) =
    let info = (vector &&& 0xFF) ||| (typ <<< 8) ||| (hasErr <<< 11) ||| (1 <<< 31)
    if hvIsSvm v then
        kWr64 (vcVmcb v) 0xA8 ((int64 info &&& hvM32) ||| ((int64 err &&& hvM32) <<< 32))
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
    if hvRdI v VC_IRQWIN <> on then
        hvWrI v VC_IRQWIN on
        if hvIsSvm v then
            let b = vcVmcb v
            let m1 = kRd32 b 0x0C
            let vi = kRd64 b 0x60
            let bits = 256L ||| (15L <<< 16) ||| (1L <<< 20)
            if on = 1 then
                kWr32 b 0x0C (m1 ||| 16)
                kWr64 b 0x60 (vi ||| bits)
            else
                kWr32 b 0x0C (m1 &&& ~~~16)
                kWr64 b 0x60 (vi &&& ~~~bits)
        else
            let s = hvS v
            let p = vmrI s 0x4002
            vmw32 s 0x4002 (if on = 1 then p ||| VMX_PROC_IRQWIN else p &&& ~~~VMX_PROC_IRQWIN)

// --- Exit decoding ---------------------------------------------------------

// Q1/Q2 are int64 (a guest-physical address for NPF); HX_* codes are int
let hvSetExit (v: KPtr) (code: int) (q1: int64) (q2: int64) =
    hvWrI v VC_EXIT code
    kWr64 v VC_Q1 q1
    kWr64 v VC_Q2 q2
let hvExitQ1 (v: KPtr) : int64 = kRd64 v VC_Q1
let hvExitQ2 (v: KPtr) : int64 = kRd64 v VC_Q2

// An event interrupted by the exit is re-queued for the next entry.
let hvSvmReinject (b: KPtr) =
    let ii = kRd64 b 0x88
    if ii &&& (1L <<< 31) <> 0L then kWr64 b 0xA8 ii

let hvSvmDecode (v: KPtr) =
    let b = vcVmcb v
    let code = int (kRd64 b 0x70)                 // -1 = VMEXIT_INVALID
    let i1 = kRd64 b 0x78
    let i2 = kRd64 b 0x80
    hvWrI v VC_RAW code
    kWr64 v VC_NRIP (kRd64 b 0xC8)
    hvSvmReinject b
    if kRd8 b 0x5C <> 0 then kWr8 b 0x5C 0
    if code = 0x78 then hvSetExit v HX_HLT 0L 0L
    elif code = 0x7B then
        let q = int (i1 &&& hvM32)
        let sz = (q >>> 4) &&& 7
        let isIn = q &&& 1
        let str = (q >>> 2) &&& 1
        let rep = (q >>> 3) &&& 1
        hvSetExit v HX_IO (int64 ((q >>> 16) &&& 0xFFFF)) (int64 (sz ||| (isIn <<< 8) ||| (str <<< 9) ||| (rep <<< 10)))
    elif code = 0x7C then
        let msr = kRd64 v 8 &&& hvM32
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
    elif code = 0x77 then hvSetExit v HX_PAUSE 0L 0L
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
    hvWrI v VC_RAW reason
    kWr64 v VC_RAWQUAL q
    kWr64 v VC_NRIP (vmr s 0x681E + int64 (vmrI s 0x440C))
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
    elif basic = 31 then hvSetExit v HX_RDMSR (kRd64 v 8 &&& hvM32) 0L
    elif basic = 32 then hvSetExit v HX_WRMSR (kRd64 v 8 &&& hvM32) 0L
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
    let nrip = kRd64 v VC_NRIP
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

// Run the guest until an exit the VMM must see. tscLimit (absolute TSC, 0 =
// none) bounds the run: VMX uses the preemption timer, SVM a host LAPIC
// one-shot (vector 48; its ISR only EOIs when it interrupts kernel code)
// which forces an INTR exit. Returns the HX_* code.
let hvVcpuRun (v: KPtr) (tscLimit: int64) : int =
    let s = hvS v
    let mutable code = HX_NONE
    while code = HX_NONE do
        if hvIsSvm v then
            if tscLimit > 0L then
                let d = tscLimit - hvTsc ()
                let dd = if d <= 0L then 0 elif d > 0x7FFFFFFFL then 0x7FFFFFFF else int d
                let cnt = if dd = 0 then 1 else tscToLapic dd
                lapicOneShot (if cnt < 1 then 1 elif cnt > 0x7FFFFFFF then 0x7FFFFFFF else cnt)
            let _ = hvCall1K (kAdd s STUB_SVMRUN) v
            if tscLimit > 0L then ptrWrite32 lapicInitCount 0
            kWr64 v VC_EXITS (kRd64 v VC_EXITS + 1L)
            hvSvmDecode v
            code <- hvRdI v VC_EXIT
        else
            let shift = hvRdI v VC_PREEMPT
            if shift > 0 then
                let d = if tscLimit > 0L then tscLimit - hvTsc () else (1L <<< 40)
                let t = if d <= 0L then 0L else d >>> (shift - 1)
                vmw32 s 0x482E (if t > 0x7FFFFFFFL then 0x7FFFFFFF else int t)
            let rc = hvCall1K (kAdd s STUB_VMXRUN) v
            kWr64 v VC_EXITS (kRd64 v VC_EXITS + 1L)
            if rc <> 0L then
                hvWrI v VC_ENTRYFAIL (vmrI s 0x4400)
                hvSetExit v HX_FAIL (int64 (vmrI s 0x4400)) (kRd64 v VC_FAILFL)
                code <- HX_FAIL
            else
                hvVmxDecode v
                let c = hvRdI v VC_EXIT
                if c = HX_CR then
                    if hvVmxCrAccess v = 0 then code <- HX_CR
                else code <- c
    code

// Advance RIP past the exiting instruction.
let hvSkip (v: KPtr) =
    let n = kRd64 v VC_NRIP
    if n <> 0L then hvSetRip v n
    // the STI / MOV SS shadow ends with the emulated instruction
    if hvIsSvm v then
        let b = vcVmcb v
        kWr64 b 0x68 (kRd64 b 0x68 &&& ~~~1L)
    else
        let s = hvS v
        let ib = vmrI s 0x4824
        if ib &&& 3 <> 0 then vmw32 s 0x4824 (ib &&& ~~~3)

// Guest XCR0 for XSETBV exits (validated by the VMM).
let hvSetXcr0 (v: KPtr) (x: int64) = kWr64 v VC_GXCR0 x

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

// Guest reset (reboot): drop pending events, interrupt shadow, GPRs, XCR0.
let hvVcpuResetState (v: KPtr) =
    let mutable i = 0
    while i < 16 do
        kWr64 v (i * 8) 0L
        i <- i + 1
    kWr64 v VC_GXCR0 1L
    // FPU back to init state: XRSTOR would #GP on XSTATE_BV bits beyond XCR0 = 1
    let gx = kRdPtr v VC_GXSAVE
    hvZero gx 4096
    kWr16 gx 0 0x37F
    kWr32 gx 24 0x1F80
    hvIrqWindow v 0
    if hvIsSvm v then
        kWr64 (vcVmcb v) 0xA8 0L
        kWr64 (vcVmcb v) 0x68 0L
    else
        let s = hvS v
        vmw s 0x4016 0L
        vmw s 0x4824 0L

// Free a vCPU block (VMX: VMCLEAR first, on the CPU that holds it)
let hvVcpuFree (v: KPtr) =
    hvVcpuPut v
    let mutable i = 0
    while i < VCPU_PAGES do
        hvPageFree (kAdd v (i * 4096))
        i <- i + 1

// Free an NPT/EPT tree (not the memory it maps)
let hvNptPresent (e: int64) = e &&& 7L <> 0L
let hvNptAddr (e: int64) : KPtr = kvaOfPaddr (paddrOf (e &&& hvNptPaMask))
let hvNptFreePd (pd: KPtr) =
    let mutable i = 0
    while i < 512 do
        let e = kRd64 pd (i * 8)
        if hvNptPresent e && e &&& 0x80L = 0L then hvPageFree (hvNptAddr e)
        i <- i + 1
    hvPageFree pd
let hvNptFree (root: KPtr) =
    let mutable i = 0
    while i < 512 do
        let e = kRd64 root (i * 8)
        if hvNptPresent e then
            let pdpt = hvNptAddr e
            let mutable j = 0
            while j < 512 do
                let f = kRd64 pdpt (j * 8)
                if hvNptPresent f && f &&& 0x80L = 0L then hvNptFreePd (hvNptAddr f)
                j <- j + 1
            hvPageFree pdpt
        i <- i + 1
    hvPageFree root
