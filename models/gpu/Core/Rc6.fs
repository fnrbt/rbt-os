/// GT render C-states (gen12, execlists / host-controlled RC6) and GT power
/// gating, as i915 drives them (gt/intel_rc6.c gen11_rc6_enable, park/unpark;
/// intel_uncore.c forcewake).
///
///   * RC6 is enabled by GEN6_RC_CONTROL.RC6_ENABLE together with either the
///     hardware idle timers (HW_ENABLE, entry after RC_IDLE_HYSTERSIS of idle
///     in 1.28 us units), a software target (GEN6_RC_STATE bits 18:16 >= 4,
///     i915's park path), entered at once when the GT is idle, or GuC
///     firmware control (H2G SETUP_PC_GUCRC = firmware, intel_guc_rc.c; i915
///     then sets only RC6_ENABLE): the GuC promotes the idle GT to RC6 after
///     its own idle timer, unless SLPC's PWRGATE_RC_MODE says GUCRC_NO_RC6.
///   * The GT is busy while any forcewake domain is requested (any request
///     bit of any FORCEWAKE_* register) or an engine runs a context.
///   * In RC6 GEN6_GT_CORE_STATUS reports RC6 (3) and GEN6_GT_GFX_RC6 counts
///     residency in 1.28 us units (32-bit, wraps).  Leaving RC6 for a
///     forcewake request takes RC6_EXIT_NS before the domain acks.
///   * GEN9_PWRGT_DOMAIN_STATUS: the render / media wells are up while their
///     domain is forcewaked or their engines run, or while their power gating
///     (GEN9_PG_ENABLE) is off and the GT is out of RC6.
module FakeGpu.Rc6

open FakeGpu.Regs

let RC_CONTROL = 0xA090
let RC_STATE = 0xA094
let RC_IDLE_HYSTERSIS = 0xA0AC
let PG_ENABLE = 0xA210
let PWRGT_DOMAIN_STATUS = 0xA2A0
let GT_CORE_STATUS = 0x138060
let GT_GFX_RC6 = 0x138108
let RC_CTL_RC6_ENABLE = 1u <<< 18
let RC_CTL_HW_ENABLE = 1u <<< 31
let private RC6_EXIT_NS = 30_000L
/// GuC RC6 promotion timer under firmware control (model choice: the
/// firmware value is not published; 1 ms of idle).
let private GUCRC_IDLE_NS = 1_000_000L
let private RENDER_ACK = 0x0D84
let private MEDIA_ACKS = [ 0x0D50; 0x0D58; 0x0D70 ]

let private log (g: Gpu) (s: string) =
    let p = g.Pm
    if p.LogCount < 400 then
        p.LogCount <- p.LogCount + 1
        g.Log("[vfio-fakegpu] i915 rc6 " + s)

let private ackOf (g: Gpu) (ack: int) =
    match g.ForcewakeAck.TryGetValue ack with
    | true, v -> v &&& 0xFFFFu
    | _ -> 0u

let private forcewakeHeld (g: Gpu) =
    g.ForcewakeAck.Values |> Seq.exists (fun v -> v &&& 0xFFFFu <> 0u)

/// An engine (index into Cs.engines: rcs0, bcs0, vcs0, vcs2, vecs0) is
/// running a context (execlists or GuC-scheduled).
let engineBusy (g: Gpu) (pred: int -> bool) =
    (Execlists.state g).Engs |> Array.exists (fun e -> pred e.Idx && not (Execlists.isIdle g e))

let private busy (g: Gpu) = forcewakeHeld g || engineBusy g (fun _ -> true)

let private swTarget (g: Gpu) = (g.U32 RC_STATE >>> 16) &&& 7u >= 4u

/// The GuC firmware owns RC6 (GUCRC firmware control, not overridden to
/// GUCRC_NO_RC6 through SLPC).
let private gucRc (g: Gpu) =
    let gs = Guc.state g
    gs.Running && gs.GucRcMode = 1 && g.Pm.Gt.GucRcOverride <> 1

let private enabled (g: Gpu) =
    let ctl = g.U32 RC_CONTROL
    ctl &&& RC_CTL_RC6_ENABLE <> 0u
    && (ctl &&& RC_CTL_HW_ENABLE <> 0u || swTarget g || gucRc g)

/// Idle time before entry: the HW idle timer, none for a SW target, or the
/// GuC's promotion timer.
let private hysteresisNs (g: Gpu) =
    if g.U32 RC_CONTROL &&& RC_CTL_HW_ENABLE <> 0u then int64 (g.U32 RC_IDLE_HYSTERSIS) * 1280L
    elif swTarget g then 0L
    else GUCRC_IDLE_NS

/// Bring the RC state up to CurNs (lazy: entry is back-dated to when the
/// idle and enable conditions plus the hysteresis were met).
let update (g: Gpu) =
    let s = g.Pm.Gt
    let now = g.CurNs
    let b = busy g
    let en = enabled g
    if b then s.IdleSinceNs <- -1L
    elif s.IdleSinceNs < 0L then s.IdleSinceNs <- now
    if not en then s.EnabledSinceNs <- -1L
    elif s.EnabledSinceNs < 0L then s.EnabledSinceNs <- now
    if s.InRc6 then
        if b || not en then
            s.InRc6 <- false
            s.Rc6AccNs <- s.Rc6AccNs + (now - s.Rc6EnterNs)
            s.Exits <- s.Exits + 1
    elif not b && en then
        let entry = max s.IdleSinceNs s.EnabledSinceNs + hysteresisNs g
        if now >= entry then
            s.InRc6 <- true
            s.Rc6EnterNs <- entry
            if s.Exits < 3 then log g "GT entered RC6"

let private residencyNs (g: Gpu) =
    let s = g.Pm.Gt
    s.Rc6AccNs + (if s.InRc6 then g.CurNs - s.Rc6EnterNs else 0L)

/// Called before every register access.
let access (g: Gpu) (_reg: int) = update g

/// Before a forcewake request write: remember whether the GT was in RC6.
let mutable private wasRc6 = false
let beforeWrite (g: Gpu) (reg: int) =
    if reg = 0xA188 || reg = 0xA278 || reg = 0xA270 || reg = 0xA540 || reg = 0xA548 || reg = 0xA560 then
        wasRc6 <- g.Pm.Gt.InRc6

/// After a write: forcewake requests leaving RC6 ack after the exit latency.
let afterWrite (g: Gpu) (reg: int) (v: uint32) =
    let domains = if g.Desc.GraphicsVer = 900 then I915_FORCEWAKE_REQ_ACK_GEN9 else I915_FORCEWAKE_REQ_ACK
    match List.tryFind (fun (r, _) -> r = reg) domains with
    | Some (_, ack) ->
        let s = g.Pm.Gt
        let raised = (v >>> 16) &&& v &&& 0xFFFFu
        if wasRc6 && raised <> 0u then
            let cur = match s.AckHidden.TryGetValue ack with | true, h -> h | _ -> 0u
            s.AckHidden.[ack] <- cur ||| raised
            s.AckDueNs <- g.CurNs + RC6_EXIT_NS
        // A released request drops its ack at once.
        let lowered = (v >>> 16) &&& ~~~v &&& 0xFFFFu
        match s.AckHidden.TryGetValue ack with
        | true, h when h &&& lowered <> 0u -> s.AckHidden.[ack] <- h &&& ~~~lowered
        | _ -> ()
        wasRc6 <- false
        update g
    | None ->
        if reg = RC_CONTROL || reg = RC_STATE then update g

let read (g: Gpu) (reg: int) : uint32 option =
    let s = g.Pm.Gt
    if reg = GT_CORE_STATUS then
        Some((g.U32 reg &&& ~~~7u) ||| (if s.InRc6 then 3u else 0u))
    elif reg = GT_GFX_RC6 then
        Some(uint32 ((residencyNs g / 1280L) &&& 0xFFFFFFFFL))
    elif reg = PWRGT_DOMAIN_STATUS then
        let pg = g.U32 PG_ENABLE
        let render =
            ackOf g RENDER_ACK <> 0u || engineBusy g (fun i -> i = 0)
            || (not s.InRc6 && pg &&& 1u = 0u)
        let media =
            MEDIA_ACKS |> List.exists (fun a -> ackOf g a <> 0u) || engineBusy g (fun i -> i >= 2)
            || (not s.InRc6 && pg &&& 2u = 0u)
        Some((g.U32 reg &&& ~~~3u) ||| (if render then 2u else 0u) ||| (if media then 1u else 0u))
    elif s.AckHidden.Count > 0 && s.AckHidden.ContainsKey reg then
        if g.CurNs >= s.AckDueNs then
            s.AckHidden.Clear()
            None
        else
            Some(ackOf g reg &&& ~~~s.AckHidden.[reg])
    else None
