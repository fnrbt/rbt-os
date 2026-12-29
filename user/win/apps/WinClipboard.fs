/// Parent bridge between the trusted WinSurface host and an untrusted NT projection.
/// The guest exchanges UTF-16LE through its private mailbox; Paste carries strict UTF-8.
/// No clipboard text outlives a call here, and none is ever logged.
module WinClipboard

// WinClipboard request numbers, continuing the WinSurface op space.
let private opPrepare = 9
let private opOffer = 10

let private accepted = 1L
let private refused = -1L
let private noPaste = 0L

// The mailbox holds 65536 bytes; one UTF-16 unit stays spare for the guest's terminator.
let private maxUnits = 32767
let private maxUtf16Bytes = maxUnits * 2

let private wmPaste = 0x302L

let private wipe (bytes: byte[]) : unit =
    if not (isNull bytes) then
        let mutable at = 0
        while at < bytes.Length do
            bytes.[at] <- 0uy
            at <- at + 1

/// Little-endian unit at a byte offset. Negative if either byte could not be read.
let private readUnit (read: int -> int) (at: int) : int =
    let low = read at
    let high = read (at + 1)
    low ||| (high <<< 8)

/// Scalar starting at a byte offset, or 0 for NUL, a lone surrogate or a failed read.
let private readScalar (read: int -> int) (byteCount: int) (at: int) : int =
    let first = readUnit read at
    if first <= 0 || first > 0xFFFF then 0
    elif first < 0xD800 || first > 0xDFFF then first
    elif first > 0xDBFF || byteCount - at < 4 then 0
    else
        let second = readUnit read (at + 2)
        if second < 0xDC00 || second > 0xDFFF then 0
        else 0x10000 + ((first - 0xD800) <<< 10) + (second - 0xDC00)

let private utf16Size (scalar: int) : int = if scalar > 0xFFFF then 4 else 2

let private utf8Size (scalar: int) : int =
    if scalar < 0x80 then 1
    elif scalar < 0x800 then 2
    elif scalar < 0x10000 then 3
    else 4

/// Exact UTF-8 length of the mailbox text, or 0 if it is malformed or too long.
let private measureUtf8 (read: int -> int) (byteCount: int) : int =
    let mutable at = 0
    let mutable length = 0
    let mutable valid = true
    while valid && at < byteCount do
        let scalar = readScalar read byteCount at
        if scalar = 0 then valid <- false
        else
            at <- at + utf16Size scalar
            length <- length + utf8Size scalar
            if length > Paste.maxBytes then valid <- false
    if valid then length else 0

let private continuation (scalar: int) (shift: int) : byte =
    byte (0x80 ||| ((scalar >>> shift) &&& 0x3F))

let private putScalar (target: byte[]) (at: int) (scalar: int) (size: int) : unit =
    if size = 1 then target.[at] <- byte scalar
    elif size = 2 then
        target.[at] <- byte (0xC0 ||| (scalar >>> 6))
        target.[at + 1] <- continuation scalar 0
    elif size = 3 then
        target.[at] <- byte (0xE0 ||| (scalar >>> 12))
        target.[at + 1] <- continuation scalar 6
        target.[at + 2] <- continuation scalar 0
    else
        target.[at] <- byte (0xF0 ||| (scalar >>> 18))
        target.[at + 1] <- continuation scalar 12
        target.[at + 2] <- continuation scalar 6
        target.[at + 3] <- continuation scalar 0

/// True only if the text fills `target` exactly. This pass reads the mailbox again, so it
/// checks everything again instead of trusting the measured length.
let private encodeUtf8 (read: int -> int) (byteCount: int) (target: byte[]) : bool =
    let mutable at = 0
    let mutable length = 0
    let mutable valid = true
    while valid && at < byteCount do
        let scalar = readScalar read byteCount at
        let size = utf8Size scalar
        if scalar = 0 || size > target.Length - length then valid <- false
        else
            putScalar target length scalar size
            at <- at + utf16Size scalar
            length <- length + size
    valid && length = target.Length

let private offerText (client: Paste.Client) (read: int -> int) (byteCount: int) (sensitive: bool) : int64 =
    let length = measureUtf8 read byteCount
    if length = 0 then refused
    else
        let text = Array.zeroCreate<byte> length
        // Paste.offer snapshots synchronously, so this copy can be wiped at once.
        let taken = encodeUtf8 read byteCount text && Paste.offer client sensitive text
        wipe text
        if taken then accepted else refused

/// The caller has already checked the session, window, focus, endpoint and record size.
/// op 9 maps the mailbox; op 10 offers `a` bytes of UTF-16LE from it, sensitive if `b` is 1.
let dispatch (client: Paste.Client) (ensure: unit -> bool) (read: int -> int)
             (op: int) (a: int) (b: int) (c: int) (d: int) (e: int) (reserved: int) : int64 =
    if c <> 0 || d <> 0 || e <> 0 || reserved <> 0 then refused
    elif op = opPrepare then
        if a = 0 && b = 0 && ensure () then accepted else refused
    elif op = opOffer then
        if a < 2 || a > maxUtf16Bytes || (a &&& 1) <> 0 || (b <> 0 && b <> 1) then refused
        elif not (ensure ()) then refused
        else offerText client read a (b = 1)
    else refused

/// Final outcome of a request. A failed wait cancels it, so a late approval delivers nothing.
let private await (ticket: Paste.Ticket) (wait: unit -> bool) : Paste.Outcome =
    let mutable outcome = Paste.poll ticket
    let mutable waiting = true
    while waiting do
        match outcome with
        | Paste.Pending ->
            if wait () then outcome <- Paste.poll ticket
            else
                Paste.cancel ticket
                outcome <- Paste.Cancelled
        | Paste.Cancelled | Paste.Delivered _ -> waiting <- false
    outcome

// The three functions below take only text that passed Paste.validText, so a lead byte
// alone gives the length of its sequence and every continuation byte is present.

/// UTF-16 units needed: one per sequence, two for a four-byte one.
let private countUnits (text: byte[]) : int =
    let mutable units = 0
    let mutable at = 0
    while at < text.Length do
        let value = int text.[at]
        if value >= 0xF0 then units <- units + 2
        elif (value &&& 0xC0) <> 0x80 then units <- units + 1
        at <- at + 1
    units

let private decodeScalar (text: byte[]) (at: int) : int =
    let lead = int text.[at]
    if lead < 0x80 then lead
    else
        let second = int text.[at + 1] &&& 0x3F
        if lead < 0xE0 then ((lead &&& 0x1F) <<< 6) ||| second
        else
            let third = int text.[at + 2] &&& 0x3F
            if lead < 0xF0 then ((lead &&& 0x0F) <<< 12) ||| (second <<< 6) ||| third
            else ((lead &&& 0x07) <<< 18) ||| (second <<< 12) ||| (third <<< 6) ||| (int text.[at + 3] &&& 0x3F)

let private writeUnit (write: int -> int -> unit) (at: int) (value: int) : unit =
    write at (value &&& 0xFF)
    write (at + 1) (value >>> 8)

let private writeUtf16 (write: int -> int -> unit) (text: byte[]) : unit =
    let mutable source = 0
    let mutable target = 0
    while source < text.Length do
        let scalar = decodeScalar text source
        if scalar > 0xFFFF then
            let offset = scalar - 0x10000
            writeUnit write target (0xD800 ||| (offset >>> 10))
            writeUnit write (target + 2) (0xDC00 ||| (offset &&& 0x3FF))
        else writeUnit write target scalar
        source <- source + utf8Size scalar
        target <- target + utf16Size scalar

/// Checks everything before the first write, so the guest sees all of the text or none.
let private deliver (write: int -> int -> unit) (text: byte[]) : int64 =
    let units = if Paste.validText text then countUnits text else 0
    if units = 0 || units > maxUnits then noPaste
    else
        writeUtf16 write text
        // WinPoll reply: WM_PASTE with the unit count in wParam.
        (int64 units <<< 16) ||| wmPaste

/// Only for the host's handling of a real Ctrl+V from the compositor; no guest request
/// reaches this. Returns 0 unless the trusted chooser delivered text that fits.
let paste (client: Paste.Client) (ensure: unit -> bool) (write: int -> int -> unit) (wait: unit -> bool) : int64 =
    if not (ensure ()) then noPaste
    else
        match Paste.request client with
        | None -> noPaste
        | Some ticket ->
            match await ticket wait with
            | Paste.Delivered text ->
                let reply = deliver write text
                wipe text
                reply
            | Paste.Pending | Paste.Cancelled -> noPaste
