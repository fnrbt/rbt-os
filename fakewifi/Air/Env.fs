/// The radio environment: one Medium plus the access points, built from a
/// spec string, bridged to a wired uplink (the device model's QEMU netdev).
///
/// Spec grammar (APs separated by ';', fields by ','):
///   ssid=NAME, ch=6 | ch=36 | ch=6g:37 | ch=2g:1 | ch=5g:149, sec=open | wpa2:PASS | wpa3:PASS | wpa23:PASS,
///   bssid=02:..., bi=100 (TU), dtim=2, hidden, power=20 (dBm), loss=60 (dB to every device radio),
///   pmf=0|1|2, pwe=0|1|2 (SAE: hunting-and-pecking / H2E / both), anticlog[=0|1] (SAE status 76 token challenge)
/// Empty spec = the default environment (see Environment.DefaultSpec).
namespace FakeWifi.Air

open System
open System.Collections.Generic

module EnvSpec =
    let parseChannel (s: string) =
        let band, num =
            match s.Split(':') with
            | [| b; n |] ->
                (match b.ToLowerInvariant() with
                 | "2g" | "2.4g" -> Band.B2G4
                 | "5g" -> Band.B5G
                 | "6g" -> Band.B6G
                 | _ -> failwith ($"bad band '{b}'")), int n
            | _ -> let n = int s in (if n <= 14 then Band.B2G4 else Band.B5G), n
        Channel.make band num
    let parseSec (s: string) =
        match s.Split(':', 2) with
        | [| "open" |] -> Open
        | [| "wpa2"; p |] -> Wpa2 p
        | [| "wpa3"; p |] -> Wpa3 p
        | [| "wpa23"; p |] -> Wpa23 p
        | _ -> failwith ($"bad security '{s}'")
    /// Parse one AP spec; returns the spec and an optional path loss.
    let parseAp (idx: int) (s: string) : ApSpec * int option =
        let mutable spec =
            { Ssid = $"fsc-ap{idx}"; Bssid = [| 0x02uy; 0xF5uy; 0xC0uy; 0x00uy; 0x00uy; byte (idx + 1) |]
              Channel = Channel.make Band.B2G4 6; Security = Open; BeaconTu = 100; DtimPeriod = 2
              Hidden = false; TxPowerDbm = 20; Pmf = 0; SaePwe = 2; SaeAntiClog = false }
        let mutable loss = None
        for kv in s.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) do
            match kv.Split('=', 2) with
            | [| "ssid"; v |] -> spec <- { spec with Ssid = v }
            | [| "ch"; v |] -> spec <- { spec with Channel = parseChannel v }
            | [| "sec"; v |] -> spec <- { spec with Security = parseSec v }
            | [| "bssid"; v |] -> spec <- { spec with Bssid = Mac.parse v }
            | [| "bi"; v |] -> spec <- { spec with BeaconTu = int v }
            | [| "dtim"; v |] -> spec <- { spec with DtimPeriod = int v }
            | [| "hidden" |] -> spec <- { spec with Hidden = true }
            | [| "power"; v |] -> spec <- { spec with TxPowerDbm = int v }
            | [| "loss"; v |] -> loss <- Some (int v)
            | [| "pmf"; v |] -> spec <- { spec with Pmf = int v }
            | [| "pwe"; v |] -> spec <- { spec with SaePwe = int v }
            | [| "anticlog" |] -> spec <- { spec with SaeAntiClog = true }
            | [| "anticlog"; v |] ->
                spec <- { spec with SaeAntiClog = (v = "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) }
            | _ -> failwith ($"bad AP field '{kv}'")
        spec, loss

type Environment(clock: IDeviceClock, log: IMediumLog, uplink: IUplink, specText: string) =
    let medium = Medium(clock, log)
    let aps = List<AccessPoint>()
    let losses = Dictionary<AccessPoint, int>()
    let mutable deviceMacs : byte[] list = []
    let learned = Dictionary<uint64, int>()
    let macKey (eth: byte[]) off =
        let mutable key = 0UL
        for i in off .. off + 5 do key <- (key <<< 8) ||| uint64 eth.[i]
        key
    /// The wired distribution system learns the last AP that forwarded a
    /// source, rather than choosing the first BSS retaining its association.
    let apUplink idx =
        { new IUplink with
            member _.Send(eth) =
                if eth.Length >= 14 && eth.[6] &&& 1uy = 0uy then learned.[macKey eth 6] <- idx
                uplink.Send eth }
    static member DefaultSpec =
        "ssid=fsc-open,ch=6,sec=open,bssid=02:f5:c0:00:00:01;" +
        "ssid=fsc-wpa2,ch=36,sec=wpa2:fsc-passphrase,bssid=02:f5:c0:00:00:02;" +
        "ssid=fsc-wpa3,ch=149,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:03;" +
        "ssid=fsc-6g,ch=6g:37,sec=wpa3:fsc-sae-password,bssid=02:f5:c0:00:00:04,pwe=1"
    member this.Build() =
        let text = if String.IsNullOrWhiteSpace specText then Environment.DefaultSpec else specText
        text.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Array.iteri (fun i s ->
            let spec, loss = EnvSpec.parseAp i s
            let ap = AccessPoint(medium, apUplink i, spec)
            SaeAp.attach ap
            aps.Add ap
            match loss with Some l -> losses.[ap] <- l | None -> ()
            log.Log(0, $"env: AP '{spec.Ssid}' {Mac.str spec.Bssid} {spec.Channel} {spec.Security}"))
    member _.Medium = medium
    member _.Aps = aps :> IReadOnlyList<AccessPoint>
    member _.Find(key: string) =
        aps |> Seq.tryFind (fun a -> a.Ssid = key || Mac.str a.Bssid = key.ToLowerInvariant())
    /// Attach a device radio; per-AP path losses from the spec apply to it.
    member _.AttachDevice(r: IRadio, mac: byte[]) =
        let p = medium.Attach r
        deviceMacs <- mac :: deviceMacs
        for KeyValue(ap, l) in losses do medium.SetLoss(p, ap.Port, l)
        p
    /// Forward a known destination to its learned BSS. Group and unknown
    /// destinations are flooded; only an enabled AP can consume a frame.
    member _.UplinkReceive(eth: byte[]) =
        if eth.Length >= 14 then
            let forwarded =
                if eth.[0] &&& 1uy <> 0uy then false
                else
                    match learned.TryGetValue(macKey eth 0) with
                    | true, idx -> aps.[idx].FromUplink eth
                    | _ -> false
            if not forwarded then
                for ap in aps do ap.FromUplink eth |> ignore
    /// Runtime control: "gtk-rekey", "igtk-rekey", "deauth-bcast [reason]",
    /// "deauth-bcast-bad-mmie [reason]", "deauth-bcast-stale-ipn [reason]",
    /// "disassoc-bcast [reason]", "disassoc-bcast-bad-mmie [reason]",
    /// "disassoc-bcast-stale-ipn [reason]", "deauth-unprot [reason]",
    /// "disassoc-unprot [reason]", or
    /// "ap <ssid|bssid> off|on|loss N|power N|chan C|deauth [reason]|disassoc [reason]|
    /// deauth-unprot [reason]|disassoc-unprot [reason]|gtk-rekey|igtk-rekey|deauth-bcast [reason]|
    /// deauth-bcast-bad-mmie [reason]|deauth-bcast-stale-ipn [reason]|
    /// disassoc-bcast [reason]|disassoc-bcast-bad-mmie [reason]|disassoc-bcast-stale-ipn [reason]".
    member this.Control(cmd: string) : string =
        let parseReason (s: string) =
            match Int32.TryParse(s, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture) with
            | true, v when v >= 0 && v <= 65535 -> Some v
            | _ -> None
        let runAll (fn: AccessPoint -> int) (emptyMsg: string) =
            let mutable total = 0
            for ap in aps do
                if ap.Enabled then total <- total + fn ap
            if total > 0 then "ok" else emptyMsg
        let runAllWithReason (r: string) (fn: AccessPoint -> int -> int) (emptyMsg: string) =
            match parseReason r with
            | Some reason -> runAll (fun ap -> fn ap reason) emptyMsg
            | None -> "bad reason"
        let runApWithReason (r: string) (fn: int -> int) (emptyMsg: string) =
            match parseReason r with
            | Some reason -> if fn reason > 0 then "ok" else emptyMsg
            | None -> "bad reason"
        match cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | [ "gtk-rekey" ] ->
            runAll (fun ap -> ap.RekeyGtk()) "no associated STA"
        | [ "igtk-rekey" ] ->
            runAll (fun ap -> ap.RekeyIgtk()) "no associated PMF STA"
        | [ "deauth-bcast" ] ->
            runAll (fun ap -> ap.DeauthBcast 7) "no associated PMF STA"
        | [ "deauth-bcast"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DeauthBcast reason) "no associated PMF STA"
        | [ "deauth-bcast-bad-mmie" ] ->
            runAll (fun ap -> ap.DeauthBcastBadMmie 7) "no associated PMF STA"
        | [ "deauth-bcast-bad-mmie"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DeauthBcastBadMmie reason) "no associated PMF STA"
        | [ "deauth-bcast-stale-ipn" ] ->
            runAll (fun ap -> ap.DeauthBcastStaleIpn 7) "no associated PMF STA"
        | [ "deauth-bcast-stale-ipn"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DeauthBcastStaleIpn reason) "no associated PMF STA"
        | [ "disassoc-bcast" ] ->
            runAll (fun ap -> ap.DisassocBcast 8) "no associated PMF STA"
        | [ "disassoc-bcast"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DisassocBcast reason) "no associated PMF STA"
        | [ "disassoc-bcast-bad-mmie" ] ->
            runAll (fun ap -> ap.DisassocBcastBadMmie 8) "no associated PMF STA"
        | [ "disassoc-bcast-bad-mmie"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DisassocBcastBadMmie reason) "no associated PMF STA"
        | [ "disassoc-bcast-stale-ipn" ] ->
            runAll (fun ap -> ap.DisassocBcastStaleIpn 8) "no associated PMF STA"
        | [ "disassoc-bcast-stale-ipn"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DisassocBcastStaleIpn reason) "no associated PMF STA"
        | [ "deauth-unprot" ] ->
            runAll (fun ap -> ap.DeauthUnprotected 7) "no associated STA"
        | [ "deauth-unprot"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DeauthUnprotected reason) "no associated STA"
        | [ "disassoc-unprot" ] ->
            runAll (fun ap -> ap.DisassocUnprotected 8) "no associated STA"
        | [ "disassoc-unprot"; r ] ->
            runAllWithReason r (fun ap reason -> ap.DisassocUnprotected reason) "no associated STA"
        | "ap" :: key :: rest ->
            match this.Find key with
            | None -> $"no AP '{key}'"
            | Some ap ->
                match rest with
                | [ "off" ] -> ap.Enabled <- false; "ok"
                | [ "on" ] -> ap.Enabled <- true; "ok"
                | [ "loss"; n ] ->
                    for p in medium.Ports do
                        if not (obj.ReferenceEquals(p, ap.Port)) then medium.SetLoss(p, ap.Port, int n)
                    "ok"
                | [ "power"; n ] -> ap.TxPowerDbm <- int n; "ok"
                | [ "chan"; c ] -> ap.Channel <- EnvSpec.parseChannel c; "ok"
                | [ "deauth" ] -> ap.DeauthAll 3; "ok"
                | [ "deauth"; r ] -> ap.DeauthAll(int r); "ok"
                | [ "disassoc" ] -> ap.DisassocAll 8; "ok"
                | [ "disassoc"; r ] -> ap.DisassocAll(int r); "ok"
                | [ "deauth-unprot" ] -> if ap.DeauthUnprotected 7 > 0 then "ok" else "no associated STA"
                | [ "deauth-unprot"; r ] -> runApWithReason r ap.DeauthUnprotected "no associated STA"
                | [ "disassoc-unprot" ] -> if ap.DisassocUnprotected 8 > 0 then "ok" else "no associated STA"
                | [ "disassoc-unprot"; r ] -> runApWithReason r ap.DisassocUnprotected "no associated STA"
                | [ "gtk-rekey" ] -> if ap.RekeyGtk() > 0 then "ok" else "no associated STA"
                | [ "igtk-rekey" ] -> if ap.RekeyIgtk() > 0 then "ok" else "no associated PMF STA"
                | [ "deauth-bcast" ] -> if ap.DeauthBcast 7 > 0 then "ok" else "no associated PMF STA"
                | [ "deauth-bcast"; r ] -> runApWithReason r ap.DeauthBcast "no associated PMF STA"
                | [ "deauth-bcast-bad-mmie" ] -> if ap.DeauthBcastBadMmie 7 > 0 then "ok" else "no associated PMF STA"
                | [ "deauth-bcast-bad-mmie"; r ] -> runApWithReason r ap.DeauthBcastBadMmie "no associated PMF STA"
                | [ "deauth-bcast-stale-ipn" ] -> if ap.DeauthBcastStaleIpn 7 > 0 then "ok" else "no associated PMF STA"
                | [ "deauth-bcast-stale-ipn"; r ] -> runApWithReason r ap.DeauthBcastStaleIpn "no associated PMF STA"
                | [ "disassoc-bcast" ] -> if ap.DisassocBcast 8 > 0 then "ok" else "no associated PMF STA"
                | [ "disassoc-bcast"; r ] -> runApWithReason r ap.DisassocBcast "no associated PMF STA"
                | [ "disassoc-bcast-bad-mmie" ] -> if ap.DisassocBcastBadMmie 8 > 0 then "ok" else "no associated PMF STA"
                | [ "disassoc-bcast-bad-mmie"; r ] -> runApWithReason r ap.DisassocBcastBadMmie "no associated PMF STA"
                | [ "disassoc-bcast-stale-ipn" ] -> if ap.DisassocBcastStaleIpn 8 > 0 then "ok" else "no associated PMF STA"
                | [ "disassoc-bcast-stale-ipn"; r ] -> runApWithReason r ap.DisassocBcastStaleIpn "no associated PMF STA"
                | _ -> "bad ap command"
        | [ "aps" ] ->
            String.Join("; ", aps |> Seq.map (fun a -> $"{a.Ssid} {Mac.str a.Bssid} {a.Channel} on={a.Enabled} stas={a.Stations.Length} beacons={a.Beacons}"))
        | _ -> "unknown env command"
