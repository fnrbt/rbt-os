#!/usr/bin/env bash
# Host regression test of a ring worker's Gpu/1 sessions. The PalHost closures, CapRpc
# services, render seam, driver and its actor are the sources as they stand. Only the
# host GPU, locks and allocators of buffers, device pages and shared memory are doubles.
# RBT_GPU_QA=1 tests the sources of a QA build.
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

// Host memory: the driver's command area, image tokens (from page 40), the worker's shared
// memory, one upload buffer and the pages that the driver lends to the device.
type KPtr = int
let payloadMax = 4 * 1024 * 1024 // the largest geometry lease
let shmStart = 48 * 4096
let shmBytes = payloadMax + 4096
let uploadStart = shmStart + shmBytes
let dmaStart = uploadStart + payloadMax
let dmaEnd = dmaStart + payloadMax + 16 * 4096
let memory = Array.zeroCreate<byte> dmaEnd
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
type Event =
    | Never
    | WatchChanged of KPtr * int64
type MmioBase = int64
let mmioOf (a: int64) : MmioBase = a
let deadlineNever = System.Int64.MaxValue
let deadlineInMs (_: int64<ms>) = deadlineNever
let putS (_: string) = ()
let putd (_: int) = ()
let putx32 (_: int) = ()
let nl () = ()
let dmaOfKva (p: KPtr) = p
let dmaBase = 0x100000000L // so that a device address cannot pass for a pointer
let dmaRaw (p: KPtr) = dmaBase + int64 p
let bytesToPagesCeil (b: int64<bytes>) : int<pages> = int ((int64 b + 4095L) / 4096L) * 1<pages>

// Device pages: zeroed when lent, junk once freed, and never freed while a resource has them.
let dmaBlocks = System.Collections.Generic.Dictionary<KPtr, int>() // start -> bytes
let backings = System.Collections.Generic.Dictionary<int, struct (KPtr * int)>() // resource -> start, bytes
let vqAllocPages (count: int<pages>) : KPtr =
    let size = int count * 4096
    let free at = Seq.forall (fun (KeyValue (start, length)) -> at + size <= start || start + length <= at) dmaBlocks
    match Seq.tryFind free (seq { dmaStart .. 4096 .. dmaEnd - size }) with
    | Some at ->
        dmaBlocks.Add(at, size)
        System.Array.Clear(memory, at, size)
        at
    | None -> kptrNull
let pageFreeContiguousK (p: KPtr) (count: int<pages>) =
    let size = int count * 4096
    check (dmaBlocks.ContainsKey p && dmaBlocks.[p] = size) "freed something other than one whole allocation"
    check (Seq.forall (fun (struct (start, length)) -> start + length <= p || p + size <= start) backings.Values)
          "freed pages that the device can still reach"
    dmaBlocks.Remove p |> ignore
    System.Array.Fill(memory, 0xDDuy, p, size)

// Buffers: a handle is live while its owner holds it. Four bytes are an image token. All
// others are uploads, one at a time, and hold a predecessor's bytes until written.
type BufEnt = { mutable Meta0: int64; mutable Meta1: int64; Size: int }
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
let bufAddrPtr (h: int) : KPtr =
    check (h < 2048) "image tokens outgrew host storage"
    40 * 4096 + h * 16
let uploadsLive () = Seq.exists (fun b -> b.Size <> 4) buffers.Values
let bufAllocTry (size: int) =
    check (size = 4 || (size > 0 && size <= payloadMax && not (uploadsLive ()))) "unexpected buffer allocation"
    if allocFails then 0
    else
        let h = bufNext
        bufNext <- h + 1
        buffers.[h] <- { Meta0 = 0L; Meta1 = 0L; Size = size }
        h
let bufRefs (h: int) = if buffers.ContainsKey h then 1 else 0
let bufLen (h: int) = if buffers.ContainsKey h then buffers.[h].Size else 0
let bufSpan (h: int) (off: int) = if off < 0 then 0 else ((bufLen h + 4095) &&& ~~~4095) - off // to the page's end
let bufAtPtr (h: int) (off: int) (n: int) : KPtr =
    check (bufLen h <> 4 && off >= 0 && n >= 0 && off + n <= bufLen h) "accessed bytes outside an upload"
    uploadStart + off
let bufRelease (h: int) =
    check (uploadsLive () && bufLen h <> 4) "released something other than the upload"
    System.Array.Fill(memory, 0xDDuy, uploadStart, bufLen h)
    buffers.Remove h |> ignore
type FrozenBuf = FrozenBuf of byte[]
let bufFrozenLength (FrozenBuf data) = data.Length
let bufFrozenBytes (FrozenBuf data) (n: int) = Some (Array.sub data 0 n)
module Shm =
    type ShmCap = { Start: KPtr; Bytes: int }
    type Outcome<'T> = Ok of 'T | Err of int
    let sizeBytes (cap: ShmCap) = int64 cap.Bytes
    let framePtr (cap: ShmCap) (page: int) : Outcome<KPtr> =
        if page >= 0 && page < cap.Bytes / 4096 then Ok (cap.Start + page * 4096) else Err 1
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
// Every wake: the watch and the generation that its waiters will find there.
let wakes = ResizeArray<struct (KPtr * int64)>()
let mutable onWake : unit -> unit = ignore
let rtWatchWake (row: KPtr) =
    check locked "woke observers without the driver lock"
    wakes.Add(struct (row, kRd64 row 8<bytes>))
    onWake ()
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
// Buffers also have a width and, once uploaded, contents of their own. The last ones that a
// stream bound are kept, and so is each command's opcode and resource.
let widths = System.Collections.Generic.Dictionary<int, int>()
let contents = System.Collections.Generic.Dictionary<int, byte[]>()
let history = ResizeArray<struct (int * int)>()
let mutable vertexDevice = 0
let mutable indexDevice = 0
let mutable refuse = 0 // opcode whose next command fails without running
let hostSubmit context size =
    let word i = kRd32 vgpuCmdBuf ((32 + i * 4) * 1<bytes>)
    let source id =
        check (attached.Contains(struct (context, id))) "drew from a buffer the context does not hold"
        check (contents.ContainsKey id) "drew from a buffer that was never uploaded"
        id
    let mutable pos = 0
    while pos < size / 4 do
        if word pos = 0x50801 then
            check (attached.Contains(struct (context, word (pos + 2)))) "drew to a texture the context does not hold"
            if word (pos + 1) = 9 then drawn <- word (pos + 2)
        elif word pos = 0x30006 then vertexDevice <- source (word (pos + 3))
        elif word pos = 0x3000b then indexDevice <- source (word (pos + 1))
        pos <- pos + 1 + (word pos >>> 16)
let hostAttach id =
    let start = int (kRd64 vgpuCmdBuf 32<bytes> - dmaBase)
    let length = kRd32 vgpuCmdBuf 40<bytes>
    check (live.Contains id && not (backings.ContainsKey id) && kRd32 vgpuCmdBuf 28<bytes> = 1) "bad backing request"
    check (length > 0 && Seq.exists (fun (KeyValue (p, size)) -> p <= start && start + length <= p + size) dmaBlocks)
          "backing is not in pages lent to the device"
    backings.Add(id, struct (start, length))
let hostUpload context id =
    let word off = kRd32 vgpuCmdBuf (off * 1<bytes>)
    check (attached.Contains(struct (context, id)) && backings.ContainsKey id) "upload without a context or backing"
    let struct (start, length) = backings.[id]
    check (widths.ContainsKey id && word 24 = 0 && word 36 = widths.[id] && word 36 <= length && word 48 = 0)
          "only whole buffers are uploaded"
    contents.[id] <- Array.sub memory start (word 36)
let vgpuPublish (_: int<bytes>) (_: int<bytes>) = true
let vgpuWait (_: int<bytes>) =
    check locked "device command without the driver lock"
    commands <- commands + 1
    let context = kRd32 vgpuCmdBuf 16<bytes>
    let op = kRd32 vgpuCmdBuf 0<bytes>
    let id = kRd32 vgpuCmdBuf (if op = 0x205 then 56<bytes> else 24<bytes>)
    if op = 0x107 || op = 0x205 then
        check (kRd32 vgpuCmdBuf 4<bytes> &&& 1 = 1 && kRd64 vgpuCmdBuf 8<bytes> > 0L) "unfenced use of guest pages"
    history.Add(struct (op, id))
    let failing = op = refuse
    if failing then refuse <- 0
    match (if failing then 0 else op) with
    | 0 -> ()
    | 0x200 -> check (contexts.Add context) "context created twice"
    | 0x201 ->
        check (contexts.Remove context) "destroyed a context that does not exist"
        attached.RemoveWhere(fun (struct (owner, _)) -> owner = context) |> ignore
    | 0x204 ->
        check (live.Add id) "resource ID created twice"
        if kRd32 vgpuCmdBuf 28<bytes> = RENDER_TARGET_BUFFER then widths.[id] <- kRd32 vgpuCmdBuf 40<bytes>
    | 0x106 -> hostAttach id
    | 0x107 -> check (backings.Remove id) "detached backing from a resource without any"
    | 0x205 -> hostUpload context id
    | 0x102 ->
        widths.Remove id |> ignore
        contents.Remove id |> ignore
        backings.Remove id |> ignore
        check (live.Remove id) "released a resource that does not exist"
        check (Seq.forall (fun (struct (_, held)) -> held <> id) attached) "released an attached resource"
    | 0x202 ->
        check (contexts.Contains context && live.Contains id) "attached nothing, or to nothing"
        attached.Add(struct (context, id)) |> ignore
    | 0x203 -> check (attached.Remove(struct (context, id))) "detached what was not attached"
    | 0x207 -> hostSubmit context id
    | other -> failwithf "unexpected device command %x" other
    let reply = if failing then 0x1200 else vgpuOk // RESP_ERR_UNSPEC
    if vgpuCall V.complete reply = 1 then reply else vgpuFault ()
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
check (vgpuImageRevocations () = Never) "an event without an image table"
vgpuCmdBuf <- 4096
check (vgpuExportWatch () = vgpuExportTable () + 16 && vgpuExportWatch () + int vgpuExportWatchMax = vgpuExportRec 0)
      "the watch overlaps the counters or the first record"
check(vgpuCmdBuf + int vgpuCmdBufPages * 4096 <= bufAddrPtr 0) "command buffer outgrew host storage"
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

// Observers hear of redeemed images that are revoked, once for each drop, and of nothing else.
let testRevocations () =
    let row = vgpuExportWatch ()
    let generation () =
        match vgpuImageRevocations () with
        | WatchChanged (watch, seen) when watch = row -> seen
        | other -> failwithf "unexpected revocation event %A" other
    let quiet msg action =
        let count = wakes.Count
        let before = vgpuImageRevocations ()
        let result : int = action ()
        check (wakes.Count = count && vgpuImageRevocations () = before) (msg + ": announced a revocation")
        result
    let quietly msg action = quiet msg (fun () -> action (); 0) |> ignore
    let redeem msg cap =
        let image = quiet msg (fun () -> gpuTakeImage (export cap))
        check (image > 0 && imageOf image = drawn) (msg + ": no image")
        struct (image, drawn)
    let owner, sibling, ticketOnly = openSession (), openSession (), openSession ()
    let struct (siblingImage, siblingDevice) = redeem "sibling's image" sibling
    let struct (oldImage, oldDevice) = redeem "first image" owner

    // A normal replacement: a newer image, then the last reference to the old one goes.
    let struct (image, _) = redeem "replacement" owner
    check (imageOf oldImage = oldDevice) "a newer image revoked the old one"
    quietly "last reference" (fun () ->
        buffers.Remove oldImage |> ignore
        check (export owner > 0) "export after a replacement")
    check (not (live.Contains oldDevice)) "a replaced image kept its texture"
    let pendingDevice = drawn

    // Tickets end by a newer export, by a drop and by cancellation.
    quietly "replaced ticket" (fun () -> check (export owner > 0) "second export")
    check (not (live.Contains pendingDevice)) "a replaced ticket kept its texture"
    check (quiet "ticket" (fun () -> export ticketOnly) > 0) "export of a ticket"
    let ticketDevice = drawn
    quietly "dropped ticket" (fun () -> drop ticketOnly)
    check (not (live.Contains ticketDevice)) "a dropped ticket kept its texture"
    let seam = renderTableCreate 1
    let surface : RenderUser3dResource =
        { ClientResId = 1; Target = RENDER_TARGET_TEX2D; Format = RENDER_FMT_BGRA8_UNORM; Bind = RENDER_BIND_RENDER_TARGET
          Width = 4; Height = 4; ByteSize = 64; UploadOffset = 0; UploadBytes = 0 }
    let ticket = quiet "direct export" (fun () -> vgpuSubmitImageFor seam [| surface |] draw 0 0)
    let cancelled = drawn
    check (ticket > 0 && live.Contains cancelled) "direct export"
    quietly "cancelled ticket" (fun () -> vgpuCancelImageFor seam ticket)
    check (not (live.Contains cancelled)) "a cancelled ticket kept its texture"
    quietly "drop without images" (fun () -> vgpuDropImages seam)

    // Two live images and a ticket make one wake, when no image can be used any more.
    let struct (second, _) = redeem "second image" owner
    check (export owner > 0) "ticket beside live images"
    let revokes msg cap images =
        let before = vgpuImageRevocations ()
        let expected = generation () + 1L
        let count = wakes.Count
        onWake <- fun () -> for buf in images do check (imageOf buf = 0) (msg + ": woke observers of a live image")
        drop cap
        onWake <- ignore
        check (wakes.Count = count + 1) (sprintf "%s: %d wakes, not one" msg (wakes.Count - count))
        check (wakes.[count] = struct (row, expected)) (msg + ": wrong watch or generation")
        check (before = WatchChanged (row, expected - 1L) && vgpuImageRevocations () = WatchChanged (row, expected))
              (msg + ": the event did not change")
        for buf in images do check (imageOf buf = 0) (msg + ": image survived")
    revokes "dropped images" owner [image; second]
    quietly "second drop" (fun () -> drop owner)

    // The other session keeps its image and still works.
    check (imageOf siblingImage = siblingDevice && live.Contains siblingDevice) "a drop revoked a sibling's image"
    let struct (siblingNext, _) = redeem "sibling after the drop" sibling
    revokes "dropped sibling" sibling [siblingImage; siblingNext]
    check (live.Count = 0 && contexts.Count = 0) "revocation test leaked device resources or contexts"
testRevocations ()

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

// Geometry leases: buffers that a session uploads once and then only names. No key is used
// twice, except where a test says so.
let mutable lastKey = 1000
let nextKey () =
    lastKey <- lastKey + 1
    lastKey
let vertex, index = RENDER_BIND_VERTEX_BUFFER, RENDER_BIND_INDEX_BUFFER
let lease id bind size key upload =
    [| id; RENDER_TARGET_BUFFER; RENDER_FMT_R8_UNORM; bind; size; 1; size; -key; upload |]
let useVertices = [| 0x30006; 4; 0; 2 |] // client resource 2
let useIndices = [| 0x3000b; 3; 2; 0 |]  // client resource 3
let bytesOf seed size = Array.init size (fun i -> byte (seed + i * 7 + (i >>> 8)))
// Submit with a payload at an unaligned place in shared memory, among other bytes.
let lend cap stream (resources: int[] list) (payload: byte[]) =
    System.Array.Fill(memory, 0xEEuy, shmStart, shmBytes)
    payload.CopyTo(memory, shmStart + 60)
    vertexDevice <- 0
    indexDevice <- 0
    incomingSidecarShm <- Some { Shm.Start = shmStart; Shm.Bytes = shmBytes }
    let rc =
        call cap 3 (CapRpc.Tuple [| frozen (Array.concat resources); frozen stream; CapRpc.Word 60L
                                    CapRpc.Word (int64 payload.Length); CapRpc.Word -1L; CapRpc.Word 0L; CapRpc.Word 0L |])
        |> status
    incomingSidecarShm <- None
    check (dmaBlocks.Count = 0 && backings.Count = 0 && not (uploadsLive ())) "a submission kept guest memory"
    rc
let cold cap key (data: byte[]) =
    let rc = lend cap useVertices [lease 2 vertex data.Length key data.Length] data
    if rc = RENDER_OK then check (contents.[vertexDevice] = data) "a lease holds other bytes than were sent"
    rc
let warm cap key size = lend cap useVertices [lease 2 vertex size key 0] [||]
// Refusals cost nothing on the device.
let idle msg action =
    let before = commands
    let rc : int = action ()
    check (commands = before) (msg + ": reached the device")
    rc
let denied msg action = check (idle msg action < 0) (msg + ": accepted")
let missed msg cap key size = expect RENDER_ERR_LEASE_MISS (idle msg (fun () -> warm cap key size)) (msg + ": warm use")
let crowded msg cap size =
    let key = nextKey ()
    expect RENDER_ERR_TABLE_FULL (idle msg (fun () -> cold cap key (bytesOf 1 size))) msg
    missed msg cap key size

let testLeases () =
    let a, b = openSession (), openSession ()
    let vertices, indices = bytesOf 10 24, bytesOf 90 12
    let vertexKey = nextKey ()
    let indexKey = nextKey ()
    let useBoth = Array.append useVertices useIndices

    // Payloads are packed in descriptor order, after that of an ordinary buffer.
    let ordinary = [| 4; RENDER_TARGET_BUFFER; RENDER_FMT_R8_UNORM; index; 8; 1; 8; 0; 8 |]
    expect RENDER_OK
        (lend a useBoth [ordinary; lease 2 vertex 24 vertexKey 24; lease 3 index 12 indexKey 12]
              (Array.concat [bytesOf 200 8; vertices; indices])) "create two leases"
    let vertexLease, indexLease = vertexDevice, indexDevice
    for device, data in [vertexLease, vertices; indexLease, indices] do
        check (contents.[device] = data) "packed payloads were mixed up"
        let ops = [for struct (op, id) in history do if id = device then op] |> List.sort
        check (ops = [0x106; 0x107; 0x202; 0x204; 0x205]) (sprintf "a new lease took commands %A" ops)
    let intact msg =
        let mark = history.Count
        expect RENDER_OK (lend a useBoth [lease 2 vertex 24 vertexKey 0; lease 3 index 12 indexKey 0] [||]) msg
        check (vertexDevice = vertexLease && indexDevice = indexLease) (msg + ": lease replaced")
        check (contents.[vertexLease] = vertices && contents.[indexLease] = indices) (msg + ": lease overwritten")
        // A new context has to be created and given the buffers.
        check (Seq.skip mark history |> Seq.forall (fun (struct (op, _)) -> op = 0x200 || op = 0x202 || op = 0x207))
              (msg + ": warm use did more than bind and draw")
    intact "warm"

    // A key means nothing in another session until that one uploads its own bytes.
    missed "another session's lease" b vertexKey 24
    expect RENDER_OK (cold b vertexKey (bytesOf 150 24)) "same key, other contents"
    let other = vertexDevice
    check (other <> vertexLease) "sessions share a lease"
    intact "after a sibling's upload"
    expect RENDER_OK (warm b vertexKey 24) "sibling's own lease"
    check (vertexDevice = other && contents.[other] = bytesOf 150 24) "sibling's lease changed"
    for cap in [root; b] do expect RENDER_ERR_BAD_HANDLE (release cap indexKey) "released another session's lease"
    expect RENDER_OK (release b vertexKey) "owner's release of a lease"
    check (not (live.Contains other)) "release leaked a lease"
    missed "released lease" b vertexKey 24
    denied "released key" (fun () -> cold b vertexKey vertices)
    denied "lease through the launch's object" (fun () -> cold root (nextKey ()) vertices)
    denied "warm lease through the launch's object" (fun () -> warm root vertexKey 24)

    // Textures and leases share the keys of a session.
    let textureKey = nextKey ()
    let attachment = texture a 4 textureKey
    denied "texture key as a lease" (fun () -> cold a textureKey vertices)
    denied "lease key as a texture" (fun () -> useKeys a 4 [vertexKey])
    check (texture a 4 textureKey = attachment) "a refused lease replaced a texture"

    // Malformed descriptors, then payloads that are short or have a tail.
    for msg, field, value in
        [ "constant buffer", 3, RENDER_BIND_CONSTANT_BUFFER; "two uses", 3, vertex ||| index
          "narrow buffer", 4, 20; "slack after the buffer", 6, 28; "partial upload", 8, 20 ] do
        let key = nextKey ()
        let bad = lease 2 vertex 24 key 24
        bad.[field] <- value
        denied msg (fun () -> lend a useVertices [bad] vertices)
        missed msg a key 24
    for size, sent in [24, 0; 24, 20; 24, 28; 5000, 4096; 5000, 4999] do
        let msg = sprintf "%d of %d bytes" sent size
        let key = nextKey ()
        denied msg (fun () -> lend a useVertices [lease 2 vertex size key size] (bytesOf 3 sent))
        missed msg a key size
    let firstKey = nextKey ()
    let secondKey = nextKey ()
    denied "short second payload" (fun () ->
        lend a useBoth [lease 2 vertex 24 firstKey 24; lease 3 index 12 secondKey 12] (bytesOf 3 35))
    missed "lease before a short one" a firstKey 24

    // A live lease is immutable, and new keys only go up.
    denied "warm use with another size" (fun () -> warm a vertexKey 20)
    denied "warm use with another binding" (fun () -> lend a useIndices [lease 3 index 24 vertexKey 0] [||])
    denied "second upload" (fun () -> cold a vertexKey (bytesOf 77 24))
    denied "inline write" (fun () ->
        lend a (Array.append [| 0xb0009; 2 |] (Array.zeroCreate 10)) [lease 2 vertex 24 vertexKey 0] [||])
    let low = nextKey ()
    let high = nextKey ()
    expect RENDER_OK (cold a high (bytesOf 40 5000)) "lease over two pages"
    denied "key below an earlier one" (fun () -> cold a low vertices)
    expect RENDER_OK (release a high) "release the newest lease"
    denied "released newest key" (fun () -> cold a high vertices)
    intact "after refusals"

    // Nothing that failed is published, and what was live stays so.
    let streamKey = nextKey ()
    denied "bad stream" (fun () -> lend a badStream [lease 2 vertex 24 streamKey 24] vertices)
    missed "lease of a bad stream" a streamKey 24
    let bufferKey = nextKey ()
    allocFails <- true
    denied "no upload buffer" (fun () -> cold a bufferKey vertices)
    allocFails <- false
    missed "lease without an upload buffer" a bufferKey 24
    for op in [0x106; 0x205; 0x107; 0x207] do
        let msg = sprintf "device refused %x" op
        let key = nextKey ()
        let before = live.Count
        refuse <- op
        check (cold a key vertices < 0 && refuse = 0) (msg + ": accepted")
        check (live.Count = before) (msg + ": resource leaked or lost")
        missed msg a key 24
        intact msg

    // Leases end with their session. The next one in its slot starts with none.
    drop a
    check (not (live.Contains vertexLease || live.Contains indexLease)) "drop leaked a lease"
    let before = commands
    expect RENDER_ERR_RETIRED (warm a vertexKey 24) "warm use through a dropped session"
    expect RENDER_ERR_RETIRED (cold a (nextKey ()) vertices) "upload through a dropped session"
    check (commands = before) "a dropped session reached the device"
    let recycled = openSession ()
    missed "recycled session" recycled vertexKey 24
    expect RENDER_OK (cold recycled vertexKey (bytesOf 60 24)) "old key in a new session"
    for session in [recycled; b] do drop session
    check (live.Count = 0 && contexts.Count = 0) "leases leaked device resources or contexts"
testLeases ()

// One worker's sessions share 64 leases and 16 MiB in whole pages, apart from its textures.
let testLeaseQuota () =
    let fill lane = for _ in 1 .. 8 do expect RENDER_OK (cold lane (nextKey ()) (bytesOf 5 8)) "fill the lease slots"
    let lanes = [| for _ in 1 .. 8 -> openSession () |]
    Array.iter fill lanes
    for lane in lanes do crowded "65th lease" lane 8
    expect RENDER_OK (useKeys root 4 [1]) "leases took a texture's slot"
    expect RENDER_OK (release root 1) "release that texture"
    drop lanes.[0]
    lanes.[0] <- openSession ()
    fill lanes.[0]
    crowded "no more leases than were dropped" lanes.[0] 8
    for lane in lanes do drop lane

    let p, q = openSession (), openSession ()
    let large = bytesOf 9 payloadMax
    let releasedKey = nextKey ()
    expect RENDER_OK (cold p releasedKey large) "4 MiB of leases"
    for lane in [p; q; q] do expect RENDER_OK (cold lane (nextKey ()) large) "up to 16 MiB of leases"
    for lane in [p; q] do crowded "over 16 MiB of leases" lane 8
    expect RENDER_OK (release p releasedKey) "release 4 MiB"
    // Eight bytes short of filling its last page, so one page is left.
    expect RENDER_OK (cold q (nextKey ()) (bytesOf 9 (payloadMax - 4096 - 8))) "all but one page"
    expect RENDER_OK (cold p (nextKey ()) (bytesOf 9 8)) "the last page"
    for lane in [p; q] do crowded "a lease is charged whole pages" lane 8
    drop q
    expect RENDER_OK (cold p (nextKey ()) large) "the memory of a dropped session's leases"
    drop p
    check (live.Count = 0 && contexts.Count = 0) "lease quota test leaked device resources"
testLeaseQuota ()
printfn "PASS: Gpu/1 session isolation, limits, shared quota, stale capabilities, image tickets, revocation events and geometry leases"
FS
} > "$work/scope.fsx"
defines=()
if [[ ${RBT_GPU_QA:-0} == 1 ]]; then defines+=(--define:RBT_GPU_QA); fi
TMPDIR=$work dotnet fsi --nologo --quiet "${defines[@]}" --exec "$work/scope.fsx"
