/// Frontend command-line options. Mirrors the argparse flags of
/// scripts/fake_gpu_vfio_user.py; unknown flags are ignored (they belong to the model).
namespace FakeGpu.Vfu

open System
open System.Globalization

type FrontendOptions =
    { Socket: string
      /// BAR sizes from --size / --barN-size; None = flag not given.
      BarSizes: uint64 option[]
      Timeout: float
      Proof: string option
      ExitOnPass: bool
      Vendor: uint16 option
      Device: uint16 option
      MaxMessage: int
      MaxXfer: int
      MaxFds: int
      TraceAccess: bool
      TraceBarAll: bool
      TraceLimit: int
      PciMsiCap: bool
      IrqIntxCount: int
      IrqMsiCount: int
      TraceJsonl: string option
      TraceJsonlHashOver: int
      DmaSnapshotDir: string option
      /// --vfu-dma-layout spec|qemu10|auto (message-DMA wire layout; see native/patches/README.md)
      VfuDmaLayout: string
      /// --model NAME (stub | <factory>). None = auto.
      Model: string option
      /// The raw argv, passed through to the model's option parser.
      Argv: string[] }

module FrontendOptions =
    /// Python's int(text, 0): accepts 0x.., 0o.., 0b.., decimal.
    let parseInt (text: string) : int64 =
        let t = text.Trim().Replace("_", "")
        let neg, t = if t.StartsWith "-" then true, t.Substring 1 else false, t
        let v =
            if t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
                Convert.ToInt64(t.Substring 2, 16)
            elif t.StartsWith("0o", StringComparison.OrdinalIgnoreCase) then
                Convert.ToInt64(t.Substring 2, 8)
            elif t.StartsWith("0b", StringComparison.OrdinalIgnoreCase) then
                Convert.ToInt64(t.Substring 2, 2)
            else
                Int64.Parse(t, CultureInfo.InvariantCulture)
        if neg then -v else v

    /// Flags (taking a value) that the frontend knows; used to skip values when scanning.
    let private valueFlags =
        set [ "--socket"; "--size"; "--bar1-size"; "--bar2-size"; "--bar3-size"; "--bar4-size"; "--bar5-size"
              "--timeout"; "--proof"; "--vendor"; "--device"; "--max-message"; "--max-xfer"; "--max-fds"
              "--trace-limit"; "--irq-intx-count"; "--irq-msi-count"; "--model"
              "--trace-jsonl"; "--trace-jsonl-hash-over"; "--dma-snapshot-dir"; "--dma-snapshot-max-pages"
              "--ppm"; "--vfu-dma-layout"; "--width"; "--height"; "--amdgpu-vram-mb" ]

    let parse (argv: string[]) : FrontendOptions =
        // support --flag=value as well as --flag value
        let args =
            argv
            |> Array.collect (fun a ->
                if a.StartsWith "--" && a.Contains "=" then
                    let i = a.IndexOf '='
                    [| a.Substring(0, i); a.Substring(i + 1) |]
                else [| a |])
        let values = Collections.Generic.Dictionary<string, string>()
        let switches = Collections.Generic.HashSet<string>()
        let mutable i = 0
        while i < args.Length do
            let a = args.[i]
            if valueFlags.Contains a && i + 1 < args.Length then
                values.[a] <- args.[i + 1]
                i <- i + 2
            else
                if a.StartsWith "--" then switches.Add a |> ignore
                i <- i + 1
        let get k = match values.TryGetValue k with | true, v -> Some v | _ -> None
        let getInt k d = get k |> Option.map (parseInt >> int) |> Option.defaultValue d
        let barSizes =
            [| get "--size"; get "--bar1-size"; get "--bar2-size"; get "--bar3-size"; get "--bar4-size"; get "--bar5-size" |]
            |> Array.map (Option.map (parseInt >> uint64))
        match get "--socket" with
        | None -> failwith "--socket is required"
        | Some sock ->
            { Socket = sock
              BarSizes = barSizes
              Timeout = get "--timeout" |> Option.map (fun s -> Double.Parse(s, CultureInfo.InvariantCulture)) |> Option.defaultValue 40.0
              Proof = get "--proof"
              ExitOnPass = switches.Contains "--exit-on-pass"
              Vendor = get "--vendor" |> Option.map (parseInt >> uint16)
              Device = get "--device" |> Option.map (parseInt >> uint16)
              MaxMessage = getInt "--max-message" (2 * 1024 * 1024)
              MaxXfer = getInt "--max-xfer" (1024 * 1024)
              MaxFds = getInt "--max-fds" 16
              TraceAccess = switches.Contains "--trace-access"
              TraceBarAll = switches.Contains "--trace-bar-all"
              TraceLimit = getInt "--trace-limit" 512
              PciMsiCap = switches.Contains "--pci-msi-cap"
              IrqIntxCount = getInt "--irq-intx-count" 0
              IrqMsiCount = getInt "--irq-msi-count" 0
              TraceJsonl = get "--trace-jsonl"
              TraceJsonlHashOver = getInt "--trace-jsonl-hash-over" -1
              DmaSnapshotDir = get "--dma-snapshot-dir"
              VfuDmaLayout = get "--vfu-dma-layout" |> Option.defaultValue "auto"
              Model = get "--model"
              Argv = argv }
