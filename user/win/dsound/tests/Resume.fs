/// Win64 SDK consumer. Run the same PE first with Wine 9's builtin dsound.dll and then
/// with the built DLL (native-only override) over the same isolated null playback device.
/// rbtc --shared --no-heap --target x86_64-windows --emit-obj -o resume.obj Resume.fs
/// x86_64-w64-mingw32-gcc resume.obj -o resume.exe -ldsound -luser32
module Resume

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) = inherit System.Attribute()

[<CompilerIntrinsic("ptr_read64")>]
let read64 (at: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let read32 (at: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let write64 (at: int64) (value: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let write32 (at: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("call_raw4")>]
let invoke (fn: int64) (self: int64) (a: int64) (b: int64) (c: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:DirectSoundCreate8")>]
let create (guid: int64) (device: int64) (outer: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:GetDesktopWindow")>]
let desktop () : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:LocalAlloc")>]
let alloc (flags: int64) (bytes: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:LocalFree")>]
let free (memory: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:CreateEventW")>]
let event (security: int64) (manual: int64) (initial: int64) (name: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:WaitForSingleObject")>]
let wait (handle: int64) (ms: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:CloseHandle")>]
let close (handle: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:ExitProcess")>]
let exit (code: int64) : unit = failwith "intrinsic"

let check code condition = if not condition then exit code

// Vtable offsets from the Win64 SDK's dsound.h. All arguments are integers or pointers.
let call self slot a b c =
    let hr = invoke (read64 (read64 self + slot)) self a b c
    check (100L + slot) (int hr = 0)

let release self = invoke (read64 (read64 self + 16L)) self 0L 0L 0L |> ignore
let play buffer looping = call buffer 96L 0L 0L looping
let stop buffer = call buffer 144L 0L 0L 0L
let status buffer scratch =
    call buffer 72L scratch 0L 0L
    read32 scratch &&& 5 // DSBSTATUS_PLAYING | DSBSTATUS_LOOPING
let parked buffer scratch =
    call buffer 32L scratch (scratch + 4L) 0L
    check 2L (read32 scratch = read32 (scratch + 4L))
    read32 scratch
let mark at offset handle =
    write32 at offset
    write64 (at + 8L) handle

[<UnmanagedCallersOnly(EntryPoint = "main")>]
let run () : int =
    let scratch = alloc 64L 144L // LPTR: zero-initialized
    check 1L (scratch <> 0L && int (create 0L scratch 0L) = 0)
    let device = read64 scratch
    call device 48L (desktop ()) 1L 0L // DSSCL_NORMAL
    let format = scratch + 8L
    write32 format 0x20001 // WAVE_FORMAT_PCM, stereo
    write32 (format + 4L) 48000
    write32 (format + 8L) 192000
    write32 (format + 12L) 0x100004 // block align 4, 16 bits
    let desc = scratch + 32L
    write32 desc 40
    write32 (desc + 4L) 0x18188 // software, volume, notify, global focus, current position 2
    write32 (desc + 8L) 192000
    write64 (desc + 16L) format
    call device 24L desc scratch 0L // CreateSoundBuffer
    let original = read64 scratch
    call original 120L -10000L 0L 0L // mute before duplicating
    call device 40L original scratch 0L // DuplicateSoundBuffer
    let copy = read64 scratch
    let iid = scratch + 8L // IID_IDirectSoundNotify
    write64 iid 0x11d089cdb0210783L
    write64 (iid + 8L) 0x16cd25c9a00008afL
    call copy 0L iid scratch 0L
    let notify = read64 scratch
    let before = event 0L 0L 0L 0L
    let here = event 0L 0L 0L 0L
    let after = event 0L 0L 0L 0L
    let stopped = event 0L 0L 0L 0L
    check 3L (before <> 0L && here <> 0L && after <> 0L && stopped <> 0L)
    let marks = scratch + 80L
    mark marks 19200 here
    mark (marks + 16L) -1 stopped // DSBPN_OFFSETSTOP
    call notify 24L 2L marks 0L
    play original 1L
    play copy 1L
    check 4L (int (wait here 5000L) = 0)
    stop copy
    check 5L (int (wait stopped 5000L) = 0 && status copy scratch = 0)
    let pos = parked copy scratch
    check 6L (pos >= 19200 && pos < 192000 && status original scratch = 5)

    // A newly installed marker at the stopped play cursor must fire on resumption.
    // The one-shot cannot wrap to trigger it later. Neither seek nor rewind the copy.
    mark marks (pos - 1) before
    mark (marks + 16L) pos here
    mark (marks + 32L) (pos + 1) after
    mark (marks + 48L) -1 stopped
    call notify 24L 4L marks 0L
    check 7L (int (wait here 0L) = 258 && parked copy scratch = pos)
    play copy 0L
    check 8L (int (wait stopped 5000L) = 0 && status copy scratch = 0)
    check 9L (int (wait before 0L) = 258)
    check 10L (int (wait after 0L) = 0)
    check 11L (int (wait here 0L) = 0)
    check 12L (parked copy scratch = 0 && status original scratch = 5)
    stop original
    check 13L (int (wait stopped 0L) = 258)
    release notify
    release copy
    release original
    release device
    close stopped |> ignore
    close after |> ignore
    close here |> ignore
    close before |> ignore
    free scratch |> ignore
    0
