/// This is the complete platform adapter for the integer surface-ID server.
/// Both the built-in boot compositor and a separately loaded desktop use it.
module CompositDispatch

open CompositWire
module Server = Composit.Desktop.Server

let create capacity =
    let state = Server.create id capacity
    let result ok = if ok then 1L else 0L
    let surface window = int64 (Option.defaultValue -1 window)
    let dispatch (word: int64) =
        let arg = int word
        let extra = int (word >>> 32) &&& 0xFFFFFF
        match int (word >>> 56) with
        | Map -> Server.map state arg; 0L
        | Remove -> Server.remove state arg; 0L
        | Raise -> Server.raiseWindow state arg; 0L
        | Focus -> Server.focus state (if arg < 0 then None else Some arg) |> result
        | Focused -> surface state.Focused
        | SelectWorkspace -> Server.selectWorkspace state arg |> result
        | MoveToWorkspace -> Server.moveToWorkspace state arg extra; 0L
        | Workspace -> int64 state.CurrentWorkspace
        | WorkspaceOf -> int64 (Server.workspaceOf state arg)
        | IsVisible -> Server.isVisible state arg |> result
        | Count -> int64 state.Stack.Count
        | Item -> if arg >= 0 && arg < state.Stack.Count then int64 state.Stack.Items.[arg] else -1L
        | Replacement ->
            // -1 is not a surface ID. For Top it excludes no windows.
            Server.replacement state arg (fun sid -> extra &&& (1 <<< sid) <> 0) |> surface
        | Place ->
            let struct (x, y) = Server.place state arg extra
            (int64 x &&& 0xFFFFFFFFL) ||| (int64 y <<< 32)
        | _ -> -1L
    dispatch
