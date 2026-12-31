module Actor

open UsbHidWire

let private contains report last k =
    let mutable found = false
    let mutable i = 2
    while not found && i < last do
        found <- usage report i = k
        i <- i + 1
    found

// Rollover/error, duplicate keys and modifiers in the key array do not
// replace the last complete report, including its modifier state.
let private valid report =
    let mutable ok = true
    let mutable i = 2
    while ok && i < 8 do
        let k = usage report i
        if k <> 0 then
            ok <- k > 3 && (k < 0xE0 || k > 0xE7) && not (contains report i k)
        i <- i + 1
    ok

let private difference a b =
    let mutable keys = 0L
    for i = 2 to 7 do
        let k = usage a i
        if k <> 0 && not (contains b 8 k) then keys <- keys ||| (int64 k <<< (8 * i))
    keys

let private signed report i = (usage report i ^^^ 128) - 128

// Project USB boot HID transitions onto the hardware-agnostic Input contract.
let toInputKeyEvent (code: int) (pressed: bool) : Input.Event =
    Input.Event.Key (code, if pressed then Input.KeyAction.Down else Input.KeyAction.Up)

let create () : (int64 -> int64) =
    let mutable previous = 0L
    let mutable pending = 0L
    fun word ->
        if word = presses then
            let keys = pending
            pending <- 0L
            keys
        elif usage word 1 = 1 && valid word then
            let mods = usage (previous ^^^ word) 0
            let released = difference previous word
            pending <- difference word previous
            previous <- word
            let flags = if pending = 0L then accepted else accepted ||| more
            released ||| (int64 mods <<< 8) ||| flags
        elif usage word 1 = 2 then
            motion (usage word 2 &&& 31) (signed word 3) (signed word 4) (signed word 5)
        else ignored
