#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/AudioControl.protocol.fs"
#load "../lib/protocols/HdaWire.fs"
#load "../drivers/audio/HdaActor.fs"

open HdaWire

let check name ok = if not ok then failwith name
let probe () =
    let driver = Actor.create ()
    fun op request ->
        let reply = driver (message op request)
        check "reply tag" (operation reply = op)
        body reply

let call = probe ()
let add nid kind digital dev conn =
    check "widget refused" (call widget (descriptor nid kind digital dev conn) = 1L)
add 2 0 0 0 0
add 3 0 0 0 0
add 4 0 1 0 0
add 5 1 0 0 0
add 6 2 0 0 0
add 7 3 0 0 0
add 8 1 1 0 0
add 9 4 1 1 2
add 10 4 0 1 1
add 11 4 0 0 0
add 12 4 0 1 2
add 13 4 0 1 2
add 14 4 0 2 0
add 15 4 0 8 0
add 16 4 0 10 3
add 17 4 0 10 1
add 18 4 1 10 2
add 63 4 0 10 2
check "no routes before inventory" (call playback (outputs 12 2L) = 0L)
check "connected analog pins, first speaker, fixed mic before jack and line" (call pins 0L = pinSet 12 14 63 16 15)
check "late widget cannot replace endpoint" (call widget (descriptor 1 4 0 1 2) = 0L)
check "nonselected pin" (call playback (outputs 13 2L) = 0L)
check "skip unknown, digital and input converters" (call playback (outputs 12 (31L ||| (4L <<< 6) ||| (5L <<< 12) ||| (2L <<< 42))) = 2L)
check "first viable DAC survives later batches" (call playback (outputs 12 3L) = 2L)
check "shared converter allowed" (call playback (outputs 14 2L) = 2L)
check "dedicated converter preferred across batches" (call playback (outputs 14 (2L ||| (3L <<< 6))) = 3L)
check "wrong source class" (call capture (path 12 5 6 4) = 0L)
check "digital ADC rejected" (call capture (path 63 8 6 4) = 0L)
check "direct ADC" (call capture (path 63 5 0 0) = prefer)
check "selector preferred" (call capture (path 63 5 7 256) = prefer)
check "ties stable" (call capture (path 63 5 7 1) = 0L)
check "oversized mixer" (call capture (path 63 5 6 17) = 0L)
check "mixer preferred" (call capture (path 63 5 6 16) = complete)
check "no downgrade" (call capture (path 63 5 0 0) = 0L)

let jacks = probe ()
jacks widget (descriptor 11 4 0 0 0) |> ignore
jacks widget (descriptor 12 4 0 8 0) |> ignore
jacks widget (descriptor 5 1 0 0 0) |> ignore
check "jack-only codec, isolated from previous codec" (jacks pins 0L = pinSet 11 0 0 0 12)
check "line input fallback" (jacks capture (path 12 5 0 0) = prefer)
printfn "HDA actor route checks passed"
