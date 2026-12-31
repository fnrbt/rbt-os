/// Managed EL0 client. Its image can only start as the sender. Even the deliberately
/// borrowed receive and console tickets must be refused by the kernel.
module ArmUserClient

open ArmUserTask

[<Literal>]
let private ForeignRecv = 3UL
[<Literal>]
let private ForbiddenOutput = 4UL
[<Literal>]
let private SendingA = 5UL
[<Literal>]
let private ClosingA = 6UL
[<Literal>]
let private StaleSend = 7UL
[<Literal>]
let private SendingB = 8UL
[<Literal>]
let private ClosingB = 9UL
[<Literal>]
let private ForeignAcquire = 15UL
[<Literal>]
let private Publishing = 16UL
[<Literal>]
let private StalePublish = 17UL

/// Send the next nibble of the 32-bit `value`, most significant first, or close the lane after the last.
let private sendNext (page: KPtr) (ticket: uint64) (value: uint64) (sending: uint64) (closing: uint64) : uint64 =
    let sent = load page Words
    if sent > LaneWords then Fatal
    elif sent = LaneWords then
        store page Words 0UL
        call page OpClose closing ticket 0UL
    else
        store page Words (sent + 1UL)
        let shift = 28 - 4 * int sent
        call page OpSend sending ticket ((value >>> shift) &&& MaxNibble)

let private sendA (page: KPtr) : uint64 =
    sendNext page (load page TicketA) (load page Challenge) SendingA ClosingA

/// Lane B carries the complement of the challenge.
let private sendB (page: KPtr) : uint64 =
    sendNext page (load page TicketB) (load page Challenge ^^^ Mask32) SendingB ClosingB

/// Fill the shared page with 32-bit words from a linear congruential generator. Its seed is independent of
/// the challenge and never given to the service, which can only hash the bytes it finds in the page.
let private fillGrant (page: KPtr) : unit =
    let grant = kptrOf (int64 (load page GrantVa))
    let mutable word = load page GrantSeed &&& Mask32
    let mutable offset = 0<bytes>
    while offset < GrantBytes do
        word <- (1664525UL * word + 1013904223UL) &&& Mask32
        kWr32 grant offset (int word)
        offset <- offset + 4<bytes>

let private publish (page: KPtr) (next: uint64) : uint64 =
    call page OpPublish next (load page GrantTicket) PublishedLength

/// The page is granted between lane B's last word and its close, so the end of B tells the service that
/// the page is ready.
let turn (page: KPtr) (state: uint64) (status: uint64) : uint64 =
    if state = Start then work page ClientTag
    elif state = Working then call page OpRecv ForeignRecv (load page ForeignTicket) 0UL
    elif state = ForeignRecv && status = BadTicket then
        call page OpOutput ForbiddenOutput (load page ConsoleTicket) 0x30UL
    elif state = ForbiddenOutput && status = BadTicket then sendA page
    elif state = SendingA && status = Ok then sendA page
    elif state = ClosingA && status = Ok then call page OpSend StaleSend (load page TicketA) 0UL
    elif state = StaleSend && status = BadTicket then sendB page
    elif state = SendingB && status = Ok then
        if load page Words = LaneWords then
            call page OpAcquire ForeignAcquire (load page ForeignGrant) 0UL
        else sendB page
    elif state = ForeignAcquire && status = BadTicket then
        fillGrant page
        publish page Publishing
    elif state = Publishing && status = Ok then publish page StalePublish
    elif state = StalePublish && status = BadTicket then sendB page // all words sent: closes B
    elif state = ClosingB && status = Ok then exit page
    else Fatal

let launch (boot: KPtr) : int64 = ArmUserManaged.run boot ClientTag turn

let main () : int64 = launch (ArmUserManaged.bootInfo ())
