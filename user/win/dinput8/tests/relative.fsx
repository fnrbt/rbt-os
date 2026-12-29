// Deterministic checks of the compositor's relative capture state.
// Run: dotnet fsi user/win/dinput8/tests/relative.fsx
#load "../../../../lib/graphics/RelativePointer.fs"

open RelativePointer

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let owner, slot, token, serial = 3, 2, 0x102, 7
let start = 5000L
let since = 900L

// Decode as a client must: sign-extend each 14-bit field.
let decode reply = struct ((reply <<< 18) >>> 18, (reply <<< 4) >>> 18)
let take now state = poll now owner token serial state
let grab now state =
    let struct (next, rc) = acquire now since true owner slot token serial state
    equal "acquired" 1 rc
    next
let moveOn lane axis value state = motion lane axis value 1000L state
let move axis value state = moveOn 0 axis value state
let attach lane state = announce lane RelativeXY 1 state
let detach lane state = announce lane RelativeXY 0 state
let lost name state =
    equal (name + " inactive") false (active state)
    equal (name + " erased") (struct (0, 0)) (struct (state.Dx, state.Dy))
    let struct (_, reply) = take start state
    equal (name + " poll") 0 reply

let idle = create 2 |> attach 0 |> attach 1
let held = grab start idle

// Reply encoding, including idle polls and signs.
let struct (_, empty) = take start held
equal "idle poll" 0x10000000 empty
let struct (drained, reply) = held |> move 0 -5 |> move 1 9 |> move 0 2 |> take start
equal "packed" (0x10000000 ||| (-3 &&& 0x3fff) ||| (9 <<< 14)) reply
equal "decoded" (struct (-3, 9)) (decode reply)
let struct (_, again) = take start drained
equal "consumed once" 0x10000000 again
equal "unknown axis" held (move 8 40 held)
let struct (_, negative) = held |> move 0 -1 |> move 1 -1 |> take start
equal "all bits" 0x1fffffff negative

// Both edges of both fields, with the excess kept for later polls.
let edge name x y expected =
    let mutable state = held |> move 0 x |> move 1 y
    for want in expected do
        let struct (next, reply) = take start state
        equal name want (decode reply)
        state <- next
edge "exact edges" 8191 -8192 [ struct (8191, -8192); struct (0, 0) ]
edge "past edges" 8192 -8193 [ struct (8191, -8192); struct (1, -1); struct (0, 0) ]
edge "swapped edges" -20000 20000
    [ struct (-8192, 8191); struct (-8192, 8191); struct (-3616, 3618); struct (0, 0) ]

// Saturation instead of wraparound, and a drain that cannot overflow.
let full = held |> move 0 System.Int32.MaxValue |> move 0 1 |> move 1 System.Int32.MinValue |> move 1 -1
equal "saturated" (struct (System.Int32.MaxValue, System.Int32.MinValue)) (struct (full.Dx, full.Dy))
let struct (less, _) = take start full
equal "saturated drain" (struct (System.Int32.MaxValue - 8191, System.Int32.MinValue + 8192)) (struct (less.Dx, less.Dy))

// Another peer, window generation or configuration sees and changes nothing.
let pending = held |> move 0 11
for name, o, t, s in
    [ "peer", owner + 1, token, serial
      "stale token", owner, token + 256, serial
      "stale serial", owner, token, serial - 1
      "no owner", 0, token, serial ] do
    let struct (a, polled) = poll start o t s pending
    equal (name + " poll") 0 polled
    equal (name + " poll state") pending a
    let struct (b, released) = release start o t s pending
    equal (name + " release") 0 released
    equal (name + " release state") pending b
    let struct (c, taken) = acquire start since true o slot t s pending
    equal (name + " acquire") 0 taken
    equal (name + " acquire state") pending c

// Denied acquisition, including a seat with no physical input.
let struct (denied, no) = acquire start since false owner slot token serial idle
equal "denied" 0 no
lost "denied" denied
let struct (absent, unsupported) = acquire start since true owner slot token serial (create 0)
equal "unsupported" 0 unsupported
lost "unsupported" absent
equal "free seat ignores motion" idle (move 0 50 idle)

// Release, focus loss and surface invalidation erase pending motion.
let struct (freed, yes) = release start owner token serial pending
equal "released" 1 yes
lost "released" freed
let struct (_, twice) = release start owner token serial freed
equal "released twice" 0 twice
lost "focus" (revoke pending)
lost "surface" (revokeSlot slot pending)
equal "other surface" pending (revokeSlot (slot + 1) pending)
let struct (_, fresh) = freed |> move 0 99 |> grab start |> take start
equal "reacquire" 0x10000000 fresh
let struct (_, renewed) = pending |> grab start |> take start
equal "renew" 0x10000000 renewed

// Motion queued before the acquisition is dropped. No stamp means no order.
equal "queued earlier" held (motion 0 0 30 (since - 1L) held)
equal "same tick" 30 (motion 0 0 30 since held).Dx
equal "unstamped" 30 (motion 0 0 30 0L held).Dx

// The lease lapses exactly at its deadline and only a poll or renewal extends it.
let last = start + LeaseUs - 1L
equal "within lease" pending (expire last pending)
lost "lease" (expire (last + 1L) pending)
let struct (lapsed, late) = take (last + 1L) pending
equal "late poll" 0 late
lost "late poll" lapsed
let struct (_, lateRelease) = release (last + 1L) owner token serial pending
equal "late release" 0 lateRelease
let struct (extended, _) = take last pending
equal "poll extends" true (active (expire (last + 1L) extended))
equal "motion does not extend" pending.Deadline (move 0 1 pending).Deadline
let struct (next, takeover) = acquire (last + 1L) since true (owner + 1) 4 0x104 1 pending
equal "takeover after lease" 1 takeover
equal "takeover is clean" (struct (owner + 1, 0, 0)) (struct (next.Owner, next.Dx, next.Dy))

// Losing one of two lanes keeps capture. Losing the last removes the service.
let one = sourceClosed 0 pending
equal "one lane left" 11 one.Dx
lost "last lane" (sourceClosed 1 one)
let struct (_, gone) = acquire start since true owner slot token serial (sourceClosed 1 one)
equal "no lanes" 0 gone

let refused name state =
    let struct (next, rc) = acquire start since true owner slot token serial state
    equal (name + " refused") 0 rc
    lost name next

// Open lanes alone offer nothing: a keyboard or an absolute pointer never
// announces, and its lane cannot start or feed a capture.
let keyboard = create 3
refused "keyboard only" keyboard
refused "motion is no announcement" (moveOn 0 0 5 keyboard)

// An announcement is enough. No movement is needed before the first acquire.
let mouse = keyboard |> attach 1
equal "announced lane" (false, true, false) (announced 0 mouse, announced 1 mouse, announced 2 mouse)
let struct (_, still) = mouse |> grab start |> take start
equal "acquire before motion" 0x10000000 still

// Only the announced lane contributes.
let using = grab start mouse |> moveOn 1 0 7
equal "announced motion" 7 using.Dx
for lane in [ 0; 2; 3; 32; 33; -1 ] do
    equal (sprintf "lane %d ignored" lane) using (using |> moveOn lane 0 100 |> moveOn lane 1 100)

// A duplicate announcement counts once and keeps pending motion.
equal "duplicate attach" using (attach 1 using)
lost "detach after duplicates" (using |> attach 1 |> attach 1 |> detach 1)
equal "duplicate detach" (detach 1 mouse) (mouse |> detach 1 |> detach 1)
equal "detach of a silent lane" using (detach 0 using)

// Several relative lanes: capture ends with the last of them, in any order.
let both = using |> attach 2 |> moveOn 2 0 3
equal "both lanes add" 10 both.Dx
for first, last in [ 1, 2; 2, 1 ] do
    let left = detach first both
    equal (sprintf "lane %d left" last) (true, 10) (active left, left.Dx)
    equal (sprintf "lane %d gone" first) left (moveOn first 0 50 left)
    lost (sprintf "lane %d last" last) (detach last left)

// Unplugging the last mouse ends capture although other lanes stay open.
let unplugged = detach 1 using
lost "last mouse" unplugged
refused "after unplug" unplugged

// Reattaching restores the service, not the old owner or its motion.
let back = unplugged |> moveOn 1 0 40 |> attach 1 |> moveOn 1 1 40
lost "reattach" back
let struct (_, clean) = back |> grab start |> take start
equal "no stale deltas" 0x10000000 clean

// A closed endpoint retires its announcement for good.
let closed = sourceClosed 1 using
lost "closed mouse lane" closed
equal "closed twice" closed (sourceClosed 1 closed)
equal "closed lane is silent" closed (attach 1 closed)
refused "after close" (attach 1 closed)
equal "closed keyboard" (true, 7) (let s = sourceClosed 0 using in active s, s.Dx)
let struct (_, other) = closed |> attach 2 |> grab start |> take start
equal "another lane still works" 0x10000000 other

// Malformed records change nothing, whether they claim or withdraw a device.
for lane, code, value in
    [ 0, 0, 1; 0, 2, 1; 0, -1, 1; 0, RelativeXY, 2; 0, RelativeXY, -1
      1, 0, 0; 1, 2, 0; 1, RelativeXY, 2; 1, RelativeXY, -1
      3, RelativeXY, 1; 32, RelativeXY, 1; 33, RelativeXY, 0; -1, RelativeXY, 1 ] do
    let name = sprintf "invalid %d/%d/%d" lane code value
    equal name using (announce lane code value using)
    equal (name + " idle") keyboard (announce lane code value keyboard)
refused "no lanes to announce" (create 0 |> attach 0)
refused "negative lane count" (create -1 |> attach 0)
equal "highest lane" true (create 32 |> attach 31 |> announced 31)

printfn "PASS: %d relative capture checks" checks
