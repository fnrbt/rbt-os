module CpuInfo

// ARM64 BSP CPU identity from MIDR_EL1.

let private vendorName (impl: int) =
    match impl with
    | 0x61 -> "AppleSilicon"
    | 0x41 -> "ARM"
    | 0x51 -> "Qualcomm"
    | 0x4E -> "NVIDIA"
    | _ -> "AArch64"

let mutable private bootMidr = 0

let bootCpuIdentity () =
    let midr = if bootMidr <> 0 then bootMidr else int (archHalCall0 13)
    let impl = (midr >>> 24) &&& 0xFF
    struct (vendorName impl, midr &&& 0xFFFFFF)

let printBootInventory () =
    let midr = int (archHalCall0 13)
    bootMidr <- midr
    let impl = (midr >>> 24) &&& 0xFF
    let part = (midr >>> 4) &&& 0xFFF
    let var = (midr >>> 20) &&& 0xF
    let rev = midr &&& 0xF
    putS "[CPU] arch=arm64 vendor="
    putS (vendorName impl)
    putS " impl="
    putx8 impl
    putS " part="
    putx16 part
    putS " rev=r"
    putd var
    putS "p"
    putd rev
    putS " cntfrq="
    putd (int (ArchHw.counterFreqHz () / 1000000L))
    putS "MHz\n"
