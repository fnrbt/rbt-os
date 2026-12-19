module IpcBench

[<Literal>]
let private rounds = 64

let private limit () = deadlineInMs 15000L<ms>
let private check ok why = if not ok then kernelPanic why
let private send tx word = check (endpointTrySend tx word = 1) "ipc bench send"
let private receive evt deadline =
    let word = syncUntil evt deadline
    check (word >= 0) "ipc bench receive timed out or closed"
    word

let private payloadByte i = (i * 73 ^^^ (i >>> 3) ^^^ (i >>> 8) ^^^ 0xA5) &&& 0xFF
let private sampleOffset seq = (seq * 991) &&& 4095

let private serve (rx, tx, media) =
    let request = endpointRecvEvent rx
    let scratch = pageAllocK ()
    check (scratch <> kptrNull) "ipc bench reader page"
    check (bufFrozenRd8 media 0<bytes> = -1) "ipc bench ungranted buffer readable"
    send tx (cpuIndex ())

    let d = limit ()
    for seq = 0 to rounds do
        let word = receive request d
        check (word = seq) "ipc bench word sequence"
        send tx word

    let payload copy =
        // The copy preflight must not inherit the preceding grant's bytes.
        kZero scratch pageBytes
        let d = limit ()
        for seq = 0 to rounds do
            check (receive request d = seq) "ipc bench payload sequence"
            if copy then
                let mutable off = 0<bytes>
                while off < pageBytes do
                    check (receive request d = 64 && endpointReadRecord rx (kAdd scratch off) 64<bytes> = 1)
                          "ipc bench copied frame"
                    off <- off + 64<bytes>
            else
                check (bufFrozenTake media) "ipc bench take frozen grant"

            let reply =
                if seq = 0 then
                    // Full CRC on the untimed preflight. The timed grant path
                    // imports, reads one byte and releases without a bulk copy.
                    if not copy then
                        check (bufFrozenCopyOut media 0<bytes> scratch pageBytes) "ipc bench read frozen preflight"
                    Mem.crc32 scratch pageBytes
                else
                    let off = sampleOffset seq * 1<bytes>
                    let sample = if copy then kRd8 scratch off else bufFrozenRd8 media off
                    check (sample >= 0) "ipc bench sample denied"
                    (seq <<< 8) ||| sample
            if not copy then bufFrozenRelease media
            if seq = 0 && not copy then
                check (bufFrozenRd8 media 0<bytes> = -1) "ipc bench released grant readable"
            send tx reply

    payload false
    payload true
    check (receive request (limit ()) = rounds + 1) "ipc bench finish"
    pageFreeK scratch
    endpointCloseRecv rx |> ignore
    endpointCloseSend tx |> ignore

let private timestamp () =
    dmaRmb ()
    let tick = cycles ()
    dmaRmb ()
    tick

let private report mode fromCpu toCpu size (ticks: int64<tsc>) checksum =
    check (ticks >= 0L<tsc>) "ipc bench clock ran backwards"
    putS "[IPC-BENCH] "; putS mode
    putS " from="; putd fromCpu; putS " to="; putd toCpu
    putS " roundtrips="; putd rounds; putS " payload_bytes="; putd (int (size: int<bytes>))
    putS " elapsed_tsc_ticks="; putdU (int64 ticks)
    putS " elapsed_ns="; putdU (int64 (cyclesToNs ticks))
    putS " checksum="; putx32 checksum; nl ()

let private runPair source media expected target =
    // One logical payload in flight. The copied request uses a sequence
    // word and 64 records of (one length word + sixteen data words).
    let struct (requestCtl, tx, rx) = endpointCreate 2048
    let struct (replyCtl, replyTx, replyRx) = endpointCreate 2
    check (requestCtl <> 0L<endpointctl> && replyCtl <> 0L<endpointctl>) "ipc bench endpoint allocation"
    let child =
        spawnWithEndpointWiring "ipc-bench-peer" target (heapSize 262144L<bytes>) 65536L<bytes>
            (fun id ->
                let req = endpointMoveRecv rx id false
                let reply = endpointMoveSend replyTx id false
                if req = 0L<recvendpoint> || reply = 0L<sendendpoint> then None
                else Some (req, reply, media)) serve
    check (child <> 0L<procidentity>) "ipc bench peer spawn"
    let serial = int (int64 child >>> 32)
    let reply = endpointRecvEvent replyRx
    let fromCpu = cpuIndex ()
    let toCpu = receive reply (limit ())
    check (fromCpu = 0 && toCpu = target) "ipc bench CPU placement"

    let ping seq d =
        send tx seq
        let echo = receive reply d
        check (echo = seq) "ipc bench word reply"
        echo

    let d = limit ()
    ping 0 d |> ignore
    let start = timestamp ()
    let mutable wordSum = 0
    for seq = 1 to rounds do wordSum <- wordSum + ping seq d
    let elapsed = timestamp () - start
    report "word" fromCpu toCpu 4<bytes> elapsed wordSum

    let payload copy mode =
        let d = limit ()
        let roundtrip seq =
            if not copy then check (bufFrozenShare media child) "ipc bench issue frozen grant"
            send tx seq
            if copy then
                let mutable off = 0<bytes>
                while off < pageBytes do
                    check (endpointTrySendRecordTo tx serial (kAdd source off) 64<bytes> = 1)
                          "ipc bench send copied frame"
                    off <- off + 64<bytes>
            receive reply d

        let checksum = roundtrip 0
        check (checksum = expected) "ipc bench CRC32 mismatch"
        let start = timestamp ()
        for seq = 1 to rounds do
            check (roundtrip seq = ((seq <<< 8) ||| payloadByte (sampleOffset seq))) "ipc bench payload sample"
        let elapsed = timestamp () - start
        report mode fromCpu toCpu pageBytes elapsed checksum

    payload false "grant"
    payload true "copy"
    send tx (rounds + 1)
    let d = limit ()
    while procSerialAlive serial <> 0 && not (deadlinePassed d) do yield_ ()
    check (procSerialAlive serial = 0 && endpointRevoke replyCtl) "ipc bench peer retirement"

let private run () =
    let source = pageAllocK ()
    let backing = bufAllocPrivate pageBytes
    check (source <> kptrNull && backing <> 0) "ipc bench writer pages"
    for i = 0 to int pageBytes - 1 do kWr8 source (i * 1<bytes>) (payloadByte i)
    let expected = Mem.crc32 source pageBytes
    kCopy (bufAtPtr backing 0 (int pageBytes)) source pageBytes
    let media = bufFreeze backing
    check (media <> noFrozenBuf) "ipc bench freeze"
    runPair source media expected 0
    runPair source media expected 1
    bufFrozenRelease media
    pageFreeK source
    putS "[IPC-BENCH] PASS\n"

let ipcBenchBoot (onlineCpus: int) =
    check (onlineCpus >= 2) "ipc bench requires two online CPUs"
    let pid = spawnProc "ipc-bench" 0 (heapSize 262144L<bytes>) 65536L<bytes> run
    check (int pid <> 0) "ipc bench boot spawn"
