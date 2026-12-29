#!/usr/bin/env bash
# Run the 3D guest backing and transfer paths over host byte arrays: the real virgl
# engine, the real queue DMA code and the record which joins them, without a VM.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/hv_gpu_fixture.sh
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
hv_gpu_fixture
cat <<'FS'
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
