module VkDevice

open VkAbi

// Scratch layout, relative to s. MemProps stays live for all of setup, so
// nothing below may overlap its 520 bytes.
[<Literal>]
let private MemProps = 512L // VkPhysicalDeviceMemoryProperties, ends at 1032
[<Literal>]
let private Out = 1088L // one handle or pointer, copied to its slot on success
[<Literal>]
let private Count = 1096L // uint32 in/out count
[<Literal>]
let private Reqs = 1104L // VkMemoryRequirements, 24 bytes
[<Literal>]
let private InfoA = 1152L // primary create/allocate info, up to 88 bytes
[<Literal>]
let private InfoB = 1280L // nested info, up to 48 bytes
[<Literal>]
let private Priority = 1344L // float queue priority
[<Literal>]
let private Families = 2048L // VkQueueFamilyProperties[128], ends at 5120
[<Literal>]
let private MaxFamilies = 128

[<Literal>]
let private HostVisibleCoherent = 6 // HOST_VISIBLE 2 | HOST_COHERENT 4

#if CUBE
[<Literal>]
let private InputBytes = 1216L
[<Literal>]
let private InputUsage = 16 // UNIFORM_BUFFER
[<Literal>]
let private AuxiliaryBytes = 262144L // 256 x 256 RGBA8
[<Literal>]
let private AuxiliaryUsage = 1 // TRANSFER_SRC
#else
[<Literal>]
let private InputBytes = 192L
[<Literal>]
let private InputUsage = 128 // VERTEX_BUFFER
[<Literal>]
let private AuxiliaryBytes = 12L
[<Literal>]
let private AuxiliaryUsage = 64 // INDEX_BUFFER
#endif

// Status codes: 10 instance, 11 enumerate, 12 no physical device,
// 13 no graphics family, 14 device, 15 queue.
// Buffers, from base: +0 create, +1 memory type, +2 allocate, +3 bind, +4 map.
//   Readback 16, Input 21, Auxiliary 26.
// Images, from base: +0 create, +1 memory type, +2 allocate, +3 bind, +4 view.
//   Color 31, Depth 36, Texture 41.

let private createInstance (s:int64) : int64 =
    let app = info (s + InfoB) 48L 0
    w32 (app + 44L) 4194304 // apiVersion = VK_API_VERSION_1_0
    let ci = info (s + InfoA) 64L 1
    wr (ci + 24L) app
    wr (s + Out) 0L
    let ret = int (vkCreateInstance ci 0L (s + Out))
    if ret <> 0 then 10L
    else
        wr (s + Instance) (rd (s + Out))
        0L

let private selectPhysical (s:int64) : int64 =
    wr (s + Out) 0L
    w32 (s + Count) 1
    let ret = int (vkEnumeratePhysicalDevices (rd (s + Instance)) (s + Count) (s + Out))
    // VK_INCOMPLETE (5) only means there are more devices than the one requested.
    if ret <> 0 && ret <> 5 then 11L
    elif rd32 (s + Count) = 0 || rd (s + Out) = 0L then 12L
    else
        wr (s + Physical) (rd (s + Out))
        vkGetPhysicalDeviceMemoryProperties (rd (s + Physical)) (s + MemProps)
        0L

let private selectFamily (s:int64) : int64 =
    let physical = rd (s + Physical)
    w32 (s + Count) 0
    vkGetPhysicalDeviceQueueFamilyProperties physical (s + Count) 0L
    if rd32 (s + Count) > MaxFamilies then w32 (s + Count) MaxFamilies
    vkGetPhysicalDeviceQueueFamilyProperties physical (s + Count) (s + Families)
    let count = rd32 (s + Count)
    let mutable i = 0
    let mutable found = -1
    while found < 0 && i < count do
        // 24-byte stride: queueFlags +0, queueCount +4. GRAPHICS is bit 0.
        let family = s + Families + int64 i * 24L
        if (rd32 family &&& 1) <> 0 && rd32 (family + 4L) <> 0 then found <- i
        i <- i + 1
    if found < 0 then 13L
    else
        wr (s + Family) (int64 found)
        0L

let private createDevice (s:int64) : int64 =
    w32 (s + Priority) 1065353216 // 1.0f
    let queue = info (s + InfoB) 40L 2
    w32 (queue + 20L) (int (rd (s + Family)))
    w32 (queue + 24L) 1
    wr (queue + 32L) (s + Priority)
    let ci = info (s + InfoA) 72L 3
    w32 (ci + 20L) 1
    wr (ci + 24L) queue
    wr (s + Out) 0L
    let ret = int (vkCreateDevice (rd (s + Physical)) ci 0L (s + Out))
    if ret <> 0 then 14L
    else
        wr (s + Device) (rd (s + Out))
        wr (s + Out) 0L
        vkGetDeviceQueue (rd (s + Device)) (rd (s + Family)) 0L (s + Out)
        if rd (s + Out) = 0L then 15L
        else
            wr (s + Queue) (rd (s + Out))
            0L

// First memory type allowed by typeBits that has every required property.
let private findMemoryType (s:int64) (typeBits:int) (required:int) : int =
    let count = rd32 (s + MemProps)
    let mutable i = 0
    let mutable found = -1
    while found < 0 && i < count do
        // memoryTypes begins at +4, 8-byte stride, propertyFlags first.
        let flags = rd32 (s + MemProps + 4L + int64 i * 8L)
        if (typeBits &&& (1 <<< i)) <> 0 && (flags &&& required) = required then found <- i
        i <- i + 1
    found

// Allocates for the requirements already in Reqs. Returns stage or stage + 1.
let private allocate (s:int64) (memSlot:int64) (required:int) (stage:int64) : int64 =
    let memoryType = findMemoryType s (rd32 (s + Reqs + 16L)) required
    if memoryType < 0 then stage
    else
        let ai = info (s + InfoA) 32L 5
        wr (ai + 16L) (rd (s + Reqs))
        w32 (ai + 24L) memoryType
        wr (s + Out) 0L
        let ret = int (vkAllocateMemory (rd (s + Device)) ai 0L (s + Out))
        if ret <> 0 then stage + 1L
        else
            wr (s + memSlot) (rd (s + Out))
            0L

// Creates, backs and maps a buffer. On success the mapped pointer is in Out.
let private createBuffer (s:int64) (slot:int64) (memSlot:int64) (size:int64) (usage:int) (stage:int64) : int64 =
    let device = rd (s + Device)
    let ci = info (s + InfoA) 56L 12
    wr (ci + 24L) size
    w32 (ci + 32L) usage
    wr (s + Out) 0L
    let created = int (vkCreateBuffer device ci 0L (s + Out))
    if created <> 0 then stage
    else
        wr (s + slot) (rd (s + Out))
        vkGetBufferMemoryRequirements device (rd (s + slot)) (s + Reqs)
        let allocated = allocate s memSlot HostVisibleCoherent (stage + 1L)
        if allocated <> 0L then allocated
        else
            let bound = int (vkBindBufferMemory device (rd (s + slot)) (rd (s + memSlot)) 0L)
            if bound <> 0 then stage + 3L
            else
                wr (s + Out) 0L
                let mapped = int (vkMapMemory device (rd (s + memSlot)) 0L size 0L (s + Out))
                if mapped <> 0 then stage + 4L else 0L

// Requires the view slot to follow the memory slot, which follows the image slot.
let private createView (s:int64) (slot:int64) (format:int) (aspect:int) (stage:int64) : int64 =
    let ci = info (s + InfoA) 80L 15
    wr (ci + 24L) (rd (s + slot))
    w32 (ci + 32L) 1 // VK_IMAGE_VIEW_TYPE_2D
    w32 (ci + 36L) format
    // +40..55 stay zero: identity component swizzle.
    w32 (ci + 56L) aspect
    w32 (ci + 64L) 1 // levelCount
    w32 (ci + 72L) 1 // layerCount
    wr (s + Out) 0L
    let ret = int (vkCreateImageView (rd (s + Device)) ci 0L (s + Out))
    if ret <> 0 then stage
    else
        wr (s + slot + 16L) (rd (s + Out))
        0L

// Creates and backs a 2D image; memory goes in slot + 8.
let private createImage (s:int64) (slot:int64) (width:int) (height:int) (format:int) (usage:int) (stage:int64) : int64 =
    let device = rd (s + Device)
    let ci = info (s + InfoA) 88L 14
    w32 (ci + 20L) 1 // VK_IMAGE_TYPE_2D
    w32 (ci + 24L) format
    w32 (ci + 28L) width
    w32 (ci + 32L) height
    w32 (ci + 36L) 1 // depth
    w32 (ci + 40L) 1 // mipLevels
    w32 (ci + 44L) 1 // arrayLayers
    w32 (ci + 48L) 1 // samples
    // +52 tiling OPTIMAL, +60 sharing EXCLUSIVE, +80 layout UNDEFINED are zero.
    w32 (ci + 56L) usage
    wr (s + Out) 0L
    let created = int (vkCreateImage device ci 0L (s + Out))
    if created <> 0 then stage
    else
        wr (s + slot) (rd (s + Out))
        vkGetImageMemoryRequirements device (rd (s + slot)) (s + Reqs)
        let allocated = allocate s (slot + 8L) 0 (stage + 1L)
        if allocated <> 0L then allocated
        else
            let bound = int (vkBindImageMemory device (rd (s + slot)) (rd (s + slot + 8L)) 0L)
            if bound <> 0 then stage + 3L else 0L

let private createBuffers (s:int64) (assets:int64) : int64 =
    let mutable status = createBuffer s Readback ReadbackMem ColorBytes 2 16L // TRANSFER_DST
    if status = 0L then
        wr (s + ReadbackPtr) (rd (s + Out))
        status <- createBuffer s Input InputMem InputBytes InputUsage 21L
    if status = 0L then
        wr (s + InputPtr) (rd (s + Out))
        copy (rd (s + InputPtr)) (assets + rd (assets + 32L)) InputBytes
        status <- createBuffer s Auxiliary AuxiliaryMem AuxiliaryBytes AuxiliaryUsage 26L
    if status = 0L then
        copy (rd (s + Out)) (assets + rd (assets + 40L)) AuxiliaryBytes
        vkUnmapMemory (rd (s + Device)) (rd (s + AuxiliaryMem))
    status

let private createImages (s:int64) : int64 =
    // B8G8R8A8_UNORM, TRANSFER_SRC 1 | COLOR_ATTACHMENT 16, aspect COLOR
    let mutable status = createImage s Color Width Height 44 17 31L
    if status = 0L then status <- createView s Color 44 1 35L
    // D32_SFLOAT, DEPTH_STENCIL_ATTACHMENT, aspect DEPTH
    if status = 0L then status <- createImage s Depth Width Height 126 32 36L
    if status = 0L then status <- createView s Depth 126 2 40L
#if CUBE
    // R8G8B8A8_UNORM, TRANSFER_DST 2 | SAMPLED 4, aspect COLOR
    if status = 0L then status <- createImage s Texture 256 256 37 6 41L
    if status = 0L then status <- createView s Texture 37 1 45L
#endif
    status

// Returns 0L or the first failing status code. After a failure the caller must
// still call release, which frees whatever was created.
let setup (s:int64) (assets:int64) : int64 =
    let mutable status = createInstance s
    if status = 0L then status <- selectPhysical s
    if status = 0L then status <- selectFamily s
    if status = 0L then status <- createDevice s
    if status = 0L then status <- createBuffers s assets
    if status = 0L then status <- createImages s
    status

let private releaseMapping (s:int64) (memSlot:int64) (ptrSlot:int64) : unit =
    if rd (s + ptrSlot) <> 0L then
        vkUnmapMemory (rd (s + Device)) (rd (s + memSlot))
        wr (s + ptrSlot) 0L

let private releaseBuffer (s:int64) (slot:int64) (memSlot:int64) : unit =
    let device = rd (s + Device)
    if rd (s + slot) <> 0L then
        vkDestroyBuffer device (rd (s + slot)) 0L
        wr (s + slot) 0L
    if rd (s + memSlot) <> 0L then
        vkFreeMemory device (rd (s + memSlot)) 0L
        wr (s + memSlot) 0L

// Image, memory and view occupy slot, slot + 8 and slot + 16.
let private releaseImage (s:int64) (slot:int64) : unit =
    let device = rd (s + Device)
    if rd (s + slot + 16L) <> 0L then
        vkDestroyImageView device (rd (s + slot + 16L)) 0L
        wr (s + slot + 16L) 0L
    if rd (s + slot) <> 0L then
        vkDestroyImage device (rd (s + slot)) 0L
        wr (s + slot) 0L
    if rd (s + slot + 8L) <> 0L then
        vkFreeMemory device (rd (s + slot + 8L)) 0L
        wr (s + slot + 8L) 0L

// The GPU must be idle and every other module's device objects already destroyed.
let release (s:int64) : unit =
    if rd (s + Device) <> 0L then
#if CUBE
        releaseImage s Texture
#endif
        releaseImage s Depth
        releaseImage s Color
        releaseMapping s InputMem InputPtr
        releaseMapping s ReadbackMem ReadbackPtr
        releaseBuffer s Auxiliary AuxiliaryMem
        releaseBuffer s Input InputMem
        releaseBuffer s Readback ReadbackMem
        vkDestroyDevice (rd (s + Device)) 0L
        wr (s + Device) 0L
        wr (s + Queue) 0L
    if rd (s + Instance) <> 0L then
        vkDestroyInstance (rd (s + Instance)) 0L
        wr (s + Instance) 0L
        wr (s + Physical) 0L
        wr (s + Family) 0L
