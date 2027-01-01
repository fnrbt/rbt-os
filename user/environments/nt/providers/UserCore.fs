/// Pure-F# User32 Core Engine paired directly with Pure-F# GDI32 inside unified `rbt_nt.dll`.
///
/// Key synergies:
/// - `BeginPaint`/`GetDC(hwnd)` directly wraps `wnd.Surface` (off-heap `GdiBitmap`) with ZERO
///   copy and ZERO `win32k.sys`.
/// - `EndPaint` fires the registered pure-F# `presentCallback` with the exact off-heap pointer
///   and dirty rect.
/// - `FillRect`/`FrameRect`/`InvertRect`/`DrawTextW`/`DrawEdge`/`DrawFocusRect` call
///   `RbtGdiRaster` directly in-heap with zero IPC overhead.
module RbtUserCore

open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont
open RbtGdiRaster
open RbtUserTypes

// ---- Non-Client Frame Calculation ----

let private calcFrameInsets (style: uint32) (exStyle: uint32) (hasMenu: bool) : int * int * int * int =
    let isChild = (style &&& WS_CHILD) <> 0u
    let hasCaption = (style &&& WS_CAPTION) = WS_CAPTION && not isChild
    let hasThick = (style &&& WS_THICKFRAME) <> 0u
    let hasBorder = (style &&& WS_BORDER) <> 0u || (style &&& WS_DLGFRAME) <> 0u
    let borderX =
        if hasThick then 4
        elif hasBorder then 1
        else 0
    let borderY =
        if hasThick then 4
        elif hasBorder then 1
        else 0
    let exPad =
        (if (exStyle &&& WS_EX_CLIENTEDGE) <> 0u then 2 else 0)
        + (if (exStyle &&& WS_EX_STATICEDGE) <> 0u then 1 else 0)
    let left = borderX + exPad
    let right = borderX + exPad
    let top = borderY + exPad + (if hasCaption then 24 else 0) + (if hasMenu then 18 else 0)
    let bottom = borderY + exPad
    left, top, right, bottom

let adjustWindowRectEx (rc: GdiRect) (style: uint32) (hasMenu: bool) (exStyle: uint32) : GdiRect =
    let l, t, r, b = calcFrameInsets style exStyle hasMenu
    { Left = rc.Left - l; Top = rc.Top - t; Right = rc.Right + r; Bottom = rc.Bottom + b }

// ---- Off-Heap Window Surface Lifecycle (Zero-Copy Unified Heap with GDI32) ----

let private ensureWindowSurface (w: UserWindow) : GdiBitmap option =
    let cw = if w.ClientWidth < 1 then 1 else w.ClientWidth
    let ch = if w.ClientHeight < 1 then 1 else w.ClientHeight
    match w.Surface with
    | Some bm when bm.Width = cw && bm.Height = ch && bm.Bits <> 0L -> Some bm
    | oldOpt ->
        match allocBitmapRecord cw ch 32 true true false with
        | None -> oldOpt
        | Some fresh ->
            // Preserve overlapping content on resize, then deterministically free old off-heap pages!
            match oldOpt with
            | Some oldBm ->
                let copyW = if oldBm.Width < cw then oldBm.Width else cw
                let copyH = if oldBm.Height < ch then oldBm.Height else ch
                if oldBm.Bits <> 0L && fresh.Bits <> 0L then
                    let mutable y = 0
                    while y < copyH do
                        copyNative (fresh.Bits + int64 y * int64 fresh.Stride)
                                   (oldBm.Bits + int64 y * int64 oldBm.Stride)
                                   (int64 copyW * 4L)
                        y <- y + 1
                releaseBitmapMemory oldBm
            | None -> ()
            w.Surface <- Some fresh
            Some fresh

let private markWindowDirty (w: UserWindow) (rcOpt: GdiRect option) : unit =
    w.Dirty <- true
    let full = { Left = 0; Top = 0; Right = w.ClientWidth; Bottom = w.ClientHeight }
    let add =
        match rcOpt with
        | None -> full
        | Some r ->
            let l = if r.Left < 0 then 0 else r.Left
            let t = if r.Top < 0 then 0 else r.Top
            let rr = if r.Right > w.ClientWidth then w.ClientWidth else r.Right
            let bb = if r.Bottom > w.ClientHeight then w.ClientHeight else r.Bottom
            { Left = l; Top = t; Right = rr; Bottom = bb }
    w.DirtyRect <-
        match w.DirtyRect with
        | None -> Some add
        | Some cur ->
            Some
                { Left = if add.Left < cur.Left then add.Left else cur.Left
                  Top = if add.Top < cur.Top then add.Top else cur.Top
                  Right = if add.Right > cur.Right then add.Right else cur.Right
                  Bottom = if add.Bottom > cur.Bottom then add.Bottom else cur.Bottom }

// ---- Default Window Procedure & Dispatch ----

let private addControlItem (w: UserWindow) (parentH: int64) (text: int[]) (lParam: int64) (depth: int) : int64 =
    if w.CtrlItems.Length = 0 then
        w.CtrlItems <- Array.init 128 (fun _ -> { Handle = 0L; Parent = 0L; Text = Array.zeroCreate 0; LParam = 0L; Depth = 0 })
    if w.CtrlItemCount >= w.CtrlItems.Length then 0L
    else
        let h = nextTreeItemHandle
        nextTreeItemHandle <- nextTreeItemHandle + 1L
        let idx = w.CtrlItemCount
        w.CtrlItems.[idx] <- { Handle = h; Parent = parentH; Text = text; LParam = lParam; Depth = depth }
        w.CtrlItemCount <- idx + 1
        w.Dirty <- true
        h

let private findTreeItemIdx (w: UserWindow) (hItem: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < w.CtrlItemCount && found < 0 do
        if w.CtrlItems.[i].Handle = hItem then found <- i
        i <- i + 1
    found

let private markTopParentDirty (w: UserWindow) : unit =
    w.Dirty <- true
    if w.Parent <> 0L then
        match lookupWindow w.Parent with
        | Some pw -> pw.Dirty <- true
        | None -> ()

let rec defWindowProc (hwnd: int64) (msg: int) (wParam: int64) (lParam: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if msg = WM_NCCREATE then 1L
        elif msg = WM_CREATE then 0L
        elif msg = WM_CLOSE then
            let _ = destroyWindow hwnd
            0L
        elif msg = 0x0030 then // WM_SETFONT
            w.FontHandle <- wParam
            if lParam <> 0L then markTopParentDirty w
            0L
        elif msg = 0x0031 then // WM_GETFONT
            w.FontHandle
        // ---- BUTTON control messages (BM_GETCHECK=0xF0, BM_SETCHECK=0xF1, BM_GETSTATE=0xF2) ----
        elif msg = 0x00F0 then int64 w.CheckState
        elif msg = 0x00F1 then
            w.CheckState <- int (wParam &&& 3L)
            markTopParentDirty w
            0L
        elif msg = 0x00F2 then int64 w.CheckState
        // ---- LISTBOX control messages (0x0180..0x01A5) ----
        elif msg = 0x0180 || msg = 0x0181 then // LB_ADDSTRING / LB_INSERTSTRING
            let text = if lParam <> 0L then (if w.IsUnicode then readWideCodeUnits lParam 256 else readAnsiCodeUnits lParam 256) else Array.zeroCreate 0
            let _ = addControlItem w 0L text 0L 0
            markTopParentDirty w
            int64 (w.CtrlItemCount - 1)
        elif msg = 0x0184 then // LB_RESETCONTENT
            w.CtrlItemCount <- 0
            w.SelectedIdx <- -1
            markTopParentDirty w
            0L
        elif msg = 0x0186 then // LB_SETCURSEL
            let idx = int (int32 (wParam &&& 0xFFFFFFFFL))
            w.SelectedIdx <- if idx >= 0 && idx < w.CtrlItemCount then idx else -1
            markTopParentDirty w
            int64 w.SelectedIdx
        elif msg = 0x0188 then int64 w.SelectedIdx // LB_GETCURSEL
        elif msg = 0x018B then int64 w.CtrlItemCount // LB_GETCOUNT
        elif msg = 0x0189 || msg = 0x018A then // LB_GETTEXT / LB_GETTEXTLEN
            let idx = int wParam
            if idx >= 0 && idx < w.CtrlItemCount then
                let t = w.CtrlItems.[idx].Text
                if msg = 0x0189 && lParam <> 0L then
                    if w.IsUnicode then writeWideFixed lParam t (t.Length + 1)
                    else writeAnsiFixed lParam t (t.Length + 1)
                int64 t.Length
            else -1L
        elif msg = 0x0199 then // LB_GETITEMDATA
            let idx = int wParam
            if idx >= 0 && idx < w.CtrlItemCount then w.CtrlItems.[idx].LParam else -1L
        elif msg = 0x019A then // LB_SETITEMDATA
            let idx = int wParam
            if idx >= 0 && idx < w.CtrlItemCount then
                w.CtrlItems.[idx].LParam <- lParam
                0L
            else -1L
        // ---- COMBOBOX control messages (0x0143..0x0151) ----
        elif msg = 0x0143 || msg = 0x014A then // CB_ADDSTRING / CB_INSERTSTRING
            let text = if lParam <> 0L then (if w.IsUnicode then readWideCodeUnits lParam 256 else readAnsiCodeUnits lParam 256) else Array.zeroCreate 0
            let _ = addControlItem w 0L text 0L 0
            if w.SelectedIdx < 0 then w.SelectedIdx <- 0
            markTopParentDirty w
            int64 (w.CtrlItemCount - 1)
        elif msg = 0x014B then // CB_RESETCONTENT
            w.CtrlItemCount <- 0
            w.SelectedIdx <- -1
            markTopParentDirty w
            0L
        elif msg = 0x014E then // CB_SETCURSEL
            let idx = int (int32 (wParam &&& 0xFFFFFFFFL))
            w.SelectedIdx <- if idx >= 0 && idx < w.CtrlItemCount then idx else -1
            if w.SelectedIdx >= 0 then w.Title <- w.CtrlItems.[w.SelectedIdx].Text
            markTopParentDirty w
            int64 w.SelectedIdx
        elif msg = 0x0147 then int64 w.SelectedIdx // CB_GETCURSEL
        elif msg = 0x0146 then int64 w.CtrlItemCount // CB_GETCOUNT
        elif msg = 0x0148 || msg = 0x0149 then // CB_GETLBTEXT / CB_GETLBTEXTLEN
            let idx = int wParam
            if idx >= 0 && idx < w.CtrlItemCount then
                let t = w.CtrlItems.[idx].Text
                if msg = 0x0148 && lParam <> 0L then
                    if w.IsUnicode then writeWideFixed lParam t (t.Length + 1)
                    else writeAnsiFixed lParam t (t.Length + 1)
                int64 t.Length
            else -1L
        // ---- SysTreeView32 control messages (TVM_INSERTITEMA=0x1100, TVM_INSERTITEMW=0x1132, TVM_SELECTITEM=0x110B, TVM_GETNEXTITEM=0x110A, TVM_GETITEMA=0x110C, TVM_GETITEMW=0x113E) ----
        elif msg = 0x1100 || msg = 0x1132 then // TVM_INSERTITEMA / TVM_INSERTITEMW
            if lParam = 0L then 0L
            else
                let hParent = ptrRead64 lParam
                // TVINSERTSTRUCT on x64: hParent (+0), hInsertAfter (+8), TVITEM (+16): mask(+16), hItem(+24), state(+32), stateMask(+36), pszText(+40), cchTextMax(+48), iImage(+52), iSelImg(+56), cChildren(+60), lParam(+64)
                let pszText = ptrRead64 (lParam + 40L)
                let itemLParam = ptrRead64 (lParam + 64L)
                let text =
                    if pszText = 0L || pszText = -1L then Array.zeroCreate 0
                    elif msg = 0x1132 then readWideCodeUnits pszText 256
                    else readAnsiCodeUnits pszText 256
                let depth =
                    if hParent = 0L || hParent = -0x10000L || (hParent &&& 0xFFFF0000L) = 0xFFFF0000L then 0
                    else
                        let pIdx = findTreeItemIdx w hParent
                        if pIdx >= 0 then w.CtrlItems.[pIdx].Depth + 1 else 1
                let hItem = addControlItem w hParent text itemLParam depth
                if w.SelectedIdx < 0 && hItem <> 0L then w.SelectedIdx <- 0
                markTopParentDirty w
                hItem
        elif msg = 0x1101 then // TVM_DELETEITEM
            if lParam = 0L || (lParam &&& 0xFFFF0000L) = 0xFFFF0000L then
                w.CtrlItemCount <- 0
                w.SelectedIdx <- -1
                markTopParentDirty w
            1L
        elif msg = 0x1102 then 1L // TVM_EXPAND
        elif msg = 0x110B then // TVM_SELECTITEM
            let idx = findTreeItemIdx w lParam
            if idx >= 0 then
                w.SelectedIdx <- idx
                markTopParentDirty w
                1L
            else 0L
        elif msg = 0x110A then // TVM_GETNEXTITEM
            let flag = int wParam
            if flag = 9 then // TVGN_CARET
                if w.SelectedIdx >= 0 && w.SelectedIdx < w.CtrlItemCount then w.CtrlItems.[w.SelectedIdx].Handle else 0L
            elif flag = 0 then // TVGN_ROOT
                if w.CtrlItemCount > 0 then w.CtrlItems.[0].Handle else 0L
            elif flag = 1 then // TVGN_NEXT
                let idx = findTreeItemIdx w lParam
                if idx >= 0 && idx + 1 < w.CtrlItemCount then w.CtrlItems.[idx + 1].Handle else 0L
            else 0L
        elif msg = 0x110C || msg = 0x113E then // TVM_GETITEMA / TVM_GETITEMW
            if lParam = 0L then 0L
            else
                let hItem = ptrRead64 (lParam + 8L)
                let idx = findTreeItemIdx w hItem
                if idx < 0 then 0L
                else
                    let it = w.CtrlItems.[idx]
                    ptrWrite64 (lParam + 48L) it.LParam
                    let psz = ptrRead64 (lParam + 24L)
                    let cch = ptrRead32 (lParam + 32L)
                    if psz <> 0L && cch > 0 then
                        if msg = 0x113E then writeWideFixed psz it.Text cch
                        else writeAnsiFixed psz it.Text cch
                    1L
        // ---- Interactive EDIT typing (WM_CHAR) ----
        elif msg = WM_CHAR && w.ClassAtom = 0xC002 then
            let ch = int (wParam &&& 0xFFFFL)
            if ch = 8 then // Backspace
                if w.Title.Length > 0 then
                    let next = Array.zeroCreate (w.Title.Length - 1)
                    for i = 0 to next.Length - 1 do next.[i] <- w.Title.[i]
                    w.Title <- next
                    markTopParentDirty w
                    if w.Parent <> 0L then
                        let wp = (0x0300L <<< 16) ||| (w.Menu &&& 0xFFFFL) // EN_CHANGE
                        let _ = sendMessage w.Parent WM_COMMAND wp w.Handle
                        ()
            elif ch >= 32 && ch < 127 && w.Title.Length < 255 then
                let next = Array.zeroCreate (w.Title.Length + 1)
                for i = 0 to w.Title.Length - 1 do next.[i] <- w.Title.[i]
                next.[w.Title.Length] <- ch
                w.Title <- next
                markTopParentDirty w
                if w.Parent <> 0L then
                    let wp = (0x0300L <<< 16) ||| (w.Menu &&& 0xFFFFL) // EN_CHANGE
                    let _ = sendMessage w.Parent WM_COMMAND wp w.Handle
                    ()
            0L
        // ---- Interactive Mouse Click Hit-Testing on Top-Level Dialogs & Child Controls ----
        elif msg = WM_LBUTTONDOWN && w.Parent = 0L then
            let mx = int (int16 (lParam &&& 0xFFFFL))
            let my = int (int16 ((lParam >>> 16) &&& 0xFFFFL))
            let mutable hitChild : UserWindow option = None
            iterWindows (fun cw ->
                if cw.Parent = w.Handle && cw.Visible && cw.Enabled
                   && mx >= cw.X && my >= cw.Y && mx < cw.X + cw.Width && my < cw.Y + cw.Height then
                    // Prefer non-groupbox controls over enclosing groupboxes
                    let isGroup = cw.ClassAtom = 0xC001 && (cw.Style &&& 0xFu) = 7u
                    if not isGroup || hitChild.IsNone then
                        hitChild <- Some cw
                true)
            match hitChild with
            | Some cw ->
                focusHwnd <- cw.Handle
                activeHwnd <- w.Handle
                if cw.ClassAtom = 0xC001 then // BUTTON / RADIO / CHECKBOX
                    let btype = cw.Style &&& 0xFu
                    if btype = 2u || btype = 3u then // CHECKBOX / AUTOCHECKBOX
                        cw.CheckState <- if cw.CheckState = 0 then 1 else 0
                    elif btype = 4u || btype = 9u then // RADIOBUTTON / AUTORADIOBUTTON
                        // Clear sibling radios, check this one
                        iterWindows (fun sib ->
                            if sib.Parent = w.Handle && sib.ClassAtom = 0xC001 then
                                let st = sib.Style &&& 0xFu
                                if st = 4u || st = 9u then sib.CheckState <- 0
                            true)
                        cw.CheckState <- 1
                    markTopParentDirty cw
                    let wp = cw.Menu &&& 0xFFFFL // BN_CLICKED = 0
                    let _ = sendMessage w.Handle WM_COMMAND wp cw.Handle
                    ()
                elif cw.ClassAtom = 0xC004 then // LISTBOX
                    let relY = my - cw.Y
                    let idx = relY / 16
                    if idx >= 0 && idx < cw.CtrlItemCount then
                        cw.SelectedIdx <- idx
                        markTopParentDirty cw
                        let wp = (1L <<< 16) ||| (cw.Menu &&& 0xFFFFL) // LBN_SELCHANGE
                        let _ = sendMessage w.Handle WM_COMMAND wp cw.Handle
                        ()
                elif cw.ClassAtom = 0xC007 then // SysTreeView32
                    let relY = my - cw.Y - 4
                    let idx = relY / 18
                    if idx >= 0 && idx < cw.CtrlItemCount && idx <> cw.SelectedIdx then
                        let oldIdx = cw.SelectedIdx
                        cw.SelectedIdx <- idx
                        markTopParentDirty cw
                        // Fire real WM_NOTIFY (TVN_SELCHANGEDA = -402) to parent DlgProc!
                        let nm = allocScratchSlot ()
                        if nm <> 0L then
                            ptrWrite64 (nm + 0L) cw.Handle
                            ptrWrite64 (nm + 8L) cw.Menu
                            ptrWrite32 (nm + 16L) -402 // TVN_SELCHANGEDA
                            ptrWrite32 (nm + 24L) 1    // TVC_BYMOUSE
                            // itemOld at +32 (TVITEM: mask at +32, hItem at +40, lParam at +80)
                            if oldIdx >= 0 && oldIdx < cw.CtrlItemCount then
                                ptrWrite32 (nm + 32L) 0x14 // TVIF_HANDLE | TVIF_PARAM
                                ptrWrite64 (nm + 40L) cw.CtrlItems.[oldIdx].Handle
                                ptrWrite64 (nm + 80L) cw.CtrlItems.[oldIdx].LParam
                            // itemNew at +88 (TVITEM: mask at +88, hItem at +96, lParam at +136)
                            ptrWrite32 (nm + 88L) 0x14 // TVIF_HANDLE | TVIF_PARAM
                            ptrWrite64 (nm + 96L) cw.CtrlItems.[idx].Handle
                            ptrWrite64 (nm + 136L) cw.CtrlItems.[idx].LParam
                            let _ = sendMessage w.Handle 0x004E cw.Menu nm // WM_NOTIFY
                            releaseScratchSlot ()
                markTopParentDirty w
            | None -> ()
            0L
        elif msg = WM_ERASEBKGND then
            let hdc = wParam
            if hdc <> 0L then
                let hbr =
                    match lookupClassByAtom w.ClassAtom with
                    | Some cls when cls.Background <> 0L ->
                        if cls.Background <= 32L then
                            getSysColorBrushHandle (int cls.Background - 1)
                        else cls.Background
                    | _ -> stockHandle WHITE_BRUSH
                if hbr <> 0L then
                    let _ = fillRectWithBrush hdc 0 0 w.ClientWidth w.ClientHeight hbr
                    1L
                else 0L
            else 0L
        elif msg = WM_PAINT then
            // Validate empty paint cycle so WM_PAINT doesn't spin if unhandled
            w.Dirty <- false
            w.DirtyRect <- None
            0L
        elif msg = WM_SETTEXT then
            if lParam <> 0L then
                w.Title <- if w.IsUnicode then readWideCodeUnits lParam 512 else readAnsiCodeUnits lParam 512
                markTopParentDirty w
                1L
            else 0L
        elif msg = WM_GETTEXTLENGTH then
            int64 w.Title.Length
        elif msg = WM_GETTEXT then
            let cap = int wParam
            if cap > 0 && validRange lParam (int64 cap * (if w.IsUnicode then 2L else 1L)) then
                if w.IsUnicode then writeWideFixed lParam w.Title cap
                else writeAnsiFixed lParam w.Title cap
                let n = if w.Title.Length < cap - 1 then w.Title.Length else cap - 1
                int64 n
            else 0L
        elif msg = WM_SYSCOMMAND then
            if (int wParam &&& 0xFFF0) = 0xF060 then // SC_CLOSE
                sendMessage hwnd WM_CLOSE 0L 0L
            else 0L
        else 0L

and endDialogCore (hDlg: int64) (nResult: int64) : bool =
    match lookupWindow hDlg with
    | None -> false
    | Some w ->
        w.DlgEnded <- true
        w.DlgResult <- nResult
        w.Visible <- false
        w.Style <- w.Style &&& (~~~WS_VISIBLE)
        if not w.InModalLoop then
            let _ = destroyWindow hDlg
            ()
        true

and defDlgProc (hwnd: int64) (msg: int) (wParam: int64) (lParam: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        let mutable handled = false
        let mutable result = 0L
        if w.DlgProc <> 0L then
            if w.ExtraLongs.Length > 0 then w.ExtraLongs.[0] <- 0L
            let r = callRaw4 w.DlgProc hwnd (int64 msg) wParam lParam
            if r <> 0L then
                handled <- true
                if msg = WM_INITDIALOG || msg = WM_GETDLGCODE || (msg >= 0x0132 && msg <= 0x0138) then
                    result <- r
                elif w.ExtraLongs.Length > 0 then
                    result <- w.ExtraLongs.[0]
                else
                    result <- r
        if handled then result
        elif msg = WM_CLOSE then
            let _ = endDialogCore hwnd (int64 IDCANCEL)
            0L
        else
            defWindowProc hwnd msg wParam lParam

and callWindowProc (wndProc: int64) (hwnd: int64) (msg: int) (wParam: int64) (lParam: int64) : int64 =
    if wndProc = 0L then
        match lookupWindow hwnd with
        | Some w when w.IsDialog -> defDlgProc hwnd msg wParam lParam
        | _ -> defWindowProc hwnd msg wParam lParam
    else
        callRaw4 wndProc hwnd (int64 msg) wParam lParam

and sendMessage (hwnd: int64) (msg: int) (wParam: int64) (lParam: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if w.WndProc <> 0L then
            callRaw4 w.WndProc hwnd (int64 msg) wParam lParam
        elif w.IsDialog then
            defDlgProc hwnd msg wParam lParam
        else
            defWindowProc hwnd msg wParam lParam

// ---- Window Creation, Destruction, Show & Geometry ----

and createWindow (exStyle: uint32) (clsAtom: int) (title: int[]) (style: uint32)
                 (x: int) (y: int) (w: int) (h: int) (parent: int64) (menu: int64)
                 (inst: int64) (createParam: int64) (isUnicode: bool) : int64 =
    match lookupClassByAtom clsAtom with
    | None -> 0L
    | Some cls ->
        let wx = if x = CW_USEDEFAULT then 40 else x
        let wy = if y = CW_USEDEFAULT then 40 else y
        let ww = if w = CW_USEDEFAULT || w <= 0 then 640 else w
        let wh = if h = CW_USEDEFAULT || h <= 0 then 480 else h
        let fl, ft, fr, fb = calcFrameInsets style exStyle (menu <> 0L)
        let cw = let v = ww - fl - fr in if v < 1 then 1 else v
        let ch = let v = wh - ft - fb in if v < 1 then 1 else v
        let extraSlots = if cls.WndExtra > 0 then (cls.WndExtra + 7) / 8 else 0
        let mkWnd (handle: int64) : UserWindow =
            { Handle = handle
              ClassAtom = cls.Atom
              Parent = parent
              Menu = menu
              Instance = if inst <> 0L then inst else cls.Instance
              WndProc = cls.WndProc
              IsUnicode = isUnicode
              X = wx
              Y = wy
              Width = ww
              Height = wh
              ClientOffsetX = fl
              ClientOffsetY = ft
              ClientWidth = cw
              ClientHeight = ch
              Style = style
              ExStyle = exStyle
              Visible = (style &&& WS_VISIBLE) <> 0u
              Enabled = (style &&& WS_DISABLED) = 0u
              Minimized = (style &&& WS_MINIMIZE) <> 0u
              Maximized = (style &&& WS_MAXIMIZE) <> 0u
              Title = title
              UserData = 0L
              ExtraLongs = Array.zeroCreate extraSlots
              Props = Array.init 32 (fun _ -> { Active = false; Name = Array.zeroCreate 0; AtomKey = 0; Value = 0L })
              HScroll = { Min = 0; Max = 100; Page = 0; Pos = 0; TrackPos = 0; Visible = false }
              VScroll = { Min = 0; Max = 100; Page = 0; Pos = 0; TrackPos = 0; Visible = false }
              Dpi = 96
              Surface = None
              Dirty = (style &&& WS_VISIBLE) <> 0u
              DirtyRect = if (style &&& WS_VISIBLE) <> 0u then Some { Left = 0; Top = 0; Right = cw; Bottom = ch } else None
              Painting = false
              PaintDC = 0L
              WindowRgn = 0L
              IsDialog = (cls.Atom = DialogClassAtom)
              DlgProc = 0L
              DlgEnded = false
              DlgResult = 0L
              InModalLoop = false
              SysMenu = 0L
              CheckState = 0
              SelectedIdx = -1
              FontHandle = 0L
              CtrlItems = Array.zeroCreate 0
              CtrlItemCount = 0 }
        match allocWindowSlot mkWnd with
        | None -> 0L
        | Some wnd ->
            cls.RefCount <- cls.RefCount + 1
            let _ = ensureWindowSurface wnd
            // Marshal CREATESTRUCTW into an off-heap scratch slot for WM_NCCREATE / WM_CREATE
            let cs = allocScratchSlot ()
            if cs <> 0L then
                ptrWrite64 cs createParam
                ptrWrite64 (cs + 8L) wnd.Instance
                ptrWrite64 (cs + 16L) menu
                ptrWrite64 (cs + 24L) parent
                ptrWrite32 (cs + 32L) wh
                ptrWrite32 (cs + 36L) ww
                ptrWrite32 (cs + 40L) wy
                ptrWrite32 (cs + 44L) wx
                ptrWriteU32 (cs + 48L) style
                ptrWrite64 (cs + 56L) 0L
                ptrWrite64 (cs + 64L) (int64 cls.Atom)
                ptrWriteU32 (cs + 72L) exStyle
            let ncRes = sendMessage wnd.Handle WM_NCCREATE 0L cs
            if ncRes = 0L then
                if cs <> 0L then releaseScratchSlot ()
                let _ = destroyWindow wnd.Handle
                0L
            else
                let crRes = sendMessage wnd.Handle WM_CREATE 0L cs
                if cs <> 0L then releaseScratchSlot ()
                if crRes = -1L then
                    let _ = destroyWindow wnd.Handle
                    0L
                else
                    let sizeLp = (int64 (wnd.ClientHeight &&& 0xFFFF) <<< 16) ||| int64 (wnd.ClientWidth &&& 0xFFFF)
                    let _ = sendMessage wnd.Handle WM_SIZE 0L sizeLp
                    if wnd.Visible then
                        activeHwnd <- wnd.Handle
                        focusHwnd <- wnd.Handle
                    wnd.Handle

and destroyWindow (hwnd: int64) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        // Destroy child windows first
        let children : int64[] = Array.zeroCreate 64
        let mutable childCount = 0
        iterWindows (fun cw ->
            if cw.Parent = hwnd && childCount < 64 then
                children.[childCount] <- cw.Handle
                childCount <- childCount + 1
            true)
        for i = 0 to childCount - 1 do
            let _ = destroyWindow children.[i]
            ()
        let _ = sendMessage hwnd WM_DESTROY 0L 0L
        let _ = sendMessage hwnd WM_NCDESTROY 0L 0L
        // Cancel timers belonging to this window
        let timers = getTimerTable ()
        for i = 0 to timers.Length - 1 do
            if timers.[i].Active && timers.[i].Hwnd = hwnd then
                timers.[i].Active <- false
        if focusHwnd = hwnd then
            focusHwnd <- 0L
            for i = 0 to 255 do keyStates.[i] <- 0
        if activeHwnd = hwnd then activeHwnd <- 0L
        if captureHwnd = hwnd then captureHwnd <- 0L
        if caret.OwnerHwnd = hwnd then caret.OwnerHwnd <- 0L; caret.Visible <- false
        if w.PaintDC <> 0L then
            let _ = deleteDC w.PaintDC
            w.PaintDC <- 0L
        // Deterministically free window's off-heap framebuffer pages!
        match w.Surface with
        | Some bm ->
            releaseBitmapMemory bm
            w.Surface <- None
        | None -> ()
        match lookupClassByAtom w.ClassAtom with
        | Some cls when cls.RefCount > 0 -> cls.RefCount <- cls.RefCount - 1
        | _ -> ()
        freeWindowSlot hwnd
        true

let showWindow (hwnd: int64) (cmd: int) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        let prev = w.Visible
        if cmd = SW_HIDE then
            w.Visible <- false
            w.Style <- w.Style &&& (~~~WS_VISIBLE)
        elif cmd = SW_MINIMIZE || cmd = SW_SHOWMINIMIZED || cmd = SW_SHOWMINNOACTIVE then
            w.Minimized <- true
            w.Maximized <- false
            w.Visible <- true
            w.Style <- (w.Style ||| WS_VISIBLE ||| WS_MINIMIZE) &&& (~~~WS_MAXIMIZE)
        elif cmd = SW_SHOWMAXIMIZED then
            w.Maximized <- true
            w.Minimized <- false
            w.Visible <- true
            w.Style <- (w.Style ||| WS_VISIBLE ||| WS_MAXIMIZE) &&& (~~~WS_MINIMIZE)
        else
            w.Minimized <- false
            w.Visible <- true
            w.Style <- (w.Style ||| WS_VISIBLE) &&& (~~~WS_MINIMIZE)
            if cmd <> SW_SHOWNA && cmd <> SW_SHOWNOACTIVATE then
                activeHwnd <- hwnd
                focusHwnd <- hwnd
        if w.Visible then
            markWindowDirty w None
        let _ = sendMessage hwnd WM_SHOWWINDOW (if w.Visible then 1L else 0L) 0L
        prev

let setWindowPos (hwnd: int64) (x: int) (y: int) (cx: int) (cy: int) (flags: uint32) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        let moved = (flags &&& SWP_NOMOVE) = 0u
        let resized = (flags &&& SWP_NOSIZE) = 0u
        if moved then
            w.X <- x
            w.Y <- y
        if resized then
            let nw = if cx < 1 then 1 else cx
            let nh = if cy < 1 then 1 else cy
            w.Width <- nw
            w.Height <- nh
            let fl, ft, fr, fb = calcFrameInsets w.Style w.ExStyle (w.Menu <> 0L)
            w.ClientOffsetX <- fl
            w.ClientOffsetY <- ft
            w.ClientWidth <- let v = nw - fl - fr in if v < 1 then 1 else v
            w.ClientHeight <- let v = nh - ft - fb in if v < 1 then 1 else v
            let _ = ensureWindowSurface w
            ()
        if (flags &&& SWP_SHOWWINDOW) <> 0u then
            w.Visible <- true
            w.Style <- w.Style ||| WS_VISIBLE
        elif (flags &&& SWP_HIDEWINDOW) <> 0u then
            w.Visible <- false
            w.Style <- w.Style &&& (~~~WS_VISIBLE)
        if moved then
            let lp = (int64 ((w.Y + w.ClientOffsetY) &&& 0xFFFF) <<< 16) ||| int64 ((w.X + w.ClientOffsetX) &&& 0xFFFF)
            let _ = sendMessage hwnd WM_MOVE 0L lp
            ()
        if resized then
            let lp = (int64 (w.ClientHeight &&& 0xFFFF) <<< 16) ||| int64 (w.ClientWidth &&& 0xFFFF)
            let _ = sendMessage hwnd WM_SIZE 0L lp
            ()
        if (flags &&& SWP_NOREDRAW) = 0u && w.Visible then
            markWindowDirty w None
        true

// ---- Zero-Copy Unified-Heap GDI Painting ----

/// GetDC(hwnd): hwnd = 0 or DesktopSentinelHwnd -> IsolatedDisplayDC (NO screen scrape!).
/// Process-owned window -> SurfaceDC pointing directly to wnd.Surface off-heap GdiBitmap!
let getWindowClientDC (hwnd: int64) : int64 =
    if hwnd = 0L || hwnd = DesktopSentinelHwnd then
        createIsolatedDisplayDC ()
    else
        match lookupWindow hwnd with
        | None -> 0L
        | Some w ->
            match ensureWindowSurface w with
            | None -> 0L
            | Some bm -> allocDC (SurfaceDC bm) bm.Width bm.Height

let releaseWindowDC (_hwnd: int64) (hdc: int64) : bool =
    if hdc = 0L then false
    else deleteDC hdc

let beginPaint (hwnd: int64) (psPtr: int64) : int64 =
    if not (validRange psPtr 72L) then 0L
    else
        match lookupWindow hwnd with
        | None -> 0L
        | Some w ->
            match ensureWindowSurface w with
            | None -> 0L
            | Some bm ->
                let hdc = allocDC (SurfaceDC bm) bm.Width bm.Height
                if hdc = 0L then 0L
                else
                    let rc =
                        match w.DirtyRect with
                        | Some r when r.Right > r.Left && r.Bottom > r.Top -> r
                        | _ -> { Left = 0; Top = 0; Right = bm.Width; Bottom = bm.Height }
                    w.Painting <- true
                    w.PaintDC <- hdc
                    w.Dirty <- false
                    w.DirtyRect <- None
                    let erased = sendMessage hwnd WM_ERASEBKGND hdc 0L
                    zeroNative psPtr 72L
                    ptrWrite64 psPtr hdc
                    ptrWrite32 (psPtr + 8L) (if erased <> 0L then 0 else 1) // fErase
                    ptrWrite32 (psPtr + 12L) rc.Left
                    ptrWrite32 (psPtr + 16L) rc.Top
                    ptrWrite32 (psPtr + 20L) rc.Right
                    ptrWrite32 (psPtr + 24L) rc.Bottom
                    hdc

let endPaint (hwnd: int64) (psPtr: int64) : bool =
    if not (validRange psPtr 72L) then false
    else
        match lookupWindow hwnd with
        | None -> false
        | Some w ->
            let hdc = ptrRead64 psPtr
            w.Painting <- false
            if w.PaintDC <> 0L then
                let _ = deleteDC w.PaintDC
                w.PaintDC <- 0L
            elif hdc <> 0L then
                let _ = deleteDC hdc
                ()
            match w.Surface with
            | Some bm ->
                presentCount <- presentCount + 1L
                if presentCallback <> 0L then
                    let _ = callRaw6 presentCallback hwnd bm.Bits (int64 bm.Width) (int64 bm.Height) (int64 bm.Stride) 1L
                    ()
            | None -> ()
            true

let invalidateRect (hwnd: int64) (rcOpt: GdiRect option) : bool =
    if hwnd = 0L then
        iterWindows (fun w ->
            if w.Visible then markWindowDirty w rcOpt
            true)
        true
    else
        match lookupWindow hwnd with
        | None -> false
        | Some w ->
            markWindowDirty w rcOpt
            true

let validateRect (hwnd: int64) (rcOpt: GdiRect option) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        match rcOpt with
        | None ->
            w.Dirty <- false
            w.DirtyRect <- None
        | Some _ ->
            w.Dirty <- false
            w.DirtyRect <- None
        true

let updateWindow (hwnd: int64) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        if w.Visible && w.Dirty && not w.Painting then
            let _ = sendMessage hwnd WM_PAINT 0L 0L
            ()
        true

// ---- Message Loop, Timers, Keyboard Translation ----

let postMessage (hwnd: int64) (msg: int) (wParam: int64) (lParam: int64) : bool =
    if msg = WM_QUIT then
        setQuitFlag wParam
        true
    else
        let target = if hwnd = 0L then activeHwnd else hwnd
        enqueueMsg
            { Hwnd = target
              Message = msg
              WParam = wParam
              LParam = lParam
              Time = uint32 tickNow
              PtX = cursorX
              PtY = cursorY }

let private findDirtyWindow (hwndFilter: int64) : UserWindow option =
    findDirtyWindowSlot hwndFilter

let private checkDueTimer (hwndFilter: int64) (remove: bool) : QueuedMsg option =
    let timers = getTimerTable ()
    let mutable i = 0
    let mutable res : QueuedMsg option = None
    while i < timers.Length && res.IsNone do
        let t = timers.[i]
        if t.Active && tickNow >= t.DueTick && (hwndFilter = 0L || t.Hwnd = hwndFilter) then
            if remove then t.DueTick <- tickNow + (if t.Elapse < 1L then 1L else t.Elapse)
            res <- Some
                { Hwnd = t.Hwnd
                  Message = WM_TIMER
                  WParam = t.Id
                  LParam = t.Callback
                  Time = uint32 tickNow
                  PtX = cursorX
                  PtY = cursorY }
        i <- i + 1
    res

let peekMessage (hwndFilter: int64) (minMsg: int) (maxMsg: int) (flags: uint32) : QueuedMsg option =
    let remove = (flags &&& PM_REMOVE) <> 0u
    match peekQueueMatching hwndFilter minMsg maxMsg remove with
    | Some m ->
        lastMsgTime <- m.Time
        lastMsgPos <- (int64 (m.PtY &&& 0xFFFF) <<< 16) ||| int64 (m.PtX &&& 0xFFFF)
        Some m
    | None ->
        // Check WM_QUIT
        let hasQuit, code = consumeQuitFlag remove
        if hasQuit && ((minMsg = 0 && maxMsg = 0) || (WM_QUIT >= minMsg && WM_QUIT <= maxMsg)) then
            Some { Hwnd = 0L; Message = WM_QUIT; WParam = code; LParam = 0L; Time = uint32 tickNow; PtX = cursorX; PtY = cursorY }
        else
            // Synthesize WM_PAINT for dirty visible window
            let wantPaint = (minMsg = 0 && maxMsg = 0) || (WM_PAINT >= minMsg && WM_PAINT <= maxMsg)
            match if wantPaint then findDirtyWindow hwndFilter else None with
            | Some w ->
                Some { Hwnd = w.Handle; Message = WM_PAINT; WParam = 0L; LParam = 0L; Time = uint32 tickNow; PtX = cursorX; PtY = cursorY }
            | None ->
                let wantTimer = (minMsg = 0 && maxMsg = 0) || (WM_TIMER >= minMsg && WM_TIMER <= maxMsg)
                if wantTimer then checkDueTimer hwndFilter remove else None

/// Crysis per-frame hot path: zero-allocation PeekMessage writing directly into caller's Win64 MSG*.
let peekMessageDirect (lpMsg: int64) (hwndFilter: int64) (minMsg: int) (maxMsg: int) (flags: uint32) : bool =
    if not (validRange lpMsg 48L) then false
    else
        match peekMessage hwndFilter minMsg maxMsg flags with
        | None -> false
        | Some m ->
            ptrWrite64 lpMsg m.Hwnd
            ptrWrite32 (lpMsg + 8L) m.Message
            ptrWrite32 (lpMsg + 12L) 0
            ptrWrite64 (lpMsg + 16L) m.WParam
            ptrWrite64 (lpMsg + 24L) m.LParam
            ptrWriteU32 (lpMsg + 32L) m.Time
            ptrWrite32 (lpMsg + 36L) m.PtX
            ptrWrite32 (lpMsg + 40L) m.PtY
            ptrWrite32 (lpMsg + 44L) 0
            true

/// Unified-heap zero-copy surface accessor for in-heap D3D9 / compositor consumers!
let getWindowSurfaceBitmap (hwnd: int64) : GdiBitmap option =
    match lookupWindow hwnd with
    | Some w -> ensureWindowSurface w
    | None -> None

let vkToChar (vk: int) (shift: bool) (caps: bool) : int =
    if vk >= 65 && vk <= 90 then
        if shift <> caps then vk else vk + 32
    elif vk >= 48 && vk <= 57 then
        if shift then
            let shifted = ")!@#$%^&*("
            int shifted.[vk - 48]
        else vk
    elif vk = VK_SPACE || vk = VK_RETURN || vk = VK_BACK || vk = VK_TAB || vk = VK_ESCAPE then vk
    elif vk = 0xBA then (if shift then int ':' else int ';')
    elif vk = 0xBB then (if shift then int '+' else int '=')
    elif vk = 0xBC then (if shift then int '<' else int ',')
    elif vk = 0xBD then (if shift then int '_' else int '-')
    elif vk = 0xBE then (if shift then int '>' else int '.')
    elif vk = 0xBF then (if shift then int '?' else int '/')
    elif vk = 0xC0 then (if shift then int '~' else int '`')
    elif vk = 0xDB then (if shift then int '{' else int '[')
    elif vk = 0xDC then (if shift then int '|' else int '\\')
    elif vk = 0xDD then (if shift then int '}' else int ']')
    elif vk = 0xDE then (if shift then int '"' else int '\'')
    else 0

let translateMessage (m: QueuedMsg) : bool =
    if m.Message = WM_KEYDOWN || m.Message = WM_SYSKEYDOWN then
        let vk = int (m.WParam &&& 0xFFL)
        let shift = (keyStates.[VK_SHIFT] &&& 0x8000) <> 0
        let caps = (keyStates.[VK_CAPITAL] &&& 1) <> 0
        let ch = vkToChar vk shift caps
        if ch <> 0 then
            let charMsg = if m.Message = WM_KEYDOWN then WM_CHAR else WM_SYSCHAR
            let _ = enqueueMsg { m with Message = charMsg; WParam = int64 ch }
            ()
        true
    elif m.Message = WM_KEYUP || m.Message = WM_SYSKEYUP then true
    else false

let dispatchMessage (m: QueuedMsg) : int64 =
    if m.Message = WM_TIMER && m.LParam <> 0L then
        callRaw4 m.LParam m.Hwnd (int64 WM_TIMER) m.WParam (int64 m.Time)
    elif m.Hwnd <> 0L then
        sendMessage m.Hwnd m.Message m.WParam m.LParam
    else 0L

// ---- Focus-Scoped Input Injection & Query (ZERO background keylogging!) ----

let setFocusWindow (hwnd: int64) : int64 =
    let prev = focusHwnd
    if hwnd <> prev then
        if prev <> 0L then
            let _ = sendMessage prev WM_KILLFOCUS hwnd 0L
            ()
        focusHwnd <- if hwnd <> 0L && (lookupWindow hwnd).IsSome then hwnd else 0L
        if focusHwnd = 0L then
            // Clear key state when no window in this process holds focus!
            for i = 0 to 255 do keyStates.[i] <- 0
        else
            activeHwnd <- focusHwnd
            let _ = sendMessage focusHwnd WM_SETFOCUS prev 0L
            ()
    prev

/// Focus-scoped key state: returns 0 whenever NO window in this process holds focus!
let getKeyStateScoped (vk: int) : int =
    ensureUserInit ()
    if focusHwnd = 0L || vk < 0 || vk >= 256 then 0
    else keyStates.[vk]

let injectKeyEvent (vk: int) (down: bool) : bool =
    ensureUserInit ()
    if focusHwnd = 0L || vk < 0 || vk >= 256 then false
    else
        if down then
            let prevToggle = keyStates.[vk] &&& 1
            let nextToggle = if (keyStates.[vk] &&& 0x8000) = 0 then prevToggle ^^^ 1 else prevToggle
            keyStates.[vk] <- 0x8000 ||| nextToggle
        else
            keyStates.[vk] <- keyStates.[vk] &&& 1
        let msg = if down then WM_KEYDOWN else WM_KEYUP
        postMessage focusHwnd msg (int64 vk) (if down then 1L else 0xC0000001L)

let injectMouseEvent (hwnd: int64) (msg: int) (cx: int) (cy: int) (wParam: int64) : bool =
    ensureUserInit ()
    let target =
        if captureHwnd <> 0L then captureHwnd
        elif hwnd <> 0L then hwnd
        else activeHwnd
    match lookupWindow target with
    | None -> false
    | Some w ->
        cursorX <- w.X + w.ClientOffsetX + cx
        cursorY <- w.Y + w.ClientOffsetY + cy
        let lp = (int64 (cy &&& 0xFFFF) <<< 16) ||| int64 (cx &&& 0xFFFF)
        postMessage target msg wParam lp

// ---- Timers ----

let setTimer (hwnd: int64) (id: int64) (elapse: int64) (cb: int64) : int64 =
    let timers = getTimerTable ()
    let effElapse = if elapse < 10L then 10L else elapse
    let mutable slot = -1
    let mutable i = 0
    while i < timers.Length && slot < 0 do
        if timers.[i].Active && timers.[i].Hwnd = hwnd && timers.[i].Id = id then slot <- i
        i <- i + 1
    if slot < 0 then
        i <- 0
        while i < timers.Length && slot < 0 do
            if not timers.[i].Active then slot <- i
            i <- i + 1
    if slot < 0 then 0L
    else
        let effId = if id <> 0L then id else int64 (slot + 1)
        timers.[slot].Active <- true
        timers.[slot].Hwnd <- hwnd
        timers.[slot].Id <- effId
        timers.[slot].Elapse <- effElapse
        timers.[slot].Callback <- cb
        timers.[slot].DueTick <- tickNow + effElapse
        effId

let killTimer (hwnd: int64) (id: int64) : bool =
    let timers = getTimerTable ()
    let mutable ok = false
    for i = 0 to timers.Length - 1 do
        if timers.[i].Active && timers.[i].Hwnd = hwnd && timers.[i].Id = id then
            timers.[i].Active <- false
            ok <- true
    ok

// ---- High-Level User32 Drawing Primitives (Direct In-Heap Calls to RbtGdiRaster) ----

let drawTextCore (hdc: int64) (chars: int[]) (rc: GdiRect) (fmt: int) : int * GdiRect =
    match lookupDC hdc with
    | None -> 0, rc
    | Some dc ->
        match getDCFont dc with
        | None -> 0, rc
        | Some font ->
            // Strip single '&' mnemonic prefix unless DT_NOPREFIX
            let stripped =
                if (fmt &&& DT_NOPREFIX) <> 0 then chars
                else
                    let tmp : int[] = Array.zeroCreate chars.Length
                    let mutable outLen = 0
                    let mutable i = 0
                    while i < chars.Length do
                        if chars.[i] = int '&' && i + 1 < chars.Length then
                            i <- i + 1
                            tmp.[outLen] <- chars.[i]
                            outLen <- outLen + 1
                        else
                            tmp.[outLen] <- chars.[i]
                            outLen <- outLen + 1
                        i <- i + 1
                    let res : int[] = Array.zeroCreate outLen
                    for k = 0 to outLen - 1 do res.[k] <- tmp.[k]
                    res
            let textW, lineH = measureCodeUnits font stripped
            let boxW = rc.Right - rc.Left
            let boxH = rc.Bottom - rc.Top
            if (fmt &&& DT_CALCRECT) <> 0 then
                lineH, { Left = rc.Left; Top = rc.Top; Right = rc.Left + textW; Bottom = rc.Top + lineH }
            else
                let drawX =
                    if (fmt &&& DT_CENTER) <> 0 then rc.Left + (boxW - textW) / 2
                    elif (fmt &&& DT_RIGHT) <> 0 then rc.Right - textW
                    else rc.Left
                let drawY =
                    if (fmt &&& DT_SINGLELINE) <> 0 && (fmt &&& DT_VCENTER) <> 0 then rc.Top + (boxH - lineH) / 2
                    elif (fmt &&& DT_SINGLELINE) <> 0 && (fmt &&& DT_BOTTOM) <> 0 then rc.Bottom - lineH
                    else rc.Top
                let etoOpts = if (fmt &&& DT_NOCLIP) <> 0 then 0 else ETO_CLIPPED
                let _ = extTextOut hdc drawX drawY etoOpts (Some rc) stripped None
                lineH, rc

let drawEdgeCore (hdc: int64) (rc: GdiRect) (edge: int) (flags: int) : bool =
    let outerTL, outerBR =
        if (edge &&& BDR_SUNKENOUTER) <> 0 then sysColors.[16], sysColors.[20]
        elif (edge &&& BDR_RAISEDOUTER) <> 0 then sysColors.[20], sysColors.[21]
        else sysColors.[16], sysColors.[20]
    let innerTL, innerBR =
        if (edge &&& BDR_SUNKENINNER) <> 0 then sysColors.[21], sysColors.[22]
        elif (edge &&& BDR_RAISEDINNER) <> 0 then sysColors.[22], sysColors.[16]
        else sysColors.[22], sysColors.[16]
    let drawBox l t r b tlCol brCol =
        if l < r && t < b then
            let pTL = createPen PS_SOLID 1 tlCol false
            let pBR = createPen PS_SOLID 1 brCol false
            let saved = selectObject hdc pTL
            if (flags &&& BF_TOP) <> 0 then
                let _ = moveToEx hdc l t
                let _ = lineTo hdc r t
                ()
            if (flags &&& BF_LEFT) <> 0 then
                let _ = moveToEx hdc l t
                let _ = lineTo hdc l b
                ()
            let _ = selectObject hdc pBR
            if (flags &&& BF_BOTTOM) <> 0 then
                let _ = moveToEx hdc l (b - 1)
                let _ = lineTo hdc r (b - 1)
                ()
            if (flags &&& BF_RIGHT) <> 0 then
                let _ = moveToEx hdc (r - 1) t
                let _ = lineTo hdc (r - 1) b
                ()
            let _ = selectObject hdc saved
            let _ = deleteObject pTL
            let _ = deleteObject pBR
            ()
    drawBox rc.Left rc.Top rc.Right rc.Bottom outerTL outerBR
    if (edge &&& (BDR_RAISEDINNER ||| BDR_SUNKENINNER)) <> 0 then
        drawBox (rc.Left + 1) (rc.Top + 1) (rc.Right - 1) (rc.Bottom - 1) innerTL innerBR
    true

let drawFocusRectCore (hdc: int64) (rc: GdiRect) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        match getDCTargetBitmap dc with
        | None -> false
        | Some bm ->
            let x0, y0 = lpToDp dc.State rc.Left rc.Top
            let x1, y1 = lpToDp dc.State rc.Right rc.Bottom
            let invertDot x y =
                if ((x + y) &&& 1) = 0 && x >= 0 && y >= 0 && x < bm.Width && y < bm.Height then
                    let d = readPixelBgra bm x y
                    writePixelBgra bm x y (((~~~d) &&& 0x00FFFFFFu) ||| 0xFF000000u)
            for x = x0 to x1 - 1 do
                invertDot x y0
                invertDot x (y1 - 1)
            for y = y0 + 1 to y1 - 2 do
                invertDot x0 y
                invertDot (x1 - 1) y
            true

// ---- System Metrics ----

let getSystemMetrics (index: int) : int =
    if index = SM_CXSCREEN || index = SM_CXFULLSCREEN || index = SM_CXVIRTUALSCREEN then 1280
    elif index = SM_CYSCREEN || index = SM_CYFULLSCREEN || index = SM_CYVIRTUALSCREEN then 720
    elif index = SM_CXVSCROLL || index = SM_CYHSCROLL then 16
    elif index = SM_CYCAPTION then 24
    elif index = SM_CXBORDER || index = SM_CYBORDER then 1
    elif index = SM_CXDLGFRAME || index = SM_CYDLGFRAME then 3
    elif index = SM_CXICON || index = SM_CYICON then 32
    elif index = SM_CXCURSOR || index = SM_CYCURSOR then 32
    elif index = SM_CYMENU then 18
    elif index = SM_CXFRAME || index = SM_CYFRAME then 4
    elif index = SM_CXDOUBLECLK || index = SM_CYDOUBLECLK then 4
    elif index = SM_CXSMICON || index = SM_CYSMICON then 16
    elif index = SM_XVIRTUALSCREEN || index = SM_YVIRTUALSCREEN then 0
    elif index = SM_CMONITORS then 1
    else 0

// ---- Pure-F# Top-Level Win32 Control Compositor (Zero win32k.sys!) ----

let private fillSolid (hdc: int64) (l: int) (t: int) (r: int) (b: int) (colorRef: uint32) : unit =
    if r > l && b > t then
        let br = createSolidBrush colorRef
        if br <> 0L then
            let _ = fillRectWithBrush hdc l t r b br
            let _ = deleteObject br
            ()

let private strokeRect (hdc: int64) (l: int) (t: int) (r: int) (b: int) (colorRef: uint32) : unit =
    if r > l + 1 && b > t + 1 then
        let pen = createPen PS_SOLID 1 colorRef false
        if pen <> 0L then
            let saved = selectObject hdc pen
            let _ = moveToEx hdc l t
            let _ = lineTo hdc (r - 1) t
            let _ = lineTo hdc (r - 1) (b - 1)
            let _ = lineTo hdc l (b - 1)
            let _ = lineTo hdc l t
            let _ = selectObject hdc saved
            let _ = deleteObject pen
            ()

let private setDcText (hdc: int64) (colorRef: uint32) : unit =
    match lookupDC hdc with
    | Some dc ->
        dc.State.BkMode <- TRANSPARENT
        dc.State.TextColor <- colorRef
    | None -> ()

let private drawControlOnDC (hdc: int64) (cw: UserWindow) : unit =
    let x = cw.X
    let y = cw.Y
    let r = x + cw.Width
    let b = y + cw.Height
    let isFocused = (focusHwnd = cw.Handle)
    setDcText hdc (if cw.Enabled then 0x00111111u else 0x00808080u)
    if cw.ClassAtom = 0xC003 then // STATIC
        let rc = { Left = x; Top = y + 2; Right = r; Bottom = b }
        let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_SINGLELINE)
        ()
    elif cw.ClassAtom = 0xC001 then // BUTTON / GROUPBOX / RADIO / CHECKBOX
        let btype = cw.Style &&& 0xFu
        if btype = 7u then // BS_GROUPBOX
            strokeRect hdc x (y + 7) r b 0x00BDBDBDu
            if cw.Title.Length > 0 then
                fillSolid hdc (x + 6) y (min (r - 4) (x + 12 + cw.Title.Length * 7)) (y + 15) 0x00F0F0F0u
                let rc = { Left = x + 9; Top = y; Right = r - 4; Bottom = y + 16 }
                let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_SINGLELINE)
                ()
        elif btype = 4u || btype = 9u then // RADIOBUTTON
            let cy = y + (cw.Height - 12) / 2
            fillSolid hdc x cy (x + 12) (cy + 12) 0x00FFFFFFu
            strokeRect hdc x cy (x + 12) (cy + 12) (if isFocused then 0x00D77800u else 0x00666666u)
            if cw.CheckState <> 0 then
                fillSolid hdc (x + 3) (cy + 3) (x + 9) (cy + 9) 0x00C06000u
            let rc = { Left = x + 17; Top = y; Right = r; Bottom = b }
            let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_VCENTER ||| DT_SINGLELINE)
            ()
        elif btype = 2u || btype = 3u then // CHECKBOX
            let cy = y + (cw.Height - 12) / 2
            fillSolid hdc x cy (x + 12) (cy + 12) 0x00FFFFFFu
            strokeRect hdc x cy (x + 12) (cy + 12) (if isFocused then 0x00D77800u else 0x00666666u)
            if cw.CheckState <> 0 then
                fillSolid hdc (x + 3) (cy + 3) (x + 9) (cy + 9) 0x00C06000u
            let rc = { Left = x + 17; Top = y; Right = r; Bottom = b }
            let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_VCENTER ||| DT_SINGLELINE)
            ()
        else // PUSHBUTTON / DEFPUSHBUTTON
            let isDef = (btype = 1u)
            fillSolid hdc x y r b (if isDef then 0x00E4EEF8u else 0x00E3E3E3u)
            let _ = drawEdgeCore hdc { Left = x; Top = y; Right = r; Bottom = b } (BDR_RAISEDOUTER ||| BDR_RAISEDINNER) BF_RECT
            if isDef || isFocused then
                strokeRect hdc (x + 1) (y + 1) (r - 1) (b - 1) 0x00D77800u
            let rc = { Left = x + 2; Top = y + 1; Right = r - 2; Bottom = b - 1 }
            let _ = drawTextCore hdc cw.Title rc (DT_CENTER ||| DT_VCENTER ||| DT_SINGLELINE)
            ()
    elif cw.ClassAtom = 0xC002 then // EDIT
        fillSolid hdc x y r b 0x00FFFFFFu
        strokeRect hdc x y r b (if isFocused then 0x00D77800u else 0x00888888u)
        let rc = { Left = x + 4; Top = y + 2; Right = r - 4; Bottom = b - 2 }
        let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_VCENTER ||| DT_SINGLELINE)
        if isFocused then
            let caretX = min (r - 4) (x + 5 + cw.Title.Length * 7)
            fillSolid hdc caretX (y + 3) (caretX + 2) (b - 3) 0x00000000u
    elif cw.ClassAtom = 0xC004 then // LISTBOX
        fillSolid hdc x y r b 0x00FFFFFFu
        strokeRect hdc x y r b 0x00888888u
        let mutable rowY = y + 2
        let mutable i = 0
        while i < cw.CtrlItemCount && rowY + 15 <= b - 2 do
            if i = cw.SelectedIdx then
                fillSolid hdc (x + 2) rowY (r - 2) (rowY + 15) 0x00D77800u
                setDcText hdc 0x00FFFFFFu
            else
                setDcText hdc 0x00111111u
            let rc = { Left = x + 5; Top = rowY; Right = r - 4; Bottom = rowY + 15 }
            let _ = drawTextCore hdc cw.CtrlItems.[i].Text rc (DT_LEFT ||| DT_SINGLELINE)
            rowY <- rowY + 16
            i <- i + 1
    elif cw.ClassAtom = 0xC006 then // COMBOBOX (draw collapsed edit/button height, not full dropdown height!)
        let cb = y + min (max cw.Height 20) 24
        fillSolid hdc x y r cb 0x00FFFFFFu
        strokeRect hdc x y r cb 0x00888888u
        fillSolid hdc (max x (r - 18)) (y + 1) (r - 1) (cb - 1) 0x00E0E0E0u
        let rc = { Left = x + 4; Top = y + 2; Right = max (x + 4) (r - 20); Bottom = cb - 2 }
        let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_VCENTER ||| DT_SINGLELINE)
        let arrow = [| int 'v' |]
        let arc = { Left = max x (r - 17); Top = y + 2; Right = r - 1; Bottom = cb - 2 }
        let _ = drawTextCore hdc arrow arc (DT_CENTER ||| DT_VCENTER ||| DT_SINGLELINE)
        ()
    elif cw.ClassAtom = 0xC007 then // SysTreeView32
        fillSolid hdc x y r b 0x00FFFFFFu
        strokeRect hdc x y r b 0x00888888u
        let mutable rowY = y + 4
        let mutable i = 0
        while i < cw.CtrlItemCount && rowY + 17 <= b - 2 do
            let it = cw.CtrlItems.[i]
            let indent = 6 + it.Depth * 14
            if i = cw.SelectedIdx then
                fillSolid hdc (x + 2) rowY (r - 2) (rowY + 17) 0x00D77800u
                setDcText hdc 0x00FFFFFFu
            else
                setDcText hdc 0x00111111u
            fillSolid hdc (x + indent) (rowY + 5) (x + indent + 5) (rowY + 10) (if i = cw.SelectedIdx then 0x00FFFFFFu else 0x00777777u)
            let rc = { Left = x + indent + 9; Top = rowY + 1; Right = r - 4; Bottom = rowY + 17 }
            let _ = drawTextCore hdc it.Text rc (DT_LEFT ||| DT_SINGLELINE)
            rowY <- rowY + 18
            i <- i + 1
    else
        fillSolid hdc x y r b 0x00FAFAFAu
        strokeRect hdc x y r b 0x00AAAAAAu
        if cw.Title.Length > 0 then
            let rc = { Left = x + 4; Top = y + 2; Right = r - 4; Bottom = b - 2 }
            let _ = drawTextCore hdc cw.Title rc (DT_LEFT ||| DT_SINGLELINE)
            ()

let compositeTopLevelWindow (hwnd: int64) : unit =
    match lookupWindow hwnd with
    | None -> ()
    | Some w when not w.Visible -> ()
    | Some w ->
        // Ensure client surface encloses all visible controls cleanly (no clipped bottom buttons!)
        let mutable needW = w.ClientWidth
        let mutable needH = w.ClientHeight
        iterWindows (fun cw ->
            if cw.Parent = hwnd && cw.Visible && cw.X >= 0 && cw.Y >= 0 && cw.Width > 0 && cw.Height > 0 then
                let effH = if cw.ClassAtom = 0xC006 then min cw.Height 24 else cw.Height
                let cr = cw.X + cw.Width + 10
                let cb = cw.Y + effH + 10
                if cr > needW && cr <= 1200 then needW <- cr
                if cb > needH && cb <= 800 then needH <- cb
            true)
        if needW > w.ClientWidth then w.ClientWidth <- needW
        if needH > w.ClientHeight then w.ClientHeight <- needH
        match ensureWindowSurface w with
        | None -> ()
        | Some bm ->
            let hdc = allocDC (SurfaceDC bm) bm.Width bm.Height
            if hdc <> 0L then
                fillSolid hdc 0 0 bm.Width bm.Height 0x00F0F0F0u
                iterWindows (fun cw ->
                    if cw.Parent = hwnd && cw.Visible && cw.X >= 0 && cw.Y >= 0 && cw.ClassAtom = 0xC001 && (cw.Style &&& 0xFu) = 7u then
                        drawControlOnDC hdc cw
                    true)
                iterWindows (fun cw ->
                    if cw.Parent = hwnd && cw.Visible && cw.X >= 0 && cw.Y >= 0 && cw.ClassAtom <> 0xC007 && not (cw.ClassAtom = 0xC001 && (cw.Style &&& 0xFu) = 7u) then
                        drawControlOnDC hdc cw
                    true)
                iterWindows (fun cw ->
                    if cw.Parent = hwnd && cw.Visible && cw.X >= 0 && cw.Y >= 0 && cw.ClassAtom = 0xC007 then
                        drawControlOnDC hdc cw
                    true)
                let _ = deleteDC hdc
                w.Dirty <- false
                w.DirtyRect <- None
                presentCount <- presentCount + 1L
                if presentCallback <> 0L then
                    let _ = callRaw6 presentCallback hwnd bm.Bits (int64 bm.Width) (int64 bm.Height) (int64 bm.Stride) 1L
                    ()

let installCompositeHook () : unit =
    compositeTopLevelHook <- Some compositeTopLevelWindow
