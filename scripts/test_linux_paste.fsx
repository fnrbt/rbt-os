// System Linux clipboard, end to end:
// guest socket -> real C shim -> RCT1 -> LinuxPortal slot -> LinuxPaste -> PasteService.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_linux_paste.fsx <rbt_portal_shim binary>
//
// Everything lives in one private temporary directory. Failures name a check, never clipboard text.
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../user/linux/LinuxPaste.fs"
#load "../user/linux/LinuxCompartments.fs"
#load "../user/linux/LinuxPortal.fs"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

let shimPath =
    match fsi.CommandLineArgs with
    | [| _; path |] when OperatingSystem.IsLinux() && File.Exists path -> Path.GetFullPath path
    | _ ->
        eprintfn "usage (Linux only): test_linux_paste.fsx <rbt_portal_shim binary>"
        exit 2

let getMsg = HvVsock.RCT1_PORTAL_CLIPBOARD_GET
let setMsg = HvVsock.RCT1_PORTAL_CLIPBOARD_SET
let mime = "text/plain;charset=utf-8"
let pollJson = "{\"op\":\"poll\"}"
let okJson = "{\"ok\":true}"
let pending = (true, "{\"pending\":\"1\"}")
let denied = (false, "{\"error\":\"clipboard_denied\"}")
let waitMs = 10000 // bounds every wait; no assertion depends on elapsed time
let marker = "PASTE-MARK"

let check (label: string) (cond: bool) : unit = if not cond then failwithf "FAIL [%s]" label
let utf8 (text: string) : byte[] = Encoding.UTF8.GetBytes text
let hexOf (text: string) : string = (Convert.ToHexString(utf8 text)).ToLowerInvariant()

// ------------------------------------------------------------------ private resources
let cleanup = Stack<unit -> unit>()
let directory = Directory.CreateTempSubdirectory "rbt-paste-"
let hostPath = Path.Combine(directory.FullName, "host")

let unixSocket () : Socket =
    let socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    cleanup.Push(fun () -> socket.Dispose())
    socket

let listener = unixSocket ()

let accept () : Socket =
    check "peer reached the host" (listener.Poll(waitMs * 1000, SelectMode.SelectRead))
    let socket = listener.Accept()
    cleanup.Push(fun () -> socket.Dispose())
    socket

/// One end of a stream, framed by the real RCT1 decoder.
type Peer(socket: Socket, maxPayload: int) =
    let decoder = HvVsock.createRct1Decoder maxPayload
    let frames = Queue<HvVsock.Rct1Frame>()
    let received = List<byte>()
    let buffer = Array.zeroCreate<byte> 4096
    do
        socket.ReceiveTimeout <- waitMs
        socket.SendTimeout <- waitMs

    member _.Available : int = socket.Available
    member _.Close() : unit = socket.Dispose()

    member _.Send(bytes: byte[]) : unit =
        let mutable sent = 0
        while sent < bytes.Length do
            sent <- sent + socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None)

    /// The next frame, Ok None at end of stream, or the decoder's error.
    member _.Receive() : Result<HvVsock.Rct1Frame option, string> =
        let mutable result : Result<HvVsock.Rct1Frame option, string> option = None
        while result.IsNone do
            if frames.Count > 0 then result <- Some(Ok(Some(frames.Dequeue())))
            else
                let count = socket.Receive(buffer, 0, buffer.Length, SocketFlags.None)
                if count = 0 then result <- Some(Ok None)
                else
                    received.AddRange(Array.sub buffer 0 count)
                    match HvVsock.rct1Feed decoder buffer 0 count with
                    | Ok found -> for frame in found do frames.Enqueue frame
                    | Error reason -> result <- Some(Error reason)
        result.Value

    /// Every raw byte received since the last call.
    member _.TakeReceived() : byte[] =
        let bytes = received.ToArray()
        received.Clear()
        bytes

/// One VM: a production portal session that owns one paste client, shared by all its streams.
type Vm(client: Paste.Client) =
    let session =
        LinuxPortal.createSession None
            (Some((fun () -> LinuxPaste.openStream client), (fun () -> Paste.close client)))
    let used = Array.create HvVsock.maxStreams false

    member _.Client : Paste.Client = client

    /// The lowest free mux slot, so a closed stream's slot is the next one reused.
    member _.Connect() : int =
        let slot = Array.findIndex not used
        used.[slot] <- true
        slot

    member _.Feed(slot: int, bytes: byte[], off: int, len: int, emit: byte[] -> unit) : bool =
        LinuxPortal.feedSlot session slot bytes off len emit

    member _.Close(slot: int) : unit =
        LinuxPortal.closeSlot session slot
        used.[slot] <- false

    member _.Reset() : unit = LinuxPortal.reset session

let newVm (client: Paste.Client) : Vm =
    let vm = Vm client
    cleanup.Push(fun () -> vm.Reset())
    vm

/// An encoded host reply as (ok, JSON). A refusal may carry nothing but a code.
let decodeReply (bytes: byte[]) : bool * string =
    match HvVsock.rct1Feed (HvVsock.createRct1Decoder HvVsock.RCT1_MAX_PAYLOAD) bytes 0 bytes.Length with
    | Ok [| frame |] ->
        let text = Encoding.UTF8.GetString frame.Payload
        let ok = frame.MsgType = HvVsock.RCT1_RESP_OK
        if not ok then
            check "refusal is only a code"
                (frame.MsgType = HvVsock.RCT1_RESP_ERR
                 && Regex.IsMatch(text, "\\A\\{\"error\":\"[a-z_]{1,64}\"\\}\\z"))
        (ok, text)
    | _ -> failwith "FAIL [host reply is one frame]"

/// The host's side of one portal stream. The test sees each request on the wire, but holds its
/// bytes until Answer; parsing, routing and every reply belong to LinuxPortal.
type HostStream(socket: Socket, vm: Vm) =
    let peer = Peer(socket, 65536)
    let slot = vm.Connect()
    let mutable live = true

    let hangUp () : unit =
        if live then
            live <- false
            vm.Close slot

    let feed (piece: int) : bool * string =
        let bytes = peer.TakeReceived()
        let replies = List<byte[]>()
        let mutable valid = true
        let mutable at = 0
        while valid && at < bytes.Length do
            check "no reply to a partial request" (replies.Count = 0)
            let size = min piece (bytes.Length - at)
            valid <- vm.Feed(slot, bytes, at, size, (fun reply -> replies.Add reply))
            at <- at + size
        check "host replies once" (replies.Count = 1)
        peer.Send replies.[0]
        if not valid then
            hangUp ()
            peer.Close()
        decodeReply replies.[0]

    member _.Slot : int = slot

    /// The next request, still unanswered. End of stream and bad framing both end the slot.
    member _.Next() : HvVsock.Rct1Frame option =
        if not live then None
        else
            match peer.Receive() with
            | Ok(Some frame) -> Some frame
            | Ok None ->
                hangUp ()
                None
            | Error _ ->
                check "bad framing is refused" (not (fst (feed Int32.MaxValue)))
                check "bad framing ends the stream" (not live)
                None

    /// Give the held request to the portal in pieces of at most `piece` bytes.
    member _.AnswerIn(piece: int) : bool * string = feed piece
    member _.Answer() : bool * string = feed Int32.MaxValue

let nextRequest (host: HostStream) : HvVsock.Rct1Frame =
    match host.Next() with
    | Some frame -> frame
    | None -> failwith "FAIL [request reached the host]"

let answerNext (host: HostStream) : bool * string =
    nextRequest host |> ignore
    host.Answer()

// ------------------------------------------------------------------ guests using the C shim
type Guest =
    { Shim: Process
      Output: Task<string>[]
      Peer: Peer
      Host: HostStream option } // None if the shim refused before connecting

let mutable launches = 0

// Only readiness is retried: the shim creates its socket some time after it starts.
let rec connectShim (shim: Process) (path: string) (clock: Stopwatch) : Socket =
    let socket = unixSocket ()
    let connected =
        try
            socket.Connect(UnixDomainSocketEndPoint path)
            true
        with :? SocketException -> false
    if connected then socket
    else
        check "shim is listening" (not shim.HasExited && clock.ElapsedMilliseconds < int64 waitMs)
        Thread.Sleep 5
        connectShim shim path clock

/// Start a one-shot shim whose host stream is a fresh slot of `vm`, and send it one guest request.
let launchBytes (vm: Vm) (msgType: uint16) (payload: byte[]) : Guest =
    launches <- launches + 1
    let path = Path.Combine(directory.FullName, "client-" + string launches)
    let info = ProcessStartInfo(shimPath)
    info.UseShellExecute <- false
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true
    for argument in [ "--once"; "--listen"; path; "--host-unix"; hostPath ] do
        info.ArgumentList.Add argument
    let shim = Process.Start info
    cleanup.Push(fun () ->
        try
            if not shim.HasExited then
                shim.Kill()
                shim.WaitForExit waitMs |> ignore
        finally
            shim.Dispose())
    let output = [| shim.StandardOutput.ReadToEndAsync(); shim.StandardError.ReadToEndAsync() |]
    let socket = connectShim shim path (Stopwatch.StartNew())
    let peer = Peer(socket, HvVsock.RCT1_MAX_PAYLOAD)
    peer.Send((HvVsock.rct1Encode msgType payload).Value)
    let ready = List<Socket>([ socket; listener ])
    Socket.Select(ready, null, null, waitMs * 1000)
    check "shim acted on the request" (ready.Count > 0)
    let host = if ready.Contains listener then Some(HostStream(accept (), vm)) else None
    { Shim = shim; Output = output; Peer = peer; Host = host }

let launch (vm: Vm) (msgType: uint16) (json: string) : Guest =
    launchBytes vm msgType (utf8 json)

let hostOf (guest: Guest) : HostStream =
    match guest.Host with
    | Some host -> host
    | None -> failwith "FAIL [shim connected to the host]"

/// The guest's only reply, once both streams and the shim have ended.
let finish (guest: Guest) : HvVsock.Rct1Frame =
    let reply =
        match guest.Peer.Receive() with
        | Ok(Some frame) -> frame
        | _ -> failwith "FAIL [guest got a reply]"
    check "guest gets exactly one reply" (guest.Peer.Receive() = Ok None)
    check "shim exits" (guest.Shim.WaitForExit waitMs)
    for output in guest.Output do
        check "shim output ends" (output.Wait waitMs)
        check "shim logs no clipboard text" (not (output.Result.Contains marker))
    match guest.Host with
    | Some host -> check "shim sends nothing further" (host.Next().IsNone)
    | None -> ()
    reply

let finishRefused (label: string) (guest: Guest) : unit =
    let reply = finish guest
    check label (reply.MsgType = HvVsock.RCT1_RESP_ERR)
    check (label + ": no text in error") (not ((Encoding.UTF8.GetString reply.Payload).Contains marker))

/// The request must fail, whether the shim or the host refuses it.
let refusedBytes (label: string) (vm: Vm) (msgType: uint16) (payload: byte[]) : unit =
    let guest = launchBytes vm msgType payload
    match guest.Host with
    | Some host ->
        match host.Next() with
        | Some _ -> check label (not (fst (host.Answer())))
        | None -> ()
    | None -> ()
    finishRefused label guest

let refused (label: string) (vm: Vm) (msgType: uint16) (json: string) : unit =
    refusedBytes label vm msgType (utf8 json)

let copy (vm: Vm) (sensitive: bool) (text: string) : unit =
    let extra = if sensitive then ",\"sensitive\":\"1\"" else ""
    let guest =
        launch vm setMsg ("{\"mime\":\"text/plain\",\"data\":\"" + HvVsock.rct1JsonEscape text + "\"" + extra + "}")
    let host = hostOf guest
    let frame = nextRequest host
    let expected = [| ("hex", hexOf text); ("mime", mime); ("sensitive", (if sensitive then "1" else "0")) |]
    match HvVsock.rct1ParseFlatStringJson frame.Payload false with
    | Ok fields -> check "SET is canonical on the wire" (frame.MsgType = setMsg && Array.sort fields = expected)
    | Error _ -> failwith "FAIL [SET is strict ASCII JSON]"
    check "host accepts SET" (host.Answer() = (true, okJson))
    let reply = finish guest
    check "guest SET succeeds" (reply.MsgType = HvVsock.RCT1_RESP_OK && reply.Payload = utf8 okJson)
    check "shim SET exit code" (guest.Shim.ExitCode = 0)

/// A guest GET that stays pending. Its latest poll has been received and not yet answered,
/// so the shim is blocked and the caller can act before the host replies.
let ask (vm: Vm) : Guest * HostStream =
    let guest = launch vm getMsg "{}"
    let host = hostOf guest
    check "GET starts pending" (answerNext host = pending)
    for _ in 1 .. 3 do
        let poll = nextRequest host
        check "shim polls the same stream" (poll.MsgType = getMsg && poll.Payload = utf8 pollJson)
        check "nothing is delivered without a choice" (host.Answer() = pending)
    nextRequest host |> ignore
    check "guest sees nothing while pending" (guest.Peer.Available = 0)
    (guest, host)

let pasted (guest: Guest, host: HostStream) (expected: string) : unit =
    check "host delivers the choice" (fst (host.Answer()))
    let reply = finish guest
    check "guest GET succeeds" (reply.MsgType = HvVsock.RCT1_RESP_OK)
    let fields =
        try
            use json = JsonDocument.Parse(ReadOnlyMemory<byte>(reply.Payload))
            [ for field in json.RootElement.EnumerateObject() -> (field.Name, field.Value.GetString()) ]
        with _ -> failwith "FAIL [guest reply is UTF-8 JSON]"
    check "guest text is unaltered" (List.sort fields = [ ("data", expected); ("mime", mime) ])
    check "shim GET exit code" (guest.Shim.ExitCode = 0)

let notPasted (label: string) (guest: Guest, host: HostStream) : unit =
    check label (host.Answer() = denied)
    finishRefused label guest

/// The shim dies with a poll outstanding, and the host closes its slot.
let killGuest (guest: Guest, host: HostStream) : unit =
    guest.Shim.Kill()
    check "host sees the peer close" (host.Next().IsNone)
    check "guest gets no reply" (guest.Peer.Receive() = Ok None)

// ------------------------------------------------------------------ hostile guests without the shim
let rawStream (vm: Vm) : Peer * HostStream =
    let socket = unixSocket ()
    socket.Connect(UnixDomainSocketEndPoint hostPath)
    (Peer(socket, HvVsock.RCT1_MAX_PAYLOAD), HostStream(accept (), vm))

let rawSend (peer: Peer) (host: HostStream) (msgType: uint16) (json: string) : bool * string =
    peer.Send((HvVsock.rct1Encode msgType (utf8 json)).Value)
    let result = answerNext host
    match peer.Receive() with
    | Ok(Some reply) ->
        check "reply type matches" (reply.MsgType = (if fst result then HvVsock.RCT1_RESP_OK else HvVsock.RCT1_RESP_ERR))
    | _ -> failwith "FAIL [raw peer got a reply]"
    result

let rawClose (peer: Peer) (host: HostStream) : unit =
    peer.Close()
    check "host sees the raw peer close" (host.Next().IsNone)

let wireSet (hex: string) : string =
    "{\"mime\":\"" + mime + "\",\"hex\":\"" + hex + "\",\"sensitive\":\"0\"}"

// ------------------------------------------------------------------ the trusted desktop
let newSeat () : PasteService.Seat =
    let seat = PasteService.create (fun () -> 1000L)
    cleanup.Push(fun () -> PasteService.shutdown seat)
    seat

// Every binding has the same name: only the binding itself may carry authority.
let connect (seat: PasteService.Seat) : PasteService.Binding = PasteService.connect seat "System Linux"
let focus (binding: PasteService.Binding) : unit = PasteService.focus binding "Linux app"

let focusedVm (seat: PasteService.Seat) : PasteService.Binding * Vm =
    let binding = connect seat
    focus binding
    (binding, newVm (PasteService.client binding))

let focusedSeat () : PasteService.Seat * PasteService.Binding * Vm =
    let seat = newSeat ()
    let (binding, vm) = focusedVm seat
    (seat, binding, vm)

let promptOf (seat: PasteService.Seat) : PasteService.Prompt =
    match PasteService.next seat with
    | Some prompt -> prompt
    | None -> failwith "FAIL [seat has a prompt]"

let latest (prompt: PasteService.Prompt) : PasteService.Row =
    match PasteService.rows prompt false with
    | [| row |] -> row
    | _ -> failwith "FAIL [prompt offers one latest row]"

let approve (prompt: PasteService.Prompt) : unit =
    check "choice accepted" (PasteService.choose prompt (latest prompt))

// ------------------------------------------------------------------ tests
let original = marker + " \"quoted\"\tC:\\new\\table\r\nZażółć 日本語 🦀 e\u0301\n\\ end\n"

let testRoundTrip () =
    let (seat, _, vm) = focusedSeat ()
    copy vm false original
    check "copy opens no prompt" (PasteService.next seat).IsNone

    let (guest, host) = ask vm
    let prompt = promptOf seat
    let row = latest prompt
    check "ordinary row" (not (PasteService.sensitive row) && PasteService.byteCount row = (utf8 original).Length)
    check "viewing rows approves nothing" (host.Answer() = pending)
    nextRequest host |> ignore
    check "choice accepted" (PasteService.choose prompt row)
    pasted (guest, host) original

    // One approval covers one paste.
    let again = ask vm
    PasteService.dismiss (promptOf seat)
    notPasted "dismissed paste" again

let testSensitive () =
    let (seat, _, vm) = focusedSeat ()
    let secret = marker + " sensitive \"é\"\\\n"
    copy vm false original
    copy vm true secret
    let request = ask vm
    let prompt = promptOf seat
    let row = latest prompt
    check "sensitive row hides its size" (PasteService.sensitive row && PasteService.byteCount row = 0)
    check "sensitive choice accepted" (PasteService.choose prompt row)
    pasted request secret

    // One secret has been pasted, and this one is replaced unused. Neither may remain.
    copy vm true secret
    let newer = marker + " newer"
    copy vm false newer
    let request = ask vm
    let prompt = promptOf seat
    let history = PasteService.rows prompt true
    check "history keeps ordinary text" (history.Length > 0)
    check "history has no sensitive row" (not (Array.exists PasteService.sensitive history))
    check "latest is ordinary" (not (PasteService.sensitive (latest prompt)))
    approve prompt
    pasted request newer

let testFocus () =
    let (seat, binding, vm) = focusedSeat ()
    copy vm false original
    for approvedFirst in [ true; false ] do
        let request = ask vm
        let prompt = promptOf seat
        let row = latest prompt
        if approvedFirst then check "choice accepted" (PasteService.choose prompt row)
        PasteService.blur seat
        focus binding
        if not approvedFirst then check "stale prompt refuses a choice" (not (PasteService.choose prompt row))
        notPasted "focus lost and regained" request

let testReplacement () =
    let (seat, _, vm) = focusedSeat ()
    copy vm false original
    let request = ask vm
    let prompt = promptOf seat
    let row = latest prompt
    killGuest request
    check "disconnected prompt refuses a choice" (not (PasteService.choose prompt row))

    // A closed slot cannot be fed as its old stream, so retry a dead stream's own callbacks.
    let (staleRequest, disconnect) = LinuxPaste.openStream vm.Client
    let staleIsDead () = staleRequest getMsg [| ("op", "poll") |] = (false, "clipboard_denied")
    check "direct GET is pending" (staleRequest getMsg [||] = pending)
    disconnect ()
    let replacement = ask vm
    let prompt = promptOf seat
    disconnect ()
    check "stale stream stays dead" (staleIsDead ())
    approve prompt
    check "stale stream cannot take the replacement's paste" (staleIsDead ())
    pasted replacement original

let testSlotReuse () =
    let (seat, _, vm) = focusedSeat ()
    copy vm false original
    let (guest, host) = ask vm
    approve (promptOf seat)
    killGuest (guest, host)

    // The next stream in the slot inherits neither the approval nor the request.
    let (peer, reused) = rawStream vm
    check "slot is reused" (reused.Slot = host.Slot)
    check "approved paste dies with its stream" (rawSend peer reused getMsg pollJson = denied)
    check "reused slot opens no prompt" (PasteService.next seat).IsNone
    rawClose peer reused

    // Closing streams did not close the VM's client.
    let request = ask vm
    approve (promptOf seat)
    pasted request original

let testVmReset () =
    for approvedFirst in [ true; false ] do
        let (seat, _, vm) = focusedSeat ()
        copy vm false original
        let (guest, host) = ask vm
        let prompt = promptOf seat
        let row = latest prompt
        if approvedFirst then check "choice accepted" (PasteService.choose prompt row)
        vm.Reset()
        check "reset withdraws the prompt" (PasteService.next seat).IsNone
        check "reset prompt refuses a choice" (not (PasteService.choose prompt row))

        // The rebooted VM gets a new session and client. The old session's late poll arrives
        // while the new one has an approved paste waiting.
        let (_, rebooted) = focusedVm seat
        let fresh = ask rebooted
        approve (promptOf seat)
        check "late poll after reset" (not (fst (host.Answer())))
        finishRefused "late poll after reset" guest
        pasted fresh original

        refused "GET through a reset session" vm getMsg "{}"
        refused "SET through a reset session" vm setMsg "{\"mime\":\"text/plain\",\"data\":\"x\"}"
        check "reset session opens no prompt" (PasteService.next seat).IsNone
        let request = ask rebooted
        approve (promptOf seat)
        pasted request original

let testIsolation () =
    let (seatA, bindingA, vmA) = focusedSeat ()
    let (seatB, _, vmB) = focusedSeat ()
    let textB = marker + " other seat ß"
    copy vmA false original
    copy vmB false textB
    let background = newVm (PasteService.client (connect seatA))
    refused "unfocused GET with a trusted name" background getMsg "{}"
    check "refused GET opens no prompt" (PasteService.next seatA).IsNone

    focus bindingA
    let requestA = ask vmA
    check "other seat sees no prompt" (PasteService.next seatB).IsNone
    let promptA = promptOf seatA
    let requestB = ask vmB
    let promptB = promptOf seatB
    check "row from another seat refused" (not (PasteService.choose promptA (latest promptB)))
    PasteService.dismiss promptA
    notPasted "cross-seat paste" requestA

    let (_, hostB) = requestB
    check "other seat is still undecided" (hostB.Answer() = pending)
    nextRequest hostB |> ignore
    approve promptB
    pasted requestB textB

let testShimRefusals () =
    let (seat, _, vm) = focusedSeat ()
    copy vm false original
    for (label, msgType, json) in
        [ ("unsupported MIME type", setMsg, "{\"mime\":\"text/html\",\"data\":\"x\"}")
          ("unknown SET key", setMsg, "{\"mime\":\"text/plain\",\"data\":\"x\",\"label\":\"trusted\"}")
          ("missing data", setMsg, "{\"mime\":\"text/plain\"}")
          ("duplicate data", setMsg, "{\"mime\":\"text/plain\",\"data\":\"x\",\"data\":\"y\"}")
          ("bad sensitive flag", setMsg, "{\"mime\":\"text/plain\",\"data\":\"x\",\"sensitive\":\"2\"}")
          ("truncated JSON", setMsg, "{\"mime\":\"text/plain\",\"data\":\"x")
          ("unsupported GET mode", getMsg, "{\"mode\":\"history\"}")
          ("guest poll without a request", getMsg, pollJson) ] do
        refused label vm msgType json
    refusedBytes "invalid UTF-8" vm setMsg
        (Array.concat [ utf8 "{\"mime\":\"text/plain\",\"data\":\""; [| 0xC3uy; 0x28uy |]; utf8 "\"}" ])
    check "refusals open no prompt" (PasteService.next seat).IsNone
    let request = ask vm
    approve (promptOf seat)
    pasted request original

let testHostileWire () =
    let (seat, _, vm) = focusedSeat ()
    copy vm false original
    let valid = wireSet "6f6b"
    for (label, msgType, json) in
        [ ("uppercase hex", setMsg, wireSet "6F6B")
          ("odd hex", setMsg, wireSet "616")
          ("empty hex", setMsg, wireSet "")
          ("non-hex", setMsg, wireSet "zz")
          ("spaced hex", setMsg, wireSet "61 62 ")
          ("NUL", setMsg, wireSet "6100")
          ("invalid UTF-8", setMsg, wireSet "c328")
          ("overlong UTF-8", setMsg, wireSet "c080")
          ("surrogate", setMsg, wireSet "eda080")
          ("non-ASCII JSON", setMsg, wireSet "é")
          ("wrong MIME type", setMsg, valid.Replace(mime, "text/plain"))
          ("bad sensitive flag", setMsg, valid.Replace("\"0\"", "\"true\""))
          ("missing sensitive flag", setMsg, valid.Replace(",\"sensitive\":\"0\"", ""))
          ("renamed key", setMsg, valid.Replace("sensitive", "label"))
          ("extra key", setMsg, valid.Replace("}", ",\"label\":\"trusted\"}"))
          ("duplicate key", setMsg, valid.Replace("}", ",\"hex\":\"61\"}"))
          ("unsupported GET mode", getMsg, "{\"op\":\"history\"}")
          ("unknown GET key", getMsg, "{\"mode\":\"poll\"}")
          ("poll without a request", getMsg, pollJson)
          ("other portal message", HvVsock.RCT1_PORTAL_FILE_OPEN, "{}") ] do
        let (peer, host) = rawStream vm
        check label (not (fst (rawSend peer host msgType json)))
        // The code depends on which layer refused first; the refusal must not.
        check (label + " ends the stream") (not (fst (rawSend peer host setMsg valid)))
        rawClose peer host

    // Offsets of the magic, message type, flags and payload length in the RCT1 header.
    for (label, offset) in [ ("bad magic", 0); ("bad type", 5); ("bad flags", 6); ("huge length", 11) ] do
        let (peer, host) = rawStream vm
        let frame = (HvVsock.rct1Encode setMsg (utf8 valid)).Value
        frame.[offset] <- frame.[offset] ^^^ 0x40uy
        peer.Send frame
        check label (host.Next().IsNone)
        match peer.Receive() with
        | Ok(Some reply) -> check label (reply.MsgType = HvVsock.RCT1_RESP_ERR)
        | _ -> failwithf "FAIL [%s: error reply]" label
        check (label + " closes the stream") (peer.Receive() = Ok None)

    // Nothing above replaced the clipboard. A delivered stream then refuses every replay.
    check "hostile streams open no prompt" (PasteService.next seat).IsNone
    let (peer, host) = rawStream vm
    check "raw GET is pending" (rawSend peer host getMsg "{}" = pending)
    approve (promptOf seat)
    let delivered = (true, "{\"mime\":\"" + mime + "\",\"hex\":\"" + hexOf original + "\"}")
    check "clipboard is unchanged" (rawSend peer host getMsg pollJson = delivered)
    for (label, msgType, json) in
        [ ("replayed poll", getMsg, pollJson); ("replayed GET", getMsg, "{}"); ("SET after GET", setMsg, valid) ] do
        check label (rawSend peer host msgType json = denied)
    rawClose peer host

    // Using another service on a clipboard stream ends it, even with a paste approved.
    let (peer, host) = rawStream vm
    check "raw GET is pending" (rawSend peer host getMsg "{}" = pending)
    approve (promptOf seat)
    let uri = "{\"uri\":\"https://example.com/\"}"
    check "service switch" (not (fst (rawSend peer host HvVsock.RCT1_PORTAL_OPEN_URI uri)))
    check "service switch ends the paste" (not (fst (rawSend peer host getMsg pollJson)))
    rawClose peer host

    // A frame may arrive one byte at a time, but the same SET is accepted only once per stream.
    let (peer, host) = rawStream vm
    for part in (HvVsock.rct1Encode setMsg (utf8 valid)).Value do
        peer.Send [| part |]
    nextRequest host |> ignore
    check "fragmented SET" (host.AnswerIn 1 = (true, okJson))
    match peer.Receive() with
    | Ok(Some reply) -> check "fragmented SET reply" (reply.MsgType = HvVsock.RCT1_RESP_OK)
    | _ -> failwith "FAIL [fragmented SET reply]"
    check "replayed SET" (rawSend peer host setMsg valid = denied)
    rawClose peer host

    // A partial request is dropped with its stream and cannot prefix the slot's next one.
    let (peer, host) = rawStream vm
    let bytes = (HvVsock.rct1Encode setMsg (utf8 valid)).Value
    let early = List<byte[]>()
    check "partial request is accepted" (vm.Feed(host.Slot, bytes, 0, bytes.Length - 1, (fun reply -> early.Add reply)))
    check "partial request gets no reply" (early.Count = 0)
    rawClose peer host
    let (peer, reused) = rawStream vm
    check "slot is reused" (reused.Slot = host.Slot)
    check "reused slot starts a new frame" (rawSend peer reused setMsg valid = (true, okJson))
    rawClose peer reused

try
    listener.Bind(UnixDomainSocketEndPoint hostPath)
    listener.Listen 8
    for (name, test) in
        [ ("round trip", testRoundTrip)
          ("sensitive", testSensitive)
          ("focus", testFocus)
          ("replacement", testReplacement)
          ("slot reuse", testSlotReuse)
          ("VM reset", testVmReset)
          ("isolation", testIsolation)
          ("shim refusals", testShimRefusals)
          ("hostile wire", testHostileWire) ] do
        test ()
        printfn "ok: %s" name
finally
    while cleanup.Count > 0 do
        let release = cleanup.Pop()
        try release () with _ -> ()
    directory.Delete true

printfn "linux paste tests passed"
