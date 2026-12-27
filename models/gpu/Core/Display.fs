/// Display/GT handshake registers: forcewake/reset acks, power wells, DBUF,
/// PCU mailbox, PLLs, DDI_BUF, DP_TP, PPS.  Each handler receives a full
/// dword write (`old` = value before, `v` = value written) and stores the
/// resulting register value itself.
module FakeGpu.Display

open System.Collections.Generic
open FakeGpu.Regs

let private forcewakeGen9 = dict I915_FORCEWAKE_REQ_ACK_GEN9
let private forcewakeGen12 = dict I915_FORCEWAKE_REQ_ACK
let private forcewakeMtl = dict I915_FORCEWAKE_REQ_ACK_MTL
let private resetGen9 = HashSet I915_RESET_CTL_REGS_GEN9
let private resetGen12 = HashSet I915_RESET_CTL_REGS
let private resetMtl = HashSet I915_RESET_CTL_REGS_MTL
let private wellFamily =
    dict [ for fam in I915_POWER_WELL_FAMILIES do for r in fam -> r, fam ]
let private dbufRegs = HashSet I915_DBUF_CTL_REGS
let private pllRegs = HashSet I915_PLL_LOCK_REGS
let private adlpDbuf = HashSet I915_ADLP_DBUF_CTL_EXTRA
let private ddiBufRegs = HashSet I915_DDI_BUF_CTL_REGS
let private dpTp = dict I915_DP_TP_PAIRS
let private pps = dict I915_PP_PAIRS

/// Masked-write (upper 16 bits select) forcewake request -> ack register.
let private forcewake (g: Gpu) (reg: int) (ackOff: int) (v: uint32) =
    let mask = (v >>> 16) &&& 0xFFFFu
    let bits = v &&& 0xFFFFu
    let old = match g.ForcewakeAck.TryGetValue ackOff with | true, a -> a | _ -> 0u
    let nv = (old &&& ~~~mask) ||| (bits &&& mask)
    g.ForcewakeAck.[ackOff] <- nv
    g.Put(reg, v)
    if int64 ackOff + 4L <= g.Bar0Len then g.Put(ackOff, nv)

/// Engine RESET_CTL: masked write; REQUEST_RESET (bit0) acks READY_TO_RESET (bit1).
let private resetCtl (g: Gpu) (reg: int) (v: uint32) =
    let mask = (v >>> 16) &&& 0xFFFFu
    let bits = v &&& 0xFFFFu
    let old = match g.ResetCtl.TryGetValue reg with | true, x -> x | _ -> 0u
    let mutable nv = (old &&& ~~~mask) ||| (bits &&& mask)
    if mask &&& 1u <> 0u then
        if bits &&& 1u <> 0u then nv <- (nv &&& ~~~1u) ||| 2u
        else nv <- nv &&& ~~~(1u ||| 2u)
    g.ResetCtl.[reg] <- nv
    g.Put(reg, nv)

/// Power wells: request bits are odd (2i+1), state bits even (2i).  A well is
/// powered when any of the BIOS/DRIVER/KVMR/DEBUG copies requests it; the
/// state is visible in every copy.
let private powerWell (g: Gpu) (reg: int) (v: uint32) =
    let fam = wellFamily.[reg]
    g.Put(reg, v &&& 0xAAAAAAAAu)
    let req = fam |> List.fold (fun acc r -> acc ||| (g.U32 r &&& 0xAAAAAAAAu)) 0u
    let state = req >>> 1
    for r in fam do g.Put(r, (g.U32 r &&& 0xAAAAAAAAu) ||| state)

let private dbuf (g: Gpu) (reg: int) (v: uint32) =
    let v = if v &&& I915_DBUF_CTL_REQUEST <> 0u then v ||| I915_DBUF_CTL_STATE else v &&& ~~~I915_DBUF_CTL_STATE
    g.Put(reg, v)

let private pcu (g: Gpu) (v: uint32) =
    if v &&& I915_PCU_READY <> 0u then
        // The memory/SAGV commands (0x06/0x0D/0x0E/0x21/0x23) are answered before this
        // by PowerMgmt.write; TGL_PCODE_TCCOLD blocks / unblocks TC-cold
        // (data 0 = block; the answer, data 0 with EXIT_FAILED clear, is
        // success); any other command just completes.
        if g.Desc.TcFlavor = Platform.TcTgl && v &&& 0xFFu = Tc.PCODE_TCCOLD then
            let block = g.U32 I915_PCU_DATA &&& 1u = 0u
            Tc.coldRequest g block
            if block then g.Put(I915_PCU_DATA, 0u)
        g.Put(I915_PCU_MAILBOX, v &&& ~~~(I915_PCU_READY ||| I915_PCU_ERROR_MASK))
    else g.Put(I915_PCU_MAILBOX, v)

/// DPLLs: ENABLE->LOCK, POWER_ENABLE->POWER_STATE.  The CDCLK PLL also acks
/// a frequency change request (FREQ_REQ -> FREQ_REQ_ACK).
let private pll (g: Gpu) (reg: int) (v: uint32) =
    let mirror (v: uint32) (src: uint32) (dst: uint32) = if v &&& src <> 0u then v ||| dst else v &&& ~~~dst
    let v = mirror v I915_PLL_ENABLE_BIT I915_PLL_LOCK_BIT
    let v = mirror v I915_PLL_POWER_ENABLE_BIT I915_PLL_POWER_STATE_BIT
    let v =
        if reg = I915_CDCLK_PLL_ENABLE then mirror v I915_PLL_FREQ_REQ_BIT I915_PLL_FREQ_REQ_ACK_BIT
        else v
    g.Put(reg, v)

let private ddiBuf (g: Gpu) (reg: int) (v: uint32) =
    if g.Desc.DisplayVer = 14 then Cx0.ddiEnable g ((reg - 0x64000) / 0x100) (v &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u)
    if g.Desc.HasTypeC then Tc.ddiBufWrite g reg (g.U32 reg) v
    let v =
        if v &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u then v &&& ~~~I915_DDI_BUF_CTL_IS_IDLE_BIT
        else v ||| I915_DDI_BUF_CTL_IS_IDLE_BIT
    g.Put(reg, v)

let private dpTpCtl (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, v)
    let status = dpTp.[reg]
    // FEC_ENABLE (30) on an enabled DP_TP_CTL: the encoder sends FEC parity
    // and reports FEC_ENABLE_LIVE (DP_TP_STATUS 28) (intel_ddi_wait_for_fec_status).
    let fecLive = v &&& (1u <<< 31) <> 0u && v &&& (1u <<< 30) <> 0u
    g.Put(status, (g.U32 status &&& ~~~(1u <<< 28)) ||| (if fecLive then 1u <<< 28 else 0u))
    if (v &&& I915_DP_TP_CTL_LINK_TRAIN_MASK) = I915_DP_TP_CTL_LINK_TRAIN_IDLE then
        g.Put(status, g.U32 status ||| I915_DP_TP_STATUS_IDLE_DONE_BIT)

let private ppsCtl (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, v)
    let status = pps.[reg]
    if v &&& I915_PP_CONTROL_POWER_TARGET_BIT <> 0u then
        g.Put(status, I915_PP_STATUS_PP_ON_BIT ||| I915_PP_STATUS_SEQUENCE_NONE ||| I915_PP_STATUS_STATE_ON_IDLE)
    else
        g.Put(status, I915_PP_STATUS_SEQUENCE_NONE ||| I915_PP_STATUS_STATE_OFF_IDLE)

/// ADL-S combo PHYs A..E.  Writes to the group (GRP) copy of a PCS/TX
/// register broadcast to the four data lanes (LN0..3).
let private comboPhys = [ 0x162000; 0x6C000; 0x160000; 0x161000; 0x16B000 ]

let private comboPhyGroup (g: Gpu) (reg: int) (v: uint32) =
    match comboPhys |> List.tryFind (fun b -> reg >= b + 0x600 && reg < b + 0x700) with
    | Some b ->
        let off = reg - b
        g.Put(reg, v)
        for ln in 0..3 do g.Put(b + off + 0x200 + ln * 0x100, v)
        true
    | None -> false

/// MTL_STEER_SEMAPHORE on the primary and media GTs.
let isMcrSemaphore (g: Gpu) (reg: int) =
    (reg = 0xFD0 || reg = 0x380FD0) && g.Desc.GraphicsVer >= 1270

/// Reading takes the lock (returns 1) only if it was free.
let mcrSemaphoreRead (g: Gpu) (reg: int) =
    if g.U32 reg = 0u then g.Put(reg, 1u); 1u else 0u

/// Handle a write to one of the handshake registers.  Returns false if `reg`
/// is not one of them.
let write (g: Gpu) (reg: int) (v: uint32) : bool =
    let fw =
        if g.Desc.GraphicsVer = 900 then forcewakeGen9
        elif g.Desc.GraphicsVer >= 1270 then forcewakeMtl
        else forcewakeGen12
    let reset =
        if g.Desc.GraphicsVer = 900 then resetGen9
        elif g.Desc.GraphicsVer >= 1270 then resetMtl
        else resetGen12
    let found, ack = fw.TryGetValue reg
    if found then forcewake g reg ack v; true
    elif reset.Contains reg then resetCtl g reg v; true
    elif isMcrSemaphore g reg then
        if v &&& 1u <> 0u then g.Put(reg, 0u)
        true
    elif reg = SKL_DSSM && g.Desc.DisplayVer = 14 then true
    elif g.Desc.DisplayVer = 14 && Cx0.write g reg v then true
    elif wellFamily.ContainsKey reg then powerWell g reg v; true
    elif dbufRegs.Contains reg || (g.Desc.DbufSlices > 2 && adlpDbuf.Contains reg) then dbuf g reg v; true
    elif reg = I915_PCU_MAILBOX then pcu g v; true
    elif pllRegs.Contains reg || List.contains reg g.Desc.TcPllRegs then pll g reg v; true
    elif ddiBufRegs.Contains reg
         || ((reg = 0x64100 || reg = 0x64700 || reg = 0x64800) && Platform.hasPort g.Desc ((reg - 0x64000) / 0x100)) then
        ddiBuf g reg v; true
    elif g.Desc.HasTypeC && Tc.owns g reg then Tc.write g reg v; true
    elif dpTp.ContainsKey reg then dpTpCtl g reg v; true
    elif pps.ContainsKey reg then
        match Panel.ppsOfControl reg with
        | Some i when g.Desc.Laptop -> Panel.controlWrite g i (g.U32 reg) v
        | _ -> ppsCtl g reg v
        true
    elif g.Desc.DisplayVer = 9 then
        if reg = Panel.BLC_CTL 0 || reg = Panel.BLC_FREQ 0 then Panel.blcWrite g 0 reg v; true
        else false
    elif (Panel.blcController reg).IsSome then Panel.blcWrite g (Panel.blcController reg).Value reg v; true
    else comboPhyGroup g reg v
