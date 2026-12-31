module RingLinkProbe

open UmSection

// Two real ring-3 peers in separate roots over one RingLink. The first round
// trip uses only shared memory; just the sidecar operations and exit trap.
// The client then writes its read-only peer alias and dies, and the server
// must see the disconnect from its own status page.
// A second link is driven by this host at one end: its frozen-buffer snapshots
// must reach a real guest whatever the host does with its own grant.
// A third link checks both snapshot size limits at their boundaries. No guest
// runs there: the host makes the slow-path calls for a bound root itself.

let private codeVa = umUserWindowBase + 0x10000L<userva>
// The private data page directly precedes the ring, so one range can cross both.
let private dataVa = umUserWindowBase + 0x100000L<userva>
let private ringVa = dataVa + 0x1000L<userva>

// Guest offsets from RBX = ringVa.
let private data = -0x1000
let private ownHead = 0
let private ownTail = 64
let private peerHead = 0x1000
let private status = 0x2000
let private tx slot = 0x3000 + slot * 0x1000
let private rx slot = 0x13000 + slot * 0x1000
// Slot fields.
let private ticket = 8
let private payload = 16

let private exitCall = 0x62
let private snapshotBytes = 32
let private lastWord = snapshotBytes - 4
let private errNoTicket = -2
let private errAgain = -11
let private errFault = -14
let private errInvalid = -22
let private errClosed = -32
let private errMessageSize = -90

// Host snapshots cross a page. The receiver has one more private page, just
// below the common one, so that the whole snapshot fits.
let private grantBytes = 4096 + snapshotBytes
let private grantVa = dataVa - 0x1000L<userva>
let private grantData = data - 0x1000
let private messageBytes = 4
let private firstSeed = 0x21436541
let private secondSeed = 0x10325481
// Offsets of the words that carry seed + index: both ends of both pages.
let private markCount = 4
let private mark index =
    match index with
    | 0 -> 0
    | 1 -> 4092
    | 2 -> 4096
    | _ -> grantBytes - 4

// The largest frozen snapshot, received in private pages clear of the others.
// Its marks are the first and last word of each 2 MiB, which one vector holds.
let private bulkVa = umUserWindowBase + 0x1000000L<userva>
let private bulkBytes = int RingLink.maxFrozenSidecar
let private bulkSeed = 0x31547698
let private vectorBytes = 0x200000
let private bulkMarkCount = 2 * (bulkBytes / vectorBytes)
let private bulkMark index = (index / 2) * vectorBytes + (index % 2) * (vectorBytes - 4)

// ---- guest code -------------------------------------------------------------
// Every branch goes backwards, so no fixups are needed. The failure exit is at
// offset 0; EBP holds the current step and becomes the exit status.

type private Code = { Page: KPtr; mutable At: int }

let private emit c (bytes: int[]) =
    for i = 0 to bytes.Length - 1 do kWr8 c.Page ((c.At + i) * 1<bytes>) bytes.[i]
    c.At <- c.At + bytes.Length

let private word c value =
    kWr32 c.Page (c.At * 1<bytes>) value
    c.At <- c.At + 4

let private trap c nr =
    emit c [| 0xB8 |]                   // mov eax, nr
    word c nr
    emit c [| 0x0F; 0x05 |]             // syscall

let private jump c condition target =
    emit c [| 0x0F; condition |]        // jcc rel32
    word c (target - (c.At + 4))

let private whenEqual = 0x84
let private whenNotEqual = 0x85
let private whenNotPositive = 0x8E
let private failExit = 0

let private step c number =
    emit c [| 0xBD |]                   // mov ebp, number
    word c number

let private store c offset value =
    emit c [| 0xC7; 0x83 |]             // mov dword [rbx+offset], value
    word c offset
    word c value

let private compare c offset value =
    emit c [| 0x81; 0xBB |]             // cmp dword [rbx+offset], value
    word c offset
    word c value

let private expect c offset value =
    compare c offset value
    jump c whenNotEqual failExit

let private awaitPeer c head =
    let again = c.At
    emit c [| 0xF3; 0x90 |]             // pause
    expect c status 0
    compare c peerHead head
    jump c whenNotEqual again

let private addressArg c offset =
    emit c [| 0x48; 0x8D; 0xBB |]       // lea rdi, [rbx+offset]
    word c offset

let private ticketArg c slot =
    emit c [| 0x8B; 0xBB |]             // mov edi, [rbx + peer slot ticket]
    word c (rx slot + ticket)

let private expectResult c value =
    emit c [| 0x48; 0x3D |]             // cmp rax, value (sign-extended)
    word c value
    jump c whenNotEqual failExit

let private snapshot c offset =
    addressArg c offset
    emit c [| 0xBE |]                   // mov esi, snapshotBytes
    word c snapshotBytes
    trap c 4

let private expectTicket c =
    emit c [| 0x48; 0x85; 0xC0 |]       // test rax, rax
    jump c whenNotPositive failExit

let private receive c slot offset =
    ticketArg c slot
    emit c [| 0x48; 0x8D; 0xB3 |]       // lea rsi, [rbx+offset]
    word c offset
    trap c 5

let private beginCode page =
    let c = { Page = page; At = 0 }
    emit c [| 0x89; 0xEF |]             // failExit: mov edi, ebp
    trap c exitCall
    emit c [| 0x0F; 0x0B |]             // ud2
    c

let private clientTraps = 4
let private emitClient c =
    step c 1 // request and reply without a trap
    store c (tx 0) 0x51
    store c (tx 0 + 4) 4
    store c (tx 0 + payload) 0x1234
    store c ownHead 1
    awaitPeer c 1
    step c 2
    expect c (rx 0) 0x52
    expect c (rx 0 + payload) 0x1235
    store c ownTail 1
    step c 3 // a writable ring alias is not a snapshot source
    snapshot c (tx 0)
    expectResult c errFault
    step c 4 // nor is a range that starts in private memory and enters the ring
    snapshot c (data + 0x1000 - snapshotBytes / 2)
    expectResult c errFault
    step c 5 // change the source after the snapshot, before publishing it
    store c data 0x11223344
    store c (data + lastWord) 0x55667788
    snapshot c data
    expectTicket c
    emit c [| 0x89; 0x83 |]             // mov [rbx + own slot 1 ticket], eax
    word c (tx 1 + ticket)
    store c data 0
    store c (data + lastWord) 0
    store c (tx 1) 0x53
    store c ownHead 2
    step c 6
    awaitPeer c 2
    store c ownTail 2
    step c 7 // left pending, so closing the link has to release it
    snapshot c data
    expectTicket c
    step c 8 // must fault
    store c (rx 0) 0
    emit c [| 0xE9 |]                   // jmp failExit
    word c (failExit - (c.At + 4))

let private serverTraps = 6
let private emitServer c =
    step c 1
    awaitPeer c 1
    expect c (rx 0) 0x51
    expect c (rx 0 + 4) 4
    expect c (rx 0 + payload) 0x1234
    store c ownTail 1
    store c (tx 0) 0x52
    store c (tx 0 + 4) 4
    store c (tx 0 + payload) 0x1235
    store c ownHead 1
    step c 2
    awaitPeer c 2
    expect c (rx 1) 0x53
    ticketArg c 1
    trap c 6
    expectResult c snapshotBytes
    step c 3 // a rejected destination does not consume the ticket
    receive c 1 (tx 2)
    expectResult c errFault
    step c 4
    receive c 1 data
    expectResult c snapshotBytes
    expect c data 0x11223344
    expect c (data + lastWord) 0x55667788
    step c 5 // replay
    receive c 1 data
    expectResult c errNoTicket
    store c ownTail 2
    store c ownHead 2
    step c 6 // peer death: the status page changes, then the slow path agrees
    let again = c.At
    emit c [| 0xF3; 0x90 |]             // pause
    compare c status 0
    jump c whenEqual again
    ticketArg c 1
    trap c 6
    expectResult c errClosed
    emit c [| 0x31; 0xFF |]             // xor edi, edi
    trap c exitCall
    emit c [| 0x0F; 0x0B |]             // ud2

// The peer of a host-driven end. It takes two snapshots and acknowledges each
// with an empty message; the third is still pending when the host disconnects.
let private receiverTraps = 4
let private emitReceiver c =
    let take slot seed =
        // The head must be exactly this: a refused send publishes nothing.
        awaitPeer c (slot + 1)
        expect c (rx slot) (0x61 + slot)
        expect c (rx slot + 4) messageBytes
        expect c (rx slot + payload) (0x61 + slot)
        receive c slot grantData
        expectResult c grantBytes
        for i = 0 to markCount - 1 do expect c (grantData + mark i) (seed + i)
        store c ownTail (slot + 1)
        store c (tx slot) (0x71 + slot)
        store c ownHead (slot + 1)
    step c 1
    take 0 firstSeed
    step c 2
    take 1 secondSeed
    step c 3
    store c grantData 0
    let again = c.At
    emit c [| 0xF3; 0x90 |]             // pause
    compare c status 0
    jump c whenEqual again
    step c 4 // the message was published, but its snapshot is gone
    expect c peerHead 3
    expect c (rx 2) 0x63
    receive c 2 grantData
    expectResult c errClosed
    expect c grantData 0
    emit c [| 0x31; 0xFF |]             // xor edi, edi
    trap c exitCall
    emit c [| 0x0F; 0x0B |]             // ud2

// ---- host -------------------------------------------------------------------

let private running = -1
let private faulted = 256
let private pageFaultExit = faulted + 14

type private Peer =
    { Link: RingLink.End; Root: KPtr; State: KPtr; Ready: bool
      mutable Open: bool; mutable Traps: int; mutable Exit: int
      mutable FaultVa: int64; mutable FaultError: int64 }

// The root owns the frame once it is mapped.
let private ownedPage root va flags =
    let page = umTryNewPage ()
    if page = kptrNull then kptrNull
    elif umTryMapUserPage root va (paddrOfKva page) flags then page
    else
        pageFreeK page
        kptrNull

let private closeLink peer =
    if peer.Open then
        peer.Open <- false
        RingLink.close peer.Link

// One bounded turn. Interrupts stay off from arming the one-shot until IRET,
// and until the shared gate state has been copied out again.
let private runSlice (gate: Ring3Gate) peer =
    ring3BeforeDispatch peer.State
    let enabled = irqSaveDisable ()
    ring3EnterPrepared gate peer.State
    procTimerArm (usToCycles 500L<us>)
    let reason = ring3Dispatch gate
    procTimerStop ()
    ring3AfterDispatch gate peer.State
    let vector = int (kRd64 gate.Ring3State 1232<bytes>)
    let faultVa = kRd64 gate.Ring3State 1248<bytes>
    let faultError = kRd64 gate.Ring3State 1256<bytes>
    irqRestore enabled
    if reason = 1 then
        let nr = kRd64 peer.State 0<bytes>
        let arg = kRd64 peer.State 40<bytes>
        peer.Traps <- peer.Traps + 1
        if nr = int64 exitCall then peer.Exit <- int (arg &&& 0xFFL)
        elif nr >= 4L && nr <= 6L then
            kWr64 peer.State 0<bytes> (RingLink.call peer.Link nr arg (kRd64 peer.State 32<bytes>))
        else peer.Exit <- 254
    elif reason = 3 then
        peer.Exit <- faulted + vector
        peer.FaultVa <- faultVa
        peer.FaultError <- faultError
    elif reason <> 2 then peer.Exit <- 255
    // A dead peer disconnects at once; its root is freed later.
    if peer.Exit <> running then closeLink peer

let private report name peer =
    putS name; putd peer.Exit
    putS " traps="; putd peer.Traps

// ---- host-driven end ----------------------------------------------------------

let private makeMarkedGrant bytes count (markAt: int -> int) seed : FrozenBuf =
    let h = bufAllocPrivate (bytes * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        bufSetLen h bytes
        for i = 0 to count - 1 do
            let p = bufAtPtr h (markAt i) 4
            if p <> kptrNull then kWr32 p 0<bytes> (seed + i)
        let grant = bufFreeze h
        if grant = noFrozenBuf then bufRelease h
        grant

let private makeGrant seed = makeMarkedGrant grantBytes markCount mark seed

// This process still holds the grant, with its contents intact.
let private holds (grant: FrozenBuf) seed =
    let mutable ok = bufFrozenLength grant = grantBytes
    for i = 0 to markCount - 1 do
        if bufFrozenRd8 grant (mark i * 1<bytes>) <> ((seed + i) &&& 255) then ok <- false
    ok

let private offer host tag (grant: FrozenBuf) : int =
    let message : byte[] = Array.zeroCreate messageBytes
    message.[0] <- byte tag
    RingLink.trySendFrozen host (uint32 tag) message grant

// Run the guest until its next message, which must be this acknowledgement.
let private awaitAck gate host peer tag =
    let mutable turns = 0
    let mutable waiting = true
    let mutable ok = false
    while waiting && turns < 64 && peer.Exit = running do
        runSlice gate peer
        turns <- turns + 1
        match RingLink.tryRecv host with
        | Ok None -> ()
        | Ok (Some (got, data)) ->
            ok <- got = uint32 tag && data.Length = 0
            waiting <- false
        | Error _ -> waiting <- false
    ok

// 0, or the number of the first check that failed. The caller releases grant.
// The guest runs only inside awaitAck, so what is pending here is certain.
let private reuseGrant gate host peer (grant: FrozenBuf) =
    // Refused while the first snapshot is pending; the grant is not consumed.
    if offer host 0x62 grant <> errAgain || not (holds grant secondSeed) then 3
    elif not (awaitAck gate host peer 0x71) then 4
    // The same grant is accepted once the first has been delivered.
    elif offer host 0x62 grant <> messageBytes || not (holds grant secondSeed) then 5
    elif not (awaitAck gate host peer 0x72) then 6
    // Disconnect (operation 3) with a snapshot pending.
    elif offer host 0x63 grant <> messageBytes then 7
    elif RingLink.call host 3L 0L 0L <> 0L || not (holds grant secondSeed) then 8
    elif offer host 0x64 grant <> errClosed || not (holds grant secondSeed) then 9
    else 0

let private exerciseHost gate host peer =
    let first = makeGrant firstSeed
    let sent = offer host 0x61 first
    let kept = holds first firstSeed
    // Released before the guest has run at all.
    bufFrozenRelease first
    if sent <> messageBytes || not kept then 1
    elif bufFrozenLength first <> -1 then 2
    else
        // Allocated only now, so it may reuse the pages of the first grant.
        let second = makeGrant secondSeed
        let failed = reuseGrant gate host peer second
        bufFrozenRelease second
        if failed <> 0 then failed
        elif bufFrozenLength second <> -1 then 10
        else
            let mutable turns = 0
            while turns < 64 && peer.Exit = running do
                runSlice gate peer
                turns <- turns + 1
            0

// ---- snapshot limits ----------------------------------------------------------
// Each check returns 0, or the number of the first step that failed.

// The refused grant must leave nothing behind: the next snapshot has ticket 1.
let private offerBulk host =
    let over = makeMarkedGrant (bulkBytes + 1) 0 bulkMark 0
    let made = bufFrozenLength over = bulkBytes + 1
    let refused = offer host 0x65 over
    bufFrozenRelease over
    if not made then 1
    elif refused <> errMessageSize then 2
    else
        let full = makeMarkedGrant bulkBytes bulkMarkCount bulkMark bulkSeed
        let sent = offer host 0x66 full
        let second = offer host 0x67 full
        bufFrozenRelease full
        if sent <> messageBytes then 3
        elif second <> errAgain then 4
        else 0

let private receiveBulk right (frames: KPtr[]) =
    let call op arg arg2 = RingLink.call right op arg arg2
    if call 6L 1L 0L <> int64 bulkBytes then 11
    // One page too far: refused as a whole, and the ticket stays valid.
    elif call 5L 1L (int64 bulkVa + 4096L) <> int64 errFault then 12
    elif call 5L 1L (int64 bulkVa) <> int64 bulkBytes then 13
    elif call 5L 1L (int64 bulkVa) <> int64 errNoTicket then 14
    else
        let mutable ok = true
        for i = 0 to bulkMarkCount - 1 do
            let at = bulkMark i
            if kRd32 frames.[at / 4096] ((at % 4096) * 1<bytes>) <> bulkSeed + i then ok <- false
        if ok then 0 else 15

// The same memory as a source: a guest keeps the smaller limit.
let private createFromUser host right =
    let limit = RingLink.maxUserSidecar
    let create va length = RingLink.call right 4L va length
    if create (int64 bulkVa) (limit + 1L) <> int64 errInvalid then 21
    elif create (int64 bulkVa) (int64 bulkBytes) <> int64 errInvalid then 22
    // Fails at its last page, so a nearly complete snapshot has to be undone.
    elif create (int64 bulkVa + int64 bulkBytes - limit + 4096L) limit <> int64 errFault then 23
    else
        let ticket = create (int64 bulkVa) limit
        if ticket <= 0L then 24
        elif create (int64 bulkVa) 1L <> int64 errAgain then 25
        elif RingLink.call host 6L ticket 0L <> limit then 26
        elif RingLink.call right 7L ticket 0L <> 0L then 27
        // Left pending, so closing the link has to release it.
        elif create (int64 bulkVa) limit <= 0L then 28
        else 0

let private exerciseBulk host right root =
    if int64 Render.maxEnvelope <> RingLink.maxFrozenSidecar then 30
    else
        let offered = offerBulk host
        if offered <> 0 then offered
        else
            // Mapped only now, after the grant has been released.
            let frames : KPtr[] = Array.create (bulkBytes / 4096) kptrNull
            let mutable mapped = 0
            let mutable ok = true
            while ok && mapped < frames.Length do
                let frame = ownedPage root (bulkVa + int64 mapped * 4096L * 1L<userva>) (umNx ||| 7L)
                ok <- frame <> kptrNull
                if ok then
                    frames.[mapped] <- frame
                    mapped <- mapped + 1
            if not ok then 31
            elif not (RingLink.bind right root ringVa) then 32
            else
                let received = receiveBulk right frames
                if received <> 0 then received else createFromUser host right

/// Run on the BSP, where the ring-3 gate lives. Every resource is released on
/// every path. True when all guests completed all steps.
let run (gate: Ring3Gate) (createRoot: unit -> KPtr) (freeRoot: KPtr -> int -> unit)
        (initState: KPtr -> PAddr -> UserVa -> int64 -> int64 -> unit) : bool =
    let prepare link emitBody =
        let root = createRoot ()
        let state = umTryNewPage ()
        let code = if root = kptrNull then kptrNull else ownedPage root codeVa 5L
        let priv = if root = kptrNull then kptrNull else ownedPage root dataVa (umNx ||| 7L)
        let ready = state <> kptrNull && code <> kptrNull && priv <> kptrNull && RingLink.bind link root ringVa
        if ready then
            let c = beginCode code
            let entry = codeVa + int64 c.At * 1L<userva>
            emitBody c
            // The guests use no stack; SP only has to be a valid user address.
            initState state (paddrOfKva root) entry (int64 dataVa + 2048L) 0L
            kWr64 state 8<bytes> (int64 ringVa) // RBX
        { Link = link; Root = root; State = state; Ready = ready; Open = true; Traps = 0; Exit = running
          FaultVa = 0L; FaultError = 0L }
    let retire peer =
        closeLink peer
        if peer.Root <> kptrNull then freeRoot peer.Root 4
        if peer.State <> kptrNull then
            fpuReleaseThread peer.State
            pageFreeK peer.State
    let hostSnapshots () =
        match RingLink.create () with
        | None ->
            putS "[RINGLINK] no host link FAIL\n"
            false
        | Some (host, right) ->
            let guest = prepare right emitReceiver
            let ready = guest.Ready && ownedPage guest.Root grantVa (umNx ||| 7L) <> kptrNull
            let failed = if ready then exerciseHost gate host guest else -1
            let ok = failed = 0 && guest.Exit = 0 && guest.Traps = receiverTraps
            RingLink.close host
            retire guest
            if not ok then
                putS "[RINGLINK] host snapshot check="; putd failed
                report " guest exit=" guest
                putS " FAIL\n"
            ok
    let bulkSnapshots () =
        match RingLink.create () with
        | None ->
            putS "[RINGLINK] no bulk link FAIL\n"
            false
        | Some (host, right) ->
            let root = createRoot ()
            let failed = if root = kptrNull then -1 else exerciseBulk host right root
            RingLink.close host
            RingLink.close right
            if root <> kptrNull then freeRoot root 4
            if failed <> 0 then
                putS "[RINGLINK] snapshot limit check="; putd failed
                putS " FAIL\n"
            failed = 0
    let link = if cpuIndex () = 0 then RingLink.create () else None
    match link with
    | None ->
        putS "[RINGLINK] no link FAIL\n"
        false
    | Some (left, right) ->
        let client = prepare left emitClient
        let server = prepare right emitServer
        // No explicit yield: the roots copied the supervisor mappings when they
        // were created. The turn limit bounds this to 64 ms if a guest hangs.
        let mutable turns = 0
        while client.Ready && server.Ready && turns < 64 && (client.Exit = running || server.Exit = running) do
            if client.Exit = running then runSlice gate client
            if server.Exit = running then runSlice gate server
            turns <- turns + 1
        // Exact trap counts show that the messages themselves used none.
        let denied = client.Exit = pageFaultExit && client.FaultError = 7L &&
                     client.FaultVa = int64 ringVa + int64 (rx 0)
        let ok = denied && client.Traps = clientTraps && server.Exit = 0 && server.Traps = serverTraps
        retire client
        retire server
        if not ok then
            report "[RINGLINK] client exit=" client
            putS " va="; putxL client.FaultVa
            putS " error="; putxL client.FaultError
            report " server exit=" server
            putS " turns="; putd turns
            putS " FAIL\n"
        let hostOk = hostSnapshots ()
        let bulkOk = bulkSnapshots ()
        let passed = ok && hostOk && bulkOk
        if passed then putS "[RINGLINK] isolated direct request sidecar fault disconnect PASS\n"
        passed
