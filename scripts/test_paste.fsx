// Clipboard authority: the trusted paste service, then the same rules across real RPC pairs.
// Run: dotnet fsi -d:HOST_TEST -d:CAPRPC_HOST scripts/test_paste.fsx
#load "../os/cap_rpc.fs"
#load "CapRpcPair.fs"
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../services/storage/PasteRpc.fs"

// Failures name the broken rule only, never clipboard contents.
let fail label = failwithf "FAIL [%s]" label
let check label cond = if not cond then fail label
let need label value = match value with Some v -> v | None -> fail label
let utf8 (text: string) = System.Text.Encoding.UTF8.GetBytes text

/// The application: it holds nothing but its own client.
module App =
    let copy (client: Paste.Client) sensitive text = Paste.offer client sensitive (utf8 text)
    let paste (client: Paste.Client) = Paste.request client

type Party = { Binding: PasteService.Binding; App: Paste.Client; Drop: unit -> unit }
type Desk = { Clock: int64 ref; Seat: PasteService.Seat; Source: Party; Dest: Party }

let start = 1_000_000L

let deskWith join =
    let clock = ref start
    let seat = PasteService.create (fun () -> clock.Value)
    { Clock = clock; Seat = seat; Source = join seat "source-app"; Dest = join seat "dest-app" }

let joinDirect seat label =
    let binding = PasteService.connect seat label
    { Binding = binding; App = PasteService.client binding; Drop = fun () -> PasteService.disconnect binding }

let desk () = deskWith joinDirect
let at d ms = d.Clock.Value <- start + ms
let focusSource d = PasteService.focus d.Source.Binding "source window"
let focusDest d = PasteService.focus d.Dest.Binding "editor"

let copyAs sensitive d text =
    focusSource d
    check "focused copy accepted" (App.copy d.Source.App sensitive text)
let copy d text = copyAs false d text

let request d = App.paste d.Dest.App |> need "focused request accepted"
let ask d =
    focusDest d
    request d
let prompt d = PasteService.next d.Seat |> need "prompt shown"
let noPrompt d = (PasteService.next d.Seat).IsNone
let latest p = PasteService.rows p false |> Array.tryHead |> need "latest row shown"
let approve label p row = check label (PasteService.choose p row)

let pending ticket = Paste.poll ticket = Paste.Pending
let cancelled ticket = Paste.poll ticket = Paste.Cancelled
let delivers ticket text = Paste.poll ticket = Paste.Delivered (utf8 text)

/// Rows a user could see for a new request, which is then dismissed.
let shown d history =
    let ticket = ask d
    let p = prompt d
    let rows = PasteService.rows p history
    PasteService.dismiss p
    check "dismissed request cancelled" (cancelled ticket)
    rows

// Only the focused, connected application may copy or ask.
let authority () =
    let d = desk ()
    check "unfocused offer refused" (not (App.copy d.Source.App false "x"))
    check "unfocused request refused" (App.paste d.Dest.App).IsNone
    focusSource d
    check "background offer refused" (not (App.copy d.Dest.App false "x"))
    check "background request refused" (App.paste d.Dest.App).IsNone
    PasteService.blur d.Seat
    check "offer after blur refused" (not (App.copy d.Source.App false "x"))
    focusSource d
    d.Source.Drop ()
    check "disconnected offer refused" (not (App.copy d.Source.App false "x"))
    check "disconnected request refused" (App.paste d.Source.App).IsNone
    check "refused offers leave no history" (Array.isEmpty (shown d true))

let prompts () =
    let d = desk ()
    let blank = ask d
    let first = prompt d
    check "blank seat request stays pending" (pending blank)
    check "blank prompt has no rows" (Array.isEmpty (PasteService.rows first true))
    check "prompt names requester and target"
        (PasteService.requester first = "dest-app" && PasteService.target first = "editor")
    check "prompt belongs to its requester only"
        (PasteService.sameBinding first d.Dest.Binding && not (PasteService.sameBinding first d.Source.Binding))
    check "prompt is stable" (PasteService.samePrompt first (prompt d))
    check "duplicate pending request refused" (App.paste d.Dest.App).IsNone
    PasteService.dismiss first
    check "dismissal cancels" (cancelled blank)
    check "dismissed prompt withdrawn" (noPrompt d)

    copy d "text"
    let oldTicket = ask d
    let oldPrompt = prompt d
    let oldRow = latest oldPrompt
    PasteService.dismiss oldPrompt
    check "second dismissal cancels" (cancelled oldTicket)
    let ticket = request d
    let current = prompt d
    check "new prompt is distinct" (not (PasteService.samePrompt oldPrompt current))
    PasteService.dismiss oldPrompt
    check "stale approval refused" (not (PasteService.choose oldPrompt oldRow))
    check "stale row refused by new prompt" (not (PasteService.choose current oldRow))
    check "stale prompt cannot decide new request" (pending ticket)
    let row = latest current
    approve "approval" current row
    check "approved prompt withdrawn" (noPrompt d)
    check "second approval refused" (not (PasteService.choose current row))
    check "request refused while a grant is unpolled" (App.paste d.Dest.App).IsNone
    check "approved text delivered" (delivers ticket "text")
    check "delivered once" (cancelled ticket)

// Each of these ends a request, whether or not the user has approved it already.
let revocation () =
    let revokers : (string * (Desk -> Paste.Ticket -> unit)) list = [
        "app cancel", (fun _ ticket -> Paste.cancel ticket)
        "focus switch", (fun d _ -> focusSource d)
        "focus away and back", (fun d _ -> focusSource d; focusDest d)
        "same-target refocus", (fun d _ -> focusDest d)
        "blur", (fun d _ -> PasteService.blur d.Seat)
        "disconnect", (fun d _ -> d.Dest.Drop ())
        "client close", (fun d _ -> Paste.close d.Dest.App)
        "clear", (fun d _ -> PasteService.clear d.Seat)
        "shutdown", (fun d _ -> PasteService.shutdown d.Seat) ]
    for name, revoke in revokers do
        for approved in [ false; true ] do
            let label = sprintf "%s, approved=%b" name approved
            let d = desk ()
            copy d "text"
            let ticket = ask d
            let p = prompt d
            let row = latest p
            if approved then approve label p row
            revoke d ticket
            check (label + ": prompt withdrawn") (noPrompt d)
            check (label + ": approval refused") (not (PasteService.choose p row))
            check (label + ": nothing delivered") (cancelled ticket && cancelled ticket)

    let d = desk ()
    copy d "text"
    PasteService.clear d.Seat
    check "clear empties history" (Array.isEmpty (shown d true))
    copy d "again"
    check "seat usable after clear" ((shown d true).Length = 1)
    focusDest d
    PasteService.shutdown d.Seat
    check "shutdown ends offers and requests" (not (App.copy d.Dest.App false "x") && (App.paste d.Dest.App).IsNone)

let reconnect () =
    let d = desk ()
    copy d "text"
    let oldTicket = ask d
    d.Dest.Drop ()
    let fresh = { d with Dest = joinDirect d.Seat "dest-app" }
    let ticket = ask fresh
    let p = prompt fresh
    check "same label is a new binding"
        (PasteService.sameBinding p fresh.Dest.Binding && not (PasteService.sameBinding p d.Dest.Binding))
    check "old client stays dead" (App.paste d.Dest.App).IsNone
    Paste.cancel oldTicket
    d.Dest.Drop ()
    check "old connection cannot disturb the new one" (pending ticket)
    approve "approve reconnected app" p (latest p)
    check "old ticket gets nothing" (cancelled oldTicket)
    check "new ticket delivered" (delivers ticket "text")

let payloads () =
    let d = desk ()
    let text = "tab\t crlf\r\n esc\u001b[31m del\u007f bidi\u202E slash\\ \u00E9 \U0001F389"
    let offered = utf8 text
    focusSource d
    check "text with controls accepted" (Paste.offer d.Source.App false offered)
    Array.fill offered 0 offered.Length 0x21uy
    for label in [ "offer is copied, bytes exact"; "delivery is copied" ] do
        let ticket = ask d
        let p = prompt d
        approve label p (latest p)
        match Paste.poll ticket with
        | Paste.Delivered bytes ->
            check label (bytes = utf8 text)
            Array.fill bytes 0 bytes.Length 0x21uy
        | _ -> fail label

let history () =
    let d = desk ()
    let entry i = sprintf "entry-%c" (char (int 'A' + i))
    for i in 0 .. 9 do copy d (entry i)
    ask d |> ignore
    let p = prompt d
    let names row i = (PasteService.preview row: string).Contains(entry i)
    let only = PasteService.rows p false
    check "only the latest shown by default" (only.Length = 1 && names only.[0] 9)
    let all = PasteService.rows p true
    check "history holds eight, newest first" (all.Length = 8 && Array.forall id (Array.mapi (fun i row -> names row (9 - i)) all))
    let row = all.[4]
    check "row describes its item"
        (PasteService.source row = "source-app" && PasteService.byteCount row = (utf8 (entry 5)).Length
         && not (PasteService.sensitive row) && PasteService.representation row = "text/plain;charset=utf-8")

    // The focused destination may copy while its own request is open. History has room, so
    // this replaces the latest item without evicting any.
    let d = desk ()
    for i in 0 .. 2 do copy d (entry i)
    let ticket = ask d
    let p = prompt d
    let row = (PasteService.rows p true).[1]
    check "copy before approval" (App.copy d.Dest.App false "newer")
    approve "older row survives replacement" p row
    check "copy after approval" (App.copy d.Dest.App false "newest")
    check "exact older item delivered" (delivers ticket (entry 1))

let expiry () =
    let opened () =
        let d = desk ()
        copy d "text"
        let ticket = ask d
        let p = prompt d
        d, ticket, p, latest p
    let d, ticket, p, row = opened ()
    at d 29_999L
    check "proposal live before 30s" (pending ticket)
    at d 30_001L
    check "expired proposal cannot be approved" (not (PasteService.choose p row))
    check "expired proposal withdrawn" (noPrompt d)
    PasteService.tick d.Seat
    at d 1L
    check "rollback cannot revive proposal" (noPrompt d && not (PasteService.choose p row) && cancelled ticket)

    let d, ticket, p, row = opened ()
    approve "approve for timely poll" p row
    at d 4_999L
    check "grant live before 5s" (delivers ticket "text")
    let d, ticket, p, row = opened ()
    approve "approve for late poll" p row
    at d 5_001L
    PasteService.tick d.Seat
    at d 1L
    check "grant dead after 5s despite rollback" (cancelled ticket)

    let d = desk ()
    copy d "text"
    at d 299_999L
    check "history live before 300s" ((shown d true).Length = 1)
    at d 300_001L
    check "history dead after 300s" (Array.isEmpty (shown d true))
    at d 1L
    check "rollback cannot revive history" (Array.isEmpty (shown d true))

// The host keeps a timer only while something can still expire.
let scheduling () =
    let needsTimer d =
        PasteService.tick d.Seat
        PasteService.hasExpiry d.Seat
    let d = desk ()
    check "fresh seat needs no timer" (not (needsTimer d))
    let ticket = ask d
    check "empty-clipboard request needs a timer" (needsTimer d)
    Paste.cancel ticket
    check "cancelled request needs no timer" (not (needsTimer d))
    ask d |> ignore
    at d 29_999L
    check "timer kept until the request deadline" (needsTimer d)
    at d 30_000L
    check "timer stops at the request deadline" (not (needsTimer d))

    let d = desk ()
    copy d "text"
    ask d |> ignore
    at d 30_000L
    check "retained item needs a timer without a request" (needsTimer d && noPrompt d)
    at d 299_999L
    check "timer kept until the item expires" (needsTimer d)
    at d 300_000L
    check "timer stops when the item expires" (not (needsTimer d))

    for name, stop in [ "clear", PasteService.clear; "shutdown", PasteService.shutdown ] do
        let d = desk ()
        copy d "text"
        ask d |> ignore
        check (name + ": timer needed before") (needsTimer d)
        stop d.Seat
        check (name + ": timer stops") (not (needsTimer d))

let sensitive () =
    let secret n = "SENTINEL" + System.String('q', n)
    let hidden row =
        PasteService.sensitive row && PasteService.byteCount row = 0
        && not ((PasteService.preview row: string).Contains "SENTINEL") && not ((PasteService.preview row).Contains "qq")
    let d = desk ()
    copy d "ordinary"
    copyAs true d (secret 40)
    let ticket = ask d
    let p = prompt d
    let row = latest p
    check "sensitive latest is hidden" (hidden row)
    check "history keeps it hidden" (PasteService.rows p true |> Array.filter PasteService.sensitive |> Array.forall hidden)
    approve "approve sensitive" p row
    check "sensitive text delivered exactly" (delivers ticket (secret 40))
    check "sensitive text gone after use" (not (Array.exists PasteService.sensitive (shown d true)))

    copyAs true d (secret 400)
    let ticket = ask d
    let p = prompt d
    let longer = latest p
    check "preview does not reveal length" (hidden longer && PasteService.preview longer = PasteService.preview row)
    check "replacement copied" (App.copy d.Dest.App false "replacement")
    check "replaced sensitive row refused" (not (PasteService.choose p longer))
    PasteService.dismiss p
    check "replaced sensitive request cancelled" (cancelled ticket)
    check "sensitive text gone after replacement" (not (Array.exists PasteService.sensitive (shown d true)))

    let d = desk ()
    copyAs true d (secret 40)
    d.Source.Drop ()
    check "hidden after source disconnect" (Array.forall hidden (shown d true))
    at d 30_001L
    check "sensitive text dead after 30s" (Array.isEmpty (shown d true))
    at d 1L
    check "rollback cannot revive sensitive text" (Array.isEmpty (shown d true))

    for approved in [ false; true ] do
        let d = desk ()
        copyAs true d (secret 40)
        at d 29_000L
        let ticket = ask d
        let p = prompt d
        let row = latest p
        if approved then approve "approve just before expiry" p row
        at d 30_001L
        check "expired sensitive row refused" (not (PasteService.choose p row))
        check "approval cannot outlive sensitive text" (if approved then cancelled ticket else pending ticket)

// An unapproved request must not tell its application that clipboard contents went away.
let inference () =
    let copyUnderPrompt d = check "copy under prompt accepted" (App.copy d.Dest.App false "newer")
    let anySensitive rows = Array.exists PasteService.sensitive rows
    let fillOrdinary d = for i in 0 .. 7 do copy d (sprintf "entry-%d" i)
    let fillSensitive d =
        copy d "ordinary"
        copyAs true d "SENTINEL"
    // Contents are copied at 0s and requested at 10s, so sensitive text expires 10s before the request.
    let losses : (string * int * (Desk -> unit) * (Desk -> unit)) list = [
        "eviction", 8, fillOrdinary, copyUnderPrompt
        "sensitive replacement", 2, fillSensitive, copyUnderPrompt
        "sensitive source disconnect", 2, fillSensitive, (fun d -> d.Source.Drop ())
        "sensitive expiry", 2, fillSensitive, (fun d -> at d 30_001L) ]
    for name, count, fill, lose in losses do
        for timeout in [ false; true ] do
            let label = sprintf "%s, timeout=%b" name timeout
            let d = desk ()
            fill d
            at d 10_000L
            let ticket = ask d
            let p = prompt d
            let presented = PasteService.rows p true
            check (label + ": snapshot presented") (PasteService.hasRows p && presented.Length = count)
            lose d
            let withdrawn () =
                not (PasteService.hasRows p)
                && Array.isEmpty (PasteService.rows p false) && Array.isEmpty (PasteService.rows p true)
            check (label + ": rows withdrawn") (withdrawn ())
            for row in presented do
                check (label + ": stale row refused") (not (PasteService.choose p row))
            check (label + ": duplicate request refused") (App.paste d.Dest.App).IsNone
            check (label + ": same request still pending") (pending ticket && PasteService.samePrompt p (prompt d))
            copyUnderPrompt d
            check (label + ": later copy does not refill") (withdrawn () && pending ticket)
            if timeout then
                at d 39_999L
                check (label + ": pending until its own timeout") (pending ticket)
                at d 40_001L
            else Paste.cancel ticket
            check (label + ": request ends normally") (cancelled ticket && noPrompt d)
            check (label + ": next request accepted without sensitive text") (not (anySensitive (shown d true)))

    let d = desk ()
    fillSensitive d
    d.Source.Drop ()
    let left = shown d true
    check "disconnect removes only sensitive text, at once" (left.Length = 1 && not (anySensitive left))

    // After approval only the chosen item matters.
    let unrelated : (string * (Desk -> unit)) list = [
        "eviction", copyUnderPrompt
        "expiry", (fun d -> at d 300_001L) ]
    for name, lose in unrelated do
        let d = desk ()
        copy d "oldest"
        at d 299_000L
        for _ in 1 .. 6 do copy d "filler"
        copy d "chosen"
        let ticket = ask d
        let p = prompt d
        approve "approve live item" p (latest p)
        lose d
        check (name + " of another item keeps the grant") (delivers ticket "chosen")
        let oldestLeft = shown d true |> Array.exists (fun row -> (PasteService.preview row: string).Contains "oldest")
        check (name + " removed the other item") (not oldestLeft)

    let revokers : (string * (Desk -> unit)) list = [
        "replacement", copyUnderPrompt
        "source disconnect", (fun d -> d.Source.Drop ()) ]
    for name, revoke in revokers do
        let d = desk ()
        copyAs true d "SENTINEL"
        let ticket = ask d
        let p = prompt d
        let row = latest p
        approve "approve sensitive item" p row
        revoke d
        check (name + " revokes a sensitive grant") (cancelled ticket && cancelled ticket)
        check (name + " leaves nothing to approve") (noPrompt d && not (PasteService.choose p row))

let validation () =
    let d = desk ()
    focusSource d
    let offer sensitive bytes = Paste.offer d.Source.App sensitive bytes
    let malformed = [
        "empty", [||]
        "NUL", [| 0x61uy; 0uy; 0x62uy |]
        "overlong 2", [| 0xC0uy; 0x80uy |]
        "overlong 3", [| 0xE0uy; 0x9Fuy; 0xBFuy |]
        "overlong 4", [| 0xF0uy; 0x8Fuy; 0xBFuy; 0xBFuy |]
        "truncated 2", [| 0x61uy; 0xC3uy |]
        "truncated 3", [| 0xE2uy; 0x82uy |]
        "truncated 4", [| 0xF0uy; 0x9Fuy; 0x8Euy |]
        "broken continuation", [| 0xE2uy; 0x82uy; 0x61uy |]
        "stray continuation", [| 0x80uy |]
        "high surrogate", [| 0xEDuy; 0xA0uy; 0x80uy |]
        "low surrogate", [| 0xEDuy; 0xBFuy; 0xBFuy |]
        "above U+10FFFF", [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |]
        "oversize", Array.create 65537 0x61uy ]
    for label, bytes in malformed do
        check (label + " refused") (not (offer false bytes) && not (offer true bytes))
    check "refused text leaves no history" (Array.isEmpty (shown d true))
    for text in [ "\u0001"; "\u0080"; "\u0800"; "\uD7FF"; "\uE000"; "\U00010000"; "\U0010FFFF" ] do copy d text
    copy d (System.String('a', 65536))
    check "largest text kept whole" (PasteService.byteCount (shown d false).[0] = 65536)

let display () =
    let previewOf text =
        let d = desk ()
        copy d text
        PasteService.preview (shown d false).[0]
    let visible (text: string) = text <> "" && text |> Seq.forall (fun c -> c >= ' ' && c <= '~')
    let samples =
        [ "ab"; "a\nb"; "a\\nb"; "a\rb"; "a\tb"; "a\u001bb"; "a\u007fb"; "a\\b"; "a\u202Eb"; "a\u2066b"; "a\u00E9b" ]
        |> List.map previewOf
    check "previews are visible ASCII" (List.forall visible samples)
    check "previews never confuse different text" ((List.distinct samples).Length = samples.Length)
    check "line breaks and tabs are spelled out" ((previewOf "a\r\n\tb").Contains @"\r\n\t")
    let long = System.String('a', 65536)
    let cut = previewOf long
    check "truncation is obvious" (cut.Length < long.Length && not (long.StartsWith(cut, System.StringComparison.Ordinal)))

    let targetOf label =
        let d = desk ()
        PasteService.focus d.Dest.Binding label
        request d |> ignore
        PasteService.target (prompt d)
    check "hostile target is escaped" (visible (targetOf "bank\r\n\u001b[2J\u202Eeditor\u007f"))
    let wide = System.String('w', 2000)
    let target = targetOf wide
    check "target is never cut silently" (target = wide || not (wide.StartsWith(target, System.StringComparison.Ordinal)))

for test in [ authority; prompts; revocation; reconnect; payloads; history; expiry; scheduling; sensitive; inference; validation; display ] do test ()

#if HOST_TEST && CAPRPC_HOST
/// Runs `body` with a connector whose every endpoint is closed exactly once.
let withWires body =
    let closers = ResizeArray<unit -> unit>()
    let connect seat label =
        let binding = PasteService.connect seat label
        let cap, close = CapRpcPair.openPair (PasteRpc.service (PasteService.client binding))
        let isOpen = ref true
        let drop () =
            if isOpen.Value then
                isOpen.Value <- false
                close ()
        closers.Add drop
        binding, cap, drop
    try body connect
    finally for close in closers do close ()

let joinWire connect seat label =
    let binding, cap, drop = connect seat label
    { Binding = binding; App = PasteRpc.client cap |> need "remote client"; Drop = drop }

// Two seats that look identical to their applications share no authority.
let twoSeats connect =
    let one, two = deskWith (joinWire connect), deskWith (joinWire connect)
    for d, name in [ one, "one"; two, "two" ] do
        copy d (name + " older")
        copy d (name + " latest")
    let ticket1, ticket2 = ask one, ask two
    let prompt1, prompt2 = prompt one, prompt two
    let rows1, rows2 = PasteService.rows prompt1 true, PasteService.rows prompt2 true
    check "both histories crossed the wire" (rows1.Length = 2 && rows2.Length = 2)
    check "prompts of two seats differ" (not (PasteService.samePrompt prompt1 prompt2))
    for i in 0 .. 1 do
        check "row of another seat refused"
            (not (PasteService.choose prompt1 rows2.[i]) && not (PasteService.choose prompt2 rows1.[i]))
    check "both still pending" (pending ticket1 && pending ticket2)
    approve "approve older on one" prompt1 rows1.[1]
    check "approval stays on its seat" (pending ticket2)
    approve "approve latest on two" prompt2 rows2.[0]
    check "exact text on two" (delivers ticket2 "two latest")
    check "exact text on one" (delivers ticket1 "one older")
    check "remote delivery happens once" (cancelled ticket1 && cancelled ticket2)

    // The connection drops while the user is deciding, then again after a decision.
    let other = ask two
    let mutable d = one
    for approved in [ false; true ] do
        let staleTicket = ask d
        let stalePrompt = prompt d
        let staleRow = latest stalePrompt
        if approved then approve "approve before drop" stalePrompt staleRow
        let stale = d.Dest
        stale.Drop ()
        check "drop withdraws prompt" (noPrompt d)
        check "approval after drop refused" (not (PasteService.choose stalePrompt staleRow))
        d <- { d with Dest = joinWire connect d.Seat "dest-app" }
        let ticket = ask d
        let p = prompt d
        check "dropped endpoint cannot ask" (App.paste stale.App).IsNone
        check "dropped endpoint cannot collect" (cancelled staleTicket)
        PasteService.dismiss stalePrompt
        check "dropped endpoint leaves new request alone" (pending ticket)
        approve "approve new connection" p (latest p)
        check "dropped endpoint sees no later grant" (cancelled staleTicket)
        check "new connection delivered" (delivers ticket "one latest")
    check "other seat unaffected by drops" (pending other)

// A hostile application speaks the protocol directly.
let rawProtocol connect =
    let seat = PasteService.create (fun () -> start)
    let source, sourceCap, _ = connect seat "source-app"
    let dest, destCap, _ = connect seat "dest-app"
    let call cap id arg = CapRpc.invoke cap id arg
    let isError value = match value with CapRpc.Error _ -> true | _ -> false
    let poll cap ticket = call cap 5 (CapRpc.Word ticket)
    let waiting ticket = match poll destCap ticket with CapRpc.Error 6 -> true | _ -> false
    let denied cap ticket = match poll cap ticket with CapRpc.Error code -> code <> 6 | _ -> false
    let collects ticket text =
        match poll destCap ticket with
        | CapRpc.Bytes bytes -> CapRpc.frozenToBytes bytes = Some (utf8 text)
        | _ -> false
    let ticketOf value = match value with CapRpc.Word ticket -> ticket | _ -> fail "raw request returns a ticket"
    let next () = PasteService.next seat |> need "raw prompt"
    let bytes data = CapRpc.Bytes (CapRpc.freezeBytes data)

    PasteService.focus source "source window"
    for bad in [ [||]; [| 0uy |]; [| 0xC0uy; 0x80uy |]; Array.create 65537 0x61uy ] do
        for id in [ 2; 3 ] do call sourceCap id (bytes bad) |> ignore
    call destCap 2 (bytes (utf8 "background")) |> ignore
    check "raw background request refused" (isError (call destCap 4 CapRpc.Empty))
    PasteService.focus dest "editor"
    let first = ticketOf (call destCap 4 CapRpc.Empty)
    check "raw invalid offers stored nothing" (Array.isEmpty (PasteService.rows (next ()) true))
    call destCap 6 (CapRpc.Word first) |> ignore
    check "raw cancel is final" (denied destCap first)

    PasteService.focus source "source window"
    call sourceCap 2 (bytes (utf8 "raw text")) |> ignore
    PasteService.focus dest "editor"
    let ticket = ticketOf (call destCap 4 CapRpc.Empty)
    let p = next ()
    check "raw duplicate request refused" (isError (call destCap 4 CapRpc.Empty))
    let wrongKinds = [
        2, CapRpc.Empty; 2, CapRpc.Text "x"; 3, CapRpc.Word 1L; 4, CapRpc.Word ticket
        5, CapRpc.Empty; 5, CapRpc.Text "1"; 5, CapRpc.Tuple [| CapRpc.Word ticket |]; 6, CapRpc.Empty ]
    for id, arg in wrongKinds do check "wrong argument kind refused" (isError (call destCap id arg))
    for id in [ 7 .. 40 ] @ [ 255; 65535 ] do
        for arg in [ CapRpc.Empty; CapRpc.Word ticket; CapRpc.Text "source-app" ] do
            check "unknown method refused" (isError (call destCap id arg))
    for i in 0L .. 31L do
        match call destCap 0 (CapRpc.Word i) with
        | CapRpc.Description signature -> check "no chooser method advertised" (signature.Id >= 2 && signature.Id <= 6)
        | _ -> ()
    for guess in [ ticket - 1L; ticket + 1L; -1L; System.Int64.MaxValue; System.Int64.MinValue ] do
        check "guessed ticket refused" (denied destCap guess)
    check "ticket useless on another endpoint" (denied sourceCap ticket)
    call sourceCap 6 (CapRpc.Word ticket) |> ignore
    check "hostile calls decide nothing" (waiting ticket && PasteService.samePrompt p (next ()))
    approve "approve raw request" p (latest p)
    check "approved ticket useless on another endpoint" (denied sourceCap ticket)
    check "raw delivery exact" (collects ticket "raw text")
    check "raw replay refused" (denied destCap ticket)

    let later = ticketOf (call destCap 4 CapRpc.Empty)
    check "ticket ids are not reused" (later <> ticket && later <> first)
    call destCap 6 (CapRpc.Word ticket) |> ignore
    check "stale cancel cannot reach later request" (waiting later)
    let p = next ()
    approve "approve later request" p (latest p)
    check "stale tickets cannot collect later grant" (denied destCap ticket && denied destCap first)
    check "later request delivered" (collects later "raw text")

    PasteService.focus source "source window"
    call sourceCap 3 (bytes (utf8 "SENTINEL")) |> ignore
    PasteService.focus dest "editor"
    ticketOf (call destCap 4 CapRpc.Empty) |> ignore
    let row = latest (next ())
    check "raw sensitive offer stays hidden"
        (PasteService.sensitive row && not ((PasteService.preview row: string).Contains "SENTINEL"))

withWires twoSeats
withWires rawProtocol
printfn "Paste: PASS"
#else
printfn "Paste service: PASS (wire tests need HOST_TEST and CAPRPC_HOST)"
#endif
