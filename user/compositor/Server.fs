/// Per-display scene actor. No references to platform windows cross the wire.
module CompositDispatch

open CompositWire
module Server = Composit.Desktop.Server

let private shortcut code shift =
    match Server.shortcut code shift with
    | Server.CloseFocused -> KeyClose
    | Server.Snap Server.Left -> SnapLeft
    | Server.Snap Server.Right -> SnapRight
    | Server.Snap Server.Top -> SnapTop
    | Server.Snap Server.Bottom -> SnapBottom
    | Server.Snap Server.Maximize -> SnapMaximize
    | Server.Snap Server.Restore -> SnapRestore
    | Server.Workspace (index, move) -> (if move then KeyMove else KeyWorkspace) + index
    | Server.Launcher -> KeyLauncher
    | Server.Help -> KeyHelp
    | Server.Lock -> KeyLock
    | Server.Unbound -> 0

let private pair low high =
    (int64 low &&& 0xFFFFFFFFL) ||| (int64 high <<< 32)

let private plan (state: Server.State<int>) drawing hidden paint =
    let mutable packed = 0L
    let mutable shift = 0
    let mutable opaque = false
    let mutable i = 0
    while i < state.Stack.Count && not opaque do
        let sid = state.Stack.Items.[i]
        let bit = 1 <<< sid
        if hidden &&& bit = 0 && Server.isVisible state sid then
            packed <- packed ||| (int64 (sid + 1) <<< shift)
            shift <- shift + 4
            opaque <- paint && DrawProgram.covers drawing sid
        i <- i + 1
    if paint && not opaque then packed ||| background else packed

let create capacity =
    let state = Server.create id capacity
    let frame = Server.createFrame ()
    let leases = SurfaceLease.create capacity
    let output = FrameFlow.create ()
    let struct (seat, position) = Seat.create ()
    let loop = EventLoop.create frame output
    let delivery = Delivery.create ()
    let mutable controls = 0
    let deliver control arg =
        let reply = delivery control arg
        let slot = (control >>> 8) &&& 255
        if slot < capacity && control &&& 255 < DeliveryWire.Key then
            let bit = 1 <<< slot
            if DeliveryWire.status reply = 0 then controls <- controls &&& ~~~bit
            else controls <- controls ||| bit
        reply
    let struct (drawing, draw) = DrawProgram.create frame output
    let windows = WindowManager.create capacity drawing position
    let result ok = if ok then 1L else 0L
    let surface window = int64 (Option.defaultValue -1 window)
    let dispatch (word: int64) =
        let arg = int word
        let extra = int (word >>> 32) &&& 0xFFFFFF
        let op = int (word >>> 56) &&& 255
        match op with
        | SceneVersion -> sceneAbi
        | RequestFrame -> Server.request frame true; 0L
        | BeginFrame -> Server.beginFrame frame; 0L
        | FinishFrame -> Server.finishFrame frame; 0L
        | Pending -> result frame.Pending
        | ShortcutKey -> int64 (shortcut arg (extra <> 0))
        | LeaseWire.Allocate | LeaseWire.Token | LeaseWire.Release -> SurfaceLease.dispatch leases op arg extra
        | FrameWire.Poll | FrameWire.Notify -> FrameFlow.dispatch output op arg extra
        | DeliveryOp -> deliver extra arg
        | LoopWire.Bind | LoopWire.Wait | LoopWire.Wake | LoopWire.Work | LoopWire.Finish -> loop op arg extra controls
        | BeginDrag | DragX | DragY | WindowField | WorkX | WorkY | WindowPlan | WindowOpened -> windows op arg extra
        | _ when op >= ScreenBase -> seat SeatWire.Screen (int (word >>> 30) &&& 0x3fffffff) arg
        | _ when op >= DrawBase -> draw (op - DrawBase) extra arg
        | _ when op > SeatBase && op < DeliveryOp -> seat (op - SeatBase) extra arg
        | Order -> plan state drawing arg false
        | Paint ->
            // The host gets the grant mask's source order for validation,
            // never a second opportunity to substitute a different stack.
            let order = plan state drawing arg (extra &&& (DrawWire.Preserve ||| DrawWire.Reservations) = 0)
            let layers = if order &&& background <> 0L then extra ||| DrawWire.Background else extra &&& ~~~DrawWire.Background
            DrawProgram.paint drawing layers (int order)
            order
        | Pick -> Server.replacement state -1 (fun sid -> arg &&& (1 <<< sid) <> 0) |> surface
        | Map -> Server.map state arg; 0L
        | Remove when arg >= 0 && arg < capacity ->
            Server.remove state arg
            windows Remove arg 0 |> ignore
            DrawProgram.remove drawing arg
            deliver (DeliveryWire.control DeliveryWire.Reset arg false) 0 |> ignore
            0L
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
            pair x y
        | _ -> -1L
    dispatch
