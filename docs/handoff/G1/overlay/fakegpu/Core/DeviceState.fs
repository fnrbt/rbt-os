/// Device state save / restore ("fakegpu-intel-state" JSON, version 1).
///
/// The dump holds every non-zero register dword the model stores (BAR0
/// register space below the GGTT), the GGTT entries, and the internal state
/// that is not a register: pipe timing and vblank phase, frame/flip counters,
/// DSB engine status, the eDP sink (DPCD shadow, link-trained flag, EDID
/// cursor).  Derived sections (power wells, PLLs, DDI, planes, scanout pages)
/// are informative and ignored on load: registers are the source of truth.
///
/// Seeding (`--seed-state`) restores a dump the way firmware (GOP) leaves the
/// hardware: display registers only (display engine, display PHYs, south
/// display), interrupts left at their reset values (all masked, nothing
/// pending), DSBs idle, GT/GuC/forcewake untouched, display power-well
/// requests moved to the BIOS copies, AUX status bits clear.  Enabled pipes
/// start running from the seeded timings and GGTT entries are restored.  The
/// guest RAM the restored GGTT points at is NOT restored: at boot it holds
/// whatever the guest put there, so the pre-enabled plane scans out garbage
/// until the driver flips to a new framebuffer (as with a real GOP handover
/// whose framebuffer is not in stolen memory).
module FakeGpu.DeviceState

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open FakeGpu.Regs

let FormatName = "fakegpu-intel-state"
let FormatVersion = 1

let private hex32 (v: uint32) = "0x" + v.ToString("x8")
let private hex (v: uint64) = "0x" + v.ToString("x")
let private parseHex (s: string) =
    if s.StartsWith "0x" || s.StartsWith "0X" then UInt64.Parse(s.Substring 2, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
    else UInt64.Parse(s, CultureInfo.InvariantCulture)

let private wellNames =
    [ 0x45400, "PWR_WELL_CTL_BIOS"; 0x45404, "PWR_WELL_CTL_DRIVER"
      0x45440, "PWR_WELL_CTL_AUX_BIOS"; 0x45444, "PWR_WELL_CTL_AUX_DRIVER"
      0x45450, "PWR_WELL_CTL_DDI_BIOS"; 0x45454, "PWR_WELL_CTL_DDI_DRIVER" ]
let private pllNames = [ 0x46010, "DPLL0"; 0x46014, "DPLL1"; 0x46018, "DPLL2"; 0x46030, "DPLL3"; 0x46070, "CDCLK_PLL" ]
let private ddiNames = [ 0x64000, "DDI_A"; 0x64300, "DDI_TC1"; 0x64400, "DDI_TC2"; 0x64500, "DDI_TC3"; 0x64600, "DDI_TC4" ]

/// Serialise the device state.  Caller holds the model lock.
let write (g: Gpu) (reason: string) : string =
    use ms = new MemoryStream()
    (
        use w = new Utf8JsonWriter(ms, JsonWriterOptions(Indented = true))
        w.WriteStartObject()
        w.WriteString("format", FormatName)
        w.WriteNumber("version", FormatVersion)
        w.WriteString("vendor", "0x" + g.Opts.Vendor.ToString("x4"))
        w.WriteString("device", "0x" + g.Opts.Device.ToString("x4"))
        w.WriteString("reason", reason)
        w.WriteNumber("model_time_ns", g.CurNs)
        w.WriteString("note", "registers + ggtt + pipes/aux are restored by --seed-state; other sections are informative. Guest RAM is not part of the state.")

        // registers: every non-zero stored dword below the GGTT
        w.WriteStartObject("registers")
        for page in g.Bar0.PageNumbers do
            let baseOff = page * 4096L
            if baseOff < int64 I915_GGTT_BASE then
                let data = g.Bar0.ReadBytes(baseOff, 4096)
                for i in 0 .. 1023 do
                    let v = BitConverter.ToUInt32(data, i * 4)
                    if v <> 0u then w.WriteString("0x" + (baseOff + int64 (i * 4)).ToString("x6"), hex32 v)
        w.WriteEndObject()

        w.WriteStartObject("ggtt")
        for kv in g.Ggtt do w.WriteString("0x" + kv.Key.ToString("x"), hex kv.Value)
        w.WriteEndObject()

        w.WriteStartArray("pipes")
        for p in 0..3 do
            let ps = g.Pipes.[p]
            w.WriteStartObject()
            w.WriteString("pipe", pipeName p)
            w.WriteBoolean("enabled", ps.Enabled)
            if ps.Enabled then
                let ht = g.U32(I915_TRANS_HTOTAL p)
                w.WriteNumber("htotal", int ((ht >>> 16) &&& 0xFFFFu) + 1)
                w.WriteNumber("hactive", int (ht &&& 0xFFFFu) + 1)
                w.WriteNumber("vtotal", ps.Vtotal)
                w.WriteNumber("vblank_start", ps.VblankStart)
                w.WriteNumber("refresh_hz", Math.Round(ps.RefreshHz, 6))
                w.WriteNumber("line_ns", Math.Round(ps.LineNs, 3))
                let phase = int64 ((float (g.CurNs - ps.T0)) % ps.FrameNs)
                w.WriteNumber("frame_phase_ns", phase)
                w.WriteNumber("scanline", Timing.dslAt ps g.CurNs)
                w.WriteNumber("frame_count", ps.FrameCount)
                w.WriteNumber("flip_count", ps.FlipCount)
            w.WriteEndObject()
        w.WriteEndArray()

        w.WriteStartArray("planes")
        for kv in g.Planes do
            let struct (pipe, plane) = kv.Key
            let st = kv.Value
            let get n = match st.TryGetValue n with | true, v -> v | _ -> 0u
            let ctl = get "ctl"
            w.WriteStartObject()
            w.WriteString("plane", pipeName pipe + string (plane + 1))
            w.WriteBoolean("enabled", ctl &&& I915_PLANE_CTL_ENABLE <> 0u)
            w.WriteString("ctl", hex32 ctl)
            w.WriteString("format", hex32 (ctl &&& I915_PLANE_CTL_FORMAT_MASK))
            w.WriteString("tiling", tileName (ctl &&& I915_PLANE_CTL_TILED_MASK))
            w.WriteString("surf", hex32 (get "surf"))
            w.WriteString("surflive", hex32 (g.U32(I915_PLANE_SURFLIVE pipe plane)))
            w.WriteString("stride", hex32 (get "stride"))
            w.WriteString("size", hex32 (get "size"))
            w.WriteString("offset", hex32 (get "offset"))
            if ctl &&& I915_PLANE_CTL_ENABLE <> 0u then
                // Guest pages the scanout references (from the GGTT).
                let size = get "size"
                let h = int ((size >>> 16) &&& 0xFFFFu) + 1
                let tile = ctl &&& I915_PLANE_CTL_TILED_MASK
                let strideBytes = int (get "stride" &&& I915_PLANE_STRIDE_MASK) * strideUnitForTile tile
                let surf = int64 (g.U32(I915_PLANE_SURFLIVE pipe plane) &&& I915_PLANE_SURF_ADDR_MASK)
                let bytes = int64 strideBytes * int64 h
                let pages = int ((bytes + 4095L) / 4096L)
                w.WriteNumber("scanout_bytes", bytes)
                w.WriteStartArray("scanout_pages")
                for i in 0 .. pages - 1 do
                    let gp = surf / 4096L + int64 i
                    match g.Ggtt.TryGetValue gp with
                    | true, phys -> w.WriteStringValue(hex phys)
                    | _ -> w.WriteNullValue()
                w.WriteEndArray()
            w.WriteEndObject()
        w.WriteEndArray()

        w.WriteStartArray("power_wells")
        for (reg, name) in wellNames do
            let v = g.U32 reg
            w.WriteStartObject()
            w.WriteString("reg", "0x" + reg.ToString("x"))
            w.WriteString("name", name)
            w.WriteString("requests", hex32 (v &&& 0xAAAAAAAAu))
            w.WriteString("states", hex32 (v &&& 0x55555555u))
            w.WriteEndObject()
        w.WriteEndArray()
        w.WriteStartArray("plls")
        for (reg, name) in pllNames do
            let v = g.U32 reg
            w.WriteStartObject()
            w.WriteString("name", name)
            w.WriteString("enable", hex32 v)
            w.WriteBoolean("enabled", v &&& I915_PLL_ENABLE_BIT <> 0u)
            w.WriteBoolean("locked", v &&& I915_PLL_LOCK_BIT <> 0u)
            w.WriteEndObject()
        w.WriteEndArray()
        w.WriteStartArray("ddi")
        for (reg, name) in ddiNames do
            let v = g.U32 reg
            w.WriteStartObject()
            w.WriteString("name", name)
            w.WriteString("buf_ctl", hex32 v)
            w.WriteBoolean("enabled", v &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u)
            w.WriteEndObject()
        w.WriteEndArray()
        w.WriteStartArray("dsb")
        for p in 0..3 do
            for id in 0 .. I915_DSB_ID_COUNT - 1 do
                let e = g.Dsbs.[p, id]
                w.WriteStartObject()
                w.WriteString("dsb", pipeName p + string id)
                w.WriteBoolean("idle", not e.Running)
                w.WriteEndObject()
        w.WriteEndArray()

        let writeSink (name: string) (k: DpSink) =
            w.WriteStartObject(name)
            w.WriteBoolean("link_trained", k.Trained)
            w.WriteNumber("edid_segment", k.EdidSegment)
            w.WriteNumber("edid_offset", k.EdidOffset)
            w.WriteStartObject("dpcd")
            for a in 0 .. k.Dpcd.Length - 1 do
                if k.Dpcd.[a] <> 0uy then w.WriteString("0x" + a.ToString("x3"), "0x" + k.Dpcd.[a].ToString("x2"))
            w.WriteEndObject()
            // Sink-side state the monitor keeps across a driver handoff:
            // cable, lost lock, the HDMI 2.0 SCDC registers (TMDS_Config,
            // Scrambler_Status, status flags ...).
            w.WriteBoolean("connected", k.Connected)
            w.WriteBoolean("link_lost", k.Link.Lost)
            if k.Scdc |> Array.exists (fun b -> b <> 0uy) then
                w.WriteStartObject("scdc")
                for a in 0 .. k.Scdc.Length - 1 do
                    if k.Scdc.[a] <> 0uy then w.WriteString("0x" + a.ToString("x2"), "0x" + k.Scdc.[a].ToString("x2"))
                w.WriteEndObject()
            // An MST dock: its downstream ports and payload table (Mst.fs).
            if Mst.isMst k then Mst.writeState w k
            w.WriteEndObject()
        writeSink "aux" g.Edp
        g.Ext |> Option.iter (writeSink "aux_ext")
        // Dekel PHY banks (ADL-P Type-C ports): not plain MMIO, see Tc.fs.
        if g.Dkl.Count > 0 then
            w.WriteStartObject("dkl")
            for kv in g.Dkl do
                if kv.Value <> 0u then w.WriteString(Tc.dklName kv.Key, hex32 kv.Value)
            w.WriteEndObject()
        // Platform (device personality) the state was captured on.
        w.WriteString("platform", g.Opts.Platform)
        // Firmware stolen memory (DSM) the state's framebuffers live in.
        if g.Opts.StolenMb > 0 then
            w.WriteStartObject("stolen")
            w.WriteNumber("mb", g.Opts.StolenMb)
            w.WriteString("base", "0x" + g.Opts.StolenBase.ToString("x"))
            w.WriteString("base_rule", "top_of_low_ram")
            w.WriteEndObject()
        // The sink configuration the state belongs to (--edid-mode / --ext-sink).
        w.WriteStartObject("sinks")
        w.WriteString("edid_mode", g.Edp.Spec.Name)
        match g.Ext with
        | Some k -> w.WriteString("ext_sink", k.Spec.Kind + ":" + k.Spec.Name)
        | None -> w.WriteNull("ext_sink")
        if g.Desc.HasTypeC then
            w.WriteString("ext_port", g.Opts.ExtPort)
            w.WriteString("tc_mode", (if g.Opts.TcMode = "dp-alt" && g.Opts.TcLanes = 2 then "dp-alt:2" else g.Opts.TcMode))
        w.WriteEndObject()
        w.WriteEndObject()
    )
    Encoding.UTF8.GetString(ms.ToArray()) + "\n"

/// Parsed dump.
type Seed =
    { Registers: (int * uint32)[]
      Ggtt: (int64 * uint64)[]
      Pipes: (int * int64 * uint32 * uint32)[]     // pipe, frame phase ns, frame count, flip count
      Dpcd: (int * byte)[]
      LinkTrained: bool
      EdidSegment: int
      EdidOffset: int
      /// External sink: (dpcd, link trained); None if the dump had none.
      Ext: ((int * byte)[] * bool) option
      /// (edid_mode, ext_sink) the dump was taken with, if recorded.
      Sinks: (string * string) option
      /// (mb, base) of the stolen memory the dump was taken with.
      Stolen: (int * uint64) option
      /// Dekel PHY banks (key as Tc.dklKeyOf).
      Dkl: (int * uint32)[]
      /// External sink-side extras: connected, link lost, SCDC bytes
      /// (absent in older dumps: connected, not lost, SCDC zero).
      ExtSinkState: (bool * bool * (int * byte)[]) option
      /// External MST dock state (JSON of aux_ext.mst), absent for SST sinks.
      ExtMst: string option }

let parse (text: string) : Seed =
    use doc = JsonDocument.Parse text
    let r = doc.RootElement
    if r.GetProperty("format").GetString() <> FormatName then failwith "not a fakegpu-intel-state file"
    let ver = r.GetProperty("version").GetInt32()
    if ver <> FormatVersion then failwith ("unsupported fakegpu-intel-state version " + string ver)
    let regs = [| for p in r.GetProperty("registers").EnumerateObject() -> int (parseHex p.Name), uint32 (parseHex (p.Value.GetString())) |]
    let ggtt = [| for p in r.GetProperty("ggtt").EnumerateObject() -> int64 (parseHex p.Name), parseHex (p.Value.GetString()) |]
    let pipes =
        [| for p in r.GetProperty("pipes").EnumerateArray() do
             if p.GetProperty("enabled").GetBoolean() then
                 let pipe = int (p.GetProperty("pipe").GetString().[0]) - int 'A'
                 yield pipe, p.GetProperty("frame_phase_ns").GetInt64(),
                       p.GetProperty("frame_count").GetUInt32(), p.GetProperty("flip_count").GetUInt32() |]
    let aux = r.GetProperty("aux")
    let dpcd = [| for p in aux.GetProperty("dpcd").EnumerateObject() -> int (parseHex p.Name), byte (parseHex (p.Value.GetString())) |]
    let ext =
        match r.TryGetProperty "aux_ext" with
        | true, e ->
            Some([| for p in e.GetProperty("dpcd").EnumerateObject() -> int (parseHex p.Name), byte (parseHex (p.Value.GetString())) |],
                 e.GetProperty("link_trained").GetBoolean())
        | _ -> None
    let sinks =
        match r.TryGetProperty "sinks" with
        | true, k ->
            let ext = k.GetProperty "ext_sink"
            Some(k.GetProperty("edid_mode").GetString(),
                 (if ext.ValueKind = JsonValueKind.Null then "none" else ext.GetString()))
        | _ -> None
    { Registers = regs; Ggtt = ggtt; Pipes = pipes; Dpcd = dpcd
      LinkTrained = aux.GetProperty("link_trained").GetBoolean()
      EdidSegment = aux.GetProperty("edid_segment").GetInt32()
      EdidOffset = aux.GetProperty("edid_offset").GetInt32()
      Ext = ext; Sinks = sinks
      Dkl =
        match r.TryGetProperty "dkl" with
        | true, k -> [| for p in k.EnumerateObject() -> Tc.dklKeyOf p.Name, uint32 (parseHex (p.Value.GetString())) |]
        | _ -> [||]
      ExtSinkState =
        match r.TryGetProperty "aux_ext" with
        | true, e ->
            let flag (n: string) dflt = match e.TryGetProperty n with | true, v -> v.GetBoolean() | _ -> dflt
            let scdc =
                match e.TryGetProperty "scdc" with
                | true, sc -> [| for p in sc.EnumerateObject() -> int (parseHex p.Name), byte (parseHex (p.Value.GetString())) |]
                | _ -> [||]
            Some(flag "connected" true, flag "link_lost" false, scdc)
        | _ -> None
      ExtMst =
        match r.TryGetProperty "aux_ext" with
        | true, e ->
            match e.TryGetProperty "mst" with
            | true, m -> Some(m.GetRawText())
            | _ -> None
        | _ -> None
      Stolen =
        match r.TryGetProperty "stolen" with
        | true, st -> Some(st.GetProperty("mb").GetInt32(), parseHex (st.GetProperty("base").GetString()))
        | _ -> None }

/// Registers firmware hands over: the display engine, display PHYs and the
/// south display block, minus interrupt and DSB registers.
let seedable (reg: int) =
    let display = (reg >= 0x40000 && reg < 0x80000) || (reg >= 0x160000 && reg < 0x170000) || (reg >= 0xC0000 && reg < 0xD0000)
    let irq =
        (reg >= 0x44000 && reg < 0x44010)                     // DEISR..DEIER (legacy)
        || (reg >= 0x44200 && reg < 0x44204)                  // DISPLAY_INT_CTL
        || (reg >= 0x44400 && reg < 0x44500)                  // DE pipe/port/misc/hpd/pcu/gu_misc ISR/IMR/IIR/IER
        || (reg >= 0xC4000 && reg < 0xC4010)                  // SDE ISR/IMR/IIR/IER
        || (reg >= 0x60800 && reg < 0x64000 && (reg &&& 0xFF0) = 0x810)   // TRANS_PSR_IMR/IIR
    let dsb = reg >= I915_DSB_BASE && reg < I915_DSB_BASE + 4 * I915_DSB_PIPE_STRIDE && (reg - I915_DSB_BASE) % I915_DSB_PIPE_STRIDE < I915_DSB_ID_COUNT * I915_DSB_ID_STRIDE
    display && not irq && not dsb

/// Apply a seed (caller holds the lock; registers already at reset values).
let apply (g: Gpu) (s: Seed) =
    let auxCtl = set [ for (c, _) in I915_DP_AUX_CTL_REGS -> c ]
    let auxStatus = DP_AUX_CH_CTL_SEND_BUSY ||| DP_AUX_CH_CTL_DONE ||| DP_AUX_CH_CTL_TIME_OUT_ERROR ||| DP_AUX_CH_CTL_RECEIVE_ERROR
    let mutable n = 0
    for (reg, v) in s.Registers do
        if seedable reg && int64 reg + 4L <= g.Bar0Len then
            let v = if auxCtl.Contains reg then v &&& ~~~auxStatus else v
            g.Put(reg, v)
            n <- n + 1
    for (k, v) in s.Dkl do g.Dkl.[k] <- v
    // Firmware owns its power-well requests through the BIOS copies.
    for fam in I915_POWER_WELL_FAMILIES do
        let bios, driver = fam.[0], fam.[1]
        let req = g.U32 driver &&& 0xAAAAAAAAu
        if req <> 0u then
            g.Put(bios, g.U32 bios ||| req)
            g.Put(driver, g.U32 driver &&& ~~~req)
    // With --stolen-mb the GOP framebuffer lives in stolen memory, as on real
    // hardware: remap the seeded PTEs onto the start of DSM (i915's
    // initial_plane_phys_smem only inherits a BIOS fb inside stolen).
    let ggttPages =
        let stolenPages = int64 g.Opts.StolenMb * 256L - 256L
        match s.Stolen with
        | Some(mb, recorded) when g.Opts.StolenMb > 0 ->
            // Stolen-backed seed: rebase PTEs inside the recorded DSM onto the
            // DSM in use (the base follows the guest's top of low RAM).
            let size = uint64 mb * 0x100000UL
            s.Ggtt |> Array.map (fun (page, phys) ->
                if phys >= recorded && phys < recorded + size then page, g.Opts.StolenBase + (phys - recorded)
                else page, phys)
        | _ when g.Opts.StolenMb > 0 && int64 s.Ggtt.Length <= stolenPages ->
            s.Ggtt |> Array.sortBy fst |> Array.mapi (fun i (page, _) -> page, g.Opts.StolenBase + uint64 i * 4096UL)
        | _ -> s.Ggtt
    for (page, phys) in ggttPages do
        g.Ggtt.[page] <- phys
        let pte = int64 I915_GGTT_BASE + page * int64 I915_GGTT_PTE_SIZE
        if pte + 8L <= g.Bar0Len then g.Bar0.PutU64(int pte, phys ||| I915_GGTT_PTE_VALID)
    for (a, b) in s.Dpcd do if a < g.Dpcd.Length then g.Dpcd.[a] <- b
    g.DpcdTrained <- s.LinkTrained
    match s.Ext, g.Ext with
    | Some(dpcd, trained), Some k ->
        for (a, b) in dpcd do if a < k.Dpcd.Length then k.Dpcd.[a] <- b
        k.Trained <- trained
        match s.ExtSinkState with
        | Some(connected, lost, scdc) ->
            k.Connected <- connected
            k.Link.Lost <- lost
            for (a, b) in scdc do if a < k.Scdc.Length then k.Scdc.[a] <- b
        | None -> ()
        match s.ExtMst with
        | Some text when Mst.isMst k ->
            use md = JsonDocument.Parse text
            Mst.seedState g k md.RootElement
        | Some _ -> g.Log("[vfio-fakegpu] i915 seed-state warning: MST dock state, but the running sink is not a dock")
        | None -> ()
    | _ -> ()
    // A seed only fits the sink configuration it was captured with.
    let current = g.Edp.Spec.Name, (match g.Ext with Some k -> k.Spec.Kind + ":" + k.Spec.Name | None -> "none")
    match s.Sinks with
    | Some(mode, ext) when (mode, ext) <> current ->
        g.Log("[vfio-fakegpu] i915 seed-state warning: captured with edid_mode=" + mode + " ext_sink=" + ext
              + ", running edid_mode=" + fst current + " ext_sink=" + snd current)
    | _ -> ()
    // ... and the platform (seeds without "platform" are ADL-S).
    let seedPlat = g.Opts.SeedState |> Option.bind ModelOptions.seedPlatform |> Option.defaultValue "adl-s"
    if seedPlat <> g.Opts.Platform then
        g.Log("[vfio-fakegpu] i915 seed-state warning: captured on platform=" + seedPlat
              + ", running platform=" + g.Opts.Platform)
    g.AuxEdidSegment <- s.EdidSegment
    g.AuxEdidOffset <- s.EdidOffset
    // Plane tracking from the restored registers.
    for (off, pipe, plane, name) in I915_PLANE_REGS do
        let v = g.U32 off
        if v <> 0u then
            let key = struct (pipe, plane)
            if not (g.Planes.ContainsKey key) then g.Planes.[key] <- Dictionary<string, uint32>()
            g.Planes.[key].[name] <- v
    // Running pipes: timing generators restart from the seeded timings and phase.
    for (reg, pipe) in I915_TRANSCONF_REGS do
        if g.U32 reg &&& I915_TRANSCONF_ENABLE_BIT <> 0u then
            Timing.enable g pipe g.CurNs
            g.ActivePipes.Add pipe |> ignore
            let ps = g.Pipes.[pipe]
            match s.Pipes |> Array.tryFind (fun (p, _, _, _) -> p = pipe) with
            | Some(_, phase, frames, flips) ->
                ps.T0 <- g.CurNs - (phase % int64 (max 1.0 ps.FrameNs))
                // Vblanks before CurNs in the shifted frame are already accounted for.
                while ps.NextVblankNs <= g.CurNs do ps.VblanksDone <- ps.VblanksDone + 1L
                ps.FrameCount <- frames
                ps.FlipCount <- flips
            | None -> ()
    g.Log($"[vfio-fakegpu] i915 seed-state registers={n} ggtt={s.Ggtt.Length} pipes={g.ActivePipes.Count} link_trained={s.LinkTrained}")

let load (g: Gpu) (path: string) = apply g (parse (File.ReadAllText path))
