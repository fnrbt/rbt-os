/// Trace-replay parity runner.
///
///   dotnet run --project models/gpu/Core/Replay -- TRACE.jsonl [--snapshot DIR]
///        [--no-irq-sync] [--log PATH] [-- extra backend argv...]
///
/// Feeds every write / cfg_write / dma_map / dma_unmap / reset from a Python
/// `--trace-jsonl` capture into the F# model (timers disabled) and compares
/// each read / cfg_read the model returns with the recorded value.
/// With irq sync (default), each recorded `irq` that the model did not itself
/// raise synchronously is treated as a vblank-thread tick (VblankTick).
module FakeGpu.Replay.Program

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text.Json
open FakeGpu
open FakeGpu.Regs

let canonicalArgv =
    [| "--width"; "320"; "--height"; "200"; "--size"; "0x1000000"; "--bar2-size"; "0x10000000"
       "--vendor"; "0x8086"; "--device"; "0x4680"; "--trace-access"; "--trace-bar-all"
       "--probe-no-fb"; "--trace-limit"; "5000"; "--i915-ack-forcewake"; "--i915-virtual-edp"
       "--i915-scanout-sniff"; "--pci-msi-cap"; "--irq-msi-count"; "1" |]

/// Sparse guest RAM: unknown bytes read as zero inside any mapping.
type ReplayDma() =
    let pages = Dictionary<uint64, byte[]>()
    let maps = List<uint64 * uint64>()
    member _.Maps = maps
    member _.Poke(addr: uint64, data: byte[]) =
        for i in 0 .. data.Length - 1 do
            let a = addr + uint64 i
            let p = a >>> 12
            let pg =
                match pages.TryGetValue p with
                | true, pg -> pg
                | _ ->
                    let pg = Array.zeroCreate 4096
                    pages.[p] <- pg
                    pg
            pg.[int (a &&& 0xFFFUL)] <- data.[i]
    interface IDmaMemory with
        member _.Read(iova, buf, off, len) =
            let inside = maps |> Seq.exists (fun (a, s) -> iova >= a && iova + uint64 len <= a + s)
            if not inside then false
            else
                let mutable i = 0
                while i < len do
                    let a = iova + uint64 i
                    let po = int (a &&& 0xFFFUL)
                    let n = min (len - i) (4096 - po)
                    match pages.TryGetValue(a >>> 12) with
                    | true, pg -> Buffer.BlockCopy(pg, po, buf, off + i, n)
                    | _ -> Array.Clear(buf, off + i, n)
                    i <- i + n
                true
        member this.Write(iova, buf, off, len) =
            this.Poke(iova, buf.[off .. off + len - 1])
            true

type CountingIrq() =
    member val Count = 0 with get, set
    interface IIrqSink with
        member this.Raise _ = lock this (fun () -> this.Count <- this.Count + 1)

let timingRegs =
    set [ for p in 0..3 do
            yield I915_PIPEDSL p
            yield I915_PIPE_FRMCOUNT p
            yield I915_PIPE_FLIPCOUNT p
            yield I915_GEN8_DE_PIPE_IIR p
          yield I915_GEN11_GFX_MSTR_IRQ
          yield I915_GEN11_DISPLAY_INT_CTL ]

let regName (region: int) (off: int64) =
    let n =
        if region <> 0 then None
        else
            let o = int off
            [ for p in 0..3 do
                let pn = pipeName p
                yield I915_PIPEDSL p, $"PIPEDSL({pn})"
                yield I915_PIPE_FRMCOUNT p, $"PIPEFRAME({pn})"
                yield I915_PIPE_FLIPCOUNT p, $"PIPEFRAMEPIXEL({pn})"
                yield I915_GEN8_DE_PIPE_IIR p, $"DE_PIPE_IIR({pn})"
                yield I915_GEN8_DE_PIPE_IMR p, $"DE_PIPE_IMR({pn})"
                yield I915_GEN8_DE_PIPE_IER p, $"DE_PIPE_IER({pn})"
              yield I915_GEN11_GFX_MSTR_IRQ, "GEN11_GFX_MSTR_IRQ"
              yield I915_GEN11_DISPLAY_INT_CTL, "GEN11_DISPLAY_INT_CTL" ]
            |> List.tryFind (fun (r, _) -> r = o) |> Option.map snd
    let rn = if region = 7 then "cfg" else $"bar{region}"
    match n with
    | Some s -> $"{rn}+0x{off:x} {s}"
    | None -> $"{rn}+0x{off:x}"

type Stat = { mutable Reads: int; mutable Mismatch: int; Examples: List<string> }

[<EntryPoint>]
let main argv =
    let sep = Array.tryFindIndex ((=) "--") argv
    let own, extra =
        match sep with
        | Some i -> argv.[.. i - 1], argv.[i + 1 ..]
        | None -> argv, [||]
    if own.Length = 0 then
        eprintfn "usage: replay TRACE.jsonl [--snapshot DIR] [--no-irq-sync] [--log PATH] [-- backend argv]"
        exit 2
    let tracePath = own.[0]
    let opt name = own |> Array.tryFindIndex ((=) name) |> Option.map (fun i -> own.[i + 1])
    let irqSync = not (Array.contains "--no-irq-sync" own)
    let opts = { ModelOptions.parse (Array.append canonicalArgv extra) with DisableTimers = true }
    let logLines = List<string>()
    let model = new IntelGpuModel(opts, fun l -> logLines.Add l)
    let m = model :> IPciDeviceModelExt
    let dma = ReplayDma()
    let irq = CountingIrq()
    m.Attach(dma, irq)

    let mutable seeded = false
    /// Seed DMA from the end-of-run snapshot.  Done lazily right before the
    /// finish-time sample: the snapshot is end state, and on kernel 7.0 the
    /// DSB buffer and the scanout surface share GGTT addresses over time.
    let seedSnapshot () =
        match opt "--snapshot" with
        | Some dir when not seeded ->
            seeded <- true
            use doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "snapshot.json")))
            let root = doc.RootElement
            let blob = File.ReadAllBytes(Path.Combine(dir, root.GetProperty("pages_file").GetString()))
            let ps = root.GetProperty("page_size").GetInt32()
            root.GetProperty("pages_phys").EnumerateArray()
            |> Seq.iteri (fun i e -> dma.Poke(e.GetUInt64(), blob.[i * ps .. i * ps + ps - 1]))
            let ggtt = Dictionary<int64, uint64>()
            for p in root.GetProperty("ggtt").EnumerateObject() do ggtt.[int64 p.Name] <- p.Value.GetUInt64()
            let mutable scanouts = 0
            for pl in root.GetProperty("planes").EnumerateArray() do
                let mutable f = Unchecked.defaultof<JsonElement>
                if pl.TryGetProperty("scanout_file", &f) then
                    let data = File.ReadAllBytes(Path.Combine(dir, f.GetString()))
                    let surf = pl.GetProperty("surf").GetInt64() &&& 0xFFFFF000L
                    let mutable k = 0
                    while k < data.Length do
                        let ga = surf + int64 k
                        let n = min (4096 - int (ga % 4096L)) (data.Length - k)
                        match ggtt.TryGetValue(ga / 4096L) with
                        | true, phys -> dma.Poke(phys + uint64 (ga % 4096L), data.[k .. k + n - 1])
                        | _ -> ()
                        k <- k + n
                    scanouts <- scanouts + 1
            // ram_dumps: windows around signature hits ({"ram":addr,"file":name} or {"ram":addr,"data":hex})
            let mutable rd = Unchecked.defaultof<JsonElement>
            let mutable dumps = 0
            if root.TryGetProperty("ram_dumps", &rd) then
                for d in rd.EnumerateArray() do
                    let mutable a = Unchecked.defaultof<JsonElement>
                    let mutable v = Unchecked.defaultof<JsonElement>
                    if d.TryGetProperty("ram", &a) then
                        if d.TryGetProperty("file", &v) then
                            dma.Poke(a.GetUInt64(), File.ReadAllBytes(Path.Combine(dir, v.GetString())))
                            dumps <- dumps + 1
                        elif d.TryGetProperty("data", &v) then
                            dma.Poke(a.GetUInt64(), Convert.FromHexString(v.GetString()))
                            dumps <- dumps + 1
            printfn "seeded snapshot: %d GGTT pages, %d scanout files, %d ram dumps" (blob.Length / ps) scanouts dumps
        | _ -> ()

    let lines = File.ReadAllLines tracePath
    let events = lines |> Array.map (fun l -> JsonDocument.Parse(l).RootElement)
    let stats = SortedDictionary<struct (bool * int * int64 * int), Stat>()
    let mutable reads, matched, timingMis, otherMis = 0, 0, 0, 0
    let mutable modelIrqs = 0      // raised by the model, not yet matched to trace irq
    let mutable traceIrqs, ticks, followups, vblankEvents = 0, 0, 0, 0
    let hasVblankEvents = events |> Array.exists (fun e -> e.GetProperty("ev").GetString() = "vblank")
    let samples = List<string>()
    let mutable finishRec : JsonElement option = None
    let sha (b: byte[]) = Convert.ToHexString(SHA256.HashData b).ToLowerInvariant()
    let lastIrq = ref 0
    let syncModelIrqs () =
        let c = irq.Count
        modelIrqs <- modelIrqs + (c - lastIrq.Value)
        lastIrq.Value <- c

    for idx in 0 .. events.Length - 1 do
        let e = events.[idx]
        let ev = e.GetProperty("ev").GetString()
        let has (n: string) = let mutable v = Unchecked.defaultof<JsonElement> in e.TryGetProperty(n, &v)
        match ev with
        | "dma_map" ->
            let iova, size = e.GetProperty("iova").GetUInt64(), e.GetProperty("size").GetUInt64()
            dma.Maps.Add((iova, size))
            m.DmaMapChanged(iova, size, true)
        | "dma_unmap" ->
            let iova, size = e.GetProperty("iova").GetUInt64(), e.GetProperty("size").GetUInt64()
            // Python samples before the unmap is logged; mapping is still live here.
            m.DmaMapChanged(iova, size, false)
            let i = dma.Maps.FindIndex(fun (a, s) -> a = iova && s = size)
            if i >= 0 then dma.Maps.RemoveAt i
        | "reset" -> m.Reset()
        | "write" | "cfg_write" ->
            let region = e.GetProperty("region").GetInt32()
            let off = e.GetProperty("off").GetInt64()
            let data = Convert.FromHexString(e.GetProperty("val").GetString())
            // Pre-seed DMA with DSB buffers this write is about to execute.
            let mutable j = idx + 1
            let mutable stop = false
            while not stop && j < events.Length do
                let ej = events.[j]
                match ej.GetProperty("ev").GetString() with
                | "dsb_exec" | "dsb_gosub" ->
                    let head = ej.GetProperty("head").GetInt64()
                    let bytes = Convert.FromHexString(ej.GetProperty("data").GetString())
                    for k in 0 .. bytes.Length - 1 do
                        let ga = head + int64 k
                        match model.State.Ggtt.TryGetValue(ga / 4096L) with
                        | true, phys -> dma.Poke(phys + uint64 (ga % 4096L), [| bytes.[k] |])
                        | _ -> ()
                    j <- j + 1
                | "dsb_mmio" | "irq" | "vblank" | "sample" -> j <- j + 1
                | _ -> stop <- true
            m.TraceAccess("write", region, uint64 off, data, 0, data.Length)
            if ev = "write" then m.BarWrite(region, uint64 off, data, 0, data.Length)
            else
                let mutable o = 0
                while o < data.Length do
                    let n = min 4 (data.Length - o)
                    let mutable v = 0u
                    for k in 0 .. n - 1 do v <- v ||| (uint32 data.[o + k] <<< (8 * k))
                    m.ConfigWrite(int off + o, n, v)
                    o <- o + n
            syncModelIrqs ()
        | "read" | "cfg_read" ->
            let region = e.GetProperty("region").GetInt32()
            let off = e.GetProperty("off").GetInt64()
            let len = e.GetProperty("len").GetInt32()
            let got = Array.zeroCreate<byte> len
            if ev = "read" then m.BarRead(region, uint64 off, got, 0, len)
            else
                for k in 0 .. len - 1 do got.[k] <- byte (m.RawConfigRead(int off + k, 1))
            m.TraceAccess("read", region, uint64 off, got, 0, len)
            let ok, expectedText =
                if has "val" then
                    let exp = e.GetProperty("val").GetString()
                    Convert.ToHexString(got).ToLowerInvariant() = exp, exp
                else
                    let exp = e.GetProperty("sha256").GetString()
                    sha got = exp, "sha256:" + exp.Substring(0, 12)
            reads <- reads + 1
            let timing = region = 0 && timingRegs.Contains(int off)
            let key = struct (timing, region, off, len)
            let st =
                match stats.TryGetValue key with
                | true, s -> s
                | _ ->
                    let s = { Reads = 0; Mismatch = 0; Examples = List() }
                    stats.[key] <- s
                    s
            st.Reads <- st.Reads + 1
            if ok then matched <- matched + 1
            else
                st.Mismatch <- st.Mismatch + 1
                if timing then timingMis <- timingMis + 1 else otherMis <- otherMis + 1
                if st.Examples.Count < 3 then
                    st.Examples.Add(sprintf "seq=%d exp=%s got=%s" (e.GetProperty("seq").GetInt64()) expectedText (Convert.ToHexString(got).ToLowerInvariant()))
        | "vblank" ->
            vblankEvents <- vblankEvents + 1
            // One Python tick emits one `vblank` per active pipe back-to-back;
            // run a single model tick for the first event of such a group.
            // Pipes within one tick are emitted in ascending order.
            let pipe = e.GetProperty("pipe").GetInt32()
            let sameTick =
                idx > 0 && events.[idx - 1].GetProperty("ev").GetString() = "vblank"
                && events.[idx - 1].GetProperty("pipe").GetInt32() < pipe
            if not sameTick then
                // Honour the recorded per-pipe irq flag: Python logs a write
                // before applying it, so a tick logged right after an IMR
                // unmask may have run before the unmask took effect.
                let mutable j = idx
                let irqPipes = HashSet<int>()
                let mutable lastPipe = -1
                while j < events.Length && events.[j].GetProperty("ev").GetString() = "vblank"
                      && events.[j].GetProperty("pipe").GetInt32() > lastPipe do
                    lastPipe <- events.[j].GetProperty("pipe").GetInt32()
                    if events.[j].GetProperty("irq").GetBoolean() then irqPipes.Add lastPipe |> ignore
                    j <- j + 1
                // Hardware-timed model: a recorded tick maps to "run to the next vblank".
                ignore irqPipes
                model.RunToNextVblank()
                ticks <- ticks + 1
                syncModelIrqs ()
        | "irq" ->
            traceIrqs <- traceIrqs + 1
            if irqSync then
                if modelIrqs > 0 then modelIrqs <- modelIrqs - 1
                elif hasVblankEvents then
                    // Not raised by a write or a tick => the 5 ms follow-up timer.
                    model.RunToNextVblank()
                    followups <- followups + 1
                    syncModelIrqs ()
                    if modelIrqs > 0 then modelIrqs <- modelIrqs - 1
                else
                    m.VblankTick()
                    ticks <- ticks + 1
                    syncModelIrqs ()
                    if modelIrqs > 0 then modelIrqs <- modelIrqs - 1
        | "sample" ->
            samples.Add(e.GetRawText())
            if e.GetProperty("reason").GetString() = "finish" then seedSnapshot ()
        | "finish" ->
            seedSnapshot ()
            finishRec <- Some e
        | _ -> ()

    seedSnapshot ()
    m.Stop()
    match opt "--log" with
    | Some p -> File.WriteAllLines(p, logLines)
    | None -> ()

    printfn "trace: %s (%d events)" tracePath events.Length
    printfn "irq: trace=%d model-total=%d ticks=%d (vblank events=%d) followups=%d (irq-sync=%b)" traceIrqs irq.Count ticks vblankEvents followups irqSync
    let pct a b = if b = 0 then 100.0 else 100.0 * float a / float b
    let timingReads = stats |> Seq.filter (fun kv -> let struct (t, _, _, _) = kv.Key in t) |> Seq.sumBy (fun kv -> kv.Value.Reads)
    let otherReads = reads - timingReads
    printfn "reads: %d total, %d match (%.2f%%)" reads matched (pct matched reads)
    printfn "  non-timing: %d reads, %d mismatches (%.3f%% match)" otherReads otherMis (pct (otherReads - otherMis) otherReads)
    printfn "  timing-dependent: %d reads, %d mismatches (%.2f%% match)" timingReads timingMis (pct (timingReads - timingMis) timingReads)
    for timing in [ false; true ] do
        printfn "%s mismatches by register:" (if timing then "timing-dependent" else "NON-TIMING")
        for kv in stats do
            let struct (t, region, off, len) = kv.Key
            if t = timing && kv.Value.Mismatch > 0 then
                printfn "  %-40s len=%d  %d/%d mismatched" (regName region off) len kv.Value.Mismatch kv.Value.Reads
                for ex in kv.Value.Examples do printfn "      %s" ex
    let pyLine = logLines |> Seq.tryFindBack (fun l -> l.Contains " saw_flush=")
    printfn "model: %s" (defaultArg pyLine "-")
    for smp in samples do printfn "trace sample: %s" smp
    match finishRec with
    | Some f ->
        printfn "trace finish: %s" (f.GetRawText())
        let expC = f.GetProperty("checksum").GetString()
        let st = model.State
        let gotC = sprintf "0x%08x" st.LastChecksum
        printfn "checksum: trace=%s model=%s passed trace=%b model=%b -> %s" expC gotC
            (f.GetProperty("passed").GetBoolean()) (m :> IPciDeviceModel).Passed
            (if expC = gotC && f.GetProperty("samples").GetInt32() = st.LastNonzero then "REPRODUCED" else "DIFFERENT")
    | None -> ()
    let scan = logLines |> Seq.filter (fun l -> l.Contains "i915 scanout" || l.Contains "fb-write") |> Seq.truncate 5
    for l in scan do printfn "model: %s" l
    if otherMis = 0 then 0 else 1
