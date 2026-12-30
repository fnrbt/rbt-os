// From user/win/dinput8, on x86-64 Linux:
// rbtc --shared --no-heap --target x86_64-linux -o "$out/dinput8.so" Dinput8.fs
// LD_LIBRARY_PATH="$out:$LD_LIBRARY_PATH" dotnet fsi tests/buttons.fsx
open System
open System.Runtime.InteropServices

[<DllImport("dinput8.so")>]
extern int DinputEnter(int64 device, int64 phase)
[<DllImport("dinput8.so")>]
extern int DinputMessage(int64 device, int64 message, int64 wp, int64 lp, int64 time, int64 sequence)
[<DllImport("dinput8.so")>]
extern int DinputData(int64 device, int64 events, int64 count, int64 peek)

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let exercise mouse size sequence expected =
    // One pinned block: struct Input, eight ring slots, readback and a DWORD count.
    let inputBytes, eventBytes = 328L, 24L
    let bytes = GC.AllocateArray<byte>(int (inputBytes + 16L * eventBytes + 4L), pinned = true)
    let device = int64 (Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0))
    let ring = device + inputBytes
    let events = ring + 8L * eventBytes
    let count = events + 8L * eventBytes
    // struct Input in dinput8.c
    Marshal.WriteInt64(nativeint device, 8, mouse)
    Marshal.WriteInt64(nativeint device, 16, size)
    Marshal.WriteInt64(nativeint device, 24, 8L)
    Marshal.WriteInt64(nativeint device, 32, ring)
    let unacquired, acquired = 0L, 1L
    let enter phase = check "enter" 0 (DinputEnter(device,phase))
    enter acquired
    sequence |> List.iteri (fun i (message,wp,lp) ->
        if i = 1 then
            // Unacquire and focus loss both take this path. Keep the down unread.
            enter unacquired
            enter acquired
        DinputMessage(device,message,wp,lp,int64 i,int64 i) |> ignore)
    Marshal.WriteInt32(nativeint count, 8)
    check "read" 0 (DinputData(device,events,count,0L))
    let actual =
        [ for i in 0 .. Marshal.ReadInt32(nativeint count) - 1 do
            let at = nativeint (events + int64 i * eventBytes)
            yield Marshal.ReadInt32(at), Marshal.ReadInt32(at,4), Marshal.ReadInt32(at,12) ]
    GC.KeepAlive bytes
    check "offset, value, sequence" expected actual

// Wine 9 DirectInput8 delivers every button message, even with a matching immediate image.
let down, up = (0x201L,0L,0L), (0x202L,0L,0L)
exercise 1L 20L [down;up;down;down;up;up]
    [12,128,0; 12,0,1; 12,128,2; 12,128,3; 12,0,4; 12,0,5]
let x2Down, x2Up = (0x20BL,0x20000L,0L), (0x20CL,0x20000L,0L)
exercise 1L 20L [x2Down;x2Up] [16,128,0; 16,0,1]
exercise 1L 16L [x2Down;x2Up] []
// The same change must not turn key autorepeat into extra buffered presses.
let keyDown, keyUp = (0x100L,65L,0x1E0001L), (0x101L,65L,0x1E0001L)
exercise 0L 256L [keyDown;keyDown;keyDown;keyUp;keyUp] [30,128,0; 30,128,1; 30,0,3]
printfn "PASS: buffered button releases, repeated buttons and key autorepeat"
