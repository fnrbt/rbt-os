/// A little note editor — exercises the forms additions: a bold heading, a
/// multi-line text area, auto-width buttons (captions of different lengths all
/// sized to fit), and a live character-count status bar driven reactively off
/// the edit's EN_CHANGE.
[<AutoOpen>]
module DemoNotes

let chars = createSignal 0
let mem = win32Call4 W32_VirtualAlloc 0 16384 0x3000 4

let frm = newForm "Notes - fsc forms" 460 360

let _ = heading frm "Quick note"
let area = textArea frm 9 (fun self ->
    let n = win32Call3 W32_GetWindowTextA self mem 8000
    set chars n)

let _ = button frm "&Clear" (fun _ -> setText area "")
let _ = button frm "Insert timestamp" (fun _ ->
    setText area "2026-06-12  ")          // a longer caption: auto-width proves itself
let _ = button frm "Se&lect All" (fun _ ->
    let _ = sendMsg area 0xB1 0 (0 - 1)   // EM_SETSEL 0..-1
    ())
let _ = endRow frm

let sb = statusBar frm "0 chars"
let cbuf = mem + 8192
let _ = createEffect (fun () ->
    let n = get chars
    let p = writeDigits cbuf 0 n
    ptrWrite8 (cbuf + p) 32
    ptrWrite8 (cbuf + p + 1) 99
    ptrWrite8 (cbuf + p + 2) 104
    ptrWrite8 (cbuf + p + 3) 97
    ptrWrite8 (cbuf + p + 4) 114
    ptrWrite8 (cbuf + p + 5) 115
    ptrWrite8 (cbuf + p + 6) 0
    setStatusPtr frm cbuf)

let _ = fitForm frm
runForm ()
