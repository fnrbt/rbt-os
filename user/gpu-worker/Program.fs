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
[<DllImport("rbt_pal")>]
extern int64 rbt_pal_gpu_open_session(uint64 cap)
[<DllImport("rbt_pal")>]
extern int rbt_pal_gpu_close_session(int64 session)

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
/// lane Unopened again. Leaked is final: the lane may still hold GPU resources.
type Lane =
    | Unopened
    /// A session that needs no GPU context of its own, such as a software one.
    | Open of OpenLane
    /// A session in its own GPU context. dropContext is called once, after the session
    /// is disposed, and tells whether the context is gone.
    | Scoped of OpenLane * dropContext: (unit -> bool)
    | Closed
    | Leaked

/// Disposes the device or its session, then drops the GPU context under it. The context
/// is dropped even if disposal fails. Either step fails by returning false or by raising.
let release (dispose: unit -> bool) (dropContext: unit -> bool) : Result<unit, string> =
    let attempt what step =
        try if step () then [] else [ what + " failed" ]
        with e -> [ what + " failed: " + e.Message ]
    let disposal = attempt "lane cleanup" dispose
    let drop = attempt "GPU context drop" dropContext
    match disposal @ drop with
    | [] -> Ok()
    | errors -> Error(String.concat "; " errors)

/// Opens a VirGL session in the GPU context that dropContext ends. If this raises, the
/// context has been dropped, and the lane is Closed, or Leaked if any cleanup failed.
let openScoped (lanes: Lane[]) index (createDevice: unit -> VirglDevice) (dropContext: unit -> bool) : Session =
    lanes.[index] <- Leaked // Until the lane owns the context or it is known to be gone.
    let mutable created: VirglDevice option = Option.None
    try
        let device = createDevice ()
        created <- Some device
        let exportImage (texture: GpuTexture) (_: TextureDescriptor) (_: uint64) : Result<uint64, string> =
            try Ok(uint64 (device.ExportImage texture))
            with e -> Error e.Message
        let lane =
            { Session = new Session(device, Some exportImage, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
#if RBT_GPU_QA
              Device = Some device
              DrawReported = false
#endif
            }
        lanes.[index] <- Scoped(lane, dropContext)
        lane.Session
    with e ->
        let device = created
        let dispose () =
            match device with
            | Some device -> (device :> IGpuDevice).Dispose()
            | Option.None -> ()
            true
        match release dispose dropContext with
        | Ok() ->
            lanes.[index] <- Closed
            invalidOp e.Message
        | Error cleanup -> invalidOp (e.Message + "; " + cleanup)

/// Opens an Unopened lane's session. Each owns its own device, and each VirGL device its
/// own GPU context, so lanes share no GPU objects. cap is positive, or 0 if there is no
/// GPU. It only opens contexts: a lane that cannot get one fails.
let openSession (cap: int64) (lanes: Lane[]) index : Session =
    if cap > 0L then
        let context = rbt_pal_gpu_open_session (uint64 cap)
        if context < 0L then invalidOp "cannot open a GPU context"
        openScoped lanes index
            (fun () -> new VirglDevice(Gpu1Transport(uint64 context, true)))
            (fun () -> rbt_pal_gpu_close_session context = 0)
    else
        match Software.SoftwareDevice.create () with
        | Ok device ->
            let lane =
                { Session = new Session(device, Option.None, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
#if RBT_GPU_QA
                  Device = Option.None
                  DrawReported = false
#endif
                }
            lanes.[index] <- Open lane
            lane.Session
        | Error message -> invalidOp message

/// Ends the lane's session and GPU context, if it has them. An Error is reported once, by
/// the call that ended the lane, and leaves it Leaked. Otherwise the lane is Closed, unless
/// it was Leaked already. A session that failed has cleaned up after itself, so disposing
/// it raises nothing; its CleanupFailed still tells whether that worked.
let closeLane (lanes: Lane[]) index : Result<unit, string> =
    let close (session: Session) dropContext =
        lanes.[index] <- Leaked // Until the cleanup is known to have succeeded.
        let dispose () =
            (session :> IDisposable).Dispose()
            not session.CleanupFailed
        match release dispose dropContext with
        | Ok() ->
            lanes.[index] <- Closed
            Ok()
        | Error message -> Error message
    match lanes.[index] with
    | Open lane -> close lane.Session (fun () -> true)
    | Scoped(lane, dropContext) -> close lane.Session dropContext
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
    | Open _ | Scoped _ | Closed | Leaked -> ()
    try
        match lanes.[index] with
        | Open lane | Scoped(lane, _) -> submit lane.Session
        | Unopened -> submit (openSession cap.Value lanes index)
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
    | Scoped(({ Device = Some device; DrawReported = false } as state), _) ->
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
