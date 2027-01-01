/// Thin Win64 ABI PE-boundary shims (`UnmanagedCallersOnly`) for Pure-F# `user32.dll`
/// inside unified single-heap `rbt_nt.dll` (paired directly with `gdi32.dll` & `msimg32.dll`).
///
/// Crysis per-frame hot paths (`PeekMessageA/W`, `DispatchMessageA/W`, `GetCursorPos`,
/// `SetCursorPos`, `ClipCursor`, `GetKeyState`, `GetAsyncKeyState`, `GetClientRect`,
/// `GetWindowRect`, `ClientToScreen`, `GetFocus`, `GetActiveWindow`, `GetForegroundWindow`,
/// `GetDC`, `ReleaseDC`) are zero-allocation, zero-cross-root-trap in-process F# fast paths.
module RbtUserExports

open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont
open RbtGdiRaster
open RbtUserTypes
open RbtUserCore
open RbtUserRes

let inline private i32 (v: int64) : int = int v
let inline private u32 (v: int64) : uint32 = uint32 (v &&& 0xFFFFFFFFL)
let inline private boolRes (b: bool) : int64 = if b then 1L else 0L

let private writePt (ptr: int64) (x: int) (y: int) : unit =
    if validRange ptr 8L then
        ptrWrite32 ptr x
        ptrWrite32 (ptr + 4L) y

let private writeRc (ptr: int64) (r: GdiRect) : unit =
    if validRange ptr 16L then
        ptrWrite32 ptr r.Left
        ptrWrite32 (ptr + 4L) r.Top
        ptrWrite32 (ptr + 8L) r.Right
        ptrWrite32 (ptr + 12L) r.Bottom

let private readRc (ptr: int64) : GdiRect option =
    if validRange ptr 16L then
        Some
            { Left = ptrRead32 ptr
              Top = ptrRead32 (ptr + 4L)
              Right = ptrRead32 (ptr + 8L)
              Bottom = ptrRead32 (ptr + 12L) }
    else None

let private isIntResource (p: int64) : bool =
    p > 0L && (p &&& (~~~0xFFFFL)) = 0L

let private readMsgStruct (lpMsg: int64) : QueuedMsg =
    { Hwnd = ptrRead64 lpMsg
      Message = ptrRead32 (lpMsg + 8L)
      WParam = ptrRead64 (lpMsg + 16L)
      LParam = ptrRead64 (lpMsg + 24L)
      Time = ptrReadU32 (lpMsg + 32L)
      PtX = ptrRead32 (lpMsg + 36L)
      PtY = ptrRead32 (lpMsg + 40L) }

// ---- Private Host / Compositor / Capability Bridge Exports ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_set_present")>]
#endif
let rbtUserSetPresent (cb: int64) : int64 =
    ensureUserInit ()
    installCompositeHook ()
    presentCallback <- cb
    0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_set_idle_pump")>]
#endif
let rbtUserSetIdlePump (cb: int64) : int64 =
    ensureUserInit ()
    installCompositeHook ()
    idlePumpCallback <- cb
    0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_composite_all")>]
#endif
let rbtUserCompositeAll () : int64 =
    ensureUserInit ()
    let mutable count = 0L
    iterWindows (fun w ->
        if w.Parent = 0L && w.Visible then
            match compositeTopLevelHook with
            | Some fn -> fn w.Handle; count <- count + 1L
            | None -> ()
        true)
    count

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_present_count")>]
#endif
let rbtUserPresentCount () : int64 =
    ensureUserInit ()
    presentCount

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_set_paste_broker")>]
#endif
let rbtUserSetPasteBroker (cb: int64) : int64 =
    ensureUserInit ()
    pasteBrokerCallback <- cb
    0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_grant_paste")>]
#endif
let rbtUserGrantPaste (granted: int64) : int64 =
    ensureUserInit ()
    clipboardPasteConsented <- (granted <> 0L)
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_inject_key")>]
#endif
let rbtUserInjectKey (vk: int64) (down: int64) : int64 =
    boolRes (injectKeyEvent (i32 vk) (down <> 0L))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_inject_mouse")>]
#endif
let rbtUserInjectMouse (hwnd: int64) (msg: int64) (cx: int64) (cy: int64) (wParam: int64) : int64 =
    boolRes (injectMouseEvent hwnd (i32 msg) (i32 cx) (i32 cy) wParam)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_set_focus")>]
#endif
let rbtUserSetFocus (hwnd: int64) : int64 =
    setFocusWindow hwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_advance_ticks")>]
#endif
let rbtUserAdvanceTicks (deltaMs: int64) : int64 =
    ensureUserInit ()
    tickNow <- tickNow + deltaMs
    tickNow

/// Zero-copy surface inspector for host compositor / in-heap D3D9:
/// writes { bits: int64 (+0), width: i32 (+8), height: i32 (+12), stride: i32 (+16) }.
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_get_surface")>]
#endif
let rbtUserGetSurface (hwnd: int64) (outInfo: int64) : int64 =
    if not (validRange outInfo 24L) then 0L
    else
        match getWindowSurfaceBitmap hwnd with
        | None -> 0L
        | Some bm ->
            ptrWrite64 outInfo bm.Bits
            ptrWrite32 (outInfo + 8L) bm.Width
            ptrWrite32 (outInfo + 12L) bm.Height
            ptrWrite32 (outInfo + 16L) bm.Stride
            ptrWrite32 (outInfo + 20L) bm.Bpp
            1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_reset")>]
#endif
let rbtUserReset () : int64 =
    resetUser ()
    0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_register_module")>]
#endif
let rbtUserRegisterModule (hMod: int64) : int64 =
    boolRes (registerModuleBase hMod)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_user_register_resource")>]
#endif
let rbtUserRegisterResource (hInst: int64) (resType: int64) (resId: int64) (namePtr: int64) (dataPtr: int64) (dataSize: int64) : int64 =
    let nm = if namePtr <> 0L then readWideCodeUnits namePtr 256 else Array.zeroCreate 0
    boolRes (registerResource hInst (i32 resType) (i32 resId) nm dataPtr (i32 dataSize))

// ---- Window Classes ----

let private registerClassExCore (lpwcx: int64) (wide: bool) : int64 =
    if not (validRange lpwcx 80L) then 0L
    else
        let cbSize = ptrRead32 lpwcx
        let namePtr = ptrRead64 (lpwcx + 64L)
        if cbSize <> 80 || namePtr = 0L || isIntResource namePtr then 0L
        else
            let clsName = if wide then readWideCodeUnits namePtr 256 else readAnsiCodeUnits namePtr 256
            if clsName.Length = 0 then 0L
            else
                let menuPtr = ptrRead64 (lpwcx + 56L)
                let menuName =
                    if menuPtr = 0L || isIntResource menuPtr then Array.zeroCreate 0
                    elif wide then readWideCodeUnits menuPtr 256
                    else readAnsiCodeUnits menuPtr 256
                let cls : WndClass =
                    { Atom = 0
                      ClassName = clsName
                      Style = ptrReadU32 (lpwcx + 4L)
                      WndProc = ptrRead64 (lpwcx + 8L)
                      ClsExtra = ptrRead32 (lpwcx + 16L)
                      WndExtra = ptrRead32 (lpwcx + 20L)
                      Instance = ptrRead64 (lpwcx + 24L)
                      Icon = ptrRead64 (lpwcx + 32L)
                      Cursor = ptrRead64 (lpwcx + 40L)
                      Background = ptrRead64 (lpwcx + 48L)
                      MenuName = menuName
                      IconSm = ptrRead64 (lpwcx + 72L)
                      IsUnicode = wide
                      RefCount = 0 }
                int64 (registerClassSlot cls)

let private registerClassCore (lpwc: int64) (wide: bool) : int64 =
    if not (validRange lpwc 72L) then 0L
    else
        let namePtr = ptrRead64 (lpwc + 64L)
        if namePtr = 0L || isIntResource namePtr then 0L
        else
            let clsName = if wide then readWideCodeUnits namePtr 256 else readAnsiCodeUnits namePtr 256
            if clsName.Length = 0 then 0L
            else
                let menuPtr = ptrRead64 (lpwc + 56L)
                let menuName =
                    if menuPtr = 0L || isIntResource menuPtr then Array.zeroCreate 0
                    elif wide then readWideCodeUnits menuPtr 256
                    else readAnsiCodeUnits menuPtr 256
                let cls : WndClass =
                    { Atom = 0
                      ClassName = clsName
                      Style = ptrReadU32 lpwc
                      WndProc = ptrRead64 (lpwc + 8L)
                      ClsExtra = ptrRead32 (lpwc + 16L)
                      WndExtra = ptrRead32 (lpwc + 20L)
                      Instance = ptrRead64 (lpwc + 24L)
                      Icon = ptrRead64 (lpwc + 32L)
                      Cursor = ptrRead64 (lpwc + 40L)
                      Background = ptrRead64 (lpwc + 48L)
                      MenuName = menuName
                      IconSm = 0L
                      IsUnicode = wide
                      RefCount = 0 }
                int64 (registerClassSlot cls)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterClassExW")>]
#endif
let u32RegisterClassExW (lpwcx: int64) : int64 = registerClassExCore lpwcx true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterClassExA")>]
#endif
let u32RegisterClassExA (lpwcx: int64) : int64 = registerClassExCore lpwcx false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterClassW")>]
#endif
let u32RegisterClassW (lpwc: int64) : int64 = registerClassCore lpwc true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterClassA")>]
#endif
let u32RegisterClassA (lpwc: int64) : int64 = registerClassCore lpwc false

let private unregisterClassCore (lpClassName: int64) (wide: bool) : int64 =
    if lpClassName = 0L then 0L
    elif isIntResource lpClassName then boolRes (unregisterClassByAtom (i32 lpClassName))
    else
        let name = if wide then readWideCodeUnits lpClassName 256 else readAnsiCodeUnits lpClassName 256
        boolRes (unregisterClassByName name)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnregisterClassW")>]
#endif
let u32UnregisterClassW (lpClassName: int64) (_hInst: int64) : int64 = unregisterClassCore lpClassName true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnregisterClassA")>]
#endif
let u32UnregisterClassA (lpClassName: int64) (_hInst: int64) : int64 = unregisterClassCore lpClassName false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassInfoExW")>]
#endif
let u32GetClassInfoExW (_hInst: int64) (lpName: int64) (lpwcx: int64) : int64 =
    if lpName = 0L || not (validRange lpwcx 80L) then 0L
    else
        let clsOpt =
            if isIntResource lpName then lookupClassByAtom (i32 lpName)
            else lookupClassByName (readWideCodeUnits lpName 256)
        match clsOpt with
        | None -> 0L
        | Some c ->
            ptrWrite32 lpwcx 80
            ptrWriteU32 (lpwcx + 4L) c.Style
            ptrWrite64 (lpwcx + 8L) c.WndProc
            ptrWrite32 (lpwcx + 16L) c.ClsExtra
            ptrWrite32 (lpwcx + 20L) c.WndExtra
            ptrWrite64 (lpwcx + 24L) c.Instance
            ptrWrite64 (lpwcx + 32L) c.Icon
            ptrWrite64 (lpwcx + 40L) c.Cursor
            ptrWrite64 (lpwcx + 48L) c.Background
            ptrWrite64 (lpwcx + 56L) 0L
            ptrWrite64 (lpwcx + 64L) lpName
            ptrWrite64 (lpwcx + 72L) c.IconSm
            1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassNameW")>]
#endif
let u32GetClassNameW (hwnd: int64) (lpClassName: int64) (nMaxCount: int64) : int64 =
    let cap = i32 nMaxCount
    match lookupWindow hwnd with
    | Some w when cap > 0 && validRange lpClassName (int64 cap * 2L) ->
        match lookupClassByAtom w.ClassAtom with
        | Some c ->
            writeWideFixed lpClassName c.ClassName cap
            int64 (if c.ClassName.Length < cap - 1 then c.ClassName.Length else cap - 1)
        | None -> 0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClassLongPtrW")>]
#endif
let u32GetClassLongPtrW (hwnd: int64) (idx: int64) : int64 =
    match lookupWindow hwnd with
    | Some w ->
        match lookupClassByAtom w.ClassAtom with
        | Some c ->
            let n = i32 idx
            if n = GCL_WNDPROC then c.WndProc
            elif n = GCL_STYLE then int64 c.Style
            elif n = GCL_HBRBACKGROUND then c.Background
            elif n = GCL_HCURSOR then c.Cursor
            elif n = GCL_HICON then c.Icon
            elif n = GCL_HICONSM then c.IconSm
            elif n = GCL_HMODULE then c.Instance
            elif n = GCL_CBCLSEXTRA then int64 c.ClsExtra
            elif n = GCL_CBWNDEXTRA then int64 c.WndExtra
            else 0L
        | None -> 0L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetClassLongPtrW")>]
#endif
let u32SetClassLongPtrW (hwnd: int64) (idx: int64) (newVal: int64) : int64 =
    match lookupWindow hwnd with
    | Some w ->
        match lookupClassByAtom w.ClassAtom with
        | Some c ->
            let n = i32 idx
            if n = GCL_WNDPROC then let p = c.WndProc in c.WndProc <- newVal; p
            elif n = GCL_STYLE then let p = int64 c.Style in c.Style <- u32 newVal; p
            elif n = GCL_HBRBACKGROUND then let p = c.Background in c.Background <- newVal; p
            elif n = GCL_HCURSOR then let p = c.Cursor in c.Cursor <- newVal; p
            elif n = GCL_HICON then let p = c.Icon in c.Icon <- newVal; p
            elif n = GCL_HICONSM then let p = c.IconSm in c.IconSm <- newVal; p
            else 0L
        | None -> 0L
    | None -> 0L

// ---- Window Creation, Lifecycle & Geometry ----

let private createWindowExCore (exStyle: int64) (lpClass: int64) (lpTitle: int64) (style: int64)
                               (x: int64) (y: int64) (w: int64) (h: int64)
                               (parent: int64) (menu: int64) (inst: int64) (param: int64) (wide: bool) : int64 =
    if lpClass = 0L then 0L
    else
        let clsOpt =
            if isIntResource lpClass then lookupClassByAtom (i32 lpClass)
            else
                let name = if wide then readWideCodeUnits lpClass 256 else readAnsiCodeUnits lpClass 256
                lookupClassByName name
        match clsOpt with
        | None -> 0L
        | Some cls ->
            let title =
                if lpTitle = 0L then Array.zeroCreate 0
                elif wide then readWideCodeUnits lpTitle 512
                else readAnsiCodeUnits lpTitle 512
            createWindow (u32 exStyle) cls.Atom title (u32 style) (i32 x) (i32 y) (i32 w) (i32 h) parent menu inst param wide

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateWindowExW")>]
#endif
let u32CreateWindowExW (ex: int64) (cls: int64) (title: int64) (style: int64)
                       (x: int64) (y: int64) (w: int64) (h: int64)
                       (parent: int64) (menu: int64) (inst: int64) (param: int64) : int64 =
    createWindowExCore ex cls title style x y w h parent menu inst param true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateWindowExA")>]
#endif
let u32CreateWindowExA (ex: int64) (cls: int64) (title: int64) (style: int64)
                       (x: int64) (y: int64) (w: int64) (h: int64)
                       (parent: int64) (menu: int64) (inst: int64) (param: int64) : int64 =
    createWindowExCore ex cls title style x y w h parent menu inst param false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyWindow")>]
#endif
let u32DestroyWindow (hwnd: int64) : int64 = boolRes (destroyWindow hwnd)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShowWindow")>]
#endif
let u32ShowWindow (hwnd: int64) (cmd: int64) : int64 = boolRes (showWindow hwnd (i32 cmd))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_UpdateWindow")>]
#endif
let u32UpdateWindow (hwnd: int64) : int64 = boolRes (updateWindow hwnd)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MoveWindow")>]
#endif
let u32MoveWindow (hwnd: int64) (x: int64) (y: int64) (w: int64) (h: int64) (repaint: int64) : int64 =
    let flags = SWP_NOZORDER ||| (if repaint = 0L then SWP_NOREDRAW else 0u)
    boolRes (setWindowPos hwnd (i32 x) (i32 y) (i32 w) (i32 h) flags)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowPos")>]
#endif
let u32SetWindowPos (hwnd: int64) (_insertAfter: int64) (x: int64) (y: int64) (cx: int64) (cy: int64) (flags: int64) : int64 =
    boolRes (setWindowPos hwnd (i32 x) (i32 y) (i32 cx) (i32 cy) (u32 flags))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_AdjustWindowRect")>]
#endif
let u32AdjustWindowRect (lprc: int64) (style: int64) (bMenu: int64) : int64 =
    match readRc lprc with
    | Some r ->
        writeRc lprc (adjustWindowRectEx r (u32 style) (bMenu <> 0L) 0u)
        1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_AdjustWindowRectEx")>]
#endif
let u32AdjustWindowRectEx (lprc: int64) (style: int64) (bMenu: int64) (exStyle: int64) : int64 =
    match readRc lprc with
    | Some r ->
        writeRc lprc (adjustWindowRectEx r (u32 style) (bMenu <> 0L) (u32 exStyle))
        1L
    | None -> 0L

// Crysis hot path: zero-allocation GetClientRect / GetWindowRect / ClientToScreen / ScreenToClient
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClientRect")>]
#endif
let u32GetClientRect (hwnd: int64) (lprc: int64) : int64 =
    if not (validRange lprc 16L) then 0L
    elif hwnd = DesktopSentinelHwnd then
        ptrWrite32 lprc 0; ptrWrite32 (lprc + 4L) 0
        ptrWrite32 (lprc + 8L) 1280; ptrWrite32 (lprc + 12L) 720
        1L
    else
        match lookupWindow hwnd with
        | Some w ->
            ptrWrite32 lprc 0
            ptrWrite32 (lprc + 4L) 0
            ptrWrite32 (lprc + 8L) w.ClientWidth
            ptrWrite32 (lprc + 12L) w.ClientHeight
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowRect")>]
#endif
let u32GetWindowRect (hwnd: int64) (lprc: int64) : int64 =
    if not (validRange lprc 16L) then 0L
    elif hwnd = DesktopSentinelHwnd then
        ptrWrite32 lprc 0; ptrWrite32 (lprc + 4L) 0
        ptrWrite32 (lprc + 8L) 1280; ptrWrite32 (lprc + 12L) 720
        1L
    else
        match lookupWindow hwnd with
        | Some w ->
            ptrWrite32 lprc w.X
            ptrWrite32 (lprc + 4L) w.Y
            ptrWrite32 (lprc + 8L) (w.X + w.Width)
            ptrWrite32 (lprc + 12L) (w.Y + w.Height)
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ClientToScreen")>]
#endif
let u32ClientToScreen (hwnd: int64) (lppt: int64) : int64 =
    if not (validRange lppt 8L) then 0L
    else
        match lookupWindow hwnd with
        | Some w ->
            ptrWrite32 lppt (ptrRead32 lppt + w.X + w.ClientOffsetX)
            ptrWrite32 (lppt + 4L) (ptrRead32 (lppt + 4L) + w.Y + w.ClientOffsetY)
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScreenToClient")>]
#endif
let u32ScreenToClient (hwnd: int64) (lppt: int64) : int64 =
    if not (validRange lppt 8L) then 0L
    else
        match lookupWindow hwnd with
        | Some w ->
            ptrWrite32 lppt (ptrRead32 lppt - (w.X + w.ClientOffsetX))
            ptrWrite32 (lppt + 4L) (ptrRead32 (lppt + 4L) - (w.Y + w.ClientOffsetY))
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapWindowPoints")>]
#endif
let u32MapWindowPoints (hwndFrom: int64) (hwndTo: int64) (lpPts: int64) (cPts: int64) : int64 =
    let count = i32 cPts
    if count <= 0 || not (validRange lpPts (int64 count * 8L)) then 0L
    else
        let fx, fy =
            match lookupWindow hwndFrom with
            | Some w -> w.X + w.ClientOffsetX, w.Y + w.ClientOffsetY
            | None -> 0, 0
        let tx, ty =
            match lookupWindow hwndTo with
            | Some w -> w.X + w.ClientOffsetX, w.Y + w.ClientOffsetY
            | None -> 0, 0
        let dx = fx - tx
        let dy = fy - ty
        let mutable i = 0
        while i < count do
            let off = lpPts + int64 i * 8L
            ptrWrite32 off (ptrRead32 off + dx)
            ptrWrite32 (off + 4L) (ptrRead32 (off + 4L) + dy)
            i <- i + 1
        (int64 (dy &&& 0xFFFF) <<< 16) ||| int64 (dx &&& 0xFFFF)

// ---- Painting, DCs & Invalidations ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_BeginPaint")>]
#endif
let u32BeginPaint (hwnd: int64) (lpPaint: int64) : int64 = beginPaint hwnd lpPaint

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndPaint")>]
#endif
let u32EndPaint (hwnd: int64) (lpPaint: int64) : int64 = boolRes (endPaint hwnd lpPaint)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDC")>]
#endif
let u32GetDC (hwnd: int64) : int64 = getWindowClientDC hwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDCEx")>]
#endif
let u32GetDCEx (hwnd: int64) (hrgnClip: int64) (_flags: int64) : int64 =
    let hdc = getWindowClientDC hwnd
    if hdc <> 0L && hrgnClip <> 0L && hrgnClip <> 1L then
        let _ = selectClipRgn hdc hrgnClip
        ()
    hdc

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowDC")>]
#endif
let u32GetWindowDC (hwnd: int64) : int64 = getWindowClientDC hwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseDC")>]
#endif
let u32ReleaseDC (hwnd: int64) (hdc: int64) : int64 = boolRes (releaseWindowDC hwnd hdc)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InvalidateRect")>]
#endif
let u32InvalidateRect (hwnd: int64) (lprc: int64) (_erase: int64) : int64 =
    let rcOpt = if lprc <> 0L then readRc lprc else None
    boolRes (invalidateRect hwnd rcOpt)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InvalidateRgn")>]
#endif
let u32InvalidateRgn (hwnd: int64) (_hrgn: int64) (_erase: int64) : int64 =
    boolRes (invalidateRect hwnd None)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ValidateRect")>]
#endif
let u32ValidateRect (hwnd: int64) (lprc: int64) : int64 =
    let rcOpt = if lprc <> 0L then readRc lprc else None
    boolRes (validateRect hwnd rcOpt)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RedrawWindow")>]
#endif
let u32RedrawWindow (hwnd: int64) (lprc: int64) (_hrgn: int64) (flags: int64) : int64 =
    let f = u32 flags
    let rcOpt = if lprc <> 0L then readRc lprc else None
    if (f &&& 0x0001u) <> 0u then let _ = invalidateRect hwnd rcOpt in ()
    if (f &&& 0x0100u) <> 0u then let _ = updateWindow hwnd in ()
    1L

// ---- Window Longs, Properties, Text & Queries ----

let private getWindowLongCore (hwnd: int64) (idx: int) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if idx = GWL_WNDPROC then w.WndProc
        elif idx = GWL_HINSTANCE then w.Instance
        elif idx = GWL_HWNDPARENT then w.Parent
        elif idx = GWL_ID then w.Menu
        elif idx = GWL_STYLE then int64 w.Style
        elif idx = GWL_EXSTYLE then int64 w.ExStyle
        elif idx = GWL_USERDATA then w.UserData
        elif idx >= 0 && (idx / 8) < w.ExtraLongs.Length then w.ExtraLongs.[idx / 8]
        else 0L

let private setWindowLongCore (hwnd: int64) (idx: int) (newVal: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if idx = GWL_WNDPROC then let p = w.WndProc in w.WndProc <- newVal; p
        elif idx = GWL_HINSTANCE then let p = w.Instance in w.Instance <- newVal; p
        elif idx = GWL_HWNDPARENT then let p = w.Parent in w.Parent <- newVal; p
        elif idx = GWL_ID then let p = w.Menu in w.Menu <- newVal; p
        elif idx = GWL_STYLE then let p = int64 w.Style in w.Style <- u32 newVal; p
        elif idx = GWL_EXSTYLE then let p = int64 w.ExStyle in w.ExStyle <- u32 newVal; p
        elif idx = GWL_USERDATA then let p = w.UserData in w.UserData <- newVal; p
        elif idx >= 0 && (idx / 8) < w.ExtraLongs.Length then
            let p = w.ExtraLongs.[idx / 8]
            w.ExtraLongs.[idx / 8] <- newVal
            if w.IsDialog && idx = 8 then w.DlgProc <- newVal
            p
        else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowLongPtrW")>]
#endif
let u32GetWindowLongPtrW (hwnd: int64) (idx: int64) : int64 = getWindowLongCore hwnd (i32 idx)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowLongPtrA")>]
#endif
let u32GetWindowLongPtrA (hwnd: int64) (idx: int64) : int64 = getWindowLongCore hwnd (i32 idx)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowLongPtrW")>]
#endif
let u32SetWindowLongPtrW (hwnd: int64) (idx: int64) (v: int64) : int64 = setWindowLongCore hwnd (i32 idx) v

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowLongPtrA")>]
#endif
let u32SetWindowLongPtrA (hwnd: int64) (idx: int64) (v: int64) : int64 = setWindowLongCore hwnd (i32 idx) v

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowLongW")>]
#endif
let u32GetWindowLongW (hwnd: int64) (idx: int64) : int64 = int64 (i32 (getWindowLongCore hwnd (i32 idx)))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowLongA")>]
#endif
let u32GetWindowLongA (hwnd: int64) (idx: int64) : int64 = int64 (i32 (getWindowLongCore hwnd (i32 idx)))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowLongW")>]
#endif
let u32SetWindowLongW (hwnd: int64) (idx: int64) (v: int64) : int64 = int64 (i32 (setWindowLongCore hwnd (i32 idx) (int64 (i32 v))))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowLongA")>]
#endif
let u32SetWindowLongA (hwnd: int64) (idx: int64) (v: int64) : int64 = int64 (i32 (setWindowLongCore hwnd (i32 idx) (int64 (i32 v))))

let private findPropSlot (w: UserWindow) (lpStr: int64) : int =
    let isAtom = isIntResource lpStr
    let keyAtom = if isAtom then i32 lpStr else 0
    let keyName = if isAtom || lpStr = 0L then Array.zeroCreate 0 else readWideCodeUnits lpStr 256
    let mutable i = 0
    let mutable found = -1
    while i < w.Props.Length && found < 0 do
        let p = w.Props.[i]
        if p.Active then
            if isAtom && p.AtomKey = keyAtom then found <- i
            elif not isAtom && p.AtomKey = 0 && sameCodeUnitsCI p.Name keyName then found <- i
        i <- i + 1
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetPropW")>]
#endif
let u32GetPropW (hwnd: int64) (lpStr: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when lpStr <> 0L ->
        let slot = findPropSlot w lpStr
        if slot >= 0 then w.Props.[slot].Value else 0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetPropW")>]
#endif
let u32SetPropW (hwnd: int64) (lpStr: int64) (hData: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when lpStr <> 0L ->
        let mutable slot = findPropSlot w lpStr
        if slot < 0 then
            let mutable i = 0
            while i < w.Props.Length && slot < 0 do
                if not w.Props.[i].Active then slot <- i
                i <- i + 1
        if slot < 0 then 0L
        else
            let p = w.Props.[slot]
            p.Active <- true
            if isIntResource lpStr then
                p.AtomKey <- i32 lpStr
                p.Name <- Array.zeroCreate 0
            else
                p.AtomKey <- 0
                p.Name <- readWideCodeUnits lpStr 256
            p.Value <- hData
            1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RemovePropW")>]
#endif
let u32RemovePropW (hwnd: int64) (lpStr: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when lpStr <> 0L ->
        let slot = findPropSlot w lpStr
        if slot >= 0 then
            let prev = w.Props.[slot].Value
            w.Props.[slot].Active <- false
            prev
        else 0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowTextW")>]
#endif
let u32SetWindowTextW (hwnd: int64) (lpStr: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when lpStr <> 0L ->
        w.Title <- readWideCodeUnits lpStr 512
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowTextA")>]
#endif
let u32SetWindowTextA (hwnd: int64) (lpStr: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when lpStr <> 0L ->
        w.Title <- readAnsiCodeUnits lpStr 512
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowTextW")>]
#endif
let u32GetWindowTextW (hwnd: int64) (lpStr: int64) (nMax: int64) : int64 =
    let cap = i32 nMax
    match lookupWindow hwnd with
    | Some w when cap > 0 && validRange lpStr (int64 cap * 2L) ->
        writeWideFixed lpStr w.Title cap
        int64 (if w.Title.Length < cap - 1 then w.Title.Length else cap - 1)
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowTextA")>]
#endif
let u32GetWindowTextA (hwnd: int64) (lpStr: int64) (nMax: int64) : int64 =
    let cap = i32 nMax
    match lookupWindow hwnd with
    | Some w when cap > 0 && validRange lpStr (int64 cap) ->
        writeAnsiFixed lpStr w.Title cap
        int64 (if w.Title.Length < cap - 1 then w.Title.Length else cap - 1)
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InternalGetWindowText")>]
#endif
let u32InternalGetWindowText (hwnd: int64) (lpStr: int64) (nMax: int64) : int64 =
    u32GetWindowTextW hwnd lpStr nMax

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowTextLengthW")>]
#endif
let u32GetWindowTextLengthW (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> int64 w.Title.Length | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowTextLengthA")>]
#endif
let u32GetWindowTextLengthA (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> int64 w.Title.Length | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsWindow")>]
#endif
let u32IsWindow (hwnd: int64) : int64 = boolRes ((lookupWindow hwnd).IsSome)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsWindowVisible")>]
#endif
let u32IsWindowVisible (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> boolRes w.Visible | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsWindowEnabled")>]
#endif
let u32IsWindowEnabled (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> boolRes w.Enabled | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnableWindow")>]
#endif
let u32EnableWindow (hwnd: int64) (bEnable: int64) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        let wasDisabled = not w.Enabled
        w.Enabled <- (bEnable <> 0L)
        if w.Enabled then w.Style <- w.Style &&& (~~~WS_DISABLED)
        else w.Style <- w.Style ||| WS_DISABLED
        let _ = sendMessage hwnd WM_ENABLE (if w.Enabled then 1L else 0L) 0L
        boolRes wasDisabled

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsIconic")>]
#endif
let u32IsIconic (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> boolRes w.Minimized | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsZoomed")>]
#endif
let u32IsZoomed (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> boolRes w.Maximized | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsWindowUnicode")>]
#endif
let u32IsWindowUnicode (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> boolRes w.IsUnicode | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetParent")>]
#endif
let u32GetParent (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> w.Parent | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetParent")>]
#endif
let u32SetParent (hwndChild: int64) (hwndNewParent: int64) : int64 =
    match lookupWindow hwndChild with
    | Some w -> let prev = w.Parent in w.Parent <- hwndNewParent; prev
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsChild")>]
#endif
let u32IsChild (hwndParent: int64) (hwnd: int64) : int64 =
    let mutable cur = hwnd
    let mutable hit = false
    let mutable steps = 0
    while cur <> 0L && not hit && steps < 32 do
        match lookupWindow cur with
        | Some w ->
            if w.Parent = hwndParent then hit <- true
            cur <- w.Parent
        | None -> cur <- 0L
        steps <- steps + 1
    boolRes hit

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenu")>]
#endif
let u32GetMenu (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> w.Menu | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDlgCtrlID")>]
#endif
let u32GetDlgCtrlID (hwnd: int64) : int64 =
    match lookupWindow hwnd with Some w -> w.Menu | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDlgItem")>]
#endif
let u32GetDlgItem (hDlg: int64) (nId: int64) : int64 =
    let mutable found = 0L
    iterWindows (fun w ->
        if w.Parent = hDlg && w.Menu = nId then
            found <- w.Handle
            false
        else true)
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetTopWindow")>]
#endif
let u32GetTopWindow (hwnd: int64) : int64 =
    let mutable found = 0L
    iterWindows (fun w ->
        if w.Parent = hwnd then
            found <- w.Handle
            false
        else true)
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindow")>]
#endif
let u32GetWindow (hwnd: int64) (uCmd: int64) : int64 =
    let cmd = i32 uCmd
    if cmd = 5 then u32GetTopWindow hwnd // GW_CHILD
    elif cmd = 4 then u32GetParent hwnd  // GW_OWNER
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowInfo")>]
#endif
let u32GetWindowInfo (hwnd: int64) (pwi: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when validRange pwi 60L ->
        ptrWrite32 pwi 60
        ptrWrite32 (pwi + 4L) w.X
        ptrWrite32 (pwi + 8L) w.Y
        ptrWrite32 (pwi + 12L) (w.X + w.Width)
        ptrWrite32 (pwi + 16L) (w.Y + w.Height)
        ptrWrite32 (pwi + 20L) (w.X + w.ClientOffsetX)
        ptrWrite32 (pwi + 24L) (w.Y + w.ClientOffsetY)
        ptrWrite32 (pwi + 28L) (w.X + w.ClientOffsetX + w.ClientWidth)
        ptrWrite32 (pwi + 32L) (w.Y + w.ClientOffsetY + w.ClientHeight)
        ptrWriteU32 (pwi + 36L) w.Style
        ptrWriteU32 (pwi + 40L) w.ExStyle
        ptrWrite32 (pwi + 44L) (if activeHwnd = hwnd then 1 else 0)
        ptrWrite32 (pwi + 48L) w.ClientOffsetX
        ptrWrite32 (pwi + 52L) w.ClientOffsetY
        ptrWrite16 (pwi + 56L) w.ClassAtom
        ptrWrite16 (pwi + 58L) 0x0601
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowPlacement")>]
#endif
let u32GetWindowPlacement (hwnd: int64) (lpwndpl: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when validRange lpwndpl 44L ->
        zeroNative lpwndpl 44L
        ptrWrite32 lpwndpl 44
        let cmd =
            if not w.Visible then SW_HIDE
            elif w.Minimized then SW_SHOWMINIMIZED
            elif w.Maximized then SW_SHOWMAXIMIZED
            else SW_SHOWNORMAL
        ptrWrite32 (lpwndpl + 8L) cmd
        ptrWrite32 (lpwndpl + 28L) w.X
        ptrWrite32 (lpwndpl + 32L) w.Y
        ptrWrite32 (lpwndpl + 36L) (w.X + w.Width)
        ptrWrite32 (lpwndpl + 40L) (w.Y + w.Height)
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowPlacement")>]
#endif
let u32SetWindowPlacement (hwnd: int64) (lpwndpl: int64) : int64 =
    match lookupWindow hwnd with
    | Some _ when validRange lpwndpl 44L ->
        let cmd = ptrRead32 (lpwndpl + 8L)
        let l = ptrRead32 (lpwndpl + 28L)
        let t = ptrRead32 (lpwndpl + 32L)
        let r = ptrRead32 (lpwndpl + 36L)
        let b = ptrRead32 (lpwndpl + 40L)
        let _ = setWindowPos hwnd l t (r - l) (b - t) SWP_NOZORDER
        let _ = showWindow hwnd cmd
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetWindowRgn")>]
#endif
let u32GetWindowRgn (hwnd: int64) (hrgn: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when w.WindowRgn <> 0L -> int64 (combineRgn hrgn w.WindowRgn 0L RGN_COPY)
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowRgn")>]
#endif
let u32SetWindowRgn (hwnd: int64) (hrgn: int64) (bRedraw: int64) : int64 =
    match lookupWindow hwnd with
    | Some w ->
        w.WindowRgn <- hrgn
        if bRedraw <> 0L then let _ = invalidateRect hwnd None in ()
        1L
    | None -> 0L

// ---- Message Loop (Crysis Hot Path: Zero-Alloc PeekMessageA/W & DispatchMessageA/W) ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PeekMessageW")>]
#endif
let u32PeekMessageW (lpMsg: int64) (hwnd: int64) (wMin: int64) (wMax: int64) (wRemove: int64) : int64 =
    boolRes (peekMessageDirect lpMsg hwnd (i32 wMin) (i32 wMax) (u32 wRemove))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PeekMessageA")>]
#endif
let u32PeekMessageA (lpMsg: int64) (hwnd: int64) (wMin: int64) (wMax: int64) (wRemove: int64) : int64 =
    boolRes (peekMessageDirect lpMsg hwnd (i32 wMin) (i32 wMax) (u32 wRemove))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMessageW")>]
#endif
let u32GetMessageW (lpMsg: int64) (hwnd: int64) (wMin: int64) (wMax: int64) : int64 =
    if not (validRange lpMsg 48L) then -1L
    else
        let mutable got = peekMessageDirect lpMsg hwnd (i32 wMin) (i32 wMax) PM_REMOVE
        while not got && idlePumpCallback <> 0L do
            iterWindows (fun w ->
                if w.Parent = 0L && w.Visible then
                    match compositeTopLevelHook with
                    | Some fn -> fn w.Handle
                    | None -> ()
                true)
            let keepGoing = callRaw2 idlePumpCallback 0L 0L
            if keepGoing = 0L then
                got <- true
                ptrWrite64 lpMsg 0L
                ptrWrite32 (lpMsg + 8L) WM_QUIT
            else
                got <- peekMessageDirect lpMsg hwnd (i32 wMin) (i32 wMax) PM_REMOVE
        if got then
            if ptrRead32 (lpMsg + 8L) = WM_QUIT then 0L else 1L
        else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMessageA")>]
#endif
let u32GetMessageA (lpMsg: int64) (hwnd: int64) (wMin: int64) (wMax: int64) : int64 =
    u32GetMessageW lpMsg hwnd wMin wMax

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TranslateMessage")>]
#endif
let u32TranslateMessage (lpMsg: int64) : int64 =
    if not (validRange lpMsg 48L) then 0L
    else boolRes (translateMessage (readMsgStruct lpMsg))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DispatchMessageW")>]
#endif
let u32DispatchMessageW (lpMsg: int64) : int64 =
    if not (validRange lpMsg 48L) then 0L
    else dispatchMessage (readMsgStruct lpMsg)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DispatchMessageA")>]
#endif
let u32DispatchMessageA (lpMsg: int64) : int64 =
    u32DispatchMessageW lpMsg

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PostMessageW")>]
#endif
let u32PostMessageW (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    boolRes (postMessage hwnd (i32 msg) wp lp)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PostMessageA")>]
#endif
let u32PostMessageA (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    boolRes (postMessage hwnd (i32 msg) wp lp)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PostQuitMessage")>]
#endif
let u32PostQuitMessage (nExitCode: int64) : int64 =
    setQuitFlag nExitCode
    0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendMessageW")>]
#endif
let u32SendMessageW (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    sendMessage hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendMessageA")>]
#endif
let u32SendMessageA (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    sendMessage hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SendDlgItemMessageW")>]
#endif
let u32SendDlgItemMessageW (hDlg: int64) (nId: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    let hItem = u32GetDlgItem hDlg nId
    if hItem <> 0L then sendMessage hItem (i32 msg) wp lp else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DefWindowProcW")>]
#endif
let u32DefWindowProcW (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    defWindowProc hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DefWindowProcA")>]
#endif
let u32DefWindowProcA (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    defWindowProc hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CallWindowProcW")>]
#endif
let u32CallWindowProcW (fn: int64) (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    callWindowProc fn hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CallWindowProcA")>]
#endif
let u32CallWindowProcA (fn: int64) (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    callWindowProc fn hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_RegisterWindowMessageW")>]
#endif
let u32RegisterWindowMessageW (lpStr: int64) : int64 =
    if lpStr = 0L then 0L
    else
        let id = nextRegMsg
        nextRegMsg <- if nextRegMsg >= 0xFFFF then 0xC000 else nextRegMsg + 1
        int64 id

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMessagePos")>]
#endif
let u32GetMessagePos () : int64 = lastMsgPos

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMessageTime")>]
#endif
let u32GetMessageTime () : int64 = int64 lastMsgTime

// ---- Focus, Capture, Keyboard (Focus-Scoped!), Cursor, Caret & Timers ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetFocus")>]
#endif
let u32SetFocus (hwnd: int64) : int64 = setFocusWindow hwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetFocus")>]
#endif
let u32GetFocus () : int64 = ensureUserInit (); focusHwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetActiveWindow")>]
#endif
let u32GetActiveWindow () : int64 = ensureUserInit (); activeHwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetForegroundWindow")>]
#endif
let u32GetForegroundWindow () : int64 = ensureUserInit (); activeHwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetForegroundWindow")>]
#endif
let u32SetForegroundWindow (hwnd: int64) : int64 =
    match lookupWindow hwnd with
    | Some _ ->
        activeHwnd <- hwnd
        let _ = setFocusWindow hwnd
        1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetCapture")>]
#endif
let u32SetCapture (hwnd: int64) : int64 =
    let prev = captureHwnd
    captureHwnd <- if (lookupWindow hwnd).IsSome then hwnd else 0L
    prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReleaseCapture")>]
#endif
let u32ReleaseCapture () : int64 =
    captureHwnd <- 0L
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCapture")>]
#endif
let u32GetCapture () : int64 = ensureUserInit (); captureHwnd

// Focus-scoped zero-alloc Crysis hot paths: return 0 when no window in this process has focus!
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetKeyState")>]
#endif
let u32GetKeyState (nVirtKey: int64) : int64 = int64 (getKeyStateScoped (i32 nVirtKey))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetAsyncKeyState")>]
#endif
let u32GetAsyncKeyState (vKey: int64) : int64 = int64 (getKeyStateScoped (i32 vKey))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetCursorPos")>]
#endif
let u32GetCursorPos (lppt: int64) : int64 =
    if not (validRange lppt 8L) then 0L
    else
        ptrWrite32 lppt cursorX
        ptrWrite32 (lppt + 4L) cursorY
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetCursorPos")>]
#endif
let u32SetCursorPos (x: int64) (y: int64) : int64 =
    let mutable nx = i32 x
    let mutable ny = i32 y
    if cursorClipped then
        if nx < cursorClipL then nx <- cursorClipL
        if nx >= cursorClipR then nx <- cursorClipR - 1
        if ny < cursorClipT then ny <- cursorClipT
        if ny >= cursorClipB then ny <- cursorClipB - 1
    cursorX <- nx
    cursorY <- ny
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ClipCursor")>]
#endif
let u32ClipCursor (lprc: int64) : int64 =
    if lprc = 0L then
        cursorClipped <- false
        1L
    else
        match readRc lprc with
        | Some r ->
            cursorClipped <- true
            cursorClipL <- r.Left
            cursorClipT <- r.Top
            cursorClipR <- r.Right
            cursorClipB <- r.Bottom
            1L
        | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShowCursor")>]
#endif
let u32ShowCursor (bShow: int64) : int64 =
    if bShow <> 0L then cursorShowCount <- cursorShowCount + 1
    else cursorShowCount <- cursorShowCount - 1
    int64 cursorShowCount

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetCursor")>]
#endif
let u32SetCursor (hCursor: int64) : int64 =
    let prev = currentCursor
    currentCursor <- hCursor
    prev

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetTimer")>]
#endif
let u32SetTimer (hwnd: int64) (nId: int64) (uElapse: int64) (lpTimerFunc: int64) : int64 =
    setTimer hwnd nId (uElapse &&& 0xFFFFFFFFL) lpTimerFunc

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_KillTimer")>]
#endif
let u32KillTimer (hwnd: int64) (uId: int64) : int64 = boolRes (killTimer hwnd uId)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateCaret")>]
#endif
let u32CreateCaret (hwnd: int64) (_hbmp: int64) (w: int64) (h: int64) : int64 =
    if (lookupWindow hwnd).IsNone then 0L
    else
        caret.OwnerHwnd <- hwnd
        caret.Width <- if i32 w > 0 then i32 w else 1
        caret.Height <- if i32 h > 0 then i32 h else 16
        caret.Visible <- false
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyCaret")>]
#endif
let u32DestroyCaret () : int64 =
    caret.OwnerHwnd <- 0L
    caret.Visible <- false
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetCaretPos")>]
#endif
let u32SetCaretPos (x: int64) (y: int64) : int64 =
    caret.X <- i32 x
    caret.Y <- i32 y
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShowCaret")>]
#endif
let u32ShowCaret (hwnd: int64) : int64 =
    if hwnd = 0L || caret.OwnerHwnd = hwnd then
        caret.Visible <- true
        1L
    else 0L

// ---- Keyboard Layout / Translation Helpers (Crysis) ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetKeyboardLayout")>]
#endif
let u32GetKeyboardLayout (_tid: int64) : int64 = 0x04090409L // US English

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetKeyboardType")>]
#endif
let u32GetKeyboardType (nTypeFlag: int64) : int64 =
    let f = i32 nTypeFlag
    if f = 0 then 4L // Enhanced 101/102-key keyboard
    elif f = 1 then 0L
    elif f = 2 then 12L // 12 function keys
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapVirtualKeyW")>]
#endif
let u32MapVirtualKeyW (uCode: int64) (uMapType: int64) : int64 =
    let c = i32 uCode
    let t = i32 uMapType
    if t = 2 then int64 (vkToChar c false false) // MAPVK_VK_TO_CHAR
    else int64 (c &&& 0xFF)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapVirtualKeyA")>]
#endif
let u32MapVirtualKeyA (uCode: int64) (uMapType: int64) : int64 = u32MapVirtualKeyW uCode uMapType

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapVirtualKeyExA")>]
#endif
let u32MapVirtualKeyExA (uCode: int64) (uMapType: int64) (_hkl: int64) : int64 = u32MapVirtualKeyW uCode uMapType

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ToUnicode")>]
#endif
let u32ToUnicode (wVirtKey: int64) (_wScan: int64) (lpKeyState: int64) (pwszBuff: int64) (cchBuff: int64) (_wFlags: int64) : int64 =
    if i32 cchBuff < 1 || not (validRange pwszBuff 2L) then 0L
    else
        let shift = lpKeyState <> 0L && validRange lpKeyState 256L && (ptrRead8 (lpKeyState + int64 VK_SHIFT) &&& 0x80) <> 0
        let caps = lpKeyState <> 0L && validRange lpKeyState 256L && (ptrRead8 (lpKeyState + int64 VK_CAPITAL) &&& 1) <> 0
        let ch = vkToChar (i32 wVirtKey) shift caps
        if ch <> 0 then
            ptrWrite16 pwszBuff ch
            1L
        else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ToAsciiEx")>]
#endif
let u32ToAsciiEx (uVirtKey: int64) (_uScan: int64) (lpKeyState: int64) (lpChar: int64) (_uFlags: int64) (_hkl: int64) : int64 =
    if not (validRange lpChar 2L) then 0L
    else
        let shift = lpKeyState <> 0L && validRange lpKeyState 256L && (ptrRead8 (lpKeyState + int64 VK_SHIFT) &&& 0x80) <> 0
        let ch = vkToChar (i32 uVirtKey) shift false
        if ch > 0 && ch < 128 then
            ptrWrite16 lpChar ch
            1L
        else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDoubleClickTime")>]
#endif
let u32GetDoubleClickTime () : int64 = 500L

// ---- User32 High-Level Drawing Primitives (Direct In-Heap GDI32 Calls!) ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FillRect")>]
#endif
let u32FillRect (hdc: int64) (lprc: int64) (hbr: int64) : int64 =
    let effBr = if hbr > 0L && hbr <= 32L then getSysColorBrushHandle (i32 hbr - 1) else hbr
    match readRc lprc with
    | Some r -> boolRes (fillRectWithBrush hdc r.Left r.Top r.Right r.Bottom effBr)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FrameRect")>]
#endif
let u32FrameRect (hdc: int64) (lprc: int64) (hbr: int64) : int64 =
    let effBr = if hbr > 0L && hbr <= 32L then getSysColorBrushHandle (i32 hbr - 1) else hbr
    match readRc lprc with
    | Some r -> boolRes (frameRectWithBrush hdc r.Left r.Top r.Right r.Bottom effBr)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InvertRect")>]
#endif
let u32InvertRect (hdc: int64) (lprc: int64) : int64 =
    match readRc lprc with
    | Some r -> boolRes (invertRect hdc r.Left r.Top r.Right r.Bottom)
    | None -> 0L

let private drawTextAbi (hdc: int64) (lpchText: int64) (cch: int) (lprc: int64) (fmt: int) (wide: bool) : int64 =
    if lpchText = 0L then 0L
    else
        match readRc lprc with
        | None -> 0L
        | Some rc ->
            let chars =
                if cch < 0 then
                    if wide then readWideCodeUnits lpchText 4096 else readAnsiCodeUnits lpchText 4096
                else
                    if wide then readWideExact lpchText cch else readAnsiExact lpchText cch
            let h, outRc = drawTextCore hdc chars rc fmt
            if (fmt &&& DT_CALCRECT) <> 0 then writeRc lprc outRc
            int64 h

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawTextW")>]
#endif
let u32DrawTextW (hdc: int64) (lpStr: int64) (cch: int64) (lprc: int64) (fmt: int64) : int64 =
    drawTextAbi hdc lpStr (i32 cch) lprc (i32 fmt) true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawTextA")>]
#endif
let u32DrawTextA (hdc: int64) (lpStr: int64) (cch: int64) (lprc: int64) (fmt: int64) : int64 =
    drawTextAbi hdc lpStr (i32 cch) lprc (i32 fmt) false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawTextExA")>]
#endif
let u32DrawTextExA (hdc: int64) (lpStr: int64) (cch: int64) (lprc: int64) (fmt: int64) (_dtp: int64) : int64 =
    drawTextAbi hdc lpStr (i32 cch) lprc (i32 fmt) false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawTextExW")>]
#endif
let u32DrawTextExW (hdc: int64) (lpStr: int64) (cch: int64) (lprc: int64) (fmt: int64) (_dtp: int64) : int64 =
    drawTextAbi hdc lpStr (i32 cch) lprc (i32 fmt) true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawEdge")>]
#endif
let u32DrawEdge (hdc: int64) (lprc: int64) (edge: int64) (flags: int64) : int64 =
    match readRc lprc with
    | Some r -> boolRes (drawEdgeCore hdc r (i32 edge) (i32 flags))
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawFocusRect")>]
#endif
let u32DrawFocusRect (hdc: int64) (lprc: int64) : int64 =
    match readRc lprc with
    | Some r -> boolRes (drawFocusRectCore hdc r)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawFrameControl")>]
#endif
let u32DrawFrameControl (hdc: int64) (lprc: int64) (_uType: int64) (uState: int64) : int64 =
    match readRc lprc with
    | Some r ->
        let _ = fillRectWithBrush hdc r.Left r.Top r.Right r.Bottom (getSysColorBrushHandle 15)
        let pushed = (i32 uState &&& 0x0200) <> 0
        let edge = if pushed then (BDR_SUNKENOUTER ||| BDR_SUNKENINNER) else (BDR_RAISEDOUTER ||| BDR_RAISEDINNER)
        boolRes (drawEdgeCore hdc r edge BF_RECT)
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TabbedTextOutW")>]
#endif
let u32TabbedTextOutW (hdc: int64) (x: int64) (y: int64) (lpStr: int64) (c: int64)
                      (_nTab: int64) (_lpnTab: int64) (_nTabOrigin: int64) : int64 =
    let count = i32 c
    if count <= 0 || not (validRange lpStr (int64 count * 2L)) then 0L
    else
        let chars = readWideExact lpStr count
        let _ = extTextOut hdc (i32 x) (i32 y) 0 None chars None
        match getTextExtentPoint32 hdc chars with
        | Some (w, h) -> (int64 (h &&& 0xFFFF) <<< 16) ||| int64 (w &&& 0xFFFF)
        | None -> 0L

// ---- Rect Utilities ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetRect")>]
#endif
let u32SetRect (lprc: int64) (l: int64) (t: int64) (r: int64) (b: int64) : int64 =
    if not (validRange lprc 16L) then 0L
    else
        ptrWrite32 lprc (i32 l); ptrWrite32 (lprc + 4L) (i32 t)
        ptrWrite32 (lprc + 8L) (i32 r); ptrWrite32 (lprc + 12L) (i32 b)
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetRectEmpty")>]
#endif
let u32SetRectEmpty (lprc: int64) : int64 = u32SetRect lprc 0L 0L 0L 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyRect")>]
#endif
let u32CopyRect (dst: int64) (src: int64) : int64 =
    match readRc src with
    | Some r when validRange dst 16L -> writeRc dst r; 1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_InflateRect")>]
#endif
let u32InflateRect (lprc: int64) (dx: int64) (dy: int64) : int64 =
    match readRc lprc with
    | Some r ->
        let idx = i32 dx
        let idy = i32 dy
        writeRc lprc { Left = r.Left - idx; Top = r.Top - idy; Right = r.Right + idx; Bottom = r.Bottom + idy }
        1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_OffsetRect")>]
#endif
let u32OffsetRect (lprc: int64) (dx: int64) (dy: int64) : int64 =
    match readRc lprc with
    | Some r ->
        let idx = i32 dx
        let idy = i32 dy
        writeRc lprc { Left = r.Left + idx; Top = r.Top + idy; Right = r.Right + idx; Bottom = r.Bottom + idy }
        1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IntersectRect")>]
#endif
let u32IntersectRect (dst: int64) (s1: int64) (s2: int64) : int64 =
    match readRc s1, readRc s2 with
    | Some a, Some b when validRange dst 16L ->
        let l = if a.Left > b.Left then a.Left else b.Left
        let t = if a.Top > b.Top then a.Top else b.Top
        let r = if a.Right < b.Right then a.Right else b.Right
        let bot = if a.Bottom < b.Bottom then a.Bottom else b.Bottom
        if l < r && t < bot then
            writeRc dst { Left = l; Top = t; Right = r; Bottom = bot }
            1L
        else
            writeRc dst { Left = 0; Top = 0; Right = 0; Bottom = 0 }
            0L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnionRect")>]
#endif
let u32UnionRect (dst: int64) (s1: int64) (s2: int64) : int64 =
    match readRc s1, readRc s2 with
    | Some a, Some b when validRange dst 16L ->
        let aEmpty = a.Left >= a.Right || a.Top >= a.Bottom
        let bEmpty = b.Left >= b.Right || b.Top >= b.Bottom
        if aEmpty && bEmpty then writeRc dst { Left = 0; Top = 0; Right = 0; Bottom = 0 }; 0L
        elif aEmpty then writeRc dst b; 1L
        elif bEmpty then writeRc dst a; 1L
        else
            writeRc dst
                { Left = if a.Left < b.Left then a.Left else b.Left
                  Top = if a.Top < b.Top then a.Top else b.Top
                  Right = if a.Right > b.Right then a.Right else b.Right
                  Bottom = if a.Bottom > b.Bottom then a.Bottom else b.Bottom }
            1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SubtractRect")>]
#endif
let u32SubtractRect (dst: int64) (s1: int64) (s2: int64) : int64 =
    match readRc s1, readRc s2 with
    | Some a, Some b when validRange dst 16L ->
        let res = rgnCombineRects (rgnRect a.Left a.Top a.Right a.Bottom) (rgnRect b.Left b.Top b.Right b.Bottom) RGN_DIFF
        if res.Length = 0 then writeRc dst { Left = 0; Top = 0; Right = 0; Bottom = 0 }; 0L
        else writeRc dst (rgnBounds res); 1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EqualRect")>]
#endif
let u32EqualRect (s1: int64) (s2: int64) : int64 =
    match readRc s1, readRc s2 with
    | Some a, Some b -> boolRes (a.Left = b.Left && a.Top = b.Top && a.Right = b.Right && a.Bottom = b.Bottom)
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsRectEmpty")>]
#endif
let u32IsRectEmpty (lprc: int64) : int64 =
    match readRc lprc with
    | Some r -> boolRes (r.Left >= r.Right || r.Top >= r.Bottom)
    | None -> 1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_PtInRect")>]
#endif
let u32PtInRect (lprc: int64) (ptPacked: int64) : int64 =
    // Win64 passes POINT (8 bytes) by value packed in one 64-bit register: low32=x, high32=y!
    let px = int (int32 (ptPacked &&& 0xFFFFFFFFL))
    let py = int (int32 ((ptPacked >>> 32) &&& 0xFFFFFFFFL))
    match readRc lprc with
    | Some r -> boolRes (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom)
    | None -> 0L

// ---- System Metrics, Colors, Monitors, DPI (Win10 Per-Monitor v2) & Display ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemMetrics")>]
#endif
let u32GetSystemMetrics (idx: int64) : int64 = int64 (getSystemMetrics (i32 idx))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSysColor")>]
#endif
let u32GetSysColor (idx: int64) : int64 =
    let i = i32 idx
    if i >= 0 && i < sysColors.Length then int64 sysColors.[i] else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSysColorBrush")>]
#endif
let u32GetSysColorBrush (idx: int64) : int64 = getSysColorBrushHandle (i32 idx)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDpiForWindow")>]
#endif
let u32GetDpiForWindow (hwnd: int64) : int64 =
    match lookupWindow hwnd with
    | Some w -> int64 w.Dpi
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetProcessDpiAwarenessContext")>]
#endif
let u32SetProcessDpiAwarenessContext (ctx: int64) : int64 =
    if ctx = -1L || ctx = -2L || ctx = -3L || ctx = -4L || ctx = -5L then
        dpiAwarenessContext <- ctx
        1L
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumDisplaySettingsW")>]
#endif
let u32EnumDisplaySettingsW (_dev: int64) (iMode: int64) (lpDevMode: int64) : int64 =
    let mode = i32 iMode
    if not (validRange lpDevMode 220L) then 0L
    elif mode <> -1 && mode <> -2 && mode <> 0 then 0L
    else
        ptrWrite16 (lpDevMode + 64L) 0x0401
        ptrWrite16 (lpDevMode + 68L) 220
        ptrWriteU32 (lpDevMode + 72L) 0x001C0000u // DM_BITSPERPEL | DM_PELSWIDTH | DM_PELSHEIGHT
        ptrWrite32 (lpDevMode + 168L) 32
        ptrWrite32 (lpDevMode + 172L) 1280
        ptrWrite32 (lpDevMode + 176L) 720
        ptrWrite32 (lpDevMode + 184L) 60
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumDisplaySettingsA")>]
#endif
let u32EnumDisplaySettingsA (_dev: int64) (iMode: int64) (lpDevMode: int64) : int64 =
    let mode = i32 iMode
    if not (validRange lpDevMode 156L) then 0L
    elif mode <> -1 && mode <> -2 && mode <> 0 then 0L
    else
        ptrWrite16 (lpDevMode + 32L) 0x0401
        ptrWrite16 (lpDevMode + 36L) 156
        ptrWriteU32 (lpDevMode + 40L) 0x001C0000u
        ptrWrite32 (lpDevMode + 104L) 32
        ptrWrite32 (lpDevMode + 108L) 1280
        ptrWrite32 (lpDevMode + 112L) 720
        ptrWrite32 (lpDevMode + 120L) 60
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SystemParametersInfoW")>]
#endif
let u32SystemParametersInfoW (uiAction: int64) (_uiParam: int64) (pvParam: int64) (_fWinIni: int64) : int64 =
    let act = i32 uiAction
    if act = 0x0030 && validRange pvParam 16L then // SPI_GETWORKAREA
        ptrWrite32 pvParam 0; ptrWrite32 (pvParam + 4L) 0
        ptrWrite32 (pvParam + 8L) 1280; ptrWrite32 (pvParam + 12L) 720
        1L
    elif act = 0x0068 && validRange pvParam 4L then // SPI_GETWHEELSCROLLLINES
        ptrWrite32 pvParam 3
        1L
    else 1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SystemParametersInfoA")>]
#endif
let u32SystemParametersInfoA (a: int64) (b: int64) (c: int64) (d: int64) : int64 =
    u32SystemParametersInfoW a b c d

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MonitorFromWindow")>]
#endif
let u32MonitorFromWindow (_hwnd: int64) (_flags: int64) : int64 = 0x00010001L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MonitorFromRect")>]
#endif
let u32MonitorFromRect (_lprc: int64) (_flags: int64) : int64 = 0x00010001L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMonitorInfoW")>]
#endif
let u32GetMonitorInfoW (hMon: int64) (lpmi: int64) : int64 =
    if hMon = 0L || not (validRange lpmi 40L) then 0L
    else
        ptrWrite32 (lpmi + 4L) 0; ptrWrite32 (lpmi + 8L) 0
        ptrWrite32 (lpmi + 12L) 1280; ptrWrite32 (lpmi + 16L) 720
        ptrWrite32 (lpmi + 20L) 0; ptrWrite32 (lpmi + 24L) 0
        ptrWrite32 (lpmi + 28L) 1280; ptrWrite32 (lpmi + 32L) 720
        ptrWrite32 (lpmi + 36L) 1 // MONITORINFOF_PRIMARY
        1L

// ---- Capability-Gated APIs: Process-Private Window Discovery, Hooks & Clipboard ----

let private findWindowCore (lpClass: int64) (lpTitle: int64) (wide: bool) : int64 =
    let wantCls =
        if lpClass = 0L then None
        elif isIntResource lpClass then Some (i32 lpClass, Array.zeroCreate 0)
        else Some (0, if wide then readWideCodeUnits lpClass 256 else readAnsiCodeUnits lpClass 256)
    let wantTitle =
        if lpTitle = 0L then None
        else Some (if wide then readWideCodeUnits lpTitle 512 else readAnsiCodeUnits lpTitle 512)
    let mutable found = 0L
    // STRICT CAPABILITY GUARANTEE: searches ONLY this process's private window table!
    iterWindows (fun w ->
        let clsOk =
            match wantCls with
            | None -> true
            | Some (atom, name) ->
                if atom <> 0 then w.ClassAtom = atom
                else
                    match lookupClassByAtom w.ClassAtom with
                    | Some c -> sameCodeUnitsCI c.ClassName name
                    | None -> false
        let titleOk =
            match wantTitle with
            | None -> true
            | Some t -> sameCodeUnitsCI w.Title t
        if clsOk && titleOk then
            found <- w.Handle
            false
        else true)
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindWindowW")>]
#endif
let u32FindWindowW (lpClass: int64) (lpTitle: int64) : int64 = findWindowCore lpClass lpTitle true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_FindWindowA")>]
#endif
let u32FindWindowA (lpClass: int64) (lpTitle: int64) : int64 = findWindowCore lpClass lpTitle false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumWindows")>]
#endif
let u32EnumWindows (lpEnumFunc: int64) (lParam: int64) : int64 =
    if lpEnumFunc = 0L then 0L
    else
        // STRICT CAPABILITY GUARANTEE: enumerates ONLY this process's top-level windows!
        iterWindows (fun w ->
            if w.Parent = 0L then callRaw2 lpEnumFunc w.Handle lParam <> 0L
            else true)
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnumChildWindows")>]
#endif
let u32EnumChildWindows (hwndParent: int64) (lpEnumFunc: int64) (lParam: int64) : int64 =
    if lpEnumFunc = 0L then 0L
    else
        iterWindows (fun w ->
            if w.Parent = hwndParent then callRaw2 lpEnumFunc w.Handle lParam <> 0L
            else true)
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDesktopWindow")>]
#endif
let u32GetDesktopWindow () : int64 = DesktopSentinelHwnd

/// Capability cure: Global hooks (dwThreadId == 0 or foreign thread) are STRICTLY DENIED!
/// Only in-process thread-local hooks (dwThreadId == currentThreadId) are permitted.
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowsHookExW")>]
#endif
let u32SetWindowsHookExW (idHook: int64) (lpfn: int64) (_hmod: int64) (dwThreadId: int64) : int64 =
    let tid = i32 dwThreadId
    if lpfn = 0L || tid = 0 || tid <> currentThreadId then
        0L // Capability denied: no global / cross-thread hooks!
    else
        allocHook (i32 idHook) lpfn tid

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetWindowsHookExA")>]
#endif
let u32SetWindowsHookExA (idHook: int64) (lpfn: int64) (hmod: int64) (dwThreadId: int64) : int64 =
    u32SetWindowsHookExW idHook lpfn hmod dwThreadId

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_UnhookWindowsHookEx")>]
#endif
let u32UnhookWindowsHookEx (hhk: int64) : int64 = boolRes (freeHook hhk)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CallNextHookEx")>]
#endif
let u32CallNextHookEx (_hhk: int64) (_nCode: int64) (_wp: int64) (_lp: int64) : int64 = 0L

/// Capability-gated Clipboard (`IPasteBroker` / explicit paste consent — ZERO ambient sniffing!)
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_OpenClipboard")>]
#endif
let u32OpenClipboard (hwndNewOwner: int64) : int64 =
    ensureUserInit ()
    if clipboardOpenBy <> 0L && clipboardOpenBy <> (if hwndNewOwner <> 0L then hwndNewOwner else -1L) then 0L
    else
        clipboardOpenBy <- if hwndNewOwner <> 0L then hwndNewOwner else -1L
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseClipboard")>]
#endif
let u32CloseClipboard () : int64 =
    ensureUserInit ()
    clipboardOpenBy <- 0L
    1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EmptyClipboard")>]
#endif
let u32EmptyClipboard () : int64 =
    ensureUserInit ()
    if clipboardOpenBy = 0L then 0L
    else
        let tbl = getClipTable ()
        for i = 0 to tbl.Length - 1 do tbl.[i].Active <- false
        clipboardOwner <- clipboardOpenBy
        1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetClipboardData")>]
#endif
let u32SetClipboardData (uFormat: int64) (hMem: int64) : int64 =
    ensureUserInit ()
    if clipboardOpenBy = 0L then 0L
    else
        let fmt = i32 uFormat
        if pasteBrokerCallback <> 0L then
            callRaw3 pasteBrokerCallback 2L (int64 fmt) hMem
        else
            let tbl = getClipTable ()
            let mutable slot = -1
            let mutable i = 0
            while i < tbl.Length && slot < 0 do
                if tbl.[i].Active && tbl.[i].Format = fmt then slot <- i
                i <- i + 1
            if slot < 0 then
                i <- 0
                while i < tbl.Length && slot < 0 do
                    if not tbl.[i].Active then slot <- i
                    i <- i + 1
            if slot < 0 then 0L
            else
                tbl.[slot].Active <- true
                tbl.[slot].Format <- fmt
                tbl.[slot].DataHandle <- hMem
                clipboardOwner <- clipboardOpenBy
                hMem

/// Capability gate: GetClipboardData returns 0 unless explicit user paste consent was granted
/// (or the calling process itself wrote the data via SetClipboardData, or IPasteBroker approves)!
#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetClipboardData")>]
#endif
let u32GetClipboardData (uFormat: int64) : int64 =
    ensureUserInit ()
    if clipboardOpenBy = 0L then 0L
    elif pasteBrokerCallback <> 0L then
        callRaw3 pasteBrokerCallback 1L (int64 (i32 uFormat)) (if clipboardPasteConsented then 1L else 0L)
    elif not clipboardPasteConsented && clipboardOwner = 0L then
        0L // Ambient clipboard sniffing denied without explicit paste consent!
    else
        let fmt = i32 uFormat
        let tbl = getClipTable ()
        let mutable found = 0L
        let mutable i = 0
        while i < tbl.Length && found = 0L do
            if tbl.[i].Active && tbl.[i].Format = fmt then found <- tbl.[i].DataHandle
            i <- i + 1
        found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsClipboardFormatAvailable")>]
#endif
let u32IsClipboardFormatAvailable (uFormat: int64) : int64 =
    ensureUserInit ()
    if not clipboardPasteConsented && clipboardOwner = 0L then 0L
    else
        let fmt = i32 uFormat
        let tbl = getClipTable ()
        let mutable hit = false
        for i = 0 to tbl.Length - 1 do
            if tbl.[i].Active && tbl.[i].Format = fmt then hit <- true
        boolRes hit

// ---- MessageBox, Cursor/Icon, Scrollbar, String & Misc Helpers ----

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MessageBoxW")>]
#endif
let u32MessageBoxW (_hwnd: int64) (_lpText: int64) (_lpCaption: int64) (_uType: int64) : int64 = 1L // IDOK

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MessageBoxA")>]
#endif
let u32MessageBoxA (_hwnd: int64) (_lpText: int64) (_lpCaption: int64) (_uType: int64) : int64 = 1L // IDOK

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MessageBeep")>]
#endif
let u32MessageBeep (_uType: int64) : int64 = 1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadCursorW")>]
#endif
let u32LoadCursorW (_hInst: int64) (lpName: int64) : int64 = if lpName <> 0L then (0x00070000L ||| (lpName &&& 0xFFFFL)) else 0x00070001L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadCursorA")>]
#endif
let u32LoadCursorA (hInst: int64) (lpName: int64) : int64 = u32LoadCursorW hInst lpName

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadIconW")>]
#endif
let u32LoadIconW (_hInst: int64) (lpName: int64) : int64 = if lpName <> 0L then (0x00080000L ||| (lpName &&& 0xFFFFL)) else 0x00080001L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadIconA")>]
#endif
let u32LoadIconA (hInst: int64) (lpName: int64) : int64 = u32LoadIconW hInst lpName

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadImageW")>]
#endif
let u32LoadImageW (hInst: int64) (name: int64) (uType: int64) (_cx: int64) (_cy: int64) (_fuLoad: int64) : int64 =
    let t = i32 uType
    if t = IMAGE_BITMAP then
        let bm = loadBitmapWCore hInst name
        if bm <> 0L then bm
        elif name <> 0L then loadBitmapWCore 0L name
        else 0L
    elif name <> 0L then (0x00080000L ||| (name &&& 0xFFFFL))
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadImageA")>]
#endif
let u32LoadImageA (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) : int64 = u32LoadImageW a b c d e f

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyCursor")>]
#endif
let u32DestroyCursor (h: int64) : int64 = boolRes (destroyIconCore h)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyIcon")>]
#endif
let u32DestroyIcon (h: int64) : int64 = boolRes (destroyIconCore h)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharLowerW")>]
#endif
let u32CharLowerW (lpsz: int64) : int64 =
    if isIntResource lpsz then
        let c = i32 lpsz
        int64 (if c >= 65 && c <= 90 then c + 32 else c)
    elif lpsz <> 0L then
        let mutable i = 0L
        let mutable ch = ptrRead16 lpsz
        while ch <> 0 do
            if ch >= 65 && ch <= 90 then ptrWrite16 (lpsz + i * 2L) (ch + 32)
            i <- i + 1L
            ch <- ptrRead16 (lpsz + i * 2L)
        lpsz
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharUpperW")>]
#endif
let u32CharUpperW (lpsz: int64) : int64 =
    if isIntResource lpsz then
        let c = i32 lpsz
        int64 (if c >= 97 && c <= 122 then c - 32 else c)
    elif lpsz <> 0L then
        let mutable i = 0L
        let mutable ch = ptrRead16 lpsz
        while ch <> 0 do
            if ch >= 97 && ch <= 122 then ptrWrite16 (lpsz + i * 2L) (ch - 32)
            i <- i + 1L
            ch <- ptrRead16 (lpsz + i * 2L)
        lpsz
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharLowerBuffW")>]
#endif
let u32CharLowerBuffW (lpsz: int64) (cch: int64) : int64 =
    let n = i32 cch
    if lpsz = 0L || n <= 0 then 0L
    else
        for i = 0 to n - 1 do
            let ch = ptrRead16 (lpsz + int64 i * 2L)
            if ch >= 65 && ch <= 90 then ptrWrite16 (lpsz + int64 i * 2L) (ch + 32)
        int64 n

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharLowerBuffA")>]
#endif
let u32CharLowerBuffA (lpsz: int64) (cch: int64) : int64 =
    let n = i32 cch
    if lpsz = 0L || n <= 0 then 0L
    else
        for i = 0 to n - 1 do
            let ch = ptrRead8 (lpsz + int64 i)
            if ch >= 65 && ch <= 90 then ptrWrite8 (lpsz + int64 i) (ch + 32)
        int64 n

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharUpperBuffW")>]
#endif
let u32CharUpperBuffW (lpsz: int64) (cch: int64) : int64 =
    let n = i32 cch
    if lpsz = 0L || n <= 0 then 0L
    else
        for i = 0 to n - 1 do
            let ch = ptrRead16 (lpsz + int64 i * 2L)
            if ch >= 97 && ch <= 122 then ptrWrite16 (lpsz + int64 i * 2L) (ch - 32)
        int64 n

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CharNextA")>]
#endif
let u32CharNextA (lpsz: int64) : int64 =
    if lpsz = 0L then 0L
    elif ptrRead8 lpsz = 0 then lpsz
    else lpsz + 1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_WindowFromPoint")>]
#endif
let u32WindowFromPoint (ptPacked: int64) : int64 =
    let px = int (int32 (ptPacked &&& 0xFFFFFFFFL))
    let py = int (int32 ((ptPacked >>> 32) &&& 0xFFFFFFFFL))
    let mutable found = 0L
    iterWindows (fun w ->
        if w.Visible && px >= w.X && px < w.X + w.Width && py >= w.Y && py < w.Y + w.Height then
            found <- w.Handle
        true)
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ChildWindowFromPoint")>]
#endif
let u32ChildWindowFromPoint (hwndParent: int64) (ptPacked: int64) : int64 =
    let px = int (int32 (ptPacked &&& 0xFFFFFFFFL))
    let py = int (int32 ((ptPacked >>> 32) &&& 0xFFFFFFFFL))
    let mutable found = hwndParent
    iterWindows (fun w ->
        if w.Parent = hwndParent && w.Visible && px >= w.X && px < w.X + w.Width && py >= w.Y && py < w.Y + w.Height then
            found <- w.Handle
            false
        else true)
    found

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_BeginDeferWindowPos")>]
#endif
let u32BeginDeferWindowPos (_nNum: int64) : int64 = 1L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeferWindowPos")>]
#endif
let u32DeferWindowPos (hdwp: int64) (hwnd: int64) (_after: int64) (x: int64) (y: int64) (cx: int64) (cy: int64) (flags: int64) : int64 =
    let _ = setWindowPos hwnd (i32 x) (i32 y) (i32 cx) (i32 cy) (u32 flags)
    hdwp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndDeferWindowPos")>]
#endif
let u32EndDeferWindowPos (hdwp: int64) : int64 = boolRes (hdwp <> 0L)

let private getScrollBar (w: UserWindow) (nBar: int) : ScrollBarState =
    if nBar = 0 then w.HScroll else w.VScroll

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetScrollInfo")>]
#endif
let u32SetScrollInfo (hwnd: int64) (nBar: int64) (lpsi: int64) (_redraw: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when validRange lpsi 28L ->
        let sb = getScrollBar w (i32 nBar)
        let mask = ptrReadU32 (lpsi + 4L)
        if (mask &&& 0x1u) <> 0u then
            sb.Min <- ptrRead32 (lpsi + 8L)
            sb.Max <- ptrRead32 (lpsi + 12L)
        if (mask &&& 0x2u) <> 0u then sb.Page <- ptrRead32 (lpsi + 16L)
        if (mask &&& 0x4u) <> 0u then sb.Pos <- ptrRead32 (lpsi + 20L)
        int64 sb.Pos
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetScrollInfo")>]
#endif
let u32GetScrollInfo (hwnd: int64) (nBar: int64) (lpsi: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when validRange lpsi 28L ->
        let sb = getScrollBar w (i32 nBar)
        ptrWrite32 (lpsi + 8L) sb.Min
        ptrWrite32 (lpsi + 12L) sb.Max
        ptrWrite32 (lpsi + 16L) sb.Page
        ptrWrite32 (lpsi + 20L) sb.Pos
        ptrWrite32 (lpsi + 24L) sb.TrackPos
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetScrollPos")>]
#endif
let u32SetScrollPos (hwnd: int64) (nBar: int64) (nPos: int64) (_redraw: int64) : int64 =
    match lookupWindow hwnd with
    | Some w -> let sb = getScrollBar w (i32 nBar) in let p = sb.Pos in sb.Pos <- i32 nPos; int64 p
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetScrollPos")>]
#endif
let u32GetScrollPos (hwnd: int64) (nBar: int64) : int64 =
    match lookupWindow hwnd with
    | Some w -> int64 (getScrollBar w (i32 nBar)).Pos
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetScrollRange")>]
#endif
let u32SetScrollRange (hwnd: int64) (nBar: int64) (nMin: int64) (nMax: int64) (_redraw: int64) : int64 =
    match lookupWindow hwnd with
    | Some w -> let sb = getScrollBar w (i32 nBar) in sb.Min <- i32 nMin; sb.Max <- i32 nMax; 1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetScrollRange")>]
#endif
let u32GetScrollRange (hwnd: int64) (nBar: int64) (lpMin: int64) (lpMax: int64) : int64 =
    match lookupWindow hwnd with
    | Some w when validRange lpMin 4L && validRange lpMax 4L ->
        let sb = getScrollBar w (i32 nBar)
        ptrWrite32 lpMin sb.Min
        ptrWrite32 lpMax sb.Max
        1L
    | _ -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShowScrollBar")>]
#endif
let u32ShowScrollBar (hwnd: int64) (wBar: int64) (bShow: int64) : int64 =
    match lookupWindow hwnd with
    | Some w -> (getScrollBar w (i32 wBar)).Visible <- (bShow <> 0L); 1L
    | None -> 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnableScrollBar")>]
#endif
let u32EnableScrollBar (hwnd: int64) (_wBar: int64) (_wArrows: int64) : int64 =
    boolRes ((lookupWindow hwnd).IsSome)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScrollWindow")>]
#endif
let u32ScrollWindow (hwnd: int64) (_dx: int64) (_dy: int64) (_lprc: int64) (_lpClip: int64) : int64 =
    boolRes (invalidateRect hwnd None)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ScrollWindowEx")>]
#endif
let u32ScrollWindowEx (hwnd: int64) (_dx: int64) (_dy: int64) (_s: int64) (_c: int64) (_r: int64) (_u: int64) (_f: int64) : int64 =
    let _ = invalidateRect hwnd None
    int64 SIMPLEREGION

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TrackMouseEvent")>]
#endif
let u32TrackMouseEvent (lpEventTrack: int64) : int64 =
    boolRes (validRange lpEventTrack 24L)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CheckMenuRadioItem")>]
#endif
let u32CheckMenuRadioItem (hMenu: int64) (first: int64) (last: int64) (check: int64) (flags: int64) : int64 =
    boolRes (checkMenuRadioItemCore hMenu first last check (u32 flags))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyAcceleratorTable")>]
#endif
let u32DestroyAcceleratorTable (hAccel: int64) : int64 =
    boolRes (destroyAccelCore hAccel)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TranslateAcceleratorA")>]
#endif
let u32TranslateAcceleratorA (hwnd: int64) (hAccel: int64) (lpMsg: int64) : int64 =
    if hAccel = 0L || not (validRange lpMsg 48L) then 0L
    else boolRes (translateAcceleratorCore hwnd hAccel (readMsgStruct lpMsg))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EndDialog")>]
#endif
let u32EndDialog (hDlg: int64) (nResult: int64) : int64 =
    boolRes (endDialogCore hDlg nResult)

// ---- Wave 2 Milestone 3: Menus, Icons/Images, Accelerators, Dialogs, comctl32 & wsprintf ----

// Menus (HMENU)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateMenu")>]
#endif
let u32CreateMenu () : int64 = createMenuCore false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreatePopupMenu")>]
#endif
let u32CreatePopupMenu () : int64 = createMenuCore true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DestroyMenu")>]
#endif
let u32DestroyMenu (hMenu: int64) : int64 = boolRes (destroyMenuCore hMenu)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_AppendMenuW")>]
#endif
let u32AppendMenuW (hMenu: int64) (uFlags: int64) (uIDNewItem: int64) (lpNewItem: int64) : int64 =
    boolRes (appendMenuWCore hMenu (u32 uFlags) uIDNewItem lpNewItem)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DeleteMenu")>]
#endif
let u32DeleteMenu (hMenu: int64) (uPosition: int64) (uFlags: int64) : int64 =
    boolRes (deleteMenuCore hMenu uPosition (u32 uFlags))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CheckMenuItem")>]
#endif
let u32CheckMenuItem (hMenu: int64) (uIDCheckItem: int64) (uCheck: int64) : int64 =
    checkMenuItemCore hMenu uIDCheckItem (u32 uCheck)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_EnableMenuItem")>]
#endif
let u32EnableMenuItem (hMenu: int64) (uIDEnableItem: int64) (uEnable: int64) : int64 =
    enableMenuItemCore hMenu uIDEnableItem (u32 uEnable)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetMenuState")>]
#endif
let u32GetMenuState (hMenu: int64) (uId: int64) (uFlags: int64) : int64 =
    getMenuStateCore hMenu uId (u32 uFlags)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSubMenu")>]
#endif
let u32GetSubMenu (hMenu: int64) (nPos: int64) : int64 =
    getSubMenuCore hMenu (i32 nPos)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSystemMenu")>]
#endif
let u32GetSystemMenu (hwnd: int64) (bRevert: int64) : int64 =
    getSystemMenuCore hwnd (bRevert <> 0L)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetMenu")>]
#endif
let u32SetMenu (hwnd: int64) (hMenu: int64) : int64 =
    boolRes (setMenuCore hwnd hMenu)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_TrackPopupMenu")>]
#endif
let u32TrackPopupMenu (hMenu: int64) (uFlags: int64) (x: int64) (y: int64) (_nReserved: int64) (hwnd: int64) (_prcRect: int64) : int64 =
    trackPopupMenuCore hMenu (u32 uFlags) (i32 x) (i32 y) hwnd

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadMenuA")>]
#endif
let u32LoadMenuA (hInst: int64) (lpMenuName: int64) : int64 =
    loadMenuCore hInst lpMenuName false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadMenuW")>]
#endif
let u32LoadMenuW (hInst: int64) (lpMenuName: int64) : int64 =
    loadMenuCore hInst lpMenuName true

// Accelerators & Resources

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadAcceleratorsA")>]
#endif
let u32LoadAcceleratorsA (hInst: int64) (lpTableName: int64) : int64 =
    loadAcceleratorsCore hInst lpTableName false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadBitmapW")>]
#endif
let u32LoadBitmapW (hInst: int64) (lpBitmapName: int64) : int64 =
    loadBitmapWCore hInst lpBitmapName

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_LoadStringW")>]
#endif
let u32LoadStringW (hInst: int64) (uID: int64) (lpBuffer: int64) (cchBufferMax: int64) : int64 =
    int64 (loadStringWCore hInst (i32 uID) lpBuffer (i32 cchBufferMax))

// Icons, Cursors & Images

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateIconIndirect")>]
#endif
let u32CreateIconIndirect (piconinfo: int64) : int64 =
    createIconIndirectCore piconinfo

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetIconInfo")>]
#endif
let u32GetIconInfo (hIcon: int64) (piconinfo: int64) : int64 =
    boolRes (getIconInfoCore hIcon piconinfo)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyIcon")>]
#endif
let u32CopyIcon (hIcon: int64) : int64 =
    copyIconCore hIcon

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CopyImage")>]
#endif
let u32CopyImage (hImage: int64) (uType: int64) (cx: int64) (cy: int64) (fuFlags: int64) : int64 =
    copyImageCore hImage (i32 uType) (i32 cx) (i32 cy) (u32 fuFlags)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawIcon")>]
#endif
let u32DrawIcon (hdc: int64) (x: int64) (y: int64) (hIcon: int64) : int64 =
    boolRes (drawIconExCore hdc (i32 x) (i32 y) hIcon 0 0 0L DI_NORMAL)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawIconEx")>]
#endif
let u32DrawIconEx (hdc: int64) (xLeft: int64) (yTop: int64) (hIcon: int64) (cxWidth: int64) (cyWidth: int64)
                  (_istep: int64) (hbrFlicker: int64) (diFlags: int64) : int64 =
    boolRes (drawIconExCore hdc (i32 xLeft) (i32 yTop) hIcon (i32 cxWidth) (i32 cyWidth) hbrFlicker (i32 diFlags))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DrawStateW")>]
#endif
let u32DrawStateW (hdc: int64) (hbrFore: int64) (qfnCallBack: int64) (lData: int64) (wData: int64)
                  (x: int64) (y: int64) (cx: int64) (cy: int64) (uFlags: int64) : int64 =
    boolRes (drawStateWCore hdc hbrFore qfnCallBack lData wData (i32 x) (i32 y) (i32 cx) (i32 cy) (i32 uFlags))

// Dialogs (Modal / Modeless / Templates / Navigation / Text)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DefDlgProcW")>]
#endif
let u32DefDlgProcW (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    defDlgProc hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DefDlgProcA")>]
#endif
let u32DefDlgProcA (hwnd: int64) (msg: int64) (wp: int64) (lp: int64) : int64 =
    defDlgProc hwnd (i32 msg) wp lp

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDialogIndirectParamW")>]
#endif
let u32CreateDialogIndirectParamW (hInst: int64) (lpTemplate: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    createDialogIndirectParamCore hInst lpTemplate hwndParent lpDialogFunc dwInitParam true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDialogIndirectParamA")>]
#endif
let u32CreateDialogIndirectParamA (hInst: int64) (lpTemplate: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    createDialogIndirectParamCore hInst lpTemplate hwndParent lpDialogFunc dwInitParam false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDialogParamW")>]
#endif
let u32CreateDialogParamW (hInst: int64) (lpTemplateName: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    createDialogParamCore hInst lpTemplateName hwndParent lpDialogFunc dwInitParam true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CreateDialogParamA")>]
#endif
let u32CreateDialogParamA (hInst: int64) (lpTemplateName: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    createDialogParamCore hInst lpTemplateName hwndParent lpDialogFunc dwInitParam false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DialogBoxIndirectParamW")>]
#endif
let u32DialogBoxIndirectParamW (hInst: int64) (lpTemplate: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    dialogBoxIndirectParamCore hInst lpTemplate hwndParent lpDialogFunc dwInitParam true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DialogBoxParamW")>]
#endif
let u32DialogBoxParamW (hInst: int64) (lpTemplateName: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    dialogBoxParamCore hInst lpTemplateName hwndParent lpDialogFunc dwInitParam true

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DialogBoxParamA")>]
#endif
let u32DialogBoxParamA (hInst: int64) (lpTemplateName: int64) (hwndParent: int64) (lpDialogFunc: int64) (dwInitParam: int64) : int64 =
    dialogBoxParamCore hInst lpTemplateName hwndParent lpDialogFunc dwInitParam false

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_IsDialogMessageW")>]
#endif
let u32IsDialogMessageW (hDlg: int64) (lpMsg: int64) : int64 =
    if not (validRange lpMsg 48L) then 0L
    else boolRes (isDialogMessageWCore hDlg (readMsgStruct lpMsg))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_MapDialogRect")>]
#endif
let u32MapDialogRect (hDlg: int64) (lpRect: int64) : int64 =
    boolRes (mapDialogRectCore hDlg lpRect)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNextDlgTabItem")>]
#endif
let u32GetNextDlgTabItem (hDlg: int64) (hCtl: int64) (bPrevious: int64) : int64 =
    getNextDlgTabItemCore hDlg hCtl (bPrevious <> 0L)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetNextDlgGroupItem")>]
#endif
let u32GetNextDlgGroupItem (hDlg: int64) (hCtl: int64) (bPrevious: int64) : int64 =
    getNextDlgGroupItemCore hDlg hCtl (bPrevious <> 0L)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDlgItemTextW")>]
#endif
let u32SetDlgItemTextW (hDlg: int64) (nIDDlgItem: int64) (lpString: int64) : int64 =
    let hItem = u32GetDlgItem hDlg nIDDlgItem
    if hItem = 0L then 0L
    else u32SetWindowTextW hItem lpString

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetDlgItemTextA")>]
#endif
let u32SetDlgItemTextA (hDlg: int64) (nIDDlgItem: int64) (lpString: int64) : int64 =
    let hItem = u32GetDlgItem hDlg nIDDlgItem
    if hItem = 0L then 0L
    else u32SetWindowTextA hItem lpString

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDlgItemTextW")>]
#endif
let u32GetDlgItemTextW (hDlg: int64) (nIDDlgItem: int64) (lpString: int64) (cchMax: int64) : int64 =
    let hItem = u32GetDlgItem hDlg nIDDlgItem
    if hItem = 0L then 0L
    else u32GetWindowTextW hItem lpString cchMax

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetDlgItemTextA")>]
#endif
let u32GetDlgItemTextA (hDlg: int64) (nIDDlgItem: int64) (lpString: int64) (cchMax: int64) : int64 =
    let hItem = u32GetDlgItem hDlg nIDDlgItem
    if hItem = 0L then 0L
    else u32GetWindowTextA hItem lpString cchMax

// ScrollBarInfo, KeyNameText, DragDetect & System Timers

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetScrollBarInfo")>]
#endif
let u32GetScrollBarInfo (hwnd: int64) (idObject: int64) (psbi: int64) : int64 =
    boolRes (getScrollBarInfoCore hwnd (i32 idObject) psbi)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetKeyNameTextW")>]
#endif
let u32GetKeyNameTextW (lParam: int64) (lpString: int64) (cchSize: int64) : int64 =
    int64 (getKeyNameTextWCore lParam lpString (i32 cchSize))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_DragDetect")>]
#endif
let u32DragDetect (hwnd: int64) (ptPacked: int64) : int64 =
    boolRes (dragDetectCore hwnd ptPacked)

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_SetSystemTimer")>]
#endif
let u32SetSystemTimer (hwnd: int64) (nIDEvent: int64) (uElapse: int64) (lpTimerFunc: int64) : int64 =
    setSystemTimerCore hwnd nIDEvent (uElapse &&& 0xFFFFFFFFL) lpTimerFunc

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_KillSystemTimer")>]
#endif
let u32KillSystemTimer (hwnd: int64) (uIDEvent: int64) : int64 =
    boolRes (killSystemTimerCore hwnd uIDEvent)

// Pure-F# Win64 Varargs wsprintfA/W & wvsprintfA/W

let private pickVarArg12 (idx: int)
                         (a0: int64) (a1: int64) (a2: int64) (a3: int64)
                         (a4: int64) (a5: int64) (a6: int64) (a7: int64)
                         (a8: int64) (a9: int64) (a10: int64) (a11: int64) : int64 =
    if idx = 0 then a0 elif idx = 1 then a1 elif idx = 2 then a2 elif idx = 3 then a3
    elif idx = 4 then a4 elif idx = 5 then a5 elif idx = 6 then a6 elif idx = 7 then a7
    elif idx = 8 then a8 elif idx = 9 then a9 elif idx = 10 then a10 elif idx = 11 then a11
    else 0L

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_wsprintfA")>]
#endif
let u32WsprintfA (lpOut: int64) (lpFmt: int64)
                 (a0: int64) (a1: int64) (a2: int64) (a3: int64)
                 (a4: int64) (a5: int64) (a6: int64) (a7: int64)
                 (a8: int64) (a9: int64) (a10: int64) (a11: int64) : int64 =
    int64 (formatPrintfCore lpOut lpFmt false (fun idx -> pickVarArg12 idx a0 a1 a2 a3 a4 a5 a6 a7 a8 a9 a10 a11))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_wsprintfW")>]
#endif
let u32WsprintfW (lpOut: int64) (lpFmt: int64)
                 (a0: int64) (a1: int64) (a2: int64) (a3: int64)
                 (a4: int64) (a5: int64) (a6: int64) (a7: int64)
                 (a8: int64) (a9: int64) (a10: int64) (a11: int64) : int64 =
    int64 (formatPrintfCore lpOut lpFmt true (fun idx -> pickVarArg12 idx a0 a1 a2 a3 a4 a5 a6 a7 a8 a9 a10 a11))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_wvsprintfA")>]
#endif
let u32WvsprintfA (lpOut: int64) (lpFmt: int64) (arglist: int64) : int64 =
    int64 (formatPrintfCore lpOut lpFmt false (fun idx ->
        if arglist <> 0L then ptrRead64 (arglist + int64 idx * 8L) else 0L))

#if RBT_NT
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_wvsprintfW")>]
#endif
let u32WvsprintfW (lpOut: int64) (lpFmt: int64) (arglist: int64) : int64 =
    int64 (formatPrintfCore lpOut lpFmt true (fun idx ->
        if arglist <> 0L then ptrRead64 (arglist + int64 idx * 8L) else 0L))
