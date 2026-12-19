/// 7GUIs Task 2 — typing in one field converts into the other.
/// The UI layer suppresses EN_CHANGE for programmatic writes.
[<AutoOpen>]
module DemoTemp

let run () =
    createUIWindow "Temperature Converter - 7GUIs" 384 92 (rgb 240 240 240) |> ignore

    let mutable fahrenheit = 0n
    let celsius = addEdit "" 24 28 64 24 (fun self ->
        setInt fahrenheit (getInt self * 9 / 5 + 32))
    addLabel "Celsius   =" 96 31 74 18 |> ignore

    fahrenheit <- addEdit "" 196 28 64 24 (fun self ->
        setInt celsius ((getInt self - 32) * 5 / 9))
    addLabel "Fahrenheit" 268 31 88 18 |> ignore

    runUI ()
