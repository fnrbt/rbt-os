/// Strongly-typed Pure-F# User32 state model inside unified single-heap `rbt_nt.dll`.
///
/// Architectural & Capability Guarantees:
/// - Zero C production code: all windowing, class tables, message queues, timers, focus,
///   caret, and clipboard broker state live as clean typed F# objects in `rbt_nt.dll`.
/// - Unified-heap zero-copy painting: each `UserWindow` holds its own off-heap `GdiBitmap`
///   directly (`RbtGdiTypes.GdiBitmap` backed by `rbt_env_pages` — 0 bytes of pixels on GC heap!).
///   `BeginPaint` / `GetDC(hwnd)` hand that typed `GdiBitmap` straight to `RbtGdiRaster`.
/// - Capability cures by construction:
///   1. Process-private HWND table ONLY (FindWindow/EnumWindows never see other processes).
///   2. GetDC(0)/GetWindowDC(0)/DesktopWindow -> IsolatedDisplayDC (zero screen scraping).
///   3. Global SetWindowsHookExW/A denied; thread-local in-process hooks only.
///   4. Focus-scoped keyboard state (GetAsyncKeyState/GetKeyState return 0 when unfocused).
///   5. Capability-gated clipboard (IPasteBroker / explicit paste consent — zero ambient sniffing).
module RbtUserTypes

open EnvironmentBuffers
open RbtGdiMem
open RbtGdiTypes

// ---- Win32 Message Constants ----

[<Literal>]
let WM_NULL = 0x0000
[<Literal>]
let WM_CREATE = 0x0001
[<Literal>]
let WM_DESTROY = 0x0002
[<Literal>]
let WM_MOVE = 0x0003
[<Literal>]
let WM_SIZE = 0x0005
[<Literal>]
let WM_ACTIVATE = 0x0006
[<Literal>]
let WM_SETFOCUS = 0x0007
[<Literal>]
let WM_KILLFOCUS = 0x0008
[<Literal>]
let WM_ENABLE = 0x000A
[<Literal>]
let WM_SETTEXT = 0x000C
[<Literal>]
let WM_GETTEXT = 0x000D
[<Literal>]
let WM_GETTEXTLENGTH = 0x000E
[<Literal>]
let WM_PAINT = 0x000F
[<Literal>]
let WM_CLOSE = 0x0010
[<Literal>]
let WM_QUIT = 0x0012
[<Literal>]
let WM_ERASEBKGND = 0x0014
[<Literal>]
let WM_SHOWWINDOW = 0x0018
[<Literal>]
let WM_SETCURSOR = 0x0020
[<Literal>]
let WM_GETMINMAXINFO = 0x0024
[<Literal>]
let WM_NCCREATE = 0x0081
[<Literal>]
let WM_NCDESTROY = 0x0082
[<Literal>]
let WM_NCCALCSIZE = 0x0083
[<Literal>]
let WM_NCPAINT = 0x0085
[<Literal>]
let WM_KEYDOWN = 0x0100
[<Literal>]
let WM_KEYUP = 0x0101
[<Literal>]
let WM_CHAR = 0x0102
[<Literal>]
let WM_SYSKEYDOWN = 0x0104
[<Literal>]
let WM_SYSKEYUP = 0x0105
[<Literal>]
let WM_SYSCHAR = 0x0106
[<Literal>]
let WM_INITDIALOG = 0x0110
[<Literal>]
let WM_COMMAND = 0x0111
[<Literal>]
let WM_SYSCOMMAND = 0x0112
[<Literal>]
let WM_TIMER = 0x0113
[<Literal>]
let WM_INITMENUPOPUP = 0x0117
[<Literal>]
let WM_GETDLGCODE = 0x0087
[<Literal>]
let IDOK = 1
[<Literal>]
let IDCANCEL = 2
[<Literal>]
let WS_TABSTOP = 0x00010000u
[<Literal>]
let WS_GROUP = 0x00020000u
[<Literal>]
let DialogClassAtom = 0x8002
[<Literal>]
let WM_MOUSEMOVE = 0x0200
[<Literal>]
let WM_LBUTTONDOWN = 0x0201
[<Literal>]
let WM_LBUTTONUP = 0x0202
[<Literal>]
let WM_LBUTTONDBLCLK = 0x0203
[<Literal>]
let WM_RBUTTONDOWN = 0x0204
[<Literal>]
let WM_RBUTTONUP = 0x0205
[<Literal>]
let WM_MBUTTONDOWN = 0x0207
[<Literal>]
let WM_MBUTTONUP = 0x0208
[<Literal>]
let WM_MOUSEWHEEL = 0x020A

// Window styles
[<Literal>]
let WS_OVERLAPPED = 0x00000000u
[<Literal>]
let WS_POPUP = 0x80000000u
[<Literal>]
let WS_CHILD = 0x40000000u
[<Literal>]
let WS_MINIMIZE = 0x20000000u
[<Literal>]
let WS_VISIBLE = 0x10000000u
[<Literal>]
let WS_DISABLED = 0x08000000u
[<Literal>]
let WS_MAXIMIZE = 0x01000000u
[<Literal>]
let WS_CAPTION = 0x00C00000u
[<Literal>]
let WS_BORDER = 0x00800000u
[<Literal>]
let WS_DLGFRAME = 0x00400000u
[<Literal>]
let WS_THICKFRAME = 0x00040000u
[<Literal>]
let WS_SYSMENU = 0x00080000u
[<Literal>]
let WS_EX_DLGMODALFRAME = 0x00000001u
[<Literal>]
let WS_EX_WINDOWEDGE = 0x00000100u
[<Literal>]
let WS_EX_CLIENTEDGE = 0x00000200u
[<Literal>]
let WS_EX_STATICEDGE = 0x00020000u

[<Literal>]
let CW_USEDEFAULT = -2147483648 // 0x80000000

// ShowWindow commands
[<Literal>]
let SW_HIDE = 0
[<Literal>]
let SW_SHOWNORMAL = 1
[<Literal>]
let SW_SHOWMINIMIZED = 2
[<Literal>]
let SW_SHOWMAXIMIZED = 3
[<Literal>]
let SW_SHOWNOACTIVATE = 4
[<Literal>]
let SW_SHOW = 5
[<Literal>]
let SW_MINIMIZE = 6
[<Literal>]
let SW_SHOWMINNOACTIVE = 7
[<Literal>]
let SW_SHOWNA = 8
[<Literal>]
let SW_RESTORE = 9
[<Literal>]
let SW_SHOWDEFAULT = 10

// SetWindowPos flags
[<Literal>]
let SWP_NOSIZE = 0x0001u
[<Literal>]
let SWP_NOMOVE = 0x0002u
[<Literal>]
let SWP_NOZORDER = 0x0004u
[<Literal>]
let SWP_NOREDRAW = 0x0008u
[<Literal>]
let SWP_NOACTIVATE = 0x0010u
[<Literal>]
let SWP_SHOWWINDOW = 0x0040u
[<Literal>]
let SWP_HIDEWINDOW = 0x0080u

// PeekMessage flags
[<Literal>]
let PM_NOREMOVE = 0x0000u
[<Literal>]
let PM_REMOVE = 0x0001u

// Window long indices
[<Literal>]
let GWL_WNDPROC = -4
[<Literal>]
let GWL_HINSTANCE = -6
[<Literal>]
let GWL_HWNDPARENT = -8
[<Literal>]
let GWL_ID = -12
[<Literal>]
let GWL_STYLE = -16
[<Literal>]
let GWL_EXSTYLE = -20
[<Literal>]
let GWL_USERDATA = -21

// Class long indices
[<Literal>]
let GCL_MENUNAME = -8
[<Literal>]
let GCL_HBRBACKGROUND = -10
[<Literal>]
let GCL_HCURSOR = -12
[<Literal>]
let GCL_HICON = -14
[<Literal>]
let GCL_HMODULE = -16
[<Literal>]
let GCL_CBWNDEXTRA = -18
[<Literal>]
let GCL_CBCLSEXTRA = -20
[<Literal>]
let GCL_WNDPROC = -24
[<Literal>]
let GCL_STYLE = -26
[<Literal>]
let GCL_HICONSM = -34

// DrawText flags
[<Literal>]
let DT_TOP = 0x0000
[<Literal>]
let DT_LEFT = 0x0000
[<Literal>]
let DT_CENTER = 0x0001
[<Literal>]
let DT_RIGHT = 0x0002
[<Literal>]
let DT_VCENTER = 0x0004
[<Literal>]
let DT_BOTTOM = 0x0008
[<Literal>]
let DT_WORDBREAK = 0x0010
[<Literal>]
let DT_SINGLELINE = 0x0020
[<Literal>]
let DT_NOCLIP = 0x0100
[<Literal>]
let DT_CALCRECT = 0x0400
[<Literal>]
let DT_NOPREFIX = 0x0800

// DrawEdge constants
[<Literal>]
let BDR_RAISEDOUTER = 0x0001
[<Literal>]
let BDR_SUNKENOUTER = 0x0002
[<Literal>]
let BDR_RAISEDINNER = 0x0004
[<Literal>]
let BDR_SUNKENINNER = 0x0008
[<Literal>]
let BF_LEFT = 0x0001
[<Literal>]
let BF_TOP = 0x0002
[<Literal>]
let BF_RIGHT = 0x0004
[<Literal>]
let BF_BOTTOM = 0x0008
[<Literal>]
let BF_RECT = 0x000F

// System metrics
[<Literal>]
let SM_CXSCREEN = 0
[<Literal>]
let SM_CYSCREEN = 1
[<Literal>]
let SM_CXVSCROLL = 2
[<Literal>]
let SM_CYHSCROLL = 3
[<Literal>]
let SM_CYCAPTION = 4
[<Literal>]
let SM_CXBORDER = 5
[<Literal>]
let SM_CYBORDER = 6
[<Literal>]
let SM_CXDLGFRAME = 7
[<Literal>]
let SM_CYDLGFRAME = 8
[<Literal>]
let SM_CXICON = 11
[<Literal>]
let SM_CYICON = 12
[<Literal>]
let SM_CXCURSOR = 13
[<Literal>]
let SM_CYCURSOR = 14
[<Literal>]
let SM_CYMENU = 15
[<Literal>]
let SM_CXFULLSCREEN = 16
[<Literal>]
let SM_CYFULLSCREEN = 17
[<Literal>]
let SM_CXFRAME = 32
[<Literal>]
let SM_CYFRAME = 33
[<Literal>]
let SM_CXDOUBLECLK = 36
[<Literal>]
let SM_CYDOUBLECLK = 37
[<Literal>]
let SM_CXSMICON = 49
[<Literal>]
let SM_CYSMICON = 50
[<Literal>]
let SM_XVIRTUALSCREEN = 76
[<Literal>]
let SM_YVIRTUALSCREEN = 77
[<Literal>]
let SM_CXVIRTUALSCREEN = 78
[<Literal>]
let SM_CYVIRTUALSCREEN = 79
[<Literal>]
let SM_CMONITORS = 80

// Virtual key codes
[<Literal>]
let VK_BACK = 0x08
[<Literal>]
let VK_TAB = 0x09
[<Literal>]
let VK_RETURN = 0x0D
[<Literal>]
let VK_SHIFT = 0x10
[<Literal>]
let VK_CONTROL = 0x11
[<Literal>]
let VK_MENU = 0x12
[<Literal>]
let VK_CAPITAL = 0x14
[<Literal>]
let VK_ESCAPE = 0x1B
[<Literal>]
let VK_SPACE = 0x20

// Capability sentinel desktop HWND (NOT a real scrapable framebuffer!)
[<Literal>]
let DesktopSentinelHwnd = 0x0000FFFFL

// Handle tags
[<Literal>]
let private TagHwnd = 0x00040000L
[<Literal>]
let private TagHook = 0x00050000L
[<Literal>]
let private MaxWindows = 512
[<Literal>]
let private MaxClasses = 128
[<Literal>]
let private MaxQueue = 256
[<Literal>]
let private MaxTimers = 64
[<Literal>]
let private MaxHooks = 32
[<Literal>]
let private MaxProps = 32

// ---- Strongly-Typed F# User32 Objects ----

type WndClass =
    { Atom: int
      ClassName: int[]
      mutable Style: uint32
      mutable WndProc: int64
      ClsExtra: int
      WndExtra: int
      Instance: int64
      mutable Icon: int64
      mutable Cursor: int64
      mutable Background: int64
      MenuName: int[]
      mutable IconSm: int64
      IsUnicode: bool
      mutable RefCount: int }

type WindowProp =
    { mutable Active: bool
      mutable Name: int[]
      mutable AtomKey: int
      mutable Value: int64 }

type ScrollBarState =
    { mutable Min: int
      mutable Max: int
      mutable Page: int
      mutable Pos: int
      mutable TrackPos: int
      mutable Visible: bool }

type ControlItem =
    { Handle: int64
      Parent: int64
      mutable Text: int[]
      mutable LParam: int64
      Depth: int }

type UserWindow =
    { Handle: int64
      ClassAtom: int
      mutable Parent: int64
      mutable Menu: int64
      mutable Instance: int64
      mutable WndProc: int64
      IsUnicode: bool
      mutable X: int
      mutable Y: int
      mutable Width: int
      mutable Height: int
      mutable ClientOffsetX: int
      mutable ClientOffsetY: int
      mutable ClientWidth: int
      mutable ClientHeight: int
      mutable Style: uint32
      mutable ExStyle: uint32
      mutable Visible: bool
      mutable Enabled: bool
      mutable Minimized: bool
      mutable Maximized: bool
      mutable Title: int[]
      mutable UserData: int64
      ExtraLongs: int64[]
      Props: WindowProp[]
      HScroll: ScrollBarState
      VScroll: ScrollBarState
      mutable Dpi: int
      // Zero-copy off-heap surface directly handed to GDI32 (0 bytes on GC heap!)
      mutable Surface: GdiBitmap option
      mutable Dirty: bool
      mutable DirtyRect: GdiRect option
      mutable Painting: bool
      mutable PaintDC: int64
      mutable WindowRgn: int64
      mutable IsDialog: bool
      mutable DlgProc: int64
      mutable DlgEnded: bool
      mutable DlgResult: int64
      mutable InModalLoop: bool
      mutable SysMenu: int64
      // Built-in pure-F# Win32 control state (Button/Edit/ListBox/ComboBox/TreeView)
      mutable CheckState: int
      mutable SelectedIdx: int
      mutable FontHandle: int64
      mutable CtrlItems: ControlItem[]
      mutable CtrlItemCount: int }

type QueuedMsg =
    { Hwnd: int64
      Message: int
      WParam: int64
      LParam: int64
      Time: uint32
      PtX: int
      PtY: int }

type TimerEntry =
    { mutable Active: bool
      mutable Hwnd: int64
      mutable Id: int64
      mutable Elapse: int64
      mutable Callback: int64
      mutable DueTick: int64 }

type HookEntry =
    { mutable Active: bool
      mutable Gen: int
      mutable HookId: int
      mutable Proc: int64
      mutable ThreadId: int }

type CaretState =
    { mutable OwnerHwnd: int64
      mutable Width: int
      mutable Height: int
      mutable X: int
      mutable Y: int
      mutable Visible: bool }

type ClipEntry =
    { mutable Active: bool
      mutable Format: int
      mutable DataHandle: int64 }

type private WndSlot =
    { mutable Gen: int
      mutable Value: UserWindow option }

// ---- System Colors (0..30) ----

let sysColors : uint32[] =
    [|
        0x00C8D0D4u // 0  COLOR_SCROLLBAR
        0x00A56E3Au // 1  COLOR_BACKGROUND
        0x00D1B499u // 2  COLOR_ACTIVECAPTION
        0x00DBCDBFu // 3  COLOR_INACTIVECAPTION
        0x00F0F0F0u // 4  COLOR_MENU
        0x00FFFFFFu // 5  COLOR_WINDOW
        0x00646464u // 6  COLOR_WINDOWFRAME
        0x00000000u // 7  COLOR_MENUTEXT
        0x00000000u // 8  COLOR_WINDOWTEXT
        0x00000000u // 9  COLOR_CAPTIONTEXT
        0x00B4B4B4u // 10 COLOR_ACTIVEBORDER
        0x00F7F7F7u // 11 COLOR_INACTIVEBORDER
        0x00ABABABu // 12 COLOR_APPWORKSPACE
        0x00D77800u // 13 COLOR_HIGHLIGHT
        0x00FFFFFFu // 14 COLOR_HIGHLIGHTTEXT
        0x00F0F0F0u // 15 COLOR_BTNFACE / 3DFACE
        0x00A0A0A0u // 16 COLOR_BTNSHADOW / 3DSHADOW
        0x006D6D6Du // 17 COLOR_GRAYTEXT
        0x00000000u // 18 COLOR_BTNTEXT
        0x00000000u // 19 COLOR_INACTIVECAPTIONTEXT
        0x00FFFFFFu // 20 COLOR_BTNHIGHLIGHT / 3DHIGHLIGHT
        0x00696969u // 21 COLOR_3DDKSHADOW
        0x00E3E3E3u // 22 COLOR_3DLIGHT
        0x00000000u // 23 COLOR_INFOTEXT
        0x00E1FFFFu // 24 COLOR_INFOBK
        0x00B5B5B5u // 25 reserved
        0x00CC6600u // 26 COLOR_HOTLIGHT
        0x00EAD1B9u // 27 COLOR_GRADIENTACTIVECAPTION
        0x00F2E4D7u // 28 COLOR_GRADIENTINACTIVECAPTION
        0x00FF9933u // 29 COLOR_MENUHILIGHT
        0x00F0F0F0u // 30 COLOR_MENUBAR
    |]

// ---- Process-Private User32 Runtime State ----

let mutable private userInit = false
let mutable private classTable : WndClass option[] = Array.zeroCreate 0
let mutable private wndTable : WndSlot[] = Array.zeroCreate 0
let mutable private msgQueue : QueuedMsg[] = Array.zeroCreate 0
let mutable private qHead = 0
let mutable private qCount = 0
let mutable private quitPosted = false
let mutable private quitExitCode = 0L
let mutable private timerTable : TimerEntry[] = Array.zeroCreate 0
let mutable private hookTable : HookEntry[] = Array.zeroCreate 0
let mutable private clipTable : ClipEntry[] = Array.zeroCreate 0
let mutable private sysBrushes : int64[] = Array.zeroCreate 0

let mutable focusHwnd = 0L
let mutable activeHwnd = 0L
let mutable captureHwnd = 0L
let mutable cursorX = 0
let mutable cursorY = 0
let mutable cursorClipped = false
let mutable cursorClipL = 0
let mutable cursorClipT = 0
let mutable cursorClipR = 1280
let mutable cursorClipB = 720
let mutable cursorShowCount = 0
let mutable currentCursor = 1L
let mutable tickNow = 1000L
let mutable lastMsgPos = 0L
let mutable lastMsgTime = 0u
let mutable nextRegMsg = 0xC000
let mutable dpiAwarenessContext = -4L // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
let mutable currentThreadId = 1

// Focus-scoped key states (bit 15 = down, bit 0 = toggled). Zeroed when focus is lost!
let mutable keyStates : int[] = Array.zeroCreate 0

// Caret state
let mutable caret : CaretState = { OwnerHwnd = 0L; Width = 0; Height = 0; X = 0; Y = 0; Visible = false }

// Capability-gated clipboard state (explicit paste consent required!)
let mutable clipboardOwner = 0L
let mutable clipboardOpenBy = 0L
let mutable clipboardPasteConsented = false
let mutable pasteBrokerCallback = 0L // optional callback(op, fmt, data) -> handle/status

// Host RawSurface present callback: present(hwnd, bits, w, h, stride, dirtyPacked) -> status
let mutable presentCallback = 0L
let mutable presentCount = 0L
// Optional interactive host idle/input pump callback: pump() -> 1 (keep running) / 0 (exit)
let mutable idlePumpCallback = 0L
let mutable compositeTopLevelHook : (int64 -> unit) option = None
let mutable nextTreeItemHandle = 0x77000100L

// Off-heap scratch page for marshaling CREATESTRUCTW to WNDPROC (EnvBuf BufRef backed)
let mutable private scratchBuf : BufRef option = None
let mutable private scratchPage = 0L
let mutable private scratchDepth = 0

let mutable private userResetHook : (unit -> unit) option = None

let setUserResResetHook (fn: unit -> unit) : unit =
    userResetHook <- Some fn

let private emptyMsg : QueuedMsg = { Hwnd = 0L; Message = 0; WParam = 0L; LParam = 0L; Time = 0u; PtX = 0; PtY = 0 }

let private registerBuiltinClasses () : unit =
    let addBuiltin (slot: int) (atom: int) (name: string) (wndExtra: int) =
        classTable.[slot] <- Some
            { Atom = atom
              ClassName = stringToCodeUnits name
              Style = 0u
              WndProc = 0L
              ClsExtra = 0
              WndExtra = wndExtra
              Instance = 0L
              Icon = 0L
              Cursor = 1L
              Background = 16L // COLOR_BTNFACE + 1
              MenuName = Array.zeroCreate 0
              IconSm = 0L
              IsUnicode = true
              RefCount = 1 }
    addBuiltin 0 DialogClassAtom "#32770" 32
    addBuiltin 1 0xC001 "BUTTON" 8
    addBuiltin 2 0xC002 "EDIT" 8
    addBuiltin 3 0xC003 "STATIC" 8
    addBuiltin 4 0xC004 "LISTBOX" 8
    addBuiltin 5 0xC005 "SCROLLBAR" 8
    addBuiltin 6 0xC006 "COMBOBOX" 8
    addBuiltin 7 0xC007 "SysTreeView32" 16
    addBuiltin 8 0xC008 "SysListView32" 16
    addBuiltin 9 0xC009 "SysTabControl32" 16
    addBuiltin 10 0xC00A "msctls_statusbar32" 16
    addBuiltin 11 0xC00B "ToolbarWindow32" 16
    addBuiltin 12 0xC00C "msctls_updown32" 16
    addBuiltin 13 0xC00D "msctls_trackbar32" 16
    addBuiltin 14 0xC00E "msctls_progress32" 16
    addBuiltin 15 0xC00F "Scintilla" 32

let ensureUserInit () : unit =
    ensureInit ()
    if not userInit then
        userInit <- true
        classTable <- Array.create MaxClasses None
        registerBuiltinClasses ()
        wndTable <- Array.init MaxWindows (fun _ -> { Gen = 1; Value = None })
        msgQueue <- Array.create MaxQueue emptyMsg
        qHead <- 0
        qCount <- 0
        quitPosted <- false
        quitExitCode <- 0L
        timerTable <- Array.init MaxTimers (fun _ -> { Active = false; Hwnd = 0L; Id = 0L; Elapse = 0L; Callback = 0L; DueTick = 0L })
        hookTable <- Array.init MaxHooks (fun _ -> { Active = false; Gen = 1; HookId = 0; Proc = 0L; ThreadId = 0 })
        clipTable <- Array.init 32 (fun _ -> { Active = false; Format = 0; DataHandle = 0L })
        sysBrushes <- Array.zeroCreate sysColors.Length
        keyStates <- Array.zeroCreate 256
        focusHwnd <- 0L
        activeHwnd <- 0L
        captureHwnd <- 0L
        cursorX <- 0
        cursorY <- 0
        cursorClipped <- false
        cursorClipL <- 0
        cursorClipT <- 0
        cursorClipR <- 1280
        cursorClipB <- 720
        cursorShowCount <- 0
        currentCursor <- 1L
        tickNow <- 1000L
        lastMsgPos <- 0L
        lastMsgTime <- 0u
        nextRegMsg <- 0xC000
        dpiAwarenessContext <- -4L
        caret <- { OwnerHwnd = 0L; Width = 0; Height = 0; X = 0; Y = 0; Visible = false }
        clipboardOwner <- 0L
        clipboardOpenBy <- 0L
        clipboardPasteConsented <- false
        presentCount <- 0L
        scratchDepth <- 0

let resetUser () : unit =
    if userInit then
        // Free every live window's off-heap surface cleanly
        for i = 0 to wndTable.Length - 1 do
            match wndTable.[i].Value with
            | Some w ->
                match w.Surface with
                | Some bm ->
                    releaseBitmapMemory bm
                    w.Surface <- None
                | None -> ()
            | None -> ()
        match scratchBuf with
        | Some b ->
            releaseOffHeapBuf b
            scratchBuf <- None
            scratchPage <- 0L
        | None ->
            if scratchPage <> 0L then
                let _ = freePages scratchPage 1
                scratchPage <- 0L
        match userResetHook with
        | Some fn -> fn ()
        | None -> ()
    userInit <- false
    ensureUserInit ()

let allocScratchSlot () : int64 =
    ensureUserInit ()
    if scratchPage = 0L then
        match allocOffHeapBuf PageBytes with
        | Some b ->
            scratchBuf <- Some b
            scratchPage <- EnvironmentBuffers.addr b
        | None -> ()
    if scratchPage = 0L || scratchDepth >= 16 then
        0L
    else
        let slot = scratchPage + int64 scratchDepth * 256L
        scratchDepth <- scratchDepth + 1
        zeroNative slot 256L
        slot

let releaseScratchSlot () : unit =
    if scratchDepth > 0 then
        scratchDepth <- scratchDepth - 1

// ---- Handle & Table Operations ----

let lookupWindow (hwnd: int64) : UserWindow option =
    ensureUserInit ()
    if hwnd = 0L || hwnd = DesktopSentinelHwnd then None
    elif (hwnd &&& 0x000F0000L) = TagHwnd then
        let slot = int (hwnd &&& 0xFFFFL)
        let gen = int ((hwnd >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxWindows then
            let entry = wndTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else None
    else None

let allocWindowSlot (make: int64 -> UserWindow) : UserWindow option =
    ensureUserInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxWindows && found < 0 do
        if wndTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then None
    else
        let slot = wndTable.[found]
        let handle = TagHwnd ||| (int64 slot.Gen <<< 20) ||| int64 found
        let w = make handle
        slot.Value <- Some w
        Some w

let freeWindowSlot (hwnd: int64) : unit =
    if (hwnd &&& 0x000F0000L) = TagHwnd then
        let slot = int (hwnd &&& 0xFFFFL)
        if slot >= 0 && slot < MaxWindows then
            wndTable.[slot].Value <- None
            wndTable.[slot].Gen <- if wndTable.[slot].Gen >= 32000 then 1 else wndTable.[slot].Gen + 1

let findDirtyWindowSlot (hwndFilter: int64) : UserWindow option =
    ensureUserInit ()
    let mutable i = 0
    let mutable found : UserWindow option = None
    while i < MaxWindows && found.IsNone do
        match wndTable.[i].Value with
        | Some w when w.Visible && w.Dirty && (hwndFilter = 0L || w.Handle = hwndFilter) ->
            found <- Some w
        | _ -> ()
        i <- i + 1
    found

let iterWindows (fn: UserWindow -> bool) : unit =
    ensureUserInit ()
    let mutable i = 0
    let mutable cont = true
    while i < MaxWindows && cont do
        match wndTable.[i].Value with
        | Some w -> cont <- fn w
        | None -> ()
        i <- i + 1

let sameCodeUnitsCI (a: int[]) (b: int[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while i < a.Length && eq do
            if asciiUpper a.[i] <> asciiUpper b.[i] then eq <- false
            i <- i + 1
        eq

let lookupClassByAtom (atom: int) : WndClass option =
    ensureUserInit ()
    if atom = DialogClassAtom then classTable.[0]
    else
        let idx = atom - 0xC000
        if idx >= 0 && idx < MaxClasses then classTable.[idx] else None

let lookupClassByName (name: int[]) : WndClass option =
    ensureUserInit ()
    let mutable i = 0
    let mutable found : WndClass option = None
    while i < MaxClasses && found.IsNone do
        match classTable.[i] with
        | Some c when sameCodeUnitsCI c.ClassName name -> found <- Some c
        | _ -> ()
        i <- i + 1
    found

let registerClassSlot (cls: WndClass) : int =
    ensureUserInit ()
    if lookupClassByName cls.ClassName |> Option.isSome then 0
    else
        let mutable i = 0
        let mutable found = -1
        while i < MaxClasses && found < 0 do
            if classTable.[i].IsNone then found <- i
            i <- i + 1
        if found < 0 then 0
        else
            let atom = 0xC000 + found
            classTable.[found] <- Some { cls with Atom = atom }
            atom

let unregisterClassByName (name: int[]) : bool =
    ensureUserInit ()
    let mutable i = 0
    let mutable ok = false
    while i < MaxClasses && not ok do
        match classTable.[i] with
        | Some c when sameCodeUnitsCI c.ClassName name ->
            if c.RefCount = 0 then
                classTable.[i] <- None
                ok <- true
        | _ -> ()
        i <- i + 1
    ok

let unregisterClassByAtom (atom: int) : bool =
    ensureUserInit ()
    let idx = atom - 0xC000
    if idx >= 0 && idx < MaxClasses then
        match classTable.[idx] with
        | Some c when c.RefCount = 0 ->
            classTable.[idx] <- None
            true
        | _ -> false
    else false

// ---- Message Queue Helpers ----

let enqueueMsg (m: QueuedMsg) : bool =
    ensureUserInit ()
    if qCount >= MaxQueue then false
    else
        let tail = (qHead + qCount) % MaxQueue
        msgQueue.[tail] <- m
        qCount <- qCount + 1
        true

let peekQueueMatching (hwndFilter: int64) (minMsg: int) (maxMsg: int) (remove: bool) : QueuedMsg option =
    ensureUserInit ()
    let mutable offset = 0
    let mutable foundOffset = -1
    while offset < qCount && foundOffset < 0 do
        let idx = (qHead + offset) % MaxQueue
        let m = msgQueue.[idx]
        let hwndOk = (hwndFilter = 0L) || (m.Hwnd = hwndFilter)
        let rangeOk = (minMsg = 0 && maxMsg = 0) || (m.Message >= minMsg && m.Message <= maxMsg)
        if hwndOk && rangeOk then foundOffset <- offset
        offset <- offset + 1
    if foundOffset < 0 then None
    else
        let idx = (qHead + foundOffset) % MaxQueue
        let res = msgQueue.[idx]
        if remove then
            // Compact queue preserving FIFO order
            let mutable k = foundOffset
            while k < qCount - 1 do
                msgQueue.[(qHead + k) % MaxQueue] <- msgQueue.[(qHead + k + 1) % MaxQueue]
                k <- k + 1
            qCount <- qCount - 1
        Some res

let setQuitFlag (code: int64) : unit =
    ensureUserInit ()
    quitPosted <- true
    quitExitCode <- code

let consumeQuitFlag (remove: bool) : (bool * int64) =
    ensureUserInit ()
    if quitPosted then
        let code = quitExitCode
        if remove then quitPosted <- false
        true, code
    else
        false, 0L

// ---- Timers & Hooks ----

let getTimerTable () : TimerEntry[] = ensureUserInit (); timerTable
let getHookTable () : HookEntry[] = ensureUserInit (); hookTable
let getClipTable () : ClipEntry[] = ensureUserInit (); clipTable

let allocHook (hookId: int) (proc: int64) (tid: int) : int64 =
    ensureUserInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxHooks && found < 0 do
        if not hookTable.[i].Active then found <- i
        i <- i + 1
    if found < 0 then 0L
    else
        let h = hookTable.[found]
        h.Active <- true
        h.HookId <- hookId
        h.Proc <- proc
        h.ThreadId <- tid
        TagHook ||| (int64 h.Gen <<< 20) ||| int64 found

let freeHook (hhook: int64) : bool =
    ensureUserInit ()
    if (hhook &&& 0x000F0000L) <> TagHook then false
    else
        let slot = int (hhook &&& 0xFFFFL)
        let gen = int ((hhook >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxHooks && hookTable.[slot].Active && hookTable.[slot].Gen = gen then
            hookTable.[slot].Active <- false
            hookTable.[slot].Gen <- if hookTable.[slot].Gen >= 32000 then 1 else hookTable.[slot].Gen + 1
            true
        else false

let getSysColorBrushHandle (idx: int) : int64 =
    ensureUserInit ()
    if idx < 0 || idx >= sysColors.Length then 0L
    else
        if sysBrushes.[idx] = 0L then
            let br = allocObj (ObjBrush { Style = BS_SOLID; Color = sysColors.[idx]; Hatch = 0; Pattern = None; IsStock = true; IsDCBrush = false; SelectedCount = 0 })
            sysBrushes.[idx] <- br
        sysBrushes.[idx]
