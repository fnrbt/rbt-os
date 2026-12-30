module VulkanMemory

open EnvironmentRuntime
open VulkanCore

// Buffers live in the exclusive host-visible arena (memory type 0). Images bind
// device-local memory (type 1), and what backs them depends on the format:
//   BGRA8 color    a render target, created when memory is bound
//   RGBA8 sampled  a texture, created by each upload
//   D32 depth      nothing here; the pass's render target supplies depth storage
// Both types reserve from one heap of `capacity` bytes. Each bound image is
// covered by its own range of a live type 1 allocation, so images stay in budget.

// A bound resource names its memory by handle. Handles are never reused, so a
// freed allocation can not be mistaken for a later one at the same address.
type Buffer =
    { BufferId: int64
      Size: int64
      Usage: int
      mutable BufferMemory: int64
      mutable BufferOffset: int64 }

type Image =
    { ImageId: int64
      Format: int
      Width: int
      Height: int
      Usage: int
      mutable Layout: int
      // Ticket of the submission that last cleared or drew color here; zero while
      // the contents are undefined. Layout transitions that keep contents keep it.
      mutable LastWrite: int64
      mutable ImageMemory: int64
      mutable ImageOffset: int64
      mutable Backing: EnvGraphics.Target option
      mutable Texels: EnvGraphics.Texture option }

type Allocation =
    { AllocationId: int64
      MemoryType: int
      Bytes: int64
      Reserved: int64
      Address: int64
      mutable Mapped: bool }

let tableSize : int = 128
let alignment : int64 = 64L
let hostMemory : int = 0
let deviceMemory : int = 1
// TRANSFER_SRC | TRANSFER_DST | UNIFORM_BUFFER | INDEX_BUFFER | VERTEX_BUFFER
let bufferUsageMask : int = 211

let colorFormat : int = 44 // B8G8R8A8_UNORM
let sampledFormat : int = 37 // R8G8B8A8_UNORM
let depthFormat : int = 126 // D32_SFLOAT

let emptyBuffers (count: int) : Buffer option[] =
    let table : Buffer option[] = Array.zeroCreate count
    for i in 0 .. count - 1 do
        table.[i] <- None
    table

let emptyImages (count: int) : Image option[] =
    let table : Image option[] = Array.zeroCreate count
    for i in 0 .. count - 1 do
        table.[i] <- None
    table

let emptyAllocations (count: int) : Allocation option[] =
    let table : Allocation option[] = Array.zeroCreate count
    for i in 0 .. count - 1 do
        table.[i] <- None
    table

let buffers : Buffer option[] = emptyBuffers tableSize
let images : Image option[] = emptyImages tableSize
let allocations : Allocation option[] = emptyAllocations tableSize

// Slot lookups return -1 when nothing matches.

let bufferSlot (id: int64) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match buffers.[i] with
        | Some buffer -> if buffer.BufferId = id then found <- i
        | None -> ()
    found

let freeBufferSlot (_unused: unit) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match buffers.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let imageSlot (id: int64) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match images.[i] with
        | Some image -> if image.ImageId = id then found <- i
        | None -> ()
    found

let freeImageSlot (_unused: unit) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match images.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let allocationSlot (id: int64) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match allocations.[i] with
        | Some allocation -> if allocation.AllocationId = id then found <- i
        | None -> ()
    found

let freeAllocationSlot (_unused: unit) : int =
    let mutable found : int = -1
    for i in 0 .. tableSize - 1 do
        match allocations.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let getBuffer (id: int64) : Buffer option =
    let slot : int = bufferSlot id
    if slot < 0 then None else buffers.[slot]

let getImage (id: int64) : Image option =
    let slot : int = imageSlot id
    if slot < 0 then None else images.[slot]

let getAllocation (id: int64) : Allocation option =
    let slot : int = allocationSlot id
    if slot < 0 then None else allocations.[slot]

// Callers bound the size first, so rounding up can not overflow.
let alignUp (value: int64) : int64 =
    let remainder : int64 = value % alignment
    if remainder = 0L then value else value + (alignment - remainder)

// Every supported image format has four-byte texels.
let imageBytes (width: int) (height: int) : int64 =
    alignUp ((int64 width) * (int64 height) * 4L)

// True when [offset, offset + bytes) is a non-empty range inside size.
let rangeFits (offset: int64) (bytes: int64) (size: int64) : bool =
    offset >= 0L && bytes > 0L && offset <= size && bytes <= size - offset

// Address of a live buffer range, or 0 if it is unbound, stale or out of range.
let bufferAddress (buf: Buffer) (offset: int64) (bytes: int64) : int64 =
    if not (rangeFits offset bytes buf.Size) then 0L
    else
        match getAllocation buf.BufferMemory with
        | Some allocation -> allocation.Address + buf.BufferOffset + offset
        | None -> 0L

let target (img: Image) : EnvGraphics.Target option =
    match getAllocation img.ImageMemory with
    | Some _ -> img.Backing
    | None -> None

// True while an image is live and its memory is too. Destroying an image clears
// its memory handle, so records still held by callers fail here as well. A color
// image must also still have its target, which a failed free may have released.
let imageBound (img: Image) : bool =
    match getAllocation img.ImageMemory with
    | None -> false
    | Some _ ->
        if img.Format = colorFormat then
            match img.Backing with
            | Some _ -> true
            | None -> false
        else true

// The uploaded texture of a live sampled image, or None before its first upload.
let sampledTexture (img: Image) : EnvGraphics.Texture option =
    if img.Format = sampledFormat && imageBound img then img.Texels else None

// The renderer is entered only through the functions below, with busy held.

let createBacking (width: int) (height: int) : EnvGraphics.Target option =
    busy <- true
    let created : EnvGraphics.Target option = EnvGraphics.create width height
    busy <- false
    created

// A failed release means the renderer can no longer be trusted: the device is lost.
let destroyBacking (backing: EnvGraphics.Target) : bool =
    busy <- true
    let released : bool = EnvGraphics.destroy backing
    if not released then lost <- true
    busy <- false
    released

// Releases an image's texture. The caller holds busy. On failure the device is
// lost and the image keeps the texture, so it stays tracked for a later retry.
let releaseTexels (image: Image) : bool =
    match image.Texels with
    | None -> true
    | Some live ->
        if EnvGraphics.destroyTexture live then
            image.Texels <- None
            true
        else
            lost <- true
            false

// Replaces a sampled image's contents with tightly packed RGBA8 texels, read once
// from address during the call. Runs only inside a submission, which already holds
// busy and must keep holding it afterwards. The old texture is released first so
// the image never exceeds its reservation; if creation then fails, the image has
// no contents until another upload succeeds.
let uploadTexture (img: Image) (address: int64) : bool =
    if not busy || lost || address = 0L then false
    elif img.Format <> sampledFormat then false // its usage always includes TRANSFER_DST
    elif not (imageBound img) then false
    elif not (releaseTexels img) then false
    else
        // Clamp to edge on both axes, linear minification and magnification.
        match EnvGraphics.texture img.Width img.Height address false false true true with
        | Some created ->
            img.Texels <- Some created
            true
        | None -> false

// Releases an image's target or texture. On failure the image keeps it, so the
// resource stays tracked and a later destroy or free can retry.
let releaseImage (image: Image) : bool =
    match image.Backing with
    | Some live ->
        if destroyBacking live then
            image.Backing <- None
            image.LastWrite <- 0L
            true
        else false
    | None ->
        busy <- true
        let released : bool = releaseTexels image
        busy <- false
        released

// Releases every image covered by an allocation, stopping at the first failure.
let releaseImagesIn (memory: int64) : bool =
    let mutable released : bool = true
    let mutable i : int = 0
    while released && i < tableSize do
        match images.[i] with
        | Some image ->
            if image.ImageMemory = memory then released <- releaseImage image
        | None -> ()
        i <- i + 1
    released

// True when a range of an allocation already belongs to a bound image. Every image
// has separate storage, so aliased images could neither share contents nor stay
// inside the reservation.
let imageRangeUsed (memory: int64) (offset: int64) (bytes: int64) : bool =
    let mutable used : bool = false
    for i in 0 .. tableSize - 1 do
        match images.[i] with
        | Some image ->
            if image.ImageMemory = memory
               && offset < image.ImageOffset + imageBytes image.Width image.Height
               && image.ImageOffset < offset + bytes then
                used <- true
        | None -> ()
    used

// First-fit search of the arena. Returns an aligned address, or 0 if no gap fits.
// Each overlap moves the candidate to the end of that block, so it only advances.
let findArena (reserved: int64) : int64 =
    if arena = 0L then 0L
    else
        let limit : int64 = arena + capacity
        let mutable candidate : int64 = alignUp arena
        let mutable searching : bool = true
        while searching do
            searching <- false
            for i in 0 .. tableSize - 1 do
                match allocations.[i] with
                | Some allocation ->
                    if allocation.MemoryType = hostMemory
                       && candidate < allocation.Address + allocation.Reserved
                       && allocation.Address < candidate + reserved then
                        candidate <- allocation.Address + allocation.Reserved
                        searching <- true
                | None -> ()
        if candidate > limit || reserved > limit - candidate then 0L else candidate

// Bytes of the shared heap not reserved by live allocations of either type.
let heapRemaining (_unused: unit) : int64 =
    let mutable remaining : int64 = capacity
    for i in 0 .. tableSize - 1 do
        match allocations.[i] with
        | Some allocation -> remaining <- remaining - allocation.Reserved
        | None -> ()
    remaining

// Checks shared by every creating entry point; 0 means the call may proceed.
let checkCreate (device: int64) (info: int64) (stype: int) (allocator: int64) (output: int64) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif info = 0L || output = 0L then -3L
    elif not (header info stype) then -3L
    elif allocator <> 0L then -8L
    else 0L

let writeRequirements (output: int64) (size: int64) (typeBits: int) : unit =
    wp output 0 size
    wp output 8 alignment
    w output 16 typeBits

// ---------------------------------------------------------------- buffers

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateBuffer")>]
let vkCreateBuffer (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status : int64 = checkCreate device info 12 allocator output
    if status <> 0L then status
    else
        let flags : int = r info 16
        let size : int64 = p info 24
        let usage : int = r info 32
        let sharing : int = r info 36
        if flags <> 0 || sharing <> 0 then -8L
        elif usage = 0 || size = 0L then -3L
        elif (usage &&& bufferUsageMask) <> usage then -8L
        elif size < 0L || size > capacity then -2L
        else
            let slot : int = freeBufferSlot ()
            if slot < 0 then -1L
            else
                let id : int64 = fresh ()
                let buffer : Buffer =
                    { BufferId = id
                      Size = size
                      Usage = usage
                      BufferMemory = 0L
                      BufferOffset = 0L }
                buffers.[slot] <- Some buffer
                own ()
                wp output 0 id
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyBuffer")>]
let vkDestroyBuffer (device: int64) (handle: int64) (allocator: int64) : int64 =
    if validDevice device && allocator = 0L && not busy then
        let slot : int = bufferSlot handle
        if slot >= 0 then
            match buffers.[slot] with
            | Some buffer ->
                // Invalidate records still held by callers.
                buffer.BufferMemory <- 0L
                buffers.[slot] <- None
                drop ()
            | None -> ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetBufferMemoryRequirements")>]
let vkGetBufferMemoryRequirements (device: int64) (handle: int64) (output: int64) : int64 =
    if output <> 0L then
        if validDevice device then
            match getBuffer handle with
            | Some buffer -> writeRequirements output (alignUp buffer.Size) 1
            | None -> writeRequirements output 0L 0
        else writeRequirements output 0L 0
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkBindBufferMemory")>]
let vkBindBufferMemory (device: int64) (handle: int64) (memory: int64) (offset: int64) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif busy then -3L
    else
        match getBuffer handle with
        | None -> -3L
        | Some buffer ->
            match getAllocation memory with
            | None -> -3L
            | Some allocation ->
                if buffer.BufferMemory <> 0L then -3L
                elif allocation.MemoryType <> hostMemory then -3L
                elif offset % alignment <> 0L then -3L
                elif not (rangeFits offset (alignUp buffer.Size) allocation.Bytes) then -3L
                else
                    buffer.BufferOffset <- offset
                    buffer.BufferMemory <- memory
                    0L

// ----------------------------------------------------------------- images

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateImage")>]
let vkCreateImage (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status : int64 = checkCreate device info 14 allocator output
    if status <> 0L then status
    else
        let flags : int = r info 16
        let imageType : int = r info 20
        let format : int = r info 24
        let width : int = r info 28
        let height : int = r info 32
        let depth : int = r info 36
        let mipLevels : int = r info 40
        let arrayLayers : int = r info 44
        let samples : int = r info 48
        let tiling : int = r info 52
        let usage : int = r info 56
        let sharing : int = r info 60
        let initialLayout : int = r info 80
        if format <> colorFormat && format <> sampledFormat && format <> depthFormat then -11L
        elif flags <> 0 || imageType <> 1 || tiling <> 0 || sharing <> 0 then -8L
        elif depth <> 1 || mipLevels <> 1 || arrayLayers <> 1 || samples <> 1 then -8L
        elif initialLayout <> 0 then -8L
        elif usage = 0 || width = 0 || height = 0 then -3L
        elif not (VulkanProperties.supportsUsage format usage) then -8L
        elif width < 0 || height < 0 || width > maxDim () || height > maxDim () then -8L
        else
            let slot : int = freeImageSlot ()
            if slot < 0 then -1L
            else
                let id : int64 = fresh ()
                let image : Image =
                    { ImageId = id
                      Format = format
                      Width = width
                      Height = height
                      Usage = usage
                      Layout = 0
                      LastWrite = 0L
                      ImageMemory = 0L
                      ImageOffset = 0L
                      Backing = None
                      Texels = None }
                images.[slot] <- Some image
                own ()
                wp output 0 id
                0L

// If its storage can not be released the device is lost and the image stays live,
// which also keeps the device from being destroyed around it.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyImage")>]
let vkDestroyImage (device: int64) (handle: int64) (allocator: int64) : int64 =
    if validDevice device && allocator = 0L && not busy then
        let slot : int = imageSlot handle
        if slot >= 0 then
            match images.[slot] with
            | Some image ->
                if releaseImage image then
                    // Invalidate records still held by callers.
                    image.ImageMemory <- 0L
                    images.[slot] <- None
                    drop ()
            | None -> ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkGetImageMemoryRequirements")>]
let vkGetImageMemoryRequirements (device: int64) (handle: int64) (output: int64) : int64 =
    if output <> 0L then
        if validDevice device then
            match getImage handle with
            | Some image -> writeRequirements output (imageBytes image.Width image.Height) 2
            | None -> writeRequirements output 0L 0
        else writeRequirements output 0L 0
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkBindImageMemory")>]
let vkBindImageMemory (device: int64) (handle: int64) (memory: int64) (offset: int64) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif busy then -3L
    else
        match getImage handle with
        | None -> -3L
        | Some image ->
            match getAllocation memory with
            | None -> -3L
            | Some allocation ->
                if image.ImageMemory <> 0L then -3L
                elif allocation.MemoryType <> deviceMemory then -3L
                elif offset % alignment <> 0L then -3L
                elif not (rangeFits offset (imageBytes image.Width image.Height) allocation.Bytes) then -3L
                elif imageRangeUsed memory offset (imageBytes image.Width image.Height) then -8L
                elif image.Format <> colorFormat then
                    // Depth and sampled images only reserve their range here.
                    image.ImageOffset <- offset
                    image.ImageMemory <- memory
                    0L
                else
                    match createBacking image.Width image.Height with
                    | None -> -2L
                    | Some created ->
                        image.Backing <- Some created
                        image.ImageOffset <- offset
                        image.ImageMemory <- memory
                        0L

// ----------------------------------------------------------------- memory

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkAllocateMemory")>]
let vkAllocateMemory (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status : int64 = checkCreate device info 5 allocator output
    if status <> 0L then status
    else
        let bytes : int64 = p info 16
        let memoryType : int = r info 24
        if memoryType <> hostMemory && memoryType <> deviceMemory then -3L
        elif bytes = 0L then -3L
        elif bytes < 0L || bytes > capacity then -2L
        elif alignUp bytes > heapRemaining () then -2L
        else
            let slot : int = freeAllocationSlot ()
            if slot < 0 then -10L // VK_ERROR_TOO_MANY_OBJECTS
            else
                let reserved : int64 = alignUp bytes
                // Device-local memory has no host address; images own its backing.
                let address : int64 = if memoryType = hostMemory then findArena reserved else 0L
                if memoryType = hostMemory && address = 0L then -2L
                else
                    let id : int64 = fresh ()
                    let allocation : Allocation =
                        { AllocationId = id
                          MemoryType = memoryType
                          Bytes = bytes
                          Reserved = reserved
                          Address = address
                          Mapped = false }
                    allocations.[slot] <- Some allocation
                    own ()
                    wp output 0 id
                    0L

// Freeing implicitly unmaps. Resources still bound to this memory become unusable
// because their handle lookup fails; they remain valid to destroy. Targets and
// textures are released first so the heap never regains bytes that the renderer still holds; if
// one can not be released the device is lost and the reservation stays.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkFreeMemory")>]
let vkFreeMemory (device: int64) (memory: int64) (allocator: int64) : int64 =
    if validDevice device && allocator = 0L && not busy then
        let slot : int = allocationSlot memory
        if slot >= 0 then
            if releaseImagesIn memory then
                allocations.[slot] <- None
                drop ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkMapMemory")>]
let vkMapMemory (device: int64) (memory: int64) (offset: int64) (size: int64) (flags: int64) (output: int64) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif output = 0L || (int flags) <> 0 then -5L
    else
        match getAllocation memory with
        | None -> -5L
        | Some allocation ->
            if allocation.MemoryType <> hostMemory || allocation.Mapped then -5L
            else
                // VK_WHOLE_SIZE (all bits set) maps from offset to the end.
                let bytes : int64 = if size = -1L then allocation.Bytes - offset else size
                if offset < 0L || not (rangeFits offset bytes allocation.Bytes) then -5L
                else
                    allocation.Mapped <- true
                    wp output 0 (allocation.Address + offset)
                    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkUnmapMemory")>]
let vkUnmapMemory (device: int64) (memory: int64) : int64 =
    if validDevice device then
        match getAllocation memory with
        | Some allocation -> allocation.Mapped <- false
        | None -> ()
    0L
