// One production Render/1 session on a physical GPU, shared by Serve.fsx and Posix.fsx.
// Resolved through -I:"$RBT_GPU_SRC"; see serve.sh.
#load "Core/Ir.fs" "Core/IrBinary.fs" "Core/Device.fs" "Backends/SpirV.fs" "Vulkan/VkNative.fs" "Vulkan/VulkanDevice.fs" "Render/Protocol.fs" "Render/Codec.fs" "Render/Client.fs" "Render/Provider.fs" "Render/Service.fs"
#if RBT_VULKAN
#load "Frontends/SpirVReader.fs"
#load "DirectSpirV.fs"
#endif

open System
open System.Buffers.Binary

let headerBytes = 16
let private maxCommandBytes = 4194304
let private maxGrants = 1024
let private maxGrantBytes = 67108864
let maxFrameBytes = headerBytes + maxGrants * 4 + maxCommandBytes + maxGrantBytes

let private word (bytes: byte[]) offset =
    BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(bytes, offset, 4))

/// Validates the fixed header and returns (commandBytes, grantCount).
let header (frame: byte[]) : Result<int * int, string> =
    let commands, grants = word frame 4, word frame 8
    if word frame 0 <> 0x31444E52u then Error "bad RND1 magic"
    // A presentation would make the service copy an image; the high bit of word 8 marks a wide id.
    elif word frame 12 <> 0u || (grants &&& 0x80000000u) <> 0u then Error "RND1 presentation is not allowed"
    elif commands > uint32 maxCommandBytes then Error $"RND1 command bytes {commands} exceed the limit"
    elif grants > uint32 maxGrants then Error $"RND1 grant count {grants} exceeds the limit"
    else Ok(int commands, int grants)

/// Whole envelope size: header, lengths, commands, contiguous grants, zero to three tail padding bytes.
let frameBytes (commandBytes: int) (lengths: byte[]) : Result<int, string> =
    let mutable grants = 0UL
    for offset in 0 .. 4 .. lengths.Length - 4 do
        grants <- grants + uint64 (word lengths offset)
    if grants > uint64 maxGrantBytes then Error $"RND1 grant bytes {grants} exceed the limit"
    else Ok((headerBytes + lengths.Length + commandBytes + int grants + 3) &&& ~~~3)

/// Reads one envelope. Ok None is a clean end of input between frames.
let readFrame (input: System.IO.Stream) : Result<byte[] option, string> =
    try
        let head: byte[] = Array.zeroCreate headerBytes
        let count = input.ReadAtLeast(Span<byte>(head), head.Length, false)
        if count = 0 then Ok Option.None
        elif count < head.Length then Error "truncated RND1 header"
        else
            match header head with
            | Error message -> Error message
            | Ok(commandBytes, grantCount) ->
                let lengths: byte[] = Array.zeroCreate (grantCount * 4)
                input.ReadExactly(lengths, 0, lengths.Length)
                match frameBytes commandBytes lengths with
                | Error message -> Error message
                | Ok total ->
                    let frame: byte[] = Array.zeroCreate total
                    head.CopyTo(frame, 0)
                    lengths.CopyTo(frame, head.Length)
                    let body = head.Length + lengths.Length
                    input.ReadExactly(frame, body, total - body)
                    Ok(Some frame)
    with :? System.IO.IOException as error -> Error $"reading RND1: {error.Message}"

/// Test-only: RBT_RENDER_CAPTURE names a new file that receives every successful frame, concatenated.
let private openCapture () : System.IO.FileStream option =
    let path = Environment.GetEnvironmentVariable "RBT_RENDER_CAPTURE"
    if isNull path then Option.None
    elif not (System.IO.Path.IsPathFullyQualified path) then
        failwith $"RBT_RENDER_CAPTURE must be an absolute path: {path}"
    else
        // CreateNew rejects anything that already exists; buffer size 1 writes frames through.
        Some(new System.IO.FileStream(
            path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.Read, 1))

let private isHardware (name: string) =
    let has (part: string) = name.Contains(part, StringComparison.OrdinalIgnoreCase)
    List.exists has [ "Intel"; "NVIDIA"; "AMD"; "Radeon" ]
    && not (List.exists has [ "llvmpipe"; "lvp"; "lavapipe"; "softpipe"; "swrast"; "swiftshader"; "software"; "cpu" ])

let private release (value: obj) =
    match value with
    | :? IDisposable as disposable -> disposable.Dispose()
    | _ -> ()

let private openDevice () =
    if Environment.GetEnvironmentVariable "RBT_GPU_FORCE_SW" = "1" then
        failwith "RBT_GPU_FORCE_SW=1 conflicts with a hardware-only test"
    match Rbt.Gpu.Vulkan.VulkanDevice.create () with
    | Error message -> failwith $"Vulkan device: {message}"
    | Ok device ->
        let name: string = device.DeviceName
        if not (isHardware name) then
            release (box device)
            failwith $"not an accepted hardware GPU: {name}"
        eprintfn "hardware GPU: %s" name
        device

let private openSession () =
    let device = openDevice ()
    try
#if RBT_VULKAN
        new Rbt.Gpu.Render.Service.Session(device, Option.None, decodeSpirV = DirectSpirV.decode)
#else
        new Rbt.Gpu.Render.Service.Session(device, Option.None)
#endif
    with _ ->
        release (box device)
        reraise ()

let private openHost () =
    let session = openSession ()
    try
        session, openCapture ()
    with _ ->
        release (box session)
        reraise ()

type Host() =
    let session, capture = openHost ()
    let gate = obj ()
    let mutable serial = 0UL
    let mutable submissions = 0
    let mutable readbacks = 0
    let record (frame: byte[]) (length: int) =
        capture |> Option.iter (fun stream -> stream.Write(frame, 0, length))

    /// Successful hardware submissions, and how many of them returned pixels.
    member _.Submissions = submissions
    member _.Readbacks = readbacks

    /// Returns the readback, or an empty array when the frame produced none. Never throws.
    member _.Submit(frame: byte[], length: int) : Result<byte[], string> =
        lock gate (fun () ->
            try
                if length < headerBytes || length > frame.Length then
                    Error $"invalid RND1 frame length {length}"
                else
                    match header frame with
                    | Error message -> Error message
                    | Ok _ ->
                        serial <- serial + 1UL
                        match session.Submit(serial, frame, length) with
                        | Error message -> Error $"submission {serial}: {message}"
                        | Ok(Rbt.Gpu.Render.Service.Image _) ->
                            Error $"submission {serial}: unexpected image output"
                        | Ok Rbt.Gpu.Render.Service.Done ->
                            submissions <- submissions + 1
                            record frame length
                            Ok Array.empty
                        | Ok(Rbt.Gpu.Render.Service.Bytes bytes) ->
                            submissions <- submissions + 1
                            if bytes.Length > 0 then readbacks <- readbacks + 1
                            record frame length
                            Ok bytes
            with error -> Error $"submission {serial}: {error}")

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                try
                    (session :> IDisposable).Dispose()
                finally
                    capture |> Option.iter (fun stream -> stream.Dispose()))
