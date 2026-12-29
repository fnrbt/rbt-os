#load "compositor_fixture.fsx"

open SeatWire

let check expected actual =
    if actual <> expected then failwithf "expected %A, got %A" expected actual

let point x y (reply: int64) = check (x, y) (int reply, int (reply >>> 32))
let seat = Actor.create ()
point 50 40 (seat (screen 101 81))
check 0L (seat (request Sources 0 300))
let send op index value = seat (request op index value)
let apply index = send Apply index 0

// Relative sources accumulate independently against one shared cursor. An
// absolute sample wins on its own axis, including when relative data follows.
check 1L (send RelativeX 299 -10)
check 1L (send RelativeY 0 8)
check 1L (send RelativeY 0 -3)
point 50 45 (apply 0)
point 40 45 (apply 299)
check 1L (send RelativeX 1 -8)
check 0L (send RelativeX 1 8)
check 1L (send AbsoluteX 1 16384)
check 1L (send RelativeX 1 -70)
check 1L (send RelativeY 1 6)
point 50 51 (apply 1)
check 1L (send AbsoluteX 1 50000)
check 1L (send AbsoluteY 1 -1)
point 20 10 (seat (screen 21 11))
point 20 0 (apply 1)
point 20 0 (seat (screen 101 81))
check -1L (send RelativeX 300 5)

let physical source code value focused = seat (key source code value focused true false)
check 0x40 (modifiers (physical 299 0xe6 1 true))
check Forward (action (physical 0 0x28 1 true))
check Fullscreen (action (physical 299 0x28 1 true))
check Suppress (action (physical 299 0x28 2 true))
check Suppress (action (physical 299 0x28 0 true))
check 0x41 (modifiers (physical 299 0xe0 1 true))
check Unfocus (action (physical 299 0x29 1 true))
check Suppress (action (physical 299 0x29 0 false))
check Console (action (physical 299 0xe1 1 false))
check Suppress (action (physical 299 0xce9 1 false))
check 2L (send ReleaseConsole 0 0)
check 0L (send ReleaseConsole 0 0)

// A recursive desktop has a fresh one-source seat. Parent positions replace
// each other, preserving negative signs and discarding only subpixel bits.
let hosted = Actor.create ()
check 0L (hosted (request Sources 0 1))
point 5 5 (hosted (screen 10 10))
check 1L (hosted (parentPointer 0 0))
check 0L (hosted (parentPointer 1535 1280))
check 1L (hosted (parentPointer -1 3000))
point 0 9 (hosted (request Apply 0 0))
check 1L (hosted (parentPointer 1023 -17))
point 3 0 (hosted (request Apply 0 0))
let parent code value mods = action (hosted (parentKey code value mods))
check Cycle (parent 15 1 4)
check 0L (hosted (request Handled 0 15))
check Suppress (parent 15 2 0)
check Suppress (parent 15 0 0)
check Forward (parent 15 1 0)
check Shortcut (parent 77 1 0x80)
check Forward (parent 77 0 0) // unbound by the scene
check ShiftShortcut (parent 88 1 0x28)
check 0L (hosted (request Handled 0 88))
check 0L (hosted (request Blur 0 0))
check Forward (parent 88 0 0)
check 0x43 (modifiers (physical 299 4 1 true))

// Space chords. Each case holds its modifiers on a fresh seat, then checks
// the press, repeat and release of Space.
let space = 0x2c
let chord shell focused console held =
    let desktop = Actor.create ()
    check 0L (desktop (request Sources 0 2))
    let send code value = desktop (key 0 code value focused console shell)
    for usage in held do send usage 1 |> ignore
    send
let phases shell focused console held press repeat release =
    let send = chord shell focused console held
    let mods = held |> List.fold (fun mask usage -> mask ||| (1 <<< (usage - 0xe0))) 0
    for value, expected in [ 1, press; 2, repeat; 0, release ] do
        let reply = send space value
        check expected (action reply)
        check mods (modifiers reply)
let cycles shell focused held = phases shell focused false held CycleSource Suppress Suppress
let forwards shell held = phases shell true false held Forward Forward Forward
let ctrl, shift, alt, super = 0xe0, 0xe1, 0xe2, 0xe3
let rctrl, rshift, rsuper = 0xe4, 0xe5, 0xe7

// Default (wm2, Motif): the seat takes every source chord.
for held in [ [ super ]; [ rsuper ]; [ super; shift ]; [ ctrl; shift ]; [ rctrl; rshift ]; [ super; ctrl; shift ] ] do
    cycles false true held
    cycles false false held
// Prism: the two Super chords reach the focused desktop with their modifiers.
for held in [ [ super ]; [ rsuper ]; [ super; shift ]; [ rsuper; rshift ] ] do
    forwards true held
    // With nothing focused there is no shell to take them.
    cycles true false held
for held in [ [ ctrl; shift ]; [ rctrl; rshift ]; [ super; ctrl ]; [ super; alt ]; [ super; ctrl; shift ] ] do
    cycles true true held
for shell in [ false; true ] do
    for held in [ []; [ shift ]; [ ctrl ] ] do forwards shell held
    // The console target keeps its keys whatever the flag says.
    phases shell false true [ super ] Console Console Console

// A focused nested desktop gets every Space chord as keys, for its own source. The
// physical seat keeps only the two shortcuts which act on that desktop's window.
let nestedSeat held =
    let desktop = Actor.create ()
    check 0L (desktop (request Sources 0 1))
    let send code value = desktop (nestedKey 0 code value)
    for usage in held do check Forward (action (send usage 1))
    send
for held in [ []; [ super ]; [ rsuper ]; [ super; shift ]; [ ctrl; shift ]; [ rctrl; rshift ]; [ super; ctrl; shift ] ] do
    let send = nestedSeat held
    let mods = held |> List.fold (fun mask usage -> mask ||| (1 <<< (usage - 0xe0))) 0
    for value in [ 1; 2; 0 ] do
        let reply = send space value
        check Forward (action reply)
        check mods (modifiers reply)
let window = nestedSeat [ alt ]
check Fullscreen (action (window 0x28 1))
check Suppress (action (window 0x28 0))
check Forward (action (window ctrl 1))
check Unfocus (action (window 0x29 1))
check Suppress (action (window 0x29 0))

// A cycled Space stays suppressed after its modifiers go up; the next press
// is ordinary, and a later Super+Space still reaches the shell.
let prism = chord true true false [ ctrl; shift ]
check CycleSource (action (prism space 1))
check 0x02 (modifiers (prism ctrl 0))
check 0x00 (modifiers (prism shift 0))
check Suppress (action (prism space 2))
check Suppress (action (prism space 0))
check Forward (action (prism space 1))
check Forward (action (prism space 0))
check 0x08 (modifiers (prism super 1))
check Forward (action (prism space 1))
// Releasing Super first must not strand the forwarded Space.
check 0x00 (modifiers (prism super 0))
check Forward (action (prism space 0))
// The flag affects no other key.
check Forward (action (prism 4 1))
check 0x04 (modifiers (prism alt 1))
check Fullscreen (action (prism 0x28 1))
check Suppress (action (prism 0x28 0))
