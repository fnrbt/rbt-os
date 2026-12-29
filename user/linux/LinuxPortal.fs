module LinuxPortal

// Host side of one VM's System Linux portal streams (vsock port 5001, RCT1 frames).
//
// All authority comes from the clients that trusted launch code passes to
// `createSession`. The guest never names a path, an identity or a right, and it
// is checked here in full even if it bypasses its own shim.
//
// The first service a stream uses (file open, file save, URI or clipboard) is the
// only one it can use. A file stream carries one request: start, poll until the
// user chooses, then use the chosen object. Every file error is terminal.
//
// The session's file client is spent by the first valid file start on any stream.
// It belongs to that stream alone and ends with it; no other stream gets one.
//
// Caller contract:
//  - call createSession once per VM;
//  - when feedSlot returns false, reset the mux stream and call closeSlot;
//  - call closeSlot whenever a mux stream resets or disconnects, before its slot
//    is reused (it is idempotent);
//  - call reset when the VM stops or resets, along with its mux streams.

type private PasteLink = (uint16 -> (string * string)[] -> bool * string) * (unit -> unit)

type private Route =
    | Unbound
    | FileRoute of uint16
    | UriRoute of LinuxCompartments.PortalSession
    | PasteRoute

type private FileState =
    | Unstarted
    | Waiting of Powerbox.Ticket
    | Reading of VfsScope.Document
    | Saving of VfsScope.SaveTarget * VfsScope.Draft
    | Finished

// One stream generation.
type private Stream = {
    Decoder: HvVsock.Rct1Decoder
    ClaimFiles: unit -> Powerbox.Client option
    IssuePaste: (unit -> PasteLink) option
    mutable Route: Route
    mutable File: FileState
    mutable Client: Powerbox.Client option
    mutable Paste: PasteLink option
    mutable Closed: bool
}

/// The portal authority and streams of one VM.
type Session = private {
    mutable Files: Powerbox.Client option // until claimed
    mutable OpenPaste: (unit -> PasteLink) option
    mutable ClosePaste: (unit -> unit) option
    Slots: Stream option[] // by mux slot
}

let private MAX_PAYLOAD = 65536
let private MAX_FILE_PAYLOAD = 8448
let private MAX_IO_BYTES = 4096
let private MAX_QUOTES = 12 // three key/value pairs, the most any request has
let private MAX_INT64 = 0x7FFFFFFFFFFFFFFFL

let private PENDING_JSON = "{\"state\":\"pending\"}"
let private STAGED_JSON = "{\"state\":\"staged\"}"

// ---------------------------------------------------------------------------
// Request fields
// ---------------------------------------------------------------------------

// The quote count is bounded first: the parser is quadratic in the key count.
let private parseFields (maxBytes: int) (payload: byte[]) : (string * string)[] option =
    if payload.Length > maxBytes then None
    else
        let mutable quotes = 0
        let mutable i = 0
        while i < payload.Length && quotes <= MAX_QUOTES do
            if payload.[i] = 34uy then quotes <- quotes + 1
            i <- i + 1
        if quotes > MAX_QUOTES then None
        else
            match HvVsock.rct1ParseFlatStringJson payload false with
            | Ok fields -> Some fields
            | Error _ -> None

// Value of a key, or "" when absent; no accepted field has an empty value.
let private field (fields: (string * string)[]) (key: string) : string =
    let mutable found = ""
    let mutable i = 0
    while i < fields.Length do
        let (k, v) = fields.[i]
        if k = key then found <- v
        i <- i + 1
    found

// Canonical nonnegative decimal up to the int64 maximum; -1 for anything else.
let private parseDecimal (s: string) : int64 =
    let n = s.Length
    if n = 0 || n > 19 || (n > 1 && s.[0] = '0') then -1L
    else
        let mutable value = 0L
        let mutable i = 0
        while value >= 0L && i < n do
            let digit = int s.[i] - 48
            if digit < 0 || digit > 9 then value <- -1L
            elif value > (MAX_INT64 - int64 digit) / 10L then value <- -1L
            else value <- value * 10L + int64 digit
            i <- i + 1
        value

let private hexDigit (nibble: int) : char =
    if nibble < 10 then char (48 + nibble) else char (87 + nibble)

// Lowercase only; -1 for anything else.
let private hexValue (ch: char) : int =
    let c = int ch
    if c >= 48 && c <= 57 then c - 48
    elif c >= 97 && c <= 102 then c - 87
    else -1

let private encodeHex (data: byte[]) : string =
    let chars = Array.zeroCreate<char> (data.Length * 2)
    let mutable i = 0
    while i < data.Length do
        let b = int data.[i] &&& 0xFF
        chars.[i * 2] <- hexDigit (b >>> 4)
        chars.[i * 2 + 1] <- hexDigit (b &&& 0xF)
        i <- i + 1
    System.String(chars)

let private decodeHex (hex: string) : byte[] option =
    let n = hex.Length / 2
    if n < 1 || n > MAX_IO_BYTES || n * 2 <> hex.Length then None
    else
        let out = Array.zeroCreate<byte> n
        let mutable i = 0
        let mutable ok = true
        while ok && i < n do
            let hi = hexValue hex.[i * 2]
            let lo = hexValue hex.[i * 2 + 1]
            if hi < 0 || lo < 0 then ok <- false
            else
                out.[i] <- byte (hi * 16 + lo)
                i <- i + 1
        if ok then Some out else None

// ---------------------------------------------------------------------------
// Lifetime
// ---------------------------------------------------------------------------

// Drop everything the stream holds. Each field is cleared before foreign code
// runs, so a re-entrant call finds nothing left to release.
let private release (s: Stream) : unit =
    let file = s.File
    s.File <- Finished
    match file with
    | Unstarted | Finished -> ()
    | Waiting ticket -> Powerbox.cancel ticket
    | Reading document -> VfsScope.closeDocument document
    | Saving (target, draft) ->
        VfsScope.abortDraft draft
        VfsScope.closeSaveTarget target
    match s.Client with
    | Some client ->
        s.Client <- None
        Powerbox.close client
    | None -> ()
    match s.Paste with
    | Some (_, disconnect) ->
        s.Paste <- None
        disconnect ()
    | None -> ()

let private fail (s: Stream) (reason: string) : bool * string =
    release s
    (false, reason)

let private errorCode (error: VfsScope.ScopeError) : string =
    match error with
    | VfsScope.Revoked -> "revoked"
    | VfsScope.Denied -> "denied"
    | VfsScope.QuotaExceeded -> "quota_exceeded"
    | VfsScope.EntryLimitExceeded -> "entry_limit_exceeded"
    | VfsScope.NotFound -> "not_found"
    | VfsScope.AlreadyExists -> "already_exists"
    | VfsScope.Unsupported -> "unsupported"
    | VfsScope.Changed -> "changed"
    | VfsScope.Conflict -> "conflict"
    | VfsScope.Uncertain -> "uncertain"
    | VfsScope.Closed -> "closed"
    | VfsScope.InvalidRange -> "invalid_range"
    | _ -> "backend_error"

// ---------------------------------------------------------------------------
// File requests
// ---------------------------------------------------------------------------

let private startFile (s: Stream) (kind: uint16) : bool * string =
    match s.ClaimFiles () with
    | None -> fail s "unsupported"
    | Some client ->
        s.Client <- Some client
        let wanted =
            if kind = HvVsock.RCT1_PORTAL_FILE_SAVE then Powerbox.SaveAs
            else Powerbox.OpenDocument
        match Powerbox.request client wanted with
        | VfsScope.Ok ticket ->
            s.File <- Waiting ticket
            (true, PENDING_JSON)
        | VfsScope.Err e -> fail s (errorCode e)

// A selection of the wrong kind is closed, never used.
let private acceptSelection (s: Stream) (kind: uint16) (selection: Powerbox.Selection) : bool * string =
    match selection with
    | Powerbox.SelectedDocument document ->
        s.File <- Reading document
        if kind = HvVsock.RCT1_PORTAL_FILE_OPEN then (true, "{\"state\":\"document\"}")
        else fail s "backend_error"
    | Powerbox.SelectedTarget target ->
        if kind <> HvVsock.RCT1_PORTAL_FILE_SAVE then
            VfsScope.closeSaveTarget target
            fail s "backend_error"
        else
            match VfsScope.beginSave target with
            | VfsScope.Ok draft ->
                s.File <- Saving (target, draft)
                (true, "{\"state\":\"save\"}")
            | VfsScope.Err e ->
                VfsScope.closeSaveTarget target
                fail s (errorCode e)
    | _ -> fail s "backend_error" // closing the client invalidates the object

let private pollFile (s: Stream) (kind: uint16) (ticket: Powerbox.Ticket) : bool * string =
    match Powerbox.poll ticket with
    | Powerbox.Pending -> (true, PENDING_JSON)
    | Powerbox.Cancelled -> fail s "cancelled"
    | Powerbox.Failed e -> fail s (errorCode e)
    | Powerbox.Granted selection -> acceptSelection s kind selection

let private readFile (s: Stream) (document: VfsScope.Document) (offset: int64) (count: int64) : bool * string =
    if offset < 0L || count < 1L || count > int64 MAX_IO_BYTES || offset > MAX_INT64 - count then
        fail s "invalid_range"
    else
        match VfsScope.readDocument document offset (int count) with
        | VfsScope.Ok data ->
            if int64 data.Length > count then fail s "backend_error"
            else (true, "{\"data\":\"" + encodeHex data + "\"}")
        | VfsScope.Err e -> fail s (errorCode e)

let private staged (s: Stream) (result: VfsScope.ScopeResult<unit>) : bool * string =
    match result with
    | VfsScope.Ok () -> (true, STAGED_JSON)
    | VfsScope.Err e -> fail s (errorCode e)

let private writeFile (s: Stream) (draft: VfsScope.Draft) (offset: int64) (hex: string) : bool * string =
    match decodeHex hex with
    | None -> fail s "invalid_request"
    | Some data ->
        if offset < 0L || offset > MAX_INT64 - int64 data.Length then fail s "invalid_range"
        else staged s (VfsScope.writeDraft draft offset data)

let private truncateFile (s: Stream) (draft: VfsScope.Draft) (size: int64) : bool * string =
    if size < 0L then fail s "invalid_range"
    else staged s (VfsScope.truncateDraft draft size)

let private commitFile (s: Stream) (target: VfsScope.SaveTarget) (draft: VfsScope.Draft) : bool * string =
    match VfsScope.commitDraft draft with
    | VfsScope.Ok () ->
        // The draft is spent, so it is not aborted.
        s.File <- Finished
        VfsScope.closeSaveTarget target
        release s
        (true, "{\"state\":\"committed\"}")
    | VfsScope.Err e -> fail s (errorCode e)

// The parser rejects duplicate keys, so the right number of fields with every
// required key present leaves no room for an extra one. An absent key reads as
// "", which no number, hex string or op accepts.
let private fileRequest (s: Stream) (kind: uint16) (fields: (string * string)[]) : bool * string =
    let count = fields.Length
    let op = field fields "op"
    match s.File with
    | Finished -> fail s "closed"
    | Unstarted ->
        if count = 0 then startFile s kind else fail s "invalid_request"
    | _ when count = 1 && op = "cancel" ->
        release s
        (true, "{\"state\":\"closed\"}")
    | Waiting ticket ->
        if count = 1 && op = "poll" then pollFile s kind ticket
        else fail s "invalid_request"
    | Reading document ->
        if count = 3 && op = "read" then
            readFile s document (parseDecimal (field fields "offset")) (parseDecimal (field fields "count"))
        else fail s "invalid_request"
    | Saving (target, draft) ->
        if count = 3 && op = "write" then
            writeFile s draft (parseDecimal (field fields "offset")) (field fields "data")
        elif count = 2 && op = "truncate" then
            truncateFile s draft (parseDecimal (field fields "size"))
        elif count = 1 && op = "commit" then commitFile s target draft
        else fail s "invalid_request"

let private fileFrame (s: Stream) (kind: uint16) (frame: HvVsock.Rct1Frame) : bool * string =
    match s.File with
    | Finished -> fail s "closed"
    | _ ->
        if frame.MsgType <> kind then fail s "invalid_request"
        else
            match parseFields MAX_FILE_PAYLOAD frame.Payload with
            | Some fields -> fileRequest s kind fields
            | None -> fail s "invalid_request"

// ---------------------------------------------------------------------------
// URI and clipboard requests
// ---------------------------------------------------------------------------

let private uriFrame (session: LinuxCompartments.PortalSession) (frame: HvVsock.Rct1Frame) : bool * string =
    if frame.MsgType <> HvVsock.RCT1_PORTAL_OPEN_URI then (false, "invalid_request")
    else
        match parseFields MAX_PAYLOAD frame.Payload with
        | Some fields -> LinuxCompartments.handlePortalRequest session frame.MsgType fields
        | None -> (false, "invalid_request")

let private isPasteType (msgType: uint16) : bool =
    msgType = HvVsock.RCT1_PORTAL_CLIPBOARD_GET || msgType = HvVsock.RCT1_PORTAL_CLIPBOARD_SET

let private pasteFrame (s: Stream) (frame: HvVsock.Rct1Frame) : bool * string =
    match s.Paste with
    | None -> (false, (if s.IssuePaste.IsSome then "closed" else "unsupported"))
    | Some (request, _) ->
        if not (isPasteType frame.MsgType) then fail s "invalid_request"
        else
            match parseFields MAX_PAYLOAD frame.Payload with
            | Some fields -> request frame.MsgType fields
            | None -> fail s "invalid_request"

// ---------------------------------------------------------------------------
// Dispatch
// ---------------------------------------------------------------------------

let private bindRoute (s: Stream) (msgType: uint16) : unit =
    if msgType = HvVsock.RCT1_PORTAL_FILE_OPEN || msgType = HvVsock.RCT1_PORTAL_FILE_SAVE then
        s.Route <- FileRoute msgType
    elif msgType = HvVsock.RCT1_PORTAL_OPEN_URI then
        s.Route <- UriRoute (LinuxCompartments.createPortalSession ())
    elif isPasteType msgType then
        s.Route <- PasteRoute
        match s.IssuePaste with
        | Some issue ->
            s.Paste <- Some (issue ())
            // Opening may have closed the stream; never use the connection then.
            if s.Closed then release s
        | None -> ()

let private dispatch (s: Stream) (frame: HvVsock.Rct1Frame) : bool * string =
    match s.Route with
    | Unbound -> bindRoute s frame.MsgType
    | _ -> ()
    match s.Route with
    | Unbound -> (false, "unsupported")
    | FileRoute kind -> fileFrame s kind frame
    | UriRoute session -> uriFrame session frame
    | PasteRoute -> pasteFrame s frame

let private send (emit: byte[] -> unit) (reply: bool * string) : unit =
    let (ok, text) = reply
    let encoded = if ok then HvVsock.rct1EncodeOk text else HvVsock.rct1EncodeErr text
    match encoded with
    | Some bytes -> emit bytes
    | None -> ()

// Take the session's file client. It leaves the session before anything uses it,
// so no two streams can hold it.
let private claimFiles (session: Session) : Powerbox.Client option =
    let files = session.Files
    session.Files <- None
    files

let private create (session: Session) : Stream =
    { Decoder = HvVsock.createRct1Decoder MAX_PAYLOAD
      ClaimFiles = (fun () -> claimFiles session)
      IssuePaste = session.OpenPaste
      Route = Unbound
      File = Unstarted
      Client = None
      Paste = None
      Closed = false }

// End the stream: cancel a pending choice, abort an uncommitted save and release
// every grant.
let private close (s: Stream) : unit =
    s.Closed <- true
    release s

// Decode raw stream bytes and emit one encoded reply per complete request.
// False means the stream is closed or its framing is broken; everything it held
// is already released.
let private feed (s: Stream) (data: byte[]) (off: int) (len: int) (emit: byte[] -> unit) : bool =
    if s.Closed then false
    elif off < 0 || len < 0 || off > data.Length - len then
        close s
        false
    else
        let stop = off + len
        let mutable pos = off
        while not s.Closed && pos < stop do
            // The decoder refuses input beyond one maximal frame, so give it only
            // what fits. A partial frame always leaves room for its next byte.
            let room = HvVsock.RCT1_HEADER_SIZE + MAX_PAYLOAD - s.Decoder.BufLen
            let take = if stop - pos < room then stop - pos else room
            match HvVsock.rct1Feed s.Decoder data pos take with
            | Error reason ->
                close s
                send emit (false, reason)
            | Ok frames ->
                pos <- pos + take
                let mutable i = 0
                while not s.Closed && i < frames.Length do
                    let reply = dispatch s frames.[i]
                    // A callback may have closed the stream before its result
                    // was stored; release that too.
                    if s.Closed then release s
                    else send emit reply
                    i <- i + 1
        not s.Closed

// ---------------------------------------------------------------------------
// Session
// ---------------------------------------------------------------------------

/// Take ownership of one VM's portal authority. An absent argument makes that
/// service unsupported. `files` serves one file request in the VM's lifetime.
/// `paste` is (open, close): open runs once per clipboard stream, on its first
/// clipboard request, and returns that stream's own callbacks; close ends the
/// VM's paste client.
let createSession
    (files: Powerbox.Client option)
    (paste: ((unit -> (uint16 -> (string * string)[] -> bool * string) * (unit -> unit)) * (unit -> unit)) option)
    : Session =
    let slots : Stream option[] = Array.create HvVsock.maxStreams None
    match paste with
    | Some (openStream, closeClient) ->
        { Files = files; OpenPaste = Some openStream; ClosePaste = Some closeClient; Slots = slots }
    | None ->
        { Files = files; OpenPaste = None; ClosePaste = None; Slots = slots }

let private slotStream (session: Session) (slot: int) : Stream option =
    if slot < 0 || slot >= session.Slots.Length then None else session.Slots.[slot]

/// Whether the slot holds a stream that can still take bytes. False before the
/// slot's first bytes.
let isOpen (session: Session) (slot: int) : bool =
    match slotStream session slot with
    | Some s -> not s.Closed
    | None -> false

/// Feed raw bytes from a mux slot; its first bytes start a stream. Emits one
/// encoded reply per complete request. False means the stream is closed or its
/// framing is broken: it holds nothing, and refuses all input until closeSlot.
let feedSlot (session: Session) (slot: int) (data: byte[]) (off: int) (len: int) (emit: byte[] -> unit) : bool =
    if slot < 0 || slot >= session.Slots.Length then false
    else
        match session.Slots.[slot] with
        | Some s -> feed s data off len emit
        | None ->
            if len = 0 then off >= 0 && off <= data.Length
            else
                let s = create session
                session.Slots.[slot] <- Some s
                feed s data off len emit

/// End the slot's stream, if any, and free the slot for a new one. A file client
/// the stream claimed is closed, not returned to the session.
let closeSlot (session: Session) (slot: int) : unit =
    match slotStream session slot with
    | Some s ->
        session.Slots.[slot] <- None
        close s
    | None -> ()

/// End every stream, then the unclaimed file client, then the paste client.
/// Idempotent. Streams started later can only open URIs.
let reset (session: Session) : unit =
    // Take everything before foreign code runs, so a re-entrant call can neither
    // use the old authority nor close the paste client ahead of its streams.
    let files = claimFiles session
    let closePaste = session.ClosePaste
    session.OpenPaste <- None
    session.ClosePaste <- None
    let count = session.Slots.Length
    let streams : Stream option[] = Array.create count None
    let mutable i = 0
    while i < count do
        match session.Slots.[i] with
        | Some s ->
            s.Closed <- true
            streams.[i] <- Some s
            session.Slots.[i] <- None
        | None -> ()
        i <- i + 1
    i <- 0
    while i < count do
        match streams.[i] with
        | Some s -> release s
        | None -> ()
        i <- i + 1
    match files with
    | Some client -> Powerbox.close client
    | None -> ()
    match closePaste with
    | Some closeClient -> closeClient ()
    | None -> ()
