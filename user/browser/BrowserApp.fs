module BrowserApp

#if !HOST_TEST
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
let private read port wake (buffer: byte[]) start count =
    let limit = deadlineInMs 15000L<ms>
    let mutable i = start
    while i < count && not (deadlinePassed limit) do
        let status = ioRd8 port uartLsr
        if status &&& 0x1E <> 0 then i <- count + 1
        elif status &&& 1 = 0 then syncUntil wake limit |> ignore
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

let private inputLoop surface initial send =
    let mutable ok = initial
    if ok then putS "[WEB] ready\n"
    let mutable running = true
    while running && ok do
        let input = RawSurface.pollUntil surface deadlineNever
        match input.Scalar with
        | -1 | 0x06000000 | 0x01010001 -> running <- false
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
    let scene = BrowserPaint.create RawSurface.slotCount
    let buffer = Array.zeroCreate<byte> 4100
    let greeting = match profile with None -> 63 | Some p -> 128 + p.Side
    if image = noFrozenBuf then
        let serial = ioPortOf 0x2F8
        uartInitOn serial
        ioapicInit ()
        let irq = irqWaitAlloc ()
        if ioapicRouteIsa 3 (int (irqWaitVector irq)) bspLapicId = 0 then
            irqWaitFree irq true |> ignore
            putS "[WEB] COM2 IRQ unavailable\n"
            false
        else
            let wake = WaitIrq irq
            ioWr8 serial uartFcr 0x07 // RX trigger at one byte, including short headers
            ioWr8 serial uartMcr 0x0B // OUT2 gates the PC UART interrupt
            ioWr8 serial uartIer 0x05 // RX and line status
            let send request =
                ioWr8 serial uartThr request
                if not (read serial wake buffer 0 4) then false
                else
                    let size = BrowserPaint.frameSize buffer
                    size >= 8 && size <= buffer.Length && read serial wake buffer 4 size &&
                    frame scene buffer size profile (present surface) (request = greeting && greeting >= 128)
            let ok = inputLoop surface (send greeting) (fun c _ -> send c)
            ioWr8 serial uartIer 0
            ioWr8 serial uartMcr 0x03
            ioapicWrite (0x10 + (acpiIsoGsi.[3] - acpiIoapicGsiBase) * 2) 0x10000
            irqWaitFree irq true |> ignore
            ok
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
// Live Ring-3 Document VM Browser (HTTP/HTTPS -> UserProcess -> WebPaint -> GPU)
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

[<Literal>]
let private HttpShmThresholdBytes = 4096

[<Literal>]
let private HttpMaxHeaderBytes = 65536

type private HttpBody =
    | InlineBody of byte[]
    | ShmBody of cap: Shm.ShmCap * len: int

let private releaseHttpBody (b: HttpBody) : unit =
    match b with
    | InlineBody _ -> ()
    | ShmBody (cap, _) -> Shm.release cap

let private httpBodyLen (b: HttpBody) : int =
    match b with
    | InlineBody bytes -> bytes.Length
    | ShmBody (_, len) -> len

let private httpBodyToBytes (b: HttpBody) : byte[] =
    match b with
    | InlineBody bytes -> bytes
    | ShmBody (cap, len) ->
        if len <= 0 then [||]
        else
            let out = Array.zeroCreate<byte> len
            match Shm.readBytes cap 0L out 0 len with
            | Shm.Ok () -> out
            | Shm.Err _ -> [||]

let private sealBytesToHttpBody (shmDomainOpt: UserProcess.Domain option) (bytes: byte[]) : HttpBody =
    if bytes.Length < HttpShmThresholdBytes then InlineBody bytes
    else
        match shmDomainOpt with
        | None -> InlineBody bytes
        | Some dom ->
            let pages = (bytes.Length + 4095) / 4096
            match Shm.create dom pages Shm.fullRights with
            | Shm.Err _ -> InlineBody bytes
            | Shm.Ok cap ->
                match Shm.writeBytes cap 0L bytes 0 bytes.Length with
                | Shm.Err _ ->
                    Shm.release cap
                    InlineBody bytes
                | Shm.Ok () ->
                    match Shm.seal cap, Shm.attenuateReadOnly cap with
                    | Shm.Ok (), Shm.Ok roCap ->
                        Shm.release cap
                        ShmBody (roCap, bytes.Length)
                    | _, Shm.Ok roCap ->
                        Shm.release roCap
                        Shm.release cap
                        InlineBody bytes
                    | _, Shm.Err _ ->
                        Shm.release cap
                        InlineBody bytes

let private parseAsciiContentLength (buf: byte[]) (start: int) (len: int) : int =
    let mutable v = 0L
    let mutable hasDigit = false
    let mutable ok = true
    let mutable i = 0
    while ok && i < len do
        let b = int buf.[start + i]
        if b >= 48 && b <= 57 then
            hasDigit <- true
            v <- v * 10L + int64 (b - 48)
            if v > 2147483647L then ok <- false
        elif b = 32 || b = 9 then ()
        else ok <- false
        i <- i + 1
    if ok && hasDigit then int v else -1

let private fetchHttpOnceWith (shmDomainOpt: UserProcess.Domain option) (anchors: Fsssl.X509.Certificate list) (nowSec: unit -> int64) (maxBytes: int) (url: string) : Result<int * string option * string * HttpBody, string> =
    match parseUrlParts url with
    | None -> Error ("bad url: " + url)
    | Some (isHttps, host, port, path, authority) ->
        if isHttps && anchors.IsEmpty then Error "https requires CA trust anchors"
        else
            let ip = WebNet.resolve host
            let sock = if ip = 0 then -1 else WebNet.connect ip port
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
                    let readChunk (dst: byte[]) =
                        match tlsOpt with
                        | Some c -> WebTls.read true c dst 0 dst.Length
                        | None -> WebNet.recv sock dst 0 dst.Length
                    let chunk = Array.zeroCreate<byte> 16384
                    let hdrRaw = ResizeArray<byte>()
                    let mutable hdrEnd = -1
                    let mutable reading = sendOk
                    let hdrCap = min maxBytes HttpMaxHeaderBytes
                    while reading && hdrEnd < 0 && hdrRaw.Count < hdrCap do
                        let n = readChunk chunk
                        if n <= 0 then reading <- false
                        else
                            for i = 0 to n - 1 do hdrRaw.Add chunk.[i]
                            let curLen = hdrRaw.Count
                            // Search newly added tail (with 3-byte overlap) for \r\n\r\n.
                            let mutable p = max 0 (curLen - n - 3)
                            while hdrEnd < 0 && p + 3 < curLen do
                                if hdrRaw.[p] = 13uy && hdrRaw.[p + 1] = 10uy && hdrRaw.[p + 2] = 13uy && hdrRaw.[p + 3] = 10uy then
                                    hdrEnd <- p
                                p <- p + 1
                    let result =
                        if hdrEnd < 0 then
                            Error "truncated HTTP response"
                        else
                            let hdrData = Array.zeroCreate<byte> hdrRaw.Count
                            for i = 0 to hdrRaw.Count - 1 do hdrData.[i] <- hdrRaw.[i]
                            let mutable status = 0
                            let mutable sp = 0
                            while sp < hdrEnd && hdrData.[sp] <> 32uy do sp <- sp + 1
                            if sp + 3 < hdrEnd then
                                status <- (int hdrData.[sp + 1] - 48) * 100 + (int hdrData.[sp + 2] - 48) * 10 + (int hdrData.[sp + 3] - 48)
                            let mutable isChunked = false
                            let mutable contentLength = -1
                            let mutable location : string option = None
                            let mutable contentType = ""
                            let mutable pos = 0
                            while pos < hdrEnd && hdrData.[pos] <> 10uy do pos <- pos + 1
                            if pos < hdrEnd then pos <- pos + 1
                            while pos < hdrEnd do
                                let mutable lineEnd = pos
                                while lineEnd < hdrEnd && hdrData.[lineEnd] <> 10uy do lineEnd <- lineEnd + 1
                                let trimEnd = if lineEnd > pos && hdrData.[lineEnd - 1] = 13uy then lineEnd - 1 else lineEnd
                                let mutable colon = pos
                                while colon < trimEnd && hdrData.[colon] <> 58uy do colon <- colon + 1
                                if colon < trimEnd then
                                    let nameLen = colon - pos
                                    let mutable vStart = colon + 1
                                    while vStart < trimEnd && (hdrData.[vStart] = 32uy || hdrData.[vStart] = 9uy) do vStart <- vStart + 1
                                    let vLen = trimEnd - vStart
                                    if matchAsciiCI hdrData pos nameLen "location" then
                                        location <- Some (sliceStr hdrData vStart vLen)
                                    elif matchAsciiCI hdrData pos nameLen "content-type" then
                                        contentType <- sliceStr hdrData vStart vLen
                                    elif matchAsciiCI hdrData pos nameLen "transfer-encoding" then
                                        if bufContainsCI hdrData vStart vLen "chunked" then isChunked <- true
                                    elif matchAsciiCI hdrData pos nameLen "content-length" then
                                        contentLength <- parseAsciiContentLength hdrData vStart vLen
                                pos <- lineEnd + 1
                            let bodyStart = hdrEnd + 4
                            let preLen = hdrData.Length - bodyStart
                            // Zero-copy streaming path: Content-Length known and >= 4 KiB -> stream directly into ShmCap.
                            let streamedBodyOpt : HttpBody option =
                                if not isChunked && contentLength >= HttpShmThresholdBytes && contentLength <= maxBytes then
                                    match shmDomainOpt with
                                    | None -> None
                                    | Some dom ->
                                        let pages = (contentLength + 4095) / 4096
                                        match Shm.create dom pages Shm.fullRights with
                                        | Shm.Err _ -> None
                                        | Shm.Ok cap ->
                                            let mutable bodyPos = 0
                                            let mutable writeOk = true
                                            if preLen > 0 then
                                                let take = min preLen contentLength
                                                match Shm.writeBytes cap 0L hdrData bodyStart take with
                                                | Shm.Ok () -> bodyPos <- take
                                                | Shm.Err _ -> writeOk <- false
                                            while writeOk && reading && bodyPos < contentLength do
                                                let n = readChunk chunk
                                                if n <= 0 then reading <- false
                                                else
                                                    let take = min n (contentLength - bodyPos)
                                                    match Shm.writeBytes cap (int64 bodyPos) chunk 0 take with
                                                    | Shm.Ok () -> bodyPos <- bodyPos + take
                                                    | Shm.Err _ -> writeOk <- false
                                            if not writeOk then
                                                Shm.release cap
                                                None
                                            else
                                                match Shm.seal cap, Shm.attenuateReadOnly cap with
                                                | Shm.Ok (), Shm.Ok roCap ->
                                                    Shm.release cap
                                                    Some (ShmBody (roCap, bodyPos))
                                                | _, Shm.Ok roCap ->
                                                    Shm.release roCap
                                                    Shm.release cap
                                                    None
                                                | _, Shm.Err _ ->
                                                    Shm.release cap
                                                    None
                                else
                                    None
                            let httpBody =
                                match streamedBodyOpt with
                                | Some sb -> sb
                                | None ->
                                    let bodyRaw = ResizeArray<byte>()
                                    for i = bodyStart to hdrData.Length - 1 do bodyRaw.Add hdrData.[i]
                                    let bodyCap =
                                        if not isChunked && contentLength >= 0 && contentLength <= maxBytes then contentLength
                                        else maxBytes
                                    while reading && bodyRaw.Count < bodyCap do
                                        let n = readChunk chunk
                                        if n <= 0 then reading <- false
                                        else
                                            let take = min n (bodyCap - bodyRaw.Count)
                                            for i = 0 to take - 1 do bodyRaw.Add chunk.[i]
                                    let bodyBytes =
                                        if isChunked then
                                            let rawArr = bodyRaw.ToArray()
                                            decodeChunked rawArr 0 rawArr.Length
                                        else
                                            bodyRaw.ToArray()
                                    sealBytesToHttpBody shmDomainOpt bodyBytes
                            Ok (status, location, contentType, httpBody)
                    match tlsOpt with
                    | Some c -> WebTls.close c
                    | None -> ()
                    WebNet.close sock
                    result

let private fetchHttpFollowWith (shmDomainOpt: UserProcess.Domain option) (anchors: Fsssl.X509.Certificate list) (nowSec: unit -> int64) (maxBytes: int) (originCheck: (string -> bool) option) (onBlocked: (string -> unit) option) (startUrl: string) : Result<string * int * string * HttpBody, string> =
    let mutable cur = startUrl
    let mutable hops = 0
    let mutable result : Result<string * int * string * HttpBody, string> = Error "too many redirects"
    let mutable done_ = false
    while not done_ && hops < 6 do
        let allowed =
            match originCheck with
            | None -> true
            | Some fn -> fn cur
        if not allowed then
            match onBlocked with
            | Some logFn -> logFn cur
            | None -> ()
            result <- Error ("blocked cross-origin url: " + cur)
            done_ <- true
        else
            match fetchHttpOnceWith shmDomainOpt anchors nowSec maxBytes cur with
            | Error e -> result <- Error e; done_ <- true
            | Ok (status, locOpt, contentType, body) ->
                if (status = 301 || status = 302 || status = 303 || status = 307 || status = 308) && locOpt.IsSome then
                    releaseHttpBody body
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

let private fetchHttpFollow anchors nowSec originCheck onBlocked startUrl =
    match fetchHttpFollowWith None anchors nowSec (2 * 1024 * 1024) originCheck onBlocked startUrl with
    | Ok (u, s, ct, body) -> Ok (u, s, ct, httpBodyToBytes body)
    | Error e -> Error e

let private fetchSubresourceFollowShm shmDomainOpt anchors nowSec originCheck onBlocked startUrl =
    fetchHttpFollowWith shmDomainOpt anchors nowSec (4 * 1024 * 1024) originCheck onBlocked startUrl

let private fetchSubresourceFollow anchors nowSec originCheck onBlocked startUrl =
    match fetchSubresourceFollowShm None anchors nowSec originCheck onBlocked startUrl with
    | Ok (u, s, ct, body) -> Ok (u, s, ct, httpBodyToBytes body)
    | Error e -> Error e

let private presentPixels surface (bar: Rbt.Renderer.Types.Framebuffer) (fb: Rbt.Renderer.Types.Framebuffer) =
    RawSurface.presentWith surface (fun h length ->
        let mutable pos = 0
        let split = bar.W * bar.H
        let bodyEnd = split + fb.W * fb.H
        let barPx = bar.Px
        let bodyPx = fb.Px
        while pos < length do
            let n = min (length - pos) (bufSpan h pos)
            let p = bufAtPtr h pos n
            let first = pos / 4
            let count = n / 4
            let mutable i = 0
            // Region 1: top chrome bar (branchless 2-pixel 64-bit stores)
            if first < split then
                let barEnd = min count (split - first)
                while i + 1 < barEnd do
                    let lo = uint64 (barPx.[first + i] &&& 0xFFFFFFu)
                    let hi = uint64 (barPx.[first + i + 1] &&& 0xFFFFFFu)
                    kWr64 p (i * 4<bytes>) (int64 (lo ||| (hi <<< 32)))
                    i <- i + 2
                if i < barEnd then
                    kWr32 p (i * 4<bytes>) (int (barPx.[first + i] &&& 0xFFFFFFu))
                    i <- i + 1
            // Region 2: page framebuffer body (branchless 2-pixel 64-bit stores)
            let bodyStop = min count (max i (bodyEnd - first))
            while i + 1 < bodyStop do
                let bi = first + i - split
                let lo = uint64 (bodyPx.[bi] &&& 0xFFFFFFu)
                let hi = uint64 (bodyPx.[bi + 1] &&& 0xFFFFFFu)
                kWr64 p (i * 4<bytes>) (int64 (lo ||| (hi <<< 32)))
                i <- i + 2
            if i < bodyStop then
                kWr32 p (i * 4<bytes>) (int (bodyPx.[first + i - split] &&& 0xFFFFFFu))
                i <- i + 1
            // Region 3: trailing white fill via bulk kFill32
            if i < count then
                kFill32 (kAdd p (i * 4<bytes>)) (count - i) 0xFFFFFF
            pos <- pos + n
        true)

let private presentLive surface chrome (fb: Rbt.Renderer.Types.Framebuffer) =
    presentPixels surface (BrowserChrome.paint chrome) fb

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

// ============================================================================
// Reusable Browser Shell Library API (FullChrome / MinimalPwaChrome / Chromeless)
// ============================================================================

type ChromeMode =
    | FullChrome
    | MinimalPwaChrome of title: string * originBadge: string
    | Chromeless

type NavigationPolicy =
    { AllowNavigation: string -> bool
      AllowSubresource: string -> bool
      OnBlockedNavigation: string -> unit }

type ShellConfig =
    { Chrome: ChromeMode
      Policy: NavigationPolicy
      InitialUrl: string
      StorageVfsRoot: string
      ProfileId: string
      Generation: int
      WinW: int
      WinH: int
      NavRing: int
      PwaInstaller: AppManager.Client option }

type ShellSpawnSpec =
    { Chrome: ChromeMode
      OriginAllowlist: string[] option
      InitialUrl: string
      StorageVfsRoot: string
      ProfileId: string
      Generation: int
      WinW: int
      WinH: int
      NavRing: int
      PwaInstaller: AppManager.Client option }

let private intToDecimalStr (v: int) : string =
    if v = 0 then "0"
    else
        let neg = v < 0
        let mutable n = if neg then -(int64 v) else int64 v
        let digits = Array.zeroCreate<char> 24
        let mutable count = 0
        while n > 0L do
            digits.[count] <- char (48 + int (n % 10L))
            count <- count + 1
            n <- n / 10L
        let outLen = count + (if neg then 1 else 0)
        let chars = Array.zeroCreate<char> outLen
        let mutable pos = 0
        if neg then
            chars.[0] <- '-'
            pos <- 1
        for i = count - 1 downto 0 do
            chars.[pos] <- digits.[i]
            pos <- pos + 1
        System.String(chars)

let private copyStrings (items: string[]) : string[] =
    if items.Length = 0 then [||]
    else Array.sub items 0 items.Length

let defaultOpenPolicy : NavigationPolicy =
    { AllowNavigation = fun _ -> true
      AllowSubresource = fun _ -> true
      OnBlockedNavigation = fun _ -> () }

let pwaOriginPolicy (allowedOrigins: string[]) : NavigationPolicy =
    let frozenOrigins = copyStrings allowedOrigins
    let allow (url: string) =
        AppRunner.checkPwaOriginAllowed frozenOrigins url
    let onBlocked (url: string) =
        putS "[PWA] blocked cross-origin url="; putS url; nl ()
    { AllowNavigation = allow
      AllowSubresource = allow
      OnBlockedNavigation = onBlocked }

let pwaOriginBadge (allowedOrigins: string[]) : string =
    if allowedOrigins.Length = 0 then "offline (reset)"
    else
        match AppRunner.parseOriginStrict allowedOrigins.[0] with
        | AppRunner.Ok norm ->
            if allowedOrigins.Length = 1 then norm
            else norm + " (+" + intToDecimalStr (allowedOrigins.Length - 1) + ")"
        | AppRunner.Err _ -> "untrusted"

[<Literal>]
let private PwaBarH = 30

[<Literal>]
let private PwaReloadW = 60

[<Literal>]
let private PwaReloadH = 22

[<Literal>]
let private PwaReloadPadR = 8

let private pwaReloadRect (winW: int) : struct (int * int * int * int) =
    let rx = max 0 (winW - PwaReloadW - PwaReloadPadR)
    let ry = (PwaBarH - PwaReloadH) / 2
    struct (rx, ry, PwaReloadW, PwaReloadH)

let private inPwaReloadBtn (winW: int) (x: int) (y: int) : bool =
    let struct (rx, ry, rw, rh) = pwaReloadRect winW
    x >= rx && x < rx + rw && y >= ry && y < ry + rh

let private paintMinimalBar
    (fb: Rbt.Renderer.Types.Framebuffer)
    (title: string)
    (originBadge: string)
    (statusText: string)
    (hasOrigins: bool)
    (regFonts: Rbt.Renderer.Text.FontData list)
    (boldFonts: Rbt.Renderer.Text.FontData list) =
    let w = fb.W
    // Match desktop Wisp/Atrium/Tk8.6 light gray chrome (App.Shell.Controls.theme).
    let bg = Rbt.Renderer.Types.Color.rgb 242uy 242uy 242uy
    let topHi = Rbt.Renderer.Types.Color.rgb 255uy 255uy 255uy
    let border = Rbt.Renderer.Types.Color.rgb 168uy 168uy 168uy
    let pillBg = Rbt.Renderer.Types.Color.rgb 252uy 252uy 252uy
    let btnBg = Rbt.Renderer.Types.Color.rgb 252uy 252uy 252uy
    let btnHi = Rbt.Renderer.Types.Color.rgb 255uy 255uy 255uy
    let btnBdr = Rbt.Renderer.Types.Color.rgb 168uy 168uy 168uy
    let fgMain = Rbt.Renderer.Types.Color.rgb 32uy 32uy 32uy
    let fgMuted = Rbt.Renderer.Types.Color.rgb 80uy 80uy 80uy
    let fgWarn = Rbt.Renderer.Types.Color.rgb 168uy 40uy 40uy
    let dotCol =
        if hasOrigins then Rbt.Renderer.Types.Color.rgb 42uy 128uy 74uy
        else Rbt.Renderer.Types.Color.rgb 168uy 40uy 40uy
    let fillRectI x y rw rh c =
        Rbt.Renderer.FillRect(Rbt.Renderer.Types.rect (float x) (float y) (float rw) (float rh), c)
    let drawStr fonts size x baseY col (s: string) =
        if s.Length > 0 then
            let runs = Rbt.Renderer.Text.layoutWithFallback fonts size s
            Rbt.Renderer.Raster.dispatch fb (Rbt.Renderer.DrawGlyphs(Rbt.Renderer.Types.vec2 x baseY, runs, Rbt.Renderer.Types.Solid col))
    Rbt.Renderer.Raster.dispatch fb (fillRectI 0 0 w PwaBarH bg)
    Rbt.Renderer.Raster.dispatch fb (fillRectI 0 0 w 1 topHi)
    Rbt.Renderer.Raster.dispatch fb (fillRectI 0 (PwaBarH - 1) w 1 border)
    let struct (rx, ry, rw, rh) = pwaReloadRect w
    let titleText = if title.Length > 28 then title.Substring(0, 25) + "..." else title
    let titleX = 10.0
    drawStr boldFonts 12.5 titleX 20.0 fgMain titleText
    let titleW =
        match boldFonts with
        | f :: _ -> Rbt.Renderer.Text.measureWidth f 12.5 titleText
        | [] -> float (titleText.Length * 7)
    let pillX = int titleX + int titleW + 10
    let maxPillRight = rx - 8
    if pillX + 48 < maxPillRight then
        let availW = maxPillRight - pillX
        let badgeText =
            if originBadge.Length > 48 then originBadge.Substring(0, 45) + "..." else originBadge
        let badgeW =
            match regFonts with
            | f :: _ -> Rbt.Renderer.Text.measureWidth f 11.0 badgeText
            | [] -> float (badgeText.Length * 6)
        let pillW = min availW (int badgeW + 26)
        let pillY = 4
        let pillH = 22
        Rbt.Renderer.Raster.dispatch fb (fillRectI pillX pillY pillW pillH border)
        Rbt.Renderer.Raster.dispatch fb (fillRectI (pillX + 1) (pillY + 1) (pillW - 2) (pillH - 2) pillBg)
        Rbt.Renderer.Raster.dispatch fb (fillRectI (pillX + 7) (pillY + 8) 6 6 dotCol)
        drawStr regFonts 11.0 (float (pillX + 18)) 19.0 (if hasOrigins then fgMuted else fgWarn) badgeText
    if statusText.Length > 0 then
        let stW =
            match regFonts with
            | f :: _ -> Rbt.Renderer.Text.measureWidth f 11.0 statusText
            | [] -> float (statusText.Length * 6)
        let stX = float rx - stW - 10.0
        if stX > float (pillX + 40) then
            drawStr regFonts 11.0 stX 19.0 fgWarn statusText
    Rbt.Renderer.Raster.dispatch fb (fillRectI rx ry rw rh btnBdr)
    Rbt.Renderer.Raster.dispatch fb (fillRectI (rx + 1) (ry + 1) (rw - 2) (rh - 2) btnBg)
    Rbt.Renderer.Raster.dispatch fb (fillRectI (rx + 1) (ry + 1) (rw - 2) 1 btnHi)
    Rbt.Renderer.Raster.dispatch fb (fillRectI (rx + 1) (ry + 1) 1 (rh - 2) btnHi)
    let reloadLbl = "Reload"
    let lblW =
        match regFonts with
        | f :: _ -> Rbt.Renderer.Text.measureWidth f 11.5 reloadLbl
        | [] -> 36.0
    drawStr regFonts 11.5 (float rx + (float rw - lblW) / 2.0) (float ry + 15.0) fgMain reloadLbl

type private InstallablePwa =
    { AppId: string
      Name: string
      StartUrl: string
      Origin: string }

let private findSubstrCI (hay: string) (start: int) (needle: string) : int =
    if needle.Length = 0 then start
    else
        let limit = hay.Length - needle.Length
        let mutable found = -1
        let mutable i = start
        while found < 0 && i <= limit do
            let mutable ok = true
            let mutable j = 0
            while ok && j < needle.Length do
                if asciiLower (int hay.[i + j]) <> asciiLower (int needle.[j]) then ok <- false
                j <- j + 1
            if ok then found <- i
            i <- i + 1
        found

let private extractAttrCI (tag: string) (attrName: string) : string option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < tag.Length do
        while i < tag.Length && (tag.[i] = ' ' || tag.[i] = '\t' || tag.[i] = '\n' || tag.[i] = '\r') do i <- i + 1
        let nameStart = i
        while i < tag.Length && tag.[i] <> '=' && tag.[i] <> ' ' && tag.[i] <> '\t' && tag.[i] <> '>' && tag.[i] <> '/' do i <- i + 1
        let nameLen = i - nameStart
        while i < tag.Length && (tag.[i] = ' ' || tag.[i] = '\t') do i <- i + 1
        if i < tag.Length && tag.[i] = '=' then
            i <- i + 1
            while i < tag.Length && (tag.[i] = ' ' || tag.[i] = '\t') do i <- i + 1
            let value =
                if i < tag.Length && (tag.[i] = '"' || tag.[i] = '\'') then
                    let q = tag.[i]
                    i <- i + 1
                    let vStart = i
                    while i < tag.Length && tag.[i] <> q do i <- i + 1
                    let s = tag.Substring(vStart, i - vStart)
                    if i < tag.Length then i <- i + 1
                    s
                else
                    let vStart = i
                    while i < tag.Length && tag.[i] <> ' ' && tag.[i] <> '\t' && tag.[i] <> '>' do i <- i + 1
                    tag.Substring(vStart, i - vStart)
            if nameLen = attrName.Length then
                let mutable eq = true
                let mutable k = 0
                while eq && k < nameLen do
                    if asciiLower (int tag.[nameStart + k]) <> asciiLower (int attrName.[k]) then eq <- false
                    k <- k + 1
                if eq then found <- Some value
        else
            i <- i + 1
    found

let private extractManifestHref (html: string) : string option =
    let mutable found = None
    let mutable pos = 0
    while found.IsNone && pos < html.Length do
        let idx = findSubstrCI html pos "<link"
        if idx < 0 then pos <- html.Length
        else
            let endIdx = html.IndexOf('>', idx)
            if endIdx < 0 then pos <- html.Length
            else
                let tag = html.Substring(idx + 5, endIdx - idx - 5)
                match extractAttrCI tag "rel", extractAttrCI tag "href" with
                | Some rel, Some href when href.Length > 0 && findSubstrCI rel 0 "manifest" >= 0 ->
                    found <- Some href
                | _ -> ()
                pos <- endIdx + 1
    found

let private extractJsonStringField (json: string) (key: string) : string option =
    let needle = "\"" + key + "\""
    let mutable found = None
    let mutable pos = 0
    while found.IsNone && pos < json.Length do
        let idx = json.IndexOf(needle, pos)
        if idx < 0 then pos <- json.Length
        else
            let mutable i = idx + needle.Length
            while i < json.Length && (json.[i] = ' ' || json.[i] = '\t' || json.[i] = '\r' || json.[i] = '\n') do i <- i + 1
            if i < json.Length && json.[i] = ':' then
                i <- i + 1
                while i < json.Length && (json.[i] = ' ' || json.[i] = '\t' || json.[i] = '\r' || json.[i] = '\n') do i <- i + 1
                if i < json.Length && json.[i] = '"' then
                    i <- i + 1
                    let sb = System.Text.StringBuilder()
                    let mutable stop = false
                    while not stop && i < json.Length do
                        let ch = json.[i]
                        if ch = '\\' && i + 1 < json.Length then
                            sb.Append(json.[i + 1]) |> ignore
                            i <- i + 2
                        elif ch = '"' then
                            stop <- true
                        else
                            sb.Append(ch) |> ignore
                            i <- i + 1
                    if stop && sb.Length > 0 then found <- Some (sb.ToString())
            pos <- idx + needle.Length
    found

let private resolveAgainst (baseUrl: string) (refUrl: string) : string =
    if refUrl.StartsWith("http://") || refUrl.StartsWith("https://") then refUrl
    else
        match parseUrlParts baseUrl with
        | Some (isHttps, _, _, _, authority) ->
            let scheme = if isHttps then "https://" else "http://"
            if refUrl.StartsWith("//") then (if isHttps then "https:" else "http:") + refUrl
            elif refUrl.StartsWith("/") then scheme + authority + refUrl
            elif refUrl.StartsWith("./") then scheme + authority + "/" + refUrl.Substring(2)
            else scheme + authority + "/" + refUrl
        | None -> refUrl

let private slugifyPwaId (raw: string) : string =
    let sb = System.Text.StringBuilder()
    sb.Append("pwa:") |> ignore
    let mutable lastDash = true
    for i = 0 to raw.Length - 1 do
        let c = asciiLower (int raw.[i])
        if (c >= 97 && c <= 122) || (c >= 48 && c <= 57) then
            sb.Append(char c) |> ignore
            lastDash <- false
        elif not lastDash && sb.Length < 40 then
            sb.Append('-') |> ignore
            lastDash <- true
    let mutable s = sb.ToString()
    while s.Length > 4 && s.[s.Length - 1] = '-' do s <- s.Substring(0, s.Length - 1)
    if s.Length <= 4 then "pwa:app" else s

let private bytesToUtf8Chunked (buf: byte[]) (maxLen: int) : string =
    let total = min buf.Length maxLen
    if total <= 4096 then sliceStr buf 0 total
    else
        let sb = System.Text.StringBuilder()
        let mutable off = 0
        while off < total do
            let n = min 4096 (total - off)
            sb.Append(sliceStr buf off n) |> ignore
            off <- off + n
        sb.ToString()

let private discoverManifestPwa anchors nowSec (finalUrl: string) (body: byte[]) : InstallablePwa option =
    let html = bytesToUtf8Chunked body 65536
    match extractManifestHref html, AppRunner.extractOrigin finalUrl with
    | Some href, AppRunner.Ok pageOrigin ->
        let manifestUrl = resolveAgainst finalUrl href
        if not (AppRunner.checkPwaOriginAllowed [| pageOrigin |] manifestUrl) then
            putS "[WEB-LIVE] PWA manifest cross-origin skipped: "; putS manifestUrl; nl ()
            None
        else
            match fetchSubresourceFollow anchors nowSec (Some (AppRunner.checkPwaOriginAllowed [| pageOrigin |])) None manifestUrl with
            | Ok (finalManifestUrl, st, _, mBody) when st >= 200 && st < 300 && mBody.Length > 0 ->
                let json = bytesToUtf8Chunked mBody 32768
                let nameOpt =
                    match extractJsonStringField json "short_name" with
                    | Some s -> Some s
                    | None -> extractJsonStringField json "name"
                match nameOpt with
                | None ->
                    putS "[WEB-LIVE] PWA manifest missing name: "; putS finalManifestUrl; nl ()
                    None
                | Some name ->
                    let startRaw = extractJsonStringField json "start_url" |> Option.defaultValue "/"
                    let startUrl = resolveAgainst finalManifestUrl startRaw
                    if not (AppRunner.checkPwaOriginAllowed [| pageOrigin |] startUrl) then
                        putS "[WEB-LIVE] PWA manifest start_url cross-origin: "; putS startUrl; nl ()
                        None
                    else
                        let idSeed = extractJsonStringField json "id" |> Option.defaultValue name
                        let appId = slugifyPwaId idSeed
                        Some { AppId = appId; Name = name; StartUrl = startUrl; Origin = pageOrigin }
            | Ok (_, st, _, _) ->
                putS "[WEB-LIVE] PWA manifest HTTP status="; putd st; nl ()
                None
            | Error e ->
                putS "[WEB-LIVE] PWA manifest fetch failed: "; putS e; nl ()
                None
    | _ -> None
#endif

// ============================================================================
// Pure Document VM Host Query Engine (VmWire / IdbWire / CanvasWire / Cookies)
// Zero module-level mutables; compiles cleanly under both rbtc --kernel and
// HOST_TEST (dotnet fsi --define:HOST_TEST).
// ============================================================================

[<Literal>]
let SubresourceMaxBytes = 4 * 1024 * 1024

[<Literal>]
let FetchedCacheCap = 256

[<Literal>]
let DecodedImagesCap = 64

[<Literal>]
let ImageCacheCap = 256

let private imageCacheGet (cache: ResizeArray<string * (byte[] * byte[] option)>) (url: string) : (byte[] * byte[] option) option =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < cache.Count do
        let (u, _) = cache.[i]
        if u = url then idx <- i
        i <- i + 1
    if idx < 0 then None
    else
        let entry = cache.[idx]
        if idx < cache.Count - 1 then
            cache.RemoveAt idx
            cache.Add entry
        Some (snd entry)

let private imageCachePut (cap: int) (cache: ResizeArray<string * (byte[] * byte[] option)>) (url: string) (value: byte[] * byte[] option) : unit =
    if cap > 0 then
        let mutable idx = -1
        let mutable i = 0
        while idx < 0 && i < cache.Count do
            let (u, _) = cache.[i]
            if u = url then idx <- i
            i <- i + 1
        if idx >= 0 then
            cache.RemoveAt idx
        while cache.Count >= cap do
            cache.RemoveAt 0
        cache.Add (url, value)

[<Literal>]
let MaxVmTurns = 64

[<Literal>]
let MaxRenderPasses = 8

[<Literal>]
let MaxRandomBytes = 65536

[<Literal>]
let MaxDecompressBytes = 16 * 1024 * 1024

[<Literal>]
let MaxCanvasDim = 4096

[<Literal>]
let MaxCanvasPixels = 4 * 1024 * 1024

[<Literal>]
let IdbQueryTag = 40

[<Literal>]
let CanvasQueryTag = 27

[<Literal>]
let CanvasReadPixelsTag = 28

[<Literal>]
let CanvasToDataUrlTag = 29

[<Literal>]
let RandomBytesQueryTag = 204

[<Literal>]
let CookieQueryTag = 205

[<Literal>]
let DecompressQueryTag = 206

[<Literal>]
let IdbOpOpen = 1
[<Literal>]
let IdbOpDeleteDatabase = 2
[<Literal>]
let IdbOpClose = 3
[<Literal>]
let IdbOpBegin = 4
[<Literal>]
let IdbOpCommit = 5
[<Literal>]
let IdbOpAbort = 6
[<Literal>]
let IdbOpCreateStore = 7
[<Literal>]
let IdbOpDeleteStore = 8
[<Literal>]
let IdbOpPut = 9
[<Literal>]
let IdbOpGenerateKey = 10
[<Literal>]
let IdbOpGetAll = 11
[<Literal>]
let IdbOpCount = 12
[<Literal>]
let IdbOpDelete = 13
[<Literal>]
let IdbOpClear = 14
[<Literal>]
let IdbOpCursor = 15
[<Literal>]
let IdbOpDatabases = 16
[<Literal>]
let IdbOpStorageGet = 17
[<Literal>]
let IdbOpStorageSet = 18
[<Literal>]
let IdbOpStorageRemove = 19
[<Literal>]
let IdbOpStorageClear = 20
[<Literal>]
let IdbOpStorageLength = 21
[<Literal>]
let IdbOpStorageKey = 22
[<Literal>]
let IdbOpStorageKeys = 23
[<Literal>]
let IdbOpStorageSync = 24

[<Literal>]
let IdbStorageQuota = 5242880

[<Literal>]
let IdbModeReadOnly = 0
[<Literal>]
let IdbModeReadWrite = 1
[<Literal>]
let IdbModeVersionChange = 2

[<Literal>]
let IdbWhatKeys = 0
[<Literal>]
let IdbWhatValues = 1
[<Literal>]
let IdbWhatRecords = 2

[<Literal>]
let IdbDirNext = 0
[<Literal>]
let IdbDirPrev = 1

[<Literal>]
let IdbReplyOk = 9
[<Literal>]
let IdbReplyError = 41

// ---- Pure string helpers (zero BCL beyond char[]/System.String) -------------

let private hAsciiLowerChar (c: char) : char =
    let n = int c
    if n >= 65 && n <= 90 then char (n + 32) else c

let private hAsciiLower (s: string) : string =
    let chars = Array.zeroCreate<char> s.Length
    for i = 0 to s.Length - 1 do
        chars.[i] <- hAsciiLowerChar s.[i]
    System.String(chars)

let private hIsSpace (c: char) : bool =
    c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\f'

let private hTrim (s: string) : string =
    let mutable a = 0
    let mutable b = s.Length - 1
    while a <= b && hIsSpace s.[a] do a <- a + 1
    while b >= a && hIsSpace s.[b] do b <- b - 1
    if a = 0 && b = s.Length - 1 then s
    elif a > b then ""
    else s.Substring(a, b - a + 1)

let private hFindChar (s: string) (ch: char) (start: int) : int =
    let mutable found = -1
    let mutable i = max 0 start
    while found < 0 && i < s.Length do
        if s.[i] = ch then found <- i
        i <- i + 1
    found

let private hFindLastChar (s: string) (ch: char) : int =
    let mutable found = -1
    let mutable i = s.Length - 1
    while found < 0 && i >= 0 do
        if s.[i] = ch then found <- i
        i <- i - 1
    found

let private hStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

let private hEndsWith (s: string) (suffix: string) : bool =
    if s.Length < suffix.Length then false
    else
        let baseIdx = s.Length - suffix.Length
        let mutable ok = true
        let mutable i = 0
        while ok && i < suffix.Length do
            if s.[baseIdx + i] <> suffix.[i] then ok <- false
            i <- i + 1
        ok

let private hSplitChar (s: string) (sep: char) : string list =
    let out = ResizeArray<string>()
    let mutable start = 0
    let mutable i = 0
    while i < s.Length do
        if s.[i] = sep then
            out.Add (s.Substring(start, i - start))
            start <- i + 1
        i <- i + 1
    out.Add (s.Substring(start, s.Length - start))
    let mutable res = []
    for k = out.Count - 1 downto 0 do
        res <- out.[k] :: res
    res

let private hCompareUtf16 (a: string) (b: string) : int =
    let n = min a.Length b.Length
    let mutable i = 0
    while i < n && a.[i] = b.[i] do i <- i + 1
    if i < n then (if int a.[i] < int b.[i] then -1 else 1)
    elif a.Length = b.Length then 0
    elif a.Length < b.Length then -1
    else 1

let private hParseIntStrict (s: string) : int option =
    if s.Length = 0 then None
    else
        let mutable i = 0
        let neg = s.[0] = '-'
        if neg || s.[0] = '+' then i <- 1
        if i >= s.Length then None
        else
            let mutable v = 0L
            let mutable ok = true
            while ok && i < s.Length do
                let c = int s.[i]
                if c >= 48 && c <= 57 then
                    v <- v * 10L + int64 (c - 48)
                    if v > 2147483648L then ok <- false
                else ok <- false
                i <- i + 1
            if not ok then None
            else
                let signed = if neg then -v else v
                if signed < -2147483648L || signed > 2147483647L then None
                else Some (int signed)

let private hParseFloatPrefix (s: string) : (float * string) option =
    let t = hTrim s
    if t.Length = 0 then None
    else
        let mutable i = 0
        let mutable neg = false
        if t.[i] = '-' then neg <- true; i <- i + 1
        elif t.[i] = '+' then i <- i + 1
        let mutable value = 0.0
        let mutable digits = 0
        while i < t.Length && t.[i] >= '0' && t.[i] <= '9' do
            value <- value * 10.0 + float (int t.[i] - 48)
            digits <- digits + 1
            i <- i + 1
        if i < t.Length && t.[i] = '.' then
            i <- i + 1
            let mutable place = 0.1
            while i < t.Length && t.[i] >= '0' && t.[i] <= '9' do
                value <- value + float (int t.[i] - 48) * place
                place <- place * 0.1
                digits <- digits + 1
                i <- i + 1
        if digits = 0 then None
        else
            let signed = if neg then -value else value
            let unit = hTrim (hAsciiLower (t.Substring(i)))
            Some (signed, unit)

// ---- Pure VmWire reader / writer -------------------------------------------

type WireReader =
    { Data: byte[]
      mutable Pos: int }

let private wrRemaining (r: WireReader) = r.Data.Length - r.Pos

let private wrByte (r: WireReader) : Result<int, string> =
    if r.Pos >= r.Data.Length then Error "Truncated VM query"
    else
        let v = int r.Data.[r.Pos]
        r.Pos <- r.Pos + 1
        Ok v

let private wrInt (r: WireReader) : Result<int, string> =
    if r.Pos + 4 > r.Data.Length then Error "Truncated VM int"
    else
        let p = r.Pos
        let v =
            int r.Data.[p]
            ||| (int r.Data.[p + 1] <<< 8)
            ||| (int r.Data.[p + 2] <<< 16)
            ||| (int r.Data.[p + 3] <<< 24)
        r.Pos <- p + 4
        Ok v

let private wrFloat (r: WireReader) : Result<float, string> =
    if r.Pos + 8 > r.Data.Length then Error "Truncated VM float"
    else
        let p = r.Pos
        let mutable bits = 0L
        for shift = 0 to 7 do
            bits <- bits ||| (int64 r.Data.[p + shift] <<< (shift * 8))
        r.Pos <- p + 8
        Ok (System.BitConverter.Int64BitsToDouble bits)

let private wrBool (r: WireReader) : Result<bool, string> =
    match wrByte r with
    | Error e -> Error e
    | Ok 0 -> Ok false
    | Ok 1 -> Ok true
    | Ok _ -> Error "Invalid wire boolean"

let private wrBytes (r: WireReader) (count: int) : Result<byte[], string> =
    if count < 0 || count > wrRemaining r then Error "Truncated VM bytes"
    else
        let out = Array.zeroCreate<byte> count
        if count > 0 then
            Array.blit r.Data r.Pos out 0 count
            r.Pos <- r.Pos + count
        Ok out

let private wrByteArray (r: WireReader) : Result<byte[], string> =
    match wrInt r with
    | Error e -> Error e
    | Ok n -> wrBytes r n

let private wrString (r: WireReader) : Result<string, string> =
    match wrInt r with
    | Error e -> Error e
    | Ok count ->
        if count < 0 || count > wrRemaining r / 2 then Error "Truncated VM string"
        elif count = 0 then Ok ""
        else
            let chars = Array.zeroCreate<char> count
            let p = r.Pos
            for i = 0 to count - 1 do
                let lo = int r.Data.[p + i * 2]
                let hi = int r.Data.[p + i * 2 + 1]
                chars.[i] <- char (lo ||| (hi <<< 8))
            r.Pos <- p + count * 2
            Ok (System.String(chars))

let private hWrByte (buf: ResizeArray<byte>) (v: int) =
    buf.Add (byte (v &&& 0xFF))

let private hWrBool (buf: ResizeArray<byte>) (v: bool) =
    buf.Add (if v then 1uy else 0uy)

let private hWrI32 (buf: ResizeArray<byte>) (v: int) =
    buf.Add (byte (v &&& 0xFF))
    buf.Add (byte ((v >>> 8) &&& 0xFF))
    buf.Add (byte ((v >>> 16) &&& 0xFF))
    buf.Add (byte ((v >>> 24) &&& 0xFF))

let private hWrF64 (buf: ResizeArray<byte>) (v: float) =
    let bits = System.BitConverter.DoubleToInt64Bits v
    for shift = 0 to 7 do
        buf.Add (byte ((bits >>> (shift * 8)) &&& 0xFFL))

let private hWrUtf16 (buf: ResizeArray<byte>) (s: string) =
    hWrI32 buf s.Length
    for i = 0 to s.Length - 1 do
        let cu = int s.[i]
        buf.Add (byte (cu &&& 0xFF))
        buf.Add (byte ((cu >>> 8) &&& 0xFF))

let private hWrBytes (buf: ResizeArray<byte>) (bytes: byte[]) =
    for i = 0 to bytes.Length - 1 do
        buf.Add bytes.[i]

let private hWrByteArray (buf: ResizeArray<byte>) (bytes: byte[]) =
    hWrI32 buf bytes.Length
    hWrBytes buf bytes

let private hMakeVmError (msg: string) : byte[] * byte[] option =
    let out = ResizeArray<byte>()
    out.Add 2uy
    hWrUtf16 out msg
    (out.ToArray(), None)

let private hMakeTextReply (s: string) : byte[] * byte[] option =
    let out = ResizeArray<byte>()
    out.Add 1uy
    hWrUtf16 out s
    (out.ToArray(), None)

let private hMakeOkReply () : byte[] * byte[] option =
    ([| 9uy |], None)

let private hMakeBoolReply (tag: byte) (v: bool) : byte[] * byte[] option =
    ([| tag; (if v then 1uy else 0uy) |], None)

let private hMakeBodyReply (body: byte[]) : byte[] * byte[] option =
    ([| 10uy; 0uy; 0uy; 0uy; 0uy |], Some body)

let private hMakeUrlBodyReply (effectiveUrl: string) (body: byte[]) : byte[] * byte[] option =
    let out = ResizeArray<byte>()
    out.Add 10uy
    hWrI32 out 0
    hWrUtf16 out effectiveUrl
    (out.ToArray(), Some body)

// ---- Tag 17: URL component parsing -----------------------------------------

type private ParsedUrl =
    { Href: string
      Scheme: string
      Protocol: string
      Host: string
      Hostname: string
      Port: string
      Pathname: string
      Search: string
      Hash: string
      Origin: string }

let private hDefaultPort (scheme: string) : string =
    if scheme = "http" then "80"
    elif scheme = "https" then "443"
    elif scheme = "ws" then "80"
    elif scheme = "wss" then "443"
    elif scheme = "ftp" then "21"
    else ""

let private hIsSpecialScheme (scheme: string) : bool =
    scheme = "http" || scheme = "https" || scheme = "ws" || scheme = "wss" || scheme = "ftp"

let private hParseUrl (rawUrl: string) : ParsedUrl option =
    let url = hTrim rawUrl
    let colon = hFindChar url ':' 0
    if colon <= 0 then None
    else
        let scheme = hAsciiLower (url.Substring(0, colon))
        let protocol = scheme + ":"
        let mutable rest = url.Substring(colon + 1)
        let mutable hash = ""
        let hashIdx = hFindChar rest '#' 0
        if hashIdx >= 0 then
            let h = rest.Substring(hashIdx)
            hash <- if h.Length > 1 then h else ""
            rest <- rest.Substring(0, hashIdx)
        let mutable search = ""
        let qIdx = hFindChar rest '?' 0
        if qIdx >= 0 then
            let q = rest.Substring(qIdx)
            search <- if q.Length > 1 then q else ""
            rest <- rest.Substring(0, qIdx)
        if hStartsWith rest "//" then
            let afterSlashes = rest.Substring(2)
            let slashIdx = hFindChar afterSlashes '/' 0
            let authRaw = if slashIdx >= 0 then afterSlashes.Substring(0, slashIdx) else afterSlashes
            let pathRaw = if slashIdx >= 0 then afterSlashes.Substring(slashIdx) else ""
            let atIdx = hFindLastChar authRaw '@'
            let hostPort = if atIdx >= 0 then authRaw.Substring(atIdx + 1) else authRaw
            let hostname, port =
                if hStartsWith hostPort "[" then
                    let closeIdx = hFindChar hostPort ']' 0
                    if closeIdx < 0 then hAsciiLower hostPort, ""
                    else
                        let hn = hAsciiLower (hostPort.Substring(0, closeIdx + 1))
                        if closeIdx + 1 < hostPort.Length && hostPort.[closeIdx + 1] = ':' then
                            let pStr = hostPort.Substring(closeIdx + 2)
                            match hParseIntStrict pStr with
                            | Some p when p > 0 && p <= 65535 -> hn, pStr
                            | _ -> hn, ""
                        else hn, ""
                else
                    let lastColon = hFindLastChar hostPort ':'
                    if lastColon > 0 then
                        let hn = hAsciiLower (hostPort.Substring(0, lastColon))
                        let pStr = hostPort.Substring(lastColon + 1)
                        match hParseIntStrict pStr with
                        | Some p when p > 0 && p <= 65535 -> hn, pStr
                        | _ -> hAsciiLower hostPort, ""
                    else hAsciiLower hostPort, ""
            let effPort = if port = hDefaultPort scheme then "" else port
            let host = if effPort = "" then hostname else hostname + ":" + effPort
            let pathname =
                if pathRaw.Length > 0 then pathRaw
                elif hIsSpecialScheme scheme then "/"
                else ""
            let origin =
                if hIsSpecialScheme scheme && hostname.Length > 0 then protocol + "//" + host
                else "null"
            Some
                { Href = url
                  Scheme = scheme
                  Protocol = protocol
                  Host = host
                  Hostname = hostname
                  Port = effPort
                  Pathname = pathname
                  Search = search
                  Hash = hash
                  Origin = origin }
        else
            let pathname = rest
            Some
                { Href = url
                  Scheme = scheme
                  Protocol = protocol
                  Host = ""
                  Hostname = ""
                  Port = ""
                  Pathname = pathname
                  Search = search
                  Hash = hash
                  Origin = "null" }

let parseUrlComponent (url: string) (part: int) : string =
    if part = 1 then url
    else
        match hParseUrl url with
        | None -> ""
        | Some r ->
            match part with
            | 2 -> r.Protocol
            | 3 -> r.Host
            | 4 -> r.Hostname
            | 5 -> r.Port
            | 6 -> r.Pathname
            | 7 -> r.Search
            | 8 -> r.Hash
            | 9 -> r.Origin
            | 10 ->
                if r.Origin = "null" then ""
                else
                    match hParseUrl r.Origin with
                    | Some o -> o.Hostname
                    | None -> ""
            | _ -> ""

// ---- Tag 18: CSS media query evaluation ------------------------------------

let private hLengthToPx (raw: string) (vw: float) (vh: float) : float option =
    match hParseFloatPrefix raw with
    | None -> None
    | Some (v, unit) ->
        match unit with
        | "" when v = 0.0 -> Some 0.0
        | "px" -> Some v
        | "em" | "rem" -> Some (v * 16.0)
        | "pt" -> Some (v * (96.0 / 72.0))
        | "vw" -> Some (v * vw / 100.0)
        | "vh" -> Some (v * vh / 100.0)
        | _ -> None

let private hSplitAndClauses (s: string) : string list =
    let out = ResizeArray<string>()
    let mutable depth = 0
    let mutable start = 0
    let mutable i = 0
    while i < s.Length do
        let c = s.[i]
        if c = '(' then depth <- depth + 1
        elif c = ')' && depth > 0 then depth <- depth - 1
        elif depth = 0 && i + 3 <= s.Length then
            let isAnd =
                hAsciiLowerChar s.[i] = 'a'
                && hAsciiLowerChar s.[i + 1] = 'n'
                && hAsciiLowerChar s.[i + 2] = 'd'
                && (i = 0 || hIsSpace s.[i - 1] || s.[i - 1] = ')')
                && (i + 3 = s.Length || hIsSpace s.[i + 3] || s.[i + 3] = '(')
            if isAnd then
                out.Add (hTrim (s.Substring(start, i - start)))
                start <- i + 3
                i <- i + 2
        i <- i + 1
    out.Add (hTrim (s.Substring(start)))
    let mutable res = []
    for k = out.Count - 1 downto 0 do
        if out.[k].Length > 0 then res <- out.[k] :: res
    res

let private hEvalRange (name: string) (op: string) (rhs: string) (vw: float) (vh: float) : bool =
    let actual = if name = "width" then Some vw elif name = "height" then Some vh else None
    match actual, hLengthToPx rhs vw vh with
    | Some a, Some b ->
        match op with
        | ">=" -> a >= b
        | "<=" -> a <= b
        | ">" -> a > b
        | "<" -> a < b
        | "=" -> abs (a - b) < 0.001
        | _ -> false
    | _ -> false

let private hEvalMediaFeature (expr: string) (vw: float) (vh: float) : bool =
    let inner = hTrim (hAsciiLower expr)
    if inner.Length = 0 then false
    else
        let colon = hFindChar inner ':' 0
        if colon >= 0 then
            let name = hTrim (inner.Substring(0, colon))
            let valStr = hTrim (inner.Substring(colon + 1))
            match name with
            | "min-width" ->
                match hLengthToPx valStr vw vh with
                | Some px -> vw >= px
                | None -> false
            | "max-width" ->
                match hLengthToPx valStr vw vh with
                | Some px -> vw <= px
                | None -> false
            | "width" ->
                match hLengthToPx valStr vw vh with
                | Some px -> abs (vw - px) < 0.001
                | None -> false
            | "min-height" ->
                match hLengthToPx valStr vw vh with
                | Some px -> vh >= px
                | None -> false
            | "max-height" ->
                match hLengthToPx valStr vw vh with
                | Some px -> vh <= px
                | None -> false
            | "height" ->
                match hLengthToPx valStr vw vh with
                | Some px -> abs (vh - px) < 0.001
                | None -> false
            | "prefers-color-scheme" -> valStr = "light"
            | "prefers-reduced-motion" -> valStr = "no-preference"
            | "pointer" -> valStr = "fine"
            | "hover" -> valStr = "hover"
            | "orientation" -> if valStr = "landscape" then vw >= vh elif valStr = "portrait" then vh > vw else false
            | _ -> false
        else
            // Range comparisons like "width >= 640px" or bare boolean features
            let mutable opIdx = -1
            let mutable opStr = ""
            let mutable i = 0
            while opIdx < 0 && i < inner.Length do
                let c = inner.[i]
                if c = '>' || c = '<' || c = '=' then
                    opIdx <- i
                    if i + 1 < inner.Length && inner.[i + 1] = '=' then
                        opStr <- inner.Substring(i, 2)
                    else
                        opStr <- inner.Substring(i, 1)
                i <- i + 1
            if opIdx >= 0 then
                let lhs = hTrim (inner.Substring(0, opIdx))
                let rhs = hTrim (inner.Substring(opIdx + opStr.Length))
                if lhs = "width" || lhs = "height" then
                    hEvalRange lhs opStr rhs vw vh
                elif rhs = "width" || rhs = "height" then
                    let flipped =
                        match opStr with
                        | ">=" -> "<="
                        | "<=" -> ">="
                        | ">" -> "<"
                        | "<" -> ">"
                        | _ -> "="
                    hEvalRange rhs flipped lhs vw vh
                else false
            else
                match inner with
                | "color" | "hover" | "pointer" -> true
                | _ -> false

let private hEvalMediaBranch (branch: string) (vw: float) (vh: float) : bool =
    let t0 = hTrim branch
    if t0.Length = 0 then true
    else
        let low0 = hAsciiLower t0
        let negated, body =
            if hStartsWith low0 "not " then true, hTrim (t0.Substring(4))
            elif hStartsWith low0 "only " then false, hTrim (t0.Substring(5))
            else false, t0
        let clauses = hSplitAndClauses body
        let mutable ok = true
        for clause in clauses do
            if ok then
                let c = hTrim clause
                if c.Length >= 2 && c.[0] = '(' && c.[c.Length - 1] = ')' then
                    ok <- hEvalMediaFeature (c.Substring(1, c.Length - 2)) vw vh
                else
                    match hAsciiLower c with
                    | "all" | "screen" -> ()
                    | _ -> ok <- false
        if negated then not ok else ok

let evaluateMediaQuery (query: string) (width: float) (height: float) : bool =
    let t = hTrim query
    if t.Length = 0 then true
    else
        let branches = hSplitChar t ','
        let mutable matched = false
        for br in branches do
            if not matched && hEvalMediaBranch br width height then
                matched <- true
        matched

// ---- Tag 40: IdbWire + WebStorage (per-profile/per-shell isolated) ---------

type IdbKey =
    | KNumber of float
    | KDate of float
    | KString of string
    | KBinary of byte[]
    | KArray of IdbKey list

type IdbRange =
    { Lower: IdbKey option
      Upper: IdbKey option
      LowerOpen: bool
      UpperOpen: bool }

type IdbKeyPath =
    | NoKeyPath
    | PathString of string
    | PathList of string list

type IdbStoreSchema =
    { Name: string
      KeyPath: IdbKeyPath
      AutoIncrement: bool }

type IdbStoreSnapshot =
    { Schema: IdbStoreSchema
      mutable NextKey: float
      Records: ResizeArray<IdbKey * byte[]> }

type IdbDbState =
    { Namespace: string
      Origin: string
      Name: string
      mutable Version: int64
      Stores: ResizeArray<IdbStoreSnapshot> }

type IdbConnection =
    { Id: int
      Origin: string
      Name: string }

type IdbTx =
    { Id: int
      Conn: IdbConnection
      Mode: int
      Scope: string[]
      mutable Version: int64
      mutable Dirty: bool
      Stores: ResizeArray<IdbStoreSnapshot> }

type StorageAreaEntry =
    { Namespace: string
      Origin: string
      Entries: ResizeArray<string * string>
      mutable Units: int
      mutable Version: int64 }

type CookieEntry =
    { Host: string
      DomainAttr: bool
      Path: string
      Name: string
      Value: string
      Secure: bool
      HttpOnly: bool }

type CanvasSurface =
    { NodeId: int
      Width: int
      Height: int
      Fb: Rbt.Renderer.Types.Framebuffer }

type HostQueryState =
    { StorageNamespace: string
      LocalStorage: ResizeArray<StorageAreaEntry>
      SessionStorage: ResizeArray<StorageAreaEntry>
      IdbDatabases: ResizeArray<IdbDbState>
      IdbConnections: ResizeArray<IdbConnection>
      IdbTransactions: ResizeArray<IdbTx>
      Cookies: ResizeArray<CookieEntry>
      Canvases: ResizeArray<CanvasSurface>
      mutable NextIdbId: int
      mutable RngState: uint64
      mutable SubresourceChanged: bool
      FetchUrl: string -> Result<string * int * string * byte[], string>
      FillRandom: byte[] -> int -> bool
      ResolveExternalImage: int -> (int * int * Rbt.Renderer.Types.Framebuffer) option
      mutable ResolveCanvasFont: int -> Rbt.Renderer.Text.FontData option }

let createHostQueryState
    (storageNamespace: string)
    (fetchUrl: string -> Result<string * int * string * byte[], string>)
    (fillRandom: byte[] -> int -> bool)
    (resolveExternalImage: int -> (int * int * Rbt.Renderer.Types.Framebuffer) option)
    : HostQueryState =
    { StorageNamespace = storageNamespace
      LocalStorage = ResizeArray<StorageAreaEntry>()
      SessionStorage = ResizeArray<StorageAreaEntry>()
      IdbDatabases = ResizeArray<IdbDbState>()
      IdbConnections = ResizeArray<IdbConnection>()
      IdbTransactions = ResizeArray<IdbTx>()
      Cookies = ResizeArray<CookieEntry>()
      Canvases = ResizeArray<CanvasSurface>()
      NextIdbId = 0
      RngState = 0x9E3779B97F4A7C15UL
      SubresourceChanged = false
      FetchUrl = fetchUrl
      FillRandom = fillRandom
      ResolveExternalImage = resolveExternalImage
      ResolveCanvasFont = fun _ -> None }

let private hAllocId (st: HostQueryState) : int =
    st.NextIdbId <- st.NextIdbId + 1
    st.NextIdbId

let private idbKeyRank (k: IdbKey) =
    match k with
    | KNumber _ -> 0
    | KDate _ -> 1
    | KString _ -> 2
    | KBinary _ -> 3
    | KArray _ -> 4

let rec compareIdbKeys (a: IdbKey) (b: IdbKey) : int =
    let ra, rb = idbKeyRank a, idbKeyRank b
    if ra <> rb then (if ra < rb then -1 else 1)
    else
        match a, b with
        | KNumber x, KNumber y | KDate x, KDate y -> if x < y then -1 elif x > y then 1 else 0
        | KString x, KString y -> hCompareUtf16 x y
        | KBinary x, KBinary y ->
            let n = min x.Length y.Length
            let mutable i = 0
            while i < n && x.[i] = y.[i] do i <- i + 1
            if i < n then (if x.[i] < y.[i] then -1 else 1)
            elif x.Length = y.Length then 0
            elif x.Length < y.Length then -1
            else 1
        | KArray xs, KArray ys ->
            let rec walk xs ys =
                match xs, ys with
                | [], [] -> 0
                | [], _ -> -1
                | _, [] -> 1
                | x :: xr, y :: yr ->
                    let c = compareIdbKeys x y
                    if c <> 0 then c else walk xr yr
            walk xs ys
        | _ -> 0

let private idbRangeIncludes (range: IdbRange) (key: IdbKey) : bool =
    let above =
        match range.Lower with
        | None -> true
        | Some lo ->
            let c = compareIdbKeys key lo
            if range.LowerOpen then c > 0 else c >= 0
    let below =
        match range.Upper with
        | None -> true
        | Some hi ->
            let c = compareIdbKeys key hi
            if range.UpperOpen then c < 0 else c <= 0
    above && below

let rec private hWrIdbKey (buf: ResizeArray<byte>) (key: IdbKey) =
    match key with
    | KNumber n -> hWrByte buf 0; hWrF64 buf n
    | KDate n -> hWrByte buf 1; hWrF64 buf n
    | KString s -> hWrByte buf 2; hWrUtf16 buf s
    | KBinary b -> hWrByte buf 3; hWrByteArray buf b
    | KArray items ->
        hWrByte buf 4
        hWrI32 buf items.Length
        for item in items do hWrIdbKey buf item

let rec private hRdIdbKey (r: WireReader) : Result<IdbKey, string> =
    match wrByte r with
    | Error e -> Error e
    | Ok 0 ->
        match wrFloat r with
        | Error e -> Error e
        | Ok n -> Ok (KNumber n)
    | Ok 1 ->
        match wrFloat r with
        | Error e -> Error e
        | Ok n -> Ok (KDate n)
    | Ok 2 ->
        match wrString r with
        | Error e -> Error e
        | Ok s -> Ok (KString s)
    | Ok 3 ->
        match wrByteArray r with
        | Error e -> Error e
        | Ok b -> Ok (KBinary b)
    | Ok 4 ->
        match wrInt r with
        | Error e -> Error e
        | Ok n when n < 0 || n > wrRemaining r -> Error "Invalid IndexedDB array key length"
        | Ok n ->
            let mutable rev = []
            let mutable err : string option = None
            let mutable i = 0
            while err.IsNone && i < n do
                match hRdIdbKey r with
                | Ok k -> rev <- k :: rev
                | Error e -> err <- Some e
                i <- i + 1
            match err with
            | Some e -> Error e
            | None -> Ok (KArray (List.rev rev))
    | Ok _ -> Error "Invalid IndexedDB key tag"

let private hRdIdbKeyOption (r: WireReader) : Result<IdbKey option, string> =
    match wrByte r with
    | Error e -> Error e
    | Ok 0 -> Ok None
    | Ok 1 ->
        match hRdIdbKey r with
        | Error e -> Error e
        | Ok k -> Ok (Some k)
    | Ok _ -> Error "Invalid IndexedDB key option"

let private hRdIdbRange (r: WireReader) : Result<IdbRange, string> =
    match hRdIdbKeyOption r with
    | Error e -> Error e
    | Ok lo ->
        match hRdIdbKeyOption r with
        | Error e -> Error e
        | Ok hi ->
            match wrBool r, wrBool r with
            | Ok loOpen, Ok hiOpen ->
                Ok { Lower = lo; Upper = hi; LowerOpen = loOpen; UpperOpen = hiOpen }
            | Error e, _ -> Error e
            | _, Error e -> Error e

let private hWrIdbKeyPath (buf: ResizeArray<byte>) (kp: IdbKeyPath) =
    match kp with
    | NoKeyPath -> hWrByte buf 0
    | PathString s -> hWrByte buf 1; hWrUtf16 buf s
    | PathList items ->
        hWrByte buf 2
        hWrI32 buf items.Length
        for s in items do hWrUtf16 buf s

let private hRdIdbKeyPath (r: WireReader) : Result<IdbKeyPath, string> =
    match wrByte r with
    | Error e -> Error e
    | Ok 0 -> Ok NoKeyPath
    | Ok 1 ->
        match wrString r with
        | Error e -> Error e
        | Ok s -> Ok (PathString s)
    | Ok 2 ->
        match wrInt r with
        | Error e -> Error e
        | Ok n when n < 0 || n > wrRemaining r -> Error "Invalid IndexedDB key path length"
        | Ok n ->
            let mutable rev = []
            let mutable err : string option = None
            let mutable i = 0
            while err.IsNone && i < n do
                match wrString r with
                | Ok s -> rev <- s :: rev
                | Error e -> err <- Some e
                i <- i + 1
            match err with
            | Some e -> Error e
            | None -> Ok (PathList (List.rev rev))
    | Ok _ -> Error "Invalid IndexedDB key path tag"

let private hCloneStore (s: IdbStoreSnapshot) : IdbStoreSnapshot =
    let recs = ResizeArray<IdbKey * byte[]>()
    for i = 0 to s.Records.Count - 1 do
        let (k, v) = s.Records.[i]
        recs.Add (k, v)
    { Schema = s.Schema; NextKey = s.NextKey; Records = recs }

let private hCloneStores (src: ResizeArray<IdbStoreSnapshot>) : ResizeArray<IdbStoreSnapshot> =
    let dst = ResizeArray<IdbStoreSnapshot>()
    for i = 0 to src.Count - 1 do
        dst.Add (hCloneStore src.[i])
    dst

let private hFindDb (st: HostQueryState) (origin: string) (name: string) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < st.IdbDatabases.Count do
        let d = st.IdbDatabases.[i]
        if d.Namespace = st.StorageNamespace && d.Origin = origin && d.Name = name then idx <- i
        i <- i + 1
    idx

let private hFindStore (stores: ResizeArray<IdbStoreSnapshot>) (name: string) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < stores.Count do
        if stores.[i].Schema.Name = name then idx <- i
        i <- i + 1
    idx

let private hFindConn (st: HostQueryState) (id: int) : IdbConnection option =
    let mutable found = None
    let mutable i = 0
    while found.IsNone && i < st.IdbConnections.Count do
        if st.IdbConnections.[i].Id = id then found <- Some st.IdbConnections.[i]
        i <- i + 1
    found

let private hFindTx (st: HostQueryState) (id: int) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < st.IdbTransactions.Count do
        if st.IdbTransactions.[i].Id = id then idx <- i
        i <- i + 1
    idx

let private hScopeContains (scope: string[]) (name: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < scope.Length do
        if scope.[i] = name then found <- true
        i <- i + 1
    found

let private hPutRecordSorted (recs: ResizeArray<IdbKey * byte[]>) (key: IdbKey) (value: byte[]) (noOverwrite: bool) : Result<unit, string * string> =
    let mutable i = 0
    let mutable cmp = 1
    while i < recs.Count && cmp > 0 do
        let (ek, _) = recs.[i]
        cmp <- compareIdbKeys key ek
        if cmp > 0 then i <- i + 1
    if i < recs.Count && cmp = 0 then
        if noOverwrite then Error ("ConstraintError", "A record with the key already exists.")
        else
            recs.[i] <- (key, value)
            Ok ()
    else
        recs.Insert(i, (key, value))
        Ok ()

let private hIdbErrorReply (name: string) (msg: string) : byte[] * byte[] option =
    let out = ResizeArray<byte>()
    hWrByte out IdbReplyError
    hWrUtf16 out name
    hWrUtf16 out msg
    (out.ToArray(), None)

let private hFindOrCreateStorageArea (st: HostQueryState) (transient: bool) (origin: string) : StorageAreaEntry =
    let list = if transient then st.SessionStorage else st.LocalStorage
    let mutable found : StorageAreaEntry option = None
    let mutable i = 0
    while found.IsNone && i < list.Count do
        let a = list.[i]
        if a.Namespace = st.StorageNamespace && a.Origin = origin then found <- Some a
        i <- i + 1
    match found with
    | Some a -> a
    | None ->
        let a =
            { Namespace = st.StorageNamespace
              Origin = origin
              Entries = ResizeArray<string * string>()
              Units = 0
              Version = 0L }
        list.Add a
        a

let private hStorageFindKey (area: StorageAreaEntry) (key: string) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < area.Entries.Count do
        let (k, _) = area.Entries.[i]
        if k = key then idx <- i
        i <- i + 1
    idx

let private hExecWebStorage (st: HostQueryState) (op: int) (r: WireReader) : Result<byte[] * byte[] option, string> =
    match wrBool r, wrString r with
    | Error e, _ -> Error e
    | _, Error e -> Error e
    | Ok transient, Ok origin ->
        if origin = "" || origin = "null" then
            Ok (hIdbErrorReply "SecurityError" "Storage requires a non-opaque origin.")
        else
            let area = hFindOrCreateStorageArea st transient origin
            let out = ResizeArray<byte>()
            hWrByte out IdbReplyOk
            match op with
            | IdbOpStorageGet ->
                match wrString r with
                | Error e -> Error e
                | Ok key ->
                    let idx = hStorageFindKey area key
                    if idx >= 0 then
                        let (_, v) = area.Entries.[idx]
                        hWrBool out true
                        hWrUtf16 out v
                    else hWrBool out false
                    Ok (out.ToArray(), None)
            | IdbOpStorageSet ->
                match wrString r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok key, Ok value ->
                    let idx = hStorageFindKey area key
                    let oldUnits =
                        if idx >= 0 then
                            let (ok, ov) = area.Entries.[idx]
                            ok.Length + ov.Length
                        else 0
                    let nextUnits = area.Units - oldUnits + key.Length + value.Length
                    if nextUnits > IdbStorageQuota then
                        Ok (hIdbErrorReply "QuotaExceededError" "The storage quota was exceeded.")
                    else
                        if idx >= 0 then
                            let (_, ov) = area.Entries.[idx]
                            if ov <> value then
                                area.Entries.[idx] <- (key, value)
                                area.Units <- nextUnits
                                area.Version <- area.Version + 1L
                        else
                            let mutable ins = 0
                            while ins < area.Entries.Count && hCompareUtf16 (fst area.Entries.[ins]) key < 0 do
                                ins <- ins + 1
                            area.Entries.Insert(ins, (key, value))
                            area.Units <- nextUnits
                            area.Version <- area.Version + 1L
                        hWrF64 out (float area.Version)
                        Ok (out.ToArray(), None)
            | IdbOpStorageRemove ->
                match wrString r with
                | Error e -> Error e
                | Ok key ->
                    let idx = hStorageFindKey area key
                    if idx >= 0 then
                        let (ok, ov) = area.Entries.[idx]
                        area.Entries.RemoveAt idx
                        area.Units <- max 0 (area.Units - (ok.Length + ov.Length))
                        area.Version <- area.Version + 1L
                    hWrF64 out (float area.Version)
                    Ok (out.ToArray(), None)
            | IdbOpStorageClear ->
                if area.Entries.Count > 0 then
                    area.Entries.Clear()
                    area.Units <- 0
                    area.Version <- area.Version + 1L
                hWrF64 out (float area.Version)
                Ok (out.ToArray(), None)
            | IdbOpStorageLength ->
                hWrI32 out area.Entries.Count
                Ok (out.ToArray(), None)
            | IdbOpStorageKey ->
                match wrInt r with
                | Error e -> Error e
                | Ok index ->
                    if index >= 0 && index < area.Entries.Count then
                        let (k, _) = area.Entries.[index]
                        hWrBool out true
                        hWrUtf16 out k
                    else hWrBool out false
                    Ok (out.ToArray(), None)
            | IdbOpStorageKeys ->
                hWrI32 out area.Entries.Count
                for i = 0 to area.Entries.Count - 1 do
                    hWrUtf16 out (fst area.Entries.[i])
                Ok (out.ToArray(), None)
            | IdbOpStorageSync ->
                match wrFloat r with
                | Error e -> Error e
                | Ok knownVersion ->
                    let upToDate = knownVersion >= 0.0 && int64 knownVersion = area.Version
                    hWrBool out upToDate
                    hWrF64 out (float area.Version)
                    if not upToDate then
                        hWrI32 out area.Entries.Count
                        for i = 0 to area.Entries.Count - 1 do
                            let (k, v) = area.Entries.[i]
                            hWrUtf16 out k
                            hWrUtf16 out v
                    Ok (out.ToArray(), None)
            | _ -> Error "Unknown Web Storage operation"

let private hExecIdbQuery (st: HostQueryState) (r: WireReader) : byte[] * byte[] option =
    let reply =
        match wrByte r with
        | Error e -> Error e
        | Ok op when op >= IdbOpStorageGet && op <= IdbOpStorageSync ->
            hExecWebStorage st op r
        | Ok op ->
            let out = ResizeArray<byte>()
            hWrByte out IdbReplyOk
            let maxGenKey = 9007199254740992.0
            let getTxStore (tx: IdbTx) (storeName: string) : Result<IdbStoreSnapshot, string * string> =
                if tx.Mode <> IdbModeVersionChange && not (hScopeContains tx.Scope storeName) then
                    Error ("NotFoundError", "The object store is not in the transaction's scope.")
                else
                    let idx = hFindStore tx.Stores storeName
                    if idx < 0 then Error ("NotFoundError", "No object store with that name.")
                    else Ok tx.Stores.[idx]
            match op with
            | IdbOpOpen ->
                match wrString r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok origin, Ok name ->
                    let dbIdx = hFindDb st origin name
                    let ver, stores =
                        if dbIdx >= 0 then
                            let db = st.IdbDatabases.[dbIdx]
                            db.Version, db.Stores
                        else 0L, ResizeArray<IdbStoreSnapshot>()
                    let conn = { Id = hAllocId st; Origin = origin; Name = name }
                    st.IdbConnections.Add conn
                    hWrI32 out conn.Id
                    hWrF64 out (float ver)
                    hWrI32 out stores.Count
                    for i = 0 to stores.Count - 1 do
                        let s = stores.[i].Schema
                        hWrUtf16 out s.Name
                        hWrIdbKeyPath out s.KeyPath
                        hWrBool out s.AutoIncrement
                    Ok (out.ToArray(), None)
            | IdbOpDeleteDatabase ->
                match wrString r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok origin, Ok name ->
                    let dbIdx = hFindDb st origin name
                    let ver =
                        if dbIdx >= 0 then
                            let v = st.IdbDatabases.[dbIdx].Version
                            st.IdbDatabases.RemoveAt dbIdx
                            v
                        else 0L
                    hWrF64 out (float ver)
                    Ok (out.ToArray(), None)
            | IdbOpClose ->
                match wrInt r with
                | Error e -> Error e
                | Ok cid ->
                    let mutable i = st.IdbConnections.Count - 1
                    while i >= 0 do
                        if st.IdbConnections.[i].Id = cid then st.IdbConnections.RemoveAt i
                        i <- i - 1
                    let mutable j = st.IdbTransactions.Count - 1
                    while j >= 0 do
                        if st.IdbTransactions.[j].Conn.Id = cid then st.IdbTransactions.RemoveAt j
                        j <- j - 1
                    Ok (out.ToArray(), None)
            | IdbOpBegin ->
                match wrInt r, wrByte r, wrInt r with
                | Error e, _, _ -> Error e
                | _, Error e, _ -> Error e
                | _, _, Error e -> Error e
                | Ok _, Ok _, Ok sc when sc < 0 || sc > wrRemaining r -> Error "Invalid IndexedDB scope length"
                | Ok cid, Ok mode, Ok sc ->
                    let scope = Array.zeroCreate<string> sc
                    let mutable err : string option = None
                    let mutable k = 0
                    while err.IsNone && k < sc do
                        match wrString r with
                        | Ok s -> scope.[k] <- s
                        | Error e -> err <- Some e
                        k <- k + 1
                    match err, wrFloat r with
                    | Some e, _ -> Error e
                    | _, Error e -> Error e
                    | None, Ok newVer ->
                        match hFindConn st cid with
                        | None -> Ok (hIdbErrorReply "InvalidStateError" "The database connection is closing.")
                        | Some conn ->
                            let dbIdx = hFindDb st conn.Origin conn.Name
                            let curVer, curStores =
                                if dbIdx >= 0 then
                                    let db = st.IdbDatabases.[dbIdx]
                                    db.Version, db.Stores
                                else 0L, ResizeArray<IdbStoreSnapshot>()
                            let mutable missingStore = false
                            if mode <> IdbModeVersionChange then
                                for s in scope do
                                    if hFindStore curStores s < 0 then missingStore <- true
                            if missingStore then
                                Ok (hIdbErrorReply "NotFoundError" "No object store with that name.")
                            elif mode = IdbModeVersionChange && (newVer < 1.0 || newVer <= float curVer) then
                                Ok (hIdbErrorReply "VersionError" "The requested version is less than the existing version.")
                            else
                                let txVer = if mode = IdbModeVersionChange then int64 newVer else curVer
                                let tx =
                                    { Id = hAllocId st
                                      Conn = conn
                                      Mode = mode
                                      Scope = scope
                                      Version = txVer
                                      Dirty = (mode = IdbModeVersionChange)
                                      Stores = hCloneStores curStores }
                                st.IdbTransactions.Add tx
                                hWrI32 out tx.Id
                                Ok (out.ToArray(), None)
            | IdbOpCommit ->
                match wrInt r with
                | Error e -> Error e
                | Ok txId ->
                    let idx = hFindTx st txId
                    if idx < 0 then
                        Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        st.IdbTransactions.RemoveAt idx
                        if tx.Dirty then
                            let dbIdx = hFindDb st tx.Conn.Origin tx.Conn.Name
                            if dbIdx >= 0 then
                                let db = st.IdbDatabases.[dbIdx]
                                db.Version <- tx.Version
                                db.Stores.Clear()
                                for i = 0 to tx.Stores.Count - 1 do
                                    db.Stores.Add (hCloneStore tx.Stores.[i])
                            elif tx.Mode = IdbModeVersionChange then
                                let db =
                                    { Namespace = st.StorageNamespace
                                      Origin = tx.Conn.Origin
                                      Name = tx.Conn.Name
                                      Version = tx.Version
                                      Stores = hCloneStores tx.Stores }
                                st.IdbDatabases.Add db
                        Ok (out.ToArray(), None)
            | IdbOpAbort ->
                match wrInt r with
                | Error e -> Error e
                | Ok txId ->
                    let idx = hFindTx st txId
                    if idx >= 0 then st.IdbTransactions.RemoveAt idx
                    Ok (out.ToArray(), None)
            | IdbOpCreateStore ->
                match wrInt r, wrString r, hRdIdbKeyPath r, wrBool r with
                | Error e, _, _, _ -> Error e
                | _, Error e, _, _ -> Error e
                | _, _, Error e, _ -> Error e
                | _, _, _, Error e -> Error e
                | Ok txId, Ok name, Ok kp, Ok autoInc ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode <> IdbModeVersionChange then
                            Ok (hIdbErrorReply "InvalidStateError" "Not in a versionchange transaction.")
                        elif hFindStore tx.Stores name >= 0 then
                            Ok (hIdbErrorReply "ConstraintError" "An object store with that name already exists.")
                        else
                            tx.Stores.Add
                                { Schema = { Name = name; KeyPath = kp; AutoIncrement = autoInc }
                                  NextKey = 1.0
                                  Records = ResizeArray<IdbKey * byte[]>() }
                            tx.Dirty <- true
                            Ok (out.ToArray(), None)
            | IdbOpDeleteStore ->
                match wrInt r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok txId, Ok name ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode <> IdbModeVersionChange then
                            Ok (hIdbErrorReply "InvalidStateError" "Not in a versionchange transaction.")
                        else
                            let si = hFindStore tx.Stores name
                            if si < 0 then Ok (hIdbErrorReply "NotFoundError" "No object store with that name.")
                            else
                                tx.Stores.RemoveAt si
                                tx.Dirty <- true
                                Ok (out.ToArray(), None)
            | IdbOpGenerateKey ->
                match wrInt r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok txId, Ok name ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode = IdbModeReadOnly then Ok (hIdbErrorReply "ReadOnlyError" "The transaction is read-only.")
                        else
                            match getTxStore tx name with
                            | Error (en, em) -> Ok (hIdbErrorReply en em)
                            | Ok s ->
                                if not s.Schema.AutoIncrement then Ok (hIdbErrorReply "DataError" "The object store has no key generator.")
                                elif s.NextKey > maxGenKey then Ok (hIdbErrorReply "ConstraintError" "The key generator has reached its maximum.")
                                else
                                    let k = s.NextKey
                                    s.NextKey <- k + 1.0
                                    tx.Dirty <- true
                                    hWrIdbKey out (KNumber k)
                                    Ok (out.ToArray(), None)
            | IdbOpPut ->
                match wrInt r, wrString r, hRdIdbKeyOption r, wrByteArray r, wrBool r with
                | Error e, _, _, _, _ -> Error e
                | _, Error e, _, _, _ -> Error e
                | _, _, Error e, _, _ -> Error e
                | _, _, _, Error e, _ -> Error e
                | _, _, _, _, Error e -> Error e
                | Ok txId, Ok name, Ok keyOpt, Ok value, Ok noOverwrite ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode = IdbModeReadOnly then Ok (hIdbErrorReply "ReadOnlyError" "The transaction is read-only.")
                        else
                            match getTxStore tx name with
                            | Error (en, em) -> Ok (hIdbErrorReply en em)
                            | Ok s ->
                                let keyRes =
                                    match keyOpt with
                                    | Some k -> Ok k
                                    | None ->
                                        if not s.Schema.AutoIncrement then Error ("DataError", "No key was given and the object store has no key generator.")
                                        elif s.NextKey > maxGenKey then Error ("ConstraintError", "The key generator has reached its maximum.")
                                        else
                                            let gen = s.NextKey
                                            s.NextKey <- gen + 1.0
                                            Ok (KNumber gen)
                                match keyRes with
                                | Error (en, em) -> Ok (hIdbErrorReply en em)
                                | Ok k ->
                                    match hPutRecordSorted s.Records k value noOverwrite with
                                    | Error (en, em) -> Ok (hIdbErrorReply en em)
                                    | Ok () ->
                                        tx.Dirty <- true
                                        hWrIdbKey out k
                                        Ok (out.ToArray(), None)
            | IdbOpGetAll ->
                match wrInt r, wrString r, hRdIdbRange r, wrInt r, wrByte r with
                | Error e, _, _, _, _ -> Error e
                | _, Error e, _, _, _ -> Error e
                | _, _, Error e, _, _ -> Error e
                | _, _, _, Error e, _ -> Error e
                | _, _, _, _, Error e -> Error e
                | Ok txId, Ok name, Ok range, Ok count, Ok what ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        match getTxStore tx name with
                        | Error (en, em) -> Ok (hIdbErrorReply en em)
                        | Ok s ->
                            let found = ResizeArray<IdbKey * byte[]>()
                            let mutable i = 0
                            while i < s.Records.Count && (count <= 0 || found.Count < count) do
                                let (k, v) = s.Records.[i]
                                if idbRangeIncludes range k then found.Add (k, v)
                                i <- i + 1
                            hWrI32 out found.Count
                            for j = 0 to found.Count - 1 do
                                let (k, v) = found.[j]
                                if what <> IdbWhatValues then hWrIdbKey out k
                                if what <> IdbWhatKeys then hWrByteArray out v
                            Ok (out.ToArray(), None)
            | IdbOpCount ->
                match wrInt r, wrString r, hRdIdbRange r with
                | Error e, _, _ -> Error e
                | _, Error e, _ -> Error e
                | _, _, Error e -> Error e
                | Ok txId, Ok name, Ok range ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        match getTxStore st.IdbTransactions.[idx] name with
                        | Error (en, em) -> Ok (hIdbErrorReply en em)
                        | Ok s ->
                            let mutable cnt = 0
                            for i = 0 to s.Records.Count - 1 do
                                if idbRangeIncludes range (fst s.Records.[i]) then cnt <- cnt + 1
                            hWrI32 out cnt
                            Ok (out.ToArray(), None)
            | IdbOpDelete ->
                match wrInt r, wrString r, hRdIdbRange r with
                | Error e, _, _ -> Error e
                | _, Error e, _ -> Error e
                | _, _, Error e -> Error e
                | Ok txId, Ok name, Ok range ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode = IdbModeReadOnly then Ok (hIdbErrorReply "ReadOnlyError" "The transaction is read-only.")
                        else
                            match getTxStore tx name with
                            | Error (en, em) -> Ok (hIdbErrorReply en em)
                            | Ok s ->
                                let mutable i = s.Records.Count - 1
                                while i >= 0 do
                                    if idbRangeIncludes range (fst s.Records.[i]) then
                                        s.Records.RemoveAt i
                                        tx.Dirty <- true
                                    i <- i - 1
                                Ok (out.ToArray(), None)
            | IdbOpClear ->
                match wrInt r, wrString r with
                | Error e, _ -> Error e
                | _, Error e -> Error e
                | Ok txId, Ok name ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        let tx = st.IdbTransactions.[idx]
                        if tx.Mode = IdbModeReadOnly then Ok (hIdbErrorReply "ReadOnlyError" "The transaction is read-only.")
                        else
                            match getTxStore tx name with
                            | Error (en, em) -> Ok (hIdbErrorReply en em)
                            | Ok s ->
                                if s.Records.Count > 0 then
                                    s.Records.Clear()
                                    tx.Dirty <- true
                                Ok (out.ToArray(), None)
            | IdbOpCursor ->
                match wrInt r, wrString r, hRdIdbRange r, wrByte r, hRdIdbKeyOption r, hRdIdbKeyOption r with
                | Error e, _, _, _, _, _ -> Error e
                | _, Error e, _, _, _, _ -> Error e
                | _, _, Error e, _, _, _ -> Error e
                | _, _, _, Error e, _, _ -> Error e
                | _, _, _, _, Error e, _ -> Error e
                | _, _, _, _, _, Error e -> Error e
                | Ok txId, Ok name, Ok range, Ok dir, Ok posOpt, Ok targetOpt ->
                    let idx = hFindTx st txId
                    if idx < 0 then Ok (hIdbErrorReply "TransactionInactiveError" "The transaction has finished.")
                    else
                        match getTxStore st.IdbTransactions.[idx] name with
                        | Error (en, em) -> Ok (hIdbErrorReply en em)
                        | Ok s ->
                            let forward = dir <> IdbDirPrev
                            let past (k: IdbKey) =
                                (match posOpt with
                                 | Some p -> let c = compareIdbKeys k p in if forward then c > 0 else c < 0
                                 | None -> true)
                                && (match targetOpt with
                                    | Some t -> let c = compareIdbKeys k t in if forward then c >= 0 else c <= 0
                                    | None -> true)
                            let mutable found : (IdbKey * byte[]) option = None
                            if forward then
                                let mutable i = 0
                                while found.IsNone && i < s.Records.Count do
                                    let (k, v) = s.Records.[i]
                                    if idbRangeIncludes range k && past k then found <- Some (k, v)
                                    i <- i + 1
                            else
                                let mutable i = s.Records.Count - 1
                                while found.IsNone && i >= 0 do
                                    let (k, v) = s.Records.[i]
                                    if idbRangeIncludes range k && past k then found <- Some (k, v)
                                    i <- i - 1
                            match found with
                            | Some (k, v) ->
                                hWrBool out true
                                hWrIdbKey out k
                                hWrByteArray out v
                            | None ->
                                hWrBool out false
                            Ok (out.ToArray(), None)
            | IdbOpDatabases ->
                match wrString r with
                | Error e -> Error e
                | Ok origin ->
                    let matches = ResizeArray<string * int64>()
                    for i = 0 to st.IdbDatabases.Count - 1 do
                        let d = st.IdbDatabases.[i]
                        if d.Namespace = st.StorageNamespace && d.Origin = origin then
                            matches.Add (d.Name, d.Version)
                    hWrI32 out matches.Count
                    for i = 0 to matches.Count - 1 do
                        let (n, v) = matches.[i]
                        hWrUtf16 out n
                        hWrF64 out (float v)
                    Ok (out.ToArray(), None)
            | _ -> Error "Unknown IndexedDB operation"
    // Consume any remaining bytes in the request cleanly.
    r.Pos <- r.Data.Length
    match reply with
    | Ok res -> res
    | Error msg -> hMakeVmError msg

// ---- Tag 205: Per-session CookieJar ----------------------------------------

let private hDefaultCookiePath (pathname: string) : string =
    if pathname.Length = 0 || pathname.[0] <> '/' then "/"
    else
        let last = hFindLastChar pathname '/'
        if last <= 0 then "/" else pathname.Substring(0, last)

let private hDomainMatches (reqHost: string) (cookieHost: string) (domainAttr: bool) : bool =
    if reqHost = cookieHost then true
    elif not domainAttr then false
    else hEndsWith reqHost ("." + cookieHost)

let private hPathMatches (reqPath: string) (cookiePath: string) : bool =
    if reqPath = cookiePath then true
    elif hStartsWith reqPath cookiePath then
        hEndsWith cookiePath "/" || (reqPath.Length > cookiePath.Length && reqPath.[cookiePath.Length] = '/')
    else false

let private hReadCookies (st: HostQueryState) (url: string) : string =
    match hParseUrl url with
    | Some p when p.Scheme = "http" || p.Scheme = "https" ->
        let isSecure = p.Scheme = "https"
        let out = ResizeArray<string>()
        for i = 0 to st.Cookies.Count - 1 do
            let c = st.Cookies.[i]
            if not c.HttpOnly
               && (not c.Secure || isSecure)
               && hDomainMatches p.Hostname c.Host c.DomainAttr
               && hPathMatches p.Pathname c.Path then
                out.Add (c.Name + "=" + c.Value)
        if out.Count = 0 then ""
        else
            let mutable s = out.[0]
            for i = 1 to out.Count - 1 do
                s <- s + "; " + out.[i]
            s
    | _ -> ""

let private hSetCookie (st: HostQueryState) (url: string) (raw: string) =
    match hParseUrl url with
    | Some p when (p.Scheme = "http" || p.Scheme = "https") && p.Hostname.Length > 0 ->
        let parts = hSplitChar raw ';'
        match parts with
        | [] -> ()
        | pairRaw :: attrs ->
            let eq = hFindChar pairRaw '=' 0
            if eq > 0 then
                let name = hTrim (pairRaw.Substring(0, eq))
                let value = hTrim (pairRaw.Substring(eq + 1))
                if name.Length > 0 then
                    let mutable domain = p.Hostname
                    let mutable domainAttr = false
                    let mutable path = hDefaultCookiePath p.Pathname
                    let mutable secure = false
                    let mutable httpOnly = false
                    let mutable remove = false
                    for attr in attrs do
                        let t = hTrim attr
                        let aeq = hFindChar t '=' 0
                        if aeq >= 0 then
                            let ak = hAsciiLower (hTrim (t.Substring(0, aeq)))
                            let av = hTrim (t.Substring(aeq + 1))
                            match ak with
                            | "path" when av.Length > 0 && av.[0] = '/' -> path <- av
                            | "domain" ->
                                let d = hAsciiLower (if hStartsWith av "." then av.Substring(1) else av)
                                if d.Length > 0 && (p.Hostname = d || hEndsWith p.Hostname ("." + d)) then
                                    domain <- d
                                    domainAttr <- true
                            | "max-age" ->
                                match hParseIntStrict av with
                                | Some age when age <= 0 -> remove <- true
                                | _ -> ()
                            | _ -> ()
                        else
                            match hAsciiLower t with
                            | "secure" -> secure <- true
                            | "httponly" -> httpOnly <- true
                            | _ -> ()
                    if not httpOnly && (not secure || p.Scheme = "https") then
                        let mutable existing = -1
                        let mutable blockedByHttpOnly = false
                        let mutable i = 0
                        while i < st.Cookies.Count do
                            let c = st.Cookies.[i]
                            if c.Name = name && c.Host = domain && c.Path = path then
                                if c.HttpOnly then blockedByHttpOnly <- true
                                existing <- i
                            i <- i + 1
                        if not blockedByHttpOnly then
                            if remove then
                                if existing >= 0 then st.Cookies.RemoveAt existing
                            else
                                let entry =
                                    { Host = domain
                                      DomainAttr = domainAttr
                                      Path = path
                                      Name = name
                                      Value = value
                                      Secure = secure
                                      HttpOnly = false }
                                if existing >= 0 then st.Cookies.[existing] <- entry
                                else st.Cookies.Add entry
    | _ -> ()

// ---- Tag 204: Random bytes (with safe non-panicking fallback PRNG) ----------

let private hFillFallbackRandom (st: HostQueryState) (dst: byte[]) (count: int) =
    let mutable x = if st.RngState = 0UL then 0x9E3779B97F4A7C15UL else st.RngState
    let mutable i = 0
    while i < count do
        x <- x ^^^ (x >>> 12)
        x <- x ^^^ (x <<< 25)
        x <- x ^^^ (x >>> 27)
        let v = x * 2685821657736338717UL
        let mutable b = 0
        while b < 8 && i < count do
            dst.[i] <- byte ((v >>> (b * 8)) &&& 0xFFUL)
            i <- i + 1
            b <- b + 1
    st.RngState <- x

// ---- Tag 206: Decompress (gzip / deflate / deflate-raw via Inflate) ---------

let private hDecompress (format: string) (input: byte[]) : Result<byte[], string> =
    let fmt = hAsciiLower (hTrim format)
    let inflateWith (zlib: bool) (offset: int) (len: int) : Result<byte[], string> =
        if offset < 0 || len < 0 || offset + len > input.Length then Error "truncated compressed input"
        else
            let opts =
                { Rbt.Image.DecodeOptions.Default with
                    Limits =
                        { MaxPixels = int64 MaxDecompressBytes
                          MaxAllocationBytes = int64 (MaxDecompressBytes * 2)
                          MaxFrames = 1 } }
            let ctx = Rbt.Image.Codecs.DecodeContext(opts)
            match Rbt.Image.Codecs.Codec.run (fun () -> Rbt.Image.Codecs.Inflate.toArray ctx zlib input offset len MaxDecompressBytes) with
            | Ok res when res.Complete ->
                if res.Length = res.Output.Length then Ok res.Output
                else
                    let trimmed = Array.zeroCreate<byte> res.Length
                    if res.Length > 0 then Array.blit res.Output 0 trimmed 0 res.Length
                    Ok trimmed
            | Ok _ -> Error "truncated compressed stream"
            | Error _ -> Error "invalid compressed stream"
    match fmt with
    | "deflate-raw" -> inflateWith false 0 input.Length
    | "deflate" -> inflateWith true 0 input.Length
    | "gzip" ->
        if input.Length < 18 then Error "gzip input too short"
        elif input.[0] <> 0x1Fuy || input.[1] <> 0x8Buy || input.[2] <> 8uy then Error "invalid gzip header"
        else
            let flg = int input.[3]
            let mutable pos = 10
            let mutable ok = true
            if flg &&& 0x04 <> 0 then
                if pos + 2 > input.Length then ok <- false
                else
                    let xlen = int input.[pos] ||| (int input.[pos + 1] <<< 8)
                    pos <- pos + 2 + xlen
                    if pos > input.Length then ok <- false
            if ok && (flg &&& 0x08 <> 0) then
                while pos < input.Length && input.[pos] <> 0uy do pos <- pos + 1
                if pos >= input.Length then ok <- false else pos <- pos + 1
            if ok && (flg &&& 0x10 <> 0) then
                while pos < input.Length && input.[pos] <> 0uy do pos <- pos + 1
                if pos >= input.Length then ok <- false else pos <- pos + 1
            if ok && (flg &&& 0x02 <> 0) then
                if pos + 2 > input.Length then ok <- false else pos <- pos + 2
            if not ok || pos > input.Length - 8 then Error "invalid gzip header flags"
            else inflateWith false pos (input.Length - 8 - pos)
    | _ -> Error ("unsupported compression format: " + fmt)

// ---- Tag 27/28/29: CanvasWire rasterizer ------------------------------------

let private hFindCanvas (st: HostQueryState) (nodeId: int) : int =
    let mutable idx = -1
    let mutable i = 0
    while idx < 0 && i < st.Canvases.Count do
        if st.Canvases.[i].NodeId = nodeId then idx <- i
        i <- i + 1
    idx

let tryGetCanvasFramebuffer (st: HostQueryState) (nodeId: int) : (int * int * Rbt.Renderer.Types.Framebuffer) option =
    let idx = hFindCanvas st nodeId
    if idx >= 0 then
        let s = st.Canvases.[idx]
        Some (s.Width, s.Height, s.Fb)
    else None

let private hEnsureCanvas (st: HostQueryState) (nodeId: int) (w: int) (h: int) : CanvasSurface option =
    if nodeId <= 0 || w <= 0 || h <= 0 || w > MaxCanvasDim || h > MaxCanvasDim || int64 w * int64 h > int64 MaxCanvasPixels then
        None
    else
        let idx = hFindCanvas st nodeId
        if idx >= 0 && st.Canvases.[idx].Width = w && st.Canvases.[idx].Height = h then
            Some st.Canvases.[idx]
        else
            if idx >= 0 then st.Canvases.RemoveAt idx
            let fb = Rbt.Renderer.Types.Framebuffer.create w h (Rbt.Renderer.Types.Color.rgba 0uy 0uy 0uy 0uy)
            let s = { NodeId = nodeId; Width = w; Height = h; Fb = fb }
            st.Canvases.Add s
            Some s

let private hRdCanvasColor (r: WireReader) : Result<Rbt.Renderer.Types.Color, string> =
    match wrByte r, wrByte r, wrByte r, wrByte r with
    | Ok red, Ok g, Ok b, Ok a -> Ok (Rbt.Renderer.Types.Color.rgba (byte red) (byte g) (byte b) (byte a))
    | Error e, _, _, _ -> Error e
    | _, Error e, _, _ -> Error e
    | _, _, Error e, _ -> Error e
    | _, _, _, Error e -> Error e

let private hRdCanvasPath (r: WireReader) : Result<Rbt.Renderer.Types.PathSeg list, string> =
    match wrInt r with
    | Error e -> Error e
    | Ok n when n < 0 || n > wrRemaining r -> Error "Invalid canvas path length"
    | Ok n ->
        let mutable rev : Rbt.Renderer.Types.PathSeg list = []
        let mutable err : string option = None
        let mutable i = 0
        while err.IsNone && i < n do
            match wrByte r with
            | Error e -> err <- Some e
            | Ok 0 ->
                match wrFloat r, wrFloat r with
                | Ok x, Ok y -> rev <- Rbt.Renderer.Types.MoveTo (Rbt.Renderer.Types.vec2 x y) :: rev
                | Error e, _ -> err <- Some e
                | _, Error e -> err <- Some e
            | Ok 1 ->
                match wrFloat r, wrFloat r with
                | Ok x, Ok y -> rev <- Rbt.Renderer.Types.LineTo (Rbt.Renderer.Types.vec2 x y) :: rev
                | Error e, _ -> err <- Some e
                | _, Error e -> err <- Some e
            | Ok 2 ->
                match wrFloat r, wrFloat r, wrFloat r, wrFloat r with
                | Ok a, Ok b, Ok c, Ok d ->
                    rev <- Rbt.Renderer.Types.QuadTo (Rbt.Renderer.Types.vec2 a b, Rbt.Renderer.Types.vec2 c d) :: rev
                | Error e, _, _, _ -> err <- Some e
                | _, Error e, _, _ -> err <- Some e
                | _, _, Error e, _ -> err <- Some e
                | _, _, _, Error e -> err <- Some e
            | Ok 3 ->
                match wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r with
                | Ok a, Ok b, Ok c, Ok d, Ok e', Ok f' ->
                    rev <- Rbt.Renderer.Types.CubicTo (Rbt.Renderer.Types.vec2 a b, Rbt.Renderer.Types.vec2 c d, Rbt.Renderer.Types.vec2 e' f') :: rev
                | Error e, _, _, _, _, _ -> err <- Some e
                | _, Error e, _, _, _, _ -> err <- Some e
                | _, _, Error e, _, _, _ -> err <- Some e
                | _, _, _, Error e, _, _ -> err <- Some e
                | _, _, _, _, Error e, _ -> err <- Some e
                | _, _, _, _, _, Error e -> err <- Some e
            | Ok 4 ->
                rev <- Rbt.Renderer.Types.Close :: rev
            | Ok _ -> err <- Some "Invalid canvas path segment"
            i <- i + 1
        match err with
        | Some e -> Error e
        | None -> Ok (List.rev rev)

let private hRdCanvasClip (r: WireReader) : Result<Rbt.Renderer.Types.PathSeg list * Rbt.Renderer.Types.FillRule, string> =
    match wrBool r, hRdCanvasPath r with
    | Ok evenOdd, Ok segs -> Ok (segs, (if evenOdd then Rbt.Renderer.Types.EvenOdd else Rbt.Renderer.Types.NonZero))
    | Error e, _ -> Error e
    | _, Error e -> Error e

let private hRdCanvasPen (r: WireReader) : Result<Rbt.Renderer.Types.StrokeStyle, string> =
    match hRdCanvasColor r, wrFloat r, wrString r, wrString r, wrFloat r, wrInt r with
    | Ok col, Ok width, Ok capStr, Ok joinStr, Ok miter, Ok dashCount when dashCount >= 0 && dashCount <= wrRemaining r / 8 ->
        let mutable dashRev : float<Rbt.Renderer.Types.px> list = []
        let mutable err : string option = None
        let mutable i = 0
        while err.IsNone && i < dashCount do
            match wrFloat r with
            | Ok d -> dashRev <- (d * 1.0<Rbt.Renderer.Types.px>) :: dashRev
            | Error e -> err <- Some e
            i <- i + 1
        match err, wrFloat r with
        | Some e, _ -> Error e
        | _, Error e -> Error e
        | None, Ok offset ->
            let cap = match capStr with "round" -> Rbt.Renderer.Types.Round | "square" -> Rbt.Renderer.Types.Square | _ -> Rbt.Renderer.Types.Butt
            let join = match joinStr with "round" -> Rbt.Renderer.Types.RoundJoin | "bevel" -> Rbt.Renderer.Types.Bevel | _ -> Rbt.Renderer.Types.Miter
            Ok { Width = width * 1.0<Rbt.Renderer.Types.px>
                 Cap = cap
                 Join = join
                 Paint = Rbt.Renderer.Types.Solid col
                 DashArray = List.rev dashRev
                 DashOffset = offset * 1.0<Rbt.Renderer.Types.px>
                 MiterLimit = miter }
    | Error e, _, _, _, _, _ -> Error e
    | _, Error e, _, _, _, _ -> Error e
    | _, _, Error e, _, _, _ -> Error e
    | _, _, _, Error e, _, _ -> Error e
    | _, _, _, _, Error e, _ -> Error e
    | _, _, _, _, _, Error e -> Error e
    | _ -> Error "Invalid canvas pen dash length"

let private hRdCanvasTextRun (r: WireReader) : Result<float * int * Rbt.Renderer.Text.PositionedGlyph[], string> =
    match wrFloat r, wrInt r, wrInt r, wrInt r with
    | Ok fontSize, Ok face, Ok _weight, Ok n when n >= 0 && n <= wrRemaining r / 20 ->
        let glyphs = Array.zeroCreate<Rbt.Renderer.Text.PositionedGlyph> n
        let mutable err : string option = None
        let mutable i = 0
        while err.IsNone && i < n do
            match wrInt r, wrFloat r, wrFloat r with
            | Ok gid, Ok x, Ok y ->
                glyphs.[i] <- { GlyphId = gid; X = x; Y = y; XAdv = 0.0 }
            | Error e, _, _ -> err <- Some e
            | _, Error e, _ -> err <- Some e
            | _, _, Error e -> err <- Some e
            i <- i + 1
        match err with
        | Some e -> Error e
        | None -> Ok (fontSize, face, glyphs)
    | Error e, _, _, _ -> Error e
    | _, Error e, _, _ -> Error e
    | _, _, Error e, _ -> Error e
    | _, _, _, Error e -> Error e
    | _ -> Error "Invalid canvas text run length"

let private hWrapCanvasCmd (m: Rbt.Renderer.Types.Matrix3x2) (clips: (Rbt.Renderer.Types.PathSeg list * Rbt.Renderer.Types.FillRule) list) (cmds: Rbt.Renderer.Cmd list) : Rbt.Renderer.Cmd list =
    let isId = m.M11 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0 && m.M22 = 1.0 && m.DX = 0.0 && m.DY = 0.0
    let transformed = if isId then cmds else [ Rbt.Renderer.Cmd.Group (m, 1.0, cmds) ]
    (transformed, clips) ||> List.fold (fun inner (p, rule) -> [ Rbt.Renderer.Cmd.Clip (p, rule, inner) ])

let private hCanvasPutImageData
    (fb: Rbt.Renderer.Types.Framebuffer)
    (sw: int) (sh: int) (dx: int) (dy: int)
    (dirtyX: int) (dirtyY: int) (dirtyW: int) (dirtyH: int)
    (pixels: byte[]) =
    let mutable sx = dirtyX
    let mutable sy = dirtyY
    let mutable dw = dirtyW
    let mutable dh = dirtyH
    if dw < 0 then sx <- sx + dw; dw <- -dw
    if dh < 0 then sy <- sy + dh; dh <- -dh
    let x0 = max (max 0 sx) (-dx)
    let y0 = max (max 0 sy) (-dy)
    let x1 = min (min sw (sx + dw)) (fb.W - dx)
    let y1 = min (min sh (sy + dh)) (fb.H - dy)
    if x1 > x0 && y1 > y0 && sw > 0 && sh > 0 && pixels.Length >= sw * sh * 4 then
#if RBT
        let dst = fb.Px
#else
        let dst = fb.Px.Span
#endif
        for row = y0 to y1 - 1 do
            let dstRow = (dy + row) * fb.W + dx
            let srcRow = row * sw
            for col = x0 to x1 - 1 do
                let si = (srcRow + col) * 4
                let c = Rbt.Renderer.Types.Color.rgba pixels.[si] pixels.[si + 1] pixels.[si + 2] pixels.[si + 3]
                dst.[dstRow + col] <- Rbt.Renderer.Types.Pixel.fromColorPremul c

let private hExecCanvasOps (st: HostQueryState) (r: WireReader) : Result<unit, string> =
    match wrBool r, wrInt r with
    | Error e, _ -> Error e
    | _, Error e -> Error e
    | Ok _, Ok opCount when opCount < 0 || opCount > wrRemaining r / 5 -> Error "Invalid canvas op count"
    | Ok _, Ok opCount ->
        let mutable err : string option = None
        let mutable oi = 0
        while err.IsNone && oi < opCount do
            match wrByte r, wrInt r with
            | Error e, _ -> err <- Some e
            | _, Error e -> err <- Some e
            | Ok 0, Ok nodeId ->
                let idx = hFindCanvas st nodeId
                if idx >= 0 then st.Canvases.RemoveAt idx
            | Ok 1, Ok nodeId ->
                match wrInt r, wrInt r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrInt r with
                | Ok w, Ok h, Ok ma, Ok mb, Ok mc, Ok md, Ok me, Ok mf, Ok clipCount when clipCount >= 0 && clipCount <= wrRemaining r / 5 ->
                    let mutable clipsRev = []
                    let mutable ci = 0
                    while err.IsNone && ci < clipCount do
                        match hRdCanvasClip r with
                        | Ok cl -> clipsRev <- cl :: clipsRev
                        | Error e -> err <- Some e
                        ci <- ci + 1
                    let clips = List.rev clipsRev
                    let mat : Rbt.Renderer.Types.Matrix3x2 = { M11 = ma; M12 = mb; M21 = mc; M22 = md; DX = me; DY = mf }
                    if err.IsNone then
                        match wrByte r with
                        | Error e -> err <- Some e
                        | Ok 0 ->
                            match hRdCanvasPath r, wrBool r, hRdCanvasColor r with
                            | Ok path, Ok evenOdd, Ok col ->
                                match hEnsureCanvas st nodeId w h with
                                | Some surf ->
                                    let rule = if evenOdd then Rbt.Renderer.Types.EvenOdd else Rbt.Renderer.Types.NonZero
                                    let cmds = hWrapCanvasCmd mat clips [ Rbt.Renderer.Cmd.AntiAlias (4, [ Rbt.Renderer.Cmd.FillPath (path, Rbt.Renderer.Types.Solid col, rule) ]) ]
                                    for cmd in cmds do Rbt.Renderer.Raster.dispatch surf.Fb cmd
                                | None -> ()
                            | Error e, _, _ -> err <- Some e
                            | _, Error e, _ -> err <- Some e
                            | _, _, Error e -> err <- Some e
                        | Ok 1 ->
                            match hRdCanvasPath r, hRdCanvasPen r with
                            | Ok path, Ok pen ->
                                match hEnsureCanvas st nodeId w h with
                                | Some surf ->
                                    let cmds = hWrapCanvasCmd mat clips [ Rbt.Renderer.Cmd.AntiAlias (4, [ Rbt.Renderer.Cmd.StrokePath (path, pen) ]) ]
                                    for cmd in cmds do Rbt.Renderer.Raster.dispatch surf.Fb cmd
                                | None -> ()
                            | Error e, _ -> err <- Some e
                            | _, Error e -> err <- Some e
                        | Ok 2 ->
                            match hRdCanvasPath r with
                            | Ok path ->
                                match hEnsureCanvas st nodeId w h with
                                | Some surf ->
                                    let maskFb = Rbt.Renderer.Types.Framebuffer.create surf.Width surf.Height (Rbt.Renderer.Types.Color.rgba 0uy 0uy 0uy 0uy)
                                    let cmds = hWrapCanvasCmd mat clips [ Rbt.Renderer.Cmd.FillPath (path, Rbt.Renderer.Types.Solid Rbt.Renderer.Types.Color.white, Rbt.Renderer.Types.NonZero) ]
                                    for cmd in cmds do Rbt.Renderer.Raster.dispatch maskFb cmd
#if RBT
                                    let dst = surf.Fb.Px
                                    let mask = maskFb.Px
#else
                                    let dst = surf.Fb.Px.Span
                                    let mask = maskFb.Px.Span
#endif
                                    for pi = 0 to dst.Length - 1 do
                                        let cov = int (Rbt.Renderer.Types.Pixel.a mask.[pi])
                                        if cov = 255 then dst.[pi] <- 0u
                                        elif cov > 0 then
                                            let p = dst.[pi]
                                            let keep = 255 - cov
                                            let a = uint32 ((int (Rbt.Renderer.Types.Pixel.a p) * keep + 127) / 255)
                                            let rv = uint32 ((int (Rbt.Renderer.Types.Pixel.r p) * keep + 127) / 255)
                                            let g = uint32 ((int (Rbt.Renderer.Types.Pixel.g p) * keep + 127) / 255)
                                            let b = uint32 ((int (Rbt.Renderer.Types.Pixel.b p) * keep + 127) / 255)
                                            dst.[pi] <- (a <<< 24) ||| (rv <<< 16) ||| (g <<< 8) ||| b
                                | None -> ()
                            | Error e -> err <- Some e
                        | Ok 3 ->
                            match wrInt r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrFloat r, wrBool r, wrFloat r with
                            | Ok srcId, Ok sx, Ok sy, Ok sw, Ok sh, Ok dx, Ok dy, Ok dw, Ok dh, Ok smooth, Ok alpha ->
                                if alpha > 0.0 then
                                    match hEnsureCanvas st nodeId w h with
                                    | Some surf ->
                                        let srcOpt =
                                            if srcId < 0 then tryGetCanvasFramebuffer st (-srcId)
                                            else
                                                match tryGetCanvasFramebuffer st srcId with
                                                | Some fb -> Some fb
                                                | None -> st.ResolveExternalImage srcId
                                        match srcOpt with
                                        | Some (_, _, srcFb) ->
                                            let srcFbSnap =
                                                if srcId = nodeId || srcId = -nodeId then
#if RBT
                                                    let copy = Array.zeroCreate<uint32> srcFb.Px.Length
                                                    Array.blit srcFb.Px 0 copy 0 srcFb.Px.Length
                                                    Rbt.Renderer.Types.Framebuffer.ofArray copy srcFb.W srcFb.H
#else
                                                    Rbt.Renderer.Types.Framebuffer.ofArray (srcFb.Px.ToArray()) srcFb.W srcFb.H
#endif
                                                else srcFb
                                            let drawCmd =
                                                Rbt.Renderer.Cmd.DrawImage (
                                                    srcFbSnap,
                                                    Rbt.Renderer.Types.rect sx sy sw sh,
                                                    Rbt.Renderer.Types.rect dx dy dw dh,
                                                    smooth)
                                            let inner =
                                                if alpha < 1.0 then
                                                    Rbt.Renderer.Cmd.Filtered ([ Rbt.Renderer.Types.OpacityFilter alpha ], [ drawCmd ])
                                                else drawCmd
                                            let cmds = hWrapCanvasCmd mat clips [ inner ]
                                            for c in cmds do Rbt.Renderer.Raster.dispatch surf.Fb c
                                        | None -> ()
                                    | None -> ()
                            | Error e, _, _, _, _, _, _, _, _, _, _ -> err <- Some e
                            | _, Error e, _, _, _, _, _, _, _, _, _ -> err <- Some e
                            | _, _, Error e, _, _, _, _, _, _, _, _ -> err <- Some e
                            | _, _, _, Error e, _, _, _, _, _, _, _ -> err <- Some e
                            | _, _, _, _, Error e, _, _, _, _, _, _ -> err <- Some e
                            | _, _, _, _, _, Error e, _, _, _, _, _ -> err <- Some e
                            | _, _, _, _, _, _, Error e, _, _, _, _ -> err <- Some e
                            | _, _, _, _, _, _, _, Error e, _, _, _ -> err <- Some e
                            | _, _, _, _, _, _, _, _, Error e, _, _ -> err <- Some e
                            | _, _, _, _, _, _, _, _, _, Error e, _ -> err <- Some e
                            | _, _, _, _, _, _, _, _, _, _, Error e -> err <- Some e
                        | Ok 4 ->
                            match wrInt r with
                            | Error e -> err <- Some e
                            | Ok runCount when runCount < 0 || runCount > wrRemaining r / 20 -> err <- Some "Invalid canvas text runs length"
                            | Ok runCount ->
                                let mutable runsRev : (float * int * Rbt.Renderer.Text.PositionedGlyph[]) list = []
                                let mutable ri = 0
                                while err.IsNone && ri < runCount do
                                    match hRdCanvasTextRun r with
                                    | Ok run -> runsRev <- run :: runsRev
                                    | Error e -> err <- Some e
                                    ri <- ri + 1
                                if err.IsNone then
                                    match hRdCanvasColor r, wrBool r with
                                    | Ok col, Ok hasPen ->
                                        if hasPen then
                                            match hRdCanvasPen r with
                                            | Ok _ -> ()
                                            | Error e -> err <- Some e
                                        if err.IsNone then
                                            match hEnsureCanvas st nodeId w h with
                                            | Some surf ->
                                                let runs = List.rev runsRev
                                                let mutable glyphRunsRev : Rbt.Renderer.Text.GlyphRun list = []
                                                for (fontSize, face, glyphs) in runs do
                                                    if glyphs.Length > 0 && fontSize > 0.0 && fontSize <= 512.0 then
                                                        match st.ResolveCanvasFont face with
                                                        | Some font ->
#if RBT
                                                            glyphRunsRev <- { Font = font; FontSize = fontSize; Glyphs = glyphs } :: glyphRunsRev
#else
                                                            glyphRunsRev <- { Font = font; FontSize = fontSize; Glyphs = glyphs; Direction = Rbt.Shaper.Shaper.LeftToRight } :: glyphRunsRev
#endif
                                                        | None -> ()
                                                if not glyphRunsRev.IsEmpty then
                                                    let cmd = Rbt.Renderer.Cmd.DrawGlyphs (Rbt.Renderer.Types.vec2 0.0 0.0, List.rev glyphRunsRev, Rbt.Renderer.Types.Solid col)
                                                    let cmds = hWrapCanvasCmd mat clips [ cmd ]
                                                    for c in cmds do Rbt.Renderer.Raster.dispatch surf.Fb c
                                            | None -> ()
                                    | Error e, _ -> err <- Some e
                                    | _, Error e -> err <- Some e
                        | Ok 5 ->
                            match wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r with
                            | Ok sw, Ok sh, Ok dx, Ok dy, Ok dirtyX, Ok dirtyY, Ok dirtyW, Ok dirtyH, Ok len
                                when sw > 0 && sh > 0 && len >= 0 && int64 sw * int64 sh * 4L = int64 len ->
                                match wrBytes r len with
                                | Error e -> err <- Some e
                                | Ok pixels ->
                                    match hEnsureCanvas st nodeId w h with
                                    | Some surf -> hCanvasPutImageData surf.Fb sw sh dx dy dirtyX dirtyY dirtyW dirtyH pixels
                                    | None -> ()
                            | Error e, _, _, _, _, _, _, _, _ -> err <- Some e
                            | _, Error e, _, _, _, _, _, _, _ -> err <- Some e
                            | _, _, Error e, _, _, _, _, _, _ -> err <- Some e
                            | _, _, _, Error e, _, _, _, _, _ -> err <- Some e
                            | _, _, _, _, Error e, _, _, _, _ -> err <- Some e
                            | _, _, _, _, _, Error e, _, _, _ -> err <- Some e
                            | _, _, _, _, _, _, Error e, _, _ -> err <- Some e
                            | _, _, _, _, _, _, _, Error e, _ -> err <- Some e
                            | _, _, _, _, _, _, _, _, Error e -> err <- Some e
                            | _ -> err <- Some "Invalid canvas ImageData dimensions"
                        | Ok 6 ->
                            match wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r with
                            | Ok sw, Ok sh, Ok _, Ok _, Ok _, Ok _, Ok _, Ok _, Ok shmOff, Ok len
                                when sw > 0 && sh > 0 && shmOff >= 0 && int64 sw * int64 sh * 4L = int64 len -> ()
                            | Error e, _, _, _, _, _, _, _, _, _ -> err <- Some e
                            | _ -> err <- Some "Invalid canvas shared ImageData dimensions"
                        | Ok _ -> err <- Some "Invalid canvas drawing tag"
                | Error e, _, _, _, _, _, _, _, _ -> err <- Some e
                | _ -> err <- Some "Invalid canvas paint header"
            | Ok _, Ok _ -> err <- Some "Invalid canvas bitmap operation"
            oi <- oi + 1
        match err with
        | Some e -> Error e
        | None -> Ok ()

let private hReadCanvasPixels (st: HostQueryState) (nodeId: int) (w: int) (h: int) (sx: int) (sy: int) (sw: int) (sh: int) : Result<byte[], string> =
    if sw < 0 || sh < 0 || sw > MaxCanvasDim || sh > MaxCanvasDim || int64 sw * int64 sh > int64 MaxCanvasPixels then
        Error "Invalid canvas readPixels dimensions"
    else
        let out = Array.zeroCreate<byte> (sw * sh * 4)
        match tryGetCanvasFramebuffer st nodeId with
        | Some (fw, fh, fb) when fw = w && fh = h ->
#if RBT
            let px = fb.Px
#else
            let px = fb.Px.Span
#endif
            for row = 0 to sh - 1 do
                let y = sy + row
                if y >= 0 && y < fh then
                    let srcRow = y * fw
                    let dstRow = row * sw
                    for col = 0 to sw - 1 do
                        let x = sx + col
                        if x >= 0 && x < fw then
                            let p = px.[srcRow + x]
                            let a = int (Rbt.Renderer.Types.Pixel.a p)
                            let di = (dstRow + col) * 4
                            if a = 255 then
                                out.[di] <- Rbt.Renderer.Types.Pixel.r p
                                out.[di + 1] <- Rbt.Renderer.Types.Pixel.g p
                                out.[di + 2] <- Rbt.Renderer.Types.Pixel.b p
                                out.[di + 3] <- 255uy
                            elif a > 0 then
                                let half = a / 2
                                out.[di] <- byte (min 255 ((int (Rbt.Renderer.Types.Pixel.r p) * 255 + half) / a))
                                out.[di + 1] <- byte (min 255 ((int (Rbt.Renderer.Types.Pixel.g p) * 255 + half) / a))
                                out.[di + 2] <- byte (min 255 ((int (Rbt.Renderer.Types.Pixel.b p) * 255 + half) / a))
                                out.[di + 3] <- byte a
        | _ -> ()
        Ok out

// ---- Unified pure query dispatcher -----------------------------------------

let dispatchHostQuery (st: HostQueryState) (payload: byte[]) : (byte[] * byte[] option) option =
    if payload.Length = 0 then None
    else
        let r : WireReader = { Data = payload; Pos = 1 }
        match int payload.[0] with
        | 15 ->
            match wrString r with
            | Error e -> Some (hMakeVmError e)
            | Ok url ->
                match st.FetchUrl url with
                | Ok (effUrl, status, _, body) when status >= 200 && status < 400 ->
                    st.SubresourceChanged <- true
                    Some (hMakeUrlBodyReply effUrl body)
                | Ok (_, status, _, _) ->
                    Some (hMakeVmError ("http error " + string status))
                | Error e ->
                    Some (hMakeVmError e)
        | 17 ->
            match wrString r, wrInt r with
            | Ok url, Ok part -> Some (hMakeTextReply (parseUrlComponent url part))
            | Error e, _ -> Some (hMakeVmError e)
            | _, Error e -> Some (hMakeVmError e)
        | 18 ->
            match wrString r, wrFloat r, wrFloat r with
            | Ok query, Ok w, Ok h -> Some (hMakeBoolReply 14uy (evaluateMediaQuery query w h))
            | Error e, _, _ -> Some (hMakeVmError e)
            | _, Error e, _ -> Some (hMakeVmError e)
            | _, _, Error e -> Some (hMakeVmError e)
        | CanvasQueryTag ->
            match hExecCanvasOps st r with
            | Ok () -> Some (hMakeOkReply ())
            | Error e -> Some (hMakeVmError e)
        | CanvasReadPixelsTag ->
            match wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r, wrInt r with
            | Ok id, Ok w, Ok h, Ok sx, Ok sy, Ok sw, Ok sh ->
                match hReadCanvasPixels st id w h sx sy sw sh with
                | Ok rgba -> Some (hMakeBodyReply rgba)
                | Error e -> Some (hMakeVmError e)
            | _ -> Some (hMakeVmError "Truncated canvas readPixels request")
        | CanvasToDataUrlTag ->
            match wrInt r, wrInt r, wrInt r, wrString r with
            | Ok _, Ok _, Ok _, Ok _ -> Some (hMakeVmError "canvas toDataURL unsupported")
            | _ -> Some (hMakeVmError "Truncated canvas toDataURL request")
        | IdbQueryTag ->
            Some (hExecIdbQuery st r)
        | RandomBytesQueryTag ->
            match wrInt r with
            | Error e -> Some (hMakeVmError e)
            | Ok count when count <= 0 || count > MaxRandomBytes ->
                Some (hMakeVmError "Invalid entropy request length")
            | Ok count ->
                let rnd = Array.zeroCreate<byte> count
                if not (st.FillRandom rnd count) then
                    hFillFallbackRandom st rnd count
                Some (hMakeBodyReply rnd)
        | CookieQueryTag ->
            match wrByte r with
            | Error e -> Some (hMakeVmError e)
            | Ok 0 ->
                match wrString r with
                | Ok url -> Some (hMakeTextReply (hReadCookies st url))
                | Error e -> Some (hMakeVmError e)
            | Ok _ ->
                match wrString r, wrString r with
                | Ok url, Ok cookieStr ->
                    hSetCookie st url cookieStr
                    Some (hMakeOkReply ())
                | Error e, _ -> Some (hMakeVmError e)
                | _, Error e -> Some (hMakeVmError e)
        | DecompressQueryTag ->
            match wrString r, wrByteArray r with
            | Ok format, Ok data ->
                match hDecompress format data with
                | Ok out -> Some (hMakeBodyReply out)
                | Error e -> Some (hMakeVmError e)
            | Error e, _ -> Some (hMakeVmError e)
            | _, Error e -> Some (hMakeVmError e)
        | _ -> None

#if !HOST_TEST

let runShell (gate, epoch, port, netEp, caBuf, fontPack, vmImg, cfg: ShellConfig) =
    bufCapStrict ()
    if not (bufFrozenTake vmImg) then failwith "browser vm image grant"
    if caBuf <> noFrozenBuf && not (bufFrozenTake caBuf) then failwith "browser ca grant"
    if fontPack <> noFrozenBuf && not (bufFrozenTake fontPack) then failwith "browser font grant"
    let logLine (s: string) = putS s; nl ()
    let anchors = if caBuf <> noFrozenBuf then WebTls.loadAnchors caBuf else []
    let nowSec () = (int64 (nowUs ()) + epoch * 1000L) / 1000000L
    let isPwaProfile = cfg.StorageVfsRoot.Length > 0
    if isPwaProfile then
        putS "[PWA] start profile="; putS cfg.ProfileId
        putS " gen="; putd cfg.Generation
        putS " storage="; putS cfg.StorageVfsRoot
        putS " chrome="; putS (match cfg.Chrome with FullChrome -> "full" | MinimalPwaChrome _ -> "minimal" | Chromeless -> "none")
        nl ()
    let storageOk =
        if not isPwaProfile then true
        elif AppRunner.isValidVfsRoot cfg.StorageVfsRoot then true
        else
            putS "[PWA] FAIL invalid storage root="; putS cfg.StorageVfsRoot; nl ()
            false
    let winW = max 280 cfg.WinW
    let winH = max 320 cfg.WinH
    let surfaceOpt = if storageOk then RawSurface.openClient port winW winH else None
    match surfaceOpt with
    | None ->
        if storageOk then putS "[WEB-LIVE] FAIL window\n"
    | Some surface ->
        let d0 = WebPaint.create ()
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
                    let wh = WebPaint.registerFont d0 bytes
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
        let regOpt = if defaultWebHandle >= 3 then WebFont.scalableFace d0.Fonts defaultWebHandle else None
        let boldOpt = if defaultBoldWebHandle >= 3 then WebFont.scalableFace d0.Fonts defaultBoldWebHandle else None
        let logFace role handle loaded fallback =
            let mutable selected = None
            if loaded then
                for i = 0 to osToWeb.Count - 1 do
                    let struct (_, wh, info) = osToWeb.[i]
                    if wh = handle then selected <- Some info
            Fonts.logSelection role selected fallback
        match cfg.Chrome with
        | Chromeless -> ()
        | _ ->
            logFace "browser regular" defaultWebHandle regOpt.IsSome "embedded Noto Sans PCF"
            logFace "browser bold" defaultBoldWebHandle (boldOpt.IsSome && (regOpt.IsSome || cfg.Chrome <> FullChrome))
                (if regOpt.IsSome then "regular" else "embedded Noto Sans Bold PCF")
        let chromeOpt =
            match cfg.Chrome with
            | FullChrome ->
                let c =
                    match regOpt, boldOpt with
                    | Some regF, Some boldF -> BrowserChrome.createWithFonts winW cfg.InitialUrl regF boldF
                    | Some regF, None -> BrowserChrome.createWithFonts winW cfg.InitialUrl regF regF
                    | _ -> BrowserChrome.create winW cfg.InitialUrl
                Some c
            | MinimalPwaChrome _
            | Chromeless -> None
        let barH =
            match cfg.Chrome, chromeOpt with
            | FullChrome, Some c -> BrowserChrome.height c
            | FullChrome, None -> 90
            | MinimalPwaChrome _, _ -> PwaBarH
            | Chromeless, _ -> 0
        let viewH = max 120 (winH - barH)
        let display =
            if winW = d0.Frame.W && viewH = d0.Frame.H then d0
            else { d0 with Frame = Rbt.Renderer.Types.Framebuffer.create winW viewH Rbt.Renderer.Types.Color.white }
        let minimalRegFonts =
            match cfg.Chrome with
            | MinimalPwaChrome _ ->
                let notoR = Rbt.Renderer.NotoSans.regular ()
                match regOpt with
                | Some f -> [ f; notoR ]
                | None -> [ notoR ]
            | _ -> []
        let minimalBoldFonts =
            match cfg.Chrome with
            | MinimalPwaChrome _ ->
                let notoB = Rbt.Renderer.NotoSans.bold ()
                match boldOpt, regOpt with
                | Some b, _ -> [ b; notoB ]
                | None, Some r -> [ r; notoB ]
                | None, None -> [ notoB ]
            | _ -> []
        let minimalBarFbOpt =
            match cfg.Chrome with
            | MinimalPwaChrome _ ->
                Some (Rbt.Renderer.Types.Framebuffer.create winW PwaBarH (Rbt.Renderer.Types.Color.rgb 242uy 242uy 242uy))
            | _ -> None
        let chromelessBarFb =
            Rbt.Renderer.Types.Framebuffer.create winW 0 Rbt.Renderer.Types.Color.white
        let mutable minimalStatus = ""
        let mutable installablePwa : InstallablePwa option = None
        let mutable currentUrl = cfg.InitialUrl
        let mutable ptrX = 0
        let mutable ptrY = 0
        let presentCurrent (fb: Rbt.Renderer.Types.Framebuffer) =
            match cfg.Chrome, chromeOpt, minimalBarFbOpt with
            | FullChrome, Some c, _ ->
                presentLive surface c fb
            | MinimalPwaChrome (title, originBadge), _, Some barFb ->
                let hasOrigins = originBadge <> "offline (reset)" && originBadge <> "untrusted"
                paintMinimalBar barFb title originBadge minimalStatus hasOrigins minimalRegFonts minimalBoldFonts
                presentPixels surface barFb fb
            | Chromeless, _, _
            | _, _, _ ->
                presentPixels surface chromelessBarFb fb
        let setStatus (msg: string) =
            match cfg.Chrome, chromeOpt with
            | FullChrome, Some c ->
                BrowserChrome.commit c (BrowserChrome.active c) currentUrl msg
            | MinimalPwaChrome _, _ ->
                minimalStatus <- msg
            | Chromeless, _
            | _, _ -> ()
        let mutable subresourceChanged = false
        let httpShmDomain = UserProcess.createRoot 16384 0
        let fetchedCache = ResizeArray<string * Result<string * int * string * HttpBody, string>>()
        let decodedImages = ResizeArray<int * int * Rbt.Renderer.Types.Framebuffer>()
        let imageCache = ResizeArray<string * (byte[] * byte[] option)>()
        let mutable activeSess : VmProbe.RvmSession option = None
        let mutable activeTimerHints = BrowserVmSlots.createTimerHintState ()
        let mutable scrollY = 0.0
        let mutable lastOpsBuf : byte[] = [||]
        let mutable lastOpsOff = 0
        let mutable lastOpsLen = 0
        let mutable pendingTurns = false
        let mutable scrollDirty = false
        let mutable frameDueUs = -1L
        let scheduleFrame remainingMs =
            frameDueUs <-
                if remainingMs > 0 then int64 (nowUs ()) + int64 (min 16 remainingMs) * 1000L
                else -1L
        let closeActiveSession () =
            match activeSess with
            | Some sess ->
                VmProbe.closeSession sess
                activeSess <- None
            | None -> ()
        let releaseFetchedCache () =
            for i = 0 to fetchedCache.Count - 1 do
                let (_, r) = fetchedCache.[i]
                match r with
                | Ok (_, _, _, body) -> releaseHttpBody body
                | Error _ -> ()
            fetchedCache.Clear()
        let mutable docGen = 0
        let syncPaintDoc () =
            let tabId =
                match chromeOpt with
                | Some c -> BrowserChrome.active c
                | None -> 0
            WebPaint.setDocument display ((docGen <<< 8) ||| (tabId &&& 0xFF))
        let resetPageState () =
            releaseFetchedCache ()
            decodedImages.Clear()
            imageCache.Clear()
            docGen <- docGen + 1
            syncPaintDoc ()
            WebPaint.invalidateFrame display
            subresourceChanged <- false
            activeTimerHints <- BrowserVmSlots.createTimerHintState ()
            scrollY <- 0.0
            lastOpsBuf <- [||]
            lastOpsOff <- 0
            lastOpsLen <- 0
            pendingTurns <- false
            scrollDirty <- false
            frameDueUs <- -1L
        let cachedFetchEntry (url: string) : Result<string * int * string * HttpBody, string> =
            if not (cfg.Policy.AllowSubresource url) then
                cfg.Policy.OnBlockedNavigation url
                Error "blocked cross-origin url"
            else
                let mutable found : Result<string * int * string * HttpBody, string> option = None
                for i = 0 to fetchedCache.Count - 1 do
                    let (u, r) = fetchedCache.[i]
                    if u = url then found <- Some r
                match found with
                | Some r -> r
                | None ->
                    if fetchedCache.Count >= FetchedCacheCap then Error "fetch limit"
                    elif not (url.StartsWith("http://") || url.StartsWith("https://")) then Error "unsupported scheme"
                    else
                        putS "[WEB-LIVE] SUB "; putS url; nl ()
                        let r = fetchSubresourceFollowShm (Some httpShmDomain) anchors nowSec (Some cfg.Policy.AllowSubresource) (Some cfg.Policy.OnBlockedNavigation) url
                        fetchedCache.Add (url, r)
                        r
        // Memoized byte[] view for legacy callers so ShmBody is never re-flattened on repeated hits,
        // while fetchedCache itself retains zero-copy ShmBody for tryGetCachedShm and SHM consumers.
        let flattenedCache = ResizeArray<string * byte[]>()
        let cachedFetch (url: string) : Result<string * int * string * byte[], string> =
            match cachedFetchEntry url with
            | Ok (u, s, ct, InlineBody bytes) -> Ok (u, s, ct, bytes)
            | Ok (u, s, ct, ShmBody (cap, len)) ->
                let mutable memo : byte[] option = None
                for i = 0 to flattenedCache.Count - 1 do
                    let (ku, kb) = flattenedCache.[i]
                    if ku = url then memo <- Some kb
                match memo with
                | Some bytes -> Ok (u, s, ct, bytes)
                | None ->
                    let bytes = httpBodyToBytes (ShmBody (cap, len))
                    flattenedCache.Add (url, bytes)
                    Ok (u, s, ct, bytes)
            | Error e -> Error e
        let tryGetCachedShm (url: string) : (Shm.ShmCap * int) option =
            let mutable found : (Shm.ShmCap * int) option = None
            for i = 0 to fetchedCache.Count - 1 do
                let (u, r) = fetchedCache.[i]
                if u = url then
                    match r with
                    | Ok (_, status, _, ShmBody (cap, len)) when status >= 200 && status < 400 && len > 0 ->
                        found <- Some (cap, len)
                    | _ -> ()
            found
        let fillKernelRandom (dst: byte[]) (count: int) : bool =
            let scratch = pageAllocK ()
            if kIsNull scratch then false
            else
                let mutable off = 0
                let mutable ok = true
                while ok && off < count do
                    let chunk = min 4096 (count - off)
                    if cryptoRandom scratch chunk <> 1 then ok <- false
                    else
                        for k = 0 to chunk - 1 do
                            dst.[off + k] <- byte (kRd8 scratch (k * 1<bytes>))
                        off <- off + chunk
                pageFreeK scratch
                ok
        let resolveDecodedImg (id: int) =
            if id >= 1 && id <= decodedImages.Count then Some decodedImages.[id - 1] else None
        let hostState = createHostQueryState cfg.StorageVfsRoot cachedFetch fillKernelRandom resolveDecodedImg
        hostState.RngState <- (uint64 (nowUs ()) ^^^ (uint64 epoch * 0x9E3779B97F4A7C15UL)) ||| 1UL
        hostState.ResolveCanvasFont <-
            fun face ->
                if face = WebPaintFonts.regularId then Some display.Regular
                elif face = WebPaintFonts.boldId then Some display.Bold
                else WebFont.face display.Fonts face
        let resolveAnyImage (id: int) =
            if id < 0 then tryGetCanvasFramebuffer hostState (-id)
            else resolveDecodedImg id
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
                let r : WireReader = { Data = payload; Pos = 1 }
                match wrString r with
                | Error e -> Some (hMakeVmError e)
                | Ok url ->
                    match cachedFetch url with
                    | Ok (effUrl, status, _, body) when status >= 200 && status < 400 ->
                        subresourceChanged <- true
                        Some (hMakeUrlBodyReply effUrl body)
                    | Ok (_, status, _, _) ->
                        Some (makeVmError (httpStatusErr status))
                    | Error e ->
                        Some (makeVmError e)
            | 7 when payload.Length >= 5 ->
                let r : WireReader = { Data = payload; Pos = 1 }
                match wrString r with
                | Error e -> Some (hMakeVmError e)
                | Ok url ->
                    match imageCacheGet imageCache url with
                    | Some r -> Some r
                    | None ->
                        let answer =
                            if decodedImages.Count >= DecodedImagesCap then makeVmError "image limit"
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
                        imageCachePut ImageCacheCap imageCache url answer
                        Some answer
            | 30 when payload.Length >= 5 ->
                let r : WireReader = { Data = payload; Pos = 1 }
                match wrInt r with
                | Ok count when count >= 1 && count <= 64 ->
                    let out = ResizeArray<byte>()
                    out.Add 30uy
                    vmWrI32 out count
                    let mutable inlineBudget = 262144
                    for _ = 0 to count - 1 do
                        match wrString r with
                        | Error e ->
                            out.Add 2uy
                            vmWrUtf16 out e
                        | Ok url ->
                            let answer =
                                match imageCacheGet imageCache url with
                                | Some v -> v
                                | None ->
                                    let a =
                                        if decodedImages.Count >= DecodedImagesCap then makeVmError "image limit"
                                        else
                                            match cachedFetch url with
                                            | Ok (_, status, ct, body) when status >= 200 && status < 400 && body.Length > 0 ->
                                                if isSvgPayload ct url body then
                                                    subresourceChanged <- true
                                                    let svgOut = ResizeArray<byte>()
                                                    svgOut.Add 10uy
                                                    vmWrI32 svgOut 0
                                                    vmWrUtf16 svgOut "image/svg+xml"
                                                    (svgOut.ToArray(), Some body)
                                                else
                                                    match decodeRasterImage body with
                                                    | Some fb ->
                                                        subresourceChanged <- true
                                                        decodedImages.Add (fb.W, fb.H, fb)
                                                        let handle = decodedImages.Count
                                                        putS "[WEB-LIVE] IMG handle="; putd handle
                                                        putS " "; putd fb.W; putS "x"; putd fb.H; nl ()
                                                        let imgOut = Array.zeroCreate<byte> 13
                                                        imgOut.[0] <- 7uy
                                                        vmWrI32LeArr imgOut 1 handle
                                                        vmWrI32LeArr imgOut 5 fb.W
                                                        vmWrI32LeArr imgOut 9 fb.H
                                                        (imgOut, None)
                                                    | None ->
                                                        makeVmError "unsupported image"
                                            | Ok (_, status, _, _) -> makeVmError (httpStatusErr status)
                                            | Error e -> makeVmError e
                                    imageCachePut ImageCacheCap imageCache url a
                                    a
                            let (rep, extraOpt) = answer
                            if rep.Length >= 13 && rep.[0] = 7uy then
                                for k = 0 to 12 do out.Add rep.[k]
                            elif rep.Length >= 5 && rep.[0] = 10uy then
                                match extraOpt with
                                | Some svgBytes when svgBytes.Length <= 32768 && svgBytes.Length <= inlineBudget ->
                                    inlineBudget <- inlineBudget - svgBytes.Length
                                    out.Add 10uy
                                    vmWrUtf16 out "image/svg+xml"
                                    vmWrI32 out svgBytes.Length
                                    for k = 0 to svgBytes.Length - 1 do out.Add svgBytes.[k]
                                | _ ->
                                    out.Add 11uy
                            elif rep.Length >= 1 && rep.[0] = 2uy then
                                for k = 0 to rep.Length - 1 do out.Add rep.[k]
                            else
                                out.Add 12uy
                    Some (out.ToArray(), None)
                | _ -> Some (makeVmError "invalid image batch")
            | 9 -> Some (makeVmError "system fonts")
            | 31 when payload.Length >= 5 ->
                let r : WireReader = { Data = payload; Pos = 1 }
                match wrInt r with
                | Ok count when count >= 1 && count <= 64 ->
                    let out = ResizeArray<byte>()
                    out.Add 31uy
                    vmWrI32 out count
                    for _ = 0 to count - 1 do
                        let _ = wrString r
                        out.Add 2uy
                        vmWrUtf16 out "system fonts"
                    Some (out.ToArray(), None)
                | _ -> Some (makeVmError "invalid font batch")
            | _ ->
                let res = dispatchHostQuery hostState payload
                if hostState.SubresourceChanged then
                    subresourceChanged <- true
                    hostState.SubresourceChanged <- false
                res
        let mutable ok = WebNet.init netEp && presentCurrent display.Frame
        if ok then putS "[WEB-LIVE] chrome ready\n"
        let renderAtScroll (scrollYVal: float) =
            match activeSess with
            | None -> ()
            | Some sess ->
                match VmProbe.callSession sess (Platform.VmDocumentSession.encodeRenderFrame (float winW) (float viewH) 1.0 0.0 scrollYVal) 2000000 with
                | Error e ->
                    putS "[WEB-LIVE] SCROLL RENDER FAIL: "; putS e; nl ()
                | Ok (frameReply, _) ->
                    match Platform.VmDocumentSession.decodeFrameReply frameReply with
                    | Error e ->
                        putS "[WEB-LIVE] SCROLL DECODE FAIL: "; putS e; nl ()
                    | Ok f ->
                        scheduleFrame f.FiniteAnimRemainingMs
                        display.Background <- Rbt.Renderer.Types.Color.rgba f.BgR f.BgG f.BgB f.BgA
                        let resolveImage id = resolveAnyImage id
                        if not f.OpsUnchanged && f.OpsLength > 0 then
                            lastOpsBuf <- frameReply
                            lastOpsOff <- f.OpsOffset
                            lastOpsLen <- f.OpsLength
                        if lastOpsLen > 0 then
                            syncPaintDoc ()
                            WebPaint.paint display lastOpsBuf lastOpsOff lastOpsLen 0.0 scrollYVal resolveImage |> ignore
                        presentCurrent display.Frame |> ignore
                        putS "[WEB-LIVE] SCROLL y="; putd (int scrollYVal); nl ()
        let renderCurrentFrame (logChange: bool) =
            match activeSess with
            | None -> ()
            | Some sess ->
                let prevOpsLen = lastOpsLen
                match VmProbe.callSession sess (Platform.VmDocumentSession.encodeRenderFrame (float winW) (float viewH) 1.0 0.0 scrollY) 2000000 with
                | Error e ->
                    putS "[WEB-LIVE] FRAME FAIL: "; putS e; nl ()
                | Ok (frameReply, _) ->
                    match Platform.VmDocumentSession.decodeFrameReply frameReply with
                    | Error e ->
                        putS "[WEB-LIVE] FRAME DECODE FAIL: "; putS e; nl ()
                    | Ok f ->
                        scheduleFrame f.FiniteAnimRemainingMs
                        display.Background <- Rbt.Renderer.Types.Color.rgba f.BgR f.BgG f.BgB f.BgA
                        let resolveImage id = resolveAnyImage id
                        if not f.OpsUnchanged && f.OpsLength > 0 then
                            lastOpsBuf <- frameReply
                            lastOpsOff <- f.OpsOffset
                            lastOpsLen <- f.OpsLength
                            syncPaintDoc ()
                            WebPaint.paint display lastOpsBuf lastOpsOff lastOpsLen 0.0 scrollY resolveImage |> ignore
                            let presentOk = presentCurrent display.Frame
                            if logChange && f.OpsLength <> prevOpsLen then
                                putS "[WEB-LIVE] FRAME ops_bytes="; putd f.OpsLength
                                putS " imgs="; putd decodedImages.Count
                                putS " anim_ms="; putd f.FiniteAnimRemainingMs
                                putS " timers="; putd activeTimerHints.Count
                                putS " present_ok="; putd (if presentOk then 1 else 0)
                                nl ()
        let isGetOrHead (m: string) : bool =
            let mb = Array.init m.Length (fun i -> byte m.[i])
            matchAsciiCI mb 0 mb.Length "GET" || matchAsciiCI mb 0 mb.Length "HEAD"
        let fetchAsync (methodName: string) (rawUrl: string) : Result<int * string * byte[], string> =
            let resolvedUrl = Platform.VmDocumentSession.resolveUrl currentUrl rawUrl
            putS "[WEB-LIVE] FETCH-JS "; putS methodName; putS " "; putS resolvedUrl; nl ()
            if isGetOrHead methodName then
                match cachedFetch resolvedUrl with
                | Ok (_effUrl, status, ct, body) -> Ok (status, ct, body)
                | Error e -> Error e
            else
                Error ("unsupported fetch method: " + methodName)
        let moduleFetch (url: string) : Result<string, string> =
            match cachedFetch url with
            | Ok (_effUrl, status, _, body) when status >= 200 && status < 400 ->
                Ok (Platform.RjsAbi.utf8Decode body 0 body.Length)
            | Ok (_, status, _, _) ->
                Error ("http error " + string status)
            | Error e -> Error e
        let mutable vmConsolePos = 0L
        let pumpPendingTurns (maxBatch: int) : bool =
            match activeSess with
            | None -> false
            | Some sess ->
                let mutable count = 0
                let mutable more = pendingTurns
                let mutable valid = true
                while valid && count < maxBatch && BrowserVmSlots.turnReady sess.State activeTimerHints more do
                    match VmProbe.callSession sess (Platform.VmDocumentSession.encodeTurn ()) 500000 with
                    | Ok (tr, _) ->
                        match Platform.VmDocumentSession.decodeTurnReply tr with
                        | Ok m -> more <- m
                        | Error e -> putS "[WEB-LIVE] TURN DECODE FAIL: "; putS e; nl (); valid <- false
                    | Error e -> putS "[WEB-LIVE] TURN FAIL: "; putS e; nl (); valid <- false
                    count <- count + 1
                if count > 0 then
                    vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "pump" vmConsolePos logLine
                    pendingTurns <- more
                // A failed VM cannot consume a ready hint. Don't keep
                // scheduling the same failing call at an expired deadline.
                if not valid then closeActiveSession ()
                valid && count > 0
        let mutable pendingNavUrl : string option = None
        let dispatchViewportInput (ev: Platform.VmDocumentSession.VmInputEvent) =
            match activeSess with
            | None -> ()
            | Some sess ->
                match VmProbe.callSession sess (Platform.VmDocumentSession.encodeInputEvent ev) 500000 with
                | Error e ->
                    putS "[WEB-LIVE] INPUT FAIL: "; putS e; nl ()
                | Ok (reply, _) ->
                    match Platform.VmDocumentSession.decodeInputResult reply with
                    | Error e ->
                        putS "[WEB-LIVE] INPUT DECODE FAIL: "; putS e; nl ()
                    | Ok ir ->
                        match ir.Navigate with
                        | Some target when target.Length > 0 ->
                            pendingNavUrl <- Some target
                        | _ -> ()
                        match ir.ScrollY with
                        | Some sy ->
                            scrollY <- max 0.0 (min 1048576.0 sy)
                        | None -> ()
                        if ir.ScrollY.IsSome then scrollDirty <- true
                        if ir.ScrollY.IsSome || ir.LayoutDirty || ir.PaintDirty then pendingTurns <- true
        let navigateLive (url: string) =
            if not (cfg.Policy.AllowNavigation url) then
                cfg.Policy.OnBlockedNavigation url
                setStatus "Blocked"
                presentCurrent display.Frame |> ignore
            else
                closeActiveSession ()
                resetPageState ()
                hostState.Canvases.Clear()
                minimalStatus <- ""
                installablePwa <- None
                match chromeOpt with
                | Some c -> BrowserChrome.setPwaState c false false
                | None -> ()
                putS "[WEB-LIVE] FETCH "; putS url; nl ()
                match fetchHttpFollow anchors nowSec (Some cfg.Policy.AllowNavigation) (Some cfg.Policy.OnBlockedNavigation) url with
                | Error e ->
                    putS "[WEB-LIVE] FETCH FAIL: "; putS e; nl ()
                    let blocked = e.StartsWith("blocked cross-origin")
                    if not blocked then currentUrl <- url
                    setStatus (if blocked then "Blocked" else "Fetch failed")
                    presentCurrent display.Frame |> ignore
                | Ok (finalUrl, status, _, body) ->
                    if not (cfg.Policy.AllowNavigation finalUrl) then
                        cfg.Policy.OnBlockedNavigation finalUrl
                        setStatus "Blocked"
                        presentCurrent display.Frame |> ignore
                    else
                        currentUrl <- finalUrl
                        putS "[WEB-LIVE] FETCHED url="; putS finalUrl; putS " status="; putd status; putS " bytes="; putd body.Length; nl ()
                        match chromeOpt, cfg.PwaInstaller with
                        | Some c, Some _ when status >= 200 && status < 300 ->
                            match discoverManifestPwa anchors nowSec finalUrl body with
                            | Some pwa ->
                                installablePwa <- Some pwa
                                BrowserChrome.setPwaState c true false
                                putS "[WEB-LIVE] PWA MANIFEST id="; putS pwa.AppId
                                putS " name=\""; putS pwa.Name
                                putS "\" start="; putS pwa.StartUrl
                                putS " origin="; putS pwa.Origin; nl ()
                            | None -> ()
                        | _ -> ()
                        let audioGraph = WebAudio.createGraph 48000
                        WebAudio.attachRing audioGraph (WebAudio.createPcmRing 48000)
                        let gpuBackend =
                            let swBackend = BrowserVmSlots.createSoftwareGpuBackendWithAudio (Some (WebAudio.dispatchAudioOp audioGraph))
                            if vgpuIsVirglReady () then
                                putS "[WEB-LIVE] GPU backend: VirGL3D + software fallback\n"
                            swBackend
                        let presentGpuCanvas (w: int) (h: int) (rgba: byte[]) : int =
                            if w <= 0 || h <= 0 || rgba.Length < w * h * 4 then -1
                            else
                                let nodeId = 0x40000001
                                match hEnsureCanvas hostState nodeId w h with
                                | None -> -1
                                | Some surf ->
#if RBT
                                    let dst = surf.Fb.Px
#else
                                    let dst = surf.Fb.Px.Span
#endif
                                    let count = w * h
                                    let mutable i = 0
                                    let mutable o = 0
                                    while i < count do
                                        let a = uint32 rgba.[o + 3]
                                        if a = 255u then
                                            // Fast path: opaque pixel, zero premul multiply/div
                                            dst.[i] <- 0xFF000000u ||| (uint32 rgba.[o] <<< 16) ||| (uint32 rgba.[o + 1] <<< 8) ||| uint32 rgba.[o + 2]
                                        elif a = 0u then
                                            dst.[i] <- 0u
                                        else
                                            let r = (uint32 rgba.[o] * a + 127u) / 255u
                                            let g = (uint32 rgba.[o + 1] * a + 127u) / 255u
                                            let b = (uint32 rgba.[o + 2] * a + 127u) / 255u
                                            dst.[i] <- (a <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| b
                                        i <- i + 1
                                        o <- o + 4
                                    subresourceChanged <- true
                                    0
                        match BrowserRjsHost.openSessionWithGpu gate vmImg (Some engineQuery) (Some moduleFetch) (Some tryGetCachedShm) activeTimerHints (Some fetchAsync) (Some gpuBackend) (Some presentGpuCanvas) logLine with
                        | Error e ->
                            putS "[WEB-LIVE] VM OPEN FAIL: "; putS e; nl ()
                            setStatus "VM open failed"
                            presentCurrent display.Frame |> ignore
                        | Ok sess ->
                            let mutable keepSession = false
                            vmConsolePos <- 0L
                            let openReq = Platform.VmDocumentSession.encodeOpenDocument finalUrl body (float winW) (float viewH) 1.0
                            match VmProbe.callSession sess openReq 2000000 with
                            | Error e ->
                                putS "[WEB-LIVE] OPEN FAIL: "; putS e; nl ()
                                vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "open" vmConsolePos logLine
                            | Ok (openReply, openSys) ->
                                vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "open" vmConsolePos logLine
                                let openTag = if openReply.Length > 0 then int openReply.[0] else -1
                                putS "[WEB-LIVE] OPENED status="; putd openTag; putS " syscalls="; putd openSys; nl ()
                                if openTag = 0 then
                                    let mutable instMore = false
                                    match VmProbe.callSession sess (Platform.VmDocumentSession.encodeFinishInstall 0) 2000000 with
                                    | Error e ->
                                        putS "[WEB-LIVE] INSTALL FAIL: "; putS e; nl ()
                                    | Ok (instReply, instSys) ->
                                        match Platform.VmDocumentSession.decodeTurnReply instReply with
                                        | Ok m -> instMore <- m
                                        | Error instErr ->
                                            putS "[WEB-LIVE] INSTALL ERR: "; putS instErr; nl ()
                                        putS "[WEB-LIVE] INSTALLED more="; putd (if instMore then 1 else 0); putS " syscalls="; putd instSys; nl ()
                                    vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "install" vmConsolePos logLine
                                    let mutable turns = 0
                                    while turns < MaxVmTurns && BrowserVmSlots.turnReady sess.State activeTimerHints instMore do
                                        match VmProbe.callSession sess (Platform.VmDocumentSession.encodeTurn ()) 500000 with
                                        | Ok (tr, _) ->
                                            match Platform.VmDocumentSession.decodeTurnReply tr with
                                            | Ok m -> instMore <- m
                                            | Error _ -> instMore <- false
                                        | Error _ -> instMore <- false
                                        turns <- turns + 1
                                    let dueMs =
                                        match BrowserVmSlots.nextTimerDueInMs sess.State activeTimerHints with
                                        | Some d ->
                                            if d > 2147483647L then 2147483647
                                            elif d < -2147483648L then -2147483648
                                            else int d
                                        | None -> -1
                                    putS "[WEB-LIVE] TURNS count="; putd turns
                                    putS " more="; putd (if instMore then 1 else 0)
                                    putS " timers="; putd activeTimerHints.Count
                                    putS " next_ms="; putd dueMs
                                    putS " async="; putd activeTimerHints.PendingAsyncCount
                                    nl ()
                                    vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "turns" vmConsolePos logLine
                                    pendingTurns <- instMore
                                    let mutable frameResult : Result<byte[] * int, string> = Error "not rendered"
                                    let mutable renderPass = 0
                                    let mutable settleMore = true
                                    while settleMore && renderPass < MaxRenderPasses do
                                        subresourceChanged <- false
                                        frameResult <- VmProbe.callSession sess (Platform.VmDocumentSession.encodeRenderFrame (float winW) (float viewH) 1.0 0.0 0.0) 2000000
                                        settleMore <- subresourceChanged && (match frameResult with Ok _ -> true | Error _ -> false)
                                        renderPass <- renderPass + 1
                                    vmConsolePos <- BrowserRjsHost.dumpVmConsole sess "render" vmConsolePos logLine
                                    match frameResult with
                                    | Error e ->
                                        putS "[WEB-LIVE] RENDER FAIL: "; putS e; nl ()
                                    | Ok (frameReply, frameSys) ->
                                        match Platform.VmDocumentSession.decodeFrameReply frameReply with
                                        | Error e ->
                                            putS "[WEB-LIVE] DECODE FAIL: "; putS e; nl ()
                                        | Ok f ->
                                            scheduleFrame f.FiniteAnimRemainingMs
                                            display.Background <- Rbt.Renderer.Types.Color.rgba f.BgR f.BgG f.BgB f.BgA
                                            let resolveImage id = resolveAnyImage id
                                            if not f.OpsUnchanged && f.OpsLength > 0 then
                                                lastOpsBuf <- frameReply
                                                lastOpsOff <- f.OpsOffset
                                                lastOpsLen <- f.OpsLength
                                            let paintOk =
                                                if f.OpsUnchanged || f.OpsLength <= 0 then true
                                                else
                                                    syncPaintDoc ()
                                                    WebPaint.paint display frameReply f.OpsOffset f.OpsLength 0.0 0.0 resolveImage
                                            match chromeOpt with
                                            | Some c -> BrowserChrome.commit c (BrowserChrome.active c) finalUrl f.Title
                                            | None -> minimalStatus <- ""
                                            let presentOk = presentCurrent display.Frame
                                            keepSession <- true
                                            putS "[WEB-LIVE] RENDERED url="; putS finalUrl
                                            putS " title=\""; putS f.Title
                                            putS "\" ops_bytes="; putd f.OpsLength
                                            putS " imgs="; putd decodedImages.Count
                                            putS " syscalls="; putd frameSys
                                            putS " paint_ok="; putd (if paintOk then 1 else 0)
                                            putS " present_ok="; putd (if presentOk then 1 else 0)
                                            nl ()
                                else
                                    let struct (errMsg, _) = Platform.VmDocumentSession.rdVmString openReply 1
                                    putS "[WEB-LIVE] OPEN ERR: "; putS errMsg; nl ()
                            if keepSession then
                                activeSess <- Some sess
                            else
                                VmProbe.closeSession sess
        if ok && cfg.InitialUrl <> "" then
            navigateLive cfg.InitialUrl
        let wait = WebHost.windowWait surface netEp cfg.NavRing
        let mutable running = true
        while ok && running do
            let deadline =
                match activeSess with
                | None -> deadlineNever
                | Some _ ->
                    let now = nowUs ()
                    let delay = BrowserVmSlots.nextWakeDelayUs activeTimerHints pendingTurns frameDueUs (int64 now)
                    if delay < 0L then deadlineNever else deadlineAtUs (now + delay * 1L<us>)
            let struct (input, navVal) = wait deadline Never
            let scalar = input.Scalar
            if scalar < 0 || scalar = 0x06000000 then
                running <- false
            elif scalar <> 0 then
                let consumed =
                    match chromeOpt with
                    | Some c ->
                        let used = BrowserChrome.input c scalar input.Mods
                        if used && BrowserChrome.dirty c then
                            ok <- presentCurrent display.Frame
                        used
                    | None ->
                        match cfg.Chrome with
                        | MinimalPwaChrome _ ->
                            match scalar >>> 24 with
                            | 2 ->
                                ptrX <- scalar &&& 4095
                                ptrY <- (scalar >>> 12) &&& 4095
                                ptrY < PwaBarH
                            | 3 when scalar = 0x03010110 && ptrY < PwaBarH ->
                                if inPwaReloadBtn winW ptrX ptrY then
                                    navigateLive (if currentUrl <> "" then currentUrl else cfg.InitialUrl)
                                true
                            | 3 | 4 when ptrY < PwaBarH -> true
                            | 1 when scalar &&& 0x30000 <> 0 ->
                                let code = scalar &&& 65535
                                let ctrl = input.Mods &&& 0x11 <> 0
                                if (code = 19 && ctrl) || code = 63 then
                                    navigateLive (if currentUrl <> "" then currentUrl else cfg.InitialUrl)
                                    true
                                else
                                    false
                            | _ -> false
                        | Chromeless ->
                            match scalar >>> 24 with
                            | 1 when scalar &&& 0x30000 <> 0 ->
                                let code = scalar &&& 65535
                                let ctrl = input.Mods &&& 0x11 <> 0
                                if (code = 19 && ctrl) || code = 63 then
                                    navigateLive (if currentUrl <> "" then currentUrl else cfg.InitialUrl)
                                    true
                                else
                                    false
                            | _ -> false
                        | _ -> false
                if (not consumed) && scalar >>> 24 = 2 then
                    ptrX <- scalar &&& 4095
                    ptrY <- (scalar >>> 12) &&& 4095
                    if ptrY >= barH then
                        dispatchViewportInput (Platform.VmDocumentSession.PointerMove (float ptrX, float (ptrY - barH)))
                elif (not consumed) && scalar = 0x03010110 && ptrY >= barH then
                    dispatchViewportInput (Platform.VmDocumentSession.PointerDown (float ptrX, float (ptrY - barH)))
                elif (not consumed) && scalar = 0x03000110 && ptrY >= barH then
                    dispatchViewportInput (Platform.VmDocumentSession.PointerUp (float ptrX, float (ptrY - barH)))
                elif (not consumed) && scalar >>> 24 = 4 then
                    let raw = scalar &&& 0xFFF
                    let delta = if raw >= 2048 then raw - 4096 else raw
                    if delta <> 0 then
                        let nextY = max 0.0 (min 1048576.0 (scrollY + float delta * 48.0))
                        if nextY <> scrollY then
                            scrollY <- nextY
                            renderAtScroll scrollY
                        if ptrY >= barH then
                            dispatchViewportInput (Platform.VmDocumentSession.Wheel (float ptrX, float (ptrY - barH), 0.0, float delta * 48.0))
                elif scalar >>> 16 = 0x101 then
                    let keyCode = scalar &&& 0xFFFF
                    if not consumed then
                        let shift = input.Mods &&& 0x22 <> 0
                        let ctrl = input.Mods &&& 0x11 <> 0
                        match App.KeyMap.translate (keyCode + 8) shift with
                        | Some text when text.Length > 0 ->
                            dispatchViewportInput (Platform.VmDocumentSession.KeyDown (text, shift, ctrl))
                        | _ -> ()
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
                elif (not consumed) && scalar >>> 16 = 0x100 then
                    let keyCode = scalar &&& 0xFFFF
                    let shift = input.Mods &&& 0x22 <> 0
                    let ctrl = input.Mods &&& 0x11 <> 0
                    match App.KeyMap.translate (keyCode + 8) shift with
                    | Some text when text.Length > 0 ->
                        dispatchViewportInput (Platform.VmDocumentSession.KeyUp (text, shift, ctrl))
                    | _ -> ()
            match pendingNavUrl with
            | Some nextUrl ->
                pendingNavUrl <- None
                navigateLive nextUrl
            | None -> ()
            match chromeOpt with
            | Some c ->
                match BrowserChrome.take c with
                | Some action when action.Kind = BrowserChrome.Navigate || action.Kind = BrowserChrome.Reload ->
                    navigateLive action.Url
                | Some action when action.Kind = BrowserChrome.InstallPwa ->
                    match installablePwa, cfg.PwaInstaller with
                    | Some pwa, Some mgr ->
                        if AppManager.registerPwa mgr pwa.AppId pwa.Name pwa.StartUrl pwa.Origin then
                            BrowserChrome.setPwaState c true true
                            presentCurrent display.Frame |> ignore
                            putS "[WEB-LIVE] PWA INSTALLED id="; putS pwa.AppId; putS " name=\""; putS pwa.Name; putS "\"\n"
                        else
                            putS "[WEB-LIVE] PWA INSTALL FAIL id="; putS pwa.AppId; nl ()
                    | _ -> ()
                | _ -> ()
            | None -> ()
            if ok && running then
                match navVal with
                | 1 -> navigateLive "http://10.0.100.20:8080/"
                | 2 -> navigateLive "https://www.sqlite.org/"
                | 3 -> navigateLive "https://xkcd.com/"
                | _ -> ()
                // Run one bounded batch after *every* wake, including
                // chrome-only input. Navigation may have replaced the VM.
                if activeSess.IsSome then
                    let inputDirty = pendingTurns && scalar <> 0
                    let ran = pumpPendingTurns 8
                    if scrollDirty then
                        scrollDirty <- false
                        renderAtScroll scrollY
                    elif ran || (frameDueUs >= 0L && int64 (nowUs ()) >= frameDueUs) then
                        frameDueUs <- -1L
                        renderCurrentFrame (not inputDirty)
        putS "[WEB-LIVE] EXIT ok="; putd (if ok then 1 else 0); putS " running="; putd (if running then 1 else 0); nl ()
        closeActiveSession ()
        releaseFetchedCache ()
        match chromeOpt with
        | Some c -> BrowserChrome.dispose c
        | None -> ()
        RawSurface.retire surface
        netCloseEndpoint netEp
    match cfg.PwaInstaller with
    | Some mgr -> AppManager.closeClient mgr
    | None -> ()
    if fontPack <> noFrozenBuf then bufFrozenRelease fontPack
    if caBuf <> noFrozenBuf then bufFrozenRelease caBuf
    bufFrozenRelease vmImg

let private runShellChild (gate, epoch, port, netEp, caBuf, fontPack, vmImg, spec: ShellSpawnSpec) =
    let policy =
        match spec.OriginAllowlist with
        | Some origins -> pwaOriginPolicy origins
        | None -> defaultOpenPolicy
    let cfg : ShellConfig =
        { Chrome = spec.Chrome
          Policy = policy
          InitialUrl = spec.InitialUrl
          StorageVfsRoot = spec.StorageVfsRoot
          ProfileId = spec.ProfileId
          Generation = spec.Generation
          WinW = spec.WinW
          WinH = spec.WinH
          NavRing = spec.NavRing
          PwaInstaller = spec.PwaInstaller }
    runShell (gate, epoch, port, netEp, caBuf, fontPack, vmImg, cfg)

let spawnShellWithNetRevoke gate epoch port netFactory caBuf fontPack vmImage (spec: ShellSpawnSpec) (netRevoked: bool) (registerNetRevoker: ((unit -> unit) -> unit) option) : ProcIdentity =
    if netRevoked then
        gpuClosePort port
        match spec.PwaInstaller with Some m -> AppManager.closeClient m | None -> ()
        putS "[WEB-LIVE] DENIED Net/1 revoked by AppHost/1\n"
        0L<procidentity>
    else
        let safeSpec =
            { spec with
                OriginAllowlist = Option.map copyStrings spec.OriginAllowlist }
        let mutable pendingRevoke : (unit -> unit) option = None
        let abort child =
            match pendingRevoke with
            | Some r -> r (); pendingRevoke <- None
            | None -> ()
            endpointAbort child
            bufFrozenReclaim vmImage child
            if caBuf <> noFrozenBuf then bufFrozenReclaim caBuf child
            if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
        let id =
            spawnWithWiring "browser-vm" 0 (heapSize 536870912L<bytes>) 524288L<bytes>
                (fun child ->
                    let bound = gpuBindPort port child
                    let struct (ep, revokeNet) = netWebDelegateRevocable netFactory child
                    pendingRevoke <- Some revokeNet
                    let movedInstaller =
                        match safeSpec.PwaInstaller with
                        | Some mgr ->
                            let m = AppManager.moveClient mgr child
                            if AppManager.clientAvailable m then Some m else None
                        | None -> None
                    let installerOk = safeSpec.PwaInstaller.IsNone || movedInstaller.IsSome
                    if not (gpuPortAvailable bound) || not (netEndpointValid ep) || not installerOk || not (bufFrozenShare vmImage child) then
                        revokeNet ()
                        pendingRevoke <- None
                        match movedInstaller with Some m -> AppManager.closeClient m | None -> ()
                        None
                    elif caBuf <> noFrozenBuf && not (bufFrozenShare caBuf child) then
                        revokeNet ()
                        pendingRevoke <- None
                        match movedInstaller with Some m -> AppManager.closeClient m | None -> ()
                        bufFrozenReclaim vmImage child
                        None
                    elif fontPack <> noFrozenBuf && not (bufFrozenShare fontPack child) then
                        revokeNet ()
                        pendingRevoke <- None
                        match movedInstaller with Some m -> AppManager.closeClient m | None -> ()
                        bufFrozenReclaim vmImage child
                        if caBuf <> noFrozenBuf then bufFrozenReclaim caBuf child
                        None
                    else
                        Some (gate, epoch, bound, ep, caBuf, fontPack, vmImage, { safeSpec with PwaInstaller = movedInstaller })) runShellChild abort
        if int64 id = 0L then
            match pendingRevoke with Some r -> r () | None -> ()
            gpuClosePort port
            match spec.PwaInstaller with Some m -> AppManager.closeClient m | None -> ()
            putS "[WEB-LIVE] FAIL wiring\n"
        else
            match pendingRevoke, registerNetRevoker with
            | Some r, Some reg -> reg r
            | _ -> ()
        id

let spawnShell gate epoch port netFactory caBuf fontPack vmImage (spec: ShellSpawnSpec) : ProcIdentity =
    spawnShellWithNetRevoke gate epoch port netFactory caBuf fontPack vmImage spec false None

let createPwaHost gate epoch netFactory caBuf fontPack vmImage : AppRunner.IPwaHost<GpuPort, ProcIdentity> =
    { HostId = "rbt-browser"
      SupportsMinimalChrome = true
      SupportsOriginLock = true
      LaunchPwa = fun (req: AppRunner.PwaLaunchRequest) (port: GpuPort) ->
          let badge = pwaOriginBadge req.AllowedOrigins
          let chrome =
              if req.MinimalChrome then Chromeless
              else FullChrome
          let spec : ShellSpawnSpec =
              { Chrome = chrome
                OriginAllowlist = Some (copyStrings req.AllowedOrigins)
                InitialUrl = req.StartUrl
                StorageVfsRoot = req.StorageVfsRoot
                ProfileId = req.ProfileId
                Generation = req.Generation
                WinW = req.WinW
                WinH = req.WinH
                NavRing = 0
                PwaInstaller = None }
          spawnShell gate epoch port netFactory caBuf fontPack vmImage spec }

let startVmLiveSizedRevocable gate epoch port netFactory caBuf fontPack vmImage initialUrl winW winH navRing pwaInstaller netRevoked registerNetRevoker =
    let spec : ShellSpawnSpec =
        { Chrome = FullChrome
          OriginAllowlist = None
          InitialUrl = initialUrl
          StorageVfsRoot = ""
          ProfileId = ""
          Generation = 0
          WinW = winW
          WinH = winH
          NavRing = navRing
          PwaInstaller = pwaInstaller }
    spawnShellWithNetRevoke gate epoch port netFactory caBuf fontPack vmImage spec netRevoked registerNetRevoker

let startVmLiveSized gate epoch port netFactory caBuf fontPack vmImage initialUrl winW winH navRing pwaInstaller =
    startVmLiveSizedRevocable gate epoch port netFactory caBuf fontPack vmImage initialUrl winW winH navRing pwaInstaller false None

let startVmLive gate epoch port netFactory caBuf fontPack vmImage initialUrl =
    startVmLiveSized gate epoch port netFactory caBuf fontPack vmImage initialUrl 800 590 0 None
#endif

