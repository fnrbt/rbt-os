// dotnet fsi --define:RBT_VULKAN --exec user/gpu-worker/test_spirv.fsx <fixture-dir>
// <fixture-dir> holds the app's own triangle.vert.spv and triangle.frag.spv: position and
// color, both vec4, at locations 0 and 1, passed through. Sends them as raw SPIR-V through
// the worker's request path, Program.fs, and draws on the host's virglrenderer. Then does the
// same, on a new lane, with the upstream cube shaders in user/gpu-c/demos/upstream.
//
// Before running it:
//   - run fixtures.sh, which prepares the shader fixtures;
//   - build Rbt.Gpu.Core, Render and Software in Debug, since the scripts reference those DLLs;
//   - install libvirglrenderer.so.1.
// The software device is only linked, because Program.fs names it. Nothing here opens it.
#load "../../scripts/VirglHost.fsx"
#r "../../../rbt-gpu/src/Software/bin/Debug/net10.0/Rbt.Gpu.Software.dll"
#load "../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../rbt-gpu/src/Frontends/SpirVReader.fs"
#load "Dxbc.fs" "SpirV.fs" "Program.fs"
#load "Cube.fsx"

open System
open System.IO
open Rbt.Gpu.Device // CullMode.None shadows Option.None.
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1

module P = Rbt.Gpu.Render.Portable

#if !RBT_VULKAN
failwith "run with --define:RBT_VULKAN: without it the worker has no SPIR-V decoder"
#endif

let ok = function Ok x -> x | Error e -> failwith e
let ensure label condition = if not condition then failwith label

let vertexSpirV, fragmentSpirV =
    match fsi.CommandLineArgs with
    | [| _; directory |] ->
        let read name = File.ReadAllBytes(Path.Combine(directory, name))
        read "triangle.vert.spv", read "triangle.frag.spv"
    | _ -> failwith "usage: dotnet fsi --define:RBT_VULKAN --exec test_spirv.fsx <fixture-dir>"

// --- frames -------------------------------------------------------------------

/// An RGCS stream. The first pass only measures; the count is known after the second.
let commands (build: P.Writer -> unit) : byte[] =
    let write data =
        let w = P.newWriter data
        P.beginCommands w 0
        build w
        w
    let w = write (Array.zeroCreate (write [||]).At)
    BitConverter.GetBytes(w.Commands).CopyTo(w.Data, 8)
    w.Data

let frame grants build : byte[] =
    let batch: Protocol.Batch = { Serial = 1UL; Commands = commands build; Grants = grants }
    Service.encode batch 0u |> ok

let bytesOf (source: Array) =
    let bytes = Array.zeroCreate<byte> (Buffer.ByteLength source)
    Buffer.BlockCopy(source, 0, bytes, 0, bytes.Length)
    bytes

// --- codec --------------------------------------------------------------------

let shaderStream shader = commands (fun w -> P.createShader w 1L shader)
let decodeSpirV stream = Codec.decodeWithShaders Option.None (Some SpirV.decode) stream

let rejects label (result: Result<'T, string>) =
    match result with
    | Error _ -> ()
    | Ok _ -> failwithf "%s was accepted" label

let testCodec () =
    let vec4 = Gpu.Ir.Ty.Vec(Gpu.Ir.ScalarTy.F32, 4)
    for name, source, stage, inputs in
        [ "vertex", vertexSpirV, Gpu.Ir.Stage.Vertex, [ 0, vec4; 1, vec4 ]
          "fragment", fragmentSpirV, Gpu.Ir.Stage.Fragment, [ 0, vec4 ] ] do
        let stream = shaderStream source
        Codec.decode stream |> rejects (name + ": SPIR-V in a strict stream")
        Codec.decodeWithDxbc Dxbc.decode stream |> rejects (name + ": SPIR-V in a DXBC-only stream")
        let kernel =
            match decodeSpirV stream |> ok with
            | [| Protocol.Command.CreateShaderModule(handle, desc) |] when handle.Id = 1UL ->
                match desc.Source with
                | ShaderModuleSource.IrKernel kernel -> kernel
                | other -> failwithf "%s: expected decoded IR; got %A" name other
            | other -> failwithf "%s: expected one shader module; got %A" name other
        Gpu.Ir.Validate.kernel kernel |> ok
        ensure (name + ": wrong stage") (kernel.Stage = stage)
        ensure (name + ": unexpected inputs") (kernel.Inputs |> List.map (fun i -> i.Index, i.Ty) = inputs)
        // The same stream around RGIR is accepted, so only the SPIR-V was at fault.
        Gpu.IrBinary.encode kernel |> shaderStream |> Codec.decode |> ok |> ignore
    printfn "PASS: app SPIR-V decodes to valid IR only with its own decoder"

/// The offset of a module's first instruction with an opcode.
let find opcode (words: uint32[]) =
    let rec go at =
        if at >= words.Length then failwithf "fixture has no opcode %u" opcode
        elif (words[at] &&& 0xFFFFu) = opcode then at
        else go (at + int (words[at] >>> 16))
    go 5

let wordsOf (source: byte[]) = Array.init (source.Length / 4) (fun i -> BitConverter.ToUInt32(source, 4 * i))

let patch (words: uint32[]) changes =
    let copy = Array.copy words
    for at, value in changes do copy[at] <- value
    bytesOf copy

let refuses label shader =
    SpirV.decode shader |> rejects label
    shaderStream shader |> decodeSpirV |> rejects (label + ", in a stream")

let testMalformed () =
    for stage, source in [ "vertex", vertexSpirV; "fragment", fragmentSpirV ] do
        let words = wordsOf source
        let entry = find 15u words // OpEntryPoint: model, function, name, interface
        let size = int (words[entry] >>> 16)
        let functionEnd = find 56u words
        ensure (stage + ": entry point is not main") (words[entry + 3] = 0x6E69616Du && words[entry + 4] = 0u)
        for label, shader in
            [ "wrong magic", patch words [ 0, words[0] ^^^ 1u ]
              "unsupported version", patch words [ 1, 0x00090000u ]
              "header only in part", Array.take 16 source
              "zero word count", patch words [ 5, words[5] &&& 0xFFFFu ]
              "cut inside a word", Array.take (source.Length - 2) source
              "cut inside an instruction", Array.take (4 * (entry + 2)) source
              "tessellation stage", patch words [ entry + 1, 1u ]
              "unknown stage", patch words [ entry + 1, 0xFFFFu ]
              "duplicate entry point", Array.insertManyAt entry words[entry .. entry + size - 1] words |> bytesOf
              "missing entry point", Array.removeManyAt entry size words |> bytesOf
              "name that is not UTF-8", patch words [ entry + 3, 0xFFFFFFFFu ]
              "unterminated name", patch words [ for at in entry + 3 .. entry + size - 1 -> at, 0x61616161u ]
              "missing function end", Array.removeAt functionEnd words |> bytesOf ] do
            refuses (stage + ": " + label) shader
    printfn "PASS: malformed SPIR-V is rejected"

/// A pointer type that points to itself. SpirVReader resolves types recursively, so
/// SpirV.decode has to refuse this first.
let testTypeCycle () =
    let words = wordsOf vertexSpirV
    let pointer = find 32u words // OpTypePointer: result, storage class, pointee
    refuses "type cycle" (patch words [ pointer + 3, words[pointer + 1] ])
    printfn "PASS: a cyclic type is rejected"

/// Debug instructions, inserted where that section starts: a vertex module has no execution
/// modes, so right after its entry point. Valid ones change nothing; malformed ones are refused.
let testDebugInfo () =
    let words = wordsOf vertexSpirV
    let entry = find 15u words
    let inject instructions =
        let encoded =
            [| for op, operands in instructions do
                   yield (uint32 (List.length operands + 1) <<< 16) ||| op
                   yield! operands |]
        Array.insertManyAt (entry + int (words[entry] >>> 16)) encoded words |> bytesOf
    let extension = wordsOf "GL_GOOGLE_include_directive\000"B |> List.ofArray // 28 bytes: whole words.
    let annotated = inject [ 3u, [ 2u; 450u ]; 4u, extension ] // OpSource GLSL 450, OpSourceExtension
    shaderStream annotated |> decodeSpirV |> ok |> ignore
    let expected, actual = SpirV.decode vertexSpirV |> ok, SpirV.decode annotated |> ok
    ensure "debug info changed the stage or entry point" ((actual.Stage, actual.Name) = (expected.Stage, expected.Name))
    ensure "debug info changed the RGIR" (Gpu.IrBinary.encode actual = Gpu.IrBinary.encode expected)
    let undefined = words[3] // The ID bound, which no ID reaches.
    let floatType = words[find 22u words + 1]
    for label, op, operands in
        [ "OpSource without a version", 3u, [ 2u ]
          "OpSource with an undefined file", 3u, [ 2u; 450u; undefined ]
          "OpSourceExtension that is not UTF-8", 4u, [ 0xFFu ]
          "OpSourceExtension with a word after its NUL", 4u, [ 0x78u; 0x78u ]
          "OpSourceExtension with nonzero padding", 4u, [ 0x78000078u ]
          "OpSourceExtension without a NUL", 4u, [ 0x78787878u ]
          "OpName of an undefined ID", 5u, [ undefined; 0x78u ]
          "OpMemberName of a type that is not a struct", 6u, [ floatType; 0u; 0x78u ] ] do
        refuses label (inject [ op, operands ])
    printfn "PASS: debug info leaves the RGIR unchanged, and malformed debug info is rejected"

/// The app's fragment shader, storing color * color + color. It is accepted until the sum is
/// decorated NoContraction, which is valid SPIR-V, but which the reader cannot honor.
let testNoContraction () =
    let words = wordsOf fragmentSpirV
    let load, store = find 61u words, find 62u words // OpLoad: type, result, pointer. OpStore: pointer, object
    let ty, color = words[load + 1], words[load + 2]
    ensure "fragment does not store its loaded color" (load < store && words[store + 2] = color)
    let product, sum = words[3], words[3] + 1u // New IDs, from the old bound.
    let shader decorations =
        let changed = Array.copy words
        changed[3] <- sum + 1u
        changed[store + 2] <- sum
        changed
        |> Array.insertManyAt store
            [| (5u <<< 16) ||| 133u; ty; product; color; color // OpFMul
               (5u <<< 16) ||| 129u; ty; sum; product; color |] // OpFAdd
        |> Array.insertManyAt (find 71u words) decorations // Annotations come before the function.
        |> bytesOf
    shader [||] |> SpirV.decode |> ok |> ignore
    refuses "NoContraction" (shader [| (3u <<< 16) ||| 71u; sum; 42u |])
    printfn "PASS: NoContraction is rejected"

// --- GPU ----------------------------------------------------------------------

let size = 16
let pixelBytes = 4 * size * size

// Client handles. They must ascend in creation order, across all frames.
let vertexShader, fragmentShader, pipeline = 1L, 2L, 3L
let vertices, target, view, staging = 4L, 5L, 6L, 7L
let firstCommands, secondCommands = 8L, 9L

/// One triangle in one opaque ARGB color, with its base on the top row and its apex at the
/// bottom, since +Y is down for Vulkan and for the worker alike.
let triangle (argb: uint32) =
    let channel shift = float32 ((argb >>> shift) &&& 255u) / 255f
    [| for x, y in [ -1f, -1f; 1f, -1f; 0f, 1f ] do
           yield! [| x; y; 0f; 1f; channel 16; channel 8; channel 0; channel 24 |] |]
    |> bytesOf

let createPipeline =
    frame [||] (fun w ->
        P.createShader w vertexShader vertexSpirV
        P.createShader w fragmentShader fragmentSpirV
        P.beginPipeline w pipeline 0L vertexShader 32 2
        P.vertexAttribute w P.VertexFloat32x4 0 0
        P.vertexAttribute w P.VertexFloat32x4 16 1
        P.endReplacePipeline w fragmentShader)

let draw create commandBuffer color clear =
    frame [| triangle color |] (fun w ->
        if create then
            P.createBuffer w vertices 96 (P.BufferVertex ||| P.BufferCopyDst)
            P.createTexture w target size size (P.TextureRenderAttachment ||| P.TextureCopySrc) 0
            P.createView w view target
            P.createBuffer w staging pixelBytes P.BufferCopyDst
        P.writeBuffer w vertices 0
        P.beginEncoder w
        P.beginRenderPass w view true clear
        P.setPipeline w pipeline
        P.setVertexBuffer w vertices
        P.draw w 3 0
        P.endRenderPass w
        P.copyTextureToBuffer w target size size staging
        P.submitEncoder w commandBuffer
        P.readBuffer w staging pixelBytes)

/// Runs test on a new accelerated lane, in its own virglrenderer session, and always closes
/// the lane. test gets a send function: it takes a serial and a frame, and returns no bytes
/// on plain success, or the readback. Any other completion raises.
let withWorkerLane (test: (uint32 -> byte[] -> byte[]) -> unit) =
    // Only an unopened lane asks for the capability, and only that path can open software.
    let cap: Lazy<int64> = lazy (failwith "the worker tried to open a lane by itself")
    let lanes = Array.create (GpuWorker.MaxLane + 1) GpuWorker.Unopened
    let send (serial: uint32) (bytes: byte[]) : byte[] =
        let result = GpuWorker.dispatch cap lanes 1u serial bytes bytes.Length |> ok
        ensure (sprintf "serial %u: lane is not on the GPU" serial) (lanes[1].IsScoped)
        match result with
        | struct (kind, 0u, data, 0u, 0u) when kind = GpuWorker.KindSuccess && data.Length = 0 -> [||]
        | struct (kind, 0u, data, 0u, 0u) when kind = GpuWorker.KindReadback && data.Length > 0 -> data
        | other -> failwithf "serial %u: expected success or a readback; got %A" serial other
    VirglHost.withRenderer (fun () ->
        let mutable passed = false
        try
            GpuWorker.openScoped lanes 1
                (fun () ->
                    new VirglDevice(Gpu1Transport(VirglHost.submitImage, VirglHost.submit, VirglHost.releaseTexture)))
                (fun () -> true)
            |> ignore
            test send
            ensure "The worker asked for the GPU capability" (not cap.IsValueCreated)
            passed <- true
        finally
            match GpuWorker.closeLane lanes 1 with
            | Ok() -> ()
            | Error message when passed -> failwithf "lane cleanup: %s" message
            | Error message -> eprintfn "lane cleanup: %s" message) // Keep the first failure.

/// Runs action, which must make virglrenderer both execute commands and read pixels back.
let onRenderer label (action: unit -> unit) =
    let submissions, reads = VirglHost.submissions, VirglHost.reads.Count
    action ()
    ensure (label + ": virglrenderer drew or read nothing")
        (VirglHost.submissions > submissions && VirglHost.reads.Count > reads)

/// The first frame of testWorker, which accepts it, on sessions that were given no SPIR-V decoder.
let testSessionGate () =
    let refusesFrame label (openSession: VirglDevice -> Service.Session) =
        let device =
            new VirglDevice(Gpu1Transport(VirglHost.submitImage, VirglHost.submit, VirglHost.releaseTexture))
        use session = openSession device // Owns the device.
        session.Submit(1UL, createPipeline, createPipeline.Length) |> rejects label
    VirglHost.withRenderer (fun () ->
        refusesFrame "SPIR-V in a session without decoders" (fun device ->
            new Service.Session(device, Option.None))
        refusesFrame "SPIR-V in a DXBC-only session" (fun device ->
            new Service.Session(device, Option.None, decodeDxbc = Dxbc.decode)))
    printfn "PASS: sessions without a SPIR-V decoder reject the app's create frame"

let testWorker () =
    withWorkerLane (fun send ->
        let drawn (serial: uint32) (color: uint32) (clear: uint32) bytes =
            onRenderer (sprintf "serial %u" serial) (fun () ->
                let data = send serial bytes
                ensure (sprintf "serial %u: wrong readback size %d" serial data.Length) (data.Length = pixelBytes)
                for label, x, y, expected in
                    [ "center", size / 2, size / 2, color
                      "top left", 0, 0, color
                      "top right", size - 1, 0, color
                      "bottom left, exterior", 0, size - 1, clear
                      "bottom right, exterior", size - 1, size - 1, clear ] do
                    let actual = BitConverter.ToUInt32(data, 4 * (y * size + x)) // BGRA8 is ARGB here.
                    if actual <> expected then
                        failwithf "serial %u, %s: %08x, expected %08x" serial label actual expected)
        ensure "serial 1: unexpected readback" ((send 1u createPipeline).Length = 0)
        draw true firstCommands 0xFFFF0000u 0xFF0000FFu |> drawn 2u 0xFFFF0000u 0xFF0000FFu
        draw false secondCommands 0xFF00FFFFu 0xFFFF00FFu |> drawn 3u 0xFF00FFFFu 0xFFFF00FFu)
    printfn "PASS: the worker draws app SPIR-V on virglrenderer, twice with one pipeline"

let testCube () =
    let upstream = Path.Combine(__SOURCE_DIRECTORY__, "../gpu-c/demos/upstream")
    withWorkerLane (fun send -> onRenderer "cube" (fun () -> Cube.run send upstream))
    printfn "PASS: the worker draws the upstream cube shaders on virglrenderer"

testCodec ()
testMalformed ()
testTypeCycle ()
testDebugInfo ()
testNoContraction ()
testSessionGate ()
testWorker ()
testCube ()
