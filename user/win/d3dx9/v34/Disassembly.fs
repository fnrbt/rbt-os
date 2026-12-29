/// Shader disassembly for d3dx9_34.dll, without a heap or state. Tokens are laid out as described in
/// D3dx934.fs, whose checks also apply here.
///
/// disassembly.c owns the storage and the spelling: `s` is the address of its struct Text, whose
/// fields are all int64. The text is generated twice, first to measure and then to write it.
module Disassembly

open System.Runtime.InteropServices
open D3dx934

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (address: int64) (value: int) : unit = ()

// --- struct Text (disassembly.c asserts the layout) -------------------------------------

[<Literal>]
let TextOut = 0L
/// Bytes at TextOut. Nothing is written past them, but TextLength still counts it.
[<Literal>]
let TextCapacity = 1L
[<Literal>]
let TextLength = 2L
/// struct Names
[<Literal>]
let TextNames = 3L
/// Open flow control blocks, and their kinds in two bits each, the innermost lowest
[<Literal>]
let TextDepth = 4L
[<Literal>]
let TextStack = 5L
/// Scratch of emitFloat
[<Literal>]
let TextLimbs = 6L

// --- struct Names, in units of its 16-byte strings (disassembly.c asserts them) -------------

/// The names of instructions come first, by opcode.
[<Literal>]
let NameBytes = 16L
/// By register type, then those below
[<Literal>]
let NameRegisters = 97L
[<Literal>]
let NameUsages = 124L
[<Literal>]
let NameTextures = 138L
[<Literal>]
let NameComparisons = 141L
[<Literal>]
let NameModifiers = 147L
[<Literal>]
let NameAbs = 150L
[<Literal>]
let NameTrue = 151L
[<Literal>]
let NameFalse = 152L
[<Literal>]
let NameInfinity = 153L
[<Literal>]
let NameNan = 154L
[<Literal>]
let NameProfiles = 155L

/// Names after the 20 register types: pixel shader t, vertex shader model 3 o, then oPos, oFog and
/// oPts, then vPos and vFace, which have no number
[<Literal>]
let RegisterTexture = 20L
[<Literal>]
let RegisterOutput = 21L
[<Literal>]
let RegisterPosition = 22L
[<Literal>]
let RegisterMisc = 25L

// --- text --------------------------------------------------------------------------------

[<Literal>]
let Newline = 10L
[<Literal>]
let Space = 32L
[<Literal>]
let Exclamation = 33L
[<Literal>]
let Comma = 44L
[<Literal>]
let Minus = 45L
[<Literal>]
let Dot = 46L
[<Literal>]
let Slash = 47L
[<Literal>]
let Underscore = 95L

let emit (s: int64) (character: int64) : unit =
    let at = field s TextLength
    if at < field s TextCapacity then ptrWrite8 (field s TextOut + at) (int character)
    setField s TextLength (at + 1L)

let emitName (s: int64) (index: int64) : unit =
    let mutable at = field s TextNames + index * NameBytes
    while ptrRead8 at <> 0 do
        emit s (int64 (ptrRead8 at))
        at <- at + 1L

let emitSeparator (s: int64) : unit =
    emit s Comma
    emit s Space

let emitIndent (s: int64) (depth: int64) : unit =
    let mutable i = -2L
    while i < depth do
        emit s Space
        emit s Space
        i <- i + 1L

/// Emit the `count` digits of `value`, extended by zeros to `whole` digits. There is a point after
/// `whole` digits if any follow. `count` is at most 18 unless `value` is 0.
let emitDigits (s: int64) (value: int64) (count: int64) (whole: int64) : unit =
    let mutable rest = value
    let mutable reversed = 0L
    let mutable i = 0L
    while i < count do
        reversed <- reversed * 10L + rest % 10L
        rest <- rest / 10L
        i <- i + 1L
    let size = larger count whole
    i <- 0L
    while i < size do
        if i = whole then emit s Dot
        // After `count` digits, `reversed` is 0.
        emit s (48L + reversed % 10L)
        reversed <- reversed / 10L
        i <- i + 1L

/// Emit a value that is not negative and has at most 18 digits.
let emitNumber (s: int64) (value: int64) : unit =
    let mutable count = 1L
    let mutable rest = value / 10L
    while rest <> 0L do
        count <- count + 1L
        rest <- rest / 10L
    emitDigits s value count count

let emitInteger (s: int64) (bits: int64) : unit =
    if bits >= 0x80000000L then
        emit s Minus
        emitNumber s (0x100000000L - bits)
    else emitNumber s bits

/// Emit `comments`, a string, with each of its lines as a comment line.
let emitComments (s: int64) (comments: int64) : unit =
    let mutable at = comments
    while ptrRead8 at <> 0 do
        emit s Slash
        emit s Slash
        if ptrRead8 at <> 10 && ptrRead8 at <> 13 then emit s Space
        while ptrRead8 at <> 0 && ptrRead8 at <> 10 && ptrRead8 at <> 13 do
            emit s (int64 (ptrRead8 at))
            at <- at + 1L
        emit s Newline
        // CR, LF or CR LF
        if ptrRead8 at = 13 then at <- at + 1L
        if ptrRead8 at = 10 then at <- at + 1L

// --- floating point ------------------------------------------------------------------------

/// The exact decimal expansion of a binary32, as limbs of nine digits: 5 for the integer part, which
/// is below 2^128, and 17 for the fraction, which has at most 149 digits.
[<Literal>]
let IntegerLimbs = 5L
[<Literal>]
let Limbs = 22L
[<Literal>]
let LimbBase = 1000000000L

/// Store significand * 2^power, with 24 and -149 to 104 bits.
let expand (s: int64) (significand: int64) (power: int64) : unit =
    let mutable i = 0L
    while i < Limbs do
        setField s (TextLimbs + i) (if i = IntegerLimbs - 1L then significand else 0L)
        i <- i + 1L
    let mutable left = power
    // A limb is below 2^30, so that 29 bits at a time do not overflow.
    while left > 0L do
        let shift = smaller left 29L
        let mutable carry = 0L
        i <- IntegerLimbs - 1L
        while i >= 0L do
            let value = (field s (TextLimbs + i) <<< int shift) + carry
            setField s (TextLimbs + i) (value % LimbBase)
            carry <- value / LimbBase
            i <- i - 1L
        left <- left - shift
    while left < 0L do
        let shift = smaller (0L - left) 29L
        let mutable rest = 0L
        i <- 0L
        while i < Limbs do
            let value = rest * LimbBase + field s (TextLimbs + i)
            setField s (TextLimbs + i) (value >>> int shift)
            rest <- value &&& ((1L <<< int shift) - 1L)
            i <- i + 1L
        left <- left + shift

let expandedDigit (s: int64) (n: int64) : int64 =
    let mutable value = field s (TextLimbs + n / 9L)
    let mutable i = n % 9L
    while i < 8L do
        value <- value / 10L
        i <- i + 1L
    value % 10L

/// Emit `digits`, nine digits of which the first is not 0 and stands for 10^exponent, like %g.
let emitDecimal (s: int64) (digits: int64) (exponent: int64) : unit =
    let mutable value = digits
    let mutable count = 9L
    while value % 10L = 0L do
        value <- value / 10L
        count <- count - 1L
    if exponent < -4L || exponent >= 9L then
        emitDigits s value count 1L
        emit s 101L // e
        emit s (if exponent < 0L then Minus else 43L)
        emitDigits s (if exponent < 0L then 0L - exponent else exponent) 2L 2L
    elif exponent >= 0L then emitDigits s value count (exponent + 1L)
    else
        emitDigits s 0L 1L 1L
        emit s Dot
        emitDigits s 0L (-1L - exponent) (-1L - exponent)
        emitDigits s value count count

/// Emit a binary32 like %.9g, which identifies it. Ties round to even.
let emitFloat (s: int64) (bits: int64) : unit =
    let exponent = (bits >>> 23) &&& 255L
    let fraction = bits &&& 0x7FFFFFL
    if (bits &&& 0x80000000L) <> 0L then emit s Minus
    if exponent = 255L then emitName s (if fraction = 0L then NameInfinity else NameNan)
    elif exponent = 0L && fraction = 0L then emitDigits s 0L 1L 1L
    else
        if exponent = 0L then expand s fraction (-149L)
        else expand s (fraction ||| 0x800000L) (exponent - 150L)
        let mutable first = 0L
        while expandedDigit s first = 0L do
            first <- first + 1L
        let mutable digits = 0L
        let mutable i = first
        while i < first + 9L do
            digits <- digits * 10L + expandedDigit s i
            i <- i + 1L
        let next = expandedDigit s i
        let mutable above = next > 5L || (next = 5L && digits % 2L = 1L)
        while next = 5L && not above && i + 1L < Limbs * 9L do
            i <- i + 1L
            above <- expandedDigit s i <> 0L
        if above then digits <- digits + 1L
        let last = IntegerLimbs * 9L - 1L
        if digits = LimbBase then emitDecimal s (LimbBase / 10L) (last - first + 1L)
        else emitDecimal s digits (last - first)

// --- profiles --------------------------------------------------------------------------------

let isPixel (version: int64) : bool = (version >>> 16) = 0xFFFFL
let isModel3 (version: int64) : bool = (version &&& 0xFFFFL) = 0x300L
/// 2_x and 3_0 have predication and dynamic flow control.
let isDynamic (version: int64) : bool = (version &&& 0xFFFFL) <> 0x200L

/// The number of registers of a type, or 0 if the profile does not have it
let registerLimit (version: int64) (kind: int64) : int64 =
    let pixel = isPixel version
    let model3 = isModel3 version
    let dynamic = isDynamic version
    if kind = 0L then (if dynamic then 32L else 12L)                           // r
    elif kind = 1L then (if not pixel then 16L elif model3 then 10L else 2L)   // v
    elif kind = 2L then (if not pixel then 256L elif model3 then 224L else 32L) // c
    elif kind = 3L then (if not pixel then 1L elif model3 then 0L else 8L)     // a, t
    elif kind = 4L then (if pixel || model3 then 0L else 3L)                   // oPos, oFog, oPts
    elif kind = 5L then (if pixel || model3 then 0L else 2L)                   // oD
    elif kind = 6L then (if pixel then 0L elif model3 then 12L else 8L)        // oT, o
    elif kind = 7L || kind = 14L then (if pixel && not dynamic then 0L else 16L) // i, b
    elif kind = 8L then (if pixel then 4L else 0L)                             // oC
    elif kind = 9L then (if pixel then 1L else 0L)                             // oDepth
    elif kind = 10L then (if pixel then 16L elif model3 then 4L else 0L)       // s
    elif kind = 15L then (if pixel && not model3 then 0L else 1L)              // aL
    elif kind = 17L then (if pixel && model3 then 2L else 0L)                  // vPos, vFace
    elif kind = 18L then (if model3 then 2048L elif pixel && not dynamic then 0L else 16L) // l
    elif kind = 19L then (if dynamic then 1L else 0L)                          // p
    else 0L

/// Destinations * 8 + sources of an instruction, or -1 if the profile does not have it
let operandShape (version: int64) (op: int64) (length: int64) : int64 =
    let pixel = isPixel version
    let model3 = isModel3 version
    let dynamic = isDynamic version
    if op = 0L then 0L // NOP
    elif op = 1L || op = 6L || op = 7L || op = 14L || op = 15L || op = 19L || op = 35L || op = 36L then
        9L // MOV, RCP, RSQ, EXP, LOG, FRC, ABS, NRM
    elif op = 2L || op = 3L || op = 5L || (op >= 8L && op <= 11L) || (op >= 20L && op <= 24L) ||
         op = 32L || op = 33L then 10L // ADD, SUB, MUL, DP3, DP4, MIN, MAX, M4x4 .. M3x2, POW, CRS
    elif op = 4L || op = 18L then 11L // MAD, LRP
    elif op = 37L then (if model3 then 9L else 11L) // SINCOS, with two constants before model 3
    elif op = 28L || op = 39L || op = 42L || op = 43L then (if pixel && not dynamic then -1L else 0L) // RET, ENDREP, ELSE, ENDIF
    elif op = 25L || op = 30L || op = 38L || op = 40L then (if pixel && not dynamic then -1L else 1L) // CALL, LABEL, REP, IF
    elif op = 26L then (if pixel && not dynamic then -1L else 2L) // CALLNZ
    elif op = 27L then (if pixel && not model3 then -1L else 2L)  // LOOP
    elif op = 29L then (if pixel && not model3 then -1L else 0L)  // ENDLOOP
    elif op = 44L then (if dynamic then 0L else -1L)              // BREAK
    elif op = 96L then (if dynamic then 1L else -1L)              // BREAKP
    elif op = 41L || op = 45L then (if dynamic then 2L else -1L)  // IFC, BREAKC
    elif op = 94L then (if dynamic then 10L else -1L)             // SETP
    elif op = 95L then (if model3 then 10L else -1L)              // TEXLDL
    elif pixel then
        if op = 65L then 8L                                       // TEXKILL
        elif op = 66L then 10L                                    // TEXLD
        elif op = 88L || op = 90L then 11L                        // CMP, DP2ADD
        elif op = 91L || op = 92L then (if dynamic then 9L else -1L) // DSX, DSY
        elif op = 93L then (if dynamic then 12L else -1L)         // TEXLDD
        else -1L
    elif op = 16L || op = 46L || op = 78L || op = 79L then 9L     // LIT, MOVA, EXPP, LOGP
    elif op = 12L || op = 13L || op = 17L then 10L                // SLT, SGE, DST
    // SGN: assemblers differ in whether they keep its two temporaries, which model 3 does not use.
    elif op = 34L then (if model3 && length < 4L then 9L else 11L)
    else -1L

/// IFC, BREAKC and SETP have a comparison in the control bits, TEXLD has a variant.
let isComparison (op: int64) : bool = op = 41L || op = 45L || op = 94L
let validControls (op: int64) (controls: int64) : bool =
    if isComparison op then controls >= 1L && controls <= 6L
    elif op = 66L then controls <= 2L
    else controls = 0L

// --- operands ----------------------------------------------------------------------------------

let isRelative (token: int64) : bool = (token &&& 0x2000L) <> 0L
let parameterBytes (token: int64) : int64 = if isRelative token then 8L else 4L

/// Every component selects the same one.
let isReplicated (swizzle: int64) : bool = swizzle = (swizzle &&& 3L) * 0x55L
[<Literal>]
let IdentitySwizzle = 0xE4L

/// Emit x, y, z or w.
let emitComponent (s: int64) (index: int64) : unit = emit s (if index = 3L then 119L else 120L + index)

let emitSwizzle (s: int64) (swizzle: int64) : unit =
    if swizzle <> IdentitySwizzle then
        emit s Dot
        let count = if isReplicated swizzle then 1L else 4L
        let mutable i = 0L
        while i < count do
            emitComponent s ((swizzle >>> int (i * 2L)) &&& 3L)
            i <- i + 1L

let emitMask (s: int64) (token: int64) : unit =
    let mask = (token >>> 16) &&& 15L
    if mask <> 15L then
        emit s Dot
        let mutable i = 0L
        while i < 4L do
            if ((mask >>> int i) &&& 1L) <> 0L then emitComponent s i
            i <- i + 1L

/// Emit _sat, _pp and _centroid.
let emitModifiers (s: int64) (token: int64) : unit =
    let mutable i = 0L
    while i < 3L do
        if ((token >>> int (20L + i)) &&& 1L) <> 0L then emitName s (NameModifiers + i)
        i <- i + 1L

/// Whether a profile can index the registers of a type
let isIndexable (version: int64) (kind: int64) : bool =
    if isPixel version then isModel3 version && kind = 1L
    else kind = 2L || (isModel3 version && (kind = 1L || kind = 6L))

/// The token after a relative parameter: a component of a0 in a vertex shader, or aL.
let validAddress (version: int64) (token: int64) : bool =
    let kind = registerType token
    let swizzle = (token >>> 16) &&& 255L
    // No number, modifier, reserved bit or further address
    (token &&& 0x0F00E7FFL) = 0L &&
    ((kind = 3L && not (isPixel version) && isReplicated swizzle) ||
     (kind = 15L && (swizzle = IdentitySwizzle || isReplicated swizzle)))

/// Emit the register of the parameter at `at` with its address, if it has one. Returns false if it is
/// invalid or continues past `finish`.
let emitRegister (s: int64) (version: int64) (at: int64) (finish: int64) : bool =
    let token = read32 at
    let kind = registerType token
    let n = token &&& 0x7FFL
    if (token &&& 0xC000L) <> 0L || n >= registerLimit version kind then false
    elif isRelative token &&
         (at + 8L > finish || not (isIndexable version kind) || not (validAddress version (read32 (at + 4L)))) then false
    else
        let name =
            if kind = 3L && isPixel version then RegisterTexture
            elif kind = 4L then RegisterPosition + n
            elif kind = 6L && isModel3 version then RegisterOutput
            elif kind = 17L then RegisterMisc + n
            else kind
        emitName s (NameRegisters + name)
        // oDepth and aL have no number either.
        if name <> 9L && name <> 15L && name < RegisterPosition then emitNumber s n
        if isRelative token then
            let address = read32 (at + 4L)
            emit s 91L // [
            emitName s (NameRegisters + registerType address)
            if registerType address = 3L then
                emitNumber s 0L
                emit s Dot
                emitComponent s ((address >>> 16) &&& 3L)
            emit s 93L // ]
        true

// What a source must be: a register type or one of these
[<Literal>]
let AnyValue = -1L
/// b or p
[<Literal>]
let AnyCondition = -2L

let expectedSource (op: int64) (index: int64) : int64 =
    if index = 1L && (op = 66L || op = 93L || op = 95L) then 10L // The sampler of TEXLD, TEXLDD, TEXLDL
    elif op = 38L || (op = 27L && index = 1L) then 7L            // REP, LOOP
    elif op = 27L then 15L
    elif op = 40L || (op = 26L && index = 1L) then AnyCondition  // IF, CALLNZ
    elif op = 25L || op = 26L || op = 30L then 18L               // CALL, CALLNZ, LABEL
    elif op = 96L then 19L                                       // BREAKP
    else AnyValue

/// Whether a source has a valid type, modifier and swizzle for what is expected. Its number and address
/// are left to emitRegister.
let validSource (version: int64) (expected: int64) (token: int64) : bool =
    let kind = registerType token
    let modifier = (token >>> 24) &&& 15L
    let identity = ((token >>> 16) &&& 255L) = IdentitySwizzle
    let model3 = isModel3 version
    if expected = AnyValue then
        (kind <= 2L || (kind = 3L && isPixel version) || (kind = 15L && model3) || kind = 17L) &&
        // Negated, and in model 3 also absolute
        (modifier <= 1L || (model3 && (modifier = 11L || modifier = 12L)))
    elif kind = 14L || kind = 19L then
        // Only NOT modifies a condition, and only a predicate has components.
        (expected = kind || expected = AnyCondition) && (modifier = 0L || modifier = 13L) && (kind = 19L || identity)
    else kind = expected && modifier = 0L && (kind = 10L || identity)

let emitSource (s: int64) (version: int64) (expected: int64) (at: int64) (finish: int64) : bool =
    if at >= finish || not (validSource version expected (read32 at)) then false
    else
        let token = read32 at
        let modifier = (token >>> 24) &&& 15L
        if modifier = 1L || modifier = 12L then emit s Minus
        elif modifier = 13L then emit s Exclamation
        let valid = emitRegister s version at finish
        if modifier = 11L || modifier = 12L then emitName s NameAbs
        emitSwizzle s ((token >>> 16) &&& 255L)
        valid

/// Whether a destination has a valid type, mask and modifiers for the instruction
let validDestination (version: int64) (op: int64) (token: int64) : bool =
    let kind = registerType token
    let pixel = isPixel version
    let modifiers = (token >>> 20) &&& 15L
    // Shifts belong to model 1.
    if (token &&& 0xF0000L) = 0L || (token &&& 0x0F000000L) <> 0L then false
    elif op = 94L then kind = 19L && modifiers = 0L // SETP
    elif op = 46L then kind = 3L && modifiers = 0L  // MOVA
    elif op = 65L then (kind = 0L || kind = (if isModel3 version then 1L else 3L)) && modifiers = 0L // TEXKILL
    else
        (kind = 0L || (kind >= 4L && kind <= 6L) || kind = 8L || kind = 9L) &&
        (modifiers &&& 12L) = 0L &&                                          // no _centroid
        ((modifiers &&& 1L) = 0L || pixel || isModel3 version) &&            // _sat
        ((modifiers &&& 2L) = 0L || pixel)                                   // _pp

// --- instructions --------------------------------------------------------------------------------

/// Track flow control blocks: 0 REP, 1 IF, 2 ELSE, 3 LOOP. Returns false if the instruction does not fit.
let nest (s: int64) (op: int64) : bool =
    let depth = field s TextDepth
    let stack = field s TextStack
    let top = if depth = 0L then -1L else stack &&& 3L
    if op = 27L || op = 38L || op = 40L || op = 41L then
        setField s TextStack ((stack <<< 2) ||| (if op = 27L then 3L elif op = 38L then 0L else 1L))
        setField s TextDepth (depth + 1L)
        depth < 31L // which is all the stack holds
    elif op = 42L then
        setField s TextStack (stack + 1L)
        top = 1L
    elif op = 29L || op = 39L || op = 43L then
        setField s TextStack (stack >>> 2)
        setField s TextDepth (depth - 1L)
        if op = 29L then top = 3L elif op = 39L then top = 0L else top = 1L || top = 2L
    elif op = 44L || op = 45L || op = 96L then
        let mutable inLoop = false
        let mutable i = 0L
        while i < depth do
            let block = (stack >>> int (i * 2L)) &&& 3L
            if block = 0L || block = 3L then inLoop <- true
            i <- i + 1L
        inLoop
    elif op = 30L then depth = 0L // LABEL
    else true

/// DCL, whose length and register `instruction` has checked
let emitDeclaration (s: int64) (version: int64) (at: int64) : bool =
    let info = read32 (at + 4L)
    let token = read32 (at + 8L)
    let kind = registerType token
    let modifiers = (token >>> 20) &&& 15L
    let sampler = kind = 10L
    let semantic = not sampler && kind <> 17L && (isModel3 version || not (isPixel version))
    let validInfo =
        if sampler then
            let texture = (info >>> 27) &&& 15L
            texture >= 2L && texture <= 4L && (info &&& 0x07FFFFFFL) = 0L
        elif semantic then (info &&& 31L) <= UsageLast && (info &&& 0x7FF0FFE0L) = 0L
        else kind <> 17L || info = 0x80000000L
    let validModifiers =
        if sampler then modifiers = 0L && (token &&& 0xF0000L) = 0xF0000L
        elif isPixel version then (modifiers &&& 9L) = 0L // _pp and _centroid
        else modifiers = 0L
    // Neither shifts nor an empty mask
    if not validInfo || not validModifiers || (token &&& 0x0F000000L) <> 0L || (token &&& 0xF0000L) = 0L then false
    else
        emitIndent s 0L
        emitName s OpDcl
        if sampler then
            emit s Underscore
            emitName s (NameTextures + ((info >>> 27) &&& 15L) - 2L)
        elif semantic then
            let index = (info >>> 16) &&& 15L
            emit s Underscore
            emitName s (NameUsages + (info &&& 31L))
            if index <> 0L then emitNumber s index
        emitModifiers s token
        emit s Space
        let valid = emitRegister s version (at + 8L) (at + 12L)
        // vFace is a scalar, whatever its mask.
        if kind <> 17L || (token &&& 0x7FFL) = 0L then emitMask s token
        emit s Newline
        valid

/// DEF, DEFI and DEFB, whose length `instruction` has checked
let emitDefinition (s: int64) (version: int64) (op: int64) (at: int64) : bool =
    let token = read32 (at + 4L)
    let kind = if op = OpDef then 2L elif op = OpDefI then 7L else 14L
    // Neither control bits nor a predicate, and only a whole register without modifiers
    if (read32 at &&& 0x10FF0000L) <> 0L || registerType token <> kind || (token &&& 0x0FFFE000L) <> 0xF0000L then false
    else
        emitIndent s 0L
        emitName s op
        emit s Space
        let valid = emitRegister s version (at + 4L) (at + 8L)
        let count = if op = OpDefB then 1L else 4L
        let mutable i = 0L
        while i < count do
            let value = read32 (at + 8L + i * 4L)
            emitSeparator s
            if op = OpDef then emitFloat s value
            elif op = OpDefI then emitInteger s value
            else emitName s (if value <> 0L then NameTrue else NameFalse)
            i <- i + 1L
        emit s Newline
        valid

/// The operands of an instruction, which start at `start`. The predicate, if any, is the one after the
/// destination, and not emitted here.
let emitOperands (s: int64) (version: int64) (op: int64) (start: int64) (finish: int64) (predicated: bool)
                 (shape: int64) : bool =
    let destinations = shape >>> 3
    let mutable cursor = start
    let mutable valid = true
    if destinations <> 0L then
        emit s Space
        valid <- emitRegister s version cursor finish
        emitMask s (read32 cursor)
        cursor <- cursor + parameterBytes (read32 cursor)
        if predicated then cursor <- cursor + 4L
    let mutable i = 0L
    while valid && i < (shape &&& 7L) do
        if destinations = 0L && i = 0L then emit s Space else emitSeparator s
        valid <- emitSource s version (expectedSource op i) cursor finish
        // A source that is valid has been within bounds.
        if valid then cursor <- cursor + parameterBytes (read32 cursor)
        i <- i + 1L
    valid && cursor = finish

/// Any other instruction. `instruction` has checked that its tokens are parameters.
let emitOperation (s: int64) (version: int64) (at: int64) : bool =
    let token = read32 at
    let op = token &&& 0xFFFFL
    let controls = (token >>> 16) &&& 255L
    let length = (token >>> 24) &&& 15L
    let predicated = (token &&& 0x10000000L) <> 0L
    let shape = operandShape version op length
    let start = at + 4L
    let finish = start + length * 4L
    let depth = field s TextDepth
    if shape < 0L || not (validControls op controls) || (predicated && (shape < 8L || not (isDynamic version))) then false
    // This also keeps what follows from reading a destination that is not there.
    elif length < (shape >>> 3) + (shape &&& 7L) + (if predicated then 1L else 0L) then false
    elif shape >= 8L && not (validDestination version op (read32 start)) then false
    elif not (nest s op) then false
    else
        let closes = op = 29L || op = 39L || op = 42L || op = 43L
        emitIndent s (if closes then depth - 1L else depth)
        let mutable valid = true
        if predicated then
            emit s 40L // (
            valid <- emitSource s version 19L (start + parameterBytes (read32 start)) finish
            emit s 41L // )
            emit s Space
        emitName s op
        if isComparison op then
            emit s Underscore
            emitName s (NameComparisons + controls - 1L)
        elif controls = 1L then emit s 112L // texldp
        elif controls = 2L then emit s 98L  // texldb
        if shape >= 8L then emitModifiers s (read32 start)
        valid <- valid && emitOperands s version op start finish predicated shape
        emit s Newline
        valid

let emitInstruction (s: int64) (version: int64) (at: int64) : bool =
    let op = read32 at &&& 0xFFFFL
    if instruction version at = Malformed then false
    elif op = OpDcl then emitDeclaration s version at
    elif op = OpDef || op = OpDefI || op = OpDefB then emitDefinition s version op at
    else emitOperation s version at

let emitProfile (s: int64) (version: int64) : unit =
    let model = if isModel3 version then 2L elif isDynamic version then 1L else 0L
    emitIndent s 0L
    emitName s (NameProfiles + (if isPixel version then 3L else 0L) + model)
    emit s Newline

/// Write the text of a shader as far as TextCapacity allows, after `comments`, which may be null.
/// Returns its size with the final NUL, or -1 if the shader is malformed or unsupported. Nothing after the
/// END token or MaxShaderBytes is read.
[<UnmanagedCallersOnly(EntryPoint = "DxDisassemble")>]
let disassemble (s: int64) (code: int64) (comments: int64) : int64 =
    let version = read32 code
    let mutable valid = supported version
    let mutable finished = false
    let mutable at = 4L
    setField s TextLength 0L
    setField s TextDepth 0L
    setField s TextStack 0L
    if valid then
        if comments <> 0L then emitComments s comments
        emitProfile s version
    while valid && not finished do
        if at + 4L > MaxShaderBytes then valid <- false
        else
            let token = read32 (code + at)
            let op = token &&& 0xFFFFL
            if op = 0xFFFFL then
                finished <- true
                valid <- token = 0xFFFFL && field s TextDepth = 0L
            elif op = 0xFFFEL then
                // A comment, with a longer length field than instructions have
                valid <- (token &&& 0x80000000L) = 0L
                at <- at + 4L + ((token >>> 16) &&& 0x7FFFL) * 4L
            else
                let size = 4L + ((token >>> 24) &&& 15L) * 4L
                if at + size > MaxShaderBytes then valid <- false
                else
                    valid <- emitInstruction s version (code + at)
                    at <- at + size
    if valid then
        emit s 0L
        field s TextLength
    else -1L
