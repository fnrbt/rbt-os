/// The Type-C subsystem (TCSS) of display 12/13 parts as i915 sees it
/// (intel_tc.c, intel_dkl_phy.c, Linux v7.0), for N Type-C ports
/// (Platform.tcCount: ADL-P TC1..TC4 = ports D..G, TGL TC1..TC6 = D..I):
///
/// - each port has a Dekel (DKL) PHY behind a 4 KiB MMIO window at
///   0x168000 + 0x1000 * tc whose bank is picked by HIP_INDEX_REG (one byte
///   per port, REG0 for TC1..4, REG1 for TC5/6);
/// - the modular FIAs (FIAn serves TC(2n-1)/TC(2n)) report the lane and pin
///   assignment the IOM firmware negotiated for DP-alt mode, the TC/TBT live
///   state and DP_PHY_MODE_STATUS_COMPLETED;
/// - legacy ports report hot-plug in SDEISR, DP-alt / TBT in the north
///   GEN11_DE_HPD_ISR (and, on ADL-P, TCSS_DDI_STATUS);
/// - two PHY flavours (Platform.TcFlavor):
///   * ADL-P (adlp_tc_phy_ops): TCSS_DDI_STATUS holds IOM ready + live
///     status; display owns the PHY through DDI_BUF_CTL bit 6
///     (DDI_BUF_CTL_TC_PHY_OWNERSHIP); TC-cold is blocked by any AUX
///     USBC/TBT power well;
///   * TGL (tgl_tc_phy_ops): no TCSS_DDI_STATUS; display owns the PHY
///     through the FIA (PORT_TX_DFLEXDPCSSS DP_PHY_MODE_STATUS_NOT_SAFE);
///     TC-cold is blocked by a pcode request (TGL_PCODE_TCCOLD, i915's
///     TC_cold_off power well);
/// - TC-cold: unless blocked, the TCSS is power gated: FIA and DKL registers
///   read all-ones and writes are dropped.
///
/// The external sink may sit on one TC port in DP-alt (4 or 2 lanes), legacy
/// (native connector wired to the PHY) or Thunderbolt-tunnel mode.
///
/// Runtime hot-plug (ctl channel, Control.fs / Hpd.fs): with the cable out a
/// DP-alt / TBT port reports nothing live (TCSS_DDI_STATUS live bits, FIA
/// DFLEXDPSP TC/TBT live state and DP lane assignment, DFLEXPA1 pin
/// assignment, DFLEXDPPMS all clear) while the IOM stays READY; a legacy
/// port is a fixed connector whose FIA setup is static.  The cable can move
/// to another Type-C port ("plug port=tcN [tc-mode=dp-alt|dp-alt:2|tbt]").
module FakeGpu.Tc

open FakeGpu.Regs

let DKL_BASE = 0x168000
let HIP_INDEX_REG0 = 0x1010A0
let HIP_INDEX_REG1 = 0x1010A4
let FIA_BASES = [| 0x163000; 0x16E000; 0x16F000 |]
let DFLEXPA1 = 0x880
let DFLEXDPPMS = 0x890
let DFLEXDPCSSS = 0x894
let DFLEXDPSP = 0x8A0
let DFLEXDPMLE1 = 0x8C0
let TCSS_DDI_STATUS (tc: int) = 0x161500 + 4 * tc     // tc 0-based
let DDI_BUF_CTL (tc: int) = 0x64300 + 0x100 * tc      // PORT_TC1 = PORT_D
let TC_PHY_OWNERSHIP = 1u <<< 6
/// TGL_PCODE_TCCOLD: block (data 0) / unblock (data bit 0) TC-cold.
let PCODE_TCCOLD = 0x26u
let DP_AUX_CH_CTL_TBT_IO = 1u <<< 11
/// DKL_CMN_UC_DW_27 (bank 2, 0x36C): UC_HEALTH, polled after the AUX USBC
/// power well comes up (icl_tc_phy_aux_power_well_enable).
let private UC_DW27_BANK, UC_DW27_OFF, UC_HEALTH = 2, 0x36C, 1u <<< 15

let private dklKey (tc: int) (bank: int) (off: int) = (tc <<< 16) ||| (bank <<< 12) ||| off

let private h32 (v: uint32) = "0x" + v.ToString("x8")
let private hreg (r: int) = "0x" + r.ToString("x6")

let private tgl (g: Gpu) = g.Desc.TcFlavor = Platform.TcTgl
/// Number of Type-C ports.
let count (g: Gpu) = Platform.tcCount g.Desc

/// TCSS out of TC-cold.  ADL-P: some AUX USBCn (idx 3..) or TBTn (idx 9..)
/// power well is up (ICL_PWR_WELL_CTL_AUX state bits).  TGL: pcode was
/// asked to block TC-cold.
let awake (g: Gpu) =
    if tgl g then g.TcColdBlocked
    else
        let st = g.U32 0x45444
        let on idx = st &&& (1u <<< (2 * idx)) <> 0u
        Seq.exists (fun tc -> on (3 + tc) || on (9 + tc)) (seq { 0 .. count g - 1 })

/// pcode TGL_PCODE_TCCOLD request (Display.fs): `block` = data bit 0 clear.
/// The answer (data 0, EXIT_FAILED clear) is always success.
let coldRequest (g: Gpu) (block: bool) =
    if block <> g.TcColdBlocked then
        g.Log("[vfio-fakegpu] i915 tc-cold " + (if block then "blocked" else "unblocked") + " (pcode)")
    g.TcColdBlocked <- block

/// The mode the external sink's port on TC port `tc` (0-based) is wired /
/// cabled for, plugged in or not.
let private extAttached (g: Gpu) (tc: int) =
    if g.Ext.IsSome && g.ExtTc = tc + 1 then Some g.Opts.TcMode else None

/// What TC port `tc` sees live: the sink's mode while its cable is in.
let private extMode (g: Gpu) (tc: int) =
    match g.Ext with
    | Some k when k.Connected && g.ExtTc = tc + 1 -> Some g.Opts.TcMode
    | _ -> None

/// IOM configuration of the port: DP-alt / TBT as negotiated over a plugged
/// cable; legacy statically (native connector).
let private iomMode (g: Gpu) (tc: int) =
    match extAttached g tc with
    | Some "legacy" -> Some "legacy"
    | _ -> extMode g tc

/// FIAs present: one per two Type-C ports.
let private fias (g: Gpu) = (count g + 1) / 2

let private isFia (g: Gpu) (reg: int) =
    FIA_BASES |> Array.truncate (fias g)
    |> Array.exists (fun b -> reg >= b && reg < b + 0x1000
                              && (let o = reg - b in o = DFLEXPA1 || o = DFLEXDPPMS || o = DFLEXDPCSSS || o = DFLEXDPSP || o = DFLEXDPMLE1))

/// ADL-P TCSS_DDI_STATUS(tc) (none on TGL).
let private isDdiStatus (g: Gpu) (reg: int) =
    not (tgl g) && reg >= 0x161500 && reg < 0x161500 + 4 * count g

/// Registers this module serves (platforms with Type-C ports).
let owns (g: Gpu) (reg: int) =
    (reg >= DKL_BASE && reg < DKL_BASE + 0x1000 * count g)
    || reg = HIP_INDEX_REG0 || reg = HIP_INDEX_REG1
    || isDdiStatus g reg
    || isFia g reg

let private bankOf (g: Gpu) (tc: int) =
    int ((g.U32(if tc < 4 then HIP_INDEX_REG0 else HIP_INDEX_REG1) >>> (8 * (tc % 4))) &&& 0xFu)

let private coldAccess (g: Gpu) (reg: int) (what: string) =
    let why = if tgl g then "TC-cold not blocked through pcode" else "no AUX USBC/TBT power well up"
    Lint.report g "tc_cold_access" reg
        (what + " " + hreg reg + " while the TCSS is in TC-cold (" + why + "): reads 0xffffffff, writes dropped")

/// Lane assignment (DP_LANE_ASSIGNMENT, PHY lanes 0..3) and pin assignment
/// the IOM gives the port: DP-alt 4 lanes = pin C, 2 lanes = pin D.
let private lanesOf (g: Gpu) (tc: int) =
    match iomMode g tc with
    | Some "dp-alt" -> (if g.Opts.TcLanes = 2 then 0x3u else 0xFu), (if g.Opts.TcLanes = 2 then 4u else 3u)
    | Some "legacy" -> 0xFu, 0u
    | _ -> 0u, 0u

let private logOwnership (g: Gpu) (tc: int) (display: bool) =
    g.Log("[vfio-fakegpu] i915 tc" + string (tc + 1) + " phy ownership="
          + (if display then "display" else "released")
          + " mode=" + defaultArg (extAttached g tc) "none"
          + (match g.Ext with
             | Some k when not k.Connected && extAttached g tc <> None -> " (unplugged)"
             | _ -> ""))

/// Does display own TC port `tc`'s PHY?  `ddiBuf` = the DDI_BUF_CTL value
/// being written (ADL-P keeps ownership there; TGL in the FIA).
let private displayOwns (g: Gpu) (tc: int) (ddiBuf: uint32) =
    if tgl g then g.U32(FIA_BASES.[tc / 2] + DFLEXDPCSSS) &&& (1u <<< (tc % 2)) <> 0u
    else ddiBuf &&& TC_PHY_OWNERSHIP <> 0u

let private fiaRead (g: Gpu) (b: int) (o: int) =
    let fia = Array.findIndex ((=) b) FIA_BASES
    let ports = [ 0; 1 ] |> List.map (fun idx -> idx, fia * 2 + idx) |> List.filter (fun (_, tc) -> tc < count g)
    match o with
    | o when o = DFLEXDPSP ->
        ports |> List.fold (fun acc (idx, tc) ->
            let lanes, _ = lanesOf g tc
            let live =
                match extMode g tc with
                | Some "dp-alt" -> 1u <<< (idx * 8 + 5)        // TC_LIVE_STATE_TC
                | Some "tbt" -> 1u <<< (idx * 8 + 6)           // TC_LIVE_STATE_TBT
                | _ -> 0u
            acc ||| live ||| (lanes <<< (idx * 8))) (1u <<< 4)  // MODULAR_FIA_MASK
    | o when o = DFLEXPA1 ->
        ports |> List.fold (fun acc (idx, tc) -> acc ||| (snd (lanesOf g tc) <<< (idx * 4))) 0u
    | o when o = DFLEXDPPMS ->
        // DP_PHY_MODE_STATUS_COMPLETED: IOM finished the DP-alt / legacy setup.
        ports |> List.fold (fun acc (idx, tc) ->
            match iomMode g tc with
            | Some "dp-alt" | Some "legacy" -> acc ||| (1u <<< idx)
            | _ -> acc) 0u
    | _ -> g.U32(b + o)

/// MMIO read of a TCSS register.
let read (g: Gpu) (reg: int) : uint32 =
    if reg = HIP_INDEX_REG0 || reg = HIP_INDEX_REG1 then g.U32 reg
    elif isDdiStatus g reg then
        // TCSS_DDI_STATUS: the IOM is up (READY) whatever is connected
        // (adlp_tc_phy_is_ready); HPD live status for DP-alt / TBT.
        let tc = (reg - 0x161500) / 4
        let live =
            match extMode g tc with
            | Some "dp-alt" -> 1u
            | Some "tbt" -> 2u
            | _ -> 0u
        (1u <<< 2) ||| live
    elif not (awake g) then
        coldAccess g reg "read"
        0xFFFFFFFFu
    elif reg >= DKL_BASE && reg < DKL_BASE + 0x1000 * count g then
        let tc = (reg - DKL_BASE) / 0x1000
        let off = reg &&& 0xFFF
        let bank = bankOf g tc
        let v = match g.Dkl.TryGetValue(dklKey tc bank off) with | true, v -> v | _ -> 0u
        if bank = UC_DW27_BANK && off = UC_DW27_OFF then v ||| UC_HEALTH else v
    else
        let b = FIA_BASES |> Array.find (fun b -> reg >= b && reg < b + 0x1000)
        fiaRead g b (reg - b)

/// MMIO write of a TCSS register.
let write (g: Gpu) (reg: int) (v: uint32) =
    if reg = HIP_INDEX_REG0 || reg = HIP_INDEX_REG1 then g.Put(reg, v)
    elif isDdiStatus g reg then ()                           // read-only status
    elif not (awake g) then coldAccess g reg ("write " + h32 v + " to")
    elif reg >= DKL_BASE && reg < DKL_BASE + 0x1000 * count g then
        let tc = (reg - DKL_BASE) / 0x1000
        g.Dkl.[dklKey tc (bankOf g tc) (reg &&& 0xFFF)] <- v
    else
        let b = FIA_BASES |> Array.find (fun b -> reg >= b && reg < b + 0x1000)
        let o = reg - b
        if o = DFLEXDPMLE1 then
            // DFLEXDPMLE1_DPMLETC(idx): the main-link lanes display drives;
            // they must be lanes the IOM assigned to DP (intel_tc_port_set_fia_lane_count
            // picks them from the port's max lane count).
            let fia = Array.findIndex ((=) b) FIA_BASES
            for idx in 0 .. (min 2 (count g - fia * 2)) - 1 do
                let tc = fia * 2 + idx
                let mle = (v >>> (4 * idx)) &&& 0xFu
                match extMode g tc with
                | Some "dp-alt" when mle &&& ~~~(fst (lanesOf g tc)) <> 0u ->
                    Lint.report g "tc_fia_lane_unassigned" reg
                        ("DFLEXDPMLE1 " + h32 v + ": TC" + string (tc + 1) + " main-link lanes 0x" + mle.ToString("x")
                         + " outside the DP-alt lane assignment 0x" + (fst (lanesOf g tc)).ToString("x"))
                | _ -> ()
            g.Put(reg, v)
        elif o = DFLEXDPCSSS then
            // TGL: DP_PHY_MODE_STATUS_NOT_SAFE(idx) = display owns the PHY.
            if tgl g then
                let fia = Array.findIndex ((=) b) FIA_BASES
                let old = g.U32 reg
                for idx in 0 .. (min 2 (count g - fia * 2)) - 1 do
                    if (old ^^^ v) &&& (1u <<< idx) <> 0u then logOwnership g (fia * 2 + idx) (v &&& (1u <<< idx) <> 0u)
            g.Put(reg, v)
        else ()                                                // DFLEXDPSP / PA1 / PPMS: read-only

/// DDI_BUF_CTL write on a TC port (`v` = value about to be stored): log PHY
/// ownership changes and check the enable against the port's mode.
let ddiBufWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    let tc = (reg - 0x64300) / 0x100
    if tc >= 0 && tc < count g && (reg - 0x64300) % 0x100 = 0 then
        if not (tgl g) && (old ^^^ v) &&& TC_PHY_OWNERSHIP <> 0u then
            logOwnership g tc (v &&& TC_PHY_OWNERSHIP <> 0u)
        let owned = displayOwns g tc v
        if v &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u && old &&& I915_DDI_BUF_CTL_ENABLE_BIT = 0u then
            match extAttached g tc with
            | _ when g.Ext.IsSome && extMode g tc = None && extAttached g tc <> Some "legacy" -> ()
                // A hot-plug race (cable pulled, i915 not yet told): harmless.
            | Some "tbt" when owned ->
                // TBT-alt: the PHY belongs to the TBT subsystem.
                Lint.report g "tc_phy_owned_in_tbt" reg $"DDI_BUF_CTL TC{tc + 1} {h32 v}: enabled with PHY ownership in TBT-alt mode"
            | Some m when m <> "tbt" && not owned ->
                // DP-alt / legacy: display must own the PHY (adlp/icl_tc_phy_connect).
                Lint.report g "tc_phy_not_owned" reg $"DDI_BUF_CTL TC{tc + 1} {h32 v}: enabled in {m} mode without PHY ownership"
            | None ->
                Lint.report g "tc_port_disconnected" reg $"DDI_BUF_CTL TC{tc + 1} {h32 v}: enabled with nothing connected"
            | _ -> ()

/// Can an AUX transaction on the external TC port reach the sink?  DP-alt /
/// legacy AUX runs over the PHY's AUX pins (AUX USBCn power well, TBT_IO
/// clear); a TBT tunnel needs the TBT AUX well and DP_AUX_CH_CTL_TBT_IO
/// (icl_tc_phy_aux_power_well_enable sets/clears it per well).
let auxReachable (g: Gpu) (ctlOff: int) (v: uint32) =
    let tc = g.ExtTc - 1
    let tbt = g.Opts.TcMode = "tbt"
    let idx = if tbt then 9 + tc else 3 + tc
    let wellOn = g.U32 0x45444 &&& (1u <<< (2 * idx)) <> 0u
    let ioOk = (v &&& DP_AUX_CH_CTL_TBT_IO <> 0u) = tbt
    if not wellOn then
        Lint.report g "aux_power_well_off" ctlOff
            ($"AUX TC{tc + 1} transaction with AUX_" + (if tbt then "TBT" else "USBC") + string (tc + 1) + " powered down")
    elif not ioOk then
        Lint.report g "tc_aux_wrong_io" ctlOff
            ($"AUX TC{tc + 1} transaction with TBT_IO=" + (if tbt then "0" else "1") + " in " + g.Opts.TcMode + " mode")
    wellOn && ioOk

/// Firmware dump / seed of the DKL banks: "tcN:bB:0xOFF" -> value.
let dklName (key: int) =
    "tc" + string ((key >>> 16) + 1) + ":b" + string ((key >>> 12) &&& 0xF) + ":0x" + (key &&& 0xFFF).ToString("x3")
let dklKeyOf (name: string) =
    let parts = name.Split ':'
    let tc = int parts.[0].[2] - int '1'
    let bank = int (parts.[1].Substring 1)
    let off = System.Convert.ToInt32(parts.[2].Substring 2, 16)
    dklKey tc bank off

// ---------------------------------------------------------------------------
// ctl channel: addressing a Type-C port (Control.fs command syntax)
//
//   <cmd> port=tcN            the command addresses the sink on TC port N
//                             (or port=ddi-b); an error if it is elsewhere
//   plug port=tcN [tc-mode=M] the cable goes into TC port N; M = dp-alt
//   replug port=tcN [...]     (4 lanes, pin C), dp-alt:2 (pin D) or tbt
//                             (a Thunderbolt dock)
//
// Rules (what the machine allows): Type-C platforms only; the VBT is fixed at power-on,
// so the sink can move only to ports it lists as USB-C (every TC port the
// sink did not boot on in legacy mode) or back to DDI B if it booted there;
// a legacy port is a native connector (no move, no tc-mode); a plugged cable
// must be unplugged before it goes elsewhere (or use replug).

/// The `port=` / `tc-mode=` arguments of a ctl command.
type PortSel = { Port: string option; Mode: string option }

let noPortSel = { Port = None; Mode = None }

/// Split `port=` / `tc-mode=` off a command's words.
let takePortArgs (words: string list) =
    let arg (key: string) =
        words |> List.tryPick (fun w -> if w.StartsWith(key + "=") then Some(w.Substring(key.Length + 1).ToLowerInvariant()) else None)
    let rest = words |> List.filter (fun w -> not (w.StartsWith "port=" || w.StartsWith "tc-mode="))
    rest, { Port = arg "port" |> Option.map (fun p -> if p = "b" then "ddi-b" else p); Mode = arg "tc-mode" }

let private modeName (mode: string) (lanes: int) = if mode = "dp-alt" && lanes = 2 then "dp-alt:2" else mode

/// Where the external sink is: "tcN (mode)" or "ddi-b".
let describe (g: Gpu) =
    if g.ExtTc = 0 then g.Opts.ExtPort else g.Opts.ExtPort + " (" + modeName g.Opts.TcMode g.Opts.TcLanes + ")"

/// Port and mode a plug/replug with `sel` leads to.
let private target (g: Gpu) (sel: PortSel) =
    let port = defaultArg sel.Port g.Opts.ExtPort
    let mode, lanes =
        match sel.Mode with
        | Some "dp-alt" | Some "dp-alt:4" -> "dp-alt", 4
        | Some "dp-alt:2" -> "dp-alt", 2
        | Some "tbt" -> "tbt", 4
        | Some m -> failwith ("bad tc-mode " + m + " (dp-alt, dp-alt:2, tbt)")
        | None when port.StartsWith "tc" && g.ExtTc > 0 -> g.Opts.TcMode, g.Opts.TcLanes
        | None -> "dp-alt", 4
    port, mode, lanes

/// Validate `sel` for command `cmd` (raises with the reason).
let checkPortSel (g: Gpu) (cmd: string) (sel: PortSel) =
    match g.Ext with
    | Some k when sel.Port.IsSome || sel.Mode.IsSome ->
        if not g.Desc.HasTypeC then failwith "port= / tc-mode= address Type-C ports (--platform adl-p or tgl)"
        let n = count g
        let isTc (p: string) = p.Length = 3 && p.StartsWith "tc" && p.[2] >= '1' && int p.[2] - int '0' <= n
        match sel.Port with
        | Some p when not (p = "ddi-b" || isTc p) ->
            failwith ("unknown port " + p + " (tc1..tc" + string n + ", ddi-b)")
        | _ -> ()
        let cur = g.Opts.ExtPort
        if cmd = "plug" || cmd = "replug" then
            let port, mode, lanes = target g sel
            let moves = port <> cur || (port.StartsWith "tc" && (mode <> g.Opts.TcMode || lanes <> g.Opts.TcLanes))
            if moves then
                if g.Opts.TcMode = "legacy" && g.ExtTc > 0 then
                    failwith (cur + " is a legacy port (native connector): the sink cannot move or change mode")
                if port = "ddi-b" && sel.Mode.IsSome then failwith "tc-mode= applies to Type-C ports"
                if port = "ddi-b" && g.BootExtTc <> 0 then
                    failwith ("the VBT lists no DDI B connector (the sink booted on tc" + string g.BootExtTc + ")")
                if port.StartsWith "tc" && k.Spec.Kind <> "dp" then
                    failwith ("a " + k.Spec.Kind + " monitor cannot use a USB-C port")
                if cmd = "plug" && k.Connected then
                    failwith ("the cable is in " + describe g + ": unplug it first (or replug port=" + port + ")")
        else
            if sel.Mode.IsSome then failwith "tc-mode= applies to plug / replug"
            match sel.Port with
            | Some p when p <> cur -> failwith ("no sink on " + p + " (it is on " + cur + ")")
            | _ -> ()
    | _ -> ()

/// Move the (unplugged) sink's cable to the port/mode `sel` asks for; called
/// just before the plug.
let applyPortSel (g: Gpu) (sel: PortSel) =
    if sel.Port.IsSome || sel.Mode.IsSome then
        let port, mode, lanes = target g sel
        let mode, lanes = if port = "ddi-b" then g.Opts.TcMode, g.Opts.TcLanes else mode, lanes
        if port <> g.Opts.ExtPort || mode <> g.Opts.TcMode || lanes <> g.Opts.TcLanes then
            let from = describe g
            g.Opts <- { g.Opts with ExtPort = port; TcMode = mode; TcLanes = lanes }
            g.Log("[vfio-fakegpu] tc cable moved: " + from + " -> " + describe g)
