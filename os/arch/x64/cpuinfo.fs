module CpuInfo

// BSP inventory only. The PIT remains the source of TSC calibration.
type private Vendor = Amd | Hygon | Intel | Unknown

let private decodeVendor (regs: CpuIdRegs) =
    // CPUID.0 spells the vendor in EBX, EDX, ECX order.
    if regs.Ebx = 0x68747541u && regs.Edx = 0x69746E65u && regs.Ecx = 0x444D4163u then Amd
    elif regs.Ebx = 0x6F677948u && regs.Edx = 0x6E65476Eu && regs.Ecx = 0x656E6975u then Hygon
    elif regs.Ebx = 0x756E6547u && regs.Edx = 0x49656E69u && regs.Ecx = 0x6C65746Eu then Intel
    else Unknown

let private vendorName vendor =
    match vendor with
    | Amd -> "AuthenticAMD"
    | Hygon -> "HygonGenuine"
    | Intel -> "GenuineIntel"
    | Unknown -> "unknown"

let private amdCodename family model =
    match family, model with
    | 0x17, 0x11 -> "Raven"
    | 0x17, 0x18 -> "Picasso"
    | 0x17, 0x20 -> "Dali"
    | 0x17, 0x60 -> "Renoir"
    | 0x17, 0x68 -> "Lucienne"
    | 0x19, 0x50 -> "Cezanne"
    | 0x17, _ -> "Zen/Zen2"
    | 0x19, _ -> "Zen3/Zen4"
    | 0x1A, _ -> "Zen5"
    | _ -> "other"

let private putBrandWord (word: uint32) =
    let mutable shift = 0
    let mutable ended = false
    while shift < 32 && not ended do
        let c = int ((word >>> shift) &&& 0xFFu)
        if c = 0 then ended <- true
        elif c >= 0x20 && c < 0x7F then
            if c = 34 || c = 92 then putc 92
            putc c
        shift <- shift + 8
    not ended

let private putBrand probe =
    let mutable leaf = 0x80000002u
    let mutable more = true
    while leaf <= 0x80000004u && more do
        let regs = cpuIdQuery probe leaf 0u
        more <- putBrandWord regs.Eax && putBrandWord regs.Ebx && putBrandWord regs.Ecx && putBrandWord regs.Edx
        leaf <- leaf + 1u

let private hasBit word bit = word &&& (1u <<< bit) <> 0u

let private putFlag label enabled =
    putS label
    putd (if enabled then 1 else 0)

let mutable private bootSignature = 0
let mutable private bootVendor = 0u
let bootCpuIdentity () =
    let vendor =
        if bootVendor = 0x68747541u then Amd
        elif bootVendor = 0x6F677948u then Hygon
        elif bootVendor = 0x756E6547u then Intel
        else Unknown
    struct (vendorName vendor, bootSignature)

let printBootInventory () =
    let probe = cpuIdOpen ()
    let basic = cpuIdQuery probe 0u 0u
    let vendor = decodeVendor basic
    let amd = vendor = Amd || vendor = Hygon
    let signature = cpuIdQuery probe 1u 0u
    bootSignature <- int signature.Eax
    if vendor <> Unknown then bootVendor <- basic.Ebx
    let baseFamily = int ((signature.Eax >>> 8) &&& 0xFu)
    let baseModel = int ((signature.Eax >>> 4) &&& 0xFu)
    let family = if baseFamily = 0xF then baseFamily + int ((signature.Eax >>> 20) &&& 0xFFu) else baseFamily
    let model =
        if baseFamily = 6 || baseFamily = 0xF then baseModel ||| int ((signature.Eax >>> 12) &&& 0xF0u)
        else baseModel
    let ext = (cpuIdQuery probe 0x80000000u 0u).Eax
    let maxExt = if ext &&& 0xFFFF0000u = 0x80000000u then ext else 0u

    putS "[CPU] vendor="
    putS (vendorName vendor)
    putS " family="
    putx family
    putS " model="
    putx model
    putS " stepping="
    putd (int (signature.Eax &&& 0xFu))
    if amd then
        putS " amd="
        putS (amdCodename family model)
    putS " brand=\""
    if maxExt >= 0x80000004u then putBrand probe
    putS "\"\n"

    let amdFeatures = if amd && maxExt >= 0x80000001u then (cpuIdQuery probe 0x80000001u 0u).Ecx else 0u
    let amdPower = if amd && maxExt >= 0x80000007u then (cpuIdQuery probe 0x80000007u 0u).Edx else 0u
    let cppc = amd && maxExt >= 0x80000008u && hasBit (cpuIdQuery probe 0x80000008u 0u).Ebx 27
    let leaf6 =
        if basic.Eax >= 6u then cpuIdQuery probe 6u 0u
        else { Eax = 0u; Ebx = 0u; Ecx = 0u; Edx = 0u }
    cpuIdClose probe

    // Hypervisors may pass through HwPstate without implementing the related MSRs.
    let hwPstate = hasBit amdPower 7
    let amdP0 = vendor = Amd && (family = 0x17 || family = 0x19) && hwPstate && not (hasBit signature.Ecx 31)
    let p0 = if amdP0 then cpuAmdP0Frequency () else 0<mhz>
    let tscAtP0 = amdP0 && cpuAmdTscAtP0 ()
    putFlag "[CPU] features svm=" (hasBit amdFeatures 2)
    putFlag " mwaitx=" (hasBit amdFeatures 29)
    putFlag " hwpstate=" hwPstate
    putFlag " cpb=" (hasBit amdPower 9)
    putFlag " cppc=" cppc
    putFlag " hwp=" (vendor = Intel && hasBit leaf6.Eax 7)
    putFlag " aperf=" (hasBit leaf6.Ecx 0)
    putS " p0-mhz="
    putd (int p0)
    putFlag " tsc-at-p0=" tscAtP0
    nl ()
