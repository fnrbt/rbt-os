// The pad service from the driver's frames to a guest's reply, through the real NtResources.dispatch.
// Run: dotnet fsi --define:HOST_TEST user/win/xinput/tests/bridge.fsx
#load "../../resources/NtResources.fs"
#load "../XInputProvider.fs"
#load "../../../../drivers/usb/gamepad.fs"
#load "../PadProvider.fs"

open System.Collections.Generic
open NtResources.HostPages
open XInputProvider

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let owner = 7
let A, B, X = 0x1000, 0x2000, 0x4000
let keyA, keyB, keyX = 0x5800, 0x5801, 0x5802
let down, up = 1, 2

/// A scripted driver's end, with the contract of Gamepad.drain: 64 frames a call, 1 if that was not
/// enough to find the ring empty, and four disconnects of generation 0 before the final -2.
type Driver() =
    let ring = Queue<int * int * bool * int * int * int * bool>()
    member val Drains = 0 with get, set
    member val Open = true with get, set
    member val Releases = 0 with get, set
    /// Runs before each frame is taken, like a driver on another core.
    member val Meanwhile : unit -> unit = ignore with get, set
    member _.Waiting = ring.Count
    member _.Report(player, generation, buttons, left, right) = ring.Enqueue((player, generation, true, buttons, left, right, false))
    member this.Press(player, generation, buttons) = this.Report(player, generation, buttons, 0, 0)
    /// A report that the driver could not send at once
    member _.Held(player, generation, buttons) = ring.Enqueue((player, generation, true, buttons, 0, 0, true))
    member _.Unplug(player, generation) = ring.Enqueue((player, generation, false, 0, 0, 0, false))
    member this.Drain(receive: int -> int -> bool -> int -> int -> int -> bool -> unit) =
        this.Drains <- this.Drains + 1
        let mutable result = 1
        let mutable budget = 64
        while result = 1 && budget > 0 do
            this.Meanwhile ()
            if ring.Count > 0 then
                budget <- budget - 1
                let player, generation, connected, buttons, left, right, held = ring.Dequeue ()
                receive player generation connected buttons left right held
            else result <- if this.Open then 0 else -2
        if result = -2 then
            for player in 0 .. 3 do receive player 0 false 0 0 0 false
        result

/// One launch, whose pad service is the only one granted. `source` replaces the scripted driver.
type Launch(mask, ?source) =
    let driver = Driver()
    let drain = defaultArg source driver.Drain
    let mutable epoch = 1L
    let grant =
        NtResources.create
            { Pad = Some (PadProvider.createWith drain (fun () -> driver.Releases <- driver.Releases + 1) mask
                                                 (fun () -> epoch))
              Shell = None; Print = None; Trust = None; Web = None }
    do equal "bind" true (NtResources.bind grant owner)
    member _.Driver = driver
    member _.Grant = grant
    member _.Epoch with get () = epoch and set value = epoch <- value
    member _.Raw(caller, op: int64, memory: byte[]) =
        let mutable published = None
        let capture page =
            memory |> Array.iteri (fun i b -> kWr8 page (i * 1<bytes>) (int b))
            true
        let publish page count =
            published <- Some (Array.init (int count) (fun i -> byte (kRd8 page (i * 1<bytes>))))
            true
        let result = NtResources.dispatch grant caller NtResources.servicePad op (int64 memory.Length) capture publish
        result, published
    member this.Ask(op: int, index: int, argument: int) =
        let wire = [| index; argument; 0; 0; 0 |] |> Array.collect System.BitConverter.GetBytes
        match this.Raw(owner, int64 op, wire) with
        | 20L, Some bytes when bytes.Length = 20 ->
            let word i = System.BitConverter.ToInt32(bytes, 4 * i)
            { Result = word 0; A = word 1; B = word 2; C = word 3; D = word 4 }
        | other -> failwithf "op %d: %A" op other
    member this.State index = this.Ask(GetState, index, 0)
    member this.Buttons index =
        let reply = this.State index
        equal "connected" Success reply.Result
        reply.B
    /// All keystrokes as (key, flags, player)
    member this.Keys index =
        let reply = this.Ask(GetKeystroke, index, 0)
        if reply.Result = Success then (reply.A, reply.B &&& 0xFFFF, reply.B >>> 16) :: this.Keys index
        else
            equal "end of keystrokes" Empty reply.Result
            []

/// Player 0 has pad 1, whose first report has been taken in.
let ready mask =
    let launch = Launch mask
    launch.Driver.Press(0, 1, 0)
    equal "ready" 0 (launch.Buttons 0)
    launch

let tests = ResizeArray<string * (unit -> unit)>()
let test name body = tests.Add((name, body))

test "wire layout" (fun () ->
    let l = ready 1
    l.Driver.Report(0, 1, 0x3412FFFF, 0x7FFF8000, 0x0102FFFE)
    equal "state" { Result = Success; A = 1; B = 0x3412F3FF; C = 0x7FFF8000; D = 0x0102FFFE } (l.State 0)
    equal "capabilities" { Result = Success; A = 0x0101; B = 0xFFFFF3FF; C = -1; D = -1 } (l.Ask(GetCapabilities, 0, 1))
    let bytes = snd (l.Raw(owner, 1L, Array.zeroCreate 20))
    equal "little endian" [| 0uy; 0uy; 0uy; 0uy; 1uy; 0uy; 0uy; 0uy; 0xFFuy; 0xF3uy; 0x12uy; 0x34uy |] bytes.Value.[..11]
    equal "rumble" (only NotSupported) (l.Ask(SetState, 0, -1))
    equal "stopping rumble" (only NotSupported) (l.Ask(SetState, 0, 0)))

test "malformed requests" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    let drains = l.Driver.Drains
    for length in [ 0; 1; 12; 19; 21; 40; 4096 ] do
        equal (sprintf "length %d" length) (-22L, None) (l.Raw(owner, 1L, Array.zeroCreate length))
    for op in [ 0L; 6L; -1L; 0x100000001L; 0x100000004L; System.Int64.MinValue + 1L; System.Int64.MaxValue ] do
        equal (sprintf "op %x" op) (-22L, None) (l.Raw(owner, op, Array.zeroCreate 20))
    for at in 8 .. 19 do
        let wire = Array.zeroCreate<byte> 20
        wire.[at] <- 0x80uy
        equal (sprintf "reserved byte %d" at) (-22L, None) (l.Raw(owner, 1L, wire))
    equal "nothing drained" drains l.Driver.Drains
    for index in [ -1; 4; 32; 255; 256; System.Int32.MinValue ] do
        equal (sprintf "index %d" index) (only BadArguments) (l.State index)
    equal "bad enable" (only BadArguments) (l.Ask(Enable, 0, 2))
    equal "input is still there" [ keyA, down, 0 ] (l.Keys AnyPlayer))

test "grant isolation" (fun () ->
    let l = Launch 0b0101
    for player in 0 .. 3 do l.Driver.Press(player, player + 1, 0)
    l.State 0 |> ignore
    for player in 0 .. 3 do l.Driver.Press(player, player + 1, A)
    for player in [ 1; 3 ] do
        for op in [ GetState; GetCapabilities; SetState; GetKeystroke ] do
            equal "other player" (only NotConnected) (l.Ask(op, player, 0))
    equal "any" [ keyA, down, 0; keyA, down, 2 ] (l.Keys AnyPlayer)
    equal "other process" (-1L, None) (l.Raw(owner + 1, 1L, Array.zeroCreate 20))
    let only3 = Launch 0b1000
    only3.Driver.Press(0, 1, A)
    equal "any without a granted pad" (only NotConnected) (only3.Ask(GetKeystroke, AnyPlayer, 0))
    let none = Launch 0
    none.Driver.Press(0, 1, A)
    equal "empty mask" (only NotConnected) (none.State 0)
    let high = Launch 0x10
    high.Driver.Press(0, 1, A)
    equal "mask without players" (only NotConnected) (high.State 0))

test "launches are independent" (fun () ->
    let one, two = ready 1, ready 1
    one.Driver.Press(0, 1, A)
    one.Ask(Enable, 0, 0) |> ignore
    two.Driver.Press(0, 1, B)
    equal "second" [ keyB, down, 0 ] (two.Keys 0)
    equal "first" (0, []) (one.Buttons 0, one.Keys 0))

test "exact players in any order" (fun () ->
    let l = Launch 15
    l.Driver.Press(3, 1, A)
    l.Driver.Press(1, 2, B)
    equal "player 3" A (l.Buttons 3)
    equal "player 1" B (l.Buttons 1)
    equal "player 0" (only NotConnected) (l.State 0)
    l.Driver.Unplug(3, 1)
    l.Driver.Press(0, 3, X)
    equal "player 0 later" X (l.Buttons 0)
    equal "player 1 stays" B (l.Buttons 1)
    equal "player 3 left" (only NotConnected) (l.State 3))

test "generations" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    equal "pressed" [ keyA, down, 0 ] (l.Keys 0)
    l.Driver.Press(0, 2, B)             // Replaced, and the disconnect comes late
    l.Driver.Unplug(0, 1)
    l.Driver.Press(0, 1, X)
    equal "late frames of the old pad" B (l.Buttons 0)
    equal "only the new pad's keys" [ keyB, down, 0 ] (l.Keys 0)
    l.Driver.Unplug(0, 2)
    l.Driver.Press(0, 2, X)
    equal "no return after its disconnect" (only NotConnected) (l.State 0)
    let w = Launch 1
    w.Driver.Press(0, 0xFFFFFF, A)
    w.Driver.Press(0, 1, B)
    w.Driver.Press(0, 0xFFFFFF, A)
    equal "wrapped" B (w.Buttons 0))

test "disconnect with unread keys" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    l.State 0 |> ignore
    l.Driver.Unplug(0, 1)
    equal "keystroke" (only NotConnected) (l.Ask(GetKeystroke, AnyPlayer, 0))
    l.Driver.Press(0, 2, 0)
    equal "new pad starts clean" (0, []) (l.Buttons 0, l.Keys 0))

test "input from before the launch" (fun () ->
    let l = Launch 1
    l.Driver.Press(0, 1, A)
    l.Driver.Press(0, 1, 0)
    l.Driver.Press(0, 1, B)
    equal "queued" ([], B) (l.Keys 0, l.Buttons 0)
    l.Driver.Press(0, 1, 0)
    l.Driver.Press(0, 1, B)
    equal "next press" [ keyB, down, 0 ] (l.Keys 0)
    // The driver may still hold the last report when the first call finds the ring empty.
    let held = Launch 1
    equal "nothing yet" (only NotConnected) (held.State 0)
    held.Driver.Held(0, 1, A)
    equal "held back" ([], A) (held.Keys 0, held.Buttons 0)
    held.Driver.Press(0, 1, A ||| B)
    equal "then live" [ keyB, down, 0 ] (held.Keys 0)
    let fresh = Launch 1
    fresh.State 0 |> ignore
    fresh.Driver.Press(0, 1, A)
    equal "fresh first report" [ keyA, down, 0 ] (fresh.Keys 0))

test "focus" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    equal "read" [ keyA, down, 0 ] (l.Keys 0)
    l.Driver.Press(0, 1, A ||| B)
    let before = (l.State 0).A          // B is queued, unread
    l.Epoch <- 0L
    l.Driver.Press(0, 1, X)
    equal "hidden" { only Success with A = before + 1 } (l.State 0)
    for buttons in [ B; 0; B; X ] do
        l.Driver.Press(0, 1, buttons)
        equal "no sign of activity" { only Success with A = before + 1 } (l.State 0)
    equal "what was read is released" [ keyA, up, 0 ] (l.Keys 0)
    l.Epoch <- -5L
    equal "negative epoch" 0 (l.Buttons 0)
    l.Driver.Press(0, 1, 0)
    l.Driver.Press(0, 1, B)
    l.Epoch <- 2L
    equal "pending background keys" [] (l.Keys 0)
    equal "live state" B (l.Buttons 0)
    l.Driver.Press(0, 1, B ||| X)
    equal "live key" [ keyX, down, 0 ] (l.Keys 0))

test "focus lost and regained between calls" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    l.State 0 |> ignore                 // Queued in epoch 1, unread
    l.Epoch <- 2L
    l.Driver.Press(0, 1, 0)
    l.Driver.Press(0, 1, X)
    equal "neither is replayed" [] (l.Keys 0)
    l.Driver.Press(0, 1, 0)
    l.Driver.Press(0, 1, X)
    equal "new press" [ keyX, down, 0 ] (l.Keys 0))

test "backlog beyond one drain" (fun () ->
    let l = ready 1
    l.Epoch <- 2L
    for i in 1 .. 100 do l.Driver.Press(0, 1, (if i % 2 = 0 then A else 0))
    equal "hidden until empty" (Success, 0) (let r = l.State 0 in r.Result, r.B)
    equal "one drain a call" 36 l.Driver.Waiting
    equal "then shown" A (l.Buttons 0)
    equal "without keystrokes" [] (l.Keys 0)
    // A driver that never stops costs one drain a call.
    let busy = ready 1
    busy.Driver.Meanwhile <- fun () -> busy.Driver.Press(0, 1, A)
    let drains = busy.Driver.Drains
    equal "live meanwhile" A (busy.Buttons 0)
    equal "bounded" (drains + 1) busy.Driver.Drains)

test "report held back by a full ring" (fun () ->
    let fill (l: Launch) = for _ in 1 .. 63 do l.Driver.Press(0, 1, 0)
    let l = ready 1
    l.Epoch <- 0L
    fill l
    l.Epoch <- 2L
    equal "focus is back" [] (l.Keys 0)
    l.Driver.Held(0, 1, A)              // Made without focus, delivered now
    equal "not a press" ([], A) (l.Keys 0, l.Buttons 0)
    l.Driver.Press(0, 1, A ||| B)
    equal "next one is" [ keyB, down, 0 ] (l.Keys 0)
    let focused = ready 1
    fill focused
    focused.State 0 |> ignore
    focused.Driver.Held(0, 1, A)
    equal "held back within one focus" [ keyA, down, 0 ] (focused.Keys 0)
    let changed = ready 1
    fill changed
    changed.State 0 |> ignore
    changed.Epoch <- 2L
    changed.State 0 |> ignore
    changed.Driver.Held(0, 1, A)
    equal "held back across a change" [] (changed.Keys 0)
    changed.Driver.Held(0, 1, 0)
    changed.Driver.Held(0, 1, B)
    equal "still of unknown age" ([], B) (changed.Keys 0, changed.Buttons 0)
    changed.Driver.Press(0, 1, 0)
    changed.Driver.Held(0, 1, A)
    equal "held after a live report" [ keyA, down, 0 ] (changed.Keys 0)
    // A full ring alone says nothing about the reports that follow.
    let fresh = ready 1
    fresh.Epoch <- 0L
    fill fresh
    fresh.Epoch <- 2L
    fresh.State 0 |> ignore
    fresh.Driver.Press(0, 1, A)
    equal "fresh after a full ring" [ keyA, down, 0 ] (fresh.Keys 0)
    // Each player and pad is judged by its own player's reports.
    let two = ready 3
    two.Driver.Press(1, 2, 0)
    two.State 1 |> ignore
    two.Epoch <- 2L
    two.State 0 |> ignore
    two.Driver.Press(0, 1, A)
    two.Driver.Held(1, 2, B)
    equal "another player's report" [ keyA, down, 0 ] (two.Keys AnyPlayer)
    two.Driver.Unplug(0, 1)
    two.Driver.Held(0, 3, X)
    equal "replacement pad" [ keyX, down, 0 ] (two.Keys 0)
    two.Driver.Held(0, 1, A)
    equal "held report of the old pad" X (two.Buttons 0))

/// The producer and drain of drivers/usb/gamepad.fs over a ring of `room` frames.
type Wired(mask, room) =
    do Gamepad.HostEndpoint.reset room
    let lane = Gamepad.lane 1L<Gamepad.HostEndpoint.sendendpoint>
    let rx = 1L<Gamepad.HostEndpoint.recvendpoint>
    member val Launch = Launch(mask, Gamepad.drain rx)
    member _.Lane = lane
    /// Boot moves the receive end to its process.
    member _.HandOff() = Gamepad.HostEndpoint.receiver <- owner
    /// The driver wakes up because there is room.
    member _.Flush() = Gamepad.flush lane
    member _.Attach player = Gamepad.attach lane player
    member _.Detach(player, generation) = Gamepad.detach lane player generation
    member _.Press(player, generation, buttons: int) =
        let packet = Array.zeroCreate<byte> 32
        packet.[1] <- 20uy
        System.BitConverter.GetBytes(buttons).CopyTo(packet, 2)
        Gamepad.report lane player generation packet 20
    /// Take all frames as (player, generation, connected, buttons, held).
    member _.Frames() =
        let frames = ResizeArray()
        let status =
            Gamepad.drain rx (fun player generation connected buttons _ _ held ->
                frames.Add((player, generation, connected, buttons, held)))
        status, List.ofSeq frames

test "driver: held flag" (fun () ->
    let w = Wired(1, 2)
    let g = w.Attach 0
    w.Press(0, g, A)
    equal "nothing before the handoff" (0, []) (w.Frames())
    w.HandOff()
    w.Flush()
    w.Press(0, g, B)
    equal "only the first waited" (0, [ 0, g, true, A, true; 0, g, true, B, false ]) (w.Frames())
    for buttons in [ 0; A; B; X ] do w.Press(0, g, buttons)
    equal "full" (0, [ 0, g, true, 0, false; 0, g, true, A, false ]) (w.Frames())
    // The next report must not hide in the one that waited, nor make it look fresh.
    w.Press(0, g, A)
    equal "coalesced, then fresh" (0, [ 0, g, true, X, true; 0, g, true, A, false ]) (w.Frames())
    for buttons in [ 0; A; B ] do w.Press(0, g, buttons)
    w.Detach(0, g)
    let next = w.Attach 0
    w.Frames() |> ignore
    w.Press(0, next, X)
    equal "a new pad does not inherit it" (0, [ 0, g, false, 0, false; 0, next, true, X, false ]) (w.Frames()))

test "driver: header" (fun () ->
    let w = Wired(1, 4)
    let send header = Gamepad.HostEndpoint.ring.Enqueue(struct (header, 0, 0, 0))
    send 0x5FFFFFF3
    equal "largest report" (0, [ 3, 0xFFFFFF, true, 0, true ]) (w.Frames())
    let gone = [ for player in 0 .. 3 -> player, 0, false, 0, false ]
    for header in [ 0x60000010; 0x40000010; 0x70000010; 0x30000010; 0x50000000; 0x50000014 ] do
        Gamepad.HostEndpoint.reset 4
        send header
        equal (sprintf "malformed %x" header) (-2, gone) (w.Frames()))

test "driver: press after the handoff" (fun () ->
    let w = Wired(1, 63)
    let g = w.Attach 0
    w.HandOff()
    equal "nothing yet" (only NotConnected) (w.Launch.State 0)
    w.Press(0, g, A)
    equal "fresh" [ keyA, down, 0 ] (w.Launch.Keys 0))

test "driver: press before the handoff" (fun () ->
    let w = Wired(1, 63)
    let g = w.Attach 0
    w.Press(0, g, A)
    w.HandOff()
    equal "nothing yet" (only NotConnected) (w.Launch.State 0)
    w.Flush()
    equal "delayed" ([], A) (w.Launch.Keys 0, w.Launch.Buttons 0)
    w.Press(0, g, A ||| B)
    equal "fresh" [ keyB, down, 0 ] (w.Launch.Keys 0))

test "driver: focus and a full ring of any size" (fun () ->
    for room in [ 1; 3; 63 ] do
        let start () =
            let w = Wired(1, room)
            let g = w.Attach 0
            w.HandOff()
            w.Launch.State 0 |> ignore
            w.Launch.Epoch <- 0L
            w.Launch.State 0 |> ignore
            for _ in 1 .. room do w.Press(0, g, 0)
            w, g
        let w, g = start ()
        w.Press(0, g, A)                // Without focus, and there is no room
        w.Launch.Epoch <- 2L
        equal "focus is back" [] (w.Launch.Keys 0)
        w.Flush()
        equal "delayed" ([], A) (w.Launch.Keys 0, w.Launch.Buttons 0)
        w.Press(0, g, 0)
        w.Launch.State 0 |> ignore
        w.Press(0, g, A)
        equal "fresh" [ keyA, down, 0 ] (w.Launch.Keys 0)
        let w, g = start ()
        w.Launch.Epoch <- 2L
        w.Launch.State 0 |> ignore
        w.Press(0, g, A)
        equal "fresh at once" [ keyA, down, 0 ] (w.Launch.Keys 0)
        for _ in 1 .. room do w.Press(0, g, 0)
        w.Press(0, g, B)
        equal "released" [ keyA, up, 0 ] (w.Launch.Keys 0)
        w.Flush()
        equal "delayed within one focus" [ keyB, down, 0 ] (w.Launch.Keys 0))

test "bounded keystrokes" (fun () ->
    let l = ready 1
    for _ in 1 .. 200 do
        l.Driver.Press(0, 1, A)
        l.Driver.Press(0, 1, 0)
        l.State 0 |> ignore
    let keys = l.Keys 0
    equal "room" true (keys.Length <= Room && keys.Length % 2 = 0)
    equal "alternate" (List.init keys.Length (fun i -> keyA, (if i % 2 = 0 then down else up), 0)) keys)

test "enable" (fun () ->
    let l = ready 1
    equal "off" (only Success) (l.Ask(Enable, 0, 0))
    l.Driver.Press(0, 1, A)
    equal "neutral" (0, []) (l.Buttons 0, l.Keys 0)
    l.Driver.Press(0, 1, B)
    equal "on" (only Success) (l.Ask(Enable, 0, 1))
    equal "no replay" (B, []) (l.Buttons 0, l.Keys 0)
    l.Epoch <- 0L
    l.Ask(Enable, 0, 1) |> ignore
    equal "does not give focus" 0 (l.Buttons 0))

test "driver gone" (fun () ->
    let l = ready 3
    l.Driver.Press(1, 2, A)
    l.State 1 |> ignore
    l.Driver.Open <- false
    for player in 0 .. 1 do equal "disconnected" (only NotConnected) (l.State player)
    equal "keystroke" (only NotConnected) (l.Ask(GetKeystroke, AnyPlayer, 0))
    let drains = l.Driver.Drains
    l.Epoch <- 2L
    equal "still" (only NotConnected) (l.State 0)
    equal "not drained again" drains l.Driver.Drains
    NtResources.revoke l.Grant
    equal "released" 1 l.Driver.Releases)

test "revoked" (fun () ->
    let l = ready 1
    l.Driver.Press(0, 1, A)
    let drains = l.Driver.Drains
    let pages = frames.Count
    NtResources.revoke l.Grant
    NtResources.revoke l.Grant
    equal "released once" 1 l.Driver.Releases
    equal "denied" (-1L, None) (l.Raw(owner, 1L, Array.zeroCreate 20))
    equal "never drained" drains l.Driver.Drains
    equal "page freed" (pages - 1) frames.Count)

test "closed provider" (fun () ->
    let driver = Driver()
    let p = PadProvider.createWith driver.Drain (fun () -> driver.Releases <- driver.Releases + 1) 1 (fun () -> 1L)
    p.Close ()
    p.Close ()
    equal "released once" 1 driver.Releases
    let page = umTryNewPage ()
    equal "call" -1L (p.Call 1L page 20L)
    equal "malformed call" -1L (p.Call 9L page 3L)
    equal "drains" 0 driver.Drains
    pageFreeK page)

for name, body in tests do
    try body ()
    with e -> failwithf "%s: %s" name e.Message
printfn "PASS: %d bridge tests, %d checks" tests.Count checks
