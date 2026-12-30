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
/// Marks the startup control, which opens nothing by itself: see receive. worker_recv
/// accepts it only from the trusted multiplexing host, and never with another flag.
[<Literal>]
let AcceleratedFlag = 0x800u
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

// The profile bits, sent in the startup reply's metadata word (see startupMetadata).
/// The stencil probe passed on the lane's own device.
[<Literal>]
let ProfileStencil = 1u
/// The lane's transport negotiated 24 descriptors instead of 16.
[<Literal>]
let ProfileDescriptors24 = 2u

/// The tag without its known flags. Unknown flags stay, so they never name a valid lane.
let laneOf (tag: uint32) = tag &&& ~~~(CloseFlag ||| RecycleFlag ||| AcceleratedFlag)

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

/// Opens a VirGL session in the GPU context that dropContext ends. createDevice also returns
/// a check, which runs once, after this function owns the device and before the session
/// exists. If anything raises, the device and the context have been released, and the lane
/// is Closed, or Leaked if any cleanup failed.
let openChecked (lanes: Lane[]) index (createDevice: unit -> VirglDevice * (unit -> unit)) (dropContext: unit -> bool)
    : Session =
    lanes.[index] <- Leaked // Until the lane owns the context or it is known to be gone.
    let mutable created: VirglDevice option = Option.None
    try
        let device, check = createDevice ()
        created <- Some device
        check ()
        let exportImage (texture: GpuTexture) (_: TextureDescriptor) (_: uint64) : Result<uint64, string> =
            try Ok(uint64 (device.ExportImage texture))
            with e -> Error e.Message
        let lane =
#if RBT_VULKAN
            { Session =
                new Session(
                    device, Some exportImage, decodeDxbc = Dxbc.decode, decodeSpirV = SpirV.decode,
                    maxLiveBytes = MaxLiveBytes)
#else
            { Session = new Session(device, Some exportImage, decodeDxbc = Dxbc.decode, maxLiveBytes = MaxLiveBytes)
#endif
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

/// openChecked for a device that needs no check.
let openScoped (lanes: Lane[]) index (createDevice: unit -> VirglDevice) (dropContext: unit -> bool) : Session =
    openChecked lanes index (fun () -> createDevice (), ignore) dropContext

/// Opens a GPU context of its own for one lane. cap is positive.
let openContext (cap: int64) : int64 =
    let context = rbt_pal_gpu_open_session (uint64 cap)
    if context < 0L then invalidOp "cannot open a GPU context"
    context

/// The profile bits, 1 or 3, which say what the startup lane's own device was verified to
/// support. stencil is the result of StencilProbe.verify: false means that the hardware
/// drew wrong pixels, not that a feature is absent, so there is no profile without it.
/// Raises on false, and on a descriptor budget that no profile describes.
let profileBits (descriptors: int) (stencil: bool) : uint32 =
    if not stencil then invalidOp "stencil probe drew wrong pixels"
    let limits =
        match descriptors with
        | 24 -> ProfileDescriptors24
        | 16 -> 0u
        | other -> invalidOp ("unsupported descriptor budget " + string other)
    limits ||| ProfileStencil

/// Opens an Unopened lane's session on the GPU and returns its profile bits. The profile
/// is taken from the lane's own transport and device, before its session exists. If the
/// stencil probe raises or returns false, openChecked disposes the device, then drops the
/// context, and no session is created. Only openStartupLane calls it.
let private openProfiled (cap: int64) (lanes: Lane[]) index : uint32 =
    let context = openContext cap
    let bits = ref 0u // Not a valid profile: startupMetadata refuses it.
    openChecked lanes index
        (fun () ->
            let transport = Gpu1Transport(uint64 context, true)
            let device = new VirglDevice(transport)
            let check () =
                let stencil = Rbt.Gpu.Virgl.StencilProbe.verify (device :> IGpuDevice)
                // Raises if stencil is false, so the device is released as for an exception.
                bits.Value <- profileBits transport.NegotiatedDescriptors stencil
            device, check)
        (fun () -> rbt_pal_gpu_close_session context = 0)
    |> ignore
    bits.Value

/// Opens an Unopened lane's session. Each owns its own device, and each VirGL device its
/// own GPU context, so lanes share no GPU objects. cap is positive, or 0 if there is no
/// GPU. It only opens contexts: a lane that cannot get one fails.
let openSession (cap: int64) (lanes: Lane[]) index : Session =
    if cap > 0L then
        let context = openContext cap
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
/// Requests start at serial 1, so serial 0 never opens a lane or asks for the GPU. That
/// covers a startup challenge that arrives outside the startup handshake.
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
    match lanes.[index] with
    | Unopened when serial = 0u -> fail "serial 0 cannot open a lane"
    | state ->
        // Outside the try, so that a bad capability is never just this lane's failure.
        match state with
        | Unopened -> if cap.Value < 0L then raise CapsFailed
        | Open _ | Scoped _ | Closed | Leaked -> ()
        try
            match state with
            | Open lane | Scoped(lane, _) -> submit lane.Session
            | Unopened -> submit (openSession cap.Value lanes index)
            // Not an Error, so a client cannot flood the log through a dead lane.
            | Closed | Leaked -> Ok(struct (KindFailure, 0u, Array.empty<byte>, 0u, 0u))
        with e -> fail e.Message

/// Closes a lane that has not been opened, so that no later request opens it in software.
/// Any other lane, and an index that names none, is left as it is.
let closeUnopened (lanes: Lane[]) index =
    if index >= 1 && index <= MaxLane then
        match lanes.[index] with
        | Unopened -> lanes.[index] <- Closed
        | Open _ | Scoped _ | Closed | Leaked -> ()

/// Runs one ring message outside the startup handshake: a request, or the end of a lane,
/// which never needs the GPU. A startup control is too late here. It is refused without
/// asking for the GPU, and an active lane keeps its session.
/// A dedicated client's close is final and always succeeds. The trusted host's close
/// succeeds only if everything was released; the lane then starts over, with a new
/// session whose serials and handles start at 1. Otherwise the lane stays dead.
let dispatch (cap: Lazy<int64>) (lanes: Lane[]) (tag: uint32) (serial: uint32) (frame: byte[]) length
    : Result<Completion, string> =
    let index = int (laneOf tag)
    if tag &&& AcceleratedFlag <> 0u then
        closeUnopened lanes index
        Error "accelerated open: not the worker's first message"
    elif tag &&& CloseFlag = 0u then execute cap lanes index serial frame length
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

// The startup handshake opens lane 1 on the GPU or not at all. All integers are
// little-endian.
//
//   host -> worker  control    tag 0x801, serial 0, length 0
//   host -> worker  challenge  tag 1, serial 0, length 4: the challenge as a uint32
//   worker -> host  reply      lane 1, metadata, KindSuccess, backend 2, ticket 0,
//                              no data, extent 0, 0
//
//   challenge = 0x80000000 ||| (spawn <<< 2), where spawn is the host's serial for this
//               worker process, 1 .. 0x1FFFFFFF. Bits 0 and 1 are 0.
//   metadata  = challenge ||| ProfileStencil [||| ProfileDescriptors24]
//
// The control must be the first message since the worker started, and the challenge the
// next one. The host queues both before it waits. In this reply only, the metadata is sent
// where other replies have their request's serial. It is not a serial, and the handshake
// uses none up: the lane's first request still has serial 1.
//
// Any mismatch ends the worker, after a KindFailure reply with serial 0 if the ring still
// works. Nothing asks for the GPU before both messages are valid. A control that comes
// later is refused by dispatch, and a challenge that comes later by execute.

/// The only lane that the handshake opens.
[<Literal>]
let StartupLane = 1u
/// Set in every challenge.
[<Literal>]
let ChallengeMarker = 0x80000000u
/// The bits of a challenge that hold the host's spawn serial.
[<Literal>]
let ChallengeSpawnMask = 0x7FFFFFFCu

/// Checks the handshake's first message.
let checkControl (tag: uint32) (serial: uint32) length : Result<unit, string> =
    if tag <> (StartupLane ||| AcceleratedFlag) then Error "startup control: wrong tag"
    elif serial <> 0u then Error "startup control: nonzero serial"
    elif length <> 0 then Error "startup control: unexpected payload"
    else Ok()

/// Checks the handshake's second message and returns its challenge. Only the first length
/// bytes of the frame belong to the message.
let checkChallenge (tag: uint32) (serial: uint32) (frame: byte[]) length : Result<uint32, string> =
    if tag <> StartupLane then Error "startup challenge: wrong tag"
    elif serial <> 0u then Error "startup challenge: nonzero serial"
    elif length <> 4 then Error "startup challenge: wrong length"
    else
        let challenge =
            uint32 frame.[0] ||| (uint32 frame.[1] <<< 8) ||| (uint32 frame.[2] <<< 16) ||| (uint32 frame.[3] <<< 24)
        if (challenge &&& ~~~ChallengeSpawnMask) <> ChallengeMarker then
            Error "startup challenge: wrong marker or low bits"
        elif (challenge &&& ChallengeSpawnMask) = 0u then Error "startup challenge: spawn serial is 0"
        else Ok challenge

/// The startup reply's metadata word: a checked challenge and the bits from profileBits.
/// Raises on any other bits.
let startupMetadata (challenge: uint32) (bits: uint32) : uint32 =
    if bits <> ProfileStencil && bits <> (ProfileStencil ||| ProfileDescriptors24) then
        invalidOp "startup: invalid profile bits"
    challenge ||| bits

/// Opens the startup lane on the GPU, never in software, and returns its profile bits. It
/// submits nothing to the session, so the first request still has serial 1. An Error leaves
/// a lane that was in use as it was, and an Unopened one Closed (Leaked if cleanup failed),
/// so no later request can open it in software. Raises CapsFailed if the capability is
/// unusable. Only receive calls it, once both handshake messages are valid.
let private openStartupLane (cap: Lazy<int64>) (lanes: Lane[]) : Result<uint32, string> =
    let index = int StartupLane
    match lanes.[index] with
    | Open _ | Scoped _ | Closed | Leaked -> Error "accelerated open: lane is not unopened"
    | Unopened ->
        lanes.[index] <- Closed // Unless openProfiled succeeds, whatever is raised.
        if cap.Value < 0L then raise CapsFailed
        elif cap.Value = 0L then Error "accelerated open: no GPU"
        else
            try Ok(openProfiled cap.Value lanes index)
            with e -> Error("accelerated open: " + e.Message)

/// How far the worker is with its handshake. The cases are private, so other code can reach
/// AwaitingChallenge only by passing a valid control to receive.
type Phase =
    private
    | Starting
    | AwaitingChallenge
    | Serving

/// The phase of a worker that has received no message.
let newPhase () : Phase = Starting

/// What serve does after one message.
type Step =
    /// The control was valid. There is no reply until the challenge has come.
    | Wait
    /// The handshake opened the startup lane. Reply with this metadata word.
    | Started of metadata: uint32
    /// The handshake failed. Reply with a failure on this lane, then end the worker.
    | Refused of lane: uint32 * message: string
    /// The message was not part of a handshake. Reply with its completion.
    | Completed of Result<Completion, string>

/// Runs any ring message. This is the only way to open a lane with a verified profile: a
/// new worker's first message must be the control and its next one the challenge. Raises
/// CapsFailed if the capability is needed and unusable.
let receive (cap: Lazy<int64>) (lanes: Lane[]) (phase: Phase) (tag: uint32) (serial: uint32) (frame: byte[]) length
    : struct (Phase * Step) =
    match phase with
    | Starting when (tag &&& AcceleratedFlag) <> 0u ->
        match checkControl tag serial length with
        | Ok() -> struct (AwaitingChallenge, Wait)
        | Error message ->
            closeUnopened lanes (int (laneOf tag))
            struct (Serving, Refused(laneOf tag, message))
    | AwaitingChallenge ->
        match checkChallenge tag serial frame length with
        | Error message ->
            closeUnopened lanes (int StartupLane)
            struct (Serving, Refused(StartupLane, message))
        | Ok challenge ->
            match openStartupLane cap lanes with
            | Ok bits -> struct (Serving, Started(startupMetadata challenge bits))
            | Error message -> struct (Serving, Refused(StartupLane, message))
    | Starting | Serving -> struct (Serving, Completed(dispatch cap lanes tag serial frame length))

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

/// Refuses the startup handshake and ends the worker by raising. A handshake can only be a
/// worker's first messages, so the host needs a new worker for another try.
let failStartup (cap: Lazy<int64>) (lane: uint32) (message: string) : unit =
    // The reply's own status does not matter, because the worker ends either way.
    worker_reply(lane, 0u, KindFailure, backendOf cap, 0u, Array.empty<byte>, 0, 0u, 0u) |> ignore
    invalidOp message

/// Serves until the ring ends and returns its negative status. The lane comes
/// only from the tag worker_recv has checked, never from the payload. Raises if the startup
/// handshake fails.
let serve (cap: Lazy<int64>) (lanes: Lane[]) =
    // One frame for all lanes, so no request can size an allocation here. worker_recv
    // stores grants straight into it, touching only the pages each one needs.
    let frame = Array.zeroCreate<byte> MaxFrameBytes
    let mutable status = 0
    let mutable phase = newPhase ()
    while status >= 0 do
        let mutable tag = 0u
        let mutable serial = 0u
        let length = worker_recv(&tag, &serial, frame, frame.Length)
        if length < 0 then
            // The ring has ended, so there is nobody to reply to.
            if phase = AwaitingChallenge then
                invalidOp ("startup challenge: missing (" + string length + ")")
            status <- length
        else
            let struct (next, step) = receive cap lanes phase tag serial frame length
            phase <- next
            match step with
            | Wait -> ()
            | Refused(lane, message) -> failStartup cap lane message
            | Started metadata ->
                status <- worker_reply(StartupLane, metadata, KindSuccess, 2u, 0u, Array.empty<byte>, 0, 0u, 0u)
            | Completed result ->
                let lane = laneOf tag
                let struct (kind, ticket, data, width, height) =
                    match result with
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
