module Win

// Drain pending window messages (kept in its own function to avoid nested loops).
let pump (msgPtr: int) : unit =
    let mutable go = true
    while go do
        let got = win32Call5 W32_PeekMessageA msgPtr 0 0 0 1
        if got = 0 then go <- false
        else
            let _ = win32Call1 W32_TranslateMessage msgPtr
            let _ = win32Call1 W32_DispatchMessageA msgPtr
            ()

let fillRect (hdc: int) (l: int) (t: int) (r: int) (b: int) (color: int) : unit =
    let sc = win32Scratch ()
    ptrWrite32 (sc + 128) l
    ptrWrite32 (sc + 132) t
    ptrWrite32 (sc + 136) r
    ptrWrite32 (sc + 140) b
    let br = win32Call1 W32_CreateSolidBrush color
    let _ = win32Call3 W32_FillRect hdc (sc + 128) br
    let _ = win32Call1 W32_DeleteObject br
    ()

let drawText (hdc: int) (x: int) (y: int) (s: string) : unit =
    let _ = win32Call2 W32_SetBkMode hdc 1
    let _ = win32Call2 W32_SetTextColor hdc 0x00F0F0F0
    let _ = win32Call5 W32_TextOutA hdc x y (strData s) (String.length s)
    ()

let sc = win32Scratch ()
let hInst = win32Call1 W32_GetModuleHandleA 0

// WNDCLASSA at scratch+0
let bg = win32Call1 W32_CreateSolidBrush 0x00201810
ptrWrite32 (sc + 0) 0
ptrWrite32 (sc + 4) (win32IatPtr W32_DefWindowProcA)
ptrWrite32 (sc + 8) 0
ptrWrite32 (sc + 12) 0
ptrWrite32 (sc + 16) hInst
ptrWrite32 (sc + 20) 0
ptrWrite32 (sc + 24) 0
ptrWrite32 (sc + 28) bg
ptrWrite32 (sc + 32) 0
ptrWrite32 (sc + 36) (strData "fscwin")
let _ = win32Call1 W32_RegisterClassA sc

let style = 0x10CF0000   // WS_OVERLAPPEDWINDOW | WS_VISIBLE
let hwnd = win32Call12 W32_CreateWindowExA 0 (strData "fscwin") (strData "fsc-compiled x86 window") style 140 120 660 480 0 0 hInst 0
let _ = win32Call2 W32_ShowWindow hwnd 5
let _ = win32Call1 W32_UpdateWindow hwnd

let mutable i = 0
while i < 160 do
    pump (sc + 64)
    let hdc = win32Call1 W32_GetDC hwnd
    fillRect hdc 30 30 300 130 0x00C04020
    fillRect hdc 320 30 610 130 0x002080D0
    let x = 30 + (i % 80) * 5
    fillRect hdc x 180 (x + 120) 300 0x0030C060
    drawText hdc 40 350 "Hello from F# compiled straight to a 32-bit PE."
    drawText hdc 40 380 "GDI rectangles drawn via user32 + gdi32 imports."
    let _ = win32Call2 W32_ReleaseDC hwnd hdc
    let _ = win32Sleep 30
    i <- i + 1
