/// Transfer, render-pass and draw command recording, and window presentation of
/// the images those commands write.
///
/// Each entry point validates and copies its borrowed arguments while recording,
/// then appends a closure over immutable values and resource objects. Lifetimes,
/// image layouts and memory bounds are checked again when the closure executes.
module VulkanRecord

open EnvironmentRuntime
open VulkanCore
open VulkanMemory
open VulkanPass
open VulkanPipeline
open VulkanCommands

// Khronos enum values used by this module.
let private layoutUndefined : int = 0
let private layoutGeneral : int = 1
let private layoutColorAttachment : int = 2
let private layoutShaderRead : int = 5
let private layoutTransferSource : int = 6
let private layoutTransferDestination : int = 7

let private imageTransferSource : int = 0x01
let private imageTransferDestination : int = 0x02
let private imageColorAttachment : int = 0x10

let private bufferTransferSource : int = 0x01
let private bufferTransferDestination : int = 0x02
let private bufferIndex : int = 0x40
let private bufferVertex : int = 0x80

let private structBufferBarrier : int = 44
let private structImageBarrier : int = 45
let private structMemoryBarrier : int = 46
let private structRenderPassBegin : int = 43

/// IEEE-754 single 1.0, the only supported depth clear value.
let private depthOne : int = 0x3F800000

/// Framebuffer and pipeline in effect when any draw was recorded.
type DrawBinding =
    { BoundFrame: VulkanPass.Frame
      BoundPipeline: VulkanPipeline.Pipeline }

/// Bindings in effect when a draw with vertex inputs was recorded.
type DrawState =
    { DrawFrame: VulkanPass.Frame
      DrawPipeline: VulkanPipeline.Pipeline
      DrawBuffer: VulkanMemory.Buffer
      DrawOffset: int64 }

/// Bindings in effect when a draw without vertex inputs was recorded. The set's
/// contents are resolved only when the draw executes.
type ProceduralState =
    { ProceduralFrame: VulkanPass.Frame
      ProceduralPipeline: VulkanPipeline.Pipeline
      ProceduralSet: VulkanDescriptors.Descriptor }

let private hasBits (value: int) (bits: int) : bool =
    (value &&& bits) = bits

let private unsigned32 (value: int64) : int64 =
    value &&& 0xFFFFFFFFL

// ---------------------------------------------------------------------------
// Shared validation
// ---------------------------------------------------------------------------

/// VkImageSubresourceRange naming the single mip level and array layer of an
/// image whose format has the given aspect.
let private fullRange (address: int64) (aspect: int) : bool =
    let levels : int = r address 8
    let layers : int = r address 16
    r address 0 = aspect
    && r address 4 = 0
    && (levels = 1 || levels = -1)
    && r address 12 = 0
    && (layers = 1 || layers = -1)

/// Layouts an image can occupy, given the usage it was created with.
let private usableLayout (image: VulkanMemory.Image) (layout: int) : bool =
    if layout = layoutGeneral then true
    elif layout = layoutColorAttachment then hasBits image.Usage imageColorAttachment
    elif layout = layoutDepthAttachment then hasBits image.Usage usageDepthAttachment
    elif layout = layoutShaderRead then hasBits image.Usage usageSampled
    elif layout = layoutTransferSource then hasBits image.Usage imageTransferSource
    elif layout = layoutTransferDestination then hasBits image.Usage imageTransferDestination
    else false

/// VkClearColorValue holds four float32 values in RGBA order.
let private clearArgb (address: int64) : uint32 =
    let red : int = EnvGraphics.unorm8 (r address 0)
    let green : int = EnvGraphics.unorm8 (r address 4)
    let blue : int = EnvGraphics.unorm8 (r address 8)
    let alpha : int = EnvGraphics.unorm8 (r address 12)
    uint32 ((alpha <<< 24) ||| (red <<< 16) ||| (green <<< 8) ||| blue)

/// Attributes a color write to the executing submission if the write succeeded,
/// and passes its outcome on.
let private wrote (image: VulkanMemory.Image) (succeeded: bool) : bool =
    if succeeded then image.LastWrite <- currentSubmission
    succeeded

// ---------------------------------------------------------------------------
// Pipeline barriers
// ---------------------------------------------------------------------------

/// Core stages, excluding tessellation and geometry (features not enabled).
let private validStages (stages: int) : bool =
    stages <> 0 && (stages &&& ~~~0x1FF8F) = 0

let private validAccess (address: int64) : bool =
    ((r address 16 ||| r address 20) &&& ~~~0x1FFFF) = 0

/// Equal families mean no ownership transfer; only family zero exists.
let private sameFamily (source: int) (destination: int) : bool =
    source = destination && (source = -1 || source = 0)

let private validMemoryBarrier (address: int64) : bool =
    header address structMemoryBarrier && validAccess address

let private executeBufferBarrier (buffer: VulkanMemory.Buffer) (offset: int64) (bytes: int64) : bool =
    bufferAddress buffer offset bytes <> 0L

let private recordBufferBarrier (recorder: VulkanCommands.Recording) (address: int64) : bool =
    if not (header address structBufferBarrier) then false
    elif not (validAccess address) then false
    elif not (sameFamily (r address 24) (r address 28)) then false
    else
        match getBuffer (p address 32) with
        | None -> false
        | Some buffer ->
            let offset : int64 = p address 40
            let requested : int64 = p address 48
            if offset < 0L || offset >= buffer.Size then false
            else
                let available : int64 = buffer.Size - offset
                let bytes : int64 = if requested = -1L then available else requested
                if bytes <= 0L || bytes > available then false
                else
                    append recorder (fun () -> executeBufferBarrier buffer offset bytes)
                    true

let private executeTransition (image: VulkanMemory.Image) (before: int) (after: int) : bool =
    if not (imageBound image) then false
    elif before <> layoutUndefined && image.Layout <> before then false
    else
        // A transition from UNDEFINED discards the contents.
        if before = layoutUndefined then image.LastWrite <- 0L
        image.Layout <- after
        true

let private recordImageBarrier (recorder: VulkanCommands.Recording) (address: int64) : bool =
    if not (header address structImageBarrier) then false
    elif not (validAccess address) then false
    elif not (sameFamily (r address 32) (r address 36)) then false
    else
        match getImage (p address 40) with
        | None -> false
        | Some image ->
            let before : int = r address 24
            let after : int = r address 28
            if not (fullRange (address + 48L) (formatAspect image.Format)) then false
            elif before <> layoutUndefined && not (usableLayout image before) then false
            elif not (usableLayout image after) then false
            else
                append recorder (fun () -> executeTransition image before after)
                true

/// Commands execute serially over coherent memory, so access and execution
/// dependencies already hold. Resource lifetimes and layouts still need work.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdPipelineBarrier")>]
let vkCmdPipelineBarrier (commandBuffer: int64) (sourceStages: int64) (destinationStages: int64) (dependencyFlags: int64) (memoryCount: int64) (memoryBarriers: int64) (bufferCount: int64) (bufferBarriers: int64) (imageCount: int64) (imageBarriers: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        let memories : int = int memoryCount
        let buffers : int = int bufferCount
        let images : int = int imageCount
        let flags : int = int dependencyFlags
        let mutable valid : bool =
            not recorder.InPass
            && validStages (int sourceStages)
            && validStages (int destinationStages)
            && (flags = 0 || flags = 1)
            && memories >= 0
            && buffers >= 0
            && images >= 0
            && (memories = 0 || memoryBarriers <> 0L)
            && (buffers = 0 || bufferBarriers <> 0L)
            && (images = 0 || imageBarriers <> 0L)
        let mutable index : int = 0
        while valid && index < memories do
            valid <- validMemoryBarrier (memoryBarriers + int64 index * 24L)
            index <- index + 1
        index <- 0
        while valid && index < buffers do
            valid <- recordBufferBarrier recorder (bufferBarriers + int64 index * 56L)
            index <- index + 1
        index <- 0
        while valid && index < images do
            valid <- recordImageBarrier recorder (imageBarriers + int64 index * 72L)
            index <- index + 1
        if not valid then poison recorder
    0L

// ---------------------------------------------------------------------------
// Transfers
// ---------------------------------------------------------------------------

let private executeClear (image: VulkanMemory.Image) (layout: int) (argb: uint32) : bool =
    if image.Layout <> layout then false
    else
        match target image with
        | None -> false
        | Some surface -> wrote image (EnvGraphics.clear surface argb)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdClearColorImage")>]
let vkCmdClearColorImage (commandBuffer: int64) (imageHandle: int64) (imageLayout: int64) (color: int64) (rangeCount: int64) (ranges: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match getImage imageHandle with
        | None -> poison recorder
        | Some image ->
            let layout : int = int imageLayout
            let count : int = int rangeCount
            let mutable valid : bool =
                not recorder.InPass
                && image.Format = colorFormat
                && hasBits image.Usage imageTransferDestination
                && (layout = layoutGeneral || layout = layoutTransferDestination)
                && color <> 0L
                && count > 0
                && ranges <> 0L
            let mutable index : int = 0
            while valid && index < count do
                valid <- fullRange (ranges + int64 index * 20L) 1
                index <- index + 1
            if not valid then poison recorder
            else
                // Every accepted range is the whole image, so one clear covers them.
                let argb : uint32 = clearArgb color
                append recorder (fun () -> executeClear image layout argb)
    0L

let private executeCopy (image: VulkanMemory.Image) (layout: int) (buffer: VulkanMemory.Buffer) (offset: int64) (bytes: int64) (rowBytes: int64) (x: int) (y: int) (width: int) (height: int) : bool =
    if image.Layout <> layout then false
    else
        match target image with
        | None -> false
        | Some surface ->
            let destination : int64 = bufferAddress buffer offset bytes
            if destination = 0L then false
            else
                let put (column: int) (row: int) (argb: uint32) : unit =
                    ptrWrite32 (destination + int64 row * rowBytes + int64 column * 4L) (int argb)
                EnvGraphics.readPixels surface x y width height put

/// Validates and records one VkBufferImageCopy.
let private recordCopy (recorder: VulkanCommands.Recording) (image: VulkanMemory.Image) (layout: int) (buffer: VulkanMemory.Buffer) (region: int64) : bool =
    let offset : int64 = p region 0
    let rowLength : int = r region 8
    let imageHeight : int = r region 12
    let x : int = r region 32
    let y : int = r region 36
    let width : int = r region 44
    let height : int = r region 48
    let subresource : bool =
        r region 16 = 1 && r region 20 = 0 && r region 24 = 0 && r region 28 = 1
    let volume : bool = r region 40 = 0 && r region 52 = 1
    if not subresource || not volume then false
    elif width <= 0 || width > image.Width || height <= 0 || height > image.Height then false
    elif x < 0 || x > image.Width - width || y < 0 || y > image.Height - height then false
    elif rowLength <> 0 && rowLength < width then false
    elif imageHeight <> 0 && imageHeight < height then false
    elif offset < 0L || (offset &&& 3L) <> 0L then false
    else
        let rowPixels : int = if rowLength = 0 then width else rowLength
        let rowBytes : int64 = int64 rowPixels * 4L
        // The final row occupies only its texels, not its padding.
        let bytes : int64 = int64 (height - 1) * rowBytes + int64 width * 4L
        if bytes > buffer.Size || offset > buffer.Size - bytes then false
        else
            append recorder (fun () -> executeCopy image layout buffer offset bytes rowBytes x y width height)
            true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdCopyImageToBuffer")>]
let vkCmdCopyImageToBuffer (commandBuffer: int64) (sourceImage: int64) (sourceLayout: int64) (destinationBuffer: int64) (regionCount: int64) (regions: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match getImage sourceImage with
        | None -> poison recorder
        | Some image ->
            match getBuffer destinationBuffer with
            | None -> poison recorder
            | Some buffer ->
                let layout : int = int sourceLayout
                let count : int = int regionCount
                let mutable valid : bool =
                    not recorder.InPass
                    && image.Format = colorFormat
                    && hasBits image.Usage imageTransferSource
                    && hasBits buffer.Usage bufferTransferDestination
                    && (layout = layoutGeneral || layout = layoutTransferSource)
                    && count > 0
                    && regions <> 0L
                let mutable index : int = 0
                while valid && index < count do
                    valid <- recordCopy recorder image layout buffer (regions + int64 index * 56L)
                    index <- index + 1
                if not valid then poison recorder
    0L

/// The texels are read from the buffer now, not when the copy was recorded.
let private executeUpload (image: VulkanMemory.Image) (layout: int) (buffer: VulkanMemory.Buffer) (offset: int64) (bytes: int64) : bool =
    if image.Layout <> layout then false
    else
        let source : int64 = bufferAddress buffer offset bytes
        if source = 0L then false else uploadTexture image source

/// Validates and records one VkBufferImageCopy that replaces a whole image with
/// tightly packed texels.
let private recordUpload (recorder: VulkanCommands.Recording) (image: VulkanMemory.Image) (layout: int) (buffer: VulkanMemory.Buffer) (region: int64) : bool =
    let offset : int64 = p region 0
    let rowLength : int = r region 8
    let imageHeight : int = r region 12
    let subresource : bool =
        r region 16 = 1 && r region 20 = 0 && r region 24 = 0 && r region 28 = 1
    let origin : bool = r region 32 = 0 && r region 36 = 0 && r region 40 = 0
    let extent : bool =
        r region 44 = image.Width && r region 48 = image.Height && r region 52 = 1
    let packed : bool =
        (rowLength = 0 || rowLength = image.Width)
        && (imageHeight = 0 || imageHeight = image.Height)
    if not subresource || not origin || not extent || not packed then false
    elif offset < 0L || (offset &&& 3L) <> 0L then false
    else
        let bytes : int64 = int64 image.Width * int64 image.Height * 4L
        if not (rangeFits offset bytes buffer.Size) then false
        else
            append recorder (fun () -> executeUpload image layout buffer offset bytes)
            true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdCopyBufferToImage")>]
let vkCmdCopyBufferToImage (commandBuffer: int64) (sourceBuffer: int64) (destinationImage: int64) (destinationLayout: int64) (regionCount: int64) (regions: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match getBuffer sourceBuffer with
        | None -> poison recorder
        | Some buffer ->
            match getImage destinationImage with
            | None -> poison recorder
            | Some image ->
                let layout : int = int destinationLayout
                let valid : bool =
                    not recorder.InPass
                    && image.Format = sampledFormat
                    && hasBits image.Usage imageTransferDestination
                    && hasBits buffer.Usage bufferTransferSource
                    && (layout = layoutGeneral || layout = layoutTransferDestination)
                    && int regionCount = 1
                    && regions <> 0L
                if not valid then poison recorder
                elif not (recordUpload recorder image layout buffer regions) then poison recorder
    0L

// ---------------------------------------------------------------------------
// Render passes
// ---------------------------------------------------------------------------

/// True when the framebuffer has a depth attachment exactly if the pass does.
let private depthMatches (pass: VulkanPass.Pass) (frame: VulkanPass.Frame) : bool =
    match frame.DepthImage with
    | None -> not pass.Depth
    | Some _ -> pass.Depth

/// True when an attachment may enter a pass that declares this initial layout.
let private entersFrom (image: VulkanMemory.Image) (initial: int) : bool =
    initial = layoutUndefined || image.Layout = initial

/// True when any depth attachment may enter the pass.
let private depthEnters (pass: VulkanPass.Pass) (frame: VulkanPass.Frame) : bool =
    match frame.DepthImage with
    | None -> true
    | Some depth -> entersFrom depth pass.DepthInitial

/// True when any depth attachment is in its attachment layout.
let private depthAttached (frame: VulkanPass.Frame) : bool =
    match frame.DepthImage with
    | None -> true
    | Some depth -> depth.Layout = layoutDepthAttachment

let private setDepthLayout (frame: VulkanPass.Frame) (layout: int) : unit =
    match frame.DepthImage with
    | None -> ()
    | Some depth -> depth.Layout <- layout

/// Performs the load operations. Depth, when present, is always cleared.
let private loadAttachments (surface: EnvGraphics.Target) (pass: VulkanPass.Pass) (argb: uint32) : bool =
    if pass.Depth then EnvGraphics.clearAttachments surface pass.Clear argb true depthOne
    elif pass.Clear then EnvGraphics.clear surface argb
    else true

let private executeBegin (passHandle: int64) (frame: VulkanPass.Frame) (argb: uint32) : bool =
    match getPass passHandle with
    | None -> false
    | Some pass ->
        if not (frameAlive frame) then false
        elif not (entersFrom frame.Image pass.Initial) || not (depthEnters pass frame) then false
        else
            match target frame.Image with
            | None -> false
            | Some surface ->
                let loaded : bool = loadAttachments surface pass argb
                if loaded then
                    // Without a clear the color contents are only loaded. Passes
                    // that start from UNDEFINED always clear.
                    if pass.Clear then frame.Image.LastWrite <- currentSubmission
                    frame.Image.Layout <- layoutColorAttachment
                    setDepthLayout frame layoutDepthAttachment
                loaded

let private executeEnd (frame: VulkanPass.Frame) (final: int) (depthFinal: int) : bool =
    if not (frameAlive frame) then false
    elif frame.Image.Layout <> layoutColorAttachment || not (depthAttached frame) then false
    else
        frame.Image.Layout <- final
        setDepthLayout frame depthFinal
        true

/// Checks the VkClearValue array (16 bytes each, indexed by attachment) of a
/// VkRenderPassBeginInfo. Depth is attachment one and must clear to 1.0.
let private validClears (pass: VulkanPass.Pass) (count: int) (values: int64) : bool =
    if pass.Depth then count >= 2 && values <> 0L && r values 16 = depthOne
    elif pass.Clear then count >= 1 && values <> 0L
    else true

/// Validates and records one VkRenderPassBeginInfo.
let private recordBegin (recorder: VulkanCommands.Recording) (info: int64) : bool =
    let passHandle : int64 = p info 16
    match getPass passHandle with
    | None -> false
    | Some pass ->
        match getFrame (p info 24) with
        | None -> false
        | Some frame ->
            let image : VulkanMemory.Image = frame.Image
            let clears : bool = pass.Clear
            let initial : int = pass.Initial
            let colors : int64 = p info 56
            let fullArea : bool =
                r info 32 = 0
                && r info 36 = 0
                && r info 40 = image.Width
                && r info 44 = image.Height
            if not fullArea then false
            elif not (depthMatches pass frame) then false
            elif not (hasBits image.Usage imageColorAttachment) then false
            elif initial <> layoutUndefined && not (usableLayout image initial) then false
            elif not (usableLayout image pass.Final) then false
            elif not clears && initial = layoutUndefined then false
            elif not (validClears pass (r info 48) colors) then false
            else
                let argb : uint32 = if clears then clearArgb colors else 0u
                append recorder (fun () -> executeBegin passHandle frame argb)
                recorder.InPass <- true
                recorder.Pass <- Some pass
                recorder.Frame <- Some frame
                true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdBeginRenderPass")>]
let vkCmdBeginRenderPass (commandBuffer: int64) (beginInfo: int64) (contents: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        if recorder.InPass || int contents <> 0 || beginInfo = 0L then poison recorder
        elif not (header beginInfo structRenderPassBegin) then poison recorder
        elif not (recordBegin recorder beginInfo) then poison recorder
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdEndRenderPass")>]
let vkCmdEndRenderPass (commandBuffer: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        if not recorder.InPass then poison recorder
        else
            match recorder.Pass with
            | None -> poison recorder
            | Some pass ->
                match recorder.Frame with
                | None -> poison recorder
                | Some frame ->
                    let final : int = pass.Final
                    let depthFinal : int = pass.DepthFinal
                    append recorder (fun () -> executeEnd frame final depthFinal)
                    recorder.InPass <- false
                    recorder.Pass <- None
                    recorder.Frame <- None
    0L

// ---------------------------------------------------------------------------
// Bindings
// ---------------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdBindPipeline")>]
let vkCmdBindPipeline (commandBuffer: int64) (bindPoint: int64) (pipelineHandle: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match getPipeline pipelineHandle with
        | None -> poison recorder
        | Some pipeline ->
            if int bindPoint <> 0 || not pipeline.Live then poison recorder
            else recorder.Bound <- Some pipeline
    0L

/// Binds the single supported set at index zero, without dynamic offsets.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdBindDescriptorSets")>]
let vkCmdBindDescriptorSets (commandBuffer: int64) (bindPoint: int64) (layout: int64) (firstSet: int64) (setCount: int64) (sets: int64) (dynamicOffsetCount: int64) (dynamicOffsets: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        let valid : bool =
            int bindPoint = 0
            && int firstSet = 0
            && int setCount = 1
            && sets <> 0L
            && int dynamicOffsetCount = 0
            && VulkanPipeline.descriptorLayout layout
        if not valid then poison recorder
        else
            match VulkanDescriptors.getSet (p sets 0) with
            | None -> poison recorder
            | Some set ->
                if set.Allocated then recorder.Descriptor <- Some set
                else poison recorder
    0L

let private validDimension (value: int) : bool =
    value > 0 && value <= maxDim ()

/// Accepts one VkViewport at the origin with whole dimensions and depth 0 to 1.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdSetViewport")>]
let vkCmdSetViewport (commandBuffer: int64) (firstViewport: int64) (viewportCount: int64) (viewports: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        if int firstViewport <> 0 || int viewportCount <> 1 || viewports = 0L then poison recorder
        else
            let width : int = VulkanPipeline.extent (r viewports 8)
            let height : int = VulkanPipeline.extent (r viewports 12)
            let origin : bool = floatIsZero (r viewports 0) && floatIsZero (r viewports 4)
            let depthRange : bool = floatIsZero (r viewports 16) && floatIsOne (r viewports 20)
            if not origin || not depthRange then poison recorder
            elif not (validDimension width) || not (validDimension height) then poison recorder
            else
                recorder.DynamicWidth <- width
                recorder.DynamicHeight <- height
    0L

/// Accepts one VkRect2D at the origin.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdSetScissor")>]
let vkCmdSetScissor (commandBuffer: int64) (firstScissor: int64) (scissorCount: int64) (scissors: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        if int firstScissor <> 0 || int scissorCount <> 1 || scissors = 0L then poison recorder
        else
            let width : int = r scissors 8
            let height : int = r scissors 12
            if r scissors 0 <> 0 || r scissors 4 <> 0 then poison recorder
            elif not (validDimension width) || not (validDimension height) then poison recorder
            else
                recorder.ScissorWidth <- width
                recorder.ScissorHeight <- height
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdBindVertexBuffers")>]
let vkCmdBindVertexBuffers (commandBuffer: int64) (firstBinding: int64) (bindingCount: int64) (buffers: int64) (offsets: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        if int firstBinding <> 0 || int bindingCount <> 1 || buffers = 0L || offsets = 0L then
            poison recorder
        else
            match getBuffer (p buffers 0) with
            | None -> poison recorder
            | Some buffer ->
                let offset : int64 = p offsets 0
                if not (hasBits buffer.Usage bufferVertex) || offset < 0L || offset >= buffer.Size then
                    poison recorder
                else
                    recorder.Vertex <- Some buffer
                    recorder.Offset <- offset
    0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdBindIndexBuffer")>]
let vkCmdBindIndexBuffer (commandBuffer: int64) (bufferHandle: int64) (offset: int64) (indexType: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match getBuffer bufferHandle with
        | None -> poison recorder
        | Some buffer ->
            let kind : int = int indexType
            let indexBytes : int = if kind = 0 then 2 else 4
            if kind <> 0 && kind <> 1 then poison recorder
            elif not (hasBits buffer.Usage bufferIndex) then poison recorder
            elif offset < 0L || offset >= buffer.Size then poison recorder
            elif (offset &&& int64 (indexBytes - 1)) <> 0L then poison recorder
            else
                recorder.Index <- Some buffer
                recorder.IndexOffset <- offset
                recorder.IndexBytes <- indexBytes
    0L

// ---------------------------------------------------------------------------
// Draws
// ---------------------------------------------------------------------------

/// True when the effective viewport and scissor both cover the whole target.
/// Dynamic extents that were never set are zero and match no image.
let private coversTarget (recorder: VulkanCommands.Recording) (pipeline: VulkanPipeline.Pipeline) (image: VulkanMemory.Image) : bool =
    let viewportWidth : int = if pipeline.DynamicViewport then recorder.DynamicWidth else pipeline.Width
    let viewportHeight : int = if pipeline.DynamicViewport then recorder.DynamicHeight else pipeline.Height
    let scissorWidth : int = if pipeline.DynamicScissor then recorder.ScissorWidth else pipeline.Width
    let scissorHeight : int = if pipeline.DynamicScissor then recorder.ScissorHeight else pipeline.Height
    viewportWidth = image.Width
    && viewportHeight = image.Height
    && scissorWidth = image.Width
    && scissorHeight = image.Height

/// Packed-color draws use the renderer's depthless path, so they need a pass
/// without depth.
let private depthCompatible (pipeline: VulkanPipeline.Pipeline) (pass: VulkanPass.Pass) : bool =
    pipeline.Depth = pass.Depth
    && (not pipeline.Depth || pipeline.FloatColor || pipeline.Procedural)

/// The current framebuffer and pipeline, or None when they cannot be drawn with.
let private captureBinding (recorder: VulkanCommands.Recording) : DrawBinding option =
    if not recorder.InPass then None
    else
        match recorder.Pass with
        | None -> None
        | Some pass ->
            match recorder.Frame with
            | None -> None
            | Some frame ->
                match recorder.Bound with
                | None -> None
                | Some pipeline ->
                    if not (depthCompatible pipeline pass) then None
                    elif not (coversTarget recorder pipeline frame.Image) then None
                    else
                        let binding : DrawBinding =
                            { BoundFrame = frame
                              BoundPipeline = pipeline }
                        Some binding

/// Adds the vertex buffer to a binding whose pipeline has vertex inputs.
let private captureDraw (recorder: VulkanCommands.Recording) (binding: DrawBinding) : DrawState option =
    let pipeline : VulkanPipeline.Pipeline = binding.BoundPipeline
    if pipeline.Procedural then None
    else
        match recorder.Vertex with
        | None -> None
        | Some buffer ->
            let offset : int64 = recorder.Offset
            let position : int64 = offset + int64 pipeline.Position
            let color : int64 = offset + int64 pipeline.Color
            if (position &&& 3L) <> 0L || (pipeline.Stride &&& 3) <> 0 then None
            elif pipeline.FloatColor && (color &&& 3L) <> 0L then None
            else
                let state : DrawState =
                    { DrawFrame = binding.BoundFrame
                      DrawPipeline = pipeline
                      DrawBuffer = buffer
                      DrawOffset = offset }
                Some state

/// Adds the descriptor set to a binding whose pipeline has no vertex inputs.
let private captureProcedural (recorder: VulkanCommands.Recording) (binding: DrawBinding) : ProceduralState option =
    if not binding.BoundPipeline.Procedural then None
    else
        match recorder.Descriptor with
        | None -> None
        | Some set ->
            let state : ProceduralState =
                { ProceduralFrame = binding.BoundFrame
                  ProceduralPipeline = binding.BoundPipeline
                  ProceduralSet = set }
            Some state

/// Render target of a draw whose pipeline, framebuffer and images are usable.
let private drawTarget (frame: VulkanPass.Frame) (pipeline: VulkanPipeline.Pipeline) : EnvGraphics.Target option =
    if not pipeline.Live then None
    elif not (frameAlive frame) then None
    elif frame.Image.Layout <> layoutColorAttachment then None
    elif not (depthAttached frame) then None
    else target frame.Image

/// Unculled, unblended triangles. Depth pipelines test LESS and write depth.
let private rasterState (pipeline: VulkanPipeline.Pipeline) : EnvGraphics.Raster =
    let raster : EnvGraphics.Raster =
        { Cull = 0
          Front = 0
          Depth = (if pipeline.Depth then 1 else -1)
          DepthWrite = pipeline.Depth
          Topology = 3
          SrcBlend = -1
          DstBlend = -1 }
    raster

let private uniformSpan (address: int64) (words: int) : EnvGraphics.UniformSpan =
    let span : EnvGraphics.UniformSpan =
        { Address = address
          Words = words }
    span

/// Triangle lists ignore the one or two vertices of an incomplete last triangle.
let private completeTriangles (count: int) : int =
    count - count % 3

/// Bytes from the start of a vertex to the end of its last fetched attribute.
let private vertexBytes (state: DrawState) : int64 =
    let positionEnd : int64 = int64 state.DrawPipeline.Position + 16L
    let colorBytes : int64 = if state.DrawPipeline.FloatColor then 16L else 4L
    let colorEnd : int64 = int64 state.DrawPipeline.Color + colorBytes
    if positionEnd > colorEnd then positionEnd else colorEnd

/// Highest vertex lying wholly inside the bound buffer, or -1 when none does.
let private lastVertex (state: DrawState) : int64 =
    let stride : int64 = int64 state.DrawPipeline.Stride
    let available : int64 = state.DrawBuffer.Size - state.DrawOffset - vertexBytes state
    if available < 0L || stride <= 0L then -1L
    else available / stride

/// Address of vertex `low` when low..high all lie inside the bound buffer, else
/// zero. `high` is bounded before any multiplication can overflow.
let private vertexSpan (state: DrawState) (low: int64) (high: int64) : int64 =
    if low < 0L || high < low || high > lastVertex state then 0L
    else
        let stride : int64 = int64 state.DrawPipeline.Stride
        bufferAddress state.DrawBuffer (state.DrawOffset + low * stride) ((high - low) * stride + vertexBytes state)

/// Reads a float4 position and an R8G8B8A8_UNORM color.
let private fetchVertex (address: int64) (position: int) (color: int) : EnvGraphics.Vertex =
    let rgba : uint32 = uint32 (r address color)
    let argb : uint32 =
        (rgba &&& 0xFF00FF00u)
        ||| ((rgba &&& 0xFFu) <<< 16)
        ||| ((rgba >>> 16) &&& 0xFFu)
    let vertex : EnvGraphics.Vertex =
        { X = r address position
          Y = r address (position + 4)
          Z = r address (position + 8)
          W = r address (position + 12)
          Argb = argb }
    vertex

/// Reads a float4 position and a float4 color as raw IEEE-754 bits.
let private fetchFloatVertex (address: int64) (position: int) (color: int) : EnvGraphics.FloatVertex =
    let vertex : EnvGraphics.FloatVertex =
        { X = r address position
          Y = r address (position + 4)
          Z = r address (position + 8)
          W = r address (position + 12)
          R = r address color
          G = r address (color + 4)
          B = r address (color + 8)
          A = r address (color + 12) }
    vertex

/// Draws float-color vertices, which use no descriptors.
let private drawFloat (surface: EnvGraphics.Target) (pipeline: VulkanPipeline.Pipeline) (count: int) (fetch: int -> EnvGraphics.FloatVertex option) : bool =
    let raster : EnvGraphics.Raster = rasterState pipeline
    let absent : EnvGraphics.UniformSpan = uniformSpan 0L 0
    EnvGraphics.drawResourcesChecked surface pipeline.Program raster absent absent None count fetch

let private executeDraw (state: DrawState) (requested: int) (first: int64) : bool =
    match drawTarget state.DrawFrame state.DrawPipeline with
    | None -> false
    | Some surface ->
        let count : int = completeTriangles requested
        if count = 0 then true
        else
            let start : int64 = vertexSpan state first (first + int64 count - 1L)
            if start = 0L then false
            else
                let stride : int64 = int64 state.DrawPipeline.Stride
                let position : int = state.DrawPipeline.Position
                let color : int = state.DrawPipeline.Color
                if state.DrawPipeline.FloatColor then
                    let fetchFloat (index: int) : EnvGraphics.FloatVertex option =
                        Some (fetchFloatVertex (start + int64 index * stride) position color)
                    wrote state.DrawFrame.Image (drawFloat surface state.DrawPipeline count fetchFloat)
                else
                    let fetch (index: int) : EnvGraphics.Vertex =
                        fetchVertex (start + int64 index * stride) position color
                    wrote state.DrawFrame.Image (EnvGraphics.drawProgram surface state.DrawPipeline.Program count fetch)

/// Uniform data and texture are resolved here, so the draw sees the set, buffer
/// and image as they are at submission.
let private executeProcedural (state: ProceduralState) (requested: int) (first: int) : bool =
    match drawTarget state.ProceduralFrame state.ProceduralPipeline with
    | None -> false
    | Some surface ->
        let count : int = completeTriangles requested
        if count = 0 then true
        else
            let address : int64 = VulkanDescriptors.uniformAddress state.ProceduralSet
            let words : int = VulkanDescriptors.uniformWords state.ProceduralSet
            if address = 0L || words <= 0 then false
            else
                match VulkanDescriptors.sampled state.ProceduralSet with
                | None -> false
                | Some texture ->
                    let raster : EnvGraphics.Raster = rasterState state.ProceduralPipeline
                    let vertexData : EnvGraphics.UniformSpan = uniformSpan address words
                    let fragmentData : EnvGraphics.UniformSpan = uniformSpan 0L 0
                    let drawn : bool = EnvGraphics.drawProcedural surface state.ProceduralPipeline.Program raster vertexData fragmentData (Some texture) first count
                    wrote state.ProceduralFrame.Image drawn

let private readIndex (address: int64) (indexBytes: int) : int64 =
    if indexBytes = 2 then int64 (ptrRead16 address &&& 0xFFFF)
    else unsigned32 (int64 (ptrRead32 address))

let private executeIndexed (state: DrawState) (indices: VulkanMemory.Buffer) (indexOffset: int64) (indexBytes: int) (requested: int) (first: int64) (vertexOffset: int) : bool =
    match drawTarget state.DrawFrame state.DrawPipeline with
    | None -> false
    | Some surface ->
        let count : int = completeTriangles requested
        if count = 0 then true
        else
            let width : int64 = int64 indexBytes
            let source : int64 = bufferAddress indices (indexOffset + first * width) (int64 count * width)
            let start : int64 = vertexSpan state 0L 0L
            if source = 0L || start = 0L then false
            else
                let last : int64 = lastVertex state
                let baseVertex : int64 = int64 vertexOffset
                let stride : int64 = int64 state.DrawPipeline.Stride
                let position : int = state.DrawPipeline.Position
                let color : int = state.DrawPipeline.Color
                // The application can rewrite mapped indices at any time, so each
                // is read once and that same value is both checked and used.
                if state.DrawPipeline.FloatColor then
                    let fetchFloat (corner: int) : EnvGraphics.FloatVertex option =
                        let vertex : int64 = readIndex (source + int64 corner * width) indexBytes + baseVertex
                        if vertex < 0L || vertex > last then None
                        else Some (fetchFloatVertex (start + vertex * stride) position color)
                    wrote state.DrawFrame.Image (drawFloat surface state.DrawPipeline count fetchFloat)
                else
                    let fetch (corner: int) : EnvGraphics.Vertex option =
                        let vertex : int64 = readIndex (source + int64 corner * width) indexBytes + baseVertex
                        if vertex < 0L || vertex > last then None
                        else Some (fetchVertex (start + vertex * stride) position color)
                    wrote state.DrawFrame.Image (EnvGraphics.drawProgramChecked surface state.DrawPipeline.Program count fetch)

/// One instance is supported. Zero instances is a legal draw of nothing.
let private validInstances (instanceCount: int64) (firstInstance: int64) : bool =
    let instances : int = int instanceCount
    (instances = 0 || instances = 1) && int firstInstance = 0

let private recordVertices (recorder: VulkanCommands.Recording) (binding: DrawBinding) (count: int) (first: int64) : bool =
    match captureDraw recorder binding with
    | None -> false
    | Some state ->
        append recorder (fun () -> executeDraw state count first)
        true

/// Vertex indices reach the shader as signed 32-bit values.
let private recordProcedural (recorder: VulkanCommands.Recording) (binding: DrawBinding) (count: int) (first: int64) : bool =
    if first + int64 count > 0x7FFFFFFFL then false
    else
        match captureProcedural recorder binding with
        | None -> false
        | Some state ->
            let start : int = int first
            append recorder (fun () -> executeProcedural state count start)
            true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdDraw")>]
let vkCmdDraw (commandBuffer: int64) (vertexCount: int64) (instanceCount: int64) (firstVertex: int64) (firstInstance: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match captureBinding recorder with
        | None -> poison recorder
        | Some binding ->
            let vertices : int = int vertexCount
            if vertices < 0 || not (validInstances instanceCount firstInstance) then poison recorder
            else
                let count : int = if int instanceCount = 0 then 0 else vertices
                let first : int64 = unsigned32 firstVertex
                let recorded : bool =
                    if binding.BoundPipeline.Procedural then recordProcedural recorder binding count first
                    else recordVertices recorder binding count first
                if not recorded then poison recorder
    0L

/// Indexed draws need vertex inputs: procedural vertices are always sequential.
let private captureIndexed (recorder: VulkanCommands.Recording) : DrawState option =
    match captureBinding recorder with
    | None -> None
    | Some binding -> captureDraw recorder binding

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vkCmdDrawIndexed")>]
let vkCmdDrawIndexed (commandBuffer: int64) (indexCount: int64) (instanceCount: int64) (firstIndex: int64) (vertexOffset: int64) (firstInstance: int64) : int64 =
    match recording commandBuffer with
    | None -> ()
    | Some recorder ->
        match captureIndexed recorder with
        | None -> poison recorder
        | Some state ->
            match recorder.Index with
            | None -> poison recorder
            | Some indices ->
                let requested : int = int indexCount
                if requested < 0 || not (validInstances instanceCount firstInstance) then poison recorder
                else
                    let count : int = if int instanceCount = 0 then 0 else requested
                    let first : int64 = unsigned32 firstIndex
                    let baseVertex : int = int vertexOffset
                    let indexOffset : int64 = recorder.IndexOffset
                    let indexBytes : int = recorder.IndexBytes
                    append recorder (fun () -> executeIndexed state indices indexOffset indexBytes count first baseVertex)
    0L

// ---------------------------------------------------------------------------
// Window presentation (RBT SDK, not a Vulkan command)
// ---------------------------------------------------------------------------

/// True for a window-sized color image in TRANSFER_SRC_OPTIMAL whose latest write
/// belongs to a submission the application has waited for with a fence.
let private presentable (image: VulkanMemory.Image) : bool =
    image.Format = colorFormat
    && hasBits image.Usage (imageColorAttachment ||| imageTransferSource)
    && image.Layout = layoutTransferSource
    && image.LastWrite <> 0L
    && image.LastWrite <= observedSubmission
    && image.Width = presentWidth ()
    && image.Height = presentHeight ()

/// The caller holds busy, so the image and device can not change underneath. The
/// window is claimed only once everything else about the request is acceptable.
let private presentImage (handle: int64) : bool =
    if not (renderPresentReady ()) then false
    else
        match getImage handle with
        | None -> false
        | Some image ->
            if not (presentable image) then false
            else
                match target image with
                | None -> false
                | Some surface ->
                    if claimWindow () then EnvGraphics.present surface else false

/// Exported to applications as rbt_window_present_vk_image. Returns 0 only when
/// the compositor accepted the image, else -1. The compositor keeps its own
/// snapshot, so the image can be reused as soon as this returns.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_vk_window_present_image")>]
let windowPresentImage (device: int64) (image: int64) : int64 =
    if not (validDevice device) || lost || busy then -1L
    else
        busy <- true
        let accepted : bool = presentImage image
        busy <- false
        if accepted then 0L else -1L
