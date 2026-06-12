/// Experiment 4 — reactive layout: WM_SIZE -> (w,h) signals -> one layout
/// effect that MoveWindows a sidebar, a content edit, and a status label.
/// The two writes per resize are wrapped in batch() so the layout effect runs
/// ONCE per WM_SIZE (logged as "Y<w>x<h>\n"); without batch it would run
/// twice when both dimensions change.
[<AutoOpen>]
module ExpLayout

let wS = createSignal 0
let hS = createSignal 0

let _ = createUIWindow "Layout Experiment" 500 300 (rgb 240 240 240)

let side = addListbox 8 8 150 200 (fun _ -> ())
let _ =
    lbAdd side "Inbox"
    lbAdd side "Sent"
    lbAdd side "Drafts"
    lbAdd side "Archive"
let content = addEdit "resize the window - everything reflows" 170 8 300 24 (fun _ -> ())
let status = addLabel "" 170 260 300 18

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

let fmtDims (cw: int) (ch: int) : int =
    let b = win32Scratch () + 880
    let p1 = writeDigits b 0 cw
    ptrWrite8 (b + p1) 120                 // 'x'
    let p2 = writeDigits b (p1 + 1) ch
    ptrWrite8 (b + p2) 0
    b

createEffect (fun () ->
    let cw = get wS
    let ch = get hS
    if cw > 0 then
        moveCtrl side 8 8 150 (ch - 16)
        moveCtrl content 170 8 (cw - 178) 24
        moveCtrl status 170 (ch - 24) (cw - 178) 18
        setTextPtr status (fmtDims cw ch)
        win32Putc 89                       // 'Y'
        putN cw
        win32Putc 120                      // 'x'
        putN ch
        win32Putc 10)

onResize (fun cw ch -> batch (fun () ->
    set wS cw
    set hS ch))

// initial layout: WM_SIZE for the initial show happened before onResize was
// registered, so seed the signals from the current client rect
let rc = win32Scratch () + 920
let _ = win32Call2 W32_GetClientRect (app.hwnd) rc
batch (fun () ->
    set wS (ptrRead32 (rc + 8))
    set hS (ptrRead32 (rc + 12)))

runUI ()
