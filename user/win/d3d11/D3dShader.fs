/// Shader objects and input layouts. The DXBC container is only inspected for
/// its stage and input signature; the provider translates the code.
module D3dShader

open D3dMemory
open D3dObjects

/// The container's size, or zero if its header or chunk table is malformed.
let private containerBytes (code: int64) (length: int64) : int64 =
    if code = 0L || length < 32L || read32 code <> 0x43425844 then 0L // "DXBC"
    else
        let size = readU32 (code + 24L)
        let chunks = readU32 (code + 28L)
        if size < 32L || size > length || size > MaxDataBytes || chunks > (size - 32L) / 4L then 0L
        else size

/// The payload of the first chunk with either tag, or zero. The payload lies
/// inside the container; its length is the word before it.
let private findChunk (code: int64) (size: int64) (first: int) (second: int) : int64 =
    let count = readU32 (code + 28L)
    let mutable result = 0L
    let mutable i = 0L
    while result = 0L && i < count do
        let at = readU32 (code + 32L + 4L * i)
        if at <= size - 8L then
            let tag = read32 (code + at)
            if (tag = first || tag = second) && readU32 (code + at + 4L) <= size - 8L - at then
                result <- code + at + 8L
        i <- i + 1L
    result

/// 0 = pixel, 1 = vertex, as in the version token; -1 if there is no program.
let private stage (code: int64) (size: int64) : int =
    let program = findChunk code size 0x52444853 0x58454853 // "SHDR", "SHEX"
    if program = 0L || readU32 (program - 4L) < 8L then -1
    else int (readU32 program >>> 16)

// ISGN records are { name offset, semantic index, system value, type, register,
// masks }; ISG1 records add a stream before and a precision after them.
let private isExtended (signature: int64) : bool = read32 (signature - 8L) = 0x31475349
let private recordBytes (signature: int64) : int64 = if isExtended signature then 32L else 24L
let private record (signature: int64) (index: int64) : int64 =
    signature + 8L + index * recordBytes signature + (if isExtended signature then 4L else 0L)

let private inputSignature (code: int64) (size: int64) : int64 =
    let signature = findChunk code size 0x4e475349 0x31475349 // "ISGN", "ISG1"
    if signature = 0L then 0L
    else
        let length = readU32 (signature - 4L)
        // Both factors are small enough (32 bits times 32) not to overflow.
        if length < 8L || readU32 signature * recordBytes signature > length - 8L then 0L
        else signature

/// Inputs fetched from vertex buffers, as opposed to generated system values.
let private countInputs (signature: int64) : int =
    let mutable count = 0
    let mutable i = 0L
    while i < readU32 signature do
        if read32 (record signature i + 8L) = 0 then count <- count + 1
        i <- i + 1L
    count

let createShader (s: int64) (kind: int) (code: int64) (length: int64) (linkage: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    let size = containerBytes code length
    let signature = if size = 0L then 0L else inputSignature code size
    // Class linkage objects cannot be created here, so none can be valid.
    if size = 0L || signature = 0L || linkage <> 0L
       || stage code size <> (if kind = KVertexShader then 1 else 0) then InvalidArgument
    elif out = 0L then False
    else
        let o = create s kind
        let data = if o = 0L then 0L else allocate s size
        if data = 0L then
            if o <> 0L then write32 (o + OKind) 0
            OutOfMemory
        else
            copy data code size
            write64 (o + OData) data
            write32 (o + OSize) (int size)
            write32 (o + OFlags) (countInputs signature)
            giveObject s o out
            Ok

// --- input layouts ----------------------------------------------------------

/// Rbt.Gpu.Device.VertexFormat's wire tag, or -1.
let vertexFormat (format: int) : int =
    match format with
    | 2 -> 3   // R32G32B32A32_FLOAT
    | 3 -> 11  // R32G32B32A32_UINT
    | 4 -> 7   // R32G32B32A32_SINT
    | 6 -> 2   // R32G32B32_FLOAT
    | 7 -> 10  // R32G32B32_UINT
    | 8 -> 6   // R32G32B32_SINT
    | 16 -> 1  // R32G32_FLOAT
    | 17 -> 9  // R32G32_UINT
    | 18 -> 5  // R32G32_SINT
    | 28 -> 12 // R8G8B8A8_UNORM
    | 41 -> 0  // R32_FLOAT
    | 42 -> 8  // R32_UINT
    | 43 -> 4  // R32_SINT
    | _ -> -1

let private formatBytes (tag: int) : int =
    if tag = 12 then 4 else 4 * (tag % 4 + 1)

let private upper (c: int) : int = if c >= 97 && c <= 122 then c - 32 else c

/// Compare a name inside a signature, which must end before `limit`, with an
/// application string. Semantics ignore case.
let private sameName (name: int64) (limit: int64) (other: int64) : bool =
    let mutable i = 0L
    let mutable result = 0
    while result = 0 do
        if name + i >= limit then result <- -1
        else
            let c = read8 (name + i)
            if upper c <> upper (read8 (other + i)) then result <- -1
            elif c = 0 then result <- 1
            else i <- i + 1L
    result = 1

/// Translate one D3D11_INPUT_ELEMENT_DESC. Earlier elements are already done.
let private readElement (elements: int64) (index: int) (desc: int64) : int =
    let e = elements + int64 index * ElementBytes
    let format = vertexFormat (read32 (desc + 12L))
    let slot = read32 (desc + 16L)
    let step = read32 (desc + 24L)
    let rate = read32 (desc + 28L)
    let mutable offset = readU32 (desc + 20L)
    let append = offset = 0xffffffffL // D3D11_APPEND_ALIGNED_ELEMENT
    if append then offset <- 0L
    let mutable consistent = true
    for i in 0 .. index - 1 do
        let other = elements + int64 i * ElementBytes
        if read32 (other + 4L) = slot then
            if append then offset <- readU32 (other + 8L) + readU32 (other + 20L)
            if read32 (other + 16L) <> step then consistent <- false
    if read64 desc = 0L || slot < 0 || slot > 31 || step < 0 || step > 1 || (step = 0 && rate <> 0)
       || offset > 65535L || offset % 4L <> 0L || not consistent then InvalidArgument
    // The wire protocol has these formats, and no instance step rate but one.
    elif format < 0 || (step = 1 && rate <> 1) then NotImplemented
    else
        write32 e (-1)
        write32 (e + 4L) slot
        write32 (e + 8L) (int offset)
        write32 (e + 12L) format
        write32 (e + 16L) step
        write32 (e + 20L) (formatBytes format)
        Ok

/// Give the elements the registers of the shader inputs they feed. Every input
/// needs an element; elements the shader does not read keep location -1.
let private assignLocations (elements: int64) (descs: int64) (count: int) (signature: int64) : int =
    let limit = signature + readU32 (signature - 4L)
    let mutable result = Ok
    let mutable i = 0L
    while result = Ok && i < readU32 signature do
        let input = record signature i
        if read32 (input + 8L) = 0 then
            let name = signature + readU32 input
            let mutable found = -1
            let mutable j = 0
            while found < 0 && j < count do
                let desc = descs + 32L * int64 j
                if read32 (desc + 8L) = read32 (input + 4L) && sameName name limit (read64 desc) then found <- j
                j <- j + 1
            if found < 0 || readU32 (input + 16L) > 31L then result <- InvalidArgument
            // The second mask byte lists the components the shader reads.
            elif (read32 (input + 20L) >>> 8) &&& 15 <> 0 then
                write32 (elements + int64 found * ElementBytes) (read32 (input + 16L))
        i <- i + 1L
    result

/// Bytes the layout reads from each vertex of an input slot, or -1 if none.
let slotExtent (layout: int64) (slot: int) : int64 =
    let mutable result = -1L
    if layout <> 0L then
        for i in 0 .. read32 (layout + OSize) - 1 do
            let e = read64 (layout + OData) + int64 i * ElementBytes
            if read32 e >= 0 && read32 (e + 4L) = slot then
                let finish = readU32 (e + 8L) + readU32 (e + 20L)
                if finish > result then result <- finish
    result

let slotCount (layout: int64) : int =
    let mutable count = 0
    for slot in 0 .. 31 do
        if slotExtent layout slot >= 0L then count <- count + 1
    count

let createLayout (s: int64) (descs: int64) (count: int64) (code: int64) (length: int64) (out: int64) : int =
    if out <> 0L then write64 out 0L
    let size = containerBytes code length
    let signature = if size = 0L then 0L else inputSignature code size
    if signature = 0L || count > 32L || (count > 0L && descs = 0L) then InvalidArgument
    else
        let n = int count
        let o = create s KLayout
        let elements = if o = 0L then 0L else allocate s (count * ElementBytes)
        let mutable result = if elements = 0L then OutOfMemory else Ok
        let mutable i = 0
        while result = Ok && i < n do
            result <- readElement elements i (descs + 32L * int64 i)
            i <- i + 1
        if result = Ok then result <- assignLocations elements descs n signature
        if result = Ok then
            write64 (o + OData) elements
            write32 (o + OSize) n
            // The provider accepts sixteen vertex buffers.
            if slotCount o > 16 then result <- NotImplemented
            elif out = 0L then result <- False
        if result = Ok then giveObject s o out
        else
            release s elements
            if o <> 0L then write32 (o + OKind) 0
        result
