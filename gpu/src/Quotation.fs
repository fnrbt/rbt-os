module Gpu.Quotation

// F# quotation frontend.
//
// Surface: the user writes a compute kernel as an F# expression quotation
// using `Buf<'T>` for buffer parameters and `workitemX()` etc. for the
// per-invocation builtins. `Quotation.Compile.kernel` walks the quotation
// and produces an `Ir.Kernel` that can be lowered to GCN3 (or any other
// backend) or interpreted directly.
//
// Shape mirrors `../browser/renderer/GlslCompiler.fs`: same pattern of
// Quotations.Patterns matching on Lambda/Let/Var/Call/PropertyGet, with the
// difference that we emit IR `Instr` values instead of GLSL text.

open Microsoft.FSharp.Quotations
open Microsoft.FSharp.Quotations.Patterns
open Gpu.Ir

/// Opaque placeholder for a typed compute buffer. There is no runtime value
/// — quotations are declarative. The indexer exists so F# lets us write
/// `a.[i]` inside a quotation.
type Buf<'T>() =
    member _.Item
        with get (_: int) : 'T = Unchecked.defaultof<'T>
         and set (_: int) (_: 'T) = ()

// Per-invocation builtins. Calls to these inside a quoted kernel are
// recognised by name and lowered to `Instr.LoadBuiltin`.
let workitemX  () : int = 0
let workitemY  () : int = 0
let workitemZ  () : int = 0
let workgroupX () : int = 0
let workgroupY () : int = 0
let workgroupZ () : int = 0
let globalIdX  () : int = 0
let globalIdY  () : int = 0
let globalIdZ  () : int = 0

module Compile =

    let private scalarOf (t: System.Type) : ScalarTy =
        if   t = typeof<int32>   then I32
        elif t = typeof<int>     then I32
        elif t = typeof<uint32>  then U32
        elif t = typeof<float32> then F32
        elif t = typeof<bool>    then Bool
        else failwithf "unsupported element type %s" t.FullName

    let private elemSize (t: Ty) =
        match t with
        | Scalar I32 | Scalar U32 | Scalar F32 -> 4
        | Scalar Bool -> 1
        | _ -> failwithf "no elem size for %A" t

    let private isBufType (t: System.Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Buf<_>>

    let private builtinOfName =
        function
        | "workitemX"  -> Some Builtin.WorkitemIdX
        | "workitemY"  -> Some Builtin.WorkitemIdY
        | "workitemZ"  -> Some Builtin.WorkitemIdZ
        | "workgroupX" -> Some Builtin.WorkgroupIdX
        | "workgroupY" -> Some Builtin.WorkgroupIdY
        | "workgroupZ" -> Some Builtin.WorkgroupIdZ
        | "globalIdX"  -> Some Builtin.GlobalInvocationIdX
        | "globalIdY"  -> Some Builtin.GlobalInvocationIdY
        | "globalIdZ"  -> Some Builtin.GlobalInvocationIdZ
        | _ -> None

    /// Compile a top-level lambda quotation into an `Ir.Kernel`.
    ///
    /// Shape accepted:
    ///     <@ fun (a: Buf<T0>) (b: Buf<T1>) ... ->
    ///            [let-bindings]
    ///            {expression statements using builtin calls,
    ///             buffer .[i] get/set, arithmetic}
    ///        @>
    ///
    /// Each `Buf` parameter becomes a buffer binding numbered in argument
    /// order, starting at 0.
    let kernel (name: string) (localSize: int * int * int) (expr: Expr) : Kernel =
        // 1. Strip outer lambdas; collect buffer parameters.
        let rec stripLambdas (e: Expr) (acc: Var list) =
            match e with
            | Lambda(v, body) -> stripLambdas body (v :: acc)
            | _ -> List.rev acc, e
        let (paramsList, body) = stripLambdas expr []

        let bufList    = System.Collections.Generic.List<BufferDecl>()
        let bufBinding = System.Collections.Generic.Dictionary<Var, int>()
        let bufElem    = System.Collections.Generic.Dictionary<Var, Ty>()
        paramsList
        |> List.iteri (fun i v ->
            if not (isBufType v.Type) then
                failwithf "kernel param '%s' must be Buf<_>; got %s" v.Name v.Type.FullName
            let elem = v.Type.GetGenericArguments().[0]
            let sty  = scalarOf elem
            bufList.Add({ Binding = i; ElementTy = Scalar sty; Name = v.Name })
            bufBinding.[v] <- i
            bufElem.[v]    <- Scalar sty)

        let bld   = Builder()
        let scope = System.Collections.Generic.Dictionary<Var, ValueId>()

        let rec compileExpr (e: Expr) : ValueId =
            match e with
            | Var v ->
                match scope.TryGetValue v with
                | true, id -> id
                | _        -> failwithf "unbound %s" v.Name
            | Value(o, t) when t = typeof<int> || t = typeof<int32> ->
                let id = bld.Fresh()
                bld.Emit(Instr.Const(id, Scalar I32, CI32 (System.Convert.ToInt32 o)))
                id
            | Value(o, t) when t = typeof<uint32> ->
                let id = bld.Fresh()
                bld.Emit(Instr.Const(id, Scalar U32, CU32 (System.Convert.ToUInt32 o)))
                id
            | Value(o, t) when t = typeof<float32> ->
                let id = bld.Fresh()
                bld.Emit(Instr.Const(id, Scalar F32, CF32 (System.Convert.ToSingle o)))
                id
            | Call(None, mi, []) when (builtinOfName mi.Name).IsSome ->
                let id  = bld.Fresh()
                let btn = (builtinOfName mi.Name).Value
                bld.Emit(Instr.LoadBuiltin(id, Scalar I32, btn))
                id
            | Call(None, mi, [a; b]) ->
                let opt =
                    match mi.Name with
                    | "op_Addition"     -> Some BinOp.Add
                    | "op_Subtraction"  -> Some BinOp.Sub
                    | "op_Multiply"     -> Some BinOp.Mul
                    | "op_LeftShift"    -> Some BinOp.Shl
                    | "op_RightShift"   -> Some BinOp.AShr
                    | "op_BitwiseAnd"   -> Some BinOp.And
                    | "op_BitwiseOr"    -> Some BinOp.Or
                    | "op_ExclusiveOr"  -> Some BinOp.Xor
                    | "op_GreaterThan"  -> Some BinOp.Gt
                    | "op_LessThan"     -> Some BinOp.Lt
                    | "op_GreaterThanOrEqual" -> Some BinOp.Ge
                    | "op_LessThanOrEqual"    -> Some BinOp.Le
                    | "op_Equality"     -> Some BinOp.Eq
                    | "op_Inequality"   -> Some BinOp.Ne
                    | _ -> None
                match opt with
                | Some op -> compileBin op a b
                | None    -> failwithf "compileExpr: unsupported call %s" mi.Name
            | Call(None, mi, [a]) when mi.Name = "op_UnaryNegation" ->
                // Lower -x as (0 - x) — keeps the IR free of a separate
                // unary-negation op for now.
                let av  = compileExpr a
                let sty = scalarOf a.Type
                let zid = bld.Fresh()
                let zc  =
                    match sty with
                    | I32 -> CI32 0
                    | U32 -> CU32 0u
                    | F32 -> CF32 0.0f
                    | _   -> failwith "neg: unsupported scalar"
                bld.Emit(Instr.Const(zid, Scalar sty, zc))
                let id = bld.Fresh()
                bld.Emit(Instr.Bin(id, Scalar sty, BinOp.Sub, zid, av))
                id
            | PropertyGet(Some target, pi, [idx]) when pi.Name = "Item" ->
                compileBufLoad target idx
            | _ ->
                failwithf "compileExpr: unsupported %A" e

        and compileBin (op: BinOp) (a: Expr) (b: Expr) : ValueId =
            let av = compileExpr a
            let bv = compileExpr b
            let id = bld.Fresh()
            // Result type follows the F# static type of the operands. For
            // arithmetic op_Addition etc. this is the same on both sides
            // and on the result, so any of the three works.
            let sty = scalarOf a.Type
            bld.Emit(Instr.Bin(id, Scalar sty, op, av, bv))
            id

        and compileBufLoad (target: Expr) (idxExpr: Expr) : ValueId =
            match target with
            | Var bv when bufBinding.ContainsKey bv ->
                let binding = bufBinding.[bv]
                let elemTy  = bufElem.[bv]
                let sz      = elemSize elemTy
                let idxId   = compileExpr idxExpr
                let sizeId  = bld.Fresh()
                bld.Emit(Instr.Const(sizeId, Scalar I32, CI32 (int32 sz)))
                let offId   = bld.Fresh()
                bld.Emit(Instr.Bin(offId, Scalar I32, BinOp.Mul, idxId, sizeId))
                let id      = bld.Fresh()
                bld.Emit(Instr.LoadBuffer(id, elemTy, binding, offId))
                id
            | _ ->
                failwithf "buffer load on non-Buf target: %A" target

        let rec compileStmt (e: Expr) : unit =
            match e with
            | Let(v, value, body) ->
                let id = compileExpr value
                scope.[v] <- id
                compileStmt body
            | Sequential(a, b) ->
                compileStmt a; compileStmt b
            | IfThenElse(cond, thenE, elseE) ->
                // Statement-level if: each branch is a statement (no value).
                let condId = compileExpr cond
                // Compile the two branches into their own sub-builders so
                // their Instr lists nest cleanly inside an IR.If. They
                // share the outer SSA id counter via the same bld.
                let buildBlock (body: Expr) : Block =
                    let outerInstrs = bld.Take()    // park the current body
                    compileStmt body
                    let inner = bld.Take()
                    // restore parked instrs by re-emitting them
                    for ins in outerInstrs.Instrs do bld.Emit ins
                    inner
                let thenBlock = buildBlock thenE
                let elseBlock = buildBlock elseE
                bld.Emit(Instr.If(condId, thenBlock, elseBlock))
            | PropertySet(Some target, pi, [idxExpr], value) when pi.Name = "Item" ->
                match target with
                | Var bv when bufBinding.ContainsKey bv ->
                    let binding = bufBinding.[bv]
                    let elemTy  = bufElem.[bv]
                    let sz      = elemSize elemTy
                    let idxId   = compileExpr idxExpr
                    let sizeId  = bld.Fresh()
                    bld.Emit(Instr.Const(sizeId, Scalar I32, CI32 (int32 sz)))
                    let offId   = bld.Fresh()
                    bld.Emit(Instr.Bin(offId, Scalar I32, BinOp.Mul, idxId, sizeId))
                    let valId   = compileExpr value
                    bld.Emit(Instr.StoreBuffer(binding, offId, valId))
                | _ -> failwithf "buffer set on non-Buf target: %A" target
            | Value(_, t) when t = typeof<unit> ->
                // F# emits Value(null, unit) as a trailing nop in some
                // quotation positions; treat as no-op.
                ()
            | _ -> failwithf "compileStmt: unsupported %A" e

        compileStmt body
        bld.Emit(Instr.Return)

        {
            Name     = name
            Stage    = Compute localSize
            Inputs   = []
            Outputs  = []
            Uniforms = []
            Buffers  = List.ofSeq bufList
            Textures = []
            SharedBytes = 0
            Body     = bld.Take()
            NextId   = bld.NextId
        }
