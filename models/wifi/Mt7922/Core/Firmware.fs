/// The chip's WM (N9) MCU as the host sees it: ROM download protocol
/// (patch semaphore, PATCH_START/TARGET_ADDRESS_LEN + FW_SCATTER,
/// PATCH_FINISH, FW_START), then the RAM firmware's command set.  The real
/// firmware image is encrypted and never executed; its host-visible
/// behaviour (event formats, capability TLVs, timings) is reproduced from
/// what Linux mt7921e parses.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

type FwState =
    | Off           // WFSYS in reset
    | Rom           // ROM code: download protocol only
    | Booting       // FW_START accepted, RAM code starting
    | Running
    // explicit: the default DU printer goes through reflection, which NativeAOT lacks
    override s.ToString() = match s with Off -> "Off" | Rom -> "Rom" | Booting -> "Booting" | Running -> "Running"

type Download =
    { Kind: string        // "patch" | "ram"
      Addr: uint32
      Len: int
      Mode: uint32
      mutable Got: int }

type Firmware(opts: MtOptions, clock: IDeviceClock, wfdma: Wfdma, mac: byte[],
              log: int -> string -> unit, lint: string -> unit,
              setN9Ready: bool -> unit) =
    let mutable state = Off
    let mutable semHeld = false
    let mutable patchLoaded = false
    let mutable patchBytes = 0
    let mutable ramRegions = 0
    let mutable ramBytes = 0
    let mutable dl : Download option = None
    let mutable bootTimer : IDisposable = null
    let mutable fwLogCtrl = 0
    let mutable deepSleep = false
    let mutable radioOn = false       // MAC/RF enabled (EXT MAC_INIT_CTRL)
    let mutable ledState = 0          // EXT RADIO_ON_OFF_CTRL: 1 LED ctrl enable, 2 radio-on LED, 3 radio-off LED
    // UNI HIF_CTRL suspend: the host interface is asleep; unsolicited events wait in the
    // firmware until the host resumes it (command responses still go out: the driver waits
    // for the HIF_CTRL result itself)
    let mutable hifSuspended = false
    let pendingEvents = System.Collections.Generic.Queue<byte[]>()
    let mutable rfSwitchOn = opts.RfkillSwitchOn
    let mutable failMcuCmdCount = 0
    let mutable failKeyCmdCount = 0
    let mutable clcCount = 0
    let mutable unknownCmds = 0
    let mutable protocolErrors = 0
    let mutable cmdCount = 0
    let mutable onRadioChange : unit -> unit = ignore
    let mutable onBssChange : unit -> unit = ignore
    let seen = SortedDictionary<string, int>()

    let owns = Array.init 4 (fun i -> { OmacIdx = i; BandIdx = 0; Active = false; Addr = Array.zeroCreate 6 })
    let bss = Array.init 4 Lmac.newBss
    let wtbl = Array.init 20 Lmac.newWtbl

    // eFuse image (only the fields the driver reads are meaningful)
    let efuse =
        let e = Array.zeroCreate<byte> 0xA00
        Le.w16 e 0 0x7922u
        Le.w16 e 2 0x0001u
        Buffer.BlockCopy(mac, 0, e, 4, 6)
        e.[0x55b] <- byte opts.EfuseHwType
        e

    let evRing () = if state = Running then Regs.rxRingMcuWm2 else Regs.rxRingMcuEvent

    /// Queue an event for the host after the firmware's processing latency.
    let emitAt (delayNs: int64) (ev: byte[]) =
        let ring = evRing ()
        clock.Schedule(clock.NowNs() + delayNs, fun () ->
            if state <> Off then wfdma.PushRx(ring, ev)) |> ignore

    let emit (ev: byte[]) = emitAt opts.McuLatencyNs ev

    /// Generic response: legacy/CE commands answer with EVENT_GENERIC (or EXT for
    /// extended ones); unified commands with UNI_EVENT_RESULT {cid, status}.
    let mutable suppressedAcks = 0
    let mutable legacyUnknown = 0
    let reply (c: McuCmd) (payload: byte[]) =
        let wantsReply =
            if c.Uni then c.Option &&& 1 <> 0
            elif c.Cid = Mcu.CMD_EXT_CID then true
            elif c.SetQuery = 1 && payload.Length = 0 then false
            else true
        if failMcuCmdCount > 0 && state = Running && wantsReply then
            failMcuCmdCount <- failMcuCmdCount - 1
            log 0 ($"fault-inject: dropping {Mcu.name c} seq {c.Seq} response ({failMcuCmdCount} remaining)")
        elif c.Uni then
            if c.Option &&& 1 <> 0 then emit (Mcu.uniResult c 0)
        elif c.Cid = Mcu.CMD_EXT_CID then emit (Mcu.event Mcu.EV_EXT c.Seq c.ExtCid 0 payload)   // ext_cid_ack = 1
        elif c.SetQuery = 1 && payload.Length = 0 then
            // CE SET without a result: the host sends these with ext_cid_ack = 0 and the firmware
            // returns no event (a stray seq'd ack would sit in the host's response queue and, after
            // the 4-bit seq wraps, be taken as the answer to a later command)
            suppressedAcks <- suppressedAcks + 1
        else emit (Mcu.event Mcu.EV_GENERIC c.Seq 0 0 payload)

    /// ROM status reply (patch semaphore / finish): the status byte sits right
    /// before the payload (mt7921 reads rxd+32).
    let romStatus (c: McuCmd) (eid: int) (status: int) =
        emit (Mcu.event eid c.Seq status 0 [| 0uy; 0uy; 0uy; 0uy |])

    let note (n: string) =
        match seen.TryGetValue n with
        | true, v -> seen.[n] <- v + 1
        | _ -> seen.[n] <- 1

    let protoErr (msg: string) =
        protocolErrors <- protocolErrors + 1
        log 2 ("MCU protocol: " + msg)

    // ------------------------------------------------------------------ NIC capability
    let nicCapab () =
        let tlvs = List<int * byte[]>()
        let txRes =
            let b = LeWriter()
            b.U32 1u; b.U32 0x1f0u; b.U32 0x20u; b.U32 0x1f0u; b.U32 0x20u
            b.U16 128; b.U16 128; b.U8 0; b.Zero 3
            b.ToArray()
        tlvs.Add((0x00, txRes))                                         // TX_RESOURCE
        tlvs.Add((0x05, [| 0x10uy; 0x00uy; 0x22uy; 0x79uy |]))         // HW_VER
        tlvs.Add((0x06, [| 0x00uy; 0x00uy; 0x00uy; 0x01uy |]))         // SW_VER
        tlvs.Add((0x07, Array.append mac [| 0uy; 0uy |]))               // MAC_ADDR
        // PHY: ht vht 5g max_bw(3 = 160) nss dbdc tx_ldpc rx_ldpc tx_stbc rx_stbc hw_path he
        tlvs.Add((0x08, [| 1uy; 1uy; 1uy; 3uy; 2uy; 0uy; 1uy; 1uy; 1uy; 1uy; 3uy; 1uy |]))
        tlvs.Add((0x18, [| 1uy; 0uy; 0uy; 0uy |]))                      // 6G
        let cap = Array.zeroCreate<byte> 8
        Le.w64 cap 0 opts.ChipCap
        tlvs.Add((0x20, cap))                                           // CHIP_CAP
        let w = LeWriter()
        w.U16 tlvs.Count; w.Zero 2
        for (t, d) in tlvs do
            w.U32 (uint32 t); w.U32 (uint32 d.Length); w.Bytes d
        w.ToArray()

    // ------------------------------------------------------------------ unified commands
    let devInfo (c: McuCmd) =
        let p = c.Payload
        if p.Length < 4 then protoErr "DEV_INFO_UPDATE too short"
        else
            let omac = int p.[0]
            for (tag, o, len) in Mcu.tlvs p 4 do
                match tag with
                | 0 when len >= 12 && omac < owns.Length ->      // DEV_INFO_ACTIVE
                    owns.[omac].Active <- p.[o + 4] <> 0uy
                    owns.[omac].Addr <- Le.sub p (o + 6) 6
                    log 0 ($"DEV_INFO omac {omac} active={owns.[omac].Active} addr {Le.mac p (o + 6)}")
                | _ -> log 1 ($"DEV_INFO_UPDATE: unknown tag {tag} len {len}")

    let bssInfo (c: McuCmd) =
        let p = c.Payload
        if p.Length < 4 then protoErr "BSS_INFO_UPDATE too short"
        else
            let idx = int p.[0]
            if idx >= bss.Length then protoErr ($"BSS_INFO_UPDATE bss_idx {idx}")
            else
                let b = bss.[idx]
                for (tag, o, len) in Mcu.tlvs p 4 do
                    match tag with
                    | 0 when len >= 32 ->   // BASIC
                        b.Active <- p.[o + 4] <> 0uy
                        b.OmacIdx <- int p.[o + 5]
                        b.ConnType <- Le.u32 p (o + 8)
                        b.ConnState <- int p.[o + 12]
                        b.Bssid <- Le.sub p (o + 14) 6
                        b.BmcWlanIdx <- int (Le.u16 p (o + 20))
                        b.BcnInterval <- int (Le.u16 p (o + 22))
                        b.Dtim <- int p.[o + 24]
                        b.PhyMode <- int p.[o + 25]
                        b.StaIdx <- int (Le.u16 p (o + 26))
                        if len > 30 then b.PhyModeExt <- int p.[o + 30]
                        onRadioChange ()
                        log 0 ($"BSS_INFO {idx} BASIC active={b.Active} omac={b.OmacIdx} conn_type=0x{b.ConnType:x} state={b.ConnState} bssid {Le.mac b.Bssid 0} bmc_wcid={b.BmcWlanIdx} sta_idx={b.StaIdx} bcn={b.BcnInterval} dtim={b.Dtim} phymode=0x{b.PhyMode:x}")
                    | 2 when len >= 12 ->   // RLM: control_channel center_chan center_chan2 bw tx_streams rx_streams short_st ht_op_info sco band
                        b.Channel <- int p.[o + 4]
                        b.CenterCh <- int p.[o + 5]
                        b.Bw <- int p.[o + 7]
                        if len >= 16 then b.Band <- int p.[o + 13]
                        log 0 ($"BSS_INFO {idx} RLM ch {b.Channel} center {b.CenterCh} bw {b.Bw} band {b.Band}")
                        onRadioChange ()
                    | 21 when len >= 5 ->   // PS
                        b.Ps <- p.[o + 4] <> 0uy
                        log 0 ($"BSS_INFO {idx} PS {b.Ps}")
                    | 22 when len >= 5 ->   // BCNFT
                        b.BcnFilter <- true
                        log 0 ($"BSS_INFO {idx} BCNFT")
                    | 1 | 4 | 5 | 11 | 15 | 16 | 17 | 19 | 23 | 25 | 27 -> ()
                    | _ -> log 1 ($"BSS_INFO_UPDATE {idx}: unknown tag {tag} len {len}")
                onBssChange ()

    // ------------------------------------------------------------------ dispatch
    let romCommand (c: McuCmd) =
        let p = c.Payload
        match c.Cid with
        | 0x10 ->   // PATCH_SEM_CONTROL
            let op = if p.Length >= 4 then Le.u32 p 0 else 0xFFFFFFFFu
            if op = 1u then
                let st =
                    if patchLoaded then Mcu.PATCH_IS_DL
                    elif semHeld then Mcu.PATCH_NOT_DL_SEM_FAIL
                    else (semHeld <- true; Mcu.PATCH_NOT_DL_SEM_SUCCESS)
                log 0 ($"patch semaphore get -> {st}")
                romStatus c Mcu.EV_PATCH_SEM st
            elif op = 0u then
                if not semHeld then lint "patch semaphore released while not held"
                semHeld <- false
                romStatus c Mcu.EV_PATCH_SEM Mcu.PATCH_REL_SEM_SUCCESS
            else protoErr ($"PATCH_SEM_CONTROL op {op}")
        | 0x05 | 0x01 ->   // PATCH_START_REQ / TARGET_ADDRESS_LEN_REQ
            if p.Length < 12 then protoErr "download request too short"
            else
                let addr = Le.u32 p 0
                let len = int (Le.u32 p 4)
                let mode = Le.u32 p 8
                (match dl with
                 | Some d when d.Got < d.Len -> protoErr ($"new download request while {d.Kind} @0x{d.Addr:x} has {d.Len - d.Got} bytes outstanding")
                 | _ -> ())
                let kind = if c.Cid = 0x05 then "patch" else "ram"
                if kind = "patch" && not semHeld then lint "PATCH_START_REQ without the patch semaphore"
                if kind = "ram" && not patchLoaded then lint "RAM download before the ROM patch was applied"
                if mode &&& 0x80000000u = 0u then lint ($"{kind} download @0x{addr:x} without DL_MODE_NEED_RSP")
                dl <- Some { Kind = kind; Addr = addr; Len = len; Mode = mode; Got = 0 }
                log 0 ($"{kind} download @0x{addr:x} len {len} mode 0x{mode:x}")
                reply c [| 0uy; 0uy; 0uy; 0uy |]
        | 0x07 ->   // PATCH_FINISH_REQ
            let ok = (match dl with Some d -> d.Kind = "patch" && d.Got = d.Len | None -> false)
            if ok then
                patchLoaded <- true
                patchBytes <- (match dl with Some d -> d.Len | None -> 0)
                dl <- None
                log 0 ($"patch applied ({patchBytes} bytes)")
                romStatus c Mcu.EV_GENERIC 0
            else
                protoErr "PATCH_FINISH_REQ with an incomplete patch download"
                romStatus c Mcu.EV_GENERIC 1
        | 0x02 ->   // FW_START_REQ {option, addr}
            let option = if p.Length >= 4 then Le.u32 p 0 else 0u
            let addr = if p.Length >= 8 then Le.u32 p 4 else 0u
            (match dl with
             | Some d when d.Got < d.Len -> protoErr ($"FW_START_REQ with {d.Len - d.Got} bytes of a download outstanding")
             | _ -> ())
            if ramRegions = 0 then protoErr "FW_START_REQ without any RAM region"
            dl <- None
            log 0 ($"FW_START option 0x{option:x} entry 0x{addr:x}: {ramRegions} regions {ramBytes} bytes")
            reply c [| 0uy; 0uy; 0uy; 0uy |]
            state <- Booting
            if not (isNull bootTimer) then bootTimer.Dispose()
            bootTimer <- clock.Schedule(clock.NowNs() + opts.FwBootNs, fun () ->
                if state = Booting then
                    state <- Running
                    onRadioChange ()
                    setN9Ready true
                    log 0 "WM firmware running (N9 ready)")
        | _ when state = Running ->
            // Not a RAM-firmware command either; the WM answers with a generic event and
            // does nothing.  Known source: mt7921_mcu_set_ipv6_ns_filter sends its UNI OFFLOAD
            // (ND, suspend mode) as bare MCU_UNI_CMD_OFFLOAD, i.e. legacy cid 0x06 -- the IPv6
            // NS offload is therefore NOT enabled for suspend on this chip.
            let why = if c.Cid = 0x06 then " (mt7921 ipv6_ns_filter: UNI OFFLOAD sent without the UNI flag; ND offload not enabled)" else ""
            log 1 ($"legacy {Mcu.name c} is not a RAM-firmware command{why}: generic event, no effect")
            legacyUnknown <- legacyUnknown + 1
            reply c [||]
        | _ -> protoErr ($"ROM: unsupported command {Mcu.name c}")

    member val OnUni : McuCmd -> bool = (fun _ -> false) with get, set
    member val OnCe : McuCmd -> bool = (fun _ -> false) with get, set
    member val OnExt : McuCmd -> bool = (fun _ -> false) with get, set

    member _.State = state
    member _.Running = state = Running
    member _.PatchLoaded = patchLoaded
    member _.Bss = bss
    member _.Wtbl = wtbl
    member _.Owns = owns
    member _.RadioOn = radioOn
    member _.DeepSleep = deepSleep
    member _.ProtocolErrors = protocolErrors
    member _.UnknownCmds = unknownCmds
    member _.Commands = cmdCount
    member _.Seen = seen
    member _.RfSwitchOn
        with get () = rfSwitchOn
        and set v = (rfSwitchOn <- v; onRadioChange ())
    /// Fault injection: drop the next N running-state MCU command responses.
    member _.FailMcuCmd
        with get () = failMcuCmdCount > 0
        and set v = failMcuCmdCount <- if v then 1 else 0
    member _.FailMcuCmdCount
        with get () = failMcuCmdCount
        and set v = failMcuCmdCount <- max 0 v
    /// Fault injection: reject the next N STA_REC_UPDATE KEY_V2 SET_KEY commands
    /// with UNI_EVENT_RESULT status 1 (without installing the key or timing out).
    member _.FailKeyCmd
        with get () = failKeyCmdCount > 0
        and set v = failKeyCmdCount <- if v then 1 else 0
    member _.FailKeyCmdCount
        with get () = failKeyCmdCount
        and set v = failKeyCmdCount <- max 0 v
    /// Consume one armed key-install fault if present.
    member _.TakeFailKeyCmd() =
        if failKeyCmdCount > 0 then
            failKeyCmdCount <- failKeyCmdCount - 1
            true
        else false

    /// Emit an event now (+latency) on the current event ring.
    member _.Emit(ev: byte[]) =
        if hifSuspended then pendingEvents.Enqueue ev else emit ev
    member _.EmitAt(delayNs: int64, ev: byte[]) =
        if hifSuspended then pendingEvents.Enqueue ev else emitAt delayNs ev
    member _.LedState = ledState
    member _.HifSuspended = hifSuspended
    /// HIF_CTRL suspend/resume, applied after the command's own response was queued.
    member _.SetHifSuspended(v: bool) =
        if hifSuspended && not v then
            if pendingEvents.Count > 0 then log 0 ($"HIF resumed: delivering {pendingEvents.Count} held event(s)")
            while pendingEvents.Count > 0 do emit (pendingEvents.Dequeue())
        hifSuspended <- v
    member _.ProtoErr(msg: string) = protoErr msg
    /// Radio power / RF switch / firmware state changed (the radio retunes).
    member _.OnRadioChange with get () = onRadioChange and set v = onRadioChange <- v
    member _.OnBssChange with get () = onBssChange and set v = onBssChange <- v
    member _.Reply(c: McuCmd, payload: byte[]) = reply c payload
    /// Reply to a unified command with an explicit nonzero/zero UNI_EVENT_RESULT status.
    member _.ReplyStatus(c: McuCmd, status: int) =
        if c.Uni then
            let wantsReply = c.Option &&& 1 <> 0
            if failMcuCmdCount > 0 && state = Running && wantsReply then
                failMcuCmdCount <- failMcuCmdCount - 1
                log 0 ($"fault-inject: dropping {Mcu.name c} seq {c.Seq} response ({failMcuCmdCount} remaining)")
            elif wantsReply then
                emit (Mcu.uniResult c status)
        else reply c [||]

    /// WFSYS reset asserted (false) / released (true).
    member _.WfsysReset(released: bool) =
        if not (isNull bootTimer) then (bootTimer.Dispose(); bootTimer <- null)
        setN9Ready false
        if released then
            state <- Rom
            log 0 "WFSYS out of reset: ROM ready"
        else
            state <- Off
            semHeld <- false
            patchLoaded <- false
            ramRegions <- 0
            ramBytes <- 0
            dl <- None
            radioOn <- false
            ledState <- 0
            hifSuspended <- false
            pendingEvents.Clear()
            // firmware RAM is gone: own MACs, BSS and WTBL state with it
            for o in owns do o.Active <- false
            for i in 0 .. bss.Length - 1 do bss.[i] <- Lmac.newBss i
            for i in 0 .. wtbl.Length - 1 do wtbl.[i] <- Lmac.newWtbl i
        onRadioChange ()

    /// Packet from WFDMA TX ring 16 (FWDL) or 17 (WM commands).
    member this.OnMcuPacket(ring: int, pkt: byte[]) =
        if state = Off then
            protoErr ($"MCU packet on ring {ring} while WFSYS is in reset (dropped)")
        elif ring = Regs.txRingFwdl then
            // FW_SCATTER: raw image bytes, no TXD
            match dl with
            | Some d when d.Got < d.Len ->
                let n = min pkt.Length (d.Len - d.Got)
                if pkt.Length > d.Len - d.Got then protoErr ($"FW_SCATTER overruns {d.Kind} @0x{d.Addr:x} by {pkt.Length - (d.Len - d.Got)}")
                d.Got <- d.Got + n
                if d.Got = d.Len && d.Kind = "ram" then
                    ramRegions <- ramRegions + 1
                    ramBytes <- ramBytes + d.Len
            | _ -> protoErr ($"FW_SCATTER of {pkt.Length} bytes with no download request open")
        else
            match Mcu.parse pkt with
            | Error e -> protoErr ($"bad command packet: {e}")
            | Ok c ->
                cmdCount <- cmdCount + 1
                let name = Mcu.name c
                note name
                if opts.TraceMcu then log 0 ($"MCU <- {name} seq {c.Seq} len {c.Payload.Length} {Le.bytesHex c.Payload 0 (min 48 c.Payload.Length)}")
                let legacy = not c.Uni && c.Cid <> Mcu.CMD_EXT_CID && c.SetQuery = 3
                if legacy then romCommand c
                elif state <> Running then
                    protoErr ($"{name} sent before the RAM firmware is running (state {state.ToString()}); the ROM ignores it")
                else
                    this.Dispatch c

    member private this.Dispatch(c: McuCmd) =
        let p = c.Payload
        if c.Uni then
            let handled =
                match c.Cid with
                | 0x01 -> devInfo c; reply c [||]; true
                | 0x02 -> bssInfo c; (if not (this.OnUni c) then reply c [||]); true
                | _ -> this.OnUni c
            if not handled then
                unknownCmds <- unknownCmds + 1
                log 1 ($"unhandled UNI {Mcu.uniName c.Cid} (len {p.Length}), acked")
                reply c [||]
        elif c.Cid = Mcu.CMD_EXT_CID then
            let handled =
                match c.ExtCid with
                | 0x01 ->   // EFUSE_ACCESS query {addr le32, valid?}
                    let addr = int (if p.Length >= 4 then Le.u32 p 0 else 0u) &&& ~~~0xF
                    let r = Array.zeroCreate<byte> 24
                    Le.w32 r 0 (uint32 addr)
                    Le.w32 r 4 1u
                    if addr + 16 <= efuse.Length then Buffer.BlockCopy(efuse, addr, r, 8, 16)
                    reply c r; true
                | 0x21 -> reply c [| 0uy; 0uy; 0uy; 0uy |]; true          // EFUSE_BUFFER_MODE
                | 0x3e -> reply c [||]; true                              // PROTECT_CTRL (RTS)
                | 0x46 ->                                                 // MAC_INIT_CTRL {enable, band}
                    if p.Length < 2 then protoErr "MAC_INIT_CTRL too short"
                    else
                        if p.[1] <> 0uy then lint ($"MAC_INIT_CTRL band {p.[1]} (MT7922 has band 0 only)")
                        radioOn <- p.[0] <> 0uy
                        if opts.Verbose then log 0 ("MAC " + (if radioOn then "enabled" else "disabled"))
                        onRadioChange ()
                    reply c [||]; true
                | 0x05 ->                                                 // RADIO_ON_OFF_CTRL {ctrlid}: radio LED
                    // mt7921: 1 LED control enable, 2 radio-on LED, 3 radio-off LED (sent at
                    // stop and at PCI suspend, where WoWLAN keeps the MAC running); the MAC
                    // itself is switched by MAC_INIT_CTRL
                    let v = if p.Length > 0 then int p.[0] else 0
                    if v >= 1 && v <= 3 then ledState <- v
                    else log 1 ($"RADIO_ON_OFF_CTRL: unknown ctrlid {v}")
                    reply c [||]; true
                | 0x2c ->                                                 // THERMAL_CTRL (query: temperature)
                    let r = Array.zeroCreate<byte> 8
                    Le.w32 r 4 45u
                    reply c r; true
                | 0xbd ->                                                 // WF_RF_PIN_CTRL {action (0 init, 1 poll), value}
                    if opts.Verbose then log 0 ($"WF_RF_PIN_CTRL action {(if p.Length > 0 then int p.[0] else -1)} -> {(if rfSwitchOn then 1 else 0)}")
                    reply c [| (if rfSwitchOn then 1uy else 0uy); 0uy; 0uy; 0uy |]; true
                | _ -> this.OnExt c
            if not handled then
                unknownCmds <- unknownCmds + 1
                log 1 ($"unhandled EXT {Mcu.extName c.ExtCid} (len {p.Length}), acked")
                reply c [||]
        else
            let handled =
                match c.Cid with
                | 0x8a -> reply c (nicCapab ()); true                     // GET_NIC_CAPAB
                | 0x5c ->                                                 // SET_CLC
                    clcCount <- clcCount + 1
                    if opts.ChipCap &&& 1UL <> 0UL then
                        let r = Array.zeroCreate<byte> 72
                        Le.w16 r 4 0u; Le.w16 r 6 68u
                        r.[8] <- 0x1fuy           // chan_conf: UNII-4..8 enabled
                        reply c r
                    true
                | 0xc5 -> fwLogCtrl <- (if p.Length > 0 then int p.[0] else 0); reply c [||]; true
                | 0xca ->                                                 // CHIP_CONFIG (deep sleep is a string cmd "KeepFullPwr 0")
                    let s = Text.Encoding.ASCII.GetString(p).TrimEnd('\000')
                    if s.Contains "KeepFullPwr" then deepSleep <- s.Contains "KeepFullPwr 0"
                    reply c [||]; true
                | _ -> this.OnCe c
            if not handled then
                unknownCmds <- unknownCmds + 1
                log 1 ($"unhandled CE {Mcu.ceName c.Cid} (len {p.Length}), acked")
                reply c [||]

    member _.Summary() =
        let parts = [ for kv in seen -> $"{kv.Key}x{kv.Value}" ]
        $"fw={state.ToString()} patch={patchBytes}B ram={ramRegions}regions/{ramBytes}B cmds={cmdCount} unknown={unknownCmds} legacy_unknown={legacyUnknown} protoErr={protocolErrors} [{String.Join(' ', parts)}]"
