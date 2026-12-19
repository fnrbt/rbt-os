[<AutoOpen>]
module HvNetTest

// Opt-in OS application for the isolated Linux vmnet harness. It uses the
// same netstack rings as any other app and checks every byte in both streams.
let private hvNtPort = 1977
let private hvNtBytes = 65536

type private HvNtClient = {
    app: NetEndpoint
    peerIp: int
    txPattern: string
    rxPattern: string
}

let private hvNtSend client op nd ip port sock (n: int) (offset: int) =
    let h = netMsgAlloc op
    if h <= 0 then false
    else
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.ip <- int64 ip
        m.port <- int64 port
        m.sock <- int64 sock
        m.len <- int64 n
        if n > 0 then
            let dst = netData h
            let mutable i = 0
            while i < n do
                kWr8 dst (i * 1<bytes>) (strByteAt client.txPattern ((offset + i) &&& 15))
                i <- i + 1
        if netSend client.app h = 1 then true
        else
            bufRelease h
            false

let private hvNtRecv app (evt: Event) (until: Deadline) =
    let h = syncUntil evt until
    if h > 0 && netTake app h = 1 then h else 0

let private hvNtFindPeer client resp =
    let peer = client.peerIp
    let until = deadlineInMs 45000L<ms>
    let mutable nd = -1
    while nd < 0 && not (deadlinePassed until) do
        if hvNtSend client nmRoute 0 peer 0 0 0 0 then
            let h = hvNtRecv client.app resp (deadlineEarliest until (deadlineInMs 250L<ms>))
            if h > 0 then
                let m = netMsgOf h
                let route = int m.nd
                let onLink = netMsgOp h = nmRoute && m.status = 0L && m.arg = int64 peer
                bufRelease h
                if onLink && hvNtSend client nmStatus route 0 0 0 0 0 then
                    let status = hvNtRecv client.app resp (deadlineEarliest until (deadlineInMs 250L<ms>))
                    if status > 0 then
                        let r = netMsgOf status
                        if netMsgOp status = nmStatus && r.arg2 = int64 ndKindVmNet &&
                           r.ip = int64 (peer - 1) && r.arg = 0L && r.arg3 > 0L then nd <- route
                        bufRelease status
        if nd < 0 then syncUntil Never (deadlineEarliest until (deadlineInMs 100L<ms>)) |> ignore
    nd

let private hvNtConnect client resp =
    let mutable sock = -1
    let mutable tries = 0
    while sock < 0 && tries < 3 do
        if hvNtSend client nmTcpConnect 0 client.peerIp hvNtPort 0 0 0 then
            let h = hvNtRecv client.app resp (deadlineInMs 6500L<ms>)
            if h > 0 then
                let m = netMsgOf h
                if netMsgOp h = nmTcpConnect && m.status = 0L then sock <- int m.sock
                else
                    putS "[HVNET] connect reply peer="; netPutIp client.peerIp
                    putS " op="; putd (netMsgOp h); putS " status="; putd (int m.status); nl ()
                bufRelease h
        tries <- tries + 1
    sock

let private hvNtTransfer id client resp sock =
    let until = deadlineInMs 15000L<ms>
    let mutable sent = 0
    let mutable acked = 0
    let mutable received = 0
    let mutable corrupt = 0
    let mutable closing = false
    let mutable closed = false
    let mutable failed = false
    while not closed && not failed && not (deadlinePassed until) do
        let mutable sending = true
        while sending && sent < hvNtBytes && sent - acked < 8 * tcMss do
            let n = min tcMss (hvNtBytes - sent)
            sending <- hvNtSend client nmTcpSend 0 0 0 sock n sent
            if sending then sent <- sent + n
        if not closing && acked = hvNtBytes && received = hvNtBytes then
            closing <- hvNtSend client nmTcpClose 0 0 0 sock 0 0
        let h = hvNtRecv client.app resp (deadlineEarliest until (deadlineInMs 100L<ms>))
        if h > 0 then
            let m = netMsgOf h
            let op = netMsgOp h
            if int m.sock = sock then
                if op = nmTcpSent then acked <- acked + int m.len
                elif op = nmTcpData then
                    let n = int m.len
                    let src = netData h
                    let mutable i = 0
                    while i < n do
                        if kRd8 src (i * 1<bytes>) <> strByteAt client.rxPattern ((received + i) &&& 15) then
                            corrupt <- corrupt + 1
                        i <- i + 1
                    received <- received + n
                elif op = nmTcpClosed then
                    closed <- closing && m.status = 0L
                    failed <- not closed
            bufRelease h
    if not closed then hvNtSend client nmTcpAbort 0 0 0 sock 0 0 |> ignore
    putS "[HVNET] tcp acked="; putd acked
    putS " received="; putd received
    putS " corrupt="; putd corrupt; putS " vm="; putd id; nl ()
    closed && acked = hvNtBytes && received = hvNtBytes && corrupt = 0

let private hvNtDenied client resp op nd ip port =
    if not (hvNtSend client op nd ip port 0 0 0) then false
    else
        let h = hvNtRecv client.app resp (deadlineInMs 2000L<ms>)
        if h = 0 then false
        else
            let m = netMsgOf h
            let denied = netMsgOp h = op && m.ip = int64 ip && m.nd = -1L && m.status < 0L
            bufRelease h
            denied

let private hvNtDenyOther id client resp nd =
    let other = ndVmHostIp (1 - id) + 1
    hvNtDenied client resp nmRoute nd other 0 &&
    hvNtDenied client resp nmArp nd other 0 &&
    hvNtDenied client resp nmTcpConnect nd other hvNtPort

let private hvNtProc (id, app, tx: SendEndpoint, rx: RecvEndpoint) =
    bufCapStrict ()
    let client =
        { app = app; peerIp = ndVmHostIp id + 1
          txPattern = if id = 0 then "0123456789abcde\n" else "ABCDEF012345678\n"
          rxPattern = if id = 0 then "fedcba987654321\n" else "876543210FEDCBA\n" }
    let resp = netRecvEvent app
    let mutable ok = false
    let mutable phase = "open"
    if netOpen app = 1 then
        let h = hvNtRecv client.app resp (deadlineInMs 2000L<ms>)
        if h > 0 then
            let opened = netMsgOp h = nmOpen
            bufRelease h
            if opened then phase <- "route"
            let nd = if opened then hvNtFindPeer client resp else -1
            if nd >= 0 then
                phase <- "connect"
                let sock = hvNtConnect client resp
                if sock >= 0 then phase <- "rendezvous"
                // Neither stream starts until both TCP connections are live.
                let both =
                    sock >= 0 &&
                    (int64 tx = 0L ||
                     (endpointTrySend tx 1 = 1 && syncUntil (endpointRecvEvent rx) (deadlineInMs 10000L<ms>) = 1))
                if both then phase <- "scope"
                if both && hvNtDenyOther id client resp nd then
                    phase <- "transfer"
                    putS "[HVNET] foreign peer denied vm="; putd id; nl ()
                    if hvNtTransfer id client resp sock && hvNtSend client nmBufCaps 0 0 0 0 0 0 then
                        let audit = hvNtRecv client.app resp (deadlineInMs 2000L<ms>)
                        if audit > 0 then
                            ok <- netMsgOp audit = nmBufCaps && (netMsgOf audit).status = 0L
                            bufRelease audit
    putS (if ok then "[HVNET] PASS vm=" else "[HVNET] FAIL vm=")
    putd id
    if not ok then putS " phase="; putS phase
    nl ()

let hvNetTestBoot vm0 vm1 =
    let key = fwcfgFind "opt/fsc/hv/nettest"
    let count =
        if key = 0 then 0
        else
            fwcfgSel key
            fwcfgByte () - 48
    let spawn id app tx rx =
        let p = spawnWithEndpointWiring "hv-nettest" 0 (heapSize 262144L<bytes>) 0L<bytes> (fun child ->
            let a = netMoveEndpoint app child false
            let fromMe = if int64 tx = 0L then tx else endpointMoveSend tx child false
            let toMe = if int64 rx = 0L then rx else endpointMoveRecv rx child false
            if not (netEndpointValid a) || (int64 tx <> 0L && (int64 fromMe = 0L || int64 toMe = 0L)) then None
            else Some (id, a, fromMe, toMe)) hvNtProc
        if int64 p = 0L then kernelPanic "hv network test wiring"
    if count = 1 then
        netCloseEndpoint vm1
        spawn 0 vm0 0L<sendendpoint> 0L<recvendpoint>
    elif count = 2 then
        let struct (_, tx0, rx1) = endpointCreate 4
        let struct (_, tx1, rx0) = endpointCreate 4
        if int64 tx0 = 0L || int64 tx1 = 0L then kernelPanic "hv network test rendezvous"
        spawn 0 vm0 tx0 rx0
        spawn 1 vm1 tx1 rx1
    else
        netCloseEndpoint vm0
        netCloseEndpoint vm1
