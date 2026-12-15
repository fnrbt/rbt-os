module Gpu.IrKernels

// Hand-built IR kernels. These are the first programs the rest of the
// pipeline (interpreter, AMD lowering, GLSL emitter) is expected to handle.
// When the F# quotation frontend exists, it will produce kernels of this
// shape automatically.

open Gpu.Ir

/// Pointwise `c[i] = op(a[i], b[i])` over i32 arrays, single workgroup of
/// `localSize.x` lanes. Buffers: 0 = a, 1 = b, 2 = c.
///
/// Body (in pseudo):
///     tid    = workitem_id.x        : i32
///     four   = 4                    : i32
///     off    = tid * four           : i32
///     ax     = load buf[0] off      : i32
///     bx     = load buf[1] off      : i32
///     r      = op ax bx             : i32
///     store buf[2] off <- r
///     ret
/// Generic version: same shape as pointwiseBinaryI32 but parameterised on
/// the element type (i32 or f32). The byte-offset compute stays i32 even
/// for f32 buffers (sizeof(f32) == 4 == sizeof(i32)).
let pointwiseBinary (sty: ScalarTy) (op: BinOp) (waveSize: int) : Kernel =
    let b = Builder()
    let tid   = b.Fresh() in b.Emit(Instr.LoadBuiltin(tid, Scalar I32, Builtin.WorkitemIdX))
    let four  = b.Fresh() in b.Emit(Instr.Const(four, Scalar I32, CI32 4))
    let off   = b.Fresh() in b.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four))
    let ax    = b.Fresh() in b.Emit(Instr.LoadBuffer(ax, Scalar sty, 0, off))
    let bx    = b.Fresh() in b.Emit(Instr.LoadBuffer(bx, Scalar sty, 1, off))
    let r     = b.Fresh() in b.Emit(Instr.Bin(r, Scalar sty, op, ax, bx))
    b.Emit(Instr.StoreBuffer(2, off, r))
    b.Emit(Instr.Return)
    {
        Name     = sprintf "pointwise_%A_%A" op sty
        Stage    = Compute (waveSize, 1, 1)
        Inputs   = []
        Outputs  = []
        Uniforms = []
        Buffers  =
            [ { Binding = 0; ElementTy = Scalar sty; Name = "a" }
              { Binding = 1; ElementTy = Scalar sty; Name = "b" }
              { Binding = 2; ElementTy = Scalar sty; Name = "c" } ]
        Textures = []
        SharedBytes = 0
        Body     = b.Take()
        NextId   = b.NextId
    }

let pointwiseBinaryI32 (op: BinOp) (waveSize: int) : Kernel =
    let b = Builder()
    let tid   = b.Fresh() in b.Emit(Instr.LoadBuiltin(tid, Scalar I32, Builtin.WorkitemIdX))
    let four  = b.Fresh() in b.Emit(Instr.Const(four, Scalar I32, CI32 4))
    let off   = b.Fresh() in b.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four))
    let ax    = b.Fresh() in b.Emit(Instr.LoadBuffer(ax, Scalar I32, 0, off))
    let bx    = b.Fresh() in b.Emit(Instr.LoadBuffer(bx, Scalar I32, 1, off))
    let r     = b.Fresh() in b.Emit(Instr.Bin(r, Scalar I32, op, ax, bx))
    b.Emit(Instr.StoreBuffer(2, off, r))
    b.Emit(Instr.Return)
    {
        Name     = sprintf "pointwise_%A_i32" op
        Stage    = Compute (waveSize, 1, 1)
        Inputs   = []
        Outputs  = []
        Uniforms = []
        Buffers  =
            [ { Binding = 0; ElementTy = Scalar I32; Name = "a" }
              { Binding = 1; ElementTy = Scalar I32; Name = "b" }
              { Binding = 2; ElementTy = Scalar I32; Name = "c" } ]
        Textures = []
        SharedBytes = 0
        Body     = b.Take()
        NextId   = b.NextId
    }
