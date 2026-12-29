/// Connects the trusted paste chooser to the desktop renderer.
///
/// The host passes every key event and every left press and release of the seat,
/// but no pointer motion, also while no prompt is open. It calls `refresh` after
/// each event passed while a prompt is open, after application callbacks, and from
/// its expiry timer; events alone never open a prompt. It has at most one frame in
/// flight: each `submitted` is answered by one `replied` before the next.
module PasteDesktop

let private maxWidth = 560
let private maxHeight = 320
let private background = 0x0D1520

type State = private {
    Seat: PasteService.Seat
    Panel: PastePanel.State
    mutable Tile: Rbt.Renderer.Types.Framebuffer option
    mutable X: int // of the tile on the desktop
    mutable Y: int
    mutable Width: int // of the desktop the tile was placed on
    mutable Height: int
    mutable Generation: int64 // of the panel contents, never reused
    mutable Stale: bool // the tile does not show this generation yet
    mutable Damage: bool // not yet reported by refresh
    mutable Submitted: int64 // generation in the frame in flight, or 0
}

let create (clock: unit -> int64) : State =
    let seat = PasteService.create clock
    { Seat = seat; Panel = PastePanel.create seat; Tile = None
      X = 0; Y = 0; Width = 0; Height = 0
      Generation = 0L; Stale = true; Damage = false; Submitted = 0L }

// The panel reports each change once, so every caller must record it here.
let private sync (s: State) : unit =
    if PastePanel.refresh s.Panel then
        s.Generation <- s.Generation + 1L
        s.Stale <- true
        s.Damage <- true
    if not (PastePanel.active s.Panel) then s.Tile <- None

/// Only for the trusted host. `app` is the name which the prompt shows.
let connect (s: State) (app: string) : PasteService.Binding = PasteService.connect s.Seat app

/// Slots count from 0, the windows named in the prompt from 1.
let focus (s: State) (binding: PasteService.Binding) (slot: int) : unit =
    PasteService.focus binding ("Window " + string (slot + 1))
    sync s

let blur (s: State) : unit =
    PastePanel.cancel s.Panel
    PasteService.blur s.Seat
    sync s

let shutdown (s: State) : unit =
    PastePanel.cancel s.Panel
    PasteService.shutdown s.Seat
    sync s

let active (s: State) : bool = PastePanel.active s.Panel

/// Whether `refresh` still has anything to expire, with or without an open prompt.
let hasExpiry (s: State) : bool = PasteService.hasExpiry s.Seat

/// Expire and synchronize. True if the desktop must be redrawn, also on closing.
let refresh (s: State) : bool =
    sync s // always sweeps the service, also without a prompt
    let damage = s.Damage
    s.Damage <- false
    damage

// Without the old tile, `image` cannot take the same change of size for another one:
// its damage, after that of this call was reported, would void a valid frame.
let resize (s: State) : unit =
    PastePanel.resize s.Panel
    s.Tile <- None
    sync s

// An event cannot open the panel, so without a prompt there is nothing to sync.
let key (s: State) (code: int) (value: int) (mods: int) : bool =
    let wasActive = active s
    let consumed = PastePanel.key s.Panel code value mods
    if wasActive then sync s
    consumed

/// A left press or release, in desktop coordinates.
let pointer (s: State) (x: int) (y: int) (leftDown: bool) : bool =
    let wasActive = active s
    let consumed = PastePanel.pointer s.Panel (x - s.X) (y - s.Y) leftDown
    if wasActive then sync s
    consumed

/// Draws clipped, opaque XRGB with the 8x16 console glyphs.
let canvas (frame: Rbt.Renderer.Types.Framebuffer) : AppCanvas.Canvas =
    let fill x y w h (color: int) =
        let left = max 0 x
        let count = min frame.W (x + w) - left
        if count > 0 then
            for row = max 0 y to min frame.H (y + h) - 1 do
                Rbt.Renderer.Types.Framebuffer.fill frame (row * frame.W + left) count (uint32 color ||| 0xFF000000u)
    let text x y (color: int) (value: string) =
        let ink = uint32 color ||| 0xFF000000u
        let top = max 0 y
        let bottom = min frame.H (y + Font.fontH)
        for i = 0 to value.Length - 1 do
            let left = x + i * Font.fontW
            let first = max 0 left
            let last = min frame.W (left + Font.fontW)
            if last > first then
                let glyph = (int value.[i] &&& 0x7F) * Font.fontH
                for py = top to bottom - 1 do
                    let bits = Font.fontGlyphs.[glyph + py - y]
                    for px = first to last - 1 do
                        if (bits &&& (0x80 >>> (px - left))) <> 0 then
                            frame.Pixels.[py * frame.W + px] <- ink
    { Width = frame.W; Height = frame.H; Fill = fill; Text = text }

let private storage (s: State) w h : Rbt.Renderer.Types.Framebuffer =
    match s.Tile with
    | Some tile when tile.W = w && tile.H = h -> tile
    | _ ->
        s.Tile <- None // never keep two tiles alive
        let tile = Rbt.Renderer.Types.Framebuffer.create w h (Rbt.Renderer.Types.Color.rgb 13uy 21uy 32uy)
        s.Tile <- Some tile
        tile

/// The centered tile and its position for a desktop of this size, while a prompt
/// is open. The pixels are borrowed: a later call may draw into them again.
/// Called for every box drawn, so it queries the service only before painting the
/// tile. `refresh` finds new prompts, and changes to a tile already painted.
let image (s: State) (width: int) (height: int) : struct (int * int * Rbt.Renderer.Types.Framebuffer) option =
    if active s then
        if s.Tile.IsSome && (s.Width <> width || s.Height <> height) then resize s
        elif s.Stale then sync s
    if not (active s) then None
    elif width <= 0 || height <= 0 then
        s.Tile <- None
        s.Stale <- true
        None
    else
        let w = min maxWidth width
        let h = min maxHeight height
        let tile = storage s w h
        if s.Stale then
            s.Width <- width
            s.Height <- height
            s.X <- (width - w) / 2
            s.Y <- (height - h) / 2
            let target = canvas tile
            target.Fill 0 0 w h background
            PastePanel.paint s.Panel target
            s.Stale <- false
        Some (struct (s.X, s.Y, tile))

/// A frame was handed to the display or parent. It shows the current tile only if no
/// change is left to report: `image` can draw a new tile after the frame was painted.
let submitted (s: State) : unit =
    s.Submitted <- if s.Damage || s.Stale || s.Tile.IsNone then 0L else s.Generation

/// The frame in flight was answered. Approval is enabled only if it was accepted
/// and the prompt still looks exactly as it did in that frame.
let replied (s: State) (accepted: bool) : unit =
    let shown = s.Submitted
    s.Submitted <- 0L
    sync s
    if accepted && shown <> 0L && shown = s.Generation && not s.Stale then PastePanel.presented s.Panel
