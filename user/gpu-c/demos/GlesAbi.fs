/// EGL / GLES2 LP64 ABI for the F# demo: native memory, packed inputs and SDK imports.
///
/// Integer, enum, GLboolean and pointer arguments are passed as int64. Narrow C results
/// leave the upper register half undefined, so callers narrow them with `int`.
module GlesAbi

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

// ---- Native memory ----

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

// ---- Read-only packed inputs supplied by the build ----

[<CompilerIntrinsic("nativeData:rbt_gles_demo_inputs")>]
let inputs () : int64 = failwith "intrinsic"

[<Literal>]
let InVertexSource = 0L
[<Literal>]
let InFragmentSource = 256L
[<Literal>]
let InPosName = 512L
[<Literal>]
let InColName = 520L
[<Literal>]
let InMvpName = 528L
[<Literal>]
let InTintName = 536L
[<Literal>]
let InVertices = 544L // 6 * (vec4 position, vec4 color)
[<Literal>]
let InIndices = 736L // 6 * uint16
[<Literal>]
let InMvp = 752L // mat4
[<Literal>]
let InPalette = 816L // 2 * RGBA8
[<Literal>]
let InPassText = 824L
[<Literal>]
let InFailText = 840L

// ---- PAL ----

#if GLES_ORACLE
#else
[<CompilerIntrinsic("sysv:rbt_pal_alloc_pages")>]
let palAllocPages (hint: int64) (pages: int64) (prot: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_free_pages")>]
let palFreePages (address: int64) (pages: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_write_log")>]
let palWriteLog (cap: int64) (text: int64) (length: int64) : int64 = failwith "intrinsic"
#endif

// ---- EGL ----

[<CompilerIntrinsic("sysv-dynamic:eglGetError")>]
let eglGetError () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglGetDisplay")>]
let eglGetDisplay (nativeDisplay: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglInitialize")>]
let eglInitialize (display: int64) (major: int64) (minor: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglTerminate")>]
let eglTerminate (display: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglBindAPI")>]
let eglBindAPI (api: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglChooseConfig")>]
let eglChooseConfig (display: int64) (attribs: int64) (configs: int64) (size: int64) (count: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglCreateContext")>]
let eglCreateContext (display: int64) (config: int64) (share: int64) (attribs: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglDestroyContext")>]
let eglDestroyContext (display: int64) (context: int64) : int64 = failwith "intrinsic"

#if GLES_ORACLE
[<CompilerIntrinsic("sysv-dynamic:eglCreatePbufferSurface")>]
let eglCreatePbufferSurface (display: int64) (config: int64) (attribs: int64) : int64 = failwith "intrinsic"
#else
[<CompilerIntrinsic("sysv-dynamic:eglCreateWindowSurface")>]
let eglCreateWindowSurface (display: int64) (config: int64) (nativeWindow: int64) (attribs: int64) : int64 =
    failwith "intrinsic"
#endif

[<CompilerIntrinsic("sysv-dynamic:eglDestroySurface")>]
let eglDestroySurface (display: int64) (surface: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglQuerySurface")>]
let eglQuerySurface (display: int64) (surface: int64) (attribute: int64) (value: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglMakeCurrent")>]
let eglMakeCurrent (display: int64) (draw: int64) (read: int64) (context: int64) : int64 =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:eglSwapBuffers")>]
let eglSwapBuffers (display: int64) (surface: int64) : int64 = failwith "intrinsic"

// ---- GL state and framebuffer ----

[<CompilerIntrinsic("sysv-dynamic:glGetError")>]
let glGetError () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glViewport")>]
let glViewport (x: int64) (y: int64) (width: int64) (height: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glEnable")>]
let glEnable (cap: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDisable")>]
let glDisable (cap: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDepthFunc")>]
let glDepthFunc (func: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glCullFace")>]
let glCullFace (mode: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glFrontFace")>]
let glFrontFace (mode: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glClearColor")>]
let glClearColor (red: float32) (green: float32) (blue: float32) (alpha: float32) : unit =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glClearDepthf")>]
let glClearDepthf (depth: float32) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glClear")>]
let glClear (mask: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDrawElements")>]
let glDrawElements (mode: int64) (count: int64) (kind: int64) (indices: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glReadPixels")>]
let glReadPixels (x: int64) (y: int64) (width: int64) (height: int64)
                 (format: int64) (kind: int64) (pixels: int64) : unit = failwith "intrinsic"

// ---- GL shaders and programs ----

[<CompilerIntrinsic("sysv-dynamic:glCreateShader")>]
let glCreateShader (kind: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDeleteShader")>]
let glDeleteShader (shader: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glShaderSource")>]
let glShaderSource (shader: int64) (count: int64) (sources: int64) (lengths: int64) : unit =
    failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glCompileShader")>]
let glCompileShader (shader: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glGetShaderiv")>]
let glGetShaderiv (shader: int64) (name: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glCreateProgram")>]
let glCreateProgram () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDeleteProgram")>]
let glDeleteProgram (program: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glAttachShader")>]
let glAttachShader (program: int64) (shader: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glLinkProgram")>]
let glLinkProgram (program: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glGetProgramiv")>]
let glGetProgramiv (program: int64) (name: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glUseProgram")>]
let glUseProgram (program: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glGetUniformLocation")>]
let glGetUniformLocation (program: int64) (name: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glGetAttribLocation")>]
let glGetAttribLocation (program: int64) (name: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glUniform1i")>]
let glUniform1i (location: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glUniformMatrix4fv")>]
let glUniformMatrix4fv (location: int64) (count: int64) (transpose: int64) (value: int64) : unit =
    failwith "intrinsic"

// ---- GL buffers, vertex input and textures ----

[<CompilerIntrinsic("sysv-dynamic:glGenBuffers")>]
let glGenBuffers (count: int64) (buffers: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDeleteBuffers")>]
let glDeleteBuffers (count: int64) (buffers: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glBindBuffer")>]
let glBindBuffer (target: int64) (buffer: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glBufferData")>]
let glBufferData (target: int64) (size: int64) (data: int64) (usage: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glEnableVertexAttribArray")>]
let glEnableVertexAttribArray (index: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glVertexAttribPointer")>]
let glVertexAttribPointer (index: int64) (size: int64) (kind: int64)
                          (normalized: int64) (stride: int64) (pointer: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glGenTextures")>]
let glGenTextures (count: int64) (textures: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glDeleteTextures")>]
let glDeleteTextures (count: int64) (textures: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glBindTexture")>]
let glBindTexture (target: int64) (texture: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glTexImage2D")>]
let glTexImage2D (target: int64) (level: int64) (internalFormat: int64) (width: int64) (height: int64)
                 (border: int64) (format: int64) (kind: int64) (pixels: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("sysv-dynamic:glTexParameteri")>]
let glTexParameteri (target: int64) (name: int64) (value: int64) : unit = failwith "intrinsic"
