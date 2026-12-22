[<AutoOpen>]
module IntelVbt

// ============================================================================
// Intel IGD OpRegion + Video BIOS Table (VBT) reader (laptops).
//
// The firmware leaves an 8 KiB OpRegion in reserved RAM; PCI config 0xFC
// (ASLS) holds its physical address.  Layout as Linux intel_opregion.c:
//   +0x000 header: "IntelGraphicsMem", size (KiB) @0x10, version @0x14
//          (byte 0x17 major, 0x16 minor), mailboxes @0x58
//   +0x300 mailbox 3 (ASLE): RVDA (u64) @0x3BA, RVDS (u32) @0x3C2 -- a VBT
//          outside the OpRegion (relative to the OpRegion from v2.1 on)
//   +0x400 mailbox 4: the VBT itself when RVDA/RVDS are 0
// VBT: "$VBT" header, BDB offset (u32) @0x1C; BDB: "BIOS_DATA_BLOCK ",
// header size (u16) @0x12, BDB size (u16) @0x14, then blocks
// [id u8][size u16][data], layouts as intel_vbt_defs.h.
// Blocks used: 2 (child devices), 27 (eDP power sequence), 40 (panel type),
// 43 (LFP backlight).  All values stay 0 / -1 when absent.
// ============================================================================

// Firmware tables in RAM, identity mapped: kernel pointers (os/addr.fs).
// BDB blocks are addressed by their byte offset inside the BDB (0 = absent).
let mutable vbtOpRegion : KPtr = kptrNull
let mutable vbtAddr : KPtr = kptrNull
let mutable vbtBdb : KPtr = kptrNull
let mutable vbtPanelType = -1
let mutable vbtHavePps = 0
let mutable vbtT1T3 = 0          // 100 us units
let mutable vbtT8 = 0
let mutable vbtT9 = 0
let mutable vbtT10 = 0
let mutable vbtT11T12 = 0
let mutable vbtBlcType = -1      // BDB entry type: 2 = PWM, -1 = absent
let mutable vbtBlcMethod = -1    // BDB >= 191 method->type (enum intel_backlight_type), -1 = absent
let mutable vbtBlcHz = 0
let mutable vbtBlcActiveLow = 0
let mutable vbtBlcController = 0
let mutable vbtChildren = 0

let vbtU8 (a: KPtr) (off: int) = kRd8 a (off * 1<bytes>)
let vbtU16 (a: KPtr) (off: int) = kRd16 a (off * 1<bytes>)
let vbtU32 (a: KPtr) (off: int) = kRd32 a (off * 1<bytes>)
// 64-bit hex, same format as putx.
let vbtPutxK (k: KPtr) =
    let v = int64 k
    putc 48
    putc 120
    let mutable i = 60
    while i >= 0 do
        let n = int ((v >>> i) &&& 0xFL)
        putc (if n < 10 then 48 + n else 87 + n)   // no per-call digit table: PID 0 never collects
        i <- i - 4
// BDB-relative reads.
let vbtB8 (off: int) = kRd8 vbtBdb (off * 1<bytes>)
let vbtB16 (off: int) = kRd16 vbtBdb (off * 1<bytes>)

let vbtOpRegionSigOk (a: KPtr) =
    if vbtU32 a 0 = 0x65746e49 && vbtU32 a 4 = 0x6172476c && vbtU32 a 8 = 0x63696870 && vbtU32 a 12 = 0x6d654d73 then 1
    else 0

// "$VBT" at a, and its BDB ("BIOS") inside.
let vbtCheck (a: KPtr) =
    if int64 a = 0L then 0
    elif vbtU32 a 0 <> 0x54425624 then 0
    else
    let vbtSize = vbtU16 a 0x18
    let bdbOff = vbtU32 a 0x1C
    if vbtSize < 0x30 || bdbOff < 0x30 || bdbOff > vbtSize - 0x16 then 0
    elif vbtU32 a bdbOff <> 0x534f4942 then 0
    else 1

// BDB offset of block `id`'s data (0 if absent); size in vbtBlockSize.
let mutable vbtBlockSize = 0

let vbtFindBlock (id: int) =
    vbtBlockSize <- 0
    if kIsNull vbtBdb then 0
    else
    let hdr = vbtB16 0x12
    let e = vbtB16 0x14
    if hdr < 0x16 || e < hdr then 0
    else
    let mutable p = hdr
    let mutable found = 0
    while found = 0 && p + 3 <= e do
        let sz = vbtB16 (p + 1)
        if vbtB8 p = id then
            let avail = e - (p + 3)
            found <- p + 3
            vbtBlockSize <- if sz <= avail then sz else avail
        p <- p + 3 + sz
    found

let vbtPut100us (label: string) (v: int) =
    putS label
    putd (v / 10)
    putc 46
    putd (v % 10)
    putS "ms"

let vbtLogChild (i: int) (c: int) =
    putS "[INTEL-VBT] child "
    putd i
    putS ": handle=0x"
    putx16 (vbtB16 c)
    putS " type=0x"
    putx16 (vbtB16 (c + 2))
    putS " dvo_port="
    putd (vbtB8 (c + 16))
    putS " ddc_pin="
    putd (vbtB8 (c + 19))
    putS " aux=0x"
    putx16 (vbtB8 (c + 25))
    nl ()

// Block 2: child devices (non-empty slots).
let vbtParseChildren () =
    let d = vbtFindBlock 2
    if d <> 0 && vbtBlockSize > 5 then
        let csize = vbtB8 (d + 4)
        let n = if csize >= 4 then (vbtBlockSize - 5) / csize else 0
        let mutable i = 0
        while i < n do
            let c = d + 5 + i * csize
            if vbtB16 (c + 2) <> 0 then
                if csize >= 26 then vbtLogChild vbtChildren c
                vbtChildren <- vbtChildren + 1
            i <- i + 1

// Block 27: per-panel eDP power sequence (5 x u16, 100 us units).
let vbtParsePps () =
    let d = vbtFindBlock 27
    if d <> 0 && IntelScanout.vbtValidPanelType vbtPanelType && vbtBlockSize >= (vbtPanelType + 1) * 10 then
        let s = d + vbtPanelType * 10
        vbtT1T3 <- vbtB16 s
        vbtT8 <- vbtB16 (s + 2)
        vbtT9 <- vbtB16 (s + 4)
        vbtT10 <- vbtB16 (s + 6)
        vbtT11T12 <- vbtB16 (s + 8)
        vbtHavePps <- 1
        putS "[INTEL-VBT] eDP power sequence:"
        vbtPut100us " T1+T3=" vbtT1T3
        vbtPut100us " T8=" vbtT8
        vbtPut100us " T9=" vbtT9
        vbtPut100us " T10=" vbtT10
        vbtPut100us " T11+T12=" vbtT11T12
        nl ()

// Block 43: entry_size, 16 entries {type:2 active_low:1 ..; pwm Hz u16; ..},
// level[16], then backlight_control[16] {type:4, controller:4} (BDB >= 191).
let vbtParseBacklight () =
    let d = vbtFindBlock 43
    if d <> 0 && IntelScanout.vbtValidPanelType vbtPanelType then
        let bdbVer = vbtB16 0x10
        let es = vbtB8 d
        let entOff = IntelScanout.vbtBlcEntryOffset vbtBlockSize es vbtPanelType
        if entOff >= 0 then
            let ent = d + entOff
            let struct (btype, activeLow, hz) =
                IntelScanout.vbtDecodeBlcEntry (vbtB8 ent) (vbtB16 (ent + 1))
            vbtBlcType <- btype
            vbtBlcActiveLow <- activeLow
            vbtBlcHz <- hz
        else
            vbtBlcType <- -1
            vbtBlcActiveLow <- 0
            vbtBlcHz <- 0
        let ctlOff = IntelScanout.vbtBlcControlOffset bdbVer vbtBlockSize es vbtPanelType
        if vbtBlcType = 2 && ctlOff >= 0 then
            let struct (mtype, mctl) = IntelScanout.vbtDecodeBlcControl (vbtB8 (d + ctlOff))
            vbtBlcMethod <- mtype
            vbtBlcController <- mctl
        elif vbtBlcType = 2 then
            vbtBlcMethod <- IntelScanout.vbtBlcMethodDisplayDdi
            vbtBlcController <- 0
        else
            vbtBlcMethod <- IntelScanout.vbtBlcMethodUnknown
            vbtBlcController <- 0
        putS "[INTEL-VBT] backlight: type="
        putd vbtBlcType
        putS " method="
        putd vbtBlcMethod
        if IntelScanout.vbtBlcIsAux vbtBlcType vbtBlcMethod then putS " (eDP-AUX)"
        elif IntelScanout.vbtBlcUsesPchPwm vbtBlcType vbtBlcMethod then putS " (DDI-PWM)"
        else putS " (non-PWM)"
        putS " PWM "
        putd vbtBlcHz
        putS " Hz controller="
        putd vbtBlcController
        if vbtBlcActiveLow = 1 then putS " active-low\n" else putS " active-high\n"

let vbtParse () =
    let pt = vbtFindBlock 40
    vbtPanelType <- if pt <> 0 && vbtBlockSize >= 1 then vbtB8 pt else -1
    putS "[INTEL-VBT] BDB version "
    putd (vbtB16 0x10)
    putS ", panel_type="
    putd vbtPanelType
    nl ()
    vbtParseChildren ()
    vbtParsePps ()
    vbtParseBacklight ()

// VBT location inside an OpRegion: RVDA/RVDS (mailbox 3) or mailbox 4.
// RVDA is a u64 (relative to the OpRegion from v2.1 on); RVDS a u32 size.
let vbtLocate (opr: KPtr) =
    let major = vbtU8 opr 0x17
    let minor = vbtU8 opr 0x16
    let rvda = kRd64 opr 0x3BA<bytes>
    let rvds = vbtU32 opr 0x3C2
    if rvda > 0L && rvds > 0 then
        let oprPhys = int64 (paddrOfKva opr)
        let isRel = major > 2 || (major = 2 && minor >= 1)
        if isRel && oprPhys > 0x7FFFFFFFFFFFFFFFL - rvda then kAdd opr 0x400<bytes>
        else
            let p = if isRel then paddrOf (oprPhys + rvda) else paddrOf rvda
            let _ = pageMapIdentityRangeP p rvds
            kvaOfPaddr p
    else kAdd opr 0x400<bytes>

let vbtLogOpRegion (asls: KPtr) =
    putS "[INTEL-VBT] OpRegion ASLS="
    vbtPutxK asls
    putS " v"
    putd (vbtU8 asls 0x17)
    putc 46
    putd (vbtU8 asls 0x16)
    putS " mboxes=0x"
    putx16 (vbtU32 asls 0x58)
    putS " VBT at "
    vbtPutxK vbtAddr
    if kDiff vbtAddr asls = 0x400L<bytes> then putS " (mailbox 4)" else putS " (RVDA)"
    if vbtCheck vbtAddr = 1 then putS " ok\n" else putS " INVALID\n"

// ASLS (config 0xFC) -> OpRegion -> VBT.  1 when a VBT was parsed.
let vbtInit (bus: int) (dev: int) (func: int) =
    // ASLS is a 32-bit physical address (may be >= 2 GiB: zero-extend).
    let phys = paddrOf (int64 (pciRd32 (bdfOf bus dev func) 0xFC<regoff>) &&& 0xFFFFFFFFL)
    let asls = kvaOfPaddr phys
    if int64 phys = 0L then
        putS "[INTEL-VBT] no OpRegion (ASLS=0)\n"
        0
    else
    let _ = pageMapIdentityRangeP phys 0x2000
    if vbtOpRegionSigOk asls = 0 then
        putS "[INTEL-VBT] ASLS "
        vbtPutxK asls
        putS ": no IntelGraphicsMem signature\n"
        0
    else
    vbtOpRegion <- asls
    vbtAddr <- vbtLocate asls
    vbtLogOpRegion asls
    if vbtCheck vbtAddr = 0 then 0
    else
    vbtBdb <- kAdd vbtAddr ((vbtU32 vbtAddr 0x1C) * 1<bytes>)
    vbtParse ()
    1
