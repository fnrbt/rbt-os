module Gpu.IntelBackendTests

// IR -> Gen12 backend tests. Every kernel here is
//   1. compiled by IntelBackend,
//   2. decoded and printed by our disassembler (no decode errors, and every
//      instruction re-encodes to the same bits),
//   3. run on the Gen12 EU emulator through the same dispatch harness as the
//      Mesa corpus, against a CPU reference (Ir.Interp where it covers the
//      kernel, a hand-written reference otherwise).
// The AMD-backend test kernels (IrKernels.pointwiseBinary*, the quotation
// vadd / abs_like kernels) are included so both backends answer the same
// tests. Agreement with Mesa's gentool is checked offline: `Gpu
// dump-gen12-backend <dir>` writes every kernel here as .bin for
// tools/intel/check_backend.sh.

open System
open System.Collections.Generic
open Gpu.Ir
open Gpu.Intel
open Gpu.IntelTests

let private i32s (a: int[]) = let b = Array.zeroCreate (a.Length * 4) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b
let private f32s (a: float32[]) = let b = Array.zeroCreate (a.Length * 4) in Buffer.BlockCopy(a, 0, b, 0, b.Length); b

/// Kernel info for the dispatch harness, from a backend kernel.
let kernelInfo (name: string) (g: IntelBackend.Gen12Kernel) : KernelInfo =
    let (x, y, z) = g.LocalSize
    { Name = name; Simd = g.Simd; Bin = g.Code; LocalSize = [| x; y; z |]
      TotalShared = g.SharedBytes; TotalScratch = g.ScratchBytes; UserPushBytes = 0
      CrossRegs = g.CrossThreadRegs; PerRegs = g.PerThreadRegs
      CrossDwords = 0; SubgroupIdIndex = 0; GenerateLocalId = 0; WalkOrder = 0 }

/// Kernel info for the dispatch harness from a GKP package alone.
let packageInfo (p: Gen12Package.Package) : KernelInfo =
    let (x, y, z) = p.LocalSize
    let sub =
        p.Curbe |> List.tryFind (fun c -> c.PerThread && c.Kind = Gen12Package.CurbeKind.ThreadIndex)
        |> Option.map (fun c -> c.ByteOffset / 4) |> Option.defaultValue -1
    { Name = p.Name; Simd = p.Simd; Bin = p.Isa; LocalSize = [| x; y; z |]
      TotalShared = p.SlmBytes; TotalScratch = p.ScratchBytes; UserPushBytes = 0
      CrossRegs = p.CrossThreadRegs; PerRegs = p.PerThreadRegs
      CrossDwords = 0; SubgroupIdIndex = sub; GenerateLocalId = 0; WalkOrder = 0 }

/// Our disassembler must decode the kernel cleanly and every instruction must
/// re-encode bit-exactly.
let private checkDisasm (code: byte[]) : Result<unit, string> =
    let errs = List<string>()
    let mutable res = Ok ()
    for k in 0 .. code.Length / 16 - 1 do
        let w0 = BitConverter.ToUInt64(code, 16 * k)
        let w1 = BitConverter.ToUInt64(code, 16 * k + 8)
        let inst = Gen12Decode.decodeInst Gen12Types.gfx12 w0 w1 errs
        if res = Ok () && Gen12Encode.encodeInst inst <> (w0, w1) then
            res <- Error (sprintf "inst %d does not round-trip" k)
    if errs.Count > 0 then Error (sprintf "decode errors: %s" (String.Join("; ", errs)))
    else
        let text = Gen12Print.disassemble Gen12Types.gfx12 Gen12Print.PrintFlags.None code
        if text.Contains "illegal" then Error "disassembly contains illegal instructions" else res

/// Buffer contents per binding, element count n.
type private Case = {
    Name: string
    Kernel: Kernel
    Groups: int
    Inputs: (int * byte[]) list
    /// Reference: inputs -> expected output buffers (binding, bytes).
    Expect: Dictionary<int, byte[]> -> (int * byte[]) list
    /// Float tolerance (ulp-free absolute), 0 = exact bits.
    Tol: float32
    /// Images bound (bti, surface format, width, height, linear texels);
    /// the reference may name them like buffers.
    Images: (int * int * int * int * byte[]) list
    Opts: IntelBackend.Options
    /// Target device (gfx12 unless a gen125_ variant).
    Dev: Gen12Types.DevInfo
}

let private interpRef (k: Kernel) (outs: int list) (bufs: Dictionary<int, byte[]>) =
    let d = Dictionary<int, byte[]>()
    for kv in bufs do d.[kv.Key] <- Array.copy kv.Value
    Ir.Interp.runCompute k d |> ignore
    [ for o in outs -> (o, d.[o]) ]

let private compare (tol: float32) (isF: bool) (what: string) (exp: byte[]) (got: byte[]) : Result<unit, string> =
    let n = exp.Length / 4
    let mutable res = Ok ()
    for i in 0 .. n - 1 do
        if res = Ok () then
            let e = BitConverter.ToUInt32(exp, 4 * i)
            let g = BitConverter.ToUInt32(got, 4 * i)
            let ok =
                if e = g then true
                elif isF && tol > 0.0f then
                    let ef = BitConverter.UInt32BitsToSingle e
                    let gf = BitConverter.UInt32BitsToSingle g
                    abs (ef - gf) <= tol * max 1.0f (abs ef)
                else false
            if not ok then
                res <- Error (sprintf "%s[%d]: expected 0x%08x got 0x%08x" what i e g)
    res

let private runCaseWith (patch: byte[] -> byte[]) (c: Case) : Result<unit, string> =
    match IntelBackend.compileKernelFor c.Dev c.Opts c.Kernel with
    | Error e -> Error ("compile: " + e)
    | Ok g0 ->
        let g = { g0 with Code = patch g0.Code }
        // dispatch from the GKP package only (as a driver would)
        match Gen12Package.read (Gen12Package.write (IntelBackend.toPackage c.Kernel g)) with
        | Error e -> Error ("package: " + e)
        | Ok pkg ->
        match checkDisasm pkg.Isa with
        | Error e -> Error e
        | Ok () ->
            let d = Dispatch(packageInfo pkg)
            let inputs = Dictionary<int, byte[]>()
            let vas = Dictionary<int, uint64>()
            for (b, data) in c.Inputs do
                inputs.[b] <- data
                vas.[b] <- d.BindBuffer b (Array.copy data)
            let imgs = Dictionary<int, uint64 * int * int>()
            for (b, _, w, h, data) in c.Images do
                inputs.[b] <- data
                let fmt = (pkg.Bindings |> List.find (fun x -> x.Bti = b)).Format
                imgs.[b] <- (d.BindImage b fmt w h 4 0 (Array.copy data), w, h)
            match IntelTests.onDev c.Dev (fun () -> d.Run (c.Groups, 1, 1)) with
            | Error e -> Error ("emu: " + e)
            | Ok _ ->
                let isF =
                    c.Kernel.Buffers |> List.exists (fun b -> b.ElementTy = Scalar F32)
                let mutable res = Ok ()
                for (b, exp) in c.Expect inputs do
                    if res = Ok () then
                        let got =
                            match imgs.TryGetValue b with
                            | true, (va, w, h) -> d.ReadImage va w h 4 0
                            | _ -> d.Mem.Get vas.[b] exp.Length
                        res <- compare c.Tol isF (sprintf "buf%d" b) exp got
                res

let private runCase (c: Case) () = runCaseWith id c

/// With its SWSB waits stripped, every backend kernel must be caught by the
/// emulator's strict mode (and pass with them, above).
let private runCaseStripped (c: Case) () =
    match runCaseWith IntelTests.stripSwsbWaits c with
    | Error e when e.Contains "SWSB hazard" -> Ok ()
    | Error e -> Error ("expected a SWSB hazard, got: " + e)
    | Ok () -> Error "stripped SWSB waits were not detected"

// --- kernels -------------------------------------------------------------------

let private N = 64

let private pointwiseCase (sty: ScalarTy) (op: BinOp) : Case =
    let k = IrKernels.pointwiseBinary sty op N
    let r = Random((sprintf "%A%A" op sty) |> Seq.sumBy int)
    let a, b =
        match sty with
        | F32 ->
            f32s (Array.init N (fun _ -> float32 (r.NextDouble() * 200.0 - 100.0))),
            f32s (Array.init N (fun i -> if i = 3 then 0.0f else float32 (r.NextDouble() * 200.0 - 100.0)))
        | _ ->
            let shift = op = BinOp.Shl || op = BinOp.AShr || op = BinOp.LShr
            i32s (Array.init N (fun i -> if i < 4 then [| Int32.MinValue; Int32.MaxValue; -1; 0 |].[i] else r.Next(Int32.MinValue, Int32.MaxValue))),
            i32s (Array.init N (fun i ->
                if shift then r.Next(0, 32)
                elif i < 4 then [| -1; 2; Int32.MinValue; 7 |].[i]
                else
                    let v = (if op = BinOp.Div || op = BinOp.Rem then (if i % 3 = 0 then r.Next(-50, 50) else r.Next(-70000, 70000))
                             else r.Next(Int32.MinValue, Int32.MaxValue))
                    if v = 0 then 3 else v))
    { Name = k.Name; Kernel = k; Groups = 1
      Inputs = [ (0, a); (1, b); (2, Array.zeroCreate (N * 4)) ]
      Expect = interpRef k [ 2 ]
      Tol = (if sty = F32 && op = BinOp.Div then 4e-7f else 0.0f); Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

let private quotationCases () : Case list =
    let vaddI =
        <@ fun (a: Quotation.Buf<int32>) (b: Quotation.Buf<int32>) (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let vaddF =
        <@ fun (a: Quotation.Buf<float32>) (b: Quotation.Buf<float32>) (c: Quotation.Buf<float32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    let absLike =
        <@ fun (a: Quotation.Buf<int32>) (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              let x = a.[i]
              if x > 0 then c.[i] <- x * 2 else c.[i] <- -x @>
    let nested =
        <@ fun (a: Quotation.Buf<int32>) (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              let x = a.[i]
              if x > 0 then
                  if x > 100 then c.[i] <- x - 100 else c.[i] <- x + 1000
              else
                  if x < -100 then c.[i] <- 7 @>
    let relu =
        <@ fun (a: Quotation.Buf<float32>) (c: Quotation.Buf<float32>) ->
              let i = Quotation.workitemX ()
              let x = a.[i]
              if x > 0.0f then c.[i] <- x * 0.5f else c.[i] <- 0.0f - x @>
    let gid =
        <@ fun (a: Quotation.Buf<int32>) (c: Quotation.Buf<int32>) ->
              let i = Quotation.globalIdX ()
              c.[i] <- a.[i] * 3 + Quotation.workgroupX () @>
    let mk name (q: Microsoft.FSharp.Quotations.Expr) nbuf isF groups useInterp (hand: Dictionary<int, byte[]> -> (int * byte[]) list) =
        let k = Quotation.Compile.kernel name (N, 1, 1) q |> Ir.Optimize.cse
        let r = Random(name.Length)
        let n = N * groups
        let data () =
            if isF then f32s (Array.init n (fun _ -> float32 (r.NextDouble() * 100.0 - 50.0)))
            else i32s (Array.init n (fun _ -> r.Next(-300, 300)))
        let inputs = [ for b in 0 .. nbuf - 2 -> (b, data ()) ] @ [ (nbuf - 1, i32s (Array.create n 5)) ]
        { Name = name; Kernel = k; Groups = groups; Inputs = inputs
          Expect = (if useInterp then interpRef k [ nbuf - 1 ] else hand)
          Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }
    let rdI (d: Dictionary<int, byte[]>) b = Array.init (d.[b].Length / 4) (fun i -> BitConverter.ToInt32(d.[b], 4 * i))
    [ mk "q_vadd_i32" vaddI.Raw 3 false 1 true (fun _ -> [])
      mk "q_vadd_f32" vaddF.Raw 3 true 1 true (fun _ -> [])
      mk "q_abs_like" absLike.Raw 2 false 1 true (fun _ -> [])
      mk "q_nested_if" nested.Raw 2 false 1 true (fun _ -> [])
      mk "q_relu_f32" relu.Raw 2 true 1 true (fun _ -> [])
      mk "q_global_id" gid.Raw 2 false 4 false (fun d ->
          let a = rdI d 0
          [ (1, i32s (Array.init a.Length (fun i -> a.[i] * 3 + i / N))) ]) ]

/// out[i] = op(a[i]) for every float unary op.
let private unaryCase (op: UnOp) (sty: ScalarTy) : Case =
    let b = Builder()
    let tid = b.Fresh() in b.Emit(Instr.LoadBuiltin(tid, Scalar I32, Builtin.WorkitemIdX))
    let four = b.Fresh() in b.Emit(Instr.Const(four, Scalar I32, CI32 4))
    let off = b.Fresh() in b.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four))
    let x = b.Fresh() in b.Emit(Instr.LoadBuffer(x, Scalar sty, 0, off))
    let y = b.Fresh() in b.Emit(Instr.Un(y, Scalar sty, op, x))
    b.Emit(Instr.StoreBuffer(1, off, y))
    b.Emit(Instr.Return)
    let k = { Name = sprintf "unary_%A_%A" op sty; Stage = Compute (N, 1, 1); Inputs = []; Outputs = []; Uniforms = []
              Buffers = [ { Binding = 0; ElementTy = Scalar sty; Name = "a" }; { Binding = 1; ElementTy = Scalar sty; Name = "c" } ]
              Textures = []; Body = b.Take(); NextId = b.NextId; SharedBytes = 0 }
    let r = Random((sprintf "%A" op).Length * 31 + 7)
    let positive = (op = UnOp.Sqrt || op = UnOp.Rsqrt || op = UnOp.Log2)
    let input =
        match sty with
        | F32 -> f32s (Array.init N (fun i ->
                    if i < 6 && not positive then [| 0.5f; -0.5f; 1.5f; -2.5f; 3.0f; -0.0f |].[i]
                    else
                        let v = float32 (r.NextDouble() * 20.0 - 10.0)
                        if positive then abs v + 0.01f else v))
        | _ -> i32s (Array.init N (fun i -> if i = 0 then Int32.MinValue else r.Next(-1000, 1000)))
    let refF (v: float32) : float32 =
        match op with
        | UnOp.Neg -> -v
        | UnOp.Abs -> abs v
        | UnOp.Sqrt -> sqrt v
        | UnOp.Rsqrt -> 1.0f / sqrt v
        | UnOp.Rcp -> 1.0f / v
        | UnOp.Floor -> floor v
        | UnOp.Ceil -> ceil v
        | UnOp.Trunc -> truncate v
        | UnOp.Sin -> sin v
        | UnOp.Cos -> cos v
        | UnOp.Exp2 -> MathF.Pow(2.0f, v)
        | UnOp.Log2 -> MathF.Log2 v
        | UnOp.Not -> failwith "not a float op"
    let refI (v: int) : int =
        match op with
        | UnOp.Neg -> -v
        | UnOp.Abs -> if v = Int32.MinValue then v else abs v
        | UnOp.Not -> ~~~v
        | _ -> failwith "not an int op"
    let exact = op = UnOp.Neg || op = UnOp.Abs || op = UnOp.Floor || op = UnOp.Ceil || op = UnOp.Trunc || op = UnOp.Not
    { Name = k.Name; Kernel = k; Groups = 1
      Inputs = [ (0, input); (1, Array.zeroCreate (N * 4)) ]
      Expect = (fun d ->
          match sty with
          | F32 -> [ (1, f32s (Array.init N (fun i -> refF (BitConverter.ToSingle(d.[0], 4 * i))))) ]
          | _ -> [ (1, i32s (Array.init N (fun i -> refI (BitConverter.ToInt32(d.[0], 4 * i))))) ])
      // the PRM's documented math precision (Gen12Math): relative for
      // INV/SQRT/RSQ/EXP (ULPs), 2^-21 for LOG, absolute 0.0008 for SIN/COS
      Tol = (match op with
             | _ when exact -> 0.0f
             | UnOp.Sin | UnOp.Cos -> 0.0008f
             // (+ half an ULP: the float32 reference is itself rounded)
             | UnOp.Rcp | UnOp.Sqrt -> 1.8e-7f
             | UnOp.Rsqrt | UnOp.Exp2 -> 4.2e-7f
             | UnOp.Log2 -> 6e-7f
             | _ -> 1e-5f); Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// c[i] = (a[i] < b[i]) ? a[i] * 2 : b[i] - a[i]    (Select + compare)
let private selectCase () : Case =
    let b = Builder()
    let tid = b.Fresh() in b.Emit(Instr.LoadBuiltin(tid, Scalar I32, Builtin.WorkitemIdX))
    let four = b.Fresh() in b.Emit(Instr.Const(four, Scalar I32, CI32 4))
    let off = b.Fresh() in b.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four))
    let x = b.Fresh() in b.Emit(Instr.LoadBuffer(x, Scalar I32, 0, off))
    let y = b.Fresh() in b.Emit(Instr.LoadBuffer(y, Scalar I32, 1, off))
    let lt = b.Fresh() in b.Emit(Instr.Bin(lt, Scalar I32, BinOp.Lt, x, y))
    let two = b.Fresh() in b.Emit(Instr.Const(two, Scalar I32, CI32 2))
    let x2 = b.Fresh() in b.Emit(Instr.Bin(x2, Scalar I32, BinOp.Mul, x, two))
    let d = b.Fresh() in b.Emit(Instr.Bin(d, Scalar I32, BinOp.Sub, y, x))
    let s = b.Fresh() in b.Emit(Instr.Select(s, Scalar I32, lt, x2, d))
    b.Emit(Instr.StoreBuffer(2, off, s))
    b.Emit(Instr.Return)
    let k = { Name = "select_lt"; Stage = Compute (N, 1, 1); Inputs = []; Outputs = []; Uniforms = []
              Buffers = [ for i in 0 .. 2 -> { Binding = i; ElementTy = Scalar I32; Name = string i } ]
              Textures = []; Body = b.Take(); NextId = b.NextId; SharedBytes = 0 }
    let r = Random(5)
    { Name = k.Name; Kernel = k; Groups = 1
      Inputs = [ (0, i32s (Array.init N (fun _ -> r.Next(-50, 50))))
                 (1, i32s (Array.init N (fun _ -> r.Next(-50, 50))))
                 (2, Array.zeroCreate (N * 4)) ]
      Expect = interpRef k [ 2 ]; Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// Divergent loop with break and continue, state kept in the buffer:
///   loop { v = c[i]; if v >= a[i] then break;
///          c[i] = v + 1; if (v & 1) = 0 then continue; c[i] = v + 2 }
/// Lane i counts c[i] from 0 up to (about) a[i], each lane a different trip count.
let private loopCase () : Case =
    let mk () = Builder()
    let top = mk ()
    let tid = top.Fresh() in top.Emit(Instr.LoadBuiltin(tid, Scalar I32, Builtin.GlobalInvocationIdX))
    let four = top.Fresh() in top.Emit(Instr.Const(four, Scalar I32, CI32 4))
    let off = top.Fresh() in top.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four))
    let lim = top.Fresh() in top.Emit(Instr.LoadBuffer(lim, Scalar I32, 0, off))
    let one = top.Fresh() in top.Emit(Instr.Const(one, Scalar I32, CI32 1))
    let twoC = top.Fresh() in top.Emit(Instr.Const(twoC, Scalar I32, CI32 2))
    let zero = top.Fresh() in top.Emit(Instr.Const(zero, Scalar I32, CI32 0))
    // body built with the same id space
    let fresh () = top.Fresh()
    let v = fresh ()
    let ge = fresh ()
    let v1 = fresh ()
    let bit = fresh ()
    let even = fresh ()
    let v2 = fresh ()
    let body =
        { Instrs =
            [ Instr.LoadBuffer(v, Scalar I32, 1, off)
              Instr.Bin(ge, Scalar Bool, BinOp.Ge, v, lim)
              Instr.If(ge, { Instrs = [ Instr.Break ] }, { Instrs = [] })
              Instr.Bin(v1, Scalar I32, BinOp.Add, v, one)
              Instr.StoreBuffer(1, off, v1)
              Instr.Bin(bit, Scalar I32, BinOp.And, v, one)
              Instr.Bin(even, Scalar Bool, BinOp.Eq, bit, zero)
              Instr.If(even, { Instrs = [ Instr.Continue ] }, { Instrs = [] })
              Instr.Bin(v2, Scalar I32, BinOp.Add, v, twoC)
              Instr.StoreBuffer(1, off, v2) ] }
    top.Emit(Instr.Loop body)
    top.Emit(Instr.Return)
    let k = { Name = "loop_break_continue"; Stage = Compute (N, 1, 1); Inputs = []; Outputs = []; Uniforms = []
              Buffers = [ { Binding = 0; ElementTy = Scalar I32; Name = "lim" }; { Binding = 1; ElementTy = Scalar I32; Name = "c" } ]
              Textures = []; Body = top.Take(); NextId = top.NextId; SharedBytes = 0 }
    let groups = 2
    let r = Random(9)
    let lims = Array.init (N * groups) (fun i -> if i % 7 = 0 then 0 else r.Next(1, 40))
    let refOne (l: int) =
        let mutable c = 0
        let mutable go = true
        while go do
            let v = c
            if v >= l then go <- false
            else
                c <- v + 1
                if v &&& 1 <> 0 then c <- v + 2
        c
    { Name = k.Name; Kernel = k; Groups = groups
      Inputs = [ (0, i32s lims); (1, Array.zeroCreate (N * groups * 4)) ]
      Expect = (fun _ -> [ (1, i32s (Array.map refOne lims)) ]); Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// 2-D local size: c[lin] = x + 100*y with lin = y*16 + x, over an 16x4 group.
let private local2dCase () : Case =
    let b = Builder()
    let x = b.Fresh() in b.Emit(Instr.LoadBuiltin(x, Scalar I32, Builtin.WorkitemIdX))
    let y = b.Fresh() in b.Emit(Instr.LoadBuiltin(y, Scalar I32, Builtin.WorkitemIdY))
    let c16 = b.Fresh() in b.Emit(Instr.Const(c16, Scalar I32, CI32 16))
    let c100 = b.Fresh() in b.Emit(Instr.Const(c100, Scalar I32, CI32 100))
    let c4 = b.Fresh() in b.Emit(Instr.Const(c4, Scalar I32, CI32 4))
    let yy = b.Fresh() in b.Emit(Instr.Bin(yy, Scalar I32, BinOp.Mul, y, c16))
    let lin = b.Fresh() in b.Emit(Instr.Bin(lin, Scalar I32, BinOp.Add, yy, x))
    let off = b.Fresh() in b.Emit(Instr.Bin(off, Scalar I32, BinOp.Mul, lin, c4))
    let y100 = b.Fresh() in b.Emit(Instr.Bin(y100, Scalar I32, BinOp.Mul, y, c100))
    let v = b.Fresh() in b.Emit(Instr.Bin(v, Scalar I32, BinOp.Add, y100, x))
    b.Emit(Instr.StoreBuffer(0, off, v))
    b.Emit(Instr.Return)
    let k = { Name = "local_2d"; Stage = Compute (16, 4, 1); Inputs = []; Outputs = []; Uniforms = []
              Buffers = [ { Binding = 0; ElementTy = Scalar I32; Name = "c" } ]
              Textures = []; Body = b.Take(); NextId = b.NextId; SharedBytes = 0 }
    { Name = k.Name; Kernel = k; Groups = 1
      Inputs = [ (0, Array.zeroCreate (64 * 4)) ]
      Expect = interpRef k [ 0 ]; Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

let private interpRefGroups (k: Kernel) (groups: int) (outs: int list) (bufs: Dictionary<int, byte[]>) =
    let d = Dictionary<int, byte[]>()
    for kv in bufs do d.[kv.Key] <- Array.copy kv.Value
    Ir.Interp.runComputeGroups k d (groups, 1, 1) |> ignore
    [ for o in outs -> (o, d.[o]) ]

let private computeKernel name (local: int * int * int) (bufs: (int * ScalarTy) list) shared (b: Builder) =
    { Name = name; Stage = Compute local; Inputs = []; Outputs = []; Uniforms = []
      Buffers = [ for (i, t) in bufs -> { Binding = i; ElementTy = Scalar t; Name = sprintf "b%d" i } ]
      Textures = []; Body = b.Take(); NextId = b.NextId; SharedBytes = shared }

/// Shared memory + barriers over a 64-wide group (4 SIMD16 threads):
///   sh[lid] = a[gid]; barrier; c[gid] = sh[63 - lid]
///   atomic add a[gid] into sh[64]; barrier; d[gid] = sh[64] (the group sum)
let private slmCase () : Case =
    let b = Builder()
    let emit f = let v = b.Fresh() in b.Emit(f v); v
    let gid = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.GlobalInvocationIdX))
    let lid = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.WorkitemIdX))
    let four = emit (fun v -> Instr.Const(v, Scalar I32, CI32 4))
    let c63 = emit (fun v -> Instr.Const(v, Scalar I32, CI32 63))
    let sumOff = emit (fun v -> Instr.Const(v, Scalar I32, CI32 256))
    let goff = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, gid, four))
    let loff = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, lid, four))
    let x = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 0, goff))
    b.Emit(Instr.StoreShared(loff, x))
    emit (fun v -> Instr.AtomicShared(v, Scalar I32, AAdd, sumOff, x)) |> ignore
    b.Emit(Instr.Barrier)
    let rl = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Sub, c63, lid))
    let roff = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, rl, four))
    let y = emit (fun v -> Instr.LoadShared(v, Scalar I32, roff))
    b.Emit(Instr.StoreBuffer(1, goff, y))
    let s = emit (fun v -> Instr.LoadShared(v, Scalar I32, sumOff))
    b.Emit(Instr.StoreBuffer(2, goff, s))
    b.Emit(Instr.Return)
    let k = computeKernel "slm_reverse_sum" (64, 1, 1) [ (0, I32); (1, I32); (2, I32) ] 260 b
    let groups = 3
    let r = Random(11)
    { Name = k.Name; Kernel = k; Groups = groups
      Inputs = [ (0, i32s (Array.init (64 * groups) (fun _ -> r.Next(-1000, 1000))))
                 (1, Array.zeroCreate (64 * groups * 4)); (2, Array.zeroCreate (64 * groups * 4)) ]
      Expect = interpRefGroups k groups [ 1; 2 ]; Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// Buffer atomics: order-independent reductions into c[0..5] plus a per-lane
/// fetch-add whose returned old value is stored.
let private atomicCase () : Case =
    let b = Builder()
    let emit f = let v = b.Fresh() in b.Emit(f v); v
    let gid = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.GlobalInvocationIdX))
    let four = emit (fun v -> Instr.Const(v, Scalar I32, CI32 4))
    let five = emit (fun v -> Instr.Const(v, Scalar I32, CI32 5))
    let goff = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, gid, four))
    let x = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 0, goff))
    let ops = [ AAdd; AMin; AMax; AAnd; AOr; AXor ]
    ops |> List.iteri (fun j op ->
        let off = emit (fun v -> Instr.Const(v, Scalar I32, CI32 (4 * j)))
        emit (fun v -> Instr.AtomicBuffer(v, Scalar I32, op, 1, off, x)) |> ignore)
    let ux = emit (fun v -> Instr.LoadBuffer(v, Scalar U32, 0, goff))
    let o6 = emit (fun v -> Instr.Const(v, Scalar I32, CI32 24))
    let o7 = emit (fun v -> Instr.Const(v, Scalar I32, CI32 28))
    emit (fun v -> Instr.AtomicBuffer(v, Scalar U32, AMin, 1, o6, ux)) |> ignore
    emit (fun v -> Instr.AtomicBuffer(v, Scalar U32, AMax, 1, o7, ux)) |> ignore
    let old = emit (fun v -> Instr.AtomicBuffer(v, Scalar I32, AAdd, 2, goff, five))
    b.Emit(Instr.StoreBuffer(3, goff, old))
    b.Emit(Instr.Return)
    let k = computeKernel "atomic_buffer" (64, 1, 1) [ (0, I32); (1, I32); (2, I32); (3, I32) ] 0 b
    let groups = 2
    let n = 64 * groups
    let r = Random(13)
    let init = [| 0; Int32.MaxValue; Int32.MinValue; -1; 0; 0; -1; 0 |]
    { Name = k.Name; Kernel = k; Groups = groups
      Inputs = [ (0, i32s (Array.init n (fun _ -> r.Next(Int32.MinValue, Int32.MaxValue))))
                 (1, i32s init)
                 (2, i32s (Array.init n (fun i -> i * 7)))
                 (3, Array.zeroCreate (n * 4)) ]
      Expect = interpRefGroups k groups [ 1; 2; 3 ]; Tol = 0.0f; Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// Typed images: out(x, y) = in(x, y) * 3 + 1 over a 16x4 R32_UINT image.
let private imageCase () : Case =
    let b = Builder()
    let emit f = let v = b.Fresh() in b.Emit(f v); v
    let x = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.WorkitemIdX))
    let y = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.WorkitemIdY))
    let c = emit (fun v -> Instr.Compose(v, Vec (I32, 2), [ x; y ]))
    let t = emit (fun v -> Instr.LoadImage(v, Scalar U32, 0, c))
    let three = emit (fun v -> Instr.Const(v, Scalar U32, CU32 3u))
    let one = emit (fun v -> Instr.Const(v, Scalar U32, CU32 1u))
    let m = emit (fun v -> Instr.Bin(v, Scalar U32, BinOp.Mul, t, three))
    let o = emit (fun v -> Instr.Bin(v, Scalar U32, BinOp.Add, m, one))
    b.Emit(Instr.StoreImage(1, c, o))
    b.Emit(Instr.Return)
    let k = { computeKernel "image_rw" (16, 4, 1) [] 0 b with
                Textures = [ { Binding = 0; Name = "src" }; { Binding = 1; Name = "dst" } ] }
    let src = Array.init 64 (fun i -> i * 1000 + 17)
    { Name = k.Name; Kernel = k; Groups = 1; Inputs = []
      Images = [ (0, 215, 16, 4, i32s src); (1, 215, 16, 4, Array.zeroCreate 256) ]
      Expect = (fun _ -> [ (1, i32s (Array.map (fun v -> v * 3 + 1) src)) ]); Tol = 0.0f
      Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }

/// High register pressure: 40 live values, then their sum. SIMD32 needs
/// 2 GRFs per value and spills; SIMD16 with a lowered register limit too.
let private pressureKernel () =
    let b = Builder()
    let emit f = let v = b.Fresh() in b.Emit(f v); v
    let gid = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.GlobalInvocationIdX))
    let four = emit (fun v -> Instr.Const(v, Scalar I32, CI32 4))
    let goff = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, gid, four))
    let x = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 0, goff))
    let vs = [ for j in 0 .. 39 ->
                 let c = emit (fun v -> Instr.Const(v, Scalar I32, CI32 (j * 7 + 3)))
                 emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Xor, x, c)) ]
    let acc = vs |> List.reduce (fun a v -> emit (fun r -> Instr.Bin(r, Scalar I32, BinOp.Add, a, v)))
    // keep every value live to the end: second pass in reverse
    let acc2 = (List.rev vs) |> List.fold (fun a v -> emit (fun r -> Instr.Bin(r, Scalar I32, BinOp.Xor, a, v))) acc
    b.Emit(Instr.StoreBuffer(1, goff, acc2))
    b.Emit(Instr.Return)
    computeKernel "pressure" (64, 1, 1) [ (0, I32); (1, I32) ] 0 b

let private pressureCase (simd: int) (maxGrf: int) : Case =
    let k = pressureKernel ()
    let r = Random(17)
    { Name = sprintf "pressure_simd%d_grf%d" simd maxGrf; Kernel = k; Groups = 2
      Inputs = [ (0, i32s (Array.init 128 (fun _ -> r.Next()))); (1, Array.zeroCreate 512) ]
      Expect = interpRefGroups k 2 [ 1 ]; Tol = 0.0f; Images = []
      Opts = { IntelBackend.defaultOptions with Simd = simd; MaxGrf = maxGrf }; Dev = Gen12Types.gfx12 }

// --- GKP sample packages (integer-only, for the OS driver's first checks) ---

/// (case, one-line CPU reference) for the samples `Gpu pack` writes.
let private sampleCases () : (Case * string) list =
    let n = 64
    let groups = 4
    let total = n * groups
    let gidOff (b: Builder) =
        let emit f = let v = b.Fresh() in b.Emit(f v); v
        let gid = emit (fun v -> Instr.LoadBuiltin(v, Scalar I32, Builtin.GlobalInvocationIdX))
        let four = emit (fun v -> Instr.Const(v, Scalar I32, CI32 4))
        gid, emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, gid, four))
    let fill =
        let b = Builder()
        let emit f = let v = b.Fresh() in b.Emit(f v); v
        let gid, off = gidOff b
        let three = emit (fun v -> Instr.Const(v, Scalar I32, CI32 3))
        let seven = emit (fun v -> Instr.Const(v, Scalar I32, CI32 7))
        let m = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, gid, three))
        let r = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Add, m, seven))
        b.Emit(Instr.StoreBuffer(0, off, r))
        b.Emit(Instr.Return)
        computeKernel "gkp_fill_i32" (n, 1, 1) [ (0, I32) ] 0 b
    let vadd =
        let b = Builder()
        let emit f = let v = b.Fresh() in b.Emit(f v); v
        let _, off = gidOff b
        let x = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 0, off))
        let y = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 1, off))
        let r = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Add, x, y))
        b.Emit(Instr.StoreBuffer(2, off, r))
        b.Emit(Instr.Return)
        computeKernel "gkp_vadd_i32" (n, 1, 1) [ (0, I32); (1, I32); (2, I32) ] 0 b
    let saxpy =
        let b = Builder()
        let emit f = let v = b.Fresh() in b.Emit(f v); v
        let _, off = gidOff b
        let a = emit (fun v -> Instr.Const(v, Scalar I32, CI32 5))
        let x = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 0, off))
        let y = emit (fun v -> Instr.LoadBuffer(v, Scalar I32, 1, off))
        let ax = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Mul, a, x))
        let r = emit (fun v -> Instr.Bin(v, Scalar I32, BinOp.Add, ax, y))
        b.Emit(Instr.StoreBuffer(1, off, r))
        b.Emit(Instr.Return)
        computeKernel "gkp_saxpy_i32" (n, 1, 1) [ (0, I32); (1, I32) ] 0 b
    let rx = Array.init total (fun i -> (i * 7919) % 601 - 300)
    let ry = Array.init total (fun i -> (i * 104729) % 1009 - 500)
    let case (k: Kernel) inputs expect : Case =
        { Name = k.Name; Kernel = k; Groups = groups; Inputs = inputs; Expect = expect; Tol = 0.0f
          Images = []; Opts = IntelBackend.defaultOptions; Dev = Gen12Types.gfx12 }
    [ case fill [ (0, Array.zeroCreate (total * 4)) ]
           (fun _ -> [ (0, i32s (Array.init total (fun i -> i * 3 + 7))) ]),
      "b0[i] = 3*i + 7 for i in 0..255 (4 groups of 64); b0: 256 x i32, written"
      case vadd [ (0, i32s rx); (1, i32s ry); (2, Array.zeroCreate (total * 4)) ]
           (fun d -> [ (2, i32s (Array.init total (fun i -> BitConverter.ToInt32(d.[0], 4 * i) + BitConverter.ToInt32(d.[1], 4 * i)))) ]),
      "b2[i] = b0[i] + b1[i] for i in 0..255 (4 groups of 64); b0, b1 read, b2 written; 256 x i32 each"
      case saxpy [ (0, i32s rx); (1, i32s ry) ]
           (fun d -> [ (1, i32s (Array.init total (fun i -> 5 * BitConverter.ToInt32(d.[0], 4 * i) + BitConverter.ToInt32(d.[1], 4 * i)))) ]),
      "b1[i] = 5*b0[i] + b1[i] for i in 0..255 (4 groups of 64); b0 read, b1 read+written; 256 x i32 each" ]

/// Sample packages for `Gpu pack`: (name, package bytes, groups, reference).
let samplePackages () : (string * byte[] * int * string) list =
    [ for (c, desc) in sampleCases () ->
        match IntelBackend.compileKernelFor c.Dev c.Opts c.Kernel with
        | Ok g -> (c.Name, Gen12Package.write (IntelBackend.toPackage c.Kernel g), c.Groups, desc)
        | Error e -> failwithf "%s: %s" c.Name e ]

let private cases () : Case list =
    [ for op in [ BinOp.Add; BinOp.Sub; BinOp.Mul; BinOp.And; BinOp.Or; BinOp.Xor
                  BinOp.Shl; BinOp.AShr; BinOp.LShr; BinOp.Min; BinOp.Max ] do
          yield pointwiseCase I32 op
      for op in [ BinOp.Add; BinOp.Sub; BinOp.Mul; BinOp.Div; BinOp.Min; BinOp.Max ] do
          yield pointwiseCase F32 op
      for op in [ BinOp.Div; BinOp.Rem ] do
          yield pointwiseCase I32 op
          yield pointwiseCase U32 op
      yield! quotationCases ()
      for op in [ UnOp.Neg; UnOp.Abs; UnOp.Sqrt; UnOp.Rsqrt; UnOp.Rcp; UnOp.Floor; UnOp.Ceil
                  UnOp.Trunc; UnOp.Sin; UnOp.Cos; UnOp.Exp2; UnOp.Log2 ] do
          yield unaryCase op F32
      for op in [ UnOp.Neg; UnOp.Abs; UnOp.Not ] do
          yield unaryCase op I32
      yield selectCase ()
      yield loopCase ()
      yield local2dCase ()
      yield slmCase ()
      yield atomicCase ()
      yield imageCase ()
      yield pressureCase 16 0
      yield pressureCase 16 40
      yield pressureCase 32 0
      for (c, _) in sampleCases () do yield c ]

/// The same cases at SIMD8 and SIMD32 (and the automatic choice).
let private widthCases () : Case list =
    [ for simd in [ 8; 32; 0 ] do
        for c in cases () do
            if c.Opts = IntelBackend.defaultOptions then
                yield { c with Name = sprintf "%s_simd%d" c.Name simd; Opts = { c.Opts with Simd = simd } } ]

/// Every backend test kernel, for offline gentool comparison.
let allKernels () : (string * Kernel) list =
    [ for c in cases () -> (c.Name, c.Kernel) ]

/// Every backend test kernel with its compile options, for offline gentool
/// comparison (all widths).
let allKernelsWithOptions () : (string * Kernel * IntelBackend.Options) list =
    [ for c in cases () @ widthCases () -> (c.Name, c.Kernel, c.Opts) ]

/// GKP: write/read round-trips, corruption is rejected, and the IDD
/// template decodes (as the fake GPU's walker does) to the package's values.
let private testPackageFormat () : Result<unit, string> =
    let errs = List<string>()
    for c in cases () @ widthCases () do
        match IntelBackend.compileKernelFor c.Dev c.Opts c.Kernel with
        | Error e -> errs.Add (c.Name + ": " + e)
        | Ok g ->
            let p = IntelBackend.toPackage c.Kernel g
            let bytes = Gen12Package.write p
            match Gen12Package.read bytes with
            | Error e -> errs.Add (c.Name + ": read " + e)
            | Ok q ->
                if q.Isa <> p.Isa || q.Bindings <> p.Bindings || q.Curbe <> p.Curbe || q.Simd <> p.Simd
                   || q.LocalSize <> p.LocalSize || q.Name <> p.Name then errs.Add (c.Name + ": round-trip differs")
                if Gen12Package.write q <> bytes then errs.Add (c.Name + ": rewrite differs")
                let idd = Gen12Package.iddTemplate q
                let slm = let e = (idd.[6] >>> 16) &&& 0x1Fu in if e = 0u then 0 else 1024 <<< int (e - 1u)
                if int (idd.[6] &&& 0x3FFu) <> Gen12Package.threadsPerGroup q || slm <> q.SlmBytes
                   || ((idd.[6] >>> 21) &&& 1u = 1u) <> q.UsesBarrier || int (idd.[5] >>> 16) <> q.PerThreadRegs
                   || int (idd.[7] &&& 0xFFu) <> q.CrossThreadRegs then errs.Add (c.Name + ": IDD template")
                let bad = Array.copy bytes
                bad.[bytes.Length - 20] <- bad.[bytes.Length - 20] ^^^ 1uy
                match Gen12Package.read bad with
                | Ok _ -> errs.Add (c.Name + ": corruption not detected")
                | Error _ -> ()
    if errs.Count = 0 then Ok () else Error (String.Join("; ", Seq.truncate 5 errs))

/// The emulator's math model: special values per the PRM tables, results
/// within the documented bounds, and actually approximate (not exact).
let private testMathModel () : Result<unit, string> =
    let errs = List<string>()
    let chk name (got: float32) (want: float32) =
        let same = (Single.IsNaN got && Single.IsNaN want) || BitConverter.SingleToInt32Bits got = BitConverter.SingleToInt32Bits want
        if not same then errs.Add (sprintf "%s: got %g want %g" name got want)
    let m f a = Gen12Math.math f a 0.0f false true
    let inf, ninf, nan = Single.PositiveInfinity, Single.NegativeInfinity, Single.NaN
    // IEEE special values (KBL Vol 7 tables; DG1 Vol 9 honoured IEEE rules)
    chk "inv(+0)" (m 1 0.0f) inf
    chk "inv(-0)" (m 1 -0.0f) ninf
    chk "inv(+inf)" (m 1 inf) 0.0f
    chk "inv(-inf)" (m 1 ninf) -0.0f
    chk "inv(denorm)" (m 1 1e-40f) inf
    chk "log(0)" (m 2 0.0f) ninf
    chk "log(-1)" (m 2 -1.0f) nan
    chk "log(+inf)" (m 2 inf) inf
    chk "exp(0)" (m 3 0.0f) 1.0f
    chk "exp(-inf)" (m 3 ninf) 0.0f
    chk "sqrt(-0)" (m 4 -0.0f) -0.0f
    chk "sqrt(-1)" (m 4 -1.0f) nan
    chk "rsq(+0)" (m 5 0.0f) inf
    chk "rsq(-0)" (m 5 -0.0f) ninf
    chk "rsq(+inf)" (m 5 inf) 0.0f
    chk "sin(inf)" (m 6 inf) nan
    chk "sin(-0)" (m 6 -0.0f) -0.0f
    chk "cos(0)" (m 7 0.0f) 1.0f
    // ALT mode
    chk "alt inv(0)" (Gen12Math.math 1 0.0f 0.0f true true) Gen12Math.FMax
    chk "alt rsq(-0)" (Gen12Math.math 5 -0.0f 0.0f true true) Gen12Math.FMax
    chk "alt log(0)" (Gen12Math.math 2 0.0f 0.0f true true) -Gen12Math.FMax
    chk "alt sqrt(-4)" (Gen12Math.math 4 -4.0f 0.0f true false) 2.0f
    // INT DIV by zero (G45 table), INT_MIN / -1 wraps
    if Gen12Math.intDiv 0xC true 5L 0L <> 0x7FFFFFFFL || Gen12Math.intDiv 0xC true -5L 0L <> int64 Int32.MinValue
       || Gen12Math.intDiv 0xD false 5L 0L <> 0xFFFFFFFFL || Gen12Math.intDiv 0xC true (int64 Int32.MinValue) -1L <> int64 Int32.MinValue
       || Gen12Math.intDiv 0xD true -7L 2L <> -1L || Gen12Math.intDiv 0xC true 7L -2L <> -3L then errs.Add "int div"
    // envelopes over random inputs
    let r = Random(42)
    let ulp (x: float) = let f = abs (float32 x) in float (MathF.BitIncrement f - f)
    let mutable inexact = 0
    for _ in 1 .. 20000 do
        let x = float32 (Math.Exp(r.NextDouble() * 40.0 - 20.0))
        let s = float32 (r.NextDouble() * 200.0 - 100.0)
        let within name (got: float32) (exact: float) (bound: float) =
            if not (abs (float got - exact) <= bound) then errs.Add (sprintf "%s(%g): got %.9g exact %.9g" name x got exact)
            if float32 exact <> got then inexact <- inexact + 1
        within "inv" (m 1 x) (1.0 / float x) (1.0 * ulp (1.0 / float x) + 1e-45)
        within "sqrt" (m 4 x) (sqrt (float x)) (1.0 * ulp (sqrt (float x)))
        within "rsq" (m 5 x) (1.0 / sqrt (float x)) (3.0 * ulp (1.0 / sqrt (float x)))
        let e = Math.Log2(float x)
        within "log" (m 2 x) e (if x >= 0.5f && x <= 2.0f then Math.Pow(2.0, -21.0) else abs e * Math.Pow(2.0, -21.0) + ulp e)
        let ex = float32 (r.NextDouble() * 60.0 - 30.0)
        let v = m 3 ex
        if not (abs (float v - Math.Pow(2.0, float ex)) <= 3.0 * ulp (Math.Pow(2.0, float ex))) then errs.Add (sprintf "exp(%g)" ex)
        if abs (float (m 6 s) - sin (float s)) > 0.0008 + 1e-6 then errs.Add (sprintf "sin(%g)" s)
        if abs (float (m 7 s) - cos (float s)) > 0.0008 + 1e-6 then errs.Add (sprintf "cos(%g)" s)
    if inexact < 1000 then errs.Add (sprintf "math model too exact (%d inexact results)" inexact)
    // directed rounding for add/mul/mad
    let a, b = 1.0f, 1e-10f
    if Gen12Math.add 1 a b <> MathF.BitIncrement 1.0f || Gen12Math.add 2 a b <> 1.0f || Gen12Math.add 3 -a -b <> -1.0f
       || Gen12Math.add 2 -a -b <> MathF.BitDecrement -1.0f then errs.Add "add rounding"
    if Gen12Math.mul 3 Single.MaxValue 2.0f <> Single.MaxValue || Gen12Math.mul 1 Single.MaxValue 2.0f <> inf
       || Gen12Math.mul 2 -Single.MaxValue 2.0f <> ninf || Gen12Math.mul 1 -Single.MaxValue 2.0f <> -Single.MaxValue then errs.Add "overflow rule"
    if Gen12Math.mad 1 1.0f 1.0f 1e-10f <> MathF.BitIncrement 1.0f || Gen12Math.mad 0 1.0f 1.0f 1e-10f <> 1.0f then errs.Add "mad rounding"
    if errs.Count = 0 then Ok () else Error (String.Join("; ", Seq.truncate 6 errs))

/// IGT's gen12_render_copy PS (lib/rendercopy_gen9.c, ships on TGL/ADL):
/// its plane-interpolation MADs use acc0:nf. It must decode (NF = 3-src float
/// type 0b111), print, and re-encode bit-exactly.
let private testIgtRenderCopyNf () : Result<unit, string> =
    let dws =
        [| 0x8003005bu; 0x200002f0u; 0x0a0a0664u; 0x06040205u
           0x8003005bu; 0x71040fa8u; 0x0a0a2001u; 0x06240305u
           0x8003005bu; 0x200002f0u; 0x0a0a0664u; 0x06040405u
           0x8003005bu; 0x72040fa8u; 0x0a0a2001u; 0x06240505u
           0x8003005bu; 0x200002f0u; 0x0a0a06e4u; 0x06840205u
           0x8003005bu; 0x73040fa8u; 0x0a0a2001u; 0x06a40305u
           0x8003005bu; 0x200002f0u; 0x0a0a06e4u; 0x06840405u
           0x8003005bu; 0x74040fa8u; 0x0a0a2001u; 0x06a40505u
           0x80049031u; 0x0c440000u; 0x20027124u; 0x01000000u
           0x00042061u; 0x71050aa0u; 0x00460c05u; 0x00000000u
           0x00040061u; 0x73050aa0u; 0x00460e05u; 0x00000000u
           0x00040061u; 0x75050aa0u; 0x00461005u; 0x00000000u
           0x00040061u; 0x77050aa0u; 0x00461205u; 0x00000000u
           0x80040131u; 0x00000004u; 0x50007144u; 0x00c40000u |]
    let code = Array.zeroCreate (dws.Length * 4)
    Buffer.BlockCopy(dws, 0, code, 0, code.Length)
    match checkDisasm code with
    | Error e -> Error e
    | Ok () ->
        let errs = List<string>()
        let i0 = Gen12Decode.decodeInst Gen12Types.gfx12 (BitConverter.ToUInt64(code, 0)) (BitConverter.ToUInt64(code, 8)) errs
        let i1 = Gen12Decode.decodeInst Gen12Types.gfx12 (BitConverter.ToUInt64(code, 16)) (BitConverter.ToUInt64(code, 24)) errs
        let text = Gen12Print.disassemble Gen12Types.gfx12 Gen12Print.PrintFlags.None code
        if i0.Dst.Type <> Gen12Types.Ty.NF || i0.Dst.File <> Gen12Types.File.Arf || i1.Src0.Type <> Gen12Types.Ty.NF
           || i1.Src0.File <> Gen12Types.File.Arf || i1.Dst.Type <> Gen12Types.Ty.F then Error "NF operands decoded wrongly"
        elif not (text.Contains "acc0:nf") then Error ("printer: " + text.Substring(0, min 300 text.Length))
        else
            // one rounding: (1 + 2^-24) + 2^-60 rounds up (a tie broken by lo)
            let r = Gen12Math.roundPairRne (1.0 + Math.Pow(2.0, -24.0)) (Math.Pow(2.0, -60.0))
            if r <> MathF.BitIncrement 1.0f then Error "NF pair rounding" else Ok ()

/// GpuTarget routes Target.IntelGen12 to this backend.
let private testGpuTarget () : Result<unit, string> =
    let q =
        <@ fun (a: Quotation.Buf<int32>) (b: Quotation.Buf<int32>) (c: Quotation.Buf<int32>) ->
              let i = Quotation.workitemX ()
              c.[i] <- a.[i] + b.[i] @>
    match GpuTarget.compileQuotation GpuTarget.Target.IntelGen12 "vadd" (64, 1, 1) q.Raw with
    | Error e -> Error e
    | Ok words ->
        let k = Quotation.Compile.kernel "vadd" (64, 1, 1) q.Raw |> Ir.Optimize.cse
        match IntelBackend.compileKernel k with
        | Error e -> Error e
        | Ok g ->
            let bytes = Array.zeroCreate (words.Length * 4)
            Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length)
            if bytes = g.Code then Ok () else Error "GpuTarget output differs from IntelBackend.compileKernel"

let tests : (string * (unit -> Result<unit, string>)) list =
    [ yield ("gen12_backend_gputarget_routes_intel", testGpuTarget)
      for c in cases () do yield (sprintf "gen12_backend_%s" c.Name, runCase c)
      for c in widthCases () do yield (sprintf "gen12_backend_%s" c.Name, runCase c)
      yield ("gen12_gkp_format", testPackageFormat)
      yield ("gen12_math_model", testMathModel)
      yield ("gen12_igt_render_copy_nf", testIgtRenderCopyNf)
      yield ("gen12_backend_spills_happen", fun () ->
          let spills simd grf =
              match IntelBackend.compileKernelWith { IntelBackend.defaultOptions with Simd = simd; MaxGrf = grf } (pressureKernel ()) with
              | Ok g -> g.Spills
              | Error _ -> -1
          let a, b2, c = spills 16 0, spills 16 40, spills 32 0
          if a = 0 && b2 > 0 && c > 0 then Ok () else Error (sprintf "spills: simd16=%d simd16/grf40=%d simd32=%d" a b2 c))
      // Gfx12.5 (DG2): the same kernels compiled for and run on Gfx12.5
      // (spilling cases excluded: Gfx12.5 scratch is not implemented yet)
      for c in cases () @ widthCases () |> List.filter (fun c -> not (c.Name.StartsWith "pressure")) do
          let c125 = { c with Dev = Gen12Types.gfx125 }
          yield (sprintf "gen125_backend_%s" c.Name, runCase c125)
      yield ("gen125_backend_stripped_swsb_detected", fun () ->
          cases ()
          |> List.filter (fun c -> not (c.Name.StartsWith "pressure"))
          |> List.map (fun c -> { c with Dev = Gen12Types.gfx125 })
          |> List.tryPick (fun c -> match runCaseStripped c () with Error e -> Some (c.Name + ": " + e) | Ok () -> None)
          |> function None -> Ok () | Some e -> Error e)
      yield ("gen12_backend_stripped_swsb_detected", fun () ->
          cases ()
          |> List.tryPick (fun c -> match runCaseStripped c () with Error e -> Some (c.Name + ": " + e) | Ok () -> None)
          |> function None -> Ok () | Some e -> Error e) ]
