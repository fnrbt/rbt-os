module EnvApp

open CapRpc

let private check ok reason = if not ok then failwith reason

let private wordMethod target name =
    match Box.bind target name with
    | None -> failwith name
    | Some call ->
        fun arg ->
            match call arg with
            | Some n -> n
            | None -> failwith name

let private sample modules name input =
    match byName modules "load" (Text name) with
    | Image image ->
        let result = Box.local image input
        boxRelease image
        result
    | _ -> failwith name

// The caller owns the bootstrap connection. Keep only the three services
// needed by the event loop once the two local image grants have been used.
let run (env: CapRpc.Value) : unit =
    let resolve name = byName env "resolve" (Text name)
    let modules = resolve "modules"
    let pixel = sample modules "rbt.renderer" 0x20001020FFFF0000L
    let accent = sample modules "accent" 0L
    release modules |> ignore
    check (pixel = Some 0xFFDF1020L) "renderer blend"
    check (accent = Some 2L || accent = Some 3L) "native accent"

    let settings = resolve "settings"
    let storage = resolve "storage"
    let widget = resolve "wisp"
    let setEnabled = wordMethod settings "set"
    let setCount = wordMethod storage "set"
    let next = wordMethod widget "next"
    let show = wordMethod widget "show"
    let mutable enabled = wordMethod settings "get" 0L
    let mutable count = wordMethod storage "get" 0L
    check (enabled = 0L || enabled = 1L) "invalid setting"
    check (show enabled = enabled) "initial checkbox"
    let mutable running = true
    while running do
        match next 0L with
        | -1L -> running <- false
        | 1L ->
            enabled <- 1L - enabled
            count <- count + 1L
            check (setEnabled enabled = enabled) "save setting"
            check (setCount count = count) "save count"
            check (show enabled = enabled) "repaint checkbox"
        | _ -> ()
    release widget |> ignore
    release storage |> ignore
    release settings |> ignore
