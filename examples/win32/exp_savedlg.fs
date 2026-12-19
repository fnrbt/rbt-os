/// Probe the native Save As dialog from a button handler.
/// The console logs C before opening, then 1 for a chosen path or 0 otherwise.
[<AutoOpen>]
module ExpSaveDlg

let run () =
    let form = newForm "Save Dialog Probe" 300 120
    addButton "Save As..." 20 20 100 28 (fun _ ->
        printfn "C"
        match saveFileDlg form "Data" "*.dat" "" with
        | Some _ -> printfn "1"
        | None -> printfn "0") |> ignore

    runForm ()
