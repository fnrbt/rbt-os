// Run the linked Orbit package on native heaps, through its real control page. No GPU.
//   bash user/apps/pkg_orbit/build.sh SCRATCH/Orbit.rbo SCRATCH/host
//   bash scripts/test_orbit_guest.sh SCRATCH/host SCRATCH/Orbit.rbo SCRATCH/frames
// The launcher runs F# Interactive with the FSharp.Core that the host was built against.
//
// Writes the envelopes copied out of guest-written memory as orbit-GUEST-SERIAL.bin, for
// guests a and b at 960x620; those of other sizes are only checked here. Each guest's files are one Render/1 lane, with serials from 1 without gaps. To draw them:
//   EGL_PLATFORM=surfaceless dotnet fsi --exec scripts/test_orbit.fsx SCRATCH/pictures SCRATCH/frames
// That script lists the view of every frame: keep `guestLanes` there in step with run below.
#r "Asm.dll"
#r "Compiler.dll"
#r "Compiler.Machine.dll"
#r "Compiler.Native.dll"
#r "Compiler.NativeHost.dll"
#r "ManagedRbo.dll"
#load "../../rbt-gpu/src/Render/Portable.fs"
#load "../user/apps/pkg_orbit/OrbitScene.fs"

open System
open System.IO
open System.Runtime.InteropServices
open Js.Runtime.NativeHostLayout
open Js.NativeHostBackend.NativeHeapHost
open ManagedRbo.Image

// F# runs an executable's module initializers from its entry point, so a program that
// references ManagedRbo.dll as a library enters it once. No arguments: usage error.
try ManagedRbo.Test.main [||] |> ignore
with Failure "Use tools/managed-rbo/run.sh" -> ()

let expect what expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" what expected actual
let ensure what condition = if not condition then failwith what

let bundlePath, output =
    match fsi.CommandLineArgs with
    | [| _; bundle; folder |] -> bundle, Directory.CreateDirectory(folder).FullName
    | _ -> failwith "usage: bash scripts/test_orbit_guest.sh HOST-DIRECTORY ORBIT.rbo OUTPUT-DIRECTORY"

let bundle = File.ReadAllBytes bundlePath
ensure "Truncated bundle" (bundle.Length >= 16)
expect "RBP1 magic" appPkgMagic (Rbo.wordAt bundle 0)
let plan =
    match ManagedLink.prepareSingle ManagedRbo.Compile.appPkgEntry bundle 16 (Array.init 3 (fun i -> Rbo.wordAt bundle (4 + i * 4))) with
    | Some plan -> plan
    | None -> failwith "Rejected Orbit bundle"
let image = Image(plan)

let width, height = 960, 620
let capacity = 262144
let guardBytes = 4096
let filler = 0xA5uy
let semispace = 16 * 1024 * 1024 // as PkgAppHost

let space, spaceRepeat, spaceUp = 0x01010039, 0x01020039, 0x01000039
let leftDown, leftUp = 0x03010110, 0x03000110
let focusOut, focusIn = 0x05000000, 0x05000001

/// The view that a guest of some size should show: rotation, yaw, pitch.
let reference (w, h) serial (rotation, yaw, pitch) = OrbitScene.frame serial w h rotation yaw pitch

/// The RND1 envelope must account for every byte.
let checkEnvelope what (bytes: byte[]) =
    let word at = BitConverter.ToInt32(bytes, at)
    ensure (what + ": truncated header") (bytes.Length >= 16)
    expect (what + ": magic") 0x31444E52 (word 0)
    expect (what + ": command magic") 0x53434752 (word (16 + 4 * word 8))
    let grants = Array.init (word 8) (fun i -> word (16 + 4 * i))
    let size = 16 + 4 * grants.Length + word 4 + Array.sum grants
    expect (what + ": length") ((size + 3) / 4 * 4) bytes.Length

type Guest(name: string, saved: bool) =
    let heap = new NativeHeap(semispace, permBytes = plan.Layout.LiteralSize)
    let page = Marshal.AllocHGlobal 4096
    let grant = Marshal.AllocHGlobal(capacity + guardBytes)
    let blank = Array.create (capacity + guardBytes) filler
    let mutable serial = 0
    let mutable size = 0, 0 // At the last successful Init
    let put values = values |> List.iter (fun (offset, value: int) -> Marshal.WriteInt32(page, offset, value))
    let call word =
        let result = image.Run(heap, word)
        expect (name + ": guest exception") 0L (heap.Read NativeHost.EntryThrew)
        result
    let send op = call (ShellWire.pack op (int64 page))
    let memory () =
        let bytes = Array.zeroCreate<byte> blank.Length
        Marshal.Copy(grant, bytes, 0, bytes.Length)
        bytes
    let paint serial w h (address: nativeint) cap =
        Marshal.Copy(blank, 0, grant, blank.Length)
        put [ 12, w; 16, h; 32, cap; 36, -1; 40, serial ]
        Marshal.WriteInt64(page, 24, int64 address)
        let result = send 2
        result, Marshal.ReadInt32(page, 36)
    /// Paint, check that only the reported bytes were written, and return them.
    let envelope serial =
        let result, length = paint serial (fst size) (snd size) grant capacity
        expect (name + ": paint") 1L result
        ensure (sprintf "%s: length %d" name length) (length > 0 && length <= capacity)
        let written = memory ()
        ensure (name + ": wrote past the envelope") (Array.forall ((=) filler) written.[length..])
        written.[.. length - 1]
    let compact () =
        let before = heap.GcCount
        let live = call (CompositWire.request CompositWire.Collect 0 0)
        expect (name + ": collection") (before + 1L) heap.GcCount
        ensure (sprintf "%s: live bytes %d" name live) (live > 0L && live < int64 semispace)
    do
        Marshal.Copy(Array.zeroCreate<byte> 4096, 0, page, 4096)
        image.Initialize heap
        ensure (name + ": missing package entry") (heap.Root 0 <> 0L)
    member _.GcCount = heap.GcCount
    member _.Compact() = compact ()
    /// A successful Init starts a new lane at its size.
    member _.Init(w, h) =
        put [ 0, w; 4, h ]
        let result = send 1
        if result = 1L then
            size <- (w, h)
            serial <- 0
        result
    member _.Face() =
        put [ 0, 0; 4, 1; 8, 0; 12, 1 ]
        send 5
    member _.Tick ms =
        put [ 0, ms ]
        send 7
    member _.Input(scalar, x, y) =
        put [ 0, scalar; 4, x; 8, y; 12, 0; 16, (if scalar = space then 32 else 0) ]
        send 6
    member g.Move(x, y) = g.Input(0x02000000 ||| (y <<< 12) ||| x, x, y)
    /// The next frame of this guest's lane. It must show `view`, and is saved if `saved`.
    member _.Frame view =
        serial <- serial + 1
        let what = sprintf "%s frame %d" name serial
        let bytes = envelope serial
        checkEnvelope what bytes
        ensure (sprintf "%s does not show %A" what view) (bytes = reference size serial view)
        // The grant is outside the heap: a collection must not affect it.
        compact ()
        ensure (what + " changed in a collection") ((memory ()).[.. bytes.Length - 1] = bytes)
        if saved then File.WriteAllBytes(Path.Combine(output, sprintf "orbit-%s-%d.bin" name serial), bytes)
        bytes
    /// Encode the large first frame until the heap has collected by itself twice.
    member _.Churn view =
        let expected = reference size 1 view
        let start = heap.GcCount
        let mutable n = 0
        while heap.GcCount < start + 2L do
            n <- n + 1
            ensure (name + ": allocation did not collect") (n <= 20000)
            ensure (name + ": wrong frame under allocation pressure") (envelope 1 = expected)
        n
    /// A paint that must be refused, without touching the grant.
    member _.Refuse(what, serial, w, h, isNull, cap) =
        let address = if isNull then 0n else grant
        expect (sprintf "%s: %s" name what) (0L, 0) (paint serial w h address cap)
        ensure (sprintf "%s: %s wrote to the grant" name what) (memory () = blank)
    interface IDisposable with
        member _.Dispose() =
            Marshal.FreeHGlobal grant
            Marshal.FreeHGlobal page
            (heap :> IDisposable).Dispose()

/// Sizes just outside each limit, and far outside.
let badSizes =
    [ 239, 180; 240, 179; 961, 620; 960, 621; 0, 0; -760, -504
      Int32.MinValue, 504; 760, Int32.MinValue; Int32.MaxValue, 504; 760, Int32.MaxValue ]

/// Launch sizes below the preferred one, while `sibling` runs at 960x620.
let runFitted (sibling: Guest) =
    use fitted = new Guest("fitted", false)
    use least = new Guest("least", false)
    let fittedSize = 760, 504 // GuestDesktop's fit on an 800x600 desktop
    let leastSize = 240, 180
    let refuseSize (g: Guest) (w, h) = g.Refuse(sprintf "paint at %dx%d" w h, 99, w, h, false, capacity)
    let refuseInits (g: Guest) =
        for size in badSizes do
            expect (sprintf "init at %A" size) 0L (g.Init size)
            refuseSize g size

    for g, size in [ fitted, fittedSize; least, leastSize ] do
        refuseInits g
        refuseSize g size // Still before init
        expect "fitted init" 1L (g.Init size)
    let first = fitted.Frame(0, 0, 0)
    ensure "The size does not affect the first frame" (first <> least.Frame(0, 0, 0))

    // Different views, with the button still held in one guest and the other paused.
    expect "fitted tick" 1L (fitted.Tick 1000)
    expect "fitted press" 0L (fitted.Input(leftDown, 400, 300))
    expect "fitted drag" 1L (fitted.Move(430, 280))
    expect "least tick" 1L (least.Tick 3000)
    expect "least pause" 0L (least.Input(space, 0, 0))
    fitted.Frame(45, 30, -20) |> ignore
    least.Frame(135, 0, 0) |> ignore
    printfn "PASS: guests of 760x504 and 240x180 encode their own first and later frames"

    // Every guest refuses the sizes of the others, and sizes one pixel off.
    for g, others in
        [ fitted, [ leastSize; (width, height); (759, 504); (760, 505); (240, 504); (760, 180) ]
          least, [ fittedSize; (width, height); (241, 180); (240, 181) ]
          sibling, [ fittedSize; leastSize ] ] do
        List.iter (refuseSize g) others
    printfn "PASS: a paint must have the size of its own guest"

    // Rejected Inits keep the size, clock, view, drag and pause.
    refuseInits fitted
    refuseInits least
    fitted.Frame(45, 30, -20) |> ignore
    least.Frame(135, 0, 0) |> ignore
    expect "same time after rejected inits" 0L (fitted.Tick 1000)
    expect "drag goes on after rejected inits" 1L (fitted.Move(440, 280))
    expect "still paused after rejected inits" 0L (least.Tick 4000)
    fitted.Frame(45, 40, -20) |> ignore
    least.Frame(135, 0, 0) |> ignore
    printfn "PASS: rejected inits change nothing"

    // The limits of each axis are independent, and a new Init replaces the size.
    let mutable previous = fittedSize
    for size in [ 240, 620; 960, 180 ] do
        expect (sprintf "init again at %A" size) 1L (fitted.Init size)
        refuseSize fitted previous
        fitted.Frame(0, 0, 0) |> ignore
        expect "tick after init again" 1L (fitted.Tick 1000)
        fitted.Frame(45, 0, 0) |> ignore
        previous <- size
    least.Frame(135, 0, 0) |> ignore
    printfn "PASS: a new init binds paints to its size, and leaves the sibling alone"

let run () =
    use a = new Guest("a", true)
    use b = new Guest("b", true)

    // --- before and during Init -------------------------------------------------
    for g in [ a; b ] do
        expect "typefaces are refused" 0L (g.Face())
        g.Refuse("paint before init", 1, width, height, false, capacity)
        expect "tick before init" 0L (g.Tick 1000)
        expect "input before init" 0L (g.Input(leftDown, 10, 10))
        expect "init at another size" 0L (g.Init(width + 1, height))
        expect "init" 1L (g.Init(width, height))
    let a1 = a.Frame(0, 0, 0)
    let b1 = b.Frame(0, 0, 0)
    ensure "The first frames differ" (a1 = b1)
    printfn "PASS: two heaps encode the same first frame, %d bytes" a1.Length

    // --- animation --------------------------------------------------------------
    expect "tick" 1L (a.Tick 1000)
    let a2 = a.Frame(45, 0, 0)
    let b2 = b.Frame(0, 0, 0)
    ensure "The tick did not change the frame" (a2 <> b2)
    // The angle depends on the clock, not on how often it is reported.
    let redraws = [ for ms in 10 .. 10 .. 1000 -> b.Tick ms ]
    expect "one redraw for each degree" 45L (List.sum redraws)
    b.Frame(45, 0, 0) |> ignore
    expect "same time again" 0L (b.Tick 1000)
    printfn "PASS: the elapsed time alone determines the rotation"

    // --- pause ------------------------------------------------------------------
    expect "pause" 0L (a.Input(space, 0, 0))
    expect "key repeat" 0L (a.Input(spaceRepeat, 0, 0))
    expect "key release" 0L (a.Input(spaceUp, 0, 0))
    expect "paused tick" 0L (a.Tick 2000)
    expect "paused tick" 0L (a.Tick 3000)
    a.Frame(45, 0, 0) |> ignore
    expect "tick of the running sibling" 1L (b.Tick 3000)
    b.Frame(135, 0, 0) |> ignore
    printfn "PASS: pausing one guest does not pause the other"

    // --- camera, while paused ---------------------------------------------------
    expect "move without a button" 0L (a.Move(100, 100))
    expect "press" 0L (a.Input(leftDown, 400, 300))
    expect "move to the same place" 0L (a.Move(400, 300))
    expect "drag" 1L (a.Move(430, 280))
    a.Frame(45, 30, -20) |> ignore
    expect "drag left and far up" 1L (a.Move(380, 180))
    a.Frame(45, 340, -35) |> ignore // 30 - 50 degrees, and the limit of the pitch
    expect "drag beyond the limit" 0L (a.Move(380, 170))
    expect "drag far down" 1L (a.Move(380, 300))
    a.Frame(45, 340, 35) |> ignore
    expect "release" 0L (a.Input(leftUp, 380, 300))
    expect "move after release" 0L (a.Move(500, 200))
    expect "second press" 0L (a.Input(leftDown, 500, 200))
    expect "focus loss" 0L (a.Input(focusOut, 0, 0))
    expect "move after focus loss" 0L (a.Move(600, 250))
    a.Frame(45, 340, 35) |> ignore
    b.Frame(135, 0, 0) |> ignore
    printfn "PASS: dragging turns only its own camera, and ends with release or focus loss"

    // --- resume, still unfocused ------------------------------------------------
    expect "resume" 0L (a.Input(space, 0, 0))
    expect "tick after resuming" 1L (a.Tick 3400)
    a.Frame(63, 340, 35) |> ignore // 1000 + 400 ms: the pause is not made up for
    expect "tick past a whole turn" 1L (a.Tick 11000)
    a.Frame(45, 340, 35) |> ignore // 9000 ms
    expect "focus gain" 0L (a.Input(focusIn, 0, 0))
    printfn "PASS: resuming continues without a jump, also without focus"

    // --- refused grants ---------------------------------------------------------
    a.Refuse("undersized grant", 99, width, height, false, capacity - 1)
    a.Refuse("empty grant", 99, width, height, false, 0)
    a.Refuse("negative capacity", 99, width, height, false, -1)
    a.Refuse("null grant", 99, width, height, true, capacity)
    a.Refuse("other width", 99, width - 1, height, false, capacity)
    a.Refuse("other height", 99, width, height + 1, false, capacity)
    a.Refuse("serial 0", 0, width, height, false, capacity)
    printfn "PASS: refused paints report zero bytes and write none"

    // --- fitted sizes, before the last frames of a and b ------------------------
    runFitted a

    // --- collections during encoding --------------------------------------------
    let n = a.Churn(45, 340, 35)
    a.Frame(45, 340, 35) |> ignore
    b.Frame(135, 0, 0) |> ignore
    printfn "PASS: %d frames under allocation pressure, with collections a=%d b=%d" n a.GcCount b.GcCount

try run ()
finally image.Release()
expect "image released" 0 image.References
printfn "PASS Orbit guest: linked=%d bytes; envelopes in %s" plan.Layout.Size output
