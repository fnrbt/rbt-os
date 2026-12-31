#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/Net.protocol.fs"
#load "../lib/protocols/VnetWire.fs"
#load "../drivers/network/VnetActor.fs"

open VnetWire

let expect actor op v expected =
    let reply = actor (message op v)
    if operation reply <> op || body reply <> expected then
        failwithf "op %d input %x: expected %x, got %x" op v expected reply

let start modern =
    let actor = Actor.create ()
    expect actor configure (flag modern) (if modern then 0x0c0100010020L else 0x0a0000010020L)
    actor

let route modern msix =
    let actor = start modern
    expect actor negotiated (features (if modern then mac else 0) true) tryMsix
    expect actor msixResult (flag msix) (if msix then setupQueues else tryIntx)
    if not msix then expect actor intxResult 1L setupQueues
    actor

let ready modern msix =
    let actor = route modern msix
    expect actor queues (queueSizes 256 128) (if modern then 15L else 7L)
    actor

let running modern msix =
    let actor = ready modern msix
    expect actor driverStatus (if modern then 15L else 7L) 1500L
    expect actor registered 1L serve
    actor

for modern in [false; true] do
    for msix in [false; true] do
        let actor = running modern msix
        expect actor stopping 1L 3000L
        expect actor unregistered 1L restart
        expect actor unregistered 1L 0L

for invalid in [features status true; features mac false; features (mac ||| 1) true] do
    let actor = start true
    expect actor negotiated invalid 0L
    expect actor msixResult 1L 0L
let fallback = start false
expect fallback negotiated (features (mac ||| status) true) tryMsix
expect fallback msixResult 0L tryIntx
expect fallback intxResult 0L 0L
expect fallback queues (queueSizes 64 64) 0L
for sizes in [queueSizes 0 128; queueSizes 128 0; 0x100010001L] do
    expect (route true true) queues sizes 0L
for failure in [11L; 0x4fL; 0x8fL] do
    expect (ready true true) driverStatus failure 0L
let stuck = running true false
expect stuck stopping 0L 0L
expect stuck unregistered 1L 0L
let early = running true true
expect early unregistered 1L 0L
let timeout = running false false
expect timeout stopping 1L 3000L
expect timeout unregistered 0L 0L
expect timeout unregistered 1L 0L
printfn "vnet actor: OK"
