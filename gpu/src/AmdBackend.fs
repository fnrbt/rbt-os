module Gpu.AmdBackend

// AMD GCN3 backend: lower a small set of kernel shapes to GCN3 Instr lists
// and from there to bytes via Gpu.AmdGcn3.encode.
//
// This is deliberately tiny — one kernel shape (pointwise binary op on i32
// arrays) — and uses fixed register conventions identical to what LLVM 20
// produces for the equivalent kernel. That lets us prove the path
//
//   high-level spec  ->  Instr list  ->  bytes
//
// produces bytes byte-identical to LLVM's, *without* needing the IR or the
// quotation frontend yet. Once IR exists, this becomes one of the lowering
// rules behind it.

open Gpu.AmdGcn3

/// Which binary op to compute pointwise.
[<RequireQualifiedAccess>]
type PointwiseOp =
    | Add        // v_add_u32, VOP2
    | MulLo      // v_mul_lo_u32, VOP3a
    | AddF32     // v_add_f32, VOP2
    | MulF32     // v_mul_f32, VOP2

/// Spec for `c[i] = op(a[i], b[i])` over 32-bit integer elements.
type PointwiseKernel = {
    Op: PointwiseOp
}

/// Emit the kernel as a GCN3 Instr list.
///
/// Register conventions (match LLVM 20's output for this shape):
///   - Entry: s[8:9] = kernarg pointer; v0 = workitem_id.x; EXEC = all ones.
///   - Kernargs at +0x00 = a ptr (8B), +0x08 = b ptr (8B), +0x10 = c ptr (8B).
///   - Working registers:
///       s[0:3] = [a_lo, a_hi, b_lo, b_hi]
///       s[4:5] = [c_lo, c_hi]
///       v4     = byte offset (tid << 2)
///       v[0:1] = scratch pointer
///       v5     = loaded a[i]
///       v2     = loaded b[i] / accumulator / stored c[i]
///       v3     = scratch
let emitPointwise (k: PointwiseKernel) : Instr list =
    let opInstr =
        match k.Op with
        | PointwiseOp.Add    -> Instr.VAddU32(2, OpVgpr 5, 2)
        | PointwiseOp.MulLo  -> Instr.VMulLoU32(2, OpVgpr 5, OpVgpr 2)
        | PointwiseOp.AddF32 -> Instr.VAddF32(2, OpVgpr 5, 2)
        | PointwiseOp.MulF32 -> Instr.VMulF32(2, OpVgpr 5, 2)
    [
        // 1. Load pointers from kernargs.
        Instr.SLoadDword(4, 0, 4, 0x00, false)              // s[0:3] = [a, b]
        Instr.SLoadDword(2, 4, 4, 0x10, false)              // s[4:5] = c
        // 2. Compute per-lane byte offset.
        Instr.VLshlRevB32(4, OpInlineInt 2, 0)              // v4 = v0 << 2
        Instr.SWaitcnt(0xF, 0x7, 0)                         // wait kernargs
        // 3. Build &a[i] in v[0:1].
        Instr.VMovB32(1, OpSgpr 1)
        Instr.VAddU32(0, OpSgpr 0, 4)
        Instr.VAddcU32(1, OpInlineInt 0, 1)
        // 4. Build &b[i] in v[2:3].
        Instr.VMovB32(3, OpSgpr 3)
        Instr.VAddU32(2, OpSgpr 2, 4)
        Instr.VAddcU32(3, OpInlineInt 0, 3)
        // 5. Load a[i] -> v5, b[i] -> v2.
        Instr.FlatLoadDword(5, 0)
        Instr.FlatLoadDword(2, 2)
        // 6. Build &c[i] in v[0:1].
        Instr.VMovB32(1, OpSgpr 5)
        Instr.VAddU32(0, OpSgpr 4, 4)
        Instr.VAddcU32(1, OpInlineInt 0, 1)
        // 7. Wait for both loads, do the op, store.
        Instr.SWaitcnt(0, 0x7, 0xF)
        opInstr
        Instr.FlatStoreDword(0, 2)
        Instr.SEndpgm
    ]

/// Emit and encode in one step.
let emitBytes (k: PointwiseKernel) : uint32 [] =
    emitPointwise k |> encode

// --- IR lowering ------------------------------------------------------------

open Gpu.Ir

/// Recognise the canonical "pointwise binary op on i32 buffers" IR shape and
/// lower it to GCN3 by reusing emitPointwise. The pattern is intentionally
/// narrow: this is the seed lowering, not a general code generator. As the
/// IR grows, this function grows alongside it (or gets replaced by a real
/// reg-allocating instruction selector).
///
/// Returns Ok bytes on success, Error msg if the kernel doesn't match the
/// expected shape — so the caller can fall back or report cleanly.
let lowerKernel (k: Kernel) : Result<AmdGcn3.Instr list, string> =
    // Validate first so we don't crash on a malformed IR.
    match Validate.kernel k with
    | Error e -> Error (sprintf "ir validation: %s" e)
    | Ok () ->

    let isCompute64 =
        match k.Stage with
        | Compute (64, 1, 1) -> true
        | _                  -> false
    if not isCompute64 then
        Error "lowerKernel: only Compute<64,1,1> supported in seed lowering"
    else

    let buffers = k.Buffers
    let bindings = buffers |> List.map (fun b -> b.Binding) |> List.sort
    if bindings <> [0; 1; 2] then
        Error (sprintf "lowerKernel: expected bindings [0;1;2], got %A" bindings)
    else

    let elemTy =
        match buffers with
        | first :: _ -> first.ElementTy
        | []         -> Scalar I32
    let allSame = buffers |> List.forall (fun b -> b.ElementTy = elemTy)
    if not allSame then
        Error "lowerKernel: all buffers must have the same element type"
    else
    let scalarTy =
        match elemTy with
        | Scalar I32 -> Some I32
        | Scalar F32 -> Some F32
        | _          -> None
    match scalarTy with
    | None -> Error (sprintf "lowerKernel: unsupported elem ty %A" elemTy)
    | Some sty ->

    // Walk the body and detect the pattern, extracting the BinOp.
    let body = k.Body.Instrs
    let pattern =
        // Expect: LoadBuiltin(workitem_id.x), Const 4 (i32), Mul, LoadBuffer 0,
        //         LoadBuffer 1, Bin(op), StoreBuffer 2, Return.
        // The offset compute is always i32 regardless of element type; only
        // the LoadBuffer/Bin/StoreBuffer triple's type follows `sty`.
        let opCell = ref None
        let bad msg = opCell := Some (Error msg)
        let ok op   = opCell := Some (Ok op)
        let isWorkitemX =
            function Instr.LoadBuiltin(_, _, Builtin.WorkitemIdX) -> true | _ -> false
        let isConst4 =
            function Instr.Const(_, Scalar I32, CI32 4) -> true | _ -> false
        let isOffsetMul =
            function Instr.Bin(_, Scalar I32, BinOp.Mul, _, _) -> true | _ -> false
        let isLoadBuf (bi: int) =
            function Instr.LoadBuffer(_, Scalar ty', b', _) when ty' = sty && b' = bi -> true | _ -> false
        let isStoreBuf (bi: int) =
            function Instr.StoreBuffer(b', _, _) when b' = bi -> true | _ -> false
        match body with
        | a :: b :: c :: l0 :: l1 :: op :: st :: r :: _ when
                isWorkitemX a && isConst4 b && isOffsetMul c
                && isLoadBuf 0 l0 && isLoadBuf 1 l1
                && isStoreBuf 2 st
                && (match r with Instr.Return -> true | _ -> false) ->
            match op, sty with
            | Instr.Bin(_, Scalar ty', BinOp.Add, _, _), I32 when ty' = sty -> ok PointwiseOp.Add
            | Instr.Bin(_, Scalar ty', BinOp.Mul, _, _), I32 when ty' = sty -> ok PointwiseOp.MulLo
            | Instr.Bin(_, Scalar ty', BinOp.Add, _, _), F32 when ty' = sty -> ok PointwiseOp.AddF32
            | Instr.Bin(_, Scalar ty', BinOp.Mul, _, _), F32 when ty' = sty -> ok PointwiseOp.MulF32
            | other, _ -> bad (sprintf "unsupported reduction op: %A" other)
        | _ -> bad "body does not match pointwise pattern"
        match !opCell with
        | Some r -> r
        | None   -> Error "internal: pattern checker did not set result"

    match pattern with
    | Error msg -> Error msg
    | Ok op     -> Ok (emitPointwise { Op = op })

/// Standard lowering pipeline: validate → CSE → pattern-match → emit.
let lowerKernelBytes (k: Kernel) : Result<uint32 [], string> =
    k
    |> Optimize.cse
    |> lowerKernel
    |> Result.map (List.toSeq >> AmdGcn3.encode)
