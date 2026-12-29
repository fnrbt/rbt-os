/// Trusted clipboard policy for one seat. An application holds only a Paste.Client. The host
/// holds the Seat, Binding, Prompt and Row values and must never pass them to an application.
///
/// A seat belongs to one serialized event loop. Its Items array is the only storage for
/// clipboard bytes: prompts refer to items, and retiring an item wipes its bytes everywhere.
module PasteService

let private maxItems = 8
let private ordinaryLifetime = 300000L
let private sensitiveLifetime = 30000L
let private requestLifetime = 30000L
let private grantLifetime = 5000L
let private visibleChars = 64

[<NoEquality; NoComparison>]
type Seat = private {
    ReadClock: unit -> int64
    mutable Now: int64 // never negative, never goes back
    mutable Open: bool
    mutable Generation: int64
    mutable Focused: Binding option
    mutable FocusTarget: string
    mutable Items: Item[] // newest first; replaced, never modified in place
    mutable Active: Prompt option // pending, or approved and not yet polled
}

and [<NoEquality; NoComparison>] Binding = private {
    Seat: Seat
    Label: string
    mutable Connected: bool
    mutable BindingMark: int
}

// Only the newest item can be sensitive. Empty Bytes means the item is retired.
and [<NoEquality; NoComparison>] private Item = {
    mutable Bytes: byte[]
    Secret: bool
    Producer: Binding
    Offered: int64
}

and [<NoEquality; NoComparison>] private Approval = {
    Chosen: Item
    ApprovedAt: int64
}

and [<NoEquality; NoComparison>] Prompt = private {
    Caller: Binding
    Destination: string
    AskedIn: int64 // focus generation
    AskedAt: int64
    Responder: Powerbox.Reply.Responder<byte[]>
    mutable Snapshot: Item[] // complete as of the request, or empty; never refilled
    mutable Approval: Approval option
    mutable PromptMark: int
}

/// Display data and a position in its prompt's snapshot, never the bytes. Only `rows`
/// creates one, so holding a row proves that it was presented.
and [<NoEquality; NoComparison>] Row = private {
    RowPrompt: Prompt
    Slot: int
    RowPreview: string
    RowSensitive: bool
    RowBytes: int
    RowSource: string
}

// Physical identity on the serialized event loop, as in os/user_process.fs.
let private isBinding (a: Binding) (b: Binding) : bool =
    let saved = a.BindingMark
    a.BindingMark <- saved + 1
    let same = b.BindingMark = a.BindingMark
    a.BindingMark <- saved
    same

let samePrompt (a: Prompt) (b: Prompt) : bool =
    let saved = a.PromptMark
    a.PromptMark <- saved + 1
    let same = b.PromptMark = a.PromptMark
    a.PromptMark <- saved
    same

let sameBinding (prompt: Prompt) (binding: Binding) : bool =
    isBinding prompt.Caller binding

// ---- Escaping ----

let private hex (digits: int) (value: int) : string =
    let mutable text = ""
    for i = digits - 1 downto 0 do
        let digit = (value >>> (i * 4)) &&& 0xF
        text <- text + string (char (if digit < 10 then 48 + digit else 55 + digit))
    text

/// Printable ASCII for one UTF-8 byte.
let private escapeByte (code: int) : string =
    if code = 10 then "\\n"
    elif code = 13 then "\\r"
    elif code = 9 then "\\t"
    elif code = 92 then "\\\\"
    elif code >= 32 && code < 127 then string (char code)
    else "\\x" + hex 2 code

/// Join whole escapes while they fit. Also returns the index of the first one left out.
let private clip (length: int) (escapeAt: int -> string) : string * int =
    let mutable text = ""
    let mutable at = 0
    let mutable fits = true
    while fits && at < length do
        let next = escapeAt at
        if text.Length + next.Length > visibleChars then fits <- false
        else
            text <- text + next
            at <- at + 1
    (text, at)

let private escapeLabel (label: string) : string =
    if isNull label || label.Length = 0 then "(unnamed)"
    else
        let (text, shown) =
            clip label.Length (fun (i: int) ->
                let code = int label.[i]
                if code < 127 then escapeByte code else "\\u" + hex 4 code)
        if shown = label.Length then text else text + "... [truncated]"

let private escapeText (bytes: byte[]) : string =
    let (text, shown) = clip bytes.Length (fun (i: int) -> escapeByte (int bytes.[i]))
    if shown = bytes.Length then text
    else
        let mutable moreLines = false
        for i = shown to bytes.Length - 1 do
            if bytes.[i] = 10uy || bytes.[i] = 13uy then moreLines <- true
        text + "... [truncated]" + (if moreLines then " [more lines]" else "")

// ---- State ----

let private wipe (bytes: byte[]) : unit =
    for i = 0 to bytes.Length - 1 do bytes.[i] <- 0uy

let private retire (item: Item) : unit =
    wipe item.Bytes
    item.Bytes <- [||]

/// Both times are nonnegative and `since` is not in the future, so this cannot overflow.
let private within (seat: Seat) (since: int64) (lifetime: int64) : bool =
    seat.Now - since < lifetime

let private isLive (seat: Seat) (item: Item) : bool =
    item.Bytes.Length > 0
    && within seat item.Offered (if item.Secret then sensitiveLifetime else ordinaryLifetime)

let private isFocused (binding: Binding) : bool =
    match binding.Seat.Focused with
    | Some current -> binding.Seat.Open && binding.Connected && isBinding current binding
    | None -> false

let private isActive (prompt: Prompt) : bool =
    match prompt.Caller.Seat.Active with
    | Some active -> samePrompt active prompt
    | None -> false

/// The request, and any approval of it, still stands. Before approval this must not depend on
/// the snapshot: the requester could learn about the clipboard from a cancelled ticket.
/// Has no side effects, so it is safe to call while the reply is being delivered.
let private isValid (prompt: Prompt) : bool =
    let seat = prompt.Caller.Seat
    let approvalHolds =
        match prompt.Approval with
        | Some approval ->
            within seat approval.ApprovedAt grantLifetime && isLive seat approval.Chosen
        | None -> true
    approvalHolds && isActive prompt && isFocused prompt.Caller
    && prompt.AskedIn = seat.Generation && within seat prompt.AskedAt requestLifetime

let private isAwaitingChoice (prompt: Prompt) : bool =
    isValid prompt && prompt.Approval.IsNone && Powerbox.Reply.pending prompt.Responder

/// Release a finished request without touching its reply. A stale prompt cannot displace
/// a newer one.
let private detach (prompt: Prompt) : unit =
    if isActive prompt then prompt.Caller.Seat.Active <- None
    prompt.Snapshot <- [||]
    prompt.Approval <- None

let private endRequest (seat: Seat) : unit =
    match seat.Active with
    | Some prompt ->
        detach prompt
        Powerbox.Reply.revoke prompt.Responder
    | None -> ()

let private anyRetired (items: Item[]) : bool =
    let mutable found = false
    for item in items do
        if item.Bytes.Length = 0 then found <- true
    found

/// Unlink retired items, then cancel a request that no longer holds. A pending request that
/// lost any item loses its whole snapshot for good, but stays pending as if the clipboard
/// had been empty.
let private settle (seat: Seat) : unit =
    if anyRetired seat.Items then
        let mutable kept : Item[] = [||]
        for item in seat.Items do
            if item.Bytes.Length > 0 then kept <- Array.append kept [| item |]
        seat.Items <- kept
    match seat.Active with
    | Some prompt ->
        if not (isValid prompt) then endRequest seat
        elif anyRetired prompt.Snapshot then prompt.Snapshot <- [||]
    | None -> ()

/// Advance the clock and expire whatever is due.
let private sweep (seat: Seat) : unit =
    let time = seat.ReadClock ()
    if time > seat.Now then seat.Now <- time
    for item in seat.Items do
        if not (isLive seat item) then retire item
    settle seat

let private moveFocus (seat: Seat) (binding: Binding option) (target: string) : unit =
    endRequest seat
    seat.Generation <- seat.Generation + 1L
    seat.Focused <- binding
    seat.FocusTarget <- target

// ---- Seat ----

/// `clock` is a trusted monotonic clock in milliseconds.
let create (clock: unit -> int64) : Seat =
    { ReadClock = clock; Now = 0L; Open = true; Generation = 0L
      Focused = None; FocusTarget = ""; Items = [||]; Active = None }

/// Expire old contents, requests and approvals.
let tick (seat: Seat) : unit = sweep seat

/// Whether anything is left to expire, so the host still needs a timer. Call after `tick`:
/// this neither reads the clock nor sweeps. For the trusted host only.
let hasExpiry (seat: Seat) : bool = seat.Active.IsSome || seat.Items.Length > 0

/// Cancel any request, including one approved but not yet polled.
let blur (seat: Seat) : unit =
    moveFocus seat None ""
    sweep seat

/// Forget all contents and cancel any request.
let clear (seat: Seat) : unit =
    endRequest seat
    for item in seat.Items do retire item
    settle seat

/// Permanent.
let shutdown (seat: Seat) : unit =
    seat.Open <- false
    moveFocus seat None ""
    clear seat

// ---- Binding ----

/// A distinct endpoint, even when the label repeats. The seat keeps no list of bindings.
let connect (seat: Seat) (label: string) : Binding =
    { Seat = seat; Label = escapeLabel label; Connected = seat.Open; BindingMark = 0 }

/// Every call cancels earlier requests and approvals, even for the same target.
let focus (binding: Binding) (target: string) : unit =
    if binding.Connected && binding.Seat.Open then
        moveFocus binding.Seat (Some binding) (escapeLabel target)
        sweep binding.Seat

/// Permanent. Ordinary copies outlive their source; a sensitive one does not.
let disconnect (binding: Binding) : unit =
    if binding.Connected then
        let seat = binding.Seat
        if isFocused binding then moveFocus seat None ""
        binding.Connected <- false
        for item in seat.Items do
            if item.Secret && isBinding item.Producer binding then retire item
        sweep seat

// ---- Client operations ----

let private offer (binding: Binding) (sensitive: bool) (bytes: byte[]) : bool =
    let seat = binding.Seat
    sweep seat
    if not (isFocused binding) || isNull bytes || bytes.Length > Paste.maxBytes then false
    else
        // Validate the copy: the caller can still change its own array.
        let owned = Array.copy bytes
        if not (Paste.validText owned) then
            wipe owned
            false
        else
            for item in seat.Items do
                if item.Secret then retire item
            settle seat
            if seat.Items.Length = maxItems then retire seat.Items.[maxItems - 1]
            settle seat
            let item : Item =
                { Bytes = owned; Secret = sensitive; Producer = binding; Offered = seat.Now }
            seat.Items <- Array.append [| item |] seat.Items
            true

/// Runs inside Reply.poll, so it must not end the request itself.
let private materialize (prompt: Prompt) : VfsScope.ScopeResult<byte[]> =
    match prompt.Approval with
    | Some approval when isValid prompt -> VfsScope.Ok (Array.copy approval.Chosen.Bytes)
    | _ -> VfsScope.Err VfsScope.Revoked

let private pollRequest (prompt: Prompt) (ticket: Powerbox.Reply.Ticket<byte[]>) : Paste.Outcome =
    let seat = prompt.Caller.Seat
    sweep seat
    if not (Powerbox.Reply.live prompt.Responder) then
        detach prompt
        Paste.Cancelled
    else
        let approval = prompt.Approval
        match Powerbox.Reply.poll ticket with
        | Powerbox.Reply.Outcome.Pending -> Paste.Pending
        | Powerbox.Reply.Outcome.Cancelled
        | Powerbox.Reply.Outcome.Failed _ ->
            detach prompt
            Paste.Cancelled
        | Powerbox.Reply.Outcome.Granted bytes ->
            detach prompt
            match approval with
            | Some used when used.Chosen.Secret ->
                retire used.Chosen
                settle seat
            | _ -> ()
            Paste.Delivered bytes

/// The answer never depends on what the clipboard holds.
let private ask (binding: Binding) : Paste.Ticket option =
    let seat = binding.Seat
    sweep seat
    if not (isFocused binding) || seat.Active.IsSome then None
    else
        let reply : Powerbox.Reply.Ticket<byte[]> * Powerbox.Reply.Responder<byte[]> =
            Powerbox.Reply.pair ()
        let (ticket, responder) = reply
        let prompt : Prompt =
            { Caller = binding; Destination = seat.FocusTarget
              AskedIn = seat.Generation; AskedAt = seat.Now; Responder = responder
              Snapshot = seat.Items; Approval = None; PromptMark = 0 }
        seat.Active <- Some prompt
        Some (Paste.makeTicket
                (fun () -> pollRequest prompt ticket)
                (fun () ->
                    detach prompt
                    Powerbox.Reply.cancel ticket))

/// Every client of a binding shares its authority; closing one closes them all.
let client (binding: Binding) : Paste.Client =
    Paste.makeClient
        (fun (sensitive: bool) (bytes: byte[]) -> offer binding sensitive bytes)
        (fun () -> ask binding)
        (fun () -> disconnect binding)

// ---- Trusted chooser ----

/// The request awaiting a choice, if any. The same prompt is returned until it ends.
let next (seat: Seat) : Prompt option =
    sweep seat
    match seat.Active with
    | Some prompt when isAwaitingChoice prompt -> Some prompt
    | _ -> None

let requester (prompt: Prompt) : string = prompt.Caller.Label
let target (prompt: Prompt) : string = prompt.Destination

/// Whether `rows` would return anything now. Builds no rows or previews, so a cached panel
/// can call it every frame. Once false for a prompt, it stays false.
let hasRows (prompt: Prompt) : bool =
    sweep prompt.Caller.Seat
    isAwaitingChoice prompt && prompt.Snapshot.Length > 0

/// The newest item, or with `history` every item, as of the request. Empty once the prompt
/// is approved or stale, or any item of its snapshot has been retired.
let rows (prompt: Prompt) (history: bool) : Row[] =
    if not (hasRows prompt) then [||]
    else
        let items = prompt.Snapshot
        let count = if history then items.Length else 1
        Array.init count (fun (i: int) ->
            let item = items.[i]
            { RowPrompt = prompt; Slot = i
              RowPreview = (if item.Secret then "" else escapeText item.Bytes)
              RowSensitive = item.Secret
              RowBytes = (if item.Secret then 0 else item.Bytes.Length)
              RowSource = item.Producer.Label })

/// Escaped ASCII. Empty for a sensitive row.
let preview (row: Row) : string = row.RowPreview
let sensitive (row: Row) : bool = row.RowSensitive
/// Zero for a sensitive row.
let byteCount (row: Row) : int = row.RowBytes
let source (row: Row) : string = row.RowSource
let representation (_: Row) : string = "text/plain;charset=utf-8"

/// Approve one presented row. Everything is checked again when the client polls. A row whose
/// snapshot was dropped is refused, and the request stays pending.
let choose (prompt: Prompt) (row: Row) : bool =
    let seat = prompt.Caller.Seat
    sweep seat
    if not (isAwaitingChoice prompt) || not (samePrompt row.RowPrompt prompt) then false
    elif row.Slot >= prompt.Snapshot.Length then false
    else
        prompt.Approval <- Some { Chosen = prompt.Snapshot.[row.Slot]; ApprovedAt = seat.Now }
        prompt.Snapshot <- [||] // the other rows no longer matter
        let accepted =
            Powerbox.Reply.respond prompt.Responder
                (fun () -> materialize prompt)
                (fun () -> detach prompt)
        if not accepted then endRequest seat
        accepted

/// Decline a pending prompt. An approved or stale prompt is unaffected.
let dismiss (prompt: Prompt) : unit =
    if isAwaitingChoice prompt then endRequest prompt.Caller.Seat
