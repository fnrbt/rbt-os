/// Background-thread demo: a long computation runs on an OS thread and reports
/// progress to a signal, so the UI stays fully responsive — the counter button
/// keeps working while the progress bar fills. Proves CreateThread + the
/// thread-entry thunk + PostMessage marshaling + reactive update on the UI side.
[<AutoOpen>]
module DemoThread

let progress = createSignal 0
let clicks = createSignal 0
let busy = createSignal 0

let _ = createUIWindow "Background Thread - fsc" 400 230 (rgb 240 240 240)

let _ = addLabel "A worker thread fills this while the UI stays live:" 16 14 360 18
let bar = addProgress 16 40 368 20
let pctLbl = addLabelR "0%" 340 66 44 18
let _ = addLabel "Progress:" 16 66 60 18

let _ = addLabel "Meanwhile, click freely (UI not frozen):" 16 100 360 18
let clickLbl = addLabelR "0" 320 124 64 18
let _ = addLabel "Clicks:" 250 124 60 18
let _ = addButton "Click me" 16 122 100 26 (fun _ -> set clicks (get clicks + 1))

// the worker: pure integer work + Sleep + postValue. NO allocation, NO direct
// control/signal access (it marshals each step to the UI thread).
let worker () =
    let mutable i = 0
    while i <= 100 do
        postValue i
        threadSleep 25     // simulate ~2.5s of work
        i <- i + 1

let _ = addButton "Start work" 16 160 100 26 (fun _ ->
    if get busy = 0 then
        set busy 1
        let _ = startThread worker
        ())

// UI-thread side: each posted value updates the progress signal
let _ = onMarshal (fun v ->
    set progress v
    if v >= 100 then set busy 0)

let _ = createEffect (fun () -> setProgress bar (get progress))
let _ = createEffect (fun () ->
    let buf = win32Scratch () + 700
    let p = writeDigits buf 0 (get progress)
    ptrWrite8 (buf + p) 37        // '%'
    ptrWrite8 (buf + p + 1) 0
    setTextPtr pctLbl buf)
let _ = createEffect (fun () -> setInt clickLbl (get clicks))

runUI ()
