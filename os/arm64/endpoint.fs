/// Endpoint capabilities of the two EL0 tasks: the client (tag 1) and the console service (tag 2).
///
/// Lanes 0 and 1 carry words from the client to the service. Lane 2 carries nothing: its send right,
/// held by the service, is the permission to write output. Data calls search only the first two table
/// slots, so a lane 2 token is never valid for them.
///
/// A token is (ticket <<< 32) ||| (generation <<< 16) ||| lane. `init` uses a new generation and new
/// tickets every time, and nothing else issues rights, so a token never becomes valid again.
///
/// `page` is a private 4 KiB page that was zero before the first `init` and is never mapped at EL0.
/// The kernel supplies `page` and `frame`; all other arguments may come from EL0 and are checked at
/// full width. All calls run on the boot CPU at EL1 with DAIF masked, so there are no locks.
///
/// Ring and right semantics are in IpcScalar. Freestanding subset: scalars, while/if and direct calls.
module ArmEndpoint

/// End of the 39-bit address space.
[<Literal>]
let private Limit = 0x8000000000UL
[<Literal>]
let private PageMask = 0xFFFUL

// Task tags, and the same values as endpoint holder serials. Serial 0 holds nothing.
[<Literal>]
let private Client = 1UL
[<Literal>]
let private Service = 2UL
[<Literal>]
let private ClientSerial = 1
[<Literal>]
let private ServiceSerial = 2

[<Literal>]
let private DataLanes = 2
[<Literal>]
let private Lanes = 3
[<Literal>]
let private OutputLane = 2

// The page: ring table (three IpcScalar entries), counters, then one block per lane.
[<Literal>]
let private LastTicket = 48<bytes>      // the counters survive init and retirement
[<Literal>]
let private LastGen = 52<bytes>
[<Literal>]
let private Blocks = 128<bytes>
[<Literal>]
let private BlockBytes = 128<bytes>     // 112 used: header 16, slots 16, tail 32, metadata 48

[<Literal>]
let private Slots = 4                 // three usable
[<Literal>]
let private TailBytes = 32<bytes>
[<Literal>]
let private EndpointTag = 1<bytes>

[<Literal>]
let private MaxGen = 0x7FFF
/// Tickets taken by one init: control, send and receive for each lane.
[<Literal>]
let private InitTickets = 9
/// Largest last ticket that leaves room for one more init in a positive int.
[<Literal>]
let private MaxLastTicket = 2147483638

[<Literal>]
let private MaxWord = 0x7FFFFFFFUL

// Results: negative values in two's complement.
[<Literal>]
let private Ok = 0UL
[<Literal>]
let private Denied = 0xFFFFFFFFFFFFFFFFUL     // -1
[<Literal>]
let private Invalid = 0xFFFFFFFFFFFFFFF7UL    // -9
[<Literal>]
let private Again = 0xFFFFFFFFFFFFFFF5UL      // -11
[<Literal>]
let private BadWord = 0xFFFFFFFFFFFFFFEAUL    // -22
[<Literal>]
let private Ended = 0xFFFFFFFFFFFFFFE0UL      // -32

let private kernelPtr (at: uint64) : KPtr = Addr.kvaOfPaddr (Addr.paddrOf (int64 at))

/// A nonzero page address inside the 39-bit space.
let private pageValid (page: uint64) : bool =
    page <> 0UL && page < Limit && (page &&& PageMask) = 0UL

/// End every right of a lane. The counters stay.
let private retire (table: KPtr) (lane: int) : unit =
    let entry = IpcScalar.ringEntryAt table lane
    Addr.kWr64 entry 0<bytes> 0L
    Addr.kWr32 entry IpcScalar.ringEntGen 0

let private retireAll (table: KPtr) : unit =
    let mutable lane = 0
    while lane < Lanes do
        retire table lane
        lane <- lane + 1

/// Last generation issued, including after retirement. Zero before the first launch.
let generation (page: uint64) : uint64 =
    if pageValid page then uint64 (Addr.kRd32 (kernelPtr page) LastGen) else 0UL

/// Retirement requires unpublishing every entry, not just closing the two send rights.
let isRetired (page: uint64) : bool =
    if generation page = 0UL then false
    else
        let table = kernelPtr page
        let mutable lane = 0
        let mutable doneAll = true
        while doneAll && lane < Lanes do
            let entry = IpcScalar.ringEntryAt table lane
            doneAll <- Addr.kIsNull (Addr.kRdPtr entry 0<bytes>) && Addr.kRd32 entry IpcScalar.ringEntGen = 0
            lane <- lane + 1
        doneAll

/// Build an empty ring with fresh rights, then publish it in the table.
let private openLane (table: KPtr) (lane: int) (gen: int) (ctl: int) (sender: int) (receiver: int) : unit =
    let m = Addr.kAdd table (Blocks + lane * BlockBytes)
    let mutable offset = 0<bytes>
    while offset < BlockBytes do
        Addr.kWr64 m offset 0L
        offset <- offset + 8<bytes>
    Addr.kWr32 m IpcScalar.ringCapOff Slots // before `meta`, which reads it
    let rights = IpcScalar.meta m TailBytes
    IpcScalar.initRights rights ctl sender receiver
    // The output lane has no receiver, so no receive right either.
    if receiver = 0 then Addr.kWr32 rights IpcScalar.epRecv 0
    let entry = IpcScalar.ringEntryAt table lane
    Addr.kWr32 entry IpcScalar.ringEntGen gen
    Addr.kWrPtr entry 0<bytes> (Addr.kAdd m EndpointTag)

/// The current token of a lane's right, or 0UL if `serial` does not hold it.
let private currentToken (table: KPtr) (lane: int) (right: int<bytes>) (holder: int<bytes>) (serial: int) : uint64 =
    let rb = (Addr.kRd32 (IpcScalar.ringEntryAt table lane) IpcScalar.ringEntGen <<< 16) ||| lane
    let m = IpcScalar.epLocate table Lanes (int64 rb)
    if Addr.kIsNull m then 0UL
    else
        let token = IpcScalar.epIdentity rb (Addr.kRd32 (IpcScalar.meta m TailBytes) right)
        if Addr.kIsNull (IpcScalar.authorize table Lanes TailBytes token right holder serial) then 0UL
        else uint64 token

/// Revoke everything and issue fresh rights on empty lanes. Returns 1UL, or 0UL for a bad page or when
/// generations or tickets have run out; in the second case no right remains valid.
let init (page: uint64) : uint64 =
    if not (pageValid page) then 0UL
    else
        let table = kernelPtr page
        retireAll table
        let lastTicket = Addr.kRd32 table LastTicket
        let lastGen = Addr.kRd32 table LastGen
        if lastTicket < 0 || lastTicket > MaxLastTicket || lastGen < 0 || lastGen >= MaxGen then 0UL
        else
            let gen = lastGen + 1
            Addr.kWr32 table LastTicket (lastTicket + InitTickets)
            Addr.kWr32 table LastGen gen
            openLane table 0 gen (lastTicket + 1) ClientSerial ServiceSerial
            openLane table 1 gen (lastTicket + 4) ClientSerial ServiceSerial
            openLane table OutputLane gen (lastTicket + 7) ServiceSerial 0
            1UL

/// The token `tag` holds on `lane`: send for the client, receive for the service, and output on
/// lane 2 for the service. 0UL if it holds none.
let ticket (page: uint64) (tag: uint64) (lane: uint64) : uint64 =
    if not (pageValid page) || lane > 2UL then 0UL
    else
        let table = kernelPtr page
        let index = int lane
        if tag = Client && index < DataLanes then
            currentToken table index IpcScalar.epSend IpcScalar.epSender ClientSerial
        elif tag = Service && index < DataLanes then
            currentToken table index IpcScalar.epRecv IpcScalar.epReceiver ServiceSerial
        elif tag = Service then
            currentToken table index IpcScalar.epSend IpcScalar.epSender ServiceSerial
        else 0UL

/// Queue one word. 0, -9 for a token that is not a live data send right of `tag`, -22 for a word above
/// 0x7fffffff, or -11 if the ring is full. The token is checked before the word.
let send (page: uint64) (tag: uint64) (ticket: uint64) (word: uint64) : uint64 =
    if not (pageValid page) || tag <> Client then Invalid
    else
        let m = IpcScalar.sendTarget (kernelPtr page) DataLanes TailBytes (int64 ticket) ClientSerial ServiceSerial
        if Addr.kIsNull m then Invalid
        elif word > MaxWord then BadWord
        else
            let sent = IpcScalar.trySend m (int word)
            if sent = 1 then Ok
            elif sent = 0 then Again
            else Invalid

/// Take one word. On 0 the word is at frame + 8 and the sender's serial at frame + 16; otherwise the
/// frame is unchanged. -9 for a token that is not a live data receive right of `tag`, -11 if the ring is
/// empty, -32 once when it is empty and the sender has closed. After that the token is stale.
let receive (page: uint64) (tag: uint64) (ticket: uint64) (frame: uint64) : uint64 =
    if not (pageValid page) || tag <> Service then Invalid
    else
        let table = kernelPtr page
        let token = int64 ticket
        let m = IpcScalar.authorize table DataLanes TailBytes token IpcScalar.epRecv IpcScalar.epReceiver ServiceSerial
        if Addr.kIsNull m then Invalid
        else
            let value = IpcScalar.tryReceive m TailBytes
            if value >= 0L then
                let target = kernelPtr frame
                let sender = Addr.kRd32 (IpcScalar.meta m TailBytes) IpcScalar.epSender
                Addr.kWr64 target 8<bytes> value
                Addr.kWr64 target 16<bytes> (int64 sender)
                Ok
            elif value = -1L then Again
            elif value = -3L then
                retire table (IpcScalar.ringHIdx (int token))
                Ended
            else Invalid

/// Close a data send right. Queued words can still be received. 0, or -9 for any other token.
let close (page: uint64) (tag: uint64) (ticket: uint64) : uint64 =
    if not (pageValid page) || tag <> Client then Invalid
    else
        let m = IpcScalar.authorize (kernelPtr page) DataLanes TailBytes (int64 ticket) IpcScalar.epSend IpcScalar.epSender ClientSerial
        if Addr.kIsNull m then Invalid
        else
            IpcScalar.stopSend m TailBytes
            Ok

/// 0 if the token is the service's live output right, otherwise -1.
let authorize (page: uint64) (tag: uint64) (ticket: uint64) : uint64 =
    if not (pageValid page) || tag <> Service then Denied
    else
        let token = int64 ticket
        let m = IpcScalar.authorize (kernelPtr page) Lanes TailBytes token IpcScalar.epSend IpcScalar.epSender ServiceSerial
        if Addr.kIsNull m || IpcScalar.ringHIdx (int token) <> OutputLane then Denied
        else Ok

/// End all rights of an exiting task; repeating it is harmless. The client's queued words can still be
/// received. The service's exit retires all lanes, so later sends fail. -9 for a bad page or tag.
let terminate (page: uint64) (tag: uint64) : uint64 =
    if not (pageValid page) then Invalid
    elif tag = Client then
        // All data send rights belong to the client. Retire them under the same exclusion as close,
        // without minting a token to feed back through the EL0 call. Skip lanes already drained.
        let table = kernelPtr page
        let prefix = Addr.kRd32 table LastGen <<< 16
        let mutable lane = 0
        while lane < DataLanes do
            let m = IpcScalar.epLocate table DataLanes (int64 (prefix ||| lane))
            if not (Addr.kIsNull m) then IpcScalar.stopSend m TailBytes
            lane <- lane + 1
        Ok
    elif tag = Service then
        retireAll (kernelPtr page)
        Ok
    else Invalid
