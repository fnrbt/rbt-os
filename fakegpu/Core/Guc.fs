/// GuC (graphics micro-controller) firmware interface, v70 ABI, as i915
/// drives it on Gen12 (ADL-P default: GuC submission + SLPC + HuC auth).
/// The firmware is not executed; its externally visible behaviour is:
///
///  * WOPCM partition registers (write-once lock / valid bits), the uC DMA
///    engine (DMA_ADDR_0/1, DMA_COPY_SIZE, DMA_CTRL START_DMA self-clearing)
///    that copies the HuC / GuC images (CSS header checked) into WOPCM, and
///    the boot handshake in GUC_STATUS (bootrom JUMP_PASSED, ukernel READY,
///    auth GOOD), reading the boot parameters from SOFT_SCRATCH(1..14).
///  * MMIO H2G (GEN11_SOFT_SCRATCH(0..3) + GEN11_GUC_HOST_INTERRUPT): CTB
///    self-config KLVs and CONTROL_CTB.
///  * The CT buffers (intel_guc_ct.c): H2G requests consumed from the send
///    ring, responses / events written to the G2H ring, GUC2HOST interrupt
///    (GT_INTR_DW0 bit 25, identity class OTHER instance 0, bit 15).
///  * Submission: context registration, scheduling enable/disable (with
///    SCHED_CONTEXT_MODE_DONE), deregistration (DEREGISTER_CONTEXT_DONE),
///    per-context execution quantum / preemption timeout, time-slicing at
///    arbitration points, and engine reset on preemption timeout or a CS
///    error with CONTEXT_RESET_NOTIFICATION.  The engines execute the
///    contexts with the same command streamer as execlists (Cs.fs).
///  * SLPC (reset -> RUNNING in the shared data, task-state query, params)
///    and HuC authentication (GEN11_HUC_KERNEL_LOAD_INFO).
///
/// References: i915 gt/uc/*.c and abi/*.h (v7.0).
module FakeGpu.Guc

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Ppgtt
open FakeGpu.Regs
open FakeGpu.Cs
open FakeGpu.Execlists

let GUC_STATUS = 0xC000
let GUC_WOPCM_SIZE = 0xC050
let SOFT_SCRATCH0 = 0xC180
let DMA_ADDR_0_LOW = 0xC300
let DMA_ADDR_0_HIGH = 0xC304
let DMA_ADDR_1_LOW = 0xC308
let DMA_COPY_SIZE = 0xC310
let DMA_CTRL = 0xC314
let DMA_GUC_WOPCM_OFFSET = 0xC340
let HUC_KERNEL_LOAD_INFO = 0xC1DC
let GEN11_SOFT_SCRATCH0 = 0x190240
let GEN11_GUC_HOST_INTERRUPT = 0x1901F0
// Doorbells and CT scratch are outside the replicated GSI register window.
let MEDIA_SOFT_SCRATCH0 = 0x190310
let MEDIA_GUC_HOST_INTERRUPT = 0x190304
let GUC_SG_INTR_ENABLE = 0x190038
let GUC_SG_INTR_MASK = 0x1900E8
let GUC_INTR_GUC2HOST = 1u <<< 15
let GRDOM_GUC = 1u <<< 3
/// GtPending slot and GT_INTR_DW0 bit of the GuC interrupt.
let PENDING_IDX = 15
let INTR_BIT = 25
let MEDIA_PENDING_IDX = 14
let MEDIA_INTR_BIT = 24

let private START_DMA = 1u
let private UOS_MOVE = 1u <<< 4
let private HUC_UKERNEL = 1u <<< 9
let private GS_MIA_IN_RESET = 1u
let private STATUS_READY = (0x76u <<< 1) ||| (0xF0u <<< 8) ||| (1u <<< 16) ||| (2u <<< 30)
let private STATUS_RSA_FAILED = (0x50u <<< 1)

// HXG
let private ORIGIN_GUC = 1u <<< 31
let private TYPE_REQUEST = 0u
let private TYPE_EVENT = 1u
let private TYPE_FAST_REQUEST = 2u
let private TYPE_FAILURE = 6u
let private TYPE_SUCCESS = 7u
let private success (data0: uint32) = ORIGIN_GUC ||| (TYPE_SUCCESS <<< 28) ||| (data0 &&& 0x0FFFFFFFu)
let private failure (hint: uint32) (err: uint32) = ORIGIN_GUC ||| (TYPE_FAILURE <<< 28) ||| ((hint &&& 0xFFFu) <<< 16) ||| (err &&& 0xFFFFu)

// Actions
let private A_SELF_CFG = 0x0508u
let private A_CONTROL_CTB = 0x4509u
let private A_SCHED_CONTEXT = 0x1000u
let private A_MODE_SET = 0x1001u
let private A_MODE_DONE = 0x1002u
let private A_CONTEXT_RESET = 0x1008u
let private A_UPDATE_CTX_POLICIES = 0x100Bu
let private A_SCHED_POLICIES = 0x0509u
let private A_REGISTER = 0x4502u
let private A_DEREGISTER = 0x4503u
let private A_DEREGISTER_DONE = 0x4600u
let private A_SLPC = 0x3003u
let private A_AUTH_HUC = 0x4000u
let private A_TLB_INVALIDATION = 0x7000u
let private A_TLB_INVALIDATION_DONE = 0x7001u

/// Latency of MMIO H2G replies, CT processing and the DMA / boot steps.
let private MMIO_NS = 2_000L
let private CT_NS = 3_000L
let private DMA_NS = 50_000L
let private BOOT_NS = 3_000_000L

[<AllowNullLiteral>]
type Ctx(id: uint32, lrca: uint64, cls: int, mask: uint32) =
    member _.Id = id
    member _.Lrca = lrca
    member _.Class = cls
    member _.Mask = mask
    member val Enabled = false with get, set
    member val Queued = false with get, set
    member val QuantumNs = 1_000_000L with get, set
    member val PreemptTimeoutNs = 640_000_000L with get, set
    member val Prio = 1u with get, set
    member val DisableReq = false with get, set
    member val DeregReq = false with get, set

type GucState(nEngines: int, media: bool) =
    member _.Media = media
    member _.Gsi = if media then MTL_MEDIA_GSI else 0
    member _.Scratch = if media then MEDIA_SOFT_SCRATCH0 else GEN11_SOFT_SCRATCH0
    member _.PendingIdx = if media then MEDIA_PENDING_IDX else PENDING_IDX
    member _.IntrBit = if media then MEDIA_INTR_BIT else INTR_BIT
    member val Status = GS_MIA_IN_RESET with get, set
    member val Running = false with get, set
    member val Submission = false with get, set
    member val Slpc = false with get, set
    /// GuC RC mode from SETUP_PC_GUCRC (0x3004): 0 = host control, 1 = firmware control, -1 = not set.
    member val GucRcMode = -1 with get, set
    /// SLPC event hook: (event id, H2G payload after the action dword: d.[0] = SLPC_EVENT word,
    /// d.[1..] = args).  Called after the built-in shared-data writes.
    member val OnSlpc : int -> uint32[] -> unit = (fun _ _ -> ()) with get, set
    member val HucLoaded = false with get, set
    member val GucImage = false with get, set
    member val Params = Array.zeroCreate<uint32> 14
    member val Cfg = Dictionary<uint32, uint64>()
    member val CtEnabled = false with get, set
    member val Events = ResizeArray<struct (int64 * (unit -> unit))>()
    member val Outbox = Queue<uint32[]>()
    member val Ctxs = Dictionary<uint32, Ctx>()
    member val RunQ = ResizeArray<Ctx>()
    member val Cur : Ctx[] = Array.zeroCreate nEngines
    member val RunStart = Array.zeroCreate<int64> nEngines
    member val PreemptAt = Array.create nEngines Int64.MaxValue
    member val LogCount = 0 with get, set
    /// Debug: log every H2G action and context switch (FAKEGPU_GUC_TRACE=1).
    member val Trace = Environment.GetEnvironmentVariable "FAKEGPU_GUC_TRACE" = "1" with get, set
    member val H2g = 0L with get, set
    member val G2h = 0L with get, set

// The two controllers share the GGTT but have independent firmware, CT
// rings, event queues and context namespaces (including duplicate IDs).
let private states = ConditionalWeakTable<Gpu, GucState[]>()
let private controllers (g: Gpu) =
    states.GetValue(g, fun g ->
        let n = (enginesOf g).Length
        if g.Desc.HasMediaGt then [| GucState(n, false); GucState(n, true) |]
        else [| GucState(n, false) |])
let private controller g media = (controllers g).[if media then 1 else 0]
let state g = controller g false
let private onMediaGt (g: Gpu) (e: Eng) = g.Desc.HasMediaGt && mediaEngine e.Def

let private log (g: Gpu) (gs: GucState) (msg: string) =
    if gs.LogCount < (if gs.Trace then 100000 else 80) then
        gs.LogCount <- gs.LogCount + 1
        g.Log((if gs.Media then "[vfio-fakegpu] i915 media guc " else "[vfio-fakegpu] i915 guc ") + msg)

let private at (g: Gpu) (gs: GucState) (delay: int64) (f: unit -> unit) = gs.Events.Add(struct (g.CurNs + delay, f))

// ----------------------------------------------------------- interrupt ----

let private raiseGuc (g: Gpu) (gs: GucState) =
    // Common enable, per-GT mask (gen11_gt_irq_postinstall).
    let enabled = (g.U32 GUC_SG_INTR_ENABLE >>> 16) &&& 0xFFFFu
    let masked = (g.U32 GUC_SG_INTR_MASK >>> (if gs.Media then 0 else 16)) &&& 0xFFFFu
    let b = GUC_INTR_GUC2HOST &&& enabled &&& ~~~masked
    if b <> 0u then
        g.GtPending.[gs.PendingIdx] <- g.GtPending.[gs.PendingIdx] ||| b
        g.Put(0x190018, g.U32 0x190018 ||| (1u <<< gs.IntrBit))
        Irq.updateLine g

// ------------------------------------------------------------------ CT ----

let private cfg (gs: GucState) (k: uint32) = match gs.Cfg.TryGetValue k with | true, v -> v | _ -> 0UL

/// Write queued G2H messages while the ring has space.
let private flushOutbox (g: Gpu) (gs: GucState) =
    let mem = (Execlists.state g).Mem
    let desc = cfg gs 0x0906u
    let buf = cfg gs 0x0905u
    let size = int (cfg gs 0x0907u) / 4
    let mutable wrote = false
    let mutable go = gs.CtEnabled && size > 0
    while go && gs.Outbox.Count > 0 do
        let m = gs.Outbox.Peek()
        let head = int (mem.Read32(Ggtt, desc))
        let tail = int (mem.Read32(Ggtt, desc + 4UL))
        let space = ((head - tail - 1) % size + size) % size
        if space < m.Length then go <- false
        else
            gs.Outbox.Dequeue() |> ignore
            let mutable t = tail
            for dw in m do
                mem.Write32(Ggtt, buf + uint64 (4 * t), dw)
                t <- (t + 1) % size
            mem.Write32(Ggtt, desc + 4UL, uint32 t)
            gs.G2h <- gs.G2h + 1L
            wrote <- true
    if wrote then raiseGuc g gs

let private g2h (g: Gpu) (gs: GucState) (fence: uint32) (hxg: uint32[]) =
    let hdr = (fence <<< 16) ||| uint32 hxg.Length
    gs.Outbox.Enqueue(Array.append [| hdr |] hxg)
    flushOutbox g gs

let private event (g: Gpu) (gs: GucState) (action: uint32) (payload: uint32[]) =
    g2h g gs 0u (Array.append [| ORIGIN_GUC ||| (TYPE_EVENT <<< 28) ||| action |] payload)

// ----------------------------------------------------------- scheduling ----

/// Engines a context may run on: its class, logical instances in Mask.
/// Engine exists after fusing.  DG2: CCS n exists iff a DSS of compute
/// slice n (8 DSS each) is enabled (intel_slicemask_from_xehp_dssmask).
/// (GEN12_GT_COMPUTE_DSS_ENABLE 0x9144, the fuse register Dg2.fs fills.)
let private enginePresent (g: Gpu) (d: EngineDef) =
    not (g.Desc.IsDgfx && d.Class = 5) || (g.U32 0x9144 >>> (8 * d.Inst)) &&& 0xFFu <> 0u

let private runsOn (g: Gpu) (c: Ctx) (e: Eng) =
    if e.Def.Class <> c.Class || not (enginePresent g e.Def) then false
    else
        // Logical instance = index among the class's *present* engines
        // (GuC numbers engines after fusing; DG2 fuses whole CCS cslices).
        let logical = enginesOf g |> Array.take e.Idx |> Array.filter (fun d -> d.Class = c.Class && enginePresent g d) |> Array.length
        c.Mask &&& (1u <<< logical) <> 0u

let private kickAll (g: Gpu) (gs: GucState) =
    let st = Execlists.state g
    for e in st.Engs do
        if e.GucOwned && onMediaGt g e = gs.Media then e.NextDue <- min e.NextDue g.CurNs

let private enqueue (g: Gpu) (gs: GucState) (c: Ctx) =
    if not c.Queued && gs.Cur |> Array.forall (fun x -> not (obj.ReferenceEquals(x, c))) then
        c.Queued <- true
        gs.RunQ.Add c
    kickAll g gs

let private descOf (c: Ctx) = c.Lrca ||| 1UL ||| (3UL <<< 3) ||| 4UL ||| (uint64 (c.Id &&& 0x7FFu) <<< 37)

/// A context left the engine: finish pending disable / deregistration.
let private switchedOut (g: Gpu) (gs: GucState) (c: Ctx) =
    if c.DisableReq then
        c.DisableReq <- false
        event g gs A_MODE_DONE [| c.Id; 0u |]
    if c.DeregReq then
        c.DeregReq <- false
        gs.Ctxs.Remove c.Id |> ignore
        event g gs A_DEREGISTER_DONE [| c.Id |]

let private putOff (g: Gpu) (gs: GucState) (st: GtState) (e: Eng) (requeue: bool) =
    let c = gs.Cur.[e.Idx]
    if gs.Trace && not (isNull c) then log g gs ($"{e.Def.Name}: off ctx {c.Id} head 0x{e.Head:x} requeue={requeue}")
    Execlists.save g st e
    gs.Cur.[e.Idx] <- null
    gs.PreemptAt.[e.Idx] <- Int64.MaxValue
    if not (isNull c) then
        if requeue && c.Enabled && not c.DisableReq && not c.DeregReq && not c.Queued then
            c.Queued <- true
            gs.RunQ.Add c
        switchedOut g gs c

/// Engine reset by the GuC (preemption timeout / CS error): notify i915.
let private engineReset (g: Gpu) (gs: GucState) (st: GtState) (e: Eng) (why: string) =
    let c = gs.Cur.[e.Idx]
    log g gs ($"{e.Def.Name}: engine reset ({why}), context {(if isNull c then 0u else c.Id)}")
    gs.Cur.[e.Idx] <- null
    gs.PreemptAt.[e.Idx] <- Int64.MaxValue
    Execlists.reset g e.Def.ResetBit
    e.GucOwned <- true
    if not (isNull c) then
        event g gs A_CONTEXT_RESET [| c.Id |]
        switchedOut g gs c

let private service (g: Gpu) (st: GtState) (e: Eng) (now: int64) =
    let gs = controller g (onMediaGt g e)
    e.NextDue <- Int64.MaxValue
    let mutable go = gs.Running
    let mutable guard = 0
    let wantsPreempt () =
        let c = gs.Cur.[e.Idx]
        not (isNull c)
        && (c.DisableReq || c.DeregReq
            || (e.Time - gs.RunStart.[e.Idx] >= c.QuantumNs && gs.RunQ.Exists(fun q -> runsOn g q e)))
    while go do
        guard <- guard + 1
        if guard > 1000 then
            e.NextDue <- e.Time + 10_000L
            go <- false
        elif not e.Active then
            match gs.RunQ |> Seq.tryFind (fun c -> runsOn g c e) with
            | Some c ->
                gs.RunQ.Remove c |> ignore
                c.Queued <- false
                e.Time <- max e.Time now
                Execlists.restore g st e (descOf c)
                if gs.Trace then log g gs ($"{e.Def.Name}: run ctx {c.Id} head 0x{e.Head:x} tail 0x{e.Tail:x}")
                gs.Cur.[e.Idx] <- c
                gs.RunStart.[e.Idx] <- e.Time
            | None -> go <- false
        elif e.Hung then
            engineReset g gs st e "CS error"
        elif now >= gs.PreemptAt.[e.Idx] then
            engineReset g gs st e "preemption timeout"
        else
            if wantsPreempt () && gs.PreemptAt.[e.Idx] = Int64.MaxValue then
                gs.PreemptAt.[e.Idx] <- now + gs.Cur.[e.Idx].PreemptTimeoutNs
            let wasWaiting = e.Waiting
            match run g st.Mem e now (fun () -> wantsPreempt ()) with
            | Budget ->
                Execlists.syncLive g e
                e.NextDue <- min (e.Time + 10_000L) gs.PreemptAt.[e.Idx]
                go <- false
            | ArbPoint -> putOff g gs st e true
            | Blocked ->
                if wantsPreempt () then putOff g gs st e true
                else
                    e.PollNs <- (if wasWaiting then min 100_000L (e.PollNs * 2L) else 1000L)
                    e.Time <- max e.Time now + e.PollNs
                    e.NextDue <- min e.Time gs.PreemptAt.[e.Idx]
                    Execlists.syncLive g e
                    go <- false
            | Tail -> putOff g gs st e false
            | Halted ->
                if e.Hung then engineReset g gs st e "CS error"
                else
                    Execlists.syncLive g e
                    go <- false

// --------------------------------------------------------- H2G actions ----

let private handle (g: Gpu) (gs: GucState) (action: uint32) (d: uint32[]) : Result<uint32, uint32> =
    let mem = (Execlists.state g).Mem
    let arg i = if i < d.Length then d.[i] else 0u
    let ctx id = match gs.Ctxs.TryGetValue id with | true, c -> Some c | _ -> None
    if gs.Trace then log g gs ($"H2G 0x{action:x4} {arg 0} {arg 1}")
    match action with
    | a when a = A_TLB_INVALIDATION ->
        // guc_send_invalidate_tlb sends a fast request. Completion is an
        // async G2H event carrying the caller's seqno, not the CT fence.
        // Engine and GuC translations share GtMem in this model.
        let target = arg 1 &&& 0xFFu
        let mode = (arg 1 >>> 8) &&& 0xFu
        if d.Length <> 2 || (target <> 0u && target <> 3u) || mode > 1u then Error 0x30u
        else
            mem.InvalidateTlb()
            event g gs A_TLB_INVALIDATION_DONE [| arg 0 |]
            Ok 0u
    | a when a = A_REGISTER ->
        let lrca = (uint64 (arg 10) <<< 32) ||| uint64 (arg 9)
        // GuC numbers COMPUTE and GSC_OTHER in the reverse of i915.
        let cls = match int (arg 2) with 4 -> 5 | 5 -> 4 | k -> k
        let c = Ctx(arg 1, lrca &&& ~~~0xFFFUL, cls, arg 3)
        if gs.Ctxs.ContainsKey c.Id then log g gs ($"REGISTER_CONTEXT {c.Id}: already registered")
        gs.Ctxs.[c.Id] <- c
        Ok 0u
    | a when a = A_DEREGISTER ->
        match ctx (arg 0) with
        | Some c ->
            c.Enabled <- false
            gs.RunQ.Remove c |> ignore
            c.Queued <- false
            if gs.Cur |> Array.exists (fun x -> obj.ReferenceEquals(x, c)) then c.DeregReq <- true; kickAll g gs
            else
                gs.Ctxs.Remove c.Id |> ignore
                event g gs A_DEREGISTER_DONE [| c.Id |]
            Ok 0u
        | None -> Error 0x30u
    | a when a = A_MODE_SET ->
        match ctx (arg 0) with
        | Some c when arg 1 = 1u ->
            c.Enabled <- true
            c.DisableReq <- false
            enqueue g gs c
            event g gs A_MODE_DONE [| c.Id; 1u |]
            Ok 0u
        | Some c ->
            c.Enabled <- false
            gs.RunQ.Remove c |> ignore
            c.Queued <- false
            if gs.Cur |> Array.exists (fun x -> obj.ReferenceEquals(x, c)) then c.DisableReq <- true; kickAll g gs
            else event g gs A_MODE_DONE [| c.Id; 0u |]
            Ok 0u
        | None -> Error 0x30u
    | a when a = A_SCHED_CONTEXT ->
        match ctx (arg 0) with
        | Some c ->
            let st = Execlists.state g
            match st.Engs |> Array.tryFind (fun e -> obj.ReferenceEquals(gs.Cur.[e.Idx], c)) with
            | Some e ->
                // Running: lite restore samples the new RING_TAIL from the image.
                match e.Slots |> Array.tryFind (fun (struct (_, r)) -> r = e.Reg RING_TAIL) with
                | Some(struct (i, _)) ->
                    let t = mem.Read32(Ggtt, e.Lrca + 4096UL + uint64 (4 * (i + 1))) &&& 0x1FFFF8u
                    e.Tail <- t % uint32 e.RingSize
                    e.NextDue <- min e.NextDue g.CurNs
                | None -> ()
            | None -> if c.Enabled then enqueue g gs c
            Ok 0u
        | None -> Error 0x30u
    | a when a = A_UPDATE_CTX_POLICIES ->
        match ctx (arg 0) with
        | Some c ->
            let mutable i = 1
            while i + 1 < d.Length do
                let key = d.[i] >>> 16
                let v = d.[i + 1]
                (match key with
                 | 0x2001u -> c.QuantumNs <- max 1000L (int64 v * 1000L)
                 | 0x2002u -> c.PreemptTimeoutNs <- (if v = 0u then Int64.MaxValue / 4L else int64 v * 1000L)
                 | 0x2003u -> c.Prio <- v
                 | _ -> ())
                i <- i + 1 + int (d.[i] &&& 0xFFFFu)
            Ok 0u
        | None -> Error 0x30u
    | a when a = A_SCHED_POLICIES ->
        let mutable i = 0
        let mutable n = 0u
        while i < d.Length do
            n <- n + 1u
            i <- i + 1 + int (d.[i] &&& 0xFFFFu)
        Ok n
    // SET_ENG_UTIL_BUFF, SETUP_PC_GUCRC, log control / flush, S-state, GLOBAL_SCHED_POLICY_CHANGE
    | 0x3004u ->
        gs.GucRcMode <- int (arg 0)
        Ok 0u
    | 0x550Au | 0x0040u | 0x0302u | 0x0501u | 0x0502u | 0x0030u | 0x0506u -> Ok 0u
    | 0x5507u ->
        // CLIENT_SOFT_RESET: drop all submission state.
        gs.RunQ.Clear()
        Ok 0u
    | a when a = A_SLPC ->
        let ev = (arg 0 >>> 8) &&& 0xFFu
        let addr = uint64 (arg 1)
        (match ev with
         | 0u -> mem.Write32(Ggtt, addr + 4UL, 3u)                       // RESET -> RUNNING
         | 1u -> mem.Write32(Ggtt, addr + 4UL, 0u)                       // SHUTDOWN
         | 5u -> mem.Write32(Ggtt, addr + 128UL, 1u)                     // QUERY: GTPERF task enabled
         | _ -> ())
        gs.OnSlpc (int ev) d                                            // frequency model hook (Freq.fs)
        Ok 0u
    | a when a = A_AUTH_HUC ->
        if gs.HucLoaded then
            let reg = gs.Gsi + HUC_KERNEL_LOAD_INFO
            g.Put(reg, g.U32 reg ||| 1u)
            Ok 0u
        else Error 0x40u
    | _ ->
        Lint.report g "guc_unknown_action" (int action) ($"GuC H2G action 0x{action:x4} not modelled")
        Error 0x30u

/// Consume the H2G ring.
let private processCt (g: Gpu) (gs: GucState) =
    if gs.Running && gs.CtEnabled then
        let mem = (Execlists.state g).Mem
        let desc = cfg gs 0x0903u
        let buf = cfg gs 0x0902u
        let size = int (cfg gs 0x0904u) / 4
        let mutable head = int (mem.Read32(Ggtt, desc))
        let tail = int (mem.Read32(Ggtt, desc + 4UL))
        let mutable guard = 0
        if size > 0 && tail < size then
            while head <> tail && guard < 4096 do
                guard <- guard + 1
                let hdr = mem.Read32(Ggtt, buf + uint64 (4 * head))
                let n = int (hdr &&& 0xFFu)
                let fence = hdr >>> 16
                let msg = Array.init n (fun k -> mem.Read32(Ggtt, buf + uint64 (4 * ((head + 1 + k) % size))))
                head <- (head + 1 + n) % size
                gs.H2g <- gs.H2g + 1L
                if n > 0 then
                    let hxg = msg.[0]
                    let typ = (hxg >>> 28) &&& 7u
                    let action = hxg &&& 0xFFFFu
                    let r = handle g gs action msg.[1..]
                    match typ, r with
                    | t, Ok d0 when t = TYPE_REQUEST -> g2h g gs fence [| success d0 |]
                    | t, Error e when t = TYPE_REQUEST || t = TYPE_FAST_REQUEST -> g2h g gs fence [| failure 0u e |]
                    | _ -> ()
            mem.Write32(Ggtt, desc, uint32 head)

/// GuC hwconfig table (KLV: key, length in dwords, values; Mesa
/// intel_hwconfig_types.h): ADL-P GT2, 96 EUs = 1 slice x 6 DSS x 16 EU.
let private hwconfig =
    [| 1u, 1u        // MAX_SLICES_SUPPORTED
       2u, 6u        // MAX_DUAL_SUBSLICES_SUPPORTED
       3u, 16u       // MAX_NUM_EU_PER_DSS
       15u, 7u       // NUM_THREADS_PER_EU
       23u, 1u       // MAX_RCS
       24u, 0u       // MAX_CCS
       25u, 2u       // MAX_VCS
       26u, 1u       // MAX_VECS
       27u, 1u |]    // MAX_COPY_CS
    |> Array.collect (fun (k, v) -> [| k; 1u; v |])

/// MMIO H2G request in GEN11_SOFT_SCRATCH(0..3).
let private processMmio (g: Gpu) (gs: GucState) =
    let r i = g.U32(gs.Scratch + 4 * i)
    let dw0 = r 0
    // dw0 = 0: nothing was written to SOFT_SCRATCH0 (the doorbell is for the CT).
    if gs.Running && dw0 <> 0u && dw0 >>> 31 = 0u && (dw0 >>> 28) &&& 7u = TYPE_REQUEST then
        let action = dw0 &&& 0xFFFFu
        let resp =
            if action = A_SELF_CFG then
                let key = r 1 >>> 16
                let len = r 1 &&& 0xFFFFu
                let v = if len = 2u then (uint64 (r 3) <<< 32) ||| uint64 (r 2) else uint64 (r 2)
                gs.Cfg.[key] <- v
                success 1u
            elif action = A_CONTROL_CTB then
                if r 1 = 1u then
                    let ok = [ 0x0902u; 0x0903u; 0x0904u; 0x0905u; 0x0906u; 0x0907u ] |> List.forall (fun k -> gs.Cfg.ContainsKey k)
                    if ok then gs.CtEnabled <- true; success 0u
                    else failure 0u 0x30u
                else gs.CtEnabled <- false; success 0u
            elif action = 0x4100u then
                // GET_HWCONFIG: size query (size 0) or copy into the GGTT buffer.
                let bytes = uint32 (4 * hwconfig.Length)
                let addr = (uint64 (r 2) <<< 32) ||| uint64 (r 1)
                if r 3 = 0u then success bytes
                elif r 3 < bytes then failure 0u 0x30u
                else
                    let mem = (Execlists.state g).Mem
                    hwconfig |> Array.iteri (fun i v -> mem.Write32(Ggtt, addr + uint64 (4 * i), v))
                    success bytes
            else
                // Any other action is the same request the CT channel carries
                // (i915 uses MMIO once the CT is down, e.g. CLIENT_SOFT_RESET
                // on suspend): payload = SOFT_SCRATCH 1..3.
                match handle g gs action [| r 1; r 2; r 3 |] with
                | Ok data0 -> success data0
                | Error e -> failure 0u e
        g.Put(gs.Scratch, resp)

// ------------------------------------------------------- reset / boot ----

let private resetGt (g: Gpu) (gs: GucState) =
    gs.Status <- GS_MIA_IN_RESET
    gs.Running <- false
    gs.Submission <- false
    gs.CtEnabled <- false
    gs.GucRcMode <- -1
    gs.Cfg.Clear()
    gs.Events.Clear()
    gs.Outbox.Clear()
    gs.Ctxs.Clear()
    gs.RunQ.Clear()
    gs.GucImage <- false
    for i in 0 .. gs.Cur.Length - 1 do
        gs.Cur.[i] <- null
        gs.PreemptAt.[i] <- Int64.MaxValue
    g.Put(gs.Gsi + DMA_CTRL, 0u)
    g.GtPending.[gs.PendingIdx] <- 0u
    g.Put(0x190018, g.U32 0x190018 &&& ~~~(1u <<< gs.IntrBit))
    for e in (Execlists.state g).Engs do
        if onMediaGt g e = gs.Media then e.GucOwned <- false

let reset (g: Gpu) =
    for gs in controllers g do
        gs.HucLoaded <- false
        resetGt g gs

let private boot (g: Gpu) (gs: GucState) =
    for i in 0 .. 13 do gs.Params.[i] <- g.U32(gs.Gsi + SOFT_SCRATCH0 + 4 * (i + 1))
    gs.Submission <- gs.Params.[2] &&& (1u <<< 14) = 0u
    gs.Slpc <- gs.Params.[2] &&& (1u <<< 2) <> 0u
    gs.Running <- true
    gs.Status <- STATUS_READY
    log g gs ($"firmware running: submission={gs.Submission} slpc={gs.Slpc} ads=0x{(gs.Params.[4] >>> 1 &&& 0xFFFFFu) <<< 12:x}")
    if gs.Submission then
        let st = Execlists.state g
        for e in st.Engs do
            if onMediaGt g e = gs.Media then
                if e.Active then Execlists.save g st e
                e.GucOwned <- true

/// uC DMA: copy a CSS-headed image (HuC: HUC_UKERNEL, GuC: UOS_MOVE).
let private dma (g: Gpu) (gs: GucState) (flags: uint32) =
    let mem = (Execlists.state g).Mem
    let src = (uint64 (g.U32(gs.Gsi + DMA_ADDR_0_HIGH) &&& 0xFFFFu) <<< 32) ||| uint64 (g.U32(gs.Gsi + DMA_ADDR_0_LOW))
    let size = int (g.U32(gs.Gsi + DMA_COPY_SIZE))
    let hdr = Array.init 10 (fun i -> mem.Read32(Ggtt, src + uint64 (4 * i)))
    // uc_css_header: module_type, header_size_dw, header_version, module_id,
    // module_vendor 0x8086, date, size_dw, key_size_dw, modulus_size_dw,
    // exponent_size_dw.  header_size_dw = 32 (the 128-byte header proper) +
    // key + modulus + exponent: 0xA1 with 2048-bit RSA (ADL), 0xE1 with
    // 3072-bit RSA (DG2, whose RSA the boot ROM reads from memory).
    let hsz = hdr.[1]
    let valid = hdr.[4] = 0x8086u && hsz >= 0xA1u && hsz - hdr.[7] - hdr.[8] - hdr.[9] = 32u
                && size > 4 * int hsz && int64 hdr.[6] * 4L >= int64 size - 4096L
    let what = if flags &&& HUC_UKERNEL <> 0u then "HuC" elif flags &&& UOS_MOVE <> 0u then "GuC" else "?"
    let verdict = if valid then "ok" else "INVALID"
    log g gs ($"DMA {what} image 0x{src:x} -> WOPCM+0x{g.U32(gs.Gsi + DMA_ADDR_1_LOW):x}, {size} bytes, css header {verdict}")
    if flags &&& HUC_UKERNEL <> 0u then gs.HucLoaded <- valid
    if flags &&& UOS_MOVE <> 0u then
        gs.GucImage <- valid
        if valid then at g gs BOOT_NS (fun () -> if gs.GucImage then boot g gs)
        else gs.Status <- STATUS_RSA_FAILED

// ----------------------------------------------------------- MMIO glue ----

let write (g: Gpu) (reg: int) (v: uint32) : bool =
    let media = g.Desc.HasMediaGt && reg >= MTL_MEDIA_GSI
    let local = if media then reg - MTL_MEDIA_GSI else reg
    if local = GUC_WOPCM_SIZE || local = DMA_GUC_WOPCM_OFFSET then
        let gs = controller g media
        // Write-once: the first write latches and sets bit 0 (SIZE: locked,
        // OFFSET: valid); later writes are ignored until a full reset.
        let old = g.U32 reg
        let keep = if local = GUC_WOPCM_SIZE then 0xFFFFF000u else 0xFFFFC002u
        if old &&& 1u = 0u then g.Put(reg, (v &&& keep) ||| 1u)
        log g gs ($"WOPCM 0x{reg:x} write 0x{v:x}: 0x{old:x} -> 0x{g.U32 reg:x}")
        true
    elif local = DMA_CTRL then
        let gs = controller g media
        let mask = v >>> 16
        let nv = ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu
        g.Put(reg, nv)
        if mask &&& v &&& START_DMA <> 0u then
            at g gs DMA_NS (fun () ->
                dma g gs (g.U32 reg)
                g.Put(reg, g.U32 reg &&& ~~~START_DMA))
        true
    elif reg = GEN11_GUC_HOST_INTERRUPT || (g.Desc.HasMediaGt && reg = MEDIA_GUC_HOST_INTERRUPT) then
        if v &&& 1u <> 0u then
            let gs = controller g (reg = MEDIA_GUC_HOST_INTERRUPT)
            at g gs MMIO_NS (fun () -> processMmio g gs)
            at g gs CT_NS (fun () -> processCt g gs)
        true
    elif local = GUC_STATUS then true
    else false

let read (g: Gpu) (reg: int) : uint32 option =
    if reg = GUC_STATUS then Some (state g).Status
    elif g.Desc.HasMediaGt && reg = MTL_MEDIA_GSI + GUC_STATUS then Some (controller g true).Status
    else None

/// GDRST: the GuC domain (or a full GT reset) resets the microcontroller.
let onGdrst (g: Gpu) (media: bool) (mask: uint32) =
    if mask &&& (GRDOM_GUC ||| 1u) <> 0u then
        let gs = controller g media
        if mask &&& 1u <> 0u then
            gs.HucLoaded <- false
            g.Put(gs.Gsi + HUC_KERNEL_LOAD_INFO, 0u)
        resetGt g gs
        Irq.updateLine g

let nextDue (g: Gpu) =
    match states.TryGetValue g with
    | true, units ->
        let mutable m = Int64.MaxValue
        for gs in units do
            for struct (t, _) in gs.Events do m <- min m t
            if gs.Outbox.Count > 0 then m <- min m (g.CurNs + 50_000L)
        m
    | _ -> Int64.MaxValue

let poll (g: Gpu) =
    match states.TryGetValue g with
    | true, units ->
        for gs in units do
            if gs.Events.Count > 0 then
                let due = gs.Events |> Seq.filter (fun (struct (t, _)) -> t <= g.CurNs) |> Seq.toArray
                gs.Events.RemoveAll(fun (struct (t, _)) -> t <= g.CurNs) |> ignore
                for struct (_, f) in due |> Array.sortBy (fun (struct (t, _)) -> t) do f ()
            if gs.Outbox.Count > 0 then flushOutbox g gs
    | _ -> ()

do Execlists.gucService <- service
