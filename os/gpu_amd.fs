[<AutoOpen>]
module GpuAmd

// ============================================================================
// AMD display fallback. The generic PCI probe handles synthetic FSGP devices
// before selecting this backend. Native AMD modesetting is not implemented.
// ============================================================================

let amdGpuBind () =
    if kIsNull (gpuFbK ()) then
        putS "[GPU-AMD] No firmware framebuffer; AMD modesetting unavailable\n"
    else
        putS "[GPU-AMD] Using GOP framebuffer\n"
        gpuReady <- 1

