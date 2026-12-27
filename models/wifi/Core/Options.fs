/// Model flags (QEMU `args=` string, split on whitespace).
namespace FakeWifi

open System

type WifiOptions =
    { /// PCI device id selects the transport as well as the MAC.
      DeviceId: int
      Revision: int
      SubsysVendor: int
      SubsysDevice: int
      /// Decompressed firmware image the guest will load (the model's "personality").
      Firmware: string
      /// Decompressed PNVM reference for checking the guest's DMA payloads.
      Pnvm: string option
      BlankRfId: bool
      StrapMac: bool
      /// Station MAC address (OTP); None = from the QEMU mac= property.
      Mac: byte[] option
      /// Radio environment description (APs); "" = built-in default set.
      Env: string
      /// Hardware rfkill switch asserted at power-on.
      RfKill: bool
      /// Log every host command / notification.
      TraceCmds: bool
      /// Log every register access.
      TraceRegs: bool
      /// Firmware host-command latency (ns).
      CmdLatencyNs: int64
      Verbose: bool }
    member o.Iwl7000 = o.DeviceId = 0x095A
    member o.FhBoot = o.Iwl7000 || o.DeviceId = 0x24F3 || o.DeviceId = 0x24F4 || o.DeviceId = 0x24FD
    member o.Cc = o.DeviceId = 0x2723
    member o.Discrete = o.FhBoot || o.Cc || o.DeviceId = 0x2725
    member o.TxPtrMask = if o.FhBoot || o.Cc then 255 else 0xFFFF
    member o.MacType =
        match o.DeviceId with
        | 0x095A -> 0x21
        | 0x24F3 | 0x24F4 -> 0x20
        | 0x24FD -> 0x23
        | 0x2723 -> 0x34
        | 0x2725 -> 0x42
        | _ -> 0x37
    member o.Model =
        match o.DeviceId with
        | 0x095A -> "7265D"
        | 0x24F3 | 0x24F4 -> "8260"
        | 0x24FD -> "8265"
        | 0x2723 -> "AX200"
        | 0x2725 -> "AX210"
        | _ -> "AX211"
    // First Intel SKU in each linux-firmware GF PNVM, with words 1 and 2 zero.
    member o.Sku = if o.Cc || o.FhBoot then 0u elif o.Discrete then 0x610d0u else 0x610d1u

module WifiOptions =
    let defaults =
        { DeviceId = 0x51F0; Revision = 0x01; SubsysVendor = 0x8086; SubsysDevice = 0x0090
          Firmware = "/lib/firmware/iwlwifi-so-a0-gf-a0-89.ucode"
          Pnvm = None; BlankRfId = false; StrapMac = false
          Mac = None; Env = ""; RfKill = false; TraceCmds = false; TraceRegs = false
          CmdLatencyNs = 30_000L; Verbose = false }

    let parseInt (s: string) =
        let s = s.Trim()
        if s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parseMac (s: string) =
        let parts = s.Split(':', '-')
        if parts.Length <> 6 then failwith ("bad MAC " + s)
        parts |> Array.map (fun p -> Convert.ToByte(p, 16))

    let parse (argv: string[]) : WifiOptions =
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
            | "--device-id" -> o <- { o with DeviceId = int (parseInt (v ())) }
            | "--platform" ->
                match (v ()).ToLowerInvariant() with
                | "adl-p" -> o <- { o with DeviceId = 0x51F0 }
                | "adl-s" -> o <- { o with DeviceId = 0x7AF0 }
                | "7265d" -> o <- { o with DeviceId = 0x095A; SubsysDevice = 0x5010; Revision = 0x59 }
                | "8260" -> o <- { o with DeviceId = 0x24F3; SubsysDevice = 0x0010; Revision = 0x3A }
                | "8265" -> o <- { o with DeviceId = 0x24FD; SubsysDevice = 0x0010; Revision = 0x78 }
                | "ax200" -> o <- { o with DeviceId = 0x2723; SubsysDevice = 0x0084; Revision = 0x1A }
                | "ax210" -> o <- { o with DeviceId = 0x2725 }
                | p -> failwith ("unknown platform " + p)
            | "--revision" -> o <- { o with Revision = int (parseInt (v ())) }
            | "--subsys" ->
                let s = (v ()).Split(':')
                o <- { o with SubsysVendor = int (parseInt ("0x" + s.[0])); SubsysDevice = int (parseInt ("0x" + s.[1])) }
            | "--fw" -> o <- { o with Firmware = v () }
            | "--pnvm" -> o <- { o with Pnvm = Some(v ()) }
            | "--blank-rf-id" -> o <- { o with BlankRfId = true }
            | "--strap-mac" -> o <- { o with StrapMac = true }
            | "--mac" -> o <- { o with Mac = Some(parseMac (v ())) }
            | "--env" -> o <- { o with Env = v () }
            | "--env-file" -> o <- { o with Env = System.IO.File.ReadAllText(v ()).Trim() }
            | "--rfkill" -> o <- { o with RfKill = true }
            | "--trace-cmds" -> o <- { o with TraceCmds = true }
            | "--trace-regs" -> o <- { o with TraceRegs = true }
            | "--cmd-latency-us" -> o <- { o with CmdLatencyNs = parseInt (v ()) * 1000L }
            | "--verbose" -> o <- { o with Verbose = true }
            | "--hw-lint" -> ()
            | _ -> failwith ("unknown model flag " + a)
            i <- i + 1
        o
