/// Trusted WinHTTP launch config. One origin pinned to one address, in exactly one form:
///   http://hostname:port@a.b.c.d
///   https://hostname:port@a.b.c.d LF <one DER root certificate>
/// There are no defaults. Anything else is refused.
module WebConfig

type Config =
    { Secure: bool
      Host: string
      Port: int
      Ip: uint32
      Roots: byte[][] }

/// Larger than any real origin line plus root certificate.
let maxConfig = 65536

let private isDigit (b: byte) = b >= 48uy && b <= 57uy

let private lower (b: byte) = if b >= 65uy && b <= 90uy then b + 32uy else b

let private startsWith (data: byte[]) (prefix: string) =
    let mutable ok = data.Length >= prefix.Length
    let mutable i = 0
    while ok && i < prefix.Length do
        if int data.[i] <> int prefix.[i] then ok <- false
        i <- i + 1
    ok

/// First index of a byte in [start, stop), or -1.
let private find (data: byte[]) (start: int) (stop: int) (value: byte) =
    let mutable found = -1
    let mutable i = start
    while found < 0 && i < stop do
        if data.[i] = value then found <- i
        i <- i + 1
    found

/// Decimal in [start, stop) with no sign, leading zero or value above limit; else -1.
let private number (data: byte[]) (start: int) (stop: int) (limit: int) =
    if stop <= start || stop - start > 5 || (data.[start] = 48uy && stop - start > 1) then -1
    else
        let mutable value = 0
        let mutable i = start
        while value >= 0 && i < stop do
            if isDigit data.[i] then value <- value * 10 + int data.[i] - 48
            else value <- -1
            i <- i + 1
        if value > limit then -1 else value

/// Lowercase DNS name, or "" if invalid. The last label may not start with a digit:
/// some resolvers read names such as 127.1 and 0x7f000001 as addresses.
let private hostName (data: byte[]) (start: int) (stop: int) =
    if stop <= start || stop - start > 253 then ""
    else
        let mutable ok = true
        let mutable label = start
        let mutable i = start
        while ok && i <= stop do
            if i = stop || data.[i] = 46uy then
                if i = label || i - label > 63 || data.[label] = 45uy || data.[i - 1] = 45uy then ok <- false
                elif i = stop && isDigit data.[label] then ok <- false
                label <- i + 1
            else
                let c = lower data.[i]
                if not ((c >= 97uy && c <= 122uy) || isDigit c || c = 45uy) then ok <- false
            i <- i + 1
        if not ok then ""
        else
            let mutable name = ""
            for j = start to stop - 1 do
                name <- name + string (char (lower data.[j]))
            name

/// Dotted-quad unicast address, or 0u if invalid. 0.0.0.0/8, multicast and above are refused.
let private address (data: byte[]) (start: int) (stop: int) =
    let mutable ip = 0u
    let mutable ok = true
    let mutable at = start
    for part = 0 to 3 do
        if ok then
            let dot = find data at stop 46uy
            // Only the last part has no dot after it.
            if (part = 3) <> (dot < 0) then ok <- false
            else
                let finish = if part = 3 then stop else dot
                let octet = number data at finish 255
                if octet < 0 || (part = 0 && (octet = 0 || octet >= 224)) then ok <- false
                else
                    ip <- (ip <<< 8) ||| uint32 octet
                    at <- finish + 1
    if ok then ip else 0u

/// The root is only framed here; NtTrust.create must accept it before it is trusted.
let parse (config: byte[]) : Config option =
    if config.Length > maxConfig then None
    else
        let secure = startsWith config "https://"
        if not secure && not (startsWith config "http://") then None
        else
            let start = if secure then 8 else 7
            let line = if secure then find config start config.Length 10uy else config.Length
            // https needs its LF and at least one root byte.
            if line < 0 || (secure && line + 1 >= config.Length) then None
            else
                let colon = find config start line 58uy
                let at = if colon < 0 then -1 else find config colon line 64uy
                if at < 0 then None
                else
                    let host = hostName config start colon
                    let port = number config (colon + 1) at 65535
                    let ip = address config (at + 1) line
                    if host.Length = 0 || port < 1 || ip = 0u then None
                    else
                        let roots =
                            if secure then [| Array.sub config (line + 1) (config.Length - line - 1) |]
                            else [||]
                        Some { Secure = secure; Host = host; Port = port; Ip = ip; Roots = roots }
