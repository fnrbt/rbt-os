module LinuxPaste

// Clipboard transactions for one ComponentLinux portal stream (RCT1 0x0104/0x0105).
//
// Only an isolated, explicitly authorized, non-Android ComponentLinux VM is
// eligible. Authority is the bound Paste.Client: the host binds it to that VM's
// trusted identity, and manages its focus and generation. It does not identify an
// app inside the guest, and nothing the guest sends (label, badge, input claim)
// is consulted. All clipboard text is hex-encoded UTF-8, since RCT1 JSON is ASCII
// only.
//
// Caller contract:
//  - call openStream once per fresh portal stream, and drop it with the stream;
//  - call disconnect on stream reset or close (it is idempotent);
//  - own the client's lifetime: it is shared, and never closed here;
//  - frame (true, json) with HvVsock.rct1EncodeOk, and (false, reason) with
//    HvVsock.rct1EncodeErr.

let private MIME = "text/plain;charset=utf-8"
let private DENIED = "clipboard_denied"
let private PENDING_JSON = "{\"pending\":\"1\"}"
let private MAX_GET_BYTES = 65536
let private MAX_SET_BYTES = 32700 // hex plus JSON must fit a 65536-byte RCT1 payload

// Started is set by the first request and never cleared. A stream is live only
// while Ticket is Some, so completion, failure and disconnect are all terminal.
type private Stream =
    { mutable Started: bool
      mutable Ticket: Paste.Ticket option }

let private hexDigit (nibble: int) : char =
    if nibble < 10 then char (48 + nibble) else char (87 + nibble)

// Canonical lowercase only; -1 for anything else.
let private hexValue (ch: char) : int =
    let c = int ch
    if c >= 48 && c <= 57 then c - 48
    elif c >= 97 && c <= 102 then c - 87
    else -1

let private encodeHex (data: byte[]) : string =
    let chars = Array.zeroCreate<char> (data.Length * 2)
    let mutable i = 0
    while i < data.Length do
        let b = int data.[i] &&& 0xFF
        chars.[i * 2] <- hexDigit (b >>> 4)
        chars.[i * 2 + 1] <- hexDigit (b &&& 0xF)
        i <- i + 1
    System.String(chars)

let private decodeHex (hex: string) : byte[] option =
    let n = hex.Length / 2
    if n < 1 || n > MAX_SET_BYTES || n * 2 <> hex.Length then None
    else
        let out = Array.zeroCreate<byte> n
        let mutable i = 0
        let mutable ok = true
        while ok && i < n do
            let hi = hexValue hex.[i * 2]
            let lo = hexValue hex.[i * 2 + 1]
            if hi < 0 || lo < 0 then ok <- false
            else
                out.[i] <- byte (hi * 16 + lo)
                i <- i + 1
        if ok then Some out else None

// Value of a key, or "" when absent; no accepted field has an empty value.
let private field (fields: (string * string)[]) (key: string) : string =
    let mutable found = ""
    let mutable i = 0
    while i < fields.Length do
        let (k, v) = fields.[i]
        if k = key then found <- v
        i <- i + 1
    found

let private cancelPending (s: Stream) : unit =
    match s.Ticket with
    | Some ticket ->
        s.Ticket <- None
        Paste.cancel ticket
    | None -> ()

let private deny (s: Stream) : bool * string =
    s.Started <- true
    cancelPending s
    (false, DENIED)

let private startGet (s: Stream) (client: Paste.Client) : bool * string =
    s.Started <- true
    match Paste.request client with
    | Some ticket ->
        s.Ticket <- Some ticket
        (true, PENDING_JSON)
    | None -> deny s

let private pollGet (s: Stream) : bool * string =
    match s.Ticket with
    | None -> deny s
    | Some ticket ->
        match Paste.poll ticket with
        | Paste.Pending -> (true, PENDING_JSON)
        | Paste.Cancelled ->
            s.Ticket <- None
            (false, DENIED)
        | Paste.Delivered data ->
            s.Ticket <- None
            if data.Length < 1 || data.Length > MAX_GET_BYTES then (false, DENIED)
            else (true, "{\"mime\":\"" + MIME + "\",\"hex\":\"" + encodeHex data + "\"}")

// Exactly three fields, with all three required keys present, leaves no room for
// an extra or duplicate key.
let private set (s: Stream) (client: Paste.Client) (fields: (string * string)[]) : bool * string =
    s.Started <- true
    let sensitive = field fields "sensitive"
    if fields.Length <> 3
       || field fields "mime" <> MIME
       || (sensitive <> "0" && sensitive <> "1") then deny s
    else
        match decodeHex (field fields "hex") with
        | Some data ->
            if Paste.offer client (sensitive = "1") data then (true, "{\"ok\":true}")
            else deny s
        | None -> deny s

/// Bind one fresh portal stream to its VM's client; returns (request, disconnect).
/// The stream carries a single transaction: one SET, or one GET {} followed by
/// GET {"op":"poll"} until it resolves. Anything else is refused and ends it.
let openStream (client: Paste.Client) : (uint16 -> (string * string)[] -> bool * string) * (unit -> unit) =
    let s : Stream = { Started = false; Ticket = None }
    let request (msgType: uint16) (fields: (string * string)[]) : bool * string =
        if msgType = HvVsock.RCT1_PORTAL_CLIPBOARD_GET then
            if not s.Started && fields.Length = 0 then startGet s client
            elif fields.Length = 1 && field fields "op" = "poll" then pollGet s
            else deny s
        elif msgType = HvVsock.RCT1_PORTAL_CLIPBOARD_SET && not s.Started then
            set s client fields
        else deny s
    let disconnect () : unit =
        s.Started <- true
        cancelPending s
    (request, disconnect)
