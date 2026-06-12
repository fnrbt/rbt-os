/// Experiment 2 — disposal: bridging computation lifetime to HWND lifetime.
/// Two labels, each served by one effect. "Destroy" destroys BOTH labels but
/// disposes only the first label's effect. Console alphabet (one char per
/// event, newline after each tick handler):
///   T = tick clicked   D = destroy clicked
///   A = bound effect ran (disposed on destroy)
///   L = leaky effect ran (NOT disposed — the negative control)
/// Expected: each tick before destroy logs "T AL" (order may vary); after
/// destroy, ticks log "T L" only — A stops (disposed), L keeps running
/// against a dead HWND (the leak the disposal bridge prevents).
[<AutoOpen>]
module ExpDispose

let s = createSignal 0

let _ = createUIWindow "Dispose Experiment" 420 200 (rgb 240 240 240)

let lblA = addLabel "0" 20 20 120 20
let lblL = addLabel "0" 20 50 120 20
let _ = addLabel "<- disposed with its effect" 150 20 240 20
let _ = addLabel "<- destroyed, effect leaked" 150 50 240 20

let effA = createEffect (fun () ->
    setInt lblA (get s)
    win32Putc 65)         // 'A'

let _ = createEffect (fun () ->
    setInt lblL (get s)
    win32Putc 76)         // 'L'

let _ = addButton "Tick" 20 100 80 28 (fun _ ->
    win32Putc 84          // 'T'
    win32Putc 32
    set s (get s + 1)
    win32Putc 10)

let _ = addButton "Destroy" 110 100 100 28 (fun _ ->
    win32Putc 68          // 'D'
    win32Putc 10
    dispose effA          // unsubscribe the bound effect...
    destroyCtrl lblA      // ...then destroy its control
    destroyCtrl lblL)     // destroyed WITHOUT disposing its effect (leak demo)

runUI ()
