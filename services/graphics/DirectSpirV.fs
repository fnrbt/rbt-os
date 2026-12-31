/// Graphics policy in front of Gpu.SpirVReader, the only decoder. The reader owns control flow,
/// recursion, work budgets and lowering. This file admits one Vulkan vertex or fragment entry
/// point, and refuses whatever the reader would ignore or lower to something else ("Reader:").
module DirectSpirV

open System
open System.Collections.Generic
open System.Text
open Gpu.Ir

[<Literal>]
let private MaxIdBound = 4096u
[<Literal>]
let private MaxSlots = 32u // Locations, and bindings
[<Literal>]
let private MaxTypeBytes = 65536UL
[<Literal>]
let private Whole = 0xFFFFFFFFu // Decorates the ID itself, not a member.

exception private Rejected of string
let private reject (message: string) : 'a = raise (Rejected message)
let private require condition message = if not condition then reject message

type private Shape = { Data: Ty option; Size: uint64; Laid: bool; Matrix: bool }

let private readU32 (bytes: byte[]) (offset: int) : uint32 =
    uint32 bytes.[offset]
    ||| (uint32 bytes.[offset + 1] <<< 8)
    ||| (uint32 bytes.[offset + 2] <<< 16)
    ||| (uint32 bytes.[offset + 3] <<< 24)

let private writeU32 (bytes: byte[]) (offset: int) (v: uint32) : unit =
    bytes.[offset] <- byte (v &&& 0xFFu)
    bytes.[offset + 1] <- byte ((v >>> 8) &&& 0xFFu)
    bytes.[offset + 2] <- byte ((v >>> 16) &&& 0xFFu)
    bytes.[offset + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private frame (words: uint32[]) : (uint32 * uint32 list)[] =
    let instructions = ResizeArray<uint32 * uint32 list>()
    let mutable at = 5
    while at < words.Length do
        let count = int (words.[at] >>> 16)
        require (count > 0 && count <= words.Length - at) "bad instruction length"
        let mutable operands = []
        for i = at + count - 1 downto at + 1 do
            operands <- words.[i] :: operands
        instructions.Add((words.[at] &&& 0xFFFFu, operands))
        at <- at + count
    instructions.ToArray()

/// Validates UTF-8 and decodes to string without BCL Span/Utf8 dependencies.
let private decodeValidUtf8 (bytes: byte[]) (length: int) : string =
    let sb = StringBuilder(length)
    let mutable i = 0
    while i < length do
        let b0 = int bytes.[i]
        if b0 < 0x80 then
            sb.Append(char b0) |> ignore
            i <- i + 1
        elif (b0 &&& 0xE0) = 0xC0 then
            require (i + 1 < length) "string is not UTF-8"
            let b1 = int bytes.[i + 1]
            require ((b1 &&& 0xC0) = 0x80) "string is not UTF-8"
            let cp = ((b0 &&& 0x1F) <<< 6) ||| (b1 &&& 0x3F)
            require (cp >= 0x80) "string is not UTF-8"
            sb.Append(char cp) |> ignore
            i <- i + 2
        elif (b0 &&& 0xF0) = 0xE0 then
            require (i + 2 < length) "string is not UTF-8"
            let b1 = int bytes.[i + 1]
            let b2 = int bytes.[i + 2]
            require ((b1 &&& 0xC0) = 0x80 && (b2 &&& 0xC0) = 0x80) "string is not UTF-8"
            let cp = ((b0 &&& 0x0F) <<< 12) ||| ((b1 &&& 0x3F) <<< 6) ||| (b2 &&& 0x3F)
            require (cp >= 0x800 && not (cp >= 0xD800 && cp <= 0xDFFF)) "string is not UTF-8"
            sb.Append(char cp) |> ignore
            i <- i + 3
        elif (b0 &&& 0xF8) = 0xF0 then
            require (i + 3 < length) "string is not UTF-8"
            let b1 = int bytes.[i + 1]
            let b2 = int bytes.[i + 2]
            let b3 = int bytes.[i + 3]
            require ((b1 &&& 0xC0) = 0x80 && (b2 &&& 0xC0) = 0x80 && (b3 &&& 0xC0) = 0x80) "string is not UTF-8"
            let cp = ((b0 &&& 0x07) <<< 18) ||| ((b1 &&& 0x3F) <<< 12) ||| ((b2 &&& 0x3F) <<< 6) ||| (b3 &&& 0x3F)
            require (cp >= 0x10000 && cp <= 0x10FFFF) "string is not UTF-8"
            let u = cp - 0x10000
            sb.Append(char (0xD800 ||| (u >>> 10))) |> ignore
            sb.Append(char (0xDC00 ||| (u &&& 0x3FF))) |> ignore
            i <- i + 4
        else
            reject "string is not UTF-8"
    sb.ToString()

let rec private skipList (n: int) (xs: 'a list) : 'a list =
    if n <= 0 then xs
    else
        match xs with
        | [] -> []
        | _ :: rest -> skipList (n - 1) rest

let private listIndexed (xs: 'a list) : (int * 'a) list =
    let rec loop i acc = function
        | [] -> List.rev acc
        | x :: rest -> loop (i + 1) ((i, x) :: acc) rest
    loop 0 [] xs

/// Reads a literal string and returns the operands after it.
let private readString (operands: uint32 list) : string * uint32 list =
    let bytes: byte[] = Array.zeroCreate (4 * operands.Length)
    operands |> List.iteri (fun i w -> writeU32 bytes (i * 4) w)
    let mutable length = -1
    let mutable i = 0
    while i < bytes.Length && length < 0 do
        if bytes.[i] = 0uy then length <- i
        i <- i + 1
    require (length >= 0) "unterminated string"
    let used = length / 4 + 1
    for j = length to used * 4 - 1 do
        require (bytes.[j] = 0uy) "string padding is not zero"
    decodeValidUtf8 bytes length, skipList used operands

let private resultOf (op: uint32, operands: uint32 list) : uint32 option =
    match operands with
    | _ when (op >= 2u && op <= 6u) || op = 8u || op = 10u || (op >= 14u && op <= 17u) -> Option.None
    | _ when op = 56u || op = 62u || op = 71u || op = 72u || op = 330u -> Option.None
    | _ when op >= 246u && op <= 255u && op <> 248u -> Option.None
    | id :: _ when op = 7u || op = 11u || op = 248u || (op >= 19u && op <= 33u) -> Some id
    | _ :: id :: _ -> Some id
    | _ -> reject ("missing result of opcode " + string op)

let private admit (words: uint32[]) : Stage * string =
    let minor, bound = (words.[1] >>> 8) &&& 0xFFu, words.[3]
    require (words.[0] = 0x07230203u) "bad magic"
    require (words.[1] = (0x00010000u ||| (minor <<< 8)) && minor <= 5u) "version is not 1.0 to 1.5"
    require (bound > 0u && bound <= MaxIdBound) "ID bound out of range"
    require (words.[4] = 0u) "nonzero schema"
    let code = frame words
    let all op = code |> Array.filter (fun (o, _) -> o = op) |> Array.map snd
    require (all 17u = [| [ 1u ] |]) "capability is not only Shader"
    require (all 14u = [| [ 0u; 1u ] |]) "memory model is not Logical GLSL450"
    let stage, entry, (name, interfaceIds) =
        match all 15u with
        | [| 0u :: fn :: rest |] -> Stage.Vertex, fn, readString rest
        | [| 4u :: fn :: rest |] -> Stage.Fragment, fn, readString rest
        | _ -> reject "expected exactly one Vertex or Fragment entry point"
    let fragment = (stage = Stage.Fragment)
    require (name <> "") "empty entry point name"
    require (all 16u = (if fragment then [| [ entry; 7u ] |] else [||])) "execution modes are not OriginUpperLeft for Fragment only"

    let defs = Dictionary<uint32, uint32 * uint32 list>()
    for instruction in code do
        match resultOf instruction with
        | Some id ->
            require (id <> 0u && id < bound && not (defs.ContainsKey id)) ("invalid or duplicate ID " + string id)
            defs.[id] <- instruction
        | _ -> ()
    let def id : uint32 * uint32 list =
        match defs.TryGetValue id with
        | true, found -> found
        | _ -> 0u, []

    let decorations = Dictionary<struct (uint32 * uint32 * uint32), uint32>()
    let decorate target part kind operands =
        match def target, kind, operands with
        | (30u, _), 2u, [] | (28u, _), 6u, [ _ ] | (59u, _), (11u | 30u | 33u), [ _ ] | (59u, _), 34u, [ 0u ] when part = Whole -> ()
        | (30u, _ :: members), 5u, [] | (30u, _ :: members), 7u, [ 16u ] | (30u, _ :: members), (11u | 35u), [ _ ] when
            part < uint32 members.Length -> ()
        | _ -> reject ("unsupported decoration " + string kind)
        let value = match operands with [ v ] -> v | _ -> 0u
        let key = struct (target, part, kind)
        require (not (decorations.ContainsKey key)) "repeated decoration"
        decorations.[key] <- value
    for op, operands in code do
        match op, operands with
        | 71u, target :: kind :: rest -> decorate target Whole kind rest
        | 72u, target :: part :: kind :: rest when part <> Whole -> decorate target part kind rest
        | (71u | 72u), _ -> reject "malformed decoration"
        | _ -> ()
    let decoration target part kind =
        match decorations.TryGetValue(struct (target, part, kind)) with
        | true, value -> Some value
        | _ -> Option.None

    let shapes = Dictionary<uint32, Shape>()
    let constants = HashSet<uint32>()
    let shape ty =
        match shapes.TryGetValue ty with
        | true, found -> found
        | _ -> reject ("undefined type " + string ty)
    let opaque = { Data = Option.None; Size = 0UL; Laid = false; Matrix = false }
    let scalar ty = { opaque with Data = Some(Scalar ty); Size = 4UL; Laid = (ty <> Bool) }
    let typeShape (op: uint32, operands: uint32 list) : Shape =
        match op, operands with
        | 19u, [ _ ] -> opaque
        | 20u, [ _ ] -> scalar Bool
        | 21u, [ _; 32u; 0u ] -> scalar U32
        | 21u, [ _; 32u; 1u ] -> scalar I32
        | 22u, [ _; 32u ] -> scalar F32
        | 23u, [ _; element; n ] when n >= 2u && n <= 4u ->
            (match shape element with
             | { Data = Some(Scalar s) } as e -> { e with Data = Some(Vec(s, int n)); Size = 4UL * uint64 n }
             | _ -> reject "vector of non-scalars")
        | 24u, [ _; column; n ] when n >= 2u && n <= 4u ->
            (match (shape column).Data with
             | Some(Vec(F32, _)) -> { opaque with Size = 16UL * uint64 n; Laid = true; Matrix = true }
             | _ -> reject "matrix columns are not float vectors")
        | 25u, [ _; sampled; 1u; 0u; 0u; 0u; 1u; 0u ] when (shape sampled).Data = Some(Scalar F32) -> opaque
        | 27u, [ _; image ] when shapes.ContainsKey image && fst (def image) = 25u -> opaque
        | 28u, [ id; element; length ] when constants.Contains length && (shape element).Size > 0UL ->
            let e = shape element
            let count = match def length with 43u, [ ty; _; n ] when (shape ty).Data <> Some(Scalar F32) -> uint64 n | _ -> 0UL
            require (count > 0UL) "bad array length"
            { e with Data = Option.None; Size = e.Size * count; Laid = e.Laid && decoration id Whole 6u = Some(uint32 e.Size) }
        | 30u, id :: (_ :: _ as members) ->
            let mutable size = 0UL
            let mutable laid = true
            for i, ty in listIndexed members do
                let m, offset = shape ty, decoration id (uint32 i) 35u
                require (m.Size > 0UL) "opaque struct member"
                let columns = (decoration id (uint32 i) 5u).IsSome && (decoration id (uint32 i) 7u).IsSome
                laid <- laid && m.Laid && offset.IsSome && offset.Value % 4u = 0u && (columns || not m.Matrix)
                size <- max size ((match offset with Some o -> uint64 o | _ -> size) + m.Size)
            { opaque with Size = size; Laid = laid }
        | 32u, [ _; (0u | 1u | 2u | 3u | 6u | 7u); pointee ] -> shape pointee |> ignore; opaque
        | 33u, _ :: (_ :: _ as signature) -> (for ty in signature do shape ty |> ignore); opaque
        | _ -> reject ("unsupported type or global opcode " + string op)

    let globals = Dictionary<uint32, uint32>()
    let claimed = HashSet<struct (uint32 * bool * uint32)>()
    let declareVariable id storage pointee =
        let s = shape pointee
        let claim group isBuiltin number = require (claimed.Add(struct (group, isBuiltin, number))) "repeated location, builtin or binding"
        let isFloat = match s.Data with Some(Scalar F32 | Vec(F32, _)) -> true | _ -> false
        match storage, [ for kind in [ 11u; 30u; 33u; 34u ] do match decoration id Whole kind with Some v -> yield kind, v | _ -> () ] with
        | (1u | 3u), [ 11u, builtin ] ->
            (match stage, storage, builtin, s.Data with
             | Stage.Vertex, 1u, (42u | 43u), Some(Scalar(I32 | U32))
             | Stage.Vertex, 3u, 0u, Some(Vec(F32, 4))
             | Stage.Fragment, 1u, 15u, Some(Vec(F32, 4))
             | Stage.Fragment, 1u, 17u, Some(Scalar Bool) -> claim storage true builtin
             | _ -> reject ("unsupported builtin " + string builtin))
        | (1u | 3u), [ 30u, location ] when location < MaxSlots && s.Data.IsSome && s.Laid && (isFloat || fragment = (storage = 3u)) ->
            claim storage false location
        | 3u, [] when not fragment && (decoration pointee Whole 2u).IsSome ->
            let members = match snd (def pointee) with _ :: rest -> rest | [] -> []
            let positions =
                listIndexed members
                |> List.filter (fun (i, ty) ->
                    match decoration pointee (uint32 i) 11u with
                    | Some 0u when (shape ty).Data = Some(Vec(F32, 4)) -> true
                    | Some(1u | 3u | 4u) -> false
                    | _ -> reject "unsupported output block")
            require (positions.Length = 1) "output block does not have one Position"
            claim 3u true 0u
        | 2u, [ 33u, binding; 34u, _ ] when binding < MaxSlots && fst (def pointee) = 30u && s.Laid && (decoration pointee Whole 2u).IsSome ->
            claim 0u false binding
        | 0u, [ 33u, binding; 34u, _ ] when binding < MaxSlots && fst (def pointee) = 27u -> claim 0u false binding
        | 6u, [] when s.Size > 0UL -> ()
        | _ -> reject ("unsupported global variable or layout " + string id)
        globals.[id] <- storage

    let requireText operands = require ((snd (readString operands)).IsEmpty) "operands after a debug string"
    let declare (op: uint32, operands: uint32 list) =
        match op, operands with
        | (14u | 15u | 16u | 17u | 71u | 72u), _ -> ()
        | (2u | 4u | 330u), text | 7u, _ :: text -> requireText text
        | 3u, [ _; _ ] -> ()
        | 3u, _ :: _ :: file :: text ->
            require (fst (def file) = 7u) "source file is not a string"
            if not text.IsEmpty then requireText text
        | 5u, target :: text ->
            require (defs.ContainsKey target) "debug name of an undefined ID"
            requireText text
        | 6u, target :: part :: text ->
            require (match def target with 30u, _ :: members -> part < uint32 members.Length | _ -> false) "debug name of an undefined member"
            requireText text
        | (3u | 5u | 6u), _ -> reject "malformed debug instruction"
        | 11u, _ :: text -> require (readString text = ("GLSL.std.450", [])) "unsupported instruction set"
        | (41u | 42u), [ ty; id ] when (shape ty).Data = Some(Scalar Bool) -> constants.Add id |> ignore
        | 43u, [ ty; id; _ ] when (match shape ty with { Data = Some(Scalar _); Laid = true } -> true | _ -> false) -> constants.Add id |> ignore
        | 44u, ty :: id :: (_ :: _ as parts) when (shape ty).Size > 0UL && List.forall constants.Contains parts -> constants.Add id |> ignore
        | 46u, [ ty; id ] when (shape ty).Size > 0UL -> constants.Add id |> ignore
        | 59u, [ ty; id; storage ] when shapes.ContainsKey ty ->
            (match def ty with
             | 32u, [ _; s; pointee ] when s = storage -> declareVariable id storage pointee
             | _ -> reject "global variable has the wrong type")
        | _ ->
            let s = typeShape (op, operands)
            require (s.Size <= MaxTypeBytes) "type is too large"
            match operands with
            | head :: _ -> shapes.[head] <- s
            | [] -> reject "missing type ID"

    let typeId id =
        match def id with
        | _, ty :: _ when shapes.ContainsKey ty -> ty
        | _ -> reject ("undefined value " + string id)
    let element id = match (shape (typeId id)).Data with Some(Scalar s | Vec(s, _)) -> Some s | _ -> Option.None
    let width id = match (shape (typeId id)).Data with Some(Vec(_, n)) -> n | _ -> 1
    let pointer id =
        match def (typeId id) with
        | 32u, [ _; storage; pointee ] -> storage, pointee
        | _ -> reject "expected a pointer"
    let typed ty ids = require (ids |> List.forall (fun id -> element id = Some ty)) "operand signedness does not match the opcode"

    let checkBody (op: uint32, operands: uint32 list) =
        match op, operands with
        | 54u, [ _; _; control; _ ] when control < 16u && (control &&& 3u) <> 3u -> ()
        | 59u, _ :: id :: 7u :: initial when fst (pointer id) = 7u && initial.Length <= 1 && List.forall constants.Contains initial -> ()
        | 61u, [ _; _; p ] | 62u, [ p; _ ] ->
            let storage, pointee = pointer p
            require (storage <> 3u || (shape pointee).Data.IsSome) "whole output block access"
        | (65u | 66u), _ :: _ :: p :: (_ :: _ as indices) ->
            let storage, pointee = pointer p
            let index = match indices with [ i ] when fst (def p) = 59u -> def i | _ -> 0u, []
            (match storage, index, (shape pointee).Data with
             | (2u | 6u | 7u), _, _ -> ()
             | 1u, (43u, [ _; _; n ]), Some(Vec(_, w)) when n < uint32 w -> ()
             | 3u, (43u, [ _; _; n ]), _ when decoration pointee n 11u = Some 0u -> ()
             | _ -> reject "unsupported input or output access chain")
        | 12u, _ :: id :: set :: ext :: (first :: _ as args) when fst (def set) = 11u ->
            (match ext with
             | 5u | 7u | 39u | 42u | 45u -> typed I32 (id :: args)
             | 38u | 41u | 44u -> typed U32 (id :: args)
             | 66u | 67u | 68u | 69u | 71u -> require (width first > 1) "scalar geometry function"
             | 37u | 40u | 43u | 46u | 48u | 49u -> ()
             | _ when ext = 1u || (ext >= 3u && ext <= 18u) || (ext >= 25u && ext <= 32u) -> ()
             | _ -> reject ("unsupported GLSL.std.450 instruction " + string ext))
        | 80u, _ :: id :: parts ->
            require ((element id).IsNone || parts |> List.forall (fun p -> width p = 1 || not (constants.Contains p))) "constant vector in a vector constructor"
        | 124u, [ _; id; x ] ->
            require (width id = 1 || element id = element x || element id = Some F32 || element x = Some F32) "unsupported vector bitcast"
        | 169u, [ _; _; condition; _; _ ] ->
            let smeared = match def condition with 80u, _ :: _ :: c :: rest -> width c = 1 && List.forall ((=) c) rest | _ -> false
            require (width condition = 1 || smeared) "per-component select"
        | (135u | 138u), [ _; id; a; b ] -> typed I32 [ id; a; b ]
        | (134u | 137u), [ _; id; a; b ] -> typed U32 [ id; a; b ]
        | (173u | 175u | 177u | 179u), [ _; _; a; b ] -> typed I32 [ a; b ]
        | (172u | 174u | 176u | 178u), [ _; _; a; b ] -> typed U32 [ a; b ]
        | 87u, [ _; _; _; uv ] when fragment -> require (width uv = 2) "coordinate is not 2D"
        | 88u, [ _; _; _; uv; 2u; _ ] | 95u, [ _; _; _; uv ] | 95u, [ _; _; _; uv; 2u; _ ] -> require (width uv = 2) "coordinate is not 2D"
        | (207u | 208u), [ _; _; _ ] | 252u, [] when fragment -> ()
        | (83u | 84u | 100u | 109u | 110u | 111u | 112u | 126u | 127u | 168u | 200u), [ _; _; _ ] -> ()
        | (77u | 128u | 129u | 130u | 131u | 132u | 133u | 136u | 140u | 142u | 143u | 144u | 145u | 146u | 147u | 148u), [ _; _; _; _ ]
        | (164u | 165u | 166u | 167u | 170u | 171u | 180u | 182u | 184u | 186u | 188u | 190u), [ _; _; _; _ ]
        | (194u | 195u | 196u | 197u | 198u | 199u), [ _; _; _; _ ] -> ()
        | 78u, [ _; _; _; _; _ ] | 79u, _ :: _ :: _ :: _ :: _ :: _ | 81u, _ :: _ :: _ :: _ :: _ -> ()
        | 55u, [ _; _ ] | 56u, [] | 57u, _ :: _ :: _ :: _ | 245u, _ :: _ :: _ :: _ :: _ -> ()
        | 246u, [ _; _; hint ] | 247u, [ _; hint ] when hint <= 2u -> ()
        | (248u | 249u | 254u), [ _ ] | 250u, [ _; _; _ ] | 251u, _ :: _ :: _ | (253u | 255u), [] -> ()
        | _ -> reject ("unsupported opcode or operands " + string op)

    match def entry with
    | 54u, [ result; _; _; ty ] when fst (def result) = 19u && def ty = (33u, [ ty; result ]) -> ()
    | _ -> reject "entry point is not a void() function"
    let mutable start = -1
    let mutable idx = 0
    while idx < code.Length && start < 0 do
        if fst code.[idx] = 54u then start <- idx
        idx <- idx + 1
    require (start >= 0) "missing entry function"
    for i = 0 to start - 1 do
        declare code.[i]
    let mutable state = 0
    for i = start to code.Length - 1 do
        state <-
            match state, fst code.[i] with
            | 0, 54u | 1, 55u -> 1
            | (1 | 3), 248u -> 2
            | 2, op when op >= 249u && op <= 255u -> 3
            | 3, 56u -> 0
            | 2, op when op <> 248u && (op < 54u || op > 56u) -> 2
            | _, op -> reject ("misplaced opcode in function " + string op)
        checkBody code.[i]
    require (state = 0) "unterminated function"
    require (interfaceIds |> List.forall globals.ContainsKey) "entry point interface is not a global variable"
    let seenIf = HashSet<uint32>()
    for id in interfaceIds do
        require (seenIf.Add id) "repeated entry point interface ID"
    for KeyValue(id, storage) in globals do
        require ((storage <> 1u && storage <> 3u) || seenIf.Contains id) "input or output is missing from the interface"
    stage, name

/// Decodes one untrusted little-endian module. Portable pipelines always ask for "main".
let decode (bytes: byte[]) : Result<Kernel, string> =
    if isNull bytes || bytes.Length < 20 || bytes.Length > 4096 || bytes.Length % 4 <> 0 then
        Error "SpirV: module size is not a multiple of 4 from 20 to 4096 bytes"
    else
        let words = Array.init (bytes.Length / 4) (fun i -> readU32 bytes (i * 4))
        match (try Ok(admit words) with Rejected message -> Error message) with
        | Error message -> Error("SpirV: " + message)
        | Ok(stage, name) ->
            match Gpu.SpirVReader.decodeModule words with
            | Error message -> Error("SpirV: " + message)
            | Ok [ kernel ] when kernel.Stage = stage && kernel.Name = name -> Ok { kernel with Kernel.Name = "main" }
            | Ok _ -> Error "SpirV: decoded kernel does not match its entry point"
