module ContainersSvc

// Pure-F# TCP control client and CapRpc "Containers/1" service over WebNet.
// Speaks a simple newline-delimited command protocol to a container control
// endpoint (default 10.0.100.2:23750).

type ContainerInfo =
    { Name: string
      Image: string
      Status: string
      Ip: string
      Port: int
      Uptime: string }

type Config =
    { Host: string
      Port: int }

let defaultConfig : Config = { Host = "10.0.100.2"; Port = 23750 }

let private maxResponseBytes = 16384
let private maxRpcTextBytes = 4096
let private readTimeoutMs = 5000L<ms>
let private pollSliceMs = 10L<ms>
let private errWouldBlock = -11

let private emptyInfo : ContainerInfo =
    { Name = ""
      Image = ""
      Status = ""
      Ip = ""
      Port = 0
      Uptime = "" }

// Validate container name: 1..64 ASCII letters/digits/'-'/'_'/'.',
// rejecting flags (leading '-'), dot-traversal ("." / ".."), whitespace,
// newlines, and control characters to prevent command injection.
let isValidName (name: string) : bool =
    let n = name.Length
    if n = 0 || n > 64 then false
    elif name.[0] = '-' || name = "." || name = ".." then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int name.[i]
            let isAlpha = (c >= 65 && c <= 90) || (c >= 97 && c <= 122)
            let isDigit = c >= 48 && c <= 57
            let isPunct = c = 45 || c = 95 || c = 46
            if not (isAlpha || isDigit || isPunct) then ok <- false
            i <- i + 1
        ok

let private isValidCommand (cmd: string) : bool =
    let n = cmd.Length
    if n = 0 || n > 256 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int cmd.[i]
            if c < 32 || c > 126 then ok <- false
            i <- i + 1
        ok

let private isAsciiWs (c: char) : bool =
    c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private stripTrailingCrLf (s: string) : string =
    let mutable endIdx = s.Length
    while endIdx > 0 && (s.[endIdx - 1] = '\r' || s.[endIdx - 1] = '\n') do
        endIdx <- endIdx - 1
    if endIdx = s.Length then s
    elif endIdx = 0 then ""
    else s.Substring(0, endIdx)

let private trimAsciiWs (s: string) : string =
    let n = s.Length
    let mutable startIdx = 0
    while startIdx < n && isAsciiWs s.[startIdx] do
        startIdx <- startIdx + 1
    let mutable endIdx = n
    while endIdx > startIdx && isAsciiWs s.[endIdx - 1] do
        endIdx <- endIdx - 1
    if startIdx = 0 && endIdx = n then s
    elif endIdx <= startIdx then ""
    else s.Substring(startIdx, endIdx - startIdx)

let private parsePort (s: string) : int =
    let t = trimAsciiWs s
    let n = t.Length
    if n = 0 || n > 5 then 0
    else
        let mutable ok = true
        let mutable v = 0
        let mutable i = 0
        while ok && i < n do
            let c = int t.[i]
            if c >= 48 && c <= 57 then
                v <- v * 10 + (c - 48)
            else
                ok <- false
            i <- i + 1
        if ok && v >= 0 && v <= 65535 then v else 0

let private splitOnChar (s: string) (sep: char) : string[] =
    let n = s.Length
    let mutable count = 1
    let mutable i = 0
    while i < n do
        if s.[i] = sep then count <- count + 1
        i <- i + 1
    let out = Array.create count ""
    let mutable idx = 0
    let mutable start = 0
    let mutable pos = 0
    while pos <= n do
        if pos = n || s.[pos] = sep then
            let len = pos - start
            out.[idx] <- if len > 0 then s.Substring(start, len) else ""
            idx <- idx + 1
            start <- pos + 1
        pos <- pos + 1
    out

let private utf8ToBytes (s: string) : byte[] =
    let n = int (strByteLen s)
    let out = Array.zeroCreate<byte> n
    for i = 0 to n - 1 do
        out.[i] <- byte (strByteAt s i)
    out

let private bytesToString (data: byte[]) (len: int) : string =
    if len <= 0 then ""
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable pos = 0
            let mutable acc = ""
            while pos < len do
                let rem = len - pos
                let mutable take = if rem > 4096 then 4096 else rem
                if pos + take < len && ((int data.[pos + take]) &&& 0xC0) = 0x80 then
                    let orig = take
                    while take > 0 && ((int data.[pos + take - 1]) &&& 0xC0) = 0x80 do
                        take <- take - 1
                    if take > 0 && ((int data.[pos + take - 1]) &&& 0xC0) = 0xC0 then
                        take <- take - 1
                    if take = 0 then take <- orig
                for i = 0 to take - 1 do
                    kWr8 tmp (i * 1<bytes>) (int data.[pos + i])
                let piece = strFromBytes tmp (take * 1<bytes>)
                acc <- if pos = 0 then piece else acc + piece
                pos <- pos + take
            pageFreeK tmp
            acc

let private clampRpcText (s: string) : string =
    let n = int (strByteLen s)
    if n <= maxRpcTextBytes then s
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable take = maxRpcTextBytes
            if ((strByteAt s maxRpcTextBytes) &&& 0xC0) = 0x80 then
                while take > 0 && ((strByteAt s (take - 1)) &&& 0xC0) = 0x80 do
                    take <- take - 1
                if take > 0 && ((strByteAt s (take - 1)) &&& 0xC0) = 0xC0 then
                    take <- take - 1
                if take = 0 then take <- maxRpcTextBytes
            for i = 0 to take - 1 do
                kWr8 tmp (i * 1<bytes>) (strByteAt s i)
            let res = strFromBytes tmp (take * 1<bytes>)
            pageFreeK tmp
            res

let private isValidConfig (cfg: Config) : bool =
    cfg.Host.Length > 0 && cfg.Port > 0 && cfg.Port <= 65535

// WebNet holds a single [<PerProc>] client; check endpoint validity explicitly
// and avoid re-initializing if WebNet is already active in this process.
let private ensureNet (netEp: NetEndpoint) : bool =
    if not (netEndpointValid netEp) then false
    elif WebNet.resolve "127.0.0.1" <> 0 then true
    else WebNet.init netEp

let query (netEp: NetEndpoint) (cfg: Config) (cmd: string) : Result<string, string> =
    if not (isValidConfig cfg) then Error "invalid config"
    elif not (isValidCommand cmd) then Error "invalid command"
    elif not (ensureNet netEp) then Error "network init failed"
    else
        let ip = WebNet.resolve cfg.Host
        if ip = 0 then Error ("resolve failed: " + cfg.Host)
        else
            let sock = WebNet.connect ip cfg.Port
            if sock <= 0 then Error ("connect failed: " + cfg.Host)
            else
                let reqBytes = utf8ToBytes (cmd + "\n")
                let mutable sent = 0
                let mutable sendOk = true
                while sendOk && sent < reqBytes.Length do
                    let n = WebNet.send sock reqBytes sent (reqBytes.Length - sent)
                    if n <= 0 then sendOk <- false else sent <- sent + n
                let raw = Array.zeroCreate<byte> maxResponseBytes
                let mutable total = 0
                let mutable readErr = false
                let readDeadline = deadlineInMs readTimeoutMs
                if sendOk then
                    let mutable reading = true
                    while reading && total < maxResponseBytes && not (deadlinePassed readDeadline) do
                        let n = WebNet.tryRecv sock raw total (maxResponseBytes - total)
                        if n > 0 then
                            total <- total + n
                        elif n = 0 then
                            reading <- false
                        elif n = errWouldBlock then
                            syncUntil Never (deadlineEarliest readDeadline (deadlineInMs pollSliceMs)) |> ignore
                        else
                            readErr <- true
                            reading <- false
                WebNet.close sock
                if not sendOk then Error "send failed"
                elif readErr && total = 0 then Error "recv failed"
                elif total = 0 && deadlinePassed readDeadline then Error "timeout"
                else Ok (stripTrailingCrLf (bytesToString raw total))

let parsePs (raw: string) : ContainerInfo[] =
    if raw.Length = 0 then [||]
    else
        let lines = splitOnChar raw '\n'
        let buf = Array.create lines.Length emptyInfo
        let mutable count = 0
        for i = 0 to lines.Length - 1 do
            let line = stripTrailingCrLf lines.[i]
            let trimmed = trimAsciiWs line
            if trimmed.Length > 0 && trimmed.[0] <> '#' then
                let fields = splitOnChar line '\t'
                if fields.Length >= 6 then
                    buf.[count] <-
                        { Name = fields.[0]
                          Image = fields.[1]
                          Status = fields.[2]
                          Ip = fields.[3]
                          Port = parsePort fields.[4]
                          Uptime = fields.[5] }
                    count <- count + 1
        if count = 0 then [||]
        elif count = buf.Length then buf
        else Array.sub buf 0 count

let ps (netEp: NetEndpoint) (cfg: Config) : Result<ContainerInfo[], string> =
    match query netEp cfg "ps" with
    | Ok raw -> Ok (parsePs raw)
    | Error e -> Error e

let inspect (netEp: NetEndpoint) (cfg: Config) (name: string) : Result<string, string> =
    if not (isValidName name) then Error "invalid container name"
    else query netEp cfg ("inspect " + name)

let logs (netEp: NetEndpoint) (cfg: Config) (name: string) : Result<string, string> =
    if not (isValidName name) then Error "invalid container name"
    else query netEp cfg ("logs " + name)

let restart (netEp: NetEndpoint) (cfg: Config) (name: string) : Result<string, string> =
    if not (isValidName name) then Error "invalid container name"
    else query netEp cfg ("restart " + name)

let private rpcErr (msg: string) : CapRpc.Value =
    if msg = "invalid container name" || msg = "invalid config" || msg = "invalid command" then
        CapRpc.Error CapRpc.badType
    elif msg = "restart not permitted" then
        CapRpc.Error CapRpc.denied
    else
        CapRpc.Error CapRpc.closed

let createService (netEp: NetEndpoint) (cfg: Config) (allowRestart: bool) : CapRpc.Value =
    CapRpc.service "Containers/1" [|
        CapRpc.methodOf 2 "ps" CapRpc.emptyKind CapRpc.textKind (fun _ ->
            match query netEp cfg "ps" with
            | Ok raw -> CapRpc.Text (clampRpcText raw)
            | Error e -> rpcErr e)
        CapRpc.methodOf 3 "count" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            match ps netEp cfg with
            | Ok items -> CapRpc.Word (int64 items.Length)
            | Error e -> rpcErr e)
        CapRpc.methodOf 4 "inspect" CapRpc.textKind CapRpc.textKind (fun arg ->
            match arg with
            | CapRpc.Text name ->
                match inspect netEp cfg name with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "logs" CapRpc.textKind CapRpc.textKind (fun arg ->
            match arg with
            | CapRpc.Text name ->
                match logs netEp cfg name with
                | Ok raw -> CapRpc.Text (clampRpcText raw)
                | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 6 "restart" CapRpc.textKind CapRpc.textKind (fun arg ->
            match arg with
            | CapRpc.Text name ->
                if not allowRestart then CapRpc.Error CapRpc.denied
                else
                    match restart netEp cfg name with
                    | Ok raw -> CapRpc.Text (clampRpcText raw)
                    | Error e -> rpcErr e
            | _ -> CapRpc.Error CapRpc.badType)
    |]
