// One EGL/GLES2 scene, driven only through the shipped RbtGlAbi P/Invokes.
// `mesa` records the reference frames; `run` replays the scene on the RBT environment.
// Needs -r:<out>/RbtGlAbi.dll on the fsi command line.
#nowarn "9"
#load "../../../gpu-c/tests/PosixGl.fsx"

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open Microsoft.FSharp.NativeInterop
open Avalonia.RbtOs
open type Avalonia.RbtOs.RbtEglConstants
open type Avalonia.RbtOs.RbtGl2Constants

type Egl = RbtEglNative
type Gl = RbtGl2Native

// The only ABI declared here: these have no RbtGlAbi binding.
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EnvStart = delegate of backend: nativeint * vfsCap: int64 -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type CurrentTls = delegate of user: nativeint -> nativeint

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type EglQueryString = delegate of display: nativeint * name: int -> nativeint

let width = 32
let height = 24
let referenceName = "mesa.rgba"

let require (what: string) (condition: bool) = if not condition then failwith what

let eglError what expected =
    let actual = Egl.GetError()
    if actual <> expected then failwithf "%s: EGL error 0x%04x, expected 0x%04x" what actual expected

let eglOk what (result: uint32) =
    eglError what EGL_SUCCESS
    require $"{what}: returned {result}" (result = EGL_TRUE)

let eglFails what expected (result: uint32) =
    require $"{what}: unexpectedly succeeded" (result = EGL_FALSE)
    eglError what expected
    eglError $"{what}: error not reset" EGL_SUCCESS

let eglHandle what (handle: nativeint) =
    eglError what EGL_SUCCESS
    require $"{what}: null handle" (handle <> 0n)
    handle

let glError what expected =
    let actual = Gl.GetError()
    if actual <> expected then failwithf "%s: GL error 0x%04x, expected 0x%04x" what actual expected

let glOk what = glError what GL_NO_ERROR

let glFails what expected =
    glError what expected
    glOk $"{what}: error not reset"

let withName (name: string) (call: nativeptr<byte> -> 'a) : 'a =
    let bytes = Encoding.UTF8.GetBytes(name + "\000")
    use p = fixed bytes
    call p

// ---- EGL objects

let configAttribute display config attribute =
    let ok, value = Egl.GetConfigAttrib(display, config, attribute)
    eglOk $"eglGetConfigAttrib 0x{attribute:x}" ok
    value

let chooseConfig display =
    let wanted =
        [| EGL_SURFACE_TYPE; EGL_PBUFFER_BIT
           EGL_RENDERABLE_TYPE; EGL_OPENGL_ES2_BIT
           EGL_RED_SIZE; 8; EGL_GREEN_SIZE; 8; EGL_BLUE_SIZE; 8; EGL_ALPHA_SIZE; 8
           EGL_DEPTH_SIZE; 0; EGL_STENCIL_SIZE; 0
           EGL_NONE |]
    let configs: nativeint[] = Array.zeroCreate 256
    use wantedPtr = fixed wanted
    use configsPtr = fixed configs
    let ok, count = Egl.ChooseConfig(display, wantedPtr, configsPtr, configs.Length)
    eglOk "eglChooseConfig" ok
    require $"eglChooseConfig: count {count}" (count > 0 && count <= configs.Length)
    // The sizes are minimums and deeper formats sort first, so select the exact format.
    let exact config =
        let get = configAttribute display config
        [ EGL_RED_SIZE, 8; EGL_GREEN_SIZE, 8; EGL_BLUE_SIZE, 8; EGL_ALPHA_SIZE, 8
          EGL_DEPTH_SIZE, 0; EGL_STENCIL_SIZE, 0 ]
        |> List.forall (fun (attribute, size) -> get attribute = size)
        && get EGL_SURFACE_TYPE &&& EGL_PBUFFER_BIT <> 0
        && get EGL_RENDERABLE_TYPE &&& EGL_OPENGL_ES2_BIT <> 0
    match Array.tryFind exact configs.[.. count - 1] with
    | Some config -> config
    | None -> failwith "eglChooseConfig: no RGBA8 ES2 pbuffer config without depth and stencil"

let createContext display config =
    let attributes = [| EGL_CONTEXT_CLIENT_VERSION; 2; EGL_NONE |]
    use p = fixed attributes
    Egl.CreateContext(display, config, 0n, p) |> eglHandle "eglCreateContext"

let createSurface display config =
    let attributes = [| EGL_WIDTH; width; EGL_HEIGHT; height; EGL_NONE |]
    use p = fixed attributes
    Egl.CreatePbufferSurface(display, config, p) |> eglHandle "eglCreatePbufferSurface"

// ---- shaders and programs

let compile kind (source: string) =
    let shader = Gl.CreateShader kind
    require "glCreateShader returned 0" (shader <> 0u)
    let bytes = Encoding.UTF8.GetBytes source
    use text = fixed bytes
    let strings = [| NativePtr.toNativeInt text |]
    let lengths = [| bytes.Length |]
    use stringsPtr = fixed strings
    use lengthsPtr = fixed lengths
    Gl.ShaderSource(shader, 1, NativePtr.ofNativeInt (NativePtr.toNativeInt stringsPtr), lengthsPtr)
    Gl.CompileShader shader
    let status = Gl.GetShaderiv(shader, GL_COMPILE_STATUS)
    let logLength = Gl.GetShaderiv(shader, GL_INFO_LOG_LENGTH)
    let log: byte[] = Array.zeroCreate (max 1 logLength)
    let mutable written = 0
    use logPtr = fixed log
    Gl.GetShaderInfoLog(shader, log.Length, &written, logPtr)
    glOk "compile"
    require $"shader log: length {logLength}, wrote {written}" (written = max 0 (logLength - 1))
    shader, status <> 0, Encoding.UTF8.GetString(log, 0, written)

let compileValid kind source =
    let shader, ok, log = compile kind source
    require $"valid shader rejected: {log}\n{source}" ok
    shader

/// Links and releases both shaders; the program alone must keep them usable.
let link vertex fragment (slots: (string * uint32) list) =
    let program = Gl.CreateProgram()
    require "glCreateProgram returned 0" (program <> 0u)
    Gl.AttachShader(program, vertex)
    Gl.AttachShader(program, fragment)
    for name, slot in slots do
        withName name (fun p -> Gl.BindAttribLocation(program, slot, p))
    Gl.LinkProgram program
    let status = Gl.GetProgramiv(program, GL_LINK_STATUS)
    Gl.DeleteShader vertex
    Gl.DeleteShader fragment
    glOk "link"
    program, status <> 0

let linkValid vertexSource fragmentSource slots =
    let vertex = compileValid GL_VERTEX_SHADER vertexSource
    let fragment = compileValid GL_FRAGMENT_SHADER fragmentSource
    let program, ok = link vertex fragment slots
    require "valid program did not link" ok
    for name, slot in ("missing", UInt32.MaxValue) :: slots do
        let actual = withName name (fun p -> Gl.GetAttribLocation(program, p))
        require $"glGetAttribLocation {name}: {actual}" (actual = int slot)
    glOk "glGetAttribLocation"
    program

let solidVertex = "attribute vec4 pos; void main() { gl_Position = pos; }"

let solidFragment =
    "precision mediump float; void main() { gl_FragColor = vec4(1.0,0.0,0.0,1.0); }"

let varyingVertex =
    "attribute vec4 pos; attribute vec4 color; varying vec4 vColor; void main() { gl_Position = pos; vColor = color; }"

let varyingFragment =
    "precision mediump float; varying vec4 vColor; void main() { gl_FragColor = vColor; }"

/// The adjacent (C) or added (C#) string literals assigned to `name` in an unchanged consumer.
let shaderText (file: string) (name: string) =
    let path = Path.Combine(__SOURCE_DIRECTORY__, "../../..", file)
    let literal = "\"((?:[^\"\\\\]|\\\\.)*)\""
    let m = Regex.Match(File.ReadAllText path, Regex.Escape name + @"\s*=\s*(?:" + literal + @"[\s+]*)+;")
    require $"{path}: no {name}" m.Success
    String.Join("", [ for l in Regex.Matches(m.Value, literal) -> Regex.Unescape l.Groups.[1].Value ])

let avaloniaShader = shaderText "avalonia/Avalonia.RbtOs/RbtGl3DControl.cs"
let gearsShader = shaderText "gpu-c/demos/upstream/es2gears.c"

// ---- drawing and readback

/// `first` decoy vertices, then two triangles; each vertex is an xyzw position plus `tail`.
let rectangle first (tail: float32[]) (x0, y0) (x1, y1) =
    List.replicate first (1.0f, 1.0f) @ [ x0, y0; x1, y0; x1, y1; x0, y0; x1, y1; x0, y1 ]
    |> List.map (fun (x, y) -> Array.append [| x; y; 0.0f; 1.0f |] tail)
    |> Array.concat

/// Attributes are (slot, offset) of `size` components; offsets and stride count floats.
let drawSized size program (attributes: (uint32 * int) list) stride first (vertices: float32[]) =
    use p = fixed vertices
    let address = NativePtr.toNativeInt p
    Gl.UseProgram program
    for slot, offset in attributes do
        Gl.VertexAttribPointer(slot, size, GL_FLOAT, GL_FALSE, stride * 4, address + nativeint (offset * 4))
        Gl.EnableVertexAttribArray slot
    Gl.DrawArrays(GL_TRIANGLES, first, 6) // client arrays are consumed before this returns
    // Disable the arrays before the memory is unpinned.
    for slot, _ in attributes do
        Gl.DisableVertexAttribArray slot
    glOk "draw"

let draw program attributes stride first vertices = drawSized 4 program attributes stride first vertices

let background = [| 51uy; 102uy; 204uy; 255uy |]
let red = [| 255uy; 0uy; 0uy; 255uy |]
let azure = [| 0uy; 153uy; 255uy; 255uy |]
let tinted = [| 51uy; 204uy; 102uy; 255uy |]
let gearsLit = [| 60uy; 120uy; 180uy; 255uy |]
let gearsUnlit = [| 10uy; 20uy; 30uy; 255uy |]

let uniformLocation program name = withName name (fun p -> Gl.GetUniformLocation(program, p))

let setMatrix location (columns: float32[]) =
    use p = fixed columns
    Gl.UniformMatrix4fv(location, 1, GL_FALSE, p)

/// Makes the Avalonia program current and sets its uniforms; rejected writes must not alter them.
let setAvaloniaUniforms program =
    let location = uniformLocation program
    let mvp, tint = location "uMvp", location "uTint"
    require $"uniform locations: uMvp {mvp}, uTint {tint}" (mvp >= 0 && tint >= 0 && mvp <> tint)
    let missing = location "missing"
    require $"missing uniform has location {missing}" (missing = -1)
    glOk "glGetUniformLocation"

    Gl.UseProgram program
    // Column-major: the last four values are the translation, x + 1.
    setMatrix mvp
        [| 1.0f; 0.0f; 0.0f; 0.0f
           0.0f; 1.0f; 0.0f; 0.0f
           0.0f; 0.0f; 1.0f; 0.0f
           1.0f; 0.0f; 0.0f; 1.0f |]
    Gl.Uniform4f(tint, 0.2f, 0.8f, 0.4f, 1.0f)
    glOk "set uniforms"

    let zero: float32[] = Array.zeroCreate 16
    setMatrix missing zero
    Gl.Uniform4f(missing, 0.0f, 0.0f, 0.0f, 0.0f)
    glOk "uniform location -1 is ignored"
    for what, matrixAt, vectorAt in [ "invalid location", -2, -2; "wrong uniform type", tint, mvp ] do
        setMatrix matrixAt zero
        glFails $"glUniformMatrix4fv: {what}" GL_INVALID_OPERATION
        Gl.Uniform4f(vectorAt, 0.0f, 0.0f, 0.0f, 0.0f)
        glFails $"glUniform4f: {what}" GL_INVALID_OPERATION

/// Makes the es2gears program current and sets its uniforms, once all four are located.
let setGearsUniforms program =
    let names = [ "ModelViewProjectionMatrix"; "NormalMatrix"; "LightSourcePosition"; "MaterialColor" ]
    let locations = names |> List.map (uniformLocation program)
    glOk "es2gears glGetUniformLocation"
    require
        $"es2gears uniform locations: {locations}"
        (List.forall (fun at -> at >= 0) locations && List.distinct locations = locations)
    Gl.UseProgram program
    setMatrix locations.[0]
        [| 1.0f; 0.0f; 0.0f; 0.0f
           0.0f; 1.0f; 0.0f; 0.0f
           0.0f; 0.0f; 1.0f; 0.0f
           0.0f; 0.0f; 0.0f; 1.0f |]
    // Column-major: +X becomes +Z. The transpose would make it -Z and swap the lit half.
    setMatrix locations.[1]
        [| 0.0f; 0.0f; 1.0f; 0.0f
           0.0f; 1.0f; 0.0f; 0.0f; // explicit separator: the next row starts with a minus
           -1.0f; 0.0f; 0.0f; 0.0f
           0.0f; 0.0f; 0.0f; 1.0f |]
    // The length is not 1, so the shader must normalize xyz without w.
    Gl.Uniform4f(locations.[2], 0.0f, 0.0f, 3.0f, 1.0f)
    Gl.Uniform4f(locations.[3], 50.0f / 255.0f, 100.0f / 255.0f, 150.0f / 255.0f, 1.0f)
    glOk "set es2gears uniforms"

/// Reads a rectangle and checks every pixel; coordinates start at the bottom left.
let capture what x y w h (expected: int -> int -> byte[]) =
    let pixels: byte[] = Array.zeroCreate (w * h * 4)
    use p = fixed pixels
    Gl.ReadPixels(x, y, w, h, GL_RGBA, GL_UNSIGNED_BYTE, NativePtr.toVoidPtr p)
    glOk what
    for row in 0 .. h - 1 do
        for column in 0 .. w - 1 do
            let at = (row * w + column) * 4
            let actual = pixels.[at .. at + 3]
            let wanted = expected (x + column) (y + row)
            if actual <> wanted then
                failwithf "%s: pixel (%d,%d) is %A, expected %A" what (x + column) (y + row) actual wanted
    pixels

let glBgraExt = 0x80E1u // GL_BGRA_EXT

/// Rereads the full surface as BGRA; it must be `rgba` with red and blue exchanged.
let captureBgra what (rgba: byte[]) =
    let pixels: byte[] = Array.zeroCreate (width * height * 4)
    require $"{what}: RGBA capture is {rgba.Length} bytes" (rgba.Length = pixels.Length)
    use p = fixed pixels
    Gl.ReadPixels(0, 0, width, height, glBgraExt, GL_UNSIGNED_BYTE, NativePtr.toVoidPtr p)
    glOk what
    for y in 0 .. height - 1 do
        for x in 0 .. width - 1 do
            let at = (y * width + x) * 4
            let actual = pixels.[at .. at + 3]
            let wanted = [| rgba.[at + 2]; rgba.[at + 1]; rgba.[at]; rgba.[at + 3] |]
            if actual <> wanted then
                failwithf "%s: pixel (%d,%d) is %A, expected %A" what x y actual wanted
    pixels

let eglBadAccess = 0x3002
let eglBadMatch = 0x3009

/// A context current on this thread cannot be taken by another one. An error left pending
/// here must survive the other thread's calls; later rendering proves the binding did too.
let rejectOtherThread display surface context =
    Egl.BindAPI 0u |> ignore
    let failure: exn option ref = ref None
    let attempt () =
        try
            Egl.MakeCurrent(display, surface, surface, context)
            |> eglFails "eglMakeCurrent(other thread)" eglBadAccess
        with error -> failure.Value <- Some error
    let thread = System.Threading.Thread(System.Threading.ThreadStart attempt)
    thread.Start()
    thread.Join()
    failure.Value |> Option.iter (fun error -> raise (Exception("other thread", error)))
    eglError "pending error after other thread" EGL_BAD_PARAMETER
    eglError "error after other thread" EGL_SUCCESS
    glOk "after other thread"

/// Returns every readback, concatenated. `afterDestroy` gets the display and the
/// destroyed context and surface while the display is still initialized. `probe` is the
/// RBT GLES library whose shipped activation checks run after the last readback.
let scene (probe: nativeint option) (afterDestroy: nativeint -> nativeint -> nativeint -> unit) : byte[] =
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, major, minor = Egl.Initialize display
    eglOk "eglInitialize" ok
    require $"EGL version {major}.{minor}" (major = 1 && minor >= 4)
    Egl.BindAPI 0u |> eglFails "eglBindAPI(0)" EGL_BAD_PARAMETER
    Egl.BindAPI EGL_OPENGL_ES_API |> eglOk "eglBindAPI"

    let config = chooseConfig display
    let context = createContext display config
    let surface = createSurface display config
    Egl.MakeCurrent(display, surface, surface, context) |> eglOk "eglMakeCurrent"
    for attribute, expected in [ EGL_WIDTH, width; EGL_HEIGHT, height ] do
        let ok, value = Egl.QuerySurface(display, surface, attribute)
        eglOk "eglQuerySurface" ok
        require $"surface attribute 0x{attribute:x} is {value}" (value = expected)
    glOk "fresh context"
    rejectOtherThread display surface context

    // The first error wins, and the rejected viewport must leave the initial one in force.
    Gl.Viewport(0, 0, -1, height)
    Gl.DrawArrays(0xFFFFu, 0, 3)
    glFails "negative viewport" GL_INVALID_VALUE

    let broken, compiled, log = compile GL_FRAGMENT_SHADER "void main() { this is not glsl; }"
    require "invalid shader compiled" (not compiled)
    require "invalid shader has no log" (log <> "")
    let unlinked, linked = link (compileValid GL_VERTEX_SHADER solidVertex) broken []
    require "program with an invalid shader linked" (not linked)
    Gl.UseProgram unlinked
    glFails "glUseProgram(unlinked)" GL_INVALID_OPERATION
    Gl.DeleteProgram unlinked

    let solid = linkValid solidVertex solidFragment [ "pos", 3u ]
    let varying = linkValid varyingVertex varyingFragment [ "pos", 5u; "color", 2u ]

    Gl.ClearColor(0.2f, 0.4f, 0.8f, 1.0f)
    Gl.Clear GL_COLOR_BUFFER_BIT
    let cleared = capture "clear" 0 0 width height (fun _ _ -> background)

    // x [-1,0] covers columns 0-15; y [-1,0.5] covers rows 0-17 from the bottom.
    let afterSolid x y = if x < 16 && y < 18 then red else background
    rectangle 2 [| 9.0f; 9.0f |] (-1.0f, -1.0f) (0.0f, 0.5f) |> draw solid [ 3u, 0 ] 6 2
    let solidFrame = capture "solid" 0 0 width height afterSolid
    let corner = capture "solid subrectangle" 12 14 9 7 afterSolid
    Egl.SwapBuffers(display, surface) |> eglOk "eglSwapBuffers"
    let swapped = capture "after swap" 0 0 width height afterSolid // a pbuffer swap has no effect

    // x [0,1] covers columns 16-31; y [-0.5,1] covers rows 6-23.
    let afterVarying x y = if x >= 16 && y >= 6 then azure else afterSolid x y
    rectangle 1 [| 0.0f; 0.6f; 1.0f; 1.0f |] (0.0f, -0.5f) (1.0f, 1.0f)
    |> draw varying [ 5u, 0; 2u, 4 ] 8 1
    Gl.Finish()
    glOk "glFinish"
    let varyingFrame = capture "varying" 0 0 width height afterVarying
    let varyingBgra = captureBgra "varying BGRA" varyingFrame

    // The MVP moves the left half, x [-1,0], onto columns 16-31; the tint colors white vertices.
    let avalonia =
        linkValid (avaloniaShader "VertexShaderSrc") (avaloniaShader "FragmentShaderSrc") [ "aPos", 5u; "aCol", 2u ]
    setAvaloniaUniforms avalonia
    Gl.Clear GL_COLOR_BUFFER_BIT
    rectangle 1 [| 1.0f; 1.0f; 1.0f; 1.0f |] (-1.0f, -1.0f) (0.0f, 1.0f)
    |> draw avalonia [ 5u, 0; 2u, 4 ] 8 1
    let avaloniaFrame =
        capture "Avalonia uniforms" 0 0 width height (fun x _ -> if x >= 16 then tinted else background)

    // vec3 position and normal; the unused position w pads the stride to 7 floats. The left
    // normal turns toward the light (0.2 + 1.0), the right one away from it (0.2 ambient).
    let gears =
        linkValid (gearsShader "vertex_shader[]") (gearsShader "fragment_shader[]") [ "position", 5u; "normal", 2u ]
    setGearsUniforms gears
    Gl.Clear GL_COLOR_BUFFER_BIT
    for normalX, x0, x1 in [ 1.0f, -1.0f, 0.0f; -1.0f, 0.0f, 1.0f ] do
        rectangle 1 [| normalX; 0.0f; 0.0f |] (x0, -1.0f) (x1, 1.0f)
        |> drawSized 3 gears [ 5u, 0; 2u, 4 ] 7 1
    let gearsFrame =
        capture "es2gears lighting" 0 0 width height (fun x _ -> if x < 16 then gearsLit else gearsUnlit)

    Gl.UseProgram 0u
    Gl.DeleteProgram solid
    Gl.DeleteProgram varying
    Gl.DeleteProgram avalonia
    Gl.DeleteProgram gears
    glOk "delete programs"
    // May overwrite the default framebuffer, so every capture is already taken.
    match probe with
    | Some gles ->
        PosixGl.testCurrent gles
        glOk "activation checks"
    | None -> ()
    Egl.MakeCurrent(display, 0n, 0n, 0n) |> eglOk "eglMakeCurrent(none)"
    Egl.DestroySurface(display, surface) |> eglOk "eglDestroySurface"
    Egl.DestroyContext(display, context) |> eglOk "eglDestroyContext"
    afterDestroy display context surface
    Egl.Terminate display |> eglOk "eglTerminate"
    Array.concat [ cleared; solidFrame; corner; swapped; varyingFrame; varyingBgra; avaloniaFrame; gearsFrame ]

let digest (label: string) (bytes: byte[]) =
    printfn "%s: %d bytes sha256 %s" label bytes.Length (Convert.ToHexString(SHA256.HashData bytes))

// ---- library selection

/// Sends the binding assembly's imports to exactly these libraries. Mesa needs this too:
/// default probing would find the environment's libraries next to RbtGlAbi.dll first.
let bindLibraries (locate: string -> string) =
    let egl = NativeLibrary.Load(locate RbtEglNative.LibraryName)
    let gles = NativeLibrary.Load(locate RbtGl2Native.LibraryName)
    let resolve =
        DllImportResolver(fun name _ _ ->
            if name = RbtEglNative.LibraryName then egl
            elif name = RbtGl2Native.LibraryName then gles
            else 0n)
    NativeLibrary.SetDllImportResolver(typeof<RbtGpuCaps>.Assembly, resolve)
    egl

let import<'d when 'd :> Delegate> library name =
    Marshal.GetDelegateForFunctionPointer<'d>(NativeLibrary.GetExport(library, name))

let mesa (out: string) : unit =
    let egl = bindLibraries id
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    let query = import<EglQueryString> egl "eglQueryString"
    let vendor = Marshal.PtrToStringUTF8(query.Invoke(display, 0x3053)) // EGL_VENDOR
    require $"reference EGL vendor is '{vendor}', not Mesa" (not (isNull vendor) && vendor.Contains "Mesa")
    Egl.Terminate display |> eglOk "eglTerminate"

    let frames = scene None (fun _ _ _ -> ())
    File.WriteAllBytes(Path.Combine(out, referenceName), frames)
    digest vendor frames

// The environment keeps the table, callbacks and TLS blocks until the process exits, so
// none is ever released. A block outlives its thread, so its address is never reused.
let backend = GCHandle.Alloc(Array.zeroCreate<byte> (24 * 8), GCHandleType.Pinned)

// rbt_pal_tls_t: self +0, errno +8, reserved +12, user_data +16, then 32 pointers at +24
// and their 32 uint32 generations at +280.
let tlsSize = 24 + 32 * 8 + 32 * 4 // 408
let errnoOffset = 8

let threadTls =
    new System.Threading.ThreadLocal<nativeint>(
        Func<nativeint>(fun () ->
            let block = Marshal.AllocHGlobal tlsSize
            Marshal.Copy(Array.zeroCreate<byte> tlsSize, 0, block, tlsSize)
            Marshal.WriteIntPtr(block, block) // self
            block))

/// The native caller cannot handle a managed exception or a null cell, so failure is fatal.
let tlsCallback offset =
    let callback =
        CurrentTls(fun _ ->
            try
                threadTls.Value + nativeint (offset: int)
            with error ->
                Environment.FailFast("PAL thread-local storage failed", error)
                0n)
    GCHandle.Alloc callback |> ignore
    callback

let getErrno = tlsCallback errnoOffset
let currentTls = tlsCallback 0

/// Without a display exporter, the default native window (0) has no matching config.
let rejectWindow display =
    let config = chooseConfig display
    let attributes = [| EGL_WIDTH; width; EGL_HEIGHT; height; EGL_NONE |]
    use p = fixed attributes
    let window = Egl.CreateWindowSurface(display, config, 0n, p)
    require $"eglCreateWindowSurface(no exporter): returned 0x{window:x}" (window = 0n)
    eglError "eglCreateWindowSurface(no exporter)" eglBadMatch
    eglError "eglCreateWindowSurface(no exporter): error not reset" EGL_SUCCESS

let rejectStale display context surface =
    let ok, _ = Egl.QuerySurface(display, surface, EGL_WIDTH)
    eglFails "eglQuerySurface(stale)" EGL_BAD_SURFACE ok
    Egl.DestroySurface(display, surface) |> eglFails "eglDestroySurface(stale)" EGL_BAD_SURFACE
    Egl.DestroyContext(display, context) |> eglFails "eglDestroyContext(stale)" EGL_BAD_CONTEXT
    // Both handles are stale and EGL does not order the two errors.
    let result = Egl.MakeCurrent(display, surface, surface, context)
    let error = Egl.GetError()
    require
        $"eglMakeCurrent(stale): returned {result}, error 0x{error:x}"
        (result = EGL_FALSE && (error = EGL_BAD_SURFACE || error = EGL_BAD_CONTEXT))
    rejectWindow display

/// Call once per process, after the loader has installed render authority.
let run (out: string) : unit =
    let reference = File.ReadAllBytes(Path.Combine(out, referenceName))
    let posix = NativeLibrary.Load(Path.Combine(out, "librbt_posix.so.1"))
    let table = backend.AddrOfPinnedObject()
    // rbt_pal_backend_t: complete before rbt_env_start, never written afterwards.
    Marshal.WriteIntPtr(table, 8, Marshal.GetFunctionPointerForDelegate getErrno)
    Marshal.WriteIntPtr(table, 16, Marshal.GetFunctionPointerForDelegate currentTls)
    let start = import<EnvStart> posix "rbt_env_start"
    let status = start.Invoke(table, 0L)
    require $"rbt_env_start returned {status}" (status = 0L)
    let egl: nativeint = NativeLibrary.Load(Path.Combine(out, RbtEglNative.LibraryName))
    let gles: nativeint = NativeLibrary.Load(Path.Combine(out, RbtGl2Native.LibraryName))
    PosixGl.bind posix egl gles // installs the binding assembly's only import resolver
    PosixGl.testNoContext gles

    let frames = scene (Some gles) rejectStale
    digest "RBT" frames
    require
        $"RBT differs from Mesa: {frames.Length} and {reference.Length} bytes"
        (frames = reference)
    printfn "RBT matches Mesa byte for byte"
