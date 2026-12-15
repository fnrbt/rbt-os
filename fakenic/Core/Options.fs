/// Model flags (QEMU `args=` string, split on whitespace).
namespace FakeNic

open System

type NicOptions =
    { /// MAC address; None = taken from the QEMU NIC (mac= property) or the default.
      Mac: byte[] option
      DeviceId: int
      Revision: int
      SubsysVendor: int
      SubsysDevice: int
      /// Fastest speed the simulated link partner supports (10/100/1000/2500).
      LinkPartnerMbps: int
      /// Link partner advertises symmetric+asymmetric PAUSE.
      LinkPartnerPause: bool
      /// Link partner advertises EEE.
      LinkPartnerEee: bool
      /// Cable plugged in (without a netdev backend; with one, the backend's link state wins).
      Cable: bool
      /// Autonegotiation time from restart to link up (2.5GBASE-T takes seconds on real HW).
      AutonegNs: int64
      /// MDIO frame time (MDIC READY delay).
      MdioNs: int64
      /// Time from CTRL.RST to EECD.AUTO_RD.
      AutoReadNs: int64
      /// Time from PHY reset deassertion to PHPM.RST_COMP.
      PhyResetNs: int64
      /// Flash present (EECD.FLASH_DETECTED: checksummed shadow RAM; else iNVM-only parts).
      Flash: bool
      /// Corrupt the NVM checksum (negative test).
      BadChecksum: bool
      /// Hardware lint: log driver programming that real hardware would reject.
      HwLint: bool
      /// Test knob: no MSI-X capability (exercises igc's MSI fallback).
      NoMsix: bool
      Verbose: bool
      /// Trace every register access to the log.
      TraceRegs: bool }

module NicOptions =
    let defaults =
        { Mac = None; DeviceId = IgcRegs.igcDevI226V; Revision = 0x04
          SubsysVendor = 0x8086; SubsysDevice = 0x0000
          LinkPartnerMbps = 2500; LinkPartnerPause = true; LinkPartnerEee = true; Cable = true
          AutonegNs = 2_000_000_000L; MdioNs = 20_000L; AutoReadNs = 500_000L; PhyResetNs = 1_000_000L
          Flash = true; BadChecksum = false; HwLint = false; NoMsix = false; Verbose = false; TraceRegs = false }

    let parseInt (s: string) =
        let s = s.Trim()
        if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parseMac (s: string) =
        let parts = s.Split(':', '-')
        if parts.Length <> 6 then failwith ("bad MAC " + s)
        parts |> Array.map (fun p -> Convert.ToByte(p, 16))

    let parse (argv: string[]) : NicOptions =
        let mutable o = defaults
        let mutable i = 0
        let value () =
            if i + 1 >= argv.Length then failwith (argv.[i] + " expects a value")
            i <- i + 1
            argv.[i]
        while i < argv.Length do
            let a = argv.[i]
            let a, inline' =
                match a.IndexOf '=' with
                | n when a.StartsWith "--" && n > 0 -> a.Substring(0, n), Some(a.Substring(n + 1))
                | _ -> a, None
            let v () = match inline' with Some x -> x | None -> value ()
            match a with
            | "--mac" -> o <- { o with Mac = Some(parseMac (v ())) }
            | "--device-id" -> o <- { o with DeviceId = int (parseInt (v ())) }
            | "--revision" -> o <- { o with Revision = int (parseInt (v ())) }
            | "--subsys" ->
                let s = (v ()).Split(':')
                o <- { o with SubsysVendor = int (parseInt ("0x" + s.[0])); SubsysDevice = int (parseInt ("0x" + s.[1])) }
            | "--link-speed" -> o <- { o with LinkPartnerMbps = int (parseInt (v ())) }
            | "--lp-no-pause" -> o <- { o with LinkPartnerPause = false }
            | "--lp-no-eee" -> o <- { o with LinkPartnerEee = false }
            | "--no-cable" -> o <- { o with Cable = false }
            | "--autoneg-ms" -> o <- { o with AutonegNs = parseInt (v ()) * 1_000_000L }
            | "--no-flash" -> o <- { o with Flash = false }
            | "--bad-nvm-checksum" -> o <- { o with BadChecksum = true }
            | "--hw-lint" -> o <- { o with HwLint = true }
            | "--no-msix" -> o <- { o with NoMsix = true }
            | "--verbose" -> o <- { o with Verbose = true }
            | "--trace-regs" -> o <- { o with TraceRegs = true }
            | _ -> failwith ("unknown model flag " + a)
            i <- i + 1
        if not (List.contains o.LinkPartnerMbps [ 10; 100; 1000; 2500 ]) then
            failwith "--link-speed must be 10, 100, 1000 or 2500"
        o
