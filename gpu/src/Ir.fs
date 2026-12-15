module Gpu.Ir

// Abstract GPU IR.
//
// Goals:
//  - Capture compute and graphics shaders uniformly.
//  - Sit between F# quotations (high-level frontend) and per-vendor ISAs
//    (AMD GCN/RDNA, Intel Gen/Xe).
//  - Be amenable to both a software emulator and an ISA emitter.
//
// Design choices, recorded so the rest of the project can rely on them:
//  - SSA values with explicit width (scalar / vec2 / vec3 / vec4) and base type
//    (f32, i32, u32, bool). Wider types added when a backend needs them.
//  - Wave/subgroup is implicit. A "kernel" is the per-invocation program; the
//    backend explodes it across SIMD lanes (32 for Gen12 SIMD32, 64 for GCN3).
//  - Memory ops are typed and addressed in flat bytes. Surface/buffer/sampler
//    bindings are an indexed table the backend resolves.
//  - Control flow is structured (if/loop/break/continue). Reconvergence is the
//    backend's problem (Intel JIP/UIP, AMD exec mask).

type ScalarTy =
    | F32
    | I32
    | U32
    | Bool

type Ty =
    | Scalar of ScalarTy
    | Vec of ScalarTy * int      // 2, 3, 4
    | Ptr of Ty                  // flat pointer

[<RequireQualifiedAccess>]
type BinOp =
    | Add | Sub | Mul | Div | Rem
    | And | Or | Xor
    | Shl | LShr | AShr
    | Eq | Ne | Lt | Le | Gt | Ge
    | Min | Max
    | Dot                        // vec . vec -> scalar

[<RequireQualifiedAccess>]
type UnOp =
    | Neg
    | Not
    | Abs
    | Sqrt
    | Rsqrt
    | Rcp
    | Floor
    | Ceil
    | Trunc
    | Sin | Cos | Exp2 | Log2

/// Implicit per-invocation system inputs. These are provided by the
/// runtime, not by user-declared kernel inputs.
[<RequireQualifiedAccess>]
type Builtin =
    | WorkitemIdX
    | WorkitemIdY
    | WorkitemIdZ
    | WorkgroupIdX
    | WorkgroupIdY
    | WorkgroupIdZ
    | GlobalInvocationIdX
    | GlobalInvocationIdY
    | GlobalInvocationIdZ

type ValueId = int

/// Read-modify-write operation of an atomic. Min/Max are signed for i32,
/// unsigned for u32. The atomic instruction yields the old value.
type AtomicOp =
    | AAdd
    | AMin
    | AMax
    | AAnd
    | AOr
    | AXor
    | AXchg

type Const =
    | CF32 of float32
    | CI32 of int32
    | CU32 of uint32
    | CBool of bool
    | CVec of Const list

[<RequireQualifiedAccess>]
type Instr =
    | Const of ValueId * Ty * Const
    | Bin of ValueId * Ty * BinOp * ValueId * ValueId
    | Un of ValueId * Ty * UnOp * ValueId
    | Extract of ValueId * Ty * ValueId * int          // vec[i]
    | Insert of ValueId * Ty * ValueId * int * ValueId // vec with [i]=v
    | Compose of ValueId * Ty * ValueId list           // build vec
    | Select of ValueId * Ty * ValueId * ValueId * ValueId  // bool ? a : b
    | LoadInput of ValueId * Ty * int                  // input slot index
    | LoadBuiltin of ValueId * Ty * Builtin
    | StoreOutput of int * ValueId                     // output slot index
    | LoadUniform of ValueId * Ty * int * int          // (set, binding) -> scalar/vec
    | LoadBuffer of ValueId * Ty * int * ValueId       // (binding, byte offset)
    | StoreBuffer of int * ValueId * ValueId           // (binding, byte offset, value)
    | SampleTexture of ValueId * Ty * int * ValueId    // (binding, uv)
    | LoadShared of ValueId * Ty * ValueId             // workgroup shared memory, byte offset
    | StoreShared of ValueId * ValueId                 // (byte offset, value)
    | AtomicBuffer of ValueId * Ty * AtomicOp * int * ValueId * ValueId  // old = buf[b][off] op= v
    | AtomicShared of ValueId * Ty * AtomicOp * ValueId * ValueId        // old = shared[off] op= v
    | Barrier                                          // workgroup barrier + memory fence
    | LoadImage of ValueId * Ty * int * ValueId        // typed image read (binding, coord i32 / vec2<i32>)
    | StoreImage of int * ValueId * ValueId            // typed image write (binding, coord, value)
    | If of ValueId * Block * Block                    // cond, then, else
    | Loop of Block                                    // body; uses Break/Continue
    | Break
    | Continue
    | Return

and Block = { Instrs: Instr list }

type Stage =
    | Vertex
    | Fragment
    | Compute of localSize:(int * int * int)

type InputDecl  = { Index: int; Ty: Ty; Name: string }
type OutputDecl = { Index: int; Ty: Ty; Name: string }
type UniformDecl = { Set: int; Binding: int; Ty: Ty; Name: string }
type BufferDecl  = { Binding: int; ElementTy: Ty; Name: string }
type TextureDecl = { Binding: int; Name: string }

type Kernel = {
    Name:     string
    Stage:    Stage
    Inputs:   InputDecl list
    Outputs:  OutputDecl list
    Uniforms: UniformDecl list
    Buffers:  BufferDecl list
    Textures: TextureDecl list
    Body:     Block
    NextId:   ValueId           // monotonic id counter for new values
    /// Bytes of workgroup shared memory (LoadShared/StoreShared/AtomicShared).
    SharedBytes: int
}

// --- builder ----------------------------------------------------------------

type Builder() =
    let mutable next : ValueId = 0
    let instrs = System.Collections.Generic.List<Instr>()
    member _.Fresh() = let id = next in next <- next + 1; id
    member _.Emit(i: Instr) = instrs.Add(i)
    member _.Take() =
        let b = { Instrs = List.ofSeq instrs }
        instrs.Clear(); b
    member _.NextId = next

// --- pretty-printer ---------------------------------------------------------

module Print =

    let scalarTy =
        function
        | F32 -> "f32" | I32 -> "i32" | U32 -> "u32" | Bool -> "bool"

    let rec ty =
        function
        | Scalar s   -> scalarTy s
        | Vec (s, n) -> sprintf "%s<%d>" (scalarTy s) n
        | Ptr t      -> sprintf "*%s" (ty t)

    let binOp =
        function
        | BinOp.Add -> "add"  | BinOp.Sub -> "sub"  | BinOp.Mul -> "mul"
        | BinOp.Div -> "div"  | BinOp.Rem -> "rem"
        | BinOp.And -> "and"  | BinOp.Or  -> "or"   | BinOp.Xor -> "xor"
        | BinOp.Shl -> "shl"  | BinOp.LShr-> "lshr" | BinOp.AShr-> "ashr"
        | BinOp.Eq  -> "eq"   | BinOp.Ne  -> "ne"
        | BinOp.Lt  -> "lt"   | BinOp.Le  -> "le"
        | BinOp.Gt  -> "gt"   | BinOp.Ge  -> "ge"
        | BinOp.Min -> "min"  | BinOp.Max -> "max"
        | BinOp.Dot -> "dot"

    let builtin =
        function
        | Builtin.WorkitemIdX  -> "workitem_id.x"
        | Builtin.WorkitemIdY  -> "workitem_id.y"
        | Builtin.WorkitemIdZ  -> "workitem_id.z"
        | Builtin.WorkgroupIdX -> "workgroup_id.x"
        | Builtin.WorkgroupIdY -> "workgroup_id.y"
        | Builtin.WorkgroupIdZ -> "workgroup_id.z"
        | Builtin.GlobalInvocationIdX -> "global_id.x"
        | Builtin.GlobalInvocationIdY -> "global_id.y"
        | Builtin.GlobalInvocationIdZ -> "global_id.z"

    let constVal =
        function
        | CF32 f  -> sprintf "%gf" f
        | CI32 i  -> sprintf "%di" i
        | CU32 u  -> sprintf "%uu" u
        | CBool b -> if b then "true" else "false"
        | CVec _  -> "<vec const>"

    let private instr (sb: System.Text.StringBuilder) (indent: int) (i: Instr) =
        let pad = String.replicate (indent * 2) " "
        let line (s: string) = sb.Append(pad).AppendLine(s) |> ignore
        match i with
        | Instr.Const(v, t, c) ->
            line (sprintf "%%%d : %s = const %s" v (ty t) (constVal c))
        | Instr.Bin(v, t, op, x, y) ->
            line (sprintf "%%%d : %s = %s %%%d %%%d" v (ty t) (binOp op) x y)
        | Instr.LoadBuiltin(v, t, b) ->
            line (sprintf "%%%d : %s = builtin %s" v (ty t) (builtin b))
        | Instr.LoadBuffer(v, t, b, off) ->
            line (sprintf "%%%d : %s = load buf[%d] %%%d" v (ty t) b off)
        | Instr.StoreBuffer(b, off, value) ->
            line (sprintf "store buf[%d] %%%d <- %%%d" b off value)
        | Instr.LoadShared(v, t, off) ->
            line (sprintf "%%%d : %s = load shared %%%d" v (ty t) off)
        | Instr.StoreShared(off, value) ->
            line (sprintf "store shared %%%d <- %%%d" off value)
        | Instr.AtomicBuffer(v, t, op, b, off, x) ->
            line (sprintf "%%%d : %s = atomic.%A buf[%d] %%%d %%%d" v (ty t) op b off x)
        | Instr.AtomicShared(v, t, op, off, x) ->
            line (sprintf "%%%d : %s = atomic.%A shared %%%d %%%d" v (ty t) op off x)
        | Instr.Barrier -> line "barrier"
        | Instr.LoadImage(v, t, b, c) ->
            line (sprintf "%%%d : %s = load image[%d] %%%d" v (ty t) b c)
        | Instr.StoreImage(b, c, value) ->
            line (sprintf "store image[%d] %%%d <- %%%d" b c value)
        | Instr.Return  -> line "ret"
        | Instr.Break   -> line "break"
        | Instr.Continue-> line "continue"
        | _ -> line (sprintf "<unprinted %A>" i)

    let kernel (k: Kernel) : string =
        let sb = System.Text.StringBuilder()
        let stageStr =
            match k.Stage with
            | Vertex             -> "vertex"
            | Fragment           -> "fragment"
            | Compute (x,y,z)    -> sprintf "compute<%d,%d,%d>" x y z
        sb.AppendLine(sprintf "kernel %s : %s {" k.Name stageStr) |> ignore
        for buf in k.Buffers do
            sb.AppendLine(sprintf "  buffer %s @ %d : *%s" buf.Name buf.Binding (ty buf.ElementTy))
              |> ignore
        for i in k.Body.Instrs do
            instr sb 1 i
        sb.AppendLine("}") |> ignore
        sb.ToString()

// --- validator --------------------------------------------------------------

module Validate =

    /// Check basic invariants: every SSA value is defined before use, every
    /// referenced binding exists, every store matches a buffer.
    let kernel (k: Kernel) : Result<unit, string> =
        let bufBindings = k.Buffers |> List.map (fun b -> b.Binding) |> Set.ofList
        let imgBindings = k.Textures |> List.map (fun b -> b.Binding) |> Set.ofList
        let defined = System.Collections.Generic.HashSet<ValueId>()
        let mutable err = None
        let useVal v =
            if not (defined.Contains v) && err.IsNone then
                err <- Some (sprintf "use of undefined %%%d" v)
        let define v =
            if not (defined.Add v) && err.IsNone then
                err <- Some (sprintf "redefinition of %%%d" v)
        let checkBuffer b =
            if not (Set.contains b bufBindings) && err.IsNone then
                err <- Some (sprintf "unknown buffer binding %d" b)
        let checkImage b =
            if not (Set.contains b imgBindings) && err.IsNone then
                err <- Some (sprintf "unknown image binding %d" b)
        let rec block (b: Block) =
            for i in b.Instrs do
                if err.IsSome then () else
                match i with
                | Instr.LoadShared(v, _, off)      -> useVal off; define v
                | Instr.StoreShared(off, value)    -> useVal off; useVal value
                | Instr.AtomicBuffer(v, _, _, b, off, x) -> checkBuffer b; useVal off; useVal x; define v
                | Instr.AtomicShared(v, _, _, off, x) -> useVal off; useVal x; define v
                | Instr.Barrier                    -> ()
                | Instr.LoadImage(v, _, b, c)      -> checkImage b; useVal c; define v
                | Instr.StoreImage(b, c, value)    -> checkImage b; useVal c; useVal value
                | Instr.Const(v, _, _)             -> define v
                | Instr.Bin(v, _, _, x, y)         -> useVal x; useVal y; define v
                | Instr.Un(v, _, _, x)             -> useVal x; define v
                | Instr.LoadBuiltin(v, _, _)       -> define v
                | Instr.LoadBuffer(v, _, b, off)   -> checkBuffer b; useVal off; define v
                | Instr.StoreBuffer(b, off, value) -> checkBuffer b; useVal off; useVal value
                | Instr.LoadInput(v, _, _)         -> define v
                | Instr.StoreOutput(_, v)          -> useVal v
                | Instr.LoadUniform(v, _, _, _)    -> define v
                | Instr.Compose(v, _, vs)          -> for u in vs do useVal u
                                                      define v
                | Instr.Extract(v, _, x, _)        -> useVal x; define v
                | Instr.Insert(v, _, x, _, y)      -> useVal x; useVal y; define v
                | Instr.Select(v, _, c, x, y)      -> useVal c; useVal x; useVal y; define v
                | Instr.SampleTexture(v, _, _, uv) -> useVal uv; define v
                | Instr.If(c, t, e)                -> useVal c; block t; block e
                | Instr.Loop body                  -> block body
                | Instr.Break | Instr.Continue
                | Instr.Return                     -> ()
        block k.Body
        match err with Some msg -> Error msg | None -> Ok ()

// --- optimization passes ----------------------------------------------------

module Optimize =

    /// Common Subexpression Elimination on a flat Block.
    ///
    /// Walks instructions in order. Every pure computation (Const, LoadBuiltin,
    /// Bin, Un) gets a canonical "value-number" key built from its opcode and
    /// already-canonicalised operands. If we've seen the same key before, we
    /// drop the redundant instruction and remap its ValueId to the prior one.
    ///
    /// Loads/stores are intentionally NOT CSE'd here — even though our simple
    /// kernels happen to be safe, a general optimizer must reason about memory
    /// aliasing first. Conservative is fine: the offset compute is the main
    /// thing we need to dedup for the pointwise lowering to fire.
    /// Rename the operands (not the results) of an instruction, recursively.
    let rec mapInstr (f: ValueId -> ValueId) (i: Instr) : Instr =
        let blk (b: Block) = { Instrs = b.Instrs |> List.map (mapInstr f) }
        match i with
        | Instr.Const _ | Instr.LoadBuiltin _ | Instr.LoadInput _ | Instr.LoadUniform _
        | Instr.Barrier | Instr.Break | Instr.Continue | Instr.Return -> i
        | Instr.Bin(v, t, op, a, b) -> Instr.Bin(v, t, op, f a, f b)
        | Instr.Un(v, t, op, a) -> Instr.Un(v, t, op, f a)
        | Instr.Extract(v, t, a, n) -> Instr.Extract(v, t, f a, n)
        | Instr.Insert(v, t, a, n, x) -> Instr.Insert(v, t, f a, n, f x)
        | Instr.Compose(v, t, xs) -> Instr.Compose(v, t, List.map f xs)
        | Instr.Select(v, t, c, a, b) -> Instr.Select(v, t, f c, f a, f b)
        | Instr.StoreOutput(n, v) -> Instr.StoreOutput(n, f v)
        | Instr.LoadBuffer(v, t, b, off) -> Instr.LoadBuffer(v, t, b, f off)
        | Instr.StoreBuffer(b, off, x) -> Instr.StoreBuffer(b, f off, f x)
        | Instr.SampleTexture(v, t, b, uv) -> Instr.SampleTexture(v, t, b, f uv)
        | Instr.LoadShared(v, t, off) -> Instr.LoadShared(v, t, f off)
        | Instr.StoreShared(off, x) -> Instr.StoreShared(f off, f x)
        | Instr.AtomicBuffer(v, t, op, b, off, x) -> Instr.AtomicBuffer(v, t, op, b, f off, f x)
        | Instr.AtomicShared(v, t, op, off, x) -> Instr.AtomicShared(v, t, op, f off, f x)
        | Instr.LoadImage(v, t, b, c) -> Instr.LoadImage(v, t, b, f c)
        | Instr.StoreImage(b, c, x) -> Instr.StoreImage(b, f c, f x)
        | Instr.If(c, t, e) -> Instr.If(f c, blk t, blk e)
        | Instr.Loop body -> Instr.Loop (blk body)

    let cse (k: Kernel) : Kernel =
        let canonical = System.Collections.Generic.Dictionary<string, ValueId>()
        let remap     = System.Collections.Generic.Dictionary<ValueId, ValueId>()
        let mapV v =
            match remap.TryGetValue v with
            | true, m -> m
            | _ -> v
        let out = System.Collections.Generic.List<Instr>()
        let tryDedup (key: string) (v: ValueId) (emit: unit -> Instr) =
            match canonical.TryGetValue key with
            | true, existing -> remap.[v] <- existing
            | _ ->
                canonical.[key] <- v
                out.Add(emit ())
        for i in k.Body.Instrs do
            match i with
            | Instr.Const(v, t, c) ->
                tryDedup (sprintf "const|%A|%A" t c) v (fun () -> i)
            | Instr.LoadBuiltin(v, t, btn) ->
                tryDedup (sprintf "builtin|%A|%A" t btn) v (fun () -> i)
            | Instr.Bin(v, t, op, a, b) ->
                let a' = mapV a
                let b' = mapV b
                tryDedup (sprintf "bin|%A|%A|%d|%d" t op a' b') v
                    (fun () -> Instr.Bin(v, t, op, a', b'))
            | Instr.Un(v, t, op, x) ->
                let x' = mapV x
                tryDedup (sprintf "un|%A|%A|%d" t op x') v
                    (fun () -> Instr.Un(v, t, op, x'))
            | Instr.LoadBuffer(v, t, binding, off) ->
                out.Add(Instr.LoadBuffer(v, t, binding, mapV off))
            | Instr.StoreBuffer(binding, off, value) ->
                out.Add(Instr.StoreBuffer(binding, mapV off, mapV value))
            | Instr.LoadInput(v, _, _)
            | Instr.LoadUniform(v, _, _, _)
            | Instr.SampleTexture(v, _, _, _) ->
                out.Add(i)
                canonical.[sprintf "v%d" v] <- v  // record presence
            | Instr.StoreOutput(slot, v) ->
                out.Add(Instr.StoreOutput(slot, mapV v))
            | Instr.Return | Instr.Break | Instr.Continue ->
                out.Add(i)
            | other ->
                // not CSE'd, but operands (also inside nested blocks) must
                // follow the remapping
                out.Add(mapInstr mapV other)
        { k with Body = { Instrs = List.ofSeq out } }

// --- interpreter ------------------------------------------------------------

module Interp =

    /// Tagged runtime scalar. Vec/Ptr are added when a kernel needs them.
    type Value =
        | VI32  of int32
        | VU32  of uint32
        | VF32  of float32
        | VBool of bool

    type Env = {
        Buffers:    System.Collections.Generic.Dictionary<int, byte []>
        Workitem:   int * int * int
        Workgroup:  int * int * int
        LocalSize:  int * int * int
        Values:     System.Collections.Generic.Dictionary<ValueId, Value>
        Shared:     byte []
    }

    let private asI32 = function VI32 v -> v | v -> failwithf "expected i32, got %A" v
    let private asU32 = function VU32 v -> v | VI32 v -> uint32 v | v -> failwithf "expected u32, got %A" v
    let private asBool = function VBool b -> b | v -> failwithf "expected bool, got %A" v

    let private constVal =
        function
        | CI32  i -> VI32  i
        | CU32  u -> VU32  u
        | CF32  f -> VF32  f
        | CBool b -> VBool b
        | CVec _  -> failwith "vec const not yet handled in interp"

    // Integer division truncates toward zero (remainder takes the dividend's
    // sign); INT_MIN / -1 wraps. Division by zero is undefined in the IR.
    let private binOpI32 op (a: int32) (b: int32) : Value =
        match op with
        | BinOp.Div when b = 0 -> failwith "interp: integer division by zero is undefined"
        | BinOp.Rem when b = 0 -> failwith "interp: integer division by zero is undefined"
        | BinOp.Div -> VI32 (if a = System.Int32.MinValue && b = -1 then a else a / b)
        | BinOp.Rem -> VI32 (if b = -1 then 0 else a % b)
        | BinOp.Add -> VI32 (a + b)
        | BinOp.Sub -> VI32 (a - b)
        | BinOp.Mul -> VI32 (a * b)
        | BinOp.And -> VI32 (a &&& b)
        | BinOp.Or  -> VI32 (a ||| b)
        | BinOp.Xor -> VI32 (a ^^^ b)
        | BinOp.Shl -> VI32 (a <<< int b)
        | BinOp.AShr-> VI32 (a >>> int b)
        | BinOp.LShr-> VI32 (int32 (uint32 a >>> int b))
        | BinOp.Eq  -> VBool (a = b)
        | BinOp.Ne  -> VBool (a <> b)
        | BinOp.Lt  -> VBool (a < b)
        | BinOp.Le  -> VBool (a <= b)
        | BinOp.Gt  -> VBool (a > b)
        | BinOp.Ge  -> VBool (a >= b)
        | BinOp.Min -> VI32 (min a b)
        | BinOp.Max -> VI32 (max a b)
        | _         -> failwithf "binOpI32: %A unsupported" op

    let private binOpF32 op (a: float32) (b: float32) : Value =
        match op with
        | BinOp.Add -> VF32 (a + b)
        | BinOp.Sub -> VF32 (a - b)
        | BinOp.Mul -> VF32 (a * b)
        | BinOp.Div -> VF32 (a / b)
        | BinOp.Eq  -> VBool (a = b)
        | BinOp.Ne  -> VBool (a <> b)
        | BinOp.Lt  -> VBool (a < b)
        | BinOp.Le  -> VBool (a <= b)
        | BinOp.Gt  -> VBool (a > b)
        | BinOp.Ge  -> VBool (a >= b)
        | BinOp.Min -> VF32 (min a b)
        | BinOp.Max -> VF32 (max a b)
        | _         -> failwithf "binOpF32: %A unsupported" op

    let private asF32 = function VF32 v -> v | VI32 v -> float32 v | v -> failwithf "expected f32, got %A" v

    let private binOpU32 op (a: uint32) (b: uint32) : Value =
        match op with
        | BinOp.Div when b = 0u -> failwith "interp: integer division by zero is undefined"
        | BinOp.Rem when b = 0u -> failwith "interp: integer division by zero is undefined"
        | BinOp.Div -> VU32 (a / b)
        | BinOp.Rem -> VU32 (a % b)
        | BinOp.Add -> VU32 (a + b)
        | BinOp.Sub -> VU32 (a - b)
        | BinOp.Mul -> VU32 (a * b)
        | BinOp.And -> VU32 (a &&& b)
        | BinOp.Or  -> VU32 (a ||| b)
        | BinOp.Xor -> VU32 (a ^^^ b)
        | BinOp.Shl -> VU32 (a <<< int b)
        | BinOp.LShr-> VU32 (a >>> int b)
        | BinOp.AShr-> VU32 (uint32 (int32 a >>> int b))
        | BinOp.Eq  -> VBool (a = b)
        | BinOp.Ne  -> VBool (a <> b)
        | BinOp.Lt  -> VBool (a < b)
        | BinOp.Le  -> VBool (a <= b)
        | BinOp.Gt  -> VBool (a > b)
        | BinOp.Ge  -> VBool (a >= b)
        | BinOp.Min -> VU32 (min a b)
        | BinOp.Max -> VU32 (max a b)
        | _         -> failwithf "binOpU32: %A unsupported" op

    let private bin (ty: Ty) (op: BinOp) (a: Value) (b: Value) : Value =
        match ty with
        | Scalar I32 -> binOpI32 op (asI32 a) (asI32 b)
        | Scalar U32 -> binOpU32 op (asU32 a) (asU32 b)
        | Scalar F32 -> binOpF32 op (asF32 a) (asF32 b)
        | _ -> failwithf "bin: ty %A unsupported" ty

    let private builtinVal (env: Env) (b: Builtin) : Value =
        let (lx, ly, lz) = env.LocalSize
        let (wx, wy, wz) = env.Workgroup
        let (ix, iy, iz) = env.Workitem
        match b with
        | Builtin.WorkitemIdX -> VI32 (int32 ix)
        | Builtin.WorkitemIdY -> VI32 (int32 iy)
        | Builtin.WorkitemIdZ -> VI32 (int32 iz)
        | Builtin.WorkgroupIdX -> VI32 (int32 wx)
        | Builtin.WorkgroupIdY -> VI32 (int32 wy)
        | Builtin.WorkgroupIdZ -> VI32 (int32 wz)
        | Builtin.GlobalInvocationIdX -> VI32 (int32 (wx * lx + ix))
        | Builtin.GlobalInvocationIdY -> VI32 (int32 (wy * ly + iy))
        | Builtin.GlobalInvocationIdZ -> VI32 (int32 (wz * lz + iz))

    let private readScalar (ty: Ty) (buf: byte []) (off: int) : Value =
        match ty with
        | Scalar I32 -> VI32 (System.BitConverter.ToInt32(buf, off))
        | Scalar U32 -> VU32 (System.BitConverter.ToUInt32(buf, off))
        | Scalar F32 -> VF32 (System.BitConverter.ToSingle(buf, off))
        | _ -> failwithf "readScalar: ty %A unsupported" ty

    let private writeScalar (buf: byte []) (off: int) (v: Value) =
        let bs =
            match v with
            | VI32 i -> System.BitConverter.GetBytes(i)
            | VU32 u -> System.BitConverter.GetBytes(u)
            | VF32 f -> System.BitConverter.GetBytes(f)
            | VBool b -> System.BitConverter.GetBytes(if b then 1 else 0)
        System.Buffer.BlockCopy(bs, 0, buf, off, bs.Length)

    let private atomic (t: Ty) (op: AtomicOp) (buf: byte []) (off: int) (x: Value) : Value =
        let old = readScalar t buf off
        let nv =
            match t, old, x with
            | Scalar I32, VI32 a, _ ->
                let b = asI32 x
                VI32 (match op with
                      | AAdd -> a + b | AMin -> min a b | AMax -> max a b | AAnd -> a &&& b
                      | AOr -> a ||| b | AXor -> a ^^^ b | AXchg -> b)
            | Scalar U32, VU32 a, _ ->
                let b = asU32 x
                VU32 (match op with
                      | AAdd -> a + b | AMin -> min a b | AMax -> max a b | AAnd -> a &&& b
                      | AOr -> a ||| b | AXor -> a ^^^ b | AXchg -> b)
            | _ -> failwithf "interp: atomic on %A unsupported" t
        writeScalar buf off nv
        old

    let rec private runBlock (env: Env) (block: Block) : unit =
        for i in block.Instrs do
            match i with
            | Instr.Const(v, _, c)             -> env.Values.[v] <- constVal c
            | Instr.Bin(v, t, op, x, y)        -> env.Values.[v] <- bin t op env.Values.[x] env.Values.[y]
            | Instr.LoadBuiltin(v, _, b)       -> env.Values.[v] <- builtinVal env b
            | Instr.LoadBuffer(v, t, b, off)   ->
                let ob = asI32 env.Values.[off]
                env.Values.[v] <- readScalar t env.Buffers.[b] (int ob)
            | Instr.StoreBuffer(b, off, value) ->
                let ob = asI32 env.Values.[off]
                writeScalar env.Buffers.[b] (int ob) env.Values.[value]
            | Instr.Select(v, _, c, x, y) ->
                env.Values.[v] <-
                    if asBool env.Values.[c]
                    then env.Values.[x]
                    else env.Values.[y]
            | Instr.If(cond, thenBlock, elseBlock) ->
                // Per-invocation interpreter: each F# call models one
                // workitem, so `cond` is a scalar bool and we either run
                // the then-block or the else-block. (Wave-level divergence
                // is the backend's problem; the IR semantics is per-lane.)
                if asBool env.Values.[cond]
                then runBlock env thenBlock
                else runBlock env elseBlock
            | Instr.LoadShared(v, t, off) ->
                env.Values.[v] <- readScalar t env.Shared (int (asI32 env.Values.[off]))
            | Instr.StoreShared(off, value) ->
                writeScalar env.Shared (int (asI32 env.Values.[off])) env.Values.[value]
            | Instr.AtomicBuffer(v, t, op, b, off, x) ->
                env.Values.[v] <- atomic t op env.Buffers.[b] (int (asI32 env.Values.[off])) env.Values.[x]
            | Instr.AtomicShared(v, t, op, off, x) ->
                env.Values.[v] <- atomic t op env.Shared (int (asI32 env.Values.[off])) env.Values.[x]
            | Instr.Barrier -> failwith "interp: barrier is only supported at the top level of the kernel"
            | Instr.Return                     -> ()
            | _ -> failwithf "interp: %A not yet supported" i

    /// Run a compute kernel for every workitem in a single workgroup.
    /// Returns the buffer dictionary (mutated in place; returned for chaining).
    let rec runCompute
            (k: Kernel)
            (buffers: System.Collections.Generic.Dictionary<int, byte []>)
            : System.Collections.Generic.Dictionary<int, byte []> =
        let (lx, ly, lz) =
            match k.Stage with
            | Compute size -> size
            | _ -> failwith "runCompute: kernel is not Compute"
        runComputeGroups k buffers (1, 1, 1)

    /// Run a compute kernel over a grid of workgroups (in order). Top-level
    /// `Barrier`s split the body into phases that every workitem of the group
    /// finishes before any starts the next; shared memory is per group.
    and runComputeGroups
            (k: Kernel)
            (buffers: System.Collections.Generic.Dictionary<int, byte []>)
            (groups: int * int * int)
            : System.Collections.Generic.Dictionary<int, byte []> =
        let (lx, ly, lz) =
            match k.Stage with
            | Compute size -> size
            | _ -> failwith "runCompute: kernel is not Compute"
        let phases =
            let acc = System.Collections.Generic.List<Instr list>()
            let cur = System.Collections.Generic.List<Instr>()
            for i in k.Body.Instrs do
                if i = Instr.Barrier then
                    acc.Add (List.ofSeq cur)
                    cur.Clear()
                else cur.Add i
            acc.Add (List.ofSeq cur)
            List.ofSeq acc
        let (gx, gy, gz) = groups
        for wz in 0 .. gz - 1 do
            for wy in 0 .. gy - 1 do
                for wx in 0 .. gx - 1 do
                    let shared : byte [] = Array.zeroCreate k.SharedBytes
                    let envs =
                        [| for iz in 0 .. lz - 1 do
                             for iy in 0 .. ly - 1 do
                               for ix in 0 .. lx - 1 do
                                 yield {
                                     Buffers   = buffers
                                     Workitem  = (ix, iy, iz)
                                     Workgroup = (wx, wy, wz)
                                     LocalSize = (lx, ly, lz)
                                     Values    = System.Collections.Generic.Dictionary<ValueId, Value>()
                                     Shared    = shared
                                 } |]
                    for ph in phases do
                        for env in envs do runBlock env { Instrs = ph }
        buffers
