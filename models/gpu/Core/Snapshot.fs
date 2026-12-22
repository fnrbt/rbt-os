/// --dma-snapshot-dir dump (format: models/gpu/harness/reference/README.md).
module FakeGpu.Snapshot

open System
open System.IO
open System.Text.Json
open FakeGpu.Regs

let private writeValue (w: Utf8JsonWriter) (v: obj) =
    match v with
    | null -> w.WriteNullValue()
    | :? string as s -> w.WriteStringValue s
    | :? bool as b -> w.WriteBooleanValue b
    | :? int as i -> w.WriteNumberValue i
    | :? int64 as i -> w.WriteNumberValue i
    | :? uint32 as i -> w.WriteNumberValue i
    | :? uint64 as i -> w.WriteNumberValue i
    | o -> w.WriteStringValue(string o)

let dump (g: Gpu) (dir: string) (passed: bool) =
    Directory.CreateDirectory dir |> ignore
    let ps = I915_GGTT_PAGE_SIZE
    let physOrder = Collections.Generic.List<uint64>()
    let seen = Collections.Generic.HashSet<uint64>()
    for kv in g.Ggtt do
        if seen.Add kv.Value then physOrder.Add kv.Value
    let dumped = Collections.Generic.List<uint64>()
    let missing = Collections.Generic.List<uint64>()
    let maxPages = 16384
    do
        use blob = File.Create(Path.Combine(dir, "ggtt_pages.bin"))
        for phys in physOrder do
            if dumped.Count >= maxPages then missing.Add phys
            else
                match g.Dma with
                | Some d ->
                    let buf = Array.zeroCreate ps
                    if d.Read(phys, buf, 0, ps) then
                        blob.Write(buf, 0, ps)
                        dumped.Add phys
                    else missing.Add phys
                | None -> missing.Add phys
    let ramDumps = Collections.Generic.List<(string * obj) list>()
    let regions =
        [ match g.SampleSource with
          | Some src ->
              match src |> List.tryFind (fun (k, _) -> k = "ram") with
              | Some(_, (:? uint64 as r)) -> yield "sample", r
              | _ -> ()
          | None -> ()
          for struct (ram, kind) in g.SigHits do yield kind, ram ]
    let seenRam = Collections.Generic.HashSet<uint64>()
    for (kind, ram) in regions do
        let b = ram &&& ~~~(uint64 ps - 1UL)
        if seenRam.Add b then
            // clip to the containing DMA map
            match g.DmaMaps |> Seq.tryFind (fun (struct (a, s)) -> b >= a && b < a + s), g.Dma with
            | Some(struct (a, s)), Some d ->
                let len = int (min (uint64 (16 * 1024 + ps)) (a + s - b))
                let buf = Array.zeroCreate len
                if d.Read(b, buf, 0, len) then
                    let name = $"ram_{b:x}.bin"
                    File.WriteAllBytes(Path.Combine(dir, name), buf)
                    ramDumps.Add [ "file", box name; "ram", box b; "len", box len; "kind", box kind; "hit", box ram ]
            | _ -> ()
    let planes = Collections.Generic.List<(string * obj) list>()
    for kv in g.Planes do
        let struct (pipe, plane) = kv.Key
        let st = kv.Value
        let get n = match st.TryGetValue n with | true, v -> v | _ -> 0u
        let mutable rec' = [ "pipe", box pipe; "plane", box plane ] @ [ for p in st -> p.Key, box p.Value ]
        let ctl = get "ctl"
        let surf = get "surf" &&& I915_PLANE_SURF_ADDR_MASK
        if ctl &&& I915_PLANE_CTL_ENABLE <> 0u && surf <> 0u then
            let size = get "size"
            let height = if size <> 0u then int ((size >>> 16) &&& 0xFFFFu) + 1 else g.Opts.Height
            let stride = int (get "stride" &&& I915_PLANE_STRIDE_MASK) * strideUnitForTile (ctl &&& I915_PLANE_CTL_TILED_MASK)
            let fbLen = stride * height
            if fbLen > 0 then
                match Dpt.readBytes g (Dpt.usesDpt g ctl) (int64 surf) 0L fbLen with
                | Some data when data.Length > 0 ->
                    let name = $"scanout_{pipeName pipe}{plane + 1}.bin"
                    File.WriteAllBytes(Path.Combine(dir, name), data)
                    rec' <- rec' @ [ "scanout_file", box name; "scanout_len", box data.Length ]
                | _ -> ()
        planes.Add rec'
    use fs = File.Create(Path.Combine(dir, "snapshot.json"))
    use w = new Utf8JsonWriter(fs, JsonWriterOptions(Indented = true))
    let obj' (fields: (string * obj) list) =
        w.WriteStartObject()
        for (k, v) in fields do
            w.WritePropertyName k
            writeValue w v
        w.WriteEndObject()
    w.WriteStartObject()
    w.WriteNumber("page_size", ps)
    w.WritePropertyName "sample_source"
    match g.SampleSource with Some s -> obj' s | None -> w.WriteNullValue()
    w.WriteStartArray "signature_hits"
    for struct (ram, kind) in g.SigHits do obj' [ "ram", box ram; "kind", box kind ]
    w.WriteEndArray()
    w.WriteStartArray "ram_dumps"
    for d in ramDumps do obj' d
    w.WriteEndArray()
    w.WriteBoolean("passed", passed)
    w.WriteString("checksum", $"0x{g.LastChecksum:x8}")
    w.WriteNumber("samples", g.LastNonzero)
    w.WriteStartObject "ggtt"
    for kv in g.Ggtt do w.WriteNumber(string kv.Key, kv.Value)
    w.WriteEndObject()
    w.WriteString("pages_file", "ggtt_pages.bin")
    w.WriteStartArray "pages_phys"
    for p in dumped do w.WriteNumberValue p
    w.WriteEndArray()
    w.WriteStartArray "pages_missing"
    for p in missing do w.WriteNumberValue p
    w.WriteEndArray()
    w.WriteStartArray "planes"
    for p in planes do obj' p
    w.WriteEndArray()
    w.WriteStartArray "dma_maps"
    for struct (a, s) in g.DmaMaps do obj' [ "iova", box a; "size", box s; "mmap", box true ]
    w.WriteEndArray()
    w.WriteEndObject()
    w.Flush()
    g.Log($"[vfio-fakegpu] dma snapshot dir={dir} ggtt_entries={g.Ggtt.Count} pages={dumped.Count} missing={missing.Count}")
