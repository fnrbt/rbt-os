#!/usr/bin/env bash
# Run the 3D guest backing and transfer paths over host byte arrays: the real virgl
# engine, the real queue DMA code and the record which joins them, without a VM.
set -euo pipefail
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
printf '#load "%s"\n' "$PWD/services/virtualization/hv_gpu_virgl.fs"
cat <<'FS'
[<Measure>] type bytes
type KPtr = int
let check condition msg = if not condition then failwith msg
// Page 0 holds null and the IOMMU's address, page 1 the queue view, the rest guest RAM.
let pageSize = 4096
let guestBase = 2 * pageSize
let guestPages = 8
let ram = Array.create (guestBase + guestPages * pageSize) 0xC3uy
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd64 (p: KPtr) (off: int<bytes>) = System.BitConverter.ToInt64(ram, kAdd p off)
let kWr64 (p: KPtr) (off: int<bytes>) (value: int64) = System.BitConverter.GetBytes(value).CopyTo(ram, kAdd p off)
// Guest bytes may move only inside a DMA scope with that right, under the IOMMU lock.
let mutable active = 0
let mutable locked = false
let kRd8 (p: KPtr) (off: int<bytes>) =
    check (locked && active &&& 1 <> 0 && kAdd p off >= guestBase) "guest read outside its DMA scope"
    int ram.[kAdd p off]
let kCopyArrayBytes (dst: KPtr) (src: byte[]) (first: int) (count: int) =
    check (locked && active &&& 2 <> 0 && dst >= guestBase) "guest write outside its DMA scope"
    System.Array.Copy(src, first, ram, dst, count)
FS
# The real address, direction and ticket types.
sed -n -e '/^\[<Measure>\] type guestpa$/,/^let hvGuestDmaWriteView /{ /^let hvGuestDmaWriteView /!p; }' \
    -e '/^let hvGuestDmaWriteView /,/^$/p' services/virtualization/hv_dev.fs
cat <<'FS'
// One worker grant, and one IOMMU domain of 4 KiB pages: IOVA page -> (RAM page, rights).
let mutable grant : GuestDmaView = 0x500000007L<guestdmaview>
let mutable grantRights = 3
let mutable scopes = 0
let iommu : KPtr = 64
let endpoint = 8
let table = System.Collections.Generic.Dictionary<int64, struct (int * int)>()
let hvGuestDmaBegin (view: GuestDmaView) (direction: GuestDmaDirection) =
    let rights = int direction
    if view = noGuestDmaView || view <> grant || grantRights &&& rights <> rights || active <> 0 then false
    else
        active <- rights
        scopes <- scopes + 1
        true
let hvGuestDmaEnd (view: GuestDmaView) =
    check (view = grant && active <> 0 && not locked) "DMA scope ended out of order"
    active <- 0
let covers (view: GuestDmaView) (direction: GuestDmaDirection) =
    view = grant && active <> 0 && active &&& int direction = int direction
let hvGuestDmaIommu view direction = if covers view direction then iommu else kptrNull
let hvGuestDmaBdf (view: GuestDmaView) = if view = grant then endpoint else 0
let viommuDmaLock (c: KPtr) =
    check (c = iommu && active <> 0 && not locked) "IOMMU lock taken twice or outside a scope"
    locked <- true
let viommuDmaUnlock (c: KPtr) =
    check (c = iommu && locked) "IOMMU lock released by a stranger"
    locked <- false
let viommuDmaPage (c: KPtr) (bdf: int) (direction: GuestDmaDirection) (iova: GuestIOVA) : GuestPA =
    check (c = iommu && bdf = endpoint && locked) "translation without the IOMMU lock"
    let at = int64 iova
    match table.TryGetValue (at >>> 12) with
    | true, struct (page, rights) when at >= 0L && rights &&& int direction = int direction ->
        guestPA (int64 page * 4096L + (at &&& 4095L))
    | _ -> guestPA -1L
let hvGuestDmaRange view direction (gpa: GuestPA) (len: int64<bytes>) =
    let size = int64 (guestPages * pageSize)
    covers view direction && int64 gpa >= 0L && int64 len >= 0L && int64 gpa < size && int64 len <= size - int64 gpa
let hvGuestDmaHost view direction (gpa: GuestPA) (len: int64<bytes>) : KPtr =
    check locked "host address used without the IOMMU lock"
    if len <= 0L<bytes> || not (hvGuestDmaRange view direction gpa len) then kptrNull
    else
        check (int64 len <= 4096L - (int64 gpa &&& 4095L)) "one translation used for two pages"
        guestBase + int gpa
FS
# The real scope, translation, range and array transfer code.
sed -n -e '/^let private dmaRead /,/^let bqRange /{ /^let bqRange /!p; }' \
    -e '/^let bqRange /,/^$/p; /^let private bqArraySpan /,/^$/p; /^let bqTransferArray /,/^$/p' \
    services/virtualization/hv_virtio.fs
cat <<'FS'
// The device's own choice of rights and directions, over the fields which it reads.
type VgState = { Ctrl: KPtr; mutable HostBytes: int<bytes>; mutable Count2D: int }
let vgCount2D (s: VgState) = s.Count2D
let lend (s: VgState) =
            let bq = s.Ctrl
FS
sed -n '/^            let dma : HvGpuVirgl\.VirglDma =$/,/SharedBytes = /p' services/virtualization/hv_gpu.fs
cat <<'FS'
            dma

// Guest commands, laid out as in Linux include/uapi/linux/virtio_gpu.h.
let OK, UNSPEC, OOM = 0x1100u, 0x1200u, 0x1201u
let BAD_RESOURCE, BAD_CONTEXT, BAD_PARAMETER = 0x1203u, 0x1204u, 0x1205u
let TO_HOST, FROM_HOST = 0x205u, 0x206u
let fence = 0x1122334455667788UL
let u32 (b: byte[]) at = System.BitConverter.ToUInt32(b, at)
let put32 (b: byte[]) (at: int) (value: uint32) = System.BitConverter.GetBytes(value).CopyTo(b, at)
let put64 (b: byte[]) (at: int) (value: uint64) = System.BitConverter.GetBytes(value).CopyTo(b, at)
let command (op: uint32) size (ctx: uint32) (fields: (int * uint32) list) =
    let b = Array.zeroCreate<byte> size
    put32 b 0 op
    put32 b 4 1u
    put64 b 8 fence
    put32 b 16 ctx
    for at, value in fields do put32 b at value
    b
let createContext ctx = command 0x200u 96 ctx [24, 4u; 32, 0x74736574u]
let attachContext ctx id = command 0x202u 32 ctx [24, id]
let detachContext ctx id = command 0x203u 32 ctx [24, id]
let create id target w h d lastLevel =
    command 0x204u 72 0u
        [24, id; 28, target; 32, 67u; 36, 2u; 40, w; 44, h; 48, d; 52, 1u; 56, lastLevel]
let unref id = command 0x102u 32 0u [24, id]
let detach id = command 0x107u 32 0u [24, id]
let attach id (entries: (int64 * uint32) list) =
    let b = command 0x106u (32 + entries.Length * 16) 0u [24, id; 28, uint32 entries.Length]
    entries |> List.iteri (fun i (address, length) ->
        put64 b (32 + i * 16) (uint64 address)
        put32 b (40 + i * 16) length)
    b
let transfer op ctx id (level: int) (x: int, y: int, z: int, w: int, h: int, d: int) (offset: uint64) (stride: uint32) (layer: uint32) =
    let b =
        command op 72 ctx
            [ 24, uint32 x; 28, uint32 y; 32, uint32 z; 36, uint32 w; 40, uint32 h; 44, uint32 d
              56, id; 60, uint32 level; 64, stride; 68, layer ]
    put64 b 48 offset
    b

let queue : KPtr = pageSize
hvGuestDmaWriteView queue 40<bytes> grant
let device = { Ctrl = queue; HostBytes = 0<bytes>; Count2D = 0 }
let send state (packet: byte[]) =
    let r = HvGpuVirgl.processControl state packet (Some (lend device))
    check (not locked && active = 0) "a command kept the DMA scope or the IOMMU lock"
    check (r.Length = 24 && u32 r 4 = 1u && System.BitConverter.ToUInt64(r, 8) = fence && u32 r 16 = 0u) "wrong response header"
    u32 r 0
let expect state code what packet =
    let got = send state packet
    check (got = code) (sprintf "%s: answered 0x%X, not 0x%X" what got code)
let used state amount what =
    check (HvGpuVirgl.hostBytesUsed state = amount) (sprintf "%s: %d bytes charged, not %d" what (HvGpuVirgl.hostBytesUsed state) amount)

// An RGBA8 4x4x2 texture with a 2x2x1 second level: 128 + 16 bytes. Its id has the high bit.
let gpu = HvGpuVirgl.createState ()
let main, spare = 0x80000001u, 2u
for ctx in [1u; 2u] do expect gpu OK "context" (createContext ctx)
expect gpu OK "3D texture" (create main 3u 4u 4u 2u 1u)
expect gpu OK "spare texture" (create spare 2u 2u 2u 1u 0u)
expect gpu OK "context right" (attachContext 1u main)
used gpu 160L "two textures"

// 148 bytes of backing. Entries meet at 18 and 108, pages inside an entry at 6 and 123.
for page, target in [0x10L, 3; 0x11L, 1; 0x20L, 5; 0x31L, 0; 0x32L, 2] do table.[page] <- struct (target, 3)
let entries = [0x10FFAL, 18u; 0x20103L, 90u; 0x31FF1L, 40u]
let lastPage = 0x32L
let cells () =
    [| for address, length in entries do
        for i in 0L .. int64 length - 1L do
            let struct (page, _) = table.[(address + i) >>> 12]
            yield guestBase + page * pageSize + int ((address + i) &&& 4095L) |]
let fill seed = cells () |> Array.iteri (fun i at -> ram.[at] <- byte (i * 7 + seed))
let scribble value = System.Array.Fill(ram, value, guestBase, guestPages * pageSize)

// What the host must hold, and which host byte belongs to which backing byte.
let host = Array.zeroCreate<byte> 144
let hostAt level x y z = if level = 0 then ((z * 4 + y) * 4 + x) * 4 else 128 + (y * 2 + x) * 4
let checkHost what =
    for level, w, h, d in [0, 4, 4, 2; 1, 2, 2, 1] do
        for z in 0 .. d - 1 do
            for y in 0 .. h - 1 do
                for x in 0 .. w - 1 do
                    check (HvGpuVirgl.readPixelRaw gpu main level x y z = Some (u32 host (hostAt level x y z)))
                        (sprintf "%s: wrong host pixel %d,%d,%d of level %d" what x y z level)
let pairs level (x, y, z, w, h, d) offset row slice =
    [ for k in 0 .. d - 1 do
        for j in 0 .. h - 1 do
            for b in 0 .. w * 4 - 1 do
                yield hostAt level x (y + j) (z + k) + b, offset + k * slice + j * row + b ]
// row and slice are the distances which the sent strides, possibly zero, must mean.
let upload what level box offset (stride, layer) (row, slice) =
    let guest, at = Array.copy ram, cells ()
    expect gpu OK what (transfer TO_HOST 1u main level box (uint64 offset) stride layer)
    for h, g in pairs level box offset row slice do host.[h] <- ram.[at.[g]]
    checkHost what
    check (ram = guest) (what + ": upload wrote guest memory")
let download what level box offset (stride, layer) (row, slice) =
    let guest, at = Array.copy ram, cells ()
    for h, g in pairs level box offset row slice do guest.[at.[g]] <- host.[h]
    expect gpu OK what (transfer FROM_HOST 1u main level box (uint64 offset) stride layer)
    check (ram = guest) (what + ": wrong guest bytes or padding")
    checkHost what
let refused code what packet =
    let guest = Array.copy ram
    expect gpu code what packet
    check (ram = guest) (what + ": changed guest memory")
    checkHost what

let whole, middle = (0, 0, 0, 4, 4, 2), (1, 1, 0, 2, 2, 2)
let wholeAt5 op = transfer op 1u main 0 whole 5UL 0u 0u
// Two rows of two layers at 13, 33, 97 and 117. The last one ends in the last page.
let middleAt13 op = transfer op 1u main 0 middle 13UL 20u 84u

refused UNSPEC "transfer without backing" (wholeAt5 TO_HOST)
let packet = attach main entries
expect gpu OK "attach" packet
used gpu 208L "three entries"
System.Array.Fill(packet, 0xFFuy)
fill 3
upload "whole level with zero strides" 0 whole 5 (0u, 0u) (16, 64)
for (x, y, z), value in [(0, 0, 0), 0x3B342D26u; (0, 0, 1), 0xFBF4EDE6u; (3, 3, 1), 0x9F98918Au] do
    check (HvGpuVirgl.readPixelRaw gpu main 0 x y z = Some value) (sprintf "uploaded pixel %d,%d,%d is not literal" x y z)
scribble 0xC3uy
checkHost "guest write after the upload"
download "padded box" 0 middle 13 (20u, 84u) (20, 84)
// The second pixel is split over two entries, in RAM pages 1 and 5.
check (ram.[guestBase + 4096 + 11] = 0xCEuy) "last byte of the first entry"
check (ram.[guestBase + 5 * 4096 + 0x103 .. guestBase + 5 * 4096 + 0x106] = [|0xD5uy; 0xDCuy; 0xE3uy; 0xC3uy|]) "split pixel or its padding"
fill 90
upload "box at x, y and z" 0 (1, 2, 1, 2, 2, 1) 97 (20u, 0u) (20, 80)
upload "column of the second level" 1 (1, 0, 0, 1, 2, 1) 105 (0u, 0u) (8, 16)
scribble 0x3Cuy
download "whole level read back" 0 whole 5 (0u, 0u) (16, 64)
download "second level read back" 1 (0, 0, 0, 2, 2, 1) 101 (12u, 0u) (12, 24)
printfn "PASS: scattered uploads, exact readback, padding, mip levels and snapshots"

// The guest unmaps the end of the last entry after the attach.
let both what =
    refused BAD_PARAMETER (what + ", upload") (wholeAt5 TO_HOST)
    refused BAD_PARAMETER (what + ", download") (middleAt13 FROM_HOST)
fill 17
table.Remove lastPage |> ignore
both "revoked last page"
let small = (0, 0, 0, 2, 2, 1)
let mapped = [| for i in 0 .. 15 -> ram.[guestBase + (if i < 1 then 3 * 4096 + 0xFFF else 4096 + i - 1)] |]
expect gpu OK "transfer beside the revoked page" (transfer TO_HOST 1u main 1 small 5UL 0u 0u)
// Bytes 5 to 17 are in the first entry, the last three in the second.
for i in 0 .. 15 do
    host.[128 + i] <- if i < 13 then mapped.[i] else ram.[guestBase + 5 * 4096 + 0x103 + i - 13]
checkHost "transfer beside the revoked page"
// Mapped again, to other RAM: the old translation must be gone.
table.[lastPage] <- struct (6, 3)
fill 41
upload "retry after the remap" 0 whole 5 (0u, 0u) (16, 64)
scribble 0x77uy
download "download after the remap" 0 middle 13 (20u, 84u) (20, 84)

fill 60
table.[lastPage] <- struct (6, 1)
refused BAD_PARAMETER "download to a read-only page" (middleAt13 FROM_HOST)
upload "upload from a read-only page" 0 whole 5 (0u, 0u) (16, 64)
fill 77
table.[lastPage] <- struct (6, 2)
refused BAD_PARAMETER "upload from a write-only page" (wholeAt5 TO_HOST)
download "download to a write-only page" 0 middle 13 (20u, 84u) (20, 84)
table.[lastPage] <- struct (6, 3)

let good = 0x20200L, 16u
grantRights <- 1
refused BAD_PARAMETER "download through a read grant" (middleAt13 FROM_HOST)
refused BAD_PARAMETER "attach through a read grant" (attach spare [good])
grantRights <- 2
refused BAD_PARAMETER "upload through a write grant" (wholeAt5 TO_HOST)
grantRights <- 3
grant <- 0x600000007L<guestdmaview>
both "revoked ticket"
refused BAD_PARAMETER "attach with a revoked ticket" (attach spare [good])
hvGuestDmaWriteView queue 40<bytes> noGuestDmaView
both "no ticket"
hvGuestDmaWriteView queue 40<bytes> grant
upload "current ticket" 0 whole 5 (0u, 0u) (16, 64)
printfn "PASS: revoked pages and tickets, directions, atomic refusals, lock release and retries"

// Malformed attaches are refused before any guest address is looked up.
let one = attach spare [good]
let withCount count =
    let b = Array.copy one
    put32 b 28 count
    b
let before = scopes
for what, bad in
    [ "truncated entry", one.[.. 46]
      "trailing byte", Array.append one [|0uy|]
      "no entries", withCount 0u
      "missing entry", withCount 2u
      "count wrapping to one entry", withCount 0x10000001u
      "negative count", withCount 0x80000001u
      "empty later entry", attach spare [good; 0x20300L, 0u]
      "huge later length", attach spare [good; 0x20300L, 0xFFFFFFFFu]
      "wrapping later IOVA", attach spare [good; 0x7FFFFFFFFFFFFFFFL, 2u]
      "negative later IOVA", attach spare [good; -4096L, 16u]
      "total above the limit", attach spare [0x20000L, 0x5000000u; 0x20000L, 0x5000000u] ] do
    refused BAD_PARAMETER what bad
    used gpu 208L what
refused UNSPEC "truncated attach header" one.[.. 30]
refused BAD_RESOURCE "attach to an unknown id" (attach 0x80000002u [good])
check (scopes = before) "malformed attach reached guest memory"
table.[0x40L] <- struct (4, 1)
table.[0x41L] <- struct (4, 2)
for what, entry in
    [ "later entry unmapped halfway", (0x20FF0L, 32u); "read-only later entry", (0x40000L, 16u)
      "write-only later entry", (0x41000L, 16u) ] do
    refused BAD_PARAMETER what (attach spare [good; entry])
    used gpu 208L what
expect gpu OK "attach after refusals" one
used gpu 224L "spare entry"
refused UNSPEC "second attach" (attach main [good])
used gpu 224L "second attach"
fill 123
upload "backing after a second attach" 0 whole 5 (0u, 0u) (16, 64)

for what, level, box, offset, stride, layer in
    [ "end one byte past the backing", 0, whole, 21UL, 0u, 0u
      "wrapping offset", 0, whole, 0xFFFFFFFFFFFFFFFFUL, 0u, 0u
      "stride below a row", 0, middle, 0UL, 4u, 0u
      "huge stride", 0, middle, 0UL, 0xFFFFFFFFu, 0u
      "layer stride below a slice", 0, middle, 0UL, 20u, 27u
      "huge layer stride", 0, middle, 0UL, 20u, 0xFFFFFFFFu
      "wrapping box", 0, (-1, 0, 0, 2, 1, 1), 0UL, 0u, 0u
      "unknown level", 2, (0, 0, 0, 1, 1, 1), 0UL, 0u, 0u ] do
    for op in [TO_HOST; FROM_HOST] do refused BAD_PARAMETER what (transfer op 1u main level box offset stride layer)
refused UNSPEC "truncated transfer" (Array.sub (wholeAt5 TO_HOST) 0 71)
upload "exact end of the backing" 0 whole 20 (0u, 0u) (16, 64)

for ctx, code in [2u, BAD_RESOURCE; 0u, BAD_CONTEXT; 99u, BAD_CONTEXT] do
    for op in [TO_HOST; FROM_HOST] do
        refused code (sprintf "transfer in context %d" ctx) (transfer op ctx main 0 whole 5UL 0u 0u)
expect gpu OK "second context" (attachContext 2u main)
expect gpu OK "transfer in the second context" (transfer FROM_HOST 2u main 0 whole 20UL 0u 0u)
expect gpu OK "second context detached" (detachContext 2u main)
refused BAD_RESOURCE "detached context" (transfer FROM_HOST 2u main 0 whole 5UL 0u 0u)
upload "first context" 0 whole 5 (0u, 0u) (16, 64)
printfn "PASS: malformed attaches and transfers, second attach and context isolation"

// Backing ends with a detach, the loss of the queue or the resource, and is refunded.
for _ in 1 .. 2 do
    expect gpu OK "detach" (detach main)
    used gpu 176L "detach"
refused UNSPEC "transfer after a detach" (wholeAt5 TO_HOST)
expect gpu OK "attach again" (attach main entries)
used gpu 224L "attach again"
HvGpuVirgl.dropAllBacking gpu
used gpu 160L "dropped backing"
expect gpu OK "spare context right" (attachContext 1u spare)
refused UNSPEC "transfer after the drop" (wholeAt5 TO_HOST)
refused UNSPEC "spare after the drop" (transfer TO_HOST 1u spare 0 small 0UL 0u 0u)
expect gpu OK "attach after the drop" (attach main entries)
fill 200
upload "transfer after the drop" 0 whole 5 (0u, 0u) (16, 64)

expect gpu OK "unref" (unref main)
used gpu 16L "unref"
expect gpu BAD_RESOURCE "detach after unref" (detach main)
expect gpu OK "same id again" (create main 3u 4u 4u 2u 1u)
System.Array.Fill(host, 0uy)
refused BAD_RESOURCE "context right of the old resource" (wholeAt5 TO_HOST)
expect gpu OK "new context right" (attachContext 1u main)
refused UNSPEC "backing of the old resource" (wholeAt5 TO_HOST)
expect gpu OK "new backing" (attach main entries)
upload "reused id" 0 whole 5 (0u, 0u) (16, 64)
for id in [main; spare] do expect gpu OK "last unref" (unref id)
used gpu 0L "last unref"
printfn "PASS: detach, dropped backing, unref, id reuse and refunds"

// The 2D engine's resources and bytes count against the same limits.
let tight =
    HvGpuVirgl.createStateWithLimits
        { HvGpuVirgl.defaultLimits with HvGpuVirgl.MaxResources = 3; HvGpuVirgl.MaxHostBytes = 4096L }
let shared count amount =
    device.Count2D <- count
    device.HostBytes <- amount
let square id side = create id 2u side side 1u 0u
shared 2 4016<bytes>
expect tight OK "last shared slot" (square 1u 4u)
shared 2 0<bytes>
expect tight OOM "shared count" (square 2u 2u)
shared 0 4016<bytes>
expect tight OOM "shared bytes" (square 2u 4u)
expect tight OOM "metadata over the shared limit" (attach 1u [good; good])
used tight 64L "refused metadata"
expect tight OK "metadata at the shared limit" (attach 1u [good])
expect tight OOM "pixels beside metadata" (square 2u 2u)
expect tight OK "metadata detached" (detach 1u)
expect tight OK "pixels in the refunded bytes" (square 2u 2u)
expect tight OOM "metadata beside pixels" (attach 1u [good])
expect tight OK "pixels freed" (unref 2u)
expect tight OK "metadata in the refunded bytes" (attach 1u [good])
expect tight OK "both freed" (unref 1u)
used tight 0L "both freed"
check (HvGpuVirgl.activeResourceCount tight = 0) "shared count not refunded"
shared 0 0<bytes>

// One id space for both engines. Only 0x80000001 is a 3D resource.
let owner = HvGpuVirgl.createState ()
expect owner OK "routed texture" (square main 2u)
let invalid, in2D, in3D =
    HvGpuVirgl.VirglRoute.RouteInvalid, HvGpuVirgl.VirglRoute.Route2D, HvGpuVirgl.VirglRoute.Route3D
let routes what cmd id owned2D engine expected =
    let got = HvGpuVirgl.routeResource cmd id owned2D engine
    check (got = expected) (sprintf "%s, command 0x%X, id 0x%X: routed to %A" what cmd id got)
for cmd, created in [0x101, in2D; 0x204, in3D] do
    for id in [7u; 1u; 0xFFFFFFFFu] do routes "create" cmd id false (Some owner) created
    routes "create zero" cmd 0u false (Some owner) invalid
    routes "create over 2D" cmd 7u true (Some owner) invalid
    routes "create over 3D" cmd main false (Some owner) invalid
routes "create without 3D" 0x101 7u false None in2D
routes "create without 3D" 0x204 7u false None invalid
for cmd in [0x102; 0x106; 0x107] do
    routes "zero" cmd 0u false (Some owner) invalid
    // Without its high bit the 3D id is another id.
    for id in [1u; 0xFFFFFFFFu] do routes "unknown" cmd id false (Some owner) invalid
    routes "2D owner" cmd 0x80000002u true (Some owner) in2D
    routes "3D owner" cmd main false (Some owner) in3D
    routes "both owners" cmd main true (Some owner) invalid
    routes "2D owner without 3D" cmd 7u true None in2D
    routes "unknown without 3D" cmd main false None invalid
routes "command without an owner" 0x105 7u true (Some owner) invalid
printfn "PASS: shared limits and resource id ownership"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
