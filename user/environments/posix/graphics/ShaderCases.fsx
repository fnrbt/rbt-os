// dotnet fsi --quiet --noninteractive -I:<rbt-gpu>/src ShaderCases.fsx
// Compiles GLSL ES with PosixShaders and executes the resulting RGIR in the software device.
#load "Core/Ir.fs" "Core/IrBinary.fs" "Core/Device.fs"
#load "Software/Memory.fs" "Software/Shader.fs" "Software/Execution.fs"
#load "Render/Portable.fs" "Shaders.fs"

open System
open System.IO
open System.Numerics
open System.Text.RegularExpressions
open Rbt.Gpu.Device
open Rbt.Gpu.Software

let private check name ok = if not ok then failwithf "FAILED: %s" name

let private near name count (expected: Vector4) (actual: Vector4) =
    for i = 0 to count - 1 do
        // Written so that NaN fails.
        if not (abs (actual[i] - expected[i]) <= 1e-5f * max 1f (abs expected[i])) then
            failwithf "FAILED: %s[%d]: expected %O, got %O" name i expected actual

/// The adjacent (C) or added (C#) string literals assigned after `anchor`.
let private shaderText file (anchor: string) =
    let text = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "..", file))
    let literal = "\"((?:[^\"\\\\]|\\\\.)*)\""
    let m = Regex.Match(text, Regex.Escape anchor + @"\s*(?:" + literal + @"[\s+]*)+;")
    check (file + ": " + anchor) m.Success
    String.Join("", [ for l in Regex.Matches(m.Value, literal) -> Regex.Unescape l.Groups[1].Value ])

let private compile vertex source =
    match PosixShaders.compile vertex source with
    | Some code -> code
    | Option.None -> failwithf "FAILED: rejected valid shader:\n%s" source

let private link vertexSource fragmentSource =
    let v, f = compile true vertexSource, compile false fragmentSource
    match PosixShaders.linkUniforms v f with
    | Some u -> v, f, u
    | Option.None -> failwithf "FAILED: rejected valid uniforms:\n%s\n%s" vertexSource fragmentSource

let private entry (u: PosixShaders.Uniforms) name =
    match u.Entries |> Array.tryFind (fun e -> e.Name = name) with
    | Some e -> e
    | Option.None -> failwithf "FAILED: no uniform %s" name

let private set (u: PosixShaders.Uniforms) name (values: float32[]) =
    let e = entry u name
    let words = values |> Array.map BitConverter.SingleToInt32Bits
    if e.VertexOffset >= 0 then Array.blit words 0 u.Vertex e.VertexOffset words.Length
    if e.FragmentOffset >= 0 then Array.blit words 0 u.Fragment e.FragmentOffset words.Length

let private vec (v: Vector4) = [| v.X; v.Y; v.Z; v.W |]
let private xyz (v: Vector4) = Vector3(v.X, v.Y, v.Z)

// OpenGL's column-major order is Numerics' row order, so M * v is Vector4.Transform(v, m).
let private mat (m: Matrix4x4) = [| for r in 0 .. 3 do for c in 0 .. 3 -> m[r, c] |]

/// Execute one lane per element, each with its own inputs.
let private run (code: PosixShaders.Code) (u: PosixShaders.Uniforms) image (inputs: Vector4[][]) =
    let kernel = match Gpu.IrBinary.decode code.Kernel with Ok k -> k | Error e -> failwithf "FAILED: %s" e
    let shader = Shader.compile kernel
    let slice (words: int[]) : Memory.Slice =
        let bytes = Array.zeroCreate<byte> (4 * words.Length)
        Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length)
        { Bytes = bytes; Start = 0; Size = bytes.Length }
    let bindings = Memory.Bindings()
    bindings[struct (0, 0)] <- Memory.Resource.Storage(slice u.Vertex)
    bindings[struct (0, 1)] <- Memory.Resource.Storage(slice u.Fragment)
    let sampler : SamplerDescriptor =
        { AddressModeU = ClampToEdge; AddressModeV = ClampToEdge; AddressModeW = ClampToEdge
          MagFilter = Nearest; MinFilter = Nearest; MipmapFilter = Nearest; MaxAnisotropy = 1f; Compare = Option.None }
    image |> Option.iter (fun (i: Memory.Image) -> bindings[struct (0, 2)] <- Memory.Resource.Texture(i, Some sampler))
    let lanes = inputs |> Array.map (fun values ->
        let lane = Execution.Lane shader
        Array.blit values 0 lane.Inputs 0 lane.Inputs.Length
        lane)
    Execution.run shader bindings (slice [||]) lanes
    lanes

let private vertex code u a b = let lane = (run code u Option.None [| [| a; b |] |]).[0] in lane.Position, lane.Outputs.[0]
let private fragment code u varying = let lane = (run code u Option.None [| [| varying |] |]).[0] in lane.Outputs.[0]
let private clip (p: Vector4) = Vector4(p.X, -p.Y, (p.Z + p.W) / 2f, p.W)
let private m = Matrix4x4(2f, 3f, 5f, 7f, 11f, 13f, 17f, 19f, 23f, 29f, 31f, 37f, 41f, 43f, 47f, 53f)
let private color = Vector4(0.25f, 0.5f, 0.75f, 0.5f)

let private demo () =
    let file = "gpu-c/demos/gles_3d_demo.c"
    let v, f, u = link (shaderText file "g_vs_src =") (shaderText file "g_fs_src =")
    check "demo names" (v.Position = "aPos" && v.Color = "aCol" && v.Varying = "vCol" && f.Varying = "vCol")
    check "demo sizes" (v.VaryingSize = 4 && f.VaryingSize = 4 && u.TextureUnit = 0)
    set u "uMvp" (mat m)
    let position, varying = vertex v u (Vector4(1f, -2f, 3f, 0.5f)) color
    near "demo position" 4 (Vector4(69.5f, -85.5f, 97f, 106.5f)) position // M * v = 69.5, 85.5, 87.5, 106.5
    near "demo varying" 4 color varying
    let texels = [| 255; 0; 0; 255;  0; 128; 64; 255;  51; 102; 204; 153;  255; 255; 0; 0 |]
    let image : Memory.Image = { Width = 2; Height = 2; Format = RGBA8Unorm; Data = Array.map byte texels }
    // A quad whose lanes each hit the center of one texel.
    let quad = [| for y in 0 .. 1 do for x in 0 .. 1 -> Vector4(0.25f + 0.5f * float32 x, 0.25f + 0.5f * float32 y, 0.6f, 0.8f) |]
    let lanes = run f u (Some image) (quad |> Array.map Array.singleton)
    for i = 0 to 3 do
        let t = Vector4(float32 texels[4*i], float32 texels[4*i+1], float32 texels[4*i+2], float32 texels[4*i+3])
        near (sprintf "demo texel %d" i) 4 (quad[i] * t / 255f) lanes[i].Outputs[0]

let private gears () =
    let file = "gpu-c/demos/upstream/es2gears.c"
    let v, f, u = link (shaderText file "vertex_shader[] =") (shaderText file "fragment_shader[] =")
    check "gears names" (v.Position = "position" && v.Color = "normal" && v.Varying = "Color" && u.TextureUnit = -1)
    let normalMatrix = Matrix4x4(1f, 0.5f, 0f, 0f, -0.25f, 2f, 0.5f, 0f, 0f, -1f, 1.5f, 0f, 0.125f, -0.25f, 0.5f, 1f)
    let material = Vector4(0.8f, 0.1f, 0.4f, 0.5f)
    set u "ModelViewProjectionMatrix" (mat m)
    set u "NormalMatrix" (mat normalMatrix)
    set u "MaterialColor" (vec material)
    let point, normal = Vector4(-1f, 2f, 0.5f, 1f), Vector4(-0.6f, 0.3f, -0.8f, 1f)
    let shade (light: Vector3) =
        set u "LightSourcePosition" (vec (Vector4(light, 0f)))
        // The shader takes vec3 attributes and must supply w = 1 itself.
        let position, lit = vertex v u (Vector4(xyz point, 9f)) (Vector4(xyz normal, 9f))
        near "gears position" 4 (clip (Vector4.Transform(point, m))) position
        near "gears fragment" 4 lit (fragment f u lit)
        lit
    let light = Vector3(-1f, 2f, -3f)
    let diffuse = Vector3.Dot(Vector3.Normalize(xyz (Vector4.Transform(normal, normalMatrix))), Vector3.Normalize light)
    check "gears light faces the normal" (diffuse > 0.5f)
    near "gears lit" 4 (Vector4((0.2f + diffuse) * xyz material, 0.5f)) (shade light)
    near "gears unlit" 4 (Vector4(0.16f, 0.02f, 0.08f, 0.5f)) (shade (-light)) // max leaves only ambient

let private avalonia () =
    let file = "avalonia/Avalonia.RbtOs/RbtGl3DControl.cs"
    let v, f, u = link (shaderText file "VertexShaderSrc =") (shaderText file "FragmentShaderSrc =")
    set u "uMvp" (mat m)
    set u "uTint" [| 0.5f; 2f; -1f; 0.25f |]
    check "tint is fragment only" ((entry u "uTint").VertexOffset = -1 && (entry u "uMvp").FragmentOffset = -1)
    let p = Vector4(-3f, 1f, 2f, 1f)
    let position, varying = vertex v u p color
    near "avalonia position" 4 (clip (Vector4.Transform(p, m))) position
    near "avalonia tint" 4 (Vector4(0.125f, 1f, -0.75f, 0.125f)) (fragment f u varying)

let private renamed () =
    let v, f, u =
        link "attribute vec4 spot; attribute vec3 hue; uniform mat4 xf; uniform vec4 tune; varying vec3 blend;
              void main() {
                vec3 k = hue.zyx * 2.0 - tune.wzy / 4.0 + 1.0;
                float s = -dot(spot.xy, tune.yx) + 8.0 - tune.x - tune.y / tune.z / 2.0;
                blend = -k + s;
                gl_Position = xf * (spot.yxzw + vec4(tune.xy, 0.0, 0.0));
              }"
             "precision mediump float; varying vec3 blend; uniform vec4 bias; uniform vec4 tune;
              void main() {
                vec3 rgb = blend.bgr * tune.xyz + bias.rgb;
                vec4 q = vec4(rgb, 1.0 - -bias.a * tune.w);
                gl_FragColor = q.abgr;
              }"
    let tune = entry u "tune"
    check "shared uniform" (tune.VertexOffset >= 0 && tune.FragmentOffset >= 0 && tune.VertexOffset <> tune.FragmentOffset)
    check "shared uniform has one entry" ((u.Entries |> Array.filter (fun e -> e.Name = "tune")).Length = 1)
    check "renamed interface" (v.Position = "spot" && v.Color = "hue" && f.Varying = "blend" && v.VaryingSize = 3 && f.VaryingSize = 3)
    set u "xf" (mat m)
    set u "tune" [| 2f; 3f; 4f; 8f |]
    set u "bias" [| 0.5f; -1f; 0.25f; 0.5f |]
    let position, blend = vertex v u (Vector4(1f, 2f, -1f, 1f)) (Vector4(0.5f, -0.25f, 0.75f, 9f))
    near "renamed position" 4 (clip (Vector4.Transform(Vector4(4f, 4f, -1f, 1f), m))) position
    near "renamed varying" 3 (Vector4(-1.875f, -0.875f, -2.625f, 0f)) blend // k = .5, -.5, 1.25; s = -1.375
    near "renamed color" 4 (Vector4(5f, -7.25f, -3.625f, -4.75f)) (fragment f u blend)

let private oriented () =
    let v, _, u =
        link "attribute vec4 p; attribute vec4 a; uniform mat4 xf; uniform vec4 tune; varying vec4 c;
              void main() { c = a * tune; gl_Position = xf * p; }"
             "precision mediump float; varying vec4 c; uniform vec4 tune; void main() { gl_FragColor = c * tune; }"
    let tune = Vector4(2f, 3f, 4f, 8f)
    set u "xf" (mat m)
    set u "tune" (vec tune)
    let active () = [| for name, size in [ "xf", 16; "tune", 4 ] -> Array.sub u.Vertex (entry u name).VertexOffset size |]
    let values, screen, fragmentWords = active (), Array.copy u.Vertex, Array.copy u.Fragment
    let p = Vector4(1f, -2f, 3f, 0.5f)
    let gl = Vector4.Transform(p, m)
    let draw name ySign =
        // `run` copies the uniform words to fresh bytes, so the same code sees each orientation.
        let position, varying = vertex v u p color
        near (name + " position") 4 (Vector4(gl.X, ySign * gl.Y, (gl.Z + gl.W) / 2f, gl.W)) position
        near (name + " varying") 4 (color * tune) varying
        check (name + " active uniforms") (active () = values && u.Fragment = fragmentWords)
    draw "default orientation" -1f
    PosixShaders.orient u true
    check "framebuffer orientation is in the vertex UBO" (u.Vertex <> screen)
    draw "framebuffer orientation" 1f
    PosixShaders.orient u false
    check "screen orientation is restored" (u.Vertex = screen)
    draw "screen orientation" -1f

let private rejected () =
    let vs decl value = "attribute vec4 p; attribute vec4 a; varying vec4 c;" + decl + "void main() { c = a; gl_Position = " + value + "; }"
    let fs decl body = "precision mediump float; varying vec4 c;" + decl + "void main() { " + body + " }"
    let nested n = fs "" ("gl_FragColor = " + String.replicate n "(" + "c" + String.replicate n ")" + ";")
    for good in [ fs "" "gl_FragColor = c;"; nested 4; fs "uniform sampler2D s;" "gl_FragColor = texture2D(s, c.xy);" ] do
        compile false good |> ignore
    for name, bad in
        [ "narrow output", fs "" "gl_FragColor = c.xyz;"
          "narrow local", fs "" "vec3 v = c; gl_FragColor = vec4(v, 1.0);"
          "vector as float", fs "" "float v = c; gl_FragColor = c * v;"
          "operand widths", fs "" "gl_FragColor = c + c.xyz;"
          "dot widths", fs "" "gl_FragColor = c * dot(c, c.xyz);"
          "short constructor", fs "" "gl_FragColor = vec4(c.xyz);"
          "long constructor", fs "" "gl_FragColor = vec4(c, 1.0);"
          "mixed swizzle", fs "" "gl_FragColor = c.xgba;"
          "long swizzle", fs "" "gl_FragColor = c.xyzwx;"
          "swizzle range", fs "" "vec2 v = c.xy; gl_FragColor = v.xyzz;"
          "undeclared name", fs "" "gl_FragColor = d;"
          "texture of a vector", fs "" "gl_FragColor = texture2D(c, c.xy);"
          "texture coordinate width", fs "uniform sampler2D s;" "gl_FragColor = texture2D(s, c);"
          "parenthesis depth", nested 10000
          "decrement of a varying", fs "" "gl_FragColor = --c;" ] do
        check ("accepted " + name) (PosixShaders.compile false bad).IsNone
    // Spaced signs are separate unary operators, folded in one pass without recursion.
    for signs, expected in [ 10000, color; 9999, -color ] do
        let _, f, u = link (vs "" "p") (fs "" ("gl_FragColor = " + String.replicate signs "- " + "c;"))
        near (sprintf "%d unary minus signs" signs) 4 expected (fragment f u color)
    let vertexCode = compile true (vs "uniform mat4 tone;" "tone * p")
    check "accepted mat4 * vec3" (PosixShaders.compile true (vs "uniform mat4 tone;" "tone * p.xyz")).IsNone
    let conflicting = compile false (fs "uniform vec4 tone;" "gl_FragColor = c * tone;")
    check "accepted conflicting uniform types" (PosixShaders.linkUniforms vertexCode conflicting).IsNone

demo ()
gears ()
avalonia ()
renamed ()
oriented ()
rejected ()
printfn "ShaderCases: all passed"
