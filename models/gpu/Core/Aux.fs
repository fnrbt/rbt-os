/// Virtual eDP sink: DP AUX channel, DPCD (with a writable shadow and link
/// training status), and EDID over I2C-over-AUX.
module FakeGpu.Aux

open System.Collections.Generic
open FakeGpu.Regs

let private auxControls = HashSet(I915_DP_AUX_CTL_REGS |> List.map fst)
/// AUX B (0x64110) exists only with a DDI B (ADL-P, TGL; ADL-S has none),
/// AUX H / I (0x64710 / 0x64810) only with ports H / I (TGL TC5 / TC6).
let isAuxCtl (g: Gpu) (reg: int) =
    if g.Desc.DisplayVer = 14 then Pica.isXelpdpAuxCtl reg
    else
        match reg with
        | 0x64110 | 0x64710 | 0x64810 -> Platform.hasPort g.Desc ((reg - 0x64010) / 0x100)
        | _ -> auxControls.Contains reg

/// DPCD registers the source may write (and read back).
let private writable (a: int) =
    (a >= 0x100 && a <= 0x1FF) || a = DP_SET_POWER || (a >= 0x700 && a <= 0x7FF && a <> DP_EDP_DPCD_REV)

let private dpcdByte (g: Gpu) (k: DpSink) (a: int) =
    if Mst.isSideband a then Mst.sidebandRead k a else
    match (match Mst.dpcdRead k a with
           | Some v -> Some v
           | None -> match Dsc.capByte k a with Some v -> Some v | None -> Link.capByte k a) with
    | Some v -> v
    | None ->
    match a with
    | 0x201 -> k.Link.DevIrq                                  // DEVICE_SERVICE_IRQ_VECTOR
    | 0x2002 -> 0x01uy                                        // SINK_COUNT_ESI
    | 0x2003 -> k.Link.DevIrq                                 // DEVICE_SERVICE_IRQ_VECTOR_ESI0
    | 0x2005 -> k.Link.LinkIrq                                // LINK_SERVICE_IRQ_VECTOR_ESI0
    | a when a >= 0x202 && a <= 0x207 ->
        if a = 0x202 then Link.evaluate g k
        let v = Link.statusByte k a
        if a = 0x204 then k.Link.StatusUpdated <- false        // cleared once read
        v
    | a when a >= 0x200C && a <= 0x200F ->                    // LANE status ESI copies
        Link.evaluate g k
        Link.statusByte k (a - 0x200C + 0x202)
    | a when Hdcp.isDpcd a && not k.IsEdp -> Hdcp.dpcdRead g k a   // HDCP 1.3 receiver (DP)
    | a when a = Dsc.FEC_STATUS && k.Knobs.Dsc && not k.IsEdp -> Dsc.fecStatusRead g k
    | a when a = DP_EDP_DPCD_REV ->                          // eDP 1.1; a DSC panel is eDP 1.4 (i915 reads eDP DSC caps from 1.4 on)
        if not k.IsEdp then 0uy elif k.Knobs.Dsc then 0x03uy else 0x01uy
    | a when (k.DpcdHook a).IsSome -> (k.DpcdHook a).Value   // PSR / ALPM sink registers (Psr.fs)
    | a when a = DP_SET_POWER && k.Dpcd.[a] = 0uy -> 0x01uy  // D0 until told otherwise
    | a when a < k.Dpcd.Length && writable a -> k.Dpcd.[a]
    | _ -> 0uy

let private dpcdWrite (g: Gpu) (k: DpSink) (address: int) (payload: byte[]) =
  if Mst.isSideband address then Mst.sidebandWrite g k address payload
  else
    for i in 0 .. payload.Length - 1 do
        let a = address + i
        if a = 0x201 || a = 0x2003 then k.Link.DevIrq <- k.Link.DevIrq &&& ~~~payload.[i]    // W1C
        elif a = 0x2005 then k.Link.LinkIrq <- k.Link.LinkIrq &&& ~~~payload.[i]
        elif Hdcp.isDpcd a && not k.IsEdp then Hdcp.dpcdWrite g k a payload.[i]
        elif a = Dsc.FEC_STATUS && not k.IsEdp then Dsc.fecStatusWrite k payload.[i]          // W1C
        elif a < k.Dpcd.Length && writable a then
            k.Dpcd.[a] <- payload.[i]
            Link.onDpcdWrite g k a payload.[i]
    if not k.IsEdp then
        Mst.dpcdWrite g k address payload
        if address <= 0x2003 && address + payload.Length > 0x2003 || address <= 0x201 && address + payload.Length > 0x201 then
            Mst.onIrqAck g k

let private i2cWrite (k: DpSink) (address: int) (payload: byte[]) =
    if address = 0x30 && payload.Length > 0 then k.EdidSegment <- int payload.[0]
    elif address = 0x50 && payload.Length > 0 then k.EdidOffset <- int payload.[payload.Length - 1]

let private i2cRead (k: DpSink) (address: int) (size: int) =
    if address <> 0x50 then Array.zeroCreate size
    else
        let edid = k.Spec.Edid
        let start = k.EdidSegment * 256 + k.EdidOffset
        let n = edid.Length
        let data = Array.init size (fun i -> edid.[(start + i) % n])
        k.EdidOffset <- (k.EdidOffset + size) &&& 0xFF
        data

/// The sink answering on an AUX channel.
let sinkFor (g: Gpu) (ctlOff: int) =
    match g.Ext with
    | Some ext when ctlOff = g.ExtAuxCtl -> ext
    | _ -> g.Edp

/// Sink reply to one AUX request (reply byte + data, at most 17 bytes).
let responseFromG (g: Gpu) (k: DpSink) (tx: byte[]) : byte[] =
    if tx.Length < 3 then [| 0uy |]
    else
        let request = int tx.[0] >>> 4
        let requestBase = request &&& ~~~DP_AUX_I2C_MOT
        let address = ((int tx.[0] &&& 0x0F) <<< 16) ||| (int tx.[1] <<< 8) ||| int tx.[2]
        let size = if tx.Length >= 4 then min 16 (int tx.[3] + 1) else 0
        let payload = if tx.Length > 4 then tx.[4 .. min (tx.Length - 1) (4 + size - 1)] else [||]
        if request = DP_AUX_NATIVE_READ then Array.append [| 0uy |] (Array.init size (fun i -> dpcdByte g k (address + i)))
        elif request = DP_AUX_NATIVE_WRITE then
            dpcdWrite g k address payload
            [| 0uy |]
        elif requestBase = DP_AUX_I2C_READ || requestBase = DP_AUX_I2C_WRITE || requestBase = DP_AUX_I2C_WRITE_STATUS_UPDATE then
            let rx =
                if tx.Length < 4 then [| 0uy |]       // address-only transaction
                elif requestBase = DP_AUX_I2C_READ then Array.append [| 0uy |] (i2cRead k address size)
                else
                    i2cWrite k address payload
                    [| 0uy |]
            // E-DDC's segment pointer survives repeated starts, not a STOP.
            // Linux omits the segment write when probing EDID blocks 0 and 1.
            if request &&& DP_AUX_I2C_MOT = 0 then k.EdidSegment <- 0
            rx
        else [| 0uy |]

/// Reply of the eDP sink (AUX A).
let response (g: Gpu) (tx: byte[]) : byte[] = responseFromG g g.Edp tx

let private readTx (g: Gpu) (dataOff: int) (count: int) =
    let raw = ResizeArray<byte>()
    for index in 0..4 do
        let v = g.U32(dataOff + index * 4)
        raw.AddRange [| byte (v >>> 24); byte (v >>> 16); byte (v >>> 8); byte v |]
    raw.GetRange(0, min count raw.Count).ToArray()

let private writeRx (g: Gpu) (dataOff: int) (data: byte[]) =
    let padded = Array.append data (Array.zeroCreate (max 0 (20 - data.Length)))
    for index in 0..4 do g.Put(dataOff + index * 4, Bytes.u32be padded (index * 4))

let private statusBits = DP_AUX_CH_CTL_DONE ||| DP_AUX_CH_CTL_TIME_OUT_ERROR ||| DP_AUX_CH_CTL_RECEIVE_ERROR

/// DP_AUX_CH_CTL write.  DONE / TIME_OUT_ERROR / RECEIVE_ERROR are W1C; the
/// other fields are R/W.  SEND_BUSY starts a transaction that completes
/// instantly: reply in DATA1..5, its length in MESSAGE_SIZE, DONE set.
let write (g: Gpu) (ctlOff: int) (old: uint32) (v: uint32) =
    let dataOff = ctlOff + 4
    let pica = Pica.isAuxCtl ctlOff
    let kept = old &&& statusBits &&& ~~~v
    let noSink =
        match g.Ext with
        | Some k when ctlOff = g.ExtAuxCtl ->
            k.Spec.Kind = "hdmi" || not k.Connected
            || (g.ExtTc > 0 && v &&& DP_AUX_CH_CTL_SEND_BUSY <> 0u && not (Tc.auxReachable g ctlOff v))
        | _ -> pica // No TC sink wired: never answer from the embedded panel.
    if v &&& DP_AUX_CH_CTL_SEND_BUSY <> 0u && noSink then
        // No AUX responder on HDMI or a disconnected Type-C port.
        let fields = v &&& ~~~(DP_AUX_CH_CTL_SEND_BUSY ||| statusBits ||| DP_AUX_CH_CTL_MESSAGE_SIZE_MASK)
        g.Put(ctlOff, fields ||| kept ||| DP_AUX_CH_CTL_DONE ||| DP_AUX_CH_CTL_TIME_OUT_ERROR)
    elif v &&& DP_AUX_CH_CTL_SEND_BUSY <> 0u then
        // An eDP panel's TCON answers AUX only with panel VDD up
        // (intel_dp_aux_xfer takes pps VDD first; intel_pps_vdd_on_unlocked).
        if g.Desc.Laptop && g.Opts.HwLint && ctlOff = 0x64010 && not (Panel.panelVddOn g 0) then
            Lint.report g "edp_aux_panel_unpowered" ctlOff
                ("eDP AUX transaction with panel VDD off (PP_STATUS 0x" + (g.U32 0xC7200).ToString("x8")
                 + ", PP_CONTROL 0x" + (g.U32 0xC7204).ToString("x8") + ")")
        let sendLen = int ((v &&& DP_AUX_CH_CTL_MESSAGE_SIZE_MASK) >>> DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT)
        let tx = readTx g dataOff sendLen
        // AKSV_SELECT: the hardware sends the key-loaded Aksv in place of the
        // (zero) data bytes software wrote (intel_dp_aux_aksv_select).
        let tx =
            if v &&& (1u <<< 15) <> 0u && tx.Length > 4 then
                let aksv = Hdcp.aksvBytes g
                Array.mapi (fun i b -> if i >= 4 && i - 4 < aksv.Length then aksv.[i - 4] else b) tx
            else tx
        let rx = responseFromG g (sinkFor g ctlOff) tx
        let rx = if rx.Length > 20 then rx.[0..19] else rx
        writeRx g dataOff rx
        let fields = v &&& ~~~(DP_AUX_CH_CTL_SEND_BUSY ||| statusBits ||| DP_AUX_CH_CTL_MESSAGE_SIZE_MASK)
        g.Put(ctlOff, fields ||| kept ||| DP_AUX_CH_CTL_DONE
                      ||| ((uint32 rx.Length <<< DP_AUX_CH_CTL_MESSAGE_SIZE_SHIFT) &&& DP_AUX_CH_CTL_MESSAGE_SIZE_MASK))
    else
        g.Put(ctlOff, (v &&& ~~~(DP_AUX_CH_CTL_SEND_BUSY ||| statusBits)) ||| kept)
    if pica && v &&& DP_AUX_CH_CTL_SEND_BUSY <> 0u && v &&& (1u <<< 29) <> 0u then
        Pica.auxDone g ctlOff
