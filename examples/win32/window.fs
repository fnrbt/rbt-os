module Win

open System
open System.Runtime.InteropServices
open System.Threading

[<UnmanagedFunctionPointer(CallingConvention.Winapi)>]
type WndProc = delegate of nativeint * uint32 * nativeint * nativeint -> nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type WndClass =
    val mutable style: uint32
    val mutable wndProc: nativeint
    val mutable clsExtra: int
    val mutable wndExtra: int
    val mutable instance: nativeint
    val mutable icon: nativeint
    val mutable cursor: nativeint
    val mutable background: nativeint
    val mutable menuName: nativeint
    val mutable className: nativeint

[<Struct; StructLayout(LayoutKind.Sequential)>]
type Msg =
    val mutable hwnd: nativeint
    val mutable message: uint32
    val mutable wparam: nativeint
    val mutable lparam: nativeint
    val mutable time: uint32
    val mutable x: int
    val mutable y: int
    val mutable privateData: uint32

[<Struct; StructLayout(LayoutKind.Sequential)>]
type Rect =
    val mutable left: int
    val mutable top: int
    val mutable right: int
    val mutable bottom: int

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode)>]
extern nativeint GetModuleHandleW(string name)
[<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
extern nativeint DefWindowProcW(nativeint hwnd, uint32 msg, nativeint wp, nativeint lp)
[<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
extern uint16 RegisterClassW(WndClass& cls)
[<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
extern nativeint CreateWindowExW(uint32 exStyle, string cls, string title, uint32 style, int x, int y, int width, int height, nativeint parent, nativeint menu, nativeint instance, nativeint param)
[<DllImport("user32.dll")>]
extern bool ShowWindow(nativeint hwnd, int cmd)
[<DllImport("user32.dll")>]
extern bool UpdateWindow(nativeint hwnd)
[<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
extern bool PeekMessageW(Msg& msg, nativeint hwnd, uint32 min, uint32 max, uint32 remove)
[<DllImport("user32.dll")>]
extern bool TranslateMessage(Msg& msg)
[<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
extern nativeint DispatchMessageW(Msg& msg)
[<DllImport("user32.dll")>]
extern nativeint GetDC(nativeint hwnd)
[<DllImport("user32.dll")>]
extern int ReleaseDC(nativeint hwnd, nativeint dc)
[<DllImport("user32.dll")>]
extern int FillRect(nativeint dc, Rect& rect, nativeint brush)
[<DllImport("gdi32.dll")>]
extern nativeint CreateSolidBrush(uint32 color)
[<DllImport("gdi32.dll")>]
extern bool DeleteObject(nativeint obj)
[<DllImport("gdi32.dll")>]
extern int SetBkMode(nativeint dc, int mode)
[<DllImport("gdi32.dll")>]
extern uint32 SetTextColor(nativeint dc, uint32 color)
[<DllImport("gdi32.dll", CharSet = CharSet.Unicode)>]
extern bool TextOutW(nativeint dc, int x, int y, string text, int length)

let fillRect dc l t r b color =
    let mutable rect = Rect(left = l, top = t, right = r, bottom = b)
    let brush = CreateSolidBrush(color)
    FillRect(dc, &rect, brush) |> ignore
    DeleteObject(brush) |> ignore

let drawText dc x y (text: string) =
    SetBkMode(dc, 1) |> ignore
    SetTextColor(dc, 0x00F0F0F0u) |> ignore
    TextOutW(dc, x, y, text, text.Length) |> ignore

[<STAThread; EntryPoint>]
let main _ =
    let instance = GetModuleHandleW(null)
    let proc = WndProc(fun hwnd msg wp lp -> DefWindowProcW(hwnd, msg, wp, lp))
    let className = Marshal.StringToHGlobalUni("fsharpwin")
    let mutable cls = WndClass(wndProc = Marshal.GetFunctionPointerForDelegate(proc), instance = instance,
                               background = CreateSolidBrush(0x00201810u), className = className)
    let registered = RegisterClassW(&cls)
    Marshal.FreeHGlobal(className)
    if registered = 0us then failwith "RegisterClassW failed"
    let hwnd = CreateWindowExW(0u, "fsharpwin", "F# window", 0x10CF0000u, 140, 120, 660, 480, 0n, 0n, instance, 0n)
    if hwnd = 0n then failwith "CreateWindowExW failed"
    ShowWindow(hwnd, 5) |> ignore
    UpdateWindow(hwnd) |> ignore
    let mutable msg = Unchecked.defaultof<Msg>
    for i in 0 .. 159 do
        while PeekMessageW(&msg, 0n, 0u, 0u, 1u) do
            TranslateMessage(&msg) |> ignore
            DispatchMessageW(&msg) |> ignore
        let dc = GetDC(hwnd)
        fillRect dc 30 30 300 130 0x00C04020u
        fillRect dc 320 30 610 130 0x002080D0u
        let x = 30 + (i % 80) * 5
        fillRect dc x 180 (x + 120) 300 0x0030C060u
        drawText dc 40 350 "Hello from F# on .NET."
        drawText dc 40 380 "GDI rectangles drawn via user32 + gdi32 imports."
        ReleaseDC(hwnd, dc) |> ignore
        Thread.Sleep(30)
    GC.KeepAlive(proc)
    0
