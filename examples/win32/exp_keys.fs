/// Experiment 8 — dialog keyboard: Tab order, mnemonics, accelerators.
/// Console: 1/2/3 = which edit changed; S = Ctrl+S or Save menu item;
/// B = &Go button (the mnemonic target).
[<AutoOpen>]
module ExpKeys

open System

let run () =
    let form = newForm "Keys Experiment" 380 260
    menuBar form
    let fileMenu = menu form "&File"
    menuItemA fileMenu "&Save\tCtrl+S" (int 'S') (fun () -> Console.WriteLine 'S')
    menuDone form

    addEdit "" 20 20 200 23 (fun _ -> Console.Write '1') |> ignore
    addEdit "" 20 53 200 23 (fun _ -> Console.Write '2') |> ignore
    addEdit "" 20 86 200 23 (fun _ -> Console.Write '3') |> ignore
    addButton "&Go" 20 120 75 23 (fun _ -> Console.WriteLine 'B') |> ignore

    runForm ()
