/// connac2 MCU host interface: command framing (host -> WM firmware on WFDMA
/// TX ring 17 / FWDL ring 16) and event framing (WM -> host on RX ring 0
/// before download, RX ring 4 after).
///
/// Command (legacy): TXD[8 dwords] + {len u16, pq_id u16, cid, pkt_type=0xa0,
///   set_query, seq, uc_d2b0_rev, ext_cid, s2d_index, ext_cid_ack, rsv[5]} (64 B)
/// Command (unified, option bit1 = UNI): TXD[8] + {len u16, cid u16, rsv,
///   pkt_type=0xa0, frag_n, seq, checksum u16, s2d_index, option, rsv[4]} (48 B)
/// Event: RXD[6 dwords] (dword0: LENGTH[15:0] PKT_TYPE[31:27]=RX_EVENT) +
///   {len u16, pkt_type_id u16, eid, seq, option, rsv, ext_eid, rsv1[2], s2d_index} (36 B)
namespace FakeWifi.Mt7922

open System

type McuCmd =
    { Uni: bool
      /// legacy: 8-bit cid (0xed = EXT); unified: 16-bit cid
      Cid: int
      ExtCid: int
      SetQuery: int
      Seq: int
      S2d: int
      Option: int
      Payload: byte[] }
    /// Unified-command option bits: ACK(0) UNI(1) SET(2)
    member c.WantsAck = not c.Uni || c.Option &&& 1 <> 0
    member c.IsQuery = if c.Uni then c.Option &&& 4 = 0 else c.SetQuery = 0

module Mcu =
    // legacy command ids (MCU_CMD_*)
    let CMD_TARGET_ADDRESS_LEN_REQ = 0x01
    let CMD_FW_START_REQ = 0x02
    let CMD_INIT_ACCESS_REG = 0x03
    let CMD_NIC_POWER_CTRL = 0x04
    let CMD_PATCH_START_REQ = 0x05
    let CMD_PATCH_FINISH_REQ = 0x07
    let CMD_PATCH_SEM_CONTROL = 0x10
    let CMD_EXT_CID = 0xed
    let CMD_FW_SCATTER = 0xee
    let CMD_RESTART_DL_REQ = 0xef

    // extended (MCU_EXT_CMD_*)
    let EXT_EFUSE_ACCESS = 0x01
    let EXT_RF_REG_ACCESS = 0x02
    let EXT_RF_TEST = 0x04
    let EXT_RADIO_ON_OFF_CTRL = 0x05
    let EXT_PM_STATE_CTRL = 0x07
    let EXT_CHANNEL_SWITCH = 0x08
    let EXT_SET_TX_POWER_CTRL = 0x11
    let EXT_FW_LOG_2_HOST = 0x13
    let EXT_EFUSE_BUFFER_MODE = 0x21
    let EXT_THERMAL_PROT = 0x23
    let EXT_STA_REC_UPDATE = 0x25
    let EXT_BSS_INFO_UPDATE = 0x26
    let EXT_EDCA_UPDATE = 0x27
    let EXT_DEV_INFO_UPDATE = 0x2a
    let EXT_THERMAL_CTRL = 0x2c
    let EXT_WTBL_UPDATE = 0x32
    let EXT_PROTECT_CTRL = 0x3e
    let EXT_MAC_INIT_CTRL = 0x46
    let EXT_RX_HDR_TRANS = 0x47
    let EXT_SET_RX_PATH = 0x4e
    let EXT_TX_POWER_FEATURE_CTRL = 0x58
    let EXT_GET_MIB_INFO = 0x5a
    let EXT_WF_RF_PIN_CTRL = 0xbd

    // unified (MCU_UNI_CMD_*)
    let UNI_DEV_INFO_UPDATE = 0x01
    let UNI_BSS_INFO_UPDATE = 0x02
    let UNI_STA_REC_UPDATE = 0x03
    let UNI_EDCA_UPDATE = 0x04
    let UNI_SUSPEND = 0x05
    let UNI_OFFLOAD = 0x06
    let UNI_HIF_CTRL = 0x07
    let UNI_BAND_CONFIG = 0x08
    let UNI_REPT_MUAR = 0x09
    let UNI_WSYS_CONFIG = 0x0b
    let UNI_REG_ACCESS = 0x0d
    let UNI_CHIP_CONFIG = 0x0e
    let UNI_POWER_CTRL = 0x0f
    let UNI_SNIFFER = 0x24
    let UNI_ROC = 0x27

    // connac-CE (MCU_CE_CMD_*)
    let CE_TEST_CTRL = 0x01
    let CE_START_HW_SCAN = 0x03
    let CE_SET_PS_PROFILE = 0x05
    let CE_SET_RX_FILTER = 0x0a
    let CE_SET_CHAN_DOMAIN = 0x0f
    let CE_SET_BSS_CONNECTED = 0x16
    let CE_SET_BSS_ABORT = 0x17
    let CE_CANCEL_HW_SCAN = 0x1b
    let CE_SET_ROC = 0x1c
    let CE_SET_EDCA_PARMS = 0x1d
    let CE_SET_P2P_OPPPS = 0x33
    let CE_SET_CLC = 0x5c
    let CE_SET_RATE_TX_POWER = 0x5d
    let CE_SCHED_SCAN_ENABLE = 0x61
    let CE_SCHED_SCAN_REQ = 0x62
    let CE_GET_NIC_CAPAB = 0x8a
    let CE_RSSI_MONITOR = 0xa1
    let CE_SET_MU_EDCA_PARMS = 0xb0
    let CE_REG_ACCESS = 0xc0
    let CE_FWLOG_2_HOST = 0xc5
    let CE_CHIP_CONFIG = 0xca
    let CE_GET_WTBL = 0xcd
    let CE_GET_TXPWR = 0xd0

    // events (MCU_EVENT_*)
    let EV_GENERIC = 0x01
    let EV_ACCESS_REG = 0x02
    let EV_PATCH_SEM = 0x04
    let EV_LP_INFO = 0x07
    let EV_SCAN_DONE = 0x0d
    let EV_TX_DONE = 0x0f
    let EV_ROC = 0x10
    let EV_BSS_BEACON_LOSS = 0x13
    let EV_SCHED_SCAN_DONE = 0x23
    let EV_DBG_MSG = 0x27
    let EV_RSSI_NOTIFY = 0x96
    let EV_EXT = 0xed
    let EV_COREDUMP = 0xf0
    let UNI_EV_RESULT = 0x01
    let UNI_EV_ROC = 0x27
    let UNI_OPT_UNSOLICITED = 0x04

    // patch semaphore results
    let PATCH_NOT_DL_SEM_FAIL = 0
    let PATCH_IS_DL = 1
    let PATCH_NOT_DL_SEM_SUCCESS = 2
    let PATCH_REL_SEM_SUCCESS = 3

    let pktTypeRxEvent = 7u
    let legacyHdr = 64
    let uniHdr = 48
    let evHdr = 36

    let ceName (c: int) =
        match c with
        | 0x01 -> "TEST_CTRL" | 0x03 -> "START_HW_SCAN" | 0x05 -> "SET_PS_PROFILE" | 0x0a -> "SET_RX_FILTER"
        | 0x0f -> "SET_CHAN_DOMAIN" | 0x16 -> "SET_BSS_CONNECTED" | 0x17 -> "SET_BSS_ABORT"
        | 0x1b -> "CANCEL_HW_SCAN" | 0x1c -> "SET_ROC" | 0x1d -> "SET_EDCA_PARMS" | 0x33 -> "SET_P2P_OPPPS"
        | 0x5c -> "SET_CLC" | 0x5d -> "SET_RATE_TX_POWER" | 0x61 -> "SCHED_SCAN_ENABLE" | 0x62 -> "SCHED_SCAN_REQ"
        | 0x8a -> "GET_NIC_CAPAB" | 0xa1 -> "RSSI_MONITOR" | 0xb0 -> "SET_MU_EDCA_PARMS" | 0xc0 -> "REG_ACCESS"
        | 0xc5 -> "FWLOG_2_HOST" | 0xca -> "CHIP_CONFIG" | 0xcd -> "GET_WTBL" | 0xd0 -> "GET_TXPWR"
        | _ -> "CE_0x" + c.ToString("x2")
    let extName (c: int) =
        match c with
        | 0x01 -> "EFUSE_ACCESS" | 0x02 -> "RF_REG_ACCESS" | 0x04 -> "RF_TEST" | 0x05 -> "RADIO_ON_OFF_CTRL"
        | 0x07 -> "PM_STATE_CTRL" | 0x08 -> "CHANNEL_SWITCH" | 0x11 -> "SET_TX_POWER_CTRL" | 0x13 -> "FW_LOG_2_HOST"
        | 0x21 -> "EFUSE_BUFFER_MODE" | 0x23 -> "THERMAL_PROT" | 0x25 -> "STA_REC_UPDATE" | 0x26 -> "BSS_INFO_UPDATE"
        | 0x27 -> "EDCA_UPDATE" | 0x2a -> "DEV_INFO_UPDATE" | 0x2c -> "THERMAL_CTRL" | 0x32 -> "WTBL_UPDATE"
        | 0x3e -> "PROTECT_CTRL" | 0x46 -> "MAC_INIT_CTRL" | 0x47 -> "RX_HDR_TRANS" | 0x4e -> "SET_RX_PATH"
        | 0x58 -> "TX_POWER_FEATURE_CTRL" | 0x5a -> "GET_MIB_INFO" | 0xbd -> "WF_RF_PIN_CTRL"
        | _ -> "EXT_0x" + c.ToString("x2")
    let uniName (c: int) =
        match c with
        | 0x01 -> "DEV_INFO_UPDATE" | 0x02 -> "BSS_INFO_UPDATE" | 0x03 -> "STA_REC_UPDATE" | 0x04 -> "EDCA_UPDATE"
        | 0x05 -> "SUSPEND" | 0x06 -> "OFFLOAD" | 0x07 -> "HIF_CTRL" | 0x08 -> "BAND_CONFIG" | 0x09 -> "REPT_MUAR"
        | 0x0b -> "WSYS_CONFIG" | 0x0d -> "REG_ACCESS" | 0x0e -> "CHIP_CONFIG" | 0x0f -> "POWER_CTRL"
        | 0x24 -> "SNIFFER" | 0x27 -> "ROC" | _ -> "UNI_0x" + c.ToString("x2")
    let legacyName (c: int) =
        match c with
        | 0x01 -> "TARGET_ADDRESS_LEN_REQ" | 0x02 -> "FW_START_REQ" | 0x03 -> "INIT_ACCESS_REG"
        | 0x04 -> "NIC_POWER_CTRL" | 0x05 -> "PATCH_START_REQ" | 0x07 -> "PATCH_FINISH_REQ"
        | 0x10 -> "PATCH_SEM_CONTROL" | 0xee -> "FW_SCATTER" | 0xef -> "RESTART_DL_REQ"
        | _ -> "CMD_0x" + c.ToString("x2")

    /// Parse a command packet from the MCU ring.  Error = reason.
    let parse (pkt: byte[]) : Result<McuCmd, string> =
        if pkt.Length < 48 then Error ($"short MCU packet ({pkt.Length} bytes)")
        else
            let txd0 = Le.u32 pkt 0
            let txd1 = Le.u32 pkt 4
            let bytes = int (txd0 &&& 0xFFFFu)
            let pktFmt = (txd0 >>> 23) &&& 3u
            let qIdx = (txd0 >>> 25) &&& 0x7Fu
            let hdrFmt = (txd1 >>> 16) &&& 3u
            if pktFmt <> 2u then Error ($"TXD0.PKT_FMT={pktFmt} (expected CMD)")
            elif qIdx <> 0x20u then Error ($"TXD0.Q_IDX=0x{qIdx:x} (expected MCU port RX Q0 0x20)")
            elif hdrFmt <> 1u then Error ($"TXD1.HDR_FORMAT={hdrFmt} (expected CMD)")
            elif bytes <> pkt.Length then Error ($"TXD0.TX_BYTES={bytes} but packet is {pkt.Length} bytes")
            else
                let option = int pkt.[43]
                let uni = option &&& 2 <> 0
                let pktType = int pkt.[37]
                if pktType <> 0xa0 then Error ($"pkt_type=0x{pktType:x2} (expected 0xa0)")
                elif uni then
                    let len = int (Le.u16 pkt 32)
                    if len + 32 <> pkt.Length then Error ($"uni len={len} vs packet {pkt.Length}")
                    else
                        Ok { Uni = true; Cid = int (Le.u16 pkt 34); ExtCid = 0; SetQuery = 0; Seq = int pkt.[39]
                             S2d = int pkt.[42]; Option = option; Payload = Le.sub pkt uniHdr (pkt.Length - uniHdr) }
                else
                    if pkt.Length < legacyHdr then Error "short legacy MCU packet"
                    else
                        let len = int (Le.u16 pkt 32)
                        let pq = int (Le.u16 pkt 34)
                        if len + 32 <> pkt.Length then Error ($"len={len} vs packet {pkt.Length}")
                        elif pq <> 0x8000 then Error ($"pq_id=0x{pq:x4} (expected MCU_PQ_ID(MCU, RX_Q0)=0x8000)")
                        else
                            Ok { Uni = false; Cid = int pkt.[36]; ExtCid = int pkt.[41]; SetQuery = int pkt.[38]
                                 Seq = int pkt.[39]; S2d = int pkt.[42]; Option = 0
                                 Payload = Le.sub pkt legacyHdr (pkt.Length - legacyHdr) }

    let name (c: McuCmd) =
        if c.Uni then "UNI " + uniName c.Cid
        elif c.Cid = CMD_EXT_CID then "EXT " + extName c.ExtCid
        elif c.SetQuery = 3 then legacyName c.Cid
        else "CE " + ceName c.Cid

    /// Build an event packet (RXD + MCU event header + payload).
    let event (eid: int) (seq: int) (extEid: int) (option: int) (payload: byte[]) : byte[] =
        let total = evHdr + payload.Length
        let b = Array.zeroCreate<byte> total
        Le.w32 b 0 ((uint32 total &&& 0xFFFFu) ||| (pktTypeRxEvent <<< 27))
        Le.w16 b 24 (uint32 (total - 24))
        Le.w16 b 26 0xa000u
        b.[28] <- byte eid
        b.[29] <- byte seq
        b.[30] <- byte option
        b.[32] <- byte extEid
        b.[35] <- 0uy   // s2d_index: N9 -> host
        Buffer.BlockCopy(payload, 0, b, evHdr, payload.Length)
        b

    /// Unified command result: {cid u8, pad[3], status le32}.
    let uniResult (cmd: McuCmd) (status: int) =
        let p = Array.zeroCreate<byte> 8
        p.[0] <- byte cmd.Cid
        Le.w32 p 4 (uint32 status)
        event UNI_EV_RESULT cmd.Seq 0 0 p

    /// TLV iteration over {tag u16, len u16, ...} lists (len includes the 4-byte header).
    let tlvs (b: byte[]) (start: int) : (int * int * int) list =
        let mutable o = start
        let acc = Collections.Generic.List<int * int * int>()
        let mutable go = true
        while go && o + 4 <= b.Length do
            let tag = int (Le.u16 b o)
            let len = int (Le.u16 b (o + 2))
            if len < 4 || o + len > b.Length then go <- false
            else
                acc.Add((tag, o, len))
                o <- o + len
        List.ofSeq acc
