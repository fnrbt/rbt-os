/// GLES2 framebuffer objects for one context: 256 live names, each with at most one retained
/// GL_TEXTURE_2D level 0 color attachment. Framebuffers own no GPU resources; the attached
/// texture does. Functions returning int yield a GL error code, or 0 on success.
module PosixFbo

open EnvironmentRuntime

let private invalidEnum : int = 0x0500
let private invalidValue : int = 0x0501
let private invalidOperation : int = 0x0502
let private outOfMemory : int = 0x0505

let private framebufferTarget : int = 0x8D40
let private colorAttachment0 : int = 0x8CE0
let private depthAttachment : int = 0x8D00
let private stencilAttachment : int = 0x8D20
let private texture2D : int = 0x0DE1
let private cubeMapFirstFace : int = 0x8515
let private cubeMapLastFace : int = 0x851A

let private statusComplete : int = 0x8CD5
let private statusIncompleteAttachment : int = 0x8CD6
let private statusMissingAttachment : int = 0x8CD7

let private slotCount : int = 256
let private maxAddress : int64 = 0x7FFFFFFFFFFFFFFFL

type Framebuffer =
    { FboName: int
      mutable FboColor: PosixGlesStorage.Texture option }

/// A slot is occupied from glGenFramebuffers or first bind until deletion.
/// FboBound is None for the default framebuffer.
type State =
    { FboSlots: Framebuffer option[]
      mutable FboBound: Framebuffer option
      mutable FboNextName: int }

let create () : State =
    let slots : Framebuffer option[] = Array.zeroCreate slotCount
    let mutable i : int = 0
    while i < slots.Length do
        slots.[i] <- None
        i <- i + 1
    { FboSlots = slots
      FboBound = None
      FboNextName = 1 }

// ---- Names ----

// ptrRead32 may zero-extend, so give every GLuint name one signed 32-bit representation.
let private canonicalName (name: int) : int =
    let low : int = name &&& 0x7FFFFFFF
    if ((name >>> 31) &&& 1) <> 0 then low - 0x7FFFFFFF - 1 else low

let private validNames (count: int) (names: int64) : bool =
    count = 0 || (count > 0 && names > 0L && int64 count * 4L <= maxAddress - names)

let private findSlot (f: State) (name: int) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < f.FboSlots.Length do
        match f.FboSlots.[i] with
        | Some framebuffer ->
            if framebuffer.FboName = name then found <- i
        | None -> ()
        i <- i + 1
    found

let private freeSlot (f: State) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < f.FboSlots.Length do
        match f.FboSlots.[i] with
        | Some _ -> ()
        | None -> found <- i
        i <- i + 1
    found

let private freeSlots (f: State) : int =
    let mutable total : int = 0
    let mutable i : int = 0
    while i < f.FboSlots.Length do
        match f.FboSlots.[i] with
        | Some _ -> ()
        | None -> total <- total + 1
        i <- i + 1
    total

// Binding may already have claimed any name, so skip those in use. At most 256 names are live,
// so the search ends.
let private takeName (f: State) : int =
    let mutable name : int = 0
    while name = 0 do
        let candidate : int = f.FboNextName
        f.FboNextName <- (if candidate = 0x7FFFFFFF then 1 else candidate + 1)
        if findSlot f candidate < 0 then name <- candidate
    name

// ---- Attachments ----

// Always empties the attachment. Yields outOfMemory if the texture's GPU release failed, else 0.
let private detach (framebuffer: Framebuffer) : int =
    match framebuffer.FboColor with
    | None -> 0
    | Some texture ->
        framebuffer.FboColor <- None
        let released : bool = PosixGlesStorage.releaseTexture texture
        if released then 0 else outOfMemory

let private boundColor (f: State) : PosixGlesStorage.Texture option =
    match f.FboBound with
    | None -> None
    | Some framebuffer -> framebuffer.FboColor

/// Releases every attachment. Call before disposing the texture store.
let dispose (f: State) : unit =
    f.FboBound <- None
    let mutable i : int = 0
    while i < f.FboSlots.Length do
        match f.FboSlots.[i] with
        | None -> ()
        | Some framebuffer ->
            f.FboSlots.[i] <- None
            let ignored : int = detach framebuffer
            ()
        i <- i + 1

// ---- Bound framebuffer ----

/// Name of the bound framebuffer, or 0 for the default.
let binding (f: State) : int =
    match f.FboBound with
    | None -> 0
    | Some framebuffer -> framebuffer.FboName

/// Color attachment width; 0 for the default framebuffer or no attachment.
let width (f: State) : int =
    match boundColor f with
    | None -> 0
    | Some texture -> PosixGlesStorage.textureWidth texture

/// Color attachment height; 0 for the default framebuffer or no attachment.
let height (f: State) : int =
    match boundColor f with
    | None -> 0
    | Some texture -> PosixGlesStorage.textureHeight texture

/// Render target of the color attachment; None for the default framebuffer or no attachment.
let target (f: State) : EnvGraphics.Target option =
    match boundColor f with
    | None -> None
    | Some texture -> PosixGlesStorage.textureTarget texture

let status (f: State) : int =
    match f.FboBound with
    | None -> statusComplete
    | Some framebuffer ->
        match framebuffer.FboColor with
        | None -> statusMissingAttachment
        | Some texture ->
            if PosixGlesStorage.textureWidth texture > 0 && PosixGlesStorage.textureHeight texture > 0 then
                statusComplete
            else statusIncompleteAttachment

/// True when the texture being rendered to is also the active sampling texture.
let feedback (f: State) (store: PosixGlesStorage.Store) : bool =
    match boundColor f with
    | None -> false
    | Some texture -> PosixGlesStorage.textureBound store texture

// ---- Commands ----

let genFramebuffers (f: State) (count: int) (names: int64) : int =
    if not (validNames count names) then invalidValue
    elif count > freeSlots f then outOfMemory
    else
        let mutable i : int = 0
        while i < count do
            let name : int = takeName f
            let slot : int = freeSlot f
            let framebuffer : Framebuffer = { FboName = name; FboColor = None }
            f.FboSlots.[slot] <- Some framebuffer
            ptrWrite32 (names + int64 i * 4L) name
            i <- i + 1
        0

let bindFramebuffer (f: State) (targetKind: int) (id: int) : int =
    let name : int = canonicalName id
    if targetKind <> framebufferTarget then invalidEnum
    elif name = 0 then
        f.FboBound <- None
        0
    else
        let existing : int = findSlot f name
        if existing >= 0 then
            f.FboBound <- f.FboSlots.[existing]
            0
        else
            let slot : int = freeSlot f
            if slot < 0 then outOfMemory
            else
                let framebuffer : Framebuffer = { FboName = name; FboColor = None }
                f.FboSlots.[slot] <- Some framebuffer
                f.FboBound <- Some framebuffer
                0

/// Deletes every named framebuffer even if releasing an attachment fails, then reports the failure.
let deleteFramebuffers (f: State) (count: int) (names: int64) : int =
    if not (validNames count names) then invalidValue
    else
        let mutable result : int = 0
        let mutable i : int = 0
        while i < count do
            let name : int = canonicalName (ptrRead32 (names + int64 i * 4L))
            let slot : int = if name = 0 then -1 else findSlot f name
            if slot >= 0 then
                match f.FboSlots.[slot] with
                | None -> ()
                | Some framebuffer ->
                    if binding f = name then f.FboBound <- None
                    f.FboSlots.[slot] <- None
                    let code : int = detach framebuffer
                    if code <> 0 then result <- code
            i <- i + 1
        result

let private attach (framebuffer: Framebuffer) (store: PosixGlesStorage.Store) (textureKind: int) (textureName: int) (level: int) : int =
    if textureKind >= cubeMapFirstFace && textureKind <= cubeMapLastFace then invalidOperation
    elif textureKind <> texture2D then invalidEnum
    elif level <> 0 then invalidValue
    else
        match PosixGlesStorage.findTexture store textureName with
        | None -> invalidOperation
        | Some texture ->
            // Retain first: this may be the texture that is already attached.
            PosixGlesStorage.retainTexture texture
            let code : int = detach framebuffer
            framebuffer.FboColor <- Some texture
            code

/// Texture name 0 detaches, and then the texture target and level are ignored. The attachment
/// changes even when outOfMemory reports that releasing the previous texture failed.
let framebufferTexture2D (f: State) (store: PosixGlesStorage.Store) (targetKind: int) (attachment: int) (textureKind: int) (textureName: int) (level: int) : int =
    if targetKind <> framebufferTarget then invalidEnum
    elif attachment = depthAttachment || attachment = stencilAttachment then invalidOperation
    elif attachment <> colorAttachment0 then invalidEnum
    else
        match f.FboBound with
        | None -> invalidOperation
        | Some framebuffer ->
            if textureName = 0 then detach framebuffer
            else attach framebuffer store textureKind textureName level

/// Deletes textures, first detaching them from the bound framebuffer only. Attachments of
/// other framebuffers stay retained, so the store defers destroying those textures. The store
/// deletion runs even if a detach fails; its own error takes precedence.
let deleteTextures (f: State) (store: PosixGlesStorage.Store) (count: int) (names: int64) : int =
    if not (validNames count names) then invalidValue
    else
        let mutable detachCode : int = 0
        match f.FboBound with
        | None -> ()
        | Some framebuffer ->
            let mutable i : int = 0
            while i < count do
                let name : int = ptrRead32 (names + int64 i * 4L)
                match framebuffer.FboColor with
                | None -> ()
                | Some texture ->
                    if name <> 0 && PosixGlesStorage.textureNamed texture name then
                        let code : int = detach framebuffer
                        if code <> 0 then detachCode <- code
                i <- i + 1
        let storeCode : int = PosixGlesStorage.deleteTextures store count names
        if storeCode <> 0 then storeCode else detachCode
