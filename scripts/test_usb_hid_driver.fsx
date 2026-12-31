#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/Input.protocol.fs"
#load "../lib/protocols/UsbHidWire.fs"
#load "../drivers/input/usb_hid.fs"

open UsbHidWire

let expect actual expected =
    if actual <> expected then failwithf "expected %A, got %A" expected actual

let left = Actor.create ()
let right = Actor.create ()
let changes step report mods released pressed =
    let word = step (keyboard report)
    expect (word &&& accepted) accepted
    expect (usage word 1) mods
    let keys w = [ for i in 2 .. 7 do if usage w i <> 0 then yield usage w i ]
    expect (keys word) released
    let down = if word &&& more = 0L then [] else keys (step presses)
    expect down pressed

changes left 0x0706050400000002L 2 [] [4;5;6;7]
changes right 0x00040001L 1 [] [4]
// Rollover, duplicate usage, modifier in the array: none may clear Shift.
for report in [0x00010000L; 0x04040000L; 0x00E20000L] do
    expect (left (keyboard report)) ignored
changes left 0x0706050400000002L 0 [] []
changes left 0x0000000006040000L 2 [5;7] []
changes right 0L 1 [4] []
changes left 0x100F0E0D0C0B0001L 1 [4;6] [11;12;13;14;15;16]
changes left 0x1615141312110000L 1 [11;12;13;14;15;16] [17;18;19;20;21;22]
let pointer = Actor.create ()
let motionReport = pointer (mouse 0xFF7F80E5L)
expect (int motionReport &&& 31) 5
expect (delta motionReport 8) -128
expect (delta motionReport 24) 127
expect (delta motionReport 40) -1
expect (delta (pointer (mouse 0x00010100L)) 40) 0
printfn "USB boot HID driver transitions passed"
