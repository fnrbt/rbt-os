#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/Input.protocol.fs"
#load "../lib/protocols/Ps2Wire.fs"
#load "../drivers/input/ps2.fs"

open Ps2Wire

let expect actual expected =
    if actual <> expected then failwithf "expected %A, got %A" expected actual

let probe translated limit =
    let step = Actor.create ()
    expect (step (start translated limit)) testController
    expect (step (result 1)) resetKeyboard
    expect (step (result 1)) configure
    expect (step (result 1)) (if limit = -1 then ready -1 else resetMouse)
    step

let raw = probe false -1
let xlat = probe true -1
let feed step bytes expected =
    let keys = bytes |> List.map (keyByte >> step) |> List.filter ((<>) idle)
    expect keys expected

feed raw [0xE0; 0x14; 0xE0; 0xF0] [key 0xE4 1]
feed xlat [0x1E; 0x9E; 0xE0; 0x48] [key 4 1; key 4 0; key 0x52 1]
feed raw [0x14; 0x83; 0xF0; 0x83] [key 0xE4 0; key 0x40 1; key 0x40 0]
feed raw [0xE1; 0x14; 0x77; 0xE1; 0xF0; 0x14; 0xF0; 0x77] [key 0x48 1; key 0x48 0]
feed xlat [0xE1; 0x1D; 0x45; 0xE1; 0x9D; 0xC5; 0xE0] [key 0x48 1; key 0x48 0]
expect (xlat keyLost) idle
feed xlat [0x1D] [key 0xE0 1]
feed raw [0xE0; 0xF0] []
expect (raw suspend) quiesce
expect (raw resume) testController
expect (raw (result 1)) resetKeyboard
expect (raw (result 1)) configure
expect (raw (result 1)) (ready -1)
feed raw [0x14] [key 0xE0 1]

let mouse = probe true 4
for value, action in [1, identifyWheel; 3, identifyExplorer; 4, enableTilt; 1, restoreRate; 1, enableMouse; 1, ready 4] do
    expect (mouse (result value)) action
let packet step bytes expected =
    let events = bytes |> List.map (mouseByte >> step) |> List.filter ((<>) idle)
    expect events [expected]
packet mouse [0; 0x39; 255; 0; 0x1F] (pointer -1 256 1 false 9)
packet mouse [0x09; 0; 0; 0x42] (pointer 0 0 -2 true 9)
expect (mouse (mouseByte 8)) idle
expect (mouse mouseLost) idle
packet mouse [0xC8; 20; 10; 0] (pointer 0 0 0 false 0)
let basic = probe true 0
expect (basic (result 1)) enableMouse
expect (basic (result 1)) (ready 0)
packet basic [8; 17; 4] (pointer 17 -4 0 false 0)
let wheel = probe true 3
for value, action in [1, identifyWheel; 3, restoreRate; 1, enableMouse; 1, ready 3] do
    expect (wheel (result value)) action
packet wheel [8; 0; 0; 255] (pointer 0 0 1 false 0)
let bad = probe true 3
expect (bad (result 1)) identifyWheel
expect (bad (result 4)) disableMouse
expect (bad (result 0)) (ready -1)
feed bad [0x1E] [key 4 1]
printfn "PS/2 driver transitions passed"
