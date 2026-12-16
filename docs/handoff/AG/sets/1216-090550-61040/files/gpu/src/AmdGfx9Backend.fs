/// Gpu.Ir compute kernels -> AMD gfx9 (Vega: gfx902 / gfx90c) machine code.
/// Track AG.
///
/// ABI (docs/handoff/G4/... G4_KERNEL_ABI_AMD.txt, gpu/docs/gka.md):
///   COMPUTE_USER_DATA_0/1 = kernarg VA (s[0:1]); binding b = buffer
///   resource descriptor (V#, 16 bytes) at kernarg + 16*b.  Workgroup ids
///   x/y/z follow in s2.. (RSRC2.TGID_*_EN); v0/v1/v2 = thread id x/y/z.
///   Wave64; the workgroup may span several waves (no barriers used).
///
/// Code shape:
///   - uniformity analysis: values that only depend on constants, workgroup
///     ids and loads at uniform offsets live in SGPRs and use SALU /
///     s_buffer_load; the rest live in VGPRs and use VALU / buffer_load.
///   - Bool values are 64-bit lane masks in SGPR pairs.
///   - If = s_and_saveexec_b64 / s_cbranch_execz / s_andn2_b64 exec / restore.
///   - linear-scan register allocation over the (loop-free) linear order.
///   - precise vmcnt for loads; lgkmcnt(0) before SMEM results are used;
///     counters flushed at If boundaries.
module Gpu.AmdGfx9Backend

open System
open System.Collections.Generic
open Gpu.Ir
open Gpu.Amd.AmdIsa

let private G = Gen.Gfx9

/// Where a value lives.
type Loc =
    | VR of reg: int * n: int        // VGPR(s)
    | SR of reg: int * n: int        // SGPR(s) (uniform)
    | KM of int32                    // compile-time constant (not materialised)

/// Emitted item before layout.
type private Item =
    | I of Inst
    | Label of int
    | Br of mnemonic: string * label: int

/// Result of compiling a kernel.
type Compiled = {
    Name: string
    Code: uint32[]
    /// COMPUTE_PGM_RSRC1 / RSRC2 to program for this kernel
    Rsrc1: uint32
    Rsrc2: uint32
    /// User SGPRs (2: kernarg pointer)
    UserSgprs: int
    Local: int * int * int
    VgprCount: int
    SgprCount: int
    /// Highest binding + 1 (kernarg bytes = 16 * this)
    Bindings: int
    Listing: string
}

let private inlineInt (n: int32) = n >= -16 && n <= 64

/// 9-bit source field and optional literal for a constant.
let private constField (n: int32) : int * uint32 option =
    if n >= 0 && n <= 64 then 128 + n, None
    elif n < 0 && n >= -16 then 192 - n, None
    else
        match uint32 n with
        | 0x3f000000u -> 240, None | 0xbf000000u -> 241, None | 0x3f800000u -> 242, None | 0xbf800000u -> 243, None
        | 0x40000000u -> 244, None | 0xc0000000u -> 245, None | 0x40800000u -> 246, None | 0xc0800000u -> 247, None
        | u -> 255, Some u

type private RegPool(size: int, reserved: int) =
    let used = Array.create size false
    let mutable high = reserved
    do for i in 0 .. reserved - 1 do used.[i] <- true
    member _.Alloc(n: int, align: int) : int =
        let mutable r = -1
        let mutable i = 0
        while r < 0 && i + n <= size do
            if i % align = 0 && (Seq.forall (fun j -> not used.[i + j]) { 0 .. n - 1 }) then r <- i
            i <- i + 1
        if r < 0 then failwith "AmdGfx9Backend: out of registers (spilling not implemented)"
        for j in 0 .. n - 1 do used.[r + j] <- true
        high <- max high (r + n)
        r
    member _.Free(r: int, n: int) = for j in 0 .. n - 1 do used.[r + j] <- false
    member _.High = high

/// Compile a Gpu.Ir compute kernel to gfx9.
let compile (k: Kernel) : Compiled =
    let (lx, ly, lz) = match k.Stage with Compute s -> s | _ -> failwith "AmdGfx9Backend: compute kernels only"
    let threads = lx * ly * lz
    // ------------------------------------------------------------------ analysis
    let defs = Dictionary<ValueId, Instr>()
    let tys = Dictionary<ValueId, Ty>()
    let uniform = Dictionary<ValueId, bool>()
    let consts = Dictionary<ValueId, int32>()
    let lastUse = Dictionary<ValueId, int>()
    let pos = ref 0
    let usesBuiltin = HashSet<Builtin>()
    let usedBindings = HashSet<int>()
    let useV (v: ValueId) = lastUse.[v] <- pos.Value
    let rec analyse (b: Block) =
        for i in b.Instrs do
            pos.Value <- pos.Value + 1
            let u (v: ValueId) = uniform.[v]
            match i with
            | Instr.Const(d, t, c) ->
                tys.[d] <- t; uniform.[d] <- true
                match c with
                | CI32 n -> consts.[d] <- n
                | CU32 n -> consts.[d] <- int32 n
                | CF32 f -> consts.[d] <- BitConverter.SingleToInt32Bits f
                | CBool bb -> consts.[d] <- (if bb then -1 else 0)
                | CVec _ -> failwith "AmdGfx9Backend: vector constants"
            | Instr.Bin(d, t, _, a, b2) ->
                useV a; useV b2; tys.[d] <- t; uniform.[d] <- u a && u b2
                // constant folding of const-const integer ops happens at emission
            | Instr.Select(d, t, c, a, b2) -> useV c; useV a; useV b2; tys.[d] <- t; uniform.[d] <- u c && u a && u b2
            | Instr.Extract(d, t, v, _) -> useV v; tys.[d] <- t; uniform.[d] <- u v
            | Instr.LoadBuiltin(d, t, b) ->
                tys.[d] <- t
                usesBuiltin.Add b |> ignore
                uniform.[d] <- (match b with Builtin.WorkgroupIdX | Builtin.WorkgroupIdY | Builtin.WorkgroupIdZ -> true | _ -> false)
            | Instr.LoadBuffer(d, t, bnd, off) -> useV off; tys.[d] <- t; uniform.[d] <- u off; usedBindings.Add bnd |> ignore
            | Instr.StoreBuffer(bnd, off, x) -> useV off; useV x; usedBindings.Add bnd |> ignore
            | Instr.If(c, t, e) ->
                useV c
                analyse t
                analyse e
                pos.Value <- pos.Value + 1
                lastUse.[c] <- pos.Value   // the mask is needed until the end of the If (else / restore)
            | Instr.Return -> ()
            | other -> failwith ("AmdGfx9Backend: unsupported " + string other)
            defs.[(match i with
                   | Instr.Const(d, _, _) | Instr.Bin(d, _, _, _, _) | Instr.Select(d, _, _, _, _) | Instr.Extract(d, _, _, _)
                   | Instr.LoadBuiltin(d, _, _) | Instr.LoadBuffer(d, _, _, _) -> d
                   | _ -> -1)] <- i
    analyse k.Body
    // ------------------------------------------------------------------ registers
    let needY = usesBuiltin.Contains Builtin.GlobalInvocationIdY || usesBuiltin.Contains Builtin.WorkitemIdY || usesBuiltin.Contains Builtin.WorkgroupIdY
    let needZ = usesBuiltin.Contains Builtin.GlobalInvocationIdZ || usesBuiltin.Contains Builtin.WorkitemIdZ || usesBuiltin.Contains Builtin.WorkgroupIdZ
    let tidigCnt = if needZ then 2 elif needY then 1 else 0
    // SGPR layout: s[0:1] kernarg, s2.. tgid x/y/z
    let tgidX = 2
    let tgidY = 3
    let tgidZ = if needY then 4 else 3
    let nSysS = 2 + 1 + (if needY then 1 else 0) + (if needZ then 1 else 0)
    let spool = RegPool(102, nSysS)
    let vpool = RegPool(256, tidigCnt + 1)
    let maxBinding = (if usedBindings.Count = 0 then 0 else Seq.max usedBindings)
    let vsharp = Dictionary<int, int>()
    for b in Seq.sort usedBindings do vsharp.[b] <- spool.Alloc(4, 4)
    let loc = Dictionary<ValueId, Loc>()
    let items = List<Item>()
    let emitI (i: Inst) = items.Add(I i)
    let mk (mn: string) (f: Fields) = emitI (make G mn f)
    let labels = ref 0
    let newLabel () = labels.Value <- labels.Value + 1; labels.Value
    // ------------------------------------------------------------------ wait counters
    let pendingVm = List<HashSet<int>>()     // VGPR dests of outstanding VMEM ops, issue order (stores: empty)
    let pendingLgkm = HashSet<int>()          // SGPR dests of outstanding SMEM loads
    let waitcnt (vm: int) (lgkm: int) =
        let vmv = min vm 63
        let simm = (vmv &&& 0xF) ||| ((vmv >>> 4) <<< 14) ||| (7 <<< 4) ||| ((min lgkm 15) <<< 8)
        mk "s_waitcnt" { zeroFields with Simm16 = simm }
    let flush () =
        if pendingVm.Count > 0 || pendingLgkm.Count > 0 then
            waitcnt (if pendingVm.Count > 0 then 0 else 63) (if pendingLgkm.Count > 0 then 0 else 15)
            pendingVm.Clear()
            pendingLgkm.Clear()
    /// Wait until the given registers are no longer pending.
    let needRegs (vregs: int list) (sregs: int list) =
        let mutable lg = false
        for s in sregs do if pendingLgkm.Contains s then lg <- true
        let mutable idx = -1
        for p in 0 .. pendingVm.Count - 1 do
            for v in vregs do if pendingVm.[p].Contains v then idx <- max idx p
        if lg || idx >= 0 then
            let vm = if idx >= 0 then pendingVm.Count - 1 - idx else 63
            waitcnt vm (if lg then 0 else 15)
            if lg then pendingLgkm.Clear()
            if idx >= 0 then pendingVm.RemoveRange(0, idx + 1)
    // ------------------------------------------------------------------ operands
    /// Source field (+literal) of a value; waits for pending loads into it.
    let srcOf (v: ValueId) : int * uint32 option =
        match loc.[v] with
        | KM n -> constField n
        | SR(r, _) -> needRegs [] [ r ]; r, None
        | VR(r, _) -> needRegs [ r ] []; 256 + r, None
    let isV (v: ValueId) = match loc.[v] with VR _ -> true | _ -> false
    let isS (v: ValueId) = match loc.[v] with SR _ -> true | _ -> false
    let temps = List<Loc>()
    let freeTemps () =
        for t in temps do
            match t with
            | VR(r, n) -> vpool.Free(r, n)
            | SR(r, n) -> spool.Free(r, n)
            | _ -> ()
        temps.Clear()
    /// Materialise a constant into an SGPR temp.
    let constToS (n: int32) : int =
        let r = spool.Alloc(1, 1)
        temps.Add(SR(r, 1))
        let f, lit = constField n
        mk "s_mov_b32" { zeroFields with Sdst = r; Src0 = f; Lit = lit }
        r
    /// Copy any value into a VGPR temp (returns the VGPR number).
    let toV (v: ValueId) : int =
        match loc.[v] with
        | VR(r, _) -> needRegs [ r ] []; r
        | _ ->
            let f, lit = srcOf v
            let r = vpool.Alloc(1, 1)
            temps.Add(VR(r, 1))
            mk "v_mov_b32_e32" { zeroFields with Vdst = r; Src0 = f; Lit = lit }
            r
    /// A VOP3 source (no literal; inline constants are fine).
    let vop3Src (v: ValueId) : int =
        match srcOf v with
        | f, None -> f
        | _, Some _ -> constToS (match loc.[v] with KM n -> n | _ -> 0)
    /// SALU source (literal allowed, at most one per instruction).
    let freeIfDead (v: ValueId) (at: int) =
        match lastUse.TryGetValue v with
        | true, lu when lu <= at ->
            match loc.TryGetValue v with
            | true, VR(r, n) -> vpool.Free(r, n); loc.[v] <- KM 0
            | true, SR(r, n) -> spool.Free(r, n); loc.[v] <- KM 0
            | _ -> ()
        | _ -> ()
    // ------------------------------------------------------------------ prologue
    for KeyValue(b, s) in vsharp do
        mk "s_load_dwordx4" { zeroFields with Sdst = s; Src0 = 0; Imm = 1; Ext = uint32 (16 * b) }
        for j in 0 .. 3 do pendingLgkm.Add(s + j) |> ignore
    // ------------------------------------------------------------------ body
    let vcmp (op: BinOp) (signed: bool) =
        let ty = if signed then "i32" else "u32"
        match op with
        | BinOp.Eq -> "v_cmp_eq_" + ty | BinOp.Ne -> "v_cmp_ne_" + ty | BinOp.Lt -> "v_cmp_lt_" + ty
        | BinOp.Le -> "v_cmp_le_" + ty | BinOp.Gt -> "v_cmp_gt_" + ty | BinOp.Ge -> "v_cmp_ge_" + ty
        | _ -> failwith "vcmp"
    let foldBin (op: BinOp) (a: int32) (b: int32) : int32 option =
        match op with
        | BinOp.Add -> Some (a + b) | BinOp.Sub -> Some (a - b) | BinOp.Mul -> Some (a * b)
        | BinOp.And -> Some (a &&& b) | BinOp.Or -> Some (a ||| b) | BinOp.Xor -> Some (a ^^^ b)
        | BinOp.Shl -> Some (a <<< int (b &&& 31)) | BinOp.LShr -> Some (int32 (uint32 a >>> int (b &&& 31)))
        | BinOp.AShr -> Some (a >>> int (b &&& 31)) | BinOp.Min -> Some (min a b) | BinOp.Max -> Some (max a b)
        | BinOp.Eq -> Some (if a = b then -1 else 0) | BinOp.Ne -> Some (if a <> b then -1 else 0)
        | BinOp.Lt -> Some (if a < b then -1 else 0) | BinOp.Le -> Some (if a <= b then -1 else 0)
        | BinOp.Gt -> Some (if a > b then -1 else 0) | BinOp.Ge -> Some (if a >= b then -1 else 0)
        | _ -> None
    pos.Value <- 0
    let rec gen (b: Block) =
        for i in b.Instrs do
            pos.Value <- pos.Value + 1
            let here = pos.Value
            match i with
            | Instr.Const(d, _, _) -> loc.[d] <- KM consts.[d]
            | Instr.Bin(d, t, op, a, b2) when (match loc.[a], loc.[b2] with KM _, KM _ -> true | _ -> false) && (foldBin op (match loc.[a] with KM n -> n | _ -> 0) (match loc.[b2] with KM n -> n | _ -> 0)).IsSome ->
                let x = match loc.[a] with KM n -> n | _ -> 0
                let y = match loc.[b2] with KM n -> n | _ -> 0
                match t, op with
                | _, (BinOp.Eq | BinOp.Ne | BinOp.Lt | BinOp.Le | BinOp.Gt | BinOp.Ge) when tys.[a] = Scalar U32 ->
                    let ux, uy = uint32 x, uint32 y
                    let r = match op with BinOp.Eq -> ux = uy | BinOp.Ne -> ux <> uy | BinOp.Lt -> ux < uy | BinOp.Le -> ux <= uy | BinOp.Gt -> ux > uy | _ -> ux >= uy
                    loc.[d] <- KM (if r then -1 else 0)
                | _ -> loc.[d] <- KM (foldBin op x y).Value
            | Instr.Bin(d, t, op, a, b2) ->
                let isCmp = match op with BinOp.Eq | BinOp.Ne | BinOp.Lt | BinOp.Le | BinOp.Gt | BinOp.Ge -> true | _ -> false
                let signed = tys.[a] <> Scalar U32
                if tys.[a] = Scalar F32 then failwith "AmdGfx9Backend: f32 ops not implemented yet"
                if tys.[a] = Scalar Bool then
                    // Bool and/or/xor/eq/ne on lane masks
                    let ma = match loc.[a] with SR(r, _) -> r | KM n -> (let r = spool.Alloc(2, 2) in temps.Add(SR(r, 2)); mk "s_mov_b64" { zeroFields with Sdst = r; Src0 = (if n <> 0 then 193 else 128) }; r) | _ -> failwith "bool in VGPR"
                    let mb = match loc.[b2] with SR(r, _) -> r | KM n -> (let r = spool.Alloc(2, 2) in temps.Add(SR(r, 2)); mk "s_mov_b64" { zeroFields with Sdst = r; Src0 = (if n <> 0 then 193 else 128) }; r) | _ -> failwith "bool in VGPR"
                    needRegs [] [ ma; mb ]
                    let r = spool.Alloc(2, 2)
                    let mn = match op with BinOp.And -> "s_and_b64" | BinOp.Or -> "s_or_b64" | BinOp.Xor | BinOp.Ne -> "s_xor_b64" | BinOp.Eq -> "s_xnor_b64" | _ -> failwith "bool op"
                    mk mn { zeroFields with Sdst = r; Src0 = ma; Src1 = mb }
                    loc.[d] <- SR(r, 2)
                elif uniform.[d] then
                    // ---- scalar ALU
                    let s0, l0 = srcOf a
                    let s1, l1 = srcOf b2
                    let s0, l0 =
                        if l0.IsSome && l1.IsSome then (constToS (match loc.[a] with KM n -> n | _ -> 0)), None else s0, l0
                    let lit = if l0.IsSome then l0 else l1
                    if isCmp then
                        let ty = if signed then "i32" else "u32"
                        let c = match op with BinOp.Eq -> "eq" | BinOp.Ne -> "lg" | BinOp.Lt -> "lt" | BinOp.Le -> "le" | BinOp.Gt -> "gt" | _ -> "ge"
                        mk ("s_cmp_" + c + "_" + ty) { zeroFields with Src0 = s0; Src1 = s1; Lit = lit }
                        freeTemps ()
                        freeIfDead a here; freeIfDead b2 here
                        let r = spool.Alloc(2, 2)
                        mk "s_cselect_b64" { zeroFields with Sdst = r; Src0 = 193; Src1 = 128 }
                        loc.[d] <- SR(r, 2)
                    else
                        let mn =
                            match op with
                            | BinOp.Add -> "s_add_u32" | BinOp.Sub -> "s_sub_u32" | BinOp.Mul -> "s_mul_i32"
                            | BinOp.And -> "s_and_b32" | BinOp.Or -> "s_or_b32" | BinOp.Xor -> "s_xor_b32"
                            | BinOp.Shl -> "s_lshl_b32" | BinOp.LShr -> "s_lshr_b32" | BinOp.AShr -> "s_ashr_i32"
                            | BinOp.Min -> (if signed then "s_min_i32" else "s_min_u32")
                            | BinOp.Max -> (if signed then "s_max_i32" else "s_max_u32")
                            | _ -> failwith ("AmdGfx9Backend: scalar " + string op)
                        freeTemps ()
                        freeIfDead a here; freeIfDead b2 here
                        let r = spool.Alloc(1, 1)
                        mk mn { zeroFields with Sdst = r; Src0 = s0; Src1 = s1; Lit = lit }
                        loc.[d] <- SR(r, 1)
                elif isCmp then
                    // ---- vector compare -> lane mask
                    let s0 = vop3Src a
                    let s1 = vop3Src b2
                    // constant bus: at most one SGPR
                    let s1 = if s0 < 128 && s1 < 128 && s0 <> s1 then 256 + toV b2 else s1
                    freeTemps ()
                    freeIfDead a here; freeIfDead b2 here
                    let r = spool.Alloc(2, 2)
                    mk (vcmp op signed + "_e64") { zeroFields with Vdst = r; Src0 = s0; Src1 = s1 }
                    loc.[d] <- SR(r, 2)
                else
                    // ---- vector ALU
                    let emitVop2 (mn: string) (src0: ValueId) (vsrc1: ValueId) =
                        let f0, lit = srcOf src0
                        let v1 = toV vsrc1
                        freeTemps ()
                        freeIfDead a here; freeIfDead b2 here
                        let r = vpool.Alloc(1, 1)
                        mk (mn + "_e32") { zeroFields with Vdst = r; Src0 = f0; Vsrc1 = v1; Lit = lit }
                        loc.[d] <- VR(r, 1)
                    let emitVop3 (mn: string) (x: ValueId) (y: ValueId) =
                        let s0 = vop3Src x
                        let s1 = vop3Src y
                        let s1 = if s0 < 128 && s1 < 128 && s0 <> s1 then 256 + toV y else s1
                        freeTemps ()
                        freeIfDead a here; freeIfDead b2 here
                        let r = vpool.Alloc(1, 1)
                        mk mn { zeroFields with Vdst = r; Src0 = s0; Src1 = s1 }
                        loc.[d] <- VR(r, 1)
                    let comm (mn: string) =
                        if isV b2 then emitVop2 mn a b2 else emitVop2 mn b2 a
                    match op with
                    | BinOp.Add -> comm "v_add_u32"
                    | BinOp.And -> comm "v_and_b32"
                    | BinOp.Or -> comm "v_or_b32"
                    | BinOp.Xor -> comm "v_xor_b32"
                    | BinOp.Min -> comm (if signed then "v_min_i32" else "v_min_u32")
                    | BinOp.Max -> comm (if signed then "v_max_i32" else "v_max_u32")
                    | BinOp.Sub -> if isV b2 then emitVop2 "v_sub_u32" a b2 else emitVop2 "v_subrev_u32" b2 a
                    | BinOp.Shl | BinOp.LShr | BinOp.AShr ->
                        let mn = match op with BinOp.Shl -> "v_lshlrev_b32" | BinOp.LShr -> "v_lshrrev_b32" | _ -> "v_ashrrev_i32"
                        if isV a then emitVop2 mn b2 a else emitVop3 (mn + "_e64") b2 a
                    | BinOp.Mul -> emitVop3 "v_mul_lo_u32" a b2
                    | _ -> failwith ("AmdGfx9Backend: vector " + string op)
            | Instr.Select(d, _, c, a, b2) ->
                if uniform.[d] then
                    let m = match loc.[c] with SR(r, _) -> r | _ -> failwith "uniform select cond"
                    needRegs [] [ m ]
                    mk "s_cmp_lg_u64" { zeroFields with Src0 = m; Src1 = 128 }
                    let s0, l0 = srcOf a
                    let s1, l1 = srcOf b2
                    let s0, l0 = if l0.IsSome && l1.IsSome then constToS (match loc.[a] with KM n -> n | _ -> 0), None else s0, l0
                    freeTemps ()
                    freeIfDead a here; freeIfDead b2 here; freeIfDead c here
                    let r = spool.Alloc(1, 1)
                    mk "s_cselect_b32" { zeroFields with Sdst = r; Src0 = s0; Src1 = s1; Lit = (if l0.IsSome then l0 else l1) }
                    loc.[d] <- SR(r, 1)
                else
                    let m =
                        match loc.[c] with
                        | SR(r, _) -> needRegs [] [ r ]; r
                        | KM n -> (let r = spool.Alloc(2, 2) in temps.Add(SR(r, 2)); mk "s_mov_b64" { zeroFields with Sdst = r; Src0 = (if n <> 0 then 193 else 128) }; r)
                        | _ -> failwith "select cond"
                    // sources must be VGPRs or inline constants (the mask uses the constant bus)
                    let vsrc (v: ValueId) =
                        match loc.[v] with
                        | KM n when inlineInt n -> fst (constField n)
                        | VR(r, _) -> needRegs [ r ] []; 256 + r
                        | _ -> 256 + toV v
                    let sf = vsrc b2
                    let st = vsrc a
                    freeTemps ()
                    freeIfDead a here; freeIfDead b2 here; freeIfDead c here
                    let r = vpool.Alloc(1, 1)
                    mk "v_cndmask_b32_e64" { zeroFields with Vdst = r; Src0 = sf; Src1 = st; Src2 = m }
                    loc.[d] <- VR(r, 1)
            | Instr.Extract(d, _, v, idx) ->
                match loc.[v] with
                | SR(r, _) ->
                    needRegs [] [ r + idx ]
                    let x = spool.Alloc(1, 1)
                    mk "s_mov_b32" { zeroFields with Sdst = x; Src0 = r + idx }
                    loc.[d] <- SR(x, 1)
                | VR(r, _) ->
                    needRegs [ r + idx ] []
                    let x = vpool.Alloc(1, 1)
                    mk "v_mov_b32_e32" { zeroFields with Vdst = x; Src0 = 256 + r + idx }
                    loc.[d] <- VR(x, 1)
                | KM _ -> failwith "extract of constant"
                freeIfDead v here
            | Instr.LoadBuiltin(d, _, bi) ->
                let glob (tid: int) (tg: int) (n: int) =
                    let t = spool.Alloc(1, 1)
                    if n &&& (n - 1) = 0 then
                        mk "s_lshl_b32" { zeroFields with Sdst = t; Src0 = tg; Src1 = 128 + Numerics.BitOperations.Log2(uint32 n) }
                    else
                        let f, lit = constField n
                        mk "s_mul_i32" { zeroFields with Sdst = t; Src0 = tg; Src1 = f; Lit = lit }
                    let r = vpool.Alloc(1, 1)
                    mk "v_add_u32_e32" { zeroFields with Vdst = r; Src0 = t; Vsrc1 = tid }
                    spool.Free(t, 1)
                    loc.[d] <- VR(r, 1)
                match bi with
                | Builtin.GlobalInvocationIdX -> glob 0 tgidX lx
                | Builtin.GlobalInvocationIdY -> glob 1 tgidY ly
                | Builtin.GlobalInvocationIdZ -> glob 2 tgidZ lz
                | Builtin.WorkitemIdX | Builtin.WorkitemIdY | Builtin.WorkitemIdZ ->
                    let src = match bi with Builtin.WorkitemIdX -> 0 | Builtin.WorkitemIdY -> 1 | _ -> 2
                    let r = vpool.Alloc(1, 1)
                    mk "v_mov_b32_e32" { zeroFields with Vdst = r; Src0 = 256 + src }
                    loc.[d] <- VR(r, 1)
                | Builtin.WorkgroupIdX | Builtin.WorkgroupIdY | Builtin.WorkgroupIdZ ->
                    let src = match bi with Builtin.WorkgroupIdX -> tgidX | Builtin.WorkgroupIdY -> tgidY | _ -> tgidZ
                    let r = spool.Alloc(1, 1)
                    mk "s_mov_b32" { zeroFields with Sdst = r; Src0 = src }
                    loc.[d] <- SR(r, 1)
            | Instr.LoadBuffer(d, t, bnd, off) ->
                let n = match t with Vec (_, n) -> n | _ -> 1
                if not (lastUse.ContainsKey d) then ()   // dead load: no side effects
                elif uniform.[d] then
                    let vs = vsharp.[bnd]
                    needRegs [] [ vs ]
                    let mn = if n = 1 then "s_buffer_load_dword" else "s_buffer_load_dwordx" + string n
                    let r = spool.Alloc((if n = 3 then 4 else n), (if n >= 4 then 4 else n))
                    match loc.[off] with
                    | KM c when c >= 0 && c < 0x100000 ->
                        mk mn { zeroFields with Sdst = r; Src0 = vs / 2; Imm = 1; Ext = uint32 c }
                    | _ ->
                        let o = match loc.[off] with SR(x, _) -> needRegs [] [ x ]; x | KM c -> constToS c | _ -> failwith "uniform offset"
                        mk mn { zeroFields with Sdst = r; Src0 = vs / 2; Imm = 0; Ext = uint32 o }
                    freeTemps ()
                    freeIfDead off here
                    for j in 0 .. n - 1 do pendingLgkm.Add(r + j) |> ignore
                    loc.[d] <- SR(r, n)
                else
                    let vs = vsharp.[bnd]
                    let vo = toV off
                    needRegs [] [ vs ]
                    freeTemps ()
                    freeIfDead off here
                    let r = vpool.Alloc(n, 1)
                    let mn = if n = 1 then "buffer_load_dword" else "buffer_load_dwordx" + string n
                    mk mn { zeroFields with Data = r; Addr = vo; Srsrc = vs / 4; Soffset = 128; Offen = 1 }
                    pendingVm.Add(HashSet<int>(seq { r .. r + n - 1 }))
                    loc.[d] <- VR(r, n)
            | Instr.StoreBuffer(bnd, off, x) ->
                let vs = vsharp.[bnd]
                let vo = toV off
                let vx = toV x
                needRegs [ vo; vx ] [ vs ]
                mk "buffer_store_dword" { zeroFields with Data = vx; Addr = vo; Srsrc = vs / 4; Soffset = 128; Offen = 1 }
                pendingVm.Add(HashSet<int>())
                freeTemps ()
                freeIfDead off here; freeIfDead x here
            | Instr.If(c, t, e) ->
                let m =
                    match loc.[c] with
                    | SR(r, _) -> r
                    | KM n -> (let r = spool.Alloc(2, 2) in mk "s_mov_b64" { zeroFields with Sdst = r; Src0 = (if n <> 0 then 193 else 128) }; loc.[c] <- SR(r, 2); r)
                    | _ -> failwith "if cond"
                flush ()
                let save = spool.Alloc(2, 2)
                let lElse = newLabel ()
                let lEnd = newLabel ()
                mk "s_and_saveexec_b64" { zeroFields with Sdst = save; Src0 = m }
                items.Add(Br("s_cbranch_execz", lElse))
                gen t
                flush ()
                items.Add(Label lElse)
                if not e.Instrs.IsEmpty then
                    mk "s_andn2_b64" { zeroFields with Sdst = 126; Src0 = save; Src1 = m }
                    items.Add(Br("s_cbranch_execz", lEnd))
                    gen e
                    flush ()
                items.Add(Label lEnd)
                mk "s_mov_b64" { zeroFields with Sdst = 126; Src0 = save }
                spool.Free(save, 2)
                pos.Value <- pos.Value + 1
                freeIfDead c pos.Value
            | Instr.Return -> ()
            | other -> failwith ("AmdGfx9Backend: unsupported " + string other)
            // free values whose last use was this instruction (operands of If etc.)
            for v in (match i with
                      | Instr.Bin(_, _, _, a, b2) -> [ a; b2 ]
                      | Instr.Select(_, _, c, a, b2) -> [ c; a; b2 ]
                      | Instr.Extract(_, _, v, _) -> [ v ]
                      | Instr.LoadBuffer(_, _, _, o) -> [ o ]
                      | Instr.StoreBuffer(_, o, x) -> [ o; x ]
                      | _ -> []) do
                freeIfDead v here
            // a value never used is dead at once
            match i with
            | Instr.Bin(d, _, _, _, _) | Instr.Select(d, _, _, _, _) | Instr.Extract(d, _, _, _) | Instr.LoadBuiltin(d, _, _) ->
                if not (lastUse.ContainsKey d) then freeIfDead d here
            | _ -> ()
            // tid registers die after the last builtin that reads them (simple: never reused)
    gen k.Body
    mk "s_endpgm" zeroFields
    // ------------------------------------------------------------------ layout
    let offsets = Dictionary<int, int>()
    let mutable at = 0
    for it in items do
        match it with
        | I inst -> at <- at + inst.Size
        | Label l -> offsets.[l] <- at
        | Br _ -> at <- at + 4
    let code = List<uint32>()
    for it in items do
        match it with
        | I inst -> code.AddRange inst.Words
        | Label _ -> ()
        | Br(mn, l) ->
            let here = code.Count * 4
            let rel = (offsets.[l] - (here + 4)) / 4
            code.AddRange((make G mn { zeroFields with Simm16 = rel &&& 0xFFFF }).Words)
    let words = code.ToArray()
    // ------------------------------------------------------------------ resources
    let vgprs = max 1 vpool.High
    let sgprs = spool.High
    // LLVM convention: + VCC (2) + XNACK_MASK (2 on xnack-capable gfx902) ; granules 4 VGPRs / 16 SGPRs
    let sgprTotal = sgprs + 2 + 2
    let vgprBlocks = (vgprs + 3) / 4 - 1
    let sgprBlocks = (((sgprTotal + 15) / 16) * 16) / 8 - 1
    // FLOAT_MODE 0xC0 (f32 denorms flushed, f64/f16 kept), DX10_CLAMP, IEEE
    let rsrc1 = uint32 vgprBlocks ||| (uint32 sgprBlocks <<< 6) ||| (0xC0u <<< 12) ||| (1u <<< 21) ||| (1u <<< 23)
    let rsrc2 = Gpu.Amd.AmdEmu9.rsrc2 false 2 true needY needZ false tidigCnt 0
    ignore threads
    { Name = k.Name; Code = words; Rsrc1 = rsrc1; Rsrc2 = rsrc2; UserSgprs = 2; Local = (lx, ly, lz)
      VgprCount = vgprs; SgprCount = sgprTotal; Bindings = maxBinding + 1
      Listing = disassemble G words }
