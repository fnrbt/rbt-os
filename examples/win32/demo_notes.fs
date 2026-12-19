/// A multiline note editor with auto-width buttons and a reactive character-count status bar.
[<AutoOpen>]
module DemoNotes

open System
open System.Globalization

let run () =
    let chars = createSignal 0
    let frm = newForm "Notes - F#/.NET" 460 360

    heading frm "Quick note" |> ignore
    let area = textArea frm 9 (fun self -> set chars (W32_GetWindowTextLengthA self))

    let replaceNote (note: string) =
        setText area note
        set chars note.Length

    button frm "&Clear" (fun _ -> replaceNote "") |> ignore
    button frm "Insert timestamp" (fun _ ->
        replaceNote (DateTime.Now.ToString("yyyy-MM-dd  ", CultureInfo.InvariantCulture)))
    |> ignore

    button frm "Se&lect All" (fun _ ->
        W32_SetFocus area |> ignore
        sendMsg area 0xB1 0 (-1n) |> ignore) // EM_SETSEL, from start to end
    |> ignore

    endRow frm
    statusBar frm "0 chars" |> ignore
    createEffect (fun () -> setStatus frm $"{get chars} chars") |> ignore

    fitForm frm
    runForm ()
