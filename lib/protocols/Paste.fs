/// Clipboard authority as an application sees it: offer text, ask for a paste, close.
/// Nothing here reveals clipboard contents, history or chooser state. A paste arrives only
/// after the trusted chooser approves it.
module Paste

type Outcome =
    | Pending
    | Cancelled
    | Delivered of byte[]

/// One paste request. Terminal once cancelled or delivered.
type Ticket = private {
    PollRequest: unit -> Outcome
    CancelRequest: unit -> unit
    mutable TicketLive: bool
}

type Client = private {
    OfferBytes: bool -> byte[] -> bool
    Ask: unit -> Ticket option
    CloseClient: unit -> unit
    mutable ClientOpen: bool
}

let maxBytes : int = 65536

/// Length of the well-formed, non-NUL UTF-8 sequence starting at `at`, or 0.
/// The second-byte bounds exclude overlong forms, surrogates and values above U+10FFFF.
let private sequenceLength (bytes: byte[]) (at: int) : int =
    let lead = int bytes.[at]
    let length =
        if lead >= 0x01 && lead <= 0x7F then 1
        elif lead >= 0xC2 && lead <= 0xDF then 2
        elif lead >= 0xE0 && lead <= 0xEF then 3
        elif lead >= 0xF0 && lead <= 0xF4 then 4
        else 0
    if length <= 1 then length
    elif length > bytes.Length - at then 0
    else
        let low = if lead = 0xE0 then 0xA0 elif lead = 0xF0 then 0x90 else 0x80
        let high = if lead = 0xED then 0x9F elif lead = 0xF4 then 0x8F else 0xBF
        let second = int bytes.[at + 1]
        let mutable valid = second >= low && second <= high
        for i = 2 to length - 1 do
            if (int bytes.[at + i] &&& 0xC0) <> 0x80 then valid <- false
        if valid then length else 0

/// Nonempty strict UTF-8 without NUL, at most `maxBytes` long.
let validText (bytes: byte[]) : bool =
    if isNull bytes then false
    elif bytes.Length = 0 || bytes.Length > maxBytes then false
    else
        let mutable at = 0
        let mutable valid = true
        while valid && at < bytes.Length do
            let length = sequenceLength bytes at
            if length = 0 then valid <- false
            else at <- at + length
        valid

/// For trusted composition: poll, then cancel.
let makeTicket (poll: unit -> Outcome) (cancel: unit -> unit) : Ticket =
    { PollRequest = poll; CancelRequest = cancel; TicketLive = true }

/// For trusted composition: offer, ask, then close. The offered array still belongs to the
/// caller, so an implementation must copy it and validate the copy.
let makeClient (offer: bool -> byte[] -> bool) (ask: unit -> Ticket option) (close: unit -> unit) : Client =
    { OfferBytes = offer; Ask = ask; CloseClient = close; ClientOpen = true }

/// Offer plain text for a later paste. `sensitive` text is short-lived and pastes once.
let offer (client: Client) (sensitive: bool) (bytes: byte[]) : bool =
    client.ClientOpen && validText bytes && client.OfferBytes sensitive bytes

let request (client: Client) : Ticket option =
    if client.ClientOpen then client.Ask () else None

let poll (ticket: Ticket) : Outcome =
    if not ticket.TicketLive then Cancelled
    else
        let outcome = ticket.PollRequest ()
        match outcome with
        | Pending -> ()
        | Cancelled | Delivered _ -> ticket.TicketLive <- false
        outcome

let cancel (ticket: Ticket) : unit =
    if ticket.TicketLive then
        ticket.TicketLive <- false
        ticket.CancelRequest ()

let close (client: Client) : unit =
    if client.ClientOpen then
        client.ClientOpen <- false
        client.CloseClient ()
