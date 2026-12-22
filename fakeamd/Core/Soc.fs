/// SOC15 peripheral blocks: HDP 4.1, ATHUB 9.1, DCN1, DF 2.1, MP0 clock gating.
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

/// One posted linear HUBP0/OTG0. Linux dcn10_hubp.c: address high is staged;
/// low submits the pair. Synchronous updates latch on the next display tick.
/// No link training, scaling or timing programming. Capture the *fetched*
/// viewport, not the entire BO (pitch padding is not scanned).
type Dcn1(ctx: Ctx) =
    inherit IpBlock(ctx, DCE)
    let r = ctx.Regs
    let reg off = ctx.Reg(DCE, 2, off)
    let low, high, flip = reg 0x57D, reg 0x57E, reg 0x58E
    let period = 16_666_667L
    let frame () = ctx.Clock.NowNs() / period
    let mutable requested = 0UL
    let mutable locked = false
    let row = if ctx.Opts.Scanout then Array.zeroCreate<byte> (1024 * 4) else [||]
    let latch () =
        let offset = requested - Gmc9.FbMcBase
        let pitch = 4 * (1 + int (r.[reg 0x57B] &&& 0x3FFFu))
        if requested < Gmc9.FbMcBase || requested &&& 0xFFUL <> 0UL || offset > ctx.VramSize ||
           pitch < row.Length || uint64 pitch * 768UL > ctx.VramSize - offset then
            r.[flip] <- r.[flip] &&& 0x3FFFFFFFu
            ctx.Lint("dcn_surface", "", $"HUBP0: invalid linear scanout 0x{requested:x} pitch={pitch}")
        else
            for a in [0x593; 0x597] do
                r.[reg a] <- uint32 requested
                r.[reg (a + 1)] <- uint32 (requested >>> 32)
            r.[flip] <- r.[flip] &&& 0x3FFFFFFFu
            let mutable hash = 2166136261u
            let mutable y = 0
            while y < 768 && ctx.Host.DmaRead(ctx.VramBase + offset + uint64 y * uint64 pitch, row, 0, row.Length) do
                for x in 0 .. 4 .. row.Length - 4 do
                    hash <- (hash ^^^ System.BitConverter.ToUInt32(row, x)) * 16777619u
                y <- y + 1
            if y = 768 then ctx.Log($"DCN1 HUBP0 latched offset=0x{offset:x} visible-fnv32=0x{hash:x8}")
            else ctx.Lint("dcn_fetch", "", $"HUBP0: DMA failed at row {y}")
    let update = DeviceTimer(ctx.Clock, latch)
    let submit () =
        locked <- false
        requested <- (uint64 (r.[high] &&& 0xFFFFu) <<< 32) ||| uint64 r.[low]
        if r.[flip] &&& 2u <> 0u then
            update.Cancel()
            latch ()
        else
            r.[flip] <- r.[flip] ||| 0x80000000u
            update.ArmAt((frame () + 1L) * period)
    override _.Reset() =
        update.Cancel()
        locked <- false
        for p in 0 .. 3 do
            // PGFSM_PWR_STATUS = 2 when gated, 0 when powered.
            r.Plain(reg (0x8B + 4 * p), if p = 0 && ctx.Opts.Scanout then 0u else 0x90000000u)
            r.Plain(reg (0x55D + p * 0xC4), 0u)
        if ctx.Opts.Scanout then
            requested <- Gmc9.FbMcBase + 0x100000UL
            let base16 = uint32 (Gmc9.FbMcBase >>> 24)
            let sizeMb24 = uint32 (max 1UL (ctx.VramSize >>> 24))
            r.Plain(reg 0x493, base16)
            r.Plain(reg 0x494, base16 + sizeMb24 - 1u)
            r.Plain(reg 0x495, uint32 (ctx.VramBase >>> 24))
            r.Plain(reg 0x559, 8u)
            r.Plain(reg 0x55B, 0u)
            r.Plain(reg 0x55C, 0u)
            r.Plain(reg 0x55D, (768u <<< 16) ||| 1024u)
            r.Plain(reg 0x566, 0u)
            r.Plain(reg 0x57B, 1087u)
            r.Plain(reg 0x58D, 0u)
            r.Plain(reg 0x5E0, 0xE40000u)
            r.Plain(reg 0x1B41, 0x10001u)
            r.OnRead(reg 0x1B4C, fun _ -> uint32 (frame ()) &&& 0xFFFFFFu)
            for a in [0x57D; 0x593; 0x597] do
                r.Plain(reg a, uint32 requested)
                r.Plain(reg (a + 1), uint32 (requested >>> 32))
            r.OnWrite(low, fun a v ->
                r.[a] <- v
                if r.[flip] &&& 1u <> 0u then locked <- true else submit ())
            r.OnWrite(flip, fun a v ->
                r.[a] <- (r.[a] &&& 0xC0000000u) ||| (v &&& 0x3FFFFFFFu)
                if locked && v &&& 1u = 0u then submit ())

/// Registers outside the modelled IPs that amdgpu touches on a headless Raven.
type SocMisc(ctx: Ctx) =
    inherit IpBlock(ctx, DF)
    let r = ctx.Regs
    override _.Reset() =
        // GMC reads these before the display manager starts. VGA is off.
        r.Plain(0x00C0, 0u)          // VGA_RENDER_CONTROL
        r.Plain(0x00CA, 0u)          // VGA_HDP_CONTROL
        r.Plain(0x00CC, 0u)          // D1VGA_CONTROL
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
