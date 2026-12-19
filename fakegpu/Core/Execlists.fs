/// Gen12 execlists submission (ELSQ / EXECLIST_CONTROL), logical ring
/// context restore and save, the context status buffer (CSB) in the engine
/// status page, preemption at arbitration points, lite restore, engine
/// stop (STOP_RING / MODE_IDLE) and engine / GT reset through GDRST.
///
/// Context image (intel_lrc.c): page 0 = PPHWSP, page 1 = register state, an
/// MI_LOAD_REGISTER_IMM list (i915 writes the offsets with set_offsets()).
/// The hardware restores by executing that list and saves by writing the
/// current values back into the same slots; INDIRECT_CTX (size-limited) and
/// BB_PER_CTX_PTR buffers run after the restore.  A context preempted inside
/// a batch resumes there (the hardware keeps the batch state in the image).
///
/// CSB entry (gen12, intel_execlists_submission.c): lower dword bit 0 =
/// switched to new queue, bits 15-25 sw context id switched to (0x7FF =
/// idle); upper dword bits 0-3 switch detail (left 0: not specified in the
/// sources we have, i915 ignores it), 15-25 sw context id switched away from.  Twelve entries at HWSP dword 0x10,
/// write pointer at HWSP dword 0x2F and RING_CONTEXT_STATUS_PTR[3:0].
module FakeGpu.Execlists

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Ppgtt
open FakeGpu.Cs

type GtState(g: Gpu) =
    member val Mem = GtMem(g)
    member val Engs = enginesOf g |> Array.mapi (fun i d -> Eng(d, i, XeHp = (g.Desc.GraphicsVer >= 1255)))

let private states = ConditionalWeakTable<Gpu, GtState>()
let state (g: Gpu) = states.GetValue(g, fun g -> GtState g)

let private CSB_BUF0 = 0x10
let private CSB_WRITE_INDEX = 0x2F
let private CSB_ENTRIES = 12
let private IDLE_ID = 0x7FFu
/// ELSP load to first command, and the scheduling quantum of a busy engine.
let private LATENCY_NS = 1000L
let private QUANTUM_NS = 10_000L
let private POLL_MAX_NS = 100_000L

let private log (g: Gpu) (e: Eng) (msg: string) =
    if e.LogCount < 64 then
        e.LogCount <- e.LogCount + 1
        g.Log($"[vfio-fakegpu] i915 gt {e.Def.Name} " + msg)

let swId (desc: uint64) = uint32 (desc >>> 37) &&& 0x7FFu
let lrcaOf (desc: uint64) = desc &&& 0xFFFFF000UL
let private CTX_DESC_FORCE_RESTORE = 4UL

/// Masked registers inside the context image (upper 16 bits select).
let private maskedOff = HashSet [ RING_MI_MODE; RING_CONTEXT_CONTROL; RING_MODE_GEN7; 0xC0 ]

// ---------------------------------------------------------------- CSB ----

let private csbEvent (g: Gpu) (st: GtState) (e: Eng) (lower: uint32) (upper: uint32) =
    let hwsp = uint64 (g.U32(e.Reg RING_HWS_PGA) &&& 0xFFFFF000u)
    let next = (e.CsbWrite + 1) % CSB_ENTRIES
    st.Mem.Write32(Ggtt, hwsp + uint64 ((CSB_BUF0 + 2 * next) * 4), lower)
    st.Mem.Write32(Ggtt, hwsp + uint64 ((CSB_BUF0 + 2 * next) * 4 + 4), upper)
    let mmio = if next < 6 then e.Reg(0x370 + 8 * next) else e.Reg(0x3C0 + 8 * (next - 6))
    g.Put(mmio, lower)
    g.Put(mmio + 4, upper)
    e.CsbWrite <- next
    st.Mem.Write32(Ggtt, hwsp + uint64 (CSB_WRITE_INDEX * 4), uint32 next)
    let p = e.Reg RING_CONTEXT_STATUS_PTR
    g.Put(p, (g.U32 p &&& ~~~0xFu) ||| uint32 next)
    raise g e.Idx GT_CONTEXT_SWITCH_INTERRUPT

let private idOrIdle (desc: uint64 option) = match desc with Some d -> swId d | None -> IDLE_ID

// ------------------------------------------------- context restore/save ----

/// Parse the LRI list of a context's register state page:
/// (dword index of the register slot, absolute register, value).
let private parseImage (g: Gpu) (st: GtState) (e: Eng) (lrca: uint64) =
    let page = Array.zeroCreate<byte> 4096
    st.Mem.Read(Ggtt, lrca + 4096UL, page, 0, 4096) |> ignore
    let d (i: int) = BitConverter.ToUInt32(page, 4 * i)
    let slots = ResizeArray<struct (int * int * uint32)>()
    let mutable i = 0
    let mutable go = true
    while go && i < 1024 do
        let c = d i
        if c = 0u then i <- i + 1
        elif c >>> 29 = 0u && (c >>> 23) &&& 0x3Fu = 0x22u then
            let n = int ((c &&& 0xFFu) + 1u) / 2
            let csRel = c &&& (1u <<< 19) <> 0u
            for k in 0 .. n - 1 do
                let ri = i + 1 + 2 * k
                if ri + 1 < 1024 then
                    let r = d ri
                    let abs = if csRel then e.Def.Base + int (r &&& 0xFFCu) else int (r &&& 0x7FFFFCu)
                    slots.Add(struct (ri, abs, d (ri + 1)))
            i <- i + 1 + 2 * n
        else go <- false
    slots.ToArray()

let syncLive (g: Gpu) (e: Eng) =
    g.Put(e.Reg RING_HEAD, e.Head)
    let a = acthd e
    g.Put(e.Reg RING_ACTHD, uint32 a)
    g.Put(e.Reg RING_ACTHD_UDW, uint32 (a >>> 32))
    if e.Frames.Count > 0 then
        let f = e.Frames.Peek()
        g.Put(e.Reg RING_BBADDR, uint32 f.Va)
        g.Put(e.Reg RING_BBADDR_UDW, uint32 (f.Va >>> 32))
        g.Put(e.Reg RING_BB_STATE, (match f.Space with Ggtt -> 0u | _ -> 1u <<< 5))

let restore (g: Gpu) (st: GtState) (e: Eng) (desc: uint64) =
    let lrca = lrcaOf desc
    let slots = parseImage g st e lrca
    let b = e.Def.Base
    let mutable ctxTs = 0UL
    for struct (_, r, v) in slots do
        let off = r - b
        if off = RING_TIMESTAMP || off = RING_TIMESTAMP + 4 then ()
        elif off = RING_CTX_TIMESTAMP then ctxTs <- uint64 v
        elif maskedOff.Contains off then
            let m = v >>> 16
            g.Put(r, ((g.U32 r &&& ~~~m) ||| (v &&& m)) &&& 0xFFFFu)
        elif r >= 0 && int64 r + 4L <= g.Bar0Len && r < Regs.I915_GGTT_BASE then g.Put(r, v)
    e.Slots <- slots |> Array.map (fun (struct (i, r, _)) -> struct (i, r))
    e.Desc <- desc
    e.Lrca <- lrca
    e.Active <- true
    e.Hung <- false
    e.Waiting <- false
    e.SemIrqSent <- false
    e.PollNs <- 1000L
    e.SetPred <- 0u
    e.Frames.Clear()
    e.WaQueue.Clear()
    e.RingStart <- uint64 (g.U32(e.Reg RING_START) &&& 0xFFFFF000u)
    let ctl = g.U32(e.Reg RING_CTL)
    e.RingSize <- int (((ctl >>> 12) &&& 0x1FFu) + 1u) * 4096
    e.Head <- g.U32(e.Reg RING_HEAD) &&& 0x1FFFFCu
    e.Tail <- g.U32(e.Reg RING_TAIL) &&& 0x1FFFF8u
    if int e.Head >= e.RingSize then e.Head <- e.Head % uint32 e.RingSize
    if int e.Tail >= e.RingSize then e.Tail <- e.Tail % uint32 e.RingSize
    let pml4 = (uint64 (g.U32(e.Reg 0x274)) <<< 32) ||| uint64 (g.U32(e.Reg 0x270))
    if (desc >>> 3) &&& 3UL <> 3UL then
        log g e ($"context 0x{lrca:x}: addressing mode {(desc >>> 3) &&& 3UL} (only 48-bit 4-level PPGTT is modelled)")
    e.Space <- Ppgtt(pml4 &&& 0x0000_FFFF_FFFF_F000UL)
    e.CtxTsBase <- ctxTs
    e.CtxStartNs <- e.Time
    e.Arb <- true
    // Resume a batch interrupted by preemption (same ring position).
    match e.Saved.TryGetValue lrca with
    | true, s ->
        e.Saved.Remove lrca |> ignore
        if s.Head = e.Head then
            for f in List.rev s.Frames do e.Frames.Push f
            e.Arb <- s.Arb
    | _ -> ()
    // Workaround batch buffers run at the end of the restore.
    if e.Frames.Count = 0 then
        let ind = g.U32(e.Reg 0x1C4)
        if ind &&& 0x3Fu <> 0u then
            let a = uint64 (ind &&& ~~~0x3Fu)
            e.WaQueue.Enqueue(Frame(a, Ggtt, true, a + uint64 (ind &&& 0x3Fu) * 64UL))
        let per = g.U32(e.Reg 0x1C0)
        if per &&& 1u <> 0u then e.WaQueue.Enqueue(Frame(uint64 (per &&& 0xFFFFF000u), Ggtt, true, 0UL))
    syncLive g e

let ctxTimestamp (e: Eng) (now: int64) = e.CtxTsBase + tsTicks (max 0L (now - e.CtxStartNs))

let save (g: Gpu) (st: GtState) (e: Eng) =
    if e.Active then
        syncLive g e
        let b = e.Def.Base
        let img = e.Lrca + 4096UL
        for struct (i, r) in e.Slots do
            let off = r - b
            // RING_TAIL is not written back: the driver owns the image's tail
            // (it updates it before every ELSP, possibly while this context is
            // still running and about to be preempted; i915 asserts
            // lrc_reg_state[CTX_RING_TAIL] == ring->tail at each submission).
            // Writing the stale register here dropped requests merged into a
            // preempted context's resubmission (i915_pm_rps@waitboost hang).
            if off <> RING_TAIL then
                let v =
                    if off = RING_CTX_TIMESTAMP then uint32 (ctxTimestamp e e.Time)
                    elif maskedOff.Contains off then (g.U32 r &&& 0xFFFFu) ||| 0xFFFF0000u
                    elif r >= 0 && int64 r + 4L <= g.Bar0Len && r < Regs.I915_GGTT_BASE then g.U32 r
                    else 0u
                st.Mem.Write32(Ggtt, img + uint64 (4 * (i + 1)), v)
        if e.Frames.Count > 0 then
            let frames = [ for f in e.Frames -> Frame(f.Va, f.Space, f.Priv, f.Limit) ]
            e.Saved.[e.Lrca] <- { Head = e.Head; Frames = frames; Arb = e.Arb }
        e.Active <- false
        e.Frames.Clear()
        e.WaQueue.Clear()
        e.Waiting <- false

// ------------------------------------------------------- scheduling ----

/// Take the pending ELSP submission (engine at an arbitration point or idle).
let private takePending (g: Gpu) (st: GtState) (e: Eng) =
    let ports = e.Pending
    e.Pending <- null
    let valid = ports |> Array.filter (fun d -> d &&& 1UL <> 0UL)
    if valid.Length = 0 then ()
    else
        let newDesc = valid.[0]
        let cur = if e.Active then Some e.Desc else None
        e.Ports <- [| valid.[0]; (if valid.Length > 1 then valid.[1] else 0UL) |]
        e.PortIdx <- 0
        match cur with
        | Some d when lrcaOf d = lrcaOf newDesc && newDesc &&& CTX_DESC_FORCE_RESTORE = 0UL ->
            // Lite restore: sample the new RING_TAIL from the image.
            let tailSlot = e.Slots |> Array.tryFind (fun (struct (_, r)) -> r = e.Reg RING_TAIL)
            match tailSlot with
            | Some(struct (i, _)) ->
                let t = st.Mem.Read32(Ggtt, e.Lrca + 4096UL + uint64 (4 * (i + 1))) &&& 0x1FFFF8u
                e.Tail <- t % uint32 e.RingSize
                g.Put(e.Reg RING_TAIL, e.Tail)
            | None -> ()
            e.Desc <- newDesc
            csbEvent g st e (1u ||| (swId newDesc <<< 15)) (swId d <<< 15)
        | _ ->
            save g st e
            restore g st e newDesc
            csbEvent g st e (1u ||| (swId newDesc <<< 15)) (idOrIdle cur <<< 15)

/// The running context reached its TAIL: switch to the next port or idle.
let private complete (g: Gpu) (st: GtState) (e: Eng) =
    let cur = e.Desc
    save g st e
    if e.PortIdx = 0 && e.Ports.[1] &&& 1UL <> 0UL then
        e.PortIdx <- 1
        let next = e.Ports.[1]
        restore g st e next
        csbEvent g st e (swId next <<< 15) (swId cur <<< 15)
    else
        csbEvent g st e (IDLE_ID <<< 15) (swId cur <<< 15)
        e.Ports <- [| 0UL; 0UL |]

/// GuC firmware scheduler (Guc.fs) for engines it owns.
let mutable gucService : Gpu -> GtState -> Eng -> int64 -> unit = fun _ _ _ _ -> ()

/// Run one engine up to the model time `now`.
let service (g: Gpu) (st: GtState) (e: Eng) (now: int64) =
  if e.GucOwned then gucService g st e now
  else
      let mutable go = true
      let mutable guard = 0
      e.NextDue <- Int64.MaxValue
      while go do
          guard <- guard + 1
          if guard > 10000 then
              e.NextDue <- e.Time + QUANTUM_NS
              go <- false
          elif not e.Active then
              if not (isNull e.Pending) && not e.Hung then
                  e.Time <- max e.Time now
                  takePending g st e
              else go <- false
          elif e.Hung || g.U32(e.Reg RING_MI_MODE) &&& STOP_RING <> 0u then
              syncLive g e
              go <- false
          else
              let wasWaiting = e.Waiting
              match run g st.Mem e now (fun () -> not (isNull e.Pending)) with
              | Budget ->
                  syncLive g e
                  e.NextDue <- e.Time + QUANTUM_NS
                  go <- false
              | ArbPoint -> takePending g st e
              | Blocked ->
                  if not (isNull e.Pending) then takePending g st e
                  else
                      e.PollNs <- (if wasWaiting then min POLL_MAX_NS (e.PollNs * 2L) else 1000L)
                      e.Time <- max e.Time now + e.PollNs
                      e.NextDue <- e.Time
                      syncLive g e
                      go <- false
              | Tail ->
                  if not (isNull e.Pending) then takePending g st e
                  else complete g st e
              | Halted ->
                  syncLive g e
                  go <- false

/// Earliest time any engine needs to run.
let nextDue (g: Gpu) =
    match states.TryGetValue g with
    | true, st -> st.Engs |> Array.fold (fun m e -> min m e.NextDue) Int64.MaxValue
    | _ -> Int64.MaxValue

let poll (g: Gpu) =
    match states.TryGetValue g with
    | true, st ->
        st.Mem.BeginSlice()
        for e in st.Engs do
            if e.NextDue <= g.CurNs then service g st e g.CurNs
    | _ -> ()

// ---------------------------------------------------- MMIO interface ----

let private kick (g: Gpu) (e: Eng) (t: int64) = e.NextDue <- min e.NextDue t

/// EXECLIST_CONTROL load: latch the submit queue.
let load (g: Gpu) (e: Eng) =
    let port (n: int) =
        (uint64 (g.U32(e.Reg(EXECLIST_SQ + 8 * n + 4))) <<< 32) ||| uint64 (g.U32(e.Reg(EXECLIST_SQ + 8 * n)))
    e.Pending <- [| port 0; port 1 |]
    e.Submits <- e.Submits + 1L
    if e.Submits <= 3L then
        log g e ($"ELSP load #{e.Submits}: 0x{port 0:x16} 0x{port 1:x16} (cmds so far {e.Cmds})")
    kick g e (g.CurNs + LATENCY_NS)

/// Reset the engines in a GDRST domain mask (bit 0 = full GT).
let reset (g: Gpu) (mask: uint32) =
    let st = state g
    for e in st.Engs do
        if mask &&& 1u <> 0u || mask &&& e.Def.ResetBit <> 0u then
            if e.Active || e.Hung then log g e "reset"
            e.Active <- false
            e.Hung <- false
            e.Pending <- null
            e.Frames.Clear()
            e.WaQueue.Clear()
            e.Waiting <- false
            // e.Saved stands in for the batch state (BB_ADDR / BB_STATE) held in
            // each context's own image: an engine reset does not touch other
            // contexts' images, so a preempted (innocent) context resubmitted
            // after the reset resumes inside its batch.  A context i915 rewinds
            // (the guilty one) comes back with a different RING_HEAD and drops
            // its entry in restore.
            e.Ports <- [| 0UL; 0UL |]
            e.PortIdx <- 0
            e.SetPred <- 0u
            e.CsbWrite <- CSB_ENTRIES - 1
            e.Time <- g.CurNs
            e.NextDue <- Int64.MaxValue
            for off in [ RING_HEAD; RING_TAIL; RING_START; RING_CTL; RING_ACTHD; RING_ACTHD_UDW; RING_EIR; RING_ESR
                         RING_IPEHR; RING_IPEIR; RING_BBADDR; RING_BBADDR_UDW; RING_BB_STATE; RING_MI_MODE ] do
                g.Put(e.Reg off, 0u)
            g.Put(e.Reg RING_CONTEXT_STATUS_PTR, uint32 (CSB_ENTRIES - 1) ||| (uint32 (CSB_ENTRIES - 1) <<< 8))
            g.GtPending.[e.Idx] <- 0u
    st.Mem.InvalidateTlb()

/// MODE_IDLE: no context, or stopped (STOP_RING) at a command boundary
/// (a CS halted on an error is stopped too).
let isIdle (g: Gpu) (e: Eng) =
    not e.Active || g.U32(e.Reg RING_MI_MODE) &&& STOP_RING <> 0u

let engineAt (g: Gpu) (reg: int) =
    enginesOf g |> Array.tryFindIndex (fun d -> reg >= d.Base && reg < d.Base + 0x1000)

/// Engine-range register write; false if not handled here.
let write (g: Gpu) (idx: int) (reg: int) (v: uint32) : bool =
    let st = state g
    let e = st.Engs.[idx]
    let off = reg - e.Def.Base
    if off = RING_MI_MODE then
        let mask = v >>> 16
        let nv = ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu &&& ~~~MODE_IDLE
        let wasStopped = g.U32 reg &&& STOP_RING <> 0u
        g.Put(reg, nv)
        if wasStopped && nv &&& STOP_RING = 0u then kick g e g.CurNs
        true
    elif off = EXECLIST_CONTROL then
        if v &&& 1u <> 0u then load g e
        g.Put(reg, 0u)
        true
    elif off = RING_CONTEXT_STATUS_PTR then
        let mask = v >>> 16
        let nv = ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu
        g.Put(reg, nv)
        if mask &&& 0xFu <> 0u then e.CsbWrite <- int (nv &&& 0xFu) % CSB_ENTRIES
        true
    elif off = RING_CTX_TIMESTAMP then
        e.CtxTsBase <- uint64 v
        e.CtxStartNs <- (if e.Active then e.Time else g.CurNs)
        g.Put(reg, v)
        true
    elif off = RING_EIR then
        g.Put(reg, g.U32 reg &&& ~~~v)                       // write 1 to clear
        true
    elif off = RING_MODE_GEN7 || off = RING_CONTEXT_CONTROL then
        let mask = v >>> 16
        g.Put(reg, ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu)
        true
    elif reg = BCS_SWCTRL then
        let mask = v >>> 16
        g.Put(reg, ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu)
        true
    else false

/// Live engine register reads.
let read (g: Gpu) (idx: int) (reg: int) : uint32 option =
    match states.TryGetValue g with
    | false, _ ->
        if reg - (enginesOf g).[idx].Base = RING_MI_MODE then Some(g.U32 reg ||| MODE_IDLE) else None
    | true, st ->
        let e = st.Engs.[idx]
        match reg - e.Def.Base with
        | o when o = RING_MI_MODE -> Some(g.U32 reg ||| (if isIdle g e then MODE_IDLE else 0u))
        | o when o = RING_HEAD && e.Active -> Some e.Head
        | o when o = RING_TAIL && e.Active -> Some e.Tail
        | o when o = RING_ACTHD && e.Active -> Some(uint32 (acthd e))
        | o when o = RING_ACTHD_UDW && e.Active -> Some(uint32 (acthd e >>> 32))
        | o when o = RING_EXECLIST_STATUS_HI -> Some(if e.Active then uint32 (e.Desc >>> 32) else 0u)
        | o when o = RING_EXECLIST_STATUS_LO -> Some(if e.Active then 1u ||| (uint32 e.PortIdx <<< 4) else 0u)
        | o when o = RING_TIMESTAMP -> Some(uint32 (tsTicks g.CurNs))
        | o when o = RING_TIMESTAMP + 4 -> Some(uint32 (tsTicks g.CurNs >>> 32))
        | o when o = RING_CTX_TIMESTAMP && e.Active -> Some(uint32 (ctxTimestamp e g.CurNs))
        | _ -> None
