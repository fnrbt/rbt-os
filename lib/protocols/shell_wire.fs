/// High byte selects a shell operation; the low 56 bits hold either scalar
/// arguments or a borrowed raw page address, valid only during that call.
module ShellWire

[<Literal>]
let Start = 32
[<Literal>]
let Catalog = 33
[<Literal>]
let Windows = 34
[<Literal>]
let Tick = 35
[<Literal>]
let Stats = 36
[<Literal>]
let Blit = 37
[<Literal>]
let Captures = 38
[<Literal>]
let ReservedTop = 39
[<Literal>]
let Move = 40
[<Literal>]
let Press = 41
[<Literal>]
let Release = 42
[<Literal>]
let Scroll = 43
[<Literal>]
let Key = 44
[<Literal>]
let Launcher = 45
[<Literal>]
let Help = 46
[<Literal>]
let Dismiss = 47
[<Literal>]
let Dispose = 48
[<Literal>]
let Poll = 49
[<Literal>]
let SetReducedMotion = 50
[<Literal>]
let IsAnimating = 51
[<Literal>]
let SetAppearance = 52
[<Literal>]
let ReadAppearance = 53
[<Literal>]
let ToggleAppearance = 54
[<Literal>]
let Face = 55
[<Literal>]
let SupportsViewport = 56
[<Literal>]
let NoWallClock = 57
[<Literal>]
let SetSource = 58

// Poll returns zero or one command (argument in the low 32 bits). All
// other replies have a low 32-bit result and independent notification bits.
[<Literal>]
let Launch = 1
[<Literal>]
let Focus = 2
[<Literal>]
let Switch = 3
[<Literal>]
let Exit = 4
[<Literal>]
let AppearanceChanged = 5
[<Literal>]
let SelectSource = 6
[<Literal>]
let Repaint = 0x100000000L
[<Literal>]
let Pending = 0x200000000L

let pack (op: int) (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00FFFFFFFFFFFFFFL)
let payload (word: int64) = word <<< 8 >>> 8

// The hosted desktop fits in 12-bit x/y coordinates. Keep all 32 wheel bits.
let scroll x y delta = CompositWire.request Scroll delta (x ||| (y <<< 12))

// Start: width, height, local Unix ms (i64), stats, then a counted catalog.
// Stats: CPU millionths at 16, then i64 uptime/used/total at 24/32/40.
// Catalog: count at 48, followed by length-prefixed UTF-8 strings padded to
// four bytes. Windows: workspace, count, then {id, focused, title, appId}.
// Blit: raw XRGB destination (i64), byte stride, width, height, damage bounds
// (x0, y0, x1, y1), repaint flag. All fields i32 unless marked otherwise.
// SetReducedMotion: scalar 0 or 1. IsAnimating: no argument, replies 0 or 1.
// SetAppearance: a length-prefixed Theme.appearanceSpec at 0. It alone is also
// valid before Start, so the panel is built in its first theme. Replies 0 and
// changes nothing if the spec is malformed. ReadAppearance fills the page with
// the current spec in the same form. ToggleAppearance: no argument.
// AppearanceChanged: the user changed the theme here. It has no argument; the
// host follows with ReadAppearance. SetAppearance never causes one.
// NoWallClock: no argument, valid only before Start. The times in Start and Tick
// are then elapsed time only, so the panel shows no clock or calendar. Replies 1;
// older guests ignore it and reply 0.
// SetSource: scalar, the desktop's input source: 0 US, 1 CN, 2 TW, 3 JA, 4 RU. The
// first must precede Start and offers the user a choice; the guest shows no source
// button without it, so it never sends SelectSource to a host that does not know it.
// Later ones report changes. Replies 1, or 0 for another value, for a first one after
// Start, and from older guests, which must not be sent more.
// SelectSource: the user asks for the source in its argument. It answers only a Press
// or a key press; nothing changes in the guest until the host sends SetSource.
[<Literal>]
let SourceCount = 5

let validSource (id: int64) : bool = id >= 0L && id < int64 SourceCount

/// Host side: the source that `command`, a SelectSource polled right after `request`,
/// asks for, or -1 if its argument is no source or `request` was not the user's act.
let selectedSource (request: int64) (command: int64) : int =
    let op = int (request >>> 56)
    let acted = op = Press || (op = Key && (request >>> 32) &&& 0xFFFFFFL <> 0L)
    let id = payload command
    if acted && validSource id then int id else -1

[<Literal>]
let MaxAppearanceBytes = 128
[<Literal>]
let CatalogOffset = 48
[<Literal>]
let MaxFrameBytes = 8388608
let nextString offset length = (offset + 4 + length + 3) &&& ~~~3

// Viewport of a nested desktop. Every guest supports the legacy size. A larger one
// is a hint from the launcher: width in the low 32 bits, height in the high 32.
// SupportsViewport (CompositWire.request, width, height) is valid only before Start
// and changes nothing. Only the exact reply 1 means yes; older guests reply 0.
[<Literal>]
let ViewportWidth = 960
[<Literal>]
let ViewportHeight = 600
[<Literal>]
let MaxViewportWidth = 1280
[<Literal>]
let MaxViewportHeight = 800

/// Checks the whole 64-bit hint, so nothing is narrowed before it is in range.
let validViewport (hint: int64) : bool =
    let width = hint &&& 0xFFFFFFFFL
    let height = hint >>> 32
    width >= int64 ViewportWidth && width <= int64 MaxViewportWidth &&
    height >= int64 ViewportHeight && height <= int64 MaxViewportHeight

/// The hint for this size, or 0 (absent) if it is out of range.
let encodeViewport (width: int) (height: int) : int64 =
    let hint = (int64 height <<< 32) ||| (int64 width &&& 0xFFFFFFFFL)
    if validViewport hint then hint else 0L

/// The hinted size, or the legacy one for an absent or malformed hint.
let decodeViewport (hint: int64) : struct (int * int) =
    if validViewport hint then struct (int (hint &&& 0xFFFFFFFFL), int (hint >>> 32))
    else struct (ViewportWidth, ViewportHeight)

/// Host side, before Start: the wanted size if it is valid and the guest accepts
/// it, else the legacy one, which is never asked about.
let negotiateViewport (invoke: int64 -> int64) (width: int) (height: int) : struct (int * int) =
    let struct (w, h) = decodeViewport (encodeViewport width height)
    if (w = ViewportWidth && h = ViewportHeight) || invoke (CompositWire.request SupportsViewport w h) = 1L then
        struct (w, h)
    else struct (ViewportWidth, ViewportHeight)

// Face: optional UI typefaces, valid only before Start (or a package app's
// Init, which has its own op number). Page: role (0 regular, 1 semibold), total
// bytes, offset, count, then the data at FaceHeaderBytes. Chunks arrive in order,
// all of regular first, and every chunk but a face's last is full. The guest
// copies the data before it replies. It adopts both faces or neither: anything
// but More before the end stops the offer, and Start then uses embedded Noto.
// Guests without this op reply 0, which is Refused.
[<Literal>]
let FaceRefused = 0
[<Literal>]
let FaceMore = 1
[<Literal>]
let FaceReady = 2
[<Literal>]
let FaceHeaderBytes = 16
[<Literal>]
let FaceChunkBytes = 4080
// Static Inter is about 410 KiB. The guest heaps are budgeted for two of these.
[<Literal>]
let MaxFaceBytes = 524288

/// The faces, if both are within the bounds that a guest accepts.
let admitFaces (faces: (byte[] * byte[]) option) =
    match faces with
    | Some (regular, bold) when regular.Length > 0 && regular.Length <= MaxFaceBytes &&
                                bold.Length > 0 && bold.Length <= MaxFaceBytes -> faces
    | _ -> None

/// Host side: `put role data offset count` lends one chunk and returns the reply.
/// True if the guest adopted both faces.
let offerFaces (faces: (byte[] * byte[]) option) (put: int -> byte[] -> int -> int -> int) =
    match admitFaces faces with
    | None -> false
    | Some (regular, bold) ->
        let mutable reply = FaceMore
        for role = 0 to 1 do
            let data = if role = 0 then regular else bold
            let mutable offset = 0
            while reply = FaceMore && offset < data.Length do
                let count = min FaceChunkBytes (data.Length - offset)
                reply <- put role data offset count
                offset <- offset + count
        reply = FaceReady

// Optional code face: role 2, in the same page format and with the same bounds,
// offered only after the guest adopted the UI pair and still before its Init. It
// is adopted or refused alone; the pair stays adopted either way.
[<Literal>]
let FaceMonoRole = 2

/// The code face, if it is within the bounds that a guest accepts.
let admitMono (face: byte[] option) : byte[] option =
    match face with
    | Some data when data.Length > 0 && data.Length <= MaxFaceBytes -> face
    | _ -> None

/// Host side, with `put` as in offerFaces. True only if the guest adopted the face
/// on its last chunk; any other reply but More stops the offer.
let offerMono (face: byte[] option) (put: int -> byte[] -> int -> int -> int) : bool =
    match admitMono face with
    | None -> false
    | Some data ->
        let mutable reply = FaceMore
        let mutable offset = 0
        while reply = FaceMore && offset < data.Length do
            let count = min FaceChunkBytes (data.Length - offset)
            reply <- put FaceMonoRole data offset count
            offset <- offset + count
        reply = FaceReady && offset = data.Length
