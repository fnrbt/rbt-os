module Home

open CapRpc
module Launcher = Composit.Shell.PanelCore

// IDs are local to a catalog. Only the provider can turn a binding into
// a route. A nested instance receives a depth budget, not its parent's vault.
type private Session =
    { Display: GpuPort
      Width: int
      Height: int
      Depth: int
      Vault: Value option }

let private save target (bindings: byte[]) =
    let h = bufAllocPrivate (bindings.Length * 1<bytes>)
    if h = 0 then false
    else
        Rt.bytesCopyIn bindings (bufAddrPtr h)
        let data = bufFreeze h
        if data = noFrozenBuf then bufRelease h; false
        else
            let reply = byName target "write" (Bytes data)
            bufFrozenRelease data
            match reply with Word n -> n = int64 bindings.Length | _ -> false

// Schema, editor/document, Lights/store, image/store, private editor clone.
// Bindings cannot be retargeted to another installation's store.
let private catalog vault =
    match vault with
    | None -> Empty, [| 1uy; 0uy; 0uy; 0uy; 0uy |]
    | Some source ->
        let target = byName source "catalog" (Word 0L)
        let data =
            match byName target "read" (Word 0L) with
            | Error e when e = unknown ->
                let initial = [| 1uy; 1uy; 1uy; 1uy; 0uy |]
                if not (save target initial) then failwith "cannot provision catalog"
                initial
            | Bytes b ->
                let bytes = if bufFrozenLength b = 5 then bufFrozenBytes b 5 else None
                bufFrozenRelease b
                match bytes with
                | Some data when data.[0] = 1uy && data.[1] <= 1uy && data.[2] <= 1uy && data.[3] <= 1uy && data.[4] <= 1uy ->
                    putS "[HOME] restored catalog\n"
                    data
                | _ -> failwith "invalid catalog"
            | _ -> failwith "catalog unavailable"
        target, data

let private launchApp port index vault =
    let kind = if index = 1 then 3 elif index = 2 then 0 else 2
    match vault with
    | None -> AppHost.launch port kind [||] None
    | Some provider ->
        match byName provider "open" (Word (int64 index)) with
        | Remote _ as route -> AppHost.launch port kind [||] (Some route)
        | _ -> gpuClosePort port; 0L<procidentity>

let private spawnDesktop ([<HeapEntry>] entry: Session -> unit) port width height depth vault =
    spawnWithEndpointWiring "desktop" 0 (heapSize 4194304L<bytes>) 131072L<bytes>
        (fun child ->
            let display = gpuBindPort port child
            if not (gpuPortAvailable display) then None
            else
                let session env = Some { Display = display; Width = width; Height = height; Depth = depth; Vault = env }
                match vault with
                | None -> session None
                | Some route ->
                    match bindRoot route child with
                    | Some bound -> session (Some bound)
                    | None -> None) entry

let rec private run (session: Session) =
    bufCapStrict ()
    let target, bindings = catalog session.Vault
    let names = [| "F# editor"; "Wasm Lights"; "Image editor"; "Home"; ""; ""; ""; ""; "" |]
    if session.Depth <= 0 then names.[3] <- "Home (depth limit)"
    let children = Array.create names.Length 0L<procidentity>
    let live i = int64 children.[i] <> 0L && not (rtProcRetired children.[i])
    let refresh () =
        names.[4] <- if bindings.[4] = 1uy then "F# editor (private)" else "Clone editor (fresh)"
        names.[5] <- if bindings.[4] = 1uy then "Remove private editor" else "Bindings (new launches)"
        for i = 0 to 2 do
            let mode = if bindings.[i + 1] = 0uy then "scratch" elif i = 0 then "document" else "store"
            names.[6 + i] <- names.[i] + " -> " + mode
    refresh ()
    let update index value =
        let old = bindings.[index]
        bindings.[index] <- value
        if session.Vault.IsSome && not (save target bindings) then
            bindings.[index] <- old
            putS "[HOME] FAIL saving catalog\n"
        else
            refresh ()
            putS "[HOME] binding "; putd index; putc 32; putd (int value); nl ()
    let launch index =
        if index >= 6 then
            if session.Vault.IsSome then update (index - 5) (1uy - bindings.[index - 5])
            None
        elif index = 5 then
            if bindings.[4] = 1uy && not (live 4) then update 4 0uy
            None
        elif index = 4 && bindings.[4] = 0uy then update 4 1uy; None
        elif live index then None
        else
            let x, y =
                if index = 3 then 256, 192
                elif index = 4 then 192, 176
                else 32 + index * 16, 96 + index * 16
            let title = names.[index]
            let struct (client, server) = gpuWirePort true false false title x y true
            let id =
                if not (gpuPortAvailable client) then 0L<procidentity>
                elif index = 3 then
                    let startChild vault =
                        spawnDesktop run client (min 720 (session.Width - 40)) (min 512 (session.Height - 80)) (session.Depth - 1) vault
                    match session.Vault with
                    | None -> startChild None
                    | Some parent ->
                        match byName parent "child" Empty with
                        | Remote _ as route ->
                            let child = startChild (Some route)
                            if int64 child = 0L then release route |> ignore
                            child
                        | _ -> 0L<procidentity>
                else
                    let vault = if index < 3 && bindings.[index + 1] = 1uy then session.Vault else None
                    launchApp client index vault
            if int64 id = 0L then
                gpuClosePort client
                gpuCloseServerPorts [| server |]
                None
            else
                children.[index] <- id
                putS "[HOME] launch "; putS title; nl ()
                Some server
    let panel = Launcher.create names
    let select i =
        if i = 3 && session.Depth <= 0 then
            putS "[HOME] depth limit\n"
            None
        else launch i
    gpuDesktopProc session.Display session.Width session.Height { Panel = panel; Launch = select; Pending = -1 }
    // gpuDesktopProc closes every display lane before returning. Wait for
    // descendants to release their frames, then release the catalog route.
    for i = 0 to children.Length - 1 do
        while live i do syncUntil Never (deadlineInMs 1L<ms>) |> ignore
    if session.Vault.IsSome then release target |> ignore
    Option.iter (fun route -> release route |> ignore) session.Vault
    putS "[HOME] subtree retired\n"

let private direct (client, vault) =
    let id = launchApp client 0 (Option.map remote vault)
    if int64 id = 0L then kernelPanic "direct launch failed"
    while not (rtProcRetired id) do syncUntil Never (deadlineInMs 10L<ms>) |> ignore
    Option.iter (fun worker -> stop worker |> ignore) vault

let start client directEditor vault =
    let id =
        if directEditor then
            spawnWithEndpointWiring "launcher" 0 (heapSize 1048576L<bytes>) 131072L<bytes>
                (fun child -> Some (gpuMovePort client child, Option.map (fun v -> wireClient v child false) vault)) direct
        else spawnDesktop run client 1024 768 2 (Option.map remote vault)
    if int64 id = 0L then kernelPanic "initial app unavailable"
