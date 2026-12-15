/// Runtime control channel: what a person does to the machine from outside
/// (plug/unplug a monitor, swap it, a cable glitch).  Commands arrive from
/// the host -- `--ctl-file PATH` (append-only text file, one command per
/// line, polled every 10 ms of model time) or the fakegpu_control export --
/// never from the guest.  Each command is acknowledged in the model log as
/// "[vfio-fakegpu] ctl #N <cmd> -> ok|error <detail>".
///
///   unplug                       cable out (live low + long pulse)
///   plug [KIND:MODE]             cable in, optionally another monitor of the same kind
///   replug [KIND:MODE]           unplug, 100 ms, plug
///   edid PRESET | edid-file PATH change the EDID silently (no pulse)
///   irq-hpd [dev=0xNN]           DP IRQ_HPD short pulse (+DEVICE_SERVICE_IRQ_VECTOR)
///   link-loss                    sink drops lock, LINK_STATUS_UPDATED, IRQ_HPD
///   knobs k=v ...                sink/cable knobs (see LinkTypes.fs)
///   status                       log the sink state
///   mst-unplug N                 MST dock: monitor (or hub) out of downstream port N (CSN up request);
///                                N is a dotted path for ports on hubs: 2.1 = port 1 of the hub on port 2
///   mst-plug N [MODE|[A+B]]      MST dock: monitor (or a hub with ports A+B) into port N
///                                (none given: whatever was last there)
///   # NOTE                       a marker: only acknowledged (harnesses use
///                                it to tag the model log with guest steps)
/// A trailing "sink=edp" targets the eDP panel (knobs/status/link-loss only).
/// ADL-P Type-C: "port=tcN" addresses a Type-C port, "plug|replug port=tcN
/// [tc-mode=dp-alt|dp-alt:2|tbt]" moves the cable there (Tc.fs).
module FakeGpu.Control

open System
open System.IO

let private ok (g: Gpu) (n: int) (cmd: string) (detail: string) =
    g.Log($"[vfio-fakegpu] ctl #{n} {cmd} -> ok {detail}")

let private err (g: Gpu) (n: int) (cmd: string) (detail: string) =
    g.Log($"[vfio-fakegpu] ctl #{n} {cmd} -> error {detail}")

let mutable private ctlSeq = 0

/// Execute one command (caller holds the model lock).  Returns the ack line.
let exec (g: Gpu) (line: string) =
    ctlSeq <- ctlSeq + 1
    let n = ctlSeq
    // "CMD # note": the note is only echoed in the ack (harness markers)
    let cmd = line.Trim()
    let body = match cmd.IndexOf '#' with -1 -> cmd | i -> cmd.Substring(0, i).Trim()
    let words = body.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
    let edpTarget = words |> List.contains "sink=edp"
    let words = words |> List.filter (fun w -> w <> "sink=edp" && w <> "sink=ext")
    let words, tcSel = Tc.takePortArgs words
    let target = if edpTarget then Some g.Edp else g.Ext
    let reply = ref ""
    let okr d = ok g n cmd d; reply.Value <- "ok " + d
    let errr d = err g n cmd d; reply.Value <- "error " + d
    let swap (k: DpSink) (spec: string) =
        let s = Edid.external spec
        if s.Kind <> k.Spec.Kind then failwith ("port has a " + k.Spec.Kind + " connector, not " + s.Kind)
        k.Spec <- s
        k.EdidSegment <- 0
        k.EdidOffset <- 0
    try
        if not edpTarget then Tc.checkPortSel g (match words with w :: _ -> w | [] -> "") tcSel
        match words, target with
        | [], _ when cmd.StartsWith "#" && cmd.Length > 1 -> okr "mark"
        | [], _ -> errr "empty command"
        | _, None -> errr "no external sink configured (--ext-sink)"
        | [ "status" ], Some k ->
            let port = if k.IsEdp || not g.Desc.HasTypeC then "" else " port=" + Tc.describe g
            okr (Link.describe g k + " kind=" + k.Spec.Kind + " mode=" + k.Spec.Name + port)
        | "knobs" :: rest, Some k ->
            Link.applyKnobs k (String.Join(",", rest))
            okr (k.Knobs.Describe())
        | [ "link-loss" ], Some k ->
            Link.loseLink g k
            if not k.IsEdp then Hpd.irqHpd g k
            okr "lock dropped, LINK_STATUS_UPDATED, IRQ_HPD"
        | _, Some k when k.IsEdp -> errr "the eDP panel supports only status, knobs and link-loss"
        | [ "unplug" ], Some k ->
            if not k.Connected then okr "already unplugged"
            else
                Hpd.unplug g k
                okr "cable out"
        | "plug" :: rest, Some k ->
            (match rest with [ spec ] -> swap k spec | _ -> ())
            if k.Connected then okr ("already plugged: " + k.Spec.Kind + ":" + k.Spec.Name)
            else
                k.Link.Clear()
                k.Link.Lost <- false
                k.Trained <- false
                System.Array.Fill(k.Scdc, 0uy)
                Tc.applyPortSel g tcSel
                Hpd.plug g k
                okr ("cable in: " + k.Spec.Kind + ":" + k.Spec.Name + (if g.Desc.HasTypeC then " on " + Tc.describe g else ""))
        | "replug" :: rest, Some k ->
            // Validate the new monitor now (as plug does), not in the deferred step.
            let spec =
                match rest with
                | [ spec ] ->
                    let s = Edid.external spec
                    if s.Kind <> k.Spec.Kind then failwith ("port has a " + k.Spec.Kind + " connector, not " + s.Kind)
                    Some spec
                | [] -> None
                | _ -> failwith "usage: replug [KIND:MODE]"
            if k.Connected then Hpd.unplug g k
            g.Deferred.Add((g.CurNs + 100_000_000L, fun () ->
                try
                    (match spec with Some sp -> swap k sp | None -> ())
                    k.Link.Clear()
                    k.Link.Lost <- false
                    k.Trained <- false
                    System.Array.Fill(k.Scdc, 0uy)
                    Tc.applyPortSel g tcSel
                    Hpd.plug g k
                with e -> err g n cmd ("deferred plug failed: " + e.Message)))
            okr "unplug now, plug in 100 ms"
        | [ "edid"; spec ], Some k ->
            swap k (if spec.Contains ":" then spec else k.Spec.Kind + ":" + spec)
            okr ("edid now " + k.Spec.Kind + ":" + k.Spec.Name + " (no pulse)")
        | [ "edid-file"; path ], Some k ->
            let data = File.ReadAllBytes path
            if data.Length < 128 || data.Length % 128 <> 0 then failwith "EDID must be a multiple of 128 bytes"
            k.Spec <- { k.Spec with Edid = data; Name = "file:" + Path.GetFileName path }
            okr $"edid from {path} ({data.Length} bytes, no pulse)"
        | [ "mst-unplug"; n ], Some k when Mst.isMst k ->
            Mst.plugAt g k (Mst.parsePath n) Mst.Nothing |> ignore
            okr $"port {n} unplugged"
        | "mst-plug" :: n :: rest, Some k when Mst.isMst k ->
            let path = Mst.parsePath n
            let what =
                match rest with
                | [ m ] ->
                    match Edid.mstHub m with
                    | Some inner -> Mst.Hub inner
                    | None -> Mst.Monitor(Edid.external ("dp:" + m))
                | [] ->
                    match Mst.portAt k path with
                    | Some(_, p) when p.Last.IsSome && p.LastChild.IsNone -> Mst.Monitor p.Last.Value
                    | Some(_, p) when p.LastChild.IsSome && p.Last.IsNone -> Mst.Hub p.LastChild.Value
                    | Some(_, p) when p.Last.IsSome -> Mst.Monitor p.Last.Value
                    | Some _ -> failwith ("port " + n + " never had anything plugged in: give a MODE or [A+B]")
                    | None -> failwith ("no port " + n)
                | _ -> failwith "usage: mst-plug N [MODE|[A+B]]"
            Mst.plugAt g k path what |> ignore
            okr ("port " + n + " plugged " + (match what with Mst.Monitor s -> s.Name | Mst.Hub h -> "[" + h + "]" | Mst.Nothing -> "-"))
        | ("mst-plug" | "mst-unplug") :: _, Some _ -> errr "no MST dock on the port (--ext-sink mst:...)"
        | "irq-hpd" :: rest, Some k ->
            if k.Spec.Kind = "hdmi" then failwith "IRQ_HPD is a DisplayPort signal"
            for r in rest do
                match r.Split('=', 2) with
                | [| "dev"; v |] -> k.Link.DevIrq <- k.Link.DevIrq ||| byte (ModelOptions.parseInt v)
                | [| "link"; v |] -> k.Link.LinkIrq <- k.Link.LinkIrq ||| byte (ModelOptions.parseInt v)
                | _ -> failwith ("bad irq-hpd argument " + r)
            if not k.Connected then errr "sink unplugged"
            else
                Hpd.irqHpd g k
                okr $"short pulse (dev_irq=0x{k.Link.DevIrq:x2} link_irq=0x{k.Link.LinkIrq:x2})"
        | _ -> errr "unknown command"
    with ex -> errr ex.Message
    reply.Value

/// --ctl-file poller: executes every complete new line, then re-arms itself
/// 10 ms of model time later (Gpu.Deferred keeps the clock deadline armed).
let startFilePoll (g: Gpu) (path: string) =
    let mutable offset = 0L
    let mutable partial = ""
    let rec poll () =
        try
            if File.Exists path then
                use f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                if f.Length < offset then offset <- 0L       // truncated: start over
                if f.Length > offset then
                    f.Seek(offset, SeekOrigin.Begin) |> ignore
                    let buf = Array.zeroCreate<byte> (int (f.Length - offset))
                    let n = f.Read(buf, 0, buf.Length)
                    offset <- offset + int64 n
                    let text = partial + Text.Encoding.UTF8.GetString(buf, 0, n)
                    let lines = text.Split('\n')
                    partial <- lines.[lines.Length - 1]
                    for l in lines.[0 .. lines.Length - 2] do
                        let l = l.Trim()
                        if l <> "" then exec g l |> ignore
        with ex -> g.Log("[vfio-fakegpu] ctl poll error: " + ex.Message)
        g.Deferred.Add((g.CurNs + 10_000_000L, poll))
    g.Log("[vfio-fakegpu] ctl file " + path)
    g.Deferred.Add((g.CurNs + 10_000_000L, poll))
