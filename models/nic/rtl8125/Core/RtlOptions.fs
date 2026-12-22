/// Model flags for the RTL8125B and RTL8168H (QEMU `args=` string).
namespace FakeNic.Rtl

open System

type RtlOptions =
    { /// MAC address; None = the QEMU NIC's mac= property or the default.
      Mac: byte[] option
      DeviceId: int
      Revision: int
      SubsysVendor: int
      SubsysDevice: int
      /// Fastest speed the simulated link partner supports (10/100/1000/2500).
      LinkPartnerMbps: int
      LinkPartnerPause: bool
      LinkPartnerEee: bool
      /// Cable plugged in (without a netdev backend; with one, the backend's link state wins).
      Cable: bool
      /// Autonegotiation time from (re)start to link up.
      AutonegNs: int64
      /// GPHY_OCP access time (flag bit 31 busy).
      PhyOcpNs: int64
      /// PHY MCU halt time after a patch request (0xB820 bit 4 -> 0xB800 bit 6).
      PatchReadyNs: int64
      /// BMCR soft reset duration.
      PhyResetNs: int64
      /// Board firmware left the PHY powered down (BMCR.PDOWN) before the OS.
      PhyDownAtBoot: bool
      /// Hardware lint: log driver programming that real hardware would reject.
      HwLint: bool
      /// Test knob: no MSI-X capability (exercises r8169's MSI path).
      NoMsix: bool
      Verbose: bool
      TraceRegs: bool }
    member o.Is8168 = o.DeviceId = Rtl8125Regs.rtlDev8168
    member o.MmioSize = if o.Is8168 then Rtl8125Regs.rtlMmioSize8168 else Rtl8125Regs.rtlMmioSize
    member o.Chip = if o.Is8168 then "RTL8168h/8111h" else "RTL8125B"

module RtlOptions =
    let defaults =
        { Mac = None; DeviceId = Rtl8125Regs.rtlDev8125; Revision = Rtl8125Regs.rtlRev8125B
          SubsysVendor = 0x10EC; SubsysDevice = 0x0123
          LinkPartnerMbps = 2500; LinkPartnerPause = true; LinkPartnerEee = true; Cable = true
          AutonegNs = 2_500_000_000L; PhyOcpNs = 2_000L; PatchReadyNs = 600_000L; PhyResetNs = 2_000_000L
          PhyDownAtBoot = false; HwLint = false; NoMsix = false; Verbose = false; TraceRegs = false }

    let parseInt (s: string) =
        let s = s.Trim()
        if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parseMac (s: string) =
        let parts = s.Split(':', '-')
        if parts.Length <> 6 then failwith ("bad MAC " + s)
        parts |> Array.map (fun p -> Convert.ToByte(p, 16))

    let parse (argv: string[]) : RtlOptions =
        let mutable o = defaults
        let mutable revisionSet = false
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
            | "--revision" ->
                revisionSet <- true
                o <- { o with Revision = int (parseInt (v ())) }
            | "--subsys" ->
                let s = (v ()).Split(':')
                o <- { o with SubsysVendor = int (parseInt ("0x" + s.[0])); SubsysDevice = int (parseInt ("0x" + s.[1])) }
            | "--link-speed" -> o <- { o with LinkPartnerMbps = int (parseInt (v ())) }
            | "--lp-no-pause" -> o <- { o with LinkPartnerPause = false }
            | "--lp-no-eee" -> o <- { o with LinkPartnerEee = false }
            | "--no-cable" -> o <- { o with Cable = false }
            | "--autoneg-ms" -> o <- { o with AutonegNs = parseInt (v ()) * 1_000_000L }
            | "--phy-down-at-boot" -> o <- { o with PhyDownAtBoot = true }
            | "--hw-lint" -> o <- { o with HwLint = true }
            | "--no-msix" -> o <- { o with NoMsix = true }
            | "--verbose" -> o <- { o with Verbose = true }
            | "--trace-regs" -> o <- { o with TraceRegs = true }
            | _ -> failwith ("unknown model flag " + a)
            i <- i + 1
        if not (List.contains o.LinkPartnerMbps [ 10; 100; 1000; 2500 ]) then
            failwith "--link-speed must be 10, 100, 1000 or 2500"
        if o.Is8168 && not revisionSet then { o with Revision = Rtl8125Regs.rtlRev8168H }
        else o
