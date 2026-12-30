/// Standalone SDK client: clears an 8x8 pbuffer twice through EGL/GLES2 and verifies the readback.
/// Compiled with --shared --no-heap --emit-obj and started by user/environments/Start.fs.
///
/// Exit codes: 0 verified; 1 page; 10-18 setup; 20-24 red frame; 30-34 cyan frame;
/// 40-45 teardown. The first failure wins, and cleanup always runs.
module RbtRenderTest

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_alloc_pages")>]
let palAllocPages (hint: int64) (pages: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_free_pages")>]
let palFreePages (address: int64) (pages: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglGetError")>]
let eglGetError () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglGetDisplay")>]
let eglGetDisplay (nativeDisplay: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglInitialize")>]
let eglInitialize (display: int64) (major: int64) (minor: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglTerminate")>]
let eglTerminate (display: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglBindAPI")>]
let eglBindAPI (api: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglChooseConfig")>]
let eglChooseConfig (display: int64) (attribs: int64) (configs: int64) (size: int64) (count: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglCreateContext")>]
let eglCreateContext (display: int64) (config: int64) (share: int64) (attribs: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglDestroyContext")>]
let eglDestroyContext (display: int64) (context: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglCreatePbufferSurface")>]
let eglCreatePbufferSurface (display: int64) (config: int64) (attribs: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglDestroySurface")>]
let eglDestroySurface (display: int64) (surface: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:eglMakeCurrent")>]
let eglMakeCurrent (display: int64) (draw: int64) (read: int64) (context: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv:glGetError")>]
let glGetError () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:glClearColor")>]
let glClearColor (red: float32) (green: float32) (blue: float32) (alpha: float32) : unit =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv:glClear")>]
let glClear (mask: int64) : unit = failwith "intrinsic"

/// The seventh argument is passed on the stack.
[<CompilerIntrinsic("sysv:glReadPixels")>]
let glReadPixels (x: int64) (y: int64) (width: int64) (height: int64)
                 (format: int64) (kind: int64) (pixels: int64) : unit = failwith "intrinsic"

// Scratch page offsets. Canaries sit directly against both ends of the 8x8 RGBA8 image.
[<Literal>]
let VersionOffset = 0L // major, minor
[<Literal>]
let CountOffset = 8L
[<Literal>]
let ConfigOffset = 16L
[<Literal>]
let ConfigAttribs = 64L
[<Literal>]
let ContextAttribs = 128L
[<Literal>]
let SurfaceAttribs = 160L
[<Literal>]
let FrontCanary = 960L
[<Literal>]
let Pixels = 1024L
[<Literal>]
let BackCanary = 1280L

[<Literal>]
let PixelWords = 64
[<Literal>]
let CanaryWords = 16
[<Literal>]
let Poison = 0x5A5A5A5A
[<Literal>]
let Canary = 0x3CC3A55A

/// Narrow C int / EGLBoolean result.
let succeeded (result: int64) : bool = int result <> 0

let eglClean () : bool = int (eglGetError ()) = 0x3000 // EGL_SUCCESS

/// Keeps the first failure.
let check (status: int64) (ok: bool) (code: int64) : int64 =
    if status = 0L && not ok then code else status

let fill (address: int64) (words: int) (value: int) : unit =
    let mutable i = 0
    while i < words do
        ptrWrite32 (address + int64 i * 4L) value
        i <- i + 1

let allEqual (address: int64) (words: int) (value: int) : bool =
    let mutable i = 0
    while i < words && ptrRead32 (address + int64 i * 4L) = value do
        i <- i + 1
    i = words

let writePair (address: int64) (name: int) (value: int) : unit =
    ptrWrite32 address name
    ptrWrite32 (address + 4L) value

let writeAttribs (page: int64) : unit =
    let config = page + ConfigAttribs
    writePair config 0x3033 1             // EGL_SURFACE_TYPE, EGL_PBUFFER_BIT
    writePair (config + 8L) 0x3040 4      // EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT
    writePair (config + 16L) 0x3024 8     // EGL_RED_SIZE
    writePair (config + 24L) 0x3023 8     // EGL_GREEN_SIZE
    writePair (config + 32L) 0x3022 8     // EGL_BLUE_SIZE
    writePair (config + 40L) 0x3021 8     // EGL_ALPHA_SIZE
    ptrWrite32 (config + 48L) 0x3038      // EGL_NONE
    writePair (page + ContextAttribs) 0x3098 2 // EGL_CONTEXT_CLIENT_VERSION
    ptrWrite32 (page + ContextAttribs + 8L) 0x3038
    writePair (page + SurfaceAttribs) 0x3057 8 // EGL_WIDTH
    writePair (page + SurfaceAttribs + 8L) 0x3056 8 // EGL_HEIGHT
    ptrWrite32 (page + SurfaceAttribs + 16L) 0x3038

/// Clears, reads back and verifies one frame. Returns 0, or code + 0..4 for a GL error,
/// EGL error, front canary, back canary or pixel mismatch.
let renderFrame (page: int64) (red: float32) (green: float32) (blue: float32)
                (expected: int) (code: int64) : int64 =
    fill (page + FrontCanary) CanaryWords Canary
    fill (page + Pixels) PixelWords Poison
    fill (page + BackCanary) CanaryWords Canary
    glClearColor red green blue 1.0f
    glClear 0x4000L // GL_COLOR_BUFFER_BIT
    glReadPixels 0L 0L 8L 8L 0x1908L 0x1401L (page + Pixels) // GL_RGBA, GL_UNSIGNED_BYTE
    let mutable status = check 0L (int (glGetError ()) = 0) code
    status <- check status (eglClean ()) (code + 1L)
    status <- check status (allEqual (page + FrontCanary) CanaryWords Canary) (code + 2L)
    status <- check status (allEqual (page + BackCanary) CanaryWords Canary) (code + 3L)
    check status (allEqual (page + Pixels) PixelWords expected) (code + 4L)

/// Creates the context and surface on an initialized display, renders, then destroys both.
let renderDisplay (page: int64) (display: int64) : int64 =
    let mutable status = 0L
    let mutable context = 0L
    let mutable surface = 0L
    let mutable current = false
    writeAttribs page
    status <- check status (succeeded (eglBindAPI 0x30A0L)) 12L // EGL_OPENGL_ES_API
    if status = 0L then
        let chosen = eglChooseConfig display (page + ConfigAttribs) (page + ConfigOffset) 1L (page + CountOffset)
        status <- check status (succeeded chosen) 13L
        status <- check status (ptrRead32 (page + CountOffset) = 1) 14L
    if status = 0L then
        context <- eglCreateContext display (ptrRead64 (page + ConfigOffset)) 0L (page + ContextAttribs)
        status <- check status (context <> 0L) 15L
    if status = 0L then
        surface <- eglCreatePbufferSurface display (ptrRead64 (page + ConfigOffset)) (page + SurfaceAttribs)
        status <- check status (surface <> 0L) 16L
    if status = 0L then
        current <- succeeded (eglMakeCurrent display surface surface context)
        status <- check status current 17L
    if status = 0L then
        status <- check status (eglClean ()) 18L
    // GL_RGBA bytes read as little-endian words: 0xAABBGGRR.
    if status = 0L then
        status <- renderFrame page 1.0f 0.0f 0.0f 0xFF0000FF 20L
    if status = 0L then
        status <- renderFrame page 0.0f 1.0f 1.0f 0xFFFFFF00 30L
    if current then
        status <- check status (succeeded (eglMakeCurrent display 0L 0L 0L)) 40L
    if surface <> 0L then
        status <- check status (succeeded (eglDestroySurface display surface)) 41L
    if context <> 0L then
        status <- check status (succeeded (eglDestroyContext display context)) 42L
    status

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_demo_main")>]
let run () : int64 =
    let page = palAllocPages 0L 1L 2L // RBT_PROT_READWRITE
    if page <= 0L then
        1L
    else
        let mutable status = 0L
        let display = eglGetDisplay 0L // EGL_DEFAULT_DISPLAY
        if display = 0L then
            status <- 10L
        elif not (succeeded (eglInitialize display (page + VersionOffset) (page + VersionOffset + 4L))) then
            status <- 11L
        else
            status <- renderDisplay page display
            status <- check status (succeeded (eglTerminate display)) 43L
            status <- check status (eglClean ()) 44L
        check status (int (palFreePages page 1L) = 0) 45L
