// dotnet fsi --define:HOST_TEST scripts/test_gpu_virtio_3d.fsx
#load "../os/gpu_virtio.fs"

open GpuVirtio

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

// Independently decode the packed Venus stream, including unaligned size_t.
let words = vgpuVenusVersionWords 777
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
