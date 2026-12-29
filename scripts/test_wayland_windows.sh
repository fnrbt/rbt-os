#!/usr/bin/env bash
# Run the kernel mailbox over host memory. Exercise the real routing, pixel
# copy, lifetime and notification code without needing nested virtualization.
set -eu
cd "$(dirname "$0")/.."
f=$(mktemp --suffix=.fsx)
trap 'rm -f "$f"' EXIT
{
printf '#load "%s"\n' "$PWD/lib/wayland/wire.fs" "$PWD/lib/wayland/wayland.fs" \
    "$PWD/services/virtualization/hv_vsock.fs" "$PWD/services/virtualization/hv_wayland.fs"
cat <<'FS'
open System
open System.Collections.Generic
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type procidentity
type KPtr = int
let kptrNull = 0
let kIsNull p = p = 0
// The cursor never goes back, so this holds every pixel buffer (4 MB each)
// that all the cases below ever allocate.
let memory = Array.zeroCreate<byte> (160 * 1024 * 1024)
let live = Dictionary<int,int>()
let mutable cursor = 4096
// Runs where the publisher holds no lock, between select and publish.
let mutable onAlloc : unit -> unit = ignore
let pageAllocContiguousK count =
    onAlloc ()
    let p = cursor
    if p + 4096 * count > memory.Length then failwith "fixture heap exhausted"
    cursor <- cursor + 4096 * count
    live.Add(p,count)
    p
let pageAllocK () = pageAllocContiguousK 1
let pageFreeContiguousK p (count:int<pages>) =
    if live.[p] <> int count || not (live.Remove p) then failwith "page ownership"
let pageFreeK p = pageFreeContiguousK p 1<pages>
let kAdd p (o:int<bytes>) = p + int o
let kZero p (n:int<bytes>) = Array.Clear(memory,p,int n)
let kRd8 p o = int memory.[kAdd p o]
let kWr8 p o (v:int) = memory.[kAdd p o] <- byte v
let kRd32 p o = BitConverter.ToInt32(memory,kAdd p o)
let kWr32 p o (v:int) = BitConverter.GetBytes(v).CopyTo(memory,kAdd p o)
let kRd64 p o = BitConverter.ToInt64(memory,kAdd p o)
let kWr64 p o (v:int64) = BitConverter.GetBytes(v).CopyTo(memory,kAdd p o)
let kRdPtr p o = int (kRd64 p o)
let kWrPtr p o (v:int) = kWr64 p o (int64 v)
let kCopy dst src (n:int<bytes>) = Array.Copy(memory,src,memory,dst,int n)
let kFill32 p n color = for i in 0..n-1 do kWr32 p (i*4<bytes>) color
let kvaOfPaddr (p:int64) = int p
let paddrOf (p:int64) = p
let paddrOfKva (p:int) = int64 p
let bufSpan _ off = 4096 - off % 4096
let bufAtPtr buf off _ = buf + off
let rings = Dictionary<int,Queue<int>>()
let slots = Dictionary<int,int>()
let mutable serial = 0
let ringCreate (n:int) =
    serial <- serial+1
    rings.Add(serial,Queue<int>(n))
    slots.Add(serial,n)
    serial
let ringFree i = if not (rings.Remove i) then failwith "ring ownership"
// Like the kernel's rings, one slot always stays empty.
let ringTryWriteWake i value =
    if rings.[i].Count = slots.[i]-1 then 0
    else
        rings.[i].Enqueue value
        1
let ringTryRead i = if rings.[i].Count = 0 then -1 else rings.[i].Dequeue()
let putcLineAcquire () = ()
let putcLineRelease () = ()
let putS (_:string) = ()
let putd (_:int) = ()
let nl () = ()
// Types only: the extracted service record also names the two RPC services,
// which no Wayland path touches.
module LinuxCompartments =
    type Store = | Store
    type PortalSession = | PortalSession
    type SystemLinuxSession = | SystemLinuxSession
let rtMaxPids = 16
let epochs = Array.zeroCreate<int64> 32
let rtWatchSet i = i
let rtWatchGeneration i = epochs.[i]
let rtWatchChanged i = epochs.[i] <- epochs.[i]+1L
let mutable locked = false
let spinLockK _ = if locked then failwith "recursive lock" else locked <- true
let spinUnlockK _ = if not locked then failwith "unbalanced lock" else locked <- false
let rtProcRetired (worker:int64<procidentity>) = worker <> 9L<procidentity>
type Event = WatchChanged of int * int64 | Choose of Event * Event
let NOT_READY = -1
let syncUntil ev _ = match ev with WatchChanged (i,e) when epochs.[i] <> e -> 1 | _ -> NOT_READY
FS
sed -n '/^type HvVsockSpec =/,/^$/p; /^let private bridgeRetired /,/^$/p; /^let private wlBridgeMagic /,/^type HvFsSpec =/{ /^type HvFsSpec =/!p; }; /^type private HvVsockStreamOut =/,/^let private hvVsockCreateService /{ /^let private hvVsockCreateService /!p; }; /^let private hvVsockEnsureWaylandStream /,/^let private hvVsockResetService /{ /^let private hvVsockResetService /!p; }' services/virtualization/hv_vmm.fs
cat <<'FS'
let strByteLen (s:string) = Text.Encoding.UTF8.GetByteCount s * 1<bytes>
let strCopyBytes (s:string) dst (n:int<bytes>) =
    Array.Copy(Text.Encoding.UTF8.GetBytes s,0,memory,dst,int n)
    n
FS
sed -n '/^let VM_VIRTIO = /p' services/virtualization/hv_dev.fs
sed -n '/^let VIO_SLOT = /,/^let VIO_CFG = /p; /^let VIO_UPRING = /p; /^let VIRTIO_MMIO_BASE = /,/^let hvVsockIrq = /p; /^let vmPutStrAtRaw /,/^$/p; /^let vioSlot /p; /^let vioAdd /,/^$/p; /^let vioAddVsock /,/^$/p; /^let vioCmdline /,/^$/p' services/virtualization/hv_virtio.fs
cat <<'FS'
let check cond name = if not cond then failwith name
// An appliance has no console in slot 0. Linux must still be told about the
// block device and vsock, each at its own slot's address and IRQ.
let sparseCmdline () =
    let vm = pageAllocContiguousK 4
    let cmdline = kAdd vm (3 * 4096<bytes>)
    vioAdd vm 1 2 6 1 (1L <<< 9) 1 2
    vioAddVsock vm hvVsockSlot hvVsockIrq 3UL 3 4
    let n = vioCmdline vm cmdline
    check (Text.Encoding.ASCII.GetString(memory,cmdline,n) =
            " virtio_mmio.device=4K@0xd0001000:6 virtio_mmio.device=4K@0xd0008000:14") "sparse virtio command line"
    pageFreeContiguousK vm 4<pages>
sparseCmdline ()
let attach label accent system =
    let root = hvWaylandBridgeCreate ()
    hvWaylandBridgePublish root
    wlBind { GuestCid=3UL; ListenPorts=[|5000u|]; CompartmentId=label
             Marking={Label=label; AccentRgb=accent; ForceSsd=true}
             SystemLinuxBridge=(if system then 1 else 0); WaylandBridge=root; Presentation="" }
    root
let frame root sid surf pixel =
    hvWaylandBridgePublishFrame root "" sid
        { SurfaceId=surf; Generation=1L; Width=1; Height=1; Stride=4; Offset=0; AppId="untrusted"
          Title="[SYSTEM LINUX] spoof"; Format=WaylandWire.WL_SHM_FORMAT_XRGB8888
          Pixels=[|pixel;0uy;0uy;0uy|] }
let pop label accent =
    let id,w,h,title,mark,color = hvWaylandBridgeTryPopOpen () |> Option.get
    check (w=1 && h=1 && mark=label && color=accent && title<>mark) "host identity"
    id
let sys = attach "SYSTEM LINUX" 1u true
let dev = attach "DEV" 2u false
let tmp = attach "DISPOSABLE" 3u false
let wake = ringCreate 4
frame sys 0 7u 1uy
hvWaylandBridgeWatch wake
check (rings.[wake].Count = 1) "late subscriber"
let a = pop "SYSTEM LINUX" 1u
frame dev 0 7u 2uy
let b = pop "DEV" 2u
frame tmp 0 7u 3uy
let c = pop "DISPOSABLE" 3u
frame dev 1 7u 4uy
let d = pop "DEV" 2u
frame dev 1 8u 5uy
let e = pop "DEV" 2u
check (hvWaylandBridgeWindow () = a) "system close must not target other VMs"
let dst = pageAllocK ()
let copy id value =
    let n = hvWaylandBridgeBlitToBuf id -1L dst 1 1
    check (n>0L && kRd8 dst 0<bytes> = value) "cross-window pixels"
    n
let old = copy b 2
frame dev 1 8u 6uy
check (hvWaylandBridgeBlitToBuf b old dst 1 1 = old) "unrelated commit"
for id,p in [a,1;c,3;d,4;e,6] do copy id p |> ignore
let take root = wlTakeInput root (rings.[hvWaylandBridgeInputRing root].Dequeue())
for i in 1..130 do
    hvWaylandBridgePushInput b i
    hvWaylandBridgePushInput e (i+1)
    check (take dev = struct(0,7u,1L,i) && take dev = struct(1,8u,1L,i+1)) "ticket wrap or focus diversion"
hvWaylandBridgePushInput d 9
wlRetireMissing dev 1 None
frame dev 1 7u 7uy
let fresh = pop "DEV" 2u
check (fresh <> d && take dev = struct(-1,0u,0L,0)) "stale input reached a reused object"
let closed id = let struct(epoch,_,_) = hvWaylandBridgeState id in epoch < 0L
check (closed d && closed e && not (closed b)) "stream reset scope"
hvWaylandBridgeDestroy dev
check (closed fresh && closed b && not (closed a || closed c)) "middle VM teardown"
hvWaylandBridgePushInput fresh 12
check (rings.[hvWaylandBridgeInputRing tmp].Count = 0) "wrong VM after teardown"
hvWaylandBridgeWaitClose a 0
check (closed a && not (closed c)) "close timeout scope"
hvWaylandBridgeDestroy sys
hvWaylandBridgeDestroy tmp

// ---- one dedicated window ----
// From here on a guest speaks RWL1/Wayland to the real per-stream servers, and
// input comes back out of the real vsock mux.
let u32 (v:uint32) = BitConverter.GetBytes v
let text (s:string) =
    let b = Array.append (WaylandWire.utf8Encode s) [|0uy|]
    Array.concat [ u32 (uint32 b.Length); b; Array.zeroCreate<byte> ((4 - b.Length % 4) % 4) ]
let request (id:uint32) (op:uint16) (args:byte[] list) =
    let body = Array.concat args
    Array.concat [ u32 id; u32 ((uint32 (8 + body.Length) <<< 16) ||| uint32 op); body ]
let wire (requests:byte[] list) = HvVsock.encodeRwl1Wire (Array.concat requests) |> Option.get
let bind name iface version id =
    request 2u WaylandWire.WL_REGISTRY_OP_BIND [ u32 name; text iface; u32 version; u32 id ]
let hello =
    wire [ request 1u WaylandWire.WL_DISPLAY_OP_GET_REGISTRY [ u32 2u ]
           bind WaylandWire.GLOBAL_COMPOSITOR "wl_compositor" WaylandWire.VER_COMPOSITOR 3u
           bind WaylandWire.GLOBAL_SHM "wl_shm" WaylandWire.VER_SHM 4u
           bind WaylandWire.GLOBAL_XDG_WM_BASE "xdg_wm_base" WaylandWire.VER_XDG_WM_BASE 5u
           bind WaylandWire.GLOBAL_SEAT "wl_seat" WaylandWire.VER_SEAT 6u
           request 6u WaylandWire.WL_SEAT_OP_GET_POINTER [ u32 7u ]
           request 6u WaylandWire.WL_SEAT_OP_GET_KEYBOARD [ u32 8u ]
           bind WaylandWire.GLOBAL_VIEWPORTER "wp_viewporter" WaylandWire.VER_VIEWPORTER 9u ]
let packet port op : HvVsock.VsockHdr =
    { SrcCid=3UL; DstCid=HvVsock.VSOCK_CID_HOST; SrcPort=port; DstPort=HvVsock.VSOCK_PORT_WAYLAND
      Len=0u; Type=uint16 HvVsock.VIRTIO_VSOCK_TYPE_STREAM; Op=uint16 op; Flags=0u
      BufAlloc=1048576u; FwdCnt=0u }

type private Guest = { Root: int; Mux: HvVsock.VsockMux; Svc: HvVsockService }
let private guest root presentation : Guest =
    let marking : HvVsock.Rwl1Marking = { Label="APP"; AccentRgb=4u; ForceSsd=true }
    hvWaylandBridgePublish root
    wlBind { GuestCid=3UL; ListenPorts=[|HvVsock.VSOCK_PORT_WAYLAND|]; CompartmentId="app"; Marking=marking
             SystemLinuxBridge=0; WaylandBridge=root; Presentation=presentation }
    let mux = HvVsock.createMux 3UL
    HvVsock.listenPort mux HvVsock.VSOCK_PORT_WAYLAND |> ignore
    { Root=root; Mux=mux
      Svc = { Store=LinuxCompartments.Store; WlMarking=marking; Presentation=presentation
              Waylands=Array.create HvVsock.maxStreams None; WaylandBridge=root
              PortalDec=HvVsock.createRct1Decoder 65536; Portal=LinuxCompartments.PortalSession
              SystemLinuxDec=HvVsock.createRct1Decoder 65536; SystemLinux=LinuxCompartments.SystemLinuxSession
              Bridge=0
              OutBufs=Array.init HvVsock.maxStreams (fun _ -> { Buf=[||]; Off=0; Len=0 })
              ActiveWlStream = -1; ActiveWlSurf=0u; ActiveWlGeneration=0L; WlKbdFocusedSurf=0u
              LastPortalStream = -1; LastSystemLinuxStream = -1; SystemLinuxStream = -1
              BridgeInFlightSeq=0; BridgeInFlightStream = -1
              WlPointerX=0; WlPointerY=0; WlEntered=false; WlSerial=1u; WlTimeMs=1u } }
let private feed (g:Guest) sid (bytes:byte[]) =
    check (hvVsockFeedWayland g.Mux g.Svc sid bytes bytes.Length) "guest protocol rejected"
// Every event sent to the guest: vsock port, object, opcode, arguments.
let private events (g:Guest) =
    let out = ResizeArray<uint32 * uint32 * uint16 * byte[]>()
    while HvVsock.txQueueCount g.Mux > 0 do
        let p = (HvVsock.nextTxPacket g.Mux).Value
        let mutable at = 0
        while at < p.Payload.Length do
            let body = at + HvVsock.RWL1_HEADER_SIZE
            let size = int (WaylandWire.readU32Le p.Payload (at + 8))
            let struct (id,_,op) = WaylandWire.readHeader p.Payload body
            out.Add((p.Hdr.DstPort, id, op, Array.sub p.Payload (body + 8) (size - 8)))
            at <- body + size
    out
let private connect (g:Guest) port =
    let sid = HvVsock.handleGuestPacket g.Mux (packet port HvVsock.OP_REQUEST) [||] 0
    check (sid >= 0) "guest connection"
    feed g sid hello
    events g |> ignore
    sid
// IDs: surface, xdg_surface, toplevel, pool, buffer. The center pixel is 99.
let private show (g:Guest) sid (id:uint32) appId title w h (pixel:byte) =
    let bytes = w * h * 4
    let pixels = Array.create bytes pixel
    Array.fill pixels ((h / 2 * w + w / 2) * 4) 4 99uy
    feed g sid (HvVsock.encodeRwl1ShmCreate (id + 3u) (uint32 bytes) |> Option.get)
    for at in 0 .. 200000 .. bytes - 1 do
        feed g sid (HvVsock.encodeRwl1ShmData (id + 3u) (uint32 at) (Array.sub pixels at (min 200000 (bytes - at))) |> Option.get)
    feed g sid (wire [
        request 3u WaylandWire.WL_COMPOSITOR_OP_CREATE_SURFACE [ u32 id ]
        request 5u WaylandWire.XDG_WM_BASE_OP_GET_XDG_SURFACE [ u32 (id + 1u); u32 id ]
        request (id + 1u) WaylandWire.XDG_SURFACE_OP_GET_TOPLEVEL [ u32 (id + 2u) ]
        request (id + 2u) WaylandWire.XDG_TOPLEVEL_OP_SET_APP_ID [ text appId ]
        request (id + 2u) WaylandWire.XDG_TOPLEVEL_OP_SET_TITLE [ text title ]
        request 4u WaylandWire.WL_SHM_OP_CREATE_POOL [ u32 (id + 3u); u32 (uint32 bytes) ]
        request (id + 3u) WaylandWire.WL_SHM_POOL_OP_CREATE_BUFFER
            [ u32 (id + 4u); u32 0u; u32 (uint32 w); u32 (uint32 h); u32 (uint32 (w * 4)); u32 WaylandWire.WL_SHM_FORMAT_XRGB8888 ]
        request id WaylandWire.WL_SURFACE_OP_ATTACH [ u32 (id + 4u); u32 0u; u32 0u ]
        request id WaylandWire.WL_SURFACE_OP_COMMIT [] ])
let private recommit (g:Guest) sid (id:uint32) =
    feed g sid (wire [ request id WaylandWire.WL_SURFACE_OP_ATTACH [ u32 (id + 4u); u32 0u; u32 0u ]
                       request id WaylandWire.WL_SURFACE_OP_COMMIT [] ])
let destroyed (id:uint32) =
    [ request (id + 2u) WaylandWire.XDG_TOPLEVEL_OP_DESTROY []
      request (id + 1u) WaylandWire.XDG_SURFACE_OP_DESTROY []
      request id WaylandWire.WL_SURFACE_OP_DESTROY [] ]
let private destroy (g:Guest) sid (id:uint32) = feed g sid (wire (destroyed id))
let private deliver (g:Guest) =
    let input = rings.[hvWaylandBridgeInputRing g.Root]
    while input.Count > 0 do hvVsockPumpWaylandInput g.Mux g.Svc (input.Dequeue())
    events g
let private stops (g:Guest) = rings.[hvWaylandBridgeStopRing g.Root].Count
let quiet () = Option.isNone (hvWaylandBridgeTryPopOpen ())
let openId () =
    let id,_,_,_,_,_ = hvWaylandBridgeTryPopOpen () |> Option.get
    id
let appId = "waydroid.org.example.game"
let private dedicated () = guest (hvWaylandBridgeCreateDedicated ()) appId
let argument (args:byte[]) i = int (WaylandWire.readU32Le args (i * 4))
let closeWord = 0x06000000

let private one = dedicated ()
let hwc = connect one 1000u
let other = connect one 1001u
rings.[wake].Clear()
let pages = live.Count
let framesBefore = epochs.[wlFrames]
let windowsBefore = epochs.[wlWindows]
let private untouched what =
    check (live.Count = pages && rings.[wake].Count = 0 && quiet () && stops one = 0 &&
           epochs.[wlFrames] = framesBefore && epochs.[wlWindows] = windowsBefore) what
// The hardware composer probes its scale with a 1x1 buffer in a viewport.
show one hwc 100u "Waydroid" "calibration" 1 1 1uy
feed one hwc (wire [ request 9u WaylandWire.WP_VIEWPORTER_OP_GET_VIEWPORT [ u32 105u; u32 100u ]
                     request 105u WaylandWire.WP_VIEWPORT_OP_SET_DESTINATION [ u32 64u; u32 64u ]
                     request 100u WaylandWire.WL_SURFACE_OP_COMMIT [] ])
check (events one |> Seq.exists (fun (port,id,op,_) -> port = 1000u && id = 104u && op = WaylandWire.WL_BUFFER_EV_RELEASE))
      "calibration lost its protocol events"
show one other 100u "" "no app id" 1 1 1uy
show one other 110u (appId.ToUpperInvariant()) "case" 1 1 1uy
show one other 120u (appId + ".helper") "prefix" 1 1 1uy
untouched "an unmatched surface was presented"
destroy one hwc 100u
hvVsockResetWaylandStream one.Svc other
untouched "calibration or another stream stopped the launch"

show one hwc 140u appId "Any title" 400 640 7uy
let shown =
    let id,w,h,title,label,color = hvWaylandBridgeTryPopOpen () |> Option.get
    check (w = 400 && h = 640 && title = "Any title" && label = "APP" && color = 4u) "selected window"
    id
let screen = pageAllocContiguousK 250
check (hvWaylandBridgeBlitToBuf shown -1L screen 400 640 > 0L && kRd8 screen 0<bytes> = 7 &&
       kRd8 screen ((320 * 400 + 200) * 4<bytes>) = 99) "selected pixels"
// The same app ID on another connection, even with the same object ID, and on
// the selected connection itself.
let hostile = connect one 1002u
let selectedPages = live.Count
rings.[wake].Clear()
show one hostile 140u appId "Any title" 400 640 8uy
show one hwc 160u appId "Any title" 400 640 8uy
check (live.Count = selectedPages && quiet () && rings.[wake].Count = 0) "a second window was admitted"
check (hvWaylandBridgeBlitToBuf shown -1L screen 400 640 > 0L && kRd8 screen 0<bytes> = 7) "pixels were replaced"

events one |> ignore
hvWaylandBridgePushInput (shown + 1000L) 0x0101001E
hvWaylandBridgePushInput (shown + 1000L) closeWord
check (rings.[hvWaylandBridgeInputRing one.Root].Count = 0 && stops one = 0) "a stale generation was accepted"
hvWaylandBridgePushInput shown (0x02000000 ||| (320 <<< 12) ||| 200)
hvWaylandBridgePushInput shown (0x03000000 ||| (1 <<< 16) ||| 272)
hvWaylandBridgePushInput shown (0x01000000 ||| (1 <<< 16) ||| 30)
let sent = deliver one
let got id op test = sent |> Seq.exists (fun (_,obj,code,args) -> obj = id && code = op && test (argument args))
check (sent |> Seq.forall (fun (port,_,_,_) -> port = 1000u)) "input reached another connection"
check (got 7u WaylandWire.WL_POINTER_EV_ENTER (fun a -> a 1 = 140 && a 2 = 200 * 256 && a 3 = 320 * 256)) "pointer enter"
check (got 7u WaylandWire.WL_POINTER_EV_MOTION (fun a -> a 1 = 200 * 256 && a 2 = 320 * 256)) "pointer center"
check (got 7u WaylandWire.WL_POINTER_EV_BUTTON (fun a -> a 2 = 272 && a 3 = 1)) "pointer button"
check (got 8u WaylandWire.WL_KEYBOARD_EV_ENTER (fun a -> a 1 = 140)) "keyboard focus"
check (got 8u WaylandWire.WL_KEYBOARD_EV_KEY (fun a -> a 2 = 30 && a 3 = 1)) "key"

destroy one hwc 160u
hvVsockResetWaylandStream one.Svc hostile
check (stops one = 0 && not (closed shown)) "an unselected surface stopped the launch"
events one |> ignore
for i in 1..70 do hvWaylandBridgePushInput shown (0x01000000 ||| (1 <<< 16) ||| 30)
check (rings.[hvWaylandBridgeInputRing one.Root].Count = 63) "input queue is not full"
hvWaylandBridgePushInput shown closeWord
hvWaylandBridgePushInput shown closeWord
check (stops one = 1 && closed shown) "close needs room in the input queue"
check ((deliver one).Count = 0) "input was delivered after the close"
hvWaylandBridgePushInput shown 0x0101001E
check (rings.[hvWaylandBridgeInputRing one.Root].Count = 0) "input was accepted after the close"
check (hvWaylandBridgeTakeStop one.Root && not (hvWaylandBridgeTakeStop one.Root)) "stop request"
let stoppedPages = live.Count
rings.[wake].Clear()
recommit one hwc 140u
show one hwc 180u appId "again" 400 640 8uy
let late = connect one 1003u
show one late 140u appId "again" 400 640 8uy
destroy one hwc 140u
check (quiet () && rings.[wake].Count = 0 && live.Count < stoppedPages && stops one = 0) "a stopped launch reopened"
hvWaylandBridgeDestroy one.Root

// Losing the selected stream or surface, or failing to open its desktop
// window, stops the launch exactly once and for good.
let private ends name (lose: Guest -> int -> int64 -> unit) =
    let g = dedicated ()
    let sid = connect g 1000u
    show g sid 140u appId name 400 640 7uy
    let id = openId ()
    check (stops g = 0 && not (closed id)) (name + ": not shown")
    lose g sid id
    check (stops g = 1 && closed id) (name + ": no stop request")
    let next = connect g 1001u
    show g next 140u appId name 400 640 8uy
    hvVsockResetWaylandStream g.Svc next
    check (quiet () && stops g = 1) (name + ": reopened")
    hvWaylandBridgeDestroy g.Root
ends "disconnect" (fun g sid _ -> hvVsockResetWaylandStream g.Svc sid)
ends "destroyed" (fun g sid _ -> destroy g sid 140u)
ends "unmapped" (fun g sid _ ->
    feed g sid (wire [ request 140u WaylandWire.WL_SURFACE_OP_ATTACH [ u32 0u; u32 0u; u32 0u ]
                       request 140u WaylandWire.WL_SURFACE_OP_COMMIT [] ]))
ends "protocol error" (fun g sid _ ->
    let bad = wire [ request 140u 99us [] ]
    check (not (hvVsockFeedWayland g.Mux g.Svc sid bad bad.Length)) "protocol error accepted")
ends "open failure" (fun _ _ id -> hvWaylandBridgeOpenFailed id)
ends "close timeout" (fun _ _ id -> hvWaylandBridgeWaitClose id 0)
ends "close during copy" (fun g sid id ->
    let before = live.Count
    onAlloc <- fun () ->
        onAlloc <- ignore
        hvWaylandBridgePushInput id closeWord
    recommit g sid 140u
    check (closed id && live.Count = before && quiet ()) "a copied frame revived the window")

// Lost before the desktop ever took it: nothing is left to open.
let private early = dedicated ()
let earlyStream = connect early 1000u
show early earlyStream 140u appId "early" 1 1 7uy
hvVsockResetWaylandStream early.Svc earlyStream
check (quiet () && stops early = 1) "a lost window stayed pending"
hvWaylandBridgeDestroy early.Root

// Without the option every toplevel opens, and nothing here stops the VM.
let private generic = guest (hvWaylandBridgeCreate ()) ""
let g0 = connect generic 1000u
let g1 = connect generic 1001u
let ringsBefore = rings.Count
show generic g0 100u "Waydroid" "first" 1 1 7uy
let first = openId ()
show generic g1 100u "" "second" 1 1 8uy
let second = openId ()
check (first <> second && hvWaylandBridgeStopRing generic.Root = 0 && not (hvWaylandBridgeTakeStop generic.Root))
      "generic guests were filtered"
hvWaylandBridgeOpenFailed first
check (not (closed first)) "a generic open failure closed the window"
events generic |> ignore
hvWaylandBridgePushInput first closeWord
check (deliver generic |> Seq.exists (fun (port,id,op,_) -> port = 1000u && id = 102u && op = WaylandWire.XDG_TOPLEVEL_EV_CLOSE))
      "a generic close must ask the guest"
check (not (closed first)) "a generic close must wait for the guest"
hvVsockResetWaylandStream generic.Svc g0
check (closed first && not (closed second) && rings.Count = ringsBefore) "generic stream scope"
show generic g1 120u "" "third" 1 1 9uy
check (openId () <> second) "a generic guest could not reopen"
hvWaylandBridgeDestroy generic.Root

// ---- one object ID, several mappings within a single read ----
// Buffer 200 holds pixel 11 and buffer 201 holds pixel 22.
let buffers =
    let buffer id offset =
        request 199u WaylandWire.WL_SHM_POOL_OP_CREATE_BUFFER
            [ u32 id; u32 offset; u32 1u; u32 1u; u32 4u; u32 WaylandWire.WL_SHM_FORMAT_XRGB8888 ]
    Array.concat [
        HvVsock.encodeRwl1ShmCreate 199u 8u |> Option.get
        HvVsock.encodeRwl1ShmData 199u 0u (Array.append (Array.create 4 11uy) (Array.create 4 22uy)) |> Option.get
        wire [ request 4u WaylandWire.WL_SHM_OP_CREATE_POOL [ u32 199u; u32 8u ]; buffer 200u 0u; buffer 201u 4u ] ]
let commit (id:uint32) = request id WaylandWire.WL_SURFACE_OP_COMMIT []
let paint (id:uint32) (buffer:uint32) =
    [ request id WaylandWire.WL_SURFACE_OP_ATTACH [ u32 buffer; u32 0u; u32 0u ]; commit id ]
let surface (id:uint32) = [ request 3u WaylandWire.WL_COMPOSITOR_OP_CREATE_SURFACE [ u32 id ] ]
let toplevel (id:uint32) =
    [ request 5u WaylandWire.XDG_WM_BASE_OP_GET_XDG_SURFACE [ u32 (id + 1u); u32 id ]
      request (id + 1u) WaylandWire.XDG_SURFACE_OP_GET_TOPLEVEL [ u32 (id + 2u) ]
      request (id + 2u) WaylandWire.XDG_TOPLEVEL_OP_SET_APP_ID [ text appId ] ]
// One RWL1 frame per group, all delivered by one read.
let private batch (g:Guest) sid groups = feed g sid (groups |> List.map wire |> Array.concat)
let remaps =
    [ "unmap", paint 140u 0u
      "role", [ request 142u WaylandWire.XDG_TOPLEVEL_OP_DESTROY []
                request 141u WaylandWire.XDG_SURFACE_OP_GET_TOPLEVEL [ u32 142u ] ]
      "surface", destroyed 140u @ surface 140u @ toplevel 140u ]
let motion = 0x02000000
let key = 0x01000000 ||| (1 <<< 16) ||| 30
let focusOut = 0x05000000

for name, remap in remaps do
    let g = dedicated ()
    let sid = connect g 1000u
    feed g sid buffers
    batch g sid [ surface 140u; toplevel 140u; paint 140u 200u ]
    let id = openId ()
    copy id 11 |> ignore
    hvWaylandBridgePushInput id key
    let held = live.Count
    let frames = epochs.[wlFrames]
    batch g sid [ paint 140u 201u; remap; paint 140u 201u ]
    check (closed id && stops g = 1) ("dedicated " + name + ": the remap hid the loss")
    batch g sid [ paint 140u 200u ]
    check (quiet () && stops g = 1 && epochs.[wlFrames] = frames && live.Count = held - 1)
          ("dedicated " + name + ": the replacement was shown")
    events g |> ignore
    check ((deliver g).Count = 0) ("dedicated " + name + ": stale input was delivered")
    hvWaylandBridgeDestroy g.Root

let private plain = guest (hvWaylandBridgeCreate ()) ""
let plainStream = connect plain 1000u
let saw sent (id:uint32) (op:uint16) = sent |> Seq.exists (fun (_:uint32,obj,code,_:byte[]) -> obj = id && code = op)
let entered sent = saw sent 7u WaylandWire.WL_POINTER_EV_ENTER || saw sent 8u WaylandWire.WL_KEYBOARD_EV_ENTER
let left sent = saw sent 7u WaylandWire.WL_POINTER_EV_LEAVE || saw sent 8u WaylandWire.WL_KEYBOARD_EV_LEAVE
feed plain plainStream buffers
batch plain plainStream [ surface 140u; toplevel 140u; paint 140u 200u ]
let mutable current = openId ()
copy current 11 |> ignore
events plain |> ignore
hvWaylandBridgePushInput current motion
hvWaylandBridgePushInput current key
check (entered (deliver plain)) "first focus"

// New content, scale and geometry all belong to the same mapping, so input
// queued before them still arrives, without another enter.
let updatesFrom = epochs.[wlFrames]
hvWaylandBridgePushInput current motion
hvWaylandBridgePushInput current key
batch plain plainStream [
    paint 140u 201u
    [ request 9u WaylandWire.WP_VIEWPORTER_OP_GET_VIEWPORT [ u32 160u; u32 140u ]
      request 160u WaylandWire.WP_VIEWPORT_OP_SET_DESTINATION [ u32 2u; u32 2u ]
      commit 140u ]
    [ request 141u WaylandWire.XDG_SURFACE_OP_SET_WINDOW_GEOMETRY [ u32 0u; u32 0u; u32 1u; u32 1u ]
      commit 140u ] ]
check (epochs.[wlFrames] = updatesFrom + 3L && quiet () && not (closed current)) "an update changed the window"
copy current 22 |> ignore
events plain |> ignore
let private kept = deliver plain
check (saw kept 7u WaylandWire.WL_POINTER_EV_MOTION && saw kept 8u WaylandWire.WL_KEYBOARD_EV_KEY &&
       not (entered kept || left kept)) "an update disturbed input focus"

for name, remap in remaps do
    let old = current
    let frames = epochs.[wlFrames]
    hvWaylandBridgePushInput old key
    batch plain plainStream [ paint 140u 201u; remap; paint 140u 200u ]
    check (closed old && epochs.[wlFrames] = frames + 1L) (name + ": a stale commit was published")
    current <- openId ()
    check (current <> old && quiet ()) (name + ": no fresh window")
    copy current 11 |> ignore
    events plain |> ignore
    check ((deliver plain).Count = 0) (name + ": stale input reached the replacement")
    hvWaylandBridgePushInput current focusOut
    hvWaylandBridgePushInput current motion
    hvWaylandBridgePushInput current key
    let sent = deliver plain
    check (saw sent 7u WaylandWire.WL_POINTER_EV_ENTER && saw sent 8u WaylandWire.WL_KEYBOARD_EV_ENTER &&
           saw sent 8u WaylandWire.WL_KEYBOARD_EV_KEY && not (left sent)) (name + ": focus was not entered afresh")

// Content committed before the surface became a toplevel is never shown.
let rolelessFrom = epochs.[wlFrames]
batch plain plainStream [ surface 180u; paint 180u 201u; toplevel 180u; [ commit 180u ] ]
check (quiet () && epochs.[wlFrames] = rolelessFrom) "a roleless commit became a window"
batch plain plainStream [ paint 180u 200u ]
copy (openId ()) 11 |> ignore
hvWaylandBridgeDestroy plain.Root
pageFreeContiguousK screen 250<pages>
hvWaylandBridgeWatch 0
ringFree wake
pageFreeK dst
check (not locked && live.Count=0 && rings.Count=0) "bridge resources leaked"
printfn "Sparse virtio command line, Wayland VM/window isolation, generation reuse, input wrap, dedicated window and teardown passed"
FS
} > "$f"
dotnet fsi --define:HOST_TEST "$f"
