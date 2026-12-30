// Framebuffer-object regression: the same assertions run on Mesa and on the RBT libraries.
// Mesa: EGL_PLATFORM=surfaceless dotnet fsi -r:<out>/RbtGlAbi.dll --exec FboCase.fsx mesa
// RBT:  #load this file and call `run gles` once libraries and host grants are in place.
#nowarn "9"
#load "Consumer.fsx"

open System.IO
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open Avalonia.RbtOs
open type Avalonia.RbtOs.RbtEglConstants
open type Avalonia.RbtOs.RbtGl2Constants
open Consumer

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Names = delegate of count: int * name: byref<uint32> -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type Bind = delegate of target: uint32 * name: uint32 -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type CheckStatus = delegate of target: uint32 -> uint32

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetInteger = delegate of name: uint32 * value: byref<int> -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type AttachTexture =
    delegate of target: uint32 * attachment: uint32 * textureTarget: uint32 * texture: uint32 * level: int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TexImage =
    delegate of
        target: uint32 * level: int * internalFormat: int * width: int * height: int * border: int *
        format: uint32 * kind: uint32 * pixels: nativeint -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TexParameteri = delegate of target: uint32 * name: uint32 * value: int -> unit

let texture2D = 0x0DE1u
let textureMagFilter = 0x2800u
let textureMinFilter = 0x2801u
let textureWrapS = 0x2802u
let textureWrapT = 0x2803u
let nearest = 0x2600
let clampToEdge = 0x812F
let framebuffer = 0x8D40u
let framebufferBinding = 0x8CA6u
let color0 = 0x8CE0u
let complete = 0x8CD5u
let incompleteAttachment = 0x8CD6u
let missingAttachment = 0x8CD7u
let invalidEnum = 0x0500u
let invalidFramebufferOperation = 0x0506u

// Bottom row first; every pixel differs, so a flipped or swapped readback cannot pass.
let firstImage =
    [| 255uy; 0uy; 0uy; 255uy;   0uy; 255uy; 0uy; 255uy
       0uy; 0uy; 255uy; 255uy;   255uy; 255uy; 0uy; 255uy |]

let secondImage = Array.rev firstImage

let sampledFragment =
    "precision mediump float; varying vec4 vColor; uniform sampler2D uTint; void main() { gl_FragColor = vColor * texture2D(uTint, vColor.xy); }"

let texel (image: byte[]) x y = image.[(y * 2 + x) * 4 .. (y * 2 + x) * 4 + 3]

let run (gles: nativeint) : unit =
    let genFramebuffers = import<Names> gles "glGenFramebuffers"
    let deleteFramebuffers = import<Names> gles "glDeleteFramebuffers"
    let bindFramebuffer = import<Bind> gles "glBindFramebuffer"
    let checkStatus = import<CheckStatus> gles "glCheckFramebufferStatus"
    let attachTexture = import<AttachTexture> gles "glFramebufferTexture2D"
    let genTextures = import<Names> gles "glGenTextures"
    let deleteTextures = import<Names> gles "glDeleteTextures"
    let bindTexture = import<Bind> gles "glBindTexture"
    let texImage = import<TexImage> gles "glTexImage2D"
    let texParameter = import<TexParameteri> gles "glTexParameteri"
    let getInteger = import<GetInteger> gles "glGetIntegerv"

    let create what (generate: Names) =
        let mutable name = 0u
        generate.Invoke(1, &name)
        glOk what
        require $"{what}: returned 0" (name <> 0u)
        name
    let delete what (release: Names) name =
        let mutable name = name
        release.Invoke(1, &name)
        glOk what
    let bind name = bindFramebuffer.Invoke(framebuffer, name)
    let attach texture = attachTexture.Invoke(framebuffer, color0, texture2D, texture, 0)
    let upload (image: byte[]) =
        use p = fixed image
        texImage.Invoke(texture2D, 0, int GL_RGBA, 2, 2, 0, uint32 GL_RGBA, uint32 GL_UNSIGNED_BYTE, NativePtr.toNativeInt p)
        glOk "glTexImage2D"
    /// Checks the binding and its completeness together.
    let expect what (name: uint32) status =
        let mutable bound = -1
        getInteger.Invoke(framebufferBinding, &bound)
        require $"{what}: framebuffer {bound} is bound, expected {name}" (bound = int name)
        let actual = checkStatus.Invoke framebuffer
        glOk what
        if actual <> status then failwithf "%s: status 0x%04x, expected 0x%04x" what actual status
    let readFbo what expected = capture what 0 0 2 2 expected |> ignore
    let readDefault what = capture what 0 0 width height (fun _ _ -> background) |> ignore

    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    Egl.BindAPI EGL_OPENGL_ES_API |> eglOk "eglBindAPI"
    let config = chooseConfig display
    let context = createContext display config
    let surface = createSurface display config
    Egl.MakeCurrent(display, surface, surface, context) |> eglOk "eglMakeCurrent"
    glOk "fresh context"

    Gl.ClearColor(0.2f, 0.4f, 0.8f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT
    readDefault "default clear"

    // Generating a name does not bind it.
    let fbo = create "glGenFramebuffers" genFramebuffers
    expect "generated, unbound" 0u complete
    bind fbo
    expect "no attachment" fbo missingAttachment

    let first = create "glGenTextures" genTextures
    bindTexture.Invoke(texture2D, first)
    attach first
    expect "texture without an image" fbo incompleteAttachment
    Gl.Clear GL_COLOR_BUFFER_BIT
    glFails "clear while incomplete" invalidFramebufferOperation

    // Defining the image completes the existing attachment.
    upload firstImage
    expect "2x2 texture" fbo complete
    readFbo "uploaded rows" (texel firstImage)
    Gl.ClearColor(1.0f, 0.0f, 0.0f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT
    readFbo "FBO clear" (fun _ _ -> red)

    // Rejected calls leave the binding and the attachment alone.
    bindFramebuffer.Invoke(texture2D, 0u)
    glFails "glBindFramebuffer(bad target)" invalidEnum
    let status = checkStatus.Invoke texture2D
    glFails "glCheckFramebufferStatus(bad target)" invalidEnum
    require $"bad target status is {status}" (status = 0u)
    attachTexture.Invoke(texture2D, color0, texture2D, 0u, 0)
    glFails "glFramebufferTexture2D(bad target)" invalidEnum
    expect "after bad targets" fbo complete

    // Culling in the FBO: the clockwise full-size rectangle must vanish, the
    // counter-clockwise quadrant must land in the upper right.
    let solid = linkValid solidVertex solidFragment [ "pos", 3u ]
    Gl.ClearColor(0.2f, 0.4f, 0.8f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT
    Gl.Viewport(0, 0, 2, 2)
    Gl.Enable GL_CULL_FACE
    Gl.CullFace GL_BACK
    Gl.FrontFace GL_CCW
    glOk "culling state"
    rectangle 0 [||] (1.0f, -1.0f) (-1.0f, 1.0f) |> draw solid [ 3u, 0 ] 4 0
    readFbo "clockwise culled" (fun _ _ -> background)
    rectangle 0 [||] (0.0f, 0.0f) (1.0f, 1.0f) |> draw solid [ 3u, 0 ] 4 0
    readFbo "upper-right quadrant" (fun x y -> if x = 1 && y = 1 then red else background)
    Gl.Disable GL_CULL_FACE
    bind 0u
    Gl.Viewport(0, 0, width, height)
    readDefault "default after FBO draw"

    // The still-bound texture must supply what was just rendered into it.
    for name, value in
        [ textureWrapS, clampToEdge; textureWrapT, clampToEdge
          textureMinFilter, nearest; textureMagFilter, nearest ] do
        texParameter.Invoke(texture2D, name, value)
        glOk $"glTexParameteri 0x{name:x}"
    let sampled = linkValid varyingVertex sampledFragment [ "pos", 5u; "color", 2u ]
    rectangle 0 [| 1.0f; 1.0f; 1.0f; 1.0f |] (-1.0f, -1.0f) (1.0f, 1.0f)
    |> draw sampled [ 5u, 0; 2u, 4 ] 8 0
    capture "sampled FBO texture" 0 0 width height (fun _ _ -> red) |> ignore

    // Restore both framebuffers for the checks below.
    Gl.UseProgram 0u
    Gl.DeleteProgram solid
    Gl.DeleteProgram sampled
    Gl.Clear GL_COLOR_BUFFER_BIT
    readDefault "default restored"
    bind fbo
    Gl.ClearColor(1.0f, 0.0f, 0.0f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT
    readFbo "FBO restored" (fun _ _ -> red)

    bind 0u
    expect "default rebound" 0u complete
    readDefault "default after FBO clear"
    attach first
    glFails "attach to default framebuffer" GL_INVALID_OPERATION

    // Deletion detaches only from the bound framebuffer; an unbound one keeps the storage,
    // even if the next texture reuses the name.
    delete "glDeleteTextures(FBO unbound)" deleteTextures first
    let second = create "second glGenTextures" genTextures
    bindTexture.Invoke(texture2D, second)
    upload secondImage
    bind fbo
    expect "retained attachment" fbo complete
    readFbo "retained storage" (fun _ _ -> red)

    attach second
    expect "second texture" fbo complete
    readFbo "second image" (texel secondImage)
    attach 0u
    expect "detached" fbo missingAttachment
    attach second
    expect "reattached" fbo complete
    readFbo "reattached image" (texel secondImage)
    delete "glDeleteTextures(FBO bound)" deleteTextures second
    expect "attached texture deleted" fbo missingAttachment

    delete "glDeleteFramebuffers(bound)" deleteFramebuffers fbo
    expect "bound FBO deleted" 0u complete
    readDefault "default after FBO deletion"

    Egl.MakeCurrent(display, 0n, 0n, 0n) |> eglOk "eglMakeCurrent(none)"
    Egl.DestroySurface(display, surface) |> eglOk "eglDestroySurface"
    Egl.DestroyContext(display, context) |> eglOk "eglDestroyContext"
    Egl.Terminate display |> eglOk "eglTerminate"
    printfn "FBO case passed"

let runMesa () =
    let egl = bindLibraries id
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    let query = import<EglQueryString> egl "eglQueryString"
    let vendor = Marshal.PtrToStringUTF8(query.Invoke(display, 0x3053)) // EGL_VENDOR
    require $"reference EGL vendor is '{vendor}', not Mesa" (not (isNull vendor) && vendor.Contains "Mesa")
    Egl.Terminate display |> eglOk "eglTerminate"
    run (NativeLibrary.Load RbtGl2Native.LibraryName)

// Only when executed directly; a script that loads this one calls `run` itself.
match List.ofArray fsi.CommandLineArgs with
| script :: arguments when Path.GetFileName script = __SOURCE_FILE__ ->
    if arguments = [ "mesa" ] then runMesa () else failwith "usage: --exec FboCase.fsx mesa"
| _ -> ()
