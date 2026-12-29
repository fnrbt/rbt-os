// Paste/1 over real frames: the production client and server around the production clipboard.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_paste_wire.fsx
#load "../lib/protocols/Wire.fs"
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../lib/graphics/PasteWire.fs"

open System
open System.Collections.Generic

let mutable passed = 0
let check label ok = if ok then passed <- passed + 1 else failwithf "FAIL [%s]" label
let need label value = match value with Some v -> v | None -> failwithf "FAIL [%s]" label
let utf8 (text: string) = Text.Encoding.UTF8.GetBytes text

// ---- Fixture: buffers, lanes and focus, which the OS otherwise provides ---------------

/// One process's references. Using or discarding a grant it does not hold is a failure, so
/// each grant must be discarded exactly once.
type Table(first: int) =
    let buffers = Dictionary<int, byte[]>()
    let channels = HashSet<int64>()
    let mutable next = first
    member _.Live = buffers.Count + channels.Count
    /// Any size, even one that no honest sender would use.
    member _.Grant(data: byte[]) : Wire.SharedBuffer =
        let handle = next
        next <- next + 1
        buffers.[handle] <- Array.copy data
        Wire.wrapBuffer handle
    member _.GrantChannel() : Wire.Channel<unit> =
        let send = int64 next
        next <- next + 1
        channels.Add send |> ignore
        Wire.wrapChannel<unit> send (send + 1000000L)
    member _.Read(buffer: Wire.SharedBuffer) : byte[] = Array.copy buffers.[Wire.handle buffer]
    member this.Pack(data: byte[]) : Wire.SharedBuffer option =
        if data.Length >= 1 && data.Length <= Paste.maxBytes then Some (this.Grant data) else None
    member this.Unpack(buffer: Wire.SharedBuffer) : byte[] option =
        let data = this.Read buffer
        if data.Length >= 1 && data.Length <= Paste.maxBytes then Some data else None
    /// Leaves the frame as it was, so that a second discard is caught.
    member _.Discard(frame: Wire.Frame) : unit =
        let held =
            match Wire.kind frame with
            | 0 -> true
            | 1 -> buffers.Remove(Wire.handle (Wire.buffer frame))
            | _ ->
                let struct (send, _) = Wire.tickets (Wire.channel<unit> frame)
                channels.Remove send
        if not held then failwith "FAIL [grant discarded twice]"

let tables = List<Table>()
let newTable first =
    let table = Table(first)
    tables.Add table
    table

type Grant =
    | Nothing
    | Bytes of byte[]
    | Endpoints

let makeFrame (table: Table) (abi: int64) (id: int) (words: int[]) (grant: Grant) : Wire.Frame =
    let frame = Wire.create abi id words.Length
    for i = 0 to words.Length - 1 do Wire.put frame i words.[i]
    match grant with
    | Nothing -> ()
    | Bytes data -> Wire.attachBuffer frame (table.Grant data)
    | Endpoints -> Wire.attachChannel frame (table.GrantChannel())
    frame

/// Deliver a copy which holds its own reference.
let deliver (source: Table) (target: Table) (frame: Wire.Frame) : Wire.Frame =
    let words = Array.init (Wire.count frame) (Wire.word frame)
    let grant = if Wire.kind frame = 1 then Bytes (source.Read (Wire.buffer frame)) else Nothing
    makeFrame target (Wire.abi frame) (Wire.id frame) words grant

/// Carries one request, given the honest way to do it.
type Route = (Wire.Frame -> Wire.Frame option) -> Wire.Frame -> Wire.Frame option

type Lane(resolve: unit -> Paste.Client option) =
    let near = newTable 1
    let far = newTable 1000
    let server = PasteProtocol.createServer resolve far.Pack far.Unpack
    let mutable route : Route = fun go frame -> go frame
    let mutable requests = 0
    let mutable closes = 0
    let serve (frame: Wire.Frame) : Wire.Frame option =
        let reply = PasteProtocol.serve server frame
        far.Discard frame
        reply
    let forward (frame: Wire.Frame) : Wire.Frame option =
        match serve (deliver near far frame) with
        | None -> None
        | Some reply ->
            let received = deliver far near reply
            far.Discard reply
            Some received
    let link : Wire.Transport =
        { Send = fun _ -> false
          Request = fun frame ->
              requests <- requests + 1
              route forward frame
          Discard = fun frame -> near.Discard frame }
    let client =
        PasteProtocol.connect link near.Pack near.Unpack (fun () ->
            closes <- closes + 1
            PasteProtocol.closeServer server)
    member _.Near = near
    member _.Far = far
    member _.Server = server
    member _.Client = client
    member _.Requests = requests
    member _.Closes = closes
    member _.Route with set (value: Route) = route <- value
    /// Serve a frame made in Far. The caller discards the reply.
    member _.Serve(frame: Wire.Frame) : Wire.Frame option = serve frame

type Desk = {
    Seat: PasteService.Seat
    mutable Focused: int
    mutable Lanes: Lane list
    mutable Resolving: unit -> unit }   // runs while a lane asks for its clipboard

/// One VM window. Client is all the guest has; Clipboard is what its server borrows.
type App = {
    Desk: Desk
    Number: int
    Binding: PasteService.Binding
    Clipboard: Paste.Client
    Lane: Lane
    Client: Paste.Client }

let newDesk () : Desk =
    { Seat = PasteService.create (fun () -> 1000L); Focused = 0; Lanes = []; Resolving = ignore }

/// Every VM has the same label.
let join (desk: Desk) : App =
    let number = desk.Lanes.Length + 1
    let binding = PasteService.connect desk.Seat "vm"
    let clipboard = PasteService.client binding
    let lane =
        Lane(fun () ->
            desk.Resolving ()
            if desk.Focused = number then Some clipboard else None)
    desk.Lanes <- lane :: desk.Lanes
    { Desk = desk; Number = number; Binding = binding
      Clipboard = clipboard; Lane = lane; Client = lane.Client }

let focus (app: App) : unit =
    for lane in app.Desk.Lanes do PasteProtocol.invalidate lane.Server
    app.Desk.Focused <- app.Number
    PasteService.focus app.Binding "editor"

// ---- Steps ----------------------------------------------------------------------------

let copy (app: App) text = check "focused offer accepted" (Paste.offer app.Client false (utf8 text))
let ask (app: App) = Paste.request app.Client |> need "focused request accepted"
let isPending ticket = Paste.poll ticket = Paste.Pending
let isCancelled ticket = Paste.poll ticket = Paste.Cancelled
let delivers ticket text = Paste.poll ticket = Paste.Delivered (utf8 text)

let prompt (desk: Desk) = PasteService.next desk.Seat |> need "prompt shown"
let noPrompt (desk: Desk) = (PasteService.next desk.Seat).IsNone

/// The user picks the row which shows this text.
let approve (desk: Desk) text =
    let shown = prompt desk
    let row =
        PasteService.rows shown true
        |> Array.tryFind (fun row -> PasteService.preview row = text)
        |> need "row shown"
    check "row approved" (PasteService.choose shown row)

/// Everything the user could paste, newest first. Goes around the lane, so it also proves
/// that the borrowed clipboard is open and has no request left.
let history (app: App) : string[] =
    let ticket = Paste.request app.Clipboard |> need "borrowed clipboard is open and idle"
    let shown = PasteService.rows (prompt app.Desk) true |> Array.map PasteService.preview
    Paste.cancel ticket
    shown

/// A focused VM on a desk which already holds "kept". Its lane is unused.
let ready () : App =
    let app = join (newDesk ())
    focus app
    check "seeded" (Paste.offer app.Clipboard false (utf8 "kept"))
    app

/// The client has given up its lane, once, and taken the pending request with it.
let checkEnded label (app: App) =
    check (label + ": lane closed") (app.Lane.Closes = 1)
    check (label + ": prompt withdrawn") (noPrompt app.Desk)
    let sent = app.Lane.Requests
    check (label + ": later offer fails") (not (Paste.offer app.Client false (utf8 "late")))
    check (label + ": later request fails") (Paste.request app.Client).IsNone
    check (label + ": nothing more is sent") (app.Lane.Requests = sent)
    Paste.close app.Client
    check (label + ": closed only once") (app.Lane.Closes = 1)
    check (label + ": late text not stored") (not (Array.contains "late" (history app)))

/// Act once, after the client sends this operation and before the server sees it.
let before operation (act: unit -> unit) (app: App) =
    app.Lane.Route <- fun go frame ->
        if Wire.id frame = operation then
            app.Lane.Route <- fun go frame -> go frame
            act ()
        go frame

let abi = 0x5041535445573031L // "PASTEW01"

/// The server's answer to a handmade request: status and text. None: the lane has ended.
let rawAs tag (app: App) operation (words: int[]) grant : (int * byte[]) option =
    let far = app.Lane.Far
    match app.Lane.Serve (makeFrame far tag operation words grant) with
    | None -> None
    | Some reply ->
        let status = Wire.word reply 1
        let text = if Wire.kind reply = 1 then far.Read (Wire.buffer reply) else [||]
        check "reply is well formed"
            (Wire.abi reply = abi && Wire.id reply = -operation && Wire.count reply = 3 &&
             Wire.word reply 0 = words.[0] && Wire.word reply 2 = text.Length &&
             Wire.kind reply = (if status = 3 then 1 else 0))
        far.Discard reply
        Some (status, text)

let raw app operation words grant = rawAs abi app operation words grant

let denied : (int * byte[]) option = Some (0, [||])
let accepted : (int * byte[]) option = Some (1, [||])
let pending : (int * byte[]) option = Some (2, [||])

// ---- Lanes and seats ------------------------------------------------------------------

let equalLabels () =
    let desk = newDesk ()
    let a = join desk
    let b = join desk
    focus a
    copy a "from a"
    check "background offer denied" (not (Paste.offer b.Client false (utf8 "stolen")))
    check "background request denied" (Paste.request b.Client).IsNone
    focus b
    copy b "from b"
    let ticket = ask b
    check "nothing before approval" (isPending ticket)
    let shown = prompt desk
    check "prompt belongs to the asking VM"
        (PasteService.sameBinding shown b.Binding && not (PasteService.sameBinding shown a.Binding))
    check "refused offer left no trace"
        (PasteService.rows shown true |> Array.map PasteService.preview = [| "from b"; "from a" |])

    // The other VM, and a refused second request, leave the pending one alone.
    check "background request denied while pending" (Paste.request a.Client).IsNone
    check "second request denied" (Paste.request b.Client).IsNone
    Paste.close a.Client
    check "request survives refusals and another VM closing" (isPending ticket)

    approve desk "from a"
    check "the chosen text arrives, not the latest" (delivers ticket "from a")
    check "delivered once" (isCancelled ticket)
    check "refusals keep the lane" (b.Lane.Closes = 0)
    copy b "again"

let separateSeats () =
    let a = join (newDesk ())
    let b = join (newDesk ())
    focus a
    focus b
    copy a "seat a"
    let first = ask a
    let second = ask b
    let otherPrompt = prompt b.Desk
    check "other seat shows nothing" (Array.isEmpty (PasteService.rows otherPrompt true))
    let row = (PasteService.rows (prompt a.Desk) true).[0]
    check "row is no use on another seat" (not (PasteService.choose otherPrompt row))
    approve a.Desk "seat a"
    check "approval stays on its seat" (isPending second)
    check "own seat delivers" (delivers first "seat a")
    focus a
    check "focus on one seat spares the other" (isPending second)

/// Serial numbers are small and guessable, so they must mean nothing on another lane.
let quotedAcrossLanes () =
    let a = ready ()
    let b = join a.Desk
    check "prepare" (raw a 1 [| 1 |] Nothing = accepted)
    check "request" (raw a 3 [| 2; 1 |] Nothing = accepted)
    for serial in 1 .. 2 do
        check "background prepare denied" (raw b 1 [| serial |] Nothing = denied)
    check "foreign prepare denied" (raw b 3 [| 3; 1 |] Nothing = denied)
    check "foreign poll denied" (raw b 4 [| 4; 2 |] Nothing = denied)
    check "foreign cancel denied" (raw b 5 [| 5; 2 |] Nothing = denied)
    check "owner still pending" (raw a 4 [| 3; 2 |] Nothing = pending)

// ---- Focus ----------------------------------------------------------------------------

let moves : (string * (App -> App -> unit)) list = [
    "to an equal label", (fun _ peer -> focus peer)
    "away and back", (fun app peer -> focus peer; focus app)
    "away and back during authorization", (fun app peer ->
        app.Desk.Resolving <- fun () ->
            app.Desk.Resolving <- ignore
            focus peer
            focus app) ]

let focusAfterPrepare () =
    for (name, move) in moves do
        let app = ready ()
        let peer = join app.Desk
        before 2 (fun () -> move app peer) app
        check (name + ": prepared offer denied") (not (Paste.offer app.Client false (utf8 "moved")))
        focus app
        before 3 (fun () -> move app peer) app
        check (name + ": prepared request denied") (Paste.request app.Client).IsNone
        check (name + ": no prompt for anyone") (noPrompt app.Desk)
        focus peer
        check (name + ": offer stored for nobody") (history peer = [| "kept" |])
        focus app
        copy app "fresh"
        check (name + ": lane still usable") (app.Lane.Closes = 0)

let focusAfterApproval () =
    for (name, move) in moves do
        let app = ready ()
        let peer = join app.Desk
        let ticket = ask app
        approve app.Desk "kept"
        move app peer
        check (name + ": approval void") (isCancelled ticket)
        focus peer
        check (name + ": approval not inherited") (isPending (ask peer))

let staleTickets () =
    for (name, useStale) in [ "poll", (fun t -> check "stale poll" (isCancelled t)); "cancel", Paste.cancel ] do
        let app = ready ()
        let stale = ask app
        focus app
        let current = ask app
        useStale stale
        check ("newer request survives stale " + name) (isPending current)
        approve app.Desk "kept"
        check ("newer request delivers after stale " + name) (delivers current "kept")

// ---- Endings --------------------------------------------------------------------------

let endings () =
    let app = ready ()
    Paste.cancel (ask app)
    check "cancel withdraws the prompt" (noPrompt app.Desk)
    let ticket = ask app
    PasteProtocol.invalidate app.Lane.Server
    check "invalidation withdraws the prompt" (noPrompt app.Desk)
    check "invalidation spares the borrowed client" (history app = [| "kept" |])
    check "invalidated ticket cancelled" (isCancelled ticket)
    check "cancel and invalidation keep the lane" (app.Lane.Closes = 0)

    let ticket = ask app
    Paste.close app.Client
    checkEnded "client close" app
    check "closed client's ticket cancelled" (isCancelled ticket)

    let app = ready ()
    let ticket = ask app
    PasteProtocol.closeServer app.Lane.Server
    PasteProtocol.closeServer app.Lane.Server
    check "server close withdraws the prompt" (noPrompt app.Desk)
    check "server close cancels the ticket" (isCancelled ticket)
    checkEnded "server close" app

    let app = ready ()
    let peer = join app.Desk
    let ticket = ask app
    PasteService.disconnect app.Binding
    check "disconnect withdraws the prompt" (noPrompt app.Desk)
    check "disconnect cancels the ticket" (isCancelled ticket)
    check "disconnected request denied" (Paste.request app.Client).IsNone
    focus peer
    copy peer "peer"

// ---- Contents -------------------------------------------------------------------------

/// The longest text allowed, ending in a three-byte character.
let longest = Array.append (Array.create (Paste.maxBytes - 3) (byte 'a')) (utf8 "\u20AC")

let contents () =
    let app = ready ()
    let source = Array.copy longest
    check "longest text accepted" (Paste.offer app.Client false source)
    check "caller's array untouched" (source = longest)
    let ticket = ask app
    let shown = prompt app.Desk
    check "longest text approved" (PasteService.choose shown (PasteService.rows shown false).[0])
    check "longest text arrives whole" (Paste.poll ticket = Paste.Delivered longest)

    let sent = app.Lane.Requests
    for bad in [ [||]; Array.create (Paste.maxBytes + 1) (byte 'a'); [| 0uy |]; [| 0xFFuy |] ] do
        check "invalid text refused" (not (Paste.offer app.Client false bad))
    check "invalid text never sent" (app.Lane.Requests = sent)

    check "sensitive offer accepted" (Paste.offer app.Client true (utf8 "secret"))
    let ticket = ask app
    check "sensitivity crosses the lane" (PasteService.sensitive (PasteService.rows (prompt app.Desk) false).[0])
    Paste.cancel ticket

// ---- Handmade requests ----------------------------------------------------------------

let invalidText : (string * byte[]) list = [
    "NUL", [| 0uy |]
    "overlong", [| 0xC0uy; 0x80uy |]
    "truncated", [| 0xE2uy; 0x82uy |]
    "surrogate", [| 0xEDuy; 0xA0uy; 0x80uy |]
    "beyond Unicode", [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |] ]

let rawRefusals () =
    let app = ready ()
    let x = Bytes (utf8 "x")
    let send label operation words grant expected = check label (raw app operation words grant = expected)
    send "prepare" 1 [| 1 |] Nothing accepted
    send "later prepare" 1 [| 2 |] Nothing accepted
    send "superseded prepare" 2 [| 3; 1; 0; 1 |] x denied
    send "prepare spent by a wrong quote" 2 [| 4; 2; 0; 1 |] x denied
    send "new prepare" 1 [| 5 |] Nothing accepted
    send "request" 3 [| 6; 5 |] Nothing accepted
    send "prepare spent by its request" 2 [| 7; 5; 0; 1 |] x denied
    focus app
    send "prepare after refocus" 1 [| 8 |] Nothing accepted
    send "newer request" 3 [| 9; 8 |] Nothing accepted
    send "stale ticket polled" 4 [| 10; 6 |] Nothing denied
    send "stale ticket cancelled" 5 [| 11; 6 |] Nothing denied
    send "newer request pending" 4 [| 12; 9 |] Nothing pending
    approve app.Desk "kept"
    send "delivery" 4 [| 13; 9 |] Nothing (Some (3, utf8 "kept"))
    send "second delivery" 4 [| 14; 9 |] Nothing denied
    send "delivered ticket cancelled" 5 [| 15; 9 |] Nothing denied
    check "refused offers not stored" (history app = [| "kept" |])
    send "replayed delivery" 4 [| 13; 9 |] Nothing None
    send "lane ended by the replay" 1 [| 16 |] Nothing None

let rawViolations () =
    // Serial 4 is due, 3 is an unused prepare, and 2 is a pending ticket.
    let start () =
        let app = ready ()
        check "prepare" (raw app 1 [| 1 |] Nothing = accepted)
        check "request" (raw app 3 [| 2; 1 |] Nothing = accepted)
        check "second prepare" (raw app 1 [| 3 |] Nothing = accepted)
        app
    let refuse label tag operation words grant =
        let app = start ()
        check (label + ": violation") (rawAs tag app operation words grant = None)
        check (label + ": lane ended") (raw app 1 [| 4 |] Nothing = None)
        check (label + ": prompt withdrawn") (noPrompt app.Desk)
        check (label + ": nothing stored") (history app = [| "kept" |])

    // The valid forms, from which each case below departs once.
    let x = Bytes (utf8 "x")
    check "valid offer" (raw (start ()) 2 [| 4; 3; 0; 1 |] x = accepted)
    check "valid longest offer" (raw (start ()) 2 [| 4; 3; 1; Paste.maxBytes |] (Bytes longest) = accepted)
    check "valid poll" (raw (start ()) 4 [| 4; 2 |] Nothing = pending)
    check "valid cancel" (raw (start ()) 5 [| 4; 2 |] Nothing = accepted)

    refuse "foreign ABI" (abi + 1L) 1 [| 4 |] Nothing
    refuse "foreign ABI with bytes" (abi + 1L) 2 [| 4; 3; 0; 1 |] x
    for operation in [ 0; 6; -1; Int32.MinValue ] do
        refuse (sprintf "operation %d" operation) abi operation [| 4; 3 |] Nothing
    for (operation, words, grant) in
        [ 1, [||], Nothing
          1, [| 4; 0 |], Nothing
          2, [| 4; 3; 0 |], x
          2, [| 4; 3; 0; 1; 0 |], x
          3, [| 4 |], Nothing
          4, [| 4; 2; 0 |], Nothing
          5, [| 4 |], Nothing ] do
        refuse (sprintf "operation %d with %d words" operation words.Length) abi operation words grant
    for (operation, words, grant) in
        [ 1, [| 4 |], x
          1, [| 4 |], Endpoints
          2, [| 4; 3; 0; 1 |], Nothing
          2, [| 4; 3; 0; 1 |], Endpoints
          3, [| 4; 3 |], x
          4, [| 4; 2 |], x
          5, [| 4; 2 |], Endpoints ] do
        refuse (sprintf "operation %d with the wrong attachment" operation) abi operation words grant
    for serial in [ 0; -1; 3; 5; Int32.MaxValue; Int32.MinValue ] do
        refuse (sprintf "serial %d" serial) abi 2 [| serial; 3; 0; 1 |] x
    for quoted in [ 0; -1; 4; 5; Int32.MaxValue ] do
        refuse (sprintf "prepare %d quoted" quoted) abi 2 [| 4; quoted; 0; 1 |] x
        refuse (sprintf "ticket %d quoted" quoted) abi 4 [| 4; quoted |] Nothing
    for flag in [ -1; 2 ] do refuse (sprintf "sensitive %d" flag) abi 2 [| 4; 3; flag; 1 |] x
    for length in [ 0; -1; 2; Paste.maxBytes; Paste.maxBytes + 1; Int32.MaxValue ] do
        refuse (sprintf "length %d for one byte" length) abi 2 [| 4; 3; 0; length |] x
    refuse "length short of the buffer" abi 2 [| 4; 3; 0; 1 |] (Bytes (utf8 "xy"))
    refuse "empty buffer" abi 2 [| 4; 3; 0; 1 |] (Bytes [||])
    let oversized = Array.create (Paste.maxBytes + 1) (byte 'a')
    refuse "oversized buffer" abi 2 [| 4; 3; 0; Paste.maxBytes |] (Bytes oversized)
    for (name, data) in invalidText do
        refuse (name + " text") abi 2 [| 4; 3; 0; data.Length |] (Bytes data)

// ---- Bad and missing replies ----------------------------------------------------------

/// Use the client so that this operation is the last one sent. True: it reported success.
let drive (app: App) operation : bool =
    match operation with
    | 1 | 2 -> Paste.offer app.Client false (utf8 "x")
    | 3 -> (Paste.request app.Client).IsSome
    | 4 ->
        let ticket = ask app
        approve app.Desk "kept"
        not (isCancelled ticket)
    | _ ->
        Paste.cancel (ask app)
        false

/// Answer this operation with a handmade reply, built from the serial.
let forge operation (build: int -> int64 * int * int[] * Grant) (app: App) =
    app.Lane.Route <- fun go frame ->
        if Wire.id frame <> operation then go frame
        else
            let (tag, id, words, grant) = build (Wire.word frame 0)
            Some (makeFrame app.Lane.Near tag id words grant)

let badReplies () =
    let x = Bytes (utf8 "x")
    let refuse label operation build =
        let app = ready ()
        forge operation build app
        check (label + ": refused") (not (drive app operation))
        checkEnded label app

    let app = ready ()
    forge 4 (fun serial -> abi, -4, [| serial; 3; 1 |], x) app
    check "valid reply delivers" (delivers (ask app) "x")
    check "valid reply keeps the lane" (app.Lane.Closes = 0)

    refuse "reply ABI" 4 (fun serial -> abi + 1L, -4, [| serial; 3; 1 |], x)
    refuse "reply to another operation" 4 (fun serial -> abi, -3, [| serial; 3; 1 |], x)
    refuse "echoed operation" 4 (fun serial -> abi, 4, [| serial; 3; 1 |], x)
    refuse "short reply" 4 (fun serial -> abi, -4, [| serial; 3 |], x)
    refuse "long reply" 4 (fun serial -> abi, -4, [| serial; 3; 1; 0 |], x)
    refuse "stale reply with text" 4 (fun serial -> abi, -4, [| serial - 1; 3; 1 |], x)
    refuse "stale reply with stray bytes" 4 (fun serial -> abi, -4, [| serial - 1; 2; 0 |], x)
    refuse "early reply" 4 (fun serial -> abi, -4, [| serial + 1; 3; 1 |], x)
    refuse "pending with bytes" 4 (fun serial -> abi, -4, [| serial; 2; 0 |], x)
    refuse "denied with bytes" 4 (fun serial -> abi, -4, [| serial; 0; 0 |], x)
    refuse "pending with a channel" 4 (fun serial -> abi, -4, [| serial; 2; 0 |], Endpoints)
    refuse "pending with a length" 4 (fun serial -> abi, -4, [| serial; 2; 1 |], Nothing)
    refuse "text without bytes" 4 (fun serial -> abi, -4, [| serial; 3; 1 |], Nothing)
    refuse "text with a channel" 4 (fun serial -> abi, -4, [| serial; 3; 1 |], Endpoints)
    for status in [ -1; 1; 4 ] do
        refuse (sprintf "poll status %d" status) 4 (fun serial -> abi, -4, [| serial; status; 0 |], Nothing)
    for length in [ -1; 0; 2; Paste.maxBytes + 1 ] do
        refuse (sprintf "reply length %d for one byte" length) 4 (fun serial -> abi, -4, [| serial; 3; length |], x)
    let oversized = Bytes (Array.create (Paste.maxBytes + 1) (byte 'a'))
    refuse "oversized reply buffer" 4 (fun serial -> abi, -4, [| serial; 3; Paste.maxBytes |], oversized)
    for (name, data) in invalidText do
        refuse (name + " reply") 4 (fun serial -> abi, -4, [| serial; 3; data.Length |], Bytes data)

    // Only a poll may be answered with text or left pending.
    for operation in [ 1; 2; 3; 5 ] do
        let label what = sprintf "operation %d %s" operation what
        refuse (label "answered with text") operation (fun serial -> abi, -operation, [| serial; 3; 1 |], x)
        refuse (label "accepted with bytes") operation (fun serial -> abi, -operation, [| serial; 1; 0 |], x)
        refuse (label "left pending") operation (fun serial -> abi, -operation, [| serial; 2; 0 |], Nothing)

let lostMessages () =
    for operation in 1 .. 5 do
        let app = ready ()
        app.Lane.Route <- fun go frame -> if Wire.id frame = operation then None else go frame
        let label = sprintf "operation %d not sent" operation
        check (label + ": fails") (not (drive app operation))
        checkEnded label app

        // The server has acted, but its reply comes too late.
        let app = ready ()
        app.Lane.Route <- fun go frame ->
            let reply = go frame
            if Wire.id frame <> operation then reply
            else
                reply |> need "server replied" |> app.Lane.Near.Discard
                None
        let label = sprintf "operation %d reply lost" operation
        check (label + ": fails") (not (drive app operation))
        checkEnded label app

// ---------------------------------------------------------------------------------------

for (name, test) in
    [ "equal labels", equalLabels
      "separate seats", separateSeats
      "quoted across lanes", quotedAcrossLanes
      "focus after prepare", focusAfterPrepare
      "focus after approval", focusAfterApproval
      "stale tickets", staleTickets
      "endings", endings
      "contents", contents
      "raw refusals", rawRefusals
      "raw violations", rawViolations
      "bad replies", badReplies
      "lost messages", lostMessages ] do
    tables.Clear()
    test ()
    check (name + ": every grant discarded") (tables |> Seq.forall (fun table -> table.Live = 0))

printfn "Paste wire: %d checks passed" passed
