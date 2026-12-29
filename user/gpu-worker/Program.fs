module GpuWorker

open System
open System.Runtime.InteropServices
open Rbt.Gpu
open Rbt.Gpu.Device
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open Rbt.Gpu.Render.Service

[<DllImport("rbt_pal")>]
extern int64 worker_gpu_cap()
[<DllImport("rbt_pal")>]
extern int worker_recv(uint32& tag, uint32& serial, [<Out>] byte[] frame, int capacity)
[<DllImport("rbt_pal")>]
extern int worker_reply(uint32 lane, uint32 serial, uint32 kind, uint32 backend, uint32 ticket, byte[] data, int size, uint32 width, uint32 height)
[<DllImport("rbt_pal")>]
extern void worker_close()
[<DllImport("rbt_pal")>]
extern int64 rbt_pal_write_log(uint64 cap, byte[] message, unativeint length)

/// The largest Render/1 frame: one frozen grant from the multiplexing host, which is
/// RBT_RING_MAX_RECV_GRANT in rbt_ring.h. The command stream inside a frame keeps its
/// own 4 MiB cap, and the ring keeps direct sends, including readbacks, at 4 MiB.
[<Literal>]
let MaxFrameBytes = 16777216

// These mirror worker.c.
[<Literal>]
let MaxLane = 8
[<Literal>]
let CloseFlag = 0x200u
[<Literal>]
let MaxReadbackBytes = 67108864
[<Literal>]
let PeerClosed = -32

/// Each lane's quota for live resources and recordings (256 MiB). The session
/// checks it before allocating anything that a client asks for.
[<Literal>]
let MaxLiveBytes = 268435456UL

[<Literal>]
let KindFailure = 0u
[<Literal>]
let KindReadback = 1u
[<Literal>]
let KindImage = 2u
[<Literal>]
let KindSuccess = 3u

let logError (message: string) =
    let text = Text.Encoding.UTF8.GetBytes("[gpu-worker] " + message)
    rbt_pal_write_log(2UL, text, unativeint text.Length) |> ignore

/// The Gpu/1 capability query failed, or the GPU offers too little. That is an error,
/// not permission to render in software, so it ends the worker.
exception CapsFailed

/// Closed is final: a failed or closed lane never gets another session.
type Lane =
    | Unopened
    | Open of Session
    | Closed

/// Each session owns its own device, so lanes share no GPU objects. cap is positive,
/// or 0 if there is no GPU.
let openSession (cap: int64) : Session =
    if cap > 0L then
        let device = new VirglDevice(Gpu1Transport(uint64 cap, true))
        let exportImage (texture: GpuTexture) (_: TextureDescriptor) (_: uint64) : Result<uint64, string> =
            try Ok(uint64 (device.ExportImage texture))
            with e -> Error e.Message
        new Session(device, Some exportImage, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
    else
        match Software.SoftwareDevice.create () with
        | Ok device -> new Session(device, Option.None, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
        | Error message -> invalidOp message

let closeLane (lanes: Lane[]) index =
    let previous = lanes.[index]
    lanes.[index] <- Closed
    match previous with
    | Open session ->
        try (session :> IDisposable).Dispose()
        with e -> logError ("lane " + string index + " dispose: " + e.Message)
    | Unopened | Closed -> ()

/// A completion's kind, ticket, readback, width and height. The extent is 0, 0 unless
/// the readback is presented pixels.
type Completion = (struct (uint32 * uint32 * byte[] * uint32 * uint32))

/// Runs one request. An Error has closed this lane only, and its message is for the
/// log. Raises CapsFailed if the lane needs a device and the capability is unusable.
let execute (cap: Lazy<int64>) (lanes: Lane[]) index (serial: uint32) (frame: byte[]) length
    : Result<Completion, string> =
    let fail message : Result<Completion, string> =
        closeLane lanes index
        Error message
    let submit (session: Session) : Result<Completion, string> =
        match session.SubmitWithExtent(uint64 serial, frame, length) with
        | Ok(struct (Done, _, _)) -> Ok(struct (KindSuccess, 0u, Array.empty<byte>, 0u, 0u))
        | Ok(struct (Bytes data, _, _)) when data.Length = 0 -> Ok(struct (KindSuccess, 0u, data, 0u, 0u))
        | Ok(struct (Bytes data, width, height)) when data.Length <= MaxReadbackBytes ->
            Ok(struct (KindReadback, 0u, data, width, height))
        | Ok(struct (Bytes _, _, _)) -> fail "readback is too large"
        | Ok(struct (Image ticket, _, _)) when ticket > 0UL && ticket <= uint64 UInt32.MaxValue ->
            Ok(struct (KindImage, uint32 ticket, Array.empty<byte>, 0u, 0u))
        | Ok(struct (Image _, _, _)) -> fail "invalid image ticket"
        | Error message -> fail message
    // Outside the try, so that a bad capability is never just this lane's failure.
    match lanes.[index] with
    | Unopened -> if cap.Value < 0L then raise CapsFailed
    | Open _ | Closed -> ()
    try
        match lanes.[index] with
        | Open session -> submit session
        | Unopened ->
            let session = openSession cap.Value
            lanes.[index] <- Open session
            submit session
        // Not an Error, so a client cannot flood the log through a dead lane.
        | Closed -> Ok(struct (KindFailure, 0u, Array.empty<byte>, 0u, 0u))
    with e -> fail e.Message

/// Runs one ring message: a request, or the end of a lane, which never needs the GPU.
let dispatch (cap: Lazy<int64>) (lanes: Lane[]) (tag: uint32) (serial: uint32) (frame: byte[]) length
    : Result<Completion, string> =
    let index = int (tag &&& ~~~CloseFlag)
    if tag &&& CloseFlag <> 0u then
        closeLane lanes index
        Ok(struct (KindSuccess, 0u, Array.empty<byte>, 0u, 0u))
    else execute cap lanes index serial frame length

/// 2 for VirGL, 1 for software. Before the first session there is no backend, which
/// also reports 1 because a completion has no third value.
let backendOf (cap: Lazy<int64>) = if cap.IsValueCreated && cap.Value > 0L then 2u else 1u

/// Serves until the ring ends and returns its negative status. The lane comes
/// only from the tag worker_recv has checked, never from the payload.
let serve (cap: Lazy<int64>) (lanes: Lane[]) =
    // One frame for all lanes, so no request can size an allocation here. worker_recv
    // stores grants straight into it, touching only the pages each one needs.
    let frame = Array.zeroCreate<byte> MaxFrameBytes
    let mutable status = 0
    while status >= 0 do
        let mutable tag = 0u
        let mutable serial = 0u
        let length = worker_recv(&tag, &serial, frame, frame.Length)
        if length < 0 then status <- length
        else
            let lane = tag &&& ~~~CloseFlag
            let struct (kind, ticket, data, width, height) =
                match dispatch cap lanes tag serial frame length with
                | Ok completion -> completion
                | Error message ->
                    logError ("lane " + string lane + ": " + message)
                    struct (KindFailure, 0u, Array.empty<byte>, 0u, 0u)
            status <- worker_reply(lane, serial, kind, backendOf cap, ticket, data, data.Length, width, height)
    status

// test_worker.fsx loads this file as a script, which has no entry point.
#if !INTERACTIVE
[<EntryPoint>]
#endif
let main _ =
    // Indexed by lane tag; slot 0 is unused.
    let lanes = Array.create (MaxLane + 1) Unopened
    // The GPU may be bound after this process starts, so ask only when a request first
    // needs a device. The answer is kept, so every lane has the same backend for good.
    let cap = lazy (worker_gpu_cap())
    try
        try
            let status = serve cap lanes
            if status = PeerClosed then 0
            else
                logError ("ring failed (" + string status + ")")
                1
        with
        | CapsFailed ->
            logError "Gpu/1 caps failed or insufficient"
            1
        | e ->
            logError e.Message
            1
    finally
        for index in 1 .. MaxLane do closeLane lanes index
        worker_close()
