/// Vulkan 1.0 samplers, descriptor set layouts, descriptor pools and sets.
///
/// One set shape is supported: binding 0 is a vertex-stage uniform buffer and
/// binding 1 a fragment-stage combined image sampler, one descriptor each.
/// Structure offsets are the Khronos LP64 layouts. Nothing here enters the
/// renderer: sets hold handles, which are resolved again at every use.
module VulkanDescriptors

open EnvironmentRuntime
open VulkanCore

/// A binding is usable only while its Ready flag is set. A rejected update clears
/// the flag, and only a later valid update of that binding sets it again.
type Descriptor =
    { SetId: int64
      SetPool: int64
      mutable Allocated: bool
      mutable UniformReady: bool
      mutable UniformBuffer: int64
      mutable UniformOffset: int64
      mutable UniformRange: int64
      mutable SampledReady: bool
      mutable SampledSampler: int64
      mutable SampledView: int64
      mutable SampledLayout: int }

/// Remaining budgets. Releasing a set returns what it took.
type DescriptorPool =
    { PoolId: int64
      FreesSets: bool
      mutable SetsLeft: int64
      mutable UniformsLeft: int64
      mutable SampledLeft: int64 }

let tableSize: int = 128

let typeCombinedSampler: int = 1
let typeUniformBuffer: int = 6
let stageVertex: int = 1
let stageFragment: int = 16

let layoutGeneral: int = 1
let layoutShaderRead: int = 5
let formatRgba8: int = 37
let imageUsageSampled: int = 4
let bufferUsageUniform: int = 16

let uniformAlignment: int64 = 16L
/// Largest dynamic vertex-stage uniform block the renderer accepts. It bounds
/// every descriptor range, including one resolved from VK_WHOLE_SIZE.
let maxUniformBytes: int64 = 4096L

let newPools (count: int) : DescriptorPool option array =
    let entries: DescriptorPool option array = Array.zeroCreate<DescriptorPool option> count
    for i in 0 .. count - 1 do
        entries.[i] <- None
    entries

let newSets (count: int) : Descriptor option array =
    let entries: Descriptor option array = Array.zeroCreate<Descriptor option> count
    for i in 0 .. count - 1 do
        entries.[i] <- None
    entries

// Every accepted sampler is identical, and so is every accepted set layout, so a
// handle is the whole state of either. A zero ID marks a free slot.
let samplerIds: int64 array = Array.zeroCreate<int64> tableSize
let layoutIds: int64 array = Array.zeroCreate<int64> tableSize
let pools: DescriptorPool option array = newPools tableSize
let sets: Descriptor option array = newSets tableSize

// ---------------------------------------------------------------------------
// Tables. Slot lookups return -1 when nothing matches.
// ---------------------------------------------------------------------------

/// Slot holding exactly this value. Passing 0L finds a free slot.
let slotOf (ids: int64 array) (value: int64) : int =
    let mutable found: int = -1
    let mutable i: int = 0
    while found < 0 && i < tableSize do
        if ids.[i] = value then found <- i
        i <- i + 1
    found

let liveSlot (ids: int64 array) (id: int64) : int =
    if id = 0L then -1 else slotOf ids id

let poolSlot (id: int64) : int =
    let mutable found: int = -1
    for i in 0 .. tableSize - 1 do
        match pools.[i] with
        | Some pool -> if pool.PoolId = id then found <- i
        | None -> ()
    found

let freePoolSlot () : int =
    let mutable found: int = -1
    for i in 0 .. tableSize - 1 do
        match pools.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let setSlot (id: int64) : int =
    let mutable found: int = -1
    for i in 0 .. tableSize - 1 do
        match sets.[i] with
        | Some set -> if set.SetId = id then found <- i
        | None -> ()
    found

let freeSetSlot () : int =
    let mutable found: int = -1
    for i in 0 .. tableSize - 1 do
        match sets.[i] with
        | Some _ -> ()
        | None -> if found < 0 then found <- i
    found

let freeSetCount () : int =
    let mutable count: int = 0
    for i in 0 .. tableSize - 1 do
        match sets.[i] with
        | Some _ -> ()
        | None -> count <- count + 1
    count

let getPool (id: int64) : DescriptorPool option =
    let slot: int = poolSlot id
    if slot < 0 then None else pools.[slot]

let getSet (id: int64) : Descriptor option =
    let slot: int = setSlot id
    if slot < 0 then None else sets.[slot]

let samplerValid (id: int64) : bool =
    liveSlot samplerIds id >= 0

/// All live layouts are compatible, so liveness is the only question.
let layoutValid (id: int64) : bool =
    liveSlot layoutIds id >= 0

// ---------------------------------------------------------------------------
// Shared checks
// ---------------------------------------------------------------------------

/// Checks shared by every create call; 0 means the call may proceed.
let checkCreate (device: int64) (info: int64) (stype: int) (allocator: int64) (output: int64) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif busy then -3L
    elif info = 0L || output = 0L then -3L
    elif not (header info stype) then -3L
    elif allocator <> 0L then -8L
    else 0L

/// Objects stay live if destruction races native work or passes callbacks,
/// which no object here can have been created with.
let canDestroy (device: int64) (allocator: int64) : bool =
    validDevice device && not busy && allocator = 0L

/// Value of a uint32_t field.
let unsigned (value: int) : int64 =
    int64 value &&& 0xFFFFFFFFL

/// IEEE-754 single zero of either sign.
let floatIsZero (bits: int) : bool =
    (bits &&& 0x7FFFFFFF) = 0

/// Finite IEEE-754 single that is not below zero.
let floatIsNonNegative (bits: int) : bool =
    floatIsZero bits || (bits > 0 && bits <= 0x7F7FFFFF)

/// Store a new handle in a free slot of an ID table.
let storeId (ids: int64 array) (output: int64) : int64 =
    let slot: int = slotOf ids 0L
    if slot < 0 then -1L
    else
        let id: int64 = fresh ()
        ids.[slot] <- id
        own ()
        wp output 0 id
        0L

let removeId (ids: int64 array) (id: int64) : unit =
    let slot: int = liveSlot ids id
    if slot >= 0 then
        ids.[slot] <- 0L
        drop ()

// ---------------------------------------------------------------------------
// Resolution. Runs at submission, possibly while the caller holds busy.
// ---------------------------------------------------------------------------

/// Bytes covered by a uniform range of a live buffer, or 0 if it is unusable.
let uniformBytes (buffer: VulkanMemory.Buffer) (offset: int64) (range: int64) : int64 =
    if (buffer.Usage &&& bufferUsageUniform) = 0 then 0L
    elif offset < 0L || offset >= buffer.Size || offset % uniformAlignment <> 0L then 0L
    else
        // VK_WHOLE_SIZE (all bits set) runs from offset to the end. A result over
        // maxUniformBytes is rejected, not truncated.
        let bytes: int64 = if range = -1L then buffer.Size - offset else range
        if bytes <= 0L || bytes > maxUniformBytes || bytes % 4L <> 0L then 0L
        elif VulkanMemory.bufferAddress buffer offset bytes = 0L then 0L
        else bytes

/// Bytes of the set's live uniform range, or 0.
let resolvedBytes (d: Descriptor) : int64 =
    if not d.Allocated || not d.UniformReady then 0L
    else
        match VulkanMemory.getBuffer d.UniformBuffer with
        | None -> 0L
        | Some buffer -> uniformBytes buffer d.UniformOffset d.UniformRange

/// 32-bit words in the set's live uniform range, or 0 if it can not be read.
let uniformWords (d: Descriptor) : int =
    int (resolvedBytes d / 4L)

/// Current address of the set's uniform range, or 0 if it can not be read.
let uniformAddress (d: Descriptor) : int64 =
    let bytes: int64 = resolvedBytes d
    if bytes = 0L then 0L
    else
        match VulkanMemory.getBuffer d.UniformBuffer with
        | None -> 0L
        | Some buffer -> VulkanMemory.bufferAddress buffer d.UniformOffset bytes

/// Image behind a live sampler and view that can be sampled in the given layout.
let sampledImage (sampler: int64) (view: int64) (layout: int) : VulkanMemory.Image option =
    if not (samplerValid sampler) then None
    elif layout <> layoutShaderRead && layout <> layoutGeneral then None
    else
        match VulkanPass.viewImage view with
        | None -> None
        | Some image ->
            if image.Format <> formatRgba8 then None
            elif (image.Usage &&& imageUsageSampled) = 0 then None
            elif not (VulkanMemory.imageBound image) then None
            else Some image

/// Texture of the set's live image, which must now be in the layout the
/// descriptor was written with.
let sampled (d: Descriptor) : EnvGraphics.Texture option =
    if not d.Allocated || not d.SampledReady then None
    else
        match sampledImage d.SampledSampler d.SampledView d.SampledLayout with
        | None -> None
        | Some image ->
            if image.Layout <> d.SampledLayout then None
            else VulkanMemory.sampledTexture image

// ---------------------------------------------------------------------------
// Samplers
// ---------------------------------------------------------------------------

/// Linear filtering with clamp-to-edge addressing. Images have a single level, so
/// level 0 is sampled for either mipmap mode and any maximum LOD.
let samplerSupported (info: int64) : bool =
    let mipmapMode: int = r info 28
    r info 16 = 0
    && r info 20 = 1
    && r info 24 = 1
    && (mipmapMode = 0 || mipmapMode = 1)
    && r info 32 = 2
    && r info 36 = 2
    && r info 40 = 2
    && floatIsZero (r info 44)
    && r info 48 = 0
    && r info 56 = 0
    && floatIsZero (r info 64)
    && floatIsNonNegative (r info 68)
    && r info 72 = 0
    && r info 76 = 0

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateSampler")>]
let vkCreateSampler (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status: int64 = checkCreate device info 31 allocator output
    if status <> 0L then status
    elif not (samplerSupported info) then -8L
    else storeId samplerIds output

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroySampler")>]
let vkDestroySampler (device: int64) (sampler: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then removeId samplerIds sampler
    0L

// ---------------------------------------------------------------------------
// Descriptor set layouts
// ---------------------------------------------------------------------------

/// Descriptor type of a supported binding, or -1.
let bindingType (binding: int) : int =
    if binding = 0 then typeUniformBuffer
    elif binding = 1 then typeCombinedSampler
    else -1

/// pImmutableSamplers is ignored by Vulkan for uniform buffers.
let bindingSupported (entry: int64) : bool =
    let binding: int = r entry 0
    if binding <> 0 && binding <> 1 then false
    elif r entry 4 <> bindingType binding || r entry 8 <> 1 then false
    elif binding = 0 then r entry 12 = stageVertex
    else r entry 12 = stageFragment && p entry 16 = 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateDescriptorSetLayout")>]
let vkCreateDescriptorSetLayout (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status: int64 = checkCreate device info 32 allocator output
    if status <> 0L then status
    elif r info 16 <> 0 || r info 20 <> 2 then -8L
    else
        let first: int64 = p info 24
        let second: int64 = first + 24L
        if first = 0L then -3L
        elif not (bindingSupported first) || not (bindingSupported second) then -8L
        elif r first 0 = r second 0 then -3L
        else storeId layoutIds output

/// Sets do not refer to their layout, so it may be destroyed before them.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyDescriptorSetLayout")>]
let vkDestroyDescriptorSetLayout (device: int64) (layout: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then removeId layoutIds layout
    0L

// ---------------------------------------------------------------------------
// Descriptor pools
// ---------------------------------------------------------------------------

let checkPoolSizes (count: int) (sizes: int64) : int64 =
    if count = 0 then 0L
    elif count < 0 || count > tableSize then -8L
    elif sizes = 0L then -3L
    else
        let mutable result: int64 = 0L
        let mutable i: int = 0
        while result = 0L && i < count do
            let entry: int64 = sizes + int64 i * 8L
            let descriptorType: int = r entry 0
            if descriptorType <> typeUniformBuffer && descriptorType <> typeCombinedSampler then
                result <- -8L
            elif r entry 4 = 0 then
                result <- -3L
            i <- i + 1
        result

/// Total budget for one type; a type may be listed more than once.
let poolBudget (count: int) (sizes: int64) (descriptorType: int) : int64 =
    let mutable total: int64 = 0L
    for i in 0 .. count - 1 do
        let entry: int64 = sizes + int64 i * 8L
        if r entry 0 = descriptorType then
            total <- total + unsigned (r entry 4)
    total

/// Invalidates records still held by callers, then returns the set's budget.
let releaseSet (slot: int) (pool: DescriptorPool) : unit =
    match sets.[slot] with
    | Some set ->
        set.Allocated <- false
        sets.[slot] <- None
        pool.SetsLeft <- pool.SetsLeft + 1L
        pool.UniformsLeft <- pool.UniformsLeft + 1L
        pool.SampledLeft <- pool.SampledLeft + 1L
        drop ()
    | None -> ()

let releasePoolSets (pool: DescriptorPool) : unit =
    for i in 0 .. tableSize - 1 do
        match sets.[i] with
        | Some set -> if set.SetPool = pool.PoolId then releaseSet i pool
        | None -> ()

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateDescriptorPool")>]
let vkCreateDescriptorPool (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let status: int64 = checkCreate device info 33 allocator output
    if status <> 0L then status
    else
        let flags: int = r info 16
        let maxSets: int64 = unsigned (r info 20)
        let count: int = r info 24
        let sizes: int64 = p info 32
        let sizesStatus: int64 = checkPoolSizes count sizes
        // FREE_DESCRIPTOR_SET is the only Vulkan 1.0 flag.
        if flags <> 0 && flags <> 1 then -8L
        elif maxSets = 0L then -3L
        elif sizesStatus <> 0L then sizesStatus
        else
            let slot: int = freePoolSlot ()
            if slot < 0 then -1L
            else
                let id: int64 = fresh ()
                let pool: DescriptorPool =
                    { PoolId = id
                      FreesSets = (flags = 1)
                      SetsLeft = maxSets
                      UniformsLeft = poolBudget count sizes typeUniformBuffer
                      SampledLeft = poolBudget count sizes typeCombinedSampler }
                pools.[slot] <- Some pool
                own ()
                wp output 0 id
                0L

/// Destroying a pool frees every set allocated from it.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyDescriptorPool")>]
let vkDestroyDescriptorPool (device: int64) (poolId: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then
        let slot: int = poolSlot poolId
        if slot >= 0 then
            match pools.[slot] with
            | Some pool ->
                releasePoolSets pool
                pools.[slot] <- None
                drop ()
            | None -> ()
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkResetDescriptorPool")>]
let vkResetDescriptorPool (device: int64) (poolId: int64) (flags: int64) : int64 =
    if not (validDevice device) || busy then -3L
    elif int flags <> 0 then -8L
    else
        match getPool poolId with
        | None -> -3L
        | Some pool ->
            releasePoolSets pool
            0L

// ---------------------------------------------------------------------------
// Descriptor sets
// ---------------------------------------------------------------------------

let layoutsValid (count: int) (layouts: int64) : bool =
    let mutable ok: bool = true
    let mutable i: int = 0
    while ok && i < count do
        if not (layoutValid (p (layouts + int64 i * 8L) 0)) then ok <- false
        i <- i + 1
    ok

/// 0 when the whole request fits. Vulkan 1.0 has no pool-specific error, so an
/// exhausted pool reports device memory and a full set table host memory.
let checkAllocation (pool: DescriptorPool) (count: int) (layouts: int64) : int64 =
    let wanted: int64 = int64 count
    if layouts = 0L then -3L
    elif wanted > pool.SetsLeft || wanted > pool.UniformsLeft || wanted > pool.SampledLeft then -2L
    elif count > freeSetCount () then -1L
    elif not (layoutsValid count layouts) then -3L
    else 0L

/// Create one empty set. The caller has checked that a slot and budget exist.
let createSet (pool: DescriptorPool) : int64 =
    let id: int64 = fresh ()
    let set: Descriptor =
        { SetId = id
          SetPool = pool.PoolId
          Allocated = true
          UniformReady = false
          UniformBuffer = 0L
          UniformOffset = 0L
          UniformRange = 0L
          SampledReady = false
          SampledSampler = 0L
          SampledView = 0L
          SampledLayout = 0 }
    sets.[freeSetSlot ()] <- Some set
    pool.SetsLeft <- pool.SetsLeft - 1L
    pool.UniformsLeft <- pool.UniformsLeft - 1L
    pool.SampledLeft <- pool.SampledLeft - 1L
    own ()
    id

/// Allocates every requested set or none; on failure all outputs are null.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkAllocateDescriptorSets")>]
let vkAllocateDescriptorSets (device: int64) (info: int64) (output: int64) : int64 =
    let status: int64 = checkCreate device info 34 0L output
    if status <> 0L then status
    else
        let count: int = r info 24
        if count <= 0 then -3L
        else
            for i in 0 .. count - 1 do
                wp (output + int64 i * 8L) 0 0L
            match getPool (p info 16) with
            | None -> -3L
            | Some pool ->
                let fits: int64 = checkAllocation pool count (p info 32)
                if fits <> 0L then fits
                else
                    for i in 0 .. count - 1 do
                        wp (output + int64 i * 8L) 0 (createSet pool)
                    0L

/// True when every handle is null or a live set of the pool.
let setsBelong (poolId: int64) (count: int) (handles: int64) : bool =
    let mutable ok: bool = true
    let mutable i: int = 0
    while ok && i < count do
        let id: int64 = p (handles + int64 i * 8L) 0
        if id <> 0L then
            match getSet id with
            | Some set -> if set.SetPool <> poolId then ok <- false
            | None -> ok <- false
        i <- i + 1
    ok

/// Frees every named set, or none if any handle is not from this pool.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkFreeDescriptorSets")>]
let vkFreeDescriptorSets (device: int64) (poolId: int64) (countArg: int64) (handles: int64) : int64 =
    let count: int = int countArg
    if not (validDevice device) || busy then -3L
    elif count <= 0 || handles = 0L then -3L
    else
        match getPool poolId with
        | None -> -3L
        | Some pool ->
            if not pool.FreesSets then -3L
            elif not (setsBelong poolId count handles) then -3L
            else
                for i in 0 .. count - 1 do
                    // A repeated handle is already gone and finds no slot.
                    let slot: int = setSlot (p (handles + int64 i * 8L) 0)
                    if slot >= 0 then releaseSet slot pool
                0L

// ---------------------------------------------------------------------------
// Descriptor updates
// ---------------------------------------------------------------------------

/// Make a binding unusable. An unknown binding leaves the intent of the update
/// unclear, so it invalidates the whole set.
let invalidate (d: Descriptor) (binding: int) : unit =
    if binding <> 1 then d.UniformReady <- false
    if binding <> 0 then d.SampledReady <- false

let writeUniform (d: Descriptor) (info: int64) : unit =
    if info <> 0L then
        let bufferId: int64 = p info 0
        let offset: int64 = p info 8
        let range: int64 = p info 16
        match VulkanMemory.getBuffer bufferId with
        | None -> ()
        | Some buffer ->
            if uniformBytes buffer offset range > 0L then
                d.UniformBuffer <- bufferId
                d.UniformOffset <- offset
                d.UniformRange <- range
                d.UniformReady <- true

let writeSampled (d: Descriptor) (info: int64) : unit =
    if info <> 0L then
        let sampler: int64 = p info 0
        let view: int64 = p info 8
        let layout: int = r info 16
        match sampledImage sampler view layout with
        | None -> ()
        | Some _ ->
            d.SampledSampler <- sampler
            d.SampledView <- view
            d.SampledLayout <- layout
            d.SampledReady <- true

/// Each VkWriteDescriptorSet invalidates its binding first, so a rejected write
/// can not leave the previous descriptor in use.
let applyWrite (write: int64) : unit =
    match getSet (p write 16) with
    | None -> ()
    | Some d ->
        let binding: int = r write 24
        invalidate d binding
        if header write 35
           && (binding = 0 || binding = 1)
           && r write 28 = 0
           && r write 32 = 1
           && r write 36 = bindingType binding then
            if binding = 0 then writeUniform d (p write 48)
            else writeSampled d (p write 40)

/// Copies a binding with its Ready flag: an unusable source stays unusable.
let copyBinding (source: Descriptor) (d: Descriptor) (binding: int) : unit =
    if binding = 0 then
        d.UniformBuffer <- source.UniformBuffer
        d.UniformOffset <- source.UniformOffset
        d.UniformRange <- source.UniformRange
        d.UniformReady <- source.UniformReady
    else
        d.SampledSampler <- source.SampledSampler
        d.SampledView <- source.SampledView
        d.SampledLayout <- source.SampledLayout
        d.SampledReady <- source.SampledReady

/// The two bindings differ in type, so a copy must keep its binding number. A
/// copy of a binding onto itself overlaps, which Vulkan forbids.
let applyCopy (copy: int64) : unit =
    match getSet (p copy 32) with
    | None -> ()
    | Some d ->
        let binding: int = r copy 40
        let sourceId: int64 = p copy 16
        invalidate d binding
        if header copy 36
           && (binding = 0 || binding = 1)
           && r copy 24 = binding
           && r copy 28 = 0
           && r copy 44 = 0
           && r copy 48 = 1
           && sourceId <> d.SetId then
            match getSet sourceId with
            | None -> ()
            | Some source -> copyBinding source d binding

/// Writes are applied before copies, each in order. The call returns nothing, so
/// a rejected update surfaces when the set is resolved at submission. It is
/// allowed while busy: another thread may update a set that is not in use, and
/// native work only ever holds values that were already resolved.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkUpdateDescriptorSets")>]
let vkUpdateDescriptorSets
    (device: int64)
    (writeCount: int64)
    (writes: int64)
    (copyCount: int64)
    (copies: int64)
    : int64 =
    if validDevice device then
        if writes <> 0L then
            for i in 0 .. int writeCount - 1 do
                applyWrite (writes + int64 i * 64L)
        if copies <> 0L then
            for i in 0 .. int copyCount - 1 do
                applyCopy (copies + int64 i * 56L)
    0L
