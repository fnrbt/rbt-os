// Scalar IPC endpoints: the shared core (os/ipc_scalar.fs) and its AArch64 adapter (os/arch/arm64/endpoint.fs).
//   dotnet fsi scripts/test_arm64_endpoint.fsx
// The production F# runs here one call at a time on simulated memory (HostMem). The boot harness covers
// system calls, blocking and wakeups.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/ipc_scalar.fs" "../os/arch/arm64/endpoint.fs"

open System
open HostLayer

let mutable checks = 0
let failures = ResizeArray<string>()
let check name want got =
    checks <- checks + 1
    if got <> want then failures.Add(sprintf "%s: expected %A, got %A" name want got)
/// Run one group of checks; a fault in it does not hide the results of the others.
let test name body =
    try body ()
    with error -> failures.Add(sprintf "%s: %s" name (error.ToString()))

// ---- shared core, on a table and rings laid out as on x64 ----

let tableCount = 3
let headOff, tailOff, capOff = 0<bytes>, 4<bytes>, 8<bytes>
let slotOff index = 16<bytes> + index * 4<bytes>
let sender, receiver, stranger = 11, 22, 33
let zeroPage () = kvaOfPaddr (paddrOf (HostMem.allocPhys 4096L))

let setEntry table index generation (tagged: KPtr) =
    kWrPtr table (index * 16<bytes>) tagged
    kWr32 table (index * 16<bytes> + 8<bytes>) generation

/// A four-slot endpoint ring whose control, send and receive tickets are ctl, ctl + 1 and ctl + 2.
let newRing table index generation tailBytes ctl =
    let m = zeroPage ()
    kWr32 m capOff 4
    setEntry table index generation (kAdd m 1<bytes>)
    IpcScalar.initRights (IpcScalar.meta m tailBytes) ctl sender receiver
    m

let testAuthorize (tailBytes: int<bytes>) =
    let name step = sprintf "core, tail %d: %s" (int tailBytes) step
    let table = zeroPage ()
    let m = newRing table 1 7 tailBytes 100
    let beyond = newRing table tableCount 7 tailBytes 200    // a good entry, but past the table's count
    let rb = 0x70001
    let tx, rx = IpcScalar.epIdentity rb 101, IpcScalar.epIdentity rb 102
    check (name "send identity") 0x6500070001L tx
    check (name "receive identity") 0x6600070001L rx

    let meta = IpcScalar.meta m tailBytes
    check (name "metadata address") (kAdd m (32<bytes> + tailBytes)) meta
    let rights = [ IpcScalar.epSend; IpcScalar.epRecv; IpcScalar.epSender; IpcScalar.epReceiver ]
    check (name "initial rights") [ 101; 102; sender; receiver ] [ for right in rights -> kRd32 meta right ]

    let send token serial =
        IpcScalar.authorize table tableCount tailBytes token IpcScalar.epSend IpcScalar.epSender serial
    let recv token serial =
        IpcScalar.authorize table tableCount tailBytes token IpcScalar.epRecv IpcScalar.epReceiver serial
    check (name "sender") m (send tx sender)
    check (name "receiver") m (recv rx receiver)
    for serial in [ 0; -1; receiver; stranger ] do
        check (name (sprintf "send right, serial %d" serial)) kptrNull (send tx serial)
    for serial in [ 0; -1; sender; stranger ] do
        check (name (sprintf "receive right, serial %d" serial)) kptrNull (recv rx serial)
    check (name "receive token used to send") kptrNull (send rx sender)
    check (name "send token used to receive") kptrNull (recv tx receiver)

    let badTokens =
        [ "no token", 0L
          "ticket 0", int64 rb
          "control ticket", IpcScalar.epIdentity rb 100
          "negative ticket", tx ||| Int64.MinValue
          "negative handle", tx ||| 0x80000000L
          "older generation", IpcScalar.epIdentity 0x60001 101
          "newer generation", IpcScalar.epIdentity 0x80001 101
          "bound-ring bit", IpcScalar.epIdentity (rb ||| 0x8000) 101
          "empty entry", IpcScalar.epIdentity 0x70002 101
          "index past the count", IpcScalar.epIdentity 0x70003 201
          "largest index", IpcScalar.epIdentity 0x77FFF 101 ]
    for what, token in badTokens do check (name what) kptrNull (send token sender)
    check (name "same entry inside a larger count") beyond
        (IpcScalar.authorize table (tableCount + 1) tailBytes (IpcScalar.epIdentity 0x70003 201)
            IpcScalar.epSend IpcScalar.epSender sender)

    // Only pointer tag 1 marks an endpoint; tag 2 is a bound ring, whose handles also have bit 15 set.
    for tag in [ 0; 2; 3 ] do
        setEntry table 1 7 (kAdd m (tag * 1<bytes>))
        for token in [ tx; tx ||| 0x8000L ] do
            check (name (sprintf "pointer tag %d, token 0x%x" tag token)) kptrNull (send token sender)
    setEntry table 1 7 (kAdd m 1<bytes>)

    let target token serial expected = IpcScalar.sendTarget table tableCount tailBytes token serial expected
    check (name "target, expected peer") m (target tx sender receiver)
    check (name "target, any peer") m (target tx sender 0)
    for wrong in [ sender; stranger ] do
        check (name (sprintf "target, wrong peer %d" wrong)) kptrNull (target tx sender wrong)
    check (name "target, wrong sender") kptrNull (target tx stranger receiver)
    check (name "target, receive token") kptrNull (target rx receiver receiver)

    // Replacing the generation retires every token for the entry.
    setEntry table 1 8 (kAdd m 1<bytes>)
    check (name "stale token") kptrNull (send tx sender)
    check (name "current token") m (send (IpcScalar.epIdentity 0x80001 101) sender)

let testRing (tailBytes: int<bytes>) =
    let name step = sprintf "core ring, tail %d: %s" (int tailBytes) step
    let m = newRing (zeroPage ()) 0 1 tailBytes 1
    let receive () = IpcScalar.tryReceive m tailBytes
    check (name "empty") -1L (receive ())
    for word in [ -1; Int32.MinValue ] do check (name "negative word") -2 (IpcScalar.trySend m word)
    check (name "still empty") -1L (receive ())
    // Three words per round in four slots, so the rounds start at every slot.
    for round in 0 .. 4 do
        let words = [ 0; round + 1; Int32.MaxValue ]
        for word in words do check (name "send") 1 (IpcScalar.trySend m word)
        let indexes () = kRd32 m headOff, kRd32 m tailOff
        let before = indexes ()
        check (name "full") 0 (IpcScalar.trySend m 99)
        check (name "indexes after a full send") before (indexes ())
        for word in words do check (name "receive") (int64 word) (receive ())
        check (name "empty again") -1L (receive ())

    // A slot with bit 31 set is data, not one of the negative results.
    let slot = slotOff (kRd32 m headOff)
    check (name "send before slot change") 1 (IpcScalar.trySend m 1)
    kWr32 m slot -1
    check (name "all-ones slot") 0xFFFFFFFFL (receive ())

    check (name "send final word") 1 (IpcScalar.trySend m 42)
    kWr32 (IpcScalar.meta m tailBytes) IpcScalar.epSend 0
    check (name "final word") 42L (receive ())
    for _ in 1 .. 2 do check (name "drained") -3L (receive ())

/// A record's attachment: after its length has been read, nothing else is until the grant is taken.
let testAttachment (tailBytes: int<bytes>) start grant =
    let name step = sprintf "attachment, tail %d, slot %d, grant %d: %s" (int tailBytes) start grant step
    let m = newRing (zeroPage ()) 0 1 tailBytes 1
    let meta = IpcScalar.meta m tailBytes
    kWr32 m headOff start
    kWr32 m tailOff start
    for word in [ 4; 111 ] do check (name "send") 1 (IpcScalar.trySend m word)
    let recordEnd = (start + 2) &&& 3
    kWr32 meta IpcScalar.epRecordGrant grant
    kWr32 meta IpcScalar.epRecordEnd (~~~recordEnd)

    let receive () = IpcScalar.tryReceive m tailBytes
    let state () =
        [ kRd32 m headOff; kRd32 m tailOff; kRd32 meta IpcScalar.epRecordGrant; kRd32 meta IpcScalar.epRecordEnd ]
    let headerRead = [ recordEnd; (start + 1) &&& 3; grant; recordEnd ]
    check (name "header") 4L (receive ())
    check (name "state after the header") headerRead (state ())
    for _ in 1 .. 2 do
        check (name "blocked") -2L (receive ())
        check (name "state after a denial") headerRead (state ())
    kWr32 meta IpcScalar.epRecordGrant 0
    check (name "body after the grant is taken") 111L (receive ())
    check (name "empty") -1L (receive ())

// ---- AArch64 adapter: every argument and result is a uint64 ----

let Sender = 1UL
let Receiver = 2UL    // also holds the output right
let OutputLane = 2UL
let Success = 0L
let Denied = -1L
let Invalid = -9L
let Full = -11L
let Empty = -11L
let BadWord = -22L
let Eof = -32L
let maxWord = 0x7FFFFFFFUL

/// Statuses are compared as int64, so an error that is only sign-extended to 32 bits fails.
let status name (want: int64) (got: uint64) = check name want (int64 got)

let init name page = status (name + ": init") 1L (ArmEndpoint.init page)
let newPage name =
    let page = uint64 (HostMem.allocPhys 4096L)
    init name page
    page

let frame = HostMem.allocPhys 4096L    // unmapped pages on both sides
let untouched = 0xA5A5A5A5A5A5A5A5UL
/// Receive into a frame of old data. Only `writes`, as (word index, value), may change.
let receiveWith name want writes page tag token =
    let at index = HostMem.physToKva frame + int64 index * 8L
    for index in 0 .. 511 do HostMem.write (at index) 8 (int64 untouched)
    status name want (ArmEndpoint.receive page tag token (uint64 frame))
    let after = [ for index in 0 .. 511 do
                    let word = uint64 (HostMem.read (at index) 8)
                    if word <> untouched then yield (index, word) ]
    check (name + ", frame") writes after
let receives name page token word = receiveWith name Success [ 1, word; 2, Sender ] page Receiver token
let receiveFails name want page tag token = receiveWith name want [] page tag token
let sends name want page token word = status name want (ArmEndpoint.send page Sender token word)

type Right = Send | Receive | Output
let tx page lane = ArmEndpoint.ticket page Sender lane
let rx page lane = ArmEndpoint.ticket page Receiver lane
/// Every right in a page: what it allows, its holder and its token.
let rightsOf page =
    [ Send, Sender, tx page 0UL
      Send, Sender, tx page 1UL
      Receive, Receiver, rx page 0UL
      Receive, Receiver, rx page 1UL
      Output, Receiver, rx page OutputLane ]

let denied name page right tag token =
    let name = sprintf "%s: %A, tag 0x%x, token 0x%x" name right tag token
    match right with
    | Send ->
        status (name + ", send") Invalid (ArmEndpoint.send page tag token 5UL)
        status (name + ", close") Invalid (ArmEndpoint.close page tag token)
    | Receive -> receiveFails name Invalid page tag token
    | Output -> status name Denied (ArmEndpoint.authorize page tag token)

/// The lane is open and empty, and passes a word. Shows that earlier denials changed nothing.
let laneWorks name page lane =
    let name = sprintf "%s: lane %d" name lane
    receiveFails (name + ", empty") Empty page Receiver (rx page lane)
    sends (name + ", send") Success page (tx page lane) (70UL + lane)
    receives (name + ", receive") page (rx page lane) (70UL + lane)
let pageWorks name page =
    for lane in [ 0UL; 1UL ] do laneWorks name page lane
    status (name + ": output") Success (ArmEndpoint.authorize page Receiver (rx page OutputLane))

let testTickets () =
    let name = "tickets"
    let page = newPage name
    let tokens = [ for _, _, token in rightsOf page -> token ]
    check (name + ": all issued") false (List.contains 0UL tokens)
    check (name + ": all different") tokens.Length (List.distinct tokens).Length
    check (name + ": stable") tokens [ for _, _, token in rightsOf page -> token ]
    let none tag lane = status (sprintf "%s: tag 0x%x, lane 0x%x" name tag lane) 0L (ArmEndpoint.ticket page tag lane)
    none Sender OutputLane
    for lane in [ 3UL; 0x100000000UL; 0x100000002UL; UInt64.MaxValue ] do
        for tag in [ Sender; Receiver ] do none tag lane
    for tag in [ 0UL; 3UL; 0x100000001UL; 0x100000002UL; UInt64.MaxValue ] do
        for lane in 0UL .. 2UL do none tag lane

let testDenials () =
    let name = "denials"
    let page = newPage name
    let rights = rightsOf page
    for right, holder, token in rights do
        for tag in [ 0UL; 3UL - holder; 3UL; holder ||| 0x100000000UL; UInt64.MaxValue ] do
            denied (name + ", wrong holder") page right tag token
        for used in [ Send; Receive; Output ] do
            for tag in [ Sender; Receiver ] do
                // This includes the service trying to send data with its own output right.
                if used <> right then denied (name + ", wrong right") page used tag token
        let changes =
            [ "index", 1UL; "large index", 0x4000UL; "tag bit", 0x8000UL; "generation", 0x10000UL
              "handle sign", 0x80000000UL; "ticket", 0x100000000UL; "ticket sign", 0x8000000000000000UL ]
        for what, bits in changes do denied (sprintf "%s, wrong %s" name what) page right holder (token ^^^ bits)
        for token in [ 0UL; token &&& 0xFFFFFFFFUL; token &&& 0xFFFFFFFF00000000UL; UInt64.MaxValue ] do
            denied (name + ", incomplete token") page right holder token
    pageWorks name page

let testWords () =
    let name = "words"
    let page = newPage name
    let tx, rx = tx page 0UL, rx page 0UL
    for word in [ 0UL; 1UL; maxWord ] do
        sends (sprintf "%s: send 0x%x" name word) Success page tx word
        receives (sprintf "%s: receive 0x%x" name word) page rx word
    for word in [ maxWord + 1UL; 0xFFFFFFFFUL; 0x100000000UL; 0x100000005UL; UInt64.MaxValue ] do
        sends (sprintf "%s: send 0x%x" name word) BadWord page tx word
    receiveFails (name + ": nothing queued") Empty page Receiver rx

let testFifo () =
    let name = "fifo"
    let page = newPage name
    let lanes = [ for lane in [ 0UL; 1UL ] -> lane, tx page lane, rx page lane ]
    // Both lanes stay full together, with different words, while the ring wraps.
    let word (lane: uint64) (n: uint64) = lane * 1000UL + n
    for lane, tx, _ in lanes do
        for n in 0UL .. 2UL do sends (sprintf "%s: lane %d, send %d" name lane n) Success page tx (word lane n)
    for n in 0UL .. 9UL do
        for lane, tx, rx in lanes do
            let name = sprintf "%s: lane %d, word %d" name lane n
            sends (name + ", full") Full page tx 999UL
            receives (name + ", oldest") page rx (word lane n)
            sends (name + ", freed slot") Success page tx (word lane (n + 3UL))
    for lane, _, rx in lanes do
        for n in 10UL .. 12UL do receives (sprintf "%s: lane %d, drain %d" name lane n) page rx (word lane n)
        receiveFails (sprintf "%s: lane %d, empty" name lane) Empty page Receiver rx

/// Close with `pending` words queued: each is delivered once, then EOF once, then the token is stale.
let testClose pending =
    let name = sprintf "close with %d pending" pending
    let page = newPage name
    let sendToken, receiveToken = tx page 0UL, rx page 0UL
    let words = [ for n in 1 .. pending -> if n = pending then maxWord else uint64 n ]
    for word in words do sends (name + ": send") Success page sendToken word
    status (name + ": close") Success (ArmEndpoint.close page Sender sendToken)
    denied (name + ", before the drain") page Send Sender sendToken
    status (name + ": no send ticket") 0L (tx page 0UL)
    check (name + ": receive ticket") receiveToken (rx page 0UL)
    for word in words do
        receives (name + ": pending word") page receiveToken word
        denied (name + ", during the drain") page Send Sender sendToken
    receiveFails (name + ": end") Eof page Receiver receiveToken
    for _ in 1 .. 2 do denied (name + ", after the end") page Receive Receiver receiveToken
    denied (name + ", after the end") page Send Sender sendToken
    status (name + ": no receive ticket") 0L (rx page 0UL)
    laneWorks (name + ", other lane") page 1UL
    status (name + ": output") Success (ArmEndpoint.authorize page Receiver (rx page OutputLane))

let testReinit () =
    let name = "init again"
    let page = newPage name
    // The second time, an endpoint of the old generation has already been retired.
    for closed in [ false; true ] do
        let old = rightsOf page
        for lane in [ 0UL; 1UL ] do sends (name + ": old word") Success page (tx page lane) 666UL
        if closed then
            let receiveToken = rx page 0UL
            status (name + ": old close") Success (ArmEndpoint.close page Sender (tx page 0UL))
            receives (name + ": old final word") page receiveToken 666UL
            receiveFails (name + ": old end") Eof page Receiver receiveToken
        init name page
        for (right, holder, before), (_, _, now) in List.zip old (rightsOf page) do
            let low, high = 0xFFFFFFFFUL, 0xFFFFFFFF00000000UL
            check (name + ": new handle") true (before &&& low <> (now &&& low))
            check (name + ": new ticket") true (before &&& high <> (now &&& high))
            denied (name + ", old token") page right holder before
            denied (name + ", old ticket") page right holder ((before &&& high) ||| (now &&& low))
            denied (name + ", old handle") page right holder ((now &&& high) ||| (before &&& low))
        pageWorks name page

let testTerminate () =
    let start name =
        let page = newPage name
        sends (name + ": send") Success page (tx page 0UL) 9UL
        page, rightsOf page
    let revoked name page rights tag =
        for right, holder, token in rights do
            if holder = tag then denied (name + ", revoked") page right holder token
        for lane in 0UL .. 2UL do status (name + ": no ticket") 0L (ArmEndpoint.ticket page tag lane)

    let name = "terminate sender"
    let page, rights = start name
    status name Success (ArmEndpoint.terminate page Sender)
    revoked name page rights Sender
    status (name + ", repeated") Success (ArmEndpoint.terminate page Sender)
    // As after a close: queued words, then EOF, then a stale token.
    receives (name + ": queued word") page (rx page 0UL) 9UL
    for right, holder, token in rights do
        if right = Receive then
            receiveFails (name + ": end") Eof page holder token
            denied (name + ", after the end") page Receive holder token
        elif right = Output then status (name + ": output remains") Success (ArmEndpoint.authorize page holder token)
    check (name + ": output alone prevents retirement") false (ArmEndpoint.isRetired page)
    status (name + ": service exit") Success (ArmEndpoint.terminate page Receiver)
    check (name + ": both gone") true (ArmEndpoint.isRetired page)
    init name page
    pageWorks name page

    let name = "terminate receiver"
    let page, rights = start name
    status name Success (ArmEndpoint.terminate page Receiver)
    revoked name page rights Receiver
    for right, _, token in rights do
        if right = Send then sends (name + ": peer send") Invalid page token 5UL
    init name page
    pageWorks name page

    let name = "terminate stranger"
    let page = newPage name
    for tag in [ 0UL; 3UL; 0x100000001UL; 0x100000002UL ] do
        status (sprintf "%s 0x%x" name tag) Invalid (ArmEndpoint.terminate page tag)
    pageWorks name page

/// A task blocked on a full ring retries the same call after service death. The retry fails, and
/// neither its pending word nor the already queued words can reach the next service instance.
let testRestart () =
    let name = "restart after service exit"
    let page = uint64 (HostMem.allocPhys 4096L)
    check (name + ": never launched") 0UL (ArmEndpoint.generation page)
    check (name + ": no retirement yet") false (ArmEndpoint.isRetired page)
    init name page
    let old = rightsOf page
    let sendToken = tx page 1UL
    for word in 1UL .. 3UL do sends name Success page sendToken word
    sends (name + ": blocked") Full page sendToken 4UL
    check (name + ": live") false (ArmEndpoint.isRetired page)
    status (name + ": exit") Success (ArmEndpoint.terminate page Receiver)
    sends (name + ": retry") Invalid page sendToken 4UL
    status (name + ": client also exits") Success (ArmEndpoint.terminate page Sender)
    check (name + ": retired") true (ArmEndpoint.isRetired page)
    check (name + ": retained generation") 1UL (ArmEndpoint.generation page)
    init name page
    check (name + ": new generation") 2UL (ArmEndpoint.generation page)
    check (name + ": reissued") false (ArmEndpoint.isRetired page)
    for right, holder, token in old do denied name page right holder token
    pageWorks name page

for tailBytes in [ 32<bytes>; 96<bytes> ] do
    test "core rights" (fun () -> testAuthorize tailBytes)
    test "core ring" (fun () -> testRing tailBytes)
    // A positive grant is a held buffer, a negative one an introduced ring. From slot 3 the record wraps.
    for start in [ 0; 3 ] do
        for grant in [ 55; -0x70001 ] do
            test "core attachment" (fun () -> testAttachment tailBytes start grant)
test "tickets" testTickets
test "denials" testDenials
test "words" testWords
test "fifo" testFifo
for pending in 0 .. 3 do test "close" (fun () -> testClose pending)
test "init again" testReinit
test "terminate" testTerminate
test "restart" testRestart

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures in %d checks" failures.Count checks
    exit 1
printfn "arm64 endpoint: %d checks passed" checks
