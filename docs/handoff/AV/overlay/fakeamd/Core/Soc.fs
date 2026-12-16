/// Small SOC15 blocks with register state only: HDP 4.1, ATHUB 9.1, the DCN
/// registers GMC reads before display exists, DF 2.1, MP0 clock gating.
namespace FakeAmd

open FakeAmd.RavenRegs

type Hdp4(ctx: Ctx) =
    inherit IpBlock(ctx, HDP)
    let r = ctx.Regs
    override _.Reset() =
        for a in [ Hdp.HDP_MISC_CNTL; Hdp.HDP_NONSURFACE_BASE; Hdp.HDP_NONSURFACE_BASE_HI; Hdp.HDP_MEM_POWER_LS ] do
            r.Plain(a, 0u)
        // write 1 = invalidate the HDP read cache; reads back 0 once done (immediately)
        r.Plain(Hdp.HDP_READ_CACHE_INVALIDATE, 0u)
        r.OnWrite(Hdp.HDP_READ_CACHE_INVALIDATE, fun a _ -> r.[a] <- 0u)

type Athub1(ctx: Ctx) =
    inherit IpBlock(ctx, ATHUB)
    let r = ctx.Regs
    override _.Reset() =
        r.Plain(Athub.ATHUB_MISC_CNTL, 0u)
        r.Plain(Athub.RPB_ARB_CNTL, 0u)
        r.Plain(Athub.RPB_ARB_CNTL2, 0u)
        // PASID <-> VMID mapping: each write latches the UPDATE_STATUS bit (VMID 0-15:
        // bits 0-15 for the GFX set, 16-31 for the MM set); W1C.
        r.Plain(Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS, 0u)
        r.OnWrite(Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS, fun a v -> r.[a] <- r.[a] &&& ~~~v)
        for v in 0 .. 15 do
            r.Plain(Athub.ATC_VMID0_PASID_MAPPING + v, 0u)
            r.OnWrite(Athub.ATC_VMID0_PASID_MAPPING + v, fun a x ->
                r.[a] <- x
                r.[Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS] <- r.[Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS] ||| (1u <<< v))
            r.Plain(Athub.ATC_VMID16_PASID_MAPPING + v, 0u)
            r.OnWrite(Athub.ATC_VMID16_PASID_MAPPING + v, fun a x ->
                r.[a] <- x
                r.[Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS] <- r.[Athub.ATC_VMID_PASID_MAPPING_UPDATE_STATUS] ||| (1u <<< (16 + v)))

/// Registers outside the modelled IPs that amdgpu touches on a headless Raven,
/// with the values firmware leaves there.  Display (DCN 1.0) proper is track AD's.
type SocMisc(ctx: Ctx) =
    inherit IpBlock(ctx, DF)
    let r = ctx.Regs
    override _.Reset() =
        // DCN registers GMC reads for the pre-OS (GOP) frame buffer size: VGA mode
        // off, no surface (headless) -> 0 bytes kept.
        r.Plain(0x00C0, 0u)          // VGA_RENDER_CONTROL
        r.Plain(0x00CA, 0u)          // VGA_HDP_CONTROL
        r.Plain(0x00CC, 0u)          // D1VGA_CONTROL
        r.Plain(0x3A1D, 0u)          // HUBP0_DCSURF_PRI_VIEWPORT_DIMENSION
        r.Plain(0x395D, 0u)          // DCHUBBUB_SDPIF_MMIO_CNTRL_0
        // DF 2.1: DRAM base 0 with 2 interleaved channels (dual-channel DDR4)
        r.Plain(0x7044, 0x00000011u) // DF_CS_AON0_DramBaseAddress0: AddrRngVal, IntLvNumChan=1
        r.Plain(0x70FC, 0u)
        r.Plain(0x7214, 0u)
        r.Plain(0x7410, 0u)
        // MP0 clock gating controls
        r.Plain(0x161B9, 0u)     // MP0_MISC_CGTT_CTRL0
        r.Plain(0x161BA, 0u)     // MP0_MISC_LIGHT_SLEEP_CTRL
        r.Plain(Mmhub.ATC_L2_MISC_CG, 0u)
        r.Plain(Mmhub.DAGB0_CNTL_MISC2, 0u)
