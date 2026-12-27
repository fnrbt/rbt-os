/// Register-level MMIO semantics for the BAR0 register space: every dword
/// write/read goes through here (CPU accesses and DSB writes alike).
module FakeGpu.Mmio

open System.Collections.Generic
open FakeGpu.Regs

let private transconf = dict [ for (r, p) in I915_TRANSCONF_REGS -> r, p ]
let private pipeImr = dict [ for p in 0..3 -> I915_GEN8_DE_PIPE_IMR p, p ]
let private interruptEnables =
    HashSet [ yield! [ for p in 0..3 -> I915_GEN8_DE_PIPE_IER p ]
              yield I915_DE_PORT_IER; yield I915_DE_MISC_IER; yield I915_DE_HPD_IER; yield 0xC400C ]

// A receiver loses lock at the transmitter edge, even if the guest never
// polls AUX before bringing the same current rate and lane count back.
let private dg2LinkWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    if old &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u then
        let port = g.ExtPortIdx
        let ddi = reg = Link.ddiBufCtl port
        let disabled = v &&& I915_DDI_BUF_CTL_ENABLE_BIT = 0u
        let stopped =
            if ddi then disabled || Link.ddiLanes old <> Link.ddiLanes v
            else
                disabled && reg >= Link.dpTpCtl 0 && reg <= Link.dpTpCtl 3 && (reg &&& 0xFFF) = 0x540
                && ((g.U32(I915_TRANS_DDI_FUNC_CTL ((reg - Link.dpTpCtl 0) / 0x1000)) >>> 27) &&& 0xFu) = uint32 (port + 1)
        if stopped then
            match g.Ext with
            | Some k when k.Spec.Kind <> "hdmi" -> Link.invalidate k
            | _ -> ()

/// Write one register dword (`v` = full new value as written by the source).
let private regWriteBuiltin (g: Gpu) (reg: int) (v: uint32) =
    let old = g.U32 reg
    let opts = g.Opts
    Lint.onWrite g reg old v
    if opts.I915AckForcewake then PowerMgmt.access g reg
    if opts.I915AckForcewake && g.Desc.GraphicsVer = 900 && reg >= 0x190000 && reg < 0x191000 then ()
    elif opts.I915AckForcewake && (I915_W1C_IIRS.Contains reg || (g.Desc.DisplayVer = 9 && reg = 0x64838)) then
        Irq.iirWrite g reg v
    elif opts.I915AckForcewake && reg = I915_GEN11_DISPLAY_INT_CTL then Irq.intCtlWrite g v
    elif opts.I915AckForcewake && reg = I915_GEN11_GFX_MSTR_IRQ then Irq.mstrWrite g v
    elif opts.I915AckForcewake && reg = Irq.DG1_MSTR_TILE_INTR && Irq.masterUnit g then Irq.tileWrite g v
    elif opts.I915AckForcewake && (pipeImr.ContainsKey reg || interruptEnables.Contains reg) then
        // IMR gates future latching only; IER changes what propagates now.
        g.Put(reg, v)
        Irq.updateLine g
    elif opts.I915AckForcewake && g.Desc.DisplayVer = 14 && Pica.write g reg v then ()
    elif opts.I915AckForcewake && Hpd.isHotplugCtl reg then Hpd.ctlWrite g reg v
    elif opts.I915AckForcewake && Hdcp.isHdcpReg reg then Hdcp.write g reg v
    elif opts.I915AckForcewake && Audio.isAudioReg reg then Audio.write g reg v
    elif opts.I915AckForcewake && g.Desc.DisplayVer = 9 && reg = I915_EDP_TRANSCONF then
        let pipe = Timing.edpInput g
        if pipe >= 0 then Engine.transconfWrite g reg pipe v
        else g.Put(reg, v &&& ~~~I915_TRANSCONF_STATE_BIT)
    elif opts.I915AckForcewake && transconf.ContainsKey reg then Engine.transconfWrite g reg transconf.[reg] v
    elif opts.I915AckForcewake && PowerMgmt.write g reg old v then ()
    elif opts.I915AckForcewake && Gt.write g reg v then ()
    elif opts.I915AckForcewake && Mst.isFuncCtl reg then Mst.funcCtlWrite g reg old v
    elif opts.I915AckForcewake && Mst.isDpTpStatus reg then Mst.dpTpStatusWrite g reg v
    elif opts.I915AckForcewake && Display.write g reg v then
        if g.Desc.IsDgfx then dg2LinkWrite g reg old v
    elif opts.I915ScanoutSniff && Planes.isPlaneReg reg then Planes.write g reg v
    elif opts.I915ScanoutSniff && (Engine.dsbOf reg).IsSome then
        if g.Desc.DisplayVer >= 12 then Engine.dsbWrite g reg old v
    elif opts.I915VirtualEdp && Aux.isAuxCtl g reg then Aux.write g reg old v
    elif opts.I915VirtualEdp && Gmbus.isGmbus reg then Gmbus.write g reg v
    else g.Put(reg, v)
    if opts.I915AckForcewake then PowerMgmt.afterWrite g reg old v

/// Read one register dword (live values for counters / status).
let private regReadBuiltin (g: Gpu) (reg: int) : uint32 =
    if g.Opts.I915AckForcewake then
        PowerMgmt.access g reg
        match PowerMgmt.read g reg with
        | Some v -> v
        | None ->
        if g.Desc.GraphicsVer = 900 && reg >= 0x190000 && reg < 0x191000 then 0u
        elif reg = I915_GEN11_GFX_MSTR_IRQ then Irq.mstrRead g
        elif reg = Irq.DG1_MSTR_TILE_INTR && Irq.masterUnit g then Irq.tileRead g
        elif Display.isMcrSemaphore g reg then Display.mcrSemaphoreRead g reg
        elif reg = I915_GEN11_DISPLAY_INT_CTL then Irq.intCtlRead g
        elif reg >= 0x70000 && reg < 0x74000 && (reg &&& 0xFFF) <= 0x44 then
            let pipe = (reg - 0x70000) / 0x1000
            let ps = g.Pipes.[pipe]
            match reg &&& 0xFFF with
            | 0x000 -> uint32 (Timing.dslAt ps g.CurNs)                       // PIPEDSL
            | 0x040 -> ps.FrameCount                                         // PIPE_FRMCOUNT
            | 0x044 -> ps.FlipCount                                          // PIPE_FLIPCOUNT
            | _ -> g.U32 reg
        elif reg >= 0x44400 && reg < 0x44440 && (reg &&& 0xF) = 0 then
            let pipe = (reg - 0x44400) / 0x10
            let ps = g.Pipes.[pipe]
            (g.U32 reg &&& ~~~I915_GEN8_PIPE_VBLANK)
            ||| (if Timing.inVblank ps g.CurNs then I915_GEN8_PIPE_VBLANK else 0u)  // DE_PIPE_ISR
        elif reg = Gmbus.GMBUS3 && g.Opts.I915VirtualEdp then Gmbus.readData g
        elif Hdcp.isHdcpReg reg then Hdcp.read g reg
        elif Audio.isAudioReg reg then Audio.read g reg
        elif g.Desc.HasTypeC && Tc.owns g reg then Tc.read g reg
        else
          match Gt.read g reg with
          | Some v -> v
          | None ->
            match g.ForcewakeAck.TryGetValue reg with
            | true, v -> v
            | _ -> g.U32 reg
    else g.U32 reg

// --- dGPU register-range handlers (g.MmioHandlers, State.fs) ---
// Consulted first, in registration order, only on a dGPU platform; an iGPU
// (ADL) goes straight to the built-in units above.

let private dgfxHandler (g: Gpu) (reg: int) : MmioHandler voption =
    let hs = g.MmioHandlers
    let mutable r = ValueNone
    let mutable i = 0
    while r.IsNone && i < hs.Count do
        if hs.[i].Owns reg then r <- ValueSome hs.[i]
        i <- i + 1
    r

/// Write one register dword (`v` = full new value as written by the source).
let regWrite (g: Gpu) (reg: int) (v: uint32) =
    match (if g.Desc.IsDgfx then dgfxHandler g reg else ValueNone) with
    | ValueSome h ->
        let old = g.U32 reg
        Lint.onWrite g reg old v
        h.Write reg old v
    | ValueNone -> regWriteBuiltin g reg v

/// Read one register dword (live values for counters / status).
let regRead (g: Gpu) (reg: int) : uint32 =
    match (if g.Desc.IsDgfx then dgfxHandler g reg else ValueNone) with
    | ValueSome h -> h.Read reg
    | ValueNone -> regReadBuiltin g reg
