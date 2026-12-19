/// The owner stays disabled while a modal child dialog runs its nested message loop.
/// The input and confirmation results appear on the owner after the dialog closes.
[<AutoOpen>]
module DemoModal

let run () =
    let frm = newForm "Modal Dialogs - F#/.NET" 360 200

    heading frm "Modal dialog demo" |> ignore
    label frm "Result of the last dialog:" |> ignore
    let resultLbl = label frm "(nothing yet)"
    spacer frm

    button frm "Enter name..." (fun _ ->
        let result = inputBox frm "Input" "Your name:" "Ada"
        setText resultLbl (defaultArg result "(input cancelled)"))
    |> ignore

    button frm "Delete item?" (fun _ ->
        if confirmBox frm "Confirm" "Really delete this item?\nThis cannot be undone." then
            setText resultLbl "Deleted (Yes)"
        else
            setText resultLbl "Kept (No)")
    |> ignore

    endRow frm
    fitForm frm
    runForm ()
