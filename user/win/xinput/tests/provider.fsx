// Deterministic checks of the trusted provider.
// Run: dotnet fsi user/win/xinput/tests/provider.fsx
#load "../XInputProvider.fs"

open XInputProvider

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let bytes buttons lt rt (sticks: int list) =
    let word v = [ byte v; byte (v >>> 8) ]
    [ yield! [ 0uy; 20uy ]; yield! word buttons; yield byte lt; yield byte rt
      for s in sticks do yield! word s
      yield! Array.zeroCreate<byte> 6 ]
    |> List.toArray
let raw device (data: byte[]) state = report device data.Length (fun i -> int data.[i]) state
let full device buttons lt rt sticks state = raw device (bytes buttons lt rt sticks) state
let press device buttons state = full device buttons 0 0 [ 0; 0; 0; 0 ] state
let plug device state =
    let struct (next, player) = attach device state
    equal "attached" true (player >= 0)
    next
let ask id op index argument state = let struct (next, r) = request id op index argument state in next, r
let result id op index argument state = (snd (ask id op index argument state)).Result
let show id index state =
    let r = snd (ask id GetState index 0 state)
    equal "connected" Success r.Result
    r
/// Read all keystrokes as (key, flags, player).
let rec drain id index state =
    let next, r = ask id GetKeystroke index 0 state
    if r.Result = Success then
        let rest, last, final = drain id index next
        (r.A, r.B &&& 0xFFFF, r.B >>> 16) :: rest, last, final
    else [], r.Result, next
let read id index state = let keys, _, _ = drain id index state in keys
let after id state = let _, _, next = drain id AnyPlayer state in next

let A, B, X = 0x1000, 0x2000, 0x4000
let down, up = 1, 2
let ready = create () |> grant 1 1 |> focus 1 |> plug 10

// Identification
equal "wired pad" true (supported 0x045E 0x028E 0xFF 0x5D 1)
for v, p, c, s, r in [ 0x045E, 0x0719, 0xFF, 0x5D, 1; 0x046D, 0x028E, 0xFF, 0x5D, 1
                       0x045E, 0x028E, 0xFF, 0x5D, 3; 0x045E, 0x028E, 0xFF, 0xFD, 0x13; 0x045E, 0x028E, 3, 0, 0 ] do
    equal "other interface" false (supported v p c s r)

// Attach and detach
let four = create () |> plug 1 |> plug 2 |> plug 3 |> plug 4
let refused name device state =
    let struct (next, player) = attach device state
    equal name (-1) player
    equal (name + " state") state next
refused "fifth" 5 four
refused "twice" 10 ready
refused "device 0" 0 ready
let struct (_, reused) = four |> detach 2 |> attach 9
equal "lowest free player" 1 reused
equal "unknown detach" four (detach 99 four)
equal "detach 0" ready (detach 0 ready)
equal "initial state" (only Success) (show 1 0 ready)
equal "detached" NotConnected (result 1 GetState 0 0 (detach 10 ready))
equal "never attached" NotConnected (result 1 GetState 0 0 (create () |> grant 1 15 |> focus 1))

// Reports
let held = full 10 0xFFFF 0x12 0x34 [ -32768; 32767; -2; 0x0102 ] ready
let shown = show 1 0 held
equal "buttons and triggers" 0x3412F3FF shown.B
equal "left stick" 0x7FFF8000 shown.C
equal "right stick" 0x0102FFFE shown.D
equal "packet" 1 shown.A
equal "same report" 1 (show 1 0 (full 10 0xFFFF 0x12 0x34 [ -32768; 32767; -2; 0x0102 ] held)).A
equal "guide only" ready (press 10 0x0400 ready)
let good = bytes A 0 0 [ 0; 0; 0; 0 ]
for name, data in [ "short", good.[..18]; "long", Array.append good [| 0uy |]; "empty", [||]
                    "type", Array.append [| 1uy |] good.[1..]; "length", Array.append [| 0uy; 14uy |] good.[2..] ] do
    equal ("malformed " + name) held (raw 10 data held)
equal "unknown device" held (raw 11 good held)
equal "device 0 report" held (raw 0 good held)

// The same through a driver that assigns players and sends words
let send generation buttons state = input 0 generation true buttons 0 0 state
let assigned = create () |> grant 1 15 |> focus 1
equal "words" (show 1 0 held) (show 1 0 (assigned |> input 0 10 true 0x3412FFFF 0x7FFF8000 0x0102FFFE))
equal "assigned player" (NotConnected, Success)
    (let s = assigned |> input 2 5 true 0 0 0 in result 1 GetState 0 0 s, result 1 GetState 2 0 s)
let first = assigned |> send 5 A
equal "first report presses" [ 0x5800, down, 0 ] (read 1 0 first)
equal "stale disconnect" first (input 0 4 false 0 0 0 first)
for generation in [ 0; 5 ] do
    equal "disconnect" NotConnected (result 1 GetState 0 0 (input 0 generation false 0 0 0 first))
equal "replaced pad starts over" [ 0x5801, down, 0 ] (read 1 0 (first |> send 6 B))
equal "replaced pad's packets" 3 (show 1 0 (first |> send 6 A)).A
for player, generation in [ -1, 5; 4, 5; 0, 0 ] do
    equal "invalid input" assigned (input player generation true A 0 0 assigned)

// Every key, both ways
let allKeys =
    [ 0x1000, 0, 0, [ 0; 0; 0; 0 ], 0x5800; 0x2000, 0, 0, [ 0; 0; 0; 0 ], 0x5801
      0x4000, 0, 0, [ 0; 0; 0; 0 ], 0x5802; 0x8000, 0, 0, [ 0; 0; 0; 0 ], 0x5803
      0x0200, 0, 0, [ 0; 0; 0; 0 ], 0x5804; 0x0100, 0, 0, [ 0; 0; 0; 0 ], 0x5805
      0, 31, 0, [ 0; 0; 0; 0 ], 0x5806; 0, 0, 31, [ 0; 0; 0; 0 ], 0x5807
      for bit in 0 .. 7 do (1 <<< bit), 0, 0, [ 0; 0; 0; 0 ], 0x5810 + bit
      for i, (x, y) in List.indexed [ 0, 1; 0, -1; 1, 0; -1, 0; -1, 1; 1, 1; 1, -1; -1, -1 ] do
          0, 0, 0, [ x * 7850; y * 7850; 0; 0 ], 0x5820 + i
          0, 0, 0, [ 0; 0; x * 8690; y * 8690 ], 0x5830 + i ]
equal "32 keys" 32 allKeys.Length
for buttons, lt, rt, sticks, key in allKeys do
    let name = sprintf "key %x" key
    let pressed = full 10 buttons lt rt sticks ready
    equal name [ key, down, 0 ] (read 1 0 pressed)
    equal (name + " tap") [ key, down, 0; key, up, 0 ] (read 1 AnyPlayer (press 10 0 pressed))
equal "thresholds" [] (read 1 0 (full 10 0 30 30 [ 7849; -7849; 8689; -8689 ] ready))
let rolled = ready |> full 10 0 0 0 [ 0; 20000; 0; 0 ] |> full 10 0 0 0 [ 20000; 20000; 0; 0 ]
equal "stick rolls" [ 0x5820, down, 0; 0x5820, up, 0; 0x5825, down, 0 ] (read 1 0 rolled)

// Overflow drops whole presses: every KEYDOWN that is read has its KEYUP.
let mutable flood = ready
for _ in 1 .. 100 do flood <- flood |> press 10 A |> press 10 (A ||| B) |> press 10 0
let flooded = read 1 0 flood
equal "bounded" true (flooded.Length <= Room && flooded.Length >= Room - 2)
for key in [ 0x5800; 0x5801 ] do
    let own = flooded |> List.filter (fun (k, _, _) -> k = key) |> List.map (fun (_, f, _) -> f)
    equal "alternates" (List.init own.Length (fun i -> if i % 2 = 0 then down else up)) own
    equal "ends released" 0 (own.Length % 2)
let busy = press 10 A flood
equal "dropped press has no release" (read 1 0 flood) (read 1 0 (press 10 0 busy))

// Players and ANY, in order of arrival
let two = create () |> grant 1 3 |> grant 2 2 |> focus 1 |> plug 10 |> plug 11
let mixed = two |> press 11 A |> press 10 B |> press 11 0
equal "any" [ 0x5800, down, 1; 0x5801, down, 0; 0x5800, up, 1 ] (read 1 AnyPlayer mixed)
equal "one player" [ 0x5801, down, 0 ] (read 1 0 mixed)
let _, _, others = drain 1 0 mixed
equal "other player's remain" [ 0x5800, down, 1; 0x5800, up, 1 ] (read 1 AnyPlayer others)
equal "independent packets" (1, 2) ((show 1 0 mixed).A, (show 1 1 mixed).A)

// Grants and isolation
equal "mask" NotConnected (result 2 GetState 0 0 mixed)
equal "mask capabilities" NotConnected (result 2 GetCapabilities 0 0 mixed)
equal "mask keystroke" NotConnected (result 2 GetKeystroke 0 0 mixed)
equal "mask set state" NotConnected (result 2 SetState 0 0 mixed)
equal "unfocused sees nothing" (only Success) (show 2 1 mixed)
equal "unfocused has no keystrokes" ([], Empty) (let k, r, _ = drain 2 AnyPlayer mixed in k, r)
equal "unknown launch" NotConnected (result 3 GetState 0 0 mixed)
equal "launch 0" NotConnected (result 0 GetState 0 0 mixed)
equal "grant 0" mixed (grant 0 15 mixed)
equal "empty grant" NotConnected (result 4 GetKeystroke AnyPlayer 0 (grant 4 0 mixed))
equal "wide mask" 15 (grant 4 -1 mixed).Launches.Head.Mask
let revoked = revoke 1 mixed
equal "revoked" (NotConnected, NotConnected) (result 1 GetState 0 0 revoked, result 1 GetKeystroke AnyPlayer 0 revoked)
equal "revoked focus" 0 revoked.Focus
equal "granted again is clean" (only Success) (show 1 0 (revoked |> press 10 A |> grant 1 3))
let narrowed = grant 1 1 mixed
equal "narrowed" (NotConnected, [ 0x5801, down, 0 ]) (result 1 GetState 1 0 narrowed, read 1 AnyPlayer narrowed)
equal "widened while held" [ 0x5801, down, 0 ] (read 1 AnyPlayer (narrowed |> press 11 A |> grant 1 3))

// Focus
let playing = ready |> press 10 A |> after 1 |> press 10 (A ||| B)
let away = focus 0 playing
equal "neutral without focus" { only Success with A = 3 } (show 1 0 away)
equal "told keys are released, unread ones vanish" [ 0x5800, up, 0 ] (read 1 0 away)
equal "focus lost twice" away (focus 0 away)
let hidden = away |> press 10 X |> press 10 (X ||| B)
equal "hidden packets" 3 (show 1 0 hidden).A
equal "hidden keystrokes" [ 0x5800, up, 0 ] (read 1 0 hidden)
let returned = hidden |> after 1 |> focus 1
equal "live again" (X ||| B, 4) (let r = show 1 0 returned in r.B, r.A)
equal "held keys are not pressed anew" [] (read 1 0 (press 10 X returned))
equal "next press counts" [ 0x5801, down, 0 ] (read 1 0 (returned |> press 10 X |> press 10 (X ||| B)))
equal "unknown focus takes it away" 0 (focus 7 playing).Focus
equal "exclusive focus" (only Success) (show 1 0 (two |> focus 2 |> press 10 A))
equal "ungranted launch cannot be focused early" 0 (create () |> focus 1 |> grant 1 1).Focus

// Unplugging, also with keys down and unread
let unplugged = detach 10 playing
equal "unplugged" (NotConnected, NotConnected) (result 1 GetState 0 0 unplugged, result 1 GetKeystroke AnyPlayer 0 unplugged)
let replugged = plug 12 unplugged
equal "replugged" ([], 0, 3) (read 1 0 replugged, (show 1 0 replugged).B, (show 1 0 replugged).A)
equal "old device is gone" replugged (press 10 A replugged)
equal "new device" [ 0x5800, down, 0 ] (read 1 0 (press 12 A replugged))

// XInputEnable belongs to one launch and cannot replace the focus.
let off = fst (ask 1 Enable 0 0 playing)
equal "disabled" (0, [ 0x5800, up, 0 ]) ((show 1 0 off).B, read 1 0 off)
equal "enabled" (A ||| B) (show 1 0 (fst (ask 1 Enable 0 1 off))).B
equal "enabled without focus" 0 (show 1 0 (fst (ask 1 Enable 0 1 away))).B
equal "bad enable" (playing, only BadArguments) (ask 1 Enable 0 2 playing)
let both = two |> press 10 A
equal "other launch" (show 1 0 both) (show 1 0 (fst (ask 2 Enable 0 0 both)))

// Requests: every failure is without data and without effect.
let capabilities = snd (ask 1 GetCapabilities 0 1 playing)
equal "capabilities" { Result = Success; A = 0x0101; B = 0xFFFFF3FF; C = -1; D = -1 } capabilities
for name, op, index, argument, code in
    [ "rumble", SetState, 0, -1, NotSupported; "stop", SetState, 0, 0, NotSupported
      "rumble absent", SetState, 1, 0, NotConnected; "rumble any", SetState, AnyPlayer, 0, BadArguments
      "state any", GetState, AnyPlayer, 0, BadArguments; "index 4", GetState, 4, 0, BadArguments
      "index -1", GetState, -1, 0, BadArguments; "index min", GetKeystroke, System.Int32.MinValue, 0, BadArguments
      "index 32", GetKeystroke, 32, 0, BadArguments; "flags", GetCapabilities, 0, 2, BadArguments
      "op 0", 0, 0, 0, NotSupported; "op 6", 6, 0, 0, NotSupported; "op -1", -1, 0, 0, NotSupported ] do
    equal name (playing, only code) (ask 1 op index argument playing)

printfn "PASS: %d provider checks" checks
