/// Managed EL0 console service. This image consumes messages and an acquired page;
/// it has neither the producer's seed nor its payload generator.
module ArmUserService

open ArmUserTask

[<Literal>]
let private EndOfLane = 0xFFFFFFFFFFFFFFE0UL  // -32
[<Literal>]
let private ReceivingA = 10UL
[<Literal>]
let private OutputtingA = 11UL
[<Literal>]
let private ReceivingB = 12UL
[<Literal>]
let private OutputtingB = 13UL
/// Lane B's first word was requested while lane A's last word was still pending.
[<Literal>]
let private PrefetchingB = 14UL
[<Literal>]
let private Acquiring = 18UL
[<Literal>]
let private OutputtingHash = 19UL
[<Literal>]
let private Releasing = 20UL
[<Literal>]
let private StaleRelease = 21UL
[<Literal>]
let private HashDigits = 8UL

let private recvA (page: KPtr) : uint64 =
    call page OpRecv ReceivingA (load page TicketA) 0UL

let private recvB (page: KPtr) : uint64 =
    call page OpRecv ReceivingB (load page TicketB) 0UL

/// The lane ended after exactly the expected number of words.
let private laneEnded (page: KPtr) (status: uint64) : bool =
    status = EndOfLane && load page Words = LaneWords

/// A nibble from the client, and not more of them than expected.
let private validWord (page: KPtr) (status: uint64) : bool =
    status = Ok
    && load page Words < LaneWords
    && load page Sender = ClientTag
    && load page Word <= MaxNibble

/// Print `nibble` as a lowercase hex digit.
let private output (page: KPtr) (next: uint64) (nibble: uint64) : uint64 =
    let digit = if nibble < 10UL then 0x30UL + nibble else 0x57UL + nibble
    call page OpOutput next (load page ConsoleTicket) digit

/// The client's whole page, under a release token that is not just the ticket handed back.
let private validGrant (page: KPtr) (status: uint64) : bool =
    status = Ok
    && load page Sender = ClientTag
    && load page GrantLength = PublishedLength
    && load page Word <> 0UL
    && load page Word <> load page GrantTicket

/// A 32-bit multiplicative hash of the page's words, XORed with the top ten bits of the last word. The hash
/// alone does not depend on the top ten bits of the client's seed; the last word does.
let private hashGrant (page: KPtr) : uint64 =
    let grant = kptrOf (int64 (load page GrantVa))
    let mutable hash = 5381UL
    let mutable word = 0UL
    let mutable offset = 0<bytes>
    while offset < GrantBytes do
        word <- uint64 (kRd32 grant offset) &&& Mask32
        hash <- (33UL * hash + word) &&& Mask32
        offset <- offset + 4<bytes>
    hash ^^^ (word >>> 22)

let private release (page: KPtr) (next: uint64) : uint64 =
    call page OpRelease next (load page GrantToken) 0UL

/// Print the next digit of the hash, most significant first, or release the page after the last.
let private outputHash (page: KPtr) : uint64 =
    let printed = load page Words
    if printed > HashDigits then Fatal
    elif printed = HashDigits then release page Releasing
    else
        store page Words (printed + 1UL)
        let shift = 28 - 4 * int printed
        output page OutputtingHash ((load page GrantHash >>> shift) &&& MaxNibble)

/// The first live receive comes before any work, so it blocks on the empty lane. The first word is then
/// held while the service works, which lets the client fill lane A and block.
///
/// Before taking A's last word, the service waits for B's first. The client sends that only after closing
/// A, so A always closes with a word pending, and that word must still arrive before the end of the lane.
let turn (page: KPtr) (state: uint64) (status: uint64) : uint64 =
    if state = Start then recvA page
    elif state = Working then output page OutputtingA (load page Held)
    elif state = PrefetchingB && validWord page status then
        // Words still counts lane A. Held is free: A's first word has been printed.
        store page Held (load page Word)
        recvA page
    elif state = ReceivingA && laneEnded page status then
        // B's first word is already here.
        store page Words 1UL
        output page OutputtingB (load page Held)
    elif state = ReceivingB && laneEnded page status then
        // The client publishes before closing B, so the page is ready.
        call page OpAcquire Acquiring (load page GrantTicket) 0UL
    elif (state = ReceivingA || state = ReceivingB) && validWord page status then
        let received = load page Words
        let word = load page Word
        store page Words (received + 1UL)
        if state = ReceivingB then output page OutputtingB word
        elif received > 0UL then output page OutputtingA word
        else
            store page Held word
            work page ServiceTag
    elif state = OutputtingA && status = Ok then
        if load page Words = LaneWords - 1UL then
            call page OpRecv PrefetchingB (load page TicketB) 0UL
        else recvA page
    elif state = OutputtingB && status = Ok then recvB page
    elif state = Acquiring && validGrant page status then
        store page GrantToken (load page Word)
        store page GrantHash (hashGrant page)
        store page Words 0UL
        outputHash page
    elif state = OutputtingHash && status = Ok then outputHash page
    elif state = Releasing && status = Ok then release page StaleRelease
    elif state = StaleRelease && status = BadTicket then exit page
    else Fatal

let launch (boot: KPtr) : int64 = ArmUserManaged.run boot ServiceTag turn

let main () : int64 = launch (ArmUserManaged.bootInfo ())
