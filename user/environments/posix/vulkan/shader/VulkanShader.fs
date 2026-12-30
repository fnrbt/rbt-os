/// Owned SPIR-V shader modules and entry point selection.
///
/// Caller pointers are borrowed for the duration of one call and never retained. The
/// caller vouches that they are readable, and owns device checks, handles and lifetime.
///
/// The checks here only make instruction walking and entry point selection safe. They
/// are not a decoder: Gpu.SpirVReader in the worker is the authoritative validator.
module VulkanShader

open EnvironmentRuntime

/// Code is a private snapshot that create has checked. It must never be written to.
type Shader = { Code: byte[] }

let private headerBytes : int = 20
let private maxBytes : int64 = 4096L
let private maxAddress : int64 = 0x7fffffffffffffffL
/// Matches the worker's admission range of 1..4096, not SPIR-V's universal 0x3fffff, so a
/// module the worker would refuse for its id bound fails at create. Keep the two in step.
let private maxBound : int64 = 4096L

let private opLine : int = 8
let private opExtInst : int = 12
let private opMemoryModel : int = 14
let private opEntryPoint : int = 15
let private opExecutionMode : int = 16
let private opCapability : int = 17
let private opFunction : int = 54
let private opFunctionParameter : int = 55
let private opFunctionEnd : int = 56
let private opLabel : int = 248
let private opNoLine : int = 317
let private opExecutionModeId : int = 331

// Module layout, in order. Functions alternate between the last three.
let private inDeclarations : int = 0
let private betweenFunctions : int = 1
let private inFunctionHeader : int = 2
let private inFunctionBody : int = 3

let private half (code: byte[]) (at: int) : int =
    (int code.[at]) ||| ((int code.[at + 1]) <<< 8)

/// Little-endian word, zero-extended so that comparisons are unsigned.
let private word (code: byte[]) (at: int) : int64 =
    (int64 (half code at)) ||| ((int64 (half code (at + 2))) <<< 16)

let private opcode (code: byte[]) (at: int) : int = half code at

let private instructionBytes (code: byte[]) (at: int) : int = (half code (at + 2)) * 4

let private isMode (op: int) : bool = op = opExecutionMode || op = opExecutionModeId

let private validId (code: byte[]) (at: int) : bool =
    let id : int64 = word code at
    id > 0L && id < word code 12

let private validHeader (code: byte[]) : bool =
    let version : int64 = word code 4
    let bound : int64 = word code 12
    word code 0 = 0x07230203L
    && (version &&& 0xffff00ffL) = 0x00010000L
    && ((version >>> 8) &&& 0xffL) <= 5L
    && bound > 0L && bound <= maxBound
    && word code 16 = 0L

/// Whether an in-range OpEntryPoint has a function id and a nonempty, zero-padded name.
let private validEntry (code: byte[]) (at: int) (size: int) : bool =
    if size < 16 || not (validId code (at + 8)) then false
    else
        let limit : int = at + size
        let mutable cursor : int = at + 12
        while cursor < limit && int code.[cursor] <> 0 do
            cursor <- cursor + 1
        if cursor = at + 12 || cursor = limit then false
        else
            // Step past the NUL. Instructions are word-aligned, so padding ends at the
            // next multiple of 4.
            cursor <- cursor + 1
            while (cursor &&& 3) <> 0 && int code.[cursor] = 0 do
                cursor <- cursor + 1
            (cursor &&& 3) = 0

/// Whether every entry point names a defined function. Requires checked instruction sizes.
let private entriesDefined (code: byte[]) : bool =
    let mutable defined : bool = true
    let mutable at : int = headerBytes
    while defined && at < code.Length do
        if opcode code at = opEntryPoint then
            let id : int64 = word code (at + 8)
            let mutable next : int = at
            defined <- false
            while not defined && next < code.Length do
                defined <- opcode code next = opFunction && word code (next + 8) = id
                next <- next + instructionBytes code next
        at <- at + instructionBytes code at
    defined

let private validModule (code: byte[]) : bool =
    let mutable ok : bool = validHeader code
    let mutable section : int = inDeclarations
    let mutable shader : bool = false
    let mutable memoryModel : bool = false
    let mutable graphics : bool = false
    let mutable modes : bool = false
    let mutable at : int = headerBytes
    while ok && at < code.Length do
        let op : int = opcode code at
        let size : int = instructionBytes code at
        if size = 0 || size > code.Length - at then
            ok <- false
        elif op = opCapability then
            ok <- section = inDeclarations && size = 8
            if ok && word code (at + 4) = 1L then shader <- true
        elif op = opMemoryModel then
            // Exactly one, Logical GLSL450.
            ok <- section = inDeclarations && not memoryModel && size = 12
                  && word code (at + 4) = 0L && word code (at + 8) = 1L
            memoryModel <- true
        elif op = opEntryPoint then
            // Entry points precede all execution modes; select relies on it.
            ok <- section = inDeclarations && not modes && validEntry code at size
            // Execution models 0 to 4 are vertex through fragment.
            if ok && word code (at + 4) <= 4L then graphics <- true
        elif isMode op then
            ok <- section = inDeclarations && size >= 12 && validId code (at + 4)
            modes <- true
        elif op = opFunction then
            ok <- section <= betweenFunctions && size = 20 && validId code (at + 8)
            section <- inFunctionHeader
        elif op = opLabel then
            ok <- section >= inFunctionHeader && size = 8 && validId code (at + 4)
            section <- inFunctionBody
        elif op = opFunctionEnd then
            // A function without a body is an import, which Vulkan does not allow.
            ok <- section = inFunctionBody && size = 4
            section <- betweenFunctions
        elif section = betweenFunctions then
            ok <- op = opLine || op = opNoLine || op = opExtInst
        elif section = inFunctionHeader then
            ok <- op = opLine || op = opNoLine || op = opFunctionParameter
        at <- at + size
    ok && section = betweenFunctions && shader && memoryModel && graphics && entriesDefined code

/// Snapshots `bytes` of caller SPIR-V once, then checks only the snapshot, so later caller
/// writes have no effect.
let create (code: int64) (bytes: int64) : Shader option =
    if bytes < int64 headerBytes || bytes > maxBytes || (bytes &&& 3L) <> 0L then None
    elif code <= 0L || (code &&& 3L) <> 0L || code > maxAddress - bytes then None
    else
        let length : int = int bytes
        let owned : byte[] = Array.zeroCreate length
        let mutable i : int = 0
        while i < length do
            owned.[i] <- byte ((ptrRead8 (code + int64 i)) &&& 255)
            i <- i + 1
        if validModule owned then Some { Code = owned } else None

/// Whether the checked entry point at `at` has exactly the caller's name. Reading stops at
/// the first difference or the shared NUL, so never past the caller's terminator.
let private sameName (code: byte[]) (at: int) (name: int64) : bool =
    let mutable i : int = 0
    let mutable same : bool = true
    let mutable comparing : bool = true
    while comparing do
        let expected : int = int code.[at + 12 + i]
        same <- ((ptrRead8 (name + int64 i)) &&& 255) = expected
        comparing <- same && expected <> 0
        i <- i + 1
    same

/// SPIR-V whose only entry point is the named one for a single VkShaderStageFlagBits, or
/// None if it is missing or ambiguous. A module with one entry point is returned as the
/// shared snapshot, so callers must treat the result as read-only.
let select (shader: Shader) (stage: int) (name: int64) : byte[] option =
    let model : int64 =
        if stage = 1 then 0L // Vertex
        elif stage = 16 then 4L // Fragment
        else -1L
    if model < 0L || name <= 0L || name > maxAddress - maxBytes then None
    else
        let code : byte[] = shader.Code
        let mutable entries : int = 0
        let mutable matches : int = 0
        let mutable selected : int = 0
        let mutable target : int64 = 0L
        let mutable kept : int = code.Length
        let mutable at : int = headerBytes
        // Every entry point is seen before the first execution mode.
        while at < code.Length do
            let op : int = opcode code at
            let size : int = instructionBytes code at
            if op = opEntryPoint then
                entries <- entries + 1
                if word code (at + 4) = model && sameName code at name then
                    matches <- matches + 1
                    selected <- at
                    target <- word code (at + 8)
                else
                    kept <- kept - size
            elif isMode op && word code (at + 4) <> target then
                kept <- kept - size
            at <- at + size
        if matches <> 1 then None
        elif entries = 1 then Some code
        else
            let result : byte[] = Array.zeroCreate kept
            let mutable output : int = 0
            let mutable next : int = 0
            // The header is copied like an instruction that is always kept.
            while next < code.Length do
                let size : int = if next = 0 then headerBytes else instructionBytes code next
                let op : int = if next = 0 then 0 else opcode code next
                let keep : bool =
                    if op = opEntryPoint then next = selected
                    elif isMode op then word code (next + 4) = target
                    else true
                if keep then
                    let mutable i : int = 0
                    while i < size do
                        result.[output + i] <- code.[next + i]
                        i <- i + 1
                    output <- output + size
                next <- next + size
            Some result
