// RbtGlProbe binding and GLES framebuffer checks on the real RBT POSIX images.
// Loaded by user/environments/posix/graphics/Consumer.fsx, which supplies -r:RbtGlAbi.dll,
// the library handles and the EGL context.
#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open Avalonia.RbtOs
open type Avalonia.RbtOs.RbtGl2Constants

// RbtGlAbi has no framebuffer-object bindings.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GenFramebuffers = delegate of count: int * ids: byref<uint32> -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DeleteFramebuffers = delegate of count: int * ids: byref<uint32> -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BindFramebuffer = delegate of target: uint32 * id: uint32 -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type CheckFramebufferStatus = delegate of target: uint32 -> uint32

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type FramebufferTexture2D =
    delegate of target: uint32 * attachment: uint32 * textureTarget: uint32 * texture: uint32 * level: int -> unit

let incompleteMissingAttachment = 0x8CD7u

let require (what: string) (condition: bool) = if not condition then failwith what

let expectCode what (expected: uint32) (actual: uint32) =
    if actual <> expected then failwithf "%s: got 0x%04x, expected 0x%04x" what actual expected

let expectError what expected =
    RbtGl2Native.GetError() |> expectCode $"{what}: glGetError" expected

let import<'d when 'd :> Delegate> (library: nativeint) name =
    Marshal.GetDelegateForFunctionPointer<'d>(NativeLibrary.GetExport(library, name))

/// Reads a 4x4 block at the origin and checks every pixel.
let expectPixels what (expected: byte[]) =
    let pixels: byte[] = Array.create (4 * 4 * 4) 0xA5uy
    use p = fixed pixels
    RbtGl2Native.ReadPixels(0, 0, 4, 4, GL_RGBA, GL_UNSIGNED_BYTE, NativePtr.toVoidPtr p)
    expectError what GL_NO_ERROR
    pixels
    |> Array.chunkBySize 4
    |> Array.iteri (fun i actual ->
        if actual <> expected then
            failwithf "%s: pixel (%d,%d) is %A, expected %A" what (i % 4) (i / 4) actual expected)

let tryBind (root: nativeint, egl: nativeint, gles: nativeint) : exn option =
    try
        RbtGlProbe.BindPosixEnvironment(root, egl, gles)
        None
    with error -> Some error

let expectDetected what =
    let detected, reason = RbtGlProbe.TryDetectRbtGles2()
    require $"{what}: not detected: {reason}" detected
    require $"{what}: reason does not name the POSIX provider: '{reason}'" (reason.Contains "POSIX")

/// Call once per process, before any EGL or GLES P/Invoke.
let bind (root: nativeint) (egl: nativeint) (gles: nativeint) : unit =
    for what, handles in
        [ "null root", (0n, egl, gles)
          "null EGL", (root, 0n, gles)
          "null GLES", (root, egl, 0n)
          "EGL as root and EGL", (egl, egl, gles)
          "root as root and GLES", (root, egl, root)
          "EGL as EGL and GLES", (root, egl, egl)
          "EGL and GLES swapped", (root, gles, egl)
          "root and EGL swapped", (egl, root, gles)
          "root and GLES swapped", (gles, egl, root) ] do
        match tryBind handles with
        | Some(:? ArgumentException) -> ()
        | Some error -> raise (Exception($"bind {what}: expected ArgumentException", error))
        | None -> failwith $"bind {what}: accepted"

    let hasMarker, _ = NativeLibrary.TryGetExport(gles, RbtGlProbe.RbtGlesExportMarker)
    require "POSIX GLES exports the legacy marker" (not hasMarker)

    // Succeeding here also shows that no rejected call installed a resolver.
    RbtGlProbe.BindPosixEnvironment(root, egl, gles)
    expectDetected "after bind"

    match tryBind (root, egl, gles) with
    | Some(:? InvalidOperationException) -> ()
    | Some error -> raise (Exception("second bind: expected InvalidOperationException", error))
    | None -> failwith "second bind: accepted"
    expectDetected "after second bind"

/// Call after `bind` and environment start, with no context current on this thread.
let testNoContext (gles: nativeint) : unit =
    let generate = import<GenFramebuffers> gles "glGenFramebuffers"
    let status = import<CheckFramebufferStatus> gles "glCheckFramebufferStatus"
    let sentinel = 0xDEADBEEFu
    let mutable id = sentinel
    generate.Invoke(1, &id)
    expectCode "glGenFramebuffers without a context wrote its output" sentinel id
    status.Invoke GL_FRAMEBUFFER |> expectCode "glCheckFramebufferStatus without a context" 0u
    expectError "without a context" GL_NO_ERROR

/// Call with an RGBA8 pbuffer of at least 4x4 current; overwrites its contents.
let testCurrent (gles: nativeint) : unit =
    let generate = import<GenFramebuffers> gles "glGenFramebuffers"
    let delete = import<DeleteFramebuffers> gles "glDeleteFramebuffers"
    let bindFramebuffer = import<BindFramebuffer> gles "glBindFramebuffer"
    let status = import<CheckFramebufferStatus> gles "glCheckFramebufferStatus"
    let attach = import<FramebufferTexture2D> gles "glFramebufferTexture2D"
    let expectStatus what expected =
        status.Invoke GL_FRAMEBUFFER |> expectCode $"{what}: framebuffer status" expected
        expectError what GL_NO_ERROR

    expectError "on entry" GL_NO_ERROR
    expectStatus "default framebuffer" GL_FRAMEBUFFER_COMPLETE

    // Blending must not affect a clear, even with a translucent clear color.
    let color = [| 153uy; 51uy; 204uy; 102uy |]
    RbtGl2Native.Enable GL_BLEND
    RbtGl2Native.BlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)
    RbtGl2Native.ClearColor(0.6f, 0.2f, 0.8f, 0.4f)
    RbtGl2Native.Clear GL_COLOR_BUFFER_BIT
    expectError "clear with blend enabled" GL_NO_ERROR
    expectPixels "clear with blend enabled" color

    let mutable id = 0u
    generate.Invoke(1, &id)
    expectError "glGenFramebuffers" GL_NO_ERROR
    require "glGenFramebuffers returned 0" (id <> 0u)
    bindFramebuffer.Invoke(GL_FRAMEBUFFER, id)
    expectError "glBindFramebuffer" GL_NO_ERROR
    expectStatus "empty framebuffer" incompleteMissingAttachment

    attach.Invoke(0xFFFFu, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0u, 0)
    expectError "glFramebufferTexture2D with an invalid target" GL_INVALID_ENUM
    expectError "error not reset" GL_NO_ERROR
    // The corrected call detaches nothing, so the framebuffer stays empty.
    attach.Invoke(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0u, 0)
    expectError "glFramebufferTexture2D with texture 0" GL_NO_ERROR
    expectStatus "after recovery" incompleteMissingAttachment

    bindFramebuffer.Invoke(GL_FRAMEBUFFER, 0u)
    delete.Invoke(1, &id)
    expectError "unbind and delete" GL_NO_ERROR
    expectStatus "default framebuffer restored" GL_FRAMEBUFFER_COMPLETE
    expectPixels "default framebuffer restored" color

    RbtGl2Native.Disable GL_BLEND
    expectError "disable blend" GL_NO_ERROR
