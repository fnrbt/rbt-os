/// Time-driven display engine: pipe vblanks, flip latching and the DSB
/// (Display State Buffer) command processor.  All state advances lazily to
/// the model clock in `advance`; the clock's one-shot timers only make sure
/// `advance` runs when something observable (an interrupt, a DSB step) is due.
module FakeGpu.Engine

open System
open FakeGpu.Regs

// ---------------------------------------------------------------- DSB ----

let dsbBase (pipe: int) (id: int) = I915_DSB_BASE + pipe * I915_DSB_PIPE_STRIDE + id * I915_DSB_ID_STRIDE

/// (pipe, id, offset) if `reg` lies in a DSB instance's register block.
let dsbOf (reg: int) =
    let rel = reg - I915_DSB_BASE
    if rel < 0 || rel >= 4 * I915_DSB_PIPE_STRIDE then None
    else
        let pipe = rel / I915_DSB_PIPE_STRIDE
        let inPipe = rel % I915_DSB_PIPE_STRIDE
        let id = inPipe / I915_DSB_ID_STRIDE
        if id >= I915_DSB_ID_COUNT then None else Some(pipe, id, inPipe % I915_DSB_ID_STRIDE)

let private dsbScanlineIn (lo: int) (hi: int) (dsl: int) =
    if lo <= hi then dsl >= lo && dsl <= hi else dsl >= lo || dsl <= hi

/// Time at which a DSB wait completes, if it is time-determined.
let private readyAt (g: Gpu) (e: DsbEngine) : int64 option =
    let ps = g.Pipes.[e.Pipe]
    let now = g.CurNs
    match e.Wait with
    | NoWait -> Some now
    | Until t -> Some t
    | PollRetry(at = t) -> Some t
    | StartVblank | Vblanks _ -> if ps.Enabled then None else Some now
    | DslIn(lo, hi) ->
        if not ps.Enabled || dsbScanlineIn lo hi (Timing.dslAt ps now) then Some now
        else Some(Timing.timeOfDsl ps now lo)
    | DslOut(lo, hi) ->
        if not ps.Enabled || not (dsbScanlineIn lo hi (Timing.dslAt ps now)) then Some now
        else Some(Timing.timeOfDsl ps now ((hi + 1) % ps.Vtotal))

let private setBusy (g: Gpu) (e: DsbEngine) (busy: bool) =
    let c = dsbBase e.Pipe e.Id + I915_DSB_CTRL_OFF
    g.Put(c, (g.U32 c &&& ~~~I915_DSB_CTRL_BUSY) ||| (if busy then I915_DSB_CTRL_BUSY else 0u))

let private dsbInterrupt (g: Gpu) (e: DsbEngine) (status: uint32) (enable: uint32) =
    let r = dsbBase e.Pipe e.Id + I915_DSB_INTERRUPT_OFF
    let v = g.U32 r
    g.Put(r, v ||| status)
    if v &&& enable <> 0u then Irq.pipeEvent g e.Pipe (I915_GEN12_DSB_INT e.Id) |> ignore

let private stop (g: Gpu) (e: DsbEngine) =
    e.Running <- false
    e.Wait <- NoWait
    setBusy g e false

let private mmio (g: Gpu) (reg: int) (value: uint32) (byteEn: uint32) =
    if int64 reg + 4L <= g.Bar0Len then
        let mask =
            (if byteEn &&& 1u <> 0u then 0x000000FFu else 0u) ||| (if byteEn &&& 2u <> 0u then 0x0000FF00u else 0u)
            ||| (if byteEn &&& 4u <> 0u then 0x00FF0000u else 0u) ||| (if byteEn &&& 8u <> 0u then 0xFF000000u else 0u)
        let v = if mask = 0xFFFFFFFFu then value else (g.ReadReg reg &&& ~~~mask) ||| (value &&& mask)
        g.Emit("dsb_mmio", [ "region", box 0; "off", box (int64 reg); "len", box 4
                             "val", box (Gpu.hexOf (BitConverter.GetBytes v)) ])
        g.WriteReg reg v

/// Execute instructions until the program ends or blocks on a wait.
let rec run (g: Gpu) (e: DsbEngine) =
    let mutable data : byte[] = null
    let mutable dataBase = 0u
    let fetch (pc: uint32) (n: int) =
        if isNull data || pc < dataBase || pc + uint32 n > dataBase + uint32 data.Length then
            data <- (match Ggtt.ggttRead g (int64 pc) (int (e.Tail - pc)) with Some d -> d | None -> [||])
            dataBase <- pc
        if pc + uint32 n <= dataBase + uint32 data.Length then Some(int (pc - dataBase)) else None
    let cur = dsbBase e.Pipe e.Id + I915_DSB_CURRENT_HEAD_OFF
    let mutable go = true
    while go && e.Running && e.Wait = NoWait do
        if e.Pc >= e.Tail then
            go <- false
            stop g e
        else
            match fetch e.Pc 8 with
            | None ->
                // Instruction fetch through an unmapped GGTT page: GTT fault.
                g.Log($"[vfio-fakegpu] i915 dsb pipe={pipeName e.Pipe} id={e.Id} fetch fault at 0x{e.Pc:x}")
                dsbInterrupt g e I915_DSB_INT_GTT_FAULT_STATUS (1u <<< 19)
                go <- false
                stop g e
            | Some p ->
                let ldw = BitConverter.ToUInt32(data, p)
                let udw = BitConverter.ToUInt32(data, p + 4)
                let opcode = udw >>> I915_DSB_OPCODE_SHIFT
                let reg = int (udw &&& I915_DSB_REG_VALUE_MASK)
                let mutable next = e.Pc + 8u
                if opcode = I915_DSB_OPCODE_MMIO_WRITE then
                    mmio g reg ldw ((udw >>> I915_DSB_BYTE_EN_SHIFT) &&& 0xFu)
                elif opcode = I915_DSB_OPCODE_INDEXED_WRITE then
                    // Every value goes to the same (auto-incrementing) register.
                    let count = ldw
                    let padded = (count + 1u) &&& ~~~1u
                    match fetch e.Pc (8 + int (min padded 0x100000u) * 4) with
                    | Some p when count <= 0x100000u ->
                        for i in 0 .. int count - 1 do
                            mmio g reg (BitConverter.ToUInt32(data, p + 8 + 4 * i)) 0xFu
                    | _ -> ()
                    next <- e.Pc + 8u + padded * 4u
                elif opcode = I915_DSB_OPCODE_WAIT_USEC then
                    e.Wait <- Until(g.CurNs + int64 ldw * 1000L)
                elif opcode = I915_DSB_OPCODE_WAIT_VBLANKS then
                    if ldw > 0u then e.Wait <- Vblanks(int ldw)
                elif opcode = I915_DSB_OPCODE_WAIT_DSL_IN || opcode = I915_DSB_OPCODE_WAIT_DSL_OUT then
                    let lo = int (ldw &&& 0xFFFFFu)
                    let hi = int ((ldw >>> 20) ||| ((udw &&& 0xFFFFFu) <<< 12))
                    e.Wait <- (if opcode = I915_DSB_OPCODE_WAIT_DSL_IN then DslIn(lo, hi) else DslOut(lo, hi))
                elif opcode = I915_DSB_OPCODE_INTERRUPT then
                    dsbInterrupt g e I915_DSB_INT_PROG_STATUS I915_DSB_INT_PROG_EN
                elif opcode = I915_DSB_OPCODE_POLL then
                    let b = dsbBase e.Pipe e.Id
                    let func = g.U32(b + I915_DSB_POLLFUNC_OFF)
                    let mask = g.U32(b + I915_DSB_POLLMASK_OFF)
                    let waitNs = int64 ((func >>> 23) &&& 0xFFu) * 1000L
                    let count = int ((func >>> 15) &&& 0xFFu)
                    if (g.ReadReg reg &&& mask) <> (ldw &&& mask) then
                        e.Wait <- PollRetry(reg, mask, ldw, count, waitNs, g.CurNs + waitNs)
                // NOOP, WAIT_SCANLINE (pre-display-12 only), GOSUB (display 30+ only): no effect
                e.Pc <- next
                g.Put(cur, e.Pc)
                // A wait that is already satisfied does not block.
                match e.Wait with
                | NoWait -> ()
                | PollRetry _ -> ()
                | _ ->
                    match readyAt g e with
                    | Some t when t <= g.CurNs -> e.Wait <- NoWait
                    | _ -> ()

/// Re-check a blocked DSB at the current time; resume it if ready.
let private poll (g: Gpu) (e: DsbEngine) =
    if e.Running then
        match e.Wait with
        | PollRetry(reg, mask, value, left, waitNs, t) when t <= g.CurNs ->
            if (g.ReadReg reg &&& mask) = (value &&& mask) then e.Wait <- NoWait; run g e
            elif left <= 1 then
                dsbInterrupt g e I915_DSB_INT_POLL_ERR_STATUS (1u <<< 17)
                e.Wait <- NoWait
                run g e
            else e.Wait <- PollRetry(reg, mask, value, left - 1, waitNs, g.CurNs + waitNs)
        | PollRetry _ -> ()
        | _ ->
            match readyAt g e with
            | Some t when t <= g.CurNs -> e.Wait <- NoWait; run g e
            | _ -> ()

let private start (g: Gpu) (e: DsbEngine) =
    let b = dsbBase e.Pipe e.Id
    let head = g.U32(b + I915_DSB_HEAD_OFF)
    let tail = g.U32(b + I915_DSB_TAIL_OFF)
    let ctrl = g.U32(b + I915_DSB_CTRL_OFF)
    e.Pc <- head
    e.Tail <- tail
    e.Running <- true
    e.Wait <- (if ctrl &&& I915_DSB_CTRL_WAIT_FOR_VBLANK <> 0u then StartVblank else NoWait)
    setBusy g e true
    g.Put(b + I915_DSB_CURRENT_HEAD_OFF, head)
    if tail > head then
        match Ggtt.ggttRead g (int64 head) (int (tail - head)) with
        | Some data ->
            g.Emit("dsb_exec", [ "pipe", box e.Pipe; "id", box e.Id; "head", box head; "tail", box tail
                                 "reason", box "tail"; "data", box (Gpu.hexOf data) ])
            if g.Opts.TraceAccess && g.DsbLogCount < 32 then
                g.Log($"[vfio-fakegpu] i915 dsb-exec pipe={pipeName e.Pipe} id={e.Id} head=0x{head:x} tail=0x{tail:x} bytes={data.Length}")
                g.DsbLogCount <- g.DsbLogCount + 1
        | None -> ()
    if e.Wait = NoWait then run g e
    else
        match readyAt g e with
        | Some t when t <= g.CurNs -> e.Wait <- NoWait; run g e
        | _ -> ()

/// DSB register write.
let dsbWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    match dsbOf reg with
    | None -> g.Put(reg, v)
    | Some(pipe, id, off) ->
        let e = g.Dsbs.[pipe, id]
        if off = I915_DSB_CTRL_OFF then
            g.Put(reg, (v &&& ~~~I915_DSB_CTRL_BUSY) ||| (old &&& I915_DSB_CTRL_BUSY))
            if e.Running && (v &&& I915_DSB_CTRL_ENABLE = 0u || v &&& I915_DSB_CTRL_HALT <> 0u) then stop g e
        elif off = I915_DSB_INTERRUPT_OFF then
            let w1c = v &&& I915_DSB_INT_STATUS_W1C
            g.Put(reg, ((old &&& ~~~w1c) &&& I915_DSB_INT_STATUS_W1C) ||| (v &&& ~~~I915_DSB_INT_STATUS_W1C))
        elif off = I915_DSB_CURRENT_HEAD_OFF then ()     // read-only
        else
            g.Put(reg, v)
            if g.Opts.TraceAccess && g.DsbLogCount < 32 && off <= I915_DSB_CTRL_OFF then
                let name = match off with 0 -> "head" | 4 -> "tail" | _ -> "ctrl"
                g.Log($"[vfio-fakegpu] i915 dsb pipe={pipeName pipe} id={id} {name}=0x{v:x8}")
                g.DsbLogCount <- g.DsbLogCount + 1
            if off = I915_DSB_TAIL_OFF then
                let ctrl = g.U32(dsbBase pipe id + I915_DSB_CTRL_OFF)
                if e.Running then e.Tail <- v
                elif ctrl &&& I915_DSB_CTRL_ENABLE <> 0u && ctrl &&& I915_DSB_CTRL_HALT = 0u then start g e

// ------------------------------------------------------------ vblank ----

let private vblank (g: Gpu) (pipe: int) =
    let ps = g.Pipes.[pipe]
    Dg2Display.onVblank g pipe
    ps.VblanksDone <- ps.VblanksDone + 1L
    // In PSR link-off (deep sleep) the timing generator is stopped: no frame.
    if not (Psr.tgStopped g pipe) then ps.FrameCount <- ps.FrameCount + 1u
    Planes.latchPending g pipe
    Psr.onVblank g pipe
    Fbc.onVblank g pipe
    let irq = Irq.pipeEvent g pipe I915_GEN8_PIPE_VBLANK <> 0u
    g.Emit("vblank", [ "pipe", box pipe; "irq", box irq ])
    g.OnVblank pipe
    for id in 0 .. I915_DSB_ID_COUNT - 1 do
        let e = g.Dsbs.[pipe, id]
        if e.Running then
            match e.Wait with
            | StartVblank -> e.Wait <- NoWait; run g e
            | Vblanks n when n <= 1 -> e.Wait <- NoWait; run g e
            | Vblanks n -> e.Wait <- Vblanks(n - 1)
            | _ -> ()

/// Earliest pending event time: (time, Some pipe) for a vblank, (time, None) for a DSB.
let private nextEvent (g: Gpu) (needVblank: int -> bool) =
    let mutable best = Int64.MaxValue
    let mutable bestPipe = -1
    for pipe in 0..3 do
        let ps = g.Pipes.[pipe]
        // (DG2: no vblanks without a pixel clock, Dg2Display.)
        if ps.Enabled && needVblank pipe && Dg2Display.pipeClocked g pipe then
            let t = ps.NextVblankNs
            if t < best then best <- t; bestPipe <- pipe
        for id in 0 .. I915_DSB_ID_COUNT - 1 do
            let e = g.Dsbs.[pipe, id]
            if e.Running then
                match readyAt g e with
                | Some t when t < best -> best <- t; bestPipe <- -1
                | _ -> ()
    let gt = Gt.nextDue g
    if gt < best then best <- gt; bestPipe <- -1
    for (t, _) in g.Deferred do
        if t < best then best <- t; bestPipe <- -2
    best, bestPipe

/// Bring the model up to time `now`, processing vblanks and DSB steps in order.
let advance (g: Gpu) (now: int64) =
    let mutable go = true
    let mutable guard = 0
    while go do
        let t, pipe = nextEvent g (fun _ -> true)
        if t > now || guard > 100000 then go <- false
        else
            guard <- guard + 1
            g.CurNs <- max g.CurNs t
            if pipe >= 0 then vblank g pipe
            elif pipe = -2 then
                let due = g.Deferred |> Seq.filter (fun (d, _) -> d <= t) |> Seq.toArray
                g.Deferred.RemoveAll(fun (d, _) -> d <= t) |> ignore
                for (_, f) in due do f ()
            else
                Gt.poll g
                for p in 0..3 do
                    for id in 0 .. I915_DSB_ID_COUNT - 1 do poll g g.Dsbs.[p, id]
    if guard > 100000 then
        // Far behind (e.g. a stalled clock): skip the missed frames.
        for ps in g.Pipes do
            if ps.Enabled && Dg2Display.pipeClocked g (Array.IndexOf(g.Pipes, ps)) then
                while ps.NextVblankNs <= now do
                    ps.VblanksDone <- ps.VblanksDone + 1L
                    if not (Psr.tgStopped g (Array.IndexOf(g.Pipes, ps))) then ps.FrameCount <- ps.FrameCount + 1u
    g.CurNs <- max g.CurNs now

/// Whether a vblank on `pipe` can have an effect nobody polls for.
let private vblankObservable (g: Gpu) (pipe: int) =
    let ps = g.Pipes.[pipe]
    ps.PendingFlips.Count > 0
    || g.VblankWanted pipe
    || (g.U32(I915_GEN8_DE_PIPE_IMR pipe) &&& I915_GEN8_PIPE_VBLANK) = 0u
    || Seq.exists (fun id -> g.Dsbs.[pipe, id].Running) [ 0 .. I915_DSB_ID_COUNT - 1 ]

/// Deadline for the next clock callback, if any.
let nextDeadline (g: Gpu) =
    let t, _ = nextEvent g (vblankObservable g)
    if t = Int64.MaxValue then None else Some t

// ------------------------------------------------------- pipe on/off ----

let transconfWrite (g: Gpu) (reg: int) (pipe: int) (v: uint32) =
    let ps = g.Pipes.[pipe]
    if v &&& I915_TRANSCONF_ENABLE_BIT <> 0u then
        g.Put(reg, v ||| I915_TRANSCONF_STATE_BIT)
        if not ps.Enabled then
            Timing.enable g pipe g.CurNs
            Dg2Display.onPipeEnable g pipe
            g.ActivePipes.Add pipe |> ignore
    else
        // A disabled TRANSCONF_A/B/C may share its pipe with the running
        // eDP transcoder. Only an enabled -> disabled edge stops scanout.
        let stopping = ps.Enabled && g.U32 reg &&& I915_TRANSCONF_ENABLE_BIT <> 0u
        if stopping then Lint.onPipeOff g pipe
        if stopping && g.ActivePipes.Count = 1 then g.BeforeLastPipeOff()
        g.Put(reg, v &&& ~~~I915_TRANSCONF_STATE_BIT)
        if stopping then
            for plane in Seq.toArray ps.PendingFlips do Planes.latch g pipe plane false
            Timing.disable g pipe
            Psr.onPipeOff g pipe
            g.ActivePipes.Remove pipe |> ignore
            for id in 0 .. I915_DSB_ID_COUNT - 1 do
                let e = g.Dsbs.[pipe, id]
                if e.Running then poll g e
