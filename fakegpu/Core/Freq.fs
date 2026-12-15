/// GT frequency: the RPS frequency request/status interface and GuC SLPC,
/// as i915 drives them on gen12 (gt/intel_rps.c, uc/intel_guc_slpc.c).
///
///   * Fused limits: GEN6_RP_STATE_CAP (MCHBAR 0x5998) RP0 [7:0], RP1 [15:8],
///     RPn [23:16] and GEN10_FREQ_INFO_REC (MCHBAR 0x5EF0) RPe [15:8], in
///     50 MHz units; i915 works in "hw units" of 50/3 MHz (x3).
///   * Requests: GEN6_RPNSWREQ [31:23] (hw units), written by i915's RPS
///     (execlists platforms, ADL-S) or by the GuC's SLPC (GuC submission,
///     ADL-P).  The PLL relocks to the clamped request after FREQ_SWITCH_NS.
///   * Status: GEN12_RPSTAT1 CAGF [19:11] = the current actual frequency, 0
///     while the GT is in RC6 (i915 intel_rps_read_actual_frequency: "registers
///     will return 0 freq when GT is in RC6"); voltage [10:0].
///   * SLPC (GTPERF): runs the GT at the max softlimit while an engine has
///     work (or did within SLPC_EVAL_NS) and at the floor otherwise; the floor
///     is the min softlimit raised to RPe unless IGNORE_EFFICIENT_FREQUENCY.
///     A min above the max wins (i915 waitboost raises only the min).  Reset
///     reads the override params i915 pre-writes in the shared data; QUERY
///     reports the min/max in task_state_data.freq.
module FakeGpu.Freq

open FakeGpu.Ppgtt

let RP_STATE_CAP = 0x145998
let FREQ_INFO_REC = 0x145EF0
let RPNSWREQ = 0xA008
let RPSTAT1 = 0x1381B4
let private SW_REQ_SHIFT = 23
let private FREQ_SWITCH_NS = 50_000L
let private SLPC_EVAL_NS = 10_000_000L

// SLPC ABI (abi/guc_actions_slpc_abi.h).
let private EV_RESET = 0
let private EV_SHUTDOWN = 1
let private EV_QUERY = 5
let private EV_PARAM_SET = 6
let private EV_PARAM_UNSET = 7
let private P_GTPERF_ENABLE = 0
let private P_GTPERF_DISABLE = 1
let private P_BALANCER_ENABLE = 2
let private P_DCC_ENABLE = 4
let private P_MIN = 6
let private P_MAX = 7
let private P_RC_MODE = 21
let private P_IGNORE_EFF = 28
let private TASK_STATE = 128UL
let private OVERRIDE_BITS = 192UL
let private OVERRIDE_VALUES = 224UL

/// Fused frequencies in 50 MHz units: (RP0, RPe/RP1, RPn).
/// ADL-P GT2 (Iris Xe, 96 EU): 1400 / 300 / 100 MHz.
/// ADL-S GT1 (UHD 770, 32 EU): 1550 / 400 / 300 MHz.
/// Fuses are per SKU, keyed by --platform (unknown platforms: ADL-S).
let private caps (g: Gpu) =
    match g.Opts.Platform with
    | "adl-p" -> (28, 6, 2)
    | _ -> (31, 8, 6)
let private rp0 g = let (a, _, _) = caps g in 3 * a
let private rpe g = let (_, b, _) = caps g in 3 * b
let private rpn g = let (_, _, c) = caps g in 3 * c

let private mhz (hw: int) = (hw * 50 + 1) / 3
let private hwOf (mhz: int) = (mhz * 3 + 25) / 50

let private log (g: Gpu) (s: string) =
    let f = g.Pm.Freq
    if f.LogCount < 200 then
        f.LogCount <- f.LogCount + 1
        g.Log("[vfio-fakegpu] i915 freq " + s)

let private clampHw (g: Gpu) (hw: int) = max (rpn g) (min (rp0 g) hw)

/// The frequency the GT runs at (hw units), whatever RC6 says.
let private running (g: Gpu) =
    let f = g.Pm.Freq
    clampHw g (if g.CurNs >= f.ReqAtNs + FREQ_SWITCH_NS then f.Req else f.Prev)

let private request (g: Gpu) (hw: int) =
    let f = g.Pm.Freq
    if hw <> f.Req then
        f.Prev <- (if g.CurNs >= f.ReqAtNs + FREQ_SWITCH_NS then f.Req else f.Prev)
        f.Req <- hw
        f.ReqAtNs <- g.CurNs

// ------------------------------------------------------------- SLPC ----

let private param (g: Gpu) (id: int) =
    match g.Pm.Freq.Params.TryGetValue id with
    | true, v -> Some v
    | _ -> None

let private minMhz g = match param g P_MIN with Some v -> int v | None -> mhz (rpn g)
let private maxMhz g = match param g P_MAX with Some v -> int v | None -> mhz (rp0 g)
let private ignoreEff g = param g P_IGNORE_EFF |> Option.exists (fun v -> v <> 0u)
let private gtperf g =
    param g P_GTPERF_DISABLE <> Some 1u && param g P_GTPERF_ENABLE <> Some 0u

/// SLPC's choice for the current load (hw units).
let private slpcTarget (g: Gpu) =
    let f = g.Pm.Freq
    let lo = hwOf (minMhz g)
    let hi = hwOf (maxMhz g)
    let floor = if ignoreEff g then lo else max lo (min (rpe g) hi)
    let busy = f.LastBusyNs <> System.Int64.MinValue && g.CurNs - f.LastBusyNs < SLPC_EVAL_NS
    if not (gtperf g) then max floor hi
    elif busy then max floor hi
    else floor

let private slpcRequest (g: Gpu) =
    let f = g.Pm.Freq
    if f.Slpc then
        let t = clampHw g (slpcTarget g)
        if t <> f.Req then
            request g t
            g.Put(RPNSWREQ, uint32 t <<< SW_REQ_SHIFT)

/// Bring busyness and the SLPC request up to CurNs (before register access).
let update (g: Gpu) =
    let f = g.Pm.Freq
    if Rc6.engineBusy g (fun _ -> true) then f.LastBusyNs <- g.CurNs
    if f.Slpc then
        if (Guc.state g).Running then slpcRequest g
        else f.Slpc <- false                       // GuC reset: SLPC gone

let private mem (g: Gpu) = (Execlists.state g).Mem

/// SLPC event from the GuC (Guc.fs A_SLPC; d.[0] = SLPC_EVENT(id, argc)).
let onSlpc (g: Gpu) (ev: int) (d: uint32[]) =
    let f = g.Pm.Freq
    let arg i = if i < d.Length then d.[i] else 0u
    match ev with
    | e when e = EV_RESET ->
        let a = uint64 (arg 1)
        f.SlpcData <- a
        f.Params.Clear()
        for w in 0 .. 7 do
            let bits = (mem g).Read32(Ggtt, a + OVERRIDE_BITS + uint64 (4 * w))
            for b in 0 .. 31 do
                if bits &&& (1u <<< b) <> 0u then
                    let id = 32 * w + b
                    f.Params.[id] <- (mem g).Read32(Ggtt, a + OVERRIDE_VALUES + uint64 (4 * id))
        f.Slpc <- true
        g.Pm.Gt.GucRcOverride <- (match param g P_RC_MODE with Some v -> int v | None -> -1)
        log g ($"slpc running: RP0 {mhz (rp0 g)} RPe {mhz (rpe g)} RPn {mhz (rpn g)} MHz, {f.Params.Count} override params")
        slpcRequest g
    | e when e = EV_SHUTDOWN -> f.Slpc <- false
    | e when e = EV_QUERY ->
        let a = uint64 (arg 1)
        let status =
            (if gtperf g then 1u else 0u)
            ||| (if param g P_DCC_ENABLE = Some 1u then 1u <<< 11 else 0u)
            ||| (if param g P_BALANCER_ENABLE = Some 1u then 1u <<< 15 else 0u)
        let lo = uint32 (hwOf (minMhz g)) &&& 0xFFu
        let hi = uint32 (hwOf (maxMhz g)) &&& 0xFFu
        (mem g).Write32(Ggtt, a + TASK_STATE, status)
        (mem g).Write32(Ggtt, a + TASK_STATE + 4UL, hi ||| (lo <<< 8) ||| (hi <<< 16) ||| (lo <<< 24))
    | e when e = EV_PARAM_SET ->
        let id = int (arg 1)
        f.Params.[id] <- arg 2
        if id = P_RC_MODE then g.Pm.Gt.GucRcOverride <- int (arg 2)
        if id = P_MIN || id = P_MAX then
            let which = if id = P_MIN then "min" else "max"
            log g ($"slpc {which} {arg 2} MHz")
        slpcRequest g
    | e when e = EV_PARAM_UNSET ->
        let id = int (arg 1)
        f.Params.Remove id |> ignore
        if id = P_RC_MODE then g.Pm.Gt.GucRcOverride <- -1
        slpcRequest g
    | _ -> ()

// ------------------------------------------------------------- MMIO ----

let write (g: Gpu) (reg: int) (v: uint32) : bool =
    if reg = RPNSWREQ then
        // i915 RPS (host turbo).  Under SLPC the GuC owns the request.
        if not g.Pm.Freq.Slpc then request g (int (v >>> SW_REQ_SHIFT) &&& 0x1FF)
        false                                       // stored as written
    elif reg = RP_STATE_CAP || reg = FREQ_INFO_REC || reg = RPSTAT1 then true   // read-only
    else false

let read (g: Gpu) (reg: int) : uint32 option =
    if reg = RP_STATE_CAP then
        let (a, b, c) = caps g
        Some(uint32 a ||| (uint32 b <<< 8) ||| (uint32 c <<< 16))
    elif reg = FREQ_INFO_REC then
        let (_, b, _) = caps g
        Some(uint32 b <<< 8)
    elif reg = RPSTAT1 then
        if g.Pm.Gt.InRc6 then Some 0u
        else
            let hw = running g
            let mv = 600 + 300 * (hw - rpn g) / max 1 (rp0 g - rpn g)    // ~0.6..0.9 V
            Some((uint32 hw <<< 11) ||| (uint32 mv &&& 0x7FFu))
    else None
