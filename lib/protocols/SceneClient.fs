/// Scalar client of a single desktop's scene actor.
module SceneClient

open CompositWire

type Tile = Left | Right | Top | Bottom | Maximize | Restore
type Shortcut = CloseFocused | Snap of Tile | Workspace of index: int * move: bool | Launcher | Help | Lock | Unbound

let private call instance op arg extra =
    CompositImage.invoke instance (CompositWire.request op arg extra)

let request instance = call instance RequestFrame 0 0 |> ignore
let beginFrame instance = call instance BeginFrame 0 0 |> ignore
let finishFrame instance = call instance FinishFrame 0 0 |> ignore
let pending instance = call instance Pending 0 0 = 1L
let order instance hidden = call instance Order hidden 0
let private field instance op slot value =
    CompositImage.invoke instance (DrawWire.request op slot value) |> ignore

let project instance sid x y w h pw ph flags =
    field instance DrawWire.X sid x
    field instance DrawWire.Y sid y
    field instance DrawWire.Width sid w
    field instance DrawWire.Height sid h
    field instance DrawWire.BackedWidth sid pw
    field instance DrawWire.BackedHeight sid ph
    field instance DrawWire.Flags sid flags

let damage instance x0 y0 x1 y1 =
    field instance DrawWire.Left 0 x0
    field instance DrawWire.Top 0 y0
    field instance DrawWire.Right 0 x1
    field instance DrawWire.Bottom 0 y1

let paint instance hidden layers x0 y0 x1 y1 =
    damage instance x0 y0 x1 y1
    call instance Paint hidden layers
let pick instance hits = int (call instance Pick hits 0)

let private input instance index value = call instance WindowField value index |> ignore

let planWindow instance action slot mode facts sw sh (struct (left, top, width, height)) a b =
    call instance WorkX width left |> ignore
    call instance WorkY height top |> ignore
    if action = Open || action = Reflow || action = Toggle || action = SnapMaximize then
        input instance ScreenWidth sw
        input instance ScreenHeight sh
    if action = Open || action = Move then
        input instance HintX a
        input instance HintY b
    elif action = Resize then
        input instance HintWidth a
        input instance HintHeight b
    elif action = Sibling then
        input instance LaneX a
        input instance LaneY b
    let status = int (call instance WindowPlan slot (action ||| (mode <<< 4) ||| facts))
    if status < 0 then struct (-1, 0, 0, 0, 0)
    else
        let origin = call instance WindowField 0 PlanOrigin
        let size = call instance WindowField 0 PlanSize
        struct (status, int origin, DrawWire.high origin, int size, DrawWire.high size)

let planOpen instance parent facts sw sh area laneX laneY x y w h =
    input instance LaneX laneX
    input instance LaneY laneY
    input instance HintWidth w
    input instance HintHeight h
    planWindow instance Open parent 0 facts sw sh area x y

let opened instance = call instance WindowOpened 0 0 = 1L

let beginDrag instance slot (edges: uint32) limited =
    call instance BeginDrag slot (int edges ||| (if limited then 16 else 0)) |> ignore

let drag instance left top width height =
    let x = call instance DragX width left
    let y = call instance DragY height top
    struct (int x, int y, int (x >>> 32), int (y >>> 32))

let shortcut instance code shift =
    match int (call instance ShortcutKey code (if shift then 1 else 0)) with
    | KeyClose -> CloseFocused
    | SnapLeft -> Snap Left
    | SnapRight -> Snap Right
    | SnapTop -> Snap Top
    | SnapBottom -> Snap Bottom
    | SnapMaximize -> Snap Maximize
    | SnapRestore -> Snap Restore
    | KeyLauncher -> Launcher
    | KeyHelp -> Help
    | KeyLock -> Lock
    | key when key >= KeyMove && key < KeyMove + 16 -> Workspace (key - KeyMove, true)
    | key when key >= KeyWorkspace && key < KeyMove -> Workspace (key - KeyWorkspace, false)
    | _ -> Unbound

let snapAction direction =
    match direction with
    | Left -> SnapLeft
    | Right -> SnapRight
    | Top -> SnapTop
    | Bottom -> SnapBottom
    | Maximize -> SnapMaximize
    | Restore -> SnapRestore
