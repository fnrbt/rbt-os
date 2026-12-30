/// GLES2 C ABI over EnvGraphics: buffers, textures, triangle draws, clears and readback.
/// Every entry point is a no-op without a current context. Valid GL this subset cannot
/// render records GL_INVALID_OPERATION rather than drawing something else.
module PosixGles

open EnvironmentRuntime
open PosixGlesState

let private invalidEnum = 0x0500
let private invalidValue = 0x0501
let private invalidOperation = 0x0502
let private outOfMemory = 0x0505
let private invalidFramebufferOperation = 0x0506
let private framebufferComplete = 0x8CD5

let private unsignedByte = 0x1401
let private unsignedShort = 0x1403
let private lineLoop = 2
let private triangleFan = 6
let private rgbaFormat = 0x1908
let private bgraFormat = 0x80E1 // GL_BGRA_EXT
let private maxAddress = 0x7FFFFFFFFFFFFFFFL

let private isSlot (store: PosixGlesStorage.Store) (index: int) : bool =
    index >= 0 && index < store.Attributes.Length

/// Records a storage result; 0 is success.
let private report (state: State) (code: int) : unit =
    if code <> 0 then error state code

/// What a clear, draw or read acts on: the bound framebuffer object, else an EGL surface.
type RenderTarget =
    { Target: EnvGraphics.Target
      Width: int
      Height: int
      DepthBits: int
      Framebuffer: bool }

/// `surface` stands for framebuffer 0. None means the error is already recorded.
let private resolve (state: State) (surface: PosixEgl.Surface) : RenderTarget option =
    let framebuffers : PosixFbo.State = state.Framebuffers
    if PosixFbo.binding framebuffers = 0 then
        let resolved : RenderTarget =
            { Target = surface.Target
              Width = surface.Width
              Height = surface.Height
              DepthBits = surface.DepthBits
              Framebuffer = false }
        Some resolved
    elif PosixFbo.status framebuffers <> framebufferComplete then
        error state invalidFramebufferOperation
        None
    else
        match PosixFbo.target framebuffers with
        | None ->
            error state outOfMemory
            None
        | Some target ->
            let resolved : RenderTarget =
                { Target = target
                  Width = PosixFbo.width framebuffers
                  Height = PosixFbo.height framebuffers
                  DepthBits = 0
                  Framebuffer = true }
            Some resolved

let private pack (a: int) (r: int) (g: int) (b: int) : uint32 =
    ((uint32 a &&& 0xFFu) <<< 24)
    ||| ((uint32 r &&& 0xFFu) <<< 16)
    ||| ((uint32 g &&& 0xFFu) <<< 8)
    ||| (uint32 b &&& 0xFFu)

/// Float32 bits of both attributes at one array index.
let private fetchVertex (position: PosixGlesStorage.Attribute) (other: PosixGlesStorage.Attribute) (index: int64) : EnvGraphics.FloatVertex =
    { X = PosixGlesStorage.fetch position index 0
      Y = PosixGlesStorage.fetch position index 1
      Z = PosixGlesStorage.fetch position index 2
      W = PosixGlesStorage.fetch position index 3
      R = PosixGlesStorage.fetch other index 0
      G = PosixGlesStorage.fetch other index 1
      B = PosixGlesStorage.fetch other index 2
      A = PosixGlesStorage.fetch other index 3 }

/// Clamped, nearest UNORM8. NaN fails both comparisons and becomes 0.
let private channel (value: float32) : int =
    if value >= 1.0f then 255
    elif value > 0.0f then int (value * 255.0f + 0.5f)
    else 0

/// Largest of `count` indices, or -1 if any is negative. The range must already be validated.
let private maxIndex (store: PosixGlesStorage.Store) (kind: int) (pointer: int64) (count: int) : int64 =
    let mutable largest : int = 0
    let mutable valid : bool = true
    let mutable i : int = 0
    while valid && i < count do
        let index : int = PosixGlesStorage.readIndex store kind pointer i
        if index < 0 then valid <- false
        elif index > largest then largest <- index
        i <- i + 1
    if valid then int64 largest else -1L

/// Draws from cached GPU buffers. A failed upload is an error, never a per-vertex fallback.
let private drawCached (store: PosixGlesStorage.Store) (target: EnvGraphics.Target) (program: Executable) (raster: EnvGraphics.Raster) (texture: EnvGraphics.Texture option) (position: PosixGlesStorage.Attribute) (other: PosixGlesStorage.Attribute) (kind: int) (first: int) (count: int) : bool =
    match PosixGlesStorage.geometry position other with
    | None -> false
    | Some geometry ->
        let indices : EnvGraphics.Indices option =
            if kind = unsignedByte then PosixGlesStorage.indices8 store
            elif kind = unsignedShort then PosixGlesStorage.indices store
            else None
        let ready : bool =
            match indices with
            | Some _ -> true
            | None -> kind = 0
        if not ready then false
        else
            EnvGraphics.drawGeometry target program.Native raster program.Uniforms.Vertex program.Uniforms.Fragment texture geometry indices first count

/// Validates the arrays of a nonempty draw, then renders it. kind = 0 means not indexed;
/// otherwise the `count` indices at pointer are known to be readable.
let private submit (state: State) (surface: RenderTarget) (program: Executable) (mode: int) (first: int) (count: int) (kind: int) (pointer: int64) : unit =
    let store = state.Storage
    let indexed : bool = kind <> 0
    let position : PosixGlesStorage.Attribute = store.Attributes.[program.Position]
    let other : PosixGlesStorage.Attribute =
        if program.Color < 0 then store.Disabled else store.Attributes.[program.Color]
    let last : int64 =
        if indexed then maxIndex store kind pointer count
        else int64 first + int64 count - 1L
    if last < 0L || not (PosixGlesStorage.isReadable position last)
       || not (PosixGlesStorage.isReadable other last) then
        error state invalidOperation
    else
        let textured : bool = program.Uniforms.TextureUnit >= 0
        // Sampling the texture being drawn into is undefined in GL; it is refused here.
        let feedback : bool =
            textured && surface.Framebuffer && PosixFbo.feedback state.Framebuffers store
        let texture : EnvGraphics.Texture option =
            if textured && not feedback then PosixGlesStorage.texture store else None
        let complete : bool =
            match texture with
            | Some _ -> true
            | None -> not textured
        if not complete then error state invalidOperation
        elif not (PosixRaster.cullAll state mode) then
            PosixShaders.orient program.Uniforms surface.Framebuffer
            let raster : EnvGraphics.Raster =
                PosixRaster.pipeline state mode surface.DepthBits surface.Framebuffer
            // The GPU indexes only uint16 from a whole-index offset. Byte buffers are widened one
            // index per byte, so their byte offset is already the first index.
            let firstIndex : int64 = if kind = unsignedByte then pointer else pointer / 2L
            let aligned : bool =
                kind = unsignedByte || (kind = unsignedShort && pointer % 2L = 0L)
            let cachedIndices : bool =
                not indexed
                || (aligned && PosixGlesStorage.hasElements store
                    && pointer >= 0L && firstIndex <= 0x7FFFFFFFL)
            // Fans and line loops expand their indices, so they cannot use cached buffers as is.
            let expands : bool = mode = triangleFan || mode = lineLoop
            let drawn : bool =
                if not expands && cachedIndices && PosixGlesStorage.canCache position other then
                    let start : int = if indexed then int firstIndex else first
                    drawCached store surface.Target program raster texture position other kind start count
                else
                    EnvGraphics.drawResources surface.Target program.Native raster program.Uniforms.Vertex program.Uniforms.Fragment texture (PosixRaster.outputCount mode count) (fun i ->
                        let source : int = PosixRaster.sourceIndex mode count i
                        let index : int64 =
                            if indexed then int64 (PosixGlesStorage.readIndex store kind pointer source)
                            else int64 first + int64 source
                        fetchVertex position other index)
            if not drawn then error state outOfMemory

/// Shared by glDrawArrays (kind = 0) and glDrawElements (first = 0).
let private draw (binding: PosixEgl.Binding) (mode: int) (first: int) (count: int) (kind: int) (pointer: int64) : unit =
    let state = binding.State
    let store = state.Storage
    let consumed : int = PosixRaster.drawCount state mode first count
    // Linked, not LinkSucceeded: a failed relink leaves the installed code drawable.
    let installed : Executable option =
        match state.CurrentProgram with
        | None -> None
        | Some current -> current.Linked
    match installed with
    | None -> error state invalidOperation
    | Some program ->
        match resolve state binding.Draw with
        | None -> ()
        | Some surface ->
            if consumed > 0 && state.Width > 0 && state.Height > 0 then
                // The renderer has no partial viewport.
                let isFull : bool =
                    state.X = 0 && state.Y = 0
                    && state.Width = surface.Width && state.Height = surface.Height
                let validSlots : bool =
                    isSlot store program.Position && (program.Color = -1 || isSlot store program.Color)
                if not isFull || not validSlots then error state invalidOperation
                else
                    let code : int =
                        if kind = 0 then 0 else PosixGlesStorage.indexRange store kind pointer consumed
                    if code <> 0 then error state code
                    else submit state surface program mode first consumed kind pointer

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetError")>]
let glGetError () : int =
    match PosixEgl.current () with
    | None -> 0
    | Some binding ->
        let code = binding.State.Error
        binding.State.Error <- 0
        code

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glViewport")>]
let glViewport (x: int) (y: int) (width: int) (height: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state = binding.State
        // Whether the rectangle covers the target is checked by each draw.
        if width < 0 || height < 0 then error state invalidValue
        else
            state.X <- x
            state.Y <- y
            state.Width <- width
            state.Height <- height

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glClearColor")>]
let glClearColor (red: float32) (green: float32) (blue: float32) (alpha: float32) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        binding.State.Clear <- pack (channel alpha) (channel red) (channel green) (channel blue)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glClear")>]
let glClear (mask: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        match resolve binding.State binding.Draw with
        | None -> ()
        | Some surface -> PosixRaster.clear binding.State surface.Target surface.DepthBits mask

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGenBuffers")>]
let glGenBuffers (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixGlesStorage.genBuffers binding.State.Storage count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDeleteBuffers")>]
let glDeleteBuffers (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixGlesStorage.deleteBuffers binding.State.Storage count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBindBuffer")>]
let glBindBuffer (target: int) (id: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixGlesStorage.bindBuffer binding.State.Storage target id)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBufferData")>]
let glBufferData (target: int) (size: int64) (data: int64) (usage: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        report binding.State (PosixGlesStorage.bufferData binding.State.Storage target size data usage)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGenTextures")>]
let glGenTextures (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixGlesStorage.genTextures binding.State.Storage count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDeleteTextures")>]
let glDeleteTextures (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state : State = binding.State
        report state (PosixFbo.deleteTextures state.Framebuffers state.Storage count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBindTexture")>]
let glBindTexture (target: int) (id: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixGlesStorage.bindTexture binding.State.Storage target id)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glTexImage2D")>]
let glTexImage2D (target: int) (level: int) (internalFormat: int) (width: int) (height: int) (border: int) (format: int) (kind: int) (pixels: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        report binding.State
            (PosixGlesStorage.texImage2D binding.State.Storage target level internalFormat width height border format kind pixels)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glTexParameteri")>]
let glTexParameteri (target: int) (name: int) (value: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        report binding.State (PosixGlesStorage.texParameteri binding.State.Storage target name value)

let private setEnabled (index: int) (enabled: bool) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let store = binding.State.Storage
        if isSlot store index then store.Attributes.[index].Enabled <- enabled
        else error binding.State invalidValue

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glEnableVertexAttribArray")>]
let glEnableVertexAttribArray (index: int) : unit = setEnabled index true

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDisableVertexAttribArray")>]
let glDisableVertexAttribArray (index: int) : unit = setEnabled index false

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glVertexAttribPointer")>]
let glVertexAttribPointer (index: int) (size: int) (kind: int) (normalized: byte) (stride: int) (pointer: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        report binding.State
            (PosixGlesStorage.vertexAttribPointer binding.State.Storage index size kind normalized stride pointer)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDrawArrays")>]
let glDrawArrays (mode: int) (first: int) (count: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> draw binding mode first count 0 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDrawElements")>]
let glDrawElements (mode: int) (count: int) (kind: int) (indices: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        // Core GLES2 index types; UNSIGNED_INT needs an extension this context does not offer.
        if kind <> unsignedByte && kind <> unsignedShort then error binding.State invalidEnum
        else draw binding mode 0 count kind indices

/// Completion is already synchronous: Render.Service.Session.ExecuteForPresent idles the device
/// and settles its fences before each render call returns, even without a present. No
/// asynchronous queue stays resident, and context ownership means no command of this context
/// can be pending here. So there is nothing to submit or wait for, and other contexts are not
/// waited on; only a renderer that is not ready breaks the contract.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glFinish")>]
let glFinish () : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> if not (renderReady ()) then error binding.State invalidOperation

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glReadPixels")>]
let glReadPixels (x: int) (y: int) (width: int) (height: int) (format: int) (kind: int) (pixels: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state = binding.State
        let bgra : bool = format = bgraFormat
        let knownFormat = (format >= 0x1906 && format <= 0x1908) || bgra
        let knownKind = kind = 0x1401 || kind = 0x8033 || kind = 0x8034 || kind = 0x8363
        if not knownFormat || not knownKind then error state invalidEnum
        elif width < 0 || height < 0 then error state invalidValue
        elif (format <> rgbaFormat && not bgra) || kind <> unsignedByte then error state invalidOperation
        else
            match resolve state binding.Read with
            | None -> ()
            | Some surface ->
                if width > 0 && height > 0 then
                    if x < 0 || y < 0 || x > surface.Width - width || y > surface.Height - height then
                        error state invalidOperation
                    elif pixels <= 0L || int64 width * int64 height > (maxAddress - pixels) / 4L then
                        error state invalidValue
                    else
                        // GL's first row is the bottom one. Framebuffer objects are stored that
                        // way; EGL surfaces are stored top row first.
                        let framebuffer : bool = surface.Framebuffer
                        let top : int = if framebuffer then y else surface.Height - y - height
                        let put (px: int) (py: int) (argb: uint32) : unit =
                            let row : int = if framebuffer then py else height - 1 - py
                            let offset : int64 = int64 row * int64 width + int64 px
                            // Little-endian packed ARGB is already B, G, R, A in memory.
                            let packed : uint32 =
                                if bgra then argb
                                else
                                    (argb &&& 0xFF00FF00u)
                                    ||| ((argb >>> 16) &&& 0xFFu)
                                    ||| ((argb &&& 0xFFu) <<< 16)
                            ptrWrite32 (pixels + offset * 4L) (int packed)
                        if not (EnvGraphics.readPixels surface.Target x top width height put) then
                            error state outOfMemory

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetIntegerv")>]
let glGetIntegerv (name: int) (values: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state = binding.State
        let isViewport = name = 0x0BA2
        let framebuffer : int = PosixFbo.binding state.Framebuffers
        let isFramebuffer : bool = name = 0x8CA6
        // -1 marks an unknown name; only a framebuffer name can use the sign bit.
        let scalar : int =
            if name >= 0x0D52 && name <= 0x0D55 then 8          // RED, GREEN, BLUE, ALPHA_BITS
            elif name = 0x0D56 then (if framebuffer <> 0 then 0 else binding.Draw.DepthBits) // DEPTH_BITS
            elif name = 0x0D57 then 0                           // STENCIL_BITS
            elif name = 0x80A8 || name = 0x80A9 then 0          // SAMPLE_BUFFERS, SAMPLES
            elif isFramebuffer then framebuffer                 // FRAMEBUFFER_BINDING
            elif name = 0x8869 then state.Storage.Attributes.Length // MAX_VERTEX_ATTRIBS
            elif name = 0x8B9A then 0x1401                      // IMPLEMENTATION_COLOR_READ_TYPE
            elif name = 0x8B9B then 0x1908                      // IMPLEMENTATION_COLOR_READ_FORMAT
            else PosixRaster.getInteger state name
        if not isViewport && not isFramebuffer && scalar < 0 then error state invalidEnum
        elif values <= 0L || values > maxAddress - 16L then error state invalidValue
        elif isViewport then
            ptrWrite32 values state.X
            ptrWrite32 (values + 4L) state.Y
            ptrWrite32 (values + 8L) state.Width
            ptrWrite32 (values + 12L) state.Height
        else ptrWrite32 values scalar
