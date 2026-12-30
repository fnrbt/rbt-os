// dotnet fsi --define:HOST_TEST scripts/test_gpu_virtio_3d.fsx
#load "../lib/driver/Device.fs"
#load "../lib/protocols/VirtioGpuWire.fs"
#load "../drivers/graphics/gpu_virtio.fs"
#load "../drivers/graphics/VirtioActor.fs"

open GpuVirtio
open VirtioGpuWire
module D = DriverDevice

let check name ok = if not ok then failwith name

check "VirGL requires VIRGL" (vgpuCapsetVersion 0 1 1 64 = -1)
check "legacy VirGL context" (vgpuCapsetVersion 1 1 1 64 = 1)
check "explicit VirGL2 requires CONTEXT_INIT" (vgpuCapsetVersion 1 2 2 96 = -1)
check "VirGL2 negotiated version" (vgpuCapsetVersion 17 2 2 96 = 2)
check "do not interpret unknown capset as GL" (vgpuCapsetVersion 25 6 1 96 = -1)
check "version zero is valid for Venus" (vgpuCapsetVersion 25 4 0 20 = 0)
for features in [1; 9; 17; 24] do
    check "Venus needs context init, blob and 3D" (vgpuCapsetVersion features 4 0 20 = -1)
for bytes in [-1; 0; 19; 4073; System.Int32.MaxValue] do
    check "capset outside response page or incomplete" (vgpuCapsetVersion 25 4 0 bytes = -1)
check "64-bit shared memory offset" (vgpuShmWindowValid 0x100001000L 0x100000000L 4096L)
check "offset wrap" (not (vgpuShmWindowValid System.Int64.MaxValue 0x7ffffffffffff000L 4096L))
check "shared region extends beyond BAR" (not (vgpuShmWindowValid 8192L 4096L 8192L))
check "unaligned shared memory offset" (not (vgpuShmWindowValid 8192L 1L 4096L))

let driver = Actor.create ()
let call op arg = driver (message op arg) |> value
let request op args =
    Array.iteri (fun i v -> call (arg + i) v |> ignore) args
    call op 0
let payload i = call read i

// A clipped transfer must not upload the top-left rows. Reusing its scratch
// for a flush must overwrite the byte offset with the scanout resource ID.
let rect = [| 2; 7; 8; 200; 300; 4096 |]
let transferHeader = request transfer rect
check "fenced transfer" (opcode transferHeader = 0x105 && size transferHeader = 56 && flags transferHeader = 1)
check "subrectangle byte offset" (payload 4 = 8 * 4096 + 28 && payload 5 = 0 && payload 6 = 2)
let flushHeader = request flush rect
check "flush the same surface" (opcode flushHeader = 0x104 && size flushHeader = 48 && payload 4 = 2 && payload 5 = 0)
let uploadHeader = request upload [| 5; 0; 8192; 1; 512; firstContext |]
check "partial vertex upload uses bytes" (opcode uploadHeader = 0x205 && payload 3 = 512 && payload 10 = 512)
check "upload names the retained context" (context uploadHeader = firstContext && permits upload uploadHeader firstContext)
let readbackHeader = request readback [| 7; 2; 160; 120; 76800; legacyContext |]
check "readback names the one-shot context" (context readbackHeader = legacyContext && permits readback readbackHeader legacyContext)
check "texture readback uses pixels" (opcode readbackHeader = 0x206 && payload 3 = 160 && payload 4 = 120 && payload 8 = 7 && payload 10 = 640)

// Cubes: six layers at creation, then one fenced transfer for each packed face.
// Payloads are compared whole, so a field left over from another command fails.
let expectPayload name (fields: int[]) =
    let got = Array.init 12 payload
    if got <> fields then failwithf "%s: %A, not %A" name got fields
let cube = 4
let checkCreate name target width height layers =
    let hdr = request createResource [| 11; target; 67; 8; width; height |]
    check (name + " header") (hdr = header 0x204 72 0 0 && permits createResource hdr 0)
    expectPayload name [| 11; target; 67; 8; width; height; 1; layers; 0; 0; 0; 0 |]
let checkFace side face offsetLow offsetHigh =
    let bytes = side * side * 4
    let hdr = request upload [| 11; cube; side; face; bytes; firstContext |]
    let name = sprintf "cube face %d of side %d" face side
    check (name + " header") (hdr = header 0x205 72 1 firstContext && permits upload hdr firstContext)
    check (name + " descriptor") (call descriptor 0 = D.submit 72 24 && call complete ok = 1)
    expectPayload name [| 0; 0; face; side; side; 1; offsetLow; offsetHigh; 11; 0; side * 4; bytes |]
let checkFlatUpload () =
    let hdr = request upload [| 12; 2; 16; 8; 512; firstContext |]
    check "2D upload header" (hdr = header 0x205 72 1 firstContext)
    expectPayload "2D upload" [| 0; 0; 0; 16; 8; 1; 0; 0; 12; 0; 64; 512 |]
checkCreate "cube creation" cube 16 16 6
checkCreate "2D creation after a cube" 2 16 8 1
checkCreate "buffer creation after a cube" 0 64 1 1
for face in 0 .. 5 do checkFace 16 face (face * 1024) 0
checkFlatUpload ()
checkFace 16384 5 0x40000000 1 // 5 GiB: the offset needs its high word
checkFlatUpload ()
request upload [| 13; 0; 0; 1; 48; firstContext |] |> ignore
expectPayload "buffer upload after a cube" [| 0; 0; 0; 48; 1; 1; 0; 0; 13; 0; 48; 48 |]
let cubeReadback = request readback [| 11; cube; 16; 0; 1024; firstContext |]
check "cubes are never read back" (not (permits readback cubeReadback firstContext))

let attachHeader = request attach [| 9; 16384 |]
check "backing address reserved for host" (opcode attachHeader = 0x106 && payload 1 = 1 && payload 2 = 0 && payload 3 = 0 && payload 4 = 16384)
// The scratch still holds the attachment's entry count where detach has padding.
let detachHeader = request detachBacking [| 9; 16384; 7; 7; 7; 7 |]
check "fenced detach" (detachHeader = header 0x107 32 1 0 && payload 0 = 9 && payload 1 = 0)
check "detach fits its descriptor" (call descriptor 0 = D.submit 32 24)
check "detach needs its own reply" (call complete 0x1101 = 0)
request detachBacking [| 9 |] |> ignore
check "detach completes once" (call complete ok = 1 && call complete ok = 0)
request detachBacking [| 9 |] |> ignore
check "a refused detach is a valid reply" (call complete 0x1200 = 1)
check "detach is permitted" (permits detachBacking detachHeader 9)
check "detach cannot drop its fence" (not (permits detachBacking (header 0x107 32 0 0) 9))
for context in [legacyContext; venusContext; desktopContext; firstContext] do
    check "detach names no context" (not (permits detachBacking (header 0x107 32 1 context) context))
for bytes in [24; 40; 48] do
    check "detach has a fixed size" (not (permits detachBacking (header 0x107 bytes 1 0) 9))
for other in [attachHeader; uploadHeader; readbackHeader; header 0x102 32 1 0; header 0x203 32 0 firstContext] do
    check "nothing replaces a detach" (not (permits detachBacking other firstContext))
for op in [attach; release; bind; unbind; upload; submit; transfer] do
    check "a detach replaces nothing" (not (permits op detachHeader firstContext))
let presentResult index flushing retries status =
    Array.iteri (fun i v -> call (arg + i) v |> ignore) [| index; 2; flushing; retries |]
    call present status
check "transfer before flush" (presentResult 1 0 0 0x1100 = 65536)
check "retry before retiring" (presentResult 1 1 0 0x1201 = 262144)
check "bounded retries" (presentResult 1 1 3 0x1201 = -1)
check "retire after last flush" (presentResult 1 1 0 0x1100 = 131072)

// Independently decode the packed Venus stream, including unaligned size_t.
let venusHeader = request venusVersion [| 777 |]
check "Venus CPU timeline" (context venusHeader = 2 && flags venusHeader = 3 && size venusHeader = 84)
let words = Array.init (payload 0 / 4) (fun i -> payload (i + 2))
let bytes = Array.zeroCreate<byte> (words.Length * 4)
System.Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length)
let u32 off = System.BitConverter.ToUInt32(bytes, off)
let u64 off = System.BitConverter.ToUInt64(bytes, off)
check "reply stream command header" (u32 0 = 178u && u32 4 = 0u && u64 8 = 1UL)
check "mapped reply resource and range" (u32 16 = 777u && u64 20 = 0UL && u64 28 = 4096UL)
check "instance version out pointer and reply flag" (u32 36 = 137u && u32 40 = 1u && u64 44 = 1UL && bytes.Length = 52)
let vk13 = 0x403000
check "valid Vulkan reply" (vgpuVenusReply 137 0 1 0 vk13 = vk13)
for cmd, result, lo, hi, version in [178,0,1,0,vk13; 137,-3,1,0,vk13; 137,0,0,0,vk13; 137,0,1,1,vk13; 137,0,1,0,0] do
    check "failed or malformed reply must not advertise Vulkan" (vgpuVenusReply cmd result lo hi version = 0)

check "aligned final register" (D.registerAllowed (D.read32 3 12) 3 16)
for bad in [D.read32 4 0; D.read32 3 14; D.read32 3 16; D.acknowledge 3 2; D.queue 3; D.read32 2 65536; D.read32 4099 0] do
    check "register outside assigned slot" (not (D.registerAllowed bad 3 16))
let chain = D.submit 65536 4096
check "maximum disjoint DMA spans" (D.canSubmit chain 65536 4096 false && D.requestBytes chain = 65536 && D.responseBytes chain = 4096)
check "busy queue cannot be overwritten" (not (D.canSubmit chain 65536 4096 true))
for bad in [D.submit 0 1; D.submit 1 0; D.submit 65537 1; D.submit 1 4097; D.submit 33 24; D.submit 32 25] do
    check "descriptor must fit both grants" (not (D.canSubmit bad 32 24 false))
for head,used,len in [2,3,24; -1,-1,24; 2,2,23; 2,2,25] do
    check "wrong or truncated used descriptor" (not (D.completed head used len 24 24))
check "transfer cannot drop fence" (not (permits transfer (header 0x105 56 0 0) 1))
check "no command substitution" (not (permits upload readbackHeader 1))
check "no context substitution" (not (permits submit (header 0x207 32 1 2) 1))
// Every render context is accepted for itself alone.
let lastContext = firstContext + contextSlots - 1
let contexts = [legacyContext; desktopContext; firstContext; firstContext + 1; lastContext]
let streams = [submit, [|64; 0; 0; 0; 0|]; upload, [|5; 0; 512; 1; 512|]; readback, [|7; 2; 16; 16; 1024|]]
for op, args in streams do
    for own in contexts do
        let hdr = request op (Array.append args [|own|])
        check "render context lost" (context hdr = own && permits op hdr own)
        for other in venusContext :: contexts do
            if other <> own then check "render context substituted" (not (permits op hdr other))
    for bad in [-1; 0; venusContext; lastContext + 1; 255] do
        let hdr = request op (Array.append args [|bad|])
        check "context outside the render set" (not (permits op hdr bad))
for op in [bind; unbind] do
    let hdr = request op [|9; firstContext|]
    check "attachment names its context" (payload 0 = 9 && permits op hdr firstContext && not (permits op hdr (firstContext + 1)))
let destroyHeader = request destroyContext [|firstContext|]
check "no sibling teardown" (permits destroyContext destroyHeader firstContext && not (permits destroyContext destroyHeader desktopContext))
check "boot probe keeps its own context" (permits venusVersion venusHeader 777 && permits bind (request bind [|777; venusContext|]) venusContext)
request submit [|65504; 0; 0; 0; 0; legacyContext|] |> ignore
let submitChain = call descriptor 0
check "stream includes prefix" (D.requestBytes submitChain = 65536 && D.responseBytes submitChain = 24)
check "reject unrelated reply" (call complete 0x1101 = 0)
check "no replay after completion" (call complete ok = 0 && call descriptor 0 = 0)

let expect name actual expected = if actual <> expected then failwithf "%s: %x <> %x" name actual expected
let step result expected = expect "driver continuation" (call resume result) expected
let start op v expected = expect "driver action" (call op v) expected
let args values = Array.iteri (fun i v -> call (arg + i) v |> ignore) values
start features 0 (D.negotiate 25)
step 25 (D.interrupt 0)
step 0 (D.queue 0)
step 1 (D.finish 0)
start features 0 (D.negotiate 25)
step 25 (D.interrupt 0)
step 1 (D.queue 0)
step 32 (D.enable 0)
step 1 (D.interrupt 1)

let big = mode 8192 8192
let small = mode 1024 768
start configure 0 (command displayInfo)
args [|8192; 8192; 1|]
step displayReply (createMode big)
step 0x1201 (createMode small)
step ok (allocate small)
step 1 (command attach)
step ok (command scanout)
step ok (publish small)
step 1 (D.finish 1)
start resize big (createMode big)
step ok (allocate big)
step 1 (command attach)
step ok (command scanout)
step 0x1202 (command release)
step ok (D.finish 0)
start resize big (createMode big)
step ok (allocate big)
step 1 (command attach)
step ok (command scanout)
step ok (publish big)
step 1 (command release)
step 0x1201 (D.finish 1)
start checkDisplay 0 (D.read32 deviceConfig 0)
step 2 (D.finish 0)
start checkDisplay 0 (D.read32 deviceConfig 0)
step 1 (D.acknowledge deviceConfig 4)
step 1 (command displayInfo)
args [|0; 0; 0|]
step displayReply (D.finish 0)

start discover 1 (D.read32 deviceConfig 12)
step 3 (capability 0)
args [|2;2;64|]
step 0x1102 (getCapset 2 2)
step 0x1103 (capability 1)
args [|7;1;4096|]
step 0x1102 (capability 2)
args [|4;0;20|]
step 0x1102 (getCapset 4 0)
args [|1;1;1|]
step 0x1103 (command createContext)
step ok (command createBlob)
step ok (command bind)
step ok (command mapBlob)
step 0x1106 clearReply
step 1 (command venusVersion)
step ok readReply
args [|137;0;1;0;vk13|]
step 1 (command unmapBlob)
step ok (command unbind)
step ok (command destroyContext)
step ok (command release)
step 0x1201 (D.finish 1)
check "failed teardown hides Venus, not GL" (call version 0 = 0 && call capabilities 0 = 258)

let beginDraw () =
    args [|1|]
    start render 2 (command createContext)
    step ok (resourceCommand createResource 0)
    args [|3|]
    step ok (resourceCommand attach 0)
    step ok (resourceCommand bind 0)
    step ok (resourceCommand upload 0)
beginDraw ()
step 0 (command destroyContext)
step ok (resourceCommand release 0)
step ok (D.finish 0)
beginDraw ()
step ok (resourceCommand createResource 1)
args [|1|]
step ok (resourceCommand attach 1)
step ok (resourceCommand bind 1)
step ok (command submit)
step ok (resourceCommand readback 1)
step ok (command destroyContext)
step ok (resourceCommand release 1)
step ok (resourceCommand release 0)
step ok (D.finish 1)

// The host detaches a geometry lease inside the upload step. Encoding that command
// must not disturb the draw, and a refusal unwinds like a failed upload.
beginDraw ()
request detachBacking [|9|] |> ignore
check "detach reply inside a draw" (call complete ok = 1)
step ok (resourceCommand createResource 1)
args [|0|]
step ok (resourceCommand bind 1) // a warm lease: neither attached nor uploaded
step ok (command submit)
step ok (resourceCommand readback 1)
step ok (command destroyContext)
step ok (resourceCommand release 1)
step ok (resourceCommand release 0)
step ok (D.finish 1)
beginDraw ()
request detachBacking [|9|] |> ignore
check "refused detach inside a draw" (call complete 0x1200 = 1)
step 0 (command destroyContext)
step ok (resourceCommand release 0)
step ok (D.finish 0)
