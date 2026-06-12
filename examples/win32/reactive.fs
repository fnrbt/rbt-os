/// A tiny fine-grained reactive layer (SolidJS-style signals) wired to the
/// Win32 damage/repaint model: writing a signal marks the window dirty
/// (InvalidateRect), Windows coalesces the damage and sends WM_PAINT, and the
/// registered render reads the signals back. Windows' WM_PAINT batching is the
/// scheduler; the signal graph is the dependency tracker.
///
/// Compile after win32.fs:
///   --emit-win32 out.exe examples/win32/win32.fs examples/win32/reactive.fs prog.fs
[<AutoOpen>]
module Reactive

// ----------------------------------------------------------------------------
// Fine-grained reactive core
// ----------------------------------------------------------------------------

// A subscriber list is a linked list of effects (unit -> unit closures).
type EffList =
    | ENil
    | ECons of (unit -> unit) * EffList

type Sig = { mutable v: int; mutable subs: EffList }

// The effect currently executing (so reads can subscribe it). obsActive guards
// reads that happen outside any effect (e.g. inside a render).
let mutable obsActive = false
let mutable obsClosure : (unit -> unit) = fun () -> ()

// The window to damage on change.
let mutable appHwnd = 0

// The render/tick callbacks are invoked from the *cold* WndProc path (Windows
// calls the thunk, which can't carry the hidden box params that module-level
// mutables would need). So we stash their closure pointers in fixed scratch
// slots and call them through call_closure1, keeping wndDispatch free of any
// module-mutable references (so it compiles to exactly its 4 declared params).
// The render/tick closure pointers live at win32Scratch()+300 / +304. These
// MUST be written as raw integer literals at every use site (not named
// bindings): wndDispatch is called "cold" by the thunk with exactly 4 args, so
// it must reference no top-level binding — this compiler would otherwise pass
// such a binding as a hidden leading parameter and shift hwnd/msg/wparam/lparam.

let rec runAll (lst: EffList) : unit =
    match lst with
    | ENil -> ()
    | ECons (f, rest) ->
        f ()
        runAll rest

let createSignal (init: int) : Sig = { v = init; subs = ENil }

/// Read a signal. Inside an effect this subscribes the effect to the signal.
let get (s: Sig) : int =
    if obsActive then s.subs <- ECons (obsClosure, s.subs)
    s.v

/// Write a signal: re-run subscribers, then damage the window so WM_PAINT
/// repaints with the new value.
let set (s: Sig) (nv: int) : unit =
    if nv <> s.v then
        s.v <- nv
        runAll s.subs
        if appHwnd <> 0 then
            let _ = win32Call3 W32_InvalidateRect appHwnd 0 1
            ()

/// Run an effect now and re-run it whenever a signal it read changes.
let createEffect (fn: unit -> unit) : unit =
    let pa = obsActive
    let pc = obsClosure
    obsActive <- true
    obsClosure <- fn
    fn ()
    obsActive <- pa
    obsClosure <- pc

/// A derived signal that recomputes only when its dependencies change.
let createMemo (fn: unit -> int) : Sig =
    let s = createSignal 0
    createEffect (fun () -> set s (fn ()))
    s

// ----------------------------------------------------------------------------
// Damage-driven window — WM_PAINT runs the render, signals trigger the damage
// ----------------------------------------------------------------------------

/// Create a reactive window and run it until closed.
///   render hdc : paint the current state (reads signals)
///   tick _     : called every `intervalMs` ms (a WM_TIMER source); update state
///
/// Windows dispatches messages into a *closure* `wp` (built here, capturing
/// render and tick) through the baked thunk. A closure is used rather than a
/// top-level function because its (env, hwnd, msg, wparam, lparam) parameter
/// shape is stable, whereas this compiler gives top-level functions
/// unpredictable hidden capture parameters that the cold call can't supply.
let runReactiveApp (title: string) (width: int) (height: int) (bg: int)
                   (intervalMs: int) (render: int -> unit) (tick: int -> unit) : unit =
    let wp = fun (hwnd: int) (msg: int) (wparam: int) (lparam: int) ->
        if msg = WM_DESTROY then
            let _ = win32Call1 W32_PostQuitMessage 0
            0
        elif msg = WM_PAINT then
            let ps = win32Scratch () + 200
            let hdc = win32Call2 W32_BeginPaint hwnd ps
            render hdc
            let _ = win32Call2 W32_EndPaint hwnd ps
            0
        elif msg = WM_TIMER then
            tick 0
            0
        else
            win32Call4 W32_DefWindowProcA hwnd msg wparam lparam
    let sc = win32Scratch ()
    // Publish the WndProc closure where the thunk reads it (before any window).
    ptrWrite32 (sc + 296) (objAddr wp)
    let hInst = win32Call1 W32_GetModuleHandleA 0
    let cursor = win32Call2 W32_LoadCursorA 0 32512
    let bgBrush = win32Call1 W32_CreateSolidBrush bg
    ptrWrite32 (sc + 0) 0
    ptrWrite32 (sc + 4) (win32WndProcThunk ())
    ptrWrite32 (sc + 8) 0
    ptrWrite32 (sc + 12) 0
    ptrWrite32 (sc + 16) hInst
    ptrWrite32 (sc + 20) 0
    ptrWrite32 (sc + 24) cursor
    ptrWrite32 (sc + 28) bgBrush
    ptrWrite32 (sc + 32) 0
    ptrWrite32 (sc + 36) (strData "fscrx")
    let _ = win32Call1 W32_RegisterClassA sc
    let hwnd = win32Call12 W32_CreateWindowExA 0 (strData "fscrx") (strData title) 0x10CF0000 160 120 width height 0 0 hInst 0
    appHwnd <- hwnd
    let _ = win32Call2 W32_ShowWindow hwnd 5
    let _ = win32Call1 W32_UpdateWindow hwnd
    let _ = win32Call4 W32_SetTimer hwnd 1 intervalMs 0
    // Blocking message loop; returns when the window is closed (WM_QUIT).
    let m = sc + 64
    let mutable running = true
    while running do
        let got = win32Call4 W32_GetMessageA m 0 0 0
        if got = 0 then running <- false
        else
            let _ = win32Call1 W32_TranslateMessage m
            let _ = win32Call1 W32_DispatchMessageA m
            ()
