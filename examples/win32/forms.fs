/// VB6-style form layout, menus, and common dialogs over the real Win32 controls.
[<AutoOpen>]
module Forms

#nowarn "9"

open System
open System.Collections.Generic
open System.ComponentModel
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop

// Windows UX layout metrics at 96 dpi, derived from dialog units.
let formMargin = 11
let gapRelated = 7
let gapUnrelated = 11
let btnW = 75
let btnH = 23
let editH = 23
let lblH = 13
let chkH = 17
let lblGap = 5
let rowH = 13

type Form =
    { hwnd: nativeint
      mutable cx: int
      mutable cy: int
      mutable labelW: int
      mutable bodyW: int
      mutable fullW: int
      mutable sbar: nativeint
      mutable menuH: nativeint
      mutable userSize: int -> int -> unit }

let mutable headingFontH = 0n
let mutable monoFontH = 0n
let private accelerators = ResizeArray<struct (int * int)>()

let private nativeError () = Win32Exception(Marshal.GetLastPInvokeError())

/// `width` is the outer width. Lay out the form, then call fitForm to size it vertically.
let newForm (title: string) (width: int) (height: int) =
    let h = createUIWindow title width height (rgb 240 240 240)
    if headingFontH = 0n then
        headingFontH <- makeFont 16 700 0 "Segoe UI"
        monoFontH <- makeFont 13 400 0 "Consolas"
    let struct (cw, _) = clientSize h
    let f =
        { hwnd = h; cx = formMargin; cy = formMargin
          labelW = 60; bodyW = cw - 2 * formMargin; fullW = cw - 2 * formMargin
          sbar = 0n; menuH = 0n; userSize = fun _ _ -> () }
    onResize (fun w h ->
        if f.sbar <> 0n then W32_SendMessageA f.sbar WM_SIZE 0un 0n |> ignore
        f.userSize w h)
    f

// Vertical stack of controls.
let label (f: Form) text =
    let c = addLabel text f.cx f.cy f.bodyW lblH
    f.cy <- f.cy + lblH + gapRelated
    c

let textBoxOn (f: Form) caption onChange =
    addLabel caption f.cx (f.cy + 4) f.labelW lblH |> ignore
    let edit = addEdit "" (f.cx + f.labelW + lblGap) f.cy (f.bodyW - f.labelW - lblGap) editH onChange
    f.cy <- f.cy + editH + gapRelated
    edit

let textBox f caption = textBoxOn f caption ignore

let checkBox (f: Form) caption onClick =
    let ctrl = addCheckbox caption f.cx f.cy f.bodyW chkH onClick
    f.cy <- f.cy + chkH + gapRelated
    ctrl

let comboBox (f: Form) caption onSel =
    addLabel caption f.cx (f.cy + 4) f.labelW lblH |> ignore
    let ctrl = addCombo (f.cx + f.labelW + lblGap) f.cy (f.bodyW - f.labelW - lblGap) 200 onSel
    f.cy <- f.cy + editH + gapRelated
    ctrl

let listBox (f: Form) rows onSel =
    let height = rows * rowH + 4
    let ctrl = addListbox f.cx f.cy f.bodyW height onSel
    f.cy <- f.cy + height + gapRelated
    ctrl

let private visibleCaption (caption: string) =
    let first = caption.IndexOf '&'
    if first < 0 then caption
    else
        let text = StringBuilder(caption.Length).Append(caption, 0, first)
        let mutable i = first
        while i < caption.Length do
            if caption.[i] <> '&' then text.Append(caption.[i]) |> ignore
            elif i + 1 < caption.Length && caption.[i + 1] = '&' then
                text.Append('&') |> ignore
                i <- i + 1
            i <- i + 1
        text.ToString ()

/// Buttons flow left to right and grow past the 75 px minimum to fit their caption.
let button (f: Form) caption onClick =
    let w = max btnW (textWidth (visibleCaption caption) + 22)
    let ctrl = addButton caption f.cx f.cy w btnH onClick
    f.cx <- f.cx + w + gapRelated
    ctrl

let heading (f: Form) text =
    let c = addLabel text f.cx f.cy f.bodyW (lblH + 4)
    setFont c headingFontH
    f.cy <- f.cy + lblH + 4 + gapRelated
    c

let textArea (f: Form) rows onChange =
    let h = rows * (lblH + 3) + 6
    let ctrl = addEditML "" f.cx f.cy f.bodyW h onChange
    f.cy <- f.cy + h + gapRelated
    ctrl

let endRow (f: Form) =
    f.cx <- formMargin
    f.cy <- f.cy + btnH + gapRelated

let spacer (f: Form) = f.cy <- f.cy + gapUnrelated - gapRelated

// Two-column layout: pass the saved top to each column, then the lower bottom to colEnd.
let colStart (f: Form) = f.cy

let colLeft (f: Form) w top =
    f.cx <- formMargin
    f.cy <- top
    f.bodyW <- w

let colRight (f: Form) leftW top =
    f.cx <- formMargin + leftW + gapUnrelated
    f.cy <- top
    f.bodyW <- f.fullW - leftW - gapUnrelated

let colEnd (f: Form) bottom =
    f.cx <- formMargin
    f.cy <- bottom
    f.bodyW <- f.fullW

let menuBar (f: Form) =
    f.menuH <- W32_CreateMenu ()
    if f.menuH = 0n then raise (nativeError ())

let private appendMenu menu flags item caption =
    if W32_AppendMenuA menu flags item caption = 0 then raise (nativeError ())

let menu (f: Form) caption =
    let popup = W32_CreatePopupMenu ()
    if popup = 0n then raise (nativeError ())
    appendMenu f.menuH 0x10u (unativeint popup) caption // MF_POPUP
    popup

let menuItem popup caption (onClick: unit -> unit) =
    let id = mkId ()
    appendMenu popup 0u (unativeint id) caption
    registerCommand id 0 0n (fun _ -> onClick ())

let menuSep popup = appendMenu popup 0x800u 0un null // MF_SEPARATOR

/// Ctrl+key menu command (put the shortcut caption after a tab).
let menuItemA popup caption vk (onClick: unit -> unit) =
    let id = mkId ()
    appendMenu popup 0u (unativeint id) caption
    let handler _ = onClick ()
    registerCommand id 0 0n handler // menu
    registerCommand id 1 0n handler // accelerator
    accelerators.Add(struct (vk, id))

let accelCtrl vk (onFire: unit -> unit) =
    let id = mkId ()
    registerCommand id 1 0n (fun _ -> onFire ())
    accelerators.Add(struct (vk, id))

let menuDone (f: Form) =
    if W32_SetMenu f.hwnd f.menuH = 0 then raise (nativeError ())

/// Status bar with a size grip. WM_SIZE keeps it docked to the bottom.
let statusBar (f: Form) initial =
    let ctrl = W32_CreateWindowExA 0u "msctls_statusbar32" initial 0x50000100u 0 0 0 0 f.hwnd (nativeint (mkId ())) app.inst 0n
    if ctrl = 0n then raise (nativeError ())
    setFont ctrl app.font
    f.sbar <- ctrl
    ctrl

let onFormResize (f: Form) handler = f.userSize <- handler

let setStatus (f: Form) text =
    if f.sbar <> 0n then setText f.sbar text

let setStatusPtr (f: Form) buf =
    if f.sbar <> 0n then setTextPtr f.sbar buf

let fitForm (f: Form) =
    let struct (_, clientH) = clientSize f.hwnd
    let struct (x, y, outerW, outerH) = windowBounds f.hwnd
    let statusH =
        if f.sbar = 0n then 0
        else let struct (_, _, _, h) = windowBounds f.sbar in h
    let wantClient = f.cy - gapRelated + formMargin + statusH
    moveCtrl f.hwnd x y outerW (outerH - clientH + wantClient)

// OPENFILENAMEA contains pointers, so this layout is for the x86 sample projects.
let private fileDlg (f: Form) save (filterDesc: string) (filterPat: string) defExt =
    let capacity = 260
    let path = NativePtr.stackalloc<byte> capacity |> NativePtr.toNativeInt
    let fields = NativePtr.stackalloc<int> 22
    Span<int>(NativePtr.toVoidPtr fields, 22).Clear()
    let ofn = NativePtr.toNativeInt fields
    ptrWrite8 path 0
    ptrWrite32 ofn 88 // Full OPENFILENAMEA, including the reserved/extended fields.
    ptrWriteNative (ofn + 4n) f.hwnd
    ptrWriteNative (ofn + 24n) path
    ptrWrite32 (ofn + 28n) capacity
    // OFN_EXPLORER | OFN_NOCHANGEDIR plus OFN_OVERWRITEPROMPT / OFN_FILEMUSTEXIST.
    ptrWrite32 (ofn + 48n) (if save then 0x8000A else 0x81008)
    withAnsi (filterDesc + "\000" + filterPat + "\000") (fun filter ->
        withAnsi defExt (fun ext ->
            ptrWriteNative (ofn + 12n) filter
            ptrWriteNative (ofn + 56n) ext
            let ok = if save then W32_GetSaveFileNameA ofn else W32_GetOpenFileNameA ofn
            if ok <> 0 then Some (readAnsi path) else None))

/// Select an existing file, or None on cancellation.
let openFileDlg f filterDesc filterPat defExt = fileDlg f false filterDesc filterPat defExt

/// Select a destination with overwrite confirmation, or None on cancellation.
let saveFileDlg f filterDesc filterPat defExt = fileDlg f true filterDesc filterPat defExt

/// Write the complete native buffer to the file at the NUL-terminated ANSI path.
let fileWrite path buf (n: int) =
    let handle = W32_CreateFilePtrA path 0x40000000u 0u 0n 2u 0x80u 0n
    if handle = -1n then false
    else
        let count = NativePtr.stackalloc<int> 1
        try W32_WriteFile handle buf (uint32 n) (NativePtr.toNativeInt count) 0n <> 0 && NativePtr.read count = n
        finally W32_CloseHandle handle |> ignore

/// Read up to maxn bytes into the native buffer. Return -1 on failure.
let fileRead path buf (maxn: int) =
    let handle = W32_CreateFilePtrA path 0x80000000u 1u 0n 3u 0x80u 0n
    if handle = -1n then -1
    else
        let count = NativePtr.stackalloc<int> 1
        try
            if W32_ReadFile handle buf (uint32 maxn) (NativePtr.toNativeInt count) 0n = 0 then -1
            else NativePtr.read count
        finally W32_CloseHandle handle |> ignore

// Win32 profile APIs treat bare filenames as relative to the Windows directory.
let iniRead file section key buf (maxn: int) =
    int (W32_GetPrivateProfileStringA section key "" buf (uint32 maxn) file)

let iniWritePtr file section key value =
    W32_WritePrivateProfileStringPtrA section key value file |> ignore

let iniWrite file section key value =
    W32_WritePrivateProfileStringA section key value file |> ignore

let iniValue file section key =
    let local = NativePtr.stackalloc<byte> 512 |> NativePtr.toNativeInt
    let read p capacity = iniRead file section key p capacity
    let count = read local 512
    if count < 511 then readAnsiN local count
    else
        // A profile is limited to 32K on these Windows APIs.
        let buffer = Marshal.AllocHGlobal 32768
        try readAnsiN buffer (read buffer 32768)
        finally Marshal.FreeHGlobal buffer

let msgBox (f: Form) title text = W32_MessageBoxA f.hwnd text title 0u |> ignore

/// Prompt for a line of text. Return None if the user cancels.
let inputBox (f: Form) title prompt initial =
    let dlg = beginDialog title 320 150
    let bodyW = 320 - 2 * formMargin - 16
    addLabel prompt formMargin formMargin bodyW lblH |> ignore
    let edit = addEdit initial formMargin (formMargin + lblH + gapRelated) bodyW editH ignore
    let y = 150 - 40 - btnH
    let mutable text = ""
    addButton "OK" (320 - 16 - 2 * btnW - gapRelated) y btnW btnH (fun _ ->
        text <- getText edit
        closeDialog 1) |> ignore
    addButton "Cancel" (320 - 16 - btnW) y btnW btnH (fun _ -> closeDialog 2) |> ignore
    if showModal dlg f.hwnd = 1 then Some text else None

let confirmBox (f: Form) title question =
    let dlg = beginDialog title 320 140
    addLabel question formMargin formMargin (320 - 2 * formMargin - 16) (lblH * 3) |> ignore
    let y = 140 - 40 - btnH
    addButton "&Yes" (320 - 16 - 2 * btnW - gapRelated) y btnW btnH (fun _ -> closeDialog 1) |> ignore
    addButton "&No" (320 - 16 - btnW) y btnW btnH (fun _ -> closeDialog 2) |> ignore
    showModal dlg f.hwnd = 1

let quitApp () = W32_PostQuitMessage 0

/// Build a Win32 accelerator table and run the root window's message loop.
let runForm () =
    try
        if accelerators.Count > 0 then
            // ACCEL uses WORD alignment: { BYTE fVirt; WORD key; WORD cmd; }.
            let entries = NativePtr.stackalloc<byte> (6 * accelerators.Count) |> NativePtr.toNativeInt
            for i = 0 to accelerators.Count - 1 do
                let struct (vk, command) = accelerators.[i]
                let p = entries + nativeint (6 * i)
                ptrWrite8 p 0x09 // FVIRTKEY | FCONTROL
                ptrWrite8 (p + 1n) 0
                ptrWrite16 (p + 2n) vk
                ptrWrite16 (p + 4n) command
            let table = W32_CreateAcceleratorTableA entries accelerators.Count
            if table = 0n then raise (nativeError ())
            setAccelerators table
        runUI ()
    finally
        accelerators.Clear ()
        if headingFontH <> 0n then W32_DeleteObject headingFontH |> ignore
        if monoFontH <> 0n then W32_DeleteObject monoFontH |> ignore
        headingFontH <- 0n
        monoFontH <- 0n
