/// Experiment 8 — dialog keyboard: Tab order, mnemonics, accelerators.
/// Console alphabet: 1/2/3 = which edit's EN_CHANGE fired (typing location),
/// S = Ctrl+S fired (accelerator or menu), B = &Go button (mnemonic target).
[<AutoOpen>]
module ExpKeys

let frm = newForm "Keys Experiment" 380 260

let _ =
    menuBar frm
    let mFile = menu frm "&File"
    menuItemA mFile "&Save\tCtrl+S" 83 (fun () -> win32Putc 83; win32Putc 10)
    menuDone frm

let e1 = addEdit "" 20 20 200 23 (fun _ -> win32Putc 49)
let e2 = addEdit "" 20 53 200 23 (fun _ -> win32Putc 50)
let e3 = addEdit "" 20 86 200 23 (fun _ -> win32Putc 51)
let _ = addButton "&Go" 20 120 75 23 (fun _ -> win32Putc 66; win32Putc 10)

runForm ()
