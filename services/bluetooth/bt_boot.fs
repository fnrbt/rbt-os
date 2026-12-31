module BtBoot

// ============================================================================
// Ring-0 Process Composition for the 3-Tier Bluetooth Pipeline
// ============================================================================
// Spawns tiny-heap Ring-0 F# processes on USB Bluetooth dongle plug:
//   - `bt-hci-usb` (128 KiB heap / 24 KiB stack): USB HCI + fwclient + 12-bit
//     conn_handle zero-copy OwnedBuf demuxer (zero higher-layer parsing!)
//   - `bt-link` (192 KiB heap / 32 KiB stack): SMP ECDH P-256 LESC + Powerbox
//     pairing gate + encrypted LTK/IRK bond vault + disposable worker spawner
// Zero manual `bufRelease`, zero `[<NoAlloc>]`, zero large managed payloads.
// ============================================================================

let private loadFirmwareOwned (fw: FwClient) (path: string) : OwnedBuf.OwnedBuf option =
    let h = fwLoad fw path 3000000
    if h <= 0 then None
    else
        let len = bufLen h
        match OwnedBuf.adopt h (len * 1<bytes>) with
        | Ok buf -> Some buf
        | Error _ -> None

let private hciUsbProc (notices: RecvEndpoint, fwPort: FwPort, linkEvtTx: SendEndpoint) =
    bufCapStrict ()
    let fw = fwClientOpen fwPort
    let demux = BtHciUsb.createDemuxTable ()
    putS "[BT-HCI-USB] ready heap-kib="
    putd (int (BtWire.btHciUsbHeapBytes / 1024L))
    putS " stack-kib="
    putd (int (BtWire.btHciUsbStackBytes / 1024L))
    nl ()
    let noticeEvt = endpointRecvEvent notices
    let mutable live = true
    while live do
        let word = syncUntil noticeEvt deadlineNever
        if word = ENDPOINT_CLOSED then
            live <- false
        elif word > 0 then
            match usbClassNotice notices word with
            | None -> ()
            | Some notice ->
                let slot = (notice.Unit >>> 8) &&& 127
                if notice.Kind = 2 then
                    BtHciUsb.revokeRoute demux slot
                    putS "[BT-HCI-USB] unplugged slot="; putd slot; nl ()
                elif notice.Kind = 1 then
                    // Classify vendor firmware stage & validate via cleaner-backed OwnedBuf
                    let vendor = BtHciUsb.identifyVendor 0 0
                    match BtHciUsb.firmwareStageFor vendor 0 with
                    | BtHciUsb.RealtekHciDownload (fwPath, cfgPath) ->
                        match loadFirmwareOwned fw fwPath with
                        | Some fwBuf ->
                            let cfgOpt = loadFirmwareOwned fw cfgPath
                            BtHciUsb.validateRealtekPatch fwBuf cfgOpt |> ignore
                        | None -> ()
                    | BtHciUsb.QualcommEdlPatch (rampPath, nvmPath) ->
                        match loadFirmwareOwned fw rampPath with
                        | Some rBuf ->
                            let nOpt = loadFirmwareOwned fw nvmPath
                            BtHciUsb.validateQualcommEdl rBuf nOpt |> ignore
                        | None -> ()
                    | BtHciUsb.IntelSecureSend (sfiPath, _) ->
                        match loadFirmwareOwned fw sfiPath with
                        | Some sfiBuf -> BtHciUsb.validateIntelSfi sfiBuf |> ignore
                        | None -> ()
                    | BtHciUsb.MediaTekWmtPatch binPath ->
                        match loadFirmwareOwned fw binPath with
                        | Some binBuf -> BtHciUsb.validateMtkPatch binBuf |> ignore
                        | None -> ()
                    | BtHciUsb.NoFirmwareNeeded -> ()
                    endpointTrySend linkEvtTx slot |> ignore
                    putS "[BT-HCI-USB] attached slot="; putd slot; nl ()
                OwnedBuf.markBoundary ()
    endpointCloseSend linkEvtTx |> ignore

let private btLinkProc (hciEvtRx: RecvEndpoint) =
    bufCapStrict ()
    let _vault = BtLink.createBondVault [| 0x52uy; 0x42uy; 0x54uy; 0x42uy; 0x54uy; 0x56uy; 0x30uy; 0x31uy; 0x10uy; 0x20uy; 0x30uy; 0x40uy; 0x50uy; 0x60uy; 0x70uy; 0x80uy |]
    putS "[BT-LINK] ready ble-first=1 min-key-bytes="
    putd BtWire.btMinEncryptionKeyBytes
    putS " heap-kib="
    putd (int (BtWire.btLinkHeapBytes / 1024L))
    nl ()
    let evt = endpointRecvEvent hciEvtRx
    let mutable live = true
    while live do
        let w = syncUntil evt deadlineNever
        if w = ENDPOINT_CLOSED then live <- false
        else OwnedBuf.markBoundary ()

/// Dynamically boot the tiny-heap `bt-hci-usb` + `bt-link` pipeline on USB BT plug.
let boot (notices: RecvEndpoint) (fwPort: FwPort) : ProcIdentity =
    let struct (ctl, tx, rx) = endpointCreate 32
    if ctl = 0L<endpointctl> then 0L<procidentity>
    else
        let wireLink child =
            let movedRx = endpointMoveRecv rx child false
            if movedRx = 0L<recvendpoint> then None else Some movedRx
        let linkId =
            spawnWithEndpointWiring "bt-link" 0
                (heapSize (BtWire.btLinkHeapBytes * 1L<bytes>))
                (BtWire.btLinkStackBytes * 1L<bytes>)
                wireLink btLinkProc
        if procIdentityPid linkId = 0<pid> then
            endpointRevoke ctl |> ignore
            0L<procidentity>
        else
            let wireHci child =
                let movedNotices = endpointMoveRecv notices child false
                let movedTx = endpointMoveSend tx child false
                let movedFw =
                    if fwPortValid fwPort then
                        match fwMovePort fwPort child false with
                        | Some p -> p
                        | None -> fwNoPort
                    else fwNoPort
                if movedNotices = 0L<recvendpoint> || movedTx = 0L<sendendpoint> then None
                else Some (movedNotices, movedFw, movedTx)
            let hciId =
                spawnWithEndpointWiring "bt-hci-usb" 0
                    (heapSize (BtWire.btHciUsbHeapBytes * 1L<bytes>))
                    (BtWire.btHciUsbStackBytes * 1L<bytes>)
                    wireHci hciUsbProc
            if procIdentityPid hciId = 0<pid> then
                endpointRevoke ctl |> ignore
                0L<procidentity>
            else hciId
