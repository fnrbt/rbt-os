/// Paste/1 over one dedicated lane: the portable half, without endpoints or buffers.
/// WindowTransport.PasteWire binds it to the OS.
///
/// Requests carry a serial, from 1 without gaps. Any departure from the protocol ends the
/// lane; a refusal does not. A refusal never says why.
///
///   1 prepare  serial                                   -> accepted or denied
///   2 offer    serial, prepared, sensitive, length +text -> accepted or denied
///   3 request  serial, prepared                         -> accepted or denied
///   4 poll     serial, ticket                           -> pending, denied or delivered +text
///   5 cancel   serial, ticket                           -> accepted or denied
///
/// A reply has the negated operation, then serial, status and text length (0 without text).
/// prepared is the serial of the last prepare, and is good for one offer or request while
/// focus stays where it was. A ticket is the serial of the request which opened it.
module PasteProtocol

let private abi = 0x5041535445573031L // "PASTEW01"

let private prepareId = 1
let private offerId = 2
let private requestId = 3
let private pollId = 4
let private cancelId = 5

let private denied = 0
let private accepted = 1
let private pending = 2
let private delivered = 3

let private lastSerial = 0x7fffffff

// 0 = exhausted: serials never wrap.
let private following serial = if serial = lastSerial then 0 else serial + 1

let private validLength length = length >= 1 && length <= Paste.maxBytes

let private wipe (data: byte[]) : unit =
    if not (isNull data) then
        for i = 0 to data.Length - 1 do data.[i] <- 0uy

// The outcome of one operation, on either side.
type private Answer =
    | Broken                // protocol violation or lost lane; never sent
    | Denied
    | Accepted
    | Waiting
    | Text of byte[]

/// Copy 1..Paste.maxBytes bytes into a new buffer of exactly that length. The caller owns
/// the reference in the result, and borrows the array. None: no memory.
type Pack = byte[] -> Wire.SharedBuffer option

/// Copy out a whole buffer of 1..Paste.maxBytes readable bytes. Borrows the buffer; the
/// array is the caller's. None: any other buffer.
type Unpack = Wire.SharedBuffer -> byte[] option

// ---- the application ----------------------------------------------------------------

type private Proxy = {
    Link: Wire.Transport
    PackText: Pack
    UnpackText: Unpack
    CloseLane: unit -> unit
    mutable Open: bool
    mutable Next: int
    mutable Current: int }   // outstanding ticket, or 0

let private retire (p: Proxy) : unit =
    if p.Open then
        p.Open <- false
        p.Current <- 0
        p.CloseLane ()

// Borrows the reply.
let private readReply (p: Proxy) operation serial (reply: Wire.Frame) : Answer =
    if Wire.abi reply <> abi || Wire.id reply <> -operation || Wire.count reply <> 3 ||
       Wire.word reply 0 <> serial then Broken
    else
        let status = Wire.word reply 1
        let length = Wire.word reply 2
        if status = delivered then
            if operation <> pollId || Wire.kind reply <> 1 || not (validLength length) then Broken
            else
                match p.UnpackText (Wire.buffer reply) with
                | Some data when data.Length = length && Paste.validText data -> Text data
                | Some data ->
                    wipe data
                    Broken
                | None -> Broken
        elif Wire.kind reply <> 0 || length <> 0 then Broken
        elif status = denied then Denied
        elif status = accepted && operation <> pollId then Accepted
        elif status = pending && operation = pollId then Waiting
        else Broken

// One request and its reply. Takes over the payload; both frames are discarded here.
let private exchange (p: Proxy) operation (words: int[]) (payload: Wire.SharedBuffer option) : Answer =
    let serial = p.Next
    let frame = Wire.create abi operation (words.Length + 1)
    Wire.put frame 0 serial
    for i = 0 to words.Length - 1 do Wire.put frame (i + 1) words.[i]
    match payload with
    | Some buffer -> Wire.attachBuffer frame buffer
    | None -> ()
    let reply = if p.Open && serial > 0 then p.Link.Request frame else None
    p.Link.Discard frame
    let answer =
        match reply with
        | None -> Broken
        | Some received ->
            let read = readReply p operation serial received
            p.Link.Discard received
            read
    p.Next <- following serial
    match answer with
    | Broken -> retire p
    | _ -> ()
    answer

// The serial of a fresh prepare, or 0.
let private prepare (p: Proxy) : int =
    if not p.Open then 0
    else
        let serial = p.Next
        match exchange p prepareId [||] None with
        | Accepted -> serial
        | _ -> 0

let private proxyOffer (p: Proxy) (sensitive: bool) (source: byte[]) : bool =
    // The source may change under us, and the server ends a lane that sends bad text.
    let data = Array.copy source
    let prepared = if Paste.validText data then prepare p else 0
    let payload = if prepared > 0 then p.PackText data else None
    let length = data.Length
    wipe data
    match payload with
    | None -> false
    | Some _ ->
        match exchange p offerId [| prepared; (if sensitive then 1 else 0); length |] payload with
        | Accepted -> true
        | _ -> false

let private proxyPoll (p: Proxy) ticket : Paste.Outcome =
    if not p.Open || p.Current <> ticket then Paste.Cancelled
    else
        match exchange p pollId [| ticket |] None with
        | Waiting -> Paste.Pending
        | Text data ->
            p.Current <- 0
            Paste.Delivered data
        | _ ->
            p.Current <- 0
            Paste.Cancelled

let private proxyCancel (p: Proxy) ticket : unit =
    if p.Open && p.Current = ticket then
        p.Current <- 0
        exchange p cancelId [| ticket |] None |> ignore

let private proxyRequest (p: Proxy) : Paste.Ticket option =
    let prepared = prepare p
    if prepared = 0 then None
    else
        let ticket = p.Next
        match exchange p requestId [| prepared |] None with
        | Accepted ->
            p.Current <- ticket
            Some (Paste.makeTicket (fun () -> proxyPoll p ticket) (fun () -> proxyCancel p ticket))
        | _ -> None

/// A client which owns its lane. closeLane runs once: on Paste.close, or on the first
/// lost or malformed reply, after which every operation fails.
let connect (link: Wire.Transport) (pack: Pack) (unpack: Unpack) (closeLane: unit -> unit) : Paste.Client =
    let p = { Link = link; PackText = pack; UnpackText = unpack; CloseLane = closeLane
              Open = true; Next = 1; Current = 0 }
    Paste.makeClient (fun sensitive data -> proxyOffer p sensitive data) (fun () -> proxyRequest p) (fun () -> retire p)

// ---- the compositor -----------------------------------------------------------------

/// The serving end of one lane. It owns its pending ticket, but never the client which
/// resolve returns: that is only borrowed, and never closed here.
[<NoEquality; NoComparison>]
type Server = private {
    Resolve: unit -> Paste.Client option
    PackReply: Pack
    UnpackOffer: Unpack
    mutable Expected: int                // 0 = closed or exhausted
    mutable Prepared: int                // unused prepare of this focus generation, or 0
    mutable Active: Paste.Ticket option
    mutable Ticket: int                  // serial of Active, or 0
    mutable Generation: int64 }

/// resolve returns the clipboard of this lane's window while that window has focus and may
/// use it, and None otherwise.
let createServer (resolve: unit -> Paste.Client option) (pack: Pack) (unpack: Unpack) : Server =
    { Resolve = resolve; PackReply = pack; UnpackOffer = unpack
      Expected = 1; Prepared = 0; Active = None; Ticket = 0; Generation = 0L }

let private dropTicket (s: Server) : unit =
    let ticket = s.Active
    s.Active <- None
    s.Ticket <- 0
    match ticket with
    | Some active -> Paste.cancel active
    | None -> ()

/// Call on every change of focus, even one that returns to the same window. Cancels the
/// pending ticket and voids the last prepare. The lane stays usable.
let invalidate (s: Server) : unit =
    s.Generation <- s.Generation + 1L
    s.Prepared <- 0
    dropTicket s

/// Idempotent. Every later request is refused as a violation.
let closeServer (s: Server) : unit =
    s.Expected <- 0
    invalidate s

// The authorized client, unless focus moved while it was being resolved.
let private current (s: Server) : Paste.Client option =
    let generation = s.Generation
    match s.Resolve () with
    | Some client when s.Generation = generation -> Some client
    | _ ->
        invalidate s
        None

// Uses up the prepare, whether or not it is the one quoted.
let private claim (s: Server) quoted : bool =
    let prepared = s.Prepared
    s.Prepared <- 0
    prepared <> 0 && prepared = quoted

let private onPrepare (s: Server) serial : Answer =
    s.Prepared <- 0
    match current s with
    | Some _ ->
        s.Prepared <- serial
        Accepted
    | None -> Denied

let private onOffer (s: Server) (frame: Wire.Frame) : Answer =
    if not (claim s (Wire.word frame 1)) then Denied
    else
        match current s with
        | None -> Denied
        | Some client ->
            match s.UnpackOffer (Wire.buffer frame) with
            | None -> Broken
            | Some data ->
                let answer =
                    if data.Length <> Wire.word frame 3 || not (Paste.validText data) then Broken
                    elif Paste.offer client (Wire.word frame 2 = 1) data then Accepted
                    else Denied
                wipe data
                answer

let private onRequest (s: Server) serial quoted : Answer =
    if not (claim s quoted) || s.Active.IsSome then Denied
    else
        match current s with
        | None -> Denied
        | Some client ->
            let generation = s.Generation
            match Paste.request client with
            | None -> Denied
            | Some ticket when s.Generation <> generation ->
                Paste.cancel ticket
                Denied
            | Some ticket ->
                s.Active <- Some ticket
                s.Ticket <- serial
                Accepted

let private onPoll (s: Server) quoted : Answer =
    match s.Active with
    | Some ticket when s.Ticket = quoted ->
        if (current s).IsNone then Denied
        else
            let generation = s.Generation
            match Paste.poll ticket with
            | Paste.Pending -> if s.Generation = generation then Waiting else Denied
            | Paste.Cancelled ->
                dropTicket s
                Denied
            | Paste.Delivered data ->
                dropTicket s
                if s.Generation = generation && Paste.validText data then Text data
                else
                    wipe data
                    Denied
    | _ -> Denied

let private onCancel (s: Server) quoted : Answer =
    if s.Ticket <> quoted then Denied
    else
        dropTicket s
        Accepted

// The one valid form of each operation, with the serial that is due.
let private wellFormed (s: Server) (frame: Wire.Frame) : bool =
    let operation = Wire.id frame
    let words = if operation = prepareId then 1 elif operation = offerId then 4 else 2
    let kind = if operation = offerId then 1 else 0
    Wire.abi frame = abi && operation >= prepareId && operation <= cancelId &&
    Wire.count frame = words && Wire.kind frame = kind &&
    s.Expected > 0 && Wire.word frame 0 = s.Expected &&
    // Whatever is quoted must be an earlier serial.
    (words = 1 || (Wire.word frame 1 > 0 && Wire.word frame 1 < s.Expected)) &&
    (operation <> offerId ||
     ((Wire.word frame 2 = 0 || Wire.word frame 2 = 1) && validLength (Wire.word frame 3)))

let private reply operation serial status length : Wire.Frame =
    let frame = Wire.create abi -operation 3
    Wire.put frame 0 serial
    Wire.put frame 1 status
    Wire.put frame 2 length
    frame

/// Serve one request. The caller keeps and discards the request, and owns the reply, which
/// it must discard whether or not it was sent. None: a violation has closed this server,
/// and the caller must close the lane.
let serve (s: Server) (frame: Wire.Frame) : Wire.Frame option =
    if not (wellFormed s frame) then
        closeServer s
        None
    else
        let operation = Wire.id frame
        let serial = s.Expected
        s.Expected <- following serial
        let answer =
            if operation = prepareId then onPrepare s serial
            elif operation = offerId then onOffer s frame
            elif operation = requestId then onRequest s serial (Wire.word frame 1)
            elif operation = pollId then onPoll s (Wire.word frame 1)
            else onCancel s (Wire.word frame 1)
        match answer with
        | Broken ->
            closeServer s
            None
        | Denied -> Some (reply operation serial denied 0)
        | Accepted -> Some (reply operation serial accepted 0)
        | Waiting -> Some (reply operation serial pending 0)
        | Text data ->
            // A delivered array is ours: the only copy left is the one in the reply.
            let packed = s.PackReply data
            let length = data.Length
            wipe data
            match packed with
            | Some buffer ->
                let result = reply operation serial delivered length
                Wire.attachBuffer result buffer
                Some result
            | None -> Some (reply operation serial denied 0)
