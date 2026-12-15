/// Universal planes: register tracking (for scanout sampling) and the
/// double-buffered surface update.  A PLANE_SURF write arms the update; it
/// latches at the start of the next vblank (PLANE_SURFLIVE, PIPE_FLIPCOUNT,
/// FLIP_DONE interrupt).  Async flips (PLANE_CTL bit 9) latch immediately.
module FakeGpu.Planes

open System.Collections.Generic
open FakeGpu.Regs

let private traceNames = set [ "ctl"; "stride"; "size"; "surf"; "offset" ]
let private planeRegs =
    let d = Dictionary<int, struct (int * int * string)>()
    for (off, pipe, plane, name) in I915_PLANE_REGS do d.[off] <- struct (pipe, plane, name)
    d

let isPlaneReg (reg: int) = planeRegs.ContainsKey reg

let private surfReg (pipe: int) (plane: int) = 0x7019C + pipe * 0x1000 + plane * 0x100
let private ctlReg (pipe: int) (plane: int) = 0x70180 + pipe * 0x1000 + plane * 0x100

/// Latch an armed surface update for (pipe, plane).
let latch (g: Gpu) (pipe: int) (plane: int) (event: bool) =
    let live = I915_PLANE_SURFLIVE pipe plane
    if int64 live + 4L <= g.Bar0Len then g.Put(live, g.U32(surfReg pipe plane))
    let ps = g.Pipes.[pipe]
    ps.FlipCount <- ps.FlipCount + 1u
    // Only planes 1..4 have a FLIP_DONE bit (DE_PIPE bits 6:3); bit 7 up are
    // the plane fault bits, so planes 5..7 flip silently.
    if event && plane < 4 then Irq.pipeEvent g pipe (I915_GEN9_PLANE_FLIP_DONE plane) |> ignore
    if ps.Enabled then
        Lint.onScanout g pipe plane
        g.OnFlipLatched pipe plane

/// Start of vblank on `pipe`: latch all armed plane updates.
let latchPending (g: Gpu) (pipe: int) =
    let ps = g.Pipes.[pipe]
    if ps.PendingFlips.Count > 0 then
        let planes = Seq.toArray ps.PendingFlips
        ps.PendingFlips.Clear()
        for plane in Array.sort planes do latch g pipe plane true

let write (g: Gpu) (reg: int) (v: uint32) =
    g.Put(reg, v)
    let struct (pipe, plane, name) = planeRegs.[reg]
    let key = struct (pipe, plane)
    let state =
        match g.Planes.TryGetValue key with
        | true, s -> s
        | _ ->
            let s = Dictionary<string, uint32>()
            g.Planes.[key] <- s
            s
    state.[name] <- v
    if g.Opts.TraceAccess && g.PlaneLogCount < 64 && traceNames.Contains name && v <> 0u then
        g.Log($"[vfio-fakegpu] i915 plane pipe={pipeName pipe} plane={plane + 1} {name}=0x{v:x8}")
        g.PlaneLogCount <- g.PlaneLogCount + 1
    if name = "surf" then
        Lint.onSurfArm g pipe plane v
        let ps = g.Pipes.[pipe]
        let async = g.U32(ctlReg pipe plane) &&& I915_PLANE_CTL_ASYNC_FLIP <> 0u
        if not ps.Enabled then latch g pipe plane false
        elif async then latch g pipe plane true
        else ps.PendingFlips.Add plane |> ignore
