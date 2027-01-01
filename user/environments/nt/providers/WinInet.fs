/// Pure-F# minimal WinINet provider for CrySystem.dll's two offline-safe imports
/// (InternetSetStatusCallback, InternetCloseHandle). Zero C code, zero heap.
module WinInet

open System.Runtime.InteropServices

[<UnmanagedCallersOnly(EntryPoint="RbtWinInetSetStatusCallback")>]
let setStatusCallback (_hInternet: int64) (_lpfnInternetCallback: int64) : int64 = 0L

[<UnmanagedCallersOnly(EntryPoint="RbtWinInetCloseHandle")>]
let closeHandle (_hInternet: int64) : int = 0
