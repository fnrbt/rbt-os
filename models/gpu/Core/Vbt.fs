/// Firmware tables a laptop BIOS leaves for the graphics driver: the Video
/// BIOS Table (VBT, Intel BDB format) inside the ACPI IGD OpRegion, whose
/// physical address is in config register ASLS (0xFC).
///
/// Layouts follow Linux's intel_vbt_defs.h / intel_opregion.c (v7.0).  The
/// VBT is BDB version 251 (an ADL-P era table) with the blocks i915 reads for
/// a laptop panel: general features (1), general definitions / child devices
/// (2), driver features (12), eDP (27), LFP options (40), LFP backlight (43)
/// LFP data pointers / tables (41/42), LFP power features (44) and the
/// generic DTD (58).  The LFP tables describe the panel the EDID describes
/// (same DTD and PnP ID), as on a real laptop.
module FakeGpu.Vbt

open System
open System.Text

let BdbVersion = 251
/// child_device_expected_size(216..255).
let ChildSize = 39
/// Panel index the tables are filled for (bdb_lfp_options.panel_type).
let PanelType = 2

/// eDP power sequence (eDP spec T-delays, VBT units of 100 us).
let T1T3 = 2000us      // 200 ms VDD on -> HPD/AUX ready
let T8 = 500us         // 50 ms video valid -> backlight on
let T9 = 500us         // 50 ms backlight off -> video off
let T10 = 500us        // 50 ms video off -> VDD off
let T11T12 = 5100us    // 510 ms power-cycle delay
/// Backlight PWM frequency (Hz) and the controller (BXT_BLC_PWM_*1).
let PwmHz = 200us
let BlcController = 0

type private Buf() =
    let b = ResizeArray<byte>()
    member _.U8(v: int) = b.Add(byte v)
    member _.U16(v: int) = b.Add(byte v); b.Add(byte (v >>> 8))
    member _.U32(v: uint32) = for i in 0..3 do b.Add(byte (v >>> (8 * i)))
    member _.U64(v: uint64) = for i in 0..7 do b.Add(byte (v >>> (8 * i)))
    member _.Zero(n: int) = for _ in 1..n do b.Add 0uy
    member _.Bytes(a: byte[]) = b.AddRange a
    member _.Len = b.Count
    member _.ToArray() = b.ToArray()

let private block (id: int) (data: byte[]) =
    Array.concat [ [| byte id; byte data.Length; byte (data.Length >>> 8) |]; data ]

/// panel_bits helpers: a value for panel PanelType, `bits` wide.
let private forPanel (bits: int) (v: uint32) = v <<< (PanelType * bits)

/// Block 1: general features.  No CRT/TV/EFP-on-ICH, no SSC.
let private generalFeatures () =
    let d = Buf()
    d.U8 0; d.U8 0; d.U8 0; d.U8 0
    d.U8 0          // bits 5: int_crt_support = 0 (no VGA on ADL-P)
    d.U8 0; d.U8 0
    block 1 (d.ToArray())

/// A child device config (39 bytes, BDB 216-255 layout).
let private child (handle: int) (deviceType: int) (dvoPort: int) (ddcPin: int) (aux: int) (lanes: int)
                  (hdmi: bool) (dp: bool) =
    let c = Array.zeroCreate<byte> ChildSize
    c.[0] <- byte handle; c.[1] <- byte (handle >>> 8)
    c.[2] <- byte deviceType; c.[3] <- byte (deviceType >>> 8)
    c.[16] <- byte dvoPort
    c.[19] <- byte ddcPin
    // byte 23: efp_routed .. use_vbt_vswing, dp_max_lane_count (7:6, 244+: lanes - 1)
    c.[23] <- byte ((max 0 (lanes - 1) &&& 3) <<< 6)
    // byte 24: hdmi_support (0), dp_support (1), tmds_support (2)
    c.[24] <- byte ((if hdmi then 1 else 0) ||| (if dp then 2 else 0) ||| (if hdmi then 4 else 0))
    c.[25] <- byte aux
    c.[27] <- 0x20uy  // integrated_encoder
    c

/// Where the external sink is attached: Type-C port 1..4 (0 = DDI B) and
/// its mode (dp-alt | legacy | tbt).
type ExtAttach = { Tc: int; Mode: string }
let onDdiB = { Tc = 0; Mode = "dp-alt" }

/// Type-C child flags (byte 33): dp_usb_type_c (bit 0), tbt (bit 1).
let private typeC (c: byte[]) = c.[33] <- 0x03uy; c

/// Block 2: general definitions with 8 child slots (unused ones zero).
/// ADL-P laptops route their USB-C / Thunderbolt 4 ports to TC1..TC4
/// (xelpd_port_mapping: DVO_PORT_DPF..DPI, aux DP_AUX_F..I, adlp_ddc_pin_map
/// GMBUS pins 9..12).  A port the external sink uses in legacy mode is a
/// native DP++ / HDMI connector (no Type-C / TBT flags).
let private generalDefinitions (desc: Platform.PlatformDesc) (edpLanes: int) (ext: Edid.SinkSpec option) (at: ExtAttach) =
    let d = Buf()
    d.U8 0          // crt_ddc_gmbus_pin: none
    d.U8 0          // dpms bits
    d.U8 0; d.U8 0  // boot_display
    d.U8 ChildSize
    // LFP1 = eDP on DDI A: DEVICE_TYPE_DP | INTERNAL_CONNECTOR = 0x1806,
    // DVO_PORT_DPA (10), DP_AUX_A (0x40).
    d.Bytes(child 0x0008 0x1806 10 0 0x40 edpLanes false true)
    let efpHandles = [| 0x0040; 0x0020; 0x0010; 0x0002 |]
    let mutable used = 1
    match ext with
    | Some _ when at.Tc > 0 -> ()
    | Some k when k.Kind = "hdmi" ->
        // EFP1 = HDMI on DDI B: DEVICE_TYPE_HDMI 0x60D2, DVO_PORT_HDMIB (1),
        // DDC pin ICL_DDC_BUS_DDI_B (2) -> GMBUS_PIN_2_BXT, AUX B (0x10).
        d.Bytes(child 0x0004 0x60D2 1 2 0x10 4 true false)
    | Some k ->
        // EFP1 = DP (dual mode) on DDI B: DEVICE_TYPE_DP_DUAL_MODE 0x60D6,
        // DVO_PORT_DPB (7), DP_AUX_B (0x10).
        d.Bytes(child 0x0004 0x60D6 7 2 0x10 k.MaxLanes true true)
    | None -> ()
    if ext.IsSome && at.Tc = 0 then used <- used + 1
    for tc in 1..desc.TcVbt.Length do
        let p = desc.TcVbt.[tc - 1]
        let dpPort, hdmiPort, aux, pin = p.DvoDp, p.DvoHdmi, p.Aux, p.DdcPin
        let handle = efpHandles.[(tc - 1) % efpHandles.Length]
        match ext with
        | Some k when at.Tc = tc && at.Mode = "legacy" && k.Kind = "hdmi" ->
            d.Bytes(child handle 0x60D2 hdmiPort pin aux 4 true false)
        | Some k when at.Tc = tc && at.Mode = "legacy" ->
            d.Bytes(child handle 0x60D6 dpPort pin aux 4 true true)
        | _ ->
            // USB-C with DP-alt and Thunderbolt: DEVICE_TYPE_DP 0x68C6.
            d.Bytes(typeC (child handle 0x68C6 dpPort pin aux 4 false true))
        used <- used + 1
    for _ in used + 1 .. 8 do d.Bytes(Array.zeroCreate ChildSize)
    block 2 (d.ToArray())

/// Block 12: driver features.  lvds_config = INT_SDVO_LVDS (3, "eDP").
let private driverFeatures () =
    let d = Buf()
    d.U8 0
    d.U16 0; d.U16 0; d.U8 0; d.U8 0      // boot mode
    d.U16(3 <<< 11)                       // lvds_config (bits 12:11)
    d.U8 0
    d.U16 0; d.U16 0; d.U8 0              // legacy CRT
    d.U8 0; d.Zero 8
    block 12 (d.ToArray())

/// Block 27: eDP (power sequence, link parameters) for the panel.
let private edp (panel: Edid.SinkSpec) =
    let d = Buf()
    for i in 0..15 do
        if i = PanelType then
            d.U16(int T1T3); d.U16(int T8); d.U16(int T9); d.U16(int T10); d.U16(int T11T12)
        else d.Zero 10
    d.U32(forPanel 2 1u)                  // color_depth: EDP_24BPP
    let laneCode = match panel.MaxLanes with 1 -> 0 | 2 -> 1 | _ -> 3
    for i in 0..15 do
        // fast_link_params: rate (pre-224, HBR = 1) | lanes << 4, preemph/vswing 0
        if i = PanelType then d.U8(1 ||| (laneCode <<< 4)); d.U8 0 else d.Zero 2
    d.U32 0u                              // sdrrs_msa_timing_delay
    d.U16 0; d.U16 0                      // s3d, t3 optimization
    d.U64 0UL                             // edp_vswing_preemph: low vswing tables
    d.U16 0                               // fast_link_training: off
    d.U16 0                               // dpcd_600h_write_required
    for _ in 0..15 do d.U16 0; d.U16 0    // pwm_delays
    d.U16 0                               // full_link_params_provided
    d.Zero 16                             // full_link_params
    d.U16 0                               // apical_enable
    d.Zero(16 * 28)                       // apical_params
    d.Zero 32                             // edp_fast_link_training_rate (none)
    let maxRate = int panel.MaxLinkRate * 27000 / 20
    for i in 0..15 do d.U16(if i = PanelType then maxRate else 0)   // edp_max_port_link_rate
    d.U16 0                               // edp_dsc_disable (251+)
    block 27 (d.ToArray())

/// Block 40: LFP options.  panel_type selects every per-panel table entry.
let private lfpOptions () =
    let d = Buf()
    d.U8 PanelType
    d.U8 0xFF                             // panel_type2: no second LFP
    d.U8(1 <<< 5)                         // pixel_dither
    d.U8 0
    d.U32 0u                              // lvds_panel_channel_bits
    d.U16 0; d.U16 0; d.U16 0             // ssc
    d.U16 0xFFFF                          // panel_color_depth
    d.U32 0x55555555u                     // dps_panel_type_bits: DRRS not supported
    d.U32 0u                              // blt_control_type_bits
    d.U16 0                               // lcdvcc_s0_enable
    d.U32 0u                              // rotation
    d.U32 0u                              // position
    block 40 (d.ToArray())

/// The panel's name as its EDID gives it (display product name descriptor
/// 0xFC, 13 bytes, 0x0A-terminated and space padded) or a fallback.
let private panelName (panel: Edid.SinkSpec) =
    let e = panel.Edid
    let found =
        [ 54; 72; 90; 108 ] |> List.tryPick (fun o ->
            if e.Length >= o + 18 && e.[o] = 0uy && e.[o + 1] = 0uy && e.[o + 3] = 0xFCuy then Some e.[o + 5 .. o + 17]
            else None)
    match found with
    | Some n -> n
    | None -> Array.append (Encoding.ASCII.GetBytes "FSC eDP\n") (Array.create 5 0x20uy)

/// Block 41 (LFP data table pointers) and 42 (LFP data tables): per panel
/// type an fp_timing (46 bytes, 0xFFFF terminated), the panel DTD (EDID
/// detailed timing layout, 18 bytes) and PnP ID (EDID bytes 8..17); then
/// the tail (panel names, DRRS min refresh, borders).  Pointer offsets are
/// relative to the BDB header; `dataOff` is where block 42's data starts.
let FpTimingSize, DtdSize, PnpSize, NameSize = 46, 18, 10, 13
let LfpEntrySize = FpTimingSize + DtdSize + PnpSize
let private lfpDataPtrs (dataOff: int) =
    let d = Buf()
    d.U8 3                                // num_entries: fp_timing + dvo_timing + pnp_id
    for i in 0..15 do
        let e = dataOff + i * LfpEntrySize
        d.U16 e; d.U8 FpTimingSize
        d.U16(e + FpTimingSize); d.U8 DtdSize
        d.U16(e + FpTimingSize + DtdSize); d.U8 PnpSize
    d.U16(dataOff + 16 * LfpEntrySize); d.U8 NameSize   // panel_name
    block 41 (d.ToArray())

let private lfpData (panel: Edid.SinkSpec) =
    let t = panel.Timing
    let d = Buf()
    for i in 0..15 do
        if i = PanelType then
            // fp_timing: resolution and the PPS programming the BIOS used
            // (PP_ON_DELAYS / PP_OFF_DELAYS of the PCH sequencer).
            d.U16 t.HActive; d.U16 t.VActive
            d.U32 0u; d.U32 0u                                   // lvds_reg / val: no LVDS
            d.U32 0xC7208u; d.U32((uint32 T1T3 <<< 16) ||| uint32 T8)
            d.U32 0xC720Cu; d.U32((uint32 T10 <<< 16) ||| uint32 T9)
            d.U32 0u; d.U32 0u                                   // pp_cycle (in PP_CONTROL on PCH PPS)
            d.U32 0u; d.U32 0u                                   // pfit
            d.U16 0xFFFF
            d.Bytes(panel.Edid.[54 .. 54 + DtdSize - 1])         // the EDID's preferred DTD
            d.Bytes(panel.Edid.[8 .. 8 + PnpSize - 1])           // manufacturer / product / serial / date
        else
            d.Zero(FpTimingSize - 2); d.U16 0xFFFF
            d.Zero DtdSize; d.Zero PnpSize
    let name = panelName panel
    for i in 0..15 do d.Bytes(if i = PanelType then name else Array.zeroCreate NameSize)
    d.U16 0                               // scaling_enable
    d.Zero 16                             // seamless_drrs_min_refresh_rate
    d.Zero 16                             // pixel_overlap_count
    d.Zero 64                             // black_border
    d.U16 0                               // dual_lfp_port_sync_enable
    d.U16 0                               // gpu_dithering_for_banding_artifacts
    block 42 (d.ToArray())

/// Block 58: generic DTD (VBT 229+; i915 tries it before block 42).
let private genericDtd (panel: Edid.SinkSpec) =
    let t = panel.Timing
    let d = Buf()
    d.U16 28                              // gdtd_size = sizeof(generic_dtd_entry)
    for i in 0..15 do
        if i = PanelType then
            d.U32(uint32 t.ClockKHz)
            d.U16 t.HActive; d.U16(t.HTotal - t.HActive); d.U16 t.HFront; d.U16 t.HSync
            d.U16 t.VActive; d.U16(t.VTotal - t.VActive); d.U16 t.VFront; d.U16 t.VSync
            d.U16 t.WidthMm; d.U16 t.HeightMm
            d.U8((if t.VSyncPos then 0x40 else 0) ||| (if t.HSyncPos then 0x80 else 0))
            d.Zero 3
        else d.Zero 28
    block 58 (d.ToArray())

/// Block 43: LFP backlight: PWM on the display (PCH) controller.
let private lfpBacklight () =
    let d = Buf()
    d.U8 6                                // entry_size
    for i in 0..15 do
        if i = PanelType then
            d.U8 2                        // type PWM (BDB_BACKLIGHT_TYPE_PWM), active high
            d.U16(int PwmHz)
            d.U8 0; d.U8 0; d.U8 0
        else d.Zero 6
    d.Zero 16                             // level[] (162-233)
    for i in 0..15 do                     // backlight_control: type DISPLAY_DDI (2), controller
        d.U8(if i = PanelType then 2 ||| (BlcController <<< 4) else 0)
    for i in 0..15 do d.U16(if i = PanelType then 255 else 0); d.U16 0     // brightness_level
    for _ in 0..15 do d.U16 0; d.U16 0    // brightness_min_level
    for i in 0..15 do d.U8(if i = PanelType then 8 else 0)                // precision bits
    for i in 0..15 do d.U16(if i = PanelType then 3000 else 0)            // hdr_dpcd_refresh_timeout
    block 43 (d.ToArray())

/// Block 44: LFP power features: no PSR, DRRS, VRR, HOBL for this panel.
let private lfpPower () = block 44 (Array.zeroCreate 78)

/// The VBT ($VBT header + BDB).
let build (desc: Platform.PlatformDesc) (panel: Edid.SinkSpec) (ext: Edid.SinkSpec option) (at: ExtAttach) : byte[] =
    let bdbHeaderSize = 22
    let before = Array.concat [ generalFeatures (); generalDefinitions desc panel.MaxLanes ext at; driverFeatures ()
                                edp panel; lfpOptions () ]
    let ptrsLen = (lfpDataPtrs 0).Length
    // Block 42's data begins after its own 3-byte header, behind block 41.
    let dataOff = bdbHeaderSize + before.Length + ptrsLen + 3
    let blocks =
        Array.concat [ before; lfpDataPtrs dataOff; lfpData panel; lfpBacklight (); lfpPower (); genericDtd panel ]
    let bdb = Buf()
    bdb.Bytes(Encoding.ASCII.GetBytes "BIOS_DATA_BLOCK ")
    bdb.U16 BdbVersion
    bdb.U16 bdbHeaderSize
    bdb.U16(bdbHeaderSize + blocks.Length)
    bdb.Bytes blocks
    let bdbBytes = bdb.ToArray()
    let vbt = Buf()
    vbt.Bytes(Encoding.ASCII.GetBytes desc.VbtSignature)
    vbt.U16 251                           // VBT version
    vbt.U16 0x30                          // header_size
    vbt.U16(0x30 + bdbBytes.Length)       // vbt_size
    vbt.U8 0                              // checksum (patched below)
    vbt.U8 0
    vbt.U32 0x30u                         // bdb_offset
    vbt.Zero 16                           // aim_offset[4]
    vbt.Bytes bdbBytes
    let a = vbt.ToArray()
    let sum = a |> Array.sumBy int
    a.[0x1A] <- byte ((256 - (sum &&& 0xFF)) &&& 0xFF)
    a

// ---------------------------------------------------------------- OpRegion

let OpRegionSize = 8192

/// The 8 KiB IGD OpRegion (version 2.1): header, mailbox 1 (public ACPI),
/// 3 (ASLE), 4 (VBT at 0x400) and 5 (ASLE ext, the panel EDID).  No SWSCI.
let opRegion (desc: Platform.PlatformDesc) (panel: Edid.SinkSpec) (ext: Edid.SinkSpec option) (at: ExtAttach) : byte[] =
    let r = Array.zeroCreate<byte> OpRegionSize
    let put (off: int) (bytes: byte[]) = Buffer.BlockCopy(bytes, 0, r, off, bytes.Length)
    let u32 (off: int) (v: uint32) = put off (BitConverter.GetBytes v)
    put 0 (Encoding.ASCII.GetBytes "IntelGraphicsMem")
    u32 0x10 8u                           // size in KiB
    r.[0x14] <- 0uy; r.[0x15] <- 0uy; r.[0x16] <- 1uy; r.[0x17] <- 2uy   // over: 2.1.0
    put 0x18 (Encoding.ASCII.GetBytes desc.BiosName)
    put 0x38 (Encoding.ASCII.GetBytes "fsc GOP 1.0")
    u32 0x58 0x15u                        // mboxes: ACPI | ASLE | ASLE_EXT
    // Mailbox 1 (0x100): CLID (0x1AC) = lid open, CDCK = undocked.
    u32 0x1AC 1u
    // Mailbox 3 (0x300): ASLE.  BCLM (backlight level map, 0x31C) 11 steps
    // 0..100% as BIOSes fill it: (percent << 8) | duty 0..255.
    for i in 0..10 do
        let pct = i * 10
        let v = uint16 ((pct <<< 8) ||| (pct * 255 / 100))
        put (0x31C + 2 * i) (BitConverter.GetBytes v)
    // PFMB (0x3A2): PWM frequency / min brightness not provided.
    // Mailbox 4 (0x400): the VBT (fits in the 6 KiB mailbox).
    let vbt = build desc panel ext at
    if vbt.Length > 0x1800 then failwith "VBT too big for OpRegion mailbox 4"
    put 0x400 vbt
    // Mailbox 5 (0x1C00): ASLE ext: PHED = number of valid 128-byte EDID
    // blocks, BDDC = the panel EDID (eDP panels have no extension).
    let edid = panel.Edid.[0 .. min 255 (panel.Edid.Length - 1)]
    u32 0x1C00 (uint32 (min 2 (edid.Length / 128)))
    put 0x1C04 edid
    r
