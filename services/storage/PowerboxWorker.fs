/// Trusted chooser process for one launched app, on any desktop.
///
/// The launcher supplies a dedicated window port and a "PowerboxHost/1" connection
/// whose sources and requester label are already authenticated. The app receives only
/// the resulting Powerbox/1 connection: prompts and the window never leave this process.
module PowerboxWorker

// As much as the editor, which runs the same chooser. The documents stay with the
// remote host and cross in bounded chunks, so no whole file is ever held here.
let private windowBytes = 16777216L<bytes>

let private closeChannel (channel: CapRpc.Channel) : unit =
    endpointCloseSend channel.Send |> ignore
    endpointCloseRecv channel.Receive |> ignore

let private serve (channel: CapRpc.Channel) (picker: AppHost.Picker) (host: PowerboxService.Host) : unit =
    // Any int may be a window result, so a request is reported out of band.
    let mutable requested = false
    let request =
        Wrap (EndpointReadable channel.Receive, fun _ ->
            requested <- true
            0)
    let wait (preferRpc: bool) : PowerboxService.Input =
        requested <- false
        let input = AppHost.pickerEvent picker
        // Choose takes its first ready event.
        let either = if preferRpc then Choose (request, input) else Choose (input, request)
        let result = syncUntil either deadlineNever
        // A closed lane is readable too; the server's own receive then sees the end.
        if requested then PowerboxService.RpcReady else PowerboxService.UserInput result
    let (beforeReceive, finish) =
        PowerboxService.pickerLoop host
            (fun prompt -> AppHost.showPicker picker prompt)
            (fun () -> AppHost.hidePicker picker)
            (fun code -> AppHost.pickerInput picker code)
            wait
    // Only the client goes to the app, never the host.
    CapRpc.serveWithEvents (fun _ -> beforeReceive ()) channel (PowerboxRpc.service host.Client)
    // The app left or the window failed. No approval may be accepted from here on.
    finish ()

let private run (channel: CapRpc.Channel, (port: GpuPort, route: CapRpc.Value)) : unit =
    bufCapStrict ()
    // The route is owned by this call, even if it fails.
    match PowerboxRpc.host route with
    | VfsScope.Err _ ->
        gpuClosePort port
        closeChannel channel
    | VfsScope.Ok host ->
        match AppHost.openPicker port with
        | Some picker ->
            serve channel picker host
            AppHost.closePicker picker
        | None ->
            host.Close ()
            gpuClosePort port
            closeChannel channel

/// Start the chooser for one app instance. `hostRoute` is a whole, idle
/// "PowerboxHost/1" connection. Consumes it and the port, even on failure. The worker
/// lives until the app closes its connection or the window fails.
let launch (port: GpuPort) (hostRoute: CapRpc.Value) : CapRpc.Worker option =
    // A handoff not yet sent anywhere is still the whole route.
    let root =
        match hostRoute with
        | CapRpc.Handoff channel -> CapRpc.root channel
        | other -> other
    let worker =
        CapRpc.spawn "powerbox" 0 (heapSize windowBytes) 262144L<bytes>
            (fun child ->
                let bound = gpuBindPort port child
                if not (gpuPortAvailable bound) then None
                else
                    match CapRpc.bindRoot root child with
                    | Some route -> Some (bound, route)
                    | None -> None)
            ignore run
    if worker.IsNone then
        // Whatever had moved was retired with the child, and its handles here are stale.
        gpuClosePort port
        CapRpc.release root |> ignore
    worker
