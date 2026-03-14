[<AutoOpen>]
module GpuIntel

// ============================================================================
// Intel Gen 9/12 GPU backend (stub)
// ============================================================================

// Intel iGPU MMIO base (BAR0 / GTTMMADR)
let mutable intelBar0 = 0

// Bind Intel GPU backend — stub for now
let intelGpuBind () =
    intelBar0 <- gpuPciBar0
    pciEnableBusMaster gpuPciBus gpuPciDev gpuPciFunc
    putS "[GPU-INTEL] Stub bound bar0="
    putx32 intelBar0
    nl ()
    if gpuFbAddr <> 0 then
        gpuReady <- 1

gpuBindIntel <- fun () -> intelGpuBind ()
