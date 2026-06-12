/// A small retained-widget UI layer over the reactive core: real Win32 child
/// controls (STATIC / BUTTON / EDIT) plus a double-buffered custom-paint area.
///
/// Reactivity is wired to the widgets the SolidJS way: an effect that calls
/// SetWindowText updates exactly one control (the OS repaints just that control
/// — fine-grained, no full-window redraw, no flashing). A custom-drawn region
/// (e.g. a gauge) damages only its own rectangle via InvalidateRect and is
/// painted through an offscreen buffer, so it updates without flicker.
///
/// Compile order: win32.fs  reactive.fs  win32ui.fs  <program>.fs
[<AutoOpen>]
module Win32UI

// (control id, notification code, callback) — the command handler registry.
// The callback receives the control's hwnd (WM_COMMAND's lParam), so handlers
// are stored directly with no wrapping closure.
type CmdList =
    | CmdNil
    | CmdCons of int * int * (int -> unit) * CmdList

// Single application/window. Fields are mutated in place (a shared heap record),
// so the WndProc closure — which captures `app` — sees later registrations.
type App = {
    mutable hwnd: int
    mutable inst: int
    mutable font: int
    mutable nextId: int
    mutable cmds: CmdList
    mutable onPaint: int -> unit    // draw the custom area into the given hdc
    mutable hasPaint: bool
    mutable onTimer: unit -> unit   // WM_TIMER handler
}

let app : App =
    { hwnd = 0; inst = 0; font = 0; nextId = 100
      cmds = CmdNil; onPaint = (fun _ -> ()); hasPaint = false; onTimer = (fun () -> ()) }

let rec private runCmd (id: int) (notif: int) (ctrl: int) (lst: CmdList) : unit =
    match lst with
    | CmdNil -> ()
    | CmdCons (cid, cn, cb, rest) ->
        if cid = id && cn = notif then cb ctrl else runCmd id notif ctrl rest

// ---- integer <-> text (no runtime string library on this target) ----
/// Write the decimal digits of n into buf at pos; returns the next position.
let rec writeDigits (buf: int) (pos: int) (n: int) : int =
    if n >= 10 then
        let p = writeDigits buf pos (n / 10)
        ptrWrite8 (buf + p) (48 + n % 10)
        p + 1
    else
        ptrWrite8 (buf + pos) (48 + n)
        pos + 1

/// Format n as a NUL-terminated ASCII string in the scratch buffer; returns ptr.
let formatInt (n: int) : int =
    let buf = win32Scratch () + 400
    let endp =
        if n < 0 then
            ptrWrite8 buf 45
            writeDigits buf 1 (0 - n)
        else writeDigits buf 0 n
    ptrWrite8 (buf + endp) 0
    buf

let setText (ctrl: int) (s: string) : unit =
    let _ = win32Call2 W32_SetWindowTextA ctrl (strData s)
    ()

let setInt (ctrl: int) (n: int) : unit =
    let _ = win32Call2 W32_SetWindowTextA ctrl (formatInt n)
    ()

/// Read a control's text and parse a leading (optionally signed) integer.
let getInt (ctrl: int) : int =
    let buf = win32Scratch () + 480
    let _ = win32Call3 W32_GetWindowTextA ctrl buf 40   // GetWindowTextA(hwnd, buf, max)
    let mutable i = 0
    // skip any leading characters that are not a digit or a minus sign
    let mutable scan = true
    while scan do
        let ch = ptrRead8 (buf + i)
        if ch = 0 || (ch >= 48 && ch <= 57) || ch = 45 then scan <- false
        else i <- i + 1
    let mutable neg = false
    if ptrRead8 (buf + i) = 45 then (neg <- true; i <- i + 1)
    let mutable acc = 0
    let mutable go = true
    while go do
        let ch = ptrRead8 (buf + i)
        if ch >= 48 && ch <= 57 then (acc <- acc * 10 + (ch - 48); i <- i + 1)
        else go <- false
    if neg then 0 - acc else acc

// ---- the window procedure (built as a closure that captures `app`) ----
let private installWndProc () : unit =
    let wp = fun (hwnd: int) (msg: int) (wparam: int) (lparam: int) ->
        if msg = WM_DESTROY then
            let _ = win32Call1 W32_PostQuitMessage 0
            0
        elif msg = WM_COMMAND then
            runCmd (wparam &&& 0xFFFF) ((wparam >>> 16) &&& 0xFFFF) lparam app.cmds
            0
        elif msg = WM_PAINT then
            let ps = win32Scratch () + 200
            let hdc = win32Call2 W32_BeginPaint hwnd ps
            if app.hasPaint then
                // double-buffer: paint into an offscreen DC, then blit (the hdc
                // is clipped to the update region, so only damage reaches screen)
                let rc = win32Scratch () + 520
                let _ = win32Call2 W32_GetClientRect hwnd rc
                let cw = ptrRead32 (rc + 8)
                let ch = ptrRead32 (rc + 12)
                let memDC = win32Call1 W32_CreateCompatibleDC hdc
                let bmp = win32Call3 W32_CreateCompatibleBitmap hdc cw ch
                let oldB = win32Call2 W32_SelectObject memDC bmp
                app.onPaint memDC
                let _ = win32Call9 W32_BitBlt hdc 0 0 cw ch memDC 0 0 0x00CC0020
                let _ = win32Call2 W32_SelectObject memDC oldB
                let _ = win32Call1 W32_DeleteObject bmp
                let _ = win32Call1 W32_DeleteDC memDC
                ()
            let _ = win32Call2 W32_EndPaint hwnd ps
            0
        elif msg = WM_TIMER then
            app.onTimer ()
            0
        else
            win32Call4 W32_DefWindowProcA hwnd msg wparam lparam
    ptrWrite32 (win32Scratch () + 296) (objAddr wp)

/// Create the main window. bg is a COLORREF for the client background.
let createUIWindow (title: string) (width: int) (height: int) (bg: int) : int =
    installWndProc ()
    let sc = win32Scratch ()
    let hInst = win32Call1 W32_GetModuleHandleA 0
    app.inst <- hInst
    app.font <- win32Call1 W32_GetStockObject 17   // DEFAULT_GUI_FONT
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
    ptrWrite32 (sc + 36) (strData "fscui")
    let _ = win32Call1 W32_RegisterClassA sc
    // WS_OVERLAPPEDWINDOW | WS_VISIBLE | WS_CLIPCHILDREN
    let hwnd = win32Call12 W32_CreateWindowExA 0 (strData "fscui") (strData title) 0x12CF0000 180 120 width height 0 0 hInst 0
    app.hwnd <- hwnd
    let _ = win32Call2 W32_ShowWindow hwnd 5
    let _ = win32Call1 W32_UpdateWindow hwnd
    hwnd

let private mkId () : int =
    let id = app.nextId
    app.nextId <- id + 1
    id

let private mkControl (cls: string) (text: string) (exStyle: int) (style: int) (x: int) (y: int) (w: int) (h: int) (id: int) : int =
    let s = 0x50000000 ||| style    // WS_CHILD | WS_VISIBLE
    let ctrl = win32Call12 W32_CreateWindowExA exStyle (strData cls) (strData text) s x y w h app.hwnd id app.inst 0
    let _ = win32Call4 W32_SendMessageA ctrl 0x30 app.font 1   // WM_SETFONT
    ctrl

/// A static text label. SS_NOTIFY off, default left-aligned (style 0).
let addLabel (text: string) (x: int) (y: int) (w: int) (h: int) : int =
    mkControl "STATIC" text 0 0 x y w h (mkId ())

/// A right-aligned static label (SS_RIGHT = 2) — handy for numbers.
let addLabelR (text: string) (x: int) (y: int) (w: int) (h: int) : int =
    mkControl "STATIC" text 0 2 x y w h (mkId ())

/// A push button. onClick (receiving the button hwnd, usually ignored) fires on
/// BN_CLICKED.
let addButton (text: string) (x: int) (y: int) (w: int) (h: int) (onClick: int -> unit) : int =
    let id = mkId ()
    let ctrl = mkControl "BUTTON" text 0 0 x y w h id   // BS_PUSHBUTTON = 0
    app.cmds <- CmdCons (id, 0, onClick, app.cmds)       // BN_CLICKED = 0
    ctrl

/// A single-line edit box. onChange fires on EN_CHANGE as the text changes and
/// receives the edit's own hwnd (so it can read the text back via getInt).
let addEdit (text: string) (x: int) (y: int) (w: int) (h: int) (onChange: int -> unit) : int =
    let id = mkId ()
    // WS_BORDER (0x800000) | ES_AUTOHSCROLL (0x80); WS_EX_CLIENTEDGE (0x200)
    let ctrl = mkControl "EDIT" text 0x200 0x800080 x y w h id
    app.cmds <- CmdCons (id, 0x300, onChange, app.cmds)  // EN_CHANGE = 0x300
    ctrl

/// Register a custom-paint callback for the window's client area (double-buffered).
let onPaintArea (f: int -> unit) : unit =
    app.onPaint <- f
    app.hasPaint <- true

/// Register a WM_TIMER handler and start a timer firing every `ms`.
let onTick (ms: int) (f: unit -> unit) : unit =
    app.onTimer <- f
    let _ = win32Call4 W32_SetTimer app.hwnd 1 ms 0
    ()

/// Mark a rectangle of the window dirty so WM_PAINT repaints just that area.
let damage (x: int) (y: int) (w: int) (h: int) : unit =
    let r = win32Scratch () + 560
    ptrWrite32 (r + 0) x
    ptrWrite32 (r + 4) y
    ptrWrite32 (r + 8) (x + w)
    ptrWrite32 (r + 12) (y + h)
    let _ = win32Call3 W32_InvalidateRect app.hwnd r 0    // bErase = FALSE
    ()

// ---- GDI drawing helpers for custom-paint areas ----
let rgb (r: int) (g: int) (b: int) : int = r ||| (g <<< 8) ||| (b <<< 16)

let fillRect (hdc: int) (l: int) (t: int) (r: int) (b: int) (color: int) : unit =
    let rc = win32Scratch () + 600
    ptrWrite32 (rc + 0) l
    ptrWrite32 (rc + 4) t
    ptrWrite32 (rc + 8) r
    ptrWrite32 (rc + 12) b
    let br = win32Call1 W32_CreateSolidBrush color
    let _ = win32Call3 W32_FillRect hdc rc br
    let _ = win32Call1 W32_DeleteObject br
    ()

let drawText (hdc: int) (x: int) (y: int) (color: int) (s: string) : unit =
    let _ = win32Call2 W32_SetBkMode hdc 1
    let _ = win32Call2 W32_SetTextColor hdc color
    let _ = win32Call5 W32_TextOutA hdc x y (strData s) (String.length s)
    ()

let drawInt (hdc: int) (x: int) (y: int) (color: int) (n: int) : unit =
    let _ = win32Call2 W32_SetBkMode hdc 1
    let _ = win32Call2 W32_SetTextColor hdc color
    let buf = formatInt n
    // length of the formatted number
    let mutable len = 0
    let mutable go = true
    while go do
        if ptrRead8 (buf + len) = 0 then go <- false else len <- len + 1
    let _ = win32Call5 W32_TextOutA hdc x y buf len
    ()

/// Standard blocking message loop; returns when the window is closed.
let runUI () : unit =
    let m = win32Scratch () + 64
    let mutable running = true
    while running do
        let got = win32Call4 W32_GetMessageA m 0 0 0
        if got = 0 then running <- false
        else
            let _ = win32Call1 W32_TranslateMessage m
            let _ = win32Call1 W32_DispatchMessageA m
            ()
