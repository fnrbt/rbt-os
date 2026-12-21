[<AutoOpen>]
module GpuAmd

// DCN1 (Raven/Picasso) and DCN3 (Navi 22). Linux dcn10_hubp.c,
// dcn30_hubp.c and dcn_{1_0,3_0_0}_{offset,sh_mask}.h. The DCE segment
// and its offsets are in dwords, unlike the BAR5 byte accessors.
let private dcnReg index = (0x34C0 + index) * 4<regoff>
let private dcnRead regs index = regRd32 regs (dcnReg index)
let private dcnAddress regs index =
    let low = dcnRead regs index
    let high = dcnRead regs (index + 1)
    (int64 high <<< 32) ||| u32ToI64 low

// Only adopt a live, uncompressed, unrotated XRGB8888 primary in the
// CPU-visible framebuffer. In particular, don't confuse an MC address with
// the UMA physical FB_OFFSET, or use a pending flip's requested address.
let amdReadPrimary regs navi pipe (visible: int64<bytes>) =
    let delta = pipe * (if navi then 0xDC else 0xC4)
    let read index = dcnRead regs (delta + index)
    // dcn10/dcn20_hubp_pg_control: HUBPs occupy even power domains.
    // Do not touch the plane's register bank while gated or transitioning.
    let domain = (if navi then 0x81 else 0x8B) + 4 * pipe
    let dim =
        if dcnRead regs domain &&& 0xD0000000 <> 0 then 0
        else read (if navi then 0x5EA else 0x55D)
    let width = dim &&& 0x3FFF
    let height = (dim >>> 16) &&& 0x3FFF
    if width = 0 || height = 0 then None
    else
        let ctl = read (if navi then 0x5F3 else 0x566)
        let otg = (ctl >>> 4) &&& 15
        let otgControl = 0x1B41 + otg * 0x80
        let pitch = ((read (if navi then 0x607 else 0x57B) &&& 0x3FFF) + 1) * 4
        let flip = if navi then 0x61B else 0x58E
        let pending = if navi then 0x00013301 else 0xC0013001
        let primary = delta + (if navi then 0x60A else 0x57D)
        let active = delta + (if navi then 0x625 else 0x597)
        let address = dcnAddress regs primary
        let first = int64 (dcnRead regs 0x493 &&& 0xFFFFFF) <<< 24
        let limit = (int64 (dcnRead regs 0x494 &&& 0xFFFFFF) + 1L) <<< 24
        let size = int64 pitch * int64 height
        if ctl &&& 0x1005 <> 0 || otg >= 6 || dcnRead regs otgControl &&& 0x10001 <> 0x10001
           || width * 4 > pitch || read (if navi then 0x5E5 else 0x559) &&& 0xF7F <> 8
           || read (if navi then 0x5E7 else 0x55B) &&& 31 <> 0
           || read (if navi then 0x5E9 else 0x55C) <> 0
           || read (if navi then 0x61A else 0x58D) &&& 3 <> 0
           || read (if navi then 0x66C else 0x5E0) &&& 0xF00000 <> 0xE00000
           || (navi && read 0x609 &&& 15 <> 0) || read flip &&& pending <> 0
           || address < first || address &&& 255L <> 0L || address > limit - size
           || address - first > int64 visible - size || dcnAddress regs active <> address then None
        else
            let frame = otgControl + 11
            let before = dcnRead regs frame
            let timeout = deadlineInMs 100L<ms>
            while dcnRead regs frame = before && not (deadlinePassed timeout) do delayUs 100
            if dcnRead regs frame = before || read flip &&& pending <> 0
               || dcnAddress regs primary <> address || dcnAddress regs active <> address then None
            else Some (struct ((address - first) * 1L<bytes>, width, height, pitch))

// BSP only, with opt-in diagnostic ownership of HUBP0. Latch the pair on
// the low write (high alone must not submit), then wait for vupdate and
// earliest-in-use, as in hubp1_is_flip_pending. Never unlock another owner.
let amdVegaShowAndRestore regs (original: DmaAddr) (frame: DmaAddr) =
    let submit address =
        regWr32 regs (dcnReg 0x57E) (dmaHi32 address)
        regWr32 regs (dcnReg 0x57D) (dmaLo32 address)
        let timeout = deadlineInMs 100L<ms>
        let mutable latched = false
        while not latched && not (deadlinePassed timeout) do
            latched <- dcnRead regs 0x58E &&& 0xC0000000 = 0 && dcnAddress regs 0x597 = dmaRaw address
            if not latched then delayUs 100
        latched
    if dmaRaw original &&& 255L <> 0L || dmaRaw frame &&& 255L <> 0L
       || dcnRead regs 0x58E &&& 0xC00130F3 <> 0 || dcnAddress regs 0x597 <> dmaRaw original
       || dcnAddress regs 0x57D <> dmaRaw original then struct (false, true)
    else
        let shown = submit frame
        // Even a timed-out request may still latch. Replace our own pending
        // address so a late vupdate cannot leave the diagnostic on screen.
        let restored = submit original
        struct (shown, restored)

// Size BARs only during boot and map just the posted image WC, not all VRAM
// (a resizable BAR can span many GiB). The GPU process rechecks the live
// plane and any GOP description before taking over. No ATOM code or link
// training is required; absent, stale or unsupported planes stay untouched.
let mutable private amdFb = kptrNull
let mutable private amdRegs = mmioOf 0L
let mutable private amdBar = paddrOf 0L
let mutable private amdVisible = 0L<bytes>
let mutable private amdPipe = 0
let mutable private amdPitch = 0
let mutable private amdHeight = 0

let amdAperInit bdf device =
    let navi = device = 0x73DF
    if kIsNull amdFb && (device = 0x15DD || device = 0x15D8 || navi) then
        let vram, mmio = pciBarOf bdf 0, pciBarOf bdf 5
        let baseP, regsP = barPhys vram, barPhys mmio
        if barIs64 vram && barPrefetch vram && int64 baseP > 0L && barIsMem mmio
           && not (barIs64 mmio || barPrefetch mmio) && int64 regsP <> 0L
           && barBytes mmio >= 0x15000L<bytes> && pageMapIdentityRangeP regsP 0x15000 = 1 then
            let aperture = barBytes vram
            let command = pciRd16 bdf 4<regoff>
            if command &&& 2 = 0 then pciWr16 bdf 4<regoff> (command ||| 2)
            let regs = mmioOf (int64 (kvaOfPaddr regsP))
            let strap = regRd32 regs (if navi then 0x34C4<regoff> else 0x34BC<regoff>)
            let visible = min aperture (int64 (regRd32 regs 0x378C<regoff>) * 1048576L<bytes>)
            // BIOS_SCRATCH_7.ASIC_INIT_COMPLETE: a cold Navi function may
            // have VRAM discovery but no posted display or initialized links.
            if strap &&& 0xFFFF = device && (navi || strap &&& 0x08000000 = 0) &&
               visible > 0L<bytes> && regRd32 regs 0x14C<regoff> &&& 0x200 <> 0 then
                let mutable pipe = 0
                while pipe < (if navi then 6 else 4) && kIsNull amdFb do
                    match amdReadPrimary regs navi pipe visible with
                    | None -> ()
                    | Some (struct (off, _, h, pitch)) ->
                        amdFb <- pageMapWcEarly (paddrOf (int64 baseP + int64 off)) (int64 h * int64 pitch * 1L<bytes>)
                        amdBar <- baseP
                        amdRegs <- regs
                        amdPipe <- pipe
                        amdVisible <- visible
                        amdPitch <- pitch
                        amdHeight <- h
                    pipe <- pipe + 1
            if command &&& 2 = 0 then pciWr16 bdf 4<regoff> command

let amdGpuBind () =
    let gop = gpuFbK ()
    let bdf = bdfOf gpuPciBus gpuPciDev gpuPciFunc
    if not (kIsNull amdFb) && gpuPciBar0P = amdBar && pciRd16 bdf 4<regoff> &&& 2 <> 0
       && kvaOfPaddr (barPhys (pciBarOf bdf 5)) = kptrOf (int64 amdRegs) then
        let navi = gpuPciDid = 0x73DF
        match amdReadPrimary amdRegs navi amdPipe amdVisible with
        | Some (struct (off, w, h, pitch)) when h = amdHeight && pitch = amdPitch &&
             amdFb = kvaOfPaddr (paddrOf (int64 amdBar + int64 off)) &&
             (kIsNull gop || (gop = amdFb && w = gpuFbWidth && h = gpuFbHeight && pitch = gpuFbStride)) ->
            gpuSetFb amdFb
            gpuFbWidth <- w
            gpuFbHeight <- h
            gpuFbStride <- pitch
            gpuFbBpp <- 32
            gpuReady <- 1
            putS (if navi then "[GPU-AMD] DCN3" else "[GPU-AMD] DCN1")
            putS " HUBP="; putd amdPipe; putS " mode="; putd w; putc 120; putd h
            putS " pitch="; putd pitch; putS " BAR0+"; putxL (int64 off); nl ()
        | _ -> ()
    if gpuReady = 0 then
        if kIsNull gop then putS "[GPU-AMD] No live linear primary or firmware framebuffer\n"
        else
            putS "[GPU-AMD] Using GOP framebuffer\n"
            gpuReady <- 1
