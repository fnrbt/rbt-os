#!/usr/bin/env bash
# Run the freestanding damage code over host byte storage, without a GPU.
set -eu
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
printf '#load "%s"\n' "$PWD/lib/protocols/Wire.fs" "$PWD/lib/protocols/Graphics.protocol.fs"
cat <<'FS'
[<Measure>] type bytes
type KPtr = int
let memory = Array.zeroCreate<byte> 131072
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) = p + int off
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kCopy dst src (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
let kCopyL dst src (n: int64<bytes>) = kCopy dst src (int n * 1<bytes>)
let kZero p (n: int<bytes>) = System.Array.Clear(memory, p, int n)
let pageBytes = 4096<bytes>
let mutable next = 4096
let pageAllocK () =
    let page = next
    next <- next + int pageBytes
    page
let intelModeW = 1920
let intelModeH = 1080
let gpuFbWidth = intelModeW
let gpuFbHeight = intelModeH
FS
sed -n '/^let gpuMin /p; /^let gpuMax /p; /^let gpuClamp /p; /^let gpuFirstSlot /,/^$/p; /^let private gpuRegionMax /,/^\/\/ XRGB8888/p; /^let gpuCopySpanK /,/^$/p' drivers/graphics/gpu_drv.fs
echo 'module WireIpc ='
sed -n 's/^let share /    &/p; s/^let handle /    &/p' lib/protocols/WireIpc.fs
sed -n '/^let private gpuDecodeDamage /,/^let private gpuReadScene /{ /^let private gpuReadScene /!p; }' services/graphics/gpu_comp.fs
# Keep the parent's packing, but return the record instead of sending it.
sed -n '/^let private gpuParentRepair /,/Image = WireIpc.share buf }/{ s/(client: GpuClient) //; p; }' services/graphics/gpu_comp.fs
echo '    regions'
sed -n '/^let private intelPendingRegions /,/^\/\/ Damage drawn during/p' drivers/graphics/intel/gpu_intel.fs
cat <<'FS'
let check condition msg = if not condition then failwith msg
let boxes r = [for i in 0 .. gpuRegionCount r - 1 -> gpuRegionBox r i]
let covered r x y = boxes r |> List.exists (fun struct (l,t,u,v) -> x >= l && x < u && y >= t && y < v)
let dirty = pageAllocK ()
let slot i = kAdd dirty (i * gpuRegionBytes)
let incoming = slot 3
let cursor = struct (42,50,60,70)
let clock = struct (1800,0,1920,22)
let add r (struct (x,y,u,v)) = gpuRegionAdd r x y u v
let all = struct (0,0,1920,1080)
let present first expected =
    let visible = boxes dirty
    let spare = gpuParentRepair dirty first
    check (Set.ofList (boxes spare) = Set.ofList expected) "wrong spare damage"
    check (visible = boxes dirty) "repair leaked to parent"
    gpuRegionClear spare
    gpuRegionClear dirty
add (slot 1) all
add (slot 2) all
add dirty all
present true [all]
add dirty clock
present false [all]
add dirty cursor
present true [clock; cursor]
let other = struct (1400,800,1450,850)
add dirty other
present false [cursor; other]
add dirty all
present false [all]
add dirty cursor
present true [all]

add dirty clock
add dirty cursor
gpuRegionAdd dirty 20 10 20 30
gpuRegionAdd dirty 50 55 51 56
let packet = gpuParentPresent 0 1 0 dirty
check (gpuDecodeDamage packet 1920 1080 incoming && boxes incoming = [clock;cursor]) "sparse wire roundtrip"
// Empty, missing first box, boxes after the terminator, and truncated boxes.
let malformed: Graphics.Regions list =
    [ { packet with A = 0L; B = 0L }
      { packet with A = 0L }
      { packet with B = 0L; C = packet.B }
      { packet with D = packet.B }
      { packet with E = packet.B }
      { packet with B = packet.B &&& 0xFFFFL }
      { packet with B = packet.B &&& 0xFFFFFFFFFFFFL } ]
for bad in malformed do
    check (not (gpuDecodeDamage bad 1920 1080 incoming)) "malformed record"
for finish in [0;42 ||| (65 <<< 16); 1921 ||| (70 <<< 16); 60 ||| (1081 <<< 16)] do
    let bad: Graphics.Regions = { packet with B = (packet.B &&& 0xFFFFFFFFL) ||| (int64 finish <<< 32) }
    check (not (gpuDecodeDamage bad 1920 1080 incoming)) "invalid trailing box"

gpuRegionClear dirty
for x in [0;2;1] do gpuRegionAdd dirty x 0 (x+1) 1
check (boxes dirty = [struct (0,0,3,1)]) "bridging adjacent runs"
gpuRegionClear dirty
kWr32 (slot 1) 0<bytes> 12345
let points = [for i in 0..63 -> (i % 8 * 10, i / 8 * 10)] @ [1919,1079]
for x,y in points do
    gpuRegionAdd dirty x y (x+1) (y+1)
    check (gpuRegionCount dirty <= 16 && gpuRegionCount (slot 1) = 12345) "region overflow"
let reduced = gpuParentPresent 0 1 0 dirty
check (gpuRegionCount dirty <= 5 && gpuDecodeDamage reduced 1920 1080 incoming) "reduced packet invalid"
for x,y in points do check (covered incoming x y) "overflow lost damage"
check (not (covered incoming 900 500)) "overflow collapsed distant boxes"

// An upload may finish after the next draw. Only the newly drawn boxes
// should become the following back buffer's repair, not the repair itself.
gpuMarkDirty -5 -5 10 10
intelShadowPrepare ()
check (gpuDirtyBox 0 = struct (0,0,5,5)) "framebuffer clipping"
gpuDirtyClear ()
gpuDirtyUnion 1800 0 1920 22
intelShadowPend ()
intelShadowPrepare ()
check (gpuDirtyCount () = 2 && covered gpuDirtyRegions 0 0 && covered gpuDirtyRegions 1900 1) "lost async repair"
gpuDirtyClear ()
intelShadowPend ()
gpuDirtyUnion 42 50 60 70
intelShadowPrepare ()
check (Set.ofList (boxes gpuDirtyRegions) = set [clock;cursor]) "stale damage propagated across flips"
printfn "PASS: sparse damage, bounded overflow, nested wire validation, spare repair and async flip repair"

// Layered scenes: the production sender, receiver, slices and application painter
// over byte arrays. Only buffers, the render worker and the draw program are doubles.
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kRdPtr p off : KPtr = int (kRd64 p off)
// Deadlines run on a clock which only the test moves.
[<Measure>] type ms
type Deadline = int64
let mutable clockMs = 0L
let deadlineInMs (delay: int64<ms>) : Deadline = clockMs + int64 delay
let deadlinePassed (deadline: Deadline) = clockMs >= deadline
type TestBuffer =
    { Bytes: byte[]; ImageW: int; ImageH: int; mutable Used: int; mutable Refs: int; mutable Revoked: bool }
let buffers = ResizeArray<TestBuffer>()
let bufOf (h: int) : TestBuffer = buffers.[h - 1]
let bufAdd (data: byte[]) w h =
    buffers.Add { Bytes = data; ImageW = w; ImageH = h; Used = data.Length; Refs = 1; Revoked = false }
    buffers.Count
let bufAllocTry (size: int) = bufAdd (Array.zeroCreate<byte> size) 0 0
let bufCap h = (bufOf h).Bytes.Length
let bufLen h = (bufOf h).Used
let bufSetLen h n = (bufOf h).Used <- n
let bufRetain h = (bufOf h).Refs <- (bufOf h).Refs + 1
let bufRelease h =
    check ((bufOf h).Refs > 0) "buffer released twice"
    (bufOf h).Refs <- (bufOf h).Refs - 1
let bufRd32 h (off: int) = System.BitConverter.ToInt32((bufOf h).Bytes, off)
let bufWr32 h (off: int) (value: int) = System.BitConverter.GetBytes(value).CopyTo((bufOf h).Bytes, off)
let bufFill h (off: int) (n: int) (value: int) = System.Array.Fill<byte>((bufOf h).Bytes, byte value, off, n)
let bufCopy dst (doff: int) src (soff: int) (n: int) =
    if n <= 0 || doff > bufCap dst - n || soff > bufCap src - n then 0
    else
        System.Array.Copy((bufOf src).Bytes, soff, (bufOf dst).Bytes, doff, n)
        n
// Buffers are scattered in chunks of three pixels. A chunk is read through one
// mapped page. bufReach is the end of the furthest read since it was last reset.
let bufH (h: int) = h
let bufSpan h (off: int) = min (12 - off % 12) (bufCap h - off)
let bufWindow = pageAllocK ()
let mutable bufReach = 0
let bufAtK h (off: int) (n: int) : KPtr =
    check (off >= 0 && n > 0 && n <= bufSpan h off) "read outside a chunk"
    bufReach <- max bufReach (off + n)
    System.Array.Copy((bufOf h).Bytes, off, memory, bufWindow, n)
    bufWindow
let procCheckpoint () = false
let vgpuIsImage h = h > 0 && (bufOf h).ImageW > 0
let vgpuImageFits h w height =
    vgpuIsImage h && (bufOf h).ImageW = w && (bufOf h).ImageH = height && (bufOf h).Refs > 0 && not (bufOf h).Revoked
let vgpuReapImages () = ()
let nowUs () = 0L
let putS (_: string) = ()
let putd (_: int) = ()
let nl () = ()
module Rbt =
    module Renderer =
        module RenderStream =
            let opaqueImage (_: int) (_: int) (_: int) : byte[] = Array.zeroCreate 28
FS
sed -n '/^let RENDER_GPU1_MAX_SIDE /p; /^let RENDER_GPU1_MAX_TEXTURE_BYTES /p; /^let RENDER_SCENE_HEADER /p; /^let RENDER_SCENE_MAX_BYTES /p; /^let renderGpu1TargetBytes /,/^$/p; /^let renderSceneBytes /,/^$/p' services/graphics/gpu_render_seam.fs
sed -n '/^let fits /,/^$/p; /^type RenderLease =/,/^      mutable LeaseShown/p; /^let renderLeaseFind /,/^    found/p' lib/protocols/Presentation.fs
sed -n '/^module Slices =/,/^    \/\/ Host images cannot be blended/{ /^    \/\/ Host images cannot be blended/!p; }' services/graphics/Drawing.fs
# The real surface target and its scattered copy. No scanout device exists here,
# so drop the Screen cases.
echo 'module Drawing ='
sed -n '/^type Target /p; /^let surface /p; /^let private destination /,/^$/p
/^let private mark /,/^$/p; /^let private yieldRow /,/^$/p
/^let private scatter /,/^$/p; /^let copyAt /,/^$/p; /^let isImage /p' services/graphics/Drawing.fs |
    sed '/^    | Screen /d; s/private | Screen of Device //; s/^/    /'
echo 'module FrameLayers ='
echo '    let take (_: int) (_: int) : int[] = [||]'
sed -n '/^    let release (layers/,/vgpuReapImages ()$/p' services/graphics/Drawing.fs
cat <<'FS'
module Render =
    type Port = { mutable Next: int }
    let readyForDraw (_: Port) = true
FS
sed -n 's/^let failed /    &/p; s/^let image /    &/p' user/render.fs
cat <<'FS'
// The worker's image holds exactly the pixels which followed the prefix.
module NativeRender =
    let mutable private uploaded : byte[] = [||]
    let submitEnvelope (lane: Render.Port) (serial: int) (prefix: byte[]) (length: int) (fill: int -> bool) =
        let envelope = bufAllocTry length
        if not (fill envelope) then 0
        else
            uploaded <- (bufOf envelope).Bytes.[prefix.Length ..]
            lane.Next <- serial + 1
            serial
    let collectFrame (_: Render.Port) (_: int) w h : struct (int * int) =
        check (uploaded.Length = w * h * 4) "uploaded extent"
        struct (Render.image, bufAdd uploaded w h)
type SceneSession = { Serving: bool; Leases: RenderLease[] }
type ScenePort = { AppTitle: string }
type SceneClient = { Port: ScenePort; Render: SceneSession option }
// The fields of the parent and of the motion state which the extracted code uses.
type ParentSurface =
    { EnsureScene: KPtr -> int -> bool; mutable SceneSid: int; mutable SceneShows: int64
      mutable SceneRetry: Deadline; mutable Dirty: KPtr }
module PrismLayout =
    type Window = { Slot: int }
    let createWindow () = { Slot = 0 }
module PrismMotion =
    type State = { mutable Live: bool; mutable Identity: int }
    let create () = { Live = false; Identity = 0 }
    let reset (m: State) = m.Live <- false
type PrismOutput =
    { On: bool; mutable Reduced: bool; mutable Live: int; mutable Moving: int
      mutable LaunchHeld: int; mutable LaunchSent: int; mutable ConfigHeld: int; ConfigDue: Deadline[]
      mutable Retained: int; mutable Kick: bool
      Identity: int[]; ShownX: int[]; ShownY: int[]
      Windows: PrismLayout.Window[]; Motions: PrismMotion.State[]
      mutable ClickSid: int; mutable Reflow: bool }
// Slot leases, window order, chrome and pointer capture live in other actors.
let gpuSurfMax = 3
let bufMaxBytes = 1 <<< 24
module LeaseClient =
    let mutable slot = 0
    let allocate (_: int) = slot
    let release (_: int) (_: int) = ()
module WM =
    let map (_: int) (_: int) = ()
    let remove (_: int) (_: int) = ()
module RelativePointer =
    let revokeSlot (_: int) (relative: int) = relative
module DesktopHost =
    type Chrome = { Nodes: int option[] }
type GpuSurfaceState =
    { Surfaces: KPtr; Inherited: int[][]; Images: Slices.Set; Parent: ParentSurface option
      Clients: SceneClient[]; SceneLane: Render.Port option; Drawing: Drawing.Target
      Width: int; Height: int; Desktop: int; Titles: string[]; Chrome: DesktopHost.Chrome option
      Prism: PrismOutput; mutable Relative: int; mutable WindowsChanged: bool
      mutable DragSid: int; mutable DragEdges: uint32; mutable NextSerial: int
      mutable Hidden: int; mutable PixelScenes: int; mutable FlatScenes: int
      mutable SceneUploads: int; mutable SceneReuses: int; mutable Released: int
      mutable MaxWorkerUs: int64; mutable MaxPaintUs: int64 }
let gpuFixedProjection (_: GpuSurfaceState) (_: int) = false
let gpuReadLease (_: GpuSurfaceState) (_: int) (_: int) (_: int) (_: int) = 0
let gpuLeaseKey (_: GpuSurfaceState) (_: int) = 0
let gpuProject (_: GpuSurfaceState) (_: int) = ()
let gpuSurfComposeSlot (_: GpuSurfaceState) (_: int) = ()
let gpuSurfComposeBox (_: GpuSurfaceState) (_: int) (_: int) (_: int) (_: int) = ()
let gpuSurfFlushDirty (_: GpuSurfaceState) = ()
let gpuSurfCancelPending (_: GpuSurfaceState) (_: int) = ()
let gpuSurfResolve (_: GpuSurfaceState) (_: int) (token: int) (_: int) = token
FS
# In file order: fields, scene format, slot access, visibility (without the window
# manager), slice collection, CPU painting of applications, slot creation, show,
# slot destruction, the whole receive path from gpuReadScene to gpuNestedPresent,
# and the sender.
sed -n 's/^type private /type /
s/ && WM.isVisible state.Desktop sid//
/^let private gpuSurfFlags /,/^let private gpuSurfScenes /p
/^let private gpuSceneMagic /,/^    { SceneBuffer: /p
/^let private gpuLeaseSceneBytes /,/^$/p
/^let private gpuDamageStorage /p
/^let private gpuSurfOff /,/^let private gpuSurfGetK /p
/^let private gpuLive /,/^$/p
/^let private gpuBufferSize /,/^$/p
/^let private gpuVisible /,/^$/p
/^let private gpuSceneSid /,/^$/p
/^let private gpuCollectSurface /,/^$/p
/^let private gpuPaintApp /,/^$/p
/^let private gpuFlattenApps /,/^$/p
/^let private gpuPrismUnhold /,/^$/p
/^let private gpuSurfOk /,/^let private gpuSurfMine /p
/^let private gpuSurfRelease /,/^$/p
/^let private gpuPrismForget /,/^$/p
/^let private gpuSurfCreate /,/^$/p
/^let private gpuSurfShowWith /,/^    FrameLayers.release oldLayers/p
/^let private gpuSurfFits /,/^$/p
/^let private gpuSurfDrop /,/^    if gpuSurfMine /p
/^let private gpuResizing /,/^$/p
/^let private gpuReadScene /,/^\/\/ The size was checked against the device/p
/^let private gpuWriteScene /,/^    bufSetLen buf length/p' services/graphics/gpu_comp.fs
cat <<'FS'
// The draw program runs in another actor. Walk the visible slots in its place,
// with the production collector and painters for each.
let canvas = pageAllocK ()
let canvasW, canvasH = 32, 10
let eachWindow (state: GpuSurfaceState) draw =
    for sid in 0 .. state.Inherited.Length - 1 do
        if gpuSurfGet state sid 1 <> 0 && gpuVisible state sid then
            let x = gpuSurfGet state sid 2
            let y = gpuSurfGet state sid 3
            draw sid x y (x + gpuSurfGet state sid 4) (y + gpuSurfGet state sid 5)
let gpuCollectSlices (state: GpuSurfaceState) =
    Slices.clear state.Images
    eachWindow state (fun sid x y r b ->
        Slices.subtract state.Images x y r b
        gpuCollectSurface state sid x y x y r b)
let gpuRepaintAll (state: GpuSurfaceState) =
    kZero canvas pageBytes
    eachWindow state (fun sid x y r b ->
        Drawing.copyAt state.Drawing (gpuSurfGet state sid 1) 0 (gpuSurfGet state sid 6) x y x y r b
        if state.FlatScenes &&& (1 <<< sid) <> 0 then gpuPaintApp state sid x y x y r b)
// The delivery actor: one pending CONFIGURE per slot, sent unless it is deferred.
let mutable configPending = 0
let configSent = ResizeArray<int>()
let gpuConfigPending (_: GpuSurfaceState) sid = configPending &&& (1 <<< sid) <> 0
let gpuEventControl (state: GpuSurfaceState) sid =
    if gpuConfigPending state sid && not (gpuConfigDeferred state sid) then
        configPending <- configPending &&& ~~~(1 <<< sid)
        configSent.Add sid
let gpuQueueConfigure (state: GpuSurfaceState) sid =
    configPending <- configPending ||| (1 <<< sid)
    gpuEventControl state sid
// Frames, panels, the cursor and the log play no part in a change of geometry here.
let gpuDecorated (_: GpuSurfaceState) (_: int) = false
let gpuDismissPanel (_: GpuSurfaceState) (_: int) = ()
let gpuCursorRefresh (_: GpuSurfaceState) () = ()
let gpuSurfComposeFrame (_: GpuSurfaceState) (_: bool) (_: int) (_: int) (_: int) (_: int) = ()
let gpuViewport (_: GpuSurfaceState) (_: int) = ()
FS
# In file order: the choice of a scene's pixels and stamp, then the CONFIGURE hold
# with the change of geometry which follows it.
sed -n '/^let private gpuHasImages /,/^$/p
/^let private gpuCollectImages /,/^$/p
/^let private gpuSceneBytes /,/^$/p
/^let private gpuLeaseFits /,/^$/p
/^let private gpuSceneFits /,/^$/p
/^let private gpuCollectScene /,/^$/p
/^let private gpuFlushConfigure /,/^$/p
/^let private gpuFollowDrag /,/^$/p
/^let private gpuWindowGeometry /,/^$/p
/^let private gpuPrismGlides /,/^$/p
/^let private gpuPrismHoldConfigure /,/^$/p
/^let private gpuPrismConfigure /,/^$/p' services/graphics/gpu_comp.fs
cat <<'FS'
let parentSurface sid : ParentSurface =
    { EnsureScene = (fun _ need -> need > 0); SceneSid = sid; SceneShows = 0L; SceneRetry = 0L; Dirty = kptrNull }
let prismOutput () : PrismOutput =
    { On = true; Reduced = false; Live = 0; Moving = 0; LaunchHeld = 0; LaunchSent = 0
      ConfigHeld = 0; ConfigDue = Array.create gpuSurfMax 0L; Retained = 0; Kick = false
      Identity = Array.create gpuSurfMax 0; ShownX = Array.create gpuSurfMax 0; ShownY = Array.create gpuSurfMax 0
      Windows = Array.init gpuSurfMax (fun _ -> PrismLayout.createWindow ())
      Motions = Array.init gpuSurfMax (fun _ -> PrismMotion.create ()); ClickSid = -1; Reflow = false }
let sceneState parent lane : GpuSurfaceState =
    { Surfaces = pageAllocK (); Inherited = Array.create gpuSurfMax [||]; Images = Slices.create (); Parent = parent
      Clients = [| { Port = { AppTitle = "test" }; Render = None } |]; SceneLane = lane
      Drawing = Drawing.surface canvas canvasW; Hidden = 0; PixelScenes = 0; FlatScenes = 0
      Width = canvasW; Height = canvasH; Desktop = 0; Titles = Array.create gpuSurfMax ""; Chrome = None
      Prism = prismOutput (); Relative = 0; WindowsChanged = false; DragSid = -1; DragEdges = 0u; NextSerial = 0
      SceneUploads = 0; SceneReuses = 0; Released = 0; MaxWorkerUs = 0L; MaxPaintUs = 0L }
let guest = sceneState (Some (parentSurface 0)) None
let worker : Render.Port = { Next = 1 }
let host = sceneState None (Some worker)
// Two host windows, each an 8x6 nested desktop.
for sid in 0 .. 1 do
    gpuSurfSet host sid 4 8
    gpuSurfSet host sid 5 6
let baseBytes = 8 * 6 * 4
// One character per pixel. '!' is row padding, which must never be sent.
let makeApp (text: string) w stride stamp =
    let h = text.Length / w
    let buf = bufAllocTry (stride * h)
    for i in 0 .. stride * h / 4 - 1 do bufWr32 buf (i * 4) (int '!')
    text |> Seq.iteri (fun i c -> bufWr32 buf (i / w * stride + i % w * 4) (int c))
    { SceneBuffer = buf; SceneStride = stride; SceneW = w; SceneH = h; SceneStamp = stamp; SceneLease = 0 }
let layout (state: GpuSurfaceState) x y l t r b (cuts: struct (int * int * int * int) list) =
    Slices.clear state.Images
    gpuCollectSurface state 0 x y l t r b
    for struct (x0, y0, x1, y1) in cuts do Slices.subtract state.Images x0 y0 x1 y1
let place w h x y l t r b cuts =
    gpuSurfSet guest 0 gpuSurfBufW w
    gpuSurfSet guest 0 gpuSurfBufH h
    layout guest x y l t r b cuts
let sendScene frame (source: SceneSource) current = gpuWriteScene frame baseBytes 8 6 source current guest.Images
let receiveAt state h sid frame =
    bufRetain frame
    gpuRegionClear dirty
    gpuRegionAdd dirty 0 0 8 h
    gpuNestedPresent state 1 7 (gpuParentPresent sid frame 0 dirty)
let receive sid frame = receiveAt host 6 sid frame
// Every pixel the device would sample: target x, y and value.
let eachSlicePixel (state: GpuSurfaceState) draw =
    let items = Slices.items state.Images
    for i in 0 .. Slices.count state.Images - 1 do
        let field n = items.[i * Slices.Fields + n]
        for dy in 0 .. field 6 - 1 do
            for dx in 0 .. field 5 - 1 do
                draw (field 3 + dx) (field 4 + dy)
                    (bufRd32 (field 0) (((field 2 + dy) * field 7 + field 1 + dx) * 4))
// What a 10x8 host screen samples through the slices rebuilt for window 0.
let picture x y l t r b cuts =
    layout host x y l t r b cuts
    let grid = Array.init 8 (fun _ -> Array.create 10 '.')
    eachSlicePixel host (fun px py value ->
        check (grid.[py].[px] = '.') "overlapping slices"
        grid.[py].[px] <- char value)
    [ for row in grid -> System.String(row) ]
let counts uploads reuses msg = check (host.SceneUploads = uploads && host.SceneReuses = reuses) msg
let shownImage sid = host.Inherited.[sid].[0]
let blank = ".........."

let lower = "abcdefghijklmnopqrst"
let appA = makeApp lower 5 28 257L
let appB = makeApp (lower.ToUpperInvariant()) 5 20 513L
let frameA = bufAllocTry (renderSceneBytes 8 6 5 4)
let frameB = bufAllocTry (renderSceneBytes 8 6 5 4)

// Clipped by the left edge, with a window over the middle rows.
place 5 4 -1 2 0 2 4 6 [struct (2, 3, 8, 5)]
sendScene frameA appA false
check (receive 0 frameA = 1) "scene refused"
counts 1 0 "first upload"
let clipped = [blank; blank; blank; ".bcde....."; ".gh......."; ".lm......."; ".qrst....."; blank]
let occluded = [blank; blank; blank; ".bcde....."; ".gh......."; ".lm......."; ".q..t....."; blank]
check (picture 1 1 1 1 9 7 [] = clipped) "clipped scene"
check (picture 1 1 1 1 9 7 [struct (2, 6, 4, 8)] = occluded) "host occluder"

// App, occluder and host window all move. The same pixels are not uploaded again.
let movedPicture = [blank; blank; blank; blank; ".a..de...."; ".f..ij...."; ".klmno...."; ".pqrst...."]
let firstImage = shownImage 0
place 5 4 3 1 3 1 8 5 [struct (4, 0, 6, 3)]
sendScene frameB appA false
check (receive 0 frameB = 1 && shownImage 0 = firstImage && (bufOf firstImage).Refs = 1) "steady image"
counts 1 1 "steady reuse"
check (picture -2 3 0 3 6 8 [] = movedPicture) "moved scene"

// An ordinary frame clears the stamp. The spare still has its pixels, so the
// sender copies none (there is no source buffer), but the host needs a new image.
check (receive 0 (bufAllocTry baseBytes) = 1 && (bufOf firstImage).Refs = 0) "ordinary frame"
check (picture -2 3 0 3 6 8 [] = List.replicate 8 blank) "slices outlived their frame"
sendScene frameA { appA with SceneBuffer = 0 } true
check (receive 0 frameA = 1) "current spare refused"
counts 2 1 "cleared stamp reused"
check (picture -2 3 0 3 6 8 [] = movedPicture) "current spare pixels"

// Another window of the same size, then the first again: only what is shown counts.
sendScene frameB appB false
check (receive 0 frameB = 1) "second window refused"
counts 3 1 "other window reused"
check (picture -2 3 0 3 6 8 [] = List.map (fun (row: string) -> row.ToUpperInvariant()) movedPicture) "second window"
check (receive 0 frameA = 1) "first window refused"
counts 4 1 "stale stamp reused"
check (picture -2 3 0 3 6 8 [] = movedPicture) "first window again"

let revokedImage = shownImage 0
(bufOf revokedImage).Revoked <- true
check (receive 0 frameA = 1 && shownImage 0 <> revokedImage) "revoked image shown"
counts 5 1 "revoked image reused"
check (receive 1 frameA = 1 && shownImage 1 <> shownImage 0) "image crossed surfaces"
counts 6 1 "stamp crossed surfaces"
check (receive 0 frameA = 1) "own stamp refused"
counts 6 2 "own stamp lost"

// The same stamp and byte count, but 4x5 instead of 5x4.
place 4 5 2 0 2 0 6 5 []
sendScene frameB (makeApp lower 4 16 257L) false
check (receive 0 frameB = 1) "resized scene refused"
counts 7 2 "resized image reused"
let resized = [blank; "...abcd..."; "...efgh..."; "...ijkl..."; "...mnop..."; "...qrst..."; blank; blank]
check (picture 1 1 1 1 9 7 [] = resized) "resized scene"

// A stamp whose low word is zero does not travel, nor does one beside a lease.
place 5 4 3 1 3 1 8 5 []
let kindOf frame =
    let struct (kind, _, _, mark, _) = gpuReadScene frame 8 6
    struct (kind, mark)
sendScene frameB { appA with SceneStamp = 0x100000000L } false
check (kindOf frameB = struct (1, 0L)) "unstamped scene"
check (receive 0 frameB = 1 && receive 0 frameB = 1) "unstamped scene refused"
counts 9 2 "unstamped image reused"
let probe = bufAllocTry (renderSceneBytes 8 6 5 4)
sendScene probe { appA with SceneLease = 9 } false
check (kindOf probe = struct (2, 9L) && receive 0 probe = 0) "lease without a session"

// Each length suits its key, so that only the combination can be at fault.
sendScene probe appA false
let sceneBytes = bufLen probe
let forge version key low high =
    let length = if key > 0 then baseBytes + gpuSceneHeader else sceneBytes
    bufSetLen probe length
    for i, value in [1, version; 2, length; 6, key; 7, low; 511, high] do bufWr32 probe (baseBytes + i * 4) value
check (receive 0 probe = 1) "stamped scene refused"
counts 10 2 "stamped upload"
let keptLayers = host.Inherited.[0]
for version, key, low, high in
    [ 1,0,257,0; 2,0,0,0; 2,9,0,0; 2,9,257,0; 1,9,257,0; 0,0,0,0; 3,0,257,0; 1,-1,0,0; 2,-1,257,0
      2,0,0,1; 2,0,257,-1; 2,0,257,System.Int32.MinValue ] do
    forge version key low high
    let struct (kind, _) = kindOf probe
    check (kind = -1) "malformed scene"
    check (receive 0 probe = 0 && (bufOf probe).Refs = 2) "malformed scene shown"
    check (obj.ReferenceEquals(host.Inherited.[0], keptLayers)) "malformed scene changed the window"
counts 10 2 "malformed scene used an image"
forge 2 0 257 0
check (receive 0 probe = 1) "restored scene refused"
counts 10 3 "rejection lost the shown stamp"
// Version 1 ignores the last header word, even one which version 2 must reject.
forge 1 0 0 -1
check (kindOf probe = struct (1, 0L)) "version 1 read a high word"
check (receive 0 probe = 1 && receive 0 probe = 1) "version 1 tail refused"
counts 12 3 "version 1 tail reused an image"
check (buffers |> Seq.filter (fun b -> b.ImageW > 0 && b.Refs > 0) |> Seq.length = 2) "leaked image reference"
printfn "PASS: layered scene pixels, clipping, stamped reuse, invalidation and malformed scenes"

// Overflow means a lost fragment, not a full set, and lasts until the next clear.
let parts = Slices.create ()
let fillParts () =
    Slices.clear parts
    for i in 0 .. Slices.Capacity - 1 do Slices.add parts 1 0 0 (i * 4) 0 3 1 3 1
    check (Slices.count parts = Slices.Capacity && not (Slices.overflowed parts)) "full set reported a loss"
fillParts ()
Slices.add parts 1 0 0 0 5 0 1 3 1
Slices.add parts 1 0 0 0 5 1 0 3 1
check (not (Slices.overflowed parts)) "empty slice reported as lost"
Slices.add parts 1 0 0 0 5 1 1 3 1
check (Slices.count parts = Slices.Capacity && Slices.overflowed parts) "first lost slice not reported"
Slices.subtract parts 0 0 100 1
check (Slices.count parts = Slices.Capacity - 25 && Slices.overflowed parts) "occlusion hid the loss"
fillParts ()
Slices.subtract parts 1 0 2 1
check (Slices.overflowed parts) "lost half of a split slice not reported"
Slices.clear parts
check (Slices.count parts = 0 && not (Slices.overflowed parts)) "clear kept the loss"

// Three 8x10 guests on one output. Each application shows every other pixel of its
// first rows, so ten rows are 40 separate parts. In a base, 1 covers the
// application and 2 is its matte, which must never remain on screen.
let wall = sceneState None (Some worker)
for sid in 0 .. 2 do
    gpuSurfSet wall sid 2 (sid * 8)
    gpuSurfSet wall sid 4 8
    gpuSurfSet wall sid 5 10
let wallBase = 8 * 10 * 4
let shows rows i = i / 8 < rows && (i + i / 8) % 2 = 0
let guestFrame rows first =
    let app = makeApp (String.init 80 (fun i -> string (char (first + i)))) 8 36 257L
    let frame = bufAllocTry (renderSceneBytes 8 10 8 10)
    for i in 0 .. 79 do bufWr32 frame (i * 4) (if shows rows i then 2 else 1)
    place 8 10 0 0 0 0 8 10
        [ for i in 0 .. 79 do if not (shows rows i) then struct (i % 8, i / 8, i % 8 + 1, i / 8 + 1) ]
    check (Slices.count guest.Images = rows * 4 && not (Slices.overflowed guest.Images)) "guest parts"
    gpuWriteScene frame wallBase 8 10 app false guest.Images
    // From here on, only the tail of the frame has these pixels.
    bufFill app.SceneBuffer 0 (bufCap app.SceneBuffer) 0
    frame
let showAt sid frame =
    check (receiveAt wall 10 sid frame = 1) "guest frame refused"
    check (wall.FlatScenes &&& (1 <<< sid) = 0) "new frame kept the old flat mask"
// The CPU desktop with the slices over it, whichever of them drew a pixel.
let screenOf state =
    let out = Array.init (canvasW * canvasH) (fun i -> kRd32 canvas (i * 4<bytes>))
    eachSlicePixel state (fun x y value -> out.[y * canvasW + x] <- value)
    out
let screen () = screenOf wall
let wanted windows =
    let out = Array.zeroCreate<int> (canvasW * canvasH)
    for x, rows, first in windows do
        for i in 0 .. 79 do out.[i / 8 * canvasW + x + i % 8] <- if shows rows i then first + i else 1
    out
let masks pixels flat msg = check (wall.PixelScenes = pixels && wall.FlatScenes = flat) msg
let wallCounts uploads reuses msg = check (wall.SceneUploads = uploads && wall.SceneReuses = reuses) msg

// 40 + 40 + 16 parts are exactly the capacity: the GPU draws them all.
let frame0 = guestFrame 10 1000
let frame1 = guestFrame 10 2000
showAt 0 frame0
showAt 1 frame1
showAt 2 (guestFrame 4 3000)
gpuRepaintAll wall
check (gpuCollectImages wall = Slices.Capacity && not (Slices.overflowed wall.Images)) "full collection refused"
masks 7 0 "full collection flattened"
wallCounts 3 0 "guest uploads"
check (screen () = wanted [0, 10, 1000; 8, 10, 2000; 16, 4, 3000]) "full collection pixels"

// A moved window keeps its image: no upload, no buffer, no read behind any base.
let heldBuffers = buffers.Count
gpuSurfSet wall 2 2 24
gpuRepaintAll wall
check (gpuCollectImages wall = Slices.Capacity && buffers.Count = heldBuffers) "move made a new image"
check (bufReach <= wallBase) "move copied application pixels"
masks 7 0 "move flattened a valid image"
wallCounts 3 0 "move uploaded again"
check (screen () = wanted [0, 10, 1000; 8, 10, 2000; 24, 4, 3000]) "moved pixels"

// The third application is uncovered. 120 parts do not fit, so all three are
// painted from the frames which this output retained.
showAt 2 (guestFrame 10 3000)
wallCounts 3 1 "uncovered application uploaded again"
gpuRepaintAll wall
check (gpuCollectImages wall = 0 && not (Slices.overflowed wall.Images)) "overflow kept slices"
masks 7 7 "overflow did not flatten"
check (bufReach > wallBase) "overflow never read the application pixels"
let allThree = wanted [0, 10, 1000; 8, 10, 2000; 24, 10, 3000]
check (screen () = allThree) "flattened pixels"
bufReach <- 0
check (gpuCollectImages wall = 0 && bufReach = 0 && screen () = allThree) "flattened scenes painted again"

// A replacement resets the masks of its own slot only.
showAt 2 (bufAllocTry wallBase)
masks 3 3 "ordinary frame kept its masks"
showAt 1 frame1
masks 3 1 "scene frame kept its flat mask"
gpuRepaintAll wall
let firstTwo = wanted [0, 10, 1000; 8, 10, 2000]
check (gpuCollectImages wall = 40 && screen () = firstTwo) "mixed CPU and GPU pixels"
showAt 0 frame0
masks 3 0 "all slots replaced"
wallCounts 3 3 "valid images uploaded again"
gpuRepaintAll wall
check (gpuCollectImages wall = 80 && screen () = firstTwo) "GPU pixels after replacement"

// A revoked image is repaired from its own frame at once. The same stamp must then
// make a new image instead of using the revoked one.
let lostImage = wall.Inherited.[1].[0]
(bufOf lostImage).Revoked <- true
bufReach <- 0
check (gpuCollectImages wall = 40 && bufReach > wallBase) "revoked image not repaired"
masks 3 2 "revocation flattened the wrong slots"
check (screen () = firstTwo) "revoked image pixels"
showAt 1 frame1
wallCounts 4 3 "revoked image reused for a new frame"
check (wall.Inherited.[1].[0] <> lostImage && (bufOf lostImage).Refs = 0) "revoked image kept"
gpuRepaintAll wall
check (gpuCollectImages wall = 80 && screen () = firstTwo) "pixels after a new upload"
masks 3 0 "new upload stayed flat"
check (buffers |> Seq.filter (fun b -> b.ImageW > 0 && b.Refs > 0) |> Seq.length = 4) "leaked guest image"
printfn "PASS: slice overflow, CPU repair from retained frames, mask resets, moves and revocation"

// Generations: production creates, shows and destroys the slots of a nested desktop,
// picks the stamp and writes the frame. Production receives it in an outer desktop.
let mutable sceneNeed = 0
let nestedParent =
    { parentSurface (-1) with
        EnsureScene = (fun _ need ->
            sceneNeed <- need
            need > 0) }
let nested = sceneState (Some nestedParent) None
let outer = sceneState None (Some worker)
gpuSurfSet outer 0 4 nested.Width
gpuSurfSet outer 0 5 nested.Height
let openSlot sid x =
    LeaseClient.slot <- sid
    check (gpuSurfCreate nested 1 x 0 5 4 = sid) "slot not created"
    gpuSurfSet nested sid gpuSurfWindow 1
let showApp sid (app: SceneSource) =
    bufRetain app.SceneBuffer
    gpuSurfShowWith nested false 0 [||] false 0L sid app.SceneBuffer app.SceneStride 0 0 0 0 kptrNull
let showGeneration sid = kRd64 nested.Surfaces (gpuSurfOff sid gpuSurfSceneShow)
let outerBase = nested.Width * nested.Height * 4
let markerBytes = outerBase + gpuSceneHeader
// The frame of this kind for this window, and the stamp which its receiver reads.
let emitAs expected sid =
    nestedParent.SceneSid <- sid
    match gpuCollectScene nested nestedParent with
    | None -> failwith "nested scene not collected"
    | Some source ->
        let frame = bufAllocTry (gpuSceneBytes nested sid)
        // The base is the nested desktop, with a matte of 2 where the application shows.
        gpuRepaintAll nested
        for i in 0 .. outerBase / 4 - 1 do bufWr32 frame (i * 4) (kRd32 canvas (i * 4<bytes>))
        let items = Slices.items nested.Images
        for i in 0 .. Slices.count nested.Images - 1 do
            let field n = items.[i * Slices.Fields + n]
            for y in field 4 .. field 4 + field 6 - 1 do
                for x in field 3 .. field 3 + field 5 - 1 do bufWr32 frame ((y * nested.Width + x) * 4) 2
        bufFill frame markerBytes (bufCap frame - markerBytes) 0x5A
        gpuWriteScene frame outerBase nested.Width nested.Height source false nested.Images
        check (bufLen frame = sceneNeed) "frame length is not the reserved length"
        if expected = 3 then
            check (bufLen frame = markerBytes) "marker does not end with its header"
            check ((bufOf frame).Bytes.[markerBytes ..] |> Array.forall ((=) 0x5Auy)) "marker wrote application pixels"
        let struct (kind, aw, ah, mark, _) = gpuReadScene frame nested.Width nested.Height
        let generation = showGeneration sid
        check (kind = expected && aw = 5 && ah = 4 && generation > 0L) "emitted scene has no generation"
        // Only a generation whose low word is zero travels without a stamp.
        check (mark = (if generation &&& 0xFFFFFFFFL = 0L then 0L else generation)) "stamp is not the slot's generation"
        struct (frame, mark)
let emit sid = emitAs 1 sid
// Send window 0. The outer desktop must then show this first pixel.
let sendNested uploads reuses (first: char) msg =
    let struct (frame, mark) = emit 0
    check (receiveAt outer 10 0 frame = 1) "nested scene refused"
    check (outer.SceneUploads = uploads && outer.SceneReuses = reuses) msg
    check (bufRd32 outer.Inherited.[0].[0] 0 = int first) "outer desktop shows other pixels"
    mark

openSlot 0 0
openSlot 1 8
showApp 0 appA
showApp 1 appA
let firstMark = sendNested 1 0 'a' "first nested upload"
let struct (_, siblingMark) = emit 1
check (siblingMark <> firstMark) "siblings share a stamp"

// An accepted sibling show gives only the sibling a new generation.
let keptGeneration = showGeneration 0
let siblingBefore = showGeneration 1
showApp 1 appB
check (showGeneration 0 = keptGeneration && showGeneration 1 > siblingBefore) "sibling show changed the wrong generation"
check (sendNested 1 1 'a' "sibling show invalidated the image" = firstMark) "sibling show changed the stamp"

// The window's own replacement invalidates.
showApp 0 appB
check (showGeneration 0 > showGeneration 1) "own show kept its generation"
let ownMark = sendNested 2 1 'A' "own content reused the image"
check (ownMark <> firstMark) "own content kept its stamp"

// The next occupant of a destroyed slot shows other pixels at the same place and size.
let siblingKept = showGeneration 1
let beforeReuse = nestedParent.SceneShows
check (gpuSurfDestroy nested 2 0 = 0 && gpuSurfGet nested 0 0 = 1) "stranger destroyed a slot"
check (gpuSurfDestroy nested 1 0 = 1 && gpuSurfGet nested 0 0 = 0) "slot not destroyed"
check (nestedParent.SceneShows = beforeReuse) "destruction rewound the generations"
openSlot 0 0
check (showGeneration 0 = 0L) "new occupant inherited a generation"
showApp 0 appA
check (showGeneration 0 > beforeReuse && showGeneration 1 = siblingKept) "slot reuse repeated a generation"
let reuseMark = sendNested 3 1 'a' "slot reuse kept the old image"
check (reuseMark <> firstMark && reuseMark <> ownMark) "slot reuse repeated a stamp"

// All 64 bits travel. Set the shared counter as many sibling shows would, and give the
// slot a new occupant with other pixels, while the outer desktop keeps the old image.
let reopenAt generation app =
    check (gpuSurfDestroy nested 1 0 = 1) "rollover slot not destroyed"
    openSlot 0 0
    nestedParent.SceneShows <- generation - 1L
    showApp 0 app
    check (showGeneration 0 = generation && nestedParent.SceneShows = generation) "generation rollover"
    check (showGeneration 1 = siblingKept) "rollover changed the sibling"
let rollovers =
    [ 0x080000001L, appB, 'A'   // the low word has its sign bit set
      0x180000001L, appA, 'a'   // the same low word after 2^32
      0x200000001L, appB, 'A'
      0x300000001L, appA, 'a' ] // the same low word without a sign bit
for i, (generation, app, first) in List.indexed rollovers do
    reopenAt generation app
    check (sendNested (4 + i) (1 + i) first "rollover reused the old image" = generation) "rollover stamp"
    // The same content after a move keeps the stamp and the image.
    gpuSurfSet nested 0 2 2
    check (sendNested (4 + i) (2 + i) first "moved window uploaded again" = generation) "move changed the stamp"
    check (outer.Inherited.[0].[3] = 2) "outer desktop did not move the image"
// A zero low word means no stamp, so not even the same frame content is reused.
reopenAt 0x400000000L appB
check (sendNested 8 5 'A' "zero low word reused the old image" = 0L) "zero low word has a stamp"
check (sendNested 9 5 'A' "zero low word reused its own image" = 0L) "zero low word gained a stamp"
printfn "PASS: scene generations, sibling shows, replacement, slot reuse and stamp rollover"

// Covered applications: nested window 1 is opaque and moves over all of window 0. The
// outer desktop keeps the image of window 0 without drawing it.
let refs h = (bufOf h).Refs
let dormant () = gpuSurfGet outer 0 gpuSurfDormant
let liveImages () = buffers |> Seq.filter (fun b -> b.ImageW > 0 && b.Refs > 0) |> Seq.length
let liveBefore = liveImages ()
let foregroundAt x = gpuSurfSet nested 1 2 x
let revealedRows = [ for i in 0 .. 5 .. 15 -> lower.Substring(i, 5) + "..." + lower.Substring(i, 5).ToUpperInvariant() ]
let coveredRows = [ for i in 0 .. 5 .. 15 -> lower.Substring(i, 5).ToUpperInvariant() + "........" ]
// Send window 0 and compare what the outer screen shows of both windows.
let deliver kind uploads reuses msg =
    let struct (frame, _) = emitAs kind 0
    check (receiveAt outer 10 0 frame = 1) (msg + ": frame refused")
    check (outer.SceneUploads = uploads && outer.SceneReuses = reuses) (msg + ": wrong uploads or reuses")
    gpuRepaintAll outer
    gpuCollectImages outer |> ignore
    let pixels = screenOf outer
    let rows =
        [ for y in 0 .. 3 ->
            System.String(Array.init 13 (fun x ->
                match pixels.[y * canvasW + x] with
                | 0 -> '.'
                | value -> char value)) ]
    check (rows = (if kind = 3 then coveredRows else revealedRows)) (msg + ": wrong pixels")
    if kind = 3 then
        check (outer.Inherited.[0].Length = 0 && outer.PixelScenes = 0) (msg + ": covered image still drawn")
    else check (dormant () = 0 && refs outer.Inherited.[0].[0] = 1) (msg + ": wrong image references")
// Cover the image shown now. It must stay, with one reference.
let cover uploads reuses msg =
    let image = outer.Inherited.[0].[0]
    foregroundAt 0
    deliver 3 uploads reuses msg
    check (dormant () = image && refs image = 1) (msg + ": covered image not kept")
    image
let reveal uploads reuses msg =
    foregroundAt 8
    deliver 1 uploads reuses msg

// The last generation above has no stamp, so its covered frame is the base alone.
foregroundAt 0
nestedParent.SceneSid <- 0
check ((gpuCollectScene nested nestedParent).IsNone && nestedParent.SceneSid = 0) "unstamped window sent a marker"
showApp 0 appA
reveal 10 5 "first appearance"
let coveredImage = cover 10 5 "covered"
deliver 3 10 5 "covered again"
check (dormant () = coveredImage && refs coveredImage = 1) "consecutive marker lost the image"
reveal 10 6 "revealed"
check (outer.Inherited.[0].[0] = coveredImage) "reveal shows another image"

// Revoked while covered: released by the next marker, or by the reveal itself.
for i, again in [0, true; 1, false] do
    let lost = cover (10 + i) 6 "covered before revocation"
    (bufOf lost).Revoked <- true
    if again then
        deliver 3 (10 + i) 6 "covered after revocation"
        check (dormant () = 0 && refs lost = 0) "marker kept a revoked image"
    reveal (11 + i) 6 "revealed after revocation"
    check (refs lost = 0) "reveal kept a revoked image"

// After each of these a marker finds no image, and is accepted without one.
let losses =
    [ "new stamp", (fun () -> showApp 0 appA)
      "new size", (fun () ->
        let struct (frame, _) = emitAs 3 0
        bufWr32 frame (outerBase + 4 * 4) (4 ||| (5 <<< 16))
        check (receiveAt outer 10 0 frame = 1 && dormant () = 0) "image kept at another size")
      "ordinary frame", (fun () ->
        check (receiveAt outer 10 0 (bufAllocTry outerBase) = 1 && dormant () = 0) "ordinary frame kept the image")
      "slot reuse", (fun () ->
        gpuSurfSet outer 0 0 1
        gpuSurfSet outer 0 7 1
        check (gpuSurfDestroy outer 1 0 = 1 && dormant () = 0) "destroyed slot kept the image"
        LeaseClient.slot <- 0
        check (gpuSurfCreate outer 1 0 0 nested.Width nested.Height = 0) "outer slot not reused") ]
for i, (what, lose) in List.indexed losses do
    let lost = cover (12 + i) 6 what
    lose ()
    deliver 3 (12 + i) 6 (what + ", cold marker")
    check (dormant () = 0 && refs lost = 0) (what + ": covered image not released")
    reveal (13 + i) 6 (what + ", revealed")

// No rectangles are valid only with a stamp, no lease and no pixels. A refused marker
// leaves the kept image alone.
let heldImage = cover 16 6 "covered before malformed markers"
let struct (marker, _) = emitAs 3 0
let markerWords = [ for i in [1; 2; 3; 4; 5; 6; 7; 511] -> i, bufRd32 marker (outerBase + i * 4) ]
let writeMarker length changes =
    bufSetLen marker length
    for i, value in markerWords @ ((2, length) :: changes) do bufWr32 marker (outerBase + i * 4) value
for what, length, changes in
    [ "version 1", markerBytes, [1, 1; 7, 0; 511, 0]
      "lease", markerBytes, [1, 1; 6, 9; 7, 0; 511, 0]
      "stamped lease", markerBytes, [6, 9]
      "payload", markerBytes + 5 * 4 * 4, []
      "negative count", markerBytes, [5, -1]
      "empty application", markerBytes, [4, 0] ] do
    writeMarker length changes
    let struct (kind, _, _, _, _) = gpuReadScene marker nested.Width nested.Height
    check (kind = -1) (what + ": malformed marker")
    check (receiveAt outer 10 0 marker = 0 && refs marker = 1) (what + ": malformed marker shown")
    check (dormant () = heldImage && refs heldImage = 1) (what + ": malformed marker dropped the image")
writeMarker markerBytes []
check (receiveAt outer 10 0 marker = 1 && dormant () = heldImage) "restored marker refused"
reveal 16 7 "revealed after malformed markers"
check (outer.Inherited.[0].[0] = heldImage && liveImages () = liveBefore) "covered images leaked"
printfn "PASS: covered markers, dormant reuse, revocation, invalidation and malformed markers"

// A resize which glides withholds CONFIGURE until its deadline or the end of the glide.
let gliding = sceneState None None
gpuSurfSet gliding 0 0 1
gpuSurfSet gliding 0 1 1
gliding.Prism.Live <- 1
gliding.Prism.Moving <- 1
gliding.Prism.Motions.[0].Live <- true
// The window is on screen at 0,0. A new size queues its CONFIGURE after the hold.
let resizeTo x =
    gpuPrismHoldConfigure gliding 0 x 0
    configPending <- 1
    gpuEventControl gliding 0
let configState held sent msg = check (gliding.Prism.ConfigHeld = held && configSent.Count = sent) msg
clockMs <- 1000L
resizeTo 10
configState 1 0 "glide did not hold its configure"
clockMs <- 1100L
resizeTo 20
clockMs <- 1149L
gpuPrismConfigure gliding
configState 1 0 "configure sent before its deadline"
clockMs <- 1150L
gpuPrismConfigure gliding
configState 0 1 "retarget postponed the first deadline"
resizeTo 30
gliding.Prism.Moving <- 0
gpuPrismConfigure gliding
configState 0 2 "configure held after the glide"
gliding.Prism.Moving <- 1
resizeTo 10
configState 1 2 "second glide not held"
resizeTo 0
configState 0 3 "resize in place held"
gliding.Prism.Reduced <- true
resizeTo 10
configState 0 4 "reduced motion held"
gliding.Prism.Reduced <- false
resizeTo 10
configPending <- 0
gpuFlushConfigure gliding 0
configState 0 4 "flush sent a configure which was not pending"
resizeTo 10
gpuPrismForget gliding 0
configState 0 4 "forgotten slot kept its hold"
check (gliding.Prism.Retained = 0) "forgotten slot kept its retained frame"
printfn "PASS: configure hold, first deadline, settled glide and immediate resizes"

// A resized window which glides shows its old frame, clipped to the new size, until a
// frame with the current serial and size is accepted. It is on screen at 0,0.
let resized640 = sceneState None None
for field, value in [0, 1; 4, 640; 5, 440; 7, 1; gpuSurfWindow, 1] do gpuSurfSet resized640 0 field value
let committed = bufAllocTry (640 * 440 * 4)
gpuSurfShowWith resized640 false 0 [||] false 0L 0 committed (640 * 4) 0 0 0 0 kptrNull
resized640.Prism.Live <- 1
resized640.Prism.Moving <- 1
resized640.Prism.Motions.[0].Live <- true
configPending <- 0
configSent.Clear()
// The two steps of gpuPrismPlace for a new size.
let glideTo x w h =
    gpuPrismHoldConfigure resized640 0 x 0
    gpuWindowGeometry resized640 0 0 x 0 w h
let shownState retained held sent w h msg =
    let p = resized640.Prism
    check (p.Retained = retained && p.ConfigHeld = held && configSent.Count = sent) (msg + ": wrong masks or configures")
    check (gpuShownSize resized640 0 = struct (w, h)) (msg + ": wrong shown size")
let presentAt serial h frame =
    bufRetain frame
    gpuRegionClear dirty
    gpuRegionAdd dirty 0 0 550 h
    gpuNestedPresent resized640 1 7 (gpuParentPresent 0 frame serial dirty)
shownState 0 0 0 640 440 "first frame"
glideTo 10 550 720
shownState 1 1 0 550 440 "configure held"
clockMs <- clockMs + 150L
gpuPrismConfigure resized640
shownState 1 0 1 550 440 "configure sent"
// Clipped to the committed 640x440, not to the 550x720 which never had a frame.
glideTo 20 700 400
shownState 1 1 1 640 400 "retarget"
glideTo 30 550 720
shownState 1 1 1 550 440 "second retarget"

let replacement = bufAllocTry (550 * 720 * 4)
let small = bufAllocTry (640 * 440 * 4)
let serial = gpuSurfGet resized640 0 gpuSurfSerial
check (serial = 3) "a resize did not take a new serial"
for what, sent, h, frame in
    [ "stale serial", serial - 1, 720, replacement
      "unknown serial", serial + 1, 720, replacement
      "old size", serial, 440, small ] do
    check (presentAt sent h frame = 0 && refs frame = 1) (what + ": frame accepted or leaked")
    check (gpuSurfGet resized640 0 1 = committed && refs committed = 1) (what + ": committed frame lost")
    shownState 1 1 1 550 440 what
check (presentAt serial 720 replacement = 1) "current frame refused"
check (gpuSurfGet resized640 0 1 = replacement && refs replacement = 2 && refs committed = 0) "current frame not shown"
shownState 0 1 1 550 720 "current frame"

// A resize in place retains nothing. Its configure is sent at once.
glideTo 0 600 700
shownState 0 0 2 600 700 "resize in place"
glideTo 40 500 710
shownState 1 1 2 500 710 "glide before destruction"
check (gpuSurfDestroy resized640 1 0 = 1 && refs replacement = 1) "retained slot not destroyed"
check (resized640.Prism.Retained = 0 && resized640.Prism.ConfigHeld = 0) "destroyed slot kept its masks"
printfn "PASS: retained frame size, retargets, refused frames, current commit and slot reuse"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
