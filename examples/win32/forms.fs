/// A VB6-flavored forms layer over win32ui: named controls created in source
/// order, creation-time event handlers, and the official Windows layout
/// metrics baked in — controls land on an advancing layout cursor with
/// correct sizes and spacing, so a form looks like a native Windows dialog
/// without any pixel math. (The numbers are the Windows UX Guide dialog
/// metrics at 96 dpi: 7/11 px spacing, 75x23 buttons, 23 px text boxes.)
///
/// Compile order: reactive.fs  win32ui.fs  forms.fs  <program>.fs
[<AutoOpen>]
module Forms

// ---- Windows UX layout metrics (96 dpi, derived from dialog units) ----
let formMargin = 11      // dialog edge margin            (7 DLU)
let gapRelated = 7       // between related controls      (4 DLU)
let gapUnrelated = 11    // between groups of controls    (7 DLU)
let btnW = 75            // command button                (50x14 DLU)
let btnH = 23
let editH = 23           // text box height               (14 DLU)
let lblH = 13            // static label height           (8 DLU)
let chkH = 17            // check box / radio row height
let lblGap = 5           // label-to-field gap            (3 DLU)
let rowH = 13            // list box item row height (DEFAULT_GUI_FONT)

type Form = {
    hwnd: int
    mutable cx: int          // layout cursor
    mutable cy: int
    mutable labelW: int      // label column width for field rows
    mutable bodyW: int       // current usable width
    mutable fullW: int       // full usable width (client - 2 margins)
    mutable sbar: int        // status bar hwnd (0 = none)
    mutable menuH: int       // menu bar handle (0 = none)
    mutable userSize: int -> int -> unit
}

// Private arena for structs that outlive the 1KB shared scratch buffer:
// the ACCEL table, common-dialog structs, etc.
let mutable private formsArena = 0
let private arenaInit () : unit =
    if formsArena = 0 then
        formsArena <- win32Call4 W32_VirtualAlloc 0 16384 0x3000 4
// ACCEL entries (fVirt:byte, pad, key:u16, cmd:u16, pad = 8 bytes laid out as
// WORD-aligned {BYTE,WORD,WORD} = 6 bytes; we write the packed 6-byte form)
let mutable private accelCount = 0
let private accelBase () : int = formsArena    // up to 64 entries * 6 = 384 B

// A bold heading font (16 px, weight 700), created once per process.
let mutable headingFontH = 0
let mutable monoFontH = 0

/// Create the form window (VB6: a Form). Width is the outer width; height is
/// a working height — call fitForm at the end to shrink-wrap the content.
let newForm (title: string) (width: int) (height: int) : Form =
    arenaInit ()
    let h = createUIWindow title width height (rgb 240 240 240)
    if headingFontH = 0 then
        headingFontH <- makeFont 16 700 0 "Segoe UI"
        monoFontH <- makeFont 13 400 0 "Consolas"
    let rc = win32Scratch () + 920
    let _ = win32Call2 W32_GetClientRect h rc
    let cw = ptrRead32 (rc + 8)
    { hwnd = h; cx = formMargin; cy = formMargin
      labelW = 60; bodyW = cw - 2 * formMargin; fullW = cw - 2 * formMargin
      sbar = 0; menuH = 0; userSize = (fun _ _ -> ()) }

// ---- vertical-stack controls ----

/// Full-width static text (VB6: Label).
let label (f: Form) (text: string) : int =
    let c = addLabel text f.cx f.cy f.bodyW lblH
    f.cy <- f.cy + lblH + gapRelated
    c

/// Caption + text box on one row (VB6: Label + TextBox), no change handler.
let textBox (f: Form) (caption: string) : int =
    let _ = addLabel caption f.cx (f.cy + 4) f.labelW lblH
    let e = addEdit "" (f.cx + f.labelW + lblGap) f.cy
                    (f.bodyW - f.labelW - lblGap) editH (fun _ -> ())
    f.cy <- f.cy + editH + gapRelated
    e

/// Caption + text box with a Change handler (receives the edit hwnd).
let textBoxOn (f: Form) (caption: string) (onChange: int -> unit) : int =
    let _ = addLabel caption f.cx (f.cy + 4) f.labelW lblH
    let e = addEdit "" (f.cx + f.labelW + lblGap) f.cy
                    (f.bodyW - f.labelW - lblGap) editH onChange
    f.cy <- f.cy + editH + gapRelated
    e

/// Check box (VB6: CheckBox). Handler receives the control hwnd; read state
/// with isChecked.
let checkBox (f: Form) (caption: string) (onClick: int -> unit) : int =
    let c = addCheckbox caption f.cx f.cy f.bodyW chkH onClick
    f.cy <- f.cy + chkH + gapRelated
    c

/// Caption + drop-down list (VB6: ComboBox, style 2). Fill with cbAdd.
let comboBox (f: Form) (caption: string) (onSel: int -> unit) : int =
    let _ = addLabel caption f.cx (f.cy + 4) f.labelW lblH
    let c = addCombo (f.cx + f.labelW + lblGap) f.cy
                     (f.bodyW - f.labelW - lblGap) 200 onSel
    f.cy <- f.cy + editH + gapRelated
    c

/// List box, `rows` item rows tall (VB6: ListBox). Fill with lbAdd.
let listBox (f: Form) (rows: int) (onSel: int -> unit) : int =
    let hh = rows * rowH + 4
    let c = addListbox f.cx f.cy f.bodyW hh onSel
    f.cy <- f.cy + hh + gapRelated
    c

/// Command button at the cursor, flowing left to right (VB6: CommandButton).
/// Width follows the UX rule "75 px minimum, grow to fit the caption" — the
/// caption is measured and padded, so "&Create" and "Save && Close" both look
/// right without a manual width. Follow a run of buttons with endRow.
let button (f: Form) (caption: string) (onClick: int -> unit) : int =
    // strip a single & (mnemonic marker) before measuring
    let textW = textWidth caption
    let w =
        let want = textW + 22       // ~11 px padding each side
        if want < btnW then btnW else want
    let b = addButton caption f.cx f.cy w btnH onClick
    f.cx <- f.cx + w + gapRelated
    b

/// A bold section heading (VB6: a Label with a bigger/bold font), full width.
let heading (f: Form) (text: string) : int =
    let c = addLabel text f.cx f.cy f.bodyW (lblH + 4)
    setFont c headingFontH
    f.cy <- f.cy + lblH + 4 + gapRelated
    c

/// A multi-line text area, `rows` lines tall (VB6: a multi-line TextBox).
let textArea (f: Form) (rows: int) (onChange: int -> unit) : int =
    let hh = rows * (lblH + 3) + 6
    let c = addEditML "" f.cx f.cy f.bodyW hh onChange
    f.cy <- f.cy + hh + gapRelated
    c

/// End a flowed row (e.g. of buttons): cursor returns to the left margin on
/// the next row.
let endRow (f: Form) : unit =
    f.cx <- formMargin
    f.cy <- f.cy + btnH + gapRelated

/// Extra vertical space between unrelated groups.
let spacer (f: Form) : unit =
    f.cy <- f.cy + (gapUnrelated - gapRelated)

// ---- two-column sections (e.g. a list on the left, fields on the right) ----

/// Remember where a column section starts.
let colStart (f: Form) : int = f.cy

/// Lay out the left column, `w` wide, starting at `top`.
let colLeft (f: Form) (w: int) (top: int) : unit =
    f.cx <- formMargin
    f.cy <- top
    f.bodyW <- w

/// Lay out the right column (everything right of a `leftW`-wide left column).
let colRight (f: Form) (leftW: int) (top: int) : unit =
    f.cx <- formMargin + leftW + gapUnrelated
    f.cy <- top
    f.bodyW <- f.fullW - leftW - gapUnrelated

/// Close the column section; `bottom` is the lower of the two column ends.
let colEnd (f: Form) (bottom: int) : unit =
    f.cx <- formMargin
    f.cy <- bottom
    f.bodyW <- f.fullW

// ---- menu bar (VB6: Menu Editor) ----

let private formMkId () : int =
    let id = app.nextId
    app.nextId <- id + 1
    id

/// Start the menu bar.
let menuBar (f: Form) : unit =
    f.menuH <- win32Call0 W32_CreateMenu

/// Add a top-level menu (e.g. "&File"); returns the popup handle.
let menu (f: Form) (caption: string) : int =
    let p = win32Call0 W32_CreatePopupMenu
    let _ = win32Call4 W32_AppendMenuA f.menuH 0x10 p (strData caption)   // MF_POPUP
    p

/// Add a click-able item to a popup. Menu WM_COMMANDs carry notification
/// code 0 and lParam 0, so they ride the existing (id, 0) dispatch.
let menuItem (popup: int) (caption: string) (onClick: unit -> unit) : unit =
    let id = formMkId ()
    let _ = win32Call4 W32_AppendMenuA popup 0 id (strData caption)       // MF_STRING
    app.cmds <- CmdCons (id, 0, (fun _ -> onClick ()), app.cmds)

let menuSep (popup: int) : unit =
    let _ = win32Call4 W32_AppendMenuA popup 0x800 0 0                    // MF_SEPARATOR
    ()

/// Register a Ctrl+<letter> accelerator (vk = uppercase ASCII, e.g. 83 'S')
/// firing the given command id. The table is built when the form runs.
let private addAccel (vk: int) (cmd: int) : unit =
    let p = accelBase () + accelCount * 6
    ptrWrite8 p 0x09                  // FVIRTKEY | FCONTROL
    ptrWrite8 (p + 1) 0
    ptrWrite16 (p + 2) vk
    ptrWrite16 (p + 4) cmd
    accelCount <- accelCount + 1

/// A menu item with a Ctrl+key accelerator. Put the shortcut in the caption
/// after a tab, the VB6/Windows way: menuItemA mFile "&Save\tCtrl+S" 83 h.
/// Accelerator WM_COMMANDs arrive with notification code 1, menu clicks with
/// 0 — both are registered, one handler.
let menuItemA (popup: int) (caption: string) (vk: int) (onClick: unit -> unit) : unit =
    let id = formMkId ()
    let _ = win32Call4 W32_AppendMenuA popup 0 id (strData caption)
    app.cmds <- CmdCons (id, 0, (fun _ -> onClick ()), app.cmds)
    app.cmds <- CmdCons (id, 1, (fun _ -> onClick ()), app.cmds)
    addAccel vk id

/// A bare Ctrl+key accelerator with no menu item.
let accelCtrl (vk: int) (onFire: unit -> unit) : unit =
    let id = formMkId ()
    app.cmds <- CmdCons (id, 1, (fun _ -> onFire ()), app.cmds)
    addAccel vk id

/// Attach the finished menu bar to the form.
let menuDone (f: Form) : unit =
    let _ = win32Call2 W32_SetMenu f.hwnd f.menuH
    ()

// ---- status bar (VB6: StatusBar) ----

/// Bottom status bar with a size grip. It positions itself; the form
/// forwards WM_SIZE so it stays glued to the bottom edge on resize.
let statusBar (f: Form) (initial: string) : int =
    // WS_CHILD | WS_VISIBLE | SBARS_SIZEGRIP
    let sb = win32Call12 W32_CreateWindowExA 0 (strData "msctls_statusbar32")
                 (strData initial) 0x50000100 0 0 0 0 f.hwnd (formMkId ()) (app.inst) 0
    let _ = sendMsg sb 0x30 (app.font) 1     // WM_SETFONT
    f.sbar <- sb
    onResize (fun w h ->
        let _ = sendMsg sb 5 0 0             // forward WM_SIZE: it re-docks
        f.userSize w h)
    sb

/// Resize handler for the form body (composes with the status bar's docking).
let onFormResize (f: Form) (handler: int -> int -> unit) : unit =
    f.userSize <- handler

let setStatus (f: Form) (text: string) : unit =
    if f.sbar <> 0 then setText f.sbar text

let setStatusPtr (f: Form) (buf: int) : unit =
    if f.sbar <> 0 then setTextPtr f.sbar buf

// ---- form finishing ----

/// Shrink-wrap the window height around the content laid out so far
/// (plus the status bar, if any).
let fitForm (f: Form) : unit =
    let rc = win32Scratch () + 920
    let _ = win32Call2 W32_GetClientRect f.hwnd rc
    let clientH = ptrRead32 (rc + 12)
    let wr = win32Scratch () + 940
    let _ = win32Call2 W32_GetWindowRect f.hwnd wr
    let ox = ptrRead32 (wr + 0)
    let oy = ptrRead32 (wr + 4)
    let outerW = ptrRead32 (wr + 8) - ox
    let outerH = ptrRead32 (wr + 12) - oy
    let sbH = if f.sbar <> 0 then 22 else 0
    let wantClient = f.cy - gapRelated + formMargin + sbH
    moveCtrl f.hwnd ox oy outerW (outerH - clientH + wantClient)

// ---- common dialogs (VB6: CommonDialog) ----

/// Copy a literal's bytes to dst (no NUL); returns the address past them.
let private copyAt (dst: int) (s: string) : int =
    let n = String.length s
    let mutable i = 0
    while i < n do
        ptrWrite8 (dst + i) (int s.[i])
        i <- i + 1
    dst + n

/// GetOpenFileNameA / GetSaveFileNameA. Returns a pointer to the chosen
/// NUL-terminated path, or 0 if the user cancelled. The path buffer is
/// reused across calls — copy it out if you keep it.
let private fileDlg (f: Form) (save: bool) (filterDesc: string) (filterPat: string) (defExt: string) : int =
    let ofn = formsArena + 512
    let path = formsArena + 640      // 260 bytes
    let filt = formsArena + 928
    // filter: "desc\0pattern\0\0"
    let e1 = copyAt filt filterDesc
    ptrWrite8 e1 0
    let e2 = copyAt (e1 + 1) filterPat
    ptrWrite8 e2 0
    ptrWrite8 (e2 + 1) 0
    ptrWrite8 path 0                 // no initial filename
    let mutable z = 0
    while z < 88 do
        ptrWrite8 (ofn + z) 0
        z <- z + 1
    ptrWrite32 ofn 88                // lStructSize: full OPENFILENAMEA. The
                                     // legacy 76 sends wine down an old dialog
                                     // template path that page-faults.
    ptrWrite32 (ofn + 4) f.hwnd
    ptrWrite32 (ofn + 12) filt       // lpstrFilter
    ptrWrite32 (ofn + 24) path       // lpstrFile
    ptrWrite32 (ofn + 28) 260        // nMaxFile
    // OFN_EXPLORER (0x80000) forces the modern shell dialog; + OVERWRITEPROMPT
    // (save) or FILEMUSTEXIST (open).
    ptrWrite32 (ofn + 48) (if save then 0x80002 else 0x81000)
    ptrWrite32 (ofn + 56) (strData defExt)
    let ok =
        if save then win32Call1 W32_GetSaveFileNameA ofn
        else win32Call1 W32_GetOpenFileNameA ofn
    if ok <> 0 then path else 0

let openFileDlg (f: Form) (filterDesc: string) (filterPat: string) (defExt: string) : int =
    fileDlg f false filterDesc filterPat defExt

let saveFileDlg (f: Form) (filterDesc: string) (filterPat: string) (defExt: string) : int =
    fileDlg f true filterDesc filterPat defExt

// ---- whole-buffer file I/O ----

/// Write n bytes from buf to the file at path (raw ptr); true on success.
let fileWrite (path: int) (buf: int) (n: int) : bool =
    // GENERIC_WRITE, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL
    let h = win32Call7 W32_CreateFileA path 0x40000000 0 0 2 0x80 0
    if h = -1 then false
    else
        let outp = formsArena + 1216
        let ok = win32Call5 W32_WriteFile h buf n outp 0
        let _ = win32Call1 W32_CloseHandle h
        ok <> 0

/// Read up to maxn bytes into buf; returns bytes read, -1 if no such file.
let fileRead (path: int) (buf: int) (maxn: int) : int =
    // GENERIC_READ, OPEN_EXISTING
    let h = win32Call7 W32_CreateFileA path 0x80000000 1 0 3 0x80 0
    if h = -1 then -1
    else
        let outp = formsArena + 1216
        let _ = win32Call5 W32_ReadFile h buf maxn outp 0
        let _ = win32Call1 W32_CloseHandle h
        let n = ptrRead32 outp
        n

// ---- INI settings (VB6 era's registry) ----
// NOTE: a bare filename goes to the WINDOWS directory; keep a path prefix
// (".\\name.ini" is relative to the working directory).

/// Read [section] key into out (NUL-terminated); returns the value length.
let iniRead (file: string) (section: string) (key: string) (out: int) (maxn: int) : int =
    win32Call6 W32_GetPrivateProfileStringA (strData section) (strData key) (strData "") out maxn (strData file)

/// Write [section] key = value (value is a raw NUL-terminated ptr).
let iniWritePtr (file: string) (section: string) (key: string) (value: int) : unit =
    let _ = win32Call4 W32_WritePrivateProfileStringA (strData section) (strData key) value (strData file)
    ()

let msgBox (f: Form) (title: string) (text: string) : unit =
    let _ = win32Call4 W32_MessageBoxA f.hwnd (strData text) (strData title) 0
    ()

// ---- modal dialogs (VB6: a second Form shown with vbModal) ----

/// Prompt for a line of text in a modal dialog. Returns a pointer to the
/// entered NUL-terminated string (in the forms arena) on OK, or 0 on Cancel.
/// `initial` pre-fills the edit.
let inputBox (f: Form) (title: string) (prompt: string) (initial: string) : int =
    let owner = f.hwnd
    let dlg = beginDialog title 320 150
    let _ = addLabel prompt formMargin formMargin (320 - 2*formMargin - 16) lblH
    let ed = addEdit initial formMargin (formMargin + lblH + gapRelated)
                     (320 - 2*formMargin - 16) editH (fun _ -> ())
    // buttons right-aligned along the bottom
    let by = 150 - 40 - btnH
    let _ = addButton "OK" (320 - 16 - 2*btnW - gapRelated) by btnW btnH (fun _ ->
        let _ = win32Call3 W32_GetWindowTextA ed (formsArena + 1280) 200
        closeDialog 1)
    let _ = addButton "Cancel" (320 - 16 - btnW) by btnW btnH (fun _ -> closeDialog 2)
    let r = showModal dlg owner
    if r = 1 then formsArena + 1280 else 0

/// A modal Yes/No question. Returns true for Yes.
let confirmBox (f: Form) (title: string) (question: string) : bool =
    let owner = f.hwnd
    let dlg = beginDialog title 320 140
    let _ = addLabel question formMargin formMargin (320 - 2*formMargin - 16) (lblH * 3)
    let by = 140 - 40 - btnH
    let _ = addButton "&Yes" (320 - 16 - 2*btnW - gapRelated) by btnW btnH (fun _ -> closeDialog 1)
    let _ = addButton "&No" (320 - 16 - btnW) by btnW btnH (fun _ -> closeDialog 2)
    showModal dlg owner = 1

let quitApp () : unit =
    let _ = win32Call1 W32_PostQuitMessage 0
    ()

/// Run the message loop (VB6: the implicit one). Builds the accelerator
/// table from any menuItemA/accelCtrl registrations first.
let runForm () : unit =
    if accelCount > 0 then
        app.haccel <- win32Call2 W32_CreateAcceleratorTableA (accelBase ()) accelCount
    runUI ()
