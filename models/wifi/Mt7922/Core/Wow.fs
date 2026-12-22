namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

/// WoWLAN in the WM firmware (UNI SUSPEND / HIF_CTRL), as mt76_connac drives it:
///
///   mac80211 suspend (wowlan set, no drv_stop):
///     OFFLOAD ND/ARP mode 1, GTK_REKEY rekey_mode 0, SUSPEND MODE_SETTING {enable 1, mdtim 1,
///     wow_suspend 1}, WOW_PATTERN per pattern, SUSPEND WOW_CTRL {cmd 1, trigger, wakeup_hif 2}
///     + WOW_GPIO_PARAM {pin 0xff}
///   PCI suspend: RADIO_ON_OFF_CTRL radio-off LED, HIF_CTRL {hif_type 2, suspend 1},
///     CHIP_CONFIG "KeepFullPwr 0", WFDMA off, firmware own, D3hot (PME_En set by the PCI core)
///   PCI resume: driver own, HIF_CTRL suspend 0, radio-on LED; mac80211 resume: the same
///     commands with suspend = 0 (WOW_CTRL cmd 2).
///
/// While the host interface is suspended the firmware keeps the link (power save with the
/// AP, ARP offload, beacon tracking), DMAs nothing to the host, and checks every received
/// frame against the armed triggers; a match asserts PME# (PMCSR.PME_Status when PME_En).
type WowCtl(opts: MtOptions, fw: Firmware, data: DataPath, pm: StaPm, mac: byte[],
            assertPme: string -> bool, log: int -> string -> unit, lint: string -> unit) =
    // UNI_WOW_DETECT_TYPE_*
    static let MAGIC = 0x01
    static let ANY = 0x02
    static let DISCONNECT = 0x04
    static let GTK_FAIL = 0x08
    static let BCN_LOST = 0x10
    static let SCHED_SCAN = 0x20
    static let BITMAP = 0x40

    let mutable suspendMode = false
    let mutable mdtim = 0
    let mutable active = false
    let mutable triggers = 0
    let mutable wakeupHif = -1
    let patterns = Dictionary<int, byte[] * byte[] * int>()      // index -> (mask, pattern, length)
    let mutable woke = false
    let mutable starts = 0
    let mutable stops = 0
    let mutable hifSuspends = 0
    let mutable hifResumes = 0
    let mutable wakes = 0
    let mutable pmeAsserted = 0
    let mutable lastWake = "none"
    let mutable dropped = 0
    let mutable onHifSuspend : unit -> unit = ignore

    let trigStr (t: int) =
        let names =
            [ MAGIC, "magic"; ANY, "any"; DISCONNECT, "disconnect"; GTK_FAIL, "gtk-rekey-fail"
              BCN_LOST, "beacon-lost"; SCHED_SCAN, "net-detect"; BITMAP, "pattern" ]
        let set = names |> List.filter (fun (b, _) -> t &&& b <> 0) |> List.map snd
        if set.IsEmpty then "none" else String.Join(",", set)

    let wake (reason: string) =
        if not woke then
            woke <- true
            wakes <- wakes + 1
            lastWake <- reason.Replace(' ', '-')
            let asserted = assertPme reason
            if asserted then pmeAsserted <- pmeAsserted + 1
            let pmeText = if asserted then "PME# asserted" else "PME_En clear: the host did not allow a wake"
            log 0 ($"WoW wake: {reason}; {pmeText}")

    let hostAsleep () = active && fw.HifSuspended

    /// cfg80211 packet patterns match the 802.3 frame (DA SA type payload); mask bit i covers byte i.
    let patternHit (eth: byte[]) =
        patterns |> Seq.tryPick (fun kv ->
            let (mask, pat, len) = kv.Value
            let mutable ok = len > 0 && eth.Length >= len
            let mutable i = 0
            while ok && i < len do
                if (int mask.[i / 8] >>> (i % 8)) &&& 1 = 1 && eth.[i] <> pat.[i] then ok <- false
                i <- i + 1
            if ok then Some kv.Key else None)

    let isMagic (payload: byte[]) =
        // 6 x 0xFF followed by 16 repetitions of the station address, anywhere in the payload
        let need = 6 + 16 * 6
        let mutable hit = false
        let mutable o = 0
        while not hit && o + need <= payload.Length do
            let mutable ok = true
            for i in 0 .. 5 do if payload.[o + i] <> 0xFFuy then ok <- false
            if ok then
                for r in 0 .. 15 do
                    for i in 0 .. 5 do
                        if payload.[o + 6 + r * 6 + i] <> mac.[i] then ok <- false
            if ok then hit <- true
            o <- o + 1
        hit

    let onSuspendCmd (c: McuCmd) =
        let p = c.Payload
        if p.Length < 8 then fw.ProtoErr "UNI SUSPEND too short"
        else
            for (tag, o, len) in Mcu.tlvs p 4 do
                match tag with
                | 0 when len >= 8 ->                       // MODE_SETTING {enable, mdtim, wow_suspend}
                    suspendMode <- p.[o + 4] <> 0uy
                    mdtim <- int p.[o + 5]
                    let ws = int p.[o + 6]
                    log 0 ($"SUSPEND mode {(if suspendMode then 1 else 0)} mdtim {mdtim} wow_suspend {ws}")
                | 1 when len >= 8 ->                       // WOW_CTRL {cmd, trigger, wakeup_hif}
                    let cmd = int p.[o + 4]
                    match cmd with
                    | 1 ->
                        active <- true
                        triggers <- int p.[o + 5]
                        wakeupHif <- int p.[o + 6]
                        starts <- starts + 1
                        woke <- false
                        if wakeupHif <> 2 then lint ($"WOW_CTRL wakeup_hif {wakeupHif} on a PCIe device (expected 2)")
                        if triggers &&& (GTK_FAIL ||| SCHED_SCAN) <> 0 then
                            log 1 ($"WOW_CTRL: triggers 0x{triggers:x} include ones this firmware model does not raise (gtk-rekey-fail / net-detect)")
                        let ts = trigStr triggers
                        log 0 ($"WoW start: triggers 0x{triggers:x} ({ts}), wakeup via HIF {wakeupHif}, {patterns.Count} pattern(s)")
                    | 2 ->
                        if active then stops <- stops + 1
                        active <- false
                        log 0 "WoW stop"
                    | 3 ->
                        patterns.Clear(); triggers <- 0
                        log 0 "WoW parameters cleared"
                    | n -> fw.ProtoErr ($"WOW_CTRL: unknown cmd {n}")
                | 2 when len >= 8 ->                       // WOW_GPIO_PARAM {gpio_pin, trigger_lvl}
                    if p.[o + 4] <> 0xFFuy then log 0 ($"WoW GPIO pin {p.[o + 4]} (PCIe wakes by PME#)")
                | 4 when len >= 8 + 16 ->                  // WOW_PATTERN {index, enable, data_len, pad, mask[16], pattern[128]}
                    let idx = int p.[o + 4]
                    let en = p.[o + 5] <> 0uy
                    let dl = int p.[o + 6]
                    if dl > 128 || o + 24 + dl > p.Length then fw.ProtoErr ($"WOW_PATTERN {idx}: length {dl}")
                    elif en then
                        patterns.[idx] <- (p.[o + 8 .. o + 23], p.[o + 24 .. o + 24 + dl - 1], dl)
                        log 0 ($"WoW pattern {idx}: {dl} bytes")
                    else patterns.Remove idx |> ignore
                | t -> log 1 ($"UNI SUSPEND: unknown tag {t} (len {len})")
        fw.Reply(c, [||])

    let onHifCtrl (c: McuCmd) =
        let p = c.Payload
        if p.Length < 4 + 5 then
            fw.ProtoErr "UNI HIF_CTRL too short"
            fw.Reply(c, [||])
        else
            let hifType = int p.[0]
            if hifType <> 2 then lint ($"HIF_CTRL hif_type {hifType} on PCIe (expected 2)")
            let tag = int (Le.u16 p 4)
            if tag <> 0 then
                log 1 ($"HIF_CTRL: unknown tag {tag}")
                fw.Reply(c, [||])
            else
                let suspend = p.[8] <> 0uy
                // the result goes out before the host interface sleeps
                fw.Reply(c, [||])
                fw.SetHifSuspended suspend
                if suspend then
                    hifSuspends <- hifSuspends + 1
                    woke <- false
                    pm.HostAsleep <- active
                    let what = if active then $"WoW armed ({trigStr triggers})" else "no WoW (host stops the MAC)"
                    log 0 ($"HIF suspended: {what}")
                    onHifSuspend ()
                else
                    hifResumes <- hifResumes + 1
                    pm.HostAsleep <- false
                    log 0 ($"HIF resumed (WoW wake this suspend: {lastWake}, frames held back: {dropped})")

    member _.OnUni(c: McuCmd) : bool =
        match c.Cid with
        | 0x05 -> onSuspendCmd c; true
        | 0x07 -> onHifCtrl c; true
        | _ -> false

    /// A frame received while the host interface is suspended.
    member _.OnRx (frame: byte[]) (wcid: uint32) (addrType: uint32) =
        dropped <- dropped + 1
        if opts.Verbose && frame.Length >= 24 then
            let plain = data.Plain(frame, wcid, addrType)
            let pl = match plain with Some f -> $"plain {f.Length}B" | None -> "undecryptable"
            log 0 ($"wow: held fc 0x{int frame.[0]:x2}{int frame.[1]:x2} a1 {Mac.str frame.[4..9]} a3 {Mac.str frame.[16..21]} wcid {wcid} at {addrType} {frame.Length}B {pl}")
        if hostAsleep () && not woke && frame.Length >= 24 then
            let fc0 = int frame.[0]
            let ftype = (fc0 >>> 2) &&& 3
            let toUs = Mac.eq frame.[4..9] mac || Mac.isGroup frame.[4..9]
            if triggers &&& ANY <> 0 && toUs then wake "any frame"
            elif ftype = 0 && (fc0 = 0xC0 || fc0 = 0xA0) && Mac.eq frame.[4..9] mac then
                match data.Plain(frame, wcid, addrType) with
                | Some f when triggers &&& DISCONNECT <> 0 ->
                    let reason = if f.Length >= 26 then int (Le.u16 f 24) else -1
                    let kind = if fc0 = 0xC0 then "deauthentication" else "disassociation"
                    wake ($"disconnect ({kind}, reason {reason})")
                | Some _ -> ()
                | None -> log 0 "WoW: undecryptable deauth/disassoc ignored"
            elif ftype = 2 && (fc0 &&& 0x40) = 0 && toUs then
                match data.Plain(frame, wcid, addrType) with
                | None -> ()
                | Some f ->
                    let hl = Rxd.hdrLenOf f
                    let body = if f.Length > hl then f.[hl ..] else [||]
                    if triggers &&& MAGIC <> 0 && isMagic body then wake "magic packet"
                    elif triggers &&& BITMAP <> 0 && body.Length >= 8 then
                        // 802.3 view: DA/SA from the addresses (FromDS: a1 = DA, a3 = SA), type from LLC/SNAP
                        let fromDs = (int f.[1] &&& 3) = 2
                        let da = f.[4..9]
                        let sa = if fromDs then f.[16..21] else f.[10..15]
                        let eth = Array.concat [ da; sa; body.[6..7]; body.[8..] ]
                        match patternHit eth with
                        | Some i -> wake ($"pattern {i}")
                        | None -> ()

    /// Firmware beacon loss on a BSS.
    member _.OnBeaconLoss(_idx: int) =
        if hostAsleep () && triggers &&& BCN_LOST <> 0 then wake "beacon lost"

    member _.OnHifSuspend with get () = onHifSuspend and set v = onHifSuspend <- v
    member _.Active = active

    member _.Reset() =
        suspendMode <- false; active <- false; triggers <- 0; patterns.Clear(); woke <- false
        pm.HostAsleep <- false

    member _.Summary() =
        $"wow starts={starts} stops={stops} hif_suspends={hifSuspends} hif_resumes={hifResumes} triggers=0x{triggers:x} patterns={patterns.Count} wakes={wakes} pme={pmeAsserted} last_wake={lastWake} rx_held={dropped}"
