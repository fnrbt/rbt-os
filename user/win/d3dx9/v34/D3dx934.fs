/// Shader input reflection and binary16 conversion for d3dx9_34.dll, without a heap or state.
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
