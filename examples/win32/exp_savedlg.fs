/// Probe: call GetSaveFileNameA from a button and report. Alphabet:
///   C = button clicked, before the call
///   1 = GetSaveFileNameA returned nonzero (a path), 0 = returned zero
[<AutoOpen>]
module ExpSaveDlg

let mem = win32Call4 W32_VirtualAlloc 0 65536 0x3000 4

let _ = createUIWindow "Save Dialog Probe" 300 120 (rgb 240 240 240)

let _ = addButton "Save As..." 20 20 100 28 (fun _ ->
    win32Putc 67; win32Putc 10            // 'C'
    let ofn = mem + 512
    let path = mem + 640
    let filt = mem + 928
    // "Data\0*.dat\0\0"
    ptrWrite8 filt 68; ptrWrite8 (filt+1) 97; ptrWrite8 (filt+2) 116; ptrWrite8 (filt+3) 97
    ptrWrite8 (filt+4) 0
    ptrWrite8 (filt+5) 42; ptrWrite8 (filt+6) 46; ptrWrite8 (filt+7) 100; ptrWrite8 (filt+8) 97; ptrWrite8 (filt+9) 116
    ptrWrite8 (filt+10) 0; ptrWrite8 (filt+11) 0
    ptrWrite8 path 0
    let mutable z = 0
    while z < 88 do ptrWrite8 (ofn + z) 0; z <- z + 1
    ptrWrite32 ofn 88
    ptrWrite32 (ofn + 4) (app.hwnd)
    ptrWrite32 (ofn + 12) filt
    ptrWrite32 (ofn + 24) path
    ptrWrite32 (ofn + 28) 260
    ptrWrite32 (ofn + 48) 0x80002    // OFN_EXPLORER | OFN_OVERWRITEPROMPT
    let r = win32Call1 W32_GetSaveFileNameA ofn
    win32Putc (if r <> 0 then 49 else 48)
    win32Putc 10)

runUI ()
