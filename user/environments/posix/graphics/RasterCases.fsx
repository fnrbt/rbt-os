// Primitive assembly, culling, depth and blending, compared with Mesa through the shipped P/Invokes.
// Call `mesa` / `run` after Consumer.mesa / Consumer.run in the same process: they select
// the libraries and validate the reference vendor.
#nowarn "9"
#load "Consumer.fsx"

open System.IO
open Microsoft.FSharp.NativeInterop
open Avalonia.RbtOs
open type Avalonia.RbtOs.RbtEglConstants
open type Avalonia.RbtOs.RbtGl2Constants
open Consumer

// Not a GLES2 enum.
let private bad = 0xFFFFu

let private rasterReference = "raster.rgba"
let private black = [| 0uy; 0uy; 0uy; 255uy |]
let private green = [| 0uy; 255uy; 0uy; 255uy |]
let private blue = [| 0uy; 0uy; 255uy; 255uy |]

let private chooseDepthConfig display =
    let sizes =
        [ EGL_RED_SIZE, 8; EGL_GREEN_SIZE, 8; EGL_BLUE_SIZE, 8; EGL_ALPHA_SIZE, 8
          EGL_DEPTH_SIZE, 32; EGL_STENCIL_SIZE, 0 ]
    let wanted =
        [| yield! [ EGL_SURFACE_TYPE; EGL_PBUFFER_BIT; EGL_RENDERABLE_TYPE; EGL_OPENGL_ES2_BIT ]
           for attribute, size in sizes do
               yield attribute
               yield size
           yield EGL_NONE |]
    let configs: nativeint[] = Array.zeroCreate 256
    use wantedPtr = fixed wanted
    use configsPtr = fixed configs
    let ok, count = Egl.ChooseConfig(display, wantedPtr, configsPtr, configs.Length)
    eglOk "eglChooseConfig(depth)" ok
    require $"eglChooseConfig(depth): count {count}" (count > 0 && count <= configs.Length)
    let exact config =
        let get = configAttribute display config
        List.forall (fun (attribute, size) -> get attribute = size) sizes
        && get EGL_SURFACE_TYPE &&& EGL_PBUFFER_BIT <> 0
        && get EGL_RENDERABLE_TYPE &&& EGL_OPENGL_ES2_BIT <> 0
    match Array.tryFind exact configs.[.. count - 1] with
    | Some config -> config
    | None -> failwith "eglChooseConfig: no RGBA8 ES2 pbuffer config with 32-bit depth"

/// Interleaved position and color.
let private vertex z (color: byte[]) (x, y) =
    Array.append [| x; y; z; 1.0f |] (Array.map (fun c -> float32 c / 255.0f) color)

/// Runs a draw with the vertices bound from index 1, behind a white decoy.
/// The caller checks the GL error.
let private withVertices (vertices: float32[] list) (draw: unit -> unit) : unit =
    let data = Array.concat (vertex 0.0f (Array.create 4 255uy) (0.0f, 0.0f) :: vertices)
    use p = fixed data
    let address = NativePtr.toNativeInt p
    Gl.VertexAttribPointer(0u, 4, GL_FLOAT, GL_FALSE, 32, address)
    Gl.VertexAttribPointer(1u, 4, GL_FLOAT, GL_FALSE, 32, address + 16n)
    Gl.EnableVertexAttribArray 0u
    Gl.EnableVertexAttribArray 1u
    draw ()
    // Disable the arrays before the memory is unpinned.
    Gl.DisableVertexAttribArray 0u
    Gl.DisableVertexAttribArray 1u

let private submit mode count (vertices: float32[] list) =
    withVertices vertices (fun () -> Gl.DrawArrays(mode, 1, count))

let private drawAll what mode vertices =
    submit mode (List.length vertices) vertices
    glOk what

/// Left and right quarters in one strip, joined by degenerates as in es2gears. The left
/// part has five vertices, so the right BL has strip index 7 and the right quarter winds
/// clockwise: parity does not restart after a degenerate.
let private quarters left right =
    let l = vertex 0.0f left
    let r = vertex 0.0f right
    [ l (-1.0f, -1.0f); l (-0.5f, -1.0f); l (-1.0f, 1.0f); l (-0.5f, 1.0f); l (-0.5f, 1.0f)
      l (-0.5f, 1.0f); r (0.5f, -1.0f)
      r (0.5f, -1.0f); r (1.0f, -1.0f); r (0.5f, 1.0f); r (1.0f, 1.0f) ]

let private strip what left right = quarters left right |> drawAll what GL_TRIANGLE_STRIP

let private fan what color =
    [ -1.0f, -1.0f; 1.0f, -1.0f; 1.0f, 1.0f; -1.0f, 1.0f ]
    |> List.map (vertex 0.0f color)
    |> drawAll what GL_TRIANGLE_FAN

let private quad what z color =
    [ -1.0f, -1.0f; 1.0f, -1.0f; 1.0f, 1.0f; -1.0f, -1.0f; 1.0f, 1.0f; -1.0f, 1.0f ]
    |> List.map (vertex z color)
    |> drawAll what GL_TRIANGLES

/// Two full-width indexed lines through pixel row centers; the fifth vertex has no partner.
let private rowLines what row0 row1 color =
    let center (row: int) : float32 = 2.0f * (float32 row + 0.5f) / float32 height - 1.0f
    let vertices =
        [ -1.0f, center row0; 1.0f, center row0
          -1.0f, center row1; 1.0f, center row1
          0.0f, 1.0f ]
        |> List.map (vertex 0.0f color)
    let indices: uint16[] = [| 1us; 2us; 3us; 4us; 5us |]
    use p = fixed indices
    let address = NativePtr.toNativeInt p
    withVertices vertices (fun () ->
        Gl.DrawElements(GL_LINES, indices.Length, GL_UNSIGNED_SHORT, address))
    glOk what

let private solid (color: byte[]) (_: int) (_: int) = color

/// The quarters cover columns 0-7 and 24-31.
let private sides (left: byte[]) (right: byte[]) x (_: int) =
    if x < 8 then left elif x >= 24 then right else black

let private rasterScene () : byte[] =
    let display = Egl.GetDisplay 0n |> eglHandle "eglGetDisplay"
    let ok, _, _ = Egl.Initialize display
    eglOk "eglInitialize" ok
    Egl.BindAPI EGL_OPENGL_ES_API |> eglOk "eglBindAPI"
    let config = chooseDepthConfig display
    let context = createContext display config
    let surface = createSurface display config
    Egl.MakeCurrent(display, surface, surface, context) |> eglOk "eglMakeCurrent"
    let program = linkValid varyingVertex varyingFragment [ "pos", 0u; "color", 1u ]
    Gl.UseProgram program
    Gl.ClearColor(0.0f, 0.0f, 0.0f, 1.0f)
    glOk "raster setup"

    let frames = ResizeArray<byte[]>()
    let check what expected = frames.Add(capture what 0 0 width height expected)
    let clear mask =
        Gl.Clear mask
        glOk "glClear"
    /// The call must raise exactly this error and leave the frame alone.
    let rejects what error expected (call: unit -> unit) =
        call ()
        glFails what error
        check what expected

    // ---- winding and culling; each later draw also proves that rejected calls kept the state
    clear GL_COLOR_BUFFER_BIT
    check "black" (solid black)
    Gl.Enable GL_CULL_FACE
    glOk "enable culling"
    rejects "glFrontFace(bad)" GL_INVALID_ENUM (solid black) (fun () -> Gl.FrontFace bad)
    rejects "glCullFace(bad)" GL_INVALID_ENUM (solid black) (fun () -> Gl.CullFace bad)
    rejects "glEnable(bad)" GL_INVALID_ENUM (solid black) (fun () -> Gl.Enable bad)
    rejects "glDisable(bad)" GL_INVALID_ENUM (solid black) (fun () -> Gl.Disable bad)
    strip "default culling" red green
    check "CCW front, BACK culled" (sides red black)

    Gl.FrontFace GL_CW
    glOk "glFrontFace(CW)"
    rejects "glFrontFace(bad) after CW" GL_INVALID_ENUM (sides red black) (fun () -> Gl.FrontFace bad)
    strip "CW culling" blue green // a blue left quarter would mean it was not culled
    check "CW front, BACK culled" (sides red green)

    let both = sides red green
    Gl.ClearColor(0.0f, 0.0f, 1.0f, 1.0f)
    rejects "glClear(bad mask)" GL_INVALID_VALUE both (fun () -> Gl.Clear(GL_COLOR_BUFFER_BIT ||| 1u))
    Gl.ClearColor(0.0f, 0.0f, 0.0f, 1.0f)
    rejects "glDrawArrays(bad mode)" GL_INVALID_ENUM both (fun () -> submit bad 11 (quarters blue blue))
    rejects "glDrawArrays(count -1)" GL_INVALID_VALUE both (fun () ->
        submit GL_TRIANGLE_STRIP -1 (quarters blue blue))

    clear GL_COLOR_BUFFER_BIT
    Gl.CullFace GL_FRONT
    glOk "glCullFace(FRONT)"
    rejects "glCullFace(bad) after FRONT" GL_INVALID_ENUM (solid black) (fun () -> Gl.CullFace bad)
    strip "FRONT culling" red green
    check "CW front, FRONT culled" (sides red black)
    Gl.CullFace GL_FRONT_AND_BACK
    strip "FRONT_AND_BACK culling" blue green
    check "FRONT_AND_BACK culled" (sides red black)

    // Lines are exempt from culling; depth testing and blending are still disabled here.
    clear GL_COLOR_BUFFER_BIT
    let row0, row1 = height / 4, height / 2
    rowLines "GL_LINES" row0 row1 green
    check "GL_LINES ignores culling" (fun _ y -> if y = row0 || y = row1 then green else black)

    // Three edges of a box, open at the bottom; the loop must close to its own first vertex, not
    // the decoy. Only the central columns are read, since endpoint ownership may vary.
    clear GL_COLOR_BUFFER_BIT
    let left, right, bottom, top = 3, width - 4, 5, height - 6
    let box what mode color =
        let ndc (pixel: int) (size: int) : float32 = 2.0f * (float32 pixel + 0.5f) / float32 size - 1.0f
        [ left, bottom; left, top; right, top; right, bottom ]
        |> List.map (fun (x, y) -> vertex 0.0f color (ndc x width, ndc y height))
        |> drawAll what mode
    let checkCenter what expected = frames.Add(capture what 6 0 (width - 12) height expected)
    box "GL_LINE_STRIP" GL_LINE_STRIP red
    checkCenter "GL_LINE_STRIP stays open" (fun _ y -> if y = top then red else black)
    box "GL_LINE_LOOP" GL_LINE_LOOP green
    checkCenter "GL_LINE_LOOP closes" (fun _ y -> if y = top || y = bottom then green else black)

    Gl.Disable GL_CULL_FACE
    fan "fan" blue
    check "fan without culling" (solid blue)
    Gl.CullFace GL_BACK
    glOk "restore BACK"

    // ---- depth
    Gl.Enable GL_DEPTH_TEST
    Gl.ClearDepthf 1.0f
    clear (GL_COLOR_BUFFER_BIT ||| GL_DEPTH_BUFFER_BIT)
    check "color and depth clear" (solid black)
    rejects "glDepthFunc(bad)" GL_INVALID_ENUM (solid black) (fun () -> Gl.DepthFunc bad)
    quad "near" -0.5f red
    check "near" (solid red)
    quad "far" 0.5f green
    check "far behind near" (solid red)

    clear GL_COLOR_BUFFER_BIT
    quad "far after color clear" 0.5f green
    check "color clear keeps depth" (solid black)
    quad "nearer" -0.75f blue
    check "nearer" (solid blue)

    Gl.ClearDepthf 0.5f
    clear GL_DEPTH_BUFFER_BIT
    check "depth clear keeps color" (solid blue)
    quad "far after depth clear" 0.5f green
    check "far behind cleared depth" (solid blue)

    Gl.DepthFunc GL_EQUAL
    glOk "glDepthFunc(EQUAL)"
    rejects "glDepthFunc(bad) after EQUAL" GL_INVALID_ENUM (solid blue) (fun () -> Gl.DepthFunc bad)
    quad "EQUAL nearer" -0.5f red
    check "EQUAL rejects nearer" (solid blue)
    quad "EQUAL same" 0.0f green
    check "EQUAL passes cleared depth" (solid green)

    Gl.Disable GL_DEPTH_TEST
    quad "untested" 0.5f red
    check "disabled depth passes" (solid red)
    Gl.Enable GL_DEPTH_TEST
    quad "EQUAL again" 0.0f blue
    check "disabled depth did not write" (solid blue)

    Gl.ClearDepthf -1.0f
    clear GL_DEPTH_BUFFER_BIT
    Gl.DepthFunc GL_LESS
    quad "LESS after negative clear" -0.5f red
    check "negative clear rejects LESS" (solid blue)
    Gl.DepthFunc GL_EQUAL
    quad "EQUAL at the near plane" -1.0f green
    check "negative clear clamps to zero" (solid green)

    // ---- depth mask: it gates clears and draws alike
    Gl.DepthMask GL_TRUE
    Gl.ClearDepthf 0.5f
    clear GL_DEPTH_BUFFER_BIT
    Gl.DepthMask GL_FALSE
    Gl.ClearDepthf 0.0f
    clear GL_DEPTH_BUFFER_BIT
    Gl.DepthFunc GL_LESS
    quad "masked LESS" -0.5f red
    check "masked clear keeps depth" (solid red)
    Gl.DepthMask GL_TRUE
    Gl.DepthFunc GL_EQUAL
    quad "EQUAL after masked draw" 0.0f blue
    check "masked draw did not write depth" (solid blue)
    clear GL_DEPTH_BUFFER_BIT
    quad "EQUAL after unmasked clear" -1.0f green
    check "restored mask clears depth" (solid green)
    Gl.Disable GL_DEPTH_TEST

    // ---- blending; each rejected pair has one valid half that would change the next frame
    let translucentRed = [| 255uy; 0uy; 0uy; 51uy |]
    clear GL_COLOR_BUFFER_BIT
    Gl.Enable GL_BLEND
    Gl.BlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA)
    glOk "glBlendFunc(alpha)"
    rejects "glBlendFunc(bad source)" GL_INVALID_ENUM (solid black) (fun () -> Gl.BlendFunc(bad, GL_ONE))
    rejects "glBlendFunc(bad destination)" GL_INVALID_ENUM (solid black) (fun () -> Gl.BlendFunc(GL_ONE, bad))
    quad "alpha blend" 0.0f translucentRed
    check "alpha blend over black" (solid [| 51uy; 0uy; 0uy; 214uy |])
    Gl.BlendFunc(GL_ONE, GL_ONE)
    quad "additive blend" 0.0f green
    let accumulated = solid [| 51uy; 255uy; 0uy; 255uy |]
    check "additive blend accumulates and saturates" accumulated
    Gl.BlendFunc(GL_ZERO, GL_ONE)
    quad "ZERO/ONE blend" 0.0f blue
    check "ZERO/ONE keeps the destination" accumulated
    Gl.Disable GL_BLEND
    quad "unblended" 0.0f translucentRed // ZERO/ONE is still set, so blending would hide this
    check "disabled blending replaces" (solid translucentRed)

    Gl.UseProgram 0u
    Gl.DeleteProgram program
    glOk "delete raster program"
    Egl.MakeCurrent(display, 0n, 0n, 0n) |> eglOk "eglMakeCurrent(none)"
    Egl.DestroySurface(display, surface) |> eglOk "eglDestroySurface"
    Egl.DestroyContext(display, context) |> eglOk "eglDestroyContext"
    Egl.Terminate display |> eglOk "eglTerminate"
    Array.concat frames

let mesa (out: string) : unit =
    let frames = rasterScene ()
    File.WriteAllBytes(Path.Combine(out, rasterReference), frames)
    digest "Mesa raster" frames

let run (out: string) : unit =
    let reference = File.ReadAllBytes(Path.Combine(out, rasterReference))
    let frames = rasterScene ()
    digest "RBT raster" frames
    require
        $"RBT raster differs from Mesa: {frames.Length} and {reference.Length} bytes"
        (frames = reference)
    printfn "RBT raster matches Mesa byte for byte"
