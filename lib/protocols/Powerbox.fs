/// App half of the powerbox: ask the trusted desktop for one user-chosen object.
///
/// An app holds only a Client. It names a kind of object, never a path, a source
/// or a prompt, and nothing here can approve a request. Client and Ticket are
/// opaque closures, so a wire adapter can rebuild them on the far side of a
/// connection. The trusted half is services/storage/PowerboxService.fs.
///
/// Everything runs on one serialized event loop. Callbacks may still re-enter, so
/// each transition is recorded before foreign code runs.
module Powerbox

open VfsScope

/// One-shot reply shared by the services that answer a request later.
module Reply =
    type Outcome<'T> =
        | Pending
        | Cancelled
        | Failed of VfsScope.ScopeError
        | Granted of 'T

    // Replacing the phase drops the callbacks it held.
    type private Phase<'T> =
        | Waiting
        | Approved of (unit -> ScopeResult<'T>) * (unit -> unit)
        | Delivering
        | Ended of Outcome<'T>
        | Consumed

    type private State<'T> = { mutable Phase: Phase<'T> }

    /// The requester's half.
    type Ticket<'T> = private { Reply: State<'T> }

    /// The answering half.
    type Responder<'T> = private { Answer: State<'T> }

    let pair () : Ticket<'T> * Responder<'T> =
        let state : State<'T> = { Phase = Waiting }
        let ticket : Ticket<'T> = { Reply = state }
        let responder : Responder<'T> = { Answer = state }
        (ticket, responder)

    // End an unconsumed reply and release an approved value now. During delivery
    // poll holds the release callback, and runs it when the check returns.
    let private finish (state: State<'T>) (outcome: Outcome<'T>) : unit =
        match state.Phase with
        | Waiting | Delivering -> state.Phase <- Ended outcome
        | Approved (_, release) ->
            state.Phase <- Ended outcome
            release ()
        | Ended _ | Consumed -> ()

    /// Every outcome but Pending is reported once; later polls are Failed Closed.
    let poll (ticket: Ticket<'T>) : Outcome<'T> =
        let state = ticket.Reply
        match state.Phase with
        | Waiting -> Pending
        | Ended outcome ->
            state.Phase <- Consumed
            outcome
        | Delivering | Consumed -> Failed Closed
        | Approved (check, release) ->
            state.Phase <- Delivering
            let result = check ()
            let interrupted = state.Phase
            state.Phase <- Consumed
            match interrupted with
            | Delivering ->
                match result with
                | Ok value -> Granted value
                | Err e ->
                    release ()
                    Failed e
            | Ended outcome ->
                // Cancelled or revoked by the check itself.
                release ()
                outcome
            | _ ->
                release ()
                Failed Closed

    let cancel (ticket: Ticket<'T>) : unit = finish ticket.Reply Cancelled

    /// Still waiting for an answer.
    let pending (responder: Responder<'T>) : bool =
        match responder.Answer.Phase with
        | Waiting -> true
        | _ -> false

    /// Waiting, or approved and not yet consumed.
    let live (responder: Responder<'T>) : bool =
        match responder.Answer.Phase with
        | Waiting | Approved _ | Delivering -> true
        | Ended _ | Consumed -> false

    /// Approve. `check` runs once, at delivery; `release` runs if the value is
    /// never delivered. False if the request is stale: the caller then keeps
    /// ownership and neither callback runs.
    let respond (responder: Responder<'T>) (check: unit -> ScopeResult<'T>) (release: unit -> unit) : bool =
        let state = responder.Answer
        match state.Phase with
        | Waiting ->
            state.Phase <- Approved (check, release)
            true
        | _ -> false

    let dismiss (responder: Responder<'T>) : unit = finish responder.Answer Cancelled

    let fail (responder: Responder<'T>) (error: ScopeError) : unit =
        finish responder.Answer (Failed error)

    /// The session behind the request is gone.
    let revoke (responder: Responder<'T>) : unit = finish responder.Answer (Failed Closed)

type Kind =
    | OpenFile
    | Import
    | OpenDocument
    | EditDocument
    | SaveAs
    | OpenFolder

type Selection =
    | SelectedFile of VfsScope.OpenFile
    | Imported of VfsScope.FixedBlob
    | SelectedDocument of VfsScope.Document
    | SelectedTarget of VfsScope.SaveTarget
    | SelectedFolder of VfsScope.Grant

// The cases of Reply.Outcome again, so that clients can write Powerbox.Pending.
type Outcome =
    | Pending
    | Cancelled
    | Failed of VfsScope.ScopeError
    | Granted of Selection

type Ticket = private {
    PollFn: unit -> Outcome
    CancelFn: unit -> unit
}

type Client = private {
    ClientHolder: int64
    RequestFn: Kind -> ScopeResult<Ticket>
    CloseFn: unit -> unit
}

/// For the service and wire adapters. A ticket made here has only the authority
/// of its closures, which must keep the one-shot rules of Reply.
let makeTicket (poll: unit -> Outcome) (cancel: unit -> unit) : Ticket =
    { PollFn = poll; CancelFn = cancel }

let makeClient (holder: int64) (request: Kind -> ScopeResult<Ticket>) (close: unit -> unit) : Client =
    { ClientHolder = holder; RequestFn = request; CloseFn = close }

/// Ask the user for one object. A client has at most one unconsumed request.
let request (client: Client) (kind: Kind) : ScopeResult<Ticket> = client.RequestFn kind

/// Pending may be retried. Any other outcome is delivered once.
let poll (ticket: Ticket) : Outcome = ticket.PollFn ()

/// Withdraw the request, releasing a selection that was not yet delivered.
let cancel (ticket: Ticket) : unit = ticket.CancelFn ()

/// Disconnect. Ends the pending request and invalidates every object issued.
let close (client: Client) : unit = client.CloseFn ()

/// Desktop-local metadata, never authority.
let holder (client: Client) : int64 = client.ClientHolder
