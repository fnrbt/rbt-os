/// Modal dialog demo: a main form with buttons that open modal child dialogs
/// (an input box and a Yes/No confirm). The result updates a label on the main
/// form — proving the owner is disabled during the modal, the nested loop
/// runs, and control returns with a value.
[<AutoOpen>]
module DemoModal

let frm = newForm "Modal Dialogs - fsc" 360 200

let _ = heading frm "Modal dialog demo"
let _ = label frm "Result of the last dialog:"
let resultLbl = label frm "(nothing yet)"
let _ = spacer frm

let _ = button frm "Enter name..." (fun _ ->
    let p = inputBox frm "Input" "Your name:" "Ada"
    if p <> 0 then setTextPtr resultLbl p
    else setText resultLbl "(input cancelled)")
let _ = button frm "Delete item?" (fun _ ->
    if confirmBox frm "Confirm" "Really delete this item?\nThis cannot be undone."
    then setText resultLbl "Deleted (Yes)"
    else setText resultLbl "Kept (No)")
let _ = endRow frm

let _ = fitForm frm
runForm ()
