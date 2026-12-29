/// Makes the native provider reachable, so that rbtc generates code for all of it. Never run.
module NativeKernel

let mutable private endpoint : NetEndpoint option = None

let main () : int64 =
    let config = Array.zeroCreate<byte> 100
    match WebLaunch.create config (fun () -> endpoint) 1L with
    | None -> 1L
    | Some provider ->
        let result = provider.Call 1L kptrNull 0L
        provider.Close()
        result
