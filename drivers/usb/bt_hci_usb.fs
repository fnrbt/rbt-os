module BtHciUsb

// ============================================================================
// Tier 1: `bt-hci-usb` — Zero-Copy OwnedBuf USB HCI Transport & Vendor FW Loader
// ============================================================================
// Architectural laws enforced here:
//   - Tiny private Cheney copying heap (128 KiB heap / 24 KiB stack).
//   - ZERO higher-layer protocol parsing (no L2CAP, SMP, ATT/GATT, HID, SDP,
//     AVDTP, or HFP parsing ever runs in bt-hci-usb!).
//   - Vendor firmware loaders via `fwclient` into cleaner-backed `OwnedBuf`
//     (automatically released on GC/boundary with 0 manual `bufRelease`!):
//       * Intel AX200 (`8087:0029`) & AX211 (`8087:0033`)
//       * MediaTek MT7922 (`13d3:3584` / `0e8d:0608`)
//       * Realtek RTL8822BE/CE (`0bda:b00b` — evans!)
//       * Qualcomm QCA6390/WCN6855 (`0489:e0cc` — EliteBook 845 G8!)
//   - Zero-copy 12-bit `conn_handle` ACL/ISO demuxer:
//       * RX: inspects ONLY 4-byte HCI header (`conn_handle = rd16 0 &&& 0x0FFF`)
//         and routes the exact same `OwnedBuf` to the bound profile worker's
//         scoped `BtAclPipe` / `BtIsoPipe` (dropping unbound or unencrypted
//         packets on `EncryptedOnly` routes!).
//       * TX: stamps the AUTHORITATIVE 12-bit `conn_handle` into bytes 0..1 of
//         the worker's `+4 B` headroom `OwnedBuf` so a compromised worker can
//         NEVER spoof another device's `conn_handle`!
// ============================================================================

type BtVendor =
    | IntelAx200
    | IntelAx211
    | MediaTekMt7922
    | RealtekRtl8822   // 0bda:b00b (evans)
    | QualcommQca      // 0489:e0cc (EliteBook 845 G8)
    | GenericHciUsb

type BtFwStage =
    | IntelSecureSend of sfiPath: string * ddcPath: string
    | MediaTekWmtPatch of binPath: string
    | RealtekHciDownload of fwPath: string * cfgPath: string
    | QualcommEdlPatch of rampatchPath: string * nvmPath: string
    | NoFirmwareNeeded

type BtFwError =
    | FwLoadFailed of path: string
    | FwBadHeader of vendor: string * detail: string
    | FwBadFragment of index: int
    | FwUnsupportedDevice of vid: int * pid: int

type BtFwPlan = {
    Vendor: BtVendor
    Stage: BtFwStage
    TotalBytes: int
    ChunkSize: int
    ChunkCount: int
}

/// Identify target BT USB controller from (VID, PID).
let identifyVendor (vid: int) (pid: int) : BtVendor =
    if vid = 0x8087 && pid = 0x0029 then IntelAx200
    elif vid = 0x8087 && pid = 0x0033 then IntelAx211
    elif (vid = 0x13D3 && pid = 0x3584) || (vid = 0x0E8D && pid = 0x0608) then MediaTekMt7922
    elif vid = 0x0BDA && (pid = 0xB00B || pid = 0xC123 || pid = 0x8822) then RealtekRtl8822
    elif (vid = 0x0489 && pid = 0xE0CC) || (vid = 0x0CF3 && pid = 0xE300) then QualcommQca
    else GenericHciUsb

let firmwareStageFor (vendor: BtVendor) (romVer: int) : BtFwStage =
    match vendor with
    | IntelAx200 -> IntelSecureSend ("intel/ibt-20-1-3.sfi", "intel/ibt-20-1-3.ddc")
    | IntelAx211 -> IntelSecureSend ("intel/ibt-0040-0041.sfi", "intel/ibt-0040-0041.ddc")
    | MediaTekMt7922 -> MediaTekWmtPatch "mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin"
    | RealtekRtl8822 -> RealtekHciDownload ("rtl_bt/rtl8822b_fw.bin", "rtl_bt/rtl8822b_config.bin")
    | QualcommQca ->
        if romVer = 0x00130201 then QualcommEdlPatch ("qca/rampatch_usb_00130201.bin", "qca/nvm_usb_00130201.bin")
        else QualcommEdlPatch ("qca/rampatch_usb_00130200.bin", "qca/nvm_usb_00130200.bin")
    | GenericHciUsb -> NoFirmwareNeeded

// ---- Vendor Firmware Header & Fragment Validators (Pure F# over OwnedBuf!) ----

/// Intel AX200/AX211 `.sfi` header validation (RSA + ECDSA header > 964 B).
let validateIntelSfi (fw: OwnedBuf.OwnedBuf) : Result<BtFwPlan, BtFwError> =
    let sz = int (OwnedBuf.length fw)
    if not (OwnedBuf.isAlive fw) || sz <= 964 then
        Error (FwBadHeader ("intel", "sfi too short"))
    else
        let rsaType = OwnedBuf.rd32 fw 0<bytes>
        let ecdsaVer = OwnedBuf.rd32 fw 128<bytes>
        let ecdsaType = OwnedBuf.rd32 fw 132<bytes>
        if rsaType <> 0x00010000 || ecdsaVer <> 6 || ecdsaType <> 0x00020000 then
            Error (FwBadHeader ("intel", "invalid RSA/ECDSA signature header"))
        else
            let chunkSize = 252
            let chunks = (sz - 964 + chunkSize - 1) / chunkSize
            Ok { Vendor = IntelAx211; Stage = firmwareStageFor IntelAx211 0; TotalBytes = sz; ChunkSize = chunkSize; ChunkCount = chunks }

/// MediaTek MT7922 WMT firmware header validation (>= 96 B header + section table).
let validateMtkPatch (fw: OwnedBuf.OwnedBuf) : Result<BtFwPlan, BtFwError> =
    let sz = int (OwnedBuf.length fw)
    if not (OwnedBuf.isAlive fw) || sz < 96 then
        Error (FwBadHeader ("mediatek", "patch too short"))
    else
        let sections = OwnedBuf.rd32 fw 44<bytes>
        if sections <= 0 || sections > (sz - 96) / 64 then
            Error (FwBadHeader ("mediatek", "invalid section count"))
        else
            let chunkSize = 250
            let chunks = (sz - 96 + chunkSize - 1) / chunkSize
            Ok { Vendor = MediaTekMt7922; Stage = firmwareStageFor MediaTekMt7922 0; TotalBytes = sz; ChunkSize = chunkSize; ChunkCount = chunks }

/// Realtek RTL8822BE/CE (`0bda:b00b` — evans!) firmware validator:
/// Checks 8-byte `"Realtech"` magic + project ID table + optional config TLV append,
/// producing 252-byte vendor HCI `0xFC20` fragment count (seq 0..0x7E, bit 7 on final).
let validateRealtekPatch (fw: OwnedBuf.OwnedBuf) (cfgOpt: OwnedBuf.OwnedBuf option) : Result<BtFwPlan, BtFwError> =
    let sz = int (OwnedBuf.length fw)
    if not (OwnedBuf.isAlive fw) || sz < 16 then
        Error (FwBadHeader ("realtek", "fw image too short"))
    else
        // Magic: "Realtech" = 52 65 61 6C 74 65 63 68
        let m0 = OwnedBuf.rd32 fw 0<bytes>
        let m1 = OwnedBuf.rd32 fw 4<bytes>
        if m0 <> 0x6C616552 || m1 <> 0x68636574 then
            Error (FwBadHeader ("realtek", "missing Realtech 8-byte magic"))
        else
            let cfgLen =
                match cfgOpt with
                | Some cfg when OwnedBuf.isAlive cfg ->
                    let cl = int (OwnedBuf.length cfg)
                    // Realtek config TLV magic: 0x8723AB55 (little-endian: 55 AB 23 87)
                    if cl >= 6 && OwnedBuf.rd32 cfg 0<bytes> = 0x8723AB55 then cl else -1
                | _ -> 0
            if cfgLen < 0 then
                Error (FwBadHeader ("realtek", "invalid config TLV signature"))
            else
                let total = sz + cfgLen
                let chunkSize = 252
                let chunks = (total + chunkSize - 1) / chunkSize
                Ok { Vendor = RealtekRtl8822; Stage = firmwareStageFor RealtekRtl8822 0; TotalBytes = total; ChunkSize = chunkSize; ChunkCount = chunks }

/// Build one Realtek vendor HCI 0xFC20 download command directly into `cmdBuf` OwnedBuf.
/// Sequence wraps 0..0x7E; bit 7 (0x80) marks the final fragment.
let buildRealtekDownloadCmd (seqIdx: int) (isLast: bool) (srcSlice: OwnedBuf.OwnedBuf) (cmdBuf: OwnedBuf.OwnedBuf) : Result<int, BtFwError> =
    let payLen = int (OwnedBuf.length srcSlice)
    if payLen <= 0 || payLen > 252 || int (OwnedBuf.length cmdBuf) < 4 + payLen then
        Error (FwBadFragment seqIdx)
    else
        let indexByte = (seqIdx % 0x7F) ||| (if isLast then 0x80 else 0)
        OwnedBuf.wr16 cmdBuf 0<bytes> BtWire.hciOpRtkDownload
        OwnedBuf.wr8 cmdBuf 2<bytes> (1 + payLen)
        OwnedBuf.wr8 cmdBuf 3<bytes> indexByte
        if OwnedBuf.copyBetween cmdBuf 4<bytes> srcSlice 0<bytes> (payLen * 1<bytes>) then
            Ok (4 + payLen)
        else Error (FwBadFragment seqIdx)

/// Qualcomm QCA6390/WCN6855 (`0489:e0cc` — EliteBook 845 G8!) RAMPATCH + NVM validator:
/// Validates 28-byte RAMPATCH header (total length + TLV type=1) and NVM TLV header (type=2),
/// streaming 4096-byte `EDL_PATCH_CMD_REQ` (0x01) Bulk-OUT frames.
let validateQualcommEdl (rampatch: OwnedBuf.OwnedBuf) (nvmOpt: OwnedBuf.OwnedBuf option) : Result<BtFwPlan, BtFwError> =
    let rLen = int (OwnedBuf.length rampatch)
    if not (OwnedBuf.isAlive rampatch) || rLen < 28 then
        Error (FwBadHeader ("qualcomm", "rampatch too short (<28B)"))
    else
        let tlvType = OwnedBuf.rd8 rampatch 0<bytes>
        let tlvDataLen =
            OwnedBuf.rd8 rampatch 1<bytes>
            ||| (OwnedBuf.rd8 rampatch 2<bytes> <<< 8)
            ||| (OwnedBuf.rd8 rampatch 3<bytes> <<< 16)
        if tlvType <> 1 || tlvDataLen <= 0 || 4 + tlvDataLen > rLen then
            Error (FwBadHeader ("qualcomm", "invalid RAMPATCH TLV header"))
        else
            let nvmLen =
                match nvmOpt with
                | Some nvm when OwnedBuf.isAlive nvm ->
                    let nl = int (OwnedBuf.length nvm)
                    let nt = if nl >= 4 then OwnedBuf.rd8 nvm 0<bytes> else 0
                    if nl >= 4 && nt = 2 then nl else -1
                | _ -> 0
            if nvmLen < 0 then
                Error (FwBadHeader ("qualcomm", "invalid NVM TLV header"))
            else
                let total = rLen + nvmLen
                let chunkSize = 4096
                let chunks = (total + chunkSize - 1) / chunkSize
                Ok { Vendor = QualcommQca; Stage = firmwareStageFor QualcommQca 0; TotalBytes = total; ChunkSize = chunkSize; ChunkCount = chunks }

/// Build one Qualcomm EDL_PATCH_CMD_REQ (0x01) Bulk-OUT packet into `outBuf` OwnedBuf.
let buildQualcommEdlPacket (srcSlice: OwnedBuf.OwnedBuf) (outBuf: OwnedBuf.OwnedBuf) : Result<int, BtFwError> =
    let payLen = int (OwnedBuf.length srcSlice)
    if payLen <= 0 || payLen > 4096 || int (OwnedBuf.length outBuf) < 5 + payLen then
        Error (FwBadFragment 0)
    else
        OwnedBuf.wr8 outBuf 0<bytes> 0x01 // EDL_PATCH_CMD_REQ
        OwnedBuf.wr32 outBuf 1<bytes> payLen
        if OwnedBuf.copyBetween outBuf 5<bytes> srcSlice 0<bytes> (payLen * 1<bytes>) then
            Ok (5 + payLen)
        else Error (FwBadFragment 0)

// ---- Zero-Copy 12-Bit conn_handle Demuxer (Zero Higher-Layer Parsing!) -----

type BtRouteState =
    | RouteEncryptedOnly
    | RouteActive
    | RouteRevoked

type BtRouteKind =
    | RouteAcl
    | RouteIso

type BtDemuxError =
    | PacketTooShort
    | UnboundHandle of connHandle: int
    | UnencryptedRejected of connHandle: int
    | RouteClosed of connHandle: int
    | HandleSpoofBlocked of claimed: int * bound: int
    | InvalidPayloadLength of int

type BtHandleRoute = {
    ConnHandle: int
    Kind: BtRouteKind
    mutable State: BtRouteState
    mutable Encrypted: bool
    mutable RxPackets: int64
    mutable TxPackets: int64
    mutable DroppedPackets: int64
    RxSink: OwnedBuf.OwnedBuf -> unit
}

type BtDemuxTable = {
    Routes: BtHandleRoute option[]
    mutable TotalRx: int64
    mutable TotalTx: int64
    mutable TotalDropped: int64
    mutable UnboundDrops: int64
    mutable UnencryptedDrops: int64
}

let createDemuxTable () : BtDemuxTable =
    { Routes = Array.create 32 None
      TotalRx = 0L; TotalTx = 0L; TotalDropped = 0L
      UnboundDrops = 0L; UnencryptedDrops = 0L }

let bindRoute (t: BtDemuxTable) (connHandle: int) (kind: BtRouteKind) (encryptedOnly: bool) (rxSink: OwnedBuf.OwnedBuf -> unit) : bool =
    let h = connHandle &&& 0x0FFF
    if h = 0 then false
    else
        let mutable slot = -1
        let mutable i = 0
        while i < t.Routes.Length do
            match t.Routes.[i] with
            | Some r when r.ConnHandle = h && r.Kind = kind -> slot <- i
            | None when slot < 0 -> slot <- i
            | _ -> ()
            i <- i + 1
        if slot < 0 then false
        else
            t.Routes.[slot] <- Some {
                ConnHandle = h
                Kind = kind
                State = if encryptedOnly then RouteEncryptedOnly else RouteActive
                Encrypted = not encryptedOnly
                RxPackets = 0L; TxPackets = 0L; DroppedPackets = 0L
                RxSink = rxSink
            }
            true

/// Promote a route from EncryptedOnly -> Active ONLY after bt-link confirms
/// HCI Read_Encryption_Key_Size == 16 bytes (blocks KNOB downgrade!).
let markRouteEncrypted (t: BtDemuxTable) (connHandle: int) (keySizeBytes: int) : bool =
    if keySizeBytes < BtWire.btMinEncryptionKeyBytes then false
    else
        let h = connHandle &&& 0x0FFF
        let mutable updated = false
        for i = 0 to t.Routes.Length - 1 do
            match t.Routes.[i] with
            | Some r when r.ConnHandle = h && r.State <> RouteRevoked ->
                r.Encrypted <- true
                r.State <- RouteActive
                updated <- true
            | _ -> ()
        updated

/// O(1) disconnect teardown: revoke every route bound to `connHandle`.
let revokeRoute (t: BtDemuxTable) (connHandle: int) : unit =
    let h = connHandle &&& 0x0FFF
    for i = 0 to t.Routes.Length - 1 do
        match t.Routes.[i] with
        | Some r when r.ConnHandle = h ->
            r.State <- RouteRevoked
            t.Routes.[i] <- None
        | _ -> ()
    OwnedBuf.markBoundary ()

let private findRoute (t: BtDemuxTable) (connHandle: int) (kind: BtRouteKind) : BtHandleRoute option =
    let h = connHandle &&& 0x0FFF
    let mutable found = None
    let mutable i = 0
    while Option.isNone found && i < t.Routes.Length do
        match t.Routes.[i] with
        | Some r when r.ConnHandle = h && r.Kind = kind -> found <- Some r
        | _ -> ()
        i <- i + 1
    found

/// Zero-copy RX demux: inspects ONLY the 4-byte HCI ACL/ISO header and forwards
/// the exact same `OwnedBuf` directly to the bound profile worker's sink!
let demuxRxPacket (t: BtDemuxTable) (kind: BtRouteKind) (pkt: OwnedBuf.OwnedBuf) : Result<int, BtDemuxError> =
    let totalLen = int (OwnedBuf.length pkt)
    if not (OwnedBuf.isAlive pkt) || totalLen < 4 then
        t.TotalDropped <- t.TotalDropped + 1L
        Error PacketTooShort
    else
        let hdr0 = OwnedBuf.rd16 pkt 0<bytes>
        let connHandle = hdr0 &&& 0x0FFF
        let payLen = OwnedBuf.rd16 pkt 2<bytes> &&& (if kind = RouteIso then 0x3FFF else 0xFFFF)
        if 4 + payLen > totalLen then
            t.TotalDropped <- t.TotalDropped + 1L
            Error (InvalidPayloadLength payLen)
        else
            match findRoute t connHandle kind with
            | None ->
                t.UnboundDrops <- t.UnboundDrops + 1L
                t.TotalDropped <- t.TotalDropped + 1L
                Error (UnboundHandle connHandle)
            | Some route ->
                match route.State with
                | RouteRevoked ->
                    route.DroppedPackets <- route.DroppedPackets + 1L
                    t.TotalDropped <- t.TotalDropped + 1L
                    Error (RouteClosed connHandle)
                | RouteEncryptedOnly when not route.Encrypted ->
                    route.DroppedPackets <- route.DroppedPackets + 1L
                    t.UnencryptedDrops <- t.UnencryptedDrops + 1L
                    t.TotalDropped <- t.TotalDropped + 1L
                    Error (UnencryptedRejected connHandle)
                | _ ->
                    // Zero-copy delivery: exact same OwnedBuf delivered to bound worker!
                    route.RxPackets <- route.RxPackets + 1L
                    t.TotalRx <- t.TotalRx + 1L
                    route.RxSink pkt
                    Ok connHandle

/// Zero-copy TX submission: worker writes payload at +4 B headroom inside `pkt`;
/// bt-hci-usb stamps the AUTHORITATIVE bound 12-bit `conn_handle` into bytes 0..3
/// so a worker can NEVER spoof another device's handle!
let stampAndPrepareTx (t: BtDemuxTable) (boundHandle: int) (kind: BtRouteKind) (pkt: OwnedBuf.OwnedBuf) (payloadLen: int) : Result<OwnedBuf.OwnedBuf, BtDemuxError> =
    let h = boundHandle &&& 0x0FFF
    if not (OwnedBuf.isAlive pkt) || payloadLen < 0 || 4 + payloadLen > int (OwnedBuf.length pkt) then
        Error (InvalidPayloadLength payloadLen)
    else
        match findRoute t h kind with
        | None -> Error (UnboundHandle h)
        | Some route when route.State = RouteRevoked -> Error (RouteClosed h)
        | Some route when route.State = RouteEncryptedOnly && not route.Encrypted -> Error (UnencryptedRejected h)
        | Some route ->
            // Overwrite bytes 0..3 authoritatively with boundHandle (PB=0x00 first auto-flushable)
            let stampedHdr = h ||| (if kind = RouteAcl then 0x0000 else 0x0000)
            OwnedBuf.wr16 pkt 0<bytes> stampedHdr
            OwnedBuf.wr16 pkt 2<bytes> payloadLen
            route.TxPackets <- route.TxPackets + 1L
            t.TotalTx <- t.TotalTx + 1L
            Ok pkt
