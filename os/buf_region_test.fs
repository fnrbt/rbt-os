[<AutoOpen>]
module BufRegionTest

let private check ok what = if not ok then kernelPanic what
let private receive rx = syncUntil (endpointRecvEvent rx) (deadlineInUs 2000000L<us>)
let private send tx word = check (endpointTrySend tx word = 1) "region test send"
let private token rx = receive rx * 1<bufregion>

let private movedRx rx id =
    let v = endpointMoveRecv rx id false
    check (v <> 0L<recvendpoint>) "region test wire receiver"
    v

let private movedTx tx id =
    let v = endpointMoveSend tx id false
    check (v <> 0L<sendendpoint>) "region test wire sender"
    v

let private retired identity =
    let serial = int (int64 identity >>> 32)
    let d = deadlineInUs 2000000L<us>
    while procSerialAlive serial <> 0 && not (deadlinePassed d) do yield_ ()
    check (procSerialAlive serial = 0) "region test retirement"

let private reader (rx, ack, go, rawRoot) =
    let localBuf = bufAlloc 8
    check (localBuf <> 0) "region test read scratch"
    let grant = token rx
    check (grant > 0<bufregion> && not (bufRegionCopyOut grant 0<bytes> localBuf 0<bytes> 4<bytes> > 0<bytes>) &&
           bufRegionTake rx grant && not (bufRegionTake rx grant)) "region test one-shot import"
    check (bufRd32 rawRoot 12 = 0 && bufTake rawRoot = 0 && kIsNull (bufAddrPtr rawRoot)) "region test raw backing denied"
    bufWr32 localBuf 0 99
    check (bufRegionCopyIn grant 4<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes>) "region test write to readonly"
    check (bufRegionCopyOut grant 5<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes> &&
           bufRegionCopyOut grant -1<bytes> localBuf 0<bytes> 1<bytes> = 0<bytes> &&
           bufRegionCopyOut grant 0<bytes> localBuf 2147483647<bytes> 4<bytes> = 0<bytes> &&
           bufRd32 localBuf 0 = 99) "region test read range no side effects"
    check (bufRegionCopyOut grant 4<bytes> localBuf 0<bytes> 4<bytes> = 4<bytes> &&
           bufRd32 localBuf 0 = 1234) "region test bounded read"
    check (not (bufRegionRevoke grant)) "region test issuer only"
    bufRelease localBuf
    send ack 1
    // Deliberately exit holding one accepted and two queued grants.
    check (receive go = 7) "region test reader completion"

let private writer (rx, ack) =
    let localBuf = bufAlloc 8
    check (localBuf <> 0) "region test write scratch"
    let foreign = token rx
    check (not (bufRegionTake rx foreign) && not (bufRegionRelease foreign) &&
           bufRegionCopyOut foreign 0<bytes> localBuf 0<bytes> 1<bytes> = 0<bytes>) "region test foreign grant"
    let grant = token rx
    check (grant > 0<bufregion> && bufRegionTake rx grant &&
           bufRegionCopyOut grant 0<bytes> localBuf 0<bytes> 4<bytes> = 4<bytes> &&
           bufRd32 localBuf 0 = 100) "region test independent RW client"
    bufWr32 localBuf 0 200
    check (bufRegionCopyIn grant 0<bytes> localBuf 0<bytes> 4<bytes> = 4<bytes>) "region test write"
    send ack 1
    let next = token rx
    check (next > 0<bufregion> && bufRegionTake rx next &&
           not (bufRegionTake rx grant) && not (bufRegionRelease grant) &&
           bufRegionCopyIn grant 0<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes>) "region test revoked stale grant"
    check (bufRegionCopyOut next 0<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes> &&
           bufRd32 localBuf 0 = 200 &&
           bufRegionCopyIn next 1<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes> &&
           bufRegionCopyIn next 0<bytes> localBuf 0<bytes> 4<bytes> = 4<bytes>) "region test write-only ranges"
    bufRelease localBuf
    send ack 2

let private issuer (tx, command) =
    let root = bufAllocPrivate 16781312<bytes>
    check (root <> 0 && bufChunks root > 1) "region test scatter backing"
    bufWr32 root 2097148 333
    bufWr32 root 2097152 334
    check (bufRegionSend tx root 2097148<bytes> 8<bytes> bufRegionRead <> 0<bufregion>) "region test issuer grant"
    send tx root
    check (receive command = 1) "region test issuer completion"
    // Deliberately exit without releasing backing or revoking the live grant.

let private spawn name wire ([<HeapEntry>] entry: 'R -> unit) =
    let id = spawnWithEndpointWiring name 0 (heapSize 262144L<bytes>) 65536L<bytes> wire entry
    check (int64 id <> 0L) "region test spawn"
    id

let private twoClients () =
    let root = bufAllocPrivate 32<bytes>
    check (root <> 0) "region test backing"
    bufWr32 root 12 1234
    bufWr32 root 16 44
    bufWr32 root 20 100
    bufWr32 root 24 101
    bufWr32 root 28 45
    let struct (_, aTx, aRx) = endpointCreate 4
    let struct (_, aAck, aResult) = endpointCreate 4
    let struct (_, aFinish, aGo) = endpointCreate 4
    let struct (_, bTx, bRx) = endpointCreate 4
    let struct (_, bAck, bResult) = endpointCreate 4
    let a = spawn "region-read" (fun id -> Some (movedRx aRx id, movedTx aAck id, movedRx aGo id, root)) reader
    let b = spawn "region-write" (fun id -> Some (movedRx bRx id, movedTx bAck id)) writer
    check (bufGiveTo root (int (int64 a >>> 32)) = 0 &&
           bufRegionSend aTx root 32<bytes> 1<bytes> bufRegionRead = 0<bufregion> &&
           bufRegionSend aTx root 1<bytes> 2147483647<bytes> bufRegionRead = 0<bufregion> &&
           bufRegionSend aTx root 0<bytes> 1<bytes> 4<bufrights> = 0<bufregion>) "region test invalid offer"
    let r = bufRegionSend aTx root 8<bytes> 8<bytes> bufRegionRead
    let queued = bufRegionSend aTx root 0<bytes> 1<bytes> bufRegionRead
    let queued2 = bufRegionSend aTx root 1<bytes> 1<bytes> bufRegionRead
    check (r <> 0<bufregion> && queued <> 0<bufregion> && queued2 <> 0<bufregion> && bufRefs root = 4 &&
           bufRegionSend aTx root 0<bytes> 1<bytes> bufRegionRead = 0<bufregion> && bufRefs root = 4) "region test full rollback"
    send bTx (int r)
    let rw = bufRegionSend bTx root 20<bytes> 4<bytes> bufRegionReadWrite
    check (rw <> 0<bufregion> && receive aResult = 1 && receive bResult = 1 &&
           bufRefs root = 5) "region test clients"
    send aFinish 7
    retired a
    check (bufRefs root = 2 && bufRd32 root 12 = 1234 && bufRd32 root 20 = 200 &&
           bufRegionSend aTx root 0<bytes> 1<bytes> bufRegionRead = 0<bufregion> &&
           not (bufRegionRevoke queued) && bufRegionRevoke rw && bufRefs root = 1) "region test recipient reap and revocation"
    let wo = bufRegionSend bTx root 24<bytes> 4<bytes> bufRegionWrite
    check (wo <> 0<bufregion> && wo <> rw && receive bResult = 2) "region test stale reuse and surviving client"
    retired b
    check (bufRefs root = 1 && bufRd32 root 16 = 44 && bufRd32 root 24 = 200 && bufRd32 root 28 = 45) "region test writes confined"
    bufRelease root
    check (bufValid root = 0) "region test released backing"
    endpointCloseRecv aResult |> ignore
    endpointCloseRecv bResult |> ignore

let private issuerDeath () =
    let struct (_, tx, rx) = endpointCreate 4
    let struct (_, command, peerCommand) = endpointCreate 4
    let owner = spawn "region-issuer" (fun id -> Some (movedTx tx id, movedRx peerCommand id)) issuer
    let r = token rx
    let root = receive rx
    let localBuf = bufAlloc 8
    check (localBuf <> 0 && r <> 0<bufregion> && root > 0 && bufRegionTake rx r &&
           bufRegionCopyOut r 0<bytes> localBuf 0<bytes> 8<bytes> = 8<bytes> &&
           bufRd32 localBuf 0 = 333 && bufRd32 localBuf 4 = 334) "region test issuer live scatter read"
    send command 1
    retired owner
    check (bufValid root = 0 && not (bufRegionRelease r) &&
           bufRegionCopyOut r 0<bytes> localBuf 0<bytes> 4<bytes> = 0<bytes>) "region test issuer death"
    endpointCloseRecv rx |> ignore
    bufRelease localBuf

let private regionTest () =
    twoClients ()
    issuerDeath ()
    putS "[BUF-REGION] PASS rights bounds stale revoke full and peer death\n"

let bufRegionTestBoot () =
    let p = spawnProc "buf-region-test" 0 (heapSize 262144L<bytes>) 65536L<bytes> regionTest
    check (int p <> 0) "region test boot"
