/// Admission checks in front of Gpu.SpirVReader, which does all of the lowering. The reader
/// trusts its input: it recurses through types, ignores what it does not know, and checks
/// no operand types. So only a small typed subset gets through: one vertex or fragment
/// entry point with one basic block, over 32-bit scalars and vectors. That is what
/// Gpu.SpirV.emit writes for kernels without control flow or resources.
///
/// Some valid SPIR-V is refused only because the reader would lower it wrongly without an
/// error. Those places are marked "Reader:".
///
/// SPIR-V already follows the devices' +Y down convention, so nothing is flipped here.
module SpirV

open System
open System.Buffers.Binary
open System.Collections.Generic
open Gpu.Ir

[<Literal>]
let private MinBytes = 20 // The header
[<Literal>]
let private MaxBytes = 4096
[<Literal>]
let private MaxIdBound = 4096u
[<Literal>]
let private MaxLocations = 32u

// Storage classes.
[<Literal>]
let private Input = 1u
[<Literal>]
let private Output = 3u
[<Literal>]
let private Function = 7u

/// The admitted types. Each is built from types defined before it, so none is recursive,
/// and the deepest is a pointer to the position block.
[<RequireQualifiedAccess>]
type private Ty =
    | Void
    | Bool
    | Int
    | Uint
    | Float
    | Vec of Ty * int
    /// gl_PerVertex with Position as its only member.
    | PositionBlock
    | Ptr of storage: uint32 * Ty
    /// void()
    | EntryFn

[<RequireQualifiedAccess>]
type private Def =
    | Type of Ty
    /// bits is set for integers only, which can be access chain indices.
    | Constant of Ty * bits: uint32 option
    | Value of Ty
    | GlslSet
    /// The function or its label. Neither can be an operand.
    | Code

exception private Rejected of string

let private reject (message: string) : 'a = raise (Rejected message)

let private element ty =
    match ty with
    | Ty.Vec(e, _) -> e
    | other -> other

let private width ty =
    match ty with
    | Ty.Vec(_, n) -> n
    | _ -> 1

/// A scalar or vector.
let private isData ty =
    match element ty with
    | Ty.Bool | Ty.Int | Ty.Uint | Ty.Float -> true
    | _ -> false

let private isFloatVec ty = width ty > 1 && element ty = Ty.Float

let private float4 = Ty.Vec(Ty.Float, 4)
let private integers = [ Ty.Int; Ty.Uint ]

/// Splits everything after the header into opcodes and operands.
let private frame (words: uint32[]) : (uint32 * uint32 list)[] =
    let instructions = ResizeArray<uint32 * uint32 list>()
    let mutable at = 5
    while at < words.Length do
        let count = int (words.[at] >>> 16)
        if count = 0 || count > words.Length - at then reject "bad instruction length"
        instructions.Add((words.[at] &&& 0xFFFFu, List.ofArray (Array.sub words (at + 1) (count - 1))))
        at <- at + count
    instructions.ToArray()

/// Reads a literal string and returns the operands after it.
let private readString (operands: uint32 list) : string * uint32 list =
    let words = Array.ofList operands
    let bytes = Array.init (words.Length * 4) (fun i -> byte ((words.[i / 4] >>> (8 * (i % 4))) &&& 0xFFu))
    let length = System.Array.IndexOf(bytes, 0uy)
    if length < 0 then reject "unterminated string"
    let used = length / 4 + 1
    if bytes.[length .. used * 4 - 1] |> Array.exists (fun b -> b <> 0uy) then reject "string padding is not zero"
    if not (System.Text.Unicode.Utf8.IsValid(ReadOnlySpan<byte>(bytes, 0, length))) then reject "string is not UTF-8"
    System.Text.Encoding.UTF8.GetString(bytes, 0, length), List.skip used operands

/// The module layout's order. Rejects every opcode that is not admitted before the function,
/// including debug information, arrays, matrices, images and specialization constants.
let private section (op: uint32) : int =
    match op with
    | 17u -> 0 // OpCapability
    | 11u -> 1 // OpExtInstImport
    | 14u -> 2 // OpMemoryModel
    | 15u -> 3 // OpEntryPoint
    | 16u -> 4 // OpExecutionMode
    | 71u | 72u -> 5 // OpDecorate, OpMemberDecorate
    | 19u | 20u | 21u | 22u | 23u | 30u | 32u | 33u // Void, Bool, Int, Float, Vector, Struct, Pointer, Function
    | 41u | 42u | 43u | 44u // OpConstantTrue, False, OpConstant, OpConstantComposite
    | 59u -> 6 // OpVariable
    | _ -> reject ("unsupported global opcode " + string op)

/// Checks the whole module and returns its declared stage and entry point name.
let private admit (words: uint32[]) : Stage * string =
    if words.[0] <> 0x07230203u then reject "bad magic"
    let minor = (words.[1] >>> 8) &&& 0xFFu
    if words.[1] <> (0x00010000u ||| (minor <<< 8)) || minor > 5u then reject "version is not 1.0 to 1.5"
    let bound = words.[3]
    if bound = 0u || bound > MaxIdBound then reject "ID bound out of range"
    if words.[4] <> 0u then reject "nonzero schema"

    let instructions = frame words
    let all op = instructions |> Array.filter (fun (o, _) -> o = op) |> Array.map snd
    let single op what =
        match all op with
        | [| operands |] -> operands
        | _ -> reject ("expected exactly one " + what)

    if single 17u "OpCapability" <> [ 1u ] then reject "capability is not Shader"
    if single 14u "OpMemoryModel" <> [ 0u; 1u ] then reject "memory model is not Logical GLSL450"
    let stage, entry, (name, interfaceIds) =
        match single 15u "OpEntryPoint" with
        | 0u :: fn :: rest -> Stage.Vertex, fn, readString rest
        | 4u :: fn :: rest -> Stage.Fragment, fn, readString rest
        | _ -> reject "entry point is not Vertex or Fragment"
    if name = "" then reject "empty entry point name"
    // OriginUpperLeft, for fragment shaders only.
    let modes = if stage = Stage.Fragment then [| [ entry; 7u ] |] else [||]
    if all 16u <> modes then reject "unsupported or missing execution mode"
    single 54u "OpFunction" |> ignore

    // Every ID is defined once, before its first use. Only the entry point, its interface
    // and decorations refer forward, and all of those are resolved below.
    let defs = Dictionary<uint32, Def>()
    let define id def =
        if id = 0u || id >= bound || not (defs.TryAdd(id, def)) then reject ("invalid or duplicate ID " + string id)
    let typeOf id =
        match defs.TryGetValue id with
        | true, Def.Type ty -> ty
        | _ -> reject ("undefined type " + string id)
    let valueOf id =
        match defs.TryGetValue id with
        | true, Def.Constant(ty, _)
        | true, Def.Value ty -> ty
        | _ -> reject ("undefined value " + string id)
    let isConstant id =
        match defs.TryGetValue id with
        | true, Def.Constant _ -> true
        | _ -> false
    /// Reader: a dynamic index into an input or output would be dropped.
    let isIndexBelow limit id =
        match defs.TryGetValue id with
        | true, Def.Constant(_, Some bits) -> bits < uint32 limit
        | _ -> false

    // Decorations are taken by the definition they apply to. Any that are left over, or
    // that the definition does not expect, reject the module.
    let decorations = Dictionary<uint32, (uint32 * uint32 list) list>()
    let decorate op target operands =
        let earlier =
            match decorations.TryGetValue target with
            | true, found -> found
            | _ -> []
        decorations.[target] <- (op, operands) :: earlier
    let takeDecorations id =
        match decorations.TryGetValue id with
        | true, found ->
            decorations.Remove id |> ignore
            List.sort found
        | _ -> []

    let builtinType storage builtin =
        match stage, storage, builtin with
        | Stage.Vertex, Input, (42u | 43u) -> Some Ty.Int // VertexIndex, InstanceIndex
        | Stage.Vertex, Output, 0u -> Some float4 // Position
        | Stage.Fragment, Input, 15u -> Some float4 // FragCoord
        | Stage.Fragment, Input, 17u -> Some Ty.Bool // FrontFacing
        | Stage.Fragment, Output, 22u -> Some Ty.Float // FragDepth
        | _ -> Option.None

    let globals = HashSet<uint32>()
    let slots = HashSet<struct (uint32 * bool * uint32)>()
    /// Reader: a missing location would become 0, a repeated one would be merged, and other
    /// interface decorations would be ignored.
    let defineGlobal pointer id storage =
        match typeOf pointer with
        | Ty.Ptr(s, pointee) when s = storage && (storage = Input || storage = Output) ->
            let numeric = isData pointee && element pointee <> Ty.Bool
            let flat = stage = Stage.Fragment && storage = Input && element pointee <> Ty.Float
            let struct (isBuiltin, number) =
                match takeDecorations id with
                | [] when pointee = Ty.PositionBlock && stage = Stage.Vertex -> struct (true, 0u)
                | [ (71u, [ 11u; builtin ]) ] when builtinType storage builtin = Some pointee -> struct (true, builtin)
                | [ (71u, [ 30u; location ]) ] when numeric && not flat && location < MaxLocations ->
                    struct (false, location)
                | [ (71u, [ 14u ]); (71u, [ 30u; location ]) ] when numeric && flat && location < MaxLocations ->
                    struct (false, location)
                | _ -> reject ("unsupported interface variable " + string id)
            if not (slots.Add(struct (storage, isBuiltin, number))) then reject "repeated location or builtin"
            define id (Def.Value(Ty.Ptr(storage, pointee)))
            globals.Add id |> ignore
        | _ -> reject ("unsupported global variable " + string id)

    let declare (op: uint32, operands: uint32 list) =
        match op, operands with
        | (14u | 15u | 16u | 17u), _ -> () // Checked above.
        | 11u, id :: text when readString text = ("GLSL.std.450", []) && not (defs.ContainsValue Def.GlslSet) ->
            define id Def.GlslSet
        | (71u | 72u), target :: rest -> decorate op target rest
        | 19u, [ id ] -> define id (Def.Type Ty.Void)
        | 20u, [ id ] -> define id (Def.Type Ty.Bool)
        | 21u, [ id; 32u; 0u ] -> define id (Def.Type Ty.Uint)
        | 21u, [ id; 32u; 1u ] -> define id (Def.Type Ty.Int)
        | 22u, [ id; 32u ] -> define id (Def.Type Ty.Float)
        | 23u, [ id; e; n ] when n >= 2u && n <= 4u && isData (typeOf e) && width (typeOf e) = 1 ->
            define id (Def.Type(Ty.Vec(typeOf e, int n)))
        // Block, with member 0 as BuiltIn Position.
        | 30u, [ id; m ] when typeOf m = float4 && takeDecorations id = [ (71u, [ 2u ]); (72u, [ 0u; 11u; 0u ]) ] ->
            define id (Def.Type Ty.PositionBlock)
        | 32u, [ id; ((Input | Output | Function) as storage); p ] when
            isData (typeOf p) || (storage = Output && typeOf p = Ty.PositionBlock) ->
            define id (Def.Type(Ty.Ptr(storage, typeOf p)))
        | 33u, [ id; result ] when typeOf result = Ty.Void -> define id (Def.Type Ty.EntryFn)
        | (41u | 42u), [ ty; id ] when typeOf ty = Ty.Bool -> define id (Def.Constant(Ty.Bool, Option.None))
        | 43u, [ ty; id; bits ] when List.contains (typeOf ty) integers ->
            define id (Def.Constant(typeOf ty, Some bits))
        | 43u, [ ty; id; _ ] when typeOf ty = Ty.Float -> define id (Def.Constant(Ty.Float, Option.None))
        | 44u, ty :: id :: members when
            width (typeOf ty) > 1
            && members.Length = width (typeOf ty)
            && members |> List.forall (fun m -> isConstant m && valueOf m = element (typeOf ty)) ->
            define id (Def.Constant(typeOf ty, Option.None))
        | 59u, [ pointer; id; storage ] -> defineGlobal pointer id storage
        | _ -> reject ("malformed or unsupported global opcode " + string op)

    /// Every operand has the result's type, over one of the allowed scalars.
    let same result allowed operands =
        List.contains (element result) allowed && operands |> List.forall (fun x -> valueOf x = result)

    /// Reader: RoundEven would become Round, so it is refused with the unknown instructions.
    let glsl (instruction: uint32) result operands =
        match instruction, operands with
        // Round, Trunc, FAbs, FSign, Floor, Ceil, Fract, Radians, Degrees
        | (1u | 3u | 4u | 6u | 8u | 9u | 10u | 11u | 12u), [ _ ]
        // Sin, Cos, Tan, Asin, Acos, Atan, Exp, Log, Exp2, Log2, Sqrt, InverseSqrt
        | (13u | 14u | 15u | 16u | 17u | 18u | 27u | 28u | 29u | 30u | 31u | 32u), [ _ ]
        | (25u | 26u | 37u | 40u | 48u), [ _; _ ] // Atan2, Pow, FMin, FMax, Step
        | (43u | 46u | 49u | 50u), [ _; _; _ ] -> same result [ Ty.Float ] operands // FClamp, FMix, SmoothStep, Fma
        | (5u | 7u), [ _ ] // SAbs, SSign
        | (39u | 42u), [ _; _ ] // SMin, SMax
        | 45u, [ _; _; _ ] -> same result [ Ty.Int ] operands // SClamp
        | (38u | 41u), [ _; _ ] // UMin, UMax
        | 44u, [ _; _; _ ] -> same result [ Ty.Uint ] operands // UClamp
        | 66u, [ x ] -> result = Ty.Float && isFloatVec (valueOf x) // Length
        | 67u, [ x; y ] -> result = Ty.Float && isFloatVec (valueOf x) && valueOf x = valueOf y // Distance
        | 68u, [ _; _ ] -> width result = 3 && same result [ Ty.Float ] operands // Cross
        | 69u, [ _ ] // Normalize
        | 71u, [ _; _ ] -> isFloatVec result && same result [ Ty.Float ] operands // Reflect
        | _ -> false

    // Bool vectors made of one repeated value.
    let splats = HashSet<uint32>()

    /// Whether an instruction with a scalar or vector result is admitted and well typed.
    /// Reader: SMod, FMod, unordered comparisons and CompositeInsert would be lowered to
    /// something else, so they are refused with the unknown opcodes.
    let computes (op: uint32) result (operands: uint32 list) =
        let compares allowed =
            match operands with
            | [ x; y ] ->
                let ty = valueOf x
                List.contains (element ty) allowed
                && valueOf y = ty
                && element result = Ty.Bool
                && width result = width ty
            | _ -> false
        let converts source target =
            match operands with
            | [ x ] ->
                element (valueOf x) = source && element result = target && width (valueOf x) = width result
            | _ -> false
        match op, operands with
        | (129u | 131u | 133u | 136u | 140u), [ _; _ ] // FAdd, FSub, FMul, FDiv, FRem
        | 127u, [ _ ] -> same result [ Ty.Float ] operands // FNegate
        | (207u | 208u), [ _ ] -> stage = Stage.Fragment && same result [ Ty.Float ] operands // DPdx, DPdy
        | (128u | 130u | 132u | 197u | 198u | 199u), [ _; _ ] // IAdd, ISub, IMul, BitwiseOr, Xor, And
        | (126u | 200u), [ _ ] -> same result integers operands // SNegate, Not
        | (134u | 137u), [ _; _ ] -> same result [ Ty.Uint ] operands // UDiv, UMod
        | (135u | 138u), [ _; _ ] -> same result [ Ty.Int ] operands // SDiv, SRem
        | (166u | 167u), [ _; _ ] // LogicalOr, LogicalAnd
        | 168u, [ _ ] -> same result [ Ty.Bool ] operands // LogicalNot
        | (194u | 195u | 196u), [ x; count ] -> // ShiftRightLogical, ShiftRightArithmetic, ShiftLeftLogical
            same result integers [ x ]
            && List.contains (element (valueOf count)) integers
            && width (valueOf count) = width result
        | (164u | 165u), _ -> compares [ Ty.Bool ] // LogicalEqual, LogicalNotEqual
        | (170u | 171u), _ -> compares integers // IEqual, INotEqual
        | (172u | 174u | 176u | 178u), _ -> compares [ Ty.Uint ] // U > >= < <=
        | (173u | 175u | 177u | 179u), _ -> compares [ Ty.Int ] // S > >= < <=
        | (180u | 182u | 184u | 186u | 188u | 190u), _ -> compares [ Ty.Float ] // FOrd = <> < > <= >=
        | 109u, _ -> converts Ty.Float Ty.Uint // ConvertFToU
        | 110u, _ -> converts Ty.Float Ty.Int // ConvertFToS
        | 111u, _ -> converts Ty.Int Ty.Float // ConvertSToF
        | 112u, _ -> converts Ty.Uint Ty.Float // ConvertUToF
        | 124u, _ -> // Bitcast. Reader: a vector would keep its old type between Int and Uint.
            converts Ty.Float Ty.Int
            || converts Ty.Float Ty.Uint
            || converts Ty.Int Ty.Float
            || converts Ty.Uint Ty.Float
            || (width result = 1 && (converts Ty.Int Ty.Uint || converts Ty.Uint Ty.Int))
        | 142u, [ v; s ] -> isFloatVec result && valueOf v = result && valueOf s = Ty.Float // VectorTimesScalar
        | 148u, [ x; y ] -> result = Ty.Float && isFloatVec (valueOf x) && valueOf x = valueOf y // Dot
        | 169u, [ condition; x; y ] -> // Select. Reader: only a vector condition's first component is used.
            valueOf x = result
            && valueOf y = result
            && valueOf condition = (if width result = 1 then Ty.Bool else Ty.Vec(Ty.Bool, width result))
            && (width result = 1 || splats.Contains condition)
        | 80u, _ :: _ :: _ -> // CompositeConstruct. Reader: a constant vector part would become 0.
            width result > 1
            && operands
               |> List.forall (fun x ->
                   element (valueOf x) = element result && (width (valueOf x) = 1 || not (isConstant x)))
            && List.sumBy (fun x -> width (valueOf x)) operands = width result
        | 81u, [ v; index ] -> // CompositeExtract
            width (valueOf v) > 1 && element (valueOf v) = result && index < uint32 (width (valueOf v))
        | 79u, x :: y :: indices -> // VectorShuffle, without undefined components.
            let x, y = valueOf x, valueOf y
            width x > 1
            && width y > 1
            && width result > 1
            && element x = element result
            && element y = element result
            && indices.Length = width result
            && indices |> List.forall (fun i -> i < uint32 (width x + width y))
        | 12u, set :: instruction :: rest -> // ExtInst
            (match defs.TryGetValue set with
             | true, Def.GlslSet -> glsl instruction result rest
             | _ -> false)
        | _ -> false

    let execute (op: uint32, operands: uint32 list) =
        match op, operands with
        | 61u, [ ty; id; pointer ] -> // OpLoad, without memory operands.
            match valueOf pointer with
            | Ty.Ptr((Input | Function), pointee) when pointee = typeOf ty -> define id (Def.Value pointee)
            | _ -> reject "unsupported load"
        | 62u, [ pointer; value ] -> // OpStore, without memory operands.
            match valueOf pointer with
            | Ty.Ptr((Output | Function), pointee) when pointee = valueOf value -> ()
            | _ -> reject "unsupported store"
        | (65u | 66u), [ ty; id; pointer; index ] -> // OpAccessChain, OpInBoundsAccessChain
            let target =
                match valueOf pointer with
                | Ty.Ptr(Output, Ty.PositionBlock) when isIndexBelow 1 index -> Ty.Ptr(Output, float4)
                // Reader: a store to one component of an output would replace all of it.
                | Ty.Ptr(((Input | Function) as storage), Ty.Vec(e, n)) when isIndexBelow n index -> Ty.Ptr(storage, e)
                | _ -> reject "unsupported access chain"
            if typeOf ty <> target then reject "access chain has the wrong type"
            define id (Def.Value target)
        | _, ty :: id :: rest ->
            let result = typeOf ty
            if not (isData result && computes op result rest) then
                reject ("unsupported or ill-typed opcode " + string op)
            define id (Def.Value result)
            if op = 80u && element result = Ty.Bool && (List.distinct rest).Length = 1 then splats.Add id |> ignore
        | _ -> reject ("unsupported opcode " + string op)

    let start = instructions |> Array.findIndex (fun (op, _) -> op = 54u)
    let header = instructions.[.. start - 1]
    let sections = header |> Array.map (fun (op, _) -> section op)
    if sections <> Array.sort sections then reject "global instructions are out of order"
    for instruction in header do
        declare instruction

    // The rest is the function: one block that ends in OpReturn. Labels, branches, calls and
    // anything after the function are not in execute's subset.
    let code = instructions.[start ..]
    if code.Length < 4 then reject "incomplete function"
    match code.[0], code.[1] with
    | (_, [ result; id; 0u; ty ]), (248u, [ label ]) when
        id = entry && typeOf result = Ty.Void && typeOf ty = Ty.EntryFn ->
        define id Def.Code
        define label Def.Code
    | _ -> reject "unsupported function declaration or missing label"
    if code.[code.Length - 2] <> (253u, []) || code.[code.Length - 1] <> (56u, []) then
        reject "function does not end in OpReturn and OpFunctionEnd"
    let body = code.[2 .. code.Length - 3]
    let locals = body |> Array.takeWhile (fun (op, _) -> op = 59u)
    for _, operands in locals do
        match operands with
        | [ pointer; id; Function ] -> // No initializer.
            match typeOf pointer with
            | Ty.Ptr(Function, _) as ty -> define id (Def.Value ty)
            | _ -> reject "local variable has the wrong type"
        | _ -> reject "unsupported local variable"
    for instruction in body.[locals.Length ..] do
        execute instruction

    if decorations.Count <> 0 then reject "unsupported decoration target"
    // Reader: the interface is ignored, and every global would become an input or output.
    if interfaceIds.Length <> globals.Count || not (globals.SetEquals interfaceIds) then
        reject "entry point interface does not match the global variables"
    stage, name

/// Decodes one untrusted little-endian SPIR-V module for the worker's devices. The kernel is
/// the reader's own, except that it is always named "main", which is the entry point that
/// Portable.beginPipeline asks for.
let decode (bytes: byte[]) : Result<Kernel, string> =
    if isNull bytes || bytes.Length < MinBytes || bytes.Length > MaxBytes || bytes.Length % 4 <> 0 then
        Error "SpirV: module size is not a multiple of 4 from 20 to 4096 bytes"
    else
        let words =
            Array.init (bytes.Length / 4) (fun i ->
                BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(bytes, i * 4, 4)))
        let admitted =
            try Ok(admit words)
            with Rejected message -> Error message
        match admitted with
        | Error message -> Error("SpirV: " + message)
        | Ok(stage, name) ->
            match Gpu.SpirVReader.decodeModule words with
            | Error message -> Error("SpirV: " + message)
            | Ok [ kernel ] when kernel.Stage = stage && kernel.Name = name -> Ok { kernel with Kernel.Name = "main" }
            | Ok _ -> Error "SpirV: decoded kernel does not match its entry point"
