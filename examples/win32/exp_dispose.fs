/// Experiment 2 — tie a reactive computation's lifetime to its HWND.
/// Before Destroy, each tick logs T AL (effects may run in either order).
/// Destroy logs D and destroys both labels, but disposes only A's effect.
/// Subsequent ticks log T L: the negative control still runs against a dead HWND.
[<AutoOpen>]
module ExpDispose

open System

let run () =
    let signal = createSignal 0

    createUIWindow "Dispose Experiment" 420 200 (rgb 240 240 240) |> ignore
    let boundLabel = addLabel "0" 20 20 120 20
    let leakedLabel = addLabel "0" 20 50 120 20
    addLabel "<- disposed with its effect" 150 20 240 20 |> ignore
    addLabel "<- destroyed, effect leaked" 150 50 240 20 |> ignore

    let boundEffect =
        createEffect (fun () ->
            setInt boundLabel (get signal)
            Console.Write 'A')

    createEffect (fun () ->
        setInt leakedLabel (get signal)
        Console.Write 'L') |> ignore
    Console.WriteLine ()

    addButton "Tick" 20 100 80 28 (fun _ ->
        Console.Write "T "
        set signal (get signal + 1)
        Console.WriteLine ()) |> ignore

    addButton "Destroy" 110 100 100 28 (fun _ ->
        Console.WriteLine 'D'
        dispose boundEffect
        destroyCtrl boundLabel
        destroyCtrl leakedLabel) |> ignore

    runUI ()
