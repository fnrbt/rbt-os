module WebHost

open UmSection
open Rbt.Renderer

// Each document owns a stopped ring-3 world. These closures borrow the image
// and protect the page table; the tab driver owns the sole resume operation.
type Machine =
    { Address: int64 -> bool -> KPtr
      Resume: unit -> int
      Clock: int64 -> int64 -> bool
      State: KPtr
      Dispose: unit -> unit }

type Grants = { Network: WebFactory; Decoder: FrozenBuf; TrustAnchors: FrozenBuf; Audio: WebAudio.Factory option }
type Ports = { Connection: NetEndpoint; Decoder: FrozenBuf; TrustAnchors: FrozenBuf; Audio: WebAudio.Port option }

let move (grants: Grants) child =
    { grants with Network = netMoveWebFactory grants.Network child false
                  Audio = Option.bind (fun factory -> WebAudio.move factory child) grants.Audio }

let bind (grants: Grants) child =
    if not (bufFrozenShare grants.Decoder child) then None
    elif not (bufFrozenShare grants.TrustAnchors child) then
        bufFrozenReclaim grants.Decoder child
        None
    else
        let ep = netWebDelegate grants.Network child
        if not (netEndpointValid ep) then
            bufFrozenReclaim grants.Decoder child
            bufFrozenReclaim grants.TrustAnchors child
            None
        else Some { Connection = ep; Decoder = grants.Decoder; TrustAnchors = grants.TrustAnchors
                    Audio = Option.bind (fun factory -> WebAudio.delegatePort factory child) grants.Audio }

let private transfer machine va writing count consume =
    let mutable pos = 0
    let mutable ok = true
    while ok && pos < count do
        let at = va + int64 pos
        let p = machine.Address at writing
        let n = min (count - pos) (4096 - int (at &&& 4095L))
        ok <- not (kIsNull p) && consume p pos n
        pos <- pos + n
    ok

let private copyFromK (src: KPtr) (dst: byte[]) (dstOff: int) (len: int) =
    let mutable i = 0
    let limit8 = len - 7
    while i < limit8 do
        let w = kRd64 src (i * 1<bytes>)
        let d = dstOff + i
        dst.[d]     <- byte w
        dst.[d + 1] <- byte (w >>> 8)
        dst.[d + 2] <- byte (w >>> 16)
        dst.[d + 3] <- byte (w >>> 24)
        dst.[d + 4] <- byte (w >>> 32)
        dst.[d + 5] <- byte (w >>> 40)
        dst.[d + 6] <- byte (w >>> 48)
        dst.[d + 7] <- byte (w >>> 56)
        i <- i + 8
    while i < len do
        dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1

let private bytes machine va writing (data: byte[]) count =
    transfer machine va writing count (fun p pos n ->
        if writing then
            kCopyArrayBytes p data pos n
        else
            copyFromK p data pos n
        true)

let private readBuffer machine va length =
    let h = bufAllocTry length
    if h = 0 then noFrozenBuf
    else
        let ok = transfer machine va false length (fun p pos n ->
            let mutable off = 0
            while off < n do
                let part = min (n-off) (bufSpan h (pos+off))
                kCopyL (bufAtPtr h (pos+off) part) (kAdd p (off * 1<bytes>)) (int64 part * 1L<bytes>)
                off <- off + part
            true)
        let grant = if ok then bufFreeze h else noFrozenBuf
        if grant = noFrozenBuf then bufRelease h
        grant

let private text machine va length =
    if length <= 0L || length > 4096L then ""
    else
        let grant = readBuffer machine va (int length)
        if grant = noFrozenBuf then ""
        else
            let s = Option.defaultValue "" (bufFrozenText grant)
            bufFrozenRelease grant
            s

type private Tab =
    { Id: int; Machine: Machine; View: WebPaint.Display
      Pump: unit -> bool; MediaWake: unit -> Deadline; Readable: unit -> bool
      Progress: unit -> Event
      Active: bool -> unit; Close: unit -> unit
      mutable MediaDue: Deadline
      Save: CapRpc.Value -> bool
      mutable Due: Deadline; mutable Waiting: bool; mutable Ready: bool
      Dispatch: int64 -> int64 -> int64 -> int64 -> int64 }

let private makeTab gate (ports: Ports) anchors nowSec chrome machine id url cancelled =
    let display = WebPaint.create ()
    let media = WebMedia.create gate ports.Decoder ports.Audio
    let reply = Array.zeroCreate<byte> 65536
    let request = Array.zeroCreate<byte> 65536
    let header = Array.zeroCreate<byte> 40
    let field i = Rbt.Stdlib.BitConverter.ToInt64(header,i*8)
    let sockets = Array.zeroCreate<int> netWebStreams
    let tlsConns : WebTls.Conn option[] = Array.create netWebStreams None
    let mutable source = 0L
    let mutable sourceSize = 0
    let mutable location = url
    let mutable title = ""
    let mutable ops: byte[] = [||]
    let closeSocket i =
        match tlsConns.[i] with
        | Some c ->
            WebTls.close c
            tlsConns.[i] <- None
        | None -> ()
        if sockets.[i] > 0 then
            WebNet.close sockets.[i]
            sockets.[i] <- 0
    // A stopped document may identify its response bytes. Only an actual
    // shell shortcut can hand them to the installation's download service.
    let save target =
        let data = if sourceSize > 0 then readBuffer machine source sourceSize else noFrozenBuf
        if data = noFrozenBuf then false
        else
            let result = CapRpc.byName target "write" (CapRpc.Bytes data)
            bufFrozenRelease data
            match result with CapRpc.Word n -> n = int64 sourceSize | _ -> false
    let respond va n =
        if n <= 0 || n > reply.Length || not (bytes machine va true reply n) then -1L else int64 n
    let dispatch nr a b c =
        let slot = if a >= 3L && a < 3L + int64 sockets.Length then int a - 3 else -1
        let socket = if slot >= 0 then sockets.[slot] else 0
        match nr with
        | (507L | 513L) when b > 0L && b <= 253L && c > 0L && c <= 65535L ->
            let mutable i = 0
            while i < sockets.Length && sockets.[i] <> 0 do i <- i+1
            if i = sockets.Length then -1L
            else
                let host = text machine a b
                let ip = if host = "" then 0 else WebNet.resolve host
                let sock =
                    if ip = 0 || WebNet.isBlockedEgressIp ip then -1
                    else WebNet.connect ip (int c)
                if sock <= 0 then -1L
                elif nr = 513L then
                    match WebTls.openClient anchors nowSec sock host with
                    | Some conn ->
                        sockets.[i] <- sock
                        tlsConns.[i] <- Some conn
                        int64 i + 3L
                    | None ->
                        WebNet.close sock
                        -2L
                else
                    sockets.[i] <- sock
                    int64 i + 3L
        | 3L when socket > 0 -> closeSocket slot; 0L
        | 0L | 511L when socket > 0 && c >= 0L ->
            let count = int (min 65536L c)
            let n =
                match tlsConns.[slot] with
                | Some conn -> WebTls.read (nr = 0L) conn reply 0 count
                | None -> if nr = 0L then WebNet.recv socket reply 0 count else WebNet.tryRecv socket reply 0 count
            if n <= 0 then int64 n else respond b n
        | 1L when socket > 0 && c >= 0L ->
            let n = int (min c (int64 netMaxData))
            if bytes machine b false request n then
                match tlsConns.[slot] with
                | Some conn -> int64 (WebTls.write conn request 0 n)
                | None -> int64 (WebNet.send socket request 0 n)
            else -1L
        | 1L when a = 2L && c > 0L ->
            let n = int (min c 1024L)
            if not (bytes machine b false request n) then -1L
            else
                for i = 0 to n-1 do
                    let ch = int request.[i]
                    // Filter ANSI escape/control sequences from untrusted guest stderr.
                    if (ch >= 32 && ch < 127) || ch = 10 || ch = 13 || ch = 9 then putcSerial ch
                int64 n
        | 228L when machine.Clock a b -> 0L
        | 318L when b >= 0L && b <= 65536L && c = 0L ->
            if transfer machine a true (int b) (fun p _ n -> cryptoRandom p n = 1) then b else -1L
        | 500L when b > 0L && b <= 65536L && bytes machine a false request (int b) ->
            respond c (WebPaint.fontQuery display request (int b) reply)
        | 501L when bytes machine a false header 40 ->
            let count = field 1
            let size = field 3
            if count <= 0L || count > 65536L || size < 0L || size > 16777216L ||
               not (bytes machine (field 0) false request (int count)) then -1L
            else
                let input = if size = 0L then noFrozenBuf else readBuffer machine (field 2) (int size)
                if size > 0L && input = noFrozenBuf then -1L
                else
                    let n = WebMedia.request media request (int count) input reply
                    bufFrozenRelease input
                    respond (field 4) n
        | 502L ->
            let n = int (strByteLen url)
            if n <= 0 || n > 4095 || int64 n > b then -1L
            else
                let tmp = umTryNewPage ()
                if kIsNull tmp then -1L
                else
                    strCopyBytes url tmp (n * 1<bytes>) |> ignore
                    let ok = transfer machine a true n (fun p pos len ->
                        kCopyL p (kAdd tmp (pos * 1<bytes>)) (int64 len * 1L<bytes>); true)
                    pageFreeK tmp
                    if ok then int64 n else -1L
        | 503L when bytes machine a false header 32 ->
            let n = field 1
            let color = field 2
            let y = field 3
            if n < 0L || n > 4194304L || y < 0L || y > 100000000L then -1L
            else
                if n > 0L && int n <> ops.Length then ops <- Array.zeroCreate (int n)
                display.Background <- Color.rgba (byte color) (byte (color >>> 8)) (byte (color >>> 16)) (byte (color >>> 24))
                if (n = 0L || bytes machine (field 0) false ops (int n)) &&
                   WebPaint.paint display ops 0 ops.Length 0.0 (float y) (WebMedia.resolve media) then 0L else -1L
        | 504L ->
            location <- text machine a b
            BrowserChrome.commit chrome id location title
            0L
        | 505L ->
            let next = text machine a b
            if next <> title then
                title <- next
                BrowserChrome.commit chrome id location title
            0L
        | 506L ->
            let next = text machine a b
            if next <> "" then BrowserChrome.navigate chrome next
            0L
        | 508L -> if cancelled () then 1L else 0L
        | 512L when b > 0L && b <= 2097152L ->
            source <- a
            sourceSize <- int b
            0L
        | 509L when b > 0L && b <= 2097152L ->
            let data = Array.zeroCreate<byte> (int b)
            if bytes machine a false data data.Length then int64 (WebPaint.registerFont display data) else -1L
        | _ -> -1L
    let close () =
        for i = 0 to sockets.Length-1 do closeSocket i
        for i = 0 to request.Length-1 do request.[i] <- 0uy
        for i = 0 to reply.Length-1 do reply.[i] <- 0uy
        WebMedia.close media
        machine.Dispose ()
    let readable () =
        let mutable ready = false
        for sock in sockets do
            if sock > 0 && WebNet.takeReadable sock then ready <- true
        ready
    { Id = id; Machine = machine; View = display; Save = save; Pump = fun () -> WebMedia.pump media
      MediaWake = (fun () -> WebMedia.nextWake media); MediaDue = deadlineNever; Readable = readable
      Progress = (fun () -> WebMedia.progressEvent media)
      Active = WebMedia.setActive media; Close = close; Due = deadlineNever; Waiting = false; Ready = false; Dispatch = dispatch }

let private drive tab scalar mods =
    let m = tab.Machine
    let state = m.State
    let finish result = kWr64 state 0<bytes> result
    let mutable ok = true
    if tab.Waiting then
        tab.Waiting <- false
        if scalar = 0 then finish 0L
        else
            let packet = Array.zeroCreate<byte> 40
            for i = 0 to 3 do packet.[i] <- byte (scalar >>> (i*8))
            packet.[4] <- byte mods
            if scalar >>> 24 = 1 then
                match App.KeyMap.translate ((scalar &&& 65535) + 8) (mods &&& 0x22 <> 0) with
                | Some key ->
                    for i = 0 to min 30 (key.Length-1) do packet.[8+i] <- byte key.[i]
                | _ -> ()
            ok <- bytes m (kRd64 state 40<bytes>) true packet 40
            finish 1L
    let deadline = deadlineInMs 60000L<ms>
    while ok && not tab.Waiting && not (deadlinePassed deadline) do
        match m.Resume () with
        | 2 -> procCheckpoint () |> ignore // preempted with guest work still runnable
        | 1 ->
            let nr = kRd64 state 0<bytes>
            let a = kRd64 state 40<bytes>
            let b = kRd64 state 32<bytes>
            let c = kRd64 state 24<bytes>
            if nr = 510L && b = 40L then
                tab.Waiting <- true
                tab.Due <- if c < 0L then deadlineNever else deadlineInMs (min c 2147483647L * 1L<ms>)
                if not tab.Ready then putS "[WEB] page ready\n"; tab.Ready <- true
            elif nr = 60L then ok <- false
            else finish (tab.Dispatch nr a b c)
        | _ ->
            putS "[WEB] document fault pc="; putxL (kRd64 state 128<bytes>); nl ()
            ok <- false
    ok && tab.Waiting

let private present surface chrome tab =
    let bar = BrowserChrome.paint chrome
    let content = Option.map (fun t -> t.View.Frame) tab
    RawSurface.presentWith surface (fun h length ->
        let mutable pos = 0
        while pos < length do
            let n = min (length-pos) (bufSpan h pos)
            let p = bufAtPtr h pos n
            let first = pos / 4
            let split = bar.W * bar.H
            for i = 0 to n/4-1 do
                let k = first+i
                let px =
                    if k < split then bar.Px.[k]
                    else
                        match content with
                        | Some fb when k-split < fb.W*fb.H -> fb.Px.[k-split]
                        | _ -> 0xFFFFFFFFu
                kWr32 p (i * 4<bytes>) (int px &&& 0xFFFFFF)
            pos <- pos + n
        true)

let private validAddress (url: string) =
    url.Length <= 4095 && (url.StartsWith("http://") || url.StartsWith("https://"))

let private restore store =
    match store with
    | None -> ""
    | Some provider ->
        match CapRpc.byName provider "read" (CapRpc.Word 0L) with
        | CapRpc.Bytes b ->
            let url = if bufFrozenLength b <= 4095 then Option.defaultValue "" (bufFrozenText b) else ""
            bufFrozenRelease b
            if validAddress url then url else ""
        | _ -> ""

let private remember store url =
    let n = strByteLen url
    match store with
    | Some provider when n <= 4095<bytes> && validAddress url ->
        let h = bufAllocTry (int n)
        if h > 0 then
            strCopyBytes url (bufAddrPtr h) n |> ignore
            let b = bufFreeze h
            if b = noFrozenBuf then bufRelease h
            else
                CapRpc.byName provider "write" (CapRpc.Bytes b) |> ignore
                bufFrozenRelease b
    | _ -> ()

// Wait once on all live sources. Choose is left-biased: accept at most
// one item from each other source too, so a hot pointer cannot starve a
// completion or navigation (or vice versa). Retire closed endpoints.
let windowWait surface endpoint navRing =
    let empty : RawSurface.RawInput = { Scalar = 0; Mods = 0 }
    let mutable input = empty
    let mutable nav = NOT_READY
    let mutable network = NOT_READY
    let window = RawSurface.inputEvent surface (fun value -> input <- value; 1)
    let mutable commands =
        if navRing = 0 then Never
        else Wrap(Recv navRing, fun value -> nav <- value; 1)
    let mutable responses = Wrap(WebNet.completionEvent endpoint, fun value -> network <- value; 1)
    let mutable sources = Choose(window, Choose(commands, responses))
    let mutable first = true
    fun deadline progress ->
        input <- empty
        nav <- NOT_READY
        network <- NOT_READY
        if first then
            first <- false
            input <- RawSurface.tryPoll surface
        if input.Scalar = 0 then
            let events = match progress with Never -> sources | _ -> Choose(sources, progress)
            syncUntil events deadline |> ignore
        if nav = NOT_READY then trySync commands |> ignore
        if network = NOT_READY then trySync responses |> ignore
        if nav = RING_CLOSED || network = ENDPOINT_CLOSED then
            if nav = RING_CLOSED then commands <- Never
            if network = ENDPOINT_CLOSED then responses <- Never
            sources <- Choose(window, Choose(commands, responses))
        struct (input, nav)

let run gate (epoch: int64) (ports: Ports) surface store download start =
    let anchors = WebTls.loadAnchors ports.TrustAnchors
    let nowSec () = (int64 (nowUs ()) + epoch * 1000L) / 1000000L
    let chrome = BrowserChrome.create 800 ""
    let tabs = Array.create 4 None
    let current () =
        let id = BrowserChrome.active chrome
        Array.tryPick (function Some tab when tab.Id = id -> Some tab | _ -> None) tabs
    let remove id =
        for i = 0 to tabs.Length-1 do
            match tabs.[i] with
            | Some tab when tab.Id = id ->
                tabs.[i] <- None
                tab.Close ()
            | _ -> ()
    let mutable running = true
    let mutable ok = WebNet.init ports.Connection && present surface chrome None
    if ok then putS "[WEB] chrome ready\n"
    let saved = restore store
    if saved <> "" then BrowserChrome.navigate chrome saved
    let mutable change = BrowserChrome.take chrome
    // Never re-enter a document while handling a synchronous host call.
    // Defer ordinary input, but let close and Escape interrupt blocked I/O.
    let deferred = Array.zeroCreate<RawSurface.RawInput> 128
    let mutable head = 0
    let mutable count = 0
    let mutable interrupted = false
    let interrupt = RawSurface.inputEvent surface (fun input ->
        let key = input.Scalar
        if key < 0 || key = 0x06000000 then running <- false
        elif key = 0x01010001 then interrupted <- true
        elif key <> 0 && count < deferred.Length then
            deferred.[(head + count) % deferred.Length] <- input
            count <- count + 1
            if count = deferred.Length then interrupted <- true
        if interrupted || not running then 1 else 0)
    if ok then WebNet.interruptOn interrupt
    let wait = windowWait surface ports.Connection 0
    let cancel () = not running || interrupted || change.IsSome
    let step tab scalar mods =
        interrupted <- false
        if not (drive tab scalar mods) || interrupted then
            remove tab.Id
            BrowserChrome.commit chrome tab.Id "" "Load failed"
            putS "[WEB] load failed\n"
        else
            tab.MediaDue <- tab.MediaWake ()
    let mutable held : RawSurface.RawInput option = None
    while ok && running do
        let mutable dirty = false
        match change with
        | Some action ->
            change <- None
            if action.ClosedId >= 0 then remove action.ClosedId
            let load = action.Kind = BrowserChrome.Navigate || action.Kind = BrowserChrome.Reload
            if load then remove action.TabId
            for slot in tabs do
                match slot with
                | Some tab ->
                    tab.Active (tab.Id = action.TabId)
                    tab.MediaDue <- tab.MediaWake ()
                | _ -> ()
            dirty <- true
            if load && validAddress action.Url then
                ok <- present surface chrome None
                let mutable i = 0
                while i < tabs.Length && tabs.[i].IsSome do i <- i+1
                if ok && i < tabs.Length then
                    match start () with
                    | None -> putS "[WEB] no document memory\n"
                    | Some machine ->
                        let tab = makeTab gate ports anchors nowSec chrome machine action.TabId action.Url cancel
                        tabs.[i] <- Some tab
                        step tab 0 0
                        if tab.Ready && not interrupted && running then remember store action.Url
        | None ->
            let active = current ()
            let mutable readable = false
            let deadline =
                match active with
                | Some tab when held.IsNone ->
                    readable <- tab.Readable ()
                    if readable then deadlineInUs 0L<us>
                    else deadlineEarliest tab.Due tab.MediaDue
                | _ -> deadlineNever
            let replay = held.IsSome
            let progress = match active with Some tab -> tab.Progress () | None -> Never
            let input =
                match held with
                | Some next -> held <- None; next
                | None when count > 0 ->
                    let next = deferred.[head]
                    head <- (head + 1) % deferred.Length
                    count <- count - 1
                    next
                | None ->
                    let struct (next, _) = wait deadline progress
                    next
            let scalar = input.Scalar
            let mutable wake = readable
            if scalar < 0 || scalar = 0x06000000 then running <- false
            elif not replay then
                match active with
                | Some tab ->
                    if deadlinePassed tab.MediaDue || evtReady progress then
                        tab.MediaDue <- deadlineNever
                        wake <- tab.Pump () || wake
                    if tab.Readable () || deadlinePassed tab.Due then wake <- true
                    // A guest timeout is a distinct zero-input return. Keep
                    // simultaneous input ahead of any deferred RPC input.
                    if wake then
                        if scalar <> 0 then held <- Some input
                        step tab 0 0
                        dirty <- true
                | None -> ()
            if running && not wake && scalar = 0x0101001F && input.Mods &&& 0x11 <> 0 then
                match active, download with
                | Some tab, Some target when tab.Save target -> putS "[WEB] download saved\n"
                | _ -> putS "[WEB] download unavailable\n"
            elif running && not wake && scalar <> 0 then
                if BrowserChrome.input chrome scalar input.Mods then dirty <- BrowserChrome.dirty chrome
                else
                    match active with
                    | Some tab ->
                        let event = if scalar >>> 24 = 2 then scalar - (BrowserChrome.height chrome <<< 12) else scalar
                        step tab event input.Mods
                        dirty <- true
                    | _ -> ()
        change <- BrowserChrome.take chrome
        if running && ok && (dirty || BrowserChrome.dirty chrome) then ok <- present surface chrome (current ())
    for slot in tabs do Option.iter (fun tab -> tab.Close ()) slot
    BrowserChrome.dispose chrome
    netCloseEndpoint ports.Connection
    ok
