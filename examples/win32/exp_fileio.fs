/// Experiment 10 — file I/O + INI roundtrip, headless (console only, no GUI).
/// Calls the kernel32/comdlg imports directly so it depends on nothing but
/// the prelude. Alphabet: W=wrote, R<n>=read n bytes, M=match/X=mismatch,
/// I=ini value matched. Expected: "W R16 M I".
[<AutoOpen>]
module ExpFileIO

let mem = win32Call4 W32_VirtualAlloc 0 65536 0x3000 4
let src = mem
let dst = mem + 1024
let outp = mem + 4096

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

let fileWrite (path: int) (buf: int) (n: int) : bool =
    let h = win32Call7 W32_CreateFileA path 0x40000000 0 0 2 0x80 0
    if h = -1 then false
    else
        let ok = win32Call5 W32_WriteFile h buf n outp 0
        let _ = win32Call1 W32_CloseHandle h
        ok <> 0

let fileRead (path: int) (buf: int) (maxn: int) : int =
    let h = win32Call7 W32_CreateFileA path 0x80000000 1 0 3 0x80 0
    if h = -1 then -1
    else
        let _ = win32Call5 W32_ReadFile h buf maxn outp 0
        let _ = win32Call1 W32_CloseHandle h
        ptrRead32 outp

let path = strData ".\\fsctest.dat"

let _ =
    let mutable i = 0
    while i < 16 do
        ptrWrite8 (src + i) (65 + i)
        i <- i + 1
    if fileWrite path src 16 then win32Putc 87 else win32Putc 120
    win32Putc 32
    let n = fileRead path dst 1024
    win32Putc 82; putN n; win32Putc 32
    let mutable ok = (n = 16)
    let mutable j = 0
    while j < 16 do
        if ptrRead8 (dst + j) <> ptrRead8 (src + j) then ok <- false
        j <- j + 1
    win32Putc (if ok then 77 else 88)
    win32Putc 32
    let _ = win32Call4 W32_WritePrivateProfileStringA (strData "sec") (strData "key") (strData "hello") (strData ".\\fsctest.ini")
    let vlen = win32Call6 W32_GetPrivateProfileStringA (strData "sec") (strData "key") (strData "") (mem + 2048) 64 (strData ".\\fsctest.ini")
    let mutable im = (vlen = 5)
    if ptrRead8 (mem + 2048) <> 104 then im <- false
    win32Putc (if im then 73 else 120)
    win32Putc 10
