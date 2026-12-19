// Host netdev double: delete when netdev.fs is portable to the host layer.
[<AutoOpen>]
module HostNetdev

let ndOffFlags = 0
let ndOffAux = 4
let ndOffHdrs = 12
let ndOffHash = 16
let ndHeadroom = 32
let ndBufBytes = 2080
let ndTsoBufBytes = 65568
let ndfTxIpCsum = 1
let ndfTxL4Csum = 2
let ndfTxTso = 4
let ndfRxIpOk = 1
let ndfRxL4Ok = 2
let ndfRxIpBad = 4
let ndfRxL4Bad = 8
let ndfRxHash = 32
let ndfMsg = 0x100
let ndCapTxIpCsum = 1
let ndCapTxL4Csum = 2
let ndCapTso4 = 8
let ndCapRxCsum = 32
let ndCapRss = 512
let ndKindIgc = 2
let ndMsgRegister = 1
let ndMsgLink = 2
let ndMsgStats = 3
let ndCtlMcAdd = 1
let ndCtlPromisc = 2
let ndCtlMtu = 3
let ndCtlStats = 4
let ndCtlFeatures = 6
let ndBufAlloc () = bufAlloc ndBufBytes
let ndFrameK h = kAdd (bufK h) (ndHeadroom * 1<bytes>)
let ndLen h = bufLen h
let ndSetLen h n = bufSetLen h n
let ndFlags h = bufRd32 h ndOffFlags
let ndSetFlags h v = bufWr32 h ndOffFlags v
let ndAux h = bufRd32 h ndOffAux
let ndSetAux h v = bufWr32 h ndOffAux v
let ndL3Off h = bufRd32 h ndOffHdrs &&& 255
let ndL4Off h = (bufRd32 h ndOffHdrs >>> 8) &&& 255
let ndSetHdrs h l3 l4 = bufWr32 h ndOffHdrs (l3 ||| (l4 <<< 8))
let mutable ndRegRing = 0
let ndInit () = ndRegRing <- ringCreate 16
let private message kind size =
    let h = ndBufAlloc ()
    ndSetFlags h ndfMsg
    ndSetAux h kind
    ndSetLen h size
    h
let private emit ring h =
    let ok = ringSendBuf ring h
    if ok = 0 then bufRelease h
    ok
let ndDrvRegisterQ kind caps mtu bdf macLo macHi tx rx ctl evt queues =
    ringSetReader tx
    let stack = ringReaderSerial ndRegRing
    ringSetReaderSerial rx stack
    ringSetReaderSerial evt stack
    let h = message ndMsgRegister 64
    let k = ndFrameK h
    [| kind; caps; mtu; bdf; macLo; macHi |] |> Array.iteri (fun i v -> kWr32 k (i * 4 * 1<bytes>) v)
    [| tx; rx; ctl; evt |] |> Array.iteri (fun i v -> kWr64 k ((24 + i * 8) * 1<bytes>) (int64 v))
    kWr32 k 56<bytes> queues
    emit ndRegRing h
let ndDrvLink evt up mbps =
    let h = message ndMsgLink 8
    let k = ndFrameK h
    kWr32 k 0<bytes> up; kWr32 k 4<bytes> mbps
    emit evt h
let ndDrvStatsX evt rx tx rxd txd irqs lost tso hashed csum features =
    let h = message ndMsgStats 40
    let k = ndFrameK h
    [| rx; tx; rxd; txd; irqs; lost; tso; hashed; csum; features |]
    |> Array.iteri (fun i v -> kWr32 k (i * 4 * 1<bytes>) v)
    emit evt h
let ndDrvDeliver rx h = emit rx h
