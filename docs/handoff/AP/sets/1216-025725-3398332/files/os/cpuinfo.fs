[<AutoOpen>]
module CpuInfo

// CPU identification for both x86 vendors (track AP).
//
// Vendor, family/model/stepping, brand string and the power-management
// features each vendor exposes, read once at boot on the BSP and printed as
// [CPU] lines.  Other code asks cpuIsAmd () / cpuIsIntel () instead of
// assuming Intel leaves and MSRs.
//
// AMD (Family 17h/19h PPRs):
//   CPUID 0x80000001 ECX: bit 2 SVM, bit 29 MONITORX (MWAITX)
//   CPUID 0x80000007 EDX: bit 7 HwPstate, bit 8 invariant TSC, bit 9 CPB
//   CPUID 0x80000008 EBX: bit 27 CPPC (MSR C001_02B0..B3, amd-pstate)
//   MSR C001_0064 P0 (only with HwPstate): bit 63 PstateEn, CpuFid[7:0],
//     CpuDfsId[13:8]; core COF = 200 MHz * Fid / Dfs.  With
//     HWCR (C001_0015) bit 24 TscFreqSel the TSC runs at P0.
// Intel (SDM vol. 2): CPUID 6 EAX bit 7 HWP; leaves 0x15/0x16 (TSC/crystal,
//   base MHz) are Intel-defined and are used only on Intel (proc.fs).
// Both: CPUID 6 ECX bit 0 APERF/MPERF.
//
// MSRs are read only when CPUID says they exist: hypervisors (KVM, QEMU TCG)
// do not expose the AMD P-state MSRs and a read would #GP.

// 0x8000xxxx literals sign-extend in fsc: build extended leaves from this.
let cpuExtBase = 0x8000 <<< 16

let cpuVendorAmd = 1
let cpuVendorIntel = 2
let cpuVendorHygon = 3

let mutable cpuVendor = 0
let mutable cpuFamily = 0
let mutable cpuModel = 0
let mutable cpuStepping = 0
let mutable cpuMaxBasic = 0
let mutable cpuMaxExt = 0
let mutable cpuFeatSvm = 0
let mutable cpuFeatMwaitx = 0
let mutable cpuFeatHwPstate = 0
let mutable cpuFeatCpb = 0
let mutable cpuFeatCppc = 0
let mutable cpuFeatHwp = 0
let mutable cpuFeatAperf = 0
let mutable cpuP0Mhz = 0          // AMD P0 core frequency from MSR, 0 = unknown
let mutable cpuTscAtP0 = 0        // AMD HWCR.TscFreqSel

let cpuIsAmd () = cpuVendor = cpuVendorAmd || cpuVendor = cpuVendorHygon
let cpuIsIntel () = cpuVendor = cpuVendorIntel

let cpuDecodeVendor (ebx: int) =
    if ebx = 0x68747541 then cpuVendorAmd          // "Auth"enticAMD
    elif ebx = 0x756e6547 then cpuVendorIntel      // "Genu"ineIntel
    elif ebx = 0x6f677948 then cpuVendorHygon      // "Hygo"nGenuine
    else 0

let cpuDecodeSignature (eax: int) =
    let baseFam = (eax >>> 8) &&& 0xF
    let extFam = (eax >>> 20) &&& 0xFF
    let baseModel = (eax >>> 4) &&& 0xF
    let extModel = (eax >>> 16) &&& 0xF
    cpuFamily <- (if baseFam = 0xF then baseFam + extFam else baseFam)
    cpuModel <- (if baseFam = 0xF || baseFam = 6 then (extModel <<< 4) ||| baseModel else baseModel)
    cpuStepping <- eax &&& 0xF

let cpuProbeAmdLeaves () =
    if cpuMaxExt >= (cpuExtBase + 1) then
        cpuidQuery (cpuExtBase + 1)
        cpuFeatSvm <- (cpuidEcx () >>> 2) &&& 1
        cpuFeatMwaitx <- (cpuidEcx () >>> 29) &&& 1
    if cpuMaxExt >= (cpuExtBase + 7) then
        cpuidQuery (cpuExtBase + 7)
        cpuFeatHwPstate <- (cpuidEdx () >>> 7) &&& 1
        cpuFeatCpb <- (cpuidEdx () >>> 9) &&& 1
    if cpuMaxExt >= (cpuExtBase + 8) then
        cpuidQuery (cpuExtBase + 8)
        cpuFeatCppc <- (cpuidEbx () >>> 27) &&& 1

// AMD P0 frequency (family 17h/19h encoding), only with CPUID HwPstate.
let cpuReadAmdP0 () =
    if cpuFeatHwPstate = 1 && cpuFamily >= 0x17 && cpuFamily <= 0x19 then
        let p0 = cpuReadMsr ((0xC001 <<< 16) + 0x64)
        if (p0 >>> 63) &&& 1 = 1 then
            let fid = p0 &&& 0xFF
            let dfs = (p0 >>> 8) &&& 0x3F
            if dfs <> 0 then cpuP0Mhz <- (200 * fid) / dfs
        let hwcr = cpuReadMsr ((0xC001 <<< 16) + 0x15)
        cpuTscAtP0 <- (hwcr >>> 24) &&& 1

let cpuProbeLeaf6 () =
    if cpuMaxBasic >= 6 then
        cpuidQuery 6
        cpuFeatHwp <- (cpuidEax () >>> 7) &&& 1
        cpuFeatAperf <- cpuidEcx () &&& 1

let cpuInfoProbe () =
    cpuidQuery 0
    cpuMaxBasic <- cpuidEax ()
    cpuVendor <- cpuDecodeVendor (cpuidEbx ())
    cpuidQuery 1
    cpuDecodeSignature (cpuidEax ())
    cpuidQuery (cpuExtBase + 0)
    cpuMaxExt <- cpuidEax ()
    if cpuMaxExt < (cpuExtBase + 0) || cpuMaxExt > cpuExtBase + 0xFF then cpuMaxExt <- 0
    cpuProbeLeaf6 ()
    cpuProbeAmdLeaves ()
    if cpuIsAmd () then cpuReadAmdP0 ()

// Mobile APU names for the AMD platforms we model (track AP).
let cpuAmdCodename () =
    if cpuFamily = 0x17 && cpuModel = 0x11 then "Raven"
    elif cpuFamily = 0x17 && cpuModel = 0x18 then "Picasso"
    elif cpuFamily = 0x17 && cpuModel = 0x20 then "Dali"
    elif cpuFamily = 0x17 && cpuModel = 0x60 then "Renoir"
    elif cpuFamily = 0x17 && cpuModel = 0x68 then "Lucienne"
    elif cpuFamily = 0x19 && cpuModel = 0x50 then "Cezanne"
    elif cpuFamily = 0x17 then "Zen/Zen2"
    elif cpuFamily = 0x19 then "Zen3/Zen4"
    elif cpuFamily = 0x1A then "Zen5"
    else "other"

let cpuVendorName () =
    if cpuVendor = cpuVendorAmd then "AuthenticAMD"
    elif cpuVendor = cpuVendorIntel then "GenuineIntel"
    elif cpuVendor = cpuVendorHygon then "HygonGenuine"
    else "unknown"

let cpuPutReg4 (v: int) =
    let mutable i = 0
    while i < 4 do
        let c = (v >>> (8 * i)) &&& 0xFF
        if c >= 0x20 && c < 0x7F then putc c
        i <- i + 1

let cpuPutBrand () =
    if cpuMaxExt >= (cpuExtBase + 4) then
        let mutable leaf = (cpuExtBase + 2)
        while leaf <= (cpuExtBase + 4) do
            cpuidQuery leaf
            cpuPutReg4 (cpuidEax ())
            cpuPutReg4 (cpuidEbx ())
            cpuPutReg4 (cpuidEcx ())
            cpuPutReg4 (cpuidEdx ())
            leaf <- leaf + 1

let cpuInfoPrintFeatures () =
    putS "[CPU] features svm="
    putd cpuFeatSvm
    putS " mwaitx="
    putd cpuFeatMwaitx
    putS " hwpstate="
    putd cpuFeatHwPstate
    putS " cpb="
    putd cpuFeatCpb
    putS " cppc="
    putd cpuFeatCppc
    putS " hwp="
    putd cpuFeatHwp
    putS " aperf="
    putd cpuFeatAperf
    putS " p0-mhz="
    putd cpuP0Mhz
    putS " tsc-at-p0="
    putd cpuTscAtP0
    nl ()

let cpuInfoPrint () =
    putS "[CPU] vendor="
    putS (cpuVendorName ())
    putS " family="
    putx cpuFamily
    putS " model="
    putx cpuModel
    putS " stepping="
    putd cpuStepping
    if cpuIsAmd () then
        putS " amd="
        putS (cpuAmdCodename ())
    putS " brand=\""
    cpuPutBrand ()
    putS "\"\n"
    cpuInfoPrintFeatures ()
