/// Native x64 regression probe of os/ipc_scalar.fs: no QEMU, runtime or heap.
/// Prints/returns 1 when every check held, otherwise the negative code of the first failed check.
///
///   "$(tools/build/b path rbtc)" --run --buffer 4096 \
///       os/rbt_prelude.fs os/rc_attrs.fs os/units.fs os/raw.fs os/addr.fs os/ipc_scalar.fs \
///       scripts/rbt_ipc_scalar_probe.fs
module RbtIpcScalarProbe

open IpcScalar

// Workspace: ring table at 0, then the raw ring, the endpoint ring and a holder record.
[<Literal>]
let private WorkBytes = 4096<bytes>
[<Literal>]
let private RawRing = 256<bytes>
[<Literal>]
let private EndpointRing = 512<bytes>
[<Literal>]
let private HolderRec = 768<bytes>
[<Literal>]
let private TailBytes = 32<bytes>
[<Literal>]
let private Slots = 4               // three usable
[<Literal>]
let private Entries = 3

// Handles: generation <<< 16 ||| index, plus 0x8000 for the bound ring.
[<Literal>]
let private RawRb = 0x00070000
[<Literal>]
let private EndpointRb = 0x7FFF0001 // largest generation
[<Literal>]
let private BoundRb = 0x00098002

[<Literal>]
let private Ctl = 0x7FFFFFFD        // so the receive ticket is 0x7fffffff
[<Literal>]
let private SendTicket = 0x7FFFFFFE
[<Literal>]
let private RecvTicket = 0x7FFFFFFF
[<Literal>]
let private Sender = 41
[<Literal>]
let private Receiver = 42

[<Literal>]
let private ChannelKey = -45        // a grant bound to one endpoint
[<Literal>]
let private Gen = 0x40001           // a private buffer's first generation
[<Literal>]
let private TestFlag = 0x400000     // an arbitrary caller bit, clear in Gen and bufFrozenBit

[<NoAlloc>]
let private initRing (m: KPtr) (start: int) : unit =
    kWr32 m ringHeadOff start
    kWr32 m ringTailOff start
    kWr32 m ringCapOff Slots
    kWr32 m ringWaiterOff 0

[<NoAlloc>]
let private setEntry (table: KPtr) (idx: int) (gen: int) (p: KPtr) : unit =
    let e = ringEntryAt table idx
    kWrPtr e 0<bytes> p
    kWr32 e ringEntGen gen

[<NoAlloc>]
let private setup (table: KPtr) : unit =
    let mutable off = 0<bytes>
    while off < WorkBytes do
        kWr64 table off 0L
        off <- off + 8<bytes>
    let raw = kAdd table RawRing
    let ep = kAdd table EndpointRing
    initRing raw 2                  // the third word wraps the head
    initRing ep 0
    initRights (meta ep TailBytes) Ctl Sender Receiver
    setEntry table 0 7 raw
    setEntry table 1 0x7FFF (kAdd ep 1<bytes>)
    setEntry table 2 9 (kAdd raw 2<bytes>)

/// Any 32-bit word survives; full, wrap and empty are distinct. Indices start at 2.
[<NoAlloc>]
let private probeRing (m: KPtr) : int64 =
    kWr32 m (ringHdrBytes + 1 * ringSlotBytes) 77   // the slot that must stay empty
    if ringReadWord m <> -1L then -10L
    elif ringRoom m <> 3 then -11L
    elif ringWriteWord m (-1) <> 1 then -12L
    elif ringWriteWord m 0x80000000 <> 1 then -13L
    elif ringWriteWord m 0x7FFFFFFF <> 1 then -14L
    elif kRd32 m ringHeadOff <> 1 || ringUsedMem m <> 3 || ringRoom m <> 0 then -15L
    elif ringWriteWord m 5 <> 0 then -16L           // full
    elif kRd32 m ringHeadOff <> 1 || ringSlotRead m 1 <> 77 then -17L
    elif ringReadWord m <> 0xFFFFFFFFL then -18L    // a stored -1 is not empty
    elif kRd32 m ringTailOff <> 3 then -19L
    elif ringWriteWord m 5 <> 1 then -20L           // the read made room
    elif ringReadWord m <> 0x80000000L then -21L
    elif kRd32 m ringTailOff <> 0 then -22L         // the tail wrapped
    elif ringReadWord m <> 0x7FFFFFFFL then -23L
    elif ringReadWord m <> 5L then -24L
    elif ringReadWord m <> -1L then -25L
    elif kRd32 m ringTailOff <> 2 || kRd32 m ringHeadOff <> 2 then -26L
    else 1L

/// Tag, generation, bound bit and entry count each decide a lookup.
[<NoAlloc>]
let private probeLookup (table: KPtr) (raw: KPtr) (ep: KPtr) : int64 =
    let p = ringLookup table Entries EndpointRb
    let b = ringLookup table Entries BoundRb
    if ringLookup table Entries RawRb <> raw then -30L
    elif not (ringIsEndpoint p) || ringBase p <> ep then -31L
    elif not (ringIsBound b) || ringBase b <> raw then -32L
    elif not (kIsNull (ringLookup table Entries (EndpointRb - 0x10000))) then -33L  // stale generation
    elif not (kIsNull (ringLookup table Entries (EndpointRb ||| 0x8000))) then -34L
    elif not (kIsNull (ringLookup table Entries (BoundRb - 0x8000))) then -35L
    elif not (kIsNull (ringLookup table 1 EndpointRb)) then -36L                    // past count
    elif not (kIsNull (epLocate table Entries (epIdentity RawRb SendTicket))) then -37L
    elif epLocate table Entries (epIdentity EndpointRb SendTicket) <> ep then -38L
    else 1L

[<NoAlloc>]
let private sendAuth (table: KPtr) (ticket: int) (serial: int) (expected: int) : KPtr =
    sendTarget table Entries TailBytes (epIdentity EndpointRb ticket) serial expected

[<NoAlloc>]
let private recvAuth (table: KPtr) (ticket: int) (serial: int) : KPtr =
    authorize table Entries TailBytes (epIdentity EndpointRb ticket) epRecv epReceiver serial

/// Ticket, holder and peer must all match.
[<NoAlloc>]
let private probeAuth (table: KPtr) (ep: KPtr) : int64 =
    if sendAuth table SendTicket Sender 0 <> ep then -50L
    elif sendAuth table SendTicket Sender Receiver <> ep then -51L
    elif recvAuth table RecvTicket Receiver <> ep then -52L
    elif not (kIsNull (sendAuth table SendTicket Receiver 0)) then -53L             // wrong holder
    elif not (kIsNull (sendAuth table SendTicket Sender (Receiver + 1))) then -54L  // wrong peer
    elif not (kIsNull (recvAuth table RecvTicket Sender)) then -55L
    elif not (kIsNull (sendAuth table RecvTicket Sender 0)) then -56L               // wrong right
    elif not (kIsNull (recvAuth table SendTicket Receiver)) then -57L
    elif not (kIsNull (recvAuth table (-1) Receiver)) then -58L                     // only the sign bit differs
    else 1L

/// Reject, fill, close, drain, then end of stream.
[<NoAlloc>]
let private probeClose (table: KPtr) (ep: KPtr) : int64 =
    let waiter = ringSpareOff Slots
    kWr32 ep waiter 99
    if trySend ep (-1) <> -2 || ringUsedMem ep <> 0 then -70L
    elif tryReceive ep TailBytes <> -1L then -71L   // open and empty
    elif trySend ep 0x7FFFFFFF <> 1 then -72L
    elif trySend ep 0 <> 1 then -73L
    elif trySend ep 6 <> 1 then -74L
    elif trySend ep 7 <> 0 then -75L                // full
    else
        stopSend ep TailBytes
        if kRd32 ep waiter <> 0 then -76L
        elif not (kIsNull (sendAuth table SendTicket Sender 0)) then -77L
        elif not (kIsNull (sendAuth table 0 Sender 0)) then -78L    // 0 = closed, never a ticket
        elif recvAuth table RecvTicket Receiver <> ep then -79L
        elif tryReceive ep TailBytes <> 0x7FFFFFFFL then -80L
        elif tryReceive ep TailBytes <> 0L then -81L
        elif tryReceive ep TailBytes <> 6L then -82L
        elif tryReceive ep TailBytes <> -3L then -83L
        elif kRd32 (meta ep TailBytes) epSender <> Sender then -84L
        else 1L

/// The record's exact contents. The caller's words in it and those around it never change.
[<NoAlloc>]
let private holderIs (table: KPtr) (ser: int) (key: int) (held: int) (pend: int) : bool =
    let a = kAdd table HolderRec
    kRd64 a 8<bytes> = int64 ser && kRd32 a 16<bytes> = held && kRd32 a 20<bytes> = pend &&
    kRd32 a 24<bytes> = key && kRd32 a 0<bytes> = 11 && kRd32 a 4<bytes> = 12 && kRd32 a 28<bytes> = 13 &&
    kRd32 table (HolderRec - 4<bytes>) = 14 && kRd32 a 32<bytes> = 15

[<NoAlloc>]
let private setHolder (table: KPtr) : unit =
    let a = kAdd table HolderRec
    kWr32 table (HolderRec - 4<bytes>) 14
    kWr32 a 0<bytes> 11
    kWr32 a 4<bytes> 12
    kWr64 a 8<bytes> (-1L)          // all 64 bits of the serial must be replaced
    kWr32 a 28<bytes> 13
    kWr32 a 32<bytes> 15
    holderSetOne a Sender bufHeldKey

/// Only the holder of the sole reference seals; the result is the generation, frozen bit and caller's flags.
[<NoAlloc>]
let private probeSeal (table: KPtr) : int64 =
    let a = kAdd table HolderRec
    let plain = holderSeal a Sender 1 Gen 0
    let flagged = holderSeal a Sender 1 Gen TestFlag
    if not (holderIs table Sender bufHeldKey 1 0) then -90L
    elif not (holderIsHeld a Sender) || holderIsHeld a Receiver then -91L
    elif holderMatches kptrNull 0 0 || holderIsHeld kptrNull Sender || holderIsPending kptrNull Sender Receiver then -92L
    elif holderSeal a Sender 2 Gen 0 <> 0 || holderSeal a Sender 0 Gen 0 <> 0 then -93L    // not the sole reference
    elif holderSeal a Receiver 1 Gen 0 <> 0 || holderSeal kptrNull Sender 1 Gen 0 <> 0 then -94L
    elif plain <> 0xC0001 then -95L
    elif flagged <> (Gen ||| bufFrozenBit ||| TestFlag) then -96L
    else 1L

/// Held by the sender -> pending on a channel -> held by the receiver -> released.
[<NoAlloc>]
let private probeTransfer (table: KPtr) : int64 =
    let a = kAdd table HolderRec
    if not (holderMoveOne a Receiver ChannelKey) then -100L
    elif not (holderIs table Receiver ChannelKey 0 1) then -101L
    elif not (holderIsPending a Receiver ChannelKey) then -102L
    elif holderIsPending a Sender ChannelKey then -103L             // wrong serial
    elif holderIsPending a Receiver Sender then -104L               // a sender's grant is another bucket
    elif holderIsPending a Receiver (ChannelKey - 1) then -105L     // another channel
    elif holderIsHeld a Receiver || holderIsHeld a Sender then -106L
    elif holderSeal a Receiver 1 Gen 0 <> 0 then -107L              // pending cannot seal
    elif not (holderMoveOne a Receiver bufHeldKey) then -108L
    elif not (holderIs table Receiver bufHeldKey 1 0) then -109L
    elif not (holderIsHeld a Receiver) || holderIsPending a Receiver ChannelKey then -110L
    else
        holderDropOne a
        if not (holderIs table Receiver bufHeldKey 0 0) then -111L
        elif holderIsHeld a Receiver then -112L
        elif holderMoveOne a Sender bufHeldKey then -113L           // empty
        elif not (holderIs table Receiver bufHeldKey 0 0) then -114L
        else 1L

/// A shared bucket is never rekeyed, and drops its held references first.
[<NoAlloc>]
let private probeShared (table: KPtr) : int64 =
    let a = kAdd table HolderRec
    holderSetOne a Receiver Sender
    if not (holderIs table Receiver Sender 0 1) || not (holderIsPending a Receiver Sender) then -115L
    else
        kWr32 a 16<bytes> 2
        if holderMoveOne a Sender bufHeldKey || not (holderIs table Receiver Sender 2 1) then -116L
        else
            holderDropOne a
            if not (holderIs table Receiver Sender 1 1) then -117L
            elif holderMoveOne a Sender bufHeldKey || not (holderIs table Receiver Sender 1 1) then -118L
            else
                holderDropOne a
                if not (holderIs table Receiver Sender 0 1) then -119L
                else
                    holderDropOne a
                    if not (holderIs table Receiver Sender 0 0) then -120L
                    elif holderIsPending a Receiver Sender then -121L
                    else 1L

[<NoAlloc>]
let private probeOwnership (table: KPtr) : int64 =
    setHolder table
    let seal = probeSeal table
    if seal <> 1L then seal
    else
        let transfer = probeTransfer table
        if transfer <> 1L then transfer else probeShared table

[<NoAlloc>]
let main (dst: int64) : int64 =
    if dst = 0L || (dst &&& 7L) <> 0L then -1L      // pointer tags use the low bits
    else
        let table = kptrOf dst
        let raw = kAdd table RawRing
        let ep = kAdd table EndpointRing
        setup table
        let ring = probeRing raw
        if ring <> 1L then ring
        else
            let lookup = probeLookup table raw ep
            if lookup <> 1L then lookup
            else
                let auth = probeAuth table ep
                if auth <> 1L then auth
                else
                    let close = probeClose table ep
                    if close <> 1L then close else probeOwnership table
