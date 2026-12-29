#!/usr/bin/env bash
# Host regression test of a ring worker's Gpu/1 sessions. The PalHost closures, CapRpc
# services, render seam, driver and its actor are the sources as they stand. Only the
# host GPU, buffer allocator, locks and unused shared memory are doubles.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# cut_until FILE FIRST LAST: from the first match of FIRST up to, not including, the next match
# of LAST. Fails if either is gone, so that moved code cannot drop out unnoticed.
cut_until() {
    awk -v first="$2" -v last="$3" '
        !on && !done && $0 ~ first { on = 1; print; next }
        on && $0 ~ last { on = 0; done = 1 }
        on { print }
        END { if (!done) { print "test_gpu_scope: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}
pal=$root/user/libc/PalHost.fs
rpc=$root/os/cap_rpc.fs
host=$root/drivers/graphics/VirtioHost.fs

{
    printf '#load "%s"\n' "$root/lib/driver/Device.fs" "$root/lib/protocols/VirtioGpuWire.fs" \
        "$root/drivers/graphics/gpu_virtio.fs" "$root/services/graphics/gpu_render_seam.fs"
    cat <<'FS'
open GpuRenderSeam
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type irqwait
[<Measure>] type ms
let check condition msg = if not condition then failwith msg
let unused name = failwithf "unexpected use of %s" name

type KPtr = int
let memory = Array.zeroCreate<byte> (32 * 4096)
let kptrNull : KPtr = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd8 p off = int memory.[kAdd p off]
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kRdPtr p off : KPtr = int (kRd64 p off)
let kWrPtr p off (value: KPtr) = kWr64 p off (int64 value)
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
let kZero (p: KPtr) (n: int<bytes>) = System.Array.Clear(memory, p, int n)
type MmioBase = int64
let mmioOf (a: int64) : MmioBase = a
let deadlineNever = System.Int64.MaxValue
let deadlineInMs (_: int64<ms>) = deadlineNever
let putS (_: string) = ()
let putd (_: int) = ()
let putx32 (_: int) = ()
let nl () = ()
let dmaOfKva (p: KPtr) = p
let dmaRaw (p: KPtr) = int64 p
let bytesToPagesCeil (b: int64<bytes>) : int<pages> = int ((int64 b + 4095L) / 4096L) * 1<pages>
let vqAllocPages (_: int<pages>) : KPtr = unused "DMA pages"
let pageFreeContiguousK (_: KPtr) (_: int<pages>) : unit = unused "DMA pages"

// Buffers: a handle is live while its owner holds it. No test uploads or reads back.
type BufEnt = { mutable Meta0: int64; mutable Meta1: int64 }
let buffers = System.Collections.Generic.Dictionary<int, BufEnt>()
let mutable bufNext = 1
let mutable allocFails = false
let bufLock = 0
let ipcLock (_: KPtr) = ()
let ipcUnlock (_: KPtr) = ()
let bufMe () = 1
let bufDestinationLive (_: int) = true
let bufCheck (h: int) : KPtr = if buffers.ContainsKey h then h else kptrNull
let bufEnt (e: KPtr) = buffers.[e]
let bufCap (_: int) = 4
let bufAddrPtr (h: int) : KPtr = 24 * 4096 + h * 16
let bufAllocTry (size: int) =
    check (size = 4) "only image tokens are allocated"
    if allocFails then 0
    else
        let h = bufNext
        bufNext <- h + 1
        buffers.[h] <- { Meta0 = 0L; Meta1 = 0L }
        h
let bufRelease (_: int) : unit = unused "bufRelease"
let bufRefs (_: int) : int = unused "bufRefs"
let bufLen (_: int) : int = unused "bufLen"
let bufSpan (_: int) (_: int) : int = unused "bufSpan"
let bufAtPtr (_: int) (_: int) (_: int) : KPtr = unused "bufAtPtr"
type FrozenBuf = FrozenBuf of byte[]
let bufFrozenLength (FrozenBuf data) = data.Length
let bufFrozenBytes (FrozenBuf data) (n: int) = Some (Array.sub data 0 n)
module Shm =
    type ShmCap = NoShm
    type Outcome<'T> = Ok of 'T | Err of int
    let sizeBytes (_: ShmCap) : int64 = unused "Shm"
    let framePtr (_: ShmCap) (_: int) : Outcome<KPtr> = unused "Shm"
    let writeBytes (_: ShmCap) (_: int64) (_: byte[]) (_: int) (_: int) : Outcome<unit> = unused "Shm"

type SendEndpoint = int
type RecvEndpoint = int
type BoxImage = NoImage
type TrustedRbo = NoRbo
module CapRpc =
FS
    {
        cut_until "$rpc" '^let emptyKind ' '^$'
        cut_until "$rpc" '^type Signature ' '^$'
        cut_until "$rpc" '^let closed ' '^/// Transport abstraction'
        cut_until "$rpc" '^let kind value' '^// Capability-scoped log sink'
    } | sed 's/^/    /'

    # The host compiler does not let closures share a mutable local. There is one device,
    # so keep the state of its one actor in a module instead.
    cat <<'FS'
module Actor =
    open VirtioGpuWire
    open GpuVirtio
    module D = DriverDevice
FS
    awk '/^let private encode / { on = 1 }
         /^let create / { body = 1; next }
         body && /^    fun word ->/ { print "    let invoke ="; last = 1 }
         on { indent = (body && !last) ? "" : "    "; print indent $0 }
         END { if (!last) { print "test_gpu_scope: actor not found" > "/dev/stderr"; exit 1 } }' \
        "$root/drivers/graphics/VirtioActor.fs"
    cat <<'FS'
module V = VirtioGpuWire
module D = DriverDevice
let rtActorInvoke (_: int64) (_: int64) (_: int64) word = Actor.invoke word
FS
    cut_until "$host" '^let mutable private vgpuCommon ' '^let private vgpuActive '
    cat <<'FS'
let mutable locked = false
let vgpuLock () =
    check (not locked) "driver lock taken twice"
    locked <- true
let vgpuUnlock () =
    check locked "driver lock not held"
    locked <- false
FS
    cut_until "$host" '^let vgpuIsVirglReady ' '^let private vgpuPublish '
    cat <<'FS'
// The host GPU: its resources, its contexts and what is attached to each, and the
// resource behind the last surface that a client's stream created (always handle 9).
let live = System.Collections.Generic.HashSet<int>()
let contexts = System.Collections.Generic.HashSet<int>()
let attached = System.Collections.Generic.HashSet<struct (int * int)>()
let mutable drawn = 0
let mutable commands = 0
let hostSubmit context size =
    let word i = kRd32 vgpuCmdBuf ((32 + i * 4) * 1<bytes>)
    let mutable pos = 0
    while pos < size / 4 do
        if word pos = 0x50801 then
            check (attached.Contains(struct (context, word (pos + 2)))) "drew to a texture the context does not hold"
            if word (pos + 1) = 9 then drawn <- word (pos + 2)
        pos <- pos + 1 + (word pos >>> 16)
let vgpuPublish (_: int<bytes>) (_: int<bytes>) = true
let vgpuWait (_: int<bytes>) =
    check locked "device command without the driver lock"
    commands <- commands + 1
    let context = kRd32 vgpuCmdBuf 16<bytes>
    let id = kRd32 vgpuCmdBuf 24<bytes>
    match kRd32 vgpuCmdBuf 0<bytes> with
    | 0x200 -> check (contexts.Add context) "context created twice"
    | 0x201 ->
        check (contexts.Remove context) "destroyed a context that does not exist"
        attached.RemoveWhere(fun (struct (owner, _)) -> owner = context) |> ignore
    | 0x204 -> check (live.Add id) "resource ID created twice"
    | 0x102 ->
        check (live.Remove id) "released a resource that does not exist"
        check (Seq.forall (fun (struct (_, held)) -> held <> id) attached) "released an attached resource"
    | 0x202 ->
        check (contexts.Contains context && live.Contains id) "attached nothing, or to nothing"
        attached.Add(struct (context, id)) |> ignore
    | 0x203 -> check (attached.Remove(struct (context, id))) "detached what was not attached"
    | 0x207 -> hostSubmit context id
    | other -> failwithf "unexpected device command %x" other
    if vgpuCall V.complete vgpuOk = 1 then vgpuOk else vgpuFault ()
let vgpuCompletePresent (_: int) : unit = unused "presentation"
let vgpuFootprintClear () : unit = unused "scanout"
FS
    cut_until "$host" '^let private vgpuPost ' '^$'
    cut_until "$host" '^let private vgpuCmd ' '^$'
    cut_until "$host" '^let private vgpuReportFailure ' '^$'
    cut_until "$host" '^let private vgpuTakeControl ' '^$'
    cut_until "$host" '^let private vgpuAttach ' '^let private vgpuHostWindow '
    # Another mutable local shared with a closure. Submissions do not nest.
    echo 'let mutable createdCount = 0'
    cut_until "$host" '^let private vgpu3dTransferBox ' '^let vgpuImageFits ' |
        sed '/^let private vgpuExportHeld /,/^$/d; s/^\( *\)let mutable createdCount = 0$/\1createdCount <- 0/'
    cat <<'FS'
vgpuCmdBuf <- 4096
check (vgpuCmdBuf + int vgpuCmdBufPages * 4096 <= bufAddrPtr 0) "command buffer outgrew host storage"
vgpuEntry <- 1L
vgpuControlLive <- true
vgpuVirgl <- true

// What the launch gives a ring worker.
let useRingLink = true
let gpuGranted = true
let gpuBackend = 1
let chanRingBytes = 0
let surfaceCfg : int option = None
let gpuFbWidth = 1920
let gpuFbHeight = 1080
let mutable incomingSidecarShm : Shm.ShmCap option = None
let gpuDisplaySvc = CapRpc.Empty // never given to a ring worker
FS
    cut_until "$pal" '^ *let gpuSeam = ' '^ *let gpuDisplaySvc =' | sed 's/^ \{40\}//'
    cut_until "$pal" '^ *let gpuSvcOpt ' '^$' | sed 's/^ \{40\}//'
    cat <<'FS'

let root = match gpuSvcOpt with Some svc -> svc | None -> failwith "no Gpu/1"
let call cap id arg =
    match cap with
    | CapRpc.Capability run -> run id arg
    | _ -> failwith "not a capability"
let status reply =
    match reply with
    | CapRpc.Word n -> int n
    | other -> failwithf "expected a status, got %A" other
let refused code reply = match reply with CapRpc.Error e -> e = code | _ -> false
let expect wanted actual msg = check (actual = wanted) (sprintf "%s: %d, not %d" msg actual wanted)
let openSession () = call root 12 CapRpc.Empty
let drop = CapRpc.dropLocal
let release cap (key: int) = status (call cap 11 (CapRpc.Word (int64 key)))

// Make a surface of client resource 1. The driver destroys it in a kept context.
let draw = [| 0x50801; 9; 1; 1; 0; 0 |]
let badStream = [| 0xff |]
let frozen (words: int[]) = CapRpc.Bytes (FrozenBuf (words |> Array.collect System.BitConverter.GetBytes))
let send cap stream (resources: int[] list) (output: int) =
    call cap 3 (CapRpc.Tuple [| frozen (Array.concat resources); frozen stream; CapRpc.Word 0L; CapRpc.Word 0L
                                CapRpc.Word (int64 output); CapRpc.Word 0L; CapRpc.Word 0L |]) |> status
let target id side offset = [| id; RENDER_TARGET_TEX2D; RENDER_FMT_BGRA8_UNORM; RENDER_BIND_RENDER_TARGET
                               side; side; side * side * 4; offset; 0 |]
let useKeys cap side keys = send cap draw (keys |> List.mapi (fun i key -> target (i + 1) side (-key))) -1
let export cap = send cap draw [target 1 4 0] 0
// The device texture a key names, creating it if new.
let texture cap side key =
    expect RENDER_OK (useKeys cap side [key]) "draw to a persistent texture"
    drawn
// A refusal must cost nothing on the device.
let full cap side keys msg =
    let before = commands
    expect RENDER_ERR_TABLE_FULL (useKeys cap side keys) msg
    check (commands = before) (msg + ": reached the device")
let imageOf buf =
    let struct (device, _, _, _) = vgpuImageLookupLocked buf
    device

// The same key names a different texture through each capability.
let a, b = openSession (), openSession ()
let rootTex, aTex, bTex = texture root 4 5, texture a 4 5, texture b 8 5
check (Set.count (set [rootTex; aTex; bTex]) = 3) "sessions share a texture"
check (texture root 4 5 = rootTex && texture a 4 5 = aTex && texture b 8 5 = bTex) "a key lost its texture"
expect RENDER_ERR_BAD_DIMS (useKeys a 8 [5]) "described by another session's texture"
check (texture a 4 6 <> aTex) "two keys share a texture"
for other in [root; b] do expect RENDER_ERR_BAD_HANDLE (release other 6) "released another session's key"
expect RENDER_OK (release b 5) "owner's release"
expect RENDER_ERR_BAD_HANDLE (release b 5) "second release"
check (not (live.Contains bTex) && texture a 4 5 = aTex && texture root 4 5 = rootTex) "release crossed sessions"
check (texture b 4 5 <> bTex) "a released texture came back"

// At most eight sessions, and only the launch's own object opens them.
check (refused CapRpc.unknown (call a 12 CapRpc.Empty)) "nested session"
let more = [for _ in 3 .. 8 -> openSession ()]
check (List.forall (function CapRpc.Capability _ -> true | _ -> false) more) "fewer than eight sessions"
check (refused CapRpc.exhausted (openSession ())) "ninth session"

// All slots are taken, so the next session reuses the one a leaves.
let stale = export a
check (stale > 0) "export"
drop a
check (not (live.Contains aTex)) "drop leaked a texture"
expect 0 (gpuTakeImage stale) "ticket of a dropped session"
let next = openSession ()
let nextTex = texture next 4 5
check (nextTex <> aTex) "a new session inherited a texture"
let nextTicket = export next
check (nextTicket > stale) "ticket reused"
expect 0 (gpuTakeImage stale) "stale ticket redeemed from the slot's new owner"
let before = commands
expect RENDER_ERR_RETIRED (useKeys a 4 [5]) "submit through a dropped session"
expect RENDER_ERR_RETIRED (export a) "export through a dropped session"
expect RENDER_ERR_RETIRED (release a 5) "release through a dropped session"
drop a
check (commands = before && texture next 4 5 = nextTex) "a stale capability reached the slot's new owner"
let nextImage = gpuTakeImage nextTicket
check (nextImage > 0) "a second drop revoked the new owner's ticket"
check (refused CapRpc.exhausted (openSession ())) "a second drop freed the new owner's slot"
for session in b :: next :: more do drop session
expect 0 (imageOf nextImage) "image of a dropped session"
expect RENDER_OK (release root 5) "release through the launch's object"
check (live.Count = 0 && contexts.Count = 0) "sessions leaked device resources or contexts"

// Tickets: a success replaces the pending one, and nothing else but its own drop does.
let c, d = openSession (), openSession ()
let rootTicket = export root
let rootDevice = drawn
let rootImage = gpuTakeImage rootTicket
check (rootImage > 0 && imageOf rootImage = rootDevice) "legacy export"
let cTicket = export c
let dTicket = export d
let dDevice = drawn
check (rootTicket < cTicket && cTicket < dTicket) "two exports share a ticket"
for wrong in [cTicket; rootTicket; dTicket + 1; 0; -1] do expect 0 (gpuTakeImage wrong) "not the pending ticket"
for session in [c; d] do
    expect RENDER_ERR_BAD_OPCODE (send session badStream [target 1 4 0] 0) "export of a bad stream"
drop c
allocFails <- true
expect 0 (gpuTakeImage dTicket) "redeemed without a buffer"
allocFails <- false
let dImage = gpuTakeImage dTicket
check (dImage > 0 && imageOf dImage = dDevice) "retry did not return the exported image"
expect 0 (gpuTakeImage dTicket) "ticket redeemed twice"
drop d
check (imageOf dImage = 0 && imageOf rootImage = rootDevice) "drop revoked the wrong image"
buffers.Remove rootImage |> ignore
check (export root > 0) "export after the holder let go"
check (not (live.Contains rootDevice)) "released image kept its texture"
vgpuDropImages gpuSeam
check (live.Count = 0) "images leaked device resources"

// One worker's sessions and its launch object share 64 textures.
let s = [| for _ in 1 .. 4 -> openSession () |]
let sixteen = [1 .. 16]
for cap in [root; s.[0]; s.[1]; s.[2]] do expect RENDER_OK (useKeys cap 4 sixteen) "fill the slots"
let first = texture s.[0] 4 1
for cap in [root; s.[0]; s.[3]] do full cap 4 [17] "65th texture"
full s.[0] 4 [1; 2; 17] "65th texture beside live ones"
expect RENDER_OK (useKeys s.[0] 4 sixteen) "live textures need no new slot"
check (texture s.[0] 4 1 = first) "refusal replaced a texture"
expect RENDER_OK (release root 16) "make room"
full s.[3] 4 [1; 2] "two textures for one slot"
expect RENDER_OK (useKeys s.[3] 4 [1]) "the freed slot"
full root 4 [16] "the slot is taken again"
drop s.[1]
expect RENDER_OK (useKeys s.[3] 4 [2 .. 17]) "the slots of a dropped session"
full s.[3] 4 [18] "no more than were dropped"
for session in s do drop session
for key in 1 .. 15 do expect RENDER_OK (release root key) "empty the launch's object"
check (live.Count = 0) "slot test leaked device resources"

// And 256 MiB: four textures of 64 MiB.
let m, n = openSession (), openSession ()
expect RENDER_OK (useKeys root 4096 [1]) "64 MiB"
expect RENDER_OK (useKeys m 4096 [1]) "128 MiB"
expect RENDER_OK (useKeys n 4096 [1; 2]) "256 MiB"
for cap in [root; m; n] do full cap 1 [3] "over 256 MiB"
expect RENDER_OK (useKeys n 4096 [1; 2]) "live textures need no new memory"
drop n
expect RENDER_OK (useKeys m 4096 [2; 3]) "the memory of a dropped session"
full root 1 [3] "no more than was dropped"
drop m
vgpuDropImages gpuSeam
check (live.Count = 0) "memory test leaked device resources"
printfn "PASS: Gpu/1 session isolation, limits, shared quota, stale capabilities and image tickets"
FS
} > "$work/scope.fsx"
TMPDIR=$work dotnet fsi --nologo --quiet --exec "$work/scope.fsx"
