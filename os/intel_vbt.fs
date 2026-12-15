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

let mutable vbtOpRegion = 0
let mutable vbtAddr = 0
let mutable vbtBdb = 0
let mutable vbtPanelType = -1
let mutable vbtHavePps = 0
let mutable vbtT1T3 = 0          // 100 us units
let mutable vbtT8 = 0
let mutable vbtT9 = 0
let mutable vbtT10 = 0
let mutable vbtT11T12 = 0
let mutable vbtBlcType = -1      // 2 = PWM
let mutable vbtBlcHz = 0
let mutable vbtBlcActiveLow = 0
let mutable vbtBlcController = 0
let mutable vbtChildren = 0

let vbtU8 (a: int) = ptrRead8 a
let vbtU16 (a: int) = ptrRead16 a
let vbtU32 (a: int) = ptrRead32 a

let vbtOpRegionSigOk (a: int) =
    if vbtU32 a = 0x65746e49 && vbtU32 (a + 4) = 0x6172476c && vbtU32 (a + 8) = 0x63696870 && vbtU32 (a + 12) = 0x6d654d73 then 1
    else 0

// "$VBT" at a, and its BDB ("BIOS") inside.
let vbtCheck (a: int) =
    if a = 0 then 0
    elif vbtU32 a <> 0x54425624 then 0
    elif vbtU32 (a + (vbtU32 (a + 0x1C))) <> 0x534f4942 then 0
    else 1

// Data address of BDB block `id` (0 if absent); size in vbtBlockSize.
let mutable vbtBlockSize = 0

let vbtFindBlock (id: int) =
    let hdr = vbtU16 (vbtBdb + 0x12)
    let e = vbtBdb + vbtU16 (vbtBdb + 0x14)
    let mutable p = vbtBdb + hdr
    let mutable found = 0
    while found = 0 && p + 3 <= e do
        let sz = vbtU16 (p + 1)
        if vbtU8 p = id then
            found <- p + 3
            vbtBlockSize <- sz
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
    putx16 (vbtU16 c)
    putS " type=0x"
    putx16 (vbtU16 (c + 2))
    putS " dvo_port="
    putd (vbtU8 (c + 16))
    putS " ddc_pin="
    putd (vbtU8 (c + 19))
    putS " aux=0x"
    putx16 (vbtU8 (c + 25))
    nl ()

// Block 2: child devices (non-empty slots).
let vbtParseChildren () =
    let d = vbtFindBlock 2
    if d <> 0 && vbtBlockSize > 5 then
        let csize = vbtU8 (d + 4)
        let n = if csize > 0 then (vbtBlockSize - 5) / csize else 0
        let mutable i = 0
        while i < n do
            let c = d + 5 + i * csize
            if vbtU16 (c + 2) <> 0 then
                vbtLogChild vbtChildren c
                vbtChildren <- vbtChildren + 1
            i <- i + 1

// Block 27: per-panel eDP power sequence (5 x u16, 100 us units).
let vbtParsePps () =
    let d = vbtFindBlock 27
    if d <> 0 && vbtPanelType >= 0 && vbtBlockSize >= (vbtPanelType + 1) * 10 then
        let s = d + vbtPanelType * 10
        vbtT1T3 <- vbtU16 s
        vbtT8 <- vbtU16 (s + 2)
        vbtT9 <- vbtU16 (s + 4)
        vbtT10 <- vbtU16 (s + 6)
        vbtT11T12 <- vbtU16 (s + 8)
        vbtHavePps <- 1
        putS "[INTEL-VBT] eDP power sequence:"
        vbtPut100us " T1+T3=" vbtT1T3
        vbtPut100us " T8=" vbtT8
        vbtPut100us " T9=" vbtT9
        vbtPut100us " T10=" vbtT10
        vbtPut100us " T11+T12=" vbtT11T12
        nl ()

// Block 43: entry_size, 16 entries {type:2 active_low:1 ..; pwm Hz u16; ..},
// level[16], then backlight_control[16] {type:4, controller:4}.
let vbtParseBacklight () =
    let d = vbtFindBlock 43
    if d <> 0 && vbtPanelType >= 0 then
        let es = vbtU8 d
        let ent = d + 1 + vbtPanelType * es
        let ctl = d + 1 + 16 * es + 16 + vbtPanelType
        if es >= 3 && vbtBlockSize >= 1 + 16 * es then
            vbtBlcType <- (vbtU8 ent) &&& 3
            vbtBlcActiveLow <- ((vbtU8 ent) >>> 2) &&& 1
            vbtBlcHz <- vbtU16 (ent + 1)
        if ctl < d + vbtBlockSize then vbtBlcController <- ((vbtU8 ctl) >>> 4) &&& 0xF
        putS "[INTEL-VBT] backlight: type="
        putd vbtBlcType
        putS " PWM "
        putd vbtBlcHz
        putS " Hz controller="
        putd vbtBlcController
        if vbtBlcActiveLow = 1 then putS " active-low\n" else putS " active-high\n"

let vbtParse () =
    let pt = vbtFindBlock 40
    vbtPanelType <- if pt <> 0 then vbtU8 pt else -1
    putS "[INTEL-VBT] BDB version "
    putd (vbtU16 (vbtBdb + 0x10))
    putS ", panel_type="
    putd vbtPanelType
    nl ()
    vbtParseChildren ()
    vbtParsePps ()
    vbtParseBacklight ()

// VBT location inside an OpRegion: RVDA/RVDS (mailbox 3) or mailbox 4.
let vbtLocate (opr: int) =
    let major = vbtU8 (opr + 0x17)
    let minor = vbtU8 (opr + 0x16)
    let rvda = ptrRead64 (opr + 0x3BA)
    let rvds = vbtU32 (opr + 0x3C2)
    if rvda <> 0 && rvds <> 0 then
        let a = if major > 2 || (major = 2 && minor >= 1) then opr + rvda else rvda
        let _ = pageMapIdentityRange a rvds
        a
    else opr + 0x400

let vbtLogOpRegion (asls: int) =
    putS "[INTEL-VBT] OpRegion ASLS="
    putx asls
    putS " v"
    putd (vbtU8 (asls + 0x17))
    putc 46
    putd (vbtU8 (asls + 0x16))
    putS " mboxes=0x"
    putx16 (vbtU32 (asls + 0x58))
    putS " VBT at "
    putx vbtAddr
    if vbtAddr = asls + 0x400 then putS " (mailbox 4)" else putS " (RVDA)"
    if vbtCheck vbtAddr = 1 then putS " ok\n" else putS " INVALID\n"

// ASLS (config 0xFC) -> OpRegion -> VBT.  1 when a VBT was parsed.
let vbtInit (bus: int) (dev: int) (func: int) =
    let asls = pciRead32 bus dev func 0xFC
    if asls = 0 then
        putS "[INTEL-VBT] no OpRegion (ASLS=0)\n"
        0
    else
    let _ = pageMapIdentityRange asls 0x2000
    if vbtOpRegionSigOk asls = 0 then
        putS "[INTEL-VBT] ASLS "
        putx asls
        putS ": no IntelGraphicsMem signature\n"
        0
    else
    vbtOpRegion <- asls
    vbtAddr <- vbtLocate asls
    vbtLogOpRegion asls
    if vbtCheck vbtAddr = 0 then 0
    else
    vbtBdb <- vbtAddr + vbtU32 (vbtAddr + 0x1C)
    vbtParse ()
    1
