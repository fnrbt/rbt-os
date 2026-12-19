/// Retained Win32 controls and a double-buffered custom-paint area.
[<AutoOpen>]
module Win32UI

#nowarn "9"

open System
open System.Collections.Generic
open System.ComponentModel
open System.Runtime.ExceptionServices
open System.Runtime.InteropServices
open System.Threading
open Microsoft.FSharp.NativeInterop

[<Literal>]
let private windowClass = "fscui"

// Windows keeps the registered delegate alive via Win32.registerWindowClass.
// Each window owns its own managed handlers; destroying a modal releases its
// closures without disturbing the main window's registrations.
type private WindowState(isDialog: bool) =
    member _.IsDialog = isDialog
    member val Commands = Dictionary<struct (int * int), struct (nativeint * (nativeint -> unit))>()
    member val Scrolls = Dictionary<nativeint, nativeint -> unit>()
    member val Notifications = Dictionary<struct (nativeint * int), nativeint -> int>()
    member val NextId = 100 with get, set
    member val FirstTabStop = 0n with get, set
    member val DefaultButton = 0 with get, set
    member val ModalResult = 0 with get, set
    member val Paint = None : (nativeint -> unit) option with get, set
    member val Tick = ignore : unit -> unit with get, set
    member val Resize = fun (_: int) (_: int) -> () with get, set

let private windows = Dictionary<nativeint, WindowState>()
type App =
    { mutable hwnd: nativeint
      mutable inst: nativeint
      mutable font: nativeint }

let app = { hwnd = 0n; inst = 0n; font = 0n }
let private currentWindow () = windows.[app.hwnd]
let mutable private rootHwnd = 0n
let mutable private selfWrite = 0
let mutable private haccel = 0n
let mutable private onPostedValue = ignore : int -> unit
let mutable private callbackFailure = None : ExceptionDispatchInfo option
// Serializes posting to the root with clearing its HWND during WM_DESTROY.
let private marshalGate = obj ()

let internal mkId () =
    let state = currentWindow ()
    let id = state.NextId
    state.NextId <- id + 1
    id

let internal registerCommand id code ctrl handler =
    (currentWindow ()).Commands.[struct (id, code)] <- struct (ctrl, handler)

let internal setAccelerators table = haccel <- table

let private nativeError () = Win32Exception(Marshal.GetLastPInvokeError())

let private rectSize (rect: nativeint) =
    struct (ptrRead32 (rect + 8n) - ptrRead32 rect,
            ptrRead32 (rect + 12n) - ptrRead32 (rect + 4n))

let clientSize hwnd =
    let rect = NativePtr.stackalloc<int> 4 |> NativePtr.toNativeInt
    if W32_GetClientRect hwnd rect = 0 then raise (nativeError ())
    rectSize rect

let internal windowBounds hwnd =
    let rect = NativePtr.stackalloc<int> 4 |> NativePtr.toNativeInt
    if W32_GetWindowRect hwnd rect = 0 then raise (nativeError ())
    let struct (w, h) = rectSize rect
    struct (ptrRead32 rect, ptrRead32 (rect + 4n), w, h)

let rec private writeUnsignedDigits (buf: nativeint) (pos: int) (n: uint32) =
    if n >= 10u then
        let p = writeUnsignedDigits buf pos (n / 10u)
        ptrWrite8 (buf + nativeint p) (48 + int (n % 10u))
        p + 1
    else
        ptrWrite8 (buf + nativeint pos) (48 + int n)
        pos + 1

/// Write the decimal digits of a nonnegative integer; return the next position.
let writeDigits buf pos (n: int) = writeUnsignedDigits buf pos (uint32 n)

let private formatInto buf (n: int) =
    let length =
        if n < 0 then
            ptrWrite8 buf 45
            writeUnsignedDigits buf 1 (uint32 (-(int64 n)))
        else writeDigits buf 0 n
    ptrWrite8 (buf + nativeint length) 0
    length

/// Format an integer as NUL-terminated ASCII in the thread's scratch buffer.
let formatInt n =
    let buf = win32Scratch () + 400n
    formatInto buf n |> ignore
    buf

// SetWindowText sends the edit's EN_CHANGE synchronously. Guard only the
// native call, and restore the depth even if it fails or calls us recursively.
let setText (ctrl: nativeint) (text: string) =
    selfWrite <- selfWrite + 1
    try W32_SetWindowTextA ctrl text |> ignore
    finally selfWrite <- selfWrite - 1

let setTextPtr (ctrl: nativeint) (buf: nativeint) =
    selfWrite <- selfWrite + 1
    try W32_SetWindowTextPtrA ctrl buf |> ignore
    finally selfWrite <- selfWrite - 1

let setInt ctrl n =
    let buf = NativePtr.stackalloc<byte> 12 |> NativePtr.toNativeInt
    formatInto buf n |> ignore
    setTextPtr ctrl buf

let private readText length read =
    if length <= 0 then ""
    else
        let capacity = length + 1
        if capacity <= 512 then
            let p = NativePtr.stackalloc<byte> capacity |> NativePtr.toNativeInt
            let count = read p capacity
            if count <= 0 then "" else readAnsiN p count
        else
            let p = Marshal.AllocHGlobal capacity
            try
                let count = read p capacity
                if count <= 0 then "" else readAnsiN p count
            finally Marshal.FreeHGlobal p

/// Read the full ANSI control caption or edit text as a managed string.
let getText ctrl = readText (W32_GetWindowTextLengthA ctrl) (W32_GetWindowTextA ctrl)

/// Read the leading (optionally signed) integer, skipping nonnumeric prefix text.
let getInt ctrl =
    let buf = NativePtr.stackalloc<byte> 40 |> NativePtr.toNativeInt
    let length = W32_GetWindowTextA ctrl buf 40
    let mutable i = 0
    let digit c = c >= 48 && c <= 57
    while i < length && (let c = ptrRead8 (buf + nativeint i) in c <> 45 && not (digit c)) do
        i <- i + 1
    let negative = i < length && ptrRead8 (buf + nativeint i) = 45
    if negative then i <- i + 1
    let mutable value = 0
    while i < length && digit (ptrRead8 (buf + nativeint i)) do
        value <- value * 10 + ptrRead8 (buf + nativeint i) - 48
        i <- i + 1
    if negative then -value else value

let private paintWindow hwnd paint =
    // PAINTSTRUCT is 64 bytes on these x86 projects. It and the RECT in
    // clientSize must be local: a paint handler can dispatch another message.
    let ps = NativePtr.stackalloc<int> 16 |> NativePtr.toNativeInt
    let hdc = W32_BeginPaint hwnd ps
    if hdc = 0n then raise (nativeError ())
    try
        let struct (width, height) = clientSize hwnd
        if width > 0 && height > 0 then
            let memDC = W32_CreateCompatibleDC hdc
            if memDC = 0n then raise (nativeError ())
            try
                let bitmap = W32_CreateCompatibleBitmap hdc width height
                if bitmap = 0n then raise (nativeError ())
                try
                    let old = W32_SelectObject memDC bitmap
                    if old = 0n then raise (nativeError ())
                    try
                        paint memDC
                        W32_BitBlt hdc 0 0 width height memDC 0 0 0x00CC0020u |> ignore
                    finally W32_SelectObject memDC old |> ignore
                finally W32_DeleteObject bitmap |> ignore
            finally W32_DeleteDC memDC |> ignore
    finally W32_EndPaint hwnd ps |> ignore

let private handleMessage hwnd msg wparam lparam =
    let defaultResult () = W32_DefWindowProcA hwnd msg wparam lparam
    // WM_NOTIFYFORMAT: the A notification layouts below require NFR_ANSI.
    if msg = 0x55u then 1n
    else
        match windows.TryGetValue hwnd with
        | false, _ -> defaultResult ()
        | true, state ->
            if msg = WM_DESTROY then
                if hwnd = rootHwnd then
                    lock marshalGate (fun () -> rootHwnd <- 0n)
                    W32_PostQuitMessage 0 |> ignore
                elif state.IsDialog && state.ModalResult = 0 then
                    state.ModalResult <- 2
                0n
            elif msg = 0x82u then // WM_NCDESTROY
                windows.Remove hwnd |> ignore
                defaultResult ()
            elif callbackFailure.IsSome then defaultResult ()
            elif msg = 0x10u && state.IsDialog then // WM_CLOSE
                state.ModalResult <- 2
                0n
            elif msg = WM_COMMAND then
                let id = int (wparam &&& 0xFFFFun)
                let code = int ((wparam >>> 16) &&& 0xFFFFun)
                if code = 0x300 && selfWrite > 0 then 0n
                elif state.IsDialog && id = 2 && lparam = 0n then // IDCANCEL (Esc)
                    state.ModalResult <- 2
                    0n
                else
                    match state.Commands.TryGetValue(struct (id, code)) with
                    | true, struct (ctrl, callback) when ctrl = lparam ->
                        callback lparam
                        0n
                    | _ -> defaultResult ()
            elif msg = 0x400u && state.DefaultButton <> 0 then // DM_GETDEFID
                nativeint (0x534B0000 ||| state.DefaultButton) // DC_HASDEFID + control ID
            elif msg = 0x401u then // DM_SETDEFID
                state.DefaultButton <- int (wparam &&& 0xFFFFun)
                1n
            elif msg = WM_PAINT then
                match state.Paint with
                | Some paint -> paintWindow hwnd paint; 0n
                | None -> defaultResult ()
            elif msg = WM_TIMER && wparam = 1un then
                state.Tick ()
                0n
            elif msg = WM_HSCROLL then
                match state.Scrolls.TryGetValue lparam with
                | true, callback -> callback lparam; 0n
                | _ -> defaultResult ()
            elif msg = WM_NOTIFY && lparam <> 0n then
                // x86 NMHDR: hwndFrom@0, idFrom@4, code@8 (signed LVN/TVN/TCN codes).
                match state.Notifications.TryGetValue(struct (ptrReadNative lparam, ptrRead32 (lparam + 8n))) with
                | true, callback -> nativeint (callback lparam)
                | _ -> defaultResult ()
            elif msg = WM_SIZE then
                state.Resize (int (lparam &&& 0xFFFFn)) (int ((lparam >>> 16) &&& 0xFFFFn))
                0n
            elif msg = WM_APP && hwnd = rootHwnd then
                onPostedValue (int lparam)
                0n
            else defaultResult ()

let private wndProc =
    WndProc(fun hwnd msg wparam lparam ->
        // Managed exceptions must never unwind through the native WndProc.
        // Stop both message loops and rethrow the original error in runUI.
        try handleMessage hwnd msg wparam lparam
        with failure ->
            if callbackFailure.IsNone then callbackFailure <- Some (ExceptionDispatchInfo.Capture failure)
            W32_PostQuitMessage 1 |> ignore
            0n)

let createUIWindow (title: string) (width: int) (height: int) (bg: int) =
    if app.hwnd <> 0n then invalidOp "A main window is already active."
    initCommonControls 0xFFu // ICC_WIN95_CLASSES: bar, list, tree, and tab controls.
    let instance = W32_GetModuleHandleA null
    if instance = 0n then raise (nativeError ())
    let brush = W32_CreateSolidBrush (uint32 bg)
    if brush = 0n then raise (nativeError ())
    try registerWindowClass windowClass instance brush wndProc
    with _ ->
        W32_DeleteObject brush |> ignore
        reraise ()
    // WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN. Show after state is registered.
    let hwnd = W32_CreateWindowExA 0u windowClass title 0x02CF0000u 180 120 width height 0n 0n instance 0n
    if hwnd = 0n then
        let error = nativeError ()
        W32_UnregisterClassA windowClass instance |> ignore
        raise error
    windows.Add(hwnd, WindowState(false))
    app.hwnd <- hwnd
    app.inst <- instance
    app.font <- W32_GetStockObject 17 // DEFAULT_GUI_FONT
    lock marshalGate (fun () -> rootHwnd <- hwnd)
    W32_ShowWindow hwnd 5 |> ignore
    W32_UpdateWindow hwnd |> ignore
    hwnd

/// Create a hidden owned dialog and retarget control creation to it.
let beginDialog (title: string) (width: int) (height: int) =
    let owner = app.hwnd
    let struct (x, y, w, h) = windowBounds owner
    let dx, dy = x + (w - width) / 2, y + (h - height) / 2
    let dlg = W32_CreateWindowExA 0x101u windowClass title 0x80C80000u dx dy width height owner 0n app.inst 0n
    if dlg = 0n then raise (nativeError ())
    windows.Add(dlg, WindowState(true))
    app.hwnd <- dlg
    dlg

let private dispatchMessage msg =
    W32_TranslateMessage msg |> ignore
    W32_DispatchMessageA msg |> ignore

/// Disable the owner and run a nested dialog message loop until dismissed.
let showModal dlg owner =
    let state = windows.[dlg]
    // Full x86 MSG, including the private DWORD, not the old 28-byte prefix.
    let message = NativePtr.stackalloc<int> 8 |> NativePtr.toNativeInt
    let previousFocus = W32_GetFocus ()
    let wasDisabled = W32_EnableWindow owner 0 <> 0
    try
        W32_ShowWindow dlg 5 |> ignore
        if state.FirstTabStop <> 0n then W32_SetFocus state.FirstTabStop |> ignore
        let mutable running = true
        while running && state.ModalResult = 0 do
            let got = W32_GetMessageA message 0n 0u 0u
            if got = -1 then raise (nativeError ())
            elif got = 0 then
                // Preserve the quit code for every enclosing message loop.
                W32_PostQuitMessage (int (ptrReadNative (message + 8n))) |> ignore
                running <- false
            elif W32_IsDialogMessageA dlg message = 0 then dispatchMessage message
        state.ModalResult
    finally
        app.hwnd <- owner
        if not wasDisabled then W32_EnableWindow owner 1 |> ignore
        if windows.ContainsKey dlg then W32_DestroyWindow dlg |> ignore
        if previousFocus <> 0n then W32_SetFocus previousFocus |> ignore

let closeDialog (result: int) = (currentWindow ()).ModalResult <- result

/// Run work on a managed background OS thread. Access controls and the reactive
/// graph only on the UI thread; use postValue to deliver results there.
let startThread (worker: unit -> unit) =
    let thread = Thread(ThreadStart worker, IsBackground = true)
    thread.Start ()
    thread

let postValue (value: int) =
    Monitor.Enter marshalGate
    try
        if rootHwnd <> 0n then W32_PostMessageA rootHwnd WM_APP 0un (nativeint value) |> ignore
    finally Monitor.Exit marshalGate

let onMarshal (f: int -> unit) = onPostedValue <- f
let threadSleep (ms: int) = Thread.Sleep ms

let sendMsg (ctrl: nativeint) (msg: int) (wparam: int) (lparam: nativeint) =
    W32_SendMessageA ctrl (uint32 msg) (unativeint wparam) lparam

let internal createControl cls text exStyle style x y w h id =
    let ctrl = W32_CreateWindowExA exStyle cls text (0x50000000u ||| style) x y w h app.hwnd (nativeint id) app.inst 0n
    if ctrl = 0n then raise (nativeError ())
    let state = currentWindow ()
    if state.FirstTabStop = 0n && (style &&& 0x10000u) <> 0u then state.FirstTabStop <- ctrl
    W32_SendMessageA ctrl WM_SETFONT (unativeint app.font) 1n |> ignore
    ctrl

let private control cls text exStyle style x y w h =
    createControl cls text exStyle style x y w h (mkId ())

let private commandControl cls text exStyle style x y w h code callback =
    let id = mkId ()
    let ctrl = createControl cls text exStyle style x y w h id
    registerCommand id code ctrl callback
    ctrl

let addLabel text x y w h = control "STATIC" text 0u 0u x y w h
let addLabelR text x y w h = control "STATIC" text 0u 2u x y w h // SS_RIGHT

/// A push button, with the first one also acting as the default for Enter.
let addButton text x y w h onClick =
    let state = currentWindow ()
    let id = mkId ()
    let isDefault = state.DefaultButton = 0
    let style = if isDefault then 0x10001u else 0x10000u // WS_TABSTOP | BS_DEFPUSHBUTTON
    let ctrl = createControl "BUTTON" text 0u style x y w h id
    if isDefault then state.DefaultButton <- id
    registerCommand id 0 ctrl onClick // BN_CLICKED
    ctrl

/// Single-line edit: WS_TABSTOP | ES_AUTOHSCROLL with a client edge.
let addEdit text x y w h onChange =
    commandControl "EDIT" text 0x200u 0x810080u x y w h 0x300 onChange

/// Multi-line scrolling edit, accepting Enter rather than the default button.
let addEditML text x y w h onChange =
    commandControl "EDIT" text 0x200u 0xA11044u x y w h 0x300 onChange

let onResize f = (currentWindow ()).Resize <- f
let moveCtrl ctrl x y w h = W32_MoveWindow ctrl x y w h 1 |> ignore

/// Dispose reactive computations serving a control before destroying it.
let destroyCtrl ctrl =
    if W32_DestroyWindow ctrl <> 0 then
        for state in windows.Values do
            state.Scrolls.Remove ctrl |> ignore
            // Dictionary removal during enumeration is supported on .NET.
            for entry in state.Commands do
                let struct (source, _) = entry.Value
                if source = ctrl then
                    let struct (id, _) = entry.Key
                    if id = state.DefaultButton then state.DefaultButton <- 0
                    state.Commands.Remove entry.Key |> ignore
            for entry in state.Notifications do
                let struct (source, _) = entry.Key
                if source = ctrl then state.Notifications.Remove entry.Key |> ignore

let focusedCtrl () = W32_GetFocus ()

/// Read the full selection end (the caret when no text is selected).
let editCaret ed =
    let result = NativePtr.stackalloc<int> 1
    NativePtr.write result 0
    sendMsg ed 0xB0 0 (NativePtr.toNativeInt result) |> ignore // EM_GETSEL
    NativePtr.read result

let editSetCaret ed (pos: int) = sendMsg ed 0xB1 pos (nativeint pos) |> ignore
let showCtrl ctrl = W32_ShowWindow ctrl 5 |> ignore
let hideCtrl ctrl = W32_ShowWindow ctrl 0 |> ignore
let invalidateCtrl ctrl = W32_InvalidateRect ctrl 0n 1 |> ignore
let damageAll () = invalidateCtrl app.hwnd
let paintNow () = W32_UpdateWindow app.hwnd |> ignore

let addCheckbox text x y w h onToggle =
    commandControl "BUTTON" text 0u 0x10003u x y w h 0 onToggle

let isChecked ctrl = int (sendMsg ctrl 0xF0 0 0n) // BM_GETCHECK
let setChecked ctrl value = sendMsg ctrl 0xF1 value 0n |> ignore

let addRadio text x y w h first onSel =
    let group = if first then 0x30000u else 0u // WS_GROUP | WS_TABSTOP
    commandControl "BUTTON" text 0u (9u ||| group) x y w h 0 onSel

let addGroupBox text x y w h = control "BUTTON" text 0u 7u x y w h

let addListbox x y w h onSel =
    commandControl "LISTBOX" "" 0x200u 0xA10001u x y w h 1 onSel

let lbAdd lb text = withAnsi text (fun p -> sendMsg lb 0x180 0 p |> ignore)
let lbInsert lb i text = withAnsi text (fun p -> sendMsg lb 0x181 i p |> ignore)
let lbDelete lb i = sendMsg lb 0x182 i 0n |> ignore
let lbSel lb = int (sendMsg lb 0x188 0 0n)
let lbSetSel lb i = sendMsg lb 0x186 i 0n |> ignore
let lbText lb i buf =
    if sendMsg lb 0x189 i buf = -1n then ptrWrite8 buf 0
let lbItemText lb i =
    readText (int (sendMsg lb 0x18A i 0n)) (fun p _ -> int (sendMsg lb 0x189 i p))

let addCombo x y w h onSel =
    commandControl "COMBOBOX" "" 0u 0x210003u x y w h 1 onSel

let cbAdd cb text = withAnsi text (fun p -> sendMsg cb 0x143 0 p |> ignore)
let cbSel cb = int (sendMsg cb 0x147 0 0n)
let cbSetSel cb i = sendMsg cb 0x14E i 0n |> ignore
let cbText cb i buf =
    if sendMsg cb 0x148 i buf = -1n then ptrWrite8 buf 0
let cbItemText cb i =
    readText (int (sendMsg cb 0x149 i 0n)) (fun p _ -> int (sendMsg cb 0x148 i p))

let addProgress x y w h =
    let ctrl = control "msctls_progress32" "" 0u 0u x y w h
    sendMsg ctrl 0x401 0 (100n <<< 16) |> ignore // PBM_SETRANGE 0..100
    ctrl

let setProgress pb pos = sendMsg pb 0x402 pos 0n |> ignore

let addTrackbar x y w h onChange =
    let ctrl = control "msctls_trackbar32" "" 0u 0x10001u x y w h
    sendMsg ctrl 0x406 1 (100n <<< 16) |> ignore // TBM_SETRANGE 0..100
    (currentWindow ()).Scrolls.[ctrl] <- onChange
    ctrl

let trackPos tb = int (sendMsg tb 0x400 0 0n)
let setTrack tb (pos: int) = sendMsg tb 0x405 1 (nativeint pos) |> ignore

/// Register a handler for a source HWND and signed WM_NOTIFY code.
let onNotify ctrl code handler = (currentWindow ()).Notifications.[struct (ctrl, code)] <- handler

let private listView style x y w h =
    let lv = control "SysListView32" "" 0u style x y w h
    sendMsg lv 0x1036 0x20 0x20n |> ignore // LVS_EX_FULLROWSELECT
    lv

let addListView x y w h = listView 0x81000Du x y w h
// LVS_OWNERDATA: rows are supplied on demand through LVN_GETDISPINFOA.
let addListViewV x y w h = listView 0x81100Du x y w h

let lvAddCol lv idx w (title: string) =
    let item = NativePtr.stackalloc<int> 11
    Span<int>(NativePtr.toVoidPtr item, 11).Clear()
    let p = NativePtr.toNativeInt item
    ptrWrite32 p 0xF // LVCF_FMT | WIDTH | TEXT | SUBITEM
    ptrWrite32 (p + 8n) w
    ptrWrite32 (p + 20n) idx
    withAnsi title (fun text ->
        ptrWriteNative (p + 12n) text
        sendMsg lv 0x101B idx p |> ignore) // LVM_INSERTCOLUMNA

let lvSetCount lv n = sendMsg lv 0x102F n 0n |> ignore
let lvRedraw lv first (last: int) = sendMsg lv 0x1015 first (nativeint last) |> ignore
let lvSelected lv = int (sendMsg lv 0x100C -1 2n) // LVNI_SELECTED

// NMLVDISPINFOA: NMHDR(12) + LVITEMA on x86.
let lvDispItem nm = ptrRead32 (nm + 16n)
let lvDispSub nm = ptrRead32 (nm + 20n)
let lvDispWantsText nm = (ptrRead32 (nm + 12n) &&& 1) <> 0

/// Copy text into the notification's buffer; callers may immediately reuse theirs.
let lvDispSetText nm buf =
    let dst = ptrReadNative (nm + 32n)
    let capacity = ptrRead32 (nm + 36n)
    if dst <> 0n && capacity > 0 then
        let mutable i = 0
        let mutable c = ptrRead8 buf
        while i < capacity - 1 && c <> 0 do
            ptrWrite8 (dst + nativeint i) c
            i <- i + 1
            c <- ptrRead8 (buf + nativeint i)
        ptrWrite8 (dst + nativeint i) 0

let lvDispSetString nm text = withAnsi text (lvDispSetText nm)

let lvChangedItem nm = ptrRead32 (nm + 12n)
let lvChangedSelected nm =
    // NMLISTVIEW: uNewState@20, uOldState@24; LVIS_SELECTED = 2.
    (ptrRead32 (nm + 20n) &&& 2) <> 0 && (ptrRead32 (nm + 24n) &&& 2) = 0

let onPaintArea f = (currentWindow ()).Paint <- Some f

let onTick (ms: int) f =
    if W32_SetTimer app.hwnd 1un (uint32 ms) 0n = 0un then raise (nativeError ())
    (currentWindow ()).Tick <- f

let damage x y w h =
    let rect = NativePtr.stackalloc<int> 4
    NativePtr.set rect 0 x
    NativePtr.set rect 1 y
    NativePtr.set rect 2 (x + w)
    NativePtr.set rect 3 (y + h)
    W32_InvalidateRect app.hwnd (NativePtr.toNativeInt rect) 0 |> ignore

let addTabs x y w h = control "SysTabControl32" "" 0u 0x10000u x y w h

let tabInsert tc idx text =
    let item = NativePtr.stackalloc<int> 7
    Span<int>(NativePtr.toVoidPtr item, 7).Clear()
    let p = NativePtr.toNativeInt item
    ptrWrite32 p 1 // TCIF_TEXT
    withAnsi text (fun caption ->
        ptrWriteNative (p + 12n) caption
        sendMsg tc 0x1307 idx p |> ignore) // TCM_INSERTITEMA

let tabSel tc = int (sendMsg tc 0x130B 0 0n)
let addTree x y w h = control "SysTreeView32" "" 0x200u 0x810007u x y w h

/// Insert a node under parent (0n for a root), returning its native handle.
let treeInsert tv parent text =
    let item = NativePtr.stackalloc<int> 17
    Span<int>(NativePtr.toVoidPtr item, 17).Clear()
    let p = NativePtr.toNativeInt item
    ptrWriteNative p parent
    ptrWriteNative (p + 4n) (-65534n) // TVI_LAST
    ptrWrite32 (p + 8n) 1 // TVIF_TEXT
    withAnsi text (fun caption ->
        ptrWriteNative (p + 24n) caption
        sendMsg tv 0x1100 0 p) // TVM_INSERTITEMA

let treeExpand tv node = sendMsg tv 0x1102 2 node |> ignore
let treeSelected tv = sendMsg tv 0x110A 9 0n // TVGN_CARET

/// Read a node's text into a buffer of at least 128 bytes.
let treeText tv node buf =
    let item = NativePtr.stackalloc<int> 10
    Span<int>(NativePtr.toVoidPtr item, 10).Clear()
    let p = NativePtr.toNativeInt item
    ptrWrite8 buf 0
    ptrWrite32 p 1 // TVIF_TEXT
    ptrWriteNative (p + 4n) node
    ptrWriteNative (p + 16n) buf
    ptrWrite32 (p + 20n) 128
    sendMsg tv 0x1104 0 p |> ignore // TVM_GETITEMA

/// Create a font with the given character height in pixels and GDI weight.
let makeFont height weight italic face =
    W32_CreateFontA (-height) 0 0 0 weight (uint32 italic) 0u 0u 1u 0u 0u 0u 0u face

let setFont ctrl (font: nativeint) = W32_SendMessageA ctrl WM_SETFONT (unativeint font) 1n |> ignore

/// Measure text in the app's default GUI font.
let textWidth (text: string) =
    let hwnd = app.hwnd
    let dc = W32_GetDC hwnd
    if dc = 0n then raise (nativeError ())
    let size = NativePtr.stackalloc<int> 2 |> NativePtr.toNativeInt
    let old = W32_SelectObject dc app.font
    try
        withAnsi text (fun p ->
            if W32_GetTextExtentPoint32A dc p (ansiByteLength p) size = 0 then raise (nativeError ()))
        ptrRead32 size
    finally
        W32_SelectObject dc old |> ignore
        W32_ReleaseDC hwnd dc |> ignore

let drawInt hdc x y color n =
    let buf = NativePtr.stackalloc<byte> 12 |> NativePtr.toNativeInt
    let length = formatInto buf n
    W32_SetBkMode hdc 1 |> ignore // TRANSPARENT
    W32_SetTextColor hdc (uint32 color) |> ignore
    W32_TextOutA hdc x y buf length |> ignore

/// Blocking root loop: accelerators first, then native dialog keyboard handling.
let runUI () =
    let main = app.hwnd
    let message = NativePtr.stackalloc<int> 8 |> NativePtr.toNativeInt
    try
        let mutable running = true
        while running do
            let got = W32_GetMessageA message 0n 0u 0u
            if got = -1 then raise (nativeError ())
            elif got = 0 then running <- false
            else
                let handled = haccel <> 0n && W32_TranslateAcceleratorA main haccel message <> 0
                if not handled && W32_IsDialogMessageA main message = 0 then dispatchMessage message
    finally
        lock marshalGate (fun () -> rootHwnd <- 0n)
        if windows.ContainsKey main then W32_DestroyWindow main |> ignore
        if haccel <> 0n then W32_DestroyAcceleratorTable haccel |> ignore
        W32_UnregisterClassA windowClass app.inst |> ignore
        app.hwnd <- 0n
        haccel <- 0n
        onPostedValue <- ignore
    match callbackFailure with
    | Some failure -> callbackFailure <- None; failure.Throw ()
    | None -> ()
