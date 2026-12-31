#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/Input.protocol.fs"
#load "../lib/protocols/ButtonWire.fs"
#load "../drivers/input/acpi_buttons.fs"

open ButtonWire

let expect step input expected =
    let actual = step input
    if actual <> expected then
        failwithf "input (%d,%d): expected (%d,%d), got (%d,%d)"
            (tag input) (arg input) (tag expected) (arg expected) (tag actual) (arg actual)

let discover lid power hid =
    let step = expect (Actor.create ())
    step start subscribe
    step ack findLid
    step lid findPower
    step power findHid
    step hid logDevices
    step

let finishKey step code =
    step ack (keyUp code)
    step ack logKey
    step ack receive

// Leave one instance waiting for an initial _LID while another discovers
// no devices. A fixed button still works without a PNP0C0C namespace node.
let laptop = discover found found found
laptop ack evalLid
let other = discover missing missing missing
other ack receive
other (notify fixedPowerPath 0x80) (keyDown 0x0C30)
laptop (evaluated 0) (lidSwitch 1)
laptop ack (logInitial 0)
laptop ack receive
laptop (notify 0 0x86) (keyDown 0x0C6F)
finishKey other 0x0C30
finishKey laptop 0x0C6F

laptop (notify lidPath 0x80) evalLid
laptop (evaluated 1) (lidSwitch 0)
laptop ack logLid
laptop ack receive
laptop (notify lidPath 0x80) evalLid
laptop (evaluated -1) logLid
laptop ack receive
laptop (notify powerPath 0x80) (keyDown 0x0C30)
finishKey laptop 0x0C30
laptop (notify 0 0x87) (keyDown 0x0C70)
finishKey laptop 0x0C70

for idx, code in [16, 0x0CE2; 17, 0x0CE9; 18, 0x0CEA; 19, 0x0C6F; 20, 0x0C70] do
    laptop (notify hidPath 0xC0) evalHdem
    laptop (evaluated idx) (keyDown code)
    finishKey laptop code
for idx in [-1; 15; 21] do
    laptop (notify hidPath 0xC0) evalHdem
    laptop (evaluated idx) logUnmapped
    laptop ack receive
for event in [notify 0 0x80; notify powerPath 0xC0; notify hidPath 0x80; notify 0 0x186] do
    laptop event logIgnored
    laptop ack receive

let badLid = discover found missing missing
badLid ack evalLid
badLid (evaluated -1) (logInitial -1)
badLid ack receive
badLid disconnected stop
badLid start stop
let absent = expect (Actor.create ())
absent start subscribe
absent unavailable logUnavailable
absent ack stop
other (evaluated 16) stop
other (notify 0 0x86) stop
laptop disconnected stop
printfn "ACPI button transitions passed"
