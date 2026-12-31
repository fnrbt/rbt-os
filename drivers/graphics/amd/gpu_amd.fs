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

let private dceReadPrimary regs pipe (visible: int64<bytes>) =
    let delta = int (TongaNative.dceCrtcOffset pipe)
    let rd reg = regRd32 regs ((int reg + delta) * 1<regoff>)
    let crtcCtl = rd TongaNative.REG_CRTC_CONTROL
    let grphEn = rd TongaNative.REG_GRPH_ENABLE
    if crtcCtl &&& 0x10001 <> 0x10001 || grphEn &&& 1 = 0 then None
    else
        let grphCtl = rd TongaNative.REG_GRPH_CONTROL
        let depth = grphCtl &&& 3
        let fmt = (grphCtl >>> 8) &&& 7
        let arrayMode = (grphCtl >>> 16) &&& 3
        let x0 = rd TongaNative.REG_GRPH_X_START &&& 0x3FFF
        let y0 = rd TongaNative.REG_GRPH_Y_START &&& 0x3FFF
        let x1 = rd TongaNative.REG_GRPH_X_END &&& 0x3FFF
        let y1 = rd TongaNative.REG_GRPH_Y_END &&& 0x3FFF
        let vp = rd TongaNative.REG_VIEWPORT_SIZE
        let width = if x1 > x0 then x1 - x0 else (vp >>> 16) &&& 0x3FFF
        let height = if y1 > y0 then y1 - y0 else vp &&& 0x3FFF
        let pitchPixels = rd TongaNative.REG_GRPH_PITCH &&& 0x3FFF
        let pitch = pitchPixels * 4
        let surfLo = u32ToI64 (rd TongaNative.REG_GRPH_PRIMARY_SURF_LO &&& ~~~255)
        let surfHi = int64 (rd TongaNative.REG_GRPH_PRIMARY_SURF_HI &&& 0xFF)
        let surfMc = (surfHi <<< 32) ||| surfLo
        let fbLoc = regRd32 regs (int TongaNative.REG_MC_VM_FB_LOCATION * 1<regoff>)
        let first = int64 (fbLoc &&& 0xFFFF) <<< 24
        let limit = (int64 ((fbLoc >>> 16) &&& 0xFFFF) + 1L) <<< 24
        let size = int64 pitch * int64 height
        if depth <> 2 || fmt <> 0 || (arrayMode <> 0 && arrayMode <> 1)
           || width <= 0 || height <= 0 || pitchPixels < width
           || surfMc < first || surfMc > limit - size || surfMc - first > int64 visible - size then None
        else Some (struct ((surfMc - first) * 1L<bytes>, width, height, pitch))

let amdAperInit bdf device =
    let navi = device = 0x73DF
    let vi = TongaNative.isSupportedPciId 0x1002us (uint16 device)
    if kIsNull amdFb && (device = 0x15DD || device = 0x15D8 || navi || vi) then
        let vram, mmio = pciBarOf bdf 0, pciBarOf bdf 5
        let baseP, regsP = barPhys vram, barPhys mmio
        if barIs64 vram && barPrefetch vram && int64 baseP > 0L && barIsMem mmio
           && not (barIs64 mmio || barPrefetch mmio) && int64 regsP <> 0L
           && barBytes mmio >= 0x15000L<bytes> && pageMapIdentityRangeP regsP 0x15000 = 1 then
            let aperture = barBytes vram
            let command = pciRd16 bdf 4<regoff>
            if command &&& 2 = 0 then pciWr16 bdf 4<regoff> (command ||| 2)
            let regs = mmioOf (int64 (kvaOfPaddr regsP))
            if vi then
                let visible = min aperture (int64 (regRd32 regs (int TongaNative.REG_CONFIG_MEMSIZE * 1<regoff>)) * 1048576L<bytes>)
                let bios7 = regRd32 regs (int TongaNative.REG_BIOS_SCRATCH_7 * 1<regoff>)
                if visible > 0L<bytes> && bios7 &&& 0x200 <> 0 then
                    let mutable pipe = 0
                    while pipe < 6 && kIsNull amdFb do
                        match dceReadPrimary regs pipe visible with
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
            else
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
        let vi = TongaNative.isSupportedPciId 0x1002us (uint16 gpuPciDid)
        let primary = if vi then dceReadPrimary amdRegs amdPipe amdVisible else amdReadPrimary amdRegs navi amdPipe amdVisible
        match primary with
        | Some (struct (off, w, h, pitch)) when h = amdHeight && pitch = amdPitch &&
             amdFb = kvaOfPaddr (paddrOf (int64 amdBar + int64 off)) &&
             (kIsNull gop || (gop = amdFb && w = gpuFbWidth && h = gpuFbHeight && pitch = gpuFbStride)) ->
            gpuSetFb amdFb
            gpuFbWidth <- w
            gpuFbHeight <- h
            gpuFbStride <- pitch
            gpuFbBpp <- 32
            gpuReady <- 1
            putS (if vi then "[GPU-AMD] DCE10" elif navi then "[GPU-AMD] DCN3" else "[GPU-AMD] DCN1")
            putS (if vi then " CRTC=" else " HUBP="); putd amdPipe; putS " mode="; putd w; putc 120; putd h
            putS " pitch="; putd pitch; putS " BAR0+"; putxL (int64 off); nl ()
        | _ -> ()
    if gpuReady = 0 then
        if kIsNull gop then putS "[GPU-AMD] No live linear primary or firmware framebuffer\n"
        else
            putS "[GPU-AMD] Using GOP framebuffer\n"
            gpuBackend <- 0
            gpuReady <- 1

module W = AmdDisplayWire

// Probes are independent, cold-path transactions. A temporary actor window
// keeps an interrupted snapshot private and needs no global lock or roots.
let private amdRequest token op payload =
    let struct (entry, record, context) = token
    let reply = rtActorInvoke entry record context (W.message op payload)
    if W.operation reply = op then W.body reply else 0L

let private amdBarFact token op (baseP: PAddr) (size: int64<bytes>) mem wide pref =
    size > 0L<bytes> && int64 size < (1L <<< 52) &&
    amdRequest token op (W.bar (int64 size) (int64 baseP > 0L) mem wide pref) = 1L

let private amdNavi22BarsOk token vendor device
    bar0Is64 bar0Pref bar0Base bar0Bytes
    bar2Is64 bar2Pref bar2Base bar2Bytes
    bar5IsMem bar5Is64 bar5Pref bar5Base bar5Bytes =
    (vendor ||| device) &&& ~~~65535 = 0 &&
    amdRequest token W.identify (int64 vendor ||| (int64 device <<< 16)) = 1L &&
    amdBarFact token W.bar0 bar0Base bar0Bytes true bar0Is64 bar0Pref &&
    amdBarFact token W.bar2 bar2Base bar2Bytes true bar2Is64 bar2Pref &&
    amdBarFact token W.bar5 bar5Base bar5Bytes bar5IsMem bar5Is64 bar5Pref

let private amdMemoryOk token vramMiB fbBaseUnit fbTopUnit c2pmsg33 =
    amdRequest token W.memory (W.readiness vramMiB (c2pmsg33 < 0)) = 1L &&
    amdRequest token W.fbBase (W.dword fbBaseUnit) = 1L &&
    amdRequest token W.fbTop (W.dword fbTopUnit) = 1L

let amdValidateNavi22Discovery
    vendor device
    bar0Is64 bar0Pref bar0Base bar0Bytes
    bar2Is64 bar2Pref bar2Base bar2Bytes
    bar5IsMem bar5Is64 bar5Pref bar5Base bar5Bytes
    vramMiB fbBaseUnit fbTopUnit c2pmsg33 =
    match rtActorOpen 9 with
    | None -> false
    | Some actor ->
        let token = rtActorToken actor
        let valid =
            amdNavi22BarsOk token vendor device
                bar0Is64 bar0Pref bar0Base bar0Bytes
                bar2Is64 bar2Pref bar2Base bar2Bytes
                bar5IsMem bar5Is64 bar5Pref bar5Base bar5Bytes &&
            amdMemoryOk token vramMiB fbBaseUnit fbTopUnit c2pmsg33
        rtActorClose actor
        valid

// Read-only probe requiring enabled PCI memory decode and caller-supplied
// BAR sizes. The host independently bounds the last MP0 dword and the TMR.
let amdProbeNavi22 bdf regs (bar0Bytes: int64<bytes>) (bar2Bytes: int64<bytes>) (bar5Bytes: int64<bytes>) =
    let vendor = pciRd16 bdf 0<regoff>
    let device = pciRd16 bdf 2<regoff>
    let cmd = pciRd16 bdf 4<regoff>
    let failure = struct (false, 0L<bytes>, 0L<bytes>, false)
    if vendor <> 0x1002 || device <> 0x73DF || cmd = 0xFFFF || cmd &&& 2 = 0 ||
       int64 regs = 0L || bar5Bytes < 0x58248L<bytes> then failure
    else
        let b0, b2, b5 = pciBarOf bdf 0, pciBarOf bdf 2, pciBarOf bdf 5
        if not (barIsMem b5) || barIs64 b5 || barPrefetch b5 || int64 (barPhys b5) <= 0L then failure
        else
            match rtActorOpen 9 with
            | None -> failure
            | Some actor ->
                let token = rtActorToken actor
                let bars =
                    amdNavi22BarsOk token vendor device
                        (barIs64 b0) (barPrefetch b0) (barPhys b0) bar0Bytes
                        (barIs64 b2) (barPrefetch b2) (barPhys b2) bar2Bytes
                        true false false (barPhys b5) bar5Bytes
                let result =
                    if not bars || regRd32 regs 0x34C4<regoff> &&& 0xFFFF <> device then failure
                    else
                        let mib = regRd32 regs 0x378C<regoff>
                        let first = regRd32 regs 0xA570<regoff>
                        let last = regRd32 regs 0xA574<regoff>
                        let ready = regRd32 regs 0x58184<regoff>
                        let alive = regRd32 regs 0x58244<regoff> <> 0
                        if mib <= 0 || mib > 65536 || not (amdMemoryOk token mib first last ready) then failure
                        else
                            let size = int64 mib * 1048576L<bytes>
                            struct (true, size, size - 65536L<bytes>, alive)
                rtActorClose actor
                result

// Feed only the declared snapshot. The actor cannot request offsets, lengths
// or register operations; even a bogus IP count must fit the supplied span.
let private amdSnapshot token op size read =
    let mutable ok = amdRequest token op (int64 size) = 1L
    let mutable off = 0
    while ok && off < size do
        ok <- amdRequest token W.data (W.chunk off (read off)) = 1L
        off <- off + 4
    if not ok then 0
    else
        let count = amdRequest token W.finish 0L
        let minimum = if op = W.bootCapture then 3L else 2L
        if count < minimum || count > int64 ((size - 144) / 8) then 0 else int count

let amdValidateNavi22DiscoveryTable (baseP: KPtr) maxLen =
    if kIsNull baseP || maxLen < 60 || kRd32 baseP 0<bytes> <> 0x28211407 then struct (false, 0)
    else
        let size = kRd16 baseP 10<bytes> &&& 65535
        if size < 60 || size > maxLen || size > W.maxSize then struct (false, 0)
        else
            match rtActorOpen 9 with
            | None -> struct (false, 0)
            | Some actor ->
                let read off =
                    if off + 4 <= size then kRd32 baseP (off * 1<bytes>)
                    else
                        let mutable tail = 0
                        for i = off to size - 1 do
                            tail <- tail ||| ((kRd8 baseP (i * 1<bytes>) &&& 255) <<< ((i - off) * 8))
                        tail
                let count = amdSnapshot (rtActorToken actor) W.capture size read
                rtActorClose actor
                struct (count <> 0, count)

// Exclusive BSP ownership of MM_INDEX. The actor snapshot replaces the
// scratch pages; read each dword once and restore both selectors on failure.
let amdReadNavi22BootDiscovery regs mib =
    if int64 regs = 0L || mib <= 0 || mib > 65536 then 0
    else
        match rtActorOpen 9 with
        | None -> 0
        | Some actor ->
            let savedIndex = regRd32 regs 0<regoff>
            let savedHi = regRd32 regs 24<regoff>
            let tmr = (int64 mib <<< 20) - 65536L
            regWr32 regs 24<regoff> (int (tmr >>> 31))
            let index = int (tmr &&& 0x7FFFFFFFL) ||| System.Int32.MinValue
            let read off =
                regWr32 regs 0<regoff> (index + off)
                regRd32 regs 4<regoff>
            let header = read 8
            let size = (header >>> 16) &&& 65535
            let count =
                if size < 60 || size > W.maxSize then 0
                else
                    let signature = read 0
                    if signature <> 0x28211407 then 0
                    else
                        let snapshot off =
                            if off = 0 then signature
                            elif off = 8 then header
                            elif off + 4 <= size then read off
                            else read off &&& ((1 <<< (8 * (size - off))) - 1)
                        amdSnapshot (rtActorToken actor) W.bootCapture size snapshot
            regWr32 regs 0<regoff> savedIndex
            regWr32 regs 24<regoff> savedHi
            rtActorClose actor
            count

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
