#load "../drivers/input/touchscreen.fs"
#load "../models/hid/Core/Bus.fs"
#load "../models/hid/Core/HidDesc.fs"
#load "../models/hid/Core/I2cHid.fs"
#load "../models/hid/Core/Gesture.fs"
#load "../models/hid/Core/Ptp.fs"

open FakeHid
module T = Touchscreen

let check message expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" message expected actual

// Array indexing throws, so every probe also checks descriptor bounds.
let probe maxBytes (raw: byte[]) = T.probe (fun i -> int raw.[i]) raw.Length maxBytes

let screen message maxBytes raw =
    match probe maxBytes raw with
    | T.Screen layout -> layout
    | other -> failwithf "%s: expected a screen, got %A" message other

let invalid message raw =
    match probe 256 raw with
    | T.Invalid -> ()
    | other -> failwithf "%s: expected Invalid, got %A" message other

let notScreen message raw =
    match probe 256 raw with
    | T.NotScreen -> ()
    | other -> failwithf "%s: expected NotScreen, got %A" message other

/// One device with a consumer that checks the lifecycle of every slot.
type Rig(layout: T.Layout) =
    let mutable bytes: byte[] = [||]
    let mutable now = 0L // ms, advanced only by Wait
    let events = ResizeArray<int * int>()
    let live = Array.create T.maxContacts false
    let emit code value =
        let phase, slot = T.phase code, T.slot code
        check "lifecycle" (phase <> T.down) live.[slot]
        check "phase" true (phase >= T.down && phase <= T.cancel)
        check "axis range" true (T.x value <= 32767 && T.y value <= 32767)
        live.[slot] <- phase = T.down || phase = T.move
        events.Add (code, value)
    let device = T.create layout (fun i -> int bytes.[i]) emit
    let take () =
        let result = [ for code, value in events -> T.phase code, T.slot code, T.x value, T.y value ]
        events.Clear()
        result
    member _.Wait (ms: int) = now <- now + int64 ms
    member _.Send report =
        bytes <- report
        let ok = T.report device report.Length now
        check "report emission bound" true (events.Count <= 2 * T.maxContacts)
        ok, take ()
    member _.Reset() =
        T.reset device
        check "reset emission bound" true (events.Count <= T.maxContacts)
        take ()

let quiet: (int * int * int * int) list = []
let accepted, ignored = (true, quiet), (false, quiet)

// ---------------------------------------------------------------------------
// Synthetic touch screens derived from captured/modelled TOUCHPAD descriptors:
// only the Application usage byte is changed from Touch Pad (05) to Touch
// Screen (04). They are not captures of touch screen hardware. HidDesc is an
// independent parser and packs the reports.
//   hybrid: models/hid/harness/gestures/hybrid.rdesc, one finger per report
//   wide:   PtpData.xps9360Rdesc (Linux HID selftests), five per report
// ---------------------------------------------------------------------------
let replace (before: string) (after: string) (text: string) =
    let at = text.IndexOf before
    if at < 0 then failwithf "fixture lacks %s" before
    text.Substring(0, at) + after + text.Substring(at + before.Length)

let retarget = replace "05 0d 09 05 a1 01" "05 0d 09 04 a1 01"
let hybridPad = System.IO.File.ReadAllText (__SOURCE_DIRECTORY__ + "/../models/hid/harness/gestures/hybrid.rdesc")
let widePad = PtpData.xps9360Rdesc
notScreen "unmodified hybrid touchpad" (HidDesc.ofHex hybridPad)
notScreen "unmodified XPS touchpad" (HidDesc.ofHex widePad)

let hybridDesc = HidDesc.parse (HidDesc.ofHex (retarget hybridPad))
let wideDesc = HidDesc.parse (HidDesc.ofHex (retarget widePad))
let hybridLayout = screen "hybrid" 10 hybridDesc.Raw
// The pad's vendor input reports are longer than its touch report.
let wideLongest = wideDesc.MaxWire ReportKind.Input
let wideLayout = screen "wide" wideLongest wideDesc.Raw
check "hybrid wire size" 10 hybridLayout.Bytes
check "wide wire size" 30 wideLayout.Bytes
check "wide longest input report" wideLongest wideLayout.InputBytes
check "wide vendor reports larger than the transport" T.Invalid (probe 30 wideDesc.Raw)
check "report larger than the transport" T.Invalid (probe 9 hybridDesc.Raw)

/// Contacts are id, tip, confidence, x, y; values are packed unclamped.
let build (desc: HidDescriptor) (scan: int) (count: int) contacts =
    let rb = ReportBuilder(desc, ReportKind.Input, 3)
    let fields = desc.FieldsOf(ReportKind.Input, 3)
    let fingers =
        fields
        |> List.filter (fun f -> Array.contains Usage.ContactId f.Usages)
        |> List.map (fun f -> f.LogicalCollection)
    let put usage collection (value: int) =
        let field, index =
            fields |> List.pick (fun f ->
                if f.LogicalCollection <> collection then None
                else
                    [ 0 .. f.Count - 1 ]
                    |> List.tryFind (fun i -> f.UsageAt i = usage)
                    |> Option.map (fun i -> f, i))
        rb.Set(field, index, int64 value)
    contacts |> List.iteri (fun i (id, tip, confidence, x, y) ->
        put Usage.ContactId fingers.[i] id
        put Usage.TipSwitch fingers.[i] tip
        put Usage.Confidence fingers.[i] confidence
        put Usage.X fingers.[i] x
        put Usage.Y fingers.[i] y)
    put Usage.ScanTime -1 scan
    put Usage.ContactCount -1 count
    rb.Bytes

let wide scan contacts = build wideDesc scan (List.length contacts) contacts
let hybrid = build hybridDesc
let on id x y = id, 1, 1, x, y
let off id x y = id, 0, 1, x, y
let palm id x y = id, 1, 0, x, y

// The packed contract, independent of its accessors.
let raw = ResizeArray<int * int>()
let mutable rawBytes = wide 1 [ on 0 608 340; on 1 608 340 ]
let rawDevice = T.create wideLayout (fun i -> int rawBytes.[i]) (fun code value -> raw.Add (code, value))
check "raw report" true (T.report rawDevice rawBytes.Length 0L)
check "raw events" [ 0x100, 0x40004000; 0x101, 0x40004000 ] (List.ofSeq raw)

// --- parallel frames, endpoints, identity and release -----------------------
let w = Rig wideLayout
check "two down at the endpoints" (true, [ T.down,0,0,0; T.down,1,32767,32767 ]) (w.Send (wide 1 [ on 4 0 0; on 2 1216 680 ]))
check "reordered, one moves" (true, [ T.move,1,16384,16384 ]) (w.Send (wide 2 [ on 2 608 340; on 4 0 0 ]))
check "stationary" accepted (w.Send (wide 3 [ on 4 0 0; on 2 608 340 ]))
check "explicit lift" (true, [ T.up,0,0,0 ]) (w.Send (wide 4 [ off 4 0 0; on 2 608 340 ]))
check "slot reuse" (true, [ T.down,0,8192,8192 ]) (w.Send (wide 5 [ on 2 608 340; on 5 304 170 ]))
check "omitted contact releases its slot first" (true, [ T.up,1,16384,16384; T.down,1,32767,0 ])
    (w.Send (wide 6 [ on 5 304 170; on 3 1216 0 ]))
check "empty frame" (true, [ T.up,0,8192,8192; T.up,1,32767,0 ]) (w.Send (wide 7 []))
check "lift of an unknown contact" accepted (w.Send (wide 8 [ off 5 304 170 ]))
check "out-of-range coordinates clamp" (true, [ T.down,0,32767,32767 ]) (w.Send (wide 9 [ on 1 1217 65535 ]))
check "zeroed lift keeps its position" (true, [ T.up,0,32767,32767 ]) (w.Send (wide 10 [ off 1 0 0 ]))
check "five down" 5 (w.Send (wide 11 [ for i in 0 .. 4 -> on i (i * 100) 0 ]) |> snd |> List.length)
check "reset" [ for i, x in List.indexed [ 0; 2695; 5389; 8084; 10779 ] -> T.cancel,i,x,0 ] (w.Reset())
check "reset is idempotent" quiet (w.Reset())

// --- confidence --------------------------------------------------------------
let c = Rig wideLayout
check "palm never touches down" accepted (c.Send (wide 1 [ palm 0 100 100 ]))
check "finger beside a palm" (true, [ T.down,0,16384,16384 ]) (c.Send (wide 2 [ palm 0 100 100; on 1 608 340 ]))
check "confidence lost" (true, [ T.cancel,0,16384,16384 ]) (c.Send (wide 3 [ palm 1 700 400 ]))
check "palm lifts" accepted (c.Send (wide 4 [ 1,0,0,700,400 ]))
check "new finger" (true, [ T.down,0,0,0 ]) (c.Send (wide 5 [ on 1 0 0 ]))
check "confidence revoked on the lift" (true, [ T.cancel,0,0,0 ]) (c.Send (wide 6 [ 1,0,0,0,0 ]))
check "stale contact cannot return after a palm" ignored (c.Send (wide 5 [ on 1 0 0 ]))

// --- unrelated, malformed and stale reports ----------------------------------
let s = Rig wideLayout
let landed = wide 100 [ on 1 0 0 ]
let touchDown = true, [ T.down,0,0,0 ]
let cancelled = false, [ T.cancel,0,0,0 ]
check "landing" touchDown (s.Send landed)
check "unrelated report ID" ignored (s.Send [| 2uy; 0uy; 0uy; 0uy |])
check "replay" ignored (s.Send landed)
check "same scan with other data" ignored (s.Send (wide 100 [ on 1 608 340 ]))
check "older scan" ignored (s.Send (wide 99 [ on 1 608 340 ]))
check "still tracking" (true, [ T.move,0,16384,0 ]) (s.Send (wide 180 [ on 1 608 0 ]))
check "return" (true, [ T.move,0,0,0 ]) (s.Send (wide 260 [ on 1 0 0 ]))
check "truncated" cancelled (s.Send (Array.truncate 29 (wide 340 [ on 1 0 0 ])))
check "replay cannot undo a cancel" ignored (s.Send (wide 260 [ on 1 0 0 ]))
check "resumes" touchDown (s.Send (wide 420 [ on 1 0 0 ]))
check "impossible count" cancelled (s.Send (build wideDesc 500 11 [ on 1 0 0 ]))
check "resumes again" touchDown (s.Send (wide 580 [ on 1 0 0 ]))
check "duplicate ID validates before emitting" cancelled (s.Send (wide 660 [ on 2 9 9; on 1 0 0; on 1 5 5 ]))
check "third landing" touchDown (s.Send (wide 740 [ on 1 0 0 ]))
check "count zero with a tip set" cancelled (s.Send (build wideDesc 820 0 [ on 1 0 0 ]))
check "fourth landing" touchDown (s.Send (wide 900 [ on 1 0 0 ]))
check "empty report" cancelled (s.Send [||])
check "fifth landing, padded transfer" touchDown (s.Send (Array.append (wide 980 [ on 1 0 0 ]) [| 255uy; 255uy |]))
check "cleared placeholder with a live ID" accepted (s.Send (wide 1060 [ off 1 0 0; on 1 0 0 ]))
check "lift" (true, [ T.up,0,0,0 ]) (s.Send (wide 1140 [ off 1 0 0 ]))
// Half of the 6553.6 ms cycle is 3276.8 ms.
check "stale contact cannot return after its lift" ignored (s.Send (wide 1100 [ on 1 0 0 ]))
s.Wait 3276
check "nor just before the clock is ambiguous" ignored (s.Send (wide 1100 [ on 1 0 0 ]))
s.Wait 1
check "idle clock may restart" touchDown (s.Send (wide 1100 [ on 1 0 0 ]))

let wrap = Rig wideLayout
check "before wrap" touchDown (wrap.Send (wide 65535 [ on 1 0 0 ]))
check "after wrap" (true, [ T.move,0,32767,0 ]) (wrap.Send (wide 0 [ on 1 1216 0 ]))
check "stale across wrap" ignored (wrap.Send (wide 65535 [ on 1 0 0 ]))
check "more than half a cycle ahead is behind" ignored (wrap.Send (wide 32769 [ on 1 0 0 ]))
check "half a cycle ahead" (true, [ T.move,0,0,0 ]) (wrap.Send (wide 32768 [ on 1 0 0 ]))
check "just behind" ignored (wrap.Send (wide 32767 [ on 1 1216 0 ]))
check "wraps again" (true, [ T.move,0,32767,0 ]) (wrap.Send (wide 0 [ on 1 1216 0 ]))

let stuck = Rig wideLayout
check "stuck clock lands" touchDown (stuck.Send (wide 7 [ on 1 0 0 ]))
stuck.Wait 3000
check "stuck clock looks like a replay" ignored (stuck.Send (wide 7 [ on 1 1216 0 ]))
stuck.Wait 277
check "a discarded replay does not extend the lockout" (true, [ T.move,0,32767,0 ]) (stuck.Send (wide 7 [ on 1 1216 0 ]))

// --- hybrid frames -----------------------------------------------------------
let h = Rig hybridLayout
let three = [ T.down,0,0,0; T.down,1,16384,16384; T.down,2,32767,32767 ]
let cancelThree = [ T.cancel,0,0,0; T.cancel,1,16384,16384; T.cancel,2,32767,32767 ]
let send3 scan =
    check "first part" accepted (h.Send (hybrid scan 3 [ on 1 0 0 ]))
    check "second part" accepted (h.Send (hybrid scan 0 [ on 6 608 340 ]))
    h.Send (hybrid scan 0 [ on 3 1216 680 ])
check "hybrid landing" (true, three) (send3 1)
check "trailing padding" ignored (h.Send (hybrid 1 0 []))
check "partial" accepted (h.Send (hybrid 2 3 [ on 1 608 340 ]))
check "unrelated mid-frame" ignored (h.Send [| 2uy; 1uy; 1uy; 1uy |])
check "stale mid-frame" ignored (h.Send (hybrid 1 3 [ on 1 1216 680 ]))
check "reordered continuation" accepted (h.Send (hybrid 2 0 [ on 3 1216 680 ]))
check "emits only on completion" (true, [ T.move,0,16384,16384 ]) (h.Send (hybrid 2 0 [ on 6 608 340 ]))
check "back" (true, [ T.move,0,0,0 ]) (send3 3)
check "partial to be interrupted" accepted (h.Send (hybrid 4 3 [ on 1 500 500 ]))
check "new frame interrupts" (true, cancelThree) (h.Send (hybrid 5 3 [ on 1 0 0 ]))
check "second part after interruption" accepted (h.Send (hybrid 5 0 [ on 6 608 340 ]))
check "only the new frame lands" (true, three) (h.Send (hybrid 5 0 [ on 3 1216 680 ]))
check "another partial" accepted (h.Send (hybrid 6 3 [ on 1 500 500 ]))
check "continuation of another scan" (false, cancelThree) (h.Send (hybrid 7 0 [ on 6 608 340 ]))
check "landing after orphan" (true, three) (send3 8)
check "partial before reset" accepted (h.Send (hybrid 9 3 [ on 1 500 500 ]))
check "reset drops the partial" cancelThree (h.Reset())
check "late continuation" ignored (h.Send (hybrid 9 0 [ on 6 608 340 ]))
check "landing after reset" (true, three) (send3 10)
check "partial before truncation" accepted (h.Send (hybrid 11 3 [ on 1 0 0 ]))
check "truncated continuation" (false, cancelThree) (h.Send [| 3uy; 0uy |])
check "landing after truncation" (true, three) (send3 12)
check "partial duplicate" accepted (h.Send (hybrid 13 2 [ on 1 0 0 ]))
check "duplicate across parts" (false, cancelThree) (h.Send (hybrid 13 0 [ on 1 0 0 ]))

let f = Rig hybridLayout
check "completed before wrap" touchDown (f.Send (hybrid 65534 1 [ on 1 0 0 ]))
check "partial after wrap" accepted (f.Send (hybrid 1 2 [ on 1 608 340 ]))
check "duplicate first part" ignored (f.Send (hybrid 1 2 [ on 1 608 340 ]))
check "between the completed and partial frames" ignored (f.Send (hybrid 0 1 [ on 1 1216 680 ]))
check "between them, before wrap" ignored (f.Send (hybrid 65535 2 [ on 1 1216 680 ]))
check "older continuation" ignored (f.Send (hybrid 0 0 [ on 2 0 0 ]))
check "partial survives replays" (true, [ T.move,0,16384,16384; T.down,1,32767,32767 ])
    (f.Send (hybrid 1 0 [ on 2 1216 680 ]))
check "partial before a long idle" accepted (f.Send (hybrid 2 2 [ on 1 0 0 ]))
f.Wait 3277
check "continuation after a long idle" (false, [ T.cancel,0,16384,16384; T.cancel,1,32767,32767 ])
    (f.Send (hybrid 2 0 [ on 2 0 0 ]))
check "rejected frame cannot be replayed" ignored (f.Send (hybrid 2 2 [ on 1 0 0 ]))
check "landing after the idle" touchDown (f.Send (hybrid 3 1 [ on 1 0 0 ]))
check "slow partial" accepted (f.Send (hybrid 4 2 [ on 1 0 0 ]))
f.Wait 3276
check "slow continuation" (true, [ T.down,1,0,0 ]) (f.Send (hybrid 4 0 [ on 2 0 0 ]))
f.Wait 1000000
check "silence does not end a contact" (true, [ T.up,1,0,0 ]) (f.Send (hybrid 4 1 [ on 1 0 0 ]))

let left, right = Rig hybridLayout, Rig hybridLayout
check "left partial" accepted (left.Send (hybrid 1 2 [ on 1 0 0 ]))
check "right is independent" (true, [ T.down,0,32767,32767 ]) (right.Send (hybrid 1 1 [ on 1 1216 680 ]))
check "left completes" (true, [ T.down,0,0,0; T.down,1,0,0 ]) (left.Send (hybrid 1 0 [ on 2 0 0 ]))
check "reset one device" [ T.cancel,0,32767,32767 ] (right.Reset())
check "other keeps its contacts" (true, [ T.up,1,0,0 ]) (left.Send (hybrid 2 1 [ on 1 0 0 ]))

// ---------------------------------------------------------------------------
// Hand-written unnumbered descriptor and literal packing: 16-bit contact IDs,
// nested collection, tip and center coordinates, unsigned X to 65535, signed Y,
// no confidence and no scan time.
// ---------------------------------------------------------------------------
let tipItem = "09 42 15 00 25 01 75 01 95 01 81 02 95 07 81 03 "
let idItem = "09 51 75 10 27 ff ff 00 00 95 01 81 02 "
let xItem = "05 01 a1 00 09 30 09 30 26 ff ff 75 10 95 02 81 02 "
let yItem = "16 00 80 26 ff 7f 09 31 09 31 81 02 c0 "
let finger = "05 0d 09 22 a1 02 " + tipItem + idItem + xItem + yItem + "c0 "
let countItem = "05 0d 09 54 15 00 25 0a 75 08 95 01 81 02 "
let head = "05 0d 09 04 a1 01 "
let plain = head + finger + finger + countItem + "c0"
let hex = HidDesc.ofHex
let plainLayout = screen "plain" 23 (hex plain)
check "plain wire size" 23 plainLayout.Bytes

let le value = [ byte value; byte (value >>> 8) ]
let part count contacts =
    let blank = List.replicate (11 * (2 - List.length contacts)) 0uy
    let pack (id, x, y) = [ 1uy ] @ le id @ le x @ le 0xDEAD @ le y @ le 0xBEEF
    Array.ofList (List.collect pack contacts @ blank @ [ byte count ])

let p = Rig plainLayout
check "wide IDs, unsigned X and signed Y" (true, [ T.down,0,0,0; T.down,1,32767,32767 ])
    (p.Send (part 2 [ 65535,0,-32768; 300,65535,32767 ]))
check "midpoints, not centers" (true, [ T.move,0,16384,16384; T.move,1,16384,16384 ])
    (p.Send (part 2 [ 65535,32768,0; 300,32768,0 ]))
check "no scan time, repeated report" accepted (p.Send (part 2 [ 65535,32768,0; 300,32768,0 ]))
check "empty unnumbered frame" (true, [ T.up,0,16384,16384; T.up,1,16384,16384 ]) (p.Send (part 0 []))

let ten first =
    [ for k in 0 .. 4 -> p.Send (part (if k = 0 then 10 else 0) [ first + 2 * k,0,-32768; first + 2 * k + 1,0,-32768 ]) ]
check "ten contacts over five reports"
    (List.replicate 4 accepted @ [ true, [ for i in 0 .. 9 -> T.down,i,0,0 ] ]) (ten 1000)
check "full turnover frees every slot first"
    (List.replicate 4 accepted @ [ true, [ for i in 0 .. 9 -> T.up,i,0,0 ] @ [ for i in 0 .. 9 -> T.down,i,0,0 ] ]) (ten 2000)
check "reset ten" [ for i in 0 .. 9 -> T.cancel,i,0,0 ] (p.Reset())
check "partial without a scan time" accepted (p.Send (part 3 [ 1,0,-32768; 2,0,-32768 ]))
p.Wait 3277
check "its continuation after a long idle" ignored (p.Send (part 0 [ 3,0,-32768 ]))
check "next frame without a scan time" (true, [ T.down,0,0,0 ]) (p.Send (part 1 [ 4,0,-32768 ]))

// Other scan clocks, appended to the same report.
let clocked item bytes =
    let rig = Rig (screen "clock" 256 (hex (replace countItem (countItem + item) plain)))
    let send (scan: int) x =
        rig.Send (Array.append (part 1 [ 1,x,-32768 ]) (Array.init bytes (fun i -> byte (scan >>> (8 * i)))))
    rig, send
let _, declared = clocked "09 56 26 ff 7f 75 10 95 01 81 02 " 2
check "before a declared wrap" touchDown (declared 32767 0)
check "after a declared wrap" (true, [ T.move,0,16384,0 ]) (declared 0 32768)
check "stale across a declared wrap" ignored (declared 32767 0)
let narrowRig, narrow = clocked "09 56 26 ff 00 75 08 95 01 81 02 " 1
check "narrow clock" touchDown (narrow 10 0)
narrowRig.Wait 12
check "narrow clock replay" ignored (narrow 9 32768)
narrowRig.Wait 1
check "narrow clock after half its cycle" (true, [ T.move,0,16384,0 ]) (narrow 9 32768)
let longRig, long = clocked "09 56 27 ff ff ff 7f 75 20 95 01 81 02 " 4
check "long clock" touchDown (long 100000 0)
check "long clock replay" ignored (long 5 32768)
longRig.Wait 3277
check "long clock may restart" (true, [ T.move,0,16384,0 ]) (long 5 32768)

// ---------------------------------------------------------------------------
// Real descriptor: ASUS 0486:0185, TestAsus_computers_0486_0185 in the Linux HID
// selftests. The input reports below are packed by hand, not captured.
// https://github.com/torvalds/linux/blob/master/tools/testing/selftests/hid/tests/test_multitouch.py
// Touch is report 1, a mouse 3 and a 63-byte vendor payload 5; the others hold
// only features. The second finger collection opens on the Generic Desktop page.
// ---------------------------------------------------------------------------
let asusBytes =
    hex ("05 0d 09 04 a1 01 85 01 09 22 a1 02 09 42 15 00 25 01 95 01 75 01 81 02 09 32 81 02 09 47 81 02 75 05 81 03 "
       + "09 30 26 ff 00 75 08 81 02 09 51 25 02 81 02 26 96 0d 05 01 75 10 55 0d 65 33 09 30 35 00 46 fd 1d 81 02 "
       + "09 31 46 60 11 81 02 c0 09 22 a1 02 05 0d 35 00 45 00 55 00 65 00 09 42 25 01 75 01 81 02 09 32 81 02 "
       + "09 47 81 02 75 05 81 03 09 30 26 ff 00 75 08 81 02 09 51 25 02 81 02 26 96 0d 05 01 75 10 55 0d 65 33 "
       + "09 30 46 fd 1d 81 02 09 31 46 60 11 81 02 c0 35 00 45 00 55 00 65 00 05 0d 09 54 75 08 25 02 81 02 "
       + "85 08 09 55 b1 02 c0 09 0e a1 01 85 07 09 22 a1 00 09 52 25 0a b1 02 c0 05 0c 09 01 a1 01 85 06 09 01 "
       + "26 ff 00 95 08 b1 02 c0 c0 05 01 09 02 a1 01 85 03 09 01 a1 00 05 09 19 01 29 02 25 01 75 01 95 02 81 02 "
       + "95 06 81 03 26 96 0d 05 01 75 10 95 01 55 0d 65 33 09 30 46 fd 1d 81 02 09 31 46 60 11 81 02 c0 c0 "
       + "06 ff 01 09 01 a1 01 26 ff 00 35 00 45 00 55 00 65 00 85 05 75 08 95 3f 09 00 81 02 c0")
let asusLayout = screen "ASUS" 64 asusBytes
check "ASUS touch report" (1, 2, 16) (asusLayout.ReportId, asusLayout.Fingers, asusLayout.Bytes)
check "ASUS longest input report, of another ID" 64 asusLayout.InputBytes
check "ASUS vendor report larger than the transport" T.Invalid (probe 63 asusBytes)

// Per finger: tip, in-range and confidence bits, pressure, ID, X, Y. Then the count.
let asus = Rig asusLayout
let asusTouch pressure1 pressure2 =
    hex ($"01 07 {pressure1} 01 00 00 96 0d " + $"07 {pressure2} 02 cb 06 00 00 02")
check "ASUS two contacts" (true, [ T.down,0,0,32767; T.down,1,16384,0 ]) (asus.Send (asusTouch "55" "aa"))
check "ASUS mouse interleaved" ignored (asus.Send (hex "03 01 cb 06 cb 06"))
check "ASUS vendor report is one report" ignored
    (asus.Send (Array.concat [ [| 5uy |]; Array.zeroCreate 15; asusTouch "55" "aa"; Array.zeroCreate 32 ]))
check "ASUS pressure is not reported" accepted (asus.Send (asusTouch "01" "ff"))
check "ASUS confidence lost" (true, [ T.cancel,1,16384,0 ])
    (asus.Send (hex "01 07 55 01 00 00 96 0d 03 aa 02 cb 06 00 00 02"))
check "ASUS lift" (true, [ T.up,0,0,32767 ]) (asus.Send (hex "01 04 00 01 00 00 00 00 00 00 00 00 00 00 00 01"))

// ---------------------------------------------------------------------------
// Real descriptor: TRS-Star 238f:0001, TestTrs_star_238f_0001 in the Linux HID
// selftests. The input reports below are packed by hand, not captured.
// https://github.com/torvalds/linux/blob/master/tools/testing/selftests/hid/tests/test_multitouch.py
// The only finger holds the contact count, and its maximum as another input.
// ---------------------------------------------------------------------------
let starLayout =
    screen "star" 7
        (hex ("05 0d 09 04 a1 01 85 01 09 22 a1 00 09 42 15 00 25 01 75 01 95 01 81 02 09 32 95 01 81 03 09 37 95 01 81 03 "
            + "95 01 81 03 15 00 25 0f 75 04 09 51 95 01 81 02 09 54 95 01 81 02 09 55 95 01 81 02 05 01 26 ff 03 15 00 "
            + "75 10 65 00 09 30 95 01 81 02 09 31 81 02 c0 05 0d 09 0e 85 02 09 23 a1 02 15 00 25 0a 09 52 75 08 95 01 "
            + "b1 02 09 53 95 01 b1 02 09 55 95 01 b1 02 c0 c0"))
check "star touch report" (1, 1, 7) (starLayout.ReportId, starLayout.Fingers, starLayout.Bytes)
// Tip and ID nibbles, count and maximum nibbles, then X and Y.
let star = Rig starLayout
let starTouch id count maximum x y =
    star.Send (Array.ofList ([ 1uy; byte (1 ||| (id <<< 4)); byte (count ||| (maximum <<< 4)) ] @ le x @ le y))
check "star landing" (true, [ T.down,0,0,32767 ]) (starTouch 1 1 10 0 1023)
check "star omission lifts" (true, [ T.up,0,0,32767; T.down,0,32767,16400 ]) (starTouch 2 1 10 1023 512)
check "star first of two" accepted (starTouch 2 2 10 1023 512)
check "star continuation completes the frame" (true, [ T.down,1,0,0 ]) (starTouch 5 0 10 0 0)
check "star maximum is not the count" (true, [ T.up,0,32767,16400 ]) (starTouch 5 1 2 0 0)

// ---------------------------------------------------------------------------
// Real descriptor: Data Modul 7374:1232 and 7374:1252, TestData_modul_7374_1232
// and TestData_modul_7374_1252 in the Linux HID selftests. The input reports
// below are packed by hand, not captured.
// https://github.com/torvalds/linux/blob/master/tools/testing/selftests/hid/tests/test_multitouch.py
// Serial: one finger per report and no contact count. The first byte after the
// report ID holds tip, in range, data valid (not confidence) and a 5-bit ID.
// ---------------------------------------------------------------------------
let modulFeature = "05 0d 75 08 85 02 09 55 25 10 b1 02 c0 c0"
let modulText =
    "05 0d 09 04 a1 01 85 01 09 22 a1 00 09 42 15 00 25 01 75 01 95 01 81 02 09 32 81 02 09 37 81 02 "
    + "25 1f 75 05 09 51 81 02 05 01 55 0e 65 11 35 00 75 10 46 d0 07 26 ff 0f 09 30 81 02 46 40 06 09 31 81 02 "
    + modulFeature
let modulLayout = screen "Data Modul" 6 (hex modulText)
check "Data Modul touch report" (1, 1, 6, 6)
    (modulLayout.ReportId, modulLayout.Fingers, modulLayout.Bytes, modulLayout.InputBytes)

let modulTouch id tip x y = Array.ofList ([ 1uy; byte (tip ||| 6 ||| (id <<< 3)) ] @ le x @ le y)
let modul = Rig modulLayout
check "serial landing at the endpoints" (true, [ T.down,0,0,32767 ]) (modul.Send (hex "01 1f 00 00 ff 0f"))
check "second ID leaves the first down" (true, [ T.down,1,8002,16388 ]) (modul.Send (modulTouch 9 1 1000 2048))
check "serial move" (true, [ T.move,0,8,8194 ]) (modul.Send (modulTouch 3 1 1 1024))
check "serial unchanged" accepted (modul.Send (modulTouch 9 1 1000 2048))
check "data valid is not confidence" accepted (modul.Send (hex "01 1b 01 00 00 04"))
check "serial unrelated report" ignored (modul.Send (hex "02 10 00 00 00 00"))
check "serial lift of an unknown ID" accepted (modul.Send (modulTouch 20 0 0 0))
check "serial lift keeps its position" (true, [ T.up,0,8,8194 ]) (modul.Send (modulTouch 3 0 0 0))
check "serial lift repeated" accepted (modul.Send (modulTouch 3 0 0 0))
check "serial ID and slot reuse" (true, [ T.down,0,32767,0 ]) (modul.Send (modulTouch 3 1 4095 0))
check "serial truncation cancels every contact" (false, [ T.cancel,0,32767,0; T.cancel,1,8002,16388 ])
    (modul.Send (Array.truncate 5 (modulTouch 3 1 0 0)))
check "serial cancels only once" quiet (modul.Reset())

for i in 0 .. 9 do
    check "serial fills the slots" (true, [ T.down,i,0,0 ]) (modul.Send (modulTouch (10 + i) 1 0 0))
check "eleventh contact is not tracked" accepted (modul.Send (modulTouch 31 1 4095 4095))
check "nor does its lift matter" accepted (modul.Send (modulTouch 31 0 4095 4095))
check "tracked contacts are undisturbed" (true, [ T.move,9,32767,0 ]) (modul.Send (modulTouch 19 1 4095 0))
check "one slot freed" (true, [ T.up,4,0,0 ]) (modul.Send (modulTouch 14 0 0 0))
check "and taken" (true, [ T.down,4,0,0 ]) (modul.Send (modulTouch 31 1 0 0))
check "serial reset" [ for i in 0 .. 9 -> T.cancel,i,(if i = 9 then 32767 else 0),0 ] (modul.Reset())

// Synthetic derivative of the above, not a real device: data valid becomes
// confidence, and a 16-bit scan time replaces the feature report.
let timedLayout =
    modulText
    |> replace "09 37 " "09 47 "
    |> replace modulFeature "c0 05 0d 09 56 27 ff ff 00 00 75 10 81 02 c0"
    |> hex
    |> screen "timed serial" 8
let touching, lifted, palmDown, palmUp = 7, 6, 3, 2
let timedTouch scan id flags x = Array.ofList ([ 1uy; byte (flags ||| (id <<< 3)) ] @ le x @ le 0 @ le scan)
let timed = Rig timedLayout
check "timed landing" touchDown (timed.Send (timedTouch 10 1 touching 0))
check "another ID at the same scan" (true, [ T.down,1,32767,0 ]) (timed.Send (timedTouch 10 2 touching 4095))
check "same ID at the same scan" ignored (timed.Send (timedTouch 10 1 touching 4095))
check "older scan of a new ID" ignored (timed.Send (timedTouch 9 3 touching 0))
check "timed lift" (true, [ T.up,0,0,0 ]) (timed.Send (timedTouch 11 1 lifted 0))
check "no return at the scan of the lift" ignored (timed.Send (timedTouch 11 1 touching 0))
check "replayed lift" ignored (timed.Send (timedTouch 11 1 lifted 0))
check "other ID at the scan of the lift" (true, [ T.move,1,0,0 ]) (timed.Send (timedTouch 11 2 touching 0))
check "repeated scan still releases" (true, [ T.up,1,0,0 ]) (timed.Send (timedTouch 11 2 lifted 0))
check "timed reuse" touchDown (timed.Send (timedTouch 12 1 touching 0))
check "timed second reuse" (true, [ T.down,1,0,0 ]) (timed.Send (timedTouch 12 2 touching 0))
check "serial confidence lost" (true, [ T.cancel,1,0,0 ]) (timed.Send (timedTouch 13 2 palmDown 0))
check "other contact outlives the palm" accepted (timed.Send (timedTouch 13 1 touching 0))
check "serial palm never lands" accepted (timed.Send (timedTouch 14 5 palmDown 0))
check "serial palm never taps" accepted (timed.Send (timedTouch 15 5 palmUp 0))
check "last report before the reset" (true, [ T.move,0,32767,0 ]) (timed.Send (timedTouch 16 1 touching 4095))
check "timed reset" [ T.cancel,0,32767,0 ] (timed.Reset())
check "replay cannot undo the reset" ignored (timed.Send (timedTouch 16 1 touching 4095))
// All ten contacts replaced at one scan time.
for i in 0 .. 9 do
    check "timed ten land" (true, [ T.down,i,0,0 ]) (timed.Send (timedTouch 17 i touching 0))
for i in 0 .. 9 do
    check "timed ten lift" (true, [ T.up,i,0,0 ]) (timed.Send (timedTouch 18 i lifted 0))
for i in 0 .. 9 do
    check "their successors land" (true, [ T.down,i,0,0 ]) (timed.Send (timedTouch 18 (10 + i) touching 0))
check "past the ID table" ignored (timed.Send (timedTouch 18 31 touching 0))
check "next scan" (true, [ T.move,0,32767,0 ]) (timed.Send (timedTouch 19 10 touching 4095))

let timedWrap = Rig timedLayout
check "serial before wrap" touchDown (timedWrap.Send (timedTouch 65535 1 touching 0))
check "serial after wrap" (true, [ T.down,1,0,0 ]) (timedWrap.Send (timedTouch 0 2 touching 0))
check "serial stale across wrap" ignored (timedWrap.Send (timedTouch 65535 1 touching 4095))
timedWrap.Wait 3276
check "serial stale before the clock is ambiguous" ignored (timedWrap.Send (timedTouch 65535 1 touching 4095))
timedWrap.Wait 1
check "serial idle restart" (true, [ T.move,0,32767,0 ]) (timedWrap.Send (timedTouch 65535 1 touching 4095))

// A reset closes the current scan time, even to an ID not yet seen at it.
let closed = Rig timedLayout
check "first of two" touchDown (closed.Send (timedTouch 20 1 touching 0))
check "second of two" (true, [ T.down,1,0,0 ]) (closed.Send (timedTouch 20 2 touching 0))
check "only the first at the next scan" accepted (closed.Send (timedTouch 21 1 touching 0))
check "reset both" [ T.cancel,0,0,0; T.cancel,1,0,0 ] (closed.Reset())
check "late report of the second" ignored (closed.Send (timedTouch 21 2 touching 0))
check "unseen ID after the reset" ignored (closed.Send (timedTouch 21 3 touching 0))
check "newer scan reopens" touchDown (closed.Send (timedTouch 22 2 touching 0))
check "and may be shared" (true, [ T.down,1,0,0 ]) (closed.Send (timedTouch 22 3 touching 0))
check "timed truncation" (false, [ T.cancel,0,0,0; T.cancel,1,0,0 ])
    (closed.Send (Array.truncate 7 (timedTouch 23 2 touching 0)))
check "unseen ID after the truncation" ignored (closed.Send (timedTouch 22 4 touching 0))
closed.Wait 3276
check "still closed before the clock is ambiguous" ignored (closed.Send (timedTouch 22 4 touching 0))
closed.Wait 1
check "idle restart reopens" touchDown (closed.Send (timedTouch 22 4 touching 0))
check "and may be shared again" (true, [ T.down,1,0,0 ]) (closed.Send (timedTouch 22 5 touching 0))

// --- accepted descriptor forms ------------------------------------------------
let accept message bytes text = check message bytes (screen message 256 (hex text)).Bytes
accept "ten fingers" 111 (head + String.replicate 10 finger + countItem + "c0")
accept "long item" 23 ("fe 02 10 aa bb " + plain)
accept "push and pop" 23 (replace head (head + "a4 75 20 95 20 b4 ") plain)
accept "feature items" 23 (replace countItem (countItem + "09 55 b1 02 06 00 ff 09 c5 96 00 01 b1 02 ") plain)
accept "finger with only features" 23 (replace head (head + "09 22 a1 02 09 55 75 08 95 01 b1 02 c0 ") plain)
accept "usage range" 8
    (head + "09 22 a1 02 " + tipItem + idItem + "05 01 19 30 29 31 26 ff 0f 75 10 95 02 81 02 c0 " + countItem + "c0")
accept "count and scan time inside the finger" 14
    (head + "09 22 a1 02 " + tipItem + idItem + xItem + yItem + countItem + "09 56 26 ff 7f 75 10 81 02 c0 c0")
let mouse = "05 01 09 02 a1 01 09 01 a1 00 09 30 09 31 15 81 25 7f 75 08 95 02 81 06 c0 c0 "
let numbered = replace head (head + "85 07 ") plain
accept "other numbered application" 24 (numbered + " " + replace "a1 01 " "a1 01 85 08 " mouse)

// --- other devices and malformed descriptors ------------------------------------
notScreen "mouse" (hex mouse)
// Real descriptor: QEMU's absolute tablet, qemu_tablet_hid_report_descriptor.
// It must fall through to the tablet path.
// https://github.com/qemu/qemu/blob/master/hw/usb/dev-hid.c
notScreen "QEMU absolute tablet"
    (hex ("05 01 09 02 a1 01 09 01 a1 00 05 09 19 01 29 05 15 00 25 01 95 05 75 01 81 02 95 01 75 03 81 01 "
        + "05 01 09 30 09 31 15 00 26 ff 7f 35 00 46 ff 7f 75 10 95 02 81 02 "
        + "05 01 09 38 15 81 25 7f 35 00 45 00 75 08 95 01 81 06 c0 c0"))
notScreen "pen" (hex (replace head "05 0d 09 02 a1 01 " plain))
notScreen "pad" (hex (replace head "05 0d 09 05 a1 01 " plain))
notScreen "keyboard" (hex "05 01 09 06 a1 01 05 07 19 e0 29 e7 15 00 25 01 75 01 95 08 81 02 95 06 75 08 25 65 19 00 29 65 81 00 c0")
notScreen "touch usage on a physical collection" (hex "05 0d 09 04 a1 00 c0")

let plainBytes = hex plain
for n in 0 .. plainBytes.Length - 1 do invalid $"descriptor cut at {n}" (Array.truncate n plainBytes)
let broken message before after = invalid message (hex (replace before after plain))
invalid "extra end collection" (hex (plain + " c0"))
invalid "pop without push" (hex ("b4 " + plain))
invalid "unbounded push" (hex (String.replicate 9 "a4 " + plain))
invalid "long item past the end" (hex (plain + " fe 05 10 00"))
invalid "eleven fingers" (hex (head + String.replicate 11 finger + countItem + "c0"))
invalid "no fingers" (hex (head + countItem + "c0"))
invalid "unnumbered touch among numbered reports" (hex (plain + " " + replace "a1 01 " "a1 01 85 08 " mouse))
invalid "unnumbered mouse before numbered touch" (hex (mouse + numbered))
broken "report ID zero" head (head + "85 00 ")
broken "fingers in different reports" (finger + finger) ("85 01 " + finger + "85 02 " + finger)
broken "nested fingers" idItem ("09 22 a1 02 " + idItem + "c0 ")
broken "missing count" countItem ""
broken "duplicate count" countItem (countItem + countItem)
broken "missing contact ID" idItem ""
broken "missing tip" tipItem ""
broken "missing X" "09 30 09 30 " "09 32 09 32 "
broken "relative X" "75 10 95 02 81 02 " "75 10 95 02 81 06 "
broken "array X" "75 10 95 02 81 02 " "75 10 95 02 81 00 "
broken "empty X range" "26 ff ff " "25 00 "
broken "inverted Y range" "26 ff 7f " "26 00 80 "
broken "contact ID wider than 32 bits" "09 51 75 10 " "09 51 75 21 "
broken "zero-size contact ID" "09 51 75 10 " "09 51 75 00 "
broken "huge report count" "95 07 81 03 " "97 ff ff ff ff 81 03 "
broken "touch fields beyond the transport" "95 07 81 03 " "96 ff ff 81 03 "
broken "alternate usages" "09 51 " "a9 01 09 51 a9 00 "
broken "too many usages" "09 51 " (String.replicate 65 "09 51 ")

// Repeatable arbitrary input: no out-of-bounds read, unbounded layout or
// broken slot lifecycle (all checked by the helpers above).
let random = System.Random 1
for _ in 1 .. 5000 do
    let bytes = Array.copy plainBytes
    for _ in 0 .. random.Next 4 do bytes.[random.Next bytes.Length] <- byte (random.Next 256)
    match probe 64 bytes with
    | T.Screen layout -> check "bounded layout" true (layout.Bytes > 0 && layout.Bytes <= 64)
    | _ -> ()
// The clock wraps several times, with replays of the last two scans and idle gaps.
let noisy = Rig hybridLayout
let mutable clock = 0
let mutable frames, downs = 0, 0
for _ in 1 .. 20000 do
    let contact = random.Next 8, random.Next 2, random.Next 2, random.Next 65536, random.Next 65536
    if random.Next 2 = 0 then
        clock <- clock + 80
        noisy.Wait 8
    if random.Next 1000 = 0 then noisy.Wait 5000
    let scan = (clock - 80 * max 0 (random.Next 5 - 2)) &&& 65535
    let bytes = hybrid scan (random.Next 4) [ contact ]
    let ok, events = noisy.Send (if random.Next 50 = 0 then Array.truncate (random.Next 10) bytes else bytes)
    if ok then frames <- frames + 1
    downs <- downs + (events |> List.filter (fun (phase, _, _, _) -> phase = T.down) |> List.length)
check "random input is mostly live" true (frames > 1000 && downs > 100)
noisy.Reset() |> ignore
check "nothing survives a reset" quiet (noisy.Reset())

printfn "PASS: touchscreen"
