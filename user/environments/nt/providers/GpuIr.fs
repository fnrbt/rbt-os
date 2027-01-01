/// 100% Pure-F# `rbt-gpu` Common IR (`module Gpu.Ir`), ABI/AST-identical to
/// `/home/rbt-dev/worktrees/gordev/rbt-gpu/src/Core/Ir.fs`, written without
/// BCL `Dictionary`/`HashSet`/`Stack`/`StringBuilder` so it compiles cleanly
/// under pinned `rbtc --shared --target x86_64-windows` AND hosted .NET / FSI.
///
/// `DxbcReader.fs` targets `Gpu.Ir` directly and compiles unchanged against
/// EITHER this file (for `rbtc` native Win64 `rbt_nt.dll`) OR real
/// `rbt-gpu/src/Core/Ir.fs` (verified in FSI against `rbt-gpu`'s `SoftwareDevice`
/// and `Gpu.Virgl` TGSI emitter!).
module Gpu.Ir

type ScalarTy =
    | F32
    | I32
    | U32
    | Bool

type Ty =
    | Scalar of ScalarTy
    | Vec of ScalarTy * int
    | Ptr of Ty

[<RequireQualifiedAccess>]
type BinOp =
    | Add | Sub | Mul | Div | Rem
    | And | Or | Xor
    | Shl | LShr | AShr
    | Eq | Ne | Lt | Le | Gt | Ge
    | Min | Max
    | Dot
    | Pow
    | Atan2
    | Step
    | Cross
    | Reflect
    | Distance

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
    | Tan | Asin | Acos | Atan
    | Fract | Sign | Round
    | BitNot
    | FToI | FToU | IToF | UToF
    | BitcastFToI | BitcastIToF | BitcastFToU | BitcastUToF
    | Length | Normalize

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
    | NumWorkgroupsX
    | NumWorkgroupsY
    | NumWorkgroupsZ
    | VertexIndex
    | InstanceIndex
    | FragCoord
    | FrontFacing
    | Position
    | FragDepth

type ValueId = int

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
    | Extract of ValueId * Ty * ValueId * int
    | Insert of ValueId * Ty * ValueId * int * ValueId
    | Compose of ValueId * Ty * ValueId list
    | Select of ValueId * Ty * ValueId * ValueId * ValueId
    | AllocLocal of ValueId * Ty
    | LoadLocal of ValueId * Ty * ValueId
    | StoreLocal of ValueId * ValueId
    | LoadInput of ValueId * Ty * int
    | LoadBuiltin of ValueId * Ty * Builtin
    | StoreOutput of int * ValueId
    | StoreBuiltin of Builtin * ValueId
    | LoadUniform of ValueId * Ty * int * int
    | LoadUniformOffset of ValueId * Ty * int * int * ValueId
    | LoadBuffer of ValueId * Ty * int * ValueId
    | StoreBuffer of int * ValueId * ValueId
    | SampleTexture of ValueId * Ty * int * ValueId
    | SampleTextureLod of ValueId * Ty * int * ValueId * ValueId
    | SampleTextureWithSampler of ValueId * Ty * texBinding: int * sampBinding: int * uv: ValueId
    | SampleTextureLodWithSampler of ValueId * Ty * texBinding: int * sampBinding: int * uv: ValueId * lod: ValueId
    | TexelFetch of ValueId * Ty * int * ValueId * ValueId
    | TextureSize of ValueId * Ty * int * ValueId
    | Dfdx of ValueId * Ty * ValueId
    | Dfdy of ValueId * Ty * ValueId
    | Discard
    | LoadShared of ValueId * Ty * ValueId
    | StoreShared of ValueId * ValueId
    | AtomicBuffer of ValueId * Ty * AtomicOp * int * ValueId * ValueId
    | AtomicShared of ValueId * Ty * AtomicOp * ValueId * ValueId
    | Barrier
    | LoadImage of ValueId * Ty * int * ValueId
    | StoreImage of int * ValueId * ValueId
    | If of ValueId * Block * Block
    | Loop of Block
    | Break
    | Continue
    | Return
    | MatrixTimesVector of ValueId * Ty * ValueId list * ValueId
    | SampleCubeWithSampler of ValueId * Ty * texBinding: int * sampBinding: int * direction: ValueId

and Block = { Instrs: Instr list }

type Stage =
    | Vertex
    | Fragment
    | Compute of localSize: (int * int * int)

type InputDecl = { Index: int; Ty: Ty; Name: string }
type OutputDecl = { Index: int; Ty: Ty; Name: string }
type UniformDecl = { Set: int; Binding: int; Ty: Ty; Name: string }
type BufferDecl = { Binding: int; ElementTy: Ty; Name: string }
type TextureDecl = { Binding: int; Name: string }

type Kernel = {
    Name: string
    Stage: Stage
    Inputs: InputDecl list
    Outputs: OutputDecl list
    Uniforms: UniformDecl list
    Buffers: BufferDecl list
    Textures: TextureDecl list
    Body: Block
    NextId: ValueId
    SharedBytes: int
}

module Validate =

    let private containsInt (xs: int list) (v: int) : bool =
        let mutable cur = xs
        let mutable found = false
        while not found && not (List.isEmpty cur) do
            if List.head cur = v then found <- true
            cur <- List.tail cur
        found

    let private containsPair (xs: (int * int) list) (s: int) (b: int) : bool =
        let mutable cur = xs
        let mutable found = false
        while not found && not (List.isEmpty cur) do
            let (a, c) = List.head cur
            if a = s && c = b then found <- true
            cur <- List.tail cur
        found

    /// Validate SSA def-before-use, no redefinition, valid binding/slot references,
    /// AllocLocal targets, stage-legal builtins/ops, and Break/Continue inside loops.
    let kernel (k: Kernel) : Result<unit, string> =
        if k.NextId < 0 || k.NextId > 1000000 then Error "invalid NextId"
        else
            let bufBindings = k.Buffers |> List.map (fun b -> b.Binding)
            let imgBindings = k.Textures |> List.map (fun t -> t.Binding)
            let uniBindings = k.Uniforms |> List.map (fun u -> (u.Set, u.Binding))
            let inputSlots = k.Inputs |> List.map (fun d -> d.Index)
            let outputSlots = k.Outputs |> List.map (fun d -> d.Index)
            let defined = Array.zeroCreate<bool> (max 1 k.NextId)
            let isLocal = Array.zeroCreate<bool> (max 1 k.NextId)
            let mutable err : string option = None
            let fail msg = if err.IsNone then err <- Some msg
            let useVal v =
                if v < 0 || v >= k.NextId || not defined.[v] then
                    fail "use of undefined SSA value"
            let define v =
                if v < 0 || v >= k.NextId then fail "value id out of NextId range"
                elif defined.[v] then fail "redefinition of SSA value"
                else defined.[v] <- true
            let checkLocal slot =
                if slot < 0 || slot >= k.NextId || not isLocal.[slot] then
                    fail "local operand is not an AllocLocal slot"
            let checkLoadBuiltin btn =
                match k.Stage, btn with
                | Vertex, (Builtin.VertexIndex | Builtin.InstanceIndex) -> ()
                | Fragment, (Builtin.FragCoord | Builtin.FrontFacing) -> ()
                | Compute _, (Builtin.WorkitemIdX | Builtin.WorkitemIdY | Builtin.WorkitemIdZ
                            | Builtin.WorkgroupIdX | Builtin.WorkgroupIdY | Builtin.WorkgroupIdZ
                            | Builtin.GlobalInvocationIdX | Builtin.GlobalInvocationIdY | Builtin.GlobalInvocationIdZ
                            | Builtin.NumWorkgroupsX | Builtin.NumWorkgroupsY | Builtin.NumWorkgroupsZ) -> ()
                | _ -> fail "builtin not valid for stage"
            let checkStoreBuiltin btn =
                match k.Stage, btn with
                | Vertex, Builtin.Position -> ()
                | Fragment, Builtin.FragDepth -> ()
                | _ -> fail "cannot store builtin in this stage"
            let rec checkBlock (loopDepth: int) (b: Block) =
                let mutable cur = b.Instrs
                while err.IsNone && not (List.isEmpty cur) do
                    let i = List.head cur
                    cur <- List.tail cur
                    match i with
                    | Instr.AllocLocal (v, _) -> define v; if v >= 0 && v < isLocal.Length then isLocal.[v] <- true
                    | Instr.LoadLocal (v, _, slot) -> checkLocal slot; define v
                    | Instr.StoreLocal (slot, x) -> checkLocal slot; useVal x
                    | Instr.Const (v, _, _) -> define v
                    | Instr.Bin (v, _, _, x, y) -> useVal x; useVal y; define v
                    | Instr.Un (v, _, _, x) -> useVal x; define v
                    | Instr.Extract (v, _, x, _) -> useVal x; define v
                    | Instr.Insert (v, _, x, _, y) -> useVal x; useVal y; define v
                    | Instr.Compose (v, _, xs) ->
                        let mutable xsCur = xs
                        while not (List.isEmpty xsCur) do
                            useVal (List.head xsCur)
                            xsCur <- List.tail xsCur
                        define v
                    | Instr.Select (v, _, c, a, b) -> useVal c; useVal a; useVal b; define v
                    | Instr.LoadInput (v, _, idx) ->
                        if not (containsInt inputSlots idx) then fail "unknown input slot"
                        define v
                    | Instr.StoreOutput (idx, v) ->
                        if not (containsInt outputSlots idx) then fail "unknown output slot"
                        useVal v
                    | Instr.LoadBuiltin (v, _, btn) -> checkLoadBuiltin btn; define v
                    | Instr.StoreBuiltin (btn, v) -> checkStoreBuiltin btn; useVal v
                    | Instr.LoadUniform (v, _, s, b) ->
                        if not (containsPair uniBindings s b) then fail "unknown uniform binding"
                        define v
                    | Instr.LoadUniformOffset (v, _, s, b, off) ->
                        if not (containsPair uniBindings s b) then fail "unknown uniform binding"
                        useVal off; define v
                    | Instr.LoadBuffer (v, _, b, off) ->
                        if not (containsInt bufBindings b) then fail "unknown buffer binding"
                        useVal off; define v
                    | Instr.StoreBuffer (b, off, v) ->
                        if not (containsInt bufBindings b) then fail "unknown buffer binding"
                        useVal off; useVal v
                    | Instr.SampleTexture (v, _, b, uv) ->
                        if not (containsInt imgBindings b) then fail "unknown texture binding"
                        useVal uv; define v
                    | Instr.SampleTextureLod (v, _, b, uv, lod) ->
                        if not (containsInt imgBindings b) then fail "unknown texture binding"
                        useVal uv; useVal lod; define v
                    | Instr.SampleTextureWithSampler (v, _, tb, _, uv) ->
                        if not (containsInt imgBindings tb) then fail "unknown texture binding"
                        useVal uv; define v
                    | Instr.SampleTextureLodWithSampler (v, _, tb, _, uv, lod) ->
                        if not (containsInt imgBindings tb) then fail "unknown texture binding"
                        useVal uv; useVal lod; define v
                    | Instr.TexelFetch (v, _, b, c, lod) ->
                        if not (containsInt imgBindings b) then fail "unknown texture binding"
                        useVal c; useVal lod; define v
                    | Instr.TextureSize (v, _, b, lod) ->
                        if not (containsInt imgBindings b) then fail "unknown texture binding"
                        useVal lod; define v
                    | Instr.Dfdx (v, _, x) | Instr.Dfdy (v, _, x) ->
                        if k.Stage <> Fragment then fail "derivative outside Fragment stage"
                        useVal x; define v
                    | Instr.Discard ->
                        if k.Stage <> Fragment then fail "discard outside Fragment stage"
                    | Instr.LoadShared (v, _, off) -> useVal off; define v
                    | Instr.StoreShared (off, v) -> useVal off; useVal v
                    | Instr.AtomicBuffer (v, _, _, b, off, x) ->
                        if not (containsInt bufBindings b) then fail "unknown buffer binding"
                        useVal off; useVal x; define v
                    | Instr.AtomicShared (v, _, _, off, x) -> useVal off; useVal x; define v
                    | Instr.Barrier -> ()
                    | Instr.LoadImage (v, _, b, c) ->
                        if not (containsInt imgBindings b) then fail "unknown image binding"
                        useVal c; define v
                    | Instr.StoreImage (b, c, v) ->
                        if not (containsInt imgBindings b) then fail "unknown image binding"
                        useVal c; useVal v
                    | Instr.If (c, t, e) -> useVal c; checkBlock loopDepth t; checkBlock loopDepth e
                    | Instr.Loop body -> checkBlock (loopDepth + 1) body
                    | Instr.Break -> if loopDepth <= 0 then fail "Break outside Loop"
                    | Instr.Continue -> if loopDepth <= 0 then fail "Continue outside Loop"
                    | Instr.Return -> ()
                    | Instr.MatrixTimesVector (v, _, cols, w) ->
                        let mutable cCur = cols
                        while not (List.isEmpty cCur) do
                            useVal (List.head cCur)
                            cCur <- List.tail cCur
                        useVal w; define v
                    | Instr.SampleCubeWithSampler (v, _, tb, _, d) ->
                        if not (containsInt imgBindings tb) then fail "unknown cube texture binding"
                        useVal d; define v
            checkBlock 0 k.Body
            match err with
            | Some msg -> Error msg
            | None -> Ok ()
