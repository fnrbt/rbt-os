/// Direct touch capture for one desktop. Pure bookkeeping only: the compositor
/// hit-tests, supplies surface leases and sends the events.
///
/// A contact is captured once, by its DOWN, and stays with that lease until its
/// UP or CANCEL. A contact which hit nothing is not recorded, so the rest of it
/// is unknown here and ignored, wherever it moves.
module TouchSeat

// Phases, as the touchscreen driver reports them.
let Down = Touchscreen.down
let Move = Touchscreen.move
let Up = Touchscreen.up
let Cancel = Touchscreen.cancel

/// Contacts of one desktop, over all its lanes and devices, including those
/// whose end is still owed. A further DOWN is ignored.
[<Literal>]
let Capacity = 32

/// Display slots are bits of an int. A slot beyond them cannot be touched.
[<Literal>]
let private MaxSurfaces = 32

/// Largest normalized coordinate, inclusive.
[<Literal>]
let Full = 32767

// What holds an entry.
[<Literal>]
let Vacant = 0
/// A nested desktop, which receives the contact itself.
[<Literal>]
let Native = 1
/// An ordinary window, which sees its primary button.
[<Literal>]
let Primary = 2
/// This desktop's own panel.
[<Literal>]
let Panel = 3
/// The contact is over, but its nested desktop had no room to be told.
[<Literal>]
let Owed = 4
/// This desktop's own frame around a window, which the window never hears of. A
/// surface has at most one, and no other contact meanwhile.
[<Literal>]
let Chrome = 5

// What a Chrome contact holds. The buttons act on release, the others follow it.
[<Literal>]
let NoPart = 0
[<Literal>]
let CloseButton = 1
[<Literal>]
let MaximizeButton = 2
[<Literal>]
let MinimizeButton = 3
[<Literal>]
let Title = 4
/// Plus the edge bits of a resize.
[<Literal>]
let Border = 16

let isDrag (part: int) : bool = part >= Title
let edges (part: int) : int = if part > Border then part - Border else 0

type Contact =
    { mutable Kind: int
      // Who touches. The lane is the authority; the device only tells contacts apart.
      mutable Lane: int
      mutable Device: int
      mutable Slot: int
      // Who is touched: display slot, and the lease which it had then.
      mutable Surface: int
      mutable Token: int
      /// The name of this contact at its destination, which learns no other.
      mutable Id: int
      /// Last position, in pixels of the destination.
      mutable X: int
      mutable Y: int
      /// Of the end which is owed.
      mutable Phase: int
      mutable Stamp: int64
      // Of a Chrome contact: what it holds, where it took hold, and the window's box
      // then. Every later position is measured from these, never from the last one.
      mutable Part: int
      mutable GripX: int
      mutable GripY: int
      mutable Left: int
      mutable Top: int
      mutable Width: int
      mutable Height: int
      mutable Moved: bool }

// The other fields summarize the entries for the paths which run without any
// touch. Only start, owe and release change a Kind, and they keep these exact.
type State =
    private
        { Contacts: Contact[]
          /// The entry which is Primary or Panel, or -1.
          mutable Holder: int
          /// Number of Native entries.
          mutable Natives: int
          /// The Chrome entry of each surface, or -1, and the set of surfaces with one.
          Frames: int[]
          mutable Chromes: int
          /// Owed entries of each surface, and the set of surfaces with any.
          Debts: int[]
          mutable Debtors: int }

let create () : State =
    { Contacts =
        Array.init Capacity (fun _ ->
            { Kind = Vacant; Lane = -1; Device = -1; Slot = -1; Surface = -1; Token = -1; Id = 0
              X = 0; Y = 0; Phase = 0; Stamp = 0L; Part = NoPart; GripX = 0; GripY = 0
              Left = 0; Top = 0; Width = 0; Height = 0; Moved = false })
      Holder = -1
      Natives = 0
      Frames = Array.create MaxSurfaces -1
      Chromes = 0
      Debts = Array.create MaxSurfaces 0
      Debtors = 0 }

let contact (s: State) (index: int) : Contact = s.Contacts.[index]

/// The pixel of a normalized coordinate. Both ends are reached, as in Seat.
let pixel (extent: int) (value: int) : int =
    if extent <= 0 then 0
    else
        let v = if value < 0 then 0 elif value > Full then Full else value
        int ((int64 v * int64 (extent - 1) + 16383L) / 32767L)

// Contact word of a touch event: local contact in the low byte, then the phase.
let pack (id: int) (phase: int) : int = (phase <<< 8) ||| id
let packedId (word: int) : int = word &&& 255
let packedPhase (word: int) : int = word >>> 8
let packedValid (word: int) : bool =
    // An unknown high bit makes the phase too large, or negative.
    packedId word < Capacity && packedPhase word >= Down && packedPhase word <= Cancel

let ends (phase: int) : bool = phase = Up || phase = Cancel

let private live (c: Contact) =
    c.Kind = Native || c.Kind = Primary || c.Kind = Panel || c.Kind = Chrome

/// The entry of a contact in progress, or -1.
let find (s: State) (lane: int) (device: int) (slot: int) : int =
    let mutable found = -1
    for i = 0 to Capacity - 1 do
        let c = s.Contacts.[i]
        if found < 0 && live c && c.Lane = lane && c.Device = device && c.Slot = slot then found <- i
    found

/// The contact which acts as this desktop's primary button, or -1. There is at
/// most one, as neither a window nor a panel can tell two apart.
let primary (s: State) : int = s.Holder

/// The contact which holds the frame of this surface, or -1.
let chrome (s: State) (surface: int) : int =
    if surface >= 0 && surface < MaxSurfaces then s.Frames.[surface] else -1

/// Does a contact move or resize this surface? The second asks for a resize only.
let dragging (s: State) (surface: int) : bool =
    let index = chrome s surface
    index >= 0 && isDrag s.Contacts.[index].Part
let resizing (s: State) (surface: int) : bool =
    let index = chrome s surface
    index >= 0 && edges s.Contacts.[index].Part <> 0
/// Is it held by its title or an edge, without a movement so far?
let resting (s: State) (surface: int) : bool =
    let index = chrome s surface
    index >= 0 && isDrag s.Contacts.[index].Part && not s.Contacts.[index].Moved

/// Bit set of the surfaces which are owed an end.
let owed (s: State) : int = s.Debtors

/// May input which only implies a change of focus move it from one window to
/// another (-1 for none)? Not while a nested desktop is touched: with the focus it
/// would lose its keys, and its own window the press which this contact holds. Nor
/// while a frame is held: a further contact changes nothing for its window.
let mayFocus (s: State) (focused: int) (next: int) : bool =
    next = focused || (s.Natives = 0 && s.Chromes = 0)

// Take the entry out of the summary of its kind.
let private leave (s: State) (index: int) : unit =
    let c = s.Contacts.[index]
    if c.Kind = Native then s.Natives <- s.Natives - 1
    elif c.Kind = Chrome then
        s.Frames.[c.Surface] <- -1
        s.Chromes <- s.Chromes &&& ~~~(1 <<< c.Surface)
    elif c.Kind = Owed then
        let left = s.Debts.[c.Surface] - 1
        s.Debts.[c.Surface] <- left
        if left = 0 then s.Debtors <- s.Debtors &&& ~~~(1 <<< c.Surface)
    elif s.Holder = index then s.Holder <- -1

let release (s: State) (index: int) : unit =
    leave s index
    let c = s.Contacts.[index]
    c.Kind <- Vacant
    c.Lane <- -1
    c.Device <- -1
    c.Slot <- -1
    c.Surface <- -1
    c.Token <- -1

/// Capture a new contact. -1 captures nothing: the same contact is already down,
/// the primary button is taken, there is no room, or another contact came first where
/// a frame is involved. Moving a window would move what is touched inside it.
let start (s: State) (kind: int) (lane: int) (device: int) (slot: int) (surface: int) (token: int) : int =
    if find s lane device slot >= 0 then -1
    elif (kind = Primary || kind = Panel) && primary s >= 0 then -1
    elif kind <> Panel && (surface < 0 || surface >= MaxSurfaces || token < 0) then -1
    else
        let mutable free = -1
        let mutable used = 0
        let mutable held = false
        for i = 0 to Capacity - 1 do
            let c = s.Contacts.[i]
            // A display slot has one lease at a time, so an older one has ended.
            if c.Kind <> Vacant && surface >= 0 && c.Surface = surface && c.Token <> token then release s i
            if c.Kind = Vacant then (if free < 0 then free <- i)
            // An owed end still uses its name.
            elif c.Surface = surface && c.Token = token then
                used <- used ||| (1 <<< c.Id)
                if c.Kind = Chrome || (kind = Chrome && live c) then held <- true
        if held || free < 0 then -1
        else
            let mutable id = 0
            while used &&& (1 <<< id) <> 0 do id <- id + 1
            let c = s.Contacts.[free]
            c.Kind <- kind
            c.Lane <- lane
            c.Device <- device
            c.Slot <- slot
            c.Surface <- surface
            c.Token <- token
            c.Id <- id
            c.X <- 0
            c.Y <- 0
            c.Phase <- 0
            c.Stamp <- 0L
            c.Part <- NoPart
            c.Moved <- false
            if kind = Native then s.Natives <- s.Natives + 1
            elif kind = Chrome then
                s.Frames.[surface] <- free
                s.Chromes <- s.Chromes ||| (1 <<< surface)
            else s.Holder <- free
            free

let place (s: State) (index: int) (x: int) (y: int) : unit =
    let c = s.Contacts.[index]
    c.X <- x
    c.Y <- y

/// Let a Chrome contact take hold of a part at a point, with the window's box there.
let grip (s: State) (index: int) (part: int) (x: int) (y: int) (left: int) (top: int) (width: int) (height: int) : unit =
    let c = s.Contacts.[index]
    c.Part <- part
    c.GripX <- x
    c.GripY <- y
    c.Left <- left
    c.Top <- top
    c.Width <- width
    c.Height <- height

/// Keep the end of a Native contact which could not be sent. The source may use
/// its slot again.
let owe (s: State) (index: int) (phase: int) (stamp: int64) : unit =
    leave s index
    let c = s.Contacts.[index]
    c.Kind <- Owed
    c.Lane <- -1
    c.Device <- -1
    c.Slot <- -1
    c.Phase <- phase
    c.Stamp <- stamp
    s.Debts.[c.Surface] <- s.Debts.[c.Surface] + 1
    s.Debtors <- s.Debtors ||| (1 <<< c.Surface)

/// The surface lost the focus, and with it the button. Its contact is forgotten,
/// so that a later MOVE cannot press again. Nested desktops keep theirs, and a frame
/// is held without the focus.
let blur (s: State) (surface: int) : unit =
    if s.Holder >= 0 then
        let c = s.Contacts.[s.Holder]
        if c.Kind = Primary && c.Surface = surface then release s s.Holder

/// The surface is gone, so nobody is left to tell.
let drop (s: State) (surface: int) : unit =
    for i = 0 to Capacity - 1 do
        let c = s.Contacts.[i]
        if c.Kind <> Vacant && c.Surface = surface then release s i

/// Is this entry a contact in progress on the surface, or from the lane?
let onSurface (s: State) (index: int) (surface: int) : bool =
    let c = s.Contacts.[index]
    live c && c.Surface = surface
let onLane (s: State) (index: int) (lane: int) : bool =
    let c = s.Contacts.[index]
    live c && c.Lane = lane
