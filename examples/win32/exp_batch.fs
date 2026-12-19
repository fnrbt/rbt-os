/// Experiment 7 — reactive batching, independent of OS paint coalescing.
/// The effect logs E<n> each time it runs. After the initial E1, "2 sets"
/// triggers two runs (marker u), whereas "batched" triggers one (marker b).
[<AutoOpen>]
module ExpBatch

let run () =
    let a = createSignal 1
    let b = createSignal 2
    let mutable runs = 0

    createUIWindow "Batch Experiment" 420 140 (rgb 240 240 240) |> ignore
    let sumLabel = addLabel "3" 240 24 80 20
    addLabel "a+b =" 190 24 46 20 |> ignore

    createEffect (fun () ->
        setInt sumLabel (get a + get b)
        runs <- runs + 1
        printfn "E%d" runs) |> ignore

    let incrementBoth () =
        set a (get a + 1)
        set b (get b + 1)

    addButton "2 sets" 20 20 76 28 (fun _ ->
        printfn "u"
        incrementBoth ()) |> ignore
    addButton "batched" 104 20 76 28 (fun _ ->
        printfn "b"
        batch incrementBoth) |> ignore

    runUI ()
