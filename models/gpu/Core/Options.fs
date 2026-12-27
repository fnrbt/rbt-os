namespace FakeGpu

open System
open System.Globalization

/// Model-relevant subset of the Python backend's argparse flags.
type ModelOptions =
    { Width: int                 // --width (320)
      Height: int                // --height (200)
      Bar0Size: uint64           // --size (16 MiB)
      Bar1Size: uint64           // --bar1-size .. --bar5-size (0)
      Bar2Size: uint64
      Bar3Size: uint64
      Bar4Size: uint64
      Bar5Size: uint64
      Vendor: uint16             // --vendor (0x8086)
      Device: uint16             // --device (0x4680)
      Proof: string option       // --proof PATH
      Ppm: string option         // --ppm PATH
      RequireFlush: bool         // --require-flush
      TraceAccess: bool          // --trace-access
      TraceBarAll: bool          // --trace-bar-all
      TraceLimit: int            // --trace-limit (512)
      PciMsiCap: bool            // --pci-msi-cap
      I915AckForcewake: bool     // --i915-ack-forcewake
      I915VirtualEdp: bool       // --i915-virtual-edp
      I915ScanoutSniff: bool     // --i915-scanout-sniff
      ProbeNoFb: bool            // --probe-no-fb
      /// --dump-state FILE: write the device state (JSON) when the model stops.
      DumpState: string option
      /// --seed-state FILE: boot (and reset) into a previously dumped state.
      SeedState: string option
      /// --hw-lint: log HWLINT lines for programming real hardware rejects.
      Bar32: bool                // --bar32: report BAR0/BAR2 as 32-bit (old behaviour)
      NoAperture: bool           // --no-aperture: BAR2 as plain memory (old behaviour)
      HwLint: bool
      /// --frame-dump-dir DIR / --frame-dump-max N (16): PNG per completed flip + at stop.
      FrameDumpDir: string option
      FrameDumpMax: int
      /// --stolen-mb N: report N MiB of Data Stolen Memory (GGC.GMS + BSM) at
      /// guest-physical --stolen-base (default 0x20000000), like a real
      /// BIOS.  The guest kernel's early quirk e820-reserves it itself.
      StolenMb: int
      /// --edid-mode WxH[@60]: eDP panel preset (EDID, timings, DPCD caps).
      EdidMode: string option
      /// --ext-sink dp:WxH[@60]: external DP monitor on DDI TC3.
      ExtSink: string option
      /// --ext-port ddi-b|tc1..tcN (ADL-P tc1..tc4, TGL tc1..tc6): the port the external sink is on
      /// (default ddi-b; ADL-S always uses TC3, a combo PHY there).
      ExtPort: string
      /// --tc-mode dp-alt|dp-alt:2|legacy|tbt: how an external sink on an
      /// ADL-P Type-C port is attached (USB-C DP alternate mode with 4 or 2
      /// lanes, a native DP/HDMI connector wired to the TC PHY, or a
      /// Thunderbolt DP tunnel).
      TcMode: string
      /// --psr-sink psr2|psr1|none: the eDP panel's panel self refresh
      /// capability (DPCD PSR / ALPM caps; default psr2 + Y coordinate).
      PsrSink: string
      TcLanes: int
      StolenBase: uint64
      /// --platform kbl|adl-s|adl-p|tgl|rpl-s|rpl-p|dg2|mtl (Platform.all): ADL-S desktop (8086:4680, default),
      /// the ADL-P laptop part (8086:46A6, display version 13), TGL-UP3
      /// (8086:9A49, display 12 with six Type-C ports); dg2: Arc A380
      /// (8086:56A5, discrete; descriptor + hooks only so far, Platform.fs).
      Platform: string
      /// --opregion / --no-opregion: firmware OpRegion + VBT at ASLS (default:
      /// on for ADL-P, which always has one; off for ADL-S, as before).
      OpRegion: bool option
      /// --ctl-file PATH: runtime command channel (hotplug, EDID, IRQ_HPD,
      /// link loss, sink knobs); see Control.fs.
      CtlFile: string option
      /// --ext-unplugged: the external sink starts with its cable unplugged.
      ExtUnplugged: bool
      /// --sink-knobs k=v,...: external sink / cable behaviour (LinkTypes.fs).
      SinkKnobs: string option
      /// --edp-knobs k=v,...: the same for the eDP panel link.
      EdpKnobs: string option
      /// --lmem-gb N (dg2): device-local memory size in GiB (default per SKU:
      /// g10 16, g11/g12 6).  0 = SKU default.
      LmemGb: int
      /// --rebar on|off (dg2): advertise the Resizable BAR capability on the
      /// LMEM BAR (on, like real cards) or not (small BAR only).
      Rebar: bool
      /// --dg2-sku g10|g11|g12 (dg2): which die (default g11, Arc A380 56A5).
      Dg2Sku: string
      /// Not a CLI flag: use a manual clock instead of the wall clock
      /// (deterministic replay / unit tests).
      DisableTimers: bool }

module ModelOptions =
    let defaults =
        { Width = 320; Height = 200
          Bar0Size = 16UL * 1024UL * 1024UL
          Bar1Size = 0UL; Bar2Size = 0UL; Bar3Size = 0UL; Bar4Size = 0UL; Bar5Size = 0UL
          Vendor = 0x8086us; Device = 0x4680us
          Proof = None; Ppm = None; RequireFlush = false
          TraceAccess = false; TraceBarAll = false; TraceLimit = 512
          PciMsiCap = false
          I915AckForcewake = false; I915VirtualEdp = false; I915ScanoutSniff = false
          ProbeNoFb = false
          DumpState = None; SeedState = None
          Bar32 = false; NoAperture = false; HwLint = false; FrameDumpDir = None; FrameDumpMax = 16
          StolenMb = 0; StolenBase = 0x20000000UL
          PsrSink = "psr2"
          EdidMode = None; ExtSink = None; ExtPort = "ddi-b"; TcMode = "dp-alt"; TcLanes = 4; Platform = "adl-s"; OpRegion = None
          CtlFile = None; ExtUnplugged = false; SinkKnobs = None; EdpKnobs = None
          LmemGb = 0; Rebar = true; Dg2Sku = "g11"
          DisableTimers = false }

    /// Python `int(text, 0)`: accepts 0x/0o/0b prefixes, underscores, sign.
    let parseInt (text: string) : int64 =
        let t = text.Trim().Replace("_", "")
        let neg, body =
            if t.StartsWith "-" then true, t.Substring 1
            elif t.StartsWith "+" then false, t.Substring 1
            else false, t
        let lower = body.ToLowerInvariant()
        let v =
            if lower.StartsWith "0x" then Convert.ToInt64(lower.Substring 2, 16)
            elif lower.StartsWith "0o" then Convert.ToInt64(lower.Substring 2, 8)
            elif lower.StartsWith "0b" then Convert.ToInt64(lower.Substring 2, 2)
            else Int64.Parse(lower, CultureInfo.InvariantCulture)
        if neg then -v else v

    let private valueFlags =
        set [ "--width"; "--height"; "--size"; "--bar1-size"; "--bar2-size"; "--bar3-size"; "--psr-sink"
              "--bar4-size"; "--bar5-size"; "--vendor"; "--device"; "--proof"; "--ppm"
              "--trace-limit"; "--dump-state"; "--seed-state"; "--frame-dump-dir"; "--frame-dump-max"; "--stolen-mb"; "--stolen-base"; "--edid-mode"; "--ext-sink"; "--platform"; "--ext-port"; "--tc-mode"; "--ctl-file"; "--sink-knobs"; "--edp-knobs"; "--lmem-gb"; "--rebar"; "--dg2-sku" ]

    /// Parse the model flags out of the full backend argv; unknown flags (and
    /// their values) are ignored so the frontend can share the same argv.
    /// (mb, base) from a seed file's "stolen" block, if any.
    let seedStolen (path: string) : (int * uint64) option =
        try
            use doc = System.Text.Json.JsonDocument.Parse(IO.File.ReadAllText path)
            match doc.RootElement.TryGetProperty "stolen" with
            | true, st ->
                let mb = st.GetProperty("mb").GetInt32()
                let b = st.GetProperty("base").GetString()
                Some(mb, UInt64.Parse(b.Substring 2, NumberStyles.HexNumber))
            | _ -> None
        with _ -> None

    /// "platform" of a seed file, if recorded.
    let seedPlatform (path: string) : string option =
        try
            use doc = System.Text.Json.JsonDocument.Parse(IO.File.ReadAllText path)
            match doc.RootElement.TryGetProperty "platform" with
            | true, p -> Some(p.GetString())
            | _ -> None
        with _ -> None

    /// (ext_port, tc_mode) of a seed file's "sinks" block, if recorded.
    let seedPort (path: string) : (string * string) option =
        try
            use doc = System.Text.Json.JsonDocument.Parse(IO.File.ReadAllText path)
            match doc.RootElement.TryGetProperty "sinks" with
            | true, s ->
                match s.TryGetProperty "ext_port", s.TryGetProperty "tc_mode" with
                | (true, p), (true, m) when p.ValueKind = Text.Json.JsonValueKind.String -> Some(p.GetString(), m.GetString())
                | _ -> None
            | _ -> None
        with _ -> None

    /// OpRegion present (it lives in the reserved top MiB of stolen memory).
    let hasOpRegion (o: ModelOptions) =
        o.StolenMb > 0 && defaultArg o.OpRegion (Platform.ofName o.Platform).Laptop
    /// Guest-physical OpRegion address: the start of the reserved (WOPCM)
    /// top MiB of DSM, which the OS never allocates (e820-reserved stolen).
    let opRegionAddr (o: ModelOptions) = o.StolenBase + uint64 o.StolenMb * 0x100000UL - 0x100000UL

    let parse (argv: string[]) : ModelOptions =
        let mutable o = defaults
        let mutable i = 0
        while i < argv.Length do
            let raw = argv.[i]
            let name, inlineValue =
                match raw.IndexOf '=' with
                | n when raw.StartsWith "--" && n > 0 -> raw.Substring(0, n), Some(raw.Substring(n + 1))
                | _ -> raw, None
            let value () =
                match inlineValue with
                | Some v -> v
                | None ->
                    if i + 1 >= argv.Length then failwith (name + " expects a value")
                    i <- i + 1
                    argv.[i]
            if valueFlags.Contains name then
                let v = value ()
                match name with
                | "--width" -> o <- { o with Width = int (Int32.Parse v) }
                | "--height" -> o <- { o with Height = int (Int32.Parse v) }
                | "--size" -> o <- { o with Bar0Size = uint64 (parseInt v) }
                | "--bar1-size" -> o <- { o with Bar1Size = uint64 (parseInt v) }
                | "--bar2-size" -> o <- { o with Bar2Size = uint64 (parseInt v) }
                | "--bar3-size" -> o <- { o with Bar3Size = uint64 (parseInt v) }
                | "--bar4-size" -> o <- { o with Bar4Size = uint64 (parseInt v) }
                | "--bar5-size" -> o <- { o with Bar5Size = uint64 (parseInt v) }
                | "--vendor" -> o <- { o with Vendor = uint16 (parseInt v) }
                | "--device" -> o <- { o with Device = uint16 (parseInt v) }
                | "--proof" -> o <- { o with Proof = Some v }
                | "--ppm" -> o <- { o with Ppm = Some v }
                | "--trace-limit" -> o <- { o with TraceLimit = Int32.Parse v }
                | "--dump-state" -> o <- { o with DumpState = Some v }
                | "--seed-state" -> o <- { o with SeedState = Some v }
                | "--frame-dump-dir" -> o <- { o with FrameDumpDir = Some v }
                | "--frame-dump-max" -> o <- { o with FrameDumpMax = Int32.Parse v }
                | "--stolen-mb" -> o <- { o with StolenMb = int (parseInt v) }
                | "--stolen-base" -> o <- { o with StolenBase = uint64 (parseInt v) }
                | "--edid-mode" -> o <- { o with EdidMode = Some v }
                | "--psr-sink" ->
                    match v.ToLowerInvariant() with
                    | "psr2" | "psr1" | "none" as p -> o <- { o with PsrSink = p }
                    | _ -> failwith ("--psr-sink " + v + ": expected psr2, psr1 or none")
                | "--ext-sink" -> o <- { o with ExtSink = Some v }
                | "--ctl-file" -> o <- { o with CtlFile = Some v }
                | "--sink-knobs" -> o <- { o with SinkKnobs = Some v }
                | "--edp-knobs" -> o <- { o with EdpKnobs = Some v }
                | "--ext-port" ->
                    match v.ToLowerInvariant() with
                    | "ddi-b" | "b" | "tc1" | "tc2" | "tc3" | "tc4" | "tc5" | "tc6" as p -> o <- { o with ExtPort = (if p = "b" then "ddi-b" else p) }
                    | _ -> failwith ("--ext-port " + v + ": expected ddi-b or tc1..tc6")
                | "--tc-mode" ->
                    match v.ToLowerInvariant() with
                    | "dp-alt" | "dp-alt:4" -> o <- { o with TcMode = "dp-alt"; TcLanes = 4 }
                    | "dp-alt:2" -> o <- { o with TcMode = "dp-alt"; TcLanes = 2 }
                    | "legacy" -> o <- { o with TcMode = "legacy"; TcLanes = 4 }
                    | "tbt" -> o <- { o with TcMode = "tbt"; TcLanes = 4 }
                    | _ -> failwith ("--tc-mode " + v + ": expected dp-alt, dp-alt:2, legacy or tbt")
                | "--platform" ->
                    // Any descriptor name (Platform.all); "adls"/"rpls"-style
                    // spellings without the dash are accepted too.
                    let w = v.ToLowerInvariant()
                    let names = Platform.all |> List.map (fun d -> d.Name)
                    match names |> List.tryFind (fun n -> n = w || n.Replace("-", "") = w) with
                    | Some n -> o <- { o with Platform = n }
                    | None -> failwith ("--platform " + v + ": expected " + String.concat ", " names)
                | "--lmem-gb" -> o <- { o with LmemGb = int (parseInt v) }
                | "--rebar" ->
                    match v.ToLowerInvariant() with
                    | "on" -> o <- { o with Rebar = true }
                    | "off" -> o <- { o with Rebar = false }
                    | _ -> failwith ("--rebar " + v + ": expected on or off")
                | "--dg2-sku" ->
                    match v.ToLowerInvariant() with
                    | "g10" | "g11" | "g12" as k -> o <- { o with Dg2Sku = k }
                    | _ -> failwith ("--dg2-sku " + v + ": expected g10, g11 or g12")
                | _ -> ()
            else
                match name with
                | "--require-flush" -> o <- { o with RequireFlush = true }
                | "--trace-access" -> o <- { o with TraceAccess = true }
                | "--trace-bar-all" -> o <- { o with TraceBarAll = true }
                | "--pci-msi-cap" -> o <- { o with PciMsiCap = true }
                | "--i915-ack-forcewake" -> o <- { o with I915AckForcewake = true }
                | "--i915-virtual-edp" -> o <- { o with I915VirtualEdp = true }
                | "--i915-scanout-sniff" -> o <- { o with I915ScanoutSniff = true }
                | "--probe-no-fb" -> o <- { o with ProbeNoFb = true }
                | "--hw-lint" -> o <- { o with HwLint = true }
                | "--no-aperture" -> o <- { o with NoAperture = true }
                | "--bar32" -> o <- { o with Bar32 = true }
                | "--opregion" -> o <- { o with OpRegion = Some true }
                | "--no-opregion" -> o <- { o with OpRegion = Some false }
                | "--ext-unplugged" -> o <- { o with ExtUnplugged = true }
                | _ -> ()
            i <- i + 1
        // A seed that is not there is an error, not a cold boot: the seed
        // helpers below would otherwise quietly fall back to defaults.
        match o.SeedState with
        | Some path when not (IO.File.Exists path) -> failwith ("--seed-state " + path + ": file not found")
        | _ -> ()
        // A seed carries the firmware's stolen-memory config (its framebuffer
        // lives there): adopt it unless --stolen-mb was given explicitly.
        let explicitStolen = argv |> Array.exists (fun a -> a = "--stolen-mb" || a.StartsWith "--stolen-mb=")
        let explicitBase = argv |> Array.exists (fun a -> a = "--stolen-base" || a.StartsWith "--stolen-base=")
        match o.SeedState with
        | Some path when not explicitStolen ->
            match seedStolen path with
            | Some(mb, b) -> o <- { o with StolenMb = mb; StolenBase = (if explicitBase then o.StolenBase else b) }
            | None -> ()
        | _ -> ()
        // The seed's platform (it is a property of the machine, like stolen
        // memory), unless --platform was given.
        let explicitPlatform = argv |> Array.exists (fun a -> a = "--platform" || a.StartsWith "--platform=")
        match o.SeedState with
        | Some path when not explicitPlatform ->
            match seedPlatform path with
            | Some p -> o <- { o with Platform = p }
            | None -> ()
        | _ -> ()
        // ... and where its external sink was attached.
        let explicitPort = argv |> Array.exists (fun a -> a.StartsWith "--ext-port" || a.StartsWith "--tc-mode")
        match o.SeedState with
        | Some path when not explicitPort ->
            match seedPort path with
            | Some(p, m) ->
                let lanes = if m = "dp-alt:2" then 2 else 4
                o <- { o with ExtPort = p; TcMode = (if m.StartsWith "dp-alt" then "dp-alt" else m); TcLanes = lanes }
            | None -> ()
        | _ -> ()
        // HDMI on a Type-C port can only be a native (legacy) connector.
        if o.ExtPort.StartsWith "tc" && (defaultArg o.ExtSink "").StartsWith "hdmi" then
            o <- { o with TcMode = "legacy"; TcLanes = 4 }
        // DG2: a discrete card has no system-memory stolen range and no
        // OpRegion; its device ID comes from the SKU (Dg2.fs).
        if o.Platform = "dg2" then
            let dev = match o.Dg2Sku with "g10" -> 0x56A0us | "g12" -> 0x56A3us | _ -> 0x56A5us
            if o.Device = 0x4680us then o <- { o with Device = dev }
            o <- { o with StolenMb = 0; OpRegion = Some false; Bar0Size = 16UL * 1024UL * 1024UL; Bar2Size = 256UL * 1024UL * 1024UL }
        // The platform's device ID unless another non-ADL-S ID was asked
        // for; laptop firmware always reserves stolen memory (and the OpRegion).
        let d = Platform.ofName o.Platform
        if o.Device = 0x4680us then o <- { o with Device = d.DeviceId }
        if d.Laptop && o.StolenMb = 0 then o <- { o with StolenMb = 128 }
        if o.Device = Platform.kbl.DeviceId && d.GraphicsVer <> 900 then
            failwith "PCI 8086:5916 requires --platform kbl"
        if d.GraphicsVer = 900 then
            if o.Vendor <> 0x8086us || o.Device <> d.DeviceId then
                failwith "--platform kbl requires PCI 8086:5916"
            if o.StolenBase + uint64 o.StolenMb * 0x100000UL > 0x100000000UL then
                failwith "--platform kbl requires stolen memory below 4 GiB (32-bit BDSM)"
            if o.ExtSink.IsSome || o.OpRegion = Some true then
                failwith "--platform kbl models firmware scanout only; no external sink or OpRegion"
            o <- { o with OpRegion = Some false }
        if d.HasTypeC && o.ExtPort.StartsWith "tc" && int o.ExtPort.[2] - int '0' > Platform.tcCount d then
            failwith ("--ext-port " + o.ExtPort + ": " + d.Name + " has " + string (Platform.tcCount d) + " Type-C ports")
        o

    let barSize (o: ModelOptions) (index: int) =
        match index with
        | 0 -> o.Bar0Size
        | 1 -> o.Bar1Size
        | 2 -> o.Bar2Size
        | 3 -> o.Bar3Size
        | 4 -> o.Bar4Size
        | 5 -> o.Bar5Size
        | _ -> 0UL
