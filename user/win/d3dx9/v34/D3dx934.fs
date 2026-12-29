/// Shader input reflection, binary16 conversion, texture requirements and texel storage for
/// d3dx9_34.dll, without a heap or state.
///
/// d3dx934.c owns all storage and passes every address as int64.
module D3dx934

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = ()

let read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL

// --- shader inputs ---------------------------------------------------------------
// Tokens are laid out as in the Direct3D 9 driver documentation:
// https://learn.microsoft.com/en-us/windows-hardware/drivers/display/shader-code-format

/// The limit of ../../d3d9/Programs.fs, including the version and END tokens
[<Literal>]
let MaxShaderBytes = 65536L
/// MAXD3DDECLLENGTH, which d3dx934.c asserts
[<Literal>]
let MaxSemantics = 64L

/// D3DDECLUSAGE
[<Literal>]
let UsageTexcoord = 5L
[<Literal>]
let UsageColor = 10L
[<Literal>]
let UsageLast = 13L

[<Literal>]
let OpDcl = 31L
[<Literal>]
let OpDefB = 47L
[<Literal>]
let OpDefI = 48L
[<Literal>]
let OpDef = 81L
/// BREAKP, the highest opcode besides PHASE, comments and END
[<Literal>]
let OpLast = 96L

/// What `declared` returns besides a semantic, which is usage | usage index << 8
[<Literal>]
let Ignored = -1L
[<Literal>]
let Malformed = -2L

let isParameter (token: int64) : bool = (token &&& 0x80000000L) <> 0L
let registerType (token: int64) : int64 = ((token >>> 28) &&& 7L) ||| ((token >>> 8) &&& 0x18L)

/// vs and ps 2_0, 2_x (which is 2.1) and 3_0
let supported (version: int64) : bool =
    let stage = version >>> 16
    let model = version &&& 0xFFFFL
    (stage = 0xFFFEL || stage = 0xFFFFL) && (model = 0x200L || model = 0x201L || model = 0x300L)

/// The semantic of a declared register, Ignored if it is not an input with one, or Malformed if
/// the shader model has no such register.
let declared (version: int64) (info: int64) (register: int64) : int64 =
    let pixel = (version >>> 16) = 0xFFFFL
    let model3 = (version &&& 0xFFFFL) = 0x300L
    let kind = registerType register
    let n = register &&& 0x7FFL
    if kind = 10L then // s
        if (pixel && n < 16L) || (model3 && n < 4L) then Ignored else Malformed
    elif kind = 6L then // o
        if model3 && not pixel && n < 12L then Ignored else Malformed
    elif kind = 17L then // vPos and vFace
        if model3 && pixel && n < 2L then Ignored else Malformed
    elif pixel && not model3 then
        // The register implies the semantic. The usage bits mean nothing here.
        if kind = 1L && n < 2L then UsageColor ||| (n <<< 8)
        elif kind = 3L && n < 8L then UsageTexcoord ||| (n <<< 8)
        else Malformed
    else
        let usage = info &&& 31L
        if kind <> 1L || n >= (if pixel then 10L else 16L) || usage > UsageLast then Malformed
        else usage ||| (((info >>> 16) &&& 15L) <<< 8)

/// Whether `count` tokens are all parameters. It stops at the first that is not, so nothing after
/// the END token of a truncated instruction is read.
let areParameters (tokens: int64) (count: int64) : bool =
    let mutable i = 0L
    while i < count && isParameter (read32 (tokens + i * 4L)) do
        i <- i + 1L
    i = count

/// Check an instruction whose tokens are within bounds, and return what it declares.
let instruction (version: int64) (at: int64) : int64 =
    let token = read32 at
    let op = token &&& 0xFFFFL
    let length = (token >>> 24) &&& 15L
    // Bits 29 to 31 are reserved, or belong to shader model 1.
    if (token &&& 0xE0000000L) <> 0L || op > OpLast then Malformed
    elif op = OpDef || op = OpDefI || op = OpDefB then
        // Only the first token is a parameter. The others are values and may look like anything.
        if length = (if op = OpDefB then 2L else 5L) && areParameters (at + 4L) 1L then Ignored else Malformed
    elif not (areParameters (at + 4L) length) then Malformed
    elif op <> OpDcl then Ignored
    elif token <> 0x0200001FL then Malformed
    else
        let register = read32 (at + 8L)
        // Relative addressing
        if (register &&& 0x2000L) <> 0L then Malformed
        else declared version (read32 (at + 4L)) register

/// Write the inputs of a shader to `out`, D3DXSEMANTIC[MaxSemantics], in declaration order. Returns
/// their number, or -1 if the shader is malformed or unsupported; `out` may then be partly written.
/// Nothing after the END token or MaxShaderBytes is read.
[<UnmanagedCallersOnly(EntryPoint = "DxInputSemantics")>]
let inputSemantics (code: int64) (out: int64) : int64 =
    let version = read32 code
    let mutable valid = supported version
    let mutable finished = false
    let mutable count = 0L
    let mutable at = 4L
    while valid && not finished do
        if at + 4L > MaxShaderBytes then valid <- false
        else
            let token = read32 (code + at)
            let op = token &&& 0xFFFFL
            if op = 0xFFFFL then
                finished <- true
                valid <- token = 0xFFFFL
            elif op = 0xFFFEL then
                // A comment, with a longer length field than instructions have
                valid <- (token &&& 0x80000000L) = 0L
                at <- at + 4L + ((token >>> 16) &&& 0x7FFFL) * 4L
            else
                let size = 4L + ((token >>> 24) &&& 15L) * 4L
                if at + size > MaxShaderBytes then valid <- false
                else
                    let semantic = instruction version (code + at)
                    if semantic = Malformed || (semantic >= 0L && count = MaxSemantics) then valid <- false
                    elif semantic >= 0L then
                        ptrWrite32 (out + count * 8L) (int (semantic &&& 255L))
                        ptrWrite32 (out + count * 8L + 4L) (int (semantic >>> 8))
                        count <- count + 1L
                    at <- at + size
    if valid then count else -1L

// --- binary16 ----------------------------------------------------------------------

/// `value` / 2^shift, rounded to nearest with ties to even
let roundShift (value: int64) (shift: int64) : int64 =
    let odd = (value >>> int shift) &&& 1L
    (value + (1L <<< int (shift - 1L)) - 1L + odd) >>> int shift

/// Convert the bits of a binary32 to the 16-bit format of D3DX. It is binary16, except that
/// exponent 31 is an ordinary one: the largest magnitude is 131008, and infinity and NaN become
/// that with their sign.
let toHalf (bits: int64) : int64 =
    let sign = (bits >>> 16) &&& 0x8000L
    let magnitude = bits &&& 0x7FFFFFFFL
    if magnitude >= 0x48000000L then sign ||| 0x7FFFL // From 2^17, infinity and NaN
    elif magnitude >= 0x38800000L then
        // From 2^-14. A carry out of the fraction correctly increments the exponent.
        let rounded = roundShift (magnitude - 0x38000000L) 13L
        sign ||| (if rounded > 0x7FFFL then 0x7FFFL else rounded)
    elif magnitude < 0x33000000L then sign // Less than half of the smallest subnormal, 2^-24
    else
        // Count units of 2^-24. 1024 of them are the smallest normal, with the right bits.
        // D3DX keeps 13 fractional bits and discards the rest before it rounds, so a value
        // slightly above a tie is still a tie. The exponent here is 102 to 112.
        let significand = (magnitude &&& 0x7FFFFFL) ||| 0x800000L
        sign ||| roundShift (significand >>> int (113L - (magnitude >>> 23))) 13L

/// Convert forwards, so that `out` may equal `source`.
[<UnmanagedCallersOnly(EntryPoint = "DxSingleToHalf")>]
let singleToHalf (out: int64) (source: int64) (count: int64) : unit =
    let mutable i = 0L
    while i < count do
        ptrWrite16 (out + i * 2L) (int (toHalf (read32 (source + i * 4L))))
        i <- i + 1L

// --- D3DFORMAT (d3dx934.c asserts the values) -------------------------------------------

[<Literal>]
let A8R8G8B8 = 21L
[<Literal>]
let X8R8G8B8 = 22L
[<Literal>]
let R5G6B5 = 23L
[<Literal>]
let X1R5G5B5 = 24L
[<Literal>]
let A1R5G5B5 = 25L
[<Literal>]
let A4R4G4B4 = 26L
[<Literal>]
let X4R4G4B4 = 30L
[<Literal>]
let A8B8G8R8 = 32L
[<Literal>]
let X8B8G8R8 = 33L
/// R16F, G16R16F and A16B16G16R16F, and then the same with 32 bits, have consecutive values.
[<Literal>]
let R16F = 111L
[<Literal>]
let R32F = 114L
[<Literal>]
let A32B32G32R32F = 116L

/// DXT1 to DXT5, which have 4x4 blocks
let isBlock (format: int64) : bool =
    let digit = format >>> 24
    (format &&& 0xFFFFFFL) = 0x545844L && digit >= 0x31L && digit <= 0x35L

// --- texture requirements ----------------------------------------------------------------
// Fields of struct Shape in d3dx934.c, all int64. The first five are replaced.

[<Literal>]
let Width = 0L
[<Literal>]
let Height = 1L
[<Literal>]
let Depth = 2L
[<Literal>]
let Levels = 3L
[<Literal>]
let Format = 4L
[<Literal>]
let MaxWidth = 5L
[<Literal>]
let MaxHeight = 6L
[<Literal>]
let MaxDepth = 7L
/// The rest are 0 or 1.
[<Literal>]
let Cube = 8L
[<Literal>]
let PowerOfTwo = 9L
[<Literal>]
let Square = 10L
[<Literal>]
let Mipmaps = 11L
[<Literal>]
let AutoGen = 12L

/// D3DX_DEFAULT
[<Literal>]
let Unspecified = 0xFFFFFFFFL

let field (shape: int64) (index: int64) : int64 = ptrRead64 (shape + index * 8L)
let setField (shape: int64) (index: int64) (value: int64) : unit = ptrWrite64 (shape + index * 8L) value

/// The smallest power of two that is not below `value`
let powerAbove (value: int64) : int64 =
    let mutable power = 1L
    while power < value do
        power <- power <<< 1
    power

/// The largest power of two that is not above `value`, or 0
let powerBelow (value: int64) : int64 =
    let power = powerAbove value
    if power > value then power >>> 1 else power

/// Round `size` up to a multiple of `block`, 1 or 4, and up to a power of two if asked. If that
/// exceeds `limit`, it is the largest such size within the limit, or 0 if there is none.
let fit (size: int64) (limit: int64) (block: int64) (power: bool) : int64 =
    let mask = 0L - block
    let aligned = (size + block - 1L) &&& mask
    let wanted = if power then powerAbove aligned else aligned
    let most = if power then powerBelow limit else limit &&& mask
    if most < block then 0L
    elif wanted < most then wanted
    else most

/// Levels from this size down to 1
let fullChain (size: int64) : int64 =
    let mutable rest = size
    let mutable levels = 1L
    while rest > 1L do
        rest <- rest >>> 1
        levels <- levels + 1L
    levels

let larger (a: int64) (b: int64) : int64 = if a > b then a else b
let smaller (a: int64) (b: int64) : int64 = if a < b then a else b

/// Adjust a request to what the device can create. Returns 0 if its limits allow no size at all.
/// Sizes start as UINTs, so that nothing here overflows.
[<UnmanagedCallersOnly(EntryPoint = "DxShape")>]
let normalizeShape (shape: int64) : int64 =
    let asked = field shape Format
    let format = if asked = 0L || asked = Unspecified then A8R8G8B8 else asked
    let block = if isBlock format then 4L else 1L
    let power = field shape PowerOfTwo <> 0L
    // What zero means
    let least = if field shape Cube <> 0L then 256L else 1L
    let givenWidth = if field shape Width = 0L then least else field shape Width
    let givenHeight = if field shape Height = 0L then least else field shape Height
    let givenDepth = field shape Depth
    // An unspecified side follows the other one.
    let side = if givenWidth <> Unspecified then givenWidth elif givenHeight <> Unspecified then givenHeight else 256L
    let width = if givenWidth = Unspecified then side else givenWidth
    let height = if givenHeight = Unspecified then side else givenHeight
    let depth = if givenDepth = 0L || givenDepth = Unspecified then 1L else givenDepth
    let fitWidth = fit width (field shape MaxWidth) block power
    let fitHeight = fit height (field shape MaxHeight) block power
    let fitDepth = fit depth (field shape MaxDepth) 1L power
    if fitWidth = 0L || fitHeight = 0L || fitDepth = 0L then 0L
    else
        let square = field shape Square <> 0L
        // The larger side, as far as both limits allow. Only squares use it.
        let edge =
            if square then
                fit (larger fitWidth fitHeight) (smaller (field shape MaxWidth) (field shape MaxHeight)) block power
            else 0L
        let finalWidth = if square then edge else fitWidth
        let finalHeight = if square then edge else fitHeight
        let levels = field shape Levels
        let finalLevels =
            if field shape Mipmaps = 0L || levels = 1L then 1L
            elif field shape AutoGen <> 0L then 0L
            else
                let full = fullChain (larger fitDepth (larger finalWidth finalHeight))
                if levels = 0L || levels > full then full else levels
        setField shape Width finalWidth
        setField shape Height finalHeight
        setField shape Depth fitDepth
        setField shape Levels finalLevels
        setField shape Format format
        1L

// --- texels ----------------------------------------------------------------------------------

/// Bytes per texel of a format that storeTexel knows, or 0
[<UnmanagedCallersOnly(EntryPoint = "DxTexelBytes")>]
let texelBytes (format: int64) : int64 =
    if format >= R16F && format < R32F then 2L <<< int (format - R16F)
    elif format >= R32F && format <= A32B32G32R32F then 4L <<< int (format - R32F)
    elif format = A8R8G8B8 || format = X8R8G8B8 || format = A8B8G8R8 || format = X8B8G8R8 then 4L
    elif format = R5G6B5 || format = X1R5G5B5 || format = A1R5G5B5 || format = A4R4G4B4 ||
         format = X4R4G4B4 then 2L
    else 0L

/// Clamp the binary32 with these bits to 0 .. 1 and scale it to 0 .. most, which is at most 255.
/// The exact product is rounded to nearest, with ties up. NaN becomes 0.
let toUnorm (bits: int64) (most: int64) : int64 =
    if bits > 0x7F800000L then 0L // Negative, or NaN
    elif bits >= 0x3F800000L then most
    else
        // The value is significand / 2^shift. From 2^40 on, and so for subnormals, it is tiny.
        let shift = 150L - (bits >>> 23)
        if shift > 40L then 0L
        else
            let significand = (bits &&& 0x7FFFFFL) ||| 0x800000L
            (significand * most + (1L <<< int (shift - 1L))) >>> int shift

/// Append a channel of `bits` bits, possibly none, below the ones in `texel`.
let append (texel: int64) (color: int64) (channel: int64) (bits: int64) : int64 =
    if bits = 0L then texel
    else (texel <<< int bits) ||| toUnorm (read32 (color + channel * 4L)) ((1L <<< int bits) - 1L)

/// Alpha, red, green and blue from the highest bit down
let argb (color: int64) (a: int64) (r: int64) (g: int64) (b: int64) : int64 =
    append (append (append (append 0L color 3L a) color 0L r) color 1L g) color 2L b

/// Alpha, blue, green and red from the highest bit down, 8 bits each except for alpha
let abgr (color: int64) (a: int64) : int64 =
    append (append (append (append 0L color 3L a) color 2L 8L) color 1L 8L) color 0L 8L

/// Write `color`, four binary32 (red, green, blue, alpha), as one texel. Unused bits become 0. The
/// format must be one that texelBytes accepts.
[<UnmanagedCallersOnly(EntryPoint = "DxStoreTexel")>]
let storeTexel (format: int64) (color: int64) (texel: int64) : unit =
    if format >= R16F && format < R32F then
        singleToHalf texel color (1L <<< int (format - R16F))
    elif format >= R32F && format <= A32B32G32R32F then
        let count = 1L <<< int (format - R32F)
        let mutable i = 0L
        while i < count do
            ptrWrite32 (texel + i * 4L) (ptrRead32 (color + i * 4L))
            i <- i + 1L
    elif format = A8R8G8B8 then ptrWrite32 texel (int (argb color 8L 8L 8L 8L))
    elif format = X8R8G8B8 then ptrWrite32 texel (int (argb color 0L 8L 8L 8L))
    elif format = A8B8G8R8 then ptrWrite32 texel (int (abgr color 8L))
    elif format = X8B8G8R8 then ptrWrite32 texel (int (abgr color 0L))
    elif format = R5G6B5 then ptrWrite16 texel (int (argb color 0L 5L 6L 5L))
    elif format = X1R5G5B5 then ptrWrite16 texel (int (argb color 0L 5L 5L 5L))
    elif format = A1R5G5B5 then ptrWrite16 texel (int (argb color 1L 5L 5L 5L))
    elif format = A4R4G4B4 then ptrWrite16 texel (int (argb color 4L 4L 4L 4L))
    else ptrWrite16 texel (int (argb color 0L 4L 4L 4L)) // X4R4G4B4
