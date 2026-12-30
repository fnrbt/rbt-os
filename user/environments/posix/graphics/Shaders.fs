/// GLSL ES 1.00 subset compiler for GLES2, producing RGIR.
///
///   unit        = { precision | declaration | main }
///   precision   = "precision" qualifier type ";"
///   declaration = ("attribute" | "varying" | "uniform") [qualifier] type name { "," name } ";"
///   main        = "void" "main" "(" ["void"] ")" "{" { [statement] ";" } "}"
///   statement   = [qualifier] type name ["=" expression] { "," name ["=" expression] }
///               | name "=" expression
///   expression  = operand { ("+" | "-" | "*" | "/") operand }, with the usual precedence
///   operand     = {"+" | "-"} primary { "." swizzle }
///   primary     = number | name | "(" expression ")"
///               | (type | function) "(" expression { "," expression } ")"
///   function    = "dot" | "max" | "normalize" | "texture2D"
///
/// Attributes and locals are float or vec2..vec4, varyings vec2..vec4, uniforms mat4, vec4
/// or sampler2D. A mat4 can only multiply a vec4 on its right, and an integer can only be
/// a constructor argument. Everything else, including the preprocessor, is rejected.
///
/// The same translation runs twice: first to measure the kernel and find the active
/// resources, then to write it. Control flow is straight, so a variable is just the RGIR
/// value it holds.
module PosixShaders

module P = Rbt.Gpu.Render.Portable

/// Kernel is a complete RGIR shader, as P.createShader takes.
///
/// A vertex kernel always declares two vec4 inputs. Position and Color name the first and
/// second active attribute in declaration order, slots 0 and 1, or are empty. The varying,
/// if any, is slot 0 between the stages and has VaryingSize components, else 0.
///
/// The Uniform arrays list the active uniforms in declaration order: GL type, and offset
/// in 32-bit words, or -1 for a sampler. UniformWords is the size of these in the block, at
/// binding 0 for vertex and 1 for fragment. The fragment sampler is at binding 2. A vertex
/// kernel always declares its block, which ends with a private vec4 after UniformWords: X
/// is the sign of clip-space Y. Otherwise a kernel declares only the bindings it uses.
type Code =
    { Position: string
      Color: string
      Varying: string
      VaryingSize: int
      UniformNames: string[]
      UniformKinds: int[]
      UniformOffsets: int[]
      UniformWords: int
      Kernel: byte[] }

/// Kind is the GL type. Offsets are in words of the stage's block, or -1 if the uniform is
/// not active there or is a sampler.
type UniformEntry =
    { Name: string
      Kind: int
      VertexOffset: int
      FragmentOffset: int }

/// The uniforms of a program, and the float32 bits of each stage's std140 block. Vertex
/// ends with the private vec4 that `orient` sets.
/// TextureUnit is -1 if the program has no sampler.
type Uniforms =
    { Entries: UniformEntry[]
      Vertex: int[]
      Fragment: int[]
      mutable TextureUnit: int }

let private kindMat4 = 0x8B5C
let private kindVec4 = 0x8B52
let private kindSampler = 0x8B5E

let private maxSource = 65536
let private maxSymbols = 64
let private maxName = 255
let private maxDepth = 32
let private maxValues = 2048

/// More than the kernel bytes around the instructions.
let private headerRoom = 256

let private textureBinding = 2

let private endToken = 0
let private nameToken = 1
let private numberToken = 2
let private punctuationToken = 3

// The shape of a value: 1 to 4 float components, or one of these.
let private noShape = 0
let private intShape = 5 // A literal, already converted to float
let private matShape = 16
let private samplerShape = 32

let private localRole = 0
let private attributeRole = 1
let private uniformRole = 2
let private varyingRole = 3
let private outputRole = 4

// Operators, as RGIR encodes them.
let private opAdd = 0
let private opSubtract = 1
let private opMultiply = 2
let private opDivide = 3
let private opMax = 18
let private opDot = 19
let private opNegate = 0
let private opSign = 18
let private opNormalize = 30

let private callDot = 1
let private callMax = 2
let private callNormalize = 3
let private callTexture = 4

type Parser =
    { Source: string
      IsVertex: bool
      mutable Pos: int
      mutable Token: int
      mutable Start: int
      mutable Size: int
      mutable Ok: bool
      mutable FloatPrecision: bool
      // Symbol 0 is the stage's built-in output. Locals follow the globals.
      Names: string[]
      Shapes: int[]
      Roles: int[]
      Writable: bool[]
      // Whether the symbol was read or written.
      Used: bool[]
      // The RGIR value held, or -1 if unassigned or not loaded yet. For a mat4 it is
      // m where column c is value m + 1 + 2 * c.
      Values: int[]
      // Attribute slot or uniform byte offset. Zero while measuring.
      Slots: int[]
      mutable Count: int
      // The shape of the last expression.
      mutable Shape: int
      Output: P.Writer
      mutable Ids: int
      mutable Stores: int
      // Set by assignSlots. UniformBytes excludes the private vec4, and is zero while
      // measuring.
      mutable UniformBytes: int
      mutable UniformCount: int
      mutable Samplers: int
      mutable VaryingSymbol: int }

// ---- Lexer ----

let private isDigit (c: char) : bool = c >= '0' && c <= '9'

let private isLetter (c: char) : bool =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_'

let private isSpace (c: char) : bool =
    let code = int c
    code = 32 || (code >= 9 && code <= 13)

let private isPunctuation (c: char) : bool =
    c = '(' || c = ')' || c = '{' || c = '}' || c = ',' || c = '.'
    || c = ';' || c = '=' || c = '+' || c = '-' || c = '*' || c = '/'

/// Character at an offset from the cursor, or NUL past the end.
let private peek (p: Parser) (offset: int) : char =
    if p.Pos + offset < p.Source.Length then p.Source.[p.Pos + offset] else char 0

let private skipBlank (p: Parser) : unit =
    let mutable skipping = true
    while skipping do
        let c = peek p 0
        if isSpace c then
            p.Pos <- p.Pos + 1
        elif c = '/' && peek p 1 = '/' then
            while p.Pos < p.Source.Length && peek p 0 <> '\n' && peek p 0 <> '\r' do
                p.Pos <- p.Pos + 1
        elif c = '/' && peek p 1 = '*' then
            p.Pos <- p.Pos + 2
            while p.Pos < p.Source.Length && not (peek p 0 = '*' && peek p 1 = '/') do
                p.Pos <- p.Pos + 1
            if p.Pos < p.Source.Length then
                p.Pos <- p.Pos + 2
            else
                p.Ok <- false
                skipping <- false
        else
            skipping <- false

let private skipDigits (p: Parser) : unit =
    while isDigit (peek p 0) do
        p.Pos <- p.Pos + 1

/// Read the next token. After an error there are no more tokens.
let private advance (p: Parser) : unit =
    if p.Ok then skipBlank p
    p.Start <- p.Pos
    p.Token <- endToken
    if p.Ok && p.Pos < p.Source.Length then
        let c = peek p 0
        if isLetter c then
            p.Token <- nameToken
            while isLetter (peek p 0) || isDigit (peek p 0) do
                p.Pos <- p.Pos + 1
        elif isDigit c || (c = '.' && isDigit (peek p 1)) then
            p.Token <- numberToken
            skipDigits p
            if peek p 0 = '.' then
                p.Pos <- p.Pos + 1
                skipDigits p
            // Exponents, hexadecimal and suffixes are not in the subset.
            if isLetter (peek p 0) then p.Ok <- false
        elif isPunctuation c then
            p.Token <- punctuationToken
            p.Pos <- p.Pos + 1
            // "++" and "--" are single tokens, never two signs.
            if (c = '+' || c = '-') && peek p 0 = c then p.Ok <- false
        else
            p.Ok <- false
    p.Size <- p.Pos - p.Start

/// Whether the current token equals text.[start .. start + size - 1].
let private matches (p: Parser) (text: string) (start: int) (size: int) : bool =
    let mutable same = p.Size = size
    let mutable i = 0
    while same && i < size do
        if p.Source.[p.Start + i] <> text.[start + i] then same <- false
        i <- i + 1
    same

let private is (p: Parser) (text: string) : bool = matches p text 0 text.Length

let private expect (p: Parser) (text: string) : unit =
    if is p text then advance p else p.Ok <- false

/// Whether the current token is one of the space-separated words.
let private listed (p: Parser) (words: string) : bool =
    let mutable found = false
    let mutable start = 0
    let mutable i = 0
    while not found && i <= words.Length do
        if i = words.Length || words.[i] = ' ' then
            found <- matches p words start (i - start)
            start <- i + 1
        i <- i + 1
    found

let private isReserved (p: Parser) : bool =
    listed p "attribute const uniform varying break continue do for while if else in out inout float int void bool true false"
    || listed p "lowp mediump highp precision invariant discard return struct sampler2D samplerCube"
    || listed p "mat2 mat3 mat4 vec2 vec3 vec4 ivec2 ivec3 ivec4 bvec2 bvec3 bvec4"
    || listed p "asm class union enum typedef template this packed goto switch default inline noinline volatile public static"
    || listed p "extern external interface flat long short double half fixed unsigned superp input output"
    || listed p "hvec2 hvec3 hvec4 dvec2 dvec3 dvec4 fvec2 fvec3 fvec4 sampler1D sampler3D sampler1DShadow sampler2DShadow"
    || listed p "sampler2DRect sampler3DRect sampler2DRectShadow sizeof cast namespace using"

// ---- Symbols ----

/// Component count of the float type named by the current token, or 0.
let private typeSize (p: Parser) : int =
    if is p "float" then 1
    elif is p "vec2" then 2
    elif is p "vec3" then 3
    elif is p "vec4" then 4
    else 0

let private isPrecision (p: Parser) : bool = listed p "lowp mediump highp"

/// Latest symbol from `first` on that the current token names, or -1.
let private findFrom (p: Parser) (first: int) : int =
    let mutable i = p.Count - 1
    while i >= first && not (is p p.Names.[i]) do
        i <- i - 1
    if i >= first then i else -1

let private find (p: Parser) : int = findFrom p 0

/// The caller checks that there is room.
let private addSymbol (p: Parser) (name: string) (shape: int) (role: int) (writable: bool) : unit =
    let index = p.Count
    p.Names.[index] <- name
    p.Shapes.[index] <- shape
    p.Roles.[index] <- role
    p.Writable.[index] <- writable
    p.Used.[index] <- false
    p.Values.[index] <- -1
    p.Count <- index + 1

/// Whether the current token may name a new symbol in the scope that starts at `first`.
let private isNewName (p: Parser) (first: int) : bool =
    let mutable valid = p.Token = nameToken && p.Count < maxSymbols && p.Size <= maxName
    if valid && p.Size >= 3 && p.Source.[p.Start] = 'g'
       && p.Source.[p.Start + 1] = 'l' && p.Source.[p.Start + 2] = '_' then
        valid <- false
    let mutable i = 1
    while valid && i < p.Size do
        // Names containing "__" are reserved.
        if p.Source.[p.Start + i] = '_' && p.Source.[p.Start + i - 1] = '_' then valid <- false
        i <- i + 1
    valid && not (is p "main") && not (isReserved p) && findFrom p first < 0

// ---- Instructions ----

/// Reject the shader. Returns a placeholder value.
let private fail (p: Parser) : int =
    p.Ok <- false
    p.Shape <- noShape
    0

/// Id of the value that the next instruction defines.
let private define (p: Parser) : int =
    let id = p.Ids
    if id >= maxValues then p.Ok <- false
    p.Ids <- id + 1
    id

let private floatType (w: P.Writer) (size: int) : unit =
    if size = 1 then P.scalar w else P.vec w size

let private emitConstant (p: Parser) (bits: int) : int =
    let id = define p
    P.constant p.Output id bits
    id

let private emitUnary (p: Parser) (op: int) (size: int) (x: int) : int =
    let id = define p
    let w : P.Writer = p.Output
    P.u8 w 2
    P.u32 w id
    floatType w size
    P.u8 w op
    P.u32 w x
    id

/// On two operands of `operands` components, giving `size` components.
let private emitOther (p: Parser) (op: int) (size: int) (a: int) (b: int) : int =
    let id = define p
    let w : P.Writer = p.Output
    P.u8 w 1
    P.u32 w id
    floatType w size
    P.u8 w op
    P.u32 w a
    P.u32 w b
    id

let private emitBinary (p: Parser) (op: int) (size: int) (a: int) (b: int) : int =
    if op = opAdd then
        let id = define p
        P.add p.Output id size a b
        id
    elif op = opMultiply then
        let id = define p
        P.multiply p.Output id size a b
        id
    elif op = opDivide then
        let id = define p
        P.divide p.Output id size a b
        id
    else
        emitOther p op size a b

/// One component of a value of `size` components.
let private emitLane (p: Parser) (value: int) (size: int) (lane: int) : int =
    if size = 1 then
        value
    else
        let id = define p
        P.extract p.Output id value lane
        id

/// A value of the first `size` scalars.
let private emitCompose (p: Parser) (lanes: int[]) (size: int) : int =
    if size = 1 then
        lanes.[0]
    else
        let id = define p
        let w : P.Writer = p.Output
        P.u8 w 5
        P.u32 w id
        P.vec w size
        P.u32 w size
        let mutable i = 0
        while i < size do
            P.u32 w lanes.[i]
            i <- i + 1
        id

/// Repeat a scalar.
let private emitSplat (p: Parser) (value: int) (size: int) : int =
    let lanes : int[] = Array.zeroCreate 4
    let mutable i = 0
    while i < 4 do
        lanes.[i] <- value
        i <- i + 1
    emitCompose p lanes size

/// Load a vec4 at a byte offset in the stage's uniform block. Defines two values, of which
/// the second is the vec4.
let private emitUniform (p: Parser) (offset: int) : int =
    let w : P.Writer = p.Output
    let at = define p
    P.u8 w 0
    P.u32 w at
    P.u8 w 0
    P.u8 w 1 // i32
    P.u8 w 1
    P.u32 w offset
    let id = define p
    P.u8 w 15
    P.u32 w id
    P.vec w 4
    P.u32 w 0 // Set
    P.u32 w (if p.IsVertex then 0 else 1)
    P.u32 w at
    id

let private emitSample (p: Parser) (uv: int) : int =
    let id = define p
    let w : P.Writer = p.Output
    P.u8 w 18
    P.u32 w id
    P.vec w 4
    P.u32 w textureBinding
    P.u32 w uv
    id

/// Matrix times vector: the sum of each column times the vector's component.
let private emitTransform (p: Parser) (matrix: int) (vector: int) : int =
    let mutable sum = 0
    let mutable column = 0
    while column < 4 do
        let factor = emitSplat p (emitLane p vector 4 column) 4
        let product = emitBinary p opMultiply 4 (matrix + 1 + 2 * column) factor
        sum <- (if column = 0 then product else emitBinary p opAdd 4 sum product)
        column <- column + 1
    sum

// ---- Expressions ----

/// Load a symbol that is not assigned by the shader.
let private loadSymbol (p: Parser) (index: int) : int =
    let role = p.Roles.[index]
    let shape = p.Shapes.[index]
    if role = attributeRole then
        // Vertex fetch always gives a vec4.
        let whole = define p
        P.loadInput p.Output whole 4 p.Slots.[index]
        if shape = 4 then
            whole
        else
            let lanes : int[] = Array.zeroCreate 4
            let mutable i = 0
            while i < shape do
                lanes.[i] <- emitLane p whole 4 i
                i <- i + 1
            emitCompose p lanes shape
    elif role = varyingRole then
        let id = define p
        P.loadInput p.Output id shape 0
        id
    elif shape = matShape then
        // Each column takes two values, and the second is the column.
        let first = p.Ids
        let mutable last = 0
        let mutable column = 0
        while column < 4 do
            last <- emitUniform p (p.Slots.[index] + 16 * column)
            column <- column + 1
        first
    elif shape = samplerShape then
        0
    else
        emitUniform p p.Slots.[index]

/// The value of a symbol. Nothing branches, so one load serves the whole shader.
let private readSymbol (p: Parser) (index: int) : int =
    if p.Values.[index] < 0 && p.Writable.[index] then
        fail p // Unassigned
    else
        if p.Values.[index] < 0 then p.Values.[index] <- loadSymbol p index
        p.Used.[index] <- true
        p.Shape <- p.Shapes.[index]
        p.Values.[index]

/// The current number token, as a float constant.
let private literal (p: Parser) : int =
    let mutable mantissa = 0L
    let mutable places = 0
    let mutable dot = false
    let mutable i = 0
    while i < p.Size do
        let c = p.Source.[p.Start + i]
        if c = '.' then
            dot <- true
        else
            let digit = int c - int '0'
            // Keep 11 significant digits, which is far more than float32 resolves.
            let full = mantissa >= 10000000000L
            if not full && (not dot || places < 16) then
                mantissa <- mantissa * 10L + int64 digit
                if dot then places <- places + 1
            elif not dot || (digit <> 0 && not full) then
                p.Ok <- false // Too large or too small
        i <- i + 1
    // Reject octal integers and integers that could overflow.
    if not dot && p.Size > 1 && (p.Source.[p.Start] = '0' || p.Size > 9) then p.Ok <- false
    // Divide by 5^places here and by 2^places in the exponent, as P.ratio needs both of
    // its arguments below 2^38. The result is at least 1e-16, so it stays normal.
    let mutable scale = 1L
    i <- 0
    while i < places do
        scale <- scale * 5L
        i <- i + 1
    let bits = if mantissa = 0L then 0 else P.ratio mantissa scale - (places <<< 23)
    p.Shape <- (if dot then 1 else intShape)
    emitConstant p bits

let private isFloat (shape: int) : bool = shape >= 1 && shape <= 4

/// Apply an operator componentwise, repeating a scalar operand to match a vector.
let private arithmetic (p: Parser) (op: int) (left: int) (leftShape: int) (right: int) (rightShape: int) : int =
    if op = opMultiply && leftShape = matShape && rightShape = 4 then
        p.Shape <- 4
        emitTransform p left right
    elif not (isFloat leftShape) || not (isFloat rightShape)
         || (leftShape <> rightShape && leftShape <> 1 && rightShape <> 1) then
        fail p
    else
        let size = if leftShape > rightShape then leftShape else rightShape
        let a = if leftShape < size then emitSplat p left size else left
        let b = if rightShape < size then emitSplat p right size else right
        p.Shape <- size
        emitBinary p op size a b

/// Function named by the current token, or 0.
let private builtinCall (p: Parser) : int =
    if is p "dot" then callDot
    elif is p "max" then callMax
    elif is p "normalize" then callNormalize
    elif is p "texture2D" then callTexture
    else 0

let private call (p: Parser) (callee: int) (left: int) (leftShape: int) (right: int) (rightShape: int) : int =
    if callee = callTexture then
        if p.IsVertex || leftShape <> samplerShape || rightShape <> 2 then
            fail p
        else
            p.Shape <- 4
            emitSample p right
    elif not (isFloat leftShape) then
        fail p
    elif callee = callNormalize then
        p.Shape <- leftShape
        emitUnary p (if leftShape = 1 then opSign else opNormalize) leftShape left
    elif callee = callMax then
        // Only the second argument may be a scalar beside a vector.
        if rightShape <> leftShape && rightShape <> 1 then fail p
        else arithmetic p opMax left leftShape right rightShape
    elif rightShape <> leftShape then
        fail p
    else
        p.Shape <- 1
        if leftShape = 1 then emitBinary p opMultiply 1 left right
        else emitOther p opDot 1 left right

/// Select the components that the current token names.
let private swizzle (p: Parser) (value: int) (shape: int) : int =
    if p.Token <> nameToken || p.Size > 4 || shape < 2 || shape > 4 then
        fail p
    else
        let letters = "xyzwrgbastpq"
        let lanes : int[] = Array.zeroCreate 4
        let mutable family = -1
        let mutable i = 0
        while p.Ok && i < p.Size do
            let mutable at = 0
            while at < letters.Length && letters.[at] <> p.Source.[p.Start + i] do
                at <- at + 1
            let lane = at &&& 3
            // The components must exist and be from one naming set.
            if at = letters.Length || lane >= shape || (i > 0 && (at >>> 2) <> family) then
                p.Ok <- false
            else
                family <- at >>> 2
                lanes.[i] <- emitLane p value shape lane
            i <- i + 1
        if p.Ok then
            p.Shape <- p.Size
            emitCompose p lanes p.Size
        else
            fail p

/// Precedence of the current token as an infix operator, or 0.
let private precedence (p: Parser) : int =
    if is p "+" || is p "-" then 1
    elif is p "*" || is p "/" then 2
    else 0

let private infix (p: Parser) : int =
    if is p "+" then opAdd
    elif is p "-" then opSubtract
    elif is p "*" then opMultiply
    else opDivide

/// Parse an expression of operators that bind at least as tightly as `minimum`: 1 for all
/// of them, 3 for none. Returns its value and sets p.Shape.
let rec expression (p: Parser) (depth: int) (minimum: int) : int =
    if depth > maxDepth || not p.Ok then
        fail p
    else
        let size = typeSize p
        // Variables hide functions.
        let symbol = find p
        let callee = if symbol < 0 then builtinCall p else 0
        let mutable value = 0
        if p.Token = numberToken then
            value <- literal p
            advance p
        elif is p "+" || is p "-" then
            let mutable negative = false
            while is p "+" || is p "-" do
                if is p "-" then negative <- not negative
                advance p
            value <- expression p (depth + 1) 3
            if not (isFloat p.Shape) && p.Shape <> intShape then
                value <- fail p
            elif negative then
                value <- emitUnary p opNegate (if p.Shape = intShape then 1 else p.Shape) value
        elif is p "(" then
            advance p
            value <- expression p (depth + 1) 1
            expect p ")"
        elif size > 0 then
            advance p
            expect p "("
            let lanes : int[] = Array.zeroCreate 4
            let mutable filled = 0
            let mutable arguments = 0
            let mutable scalar = false
            let mutable more = true
            while p.Ok && more do
                let argument = expression p (depth + 1) 1
                let width = if p.Shape = intShape then 1 else p.Shape
                // An argument that contributes no component is an error.
                if not (isFloat width) || filled = size then p.Ok <- false
                scalar <- width = 1
                arguments <- arguments + 1
                let mutable i = 0
                while p.Ok && i < width && filled < size do
                    lanes.[filled] <- emitLane p argument width i
                    filled <- filled + 1
                    i <- i + 1
                more <- is p ","
                if more then advance p
            expect p ")"
            if arguments = 1 && scalar then
                while filled < size do
                    lanes.[filled] <- lanes.[0]
                    filled <- filled + 1
            if not p.Ok || filled <> size then
                value <- fail p
            else
                value <- emitCompose p lanes size
                p.Shape <- size
        elif callee > 0 then
            advance p
            expect p "("
            let left = expression p (depth + 1) 1
            let leftShape = p.Shape
            let mutable right = 0
            let mutable rightShape = noShape
            if callee <> callNormalize then
                expect p ","
                right <- expression p (depth + 1) 1
                rightShape <- p.Shape
            expect p ")"
            value <- call p callee left leftShape right rightShape
        elif symbol >= 0 then
            value <- readSymbol p symbol
            advance p
        else
            value <- fail p
        while p.Ok && is p "." do
            let shape = p.Shape
            advance p
            value <- swizzle p value shape
            advance p
        while p.Ok && precedence p >= minimum do
            let op = infix p
            let level = precedence p
            let shape = p.Shape
            advance p
            let right = expression p (depth + 1) (level + 1)
            value <- arithmetic p op value shape right p.Shape
        if p.Ok then value else fail p

// ---- Global declarations and main ----

let private parsePrecision (p: Parser) : unit =
    advance p
    if isPrecision p then advance p else p.Ok <- false
    if is p "float" then p.FloatPrecision <- true
    if listed p "float int sampler2D samplerCube" then advance p else p.Ok <- false
    expect p ";"

let private parseDeclaration (p: Parser) (role: int) : unit =
    advance p
    let qualified = isPrecision p
    if qualified then advance p
    let shape =
        if is p "mat4" then matShape
        elif is p "sampler2D" then samplerShape
        else typeSize p
    let valid =
        if role = attributeRole then isFloat shape
        elif role = varyingRole then shape >= 2 && shape <= 4
        else shape = 4 || shape = matShape || shape = samplerShape
    // Fragment shaders have no default float precision.
    if not valid || (shape <> samplerShape && not qualified && not p.FloatPrecision) then p.Ok <- false
    advance p
    let mutable more = true
    while p.Ok && more do
        if isNewName p 0 then
            addSymbol p (p.Source.Substring(p.Start, p.Size)) shape role (p.IsVertex && role = varyingRole)
            advance p
        else
            p.Ok <- false
        more <- is p ","
        if more then advance p
    expect p ";"

/// Declare local variables of the type named by the current token.
let private parseLocals (p: Parser) (first: int) (shape: int) : unit =
    advance p
    let mutable more = true
    while p.Ok && more do
        if isNewName p first then
            let name = p.Source.Substring(p.Start, p.Size)
            advance p
            let mutable value = -1
            // The name is not in scope in its own initializer.
            if is p "=" then
                advance p
                value <- expression p 0 1
                if p.Shape <> shape then p.Ok <- false
            addSymbol p name shape localRole true
            p.Values.[p.Count - 1] <- value
        else
            p.Ok <- false
        more <- is p ","
        if more then advance p

let private parseAssignment (p: Parser) : unit =
    let index = find p
    if index < 0 || not p.Writable.[index] then
        p.Ok <- false
    else
        advance p
        expect p "="
        let value = expression p 0 1
        if p.Shape <> p.Shapes.[index] then p.Ok <- false
        p.Values.[index] <- value
        p.Used.[index] <- true

let private parseMain (p: Parser) : unit =
    advance p
    expect p "main"
    expect p "("
    if is p "void" then advance p
    expect p ")"
    expect p "{"
    let globals = p.Count
    while p.Ok && not (is p "}") do
        if not (is p ";") then
            let qualified = isPrecision p
            if qualified then advance p
            let shape = typeSize p
            if shape > 0 then
                if not qualified && not p.FloatPrecision then p.Ok <- false
                parseLocals p globals shape
            elif qualified then
                p.Ok <- false
            else
                parseAssignment p
        expect p ";"
    expect p "}"
    p.Count <- globals

// ---- Kernels ----

/// Convert the position from GL clip space (y up, z in -w..w) to the renderer's (y times the
/// private uniform's sign, z in 0..w), and store it and the varying.
let private storeVertex (p: Parser) : unit =
    let position = p.Values.[0]
    let x = emitLane p position 4 0
    let y = emitLane p position 4 1
    let z = emitLane p position 4 2
    let w = emitLane p position 4 3
    let lanes : int[] = Array.zeroCreate 4
    lanes.[0] <- x
    let sign = emitLane p (emitUniform p p.UniformBytes) 4 0
    lanes.[1] <- emitBinary p opMultiply 1 y sign
    let sum = emitBinary p opAdd 1 z w
    let half = emitConstant p (P.ratio 1L 2L)
    lanes.[2] <- emitBinary p opMultiply 1 sum half
    lanes.[3] <- w
    let converted = emitCompose p lanes 4
    P.storePosition p.Output converted
    p.Stores <- p.Stores + 1
    let mutable i = 1
    while i < p.Count do
        if p.Roles.[i] = varyingRole && p.Used.[i] then
            P.storeOutput p.Output 0 p.Values.[i]
            p.Stores <- p.Stores + 1
        i <- i + 1

/// Parse the source and write its instructions, except for the final return.
let private translate (p: Parser) : unit =
    addSymbol p (if p.IsVertex then "gl_Position" else "gl_FragColor") 4 outputRole true
    advance p
    let mutable hasMain = false
    while p.Ok && p.Token <> endToken do
        if is p "precision" then
            parsePrecision p
        elif is p "varying" then
            parseDeclaration p varyingRole
        elif is p "uniform" then
            parseDeclaration p uniformRole
        elif p.IsVertex && is p "attribute" then
            parseDeclaration p attributeRole
        elif is p "void" && not hasMain then
            hasMain <- true
            parseMain p
        else
            p.Ok <- false
    if not hasMain || p.Values.[0] < 0 then p.Ok <- false
    if p.Ok then
        if p.IsVertex then
            storeVertex p
        else
            P.storeOutput p.Output 0 p.Values.[0]
            p.Stores <- p.Stores + 1

let private newParser (vertex: bool) (source: string) (slots: int[]) (output: P.Writer) : Parser =
    let p : Parser =
        { Source = source
          IsVertex = vertex
          Pos = 0
          Token = endToken
          Start = 0
          Size = 0
          Ok = true
          FloatPrecision = vertex
          Names = Array.zeroCreate maxSymbols
          Shapes = Array.zeroCreate maxSymbols
          Roles = Array.zeroCreate maxSymbols
          Writable = Array.zeroCreate maxSymbols
          Used = Array.zeroCreate maxSymbols
          Values = Array.zeroCreate maxSymbols
          Slots = slots
          Count = 0
          Shape = noShape
          Output = output
          Ids = 0
          Stores = 0
          UniformBytes = 0
          UniformCount = 0
          Samplers = 0
          VaryingSymbol = -1 }
    p

/// Place the active attributes and uniforms in declaration order. Returns whether the
/// active resources are within the limits.
let private assignSlots (p: Parser) : bool =
    let mutable attributes = 0
    let mutable varyings = 0
    let mutable i = 1
    while i < p.Count do
        if p.Used.[i] then
            let role = p.Roles.[i]
            if role = attributeRole then
                p.Slots.[i] <- attributes
                attributes <- attributes + 1
            elif role = varyingRole then
                p.VaryingSymbol <- i
                varyings <- varyings + 1
            elif role = uniformRole then
                p.UniformCount <- p.UniformCount + 1
                if p.Shapes.[i] = samplerShape then
                    p.Samplers <- p.Samplers + 1
                else
                    // std140 aligns both types to 16 bytes, and both fill their last 16.
                    p.Slots.[i] <- p.UniformBytes
                    p.UniformBytes <- p.UniformBytes + (if p.Shapes.[i] = matShape then 64 else 16)
        i <- i + 1
    attributes <= 2 && varyings <= 1 && p.Samplers <= 1

/// Write a kernel up to its instructions, from the measured translation. Returns the start.
let private beginKernel (w: P.Writer) (p: Parser) : int =
    let start = P.beginShader w 0L (if p.IsVertex then P.StageVertex else P.StageFragment)
    if p.IsVertex then
        P.u32 w 2 // Inputs
        P.slot w 0 4
        P.slot w 1 4
    // The varying is a vertex output or a fragment input.
    if p.VaryingSymbol >= 0 then
        P.u32 w 1
        P.slot w 0 p.Shapes.[p.VaryingSymbol]
    else
        P.u32 w 0
    if not p.IsVertex then
        P.u32 w 1 // Outputs
        P.slot w 0 4
    if p.IsVertex || p.UniformBytes > 0 then
        P.u32 w 1
        P.u32 w 0 // Set
        P.u32 w (if p.IsVertex then 0 else 1)
        P.u8 w 1 // vec4<u32>
        P.u8 w 2
        P.u8 w 4
        P.u32 w 0 // No name
    else
        P.u32 w 0
    P.u32 w 0 // Buffers
    if p.Samplers > 0 then
        P.u32 w 1
        P.u32 w textureBinding
        P.u32 w 0 // No name
    else
        P.u32 w 0
    P.u32 w p.Ids
    P.u32 w 0 // Shared bytes
    P.u32 w (p.Ids + p.Stores + 1) // With the return
    start

/// Name of the active attribute in a slot, or empty.
let private attributeName (p: Parser) (slot: int) : string =
    let mutable name = ""
    let mutable i = 1
    while i < p.Count do
        if p.Used.[i] && p.Roles.[i] = attributeRole && p.Slots.[i] = slot then name <- p.Names.[i]
        i <- i + 1
    name

let private reflect (p: Parser) (kernel: byte[]) : Code =
    let names : string[] = Array.zeroCreate p.UniformCount
    let kinds : int[] = Array.zeroCreate p.UniformCount
    let offsets : int[] = Array.zeroCreate p.UniformCount
    let mutable count = 0
    let mutable i = 1
    while i < p.Count do
        if p.Used.[i] && p.Roles.[i] = uniformRole then
            let shape = p.Shapes.[i]
            names.[count] <- p.Names.[i]
            kinds.[count] <-
                (if shape = matShape then kindMat4
                 elif shape = samplerShape then kindSampler
                 else kindVec4)
            offsets.[count] <- (if shape = samplerShape then -1 else p.Slots.[i] / 4)
            count <- count + 1
        i <- i + 1
    let varying = p.VaryingSymbol
    let code : Code =
        { Position = attributeName p 0
          Color = attributeName p 1
          Varying = (if varying >= 0 then p.Names.[varying] else "")
          VaryingSize = (if varying >= 0 then p.Shapes.[varying] else 0)
          UniformNames = names
          UniformKinds = kinds
          UniformOffsets = offsets
          UniformWords = p.UniformBytes / 4
          Kernel = kernel }
    code

let compile (vertex: bool) (source: string) : Code option =
    if source.Length > maxSource then
        None
    else
        let nothing : byte[] = Array.zeroCreate 0
        let slots : int[] = Array.zeroCreate maxSymbols
        let measured : Parser = newParser vertex source slots (P.newWriter nothing)
        translate measured
        if not measured.Ok || not (assignSlots measured) then
            None
        else
            let data : byte[] = Array.zeroCreate (measured.Output.At + headerRoom)
            let w : P.Writer = P.newWriter data
            let start = beginKernel w measured
            let written : Parser = newParser vertex source slots w
            written.UniformBytes <- measured.UniformBytes
            translate written
            P.endShader w start
            if not written.Ok || written.Ids <> measured.Ids || w.At > data.Length then
                None
            else
                // Leave out the length before the kernel and the label after it.
                let kernel : byte[] = Array.sub data (start + 4) (w.At - 4 - (start + 4))
                Some (reflect measured kernel)

// ---- Linking ----

/// Index of an active uniform, or -1.
let private uniformIndex (code: Code) (name: string) : int =
    let mutable index = -1
    let mutable i = 0
    while index < 0 && i < code.UniformNames.Length do
        if code.UniformNames.[i] = name then index <- i
        i <- i + 1
    index

/// Set the sign of clip-space Y: +1 for a framebuffer object, whose row 0 is the bottom, or
/// -1 for the default surface.
let orient (uniforms: Uniforms) (framebuffer: bool) : unit =
    let one = P.ratio 1L 1L
    uniforms.Vertex.[uniforms.Vertex.Length - 4] <- (if framebuffer then one else one ||| (1 <<< 31))

/// Merge the active uniforms of both stages, vertex first. None if a name has two types.
/// The orientation starts as the default surface's.
let linkUniforms (vertex: Code) (fragment: Code) : Uniforms option =
    let shared = vertex.UniformNames.Length
    let mutable count = shared
    let mutable valid = true
    let mutable textureUnit = -1
    let mutable i = 0
    while i < fragment.UniformNames.Length do
        let other = uniformIndex vertex fragment.UniformNames.[i]
        if other < 0 then count <- count + 1
        elif vertex.UniformKinds.[other] <> fragment.UniformKinds.[i] then valid <- false
        // Only fragment shaders can sample.
        if fragment.UniformKinds.[i] = kindSampler then textureUnit <- 0
        i <- i + 1
    if not valid then
        None
    else
        let entries : UniformEntry[] = Array.zeroCreate count
        i <- 0
        while i < shared do
            let other = uniformIndex fragment vertex.UniformNames.[i]
            let entry : UniformEntry =
                { Name = vertex.UniformNames.[i]
                  Kind = vertex.UniformKinds.[i]
                  VertexOffset = vertex.UniformOffsets.[i]
                  FragmentOffset = (if other < 0 then -1 else fragment.UniformOffsets.[other]) }
            entries.[i] <- entry
            i <- i + 1
        let mutable next = shared
        i <- 0
        while i < fragment.UniformNames.Length do
            if uniformIndex vertex fragment.UniformNames.[i] < 0 then
                let entry : UniformEntry =
                    { Name = fragment.UniformNames.[i]
                      Kind = fragment.UniformKinds.[i]
                      VertexOffset = -1
                      FragmentOffset = fragment.UniformOffsets.[i] }
                entries.[next] <- entry
                next <- next + 1
            i <- i + 1
        let vertexWords : int[] = Array.zeroCreate (vertex.UniformWords + 4)
        let fragmentWords : int[] = Array.zeroCreate fragment.UniformWords
        let uniforms : Uniforms =
            { Entries = entries
              Vertex = vertexWords
              Fragment = fragmentWords
              TextureUnit = textureUnit }
        orient uniforms false
        Some uniforms
