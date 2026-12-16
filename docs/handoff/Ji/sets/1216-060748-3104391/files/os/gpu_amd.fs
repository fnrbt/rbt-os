[<AutoOpen>]
module GpuAmd

// ============================================================================
// AMD RDNA GPU backend (stub)
// ============================================================================

// int32 port: BAR0 is an MmioBase; fakeGpuTryBind/putx32 still take raw ints.
let mutable amdBar0 : MmioBase = mmioOf 0L

// Bind AMD GPU backend
let amdGpuBind () =
    amdBar0 <- mmioOf (int64 gpuPciBar0)
    pciEnableMemoryBusMaster gpuPciBus gpuPciDev gpuPciFunc
    putS "[GPU-AMD] Bound bar0="
    putx32 (int amdBar0)
    nl ()
    let fake = fakeGpuTryBind "AMD" (int amdBar0)
    if fake = 0 && gpuFbAddr <> 0 then
        putS "[GPU-AMD] Using GOP framebuffer\n"
        gpuReady <- 1

