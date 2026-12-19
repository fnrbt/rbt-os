/// Native Win32 bindings and shared helpers for the Windows samples.
[<AutoOpen>]
module Win32

open System
open System.Collections.Generic
type private Win32Exception = System.ComponentModel.Win32Exception
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

#nowarn "9" // The native buffers used here only live across synchronous calls.

[<UnmanagedFunctionPointer(CallingConvention.Winapi)>]
type WndProc = delegate of nativeint * uint32 * unativeint * nativeint -> nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type WindowClass =
    val mutable Style: uint32
    val mutable WindowProc: nativeint
    val mutable ClassExtra: int
    val mutable WindowExtra: int
    val mutable Instance: nativeint
    val mutable Icon: nativeint
    val mutable Cursor: nativeint
    val mutable Background: nativeint
    val mutable MenuName: nativeint
    val mutable ClassName: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private CommonControls =
    val Size: uint32
    val Classes: uint32
    new (classes) = { Size = 8u; Classes = classes }

// Win32 BOOL is a signed 32-bit integer (GetMessageA can return -1).
// Handles, addresses and LPARAM/LRESULT are pointer-sized; WPARAM is unsigned.
module private Native =
    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint VirtualAlloc(nativeint address, unativeint size, uint32 allocationType, uint32 protection)

    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int VirtualFree(nativeint address, unativeint size, uint32 freeType)

    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int WriteFile(nativeint file, nativeint buffer, uint32 length, nativeint bytesWritten, nativeint overlapped)

    [<DllImport("kernel32.dll", ExactSpelling = true)>]
    extern void Sleep(uint32 milliseconds)

    [<DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern nativeint GetModuleHandleA(string moduleName)

    [<DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int MessageBoxA(nativeint owner, string text, string caption, uint32 flags)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern uint16 RegisterClassA(WindowClass& windowClass)

    [<DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int UnregisterClassA(string className, nativeint instance)

    [<DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern nativeint CreateWindowExA(uint32 extendedStyle, string className, string windowName, uint32 style, int x, int y, int width, int height, nativeint parent, nativeint menu, nativeint instance, nativeint parameter)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint DefWindowProcA(nativeint window, uint32 message, unativeint wParam, nativeint lParam)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int ShowWindow(nativeint window, int command)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int UpdateWindow(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint GetDC(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int ReleaseDC(nativeint window, nativeint dc)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int PeekMessageA(nativeint message, nativeint window, uint32 minMessage, uint32 maxMessage, uint32 remove)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int TranslateMessage(nativeint message)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint DispatchMessageA(nativeint message)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int FillRect(nativeint dc, nativeint rect, nativeint brush)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int InvalidateRect(nativeint window, nativeint rect, int erase)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int GetMessageA(nativeint message, nativeint window, uint32 minMessage, uint32 maxMessage)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern void PostQuitMessage(int exitCode)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int IsWindow(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint LoadCursorA(nativeint instance, nativeint cursorName)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int16 GetAsyncKeyState(int virtualKey)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint BeginPaint(nativeint window, nativeint paint)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int EndPaint(nativeint window, nativeint paint)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern unativeint SetTimer(nativeint window, unativeint id, uint32 interval, nativeint timerProc)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int GetClientRect(nativeint window, nativeint rect)

    [<DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int SetWindowTextA(nativeint window, string text)

    [<DllImport("user32.dll", ExactSpelling = true, EntryPoint = "SetWindowTextA", SetLastError = true)>]
    extern int SetWindowTextPtrA(nativeint window, nativeint text)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int GetWindowTextA(nativeint window, nativeint text, int capacity)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int GetWindowTextLengthA(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint SendMessageA(nativeint window, uint32 message, unativeint wParam, nativeint lParam)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int EnableWindow(nativeint window, int enable)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int MoveWindow(nativeint window, int x, int y, int width, int height, int repaint)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern nativeint CreateSolidBrush(uint32 color)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int Rectangle(nativeint dc, int left, int top, int right, int bottom)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int TextOutA(nativeint dc, int x, int y, nativeint text, int length)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern uint32 SetTextColor(nativeint dc, uint32 color)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int SetBkMode(nativeint dc, int mode)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern nativeint SelectObject(nativeint dc, nativeint item)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int DeleteObject(nativeint item)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern nativeint GetStockObject(int index)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern nativeint CreateCompatibleDC(nativeint dc)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern nativeint CreateCompatibleBitmap(nativeint dc, int width, int height)

    [<DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int BitBlt(nativeint dst, int x, int y, int width, int height, nativeint src, int srcX, int srcY, uint32 rasterOp)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int DeleteDC(nativeint dc)

    [<DllImport("comctl32.dll", ExactSpelling = true)>]
    extern void InitCommonControls()

    [<DllImport("comctl32.dll", ExactSpelling = true)>]
    extern int InitCommonControlsEx(CommonControls& controls)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int DestroyWindow(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern nativeint GetFocus()

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint SetFocus(nativeint window)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint CreateMenu()

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint CreatePopupMenu()

    [<DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int AppendMenuA(nativeint menu, uint32 flags, unativeint item, string caption)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int SetMenu(nativeint window, nativeint menu)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int GetWindowRect(nativeint window, nativeint rect)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int IsDialogMessageA(nativeint dialog, nativeint message)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint CreateAcceleratorTableA(nativeint entries, int count)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int DestroyAcceleratorTable(nativeint table)

    [<DllImport("user32.dll", ExactSpelling = true)>]
    extern int TranslateAcceleratorA(nativeint window, nativeint table, nativeint message)

    [<DllImport("comdlg32.dll", ExactSpelling = true)>]
    extern int GetOpenFileNameA(nativeint openFileName)

    [<DllImport("comdlg32.dll", ExactSpelling = true)>]
    extern int GetSaveFileNameA(nativeint openFileName)

    [<DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern nativeint CreateFileA(string fileName, uint32 access, uint32 share, nativeint security, uint32 disposition, uint32 flags, nativeint templateFile)

    [<DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "CreateFileA", SetLastError = true)>]
    extern nativeint CreateFilePtrA(nativeint fileName, uint32 access, uint32 share, nativeint security, uint32 disposition, uint32 flags, nativeint templateFile)

    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int ReadFile(nativeint file, nativeint buffer, uint32 length, nativeint bytesRead, nativeint overlapped)

    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int CloseHandle(nativeint handle)

    [<DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern uint32 GetPrivateProfileStringA(string section, string key, string defaultValue, nativeint buffer, uint32 capacity, string fileName)

    [<DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int WritePrivateProfileStringA(string section, string key, string value, string fileName)

    [<DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "WritePrivateProfileStringA", CharSet = CharSet.Ansi, SetLastError = true)>]
    extern int WritePrivateProfileStringPtrA(string section, string key, nativeint value, string fileName)

    [<DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)>]
    extern nativeint CreateFontA(int height, int width, int escapement, int orientation, int weight, uint32 italic, uint32 underline, uint32 strikeOut, uint32 charSet, uint32 outputPrecision, uint32 clipPrecision, uint32 quality, uint32 pitchAndFamily, string face)

    [<DllImport("gdi32.dll", ExactSpelling = true)>]
    extern int GetTextExtentPoint32A(nativeint dc, nativeint text, int length, nativeint size)

    [<DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)>]
    extern nativeint CreateThread(nativeint attributes, unativeint stackSize, nativeint startAddress, nativeint parameter, uint32 flags, nativeint threadId)

    [<DllImport("user32.dll", ExactSpelling = true, SetLastError = true)>]
    extern int PostMessageA(nativeint window, uint32 message, unativeint wParam, nativeint lParam)

// Curried wrappers take the same arguments as the native functions.
let W32_VirtualAlloc address size allocationType protection = Native.VirtualAlloc(address, size, allocationType, protection)
let W32_VirtualFree address size freeType = Native.VirtualFree(address, size, freeType)
let W32_WriteFile file buffer length bytesWritten overlapped = Native.WriteFile(file, buffer, length, bytesWritten, overlapped)
let W32_Sleep milliseconds = Native.Sleep(milliseconds)
let W32_GetModuleHandleA moduleName = Native.GetModuleHandleA(moduleName)
let W32_MessageBoxA owner text caption flags = Native.MessageBoxA(owner, text, caption, flags)
/// Registers a raw WNDCLASSA. Prefer registerWindowClass for managed callbacks.
let W32_RegisterClassA (windowClass: byref<WindowClass>) = Native.RegisterClassA(&windowClass)
let W32_CreateWindowExA extendedStyle className windowName style x y width height parent menu instance parameter = Native.CreateWindowExA(extendedStyle, className, windowName, style, x, y, width, height, parent, menu, instance, parameter)
let W32_DefWindowProcA window message wParam lParam = Native.DefWindowProcA(window, message, wParam, lParam)
let W32_ShowWindow window command = Native.ShowWindow(window, command)
let W32_UpdateWindow window = Native.UpdateWindow(window)
let W32_GetDC window = Native.GetDC(window)
let W32_ReleaseDC window dc = Native.ReleaseDC(window, dc)
let W32_PeekMessageA message window minMessage maxMessage remove = Native.PeekMessageA(message, window, minMessage, maxMessage, remove)
let W32_TranslateMessage message = Native.TranslateMessage(message)
let W32_DispatchMessageA message = Native.DispatchMessageA(message)
let W32_FillRect dc rect brush = Native.FillRect(dc, rect, brush)
let W32_InvalidateRect window rect erase = Native.InvalidateRect(window, rect, erase)
let W32_GetMessageA message window minMessage maxMessage = Native.GetMessageA(message, window, minMessage, maxMessage)
let W32_PostQuitMessage exitCode = Native.PostQuitMessage(exitCode)
let W32_IsWindow window = Native.IsWindow(window)
let W32_LoadCursorA instance cursorName = Native.LoadCursorA(instance, cursorName)
let W32_GetAsyncKeyState virtualKey = Native.GetAsyncKeyState(virtualKey)
let W32_BeginPaint window paint = Native.BeginPaint(window, paint)
let W32_EndPaint window paint = Native.EndPaint(window, paint)
let W32_SetTimer window id interval timerProc = Native.SetTimer(window, id, interval, timerProc)
let W32_GetClientRect window rect = Native.GetClientRect(window, rect)
let W32_SetWindowTextA window text = Native.SetWindowTextA(window, text)
let W32_SetWindowTextPtrA window text = Native.SetWindowTextPtrA(window, text)
let W32_GetWindowTextA window text capacity = Native.GetWindowTextA(window, text, capacity)
let W32_GetWindowTextLengthA window = Native.GetWindowTextLengthA(window)
let W32_SendMessageA window message wParam lParam = Native.SendMessageA(window, message, wParam, lParam)
let W32_EnableWindow window enable = Native.EnableWindow(window, enable)
let W32_MoveWindow window x y width height repaint = Native.MoveWindow(window, x, y, width, height, repaint)
let W32_CreateSolidBrush color = Native.CreateSolidBrush(color)
let W32_Rectangle dc left top right bottom = Native.Rectangle(dc, left, top, right, bottom)
let W32_TextOutA dc x y text length = Native.TextOutA(dc, x, y, text, length)
let W32_SetTextColor dc color = Native.SetTextColor(dc, color)
let W32_SetBkMode dc mode = Native.SetBkMode(dc, mode)
let W32_SelectObject dc item = Native.SelectObject(dc, item)
let W32_DeleteObject item = Native.DeleteObject(item)
let W32_GetStockObject index = Native.GetStockObject(index)
let W32_CreateCompatibleDC dc = Native.CreateCompatibleDC(dc)
let W32_CreateCompatibleBitmap dc width height = Native.CreateCompatibleBitmap(dc, width, height)
let W32_BitBlt dst x y width height src srcX srcY rasterOp = Native.BitBlt(dst, x, y, width, height, src, srcX, srcY, rasterOp)
let W32_DeleteDC dc = Native.DeleteDC(dc)
let W32_InitCommonControls () = Native.InitCommonControls()
let W32_DestroyWindow window = Native.DestroyWindow(window)
let W32_GetFocus () = Native.GetFocus()
let W32_SetFocus window = Native.SetFocus(window)
let W32_CreateMenu () = Native.CreateMenu()
let W32_CreatePopupMenu () = Native.CreatePopupMenu()
let W32_AppendMenuA menu flags item caption = Native.AppendMenuA(menu, flags, item, caption)
let W32_SetMenu window menu = Native.SetMenu(window, menu)
let W32_GetWindowRect window rect = Native.GetWindowRect(window, rect)
let W32_IsDialogMessageA dialog message = Native.IsDialogMessageA(dialog, message)
let W32_CreateAcceleratorTableA entries count = Native.CreateAcceleratorTableA(entries, count)
let W32_DestroyAcceleratorTable table = Native.DestroyAcceleratorTable(table)
let W32_TranslateAcceleratorA window table message = Native.TranslateAcceleratorA(window, table, message)
let W32_GetOpenFileNameA openFileName = Native.GetOpenFileNameA(openFileName)
let W32_GetSaveFileNameA openFileName = Native.GetSaveFileNameA(openFileName)
let W32_CreateFileA fileName access share security disposition flags templateFile = Native.CreateFileA(fileName, access, share, security, disposition, flags, templateFile)
let W32_CreateFilePtrA fileName access share security disposition flags templateFile = Native.CreateFilePtrA(fileName, access, share, security, disposition, flags, templateFile)
let W32_ReadFile file buffer length bytesRead overlapped = Native.ReadFile(file, buffer, length, bytesRead, overlapped)
let W32_CloseHandle handle = Native.CloseHandle(handle)
let W32_GetPrivateProfileStringA section key defaultValue buffer capacity fileName = Native.GetPrivateProfileStringA(section, key, defaultValue, buffer, capacity, fileName)
let W32_WritePrivateProfileStringA section key value fileName = Native.WritePrivateProfileStringA(section, key, value, fileName)
let W32_WritePrivateProfileStringPtrA section key value fileName = Native.WritePrivateProfileStringPtrA(section, key, value, fileName)
let W32_CreateFontA height width escapement orientation weight italic underline strikeOut charSet outputPrecision clipPrecision quality pitchAndFamily face = Native.CreateFontA(height, width, escapement, orientation, weight, italic, underline, strikeOut, charSet, outputPrecision, clipPrecision, quality, pitchAndFamily, face)
let W32_GetTextExtentPoint32A dc text length size = Native.GetTextExtentPoint32A(dc, text, length, size)
/// startAddress is a native LPTHREAD_START_ROUTINE; its owner must keep it alive until the thread exits.
let W32_CreateThread attributes stackSize startAddress parameter flags threadId = Native.CreateThread(attributes, stackSize, startAddress, parameter, flags, threadId)
let W32_PostMessageA window message wParam lParam = Native.PostMessageA(window, message, wParam, lParam)

/// Register common-control classes, including when using comctl32 v6.
let initCommonControls (flags: uint32) =
    let mutable controls = CommonControls(flags)
    if Native.InitCommonControlsEx(&controls) = 0 then
        invalidOp "InitCommonControlsEx failed."

// Byte and DWORD access for the samples' native structures and buffers. Use
// the Native helpers for pointer fields, not the fixed-width DWORD helpers.
let ptrRead8 (address: nativeint) = int (Marshal.ReadByte address)
let ptrRead16 (address: nativeint) = int (uint16 (Marshal.ReadInt16 address))
let ptrRead32 (address: nativeint) = Marshal.ReadInt32 address
let ptrReadNative (address: nativeint) = Marshal.ReadIntPtr address
let ptrWrite8 (address: nativeint) (value: int) = Marshal.WriteByte(address, byte value)
let ptrWrite16 (address: nativeint) (value: int) = Marshal.WriteInt16(address, int16 value)
let ptrWrite32 (address: nativeint) (value: int) = Marshal.WriteInt32(address, value)
let ptrWriteNative (address: nativeint) (value: nativeint) = Marshal.WriteIntPtr(address, value)

// Shared scratch space belongs to its calling thread. Use a local buffer for
// native calls that can reenter code using the same scratch offsets.
type private Scratch =
    [<ThreadStatic; DefaultValue>]
    static val mutable private buffer: byte array

    static member Address =
        if isNull Scratch.buffer then
            Scratch.buffer <- GC.AllocateArray<byte>(1024, pinned = true)
        use p = fixed Scratch.buffer
        NativePtr.toNativeInt p

let win32Scratch () = Scratch.Address

/// Lend NUL-terminated ANSI bytes to a synchronous call. The pointer cannot escape.
let inline withAnsi (text: string) (usePointer: nativeint -> 'a) =
    let p = Marshal.StringToCoTaskMemAnsi text
    try usePointer p
    finally Marshal.FreeCoTaskMem p

let readAnsi (address: nativeint) = Marshal.PtrToStringAnsi address
let readAnsiN (address: nativeint) (length: int) = Marshal.PtrToStringAnsi(address, length)

/// Length in bytes (not managed UTF-16 code units), excluding the terminator.
let ansiByteLength (address: nativeint) =
    let mutable length = 0
    while Marshal.ReadByte(address, length) <> 0uy do
        length <- length + 1
    length

let private classCallbacks = Dictionary<struct (string * nativeint), WndProc>()

/// A successful registration owns the background brush and roots wndProc
/// until the class is unregistered (or the process ends).
let registerWindowClass className instance background (wndProc: WndProc) =
    let cursor = W32_LoadCursorA 0n 32512n // IDC_ARROW via MAKEINTRESOURCEA
    if cursor = 0n then raise (Win32Exception(Marshal.GetLastWin32Error()))
    lock classCallbacks (fun () ->
        withAnsi className (fun name ->
            let mutable wc = Unchecked.defaultof<WindowClass>
            wc.WindowProc <- Marshal.GetFunctionPointerForDelegate wndProc
            wc.Instance <- instance
            wc.Cursor <- cursor
            wc.Background <- background
            wc.ClassName <- name
            if W32_RegisterClassA &wc = 0us then
                raise (Win32Exception(Marshal.GetLastWin32Error()))
            classCallbacks.Add(struct (className, instance), wndProc)))

let W32_UnregisterClassA (className: string) (instance: nativeint) =
    lock classCallbacks (fun () ->
        let result = Native.UnregisterClassA(className, instance)
        if result <> 0 then classCallbacks.Remove(struct (className, instance)) |> ignore
        result)

[<Literal>]
let WM_DESTROY = 0x0002u
[<Literal>]
let WM_SIZE = 0x0005u
[<Literal>]
let WM_PAINT = 0x000Fu
[<Literal>]
let WM_CLOSE = 0x0010u
[<Literal>]
let WM_QUIT = 0x0012u
[<Literal>]
let WM_SETFONT = 0x0030u
[<Literal>]
let WM_NOTIFY = 0x004Eu
[<Literal>]
let WM_COMMAND = 0x0111u
[<Literal>]
let WM_TIMER = 0x0113u
[<Literal>]
let WM_HSCROLL = 0x0114u
[<Literal>]
let WM_APP = 0x8000u

// COLORREF is 0x00BBGGRR.
let rgb (r: int) (g: int) (b: int) = r ||| (g <<< 8) ||| (b <<< 16)

let putc (c: int) = Console.Write(char c)
let win32Putc (c: int) = putc c
let putStr (s: string) = Console.Write s
let putLine (s: string) = Console.WriteLine s
let putNat (n: int) = Console.Write n
let putInt (n: int) = Console.Write n

let messageBox title text = W32_MessageBoxA 0n text title 0u
let sleep (ms: int) = W32_Sleep (uint32 ms)
let keyDown (vkey: int) = W32_GetAsyncKeyState vkey < 0s

let keyEsc = 0x1B
let keyLeft = 0x25
let keyUp = 0x26
let keyRight = 0x27
let keyDownArrow = 0x28
let keySpace = 0x20

let private defaultProc = WndProc(fun window message wParam lParam -> W32_DefWindowProcA window message wParam lParam)
let private drawingClasses = Dictionary<int, string>()

/// Register a class and open a visible top-level drawing window.
let createWindow title width height bgColor =
    let instance = W32_GetModuleHandleA null
    if instance = 0n then raise (Win32Exception(Marshal.GetLastWin32Error()))
    let cls =
        lock drawingClasses (fun () ->
            match drawingClasses.TryGetValue bgColor with
            | true, existing -> existing
            | false, _ ->
                let name = sprintf "fscwin_%08x" bgColor
                let brush = W32_CreateSolidBrush (uint32 bgColor)
                if brush = 0n then invalidOp "Cannot create the window background brush."
                try registerWindowClass name instance brush defaultProc
                with _ ->
                    W32_DeleteObject brush |> ignore
                    reraise ()
                drawingClasses.Add(bgColor, name)
                name)
    let style = 0x10CF0000u // WS_OVERLAPPEDWINDOW | WS_VISIBLE
    let window = W32_CreateWindowExA 0u cls title style 140 110 width height 0n 0n instance 0n
    if window = 0n then raise (Win32Exception(Marshal.GetLastWin32Error()))
    W32_ShowWindow window 5 |> ignore
    W32_UpdateWindow window |> ignore
    window

/// Drain queued window messages to keep an immediate-mode drawing window responsive.
let pumpMessages () =
    let message = NativePtr.stackalloc<int64> 6 |> NativePtr.toNativeInt // MSG; 32 bytes on x86, 48 on x64
    while W32_PeekMessageA message 0n 0u 0u 1u <> 0 do
        W32_TranslateMessage message |> ignore
        W32_DispatchMessageA message |> ignore

let windowOpen window = W32_IsWindow window <> 0
let getDC window = W32_GetDC window
let releaseDC window dc = W32_ReleaseDC window dc |> ignore

let fillRect dc l t r b color =
    let rect = NativePtr.stackalloc<int> 4
    NativePtr.set rect 0 l
    NativePtr.set rect 1 t
    NativePtr.set rect 2 r
    NativePtr.set rect 3 b
    let brush = W32_CreateSolidBrush (uint32 color)
    W32_FillRect dc (NativePtr.toNativeInt rect) brush |> ignore
    W32_DeleteObject brush |> ignore

/// Draw a hollow rectangle outline, restoring the DC's original brush afterward.
let rectOutline dc l t r b =
    let original = W32_SelectObject dc (W32_GetStockObject 5) // NULL_BRUSH
    W32_Rectangle dc l t r b |> ignore
    W32_SelectObject dc original |> ignore

let drawText dc x y color text =
    W32_SetBkMode dc 1 |> ignore // TRANSPARENT
    W32_SetTextColor dc (uint32 color) |> ignore
    withAnsi text (fun p -> W32_TextOutA dc x y p (ansiByteLength p) |> ignore)
