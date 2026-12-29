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
/// Added by worker_recv, never by a peer: this close came from the trusted
/// multiplexing host, so the lane can be opened again.
[<Literal>]
let RecycleFlag = 0x400u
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

type OpenLane =
    { Session: Session
#if RBT_GPU_QA
      Device: VirglDevice option
      mutable DrawReported: bool
#endif
    }

/// A failed or closed lane refuses requests. Only the trusted host can make a Closed
/// lane Unopened again. Leaked is final: the lane's device may still hold resources.
type Lane =
    | Unopened
    | Open of OpenLane
    | Closed
    | Leaked

/// Each session owns its own device, so lanes share no GPU objects. cap is positive,
/// or 0 if there is no GPU.
let openSession (cap: int64) : OpenLane =
    if cap > 0L then
        let device = new VirglDevice(Gpu1Transport(uint64 cap, true))
        let exportImage (texture: GpuTexture) (_: TextureDescriptor) (_: uint64) : Result<uint64, string> =
            try Ok(uint64 (device.ExportImage texture))
            with e -> Error e.Message
        { Session = new Session(device, Some exportImage, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
#if RBT_GPU_QA
          Device = Some device
          DrawReported = false
#endif
        }
    else
        match Software.SoftwareDevice.create () with
        | Ok device ->
            { Session = new Session(device, Option.None, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
#if RBT_GPU_QA
              Device = Option.None
              DrawReported = false
#endif
            }
        | Error message -> invalidOp message

/// Ends the lane's session, if it has one. An Error is reported once, by the call that
/// ended the lane, and leaves it Leaked. Otherwise the lane is Closed, unless it was
/// Leaked already. A session that failed has cleaned up after itself, so disposing it
/// raises nothing; its CleanupFailed still tells whether that worked.
let closeLane (lanes: Lane[]) index : Result<unit, string> =
    match lanes.[index] with
    | Open lane ->
        lanes.[index] <- Leaked // Until the cleanup is known to have succeeded.
        try
            (lane.Session :> IDisposable).Dispose()
            if lane.Session.CleanupFailed then Error "lane cleanup failed"
            else
                lanes.[index] <- Closed
                Ok()
        with e -> Error("lane cleanup failed: " + e.Message)
    | Unopened ->
        lanes.[index] <- Closed
        Ok()
    | Closed | Leaked -> Ok()

/// A completion's kind, ticket, readback, width and height. The extent is 0, 0 unless
/// the readback is presented pixels.
type Completion = (struct (uint32 * uint32 * byte[] * uint32 * uint32))

/// Runs one request. An Error has closed this lane only, and its message is for the
/// log. Raises CapsFailed if the lane needs a device and the capability is unusable.
let execute (cap: Lazy<int64>) (lanes: Lane[]) index (serial: uint32) (frame: byte[]) length
    : Result<Completion, string> =
    let fail message : Result<Completion, string> =
        match closeLane lanes index with
        | Ok() -> Error message
        | Error cleanup -> Error(message + "; " + cleanup)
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
    | Open _ | Closed | Leaked -> ()
    try
        match lanes.[index] with
        | Open lane -> submit lane.Session
        | Unopened ->
            let lane = openSession cap.Value
            lanes.[index] <- Open lane
            submit lane.Session
        // Not an Error, so a client cannot flood the log through a dead lane.
        | Closed | Leaked -> Ok(struct (KindFailure, 0u, Array.empty<byte>, 0u, 0u))
    with e -> fail e.Message

/// Runs one ring message: a request, or the end of a lane, which never needs the GPU.
/// A dedicated client's close is final and always succeeds. The trusted host's close
/// succeeds only if everything was released; the lane then starts over, with a new
/// session whose serials and handles start at 1. Otherwise the lane stays dead.
let dispatch (cap: Lazy<int64>) (lanes: Lane[]) (tag: uint32) (serial: uint32) (frame: byte[]) length
    : Result<Completion, string> =
    let index = int (tag &&& ~~~(CloseFlag ||| RecycleFlag))
    if tag &&& CloseFlag = 0u then execute cap lanes index serial frame length
    else
        let result = closeLane lanes index
        let success: Completion = struct (KindSuccess, 0u, Array.empty<byte>, 0u, 0u)
        if tag &&& RecycleFlag = 0u then
            match result with
            | Ok() -> ()
            | Error message -> logError ("lane " + string index + ": " + message)
            Ok success
        else
            match result, lanes.[index] with
            | Ok(), Closed ->
                lanes.[index] <- Unopened
                Ok success
            | Ok(), _ -> Error "lane cannot be reused: an earlier cleanup failed"
            | Error message, _ -> Error message

/// 2 for VirGL, 1 for software. Before the first session there is no backend, which
/// also reports 1 because a completion has no third value.
let backendOf (cap: Lazy<int64>) = if cap.IsValueCreated && cap.Value > 0L then 2u else 1u

#if RBT_GPU_QA
/// Logs the first image of each session that contains depth-tested indexed draws. Call
/// it once the image's completion has been sent. The peer sees none of this.
let reportDraws (lanes: Lane[]) (lane: uint32) (serial: uint32) (ticket: uint32) =
    match lanes.[int lane] with
    | Open({ Device = Some device; DrawReported = false } as state) ->
        let struct (draws, indices) = device.LastExportDraws
        if draws > 0 then
            state.DrawReported <- true
            let text =
                "[GPU-DRAW] lane=" + string lane + " serial=" + string serial + " ticket=" + string ticket
                + " indexed=" + string draws + " indices=" + string indices + " depth=1"
            let bytes = Text.Encoding.UTF8.GetBytes text
            rbt_pal_write_log(2UL, bytes, unativeint bytes.Length) |> ignore
    | _ -> ()
#endif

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
            let lane = tag &&& ~~~(CloseFlag ||| RecycleFlag)
            let struct (kind, ticket, data, width, height) =
                match dispatch cap lanes tag serial frame length with
                | Ok completion -> completion
                | Error message ->
                    logError ("lane " + string lane + ": " + message)
                    struct (KindFailure, 0u, Array.empty<byte>, 0u, 0u)
            status <- worker_reply(lane, serial, kind, backendOf cap, ticket, data, data.Length, width, height)
#if RBT_GPU_QA
            if status >= 0 && kind = KindImage then reportDraws lanes lane serial ticket
#endif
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
        for index in 1 .. MaxLane do
            match closeLane lanes index with
            | Ok() -> ()
            | Error message -> logError ("lane " + string index + ": " + message)
        worker_close()
