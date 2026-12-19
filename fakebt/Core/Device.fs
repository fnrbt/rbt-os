/// One emulated Bluetooth dongle: options, the identity of the chip, the
/// controller, its vendor personality, the USB device, and the radio
/// environment (Air medium shared with the simulated remote devices).
namespace FakeBt

open System

type BtOptions =
    { /// ax211 | mt7922
      Profile: string
      /// public BD_ADDR (default: derived from the profile)
      Addr: byte[] option
      /// peers (see Env.fs); empty = default environment
      Env: string
      /// warm start: operational firmware already running (Intel), patch present (MTK)
      Warm: bool }

module BtOptions =
    let defaults = { Profile = "ax211"; Addr = None; Env = ""; Warm = false }
    let parse (argv: string[]) =
        let mutable o = defaults
        let mutable i = 0
        let next () = i <- i + 1; (if i < argv.Length then argv.[i] else failwith "missing option value")
        let all = argv |> Array.collect (fun a -> a.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        let argv = all
        while i < argv.Length do
            match argv.[i] with
            | "--profile" -> o <- { o with Profile = next () }
            | "--addr" -> o <- { o with Addr = Some (Addr.parse (next ())) }
            | "--env" -> o <- { o with Env = next () }
            | "--warm" -> o <- { o with Warm = true }
            | a -> failwith ($"unknown option '{a}'")
            i <- i + 1
        o

type IDeviceHost =
    abstract Usb : IUsbHost
    abstract Log : level: int * msg: string -> unit

type BtDongle(opts: BtOptions, clock: IDeviceClock, host: IDeviceHost) as this =
    let log (level: int) (msg: string) = host.Log(level, msg)
    let airLog = { new IAirLog with member _.Log(l, m) = host.Log(l, m) }
    let medium = AirMedium(clock, airLog)
    let ident, desc, defaultAddr =
        match opts.Profile with
        | "ax211" ->
            Chips.ax211Ident,
            { Device = Profiles.Ax211Bt.device; Config = Profiles.Ax211Bt.config; Bos = Profiles.Ax211Bt.bos
              Strings = []; Speedmask = 1 <<< 1 },
            [| 0x31uy; 0x2Buy; 0x7Auy; 0x3Fuy; 0x14uy; 0x00uy |]
        | "mt7922" ->
            Chips.mt7922Ident,
            { Device = Profiles.Mt7922Bt.device; Config = Profiles.Mt7922Bt.config; Bos = Profiles.Mt7922Bt.bos
              Strings = Profiles.Mt7922Bt.strings; Speedmask = 1 <<< 2 },
            [| 0x5Cuy; 0x7Auy; 0x3Fuy; 0x22uy; 0x0Cuy; 0x00uy |]
        | p -> failwith ($"unknown profile '{p}' (ax211 | mt7922)")
    let addr = defaultArg opts.Addr defaultAddr
    let ctl = Controller(opts.Profile, ident, addr, clock, medium, log)
    let usb = BtUsbDevice(desc, ctl, host.Usb, log)
    let mutable intel : IntelVendor option = None
    let mutable mtk : MtkVendor option = None
    do
        medium.Attach ctl
        match opts.Profile with
        | "ax211" ->
            let v = IntelVendor(IntelConfig.ax211, ctl, log, usb.BulkEvent,
                                (fun () ->
                                    host.Usb.SetAttached false
                                    ctl.After(50_000_000L, fun () -> host.Usb.SetAttached true)))
            ctl.SetVendor v
            usb.SetBulkCommands(fun () -> v.InBootloader)
            intel <- Some v
        | "mt7922" ->
            let v = MtkVendor(MtkConfig.mt7922, ctl, log)
            ctl.SetVendor v
            usb.SetVendor v
            mtk <- Some v
        | _ -> ()
        log 0 ($"fakebt {opts.Profile} BD_ADDR {Addr.str addr}")
    // the radio environment: "none" = empty air, default = one dual-mode peer
    let peers =
        if opts.Env = "none" then []
        else
            let hid = opts.Env = "hid" || opts.Env = "hid-hold"
            let p = Peer(PeerConfig.defaults, clock, medium, log, audioLoopback = (hid || opts.Env = "audio"))
            if hid then p.EnableKeyboard(opts.Env = "hid-hold")
            p.PowerOn()
            [ p ]

    member _.Usb = usb
    member _.Controller = ctl
    member _.Medium = medium
    member _.Peers = peers
    member _.Intel = intel
    member _.ProductName =
        match opts.Profile with "ax211" -> "Intel AX211 Bluetooth" | "mt7922" -> "MediaTek MT7922 Bluetooth" | p -> p
    member _.Lint =
        usb.Lint + (match intel with Some v -> v.Lint | None -> 0) + (match mtk with Some v -> v.Lint | None -> 0)
    member _.PowerOnReset() =
        ctl.PowerOff()
        usb.PortReset()
        usb.Detached()
        match intel with Some v -> v.PowerOn() | None -> ()
        match mtk with Some v -> v.PowerOn() | None -> ()
    member _.Summary() =
        let v =
            match intel, mtk with
            | Some v, _ -> " " + v.Summary()
            | _, Some m -> " " + m.Summary()
            | _ -> ""
        let ps = peers |> List.map (fun p -> $" peer[{p.Name} paired={p.Paired} reuse={p.Reused} echo={p.EchoCount} hid={p.HidReports} voice={p.VoiceFrames}]") |> String.concat ""
        $"{opts.Profile} {usb.Summary()}{v}{ps} lint={this.Lint}"
    member _.Command(cmd: string) : int =
        match cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | [ "unplug" ] -> host.Usb.SetAttached false; 0
        | [ "plug" ] -> host.Usb.SetAttached true; 0
        | [ "drop-peer" ] -> if List.exists (fun (p: Peer) -> p.DropBrEdr()) peers then 0 else -1
        | [ "status" ] -> log 0 (this.Summary()); 0
        | _ -> log 1 ($"unknown ctl command '{cmd}'"); -1
