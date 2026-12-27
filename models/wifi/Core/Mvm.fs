/// Host commands of the iwlmvm operational firmware (so-a0-gf-a0 89):
/// initialisation flow, NVM/regulatory, configuration.  Each handler states
/// the structure it expects (per the CMD_VERSIONS table of the image) and
/// what the real firmware answers.
namespace FakeWifi

open System
open FakeWifi.Air

module Mvm =
    let status (s: uint32) = Resp(LeWriter().U32(s).ToArray())
    let ok = status 0u

    /// Register the initialisation and configuration commands.
    let register (fw: Firmware) (opts: WifiOptions) (mac: byte[]) =
        let u = fw.Ucode
        let expectLen (c: HostCmd) (n: int) =
            if c.Data.Length <> n then fw.Error($"{c.Name}: payload {c.Data.Length} bytes, firmware expects {n}")
        let mutable mcc = "00"
        // Synthetic PHY DB records, as opaque to the host as real calibration
        // results. Require their exact replay (including both channel groups).
        let calibration =
            if opts.FhBoot then
                [| for typ in [1; 2; 4; 5] ->
                    LeWriter().U16(typ).U16(8).U16(0).U16(51).U32(uint32 (opts.DeviceId + typ)).ToArray() |]
            else Array.empty
        let mutable replay = 0
        let mutable paged = false
        let mutable calibrated = false
        fw.StopHooks.Add(fun () -> replay <- 0; paged <- false; calibrated <- false)

        // SYSTEM_GROUP INIT_EXTENDED_CFG_CMD: iwl_init_extended_cfg_cmd { init_flags }
        fw.On(Grp.SYSTEM, 0x03, fun c ->
            expectLen c 4
            if not opts.FhBoot && fw.TakeFailInitCmd() then
                fw.Log 0 ($"fault-inject: dropping INIT_EXTENDED_CFG_CMD response ({fw.FailInitCmdCount} remaining)")
                NoResp
            else ok)
        // Split INIT reads the extended NVM section cache in 2 KiB chunks.
        if opts.FhBoot then
            let hw =
                let b = Array.zeroCreate<byte> 512
                if opts.Iwl7000 then
                    // 7000-family HW_ADDR at word 0x15 (byte 0x2a), byte-swapped per 16-bit word
                    for i = 0 to 2 do
                        b.[0x2a + 2 * i] <- mac.[2 * i + 1]
                        b.[0x2a + 2 * i + 1] <- mac.[2 * i]
                b
            let sw =
                if opts.Iwl7000 then
                    // Regular 7000 NVM, not SDP or extended NVM. The 39 channel
                    // words start at word 0x20 of SW (iwl-nvm-parse.c).
                    let b = Array.zeroCreate<byte> 144
                    Le.put16 b 0 0x0c11         // NVM_VERSION (>= 0xc11 required by Linux)
                    Le.put16 b 2 0              // legacy RADIO_CFG has no antenna mask
                    Le.put16 b 4 0x000f         // SKU: 2.4 + 5.2 + 11n + 11ac
                    Le.put16 b 6 2              // N_HW_ADDRS
                    let profile = Regd.nvmDefault ()
                    let mutable offset = 0x40
                    for i = 0 to Regd.ch2g.Length + Regd.ch5g.Length - 1 do
                        let _, ch = Regd.channels.[i]
                        if ch <= 64 || (ch >= 100 && ch <= 165) then
                            Le.put16 b offset (int profile.[i])
                            offset <- offset + 2
                    b
                else LeWriter().U32(0xe39u).U16(0).U32(2u).ToArray()
            let regulatory = Array.zeroCreate<byte> (2 * 0x508)
            let profile = Regd.nvmDefault ()
            for i = 0 to Regd.ch2g.Length + Regd.ch5g.Length - 1 do
                Le.put16 regulatory (2 * i) (int profile.[i])
            let addr = LeWriter().U16(0).Bytes(mac).ToArray()
            let phy = LeWriter().U32(0x33000000u).U32(15u).ToArray()
            let calib = Array.zeroCreate<byte> 512
            fw.On(Grp.LEGACY, 0x88, fun c ->
                expectLen c 8
                if Le.u16 c.Data 0 <> 0 then fw.Error "only NVM cache reads are supported"
                let section = Le.u16 c.Data 2
                let offset = Le.u16 c.Data 4
                let length = Le.u16 c.Data 6
                if opts.Verbose then fw.Log 0 ($"NVM read sec={section} off=0x{offset:x} len={length}")
                let b =
                    match section with
                    | 0 when opts.Iwl7000 -> hw
                    | 1 -> sw
                    | 3 when not opts.Iwl7000 -> regulatory
                    | 4 when opts.Iwl7000 -> calib
                    | 11 -> addr
                    | 12 -> phy
                    | _ -> Array.empty
                let n = min length (max 0 (b.Length - offset))
                let w = LeWriter().U16(offset).U16(n).U16(section).U16(if n = 0 then 1 else 0)
                if n > 0 then w.Bytes(Le.sub b offset n) |> ignore
                Resp(w.ToArray()))
            fw.On(Grp.LONG, 0x4f, fun c ->
                expectLen c 144
                let _, _, pages = Ucode.dramLayout u
                let css, data = pages.[0].Data, pages.[1].Data
                let n = (data.Length + 32767) / 32768
                let flags = 0x300 ||| (data.Length / 4096 - 8 * (n - 1))
                let matches i (src: byte[]) off size =
                    let a = uint64 (Le.u32 c.Data (12 + i * 4)) <<< 12
                    a <> 0UL && fw.Trans.DmaRead(a, size).AsSpan().SequenceEqual(src.AsSpan(off, size))
                paged <- not fw.Trans.FhInit && Le.i32 c.Data 0 = flags && Le.i32 c.Data 4 = 15 &&
                         Le.i32 c.Data 8 = n && matches 0 css 0 css.Length
                for i = 0 to n - 1 do
                    let off = i * 32768
                    paged <- paged && matches (i + 1) data off (min 32768 (data.Length - off))
                if not paged then fw.Error "RT paging DMA mismatch"
                else fw.Log 0 $"RT paging verified: CSS + {n} blocks"
                ok)
            fw.On(Grp.LONG, 0x6c, fun c ->
                if (not opts.Iwl7000 && not paged) || replay >= calibration.Length || calibration.[replay] <> c.Data then
                    fw.Error "PHY_DB: unexpected calibration section"
                else replay <- replay + 1
                ok)
            fw.On(Grp.DATA_PATH, 0x00, fun c ->
                expectLen c 4
                if not calibrated || Le.u32 c.Data 0 <> 0u then fw.Error "DQA: runtime PHY or command queue not ready"
                ok)
        // INIT_COMPLETE follows NVM_ACCESS_COMPLETE on unified devices, but
        // PHY_CONFIGURATION_CMD on the older split INIT image.
        let initComplete () =
            fw.Trans.Clock.Schedule(fw.Trans.Clock.NowNs() + 2_000_000L, fun () ->
                if fw.Alive then fw.Notify(Grp.LEGACY, 0x04, Array.zeroCreate 4)) |> ignore
        fw.On(Grp.REG_NVM, 0x00, fun c ->
            expectLen c 4
            initComplete ()
            ok)
        // PHY_CONFIGURATION_CMD (v3: phy_cfg, calib_control{flow,event}, phy_specific_cfg{filter_cfg_chains[4]})
        fw.On(Grp.LEGACY, 0x6a, fun c ->
            let v = u.CmdVer((if opts.FhBoot then Grp.LEGACY else Grp.LONG), 0x6a, 1)
            expectLen c (if v >= 3 then 28 else 12)
            if opts.FhBoot && fw.TakeFailInitCmd() then
                fw.Log 0 ($"fault-inject: dropping PHY_CONFIGURATION_CMD response ({fw.FailInitCmdCount} remaining)")
                NoResp
            elif fw.Trans.FhInit then
                for section in calibration do fw.Notify(Grp.LEGACY, 0x6b, section)
                initComplete ()
                ok
            elif opts.FhBoot then
                if (not opts.Iwl7000 && not paged) || replay <> calibration.Length then fw.Error "RT missing paging or PHY DB"
                else
                    calibrated <- true
                    fw.Log 0 "RT PHY DB verified"
                ok
            else ok)
        // NVM_GET_INFO: iwl_nvm_get_info_rsp (v4 with API_REGULATORY_NVM_INFO)
        fw.On(Grp.REG_NVM, 0x02, fun c ->
            expectLen c 4
            if not (u.HasApi 48) then fw.Error("NVM_GET_INFO: only the v4 response (API_REGULATORY_NVM_INFO) is modelled")
            let w = LeWriter()
            w.U32(0u).U16(0x0a1d).U8(0).U8(2) |> ignore          // general: flags, nvm_version, board_type, n_hw_addrs
            // mac sku: 2.4 + 5.2 + 11n + 11ac + 11ax
            w.U32(0x1Fu) |> ignore
            w.U32(3u).U32(3u) |> ignore                           // phy sku: tx/rx chains A+B
            let n = if opts.Cc then Regd.ch2g.Length + Regd.ch5g.Length else Regd.count
            w.U32(1u).U32(uint32 n) |> ignore
            let profile = Regd.nvmDefault ()
            // The v4 ABI always carries 110 slots, including on dual-band CC.
            for i = 0 to profile.Length - 1 do w.U32(if i < n then profile.[i] else 0u) |> ignore
            Resp(w.ToArray()))
        // MCC_UPDATE_CMD (0xc8): iwl_mcc_update_cmd -> response per notif version
        fw.On(Grp.LEGACY, 0xc8, fun c ->
            expectLen c 28
            let req = Le.u16 c.Data 0
            let src = int c.Data.[2]
            let s = string (char (req >>> 8)) + string (char (req &&& 0xFF))
            let newMcc = if s = "ZZ" then "00" else s
            let same = newMcc = mcc
            mcc <- newMcc
            fw.Mcc <- newMcc
            let code = (int newMcc.[0] <<< 8) ||| int newMcc.[1]
            let prof = Regd.forMcc newMcc
            let rv = u.NotifVer(Grp.LONG, 0xc8, 0)
            // cap: the widths/MCS the regulatory domain allows, in the layout the
            // driver decodes for this response version (iwl_get_reg_capa): v8+ 80 (bit 4)
            // + 160 (bit 3), 40 implicit; v6/v7 40 (bit 8) + 80 (4) + 160 (3) + MCS 8/9
            // (5, 6); older 160 (2) + 80 (3) + MCS 8/9 (4, 5), 40 not forbidden (bit 7
            // clear). With cap 0, v6/v7 means "no 40 MHz", so the whole 5 GHz band went
            // 20 MHz/NO-80MHZ and mac80211 kept 5 GHz links at HT (no VHT/HE). The
            // per-channel width flags of the profile still restrict each channel.
            let cap =
                if rv >= 8 then 0x18u
                elif rv >= 6 then 0x178u
                else 0x3Cu
            let w = LeWriter()
            w.U32(if same then 1u else 0u).U16(code) |> ignore
            if rv >= 8 then
                w.U16(0).U32(cap).U16(0).U16(0).U8(src).Zero(3) |> ignore
            elif u.HasCapa 89 then
                w.U16(int cap).U16(0).U16(0).U8(src).Zero(3) |> ignore
            elif opts.FhBoot then w.U8(int cap).U8(src).U16(0).U16(0) |> ignore
            else fw.Error($"MCC_UPDATE response v{rv} not modelled")
            let n = if opts.Cc || opts.FhBoot then Regd.ch2g.Length + Regd.ch5g.Length else prof.Length
            w.U32(uint32 n) |> ignore
            for i = 0 to n - 1 do w.U32(prof.[i]) |> ignore
            if opts.Verbose then fw.Log 0 ($"MCC '{s}' -> '{newMcc}'")
            Resp(w.ToArray()))
        if opts.FhBoot then
            // iwl_shared_mem_cfg_v2: 8 TX FIFOs, 2 RX FIFOs, 6 internal.
            let shared _ =
                let w = LeWriter().U32(0x800000u).U32(0x30000u).Zero(8).U32(0xa10000u)
                for _ = 1 to 8 do w.U32(0x5000u) |> ignore
                Resp(w.U32(0xc000u).U32(0x4000u).U32(0xa08000u).U32(0x6000u).U32(0xa60000u).Zero(28).ToArray())
            fw.On(Grp.LONG, 0x25, shared)
            fw.On(Grp.SYSTEM, 0, shared)
        // SYSTEM_GROUP SHARED_MEM_CFG_CMD: iwl_shared_mem_cfg (v4), one LMAC
        if not opts.FhBoot then fw.On(Grp.SYSTEM, 0x00, fun c ->
            let w = LeWriter()
            w.U32(0x00800000u).U32(0x00030000u)                   // shared mem addr/size
             .U32(0x00800000u).U32(0x00010000u)                   // sample buff
             .U32(0x00A00000u).U32(0x00004000u)                   // rxfifo2
             .U32(0x00A08000u).U32(0x00006000u)                   // page buff
             .U32(1u) |> ignore                                   // lmac_num
            for l in 0 .. 2 do
                if l = 0 then
                    w.U32(0x00A10000u) |> ignore
                    for i in 0 .. 14 do w.U32(if i < 8 then 0x5000u else 0u) |> ignore
                    w.U32(0x00A60000u).U32(0x0000C000u) |> ignore
                else w.Zero(72) |> ignore
            w.U32(0x00A6C000u).U32(0x00000400u) |> ignore         // rxfifo2_control
            Resp(w.ToArray()))

    /// Configuration commands whose effect on the model is "store / no visible
    /// effect": (group, cmd) -> (name for the log, payload size per the version
    /// this image declares, or -1 = variable).
    let configCmds =
        [ (Grp.LONG, 0xcb), 12       // MARKER_CMD v2: iwl_mvm_marker (dw_len, marker_id, reserved, timestamp, metadata[])
          (Grp.DEBUG, 0x07), 4       // DBGC_SUSPEND_RESUME: iwl_dbg_suspend_resume_cmd { operation }
          (Grp.LONG, 0xf6), 8        // LDBG_CONFIG_CMD v7: iwl_ldbg_config_cmd { type, conf }
          (Grp.LONG, 0x98), 4        // TX_ANT_CONFIGURATION_CMD v1: { valid }
          (Grp.LONG, 0x9b), 8        // BT_CONFIG v6: iwl_bt_coex_cmd { mode, enabled_modules }
          (Grp.LONG, 0x5d), 24       // BT_COEX_CI: primary and secondary channel inhibition maps
          (Grp.SYSTEM, 0x01), 8      // SOC_CONFIGURATION_CMD v2: { flags, latency }
          (Grp.REG_NVM, 0x01), -1    // LARI_CONFIG_CHANGE v8 (BIOS DSM/LARI bits)
          (Grp.PHY_OPS, 0x04), 20    // TEMP_REPORTING_THRESHOLDS_CMD v1: { num_temps, thresholds[8] }
          (Grp.LONG, 0x0c), 12       // SCAN_CFG_CMD v5: iwl_scan_config
          (Grp.LONG, 0x48), 4        // LEDS_CMD v2: { status }
          (Grp.LONG, 0xd2), 60       // REPLY_BEACON_FILTERING_CMD v4: iwl_beacon_filter_cmd
          (Grp.SYSTEM, 0x0d), -1     // SYSTEM_FEATURES_CONTROL_CMD
          (Grp.PHY_OPS, 0x03), -1    // CTDP_CONFIG_CMD
          (Grp.PHY_OPS, 0x05), -1    // PER_CHAIN_LIMIT_OFFSET_CMD (SAR GEO)
          (Grp.PHY_OPS, 0x07), -1    // PER_PLATFORM_ANT_GAIN_CMD (PPAG)
          (Grp.REG_NVM, 0x03), -1    // TAS_CONFIG
          (Grp.REG_NVM, 0x04), -1    // SAR_OFFSET_MAPPING_TABLE_CMD
          (Grp.REG_NVM, 0x05), -1    // MCC_ALLOWED_AP_TYPE_CMD (UATS)
          (Grp.LONG, 0x9f), -1       // REDUCE_TX_POWER_CMD
          (Grp.LONG, 0xee), -1       // LTR_CONFIG
          (Grp.SYSTEM, 0x0b), -1     // RFI_CONFIG_CMD
          (Grp.LONG, 0xd0), -1       // MCAST_FILTER_CMD
        ]

    /// Register the queue / RX configuration and misc device commands.
    let registerConfig (fw: Firmware) =
        let expect (c: HostCmd) (n: int) =
            if n >= 0 && c.Data.Length <> n then fw.Error($"{c.Name}: payload {c.Data.Length} bytes, firmware expects {n}")
        for (k, n) in configCmds do
            let (g, cmd) = k
            let len =
                if not fw.Trans.Opts.FhBoot || g <> Grp.LONG then n
                elif cmd = 0x0c then 36 + fw.Ucode.NumScanChannels
                elif cmd = 0xd2 then 44
                elif cmd = 0xf6 && fw.Trans.Opts.Iwl7000 then 80
                else n
            fw.On(g, cmd, fun c -> expect c len; ok)
        if fw.Trans.Opts.FhBoot then
            fw.On(Grp.LONG, 0x6e, fun c -> expect c 608; ok) // scan offload profiles
        // ECHO_CMD: echoed back (empty)
        fw.On(Grp.LONG, 0x03, fun _ -> Resp [||])
        // RFH_QUEUE_CONFIG_CMD v1: the RSS RX queues
        fw.On(Grp.DATA_PATH, 0x0d, fun c ->
            let n = int c.Data.[0]
            expect c (4 + 32 * n)
            let q0 = fw.Trans.RxQueue 0
            for i in 0 .. n - 1 do
                let o = 4 + 32 * i
                let qn = int c.Data.[o]
                // 'enable' (byte 1) is never set by Linux (iwl_configure_rxq); the
                // firmware configures every listed queue
                let stts = Le.u64 c.Data (o + 4)
                let fr = Le.u64 c.Data (o + 12)
                let ur = Le.u64 c.Data (o + 20)
                let wid = int (Le.u32 c.Data (o + 28))
                if qn < 1 || qn > 15 then fw.Error($"RFH_QUEUE_CONFIG: queue {qn} out of range")
                else
                    // fr_bd_wid is the driver's idea of the initial free index (always 0 from
                    // Linux); the driver has already restocked the queue through
                    // RFH_Q_FRBDCB_WIDX_TRG during rx init, and that register state wins.
                    let w = (fw.Trans.RxQueue qn).Widx
                    fw.Trans.ConfigureRxQueue(qn, fr, ur, stts, q0.Size)
                    (fw.Trans.RxQueue qn).Widx <- (if w <> 0 then w else wid)
            ok)
        // RSS_CONFIG_CMD: flags, hash_mask, secret key[10], indirection table[128]
        fw.On(Grp.LONG, 0xb3, fun c ->
            expect c 176
            fw.Rss <- c.Data.[48..175]
            ok)
