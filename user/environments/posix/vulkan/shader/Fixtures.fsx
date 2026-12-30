// Run through fixtures.sh, which supplies -I:$RBT_GPU_SRC for these loads.
#load "Core/Ir.fs" "Frontends/Glsl.fs" "Backends/SpirV.fs"

open System
open System.Buffers.Binary
open System.IO
open System.Text.RegularExpressions

let outDir, hostTest =
    match fsi.CommandLineArgs with
    | [| _; out; host |] -> out, host
    | _ -> failwith "usage: Fixtures.fsx OUT HOST_GPU_C_TEST_C"

let hostSource = File.ReadAllText hostTest

let unescape (literal: string) =
    Regex.Replace(literal, @"\\(.)", fun (m: Match) ->
        match m.Groups.[1].Value with
        | "n" -> "\n"
        | "t" -> "\t"
        | "r" -> "\r"
        | "\\" -> "\\"
        | "\"" -> "\""
        | "'" -> "'"
        | other -> failwithf "unsupported C escape \\%s in %s" other hostTest)

/// The value of `const char *NAME = "..." "...";`, adjacent literals joined.
let shaderSource (name: string) =
    let pattern =
        @"^[ \t]*const[ \t]+char[ \t]*\*[ \t]*" + Regex.Escape name
        + @"[ \t]*=(?:\s*""(?<lit>(?:[^""\\\r\n]|\\.)*)"")+\s*;"
    let found = Regex.Matches(hostSource, pattern, RegexOptions.Multiline)
    if found.Count <> 1 then
        failwithf "expected one %s declaration in %s, found %d" name hostTest found.Count
    found.[0].Groups.["lit"].Captures
    |> Seq.map (fun c -> unescape c.Value)
    |> String.concat ""

let orFail what result =
    match result with
    | Ok value -> value
    | Error message -> failwithf "%s: %s" what message

/// Find OpEntryPoint (15) and require the literal name "main".
let requireMain what (words: uint32[]) =
    let rec find i =
        if i >= words.Length then failwithf "%s: no OpEntryPoint" what
        let count = int (words.[i] >>> 16)
        if count = 0 then failwithf "%s: malformed SPIR-V" what
        if words.[i] &&& 0xffffu = 15u then i else find (i + count)
    let entry = find 5
    // "main" packed little-endian, then the word holding its terminator.
    if words.[entry + 3] <> 0x6e69616du || words.[entry + 4] <> 0u then
        failwithf "%s: entry point is not main" what

let emit what (shader: Gpu.Glsl.CompiledShader) =
    let words = Gpu.SpirV.emit shader.Kernel |> orFail (what + " SPIR-V")
    requireMain what words
    let bytes: byte[] = Array.zeroCreate (words.Length * 4)
    words |> Array.iteri (fun i word ->
        BinaryPrimitives.WriteUInt32LittleEndian(Span<byte>(bytes, i * 4, 4), word))
    bytes

let vertexSource = shaderSource "vs_src"
let fragmentSource = shaderSource "fs_src"

let vertex: Gpu.Glsl.CompiledShader =
    let options =
        { Gpu.Glsl.defaultOptions Gpu.Ir.Stage.Vertex with
            Gpu.Glsl.CompileOptions.ExplicitAttribLocations =Map.ofList [ "aPos", 0; "aCol", 1 ] }
    Gpu.Glsl.compile options vertexSource |> orFail "vs_src GLSL"

let varyings = vertex.Outputs |> List.map (fun o -> o.Name, o.Location) |> Map.ofList

let fragment: Gpu.Glsl.CompiledShader =
    let options =
        { Gpu.Glsl.defaultOptions Gpu.Ir.Stage.Fragment with
            Gpu.Glsl.CompileOptions.VaryingLocations = varyings }
    Gpu.Glsl.compile options fragmentSource |> orFail "fs_src GLSL"

for input in fragment.Inputs do
    if not (varyings.ContainsKey input.Name) then
        failwithf "fs_src input %s is not a vs_src output" input.Name

// Emit both before writing either, so a failure leaves no partial pair.
let vertexBytes = emit "vs_src" vertex
let fragmentBytes = emit "fs_src" fragment

Directory.CreateDirectory outDir |> ignore
File.WriteAllBytes(Path.Combine(outDir, "triangle.vert.spv"), vertexBytes)
File.WriteAllBytes(Path.Combine(outDir, "triangle.frag.spv"), fragmentBytes)
// The exact GLSL inputs, for the peer test. WriteAllText is UTF-8 without a BOM.
File.WriteAllText(Path.Combine(outDir, "triangle.vert.glsl"), vertexSource)
File.WriteAllText(Path.Combine(outDir, "triangle.frag.glsl"), fragmentSource)
