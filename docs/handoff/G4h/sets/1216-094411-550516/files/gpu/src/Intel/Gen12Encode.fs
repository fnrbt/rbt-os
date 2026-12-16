module Gpu.Intel.Gen12Encode

// Gen12 (Xe encoding) instruction encoder: the inverse of
// Gen12Decode.decodeInst, ported from Mesa's gen_encoder<Xe>
// (src/intel/compiler/gen/gen_encoding.cpp). Produces uncompacted 128-bit
// instructions; compaction is in compactInst.
//
// Validated by re-encoding every instruction of the Mesa corpus
// (tests/intel/corpus) bit-for-bit, and by `gentool asm` on our own output.

open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Decode

let private cvt (v: int) = if v = 0 then 0 else System.Numerics.BitOperations.Log2(uint32 v) + 1

let private encodeVStride (v: int) = if v = VStrideOneDim then 0xF else cvt v
let private encodeHStride (v: int) = cvt v
let private encodeWidth (v: int) = cvt v - 1
let private encodeVStride3 (v: int) = match v with 0 -> 0 | 1 -> 1 | 4 -> 2 | _ -> 3

let private encodeType (t: int) : uint64 =
    if t = Ty.Invalid then 0xFUL
    elif Ty.isVectorImm t then uint64 (t &&& ~~~0b10011)
    else uint64 (t &&& 0b1111)

let private encodeTypeShort (t: int) : uint64 =
    match t with
    | Ty.UB -> 0UL | Ty.UW -> 1UL | Ty.UD -> 2UL | Ty.UQ -> 3UL
    | Ty.B -> 4UL | Ty.W -> 5UL | Ty.D -> 6UL | Ty.Q -> 7UL
    | Ty.HF -> 1UL | Ty.F -> 2UL | Ty.DF -> 3UL | Ty.NF -> 7UL
    | _ -> 7UL

/// gen_swsb_encode for Gfx12.0 and Gfx12.5.  Gfx12.0 code never carries a
/// pipe (Pipe.None); Gfx12.5 RegDists name their in-order pipe.  Long is
/// 0x50, the value gen_swsb_decode reads for ver < 20 (Mesa 26.3.2's encoder
/// writes the Xe2 value 0x20 there, which a Gfx12.5 decoder reads back as
/// an SBID .dst; no Gfx12.5 Mesa code has an L@ wait: DG2 has no 64-bit ALU).
let encodeSwsb (s: Swsb) : int =
    if s.Mode = 0 then
        let pipe =
            match s.Pipe with
            | p when p = Pipe.Float -> 0x10 | p when p = Pipe.Int -> 0x18
            | p when p = Pipe.Long -> 0x50 | p when p = Pipe.All -> 0x8
            | _ -> 0
        pipe ||| s.RegDist
    elif s.RegDist <> 0 then 0x80 ||| (s.RegDist <<< 4) ||| s.Sbid
    else s.Sbid ||| (if s.Mode &&& SbidMode.Set <> 0 then 0x40 elif s.Mode &&& SbidMode.Dst <> 0 then 0x20 else 0x30)

/// Encode one instruction as (w0, w1).
let encodeInst (i: Inst) : uint64 * uint64 =
    let w = [| 0UL; 0UL |]
    let set hi lo (v: uint64) = setBits w hi lo v
    let setb hi (b: bool) = setBits w hi hi (if b then 1UL else 0UL)
    let op = i.Op
    let fmt = Ops.format op
    let hw = Ops.table.[op].HwXe
    set 6 0 (uint64 (max 0 hw))
    set 15 8 (uint64 (encodeSwsb i.Swsb))
    set 18 16 (uint64 (if i.ExecSize > 0 then cvt i.ExecSize - 1 else 0))
    set 22 22 (uint64 i.FlagSubNr)
    set 23 23 (uint64 i.FlagNr)
    set 27 24 (uint64 i.PredControl)
    setb 28 i.PredInv
    setb 30 i.DebugControl
    setb 31 i.NoMask
    setb 32 i.AtomicControl
    set 21 19 (uint64 (i.ChanOffset / 4))
    if hasSaturate fmt i then setb 34 i.Saturate
    if op = Ops.MATH then set 95 92 (uint64 i.MathFunc)
    elif op = Ops.SYNC then set 95 92 (uint64 i.SyncFunc)
    elif op = Ops.BFN then
        set 45 44 (match i.Cmod with Cond.Z -> 1UL | Cond.G -> 2UL | Cond.L -> 3UL | _ -> 0UL)
    elif hasCondModifier fmt i then set 95 92 (uint64 i.Cmod)
    let direct (b: int) (o: Operand) (skipSub: bool) =
        set b b (if o.File = File.Grf then 1UL else 0UL)
        if not skipSub then set (b + 5) (b + 1) (uint64 o.SubNr)
        set (b + 13) (b + 6) (uint64 o.Nr)
    let indirect (b: int) (o: Operand) =
        set (b + 13) (b + 10) (uint64 o.SubNr)
        set (b + 9) b (uint64 (o.AddrImm &&& 0x3FF))
    match fmt with
    | Format.OneSrc | Format.TwoSrc ->
        if Ops.hasDst op then
            setb 35 i.Dst.Indirect
            set 39 36 (encodeType i.Dst.Type)
            if i.Dst.Indirect then indirect 50 i.Dst else direct 50 i.Dst false
        set 49 48 (uint64 (encodeHStride i.Dst.HStride))
        setb 33 i.AccWrControl
        set 43 40 (encodeType i.Src0.Type)
        let mutable immSrc = -1
        if i.Src0.File = File.Imm then
            immSrc <- 0
            set 46 46 1UL
        else
            setb 80 i.Src0.Indirect
            setb 45 i.Src0.Negate
            setb 44 i.Src0.Abs
            if i.Src0.Indirect then indirect 66 i.Src0 else direct 66 i.Src0 false
            set 87 84 (uint64 (encodeVStride i.Src0.VStride))
            set 83 81 (uint64 (encodeWidth i.Src0.Width))
            set 65 64 (uint64 (encodeHStride i.Src0.HStride))
        if fmt = Format.TwoSrc then
            set 91 88 (encodeType i.Src1.Type)
            if i.Src1.File = File.Imm then
                immSrc <- 1
                set 47 47 1UL
            else
                setb 112 i.Src1.Indirect
                setb 121 i.Src1.Negate
                setb 120 i.Src1.Abs
                if i.Src1.Indirect then indirect 98 i.Src1 else direct 98 i.Src1 false
                set 119 116 (uint64 (encodeVStride i.Src1.VStride))
                set 115 113 (uint64 (encodeWidth i.Src1.Width))
                set 97 96 (uint64 (encodeHStride i.Src1.HStride))
        if immSrc >= 0 then
            let s = i.Src immSrc
            set 127 96 (s.Imm &&& 0xFFFFFFFFUL)
            if Ty.sizeBytes s.Type > 4 then set 95 64 (s.Imm >>> 32)
    | Format.ThreeSrc ->
        setb 33 i.AccWrControl
        setb 39 (Ty.isFloat i.Dst.Type)
        set 38 36 (encodeTypeShort i.Dst.Type)
        set 42 40 (encodeTypeShort i.Src0.Type)
        set 90 88 (encodeTypeShort i.Src1.Type)
        set 82 80 (encodeTypeShort i.Src2.Type)
        direct 50 i.Dst false
        set 48 48 (if i.Dst.HStride = 1 then 0UL else 1UL)
        if i.Src0.File = File.Imm then
            set 46 46 1UL
            set 79 64 (i.Src0.Imm &&& 0xFFFFUL)
        else
            direct 66 i.Src0 false
            let v = encodeVStride3 i.Src0.VStride
            set 43 43 (uint64 (v >>> 1)); set 35 35 (uint64 (v &&& 1))
            set 65 64 (uint64 (encodeHStride i.Src0.HStride))
        direct 98 i.Src1 false
        let v1 = encodeVStride3 i.Src1.VStride
        set 91 91 (uint64 (v1 >>> 1)); set 83 83 (uint64 (v1 &&& 1))
        set 97 96 (uint64 (encodeHStride i.Src1.HStride))
        if i.Src2.File = File.Imm then
            set 47 47 1UL
            set 127 112 (i.Src2.Imm &&& 0xFFFFUL)
        else
            direct 114 i.Src2 false
            set 113 112 (uint64 (encodeHStride i.Src2.HStride))
        if op <> Ops.BFN then
            setb 45 i.Src0.Negate; setb 87 i.Src1.Negate; setb 85 i.Src2.Negate
            setb 44 i.Src0.Abs; setb 86 i.Src1.Abs; setb 84 i.Src2.Abs
        else
            set 95 92 (uint64 (i.BfnCtrl >>> 4)); set 87 84 (uint64 (i.BfnCtrl &&& 0xF))
    | Format.Send ->
        setb 34 i.Eot
        set 95 92 (uint64 i.SendSfid)
        setb 33 i.FusionControl
        direct 50 i.Dst true
        direct 66 i.Src0 true
        direct 98 i.Src1 true
        setb 48 i.DescIsReg
        setb 49 i.ExDescIsReg
        if not i.DescIsReg then
            let d = uint64 i.DescImm
            set 123 122 ((d >>> 30) &&& 3UL)
            set 71 67 ((d >>> 25) &&& 0x1FUL)
            set 55 51 ((d >>> 20) &&& 0x1FUL)
            set 121 113 ((d >>> 11) &&& 0x1FFUL)
            set 91 81 (d &&& 0x7FFUL)
        if not i.ExDescIsReg then
            let e = uint64 i.ExDescImm
            set 127 124 ((e >>> 28) &&& 0xFUL)
            set 97 96 ((e >>> 26) &&& 3UL)
            set 65 64 ((e >>> 24) &&& 3UL)
            set 47 35 ((e >>> 11) &&& 0x1FFFUL)
            set 103 99 ((e >>> 6) &&& 0x1FUL)
        else
            set 42 40 (uint64 (i.ExDescSubNr >>> 2))
        // Gfx12.5 ExBSO / explicit src1 length (never set for Gfx12.0)
        if i.ExBso then
            setb 39 true
            if i.ExDescIsReg then set 103 99 (uint64 i.Src1Len)
    | Format.Branch1 | Format.Branch2 ->
        setb 33 i.BranchControl
        if i.Src0.File <> File.Imm then
            set 43 40 (encodeType i.Src0.Type)
            direct 66 i.Src0 false
        else
            set 46 46 1UL
            set 127 96 (i.Src0.Imm &&& 0xFFFFFFFFUL)
            if Ty.sizeBytes i.Src0.Type > 4 then set 95 64 (i.Src0.Imm >>> 32)
            if fmt = Format.Branch2 then
                set 47 47 1UL
                set 95 64 (i.Src1.Imm &&& 0xFFFFFFFFUL)
    | _ -> ()
    (w.[0], w.[1])

/// Encode a program as uncompacted 16-byte instructions.
let encodeProgram (insts: Inst seq) : byte[] =
    let out = System.Collections.Generic.List<byte>()
    for i in insts do
        let (a, b) = encodeInst i
        out.AddRange(System.BitConverter.GetBytes a)
        out.AddRange(System.BitConverter.GetBytes b)
    out.ToArray()

/// Fill in missing JIP/UIP immediates of structured control flow, a port of
/// Mesa's gen_fill_jip_uip (gen_control_flow.cpp). A branch operand still in
/// File.Bad is inferred; WHILE must already carry its JIP (the loop start)
/// since there is no DO instruction. HALT is not handled.
let fillJumps (insts: Inst[]) =
    let isBad (o: Operand) = o.File = File.Bad
    // (idx, loopEnd) where loopEnd >= 0 marks a loop-header entry.
    let infos = System.Collections.Generic.List<int * int>()
    for idx in 0 .. insts.Length - 1 do
        let op = insts.[idx].Op
        if op = Ops.WHILE then
            let j = idx + int (int32 (uint32 insts.[idx].Src0.Imm)) / 16
            if j > idx then failwith "WHILE must jump backwards"
            infos.Add((idx, -1))
            infos.Add((j, idx))
        elif op = Ops.IF || op = Ops.ELSE || op = Ops.BREAK || op = Ops.CONT || op = Ops.ENDIF then
            infos.Add((idx, -1))
    let sorted =
        infos |> Seq.sortWith (fun (ia, la) (ib, lb) -> if ia <> ib then compare ia ib else compare lb la) |> Array.ofSeq
    let n = sorted.Length
    let uip = Array.create n 0
    let jip = Array.create n 0
    let isHeader k = snd sorted.[k] >= 0
    let opAt k = insts.[fst sorted.[k]].Op
    let ifStack = System.Collections.Generic.Stack<int * int>()
    let loopStack = System.Collections.Generic.Stack<int>()
    let mutable k = 0
    while k < n do
        while k < n && isHeader k do
            loopStack.Push k
            k <- k + 1
        if k < n then
            let idx = fst sorted.[k]
            let op = opAt k
            if op = Ops.IF then ifStack.Push((k, -1))
            elif op = Ops.ELSE then
                let (f, _) = ifStack.Pop()
                ifStack.Push((f, k))
            elif op = Ops.ENDIF then
                let (f, e) = ifStack.Pop()
                uip.[f] <- idx
                if e < 0 then jip.[f] <- idx
                else
                    jip.[f] <- fst sorted.[e] + 1
                    uip.[e] <- idx
                    jip.[e] <- idx
            elif op = Ops.BREAK || op = Ops.CONT then
                uip.[k] <- snd sorted.[loopStack.Peek()]
            elif op = Ops.WHILE then
                loopStack.Pop() |> ignore
            k <- k + 1
    let scopes = System.Collections.Generic.Stack<int>()
    scopes.Push -1
    for k in n - 1 .. -1 .. 0 do
        let idx = fst sorted.[k]
        let op = opAt k
        if isHeader k || op = Ops.IF then scopes.Pop() |> ignore
        elif op = Ops.ELSE then
            scopes.Pop() |> ignore
            scopes.Push idx
        elif op = Ops.ENDIF then
            let e = scopes.Peek()
            jip.[k] <- (if e <> -1 then e else idx + 1)
            scopes.Push idx
        elif op = Ops.WHILE then scopes.Push idx
        elif op = Ops.BREAK || op = Ops.CONT then jip.[k] <- scopes.Peek()
    let immD (v: int) = Operand(File = File.Imm, Type = Ty.D, Imm = uint64 (uint32 v))
    for k in 0 .. n - 1 do
        if not (isHeader k) then
            let idx = fst sorted.[k]
            let i = insts.[idx]
            let op = i.Op
            if op = Ops.IF || op = Ops.ELSE || op = Ops.BREAK || op = Ops.CONT then
                if isBad i.Src1 then i.Src1 <- immD (16 * (uip.[k] - idx))
            if op = Ops.IF || op = Ops.ELSE || op = Ops.BREAK || op = Ops.CONT || op = Ops.WHILE || op = Ops.ENDIF then
                if isBad i.Src0 then i.Src0 <- immD (16 * (jip.[k] - idx))
