// dotnet fsi user/gpu-worker/test_dxbc.fsx
// Raw FXC vertex shaders must come out with D3D's +Y up on the worker's devices.
#load "../../../rbt-gpu/src/Core/Ir.fs" "../../../rbt-gpu/src/Core/IrBinary.fs" "../../../rbt-gpu/src/Core/Device.fs"
#load "../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../rbt-gpu/tests/DxbcFixtures.fsx"
#load "../../../rbt-gpu/src/Software/Memory.fs" "../../../rbt-gpu/src/Software/Shader.fs" "../../../rbt-gpu/src/Software/Execution.fs" "../../../rbt-gpu/src/Software/Raster.fs" "../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../rbt-gpu/src/Render/Protocol.fs" "../../../rbt-gpu/src/Render/Codec.fs"
#load "../../../rbt-gpu/src/Backends/Virgl.fs"
#load "Dxbc.fs"

open System
open System.Numerics
open Gpu.Ir
open Rbt.Gpu.Device
open Rbt.Gpu.Software
open Rbt.Gpu.Software.Memory
open Rbt.Gpu.Software.Execution

let ok = function Ok x -> x | Error e -> failwith e
let equal what expected actual =
    if actual <> expected then failwithf "%s: expected %A; got %A" what expected actual

let raw bytes = Gpu.DxbcReader.decodeBytes bytes |> ok
let worker bytes = Dxbc.decode bytes |> ok

// --- shader execution ---------------------------------------------------------

/// colorVertex with its body repeated: if_nz v0.x { body; ret } body; ret.
let branched =
    let source = DxbcFixtures.colorVertex
    let bytes (words: uint32 list) =
        words |> List.toArray |> Array.collect (fun (w: uint32) -> BitConverter.GetBytes w)
    let bodyBytes = 44 // Two five-word movs and a ret.
    let body = source[source.Length - bodyBytes ..]
    let head = source[.. source.Length - bodyBytes - 1]
    let blob = Array.concat [ head; bytes [ 0x0304001fu; 0x0010100au; 0u ]; body; bytes [ 0x01000015u ]; body ]
    let grown = blob.Length - source.Length
    let patch offset amount =
        BitConverter.GetBytes(BitConverter.ToInt32(blob, offset) + amount).CopyTo(blob, offset)
    let code = BitConverter.ToInt32(source, 40) // SHEX is the last of the three chunks.
    patch 24 grown              // Container size.
    patch (code + 4) grown      // Chunk size.
    patch (code + 12) (grown / 4) // Token count.
    blob

let internal execute (kernel: Kernel) (position: Vector4) (color: Vector4) =
    let shader = Shader.compile kernel
    let lane = Lane shader
    lane.Inputs[0] <- position
    lane.Inputs[1] <- color
    run shader (Bindings()) Unchecked.defaultof<Slice> [| lane |]
    lane.Position, lane.Outputs[1]

let testExecution () =
    let color = Vector4(0.1f, 0.2f, 0.3f, 0.4f)
    for name, blob in [ "straight", DxbcFixtures.colorVertex; "branched", branched ] do
        let kernel = worker blob
        for p in [ Vector4(1f, 2f, 3f, 4f); Vector4(0f, -5f, 6f, 7f) ] do // x selects the branch.
            equal (name + " raw") (p, color) (execute (raw blob) p color)
            equal (name + " flipped") (Vector4(p.X, -p.Y, p.Z, p.W), color) (execute kernel p color)
        // Survives the canonical encoding, and is expressible on VirGL.
        let encoded = Gpu.IrBinary.encode kernel
        equal (name + " round trip") encoded (Gpu.IrBinary.decode encoded |> ok |> Gpu.IrBinary.encode)
        Gpu.Virgl.emitTgsi kernel |> ok |> ignore
    printfn "PASS: only SV_Position.y is negated, on every return path"

let testOtherStages () =
    for name, blob in [ "pixel", DxbcFixtures.pixel; "colorPixel", DxbcFixtures.colorPixel
                        "sampled", DxbcFixtures.sampled; "compute", DxbcFixtures.compute; "clear", DxbcFixtures.clear ] do
        equal name (Gpu.IrBinary.encode (raw blob)) (Gpu.IrBinary.encode (worker blob))
    match Dxbc.decode (Array.take 100 DxbcFixtures.colorVertex) with
    | Error _ -> ()
    | Ok _ -> failwith "truncated DXBC was accepted"
    printfn "PASS: pixel and compute shaders are unchanged, malformed DXBC is rejected"

// --- raw D3D9 bytecode through the command stream -------------------------------

let tokens (words: uint32 list) =
    words |> List.toArray |> Array.collect (fun (w: uint32) -> BitConverter.GetBytes w)

// Assembled by hand from the D3D9 token format, not by our own tools.
let d3d9Vertex =
    tokens [ 0xFFFE0200u                            // vs_2_0
             0x0200001Fu; 0x80000000u; 0x900F0000u  // dcl_position0 v0
             0x02000001u; 0xC00F0000u; 0x90E40000u  // mov oPos, v0
             0x0000FFFFu ]                          // end

let d3d9Pixel =
    tokens [ 0xFFFF0300u                            // ps_3_0
             0x05000051u; 0xA00F0000u               // def c0, 0.25, 0.5, 0.75, 1
             0x3E800000u; 0x3F000000u; 0x3F400000u; 0x3F800000u
             0x02000001u; 0x800F0800u; 0xA0E40000u  // mov oC0, c0
             0x0000FFFFu ]                          // end

/// RGCS stream of CreateShaderModule commands with handles 1, 2, ...
/// Written by hand because Codec.encode refuses to emit anything but RGIR.
let shaderFrame (blobs: byte[] list) =
    use stream = new System.IO.MemoryStream()
    use w = new System.IO.BinaryWriter(stream)
    w.Write "RGCS"B
    w.Write 1us // version
    w.Write 0us // flags
    w.Write blobs.Length
    blobs |> List.iteri (fun i blob ->
        let label = "d3d9"B
        w.Write 0x000Cus
        w.Write(uint64 (i + 1))
        w.Write blob.Length
        w.Write blob
        w.Write label.Length
        w.Write label)
    w.Flush()
    stream.ToArray()

let testD3D9Stream () =
    let decodeRaw blobs = shaderFrame blobs |> Rbt.Gpu.Render.Codec.decodeWithDxbc Dxbc.decode
    let decodeStrict blobs = shaderFrame blobs |> Rbt.Gpu.Render.Codec.decode
    let kernels =
        decodeRaw [ d3d9Vertex; d3d9Pixel ] |> ok
        |> Array.mapi (fun i command ->
            match command with
            | Rbt.Gpu.Render.Protocol.Command.CreateShaderModule(handle, { Source = IrKernel kernel; Label = label }) ->
                equal "shader handle" (uint64 (i + 1)) handle.Id
                equal "shader label" "d3d9" label
                Validate.kernel kernel |> ok
                kernel
            | other -> failwithf "expected an IR shader module; got %A" other)
    equal "shader count" 2 kernels.Length
    let vertex, pixel = kernels[0], kernels[1]
    equal "vs_2_0 stage" true (vertex.Stage = Stage.Vertex)
    equal "ps_3_0 stage" true (pixel.Stage = Stage.Fragment)

    let vertexShader = Shader.compile vertex
    let slot =
        match vertex.Inputs with
        | [ input ] -> input.Index
        | other -> failwithf "vs_2_0: expected one input; got %A" other
    for p in [ Vector4(1f, 2f, 3f, 4f); Vector4(0f, -5f, 6f, 7f) ] do
        let lane = Lane vertexShader
        lane.Inputs[slot] <- p
        run vertexShader (Bindings()) Unchecked.defaultof<Slice> [| lane |]
        equal "vs_2_0 position" (Vector4(p.X, -p.Y, p.Z, p.W)) lane.Position

    let pixelShader = Shader.compile pixel
    let lane = Lane pixelShader
    run pixelShader (Bindings()) Unchecked.defaultof<Slice> [| lane |]
    equal "ps_3_0 color" (Vector4(0.25f, 0.5f, 0.75f, 1f)) lane.Outputs[0]

    for name, blob, kernel in [ "vs_2_0", d3d9Vertex, vertex; "ps_3_0", d3d9Pixel, pixel ] do
        // The same frame around RGIR is accepted, so only the bytecode is at fault.
        decodeStrict [ Gpu.IrBinary.encode kernel ] |> ok |> ignore
        match decodeStrict [ blob ] with
        | Error _ -> ()
        | Ok _ -> failwithf "%s: strict decode accepted raw D3D9 bytecode" name
        // The frame's lengths stay consistent; only the shader inside is cut short.
        for cut, length in [ "version only", 4
                             "missing end token", blob.Length - 4
                             "cut inside mov", blob.Length - 8
                             "cut inside a token", blob.Length - 2 ] do
            match decodeRaw [ Array.take length blob ] with
            | Error _ -> ()
            | Ok _ -> failwithf "%s: truncated shader was accepted (%s)" name cut
    printfn "PASS: raw D3D9 shaders decode from RGCS with +Y up; strict and truncated streams are rejected"

// --- D3D9 alpha test ------------------------------------------------------------

let alphaTested (func: uint32) (reference: uint32) (shader: byte[]) =
    Array.append (tokens [ 0x41394452u; func; reference ]) shader // "RD9A"

/// Returns color 0 unchanged. v0 is COLOR0, input slot 8, in both profiles.
let passColor version declaration =
    tokens [ version
             0x0200001Fu; declaration; 0x900F0000u  // dcl v0
             0x02000001u; 0x800F0800u; 0x90E40000u  // mov oC0, v0
             0x0000FFFFu ]
let passColor2 = passColor 0xFFFF0200u 0x80000000u
let passColor3 = passColor 0xFFFF0300u 0x8000000Au

/// Alpha test together with texkill, depth output and a derivative.
let killDepthDerivative =
    tokens [ 0xFFFF0300u                            // ps_3_0
             0x0200001Fu; 0x8000000Au; 0x900F0000u  // dcl_color0 v0
             0x0200001Fu; 0x80000005u; 0x900F0001u  // dcl_texcoord0 v1
             0x01000041u; 0x900F0001u               // texkill v1
             0x0200005Bu; 0x800F0000u; 0x90E40001u  // dsx r0, v1
             0x02000001u; 0x80080000u; 0x90E40000u  // mov r0.w, v0
             0x02000001u; 0x800F0800u; 0x80E40000u  // mov oC0, r0
             0x02000001u; 0x90010800u; 0x90000001u  // mov oDepth.x, v1.x
             0x0000FFFFu ]

let testAlphaTest () =
    let decodeRaw blob = shaderFrame [ blob ] |> Rbt.Gpu.Render.Codec.decodeWithDxbc Dxbc.decode
    let decodeStrict blob = shaderFrame [ blob ] |> Rbt.Gpu.Render.Codec.decode
    let kernelOf commands =
        match commands with
        | [| Rbt.Gpu.Render.Protocol.Command.CreateShaderModule(_, { Source = IrKernel kernel }) |] -> kernel
        | other -> failwithf "expected one IR shader module; got %A" other
    let load name blob =
        let commands = decodeRaw blob |> ok
        let kernel = kernelOf commands
        Validate.kernel kernel |> ok
        // Expressible on VirGL, and unchanged by a canonical RGCS round trip.
        Gpu.Virgl.emitTgsi kernel |> ok |> ignore
        let again = Rbt.Gpu.Render.Codec.encode commands |> ok |> Rbt.Gpu.Render.Codec.decode |> ok |> kernelOf
        equal (name + " round trip") (Gpu.IrBinary.encode kernel) (Gpu.IrBinary.encode again)
        match decodeStrict blob with
        | Error _ -> ()
        | Ok _ -> failwithf "%s: strict decode accepted an RD9A shader" name
        kernel

    // D3DCMPFUNC, and whether alpha below, equal to, above the reference, or NaN passes.
    let functions =
        [ 1u, "NEVER",        false, false, false, false
          2u, "LESS",         true,  false, false, false
          3u, "EQUAL",        false, true,  false, false
          4u, "LESSEQUAL",    true,  true,  false, false
          5u, "GREATER",      false, false, true,  false
          6u, "NOTEQUAL",     true,  false, true,  true
          7u, "GREATEREQUAL", false, true,  true,  false
          8u, "ALWAYS",       true,  true,  true,  true ]
    for profile, source in [ "ps_2_0", passColor2; "ps_3_0", passColor3 ] do
        for reference in [ 0u; 128u; 255u ] do
            for func, name, below, same, above, nan in functions do
                let name = sprintf "%s %s %d" profile name reference
                let shader = alphaTested func reference source |> load name |> Shader.compile
                let alpha offset = (float32 reference + offset) / 255f
                for value, passes in [ alpha -1f, below; alpha 0f, same; alpha 1f, above; Single.NaN, nan ] do
                    let lane = Lane shader
                    lane.Inputs[8] <- Vector4(0.25f, 0.5f, 0.75f, value)
                    run shader (Bindings()) Unchecked.defaultof<Slice> [| lane |]
                    equal (sprintf "%s discards alpha %g" name value) (not passes) lane.Helper
                    let output = lane.Outputs[0]
                    let color = if passes then Vector3(0.25f, 0.5f, 0.75f) else Vector3.Zero
                    equal (name + " color") color (Vector3(output.X, output.Y, output.Z))
                    if not (Single.IsNaN value) then
                        equal (name + " alpha") (if passes then value else 0f) output.W

    // One quad: lane 1 fails the alpha test, lane 2 is killed, the others survive.
    let shader = alphaTested 5u 128u killDepthDerivative |> load "texkill, depth, dsx" |> Shader.compile
    let lanes = Array.init 4 (fun _ -> Lane shader)
    lanes |> Array.iteri (fun i lane ->
        lane.Inputs[8] <- Vector4(0f, 0f, 0f, (if i = 1 then 0.25f else 1f))
        let x = if i % 2 = 0 then 0.25f else 0.75f
        lane.Inputs[0] <- Vector4(x, (if i = 2 then -1f else 0f), 0f, 0f))
    run shader (Bindings()) Unchecked.defaultof<Slice> lanes
    equal "quad discards" [| false; true; true; false |] (lanes |> Array.map (fun lane -> lane.Helper))
    for i, depth in [ 0, 0.25f; 3, 0.75f ] do
        equal "quad depth" depth lanes[i].Depth
        equal "quad derivative" 0.5f lanes[i].Outputs[0].X
        equal "quad alpha" 1f lanes[i].Outputs[0].W

    // Fog blends towards c32.rgb. Every other constant and varying is a decoy, and
    // all values are dyadic, so the expected colors are exact.
    let fogged tag func reference shader = alphaTested func reference (Array.append (tokens [ tag ]) shader)
    let fog = Vector3(1f, 0.25f, 0.5f)
    let bindTable (c33: float32[]) (c31: Vector4) (fog: Vector3) =
        let constants = Array.append (Array.create 132 0.125f) c33
        c31.CopyTo(constants, 124)
        [| fog.X; fog.Y; fog.Z; 99f |].CopyTo(constants, 128) // Byte offset 512; w is unused.
        let bindings = Bindings()
        bindings[struct (0, 153)] <-
            Storage { Bytes = constants |> Array.collect (fun (x: float32) -> BitConverter.GetBytes x); Start = 0; Size = 4 * constants.Length }
        bindings
    let bind = bindTable [||] // Only table fog needs c33.
    let runTargets bindings shader (color: Vector4) (specular: Vector4) (vertexFog: Vector4) =
        let lane = Lane shader
        for d in shader.Kernel.Inputs do // Lane has no slots past the highest declared input.
            lane.Inputs[d.Index] <-
                match d.Index with
                | 8 -> color
                | 9 -> specular
                | 10 | 11 -> vertexFog // FOG0 or FOGDEPTH; no shader reads both.
                | other -> failwithf "fog: unexpected input slot %d" other
        run shader bindings Unchecked.defaultof<Slice> [| lane |]
        lane.Helper, List.ofArray lane.Outputs
    let bindings = bind (Vector4(0.125f)) fog
    let runFog shader color specular vertexFog =
        let discarded, outputs = runTargets bindings shader color specular vertexFog
        discarded, outputs[0]
    let blend (color: Vector3) (factor: float32) (alpha: float32) = Vector4(color * factor + fog * (1f - factor), alpha)
    let decoy = Vector4(0.5f)
    for mode, tag, slots in [ "FOG0", 0x30474F46u, [ 8 ]; "FOG1", 0x31474F46u, [ 8; 9 ]; "FOG2", 0x32474F46u, [ 8; 10 ] ] do
        for func, name, below, _, above, _ in functions do
            let name = mode + " " + name
            let kernel = fogged tag func 128u passColor2 |> load name
            equal (name + " inputs") slots (kernel.Inputs |> List.map (fun input -> input.Index) |> List.sort)
            let shader = Shader.compile kernel
            for factor in [ 0f; 0.25f; 0.75f; 1f ] do
                for alpha, passes in [ 0.25f, below; 1f, above ] do // The shader's alpha, not the fog factor.
                    let specular = if mode = "FOG1" then Vector4(0.5f, 0.5f, 0.5f, factor) else decoy
                    let vertexFog = if mode = "FOG2" then Vector4(factor, 0.5f, 0.5f, 0.5f) else decoy
                    let discarded, output = runFog shader (Vector4(0.25f, 0.5f, 0.75f, alpha)) specular vertexFog
                    let name = sprintf "%s factor %g alpha %g" name factor alpha
                    equal (name + " discarded") (not passes) discarded
                    let factor = if mode = "FOG0" then 0f else factor // Constant fog hides the shader's color.
                    if passes then equal name (blend (Vector3(0.25f, 0.5f, 0.75f)) factor alpha) output

    // Table fog: z is FOGDEPTH.x and c33 = (start, end, density, unused). Only the
    // exponentials are inexact.
    let table = bindTable [| 1f; 5f; 0.5f; 99f |] (Vector4(0.125f)) fog
    let near tolerance (a: Vector4) (b: Vector4) =
        a.W = b.W && [ a.X - b.X; a.Y - b.Y; a.Z - b.Z ] |> List.forall (fun d -> abs d <= tolerance)
    for mode, tag, tolerance, factors in
        [ "FOG3", 0x33474F46u, 0f, [ 0f, 1f; 2f, 0.75f; 4f, 0.25f; 9f, 0f ]
          "FOG4", 0x34474F46u, 1e-5f, [ -2f, 1f; 0f, 1f; 2f, MathF.Exp(-1f); 4f, MathF.Exp(-2f) ]
          "FOG5", 0x35474F46u, 1e-5f, [ -2f, MathF.Exp(-1f); 0f, 1f; 2f, MathF.Exp(-1f); 4f, MathF.Exp(-4f) ] ] do
        for func, name, below, _, above, _ in functions do
            let name = mode + " " + name
            let kernel = fogged tag func 128u passColor2 |> load name
            equal (name + " inputs") [ 8; 11 ] (kernel.Inputs |> List.map (fun input -> input.Index) |> List.sort)
            let shader = Shader.compile kernel
            for z, factor in factors do
                for alpha, passes in [ 0.25f, below; 1f, above ] do
                    let color = Vector4(0.25f, 0.5f, 0.75f, alpha)
                    let discarded, outputs = runTargets table shader color decoy (Vector4(z, 0.5f, 0.5f, 0.5f))
                    let name = sprintf "%s z %g alpha %g" name z alpha
                    equal (name + " discarded") (not passes) discarded
                    let expected = if passes then blend (Vector3(0.25f, 0.5f, 0.75f)) factor alpha else Vector4.Zero
                    if not (near tolerance expected outputs[0]) then equal name expected outputs[0]

    // The canonical vertex prefix adds raw depth at location 11: oPos.z in vs_2_0,
    // o11.x in vs_3_0, which here is v0.w. Position is still flipped once.
    let vertex3 declaration body =
        tokens ([ 0xFFFE0300u
                  0x0200001Fu; 0x80000000u; 0x900F0000u    // dcl_position0 v0
                  0x0200001Fu; 0x80000000u; 0xE00F0000u ]  // dcl_position0 o0
                @ declaration
                @ [ 0x02000001u; 0xE00F0000u; 0x90E40000u ] // mov o0, v0
                @ body
                @ [ 0x0000FFFFu ])
    let dclFog = [ 0x0200001Fu; 0x8000000Bu; 0xE001000Bu ]   // dcl_fog0 o11.x
    let writeFog = [ 0x02000001u; 0xE001000Bu; 0x90FF0000u ] // mov o11.x, v0.w
    let fogVertex3 = vertex3 dclFog writeFog
    let fogVertex = fogged 0x33474F46u 8u 0u
    // Fixed-function eye distance, with r0 standing in for the transformed position.
    let eye body = vertex3 dclFog ([ 0x02000001u; 0x800F0000u; 0x90E40000u ] @ body) // mov r0, v0
    let rangeVertex3 =
        eye [ 0x03000008u; 0x80010000u; 0x80E40000u; 0x80E40000u    // dp3 r0.x, r0, r0
              0x02000007u; 0x80020000u; 0x80000000u                 // rsq r0.y, r0.x
              0x03000005u; 0xE001000Bu; 0x80000000u; 0x80550000u ]  // mul o11.x, r0.x, r0.y
    let absZVertex3 = eye [ 0x02000023u; 0xE001000Bu; 0x80AA0000u ] // abs o11.x, r0.z
    let points = [ Vector4(1f, 2f, 3f, 4f); Vector4(0f, -5f, -6f, 7f) ]
    let large, small = MathF.ScaleB(1f, 63), MathF.ScaleB(1f, -60) // Their squares are normal.
    // Position, range, |z|, range tolerance. w is always unrelated to xyz. Only 1/13 is
    // inexact: 169 * rsq(169) rounds to the float32 just above 13.
    let eyePoints =
        [ Vector4(0f, 0f, 0f, 0f), 0f, 0f, 0f
          Vector4(0f, 0f, 0f, 7f), 0f, 0f, 0f
          Vector4(-3f, 4f, -12f, 99f), 13f, 12f, MathF.BitIncrement 13f - 13f
          Vector4(large, 0f, 0f, 2f), large, 0f, 0f
          Vector4(0f, 0f, -large, 2f), large, large, 0f
          Vector4(0f, -small, 0f, 2f), small, 0f, 0f
          Vector4(0f, 0f, -small, 2f), small, small, 0f ]
    for name, source, cases in
        [ "vs_2_0 fog depth", d3d9Vertex, [ for p in points -> p, p.Z, 0f ]
          "vs_3_0 fog depth", fogVertex3, [ for p in points -> p, p.W, 0f ]
          "vs_3_0 fog range", rangeVertex3, [ for p, range, _, tolerance in eyePoints -> p, range, tolerance ]
          "vs_3_0 fog abs z", absZVertex3, [ for p, _, z, _ in eyePoints -> p, z, 0f ] ] do
        let kernel = fogVertex source |> load name
        equal (name + " stage") true (kernel.Stage = Stage.Vertex)
        equal (name + " outputs") [ 11 ] (kernel.Outputs |> List.map (fun output -> output.Index))
        let shader = Shader.compile kernel
        for p, depth, tolerance in cases do
            let lane = Lane shader
            lane.Inputs[0] <- p
            run shader (Bindings()) Unchecked.defaultof<Slice> [| lane |]
            equal (name + " position") (Vector4(p.X, -p.Y, p.Z, p.W)) lane.Position
            let actual = lane.Outputs[11].X
            if not (abs (actual - depth) <= tolerance) then equal (sprintf "%s at %A" name p) depth actual
    // The same prefix before ps_2_0 is still pixel fog.
    equal "FOG3 ALWAYS 0 pixel" true ((fogVertex passColor2 |> load "FOG3 ALWAYS 0 pixel").Stage = Stage.Fragment)

    let tableRejects =
        [ for source, shader in [ "vs_2_0", d3d9Vertex; "vs_3_0", fogVertex3 ] do
              let valid = fogVertex shader
              yield source + " without a fog tag", alphaTested 8u 0u shader
              for tag in [ 0x30474F46u; 0x31474F46u; 0x32474F46u; 0x34474F46u; 0x35474F46u; 0x36474F46u ] do
                  yield sprintf "%s with tag %08x" source tag, fogged tag 8u 0u shader
              for func, reference in [ 0u, 0u; 5u, 128u; 7u, 0u; 8u, 1u; 9u, 0u ] do
                  yield sprintf "FOG3 %s, alpha %d %d" source func reference, fogged 0x33474F46u func reference shader
              for length in 4 .. valid.Length - 1 do
                  yield sprintf "FOG3 %s, cut to %d" source length, Array.take length valid
              yield "FOG3 nested prefix, " + source, fogVertex valid
              yield "FOG3 repeated tag, " + source, fogVertex (Array.skip 12 valid)
              yield "alpha test around FOG3, " + source, alphaTested 8u 0u valid
          yield "vs_3_0 fog depth without a prefix", fogVertex3
          yield "FOG3 vs_3_0, no fog output", fogVertex (vertex3 [] [])
          yield "FOG3 vs_3_0, undeclared fog output", fogVertex (vertex3 [] writeFog)
          yield "FOG3 vs_3_0, unwritten fog output", fogVertex (vertex3 dclFog [])
          for tag in [ 0x33474F46u; 0x34474F46u; 0x35474F46u ] do
              let reject what func reference shader = sprintf "table fog %08x, %s" tag what, fogged tag func reference shader
              yield reject "function 0" 0u 128u passColor2
              yield reject "function 9" 9u 128u passColor2
              yield reject "reference 256" 8u 256u passColor2
              yield reject "ps_3_0" 5u 128u passColor3
              yield reject "ps_3_0, ALWAYS 0" 8u 0u passColor3
              yield reject "nested prefix" 5u 128u (fogged tag 5u 128u passColor2)
              yield reject "repeated tag" 5u 128u (Array.append (tokens [ tag ]) passColor2)
              yield reject "missing end token" 5u 128u (Array.take (passColor2.Length - 4) passColor2) ]

    // The shader already reads both COLOR1 and the constant buffer: v1 + c0.
    let specularPlusConstant =
        tokens [ 0xFFFF0200u
                 0x0200001Fu; 0x80000000u; 0x900F0001u               // dcl v1
                 0x03000002u; 0x800F0000u; 0x90E40001u; 0xA0E40000u  // add r0, v1, c0
                 0x02000001u; 0x800F0800u; 0x80E40000u               // mov oC0, r0
                 0x0000FFFFu ]
    let shader = fogged 0x31474F46u 5u 128u specularPlusConstant |> load "FOG1 shared inputs" |> Shader.compile
    equal "FOG1 shared inputs" (false, blend (Vector3(0.625f)) 0.75f 0.875f) (runFog shader decoy (Vector4(0.5f, 0.5f, 0.5f, 0.75f)) decoy)

    // Two outputs: fog and the alpha test read only oC0, and a failed test suppresses both.
    let twoTargets color0 =
        tokens [ 0xFFFF0200u
                 0x0200001Fu; 0x80000000u; 0x900F0000u               // dcl v0
                 0x02000001u; 0x800F0001u; 0x90E40000u               // mov r1, v0
                 0x03000005u; 0x800F0000u; 0x90E40000u; 0xA0E4001Fu  // mul r0, v0, c31
                 0x02000001u; 0x800F0800u; color0                    // mov oC0, r0 or r1
                 0x02000001u; 0x800F0801u; 0x80E40000u               // mov oC1, r0
                 0x0000FFFFu ]
    let r0, r1 = 0x80E40000u, 0x80E40001u
    let suppressed = [ Vector4.Zero; Vector4.Zero ] // run clears the outputs first.

    // Measured with Wine 9: diffuse 0xc0f06030, c31 = (1, 0, 1, 1), fog 0x6030c0, specular alpha 85/255.
    let argb (x: uint32) =
        let channel shift = float32 ((x >>> shift) &&& 255u) / 255f
        Vector4(channel 16, channel 8, channel 0, channel 24)
    let quantized (x: Vector4) =
        let channel (value: float32) shift = uint32 (MathF.Round(255f * Math.Clamp(value, 0f, 1f))) <<< shift
        sprintf "%08x" (channel x.W 24 ||| channel x.X 16 ||| channel x.Y 8 ||| channel x.Z 0)
    let wineFog = argb 0x006030C0u
    let wine = bind (Vector4(1f, 0f, 1f, 1f)) (Vector3(wineFog.X, wineFog.Y, wineFog.Z))
    for reference, passes in [ 128u, true; 224u, false ] do
        let name = sprintf "Wine 9 fog, two outputs, GREATEREQUAL %d" reference
        let shader = fogged 0x31474F46u 7u reference (twoTargets r0) |> load name |> Shader.compile
        let discarded, outputs = runTargets wine shader (argb 0xC0F06030u) (Vector4(0.5f, 0.5f, 0.5f, 85f / 255f)) decoy
        equal (name + " discarded") (not passes) discarded
        if passes then equal name [ "c0902090"; "c0f00030" ] (List.map quantized outputs)
        else equal name suppressed outputs

    // oC1's alpha is on the other side of the reference, and neither output is clamped.
    for mode, tag, factor in [ "FOG0", 0x30474F46u, 0f; "FOG1", 0x31474F46u, 0.75f; "FOG2", 0x32474F46u, 0.25f ] do
        let name = mode + " two outputs"
        let kernel = fogged tag 7u 128u (twoTargets r1) |> load name
        equal (name + " slots") [ 0; 1 ] (kernel.Outputs |> List.map (fun output -> output.Index) |> List.sort)
        let shader = Shader.compile kernel
        for alpha, scale, passes in [ 1f, 0.25f, true; 0.25f, 4f, false ] do
            let color = Vector4(2f, -0.5f, 0.75f, alpha)
            let c31 = Vector4(4f, 2f, -2f, scale)
            let expected =
                if passes then [ blend (Vector3(2f, -0.5f, 0.75f)) factor alpha; Vector4(8f, -1f, -1.5f, alpha * scale) ]
                else suppressed
            equal (sprintf "%s alpha %g" name alpha) (not passes, expected)
                (runTargets (bind c31 fog) shader color (Vector4(0.5f, 0.5f, 0.5f, 0.75f)) (Vector4(0.25f, 0.5f, 0.5f, 0.5f)))

    // ALWAYS adds nothing, and an unprefixed shader is not affected.
    let plain = Gpu.D3D9Reader.decodeBytes passColor3 |> ok |> Gpu.IrBinary.encode
    equal "ALWAYS" plain (worker (alphaTested 8u 0u passColor3) |> Gpu.IrBinary.encode)
    equal "no prefix" plain (worker passColor3 |> Gpu.IrBinary.encode)

    let valid = alphaTested 5u 128u passColor3
    let colorOne =
        tokens [ 0xFFFF0300u
                 0x0200001Fu; 0x8000000Au; 0x900F0000u  // dcl_color0 v0
                 0x02000001u; 0x800F0801u; 0x90E40000u  // mov oC1, v0
                 0x0000FFFFu ]
    // The same shader is fine without the prefix, so only the missing oC0 is at fault.
    worker colorOne |> ignore
    let writes targets = // ps_2_0: mov oCn, v0 for each target.
        tokens ([ 0xFFFF0200u; 0x0200001Fu; 0x80000000u; 0x900F0000u ]
                @ List.collect (fun n -> [ 0x02000001u; 0x800F0800u + n; 0x90E40000u ]) targets
                @ [ 0x0000FFFFu ])
    alphaTested 5u 128u (writes [ 0u; 1u ]) |> load "two outputs without fog" |> ignore
    let validFog = fogged 0x31474F46u 5u 128u passColor2
    for name, blob in [ "magic only", Array.take 4 valid
                        "no reference", Array.take 8 valid
                        "cut inside the reference", Array.take 11 valid
                        "no shader", Array.take 12 valid
                        "cut inside the version", Array.take 14 valid
                        "version only", Array.take 16 valid
                        "missing end token", Array.take (valid.Length - 4) valid
                        "function 0", alphaTested 0u 128u passColor3
                        "function 9", alphaTested 9u 128u passColor3
                        "function out of range", alphaTested 0xFFFFFFFFu 128u passColor3
                        "reference 256", alphaTested 5u 256u passColor3
                        "reference out of range", alphaTested 5u 0xFFFFFFFFu passColor3
                        "ALWAYS with a bad reference", alphaTested 8u 256u passColor3
                        "vertex shader", alphaTested 5u 128u d3d9Vertex
                        "nested prefix", alphaTested 5u 128u valid
                        "DXBC", alphaTested 5u 128u DxbcFixtures.colorPixel
                        "RGIR", alphaTested 5u 128u plain
                        "no color 0", alphaTested 5u 128u colorOne
                        "ALWAYS without color 0", alphaTested 8u 0u colorOne
                        "unknown fog tag", fogged 0x36474F46u 5u 128u passColor2
                        "bare fog tag", Array.skip 12 validFog
                        "cut inside the fog tag", Array.take 14 validFog
                        "fog without shader", Array.take 16 validFog
                        "fog, cut inside the version", Array.take 18 validFog
                        "fog, missing end token", Array.take (validFog.Length - 4) validFog
                        "fog, nested prefix", fogged 0x31474F46u 5u 128u validFog
                        "fog, repeated tag", fogged 0x31474F46u 5u 128u (Array.skip 12 validFog)
                        "fog, ps_3_0", fogged 0x31474F46u 5u 128u passColor3
                        "fog, vertex shader", fogged 0x31474F46u 5u 128u d3d9Vertex
                        "fog, function 0", fogged 0x31474F46u 0u 128u passColor2
                        "fog, function 9", fogged 0x31474F46u 9u 128u passColor2
                        "fog, reference 256", fogged 0x31474F46u 8u 256u passColor2
                        "fog, no color 0", fogged 0x30474F46u 8u 0u (writes [ 1u ])
                        "fog, sparse outputs", fogged 0x30474F46u 8u 0u (writes [ 0u; 2u ])
                        "fog, three outputs", fogged 0x30474F46u 8u 0u (writes [ 0u; 1u; 2u ]) ] @ tableRejects do
        match decodeRaw blob with
        | Error _ -> ()
        | Ok _ -> failwithf "malformed RD9A shader was accepted (%s)" name
    printfn "PASS: RD9A alpha tests match D3DCMPFUNC, keep texkill, depth and derivatives, and reject malformed prefixes"

// --- D3D9 cube textures ---------------------------------------------------------

/// ps_2_0 sampling a cube with a coordinate which has no w.
let cubePixel2 =
    tokens [ 0xFFFF0200u
             0x0200001Fu; 0x80000000u; 0xB0070000u               // dcl t0.xyz
             0x0200001Fu; 0x98000000u; 0xA00F0800u               // dcl_cube s0
             0x03000042u; 0x800F0000u; 0xB0E40000u; 0xA0E40800u  // texld r0, t0, s0
             0x02000001u; 0x800F0800u; 0x80E40000u               // mov oC0, r0
             0x0000FFFFu ]

/// ps_3_0 with a cube and a 2D texture in adjacent samplers, and swizzles on the cube.
let cubePixel3 =
    tokens [ 0xFFFF0300u
             0x0200001Fu; 0x80000005u; 0x90070000u               // dcl_texcoord0 v0.xyz
             0x0200001Fu; 0x80010005u; 0x90030001u               // dcl_texcoord1 v1.xy
             0x0200001Fu; 0x98000000u; 0xA00F0800u               // dcl_cube s0
             0x0200001Fu; 0x90000000u; 0xA00F0801u               // dcl_2d s1
             0x03000042u; 0x800F0000u; 0x90520000u; 0xA01B0800u  // texld r0, v0.zxyy, s0.wzyx
             0x03000042u; 0x800F0001u; 0x90E40001u; 0xA0E40801u  // texld r1, v1, s1
             0x03000002u; 0x800F0000u; 0x80E40000u; 0x80E40001u  // add r0, r0, r1
             0x02000001u; 0x800F0800u; 0x80E40000u               // mov oC0, r0
             0x0000FFFFu ]

let testCubeTextures () =
    let decodeRaw blob = shaderFrame [ blob ] |> Rbt.Gpu.Render.Codec.decodeWithDxbc Dxbc.decode
    let decodeStrict blob = shaderFrame [ blob ] |> Rbt.Gpu.Render.Codec.decode
    let kernelOf commands =
        match commands with
        | [| Rbt.Gpu.Render.Protocol.Command.CreateShaderModule(_, { Source = IrKernel kernel }) |] -> kernel
        | other -> failwithf "expected one IR shader module; got %A" other
    /// Texture and sampler bindings of the 2D samples. These shaders have no control flow around them.
    let flatSamples (kernel: Kernel) =
        kernel.Body.Instrs
        |> List.choose (function Instr.SampleTextureWithSampler(_, _, tb, sb, _) -> Some(tb, sb) | _ -> Option.None)
        |> Set.ofList
    let load name cubes flat blob =
        let commands = decodeRaw blob |> ok
        let kernel = kernelOf commands
        let encoded = Gpu.IrBinary.encode kernel
        equal (name + " worker") (worker blob |> Gpu.IrBinary.encode) encoded
        let again = Rbt.Gpu.Render.Codec.encode commands |> ok |> Rbt.Gpu.Render.Codec.decode |> ok |> kernelOf
        equal (name + " round trip") encoded (Gpu.IrBinary.encode again)
        for stage, kernel in [ "decoded", kernel; "round trip", again ] do
            let name = name + " " + stage
            Validate.kernel kernel |> ok
            equal (name + " cube samples") (Set.ofList cubes) (TextureOps.cubeSamples kernel)
            equal (name + " 2D samples") (Set.ofList flat) (flatSamples kernel)
            let tgsi: string = Gpu.Virgl.emitTgsi kernel |> ok
            equal (name + " TGSI cube target") true (tgsi.Contains ", CUBE")
        match decodeStrict blob with
        | Error _ -> ()
        | Ok _ -> failwithf "%s: strict decode accepted raw D3D9 bytecode" name
        kernel
    /// Input components making up the direction, and result components in the order they are used.
    let lanesOf (kernel: Kernel) =
        let instrs = kernel.Body.Instrs
        let texel, direction =
            instrs |> List.pick (function Instr.SampleCubeWithSampler(v, _, _, _, d) -> Some(v, d) | _ -> Option.None)
        let ty, parts = instrs |> List.pick (function Instr.Compose(v, t, xs) when v = direction -> Some(t, xs) | _ -> Option.None)
        equal "cube direction type" (Vec(F32, 3)) ty
        let laneOf id = instrs |> List.pick (function Instr.Extract(v, _, _, i) when v = id -> Some i | _ -> Option.None)
        let results = instrs |> List.choose (function Instr.Extract(_, _, source, i) when source = texel -> Some i | _ -> Option.None)
        List.map laneOf parts, results

    // Pixel s# is texture binding 8 + # and sampler binding 136 + #.
    let cube0 = [ 8, 136 ]
    equal "ps_2_0 cube lanes" ([ 0; 1; 2 ], [ 0; 1; 2; 3 ]) (load "ps_2_0 cube" cube0 [] cubePixel2 |> lanesOf)
    equal "ps_3_0 cube lanes" ([ 2; 0; 1 ], [ 3; 2; 1; 0 ]) (load "ps_3_0 cube and 2D" cube0 [ 9, 137 ] cubePixel3 |> lanesOf)
    for func, reference in [ 8u, 0u; 5u, 128u ] do
        alphaTested func reference cubePixel2 |> load (sprintf "ps_2_0 cube, alpha %d" func) cube0 [] |> ignore
        alphaTested func reference cubePixel3 |> load (sprintf "ps_3_0 cube, alpha %d" func) cube0 [ 9, 137 ] |> ignore
        for tag in 0x30474F46u .. 0x01000000u .. 0x35474F46u do // "FOG0".."FOG5"
            alphaTested func reference (Array.append (tokens [ tag ]) cubePixel2)
            |> load (sprintf "ps_2_0 cube, fog %08x, alpha %d" tag func) cube0 [] |> ignore

    // Everything below differs from an accepted shader only in what its name says.
    let flat, cube = 0x90000000u, 0x98000000u
    let dcl usage register = [ 0x0200001Fu; usage; register ]
    let s0, s1, s15 = 0xA00F0800u, 0xA00F0801u, 0xA00F080Fu
    let pixel3 declarations body =
        tokens ([ 0xFFFF0300u ]
                @ dcl 0x80000005u 0x900F0000u // dcl_texcoord0 v0
                @ declarations
                @ body
                @ [ 0x02000001u; 0x800F0800u; 0x80E40000u; 0x0000FFFFu ]) // mov oC0, r0
    let texld = [ 0x03000042u; 0x800F0000u; 0x90E40000u; 0xA0E40800u ] // texld r0, v0, s0
    let texldS15 = [ 0x03000042u; 0x800F0000u; 0x90E40000u; 0xA0E4080Fu ]
    pixel3 (dcl cube s15) texldS15 |> load "cube in s15" [ 23, 151 ] [] |> ignore
    pixel3 (dcl cube s0 @ dcl flat s1) texld |> load "unused 2D sampler" cube0 [] |> ignore

    let coordinate mask = // ps_2_0 texld from a partly declared t0
        tokens ([ 0xFFFF0200u ]
                @ dcl 0x80000000u (0xB0000000u ||| (mask <<< 16))
                @ dcl cube s0
                @ [ 0x03000042u; 0x800F0000u; 0xB0E40000u; 0xA0E40800u
                    0x02000001u; 0x800F0800u; 0x80E40000u; 0x0000FFFFu ])
    coordinate 7u |> load "xyz coordinate" cube0 [] |> ignore
    let temporary mask = // mov r1.mask, v0; texld r0, r1, s0
        pixel3 (dcl cube s0) [ 0x02000001u; 0x80000001u ||| (mask <<< 16); 0x90E40000u
                               0x03000042u; 0x800F0000u; 0x80E40001u; 0xA0E40800u ]
    temporary 7u |> load "xyz temporary" cube0 [] |> ignore

    let controls =
        [ "texldp", [ 0x03010042u; 0x800F0000u; 0x90E40000u; 0xA0E40800u ]
          "texldb", [ 0x03020042u; 0x800F0000u; 0x90E40000u; 0xA0E40800u ]
          "texldd", [ 0x0500005Du; 0x800F0000u; 0x90E40000u; 0xA0E40800u; 0x90E40000u; 0x90E40000u ]
          "texldl", [ 0x0300005Fu; 0x800F0000u; 0x90E40000u; 0xA0E40800u ] ]
    let vertex dimension =
        tokens ([ 0xFFFE0300u ]
                @ dcl 0x80000000u 0x900F0000u                          // dcl_position0 v0
                @ dcl dimension s0
                @ dcl 0x80000000u 0xE00F0000u                          // dcl_position0 o0
                @ [ 0x0300005Fu; 0x800F0000u; 0x90E40000u; 0xA0E40800u // texldl r0, v0, s0
                    0x02000001u; 0xE00F0000u; 0x80E40000u              // mov o0, r0
                    0x0000FFFFu ])
    // The 2D forms are fine, so only the cube is at fault.
    for _, body in controls do worker (pixel3 (dcl flat s0) body) |> ignore
    worker (vertex flat) |> ignore

    let dimension = "only 2D samplers and pixel shader cube samplers are supported"
    let duplicate, unused = "duplicate sampler declaration", "unused cube sampler declaration"
    let unwritten = "undeclared or unwritten register component"
    let rejects =
        [ for name, body in controls do
              yield name, "cube samplers only support plain texld", pixel3 (dcl cube s0) body
              // An earlier plain sample does not make the other forms acceptable.
              yield "texld, then " + name, "cube samplers only support plain texld", pixel3 (dcl cube s0) (texld @ body)
          yield "unknown texld control", "unsupported texture instruction controls",
                pixel3 (dcl cube s0) [ 0x03040042u; 0x800F0000u; 0x90E40000u; 0xA0E40800u ]
          yield "vertex cube", dimension, vertex cube
          yield "volume", dimension, pixel3 (dcl 0xA0000000u s0) texld
          yield "unknown dimension", dimension, pixel3 (dcl 0x80000000u s0) texld
          yield "cube with usage bits", dimension, pixel3 (dcl 0x98000001u s0) texld
          yield "cube with a partial mask", dimension, pixel3 (dcl cube 0xA0070800u) texld
          yield "cube twice", duplicate, pixel3 (dcl cube s0 @ dcl cube s0) texld
          yield "cube, then 2D", duplicate, pixel3 (dcl cube s0 @ dcl flat s0) texld
          yield "2D, then cube", duplicate, pixel3 (dcl flat s0 @ dcl cube s0) texld
          yield "unused cube", unused, pixel3 (dcl flat s0 @ dcl cube s1) texld
          yield "unused second cube", unused, pixel3 (dcl cube s0 @ dcl cube s15) texld
          yield "xy coordinate", unwritten, coordinate 3u
          yield "xy temporary", unwritten, temporary 3u ]
    for name, reason, blob in rejects do
        match Dxbc.decode blob with
        | Error(message: string) when message.Contains(reason: string) -> ()
        | Error message -> failwithf "%s: expected \"%s\"; got \"%s\"" name reason message
        | Ok _ -> failwithf "malformed cube shader was accepted (%s)" name
        match decodeRaw blob with
        | Error _ -> ()
        | Ok _ -> failwithf "malformed cube shader was accepted in a frame (%s)" name
    printfn "PASS: D3D9 cube samples keep their bindings and xyz direction through RGCS, RD9A, RGIR and TGSI; other cube uses are rejected"

// --- whole draw ---------------------------------------------------------------

let size = 4

/// Draws the upper left quarter of D3D clip space, wound clockwise as seen with
/// +Y up. Returns the covered pixels, as (column, row) from the top left.
let draw (decode: byte[] -> Kernel) (cull: CullMode) =
    use d = SoftwareDevice.create () |> ok
    let shader blob = d.CreateShaderModule { Source = IrKernel(decode blob); Label = "" } |> ok
    let pipeline =
        d.CreateRenderPipeline {
            Label = ""; BindGroupLayouts = [||]
            VertexShader = shader DxbcFixtures.colorVertex; VertexEntryPoint = "main"
            FragmentShader = Some(shader DxbcFixtures.colorPixel); FragmentEntryPoint = "main"
            VertexBuffers = [| { ArrayStride = 32UL; StepMode = VertexStepMode.Vertex
                                 Attributes = [| { Format = Float32x4; Offset = 0UL; ShaderLocation = 0u }
                                                 { Format = Float32x4; Offset = 16UL; ShaderLocation = 1u } |] } |]
            Targets = [| { Format = RGBA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All } |]
            // D3D11's default rasterizer state, apart from the cull mode.
            Primitive = { Topology = TriangleList; FrontFace = FrontFace.CW; CullMode = cull }
            DepthStencil = Option.None } |> ok
    let w = 2f // Not 1, so that a lost or negated w shows up.
    let vertices =
        [| for x, y in [ -1f, 0f; -1f, 1f; 0f, 1f; -1f, 0f; 0f, 1f; 0f, 0f ] do
               yield! [| x * w; y * w; 0.5f * w; w; 1f; 0f; 1f; 1f |] |]
        |> Array.collect (fun (x: float32) -> BitConverter.GetBytes x)
    let buffer = d.CreateBuffer { Size = uint64 vertices.Length; Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "" }
    d.WriteBuffer(buffer, 0UL, vertices)
    let target =
        d.CreateTexture { Width = uint32 size; Height = uint32 size; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                          Dimension = D2; Format = RGBA8Unorm; Label = ""
                          Usage = TextureUsage.RenderAttachment ||| TextureUsage.CopySrc }
    let view = d.CreateTextureView(target, { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
    let pixels: byte[] = Array.zeroCreate (size * size * 4)
    let readback = d.CreateBuffer { Size = uint64 pixels.Length; Usage = BufferUsage.CopyDst; Label = "" }
    let encoder = d.CreateCommandEncoder()
    let pass =
        encoder.BeginRenderPass {
            Label = ""; DepthStencilAttachment = Option.None
            ColorAttachments = [| { View = view; LoadOp = Clear; StoreOp = Store; ClearValue = { R = 0f; G = 0f; B = 0f; A = 1f } } |] }
    pass.SetPipeline pipeline
    pass.SetViewport(0f, 0f, float32 size, float32 size, 0f, 1f)
    pass.SetVertexBuffer(0u, buffer, 0UL)
    pass.Draw(6u, 1u, 0u, 0u)
    pass.End()
    encoder.CopyTextureToBuffer(target, 0u, 0u, uint32 size, uint32 size, readback, 0UL, uint32 (size * 4))
    let fence = d.Submit [| encoder.Finish() |]
    equal "fence" true (d.WaitFence(fence, 5_000_000_000UL))
    d.ReadBuffer(readback, 0UL, pixels)
    [ for row in 0 .. size - 1 do
          for column in 0 .. size - 1 do
              let at = 4 * (row * size + column)
              match pixels[at .. at + 3] with
              | [| 255uy; 0uy; 255uy; 255uy |] -> yield column, row
              | [| 0uy; 0uy; 0uy; 255uy |] -> ()
              | other -> failwithf "unexpected color at %d,%d: %A" column row other ]

let testDraw () =
    let upperLeft = [ 0, 0; 1, 0; 0, 1; 1, 1 ]
    let lowerLeft = [ 0, 2; 1, 2; 0, 3; 1, 3 ]
    equal "worker, no culling" upperLeft (draw worker CullMode.None)
    equal "worker, back faces culled" upperLeft (draw worker CullMode.Back)
    // The unflipped IR, as an RGIR client would submit it, keeps +Y down.
    equal "device convention" lowerLeft (draw raw CullMode.None)
    equal "device convention, back faces culled" [] (draw raw CullMode.Back)
    printfn "PASS: raw FXC draws are +Y up, and clockwise triangles face front"

testExecution ()
testOtherStages ()
testD3D9Stream ()
testAlphaTest ()
testCubeTextures ()
testDraw ()
