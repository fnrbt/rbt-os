// Buffer-object and texture regressions with exact pixels that Mesa and RBT must both produce.
// Reference: EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi -r:<out>/RbtGlAbi.dll --exec StorageCase.fsx mesa
#nowarn "9"
#load "Consumer.fsx"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open Avalonia.RbtOs
open Consumer
open type Avalonia.RbtOs.RbtEglConstants
open type Avalonia.RbtOs.RbtGl2Constants

// These have no RbtGlAbi binding.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TextureNames = delegate of count: int * names: nativeint -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type BindTexture = delegate of target: uint32 * texture: uint32 -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TexParameteri = delegate of target: uint32 * name: uint32 * value: int -> unit
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type TexImage2D =
    delegate of target: uint32 * level: int * internalFormat: int * width: int * height: int *
                border: int * format: uint32 * kind: uint32 * pixels: nativeint -> unit

let bogus = 0xFFFFu

// ---- SDK buffer calls, kept together so the pointer conversions live in one place

let bufferData target (size: nativeint) (data: nativeint) usage =
    Gl.BufferData(target, size, NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> data), usage)

let genBuffers count (names: nativeptr<uint32>) = Gl.GenBuffers(count, names)
let deleteBuffers count (names: nativeptr<uint32>) = Gl.DeleteBuffers(count, names)
let drawElements count kind (offset: nativeint) = Gl.DrawElements(GL_TRIANGLES, count, kind, offset)

let generate what count (call: int -> nativeptr<uint32> -> unit) =
    let names: uint32[] = Array.zeroCreate count
    use p = fixed names
    call count p
    glOk what
    require $"{what}: {names}" (not (Array.contains 0u names) && Array.distinct names = names)
    names

let delete what (names: uint32[]) (call: int -> nativeptr<uint32> -> unit) =
    use p = fixed names
    call names.Length p
    glOk what

/// Uploads, then wipes the source: the buffer must own a copy.
let upload<'t when 't: unmanaged> target buffer (data: 't[]) =
    Gl.BindBuffer(target, buffer)
    use p = fixed data
    bufferData target (nativeint (data.Length * sizeof<'t>)) (NativePtr.toNativeInt p) GL_STATIC_DRAW
    Array.Clear data
    glOk "glBufferData"

let clear () =
    Gl.ClearColor(0.2f, 0.4f, 0.8f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT

let check what (color: byte[]) inside =
    capture what 0 0 width height (fun x y -> if inside x y then color else background)

let slots = [ "pos", 5u; "color", 2u ]
let upperRight x y = x >= 16 && y >= 6 // x [0,1], y [-0.5,1]
let lowerLeft x y = x < 16 && y < 18 // x [-1,0], y [-1,0.5]

/// A decoy vertex, then four corners counterclockwise: float4 position and float4 color.
let corners (color: float32[]) (x0, y0) (x1, y1) =
    [| 1.0f, 1.0f; x0, y0; x1, y0; x1, y1; x0, y1 |]
    |> Array.collect (fun (x, y) -> Array.append [| x; y; 0.0f; 1.0f |] color)

let pointer slot size stride offset =
    Gl.VertexAttribPointer(slot, size, GL_FLOAT, GL_FALSE, stride, offset)
    Gl.EnableVertexAttribArray slot
    glOk "glVertexAttribPointer"

let buffers program =
    let names = generate "glGenBuffers" 3 genBuffers
    let vertices, indices, decoy = names.[0], names.[1], names.[2]
    Gl.UseProgram program
    upload GL_ARRAY_BUFFER decoy (corners [| 0.0f; 1.0f; 0.0f; 1.0f |] (-1.0f, -1.0f) (1.0f, 1.0f))
    upload GL_ARRAY_BUFFER vertices (corners [| 0.0f; 0.6f; 1.0f; 1.0f |] (0.0f, -0.5f) (1.0f, 1.0f))
    upload GL_ELEMENT_ARRAY_BUFFER indices [| 0us; 4us; 2us; 1us; 2us; 3us; 1us; 3us; 4us |]
    pointer 5u 4 32 0n
    pointer 2u 4 32 16n

    // Every rejected call must leave the buffer and both captured pointers intact.
    let rejected what expected (call: unit -> unit) =
        call ()
        glFails what expected
    let attribute slot size kind stride () =
        Gl.VertexAttribPointer(slot, size, kind, GL_FALSE, stride, 0n)
    rejected "negative buffer size" GL_INVALID_VALUE (fun () -> bufferData GL_ARRAY_BUFFER -1n 0n GL_STATIC_DRAW)
    rejected "buffer usage" GL_INVALID_ENUM (fun () -> bufferData GL_ARRAY_BUFFER 4n 0n bogus)
    rejected "buffer data target" GL_INVALID_ENUM (fun () -> bufferData bogus 4n 0n GL_STATIC_DRAW)
    rejected "bind target" GL_INVALID_ENUM (fun () -> Gl.BindBuffer(bogus, decoy))
    rejected "attribute size 0" GL_INVALID_VALUE (attribute 5u 0 GL_FLOAT 32)
    rejected "attribute size 5" GL_INVALID_VALUE (attribute 5u 5 GL_FLOAT 32)
    rejected "attribute type" GL_INVALID_ENUM (attribute 5u 4 bogus 32)
    rejected "attribute index" GL_INVALID_VALUE (attribute bogus 4 GL_FLOAT 32)

    let drawIndexed what color inside =
        Gl.BindBuffer(GL_ARRAY_BUFFER, decoy) // the pointers keep the buffer they captured
        clear ()
        drawElements 6 0x1403u 6n // GL_UNSIGNED_SHORT, past three decoy indices
        glOk what
        check what color inside
    let indexed = drawIndexed "indexed" azure upperRight
    let repeated = drawIndexed "repeated indexed" azure upperRight // unchanged buffers: geometry cache hit
    upload GL_ARRAY_BUFFER vertices (corners [| 1.0f; 0.0f; 0.0f; 1.0f |] (-1.0f, -1.0f) (0.0f, 0.5f))
    let redefined = drawIndexed "redefined buffer" red lowerLeft

    // Position and color from separate buffers, with byte indices past one decoy. Checked, but not in the digest.
    let drawSplit what color =
        clear ()
        drawElements 6 GL_UNSIGNED_BYTE 1n
        glOk what
        check what color lowerLeft |> ignore
    Gl.BindBuffer(GL_ARRAY_BUFFER, vertices)
    pointer 5u 4 32 0n
    Gl.BindBuffer(GL_ARRAY_BUFFER, decoy)
    pointer 2u 4 32 16n
    upload GL_ELEMENT_ARRAY_BUFFER indices [| 0uy; 1uy; 2uy; 3uy; 1uy; 3uy; 4uy |]
    drawSplit "split buffers" [| 0uy; 255uy; 0uy; 255uy |]
    drawSplit "repeated split buffers" [| 0uy; 255uy; 0uy; 255uy |]
    // Redefining only the color buffer must show through the pointers already captured.
    upload GL_ARRAY_BUFFER decoy (corners [| 1.0f; 0.0f; 1.0f; 1.0f |] (-1.0f, -1.0f) (1.0f, 1.0f))
    drawSplit "redefined color buffer" [| 255uy; 0uy; 255uy; 255uy |]

    // es2gears layout: float3 pairs, so w and alpha come from the default 1.
    let strip =
        [| 1.0f, 1.0f; 0.0f, -0.5f; 1.0f, -0.5f; 0.0f, 1.0f; 1.0f, 1.0f |]
        |> Array.collect (fun (x, y) -> [| x; y; 0.0f; 0.0f; 0.6f; 1.0f |])
    upload GL_ARRAY_BUFFER vertices strip
    pointer 5u 3 24 0n
    pointer 2u 3 24 12n
    clear ()
    Gl.DrawArrays(5u, 1, 4) // GL_TRIANGLE_STRIP
    glOk "strip"
    let gears = check "float3 strip" azure upperRight

    // Last use of the arrays: Mesa reports the error yet stores the stride, corrupting any later draw.
    rejected "attribute stride" GL_INVALID_VALUE (attribute 5u 4 GL_FLOAT -1)
    for _, slot in slots do Gl.DisableVertexAttribArray slot
    // Zero, duplicate and unknown names are ignored; deleting a bound buffer unbinds it.
    delete "glDeleteBuffers" (Array.append names [| 0u; vertices; 0x00DEAD00u |]) deleteBuffers
    delete "glDeleteBuffers again" names deleteBuffers
    for target in [ GL_ARRAY_BUFFER; GL_ELEMENT_ARRAY_BUFFER ] do
        rejected "no bound buffer" GL_INVALID_OPERATION (fun () -> bufferData target 4n 0n GL_STATIC_DRAW)
    Array.concat [ indexed; repeated; redefined; gears ]

let tintFragment =
    "precision mediump float; varying vec4 vColor; uniform sampler2D uTint; void main() { gl_FragColor = vColor * texture2D(uTint, vColor.xy); }"

let texture gles program =
    let call name count (names: nativeptr<uint32>) =
        (import<TextureNames> gles name).Invoke(count, NativePtr.toNativeInt names)
    let parameter = import<TexParameteri> gles "glTexParameteri"
    let names = generate "glGenTextures" 1 (call "glGenTextures")
    (import<BindTexture> gles "glBindTexture").Invoke(GL_TEXTURE_2D, names.[0])
    // Yellow samples at s = 1, which clamps to the second texel; repeating would pick blue.
    let orange = [| 255uy; 128uy; 0uy; 255uy |]
    let texels = Array.append [| 0uy; 64uy; 255uy; 255uy |] orange
    use p = fixed texels
    (import<TexImage2D> gles "glTexImage2D")
        .Invoke(GL_TEXTURE_2D, 0, int GL_RGBA, 2, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, NativePtr.toNativeInt p)
    parameter.Invoke(GL_TEXTURE_2D, 0x2802u, 0x812F) // WRAP_S = CLAMP_TO_EDGE
    parameter.Invoke(GL_TEXTURE_2D, 0x2800u, int GL_NEAREST) // MAG_FILTER
    glOk "texture setup"
    let render what color =
        clear ()
        rectangle 0 [| 1.0f; 1.0f; 0.0f; 1.0f |] (0.0f, -0.5f) (1.0f, 1.0f)
        |> draw program [ 5u, 0; 2u, 4 ] 8 0
        check what color upperRight
    // The default MIN_FILTER wants mipmaps, so the texture is incomplete and samples opaque black.
    let incomplete = render "incomplete texture" [| 0uy; 0uy; 0uy; 255uy |]
    parameter.Invoke(GL_TEXTURE_2D, 0x2801u, int GL_NEAREST) // MIN_FILTER
    let complete = render "complete texture" orange
    delete "glDeleteTextures" names (call "glDeleteTextures")
    Array.append incomplete complete

/// The SDK imports must already be bound to `gles` and its EGL, with render authority installed.
let run (gles: nativeint) : unit =
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    Egl.BindAPI EGL_OPENGL_ES_API |> eglOk "eglBindAPI"
    let config = chooseConfig display
    let context = createContext display config
    let surface = createSurface display config
    Egl.MakeCurrent(display, surface, surface, context) |> eglOk "eglMakeCurrent"
    try
        let withProgram fragment test =
            let program = linkValid varyingVertex fragment slots
            let frames: byte[] = test program
            Gl.UseProgram 0u
            Gl.DeleteProgram program
            glOk "glDeleteProgram"
            frames
        let stored = withProgram varyingFragment buffers
        let textured = withProgram tintFragment (texture gles)
        digest "storage" (Array.append stored textured)
    finally
        Egl.MakeCurrent(display, 0n, 0n, 0n) |> eglOk "eglMakeCurrent(none)"
        Egl.DestroySurface(display, surface) |> eglOk "eglDestroySurface"
        Egl.DestroyContext(display, context) |> eglOk "eglDestroyContext"
        Egl.Terminate display |> eglOk "eglTerminate"

let mesa () : unit =
    let egl = bindLibraries id
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    let vendor = Marshal.PtrToStringUTF8((import<EglQueryString> egl "eglQueryString").Invoke(display, 0x3053))
    require $"reference EGL vendor is '{vendor}', not Mesa" (not (isNull vendor) && vendor.Contains "Mesa")
    Egl.Terminate display |> eglOk "eglTerminate"
    run (NativeLibrary.Load RbtGl2Native.LibraryName) // the handle bindLibraries already opened

match fsi.CommandLineArgs with
| [| script; "mesa" |] when script.EndsWith "StorageCase.fsx" -> mesa ()
| _ -> () // loaded by another script
