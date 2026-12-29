module EnvApp

open CapRpc

/// True once the provider has closed the connection behind this capability.
let withdrawn (target: CapRpc.Value) : bool =
    match describe target -1 with
    | Text _ -> false
    | _ -> true

let private sample modules name input =
    match byName modules "load" (Text name) with
    | Image image ->
        let result = Box.local image input
        boxRelease image
        result
    | _ -> None

// Each step returns why it failed, or None. Only run decides whether that is a
// fault or just the environment being withdrawn.
let private checkModules modules : string option =
    let pixel = sample modules "rbt.renderer" 0x20001020FFFF0000L
    let accent = sample modules "accent" 0L
    if pixel <> Some 0xFFDF1020L then Some "renderer blend"
    elif accent <> Some 2L && accent <> Some 3L then Some "native accent"
    else None

let private eventLoop (getEnabled: Box.Port) (setEnabled: Box.Port) (getCount: Box.Port) (setCount: Box.Port)
                      (next: Box.Port) (show: Box.Port) : string option =
    match getEnabled 0L, getCount 0L with
    | Some savedEnabled, Some savedCount when savedEnabled = 0L || savedEnabled = 1L ->
        let mutable enabled = savedEnabled
        let mutable count = savedCount
        let mutable fault = if show enabled = Some enabled then None else Some "initial checkbox"
        let mutable running = fault.IsNone
        while running do
            match next 0L with
            | None ->
                fault <- Some "next event"
                running <- false
            | Some event ->
                match event with
                | -1L -> running <- false
                | 1L ->
                    enabled <- 1L - enabled
                    count <- count + 1L
                    if setEnabled enabled <> Some enabled then fault <- Some "save setting"
                    elif setCount count <> Some count then fault <- Some "save count"
                    elif show enabled <> Some enabled then fault <- Some "repaint checkbox"
                    running <- fault.IsNone
                | _ -> ()
        fault
    | _ -> Some "invalid saved state"

let private runServices settings storage widget : string option =
    match Box.bind settings "get", Box.bind settings "set" with
    | Some getEnabled, Some setEnabled ->
        match Box.bind storage "get", Box.bind storage "set" with
        | Some getCount, Some setCount ->
            match Box.bind widget "next", Box.bind widget "show" with
            | Some next, Some show -> eventLoop getEnabled setEnabled getCount setCount next show
            | _ -> Some "widget interface"
        | _ -> Some "storage interface"
    | _ -> Some "settings interface"

// The caller owns the bootstrap connection. Keep only the three services
// needed by the event loop once the two local image grants have been used.
// Returns normally if the environment is withdrawn; any other failure throws.
let run (env: CapRpc.Value) : unit =
    let resolve name = byName env "resolve" (Text name)
    let modules = resolve "modules"
    let unusable = checkModules modules
    release modules |> ignore
    let fault =
        if unusable.IsSome then unusable
        else
            let settings = resolve "settings"
            let storage = resolve "storage"
            let widget = resolve "wisp"
            let result = runServices settings storage widget
            release widget |> ignore
            release storage |> ignore
            release settings |> ignore
            result
    match fault with
    | Some reason when not (withdrawn env) -> failwith reason
    | _ -> ()
