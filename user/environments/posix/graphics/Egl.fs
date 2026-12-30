module PosixEgl

// Restricted EGL 1.4: one default display, RGBA8 configs with and without depth, OpenGL ES 2
// only. Pbuffers are always available; one window is available while presentation is ready
// under an authorized grant, which alone decides the window's size.
//
// Every entry point reads threadKey once, before touching the registry. EnvGraphics calls
// are also treated as points where another thread may run: objects are published only after
// they are complete, and unpublished before they are disposed.

open EnvironmentRuntime

let eglSuccess : int = 0x3000
let eglNotInitialized : int = 0x3001
let eglBadAccess : int = 0x3002
let eglBadAlloc : int = 0x3003
let eglBadAttribute : int = 0x3004
let eglBadConfig : int = 0x3005
let eglBadContext : int = 0x3006
let eglBadDisplay : int = 0x3008
let eglBadMatch : int = 0x3009
let eglBadNativePixmap : int = 0x300A
let eglBadNativeWindow : int = 0x300B
let eglBadParameter : int = 0x300C
let eglBadSurface : int = 0x300D

let eglNone : int = 0x3038
let eglDontCare : int = -1
let eglSurfaceType : int = 0x3033
let eglRenderableType : int = 0x3040
let eglConfigId : int = 0x3028
let eglLevel : int = 0x3029
let eglMatchNativePixmap : int = 0x3041
let eglNoTexture : int = 0x305C

let displayHandle : int64 = 1L
// Config IDs are 1..configCount in eglChooseConfig order, smaller depth first. A config's
// handle is its ID + 1, which stays clear of displayHandle and of object ids.
let configCount : int = 2
let pbufferBit : int = 1
let windowBit : int = 4
let maxPbufferSide : int = 4096
let maxPbufferPixels : int = 16777216
let maxAttributePairs : int = 256
let maxSurfaces : int = 256
let maxContexts : int = 64

type Surface =
    { Width: int
      Height: int
      Target: EnvGraphics.Target
      SurfaceId: int64
      ConfigId: int
      DepthBits: int
      // The held cross-API claim on the native window; None for a pbuffer.
      Lease: EnvironmentRuntime.WindowLease option
      Largest: int
      mutable SurfaceOwner: int64
      mutable SurfaceDestroyed: bool
      mutable SurfaceDisposed: bool }

type Context =
    { ContextId: int64
      ContextConfigId: int
      GlState: PosixGlesState.State
      mutable ContextOwner: int64
      mutable ContextDestroyed: bool
      mutable ContextDisposed: bool }

type Binding =
    { State: PosixGlesState.State
      Draw: Surface
      Read: Surface
      Context: Context }

// A thread without a record has no binding and its error is EGL_SUCCESS.
type ThreadRecord =
    { Key: int64
      mutable Error: int
      mutable Bound: Binding option }

let mutable initialized : bool = false
let mutable nextId : int64 = 16L
let mutable surfaces : Surface option[] = Array.create maxSurfaces None
let mutable contexts : Context option[] = Array.create maxContexts None
let mutable threads : ThreadRecord option[] = Array.create 16 None

// ---- Per-thread records ----

let findThread (key: int64) : ThreadRecord option =
    let mutable found : ThreadRecord option = None
    let mutable i = 0
    while i < threads.Length do
        match threads.[i] with
        | Some t ->
            if t.Key = key then
                found <- Some t
                i <- threads.Length
            else
                i <- i + 1
        | None -> i <- i + 1
    found

let addThread (key: int64) : ThreadRecord =
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < threads.Length do
        match threads.[i] with
        | Some _ -> i <- i + 1
        | None -> slot <- i
    if slot < 0 then
        slot <- threads.Length
        let larger : ThreadRecord option[] = Array.create (threads.Length * 2) None
        let mutable j = 0
        while j < threads.Length do
            larger.[j] <- threads.[j]
            j <- j + 1
        threads <- larger
    let record : ThreadRecord = { Key = key; Error = eglSuccess; Bound = None }
    threads.[slot] <- Some record
    record

let ensureThread (key: int64) : ThreadRecord =
    match findThread key with
    | Some t -> t
    | None -> addThread key

let removeThread (key: int64) : unit =
    let mutable i = 0
    while i < threads.Length do
        match threads.[i] with
        | Some t ->
            if t.Key = key then
                threads.[i] <- None
                i <- threads.Length
            else
                i <- i + 1
        | None -> i <- i + 1

let setError (key: int64) (code: int) : unit =
    match findThread key with
    | Some t ->
        t.Error <- code
        if code = eglSuccess then
            match t.Bound with
            | Some _ -> ()
            | None -> removeThread key
    | None ->
        if code <> eglSuccess then
            let t : ThreadRecord = addThread key
            t.Error <- code

// Records the outcome and returns the matching EGLBoolean.
let finish (key: int64) (code: int) : int =
    setError key code
    if code = eglSuccess then 1 else 0

let bindingOf (key: int64) : Binding option =
    match findThread key with
    | Some t -> t.Bound
    | None -> None

let current () : Binding option =
    let key : int64 = threadKey ()
    if key = 0L then None else bindingOf key

// ---- Object registry ----

let findSurface (id: int64) : Surface option =
    let mutable found : Surface option = None
    let mutable i = 0
    while i < surfaces.Length do
        match surfaces.[i] with
        | Some s ->
            if s.SurfaceId = id then
                found <- Some s
                i <- surfaces.Length
            else
                i <- i + 1
        | None -> i <- i + 1
    found

let findContext (id: int64) : Context option =
    let mutable found : Context option = None
    let mutable i = 0
    while i < contexts.Length do
        match contexts.[i] with
        | Some c ->
            if c.ContextId = id then
                found <- Some c
                i <- contexts.Length
            else
                i <- i + 1
        | None -> i <- i + 1
    found

let freeSurfaceSlot () : int =
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < surfaces.Length do
        match surfaces.[i] with
        | Some _ -> i <- i + 1
        | None -> slot <- i
    slot

let freeContextSlot () : int =
    let mutable slot = -1
    let mutable i = 0
    while slot < 0 && i < contexts.Length do
        match contexts.[i] with
        | Some _ -> i <- i + 1
        | None -> slot <- i
    slot

let unpublishSurface (id: int64) : unit =
    let mutable i = 0
    while i < surfaces.Length do
        match surfaces.[i] with
        | Some s ->
            if s.SurfaceId = id then
                surfaces.[i] <- None
                i <- surfaces.Length
            else
                i <- i + 1
        | None -> i <- i + 1

let unpublishContext (id: int64) : unit =
    let mutable i = 0
    while i < contexts.Length do
        match contexts.[i] with
        | Some c ->
            if c.ContextId = id then
                contexts.[i] <- None
                i <- contexts.Length
            else
                i <- i + 1
        | None -> i <- i + 1

let takeId () : int64 =
    let id : int64 = nextId
    nextId <- nextId + 1L
    id

let isWindow (s: Surface) : bool =
    match s.Lease with
    | Some _ -> true
    | None -> false

let releaseLease (lease: EnvironmentRuntime.WindowLease option) : unit =
    match lease with
    | Some held -> EnvironmentRuntime.releaseWindow held
    | None -> ()

// False means the graphics environment refused to release the target. A refused window
// target is still live, so its lease stays held. A lease is therefore held from before the
// target is allocated until it is released, including while a destroyed or terminated window
// is still current.
let releaseTarget (target: EnvGraphics.Target) (lease: EnvironmentRuntime.WindowLease option) : bool =
    let released : bool = EnvGraphics.destroy target
    if released then releaseLease lease
    released

// The disposed flag is claimed before the call, so each resource is released once.
let reapSurface (s: Surface) : bool =
    if s.SurfaceDestroyed && s.SurfaceOwner = 0L && not s.SurfaceDisposed then
        s.SurfaceDisposed <- true
        releaseTarget s.Target s.Lease
    else
        true

let reapContext (c: Context) : unit =
    if c.ContextDestroyed && c.ContextOwner = 0L && not c.ContextDisposed then
        c.ContextDisposed <- true
        PosixGlesState.dispose c.GlState

let disown (b: Binding) : unit =
    b.Context.ContextOwner <- 0L
    b.Draw.SurfaceOwner <- 0L
    b.Read.SurfaceOwner <- 0L

let reapBinding (b: Binding) : bool =
    reapContext b.Context
    let drawReleased : bool = reapSurface b.Draw
    let readReleased : bool = reapSurface b.Read
    drawReleased && readReleased

// ---- Validation ----

let checkDisplay (display: int64) : int =
    if display <> displayHandle then eglBadDisplay
    elif not initialized then eglNotInitialized
    else eglSuccess

let configHandle (configId: int) : int64 = int64 configId + 1L

// Only meaningful for handles accepted by checkConfig.
let configIdOf (config: int64) : int = int (config - 1L)

let configDepth (configId: int) : int = if configId = 2 then 32 else 0

// The grant's dimensions are immutable, and both zero when there is no grant.
let windowAvailable () : bool =
    renderPresentReady () && presentWidth () > 0 && presentHeight () > 0

// WINDOW_BIT covers only the SDK's implicit native window (0) on an authorized grant. It
// does not mean that other native window handles or a windowing protocol are supported.
let surfaceTypes () : int =
    if windowAvailable () then pbufferBit ||| windowBit else pbufferBit

// ptrRead32 may zero-extend, so give every EGLint, including EGL_DONT_CARE, its signed value.
let readEglInt (address: int64) : int =
    let low : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
    if (low &&& 0x80000000L) <> 0L then int (low - 0x100000000L) else int low

let checkConfig (display: int64) (config: int64) : int =
    let code : int = checkDisplay display
    if code <> eglSuccess then code
    elif config < configHandle 1 || config > configHandle configCount then eglBadConfig
    else eglSuccess

let configValue (configId: int) (name: int) : int option =
    if name = 0x3020 then Some 32                   // BUFFER_SIZE
    elif name >= 0x3021 && name <= 0x3024 then Some 8 // ALPHA, BLUE, GREEN, RED
    elif name = 0x3025 then Some (configDepth configId) // DEPTH_SIZE
    elif name = 0x3026 then Some 0                  // STENCIL_SIZE
    elif name = 0x3027 then Some 0x3051             // CONFIG_CAVEAT: NON_CONFORMANT_CONFIG
    elif name = eglConfigId then Some configId
    elif name = eglLevel then Some 0
    elif name = 0x302A then Some maxPbufferSide     // MAX_PBUFFER_HEIGHT
    elif name = 0x302B then Some maxPbufferPixels   // MAX_PBUFFER_PIXELS
    elif name = 0x302C then Some maxPbufferSide     // MAX_PBUFFER_WIDTH
    elif name = 0x302D then Some 0                  // NATIVE_RENDERABLE
    elif name = 0x302E then Some 0                  // NATIVE_VISUAL_ID
    elif name = 0x302F then Some eglNone            // NATIVE_VISUAL_TYPE
    elif name = 0x3031 then Some 0                  // SAMPLES
    elif name = 0x3032 then Some 0                  // SAMPLE_BUFFERS
    elif name = eglSurfaceType then Some (surfaceTypes ())
    elif name = 0x3034 then Some eglNone            // TRANSPARENT_TYPE
    elif name >= 0x3035 && name <= 0x3037 then Some 0 // TRANSPARENT_BLUE, GREEN, RED
    elif name = 0x3039 then Some 0                  // BIND_TO_TEXTURE_RGB
    elif name = 0x303A then Some 0                  // BIND_TO_TEXTURE_RGBA
    elif name = 0x303B then Some 0                  // MIN_SWAP_INTERVAL
    elif name = 0x303C then Some 0                  // MAX_SWAP_INTERVAL
    elif name = 0x303D then Some 0                  // LUMINANCE_SIZE
    elif name = 0x303E then Some 0                  // ALPHA_MASK_SIZE
    elif name = 0x303F then Some 0x308E             // COLOR_BUFFER_TYPE: RGB_BUFFER
    elif name = eglRenderableType then Some 4       // OPENGL_ES2_BIT
    elif name = 0x3042 then Some 0                  // CONFORMANT
    else None

// Attributes whose requested value is a minimum.
let isMinimum (name: int) : bool =
    (name >= 0x3020 && name <= 0x3026)
    || name = 0x3031 || name = 0x3032 || name = 0x303D || name = 0x303E

// Attributes eglChooseConfig accepts but does not use for selection.
let isIgnored (name: int) : bool =
    (name >= 0x302A && name <= 0x302C)
    || name = 0x302E
    || (name >= 0x3035 && name <= 0x3037)

let criterionInRange (name: int) (value: int) : bool =
    if value = eglDontCare then true
    elif isMinimum name then value >= 0
    elif name = 0x3027 then value = eglNone || value = 0x3050 || value = 0x3051
    elif name = 0x3034 then value = eglNone || value = 0x3052
    elif name = 0x303F then value = 0x308E || value = 0x308F
    elif name = 0x302D || name = 0x3039 || name = 0x303A then value = 0 || value = 1
    else true

let criterionMatches (name: int) (value: int) (actual: int) : bool =
    if isIgnored name then true
    elif value = eglDontCare && name <> eglLevel then true
    elif isMinimum name then actual >= value
    elif name = 0x3042 then (actual &&& value) = value
    else actual = value

// Candidate sets hold one bit per config.
let configBit (configId: int) : int = 1 <<< (configId - 1)

// Removes the configs that fail one criterion.
let filterConfigs (candidates: int) (name: int) (value: int) : int =
    let mutable kept : int = candidates
    let mutable id = 1
    while id <= configCount do
        match configValue id name with
        | Some actual ->
            if not (criterionMatches name value actual) then kept <- kept &&& ~~~(configBit id)
        | None -> ()
        id <- id + 1
    kept

// ---- Display ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetDisplay")>]
let eglGetDisplay (nativeDisplay: int64) : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else
        // An unknown native display is EGL_NO_DISPLAY without an error.
        setError key eglSuccess
        if nativeDisplay = 0L then displayHandle else 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglInitialize")>]
let eglInitialize (display: int64) (major: int64) (minor: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    elif display <> displayHandle then finish key eglBadDisplay
    else
        initialized <- true
        if major <> 0L then ptrWrite32 major 1
        if minor <> 0L then ptrWrite32 minor 4
        finish key eglSuccess

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglTerminate")>]
let eglTerminate (display: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    elif display <> displayHandle then finish key eglBadDisplay
    else
        // Detach the whole registry first, so objects created by a concurrent
        // reinitialization are never swept up by this termination.
        let oldSurfaces : Surface option[] = surfaces
        let oldContexts : Context option[] = contexts
        initialized <- false
        surfaces <- Array.create maxSurfaces None
        contexts <- Array.create maxContexts None
        let mutable i = 0
        while i < oldSurfaces.Length do
            match oldSurfaces.[i] with
            | Some s -> s.SurfaceDestroyed <- true
            | None -> ()
            i <- i + 1
        i <- 0
        while i < oldContexts.Length do
            match oldContexts.[i] with
            | Some c -> c.ContextDestroyed <- true
            | None -> ()
            i <- i + 1
        i <- 0
        while i < oldContexts.Length do
            match oldContexts.[i] with
            | Some c -> reapContext c
            | None -> ()
            i <- i + 1
        let mutable released = true
        i <- 0
        while i < oldSurfaces.Length do
            match oldSurfaces.[i] with
            | Some s -> if not (reapSurface s) then released <- false
            | None -> ()
            i <- i + 1
        finish key (if released then eglSuccess else eglBadAccess)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetError")>]
let eglGetError () : int =
    let key : int64 = threadKey ()
    if key = 0L then eglNotInitialized
    else
        match findThread key with
        | Some t ->
            let code : int = t.Error
            setError key eglSuccess
            code
        | None -> eglSuccess

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglBindAPI")>]
let eglBindAPI (api: int) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    elif api = 0x30A0 then finish key eglSuccess    // OPENGL_ES_API
    else finish key eglBadParameter

// ---- Config ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglChooseConfig")>]
let eglChooseConfig (display: int64) (attributes: int64) (configs: int64) (configSize: int) (countOut: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let mutable error : int = checkDisplay display
        if error = eglSuccess && (countOut = 0L || (configs <> 0L && configSize < 0)) then
            error <- eglBadParameter
        // Spec defaults: WINDOW_BIT, and OPENGL_ES_BIT, which no config has.
        let mutable surfaceMask : int = windowBit
        let mutable renderableMask : int = 1
        let mutable requestedId : int = eglDontCare
        let mutable candidates : int = (1 <<< configCount) - 1
        let mutable cursor : int64 = attributes
        let mutable pairs : int = 0
        let mutable more : bool = error = eglSuccess && attributes <> 0L
        while more do
            let name : int = readEglInt cursor
            if name = eglNone then
                more <- false
            elif pairs >= maxAttributePairs then
                error <- eglBadAttribute
                more <- false
            else
                let value : int = readEglInt (cursor + 4L)
                if name = eglMatchNativePixmap then
                    if value <> eglNone && value <> eglDontCare then error <- eglBadNativePixmap
                else
                    // Every config knows the same attribute names.
                    match configValue 1 name with
                    | None -> error <- eglBadAttribute
                    | Some _ ->
                        if not (criterionInRange name value) then
                            error <- eglBadAttribute
                        elif name = eglSurfaceType then
                            surfaceMask <- (if value = eglDontCare then 0 else value)
                        elif name = eglRenderableType then
                            renderableMask <- (if value = eglDontCare then 0 else value)
                        elif name = eglConfigId then
                            requestedId <- value
                        else
                            candidates <- filterConfigs candidates name value
                cursor <- cursor + 8L
                pairs <- pairs + 1
                if error <> eglSuccess then more <- false
        if error <> eglSuccess then finish key error
        else
            let masksMatch : bool =
                (surfaceTypes () &&& surfaceMask) = surfaceMask && (4 &&& renderableMask) = renderableMask
            let mutable count : int = 0
            let mutable id = 1
            while id <= configCount do
                // CONFIG_ID overrides every other criterion.
                let selected : bool =
                    if requestedId <> eglDontCare then requestedId = id
                    else masksMatch && (candidates &&& configBit id) <> 0
                if selected then
                    if configs = 0L then
                        count <- count + 1
                    elif count < configSize then
                        ptrWrite64 (configs + int64 count * 8L) (configHandle id)
                        count <- count + 1
                id <- id + 1
            ptrWrite32 countOut count
            finish key eglSuccess

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetConfigAttrib")>]
let eglGetConfigAttrib (display: int64) (config: int64) (attribute: int) (valueOut: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let error : int = checkConfig display config
        if error <> eglSuccess then finish key error
        else
            match configValue (configIdOf config) attribute with
            | None -> finish key eglBadAttribute
            | Some value ->
                if valueOut = 0L then finish key eglBadParameter
                else
                    ptrWrite32 valueOut value
                    finish key eglSuccess

// ---- Context ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglCreateContext")>]
let eglCreateContext (display: int64) (config: int64) (share: int64) (attributes: int64) : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else
        let mutable error : int = checkConfig display config
        let mutable version : int = 1
        let mutable cursor : int64 = attributes
        let mutable pairs : int = 0
        let mutable more : bool = error = eglSuccess && attributes <> 0L
        while more do
            let name : int = readEglInt cursor
            if name = eglNone then
                more <- false
            elif name <> 0x3098 || pairs >= maxAttributePairs then // CONTEXT_CLIENT_VERSION
                error <- eglBadAttribute
                more <- false
            else
                version <- readEglInt (cursor + 4L)
                cursor <- cursor + 8L
                pairs <- pairs + 1
        if error = eglSuccess && version <> 2 then
            // ES 1 is a valid request (and the default) that this config cannot satisfy.
            error <- (if version = 1 then eglBadConfig else eglBadAttribute)
        if error = eglSuccess && share <> 0L then
            match findContext share with
            | Some _ -> error <- eglBadMatch        // sharing is unsupported
            | None -> error <- eglBadContext
        let slot : int = if error = eglSuccess then freeContextSlot () else -1
        if error = eglSuccess && slot < 0 then error <- eglBadAlloc
        if error <> eglSuccess then
            setError key error
            0L
        else
            // Creating the state is purely managed, so the slot stays free throughout.
            let state : PosixGlesState.State = PosixGlesState.create ()
            let id : int64 = takeId ()
            let context : Context =
                { ContextId = id
                  ContextConfigId = configIdOf config
                  GlState = state
                  ContextOwner = 0L
                  ContextDestroyed = false
                  ContextDisposed = false }
            contexts.[slot] <- Some context
            setError key eglSuccess
            id

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglDestroyContext")>]
let eglDestroyContext (display: int64) (contextId: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let error : int = checkDisplay display
        if error <> eglSuccess then finish key error
        else
            match findContext contextId with
            | None -> finish key eglBadContext
            | Some c ->
                unpublishContext contextId
                c.ContextDestroyed <- true
                reapContext c
                finish key eglSuccess

// ---- Surface ----

// LARGEST_PBUFFER, TEXTURE_FORMAT, TEXTURE_TARGET, MIPMAP_TEXTURE, MIPMAP_LEVEL
let isPbufferOnly (name: int) : bool =
    name = 0x3058 || (name >= 0x3080 && name <= 0x3083)

// Parses the attributes, then allocates and publishes a surface. `checkedCode` is the
// caller's validation result; config is valid whenever it is EGL_SUCCESS. A window's size is
// the grant's: WIDTH and HEIGHT may restate it but never change it.
let createSurface (key: int64) (checkedCode: int) (config: int64) (window: bool) (attributes: int64) : int64 =
    let mutable error : int = checkedCode
    let mutable width : int = if window then presentWidth () else 0
    let mutable height : int = if window then presentHeight () else 0
    let mutable largest : int = 0
    let mutable cursor : int64 = attributes
    let mutable pairs : int = 0
    let mutable more : bool = error = eglSuccess && attributes <> 0L
    while more do
        let name : int = readEglInt cursor
        if name = eglNone then
            more <- false
        elif pairs >= maxAttributePairs then
            error <- eglBadAttribute
            more <- false
        else
            let value : int = readEglInt (cursor + 4L)
            if window && isPbufferOnly name then
                error <- eglBadAttribute
            elif name = 0x3057 then             // WIDTH
                if window then
                    if value <> width then error <- eglBadMatch
                elif value < 0 then error <- eglBadParameter
                else width <- value
            elif name = 0x3056 then             // HEIGHT
                if window then
                    if value <> height then error <- eglBadMatch
                elif value < 0 then error <- eglBadParameter
                else height <- value
            elif name = 0x3058 then             // LARGEST_PBUFFER
                if value = 0 || value = 1 then largest <- value else error <- eglBadAttribute
            elif name = 0x3080 then             // TEXTURE_FORMAT
                if value = 0x305D || value = 0x305E then error <- eglBadMatch
                elif value <> eglNoTexture then error <- eglBadAttribute
            elif name = 0x3081 then             // TEXTURE_TARGET
                if value = 0x305F then error <- eglBadMatch
                elif value <> eglNoTexture then error <- eglBadAttribute
            elif name = 0x3082 then             // MIPMAP_TEXTURE
                if value = 1 then error <- eglBadMatch
                elif value <> 0 then error <- eglBadAttribute
            elif name = 0x3087 then             // VG_COLORSPACE: only the sRGB default
                if value = 0x308A then error <- eglBadMatch
                elif value <> 0x3089 then error <- eglBadAttribute
            elif name = 0x3088 then             // VG_ALPHA_FORMAT: only the NONPRE default
                if value = 0x308C then error <- eglBadMatch
                elif value <> 0x308B then error <- eglBadAttribute
            else
                error <- eglBadAttribute
            cursor <- cursor + 8L
            pairs <- pairs + 1
            if error <> eglSuccess then more <- false
    if error = eglSuccess && largest = 1 then
        if width > maxPbufferSide then width <- maxPbufferSide
        if height > maxPbufferSide then height <- maxPbufferSide
    let mutable lease : EnvironmentRuntime.WindowLease option = None
    if error = eglSuccess then
        if width = 0 || height = 0 || width > maxPbufferSide || height > maxPbufferSide || freeSurfaceSlot () < 0 then
            error <- eglBadAlloc
        elif window then
            // Claimed last, but before allocating, so a concurrent window creation through
            // any API fails instead.
            lease <- EnvironmentRuntime.tryClaimWindow ()
            match lease with
            | Some _ -> ()
            | None -> error <- eglBadAlloc      // the native window is already owned
    if error <> eglSuccess then
        setError key error
        0L
    else
        match EnvGraphics.create width height with
        | None ->
            releaseLease lease
            setError key eglBadAlloc
            0L
        | Some target ->
            // The display or the last slot may have gone during allocation.
            let slot : int = freeSurfaceSlot ()
            if not initialized || slot < 0 then
                let lost : int = if initialized then eglBadAlloc else eglNotInitialized
                let released : bool = releaseTarget target lease
                setError key (if released then lost else eglBadAccess)
                0L
            else
                let id : int64 = takeId ()
                let configId : int = configIdOf config
                let surface : Surface =
                    { Width = width
                      Height = height
                      Target = target
                      SurfaceId = id
                      ConfigId = configId
                      DepthBits = configDepth configId
                      Lease = lease
                      Largest = largest
                      SurfaceOwner = 0L
                      SurfaceDestroyed = false
                      SurfaceDisposed = false }
                surfaces.[slot] <- Some surface
                setError key eglSuccess
                id

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglCreatePbufferSurface")>]
let eglCreatePbufferSurface (display: int64) (config: int64) (attributes: int64) : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else createSurface key (checkConfig display config) config false attributes

// The only native window is 0, the SDK's implicit window on the authorized grant. No other
// handle or window protocol is accepted. Its size is the grant's; the SDK's WIDTH and HEIGHT
// must equal it, and default to it when omitted.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglCreateWindowSurface")>]
let eglCreateWindowSurface (display: int64) (config: int64) (nativeWindow: int64) (attributes: int64) : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else
        let mutable error : int = checkConfig display config
        if error = eglSuccess then
            if nativeWindow <> 0L then error <- eglBadNativeWindow
            elif (surfaceTypes () &&& windowBit) = 0 then error <- eglBadMatch
        createSurface key error config true attributes

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglDestroySurface")>]
let eglDestroySurface (display: int64) (surfaceId: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let error : int = checkDisplay display
        if error <> eglSuccess then finish key error
        else
            match findSurface surfaceId with
            | None -> finish key eglBadSurface
            | Some s ->
                unpublishSurface surfaceId
                s.SurfaceDestroyed <- true
                let released : bool = reapSurface s
                finish key (if released then eglSuccess else eglBadAccess)

let surfaceValue (s: Surface) (name: int) : int option =
    if name = eglConfigId then Some s.ConfigId
    elif name = 0x3057 then Some s.Width
    elif name = 0x3056 then Some s.Height
    elif name = 0x3058 then Some s.Largest
    elif name = 0x3080 then Some eglNoTexture       // TEXTURE_FORMAT
    elif name = 0x3081 then Some eglNoTexture       // TEXTURE_TARGET
    elif name = 0x3082 then Some 0                  // MIPMAP_TEXTURE
    elif name = 0x3083 then Some 0                  // MIPMAP_LEVEL
    elif name = 0x3086 then Some 0x3084             // RENDER_BUFFER: BACK_BUFFER
    elif name = 0x3087 then Some 0x3089             // VG_COLORSPACE: sRGB
    elif name = 0x3088 then Some 0x308B             // VG_ALPHA_FORMAT: NONPRE
    elif name >= 0x3090 && name <= 0x3092 then Some (-1) // resolution, aspect: EGL_UNKNOWN
    elif name = 0x3093 then                         // SWAP_BEHAVIOR: DESTROYED, PRESERVED
        Some (if isWindow s then 0x3095 else 0x3094)
    elif name = 0x3099 then Some 0x309A             // MULTISAMPLE_RESOLVE: DEFAULT
    else None

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglQuerySurface")>]
let eglQuerySurface (display: int64) (surfaceId: int64) (attribute: int) (valueOut: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let error : int = checkDisplay display
        if error <> eglSuccess then finish key error
        else
            match findSurface surfaceId with
            | None -> finish key eglBadSurface
            | Some s ->
                match surfaceValue s attribute with
                | None -> finish key eglBadAttribute
                | Some value ->
                    if valueOut = 0L then finish key eglBadParameter
                    else
                        // EGL leaves the value unmodified for pbuffer attributes of a window.
                        if not (isWindow s && isPbufferOnly attribute) then ptrWrite32 valueOut value
                        finish key eglSuccess

// The surface must be the current draw surface. Swapping a pbuffer has no effect. A window's
// target cannot be released during present, because this thread's binding owns it.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglSwapBuffers")>]
let eglSwapBuffers (display: int64) (surfaceId: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let error : int = checkDisplay display
        if error <> eglSuccess then finish key error
        else
            match findSurface surfaceId with
            | None -> finish key eglBadSurface
            | Some s ->
                match bindingOf key with
                | None -> finish key eglBadSurface
                | Some b ->
                    if b.Draw.SurfaceId <> surfaceId then finish key eglBadSurface
                    elif not (isWindow s) then finish key eglSuccess
                    else
                        // Presentation may have been lost since the window was created.
                        let allowed : bool =
                            windowAvailable () && s.Width = presentWidth () && s.Height = presentHeight ()
                        let presented : bool = allowed && EnvGraphics.present s.Target
                        finish key (if presented then eglSuccess else eglBadAccess)

// ---- Current binding ----

// Unbinds the calling thread and performs any disposal deferred by the binding.
let releaseBinding (key: int64) : bool =
    match findThread key with
    | None -> true
    | Some t ->
        match t.Bound with
        | None -> true
        | Some old ->
            t.Bound <- None
            disown old
            reapBinding old

let bindCurrent (key: int64) (c: Context) (draw: Surface) (read: Surface) : int =
    // The configs differ only in depth size, so compatible means identical.
    if draw.ConfigId <> c.ContextConfigId || read.ConfigId <> c.ContextConfigId then
        finish key eglBadMatch
    elif (c.ContextOwner <> 0L && c.ContextOwner <> key)
       || (draw.SurfaceOwner <> 0L && draw.SurfaceOwner <> key)
       || (read.SurfaceOwner <> 0L && read.SurfaceOwner <> key) then
        finish key eglBadAccess
    else
        let binding : Binding = { State = c.GlState; Draw = draw; Read = read; Context = c }
        let t : ThreadRecord = ensureThread key
        let previous : Binding option = t.Bound
        match previous with
        | Some old -> disown old
        | None -> ()
        c.ContextOwner <- key
        draw.SurfaceOwner <- key
        read.SurfaceOwner <- key
        t.Bound <- Some binding
        t.Error <- eglSuccess
        // The switch is committed. Objects carried over are owned again, so not reaped.
        PosixGlesState.firstBind c.GlState draw.Width draw.Height
        match previous with
        | Some old ->
            let _released : bool = reapBinding old
            ()
        | None -> ()
        1

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglMakeCurrent")>]
let eglMakeCurrent (display: int64) (drawId: int64) (readId: int64) (contextId: int64) : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    elif display <> displayHandle then finish key eglBadDisplay
    elif contextId = 0L && drawId = 0L && readId = 0L then
        // Releasing is allowed after eglTerminate, to complete deferred disposal.
        let _released : bool = releaseBinding key
        finish key eglSuccess
    elif not initialized then finish key eglNotInitialized
    elif contextId = 0L then finish key eglBadMatch
    else
        match findContext contextId with
        | None -> finish key eglBadContext
        | Some c ->
            if drawId = 0L || readId = 0L then finish key eglBadMatch
            else
                match findSurface drawId with
                | None -> finish key eglBadSurface
                | Some draw ->
                    match findSurface readId with
                    | None -> finish key eglBadSurface
                    | Some read -> bindCurrent key c draw read

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglReleaseThread")>]
let eglReleaseThread () : int =
    let key : int64 = threadKey ()
    if key = 0L then 0
    else
        let released : bool = releaseBinding key
        finish key (if released then eglSuccess else eglBadAccess)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetCurrentContext")>]
let eglGetCurrentContext () : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else
        setError key eglSuccess
        match bindingOf key with
        | Some b -> b.Context.ContextId
        | None -> 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetCurrentDisplay")>]
let eglGetCurrentDisplay () : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    else
        setError key eglSuccess
        match bindingOf key with
        | Some _ -> displayHandle
        | None -> 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_eglGetCurrentSurface")>]
let eglGetCurrentSurface (which: int) : int64 =
    let key : int64 = threadKey ()
    if key = 0L then 0L
    elif which <> 0x3059 && which <> 0x305A then    // DRAW, READ
        setError key eglBadParameter
        0L
    else
        setError key eglSuccess
        match bindingOf key with
        | Some b -> if which = 0x3059 then b.Draw.SurfaceId else b.Read.SurfaceId
        | None -> 0L
