[<AutoOpen>]
module GpuAmd

// ============================================================================
// AMD RDNA GPU backend (stub)
// ============================================================================

let mutable amdBar0 = 0

// Bind AMD GPU backend
let amdGpuBind () =
    amdBar0 <- gpuPciBar0
    pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
    putS "[GPU-AMD] Bound bar0="
    putx32 amdBar0
    nl ()
    let fake = fakeGpuTryBind "AMD" amdBar0
    if fake = 0 && gpuFbAddr <> 0 then
        putS "[GPU-AMD] Using GOP framebuffer\n"
        gpuReady <- 1

gpuBindAmd <- fun () -> amdGpuBind ()
