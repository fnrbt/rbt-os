/// Probe: is EN_CHANGE delivered synchronously inside SetWindowText, and does
/// the selfWrite guard intercept it?  Output alphabet:
///   B = button handler entered, [ = before setInt, ] = after setInt,
///   E = edit's EN_CHANGE handler dispatched, . = end of button handler
/// Guard working + synchronous delivery  -> "B[]."
/// Guard broken  + synchronous delivery  -> "B[E]."
/// Asynchronous delivery (posted)        -> "B[].E"
[<AutoOpen>]
module ExpGuardProbe

let _ = createUIWindow "Guard Probe" 300 120 (rgb 240 240 240)

let e = addEdit "" 20 20 120 24 (fun _ -> win32Putc 69)   // 'E'

let _ = addButton "Set" 160 18 80 28 (fun _ ->
    win32Putc 66                                           // 'B'
    win32Putc 91                                           // '['
    setInt e 42
    win32Putc 93                                           // ']'
    win32Putc 46                                           // '.'
    win32Putc 10)

runUI ()
