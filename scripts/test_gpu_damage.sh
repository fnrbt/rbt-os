#!/usr/bin/env bash
# Run the freestanding damage code over host byte storage, without a GPU.
set -eu
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
printf '#load "%s"\n' "$PWD/lib/protocols/Wire.fs" "$PWD/lib/protocols/Graphics.protocol.fs" \
    "$PWD/scripts/compositor_fixture.fsx" "$PWD/os/rbo.fs" "$PWD/os/managed_link.fs" \
    "$PWD/services/graphics/composit_image.fs" "$PWD/lib/protocols/SceneClient.fs" \
    "$PWD/lib/protocols/LeaseClient.fs" "$PWD/lib/protocols/FrameClient.fs" "$PWD/lib/protocols/Presentation.fs" \
    "$PWD/../rbt-composit/src/Motion.fs" "$PWD/../rbt-composit/src/PrismLayout.fs" \
    "$PWD/lib/graphics/RelativePointer.fs"
cat <<'FS'
[<Measure>] type bytes
type KPtr = int
let memory = Array.zeroCreate<byte> (1 <<< 26)
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) = p + int off
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
// One page may be mapped to other storage, for writing only.
let mutable mapped : struct (KPtr * byte[] * int) = struct (-1, [||], 0)
let kCopyArrayBytes (dst: KPtr) (src: byte[]) (off: int) (n: int) =
    let struct (page, target, at) = mapped
    if dst = page then System.Array.Copy(src, off, target, at, n) else System.Array.Copy(src, off, memory, dst, n)
let kCopy dst (src: KPtr) (n: int<bytes>) = kCopyArrayBytes dst memory src (int n)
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
cat <<'FS'
    // The lane to a parent carries the typed request itself.
    let mutable encoded : Graphics.Request option = None
    let writeFrame (_: KPtr) request =
        encoded <- Some request
        64<bytes>
FS
sed -n '/^let private gpuDecodeDamage /,/^let private gpuReadScene /{ /^let private gpuReadScene /!p; }' services/graphics/gpu_comp.fs
# The parent's packing alone: return the record instead of sending it.
sed -n '/^let private gpuParentRepair /,/Image = WireIpc.share buf }/{ s/gpuParentPresent (client: GpuClient)/gpuParentRegions/; s/ (scene: SceneFrame option)//; p; }' services/graphics/gpu_comp.fs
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
let packet = gpuParentRegions 0 1 0 dirty
check (gpuDecodeDamage packet 1920 1080 incoming && boxes incoming = [clock;cursor]) "sparse wire roundtrip"
// Empty, missing first box, boxes after the terminator, and truncated boxes.
let badRecords: Graphics.Regions list =
    [ { packet with A = 0L; B = 0L }
      { packet with A = 0L }
      { packet with B = 0L; C = packet.B }
      { packet with D = packet.B }
      { packet with E = packet.B }
      { packet with B = packet.B &&& 0xFFFFL }
      { packet with B = packet.B &&& 0xFFFFFFFFFFFFL } ]
for bad in badRecords do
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
let reduced = gpuParentRegions 0 1 0 dirty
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

// Layered scenes: the production sender, wire decisions, receiver, import, slices and
// painters over byte arrays. Only buffers, lanes, the render worker and the draw
// program are doubles.
open Presentation
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kRdPtr p off : KPtr = int (kRd64 p off)
// Deadlines run on a clock which only the test and a wait move.
[<Measure>] type ms
[<Measure>] type us
type Deadline = int64
let mutable clockMs = 0L
let nowUs () = clockMs * 1000L<us>
let deadlineInMs (delay: int64<ms>) : Deadline = clockMs + int64 delay
let deadlinePassed (deadline: Deadline) = clockMs >= deadline
type SendEndpoint = int
type RecvEndpoint = int
type Event = Never | Always of int | BuffersChanged of int | EndpointWritable of int
let ENDPOINT_CLOSED = -5
let endpointReceiverForSend (_: SendEndpoint) = 1
let syncUntil (_: Event) (deadline: Deadline) =
    clockMs <- max clockMs deadline
    0
type TestBuffer =
    { Bytes: byte[]; ImageW: int; ImageH: int; mutable Used: int; mutable Refs: int; mutable Revoked: bool; mutable Frozen: bool }
let buffers = ResizeArray<TestBuffer>()
let bufOf (h: int) : TestBuffer = buffers.[h - 1]
let bufAdd (data: byte[]) w h =
    buffers.Add { Bytes = data; ImageW = w; ImageH = h; Used = data.Length; Refs = 1; Revoked = false; Frozen = false }
    buffers.Count
let mutable allocFails = false
let bufAllocTry (size: int) = if allocFails then 0 else bufAdd (Array.zeroCreate<byte> size) 0 0
let bufAllocFrameTry = bufAllocTry
let bufCap h = (bufOf h).Bytes.Length
let bufLen h = (bufOf h).Used
let bufRefs h = (bufOf h).Refs
let bufRetain h = (bufOf h).Refs <- (bufOf h).Refs + 1
let bufRelease h =
    check ((bufOf h).Refs > 0) "buffer released twice"
    (bufOf h).Refs <- (bufOf h).Refs - 1
let private writable h =
    check ((bufOf h).Refs > 0 && not (bufOf h).Frozen) "write to a released or frozen buffer"
    bufOf h
let bufSetLen h n = (writable h).Used <- n
let bufRd32 h (off: int) = System.BitConverter.ToInt32((bufOf h).Bytes, off)
let bufWr32 h (off: int) (value: int) = System.BitConverter.GetBytes(value).CopyTo((writable h).Bytes, off)
let bufFill h (off: int) (n: int) (value: int) = System.Array.Fill<byte>((writable h).Bytes, byte value, off, n)
// Bytes copied between buffers: application pixels into a frame or out of one.
let mutable copiedBytes = 0
let bufCopy dst (doff: int) src (soff: int) (n: int) =
    if n <= 0 || doff > bufCap dst - n || soff > bufCap src - n then 0
    else
        System.Array.Copy((bufOf src).Bytes, soff, (writable dst).Bytes, doff, n)
        copiedBytes <- copiedBytes + n
        n
// Buffers are scattered in chunks of three pixels. A chunk is read through one mapped
// page and written through another.
let bufH (h: int) = h
let bufIsContig (_: int) = 0
let bufAddrPtr (_: int) : KPtr = failwith "no buffer is contiguous"
let kCopyRows (_: KPtr) (_: int<bytes>) (_: KPtr) (_: int<bytes>) (_: int<bytes>) (_: int) : unit = failwith "no buffer is contiguous"
let bufSpan h (off: int) = min (12 - off % 12) (bufCap h - off)
let bufWindow = pageAllocK ()
let bufTarget = pageAllocK ()
let bufAtK h (off: int) (n: int) : KPtr =
    check (off >= 0 && n > 0 && n <= bufSpan h off && bufRefs h > 0) "read outside a chunk"
    System.Array.Copy((bufOf h).Bytes, off, memory, bufWindow, n)
    bufWindow
let bufAtPtr h (off: int) (n: int) : KPtr =
    check (off >= 0 && n > 0 && n <= bufSpan h off) "write outside a chunk"
    mapped <- struct (bufTarget, (writable h).Bytes, off)
    bufTarget
// Freezing keeps the buffer and its reference.
type FrozenBuf = FrozenBuf of int
let noFrozenBuf = FrozenBuf 0
let mutable freezeFails = false
let mutable freezes = 0
let mutable frozenReads = 0
let bufFreeze h =
    if freezeFails then noFrozenBuf
    else
        (writable h).Frozen <- true
        freezes <- freezes + 1
        FrozenBuf h
let bufFrozenRelease (FrozenBuf h) = bufRelease h
let bufFrozenCopyOut (FrozenBuf h) (off: int<bytes>) (dst: KPtr) (n: int<bytes>) =
    check ((bufOf h).Frozen && bufRefs h > 0) "read of a released backing"
    System.Array.Copy((bufOf h).Bytes, int off, memory, dst, int n)
    frozenReads <- frozenReads + 1
    true
let bufMetaGet (_: int) (_: int) = 0
let bufGeneration () = 0
let procCheckpoint () = false
let vgpuIsImage h = h > 0 && (bufOf h).ImageW > 0
let vgpuImageFits h w height =
    vgpuIsImage h && (bufOf h).ImageW = w && (bufOf h).ImageH = height && (bufOf h).Refs > 0 && not (bufOf h).Revoked
let vgpuReapImages () = ()
let putS (_: string) = ()
let putd (_: int) = ()
let nl () = ()
module Rbt =
    module Renderer =
        module RenderStream =
            let opaqueImage serial w h : byte[] =
                [| serial; w; h; 0; 0; 0; 0 |] |> Array.collect System.BitConverter.GetBytes
FS
sed -n '/^let RENDER_GPU1_MAX_SIDE /p; /^let RENDER_GPU1_MAX_TEXTURE_BYTES /p; /^let RENDER_SCENE_HEADER /p; /^let RENDER_SCENE_MAX_BYTES /p; /^let renderGpu1TargetBytes /,/^$/p; /^let renderSceneBytes /,/^$/p; /^let renderPickSpare /,/^$/p; /^let renderGrowSpare /,/^$/p' services/graphics/gpu_render_seam.fs
sed -n '/^module Slices =/,/^    \/\/ Host images cannot be blended/{ /^    \/\/ Host images cannot be blended/!p; }' services/graphics/Drawing.fs
# The real surface target and its copies. No scanout device exists here, so drop the
# Screen cases.
echo 'module Drawing ='
sed -n '/^type Target /p; /^let surface /p; /^let private destination /,/^$/p
/^let private mark /,/^$/p; /^let private yieldRow /,/^$/p
/^let private scatter /,/^$/p; /^let copyFrozen /,/^$/p; /^let isImage /p; /^let canQueue /,/^$/p' services/graphics/Drawing.fs |
    sed '/^    | Screen /d; s/private | Screen of Device //; s/^let private scatter /let scatter /; s/^/    /'
echo 'module DrawClient ='
sed '1d; s/^/    /' services/graphics/DrawClient.fs
echo 'module FrameLayers ='
sed -n '/^    let release (layers/,/vgpuReapImages ()$/p' services/graphics/Drawing.fs
cat <<'FS'
    // Slices of GPU windows inside a flat frame, by frame.
    let sent = System.Collections.Generic.Dictionary<int, int[]>()
    let cancel (frame: int) = sent.Remove frame |> ignore
    let publish (_: int) (_: int) slices = Slices.count slices = 0
    let take (frame: int) (_: int) : int[] =
        match sent.TryGetValue frame with
        | true, layers ->
            cancel frame
            layers
        | _ -> [||]
module Render =
FS
sed -n 's/^let failed /    &/p; s/^let readback /    &/p; s/^let image /    &/p; s/^let pending /    &/p
s/^let private minEnvelope /    &/p; s/^let maxEnvelope /    &/p; s/^let validEnvelopeLength /    &/p' user/render.fs
cat <<'FS'
    // The worker answers with Kind. Its image holds exactly the pixels which followed
    // the prefix, and it keeps no reference to the envelope.
    type Port =
        { Submit: SendEndpoint; mutable Next: int; mutable Closed: bool; mutable Ready: bool
          mutable Kind: int; mutable Result: int }
    let port () = { Submit = 1; Next = 1; Closed = false; Ready = true; Kind = image; Result = 0 }
    let close (lane: Port) = lane.Closed <- true
    let readyForDraw (lane: Port) = lane.Ready && not lane.Closed
    let ready (_: Port) = Never
    let readbackFits handle w h = bufLen handle = w * h * 4
    let submit (lane: Port) (FrozenBuf commands) =
        let serial, w, h = bufRd32 commands 0, bufRd32 commands 4, bufRd32 commands 8
        check ((bufOf commands).Frozen && serial = lane.Next && bufLen commands = 28 + w * h * 4) "uploaded extent"
        let pixels () = (bufOf commands).Bytes.[28 ..]
        lane.Result <-
            if lane.Kind = image then bufAdd (pixels ()) w h
            elif lane.Kind = readback then bufAdd (pixels ()) 0 0
            else 0
        lane.Next <- serial + 1
        serial
    let tryWait (lane: Port) (_: int) : struct (int * int) = struct (lane.Kind, lane.Result)
FS
sed -n '/^module NativeRender =/,/^    let connect /{ /^    let connect /!p; }' lib/graphics/WindowTransport.fs
sed -n '/^let COMP_F_/p; /^let COMP_ST_/p' lib/protocols/comp_proto.fs
cat <<'FS'
module RenderGuest =
    type Delegation = { mutable Leases: RenderLease[]; mutable Closed: bool }
FS
sed -n '/^    let private markerMagic /,/^            else -1$/p; /^    let internal holds /,/^$/p' lib/graphics/WindowTransport.fs
cat <<'FS'
// The production scene actor, its clients and the layout geometry.
module WM = CompositImage
module Server = SceneClient
module PrismLayout = Composit.PrismLayout
FS
# The scene format, the committed child, the parent and the release of a lease.
sed -n 's/^type private /type /
/^let private gpuDropLease /,/^$/p
/^let private gpuSceneMagic /,/Event option }/p' services/graphics/gpu_comp.fs
cat <<'FS'
module GraphicsCaps =
    type IDisplay =
        abstract Brightness: int -> int
type RenderSession = { mutable Serving: bool; mutable Leases: RenderLease[] }
type GpuServerPort =
    { Grant: Grant; CanPresentCandidates: bool; AppTitle: string; Marking: struct (string * string) option
      RenderApp: RenderGuest.Delegation option }
type GpuServerClient = { Port: GpuServerPort; Render: RenderSession option }
// The fields of the motion state which the extracted code uses.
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
// The tests choose their slots. Chrome is not drawn.
let gpuSurfMax = 3
let bufMaxBytes = 1 <<< 24
module DesktopHost =
    type Chrome = { Nodes: int option[] }
type GpuSurfaceState =
    { Surfaces: KPtr; Inherited: int[][]; Children: ChildScene option[]; Images: Slices.Set; Parent: ParentSurface option
      Clients: GpuServerClient[]; SceneLane: Render.Port option; Drawing: Drawing.Target; Canvas: KPtr
      Display: GraphicsCaps.IDisplay option; LookChanged: bool; mutable LookDamage: bool
      mutable Composes: int; mutable MaxSubmitUs: int64; mutable MaxPresentUs: int64
      Width: int; Height: int; Desktop: WM.Instance; Titles: string[]; Chrome: DesktopHost.Chrome option
      ApplicationDesktop: bool; mutable FenceMask: int
      // The slot which has an input method panel, or -1.
      mutable Candidate: int
      Prism: PrismOutput; mutable Relative: RelativePointer.State; mutable WindowsChanged: bool
      mutable DragSid: int; mutable DragEdges: uint32; mutable NextSerial: int
      mutable Hidden: int; mutable SceneUploads: int; mutable SceneReuses: int; mutable Released: int
      mutable MaxWorkerUs: int64; mutable MaxPaintUs: int64 }
FS
# In file order: fields, damage, slot access, grants, visibility, projection and the
# collection and painting of a nested desktop's child.
sed -n '/^let private gpuSurfFlags /,/^let private gpuSurfScenes /p
/^let private gpuDamageStorage /p
/^let private parentMarkDirty /,/^$/p
/^let private gpuSurfOff /,/^let private gpuSurfGetK /p
/^let private gpuLive /,/^$/p
/^let private gpuMarking /,/^$/p
/^let private gpuDecorated /,/^$/p
/^let private gpuDesktopNegotiatesSize /,/^$/p
/^let private gpuFixedProjection /,/^$/p
/^let private gpuBufferSize /,/^$/p
/^let private gpuVisible /,/^$/p
/^let private gpuBacked /,/^$/p
/^let private gpuProjectAt /,/^$/p
/^let private gpuProject /,/^$/p
/^let private gpuPlanLogical /,/^$/p
/^let private gpuSceneSid /,/^$/p
/^let private gpuInherited /,/^$/p
/^let private gpuCollectSurface /,/^$/p' services/graphics/gpu_comp.fs
cat <<'FS'
// Production batches and acknowledges the actor's controls. Only the records which
// it would publish to a client's endpoint are kept here instead.
module DeliveryClient =
    open DeliveryWire
    type Command = { Event: int; W: int; H: int; Serial: int; States: int }
    type Target = { Output: int; Desktop: CompositImage.Instance; Slot: int; InputSource: int }
    let trace = ResizeArray<Command>()
    let sent event w h serial states =
        trace.Add { Event = event; W = w; H = h; Serial = serial; States = states }
        true
    let focusWords = 0
    let endpointSendRoom (room: int) = room
    let session (_: Target) (_: int) = true
    let focus (_: Target) (_: int) focused = sent (if focused then FocusIn else FocusOut) 0 0 0 0
    let configure (_: Target) (_: int) w h serial states = sent Configure w h serial states
    let close (_: Target) (_: int) = sent Close 0 0 0 0
FS
sed -n '/^let control /p; /^let deliver /,/^$/p' services/graphics/DeliveryClient.fs | sed 's/^/    /'
cat <<'FS'
// Walk the visible slots in place of the draw program, with the production collector
// and painters for each. Without the shell, wallpaper, frames and cursor.
let matte = 0x11151D
let gpuExecuteBox (state: GpuSurfaceState) (_: KPtr) collect (_: bool) bx by br bb =
    let fill l t r b color =
        for y in t .. b - 1 do
            for x in l .. r - 1 do kWr32 state.Canvas ((y * state.Width + x) * 4<bytes>) color
    if not collect then fill bx by br bb 0
    for sid in 0 .. gpuSurfMax - 1 do
        let struct (sw, sh) = gpuShownSize state sid
        let struct (w, h) = gpuBacked state sid sw sh
        let x, y = gpuShownX state sid, gpuShownY state sid
        let l, t, r, b = max bx x, max by y, min br (x + w), min bb (y + h)
        if gpuSurfGet state sid 0 = 1 && gpuVisible state sid && l < r && t < b then
            if collect then
                Slices.subtract state.Images l t r b
                gpuCollectSurface state sid x y l t r b
            elif sid = gpuSceneSid state || gpuSurfGet state sid gpuSurfLease <> 0 then fill l t r b matte
            else
                Drawing.scatter state.Drawing (gpuSurfGet state sid 1) (gpuSurfGet state sid 6) x y l t r b
                gpuInherited state sid false x y l t r b
let gpuPresentDisplay (_: GpuSurfaceState) =
    gpuDirtyClear ()
    true
let frameInsets () = struct (1, 28, 1)
let gpuChrome (_: GpuSurfaceState) (_: int) = ()
let gpuPrismSent (_: GpuSurfaceState) = ()
let gpuPrismReplied (_: GpuSurfaceState) (_: bool) = ()
// Requests other than frames.
let gpuOpenWindow (_: GpuSurfaceState) (_: GpuServerPort) (_: int) (_: int) (_: Graphics.OpenWindow) = -1
let gpuWindowDrop (_: GpuSurfaceState) (_: int) = 0
let gpuCandidate (_: GpuSurfaceState) (_: int) (_: Graphics.CandidateFrame) = 0
let gpuTypedPresent (_: GpuSurfaceState) (_: int) (_: Graphics.Frame) = 0
let gpuRelativePointer (_: GpuSurfaceState) (_: int) (_: int) (_: int) (_: int) = 0
let gpuWindowControl (_: GpuSurfaceState) (_: int) (_: Graphics.Request) = 0
// A posted request holds a reference to its frame.
type GpuClient = { mutable Full: bool; Posted: System.Collections.Generic.Queue<Graphics.Request> }
module Graphics =
    module RequestCodec =
        let encode (request: Graphics.Request) = request
let windowPeer (_: GpuClient) = 7
let trySubmitImage (client: GpuClient) (_: KPtr) (_: int<bytes>) buf =
    if client.Full then Some (EndpointWritable 1)
    else
        bufRetain buf
        client.Posted.Enqueue WireIpc.encoded.Value
        None
let configSent = DeliveryClient.trace
let gpuEventTarget (state: GpuSurfaceState) sid : DeliveryClient.Target =
    { Output = 64; Desktop = state.Desktop; Slot = sid; InputSource = -1 }
// Fixed frame insets of 1, 28 and 1.
let gpuWindowLimits (state: GpuSurfaceState) (_: int) = struct (1, 28, state.Width - 2, state.Height - 29)
// Drawn frames, panel pixels, the cursor and the log play no part in a change of
// geometry here.
let gpuDismissPanel (state: GpuSurfaceState) sid = if state.Candidate = sid then state.Candidate <- -1
let gpuMovePanel (_: GpuSurfaceState) (_: int) = ()
let gpuCursorRefresh (_: GpuSurfaceState) () = ()
let gpuViewport (_: GpuSurfaceState) (_: int) = ()
FS
# In file order: damage and painting, images and their loss, the choice and content of
# a scene, submission, tokens, slots and shows, the delivery of controls, planned and
# direct changes of geometry, the CONFIGURE hold, title drags, the client's pointer
# coordinates, the whole receive path with its grants, snaps, the parent's reply and the
# sender.
sed -n '/^let private gpuDrawBox /,/^$/p
/^let private gpuPaintBox /,/^$/p
/^let private gpuInvalidate /,/^$/p
/^let private gpuSurfComposeBox /,/^$/p
/^let private gpuSurfComposeFrame /,/^$/p
/^let private gpuSurfComposeSlot /,/^$/p
/^let mutable private display/p
/^let private gpuHasImages /,/^$/p
/^let private gpuCollectSlices /,/^$/p
/^let private gpuRepaintAll /,/^$/p
/^let private gpuDropImages /,/^$/p
/^let private gpuCollectImages /,/^$/p
/^let private gpuSceneBytes /,/^$/p
/^let private gpuLeaseKey /,/^$/p
/^let private gpuLeaseFits /,/^$/p
/^let private gpuReadLease /,/^$/p
/^let private gpuSceneFits /,/^$/p
/^let private gpuChooseScene /,/^$/p
/^let private gpuCollectScene /,/^$/p
/^let private gpuPrismUnhold /,/^$/p
/^let private gpuSurfFlushDirty /,/^$/p
/^let private gpuSurfOk /,/^let private gpuSurfMine /p
/^let private gpuSurfToken /,/^$/p
/^let private gpuSurfResolve /,/^$/p
/^let private gpuSurfRelease /,/^$/p
/^let private gpuPrismForget /,/^$/p
/^let private gpuSurfCreate /,/^$/p
/^let private gpuSurfCancelPending /,/^$/p
/^let private gpuSurfShowWith /,/^$/p
/^let private gpuSurfFits /,/^$/p
/^let private gpuSurfDrop /,/^    if gpuSurfMine /p
/^let private gpuResizing /,/^$/p
/^let private gpuReadScene /,/^$/p
/^let private gpuImportChild /,/^$/p
/^let private gpuFindLease /,/^$/p
/^let private gpuReportLease /,/^$/p
/^let private gpuNestedDamage /,/^$/p
/^let private gpuNestedShow /,/^$/p
/^let private gpuNestedPresent /,/^$/p
/^let private gpuChildPlaceable /,/^$/p
/^let private gpuNestedScene /,/^$/p
/^let private gpuRequest /,/^$/p
/^let private gpuParentReply /,/^$/p
/^let private copyParentBox /,/^$/p
/^let private gpuParentPresent /,/^$/p
/^let private gpuWriteScene /,/^    bufSetLen buf source.SceneBytes/p
/^let private gpuConfigPending /p
/^let private gpuDeliverControl /,/^$/p
/^let private gpuEventControl /p
/^let private gpuFlushConfigure /,/^$/p
/^let private gpuQueueConfigure /,/^$/p
/^let private gpuWindowFacts /,/^$/p
/^let private gpuWindowFits /,/^$/p
/^let private gpuFollowDrag /,/^$/p
/^let private gpuApplyMove /,/^$/p
/^let private gpuWindowGeometry /,/^$/p
/^let private gpuWindowAction /,/^$/p
/^let private gpuWindowMoveLocked /p
/^let private gpuPrismGlides /,/^$/p
/^let private gpuPrismHoldConfigure /,/^$/p
/^let private gpuPrismPlace /,/^$/p
/^let private gpuPrismConfigure /,/^$/p
/^let private gpuBeginDrag /,/^$/p
/^let private gpuContentPoint /,/^$/p
/^let private gpuSnap /,/^$/p' services/graphics/gpu_comp.fs
# The two spares of a hosted output, with its own choice, growth and repair of them.
echo 'let hostedOutput (client: GpuClient) sid w h (pixels: KPtr) ='
echo '    let size = w * h * 4'
sed -n '/^        let frame bytes =/,/^            buf$/{ s/^    //; p; }' services/graphics/gpu_comp.fs
echo '    let spares = [| frame size; frame size |]'
sed -n '/^            let isFree spare/,/^                    blocked$/{ s/^        //; p; }' services/graphics/gpu_comp.fs
cat <<'FS'
    struct (spares, ensureScene, presentFn)
let parentSurface sid pixels ensure present : ParentSurface =
    { Pixels = pixels; Layered = true; EnsureScene = ensure; RenderLane = None; Sid = sid; Serial = 0
      SceneSid = -1; SceneShows = 0L; SceneSubmitted = 0L; SceneAccepted = 0L; SceneRetry = 0L
      Events = 1; Reply = 1; Dirty = kptrNull; Open = true; Closed = false; Focused = true
      Blocked = Never; Present = present }
let canvasW, canvasH = 32, 10
let pixelAlloc w h : KPtr =
    let pixels = next
    next <- next + (w * h * 4 + 4095) / 4096 * 4096
    pixels
let prismOutput () : PrismOutput =
    { On = true; Reduced = false; Live = 0; Moving = 0; LaunchHeld = 0; LaunchSent = 0
      ConfigHeld = 0; ConfigDue = Array.create gpuSurfMax 0L; Retained = 0; Kick = false
      Identity = Array.create gpuSurfMax 0; ShownX = Array.create gpuSurfMax 0; ShownY = Array.create gpuSurfMax 0
      Windows = Array.init gpuSurfMax (fun _ -> PrismLayout.createWindow ())
      Motions = Array.init gpuSurfMax (fun _ -> PrismMotion.create ()); ClickSid = -1; Reflow = false }
let clientOf grant app render : GpuServerClient =
    { Port = { Grant = grant; CanPresentCandidates = false; AppTitle = "test"; Marking = None; RenderApp = app }
      Render = render }
let sceneSized w h (parent: ParentSurface option) lane : GpuSurfaceState =
    let surfaces = pageAllocK ()
    // As gpuSurfaceState: neither spare has a base yet.
    match parent with
    | Some p ->
        p.Dirty <- gpuDamageStorage surfaces
        for i in 1 .. 2 do gpuRegionAdd (kAdd p.Dirty (i * gpuRegionBytes)) 0 0 w h
    | None -> ()
    let pixels = match parent with Some p -> p.Pixels | None -> pixelAlloc w h
    { Surfaces = surfaces; Inherited = Array.create gpuSurfMax [||]; Images = Slices.create (); Parent = parent
      Children = Array.create gpuSurfMax None; Clients = [| clientOf Grant.Desktop None None |]; SceneLane = lane
      Drawing = Drawing.surface pixels w; Canvas = pixels; Hidden = 0; Display = None
      LookChanged = false; LookDamage = false; Composes = 0; MaxSubmitUs = 0L; MaxPresentUs = 0L
      Width = w; Height = h; Desktop = Actor.create (); Titles = Array.create gpuSurfMax ""; Chrome = None
      ApplicationDesktop = false; FenceMask = 0; Candidate = -1
      Prism = prismOutput (); Relative = RelativePointer.create 0; WindowsChanged = false; DragSid = -1; DragEdges = 0u; NextSerial = 0
      SceneUploads = 0; SceneReuses = 0; Released = 0; MaxWorkerUs = 0L; MaxPaintUs = 0L }
let sceneState parent lane = sceneSized canvasW canvasH parent lane
let idleParent = parentSurface 0 (pixelAlloc canvasW canvasH) (fun _ _ -> false) (fun _ _ _ _ -> None)
let guest = sceneState (Some idleParent) None
idleParent.SceneSid <- 0
let worker = Render.port ()
let refs = bufRefs
let live kind = buffers |> Seq.filter (fun b -> kind b && b.Refs > 0) |> Seq.length
let liveImages () = live (fun b -> b.ImageW > 0)
let liveBackings () = live (fun b -> b.Frozen)
let openWindow (state: GpuSurfaceState) owner sid x y w h =
    check (gpuSurfCreate state owner x y w h = sid) "slot not created"
    gpuSurfSet state sid gpuSurfWindow 1
// Two host windows, each an 8x6 nested desktop, and another client's window.
let session image : RenderSession =
    { Serving = true
      Leases = [| { LeaseKey = 9; LeaseSerial = 1; LeaseW = 5; LeaseH = 4; LeaseImage = image; LeaseShown = false } |] }
let host =
    { sceneState None (Some worker) with
        Clients = [| clientOf Grant.Desktop None (Some { Serving = true; Leases = [||] }); clientOf Grant.Desktop None None |] }
openWindow host 1 0 0 0 8 6
openWindow host 1 1 0 0 8 6
openWindow host 2 2 0 0 8 6
let baseBytes = 8 * 6 * 4
// One character per pixel. '!' is row padding, which must never be sent.
type App = { Buffer: int; Stride: int; W: int; H: int }
let makeApp (text: string) w stride =
    let h = text.Length / w
    let buf = bufAllocTry (stride * h)
    for i in 0 .. stride * h / 4 - 1 do bufWr32 buf (i * 4) (int '!')
    text |> Seq.iteri (fun i c -> bufWr32 buf (i / w * stride + i % w * 4) (int c))
    { Buffer = buf; Stride = stride; W = w; H = h }
let layout (state: GpuSurfaceState) x y l t r b (cuts: struct (int * int * int * int) list) =
    Slices.clear state.Images
    gpuCollectSurface state 0 x y l t r b
    for struct (x0, y0, x1, y1) in cuts do Slices.subtract state.Images x0 y0 x1 y1
let place w h x y l t r b cuts =
    gpuSurfSet guest 0 gpuSurfBufW w
    gpuSurfSet guest 0 gpuSurfBufH h
    layout guest x y l t r b cuts
// Write the guest's slices, and this content, behind a base of w x h.
let writeScene frame w h content aw ah =
    let bytes = match content with ScenePixels _ -> renderSceneBytes w h aw ah | _ -> gpuHeaderSceneBytes w h
    gpuWriteScene frame (w * h * 4) w h
        { Content = content; SceneW = aw; SceneH = ah; SceneShow = 1L; SceneBytes = bytes } guest.Images
let sendApp frame (app: App) = writeScene frame 8 6 (ScenePixels (app.Buffer, app.Stride)) app.W app.H
let sendPlace frame = writeScene frame 8 6 SceneHeld 5 4
// One typed request with its own reference to the frame, through the production grants.
let request state owner make token serial frame =
    if frame <> 0 then bufRetain frame
    let struct (w, h) = gpuBufferSize state 0
    gpuRegionClear dirty
    gpuRegionAdd dirty 0 0 w h
    gpuRequest state state.Clients.[owner - 1].Port 7 owner frame (Some (make (gpuParentRegions token frame serial dirty)))
let send make sid frame = request host (gpuSurfGet host sid 7) make (gpuSurfToken host sid) (gpuSurfGet host sid gpuSurfSerial) frame
let replace, move, flat = send Graphics.ReplaceRegions, send Graphics.PlaceRegions, send Graphics.PresentRegions
// Everything a refusal must leave alone, with every reference.
let front (state: GpuSurfaceState) sid =
    let buf = gpuSurfGet state sid 1
    let child =
        match state.Children.[sid] with
        | None -> []
        | Some c ->
            [ c.ChildW; c.ChildH; c.ChildSerial; c.ChildImage
              (if c.ChildImage = 0 then 0 else refs c.ChildImage)
              (match c.ChildSource with FrozenPixels (FrozenBuf b, _) -> refs b | LeasedImage key -> -key) ]
    buf, (if buf = 0 then 0 else refs buf), List.ofArray state.Inherited.[sid], child, state.SceneUploads, state.SceneReuses
let refused (state: GpuSurfaceState) sid what action =
    let before = front state sid
    check (action () = 0) (what + ": accepted")
    check (front state sid = before) (what + ": changed the front")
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
let shownImage sid = host.Children.[sid].Value.ChildImage
let shownBacking sid = match host.Children.[sid].Value.ChildSource with FrozenPixels (FrozenBuf b, _) -> b | _ -> 0
let blank = ".........."

let lower = "abcdefghijklmnopqrst"
let upper = lower.ToUpperInvariant()
let appA = makeApp lower 5 28
let appB = makeApp upper 5 20
let sceneFrame () = bufAllocTry (renderSceneBytes 8 6 5 4)
let frameA, frameB = sceneFrame (), sceneFrame ()

// Clipped by the left edge, with a window over the middle rows.
place 5 4 -1 2 0 2 4 6 [struct (2, 3, 8, 5)]
sendApp frameA appA
check (replace 0 frameA = 1) "scene refused"
counts 1 0 "first upload"
let clipped = [blank; blank; blank; ".bcde....."; ".gh......."; ".lm......."; ".qrst....."; blank]
let occluded = [blank; blank; blank; ".bcde....."; ".gh......."; ".lm......."; ".q..t....."; blank]
check (picture 1 1 1 1 9 7 [] = clipped) "clipped scene"
check (picture 1 1 1 1 9 7 [struct (2, 6, 4, 8)] = occluded) "host occluder"

// App, occluder and host window all move. A placement carries no application pixels.
let movedPicture = [blank; blank; blank; blank; ".a..de...."; ".f..ij...."; ".klmno...."; ".pqrst...."]
let upperPicture = movedPicture |> List.map (fun (row: string) -> row.ToUpperInvariant())
let shows expected msg = check (picture -2 3 0 3 6 8 [] = expected) msg
let firstImage, firstBacking = shownImage 0, shownBacking 0
place 5 4 3 1 3 1 8 5 [struct (4, 0, 6, 3)]
let movedFrame app =
    let frame = sceneFrame ()
    sendApp frame app
    frame
sendPlace frameB
check (bufLen frameB = baseBytes + gpuSceneHeader) "placement carries more than its header"
let copiedBefore, freezesBefore = copiedBytes, freezes
check (move 0 frameB = 1 && shownImage 0 = firstImage && refs firstImage = 1 && refs firstBacking = 1) "steady child"
check (copiedBytes = copiedBefore && freezes = freezesBefore) "placement copied pixels"
counts 1 1 "steady reuse"
shows movedPicture "moved scene"

// Same size, other content: a later placement shows only the latest.
check (replace 0 (movedFrame appB) = 1 && refs firstImage = 0 && refs firstBacking = 0) "replaced child not released"
shows upperPicture "second content"
check (move 0 frameB = 1) "placement of the second content refused"
shows upperPicture "placement showed the first content"
counts 2 2 "replacement counts"

// No visible part, twice, then all of it again.
let heldImage = shownImage 0
place 5 4 3 1 3 1 8 5 [struct (0, 0, 8, 6)]
let hidden = sceneFrame ()
sendPlace hidden
for _ in 1 .. 2 do
    check (move 0 hidden = 1 && refs heldImage = 1 && refs (shownBacking 0) = 1) "covered child not kept"
    shows (List.replicate 8 blank) "covered child drawn"
check (move 0 frameB = 1 && shownImage 0 = heldImage) "reveal refused"
shows upperPicture "revealed scene"
counts 2 5 "cover uploaded"
place 5 4 3 1 3 1 8 5 [struct (4, 0, 6, 3)]

// A flat frame detaches the child, so there is nothing left to place.
let heldBacking = shownBacking 0
let plain = bufAllocTry baseBytes
check (flat 0 plain = 1 && host.Children.[0].IsNone && refs heldImage = 0 && refs heldBacking = 0) "flat frame kept the child"
shows (List.replicate 8 blank) "slices outlived their frame"
refused host 0 "placement after a flat frame" (fun () -> move 0 frameB)
// Whatever follows the pixels of a flat frame is not read.
check (flat 0 (movedFrame appA) = 1 && host.Children.[0].IsNone) "flat frame attached a child"
// A flat frame may bring slices with references of their own.
let window = bufAdd (Array.zeroCreate 80) 5 4
FrameLayers.sent.[plain] <- [| window; 0; 0; 0; 0; 5; 4; 5; 4 |]
check (flat 0 plain = 1 && refs window = 1) "slices of a flat frame lost"
check (replace 0 (movedFrame appA) = 1 && refs window = 0) "replacement kept the flat slices"
shows movedPicture "scene after flat frames"

// Children belong to one slot.
refused host 1 "placement in a sibling slot" (fun () -> move 1 frameB)
check (replace 1 (movedFrame appA) = 1 && shownImage 1 <> shownImage 0) "child crossed surfaces"
counts 4 5 "sibling upload"

// The same byte count, but 4x5 instead of 5x4.
place 4 5 2 0 2 0 6 5 []
let tall = sceneFrame ()
writeScene tall 8 6 SceneHeld 4 5
refused host 0 "placement of another size" (fun () -> move 0 tall)
sendApp tall (makeApp lower 4 16)
check (replace 0 tall = 1) "resized scene refused"
let resized = [blank; "...abcd..."; "...efgh..."; "...ijkl..."; "...mnop..."; "...qrst..."; blank; blank]
check (picture 1 1 1 1 9 7 [] = resized) "resized scene"
refused host 0 "placement of the old size" (fun () -> move 0 frameB)

// A configure generation ends the placements of the one before it.
place 5 4 3 1 3 1 8 5 []
let whole = movedFrame appA
check (replace 0 whole = 1) "scene before a configure refused"
let token = gpuSurfToken host 0
sendPlace frameB
gpuSurfSet host 0 gpuSurfSerial 4
for what, make, frame in ["replacement", Graphics.ReplaceRegions, whole; "placement", Graphics.PlaceRegions, frameB] do
    for serial in [0; 3; 5] do refused host 0 ("stale " + what) (fun () -> request host 1 make token serial frame)
refused host 0 "placement of an older generation" (fun () -> move 0 frameB)
check (replace 0 whole = 1 && move 0 frameB = 1) "current generation refused"

// Tokens name a slot of one owner, at one generation, and never another.
for make, frame in [Graphics.ReplaceRegions, whole; Graphics.PlaceRegions, frameB; Graphics.PresentRegions, plain] do
    let to' owner token () = request host owner make token 4 frame
    refused host 0 "foreign owner" (to' 2 token)
    refused host 2 "foreign window" (to' 1 (gpuSurfToken host 2))
    for wrong in [-1; token + 8; 7; System.Int32.MaxValue] do refused host 0 "unknown token" (to' 1 wrong)
    refused host 0 "missing attachment" (fun () -> request host 1 make token 4 0)
let image0, backing0 = shownImage 0, shownBacking 0
check (gpuSurfDestroy host 2 0 = 0 && gpuSurfDestroy host 1 0 = 1) "slot not destroyed by its owner alone"
check (refs image0 = 0 && refs backing0 = 0) "destroyed slot kept its child"
openWindow host 1 0 0 0 8 6
check (gpuSurfToken host 0 <> token) "slot reuse repeated a token"
refused host 0 "token of the previous window" (fun () -> request host 1 Graphics.ReplaceRegions token 0 whole)
refused host 0 "placement in a new window" (fun () -> move 0 frameB)
check (replace 0 whole = 1) "scene of the new window refused"

// No memory for the private copy, or it cannot be frozen.
for fail in [(fun on -> allocFails <- on); (fun on -> freezeFails <- on)] do
    fail true
    refused host 0 "failed import" (fun () -> replace 0 whole)
    fail false
let backings = liveBackings ()
check (replace 0 whole = 1 && liveBackings () = backings) "failed import leaked"

// Damage one word or the length of an otherwise valid frame.
let probe = sceneFrame ()
let malformed what make frame bytes changes =
    let word i = baseBytes + i * 4
    System.Array.Copy((bufOf frame).Bytes, (bufOf probe).Bytes, bufCap frame)
    bufSetLen probe bytes
    for i, value in changes do bufWr32 probe (word i) value
    refused host 0 what (fun () -> send make 0 probe)
    check (refs probe = 1) (what + ": leaked")
let span i x y dx dy w h = [8 + i * 3, x ||| (y <<< 16); 9 + i * 3, dx ||| (dy <<< 16); 10 + i * 3, w ||| (h <<< 16)]
for make, frame in [Graphics.ReplaceRegions, whole; Graphics.PlaceRegions, frameB] do
    let bytes = bufLen frame
    for what, changes in
        [ "magic", [0, 0]; "version 0", [1, 0]; "version 2", [1, 2]; "total", [2, bytes + 4]; "base size", [3, 6 ||| (8 <<< 16)]
          "empty application", [4, 5]; "huge application", [4, 0xFFFFFFFF]; "negative count", [5, -1]; "count above 96", [5, 97]
          "negative key", [6, -1]; "unknown key", [6, 9]; "reserved word", [7, 1]
          "application x", span 0 1 0 3 1 5 4; "application y", span 0 0 1 3 1 5 4; "base x", span 0 0 0 4 1 5 4
          "base y", span 0 0 0 3 3 5 4; "empty width", span 0 0 0 3 1 0 4; "empty height", span 0 0 0 3 1 5 0
          "wide", span 0 0 0 0 0 6 4; "high", span 0 0 0 0 0 5 5
          "overlapping area", (5, 3) :: List.collect (fun i -> span i 0 0 3 1 5 4) [0; 1; 2] ] do
        malformed what make frame bytes changes
    for length in [bytes - 4; baseBytes + gpuSceneHeader - 4; baseBytes; baseBytes - 4; 0] do
        malformed "length" make frame length [2, length]
    // The same copy is accepted undamaged.
    System.Array.Copy((bufOf frame).Bytes, (bufOf probe).Bytes, bufCap frame)
    bufSetLen probe bytes
    check (send make 0 probe = 1) "undamaged probe refused"
    check (flat 0 plain = 1 && refs probe = 1 && replace 0 whole = 1) "probe not released"
malformed "placement with pixels" Graphics.PlaceRegions whole (bufLen whole) []
malformed "replacement without pixels" Graphics.ReplaceRegions frameB (bufLen frameB) []
malformed "key with pixels" Graphics.ReplaceRegions whole (bufLen whole) [6, 9]
check (move 0 frameB = 1) "refusals lost the child"

// A lease is drawn by its key through the session which issued it, and never read.
let leased = bufAdd (bufOf appB.Buffer).Bytes 5 4
let issuer = host.Clients.[0].Render.Value
let lend () = issuer.Leases <- (session leased).Leases
let leaseFrame, otherKey = sceneFrame (), sceneFrame ()
writeScene leaseFrame 8 6 (SceneLease 9) 5 4
writeScene otherKey 8 6 (SceneLease 8) 5 4
check (bufLen leaseFrame = baseBytes + gpuSceneHeader) "lease frame carries pixels"
refused host 0 "lease which was never issued" (fun () -> replace 0 leaseFrame)
lend ()
refused host 0 "key of another lease" (fun () -> replace 0 otherKey)
place 4 5 2 0 2 0 6 5 []
writeScene tall 8 6 (SceneLease 9) 4 5
place 5 4 3 1 3 1 8 5 []
refused host 0 "lease of another size" (fun () -> replace 0 tall)
refused host 2 "lease of another client" (fun () -> replace 2 leaseFrame)
let uploadsBefore, freezesHeld = host.SceneUploads, freezes
check (replace 0 leaseFrame = 1 && shownImage 0 = leased && refs leased = 2) "lease refused"
let wholePicture =
    [ for y in 0 .. 7 -> if y < 4 then blank else "." + upper.Substring((y - 4) * 5, 5) + "...." ]
shows wholePicture "leased pixels"
check (move 0 frameB = 1 && move 0 hidden = 1 && move 0 frameB = 1 && refs leased = 2) "leased child not placed"
// Leases are checked on every placement, visible or not.
let unlend =
    [ "closed session", (fun () -> issuer.Serving <- false), (fun () -> issuer.Serving <- true)
      "dropped lease", (fun () -> issuer.Leases <- [||]), lend
      "reissued key", (fun () -> issuer.Leases <- [| { issuer.Leases.[0] with LeaseImage = window } |]), lend
      "revoked image", (fun () -> (bufOf leased).Revoked <- true), (fun () -> (bufOf leased).Revoked <- false) ]
for frame in [frameB; hidden] do
    check (move 0 frame = 1) "current lease refused"
    for what, lose, restore in unlend do
        lose ()
        refused host 0 what (fun () -> move 0 frameB)
        refused host 0 (what + ", covered") (fun () -> move 0 hidden)
        restore ()
// The front keeps its own reference. Without the device image nothing stands in for it.
check (move 0 frameB = 1) "restored lease refused"
gpuDropLease issuer.Leases.[0]
issuer.Leases <- [||]
check (refs leased = 1) "front lost its lease image"
shows wholePicture "retired lease pixels"
let readsBefore = frozenReads
(bufOf leased).Revoked <- true
check (gpuCollectImages host >= 0 && shownImage 0 = leased && frozenReads = readsBefore) "revoked lease painted by the CPU"
shows (List.replicate 8 blank) "revoked lease drawn"
check (host.SceneUploads = uploadsBefore && freezes = freezesHeld) "lease was copied"
check (replace 0 whole = 1 && refs leased = 0) "replaced lease not released"
for sid in 0 .. 1 do check (gpuSurfDestroy host 1 sid = 1) "host slot not destroyed"
check (liveImages () = 0 && liveBackings () = 0) "host leaked a child"

// Only a nested desktop's own grant may commit or place a child.
for grant in [Grant.Window; Grant.WindowFactory; Grant.Desktop] do
    let state = { sceneState None (Some worker) with Clients = [| clientOf grant None None |] }
    openWindow state 1 0 0 0 8 6
    let ask make frame = request state 1 make (gpuSurfToken state 0) 0 frame
    check (ask Graphics.PresentRegions plain = 1) "flat regions refused"
    let held = refs whole
    if grant = Grant.Desktop then
        check (ask Graphics.ReplaceRegions whole = 1 && ask Graphics.PlaceRegions frameB = 1) "desktop grant refused"
    else
        // Not even with a child in place which the frame matches.
        let backing = bufFreeze (bufAllocTry 80)
        let child = { ChildSource = FrozenPixels (backing, 0); ChildW = 5; ChildH = 4; ChildSerial = 0; ChildImage = 0 }
        check (gpuChildPlaceable state 1 0 5 4 child) "child would be refused anyway"
        for existing in [None; Some child] do
            state.Children.[0] <- existing
            for make, frame in [Graphics.ReplaceRegions, whole; Graphics.PlaceRegions, frameB; Graphics.ReplaceRegions, 0] do
                refused state 0 (sprintf "scene through %A" grant) (fun () -> ask make frame)
        state.Children.[0] <- None
        bufFrozenRelease backing
        check (refs whole = held && refs frameB = 1) "refused grant kept the frame"
    check (gpuSurfDestroy state 1 0 = 1) "grant slot not destroyed"
check (liveImages () = 0 && liveBackings () = 0) "grants leaked a child"
printfn "PASS: committed children, clipping, placement, tokens, grants, leases, failed imports and malformed scenes"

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
for sid in 0 .. 2 do openWindow wall 1 sid (sid * 8) 0 8 10
let wallBase = 8 * 10 * 4
let opened rows i = i / 8 < rows && (i + i / 8) % 2 = 0
let guestFrame rows first =
    let app = makeApp (String.init 80 (fun i -> string (char (first + i)))) 8 36
    let frame = bufAllocTry (renderSceneBytes 8 10 8 10)
    for i in 0 .. 79 do bufWr32 frame (i * 4) (if opened rows i then 2 else 1)
    place 8 10 0 0 0 0 8 10
        [ for i in 0 .. 79 do if not (opened rows i) then struct (i % 8, i / 8, i % 8 + 1, i / 8 + 1) ]
    check (Slices.count guest.Images = rows * 4 && not (Slices.overflowed guest.Images)) "guest parts"
    writeScene frame 8 10 (ScenePixels (app.Buffer, app.Stride)) 8 10
    // From here on, only the tail of the frame has these pixels.
    bufFill app.Buffer 0 (bufCap app.Buffer) 0
    frame
let sendWall make sid frame = request wall 1 make (gpuSurfToken wall sid) 0 frame
let showAt sid frame =
    check (sendWall Graphics.ReplaceRegions sid frame = 1) "guest frame refused"
    // The guest may write to its frame again. Only the committed copy counts.
    bufFill frame (wallBase + gpuSceneHeader) (bufCap frame - wallBase - gpuSceneHeader) 0x5A
    check (wall.SceneLane.IsNone || not (gpuChildPainted wall.Children.[sid])) "new content kept the CPU painting"
// The CPU desktop with the slices over it, whichever of them drew a pixel.
let screenOf (state: GpuSurfaceState) =
    let out = Array.init (state.Width * state.Height) (fun i -> kRd32 state.Canvas (i * 4<bytes>))
    eachSlicePixel state (fun x y value -> out.[y * state.Width + x] <- value)
    out
let screen () = screenOf wall
let wanted windows =
    let out = Array.zeroCreate<int> (canvasW * canvasH)
    for x, rows, first in windows do
        for i in 0 .. 79 do out.[i / 8 * canvasW + x + i % 8] <- if opened rows i then first + i else 1
    out
// The slots with a child, and those which the CPU paints.
let masks children painted msg =
    let bits test = Seq.sum (seq { for sid in 0 .. 2 do if test wall.Children.[sid] then 1 <<< sid })
    check (bits Option.isSome = children && bits gpuChildPainted = painted) msg
let wallCounts uploads reuses msg = check (wall.SceneUploads = uploads && wall.SceneReuses = reuses) msg

// 40 + 40 + 16 parts are exactly the capacity: the GPU draws them all.
showAt 0 (guestFrame 10 1000)
showAt 1 (guestFrame 10 2000)
showAt 2 (guestFrame 4 3000)
let readsAtStart = frozenReads
gpuRepaintAll wall
check (gpuCollectImages wall = Slices.Capacity && not (Slices.overflowed wall.Images)) "full collection refused"
masks 7 0 "full collection flattened"
wallCounts 3 0 "guest uploads"
check (screen () = wanted [0, 10, 1000; 8, 10, 2000; 16, 4, 3000]) "full collection pixels"

// A moved window keeps its image: no upload, no buffer, no read of any backing.
let heldBuffers = buffers.Count
gpuSurfSet wall 2 2 24
gpuRepaintAll wall
check (gpuCollectImages wall = Slices.Capacity && buffers.Count = heldBuffers) "move made a new image"
check (frozenReads = readsAtStart) "move copied application pixels"
masks 7 0 "move flattened a valid image"
wallCounts 3 0 "move uploaded again"
check (screen () = wanted [0, 10, 1000; 8, 10, 2000; 24, 4, 3000]) "moved pixels"

// The third application is uncovered. 120 parts do not fit, so all three are
// painted from the backings which this output owns.
showAt 2 (guestFrame 10 3000)
wallCounts 4 0 "uncovered application not uploaded"
gpuRepaintAll wall
check (gpuCollectImages wall = 0 && not (Slices.overflowed wall.Images)) "overflow kept slices"
masks 7 7 "overflow did not flatten"
check (frozenReads > readsAtStart && liveImages () = 0 && liveBackings () = 3) "overflow kept an image or lost a backing"
let allThree = wanted [0, 10, 1000; 8, 10, 2000; 24, 10, 3000]
check (screen () = allThree) "flattened pixels"
let readsFlat = frozenReads
check (gpuCollectImages wall = 0 && frozenReads = readsFlat && screen () = allThree) "flattened scenes painted again"
// A placement keeps the CPU painting. The guest state still has the third layout.
let placeWall sid =
    let frame = bufAllocTry (gpuHeaderSceneBytes 8 10)
    for i in 0 .. 79 do bufWr32 frame (i * 4) (if opened 10 i then 2 else 1)
    writeScene frame 8 10 SceneHeld 8 10
    check (sendWall Graphics.PlaceRegions sid frame = 1) "placement refused"
placeWall 1
masks 7 7 "placement made an image"
wallCounts 4 1 "placement uploaded"
gpuRepaintAll wall
check (gpuCollectImages wall = 0 && screen () = allThree) "placed CPU pixels"

// A replacement resets its own slot only.
check (sendWall Graphics.PresentRegions 2 (bufAllocTry wallBase) = 1) "ordinary frame refused"
masks 3 3 "ordinary frame kept its child"
showAt 1 (guestFrame 10 2000)
masks 3 1 "new content is still painted by the CPU"
gpuRepaintAll wall
let firstTwo = wanted [0, 10, 1000; 8, 10, 2000]
check (gpuCollectImages wall = 40 && screen () = firstTwo) "mixed CPU and GPU pixels"
showAt 0 (guestFrame 10 1000)
masks 3 0 "all slots replaced"
wallCounts 6 1 "replacement uploads"
gpuRepaintAll wall
check (gpuCollectImages wall = 80 && screen () = firstTwo) "GPU pixels after replacement"

// A revoked image is repaired from its own backing at once, and that content never
// gets another image. The next content does.
let lostImage = wall.Children.[1].Value.ChildImage
(bufOf lostImage).Revoked <- true
let readsBeforeLoss = frozenReads
check (gpuCollectImages wall = 40 && frozenReads > readsBeforeLoss && refs lostImage = 0) "revoked image not repaired"
masks 3 2 "revocation flattened the wrong slots"
check (screen () = firstTwo) "revoked image pixels"
placeWall 1
masks 3 2 "placement revived a revoked image"
gpuRepaintAll wall
check (gpuCollectImages wall = 40 && screen () = firstTwo) "placed pixels after revocation"
showAt 1 (guestFrame 10 2000)
wallCounts 7 2 "revoked image not replaced"
gpuRepaintAll wall
check (gpuCollectImages wall = 80 && screen () = firstTwo) "pixels after a new upload"
masks 3 0 "new upload stayed flat"
check (liveImages () = 2 && liveBackings () = 2) "leaked guest child"

// Without an image at all the same pixels come from the CPU: no lane, a lane whose
// worker is not ready, a readback, and then a failure and a timeout, which end the lane.
let failing kind =
    let lane = Render.port ()
    lane.Kind <- kind
    lane
let starting = Render.port ()
starting.Ready <- false
for what, lane, closes in
    [ "no lane", None, false; "starting worker", Some starting, false; "readback", Some (failing Render.readback), false
      "failed worker", Some (failing Render.failed), true; "silent worker", Some (failing Render.pending), true ] do
    let state = { wall with SceneLane = lane }
    let started = clockMs
    check (request state 1 Graphics.ReplaceRegions (gpuSurfToken state 1) 0 (guestFrame 10 2000) = 1) (what + ": refused")
    check (gpuChildPainted wall.Children.[1] && liveBackings () = 2 && liveImages () = 1) (what + ": wrong child")
    check (lane.IsNone || lane.Value.Closed = closes) (what + ": wrong lane state")
    check (clockMs - started = (if lane.IsSome && lane.Value.Kind = Render.pending then 4000L else 0L)) (what + ": wrong wait")
    gpuRepaintAll wall
    check (gpuCollectImages wall = 40 && screen () = firstTwo) (what + ": wrong pixels")
for sid in 0 .. 2 do check (gpuSurfDestroy wall 1 sid = 1) "wall slot not destroyed"
check (liveImages () = 0 && liveBackings () = 0) "wall leaked a child"
printfn "PASS: slice overflow, CPU repair from frozen backings, failed workers, moves and revocation"

// A whole hosted desktop: its production flush chooses, paints, copies and submits one
// frame at a time through two spares, and hears the reply. An outer desktop receives it.
type Kind = Flat | Replace | Place
type Rig =
    { Nested: GpuSurfaceState; P: ParentSurface; Client: GpuClient; Spares: int[]; Outer: GpuSurfaceState
      Issuer: RenderSession; Delegation: RenderGuest.Delegation }
let openRig lane =
    let issuer = { Serving = true; Leases = [||] }
    let outer = { sceneState None lane with Clients = [| clientOf Grant.Desktop None (Some issuer) |] }
    openWindow outer 1 0 0 0 canvasW canvasH
    let client = { Full = false; Posted = System.Collections.Generic.Queue() }
    let pixels = pixelAlloc canvasW canvasH
    let token = gpuSurfToken outer 0
    let struct (spares, ensure, submit) = hostedOutput client token canvasW canvasH pixels
    let parent = parentSurface token pixels ensure submit
    let delegation : RenderGuest.Delegation = { Leases = [||]; Closed = false }
    let nested = { sceneState (Some parent) None with Clients = [| clientOf Grant.Window (Some delegation) None |] }
    { Nested = nested; P = parent; Client = client; Spares = spares; Outer = outer; Issuer = issuer; Delegation = delegation }
let showApp rig sid (app: App) =
    bufRetain app.Buffer
    gpuSurfShowWith rig.Nested false 0 [||] DetachChild sid app.Buffer app.Stride 0 0 0 0 kptrNull
let moveApp rig sid x =
    gpuApplyMove rig.Nested sid x 0
    gpuSurfFlushDirty rig.Nested
let posted rig = rig.Client.Posted.Count
// Serve the frame in flight and deliver the reply: result + 2, as gpuServe sends it.
let serve rig expected result msg =
    check (posted rig = 1) (msg + ": not one frame in flight")
    let kind, regions =
        match rig.Client.Posted.Dequeue() with
        | Graphics.PresentRegions r -> Flat, r
        | Graphics.ReplaceRegions r -> Replace, r
        | Graphics.PlaceRegions r -> Place, r
        | other -> failwithf "%s: posted %A" msg other
    check (kind = expected) (sprintf "%s: sent %A" msg kind)
    let frame = WireIpc.handle regions.Image
    let bytes = bufLen frame
    let make = match kind with Flat -> Graphics.PresentRegions | Replace -> Graphics.ReplaceRegions | Place -> Graphics.PlaceRegions
    let before = front rig.Outer 0
    let rc = gpuRequest rig.Outer rig.Outer.Clients.[0].Port 7 1 frame (Some (make regions))
    check (rc = result) (sprintf "%s: answered %d" msg rc)
    if rc = 0 then check (front rig.Outer 0 = before) (msg + ": refusal changed the front")
    gpuSurfFlushDirty rig.Outer
    gpuParentReply rig.Nested rig.P (nowUs ()) (rc + 2)
    check (rig.P.SceneSubmitted = 0L && (rc = 1 || rig.P.SceneAccepted = 0L)) (msg + ": wrong accepted show")
    struct (frame, bytes)
// The outer screen, from the damage of each frame alone. A visible matte is '#'.
let rowsOf rig =
    gpuCollectImages rig.Outer |> ignore
    let pixels = screenOf rig.Outer
    [ for y in 0 .. 4 ->
        System.String(Array.init canvasW (fun x ->
            match pixels.[y * canvasW + x] with
            | 0 -> '.'
            | value when value = matte -> '#'
            | value -> char value)) ]
let looks rig windows msg =
    let wanted = Array.init 5 (fun _ -> Array.create canvasW '.')
    for x, (text: string) in windows do text |> Seq.iteri (fun i c -> wanted.[i / 5].[x + i % 5] <- c)
    let rows = rowsOf rig
    check (rows = [ for row in wanted -> System.String(row) ]) (sprintf "%s: shows %A" msg rows)
let digits = "0123456789:;<=>?@[]^"
let appC = makeApp digits 5 24
let outerBase = canvasW * canvasH * 4
let placeBytes = outerBase + gpuSceneHeader
let replaceBytes = placeBytes + 5 * 4 * 4
let childBytes (struct (_, bytes)) expected msg = check (bytes = expected) (sprintf "%s: %d bytes" msg bytes)

let hosted lane =
    let gpu = Option.isSome lane
    let rig = openRig lane
    let nested, p, outer = rig.Nested, rig.P, rig.Outer
    let appRefs = [ for app in [appA; appB; appC] -> refs app.Buffer ]
    let uploads = ref 0
    let uploaded n msg =
        uploads.Value <- uploads.Value + n
        check (outer.SceneUploads = (if gpu then uploads.Value else 0)) (msg + ": wrong uploads")
        check (liveBackings () = (if outer.Children.[0].IsSome then 1 else 0)) (msg + ": wrong backings")
        check (liveImages () = (if gpu && outer.Children.[0].IsSome then 1 else 0)) (msg + ": wrong images")
    openWindow nested 1 0 0 0 5 4
    openWindow nested 1 1 8 0 5 4

    // No memory for the larger spare: a complete flat frame, and another try later.
    if posted rig > 0 then serve rig Flat 1 "empty desktop" |> ignore
    allocFails <- true
    showApp rig 0 appA
    allocFails <- false
    let struct (_, flatBytes) = serve rig Flat 1 "no memory"
    check (flatBytes = outerBase && p.SceneSid = -1 && p.SceneAccepted = 0L) "flat fallback"
    looks rig [0, lower] "no memory"
    clockMs <- clockMs + 1000L
    gpuSurfFlushDirty nested
    childBytes (serve rig Replace 1 "first content") replaceBytes "first content"
    uploaded 1 "first content"
    looks rig [0, lower] "first content"

    // A sibling's show places the same child. Further damage waits for the reply.
    showApp rig 1 appB
    showApp rig 1 appC
    moveApp rig 1 9
    check (posted rig = 1 && gpuRegionCount p.Dirty > 0) "second frame in flight"
    childBytes (serve rig Place 1 "sibling show") placeBytes "sibling show"
    gpuSurfFlushDirty nested
    childBytes (serve rig Place 1 "coalesced shows") placeBytes "coalesced shows"
    looks rig [0, lower; 9, digits] "sibling shows"
    showApp rig 1 appB
    serve rig Place 1 "sibling again" |> ignore
    uploaded 0 "sibling shows"

    // Many moves of either window alternate the two spares and touch no child pixels.
    let started = buffers.Count, copiedBytes, freezes, frozenReads, DeliveryClient.trace.Count
    let mutable frames = []
    for i in 1 .. 14 do
        let x0, x1 = (if i % 2 = 0 then i % 3 else (i - 1) % 3), 6 + (i + i % 2) % 20
        moveApp rig (if i % 2 = 0 then 0 else 1) (if i % 2 = 0 then x0 else x1)
        let sent = serve rig Place 1 "move"
        childBytes sent placeBytes "move"
        let struct (frame, _) = sent
        frames <- frame :: frames
        looks rig [gpuSurfGet nested 0 2, lower; gpuSurfGet nested 1 2, upper] "move"
    check (List.forall2 (<>) frames.Tail (List.take 13 frames) && Set.ofList frames = Set.ofArray rig.Spares) "moves did not alternate two spares"
    let count, copied, frozen, reads, events = started
    check (buffers.Count = count && copiedBytes = copied && freezes = frozen) "moves copied or allocated"
    check (not gpu || frozenReads = reads) "moves read the backing"
    check (DeliveryClient.trace.Count = events) "moves asked the application"
    uploaded 0 "moves"

    // Covered by the opaque sibling, still covered after its show, and revealed.
    moveApp rig 0 0
    serve rig Place 1 "back" |> ignore
    let child = outer.Children.[0]
    moveApp rig 1 0
    childBytes (serve rig Place 1 "cover") placeBytes "cover"
    check (outer.Inherited.[0].Length = 0 && obj.ReferenceEquals(outer.Children.[0].Value, child.Value)) "covered child not kept"
    looks rig [0, upper] "cover"
    showApp rig 1 appC
    serve rig Place 1 "show while covered" |> ignore
    looks rig [0, digits] "show while covered"
    moveApp rig 1 8
    childBytes (serve rig Place 1 "reveal") placeBytes "reveal"
    looks rig [0, lower; 8, digits] "reveal"
    check (copiedBytes = copied && DeliveryClient.trace.Count = events) "cover used the application"
    uploaded 0 "cover and reveal"

    // New content of the same size, and its placement.
    showApp rig 0 appB
    childBytes (serve rig Replace 1 "new content") replaceBytes "new content"
    uploaded 1 "new content"
    moveApp rig 0 2
    serve rig Place 1 "placed new content" |> ignore
    looks rig [2, upper; 8, digits] "placed new content"

    // The parent was configured meanwhile, so it refuses the placement. After the
    // backoff all of it goes again, from the pixels which the application left here.
    let refusedThen why recover rows =
        gpuSurfFlushDirty nested
        check (posted rig = 0) (why + ": no backoff")
        recover ()
        clockMs <- clockMs + 16L
        gpuSurfFlushDirty nested
        childBytes (serve rig Replace 1 why) replaceBytes why
        uploaded 1 why
        looks rig rows why
        check (DeliveryClient.trace.Count = events) (why + ": asked the application")
    gpuSurfSet outer 0 gpuSurfSerial 1
    moveApp rig 0 1
    serve rig Place 0 "stale placement" |> ignore
    check (gpuRegionCount p.Dirty = 1 && gpuRegionBox p.Dirty 0 = struct (0, 0, canvasW, canvasH)) "refusal did not damage everything"
    refusedThen "after a stale placement" (fun () -> p.Serial <- 1) [1, upper; 8, digits]
    showApp rig 0 appA
    freezeFails <- true
    serve rig Replace 0 "refused content" |> ignore
    freezeFails <- false
    looks rig [1, upper; 8, digits] "refused content"
    refusedThen "after refused content" ignore [1, lower; 8, digits]

    // A full lane submits nothing, and loses nothing.
    rig.Client.Full <- true
    moveApp rig 0 0
    check (posted rig = 0 && p.Blocked = EndpointWritable 1 && p.SceneSubmitted = 0L && gpuRegionCount p.Dirty > 0) "blocked frame"
    rig.Client.Full <- false
    FrameClient.notify nested.Desktop 0L FrameWire.Writable |> ignore
    gpuSurfFlushDirty nested
    serve rig Place 1 "unblocked" |> ignore
    looks rig [0, lower; 8, digits] "unblocked"

    // While a frame is in flight the slot gets another window, of the same size.
    check (gpuSurfDestroy nested 1 1 = 1) "sibling not destroyed"
    let old = gpuSurfToken nested 0
    check (gpuSurfDestroy nested 1 0 = 1) "window not destroyed"
    openWindow nested 1 0 0 0 5 4
    showApp rig 0 appC
    check (gpuSurfToken nested 0 <> old) "slot reuse repeated a token"
    serve rig Place 1 "last frame of the old window" |> ignore
    looks rig [0, lower] "last frame of the old window"
    gpuSurfFlushDirty nested
    childBytes (serve rig Replace 1 "reused slot") replaceBytes "reused slot"
    uploaded 1 "reused slot"
    looks rig [0, digits] "reused slot"

    // The desktop is empty: a flat frame detaches the child. Then another, destroyed
    // together with the outer window.
    check (gpuSurfDestroy nested 1 0 = 1) "last window not destroyed"
    childBytes (serve rig Flat 1 "empty again") outerBase "empty again"
    check outer.Children.[0].IsNone "flat frame kept the child"
    uploaded 0 "empty again"
    looks rig [] "empty again"
    openWindow nested 1 0 3 0 5 4
    if posted rig > 0 then serve rig Flat 1 "unshown window" |> ignore
    showApp rig 0 appB
    serve rig Replace 1 "last content" |> ignore
    uploaded 1 "last content"
    let last = rowsOf rig
    check (gpuSurfDestroy outer 1 0 = 1 && liveImages () = 0 && liveBackings () = 0) "outer window leaked its child"
    check (rig.Spares |> Array.forall (fun spare -> refs spare = 1)) "outer window kept a spare"
    gpuSurfDestroy nested 1 0 |> ignore
    while posted rig > 0 do rig.Client.Posted.Dequeue() |> ignore
    check ([ for app in [appA; appB; appC] -> refs app.Buffer ] = appRefs) "hosted desktop leaked an application frame"
    last, outer.SceneUploads, outer.SceneReuses

let gpuLast, gpuUploads, gpuPlaced = hosted (Some (Render.port ()))
let cpuLast, cpuUploads, cpuPlaced = hosted None
check (gpuLast = cpuLast && gpuPlaced = cpuPlaced && cpuUploads = 0) "GPU and CPU outputs differ"
printfn "PASS: hosted scenes, %d uploads and %d placements; replacement %d bytes, placement %d bytes, %d child bytes avoided"
    gpuUploads gpuPlaced replaceBytes placeBytes (gpuPlaced * (replaceBytes - placeBytes))

// A delegated lease from end to end. The application's frame is only a marker.
let testLease () =
    let rig = openRig (Some (Render.port ()))
    let image = bufAdd (bufOf (makeApp upper 5 20).Buffer).Bytes 5 4
    let marker = makeApp lower 5 20
    let page = pageAllocK ()
    RenderGuest.paint page 5 4 9
    for i in 0 .. 19 do bufWr32 marker.Buffer (i * 4) (kRd32 page (i * 4<bytes>))
    rig.Issuer.Leases <- (session image).Leases
    rig.Delegation.Leases <- [| { rig.Issuer.Leases.[0] with LeaseImage = 0 } |]
    openWindow rig.Nested 1 0 0 0 5 4
    if posted rig > 0 then serve rig Flat 1 "unshown lease" |> ignore
    let copied, frozen = copiedBytes, freezes
    showApp rig 0 marker
    childBytes (serve rig Replace 1 "lease") placeBytes "lease"
    looks rig [0, upper] "lease"
    moveApp rig 0 4
    childBytes (serve rig Place 1 "placed lease") placeBytes "placed lease"
    looks rig [4, upper] "placed lease"
    check (refs image = 2 && copiedBytes = copied && freezes = frozen && rig.Outer.SceneUploads = 0) "lease was copied"
    // The issuer drops it. The next placement is refused, and the front stays.
    gpuDropLease rig.Issuer.Leases.[0]
    rig.Issuer.Leases <- [||]
    moveApp rig 0 6
    serve rig Place 0 "retired lease" |> ignore
    looks rig [4, upper] "retired lease"
    rig.Delegation.Closed <- true
    clockMs <- clockMs + 16L
    showApp rig 0 appA
    serve rig Replace 1 "pixels after a lease" |> ignore
    looks rig [6, lower] "pixels after a lease"
    check (refs image = 0) "replaced lease leaked"
    check (gpuSurfDestroy rig.Outer 1 0 = 1 && liveImages () = 0 && liveBackings () = 0) "lease rig leaked"
testLease ()
printfn "PASS: delegated leases by key, placement, retirement and ordinary pixels afterwards"

// A resize which glides withholds CONFIGURE until its deadline or the end of the glide.
let gliding = sceneState None None
WM.map gliding.Desktop 0
gpuSurfSet gliding 0 0 1
gpuSurfSet gliding 0 1 1
gliding.Prism.Live <- 1
gliding.Prism.Moving <- 1
gliding.Prism.Motions.[0].Live <- true
// The window is on screen at 0,0. A new size queues its CONFIGURE after the hold.
let resizeTo x =
    gpuPrismHoldConfigure gliding 0 x 0
    gpuQueueConfigure gliding 0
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
gpuDeliverControl gliding 0 DeliveryWire.Reset 0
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
openWindow resized640 1 0 0 0 640 440
let committed = bufAllocTry (640 * 440 * 4)
gpuSurfShowWith resized640 false 0 [||] DetachChild 0 committed (640 * 4) 0 0 0 0 kptrNull
resized640.Prism.Live <- 1
resized640.Prism.Moving <- 1
resized640.Prism.Motions.[0].Live <- true
resized640.Prism.Motions.[0].Identity <- resized640.Prism.Identity.[0]
configSent.Clear()
// The two steps of gpuPrismPlace for a new size.
let glideTo x w h =
    gpuPrismHoldConfigure resized640 0 x 0
    gpuWindowGeometry resized640 0 0 x 0 w h |> ignore
let shownState retained held sent w h msg =
    let p = resized640.Prism
    check (p.Retained = retained && p.ConfigHeld = held && configSent.Count = sent) (msg + ": wrong masks or configures")
    check (gpuShownSize resized640 0 = struct (w, h)) (msg + ": wrong shown size")
let presentAt serial h frame =
    bufRetain frame
    gpuRegionClear dirty
    gpuRegionAdd dirty 0 0 550 h
    gpuNestedPresent resized640 1 7 (gpuParentRegions (gpuSurfToken resized640 0) frame serial dirty)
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

// Where a window is belongs to the compositor. Its client hears only of its grant and of
// being maximized. The work area is 1000x771 at 1,28, so both halves are 500 wide.
let presentApp (state: GpuSurfaceState) serial =
    let struct (w, h) = gpuBufferSize state 0
    gpuRegionClear dirty
    gpuRegionAdd dirty 0 0 w h
    gpuNestedPresent state 1 7 (gpuParentRegions (gpuSurfToken state 0) (bufAllocTry (w * h * 4)) serial dirty) = 1
let currentSerial state = gpuSurfGet state 0 gpuSurfSerial
let openApp flags x y w h =
    let state = { sceneSized 1002 800 None None with ApplicationDesktop = true }
    WM.invoke state.Desktop (SeatWire.request SeatWire.Sources 0 1) |> ignore
    WM.invoke state.Desktop (SeatWire.screen state.Width state.Height) |> ignore
    check (gpuSurfCreate state 1 x y w h = 0) "application not created"
    for field, value in [gpuSurfWindow, 1; gpuSurfFlags, flags; gpuSurfBufW, w; gpuSurfBufH, h] do
        gpuSurfSet state 0 field value
    check (WM.focus state.Desktop 0) "application not focused"
    check (presentApp state 0) "first application frame refused"
    state
// Give the client everything that a new grant would take away. Returns its parked frame.
let engage (state: GpuSurfaceState) =
    let parked = bufAllocTry 4
    gpuSurfSet state 0 9 parked
    state.FenceMask <- 1
    state.Candidate <- 0
    let struct (relative, granted) =
        RelativePointer.create 1
        |> RelativePointer.announce 0 RelativePointer.RelativeXY 1
        |> RelativePointer.acquire 0L 0L true 1 0 0 (currentSerial state)
    check (granted = 1) "pointer not captured"
    state.Relative <- relative
    parked
let clientView (state: GpuSurfaceState) =
    let parked = gpuSurfGet state 0 9
    let p = state.Prism
    (DeliveryClient.trace.Count, currentSerial state, state.NextSerial, gpuBufferSize state 0),
    (gpuSurfGet state 0 gpuSurfAwaitFrame, gpuSurfGet state 0 1, parked, (if parked = 0 then 0 else refs parked), state.FenceMask),
    (state.Candidate, state.Relative, gpuConfigPending state 0, p.ConfigHeld, p.ConfigDue.[0])
// The box which the real draw program copies from the client's frame.
let copied (state: GpuSurfaceState) =
    let read op = WM.invoke state.Desktop (DrawWire.request op 0 0)
    Server.paint state.Desktop 0 0 0 0 state.Width state.Height |> ignore
    let mutable box = (0, 0, 0, 0)
    let mutable command = read DrawWire.Next
    while command <> 0L do
        if DrawWire.opcode command = DrawWire.Copy then
            let origin = read DrawWire.Origin
            let corner = read DrawWire.End
            box <- (int origin, DrawWire.high origin, int corner, DrawWire.high corner)
        command <- read DrawWire.Next
    box
let quietly what state box action =
    let before = clientView state
    action ()
    check (clientView state = before) (what + ": the client noticed")
    check (copied state = box) (sprintf "%s: shown at %A" what (copied state))
    let x, y, _, _ = box
    check (gpuContentPoint state 0 (x + 7) (y + 9) = struct (7, 9)) (what + ": pointer missed the window")
// Exactly one CONFIGURE, which describes the current grant and can be answered.
let informed what state maximized action =
    let first = DeliveryClient.trace.Count
    action ()
    check (DeliveryClient.trace.Count = first + 1) (what + ": not exactly one command")
    let last = DeliveryClient.trace.[first]
    let struct (w, h) = gpuBufferSize state 0
    let states = COMP_ST_FOCUSED ||| (if maximized then COMP_ST_MAXIMIZED else 0)
    check (last.Event = DeliveryWire.Configure && last.W = w && last.H = h && last.States = states &&
           last.Serial = currentSerial state) (sprintf "%s: wrong command %A" what last)
    check (presentApp state last.Serial) (what + ": answer refused")
let pointTo (state: GpuSurfaceState) x y =
    let seat op value = WM.invoke state.Desktop (SeatWire.request op 0 value)
    let now = seat SeatWire.Apply 0
    seat SeatWire.RelativeX (x - int now) |> ignore
    seat SeatWire.RelativeY (y - DrawWire.high now) |> ignore
    seat SeatWire.Apply 0 |> ignore
// The steps of gpuPointerApply for a title drag.
let dragTo (state: GpuSurfaceState) x y =
    pointTo state x y
    let struct (left, top, w, h) = gpuWindowLimits state 0
    let struct (x, y, _, _) = Server.drag state.Desktop left top w h
    gpuWindowMoveLocked state 0 x y

let resizable = COMP_F_DECORATED ||| COMP_F_RESIZABLE
let leftHalf, rightHalf = (1, 28, 501, 799), (501, 28, 1001, 799)

let testSnaps () =
    let app = openApp resizable 100 100 500 400
    informed "first snap" app true (fun () -> gpuSnap app 0 Server.Left)
    let parked = engage app
    for _ in 1 .. 2 do
        quietly "left to right" app rightHalf (fun () -> gpuSnap app 0 Server.Right)
        quietly "right to left" app leftHalf (fun () -> gpuSnap app 0 Server.Left)
    check (gpuSurfGet app 0 gpuSurfFull = 2) "snapped window is not maximized"
    // Fullscreen and maximized are the same to a client which keeps its size.
    for mode in [1; 2] do
        quietly "between maximized modes" app leftHalf (fun () ->
            check (not (gpuWindowGeometry app 0 mode 1 28 500 771)) "maximized mode reported a change")
    // A new size takes all of it away, and the old serial with it.
    let stale = currentSerial app
    informed "new size" app true (fun () ->
        gpuSnap app 0 Server.Top
        check (currentSerial app > stale && gpuSurfGet app 0 gpuSurfAwaitFrame = 1) "new size kept its serial"
        check (refs parked = 0 && gpuSurfGet app 0 9 = 0 && app.FenceMask = 0) "new size kept the parked frame"
        check (app.Candidate = -1 && not (RelativePointer.active app.Relative)) "new size kept the input state"
        check (not (presentApp app stale)) "stale frame accepted")

    // The client presents under one serial wherever its window goes.
    let steady = openApp resizable 100 28 500 771
    engage steady |> ignore
    // Clients discard a CONFIGURE whose serial is not newer. Input goes on as before.
    let toggle what maximized side =
        let old = currentSerial steady
        informed what steady maximized (fun () ->
            gpuSnap steady 0 side
            check (currentSerial steady > old) (what + ": serial is not newer")
            check (steady.Candidate = 0 && RelativePointer.owns 1 0 (currentSerial steady) steady.Relative)
                (what + ": input state lost"))
    toggle "maximized at the same size" true Server.Left
    let kept = currentSerial steady
    for side in [Server.Right; Server.Left; Server.Right] do
        gpuSnap steady 0 side
        check (presentApp steady kept) "frame refused after a move"
    toggle "restored at the same size" false Server.Restore
    check (copied steady = (100, 28, 600, 799)) "restored elsewhere"

let testProjection () =
    // A nested desktop keeps its 500x400 grant in every viewport.
    let guest = openApp COMP_F_DECORATED 100 100 500 400
    engage guest |> ignore
    quietly "smaller viewport" guest (50, 60, 350, 260) (fun () -> gpuPrismPlace guest 0 50 60 300 200)
    informed "projection maximized" guest true (fun () -> gpuSnap guest 0 Server.Left)
    engage guest |> ignore
    quietly "projection to the right" guest (501, 28, 1001, 428) (fun () -> gpuSnap guest 0 Server.Right)
    quietly "projection to the left" guest (1, 28, 501, 428) (fun () -> gpuSnap guest 0 Server.Left)
    quietly "wider viewport" guest (1, 28, 501, 413) (fun () -> gpuSnap guest 0 Server.Top)
    check (gpuBufferSize guest 0 = struct (500, 400) && currentSerial guest = 0) "projection lost its grant"
    check (presentApp guest 0) "projection frame refused"

let testMoves () =
    let app = openApp resizable 100 100 500 400
    let p = app.Prism
    engage app |> ignore
    quietly "client move" app (120, 110, 620, 510) (fun () -> gpuWindowMoveLocked app 0 120 110)
    pointTo app 180 100
    gpuBeginDrag app 0 0u
    quietly "title drag" app (220, 170, 720, 570) (fun () -> dragTo app 280 160)
    app.DragSid <- -1

    // A resize which glides holds its CONFIGURE. Later moves neither send, drop nor
    // postpone it. The old frame stays on screen meanwhile, at its own size.
    p.Live <- 1
    p.Moving <- 1
    p.Motions.[0].Live <- true
    p.Motions.[0].Identity <- p.Identity.[0]
    p.ShownX.[0] <- 220
    p.ShownY.[0] <- 170
    let before = DeliveryClient.trace.Count
    gpuPrismPlace app 0 300 100 600 500
    check (p.ConfigHeld = 1 && gpuConfigPending app 0 && DeliveryClient.trace.Count = before) "resize not held"
    engage app |> ignore
    clockMs <- clockMs + 50L
    let resting = (220, 170, 720, 570)
    quietly "retarget" app resting (fun () -> gpuPrismPlace app 0 200 150 600 500)
    quietly "move while gliding" app resting (fun () -> gpuWindowMoveLocked app 0 250 160)
    quietly "before the deadline" app resting (fun () -> gpuPrismConfigure app)
    // The drag shows the window where the pointer puts it, and ends the motion.
    pointTo app 300 150
    quietly "drag begins" app resting (fun () -> gpuBeginDrag app 0 0u)
    p.Moving <- 0
    quietly "drag while held" app (300, 190, 800, 590) (fun () ->
        dragTo app 350 180
        gpuPrismConfigure app)
    clockMs <- clockMs + 100L
    informed "held resize" app false (fun () -> gpuPrismConfigure app)
    check (p.ConfigHeld = 0 && gpuBufferSize app 0 = struct (600, 500)) "held resize lost its size"
    check (copied app = (300, 190, 900, 690)) "new frame not shown at the dragged position"

testSnaps ()
testProjection ()
testMoves ()
printfn "PASS: silent placement, snaps, projections, title drags, retargets and informed changes"
FS
} > "$testfile"
dotnet fsi --define:RBO_HOST --exec "$testfile"
