module VulkanPass

// Image views, render passes and framebuffers for a renderer with one BGRA8 color
// attachment and an optional D32 depth attachment. These objects are metadata
// only: images own the native targets.

open EnvironmentRuntime
open VulkanCore
open VulkanMemory

// Depth contents never outlive a pass: they are cleared on load and discarded at
// the end. The depth layouts are only meaningful when Depth is set.
type Pass =
    { Initial: int
      Final: int
      Clear: bool
      Depth: bool
      DepthInitial: int
      DepthFinal: int }

// Id, View and DepthView let a holder of a Frame recheck liveness; DepthView is
// zero without a depth attachment. The render pass is deliberately absent: it may
// be destroyed before the framebuffer is used.
type Frame =
    { Image: VulkanMemory.Image
      DepthImage: VulkanMemory.Image option
      Id: int64
      View: int64
      DepthView: int64 }

let tableSize: int = 128

let formatRgba8: int = 37
let formatBgra8: int = 44
let formatDepth32: int = 126

let usageSampled: int = 0x04
let usageColorAttachment: int = 0x10
let usageDepthAttachment: int = 0x20

let layoutDepthAttachment: int = 3

let newImages (count: int) : VulkanMemory.Image option array =
    let entries: VulkanMemory.Image option array = Array.zeroCreate<VulkanMemory.Image option> count
    let mutable i: int = 0
    while i < count do
        entries.[i] <- None
        i <- i + 1
    entries

let newPasses (count: int) : Pass option array =
    let entries: Pass option array = Array.zeroCreate<Pass option> count
    let mutable i: int = 0
    while i < count do
        entries.[i] <- None
        i <- i + 1
    entries

let newFrames (count: int) : Frame option array =
    let entries: Frame option array = Array.zeroCreate<Frame option> count
    let mutable i: int = 0
    while i < count do
        entries.[i] <- None
        i <- i + 1
    entries

// A zero ID marks a free slot; an entry is only read when its ID matches.
let viewIds: int64 array = Array.zeroCreate<int64> tableSize
let views: VulkanMemory.Image option array = newImages tableSize
let passIds: int64 array = Array.zeroCreate<int64> tableSize
let passes: Pass option array = newPasses tableSize
let frameIds: int64 array = Array.zeroCreate<int64> tableSize
let frames: Frame option array = newFrames tableSize

// Slot holding exactly this value, or -1. Passing 0L finds a free slot.
let slotOf (ids: int64 array) (value: int64) : int =
    let mutable found: int = -1
    let mutable i: int = 0
    while found < 0 && i < tableSize do
        if ids.[i] = value then found <- i
        i <- i + 1
    found

let liveSlot (ids: int64 array) (id: int64) : int =
    if id = 0L then -1 else slotOf ids id

let getView (id: int64) : VulkanMemory.Image option =
    let slot: int = liveSlot viewIds id
    if slot < 0 then None else views.[slot]

let getPass (id: int64) : Pass option =
    let slot: int = liveSlot passIds id
    if slot < 0 then None else passes.[slot]

// Image behind a live view, provided the image itself is live and bound.
let viewImage (id: int64) : VulkanMemory.Image option =
    match getView id with
    | None -> None
    | Some image -> if VulkanMemory.imageBound image then Some image else None

let attachmentAlive (view: int64) (image: VulkanMemory.Image) : bool =
    liveSlot viewIds view >= 0 && VulkanMemory.imageBound image

let frameAlive (f: Frame) : bool =
    if liveSlot frameIds f.Id < 0 then false
    elif not (attachmentAlive f.View f.Image) then false
    else
        match f.DepthImage with
        | None -> true
        | Some depth -> attachmentAlive f.DepthView depth

let getFrame (id: int64) : Frame option =
    let slot: int = liveSlot frameIds id
    if slot < 0 then None
    else
        match frames.[slot] with
        | Some frame -> if frameAlive frame then Some frame else None
        | None -> None

// Checks shared by every create call; flags sit at offset 16 in all three infos.
let checkCreate (device: int64) (info: int64) (allocator: int64) (output: int64) (stype: int) : int64 =
    if not (validDevice device) then -3L
    elif lost then -4L
    elif busy then -3L
    elif info = 0L || output = 0L || allocator <> 0L then -3L
    elif not (header info stype) then -3L
    elif r info 16 <> 0 then -8L
    else 0L

// Objects stay live if destruction races a submission or uses callbacks, which
// no object here can have been created with.
let canDestroy (device: int64) (allocator: int64) : bool =
    validDevice device && not busy && allocator = 0L

// ---- Image views ----

// VK_COMPONENT_SWIZZLE_IDENTITY, or the component's own explicit swizzle.
let identitySwizzle (info: int64) : bool =
    let mutable ok: bool = true
    let mutable i: int = 0
    while i < 4 do
        let swizzle: int = r info (40 + i * 4)
        if swizzle <> 0 && swizzle <> 3 + i then ok <- false
        i <- i + 1
    ok

// One level or layer from zero; -1 is VK_REMAINING_*, and images have only one.
let wholeRange (first: int) (count: int) : bool =
    first = 0 && (count = 1 || count = -1)

// The only aspect a view of this format can name, or 0 for unsupported formats.
let formatAspect (format: int) : int =
    if format = formatBgra8 || format = formatRgba8 then 1
    elif format = formatDepth32 then 2
    else 0

// The usage an image needs for its views to be of any use to this renderer, or 0
// for unsupported formats.
let formatUsage (format: int) : int =
    if format = formatBgra8 then usageColorAttachment
    elif format = formatRgba8 then usageSampled
    elif format = formatDepth32 then usageDepthAttachment
    else 0

// True when the image has this format and was created for its supported role.
let imageServes (image: VulkanMemory.Image) (format: int) : bool =
    let usage: int = formatUsage format
    usage <> 0 && image.Format = format && (image.Usage &&& usage) <> 0

let checkView (info: int64) : int64 =
    let aspect: int = formatAspect (r info 36)
    if aspect = 0 then -11L
    elif r info 32 <> 1 then -8L
    elif not (identitySwizzle info) then -8L
    elif r info 56 <> aspect then -8L
    elif not (wholeRange (r info 60) (r info 64)) then -8L
    elif not (wholeRange (r info 68) (r info 72)) then -8L
    else 0L

let storeView (image: VulkanMemory.Image) (output: int64) : int64 =
    let slot: int = slotOf viewIds 0L
    if slot < 0 then -1L
    else
        let id: int64 = fresh ()
        views.[slot] <- Some image
        viewIds.[slot] <- id
        own ()
        wp output 0 id
        0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateImageView")>]
let vkCreateImageView (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let common: int64 = checkCreate device info allocator output 15
    if common <> 0L then common
    else
        let shape: int64 = checkView info
        if shape <> 0L then shape
        else
            match getImage (p info 24) with
            | None -> -3L
            | Some image ->
                // Images are never format-mutable, so the view format must match.
                if not (imageServes image (r info 36)) then -8L
                elif not (VulkanMemory.imageBound image) then -3L
                else storeView image output

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyImageView")>]
let vkDestroyImageView (device: int64) (view: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then
        let slot: int = liveSlot viewIds view
        if slot >= 0 then
            viewIds.[slot] <- 0L
            views.[slot] <- None
            drop ()
    0L

// ---- Render passes ----

// GENERAL, COLOR_ATTACHMENT_OPTIMAL, TRANSFER_SRC_OPTIMAL, TRANSFER_DST_OPTIMAL.
let definedLayout (layout: int) : bool =
    layout = 1 || layout = 2 || layout = 6 || layout = 7

// No supported format has stencil, so these are ignored but must be core values.
let validStencilOps (attachment: int64) : bool =
    let load: int = r attachment 20
    let store: int = r attachment 24
    load >= 0 && load <= 2 && store >= 0 && store <= 1

let checkColorAttachment (attachment: int64) : int64 =
    let load: int = r attachment 12
    let initial: int = r attachment 28
    if r attachment 4 <> formatBgra8 then -11L
    elif r attachment 0 <> 0 then -8L
    elif r attachment 8 <> 1 then -8L
    elif load <> 0 && load <> 1 then -8L
    elif r attachment 16 <> 0 then -8L
    elif not (validStencilOps attachment) then -8L
    elif initial <> 0 && not (definedLayout initial) then -8L
    elif initial = 0 && load <> 1 then -8L
    elif not (definedLayout (r attachment 32)) then -8L
    else 0L

// Depth is transient: it must be cleared on load and discarded on store.
let checkDepthAttachment (attachment: int64) : int64 =
    let initial: int = r attachment 28
    if r attachment 4 <> formatDepth32 then -11L
    elif r attachment 0 <> 0 then -8L
    elif r attachment 8 <> 1 then -8L
    elif r attachment 12 <> 1 then -8L
    elif r attachment 16 <> 1 then -8L
    elif not (validStencilOps attachment) then -8L
    elif initial <> 0 && initial <> layoutDepthAttachment then -8L
    elif r attachment 32 <> layoutDepthAttachment then -8L
    else 0L

// VkAttachmentDescription is 36 bytes; color comes first, then optional depth.
let depthDescription (attachments: int64) : int64 =
    attachments + 36L

let checkAttachments (attachments: int64) (depth: bool) : int64 =
    let color: int64 = checkColorAttachment attachments
    if color <> 0L then color
    elif depth then checkDepthAttachment (depthDescription attachments)
    else 0L

// An optional reference is absent when null or VK_ATTACHMENT_UNUSED.
let unusedReference (reference: int64) : bool =
    if reference = 0L then true else r reference 0 = -1

// A declared depth attachment must be used, and only as attachment one.
let validDepthReference (reference: int64) (depth: bool) : bool =
    if not depth then unusedReference reference
    elif reference = 0L then false
    else r reference 0 = 1 && r reference 4 = layoutDepthAttachment

let checkSubpass (subpass: int64) (depth: bool) : int64 =
    if r subpass 0 <> 0 then -8L
    elif r subpass 4 <> 0 then -8L
    elif r subpass 8 <> 0 then -8L
    elif r subpass 24 <> 1 then -8L
    elif r subpass 56 <> 0 then -8L
    elif not (unusedReference (p subpass 40)) then -8L
    elif not (validDepthReference (p subpass 48) depth) then -8L
    else
        let color: int64 = p subpass 32
        if color = 0L then -3L
        elif r color 0 <> 0 then -8L
        else
            let layout: int = r color 4
            if layout = 1 || layout = 2 then 0L else -8L

// Core stages except tessellation and geometry, whose features are not offered.
let validStages (mask: int) : bool =
    mask <> 0 && (mask &&& ~~~0x1FF8F) = 0

// Synchronous, serialized submission satisfies any dependency between the
// subpass and the outside. Self-dependencies need in-pass barriers: rejected.
let externalDependency (dependency: int64) : bool =
    let source: int = r dependency 0
    let destination: int = r dependency 4
    let external: bool = (source = -1 && destination = 0) || (source = 0 && destination = -1)
    external
    && validStages (r dependency 8)
    && validStages (r dependency 12)
    && (r dependency 16 &&& ~~~0x1FFFF) = 0
    && (r dependency 20 &&& ~~~0x1FFFF) = 0
    && (r dependency 24 &&& ~~~1) = 0

let checkDependencies (count: int) (dependencies: int64) : int64 =
    if count = 0 then 0L
    elif count < 0 || count > tableSize then -8L
    elif dependencies = 0L then -3L
    else
        let mutable result: int64 = 0L
        let mutable i: int = 0
        while result = 0L && i < count do
            if not (externalDependency (dependencies + int64 (i * 28))) then result <- -8L
            i <- i + 1
        result

let checkPass (info: int64) : int64 =
    let count: int = r info 20
    if (count <> 1 && count <> 2) || r info 32 <> 1 then -8L
    else
        let depth: bool = (count = 2)
        let attachments: int64 = p info 24
        let subpass: int64 = p info 40
        if attachments = 0L || subpass = 0L then -3L
        else
            let attachmentResult: int64 = checkAttachments attachments depth
            if attachmentResult <> 0L then attachmentResult
            else
                let subpassResult: int64 = checkSubpass subpass depth
                if subpassResult <> 0L then subpassResult
                else checkDependencies (r info 48) (p info 56)

// Reads a VkRenderPassCreateInfo that checkPass accepted.
let readPass (info: int64) : Pass =
    let color: int64 = p info 24
    let depth: bool = (r info 20 = 2)
    let depthInitial: int = if depth then r (depthDescription color) 28 else 0
    let depthFinal: int = if depth then r (depthDescription color) 32 else 0
    { Initial = r color 28
      Final = r color 32
      Clear = (r color 12 = 1)
      Depth = depth
      DepthInitial = depthInitial
      DepthFinal = depthFinal }

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateRenderPass")>]
let vkCreateRenderPass (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let common: int64 = checkCreate device info allocator output 38
    if common <> 0L then common
    else
        let shape: int64 = checkPass info
        if shape <> 0L then shape
        else
            let slot: int = slotOf passIds 0L
            if slot < 0 then -1L
            else
                let id: int64 = fresh ()
                passes.[slot] <- Some (readPass info)
                passIds.[slot] <- id
                own ()
                wp output 0 id
                0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyRenderPass")>]
let vkDestroyRenderPass (device: int64) (renderPass: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then
        let slot: int = liveSlot passIds renderPass
        if slot >= 0 then
            passIds.[slot] <- 0L
            passes.[slot] <- None
            drop ()
    0L

// ---- Framebuffers ----

// Image behind a live view that can serve as an attachment of this format.
let attachmentImage (view: int64) (format: int) : VulkanMemory.Image option =
    match viewImage view with
    | None -> None
    | Some image -> if imageServes image format then Some image else None

// The framebuffer must cover each whole attachment with a single layer.
let checkExtent (info: int64) (image: VulkanMemory.Image) : int64 =
    let width: int = r info 48
    let height: int = r info 52
    if width <= 0 || height <= 0 then -3L
    elif width > maxDim () || height > maxDim () then -8L
    elif width <> image.Width || height <> image.Height then -8L
    elif r info 56 <> 1 then -8L
    else 0L

let newFrame (id: int64) (image: VulkanMemory.Image) (view: int64) (depthImage: VulkanMemory.Image option) (depthView: int64) : Frame =
    { Image = image
      DepthImage = depthImage
      Id = id
      View = view
      DepthView = depthView }

let storeFrame (image: VulkanMemory.Image) (view: int64) (depthImage: VulkanMemory.Image option) (depthView: int64) (output: int64) : int64 =
    let slot: int = slotOf frameIds 0L
    if slot < 0 then -1L
    else
        let id: int64 = fresh ()
        frames.[slot] <- Some (newFrame id image view depthImage depthView)
        frameIds.[slot] <- id
        own ()
        wp output 0 id
        0L

let createColorFrame (info: int64) (view: int64) (output: int64) : int64 =
    match attachmentImage view formatBgra8 with
    | None -> -3L
    | Some image ->
        let extent: int64 = checkExtent info image
        if extent <> 0L then extent
        else storeFrame image view None 0L output

let createDepthFrame (info: int64) (view: int64) (depthView: int64) (output: int64) : int64 =
    match attachmentImage view formatBgra8 with
    | None -> -3L
    | Some image ->
        match attachmentImage depthView formatDepth32 with
        | None -> -3L
        | Some depth ->
            let extent: int64 = checkExtent info image
            let depthExtent: int64 = checkExtent info depth
            if extent <> 0L then extent
            elif depthExtent <> 0L then depthExtent
            else storeFrame image view (Some depth) depthView output

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCreateFramebuffer")>]
let vkCreateFramebuffer (device: int64) (info: int64) (allocator: int64) (output: int64) : int64 =
    let common: int64 = checkCreate device info allocator output 37
    if common <> 0L then common
    else
        match getPass (p info 24) with
        | None -> -3L
        | Some pass ->
            // Attachments follow the render pass order: color, then depth.
            let expected: int = if pass.Depth then 2 else 1
            let attachments: int64 = p info 40
            if r info 32 <> expected then -8L
            elif attachments = 0L then -3L
            elif pass.Depth then createDepthFrame info (p attachments 0) (p attachments 8) output
            else createColorFrame info (p attachments 0) output

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkDestroyFramebuffer")>]
let vkDestroyFramebuffer (device: int64) (framebuffer: int64) (allocator: int64) : int64 =
    if canDestroy device allocator then
        let slot: int = liveSlot frameIds framebuffer
        if slot >= 0 then
            frameIds.[slot] <- 0L
            frames.[slot] <- None
            drop ()
    0L
