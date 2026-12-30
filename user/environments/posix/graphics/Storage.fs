/// GLES2 buffer and texture objects, vertex arrays, and the GPU copies cached from them.
/// Operations return a GL error code, 0 on success. An error leaves the state unchanged, except
/// that GL_OUT_OF_MEMORY is also returned when a superseded resource refuses release.
module PosixGlesStorage

open EnvironmentRuntime

let private invalidEnum : int = 0x0500
let private invalidValue : int = 0x0501
let private invalidOperation : int = 0x0502
let private outOfMemory : int = 0x0505

let private attributeCount : int = 8
let private objectCount : int = 256
let private layoutCount : int = 4
let private maxTextureSize : int = 4096
let private oneBits : int = 0x3F800000
let private maxAddress : int64 = 0x7FFFFFFFFFFFFFFFL

// One uploaded vertex layout, held by the position's buffer. The second attribute may read another
// buffer, whose mutation also drops the entry. A disabled one is keyed as all zeros.
type GeometryEntry =
    { Geometry: EnvGraphics.Geometry
      PositionOffset: int64
      PositionSize: int
      PositionStride: int
      OtherEnabled: bool
      OtherBuffer: uint32
      OtherOffset: int64
      OtherSize: int
      OtherStride: int }

type Buffer =
    { BufferName: uint32
      mutable Data: int64 // owned pages; 0 when empty
      mutable DataPages: int
      mutable Bytes: int64
      Layouts: GeometryEntry option[]
      mutable NextLayout: int // next slot to replace
      mutable IndexCache: EnvGraphics.Indices option // contents read as UNSIGNED_SHORT
      mutable ByteIndexCache: EnvGraphics.Indices option } // contents read as UNSIGNED_BYTE, widened

type Attribute =
    { mutable Enabled: bool
      mutable Size: int
      mutable Stride: int // bytes between vertices; 0 = tightly packed
      mutable Address: int64 // offset into Buffer, or a client address without one
      mutable Buffer: Buffer option }

type Texture =
    { TextureName: uint32
      mutable WasBound: bool // a generated name is not a texture until first bound
      mutable Deleted: bool // the name is gone; attachments may still hold the image
      mutable Attachments: int
      mutable Texels: int64 // owned RGBA8 pages awaiting upload; 0 once uploaded or without an image
      mutable TexelPages: int
      mutable TextureWidth: int
      mutable TextureHeight: int
      mutable WrapS: int
      mutable WrapT: int
      mutable MinFilter: int
      mutable MagFilter: int
      mutable TextureCache: EnvGraphics.Texture option // the only copy of the image once uploaded
      mutable TargetCache: EnvGraphics.Target option } // aliases TextureCache

type Store =
    { Attributes: Attribute[]
      Disabled: Attribute
      Buffers: Buffer option[]
      mutable NextBuffer: uint32
      mutable ArrayBuffer: Buffer option
      mutable ElementBuffer: Buffer option
      Textures: Texture option[]
      mutable NextTexture: uint32
      DefaultTexture: Texture
      mutable BoundTexture: Texture
      // Opaque black texel sampled in place of every incomplete texture.
      mutable BlackTexture: EnvGraphics.Texture option }

// ---- Construction ----

let private newAttribute () : Attribute =
    let attribute : Attribute =
        { Enabled = false; Size = 4; Stride = 0; Address = 0L; Buffer = None }
    attribute

let private newBuffer (name: uint32) : Buffer =
    let layouts : GeometryEntry option[] = Array.zeroCreate layoutCount
    let mutable i : int = 0
    while i < layoutCount do
        layouts.[i] <- None
        i <- i + 1
    let buffer : Buffer =
        { BufferName = name
          Data = 0L
          DataPages = 0
          Bytes = 0L
          Layouts = layouts
          NextLayout = 0
          IndexCache = None
          ByteIndexCache = None }
    buffer

let private newTexture (name: uint32) : Texture =
    let texture : Texture =
        { TextureName = name
          WasBound = false
          Deleted = false
          Attachments = 0
          Texels = 0L
          TexelPages = 0
          TextureWidth = 0
          TextureHeight = 0
          WrapS = 0x2901
          WrapT = 0x2901
          MinFilter = 0x2702
          MagFilter = 0x2601
          TextureCache = None
          TargetCache = None }
    texture

let create () : Store =
    let attributes : Attribute[] = Array.zeroCreate attributeCount
    let mutable i : int = 0
    while i < attributeCount do
        attributes.[i] <- newAttribute ()
        i <- i + 1
    let buffers : Buffer option[] = Array.zeroCreate objectCount
    let textures : Texture option[] = Array.zeroCreate objectCount
    i <- 0
    while i < objectCount do
        buffers.[i] <- None
        textures.[i] <- None
        i <- i + 1
    let defaultTexture : Texture = newTexture 0u
    let store : Store =
        { Attributes = attributes
          Disabled = newAttribute ()
          Buffers = buffers
          NextBuffer = 1u
          ArrayBuffer = None
          ElementBuffer = None
          Textures = textures
          NextTexture = 1u
          DefaultTexture = defaultTexture
          BoundTexture = defaultTexture
          BlackTexture = None }
    store

// ---- Native memory ----

let private isClientRange (address: int64) (size: int64) : bool =
    address > 0L && size <= maxAddress - address

let private pagesFor (size: int64) : int = int ((size + 4095L) / 4096L)

let private release (address: int64) (pages: int) : bool =
    if pages = 0 then true else freePages address pages

/// Copies in the widest unit the source alignment allows; target is page aligned.
let private copyBytes (source: int64) (target: int64) (size: int64) : unit =
    let mutable offset : int64 = 0L
    if (source &&& 7L) = 0L then
        while offset + 8L <= size do
            ptrWrite64 (target + offset) (ptrRead64 (source + offset))
            offset <- offset + 8L
    if (source &&& 3L) = 0L then
        while offset + 4L <= size do
            ptrWrite32 (target + offset) (ptrRead32 (source + offset))
            offset <- offset + 4L
    while offset < size do
        ptrWrite8 (target + offset) (ptrRead8 (source + offset))
        offset <- offset + 1L

/// Fills pages from client memory, or with zeros when source is null.
let private fillPages (source: int64) (target: int64) (size: int64) (pages: int) : unit =
    if source <> 0L then copyBytes source target size
    else
        let total : int64 = int64 pages * 4096L
        let mutable offset : int64 = 0L
        while offset < total do
            ptrWrite64 (target + offset) 0L
            offset <- offset + 8L

// ---- GPU caches and release ----

// Ownership is always dropped before a release call, so nothing is released twice.

let private dropLayout (buffer: Buffer) (slot: int) : bool =
    match buffer.Layouts.[slot] with
    | None -> true
    | Some entry ->
        buffer.Layouts.[slot] <- None
        EnvGraphics.destroyGeometry entry.Geometry

let private dropBufferCaches (buffer: Buffer) : bool =
    let mutable ok : bool = true
    let mutable i : int = 0
    while i < layoutCount do
        if not (dropLayout buffer i) then ok <- false
        i <- i + 1
    match buffer.IndexCache with
    | None -> ()
    | Some cached ->
        buffer.IndexCache <- None
        if not (EnvGraphics.destroyIndices cached) then ok <- false
    match buffer.ByteIndexCache with
    | None -> ()
    | Some cached ->
        buffer.ByteIndexCache <- None
        if not (EnvGraphics.destroyIndices cached) then ok <- false
    ok

/// Drops every geometry whose second attribute reads the named buffer, whichever buffer holds it.
/// Must run before that buffer's contents or name go away.
let private dropDependents (s: Store) (name: uint32) : bool =
    let mutable ok : bool = true
    let mutable i : int = 0
    while i < objectCount do
        match s.Buffers.[i] with
        | None -> ()
        | Some holder ->
            let mutable slot : int = 0
            while slot < layoutCount do
                let depends : bool =
                    match holder.Layouts.[slot] with
                    | None -> false
                    | Some entry -> entry.OtherEnabled && entry.OtherBuffer = name
                if depends then
                    if not (dropLayout holder slot) then ok <- false
                slot <- slot + 1
        i <- i + 1
    ok

/// Installs new contents, releasing the caches and pages they replace.
let private replaceData (buffer: Buffer) (data: int64) (pages: int) (size: int64) : bool =
    let oldData : int64 = buffer.Data
    let oldPages : int = buffer.DataPages
    buffer.Data <- data
    buffer.DataPages <- pages
    buffer.Bytes <- size
    let cachesDropped : bool = dropBufferCaches buffer
    let pagesFreed : bool = release oldData oldPages
    cachesDropped && pagesFreed

/// Releases the render target before the texture it aliases.
let private dropTextureCache (texture: Texture) : bool =
    let mutable ok : bool = true
    match texture.TargetCache with
    | None -> ()
    | Some target ->
        texture.TargetCache <- None
        if not (EnvGraphics.destroy target) then ok <- false
    match texture.TextureCache with
    | None -> ()
    | Some cached ->
        texture.TextureCache <- None
        if not (EnvGraphics.destroyTexture cached) then ok <- false
    ok

let private replaceImage (texture: Texture) (texels: int64) (pages: int) (width: int) (height: int) : bool =
    let oldTexels : int64 = texture.Texels
    let oldPages : int = texture.TexelPages
    texture.Texels <- texels
    texture.TexelPages <- pages
    texture.TextureWidth <- width
    texture.TextureHeight <- height
    let cacheDropped : bool = dropTextureCache texture
    let pagesFreed : bool = release oldTexels oldPages
    cacheDropped && pagesFreed

/// Marks an object whose name is gone; its image lasts until the final attachment is released.
let private retireTexture (texture: Texture) : bool =
    texture.Deleted <- true
    if texture.Attachments > 0 then true else replaceImage texture 0L 0 0 0

// ---- Names ----

let private hasBuffer (buffer: Buffer option) : bool =
    match buffer with
    | None -> false
    | Some _ -> true

let private hasTexture (texture: Texture option) : bool =
    match texture with
    | None -> false
    | Some _ -> true

// Names are GLuint, so they are compared as uint32. Generated names stay in 1..0x7FFFFFFF.
let private nameAfter (name: uint32) : uint32 =
    if name >= 0x7FFFFFFFu then 1u else name + 1u

let private nameAt (names: int64) (index: int) : uint32 =
    uint32 (ptrRead32 (names + int64 index * 4L))

let private checkNames (count: int) (names: int64) : int =
    if count < 0 then invalidValue
    elif count > 0 && not (isClientRange names (int64 count * 4L)) then invalidValue
    else 0

let private bufferSlot (s: Store) (name: uint32) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < objectCount do
        match s.Buffers.[i] with
        | None -> ()
        | Some buffer -> if buffer.BufferName = name then found <- i
        i <- i + 1
    found

let private textureSlot (s: Store) (name: uint32) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < objectCount do
        match s.Textures.[i] with
        | None -> ()
        | Some texture -> if texture.TextureName = name then found <- i
        i <- i + 1
    found

/// Creates the object in the first free slot; None when the table is full.
let private addBuffer (s: Store) (name: uint32) : Buffer option =
    let mutable slot : int = 0
    while slot < objectCount && hasBuffer s.Buffers.[slot] do
        slot <- slot + 1
    if slot = objectCount then None
    else
        let added : Buffer option = Some (newBuffer name)
        s.Buffers.[slot] <- added
        added

let private addTexture (s: Store) (name: uint32) : Texture option =
    let mutable slot : int = 0
    while slot < objectCount && hasTexture s.Textures.[slot] do
        slot <- slot + 1
    if slot = objectCount then None
    else
        let added : Texture option = Some (newTexture name)
        s.Textures.[slot] <- added
        added

let private isNamed (buffer: Buffer option) (name: uint32) : bool =
    match buffer with
    | None -> false
    | Some b -> b.BufferName = name

// ---- Buffers ----

let genBuffers (s: Store) (count: int) (namesPtr: int64) : int =
    let failure : int = checkNames count namesPtr
    if failure <> 0 then failure
    else
        let mutable free : int = 0
        let mutable i : int = 0
        while i < objectCount do
            if not (hasBuffer s.Buffers.[i]) then free <- free + 1
            i <- i + 1
        if count > free then outOfMemory
        else
            i <- 0
            while i < count do
                let mutable name : uint32 = s.NextBuffer
                while bufferSlot s name >= 0 do
                    name <- nameAfter name
                s.NextBuffer <- nameAfter name
                let added : Buffer option = addBuffer s name
                ptrWrite32 (namesPtr + int64 i * 4L) (int name)
                i <- i + 1
            0

/// Unbinds a buffer everywhere. Attribute offsets are cleared so that they cannot be read as
/// client addresses.
let private detachBuffer (s: Store) (name: uint32) : unit =
    if isNamed s.ArrayBuffer name then s.ArrayBuffer <- None
    if isNamed s.ElementBuffer name then s.ElementBuffer <- None
    let mutable i : int = 0
    while i < attributeCount do
        let attribute : Attribute = s.Attributes.[i]
        if isNamed attribute.Buffer name then
            attribute.Buffer <- None
            attribute.Address <- 0L
        i <- i + 1

let deleteBuffers (s: Store) (count: int) (namesPtr: int64) : int =
    let mutable result : int = checkNames count namesPtr
    if result = 0 then
        let mutable i : int = 0
        while i < count do
            let name : uint32 = nameAt namesPtr i
            let slot : int = if name = 0u then -1 else bufferSlot s name
            if slot >= 0 then
                match s.Buffers.[slot] with
                | None -> ()
                | Some buffer ->
                    if not (dropDependents s name) then result <- outOfMemory
                    detachBuffer s name
                    s.Buffers.[slot] <- None
                    if not (replaceData buffer 0L 0 0L) then result <- outOfMemory
            i <- i + 1
    result

let bindBuffer (s: Store) (target: int) (name: int) : int =
    if target <> 0x8892 && target <> 0x8893 then invalidEnum
    else
        let key : uint32 = uint32 name
        let slot : int = if key = 0u then -1 else bufferSlot s key
        let next : Buffer option =
            if key = 0u then None
            elif slot >= 0 then s.Buffers.[slot]
            else addBuffer s key
        if key <> 0u && not (hasBuffer next) then outOfMemory
        else
            if target = 0x8892 then s.ArrayBuffer <- next else s.ElementBuffer <- next
            0

let bufferData (s: Store) (target: int) (size: int64) (data: int64) (usage: int) : int =
    if target <> 0x8892 && target <> 0x8893 then invalidEnum
    elif usage <> 0x88E0 && usage <> 0x88E4 && usage <> 0x88E8 then invalidEnum
    elif size < 0L then invalidValue
    else
        let bound : Buffer option = if target = 0x8892 then s.ArrayBuffer else s.ElementBuffer
        match bound with
        | None -> invalidOperation
        | Some buffer ->
            if size > int64 Rbt.Gpu.Render.Portable.MaxGrantBytes then outOfMemory
            elif size > 0L && data <> 0L && not (isClientRange data size) then invalidValue
            else
                let pages : int = pagesFor size
                let memory : int64 = if pages = 0 then 0L else allocatePages pages
                if pages > 0 && memory = 0L then outOfMemory
                else
                    if pages > 0 then fillPages data memory size pages
                    let dependentsDropped : bool = dropDependents s buffer.BufferName
                    let replaced : bool = replaceData buffer memory pages size
                    if dependentsDropped && replaced then 0 else outOfMemory

// ---- Textures ----

let genTextures (s: Store) (count: int) (namesPtr: int64) : int =
    let failure : int = checkNames count namesPtr
    if failure <> 0 then failure
    else
        let mutable free : int = 0
        let mutable i : int = 0
        while i < objectCount do
            if not (hasTexture s.Textures.[i]) then free <- free + 1
            i <- i + 1
        if count > free then outOfMemory
        else
            i <- 0
            while i < count do
                let mutable name : uint32 = s.NextTexture
                while textureSlot s name >= 0 do
                    name <- nameAfter name
                s.NextTexture <- nameAfter name
                let added : Texture option = addTexture s name
                ptrWrite32 (namesPtr + int64 i * 4L) (int name)
                i <- i + 1
            0

let deleteTextures (s: Store) (count: int) (namesPtr: int64) : int =
    let mutable result : int = checkNames count namesPtr
    if result = 0 then
        let mutable i : int = 0
        while i < count do
            let name : uint32 = nameAt namesPtr i
            let slot : int = if name = 0u then -1 else textureSlot s name
            if slot >= 0 then
                match s.Textures.[slot] with
                | None -> ()
                | Some texture ->
                    if s.BoundTexture.TextureName = name then s.BoundTexture <- s.DefaultTexture
                    s.Textures.[slot] <- None
                    if not (retireTexture texture) then result <- outOfMemory
            i <- i + 1
    result

// TEXTURE_CUBE_MAP is valid GLES2 but unsupported.
let private checkTextureTarget (target: int) : int =
    if target = 0x0DE1 then 0
    elif target = 0x8513 then invalidOperation
    else invalidEnum

let bindTexture (s: Store) (target: int) (name: int) : int =
    let failure : int = checkTextureTarget target
    let key : uint32 = uint32 name
    if failure <> 0 then failure
    elif key = 0u then
        s.BoundTexture <- s.DefaultTexture
        0
    else
        let slot : int = textureSlot s key
        let next : Texture option = if slot >= 0 then s.Textures.[slot] else addTexture s key
        match next with
        | None -> outOfMemory
        | Some texture ->
            texture.WasBound <- true
            s.BoundTexture <- texture
            0

// ALPHA, RGB, RGBA, LUMINANCE and LUMINANCE_ALPHA; only RGBA is supported.
let private isPixelFormat (format: int) : bool = format >= 0x1906 && format <= 0x190A

let texImage2D (s: Store) (target: int) (level: int) (internalFormat: int) (width: int) (height: int) (border: int) (format: int) (kind: int) (pixels: int64) : int =
    let isCubeFace : bool = target >= 0x8515 && target <= 0x851A
    let isKnownKind : bool = kind = 0x1401 || kind = 0x8033 || kind = 0x8034 || kind = 0x8363
    if target <> 0x0DE1 && not isCubeFace then invalidEnum
    elif not (isPixelFormat format) || not isKnownKind then invalidEnum
    elif not (isPixelFormat internalFormat) || border <> 0 then invalidValue
    elif level < 0 || level > 12 then invalidValue // log2 of maxTextureSize
    elif width < 0 || height < 0 || width > maxTextureSize || height > maxTextureSize then invalidValue
    elif isCubeFace || level > 0 then invalidOperation
    elif internalFormat <> format || format <> 0x1908 || kind <> 0x1401 then invalidOperation
    else
        // RGBA8 rows are multiples of 4 bytes, so the default unpack alignment adds no padding.
        let size : int64 = int64 width * int64 height * 4L
        if size > int64 Rbt.Gpu.Render.Portable.MaxGrantBytes then outOfMemory
        elif size > 0L && pixels <> 0L && not (isClientRange pixels size) then invalidValue
        else
            let pages : int = pagesFor size
            let memory : int64 = if pages = 0 then 0L else allocatePages pages
            if pages > 0 && memory = 0L then outOfMemory
            else
                if pages > 0 then fillPages pixels memory size pages
                if replaceImage s.BoundTexture memory pages width height then 0 else outOfMemory

let private checkParameter (pname: int) (value: int) : int =
    if pname = 0x2800 then
        if value = 0x2600 || value = 0x2601 then 0 else invalidEnum
    elif pname = 0x2801 then
        if value = 0x2600 || value = 0x2601 || (value >= 0x2700 && value <= 0x2703) then 0
        else invalidEnum
    elif pname = 0x2802 || pname = 0x2803 then
        if value = 0x2901 || value = 0x812F then 0
        elif value = 0x8370 then invalidOperation // MIRRORED_REPEAT is unsupported
        else invalidEnum
    else invalidEnum

let private isLinearMin (filter: int) : bool =
    filter = 0x2601 || filter = 0x2701 || filter = 0x2703

/// Updates an uploaded texture's sampler in place, so rendered pixels survive.
let texParameteri (s: Store) (target: int) (pname: int) (value: int) : int =
    let targetFailure : int = checkTextureTarget target
    let failure : int = if targetFailure <> 0 then targetFailure else checkParameter pname value
    if failure <> 0 then failure
    else
        let texture : Texture = s.BoundTexture
        let magFilter : int = if pname = 0x2800 then value else texture.MagFilter
        let minFilter : int = if pname = 0x2801 then value else texture.MinFilter
        let wrapS : int = if pname = 0x2802 then value else texture.WrapS
        let wrapT : int = if pname = 0x2803 then value else texture.WrapT
        let isUnchanged : bool =
            magFilter = texture.MagFilter
            && minFilter = texture.MinFilter
            && wrapS = texture.WrapS
            && wrapT = texture.WrapT
        let updated : bool =
            if isUnchanged then true
            else
                match texture.TextureCache with
                | None -> true
                | Some cached ->
                    EnvGraphics.updateSampler cached (wrapS = 0x2901) (wrapT = 0x2901) (isLinearMin minFilter) (magFilter = 0x2601)
        if not updated then outOfMemory
        else
            texture.MagFilter <- magFilter
            texture.MinFilter <- minFilter
            texture.WrapS <- wrapS
            texture.WrapT <- wrapT
            0

let private isPowerOfTwo (value: int) : bool = value > 0 && (value &&& (value - 1)) = 0

/// GLES2 completeness with only level 0 present: a mipmapped filter needs a 1x1 image, and
/// repeat wrapping needs power-of-two dimensions.
let private isComplete (t: Texture) : bool =
    let isMipmapped : bool = t.MinFilter >= 0x2700
    let isClamped : bool = t.WrapS = 0x812F && t.WrapT = 0x812F
    if t.TextureWidth < 1 || t.TextureHeight < 1 then false
    elif isMipmapped && (t.TextureWidth <> 1 || t.TextureHeight <> 1) then false
    else isClamped || (isPowerOfTwo t.TextureWidth && isPowerOfTwo t.TextureHeight)

let private blackTexture (s: Store) : EnvGraphics.Texture option =
    match s.BlackTexture with
    | Some cached -> Some cached
    | None ->
        let texel : int64 = allocatePages 1
        if texel = 0L then None
        else
            ptrWrite32 texel (int 0xFF000000u)
            let uploaded : EnvGraphics.Texture option =
                EnvGraphics.texture 1 1 texel false false false false
            // Kept even if the page is not freed, so that dispose still releases it.
            s.BlackTexture <- uploaded
            if freePages texel 1 then uploaded else None

/// The image on the GPU regardless of completeness, uploaded once; the staging pages are then freed.
let private uploadedTexture (t: Texture) : EnvGraphics.Texture option =
    match t.TextureCache with
    | Some cached -> Some cached
    | None ->
        if t.Texels = 0L then None
        else
            let uploaded : EnvGraphics.Texture option =
                EnvGraphics.texture t.TextureWidth t.TextureHeight t.Texels (t.WrapS = 0x2901) (t.WrapT = 0x2901) (isLinearMin t.MinFilter) (t.MagFilter = 0x2601)
            match uploaded with
            | None -> None
            | Some _ ->
                let texels : int64 = t.Texels
                let pages : int = t.TexelPages
                t.TextureCache <- uploaded
                t.Texels <- 0L
                t.TexelPages <- 0
                // A refused release is reported once; the upload stays cached for the next use.
                if release texels pages then uploaded else None

/// The bound texture as sampled by a draw; None when the GPU copy cannot be created.
let texture (s: Store) : EnvGraphics.Texture option =
    if isComplete s.BoundTexture then uploadedTexture s.BoundTexture else blackTexture s

// ---- Framebuffer attachments ----

/// The live texture with this nonzero name, once it has been bound.
let findTexture (s: Store) (name: int) : Texture option =
    let slot : int = if name = 0 then -1 else textureSlot s (uint32 name)
    if slot < 0 then None
    else
        match s.Textures.[slot] with
        | None -> None
        | Some found -> if found.WasBound then Some found else None

let retainTexture (t: Texture) : unit =
    t.Attachments <- t.Attachments + 1

/// Drops one attachment, destroying a deleted texture with its last one. False when the GPU or
/// page release is refused. Needs no Store, so it is valid after dispose.
let releaseTexture (t: Texture) : bool =
    if t.Attachments = 0 then true
    else
        t.Attachments <- t.Attachments - 1
        if t.Deleted && t.Attachments = 0 then replaceImage t 0L 0 0 0 else true

let textureWidth (t: Texture) : int = t.TextureWidth

let textureHeight (t: Texture) : int = t.TextureHeight

/// Render target aliasing the image that is sampled. Valid until the image is redefined or
/// destroyed, so callers must not keep it across GL calls.
let textureTarget (t: Texture) : EnvGraphics.Target option =
    match t.TargetCache with
    | Some cached -> Some cached
    | None ->
        match uploadedTexture t with
        | None -> None
        | Some image ->
            let target : EnvGraphics.Target option = EnvGraphics.textureTarget image
            t.TargetCache <- target
            target

/// False once deleted, even if the name now belongs to another texture.
let textureNamed (t: Texture) (name: int) : bool =
    name <> 0 && not t.Deleted && t.TextureName = uint32 name

/// Whether draws currently sample from this texture. Names are unique among live textures.
let textureBound (s: Store) (t: Texture) : bool =
    not t.Deleted && s.BoundTexture.TextureName = t.TextureName

// ---- Vertex attributes ----

/// GL_FLOAT arrays only, for which `normalized` has no meaning. Captures the ARRAY_BUFFER
/// binding; the address or offset is checked when drawing.
let vertexAttribPointer (s: Store) (index: int) (size: int) (kind: int) (normalized: byte) (stride: int) (pointer: int64) : int =
    if index < 0 || index >= attributeCount || size < 1 || size > 4 || stride < 0 then invalidValue
    elif kind <> 0x1406 then
        // BYTE, UNSIGNED_BYTE, SHORT, UNSIGNED_SHORT and FIXED are valid GLES2 but unsupported.
        if (kind >= 0x1400 && kind <= 0x1403) || kind = 0x140C then invalidOperation else invalidEnum
    else
        let a : Attribute = s.Attributes.[index]
        a.Size <- size
        a.Stride <- stride
        a.Address <- pointer
        a.Buffer <- s.ArrayBuffer
        0

let private strideOf (a: Attribute) : int64 =
    if a.Stride = 0 then int64 (a.Size * 4) else int64 a.Stride

/// Whole elements between the attribute's start and the end of its buffer or address space.
let private available (a: Attribute) : int64 =
    let room : int64 =
        match a.Buffer with
        | Some buffer ->
            if a.Address < 0L || a.Address > buffer.Bytes then 0L else buffer.Bytes - a.Address
        | None -> if a.Address <= 0L then 0L else maxAddress - a.Address
    let width : int64 = int64 (a.Size * 4)
    if room < width then 0L else (room - width) / strideOf a + 1L

/// Whether elements 0..last are all in bounds. Disabled arrays read constants.
let isReadable (a: Attribute) (last: int64) : bool =
    if not a.Enabled then true else last >= 0L && last < available a

/// Float32 bits of one component of an element isReadable accepted; absent components and
/// disabled arrays read (0, 0, 0, 1).
let fetch (a: Attribute) (index: int64) (lane: int) : int =
    if a.Enabled && lane < a.Size then
        let start : int64 =
            match a.Buffer with
            | Some buffer -> buffer.Data + a.Address
            | None -> a.Address
        ptrRead32 (start + index * strideOf a + int64 (lane * 4))
    elif lane = 3 then oneBits
    else 0

/// Whether both attributes can be drawn from cached geometry: each enabled array must read a
/// buffer, not necessarily the same one.
let canCache (position: Attribute) (other: Attribute) : bool =
    position.Enabled && hasBuffer position.Buffer && (not other.Enabled || hasBuffer other.Buffer)

/// Key of the second attribute's buffer; 0, which names no buffer, when it is disabled.
let private otherName (other: Attribute) : uint32 =
    if not other.Enabled then 0u
    else
        match other.Buffer with
        | None -> 0u
        | Some buffer -> buffer.BufferName

let private matchesLayout (entry: GeometryEntry) (position: Attribute) (other: Attribute) : bool =
    let samePosition : bool =
        entry.PositionOffset = position.Address
        && entry.PositionSize = position.Size
        && entry.PositionStride = position.Stride
    let sameOther : bool =
        if not other.Enabled then not entry.OtherEnabled
        else
            entry.OtherEnabled
            && entry.OtherBuffer = otherName other
            && entry.OtherOffset = other.Address
            && entry.OtherSize = other.Size
            && entry.OtherStride = other.Stride
    samePosition && sameOther

let private uploadLayout (buffer: Buffer) (position: Attribute) (other: Attribute) : EnvGraphics.Geometry option =
    let positions : int64 = available position
    let others : int64 = if other.Enabled then available other else positions
    let count : int64 = if others < positions then others else positions
    // Each uploaded vertex is two FLOAT4s.
    if count < 1L || count * 32L > int64 Rbt.Gpu.Render.Portable.MaxGrantBytes then None
    else
        let slot : int = buffer.NextLayout
        if not (dropLayout buffer slot) then None
        else
            let vertex (i: int) : EnvGraphics.FloatVertex =
                let index : int64 = int64 i
                let value : EnvGraphics.FloatVertex =
                    { X = fetch position index 0
                      Y = fetch position index 1
                      Z = fetch position index 2
                      W = fetch position index 3
                      R = fetch other index 0
                      G = fetch other index 1
                      B = fetch other index 2
                      A = fetch other index 3 }
                value
            let uploaded : EnvGraphics.Geometry option = EnvGraphics.geometry (int count) vertex
            match uploaded with
            | None -> None
            | Some native ->
                let entry : GeometryEntry =
                    { Geometry = native
                      PositionOffset = position.Address
                      PositionSize = position.Size
                      PositionStride = position.Stride
                      OtherEnabled = other.Enabled
                      OtherBuffer = otherName other
                      OtherOffset = (if other.Enabled then other.Address else 0L)
                      OtherSize = (if other.Enabled then other.Size else 0)
                      OtherStride = (if other.Enabled then other.Stride else 0) }
                buffer.Layouts.[slot] <- Some entry
                buffer.NextLayout <- (slot + 1) % layoutCount
                uploaded

/// Every vertex whole in each enabled array, uploaded once until either buffer's data changes. None
/// when canCache is false, no whole vertex exists, or the upload is too large or fails.
let geometry (position: Attribute) (other: Attribute) : EnvGraphics.Geometry option =
    if not (canCache position other) then None
    else
        match position.Buffer with
        | None -> None
        | Some buffer ->
            let mutable found : EnvGraphics.Geometry option = None
            let mutable i : int = 0
            while i < layoutCount do
                match buffer.Layouts.[i] with
                | None -> ()
                | Some entry ->
                    if matchesLayout entry position other then found <- Some entry.Geometry
                i <- i + 1
            match found with
            | Some cached -> Some cached
            | None -> uploadLayout buffer position other

// ---- Indices ----

let hasElements (s: Store) : bool = hasBuffer s.ElementBuffer

/// Checks count UNSIGNED_BYTE or UNSIGNED_SHORT indices. pointer is an offset when an
/// ELEMENT_ARRAY_BUFFER is bound, otherwise a client address.
let indexRange (s: Store) (kind: int) (pointer: int64) (count: int) : int =
    if kind <> 0x1401 && kind <> 0x1403 then invalidEnum
    elif count < 0 then invalidValue
    elif count = 0 then 0
    else
        let size : int64 = if kind = 0x1403 then int64 count * 2L else int64 count
        let inBounds : bool =
            match s.ElementBuffer with
            | Some buffer -> pointer >= 0L && pointer <= buffer.Bytes && size <= buffer.Bytes - pointer
            | None -> isClientRange pointer size
        if inBounds then 0 else invalidOperation

/// Reads one index that indexRange accepted, at any alignment.
let readIndex (s: Store) (kind: int) (pointer: int64) (index: int) : int =
    let start : int64 =
        match s.ElementBuffer with
        | Some buffer -> buffer.Data + pointer
        | None -> pointer
    if kind = 0x1403 then
        let address : int64 = start + int64 index * 2L
        let low : int = (ptrRead8 address) &&& 255
        let high : int = (ptrRead8 (address + 1L)) &&& 255
        low ||| (high <<< 8)
    else (ptrRead8 (start + int64 index)) &&& 255

/// The whole bound ELEMENT_ARRAY_BUFFER as UNSIGNED_SHORT, uploaded once until the data changes.
let indices (s: Store) : EnvGraphics.Indices option =
    match s.ElementBuffer with
    | None -> None
    | Some buffer ->
        match buffer.IndexCache with
        | Some cached -> Some cached
        | None ->
            let count : int = int (buffer.Bytes / 2L)
            if count = 0 then None
            else
                let uploaded : EnvGraphics.Indices option = EnvGraphics.indices count buffer.Data
                buffer.IndexCache <- uploaded
                uploaded

/// The whole bound ELEMENT_ARRAY_BUFFER as UNSIGNED_BYTE, widened to 16 bits and uploaded once
/// until the data changes. Index i of the result is byte i of the buffer.
let indices8 (s: Store) : EnvGraphics.Indices option =
    match s.ElementBuffer with
    | None -> None
    | Some buffer ->
        match buffer.ByteIndexCache with
        | Some cached -> Some cached
        | None ->
            let size : int64 = buffer.Bytes * 2L
            if size = 0L || size > int64 Rbt.Gpu.Render.Portable.MaxGrantBytes then None
            else
                let uploaded : EnvGraphics.Indices option =
                    EnvGraphics.indices8 (int buffer.Bytes) buffer.Data
                buffer.ByteIndexCache <- uploaded
                uploaded

// ---- Disposal ----

let private discard (released: bool) : unit = ()

/// Releases every page and GPU resource, except images still attached to a framebuffer, which go
/// with their final releaseTexture. Nothing can report a refused release at this point.
let dispose (s: Store) : unit =
    s.ArrayBuffer <- None
    s.ElementBuffer <- None
    s.BoundTexture <- s.DefaultTexture
    let mutable i : int = 0
    while i < attributeCount do
        let attribute : Attribute = s.Attributes.[i]
        attribute.Enabled <- false
        attribute.Buffer <- None
        attribute.Address <- 0L
        i <- i + 1
    i <- 0
    while i < objectCount do
        match s.Buffers.[i] with
        | None -> ()
        | Some buffer ->
            s.Buffers.[i] <- None
            discard (replaceData buffer 0L 0 0L)
        match s.Textures.[i] with
        | None -> ()
        | Some texture ->
            s.Textures.[i] <- None
            discard (retireTexture texture)
        i <- i + 1
    discard (replaceImage s.DefaultTexture 0L 0 0 0)
    match s.BlackTexture with
    | None -> ()
    | Some cached ->
        s.BlackTexture <- None
        discard (EnvGraphics.destroyTexture cached)
