// Linux file portal end to end: guest client <-> compiled C shim <-> LinuxPortal <-> Powerbox <-> scoped VFS.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_linux_portal.fsx PATH_TO_COMPILED_SHIM
//
// This process plays both the guest client and the trusted host over real Unix
// sockets, pumping one request at a time. "Direct" sessions are a hostile guest
// that skips the shim and talks to the host socket itself. Tests of one VM's
// shared session run its slots over the real vsock mux instead of sockets.
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../services/storage/PowerboxService.fs"
#load "../user/linux/LinuxCompartments.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../user/linux/LinuxPortal.fs"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.RegularExpressions
open System.Threading

// VfsScope stays unopened: bare Ok/Error are Result, VfsScope.Ok/Err are ScopeResult.
let check label cond = if not cond then failwithf "FAIL [%s]" label

let scoped label result =
    match result with
    | VfsScope.Ok value -> value
    | VfsScope.Err e -> failwithf "FAIL [%s]: %A" label e

let shimPath =
    match fsi.CommandLineArgs with
    | [| _; path |] when File.Exists path -> Path.GetFullPath path
    | _ -> failwith "usage: test_linux_portal.fsx PATH_TO_COMPILED_SHIM"

let OPEN = HvVsock.RCT1_PORTAL_FILE_OPEN
let SAVE = HvVsock.RCT1_PORTAL_FILE_SAVE
let waitMs = 5000L

// ---------- Sockets and the hand pump ----------

type Session =
    { Client: Socket
      Host: Socket
      Portal: LinuxPortal.Session
      Direct: bool
      Kind: uint16
      Decoder: HvVsock.Rct1Decoder
      Replies: Queue<HvVsock.Rct1Frame>
      HostSeen: ResizeArray<byte>
      mutable Sent: int
      mutable HostOpen: bool
      mutable ClientOpen: bool }

type Reply =
    | Frame of uint16 * string
    | Hangup
    /// Direct sessions only: the host consumed every byte and said nothing.
    | Silent

let temp = Directory.CreateTempSubdirectory "rbt-portal-"
let shimSocket = Path.Combine (temp.FullName, "shim.sock")
let hostSocket = Path.Combine (temp.FullName, "host.sock")
let newSocket () = new Socket (AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
let listener = newSocket ()
let shim = new Process ()
let sessions = ResizeArray<Session> ()
let mutable shimStarted = false

let cleanup () =
    try
        for s in sessions.ToArray () do
            s.Client.Dispose ()
            s.Host.Dispose ()
        listener.Dispose ()
        if shimStarted && not shim.HasExited then
            shim.Kill ()
            shim.WaitForExit 5000 |> ignore
    finally
        if Directory.Exists temp.FullName then Directory.Delete (temp.FullName, true)

let peerGone (e: SocketException) =
    e.SocketErrorCode = SocketError.ConnectionReset || e.SocketErrorCode = SocketError.Shutdown

// Split the header and the start of the payload; batch the rest so that a full
// frame cannot fill the socket buffer with tiny segments.
let shortWrites = [| 1; 3; 11; 2; 64 |]

let sendShort (socket: Socket) (bytes: byte[]) =
    let mutable off = 0
    let mutable turn = 0
    while off < bytes.Length do
        let size = if turn < shortWrites.Length then shortWrites.[turn] else 1000
        off <- off + socket.Send (bytes, off, min size (bytes.Length - off), SocketFlags.None)
        turn <- turn + 1

/// Zero means the peer is gone.
let receive (socket: Socket) (buffer: byte[]) off len =
    try socket.Receive (buffer, off, len, SocketFlags.None)
    with :? SocketException as e when peerGone e -> 0

// Each socket session is a VM of its own with one stream, in its last mux slot.
let onlySlot = HvVsock.maxStreams - 1

let hangUp s =
    if s.HostOpen then
        s.HostOpen <- false
        LinuxPortal.closeSlot s.Portal onlySlot
        s.Host.Dispose ()

let pumpHost s =
    let buffer = Array.zeroCreate<byte> 32
    let n = receive s.Host buffer 3 23
    if n = 0 then hangUp s
    else
        s.HostSeen.AddRange (Array.sub buffer 3 n)
        if not (LinuxPortal.feedSlot s.Portal onlySlot buffer 3 n (sendShort s.Host)) then hangUp s

let pumpClient s =
    let buffer = Array.zeroCreate<byte> 29
    let n = receive s.Client buffer 0 buffer.Length
    if n = 0 then s.ClientOpen <- false
    else
        match HvVsock.rct1Feed s.Decoder buffer 0 n with
        | Ok frames -> for frame in frames do s.Replies.Enqueue frame
        | Error e -> failwithf "FAIL [reply framing]: %s" e

/// Service whichever ends are readable. False if neither was.
let step s (timeoutMs: int) =
    let ready = ResizeArray<Socket> ()
    if s.HostOpen then ready.Add s.Host
    if s.ClientOpen then ready.Add s.Client
    if ready.Count = 0 then false
    else
        Socket.Select (ready, null, null, timeoutMs * 1000)
        let host = ready.Contains s.Host
        let client = ready.Contains s.Client
        if host then pumpHost s
        if client then pumpClient s
        host || client

// ---------- Client requests ----------

let secretPath = "vault-dir/payroll.bin"
let newPath = "vault-dir/fresh.bin"
let secrets = [ "vault-dir"; "payroll"; "fresh.bin"; "Private source"; "Test VM" ]

/// Every reply the guest ever sees passes through here.
let inspect (frame: HvVsock.Rct1Frame) =
    let text = Encoding.ASCII.GetString frame.Payload
    for secret in secrets do
        check ("reply leaks " + secret) (not (text.Contains secret))
    if frame.MsgType = HvVsock.RCT1_RESP_ERR then
        check ("error shape " + text) (Regex.IsMatch (text, "\\A\\{\"error\":\"[a-z_]{1,64}\"\\}\\z"))
    else check "reply type" (frame.MsgType = HvVsock.RCT1_RESP_OK)
    Frame (frame.MsgType, text)

let receiveReply s =
    let clock = Stopwatch.StartNew ()
    let mutable result = None
    while result.IsNone do
        if s.Replies.Count > 0 then result <- Some (inspect (s.Replies.Dequeue ()))
        elif not s.ClientOpen then result <- Some Hangup
        else
            // Host replies are emitted inside feed, so once it has every byte
            // any reply is already readable.
            let idle = s.Direct && s.HostSeen.Count >= s.Sent
            if not (step s (if idle then 0 else 100)) then
                if idle then result <- Some Silent
                elif clock.ElapsedMilliseconds > waitMs then
                    failwithf "FAIL [reply timeout]: shim exited=%b" shim.HasExited
    result.Value

let encode kind (text: string) = (HvVsock.rct1EncodeText kind text).Value

let sendRaw s (bytes: byte[]) =
    s.Sent <- s.Sent + bytes.Length
    try sendShort s.Client bytes
    with :? SocketException as e when peerGone e -> ()

let ask s text =
    sendRaw s (encode s.Kind text)
    receiveReply s

let expect label s request response =
    match ask s request with
    | Frame (kind, text) when kind = HvVsock.RCT1_RESP_OK && text = response -> ()
    | other -> failwithf "FAIL [%s]: %A" label other

/// Disconnect the client and wait until the host has seen it.
let finish s =
    s.ClientOpen <- false
    s.Client.Dispose ()
    let clock = Stopwatch.StartNew ()
    while s.HostOpen do
        if not (step s 100) && clock.ElapsedMilliseconds > waitMs then
            failwith "FAIL [host never saw the disconnect]"

let POLL = """{"op":"poll"}"""
let COMMIT = """{"op":"commit"}"""
let CANCEL = """{"op":"cancel"}"""
let PENDING = """{"state":"pending"}"""
let STAGED = """{"state":"staged"}"""
let CLOSED = """{"state":"closed"}"""
let readOp (offset: string) (count: string) = sprintf "{\"op\":\"read\",\"offset\":\"%s\",\"count\":\"%s\"}" offset count
let writeOp (offset: string) (data: string) = sprintf "{\"op\":\"write\",\"offset\":\"%s\",\"data\":\"%s\"}" offset data
let truncateOp (size: string) = sprintf "{\"op\":\"truncate\",\"size\":\"%s\"}" size
let hex (bytes: byte[]) = (Convert.ToHexString bytes).ToLowerInvariant ()
let dataReply bytes = sprintf "{\"data\":\"%s\"}" (hex bytes)

/// After a terminal reply nothing on the stream may succeed again.
let ended label s =
    for request in [ POLL; COMMIT; "{}" ] do
        match ask s request with
        | Frame (kind, _) when kind = HvVsock.RCT1_RESP_OK -> failwithf "FAIL [%s]: stream survived its end" label
        | _ -> ()
    finish s

/// The bytes must be refused, by an error or a disconnect, and end the stream.
let refusedRaw label s bytes =
    sendRaw s bytes
    match receiveReply s with
    | Hangup -> ()
    | Frame (kind, _) when kind = HvVsock.RCT1_RESP_ERR -> ()
    | other -> failwithf "FAIL [%s]: %A" label other
    ended label s

let refused label s text = refusedRaw (label + " " + text) s (encode s.Kind text)

let errorReply code = Frame (HvVsock.RCT1_RESP_ERR, sprintf "{\"error\":\"%s\"}" code)

/// An honest failure reported by the host: exactly this error, not just a hangup.
let failed label s text code =
    let reply = ask s text
    if reply <> errorReply code then failwithf "FAIL [%s]: %A, not %s" label reply code
    ended label s

let connect path =
    let clock = Stopwatch.StartNew ()
    let mutable result : Socket option = None
    while result.IsNone do
        let socket = newSocket ()
        try
            socket.Connect (UnixDomainSocketEndPoint path)
            result <- Some socket
        with :? SocketException ->
            socket.Dispose ()
            if shim.HasExited || clock.ElapsedMilliseconds > waitMs then reraise ()
            Thread.Sleep 10
    result.Value

let openSession direct kind portal =
    let client = connect (if direct then hostSocket else shimSocket)
    if not (listener.Poll (int waitMs * 1000, SelectMode.SelectRead)) then
        client.Dispose ()
        failwith "FAIL [no connection reached the host]"
    let host = listener.Accept ()
    for socket in [ client; host ] do
        socket.SendTimeout <- int waitMs
        socket.ReceiveTimeout <- int waitMs
    let s =
        { Client = client; Host = host; Portal = portal; Direct = direct; Kind = kind
          Decoder = HvVsock.createRct1Decoder 8448
          Replies = Queue (); HostSeen = ResizeArray ()
          Sent = 0; HostOpen = true; ClientOpen = true }
    sessions.Add s
    s

// ---------- Trusted host ----------

type Machine =
    { Owner: VfsScope.Grant
      Shared: VfsScope.Grant
      Desktop: PowerboxService.Desktop }

// Every byte value, longer than one maximum read.
let original = Array.init 5000 (fun i -> byte (i * 7 + i / 256))
let sameSize = original |> Array.map (fun b -> b ^^^ 0xFFuy)

let withMachine run =
    let provider = VfsScope.createMemProvider ()
    let grant holder = scoped "root grant" (VfsScope.issueRootGrant provider holder "" VfsScope.ReadWrite 1048576L 64)
    let owner = grant 1L
    scoped "mkdir" (VfsScope.mkdir owner "vault-dir")
    scoped "seed" (VfsScope.write owner secretPath original)
    let shared = grant 2L
    let desktop = PowerboxService.create [| "Private source", shared |]
    try run { Owner = owner; Shared = shared; Desktop = desktop }
    finally PowerboxService.shutdown desktop

let ownerWrite m path bytes = scoped "owner write" (VfsScope.write m.Owner path bytes)

/// The whole volume, so abandoned staging files are caught too.
let rec files (grant: VfsScope.Grant) dir : (string * byte[])[] =
    scoped "owner list" (VfsScope.list grant dir)
    |> Array.collect (fun (e: VfsScope.DirEntry) ->
        let path = if dir = "" then e.Name else dir + "/" + e.Name
        if e.Kind = VfsScope.Dir then files grant path
        else [| path, scoped "owner read" (VfsScope.read grant path) |])
    |> Array.sortBy fst

let checkFiles label m (expected: (string * byte[]) list) =
    check (label + ": files") (files m.Owner "" = (expected |> List.sortBy fst |> List.toArray))

let untouched label m = checkFiles label m [ secretPath, original ]
let noPrompt label m = check (label + ": no prompt left") (PowerboxService.next m.Desktop).IsNone

/// The user picks `path`. A replacement is previewed before it is approved.
let choose prompt path replace =
    if replace then scoped "preview" (PowerboxService.previewReplacement prompt 0 path)
    scoped "choose" (PowerboxService.choose prompt 0 path replace)

/// The prompt was answered or withdrawn, so an approval must grant nothing.
let stale label prompt replace =
    check label (PowerboxService.choose prompt 0 secretPath replace = VfsScope.Err VfsScope.Closed)

let session direct kind m =
    LinuxPortal.createSession (Some (PowerboxService.connect m.Desktop "Test VM")) None
    |> openSession direct kind

/// Start a request and return it with the prompt the user now sees.
let start direct kind m =
    let s = session direct kind m
    let hints = """{"title":"payroll please","default_name":"payroll.bin"}"""
    expect "start" s (if direct then "{}" else hints) PENDING
    check "host sees no client hints" (s.HostSeen.ToArray () = encode kind "{}")
    match PowerboxService.next m.Desktop with
    | None -> failwith "FAIL [start]: no prompt"
    | Some prompt ->
        check "prompt requester" (PowerboxService.requester prompt = "Test VM")
        let wanted = if kind = OPEN then Powerbox.OpenDocument else Powerbox.SaveAs
        check "prompt kind" (PowerboxService.kind prompt = wanted)
        s, prompt

/// Start, let the user pick `path`, and collect the choice.
let activate direct kind path replace m =
    let s, prompt = start direct kind m
    expect "pending before choice" s POLL PENDING
    choose prompt path replace
    expect "selection" s POLL (if kind = OPEN then """{"state":"document"}""" else """{"state":"save"}""")
    noPrompt "selected" m
    s

// ---------- Through the shim ----------

let testRead () =
    withMachine (fun m ->
        let s = activate false OPEN secretPath false m
        expect "first read" s (readOp "0" "4096") (dataReply original.[..4095])
        expect "short read at end" s (readOp "4096" "4096") (dataReply original.[4096..])
        expect "read at end" s (readOp "5000" "1") (dataReply [||])
        expect "unaligned reread" s (readOp "255" "3") (dataReply original.[255..257])
        expect "close document" s CANCEL CLOSED
        ended "closed document" s
        untouched "read" m)

let testCancellation () =
    withMachine (fun m ->
        for kind in [ OPEN; SAVE ] do
            // The user declines.
            let s, prompt = start false kind m
            PowerboxService.dismiss prompt
            failed "dismissed" s POLL "cancelled"
            noPrompt "dismissed" m

            // The app withdraws; the prompt can no longer grant anything, even
            // a replacement the user had already previewed.
            let replace = (kind = SAVE)
            let preview prompt =
                if replace then scoped "preview" (PowerboxService.previewReplacement prompt 0 secretPath)
            let s, prompt = start false kind m
            preview prompt
            expect "cancel pending" s CANCEL CLOSED
            noPrompt "cancelled" m
            stale "stale prompt" prompt replace
            ended "cancelled" s

            // The app disappears.
            let s, prompt = start false kind m
            preview prompt
            finish s
            noPrompt "disconnected" m
            stale "orphaned prompt" prompt replace

        // Staged bytes vanish on cancel and on disconnect, for new and existing files.
        for path, replace in [ newPath, false; secretPath, true ] do
            let s = activate false SAVE path replace m
            expect "stage" s (writeOp "0" "00ff") STAGED
            expect "cancel save" s CANCEL CLOSED
            ended "cancelled save" s
            untouched "cancelled save" m

            let s = activate false SAVE path replace m
            expect "stage" s (writeOp "0" "00ff") STAGED
            finish s
            untouched "disconnected save" m)

let testSave () =
    for path, replace in [ newPath, false; secretPath, true ] do
        withMachine (fun m ->
            let s = activate false SAVE path replace m
            expect "full write" s (writeOp "0" (hex sameSize.[..4095])) STAGED
            expect "second write" s (writeOp "4096" (hex sameSize.[4096..])) STAGED
            expect "overwrite" s (writeOp "10" "00ff80") STAGED
            expect "truncate" s (truncateOp "4999") STAGED
            untouched "before commit" m
            expect "commit" s COMMIT """{"state":"committed"}"""
            let saved = Array.copy sameSize.[..4998]
            Array.blit [| 0uy; 0xFFuy; 0x80uy |] 0 saved 10 3
            ended "committed" s
            let others = if replace then [] else [ (secretPath, original) ]
            checkFiles "commit" m ((path, saved) :: others))

let testRevocation () =
    withMachine (fun m ->
        let s = activate false OPEN secretPath false m
        expect "read before revoke" s (readOp "0" "4") (dataReply original.[..3])
        VfsScope.revoke m.Shared
        failed "read after revoke" s (readOp "0" "4") "revoked"
        untouched "revoked read" m)
    withMachine (fun m ->
        let s = activate false SAVE newPath false m
        expect "stage before revoke" s (writeOp "0" "00ff") STAGED
        VfsScope.revoke m.Shared
        failed "commit after revoke" s COMMIT "revoked"
        untouched "revoked save" m)

let testConcurrentEdits () =
    // The owner replaces the file with different bytes of the same length.
    withMachine (fun m ->
        let s = activate false OPEN secretPath false m
        expect "read before edit" s (readOp "0" "4") (dataReply original.[..3])
        ownerWrite m secretPath sameSize
        failed "changed document" s (readOp "0" "4") "changed"
        checkFiles "changed document" m [ secretPath, sameSize ])
    withMachine (fun m ->
        let s = activate false SAVE secretPath true m
        expect "stage replacement" s (writeOp "0" "00ff") STAGED
        ownerWrite m secretPath sameSize
        failed "changed target" s COMMIT "conflict"
        checkFiles "changed target" m [ secretPath, sameSize ])
    // Someone else creates the name the user approved as new.
    withMachine (fun m ->
        let s = activate false SAVE newPath false m
        expect "stage new file" s (writeOp "0" "00ff") STAGED
        ownerWrite m newPath [| 42uy |]
        // The memory provider reports a lost creation race as Conflict.
        failed "surprise create" s COMMIT "conflict"
        checkFiles "surprise create" m [ secretPath, original; newPath, [| 42uy |] ])

let testUnsupported () =
    for direct in [ false; true ] do
        for kind in [ OPEN; SAVE ] do
            failed "unsupported" (openSession direct kind (LinuxPortal.createSession None None)) "{}" "unsupported"

// ---------- Hostile guests ----------

/// Header only, so refusal must come before any payload is buffered.
let header kind (length: uint32) =
    let bytes = encode kind ""
    Array.blit (BitConverter.GetBytes length) 0 bytes 8 4
    bytes

let badStarts =
    [ """{"path":"vault-dir/payroll.bin"}"""
      """{"id":"1"}"""
      """{"op":"list","path":""}"""
      """{"op":"choose","source":"0","path":"vault-dir/payroll.bin"}"""
      """{"default_name":"payroll.bin","default_name":"payroll.bin"}"""
      POLL
      COMMIT
      readOp "0" "16"
      writeOp "0" "00"
      "[]"
      "{}{}" ]

// Not allowed in any state after the start.
let badAlways =
    [ "{}"
      """{"op":"list"}"""
      """{"op":"poll","op":"poll"}"""
      """{"op":"poll","path":"vault-dir/payroll.bin"}"""
      """{"op":"cancel","id":"1"}"""
      """{"op":"choose","source":"0","path":"vault-dir/payroll.bin"}"""
      """{"default_name":"payroll.bin"}""" ]

let badPending = badAlways @ [ readOp "0" "16"; writeOp "0" "00"; truncateOp "0"; COMMIT ]

let badDocument =
    badAlways
    @ [ writeOp "0" "00"; truncateOp "0"; COMMIT
        """{"op":"read","offset":"0","count":"16","path":"vault-dir/payroll.bin"}"""
        """{"op":"read","offset":"0"}"""
        readOp "0" "0"; readOp "0" "4097"; readOp "-1" "1"
        readOp "9223372036854775808" "1"; readOp "18446744073709551616" "1" ]

let badSave =
    badAlways
    @ [ readOp "0" "16"
        """{"op":"commit","path":"vault-dir/payroll.bin"}"""
        writeOp "0" ""; writeOp "0" "0"; writeOp "0" "0g"; writeOp "0" "FF"
        writeOp "0" (String ('0', 8194))
        writeOp "-1" "00"; writeOp "9223372036854775807" "00"; writeOp "18446744073709551616" "00"
        truncateOp "-1"; truncateOp "9223372036854775808" ]

let testHostile direct =
    let label = if direct then "host" else "shim"
    withMachine (fun m ->
        for kind in [ OPEN; SAVE ] do
            // The shim drops harmless hints, but the host accepts none at all.
            let starts = if direct then """{"default_name":"payroll.bin"}""" :: badStarts else badStarts
            for text in starts do
                refused (label + " start") (session direct kind m) text
                noPrompt (label + " bad start " + text) m
            for text in badPending do
                let s, _ = start direct kind m
                refused (label + " pending") s text
                noPrompt (label + " bad pending " + text) m

            // Switching to the other request type, or to a response type.
            for other in [ (if kind = OPEN then SAVE else OPEN); HvVsock.RCT1_RESP_OK ] do
                let s, _ = start direct kind m
                refusedRaw (label + " wrong type") s (encode other POLL)
                noPrompt (label + " wrong type") m

            // The shim caps file frames below the generic RCT1 limit.
            let tooLong = if direct then uint32 HvVsock.RCT1_MAX_PAYLOAD + 1u else 8449u
            refusedRaw (label + " oversize start") (session direct kind m) (header kind tooLong)
            let s, _ = start direct kind m
            refusedRaw (label + " oversize pending") s (header kind tooLong)
            noPrompt (label + " oversize") m

        for text in badDocument do
            refused (label + " document") (activate direct OPEN secretPath false m) text
        for text in badSave do
            let s = activate direct SAVE secretPath true m
            expect "stage before attack" s (writeOp "0" "00ff") STAGED
            refused (label + " save") s text
            untouched (label + " save " + text) m

        // The largest valid offset must not wrap round to real data.
        let s = activate direct OPEN secretPath false m
        match ask s (readOp "9223372036854775807" "4096") with
        | Frame (kind, text) when kind = HvVsock.RCT1_RESP_OK -> check "far read is empty" (text = dataReply [||])
        | Silent -> failwith "FAIL [far read]: no answer"
        | _ -> ()
        finish s

        noPrompt (label + " hostile") m
        untouched (label + " hostile") m)

/// Bytes that worked on one stream carry no authority on another.
let testReplay () =
    withMachine (fun m ->
        let victim = activate true OPEN secretPath false m
        expect "victim read" victim (readOp "0" "16") (dataReply original.[..15])

        refused "read on a fresh stream" (session true OPEN m) (readOp "0" "16")
        let thief, _ = start true OPEN m
        expect "replayed poll" thief POLL PENDING
        refused "replayed read" thief (readOp "0" "16")
        noPrompt "replay" m

        expect "victim unaffected" victim (readOp "16" "16") (dataReply original.[16..31])
        finish victim)
    // A replayed commit cannot restore bytes the owner has since replaced.
    withMachine (fun m ->
        let s = activate true SAVE newPath false m
        expect "stage" s (writeOp "0" "00ff") STAGED
        expect "commit" s COMMIT """{"state":"committed"}"""
        checkFiles "direct commit" m [ secretPath, original; newPath, [| 0uy; 0xFFuy |] ]
        ownerWrite m newPath [| 42uy |]
        ended "replayed commit" s
        checkFiles "replayed commit" m [ secretPath, original; newPath, [| 42uy |] ])

// ---------- One VM's shared session over the real mux ----------

type Vm =
    { Mux: HvVsock.VsockMux
      Slots: LinuxPortal.Session
      Files: Powerbox.Client }

let guestCid = 77UL
let listen (vm: Vm) = check "listen" (HvVsock.listenPort vm.Mux HvVsock.VSOCK_PORT_PORTAL)

let boot m =
    let files = PowerboxService.connect m.Desktop "Test VM"
    let vm =
        { Mux = HvVsock.createMux guestCid
          Slots = LinuxPortal.createSession (Some files) None
          Files = files }
    listen vm
    vm

/// Deliver one guest packet, then end any portal stream it disconnected, as the
/// VMM does before the next packet can reuse the slot.
let deliver (vm: Vm) port op (payload: byte[]) =
    let hdr : HvVsock.VsockHdr =
        { SrcCid = guestCid
          DstCid = HvVsock.VSOCK_CID_HOST
          SrcPort = port
          DstPort = HvVsock.VSOCK_PORT_PORTAL
          Len = uint32 payload.Length
          Type = uint16 HvVsock.VIRTIO_VSOCK_TYPE_STREAM
          Op = uint16 op
          Flags = 0u
          BufAlloc = uint32 HvVsock.streamBufBytes
          FwdCnt = 0u }
    let sid = HvVsock.handleGuestPacket vm.Mux hdr payload 0
    for i in 0 .. HvVsock.maxStreams - 1 do
        if HvVsock.streamState vm.Mux i <> HvVsock.Connected then LinuxPortal.closeSlot vm.Slots i
    check (sprintf "guest packet %d on port %d" op port) (sid >= 0)
    sid

let toGuest (vm: Vm) : HvVsock.VsockPacket list =
    List.unfold (fun () -> HvVsock.nextTxPacket vm.Mux |> Option.map (fun packet -> packet, ())) ()

let dial vm port =
    let sid = deliver vm port HvVsock.OP_REQUEST [||]
    match toGuest vm with
    | [ packet ] when int packet.Hdr.Op = HvVsock.OP_RESPONSE && packet.Hdr.DstPort = port -> sid
    | other -> failwithf "FAIL [dial %d]: %A" port other

let sendMux (vm: Vm) port bytes =
    let sid = deliver vm port HvVsock.OP_RW bytes
    let buffer = Array.zeroCreate<byte> 23
    let emit (reply: byte[]) =
        check "reply sent" (HvVsock.hostSend vm.Mux sid reply 0 reply.Length = reply.Length)
    let mutable got = HvVsock.hostRecv vm.Mux sid buffer 0 buffer.Length
    while got > 0 do
        check "stream accepts bytes" (LinuxPortal.feedSlot vm.Slots sid buffer 0 got emit)
        got <- HvVsock.hostRecv vm.Mux sid buffer 0 buffer.Length

/// One request, whose only reply must go to the stream that asked.
let expectMux label vm port kind text wanted =
    sendMux vm port (encode kind text)
    let packets = toGuest vm
    for packet in packets do
        check (label + ": reply routing") (int packet.Hdr.Op = HvVsock.OP_RW && packet.Hdr.DstPort = port)
    let bytes = packets |> List.map (fun packet -> packet.Payload) |> Array.concat
    match HvVsock.rct1Feed (HvVsock.createRct1Decoder 8448) bytes 0 bytes.Length with
    | Ok [| frame |] ->
        let reply = inspect frame
        if reply <> wanted then failwithf "FAIL [%s]: %A, not %A" label reply wanted
    | other -> failwithf "FAIL [%s]: %A" label other

let okReply text = Frame (HvVsock.RCT1_RESP_OK, text)

/// Start on a dialled stream and return the prompt the user now sees.
let startMux vm port kind m =
    expectMux "mux start" vm port kind "{}" (okReply PENDING)
    match PowerboxService.next m.Desktop with
    | Some prompt -> prompt
    | None -> failwith "FAIL [mux start]: no prompt"

let testSharedSession () =
    withMachine (fun m ->
        let vm = boot m
        let owner = dial vm 1001u
        check "slots are distinct" (dial vm 1002u <> owner && dial vm 1003u <> owner)

        // Only a valid start spends the client.
        expectMux "bad start" vm 1003u OPEN (readOp "0" "16") (errorReply "invalid_request")
        noPrompt "bad start" m
        let prompt = startMux vm 1001u OPEN m

        // Neither while the user chooses nor afterwards can another slot share it.
        expectMux "second claim" vm 1002u OPEN "{}" (errorReply "unsupported")
        expectMux "second poll" vm 1002u OPEN POLL (errorReply "closed")
        expectMux "owner still pending" vm 1001u OPEN POLL (okReply PENDING)
        choose prompt secretPath false
        noPrompt "single claim" m
        dial vm 1004u |> ignore
        expectMux "stolen selection" vm 1004u OPEN POLL (errorReply "invalid_request")
        expectMux "selection" vm 1001u OPEN POLL (okReply """{"state":"document"}""")
        dial vm 1005u |> ignore
        expectMux "stolen read" vm 1005u OPEN (readOp "0" "16") (errorReply "invalid_request")
        dial vm 1006u |> ignore
        expectMux "late claim" vm 1006u SAVE "{}" (errorReply "unsupported")
        expectMux "owner read" vm 1001u OPEN (readOp "0" "16") (okReply (dataReply original.[..15]))

        // Closing another slot leaves the owner alone.
        deliver vm 1002u HvVsock.OP_RST [||] |> ignore
        expectMux "owner unaffected" vm 1001u OPEN (readOp "16" "16") (okReply (dataReply original.[16..31]))

        // The next stream in the owner's slot, even from the same port, inherits
        // neither its document nor its half-received frame.
        for text, code in [ readOp "0" "16", "invalid_request"; "{}", "unsupported" ] do
            sendMux vm 1001u (encode OPEN POLL).[..14]
            check "reset slot" (deliver vm 1001u HvVsock.OP_RST [||] = owner)
            // The mux takes the lowest free slot, and the owner had the first.
            check "slot reused" (dial vm 1001u = owner)
            expectMux "reused slot" vm 1001u OPEN text (errorReply code)
        noPrompt "reused slot" m
        untouched "shared session" m)

    // The owner leaves while the user is still choosing, or with bytes staged.
    for approved in [ false; true ] do
        withMachine (fun m ->
            let vm = boot m
            let owner = dial vm 1001u
            let prompt = startMux vm 1001u SAVE m
            if approved then
                choose prompt secretPath true
                expectMux "selection" vm 1001u SAVE POLL (okReply """{"state":"save"}""")
                expectMux "stage" vm 1001u SAVE (writeOp "0" "00ff") (okReply STAGED)
            else scoped "preview" (PowerboxService.previewReplacement prompt 0 secretPath)
            check "owner leaves" (deliver vm 1001u HvVsock.OP_RST [||] = owner)
            stale "abandoned prompt" prompt true
            noPrompt "abandoned" m
            for request, code in [ COMMIT, "invalid_request"; "{}", "unsupported" ] do
                check "same slot" (dial vm 1001u = owner)
                expectMux "reused save slot" vm 1001u SAVE request (errorReply code)
                deliver vm 1001u HvVsock.OP_RST [||] |> ignore
            noPrompt "reused save slot" m
            untouched "abandoned save" m)

let testReset () =
    for stage in [ "unclaimed"; "pending"; "staged" ] do
        withMachine (fun m ->
            let vm = boot m
            dial vm 1001u |> ignore
            let prompt =
                if stage = "unclaimed" then None
                else
                    let prompt = startMux vm 1001u SAVE m
                    if stage = "pending" then
                        scoped "preview" (PowerboxService.previewReplacement prompt 0 secretPath)
                    else
                        choose prompt secretPath true
                        expectMux "selection" vm 1001u SAVE POLL (okReply """{"state":"save"}""")
                        expectMux "stage" vm 1001u SAVE (writeOp "0" "00ff") (okReply STAGED)
                    Some prompt

            // The VM resets, twice, and its guest boots again.
            for _ in 1 .. 2 do
                LinuxPortal.reset vm.Slots
                HvVsock.resetAll vm.Mux
            listen vm
            match prompt with
            | Some prompt -> stale (stage + ": prompt after reset") prompt true
            | None -> ()
            match Powerbox.request vm.Files Powerbox.OpenDocument with
            | VfsScope.Err VfsScope.Closed -> ()
            | _ -> failwithf "FAIL [%s]: client survived the reset" stage
            for port, kind in [ 1001u, OPEN; 1002u, SAVE ] do
                dial vm port |> ignore
                expectMux (stage + ": start after reset") vm port kind "{}" (errorReply "unsupported")
            noPrompt (stage + ": reset") m
            untouched (stage + ": reset") m)

// ---------- Run ----------

// Socket waits are bounded individually; this also bounds a hang inside a provider.
let expire (_: obj) =
    eprintfn "FAIL [watchdog]: test exceeded 120 s"
    try cleanup () finally Environment.Exit 1

let watchdog = new Timer (TimerCallback expire, null, 120000, Timeout.Infinite)

try
    listener.Bind (UnixDomainSocketEndPoint hostSocket)
    listener.Listen 8
    shim.StartInfo <- ProcessStartInfo (shimPath, UseShellExecute = false)
    for arg in [ "--listen"; shimSocket; "--host-unix"; hostSocket ] do
        shim.StartInfo.ArgumentList.Add arg
    shimStarted <- shim.Start ()

    for name, test in
        [ "binary read", testRead
          "cancellation", testCancellation
          "save", testSave
          "revocation", testRevocation
          "concurrent edits", testConcurrentEdits
          "unsupported", testUnsupported
          "hostile client through shim", (fun () -> testHostile false)
          "hostile guest bypassing shim", (fun () -> testHostile true)
          "cross-stream replay", testReplay
          "shared session slots", testSharedSession
          "session reset", testReset ] do
        test ()
        printfn "ok: %s" name
    check "shim still running" (not shim.HasExited)
finally
    watchdog.Dispose ()
    cleanup ()

printfn "Linux portal: PASS"
