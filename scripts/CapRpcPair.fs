/// A real CapRpc connection inside one host process: CapRpc.serveChan on its own
/// thread, CapRpc.remoteChan for the caller, and bounded queues between them.
/// Load after os/cap_rpc.fs with HOST_TEST and CAPRPC_HOST defined.
///
/// The two sides alternate strictly. A call returns only once the server is
/// waiting for the next one, and closing returns only once it has dropped its
/// exports, so the caller may touch state shared with the service between calls.
/// The client side is for one thread at a time.
module CapRpcPair

open System
open System.Collections.Concurrent
open System.Threading

let private patience = TimeSpan.FromSeconds 10.0
let private queueFrames = 8

/// A capability travels attached to the frame that announces it.
type private Frame = { Tag: int; Payload: byte[]; Attached: CapRpc.Value option }

let private transport
    (send: Frame -> bool)
    (receive: unit -> Frame option)
    (close: unit -> unit)
    : CapRpc.ChanTransport =
    let staged : CapRpc.Value option ref = ref None
    let received : CapRpc.Value option ref = ref None
    { SendFrame = fun tag payload ->
          let cap = staged.Value
          staged.Value <- None
          send { Tag = tag; Payload = payload; Attached = cap }
      RecvFrame = fun () ->
          received.Value <- None
          match receive () with
          | None -> None
          | Some frame ->
              received.Value <- frame.Attached
              Some (frame.Tag, frame.Payload)
      // CapRpc attaches at most one capability, in slot zero.
      SendCap = fun slot value ->
          if slot <> 0 || staged.Value.IsSome then false
          else
              staged.Value <- Some value
              true
      RecvCap = fun slot ->
          if slot <> 0 then None
          else
              let cap = received.Value
              received.Value <- None
              cap
      Close = close }

/// Serve `bootstrap` and return the client's root with a function that ends the
/// connection. That function may be called repeatedly, before or after
/// CapRpc.release on the root. It raises if the server threw or a wait timed out;
/// so does the call that ran into the failure. Releasing the root never raises.
let openPair (bootstrap: CapRpc.Value) : CapRpc.Value * (unit -> unit) =
    // Never disposed: a proxy may outlive the connection and must see it closed.
    let requests = new BlockingCollection<Frame>(queueFrames)
    let replies = new BlockingCollection<Frame>(queueFrames)
    let serverIdle = new ManualResetEventSlim(false)
    let failure : exn option ref = ref None

    let hangUp () =
        requests.CompleteAdding ()
        replies.CompleteAdding ()

    // Record the first failure before hanging up, so whoever sees EOF sees it too.
    let fail (error: exn) =
        lock failure (fun () -> if failure.Value.IsNone then failure.Value <- Some error)
        hangUp ()

    let raiseFailure () =
        match lock failure (fun () -> failure.Value) with
        | Some error -> raise (Exception ("CapRpcPair: " + error.Message, error))
        | None -> ()

    let enqueue (queue: BlockingCollection<Frame>) (frame: Frame) : bool =
        try
            if queue.TryAdd (frame, patience) then true
            else
                fail (TimeoutException "peer stopped reading")
                false
        with :? InvalidOperationException -> false // closed

    let take (queue: BlockingCollection<Frame>) (milliseconds: int) : Frame option =
        let mutable frame = Unchecked.defaultof<Frame>
        if queue.TryTake (&frame, milliseconds) then Some frame else None

    // Idling is not a failure, so only a close ends this wait.
    let serverReceive () =
        serverIdle.Set ()
        take requests Timeout.Infinite

    let serverSide = transport (enqueue replies) serverReceive hangUp

    let serve () =
        try
            try CapRpc.serveChan serverSide bootstrap
            with error -> fail error
        finally
            hangUp ()
            serverIdle.Set ()

    let server = Thread (ThreadStart serve, IsBackground = true, Name = "CapRpcPair server")

    let clientSend (frame: Frame) =
        serverIdle.Reset ()
        let sent = enqueue requests frame
        if frame.Tag <> CapRpc.chanMsgClose then raiseFailure ()
        sent

    let clientReceive () =
        let reply = take replies (int patience.TotalMilliseconds)
        match reply with
        | Some _ ->
            // The server still releases its result after replying.
            if not (serverIdle.Wait patience) then fail (TimeoutException "server did not finish a call")
        | None ->
            if not replies.IsCompleted then fail (TimeoutException "no reply")
        raiseFailure ()
        reply

    let clientClose () =
        hangUp ()
        // A service may release its own connection; it cannot wait for itself.
        if not (Object.ReferenceEquals (Thread.CurrentThread, server)) && not (server.Join patience) then
            fail (TimeoutException "server did not stop")

    let finish () =
        clientClose ()
        raiseFailure ()

    server.Start ()
    // The first call must not mistake start-up for the end of that call.
    if not (serverIdle.Wait patience) then fail (TimeoutException "server did not start")
    raiseFailure ()
    (CapRpc.remoteChan (transport clientSend clientReceive clientClose), finish)
