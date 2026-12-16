module Gpu.Intel.Gen12Decode

// Gen12 (Xe encoding) binary -> Inst decoder, including un-compaction of
// 64-bit compacted instructions and JIP/UIP re-basing. A line-by-line port
// of Mesa 26.3 gen_encoding.cpp (gen_decoder<gen_encoding_xe>) and
// gen_compact.cpp (gen_uncompacter<gen_encoding_xe>, gfx12 tables).

open Gpu.Intel.Gen12Types

// --- opcode helpers ----------------------------------------------------------

module Ops =
    let table = Gen12Tables.opcodes
    let count = table.Length
    let private byName =
        let d = System.Collections.Generic.Dictionary<string, int>()
        table |> Array.iteri (fun i o -> d.[o.Name] <- i)
        d
    let idx (name: string) : int = byName.[name]
    let tryIdx (name: string) : int =
        match byName.TryGetValue name with
        | true, v -> v
        | _ -> -1
    /// hw opcode (0..127) -> op index (0 = illegal).
    let hwToOp : int[] =
        let a = Array.zeroCreate 128
        table |> Array.iteri (fun i o -> if o.HwXe >= 0 && i <> 0 then a.[o.HwXe] <- i)
        a
    let format (op: int) = table.[op].Format
    let name (op: int) = table.[op].Name
    let hasJip (op: int) = table.[op].Props &&& 1 <> 0
    let hasUip (op: int) = table.[op].Props &&& 2 <> 0
    let hasBranchCtrl (op: int) = table.[op].Props &&& 4 <> 0
    let hasDst (op: int) = table.[op].Props &&& 8 = 0
    let numSrcs (op: int) = table.[op].NumSrcs
    let isSend (op: int) = table.[op].Format = Format.Send
    let isBranch (op: int) =
        let f = table.[op].Format
        f = Format.Branch1 || f = Format.Branch2

    let ILLEGAL = idx "illegal"
    let MOV = idx "mov"
    let SYNC = idx "sync"
    let WAIT = idx "wait"
    let MATH = idx "math"
    let BFN = idx "bfn"
    let DPAS = idx "dpas"
    let SEND = idx "send"
    let SENDC = idx "sendc"
    let NOP = idx "nop"
    let IF = idx "if"
    let ELSE = idx "else"
    let ENDIF = idx "endif"
    let WHILE = idx "while"
    let BREAK = idx "break"
    let CONT = idx "continue"
    let HALT = idx "halt"
    let JMPI = idx "jmpi"
    let GOTO = idx "goto"
    let JOIN = idx "join"
    let CALL = idx "call"
    let CALLA = idx "calla"
    let RET = idx "ret"
    let BRC = idx "brc"
    let BRD = idx "brd"

/// gen_inst_is_split_send (Gfx12: send/sendc are split sends).
let isSplitSend (i: Inst) = i.Op = Ops.SEND || i.Op = Ops.SENDC

/// gen_inst_num_sources
let numSources (i: Inst) =
    if Ops.isSend i.Op then (if isSplitSend i then 2 else 1)
    else Ops.numSrcs i.Op

let hasSaturate (fmt: Format) (i: Inst) =
    fmt = Format.OneSrc || fmt = Format.TwoSrc
    || (fmt = Format.ThreeSrc && i.Op <> Ops.BFN) || fmt = Format.Dpas

let hasCondModifier (fmt: Format) (i: Inst) =
    match fmt with
    | Format.OneSrc ->
        if i.Op = Ops.SYNC then false
        elif i.Src0.File = File.Imm && Ty.sizeBytes i.Src0.Type >= 8 then false
        else true
    | Format.TwoSrc -> i.Op <> Ops.MATH
    | Format.ThreeSrc | Format.Dpas -> true
    | _ -> false

// --- bit access --------------------------------------------------------------

let inline private mask (n: int) : uint64 = if n >= 64 then ~~~0UL else (1UL <<< n) - 1UL

/// get bits [hi:lo] of a 128-bit (w0,w1) value; field may not straddle words.
let inline getBits (w0: uint64) (w1: uint64) (hi: int) (lo: int) : uint64 =
    let w = if hi >= 64 then w1 else w0
    (w >>> (lo % 64)) &&& mask (hi - lo + 1)

let inline setBits (w: uint64[]) (hi: int) (lo: int) (v: uint64) =
    let word = hi / 64
    let l = lo % 64
    let m = mask (hi - lo + 1) <<< l
    w.[word] <- (w.[word] &&& ~~~m) ||| ((v <<< l) &&& m)

/// Multi-range field: ranges listed most-significant first (Mesa order).
let getRanges (w0: uint64) (w1: uint64) (ranges: (int * int)[]) : uint64 =
    let mutable out = 0UL
    for (hi, lo) in ranges do
        out <- (out <<< (hi - lo + 1)) ||| getBits w0 w1 hi lo
    out

let setRanges (w: uint64[]) (ranges: (int * int)[]) (value: uint64) =
    let mutable v = value
    for k in ranges.Length - 1 .. -1 .. 0 do
        let (hi, lo) = ranges.[k]
        let n = hi - lo + 1
        setBits w hi lo (v &&& mask n)
        v <- v >>> n

// --- Xe field layout (xe.json) -----------------------------------------------

module F =
    let UNCOMP_CONTROL = [| (95,92); (34,34); (33,33); (32,32); (31,31); (28,28); (27,24); (23,22); (21,19); (18,16) |]
    let UNCOMP_DATATYPE = [| (98,98); (91,88); (66,66); (50,50); (49,48); (47,47); (46,46); (43,40); (39,36); (35,35) |]
    let UNCOMP_SUBREG = [| (103,99); (71,67); (55,51) |]
    let UNCOMP_SRC0 = [| (87,87); (86,84); (83,81); (80,80); (65,64); (45,44) |]
    let UNCOMP_SRC1 = [| (121,120); (119,116); (115,113); (112,112); (97,96) |]
    let UNCOMP_3SRC_CONTROL =
        [| (95,92); (90,88); (82,80); (50,50); (48,48); (42,40); (39,39); (38,36); (34,34)
           (33,33); (32,32); (31,31); (28,28); (27,24); (23,23); (22,22); (21,19); (18,16) |]
    let UNCOMP_3SRC_CONTROL_125 =
        [| (95,92); (90,88); (82,80); (50,50); (49,48); (42,40); (39,39); (38,36); (34,34)
           (33,33); (32,32); (31,31); (28,28); (27,24); (23,23); (22,22); (21,19); (18,16) |]
    let UNCOMP_3SRC_SOURCE =
        [| (114,114); (113,112); (98,98); (97,96); (91,91); (87,86); (85,84); (83,83)
           (66,66); (65,64); (47,47); (46,46); (45,44); (43,43); (35,35) |]
    let UNCOMP_3SRC_SUBREG = [| (119,115); (103,99); (71,67); (55,51) |]

// --- types / regions ---------------------------------------------------------

/// xe_decode_type
let decodeType (dev: DevInfo) (file: int) (hw: int) : int =
    if hw >= 16 then Ty.Invalid else
    let t =
        match hw with
        | 0 -> Ty.UB | 1 -> Ty.UW | 2 -> Ty.UD | 3 -> Ty.UQ
        | 4 -> Ty.B | 5 -> Ty.W | 6 -> Ty.D | 7 -> Ty.Q
        | 8 -> Ty.BF8 | 9 -> Ty.HF | 10 -> Ty.F | 11 -> Ty.DF
        | 12 -> Ty.HF8 | 13 -> Ty.BF | _ -> Ty.Invalid
    let t =
        if file = File.Imm then
            match t with
            | Ty.UB -> Ty.UV
            | Ty.B -> Ty.V
            | Ty.BF8 | Ty.HF8 -> Ty.VF
            | _ -> t
        else t
    // Gfx12.0 has no FP8 or bfloat16.
    if t = Ty.HF8 || t = Ty.BF8 || t = Ty.BF then Ty.Invalid else t

let decodeTypeShort (hw: int) (isFloat: bool) : int =
    if isFloat then
        match hw with
        | 1 -> Ty.HF | 2 -> Ty.F | 3 -> Ty.DF
        // 0b111: NF (accumulator native float). Mesa's current decoder
        // calls it invalid, but Gfx12 hardware runs it: IGT's
        // gen12_render_copy.asm (acc0:nf plane interpolation) ships for TGL.
        | 7 -> Ty.NF
        | _ -> Ty.Invalid       // BF8/HF8/BF unsupported on Gfx12.0
    else
        match hw with
        | 0 -> Ty.UB | 1 -> Ty.UW | 2 -> Ty.UD | 3 -> Ty.UQ
        | 4 -> Ty.B | 5 -> Ty.W | 6 -> Ty.D | _ -> Ty.Q

let decodeVStride (v: int) = if v = 0xF then VStrideOneDim elif v <> 0 then 1 <<< (v - 1) else 0
let decodeHStride (v: int) = if v <> 0 then 1 <<< (v - 1) else 0
let decodeWidth (v: int) = 1 <<< v
let decodeVStride3 (v: int) = match v with 0 -> 0 | 1 -> 1 | 2 -> 4 | _ -> 8
let impliedWidth3 (v: int) (h: int) = if v = 0 then 1 elif h = 0 then v else v / h

// --- SWSB --------------------------------------------------------------------

let isUnordered (op: int) = op = Ops.SEND || op = Ops.SENDC || op = Ops.MATH || op = Ops.DPAS

// --- Gfx12.5 in-order pipes ------------------------------------------------
//
// Gfx12.5 has asynchronous in-order ALU pipes (float, int, long); each
// counts its own instructions and a RegDist names the pipe it waits on.
// The assignment follows Mesa's inferred_exec_pipe / inferred_sync_pipe
// (brw_lower_scoreboard.cpp) evaluated on the machine instruction.

/// Type an operand contributes to the execution type (get_exec_type(type)).
let private execTypeOf (t: int) =
    if t = Ty.B then Ty.W elif t = Ty.UB then Ty.UW
    elif t = Ty.V then Ty.W elif t = Ty.UV then Ty.UW
    elif t = Ty.VF then Ty.F else t

let private realSources (i: Inst) =
    [ for k in 0 .. numSources i - 1 do
        let o = i.Src k
        if not (o.File = File.Arf && o.Nr = Arf.Null) then yield o ]

/// get_exec_type on a machine instruction.
let execType (i: Inst) : int =
    let mutable e = -1
    for o in realSources i do
        let t = execTypeOf o.Type
        if e < 0 || Ty.sizeBytes t > Ty.sizeBytes e then e <- t
        elif Ty.sizeBytes t = Ty.sizeBytes e && Ty.isFloatOrBFloat t then e <- t
    let e = if e < 0 then i.Dst.Type else e
    if Ty.sizeBytes e = 2 && i.Dst.Type <> e then
        if e = Ty.HF then Ty.F elif i.Dst.Type = Ty.HF then Ty.D else e
    else e

let private opMul = Ops.idx "mul"
let private opMad = Ops.idx "mad"

/// Pipe an in-order instruction executes on (Gfx12.5): Pipe.Float / Int /
/// Long, or Pipe.None for out-of-order instructions (send, math, dpas) and
/// SYNC, which are not counted. Branches count on the integer pipe (Mesa's
/// IR gives them an untyped, i.e. integer, destination).
let execPipe125 (i: Inst) : int =
    let op = i.Op
    if isUnordered op || op = Ops.SYNC then Pipe.None
    elif Ops.isBranch op then Pipe.Int
    else
        let t = execType i
        let sz (k: int) = Ty.sizeBytes (i.Src k).Type
        let dwordMul =
            Ty.isInt t
            && ((op = opMul && min (sz 0) (sz 1) >= 4)
                || (op = opMad && min (sz 1) (sz 2) >= 4))
        if Ty.sizeBytes i.Dst.Type >= 8 || Ty.sizeBytes t >= 8 || dwordMul then Pipe.Long
        elif Ty.isFloatOrBFloat i.Dst.Type then Pipe.Float
        else Pipe.Int

/// Pipe a RegDist without an explicit pipe synchronises with (Gfx12.5):
/// long if any source is 64-bit, else int if any source is an integer, else
/// float. Pipe.None for sends (no defined pipe).
let syncPipe125 (i: Inst) : int =
    if Ops.isSend i.Op then Pipe.None
    elif i.Op = Ops.SYNC then Pipe.Int
    else
        let srcs = realSources i
        if srcs |> List.exists (fun o -> Ty.sizeBytes o.Type >= 8) then Pipe.Long
        elif srcs |> List.exists (fun o -> Ty.isInt o.Type || Ty.isVectorImm o.Type && o.Type <> Ty.VF) then Pipe.Int
        else Pipe.Float

/// gen_swsb_decode for Gfx12 (ver < 20).
let decodeSwsb (unordered: bool) (x: int) : Swsb =
    if x &&& 0x80 <> 0 then
        { RegDist = (x &&& 0x70) >>> 4; Pipe = Pipe.None; Sbid = x &&& 0xf
          Mode = (if unordered then SbidMode.Set else SbidMode.Dst) }
    elif x &&& 0x70 = 0x20 then { RegDist = 0; Pipe = Pipe.None; Sbid = x &&& 0xf; Mode = SbidMode.Dst }
    elif x &&& 0x70 = 0x30 then { RegDist = 0; Pipe = Pipe.None; Sbid = x &&& 0xf; Mode = SbidMode.Src }
    elif x &&& 0x70 = 0x40 then { RegDist = 0; Pipe = Pipe.None; Sbid = x &&& 0xf; Mode = SbidMode.Set }
    else
        let p =
            match x &&& 0x78 with
            | 0x10 -> Pipe.Float | 0x18 -> Pipe.Int | 0x50 -> Pipe.Long | 0x8 -> Pipe.All
            | _ -> Pipe.None
        { RegDist = x &&& 7; Pipe = p; Sbid = 0; Mode = 0 }

// --- uncompaction --------------------------------------------------------------

let inline private cget (c: uint64) (hi: int) (lo: int) = (c >>> lo) &&& mask (hi - lo + 1)

let private uncompactImm (t: int) (imm: uint32) : uint32 =
    match t with
    | Ty.F -> imm <<< 20
    | Ty.HF -> (imm <<< 20) ||| (imm <<< 4)
    | Ty.UD | Ty.VF | Ty.UV | Ty.V -> imm
    | Ty.UW -> (imm <<< 16) ||| imm
    | Ty.D -> uint32 ((int32 (imm <<< 20)) >>> 20)
    | Ty.W ->
        let hi = uint32 ((int32 (imm <<< 20)) >>> 4)
        let lo = uint32 (uint16 ((int16 (uint16 (imm <<< 4))) >>> 4))
        hi ||| lo
    | _ -> 0u

/// Uncompact one Xe compacted instruction into (w0, w1).
let uncompactInst (dev: DevInfo) (c: uint64) : uint64 * uint64 =
    let w = [| 0UL; 0UL |]
    let opcode = int (cget c 6 0)
    let op = Ops.hwToOp.[opcode]
    let fmt = Ops.format op
    if fmt = Format.ThreeSrc || fmt = Format.Dpas then
        setBits w 6 0 (uint64 opcode)
        if dev.Verx10 = 125 then
            setRanges w F.UNCOMP_3SRC_CONTROL_125 Gen12Tables.xehpControl3.[int (cget c 28 24)]
            setRanges w F.UNCOMP_3SRC_SOURCE Gen12Tables.xehpSource3.[int (cget c 34 30)]
        else
            setRanges w F.UNCOMP_3SRC_CONTROL Gen12Tables.control3.[int (cget c 28 24)]
            setRanges w F.UNCOMP_3SRC_SOURCE Gen12Tables.source3.[int (cget c 34 30)]
        setRanges w F.UNCOMP_3SRC_SUBREG Gen12Tables.subreg3.[int (cget c 39 35)]
        setBits w 30 30 (cget c 7 7)
        setBits w 15 8 (cget c 15 8)
        setBits w 63 56 (cget c 23 16)
        setBits w 79 72 (cget c 47 40)
        setBits w 111 104 (cget c 63 56)
        setBits w 127 120 (cget c 55 48)
        setBits w 29 29 0UL
    else
        setBits w 6 0 (uint64 opcode)
        setBits w 30 30 (cget c 7 7)
        setRanges w F.UNCOMP_CONTROL Gen12Tables.control.[int (cget c 28 24)]
        setRanges w F.UNCOMP_DATATYPE Gen12Tables.datatype.[int (cget c 34 30)]
        setRanges w F.UNCOMP_SUBREG Gen12Tables.subreg.[int (cget c 39 35)]
        let t0 = if dev.Verx10 = 125 then Gen12Tables.xehpSrc0 else Gen12Tables.src0
        setRanges w F.UNCOMP_SRC0 t0.[int (cget c 51 48)]
        let immType =
            if getBits w.[0] w.[1] 46 46 <> 0UL then decodeType dev File.Imm (int (getBits w.[0] w.[1] 43 40))
            elif getBits w.[0] w.[1] 47 47 <> 0UL then decodeType dev File.Imm (int (getBits w.[0] w.[1] 91 88))
            else -1
        if immType >= 0 && immType <> Ty.Invalid then
            setBits w 127 96 (uint64 (uncompactImm immType (uint32 (cget c 63 52))))
        else
            let t1 = if dev.Verx10 = 125 then Gen12Tables.xehpSrc1 else Gen12Tables.src1
            setRanges w F.UNCOMP_SRC1 t1.[int (cget c 55 52)]
            setBits w 111 104 (cget c 63 56)
        setBits w 15 8 (cget c 15 8)
        setBits w 63 56 (cget c 23 16)
        setBits w 79 72 (cget c 47 40)
        setBits w 29 29 0UL
    (w.[0], w.[1])

let inline isCompact (w0: uint64) = (w0 >>> 29) &&& 1UL <> 0UL

/// Layout of one encoded instruction in a program.
[<Struct>]
type Layout = { Offset: int; Compacted: bool }

/// gen_scan_raw_layout
let scanLayout (bytes: byte[]) (start: int) (len: int) : Layout[] =
    let res = System.Collections.Generic.List<Layout>()
    let mutable off = 0
    let mutable fin = false
    while not fin && off + 8 <= len do
        let w0 = System.BitConverter.ToUInt64(bytes, start + off)
        let c = isCompact w0
        let n = if c then 8 else 16
        if off + n > len then fin <- true
        else
            res.Add { Offset = off; Compacted = c }
            off <- off + n
    res.ToArray()

/// Uncompact a whole program, re-basing JIP/UIP to the uncompacted layout
/// (each instruction becomes 16 bytes). Returns (w0, w1) pairs.
let uncompactProgram (dev: DevInfo) (bytes: byte[]) (start: int) (len: int) (programSubset: bool)
        : (uint64 * uint64)[] * Layout[] =
    let layouts = scanLayout bytes start len
    // c_to_uc_offset: per 8-byte slot, the uncompacted offset (or -1).
    let slots = System.Collections.Generic.List<int>()
    let mutable uo = 0
    for l in layouts do
        slots.Add uo
        if not l.Compacted then slots.Add -1
        uo <- uo + 16
    slots.Add uo
    let res = Array.zeroCreate layouts.Length
    for i in 0 .. layouts.Length - 1 do
        let l = layouts.[i]
        let w0 = System.BitConverter.ToUInt64(bytes, start + l.Offset)
        let (a, b) =
            if l.Compacted then uncompactInst dev w0
            else (w0, System.BitConverter.ToUInt64(bytes, start + l.Offset + 8))
        let mutable a = a
        let mutable b = b
        let op = Ops.hwToOp.[int (a &&& 0x7FUL)]
        if not programSubset && Ops.isBranch op then
            let oldOff = l.Offset
            let newOff = 16 * i
            let adjust (delta: int32) : int32 =
                let oldIp = oldOff + delta
                if oldIp < 0 || oldIp / 8 >= slots.Count || oldIp % 8 <> 0 then delta
                else
                    let n = slots.[oldIp / 8]
                    if n < 0 then delta else n - newOff
            if Ops.hasJip op then
                let j = int32 (uint32 (b >>> 32))
                let nj = adjust j
                if nj <> j then b <- (b &&& 0xFFFFFFFFUL) ||| (uint64 (uint32 nj) <<< 32)
            if Ops.hasUip op then
                let uu = int32 (uint32 (getBits a b 95 64))
                let nu = adjust uu
                if nu <> uu then
                    let w = [| a; b |]
                    setBits w 95 64 (uint64 (uint32 nu))
                    a <- w.[0]; b <- w.[1]
        res.[i] <- (a, b)
    (res, layouts)

// --- decode ----------------------------------------------------------------------

let private decodeDirect (w0: uint64) (w1: uint64) (base_: int) (o: Operand) (skipSubnr: bool) =
    o.File <- (if getBits w0 w1 base_ base_ <> 0UL then File.Grf else File.Arf)
    o.Nr <- int (getBits w0 w1 (base_ + 13) (base_ + 6))
    if not skipSubnr then o.SubNr <- int (getBits w0 w1 (base_ + 5) (base_ + 1))

let private decodeIndirect (w0: uint64) (w1: uint64) (base_: int) (o: Operand) =
    let bits = int (getBits w0 w1 (base_ + 9) base_)
    o.AddrImm <- (bits <<< 22) >>> 22
    o.SubNr <- int (getBits w0 w1 (base_ + 13) (base_ + 10))

/// Decode one uncompacted instruction. Returns error messages (Mesa's decoder
/// errors) in `errors`.
let decodeInst (dev: DevInfo) (w0: uint64) (w1: uint64) (errors: System.Collections.Generic.List<string>) : Inst =
    let g hi lo = getBits w0 w1 hi lo
    let gi hi lo = int (g hi lo)
    let gb hi lo = g hi lo <> 0UL
    let i = Inst()
    i.Raw0 <- w0; i.Raw1 <- w1
    let op = Ops.hwToOp.[gi 6 0]
    i.Op <- op
    let fmt = Ops.format op
    i.Swsb <- decodeSwsb (isUnordered op) (gi 15 8)
    let es = gi 18 16
    if es > 5 then errors.Add "invalid execution size"
    else
        i.ExecSize <- 1 <<< es
        i.ChanOffset <- gi 21 19 * 4
        i.FlagSubNr <- gi 22 22
        i.FlagNr <- gi 23 23
        i.PredControl <- gi 27 24
        i.PredInv <- gb 28 28
        i.DebugControl <- gb 30 30
        i.NoMask <- gb 31 31
        i.AtomicControl <- gb 32 32
        if hasSaturate fmt i then i.Saturate <- gb 34 34
        match fmt with
        | Format.OneSrc | Format.TwoSrc ->
            i.Dst.HStride <- decodeHStride (gi 49 48)
            if Ops.hasDst op then
                i.Dst.Indirect <- gb 35 35
                if i.Dst.Indirect then
                    i.Dst.File <- File.Grf
                    decodeIndirect w0 w1 50 i.Dst
                else decodeDirect w0 w1 50 i.Dst false
            i.AccWrControl <- gb 33 33
            let mutable immSrc = -1
            if gb 46 46 then
                immSrc <- 0
                i.Src0.File <- File.Imm
            else
                i.Src0.Indirect <- gb 80 80
                i.Src0.Negate <- gb 45 45
                i.Src0.Abs <- gb 44 44
                if i.Src0.Indirect then
                    decodeIndirect w0 w1 66 i.Src0
                    i.Src0.File <- File.Grf
                else decodeDirect w0 w1 66 i.Src0 false
                i.Src0.VStride <- decodeVStride (gi 87 84)
                i.Src0.Width <- decodeWidth (gi 83 81)
                i.Src0.HStride <- decodeHStride (gi 65 64)
            i.Dst.Type <- decodeType dev i.Dst.File (gi 39 36)
            i.Src0.Type <- decodeType dev i.Src0.File (gi 43 40)
            if fmt = Format.TwoSrc then
                if gb 47 47 then
                    immSrc <- 1
                    i.Src1.File <- File.Imm
                i.Src1.Type <- decodeType dev i.Src1.File (gi 91 88)
                if i.Src1.File <> File.Imm then
                    i.Src1.Indirect <- gb 112 112
                    i.Src1.Negate <- gb 121 121
                    i.Src1.Abs <- gb 120 120
                    if i.Src1.Indirect then decodeIndirect w0 w1 98 i.Src1
                    else decodeDirect w0 w1 98 i.Src1 false
                    i.Src1.VStride <- decodeVStride (gi 119 116)
                    i.Src1.Width <- decodeWidth (gi 115 113)
                    i.Src1.HStride <- decodeHStride (gi 97 96)
            else
                i.Src1.File <- File.Bad
            if immSrc >= 0 then
                let s = i.Src immSrc
                let mutable v = g 127 96
                if Ty.sizeBytes s.Type > 4 then v <- v ||| (g 95 64 <<< 32)
                s.Imm <- v
        | Format.ThreeSrc ->
            i.AccWrControl <- gb 33 33
            let isF = gb 39 39
            i.Dst.Type <- decodeTypeShort (gi 38 36) isF
            i.Src0.Type <- decodeTypeShort (gi 42 40) isF
            i.Src1.Type <- decodeTypeShort (gi 90 88) isF
            i.Src2.Type <- decodeTypeShort (gi 82 80) isF
            decodeDirect w0 w1 50 i.Dst false
            i.Dst.HStride <- gi 48 48 + 1
            if gb 46 46 then
                i.Src0.File <- File.Imm
                i.Src0.Imm <- g 79 64
            else
                decodeDirect w0 w1 66 i.Src0 false
                i.Src0.VStride <- decodeVStride3 ((gi 43 43 <<< 1) ||| gi 35 35)
                i.Src0.HStride <- decodeHStride (gi 65 64)
                i.Src0.Width <- impliedWidth3 i.Src0.VStride i.Src0.HStride
            decodeDirect w0 w1 98 i.Src1 false
            i.Src1.VStride <- decodeVStride3 ((gi 91 91 <<< 1) ||| gi 83 83)
            i.Src1.HStride <- decodeHStride (gi 97 96)
            i.Src1.Width <- impliedWidth3 i.Src1.VStride i.Src1.HStride
            if gb 47 47 then
                i.Src2.File <- File.Imm
                i.Src2.Imm <- g 127 112
            else
                decodeDirect w0 w1 114 i.Src2 false
                i.Src2.HStride <- decodeHStride (gi 113 112)
                i.Src2.Width <- impliedWidth3 i.Src2.VStride i.Src2.HStride
            if op <> Ops.BFN then
                i.Src0.Negate <- gb 45 45
                i.Src1.Negate <- gb 87 87
                i.Src2.Negate <- gb 85 85
                i.Src0.Abs <- gb 44 44
                i.Src1.Abs <- gb 86 86
                i.Src2.Abs <- gb 84 84
            else
                i.BfnCtrl <- (gi 95 92 <<< 4) ||| gi 87 84
        | Format.Dpas ->
            i.AccWrControl <- gb 33 33
            i.DpasRCount <- gi 45 43 + 1
            i.DpasSDepth <- (match gi 49 48 with 0 -> 1 | 1 -> 2 | 2 -> 4 | _ -> 8)
            let isF = gb 39 39
            i.Dst.Type <- decodeTypeShort (gi 38 36) isF
            i.Src0.Type <- decodeTypeShort (gi 42 40) isF
            i.Src1.Type <- decodeTypeShort (gi 90 88) isF
            i.Src2.Type <- decodeTypeShort (gi 82 80) isF
            i.DpasSrc1SubByte <- gi 87 86
            i.DpasSrc2SubByte <- gi 85 84
            decodeDirect w0 w1 50 i.Dst false
            decodeDirect w0 w1 66 i.Src0 false
            decodeDirect w0 w1 98 i.Src1 false
            decodeDirect w0 w1 114 i.Src2 false
        | Format.Send ->
            i.Eot <- gb 34 34
            i.SendSfid <- gi 95 92
            i.FusionControl <- gb 33 33
            decodeDirect w0 w1 50 i.Dst true
            decodeDirect w0 w1 66 i.Src0 true
            decodeDirect w0 w1 98 i.Src1 true
            i.DescIsReg <- gb 48 48
            i.ExDescIsReg <- gb 49 49
            i.Dst.Type <- Ty.D
            i.Src0.Type <- Ty.D
            i.Src1.Type <- Ty.D
            if not i.DescIsReg then
                i.DescImm <-
                    (uint32 (g 123 122) <<< 30) ||| (uint32 (g 71 67) <<< 25) ||| (uint32 (g 55 51) <<< 20)
                    ||| (uint32 (g 121 113) <<< 11) ||| uint32 (g 91 81)
            if not i.ExDescIsReg then
                i.ExDescImm <-
                    (uint32 (g 127 124) <<< 28) ||| (uint32 (g 97 96) <<< 26) ||| (uint32 (g 65 64) <<< 24)
                    ||| (uint32 (g 47 35) <<< 11) ||| (uint32 (g 103 99) <<< 6)
            else
                i.ExDescSubNr <- gi 42 40 <<< 2
            // Gfx12.5+: ExBSO (bit 39); with a register ex_desc and ExBSO the
            // src1 length is explicit (bits 103:99).
            if dev.Verx10 >= 125 then
                i.ExBso <- gb 39 39
                if i.ExDescIsReg && i.ExBso then i.Src1Len <- gi 103 99
        | Format.Branch1 | Format.Branch2 ->
            i.BranchControl <- gb 33 33
            if not (gb 46 46) then
                i.Src0.Type <- decodeType dev File.Grf (gi 43 40)
                decodeDirect w0 w1 66 i.Src0 false
            else
                i.Src0.File <- File.Imm
                i.Src0.Type <- decodeType dev File.Imm (gi 43 40)
                let mutable v = g 127 96
                if Ty.sizeBytes i.Src0.Type > 4 then v <- v ||| (g 95 64 <<< 32)
                i.Src0.Imm <- v
                if fmt = Format.Branch2 then
                    i.Src1.File <- File.Imm
                    i.Src1.Type <- i.Src0.Type
                    i.Src1.Imm <- g 95 64
        | _ -> ()
        if op = Ops.MATH then i.MathFunc <- gi 95 92
        elif op = Ops.SYNC then i.SyncFunc <- gi 95 92
        elif op = Ops.BFN then
            i.Cmod <- (match gi 45 44 with 1 -> Cond.Z | 2 -> Cond.G | 3 -> Cond.L | _ -> Cond.None)
        elif hasCondModifier fmt i then i.Cmod <- gi 95 92
        if Ops.hasDst op && i.Dst.Type = Ty.Invalid then
            errors.Add "Invalid destination register type encoding."
        for s in 0 .. numSources i - 1 do
            if (i.Src s).Type = Ty.Invalid then errors.Add "Invalid source register type encoding."
    i

/// Decode a program (may contain compacted instructions).
let decodeProgram (dev: DevInfo) (bytes: byte[]) (start: int) (len: int) (programSubset: bool)
        : Inst[] * Layout[] * string list =
    let (raws, layouts) = uncompactProgram dev bytes start len programSubset
    let errs = System.Collections.Generic.List<string>()
    let insts = raws |> Array.map (fun (a, b) -> decodeInst dev a b errs)
    (insts, layouts, List.ofSeq errs)
