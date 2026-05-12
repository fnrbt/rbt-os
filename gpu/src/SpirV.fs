module Gpu.SpirV

// SPIR-V backend.
//
// Emits a valid Vulkan 1.0 compute SPIR-V module for the same IR shapes
// AmdBackend.lowerKernel accepts (pointwise binary op on i32/f32 buffers).
// Validated against `spirv-val`; reference disassembly via `spirv-dis`.
//
// Output is the standard binary form: 5-word header (magic, version,
// generator, bound, schema) followed by a sequence of instructions, each
// prefixed by a (count<<16 | opcode) word.
//
// Why SPIR-V is the third backend (after AmdGcn3 and the stub IntelGen12):
// SPIR-V is the only target whose execution model fits **virtio-gpu+virgl** —
// the paravirtualised GPU that QEMU exposes when there is no real GPU
// passed through. virgl forwards Vulkan compute pipelines to the host's
// real GPU (or llvmpipe), so the same F# quotation can run under a
// virtio-gpu guest with no special hardware. AMD GCN3 + Intel Gen12 cover
// real-hardware (or our own emulated-hardware) paths; SPIR-V covers the
// paravirtualised path.

open Gpu.Ir

// --- SPIR-V opcode constants (compute-shader subset we need) ---------------

let private OpCapability = 17u
let private OpMemoryModel = 14u
let private OpEntryPoint = 15u
let private OpExecutionMode = 16u
let private OpTypeVoid = 19u
let private OpTypeInt = 21u
let private OpTypeFloat = 22u
let private OpTypeVector = 23u
let private OpTypeRuntimeArr = 29u
let private OpTypeStruct = 30u
let private OpTypePointer = 32u
let private OpTypeFunction = 33u
let private OpConstant = 43u
let private OpVariable = 59u
let private OpFunction = 54u
let private OpFunctionEnd = 56u
let private OpLabel = 248u
let private OpAccessChain = 65u
let private OpLoad = 61u
let private OpStore = 62u
let private OpIAdd = 128u
let private OpIMul = 132u
let private OpFAdd = 129u
let private OpFMul = 133u
let private OpReturn = 253u
let private OpDecorate = 71u
let private OpMemberDecorate = 72u

// --- enums -----------------------------------------------------------------

let private CapShader = 1u
let private MemLogical = 0u
let private MemGLSL450 = 1u
let private ExecGLCompute = 5u
let private ExecModeLocal = 17u
let private StorageInput = 1u
let private StorageUniform = 2u
let private BuiltInLocalId = 27u
let private DecBuiltIn = 11u
let private DecArrayStride = 6u
let private DecBufferBlock = 3u
let private DecOffset = 35u
let private DecBinding = 33u
let private DecDescriptorSet = 34u
let private FuncControlNone = 0u

// --- builder ---------------------------------------------------------------

type private Section = Capabilities | Annotations | TypesConsts | Functions

type private Builder() =
    let mutable nextId = 1u
    let capabilities = System.Collections.Generic.List<uint32>()
    let memoryModel  = System.Collections.Generic.List<uint32>()
    let entryPoint   = System.Collections.Generic.List<uint32>()
    let execModes    = System.Collections.Generic.List<uint32>()
    let annotations  = System.Collections.Generic.List<uint32>()
    let typesConsts  = System.Collections.Generic.List<uint32>()
    let functions    = System.Collections.Generic.List<uint32>()

    let typePool = System.Collections.Generic.Dictionary<string, uint32>()

    let writeInstr (target: System.Collections.Generic.List<uint32>)
                   (op: uint32) (words: uint32 seq) =
        let body = Seq.toArray words
        let len = 1 + body.Length
        target.Add((uint32 len <<< 16) ||| op)
        target.AddRange(body)

    member _.Fresh() : uint32 =
        let id = nextId
        nextId <- nextId + 1u
        id

    member _.Capability(c: uint32) =
        writeInstr capabilities OpCapability [c]

    member _.MemoryModel(addr: uint32, model: uint32) =
        writeInstr memoryModel OpMemoryModel [addr; model]

    member _.EntryPoint(model: uint32, fn: uint32, name: string, interfaceIds: uint32[]) =
        // Name is a NUL-terminated, 4-byte-padded literal string.
        let nameBytes =
            let bs = System.Text.Encoding.UTF8.GetBytes(name + "\x00")
            let padded = Array.zeroCreate ((bs.Length + 3) / 4 * 4)
            System.Buffer.BlockCopy(bs, 0, padded, 0, bs.Length)
            [| for i in 0 .. padded.Length / 4 - 1 ->
                 System.BitConverter.ToUInt32(padded, i * 4) |]
        let ws =
            seq {
                yield model
                yield fn
                yield! nameBytes
                yield! interfaceIds
            }
        writeInstr entryPoint OpEntryPoint ws

    member _.ExecutionMode(fn: uint32, mode: uint32, extra: uint32[]) =
        let ws = seq {
            yield fn
            yield mode
            yield! extra
        }
        writeInstr execModes OpExecutionMode ws

    member this.Decorate(target: uint32, dec: uint32, extra: uint32[]) =
        let ws = seq {
            yield target
            yield dec
            yield! extra
        }
        writeInstr annotations OpDecorate ws

    member this.MemberDecorate(structT: uint32, mem: uint32, dec: uint32, extra: uint32[]) =
        let ws = seq {
            yield structT
            yield mem
            yield dec
            yield! extra
        }
        writeInstr annotations OpMemberDecorate ws

    // -- typed factory helpers (pooled by structural key) --------------------

    member this.TypeVoid() =
        match typePool.TryGetValue "void" with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeVoid [id]
            typePool.["void"] <- id
            id

    member this.TypeInt(width: int, signed: bool) =
        let key = sprintf "i%d_%b" width signed
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeInt
                [id; uint32 width; (if signed then 1u else 0u)]
            typePool.[key] <- id
            id

    member this.TypeFloat(width: int) =
        let key = sprintf "f%d" width
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeFloat [id; uint32 width]
            typePool.[key] <- id
            id

    member this.TypeVector(elem: uint32, n: int) =
        let key = sprintf "v%d_%d" elem n
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeVector [id; elem; uint32 n]
            typePool.[key] <- id
            id

    member this.TypePointer(storage: uint32, pointee: uint32) =
        let key = sprintf "ptr_%d_%d" storage pointee
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypePointer [id; storage; pointee]
            typePool.[key] <- id
            id

    member this.TypeRuntimeArray(elem: uint32) =
        let key = sprintf "rarr_%d" elem
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeRuntimeArr [id; elem]
            typePool.[key] <- id
            id

    /// Each call returns a fresh struct id (so each buffer binding can have
    /// its own struct type, which simplifies decoration emission). Not pooled.
    member this.TypeStruct(members: uint32[]) =
        let id = this.Fresh()
        writeInstr typesConsts OpTypeStruct
            (seq { yield id; yield! members })
        id

    member this.TypeFunction(retT: uint32) =
        let key = sprintf "fn_%d" retT
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpTypeFunction [id; retT]
            typePool.[key] <- id
            id

    member this.Constant(ty: uint32, value: uint32) =
        let key = sprintf "k_%d_%d" ty value
        match typePool.TryGetValue key with
        | true, id -> id
        | _ ->
            let id = this.Fresh()
            writeInstr typesConsts OpConstant [ty; id; value]
            typePool.[key] <- id
            id

    member this.Variable(ptrTy: uint32, storage: uint32) =
        let id = this.Fresh()
        writeInstr typesConsts OpVariable [ptrTy; id; storage]
        id

    // -- function body emission ---------------------------------------------

    member _.Function(retT: uint32, fnT: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpFunction [retT; id; FuncControlNone; fnT]
        id

    member _.Label() : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpLabel [id]
        id

    member _.AccessChain(ptrTy: uint32, baseV: uint32, indices: uint32[]) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpAccessChain
            (seq { yield ptrTy; yield id; yield baseV; yield! indices })
        id

    member _.Load(ty: uint32, ptr: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpLoad [ty; id; ptr]
        id

    member _.Store(ptr: uint32, value: uint32) =
        writeInstr functions OpStore [ptr; value]

    member _.IAdd(ty: uint32, a: uint32, b: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpIAdd [ty; id; a; b]
        id

    member _.IMul(ty: uint32, a: uint32, b: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpIMul [ty; id; a; b]
        id

    member _.FAdd(ty: uint32, a: uint32, b: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpFAdd [ty; id; a; b]
        id

    member _.FMul(ty: uint32, a: uint32, b: uint32) : uint32 =
        let id =
            let v = nextId
            nextId <- nextId + 1u
            v
        writeInstr functions OpFMul [ty; id; a; b]
        id

    member _.Return() =
        writeInstr functions OpReturn []

    member _.FunctionEnd() =
        writeInstr functions OpFunctionEnd []

    member _.Build() : uint32 [] =
        // SPIR-V section order matters: layout-1.6 spec §2.4 Logical Layout
        // of a Module.
        let buf = System.Collections.Generic.List<uint32>()
        buf.Add(0x07230203u)            // magic
        buf.Add(0x00010000u)            // version 1.0
        buf.Add(0x00000017u)            // generator (arbitrary unregistered id)
        buf.Add(nextId)                  // bound = next free id
        buf.Add(0u)                      // schema
        buf.AddRange(capabilities)
        buf.AddRange(memoryModel)
        buf.AddRange(entryPoint)
        buf.AddRange(execModes)
        buf.AddRange(annotations)
        buf.AddRange(typesConsts)
        buf.AddRange(functions)
        buf.ToArray()

// --- emitter ---------------------------------------------------------------

/// Emit a SPIR-V module for an IR Kernel that fits the pointwise i32/f32
/// pattern AmdBackend.lowerKernel recognises. Returns Ok bytes (as uint32[])
/// or Error msg if the kernel doesn't match.
let emit (k: Kernel) : Result<uint32 [], string> =
    match Validate.kernel k with
    | Error e -> Error (sprintf "ir validation: %s" e)
    | Ok () ->

    let lx, ly, lz =
        match k.Stage with
        | Compute (x, y, z) -> x, y, z
        | _ -> 1, 1, 1

    let buffers = k.Buffers
    if buffers |> List.isEmpty then Error "SpirV.emit: kernel has no buffers"
    else

    let elemSty =
        match buffers.[0].ElementTy with
        | Scalar I32 -> Ok I32
        | Scalar U32 -> Ok U32
        | Scalar F32 -> Ok F32
        | t          -> Error (sprintf "SpirV.emit: unsupported elem type %A" t)
    match elemSty with
    | Error e -> Error e
    | Ok sty ->

    if not (buffers |> List.forall (fun b -> b.ElementTy = Scalar sty)) then
        Error "SpirV.emit: all buffers must share the same scalar type"
    else

    let b = Builder()
    b.Capability(CapShader)
    b.MemoryModel(MemLogical, MemGLSL450)

    // Types we'll need throughout.
    let tVoid    = b.TypeVoid()
    let tFn      = b.TypeFunction(tVoid)
    let tUint    = b.TypeInt(32, false)
    let tInt     = b.TypeInt(32, true)
    let tFloat   = b.TypeFloat(32)
    let tElem =
        match sty with
        | I32 -> tInt
        | U32 -> tUint
        | F32 -> tFloat
        | _   -> failwith "unreachable"
    let tV3Uint  = b.TypeVector(tUint, 3)
    let tPtrInV3 = b.TypePointer(StorageInput, tV3Uint)
    let tPtrInUi = b.TypePointer(StorageInput, tUint)
    let tPtrUnEl = b.TypePointer(StorageUniform, tElem)
    let tRArr    = b.TypeRuntimeArray(tElem)

    // Decorate the runtime array stride.
    b.Decorate(tRArr, DecArrayStride, [|4u|])

    // gl_LocalInvocationID input variable.
    let vLocalId = b.Variable(tPtrInV3, StorageInput)
    b.Decorate(vLocalId, DecBuiltIn, [|BuiltInLocalId|])

    // One BufferBlock struct + variable per buffer binding.
    let bufVars =
        buffers
        |> List.map (fun bf ->
            let s = b.TypeStruct [| tRArr |]
            b.Decorate(s, DecBufferBlock, [||])
            b.MemberDecorate(s, 0u, DecOffset, [|0u|])
            let tPtrS = b.TypePointer(StorageUniform, s)
            let v = b.Variable(tPtrS, StorageUniform)
            b.Decorate(v, DecDescriptorSet, [|0u|])
            b.Decorate(v, DecBinding, [|uint32 bf.Binding|])
            bf.Binding, v)
        |> Map.ofList

    let kUint0 = b.Constant(tUint, 0u)
    let kInt0  = b.Constant(tInt,  0u)

    // Function "main": single basic block.
    let mainId = b.Function(tVoid, tFn)
    let _ = b.Label()

    // tid = gl_LocalInvocationID.x  (uint)
    let pTid = b.AccessChain(tPtrInUi, vLocalId, [|kUint0|])
    let tid  = b.Load(tUint, pTid)

    // Walk the IR body. We exploit the canonical pointwise shape (same as
    // AmdBackend pattern matcher) — element index == tid; byte offset
    // becomes an element index via division by element size (which is
    // statically known).
    //
    // For now: detect the LoadBuffer/Bin/StoreBuffer triple and emit the
    // equivalent SPIR-V. We do not try to faithfully translate every IR
    // op — that grows alongside the AmdBackend coverage.
    let body = k.Body.Instrs
    let isLoadFromBinding (bi: int) =
        function Instr.LoadBuffer(_, _, b', _) -> b' = bi | _ -> false
    let isStoreToBinding (bi: int) =
        function Instr.StoreBuffer(b', _, _) -> b' = bi | _ -> false

    // Find the loaded values for bindings 0 and 1 (by IR order; mirrors
    // the pointwise frontend output).
    let loads0 = body |> List.filter (isLoadFromBinding 0)
    let loads1 = body |> List.filter (isLoadFromBinding 1)
    let stores2 = body |> List.filter (isStoreToBinding 2)
    if List.length loads0 <> 1 || List.length loads1 <> 1 || List.length stores2 <> 1 then
        Error "SpirV.emit: kernel doesn't match pointwise pattern"
    else

    // The store's value is produced by a Bin op (Add or Mul).
    let storeVal =
        match stores2 with
        | [Instr.StoreBuffer(_, _, v)] -> v
        | _ -> failwith "unreachable"
    let binOp, _, _ =
        match body |> List.tryFind (function
                                    | Instr.Bin(v, _, _, _, _) when v = storeVal -> true
                                    | _ -> false) with
        | Some (Instr.Bin(_, _, op, x, y)) -> op, x, y
        | _ -> failwith "SpirV.emit: cannot find producing Bin"

    let _ = binOp     // suppress warning until we use it below

    // For all three buffers: tid → AccessChain → Load (or Store).
    let load (bind: int) : uint32 =
        let v = bufVars.[bind]
        let p = b.AccessChain(tPtrUnEl, v, [|kInt0; tid|])
        b.Load(tElem, p)
    let av = load 0
    let bv = load 1
    let result =
        match sty, binOp with
        | I32, BinOp.Add | U32, BinOp.Add -> b.IAdd(tElem, av, bv)
        | I32, BinOp.Mul | U32, BinOp.Mul -> b.IMul(tElem, av, bv)
        | F32, BinOp.Add                  -> b.FAdd(tElem, av, bv)
        | F32, BinOp.Mul                  -> b.FMul(tElem, av, bv)
        | _ -> failwithf "SpirV.emit: unsupported binop %A on %A" binOp sty
    let pC = b.AccessChain(tPtrUnEl, bufVars.[2], [|kInt0; tid|])
    b.Store(pC, result)
    b.Return()
    b.FunctionEnd()

    let _ = ly  // placeholder for y/z localsizes if needed later
    let _ = lz
    // EntryPoint must reference the function id we just allocated. The
    // builder emits EntryPoint into its own section; the order of sections
    // is fixed at build() time so we can call this *after* the function
    // body is emitted and it will still appear before TypesConsts /
    // Functions in the final module.
    b.EntryPoint(ExecGLCompute, mainId, "main", [|vLocalId|])
    b.ExecutionMode(mainId, ExecModeLocal, [|uint32 lx; uint32 ly; uint32 lz|])

    Ok (b.Build())
