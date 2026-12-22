/// Model flags (QEMU `args=` string, split on whitespace).
namespace FakeWifi.Mt7922

open System

type MtOptions =
    { /// MAC address; None = the QEMU NIC's mac= property, else a MediaTek-OUI default.
      Mac: byte[] option
      DeviceId: int
      Revision: int
      SubsysVendor: int
      SubsysDevice: int
      /// HW_REV low byte (ASIC revision = 0x7922_00xx).
      AsicRev: int
      /// Firmware-reported chip capability bits (NIC_CAPAB CHIP_CAP TLV).
      ChipCap: uint64
      /// Hardware rfkill switch position (true = radio enabled).
      RfkillSwitchOn: bool
      /// eFuse HW_TYPE byte (bit 0 selects the CLC power table variant).
      EfuseHwType: int
      /// Firmware event/boot latencies (ns of guest time).
      McuLatencyNs: int64
      FwBootNs: int64
      WfsysInitNs: int64
      OwnSyncNs: int64
      /// Access-point / environment spec for the shared air (see models/wifi/Air), e.g.
      /// "ap ssid=fsc-open bssid=02:00:00:00:01:00 chan=5g:36 sec=open".  Repeatable with ';'.
      Env: string
      /// Log register accesses the model doesn't know.
      Verbose: bool
      TraceRegs: bool
      TraceMcu: bool
      /// Hardware lint: log driver programming that real hardware would reject.
      HwLint: bool }

module MtOptions =
    let defaults =
        { Mac = None; DeviceId = 0x0616; Revision = 0x00
          SubsysVendor = 0x14c3; SubsysDevice = 0x0616
          AsicRev = 0x10
          ChipCap = 0x0BUL            // CLC_EVT_EN | RSSI_NOTIFY_EVT_EN | WF_RF_PIN_CTRL_EVT_EN
          RfkillSwitchOn = true
          EfuseHwType = 0
          McuLatencyNs = 60_000L; FwBootNs = 30_000_000L; WfsysInitNs = 5_000_000L; OwnSyncNs = 30_000L
          Env = ""
          Verbose = false; TraceRegs = false; TraceMcu = false; HwLint = true }

    let parseInt (s: string) =
        let s = s.Trim()
        if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parseMac (s: string) =
        let parts = s.Split(':', '-')
        if parts.Length <> 6 then failwith ("bad MAC " + s)
        parts |> Array.map (fun p -> Convert.ToByte(p, 16))

    let parse (argv: string[]) : MtOptions =
        let args = argv |> Array.collect (fun a -> a.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries))
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= args.Length then failwith ("missing value for " + args.[i - 1])
            args.[i]
        while i < args.Length do
            let a = args.[i]
            let key, inl =
                match a.IndexOf '=' with
                | p when p > 0 && a.StartsWith "--" -> a.Substring(0, p), Some (a.Substring(p + 1))
                | _ -> a, None
            let value () = match inl with Some v -> v | None -> next ()
            match key with
            | "--mac" -> o <- { o with Mac = Some (parseMac (value ())) }
            | "--device-id" -> o <- { o with DeviceId = int (parseInt (value ())) }
            | "--revision" -> o <- { o with Revision = int (parseInt (value ())) }
            | "--subsys" ->
                let v = value ()
                let p = v.Split(':')
                o <- { o with SubsysVendor = Convert.ToInt32(p.[0], 16); SubsysDevice = Convert.ToInt32(p.[1], 16) }
            | "--asic-rev" -> o <- { o with AsicRev = int (parseInt (value ())) }
            | "--chip-cap" -> o <- { o with ChipCap = uint64 (parseInt (value ())) }
            | "--rfkill-off" -> o <- { o with RfkillSwitchOn = false }
            | "--efuse-hw-type" -> o <- { o with EfuseHwType = int (parseInt (value ())) }
            | "--mcu-latency-us" -> o <- { o with McuLatencyNs = parseInt (value ()) * 1000L }
            | "--fw-boot-ms" -> o <- { o with FwBootNs = parseInt (value ()) * 1_000_000L }
            | "--env" ->
                let v = value ()
                o <- { o with Env = (if o.Env = "" then v else o.Env + ";" + v) }
            | "--env-file" -> o <- { o with Env = (if o.Env = "" then "" else o.Env + ";") + IO.File.ReadAllText(value ()).Trim().Replace('\n', ';') }
            | "--verbose" | "-v" -> o <- { o with Verbose = true }
            | "--trace-regs" -> o <- { o with TraceRegs = true }
            | "--trace-mcu" -> o <- { o with TraceMcu = true }
            | "--hw-lint" -> o <- { o with HwLint = true }
            | "--no-hw-lint" -> o <- { o with HwLint = false }
            | _ -> failwith ("unknown model option " + a)
            i <- i + 1
        o
