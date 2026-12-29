/// The whole KERNEL32 projection of the Vertices sample. It is a separate DLL, private to that
/// image: no other profile links or loads it.
module Kernel32

/// NULL names the calling process's executable, which build-client.sh links at 0x8000000000 with
/// /fixed and pe.py maps there. There is no module list, so every other name is unknown and yields
/// NULL. This DLL has no GetLastError to report a reason through.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="GetModuleHandleW")>]
let getModuleHandle (name: int64) : int64 =
    if name = 0L then 0x8000000000L else 0L
