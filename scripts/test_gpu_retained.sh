#!/usr/bin/env bash
# Run the retained-image upload decisions over host byte storage, without a GPU.
set -eu
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
cat <<'FS'
[<Measure>] type bytes
[<Measure>] type pages
type KPtr = int
let memory = Array.zeroCreate<byte> (24 * 4096)
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) = p + int off
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kCopy dst src (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
let kZero p (n: int<bytes>) = System.Array.Clear(memory, p, int n)
let pageBytes = 4096<bytes>
let pageAllocK () = 4096 // only the dirty set allocates, once
let gpuFbWidth = 1920
let gpuFbHeight = 1080
FS
sed -n '/^let gpuMin /p; /^let gpuMax /p; /^let gpuClamp /p; /^let private gpuRegionMax /,/^\/\/ XRGB8888/p' drivers/graphics/gpu_drv.fs
sed -n '/^let private vgpuCmdBufPages /p; /^let private vgpuLockOff /p; /^let private vgpuExportOff /p; /^let mutable private vgpuCmdBuf /p
/^let private vgpuActive /p; /^let private vgpuPending /p; /^let private vgpuFootprint /,/^let private vgpuFootprintClear /p
/^let private vgpuImageFields /p; /^let private vgpuFootprintSave /,/^let private vgpuComposeImagesLocked /{ /^let private vgpuComposeImagesLocked /!p; }' drivers/graphics/VirtioHost.fs
cat <<'FS'
let check condition msg = if not condition then failwith msg
vgpuCmdBuf <- 8192 // after the null and dirty pages, with guard pages behind
check (vgpuCmdBuf + int vgpuCmdBufPages * 4096 < memory.Length) "command buffer outgrew host storage"
let layer x y w h = [|7; 0; 0; x; y; w; h|]
// Save a composed two-guest frame, then return its still borrowed layers.
let compose () =
    gpuDirtyClear ()
    for r in [vgpuActive (); vgpuPending ()] do gpuRegionClear r
    vgpuFootprintClear ()
    let layers = Array.append (layer 100 100 200 150) (layer 1000 600 300 200)
    vgpuFootprintSave layers 2
    layers
let guestA = struct (100,100,300,250)
let guestB = struct (1000,600,1300,800)
let upload layers count = vgpuImageUpload layers count gpuFbWidth gpuFbHeight
let empty (struct (_,x,y,u,v)) = u <= x || v <= y
let holds (struct (_,x,y,u,v)) (struct (a,b,c,d)) = x <= a && y <= b && u >= c && v >= d
let touches (struct (_,x,y,u,v) as r) (struct (a,b,c,d)) = not (empty r) && x < c && u > a && y < d && v > b
let reused (struct (reuse,_,_,_,_)) = reuse
let full r = r = struct (false,0,0,gpuFbWidth,gpuFbHeight)

let moved = compose ()
moved.[3] <- 500
gpuDirtyUnion 510 110 520 120
let exposed = upload moved 2
check (reused exposed && holds exposed guestA) "move lost the exposed desktop"
check (not (touches exposed guestB)) "move transferred the stationary guest"
let unrelated = struct (400,20,440,50)
gpuDirtyUnion 400 20 440 50
let both = upload moved 2
check (reused both && holds both guestA && holds both unrelated) "move lost unrelated CPU damage"

let vanished = compose ()
gpuDirtyUnion 110 110 120 120
let restored = upload vanished 1
check (reused restored && holds restored guestB) "disappearing guest left its image"
check (not (touches restored guestA)) "disappearance transferred the remaining guest"

let still = compose ()
gpuDirtyUnion 110 110 120 120
gpuDirtyUnion 1000 600 1300 800
let covered = upload still 2
check (reused covered && empty covered) "covered update used a CPU transfer"
gpuDirtyUnion 400 20 440 50
let drawn = upload still 2
check (reused drawn && holds drawn unrelated) "lost unrelated CPU damage"

for queue in [vgpuActive; vgpuPending] do
    let layers = compose ()
    gpuDirtyUnion 110 110 120 120
    gpuRegionAdd (queue ()) 0 0 10 10
    check (full (upload layers 2)) "queued CPU work was not superseded"
let unknown = compose ()
gpuDirtyUnion 110 110 120 120
vgpuFootprintClear ()
check (full (upload unknown 2)) "unknown scanout was reused"

// The largest footprint writes only its own records, before the export slots.
let many = Array.concat [for i in 0 .. vgpuFootprintMax -> layer i i 1 1]
Array.fill memory vgpuCmdBuf (memory.Length - vgpuCmdBuf) 0xA5uy
for r in [vgpuActive (); vgpuPending ()] do gpuRegionClear r
let before = Array.copy memory
let first = vgpuFootprint ()
let last = first + 4 + vgpuFootprintMax * 16
check (last <= vgpuCmdBuf + int vgpuExportOff) "footprint overlaps the export slots"
let intact () = Seq.forall (fun i -> (i >= first && i < last) || memory.[i] = before.[i]) (seq { 0 .. memory.Length - 1 })
vgpuFootprintSave many vgpuFootprintMax
let final = vgpuFootprintMax - 1
check (vgpuFootprintCount () = vgpuFootprintMax && vgpuFootprintBox final = struct (final,final,final+1,final+1)) "maximum footprint lost"
check (intact ()) "maximum footprint wrote outside its storage"
vgpuFootprintClear ()
vgpuFootprintSave many (vgpuFootprintMax + 1)
check (intact () && full (upload many (vgpuFootprintMax + 1))) "oversized footprint was not rejected"
printfn "PASS: retained moves, removal, covered and CPU damage, full fallbacks and footprint bounds"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
