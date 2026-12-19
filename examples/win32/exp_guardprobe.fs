/// Probe the self-write guard around synchronous EN_CHANGE notifications.
/// B = button, [/] = before/after setInt, E = edit handler, . = end.
/// A guarded write logs B[].; an unguarded synchronous echo logs B[E].
/// A posted echo would log E after the line; typing in the edit also logs E.
[<AutoOpen>]
module ExpGuardProbe

open System

let run () =
    createUIWindow "Guard Probe" 300 120 (rgb 240 240 240) |> ignore

    let edit = addEdit "" 20 20 120 24 (fun _ -> Console.Write 'E')
    addButton "Set" 160 18 80 28 (fun _ ->
        Console.Write "B["
        setInt edit 42
        Console.WriteLine "].") |> ignore

    runUI ()
