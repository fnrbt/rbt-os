/// 100% Pure-F# DXBC (Shader Model 4.0 / 4.1 / 5.0 / 5.1) -> `rbt-gpu` Common IR (`Gpu.Ir.Kernel`) decoder.
///
/// Compiles cleanly with ZERO BCL `Dictionary`/`HashSet`/`BinaryPrimitives`/`Encoding` dependencies
/// under BOTH pinned `rbtc --shared --target x86_64-windows` (`rbt_nt.dll`) AND hosted .NET / FSI
/// (directly against `rbt-gpu`'s real `Core/Ir.fs`, `Software/`, and `Virgl/` backends!).
module Gpu.DxbcReader

open System
open Gpu.Ir
open Rbt.Nt.D3dNativeMem

// D3D11 has independent register spaces; `rbt-gpu`'s IR device has one namespace in set 0.
// Matches `rbt-gpu/src/Frontends/DxbcReader.fs` binding layout identically!
let uavBinding (index: int) : int = index
let resourceBinding (index: int) : int = 8 + index
let samplerBinding (index: int) : int = 136 + index
let constantBinding (index: int) : int = 152 + index

// ---- Signature & Result Types -----------------------------------------------

type Semantic = {
    Name: string
    Index: int
    SystemValue: int
    Kind: ScalarTy
    Register: int
    Mask: int
    Usage: int
}

type DecodedShader = {
    Kernel: Kernel
    Inputs: Semantic[]
    Outputs: Semantic[]
    ShaderModel: int
}

let [<Literal>] private DepthRegister = -1

// ---- Little-Endian Byte Helpers (zero BCL BinaryPrimitives/Encoding) --------

let private readU32LE (bytes: byte[]) (offset: int) : uint32 =
    (uint32 bytes.[offset])
    ||| (uint32 bytes.[offset + 1] <<< 8)
    ||| (uint32 bytes.[offset + 2] <<< 16)
    ||| (uint32 bytes.[offset + 3] <<< 24)

let private readI32LE (bytes: byte[]) (offset: int) : int =
    int (readU32LE bytes offset)

let private bits (shift: int) (mask: int) (w: uint32) : int =
    int (w >>> shift) &&& mask

let private readTag4 (bytes: byte[]) (offset: int) : string =
    let cs = [| char bytes.[offset]; char bytes.[offset + 1]; char bytes.[offset + 2]; char bytes.[offset + 3] |]
    String(cs)

let private readAsciiZ (bytes: byte[]) (offset: int) (limit: int) : string option =
    if offset < 0 || offset >= limit then None
    else
        let mutable stop = offset
        let mutable ok = true
        while ok && stop < limit && bytes.[stop] <> 0uy do
            let b = bytes.[stop]
            if b < 33uy || b >= 127uy || stop - offset >= 255 then ok <- false
            else stop <- stop + 1
        if not ok || stop = offset || stop >= limit then None
        else
            let len = stop - offset
            let chars = Array.zeroCreate<char> len
            for i in 0 .. len - 1 do
                chars.[i] <- char bytes.[offset + i]
            Some (String(chars))

let private tyOf (kind: ScalarTy) (width: int) : Ty =
    if width = 1 then Scalar kind else Vec (kind, width)

let private slotName (s: Semantic) : string =
    s.Name + string s.Index

let private lanesOf (mask: int) : int list =
    let mutable acc = []
    for i = 3 downto 0 do
        if (mask &&& (1 <<< i)) <> 0 then
            acc <- i :: acc
    acc

// ---- Register & Operand Representation --------------------------------------

type private RegFile =
    | RTemp = 0
    | RInput = 1
    | ROutput = 2
    | RImm = 4
    | RSampler = 6
    | RResource = 7
    | RConstant = 8
    | RDepth = 12
    | RNull = 13
    | RUav = 30
    | RThread = 32
    | RGroup = 33
    | RLocal = 34
    | RFlat = 36

type private RelAddr =
    | NoRel
    | RelReg of file: RegFile * index: int * comp: int

type private Operand = {
    File: RegFile
    Index: int
    Row: int
    Token: uint32
    Modifier: int
    Literal: int
    Relative: RelAddr
}

let private opWidth (o: Operand) : int = bits 0 3 o.Token
let private opMode (o: Operand) : int = bits 2 3 o.Token
let private opMask (o: Operand) : int = bits 4 15 o.Token
let private opPlain (o: Operand) : bool = (o.Token &&& 0xFFFu) = 0u && o.Modifier = 0
let private opDest (o: Operand) : bool = (o.Token &&& 0xF0Fu) = 2u && opMask o <> 0 && o.Modifier = 0

let private opChannel (o: Operand) (lane: int) : int =
    match opWidth o, opMode o with
    | 1, 0 -> 0
    | 2, 1 -> bits (4 + 2 * lane) 3 o.Token
    | 2, 2 -> bits 4 3 o.Token
    | _ -> -1

type private SsaVal = {
    Id: ValueId
    Kind: ScalarTy
}

type private ViewKind =
    | VNone = 0
    | VTex2D = 1
    | VRaw = 2
    | VStructured = 3

// ---- Container & Signature Parser -------------------------------------------

let private parseSignatureChunk (bytes: byte[]) (start: int) (size: int) (tag: string) : Result<Semantic[], string> =
    if size < 8 then Error "truncated signature chunk"
    else
        let extended = (tag = "ISG1" || tag = "OSG1")
        let hasStream = extended || (tag = "OSG5")
        let stride = if extended then 32 elif hasStream then 28 else 24
        let count = readI32LE bytes start
        let first = readI32LE bytes (start + 4)
        if first <> 8 || count < 0 || count > 128 || count > (size - first) / stride then
            Error "invalid signature table header"
        else
            let occupied = Array.zeroCreate<int> 32
            let out = ResizeArray<Semantic>()
            let mutable err : string option = None
            let mutable i = 0
            while err.IsNone && i < count do
                let entry = start + first + i * stride
                if hasStream && readI32LE bytes entry <> 0 then
                    err <- Some "unsupported non-zero signature stream"
                else
                    let p = if hasStream then entry + 4 else entry
                    if extended && readI32LE bytes (p + 24) <> 0 then
                        err <- Some "unsupported signature min precision"
                    else
                        let nameOff = readI32LE bytes p
                        if nameOff < first + count * stride || nameOff >= size then
                            err <- Some "invalid semantic name offset"
                        else
                            match readAsciiZ bytes (start + nameOff) (start + size) with
                            | None -> err <- Some "invalid semantic name string"
                            | Some name ->
                                let semIdx = readI32LE bytes (p + 4)
                                let sysVal = readI32LE bytes (p + 8)
                                let compTy = readI32LE bytes (p + 12)
                                let reg = readI32LE bytes (p + 16)
                                let flags = readI32LE bytes (p + 20)
                                let mask = flags &&& 15
                                let usage = flags >>> 8
                                if semIdx < 0 || (flags &&& ~~~0xF0F) <> 0 || mask = 0 then
                                    err <- Some "invalid signature index or mask"
                                else
                                    let kindOpt =
                                        match compTy with
                                        | 1 -> Some U32
                                        | 2 -> Some I32
                                        | 3 -> Some F32
                                        | _ -> None
                                    match kindOpt with
                                    | None -> err <- Some "invalid signature component type"
                                    | Some kind ->
                                        if reg = DepthRegister then
                                            if (tag = "OSGN" || tag = "OSG5" || tag = "OSG1")
                                               && asciiEqIgnoreCase name "SV_Depth"
                                               && semIdx = 0 && kind = F32 && mask = 1
                                               && (sysVal = 0 || sysVal = 65) then
                                                out.Add { Name = name; Index = semIdx; SystemValue = sysVal; Kind = kind; Register = reg; Mask = mask; Usage = usage }
                                            else
                                                err <- Some "unsupported depth signature register"
                                        elif reg < 0 || reg >= 32 then
                                            err <- Some "signature register out of range"
                                        elif (occupied.[reg] &&& mask) <> 0 then
                                            err <- Some "overlapping signature components"
                                        else
                                            occupied.[reg] <- occupied.[reg] ||| mask
                                            out.Add { Name = name; Index = semIdx; SystemValue = sysVal; Kind = kind; Register = reg; Mask = mask; Usage = usage }
                i <- i + 1
            match err with
            | Some e -> Error e
            | None -> Ok (out.ToArray())

let private parseContainer (bytes: byte[]) : Result<int * int * Semantic[] * Semantic[], string> =
    if isNull bytes || bytes.Length < 32 || readU32LE bytes 0 <> 0x43425844u then
        Error "missing DXBC magic header"
    else
        let ver = readI32LE bytes 20
        let totalSize = readI32LE bytes 24
        let count = readI32LE bytes 28
        if ver <> 1 || totalSize <> bytes.Length then
            Error "invalid DXBC version or total size"
        elif count <= 0 || count > 1024 || count > (bytes.Length - 32) / 4 then
            Error "invalid DXBC chunk count"
        else
            // Read and insertion-sort chunk offsets (zero BCL Array.sortInPlace dependency)
            let offsets = Array.zeroCreate<int> count
            for i in 0 .. count - 1 do
                offsets.[i] <- readI32LE bytes (32 + 4 * i)
            for i in 1 .. count - 1 do
                let key = offsets.[i]
                let mutable j = i - 1
                while j >= 0 && offsets.[j] > key do
                    offsets.[j + 1] <- offsets.[j]
                    j <- j - 1
                offsets.[j + 1] <- key
            let mutable limit = 32 + 4 * count
            let mutable inputs : Semantic[] option = None
            let mutable outputs : Semantic[] option = None
            let mutable codeSpan : (int * int) option = None
            let mutable err : string option = None
            let mutable idx = 0
            while err.IsNone && idx < count do
                let p = offsets.[idx]
                if p < limit || (p % 4) <> 0 || p > bytes.Length - 8 then
                    err <- Some "overlapping or misaligned DXBC chunk offset"
                else
                    let sz = readI32LE bytes (p + 4)
                    if sz < 0 || sz > bytes.Length - p - 8 then
                        err <- Some "invalid DXBC chunk size"
                    else
                        limit <- p + 8 + sz
                        let tag = readTag4 bytes p
                        match tag with
                        | "ISGN" | "ISG1" ->
                            if inputs.IsSome then err <- Some "duplicate input signature chunk"
                            else
                                match parseSignatureChunk bytes (p + 8) sz tag with
                                | Error e -> err <- Some e
                                | Ok s -> inputs <- Some s
                        | "OSGN" | "OSG5" | "OSG1" ->
                            if outputs.IsSome then err <- Some "duplicate output signature chunk"
                            else
                                match parseSignatureChunk bytes (p + 8) sz tag with
                                | Error e -> err <- Some e
                                | Ok s -> outputs <- Some s
                        | "SHDR" | "SHEX" ->
                            if codeSpan.IsSome || sz < 12 || (sz % 4) <> 0 || readI32LE bytes (p + 12) <> sz / 4 then
                                err <- Some "duplicate or invalid SHDR/SHEX chunk"
                            else
                                codeSpan <- Some (p + 8, limit)
                        | "DXIL" -> err <- Some "DXIL is not tokenized DXBC"
                        | _ -> ()
                idx <- idx + 1
            match err, codeSpan with
            | Some e, _ -> Error e
            | None, None -> Error "missing SHDR/SHEX chunk"
            | None, Some (s, e) ->
                Ok (s, e, (match inputs with Some x -> x | None -> [||]), (match outputs with Some x -> x | None -> [||]))

/// Public helper for `ID3D11Device::CreateInputLayout`: extract input & output signatures from DXBC bytes.
let parseSignatures (bytes: byte[]) : Result<Semantic[] * Semantic[], string> =
    match parseContainer bytes with
    | Error e -> Error e
    | Ok (_, _, ins, outs) -> Ok (ins, outs)

// ---- Register Table (flat arrays, zero BCL Dictionary) ----------------------

// We map (RegFile, index, lane) to a compact integer key:
//   Temp:   0 .. 16383  (max 4096 temps * 4 lanes)
//   Input:  16384 .. 16511 (32 * 4)
//   Output: 16512 .. 16639 (32 * 4)
//   Depth:  16640
//   Thread: 16644 .. 16647
//   Group:  16648 .. 16651
//   Local:  16652 .. 16655
//   Flat:   16656
let private regSlotKey (file: RegFile) (index: int) (lane: int) : int =
    match file with
    | RegFile.RTemp -> if index >= 0 && index < 4096 then index * 4 + lane else -1
    | RegFile.RInput -> if index >= 0 && index < 32 then 16384 + index * 4 + lane else -1
    | RegFile.ROutput -> if index >= 0 && index < 32 then 16512 + index * 4 + lane else -1
    | RegFile.RDepth -> 16640
    | RegFile.RThread -> 16644 + lane
    | RegFile.RGroup -> 16648 + lane
    | RegFile.RLocal -> 16652 + lane
    | RegFile.RFlat -> 16656
    | _ -> -1

let [<Literal>] private TotalRegSlots = 16660

let private isWritableFile (file: RegFile) : bool =
    file = RegFile.RTemp || file = RegFile.ROutput || file = RegFile.RDepth

// Bitset over local-slot indices (up to 512 promoted locals per shader, more than enough for SM4/5)
let private intersectDefined (a: bool[] option) (b: bool[] option) : bool[] option =
    match a, b with
    | None, x | x, None -> x
    | Some x, Some y ->
        let n = min x.Length y.Length
        let res = Array.zeroCreate<bool> n
        for i in 0 .. n - 1 do
            res.[i] <- x.[i] && y.[i]
        Some res

let private cloneDefined (a: bool[] option) : bool[] option =
    match a with
    | None -> None
    | Some x ->
        let res = Array.zeroCreate<bool> x.Length
        for i in 0 .. x.Length - 1 do res.[i] <- x.[i]
        Some res

// Check whether a pixel shader both discards and computes derivatives.
let private discardsWithDerivatives (bytes: byte[]) (start: int) (finish: int) : bool =
    let mutable p = start
    let mutable hasDeriv = false
    let mutable hasDiscard = false
    while p + 4 <= finish do
        let tok = readU32LE bytes p
        let op = bits 0 2047 tok
        if op = 11 || op = 12 then hasDeriv <- true
        elif op = 13 then hasDiscard <- true
        let len = bits 24 127 tok
        p <- p + 4 * (if len > 0 then len else 1)
    hasDeriv && hasDiscard

// ---- Main SM 4.0 / 5.0 Decoder & Lowering to Gpu.Ir.Kernel ------------------

let decode (bytes: byte[]) : Result<DecodedShader, string> =
    match parseContainer bytes with
    | Error e -> Error ("DXBC: " + e)
    | Ok (start, finish, ins, outs) ->
        let version = readU32LE bytes start
        let model = bits 0 65535 version
        let stage = bits 16 65535 version
        if model <> 0x40 && model <> 0x41 && model <> 0x50 && model <> 0x51 then
            Error "DXBC: expected shader model 4.0, 4.1, 5.0, or 5.1"
        elif stage <> 0 && stage <> 1 && not (stage = 5 && model >= 0x50 && ins.Length = 0 && outs.Length = 0) then
            Error "DXBC: unsupported shader stage or signatures"
        else
            let ps = (stage = 0)
            let vs = (stage = 1)
            let cs = (stage = 5)
            let mutable err : string option = None
            let fail msg = if err.IsNone then err <- Some ("DXBC: " + msg)
            let check cond msg = if not cond then fail msg

            // Instruction stream cursor
            let mutable pos = start + 8
            let mutable limit = start + 8
            let readWord () : uint32 =
                if pos + 4 > limit then
                    fail "truncated instruction operand"
                    0u
                else
                    let w = readU32LE bytes pos
                    pos <- pos + 4
                    w

            let readOpcode () : uint32 =
                if pos <> limit || pos + 4 > finish then
                    fail "invalid instruction alignment or extent"
                    0u
                else
                    let tok = readU32LE bytes pos
                    let len = bits 24 127 tok * 4
                    if len <= 0 || len > finish - pos then
                        fail "invalid instruction token length"
                        0u
                    else
                        limit <- pos + len
                        pos <- pos + 4
                        tok

            let finishInstr () =
                if err.IsNone && pos <> limit then
                    fail "unexpected trailing instruction words"

            let readOperand (isDecl: bool) : Operand =
                let tok = readWord ()
                let fileCode = bits 12 255 tok
                let file, legacyDims =
                    match fileCode with
                    | 0 -> RegFile.RTemp, 1
                    | 1 -> RegFile.RInput, 1
                    | 2 -> RegFile.ROutput, 1
                    | 4 -> RegFile.RImm, 0
                    | 6 -> RegFile.RSampler, 1
                    | 7 -> RegFile.RResource, 1
                    | 8 -> RegFile.RConstant, 2
                    | 12 -> RegFile.RDepth, 0
                    | 13 -> RegFile.RNull, 0
                    | 30 -> RegFile.RUav, 1
                    | 32 -> RegFile.RThread, 0
                    | 33 -> RegFile.RGroup, 0
                    | 34 -> RegFile.RLocal, 0
                    | 36 -> RegFile.RFlat, 0
                    | _ -> fail "unsupported register file"; RegFile.RNull, 0
                let isDesc =
                    file = RegFile.RSampler || file = RegFile.RResource
                    || file = RegFile.RConstant || file = RegFile.RUav
                if isDecl then check (isDesc && tok < 0x80000000u) "invalid descriptor declaration"
                let ranged = (model = 0x51 && isDesc)
                let dims =
                    if not ranged then legacyDims
                    elif isDecl then 3
                    else legacyDims + 1
                let rowShift = 19 + 3 * dims
                let relMode = if file = RegFile.RConstant && not isDecl then bits rowShift 7 tok else 0
                check (relMode = 0 || relMode = 2 || relMode = 3) "unsupported register address representation"
                check (bits 20 3 tok = dims) "register index dimension mismatch"
                let modifier =
                    if tok < 0x80000000u then 0
                    else
                        let ext = readWord ()
                        check ((ext &&& ~~~0xC0u) = 1u) "unsupported operand modifier extension"
                        bits 6 3 ext
                let _id = if ranged then int (readWord ()) else 0
                let index = if legacyDims > 0 then int (readWord ()) else 0
                let row = if relMode <> 2 && (legacyDims > 1 || (ranged && isDecl)) then int (readWord ()) else 0
                let rel =
                    if relMode = 0 then NoRel
                    else
                        let nested = readWord ()
                        check ((nested &&& ~~~0x1030u) = 0x0010000Au) "unsupported relative address operand"
                        let rIdx = int (readWord ())
                        check (rIdx >= 0) "invalid relative address register"
                        let rFile = if (nested &&& 0x1000u) = 0u then RegFile.RTemp else RegFile.RInput
                        RelReg (rFile, rIdx, bits 4 3 nested)
                let litPos = pos
                let w = bits 0 3 tok
                let m = bits 2 3 tok
                if file = RegFile.RImm then
                    check ((w = 1 || w = 2) && (tok &&& 0xFFCu) = 0u) "invalid immediate literal operand"
                    let byteLen = if w = 1 then 4 else 16
                    if pos + byteLen > limit then fail "truncated immediate literal"
                    else pos <- pos + byteLen
                let normTok =
                    if file = RegFile.RDepth then (tok &&& ~~~0xFFFu) ||| 0x12u
                    elif isDecl && ranged && file <> RegFile.RConstant && (tok &&& 0xFFFu) = 0xE46u then
                        tok &&& ~~~0xFFFu
                    else tok
                { File = file; Index = index; Row = row; Token = normTok; Modifier = modifier; Literal = litPos; Relative = rel }

            let operand () = readOperand false
            let declOperand () = readOperand true

            // IR Builder state
            let mutable code = ResizeArray<Instr>()
            let mutable nextId = 0
            let inputs = ResizeArray<InputDecl>()
            let outputs = ResizeArray<OutputDecl>()
            let uniforms = ResizeArray<UniformDecl>()
            let buffers = ResizeArray<BufferDecl>()
            let textures = ResizeArray<TextureDecl>()

            // Flat resource tables
            let viewKinds = Array.create 144 ViewKind.VNone
            let viewStrides = Array.zeroCreate<int> 144
            let samplerDeclared = Array.zeroCreate<bool> 16
            let cbRows = Array.create 14 -1
            let cbDynamic = Array.zeroCreate<bool> 14
            let inputMasks = Array.zeroCreate<int> 32
            let outputMasks = Array.zeroCreate<int> 32

            // Register SSA state (flat array for speed & rbtc compatibility)
            let regPresent = Array.zeroCreate<bool> TotalRegSlots
            let regIds = Array.zeroCreate<int> TotalRegSlots
            let regKinds = Array.create TotalRegSlots F32
            let regLocalId = Array.create TotalRegSlots -1
            let mutable localCount = 0
            let mutable promoted = false
            let mutable allocations : Instr list = []
            let mutable defined : bool[] option = Some (Array.zeroCreate<bool> 512)

            let mutable groupSize : (int * int * int) option = None
            let mutable temps = -1
            let mutable flagsSeen = false
            let mutable executing = false
            let mutable returned = false
            let mutable flattened = false
            let mutable depthDeclared = false
            let mutable returnCount = 0

            let fresh () : ValueId =
                check (nextId < 900000) "shader exceeds IR value limit"
                let id = nextId
                nextId <- nextId + 1
                id

            let emit (make: ValueId -> Instr) : ValueId =
                let id = fresh ()
                code.Add (make id)
                id

            let mkVal (kind: ScalarTy) (make: ValueId -> Instr) : SsaVal =
                { Id = emit make; Kind = kind }

            let literal (kind: ScalarTy) (data: uint32) : SsaVal =
                let c =
                    match kind with
                    | F32 -> CF32 (float32 (u32BitsToFloat data))
                    | I32 -> CI32 (int data)
                    | U32 -> CU32 data
                    | Bool -> CBool (data <> 0u)
                mkVal kind (fun v -> Instr.Const (v, Scalar kind, c))

            let u32Lit (u: uint32) : SsaVal = literal U32 u
            let f32Lit (u: uint32) : SsaVal = literal F32 u

            let unary (kind: ScalarTy) (op: UnOp) (x: SsaVal) : SsaVal =
                mkVal kind (fun v -> Instr.Un (v, Scalar kind, op, x.Id))

            let bin (op: BinOp) (x: SsaVal) (y: SsaVal) : SsaVal =
                let kind =
                    match op with
                    | BinOp.Eq | BinOp.Ne | BinOp.Lt | BinOp.Le | BinOp.Gt | BinOp.Ge -> Bool
                    | _ -> x.Kind
                mkVal kind (fun v -> Instr.Bin (v, Scalar kind, op, x.Id, y.Id))

            let selectVal (c: SsaVal) (x: SsaVal) (y: SsaVal) : SsaVal =
                mkVal x.Kind (fun v -> Instr.Select (v, Scalar x.Kind, c.Id, x.Id, y.Id))

            let bitcast (targetKind: ScalarTy) (x: SsaVal) : SsaVal =
                if x.Kind = targetKind then x
                else
                    match x.Kind, targetKind with
                    | F32, U32 -> unary U32 UnOp.BitcastFToU x
                    | F32, I32 -> unary I32 UnOp.BitcastFToI x
                    | U32, F32 -> unary F32 UnOp.BitcastUToF x
                    | I32, F32 -> unary F32 UnOp.BitcastIToF x
                    | U32, I32 -> unary F32 UnOp.BitcastUToF x |> unary I32 UnOp.BitcastFToI
                    | I32, U32 -> unary F32 UnOp.BitcastIToF x |> unary U32 UnOp.BitcastFToU
                    | _ -> fail "invalid register bitcast"; x

            let extract (kind: ScalarTy) (srcId: ValueId) (lane: int) : SsaVal =
                mkVal kind (fun v -> Instr.Extract (v, Scalar kind, srcId, lane))

            let compose (kind: ScalarTy) (xs: SsaVal list) : ValueId =
                match xs with
                | [x] -> x.Id
                | _ -> emit (fun v -> Instr.Compose (v, Vec (kind, xs.Length), xs |> List.map (fun x -> x.Id)))

            let ensureLocalSlot (key: int) : int =
                let existing = regLocalId.[key]
                if existing >= 0 then existing
                else
                    let localIdx = localCount
                    localCount <- localCount + 1
                    let v = fresh ()
                    regLocalId.[key] <- v
                    allocations <- Instr.AllocLocal (v, Scalar U32) :: allocations
                    // Ensure defined bitset is big enough
                    match defined with
                    | Some arr when v >= arr.Length ->
                        let grown = Array.zeroCreate<bool> (max (v + 64) (arr.Length * 2))
                        for i in 0 .. arr.Length - 1 do grown.[i] <- arr.[i]
                        defined <- Some grown
                    | _ -> ()
                    v

            let storeLocal (key: int) (x: SsaVal) =
                let v = ensureLocalSlot key
                code.Add (Instr.StoreLocal (v, (bitcast U32 x).Id))
                match defined with
                | Some arr ->
                    if v >= arr.Length then
                        let grown = Array.zeroCreate<bool> (max (v + 64) (arr.Length * 2))
                        for i in 0 .. arr.Length - 1 do grown.[i] <- arr.[i]
                        grown.[v] <- true
                        defined <- Some grown
                    else
                        arr.[v] <- true
                | None -> ()

            let promoteToLocals () =
                if not promoted then
                    promoted <- true
                    for key in 0 .. TotalRegSlots - 1 do
                        if regPresent.[key] then
                            // Only writable files (Temp: 0..16383, Output: 16512..16639, Depth: 16640)
                            if key < 16384 || (key >= 16512 && key <= 16640) then
                                storeLocal key { Id = regIds.[key]; Kind = regKinds.[key] }

            let putReg (file: RegFile) (index: int) (lane: int) (x: SsaVal) =
                let key = regSlotKey file index lane
                if key < 0 then fail "invalid register key on write"
                elif promoted && isWritableFile file then
                    storeLocal key x
                else
                    regPresent.[key] <- true
                    regIds.[key] <- x.Id
                    regKinds.[key] <- x.Kind

            let getReg (file: RegFile) (index: int) (lane: int) : SsaVal =
                let key = regSlotKey file index lane
                if key < 0 then
                    fail "invalid register key on read"
                    u32Lit 0u
                elif promoted && isWritableFile file then
                    let v = regLocalId.[key]
                    match defined with
                    | Some arr when v >= 0 && v < arr.Length && arr.[v] ->
                        mkVal U32 (fun id -> Instr.LoadLocal (id, Scalar U32, v))
                    | _ ->
                        fail "register component not initialized on all control-flow paths"
                        u32Lit 0u
                else
                    if regPresent.[key] then { Id = regIds.[key]; Kind = regKinds.[key] }
                    else
                        fail "undeclared or unwritten register component"
                        u32Lit 0u

            let loadBuiltinU32 (b: Builtin) : SsaVal =
                mkVal U32 (fun v -> Instr.LoadBuiltin (v, Scalar U32, b))

            let killedSlot : ValueId option =
                if ps && discardsWithDerivatives bytes (start + 8) finish then
                    let slot = fresh ()
                    let no = fresh ()
                    allocations <- [ Instr.AllocLocal (slot, Scalar Bool); Instr.Const (no, Scalar Bool, CBool false); Instr.StoreLocal (slot, no) ]
                    Some slot
                else None

            // ---- Declarations & I/O Setup -----------------------------------

            let declareIO (opcode: int) (r: Operand) =
                if cs then
                    check (opcode = 95) "invalid compute input declaration"
                    if r.File = RegFile.RFlat then
                        check (not flattened && opWidth r = 1 && r.Modifier = 0) "invalid flattened group index"
                        flattened <- true
                    else
                        let ids =
                            match r.File with
                            | RegFile.RThread -> [| Builtin.GlobalInvocationIdX; Builtin.GlobalInvocationIdY; Builtin.GlobalInvocationIdZ |]
                            | RegFile.RGroup -> [| Builtin.WorkgroupIdX; Builtin.WorkgroupIdY; Builtin.WorkgroupIdZ |]
                            | RegFile.RLocal -> [| Builtin.WorkitemIdX; Builtin.WorkitemIdY; Builtin.WorkitemIdZ |]
                            | _ -> fail "invalid compute input"; [| Builtin.WorkitemIdX; Builtin.WorkitemIdY; Builtin.WorkitemIdZ |]
                        check (opDest r && opMask r <= 7) "invalid compute input mask"
                        for i in lanesOf (opMask r) do
                            putReg r.File 0 i (loadBuiltinU32 ids.[i])
                elif r.File = RegFile.RDepth then
                    check (ps && opcode = 101 && not depthDeclared) "invalid oDepth declaration"
                    depthDeclared <- true
                else
                    let isInput = (opcode < 101)
                    let masks = if isInput then inputMasks else outputMasks
                    let sigs = if isInput then ins else outs
                    check (r.File = (if isInput then RegFile.RInput else RegFile.ROutput) && opDest r && r.Index < 32) "invalid graphics I/O declaration"
                    let sysVal = if opcode = 95 || opcode = 98 || opcode = 101 then 0 else int (readWord ())
                    let mutable covered = 0
                    for s in sigs do
                        if s.Register = r.Index && (s.Mask &&& opMask r) <> 0 then
                            let expected = if not isInput && ps && s.SystemValue = 64 then 0 else s.SystemValue
                            check (expected = sysVal || sysVal = 0) "declaration/signature system-value mismatch"
                            covered <- covered ||| s.Mask
                    check ((covered &&& opMask r) = opMask r && (masks.[r.Index] &&& opMask r) = 0) "duplicate or mismatched I/O declaration mask"
                    masks.[r.Index] <- masks.[r.Index] ||| opMask r

            let targets =
                let acc = ResizeArray<Semantic>()
                for s in outs do
                    if s.Register <> DepthRegister then acc.Add s
                acc.ToArray()

            let initIO () =
                if flattened then
                    match groupSize with
                    | Some (sx, sy, _) ->
                        let combine sz idx rest = bin BinOp.Add (loadBuiltinU32 idx) (bin BinOp.Mul (u32Lit (uint32 sz)) rest)
                        let yz = combine sy Builtin.WorkitemIdY (loadBuiltinU32 Builtin.WorkitemIdZ)
                        putReg RegFile.RFlat 0 0 (combine sx Builtin.WorkitemIdX yz)
                    | None -> fail "missing thread group size"
                for s in ins do
                    let mask = s.Mask &&& inputMasks.[s.Register]
                    check ((s.Usage &&& ~~~mask) = 0) "missing input declaration"
                    if mask <> 0 then
                        let chs = lanesOf s.Mask
                        let t = tyOf s.Kind chs.Length
                        let id =
                            match s.SystemValue with
                            | 0 ->
                                inputs.Add { Index = s.Register; Ty = t; Name = slotName s }
                                emit (fun v -> Instr.LoadInput (v, t, s.Register))
                            | 1 when ps && t = Vec (F32, 4) && asciiEqIgnoreCase s.Name "SV_Position" ->
                                emit (fun v -> Instr.LoadBuiltin (v, t, Builtin.FragCoord))
                            | 6 when vs && t = Scalar U32 ->
                                (loadBuiltinU32 Builtin.VertexIndex).Id
                            | 8 when vs && t = Scalar U32 ->
                                (loadBuiltinU32 Builtin.InstanceIndex).Id
                            | 9 when ps && t = Scalar U32 ->
                                let front = mkVal Bool (fun v -> Instr.LoadBuiltin (v, Scalar Bool, Builtin.FrontFacing))
                                (selectVal front (u32Lit 0xFFFFFFFFu) (u32Lit 0u)).Id
                            | _ ->
                                fail "unsupported system value input"
                                emit (fun v -> Instr.Const (v, t, CF32 0.0f))
                        let mutable j = 0
                        for lane in chs do
                            if (mask &&& (1 <<< lane)) <> 0 then
                                let v = if chs.Length = 1 then { Id = id; Kind = s.Kind } else extract s.Kind id j
                                putReg RegFile.RInput s.Register lane v
                            j <- j + 1
                let mutable hasPos = false
                for s in targets do
                    check ((s.Mask &&& outputMasks.[s.Register]) = s.Mask) "missing output declaration"
                    let t = tyOf s.Kind (lanesOf s.Mask).Length
                    if s.SystemValue = 1 && vs && not hasPos && asciiEqIgnoreCase s.Name "SV_Position" && t = Vec (F32, 4) then
                        hasPos <- true
                    elif (vs && s.SystemValue = 0) || (ps && s.Register < 8 && asciiEqIgnoreCase s.Name "SV_Target") then
                        outputs.Add { Index = s.Register; Ty = t; Name = slotName s }
                    else
                        fail "unsupported system output"
                check (not vs || hasPos) "vertex shader missing SV_Position output"

            let finishIO () =
                returnCount <- returnCount + 1
                match killedSlot with
                | Some slot ->
                    let dead = mkVal Bool (fun v -> Instr.LoadLocal (v, Scalar Bool, slot))
                    code.Add (Instr.If (dead.Id, { Instrs = [ Instr.Discard ] }, { Instrs = [] }))
                | None -> ()
                if depthDeclared then
                    code.Add (Instr.StoreBuiltin (Builtin.FragDepth, (bitcast F32 (getReg RegFile.RDepth 0 0)).Id))
                for s in targets do
                    let comps = lanesOf s.Mask |> List.map (fun i -> bitcast s.Kind (getReg RegFile.ROutput s.Register i))
                    let id = compose s.Kind comps
                    if s.SystemValue = 1 then code.Add (Instr.StoreBuiltin (Builtin.Position, id))
                    else code.Add (Instr.StoreOutput (s.Register, id))

            // ---- Operand Read / Write ---------------------------------------

            let readSource (kind: ScalarTy) (r: Operand) (lane: int) : SsaVal =
                let natural =
                    match r.File with
                    | RegFile.RImm ->
                        let wOff = if opWidth r = 1 then 0 else 4 * lane
                        literal kind (readU32LE bytes (r.Literal + wOff))
                    | RegFile.RConstant ->
                        check (r.Index >= 0 && r.Index < 14 && cbRows.[r.Index] > 0) "undeclared constant buffer"
                        let loadAt (offVal: SsaVal) =
                            mkVal kind (fun v -> Instr.LoadUniformOffset (v, Scalar kind, 0, constantBinding r.Index, offVal.Id))
                        let ch = opChannel r lane
                        check (ch >= 0 && ch < 4) "invalid constant buffer swizzle"
                        let chBytes = 4 * ch
                        match r.Relative with
                        | NoRel ->
                            check (r.Row >= 0 && r.Row < cbRows.[r.Index]) "constant buffer row out of range"
                            loadAt (u32Lit (uint32 (16 * r.Row + chBytes)))
                        | RelReg (rf, ri, rc) ->
                            check cbDynamic.[r.Index] "relative indexing on non-dynamic constant buffer"
                            let offset = getReg rf ri rc |> bitcast U32
                            let row = if r.Row = 0 then offset else bin BinOp.Add offset (u32Lit (uint32 r.Row))
                            let valid = bin BinOp.Lt row (u32Lit (uint32 cbRows.[r.Index]))
                            let safeRow = selectVal valid row (u32Lit 0u)
                            let addr = bin BinOp.Mul safeRow (u32Lit 16u)
                            let fullAddr = if chBytes = 0 then addr else bin BinOp.Add addr (u32Lit (uint32 chBytes))
                            let data = loadAt fullAddr
                            selectVal valid data (literal kind 0u)
                    | RegFile.RFlat when opWidth r = 1 ->
                        getReg RegFile.RFlat 0 0 |> bitcast kind
                    | RegFile.RTemp | RegFile.RInput | RegFile.RThread | RegFile.RGroup | RegFile.RLocal ->
                        let ch = opChannel r lane
                        check (ch >= 0 && ch < 4) "invalid source register swizzle"
                        getReg r.File r.Index ch |> bitcast kind
                    | _ ->
                        fail "invalid ALU source register file"
                        literal kind 0u
                check (r.Modifier = 0 || kind = F32 || (kind = I32 && r.Modifier = 1)) "invalid source modifier"
                let absVal = if r.Modifier >= 2 then unary kind UnOp.Abs natural else natural
                if (r.Modifier &&& 1) = 1 then unary kind UnOp.Neg absVal else absVal

            let validateDest (d: Operand) =
                let ok =
                    opDest d
                    && match d.File with
                       | RegFile.RTemp -> d.Index >= 0 && d.Index < temps
                       | RegFile.ROutput -> d.Index >= 0 && d.Index < 32 && (outputMasks.[d.Index] &&& opMask d) = opMask d
                       | RegFile.RDepth -> depthDeclared
                       | _ -> false
                check ok "invalid destination register or write mask"

            let readDest () : Operand =
                let d = operand ()
                validateDest d
                d

            let assignDest (d: Operand) (evalLane: int -> SsaVal) =
                let mask = opMask d
                let vals = lanesOf mask |> List.map (fun i -> (i, evalLane i))
                for (i, v) in vals do
                    putReg d.File d.Index i v

            // ---- ALU Helpers ------------------------------------------------

            let saturateVal (x: SsaVal) : SsaVal =
                check (x.Kind = F32) "saturate on non-float result"
                let zero = f32Lit 0u
                let one = f32Lit 0x3F800000u
                selectVal (bin BinOp.Ge x zero) (bin BinOp.Min x one) zero

            let floatToIntClamped (isSigned: bool) (x: SsaVal) : SsaVal =
                let lo = f32Lit (if isSigned then 0xCF000000u else 0u)
                let hi = f32Lit (if isSigned then 0x4F000000u else 0x4F800000u)
                let fallback = if isSigned then selectVal (bin BinOp.Eq x x) lo (f32Lit 0u) else lo
                let bounded = selectVal (bin BinOp.Ge x lo) x fallback
                let overflow = bin BinOp.Ge bounded hi
                let safe = selectVal overflow (f32Lit 0u) bounded
                if isSigned then selectVal overflow (literal I32 0x7FFFFFFFu) (unary I32 UnOp.FToI safe)
                else selectVal overflow (u32Lit 0xFFFFFFFFu) (unary U32 UnOp.FToU safe)

            let multiplyHigh (isSigned: bool) (x: SsaVal) (y: SsaVal) : SsaVal =
                let lo z = bin BinOp.And z (u32Lit 0xFFFFu)
                let hi z = bin BinOp.LShr z (u32Lit 16u)
                let a, b, c, d = lo x, hi x, lo y, hi y
                let t = bin BinOp.Add (bin BinOp.Mul b c) (hi (bin BinOp.Mul a c))
                let u = bin BinOp.Add (bin BinOp.Mul a d) (lo t)
                let high = bin BinOp.Add (bin BinOp.Mul b d) (bin BinOp.Add (hi t) (hi u))
                if not isSigned then high
                else
                    let corr v w = selectVal (bin BinOp.Ge v (u32Lit 0x80000000u)) w (u32Lit 0u)
                    bin BinOp.Sub (bin BinOp.Sub high (corr x y)) (corr y x)

            let lowerAlu (opcode: int) (sat: bool) =
                let isDual = (opcode = 38 || opcode = 77 || opcode = 78 || opcode = 81)
                let readOptDest allowNull =
                    let d = operand ()
                    if allowNull && d.File = RegFile.RNull then
                        check (opPlain d) "invalid null destination"
                    else
                        validateDest d
                    d
                let d1 = readOptDest isDual
                let d2 = if isDual then readOptDest true else d1
                let writeTo (target: Operand) (lane: int) (v: SsaVal) =
                    if target.File <> RegFile.RNull then
                        putReg target.File target.Index lane (if sat then saturateVal v else v)
                let active (target: Operand) (lane: int) : bool =
                    target.File <> RegFile.RNull && (opMask target &&& (1 <<< lane)) <> 0
                let unionMask =
                    (if d1.File <> RegFile.RNull then opMask d1 else 0)
                    ||| (if isDual && d2.File <> RegFile.RNull then opMask d2 else 0)
                let stageDual (evalLane: int -> 'T) (storeLane: int -> 'T -> unit) =
                    let items = lanesOf unionMask |> List.map (fun i -> (i, evalLane i))
                    for (i, v) in items do storeLane i v
                let assignOne (evalLane: int -> SsaVal) =
                    stageDual evalLane (writeTo d1)
                let a = operand ()
                let twoOp (kind: ScalarTy) (op: BinOp) =
                    let b = operand ()
                    assignOne (fun i ->
                        let res = bin op (readSource kind a i) (readSource kind b i)
                        if res.Kind = Bool then selectVal res (u32Lit 0xFFFFFFFFu) (u32Lit 0u) else res)
                let oneOp (srcKind: ScalarTy) (dstKind: ScalarTy) (op: UnOp) =
                    assignOne (fun i -> unary dstKind op (readSource srcKind a i))
                match opcode with
                | 0 -> twoOp F32 BinOp.Add
                | 1 -> twoOp U32 BinOp.And
                | 11 | 12 ->
                    check ps "derivative outside pixel shader"
                    assignOne (fun i ->
                        let x = readSource F32 a i
                        mkVal F32 (fun v -> if opcode = 11 then Instr.Dfdx (v, Scalar F32, x.Id) else Instr.Dfdy (v, Scalar F32, x.Id)))
                | 14 -> twoOp F32 BinOp.Div
                | 15 | 16 | 17 ->
                    let b = operand ()
                    let n = opcode - 13 // 2, 3, or 4
                    let mutable sum = bin BinOp.Mul (readSource F32 a 0) (readSource F32 b 0)
                    for i in 1 .. n - 1 do
                        sum <- bin BinOp.Add sum (bin BinOp.Mul (readSource F32 a i) (readSource F32 b i))
                    assignOne (fun _ -> sum)
                | 24 -> twoOp F32 BinOp.Eq
                | 25 -> oneOp F32 F32 UnOp.Exp2
                | 26 -> oneOp F32 F32 UnOp.Fract
                | 27 -> assignOne (fun i -> floatToIntClamped true (readSource F32 a i))
                | 28 -> assignOne (fun i -> floatToIntClamped false (readSource F32 a i))
                | 29 -> twoOp F32 BinOp.Ge
                | 30 -> twoOp I32 BinOp.Add
                | 32 -> twoOp I32 BinOp.Eq
                | 33 -> twoOp I32 BinOp.Ge
                | 34 -> twoOp I32 BinOp.Lt
                | 35 | 50 | 82 ->
                    let b = operand ()
                    let c = operand ()
                    let k = if opcode = 50 then F32 elif opcode = 35 then I32 else U32
                    assignOne (fun i -> bin BinOp.Add (bin BinOp.Mul (readSource k a i) (readSource k b i)) (readSource k c i))
                | 36 -> twoOp I32 BinOp.Max
                | 37 -> twoOp I32 BinOp.Min
                | 38 | 81 ->
                    let b = operand ()
                    let isSigned = (opcode = 38)
                    let readMul r i = if isSigned then bitcast U32 (readSource I32 r i) else readSource U32 r i
                    stageDual (fun i -> (readMul a i, readMul b i)) (fun i (x, y) ->
                        if active d1 i then writeTo d1 i (multiplyHigh isSigned x y)
                        if active d2 i then writeTo d2 i (bin BinOp.Mul x y))
                | 78 ->
                    let b = operand ()
                    stageDual (fun i -> (readSource U32 a i, readSource U32 b i)) (fun i (x, y) ->
                        let z = bin BinOp.Eq y (u32Lit 0u)
                        let safeDiv = selectVal z (u32Lit 1u) y
                        if active d1 i then writeTo d1 i (selectVal z (u32Lit 0xFFFFFFFFu) (bin BinOp.Div x safeDiv))
                        if active d2 i then writeTo d2 i (selectVal z (u32Lit 0xFFFFFFFFu) (bin BinOp.Rem x safeDiv)))
                | 39 -> twoOp I32 BinOp.Ne
                | 40 -> oneOp I32 I32 UnOp.Neg
                | 41 | 42 | 85 ->
                    let b = operand ()
                    let op = if opcode = 42 then BinOp.AShr elif opcode = 41 then BinOp.Shl else BinOp.LShr
                    assignOne (fun i ->
                        let x = readSource U32 a i
                        let sh = bin BinOp.And (readSource U32 b i) (u32Lit 31u)
                        if opcode = 42 then bin op (bitcast I32 x) (bitcast I32 sh) else bin op x sh)
                | 43 -> oneOp I32 F32 UnOp.IToF
                | 47 -> oneOp F32 F32 UnOp.Log2
                | 49 -> twoOp F32 BinOp.Lt
                | 51 | 52 ->
                    let b = operand ()
                    let op = if opcode = 51 then BinOp.Min else BinOp.Max
                    assignOne (fun i ->
                        let x = readSource F32 a i
                        let y = readSource F32 b i
                        selectVal (bin BinOp.Ne x x) y (selectVal (bin BinOp.Ne y y) x (bin op x y)))
                | 54 ->
                    assignOne (fun i ->
                        if not sat && a.Modifier = 0 && opWidth a = 2 && (a.File = RegFile.RTemp || a.File = RegFile.RInput) then
                            let ch = opChannel a i
                            getReg a.File a.Index ch
                        else
                            readSource F32 a i)
                | 55 ->
                    let b = operand ()
                    let c = operand ()
                    assignOne (fun i ->
                        let cond = bin BinOp.Ne (readSource U32 a i) (u32Lit 0u)
                        selectVal cond (readSource F32 b i) (readSource F32 c i))
                | 56 -> twoOp F32 BinOp.Mul
                | 57 -> twoOp F32 BinOp.Ne
                | 59 -> oneOp U32 U32 UnOp.BitNot
                | 60 -> twoOp U32 BinOp.Or
                | 64 -> oneOp F32 F32 UnOp.Round
                | 65 -> oneOp F32 F32 UnOp.Floor
                | 66 -> oneOp F32 F32 UnOp.Ceil
                | 67 -> oneOp F32 F32 UnOp.Trunc
                | 68 -> oneOp F32 F32 UnOp.Rsqrt
                | 75 -> oneOp F32 F32 UnOp.Sqrt
                | 77 ->
                    stageDual (fun i -> readSource F32 a i) (fun i x ->
                        if active d1 i then writeTo d1 i (unary F32 UnOp.Sin x)
                        if active d2 i then writeTo d2 i (unary F32 UnOp.Cos x))
                | 79 -> twoOp U32 BinOp.Lt
                | 80 -> twoOp U32 BinOp.Ge
                | 83 -> twoOp U32 BinOp.Max
                | 84 -> twoOp U32 BinOp.Min
                | 86 -> oneOp U32 F32 UnOp.UToF
                | 87 -> twoOp U32 BinOp.Xor
                | 129 -> oneOp F32 F32 UnOp.Rcp
                | _ -> fail (sprintf "unsupported DXBC ALU opcode %d" opcode)

            // ---- Texture Sampling & Fetch -----------------------------------

            let lowerSample (opcode: int) =
                let d = readDest ()
                let coord = operand ()
                let tex = operand ()
                let samp = operand ()
                check (tex.File = RegFile.RResource && tex.Index >= 0 && tex.Index < 128 && tex.Modifier = 0) "expected Texture2D resource"
                check (samp.File = RegFile.RSampler && samp.Index >= 0 && samp.Index < 16 && opPlain samp) "expected sampler register"
                let tb = resourceBinding tex.Index
                let sb = samplerBinding samp.Index
                check (viewKinds.[tb] = ViewKind.VTex2D) "undeclared Texture2D resource"
                check samplerDeclared.[samp.Index] "undeclared sampler"
                let uv = compose F32 [ readSource F32 coord 0; readSource F32 coord 1 ]
                let t4 = Vec (F32, 4)
                let resId =
                    if opcode = 69 then
                        check ps "sample with implicit LOD outside pixel shader"
                        emit (fun v -> Instr.SampleTextureWithSampler (v, t4, tb, sb, uv))
                    else
                        // sample_l (72) or sample_b (70) both take an extra scalar float operand
                        let lodOrBias = readSource F32 (operand ()) 0
                        emit (fun v -> Instr.SampleTextureLodWithSampler (v, t4, tb, sb, uv, lodOrBias.Id))
                assignDest d (fun i -> extract F32 resId (opChannel tex i))

            let lowerLd (du: int) (dv: int) =
                let d = readDest ()
                let coord = operand ()
                let tex = operand ()
                check (tex.File = RegFile.RResource && tex.Index >= 0 && tex.Index < 128 && tex.Modifier = 0) "expected Texture2D resource for ld"
                let tb = resourceBinding tex.Index
                check (viewKinds.[tb] = ViewKind.VTex2D) "undeclared Texture2D resource for ld"
                let shifted lane by =
                    let v = readSource I32 coord lane
                    if by = 0 then v else bin BinOp.Add v (literal I32 (uint32 by))
                let x = shifted 0 du
                let y = shifted 1 dv
                let mip = readSource I32 coord 3
                let zero = literal I32 0u
                let sz = emit (fun v -> Instr.TextureSize (v, Vec (I32, 2), tb, mip.Id))
                let inside p comp = bin BinOp.And (bin BinOp.Ge p zero) (bin BinOp.Lt p (extract I32 sz comp))
                let valid = bin BinOp.And (inside x 0) (inside y 1)
                let posVec = compose I32 [ selectVal valid x zero; selectVal valid y zero ]
                let texel = emit (fun v -> Instr.TexelFetch (v, Vec (F32, 4), tb, posVec, mip.Id))
                assignDest d (fun i -> selectVal valid (extract F32 texel (opChannel tex i)) (f32Lit 0u))

            // ---- Declarations & Ordinary Instructions -----------------------

            let lowerOrdinary (token: uint32) (opcode: int) (control: int) (isDecl: bool) =
                let mutable extended = (token >= 0x80000000u)
                let mutable extWord = if extended then readWord () else 0u
                let mutable du = 0
                let mutable dv = 0
                if extended && opcode = 45 && (extWord &&& 0x3Fu) = 1u then
                    let signed4 sh = (bits sh 15 extWord ^^^ 8) - 8
                    du <- signed4 9
                    dv <- signed4 13
                    extended <- extWord >= 0x80000000u
                    if extended then extWord <- readWord ()
                // Consume optional SM5 resource dimension + return-type extension words
                if extended then
                    if extWord >= 0x80000000u then
                        let _retType = readWord ()
                        ()
                if isDecl then
                    check (not executing) "declaration after executable instruction"
                    match opcode with
                    | 106 ->
                        check (not flagsSeen) "duplicate dcl_globalFlags"
                        flagsSeen <- true
                    | 104 ->
                        check (temps = -1 && control = 0) "invalid dcl_temps"
                        temps <- int (readWord ())
                        check (temps >= 0 && temps <= 4096) "invalid temp register count"
                    | 155 ->
                        check (cs && groupSize.IsNone && control = 0) "invalid dcl_thread_group"
                        let gx = int (readWord ())
                        let gy = int (readWord ())
                        let gz = int (readWord ())
                        check (gx > 0 && gy > 0 && gz > 0 && gx * gy * gz <= 1024) "invalid thread group dimensions"
                        groupSize <- Some (gx, gy, gz)
                    | 88 ->
                        // dcl_resource_texture2d
                        check (control = 3) "expected Texture2D resource dimension"
                        let r = declOperand ()
                        let retTok = readWord ()
                        check (retTok = 0x5555u) "expected float4 Texture2D return type"
                        let last =
                            if model = 0x51 then
                                check (readWord () = 0u) "non-zero register space"
                                r.Row
                            else r.Index
                        for i in r.Index .. last do
                            check (i >= 0 && i < 128) "texture slot out of range"
                            let b = resourceBinding i
                            check (viewKinds.[b] = ViewKind.VNone) "duplicate texture declaration"
                            viewKinds.[b] <- ViewKind.VTex2D
                            textures.Add { Binding = b; Name = "t" + string i }
                    | 89 ->
                        // dcl_constantbuffer
                        let r = declOperand ()
                        let rows = if model = 0x51 then int (readWord ()) else r.Row
                        let last =
                            if model = 0x51 then
                                check (readWord () = 0u) "non-zero register space"
                                r.Row
                            else r.Index
                        check (control <= 1 && r.File = RegFile.RConstant && rows > 0 && rows <= 4096) "invalid dcl_constantbuffer"
                        for i in r.Index .. last do
                            check (i >= 0 && i < 14 && cbRows.[i] < 0) "invalid or duplicate constant buffer"
                            cbRows.[i] <- rows
                            if control = 1 then cbDynamic.[i] <- true
                            uniforms.Add { Name = "b" + string i; Ty = Vec (F32, 4); Binding = constantBinding i; Set = 0 }
                    | 90 ->
                        // dcl_sampler
                        let r = declOperand ()
                        let last =
                            if model = 0x51 then
                                check (readWord () = 0u) "non-zero register space"
                                r.Row
                            else r.Index
                        check (control = 0 && r.File = RegFile.RSampler) "invalid dcl_sampler"
                        for i in r.Index .. last do
                            check (i >= 0 && i < 16 && not samplerDeclared.[i]) "invalid or duplicate sampler"
                            samplerDeclared.[i] <- true
                    | op when op >= 95 && op <= 103 ->
                        declareIO op (operand ())
                    | _ -> fail (sprintf "unsupported DXBC declaration opcode %d" opcode)
                else
                    match opcode with
                    | 58 -> () // nop
                    | 45 -> lowerLd du dv
                    | 69 | 70 | 72 -> lowerSample opcode
                    | _ ->
                        check (control = 0 || control = 4) "unsupported instruction control flags"
                        lowerAlu opcode (control = 4)

            // ---- Structured Control Flow Parser -----------------------------

            let readCondition (control: int) : ValueId =
                check (control = 0 || control = 128) "invalid branch condition control"
                let r = operand ()
                let op = if control = 0 then BinOp.Eq else BinOp.Ne
                (bin op (readSource U32 r 0) (u32Lit 0u)).Id

            let emptyBlock : Block = { Instrs = [] }

            let captureBlock (action: unit -> 'T) : Block * 'T =
                let parent = code
                code <- ResizeArray<Instr>()
                let res = action ()
                let lst =
                    let mutable acc = []
                    for i = code.Count - 1 downto 0 do
                        acc <- code.[i] :: acc
                    acc
                code <- parent
                { Instrs = lst }, res

            let rec parseBlock (depth: int) (loopExits: (bool[] option ref) option) : int =
                check (depth <= 64) "control flow nesting limit exceeded"
                let mutable stop = -1
                while err.IsNone && stop < 0 && pos < finish do
                    check (not returned) "instructions after top-level return"
                    let tok = readOpcode ()
                    if err.IsNone then
                        let opcode = bits 0 2047 tok
                        let control = bits 11 8191 tok
                        let isDecl = (opcode >= 88 && opcode <= 106) || (opcode >= 155 && opcode <= 162)
                        if not isDecl && not executing then
                            check (not cs || groupSize.IsSome) "missing dcl_thread_group"
                            initIO ()
                            executing <- true
                        match opcode with
                        | 18 | 21 | 22 ->
                            // else (18), endif (21), endloop (22)
                            stop <- opcode
                        | 62 ->
                            // ret
                            if defined.IsSome then
                                finishIO ()
                                if depth <> 0 then code.Add Instr.Return
                            defined <- None
                            if depth = 0 then returned <- true
                        | _ when defined.IsNone ->
                            fail "instruction after unconditional control transfer"
                        | 31 ->
                            // if_z / if_nz
                            let cond = readCondition control
                            finishInstr ()
                            promoteToLocals ()
                            let entryDef = cloneDefined defined
                            let yesBlk, marker = captureBlock (fun () -> parseBlock (depth + 1) loopExits)
                            let afterYes = defined
                            defined <- cloneDefined entryDef
                            let noBlk, endMarker =
                                if marker = 18 then captureBlock (fun () -> parseBlock (depth + 1) loopExits)
                                else emptyBlock, marker
                            check (endMarker = 21) "expected endif"
                            defined <- intersectDefined afterYes defined
                            code.Add (Instr.If (cond, yesBlk, noBlk))
                        | 48 ->
                            // loop
                            finishInstr ()
                            promoteToLocals ()
                            let breaks : bool[] option ref = ref None
                            let beforeRet = returnCount
                            let bodyBlk, marker = captureBlock (fun () -> parseBlock (depth + 1) (Some breaks))
                            check (marker = 22) "expected endloop"
                            check (breaks.Value.IsSome || returnCount <> beforeRet) "infinite loop without break or return"
                            defined <- breaks.Value
                            code.Add (Instr.Loop bodyBlk)
                        | 2 | 3 | 7 | 8 | 13 | 63 ->
                            // break (2), breakc (3), continue (7), continuec (8), discard (13), retc (63)
                            let isCond = (opcode <> 2 && opcode <> 7)
                            let cond = if isCond then readCondition control else -1
                            let emitTransfer () =
                                match opcode with
                                | 13 ->
                                    check ps "discard outside pixel shader"
                                    match killedSlot with
                                    | Some slot ->
                                        let yes = emit (fun v -> Instr.Const (v, Scalar Bool, CBool true))
                                        code.Add (Instr.StoreLocal (slot, yes))
                                    | None -> code.Add Instr.Discard
                                | 63 ->
                                    finishIO ()
                                    code.Add Instr.Return
                                | 2 | 3 ->
                                    match loopExits with
                                    | None -> fail "break outside loop"
                                    | Some bRef ->
                                        bRef.Value <- intersectDefined bRef.Value (cloneDefined defined)
                                        code.Add Instr.Break
                                | _ ->
                                    match loopExits with
                                    | None -> fail "continue outside loop"
                                    | Some _ -> code.Add Instr.Continue
                            if isCond then
                                let bodyBlk, () = captureBlock emitTransfer
                                code.Add (Instr.If (cond, bodyBlk, emptyBlock))
                            else
                                emitTransfer ()
                                defined <- None
                        | _ ->
                            lowerOrdinary tok opcode control isDecl
                        finishInstr ()
                stop

            let endStop = parseBlock 0 None
            check (endStop = -1) "unexpected control flow delimiter at top level"
            check returned "shader missing return instruction"
            match err with
            | Some e -> Error e
            | None ->
                let toList (ra: ResizeArray<'T>) =
                    let mutable acc = []
                    for i = ra.Count - 1 downto 0 do acc <- ra.[i] :: acc
                    acc
                let shaderStage =
                    match groupSize with
                    | Some sz -> Compute sz
                    | None -> if vs then Vertex else Fragment
                // Prepend allocations (in declaration order) before main instructions
                let bodyInstrs = (List.rev allocations) @ toList code
                let kernel : Kernel = {
                    Name = "main"
                    Stage = shaderStage
                    Inputs = toList inputs
                    Outputs = toList outputs
                    Uniforms = toList uniforms
                    Buffers = toList buffers
                    Textures = toList textures
                    Body = { Instrs = bodyInstrs }
                    NextId = nextId
                    SharedBytes = 0
                }
                match Validate.kernel kernel with
                | Error ve -> Error ("DXBC IR validation: " + ve)
                | Ok () ->
                    Ok { Kernel = kernel; Inputs = ins; Outputs = outs; ShaderModel = model }

/// Decode DXBC bytes directly to `rbt-gpu` Common IR `Gpu.Ir.Kernel`
/// (exact same signature as `rbt-gpu/src/Frontends/DxbcReader.fs`).
let decodeBytes (bytes: byte[]) : Result<Kernel, string> =
    match decode bytes with
    | Ok ds -> Ok ds.Kernel
    | Error e -> Error e
