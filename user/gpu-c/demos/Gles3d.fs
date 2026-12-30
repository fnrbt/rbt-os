/// EGL + GLES2 demo: indexed textured triangles with depth testing and face culling,
/// verified by readback and presented with eglSwapBuffers. Port of gles_3d_demo.c.
///
/// Status codes (0 = verified and presented). The first failure wins; cleanup always runs.
///    1 scratch pages / oracle arguments
///   10 display           11 initialize        12 bind API          13 choose config
///   14 no config         15 context           16 surface           17 make current
///   18 query surface     19 surface size      20 EGL error
///   30-32 vertex shader, 33-35 fragment shader, 36-38 program: create, GL error, compile/link
///   40 buffers           41 clear state       42 uMvp location     43 uTint location
///   44 uniforms/texture  45 aPos location     46 aCol location     47 vertex attributes
///   50 draws             51 readback          52 EGL error         53 swap
///   54 EGL error after swap
///   60 clear pixel       61 center pixel      62 near-top pixel    63 far-left pixel
///   70 delete objects    71 unbind            72 destroy surface   73 destroy context
///   74 terminate         75 EGL error         76 free scratch pages
module Gles3d

open GlesAbi

// ---- Scratch layout: one state page, then the 320x240 RGBA8 readback (75 pages) ----

[<Literal>]
let VersionOut = 0L // major, minor
[<Literal>]
let CountOut = 8L
[<Literal>]
let ConfigOut = 16L
[<Literal>]
let ValueOut = 24L // two GLint / EGLint
[<Literal>]
let SourceSlot = 32L // const char *
[<Literal>]
let VertexShader = 40L // GLuint names from here
[<Literal>]
let FragmentShader = 44L
[<Literal>]
let Program = 48L
[<Literal>]
let VertexBuffer = 52L
[<Literal>]
let IndexBuffer = 56L
[<Literal>]
let Palette = 60L
[<Literal>]
let ConfigAttribs = 64L
[<Literal>]
let ContextAttribs = 128L
[<Literal>]
let SurfaceAttribs = 160L
[<Literal>]
let StateBytes = 4096L
[<Literal>]
let Readback = 4096L
[<Literal>]
let ReadbackBytes = 307200L

#if GLES_ORACLE
[<Literal>]
let SurfaceBit = 1 // EGL_PBUFFER_BIT
[<Literal>]
let ScratchBytes = 311296L
#else
[<Literal>]
let SurfaceBit = 4 // EGL_WINDOW_BIT
[<Literal>]
let ScratchPages = 76L
#endif

// ---- Helpers ----

/// Narrow C int / EGLBoolean result.
let succeeded (result: int64) : bool = int result <> 0

let eglClean () : bool = int (eglGetError ()) = 0x3000 // EGL_SUCCESS

let glClean () : bool = int (glGetError ()) = 0

/// Keeps the first failure.
let check (status: int64) (ok: bool) (code: int64) : int64 =
    if status = 0L && not ok then code else status

/// GL object name stored in a 32-bit state slot.
let nameAt (page: int64) (slot: int64) : int64 = int64 (ptrRead32 (page + slot))

let fill (address: int64) (bytes: int64) (value: int64) : unit =
    let mutable i = 0L
    while i < bytes do
        ptrWrite64 (address + i) value
        i <- i + 8L

let writePair (address: int64) (name: int) (value: int) : unit =
    ptrWrite32 address name
    ptrWrite32 (address + 4L) value

let writeAttribs (page: int64) : unit =
    let config = page + ConfigAttribs
    writePair config 0x3033 SurfaceBit    // EGL_SURFACE_TYPE
    writePair (config + 8L) 0x3040 4      // EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT
    writePair (config + 16L) 0x3024 8     // EGL_RED_SIZE
    writePair (config + 24L) 0x3023 8     // EGL_GREEN_SIZE
    writePair (config + 32L) 0x3022 8     // EGL_BLUE_SIZE
    writePair (config + 40L) 0x3021 8     // EGL_ALPHA_SIZE
    writePair (config + 48L) 0x3025 32    // EGL_DEPTH_SIZE
    ptrWrite32 (config + 56L) 0x3038      // EGL_NONE
    writePair (page + ContextAttribs) 0x3098 2 // EGL_CONTEXT_CLIENT_VERSION
    ptrWrite32 (page + ContextAttribs + 8L) 0x3038
    writePair (page + SurfaceAttribs) 0x3057 320 // EGL_WIDTH
    writePair (page + SurfaceAttribs + 8L) 0x3056 240 // EGL_HEIGHT
    ptrWrite32 (page + SurfaceAttribs + 16L) 0x3038

// ---- Program ----

/// Returns 0, or code + 0..2 for a create, GL or compile failure.
let compileShader (page: int64) (slot: int64) (kind: int64) (source: int64) (code: int64) : int64 =
    ptrWrite32 (page + slot) (int (glCreateShader kind))
    let shader = nameAt page slot
    if shader = 0L then
        code
    else
        ptrWrite64 (page + SourceSlot) source
        ptrWrite32 (page + ValueOut) 0
        glShaderSource shader 1L (page + SourceSlot) 0L
        glCompileShader shader
        glGetShaderiv shader 0x8B81L (page + ValueOut) // GL_COMPILE_STATUS
        let status = check 0L (glClean ()) (code + 1L)
        check status (ptrRead32 (page + ValueOut) <> 0) (code + 2L)

let linkProgram (page: int64) : int64 =
    ptrWrite32 (page + Program) (int (glCreateProgram ()))
    let program = nameAt page Program
    if program = 0L then
        36L
    else
        ptrWrite32 (page + ValueOut) 0
        glAttachShader program (nameAt page VertexShader)
        glAttachShader program (nameAt page FragmentShader)
        glLinkProgram program
        glGetProgramiv program 0x8B82L (page + ValueOut) // GL_LINK_STATUS
        let status = check 0L (glClean ()) 37L
        check status (ptrRead32 (page + ValueOut) <> 0) 38L

let buildProgram (page: int64) (data: int64) : int64 =
    let mutable status = compileShader page VertexShader 0x8B31L (data + InVertexSource) 30L
    if status = 0L then
        status <- compileShader page FragmentShader 0x8B30L (data + InFragmentSource) 33L
    if status = 0L then
        status <- linkProgram page
    status

// ---- Scene ----

let uploadBuffer (page: int64) (slot: int64) (target: int64) (data: int64) (bytes: int64) : unit =
    glGenBuffers 1L (page + slot)
    glBindBuffer target (nameAt page slot)
    glBufferData target bytes data 0x88E4L // GL_STATIC_DRAW

let uploadGeometry (page: int64) (data: int64) : int64 =
    uploadBuffer page VertexBuffer 0x8892L (data + InVertices) 192L // GL_ARRAY_BUFFER
    uploadBuffer page IndexBuffer 0x8893L (data + InIndices) 12L // GL_ELEMENT_ARRAY_BUFFER
    let status = check 0L (glClean ()) 40L
    check status (nameAt page VertexBuffer <> 0L && nameAt page IndexBuffer <> 0L) 40L

let clearTarget () : int64 =
    glViewport 0L 0L 320L 240L
    glEnable 0x0B71L // GL_DEPTH_TEST
    glDepthFunc 0x0201L // GL_LESS
    glClearColor 0.08f 0.12f 0.22f 1.0f
    glClearDepthf 1.0f
    glClear 0x4100L // GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT
    check 0L (glClean ()) 41L

/// The default minification filter needs mipmaps, so without MIN_FILTER the texture is
/// incomplete and samples as black. Only the oracle's negative case passes complete = 0.
let uploadPalette (page: int64) (data: int64) (complete: int64) : unit =
    glGenTextures 1L (page + Palette)
    glBindTexture 0x0DE1L (nameAt page Palette) // GL_TEXTURE_2D
    glTexImage2D 0x0DE1L 0L 0x1908L 2L 1L 0L 0x1908L 0x1401L (data + InPalette) // GL_RGBA, GL_UNSIGNED_BYTE
    glTexParameteri 0x0DE1L 0x2802L 0x812FL // GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE
    glTexParameteri 0x0DE1L 0x2800L 0x2600L // GL_TEXTURE_MAG_FILTER, GL_NEAREST
    if complete <> 0L then
        glTexParameteri 0x0DE1L 0x2801L 0x2600L // GL_TEXTURE_MIN_FILTER, GL_NEAREST

let bindUniforms (page: int64) (data: int64) (complete: int64) : int64 =
    let program = nameAt page Program
    glUseProgram program
    let mvp = int (glGetUniformLocation program (data + InMvpName))
    let tint = int (glGetUniformLocation program (data + InTintName))
    let mutable status = check 0L (mvp <> -1) 42L
    status <- check status (tint <> -1) 43L
    if status = 0L then
        glUniformMatrix4fv (int64 mvp) 1L 0L (data + InMvp)
        uploadPalette page data complete
        glUniform1i (int64 tint) 0L
        status <- check status (glClean ()) 44L
        status <- check status (nameAt page Palette <> 0L) 44L
    status

/// vec4 float attribute in the 32-byte interleaved vertex.
let bindAttribute (location: int64) (offset: int64) : unit =
    glEnableVertexAttribArray location
    glVertexAttribPointer location 4L 0x1406L 0L 32L offset // GL_FLOAT

let bindAttributes (page: int64) (data: int64) : int64 =
    let program = nameAt page Program
    let pos = int (glGetAttribLocation program (data + InPosName))
    let col = int (glGetAttribLocation program (data + InColName))
    let mutable status = check 0L (pos <> -1) 45L
    status <- check status (col <> -1) 46L
    if status = 0L then
        bindAttribute (int64 pos) 0L
        bindAttribute (int64 col) 16L
        status <- check status (glClean ()) 47L
    status

let drawTriangle (frontFace: int64) (indexOffset: int64) : unit =
    glFrontFace frontFace
    glDrawElements 4L 3L 0x1403L indexOffset // GL_TRIANGLES, GL_UNSIGNED_SHORT

/// The triangles have opposite winding. The last draw has no depth test and would cover
/// the center if cull state were lost between record and submit.
let drawTriangles () : int64 =
    glEnable 0x0B44L // GL_CULL_FACE
    glCullFace 0x0405L // GL_BACK
    drawTriangle 0x0901L 0L // GL_CCW, near
    drawTriangle 0x0900L 6L // GL_CW, far
    glDisable 0x0B71L // GL_DEPTH_TEST
    drawTriangle 0x0901L 6L // GL_CCW, far: culled
    check 0L (glClean ()) 50L

let drawScene (page: int64) (complete: int64) : int64 =
    let data = inputs ()
    let mutable status = buildProgram page data
    if status = 0L then status <- uploadGeometry page data
    if status = 0L then status <- clearTarget ()
    if status = 0L then status <- bindUniforms page data complete
    if status = 0L then status <- bindAttributes page data
    if status = 0L then status <- drawTriangles ()
    status

// ---- Readback, presentation and verification ----

/// Reads the back buffer before the swap, which leaves its contents undefined.
let readAndPresent (page: int64) (display: int64) (surface: int64) : int64 =
    fill (page + Readback) ReadbackBytes 0x5A5A5A5A5A5A5A5AL
    glReadPixels 0L 0L 320L 240L 0x1908L 0x1401L (page + Readback) // GL_RGBA, GL_UNSIGNED_BYTE
    let mutable status = check 0L (glClean ()) 51L
    status <- check status (eglClean ()) 52L
    if status = 0L then
        status <- check status (succeeded (eglSwapBuffers display surface)) 53L
        status <- check status (eglClean ()) 54L
    status

let near (pixel: int) (shift: int) (expected: int) : bool =
    let channel = (pixel >>> shift) &&& 255
    let delta = if channel > expected then channel - expected else expected - channel
    delta <= 4

/// Rows are bottom-first; RGBA bytes read as a little-endian word put red in the low byte.
let pixelMatches (page: int64) (x: int64) (y: int64) (red: int) (green: int) (blue: int) : bool =
    let pixel = ptrRead32 (page + Readback + (y * 320L + x) * 4L)
    near pixel 0 red && near pixel 8 green && near pixel 16 blue

let verifyPixels (page: int64) : int64 =
    let mutable status = check 0L (pixelMatches page 10L 10L 20 31 56) 60L
    status <- check status (pixelMatches page 160L 120L 255 128 0) 61L
    status <- check status (pixelMatches page 100L 70L 255 128 0) 62L
    check status (pixelMatches page 80L 190L 0 128 255) 63L

/// Deletes whatever was created; needs the context current.
let deleteObjects (page: int64) : bool =
    if nameAt page Palette <> 0L then glDeleteTextures 1L (page + Palette)
    if nameAt page IndexBuffer <> 0L then glDeleteBuffers 1L (page + IndexBuffer)
    if nameAt page VertexBuffer <> 0L then glDeleteBuffers 1L (page + VertexBuffer)
    if nameAt page Program <> 0L then glDeleteProgram (nameAt page Program)
    if nameAt page FragmentShader <> 0L then glDeleteShader (nameAt page FragmentShader)
    if nameAt page VertexShader <> 0L then glDeleteShader (nameAt page VertexShader)
    glClean ()

let renderCurrent (page: int64) (display: int64) (surface: int64) (complete: int64) : int64 =
    let mutable status = drawScene page complete
    if status = 0L then status <- readAndPresent page display surface
    if status = 0L then status <- verifyPixels page
    check status (deleteObjects page) 70L

// ---- EGL lifetime ----

let createSurface (page: int64) (display: int64) (config: int64) : int64 =
#if GLES_ORACLE
    eglCreatePbufferSurface display config (page + SurfaceAttribs)
#else
    eglCreateWindowSurface display config 0L (page + SurfaceAttribs)
#endif

let checkSurfaceSize (page: int64) (display: int64) (surface: int64) : int64 =
    let width = eglQuerySurface display surface 0x3057L (page + ValueOut) // EGL_WIDTH
    let height = eglQuerySurface display surface 0x3056L (page + ValueOut + 4L) // EGL_HEIGHT
    let mutable status = check 0L (succeeded width) 18L
    status <- check status (succeeded height) 18L
    status <- check status (ptrRead32 (page + ValueOut) = 320) 19L
    check status (ptrRead32 (page + ValueOut + 4L) = 240) 19L

/// Creates the context and surface on an initialized display, renders, then destroys both.
let renderDisplay (page: int64) (display: int64) (complete: int64) : int64 =
    let mutable context = 0L
    let mutable surface = 0L
    let mutable current = false
    writeAttribs page
    let mutable status = check 0L (succeeded (eglBindAPI 0x30A0L)) 12L // EGL_OPENGL_ES_API
    if status = 0L then
        let chosen = eglChooseConfig display (page + ConfigAttribs) (page + ConfigOut) 1L (page + CountOut)
        status <- check status (succeeded chosen) 13L
        status <- check status (ptrRead32 (page + CountOut) >= 1) 14L
    if status = 0L then
        context <- eglCreateContext display (ptrRead64 (page + ConfigOut)) 0L (page + ContextAttribs)
        status <- check status (context <> 0L) 15L
    if status = 0L then
        surface <- createSurface page display (ptrRead64 (page + ConfigOut))
        status <- check status (surface <> 0L) 16L
    if status = 0L then
        current <- succeeded (eglMakeCurrent display surface surface context)
        status <- check status current 17L
    if status = 0L then
        status <- checkSurfaceSize page display surface
    if status = 0L then
        status <- check status (eglClean ()) 20L
    if status = 0L then
        status <- renderCurrent page display surface complete
    if current then
        status <- check status (succeeded (eglMakeCurrent display 0L 0L 0L)) 71L
    if surface <> 0L then
        status <- check status (succeeded (eglDestroySurface display surface)) 72L
    if context <> 0L then
        status <- check status (succeeded (eglDestroyContext display context)) 73L
    status

/// Runs the whole demo in caller-owned scratch and leaves the readback in place.
let execute (page: int64) (complete: int64) : int64 =
    fill page StateBytes 0L
    let display = eglGetDisplay 0L // EGL_DEFAULT_DISPLAY
    if display = 0L then
        10L
    elif not (succeeded (eglInitialize display (page + VersionOut) (page + VersionOut + 4L))) then
        11L
    else
        let mutable status = renderDisplay page display complete
        status <- check status (succeeded (eglTerminate display)) 74L
        check status (eglClean ()) 75L

// ---- Entry points ----

#if GLES_ORACLE
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_gles_oracle")>]
let oracle (page: int64) (bytes: int64) (complete: int64) : int64 =
    if page <= 0L || bytes < ScratchBytes then 1L else execute page complete
#else
let runInScratch () : int64 =
    let page = palAllocPages 0L ScratchPages 2L // RBT_PROT_READWRITE
    if page <= 0L then
        1L
    else
        let status = execute page 1L
        check status (int (palFreePages page ScratchPages) = 0) 76L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_demo_main")>]
let run () : int64 =
    let status = runInScratch ()
    let text = inputs () + (if status = 0L then InPassText else InFailText)
    let _written = palWriteLog 2L text 15L // RBT_PAL_LOG_CAP_DEFAULT; best effort, as in C
    status
#endif
