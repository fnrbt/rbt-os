[<AutoOpen>]
module GpuAmd

// ============================================================================
// AMD RDNA GPU backend (stub)
// ============================================================================

let mutable amdBar0 = 0

// Bind AMD GPU backend — stub for now
let amdGpuBind () =
    amdBar0 <- gpuPciBar0
    pciEnableBusMaster gpuPciBus gpuPciDev gpuPciFunc
    putS "[GPU-AMD] Stub bound bar0="
    putx32 amdBar0
    nl ()
    if gpuFbAddr <> 0 then
        gpuReady <- 1

gpuBindAmd <- fun () -> amdGpuBind ()
