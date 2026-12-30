// Checks every pixel the native probe reads back from a physical GPU against independent arithmetic.
#load "Native.fsx"

open System.IO
open System.Runtime.InteropServices

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GraphicsProbe = delegate of pixels: nativeint -> int64

let width, height, frames = 32, 16, 3
let pixelCount = width * height * frames

/// Matches no expected pixel, so an unwritten one is a mismatch.
let unwritten = 0xCDCDCDCD

let callProbe (pixels: nativeint) (expected: int64) (library: nativeint) =
    let probe =
        Marshal.GetDelegateForFunctionPointer<GraphicsProbe>(NativeLibrary.GetExport(library, "graphics_probe"))
    let status = probe.Invoke pixels
    if status <> expected then failwith $"graphics_probe returned {status}, expected {expected}"

let verify (pixels: nativeint) =
    let mutable interpolated = 0
    for frame in 0 .. frames - 1 do
        let background = if frame = 2 then 0x913CE257u else 0x6A256CCBu
        for y in 0 .. height - 1 do
            for x in 0 .. width - 1 do
                let offset = ((frame * height + y) * width + x) * 4
                let actual = uint32 (Marshal.ReadInt32(pixels, offset))
                let check (name: string) (shift: int) (expected: float) (tolerance: float) =
                    let value = float ((actual >>> shift) &&& 0xFFu)
                    if abs (value - expected) > tolerance then
                        failwithf "frame %d pixel (%d,%d) channel %s: actual %.0f, expected %.3f" frame x y name value expected
                let u = (float x + 0.5) / float width
                let v = (float y + 0.5) / float height
                if frame = 1 && u + v < 1.0 then
                    interpolated <- interpolated + 1
                    check "A" 24 255.0 1.0
                    check "R" 16 (255.0 * (1.0 - u - v)) 1.0
                    check "G" 8 (255.0 * u) 1.0
                    check "B" 0 (255.0 * v) 1.0
                else
                    let exact name shift = check name shift (float ((background >>> shift) &&& 0xFFu)) 0.0
                    exact "A" 24
                    exact "R" 16
                    exact "G" 8
                    exact "B" 0
    printfn "PASS: %d pixels, %d interpolated and %d exact" pixelCount interpolated (pixelCount - interpolated)

/// Uploaded texel, the same texel kept by the depth test, then the color cleared into the texture.
let resourceFrames = [| 0xFF1181CFu; 0xFF1181CFu; 0xFF863409u |]

let checkResources (library: nativeint) =
    let size = 4
    let count = size * size * resourceFrames.Length
    let pixels = Marshal.AllocHGlobal(count * 4)
    try
        for index in 0 .. count - 1 do
            Marshal.WriteInt32(pixels, index * 4, unwritten)
        Marshal.Copy([| 17uy; 129uy; 207uy; 255uy |], 0, pixels, 4)
        let probe =
            Marshal.GetDelegateForFunctionPointer<GraphicsProbe>(NativeLibrary.GetExport(library, "graphics_resources"))
        let status = probe.Invoke pixels
        if status <> 0L then failwith $"graphics_resources failed at step {status}"
        for index in 0 .. count - 1 do
            let frame = index / (size * size)
            let actual = uint32 (Marshal.ReadInt32(pixels, index * 4))
            if actual <> resourceFrames[frame] then
                failwithf "resource frame %d pixel (%d,%d): actual %08X, expected %08X"
                    frame (index % size) (index / size % size) actual resourceFrames[frame]
        printfn "PASS: %d resource pixels exact" count
    finally
        Marshal.FreeHGlobal pixels

let run (path: string) =
    let pixels = Marshal.AllocHGlobal(pixelCount * 4)
    try
        for index in 0 .. pixelCount - 1 do
            Marshal.WriteInt32(pixels, index * 4, unwritten)
        Native.run path (callProbe pixels -1L) (fun library ->
            callProbe pixels 0L library
            verify pixels
            checkResources library)
    finally
        Marshal.FreeHGlobal pixels

let status =
    try
        match fsi.CommandLineArgs with
        | [| _; path |] -> run (Path.GetFullPath path)
        | _ -> failwith "usage: Oracle.fsx PROBE_SO"
        0
    with error ->
        eprintfn "FAIL: %O" error
        1

exit status
