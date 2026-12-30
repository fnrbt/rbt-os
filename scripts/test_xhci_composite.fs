/// Composite USB HID and storage through the real xHCI driver: scripts/test_xhci_composite.sh.
module CompositeTest

open System
open System.Collections.Generic
open XhciModel

let mutable checks = 0
let check what expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s:\n  expected %A\n  got      %A" what expected actual

let hex (text: string) =
    text.Split ([| ' '; '\n' |], StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun b -> Convert.ToByte (b, 16))
let le value = [ byte value; byte (value >>> 8) ]

// ---------------------------------------------------------------------------
// Real report descriptors of touchscreens, from the Linux HID selftests:
// ASUS 0486:0185, Data Modul 7374:1232 and TRS-Star 238f:0001.
// https://github.com/torvalds/linux/blob/master/tools/testing/selftests/hid/tests/test_multitouch.py
// Those tests hold no captured reports; the ones here are packed by hand.
// ---------------------------------------------------------------------------
let asus =
    hex ("05 0d 09 04 a1 01 85 01 09 22 a1 02 09 42 15 00 25 01 95 01 75 01 81 02 09 32 81 02 09 47 81 02 75 05 81 03 "
       + "09 30 26 ff 00 75 08 81 02 09 51 25 02 81 02 26 96 0d 05 01 75 10 55 0d 65 33 09 30 35 00 46 fd 1d 81 02 "
       + "09 31 46 60 11 81 02 c0 09 22 a1 02 05 0d 35 00 45 00 55 00 65 00 09 42 25 01 75 01 81 02 09 32 81 02 "
       + "09 47 81 02 75 05 81 03 09 30 26 ff 00 75 08 81 02 09 51 25 02 81 02 26 96 0d 05 01 75 10 55 0d 65 33 "
       + "09 30 46 fd 1d 81 02 09 31 46 60 11 81 02 c0 35 00 45 00 55 00 65 00 05 0d 09 54 75 08 25 02 81 02 "
       + "85 08 09 55 b1 02 c0 09 0e a1 01 85 07 09 22 a1 00 09 52 25 0a b1 02 c0 05 0c 09 01 a1 01 85 06 09 01 "
       + "26 ff 00 95 08 b1 02 c0 c0 05 01 09 02 a1 01 85 03 09 01 a1 00 05 09 19 01 29 02 25 01 75 01 95 02 81 02 "
       + "95 06 81 03 26 96 0d 05 01 75 10 95 01 55 0d 65 33 09 30 46 fd 1d 81 02 09 31 46 60 11 81 02 c0 c0 "
       + "06 ff 01 09 01 a1 01 26 ff 00 35 00 45 00 55 00 65 00 85 05 75 08 95 3f 09 00 81 02 c0")
let modul =
    hex ("05 0d 09 04 a1 01 85 01 09 22 a1 00 09 42 15 00 25 01 75 01 95 01 81 02 09 32 81 02 09 37 81 02 "
       + "25 1f 75 05 09 51 81 02 05 01 55 0e 65 11 35 00 75 10 46 d0 07 26 ff 0f 09 30 81 02 46 40 06 09 31 81 02 "
       + "05 0d 75 08 85 02 09 55 25 10 b1 02 c0 c0")
let star =
    hex ("05 0d 09 04 a1 01 85 01 09 22 a1 00 09 42 15 00 25 01 75 01 95 01 81 02 09 32 95 01 81 03 09 37 95 01 81 03 "
       + "95 01 81 03 15 00 25 0f 75 04 09 51 95 01 81 02 09 54 95 01 81 02 09 55 95 01 81 02 05 01 26 ff 03 15 00 "
       + "75 10 65 00 09 30 95 01 81 02 09 31 81 02 c0 05 0d 09 0e 85 02 09 23 a1 02 15 00 25 0a 09 52 75 08 95 01 "
       + "b1 02 09 53 95 01 b1 02 09 55 95 01 b1 02 c0 c0")
/// Consumer control: a HID interface that no driver here wants.
let media = hex "05 0c 09 01 a1 01 15 00 26 ff 03 19 00 2a ff 03 75 10 95 01 81 00 c0"
/// Absolute pointer with five buttons, X and Y to 32767, and a wheel.
let tablet =
    hex ("05 01 09 02 a1 01 09 01 a1 00 05 09 19 01 29 05 15 00 25 01 95 05 75 01 81 02 95 01 75 03 81 01 "
       + "05 01 09 30 09 31 15 00 26 ff 7f 75 10 95 02 81 02 09 38 15 81 25 7f 75 08 95 01 81 06 c0 c0")

// Reports. ASUS: per finger flags, pressure, contact, X, Y; then the count.
let asusFinger down id x y = [ (if down then 7uy else 0uy); 0uy; byte id ] @ le x @ le y
let asusTouch a b = Array.ofList ([ 1uy ] @ a @ b @ [ 2uy ])
let modulTouch id down x y = Array.ofList ([ 1uy; byte ((if down then 7 else 6) ||| (id <<< 3)) ] @ le x @ le y)
let starTouch id x y = Array.ofList ([ 1uy; byte (1 ||| (id <<< 4)); 0xA1uy ] @ le x @ le y)
let keys mods (codes: int list) = Array.ofList ([ byte mods; 0uy ] @ [ for i in 0 .. 5 -> if i < codes.Length then byte codes.[i] else 0uy ])
let mouse buttons x y = [| byte buttons; byte x; byte y; 0uy |]
let tabletAt buttons x y = Array.ofList ([ byte buttons ] @ le x @ le y @ [ 0uy ])

// ---------------------------------------------------------------------------
// Configurations, written out here from USB 2.0 and HID 1.11 only.
// ---------------------------------------------------------------------------
let identity = hex "12 01 00 02 00 00 00 40 34 12 78 56 00 01 00 00 00 01"
let interfaceOf number alternate cls sub proto = [ 9; 4; number; alternate; 1; cls; sub; proto; 0 ] |> List.map byte
let hidOf (report: byte[]) = [ 9uy; 0x21uy; 0x11uy; 1uy; 0uy; 1uy; 0x22uy ] @ le report.Length
let endpointOf address kind packet = [ 7uy; 5uy; byte address; byte kind ] @ le packet @ [ 10uy ]
let keyboardAt number address = interfaceOf number 0 3 1 1 @ hidOf media @ endpointOf address 3 8
let mouseAt number address = interfaceOf number 0 3 1 2 @ hidOf media @ endpointOf address 3 4
let reportAt number address packet report = interfaceOf number 0 3 0 0 @ hidOf report @ endpointOf address 3 packet
let configuration (parts: byte list list) =
    let body = List.concat parts
    let count = parts.Length
    Array.ofList ([ 9uy; 2uy ] @ le (9 + body.Length) @ [ byte count; 1uy; 0uy; 0x80uy; 50uy ] @ body)

/// Interface numbers with gaps, endpoints out of order, an unused HID interface,
/// an alternate setting and an OUT endpoint which must all be left alone.
let composite =
    device identity
        (configuration [ keyboardAt 0 0x83
                         reportAt 2 0x81 16 media
                         mouseAt 3 0x82
                         interfaceOf 5 0 3 0 0 @ hidOf asus @ endpointOf 0x04 3 64 @ endpointOf 0x86 3 64
                         interfaceOf 5 1 3 0 0 @ hidOf asus @ endpointOf 0x89 3 64
                         reportAt 7 0x85 8 modul ])
        [ 0, media; 2, media; 3, media; 5, asus; 7, modul ]
let fresh (d: Device) = { d with Requests = List(); Wrappers = List() }
let kbd, mou, scr1, scr2 = 7, 5, 13, 11 // device context index = 2 * endpoint + 1

// ---------------------------------------------------------------------------
// One driver over one controller, with the consumer of its input lane.
// ---------------------------------------------------------------------------
type Input =
    | Key of int * int
    | Button of int * int
    | Move of int * int
    | At of int * int
    | Relative of int
    | Touch of device: int * phase: int * slot: int * x: int * y: int

type Rig(hc: Controller, lane: Host.Channel, pads: Host.Channel, msc: UsbMscPort) =
    let live = HashSet<struct (int * int)>()
    let held = HashSet<struct (int * int)>()
    let mutable stamp = 0L
    /// Decode everything the driver has sent. Whatever the test, contacts start
    /// once and end once, keys and buttons alternate, and time never runs back.
    member _.Take () =
        [ while lane.Records.Count > 0 do
            let r = lane.Records.Dequeue ()
            let kind, dev, code, value = inputKind r.[0], inputDev r.[0], inputCode r.[0], r.[1]
            let at = int64 (inputStamp r.[2] r.[3])
            if at < stamp then failwithf "input went back in time by %d" (stamp - at)
            stamp <- at
            if kind = INPUT_TOUCH then
                let phase, contact = inputTouchPhase code, struct (dev, inputTouchSlot code)
                if phase = TOUCH_DOWN then (if not (live.Add contact) then failwithf "contact %A is already down" contact)
                elif not (live.Contains contact) then failwithf "contact %A is not down (phase %d)" contact phase
                elif phase <> TOUCH_MOVE then live.Remove contact |> ignore
                yield Touch (dev, phase, inputTouchSlot code, inputTouchX value, inputTouchY value)
            elif kind = INPUT_KEY || kind = INPUT_BTN then
                let what = struct (kind, code)
                if not (if value = 1 then held.Add what else held.Remove what) then failwithf "%A repeated edge %d" what value
                yield if kind = INPUT_KEY then Key (code, value) else Button (code, value)
            elif kind = INPUT_REL then yield Move (code, value)
            elif kind = INPUT_ABS then yield At (code, value)
            elif kind = INPUT_CAP then yield Relative value
            elif kind <> INPUT_SYN then failwithf "unexpected input kind %d" kind ]
    member r.Expect what expected = check what expected (r.Take ())
    member _.Quiet = live.Count = 0 && held.Count = 0
    member _.Hc = hc
    member _.Lane = lane
    member _.Pads = pads
    member _.Msc : UsbMscPort = msc
    member _.Send port dci report = hc.Complete (hc.SlotOf port) dci 1 report |> ignore

/// The script runs whenever the driver is idle, up to its next yield.
let scenarioWith slots ports (classes: UsbClassBinding[]) name (before: Controller -> unit) (script: Rig -> UsbControlPort -> seq<unit>) =
    let hc = Controller(slots, ports)
    Host.log.Clear () |> ignore
    Host.interrupted <- false
    Host.waits <- 0
    Host.readRegister <- hc.Read
    Host.writeRegister <- fun off value -> hc.Write off value
    before hc
    let struct (_, tx, _) = endpointCreate 1024
    let struct (_, padTx, _) = endpointCreate 1024
    // The driver makes storage, result, change, control and reply endpoints in turn.
    let msc: UsbMscPort =
        { Commands = (tx + 2L<sendendpoint>); Results = (int64 tx + 3L) * 1L<recvendpoint>
          Changes = (int64 tx + 4L) * 1L<recvendpoint> }
    let rig = Rig(hc, Host.channels.[int tx - 1], Host.channels.[int padTx - 1], msc)
    let control: UsbControlPort =
        { Commands = (tx + 5L<sendendpoint>); Results = (int64 tx + 6L) * 1L<recvendpoint> }
    let steps = (script rig control).GetEnumerator ()
    Host.idle <- fun () -> if not (steps.MoveNext ()) then raise Finished
    actorsOpen <- 0
    try
        try xhciStartWithPad 0<bdf> 0<bar> classes tx padTx 3 4 true -1 |> ignore
        with Finished -> ()
        rig.Take () |> ignore
        printfn "  %s" name
        stdout.Flush ()
    with e -> raise (Exception (sprintf "%s: %s\n--- driver log ---\n%s" name e.Message (Host.log.ToString ()), e))
let scenario name before script = scenarioWith 8 4 [||] name before script

let requests (d: Device) =
    [ for s in d.Requests do
        match s.Type, s.Request with
        | 0x00, 9 -> yield "configuration", s.Value
        | 0x81, 6 -> yield "report", s.Index
        | 0x21, 0x0B -> yield "protocol", s.Index
        | 0x21, 0x0A -> yield "idle", s.Index
        | 0x21, 0xFF -> yield "reset", s.Index
        | 0x02, 1 -> yield "clear", s.Index
        | 0x80, 6 when s.Value >>> 8 = 3 -> yield "string", s.Value &&& 255
        | _ -> () ]
let down, move, up, cancel = TOUCH_DOWN, TOUCH_MOVE, TOUCH_UP, TOUCH_CANCEL

/// Hold something on every interface: key 4, the left button and three contacts.
let holdAll (r: Rig) port =
    let first = 32 + r.Hc.SlotOf port
    r.Send port kbd (keys 0 [ 4 ])
    r.Send port scr1 (asusTouch (asusFinger true 0 0 0) (asusFinger true 1 3478 3478))
    r.Send port mou (mouse 1 5 0)
    r.Send port scr2 (modulTouch 9 true 4095 0)
    first
let held first second =
    [ Key (4, 1); Touch (first, down, 0, 0, 0); Touch (first, down, 1, 32767, 32767); Move (0, 5); Button (0, 1)
      Touch (second, down, 0, 32767, 0) ]
/// Release in descriptor order.
let released first second =
    [ Key (4, 0); Button (0, 0); Touch (first, cancel, 0, 0, 0); Touch (first, cancel, 1, 32767, 32767)
      Touch (second, cancel, 0, 32767, 0) ]
let other = 97

printfn "composite USB HID and storage:"
actorCreate <- Actor.create

let binding = fresh composite
scenario "every HID interface of one configuration" (fun hc -> hc.Attach 1 binding) (fun r _ ->
    seq {
        check "requests name their interface"
            [ "configuration", 1; "protocol", 0; "idle", 0; "report", 2; "protocol", 3; "report", 5; "report", 7 ] (requests binding)
        check "one interrupt IN endpoint each" [ mou, 7; kbd, 7; scr2, 7; scr1, 7 ] (r.Hc.Endpoints 1)
        check "context entries" scr1 (r.Hc.ContextEntries 1)
        let slot = r.Hc.SlotOf 1
        check "armed lengths" [ Some 8; Some 8; Some 64; Some 8 ] [ for d in [ kbd; mou; scr1; scr2 ] -> r.Hc.Armed slot d ]
        r.Expect "a mouse is announced" [ Relative 1 ]
        let first = holdAll r 1
        yield ()
        check "first screen keeps the slot's device" (32 + slot) first
        r.Expect "one report of each" (held first other)
        check "all armed again" [ Some 8; Some 8; Some 64; Some 8 ] [ for d in [ kbd; mou; scr1; scr2 ] -> r.Hc.Armed slot d ]
        // Both screens use touch slot 0 at once and end separately.
        r.Send 1 scr2 (modulTouch 9 false 0 0)
        r.Send 1 scr1 (asusTouch (asusFinger true 0 3478 0) (asusFinger false 0 0 0))
        r.Send 1 kbd (keys 0 [])
        r.Send 1 mou (mouse 0 0 -3)
        yield ()
        r.Expect "independent ends"
            [ Touch (other, up, 0, 32767, 0); Touch (first, up, 1, 32767, 32767); Touch (first, move, 0, 32767, 0)
              Key (4, 0); Move (1, -3); Button (0, 0) ]
        // Around the transfer rings (63 TRBs) and the event ring (256) many times.
        for i in 1 .. 700 do
            r.Send 1 kbd (keys 0 (if i &&& 1 = 1 then [ 5 ] else []))
            r.Send 1 scr2 (modulTouch 3 (i &&& 1 = 1) 0 0)
            yield ()
            r.Expect "ring wrap"
                (if i &&& 1 = 1 then [ Key (5, 1); Touch (other, down, 0, 0, 0) ] else [ Key (5, 0); Touch (other, up, 0, 0, 0) ])
    })

scenario "completions which own no outstanding transfer" (fun hc -> hc.Attach 1 (fresh composite)) (fun r _ ->
    seq {
        let slot = r.Hc.SlotOf 1
        r.Take () |> ignore
        let trb = r.Hc.Complete slot kbd 1 (keys 0 [ 4 ])
        yield ()
        r.Expect "key" [ Key (4, 1) ]
        let armed () = [ for d in [ kbd; mou; scr1; scr2 ] -> r.Hc.Armed slot d ]
        let before = armed ()
        r.Hc.Event slot kbd trb 1 0             // the same transfer once more
        r.Hc.Event slot mou trb 1 0             // on a sibling
        r.Hc.Event slot kbd (trb + 0x40L) 1 0   // never submitted
        r.Hc.Event slot kbd 0L 1 0              // no transfer
        r.Hc.Event slot kbd trb 6 0             // an old error is not a new one
        r.Hc.Event slot 9 trb 1 0               // an endpoint nobody has
        r.Hc.Event (slot + 1) kbd trb 1 0       // a slot nobody has
        yield ()
        r.Expect "nothing" []
        check "nothing resubmitted" before (armed ())
        check "slot is kept" slot (r.Hc.SlotOf 1)
        // Twice while its report still waits for room.
        r.Lane.Room <- 0
        r.Send 1 kbd (keys 0 [ 4; 5 ])
        yield ()
        let waiting = r.Hc.Complete slot scr2 1 (modulTouch 1 true 0 0)
        r.Hc.Event slot scr2 waiting 1 6        // would shorten the waiting report
        r.Hc.Event slot scr2 waiting 4 0        // would fail the slot
        yield ()
        r.Lane.Room <- 1000
        yield ()
        r.Expect "delivered once" [ Key (5, 1); Touch (other, down, 0, 0, 0) ]
        check "and armed once" (Some 8) (r.Hc.Armed slot scr2)
    })

scenario "backpressure keeps completion order and one report each" (fun hc -> hc.Attach 1 (fresh composite)) (fun r _ ->
    seq {
        let slot = r.Hc.SlotOf 1
        let first = 32 + slot
        r.Take () |> ignore
        r.Lane.Room <- 1
        // Against both descriptor order and endpoint order.
        r.Send 1 scr1 (asusTouch (asusFinger true 0 0 0) (asusFinger true 1 3478 3478))
        yield ()
        check "taken, partly queued, armed" (Some 64) (r.Hc.Armed slot scr1)
        r.Send 1 scr2 (modulTouch 9 true 4095 0)
        r.Send 1 mou (mouse 1 5 0)
        r.Send 1 kbd (keys 0 [ 4 ])
        r.Send 1 scr1 (asusTouch (asusFinger true 0 3478 0) (asusFinger true 1 3478 3478))
        yield ()
        check "waiting reports keep their buffers" [ None; None; None; None ]
            [ for d in [ kbd; mou; scr1; scr2 ] -> r.Hc.Armed slot d ]
        let got = List()
        for _ in 1 .. 30 do
            got.AddRange (r.Take ())
            yield ()
        check "order of completion"
            [ Touch (first, down, 0, 0, 0); Touch (first, down, 1, 32767, 32767); Touch (other, down, 0, 32767, 0)
              Move (0, 5); Button (0, 1); Key (4, 1); Touch (first, move, 0, 32767, 0) ] (List.ofSeq got)
        check "all armed again" [ Some 8; Some 8; Some 64; Some 8 ] [ for d in [ kbd; mou; scr1; scr2 ] -> r.Hc.Armed slot d ]
    })

scenario "detach under backpressure, then the same device numbers again" (fun hc -> hc.Attach 1 (fresh composite)) (fun r _ ->
    seq {
        r.Take () |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        let pages = Memory.livePages ()
        for round in 1 .. 3 do
            // Nothing is read from here until the next device has reported.
            r.Lane.Room <- 0
            r.Send 1 kbd (keys 0 [ 4; 6 ])
            r.Send 1 scr2 (modulTouch 12 true 0 0)
            yield ()
            r.Hc.Detach 1
            yield ()
            check "retired" -1 (r.Hc.SlotOf 1)
            check "drivers closed" 0 actorsOpen
            r.Hc.Attach 1 (fresh composite)
            yield ()
            check "same slot" (first - 32) (r.Hc.SlotOf 1)
            holdAll r 1 |> ignore
            yield ()
            r.Lane.Room <- 1000
            yield ()
            // Key 6 was delivered before the pressure showed; contact 12 never was.
            // The one queued mouse record holds its latest state.
            check "ends of the old, then the new"
                ([ Key (6, 1); Key (4, 0); Key (6, 0) ] @ List.tail (released first other) @ [ Relative 1 ] @ held first other)
                (r.Take ())
        check "no memory kept" pages (Memory.livePages ())
        r.Hc.Detach 1
        yield ()
        r.Expect "all released" (released first other @ [ Relative 0 ])
        check "quiet" true r.Quiet
    })

scenario "a transfer error releases the siblings and binds them again" (fun hc -> hc.Attach 1 (fresh composite); hc.Attach 2 (fresh composite)) (fun r _ ->
    seq {
        r.Take () |> ignore
        for victim in [ kbd; mou; scr1; scr2 ] do
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            let slot = r.Hc.SlotOf 1
            r.Hc.Complete slot victim 4 [||] |> ignore
            // Reports already on their way must not land after the release.
            if victim <> scr1 then r.Send 1 scr1 (asusTouch (asusFinger true 2 0 0) (asusFinger true 1 0 0))
            yield ()
            r.Expect "released, bound again on the other device's mouse" (released first other)
            check "armed" (Some 64) (r.Hc.Armed (r.Hc.SlotOf 1) scr1)
        r.Send 2 kbd (keys 0 [ 9 ])
        yield ()
        r.Expect "the other device never noticed" [ Key (9, 1) ]
    })

scenario "a slot which cannot be disabled lets go, but keeps its device numbers" (fun hc -> hc.Attach 1 (fresh composite)) (fun r _ ->
    seq {
        r.Take () |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        let slot = r.Hc.SlotOf 1
        let trbs = [ for d in [ kbd; scr1 ] -> d, r.Hc.Armed slot d ]
        check "armed" [ kbd, Some 8; scr1, Some 64 ] trbs
        r.Hc.DisableFails <- true
        r.Hc.Detach 1
        yield ()
        // Every retry repeats the state of the relative axes, but no release.
        check "released once, retries included" (released first other @ [ Relative 0 ]) (List.distinct (r.Take ()))
        r.Send 1 scr1 (asusTouch (asusFinger true 0 0 0) (asusFinger true 1 0 0))
        r.Send 1 kbd (keys 0 [ 7 ])
        yield ()
        r.Expect "late completions" []
        check "are not armed again" [ None; None ] [ for d in [ kbd; scr1 ] -> r.Hc.Armed slot d ]
        r.Hc.Attach 2 (fresh composite)
        yield ()
        check "second device" [ Relative 0; Relative 1 ] (List.distinct (r.Take ()))
        let second = holdAll r 2
        yield ()
        check "another slot" true (second <> first)
        r.Expect "no number of the pinned slot" (held second (other + 1))
    })

for loss in [ "vanishes"; "reports an error"; "is reset"; "is suspended" ] do
    scenario ("everything is released when the controller " + loss) (fun hc -> hc.Attach 1 (fresh composite)) (fun r control ->
        seq {
            r.Take () |> ignore
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            // A report which waits for room is lost with the controller.
            r.Lane.Room <- 0
            r.Send 1 mou (mouse 1 2 0)
            yield ()
            r.Send 1 scr2 (modulTouch 14 true 0 0)
            yield ()
            match loss with
            | "vanishes" -> r.Hc.Vanish ()
            | "reports an error" -> r.Hc.Fail ()
            | "is reset" -> endpointTrySend control.Commands USB_CONTROLLER_RESET |> ignore
            | _ -> endpointTrySend control.Commands USB_CONTROLLER_SUSPEND |> ignore
            yield ()
            yield ()
            r.Lane.Room <- 1000
            yield ()
            yield ()
            let ends = [ Move (0, 2) ] @ released first other
            match loss with
            | "vanishes" -> r.Expect "released for good" (ends @ [ Relative 0 ])
            | "is suspended" ->
                r.Expect "released while suspended" ends
                endpointTrySend control.Commands USB_CONTROLLER_RESUME |> ignore
                yield ()
                r.Expect "a new mouse after resume" [ Relative 0; Relative 1 ]
            | _ -> r.Expect "released, bound again" (ends @ [ Relative 1 ])
            check "quiet" true r.Quiet
            check "drivers open" (if loss = "vanishes" then 0 else 2) actorsOpen
            if loss <> "vanishes" then
                let again = holdAll r 1
                yield ()
                r.Expect "works again" (held again other)
        })

/// Five screens on one device.
let wall =
    device identity (configuration [ for i in 0 .. 4 -> reportAt i (0x81 + i) 16 star ]) [ for i in 0 .. 4 -> i, star ]
scenario "no two screens share a device number" (fun hc -> for p in 1 .. 3 do hc.Attach p (fresh wall)) (fun r _ ->
    let land' port = for i in 0 .. 4 do r.Send port (3 + 2 * i) (starTouch 1 0 0)
    let devices events = [ for e in events do match e with Touch (d, p, _, _, _) when p = down -> yield d | _ -> () ]
    seq {
        for p in 1 .. 3 do land' p
        yield ()
        check "fifteen screens" [ 33; 97; 98; 99; 100; 34; 101; 102; 103; 104; 35; 105; 106; 107; 108 ] (devices (r.Take ()))
        r.Hc.Detach 2
        yield ()
        check "only its own contacts end" [ 34; 101; 102; 103; 104 ]
            [ for e in r.Take () do match e with Touch (d, p, _, _, _) when p = cancel -> yield d | _ -> () ]
        r.Hc.Attach 4 (fresh wall)
        yield ()
        land' 4
        yield ()
        check "free numbers only" [ 34; 101; 102; 103; 104 ] (devices (r.Take ()))
    })

scenarioWith 32 32 [||] "at most 64 screens, then recovery" (fun hc -> for p in 1 .. 13 do hc.Attach p (fresh wall)) (fun r _ ->
    let armed port = [ for i in 0 .. 4 do if (r.Hc.Armed (r.Hc.SlotOf port) (3 + 2 * i)).IsSome then yield i ]
    seq {
        check "twelfth device" [ 0 .. 4 ] (armed 12)
        check "last device is cut short" [ 0 .. 3 ] (armed 13)
        // Every contact of every screen ends while nobody reads.
        for p in 1 .. 13 do for i in armed p do r.Send p (3 + 2 * i) (starTouch 1 0 0)
        yield ()
        check "all touch" 64 (r.Take ()).Length
        r.Lane.Room <- 0
        for p in 1 .. 13 do r.Hc.Detach p
        yield ()
        r.Lane.Room <- 1000
        yield ()
        check "all cancelled" 64 (r.Take ()).Length
        check "quiet" true r.Quiet
    })

/// Requests are refused for one interface at a time.
let refusing condition answer = { fresh composite with Special = fun s -> if condition s then Some answer else None }
let survivors name device (before: Controller -> unit) expected =
    scenario name (fun hc -> before hc; hc.Attach 1 device) (fun r _ ->
        seq {
            let slot = r.Hc.SlotOf 1
            check name expected [ for d in [ kbd; mou; scr1; scr2 ] do if (r.Hc.Armed slot d).IsSome then yield d ]
            if List.contains scr2 expected then
                r.Take () |> ignore
                r.Send 1 scr2 (modulTouch 1 true 0 0)
                yield ()
                r.Expect "last interface works" [ Touch ((if List.contains scr1 expected then other else 32 + slot), down, 0, 0, 0) ]
        })
survivors "mouse refuses its protocol" (refusing (fun s -> s.Request = 0x0B && s.Index = 3) Stall) ignore [ kbd; scr1; scr2 ]
survivors "keyboard refuses idle" (refusing (fun s -> s.Request = 0x0A) Stall) ignore [ kbd; mou; scr1; scr2 ]
survivors "screen refuses its descriptor" (refusing (fun s -> s.Type = 0x81 && s.Index = 5) Stall) ignore [ kbd; mou; scr2 ]
survivors "screen never answers" (refusing (fun s -> s.Type = 0x81 && s.Index = 5) Silent) ignore [ kbd; mou; scr2 ]
survivors "screen descriptor is malformed" (refusing (fun s -> s.Type = 0x81 && s.Index = 5) (Data (Array.truncate 60 asus))) ignore [ kbd; mou; scr2 ]
survivors "no bandwidth for one endpoint" (fresh composite) (fun hc -> hc.Unavailable <- 1 <<< scr1) [ kbd; mou; scr2 ]
survivors "configuration refused" (refusing (fun s -> s.Type = 0 && s.Request = 9) Stall) ignore []

let conflicting =
    device identity
        (configuration [ keyboardAt 0 0x83; mouseAt 1 0x83; mouseAt 0 0x82; reportAt 2 0x85 8 modul ]) [ 2, modul ]
scenario "an endpoint or interface number has one owner" (fun hc -> hc.Attach 1 conflicting) (fun r _ ->
    seq {
        check "requests" [ "configuration", 1; "protocol", 0; "idle", 0; "report", 2 ] (requests conflicting)
        check "endpoints" [ kbd, 7; scr2, 7 ] (r.Hc.Endpoints 1)
        r.Send 1 kbd (keys 0 [ 4 ])
        yield ()
        r.Expect "a keyboard" [ Key (4, 1) ]
    })

let two =
    device identity (configuration [ keyboardAt 0 0x81; keyboardAt 1 0x82; mouseAt 2 0x83; reportAt 3 0x84 8 tablet ]) [ 3, tablet ]
scenario "interfaces of a kind share holds" (fun hc -> hc.Attach 1 two) (fun r _ ->
    seq {
        r.Expect "mouse" [ Relative 1 ]
        r.Send 1 3 (keys 2 [ 4 ])
        r.Send 1 5 (keys 2 [ 4; 5 ])
        r.Send 1 7 (mouse 1 0 0)
        r.Send 1 9 (tabletAt 1 32767 0)
        yield ()
        r.Send 1 3 (keys 0 [])
        r.Send 1 7 (mouse 0 0 0)
        yield ()
        r.Expect "first press, no release yet"
            [ Key (0xE1, 1); Key (4, 1); Key (5, 1); Button (0, 1); At (0, 32767); At (1, 0) ]
        r.Hc.Detach 1
        yield ()
        r.Expect "last release" [ Key (4, 0); Key (5, 0); Key (0xE1, 0); Button (0, 0); Relative 0 ]
    })

/// Its last endpoint descriptor is cut short, though not its stated length.
let cut = { fresh two with Configuration = Array.truncate (two.Configuration.Length - 3) two.Configuration }
scenario "a short configuration is not completed from the last device's" (fun hc -> hc.Attach 1 (fresh two); hc.Attach 2 cut) (fun r _ ->
    seq {
        check "whole" [ 3, 7; 5, 7; 7, 7; 9, 7 ] (r.Hc.Endpoints 1)
        check "cut" [ 3, 7; 5, 7; 7, 7 ] (r.Hc.Endpoints 2)
    })

// ---------------------------------------------------------------------------
// Bulk-only storage beside HID interfaces, in either order.
// ---------------------------------------------------------------------------
let storageOn number input output = interfaceOf number 0 8 6 0x50 @ endpointOf input 2 64 @ endpointOf output 2 64
let bulkOut, bulkIn = 2, 17
/// Runs as the device takes a read command, before any of its data.
let mutable during : unit -> unit = ignore
/// The data stage of the next read, if it is not the usual one.
let mutable nextRead : Answer option = None
/// The same for the next status stage, from the usual wrapper.
let mutable nextStatus : (byte[] -> Answer) option = None
let statusAnswer usual =
    let now = nextStatus
    nextStatus <- None
    now |> Option.map (fun change -> change usual)
let serialNumber (s: Setup) =
    if s.Type = 0x80 && s.Request = 6 && s.Value >>> 8 = 3 then
        let all = if s.Value &&& 255 = 0 then hex "04 03 09 04" else Array.append (hex "fe 03") (Array.create 252 7uy)
        Some (Data (Array.truncate s.Length all))
    else None
let storageAnswer (wrapper: byte[]) =
    if wrapper.[15] <> 0x28uy then None
    else
        let now = nextRead
        nextRead <- None
        during ()
        now
/// The interfaces of the composite device under other numbers. Storage has the
/// highest endpoint, the lowest one, and a second protocol in an alternate setting.
let mixedWith leading (special: Setup -> Answer option) (storage: byte[] -> Answer option) =
    let hid =
        [ keyboardAt 4 0x83
          mouseAt 1 0x82
          interfaceOf 5 0 3 0 0 @ hidOf asus @ endpointOf 0x04 3 64 @ endpointOf 0x86 3 64
          reportAt 7 0x85 8 modul ]
    let disk = storageOn 2 0x88 0x01 @ interfaceOf 2 1 8 6 0x62 @ endpointOf 0x89 2 64 @ endpointOf 0x09 2 64
    let d =
        device (Array.append (Array.truncate 16 identity) [| 1uy; 1uy |])
            (configuration (if leading then disk :: hid else hid @ [ disk ])) [ 4, media; 1, media; 5, asus; 7, modul ]
    { d with Special = (fun s -> match special s with Some a -> Some a | None -> serialNumber s); Storage = storage; Status = statusAnswer }
let nothingSpecial (_: Setup) : Answer option = None
let mixed leading = mixedWith leading nothingSpecial storageAnswer

let drain (rx: RecvEndpoint) =
    let records = Host.channels.[int rx - 1].Records
    [ while records.Count > 0 do yield (records.Dequeue ()).[0] ]
let answers (r: Rig) = drain r.Msc.Results
/// Media generations the driver has announced, zero for none.
let changes (r: Rig) = drain r.Msc.Changes
let readAt (r: Rig) generation lba length =
    let handle = bufAlloc length
    for word in [ 2; generation; lba; 0; handle; 0; length; 0 ] do endpointTrySend r.Msc.Commands word |> ignore
    handle
let read r generation = readAt r generation 5 1024
let outcome r handle = answers r, Memory.read (int64 (bufAtK (bufH handle) 0 1024)) 1024
let fine = [ 0 ], blocks 5 1024
let opcodes (d: Device) = [ for w in d.Wrappers -> int w.[15] ]
let readiness = [ 0x00; 0x00; 0x25 ]
let armed (r: Rig) port = [ for d in [ kbd; mou; scr1; scr2 ] do if (r.Hc.Armed (r.Hc.SlotOf port) d).IsSome then yield d ]
let everything = [ kbd; mou; scr1; scr2 ]

for leading in [ true; false ] do
    let order = if leading then "storage before HID" else "HID before storage"
    let d = mixed leading
    scenario order (fun hc -> hc.Attach 1 d) (fun r _ ->
        seq {
            check "configured once, serial number last"
                [ "configuration", 1; "protocol", 4; "idle", 4; "protocol", 1; "report", 5; "report", 7; "string", 0; "string", 1 ] (requests d)
            check "all endpoints" [ bulkOut, 2; mou, 7; kbd, 7; scr2, 7; scr1, 7; bulkIn, 6 ] (r.Hc.Endpoints 1)
            check "context entries" bulkIn (r.Hc.ContextEntries 1)
            check "only asked if ready" readiness (opcodes d)
            check "announced" [ 1 ] (changes r)
            r.Expect "a mouse" [ Relative 1 ]
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            // Reports complete between the command and its data.
            during <- fun () ->
                during <- ignore
                r.Send 1 scr1 (asusTouch (asusFinger true 0 3478 0) (asusFinger false 0 0 0))
                r.Send 1 kbd (keys 0 [])
            let handle = read r 1
            yield ()
            check "read" fine (outcome r handle)
            r.Expect "input meanwhile"
                [ Touch (first, up, 1, 32767, 32767); Touch (first, move, 0, 32767, 0); Key (4, 0) ]
            // Around the bulk rings.
            for i in 1 .. 70 do
                let handle = read r 1
                r.Send 1 kbd (keys 0 (if i &&& 1 = 1 then [ 5 ] else []))
                yield ()
                check "read" fine (outcome r handle)
                r.Expect "key" [ Key (5, i &&& 1) ]
            readAt r 2 5 1024 |> ignore
            yield ()
            check "another generation" [ 1 ] (answers r)
            readAt r 1 999 1024 |> ignore
            yield ()
            check "past the end" [ 1 ] (answers r)
            check "neither reaches the device" (readiness @ List.replicate 71 0x28) (opcodes d)
            check "no change" [] (changes r)
        })

    scenario (order + ": a HID endpoint error stays its own") (fun hc -> hc.Attach 1 d) (fun r _ ->
        seq {
            r.Take () |> ignore
            changes r |> ignore
            let slot = r.Hc.SlotOf 1
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            for victim, address, code in [ kbd, 0x83, 4; mou, 0x82, 6; scr1, 0x86, 6; scr2, 0x85, 3 ] do
                let owns event =
                    match event with
                    | Key _ -> victim = kbd
                    | Button _ -> victim = mou
                    | Touch (device, _, _, _, _) -> victim = (if device = first then scr1 else scr2)
                    | _ -> false
                r.Hc.Complete slot victim code [||] |> ignore
                let handle = read r 1
                yield ()
                r.Expect "only its own holds end" (released first other |> List.filter owns)
                check "halt cleared" ("clear", address) (List.last (requests d))
                check "read" fine (outcome r handle)
                holdAll r 1 |> ignore
                yield ()
                r.Expect "works again" (held first other |> List.filter (fun e -> owns e || e = Move (0, 5)))
            // One that never works again is given up.
            for _ in 1 .. 4 do
                r.Hc.Complete slot mou 6 [||] |> ignore
                yield ()
            r.Expect "mouse gone" [ Button (0, 0); Relative 0 ]
            check "others armed" [ kbd; scr1; scr2 ] (armed r 1)
            let handle = read r 1
            yield ()
            check "read" fine (outcome r handle)
            check "same media" [] (changes r)
            check "same slot" slot (r.Hc.SlotOf 1)
            r.Hc.Detach 1
            yield ()
            r.Expect "the rest ends once" (released first other |> List.filter (fun e -> e <> Button (0, 0)))
            check "removed" [ 0 ] (changes r)
            check "quiet" true r.Quiet
            check "drivers closed" 0 actorsOpen
        })

    scenario (order + ": unplugged during a read, and back") (fun hc -> hc.Attach 1 (mixed leading)) (fun r _ ->
        seq {
            for generation in 1 .. 3 do
                check "announced" [ generation ] (changes r)
                r.Expect "a mouse" [ Relative 1 ]
                let first = holdAll r 1
                yield ()
                r.Expect "held" (held first other)
                during <- fun () ->
                    during <- ignore
                    r.Hc.Detach 1
                read r generation |> ignore
                yield ()
                check "failed once" [ 1 ] (answers r)
                check "removed once" [ 0 ] (changes r)
                r.Expect "released once" (released first other @ [ Relative 0 ])
                check "retired" -1 (r.Hc.SlotOf 1)
                check "drivers closed" 0 actorsOpen
                r.Hc.Attach 1 (mixed leading)
                yield ()
                read r generation |> ignore
                yield ()
                check "the old generation is no use" [ 1 ] (answers r)
                let handle = read r (generation + 1)
                yield ()
                check "read" fine (outcome r handle)
        })

    // One interface which cannot be set up. The serial number stalls endpoint 0.
    let screenAnswers answer = fun (s: Setup) -> if s.Type = 0x81 && s.Index = 5 then Some answer else None
    let noSerial (s: Setup) = if s.Type = 0x80 && s.Value >>> 8 = 3 then Some Stall else None
    for what, special, unavailable, hids, generation in
        [ "screen descriptor is malformed", screenAnswers (Data (Array.truncate 60 asus)), 0, [ kbd; mou; scr2 ], 1
          "screen never answers", screenAnswers Silent, 0, [ kbd; mou; scr2 ], 1
          "no bandwidth for a screen", nothingSpecial, 1 <<< scr1, [ kbd; mou; scr2 ], 1
          "no bandwidth for storage", nothingSpecial, 1 <<< bulkIn, everything, 0
          "no serial number", noSerial, 0, everything, 1 ] do
        scenario (order + ": " + what) (fun hc -> hc.Unavailable <- unavailable; hc.Attach 1 (mixedWith leading special storageAnswer)) (fun r _ ->
            seq {
                check "HID" hids (armed r 1)
                check "storage" [ generation ] (changes r)
                r.Take () |> ignore
                let handle = read r 1
                r.Send 1 kbd (keys 0 [ 4 ])
                yield ()
                if generation = 1 then check "read" fine (outcome r handle) else check "no read" [ 1 ] (answers r)
                r.Expect "key" [ Key (4, 1) ]
            })

scenario "a HID endpoint error waits for its turn, storage does not" (fun hc -> hc.Attach 1 (mixed false)) (fun r _ ->
    seq {
        r.Take () |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        r.Lane.Room <- 0
        r.Send 1 kbd (keys 0 [ 4; 6 ])
        r.Hc.Complete (r.Hc.SlotOf 1) scr1 4 [||] |> ignore
        let handle = read r 1
        yield ()
        check "read" fine (outcome r handle)
        r.Lane.Room <- 1000
        yield ()
        r.Expect "in order" [ Key (6, 1); Touch (first, cancel, 0, 0, 0); Touch (first, cancel, 1, 32767, 32767) ]
        check "all armed" everything (armed r 1)
    })

/// Bulk-Only Transport 5.3.4 on interface 2, endpoints 0x88 and 0x01, whatever
/// halted. Each endpoint gets the one command its state allows, and only the bulk
/// pair is configured again.
let recovery inHalted outHalted =
    let request kind number index = Requested { Type = kind; Request = number; Value = 0; Index = index; Length = 0 }
    let pair = (1 <<< bulkIn) ||| (1 <<< bulkOut)
    [ EndpointCommand ((if inHalted then 14 else 15), bulkIn)
      EndpointCommand ((if outHalted then 14 else 15), bulkOut)
      request 0x21 0xFF 2
      request 0x02 1 0x88
      request 0x02 1 0x01
      Configured (pair, pair ||| 1) ]
/// Without the commands that revive endpoint 0 after it stalls.
let steps (r: Rig) = [ for s in r.Hc.Steps do match s with EndpointCommand (_, 1) -> () | _ -> yield s ]
/// The usual status wrapper with some bits of one byte inverted.
let flipped at mask = fun (usual: byte[]) -> Data (Array.mapi (fun i b -> if i = at then b ^^^ mask else b) usual)

/// Runs as the device takes a control request.
let mutable duringRequest : Setup -> unit = ignore
let watched (s: Setup) : Answer option =
    duringRequest s
    None
/// What goes wrong, how, and whether bulk IN or bulk OUT halts.
let faults : (string * (Rig -> unit) * bool * bool) list =
    let data answer = fun (_: Rig) -> nextRead <- Some answer
    let status change = fun (_: Rig) -> nextStatus <- Some change
    [ "data stage stalls", data Stall, true, false
      "data stage breaks off", data (Broken 4), true, false
      "data stage is short, status good", data (Data (Array.zeroCreate 512)), false, false
      "status stage stalls", status (fun _ -> Stall), true, false
      "status stage breaks off", status (fun _ -> Broken 4), true, false
      // Every transfer succeeds from here on, except for the last.
      "status has a bad signature", status (flipped 0 1uy), false, false
      "status is of another command", status (flipped 4 1uy), false, false
      "status is a phase error", status (flipped 12 2uy), false, false
      "status has a residue", status (flipped 8 1uy), false, false
      "status is short", status (fun usual -> Data (Array.truncate 12 usual)), false, false
      "command stage stalls", (fun r -> r.Hc.Halt (r.Hc.SlotOf 1) bulkOut), false, true ]

for leading in [ true; false ] do
    let faulty = mixedWith leading watched storageAnswer
    scenario (sprintf "a failed read costs neither storage nor HID (storage first: %b)" leading) (fun hc -> hc.Attach 1 faulty) (fun r _ ->
        seq {
            r.Take () |> ignore
            changes r |> ignore
            let slot = r.Hc.SlotOf 1
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            let rings () = r.Hc.Ring slot bulkIn, r.Hc.Ring slot bulkOut
            let before = rings ()
            let pages = Memory.livePages ()
            // Often enough for the bulk rings to wrap, in either cycle state. An
            // even number of rounds takes the moving contact back to its start.
            let rounds = 8
            for round in 1 .. rounds do
                for i, (what, inject, inHalted, outHalted) in List.indexed faults do
                    // A held contact moves in the middle of the recovery.
                    let x = if (round * faults.Length + i) &&& 1 = 1 then 3478 else 0
                    duringRequest <- fun s ->
                        if s.Type = 0x21 && s.Request = 0xFF then
                            r.Send 1 scr1 (asusTouch (asusFinger true 0 x 0) (asusFinger true 1 3478 3478))
                    r.Hc.Steps.Clear ()
                    inject r
                    read r 1 |> ignore
                    yield ()
                    duringRequest <- ignore
                    check (what + ": failed once") [ 1 ] (answers r)
                    check (what + ": recovery") (recovery inHalted outHalted) (steps r)
                    r.Expect (what + ": the contact moved") [ Touch (first, move, 0, (if x = 0 then 0 else 32767), 0) ]
                    check (what + ": all armed") everything (armed r 1)
                    let handle = read r 1
                    yield ()
                    check (what + ": next read") fine (outcome r handle)
                    check (what + ": nothing more to recover") 6 (steps r).Length
            check "no invalid command" [] (List.ofSeq r.Hc.Invalid)
            check "same rings" before (rings ())
            // Every read has a buffer of one page, which the host never frees.
            check "no memory kept" (pages + 2 * rounds * faults.Length) (Memory.livePages ())
            check "same media" [] (changes r)
            check "same slot" slot (r.Hc.SlotOf 1)
            // The contacts were held all along and still end once.
            r.Hc.Detach 1
            yield ()
            r.Expect "released" (released first other @ [ Relative 0 ])
            check "quiet" true r.Quiet
        })

/// Refused once, at each step of the recovery from a stalled data stage. What
/// comes after the refusal must not happen.
let mutable refused : Setup -> bool = fun _ -> false
let refusingOnce (s: Setup) =
    if refused s then
        refused <- fun _ -> false
        Some Stall
    else None
for what, refuse, reached in
    [ "resetting bulk IN", (fun (hc: Controller) -> hc.Refuse.[14] <- 19), 1
      "stopping bulk OUT", (fun hc -> hc.Refuse.[15] <- 19), 2
      "the class reset", (fun _ -> refused <- fun s -> s.Type = 0x21 && s.Request = 0xFF), 3
      "clearing bulk IN", (fun _ -> refused <- fun s -> s.Type = 0x02 && s.Index = 0x88), 4
      "clearing bulk OUT", (fun _ -> refused <- fun s -> s.Type = 0x02 && s.Index = 0x01), 5
      "configuring the pair", (fun hc -> hc.Unavailable <- 1 <<< bulkIn), 6 ] do
    let d = mixedWith true refusingOnce storageAnswer
    scenario ("recovery fails at " + what + ": storage goes, HID stays") (fun hc -> hc.Attach 1 d) (fun r _ ->
        seq {
            r.Take () |> ignore
            changes r |> ignore
            let slot = r.Hc.SlotOf 1
            let first = holdAll r 1
            yield ()
            r.Expect "held" (held first other)
            r.Hc.Steps.Clear ()
            refuse r.Hc
            nextRead <- Some Stall
            read r 1 |> ignore
            yield ()
            check "failed once" [ 1 ] (answers r)
            check "removed" [ 0 ] (changes r)
            check "no step after the refusal" (List.truncate reached (recovery true false)) (steps r)
            check "no invalid command" [] (List.ofSeq r.Hc.Invalid)
            r.Expect "no input" []
            check "all armed" everything (armed r 1)
            check "same slot" slot (r.Hc.SlotOf 1)
            read r 1 |> ignore
            yield ()
            check "refused" [ 1 ] (answers r)
            check "without asking the device" (readiness @ [ 0x28 ]) (opcodes d)
            r.Send 1 scr1 (asusTouch (asusFinger true 0 3478 0) (asusFinger true 1 3478 3478))
            yield ()
            r.Expect "the contact still moves" [ Touch (first, move, 0, 32767, 0) ]
            // Only a reset of the port returns it, here after a HID error.
            r.Hc.Unavailable <- 0
            r.Hc.Complete slot kbd 4 [||] |> ignore
            yield ()
            check "new media" [ 2 ] (changes r)
            r.Take () |> ignore
            let handle = read r 2
            yield ()
            check "read" fine (outcome r handle)
        })

let speechless = mixedWith true (fun s -> if s.Type = 0x02 && s.Index = 0x88 then Some Silent else None) storageAnswer
scenario "recovery which is never answered resets the device" (fun hc -> hc.Attach 1 speechless) (fun r _ ->
    seq {
        r.Take () |> ignore
        changes r |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        nextStatus <- Some (flipped 0 1uy)
        read r 1 |> ignore
        yield ()
        check "failed once" [ 1 ] (answers r)
        check "new media" [ 0; 2 ] (changes r)
        r.Expect "bound again" (released first other @ [ Relative 0; Relative 1 ])
        let handle = read r 2
        yield ()
        check "read" fine (outcome r handle)
    })

let stubborn = mixedWith false (fun s -> if s.Type = 0x21 && s.Request = 0xFF then Some Stall else None) storageAnswer
scenario "storage which cannot recover goes alone" (fun hc -> hc.Attach 1 stubborn) (fun r _ ->
    seq {
        r.Take () |> ignore
        changes r |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        nextRead <- Some Stall
        read r 1 |> ignore
        yield ()
        check "failed once" [ 1 ] (answers r)
        check "removed" [ 0 ] (changes r)
        read r 1 |> ignore
        yield ()
        check "refused" [ 1 ] (answers r)
        check "without asking the device" (readiness @ [ 0x28 ]) (opcodes stubborn)
        r.Expect "no input" []
        // Without storage to spare, a HID error resets the port, which returns it.
        r.Hc.Complete (r.Hc.SlotOf 1) kbd 4 [||] |> ignore
        yield ()
        r.Expect "bound again" (released first other @ [ Relative 0; Relative 1 ])
        check "new media" [ 2 ] (changes r)
        let handle = read r 2
        yield ()
        check "read" fine (outcome r handle)
    })

let emptyReader = mixedWith true nothingSpecial (fun wrapper -> if wrapper.[15] = 0x25uy then Some Stall else None)
scenario "a card reader without a card does not disturb HID" (fun hc -> hc.Attach 1 emptyReader) (fun r _ ->
    seq {
        check "no media" [ 0 ] (changes r)
        r.Take () |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        check "asked once" readiness (opcodes emptyReader)
    })

scenario "storage which never answers still resets the device" (fun hc -> hc.Attach 1 (mixed true)) (fun r _ ->
    seq {
        r.Take () |> ignore
        changes r |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        nextRead <- Some Silent
        read r 1 |> ignore
        yield ()
        check "failed once" [ 1 ] (answers r)
        check "new media" [ 0; 2 ] (changes r)
        r.Expect "bound again" (released first other @ [ Relative 0; Relative 1 ])
        let handle = read r 2
        yield ()
        check "read" fine (outcome r handle)
    })

scenario "the same media after a controller reset" (fun hc -> hc.Attach 1 (mixed false)) (fun r control ->
    seq {
        r.Take () |> ignore
        changes r |> ignore
        let first = holdAll r 1
        yield ()
        r.Expect "held" (held first other)
        endpointTrySend control.Commands USB_CONTROLLER_RESET |> ignore
        yield ()
        r.Expect "bound again" (released first other @ [ Relative 0; Relative 1 ])
        let handle = read r 1
        yield ()
        check "read" fine (outcome r handle)
        check "same media" [] (changes r)
    })

/// A touchscreen beside two storage interfaces of the same geometry.
let twoDisks () =
    let d =
        device (Array.append (Array.truncate 16 identity) [| 1uy; 1uy |])
            (configuration [ storageOn 2 0x88 0x01; storageOn 6 0x87 0x02; reportAt 5 0x86 64 asus ]) [ 5, asus ]
    { d with Special = serialNumber; Storage = storageAnswer; Status = statusAnswer }
for what, change, pair, configured in
    [ "another storage interface", (fun (hc: Controller) (_: Device) -> hc.Unavailable <- 1 <<< bulkIn), [ 4, 2; scr1, 7; 15, 6 ], [ 1; 1 ]
      "another configuration value", (fun _ d -> d.Configuration.[5] <- 2uy), [ bulkOut, 2; scr1, 7; bulkIn, 6 ], [ 1; 2 ] ] do
    let d = twoDisks ()
    scenario (what + " after a controller reset is new media") (fun hc -> hc.Attach 1 d) (fun r control ->
        let touch () = r.Send 1 scr1 (asusTouch (asusFinger true 0 0 0) (asusFinger true 1 3478 3478))
        let contacts phase =
            let first = 32 + r.Hc.SlotOf 1
            [ Touch (first, phase, 0, 0, 0); Touch (first, phase, 1, 32767, 32767) ]
        seq {
            check "first storage interface" [ bulkOut, 2; scr1, 7; bulkIn, 6 ] (r.Hc.Endpoints 1)
            check "announced" [ 1 ] (changes r)
            touch ()
            let handle = read r 1
            yield ()
            r.Expect "held" (contacts down)
            check "read" fine (outcome r handle)
            change r.Hc d
            endpointTrySend control.Commands USB_CONTROLLER_RESET |> ignore
            yield ()
            r.Expect "cancelled once" (contacts cancel)
            check "endpoints now" pair (r.Hc.Endpoints 1)
            check "configured" configured [ for request, value in requests d do if request = "configuration" then yield value ]
            // Judged after the stale read, so that a driver which announces nothing is seen to serve it.
            let notices = changes r
            let asked = (opcodes d).Length
            read r 1 |> ignore
            yield ()
            check "a stale generation 1 read is refused and never reaches the device (answers, further commands)"
                ([ 1 ], []) (answers r, List.skip asked (opcodes d))
            check "removed, then new media" [ 0; 2 ] notices
            check "no notices from the stale read" [] (changes r)
            check "asked if ready again, nothing else" (readiness @ [ 0x28 ] @ readiness) (opcodes d)
            touch ()
            let handle = read r 2
            yield ()
            r.Expect "the screen is bound again" (contacts down)
            check "read" fine (outcome r handle)
            check "one more command" (readiness @ [ 0x28 ] @ readiness @ [ 0x28 ]) (opcodes d)
        })

let contested =
    device identity
        (configuration [ keyboardAt 0 0x83
                         interfaceOf 5 0 3 0 0 @ hidOf asus @ endpointOf 0x02 3 64 @ endpointOf 0x89 3 64
                         storageOn 1 0x83 0x04 // an endpoint of the keyboard
                         storageOn 6 0x81 0x02 // one the screen has, though unused
                         storageOn 0 0x81 0x06 // the keyboard's number
                         storageOn 2 0x85 0x04
                         mouseAt 4 0x85        // an endpoint of the storage
                         storageOn 3 0x87 0x06 ]) [ 5, asus ]
scenario "storage and HID never share an endpoint or a number" (fun hc -> hc.Attach 1 contested) (fun r _ ->
    seq {
        check "requests" [ "configuration", 1; "protocol", 0; "idle", 0; "report", 5 ] (requests contested)
        check "endpoints" [ kbd, 7; 8, 2; 11, 6; 19, 7 ] (r.Hc.Endpoints 1)
        check "announced" [ 1 ] (changes r)
    })

scenario "one storage per controller, HID on every device" (fun hc -> hc.Attach 1 (mixed true); hc.Attach 2 (mixed true)) (fun r _ ->
    seq {
        check "first" [ 1 ] (changes r)
        check "second has HID only" [ mou, 7; kbd, 7; scr2, 7; scr1, 7 ] (r.Hc.Endpoints 2)
        r.Take () |> ignore
        r.Hc.Detach 1
        yield ()
        check "removed" [ 0 ] (changes r)
        r.Send 2 kbd (keys 0 [ 4 ])
        yield ()
        r.Expect "key" [ Key (4, 1) ]
    })

// --- devices which are not HID, or not for this driver --------------------------
let storageAt number = storageOn number 0x81 0x02
let requestsOf d = requests d |> List.map fst |> List.distinct
let alone = { device identity (configuration [ storageAt 0 ]) [] with Storage = storageAnswer; Status = statusAnswer }
scenario "storage alone has its port reset" (fun hc -> hc.Attach 1 alone) (fun r _ ->
    seq {
        check "announced" [ 1 ] (changes r)
        nextRead <- Some Stall
        read r 1 |> ignore
        yield ()
        check "failed once" [ 1 ] (answers r)
        check "new media" [ 0; 2 ] (changes r)
        check "no recovery in place" [ "configuration" ] (requestsOf alone)
        check "asked again" (readiness @ [ 0x28 ] @ readiness) (opcodes alone)
        // The same for a bad status wrapper, although every transfer succeeded.
        nextStatus <- Some (flipped 0 1uy)
        read r 2 |> ignore
        yield ()
        check "failed once" [ 1 ] (answers r)
        check "new media" [ 0; 3 ] (changes r)
        check "no recovery in place" [ "configuration" ] (requestsOf alone)
        let handle = read r 3
        yield ()
        check "read" fine (outcome r handle)
    })
let unusableFirst = device identity (configuration [ reportAt 0 0x85 8 media; storageAt 2 ]) [ 0, media ]
scenario "an unusable HID interface does not hide storage" (fun hc -> hc.Attach 1 unusableFirst) (fun r _ ->
    seq { check "bulk endpoints" [ 3, 6; 4, 2 ] (r.Hc.Endpoints 1) })

let camera =
    device identity (configuration [ keyboardAt 0 0x83; interfaceOf 1 0 0x0E 1 0 @ endpointOf 0x81 3 16; storageOn 2 0x85 0x02 ]) []
let struct (_, noticeTx, noticeRx) = endpointCreate 16
scenarioWith 8 4 [| { Class = 0x0E; Subclass = 1; Protocol = -1; NoticePort = noticeTx } |]
    "a class driver takes the whole device" (fun hc -> hc.Attach 1 camera) (fun r _ ->
    seq {
        check "announced" true (endpointTryRecv noticeRx > 0)
        check "no HID requests" [ "configuration" ] (requestsOf camera)
        check "HID endpoint is not polled" None (r.Hc.Armed (r.Hc.SlotOf 1) kbd)
        check "no input" [] (r.Take ())
        check "storage is not asked" ([ 0 ], []) (changes r, opcodes camera)
    })

/// 045e:028e, interface 0 of the configuration in user/win/xinput/tests/usb.fsx.
let pad =
    device (hex "12 01 00 02 ff ff ff 40 5e 04 8e 02 14 01 01 02 03 01")
        (hex ("09 02 31 00 01 01 00 a0 fa 09 04 00 00 02 ff 5d 01 00 11 21 00 01 01 25 81 14 00 00 00 00 13 01 08 00 00 "
            + "07 05 81 03 20 00 04 07 05 01 03 20 00 08")) []
scenario "a gamepad beside a composite device" (fun hc -> hc.Attach 1 pad; hc.Attach 2 (fresh composite)) (fun r _ ->
    seq {
        r.Take () |> ignore
        let report = Array.concat [ hex "00 14 00 10"; Array.zeroCreate 16 ]
        r.Lane.Room <- 0
        r.Send 2 kbd (keys 0 [ 4 ])
        yield ()
        r.Send 1 3 report
        yield ()
        check "own channel, not held up by the keyboard" 1 r.Pads.Records.Count
        check "report frame" 1 ((r.Pads.Records.Dequeue ()).[0] >>> 28)
        r.Hc.Complete (r.Hc.SlotOf 1) 3 4 [||] |> ignore
        yield ()
        check "disconnect frame" 2 ((r.Pads.Records.Dequeue ()).[0] >>> 28)
        r.Lane.Room <- 1000
        yield ()
        r.Expect "keyboard" [ Key (4, 1) ]
    })

printfn "PASS: composite USB HID and storage, %d checks" checks
