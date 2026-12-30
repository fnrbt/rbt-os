module PosixGlesState

// One GLES2 context: raster state, vertex/texture storage, and the shader/program objects it owns.

// Attribute slots, uniforms and the native program of one successful link. Position and Color
// are the vertex shader's first and second used attributes; Color is -1 when there is no second.
type Executable =
    { Position: int
      Color: int
      Uniforms: PosixShaders.Uniforms
      Native: EnvGraphics.Program }

type Shader =
    { ShaderId: int
      IsVertex: bool
      mutable Source: string
      mutable Compiled: PosixShaders.Code option
      mutable ShaderLog: string
      mutable ShaderDeleted: bool
      mutable Attachments: int }

type Program =
    { ProgramId: int
      mutable VertexShader: Shader option
      mutable FragmentShader: Shader option
      // glBindAttribLocation requests; they take effect at the next link.
      BoundNames: string[]
      BoundSlots: int[]
      mutable BoundCount: int
      // Sole owner of the last successful link's native program. After a failed relink it is
      // kept only while this program is current, and only for drawing.
      mutable Linked: Executable option
      // Status of the last link; false when it failed or never ran.
      mutable LinkSucceeded: bool
      mutable PositionName: string
      mutable ColorName: string
      mutable ProgramLog: string
      mutable ProgramDeleted: bool }

type State =
    { mutable Error: int
      mutable Clear: uint32
      mutable X: int
      mutable Y: int
      mutable Width: int
      mutable Height: int
      mutable DepthTest: bool
      mutable DepthFunc: int
      mutable ClearDepth: float32
      mutable CullEnabled: bool
      mutable CullFace: int
      mutable FrontFace: int
      mutable DepthMask: bool
      mutable BlendEnabled: bool
      mutable BlendSrc: int
      mutable BlendDst: int
      Storage: PosixGlesStorage.Store
      Framebuffers: PosixFbo.State
      // Draws use this program's Linked code. It stays in Programs while current, even if deleted.
      mutable CurrentProgram: Program option
      mutable WasBound: bool
      // Shaders and programs share one namespace; ids are never reused.
      mutable NextId: int
      Shaders: Shader option[]
      Programs: Program option[] }

let create () : State =
    let shaders : Shader option[] = Array.create 256 None
    let programs : Program option[] = Array.create 256 None
    let state : State =
        { Error = 0
          Clear = 0u
          X = 0
          Y = 0
          Width = 0
          Height = 0
          DepthTest = false
          DepthFunc = 0x0201 // GL_LESS
          ClearDepth = 1.0f
          CullEnabled = false
          CullFace = 0x0405 // GL_BACK
          FrontFace = 0x0901 // GL_CCW
          DepthMask = true
          BlendEnabled = false
          BlendSrc = 1 // GL_ONE
          BlendDst = 0 // GL_ZERO
          Storage = PosixGlesStorage.create ()
          Framebuffers = PosixFbo.create ()
          CurrentProgram = None
          WasBound = false
          NextId = 1
          Shaders = shaders
          Programs = programs }
    state

let firstBind (state: State) (width: int) (height: int) : unit =
    if not state.WasBound then
        state.WasBound <- true
        state.X <- 0
        state.Y <- 0
        state.Width <- width
        state.Height <- height

// GL keeps the first error until glGetError clears it.
let error (state: State) (code: int) : unit =
    if state.Error = 0 then state.Error <- code

// Releases the program's native code, if any. Ownership is dropped before the call, so it is
// never released twice; a refused release records GL_OUT_OF_MEMORY.
let releaseLinked (state: State) (program: Program) : unit =
    match program.Linked with
    | None -> ()
    | Some executable ->
        program.Linked <- None
        if not (EnvGraphics.destroyProgram executable.Native) then error state 0x0505

let dispose (state: State) : unit =
    state.CurrentProgram <- None
    PosixFbo.dispose state.Framebuffers
    PosixGlesStorage.dispose state.Storage
    let mutable i : int = 0
    while i < state.Shaders.Length do
        state.Shaders.[i] <- None
        i <- i + 1
    i <- 0
    while i < state.Programs.Length do
        match state.Programs.[i] with
        | None -> ()
        | Some program ->
            state.Programs.[i] <- None
            releaseLinked state program
        i <- i + 1
