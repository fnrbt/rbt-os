module WebNetProbe

let private check ok why =
    if not ok then
        putS "[WEBNET] FAIL "
        putS why
        nl ()
        kernelPanic why

let private payload = 98309
let private pattern channel i = byte ((i * 37 + (i >>> 8) + channel * 71) &&& 255)

let private upload sock channel =
    let b = Array.zeroCreate<byte> 4641
    let mutable sent = 0
    while sent < payload do
        let count = min (payload - sent) (b.Length - 7)
        for i = 0 to count - 1 do b.[i + 7] <- pattern channel (sent + i)
        let mutable at = 0
        while at < count do
            let n = WebNet.send sock b (7 + at) (count - at)
            check (n > 0 && n <= count - at) "upload"
            at <- at + n
        sent <- sent + count

let private receive sock channel =
    let b = Array.zeroCreate<byte> 522
    let mutable seen = 0
    while seen < payload do
        let n = WebNet.recv sock b 4 517
        check (n > 0 && n <= 517 && b.[3] = 0uy && b.[521] = 0uy) "read bounds or early EOF"
        for i = 0 to n - 1 do check (b.[4 + i] = (pattern channel (seen + i) ^^^ 0x5Auy)) "stream bytes"
        seen <- seen + n
    check (seen = payload && WebNet.recv sock b 0 1 = 0) "ordered EOF"
    WebNet.close sock
    check (WebNet.recv sock b 0 1 < 0) "stale socket"

let private worker (app, channel) =
    bufCapStrict ()
    check (WebNet.init app) "open session"
    let h = netMsgAlloc nmFeatures
    check (h > 0 && netSend app h = 1) "denial request"
    let denial = syncUntil (netRecvEvent app) (deadlineInMs 1000L<ms>)
    check (netTake app denial = 1 && netMsgOp denial = nmFeatures && (netMsgOf denial).status < 0L) "NIC control grant leaked"
    bufRelease denial
    if channel < 0 then
        // Exit with a request in flight. Its reply cannot become another
        // session's reply when this worker's slot is reused.
        let q = netMsgAlloc nmDns
        check (q > 0) "query buffer"
        let mutable m = netMsgOf q
        m.len <- int64 (strCopyBytes "unanswered.test" (netData q) 15<bytes>)
        check (netSend app q = 1) "abandoned request"
        syncUntil Never (deadlineInMs 10L<ms>) |> ignore
    else
        check (WebNet.resolve "192.0.2.1" = int 0xC0000201L && WebNet.resolve "1.256.3.4" = 0) "IPv4 order"
        let addr = WebNet.resolve "Browser.Test."
        check (addr = 0x0A000202) "DHCP resolver or compressed alias"
        check (WebNet.resolve "absent.test" = 0 && WebNet.resolve "bad.test" = 0) "negative or malformed answer"
        let a = WebNet.connect addr 31966
        let b = WebNet.connect (WebNet.resolve "host.test") 31966
        check (a > 0 && b > 0 && a <> b) "connect"
        upload a channel
        upload b (channel + 2)
        receive b (channel + 2)
        receive a channel
        putS "[WEBNET] streams complete\n"

let private desktop grant =
    bufCapStrict ()
    let start channel =
        let pid = spawnWithEndpointWiring "web-client" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
            let app = netWebDelegate grant child
            if netEndpointValid app then Some (app, channel) else None) worker
        check (int64 pid <> 0L) "delegate"
        pid
    let wait pid =
        while not (rtProcRetired pid) do syncUntil Never (deadlineInMs 5L<ms>) |> ignore
    let a = start 0
    for _ = 1 to 9 do wait (start -1)
    let b = start 1
    wait a
    wait b
    putS "[WEBNET] factory complete\n"

let main () : int64 =
    let factory = Kernel.network.web
    let pid = spawnWithEndpointWiring "web-desktop" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let grant = netMoveWebFactory factory child false
        if netWebFactoryValid grant then Some grant else None) desktop
    check (int64 pid <> 0L) "factory"
    Kernel.kernelSchedule ()
