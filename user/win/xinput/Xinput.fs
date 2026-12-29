/// The XInput API over the requests that XInputProvider.fs answers, without a heap.
///
/// xinput.c has the exports and supplies `frame`: five DWORDs for a request and then its reply.
/// Nothing is kept here, so there is no state to go stale. Output is only written on success.
module Xinput

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = ()

/// ../resources/transport.S. Returns the length of the reply, or a negative number if denied.
[<CompilerIntrinsic("win64:RbtResourceCall")>]
let resourceCall (service: int64) (op: int64) (buffer: int64) (length: int64) : int64 = failwith "intrinsic"

/// The launch's controllers
[<Literal>]
let Service = 1L
[<Literal>]
let FrameBytes = 20L

[<Literal>]
let NotSupported = 50
[<Literal>]
let BadArguments = 160
[<Literal>]
let NotConnected = 1167
[<Literal>]
let Empty = 4306
[<Literal>]
let AnyPlayer = 255L

/// Send [index, argument, 0, 0, 0] and return the result in [result, A, B, C, D]. Without a full
/// reply, or with one that makes no sense, there is no controller.
let ask (op: int64) (index: int64) (argument: int64) (frame: int64) : int =
    ptrWrite32 frame (int index)
    ptrWrite32 (frame + 4L) (int argument)
    ptrWrite32 (frame + 8L) 0
    ptrWrite32 (frame + 12L) 0
    ptrWrite32 (frame + 16L) 0
    // A denied request leaves the frame as it was, so index 0 must not pass for success.
    if resourceCall Service op frame FrameBytes <> FrameBytes then NotConnected
    else
        let result = ptrRead32 frame
        if result = 0 || result = NotSupported || result = BadArguments || (result = Empty && op = 4L) then result
        else NotConnected

let give (out: int64) (frame: int64) (words: int64) : unit =
    let mutable i = 0L
    while i < words do
        ptrWrite32 (out + i * 4L) (ptrRead32 (frame + 4L + i * 4L))
        i <- i + 1L

[<UnmanagedCallersOnly(EntryPoint="XinputState")>]
let state (index: int64) (out: int64) (frame: int64) : int =
    if index >= 4L || out = 0L then BadArguments
    else
        let result = ask 1L index 0L frame
        if result = 0 then give out frame 4L
        result

[<UnmanagedCallersOnly(EntryPoint="XinputCapabilities")>]
let capabilities (index: int64) (flags: int64) (out: int64) (frame: int64) : int =
    if index >= 4L || flags > 1L || out = 0L then BadArguments
    else
        let result = ask 2L index flags frame
        if result = 0 then
            give out frame 4L
            ptrWrite32 (out + 16L) 0 // Vibration: no motors
        result

/// `speeds` are the two motor speeds, for a provider that has an output path one day.
[<UnmanagedCallersOnly(EntryPoint="XinputVibrate")>]
let vibrate (index: int64) (speeds: int64) (frame: int64) : int =
    if index >= 4L || speeds = 0L then BadArguments
    else ask 3L index (int64 (ptrRead32 speeds)) frame

[<UnmanagedCallersOnly(EntryPoint="XinputKeystroke")>]
let keystroke (index: int64) (out: int64) (frame: int64) : int =
    if (index >= 4L && index <> AnyPlayer) || out = 0L then BadArguments
    else
        let result = ask 4L index 0L frame
        if result = 0 then give out frame 2L
        result

/// The provider applies this at once. XInputEnable cannot report whether it did.
[<UnmanagedCallersOnly(EntryPoint="XinputEnable")>]
let enable (enabled: int64) (frame: int64) : int = ask 5L 0L enabled frame
