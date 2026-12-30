/// Renders the SDK-linked GLES demo through the RBT POSIX image on the physical GPU and
/// compares its frame with the Mesa reference written earlier by GlesOracle.fs.
/// GlesBuild.sh --compare runs it with Native.fsx and Consumer.fsx loaded: takes
/// $GLESSDK_TMP/compare.so, the frames in $GLESSDK_OUT and the POSIX image $GLESSDK_IMAGE.
module GlesCompare

#nowarn "9"

open System
open System.IO
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

[<Literal>]
let Width = 320
[<Literal>]
let Height = 240
[<Literal>]
let RowBytes = 1280 // RGBA8
[<Literal>]
let FrameBytes = 307200
[<Literal>]
let HeaderBytes = 4096
[<Literal>]
let PageBytes = 311296 // 76 * 4096: state page + frame
[<Literal>]
let Tolerance = 1 // 8-bit levels, for every channel of every pixel

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type OracleFn = delegate of page: int64 * bytes: int64 * complete: int64 -> int64

let require condition message = if not condition then failwith message

/// Starts the environment as Consumer.run does, then binds exactly the image's EGL and GLES.
let startEnvironment (image: string) (posix: nativeint) =
    let table = Consumer.backend.AddrOfPinnedObject()
    // rbt_pal_backend_t: complete before rbt_env_start, never written afterwards.
    Marshal.WriteIntPtr(table, 8, Marshal.GetFunctionPointerForDelegate Consumer.getErrno)
    Marshal.WriteIntPtr(table, 16, Marshal.GetFunctionPointerForDelegate Consumer.currentTls)
    let start = Consumer.import<Consumer.EnvStart> posix "rbt_env_start"
    let status = start.Invoke(table, 0L)
    require (status = 0L) $"rbt_env_start returned {status}"
    let egl = NativeLibrary.Load(Path.Combine(image, "libEGL.so.1"))
    let gles = NativeLibrary.Load(Path.Combine(image, "libGLESv2.so.2"))
    PosixGl.bind posix egl gles

let save (path: string) (frame: nativeptr<byte>) =
    use file = File.Create path
    file.Write(ReadOnlySpan<byte>(NativePtr.toVoidPtr frame, FrameBytes))
    printfn "saved %s" path

/// Streams the reference one row at a time; both frames are bottom-first.
let compare (referencePath: string) (frame: nativeptr<byte>) =
    use reference = File.OpenRead referencePath
    require (reference.Length = int64 FrameBytes) $"{referencePath}: {reference.Length} bytes, expected {FrameBytes}"
    let row: byte[] = Array.zeroCreate RowBytes
    let mutable differing = 0
    let mutable beyond = 0
    let mutable worst = 0
    let mutable first = ""
    for y in 0 .. Height - 1 do
        reference.ReadExactly(row, 0, RowBytes)
        let actual = NativePtr.add frame (y * RowBytes)
        for x in 0 .. Width - 1 do
            let mutable delta = 0
            for at in x * 4 .. x * 4 + 3 do
                let d = abs (int (NativePtr.get actual at) - int row[at])
                if d > 0 then differing <- differing + 1
                if d > Tolerance then beyond <- beyond + 1
                delta <- max delta d
            if delta > 0 && first = "" then
                let rgba (channel: int -> byte) =
                    String.Join(",", [ for i in 0 .. 3 -> string (channel (x * 4 + i)) ])
                first <- $"({x},{y}) rbt=({rgba (NativePtr.get actual)}) mesa=({rgba (Array.get row)})"
            worst <- max worst delta
    printfn "compared %d channels: %d differ, %d beyond tolerance %d, worst delta %d" FrameBytes differing beyond Tolerance worst
    if first <> "" then printfn "first mismatched pixel (bottom-left origin): %s" first
    require (beyond = 0) $"RBT differs from Mesa: {beyond} channels beyond {Tolerance}, worst {worst}, first mismatch {first}"

let render (app: string) (out: string) =
    // Never unloaded; its EGL and GLES dependencies resolve to the providers loaded above.
    let entry = NativeLibrary.GetExport(NativeLibrary.Load app, "rbt_gles_oracle")
    let oracle = Marshal.GetDelegateForFunctionPointer<OracleFn> entry
    let page = NativeMemory.AlignedAlloc(unativeint PageBytes, 4096un)
    try
        let bytes = NativePtr.ofVoidPtr<byte> page
        let status = oracle.Invoke(int64 (NativePtr.toNativeInt bytes), int64 PageBytes, 1L)
        require (status = 0L) $"rbt_gles_oracle returned {status}; see the status codes in Gles3d.fs"
        let frame = NativePtr.add bytes HeaderBytes
        save (Path.Combine(out, "gles_3d_demo.rbt.rgba")) frame // kept even when the comparison fails
        compare (Path.Combine(out, "gles_3d_demo.mesa.rgba")) frame
    finally
        NativeMemory.AlignedFree page

let run (app: string) (out: string) (image: string) =
    for path in [ app; out; image ] do
        require (Path.IsPathFullyQualified path) $"path must be absolute: {path}"
    // Native.run also fails unless the hardware saw both submissions and readbacks.
    Native.run (Path.Combine(image, "librbt_posix.so.1")) ignore (fun posix ->
        Native.withPages posix (fun () ->
            startEnvironment image posix
            render app out))
    printfn "GLES compare PASS"

do
    let status =
        try
            let variable name =
                let value = Environment.GetEnvironmentVariable name
                require (not (String.IsNullOrEmpty value)) $"{name} is not set"
                value
            let app = Path.Combine(variable "GLESSDK_TMP", "compare.so")
            run app (variable "GLESSDK_OUT") (variable "GLESSDK_IMAGE")
            0
        with error ->
            eprintfn "GLES compare FAIL: %O" error
            1
    exit status
