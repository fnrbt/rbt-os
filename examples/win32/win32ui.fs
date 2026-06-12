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

// (control hwnd, callback) — WM_HSCROLL handlers (trackbars report position
// changes through WM_HSCROLL with the control hwnd in lParam, not WM_COMMAND).
type HscList =
    | HscNil
    | HscCons of int * (int -> unit) * HscList

// (source hwnd, notification code, callback) — WM_NOTIFY handlers. The
// modern comctl32 controls (ListView, TreeView, tabs) notify through
// WM_NOTIFY with an NMHDR* in lParam: {hwndFrom @0, idFrom @4, code @8}.
// Codes are NEGATIVE (LVN_* from -100 down). The callback receives the
// NMHDR pointer and returns the message result (some notifications read it).
type NfyList =
    | NfyNil
    | NfyCons of int * int * (int -> int) * NfyList

// Single application/window. Fields are mutated in place (a shared heap record),
// so the WndProc closure — which captures `app` — sees later registrations.
type App = {
    mutable hwnd: int
    mutable inst: int
    mutable font: int
    mutable nextId: int
    mutable cmds: CmdList
    mutable hscrolls: HscList
    mutable onPaint: int -> unit    // draw the custom area into the given hdc
    mutable hasPaint: bool
    mutable onTimer: unit -> unit   // WM_TIMER handler
    // write-provenance counter: >0 while WE are writing a control's text, so
    // the WM_COMMAND dispatch can drop the EN_CHANGE echo that SetWindowText
    // on an EDIT sends synchronously (Qt's blockSignals, in one integer).
    // A counter (not a bool) so guarded writes nest.
    mutable selfWrite: int
    mutable onSize: int -> int -> unit   // WM_SIZE handler (client w, h)
    mutable haccel: int                  // accelerator table (0 = none)
    mutable notifies: NfyList            // WM_NOTIFY handlers
    // `hwnd` is the CURRENT control parent (retargeted while a dialog is built).
    // `rootHwnd` is the main window: only ITS destruction quits the app, so a
    // modal dialog closing doesn't tear down the message loop.
    mutable rootHwnd: int
    mutable modalDone: int               // a modal loop runs until this is set
    mutable onMarshal: int -> unit       // WM_APP: a worker thread's value lands here
}

let app : App =
    { hwnd = 0; inst = 0; font = 0; nextId = 100
      cmds = CmdNil; hscrolls = HscNil
      onPaint = (fun _ -> ()); hasPaint = false; onTimer = (fun () -> ())
      selfWrite = 0; onSize = (fun _ _ -> ()); haccel = 0; notifies = NfyNil
      rootHwnd = 0; modalDone = 0; onMarshal = (fun _ -> ()) }

let rec private runCmd (id: int) (notif: int) (ctrl: int) (lst: CmdList) : unit =
    match lst with
    | CmdNil -> ()
    | CmdCons (cid, cn, cb, rest) ->
        if cid = id && cn = notif then cb ctrl else runCmd id notif ctrl rest

let rec private runHsc (ctrl: int) (lst: HscList) : unit =
    match lst with
    | HscNil -> ()
    | HscCons (h, cb, rest) ->
        if h = ctrl then cb ctrl else runHsc ctrl rest

let rec private runNfy (src: int) (code: int) (nm: int) (lst: NfyList) : int =
    match lst with
    | NfyNil -> 0
    | NfyCons (h, c, cb, rest) ->
        if h = src && c = code then cb nm else runNfy src code nm rest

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

// All programmatic text writes are guarded: SetWindowText on an EDIT sends
// EN_CHANGE *synchronously, nested inside this call* (SendMessage, same
// thread, no message pumping in between), so bracketing the call with the
// counter is airtight — every EN_CHANGE arriving while it is raised was
// caused by this write, and the dispatcher drops it. User keystrokes can
// never arrive inside the bracket.
let setText (ctrl: int) (s: string) : unit =
    app.selfWrite <- app.selfWrite + 1
    let _ = win32Call2 W32_SetWindowTextA ctrl (strData s)
    app.selfWrite <- app.selfWrite - 1

let setInt (ctrl: int) (n: int) : unit =
    app.selfWrite <- app.selfWrite + 1
    let _ = win32Call2 W32_SetWindowTextA ctrl (formatInt n)
    app.selfWrite <- app.selfWrite - 1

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
            // only the main window quits the app; a closing dialog must not
            if hwnd = app.rootHwnd then
                let _ = win32Call1 W32_PostQuitMessage 0
                ()
            0
        elif msg = 16 && hwnd <> app.rootHwnd then   // WM_CLOSE on a dialog
            app.modalDone <- 2   // treat the X as Cancel; showModal destroys it
            0
        elif msg = WM_COMMAND then
            let notif = (wparam >>> 16) &&& 0xFFFF
            // drop EN_CHANGE echoes from our own guarded writes (see setText)
            if notif = 768 && app.selfWrite > 0 then ()
            else runCmd (wparam &&& 0xFFFF) notif lparam app.cmds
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
        elif msg = WM_HSCROLL then
            runHsc lparam app.hscrolls
            0
        elif msg = WM_NOTIFY then
            runNfy (ptrRead32 lparam) (ptrRead32 (lparam + 8)) lparam app.notifies
        elif msg = WM_SIZE then
            app.onSize (lparam &&& 0xFFFF) ((lparam >>> 16) &&& 0xFFFF)
            0
        elif msg = WM_APP then
            // a worker thread posted a value (lparam); deliver it on the UI thread
            app.onMarshal lparam
            0
        else
            win32Call4 W32_DefWindowProcA hwnd msg wparam lparam
    ptrWrite32 (win32Scratch () + 296) (objAddr wp)

/// Create the main window. bg is a COLORREF for the client background.
let createUIWindow (title: string) (width: int) (height: int) (bg: int) : int =
    installWndProc ()
    // register the classic comctl32 classes (progress bar, trackbar, ...)
    let _ = win32Call0 W32_InitCommonControls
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
    if app.rootHwnd = 0 then app.rootHwnd <- hwnd
    let _ = win32Call2 W32_ShowWindow hwnd 5
    let _ = win32Call1 W32_UpdateWindow hwnd
    hwnd

/// Create a modal dialog window (owned popup, reusing the main class) and
/// retarget control creation into it. Returns the dialog hwnd. Call build to
/// add controls, then showModal to run it. The owner is disabled while modal.
let beginDialog (title: string) (width: int) (height: int) : int =
    let owner = app.hwnd
    // WS_POPUP|WS_CAPTION|WS_SYSMENU|WS_VISIBLE|DS_MODALFRAME-ish, centered on owner
    let rc = win32Scratch () + 940
    let _ = win32Call2 W32_GetWindowRect owner rc
    let ox = ptrRead32 rc
    let oy = ptrRead32 (rc + 4)
    let ow = ptrRead32 (rc + 8) - ox
    let oh = ptrRead32 (rc + 12) - oy
    let dx = ox + (ow - width) / 2
    let dy = oy + (oh - height) / 2
    // WS_POPUPWINDOW(0x80880000)|WS_CAPTION(0xC00000)|WS_VISIBLE(0x10000000)
    let dlg = win32Call12 W32_CreateWindowExA 0x101 (strData "fscui") (strData title) 0x90C80000 dx dy width height owner 0 app.inst 0
    app.hwnd <- dlg        // controls now parent to the dialog
    dlg

/// Run the dialog modally: disable the owner, pump messages until a button
/// handler sets app.modalDone (1 = OK, 2 = Cancel), then re-enable + destroy.
/// Returns the result code (1 OK, 2 Cancel). owner is restored as the parent.
let showModal (dlg: int) (owner: int) : int =
    app.modalDone <- 0
    let _ = win32Call2 W32_EnableWindow owner 0
    let m = win32Scratch () + 64
    let mutable go = true
    while go do
        let got = win32Call4 W32_GetMessageA m 0 0 0
        if got = 0 then
            // WM_QUIT during a modal: repost it and bail out
            go <- false
        else
            if win32Call2 W32_IsDialogMessageA dlg m = 0 then
                let _ = win32Call1 W32_TranslateMessage m
                let _ = win32Call1 W32_DispatchMessageA m
                ()
            if app.modalDone <> 0 then go <- false
    let _ = win32Call2 W32_EnableWindow owner 1
    let _ = win32Call1 W32_DestroyWindow dlg
    app.hwnd <- owner
    app.modalDone

/// End the modal loop from a button handler (1 = OK/accept, 2 = Cancel).
let closeDialog (result: int) : unit =
    app.modalDone <- result

// ---- background work on an OS thread ----
// The worker runs on a real thread (CreateThread) and so KEEPS THE UI
// RESPONSIVE during long computation. Two hard rules for the worker:
//   1. it must NOT allocate (the bump allocator is shared, unsynchronised) —
//      do arithmetic and ptr ops on pre-allocated buffers only;
//   2. it must NOT touch controls or signals directly — it marshals results to
//      the UI thread with postValue, and the UI thread runs the reactive update.

/// Start `worker` on a new OS thread. The thread-entry thunk re-establishes the
/// context register before calling it. Returns the thread handle.
let startThread (worker: unit -> unit) : int =
    win32Call6 W32_CreateThread 0 0 (win32ThreadThunk ()) (objAddr worker) 0 0

/// From a worker thread: hand a value to the UI thread. It arrives at the
/// onMarshal handler inside the message loop (PostMessage is thread-safe and
/// allocation-free on our side).
let postValue (v: int) : unit =
    let _ = win32Call4 W32_PostMessageA app.rootHwnd WM_APP 0 v
    ()

/// Register where postValue's values land (runs on the UI thread).
let onMarshal (f: int -> unit) : unit =
    app.onMarshal <- f

/// Sleep the current thread (handy to pace a worker).
let threadSleep (ms: int) : unit =
    let _ = win32Call1 W32_Sleep ms
    ()

// ---- heap watermark ----
// This target has NO garbage collector on x86: allocation is a bump pointer
// that only moves forward, and exhausting the 4 MB young space aborts the
// process. These let a long-running program watch how close it is, so the
// ceiling is a measured number rather than a surprise.

/// Bytes allocated from the bump heap so far (monotonic — never freed).
let heapUsed () : int = win32HeapUsed ()

/// Total bump-heap capacity before exhaustion (the young semispace).
let heapTotal () : int = 4194304        // Win32PE.heapSize = 4 MB

/// Percent of the heap consumed (0..100).
let heapPercent () : int = heapUsed () * 100 / heapTotal ()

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
    let ctrl = mkControl "BUTTON" text 0 0x10000 x y w h id   // BS_PUSHBUTTON | WS_TABSTOP
    app.cmds <- CmdCons (id, 0, onClick, app.cmds)       // BN_CLICKED = 0
    ctrl

/// A single-line edit box. onChange fires on EN_CHANGE as the text changes and
/// receives the edit's own hwnd (so it can read the text back via getInt).
let addEdit (text: string) (x: int) (y: int) (w: int) (h: int) (onChange: int -> unit) : int =
    let id = mkId ()
    // WS_BORDER (0x800000) | ES_AUTOHSCROLL (0x80); WS_EX_CLIENTEDGE (0x200)
    let ctrl = mkControl "EDIT" text 0x200 0x810080 x y w h id   // +WS_TABSTOP
    app.cmds <- CmdCons (id, 0x300, onChange, app.cmds)  // EN_CHANGE = 0x300
    ctrl

/// A multi-line edit box (notes/log pane). ES_MULTILINE | ES_AUTOVSCROLL |
/// ES_WANTRETURN (so Enter inserts a newline rather than pressing the default
/// button under IsDialogMessage) | WS_VSCROLL | WS_TABSTOP; WS_EX_CLIENTEDGE.
let addEditML (text: string) (x: int) (y: int) (w: int) (h: int) (onChange: int -> unit) : int =
    let id = mkId ()
    // WS_BORDER|WS_VSCROLL|WS_TABSTOP|ES_WANTRETURN|ES_AUTOVSCROLL|ES_MULTILINE
    let ctrl = mkControl "EDIT" text 0x200 0xA11044 x y w h id
    app.cmds <- CmdCons (id, 0x300, onChange, app.cmds)
    ctrl

// ---- common-control widgets (Control Spy's roster) ----
let sendMsg (ctrl: int) (msg: int) (wparam: int) (lparam: int) : int =
    win32Call4 W32_SendMessageA ctrl msg wparam lparam

/// Set a control's text from a raw NUL-terminated buffer (not an F# string).
let setTextPtr (ctrl: int) (buf: int) : unit =
    app.selfWrite <- app.selfWrite + 1
    let _ = win32Call2 W32_SetWindowTextA ctrl buf
    app.selfWrite <- app.selfWrite - 1

/// Register a WM_SIZE handler; receives the new client width and height.
let onResize (f: int -> int -> unit) : unit =
    app.onSize <- f

/// Move/resize a control (repaint = true).
let moveCtrl (ctrl: int) (x: int) (y: int) (w: int) (h: int) : unit =
    let _ = win32Call6 W32_MoveWindow ctrl x y w h 1
    ()

/// Destroy a control window. Dispose any computations serving it FIRST
/// (reactive `dispose`), or they will keep running against a dead hwnd.
let destroyCtrl (ctrl: int) : unit =
    let _ = win32Call1 W32_DestroyWindow ctrl
    ()

/// The control with keyboard focus (0 if none / other thread).
let focusedCtrl () : int = win32Call0 W32_GetFocus

/// Caret / selection position in an EDIT: returns the selection END (the
/// caret when nothing is selected). EM_GETSEL packs start in the low word,
/// end in the high word of the result.
let editCaret (ed: int) : int =
    let r = win32Call4 W32_SendMessageA ed 0xB0 0 0      // EM_GETSEL
    (r >>> 16) &&& 0xFFFF

let editSetCaret (ed: int) (pos: int) : unit =
    let _ = win32Call4 W32_SendMessageA ed 0xB1 pos pos   // EM_SETSEL
    ()

let showCtrl (ctrl: int) : unit =
    let _ = win32Call2 W32_ShowWindow ctrl 5
    ()

let hideCtrl (ctrl: int) : unit =
    let _ = win32Call2 W32_ShowWindow ctrl 0
    ()

/// Force a control to fully repaint (erase + paint). Needed after revealing
/// controls that overlap (e.g. a group box whose interior siblings changed):
/// WS_CLIPCHILDREN clips children out of the parent's background erase, so a
/// group box interior keeps stale pixels until the group box itself repaints.
let invalidateCtrl (ctrl: int) : unit =
    let _ = win32Call3 W32_InvalidateRect ctrl 0 1
    ()

/// Repaint the whole main window background (children excluded by clipping).
let damageAll () : unit =
    let _ = win32Call3 W32_InvalidateRect app.hwnd 0 1
    ()

/// Synchronously paint any pending damage on the main window now.
let paintNow () : unit =
    let _ = win32Call1 W32_UpdateWindow app.hwnd
    ()

/// An auto check box. onToggle receives the control hwnd on each click;
/// read the new state with isChecked.
let addCheckbox (text: string) (x: int) (y: int) (w: int) (h: int) (onToggle: int -> unit) : int =
    let id = mkId ()
    let ctrl = mkControl "BUTTON" text 0 0x10003 x y w h id   // BS_AUTOCHECKBOX | WS_TABSTOP
    app.cmds <- CmdCons (id, 0, onToggle, app.cmds)        // BN_CLICKED
    ctrl

/// 1 if the check box / radio button is checked.
let isChecked (ctrl: int) : int =
    sendMsg ctrl 0xF0 0 0                                  // BM_GETCHECK

let setChecked (ctrl: int) (v: int) : unit =
    let _ = sendMsg ctrl 0xF1 v 0                          // BM_SETCHECK
    ()

/// An auto radio button (exclusive within its group). Pass first=true on the
/// group's first button (WS_GROUP starts a new group).
let addRadio (text: string) (x: int) (y: int) (w: int) (h: int) (first: bool) (onSel: int -> unit) : int =
    let id = mkId ()
    let grp = if first then 0x30000 else 0                 // WS_GROUP | WS_TABSTOP on the first
    let ctrl = mkControl "BUTTON" text 0 (0x9 ||| grp) x y w h id   // BS_AUTORADIOBUTTON
    app.cmds <- CmdCons (id, 0, onSel, app.cmds)
    ctrl

/// A group box frame with a title (visual only).
let addGroupBox (text: string) (x: int) (y: int) (w: int) (h: int) : int =
    mkControl "BUTTON" text 0 0x7 x y w h (mkId ())        // BS_GROUPBOX

/// A list box. onSel fires on LBN_SELCHANGE with the list box hwnd.
let addListbox (x: int) (y: int) (w: int) (h: int) (onSel: int -> unit) : int =
    let id = mkId ()
    // LBS_NOTIFY | WS_BORDER | WS_VSCROLL
    let ctrl = mkControl "LISTBOX" "" 0x200 0xA10001 x y w h id   // +WS_TABSTOP
    app.cmds <- CmdCons (id, 1, onSel, app.cmds)           // LBN_SELCHANGE
    ctrl

let lbAdd (lb: int) (s: string) : unit =
    let _ = sendMsg lb 0x180 0 (strData s)                 // LB_ADDSTRING
    ()

let lbSel (lb: int) : int = sendMsg lb 0x188 0 0           // LB_GETCURSEL
let lbSetSel (lb: int) (i: int) : unit =
    let _ = sendMsg lb 0x186 i 0                           // LB_SETCURSEL
    ()
/// Copy item i's text into buf (NUL-terminated).
let lbText (lb: int) (i: int) (buf: int) : unit =
    let _ = sendMsg lb 0x189 i buf                         // LB_GETTEXT
    ()

/// A drop-down list combo box (no edit field). onSel fires on CBN_SELCHANGE.
/// h includes the dropped-down list, so pass something like 200.
let addCombo (x: int) (y: int) (w: int) (h: int) (onSel: int -> unit) : int =
    let id = mkId ()
    let ctrl = mkControl "COMBOBOX" "" 0 0x210003 x y w h id   // CBS_DROPDOWNLIST | WS_VSCROLL | WS_TABSTOP
    app.cmds <- CmdCons (id, 1, onSel, app.cmds)           // CBN_SELCHANGE
    ctrl

let cbAdd (cb: int) (s: string) : unit =
    let _ = sendMsg cb 0x143 0 (strData s)                 // CB_ADDSTRING
    ()

let cbSel (cb: int) : int = sendMsg cb 0x147 0 0           // CB_GETCURSEL
let cbSetSel (cb: int) (i: int) : unit =
    let _ = sendMsg cb 0x14E i 0                           // CB_SETCURSEL
    ()
let cbText (cb: int) (i: int) (buf: int) : unit =
    let _ = sendMsg cb 0x148 i buf                         // CB_GETLBTEXT
    ()

/// A progress bar with range 0..100.
let addProgress (x: int) (y: int) (w: int) (h: int) : int =
    let ctrl = mkControl "msctls_progress32" "" 0 0 x y w h (mkId ())
    let _ = sendMsg ctrl 0x401 0 (100 <<< 16)              // PBM_SETRANGE 0..100
    ctrl

let setProgress (pb: int) (pos: int) : unit =
    let _ = sendMsg pb 0x402 pos 0                         // PBM_SETPOS
    ()

/// A horizontal trackbar (slider) with range 0..100. onChange receives the
/// trackbar hwnd on WM_HSCROLL; read the position with trackPos.
let addTrackbar (x: int) (y: int) (w: int) (h: int) (onChange: int -> unit) : int =
    let ctrl = mkControl "msctls_trackbar32" "" 0 0x10001 x y w h (mkId ())   // TBS_AUTOTICKS | WS_TABSTOP
    let _ = sendMsg ctrl 0x406 1 (100 <<< 16)              // TBM_SETRANGE 0..100
    app.hscrolls <- HscCons (ctrl, onChange, app.hscrolls)
    ctrl

let trackPos (tb: int) : int = sendMsg tb 0x400 0 0        // TBM_GETPOS
let setTrack (tb: int) (pos: int) : unit =
    let _ = sendMsg tb 0x405 1 pos                         // TBM_SETPOS redraw=TRUE
    ()

/// Register a WM_NOTIFY handler for (source control, notification code).
/// Codes are negative (LVN_ITEMCHANGED = -101, LVN_GETDISPINFOA = -150,
/// TCN_SELCHANGE = -551, TVN_SELCHANGEDA = -402). The handler receives the
/// NMHDR pointer (read notification-specific fields past offset 12).
let onNotify (ctrl: int) (code: int) (handler: int -> int) : unit =
    app.notifies <- NfyCons (ctrl, code, handler, app.notifies)

// ---- ListView (SysListView32), report view ----

/// Report-style list view (grid). Single-select, full-row select.
let addListView (x: int) (y: int) (w: int) (h: int) : int =
    // LVS_REPORT | LVS_SINGLESEL | LVS_SHOWSELALWAYS | WS_TABSTOP | WS_BORDER
    let lv = mkControl "SysListView32" "" 0 0x81000D x y w h (mkId ())
    let _ = sendMsg lv 0x1036 0x20 0x20    // LVM_SETEXTENDEDLISTVIEWSTYLE: LVS_EX_FULLROWSELECT
    lv

/// VIRTUAL report list view (LVS_OWNERDATA): the control never stores items;
/// it pulls row text on demand via LVN_GETDISPINFOA. Use lvSetCount to set
/// the row count and lvRedraw after data changes.
let addListViewV (x: int) (y: int) (w: int) (h: int) : int =
    let lv = mkControl "SysListView32" "" 0 0x81100D x y w h (mkId ())   // +LVS_OWNERDATA
    let _ = sendMsg lv 0x1036 0x20 0x20
    lv

/// Append a column: index, pixel width, title.
let lvAddCol (lv: int) (idx: int) (w: int) (title: string) : unit =
    let p = win32Scratch () + 700        // transient LVCOLUMNA (creation-time only)
    ptrWrite32 p 0xF                     // LVCF_FMT|WIDTH|TEXT|SUBITEM
    ptrWrite32 (p + 4) 0                 // LVCFMT_LEFT
    ptrWrite32 (p + 8) w
    ptrWrite32 (p + 12) (strData title)
    ptrWrite32 (p + 16) 0
    ptrWrite32 (p + 20) idx
    let _ = sendMsg lv 0x101B idx p      // LVM_INSERTCOLUMNA
    ()

let lvSetCount (lv: int) (n: int) : unit =
    let _ = sendMsg lv 0x102F n 0        // LVM_SETITEMCOUNT
    ()

/// Repaint rows first..last after their backing data changed (virtual mode).
let lvRedraw (lv: int) (first: int) (last: int) : unit =
    let _ = sendMsg lv 0x1015 first last // LVM_REDRAWITEMS
    ()

/// Index of the selected row (-1 = none).
let lvSelected (lv: int) : int =
    sendMsg lv 0x100C (0 - 1) 2          // LVM_GETNEXTITEM from -1, LVNI_SELECTED

// NMLVDISPINFOA layout (32-bit): NMHDR(12) + LVITEMA
//   mask @12, iItem @16, iSubItem @20, state @24, stateMask @28,
//   pszText @32, cchTextMax @36
let lvDispItem (nm: int) : int = ptrRead32 (nm + 16)
let lvDispSub (nm: int) : int = ptrRead32 (nm + 20)
let lvDispWantsText (nm: int) : bool = (ptrRead32 (nm + 12) &&& 1) <> 0   // LVIF_TEXT
/// Answer LVN_GETDISPINFOA by pointing pszText at your own NUL-terminated buffer.
let lvDispSetText (nm: int) (buf: int) : unit = ptrWrite32 (nm + 32) buf

// NMLISTVIEW (LVN_ITEMCHANGED): iItem @12, uNewState @24, uOldState @28
let lvChangedItem (nm: int) : int = ptrRead32 (nm + 12)
let lvChangedSelected (nm: int) : bool =
    (ptrRead32 (nm + 24) &&& 2) <> 0 && (ptrRead32 (nm + 28) &&& 2) = 0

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

// ---- tab control (SysTabControl32) ----
/// A tab strip. Add tabs with tabInsert; selection notifies via TCN_SELCHANGE
/// (-551) through onNotify — read the active tab with tabSel.
let addTabs (x: int) (y: int) (w: int) (h: int) : int =
    let tc = mkControl "SysTabControl32" "" 0 0x10000 x y w h (mkId ())   // WS_TABSTOP
    let _ = sendMsg tc 0x30 app.font 1   // WM_SETFONT
    tc

let tabInsert (tc: int) (idx: int) (text: string) : unit =
    let p = win32Scratch () + 700        // TCITEMA: mask@0, ..., pszText@12
    ptrWrite32 p 1                       // TCIF_TEXT
    ptrWrite32 (p + 4) 0
    ptrWrite32 (p + 8) 0
    ptrWrite32 (p + 12) (strData text)
    let _ = sendMsg tc 0x1307 idx p      // TCM_INSERTITEMA (FIRST+7; 0x133E is the W variant)
    ()

let tabSel (tc: int) : int = sendMsg tc 0x130B 0 0        // TCM_GETCURSEL

// ---- tree view (SysTreeView32) ----
let addTree (x: int) (y: int) (w: int) (h: int) : int =
    // TVS_HASLINES|TVS_HASBUTTONS|TVS_LINESATROOT (7) | WS_BORDER | WS_TABSTOP
    let tv = mkControl "SysTreeView32" "" 0x200 0x810007 x y w h (mkId ())
    let _ = sendMsg tv 0x30 app.font 1   // WM_SETFONT
    tv

/// Insert a node under `parent` (0 = root); returns the new node handle.
/// TVINSERTSTRUCT: hParent@0, hInsertAfter@4, then TVITEM: mask@8, hItem@12,
/// state@16, stateMask@20, pszText@24...
let treeInsert (tv: int) (parent: int) (text: string) : int =
    let p = win32Scratch () + 720
    ptrWrite32 p parent
    ptrWrite32 (p + 4) 0xFFFF             // TVI_LAST
    ptrWrite32 (p + 8) 1                   // TVIF_TEXT
    ptrWrite32 (p + 12) 0
    ptrWrite32 (p + 16) 0
    ptrWrite32 (p + 20) 0
    ptrWrite32 (p + 24) (strData text)
    sendMsg tv 0x1100 0 p                  // TVM_INSERTITEMA (FIRST+0; 0x1132 is the W variant)
let treeExpand (tv: int) (node: int) : unit =
    let _ = sendMsg tv 0x1102 2 node       // TVM_EXPAND, TVE_EXPAND
    ()
// NMTREEVIEW (TVN_SELCHANGED = -402): NMHDR(12) + action@12 + TVITEM old(@16..)
// + TVITEM new; new.hItem is at offset 16 + 4 + 36 = 56? Use TVM_GETNEXTITEM.
let treeSelected (tv: int) : int = sendMsg tv 0x110A 9 0   // TVM_GETNEXTITEM, TVGN_CARET
/// Read a node's text into buf via TVM_GETITEMA.
let treeText (tv: int) (node: int) (buf: int) : unit =
    let p = win32Scratch () + 760
    let mutable z = 0
    while z < 40 do ptrWrite32 (p + z) 0; z <- z + 4   // zero TVITEM (wine reads all fields)
    ptrWrite8 buf 0
    ptrWrite32 p 1                         // mask = TVIF_TEXT
    ptrWrite32 (p + 4) node                // hItem
    ptrWrite32 (p + 16) buf                // pszText
    ptrWrite32 (p + 20) 128                // cchTextMax
    let _ = sendMsg tv 0x1104 0 p          // TVM_GETITEMA (FIRST+4)
    ()

// ---- fonts ----
/// Create a font. height is in pixels (negative = cell height, the usual
/// convention); weight 400 = normal, 700 = bold; face is the family name.
let makeFont (height: int) (weight: int) (italic: int) (face: string) : int =
    win32Call12 W32_CreateFontA (0 - height) 0 0 0 weight italic 0 0 1 0 0 (strData face)

/// Apply a font to a control (WM_SETFONT, redraw).
let setFont (ctrl: int) (font: int) : unit =
    let _ = sendMsg ctrl 0x30 font 1
    ()

/// Width in pixels of `s` rendered in the app's default GUI font. Uses a
/// scratch SIZE struct and a screen DC selected with the font.
let textWidth (s: string) : int =
    let dc = win32Call2 W32_GetDC app.hwnd 0
    let old = win32Call2 W32_SelectObject dc app.font
    let sz = win32Scratch () + 660
    let _ = win32Call4 W32_GetTextExtentPoint32A dc (strData s) (String.length s) sz
    let _ = win32Call2 W32_SelectObject dc old
    let _ = win32Call2 W32_ReleaseDC app.hwnd dc
    ptrRead32 sz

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
/// Accelerators (if a table is set) fire first; then IsDialogMessage gives
/// the window standard dialog keyboard behavior — Tab/Shift+Tab move focus
/// between WS_TABSTOP controls in creation order, arrows walk radio groups,
/// Alt+mnemonic jumps to &-labelled controls, Enter presses the default
/// button. Controls keep the keys they want via WM_GETDLGCODE.
let runUI () : unit =
    let m = win32Scratch () + 64
    let mutable running = true
    while running do
        let got = win32Call4 W32_GetMessageA m 0 0 0
        if got = 0 then running <- false
        else
            let acc =
                if app.haccel <> 0 then
                    win32Call3 W32_TranslateAcceleratorA app.hwnd app.haccel m
                else 0
            if acc = 0 then
                if win32Call2 W32_IsDialogMessageA app.hwnd m = 0 then
                    let _ = win32Call1 W32_TranslateMessage m
                    let _ = win32Call1 W32_DispatchMessageA m
                    ()
