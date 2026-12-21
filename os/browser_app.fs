module BrowserApp

// The tile's entire profile is one byte: left (0) or right (1). An absent
// object starts on the left; a failed read must not overwrite existing data.
type private Profile = { Store: CapRpc.Value; WriteId: int; mutable Side: int }

let private loadProfile store =
    match CapRpc.lookup store "read", CapRpc.lookup store "write" with
    | Some get, Some set when get.Input = CapRpc.wordKind && get.Output = CapRpc.bytesKind &&
                              set.Input = CapRpc.bytesKind && set.Output = CapRpc.wordKind ->
        let side =
            match CapRpc.invoke store get.Id (CapRpc.Word 0L) with
            | CapRpc.Error code when code = CapRpc.unknown -> 0
            | CapRpc.Bytes b ->
                let n = if bufFrozenLength b = 1 then bufFrozenRd8 b 0<bytes> else -1
                bufFrozenRelease b
                n
            | _ -> -1
        if side <> 0 && side <> 1 then None
        else
            putS (if side = 0 then "[WEB] profile left\n" else "[WEB] profile right\n")
            Some { Store = store; WriteId = set.Id; Side = side }
    | _ -> None

let private saveProfile profile side =
    if profile.Side = side then true
    else
        let h = bufAllocPrivate 1<bytes>
        if h = 0 then false
        else
            bufWr8 h 0 side
            let b = bufFreeze h
            if b = noFrozenBuf then
                bufRelease h
                false
            else
                let reply = CapRpc.invoke profile.Store profile.WriteId (CapRpc.Bytes b)
                bufFrozenRelease b
                match reply with
                | CapRpc.Word 1L ->
                    profile.Side <- side
                    putS (if side = 0 then "[WEB] saved left\n" else "[WEB] saved right\n")
                    true
                | _ -> false

// Legacy test transport: host-side engine VM over COM2.
let private read port (buffer: byte[]) start count =
    let limit = deadlineInMs 15000L<ms>
    let mutable i = start
    while i < count && not (deadlinePassed limit) do
        let status = ioRd8 port uartLsr
        if status &&& 0x1E <> 0 then i <- count + 1
        elif status &&& 1 = 0 then yield_ ()
        else
            buffer.[i] <- byte (ioRd8 port 0<regoff>)
            i <- i + 1
    i = count

// '?' retains the original protocol. Profiled greetings use 0x80 | side;
// the VM reports the JS tile state in the high byte of each frame length.
let private frame scene (buffer: byte[]) size profile present greeting =
    let tag = int buffer.[3]
    let valid =
        match profile with
        | None -> tag = 0
        | Some p -> if greeting then tag = 128 + p.Side else tag = 128 || tag = 129
    let mutable stage = if valid then "display list" else "profile tag"
    let persist () =
        match profile with
        | None -> true
        | Some p ->
            let saved = saveProfile p (tag - 128)
            if not saved then stage <- "profile write"
            saved
    let submit damage paint =
        stage <- "surface present"
        present damage paint
    let ok = valid && BrowserPaint.update scene buffer size persist submit
    if not ok then
        putS "[WEB] rejected "; putS stage; putS " bytes="; putd size; putS " tag="; putd tag; nl ()
    ok

let private present surface damage paint =
    RawSurface.presentDamageWith surface damage (fun slot handle _ ->
        let fb = bufAddrPtr handle
        if kIsNull fb then false
        else
            paint slot (fun x y w h color ->
                for row = y to y + h - 1 do
                    let dst = kAdd fb ((row * BrowserPaint.width + x) * 4<bytes>)
                    if color >>> 24 = 255u then gpuFillSpanK dst w (int color)
                    else
                        for col = 0 to w - 1 do
                            let off = col * 4<bytes>
                            let bg = uint32 (kRd32 dst off)
                            let rgb = Rbt.Renderer.PixelRaster.blend color bg
                            kWr32 dst off (int rgb &&& 0xFFFFFF)))

let private inputLoop surface initial due send =
    let mutable ok = initial
    if ok then putS "[WEB] ready\n"
    let mutable running = true
    while running && ok do
        let input = RawSurface.poll surface
        match input.Scalar with
        | -1 | 0x06000000 | 0x01010001 -> running <- false
        | 0 when deadlinePassed (due ()) -> ok <- send 0 false
        | key when key >>> 16 = 0x101 && input.Mods &&& 0xDD = 0 ->
            // Browser shell keycodes are evdev + 8. Both engines receive
            // printable ASCII key pairs, not arbitrary text or shortcuts.
            let shift = input.Mods &&& 0x22 <> 0
            match App.KeyMap.translate ((key &&& 65535) + 8) shift with
            | Some text when text.Length = 1 ->
                let c = strByteAt text 0
                if c >= 32 && c < 127 then ok <- send c shift
            | _ -> ()
        | _ -> ()
    ok

let private display surface profile image =
    let scene = BrowserPaint.create ()
    let buffer = Array.zeroCreate<byte> 4100
    let greeting = match profile with None -> 63 | Some p -> 128 + p.Side
    if image = noFrozenBuf then
        let serial = ioPortOf 0x2F8
        uartInitOn serial
        let send request =
            ioWr8 serial uartThr request
            if not (read serial buffer 0 4) then false
            else
                let size = BrowserPaint.frameSize buffer
                size >= 8 && size <= buffer.Length && read serial buffer 4 size &&
                frame scene buffer size profile (present surface) (request = greeting && greeting >= 128)
        inputLoop surface (send greeting) (fun () -> deadlineNever) (fun c _ -> send c)
    else
        putS "[WEB] engine image loader moved to browser app (.rbo)\n"
        false

let private run (gate, epoch, port, env, image, live: WebHost.Ports option) =
    bufCapStrict ()
    if not (bufFrozenTake image) then failwith "browser engine grant"
    let decoder = match live with None -> noFrozenBuf | Some ports -> ports.Decoder
    let trustAnchors = match live with None -> noFrozenBuf | Some ports -> ports.TrustAnchors
    if not (bufFrozenTake decoder) then failwith "browser decoder grant"
    if not (bufFrozenTake trustAnchors) then failwith "browser trust anchor grant"
    let w, h = if live.IsSome then 800, 590 else BrowserPaint.width, BrowserPaint.height
    match RawSurface.openClient port w h with
    | None -> putS "[WEB] FAIL window\n"
    | Some surface ->
        let store = Option.map (fun root -> CapRpc.byName root "resolve" (CapRpc.Text "storage")) env
        let ok =
            match live, store with
            | Some ports, _ ->
                let download = Option.map (fun root -> CapRpc.byName root "resolve" (CapRpc.Text "download")) env
                let result = WebHost.run gate epoch ports surface store download (fun () -> None)
                Option.iter (fun value -> CapRpc.release value |> ignore) download
                result
            | None, None -> display surface None image
            | None, Some value ->
                match loadProfile value with
                | Some profile -> display surface (Some profile) image
                | None -> putS "[WEB] profile read failed\n"; false
        Option.iter (fun value -> CapRpc.release value |> ignore) store
        RawSurface.retire surface
        putS (if ok then "[WEB] closed\n" else "[WEB] FAIL profile or frame\n")
    bufFrozenRelease trustAnchors
    bufFrozenRelease decoder
    bufFrozenRelease image
    Option.iter (fun root -> CapRpc.release root |> ignore) env

// Only the boot composer reads fw_cfg. No firmware, file or serial capability
// is needed to launch another instance of a packaged document from Home.
let readGuest () =
    let struct (image, size) = fwBootPages "opt/fsc/browser-image" 32768<pages>
    if size <> 0<bytes> && image = noFrozenBuf then failwith "browser engine image"
    image

let readTrustAnchors () =
    fwBootObject "opt/fsc/browser-ca" (256 * 4096)

let private launch gate epoch port provider image (live: WebHost.Grants option) =
    let window = if live.IsSome then 134217728L<bytes> else 1048576L<bytes>
    let abort child =
        endpointAbort child
        bufFrozenReclaim image child
        Option.iter (fun (grants: WebHost.Grants) ->
            bufFrozenReclaim grants.Decoder child
            bufFrozenReclaim grants.TrustAnchors child) live
    let id =
        spawnWithWiring "browser" 0 (heapSize window) 524288L<bytes>
            (fun child ->
                let bound = gpuBindPort port child
                if not (gpuPortAvailable bound) || not (bufFrozenShare image child) then None
                else
                    let ports = Option.bind (fun grants -> WebHost.bind grants child) live
                    let route = Option.bind (fun root -> CapRpc.bindRoot root child) provider
                    if (live.IsSome && ports.IsNone) || (provider.IsSome && route.IsNone) then None
                    else Some (gate, epoch, bound, route, image, ports)) run abort
    if int64 id = 0L then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        putS "[WEB] FAIL wiring\n"
    id

let startGuest gate epoch port provider image live =
    if image = noFrozenBuf then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        0L<procidentity>
    else launch gate epoch port provider image live

let startWithProfile gate epoch port provider image =
    launch gate epoch port (Option.map CapRpc.remote provider) image None |> ignore

// ============================================================================
// Live Ring-3 Document VM Browser (HTTP/HTTPS -> UmSandbox -> WebPaint -> GPU)
// ============================================================================

let readVmUrl () : string =
    let key = fwcfgFind "opt/fsc/browser-vm-url"
    if key = 0 then ""
    else
        fwcfgSel key
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable n = 0
            let mutable done_ = false
            while not done_ && n < 1023 do
                let b = fwcfgByte ()
                if b = 0 then done_ <- true
                else
                    kWr8 tmp (n * 1<bytes>) b
                    n <- n + 1
            let s = if n > 0 then strFromBytes tmp (n * 1<bytes>) else ""
            pageFreeK tmp
            s

let private vmWrI32 (buf: ResizeArray<byte>) (v: int) =
    buf.Add (byte (v &&& 0xFF))
    buf.Add (byte ((v >>> 8) &&& 0xFF))
    buf.Add (byte ((v >>> 16) &&& 0xFF))
    buf.Add (byte ((v >>> 24) &&& 0xFF))

let private vmWrF64 (buf: ResizeArray<byte>) (v: float) =
    let bits = System.BitConverter.DoubleToInt64Bits v
    for shift = 0 to 7 do
        buf.Add (byte ((bits >>> (shift * 8)) &&& 0xFFL))

let private vmWrUtf16 (buf: ResizeArray<byte>) (s: string) =
    let n = s.Length
    vmWrI32 buf n
    for i = 0 to n - 1 do
        let cu = int s.[i]
        buf.Add (byte (cu &&& 0xFF))
        buf.Add (byte ((cu >>> 8) &&& 0xFF))

let private vmWrUtf8AsUtf16 (buf: ResizeArray<byte>) (bytes: byte[]) (len: int) =
    let units = ResizeArray<int>()
    let mutable i = 0
    while i < len do
        let b0 = int bytes.[i]
        if b0 < 0x80 then
            units.Add b0
            i <- i + 1
        elif b0 &&& 0xE0 = 0xC0 && i + 1 < len then
            let cp = ((b0 &&& 0x1F) <<< 6) ||| (int bytes.[i + 1] &&& 0x3F)
            units.Add cp
            i <- i + 2
        elif b0 &&& 0xF0 = 0xE0 && i + 2 < len then
            let cp = ((b0 &&& 0x0F) <<< 12) ||| ((int bytes.[i + 1] &&& 0x3F) <<< 6) ||| (int bytes.[i + 2] &&& 0x3F)
            units.Add cp
            i <- i + 3
        elif b0 &&& 0xF8 = 0xF0 && i + 3 < len then
            let cp = ((b0 &&& 0x07) <<< 18) ||| ((int bytes.[i + 1] &&& 0x3F) <<< 12) ||| ((int bytes.[i + 2] &&& 0x3F) <<< 6) ||| (int bytes.[i + 3] &&& 0x3F)
            let v = cp - 0x10000
            units.Add (0xD800 + (v >>> 10))
            units.Add (0xDC00 + (v &&& 0x3FF))
            i <- i + 4
        else
            units.Add 0xFFFD
            i <- i + 1
    vmWrI32 buf units.Count
    for j = 0 to units.Count - 1 do
        let cu = units.[j]
        buf.Add (byte (cu &&& 0xFF))
        buf.Add (byte ((cu >>> 8) &&& 0xFF))

let private encodeOpenDoc (url: string) (html: byte[]) (w: float) (h: float) (scale: float) : byte[] =
    let buf = ResizeArray<byte>()
    buf.Add 1uy
    vmWrUtf16 buf url
    vmWrUtf8AsUtf16 buf html html.Length
    vmWrF64 buf w
    vmWrF64 buf h
    vmWrF64 buf scale
    buf.ToArray()

let private encodeFinishInstall (navType: int) : byte[] =
    [| 5uy; byte (navType &&& 0xFF) |]

let private encodeTurn () : byte[] =
    [| 6uy |]

let private encodeRenderFrame (w: float) (h: float) (scale: float) (scrollX: float) (scrollY: float) : byte[] =
    let buf = ResizeArray<byte>()
    buf.Add 2uy
    vmWrF64 buf w
    vmWrF64 buf h
    vmWrF64 buf scale
    vmWrF64 buf scrollX
    vmWrF64 buf scrollY
    buf.ToArray()

let private vmRdI32 (data: byte[]) (pos: int) : int =
    int data.[pos]
    ||| (int data.[pos + 1] <<< 8)
    ||| (int data.[pos + 2] <<< 16)
    ||| (int data.[pos + 3] <<< 24)

let private vmRdF64 (data: byte[]) (pos: int) : float =
    let mutable bits = 0L
    for shift = 0 to 7 do
        bits <- bits ||| (int64 data.[pos + shift] <<< (shift * 8))
    System.BitConverter.Int64BitsToDouble bits

let private vmRdString (data: byte[]) (pos: int) : struct (string * int) =
    if pos + 4 > data.Length then struct ("", data.Length)
    else
        let units = vmRdI32 data pos
        let p0 = pos + 4
        if units <= 0 || p0 + units * 2 > data.Length then struct ("", min data.Length p0)
        else
            let tmp = pageAllocK ()
            let s =
                if kIsNull tmp then ""
                else
                    let take = if units < 4096 then units else 4096
                    for i = 0 to take - 1 do
                        let cu = int data.[p0 + i * 2] ||| (int data.[p0 + i * 2 + 1] <<< 8)
                        kWr8 tmp (i * 1<bytes>) (if cu >= 32 && cu <= 126 then cu else 63)
                    let res = strFromBytes tmp (take * 1<bytes>)
                    pageFreeK tmp
                    res
            struct (s, p0 + units * 2)

type private FrameReply = {
    Title: string
    BgR: byte
    BgG: byte
    BgB: byte
    BgA: byte
    Ready: bool
    OpsUnchanged: bool
    OpsOffset: int
    OpsLength: int
}

let private decodeFrameReply (data: byte[]) : Result<FrameReply, string> =
    if data.Length = 0 then Error "empty frame reply"
    elif data.[0] = 2uy then
        let struct (msg, _) = vmRdString data 1
        Error ("vm error: " + msg)
    elif data.[0] <> 0uy then
        Error "unexpected frame reply tag"
    elif data.Length < 1 + 8 + 8 + 4 then
        Error "truncated frame reply"
    else
        let mutable pos = 1 + 8 + 8 // skip w, h
        let struct (title, p1) = vmRdString data pos
        pos <- p1
        if pos + 4 + 8 + 1 > data.Length then Error "truncated frame header"
        else
            let r = data.[pos]
            let g = data.[pos + 1]
            let b = data.[pos + 2]
            let a = data.[pos + 3]
            pos <- pos + 4 + 8 // skip rgba + rootScrollbarWidth
            let hasColors = data.[pos] <> 0uy
            pos <- pos + 1 + (if hasColors then 8 else 0)
            if pos + 1 + 4 + 1 > data.Length then Error "truncated frame tail"
            else
                let ready = data.[pos] <> 0uy
                pos <- pos + 1 + 4 // skip ready + finiteAnimRemainingMs
                let opsUnchanged = data.[pos] <> 0uy
                pos <- pos + 1
                Ok {
                    Title = title
                    BgR = r; BgG = g; BgB = b; BgA = a
                    Ready = ready
                    OpsUnchanged = opsUnchanged
                    OpsOffset = pos
                    OpsLength = data.Length - pos
                }

let private asciiLower (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private matchAsciiCI (buf: byte[]) (start: int) (len: int) (needle: string) : bool =
    if len <> needle.Length || start + len > buf.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < len do
            if asciiLower (int buf.[start + i]) <> asciiLower (int needle.[i]) then ok <- false
            i <- i + 1
        ok

let private findHeaderEnd (buf: byte[]) (len: int) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i + 3 < len do
        if buf.[i] = 13uy && buf.[i + 1] = 10uy && buf.[i + 2] = 13uy && buf.[i + 3] = 10uy then
            found <- i
        i <- i + 1
    found

let private decodeChunked (src: byte[]) (start: int) (len: int) : byte[] =
    let out = ResizeArray<byte>()
    let mutable i = start
    let mutable done_ = false
    while not done_ && i < len do
        let mutable sz = 0
        let mutable hasDigit = false
        let mutable stopHex = false
        while not stopHex && i < len do
            let b = int src.[i]
            if b >= 48 && b <= 57 then sz <- (sz <<< 4) ||| (b - 48); hasDigit <- true; i <- i + 1
            elif b >= 65 && b <= 70 then sz <- (sz <<< 4) ||| (b - 55); hasDigit <- true; i <- i + 1
            elif b >= 97 && b <= 102 then sz <- (sz <<< 4) ||| (b - 87); hasDigit <- true; i <- i + 1
            else stopHex <- true
        while i < len && src.[i] <> 10uy do i <- i + 1
        if i < len then i <- i + 1
        if not hasDigit || sz <= 0 || i + sz > len then done_ <- true
        else
            for k = 0 to sz - 1 do out.Add src.[i + k]
            i <- i + sz
            if i + 1 < len && src.[i] = 13uy && src.[i + 1] = 10uy then i <- i + 2
            elif i < len && src.[i] = 10uy then i <- i + 1
    out.ToArray()

let private strFindFirst (s: string) (ch: char) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < s.Length do
        if s.[i] = ch then found <- i
        i <- i + 1
    found

let private strFindLast (s: string) (ch: char) : int =
    let mutable found = -1
    let mutable i = s.Length - 1
    while found < 0 && i >= 0 do
        if s.[i] = ch then found <- i
        i <- i - 1
    found

let private parseUrlParts (url: string) : (bool * string * int * string * string) option =
    let isHttps = url.StartsWith("https://")
    let isHttp = url.StartsWith("http://")
    if not isHttps && not isHttp then None
    else
        let schemeLen = if isHttps then 8 else 7
        let rest = url.Substring(schemeLen)
        let slash = strFindFirst rest '/'
        let authority = if slash >= 0 then rest.Substring(0, slash) else rest
        let path = if slash >= 0 then rest.Substring(slash) else "/"
        if authority.Length = 0 then None
        else
            let colon = strFindLast authority ':'
            let host, port =
                if colon > 0 then
                    let h = authority.Substring(0, colon)
                    let mutable p = 0
                    let mutable ok = true
                    for i = colon + 1 to authority.Length - 1 do
                        let c = int authority.[i]
                        if c >= 48 && c <= 57 then p <- p * 10 + (c - 48)
                        else ok <- false
                    if ok && p > 0 && p <= 65535 then h, p else authority, (if isHttps then 443 else 80)
                else
                    authority, (if isHttps then 443 else 80)
            Some (isHttps, host, port, path, authority)

let private sliceStr (buf: byte[]) (start: int) (len: int) : string =
    if len <= 0 || start < 0 || start + len > buf.Length then ""
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let take = if len < 4096 then len else 4096
            for i = 0 to take - 1 do
                kWr8 tmp (i * 1<bytes>) (int buf.[start + i])
            let res = strFromBytes tmp (take * 1<bytes>)
            pageFreeK tmp
            res

let private bufContainsCI (buf: byte[]) (start: int) (len: int) (needle: string) : bool =
    let nLen = needle.Length
    if nLen = 0 then true
    elif len < nLen then false
    else
        let mutable found = false
        let mutable i = 0
        while not found && i <= len - nLen do
            if matchAsciiCI buf (start + i) nLen needle then found <- true
            i <- i + 1
        found

let private fetchHttpOnceWith (anchors: Fsssl.X509.Certificate list) (nowSec: unit -> int64) (maxAttempts: int) (maxBytes: int) (retryDelayMs: int64) (url: string) : Result<int * string option * string * byte[], string> =
    match parseUrlParts url with
    | None -> Error ("bad url: " + url)
    | Some (isHttps, host, port, path, authority) ->
        if isHttps && anchors.IsEmpty then Error "https requires CA trust anchors"
        else
            // Retry resolve + connect briefly while e1000 DHCP completes.
            let mutable sock = -1
            let mutable attempts = 0
            while sock <= 0 && attempts < maxAttempts do
                let ip = WebNet.resolve host
                if ip <> 0 then
                    sock <- WebNet.connect ip port
                if sock <= 0 && attempts + 1 < maxAttempts then
                    syncUntil Never (deadlineInMs (retryDelayMs * 1L<ms>)) |> ignore
                attempts <- attempts + 1
            if sock <= 0 then Error ("connect failed: " + host)
            else
                let tlsOpt =
                    if isHttps then WebTls.openClient anchors nowSec sock host
                    else None
                if isHttps && tlsOpt.IsNone then
                    WebNet.close sock
                    Error ("tls handshake failed: " + host)
                else
                    let reqStr =
                        "GET " + path + " HTTP/1.1\r\n" +
                        "Host: " + authority + "\r\n" +
                        "User-Agent: rbt-os-browser/1.0\r\n" +
                        "Accept: */*\r\n" +
                        "Accept-Encoding: identity\r\n" +
                        "Connection: close\r\n\r\n"
                    let reqBytes = Array.zeroCreate<byte> reqStr.Length
                    for i = 0 to reqStr.Length - 1 do reqBytes.[i] <- byte reqStr.[i]
                    let mutable sent = 0
                    let mutable sendOk = true
                    while sendOk && sent < reqBytes.Length do
                        let n =
                            match tlsOpt with
                            | Some c -> WebTls.write c reqBytes sent (reqBytes.Length - sent)
                            | None -> WebNet.send sock reqBytes sent (reqBytes.Length - sent)
                        if n <= 0 then sendOk <- false else sent <- sent + n
                    let raw = ResizeArray<byte>()
                    if sendOk then
                        let chunk = Array.zeroCreate<byte> 16384
                        let mutable reading = true
                        while reading && raw.Count < maxBytes do
                            let n =
                                match tlsOpt with
                                | Some c -> WebTls.read true c chunk 0 chunk.Length
                                | None -> WebNet.recv sock chunk 0 chunk.Length
                            if n <= 0 then reading <- false
                            else
                                for i = 0 to n - 1 do raw.Add chunk.[i]
                    match tlsOpt with
                    | Some c -> WebTls.close c
                    | None -> ()
                    WebNet.close sock
                    let data = raw.ToArray()
                    let hdrEnd = findHeaderEnd data data.Length
                    if hdrEnd < 0 then Error "truncated HTTP response"
                    else
                        let mutable status = 0
                        let mutable sp = 0
                        while sp < hdrEnd && data.[sp] <> 32uy do sp <- sp + 1
                        if sp + 3 < hdrEnd then
                            status <- (int data.[sp + 1] - 48) * 100 + (int data.[sp + 2] - 48) * 10 + (int data.[sp + 3] - 48)
                        let mutable isChunked = false
                        let mutable location : string option = None
                        let mutable contentType = ""
                        let mutable pos = 0
                        while pos < hdrEnd && data.[pos] <> 10uy do pos <- pos + 1
                        if pos < hdrEnd then pos <- pos + 1
                        while pos < hdrEnd do
                            let mutable lineEnd = pos
                            while lineEnd < hdrEnd && data.[lineEnd] <> 10uy do lineEnd <- lineEnd + 1
                            let trimEnd = if lineEnd > pos && data.[lineEnd - 1] = 13uy then lineEnd - 1 else lineEnd
                            let mutable colon = pos
                            while colon < trimEnd && data.[colon] <> 58uy do colon <- colon + 1
                            if colon < trimEnd then
                                let nameLen = colon - pos
                                let mutable vStart = colon + 1
                                while vStart < trimEnd && (data.[vStart] = 32uy || data.[vStart] = 9uy) do vStart <- vStart + 1
                                let vLen = trimEnd - vStart
                                if matchAsciiCI data pos nameLen "location" then
                                    location <- Some (sliceStr data vStart vLen)
                                elif matchAsciiCI data pos nameLen "content-type" then
                                    contentType <- sliceStr data vStart vLen
                                elif matchAsciiCI data pos nameLen "transfer-encoding" then
                                    if bufContainsCI data vStart vLen "chunked" then isChunked <- true
                            pos <- lineEnd + 1
                        let bodyStart = hdrEnd + 4
                        let bodyLen = data.Length - bodyStart
                        let body =
                            if isChunked then decodeChunked data bodyStart data.Length
                            else
                                let out = Array.zeroCreate<byte> bodyLen
                                for i = 0 to bodyLen - 1 do out.[i] <- data.[bodyStart + i]
                                out
                        Ok (status, location, contentType, body)

let private fetchHttpFollowWith (anchors: Fsssl.X509.Certificate list) (nowSec: unit -> int64) (maxAttempts: int) (maxBytes: int) (retryDelayMs: int64) (startUrl: string) : Result<string * int * string * byte[], string> =
    let mutable cur = startUrl
    let mutable hops = 0
    let mutable result : Result<string * int * string * byte[], string> = Error "too many redirects"
    let mutable done_ = false
    while not done_ && hops < 6 do
        match fetchHttpOnceWith anchors nowSec maxAttempts maxBytes retryDelayMs cur with
        | Error e -> result <- Error e; done_ <- true
        | Ok (status, locOpt, contentType, body) ->
            if (status = 301 || status = 302 || status = 303 || status = 307 || status = 308) && locOpt.IsSome then
                let loc = locOpt.Value
                cur <-
                    if loc.StartsWith("http://") || loc.StartsWith("https://") then loc
                    else
                        match parseUrlParts cur with
                        | Some (isHttps, _, _, _, authority) ->
                            (if isHttps then "https://" else "http://") + authority + (if loc.StartsWith("/") then loc else "/" + loc)
                        | None -> loc
                hops <- hops + 1
            else
                result <- Ok (cur, status, contentType, body)
                done_ <- true
    result

let private fetchHttpFollow anchors nowSec startUrl =
    fetchHttpFollowWith anchors nowSec 12 (2 * 1024 * 1024) 500L startUrl

let private fetchSubresourceFollow anchors nowSec startUrl =
    fetchHttpFollowWith anchors nowSec 2 (512 * 1024) 250L startUrl

let private presentLive surface chrome (fb: Rbt.Renderer.Types.Framebuffer) =
    let bar = BrowserChrome.paint chrome
    RawSurface.presentWith surface (fun h length ->
        let mutable pos = 0
        while pos < length do
            let n = min (length - pos) (bufSpan h pos)
            let p = bufAtPtr h pos n
            let first = pos / 4
            let split = bar.W * bar.H
            for i = 0 to n / 4 - 1 do
                let k = first + i
                let px =
                    if k < split then bar.Px.[k]
                    elif k - split < fb.W * fb.H then fb.Px.[k - split]
                    else 0xFFFFFFFFu
                kWr32 p (i * 4<bytes>) (int px &&& 0xFFFFFF)
            pos <- pos + n
        true)

let private vmRdI32Le (data: byte[]) (off: int) : int =
    int data.[off]
    ||| (int data.[off + 1] <<< 8)
    ||| (int data.[off + 2] <<< 16)
    ||| (int data.[off + 3] <<< 24)

let private vmWrI32LeArr (dst: byte[]) (off: int) (v: int) =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private vmRdUtf16Str (data: byte[]) (off: int) (units: int) : string =
    let tmp = pageAllocK ()
    if kIsNull tmp then ""
    else
        let n = min units 2048
        for i = 0 to n - 1 do
            let cu = int data.[off + i * 2] ||| (int data.[off + i * 2 + 1] <<< 8)
            kWr8 tmp (i * 1<bytes>) (if cu < 128 then cu else 63)
        let s = strFromBytes tmp (n * 1<bytes>)
        pageFreeK tmp
        s

let private httpStatusErr (status: int) : string =
    let d0 = 48 + ((status / 100) % 10)
    let d1 = 48 + ((status / 10) % 10)
    let d2 = 48 + (status % 10)
    let tmp = pageAllocK ()
    if kIsNull tmp then "http error"
    else
        kWr8 tmp 0<bytes> 104 // 'h'
        kWr8 tmp 1<bytes> 116 // 't'
        kWr8 tmp 2<bytes> 116 // 't'
        kWr8 tmp 3<bytes> 112 // 'p'
        kWr8 tmp 4<bytes> 32  // ' '
        kWr8 tmp 5<bytes> d0
        kWr8 tmp 6<bytes> d1
        kWr8 tmp 7<bytes> d2
        let s = strFromBytes tmp 8<bytes>
        pageFreeK tmp
        s

let private makeVmError (msg: string) : byte[] * byte[] option =
    let out = ResizeArray<byte>()
    out.Add 2uy
    vmWrUtf16 out msg
    (out.ToArray(), None)

let private strEndsWithCI (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let baseIdx = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            let a = int s.[baseIdx + i]
            let b = int suffix.[i]
            let al = if a >= 65 && a <= 90 then a + 32 else a
            let bl = if b >= 65 && b <= 90 then b + 32 else b
            if al <> bl then ok <- false
            i <- i + 1
        ok

let private isSvgPayload (contentType: string) (url: string) (body: byte[]) : bool =
    let ctBytes = Array.init contentType.Length (fun i -> byte contentType.[i])
    if bufContainsCI ctBytes 0 ctBytes.Length "svg" then true
    elif strEndsWithCI url ".svg" then true
    else
        let mutable p = 0
        while p < body.Length && p < 64 && (body.[p] = 32uy || body.[p] = 9uy || body.[p] = 10uy || body.[p] = 13uy) do p <- p + 1
        let take = min 512 (body.Length - p)
        if take >= 4 then bufContainsCI body p take "<svg" else false

let private rawImageToFramebuffer (img: Rbt.Image.Codecs.RawImage) : Rbt.Renderer.Types.Framebuffer option =
    match img.Frames with
    | [] -> None
    | frame :: _ when img.Width > 0 && img.Height > 0 && img.Width <= 2048 && img.Height <= 2048 && frame.Pixels.Length >= img.Width * img.Height ->
        let count = img.Width * img.Height
        let px = Array.zeroCreate<uint32> count
        for i = 0 to count - 1 do
            let p = frame.Pixels.[i]
            if (p >>> 24) = 0xFFu then px.[i] <- p
            else px.[i] <- Rbt.Renderer.Types.Pixel.fromColorPremul (Rbt.Renderer.Types.Pixel.toColor p)
        Some (Rbt.Renderer.Types.Framebuffer.ofArray px img.Width img.Height)
    | _ -> None

let private decodeRasterImage (body: byte[]) : Rbt.Renderer.Types.Framebuffer option =
    if body.Length < 8 then None
    else
        let opts =
            { Rbt.Image.DecodeOptions.Default with
                Limits =
                    { MaxPixels = 2048L * 2048L
                      MaxAllocationBytes = 32L * 1024L * 1024L
                      MaxFrames = 1 } }
        let ctx = Rbt.Image.Codecs.DecodeContext(opts)
        let decoded =
            Rbt.Image.Codecs.Codec.run (fun () ->
                if body.[0] = 0x89uy && body.[1] = 0x50uy && body.[2] = 0x4Euy && body.[3] = 0x47uy then
                    Some (Rbt.Image.Formats.Png.decode body ctx)
                elif body.[0] = 0xFFuy && body.[1] = 0xD8uy && body.[2] = 0xFFuy then
                    Some (Rbt.Image.Formats.Jpeg.decode body ctx)
                elif body.[0] = 0x47uy && body.[1] = 0x49uy && body.[2] = 0x46uy then
                    Some (Rbt.Image.Formats.Gif.decode body ctx)
                elif body.[0] = 0x42uy && body.[1] = 0x4Duy then
                    Some (Rbt.Image.Formats.Bmp.decode body ctx)
                else
                    None)
        match decoded with
        | Ok (Some raw) -> rawImageToFramebuffer raw
        | _ -> None

let private runVmLive (gate, epoch, port, netEp, caBuf, fontPack, vmImg, initialUrl: string, winWIn: int, winHIn: int, navRing: int) =
    bufCapStrict ()
    if not (bufFrozenTake vmImg) then failwith "browser vm image grant"
    if caBuf <> noFrozenBuf && not (bufFrozenTake caBuf) then failwith "browser ca grant"
    if fontPack <> noFrozenBuf && not (bufFrozenTake fontPack) then failwith "browser font grant"
    let logLine (s: string) = putS s; nl ()
    let anchors = if caBuf <> noFrozenBuf then WebTls.loadAnchors caBuf else []
    let nowSec () = (int64 (nowUs ()) + epoch * 1000L) / 1000000L
    let winW = max 280 winWIn
    let winH = max 320 winHIn
    let viewH = max 120 (winH - 90)
    match RawSurface.openClient port winW winH with
    | None -> putS "[WEB-LIVE] FAIL window\n"
    | Some surface ->
        let display =
            let d0 = WebPaint.create ()
            if winW = d0.Frame.W && viewH = d0.Frame.H then d0
            else { d0 with Frame = Rbt.Renderer.Types.Framebuffer.create winW viewH Rbt.Renderer.Types.Color.white }
        let fontViewOpt =
            if fontPack = noFrozenBuf then None
            else
                match Fonts.openCatalog fontPack with
                | None ->
                    putS "[WEB-LIVE] fonts pack invalid\n"
                    None
                | Some cat ->
                    let policy = Fonts.filterByGenerics [Fonts.SansSerif; Fonts.Serif; Fonts.Monospace]
                    Some (Fonts.grant cat policy)
        let osToWeb = ResizeArray<struct (int * int * Fonts.FontInfo)>()
        let mutable defaultWebHandle = 0
        let mutable defaultBoldWebHandle = 0
        let mutable defaultFamilyName = ""
        match fontViewOpt with
        | None -> ()
        | Some fv ->
            let faces = Fonts.list fv
            for i = 0 to faces.Length - 1 do
                let info = faces.[i]
                match Fonts.readFace fv info.Handle with
                | Some bytes ->
                    let wh = WebPaint.registerFont display bytes
                    if wh >= 3 then
                        osToWeb.Add(struct (info.Handle, wh, info))
                | None -> ()
            let mapOs osH =
                let mutable found = 0
                for i = 0 to osToWeb.Count - 1 do
                    let struct (o, w, _) = osToWeb.[i]
                    if o = osH then found <- w
                found
            match Fonts.defaultFace fv with
            | Some d ->
                defaultWebHandle <- mapOs d.Handle
                defaultFamilyName <- d.Family
            | None -> ()
            match Fonts.matchQuery fv (if defaultFamilyName <> "" then defaultFamilyName else "sans-serif") 700 false with
            | Some b -> defaultBoldWebHandle <- mapOs b.Handle
            | None -> defaultBoldWebHandle <- defaultWebHandle
            putS "[WEB-LIVE] fonts ready count="; putd osToWeb.Count
            putS " default="; putS defaultFamilyName
            putS " handle="; putd defaultWebHandle; nl ()
        let chrome =
            let regOpt = if defaultWebHandle >= 3 then WebFont.scalableFace display.Fonts defaultWebHandle else None
            let boldOpt = if defaultBoldWebHandle >= 3 then WebFont.scalableFace display.Fonts defaultBoldWebHandle else None
            match regOpt, boldOpt with
            | Some regF, Some boldF -> BrowserChrome.createWithFonts winW initialUrl regF boldF
            | Some regF, None -> BrowserChrome.createWithFonts winW initialUrl regF regF
            | _ -> BrowserChrome.create winW initialUrl
        let mutable subresourceChanged = false
        let fetchedCache = ResizeArray<string * Result<string * int * string * byte[], string>>()
        let decodedImages = ResizeArray<int * int * Rbt.Renderer.Types.Framebuffer>()
        let imageCache = ResizeArray<string * (byte[] * byte[] option)>()
        let mutable activeSess : VmProbe.RvmSession option = None
        let mutable scrollY = 0.0
        let mutable lastOpsBuf : byte[] = [||]
        let mutable lastOpsOff = 0
        let mutable lastOpsLen = 0
        let closeActiveSession () =
            match activeSess with
            | Some sess ->
                VmProbe.closeSession sess
                activeSess <- None
            | None -> ()
        let resetPageState () =
            fetchedCache.Clear()
            decodedImages.Clear()
            imageCache.Clear()
            subresourceChanged <- false
            scrollY <- 0.0
            lastOpsBuf <- [||]
            lastOpsOff <- 0
            lastOpsLen <- 0
        let cachedFetch (url: string) =
            let mutable found : Result<string * int * string * byte[], string> option = None
            for i = 0 to fetchedCache.Count - 1 do
                let (u, r) = fetchedCache.[i]
                if u = url then found <- Some r
            match found with
            | Some r -> r
            | None ->
                if fetchedCache.Count >= 24 then Error "fetch limit"
                elif not (url.StartsWith("http://") || url.StartsWith("https://")) then Error "unsupported scheme"
                else
                    putS "[WEB-LIVE] SUB "; putS url; nl ()
                    let r = fetchSubresourceFollow anchors nowSec url
                    fetchedCache.Add (url, r)
                    r
        let mapOsFont osH =
            let mutable found = 0
            for i = 0 to osToWeb.Count - 1 do
                let struct (o, w, _) = osToWeb.[i]
                if o = osH then found <- w
            found
        let mapWebFont webH =
            let mutable found = 0
            for i = 0 to osToWeb.Count - 1 do
                let struct (o, w, _) = osToWeb.[i]
                if w = webH then found <- o
            found
        let engineQuery (payload: byte[]) : (byte[] * byte[] option) option =
            let tag = int payload.[0]
            match tag with
            | 21 ->
                match fontViewOpt with
                | Some _ when defaultWebHandle >= 3 ->
                    let out = Array.zeroCreate<byte> 5
                    out.[0] <- 21uy
                    vmWrI32LeArr out 1 defaultWebHandle
                    Some (out, None)
                | _ -> None
            | 19 when payload.Length >= 5 ->
                match fontViewOpt with
                | Some fv when defaultWebHandle >= 3 ->
                    subresourceChanged <- true
                    let count = max 0 (min 64 (vmRdI32Le payload 1))
                    let out = ResizeArray<byte>()
                    out.Add 19uy
                    vmWrI32 out count
                    let mutable pos = 5
                    for _ = 0 to count - 1 do
                        if pos + 4 <= payload.Length then
                            let units = vmRdI32Le payload pos
                            pos <- pos + 4
                            if units >= 0 && units <= (payload.Length - pos) / 2 then
                                let spec = vmRdUtf16Str payload pos units
                                pos <- pos + units * 2
                                match Fonts.matchSpec fv spec with
                                | Some info ->
                                    let wh = mapOsFont info.Handle
                                    if wh >= 3 then
                                        vmWrI32 out wh
                                        vmWrI32 out 1
                                        vmWrUtf16 out info.Family
                                    else
                                        vmWrI32 out 0
                                        vmWrI32 out 0
                                | None ->
                                    vmWrI32 out 0
                                    vmWrI32 out 0
                            else
                                vmWrI32 out 0
                                vmWrI32 out 0
                        else
                            vmWrI32 out 0
                            vmWrI32 out 0
                    Some (out.ToArray(), None)
                | _ -> None
            | 20 when payload.Length >= 13 ->
                match fontViewOpt with
                | Some fv when defaultWebHandle >= 3 ->
                    subresourceChanged <- true
                    let webH = vmRdI32Le payload 1
                    let off = vmRdI32Le payload 5
                    let maxLen = min 2097152 (max 0 (vmRdI32Le payload 9))
                    let osH = mapWebFont webH
                    if osH <= 0 then
                        Some ([| 10uy; 0uy; 0uy; 0uy; 0uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |], None)
                    else
                        match Fonts.readSlice fv osH off maxLen with
                        | Some (chunk, total) ->
                            let out = Array.zeroCreate<byte> 9
                            out.[0] <- 10uy
                            vmWrI32LeArr out 5 total
                            Some (out, Some chunk)
                        | None ->
                            Some ([| 10uy; 0uy; 0uy; 0uy; 0uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |], None)
                | _ -> None
            | 2 when payload.Length >= 5 ->
                let units = vmRdI32Le payload 1
                if units < 0 || units > (payload.Length - 5) / 2 then Some (makeVmError "bad fetch url")
                else
                    let url = vmRdUtf16Str payload 5 units
                    match cachedFetch url with
                    | Ok (effUrl, status, _, body) when status >= 200 && status < 400 ->
                        subresourceChanged <- true
                        let out = ResizeArray<byte>()
                        out.Add 10uy
                        vmWrI32 out 0
                        vmWrUtf16 out effUrl
                        Some (out.ToArray(), Some body)
                    | Ok (_, status, _, _) ->
                        Some (makeVmError (httpStatusErr status))
                    | Error e ->
                        Some (makeVmError e)
            | 7 when payload.Length >= 5 ->
                let units = vmRdI32Le payload 1
                if units < 0 || units > (payload.Length - 5) / 2 then Some (makeVmError "bad image url")
                else
                    let url = vmRdUtf16Str payload 5 units
                    let mutable cached : (byte[] * byte[] option) option = None
                    for i = 0 to imageCache.Count - 1 do
                        let (u, r) = imageCache.[i]
                        if u = url then cached <- Some r
                    match cached with
                    | Some r -> Some r
                    | None ->
                        let answer =
                            if decodedImages.Count >= 20 then makeVmError "image limit"
                            else
                                match cachedFetch url with
                                | Ok (_, status, ct, body) when status >= 200 && status < 400 && body.Length > 0 ->
                                    if isSvgPayload ct url body then
                                        subresourceChanged <- true
                                        let out = ResizeArray<byte>()
                                        out.Add 10uy
                                        vmWrI32 out 0
                                        vmWrUtf16 out "image/svg+xml"
                                        (out.ToArray(), Some body)
                                    else
                                        match decodeRasterImage body with
                                        | Some fb ->
                                            subresourceChanged <- true
                                            decodedImages.Add (fb.W, fb.H, fb)
                                            let handle = decodedImages.Count
                                            putS "[WEB-LIVE] IMG handle="; putd handle
                                            putS " "; putd fb.W; putS "x"; putd fb.H; nl ()
                                            let out = Array.zeroCreate<byte> 13
                                            out.[0] <- 7uy
                                            vmWrI32LeArr out 1 handle
                                            vmWrI32LeArr out 5 fb.W
                                            vmWrI32LeArr out 9 fb.H
                                            (out, None)
                                        | None ->
                                            makeVmError "unsupported image"
                                | Ok (_, status, _, _) -> makeVmError (httpStatusErr status)
                                | Error e -> makeVmError e
                        imageCache.Add (url, answer)
                        Some answer
            | 9 -> Some (makeVmError "system fonts")
            | 15 -> Some (makeVmError "no script")
            | _ -> None
        let mutable ok = WebNet.init netEp && presentLive surface chrome display.Frame
        if ok then putS "[WEB-LIVE] chrome ready\n"
        let renderAtScroll (scrollYVal: float) =
            match activeSess with
            | None -> ()
            | Some sess ->
                match VmProbe.callSession sess (encodeRenderFrame (float winW) (float viewH) 1.0 0.0 scrollYVal) 2000000 with
                | Error e ->
                    putS "[WEB-LIVE] SCROLL RENDER FAIL: "; putS e; nl ()
                | Ok (frameReply, _) ->
                    match decodeFrameReply frameReply with
                    | Error e ->
                        putS "[WEB-LIVE] SCROLL DECODE FAIL: "; putS e; nl ()
                    | Ok f ->
                        display.Background <- Rbt.Renderer.Types.Color.rgba f.BgR f.BgG f.BgB f.BgA
                        let resolveImage id =
                            if id >= 1 && id <= decodedImages.Count then Some decodedImages.[id - 1] else None
                        if not f.OpsUnchanged && f.OpsLength > 0 then
                            lastOpsBuf <- frameReply
                            lastOpsOff <- f.OpsOffset
                            lastOpsLen <- f.OpsLength
                        if lastOpsLen > 0 then
                            WebPaint.paint display lastOpsBuf lastOpsOff lastOpsLen 0.0 scrollYVal resolveImage |> ignore
                        presentLive surface chrome display.Frame |> ignore
                        putS "[WEB-LIVE] SCROLL y="; putd (int scrollYVal); nl ()
        let navigateLive (url: string) =
            closeActiveSession ()
            resetPageState ()
            putS "[WEB-LIVE] FETCH "; putS url; nl ()
            match fetchHttpFollow anchors nowSec url with
            | Error e ->
                putS "[WEB-LIVE] FETCH FAIL: "; putS e; nl ()
                BrowserChrome.commit chrome (BrowserChrome.active chrome) url "Fetch failed"
                presentLive surface chrome display.Frame |> ignore
            | Ok (finalUrl, status, _, body) ->
                putS "[WEB-LIVE] FETCHED url="; putS finalUrl; putS " status="; putd status; putS " bytes="; putd body.Length; nl ()
                match VmProbe.openSessionWithHost gate vmImg (Some engineQuery) logLine with
                | Error e ->
                    putS "[WEB-LIVE] VM OPEN FAIL: "; putS e; nl ()
                    BrowserChrome.commit chrome (BrowserChrome.active chrome) finalUrl "VM open failed"
                    presentLive surface chrome display.Frame |> ignore
                | Ok sess ->
                    let mutable keepSession = false
                    let openReq = encodeOpenDoc finalUrl body (float winW) (float viewH) 1.0
                    match VmProbe.callSession sess openReq 2000000 with
                    | Error e ->
                        putS "[WEB-LIVE] OPEN FAIL: "; putS e; nl ()
                    | Ok (openReply, openSys) ->
                        let openTag = if openReply.Length > 0 then int openReply.[0] else -1
                        putS "[WEB-LIVE] OPENED status="; putd openTag; putS " syscalls="; putd openSys; nl ()
                        if openTag = 0 then
                            let mutable instMore = false
                            match VmProbe.callSession sess (encodeFinishInstall 0) 2000000 with
                            | Error e ->
                                putS "[WEB-LIVE] INSTALL FAIL: "; putS e; nl ()
                            | Ok (instReply, instSys) ->
                                instMore <- instReply.Length >= 2 && instReply.[0] = 0uy && instReply.[1] <> 0uy
                                putS "[WEB-LIVE] INSTALLED more="; putd (if instMore then 1 else 0); putS " syscalls="; putd instSys; nl ()
                                if instReply.Length > 0 && instReply.[0] <> 0uy then
                                    let struct (instErr, _) = vmRdString instReply 1
                                    putS "[WEB-LIVE] INSTALL ERR: "; putS instErr; nl ()
                            let mutable turns = 0
                            while instMore && turns < 16 do
                                match VmProbe.callSession sess (encodeTurn ()) 500000 with
                                | Ok (tr, _) -> instMore <- tr.Length >= 2 && tr.[0] = 0uy && tr.[1] <> 0uy
                                | Error _ -> instMore <- false
                                turns <- turns + 1
                            let mutable frameResult : Result<byte[] * int, string> = Error "not rendered"
                            let mutable renderPass = 0
                            let mutable settleMore = true
                            while settleMore && renderPass < 4 do
                                subresourceChanged <- false
                                frameResult <- VmProbe.callSession sess (encodeRenderFrame (float winW) (float viewH) 1.0 0.0 0.0) 2000000
                                settleMore <- subresourceChanged && (match frameResult with Ok _ -> true | Error _ -> false)
                                renderPass <- renderPass + 1
                            match frameResult with
                            | Error e ->
                                putS "[WEB-LIVE] RENDER FAIL: "; putS e; nl ()
                            | Ok (frameReply, frameSys) ->
                                match decodeFrameReply frameReply with
                                | Error e ->
                                    putS "[WEB-LIVE] DECODE FAIL: "; putS e; nl ()
                                | Ok f ->
                                    display.Background <- Rbt.Renderer.Types.Color.rgba f.BgR f.BgG f.BgB f.BgA
                                    let resolveImage id =
                                        if id >= 1 && id <= decodedImages.Count then Some decodedImages.[id - 1] else None
                                    if not f.OpsUnchanged && f.OpsLength > 0 then
                                        lastOpsBuf <- frameReply
                                        lastOpsOff <- f.OpsOffset
                                        lastOpsLen <- f.OpsLength
                                    let paintOk =
                                        if f.OpsUnchanged || f.OpsLength <= 0 then true
                                        else WebPaint.paint display frameReply f.OpsOffset f.OpsLength 0.0 0.0 resolveImage
                                    BrowserChrome.commit chrome (BrowserChrome.active chrome) finalUrl f.Title
                                    presentLive surface chrome display.Frame |> ignore
                                    keepSession <- true
                                    putS "[WEB-LIVE] RENDERED url="; putS finalUrl
                                    putS " title=\""; putS f.Title
                                    putS "\" ops_bytes="; putd f.OpsLength
                                    putS " imgs="; putd decodedImages.Count
                                    putS " syscalls="; putd frameSys
                                    putS " paint_ok="; putd (if paintOk then 1 else 0)
                                    nl ()
                        else
                            let struct (errMsg, _) = vmRdString openReply 1
                            putS "[WEB-LIVE] OPEN ERR: "; putS errMsg; nl ()
                    if keepSession then
                        activeSess <- Some sess
                    else
                        VmProbe.closeSession sess
        if ok && initialUrl <> "" then
            navigateLive initialUrl
        let mutable running = true
        while ok && running do
            let input = RawSurface.poll surface
            let scalar = input.Scalar
            if scalar < 0 || scalar = 0x06000000 then
                running <- false
            elif scalar <> 0 then
                let consumed = BrowserChrome.input chrome scalar input.Mods
                if consumed && BrowserChrome.dirty chrome then
                    ok <- presentLive surface chrome display.Frame
                if (not consumed) && scalar >>> 24 = 4 then
                    let raw = scalar &&& 0xFFF
                    let delta = if raw >= 2048 then raw - 4096 else raw
                    if delta <> 0 then
                        let nextY = max 0.0 (min 1048576.0 (scrollY + float delta * 48.0))
                        if nextY <> scrollY then
                            scrollY <- nextY
                            renderAtScroll scrollY
                elif scalar >>> 16 = 0x101 then
                    let keyCode = scalar &&& 0xFFFF
                    if (not consumed) || keyCode = 109 || keyCode = 104 then
                        let pageStep = float (max 120 (viewH - 60))
                        let nextY =
                            match keyCode with
                            | 109 -> scrollY + pageStep
                            | 104 -> max 0.0 (scrollY - pageStep)
                            | 108 -> scrollY + 64.0
                            | 103 -> max 0.0 (scrollY - 64.0)
                            | _ -> scrollY
                        let clampedY = max 0.0 (min 1048576.0 nextY)
                        if clampedY <> scrollY then
                            scrollY <- clampedY
                            renderAtScroll scrollY
            match BrowserChrome.take chrome with
            | Some action when action.Kind = BrowserChrome.Navigate || action.Kind = BrowserChrome.Reload ->
                navigateLive action.Url
            | _ -> ()
            if navRing <> 0 && running then
                let mutable navVal = trySync (Recv navRing)
                while navVal <> NOT_READY && navVal <> RING_CLOSED && navVal > 0 && running do
                    match navVal with
                    | 1 -> navigateLive "http://10.0.100.20:8080/"
                    | 2 -> navigateLive "https://www.sqlite.org/"
                    | 3 -> navigateLive "https://xkcd.com/"
                    | _ -> ()
                    navVal <- trySync (Recv navRing)
        closeActiveSession ()
        BrowserChrome.dispose chrome
        RawSurface.retire surface
        netCloseEndpoint netEp
    if fontPack <> noFrozenBuf then bufFrozenRelease fontPack
    if caBuf <> noFrozenBuf then bufFrozenRelease caBuf
    bufFrozenRelease vmImg

let startVmLiveSized gate epoch port netFactory caBuf fontPack vmImage initialUrl winW winH navRing =
    let abort child =
        endpointAbort child
        bufFrozenReclaim vmImage child
        if caBuf <> noFrozenBuf then bufFrozenReclaim caBuf child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
    let id =
        spawnWithWiring "browser-vm" 0 (heapSize 67108864L<bytes>) 524288L<bytes>
            (fun child ->
                let bound = gpuBindPort port child
                let ep = netWebDelegate netFactory child
                if not (gpuPortAvailable bound) || not (netEndpointValid ep) || not (bufFrozenShare vmImage child) then None
                elif caBuf <> noFrozenBuf && not (bufFrozenShare caBuf child) then
                    bufFrozenReclaim vmImage child
                    None
                elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then
                    bufFrozenReclaim vmImage child
                    if caBuf <> noFrozenBuf then bufFrozenReclaim caBuf child
                    None
                else Some (gate, epoch, bound, ep, caBuf, fontPack, vmImage, initialUrl, winW, winH, navRing)) runVmLive abort
    if int64 id = 0L then
        gpuClosePort port
        putS "[WEB-LIVE] FAIL wiring\n"
    id

let startVmLive gate epoch port netFactory caBuf fontPack vmImage initialUrl =
    startVmLiveSized gate epoch port netFactory caBuf fontPack vmImage initialUrl 800 590 0

