/// Experiment 9 — virtual ListView (LVS_OWNERDATA) as a reactive pull sink.
/// 100,000 rows, yet the control stores nothing: it pulls visible rows' text
/// via LVN_GETDISPINFOA. The Value column is computed from a `mult` signal;
/// changing it just calls lvRedraw and the control re-pulls what's on screen.
/// dispCount counts pull callbacks — clicking "Stats" prints it ('D<n>'),
/// proving cost is proportional to the viewport, not the row count.
[<AutoOpen>]
module ExpListView

let mutable dispCount = 0
let mult = createSignal 3

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

let _ = createUIWindow "Virtual ListView - 100k rows" 480 420 (rgb 240 240 240)

let lv = addListViewV 11 11 300 340
let _ =
    lvAddCol lv 0 130 "Item"
    lvAddCol lv 1 130 "Value (item x mult)"
    lvSetCount lv 100000

let rowBuf = win32Scratch () + 760

let _ = onNotify lv (0 - 150) (fun nm ->          // LVN_GETDISPINFOA
    dispCount <- dispCount + 1
    if lvDispWantsText nm then
        let item = lvDispItem nm
        if lvDispSub nm = 0 then
            // "Row <n>"
            ptrWrite8 rowBuf 82
            ptrWrite8 (rowBuf + 1) 111
            ptrWrite8 (rowBuf + 2) 119
            ptrWrite8 (rowBuf + 3) 32
            let p = writeDigits rowBuf 4 item
            ptrWrite8 (rowBuf + p) 0
        else
            let p = writeDigits rowBuf 0 (item * get mult)
            ptrWrite8 (rowBuf + p) 0
        lvDispSetText nm rowBuf
    0)

let _ = addLabel "Selected:" 330 20 70 18
let selLbl = addLabelR "-" 402 20 60 18
// Virtual-mode quirk: selection arrives as bulk events (iItem = -1), so
// don't parse the notification — query the selection state instead. This is
// the robust pattern for ListView selection generally.
let _ = onNotify lv (0 - 101) (fun _ ->           // LVN_ITEMCHANGED
    setInt selLbl (lvSelected lv)
    0)

let _ = addLabel "Multiplier:" 330 60 70 18
let multLbl = addLabelR "3" 402 60 40 18
let _ = addButton "mult +1" 330 86 75 23 (fun _ -> set mult (get mult + 1))
let _ = addButton "Stats" 330 118 75 23 (fun _ ->
    win32Putc 68                                   // 'D'
    putN dispCount
    win32Putc 10)

createEffect (fun () ->
    setInt multLbl (get mult)
    lvRedraw lv 0 99999)

runUI ()
