/// Canonical unified COM DllGetClassObject / DllCanUnloadNow dispatcher for
/// the single shared-.text `rbt_nt.dll` across `windowscodecs.dll`, `rbt_shell32.dll`,
/// and `mmdevapi.dll`. Zero C code.
module Rbt.Nt.ComDispatch

open System.Runtime.InteropServices
open Rbt.Nt.NativeMem
open Rbt.Nt.PowerboxShell
open Rbt.Nt.Wasapi

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DllGetClassObject")>]
let exportCanonicalDllGetClassObject (rclsid: int64) (riid: int64) (ppv: int64) : int =
    let hr = dispatchWicShellClassObject rclsid riid ppv
    if hr = CLASS_E_CLASSNOTAVAILABLE then
        mmdevapiDllGetClassObject rclsid riid ppv
    else
        hr

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DllCanUnloadNow")>]
let exportCanonicalDllCanUnloadNow () : int =
    if mmdevapiDllCanUnloadNow () = 0 && liveShellComCount () = 0 then
        0 // S_OK
    else
        1 // S_FALSE
