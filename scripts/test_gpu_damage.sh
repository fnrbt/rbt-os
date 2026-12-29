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
let memory = Array.zeroCreate<byte> 16384
let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) = p + int off
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kCopy dst src (n: int<bytes>) = System.Array.Copy(memory, src, memory, dst, int n)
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
sed -n '/^let gpuMin /p; /^let gpuMax /p; /^let gpuClamp /p; /^let private gpuRegionMax /,/^\/\/ XRGB8888/p' drivers/graphics/gpu_drv.fs
echo 'module WireIpc ='
sed -n 's/^let share /    &/p' lib/protocols/WireIpc.fs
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
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
