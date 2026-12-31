[<AutoOpen>]
module GtCompute

// ============================================================================
// Compute dispatch from GKP v1 kernel packages (G4, ../gpu docs/gkp.md),
// client side (track J3).
// ============================================================================
// A client loads a package (dwords), puts the ISA in an instruction BO,
// builds binding table + RENDER_SURFACE_STATEs, CURBE and the interface
// descriptor in a state BO and the dispatch batch in a batch BO, all mapped
// into its own PPGTT, and submits the batch on rcs0 (GT_EXEC).  The buffers
// it binds are BOs; the job holds them until its fence signals.
//
// Batch (gkp.md "Dispatch recipe", Mesa gen12 genxml layouts):
//   PIPELINE_SELECT(GPGPU), PIPE_CONTROL(CS stall, IC/state invalidate),
//   STATE_BASE_ADDRESS, MEDIA_VFE_STATE, MEDIA_CURBE_LOAD,
//   MEDIA_INTERFACE_DESCRIPTOR_LOAD, GPGPU_WALKER, MEDIA_STATE_FLUSH,
//   PIPE_CONTROL(CS stall, DC flush), MI_BATCH_BUFFER_END.

// The package is built into the image. Never copy an IDD or execute a
// CURBE fixup from bytes supplied by a rendering client.
type GtKernel =
    { Cid: int; Isa: int; State: int; Batch: int; Pkg: int64[]; mutable Fence: int }

// Resolve the handle in this live PPGTT, not against physical/DMA addresses.
// A mapping owns a pin and a reference until the VM is idle (GT_BO_UNMAP,
// GT_CLOSE); this also holds every texture while a many-surface draw runs.
// The client and mapping tables are private to the GT owner, so ask it.
let private gtcMapped (rr: int) (cid: int) (bo: int) =
    let hi = Array.zeroCreate<int> 1
    let lo = gtcCall2 rr GT_BO_LOOKUP [|cid;bo|] 2 hi
    // VAs are page aligned; a failed call returns -1 in the low word.
    if (lo &&& 4095) <> 0 then gpuVaOf 0L
    else gpuVaOf ((int64 lo &&& 4294967295L) ||| ((int64 hi.[0] &&& 4294967295L) <<< 32))

let gtcLoadKernel (rr: int) (cid: int) (p: int64[]) : GtKernel option =
    let did = if gtPciDid <> 0 then gtPciDid else gpuPciDid
    if not (gtSupportsSurfaceCommands did) || gkpCheck (gtIsGen9Device did) p = 0 then None
    else
    let isa = gttBoNew rr cid (((gkpDw p gkpHIsaBytes) + 4095) &&& ~~~4095)
    let st = gttBoNew rr cid 65536
    let bat = gttBoNew rr cid 4096
    let mapped bo = bo > 0 && int64 (gttMap rr cid bo) > 0L
    if not (mapped isa && mapped st && mapped bat) then
        let release bo =
            if bo > 0 then
                if int64 (gtcMapped rr cid bo) > 0L then
                    gtcCall rr GT_BO_UNMAP [|cid;bo|] 2 |> ignore
                boRelease bo
        release isa
        release st
        release bat
        None
    else
        gkpCopy p (gkpDw p gkpHIsaOff) (gkpDw p gkpHIsaBytes) (boCpuMap isa)
        boCpuUnmap isa
        boCpuFlush isa
        Some { Cid = cid; Isa = isa; State = st; Batch = bat; Pkg = p; Fence = 0 }

// Slices are in package binding order, including sparse BTIs. Only handles
// and byte ranges enter here; ISA, state and command BOs cannot be surfaces.
let gtcDispatch (rr: int) (k: GtKernel) (bos: int[]) (offsets: int[]) (lengths: int[]) groupsX groupsY groupsZ =
    let p = k.Pkg
    let nb = gkpDw p gkpHBindCount
    let isaVa = gtcMapped rr k.Cid k.Isa
    let stateVa = gtcMapped rr k.Cid k.State
    let batchVa = gtcMapped rr k.Cid k.Batch
    let validGroup n = n > 0 && n <= 16777216
    if bos.Length <> nb || offsets.Length <> nb || lengths.Length <> nb then -1
    elif not (validGroup groupsX && validGroup groupsY && validGroup groupsZ) then -1
    elif int64 isaVa = 0L || int64 stateVa = 0L || int64 batchVa = 0L then -1
    elif k.Fence > 0 && gttWait rr k.Fence <> 1 then -1
    else
    let s = boCpuMap k.State
    let mutable ok = true
    let mutable i = 0
    while i < nb && ok do
        let bo = bos.[i]
        let va = gtcMapped rr k.Cid bo
        let off = offsets.[i]
        let len = lengths.[i]
        if int64 va = 0L || bo = k.Batch || bo = k.State || bo = k.Isa ||
           off < 0 || len < 4 || len > 1073741824 || ((off ||| len) &&& 3) <> 0 ||
           off > boSize bo || len > boSize bo - off then ok <- false
        else
            let bti = gkpDw p (32 + 8 * i)
            let ss = gtcSsOff + bti * 64
            gtcSurfBuffer (kAdd s (ss * 1<bytes>)) (gpuVaAdd va (off * 1<bytes>)) len
            kWr32 s ((gtcBtOff + bti * 4) * 1<bytes>) ss
            boCpuFlush bo
        i <- i + 1
    if not ok then
        boCpuUnmap k.State
        -1
    else
        let curbe = gtcComputeState s p
        boCpuUnmap k.State
        boCpuFlush k.State
        gtcBuildBatch (boCpuMap k.Batch) p stateVa isaVa groupsX groupsY groupsZ curbe |> ignore
        boCpuUnmap k.Batch
        boCpuFlush k.Batch
        let fence = gttExec rr k.Cid GT_RCS k.Batch batchVa k.Isa k.State
        k.Fence <- fence
        fence
