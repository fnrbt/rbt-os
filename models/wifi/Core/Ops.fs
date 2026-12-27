/// Operational commands: MAC/link contexts, scan.
namespace FakeWifi

open System
open FakeWifi.Air

module Ops =
    let ok = Mvm.ok

    let register (fw: Firmware) (radio: Radio) =
        let expect (c: HostCmd) (n: int) =
            if c.Data.Length <> n then fw.Error($"{c.Name}: payload {c.Data.Length} bytes, firmware expects {n}")
        radio.SetRegulatory(fun ch ->
            let prof = Regd.forMcc fw.Mcc
            match Array.tryFindIndex (fun (b, n) -> b = int ch.Band && n = ch.Number) Regd.channels with
            | Some i -> prof.[i] &&& Regd.ACTIVE <> 0u
            | None -> false)

        // MAC_CONFIG_CMD v2 (MAC_CONF_GROUP 0x08): id_and_color, action, mac_type, local_mld_addr,
        // filter_flags, wifi_gen, nic_not_ack_enabled, client{is_assoc, ..., assoc_id, ...}
        let fh = fw.Trans.Opts.FhBoot
        fw.On((if fh then Grp.LONG else Grp.MAC_CONF), (if fh then 0x28 else 0x08), fun c ->
            expect c (if fh then 148 else 52)
            let id = int (Le.u32 c.Data 0 &&& 0xFFu)
            let action = Le.u32 c.Data 4
            match action with
            | 1u | 2u ->
                let v =
                    match radio.Vifs.TryGetValue id with
                    | true, v -> v
                    | _ -> let v = { Id = id; Type = 0; Addr = null; FilterFlags = 0u; Assoc = false; Aid = 0; Bssid = null } in radio.Vifs.[id] <- v; v
                if action = 1u && radio.Vifs.ContainsKey id && not (isNull v.Addr) then fw.Error($"MAC_CONFIG: ADD of existing MAC {id}")
                v.Type <- int (Le.u32 c.Data 8)
                if fh then v.Bssid <- c.Data.[24..29]
                v.Addr <- if fh then c.Data.[16..21] else c.Data.[12..17]
                v.FilterFlags <- Le.u32 c.Data (if fh then 52 else 20)
                v.Assoc <- c.Data.[if fh then 100 else 36] <> 0uy
                v.Aid <- int (Le.u16 c.Data (if fh then 136 else 40))
                if not v.Assoc then radio.DropPower id
            | 3u ->
                radio.DropPower id
                if not (radio.Vifs.Remove id) then fw.Error($"MAC_CONFIG: REMOVE of unknown MAC {id}")
            | a -> fw.Error($"MAC_CONFIG: action {a}")
            ok)

        // fw/api/power.h: iwl_device_power_cmd v7 and iwl_mac_power_cmd v1/2.
        fw.On(Grp.LONG, 0x77, fun c ->
            expect c 4
            radio.DevicePower(Le.u16 c.Data 0 &&& 1 <> 0)
            ok)
        fw.On(Grp.LONG, 0xa9, fun c ->
            expect c 40
            let d = c.Data
            radio.MacPower(Le.u8 d 0, Le.u16 d 4, Le.u16 d 6, Le.u32 d 8, Le.u32 d 12)
            ok)

        // LINK_CONFIG_CMD v2: link context (phy context, bssid, rates, HT/HE params ...)
        fw.On(Grp.MAC_CONF, 0x09, fun c -> expect c 208; ok)

        // v7: 48-byte prefix, channel capacity from TLV 31, 12-byte
        // schedule and v1 probe template. v15/v17 share a fixed layout.
        fw.On(Grp.LONG, 0x0d, fun c ->
            let v = fw.Ucode.CmdVer((if fh then Grp.LEGACY else Grp.LONG), 0x0d, 0)
            if v <> (if fh then 7 elif fw.Trans.Opts.Cc then 15 else 17) then fw.Error($"SCAN_REQ_UMAC v{v} not modelled")
            let capacity = if fh then fw.Ucode.NumScanChannels else 67
            let pp = if fh then 48 + 8 * capacity + 12 else 596
            let size = if fh then pp + 528 + 680 else 1940
            expect c size
            if c.Data.Length < size then ok
            else
            let d = c.Data
            let uid = Le.u32 d (if fh then 4 else 0)
            let gflags = int (Le.u16 d (if fh then 12 else 8))
            let macId = int d.[if fh then 15 else 11]
            let activeDwell = int d.[if fh then 16 else 12]
            let passiveDwell = int d.[if fh then 17 else 40]
            let count = int d.[45]
            if count > capacity then fw.Error $"scan channel count {count} exceeds {capacity}"
            let chans =
                [ for i in 0 .. count - 1 do
                    let o = 48 + 8 * i
                    let flags = Le.u32 d o
                    let num = int d.[o + 4]
                    let code = if fh then (if num <= 14 then 1 else 0) elif v < 17 then int d.[o + 5] else int (flags >>> 30)
                    let band = match code with 1 -> Band.B2G4 | 0 -> Band.B5G | _ -> Band.B6G
                    if fw.Trans.Opts.Cc && code > 1 then fw.Error "AX200 cannot scan 6 GHz"
                    yield Channel.make band num, flags ]
            let seg o = int (Le.u16 d o), int (Le.u16 d (o + 2))
            let hdr = seg pp
            let bands = [| seg (pp + 4); seg (pp + 8); (if fh then (0, 0) else seg (pp + 12)) |]
            let start = pp + (if fh then 16 else 20)
            let common = seg (start - 4)
            let buf = d.[start .. start + 511]
            let ssidBase = start + (if fh then 512 else 516)
            let ssids =
                [ for i in 0 .. 19 do
                    let o = ssidBase + 34 * i
                    if d.[o] = 0uy && d.[o + 1] > 0uy then yield d.[o + 2 .. o + 1 + int d.[o + 1]] ]
            let job =
                { Uid = uid; Channels = chans; Ssids = ssids; Template = (buf, hdr, bands, common)
                  ActiveDwellMs = (if activeDwell = 0 then 20 else activeDwell)
                  PassiveDwellMs = (if passiveDwell = 0 then 110 else passiveDwell)
                  ForcePassive = gflags &&& (if fh then 8 else 1 <<< 11) <> 0
                  MacId = macId }
            if fw.Trans.Opts.Verbose then
                fw.Log 0 ($"scan uid {uid} {count} channels, {ssids.Length} SSIDs, dwell {job.ActiveDwellMs}/{job.PassiveDwellMs} ms, gflags 0x{gflags:x}")
            fw.Trans.Clock.Schedule(fw.Trans.Clock.NowNs() + 200_000L, fun () -> radio.StartScan job) |> ignore
            ok)

        // SCAN_ABORT_UMAC: iwl_umac_scan_abort { uid, flags } -> status response + complete(aborted)
        fw.On(Grp.LONG, 0x0e, fun c ->
            expect c 8
            if radio.AbortScan() then Mvm.status 0u else Mvm.status 2u)

        // LMAC scan offload (7265D-29): SCAN_OFFLOAD_REQUEST_CMD (0x51) / ABORT (0x52)
        // Layout verified against Linux 7.0: header(56) + direct_scan[20](680) +
        // prio/iter/delay/chan_opt(28) + channels[40]*12(480) + probe_req_v1(528) = 1772.
        if fw.Trans.Opts.Iwl7000 then
            fw.On(Grp.LONG, 0x51, fun c ->
                let capacity = fw.Ucode.NumScanChannels
                let chBase = 764
                let pp = chBase + 12 * capacity
                let size = pp + 528
                expect c size
                if c.Data.Length < size then ok
                else
                let d = c.Data
                let count = int d.[4]
                let activeDwell = int d.[5]
                let passiveDwell = int d.[6]
                let prio = Le.u32 d 736
                if count > capacity then fw.Error $"LMAC scan channel count {count} exceeds {capacity}"
                let chans =
                    [ for i in 0 .. count - 1 do
                        let o = chBase + 12 * i
                        let flags = Le.u32 d o
                        let num = int (Le.u16 d (o + 4))
                        let band = if num <= 14 then Band.B2G4 else Band.B5G
                        yield Channel.make band num, flags ]
                let seg o = int (Le.u16 d o), int (Le.u16 d (o + 2))
                let hdr = seg pp
                let bands = [| seg (pp + 4); seg (pp + 8); (0, 0) |]
                let common = seg (pp + 12)
                let buf = d.[pp + 16 .. pp + 527]
                let ssids =
                    [ for i in 0 .. 19 do
                        let o = 56 + 34 * i
                        if d.[o] = 0uy && d.[o + 1] > 0uy then yield d.[o + 2 .. o + 1 + int d.[o + 1]] ]
                let job =
                    { Uid = prio; Channels = chans; Ssids = ssids; Template = (buf, hdr, bands, common)
                      ActiveDwellMs = (if activeDwell = 0 then 20 else activeDwell)
                      PassiveDwellMs = (if passiveDwell = 0 then 110 else passiveDwell)
                      ForcePassive = false
                      MacId = 0 }
                if fw.Trans.Opts.Verbose then
                    fw.Log 0 ($"LMAC scan {count} channels, {ssids.Length} SSIDs, dwell {job.ActiveDwellMs}/{job.PassiveDwellMs} ms")
                fw.Trans.Clock.Schedule(fw.Trans.Clock.NowNs() + 200_000L, fun () -> radio.StartScan job) |> ignore
                ok)
            fw.On(Grp.LONG, 0x52, fun _ ->
                if radio.AbortScan() then Mvm.status 0u else Mvm.status 2u)
