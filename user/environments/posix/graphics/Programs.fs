module PosixPrograms

open EnvironmentRuntime

// GLES2 shader and program objects. Limits: 256 live shaders and 256 live programs per
// context, 65536 source bytes or segments, 255-byte names, 64 bound names per program.

let private invalidEnum (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0500
let private invalidValue (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0501
let private invalidOperation (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0502
let private outOfMemory (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0505

let private context () : PosixGlesState.State option =
    match PosixEgl.current () with
    | None -> None
    | Some binding -> Some binding.State

// ---- Object table ----

let private shaderSlot (state: PosixGlesState.State) (id: int) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < state.Shaders.Length do
        match state.Shaders.[i] with
        | Some shader ->
            if shader.ShaderId = id then found <- i
        | None -> ()
        i <- i + 1
    found

let private programSlot (state: PosixGlesState.State) (id: int) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < state.Programs.Length do
        match state.Programs.[i] with
        | Some program ->
            if program.ProgramId = id then found <- i
        | None -> ()
        i <- i + 1
    found

// An id of the other object type is INVALID_OPERATION; an unknown id is INVALID_VALUE.
let private requireShader (state: PosixGlesState.State) (id: int) : PosixGlesState.Shader option =
    let slot : int = shaderSlot state id
    if slot >= 0 then
        state.Shaders.[slot]
    else
        if programSlot state id >= 0 then invalidOperation state else invalidValue state
        None

let requireProgram(state: PosixGlesState.State) (id: int) : PosixGlesState.Program option =
    let slot : int = programSlot state id
    if slot >= 0 then
        state.Programs.[slot]
    else
        if shaderSlot state id >= 0 then invalidOperation state else invalidValue state
        None

let private takeId (state: PosixGlesState.State) : int =
    let id : int = state.NextId
    state.NextId <- id + 1
    id

let private idsExhausted (state: PosixGlesState.State) : bool = state.NextId = 0x7fffffff

let private freeShaderIfUnused (state: PosixGlesState.State) (shader: PosixGlesState.Shader) : unit =
    if shader.ShaderDeleted && shader.Attachments = 0 then
        let slot : int = shaderSlot state shader.ShaderId
        if slot >= 0 then state.Shaders.[slot] <- None

let private detach (state: PosixGlesState.State) (attached: PosixGlesState.Shader option) : unit =
    match attached with
    | None -> ()
    | Some shader ->
        shader.Attachments <- shader.Attachments - 1
        freeShaderIfUnused state shader

let private isCurrent (state: PosixGlesState.State) (program: PosixGlesState.Program) : bool =
    match state.CurrentProgram with
    | None -> false
    | Some current -> current.ProgramId = program.ProgramId

// The code glUseProgram and attribute queries may use; None after a failed relink.
let private usableCode (program: PosixGlesState.Program) : PosixGlesState.Executable option =
    if program.LinkSucceeded then program.Linked else None

// Called after a delete, a failed link or an unbind. A program that is not current keeps its
// native code only while it is live and its last link succeeded.
let private settleProgram (state: PosixGlesState.State) (program: PosixGlesState.Program) : unit =
    if not (isCurrent state program) then
        if program.ProgramDeleted then
            let slot : int = programSlot state program.ProgramId
            if slot >= 0 then
                state.Programs.[slot] <- None
                detach state program.VertexShader
                detach state program.FragmentShader
                program.VertexShader <- None
                program.FragmentShader <- None
        if program.ProgramDeleted || not program.LinkSucceeded then
            PosixGlesState.releaseLinked state program

// ---- Client memory ----

// Strings are measured, then copied into an exactly sized array. The caller must keep the memory
// unchanged until the call returns; the copy pass still checks every bound and fails on a change.

let private badPointer : int = -1
let private tooLong : int = -2

// True when the byte range passes the top of the address space.
let private wraps (address: int64) (size: int64) : bool =
    size > 0L && address < 0L && address + (size - 1L) >= 0L

// Measures one segment, or also copies it to output at used. A negative length means
// NUL-terminated. Returns the character count, badPointer, or tooLong when it exceeds room.
let private readSegment (address: int64) (length: int) (output: char[] option) (used: int) (room: int) : int =
    if address = 0L && length <> 0 then
        badPointer
    elif length > room then
        tooLong
    elif length > 0 && wraps address (int64 length) then
        badPointer
    else
        let measuring : bool =
            match output with
            | Some _ -> false
            | None -> true
        let mutable offset : int = if measuring && length > 0 then length else 0
        let mutable failure : int = 0
        let mutable ended : bool = (offset = length)
        while not ended do
            let cursor : int64 = address + int64 offset
            if cursor = 0L then
                failure <- badPointer
                ended <- true
            else
                let value : int = (ptrRead8 cursor) &&& 255
                if length < 0 && value = 0 then
                    ended <- true
                elif offset >= room then
                    failure <- tooLong
                    ended <- true
                else
                    match output with
                    | Some chars -> chars.[used + offset] <- char value
                    | None -> ()
                    offset <- offset + 1
                    if offset = length then ended <- true
        if failure < 0 then failure else offset

// None for a bad pointer or a name longer than 255 bytes.
let readName(address: int64) : string option =
    let length : int = readSegment address (-1) None 0 255
    if length < 0 then
        None
    else
        let chars : char[] = Array.zeroCreate length
        if readSegment address (-1) (Some chars) 0 length = length then Some (System.String(chars)) else None

let private reservedName (name: string) : bool =
    name.Length >= 3 && name.[0] = 'g' && name.[1] = 'l' && name.[2] = '_'

// Measures or copies all segments. Returns the total count or the first segment failure.
let private readSegments (count: int) (strings: int64) (lengths: int64) (output: char[] option) (limit: int) : int =
    let mutable used : int = 0
    let mutable failure : int = 0
    let mutable segment : int = 0
    while failure = 0 && segment < count do
        let address : int64 = ptrRead64 (strings + int64 segment * 8L)
        // A null length array or a negative length means NUL-terminated.
        let rawLength : int =
            if lengths = 0L then -1 else ptrRead32 (lengths + int64 segment * 4L)
        // ptrRead32 may zero-extend, so test the 32-bit sign directly.
        let length : int = if ((rawLength >>> 31) &&& 1) <> 0 then -1 else rawLength
        let result : int = readSegment address length output used (limit - used)
        if result < 0 then failure <- result else used <- used + result
        segment <- segment + 1
    if failure < 0 then failure else used

// Joins the segments. On bad input, records the GL error and returns None.
let private readSource (state: PosixGlesState.State) (count: int) (strings: int64) (lengths: int64) : string option =
    let limit : int = 65536
    if count < 0 || (count > 0 && strings = 0L) then
        invalidValue state
        None
    elif count > limit then
        outOfMemory state
        None
    elif wraps strings (int64 count * 8L) || wraps lengths (int64 count * 4L) then
        invalidValue state
        None
    else
        let total : int = readSegments count strings lengths None limit
        if total < 0 then
            if total = tooLong then outOfMemory state else invalidValue state
            None
        else
            let chars : char[] = Array.zeroCreate total
            if readSegments count strings lengths (Some chars) total = total then
                Some (System.String(chars))
            else
                invalidValue state
                None

let private writeLog (state: PosixGlesState.State) (text: string) (size: int) (lengthOut: int64) (output: int64) : unit =
    if size < 0 || (size > 0 && output = 0L) then
        invalidValue state
    else
        let mutable length : int = 0
        if size > 0 then
            while length < text.Length && length < size - 1 do
                ptrWrite8 (output + int64 length) (int text.[length])
                length <- length + 1
            ptrWrite8 (output + int64 length) 0
        if lengthOut <> 0L then ptrWrite32 lengthOut length

// GL reports string lengths with the NUL, or 0 when there is no string.
let private storedLength (text: string) : int =
    if text.Length = 0 then 0 else text.Length + 1

let private flag (value: bool) : int = if value then 1 else 0

// ---- Shaders ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glCreateShader")>]
let glCreateShader (kind: int) : int =
    match context () with
    | None -> 0
    | Some state ->
        if kind <> 0x8B31 && kind <> 0x8B30 then
            invalidEnum state
            0
        else
            let mutable slot : int = 0
            let mutable searching : bool = true
            while searching && slot < state.Shaders.Length do
                match state.Shaders.[slot] with
                | None -> searching <- false
                | Some _ -> slot <- slot + 1
            if searching || idsExhausted state then
                outOfMemory state
                0
            else
                let shader : PosixGlesState.Shader =
                    { ShaderId = takeId state
                      IsVertex = (kind = 0x8B31)
                      Source = ""
                      Compiled = None
                      ShaderLog = ""
                      ShaderDeleted = false
                      Attachments = 0 }
                state.Shaders.[slot] <- Some shader
                shader.ShaderId

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDeleteShader")>]
let glDeleteShader (id: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        if id <> 0 then
            match requireShader state id with
            | None -> ()
            | Some shader ->
                shader.ShaderDeleted <- true
                freeShaderIfUnused state shader

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glShaderSource")>]
let glShaderSource (id: int) (count: int) (strings: int64) (lengths: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireShader state id with
        | None -> ()
        | Some shader ->
            match readSource state count strings lengths with
            | None -> ()
            | Some source -> shader.Source <- source

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glCompileShader")>]
let glCompileShader (id: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireShader state id with
        | None -> ()
        | Some shader ->
            let source : string = shader.Source
            let mutable hasNul : bool = false
            let mutable i : int = 0
            while i < source.Length do
                if int source.[i] = 0 then hasNul <- true
                i <- i + 1
            shader.Compiled <- None
            if source.Length = 0 then
                shader.ShaderLog <- "error: shader has no source"
            elif hasNul then
                shader.ShaderLog <- "error: shader source contains a NUL character"
            else
                match PosixShaders.compile shader.IsVertex source with
                | Some code ->
                    shader.Compiled <- Some code
                    shader.ShaderLog <- ""
                | None ->
                    shader.ShaderLog <-
                        (if shader.IsVertex then "error: invalid or unsupported vertex shader"
                         else "error: invalid or unsupported fragment shader")

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetShaderiv")>]
let glGetShaderiv (id: int) (name: int) (output: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireShader state id with
        | None -> ()
        | Some shader ->
            let compiled : bool =
                match shader.Compiled with
                | Some _ -> true
                | None -> false
            let value : int =
                if name = 0x8B4F then (if shader.IsVertex then 0x8B31 else 0x8B30) // SHADER_TYPE
                elif name = 0x8B80 then flag shader.ShaderDeleted // DELETE_STATUS
                elif name = 0x8B81 then flag compiled // COMPILE_STATUS
                elif name = 0x8B84 then storedLength shader.ShaderLog // INFO_LOG_LENGTH
                elif name = 0x8B88 then storedLength shader.Source // SHADER_SOURCE_LENGTH
                else -1
            if value < 0 then invalidEnum state
            elif output = 0L then invalidValue state
            else ptrWrite32 output value

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetShaderInfoLog")>]
let glGetShaderInfoLog (id: int) (size: int) (lengthOut: int64) (output: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireShader state id with
        | None -> ()
        | Some shader -> writeLog state shader.ShaderLog size lengthOut output

// ---- Programs ----

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glCreateProgram")>]
let glCreateProgram () : int =
    match context () with
    | None -> 0
    | Some state ->
        let mutable slot : int = 0
        let mutable searching : bool = true
        while searching && slot < state.Programs.Length do
            match state.Programs.[slot] with
            | None -> searching <- false
            | Some _ -> slot <- slot + 1
        if searching || idsExhausted state then
            outOfMemory state
            0
        else
            let names : string[] = Array.zeroCreate 64
            let slots : int[] = Array.zeroCreate 64
            let program : PosixGlesState.Program =
                { ProgramId = takeId state
                  VertexShader = None
                  FragmentShader = None
                  BoundNames = names
                  BoundSlots = slots
                  BoundCount = 0
                  Linked = None
                  LinkSucceeded = false
                  PositionName = ""
                  ColorName = ""
                  ProgramLog = ""
                  ProgramDeleted = false }
            state.Programs.[slot] <- Some program
            program.ProgramId

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDeleteProgram")>]
let glDeleteProgram (id: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        if id <> 0 then
            match requireProgram state id with
            | None -> ()
            | Some program ->
                program.ProgramDeleted <- true
                settleProgram state program

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glAttachShader")>]
let glAttachShader (programId: int) (shaderId: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireProgram state programId with
        | None -> ()
        | Some program ->
            match requireShader state shaderId with
            | None -> ()
            | Some shader ->
                let existing : PosixGlesState.Shader option =
                    if shader.IsVertex then program.VertexShader else program.FragmentShader
                match existing with
                | Some _ -> invalidOperation state // GLES2 allows one shader per stage
                | None ->
                    if shader.IsVertex then program.VertexShader <- Some shader
                    else program.FragmentShader <- Some shader
                    shader.Attachments <- shader.Attachments + 1

let private boundIndex (program: PosixGlesState.Program) (name: string) : int =
    let mutable found : int = -1
    let mutable i : int = 0
    while found < 0 && i < program.BoundCount do
        if program.BoundNames.[i] = name then found <- i
        i <- i + 1
    found

let private boundSlot (program: PosixGlesState.Program) (name: string) : int =
    let index : int = boundIndex program name
    if index < 0 then -1 else program.BoundSlots.[index]

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBindAttribLocation")>]
let glBindAttribLocation (id: int) (slot: int) (nameAddress: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireProgram state id with
        | None -> ()
        | Some program ->
            if slot < 0 || slot >= 8 then
                invalidValue state
            else
                match readName nameAddress with
                | None -> invalidValue state
                | Some name ->
                    let index : int = boundIndex program name
                    if reservedName name then
                        invalidOperation state
                    elif index >= 0 then
                        program.BoundSlots.[index] <- slot
                    elif program.BoundCount >= program.BoundNames.Length then
                        outOfMemory state
                    else
                        program.BoundNames.[program.BoundCount] <- name
                        program.BoundSlots.[program.BoundCount] <- slot
                        program.BoundCount <- program.BoundCount + 1

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetAttribLocation")>]
let glGetAttribLocation (id: int) (nameAddress: int64) : int =
    match context () with
    | None -> -1
    | Some state ->
        match requireProgram state id with
        | None -> -1
        | Some program ->
            match usableCode program with
            | None ->
                invalidOperation state
                -1
            | Some executable ->
                match readName nameAddress with
                | None ->
                    invalidValue state
                    -1
                | Some name ->
                    if name.Length = 0 then -1
                    elif name = program.PositionName then executable.Position
                    elif name = program.ColorName then executable.Color
                    else -1

let private compiledCode (attached: PosixGlesState.Shader option) : PosixShaders.Code option =
    match attached with
    | None -> None
    | Some shader -> shader.Compiled

// Replaces the program's linked code, or leaves it alone and returns the reason it cannot link.
let private linkCode (state: PosixGlesState.State) (program: PosixGlesState.Program) (vertex: PosixShaders.Code) (fragment: PosixShaders.Code) : string =
    // The second used attribute is active whether or not it feeds a varying.
    let usesColor : bool = vertex.Color.Length > 0
    let readsVarying : bool = fragment.Varying.Length > 0
    if vertex.Position.Length = 0 then
        "error: vertex shader has no position attribute"
    elif readsVarying && not (vertex.Varying = fragment.Varying) then
        "error: fragment varying is not written by the vertex shader"
    elif readsVarying && vertex.VaryingSize <> fragment.VaryingSize then
        "error: varying has different types in the vertex and fragment shaders"
    else
        let mutable position : int = boundSlot program vertex.Position
        let mutable color : int = if usesColor then boundSlot program vertex.Color else -1
        if position >= 0 && position = color then
            "error: active attributes are bound to the same location"
        else
            if position < 0 then position <- (if color = 0 then 1 else 0)
            if usesColor && color < 0 then color <- (if position = 0 then 1 else 0)
            match PosixShaders.linkUniforms vertex fragment with
            | None -> "error: uniform declarations conflict between the vertex and fragment shaders"
            | Some uniforms ->
                match EnvGraphics.programResources vertex.Kernel fragment.Kernel uniforms.Vertex.Length uniforms.Fragment.Length (uniforms.TextureUnit >= 0) with
                | None -> "error: the graphics environment could not create the program"
                | Some native ->
                    let executable : PosixGlesState.Executable =
                        { Position = position; Color = color; Uniforms = uniforms; Native = native }
                    PosixGlesState.releaseLinked state program
                    program.Linked <- Some executable
                    program.LinkSucceeded <- true
                    program.PositionName <- vertex.Position
                    program.ColorName <- vertex.Color
                    ""

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glLinkProgram")>]
let glLinkProgram (id: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireProgram state id with
        | None -> ()
        | Some program ->
            program.LinkSucceeded <- false
            program.PositionName <- ""
            program.ColorName <- ""
            program.ProgramLog <-
                (match compiledCode program.VertexShader with
                 | None -> "error: no compiled vertex shader is attached"
                 | Some vertex ->
                     match compiledCode program.FragmentShader with
                     | None -> "error: no compiled fragment shader is attached"
                     | Some fragment -> linkCode state program vertex fragment)
            // After a failure, only the current program keeps its previous code.
            settleProgram state program

// Active uniforms of the last link; none when it failed.
let private uniformCount (program: PosixGlesState.Program) : int =
    match usableCode program with
    | None -> 0
    | Some executable -> executable.Uniforms.Entries.Length

// Longest active uniform name with its NUL, or 0 when there are no active uniforms.
let private uniformMaxLength (program: PosixGlesState.Program) : int =
    match usableCode program with
    | None -> 0
    | Some executable ->
        let entries : PosixShaders.UniformEntry[] = executable.Uniforms.Entries
        let mutable longest : int = 0
        let mutable i : int = 0
        while i < entries.Length do
            let length : int = storedLength entries.[i].Name
            if length > longest then longest <- length
            i <- i + 1
        longest

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetProgramiv")>]
let glGetProgramiv (id: int) (name: int) (output: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireProgram state id with
        | None -> ()
        | Some program ->
            let vertexCount : int =
                match program.VertexShader with
                | Some _ -> 1
                | None -> 0
            let fragmentCount : int =
                match program.FragmentShader with
                | Some _ -> 1
                | None -> 0
            let positionLength : int = storedLength program.PositionName
            let colorLength : int = storedLength program.ColorName
            let value : int =
                if name = 0x8B80 then flag program.ProgramDeleted // DELETE_STATUS
                elif name = 0x8B82 then flag program.LinkSucceeded // LINK_STATUS
                elif name = 0x8B83 then 0 // VALIDATE_STATUS: glValidateProgram is not provided
                elif name = 0x8B84 then storedLength program.ProgramLog // INFO_LOG_LENGTH
                elif name = 0x8B85 then vertexCount + fragmentCount // ATTACHED_SHADERS
                elif name = 0x8B86 then uniformCount program // ACTIVE_UNIFORMS
                elif name = 0x8B87 then uniformMaxLength program // ACTIVE_UNIFORM_MAX_LENGTH
                elif name = 0x8B89 then flag (positionLength > 0) + flag (colorLength > 0) // ACTIVE_ATTRIBUTES
                elif name = 0x8B8A then // ACTIVE_ATTRIBUTE_MAX_LENGTH
                    (if positionLength > colorLength then positionLength else colorLength)
                else -1
            if value < 0 then invalidEnum state
            elif output = 0L then invalidValue state
            else ptrWrite32 output value

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetProgramInfoLog")>]
let glGetProgramInfoLog (id: int) (size: int) (lengthOut: int64) (output: int64) : unit =
    match context () with
    | None -> ()
    | Some state ->
        match requireProgram state id with
        | None -> ()
        | Some program -> writeLog state program.ProgramLog size lengthOut output

let private install (state: PosixGlesState.State) (next: PosixGlesState.Program option) : unit =
    let previous : PosixGlesState.Program option = state.CurrentProgram
    state.CurrentProgram <- next
    // Release what the previous program kept only because it was current.
    match previous with
    | None -> ()
    | Some program -> settleProgram state program

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glUseProgram")>]
let glUseProgram (id: int) : unit =
    match context () with
    | None -> ()
    | Some state ->
        if id = 0 then
            install state None
        else
            match requireProgram state id with
            | None -> ()
            | Some program ->
                match usableCode program with
                | None -> invalidOperation state
                | Some _ -> install state (Some program)
