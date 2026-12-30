/// Runs the native F# port of gles_3d_demo.c on the host's real Mesa EGL/GLESv2.
/// GlesBuild.sh runs it: loads $GLESSDK_TMP/oracle.so, writes the frames to $GLESSDK_OUT.
module GlesOracle

#nowarn "9"

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open Microsoft.FSharp.NativeInterop

[<Literal>]
let Width = 320
[<Literal>]
let Height = 240
[<Literal>]
let FrameBytes = 307200
[<Literal>]
let HeaderBytes = 4096
[<Literal>]
let PageBytes = 311296 // 76 * 4096: header page + RGBA8 frame
[<Literal>]
let Tolerance = 4
[<Literal>]
let MinCoverage = 3840 // 5% of the frame

[<DllImport("libEGL.so.1")>]
extern nativeint eglGetDisplay(nativeint nativeDisplay)
[<DllImport("libEGL.so.1")>]
extern uint32 eglInitialize(nativeint display, nativeint major, nativeint minor)
[<DllImport("libEGL.so.1")>]
extern nativeint eglQueryString(nativeint display, int name)
[<DllImport("libEGL.so.1")>]
extern uint32 eglTerminate(nativeint display)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type OracleFn = delegate of page: int64 * bytes: int64 * complete: int64 -> int64

let require condition message = if not condition then failwith message

let verifyMesa () =
    let display = eglGetDisplay 0n
    require (display <> 0n) "eglGetDisplay returned EGL_NO_DISPLAY"
    require (eglInitialize(display, 0n, 0n) <> 0u) "eglInitialize failed"
    let query name =
        match Marshal.PtrToStringUTF8(eglQueryString(display, name)) with
        | null -> ""
        | text -> text
    let vendor, version = query 0x3053, query 0x3054
    require (eglTerminate display <> 0u) "eglTerminate failed"
    require (vendor.Contains("Mesa", StringComparison.Ordinal)) $"EGL_VENDOR is not Mesa: '{vendor}'"
    printfn "EGL vendor=%s version=%s" vendor version

let withPage (action: nativeptr<byte> -> unit) =
    let page = NativeMemory.AlignedAlloc(unativeint PageBytes, 4096un)
    try
        // Neither clear, black, orange nor azure: unwritten pixels cannot pass.
        NativeMemory.Fill(page, unativeint PageBytes, 0xA5uy)
        action (NativePtr.ofVoidPtr<byte> page)
    finally
        NativeMemory.AlignedFree page

let render (oracle: OracleFn) label complete expected (page: nativeptr<byte>) =
    let status = oracle.Invoke(int64 (NativePtr.toNativeInt page), int64 PageBytes, complete)
    require (status = expected) $"{label}: native status {status}, expected {expected}"
    NativePtr.add page HeaderBytes

let channel (frame: nativeptr<byte>) pixel index = int (NativePtr.get frame (pixel * 4 + index))

let matches frame pixel (struct (r, g, b)) =
    abs (channel frame pixel 0 - r) <= Tolerance
    && abs (channel frame pixel 1 - g) <= Tolerance
    && abs (channel frame pixel 2 - b) <= Tolerance
    && channel frame pixel 3 = 255

let describe frame pixel =
    let c = channel frame pixel
    $"({pixel % Width},{pixel / Width}) rgba=({c 0},{c 1},{c 2},{c 3})"

let clear = struct (20, 31, 56)
let black = struct (0, 0, 0)
let orange = struct (255, 128, 0)
let azure = struct (0, 128, 255)

let probe label frame nearColor farColor =
    let check name x y color =
        let pixel = y * Width + x
        require (matches frame pixel color) $"{label}: {name} probe {describe frame pixel}, expected {color}"
    check "clear" 10 10 clear
    check "center" 160 120 nearColor
    check "near" 100 70 nearColor
    check "far" 80 190 farColor

/// The mag-only frame supplies the silhouette; no geometry is recomputed here.
let compare negative positive =
    let mutable background = 0
    let mutable near = 0
    let mutable far = 0
    for pixel in 0 .. Width * Height - 1 do
        if matches negative pixel clear then
            for index in 0 .. 3 do
                if channel negative pixel index <> channel positive pixel index then
                    failwith $"clear pixel changed: mag-only {describe negative pixel}, mesa {describe positive pixel}"
            background <- background + 1
        elif matches negative pixel black then
            if matches positive pixel orange then near <- near + 1
            elif matches positive pixel azure then far <- far + 1
            else failwith $"covered pixel is neither orange nor azure: {describe positive pixel}"
        else failwith $"mag-only pixel is neither clear nor black: {describe negative pixel}"
    printfn "coverage clear=%d near=%d far=%d covered=%d/%d" background near far (near + far) (Width * Height)
    require (background >= MinCoverage && near >= MinCoverage && far >= MinCoverage)
        $"trivial coverage: each region needs at least {MinCoverage} pixels"

let save directory name (frame: nativeptr<byte>) =
    let bytes = ReadOnlySpan<byte>(NativePtr.toVoidPtr frame, FrameBytes)
    let path = Path.Combine(directory, name)
    use file = File.Create path
    file.Write(bytes)
    let hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
    printfn "sha256=%s %s" hash path

let run (library: string) (directory: string) =
    require (Path.IsPathFullyQualified library && Path.IsPathFullyQualified directory) "paths must be absolute"
    verifyMesa ()
    let handle = NativeLibrary.Load library
    try
        let entry = NativeLibrary.GetExport(handle, "rbt_gles_oracle")
        let oracle = Marshal.GetDelegateForFunctionPointer<OracleFn> entry
        withPage (fun negativePage ->
            withPage (fun positivePage ->
                // 61: the app's own center-color check must reject the mag-only frame.
                let negative = render oracle "mag-only" 0L 61L negativePage
                probe "mag-only" negative black black
                let positive = render oracle "mesa" 1L 0L positivePage
                probe "mesa" positive orange azure
                compare negative positive
                Directory.CreateDirectory directory |> ignore
                save directory "gles_3d_demo.mesa.rgba" positive
                save directory "gles_3d_demo.mag-only.rgba" negative))
    finally
        NativeLibrary.Free handle
    printfn "GLES oracle PASS"

do
    try
        let variable name =
            let value = Environment.GetEnvironmentVariable name
            require (not (String.IsNullOrEmpty value)) $"{name} is not set"
            value
        run (Path.Combine(variable "GLESSDK_TMP", "oracle.so")) (variable "GLESSDK_OUT")
    with error ->
        eprintfn "GLES oracle FAIL: %s" error.Message
        exit 1
