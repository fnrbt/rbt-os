module Gpu.IntelBackend

// IR -> Intel Gen12 (Xe-LP, 8086:4680) compute kernels.
//
// The output uses the same thread ABI as Mesa's brw compiler on Gfx12.0, so
// the same walker/CURBE setup runs both:
//   r0          R0 header (group IDs in r0.1/r0.6/r0.7, scratch in r0.5)
//   r1.0        per-thread constant data: the thread's index in the group
//               (CrossThreadConstantDataReadLength = 0,
//                ConstantUrbEntryReadLength = 1)
//   buffer b -> binding table index b (untyped surface messages, HDC1)
//   image b  -> binding table index b (typed surface messages, HDC1)
//   shared   -> SLM (BTI 254); barrier = SLM fence + gateway barrier + sync.bar
//   spills   -> scratch through stateless (BTI 253) oword block messages with
//               a scratch header, as Mesa does on Gfx12.0
//
// Pipeline:
//  1. lowering: every IR value component gets its own virtual register
//     (SIMD/8 GRFs of dwords); SIMD32 instructions are split into two SIMD16
//     halves (M0/M16) like brw; typed messages are SIMD8 slot groups.
//  2. register allocation: linear scan over live intervals (extended to
//     whole loops for values that cross a loop boundary), spilling the
//     interval that ends last; spilled values are filled before / stored
//     after every instruction that touches them, NoMask.
//  3. Gen12Swsb.schedule: RegDist/SBID dependencies (Mesa's model), checked
//     hazard-free by the emulator's strict SWSB mode.
//  4. Gen12Encode.fillJumps + encodeProgram (uncompacted).
//
// SIMD width: 8, 16 or 32 on request, or chosen as the widest that compiles
// without spilling (else SIMD8).

open System
open System.Collections.Generic
open Gpu.Ir
open Gpu.Intel
open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Decode

type Gen12Kernel = {
    /// Kernel ISA (uncompacted, 16 bytes per instruction).
    Code: byte[]
    Simd: int
    LocalSize: int * int * int
    /// GRFs of cross-thread / per-thread CURBE data.
    CrossThreadRegs: int
    PerThreadRegs: int
    /// Binding table indices used (buffers and images).
    Bindings: int list
    /// Shared local memory bytes (0 if unused).
    SharedBytes: int
    /// Per-thread scratch bytes needed for spills (0 if none).
    ScratchBytes: int
    UsesBarrier: bool
    /// Spill/fill messages emitted.
    Spills: int
    Fills: int
    /// Target device (gfx12 or gfx125).
    Dev: DevInfo
}

type Options = {
    /// 8, 16, 32, or 0 to choose automatically.
    Simd: int
    /// Highest GRF number the allocator may use for values (tests lower it to
    /// force spilling). 0 = default.
    MaxGrf: int
}

let defaultOptions = { Simd = 16; MaxGrf = 0 }

exception private BackendError of string
let private fail msg : 'a = raise (BackendError msg)

let private OP_ADD = Ops.idx "add"
let private OP_MUL = Ops.idx "mul"
let private OP_MAD = Ops.idx "mad"
let private OP_AND = Ops.idx "and"
let private OP_OR = Ops.idx "or"
let private OP_XOR = Ops.idx "xor"
let private OP_NOT = Ops.idx "not"
let private OP_SHL = Ops.idx "shl"
let private OP_SHR = Ops.idx "shr"
let private OP_ASR = Ops.idx "asr"
let private OP_SEL = Ops.idx "sel"
let private OP_CMP = Ops.idx "cmp"
let private OP_RNDD = Ops.idx "rndd"
let private OP_RNDZ = Ops.idx "rndz"

let private hwTy (s: ScalarTy) =
    match s with
    | F32 -> Ty.F
    | I32 -> Ty.D
    | U32 -> Ty.UD
    | Bool -> Ty.D

let private scalarOf (t: Ir.Ty) =
    match t with
    | Scalar s -> s
    | Vec (s, _) -> s
    | Ptr _ -> fail "pointer values are not supported"

let private widthOf (t: Ir.Ty) =
    match t with
    | Vec (_, n) -> n
    | _ -> 1

// --- operands ------------------------------------------------------------------
//
// Virtual registers are encoded in Operand.Nr as VBase + id * 256 + regOffset
// until allocation rewrites them to GRF numbers.

let private VBase = 0x100000
let private isV (nr: int) = nr >= VBase
let private vId (nr: int) = (nr - VBase) / 256
let private vOff (nr: int) = (nr - VBase) % 256

let private phys (nr: int) (ty: int) : Operand =
    Operand(File = File.Grf, Nr = nr, Type = ty, VStride = 8, Width = 8, HStride = 1)
let private physScalar (nr: int) (subByte: int) (ty: int) : Operand =
    Operand(File = File.Grf, Nr = nr, SubNr = subByte, Type = ty, VStride = 0, Width = 1, HStride = 0)
let private physDst (nr: int) (ty: int) : Operand =
    Operand(File = File.Grf, Nr = nr, Type = ty, HStride = 1)
let private vsrc (id: int) (off: int) (ty: int) = phys (VBase + id * 256 + off) ty
let private vdst (id: int) (off: int) (ty: int) = physDst (VBase + id * 256 + off) ty

let private nullDst (ty: int) = Operand(File = File.Arf, Nr = Arf.Null, Type = ty, HStride = 1)
/// brw_null_reg(): null with a <8;8,1> region (what brw puts in math src1).
let private nullVec8 (ty: int) = Operand(File = File.Arf, Nr = Arf.Null, Type = ty, VStride = 8, Width = 8, HStride = 1)
let private imm (ty: int) (bits: uint64) = Operand(File = File.Imm, Type = ty, Imm = bits)
let private immD (v: int) = imm Ty.D (uint64 (uint32 v))
let private immUD (v: uint32) = imm Ty.UD (uint64 v)
let private noSwsb : Swsb = { RegDist = 0; Pipe = Pipe.None; Sbid = 0; Mode = 0 }

// --- lowering ------------------------------------------------------------------

/// A lowered IR value: one virtual register per component.
type private Val = { Comps: int[]; Sty: ScalarTy }

type private Lowering(simd: int) =
    let code = List<Inst>()
    let vsize = List<int>()
    /// SIMD16 halves per instruction
    let g = min simd 16
    let nh = simd / g
    member _.Code = code
    member _.VSize = vsize
    member _.G = g
    member _.H = nh
    /// GRFs per dword component
    member _.R = simd / 8
    member _.Add (i: Inst) = code.Add i; code.Count - 1
    member _.NewV (size: int) = vsize.Add size; vsize.Count - 1

    member l.Inst (op: int) (es: int) (chanOff: int) (dst: Operand) (srcs: Operand list) : Inst =
        let i = Inst(Op = op, ExecSize = es, ChanOffset = chanOff, Swsb = noSwsb, Dst = dst)
        srcs |> List.iteri (fun k s ->
            match k with
            | 0 -> i.Src0 <- s
            | 1 -> i.Src1 <- s
            | _ -> i.Src2 <- s)
        if Ops.numSrcs op < 2 then i.Src1 <- Operand(File = File.Bad)
        l.Add i |> ignore
        i

    /// One instruction per SIMD16 half; dst/srcs get the half index.
    member l.Alu (op: int) (dst: int -> Operand) (srcs: (int -> Operand) list) : Inst list =
        [ for h in 0 .. nh - 1 ->
            l.Inst op g (16 * h) (dst h) (srcs |> List.map (fun f -> f h)) ]

    member l.Math (func: int) (dst: int -> Operand) (a: int -> Operand) (b: int -> Operand) =
        for h in 0 .. nh - 1 do
            let i = Inst(Op = Ops.MATH, ExecSize = g, ChanOffset = 16 * h, MathFunc = func, Swsb = noSwsb,
                         Dst = dst h, Src0 = a h, Src1 = b h)
            l.Add i |> ignore

    member l.Send (sfid: int) (es: int) (chanOff: int) (dst: Operand option) (src0: Operand) (src1: Operand option)
                  (desc: uint32) (exDesc: uint32) (eot: bool) (noMask: bool) =
        let d = match dst with Some o -> o | None -> Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD)
        let s1 = match src1 with Some o -> o | None -> Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD)
        let i = Inst(Op = Ops.SEND, ExecSize = es, ChanOffset = chanOff, SendSfid = sfid, NoMask = noMask, Eot = eot,
                     DescImm = desc, ExDescImm = exDesc, Swsb = noSwsb, Dst = d, Src0 = src0, Src1 = s1)
        l.Add i |> ignore

    /// Branch with JIP/UIP left for Gen12Encode.fillJumps.
    member l.Branch (op: int) (predicated: bool) : int =
        let i = Inst(Op = op, ExecSize = simd, Swsb = noSwsb, PredControl = (if predicated then 1 else 0))
        i.Src0 <- Operand(File = File.Bad)
        i.Src1 <- Operand(File = File.Bad)
        l.Add i

/// Lower an IR kernel to Gen12 instructions over virtual registers.
let private lower (k: Kernel) (simd: int) (dev: DevInfo) : Lowering * HashSet<int> * bool =
    let xehp = dev.Verx10 >= 125
    let (lx, ly, lz) =
        match k.Stage with
        | Compute s -> s
        | _ -> fail "only compute kernels are supported"
    let pow2 v = v > 0 && (v &&& (v - 1)) = 0
    if not (pow2 lx && pow2 ly && pow2 lz) then fail "local size must be powers of two"
    let log2 (v: int) = Numerics.BitOperations.Log2(uint32 v)
    let l = Lowering(simd)
    let G, H, R = l.G, l.H, l.R
    let vals = Dictionary<ValueId, Val>()
    let valOf (v: ValueId) = match vals.TryGetValue v with | true, x -> x | _ -> fail ("undefined value %" + string v)
    let newVal (sty: ScalarTy) (n: int) = { Comps = Array.init n (fun _ -> l.NewV R); Sty = sty }
    let define (v: ValueId) (sty: ScalarTy) (n: int) = let x = newVal sty n in vals.[v] <- x; x
    // half h of component c (dword region of G lanes)
    let cs (x: Val) (c: int) (ty: int) = fun h -> vsrc x.Comps.[c] (2 * h) ty
    let cd (x: Val) (c: int) (ty: int) = fun h -> vdst x.Comps.[c] (2 * h) ty
    let hw (x: Val) = hwTy x.Sty
    let k' (o: Operand) = fun (_: int) -> o
    let bindings = HashSet<int>()
    let mutable usesBarrier = false

    // --- builtins, computed once at the top (all dispatched channels on) ---
    let rec usedBuiltins (b: Block) : Builtin list =
        b.Instrs |> List.collect (fun i ->
            match i with
            | Instr.LoadBuiltin (_, _, bi) -> [ bi ]
            | Instr.If (_, t, e) -> usedBuiltins t @ usedBuiltins e
            | Instr.Loop body -> usedBuiltins body
            | _ -> [])
    let builtinVals = Dictionary<Builtin, Val>()
    let localIndex =
        lazy (
            // lanes 0..simd-1 as uw (like brw), then + subgroup * simd
            let lanes = l.NewV (max 1 (simd / 16))
            let i0 = l.Inst Ops.MOV 8 0 (vdst lanes 0 Ty.UW) [ imm Ty.V 0x76543210UL ]
            i0.NoMask <- true
            if simd >= 16 then
                let i1 = l.Inst OP_ADD 8 0 (Operand(File = File.Grf, Nr = VBase + lanes * 256, SubNr = 16, Type = Ty.UW, HStride = 1))
                                [ Operand(File = File.Grf, Nr = VBase + lanes * 256, Type = Ty.UW, VStride = 8, Width = 8, HStride = 1); imm Ty.UW 8UL ]
                i1.NoMask <- true
            if simd = 32 then
                let i2 = l.Inst OP_ADD 16 0 (vdst lanes 1 Ty.UW)
                                [ Operand(File = File.Grf, Nr = VBase + lanes * 256, Type = Ty.UW, VStride = 16, Width = 16, HStride = 1); imm Ty.UW 16UL ]
                i2.NoMask <- true
            let li = newVal U32 1
            let tmp = newVal U32 1
            l.Alu Ops.MOV (cd li 0 Ty.UD)
                [ fun h -> Operand(File = File.Grf, Nr = VBase + lanes * 256 + h, Type = Ty.UW,
                                   VStride = 8, Width = 8, HStride = 1) ] |> ignore
            if xehp then
                // Gfx12.5: the thread's index in the group is r0.2[7:0]
                l.Alu OP_AND (cd tmp 0 Ty.UD) [ k' (physScalar 0 8 Ty.UD); k' (immUD 0xFFu) ] |> ignore
                l.Alu OP_SHL (cd tmp 0 Ty.UD) [ cs tmp 0 Ty.UD; k' (immUD (uint32 (log2 simd))) ] |> ignore
            else
                l.Alu OP_SHL (cd tmp 0 Ty.UD) [ k' (physScalar 1 0 Ty.UD); k' (immUD (uint32 (log2 simd))) ] |> ignore
            l.Alu OP_ADD (cd li 0 Ty.UD) [ cs li 0 Ty.UD; cs tmp 0 Ty.UD ] |> ignore
            li)
    let rec builtin (b: Builtin) : Val =
        match builtinVals.TryGetValue b with
        | true, x -> x
        | _ ->
            let r = newVal I32 1
            let d = cd r 0 Ty.D
            match b with
            | Builtin.WorkitemIdX ->
                l.Alu OP_AND d [ cs localIndex.Value 0 Ty.UD; k' (immUD (uint32 (lx - 1))) ] |> ignore
            | Builtin.WorkitemIdY ->
                l.Alu OP_SHR d [ cs localIndex.Value 0 Ty.UD; k' (immUD (uint32 (log2 lx))) ] |> ignore
                l.Alu OP_AND d [ cs r 0 Ty.UD; k' (immUD (uint32 (ly - 1))) ] |> ignore
            | Builtin.WorkitemIdZ ->
                l.Alu OP_SHR d [ cs localIndex.Value 0 Ty.UD; k' (immUD (uint32 (log2 (lx * ly)))) ] |> ignore
            | Builtin.WorkgroupIdX -> l.Alu Ops.MOV d [ k' (physScalar 0 4 Ty.D) ] |> ignore
            | Builtin.WorkgroupIdY -> l.Alu Ops.MOV d [ k' (physScalar 0 24 Ty.D) ] |> ignore
            | Builtin.WorkgroupIdZ -> l.Alu Ops.MOV d [ k' (physScalar 0 28 Ty.D) ] |> ignore
            | Builtin.GlobalInvocationIdX | Builtin.GlobalInvocationIdY | Builtin.GlobalInvocationIdZ ->
                let (wg, li, sz) =
                    match b with
                    | Builtin.GlobalInvocationIdX -> (Builtin.WorkgroupIdX, Builtin.WorkitemIdX, lx)
                    | Builtin.GlobalInvocationIdY -> (Builtin.WorkgroupIdY, Builtin.WorkitemIdY, ly)
                    | _ -> (Builtin.WorkgroupIdZ, Builtin.WorkitemIdZ, lz)
                let w = builtin wg
                let lv = builtin li
                l.Alu OP_SHL d [ cs w 0 Ty.D; k' (immUD (uint32 (log2 sz))) ] |> ignore
                l.Alu OP_ADD d [ cs r 0 Ty.D; cs lv 0 Ty.D ] |> ignore
            builtinVals.[b] <- r
            r
    for b in usedBuiltins k.Body |> List.distinct do builtin b |> ignore

    // --- message helpers ---
    let cmaskOf n = (~~~((1 <<< n) - 1)) &&& 0xF
    let simdMode = if G = 16 then 1 else 2            // untyped rw: mc[5:4]
    /// Contiguous payload of components (per half): reuse the component's
    /// register when there is one, else copy into a fresh payload vreg.
    let payload (x: Val) (h: int) : Operand =
        if x.Comps.Length = 1 then vsrc x.Comps.[0] (2 * h) Ty.UD
        else
            let p = l.NewV (x.Comps.Length * (G / 8))
            for c in 0 .. x.Comps.Length - 1 do
                l.Inst Ops.MOV G (16 * h) (vdst p (c * (G / 8)) Ty.UD) [ vsrc x.Comps.[c] (2 * h) Ty.UD ] |> ignore
            vsrc p 0 Ty.UD
    // Gfx12.5 LSC: desc = op | a32 <<7 | d32 <<9 | vect <<12 | cache <<17
    //   | rlen <<20 | mlen <<25 | addr type <<29 (3 BTI, 0 flat for SLM);
    // ex_desc = BTI <<24 | src1 length <<6.
    let lscSfid (bti: int) = if bti = 254 then Sfid.Slm else Sfid.Ugm
    let lscDesc (op: int) (bti: int) (vect: int) (cache: int) (rlen: int) =
        let regs = G / 8
        let at = if bti = 254 then 0u else 3u
        uint32 op ||| (2u <<< 7) ||| (2u <<< 9) ||| (uint32 vect <<< 12) ||| (uint32 cache <<< 17)
        ||| (uint32 rlen <<< 20) ||| (uint32 regs <<< 25) ||| (at <<< 29)
    let lscExDesc (bti: int) (exLen: int) =
        (if bti = 254 then 0u else uint32 bti <<< 24) ||| (uint32 exLen <<< 6)
    let untypedRead (dstV: Val) (bti: int) (off: Val) =
        let n = dstV.Comps.Length
        let mc = (simdMode <<< 4) ||| cmaskOf n
        let regs = G / 8
        let desc =
            if xehp then lscDesc 0 bti (n - 1) 0 (n * regs)
            else (uint32 regs <<< 25) ||| (uint32 (n * regs) <<< 20) ||| (0x01u <<< 14) ||| (uint32 mc <<< 8) ||| uint32 bti
        let sfid = if xehp then lscSfid bti else Sfid.Hdc1
        let exD = if xehp then lscExDesc bti 0 else 0u
        for h in 0 .. H - 1 do
            if n = 1 then
                l.Send sfid G (16 * h) (Some (vdst dstV.Comps.[0] (2 * h) Ty.UD)) (vsrc off.Comps.[0] (2 * h) Ty.UD) None desc exD false false
            else
                let resp = l.NewV (n * regs)
                l.Send sfid G (16 * h) (Some (vdst resp 0 Ty.UD)) (vsrc off.Comps.[0] (2 * h) Ty.UD) None desc exD false false
                for c in 0 .. n - 1 do
                    l.Inst Ops.MOV G (16 * h) (vdst dstV.Comps.[c] (2 * h) Ty.UD) [ vsrc resp (c * regs) Ty.UD ] |> ignore
    let untypedWrite (bti: int) (off: Val) (value: Val) =
        let n = value.Comps.Length
        let mc = (simdMode <<< 4) ||| cmaskOf n
        let regs = G / 8
        let desc =
            if xehp then lscDesc 4 bti (n - 1) 0 0
            else (uint32 regs <<< 25) ||| (0x09u <<< 14) ||| (uint32 mc <<< 8) ||| uint32 bti
        let exDesc = if xehp then lscExDesc bti (n * regs) else uint32 (n * regs) <<< 6
        let sfid = if xehp then lscSfid bti else Sfid.Hdc1
        for h in 0 .. H - 1 do
            let data = payload value h
            l.Send sfid G (16 * h) None (vsrc off.Comps.[0] (2 * h) Ty.UD) (Some data) desc exDesc false false
    let aopOf (op: AtomicOp) (sty: ScalarTy) =
        match op, sty with
        | AAdd, _ -> 7
        | AAnd, _ -> 1
        | AOr, _ -> 2
        | AXor, _ -> 3
        | AXchg, _ -> 4
        | AMin, I32 -> 11
        | AMax, I32 -> 10
        | AMin, U32 -> 13
        | AMax, U32 -> 12
        | _ -> fail (sprintf "atomic %A on %A is not supported" op sty)
    let untypedAtomic (dstV: Val) (bti: int) (aop: int) (off: Val) (x: Val) =
        let regs = G / 8
        let mc = (if G = 8 then 1 <<< 4 else 0) ||| (1 <<< 5) ||| aop
        // legacy AOP -> LSC atomic opcode
        let lscOp =
            match aop with
            | 7 -> 12 | 1 -> 24 | 2 -> 25 | 3 -> 26 | 4 -> 11 | 11 -> 14 | 10 -> 15 | 13 -> 16 | 12 -> 17
            | _ -> fail (sprintf "atomic op %d has no LSC form" aop)
        let desc =
            if xehp then lscDesc lscOp bti 0 2 regs
            else (uint32 regs <<< 25) ||| (uint32 regs <<< 20) ||| (0x02u <<< 14) ||| (uint32 mc <<< 8) ||| uint32 bti
        let exDesc = if xehp then lscExDesc bti regs else uint32 regs <<< 6
        let sfid = if xehp then lscSfid bti else Sfid.Hdc1
        for h in 0 .. H - 1 do
            l.Send sfid G (16 * h) (Some (vdst dstV.Comps.[0] (2 * h) Ty.UD)) (vsrc off.Comps.[0] (2 * h) Ty.UD)
                   (Some (vsrc x.Comps.[0] (2 * h) Ty.UD)) desc exDesc false false
    /// Typed messages: SIMD8 slot groups; the payload is the 8 lanes of each
    /// coordinate / data component.
    let typedPayload (parts: Val list) (s: int) : Operand =
        let p = l.NewV parts.Length
        parts |> List.iteri (fun k x ->
            l.Inst Ops.MOV 8 (8 * s) (vdst p k Ty.UD) [ vsrc x.Comps.[0] s Ty.UD ] |> ignore)
        vsrc p 0 Ty.UD
    let coordParts (c: Val) = [ for i in 0 .. c.Comps.Length - 1 -> { Comps = [| c.Comps.[i] |]; Sty = c.Sty } ]
    let typedRead (dstV: Val) (bti: int) (coord: Val) =
        let n = dstV.Comps.Length
        let coords = coordParts coord
        for s in 0 .. simd / 8 - 1 do
            let slot = if s % 2 = 0 then 1 else 2
            let mc = (slot <<< 4) ||| cmaskOf n
            let desc = (uint32 coords.Length <<< 25) ||| (uint32 n <<< 20) ||| (0x05u <<< 14) ||| (uint32 mc <<< 8) ||| uint32 bti
            let src = typedPayload coords s
            let resp = l.NewV n
            l.Send Sfid.Hdc1 8 (8 * s) (Some (vdst resp 0 Ty.UD)) src None desc 0u false false
            for c in 0 .. n - 1 do
                l.Inst Ops.MOV 8 (8 * s) (vdst dstV.Comps.[c] s Ty.UD) [ vsrc resp c Ty.UD ] |> ignore
    let typedWrite (bti: int) (coord: Val) (value: Val) =
        let n = value.Comps.Length
        let coords = coordParts coord
        for s in 0 .. simd / 8 - 1 do
            let slot = if s % 2 = 0 then 1 else 2
            let mc = (slot <<< 4) ||| cmaskOf n
            let desc = (uint32 coords.Length <<< 25) ||| (0x0du <<< 14) ||| (uint32 mc <<< 8) ||| uint32 bti
            let src = typedPayload coords s
            let data = typedPayload [ for c in 0 .. n - 1 -> { Comps = [| value.Comps.[c] |]; Sty = value.Sty } ] s
            l.Send Sfid.Hdc1 8 (8 * s) None src (Some data) desc (uint32 n <<< 6) false false
    let barrier () =
        usesBarrier <- true
        // SLM fence (commit), wait for it, then signal and wait on the barrier
        let hdr = l.NewV 1
        let i0 = l.Inst Ops.MOV 8 0 (vdst hdr 0 Ty.UD) [ phys 0 Ty.UD ]
        i0.NoMask <- true
        let fenceDst = l.NewV 1
        if xehp then
            // fence.slm.threadgroup (Mesa: send.slm desc 0x0210011f)
            l.Send Sfid.Slm 1 0 (Some (vdst fenceDst 0 Ty.UD)) (vsrc hdr 0 Ty.UD) None 0x0210011Fu 0u false true
        else
            l.Send Sfid.Hdc0 1 0 (Some (vdst fenceDst 0 Ty.UD)) (vsrc hdr 0 Ty.UD) None
                   ((1u <<< 25) ||| (1u <<< 20) ||| (1u <<< 19) ||| (7u <<< 14) ||| (0x20u <<< 8) ||| 254u) 0u false true
        let bar = l.NewV 1
        // reading the fence response orders the barrier after the fence
        let i1 = l.Inst Ops.MOV 8 0 (vdst bar 0 Ty.UD) [ vsrc fenceDst 0 Ty.UD ]
        i1.NoMask <- true
        if xehp then
            // BSpec 54006 (Mesa setup_barrier_message_payload_gfx125): zero
            // payload, r0.2[31:24] into m0.2[31:24] and m0.2[23:16]
            let z = l.Inst Ops.MOV 8 0 (vdst bar 0 Ty.UD) [ immUD 0u ]
            z.NoMask <- true
            let i2 = l.Inst Ops.MOV 2 0 (Operand(File = File.Grf, Nr = VBase + bar * 256, SubNr = 10, Type = Ty.UB, HStride = 1))
                            [ Operand(File = File.Grf, Nr = 0, SubNr = 11, Type = Ty.UB, VStride = 0, Width = 1, HStride = 0) ]
            i2.NoMask <- true
        else
            let i2 = l.Inst OP_AND 1 0 (Operand(File = File.Grf, Nr = VBase + bar * 256, SubNr = 8, Type = Ty.UD, HStride = 1))
                            [ physScalar 0 8 Ty.UD; immUD 0x7f000000u ]
            i2.NoMask <- true
        l.Send Sfid.Gateway G 0 None (vsrc bar 0 Ty.UD) None ((1u <<< 25) ||| 4u) 0u false true
        let s = Inst(Op = Ops.SYNC, ExecSize = G, NoMask = true, SyncFunc = 0xe, Swsb = noSwsb,
                     Dst = nullDst Ty.UD, Src0 = Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD, VStride = 0, Width = 1, HStride = 0))
        s.Src1 <- Operand(File = File.Bad)
        l.Add s |> ignore

    let mutable loopDepth = 0
    let rec block (b: Block) =
        for ins in b.Instrs do instr ins
    and instr (ins: Instr) =
        match ins with
        | Instr.Const (v, t, c) ->
            let sty = scalarOf t
            let x = define v sty (widthOf t)
            let rec put (cc: Const) (comp: int) =
                let d = cd x comp (hwTy sty)
                match cc with
                | CF32 f -> l.Alu Ops.MOV d [ k' (imm Ty.F (uint64 (uint32 (BitConverter.SingleToInt32Bits f)))) ] |> ignore
                | CI32 i -> l.Alu Ops.MOV d [ k' (immD i) ] |> ignore
                | CU32 u -> l.Alu Ops.MOV d [ k' (immUD u) ] |> ignore
                | CBool bv -> l.Alu Ops.MOV d [ k' (immD (if bv then -1 else 0)) ] |> ignore
                | CVec cs' -> cs' |> List.iteri (fun j c' -> put c' j)
            put c 0
        | Instr.Bin (v, t, op, a, b) ->
            let isCmp = (match op with BinOp.Eq | BinOp.Ne | BinOp.Lt | BinOp.Le | BinOp.Gt | BinOp.Ge -> true | _ -> false)
            let xa = valOf a
            let xb = valOf b
            let n = xa.Comps.Length
            // comparison results are bools (0 / ~0 dwords) whatever type the
            // frontend declared for them
            let resSty = if isCmp then Bool else scalarOf t
            let r = define v resSty (if op = BinOp.Dot then 1 else widthOf t)
            let ht = hw xa
            let isF = (xa.Sty = F32)
            for c in 0 .. (if op = BinOp.Dot then 0 else n - 1) do
                let d = cd r c (hwTy resSty)
                let sa = cs xa c ht
                let sb = cs xb c ht
                let cmp cm =
                    for i in l.Alu OP_CMP (cd r c Ty.D) [ sa; sb ] do i.Cmod <- cm
                match op with
                | BinOp.Add -> l.Alu OP_ADD d [ sa; sb ] |> ignore
                | BinOp.Sub ->
                    l.Alu OP_ADD d [ sa; (fun h -> let o = sb h in o.Negate <- true; o) ] |> ignore
                | BinOp.Mul when isF -> l.Alu OP_MUL d [ sa; sb ] |> ignore
                | BinOp.Mul ->
                    // 32x32 -> low 32 bits, as brw does on Gfx12:
                    //   lo = a * b.lo16; hi = a * b.hi16; lo.hi16 += hi.lo16
                    let tmp = l.NewV R
                    let bw (sub: int) = fun h ->
                        Operand(File = File.Grf, Nr = VBase + xb.Comps.[c] * 256 + 2 * h, SubNr = sub, Type = Ty.UW,
                                VStride = 16, Width = 8, HStride = 2)
                    l.Alu OP_MUL (cd r c ht) [ sa; bw 0 ] |> ignore
                    l.Alu OP_MUL (fun h -> vdst tmp (2 * h) ht) [ sa; bw 2 ] |> ignore
                    let hiDst h = Operand(File = File.Grf, Nr = VBase + r.Comps.[c] * 256 + 2 * h, SubNr = 2, Type = Ty.UW, HStride = 2)
                    let hiSrc h = Operand(File = File.Grf, Nr = VBase + r.Comps.[c] * 256 + 2 * h, SubNr = 2, Type = Ty.UW, VStride = 16, Width = 8, HStride = 2)
                    let tSrc h = Operand(File = File.Grf, Nr = VBase + tmp * 256 + 2 * h, Type = Ty.UW, VStride = 16, Width = 8, HStride = 2)
                    l.Alu OP_ADD hiDst [ hiSrc; tSrc ] |> ignore
                | BinOp.Div when isF -> l.Math 9 d sa sb
                | BinOp.Div | BinOp.Rem ->
                    // math INT DIV quotient (0xC) / remainder (0xD): SIMD8
                    // only on Gfx12.0 (PRM "math" restrictions; brw does the same)
                    let t = if xa.Sty = U32 then Ty.UD else Ty.D
                    let func = if op = BinOp.Div then 0xC else 0xD
                    for q in 0 .. simd / 8 - 1 do
                        let i = Inst(Op = Ops.MATH, ExecSize = 8, ChanOffset = 8 * q, MathFunc = func, Swsb = noSwsb,
                                     Dst = vdst r.Comps.[c] q t, Src0 = vsrc xa.Comps.[c] q t, Src1 = vsrc xb.Comps.[c] q t)
                        l.Add i |> ignore
                | BinOp.And -> l.Alu OP_AND d [ sa; sb ] |> ignore
                | BinOp.Or -> l.Alu OP_OR d [ sa; sb ] |> ignore
                | BinOp.Xor -> l.Alu OP_XOR d [ sa; sb ] |> ignore
                | BinOp.Shl -> l.Alu OP_SHL d [ sa; sb ] |> ignore
                | BinOp.LShr -> l.Alu OP_SHR (cd r c Ty.UD) [ cs xa c Ty.UD; sb ] |> ignore
                | BinOp.AShr -> l.Alu OP_ASR (cd r c Ty.D) [ cs xa c Ty.D; sb ] |> ignore
                | BinOp.Min | BinOp.Max ->
                    for i in l.Alu OP_SEL d [ sa; sb ] do i.Cmod <- (if op = BinOp.Min then Cond.L else Cond.GE)
                | BinOp.Eq -> cmp Cond.Z
                | BinOp.Ne -> cmp Cond.NZ
                | BinOp.Lt -> cmp Cond.L
                | BinOp.Le -> cmp Cond.LE
                | BinOp.Gt -> cmp Cond.G
                | BinOp.Ge -> cmp Cond.GE
                | BinOp.Dot ->
                    if not isF then fail "integer dot product is not supported"
                    l.Alu OP_MUL (cd r 0 Ty.F) [ cs xa 0 Ty.F; cs xb 0 Ty.F ] |> ignore
                    for cc in 1 .. n - 1 do
                        l.Alu OP_MAD (cd r 0 Ty.F) [ cs r 0 Ty.F; cs xa cc Ty.F; cs xb cc Ty.F ] |> ignore
        | Instr.Un (v, t, op, a) ->
            let xa = valOf a
            let sty = scalarOf t
            let r = define v sty (widthOf t)
            let ht = hwTy sty
            for c in 0 .. widthOf t - 1 do
                let d = cd r c ht
                let sa = cs xa c ht
                let modded (neg: bool) (abs': bool) = fun h ->
                    let s = sa h
                    s.Negate <- neg
                    s.Abs <- abs'
                    s
                let none = k' (nullVec8 Ty.F)
                match op with
                | UnOp.Neg -> l.Alu Ops.MOV d [ modded true false ] |> ignore
                | UnOp.Abs -> l.Alu Ops.MOV d [ modded false true ] |> ignore
                | UnOp.Not -> l.Alu OP_NOT d [ sa ] |> ignore
                | UnOp.Floor -> l.Alu OP_RNDD d [ sa ] |> ignore
                | UnOp.Trunc -> l.Alu OP_RNDZ d [ sa ] |> ignore
                | UnOp.Ceil ->
                    // ceil(x) = -floor(-x)
                    l.Alu OP_RNDD d [ modded true false ] |> ignore
                    l.Alu Ops.MOV d [ (fun h -> let s = cs r c ht h in s.Negate <- true; s) ] |> ignore
                | UnOp.Sqrt -> l.Math 4 d sa none
                | UnOp.Rsqrt -> l.Math 5 d sa none
                | UnOp.Rcp -> l.Math 1 d sa none
                | UnOp.Sin -> l.Math 6 d sa none
                | UnOp.Cos -> l.Math 7 d sa none
                | UnOp.Exp2 -> l.Math 3 d sa none
                | UnOp.Log2 -> l.Math 2 d sa none
        | Instr.Extract (v, t, a, idx) ->
            let xa = valOf a
            let r = define v (scalarOf t) 1
            l.Alu Ops.MOV (cd r 0 (hw r)) [ cs xa idx (hw r) ] |> ignore
        | Instr.Insert (v, t, a, idx, x) ->
            let xa = valOf a
            let xx = valOf x
            let r = define v (scalarOf t) (widthOf t)
            for c in 0 .. widthOf t - 1 do
                l.Alu Ops.MOV (cd r c (hw r)) [ (if c = idx then cs xx 0 (hw r) else cs xa c (hw r)) ] |> ignore
        | Instr.Compose (v, t, parts) ->
            let r = define v (scalarOf t) (widthOf t)
            parts |> List.iteri (fun c p -> l.Alu Ops.MOV (cd r c (hw r)) [ cs (valOf p) 0 (hw r) ] |> ignore)
        | Instr.Select (v, t, cnd, a, b) ->
            let xc = valOf cnd
            let xa = valOf a
            let xb = valOf b
            let r = define v (scalarOf t) (widthOf t)
            for i in l.Alu OP_CMP (k' (nullDst Ty.D)) [ cs xc 0 Ty.D; k' (immD 0) ] do i.Cmod <- Cond.NZ
            for c in 0 .. widthOf t - 1 do
                for s in l.Alu OP_SEL (cd r c (hw r)) [ cs xa c (hw r); cs xb c (hw r) ] do s.PredControl <- 1
        | Instr.LoadBuiltin (v, t, b) ->
            let r = define v (scalarOf t) 1
            l.Alu Ops.MOV (cd r 0 (hw r)) [ cs (builtin b) 0 (hw r) ] |> ignore
        | Instr.LoadBuffer (v, t, binding, off) ->
            bindings.Add binding |> ignore
            untypedRead (define v (scalarOf t) (widthOf t)) binding (valOf off)
        | Instr.StoreBuffer (binding, off, value) ->
            bindings.Add binding |> ignore
            untypedWrite binding (valOf off) (valOf value)
        | Instr.LoadShared (v, t, off) ->
            if k.SharedBytes <= 0 then fail "shared memory access in a kernel with SharedBytes = 0"
            untypedRead (define v (scalarOf t) (widthOf t)) 254 (valOf off)
        | Instr.StoreShared (off, value) ->
            if k.SharedBytes <= 0 then fail "shared memory access in a kernel with SharedBytes = 0"
            untypedWrite 254 (valOf off) (valOf value)
        | Instr.AtomicBuffer (v, t, op, binding, off, x) ->
            bindings.Add binding |> ignore
            let sty = scalarOf t
            untypedAtomic (define v sty 1) binding (aopOf op sty) (valOf off) (valOf x)
        | Instr.AtomicShared (v, t, op, off, x) ->
            if k.SharedBytes <= 0 then fail "shared memory access in a kernel with SharedBytes = 0"
            let sty = scalarOf t
            untypedAtomic (define v sty 1) 254 (aopOf op sty) (valOf off) (valOf x)
        | Instr.Barrier ->
            if loopDepth > 0 then () // allowed; uniform control flow is the program's responsibility
            barrier ()
        | Instr.LoadImage (v, t, binding, coord) ->
            bindings.Add binding |> ignore
            typedRead (define v (scalarOf t) (widthOf t)) binding (valOf coord)
        | Instr.StoreImage (binding, coord, value) ->
            bindings.Add binding |> ignore
            typedWrite binding (valOf coord) (valOf value)
        | Instr.If (cnd, thenB, elseB) ->
            for i in l.Alu OP_CMP (k' (nullDst Ty.D)) [ cs (valOf cnd) 0 Ty.D; k' (immD 0) ] do i.Cmod <- Cond.NZ
            l.Branch Ops.IF true |> ignore
            block thenB
            if not elseB.Instrs.IsEmpty then
                l.Branch Ops.ELSE false |> ignore
                block elseB
            l.Branch Ops.ENDIF false |> ignore
        | Instr.Loop body ->
            let start = l.Code.Count
            loopDepth <- loopDepth + 1
            block body
            if l.Code.Count = start then fail "empty loop"
            let whileAt = l.Branch Ops.WHILE false
            l.Code.[whileAt].Src0 <- immD (16 * (start - whileAt))
            loopDepth <- loopDepth - 1
        | Instr.Break ->
            if loopDepth = 0 then fail "break outside a loop"
            l.Branch Ops.BREAK false |> ignore
        | Instr.Continue ->
            if loopDepth = 0 then fail "continue outside a loop"
            l.Branch Ops.CONT false |> ignore
        | Instr.Return -> ()
        | Instr.LoadInput _ | Instr.StoreOutput _ | Instr.LoadUniform _ | Instr.SampleTexture _ ->
            fail ("unsupported instruction for compute: " + sprintf "%A" ins)

    // Return is only allowed as the final top-level instruction.
    let rec checkReturns (b: Block) (top: bool) =
        b.Instrs |> List.iteri (fun idx ins ->
            match ins with
            | Instr.Return when not (top && idx = b.Instrs.Length - 1) -> fail "early return is not supported"
            | Instr.If (_, t, f) -> checkReturns t false; checkReturns f false
            | Instr.Loop bd -> checkReturns bd false
            | _ -> ())
    checkReturns k.Body true
    block k.Body
    // EOT: (W) mov (8) r127 r0; (W) send.ts null r127 {EOT}
    let m = l.Inst Ops.MOV 8 0 (physDst 127 Ty.UD) [ phys 0 Ty.UD ]
    m.NoMask <- true
    // Gfx12.5 ends compute threads through the message gateway
    l.Send (if xehp then Sfid.Gateway else Sfid.ThreadSpawner) G 0 None (phys 127 Ty.UD) None 0x02000000u 0u true true
    (l, bindings, usesBarrier)

// --- register allocation -------------------------------------------------------

/// Rebuild an instruction list with extra instructions before/after some
/// entries, keeping WHILE loop targets (relative Src0) pointing at the first
/// instruction emitted for the loop's start.
let private rebuild (insts: Inst[]) (before: int -> Inst list) (after: int -> Inst list) : Inst[] =
    let out = List<Inst>()
    let first = Array.zeroCreate (insts.Length + 1)
    let at = Array.zeroCreate insts.Length
    for k in 0 .. insts.Length - 1 do
        first.[k] <- out.Count
        out.AddRange (before k)
        at.[k] <- out.Count
        out.Add insts.[k]
        out.AddRange (after k)
    first.[insts.Length] <- out.Count
    for k in 0 .. insts.Length - 1 do
        let i = insts.[k]
        if i.Op = Ops.WHILE then
            let start = k + int (int32 (uint32 i.Src0.Imm)) / 16
            i.Src0 <- immD (16 * (first.[start] - at.[k]))
    out.ToArray()

/// Virtual registers referenced by an instruction: (reads, writes).
let private vrefs (i: Inst) : int list * int list =
    let r = List<int>()
    let w = List<int>()
    let srcs = [ i.Src0; (if Ops.numSrcs i.Op >= 2 || Ops.isSend i.Op then i.Src1 else Operand()); i.Src2 ]
    for o in srcs do
        if o.File = File.Grf && isV o.Nr then r.Add (vId o.Nr)
    if i.Dst.File = File.Grf && isV i.Dst.Nr then w.Add (vId i.Dst.Nr)
    (List.ofSeq r, List.ofSeq w)

type private RaResult = { Code: Inst[]; ScratchBytes: int; Spills: int; Fills: int }

let private allocate (l: Lowering) (maxGrf: int) : RaResult =
    let insts = l.Code.ToArray()
    let nv = l.VSize.Count
    let size = l.VSize.ToArray()
    // live intervals over instruction indices
    let start = Array.create nv Int32.MaxValue
    let fin = Array.create nv -1
    for p in 0 .. insts.Length - 1 do
        let (rs, ws) = vrefs insts.[p]
        for v in rs @ ws do
            start.[v] <- min start.[v] p
            fin.[v] <- max fin.[v] p
    // loops: [start, while]; an interval crossing a loop boundary covers the loop
    let loops =
        [ for p in 0 .. insts.Length - 1 do
            if insts.[p].Op = Ops.WHILE then
                yield (p + int (int32 (uint32 insts.[p].Src0.Imm)) / 16, p) ]
    let mutable changed = true
    while changed do
        changed <- false
        for v in 0 .. nv - 1 do
            if fin.[v] >= 0 then
                for (ls, le) in loops do
                    let inside p = p >= ls && p <= le
                    if inside start.[v] <> inside fin.[v] then
                        let s' = min start.[v] ls
                        let e' = max fin.[v] le
                        if s' <> start.[v] || e' <> fin.[v] then
                            start.[v] <- s'
                            fin.[v] <- e'
                            changed <- true
    // registers: r0 header, r1 per-thread data, r127 EOT. With spilling, the
    // top of the file holds the scratch header and fill/spill temporaries.
    let top = if maxGrf > 0 then min maxGrf 126 else 126
    let tempCount = 24
    let tryAlloc (limit: int) (allowSpill: bool) : (int[] * bool[]) option =
        let assign = Array.create nv -1
        let spilled = Array.zeroCreate<bool> nv
        let free = Array.create 128 false
        for r in 2 .. limit do free.[r] <- true
        let order = [| 0 .. nv - 1 |] |> Array.filter (fun v -> fin.[v] >= 0) |> Array.sortBy (fun v -> start.[v], v)
        let active = List<int>()
        let mutable ok = true
        let findBlock (n: int) =
            let mutable found = -1
            let mutable r = 2
            while found < 0 && r + n - 1 <= limit do
                let mutable fits = true
                for q in r .. r + n - 1 do if not free.[q] then fits <- false
                if fits then found <- r else r <- r + 1
            found
        for v in order do
            if ok then
                // expire
                for a in List.ofSeq active do
                    if fin.[a] < start.[v] then
                        active.Remove a |> ignore
                        for q in assign.[a] .. assign.[a] + size.[a] - 1 do free.[q] <- true
                let mutable r = findBlock size.[v]
                while r < 0 && ok do
                    if not allowSpill then ok <- false
                    else
                        // spill the interval (active or this one) that ends last
                        let cand =
                            if active.Count = 0 then v
                            else
                                let a = active |> Seq.maxBy (fun a -> fin.[a])
                                if fin.[a] > fin.[v] then a else v
                        if cand = v then
                            spilled.[v] <- true
                            r <- Int32.MaxValue
                        else
                            spilled.[cand] <- true
                            active.Remove cand |> ignore
                            for q in assign.[cand] .. assign.[cand] + size.[cand] - 1 do free.[q] <- true
                            assign.[cand] <- -1
                            r <- findBlock size.[v]
                if ok && r <> Int32.MaxValue then
                    assign.[v] <- r
                    for q in r .. r + size.[v] - 1 do free.[q] <- false
                    active.Add v
        if ok then Some (assign, spilled) else None
    let rewrite (assign: int[]) (temps: Dictionary<int, int>) (i: Inst) =
        let fix (o: Operand) =
            if o.File = File.Grf && isV o.Nr then
                let v = vId o.Nr
                let b = match temps.TryGetValue v with | true, t -> t | _ -> assign.[v]
                o.Nr <- b + vOff o.Nr
        fix i.Dst; fix i.Src0; fix i.Src1; fix i.Src2
    match tryAlloc top false with
    | Some (assign, _) ->
        for i in insts do rewrite assign (Dictionary()) i
        { Code = insts; ScratchBytes = 0; Spills = 0; Fills = 0 }
    | None ->
        // spilling: header in rHdr, temporaries below it
        let rHdr = top
        let tBase = top - tempCount
        let limit = tBase - 1
        match tryAlloc limit true with
        | None -> fail "register allocation failed"
        | Some (assign, spilled) ->
            let slot = Array.create nv -1
            let mutable scratch = 0
            for v in 0 .. nv - 1 do
                if spilled.[v] then
                    slot.[v] <- scratch
                    scratch <- scratch + size.[v] * 32
            let mutable spills = 0
            let mutable fills = 0
            let hdrOp sub = Operand(File = File.Grf, Nr = rHdr, SubNr = sub, Type = Ty.UD, HStride = 1)
            let setOffset (owords: int) =
                let i = Inst(Op = Ops.MOV, ExecSize = 1, NoMask = true, Swsb = noSwsb, Dst = hdrOp 8, Src0 = immUD (uint32 owords))
                i.Src1 <- Operand(File = File.Bad)
                i
            let blockMsg (read: bool) (reg: int) (n: int) (offBytes: int) : Inst list =
                // oword block read (HDC0 mt 0) / write (mt 8), stateless BTI 253
                let mc = if n = 1 then 2u else 3u
                let desc =
                    if read then (1u <<< 25) ||| (uint32 n <<< 20) ||| (1u <<< 19) ||| (0u <<< 14) ||| (mc <<< 8) ||| 253u
                    else (1u <<< 25) ||| (1u <<< 19) ||| (8u <<< 14) ||| (mc <<< 8) ||| 253u
                let send =
                    Inst(Op = Ops.SEND, ExecSize = 8, NoMask = true, SendSfid = Sfid.Hdc0, Swsb = noSwsb,
                         DescImm = desc, ExDescImm = (if read then 0u else uint32 n <<< 6),
                         Dst = (if read then Operand(File = File.Grf, Nr = reg, Type = Ty.UD)
                                else Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD)),
                         Src0 = Operand(File = File.Grf, Nr = rHdr, Type = Ty.UD),
                         Src1 = (if read then Operand(File = File.Arf, Nr = Arf.Null, Type = Ty.UD)
                                 else Operand(File = File.Grf, Nr = reg, Type = Ty.UD)))
                [ setOffset (offBytes / 16); send ]
            let move (read: bool) (v: int) (t: int) =
                [ let mutable k = 0
                  while k < size.[v] do
                      let n = min 2 (size.[v] - k)
                      yield! blockMsg read (t + k) n (slot.[v] + 32 * k)
                      k <- k + n ]
            let before = Array.create insts.Length []
            let after = Array.create insts.Length []
            for p in 0 .. insts.Length - 1 do
                let i = insts.[p]
                let (rs, ws) = vrefs i
                let touched = (rs @ ws) |> List.distinct |> List.filter (fun v -> spilled.[v])
                if not touched.IsEmpty then
                    let temps = Dictionary<int, int>()
                    let mutable t = tBase
                    for v in touched do
                        temps.[v] <- t
                        t <- t + size.[v]
                    if t > rHdr then fail "spill temporaries exhausted"
                    // fill everything touched (also before partial writes),
                    // store what is written
                    before.[p] <- touched |> List.collect (fun v -> fills <- fills + 1; move true v temps.[v])
                    after.[p] <- ws |> List.distinct |> List.filter (fun v -> spilled.[v])
                                    |> List.collect (fun v -> spills <- spills + 1; move false v temps.[v])
                    rewrite assign temps i
                else rewrite assign (Dictionary()) i
            // scratch header: (W) mov(8) h 0; and(1) h.3 r0.3 0xf; and(1) h.5 r0.5 ~0x3ff
            let mk op es (d: Operand) (s0: Operand) (s1: Operand option) =
                let i = Inst(Op = op, ExecSize = es, NoMask = true, Swsb = noSwsb, Dst = d, Src0 = s0)
                i.Src1 <- (match s1 with Some o -> o | None -> Operand(File = File.Bad))
                i
            let header =
                [ mk Ops.MOV 8 (physDst rHdr Ty.UD) (immUD 0u) None
                  mk OP_AND 1 (hdrOp 12) (physScalar 0 12 Ty.UD) (Some (immUD 0xFu))
                  mk OP_AND 1 (hdrOp 20) (physScalar 0 20 Ty.UD) (Some (immUD 0xFFFFFC00u)) ]
            let code = rebuild insts (fun p -> (if p = 0 then header else []) @ before.[p]) (fun p -> after.[p])
            { Code = code; ScratchBytes = scratch; Spills = spills; Fills = fills }

// --- driver --------------------------------------------------------------------

let private compileAt (k: Kernel) (simd: int) (maxGrf: int) (dev: DevInfo) : Gen12Kernel =
    let (l, bindings, usesBarrier) = lower k simd dev
    let ra = allocate l maxGrf
    // pad so instruction prefetch past EOT reads defined code
    let padded = Array.append ra.Code (Array.init 4 (fun _ -> Inst(Op = Ops.NOP, ExecSize = 1)))
    let insts = Gen12Swsb.scheduleFor dev padded
    Gen12Encode.fillJumps insts
    let (lx, ly, lz) = match k.Stage with Compute s -> s | _ -> (1, 1, 1)
    { Code = Gen12Encode.encodeProgram insts
      Simd = simd
      LocalSize = (lx, ly, lz)
      CrossThreadRegs = 0
      PerThreadRegs = (if dev.Verx10 >= 125 then 0 else 1)
      Bindings = bindings |> Seq.sort |> List.ofSeq
      SharedBytes = k.SharedBytes
      ScratchBytes = ra.ScratchBytes
      UsesBarrier = usesBarrier
      Dev = dev
      Spills = ra.Spills
      Fills = ra.Fills }

/// Compile an IR compute kernel with options for a target device: gfx12
/// (Gfx12.0: TGL/ADL) or gfx125 (Gfx12.5: DG2).
let compileKernelFor (dev: DevInfo) (opts: Options) (k: Kernel) : Result<Gen12Kernel, string> =
    try
        match Validate.kernel k with
        | Error e -> fail ("ir validation: " + e)
        | Ok () -> ()
        let r =
            match opts.Simd with
            | 8 | 16 | 32 -> compileAt k opts.Simd opts.MaxGrf dev
            | 0 ->
                // widest SIMD that needs no spills, else SIMD8
                let tries = [ 32; 16 ] |> List.map (fun s -> lazy (compileAt k s opts.MaxGrf dev))
                match tries |> List.tryFind (fun t -> t.Value.Spills = 0) with
                | Some t -> t.Value
                | None -> compileAt k 8 opts.MaxGrf dev
            | s -> fail (sprintf "unsupported SIMD width %d" s)
        if dev.Verx10 >= 125 && r.Spills + r.Fills > 0 then
            fail "register spilling is not supported on Gfx12.5 yet (its scratch goes through the LSC scratch surface)"
        Ok r
    with
    | BackendError m -> Error m

/// Compile an IR compute kernel to Gfx12.0 with options.
let compileKernelWith (opts: Options) (k: Kernel) : Result<Gen12Kernel, string> =
    compileKernelFor gfx12 opts k

/// Compile an IR compute kernel to Gen12 (SIMD16).
let compileKernel (k: Kernel) : Result<Gen12Kernel, string> = compileKernelWith defaultOptions k

/// Kernel bytes as uint32 words (GpuTarget convention).
let lowerKernelWords (k: Kernel) : Result<uint32[], string> =
    match compileKernel k with
    | Error e -> Error e
    | Ok g ->
        Ok (Array.init (g.Code.Length / 4) (fun i -> BitConverter.ToUInt32(g.Code, 4 * i)))

// --- packaging -------------------------------------------------------------------

/// The GKP package for a compiled kernel (see Intel/Gen12Package.fs,
/// docs/gkp.md): binding kinds/types/access come from the IR.
let toPackage (k: Kernel) (g: Gen12Kernel) : Gen12Package.Package =
    let access = Dictionary<int, int>()
    let imageTy = Dictionary<int, Ir.Ty>()
    let mutable slmAccess = 0
    let mutable atomics = false
    let add (d: Dictionary<int, int>) b a = d.[b] <- (match d.TryGetValue b with | true, v -> v | _ -> 0) ||| a
    let rec scan (b: Block) =
        for i in b.Instrs do
            match i with
            | Instr.LoadBuffer (_, _, bi, _) -> add access bi 1
            | Instr.StoreBuffer (bi, _, _) -> add access bi 2
            | Instr.AtomicBuffer (_, _, _, bi, _, _) -> add access bi 4; atomics <- true
            | Instr.LoadShared _ -> slmAccess <- slmAccess ||| 1
            | Instr.StoreShared _ -> slmAccess <- slmAccess ||| 2
            | Instr.AtomicShared _ -> slmAccess <- slmAccess ||| 4; atomics <- true
            | Instr.LoadImage (_, t, bi, _) -> add access bi 1; imageTy.[bi] <- t
            | Instr.StoreImage (bi, _, _) -> add access bi 2
            | Instr.If (_, t, e) -> scan t; scan e
            | Instr.Loop body -> scan body
            | _ -> ()
    scan k.Body
    let elemOf (s: ScalarTy) =
        match s with
        | U32 -> Gen12Package.ElemType.U32
        | I32 | Bool -> Gen12Package.ElemType.I32
        | F32 -> Gen12Package.ElemType.F32
    // image value types: from loads; a store-only image takes its value's type
    let rec scanStores (b: Block) (types: Dictionary<ValueId, Ir.Ty>) =
        for i in b.Instrs do
            match i with
            | Instr.StoreImage (bi, _, v) when not (imageTy.ContainsKey bi) ->
                match types.TryGetValue v with
                | true, t -> imageTy.[bi] <- t
                | _ -> ()
            | Instr.If (_, t, e) -> scanStores t types; scanStores e types
            | Instr.Loop body -> scanStores body types
            | _ -> ()
    let types = Dictionary<ValueId, Ir.Ty>()
    let rec collect (b: Block) =
        for i in b.Instrs do
            match i with
            | Instr.Const (v, t, _) | Instr.Bin (v, t, _, _, _) | Instr.Un (v, t, _, _) | Instr.Extract (v, t, _, _)
            | Instr.Insert (v, t, _, _, _) | Instr.Compose (v, t, _) | Instr.Select (v, t, _, _, _)
            | Instr.LoadBuiltin (v, t, _) | Instr.LoadBuffer (v, t, _, _) | Instr.LoadShared (v, t, _)
            | Instr.AtomicBuffer (v, t, _, _, _, _) | Instr.AtomicShared (v, t, _, _, _) | Instr.LoadImage (v, t, _, _) ->
                types.[v] <- t
            | Instr.If (_, t, e) -> collect t; collect e
            | Instr.Loop body -> collect body
            | _ -> ()
    collect k.Body
    scanStores k.Body types
    let imageFormat (t: Ir.Ty) =
        // R32_*, R32G32_*, R32G32B32A32_* SURFACE_FORMATs
        let s = scalarOf t
        let byElem (f: int) (si: int) (u: int) = match s with F32 -> f | U32 -> u | _ -> si
        match widthOf t with
        | 1 -> byElem 0xD8 0xD6 0xD7
        | 2 -> byElem 0x85 0x86 0x87
        | _ -> byElem 0x00 0x01 0x02
    let bindings =
        [ for b in k.Buffers |> List.sortBy (fun b -> b.Binding) do
            if g.Bindings |> List.contains b.Binding then
                yield Gen12Package.mkBinding (b.Binding) (Gen12Package.BindingKind.Buffer) (b.Binding) (elemOf (scalarOf b.ElementTy)) (widthOf b.ElementTy) (0x1FF) ((match access.TryGetValue b.Binding with | true, a -> a | _ -> 0))
          for t in k.Textures |> List.sortBy (fun t -> t.Binding) do
            if g.Bindings |> List.contains t.Binding then
                let ty = match imageTy.TryGetValue t.Binding with | true, ty -> ty | _ -> Scalar U32
                yield Gen12Package.mkBinding (t.Binding) (Gen12Package.BindingKind.Image) (t.Binding) (elemOf (scalarOf ty)) (widthOf ty) (imageFormat ty) ((match access.TryGetValue t.Binding with | true, a -> a | _ -> 0))
          if g.SharedBytes > 0 && slmAccess <> 0 then
              yield Gen12Package.mkBinding 254 Gen12Package.BindingKind.Slm -1 Gen12Package.ElemType.None 0 0 slmAccess
          if g.ScratchBytes > 0 then
              yield Gen12Package.mkBinding 253 Gen12Package.BindingKind.Scratch -1 Gen12Package.ElemType.None 0 0 3 ]
    { Gen12Package.Package.Name = k.Name
      DeviceId = (if g.Dev.Verx10 >= 125 then 0x56A5 else 0x4680)
      GfxVersion = (if g.Dev.Verx10 >= 125 then 1250 else 1200)
      Simd = g.Simd
      GrfCount = 128
      LocalSize = g.LocalSize
      SlmBytes = g.SharedBytes
      ScratchBytes = g.ScratchBytes
      UsesBarrier = g.UsesBarrier
      UsesAtomics = atomics
      CrossThreadRegs = g.CrossThreadRegs
      PerThreadRegs = g.PerThreadRegs
      Isa = g.Code
      Bindings = bindings
      Curbe =
        if g.PerThreadRegs = 0 then []
        else [ { Gen12Package.CurbeEntry.PerThread = true; ByteOffset = 0; Kind = Gen12Package.CurbeKind.ThreadIndex; Bytes = 4 } ] }
