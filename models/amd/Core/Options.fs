/// Model flags (QEMU `args=` string, split on whitespace).
namespace FakeAmd

open System

type AmdOptions =
    { Chip: ChipDesc
      /// UMA frame buffer carve-out ("stolen" system RAM) size in MiB.  The
      /// SBIOS reserves it; amdgpu reads its size from NBIO RCC_CONFIG_MEMSIZE.
      VramMb: int
      /// Guest-physical base of the carve-out; 0 = top of RAM below 4 GiB
      /// (LowRamMb) minus VramMb, which is where the harness puts it.
      VramBase: uint64
      LowRamMb: int
      /// Directory with the host's amdgpu firmware (read-only), e.g.
      /// /lib/firmware/amdgpu; used only to cross-check what the driver loads.
      FwDir: string
      Discovery: string
      Vbios: string
      Scanout: bool
      Navi22Engines: bool
      Verbose: bool
      TraceRegs: bool }

module AmdOptions =
    let defaults =
        { Chip = Chips.raven; VramMb = 256; VramBase = 0UL; LowRamMb = 0
          FwDir = ""; Discovery = ""; Vbios = ""; Scanout = false; Navi22Engines = false; Verbose = false; TraceRegs = false }

    let parseInt (s: string) =
        let s = s.Trim()
        if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parse (argv: string[]) : AmdOptions =
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith ("missing value for " + argv.[i - 1])
            argv.[i]
        while i < argv.Length do
            match argv.[i] with
            | "--chip" ->
                let n = next ()
                o <- { o with Chip = (match Chips.byName n with Some c -> c | None -> failwith ("unknown chip " + n)) }
            | "--vram-mb" -> o <- { o with VramMb = int (parseInt (next ())) }
            | "--vram-base" -> o <- { o with VramBase = uint64 (parseInt (next ())) }
            | "--low-ram-mb" -> o <- { o with LowRamMb = int (parseInt (next ())) }
            | "--fw-dir" -> o <- { o with FwDir = next () }
            | "--discovery" -> o <- { o with Discovery = next () }
            | "--vbios" -> o <- { o with Vbios = next () }
            | "--scanout" -> o <- { o with Scanout = true }
            | "--navi22-engines" -> o <- { o with Navi22Engines = true }
            | "--verbose" -> o <- { o with Verbose = true }
            | "--trace-regs" -> o <- { o with TraceRegs = true }
            | "" -> ()
            | a -> failwith ("unknown option " + a)
            i <- i + 1
        if o.Scanout && (not o.Chip.IsApu || o.VramMb < 16) then
            invalidArg "argv" "--scanout needs a Vega APU and at least 16 MiB of VRAM"
        if o.Navi22Engines && o.Chip.IsApu then
            invalidArg "argv" "--navi22-engines requires --chip navi22"
        if o.Chip.IsApu && (o.Discovery <> "" || o.Vbios <> "") then
            invalidArg "argv" "--discovery and --vbios require --chip navi22"
        o

    /// Carve-out base: explicit, or top of low RAM.
    let vramBase (o: AmdOptions) =
        if o.VramBase <> 0UL then o.VramBase
        elif o.LowRamMb > 0 then uint64 (o.LowRamMb - o.VramMb) * 1048576UL
        else 0UL
