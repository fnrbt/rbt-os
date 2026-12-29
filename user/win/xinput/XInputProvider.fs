/// Trusted side of xinput1_3.dll: which launch sees which wired Xbox 360 pad, and what it sees.
///
/// Pure transitions only, without dependencies: the driver supplies devices and reports, the
/// broker supplies launch identities, grants and focus. Only `request` takes data from a client,
/// and nothing in a request can name a launch, a device, a grant or the focus.
module XInputProvider

// Win32 error codes, as the XInput API returns them
[<Literal>]
let Success = 0
[<Literal>]
let NotSupported = 50
[<Literal>]
let BadArguments = 160
[<Literal>]
let NotConnected = 1167
[<Literal>]
let Empty = 4306

// Request operations, shared with Xinput.fs and xinput.c
[<Literal>]
let GetState = 1
[<Literal>]
let GetCapabilities = 2
[<Literal>]
let SetState = 3
[<Literal>]
let GetKeystroke = 4
[<Literal>]
let Enable = 5

[<Literal>]
let Players = 4
[<Literal>]
let AnyPlayer = 255
/// Queued keystrokes per launch and player
[<Literal>]
let Room = 64

/// The 12 bytes of XINPUT_GAMEPAD as little-endian words, which is also their order in a report.
[<Struct>]
type Gamepad =
    { /// wButtons, bLeftTrigger, bRightTrigger
      Buttons: int
      /// sThumbLX, sThumbLY
      Left: int
      /// sThumbRX, sThumbRY
      Right: int }

let neutral = { Buttons = 0; Left = 0; Right = 0 }

/// A player number's physical pad. Device 0 is none.
type Seat = { Device: int; Pad: Gamepad; Keys: int }

/// One player as one launch sees it.
type View =
    { /// Counts changes of Shown, so it says nothing about input that was withheld.
      Packet: int
      Shown: Gamepad
      /// Keys whose KEYDOWN was queued and whose KEYUP was not
      Down: int
      /// The same for keystrokes that the client has read
      Told: int }

type Launch =
    { Id: int
      /// Bit set of the players that it may see
      Mask: int
      Enabled: bool
      Views: View[]
      /// Oldest first: player <<< 8 ||| KeyUp ||| key
      Queue: int list }

type State =
    { Seats: Seat[]
      Launches: Launch list
      /// The launch with the focus, or 0
      Focus: int }

/// Words of a reply. They are zero unless Result is Success.
[<Struct>]
type Reply = { Result: int; A: int; B: int; C: int; D: int }

let private noSeat = { Device = 0; Pad = neutral; Keys = 0 }
let private noView = { Packet = 0; Shown = neutral; Down = 0; Told = 0 }

let create () = { Seats = Array.create Players noSeat; Launches = []; Focus = 0 }

// --- reports -----------------------------------------------------------------

/// The input interface of a wired Xbox 360 pad. Its other interfaces are audio and security.
let supported vendor product interfaceClass subclass protocol =
    vendor = 0x045E && product = 0x028E && interfaceClass = 0xFF && subclass = 0x5D && protocol = 1

let private signed16 value = ((value &&& 0xFFFF) ^^^ 0x8000) - 0x8000

/// Bit for the direction of a stick, in the order of VK_PAD_LTHUMB_UP and following, or 0
let private direction stick deadzone =
    let x = signed16 stick
    let y = signed16 (stick >>> 16)
    let left = x < -deadzone
    let right = x > deadzone
    if y > deadzone then (if left then 16 elif right then 32 else 1)
    elif y < -deadzone then (if left then 128 elif right then 64 else 2)
    elif right then 4
    elif left then 8
    else 0

/// The keys that a pad holds down. Bit n is virtual key 0x5800 + n / 8 * 16 + n % 8.
let keys pad =
    let buttons = pad.Buttons
    ((buttons >>> 12) &&& 15)
    ||| ((buttons >>> 5) &&& 16)
    ||| ((buttons >>> 3) &&& 32)
    ||| (if ((buttons >>> 16) &&& 255) > 30 then 64 else 0)
    ||| (if ((buttons >>> 24) &&& 255) > 30 then 128 else 0)
    ||| ((buttons &&& 255) <<< 8)
    ||| (direction pad.Left 7849 <<< 16)
    ||| (direction pad.Right 8689 <<< 24)

let private virtualKey key = 0x5800 ||| ((key >>> 3) <<< 4) ||| (key &&& 7)

// --- views -------------------------------------------------------------------

[<Literal>]
let private KeyUp = 32

let private playerOf stroke = stroke >>> 8

let private strokes player flags set =
    let mutable result = []
    for key = 31 downto 0 do
        if ((set >>> key) &&& 1) <> 0 then result <- ((player <<< 8) ||| flags ||| key) :: result
    result

let private show pad view =
    if view.Shown = pad then view else { view with Shown = pad; Packet = view.Packet + 1 }

let private sees player launch = ((launch.Mask >>> player) &&& 1) <> 0

/// Bring one launch's view of a player up to date. `before` holds the pad's previous keys, so
/// that only a press the launch was entitled to see becomes a KEYDOWN.
let private settle focus (seats: Seat[]) player before launch =
    let seat = seats.[player]
    let view = launch.Views.[player]
    let put view queue =
        { launch with Queue = queue; Views = Array.mapi (fun i old -> if i = player then view else old) launch.Views }
    let others () = List.filter (fun stroke -> playerOf stroke <> player) launch.Queue
    if seat.Device = 0 || not (sees player launch) then
        put { show neutral view with Down = 0; Told = 0 } (others ())
    elif launch.Id <> focus || not launch.Enabled then
        // Unread keystrokes are gone, but whatever the client believes to be down is released.
        put { show neutral view with Down = 0 } (others () @ strokes player KeyUp view.Told)
    else
        let released = strokes player KeyUp (view.Down &&& ~~~seat.Keys)
        // Every accepted press keeps room for its release. One that does not fit is dropped whole.
        let mine = List.length launch.Queue - List.length (others ()) + List.length released
        let mutable down = view.Down &&& seat.Keys
        let mutable free = Room - mine - List.length (strokes player 0 down)
        let mutable queue = launch.Queue @ released
        for stroke in strokes player 0 (seat.Keys &&& ~~~before) do
            if free >= 2 then
                free <- free - 2
                down <- down ||| (1 <<< (stroke &&& 31))
                queue <- queue @ [ stroke ]
        put { show seat.Pad view with Down = down } queue

/// Change a seat. Keys that are in `before` do not count as pressed now.
let private seatAfter before player seat state =
    let seats = Array.mapi (fun i old -> if i = player then seat else old) state.Seats
    { state with Seats = seats
                 Launches = List.map (settle state.Focus seats player before) state.Launches }

let private seatChanged player seat state = seatAfter state.Seats.[player].Keys player seat state

/// After a change of policy, which is never a key press.
let private settleAll state launch =
    let mutable result = launch
    for player = 0 to Players - 1 do
        result <- settle state.Focus state.Seats player state.Seats.[player].Keys result
    result

let private seatOf device state =
    let mutable found = -1
    if device <> 0 then
        for player = 0 to Players - 1 do
            if state.Seats.[player].Device = device then found <- player
    found

// --- driver ------------------------------------------------------------------

/// A supported pad was configured. `device` is a nonzero number of the driver's choice. Returns
/// its player number, or -1 if it is already attached or all four are taken.
let attach device state : struct (State * int) =
    let mutable free = -1
    for player = Players - 1 downto 0 do
        if state.Seats.[player].Device = 0 then free <- player
    if device = 0 || free < 0 || seatOf device state >= 0 then struct (state, -1)
    else struct (seatChanged free { noSeat with Device = device } state, free)

let detach device state =
    let player = seatOf device state
    if player < 0 then state else seatChanged player noSeat state

let private seated device buttons left right =
    // XInputGetState does not reveal the Guide button (0x0400), and 0x0800 is undefined.
    let pad = { Buttons = buttons &&& ~~~0x0C00; Left = left; Right = right }
    { Device = device; Pad = pad; Keys = keys pad }

let private put player device buttons left right state =
    seatChanged player (seated device buttons left right) state

/// An interrupt transfer of `length` bytes, read with `at`. Anything but a 20-byte input report
/// of an attached pad changes nothing.
let report device length (at: int -> int) state =
    let player = seatOf device state
    if player < 0 || length <> 20 || at 0 <> 0 || at 1 <> 20 then state
    else
        let word i = at i ||| (at (i + 1) <<< 8) ||| (at (i + 2) <<< 16) ||| (at (i + 3) <<< 24)
        put player device (word 2) (word 6) (word 10) state

/// The same for a driver that assigns players itself. The arguments are those of Gamepad.drain's
/// callback without its final `held` flag, by which PadProvider picks this or `inputHeld`.
/// A new generation replaces the pad, and generation 0 disconnects any.
let input player generation connected buttons left right state =
    if player < 0 || player >= Players then state
    else
        let current = state.Seats.[player].Device
        if connected then
            if generation = 0 then state
            else
                let ready = if current = generation || current = 0 then state else seatChanged player noSeat state
                put player generation buttons left right ready
        elif current <> 0 && (generation = 0 || generation = current) then seatChanged player noSeat state
        else state

/// `input` from a connected pad whose keys were pressed at an unknown time. It shows them, but
/// none of them counts as pressed now.
let inputHeld player generation buttons left right state =
    if player < 0 || player >= Players || generation = 0 then state
    else
        let current = state.Seats.[player].Device
        let ready = if current = generation || current = 0 then state else seatChanged player noSeat state
        let seat = seated generation buttons left right
        seatAfter seat.Keys player seat ready

// --- broker ------------------------------------------------------------------

let private update id change state =
    { state with Launches = List.map (fun launch -> if launch.Id = id then change launch else launch) state.Launches }

/// Let a launch see the players in `mask`, replacing any earlier grant. It has no focus yet.
let grant id mask state =
    let mask = mask &&& 15
    if id = 0 then state
    elif List.exists (fun launch -> launch.Id = id) state.Launches then
        update id (fun launch -> settleAll state { launch with Mask = mask }) state
    else
        let launch = { Id = id; Mask = mask; Enabled = true; Views = Array.create Players noView; Queue = [] }
        { state with Launches = launch :: state.Launches }

/// End a launch's grant and erase all that it had pending.
let revoke id state =
    { state with Launches = List.filter (fun launch -> launch.Id <> id) state.Launches
                 Focus = (if state.Focus = id then 0 else state.Focus) }

/// Give the focus to one launch, taking it from any other. 0 takes it from all.
let focus id state =
    let next = { state with Focus = (if List.exists (fun launch -> launch.Id = id) state.Launches then id else 0) }
    { next with Launches = List.map (settleAll next) next.Launches }

// --- requests ----------------------------------------------------------------

/// A reply without data
let only result = { Result = result; A = 0; B = 0; C = 0; D = 0 }

let private keystroke launch wanted state : struct (State * Reply) =
    let matches stroke = ((wanted >>> playerOf stroke) &&& 1) <> 0
    match List.tryFind matches launch.Queue with
    | None -> struct (state, only Empty)
    | Some stroke ->
        let player = playerOf stroke
        let key = stroke &&& 31
        let up = (stroke &&& KeyUp) <> 0
        let mutable searching = true
        let rest =
            List.filter (fun other ->
                if searching && other = stroke then
                    searching <- false
                    false
                else true) launch.Queue
        let tell view =
            { view with Told = (if up then view.Told &&& ~~~(1 <<< key) else view.Told ||| (1 <<< key)) }
        let views = Array.mapi (fun i view -> if i = player then tell view else view) launch.Views
        // XINPUT_KEYSTROKE: VirtualKey and Unicode, then Flags, UserIndex and HidCode
        struct (update launch.Id (fun launch -> { launch with Queue = rest; Views = views }) state,
                { only Success with A = virtualKey key; B = (if up then 2 else 1) ||| (player <<< 16) })

/// Answer a client. `id` is the launch that the broker delegated the endpoint to. All other
/// arguments come from the client and may be anything.
let request id op index argument state : struct (State * Reply) =
    match List.tryFind (fun launch -> launch.Id = id) state.Launches with
    | None -> struct (state, only NotConnected)
    | Some launch ->
        let single = index >= 0 && index < Players
        let mutable wanted = 0
        for player = 0 to Players - 1 do
            if (index = player || index = AnyPlayer) && sees player launch && state.Seats.[player].Device <> 0 then
                wanted <- wanted ||| (1 <<< player)
        if op = Enable then
            if argument <> 0 && argument <> 1 then struct (state, only BadArguments)
            else
                struct (update id (fun launch -> settleAll state { launch with Enabled = (argument = 1) }) state,
                        only Success)
        elif op < GetState || op > Enable then struct (state, only NotSupported)
        elif not single && not (op = GetKeystroke && index = AnyPlayer) then struct (state, only BadArguments)
        elif op = GetCapabilities && argument <> 0 && argument <> 1 then struct (state, only BadArguments)
        elif wanted = 0 then struct (state, only NotConnected)
        elif op = GetKeystroke then keystroke launch wanted state
        // There is no output path to the motors, so not even stopping them is claimed to work.
        elif op = SetState then struct (state, only NotSupported)
        elif op = GetCapabilities then
            // XINPUT_DEVTYPE_GAMEPAD, XINPUT_DEVSUBTYPE_GAMEPAD and no flags, then all the input
            // bits that a report has. Xinput.fs reports motors without any resolution.
            struct (state, { Result = Success; A = 0x0101; B = 0xFFFFF3FF; C = 0xFFFFFFFF; D = 0xFFFFFFFF })
        else
            let view = launch.Views.[index]
            struct (state, { Result = Success; A = view.Packet; B = view.Shown.Buttons
                             C = view.Shown.Left; D = view.Shown.Right })
