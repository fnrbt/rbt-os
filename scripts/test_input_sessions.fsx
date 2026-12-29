// dotnet fsi scripts/test_input_sessions.fsx
//
// Input sessions between a desktop and its trusted adapters: what an app may see, what
// ends a composition, and that every desktop in a nest keeps an input source of its own.
#load "compositor_fixture.fsx"
#load "../lib/protocols/WindowWire.fs"
#load "../user/compositor/ImeWire.fs"
#load "native_input_fixture.fs"
#load "../lib/protocols/comp_proto.fs"
#load "../lib/protocols/InputSession.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../services/graphics/NativeInput.fs"
#load "../services/input/SourceSeat.fs"

module W = WindowWire

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

// ---- the private record ----------------------------------------------------------

let token = 0x120003
let size = InputSession.recordSize
let binding = InputSession.create ()
let session () = InputSession.current binding
let accept length sid = InputSession.accept binding record length sid
check "no session yet" (struct (0, 0L)) (session ())
InputSession.write record token 3 77L
let header = kRd64 record 0<bytes>
check "a session" true (accept size token)
check "its source and lease" (struct (3, 77L)) (session ())

// Relays and apps know only the window events, and this is none of them.
for event in [ COMP_EV_CONFIGURE_HDR; COMP_EV_CLOSE_HDR; COMP_EV_FOCUS_HDR; COMP_EV_KEY_HDR; COMP_EV_POINTER_HDR
               COMP_EV_BUTTON_HDR; COMP_EV_AXIS_HDR; COMP_EV_FRAME_DONE_HDR; COMP_EV_TOUCH_HDR ] do
    check "not a window event" true (event <> header && (event &&& 0xFFFFL) <> (header &&& 0xFFFFL))

// A record for another window, or a malformed one, leaves the session as it was.
let rejected name length sid =
    check name false (accept length sid)
    check (name + " changes nothing") (struct (3, 77L)) (session ())
InputSession.write record token 1 78L
rejected "another window" size (token + 1)
rejected "a short record" (size - 4) token
rejected "a long record" (size + 8) token
kWr64 record 0<bytes> COMP_EV_FOCUS_HDR
rejected "a window event" size token
for source in [ -1; 5; System.Int32.MaxValue ] do
    InputSession.write record token source 78L
    rejected "an unknown source" size token
InputSession.clear binding
check "revoked" (struct (0, 0L)) (session ())

// ---- leases ----------------------------------------------------------------------

// Each session gets a lease never used before, whatever the clock does.
let leases = SourceSeat.create ()
check "no lease yet" false (SourceSeat.authorizes leases 0L)
let mutable previous = 0L
for now in [ 5L; 5L; 5L; 2L; 90L; 0L ] do
    SourceSeat.grant leases now
    check "a later lease" true (SourceSeat.lease leases > previous)
    previous <- SourceSeat.lease leases
check "the present source is no change" false (SourceSeat.select leases 0)
for id in [ -1; SourceSeat.Count ] do check "an unknown source" false (SourceSeat.select leases id)
check "the session goes on" previous (SourceSeat.lease leases)
/// Neither the last lease nor a guess at the next one is worth anything.
let dead name seat =
    for lease in [ 0L; SourceSeat.lease seat; SourceSeat.lease seat + 1L ] do
        check name false (SourceSeat.authorizes seat lease)
for id, panel in [ 1, true; 2, true; 3, true; 4, false; 0, false ] do
    let old = SourceSeat.lease leases
    check "select" true (SourceSeat.select leases id)
    dead "a switch alone grants nothing" leases
    SourceSeat.grant leases 0L
    check "a switch ends the session" false (SourceSeat.authorizes leases old)
    check "only Chinese and Japanese have a panel" panel (SourceSeat.authorizes leases (SourceSeat.lease leases))
    SourceSeat.revoke leases
    dead "revoked" leases

// ---- one text window: compositor, adapter and app -----------------------------------

/// The desktop's half does what gpuQueueFocus, gpuQueueClose and gpuChangeSource do, and
/// the adapter's what NativeWindowHost does with the records. The app keeps all that it is sent.
type TextWindow(seat: SourceSeat.State) =
    let words = ResizeArray<int64>()
    let mutable focused = false
    let mutable pending = ""
    let mutable preedit = ""
    let mutable text = ""
    let mutable commit = ""
    let app word =
        words.Add word
        let tag = W.tag word
        if word = W.textTarget then (if focused then W.rect W.caretTag 10 10 1 20 else W.textInactive)
        elif tag = 27 then
            let c = string (char (int word &&& 255))
            if W.code word = 0 then pending <- pending + c else commit <- commit + c
            W.idle
        elif tag = 28 then
            preedit <- pending
            text <- text + commit
            pending <- ""
            commit <- ""
            W.redraw
        elif tag = 7 then
            focused <- int word = 1
            preedit <- ""
            pending <- ""
            commit <- ""
            W.redraw
        else W.redraw
    let input = NativeInput.create app false
    let binding = InputSession.create ()
    let client = { Authorize = SourceSeat.authorizes seat; Shown = false }
    let settle status =
        let status = NativeInput.refresh input 200 100 status
        let status = NativeInput.syncPanel input client token 1 (fun _ _ _ _ -> true) status
        check "the adapter goes on" true (status = W.idle || status = W.redraw)
        check "no panel buffer is left" 0 buffers
    let adopt status =
        let struct (source, lease) = InputSession.current binding
        NativeInput.source input source lease status
    let deliver () =
        InputSession.write record token (SourceSeat.current seat) (SourceSeat.lease seat)
        check "delivered" true (InputSession.accept binding record size token)
        settle (adopt W.idle)
    member _.Words = List.ofSeq words
    member _.Preedit = preedit
    member _.Text = text
    member _.Panel = client.Shown
    member _.Session = InputSession.current binding
    member _.Focus now =
        SourceSeat.grant seat now
        // The session and the focus-in arrive together, in this order.
        InputSession.write record token (SourceSeat.current seat) (SourceSeat.lease seat)
        check "delivered" true (InputSession.accept binding record size token)
        adopt W.idle |> check "adopted" W.idle
        settle (NativeInput.focus input true)
    member _.Blur () =
        SourceSeat.revoke seat
        InputSession.clear binding
        settle (NativeInput.focus input false)
    member _.Select id now =
        check "switched" true (SourceSeat.select seat id)
        if focused then
            SourceSeat.grant seat now
            deliver ()
    member _.Close () =
        if focused then SourceSeat.revoke seat
        NativeInput.revoke input
        settle W.idle
    member _.Key code = settle (NativeInput.key input code 1 0)

let a, b, enter = 30, 48, 28
let engine () = engines.[engines.Count - 1]
let opened source now =
    let seat = SourceSeat.create ()
    SourceSeat.select seat source |> ignore
    let window = TextWindow seat
    window.Focus now
    seat, window
let compose (window: TextWindow) =
    window.Key a
    check "composing" "a" window.Preedit
    check "its panel" true window.Panel
    check "its engine" true (engine ()).Open
let ended name (window: TextWindow) =
    check (name + " ends the composition") "" window.Preedit
    check (name + " commits nothing") "" window.Text
    check (name + " takes down the panel") false window.Panel
    check (name + " closes the engine") false (engine ()).Open

// The app is sent the same words whatever the source and the lease: it can tell
// neither, nor when a session began.
let transcript source now =
    let _, window = opened source now
    window.Key a
    check "the engine knows its source" source (engine ()).Source
    window.Key b
    window.Key enter
    check "committed" "ab" window.Text
    window.Key a
    window.Blur ()
    window.Focus (now + 2L)
    window.Words
let expected = transcript 1 10L
check "no source reaches the app" expected (transcript 2 10L)
check "no lease reaches the app" expected (transcript 3 987654321L)

let blurSeat, blurred = opened 2 10L
compose blurred
let struct (_, oldLease) = blurred.Session
blurred.Blur ()
ended "a blur" blurred
check "no session is left" (struct (0, 0L)) blurred.Session
check "a blur ends the lease" false (SourceSeat.authorizes blurSeat oldLease)
dead "a blur leaves no lease" blurSeat
blurred.Focus 10L // the clock stands still
let struct (source, newLease) = blurred.Session
check "the desktop keeps its source" 2 source
check "a new lease" true (newLease <> oldLease)
check "the old one stays dead" false (SourceSeat.authorizes blurSeat oldLease)
check "nothing comes back" "" blurred.Preedit
compose blurred
check "a new engine" "a" (engine ()).Reading

// The desktop's panel can select a source while no window has the focus.
blurred.Blur ()
blurred.Select 3 12L
check "no session begins" (struct (0, 0L)) blurred.Session
dead "an unattended switch grants nothing" blurSeat
blurred.Focus 13L
compose blurred
check "the source selected meanwhile" 3 (engine ()).Source

let _, switched = opened 1 10L
compose switched
switched.Select 3 11L
ended "a source switch" switched
compose switched
check "the new source" 3 (engine ()).Source

let closeSeat, closed = opened 1 10L
compose closed
let struct (_, closedLease) = closed.Session
let other = TextWindow closeSeat // on the same desktop, without the focus
other.Close ()
check "closing another window keeps the panel" true closed.Panel
check "and the session" true (SourceSeat.authorizes closeSeat closedLease)
closed.Close ()
ended "a close" closed
dead "a close leaves no lease" closeSeat
// Until the focus is granted again, a window which stays open has no panel.
closed.Key a
check "no panel after a close" false closed.Panel
closed.Blur ()
closed.Focus 11L
let struct (sameSource, freshLease) = closed.Session
check "the same source" 1 sameSource
check "a fresh lease" true (freshLease > closedLease)
check "the closed lease stays dead" false (SourceSeat.authorizes closeSeat closedLease)
compose closed

// The desktop has moved on, but the adapter has not yet read about it.
let lateSeat, late = opened 1 10L
SourceSeat.revoke lateSeat
late.Key a
check "still composing" "a" late.Preedit
check "a late panel is refused" false late.Panel

// ---- nested desktops -------------------------------------------------------------

let space, super, ctrlShift = 57, 0x08, 0x03
let release = 0
let press (seat: SourceSeat.State) mods nested =
    match SourceSeat.route seat space 1 mods false nested with
    | SourceSeat.Cycle -> check "cycled" true (SourceSeat.select seat (SourceSeat.next seat))
    | SourceSeat.Nested -> check "passed on" true nested
    | other -> failwithf "Space chord: %A" other
let up seat = SourceSeat.route seat space release 0 false false

// The physical seat sends Super+Space on as keys, then each desktop decides.
let physical = Actor.create ()
check "sources" 0L (physical (SeatWire.request SeatWire.Sources 0 1))
physical (SeatWire.nestedKey 0 0xe3 1) |> SeatWire.action |> check "Super" SeatWire.Forward
let chord = physical (SeatWire.nestedKey 0 0x2c 1)
check "Space" SeatWire.Forward (SeatWire.action chord)
check "Super is held" super (SeatWire.modifiers chord)

let root, home, inner = SourceSeat.create (), SourceSeat.create (), SourceSeat.create ()
let sources () = [ SourceSeat.current root; SourceSeat.current home; SourceSeat.current inner ]
press home (SeatWire.modifiers chord) true
press inner (SeatWire.modifiers chord) false
check "only the innermost" [ 0; 0; 1 ] (sources ())
check "its release is its own" SourceSeat.Drop (up inner)
check "a release goes on to it" SourceSeat.Pass (up home)
press inner super false
up inner |> ignore
// The focus leaves the inner desktop for a window of its parent, then all of them.
SourceSeat.blur inner
press home ctrlShift false
up home |> ignore
SourceSeat.blur home
for _ in 1 .. 4 do press root super false
check "each has its own" [ 4; 1; 2 ] (sources ())
check "a source wraps" 0 (SourceSeat.next root)

// Their leases are independent too: a grant in one desktop is worth nothing in another.
SourceSeat.grant home 500L
SourceSeat.grant inner 900L
check "own lease" true (SourceSeat.authorizes inner (SourceSeat.lease inner))
check "a sibling's lease" false (SourceSeat.authorizes home (SourceSeat.lease inner))

// A shell takes the two Super chords for its launcher; the others still cycle.
let shell mods = SourceSeat.route (SourceSeat.create ()) space 1 mods true false
check "launcher" SourceSeat.Pass (shell super)
check "with Shift" SourceSeat.Pass (shell 0x0a)
check "Ctrl+Shift" SourceSeat.Cycle (shell ctrlShift)
check "Super+Ctrl" SourceSeat.Cycle (shell 0x09)
check "plain Space" SourceSeat.Pass (shell 0)
check "another key" SourceSeat.Pass (SourceSeat.route home a 1 super false false)

// A repeat follows its press, and a blur forgets a release which will never come.
let held = SourceSeat.create ()
press held super false
check "repeat" SourceSeat.Drop (SourceSeat.route held space 2 super false false)
SourceSeat.blur held
check "forgotten" SourceSeat.Pass (up held)

printfn "input sessions: privacy, revocation, leases and nested independence PASS"
