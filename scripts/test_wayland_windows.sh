#!/usr/bin/env bash
# Run the kernel mailbox over host memory. Exercise the real routing, pixel
# copy, lifetime and notification code without needing nested virtualization.
set -eu
cd "$(dirname "$0")/.."
f=$(mktemp --suffix=.fsx)
trap 'rm -f "$f"' EXIT
{
printf '#load "%s/lib/wayland/wire.fs"\n#load "%s/lib/wayland/wayland.fs"\n#load "%s/services/virtualization/hv_vsock.fs"\n' "$PWD" "$PWD" "$PWD"
cat <<'FS'
open System
open System.Collections.Generic
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type procidentity
type KPtr = int
let kptrNull = 0
let kIsNull p = p = 0
let memory = Array.zeroCreate<byte> (48 * 1024 * 1024)
let live = Dictionary<int,int>()
let mutable cursor = 4096
let pageAllocContiguousK count =
    let p = cursor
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
let bufSpan _ off = 4096 - off
let bufAtPtr buf off _ = buf + off
let rings = Dictionary<int,Queue<int>>()
let mutable serial = 0
let ringCreate (n:int) =
    serial <- serial+1
    rings.Add(serial,Queue<int>(n))
    serial
let ringFree i = if not (rings.Remove i) then failwith "ring ownership"
let ringTryWriteWake i value =
    if rings.[i].Count = 64 then 0 else rings.[i].Enqueue value; 1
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
sed -n '/^type HvVsockSpec =/,/^$/p; /^let private bridgeRetired /,/^$/p; /^let private wlBridgeMagic /,/^type HvFsSpec =/{ /^type HvFsSpec =/!p; }; /^let private wlRetireMissing /,/^let private hvVsockResetWaylandStream /{ /^let private hvVsockResetWaylandStream /!p; }' services/virtualization/hv_vmm.fs
cat <<'FS'
let check cond name = if not cond then failwith name
let attach label accent system =
    let root = hvWaylandBridgeCreate ()
    hvWaylandBridgePublish root
    wlBind { GuestCid=3UL; ListenPorts=[|5000u|]; CompartmentId=label
             Marking={Label=label; AccentRgb=accent; ForceSsd=true}
             SystemLinuxBridge=(if system then 1 else 0); WaylandBridge=root }
    root
let frame root sid surf pixel =
    hvWaylandBridgePublishFrame root sid
        { SurfaceId=surf; Width=1; Height=1; Stride=4; Offset=0; AppId="untrusted"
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
    check (take dev = struct(0,7u,i) && take dev = struct(1,8u,i+1)) "ticket wrap or focus diversion"
hvWaylandBridgePushInput d 9
wlRetireMissing dev 1 None
frame dev 1 7u 7uy
let fresh = pop "DEV" 2u
check (fresh <> d && take dev = struct(-1,0u,0)) "stale input reached a reused object"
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
hvWaylandBridgeWatch 0
ringFree wake
pageFreeK dst
check (not locked && live.Count=0 && rings.Count=0) "bridge resources leaked"
printfn "Wayland VM/window isolation, generation reuse, input wrap and teardown passed"
FS
} > "$f"
dotnet fsi --define:HOST_TEST "$f"
