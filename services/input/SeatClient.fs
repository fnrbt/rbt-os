module SeatClient

open SeatWire

let private call desktop word =
    let reply = CompositImage.invoke desktop word
    if reply < 0L then failwith "seat request rejected"
    reply

let private point (reply: int64) = struct (int reply, int (reply >>> 32))

let configure desktop width height = point (call desktop (screen width height))

let initialize desktop count = call desktop (request Sources 0 count) |> ignore

let motion desktop source axis value = call desktop (request axis source value) = 1L
let hostedMotion desktop x y = call desktop (parentPointer x y) = 1L
let apply desktop source = point (call desktop (request Apply source 0))
let physicalKey desktop source usage value focused console shellSpace =
    call desktop (key source usage value focused console shellSpace)
let nestedKey desktop source usage value =
    call desktop (SeatWire.nestedKey source usage value)
let releaseConsole desktop = int (call desktop (request ReleaseConsole 0 0))
let hostedKey desktop code value mods = action (call desktop (parentKey code value mods))
let handled desktop code = call desktop (request Handled 0 code) |> ignore
let blur desktop = call desktop (request Blur 0 0) |> ignore
