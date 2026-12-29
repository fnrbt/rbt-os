/// XInputProvider.fs as a DLL for game.c, which plays the driver and the broker.
module ProviderHost

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = ()

let mutable private state = XInputProvider.create ()

[<UnmanagedCallersOnly(EntryPoint="HostAttach")>]
let hostAttach (device: int) : int =
    let struct (next, player) = XInputProvider.attach device state
    state <- next
    player

[<UnmanagedCallersOnly(EntryPoint="HostDetach")>]
let hostDetach (device: int) : int =
    state <- XInputProvider.detach device state
    0

[<UnmanagedCallersOnly(EntryPoint="HostReport")>]
let hostReport (device: int) (bytes: int64) (length: int) : int =
    state <- XInputProvider.report device length (fun i -> ptrRead8 (bytes + int64 i)) state
    0

[<UnmanagedCallersOnly(EntryPoint="HostGrant")>]
let hostGrant (launch: int) (mask: int) : int =
    state <- XInputProvider.grant launch mask state
    0

[<UnmanagedCallersOnly(EntryPoint="HostRevoke")>]
let hostRevoke (launch: int) : int =
    state <- XInputProvider.revoke launch state
    0

[<UnmanagedCallersOnly(EntryPoint="HostFocus")>]
let hostFocus (launch: int) : int =
    state <- XInputProvider.focus launch state
    0

/// `launch` is the caller's. `frame` holds [index, argument, 0, 0, 0] and then the reply.
[<UnmanagedCallersOnly(EntryPoint="HostRequest")>]
let hostRequest (launch: int) (op: int) (frame: int64) : int =
    let struct (next, reply) = XInputProvider.request launch op (ptrRead32 frame) (ptrRead32 (frame + 4L)) state
    state <- next
    ptrWrite32 frame reply.Result
    ptrWrite32 (frame + 4L) reply.A
    ptrWrite32 (frame + 8L) reply.B
    ptrWrite32 (frame + 12L) reply.C
    ptrWrite32 (frame + 16L) reply.D
    0
