/// Translates VGW1 requests from the host into Render/1 frames. The process holds no GPU
/// authority: the host executes every frame, and this side sees only results and leases.
module VirglWorkerProgram

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Runtime.InteropServices
open Rbt.Gpu.Render
open Rbt.Gpu.Frontends

[<DllImport("rbt_pal")>]
extern int worker_isolate()
[<DllImport("rbt_pal")>]
extern int worker_wait()
[<DllImport("rbt_pal")>]
extern int worker_take(uint32 tag, [<Out>] uint32[] header, [<Out>] byte[] payload, int size)
[<DllImport("rbt_pal")>]
extern int worker_send(uint32 tag, uint32[] header, byte[] payload, int size)
[<DllImport("rbt_pal")>]
extern void worker_close()
[<DllImport("rbt_pal")>]
extern int64 rbt_pal_write_log(uint64 cap, byte[] message, unativeint length)

// Ring tags. An answer has the tag of its question. READY is in admission.fs.
[<Literal>]
let TagRequest = 1u
[<Literal>]
let TagOpen = 2u
[<Literal>]
let TagRender = 3u
[<Literal>]
let TagRelease = 4u
[<Literal>]
let TagClose = 5u

/// payload_max in worker.c.
[<Literal>]
let MaxPayloadBytes = 16777216
/// Completions received but not yet waited for.
[<Literal>]
let MaxCompletions = 8
[<Literal>]
let PeerClosed = -32

[<Literal>]
let RequestHeaderBytes = 32
[<Literal>]
let ReplyHeaderBytes = 36
[<Literal>]
let OpOpen = 1u
[<Literal>]
let OpSubmit = 4u
[<Literal>]
let OpClose = 7u

/// The value word of a request: whether it is a client's, or the host's own calibration.
[<Literal>]
let NormalRequest = 0u
[<Literal>]
let CalibrationRequest = 1u
/// Both the epoch and the context of the calibration stream.
[<Literal>]
let CalibrationId = 1u
[<Literal>]
let MaxCalibrationRequests = 128
/// For all calibration requests together, with their VGW1 headers.
[<Literal>]
let MaxCalibrationBytes = 524288

let word (data: byte[]) offset = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(data, offset, 4))

let log (message: string) =
    let text = Text.Encoding.UTF8.GetBytes message
    rbt_pal_write_log(2UL, text, unativeint text.Length) |> ignore

/// One received message. worker.c has checked its tag and payload size.
[<Struct>]
type Message = { Epoch: uint32; Serial: uint32; Value: uint32; Payload: byte[] }

/// The synchronous link to the host. Its first failure closes it for good, and the main
/// loop then ends the process, whatever the translator made of the error it was given.
[<Sealed>]
type Link() =
    let mutable failure: string option = None

    member _.Failure = failure

    member _.Fail<'a>(reason: string) : Result<'a, string> =
        if failure.IsNone then
            failure <- Some reason
            worker_close()
        Error reason

    member link.Send(tag: uint32, epoch: uint32, serial: uint32, value: uint32, payload: byte[]) : Result<unit, string> =
        match failure with
        | Some reason -> Error reason
        | None ->
            let header = [| epoch; serial; value; uint32 payload.Length |]
            let status = worker_send(tag, header, payload, payload.Length)
            if status < 0 then link.Fail("send " + string tag + " failed (" + string status + ")") else Ok()

    /// Blocks for one message with this tag. An Error is the transport's status.
    member _.Receive(tag: uint32) : Result<Message, int> =
        let size = worker_wait()
        if size < 0 then Error size
        else
            let header = Array.zeroCreate<uint32> 4
            let payload = Array.zeroCreate<byte> size
            let status = worker_take(tag, header, payload, size)
            if status < 0 then Error status
            else Ok { Epoch = header.[0]; Serial = header.[1]; Value = header.[2]; Payload = payload }

    /// Sends one RPC and blocks for its answer, which must repeat tag, epoch and serial.
    member link.Call(tag: uint32, epoch: uint32, serial: uint32, value: uint32, payload: byte[]) : Result<Message, string> =
        match link.Send(tag, epoch, serial, value, payload) with
        | Error reason -> Error reason
        | Ok() ->
            match link.Receive tag with
            | Error status -> link.Fail("answer " + string tag + " failed (" + string status + ")")
            | Ok answer when answer.Epoch <> epoch || answer.Serial <> serial ->
                link.Fail("answer " + string tag + " is for another call")
            | Ok answer -> Ok answer

    /// An RPC without payload either way, answered with exactly this value.
    member link.Control(tag: uint32, epoch: uint32, value: uint32, expected: uint32) : Result<unit, string> =
        match link.Call(tag, epoch, 0u, value, Array.empty) with
        | Error reason -> Error reason
        | Ok answer when answer.Value <> expected || answer.Payload.Length <> 0 ->
            link.Fail("invalid answer " + string tag)
        | Ok _ -> Ok()

#if VIRGL_DIAGNOSTICS
/// Draw lines for the whole process, whatever its epochs and contexts.
[<Literal>]
let MaxDrawLogs = 32

/// Reports the first successful SUBMITs that draw, each with only its own completed
/// commands. It decodes frames only during a client's SUBMIT, and none once the budget is
/// spent. It is never told of a calibration request, so it ignores those frames too.
[<Sealed>]
type Telemetry() =
    let mutable budget = MaxDrawLogs
    let mutable scanning = false
    let mutable shaders = 0
    let mutable draws = 0
    let mutable rejected = false

    member _.BeginRequest(request: byte[]) =
        scanning <- budget > 0 && word request 4 = OpSubmit
        shaders <- 0
        draws <- 0

    member _.Completed(serial: uint64, frame: byte[]) =
        if scanning then
            let decoded =
                Service.decode serial frame frame.Length
                |> Result.bind (fun struct (batch, _) -> Codec.decode batch.Commands)
            match decoded with
            | Ok commands ->
                for command in commands do
                    match command with
                    | Protocol.Command.CreateShaderModule _ -> shaders <- shaders + 1
                    | Protocol.Command.Draw _ | Protocol.Command.DrawIndexed _ -> draws <- draws + 1
                    | _ -> ()
            | Error _ ->
                // The host has executed this frame, so only the counts are lost, for good.
                scanning <- false
                budget <- 0
                log "[virgl-worker] a completed frame cannot be counted"

    /// Call this with each reply. It never logs anything that the guest can choose freely
    /// except numbers, and at most one rejection for the whole process.
    member _.EndRequest(request: byte[], reply: byte[]) =
        let op = word request 4
        if word reply 32 <> 0u then
            if not rejected then
                rejected <- true
                // The stream's first packet, not necessarily the one that was refused.
                let opcode =
                    if op = OpSubmit && request.Length >= RequestHeaderBytes + 4 then
                        word request RequestHeaderBytes &&& 0xFFu
                    else 0u
                log ("[VGW1] reject op=" + string op + " first-opcode=" + string opcode
                     + " size=" + string (request.Length - RequestHeaderBytes))
        elif scanning && draws > 0 then
            budget <- budget - 1
            log ("[VGW1] draw epoch=" + string (word request 8) + " seq=" + string (word request 12)
                 + " shaders=" + string shaders + " draws=" + string draws)

let telemetry = Telemetry()
#endif

/// Runs one frame on the host. The call returns with the frame's completion.
let render (link: Link) epoch (serial: uint64) (frame: byte[]) : Result<Service.Output, string> =
    if serial = 0UL || serial > uint64 UInt32.MaxValue then Error "render serial out of range"
    elif frame.Length = 0 || frame.Length > MaxPayloadBytes then Error "render frame size out of range"
    else
        match link.Call(TagRender, epoch, uint32 serial, 0u, frame) with
        | Error reason -> Error reason
        | Ok answer when answer.Payload.Length > 0 ->
            if answer.Value = 0u then Ok(Service.Output.Bytes answer.Payload)
            else link.Fail "render answer has both bytes and an image"
        | Ok answer when answer.Value > 0u -> Ok(Service.Output.Image(uint64 answer.Value))
        | Ok _ -> Ok Service.Output.Done

/// Opens the epoch's lane on the host. The translator closes it before it opens the next.
let openLane (link: Link) (epoch: uint32) (ctx: uint32) : Result<VirglWorker.Lane, string> =
    match link.Call(TagOpen, epoch, 0u, ctx, Array.empty) with
    | Error reason -> Error reason
    | Ok opened when VirglAdmission.openProfile opened.Value opened.Payload.Length < 0 ->
        link.Fail("invalid answer " + string TagOpen)
    | Ok opened ->
        // Only the host's validated answer sets the profile, never the guest.
        let provider = VirglAdmission.openProfile opened.Value opened.Payload.Length
        let profile: Rbt.Gpu.Frontends.Virgl.Profile =
            { Stencil = (provider &&& VirglAdmission.providerStencil) <> 0
              ExtendedDescriptors = (provider &&& VirglAdmission.providerDescriptors) <> 0 }
        let completions = Queue<struct (uint64 * Service.Output)>()
        let closed = ref false
        let push (serial: uint64) (frame: byte[]) : Result<unit, string> =
            if closed.Value then Error "lane is closed"
            // Checked first: a frame that was sent always has room for its completion.
            elif completions.Count >= MaxCompletions then Error Protocol.QueueFull
            else
                match render link epoch serial frame with
                | Error reason -> Error reason
                | Ok output ->
                    completions.Enqueue(struct (serial, output))
#if VIRGL_DIAGNOSTICS
                    telemetry.Completed(serial, frame)
#endif
                    Ok()
        // Every completion is already here, so there is never anything to wait for.
        let wait (serial: uint64) (_: uint64) : Result<Service.Output, string> option =
            if completions.Count = 0 then Some(Error "no completion is outstanding")
            else
                let struct (next, output) = completions.Peek()
                if next <> serial then Some(Error "completion has another serial")
                else
                    completions.Dequeue() |> ignore
                    Some(Ok output)
        // These two cannot return an error. A failure stays in the link, which ends the process.
        let release (lease: uint32) =
            if not closed.Value then link.Control(TagRelease, epoch, lease, lease) |> ignore
        let close () =
            if not closed.Value then
                closed.Value <- true
                // The host drops the epoch's leases, including any still queued here.
                completions.Clear()
                link.Control(TagClose, epoch, 0u, 0u) |> ignore
        Ok { Backend = VirglAdmission.hardwareBackend; Profile = profile; Push = push; Wait = wait; Release = release; Close = close }

/// Runs one VGW1 request of this kind and returns its reply. An Error ends the process.
let handle (link: Link) (worker: VirglWorker.Worker) (kind: uint32) (message: Message) : Result<byte[], string> =
    let request = message.Payload
    if request.Length < RequestHeaderBytes || message.Value <> kind
       || message.Epoch <> word request 8 || message.Serial <> word request 12 then
        link.Fail "malformed request"
    else
#if VIRGL_DIAGNOSTICS
        if kind = NormalRequest then telemetry.BeginRequest request
#endif
        let reply = worker.Handle request
        match link.Failure with
        | Some reason -> Error reason // No reply can vouch for work on a broken link.
        | None ->
            if reply.Length < ReplyHeaderBytes || reply.Length > MaxPayloadBytes then
                link.Fail "malformed reply"
            else
#if VIRGL_DIAGNOSTICS
                if kind = NormalRequest then telemetry.EndRequest(request, reply)
#endif
                Ok reply

/// Runs one client request and sends its reply. An Error ends the process.
let answer (link: Link) (worker: VirglWorker.Worker) (message: Message) : Result<unit, string> =
    match handle link worker NormalRequest message with
    | Error reason -> Error reason
    | Ok reply -> link.Send(TagRequest, message.Epoch, message.Serial, 0u, reply)

/// Serves the host's calibration stream, from its first request to its first successful
/// CLOSE. It has a translator and a lane of its own, and leaves nothing for the clients.
/// A refused request is only reported: the host judges the results. An Error ends the process.
let calibrate (link: Link) (first: Message) : Result<unit, string> =
    let lane: VirglWorker.Lane option ref = ref None
    let openOnce (epoch: uint32) (ctx: uint32) : Result<VirglWorker.Lane, string> =
        if epoch <> CalibrationId || ctx <> CalibrationId || lane.Value.IsSome then
            link.Fail "invalid calibration lane"
        else
            let opened = openLane link epoch ctx
            match opened with
            | Ok it -> lane.Value <- Some it
            | Error _ -> ()
            opened
    use worker = new VirglWorker.Worker(fun epoch ctx -> openOnce epoch ctx)
    let mutable next: Result<Message, int> = Ok first
    let mutable count = 0
    let mutable bytes = 0
    let mutable finished = false
    let mutable result: Result<unit, string> = Ok()
    let mutable running = true
    try
        while running do
            match next with
            | Error status -> result <- link.Fail("calibration request failed (" + string status + ")")
            | Ok message ->
                let request = message.Payload
                count <- count + 1
                bytes <- bytes + request.Length
                if count > MaxCalibrationRequests || bytes > MaxCalibrationBytes then
                    result <- link.Fail "calibration exceeds its limits"
                elif message.Epoch <> CalibrationId || request.Length < RequestHeaderBytes
                     || word request 16 <> CalibrationId
                     || (count = 1 && (message.Serial <> 1u || word request 4 <> OpOpen)) then
                    result <- link.Fail "invalid calibration request"
                else
                    match handle link worker CalibrationRequest message with
                    | Error reason -> result <- Error reason
                    | Ok reply ->
                        let last = word request 4 = OpClose && word reply 32 = 0u
                        // Before the reply, after which the host expects no more calls for
                        // this lane. Closing twice is harmless, and later releases do nothing.
                        if last then
                            match lane.Value with
                            | Some opened -> opened.Close()
                            | None -> ()
                        // Send refuses if closing the lane broke the link.
                        result <- link.Send(TagRequest, message.Epoch, message.Serial, 0u, reply)
                        finished <- last && result.IsOk
            running <- result.IsOk && not finished
            if running then next <- link.Receive TagRequest
    finally
        // As in run: disposing the worker must not call a host that has stopped listening.
        if not finished then link.Fail "calibration did not finish" |> ignore<Result<unit, string>>
    result

/// Serves until the host closes the ring between two requests, which is the only Ok.
/// Only the very first request can start a calibration. After it, answer refuses the kind.
let serve (link: Link) (worker: VirglWorker.Worker) : Result<unit, string> =
    let mutable result = link.Send(VirglAdmission.readyTag, 0u, 0u, VirglAdmission.protocolVersion, Array.empty)
    let mutable running = result.IsOk
    let mutable starting = true
    while running do
        match link.Receive TagRequest with
        | Ok message ->
            result <-
                if starting && message.Value = CalibrationRequest then calibrate link message
                else answer link worker message
            starting <- false
            running <- result.IsOk
        | Error status ->
            running <- false
            if status <> PeerClosed then
                result <- link.Fail("request failed (" + string status + ")")
    result

/// Serves the host. Only for a process that worker_isolate has cleared.
let run () =
    let link = Link()
    try
        use worker = new VirglWorker.Worker(fun epoch ctx -> openLane link epoch ctx)
        let result =
            try serve link worker
            finally
                // Before the worker is disposed: closing its lane must not call a host
                // that has gone, or that is no longer expecting anything.
                link.Fail "link closed" |> ignore<Result<unit, string>>
        match result with
        | Ok() -> 0
        | Error reason ->
            log ("[virgl-worker] " + reason)
            1
    with e ->
        // Only the type: a message could quote the guest's shader text.
        log ("[virgl-worker] unexpected " + e.GetType().Name)
        link.Fail "link closed" |> ignore<Result<unit, string>>
        1

[<EntryPoint>]
let main _ =
    // First of all, so that no READY can precede the proof and no PAL call overlaps it.
    let status = worker_isolate()
    if status = 0 then run ()
    else
        log ("[VGW1] isolation check failed (" + string status + ")")
        // The host is waiting for READY: end the ring instead.
        worker_close()
        1
