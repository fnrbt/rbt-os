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
            gpuBackend <- 0
            gpuReady <- 1

// Pure read-only Navi 22 (1002:73df) aperture and VRAM discovery probe.
// Does not call barBytes/pciWr*/regWr*, adds no module mutables, and leaves
// all Vega/DCN paths untouched. Offsets match Linux v7.0 sienna_cichlid_ip_offset.h,
// nbio_2_3_offset.h, gc_10_3_0_offset.h and mp_11_0_offset.h:
//   NBIO seg 2 + 0x11   -> 0x34C4  (ASIC strap)
//   NBIO seg 2 + 0xC3   -> 0x378C  (RCC_CONFIG_MEMSIZE, MiB)
//   GC   seg 0 + 0x16FC -> 0xA570  (GCMC_VM_FB_LOCATION_BASE, 16 MiB units)
//   GC   seg 0 + 0x16FD -> 0xA574  (GCMC_VM_FB_LOCATION_TOP, 16 MiB units)
//   MP0  seg 0 + 0x61   -> 0x58184 (MP0_C2PMSG_33, discovery ready bit 31)
//   MP0  seg 0 + 0x91   -> 0x58244 (MP0_C2PMSG_81, sOS sign-of-life)
let private amdNavi22BarsOk
    bar0Is64 bar0Pref (bar0Base: PAddr) (bar0Bytes: int64<bytes>)
    bar2Is64 bar2Pref (bar2Base: PAddr) (bar2Bytes: int64<bytes>)
    bar5IsMem bar5Is64 bar5Pref (bar5Base: PAddr) (bar5Bytes: int64<bytes>) =
    let bar0Ok = bar0Is64 && bar0Pref && int64 bar0Base > 0L && bar0Bytes >= 0x10000000L<bytes> && bar0Bytes <= 0x1000000000L<bytes>
    let bar2Ok = bar2Is64 && bar2Pref && int64 bar2Base > 0L && bar2Bytes >= 0x200000L<bytes> && bar2Bytes <= 0x10000000L<bytes>
    let bar5Ok = bar5IsMem && not (bar5Is64 || bar5Pref) && int64 bar5Base > 0L && bar5Bytes >= 0x80000L<bytes> && bar5Bytes <= 0x1000000L<bytes>
    bar0Ok && bar2Ok && bar5Ok

let amdValidateNavi22Discovery
    vendor device
    bar0Is64 bar0Pref (bar0Base: PAddr) (bar0Bytes: int64<bytes>)
    bar2Is64 bar2Pref (bar2Base: PAddr) (bar2Bytes: int64<bytes>)
    bar5IsMem bar5Is64 bar5Pref (bar5Base: PAddr) (bar5Bytes: int64<bytes>)
    vramMiB fbBaseUnit fbTopUnit c2pmsg33 =
    if vendor <> 0x1002 || device <> 0x73DF then false
    elif not (amdNavi22BarsOk bar0Is64 bar0Pref bar0Base bar0Bytes bar2Is64 bar2Pref bar2Base bar2Bytes bar5IsMem bar5Is64 bar5Pref bar5Base bar5Bytes) then false
    else
        let vramM = u32ToI64 vramMiB
        let fbBase = u32ToI64 fbBaseUnit
        let fbTop = u32ToI64 fbTopUnit
        if vramM <= 0L || vramM > 65536L || fbTop < fbBase then false
        else
            let vramBytes = vramM * 1048576L
            let fbSpan = (fbTop - fbBase + 1L) * 16777216L
            let discReady = (c2pmsg33 &&& 0x80000000) <> 0
            vramBytes >= 65536L && fbSpan > 0L && fbSpan <= vramBytes && discReady

// Read-only probe requiring already-enabled PCI memory decode and caller-supplied
// BAR sizes. Returns struct (valid, vramBytes, tmrOffsetBytes, sosAlive).
let amdProbeNavi22 bdf regs (bar0Bytes: int64<bytes>) (bar2Bytes: int64<bytes>) (bar5Bytes: int64<bytes>) =
    let vendor = pciRd16 bdf 0<regoff>
    let device = pciRd16 bdf 2<regoff>
    let cmd = pciRd16 bdf 4<regoff>
    if vendor <> 0x1002 || device <> 0x73DF || cmd = 0xFFFF || (cmd &&& 2) = 0 || int64 regs = 0L then
        struct (false, 0L<bytes>, 0L<bytes>, false)
    else
        let b0, b2, b5 = pciBarOf bdf 0, pciBarOf bdf 2, pciBarOf bdf 5
        let b0Is64, b0Pref, b0Base = barIs64 b0, barPrefetch b0, barPhys b0
        let b2Is64, b2Pref, b2Base = barIs64 b2, barPrefetch b2, barPhys b2
        let b5IsMem, b5Is64, b5Pref, b5Base = barIsMem b5, barIs64 b5, barPrefetch b5, barPhys b5
        if not (amdNavi22BarsOk b0Is64 b0Pref b0Base bar0Bytes b2Is64 b2Pref b2Base bar2Bytes b5IsMem b5Is64 b5Pref b5Base bar5Bytes) then
            struct (false, 0L<bytes>, 0L<bytes>, false)
        else
            let strap = regRd32 regs 0x34C4<regoff>
            let vramMiB = regRd32 regs 0x378C<regoff>
            let fbBaseUnit = regRd32 regs 0xA570<regoff>
            let fbTopUnit = regRd32 regs 0xA574<regoff>
            let c2p33 = regRd32 regs 0x58184<regoff>
            let c2p81 = regRd32 regs 0x58244<regoff>
            let valid =
                (strap &&& 0xFFFF) = device &&
                amdValidateNavi22Discovery
                    vendor device
                    b0Is64 b0Pref b0Base bar0Bytes
                    b2Is64 b2Pref b2Base bar2Bytes
                    b5IsMem b5Is64 b5Pref b5Base bar5Bytes
                    vramMiB fbBaseUnit fbTopUnit c2p33
            if not valid then struct (false, 0L<bytes>, 0L<bytes>, false)
            else
                let vramBytes = u32ToI64 vramMiB * 1048576L<bytes>
                struct (true, vramBytes, vramBytes - 65536L<bytes>, c2p81 <> 0)

// Pure read-only amdgpu_discovery binary checksum and IP table validator for
// Navi 22 VRAM TMR (Linux discovery.h v4 / amdgpu_discovery.c). No writes and
// zero module-level mutables.
let private amdDiscoveryChecksum (baseP: KPtr) off len =
    let mutable sum = 0
    let mutable i = 0
    while i < len do
        sum <- sum + (kRd8 baseP ((off + i) * 1<bytes>) &&& 0xFF)
        i <- i + 1
    sum &&& 0xFFFF

let private amdDiscoveryOptTable (baseP: KPtr) size entry signature minSize fixedSize =
    let off = kRd16 baseP (entry * 1<bytes>) &&& 0xFFFF
    if off = 0 then struct (true, 0, 0)
    elif off < 60 || off > size || minSize > size - off || kRd32 baseP (off * 1<bytes>) <> signature then
        struct (false, 0, 0)
    else
        let len = if fixedSize > 0 then fixedSize else kRd32 baseP ((off + 8) * 1<bytes>)
        let expected = kRd16 baseP ((entry + 2) * 1<bytes>) &&& 0xFFFF
        if len < minSize || len > size - off || expected <> amdDiscoveryChecksum baseP off len then
            struct (false, 0, 0)
        else
            struct (true, off, off + len)

let private amdDiscoveryRangesOverlap aStart aStop bStart bStop =
    aStart < bStop && bStart < aStop

/// Validates a Navi 22 amdgpu_discovery binary in VRAM at baseP (bounded by
/// min(maxLen, 10240)). Returns struct (valid, ipCount).
let amdValidateNavi22DiscoveryTable (baseP: KPtr) (maxLen: int) =
    let cap = if maxLen > 10240 then 10240 else maxLen
    if kIsNull baseP || cap < 60 || kRd32 baseP 0<bytes> <> 0x28211407 then
        struct (false, 0)
    else
        let size = kRd16 baseP 10<bytes> &&& 0xFFFF
        let binSum = kRd16 baseP 8<bytes> &&& 0xFFFF
        if size < 60 || size > cap || binSum <> amdDiscoveryChecksum baseP 10 (size - 10) then
            struct (false, 0)
        else
            let table = kRd16 baseP 12<bytes> &&& 0xFFFF
            if table < 60 || table + 80 > size || kRd32 baseP (table * 1<bytes>) <> 0x53445049 then
                struct (false, 0)
            else
                let version = kRd16 baseP ((table + 4) * 1<bytes>) &&& 0xFFFF
                let length = kRd16 baseP ((table + 6) * 1<bytes>) &&& 0xFFFF
                let numDies = kRd16 baseP ((table + 12) * 1<bytes>) &&& 0xFFFF
                let ipSum = kRd16 baseP 14<bytes> &&& 0xFFFF
                let limit = table + length
                if version < 1 || version > 4 || length < 84 || length > size - table ||
                   numDies <> 1 || ipSum <> amdDiscoveryChecksum baseP table length then
                    struct (false, 0)
                else
                    let struct (gcOk, gcStart, gcStop) = amdDiscoveryOptTable baseP size 20 0x4347 12 0
                    let struct (hvOk, hvStart, hvStop) = amdDiscoveryOptTable baseP size 28 0x56524148 136 136
                    let struct (vcnOk, vcnStart, vcnStop) = amdDiscoveryOptTable baseP size 36 0x004E4356 12 0
                    let noOverlap =
                        not (amdDiscoveryRangesOverlap table limit gcStart gcStop ||
                             amdDiscoveryRangesOverlap table limit hvStart hvStop ||
                             amdDiscoveryRangesOverlap table limit vcnStart vcnStop ||
                             amdDiscoveryRangesOverlap gcStart gcStop hvStart hvStop ||
                             amdDiscoveryRangesOverlap gcStart gcStop vcnStart vcnStop ||
                             amdDiscoveryRangesOverlap hvStart hvStop vcnStart vcnStop)
                    if not (gcOk && hvOk && vcnOk && noOverlap) then struct (false, 0)
                    else
                        let die = kRd16 baseP ((table + 16) * 1<bytes>) &&& 0xFFFF
                        if die < table + 80 || die + 4 > limit || (kRd16 baseP (die * 1<bytes>) &&& 0xFFFF) <> 0 then
                            struct (false, 0)
                        else
                            let stride = if version = 4 && (kRd8 baseP ((table + 78) * 1<bytes>) &&& 1) <> 0 then 8 else 4
                            let ipCount = kRd16 baseP ((die + 2) * 1<bytes>) &&& 0xFFFF
                            let mutable pos = die + 4
                            let mutable idx = 0
                            let mutable ok = true
                            let mutable seenGc = false
                            let mutable seenMp0 = false
                            while ok && idx < ipCount do
                                if pos + 8 > limit then ok <- false
                                else
                                    let numBase = kRd8 baseP ((pos + 3) * 1<bytes>) &&& 0xFF
                                    let next = pos + 8 + stride * numBase
                                    if next > limit then ok <- false
                                    else
                                        let inst = kRd8 baseP ((pos + 2) * 1<bytes>) &&& 0xFF
                                        if inst = 0 then
                                            let hwId = kRd16 baseP (pos * 1<bytes>) &&& 0xFFFF
                                            let maj = kRd8 baseP ((pos + 4) * 1<bytes>) &&& 0xFF
                                            let minv = kRd8 baseP ((pos + 5) * 1<bytes>) &&& 0xFF
                                            let rev = kRd8 baseP ((pos + 6) * 1<bytes>) &&& 0xFF
                                            if hwId = 11 then
                                                if seenGc || numBase = 0 || maj <> 10 || minv <> 3 || rev <> 2 then ok <- false
                                                else seenGc <- true
                                            elif hwId = 255 then
                                                if seenMp0 || numBase = 0 || maj <> 11 || minv <> 0 || rev <> 11 then ok <- false
                                                else
                                                    let first = kRd32 baseP ((pos + 8) * 1<bytes>)
                                                    let base0 = if stride = 8 then first &&& 0x3FFFFFFF else first
                                                    if base0 <> 0x16000 then ok <- false
                                                    else seenMp0 <- true
                                        pos <- next
                                idx <- idx + 1
                            if ok && seenGc && seenMp0 then struct (true, ipCount)
                            else struct (false, 0)

/// Read-only Navi 22 probe including VRAM amdgpu_discovery checksum/IP table
/// validation at caller-supplied mapped TMR address tmrKva.
/// Returns struct (valid, vramBytes, tmrOffsetBytes, sosAlive, ipCount).
let amdProbeNavi22Table bdf regs (tmrKva: KPtr) (bar0Bytes: int64<bytes>) (bar2Bytes: int64<bytes>) (bar5Bytes: int64<bytes>) =
    let struct (ok, vramBytes, tmrOff, sosAlive) = amdProbeNavi22 bdf regs bar0Bytes bar2Bytes bar5Bytes
    if not ok || kIsNull tmrKva then struct (false, 0L<bytes>, 0L<bytes>, false, 0)
    else
        let struct (tblOk, ipCount) = amdValidateNavi22DiscoveryTable tmrKva 10240
        if not tblOk then struct (false, 0L<bytes>, 0L<bytes>, false, 0)
        else struct (true, vramBytes, tmrOff, sosAlive, ipCount)
