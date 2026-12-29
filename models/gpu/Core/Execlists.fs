/// Gen9 ELSP and Gen12 ELSQ / EXECLIST_CONTROL submission, logical ring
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
/// The Gen9 RCS image also holds the 3D / GPGPU front-end state (pipeline
/// select, base addresses, 3DSTATE_*); the model keeps it in Eng.Frontend(s).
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
    member val Engs =
        enginesOf g |> Array.mapi (fun i d ->
            Eng(d, i, Gen9 = (g.Desc.GraphicsVer = 900), XeHp = (g.Desc.GraphicsVer >= 1255)))

let private states = ConditionalWeakTable<Gpu, GtState>()
let state (g: Gpu) = states.GetValue(g, fun g -> GtState g)

let private CSB_BUF0 = 0x10
// intel_engine.h INTEL_HWS_CSB_WRITE_INDEX, intel_lrc_reg.h GEN8_CSB_ENTRIES.
let private csbEntries (e: Eng) = if e.Gen9 then 6 else 12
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
/// CTX_CTRL_ENGINE_CTX_RESTORE_INHIBIT (CONTEXT_CONTROL).
let private CTX_RESTORE_INHIBIT = 1u

/// Masked registers inside the context image (upper 16 bits select).
let private maskedOff = HashSet [ RING_MI_MODE; RING_CONTEXT_CONTROL; RING_MODE_GEN7; 0xC0 ]

// ---------------------------------------------------------------- CSB ----

let private csbEvent (g: Gpu) (st: GtState) (e: Eng) (lower: uint32) (upper: uint32) =
    let hwsp = uint64 (g.U32(e.Reg RING_HWS_PGA) &&& 0xFFFFF000u)
    let next = (e.CsbWrite + 1) % csbEntries e
    st.Mem.Write32(Ggtt, hwsp + uint64 ((CSB_BUF0 + 2 * next) * 4), lower)
    st.Mem.Write32(Ggtt, hwsp + uint64 ((CSB_BUF0 + 2 * next) * 4 + 4), upper)
    let mmio = if next < 6 then e.Reg(0x370 + 8 * next) else e.Reg(0x3C0 + 8 * (next - 6))
    g.Put(mmio, lower)
    g.Put(mmio + 4, upper)
    e.CsbWrite <- next
    st.Mem.Write32(Ggtt, hwsp + (if e.Gen9 then 0x7CUL else 0xBCUL), uint32 next)
    let p = e.Reg RING_CONTEXT_STATUS_PTR
    g.Put(p, (g.U32 p &&& ~~~0xFu) ||| uint32 next)
    raise g e.Idx GT_CONTEXT_SWITCH_INTERRUPT

let private idOrIdle (desc: uint64 option) = match desc with Some d -> swId d | None -> IDLE_ID

// ------------------------------------------------- context restore/save ----

/// i915 intel_lrc.c gen9_{xcs,rcs}_offsets: fixed slots, absolute MMIO,
/// and no Gen11+ MI_LRI_LRM_CS_MMIO. Validate before executing any LRI:
/// a malformed second packet must not inherit the prior context's PDP.
let private gen9Slots rcs =
    let regs =
        [| 0x244; 0x34; 0x30; 0x38; 0x3C; 0x168; 0x140; 0x110; 0x11C; 0x114; 0x118; 0x1C0; 0x1C4; 0x1C8
           0x3A8; 0x28C; 0x288; 0x284; 0x280; 0x27C; 0x278; 0x274; 0x270
           (if rcs then 0xC8 else 0x200)
           0x28; 0x9C; 0xC0; 0x178; 0x17C; 0x358; 0x170; 0x150; 0x154; 0x158; 0x41C
           for i in 0..31 do 0x600 + 4 * i
           0x68 |]
    regs |> Array.mapi (fun i off ->
        let dw = if i < 14 then 2 + 2*i elif i < 23 then 34 + 2*(i-14) elif i = 23 then 66 else 82 + 2*(i-24)
        struct (dw, off))

let private gen9Rcs = gen9Slots true
let private gen9Xcs = gen9Slots false

let private gen9Image (e: Eng) (d: int -> uint32) =
    let rcs = e.Def.Class = 0
    let expected = if rcs then gen9Rcs else gen9Xcs
    let size = ((d 11 &&& 0x1FF000u) + 4096u)
    if d 0 = 0u && d 1 = 0x1100101Bu && d 33 = 0x11001011u
       && d 65 = (if rcs then 0x11000001u else 0x11001001u)
       && d 81 = 0x11001057u && d 170 = 0x05000000u
       && d 11 &&& 1u <> 0u && d 9 &&& 0xFFFu = 0u
       && d 5 &&& 0x1FFFFCu < size && d 7 < size && d 7 &&& 7u = 0u
       && d 49 < 128u && d 51 &&& 0xFFFu = 0u
       && Array.forall (fun struct (i, off) -> d i = uint32 (e.Reg off)) expected then
        Array.map (fun struct (i, off) -> struct (i, e.Reg off, d (i + 1))) expected
    else [||]

/// Parse the LRI list of a context's register state page:
/// (dword index of the register slot, absolute register, value).
let private parseImage (g: Gpu) (st: GtState) (e: Eng) (lrca: uint64) =
    let page = Array.zeroCreate<byte> 4096
    st.Mem.Read(Ggtt, lrca + 4096UL, page, 0, 4096) |> ignore
    let d (i: int) = BitConverter.ToUInt32(page, 4 * i)
    if e.Gen9 then gen9Image e d else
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

let private hasFrontend (e: Eng) = e.Gen9 && e.Def.Class = 0

/// Move the front-end state of the context being restored from Frontends to
/// the engine. It is used only if the image is still the one it was saved
/// with; an inhibited (new or scrubbed), recycled or rewritten image starts
/// from the defaults. Zero is the timestamp of a newly initialised image, so
/// it never identifies a save.
let private restoreFrontend (e: Eng) (inhibit: bool) (stamp: uint32) =
    let mutable s : Frontend = null
    if not (isNull e.Frontends) && e.Frontends.TryGetValue(e.Lrca, &s) then
        e.Frontends.Remove e.Lrca |> ignore
    e.Frontend <-
        if not (isNull s) && not inhibit && stamp <> 0u && s.Stamp = stamp && s.Space = e.Space then s
        else e.NewFrontend()

/// Move the live front-end state to Frontends; the engine keeps no reference.
let private saveFrontend (e: Eng) (stamp: uint32) =
    if isNull e.Frontends then e.Frontends <- Dictionary<uint64, Frontend>()
    let s = e.Frontend
    s.Render.DropDraw()
    s.Stamp <- stamp
    s.Space <- e.Space
    e.Frontends.[e.Lrca] <- s
    e.Frontend <- null

let restore (g: Gpu) (st: GtState) (e: Eng) (desc: uint64) =
    let lrca = lrcaOf desc
    let slots = parseImage g st e lrca
    if e.Gen9 && slots.Length = 0 then
        log g e ($"invalid Gen9 context image at 0x{lrca:x}")
        e.Hung <- true
        g.Put(e.Reg RING_EIR, g.U32(e.Reg RING_EIR) ||| ERROR_INSTRUCTION)
        if g.U32(e.Reg RING_EMR) &&& ERROR_INSTRUCTION = 0u then raise g e.Idx 8u
    else
    let b = e.Def.Base
    let mutable ctxTs = 0UL
    let mutable inhibit = false
    for struct (_, r, v) in slots do
        let off = r - b
        if off = RING_TIMESTAMP || off = RING_TIMESTAMP + 4 then ()
        elif off = RING_CTX_TIMESTAMP then ctxTs <- uint64 v
        elif maskedOff.Contains off || r = BCS_SWCTRL then
            let m = v >>> 16
            g.Put(r, ((g.U32 r &&& ~~~m) ||| (v &&& m)) &&& 0xFFFFu)
            if off = RING_CONTEXT_CONTROL && hasFrontend e then
                // The inhibit covers this restore only and is not saved back:
                // a driver sets it once, in a new image (gt_intel.fs), and
                // expects later switches to keep the context's state.
                inhibit <- (v &&& m &&& CTX_RESTORE_INHIBIT) <> 0u
                g.Put(r, g.U32 r &&& ~~~CTX_RESTORE_INHIBIT)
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
    if hasFrontend e then restoreFrontend e inhibit (uint32 ctxTs)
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

let ctxTimestamp (e: Eng) (now: int64) = e.CtxTsBase + e.Timestamp(max 0L (now - e.CtxStartNs))

let save (g: Gpu) (st: GtState) (e: Eng) =
    if e.Active then
        syncLive g e
        let b = e.Def.Base
        let img = e.Lrca + 4096UL
        // Same timestamp as the image slot below.
        if hasFrontend e then saveFrontend e (uint32 (ctxTimestamp e e.Time))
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
                    elif maskedOff.Contains off || r = BCS_SWCTRL then (g.U32 r &&& 0xFFFFu) ||| 0xFFFF0000u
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
        if e.Gen9 then e.ElspSlot <- 1 - e.ElspSlot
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
            if e.Gen9 then csbEvent g st e 0x8002u (uint32 (d >>> 32))
            else csbEvent g st e (1u ||| (swId newDesc <<< 15)) (swId d <<< 15)
        | _ ->
            save g st e
            restore g st e newDesc
            if e.Gen9 then
                // gvt/execlist.c: idle->active has no outgoing context.
                if not e.Hung then
                    match cur with
                    | None -> csbEvent g st e 1u 0u
                    | Some old -> csbEvent g st e 2u (uint32 (old >>> 32))
            else csbEvent g st e (1u ||| (swId newDesc <<< 15)) (idOrIdle cur <<< 15)

/// The running context reached its TAIL: switch to the next port or idle.
let private complete (g: Gpu) (st: GtState) (e: Eng) =
    let cur = e.Desc
    save g st e
    if e.PortIdx = 0 && e.Ports.[1] &&& 1UL <> 0UL then
        e.PortIdx <- 1
        let next = e.Ports.[1]
        restore g st e next
        if e.Gen9 then csbEvent g st e 0x14u (uint32 (cur >>> 32))
        else csbEvent g st e (swId next <<< 15) (swId cur <<< 15)
    else
        if e.Gen9 then csbEvent g st e 0x18u (uint32 (cur >>> 32))
        else csbEvent g st e (IDLE_ID <<< 15) (swId cur <<< 15)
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

let private submit (g: Gpu) (e: Eng) (first: uint64) (second: uint64) =
    e.Pending <- [| first; second |]
    e.Submits <- e.Submits + 1L
    if e.Submits <= 3L then
        log g e ($"ELSP load #{e.Submits}: 0x{first:x16} 0x{second:x16} (cmds so far {e.Cmds})")
    kick g e (g.CurNs + LATENCY_NS)

/// EXECLIST_CONTROL load: latch the submit queue.
let load (g: Gpu) (e: Eng) =
    let port (n: int) =
        (uint64 (g.U32(e.Reg(EXECLIST_SQ + 8 * n + 4))) <<< 32) ||| uint64 (g.U32(e.Reg(EXECLIST_SQ + 8 * n)))
    submit g e (port 0) (port 1)

/// intel_execlists_submission.c execlists_submit_ports: port 1 high/low
/// then port 0 high/low, all to base+0x230. Only a complete pair submits.
let private elsp (g: Gpu) (e: Eng) (v: uint32) =
    if g.U32(e.Reg RING_MODE_GEN7) &&& 0x8000u <> 0u then
        match e.ElspDword with
        | 0 | 2 -> e.ElspHigh <- v
        | 1 -> e.ElspPort1 <- (uint64 e.ElspHigh <<< 32) ||| uint64 v
        | _ ->
            let first = (uint64 e.ElspHigh <<< 32) ||| uint64 v
            // i915 execlists_update_context sets EU priority [10:9] on
            // render engines even before Gen12. 0/1/2 = low/normal/high.
            // Require privileged 48-bit PPGTT and a 21-bit context ID.
            let valid d =
                let priority = (d >>> 9) &&& 3UL
                d &&& 0x9D9UL = 0x119UL && d >>> 53 = 0UL
                && (priority = 0UL || (e.Def.Class = 0 && priority < 3UL))
            if isNull e.Pending && valid first && (e.ElspPort1 = 0UL || valid e.ElspPort1) then
                submit g e first e.ElspPort1
            else
                let why = if isNull e.Pending then "invalid descriptor" else "queue full"
                log g e ($"Gen9 ELSP {why}: 0x{first:x16} 0x{e.ElspPort1:x16}")
        e.ElspDword <- (e.ElspDword + 1) &&& 3

/// Reset the engines in a GDRST domain mask (bit 0 = full GT).
let reset (g: Gpu) (mask: uint32) =
    let st = state g
    for e in st.Engs do
        if mask &&& 1u <> 0u || mask &&& e.Def.ResetBit <> 0u then
            if e.Active || e.Hung then log g e "reset"
            // The loaded context's front-end state is lost with the reset. It
            // has no entry in e.Frontends (restore took it), so a resubmission
            // starts from the defaults. The entries there belong to innocent,
            // switched-out contexts and stay.
            if e.Active && hasFrontend e then e.Frontend <- null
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
            e.ElspDword <- 0
            e.ElspSlot <- 1
            if e.Gen9 then g.Put(e.Reg RING_MODE_GEN7, 0u)
            e.CsbWrite <- csbEntries e - 1
            e.Time <- g.CurNs
            e.NextDue <- Int64.MaxValue
            for off in [ RING_HEAD; RING_TAIL; RING_START; RING_CTL; RING_ACTHD; RING_ACTHD_UDW; RING_EIR; RING_ESR
                         RING_IPEHR; RING_IPEIR; RING_BBADDR; RING_BBADDR_UDW; RING_BB_STATE; RING_MI_MODE ] do
                g.Put(e.Reg off, 0u)
            g.Put(e.Reg RING_CONTEXT_STATUS_PTR, uint32 e.CsbWrite * 0x101u)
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
    elif e.Gen9 && off = 0x230 then elsp g e v; true
    elif e.Gen9 && (off = EXECLIST_CONTROL || (off >= EXECLIST_SQ && off < EXECLIST_SQ + 16)) then true
    elif off = EXECLIST_CONTROL then
        if v &&& 1u <> 0u then load g e
        g.Put(reg, 0u)
        true
    elif off = RING_CONTEXT_STATUS_PTR then
        let mask = v >>> 16
        let nv = ((g.U32 reg &&& ~~~mask) ||| (v &&& mask)) &&& 0xFFFFu
        g.Put(reg, nv)
        let ptrMask = if e.Gen9 then 7u else 15u
        if mask &&& ptrMask <> 0u then e.CsbWrite <- int (nv &&& ptrMask) % csbEntries e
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
        | o when o = RING_EXECLIST_STATUS_LO && e.Gen9 ->
            // gvt/execlist.h execlist_status_format: list pointers, queue
            // full, active/valid list bits and current active element.
            let slot = e.ElspSlot
            let pointers = uint32 (slot ||| ((1-slot) <<< 1))
            let active = if not e.Active then 0u else (0x40010u >>> slot) ||| (uint32 e.PortIdx <<< 14)
            Some (pointers ||| active ||| (if isNull e.Pending then 0u else 4u))
        | o when o = RING_EXECLIST_STATUS_LO -> Some(if e.Active then 1u ||| (uint32 e.PortIdx <<< 4) else 0u)
        | o when o = RING_TIMESTAMP -> Some(uint32 (e.Timestamp g.CurNs))
        | o when o = RING_TIMESTAMP + 4 -> Some(uint32 (e.Timestamp g.CurNs >>> 32))
        | o when o = RING_CTX_TIMESTAMP && e.Active -> Some(uint32 (ctxTimestamp e g.CurNs))
        | _ -> None
