module Mb

open System
open System.Runtime.InteropServices

[<DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")>]
extern int MessageBox(nativeint hwnd, string text, string caption, uint32 kind)

[<STAThread; EntryPoint>]
let main _ =
    MessageBox(0n, "Hello from a .NET F# Windows executable!", "F# -> Win32", 0u) |> ignore
    0
