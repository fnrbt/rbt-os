/// Gpu.Ir compute kernel -> LLVM IR text for amdgcn-amd-amdhsa (track AG).
///
/// This is an ORACLE path, not the product: llc compiles the result for
/// gfx902, and the LLVM-made code is (a) a disassembler corpus checked
/// line-for-line against llvm-objdump and (b) run on AmdEmu9 against the
/// same CPU references as our own IR->gfx9 backend (AmdGfx9Backend).
///
/// ABI (same as AmdGfx9Backend): binding b is a buffer resource
/// (ptr addrspace(8) = V#) at kernarg offset 16*b, for b = 0..max binding.
module Gpu.AmdLlvm

open System.Text
open Gpu.Ir

let private ty (t: Ty) =
    match t with
    | Scalar Bool -> "i1"
    | Scalar F32 -> "float"
    | Scalar _ -> "i32"
    | Vec (F32, n) -> "<" + string n + " x float>"
    | Vec (_, n) -> "<" + string n + " x i32>"
    | Ptr _ -> failwith "AmdLlvm: pointers not supported"

let private isFloat (t: Ty) = match t with Scalar F32 | Vec (F32, _) -> true | _ -> false
let private isUnsigned (t: Ty) = match t with Scalar U32 | Vec (U32, _) -> true | _ -> false

/// Emit LLVM IR for a compute kernel.
let emit (k: Kernel) : string =
    let (lx, ly, lz) = match k.Stage with Compute s -> s | _ -> failwith "AmdLlvm: compute kernels only"
    let sb = StringBuilder()
    let line (s: string) = sb.Append(s).Append('\n') |> ignore
    let tys = System.Collections.Generic.Dictionary<ValueId, Ty>()
    let v (id: ValueId) = "%v" + string id
    let lbl = ref 0
    let fresh () = lbl.Value <- lbl.Value + 1; lbl.Value
    let maxB = k.Buffers |> List.map (fun b -> b.Binding) |> List.fold max 0
    let body = StringBuilder()
    let bl (s: string) = body.Append("  ").Append(s).Append('\n') |> ignore
    let label (s: string) = body.Append(s).Append(":\n") |> ignore
    let usesY = ref false
    let usesZ = ref false
    // operand-type of a value (for Bin we need the operand type, not the result type)
    let rec block (b: Block) =
        for i in b.Instrs do
            match i with
            | Instr.Const(d, t, c) ->
                tys.[d] <- t
                match c with
                | CI32 n -> bl (v d + " = add i32 0, " + string n)
                | CU32 n -> bl (v d + " = add i32 0, " + string (int n))
                | CBool bb -> bl (v d + " = icmp eq i32 0, " + (if bb then "0" else "1"))
                | CF32 f -> bl (v d + " = fadd float 0.0, 0x" + (System.BitConverter.DoubleToInt64Bits(float f)).ToString("X16"))
                | CVec _ -> failwith "AmdLlvm: vector constants"
            | Instr.Bin(d, t, op, a, b2) ->
                tys.[d] <- t
                let ot = tys.[a]
                let tt = ty ot
                let x, y = v a, v b2
                let fl = isFloat ot
                let un = isUnsigned ot
                let cmp (pred: string) = bl (v d + " = " + (if fl then "fcmp " else "icmp ") + pred + " " + tt + " " + x + ", " + y)
                match op with
                | BinOp.Add -> bl (v d + " = " + (if fl then "fadd " else "add ") + tt + " " + x + ", " + y)
                | BinOp.Sub -> bl (v d + " = " + (if fl then "fsub " else "sub ") + tt + " " + x + ", " + y)
                | BinOp.Mul -> bl (v d + " = " + (if fl then "fmul " else "mul ") + tt + " " + x + ", " + y)
                | BinOp.Div -> bl (v d + " = " + (if fl then "fdiv " elif un then "udiv " else "sdiv ") + tt + " " + x + ", " + y)
                | BinOp.Rem -> bl (v d + " = " + (if fl then "frem " elif un then "urem " else "srem ") + tt + " " + x + ", " + y)
                | BinOp.And -> bl (v d + " = and " + tt + " " + x + ", " + y)
                | BinOp.Or -> bl (v d + " = or " + tt + " " + x + ", " + y)
                | BinOp.Xor -> bl (v d + " = xor " + tt + " " + x + ", " + y)
                | BinOp.Shl | BinOp.LShr | BinOp.AShr ->
                    // Ir shifts use the low 5 bits of the amount (like the hardware)
                    let m = "%m" + string d
                    bl (m + " = and i32 " + y + ", 31")
                    let o = match op with BinOp.Shl -> "shl" | BinOp.LShr -> "lshr" | _ -> "ashr"
                    bl (v d + " = " + o + " i32 " + x + ", " + m)
                | BinOp.Eq -> cmp (if fl then "oeq" else "eq")
                | BinOp.Ne -> cmp (if fl then "une" else "ne")
                | BinOp.Lt -> cmp (if fl then "olt" elif un then "ult" else "slt")
                | BinOp.Le -> cmp (if fl then "ole" elif un then "ule" else "sle")
                | BinOp.Gt -> cmp (if fl then "ogt" elif un then "ugt" else "sgt")
                | BinOp.Ge -> cmp (if fl then "oge" elif un then "uge" else "sge")
                | BinOp.Min ->
                    let f = if fl then "llvm.minnum.f32" elif un then "llvm.umin.i32" else "llvm.smin.i32"
                    bl (v d + " = call " + tt + " @" + f + "(" + tt + " " + x + ", " + tt + " " + y + ")")
                | BinOp.Max ->
                    let f = if fl then "llvm.maxnum.f32" elif un then "llvm.umax.i32" else "llvm.smax.i32"
                    bl (v d + " = call " + tt + " @" + f + "(" + tt + " " + x + ", " + tt + " " + y + ")")
                | BinOp.Dot -> failwith "AmdLlvm: dot"
            | Instr.Select(d, t, c, a, b2) ->
                tys.[d] <- t
                bl (v d + " = select i1 " + v c + ", " + ty t + " " + v a + ", " + ty t + " " + v b2)
            | Instr.Extract(d, t, vec, idx) ->
                tys.[d] <- t
                bl (v d + " = extractelement " + ty tys.[vec] + " " + v vec + ", i32 " + string idx)
            | Instr.LoadBuiltin(d, t, b) ->
                tys.[d] <- t
                let wi (c: string) = "call i32 @llvm.amdgcn.workitem.id." + c + "()"
                let wg (c: string) = "call i32 @llvm.amdgcn.workgroup.id." + c + "()"
                let mark (c: string) = (if c = "y" then usesY.Value <- true elif c = "z" then usesZ.Value <- true)
                let glob (c: string) (n: int) =
                    mark c
                    bl ("%g" + string d + "a = " + wg c)
                    bl ("%g" + string d + "b = mul i32 %g" + string d + "a, " + string n)
                    bl ("%g" + string d + "c = " + wi c)
                    bl (v d + " = add i32 %g" + string d + "b, %g" + string d + "c")
                match b with
                | Builtin.WorkitemIdX -> bl (v d + " = " + wi "x")
                | Builtin.WorkitemIdY -> mark "y"; bl (v d + " = " + wi "y")
                | Builtin.WorkitemIdZ -> mark "z"; bl (v d + " = " + wi "z")
                | Builtin.WorkgroupIdX -> bl (v d + " = " + wg "x")
                | Builtin.WorkgroupIdY -> mark "y"; bl (v d + " = " + wg "y")
                | Builtin.WorkgroupIdZ -> mark "z"; bl (v d + " = " + wg "z")
                | Builtin.GlobalInvocationIdX -> glob "x" lx
                | Builtin.GlobalInvocationIdY -> glob "y" ly
                | Builtin.GlobalInvocationIdZ -> glob "z" lz
            | Instr.LoadBuffer(d, t, bnd, off) ->
                tys.[d] <- t
                let sfx = match t with Vec (_, 4) -> "v4i32" | Vec (_, 2) -> "v2i32" | _ -> "i32"
                bl (v d + " = call " + (match t with Vec (_, n) -> "<" + string n + " x i32>" | _ -> "i32")
                    + " @llvm.amdgcn.raw.ptr.buffer.load." + sfx + "(ptr addrspace(8) %b" + string bnd + ", i32 " + v off + ", i32 0, i32 0)")
            | Instr.StoreBuffer(bnd, off, x) ->
                bl ("call void @llvm.amdgcn.raw.ptr.buffer.store.i32(i32 " + v x + ", ptr addrspace(8) %b" + string bnd + ", i32 " + v off + ", i32 0, i32 0)")
            | Instr.If(c, t, e) ->
                let n = fresh ()
                let th, el, en = "then" + string n, "else" + string n, "end" + string n
                bl ("br i1 " + v c + ", label %" + th + ", label %" + (if e.Instrs.IsEmpty then en else el))
                label th
                block t
                bl ("br label %" + en)
                if not e.Instrs.IsEmpty then
                    label el
                    block e
                    bl ("br label %" + en)
                label en
            | Instr.Return -> ()
            | other -> failwith ("AmdLlvm: unsupported " + string other)
    block k.Body
    line "target triple = \"amdgcn-amd-amdhsa\""
    line ""
    let args = String.concat ", " [ for b in 0 .. maxB -> "ptr addrspace(8) %b" + string b ]
    line ("define amdgpu_kernel void @" + k.Name + "(" + args + ") #0 !reqd_work_group_size !0 {")
    line "entry:"
    sb.Append(body) |> ignore
    line "  ret void"
    line "}"
    line ""
    for d in [ "declare i32 @llvm.amdgcn.workitem.id.x()"; "declare i32 @llvm.amdgcn.workitem.id.y()"; "declare i32 @llvm.amdgcn.workitem.id.z()"
               "declare i32 @llvm.amdgcn.workgroup.id.x()"; "declare i32 @llvm.amdgcn.workgroup.id.y()"; "declare i32 @llvm.amdgcn.workgroup.id.z()"
               "declare i32 @llvm.amdgcn.raw.ptr.buffer.load.i32(ptr addrspace(8), i32, i32, i32 immarg)"
               "declare <2 x i32> @llvm.amdgcn.raw.ptr.buffer.load.v2i32(ptr addrspace(8), i32, i32, i32 immarg)"
               "declare <4 x i32> @llvm.amdgcn.raw.ptr.buffer.load.v4i32(ptr addrspace(8), i32, i32, i32 immarg)"
               "declare void @llvm.amdgcn.raw.ptr.buffer.store.i32(i32, ptr addrspace(8), i32, i32, i32 immarg)"
               "declare i32 @llvm.smin.i32(i32, i32)"; "declare i32 @llvm.smax.i32(i32, i32)"
               "declare i32 @llvm.umin.i32(i32, i32)"; "declare i32 @llvm.umax.i32(i32, i32)"
               "declare float @llvm.minnum.f32(float, float)"; "declare float @llvm.maxnum.f32(float, float)" ] do
        line d
    let noZ = if usesZ.Value then "" else " \"amdgpu-no-workitem-id-z\" \"amdgpu-no-workgroup-id-z\""
    let noY = if usesY.Value then "" else " \"amdgpu-no-workitem-id-y\" \"amdgpu-no-workgroup-id-y\""
    let threads = lx * ly * lz
    line ("attributes #0 = { \"amdgpu-flat-work-group-size\"=\"" + string threads + "," + string threads + "\" \"uniform-work-group-size\"=\"true\""
          + " \"amdgpu-no-dispatch-ptr\" \"amdgpu-no-queue-ptr\" \"amdgpu-no-implicitarg-ptr\" \"amdgpu-no-dispatch-id\""
          + " \"amdgpu-no-heap-ptr\" \"amdgpu-no-hostcall-ptr\" \"amdgpu-no-multigrid-sync-arg\" \"amdgpu-no-completion-action\""
          + " \"amdgpu-no-default-queue\" \"amdgpu-no-lds-kernel-id\" \"amdgpu-no-flat-scratch-init\"" + noY + noZ + " }")
    line ("!0 = !{i32 " + string lx + ", i32 " + string ly + ", i32 " + string lz + "}")
    sb.ToString()
