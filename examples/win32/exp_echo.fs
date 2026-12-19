/// Experiment 1 — the synchronous EN_CHANGE echo. Each edit converts into
/// the other, with no reentrancy protection in these handlers. The UI's text
/// write guard must suppress SetWindowText's echo to avoid recursive updates.
[<AutoOpen>]
module ExpEcho

let run () =
    let mutable celsius = 0n
    let mutable fahrenheit = 0n

    createUIWindow "Echo Experiment" 384 92 (rgb 240 240 240) |> ignore

    celsius <- addEdit "" 24 28 64 24 (fun self ->
        setInt fahrenheit (getInt self * 9 / 5 + 32))
    addLabel "Celsius   =" 96 31 74 18 |> ignore

    fahrenheit <- addEdit "" 196 28 64 24 (fun self ->
        setInt celsius ((getInt self - 32) * 5 / 9))
    addLabel "Fahrenheit" 268 31 88 18 |> ignore

    runUI ()
