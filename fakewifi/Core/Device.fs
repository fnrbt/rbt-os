/// Intel Wi-Fi 6E AX210 (TY/GF) and AX211 (SO/GF) as iwlwifi/iwlmvm sees them.
namespace FakeWifi

open System
open FakeWifi.Air

type WifiDevice(opts: WifiOptions, host: IWifiHost, clock: IDeviceClock, qemuMac: byte[] option) =
    let log (level: int) (msg: string) = host.Log(level, msg)
    let ucode =
        try Ucode.parse opts.Firmware
        with ex -> failwith ($"firmware image {opts.Firmware}: {ex.Message}")
    let mac = match opts.Mac, qemuMac with
              | Some m, _ -> m
              | None, Some m -> m
              | None, None -> [| 0x00uy; 0x93uy; 0x37uy; 0x10uy; 0x20uy; 0x30uy |]
    let trans = Transport(opts, host, clock, ucode)
    let fw = Firmware(opts, trans, ucode, log)
    let mutable pci : PciConfig = Unchecked.defaultof<_>
    let mediumLog = { new IMediumLog with member _.Log(l, m) = host.Log(l, m) }
    /// --verbose: one line per IPv4 TCP frame across the uplink (first 400)
    let mutable upLogged = 0
    let upTrace (dir: string) (e: byte[]) =
        if opts.Verbose && upLogged < 400 && e.Length >= 34 && e.[12] = 0x08uy && e.[13] = 0uy && e.[23] = 6uy then
            upLogged <- upLogged + 1
            let ihl = 4 * (int e.[14] &&& 0xF)
            let t = 14 + ihl
            if e.Length >= t + 14 then
                let sp = (int e.[t] <<< 8) ||| int e.[t + 1]
                let dp = (int e.[t + 2] <<< 8) ||| int e.[t + 3]
                let total = (int e.[16] <<< 8) ||| int e.[17]
                let csum = (int e.[t + 16] <<< 8) ||| int e.[t + 17]
                log 0 ($"uplink {dir} tcp {e.[26]}.{e.[27]}.{e.[28]}.{e.[29]}:{sp} -> {e.[30]}.{e.[31]}.{e.[32]}.{e.[33]}:{dp} flags 0x{e.[t + 13]:x2} iplen {total} eth {e.Length} csum 0x{csum:x4}")
    let uplink = { new IUplink with member _.Send(eth) = upTrace "out" eth; host.HasBackend && host.Send(eth, eth.Length) }
    let env = Environment(clock, mediumLog, uplink, opts.Env)
    do env.Build()
    let radio = Radio(fw, env, mac)
    do
        pci <- PciConfig(opts.Discrete, (fun () -> log 0 "FLR"; trans.DeviceReset()), (fun o n -> log 0 ($"power D{o} -> D{n}")))
        trans.OnFwStart <- (fun () -> fw.Start())
        trans.OnFwStop <- (fun () -> fw.Stop(); radio.Reset())
        trans.OnDoorbell <- (fun v -> fw.Doorbell v)
        trans.OnHostCommand <- (fun g c v s d -> fw.HostCommand g c v s d)
        trans.SetMac mac
        Mvm.register fw opts mac
        Mvm.registerConfig fw
        Ops.register fw radio
        Sta.register fw radio
        log 0 ($"{opts.Model} 8086:{opts.DeviceId:x4} rev {opts.Revision:x2} subsys {opts.SubsysVendor:x4}:{opts.SubsysDevice:x4} fw {ucode.Human} ({ucode.VersionString}) {ucode.CmdVersions.Count} cmd versions mac {Le.mac mac 0}")

    member _.VendorId = 0x8086
    member _.DeviceId = opts.DeviceId
    member _.Revision = opts.Revision
    member _.Mac = mac
    member _.Pci = pci
    member _.Trans = trans
    member _.Fw = fw
    member _.BarRead(off, buf, len) = trans.BarRead(off, buf, len)
    member _.BarWrite(off, buf, len) = trans.BarWrite(off, buf, len)
    member _.CanReceive = true
    member _.Env = env
    member _.Radio = radio
    /// Ethernet frame from the QEMU netdev (the APs' wired side).
    member _.Receive(frame: byte[], len: int) : int =
        let f = if frame.Length = len then frame else frame.[0 .. len - 1]
        upTrace "in" f
        env.UplinkReceive f
        len
    member _.BackendLinkChanged(_up: bool) = ()
    member _.PowerOn() = trans.PowerOn()
    member _.DeviceReset() = trans.DeviceReset(); pci.Reset()
    member _.Errors = Seq.append trans.Errors fw.Errors |> List.ofSeq
    member this.Passed = List.isEmpty this.Errors
    member this.Summary() =
        let e = this.Errors
        let first = e |> List.truncate 10 |> String.concat " | "
        $"{trans.Summary()} cmds={fw.CmdCount} fw_errors={fw.Errors.Count} fw_warns={fw.Warns.Count} {first}"
    member _.Control(cmd: string) : int =
        let setFault (name: string) (setCount: int -> unit) (countStr: string) =
            match Int32.TryParse(countStr, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
            | true, 0 ->
                setCount 0
                log 0 ($"fault-inject: disarmed {name} failure")
                0
            | true, 1 ->
                setCount 1
                log 0 ($"fault-inject: armed one-shot {name} failure")
                0
            | true, n when n > 1 ->
                setCount n
                log 0 ($"fault-inject: armed {n} {name} failures")
                0
            | _ ->
                log 1 ("unknown control command: " + cmd)
                1
        match cmd.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) with
        | [| "rfkill"; "on" |] -> trans.SetRfkill true; 0
        | [| "rfkill"; "off" |] -> trans.SetRfkill false; 0
        | [| "fail-scd-remove" |] | [| "fail-scd-remove"; "on" |] ->
            fw.FailScdRemoveCount <- 1
            log 0 "fault-inject: armed one-shot SCD_QUEUE_CONFIG remove failure"
            0
        | [| "fail-scd-remove"; "off" |] ->
            fw.FailScdRemoveCount <- 0
            log 0 "fault-inject: disarmed SCD_QUEUE_CONFIG remove failure"
            0
        | [| arg |] when arg.StartsWith("fail-scd-remove:", StringComparison.Ordinal) ->
            setFault "SCD_QUEUE_CONFIG remove" (fun n -> fw.FailScdRemoveCount <- n) (arg.Substring("fail-scd-remove:".Length))
        | [| "fail-init-cmd" |] | [| "fail-init-cmd"; "on" |] ->
            fw.FailInitCmdCount <- 1
            log 0 "fault-inject: armed one-shot INIT_CMD failure"
            0
        | [| "fail-init-cmd"; "off" |] ->
            fw.FailInitCmdCount <- 0
            log 0 "fault-inject: disarmed INIT_CMD failure"
            0
        | [| arg |] when arg.StartsWith("fail-init-cmd:", StringComparison.Ordinal) ->
            setFault "INIT_CMD" (fun n -> fw.FailInitCmdCount <- n) (arg.Substring("fail-init-cmd:".Length))
        | [| "fail-key-cmd" |] | [| "fail-key-cmd"; "on" |] ->
            fw.FailKeyCmdCount <- 1
            log 0 "fault-inject: armed one-shot KEY_CMD failure"
            0
        | [| "fail-key-cmd"; "off" |] ->
            fw.FailKeyCmdCount <- 0
            log 0 "fault-inject: disarmed KEY_CMD failure"
            0
        | [| arg |] when arg.StartsWith("fail-key-cmd:", StringComparison.Ordinal) ->
            setFault "KEY_CMD" (fun n -> fw.FailKeyCmdCount <- n) (arg.Substring("fail-key-cmd:".Length))
        | [| "gtk-rekey" |] ->
            let r = env.Control "gtk-rekey"
            log 0 ($"env: gtk-rekey -> {r}")
            if r = "ok" then 0 else 1
        | [| "igtk-rekey" |] ->
            let r = env.Control "igtk-rekey"
            log 0 ($"env: igtk-rekey -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast" |] ->
            let r = env.Control "deauth-bcast"
            log 0 ($"env: deauth-bcast -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast"; reason |] ->
            let r = env.Control($"deauth-bcast {reason}")
            log 0 ($"env: deauth-bcast {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-bad-mmie" |] ->
            let r = env.Control "deauth-bcast-bad-mmie"
            log 0 ($"env: deauth-bcast-bad-mmie -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-bad-mmie"; reason |] ->
            let r = env.Control($"deauth-bcast-bad-mmie {reason}")
            log 0 ($"env: deauth-bcast-bad-mmie {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-stale-ipn" |] ->
            let r = env.Control "deauth-bcast-stale-ipn"
            log 0 ($"env: deauth-bcast-stale-ipn -> {r}")
            if r = "ok" then 0 else 1
        | [| "deauth-bcast-stale-ipn"; reason |] ->
            let r = env.Control($"deauth-bcast-stale-ipn {reason}")
            log 0 ($"env: deauth-bcast-stale-ipn {reason} -> {r}")
            if r = "ok" then 0 else 1
        | [| "status" |] -> log 0 (fw.Trans.Summary()); log 0 (env.Control "aps"); 0
        | a when a.Length >= 1 && (a.[0] = "ap" || a.[0] = "aps") -> log 0 (env.Control(cmd.Trim())); 0
        | _ -> log 1 ("unknown control command: " + cmd); 1
