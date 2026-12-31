module ArchHv

// ============================================================================
// x86_64 Compile-Time Twin of os/arch/arm64/el2_hv.fs.
// x86_64 virtualization uses Intel VMX / AMD SVM directly in os/vmx.fs;
// these zero-overhead stubs preserve the exact ArchHv contract across arches.
// ============================================================================

[<NoAlloc>]
let el2Available () : bool = false

[<NoAlloc>]
let el2Ping () : int64 = 0L

[<NoAlloc>]
let el2TlbiS2 (_vttbr: uint64) (_ipa: uint64) : unit = ()

let reportBootStatus () : unit = ()

let s2MapBlock2M (_root: KPtr) (_ipa: int64) (_hpa: PAddr) : int = 0
let s2MapPage4K (_root: KPtr) (_ipa: int64) (_hpa: PAddr) : int = 0
let s2MapMmio4K (_root: KPtr) (_ipa: int64) (_hpa: PAddr) : int = 0
let s2HostRange (_root: KPtr) (_ipa: int64) (_len: int64<bytes>) : KPtr = kptrNull
let s2FreeTree (_root: KPtr) : unit = ()

let runArm64Vm
    (_mode: int) (_ramMiB: int) (_ncpu: int)
    (_kernelSize: int) (_initrdSize: int) (_cmdlineSize: int)
    (_copyKernel: int -> KPtr -> int -> bool)
    (_copyInitrd: int -> KPtr -> int -> bool)
    (_copyCmdline: int -> KPtr -> int -> bool) : bool = false
