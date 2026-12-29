// Ordinary Wayland clipboard, end to end:
// libwayland app -> rbt_wl_shim -> RWL1 -> HvWayland, and for clipboard text
// rbt_wl_shim -> rbt_portal_shim -> RCT1 -> LinuxPortal -> LinuxPaste -> PasteService.
// Run: dotnet fsi --define:HOST_TEST --exec scripts/test_wl_paste.fsx WAYLAND_SHIM PORTAL_SHIM CLIENT
//   WAYLAND_SHIM  user/linux-guest/rbt_wl_shim.c built with -DRBT_WL_PASTE
//   PORTAL_SHIM   user/linux-guest/rbt_portal_shim.c
//   CLIENT        user/linux-guest/test_wl_paste_client.c
//
// Everything lives in private temporary directories, and children get an empty environment,
// so no real display or clipboard is reachable. Failures name a check, never clipboard text.
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../lib/protocols/Paste.fs"
#load "../services/storage/PasteService.fs"
#load "../lib/wayland/wire.fs"
#load "../lib/wayland/wayland.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_wayland.fs"
#load "../user/linux/LinuxPaste.fs"
#load "../user/linux/LinuxCompartments.fs"
#load "../user/linux/LinuxPortal.fs"

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks

let (wlShimPath, portalShimPath, clientPath) =
    match fsi.CommandLineArgs with
    | [| _; wl; portal; client |] when OperatingSystem.IsLinux() && List.forall File.Exists [ wl; portal; client ] ->
        (Path.GetFullPath wl, Path.GetFullPath portal, Path.GetFullPath client)
    | _ ->
        eprintfn "usage (Linux only): test_wl_paste.fsx WAYLAND_SHIM PORTAL_SHIM CLIENT"
        exit 2

let limitMs = 10000L // bounds one whole scenario; no assertion depends on elapsed time
let waitMs = 2000

// Synthetic. Must match `text` in user/linux-guest/test_wl_paste_client.c.
let text = "Zażółć 日本語 🦀 \"q\" \\ \tend\n"
let textHex = (Convert.ToHexString(Encoding.UTF8.GetBytes text)).ToLowerInvariant()
let mime = "text/plain;charset=utf-8"
let pollJson = "{\"op\":\"poll\"}"
let pending = (true, "{\"pending\":\"1\"}")
let denied = (false, "{\"error\":\"clipboard_denied\"}")
let delivered = (true, "{\"mime\":\"" + mime + "\",\"hex\":\"" + textHex + "\"}")

let KEY_CTRL = 29u
let KEY_C = 46u
let KEY_V = 47u
let surfaceSize = 32 // must match SURFACE_SIZE in the client

let check (label: string) (cond: bool) : unit = if not cond then failwithf "FAIL [%s]" label

let sendAll (socket: Socket) (bytes: byte[]) : unit =
    let mutable sent = 0
    while sent < bytes.Length do
        sent <- sent + socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None)

/// One connection from the portal shim, in its own mux slot.
type PortalStream =
    { Number: int // from 1, in order of arrival
      Socket: Socket
      Slot: int
      Requests: HvVsock.Rct1Decoder } // only observes; LinuxPortal has its own

type Exchange =
    { Stream: int
      MsgType: uint16
      Request: byte[]
      Reply: bool * string }

let decodeReply (bytes: byte[]) : bool * string =
    match HvVsock.rct1Feed (HvVsock.createRct1Decoder HvVsock.RCT1_MAX_PAYLOAD) bytes 0 bytes.Length with
    | Ok [| frame |] -> (frame.MsgType = HvVsock.RCT1_RESP_OK, Encoding.UTF8.GetString frame.Payload)
    | _ -> failwith "FAIL [host reply is one frame]"

/// Copy once, paste it, then paste again and cancel: by losing focus, or in the chooser.
let scenario (loseFocus: bool) : unit =
    let clock = Stopwatch.StartNew()
    let cleanup = Stack<unit -> unit>()
    // What a timeout reports: the stage, then counts and client status words only.
    let stage : string ref = ref "startup"
    let progress : (unit -> string) ref = ref (fun () -> "event pump not started")
    let inTime () : unit =
        if clock.ElapsedMilliseconds >= limitMs then
            let report = progress.Value
            failwithf "FAIL [finished in time: still waiting for %s; %s]" stage.Value (report ())
    try
        // -------------------------------------------------------- private resources
        let directory = Directory.CreateTempSubdirectory "rbt-wl-paste-"
        cleanup.Push(fun () -> directory.Delete true)
        let pathOf (name: string) : string = Path.Combine(directory.FullName, name)

        let adopt (socket: Socket) : Socket =
            cleanup.Push(fun () -> socket.Dispose())
            socket.ReceiveTimeout <- waitMs
            socket.SendTimeout <- waitMs
            socket

        let unixSocket () : Socket =
            adopt (new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))

        let listen (name: string) : Socket =
            let socket = unixSocket ()
            socket.Bind(UnixDomainSocketEndPoint(pathOf name))
            socket.Listen 4
            socket

        let start (path: string) (arguments: string list) (environment: (string * string) list) : Process * Task<string> =
            let info = ProcessStartInfo path
            info.UseShellExecute <- false
            info.RedirectStandardInput <- true
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            info.Environment.Clear()
            for (name, value) in environment do info.Environment.[name] <- value
            for argument in arguments do info.ArgumentList.Add argument
            let child = Process.Start info
            cleanup.Push(fun () ->
                try
                    if not child.HasExited then
                        child.Kill()
                        child.WaitForExit waitMs |> ignore
                finally
                    child.Dispose())
            (child, child.StandardError.ReadToEndAsync())

        // -------------------------------------------------------- the trusted desktop
        let seat = PasteService.create (fun () -> 1000L)
        cleanup.Push(fun () -> PasteService.shutdown seat)
        let binding = PasteService.connect seat "System Linux"
        let client = PasteService.client binding
        let portal =
            LinuxPortal.createSession None
                (Some((fun () -> LinuxPaste.openStream client), (fun () -> Paste.close client)))
        cleanup.Push(fun () -> LinuxPortal.reset portal)
        let server =
            HvWayland.createDefaultServer { Label = "Linux guest"; AccentRgb = 0x3A82F6u; ForceSsd = true }

        // -------------------------------------------------------- the guest
        let wlHost = listen "wl-host"
        let portalHost = listen "portal-host"
        let (portalShim, portalErrors) =
            start portalShimPath [ "--listen"; pathOf "portal"; "--host-unix"; pathOf "portal-host" ] []

        // The portal shim does not announce readiness. Connect until it answers, then see that
        // probe through to its end. It is over before the Wayland shim exists.
        let rec probe () : Socket =
            inTime ()
            check "portal shim is running" (not portalShim.HasExited)
            let socket = unixSocket ()
            let connected =
                try
                    socket.Connect(UnixDomainSocketEndPoint(pathOf "portal"))
                    true
                with :? SocketException -> false
            if connected then socket
            else
                socket.Dispose()
                Thread.Sleep 5
                probe ()
        stage.Value <- "the portal shim to listen"
        let probing = probe ()
        check "portal shim reaches the host" (portalHost.Poll(waitMs * 1000, SelectMode.SelectRead))
        let probed = adopt (portalHost.Accept())
        probing.Dispose()
        check "probe ends silently" (probed.Receive(Array.zeroCreate<byte> 1) = 0)
        probed.Dispose()

        let (wlShim, wlErrors) =
            start wlShimPath
                [ "--host-unix"; pathOf "wl-host"; "--once"; "--listen"; pathOf "wayland"; "--ready-stdout" ]
                [ ("RBT_PORTAL_SOCKET", pathOf "portal") ]
        let readyMark = Array.zeroCreate<char> 1
        let readyRead = wlShim.StandardOutput.ReadAsync(readyMark, 0, 1)
        check "Wayland shim is ready" (readyRead.Wait waitMs && readyRead.Result = 1 && readyMark.[0] = '1')

        let (app, appErrors) = start clientPath [ pathOf "wayland" ] []
        let arrived = ConcurrentQueue<string>()
        let reader =
            Task.Run(fun () ->
                let mutable line = app.StandardOutput.ReadLine()
                while not (isNull line) do
                    arrived.Enqueue line
                    line <- app.StandardOutput.ReadLine())

        // -------------------------------------------------------- the event pump
        let lines = List<string>() // client statuses not yet awaited
        let streams = List<PortalStream>()
        let exchanges = List<Exchange>()
        let buffer = Array.zeroCreate<byte> 65536
        let accepted = ref 0
        let wayland : Socket option ref = ref None
        let wlOpen = ref true
        let finishing = ref false
        let wlBytes = ref 0L

        /// The host holds a committed buffer for this surface.
        let isMapped (id: uint32) : bool =
            server.Protocol.Surfaces
            |> Array.exists (fun entry ->
                entry.InUse && entry.SurfaceId = id
                && (match entry.RawFrame with
                    | Some frame -> frame.Width = surfaceSize && frame.Height = surfaceSize
                    | None -> false))

        progress.Value <- (fun () ->
            let unread =
                if lines.Count = 0 then "none"
                else
                    lines
                    |> Seq.truncate 8
                    |> Seq.map (fun line -> if line.Length > 40 then line.Substring(0, 40) else line)
                    |> String.concat ", "
            let guest =
                if wayland.Value.IsNone then "Wayland shim never connected"
                elif wlBytes.Value = 0L then "no Wayland data"
                else sprintf "%d Wayland bytes" wlBytes.Value
            let portalUse =
                if accepted.Value = 0 then "no portal stream"
                else
                    sprintf "%d portal streams (%d open), %d requests" accepted.Value streams.Count exchanges.Count
            sprintf "unread client statuses: %s; %s; %s" unread guest portalUse)

        let flushWayland () : unit =
            for frame in HvWayland.drainOutFrames server do sendAll wayland.Value.Value frame

        let serveWayland (socket: Socket) : unit =
            let count = socket.Receive buffer
            wlBytes.Value <- wlBytes.Value + int64 count
            if count = 0 then
                check "Wayland shim stays connected" finishing.Value
                wlOpen.Value <- false
            else
                match HvWayland.feedRwl1Bytes server buffer 0 count with
                | Ok () -> check "host saw no protocol error" (server.Protocol.ErrorCount = 0)
                | Error reason -> failwithf "FAIL [host refused a Wayland request: %s]" reason
                flushWayland ()

        let endStream (stream: PortalStream) : unit =
            LinuxPortal.closeSlot portal stream.Slot
            stream.Socket.Dispose()
            streams.Remove stream |> ignore

        let servePortal (stream: PortalStream) : unit =
            let count = stream.Socket.Receive buffer
            if count = 0 then endStream stream
            else
                let requests =
                    match HvVsock.rct1Feed stream.Requests buffer 0 count with
                    | Ok frames -> frames
                    | Error _ -> failwith "FAIL [portal request framing]"
                let replies = List<byte[]>()
                let live = LinuxPortal.feedSlot portal stream.Slot buffer 0 count (fun reply -> replies.Add reply)
                check "one reply per portal request" (replies.Count = requests.Length)
                for i in 0 .. requests.Length - 1 do
                    exchanges.Add
                        { Stream = stream.Number
                          MsgType = requests.[i].MsgType
                          Request = requests.[i].Payload
                          Reply = decodeReply replies.[i] }
                    sendAll stream.Socket replies.[i]
                if not live then endStream stream

        let acceptPortal () : unit =
            let socket = adopt (portalHost.Accept())
            check "one portal stream at a time" (streams.Count = 0)
            accepted.Value <- accepted.Value + 1
            streams.Add
                { Number = accepted.Value
                  Socket = socket
                  Slot = 0 // always the freed slot, so nothing may outlive its stream
                  Requests = HvVsock.createRct1Decoder HvVsock.RCT1_MAX_PAYLOAD }

        /// Handle whatever is ready, waiting briefly if nothing is.
        let step () : unit =
            inTime ()
            let appGone = app.HasExited
            if appGone then reader.Wait waitMs |> ignore // its last status explains why
            let mutable line = ""
            while arrived.TryDequeue(&line) do
                if line.StartsWith "fail" then failwithf "FAIL [client: %s]" line
                lines.Add line
            check "portal shim is running" (not portalShim.HasExited)
            check "client is running" (finishing.Value || not appGone)
            check "Wayland shim is running" (finishing.Value || not wlShim.HasExited)

            let ready = List<Socket>()
            ready.Add portalHost
            match wayland.Value with
            | None -> ready.Add wlHost
            | Some socket -> if wlOpen.Value then ready.Add socket
            for stream in streams do ready.Add stream.Socket
            Socket.Select(ready, null, null, 10000) // 10 ms: client statuses are not sockets
            match wayland.Value with
            | None -> if ready.Contains wlHost then wayland.Value <- Some(adopt (wlHost.Accept()))
            | Some socket -> if ready.Contains socket then serveWayland socket
            for stream in streams.ToArray() do
                if ready.Contains stream.Socket then servePortal stream
            if ready.Contains portalHost then acceptPortal ()

        let await (what: string) (condition: unit -> bool) : unit =
            stage.Value <- what
            while not (condition ()) do step ()

        let awaitLine (expected: string) : unit =
            await (sprintf "client status \"%s\"" expected) (fun () -> lines.Contains expected)
            lines.Remove expected |> ignore

        /// Portal stream `number` was opened, and has ended.
        let awaitStreamEnd (number: int) : unit =
            await (sprintf "portal stream %d to end" number)
                (fun () -> accepted.Value >= number && streams.Count = 0)
            check "no extra portal stream" (accepted.Value = number)

        let exchangesOf (number: int) : Exchange[] =
            exchanges.ToArray() |> Array.filter (fun exchange -> exchange.Stream = number)

        // -------------------------------------------------------- host input
        let hostEvent (encode: uint32 -> byte[]) : unit =
            let serial = server.Protocol.NextSerial
            server.Protocol.NextSerial <- serial + 1u
            check "host event queued" (server.Protocol.TrySendEvent(encode serial))
            flushWayland ()

        await "client status \"ready\"" (fun () -> lines.Exists(fun line -> line.StartsWith "ready "))
        check "ready comes first" (lines.Count = 1)
        let ids = lines.[0].Split ' '
        lines.Clear()
        let (surface, keyboard) = (uint32 ids.[1], uint32 ids.[2])

        let key (code: uint32) (state: uint32) : unit =
            hostEvent (fun serial ->
                WaylandWire.encodeKeyboardKey keyboard serial (uint32 clock.ElapsedMilliseconds) code state)

        /// Ctrl+`code`, released once the app has acted on it.
        let shortcut (code: uint32) (action: string) : unit =
            check "previous gesture is complete" (lines.Count = 0 && streams.Count = 0)
            key KEY_CTRL 1u
            awaitLine "ctrl"
            key code 1u
            awaitLine action
            key code 0u
            key KEY_CTRL 0u
            awaitLine "idle"

        /// Ctrl+V, up to a prompt that has been polled and is still undecided.
        let askToPaste (number: int) : PasteService.Prompt =
            shortcut KEY_V "paste"
            await (sprintf "portal stream %d to ask and poll" number)
                (fun () -> (exchangesOf number).Length >= 2)
            check "one paste request" (accepted.Value = number && streams.Count = 1)
            let asked = exchangesOf number
            for i in 0 .. asked.Length - 1 do
                let expected = if i = 0 then "{}" else pollJson
                check "paste is a GET, then polls"
                    (asked.[i].MsgType = HvVsock.RCT1_PORTAL_CLIPBOARD_GET
                     && Encoding.UTF8.GetString asked.[i].Request = expected)
                check "paste waits for a choice" (asked.[i].Reply = pending)
            check "app has nothing yet" (lines.Count = 0)
            match PasteService.next seat with
            | Some prompt -> prompt
            | None -> failwith "FAIL [paste opens the chooser]"

        // -------------------------------------------------------- focus
        // The shim honours gestures only on a surface that was mapped when it took focus.
        check "surface is mapped before focus" (isMapped surface)
        PasteService.focus binding "Linux app"
        hostEvent (fun serial -> WaylandWire.encodeKeyboardEnter keyboard serial surface [||])
        awaitLine "focused"
        check "startup uses no portal" (accepted.Value = 0)

        // -------------------------------------------------------- copy
        shortcut KEY_C "copy"
        awaitLine "sent"
        awaitStreamEnd 1
        match exchangesOf 1 with
        | [| offer |] ->
            check "copy is a SET" (offer.MsgType = HvVsock.RCT1_PORTAL_CLIPBOARD_SET)
            match HvVsock.rct1ParseFlatStringJson offer.Request false with
            | Ok fields ->
                check "copy is exact and sensitive"
                    (Array.sort fields = [| ("hex", textHex); ("mime", mime); ("sensitive", "1") |])
            | Error _ -> failwith "FAIL [copy is flat JSON]"
            check "copy accepted" (offer.Reply = (true, "{\"ok\":true}"))
        | _ -> failwith "FAIL [copy makes one offer]"
        check "copy opens no chooser" (PasteService.next seat).IsNone

        // -------------------------------------------------------- approved paste
        let prompt = askToPaste 2
        match PasteService.rows prompt true with
        | [| row |] ->
            check "sensitive row is hidden"
                (PasteService.sensitive row && PasteService.preview row = "" && PasteService.byteCount row = 0)
            check "choice accepted" (PasteService.choose prompt row)
        | _ -> failwith "FAIL [chooser has one row]"
        awaitLine "pasted"
        awaitStreamEnd 2
        check "host delivers the choice" ((Array.last (exchangesOf 2)).Reply = delivered)

        // -------------------------------------------------------- cancelled paste
        // The secret is spent, so the clipboard is empty. The app must not be able to tell.
        let prompt = askToPaste 3
        check "sensitive text pastes once" ((PasteService.rows prompt true).Length = 0)
        if loseFocus then
            PasteService.blur seat
            hostEvent (fun serial -> WaylandWire.encodeKeyboardLeave keyboard serial surface)
        else PasteService.dismiss prompt
        awaitLine "empty"
        awaitStreamEnd 3
        let replies = exchangesOf 3 |> Array.map (fun exchange -> exchange.Reply)
        // On focus loss the shim may hang up before it polls again.
        check "cancelled paste is denied"
            (replies |> Array.forall (fun reply -> reply = pending || reply = denied)
             && (loseFocus || Array.last replies = denied))
        check "no chooser remains" (PasteService.next seat).IsNone

        // -------------------------------------------------------- orderly end
        // The client's last roundtrip ends at wl_callback.done, but delete_id follows it. Were the
        // client to hang up then, the shim could close with that frame unread, which resets this
        // socket. So the host ends the stream: the shim reads every frame, then EOF, then closes.
        app.StandardInput.Close()
        awaitLine "synced"
        flushWayland ()
        check "teardown has no protocol error" (server.Protocol.ErrorCount = 0)
        check "surface is unmapped" (not (isMapped surface))
        finishing.Value <- true
        wayland.Value.Value.Shutdown SocketShutdown.Send
        await "the client and Wayland shim to exit"
            (fun () -> app.HasExited && wlShim.HasExited && not wlOpen.Value)
        step ()
        check "client succeeds" (app.ExitCode = 0)
        check "Wayland shim succeeds" (wlShim.ExitCode = 0)
        check "no unexpected client status" (lines.Count = 0)
        check "exactly three portal streams" (accepted.Value = 3 && streams.Count = 0)

        portalShim.Kill()
        let outputs =
            [ wlErrors; portalErrors; appErrors
              wlShim.StandardOutput.ReadToEndAsync(); portalShim.StandardOutput.ReadToEndAsync() ]
        for output in outputs do
            check "child output ends" (output.Wait waitMs)
            check "children log no clipboard text"
                (not (output.Result.Contains "Zażółć" || output.Result.Contains textHex))
    finally
        while cleanup.Count > 0 do
            let release = cleanup.Pop()
            try release () with _ -> ()

for (name, loseFocus) in [ ("copy, paste, dismiss", false); ("copy, paste, lose focus", true) ] do
    scenario loseFocus
    printfn "ok: %s" name

printfn "wayland paste tests passed"
