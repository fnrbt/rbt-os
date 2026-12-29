/// Reaches all of the provider from one OS entry point, and returns 0 if it behaves.
module OsProbe

open XInputProvider

let probe () : int =
    let struct (plugged, player) = create () |> grant 1 1 |> focus 1 |> attach 10
    // A, the right trigger and the left stick up and to the left
    let at i = if i = 1 then 20 elif i = 3 then 0x10 elif i = 5 then 255 elif i = 7 then 0x80 elif i = 9 then 0x7F else 0
    let pressed = report 10 20 at plugged
    let struct (_, state) = request 1 GetState 0 0 pressed
    let struct (next, first) = request 1 GetKeystroke AnyPlayer 0 pressed
    let struct (_, second) = request 1 GetKeystroke 0 0 next
    let struct (_, last) = request 1 GetKeystroke 0 0 (focus 0 next)
    let struct (_, unplugged) = request 1 GetState 0 0 (detach 10 pressed)
    let struct (_, revoked) = request 1 GetState 0 0 (revoke 1 pressed)
    let struct (_, words) = request 1 GetState 3 0 (create () |> grant 1 8 |> focus 1 |> input 3 7 true -1 2 3)
    if words.B <> 0xFFFFF3FF || words.C <> 2 || words.D <> 3 then 6
    elif player <> 0 || not (supported 0x045E 0x028E 0xFF 0x5D 1) then 1
    elif state.Result <> Success || state.B <> 0xFF001000 || state.C <> 0x7F008000 || state.A <> 1 then 2
    elif first.A <> 0x5800 || first.B <> 1 || second.A <> 0x5807 then 3
    elif last.A <> 0x5800 || last.B <> 2 then 4
    elif unplugged.Result <> NotConnected || revoked.Result <> NotConnected then 5
    else 0
