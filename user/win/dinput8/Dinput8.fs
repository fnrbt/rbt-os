/// Keyboard and relative mouse state for dinput8.dll, without a heap.
///
/// dinput8.c owns all storage and every system call, and serializes calls for one device. The
/// literals below are the byte offsets of its struct Input, which it checks. Every C argument
/// arrives as int64: pointers and signed values as such, UINT and DWORD zero-extended.
module Dinput8

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = ()

// --- struct Input ------------------------------------------------------------

/// Unacquired, Acquired or Lost
[<Literal>]
let Phase = 0L
/// Nonzero for a mouse, zero for a keyboard
[<Literal>]
let Mouse = 8L
/// Bytes of the application's data format, or 0 before SetDataFormat
[<Literal>]
let Size = 16L
/// Entries in the event ring, which holds one event fewer; 0 is unbuffered
[<Literal>]
let Capacity = 24L
[<Literal>]
let Events = 32L
// The queue, Head to Overflow, can outlive an acquisition. The image cannot.
[<Literal>]
let Head = 40L
[<Literal>]
let Count = 48L
/// Events were dropped since the last read that consumed any.
[<Literal>]
let Overflow = 56L
/// What GetDeviceState returns: DIMOUSESTATE2 or 256 keys
[<Literal>]
let Image = 64L
[<Literal>]
let ImageEnd = 320L
/// The application's 64-bit value for each object, indexed by offset, or 0 while all are -1
[<Literal>]
let AppData = 320L

[<Literal>]
let Unacquired = 0L
[<Literal>]
let Acquired = 1L
[<Literal>]
let Lost = 2L

/// DIDEVICEOBJECTDATA
[<Literal>]
let EventBytes = 24L
/// Offsets in DIMOUSESTATE2
[<Literal>]
let Wheel = 8L
[<Literal>]
let Buttons = 12L

[<Literal>]
let Ok = 0
[<Literal>]
let BufferOverflow = 1
[<Literal>]
let InvalidParam = 0x80070057
[<Literal>]
let InputLost = 0x8007001E
[<Literal>]
let NotAcquired = 0x8007000C
[<Literal>]
let NotBuffered = 0x80040207

// --- memory ------------------------------------------------------------------

let get (s: int64) (field: int64) : int64 = ptrRead64 (s + field)
let put (s: int64) (field: int64) (value: int64) : unit = ptrWrite64 (s + field) value
let read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let write32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)
let signed16 (value: int64) : int64 = (value <<< 48) >>> 48
let signed32 (value: int64) : int64 = (value <<< 32) >>> 32

let copy (dst: int64) (src: int64) (size: int64) : unit =
    let mutable i = 0L
    while i < size do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1L

// --- acquisition -------------------------------------------------------------

/// Drop all queued events and any overflow.
let flush (s: int64) : unit =
    put s Head 0L
    put s Count 0L
    put s Overflow 0L

/// Start or end an acquisition. The immediate state never survives this. Unread events do, for
/// the next acquisition to read, unless the device is Lost.
let enter (s: int64) (phase: int64) : unit =
    let mutable i = Image
    while i < ImageEnd do
        put s i 0L
        i <- i + 8L
    if phase = Lost then flush s
    put s Phase phase

/// The format, buffer or window changed, so queued events no longer apply.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputFlush")>]
let flushEvents (s: int64) : int =
    flush s
    Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputEnter")>]
let enterPhase (s: int64) (phase: int64) : int =
    enter s phase
    Ok

/// A loss is reported once; after that the device is simply not acquired.
let status (s: int64) : int =
    let phase = get s Phase
    if phase = Acquired then Ok
    elif phase = Lost then
        put s Phase Unacquired
        InputLost
    else NotAcquired

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputStatus")>]
let currentStatus (s: int64) : int = status s

// --- transitions -------------------------------------------------------------

/// Queue a DIDEVICEOBJECTDATA. A full buffer keeps its older events and drops this one. As in
/// Microsoft's, one entry stays unused, so a buffer of one entry only ever overflows.
let push (s: int64) (offset: int64) (value: int64) (time: int64) (sequence: int64) : unit =
    let capacity = get s Capacity
    let count = get s Count
    if capacity > 0L && count + 1L >= capacity then put s Overflow 1L
    elif capacity > 0L then
        let appData = get s AppData
        let next = get s Head + count
        let event = get s Events + (if next >= capacity then next - capacity else next) * EventBytes
        write32 event offset
        write32 (event + 4L) value
        write32 (event + 8L) time
        write32 (event + 12L) sequence
        ptrWrite64 (event + 16L) (if appData = 0L then -1L else ptrRead64 (appData + offset * 8L))
        put s Count (count + 1L)

/// Only keyboards suppress repeats. Every mouse button message is an event: after
/// reacquiring, an up can match the cleared image but complete a buffered down.
let press (s: int64) (offset: int64) (down: bool) (time: int64) (sequence: int64) : bool =
    let value = if down then 0x80 else 0
    if offset >= get s Size || (get s Mouse = 0L && ptrRead8 (s + Image + offset) = value) then false
    else
        ptrWrite8 (s + Image + offset) value
        push s offset (int64 value) time sequence
        true

/// Add to a relative axis, which saturates if the application never reads it.
let accumulate (s: int64) (offset: int64) (delta: int64) (time: int64) (sequence: int64) : bool =
    if delta = 0L then false
    else
        let axis = s + Image + offset
        let sum = signed32 (read32 axis) + delta
        write32 axis (if sum > 0x7FFFFFFFL then 0x7FFFFFFFL elif sum < -0x80000000L then -0x80000000L else sum)
        push s offset delta time sequence
        true

/// The DIK code of a key message, or 0 to ignore it.
let keyCode (key: int64) (lParam: int64) : int64 =
    let scan = (lParam >>> 16) &&& 0xFFL
    let extended = (lParam &&& 0x1000000L) <> 0L
    // Pause and Num Lock share scan code 0x45, and systems disagree on Pause's scan code and on
    // which of them is extended, so go by virtual key.
    if key = 0x13L then 0xC5L
    elif key = 0x90L then 0x45L
    elif scan = 0L || scan >= 0x80L then 0L
    // Alt+Print Screen has a scan code of its own.
    elif scan = 0x54L then 0xB7L
    // Right Shift is not an extended key, although some systems mark it so.
    elif scan = 0x36L then 0x36L
    elif extended then scan ||| 0x80L
    else scan

let keyMessage (s: int64) (message: int64) (wParam: int64) (lParam: int64) (time: int64) (sequence: int64) : bool =
    // WM_KEYDOWN, WM_KEYUP, WM_SYSKEYDOWN, WM_SYSKEYUP
    let down = message = 0x100L || message = 0x104L
    if not down && message <> 0x101L && message <> 0x105L then false
    else
        let code = keyCode wParam lParam
        code <> 0L && press s code down time sequence

/// Add raw device motion, signed and in the device's own units. Returns whether there was any.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputMotion")>]
let mouseMotion (s: int64) (dx: int64) (dy: int64) (time: int64) (sequence: int64) : int =
    if get s Phase <> Acquired || get s Mouse = 0L then 0
    else
        let movedX = accumulate s 0L dx time sequence
        let movedY = accumulate s 4L dy time sequence
        if movedX || movedY then 1 else 0

/// Buttons and wheel. WM_MOUSEMOVE is ignored: a cursor position is not device motion.
let mouseMessage (s: int64) (message: int64) (wParam: int64) (time: int64) (sequence: int64) : bool =
    let high = wParam >>> 16
    if message >= 0x201L && message <= 0x209L then
        // Down, up and double click for the left, right and middle buttons
        let index = message - 0x201L
        let button = if index < 3L then 0L elif index < 6L then 1L else 2L
        press s (Buttons + button) (index - button * 3L <> 1L) time sequence
    elif message = 0x20AL then accumulate s Wheel (signed16 high) time sequence
    elif message >= 0x20BL && message <= 0x20DL then
        // XBUTTON1 or XBUTTON2
        let button = high &&& 0xFFFFL
        (button = 1L || button = 2L) && press s (Buttons + 2L + button) (message <> 0x20CL) time sequence
    else false

/// Apply a message that the device's window received. Returns whether it produced an event.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputMessage")>]
let inputMessage (s: int64) (message: int64) (wParam: int64) (lParam: int64) (time: int64) (sequence: int64) : int =
    let changed =
        if get s Phase <> Acquired then false
        elif get s Mouse <> 0L then mouseMessage s message wParam time sequence
        else keyMessage s message wParam lParam time sequence
    if changed then 1 else 0

// --- reads -------------------------------------------------------------------

/// GetDeviceState. Reading resets the relative axes, but not the buttons.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputState")>]
let deviceState (s: int64) (size: int64) (out: int64) : int =
    if out = 0L || size = 0L || size <> get s Size then InvalidParam
    else
        let result = status s
        if result = Ok then
            copy out (s + Image) size
            if get s Mouse <> 0L then
                write32 (s + Image) 0L
                write32 (s + Image + 4L) 0L
                write32 (s + Image + Wheel) 0L
        result

/// GetDeviceData. `inOut` holds the room in `out`, then the number of events. Without `out` the
/// events are only counted, and still consumed unless this is a peek. Being unbuffered is
/// reported even if the device is not acquired, and leaves a loss to be reported later.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="DinputData")>]
let deviceData (s: int64) (out: int64) (inOut: int64) (peek: int64) : int =
    let capacity = get s Capacity
    if capacity = 0L then NotBuffered
    else
        let result = status s
        if result <> Ok then result
        else
            let count = get s Count
            let room = read32 inOut
            let n = if room < count then room else count
            let mutable at = get s Head
            let mutable i = 0L
            while i < n do
                if out <> 0L then copy (out + i * EventBytes) (get s Events + at * EventBytes) EventBytes
                at <- if at + 1L = capacity then 0L else at + 1L
                i <- i + 1L
            write32 inOut n
            let overflow = get s Overflow
            if peek = 0L then
                put s Head at
                put s Count (count - n)
                put s Overflow 0L
            if overflow <> 0L then BufferOverflow else Ok
