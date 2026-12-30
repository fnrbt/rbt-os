module PosixUniforms

open EnvironmentRuntime

// GLES2 uniforms: mat4, vec4 and sampler2D, without arrays. A location is an index into the linked
// program's Entries. Values are kept as raw float32 words, once per stage that uses them.

let private invalidValue (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0501
let private invalidOperation (state: PosixGlesState.State) : unit = PosixGlesState.error state 0x0502

let private floatVec4 : int = 0x8B52
let private floatMat4 : int = 0x8B5C
let private sampler2D : int = 0x8B5E

// The code setters write to. After a failed relink the current program still has its old code.
let private currentCode (state: PosixGlesState.State) : PosixGlesState.Executable option =
    match state.CurrentProgram with
    | None -> None
    | Some program -> program.Linked

// True when there is a value to store. Location -1 and count 0 are silent no-ops.
let private accepts (state: PosixGlesState.State) (uniforms: PosixShaders.Uniforms) (location: int) (kind: int) (count: int) : bool =
    if count < 0 then
        invalidValue state
        false
    elif location = -1 then
        false
    elif location < 0 || location >= uniforms.Entries.Length then
        invalidOperation state
        false
    else
        let entry : PosixShaders.UniformEntry = uniforms.Entries.[location]
        if entry.Kind <> kind || count > 1 then
            invalidOperation state
            false
        else
            count = 1

let private store (uniforms: PosixShaders.Uniforms) (location: int) (index: int) (word: int) : unit =
    let entry : PosixShaders.UniformEntry = uniforms.Entries.[location]
    if entry.VertexOffset >= 0 then uniforms.Vertex.[entry.VertexOffset + index] <- word
    if entry.FragmentOffset >= 0 then uniforms.Fragment.[entry.FragmentOffset + index] <- word

// True for null, or when the byte range passes the top of the address space.
let private badRange (address: int64) (size: int64) : bool =
    address = 0L || (address < 0L && address + (size - 1L) >= 0L)

let private storeArray (state: PosixGlesState.State) (location: int) (kind: int) (words: int) (count: int) (address: int64) : unit =
    match currentCode state with
    | None -> invalidOperation state
    | Some executable ->
        let uniforms : PosixShaders.Uniforms = executable.Uniforms
        if accepts state uniforms location kind count then
            if badRange address (int64 words * 4L) then
                invalidValue state
            else
                let mutable i : int = 0
                while i < words do
                    store uniforms location i (ptrRead32 (address + int64 i * 4L))
                    i <- i + 1

// Float32 bits, recovered exactly from the widened double: rbtc has no SingleToInt32Bits.
let private floatBits (value: float32) : int =
    let wide : int64 = System.BitConverter.DoubleToInt64Bits (float value)
    let sign : int64 = (wide >>> 32) &&& 0x80000000L
    let exponent : int = int ((wide >>> 52) &&& 0x7FFL)
    let fraction : int64 = wide &&& 0xFFFFFFFFFFFFFL
    let magnitude : int64 =
        if exponent = 0x7FF then 0x7F800000L ||| (fraction >>> 29) // infinity or NaN
        elif exponent >= 897 then (int64 (exponent - 896) <<< 23) ||| (fraction >>> 29)
        elif exponent >= 874 then (fraction ||| 0x10000000000000L) >>> (926 - exponent) // subnormal
        else 0L
    int (sign ||| magnitude)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGetUniformLocation")>]
let glGetUniformLocation (program: int) (nameAddress: int64) : int =
    match PosixEgl.current () with
    | None -> -1
    | Some binding ->
        let state : PosixGlesState.State = binding.State
        match PosixPrograms.requireProgram state program with
        | None -> -1
        | Some found ->
            let code : PosixGlesState.Executable option =
                if found.LinkSucceeded then found.Linked else None
            match code with
            | None ->
                invalidOperation state
                -1
            | Some executable ->
                match PosixPrograms.readName nameAddress with
                | None ->
                    invalidValue state
                    -1
                | Some name ->
                    let entries : PosixShaders.UniformEntry[] = executable.Uniforms.Entries
                    let mutable location : int = -1
                    let mutable i : int = 0
                    while location < 0 && i < entries.Length do
                        let entry : PosixShaders.UniformEntry = entries.[i]
                        if entry.Name = name then location <- i
                        i <- i + 1
                    location

// Only samplers take an integer, and only texture unit 0 exists.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glUniform1i")>]
let glUniform1i (location: int) (value: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state : PosixGlesState.State = binding.State
        match currentCode state with
        | None -> invalidOperation state
        | Some executable ->
            let uniforms : PosixShaders.Uniforms = executable.Uniforms
            if accepts state uniforms location sampler2D 1 then
                if value <> 0 then invalidValue state else uniforms.TextureUnit <- value

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glUniform4f")>]
let glUniform4f (location: int) (x: float32) (y: float32) (z: float32) (w: float32) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state : PosixGlesState.State = binding.State
        match currentCode state with
        | None -> invalidOperation state
        | Some executable ->
            let uniforms : PosixShaders.Uniforms = executable.Uniforms
            if accepts state uniforms location floatVec4 1 then
                store uniforms location 0 (floatBits x)
                store uniforms location 1 (floatBits y)
                store uniforms location 2 (floatBits z)
                store uniforms location 3 (floatBits w)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glUniform4fv")>]
let glUniform4fv (location: int) (count: int) (address: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> storeArray binding.State location floatVec4 4 count address

// The words stay in the caller's column-major order; GLES2 has no transpose.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glUniformMatrix4fv")>]
let glUniformMatrix4fv (location: int) (count: int) (transpose: byte) (address: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        let state : PosixGlesState.State = binding.State
        match state.CurrentProgram with
        | None -> invalidOperation state
        | Some _ ->
            if ((int transpose) &&& 255) <> 0 then invalidValue state
            else storeArray state location floatMat4 16 count address
