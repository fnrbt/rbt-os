/// A small comfort layer over the raw win32_call intrinsics, so Win32 programs
/// read like ordinary code. Compile it alongside a program with:
///   dotnet run --project compiler -- --emit-win32 out.exe examples/win32/win32.fs prog.fs
///
/// The intrinsics (win32CallN, W32_* ids, strData, win32Scratch, ptrWrite32)
/// come from the compiler prelude.
[<AutoOpen>]
module Win32

// ----------------------------------------------------------------------------
// Colours — COLORREF is 0x00BBGGRR
// ----------------------------------------------------------------------------
let rgb (r: int) (g: int) (b: int) : int = r ||| (g <<< 8) ||| (b <<< 16)

// ----------------------------------------------------------------------------
// Console output (the PE is a console subsystem app, so stdout works)
// ----------------------------------------------------------------------------
let putc (c: int) : unit = win32Putc c

let putStr (s: string) : unit =
    let mutable i = 0
    let n = String.length s
    while i < n do
        putc (int (s.[i]))
        i <- i + 1

let putLine (s: string) : unit =
    putStr s
    putc 10

let rec putNat (n: int) : unit =
    if n >= 10 then putNat (n / 10)
    putc (48 + n % 10)

let putInt (n: int) : unit =
    if n < 0 then
        putc 45
        putNat (0 - n)
    else
        putNat n

// ----------------------------------------------------------------------------
// Misc
// ----------------------------------------------------------------------------
let messageBox (title: string) (text: string) : int =
    win32Call4 W32_MessageBoxA 0 (strData text) (strData title) 0

let sleep (ms: int) : unit =
    let _ = win32Call1 W32_Sleep ms
    ()

let keyDown (vkey: int) : bool =
    // GetAsyncKeyState: high bit set while the key is held
    (win32Call1 W32_GetAsyncKeyState vkey) &&& 0x8000 <> 0

// Common virtual-key codes
let keyEsc = 0x1B
let keyLeft = 0x25
let keyUp = 0x26
let keyRight = 0x27
let keyDownArrow = 0x28
let keySpace = 0x20

// ----------------------------------------------------------------------------
// The compiler gives every program one static scratch buffer. We carve it up:
//   0  .. 39   WNDCLASSA  (only needed during createWindow)
//   64 .. 91   MSG        (used by pumpMessages)
//   128 .. 143 RECT       (used by fillRect)
// ----------------------------------------------------------------------------
let private msgBuf () : int = win32Scratch () + 64
let private rectBuf () : int = win32Scratch () + 128

/// Register a class and open a visible top-level window. Returns the HWND.
let createWindow (title: string) (width: int) (height: int) (bgColor: int) : int =
    let sc = win32Scratch ()
    let hInst = win32Call1 W32_GetModuleHandleA 0
    let cursor = win32Call2 W32_LoadCursorA 0 32512        // IDC_ARROW
    let bg = win32Call1 W32_CreateSolidBrush bgColor
    ptrWrite32 (sc + 0) 0                                   // style
    ptrWrite32 (sc + 4) (win32IatPtr W32_DefWindowProcA)    // lpfnWndProc
    ptrWrite32 (sc + 8) 0
    ptrWrite32 (sc + 12) 0
    ptrWrite32 (sc + 16) hInst
    ptrWrite32 (sc + 20) 0                                   // hIcon
    ptrWrite32 (sc + 24) cursor
    ptrWrite32 (sc + 28) bg                                  // hbrBackground
    ptrWrite32 (sc + 32) 0
    ptrWrite32 (sc + 36) (strData "fscwin")                 // lpszClassName
    let _ = win32Call1 W32_RegisterClassA sc
    let style = 0x10CF0000                                   // WS_OVERLAPPEDWINDOW | WS_VISIBLE
    let hwnd = win32Call12 W32_CreateWindowExA 0 (strData "fscwin") (strData title) style 140 110 width height 0 0 hInst 0
    let _ = win32Call2 W32_ShowWindow hwnd 5
    let _ = win32Call1 W32_UpdateWindow hwnd
    hwnd

/// Drain queued window messages (keeps the window responsive / draggable).
let pumpMessages () : unit =
    let m = msgBuf ()
    let mutable go = true
    while go do
        let got = win32Call5 W32_PeekMessageA m 0 0 0 1
        if got = 0 then go <- false
        else
            let _ = win32Call1 W32_TranslateMessage m
            let _ = win32Call1 W32_DispatchMessageA m
            ()

/// True while the window still exists (false once the user closes it).
let windowOpen (hwnd: int) : bool =
    win32Call1 W32_IsWindow hwnd <> 0

// ----------------------------------------------------------------------------
// Immediate-mode drawing on a device context
// ----------------------------------------------------------------------------
let getDC (hwnd: int) : int = win32Call1 W32_GetDC hwnd

let releaseDC (hwnd: int) (hdc: int) : unit =
    let _ = win32Call2 W32_ReleaseDC hwnd hdc
    ()

let fillRect (hdc: int) (l: int) (t: int) (r: int) (b: int) (color: int) : unit =
    let rc = rectBuf ()
    ptrWrite32 (rc + 0) l
    ptrWrite32 (rc + 4) t
    ptrWrite32 (rc + 8) r
    ptrWrite32 (rc + 12) b
    let br = win32Call1 W32_CreateSolidBrush color
    let _ = win32Call3 W32_FillRect hdc rc br
    let _ = win32Call1 W32_DeleteObject br
    ()

/// Draw a hollow rectangle outline (default black pen, no fill). Selects the
/// stock NULL_BRUSH so Rectangle doesn't paint its interior white.
let rectOutline (hdc: int) (l: int) (t: int) (r: int) (b: int) : unit =
    let hollow = win32Call1 W32_GetStockObject 5           // NULL_BRUSH
    let _ = win32Call2 W32_SelectObject hdc hollow
    let _ = win32Call5 W32_Rectangle hdc l t r b
    ()

let drawText (hdc: int) (x: int) (y: int) (color: int) (s: string) : unit =
    let _ = win32Call2 W32_SetBkMode hdc 1                  // TRANSPARENT
    let _ = win32Call2 W32_SetTextColor hdc color
    let _ = win32Call5 W32_TextOutA hdc x y (strData s) (String.length s)
    ()
