module Gpu.Intel.Gen12Print

// Gen12 disassembler: a port of Mesa 26.3 gen_print.cpp restricted to the
// Gfx12.0 paths (no LSC, no Align16, no Xe2 encodings). The output is meant
// to be byte-identical to `gentool disasm -p adl` (validation ERROR lines
// aside, which come from Mesa's validator and are not reproduced).

open System.Text
open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Decode

[<System.Flags>]
type PrintFlags =
    | None = 0
    | Verbose = 1
    | ByteOffsets = 4
    | Hex = 8
    | NoLabels = 32

let private OPCODE_COLUMN = 8
let private MODIFIER_COLUMN = 23
let private DST_COLUMN = 34
let private SRC_START_COLUMN = 48
let private SRC_STRIDE = 18
let private OPTIONS_COLUMN = 82
let private SEND_SRC0_COLUMN = 42
let private SEND_SRC1_COLUMN = 49
let private SEND_EX_DESC_COLUMN = 57
let private SEND_DESC_COLUMN = 69
let private BRANCH_SRC_COLUMN = 46
let private BRANCH_UIP_COLUMN = 66

let private hex2 (b: byte) = b.ToString("x2")

let arfName (arf: int) : string =
    match arf with
    | Arf.Null -> "null" | Arf.Address -> "a" | Arf.Accumulator -> "acc" | Arf.Flag -> "f"
    | Arf.Mask -> "mask" | Arf.Scalar -> "s" | Arf.State -> "sr" | Arf.Control -> "cr"
    | Arf.NotificationCount -> "n" | Arf.Ip -> "ip" | Arf.Tdr -> "tdr" | Arf.Timestamp -> "tm"
    | _ -> null

let condName (c: int) : string =
    match c with
    | 0 -> "" | 1 -> "eq" | 2 -> "ne" | 3 -> "gt" | 4 -> "ge" | 5 -> "lt" | 6 -> "le"
    | 8 -> "ov" | 9 -> "un" | _ -> null

let predName (p: int) : string =
    match p with
    | 0 | 1 -> "" | 2 -> "anyv" | 3 -> "allv" | 4 -> "any2h" | 5 -> "all2h"
    | 6 -> "any4h" | 7 -> "all4h" | 8 -> "any8h" | 9 -> "all8h" | 10 -> "any16h"
    | 11 -> "all16h" | 12 -> "any32h" | 13 -> "all32h" | _ -> null

let mathName (m: int) : string =
    match m with
    | 1 -> "inv" | 2 -> "log" | 3 -> "exp" | 4 -> "sqt" | 5 -> "rsq" | 6 -> "sin"
    | 7 -> "cos" | 9 -> "fdiv" | 10 -> "pow" | 11 -> "intdiv_qr" | 12 -> "intdiv_q"
    | 13 -> "intdiv_r" | 14 -> "invm" | 15 -> "rsqrtm" | _ -> null

let syncName (s: int) : string =
    match s with
    | 0 -> "nop" | 2 -> "allrd" | 3 -> "allwr" | 0xd -> "fence" | 0xe -> "bar" | 0xf -> "host"
    | _ -> null

let sfidName (s: int) : string =
    match s with
    | 0 -> "null" | 2 -> "smpl" | 3 -> "gtwy" | 4 -> "hdc2" | 5 -> "render" | 6 -> "urb"
    | 7 -> "ts" | 8 -> "rtaccel" | 9 -> "hdc_ro" | 10 -> "hdc0" | 11 -> "pi" | 12 -> "hdc1"
    | 13 -> "tgm" | 14 -> "slm" | 15 -> "ugm" | _ -> null

let private cmaskName (m: int) : string =
    match m with
    | 1 -> "x" | 2 -> "y" | 3 -> "xy" | 4 -> "z" | 5 -> "xz" | 6 -> "yz" | 7 -> "xyz"
    | 8 -> "w" | 9 -> "xw" | 10 -> "yw" | 11 -> "xyw" | 12 -> "zw" | 13 -> "xzw"
    | 14 -> "yzw" | 15 -> "xyzw" | _ -> null

let private samplerMsgName (t: int) : string =
    match t with
    | 0 -> "sample" | 1 -> "sample_b" | 2 -> "sample_l" | 3 -> "sample_c" | 4 -> "sample_d"
    | 5 -> "sample_b_c" | 6 -> "sample_l_c" | 7 -> "ld" | 8 -> "gather4" | 9 -> "lod"
    | 10 -> "resinfo" | 11 -> "sampleinfo" | 16 -> "gather4_c" | 17 -> "gather4_po"
    | 18 -> "gather4_po_c" | 20 -> "sample_d_c" | 24 -> "sample_lz" | 25 -> "sample_c_lz"
    | 26 -> "ld_lz" | 28 -> "ld2dms_w" | 29 -> "ld_mcs" | 30 -> "ld2dms" | 31 -> "ld2dss"
    | _ -> null

let private samplerParams (t: int) : string =
    match t with
    | 28 -> "si,mcsl,mcsh,u,v,r,lod"
    | 4 -> "u,dudx,dudy,v,dvdx,dvdy,r,drdx,drdy,ai,mlod"
    | 20 -> "ref,u,dudx,dudy,v,dvdx,dvdy,r,drdx,drdy,ai"
    | 0 -> "u,v,r,ai" | 3 -> "ref,u,v,r,ai" | 7 -> "u,v,lod,r" | 8 -> "u,v,r,ai"
    | 9 -> "u,v,r,ai" | 10 -> "lod" | 16 -> "ref,u,v,r,ai" | 24 -> "u,v,r,ai"
    | 25 -> "ref,u,v,r,ai" | 26 -> "u,v,r" | 29 -> "u,v,r,lod" | 30 -> "si,mcs,u,v,r,lod"
    | 31 -> "ssi,u,v,r,lod"
    | _ -> null

let private urbOpName (o: int) : string =
    match o with
    | 4 -> "atomic_mov" | 5 -> "atomic_inc" | 6 -> "atomic_add" | 7 -> "simd8_write"
    | 8 -> "simd8_read" | 9 -> "fence" | _ -> null

let private hdc1SimdName (s: int) : string =
    match s with 0 -> "simd4x2" | 1 -> "simd16" | 2 -> "simd8" | _ -> null

let private aopName (a: int) : string =
    match a with
    | 1 -> "and" | 2 -> "or" | 3 -> "xor" | 4 -> "mov" | 5 -> "inc" | 6 -> "dec" | 7 -> "add"
    | 8 -> "sub" | 9 -> "revsub" | 10 -> "imax" | 11 -> "imin" | 12 -> "umax" | 13 -> "umin"
    | 14 -> "cmpwr" | 15 -> "predec" | _ -> null

let private faopName (a: int) : string =
    match a with 1 -> "fmax" | 2 -> "fmin" | 3 -> "fcmpwr" | 4 -> "fadd" | _ -> null

let private owordsName (o: int) : string =
    match o with
    | 0 -> "owords1_low" | 1 -> "owords1_high" | 2 -> "owords2" | 3 -> "owords4"
    | 4 -> "owords8" | 5 -> "owords16" | _ -> null

let private rtSubtypeName (s: int) : string =
    match s with
    | 0 -> "simd16" | 1 -> "simd16_repdata" | 2 -> "simd8_dualsrc_low" | 3 -> "simd8_dualsrc_high"
    | 4 -> "simd8" | 5 -> "simd8_imagewrite" | 7 -> "simd16_repdata_7" | _ -> null

/// Printer state for one program.
// --- LSC names (gen_names.c; Gfx12.5 cache-control encodings) ----------------

let lscOpName (op: int) : string =
    match op with
    | 0 -> "load" | 2 -> "load_cmask" | 3 -> "load_block2d" | 4 -> "store" | 6 -> "store_cmask"
    | 7 -> "store_block2d" | 8 -> "atomic_inc" | 9 -> "atomic_dec" | 10 -> "atomic_load"
    | 11 -> "atomic_store" | 12 -> "atomic_add" | 13 -> "atomic_sub" | 14 -> "atomic_min"
    | 15 -> "atomic_max" | 16 -> "atomic_umin" | 17 -> "atomic_umax" | 18 -> "atomic_cmpxchg"
    | 19 -> "atomic_fadd" | 20 -> "atomic_fsub" | 21 -> "atomic_fmin" | 22 -> "atomic_fmax"
    | 23 -> "atomic_fcmpxchg" | 24 -> "atomic_and" | 25 -> "atomic_or" | 26 -> "atomic_xor"
    | 31 -> "fence" | 49 -> "load_cmask_msrt" | 50 -> "store_cmask_msrt"
    | _ -> null

let lscHasCmask (op: int) = op = 2 || op = 6 || op = 49 || op = 50
let lscIsStore (op: int) = op = 4 || op = 6 || op = 50 || op = 7
let lscIsAtomic (op: int) = op >= 8 && op <= 26

let lscAddrSizeName (a: int) = match a with 1 -> "a16" | 2 -> "a32" | 3 -> "a64" | _ -> null

let lscDataSizeName (d: int) =
    match d with
    | 0 -> "d8" | 1 -> "d16" | 2 -> "d32" | 3 -> "d64" | 4 -> "d8u32" | 5 -> "d16u32" | 6 -> "d16bf32"
    | _ -> null

let lscCmaskName (c: int) =
    match c with
    | 1 -> "x" | 2 -> "y" | 3 -> "xy" | 4 -> "z" | 5 -> "xz" | 6 -> "yz" | 7 -> "xyz" | 8 -> "w"
    | 9 -> "xw" | 10 -> "yw" | 11 -> "xyw" | 12 -> "zw" | 13 -> "xzw" | 14 -> "yzw" | 15 -> "xyzw"
    | _ -> null

let lscVectorLength (v: int) =
    match v with 0 -> 1 | 1 -> 2 | 2 -> 3 | 3 -> 4 | 4 -> 8 | 5 -> 16 | 6 -> 32 | 7 -> 64 | _ -> 0

let lscScopeName (s: int) =
    match s with
    | 0 -> "threadgroup" | 1 -> "local" | 2 -> "tile" | 3 -> "gpu" | 4 -> "all_gpu"
    | 5 -> "system_release" | 6 -> "system_acquire" | _ -> null

let lscFlushName (f: int) =
    match f with
    | 0 -> "none" | 1 -> "evict" | 2 -> "invalidate" | 3 -> "discard" | 4 -> "clean" | 5 -> "l3only"
    | 6 -> "none_6" | _ -> null

/// gen_lsc_cache_ctrl_to_string, pre-Xe2 tables (0 = no override = "").
let lscCacheName (op: int) (c: int) : string =
    if c = 0 then ""
    elif op = 0 || op = 2 || op = 49 then
        match c with
        | 1 -> "uc.uc" | 2 -> "uc.ca" | 3 -> "ca.uc" | 4 -> "ca.ca" | 5 -> "st.uc" | 6 -> "st.ca"
        | 7 -> "ri.ca" | _ -> null
    else
        match c with
        | 1 -> "uc.uc" | 2 -> "uc.wb" | 3 -> "wt.uc" | 4 -> "wt.wb" | 5 -> "st.uc" | 6 -> "st.wb"
        | 7 -> "wb.wb" | _ -> null

type private Printer(dev: DevInfo, flags: PrintFlags, layouts: Layout[], raw: byte[], rawStart: int,
                     addressBase: uint64) =
    let sb = StringBuilder()
    let mutable column = 0
    let mutable labels : (int * int)[] = [||]     // (target, label), sorted by target
    let mutable inst : Inst = null
    let mutable idx = 0
    let mutable fmt = Format.Illegal

    let verbose () = flags.HasFlag PrintFlags.Verbose

    let text (s: string) =
        let s = if isNull s then "UNKNOWN" else s
        sb.Append(s) |> ignore
        for ch in s do
            column <- if ch = '\n' then 0 else column + 1
    let uint (n: int) = text ((uint32 n).ToString())
    let pad (col: int) = while column < col do text " "
    let fieldSep (col: int) = if column < col then pad col else text " "
    let newline () = sb.Append('\n') |> ignore; column <- 0
    let hexPad0 (n: uint32) = text ("0x" + n.ToString("X8"))
    let unknown () = text "?"

    let findLabel (target: int) =
        let mutable r = -1
        for (t, l) in labels do
            if t = target then r <- l
        r

    member _.Output = sb.ToString()

    member _.SetLabels(l) = labels <- l

    member this.PrintFlagRef (nr: int) (subnr: int) = text ("f" + string nr + "." + string subnr)

    member this.PrintPrefix() =
        if inst.NoMask || inst.PredControl <> 0 then
            text "("
            if inst.NoMask then text "W"
            if inst.NoMask && inst.PredControl <> 0 then text "&"
            if inst.PredControl <> 0 then
                if inst.PredInv then text "~"
                this.PrintFlagRef inst.FlagNr inst.FlagSubNr
                let p = predName inst.PredControl
                if isNull p then text ".?"
                elif p <> "" then (text "."; text p)
            text ") "

    member this.PrintOpcode() =
        text (Ops.name inst.Op)
        if Ops.isSend inst.Op then
            text "."
            text (sfidName inst.SendSfid)
        if inst.Op = Ops.MATH then (text "."; text (mathName inst.MathFunc))
        elif inst.Op = Ops.SYNC then (text "."; text (syncName inst.SyncFunc))
        elif inst.Op = Ops.BFN then text (".(" + Gen12Tables.lut3.[inst.BfnCtrl] + ")")
        elif inst.Op = Ops.DPAS then text ("." + string inst.DpasSDepth + "x" + string inst.DpasRCount)
        if Ops.hasBranchCtrl inst.Op && inst.BranchControl then text ".b"
        if hasSaturate fmt inst && inst.Saturate then text ".sat"

    member this.PrintExecControl() =
        text "("
        uint inst.ExecSize
        if verbose () || inst.ChanOffset <> 0 then
            text "|M"
            uint inst.ChanOffset
        text ")"

    member this.PrintArf (o: Operand) (showZero: bool) =
        let arf = o.Nr &&& 0xf0
        let i = o.Nr &&& 0x0f
        let name = arfName arf
        if isNull name then
            text "arf"; uint o.Nr
        else
            text name
            if arf <> Arf.Null && arf <> Arf.Ip then
                uint i
                let subnr =
                    if arf = Arf.Address || arf = Arf.Flag || arf = Arf.Scalar || arf = Arf.Control then o.SubNr
                    elif arf = Arf.Accumulator then o.SubNr / 2
                    elif arf = Arf.NotificationCount then o.SubNr / max (Ty.sizeBytes o.Type) 1
                    elif arf = Arf.State then o.SubNr / 4
                    else 0
                if showZero || subnr <> 0 then
                    text "."; uint subnr

    member this.PrintType (t: int) =
        if verbose () || t <> Ty.UD then
            text ":"
            text (Ty.name t)

    member this.PrintImm (s: Operand) =
        let v = s.Imm
        let ok =
            match s.Type with
            | Ty.UQ | Ty.Q | Ty.DF -> text ("0x" + v.ToString("x16")); true
            | Ty.UD | Ty.UV | Ty.V | Ty.VF | Ty.F -> text ("0x" + (uint32 v).ToString("x8")); true
            | Ty.D -> text ((int32 (uint32 v)).ToString()); true
            | Ty.UW -> text ((uint16 v).ToString()); true
            | Ty.W -> text ((int16 (uint16 v)).ToString()); true
            | Ty.HF -> text ("0x" + (uint16 v).ToString("x4")); true
            | Ty.UB -> text ((byte v).ToString()); true
            | Ty.B -> text ((sbyte (byte v)).ToString()); true
            | _ -> text "<?>:?"; false
        if ok then this.PrintType s.Type

    member this.PrintRegister (o: Operand) (showZero: bool) =
        if o.Indirect then
            text "r[a0."
            uint o.SubNr
            if o.AddrImm > 0 then (text " + "; uint o.AddrImm)
            elif o.AddrImm < 0 then (text " - "; uint (-o.AddrImm))
            text "]"
        else
            match o.File with
            | File.Grf ->
                text "r"; uint o.Nr
                let ts = max (Ty.sizeBytes o.Type) 1
                if showZero || o.SubNr <> 0 then
                    text "."; uint (o.SubNr / ts)
            | File.Arf -> this.PrintArf o showZero
            | File.Imm -> this.PrintImm o
            | _ -> text "bad"

    member this.PrintDst() =
        let d = inst.Dst
        this.PrintRegister d (verbose ())
        if verbose () || d.HStride <> 1 then
            text "<"; uint d.HStride; text ">"
        this.PrintType d.Type

    member this.PrintSrcRegion (vs: int) (w: int) (hs: int) (srcIdx: int) =
        let three = (fmt = Format.ThreeSrc)
        let mutable doneShort = false
        if not (verbose ()) then
            if vs = w && (w = 1 || hs = 1) then doneShort <- true
            elif vs = 0 && w = 1 && hs = 0 then (text "<0>"; doneShort <- true)
            elif not three && vs <> VStrideOneDim then
                if w = 1 then
                    text "<"; uint vs; text ">"; doneShort <- true
                elif hs > 1 && vs = w * hs then
                    text "<"; uint hs; text ">"; doneShort <- true
        if not doneShort then
            text "<"
            if three then
                if srcIdx < 2 then
                    uint vs; text ";"; uint hs
                else uint hs
            else
                if vs = VStrideOneDim then text "VxH" else uint vs
                text ";"; uint w; text ","; uint hs
            text ">"

    member this.PrintSrc (n: int) =
        let s = inst.Src n
        let three = (fmt = Format.ThreeSrc)
        if s.Negate then text "-"
        if s.Abs then text "(abs)"
        if s.File = File.Imm then this.PrintImm s
        elif not three && s.File = File.Arf && s.Nr = Arf.Null then this.PrintArf s false
        else
            this.PrintRegister s (verbose ())
            this.PrintSrcRegion s.VStride s.Width s.HStride n
            this.PrintType s.Type

    member this.PrintSendReg (o: Operand) (allowScalarArf: bool) (length: int) =
        if o.File = File.Grf && not o.Indirect then
            text "r"; uint o.Nr
            if o.SubNr <> 0 then (text "."; uint (o.SubNr / 16))
        elif allowScalarArf && o.File = File.Arf && not o.Indirect && (o.Nr &&& 0xf0) = Arf.Scalar then
            text "r["; this.PrintRegister o true; text "]"
        elif not o.Indirect && o.File = File.Arf && o.Nr = Arf.Null then text "null"
        else this.PrintRegister o false
        if length >= 0 then (text ":"; uint length)

    member this.Src1Len () : int =
        if inst.Src1Len <> 0 then inst.Src1Len
        elif inst.ExDescIsReg then -1
        else int ((inst.ExDescImm >>> 6) &&& 0xfu)

    member this.PrintBranchTarget (rel: int32) =
        let target = if rel % 16 <> 0 then System.Int32.MinValue else idx + rel / 16
        let l = findLabel target
        if l >= 0 then text ("L" + string l)
        else text ("0x" + (uint32 rel).ToString("x"))

    member this.PrintOperands() =
        match fmt with
        | Format.OneSrc | Format.TwoSrc | Format.ThreeSrc | Format.Dpas ->
            let ns = numSources inst
            if inst.Op = Ops.WAIT then
                fieldSep DST_COLUMN; this.PrintDst()
            else
                if Ops.hasDst inst.Op then
                    fieldSep DST_COLUMN; this.PrintDst()
                for k in 0 .. ns - 1 do
                    fieldSep (SRC_START_COLUMN + SRC_STRIDE * k)
                    this.PrintSrc k
        | Format.Send ->
            fieldSep DST_COLUMN
            this.PrintSendReg inst.Dst false -1
            fieldSep SEND_SRC0_COLUMN
            this.PrintSendReg inst.Src0 true -1
            fieldSep SEND_SRC1_COLUMN
            if isSplitSend inst then
                let needsLen = inst.ExBso || (dev.Verx10 >= 125 && not inst.ExDescIsReg)
                let len = if needsLen then (let l = this.Src1Len() in if l < 0 && inst.Src1.File = File.Arf && inst.Src1.Nr = Arf.Null then 0 else l) else -1
                this.PrintSendReg inst.Src1 true len
            fieldSep SEND_EX_DESC_COLUMN
            if inst.ExDescIsReg then
                text "a0."; uint (inst.ExDescSubNr / 2)
            else hexPad0 inst.ExDescImm
            fieldSep SEND_DESC_COLUMN
            if inst.DescIsReg then text "a0.0" else hexPad0 inst.DescImm
        | Format.Branch1 | Format.Branch2 ->
            let two = (fmt = Format.Branch2)
            fieldSep BRANCH_SRC_COLUMN
            if inst.Src0.File <> File.Imm then this.PrintSrc 0
            else
                if two then text "jip:"
                this.PrintBranchTarget (int32 inst.Src0.Imm)
                if two then
                    fieldSep BRANCH_UIP_COLUMN
                    text "uip:"
                    this.PrintBranchTarget (int32 inst.Src1.Imm)
        | _ -> ()

    member this.PrintOptions() =
        let mutable started = false
        let next () =
            if not started then
                fieldSep OPTIONS_COLUMN; text "{"; started <- true
            else text ","
        if inst.AccWrControl then (next (); text "AccWrEn")
        if inst.AtomicControl then (next (); text "Atomic")
        if inst.DebugControl then (next (); text "Breakpoint")
        if layouts.Length > 0 && layouts.[idx].Compacted then (next (); text "Compacted")
        if Ops.isSend inst.Op && inst.Eot then (next (); text "EOT")
        if inst.FusionControl then (next (); text "Serialize")
        if Ops.isSend inst.Op && inst.ExBso then (next (); text "ExBSO")
        let sw = inst.Swsb
        if sw.RegDist <> 0 || sw.Mode <> 0 then
            next ()
            let mutable n = 0
            if sw.RegDist <> 0 then
                // Gfx12.5+ names the in-order pipe the distance counts in.
                let pipe =
                    if dev.Verx10 < 125 then ""
                    else
                        match sw.Pipe with
                        | p when p = Pipe.Float -> "F" | p when p = Pipe.Int -> "I"
                        | p when p = Pipe.Long -> "L" | p when p = Pipe.All -> "A"
                        | p when p = Pipe.None -> "" | _ -> "?"
                let s = pipe + "@" + string sw.RegDist
                text s; n <- n + s.Length
            if sw.Mode <> 0 then
                let suffix =
                    if sw.Mode &&& SbidMode.Set <> 0 then ""
                    elif sw.Mode &&& SbidMode.Dst <> 0 then ".dst" else ".src"
                text ((if n > 0 then "," else "") + "$" + string sw.Sbid + suffix)
        if started then text "}"

    member this.ExDescOnlyMlen () =
        not inst.ExDescIsReg && (inst.ExDescImm &&& ~~~(0xfu <<< 6)) = 0u

    member this.TranslatedMayApply () =
        if not (Ops.isSend inst.Op) || inst.DescIsReg then false
        else
            match inst.SendSfid with
            | Sfid.Sampler | Sfid.Gateway | Sfid.RenderCache | Sfid.PixelInterp
            | Sfid.Hdc0 | Sfid.Hdc1 | Sfid.HdcReadOnly | Sfid.Urb -> true
            | Sfid.Ugm | Sfid.Slm | Sfid.Tgm -> this.IsLsc ()
            | _ -> false

    /// gen_is_lsc_translated_sfid: UGM/SLM/TGM go through the LSC on
    /// Gfx12.5+ (has_lsc).
    member this.IsLsc () =
        dev.Verx10 >= 125
        && (inst.SendSfid = Sfid.Ugm || inst.SendSfid = Sfid.Slm || inst.SendSfid = Sfid.Tgm)

    member this.ExecTail () = text (" (" + string inst.ExecSize + ")")
    member this.BtiTail (bti: uint32) = text (" bti(" + string bti + ")")

    member this.PrintSampler () =
        let d = inst.DescImm
        let bti = d &&& 0xffu
        let sidx = (d >>> 8) &&& 0xfu
        let mt = int ((d >>> 12) &&& 0x1fu)
        let hp = (d >>> 30) &&& 1u <> 0u
        let opName = samplerMsgName mt
        if isNull opName then unknown ()
        else
            text opName
            if hp then text ".hp"
            let p = samplerParams mt
            if not (isNull p) then text (":" + p)
            this.ExecTail ()
            if inst.ExDescIsReg && bti = 252u then text (" bss(a0." + string (inst.ExDescSubNr / 2) + ")")
            else this.BtiTail bti
            text (" using sampler index " + string sidx)

    member this.PrintUrb () =
        let d = inst.DescImm
        let op = int (d &&& 0xfu)
        let goff = (d >>> 4) &&& 0x7ffu
        let swz = (d >>> 15) &&& 1u <> 0u
        let pso = (d >>> 17) &&& 1u <> 0u
        let opName = urbOpName op
        if isNull opName then unknown ()
        elif not (this.ExDescOnlyMlen ()) then unknown ()
        else
            text opName
            if op = 9 then
                if goff <> 0u || swz || pso then text " ?"
                this.ExecTail ()
            else
                if goff <> 0u then text (" off=" + string goff)
                if swz then text (if op = 7 || op = 8 then " masked" else " interleave")
                if pso then text " per_slot"
                this.ExecTail ()

    member this.PrintHdc1 () =
        let d = inst.DescImm
        let bti = d &&& 0xffu
        let mc = int ((d >>> 8) &&& 0x3fu)
        let mt = int ((d >>> 14) &&& 0x1fu)
        if not (this.ExDescOnlyMlen ()) then unknown () else
        let isA64 = match mt with 0x10 | 0x11 | 0x12 | 0x13 | 0x14 | 0x15 | 0x19 | 0x1a | 0x1d | 0x1e -> true | _ -> false
        let surfTail () =
            let s = hdc1SimdName ((mc >>> 4) &&& 3)
            text (" " + (if isNull s then "simd?" else s))
        let atomTail () = text (if (mc >>> 4) &&& 1 <> 0 then " simd8" else " simd16")
        let ok =
            match mt with
            | 0x01 | 0x05 | 0x09 | 0x0d | 0x11 | 0x19 ->
                let op =
                    match mt with
                    | 0x01 -> "untyped_read" | 0x05 -> "typed_read" | 0x09 -> "untyped_write"
                    | 0x0d -> "typed_write" | 0x11 -> "a64_untyped_read" | _ -> "a64_untyped_write"
                let cm = cmaskName ((~~~mc) &&& 0xf)
                text (op + ":" + (if isNull cm then "?" else cm))
                surfTail ()
                true
            | 0x02 | 0x06 | 0x0b | 0x12 | 0x13 ->
                let a = aopName (mc &&& 0xf)
                if isNull a then (unknown (); false)
                else
                    let prefix =
                        match mt with
                        | 0x02 -> "untyped_atomic" | 0x06 -> "typed_atomic" | 0x0b -> "atomic_counter"
                        | 0x12 -> "a64_untyped_atomic" | _ -> "a64_untyped_atomic_half"
                    text (prefix + "_" + a); atomTail (); true
            | 0x1b | 0x1d | 0x1e ->
                let a = faopName (mc &&& 0xf)
                if isNull a then (unknown (); false)
                else
                    let prefix =
                        match mt with
                        | 0x1b -> "untyped_atomic" | 0x1d -> "a64_untyped_atomic" | _ -> "a64_untyped_atomic_half"
                    text (prefix + "_" + a); atomTail (); true
            | 0x14 | 0x15 ->
                let op = if mt = 0x14 then "a64_oword_block_read" else "a64_oword_block_write"
                let o = owordsName (mc &&& 7)
                text (op + ":" + (if isNull o then "?" else o))
                let al = (mc >>> 3) &&& 3
                if al <> 0 then text (" aligned=" + string al)
                true
            | _ -> unknown (); false
        if ok then
            this.ExecTail ()
            if isA64 then text " flat+0x0" else this.BtiTail bti

    member this.PrintHdc0 () =
        let d = inst.DescImm
        let bti = d &&& 0xffu
        let mc = int ((d >>> 8) &&& 0x3fu)
        let mt = int ((d >>> 14) &&& 0x1fu)
        if not (this.ExDescOnlyMlen ()) then unknown () else
        let ok =
            match mt with
            | 0 | 1 | 8 ->
                let op = if mt = 0 then "oword_block_read" elif mt = 1 then "oword_unaligned_block_read" else "oword_block_write"
                let o = owordsName (mc &&& 7)
                text (op + ":" + (if isNull o then "?" else o)); true
            | 5 | 13 ->
                let cm = cmaskName ((~~~mc) &&& 0xf)
                text ((if mt = 5 then "untyped_read" else "untyped_write") + ":" + (if isNull cm then "?" else cm))
                let s = hdc1SimdName ((mc >>> 4) &&& 3)
                text (" " + (if isNull s then "simd?" else s))
                true
            | 3 | 11 ->
                text ((if mt = 3 then "dword_scattered_read" else "dword_scattered_write") + " simd" + (if mc &&& 1 <> 0 then "16" else "8"))
                true
            | 4 | 12 ->
                let ds = match (mc >>> 2) &&& 3 with 0 -> "d8" | 1 -> "d16" | 2 -> "d32" | _ -> "?"
                text ((if mt = 4 then "byte_scattered_read" else "byte_scattered_write") + ":" + ds + " simd" + (if mc &&& 1 <> 0 then "16" else "8"))
                true
            | 6 ->
                let a = aopName (mc &&& 0xf)
                if isNull a then (unknown (); false)
                else
                    text ("untyped_atomic_" + a)
                    text (if (mc >>> 4) &&& 1 <> 0 then " simd8" else " simd16")
                    true
            | 7 -> text "memory_fence"; true
            | _ -> unknown (); false
        if ok then
            this.ExecTail ()
            if mt <> 7 then this.BtiTail bti

    member this.PrintHdcRo () =
        if not (this.ExDescOnlyMlen ()) then unknown () else
        let d = inst.DescImm
        let bti = d &&& 0xffu
        let mc = int ((d >>> 8) &&& 0x3fu)
        let mt = int ((d >>> 14) &&& 0x1fu)
        match mt with
        | 0 | 1 ->
            let op = if mt = 0 then "oword_block_read" else "oword_unaligned_block_read"
            let o = owordsName (mc &&& 7)
            text (op + ":" + (if isNull o then "?" else o))
            this.ExecTail ()
            this.BtiTail bti
        | _ -> unknown ()

    /// print_lsc_translated_send (Gfx12.5: cache control is desc[19:17]).
    member this.PrintLsc () =
        let d = inst.DescImm
        let op = int (d &&& 0x3fu)
        let addrType = int ((d >>> 29) &&& 3u)
        let sfid = sfidName inst.SendSfid
        let opName = lscOpName op
        let exSurf () =
            if inst.ExDescIsReg then 0u
            else
                let l = this.Src1Len ()
                let exm = if l > 0 then (uint32 l &&& 0xfu) <<< 6 else 0u
                inst.ExDescImm &&& ~~~exm
        let immOff (v: int) =
            if v >= 0 then text ("A+0x" + (uint32 v).ToString("x")) else text ("A-0x" + (uint32 -v).ToString("x"))
        let sext (v: uint32) (bits: int) = (int (v <<< (32 - bits))) >>> (32 - bits)
        if isNull opName then unknown ()
        elif op = 31 then
            let scope = lscScopeName (int ((d >>> 9) &&& 7u))
            let flush = lscFlushName (int ((d >>> 12) &&& 7u))
            if addrType <> 0 || inst.ExDescIsReg || exSurf () <> 0u || isNull scope || isNull flush then unknown ()
            else
                text (opName + "." + sfid + "." + scope + "." + flush)
                if (d >>> 18) &&& 1u <> 0u then text ".route_to_lsc"
        else
        let dataName = lscDataSizeName (int ((d >>> 9) &&& 7u))
        if isNull dataName then unknown ()
        elif op = 3 || op = 7 then unknown ()   // 2D block: Xe2+ only
        else
        text (opName + "." + sfid + "." + dataName)
        let ok =
            if lscHasCmask op then
                let c = lscCmaskName (int ((d >>> 12) &&& 0xfu))
                if isNull c then (text ".?"; false) else (text ("." + c); true)
            elif not (lscIsAtomic op) then
                let n = lscVectorLength (int ((d >>> 12) &&& 7u))
                let transpose = (d >>> 15) &&& 1u <> 0u
                if n = 0 then (text ".?"; false)
                else
                    if n <> 1 || transpose then
                        text ("x" + string n)
                        if transpose then text "t"
                    true
            else true
        if ok then
            let addrName = lscAddrSizeName (int ((d >>> 7) &&& 3u))
            if isNull addrName then text ".?"
            else
            text ("." + addrName)
            let cache = lscCacheName op (int ((d >>> 17) &&& 7u))
            if isNull cache then text ".?"
            else
            if cache <> "" then text ("." + cache)
            let surf = exSurf ()
            let named =
                match inst.SendSfid, addrType with
                | Sfid.Slm, _ -> addrType = 0 && not inst.ExDescIsReg && sext (surf >>> 12) 20 = 0
                | (Sfid.Ugm | Sfid.Tgm), 0 ->
                    if inst.ExDescIsReg then false
                    else
                        let off = sext (surf >>> 12) 20
                        if off <> 0 then (text ".flat["; immOff off; text "]")
                        true
                | (Sfid.Ugm | Sfid.Tgm), (1 | 2) ->
                    if not inst.ExDescIsReg then false
                    else
                        text ((if addrType = 1 then ".bss" else ".ss") + "[a0." + string (inst.ExDescSubNr / 2) + "]")
                        true
                | (Sfid.Ugm | Sfid.Tgm), 3 ->
                    if inst.ExDescIsReg then false
                    else
                        text (".bti[" + string (surf >>> 24) + "]")
                        let off = sext ((surf >>> 12) &&& 0xfffu) 12
                        if off <> 0 then (text "["; immOff off; text "]")
                        true
                | _ -> false
            if not named then text ".?"

    member this.PrintRender () =
        let d = inst.DescImm
        let bti = d &&& 0xffu
        let mc = int ((d >>> 8) &&& 0x3fu)
        let mt = int ((d >>> 14) &&& 0xfu)
        let coarse = (d >>> 18) &&& 1u <> 0u
        if not (this.ExDescOnlyMlen ()) then unknown () else
        match mt with
        | 12 ->
            let st = rtSubtypeName (mc &&& 7)
            if isNull st then text "rt_write" else text (st + " rt_write")
            if (mc >>> 3) &&& 1 <> 0 then text " hi"
            if (mc >>> 4) &&& 1 <> 0 then text " last_rt"
            if coarse then text " coarse_write"
            this.ExecTail (); this.BtiTail bti
        | 13 ->
            text ("simd" + (if mc &&& 1 <> 0 then "8" else "16") + " rt_read")
            if (mc >>> 5) &&& 1 <> 0 then text " per_sample"
            this.ExecTail (); this.BtiTail bti
        | _ -> unknown ()

    member this.PrintPi () =
        if not (this.ExDescOnlyMlen ()) then unknown () else
        let d = inst.DescImm
        let data = d &&& 0xffu
        let mt = (d >>> 12) &&& 3u
        let linear = (d >>> 14) &&& 1u <> 0u
        let opName =
            match mt with
            | 0u -> "per_message_offset" | 1u -> "sample_position" | 2u -> "centroid" | _ -> "per_slot_offset"
        text (opName + " " + (if linear then "linear" else "persp"))
        if data <> 0u then text (" data=0x" + data.ToString("x2"))
        this.ExecTail ()

    member this.PrintGateway () =
        if not (this.ExDescOnlyMlen ()) then unknown ()
        elif inst.DescImm &&& 0x7fff8u <> 0u then unknown ()
        else
            let n =
                match inst.DescImm &&& 7u with
                | 0u -> "open" | 1u -> "close" | 2u -> "forward_msg" | 3u -> "get_timestamp"
                | 4u -> "barrier_msg" | 5u -> "update_state" | 6u -> "mmio_rw" | _ -> null
            if isNull n then unknown ()
            else (text n; this.ExecTail ())

    member this.PrintSendComment () =
        if this.TranslatedMayApply () then
            pad (column + 2)
            text "// "
            // lengths
            let d = inst.DescImm
            let mlen = (d >>> 25) &&& 0xfu
            let rlen = (d >>> 20) &&& 0x1fu
            let header = (d >>> 19) &&& 1u <> 0u && not (this.IsLsc ())
            let exm = this.Src1Len ()
            text "wr:"; uint (int mlen)
            if header then text "h"
            text "+"
            if exm >= 0 then uint exm
            else (text "a0."; uint (inst.ExDescSubNr / 2))
            text ", rd:"; uint (int rlen); text "; "
            match inst.SendSfid with
            | Sfid.Sampler -> this.PrintSampler ()
            | Sfid.Urb -> this.PrintUrb ()
            | Sfid.Gateway -> this.PrintGateway ()
            | Sfid.RenderCache -> this.PrintRender ()
            | Sfid.PixelInterp -> this.PrintPi ()
            | Sfid.Hdc0 -> this.PrintHdc0 ()
            | Sfid.Hdc1 -> this.PrintHdc1 ()
            | Sfid.HdcReadOnly -> this.PrintHdcRo ()
            | Sfid.Ugm | Sfid.Slm | Sfid.Tgm -> this.PrintLsc ()
            | _ -> unknown ()

    member this.PrintInst (i: Inst) (n: int) =
        inst <- i
        idx <- n
        fmt <- Ops.format i.Op
        if flags.HasFlag PrintFlags.ByteOffsets && layouts.Length > 0 then
            sb.Append("0x").Append((addressBase + uint64 layouts.[n].Offset).ToString("x8")).Append(": ") |> ignore
        if flags.HasFlag PrintFlags.Hex && layouts.Length > 0 then
            let l = layouts.[n]
            let sz = if l.Compacted then 8 else 16
            for k in 0 .. sz - 1 do
                sb.Append(hex2 raw.[rawStart + l.Offset + k]).Append(' ') |> ignore
            if l.Compacted then sb.Append(' ', 24) |> ignore
        this.PrintPrefix()
        pad OPCODE_COLUMN
        this.PrintOpcode()
        if i.ExecSize <> 0 then
            text " "
            this.PrintExecControl()
        if hasCondModifier fmt i && i.Cmod <> Cond.None then
            fieldSep MODIFIER_COLUMN
            text "("; text (condName i.Cmod); text ")"
            this.PrintFlagRef i.FlagNr i.FlagSubNr
        this.PrintOperands()
        this.PrintOptions()
        this.PrintSendComment()
        newline ()

    member this.PrintLabel (l: int) =
        sb.Append("\nL").Append(l).Append(":\n") |> ignore
        column <- 0

/// gen_printer::collect_labels
let collectLabels (insts: Inst[]) : (int * int)[] =
    let targets = System.Collections.Generic.SortedSet<int>()
    for i in 0 .. insts.Length - 1 do
        let inst = insts.[i]
        let f = Ops.format inst.Op
        if f = Format.Branch1 || f = Format.Branch2 then
            for s in 0 .. 1 do
                if s = 0 || f = Format.Branch2 then
                    let src = inst.Src s
                    if src.File = File.Imm && src.Imm <> 0UL then
                        let rel = int32 src.Imm
                        let target = if rel % 16 <> 0 then System.Int32.MinValue else i + rel / 16
                        if target >= 0 && target <= insts.Length then targets.Add target |> ignore
    targets |> Seq.mapi (fun k t -> (t, k)) |> Array.ofSeq

/// Print a decoded program. `raw`/`rawStart` and `layouts` supply the hex
/// prefix and {Compacted} annotations (pass empty layouts to omit them).
let printProgram (dev: DevInfo) (flags: PrintFlags) (insts: Inst[]) (layouts: Layout[])
                 (raw: byte[]) (rawStart: int) : string =
    let p = Printer(dev, flags, layouts, raw, rawStart, 0UL)
    let labels = if flags.HasFlag PrintFlags.NoLabels then [||] else collectLabels insts
    p.SetLabels labels
    let mutable next = 0
    for i in 0 .. insts.Length - 1 do
        if next < labels.Length && fst labels.[next] = i then
            p.PrintLabel (snd labels.[next])
            next <- next + 1
        p.PrintInst insts.[i] i
    let tail =
        if next < labels.Length && fst labels.[next] = insts.Length then
            "L" + string (snd labels.[next]) + ":\n"
        else ""
    p.Output + tail

/// Decode + print raw bytes as `gentool disasm -p adl [--hex] [-v]` would.
let disassemble (dev: DevInfo) (flags: PrintFlags) (bytes: byte[]) : string =
    let (insts, layouts, _) = decodeProgram dev bytes 0 bytes.Length (flags.HasFlag PrintFlags.NoLabels)
    printProgram dev flags insts layouts bytes 0

/// Print a single instruction (no labels, no layout).
let printInst (dev: DevInfo) (flags: PrintFlags) (i: Inst) : string =
    let p = Printer(dev, flags, [||], [||], 0, 0UL)
    p.PrintInst i 0
    p.Output
