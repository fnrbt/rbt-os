/// The input source of one desktop's own seat, and the lease of the session that it
/// last granted. Every desktop has exactly one, however deeply it is nested. A parent
/// neither supplies nor learns it: only physical keys cross that boundary.
module SourceSeat

/// 0 US, 1 Hans, 2 Hant, 3 Japanese, 4 Russian.
[<Literal>]
let Count = 5

type State =
    private { mutable Id: int
              mutable Lease: int64
              // A focused adapter holds the lease. Without this it authorizes nothing.
              mutable Granted: bool
              // The press of Space ran the source shortcut and is not yet released.
              mutable Held: bool }

let create () : State = { Id = 0; Lease = 0L; Granted = false; Held = false }

let current (s: State) : int = s.Id
let lease (s: State) : int64 = s.Lease
let next (s: State) : int = (s.Id + 1) % Count

/// Begin a session for the focused adapter, which ends any other. `now` is any clock: a
/// lease never returns, even if the clock stands still or steps back between processors.
let grant (s: State) (now: int64) : unit =
    s.Lease <- max (s.Lease + 1L) now
    s.Granted <- true

/// End the present session. No lease is good until the next grant.
let revoke (s: State) : unit = s.Granted <- false

/// True if this changed the source, which also ends the session. Only the caller knows
/// whether a focused adapter is there to be granted the next one.
let select (s: State) (id: int) : bool =
    if id < 0 || id >= Count || id = s.Id then false
    else
        s.Id <- id
        revoke s
        true

/// May a candidate panel with this lease be shown? Only sources 1 to 3 have any.
let authorizes (s: State) (lease: int64) : bool =
    s.Granted && lease = s.Lease && s.Id >= 1 && s.Id <= 3

type Route =
    | Cycle  // this desktop's own shortcut
    | Nested // the focused window is a desktop, which has a source of its own
    | Drop   // a repeat or the release of a press that was Cycle
    | Pass   // not a source shortcut

let private spaceKey = 57 // evdev

/// Route one physical key from the parent. `shell` says that a shell on this desktop
/// takes Super+Space and Super+Shift+Space, `nested` that a desktop has the focus.
let route (s: State) (code: int) (value: int) (mods: int) (shell: bool) (nested: bool) : Route =
    if code <> spaceKey then Pass
    elif value <> 1 then
        let held = s.Held
        if value = 0 then s.Held <- false
        if held then Drop else Pass
    else
        let chord = SeatWire.sourceChord mods && not (shell && SeatWire.shellChord mods)
        s.Held <- chord && not nested
        if not chord then Pass
        elif nested then Nested
        else Cycle

/// The parent took the keyboard away. No release will arrive from it.
let blur (s: State) : unit = s.Held <- false
