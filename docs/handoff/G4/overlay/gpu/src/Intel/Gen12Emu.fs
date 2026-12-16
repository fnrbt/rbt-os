module Gpu.Intel.Gen12Emu

// Functional model of one Gen12 (Xe-LP, 8086:4680 class) EU thread group.
//
// Scope: what Mesa's brw compute kernels use on Gfx12.0 — SIMD8/16/32 ALU with
// full register regioning (direct, indirect, VxH), int8..int64/half/float
// types, flags/predication/cond-mods, accumulators (mul/mach/mac/addc/subb),
// extended math, structured control flow with per-channel masks, and the
// legacy dataport messages (HDC0/HDC1/HDC_RO: untyped/typed/A64/byte/dword
// scattered/oword block, atomics, fences), SLM, barriers and EOT.
//
// Execution model: instructions execute atomically in program order per
// thread; SWSB/scoreboard annotations are ignored (they only constrain
// timing on hardware; a correctly-synchronised Mesa kernel cannot observe
// the difference). Threads of a group are interleaved round-robin and only
// rendezvous at barriers.
//
// The model talks to memory only through IEuMemory (GPU virtual addresses;
// the caller does PPGTT). It is NativeAOT-safe: no reflection, no sprintf.

open System
open System.Collections.Generic
open System.Numerics
open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Decode

// ---------------------------------------------------------------------------
// Public interface (agreed with the GT model, track G3)
// ---------------------------------------------------------------------------

/// GPU-virtual memory as seen by the EU's data port. Return false when the
/// access faults (unmapped / not writable); the model then stops the group
/// with EuResult.Fault.
type IEuMemory =
    abstract Read: va: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract Write: va: uint64 * buf: byte[] * off: int * len: int -> bool

type EuFault = {
    /// Faulting GPU virtual address.
    Va: uint64
    IsWrite: bool
    /// Access size in bytes.
    Size: int
    /// Instruction address (GPU VA) of the faulting send/fetch.
    Ip: uint64
    /// Index of the thread within the group.
    Thread: int
    Message: string
}

type EuResult =
    /// All threads ended (EOT). Carries the number of EU instructions retired
    /// (summed over threads), for engine-time accounting.
    | Completed of instructions: int64
    | Fault of EuFault
    | Unsupported of ip: uint64 * message: string
    /// maxSteps exhausted, or every live thread is blocked forever (barrier
    /// that can never complete): a hung kernel.
    | StepLimit of instructions: int64

/// A send to a shared function the EU model does not implement itself
/// (sampler, render cache / render-target write, URB, pixel interpolator).
/// These are fixed-function units outside the EU; the GT model (fakegpu,
/// track G5) implements them behind IEuSharedFunctions.
type EuSharedSend = {
    Sfid: int
    Desc: uint32
    ExDesc: uint32
    /// Message payload: Mlen GRFs from src0, then ExMlen GRFs from src1 (32 bytes each).
    Payload: byte[]
    Mlen: int
    ExMlen: int
    /// Response length in GRFs (the handler returns Rlen*32 bytes, or null).
    Rlen: int
    Header: bool
    ExecSize: int
    ChanOffset: int
    /// Enabled lanes after dispatch / control-flow / predication masking
    /// (bit i = lane i of the instruction).
    ExecMask: uint32
    Eot: bool
    /// Index of the thread in the runThreadGroup array.
    Thread: int
    /// GPU VA of the send instruction.
    Ip: uint64
}

/// Raised by an IEuSharedFunctions handler: maps to EuResult.Unsupported.
exception EuSharedUnsupported of string
/// Raised by an IEuSharedFunctions handler: maps to EuResult.Fault.
exception EuSharedFault of va: uint64 * isWrite: bool * size: int * message: string

[<AllowNullLiteral>]
type IEuSharedFunctions =
    abstract Send: EuSharedSend -> byte[]

/// Everything the EU needs from the command streamer state for one walker.
/// Field names follow the Gen12 command/field names; offsets are bytes.
[<AllowNullLiteral>]
type EuState() =
    // STATE_BASE_ADDRESS
    member val GeneralStateBase = 0UL with get, set
    member val SurfaceStateBase = 0UL with get, set
    member val DynamicStateBase = 0UL with get, set
    member val InstructionBase = 0UL with get, set
    member val BindlessSurfaceStateBase = 0UL with get, set
    member val BindlessSamplerStateBase = 0UL with get, set
    // 3DSTATE_BINDING_TABLE_POOL_ALLOC (binding tables relative to the pool
    // when enabled, else to SurfaceStateBase)
    member val BindingTablePoolBase = 0UL with get, set
    member val BindingTablePoolEnabled = false with get, set
    // INTERFACE_DESCRIPTOR_DATA
    member val KernelStartOffset = 0UL with get, set
    member val BindingTablePointer = 0u with get, set
    member val SamplerStatePointer = 0u with get, set
    member val SharedLocalMemorySize = 0 with get, set
    member val NumberOfThreadsInGpgpuThreadGroup = 0 with get, set
    member val CrossThreadConstantDataReadLength = 0 with get, set
    member val ConstantUrbEntryReadLength = 0 with get, set
    member val BarrierEnable = false with get, set
    // MEDIA_VFE_STATE
    /// Scratch Space Base Pointer (offset from GeneralStateBase).
    member val ScratchSpaceBasePointer = 0UL with get, set
    /// Per Thread Scratch Space, encoded: 1KB << n.
    member val PerThreadScratchSpace = 0 with get, set
    // GPGPU_WALKER
    /// SIMD Size: 8, 16 or 32.
    member val SimdWidth = 16 with get, set
    /// Strict software-scoreboard checking (off by default): every GRF read
    /// or write that races an in-flight write (or, for writes, an in-flight
    /// read) without the SWSB RegDist / SBID dependency the hardware needs
    /// stops the group with EuResult.Fault (Va = 0, Message "SWSB hazard:
    /// ..."). Gfx12 hardware does not interlock these; this is how a kernel
    /// would silently read stale data on silicon. The dependency model is
    /// Mesa's (brw_lower_scoreboard.cpp), evaluated on the executed path; see
    /// Group.SwsbCheck.
    member val StrictSwsb = false with get, set
    /// Device generation: Gfx12.0 (gfx12, default) or Gfx12.5 (gfx125: DG2
    /// compaction tables, LSC messages, per-pipe SWSB, EOT via the gateway).
    member val Dev : DevInfo = gfx12 with get, set
    /// Correctly rounded extended math instead of the hardware's documented
    /// precision (see Gen12Math). Debugging only: kernels must be correct
    /// under the default (approximate) model to be correct on silicon.
    member val ExactMath = false with get, set
    /// Fixed-function units reached by send (sampler, RT write, URB, PI);
    /// null = only the EU-internal shared functions (dataport, gateway, TS).
    member val SharedFunctions : IEuSharedFunctions = null with get, set
    /// Per-thread pixel (dispatch) masks for sr0.2, indexed like the
    /// runThreadGroup thread array; null = the thread's ChannelMask. Pixel
    /// shaders execute on the vector mask (sr0.3 = ChannelMask) while
    /// helper-invocation / discard logic reads the real pixel mask here.
    member val PixelMasks : uint32[] = null with get, set
    member this.PerThreadScratchBytes = 1024 <<< this.PerThreadScratchSpace

/// Initial state of one hardware thread: its GRF payload (128 x 32 bytes,
/// see Gen12Payload.computeThreadGrf) and the dispatch channel mask.
type EuThreadInit = { Grf: byte[]; ChannelMask: uint32 }

// ---------------------------------------------------------------------------
// Internals
// ---------------------------------------------------------------------------

exception private FaultExn of EuFault
exception private UnsupportedExn of string

let private unsupported (msg: string) : 'a = raise (UnsupportedExn msg)

let private OP_ADD = Ops.idx "add"
let private OP_ADDC = Ops.idx "addc"
let private OP_SUBB = Ops.idx "subb"
let private OP_MUL = Ops.idx "mul"
let private OP_MAC = Ops.idx "mac"
let private OP_MACH = Ops.idx "mach"
let private OP_MAD = Ops.idx "mad"
let private OP_LRP = Ops.idx "lrp"
let private OP_AND = Ops.idx "and"
let private OP_OR = Ops.idx "or"
let private OP_XOR = Ops.idx "xor"
let private OP_NOT = Ops.idx "not"
let private OP_SHL = Ops.idx "shl"
let private OP_SHR = Ops.idx "shr"
let private OP_ASR = Ops.idx "asr"
let private OP_ROL = Ops.idx "rol"
let private OP_ROR = Ops.idx "ror"
let private OP_SEL = Ops.idx "sel"
let private OP_CSEL = Ops.idx "csel"
let private OP_CMP = Ops.idx "cmp"
let private OP_FRC = Ops.idx "frc"
let private OP_RNDD = Ops.idx "rndd"
let private OP_RNDU = Ops.idx "rndu"
let private OP_RNDE = Ops.idx "rnde"
let private OP_RNDZ = Ops.idx "rndz"
let private OP_LZD = Ops.idx "lzd"
let private OP_FBH = Ops.idx "fbh"
let private OP_FBL = Ops.idx "fbl"
let private OP_CBIT = Ops.idx "cbit"
let private OP_BFREV = Ops.idx "bfrev"
let private OP_BFE = Ops.idx "bfe"
let private OP_BFI1 = Ops.idx "bfi1"
let private OP_BFI2 = Ops.idx "bfi2"
let private OP_AVG = Ops.idx "avg"
let private OP_ADD3 = Ops.idx "add3"
let private OP_DP4A = Ops.idx "dp4a"
let private OP_BFN = Ops.idx "bfn"

let private flushDenorm32 (x: float32) =
    let b = BitConverter.SingleToInt32Bits x
    if b &&& 0x7F800000 = 0 && b &&& 0x007FFFFF <> 0 then BitConverter.Int32BitsToSingle(b &&& 0x80000000)
    else x

let private vfToFloat (b: int) : float32 =
    let e = (b >>> 4) &&& 7
    let m = b &&& 0xF
    let mag = if e = 0 && m = 0 then 0.0f else (1.0f + float32 m / 16.0f) * MathF.Pow(2.0f, float32 (e - 3))
    if b &&& 0x80 <> 0 then -mag else mag

let private signExtend (bits: int) (v: uint64) : int64 =
    if bits >= 64 then int64 v else (int64 (v <<< (64 - bits))) >>> (64 - bits)

/// Convert a float to an integer type with the hardware's saturating
/// round-toward-zero semantics (NaN -> 0).
let private floatToInt (t: int) (f: float) : uint64 =
    if Double.IsNaN f then 0UL
    else
        let f = Math.Truncate f
        match t with
        | Ty.UB -> uint64 (Math.Clamp(f, 0.0, 255.0))
        | Ty.B -> uint64 (int64 (Math.Clamp(f, -128.0, 127.0)))
        | Ty.UW -> uint64 (Math.Clamp(f, 0.0, 65535.0))
        | Ty.W -> uint64 (int64 (Math.Clamp(f, -32768.0, 32767.0)))
        | Ty.UD -> uint64 (Math.Clamp(f, 0.0, 4294967295.0))
        | Ty.D -> uint64 (int64 (Math.Clamp(f, -2147483648.0, 2147483647.0)))
        | Ty.UQ -> if f <= 0.0 then 0UL elif f >= 18446744073709551615.0 then UInt64.MaxValue else uint64 f
        | Ty.Q -> if f <= -9223372036854775808.0 then uint64 Int64.MinValue elif f >= 9223372036854775807.0 then uint64 Int64.MaxValue else uint64 (int64 f)
        | _ -> 0UL

let private intRange (t: int) : int64 * int64 =
    match t with
    | Ty.UB -> (0L, 255L) | Ty.B -> (-128L, 127L)
    | Ty.UW -> (0L, 65535L) | Ty.W -> (-32768L, 32767L)
    | Ty.UD -> (0L, 4294967295L) | Ty.D -> (-2147483648L, 2147483647L)
    | Ty.Q -> (Int64.MinValue, Int64.MaxValue)
    | _ -> (0L, Int64.MaxValue)

// Surface formats we model for typed access (ISL numbering).
module private Fmt =
    let R32G32B32A32_FLOAT = 0
    let R32G32B32A32_SINT = 1
    let R32G32B32A32_UINT = 2
    let R16G16B16A16_FLOAT = 132
    let R32G32_FLOAT = 133
    let R32G32_SINT = 134
    let R32G32_UINT = 135
    let R8G8B8A8_UNORM = 199
    let R8G8B8A8_UINT = 203
    let R32_SINT = 214
    let R32_UINT = 215
    let R32_FLOAT = 216
    let R16_UINT = 269
    let R16_FLOAT = 270
    let R8_UINT = 323
    let RAW = 511

/// Parsed RENDER_SURFACE_STATE (Gen12).
type private Surface = {
    Type: int            // 0 1D, 1 2D, 2 3D, 3 CUBE, 4 BUFFER, 7 NULL
    Format: int
    Tile: int            // 0 linear, 2 X, 3 Y
    Width: int
    Height: int
    Depth: int
    Pitch: int
    QPitch: int
    Base: uint64
    /// For BUFFER: number of entries.
    BufferEntries: uint64
}

let private formatInfo (f: int) : (int * int) =
    // (bytes per element, number of components)
    if f = Fmt.R32G32B32A32_FLOAT || f = Fmt.R32G32B32A32_SINT || f = Fmt.R32G32B32A32_UINT then (16, 4)
    elif f = Fmt.R16G16B16A16_FLOAT then (8, 4)
    elif f = Fmt.R32G32_FLOAT || f = Fmt.R32G32_SINT || f = Fmt.R32G32_UINT then (8, 2)
    elif f = Fmt.R8G8B8A8_UNORM || f = Fmt.R8G8B8A8_UINT then (4, 4)
    elif f = Fmt.R32_SINT || f = Fmt.R32_UINT || f = Fmt.R32_FLOAT then (4, 1)
    elif f = Fmt.R16_UINT || f = Fmt.R16_FLOAT then (2, 1)
    elif f = Fmt.R8_UINT || f = Fmt.RAW then (1, 1)
    else (0, 0)

let private formatIsFloat (f: int) =
    f = Fmt.R32G32B32A32_FLOAT || f = Fmt.R16G16B16A16_FLOAT || f = Fmt.R32G32_FLOAT
    || f = Fmt.R8G8B8A8_UNORM || f = Fmt.R32_FLOAT || f = Fmt.R16_FLOAT

type private CachedInst = { Inst: Inst; Size: int }

/// Instruction cache keyed by GPU VA. Cleared by invalidateICache and when
/// InstructionBase changes.
let private icache = Dictionary<uint64, CachedInst>()
let mutable private icacheBase = UInt64.MaxValue

/// Drop decoded instructions (PIPE_CONTROL instruction-cache invalidate,
/// STATE_BASE_ADDRESS InstructionBase change).
let invalidateICache () = icache.Clear()
/// Device the cached decodes were made for (compaction differs by Verx10).
let mutable private icacheDev = 0

/// Debug hook called before each executed instruction (thread, ip, inst).
let mutable traceHook : Action<int, uint64, Inst> = null

/// Debug hook to read a thread's GRF after each instruction (thread, grf).
let mutable grfHook : Action<int, byte[]> = null

/// Scoreboarded registers: GRF r0..r127, then acc0..acc9 as 128..137, then
/// (Gfx12.5) flag registers f0, f1 as 138, 139.
[<Literal>]
let private SwsbRegs = 140

/// Per-thread software-scoreboard state for strict SWSB checking.
type private SwsbState() =
    /// Ordered address of the next in-order instruction (in-order
    /// instructions issued so far on this thread).
    member val Jp = 0L with get, set
    /// Every in-order instruction with ordered address <= DoneUpTo has
    /// completed (established by RegDist waits).
    member val DoneUpTo = -1L with get, set
    /// Last writer per GRF: 0 none, 1 in-order (WJp), 2 out-of-order (WTok/WSeq).
    member val WKind : byte[] = Array.zeroCreate SwsbRegs
    member val WJp : int64[] = Array.zeroCreate SwsbRegs
    member val WTok : int[] = Array.zeroCreate SwsbRegs
    member val WSeq : int64[] = Array.zeroCreate SwsbRegs
    member val WIp : uint64[] = Array.zeroCreate SwsbRegs
    /// Latest in-order reader per GRF (WaR against out-of-order writers).
    member val RJp : int64[] = Array.create SwsbRegs Int64.MinValue
    /// In-flight out-of-order readers per GRF: (token, seq, ip).
    member val RUnord : List<struct (int * int64 * uint64)>[] = Array.init SwsbRegs (fun _ -> List())
    /// SBID tokens: sequence number of the op that last set each, and its
    /// resolved state.
    member val TokSeq : int64[] = Array.zeroCreate 16
    member val TokSrcDone : bool[] = Array.create 16 true
    member val TokDstDone : bool[] = Array.create 16 true
    member val NextSeq = 1L with get, set
    // Gfx12.5 per-pipe state (index = Pipe - 1: float, int, long)
    member val PJp : int64[] = Array.zeroCreate 3
    member val PDone : int64[] = Array.create 3 -1L
    member val WPipe : int[] = Array.zeroCreate SwsbRegs
    member val PRJp : int64[][] = Array.init 3 (fun _ -> Array.create SwsbRegs Int64.MinValue)

[<AllowNullLiteral>]
type private Thread(index: int, init: EuThreadInit, startIp: uint64) =
    member val Sb = SwsbState()
    member val Index = index
    member val Grf : byte[] = (let g = Array.zeroCreate 4096 in Array.blit init.Grf 0 g 0 (min 4096 init.Grf.Length); g)
    /// ARF storage: 16 files x 128 bytes, indexed by (nr >> 4)*128 + (nr & 15)*32 + subnr.
    member val Arf : byte[] = Array.zeroCreate (16 * 128)
    /// Wide integer accumulator lanes (dword lanes of acc0..acc3).
    member val AccWide : Int128[] = Array.zeroCreate 32
    member val Dispatch = init.ChannelMask
    /// Per-channel control-flow state: active, or waiting for IP == Wait.
    member val Active : bool[] = Array.init 32 (fun c -> (init.ChannelMask >>> c) &&& 1u <> 0u)
    member val Wait : uint64[] = Array.zeroCreate 32
    member val Ip = startIp with get, set
    member val Done = false with get, set
    member val Instrs = 0L with get, set
    member val BarrierGen = -1 with get, set   // generation of the barrier this thread signalled
    member t.InitArf (pixelMask: uint32) =
        // sr0.0: EU/thread ids (thread index in the low bits), sr0.2: dispatch
        // mask, sr0.3: vector mask
        BitConverter.TryWriteBytes(Span<byte>(t.Arf, 7 * 128, 4), uint32 index) |> ignore
        BitConverter.TryWriteBytes(Span<byte>(t.Arf, 7 * 128 + 8, 4), pixelMask) |> ignore
        BitConverter.TryWriteBytes(Span<byte>(t.Arf, 7 * 128 + 12, 4), init.ChannelMask) |> ignore

type private Group(mem: IEuMemory, st: EuState, threads: Thread[]) =
    let slm : byte[] = Array.zeroCreate (max 0 st.SharedLocalMemorySize)
    let mutable barrierArrived = 0
    let mutable barrierGen = 0
    let barrierCount =
        if st.NumberOfThreadsInGpgpuThreadGroup > 0 then st.NumberOfThreadsInGpgpuThreadGroup else threads.Length
    let mutable cur : Thread = null
    let mutable curInst : Inst = null
    let mutable curIp = 0UL

    // --- memory -----------------------------------------------------------

    member _.Fault (va: uint64) (isWrite: bool) (size: int) (msg: string) : 'a =
        raise (FaultExn { Va = va; IsWrite = isWrite; Size = size; Ip = curIp; Thread = (if isNull cur then -1 else cur.Index); Message = msg })

    member g.MemRead (va: uint64) (buf: byte[]) (off: int) (len: int) =
        if not (mem.Read(va, buf, off, len)) then g.Fault va false len "read fault"

    member g.MemWrite (va: uint64) (buf: byte[]) (off: int) (len: int) =
        if not (mem.Write(va, buf, off, len)) then g.Fault va true len "write fault"

    member g.Read32 (va: uint64) : uint32 =
        let b = Array.zeroCreate 4
        g.MemRead va b 0 4
        BitConverter.ToUInt32(b, 0)

    // --- instruction fetch -------------------------------------------------

    member g.Fetch (ip: uint64) : CachedInst =
        if icacheDev <> st.Dev.Verx10 then
            icache.Clear()
            icacheDev <- st.Dev.Verx10
        match icache.TryGetValue ip with
        | true, c -> c
        | _ ->
            let b = Array.zeroCreate 16
            if not (mem.Read(ip, b, 0, 8)) then g.Fault ip false 8 "instruction fetch fault"
            let w0 = BitConverter.ToUInt64(b, 0)
            let (a, c, size) =
                if isCompact w0 then
                    let (a, c) = uncompactInst st.Dev w0
                    (a, c, 8)
                else
                    if not (mem.Read(ip + 8UL, b, 8, 8)) then g.Fault (ip + 8UL) false 8 "instruction fetch fault"
                    (w0, BitConverter.ToUInt64(b, 8), 16)
            let errs = List<string>()
            let inst = decodeInst st.Dev a c errs
            if errs.Count > 0 then unsupported ("undecodable instruction: " + errs.[0])
            let ci = { Inst = inst; Size = size }
            icache.[ip] <- ci
            ci

    // --- register file access ----------------------------------------------

    member _.RegBase (file: int) (nr: int) : struct (byte[] * int) =
        if file = File.Grf then
            if nr >= 128 then unsupported "GRF number out of range"
            struct (cur.Grf, nr * 32)
        else struct (cur.Arf, (nr >>> 4) * 128 + (nr &&& 15) * 32)

    member _.A0Word (sub: int) : int =
        int (BitConverter.ToUInt16(cur.Arf, 1 * 128 + 2 * sub))

    member g.SrcLoc (o: Operand) (i: int) (oneDim: bool) : struct (byte[] * int) =
        let size = Ty.sizeBytes o.Type
        let w = max 1 o.Width
        if o.Indirect then
            if o.VStride = VStrideOneDim then
                let a = g.A0Word (o.SubNr + i / w) + o.AddrImm
                struct (cur.Grf, a + (i % w) * o.HStride * size)
            else
                let a = g.A0Word o.SubNr + o.AddrImm
                struct (cur.Grf, a + ((i / w) * o.VStride + (i % w) * o.HStride) * size)
        else
            let struct (arr, b) = g.RegBase o.File o.Nr
            let inner = if oneDim then i * o.HStride * size else ((i / w) * o.VStride + (i % w) * o.HStride) * size
            struct (arr, b + o.SubNr + inner)

    member g.DstLoc (o: Operand) (i: int) : struct (byte[] * int) =
        let size = Ty.sizeBytes o.Type
        let h = max 1 o.HStride
        if o.Indirect then struct (cur.Grf, g.A0Word o.SubNr + o.AddrImm + i * h * size)
        else
            let struct (arr, b) = g.RegBase o.File o.Nr
            struct (arr, b + o.SubNr + i * h * size)

    static member RawRead (arr: byte[]) (off: int) (size: int) : uint64 =
        if off < 0 || off + size > arr.Length then unsupported "register access out of range"
        match size with
        | 1 -> uint64 arr.[off]
        | 2 -> uint64 (BitConverter.ToUInt16(arr, off))
        | 4 -> uint64 (BitConverter.ToUInt32(arr, off))
        | _ -> BitConverter.ToUInt64(arr, off)

    static member RawWrite (arr: byte[]) (off: int) (size: int) (v: uint64) =
        if off < 0 || off + size > arr.Length then unsupported "register access out of range"
        match size with
        | 1 -> arr.[off] <- byte v
        | 2 -> BitConverter.TryWriteBytes(Span<byte>(arr, off, 2), uint16 v) |> ignore
        | 4 -> BitConverter.TryWriteBytes(Span<byte>(arr, off, 4), uint32 v) |> ignore
        | _ -> BitConverter.TryWriteBytes(Span<byte>(arr, off, 8), v) |> ignore

    /// Raw bits of source element i (type o.Type), before modifiers.
    member g.SrcRaw (o: Operand) (i: int) (oneDim: bool) : uint64 =
        if o.File = File.Imm then
            match o.Type with
            | Ty.V -> uint64 (signExtend 4 ((o.Imm >>> (4 * (i % 8))) &&& 0xFUL))
            | Ty.UV -> (o.Imm >>> (4 * (i % 8))) &&& 0xFUL
            | Ty.VF -> uint64 (uint32 (BitConverter.SingleToInt32Bits(vfToFloat (int ((o.Imm >>> (8 * (i % 4))) &&& 0xFFUL)))))
            | t ->
                let bits = Ty.sizeBits t
                if bits >= 64 then o.Imm else o.Imm &&& ((1UL <<< bits) - 1UL)
        elif o.File = File.Arf && o.Nr = Arf.Null then 0UL
        elif o.File = File.Arf && (o.Nr &&& 0xF0) = Arf.Mask then
            // ce0: the thread's current channel enables (dispatch mask and
            // control-flow masks), independent of the reading instruction's
            // own NoMask/predicate.
            let mutable m = 0u
            for c in 0 .. 31 do
                if (cur.Dispatch >>> c) &&& 1u <> 0u && cur.Active.[c] then m <- m ||| (1u <<< c)
            uint64 m
        elif o.File = File.Arf && (o.Nr &&& 0xF0) = Arf.Timestamp then
            let struct (arr, off) = g.SrcLoc o i oneDim
            BitConverter.TryWriteBytes(Span<byte>(arr, (Arf.Timestamp >>> 4) * 128, 8), uint64 cur.Instrs) |> ignore
            Group.RawRead arr off (Ty.sizeBytes o.Type)
        else
            let struct (arr, off) = g.SrcLoc o i oneDim
            Group.RawRead arr off (Ty.sizeBytes o.Type)

    member val MaskBits = 0u with get, set
    member g.CurrentMaskBits () = g.MaskBits

    member _.Cr0 = BitConverter.ToUInt32(cur.Arf, 8 * 128)

    /// cr0.0[0]: ALT floating-point mode for F.
    member g.AltMode = g.Cr0 &&& 1u <> 0u

    member g.FloatFlush (t: int) =
        let cr0 = g.Cr0
        match t with
        | Ty.HF -> cr0 &&& (1u <<< 10) = 0u
        | Ty.F -> cr0 &&& (1u <<< 7) = 0u || cr0 &&& 1u <> 0u   // ALT always flushes
        | _ -> cr0 &&& (1u <<< 6) = 0u

    /// Element as a float (for float-domain ops), with source modifiers.
    member g.SrcF (o: Operand) (i: int) (oneDim: bool) : float32 =
        let raw = g.SrcRaw o i oneDim
        let t = if o.Type = Ty.VF then Ty.F else o.Type
        let v =
            match t with
            | Ty.F ->
                let f = BitConverter.Int32BitsToSingle(int (uint32 raw))
                let f = if g.FloatFlush Ty.F then flushDenorm32 f else f
                if g.AltMode then Gen12Math.altSrc f else f
            | Ty.HF -> float32 (BitConverter.UInt16BitsToHalf(uint16 raw))
            | Ty.DF -> float32 (BitConverter.Int64BitsToDouble(int64 raw))
            | _ ->
                if Ty.isSInt t then float32 (signExtend (Ty.sizeBits t) raw)
                elif t = Ty.UQ then float32 raw
                else float32 (int64 raw)
        let v = if o.Abs then MathF.Abs v else v
        if o.Negate then -v else v

    /// Element as a 64-bit integer (sign/zero extended per type), with
    /// source modifiers (`logic`: negate means bitwise NOT).
    member g.SrcI (o: Operand) (i: int) (oneDim: bool) (logic: bool) : int64 =
        let raw = g.SrcRaw o i oneDim
        let t = o.Type
        let v =
            if Ty.isFloat t || t = Ty.VF then
                match t with
                | Ty.HF -> int64 (float32 (BitConverter.UInt16BitsToHalf(uint16 raw)))
                | Ty.DF -> int64 (BitConverter.Int64BitsToDouble(int64 raw))
                | _ -> int64 (BitConverter.Int32BitsToSingle(int (uint32 raw)))
            elif Ty.isSInt t || t = Ty.V then signExtend (Ty.sizeBits (if t = Ty.V then Ty.W else t)) raw
            elif t = Ty.UV then int64 raw
            else int64 raw
        if logic then (if o.Negate then ~~~v else v)
        else
            let v = if o.Abs then abs v else v
            if o.Negate then -v else v

    member g.DstWriteRaw (o: Operand) (i: int) (v: uint64) =
        if o.File = File.Arf && o.Nr = Arf.Null then ()
        elif o.File = File.Arf && ((o.Nr &&& 0xF0) = Arf.State || (o.Nr &&& 0xF0) = Arf.Mask) then ()
        else
            let struct (arr, off) = g.DstLoc o i
            Group.RawWrite arr off (Ty.sizeBytes o.Type) v

    /// Write a float-domain result with saturation and type conversion.
    member g.DstF (o: Operand) (i: int) (sat: bool) (v: float32) =
        let v = if sat then (if Single.IsNaN v then 0.0f else MathF.Min(1.0f, MathF.Max(0.0f, v))) else v
        let bits =
            match o.Type with
            | Ty.F ->
                let v = if g.AltMode then Gen12Math.altDst v else v
                uint64 (uint32 (BitConverter.SingleToInt32Bits(if g.FloatFlush Ty.F then flushDenorm32 v else v)))
            | Ty.HF -> uint64 (BitConverter.HalfToUInt16Bits(Half.op_Explicit v))
            | Ty.DF -> uint64 (BitConverter.DoubleToInt64Bits(float v))
            | t -> floatToInt t (float v)
        g.DstWriteRaw o i bits

    /// Write an integer-domain result with saturation and type conversion.
    member g.DstI (o: Operand) (i: int) (sat: bool) (v: int64) =
        match o.Type with
        | Ty.F -> g.DstF o i false (float32 v)
        | Ty.HF -> g.DstF o i false (float32 v)
        | Ty.DF -> g.DstWriteRaw o i (uint64 (BitConverter.DoubleToInt64Bits(float v)))
        | t ->
            let v = if sat then (let (lo, hi) = intRange t in Math.Clamp(v, lo, hi)) else v
            g.DstWriteRaw o i (uint64 v)

    /// Result as it reads back from dst type (for cond-mod evaluation).
    static member TruncI (t: int) (v: int64) : int64 =
        if Ty.isSInt t then signExtend (Ty.sizeBits t) (uint64 v)
        elif Ty.isUInt t && Ty.sizeBits t < 64 then int64 (uint64 v &&& ((1UL <<< Ty.sizeBits t) - 1UL))
        else v

    // --- flags / predication -----------------------------------------------

    member _.FlagOff (nr: int) (sub: int) = 3 * 128 + nr * 32 + sub * 2

    member g.FlagReg (inst: Inst) : uint32 =
        let off = g.FlagOff inst.FlagNr inst.FlagSubNr
        // channels index the flag from the selected subregister upwards
        if off + 4 <= cur.Arf.Length then BitConverter.ToUInt32(cur.Arf, off) else uint32 (BitConverter.ToUInt16(cur.Arf, off))

    member g.SetFlagBit (inst: Inst) (ch: int) (v: bool) =
        let off = g.FlagOff inst.FlagNr inst.FlagSubNr + ch / 8
        if ch / 8 < (if inst.FlagSubNr = 0 then 4 else 2) then
            let m = 1uy <<< (ch % 8)
            cur.Arf.[off] <- (if v then cur.Arf.[off] ||| m else cur.Arf.[off] &&& ~~~m)

    member g.PredBit (inst: Inst) (flag: uint32) (ch: int) : bool =
        let bit c = (flag >>> c) &&& 1u <> 0u
        let group n all =
            let b = (ch / n) * n
            let mutable r = all
            for c in b .. b + n - 1 do
                if all then r <- r && bit c else r <- r || bit c
            r
        let p =
            match inst.PredControl with
            | 1 -> bit ch
            | 4 -> group 2 false | 5 -> group 2 true
            | 6 -> group 4 false | 7 -> group 4 true
            | 8 -> group 8 false | 9 -> group 8 true
            | 10 -> group 16 false | 11 -> group 16 true
            | 12 -> group 32 false | 13 -> group 32 true
            | _ -> unsupported "vertical (anyv/allv) predication"
        if inst.PredInv then not p else p

    /// Channel enables for inst. `usePred`: whether the predicate masks
    /// execution (false for sel, whose predicate selects instead).
    member g.ExecMask (inst: Inst) (usePred: bool) : uint32 =
        let flag = if inst.PredControl <> 0 then g.FlagReg inst else 0u
        let mutable m = 0u
        for i in 0 .. inst.ExecSize - 1 do
            let ch = inst.ChanOffset + i
            let en = inst.NoMask || (ch < 32 && (cur.Dispatch >>> ch) &&& 1u <> 0u && cur.Active.[ch])
            let en = en && (not usePred || inst.PredControl = 0 || g.PredBit inst flag ch)
            if en then m <- m ||| (1u <<< i)
        m

    member _.CondTrue (cmod: int) (isF: bool) (f: float32) (v: int64) : bool =
        if isF then
            match cmod with
            | Cond.Z -> f = 0.0f
            | Cond.NZ -> not (f = 0.0f)
            | Cond.G -> f > 0.0f
            | Cond.GE -> f >= 0.0f
            | Cond.L -> f < 0.0f
            | Cond.LE -> f <= 0.0f
            | Cond.U -> Single.IsNaN f
            | Cond.O -> Single.IsInfinity f
            | _ -> false
        else
            match cmod with
            | Cond.Z -> v = 0L
            | Cond.NZ -> v <> 0L
            | Cond.G -> v > 0L
            | Cond.GE -> v >= 0L
            | Cond.L -> v < 0L
            | Cond.LE -> v <= 0L
            | _ -> false

    member _.Compare (cmod: int) (isF: bool) (fa: float32) (fb: float32) (a: int64) (b: int64) (unsignedCmp: bool) : bool =
        if isF then
            match cmod with
            | Cond.Z -> fa = fb
            | Cond.NZ -> not (fa = fb)
            | Cond.G -> fa > fb
            | Cond.GE -> fa >= fb
            | Cond.L -> fa < fb
            | Cond.LE -> fa <= fb
            | Cond.U -> Single.IsNaN fa || Single.IsNaN fb
            | _ -> false
        elif unsignedCmp then
            let a = uint64 a
            let b = uint64 b
            match cmod with
            | Cond.Z -> a = b | Cond.NZ -> a <> b | Cond.G -> a > b | Cond.GE -> a >= b
            | Cond.L -> a < b | Cond.LE -> a <= b | _ -> false
        else
            match cmod with
            | Cond.Z -> a = b | Cond.NZ -> a <> b | Cond.G -> a > b | Cond.GE -> a >= b
            | Cond.L -> a < b | Cond.LE -> a <= b | _ -> false

    // --- accumulator -------------------------------------------------------

    member _.AccLane (o: Operand) (i: int) : int =
        // dword lane index for implicit/explicit accumulator access
        let size = max 4 (Ty.sizeBytes o.Type)
        ((o.Nr &&& 15) * 32 + o.SubNr) / 4 + i * (size / 4) * max 1 o.HStride

    member g.IsAcc (o: Operand) = o.File = File.Arf && (o.Nr &&& 0xF0) = Arf.Accumulator

    // --- ALU ---------------------------------------------------------------

    member g.ExecAlu (inst: Inst) =
        let op = inst.Op
        let fmt = Ops.format op
        let three = (fmt = Format.ThreeSrc)
        let ns = numSources inst
        let dst = inst.Dst
        let isSel = (op = OP_SEL || op = OP_CSEL)
        let mask = g.ExecMask inst (not isSel)
        g.MaskBits <- mask
        let flag = if inst.PredControl <> 0 then g.FlagReg inst else 0u
        let srcIsF k = let t = (inst.Src k).Type in Ty.isFloat t || t = Ty.VF
        let anyF =
            let mutable f = false
            for k in 0 .. ns - 1 do if srcIsF k then f <- true
            if op = Ops.MOV then srcIsF 0 else f
        if anyF then
            for k in 0 .. ns - 1 do
                if (inst.Src k).Type = Ty.DF then unsupported "double-precision ALU (Gfx12.0 has no DF)"
        let oneDim k = three && k = 2
        let logic = (op = OP_AND || op = OP_OR || op = OP_XOR || op = OP_NOT || op = OP_BFN)
        let cmod = inst.Cmod
        let writesFlag = cmod <> Cond.None && not isSel && op <> Ops.MATH
        let dstUnsigned = Ty.isUInt dst.Type
        // Phase 1 reads every source of every channel; phase 2 writes. (The
        // hardware reads operands before writing, so in-place widening such
        // as `mov (8) r4:ud r4:uw` must not see its own results.)
        let n = inst.ExecSize
        let aF : float32[] = Array.zeroCreate n
        let aI : int64[] = Array.zeroCreate n
        let aIsF : bool[] = Array.zeroCreate n
        let aFlag : int[] = Array.create n -1
        let aWide : Int128 voption[] = Array.create n ValueNone
        // NF (native float, the accumulator's 66-bit format) results of MAD
        let aNF : float voption[] = Array.create n ValueNone
        for i in 0 .. n - 1 do
            if (mask >>> i) &&& 1u <> 0u then
                let ch = inst.ChanOffset + i
                let sF k = g.SrcF (inst.Src k) i (oneDim k)
                let sI k = g.SrcI (inst.Src k) i (oneDim k) logic
                let mutable resF = 0.0f
                let mutable resI = 0L
                let mutable isF = anyF
                let mutable flagVal = None
                let mutable wide = ValueNone
                let isNF (o: Operand) = o.Type = Ty.NF
                if op = OP_MAD && (isNF dst || isNF inst.Src0 || isNF inst.Src1 || isNF inst.Src2) then
                    // plane-interpolation macro: acc0:nf = a + b*c keeps the
                    // unrounded sum (NF: 56-bit fraction; modelled as a double
                    // pair), a later mad rounds once to F
                    let rd (k: int) =
                        let o = inst.Src k
                        if isNF o then
                            let v = BitConverter.Int64BitsToDouble(int64 (g.SrcRaw o i (oneDim k)))
                            let v = if o.Abs then abs v else v
                            if o.Negate then -v else v
                        else float (sF k)
                    let struct (hi, lo) = Gen12Math.twoSum (rd 0) (rd 1 * rd 2)
                    isF <- true
                    resF <- Gen12Math.roundPairRne hi lo
                    if isNF dst then aNF.[i] <- ValueSome (hi + lo)
                elif op = Ops.MOV then
                    if anyF then resF <- sF 0 else resI <- sI 0
                elif op = Ops.MATH then
                    let mf = inst.MathFunc
                    if mf >= 11 && mf <= 13 then
                        // PRM (DG1 Vol 2a "math"): INT DIV is SIMD8 or
                        // narrower, without source modifiers, and cannot
                        // write two registers (no quotient+remainder form).
                        isF <- false
                        if mf = 11 then unsupported "math INT DIV quotient+remainder (two-register write) is not supported"
                        if inst.ExecSize > 8 then unsupported "math INT DIV wider than SIMD8"
                        if inst.Src0.Negate || inst.Src0.Abs || inst.Src1.Negate || inst.Src1.Abs then
                            unsupported "math INT DIV with source modifiers"
                        resI <- Gen12Math.intDiv mf (Ty.isSInt inst.Src0.Type) (sI 0) (sI 1)
                    else
                        isF <- true
                        let cr0 = g.Cr0
                        if (cr0 >>> 4) &&& 3u <> 0u then unsupported "math with a rounding mode other than RNE"
                        let alt = cr0 &&& 1u <> 0u
                        if alt && mf = 9 then unsupported "math FDIV in ALT mode"
                        if mf <> 1 && (mf < 2 || mf > 7) && mf <> 9 && mf <> 10 then unsupported "math function"
                        let b = if mf = 9 || mf = 10 then sF 1 else 0.0f
                        resF <- Gen12Math.math mf (sF 0) b alt (not st.ExactMath)
                elif isF then
                    let rm = int ((g.Cr0 >>> 4) &&& 3u)
                    if op = OP_ADD then resF <- Gen12Math.add rm (sF 0) (sF 1)
                    elif op = OP_MUL then resF <- Gen12Math.mul rm (sF 0) (sF 1)
                    elif op = OP_MAD then resF <- Gen12Math.mad rm (sF 1) (sF 2) (sF 0)
                    elif op = OP_LRP then (let a = sF 0 in resF <- a * sF 1 + (1.0f - a) * sF 2)
                    elif op = OP_MAC then
                        let accOp = Operand(File = File.Arf, Nr = Arf.Accumulator, Type = Ty.F, HStride = 1)
                        let struct (arr, off) = g.DstLoc accOp i
                        let acc = BitConverter.Int32BitsToSingle(int (uint32 (Group.RawRead arr off 4)))
                        resF <- acc + sF 0 * sF 1
                    elif op = OP_SEL then
                        let a = sF 0
                        let b = sF 1
                        if cmod = Cond.None then resF <- (if g.PredBit inst flag ch then a else b)
                        // cr0.0[11] IEEE MinMax: the result is the sNaN source (quieted)
                        elif g.Cr0 &&& (1u <<< 11) <> 0u && Gen12Math.isSNaN a then resF <- Gen12Math.quiet a
                        elif g.Cr0 &&& (1u <<< 11) <> 0u && Gen12Math.isSNaN b then resF <- Gen12Math.quiet b
                        elif Single.IsNaN a then resF <- b
                        elif Single.IsNaN b then resF <- a
                        else resF <- (if g.Compare cmod true a b 0L 0L false then a else b)
                    elif op = OP_CSEL then
                        resF <- (if g.CondTrue cmod true (sF 2) 0L then sF 0 else sF 1)
                    elif op = OP_CMP then
                        let r = g.Compare cmod true (sF 0) (sF 1) 0L 0L false
                        flagVal <- Some r
                        isF <- false
                        resI <- (if r then -1L else 0L)
                    elif op = OP_FRC then (let a = sF 0 in resF <- a - MathF.Floor a)
                    elif op = OP_RNDD then resF <- MathF.Floor (sF 0)
                    elif op = OP_RNDU then resF <- MathF.Ceiling (sF 0)
                    elif op = OP_RNDE then resF <- MathF.Round(sF 0, MidpointRounding.ToEven)
                    elif op = OP_RNDZ then resF <- MathF.Truncate (sF 0)
                    else unsupported ("float " + Ops.name op)
                else
                    let szBits =
                        let t = inst.Src0.Type
                        if Ty.sizeBits t = 64 || Ty.sizeBits dst.Type = 64 then 64 else 32
                    if op = OP_ADD then resI <- sI 0 + sI 1
                    elif op = OP_ADD3 then resI <- sI 0 + sI 1 + sI 2
                    elif op = OP_AVG then resI <- (sI 0 + sI 1 + 1L) >>> 1
                    elif op = OP_MUL then
                        let a = sI 0
                        let b = sI 1
                        resI <- a * b
                        if g.IsAcc dst then wide <- ValueSome (Int128.op_Implicit a * Int128.op_Implicit b)
                    elif op = OP_MACH then
                        let a = sI 0
                        let s1 = inst.Src1
                        let raw1 = g.SrcRaw s1 i false
                        let hi16 = if Ty.isSInt s1.Type then int64 (int32 (uint32 raw1)) >>> 16 else int64 (uint32 raw1 >>> 16)
                        let lane = i
                        let full = cur.AccWide.[lane] + ((Int128.op_Implicit a * Int128.op_Implicit hi16) <<< 16)
                        resI <- int64 (full >>> 32)
                        if inst.AccWrControl then wide <- ValueSome full
                    elif op = OP_MAC then
                        resI <- int64 cur.AccWide.[i] + sI 0 * sI 1
                    elif op = OP_ADDC then
                        let a = uint64 (uint32 (sI 0))
                        let b = uint64 (uint32 (sI 1))
                        let s = a + b
                        resI <- int64 s
                        cur.AccWide.[i] <- Int128.op_Implicit (int64 (s >>> 32))
                        let struct (arr, off) = g.DstLoc (Operand(File = File.Arf, Nr = Arf.Accumulator, Type = Ty.UD, HStride = 1)) i
                        Group.RawWrite arr off 4 (s >>> 32)
                    elif op = OP_SUBB then
                        let a = uint64 (uint32 (sI 0))
                        let b = uint64 (uint32 (sI 1))
                        resI <- int64 (a - b)
                        let borrow = if b > a then 1UL else 0UL
                        cur.AccWide.[i] <- Int128.op_Implicit (int64 borrow)
                        let struct (arr, off) = g.DstLoc (Operand(File = File.Arf, Nr = Arf.Accumulator, Type = Ty.UD, HStride = 1)) i
                        Group.RawWrite arr off 4 borrow
                    elif op = OP_AND then resI <- sI 0 &&& sI 1
                    elif op = OP_OR then resI <- sI 0 ||| sI 1
                    elif op = OP_XOR then resI <- sI 0 ^^^ sI 1
                    elif op = OP_NOT then resI <- ~~~(sI 0)
                    elif op = OP_BFN then
                        let a = uint64 (sI 0)
                        let b = uint64 (sI 1)
                        let c = uint64 (sI 2)
                        let mutable r = 0UL
                        for bit in 0 .. 63 do
                            let idx = (int ((a >>> bit) &&& 1UL) <<< 2) ||| (int ((b >>> bit) &&& 1UL) <<< 1) ||| int ((c >>> bit) &&& 1UL)
                            if (inst.BfnCtrl >>> idx) &&& 1 <> 0 then r <- r ||| (1UL <<< bit)
                        resI <- int64 r
                    elif op = OP_SHL || op = OP_SHR || op = OP_ASR || op = OP_ROL || op = OP_ROR then
                        let bits = if Ty.sizeBits inst.Src0.Type = 64 || Ty.sizeBits dst.Type = 64 then 64 else 32
                        let n = int (sI 1) &&& (bits - 1)
                        let a = sI 0
                        let ua = if bits = 64 then uint64 a else uint64 (uint32 a)
                        resI <-
                            if op = OP_SHL then a <<< n
                            elif op = OP_SHR then int64 (ua >>> n)
                            elif op = OP_ASR then (if bits = 64 then a >>> n else int64 (int32 a >>> n))
                            elif op = OP_ROL then
                                (if bits = 64 then int64 ((ua <<< n) ||| (ua >>> ((64 - n) &&& 63)))
                                 else int64 (((uint32 ua) <<< n) ||| ((uint32 ua) >>> ((32 - n) &&& 31))))
                            else
                                (if bits = 64 then int64 ((ua >>> n) ||| (ua <<< ((64 - n) &&& 63)))
                                 else int64 (((uint32 ua) >>> n) ||| ((uint32 ua) <<< ((32 - n) &&& 31))))
                    elif op = OP_SEL then
                        let a = sI 0
                        let b = sI 1
                        let uns = Ty.isUInt inst.Src0.Type && Ty.isUInt inst.Src1.Type
                        if cmod = Cond.None then resI <- (if g.PredBit inst flag ch then a else b)
                        else resI <- (if g.Compare cmod false 0.0f 0.0f a b uns then a else b)
                    elif op = OP_CSEL then
                        resI <- (if g.CondTrue cmod false 0.0f (sI 2) then sI 0 else sI 1)
                    elif op = OP_CMP then
                        let uns = Ty.isUInt inst.Src0.Type && Ty.isUInt inst.Src1.Type
                        let r = g.Compare cmod false 0.0f 0.0f (sI 0) (sI 1) uns
                        flagVal <- Some r
                        resI <- (if r then -1L else 0L)
                    elif op = OP_LZD then
                        resI <- int64 (BitOperations.LeadingZeroCount(uint32 (sI 0)))
                    elif op = OP_CBIT then
                        resI <- int64 (BitOperations.PopCount(if szBits = 64 then uint64 (sI 0) else uint64 (uint32 (sI 0))))
                    elif op = OP_FBL then
                        let v = uint32 (sI 0)
                        resI <- (if v = 0u then 0xFFFFFFFFL else int64 (BitOperations.TrailingZeroCount v))
                    elif op = OP_FBH then
                        let v = uint32 (sI 0)
                        let v = if Ty.isSInt inst.Src0.Type && int32 v < 0 then ~~~v else v
                        resI <- (if v = 0u then 0xFFFFFFFFL else int64 (BitOperations.LeadingZeroCount v))
                    elif op = OP_BFREV then
                        let mutable v = uint32 (sI 0)
                        let mutable r = 0u
                        for _ in 0 .. 31 do
                            r <- (r <<< 1) ||| (v &&& 1u)
                            v <- v >>> 1
                        resI <- int64 r
                    elif op = OP_BFE then
                        let w = int (sI 0) &&& 31
                        let o = int (sI 1) &&& 31
                        let v = uint32 (sI 2)
                        if w = 0 then resI <- 0L
                        elif w + o < 32 then
                            let x = (v >>> o) &&& ((1u <<< w) - 1u)
                            resI <- (if Ty.isSInt dst.Type then signExtend w (uint64 x) else int64 x)
                        else
                            resI <- (if Ty.isSInt dst.Type then int64 (int32 v >>> o) else int64 (v >>> o))
                    elif op = OP_BFI1 then
                        let w = int (sI 0) &&& 31
                        let o = int (sI 1) &&& 31
                        resI <- int64 ((((1UL <<< w) - 1UL) <<< o) &&& 0xFFFFFFFFUL)
                    elif op = OP_BFI2 then
                        // BFI2 shifts the insert value to the mask's lowest set bit
                        // (NIR's bfi semantics, which brw maps 1:1 onto BFI2).
                        let m = uint32 (sI 0)
                        let sh = if m = 0u then 0 else BitOperations.TrailingZeroCount m
                        resI <- int64 (((uint32 (sI 1) <<< sh) &&& m) ||| (uint32 (sI 2) &&& ~~~m))
                    elif op = OP_DP4A then
                        let a = sI 0
                        let b = uint32 (sI 1)
                        let c = uint32 (sI 2)
                        let sgn1 = Ty.isSInt inst.Src1.Type
                        let sgn2 = Ty.isSInt inst.Src2.Type
                        let mutable acc = a
                        for k in 0 .. 3 do
                            let x = uint64 ((b >>> (8 * k)) &&& 0xFFu)
                            let y = uint64 ((c >>> (8 * k)) &&& 0xFFu)
                            let xv = if sgn1 then signExtend 8 x else int64 x
                            let yv = if sgn2 then signExtend 8 y else int64 y
                            acc <- acc + xv * yv
                        resI <- acc
                    elif op = OP_MAD then resI <- sI 0 + sI 1 * sI 2
                    else unsupported ("integer " + Ops.name op)
                aF.[i] <- resF
                aI.[i] <- resI
                aIsF.[i] <- isF
                aFlag.[i] <- (match flagVal with Some true -> 1 | Some false -> 0 | None -> -1)
                aWide.[i] <- wide
        for i in 0 .. n - 1 do
            if (mask >>> i) &&& 1u <> 0u then
                let ch = inst.ChanOffset + i
                let resF = aF.[i]
                let resI = aI.[i]
                let isF = aIsF.[i]
                let flagVal = (match aFlag.[i] with 1 -> Some true | 0 -> Some false | _ -> None)
                let wide = aWide.[i]
                if true then
                    if op = OP_CMP then
                        g.DstWriteRaw dst i (uint64 resI)
                    elif aNF.[i].IsSome then
                        g.DstWriteRaw dst i (uint64 (BitConverter.DoubleToInt64Bits aNF.[i].Value))
                    elif isF then
                        g.DstF dst i inst.Saturate resF
                    else
                        g.DstI dst i inst.Saturate resI
                if g.IsAcc dst && not isF then
                    cur.AccWide.[g.AccLane dst i] <- (match wide with ValueSome w -> w | ValueNone -> Int128.op_Implicit (Group.TruncI dst.Type resI))
                match wide with
                | ValueSome w when op = OP_MACH -> cur.AccWide.[i] <- w
                | _ -> ()
                if inst.AccWrControl && not (g.IsAcc dst) && op <> OP_MACH then
                    let accO = Operand(File = File.Arf, Nr = Arf.Accumulator, Type = dst.Type, HStride = 1)
                    if isF then g.DstF accO i inst.Saturate resF else g.DstI accO i inst.Saturate resI
                if writesFlag then
                    let r =
                        match flagVal with
                        | Some r -> r
                        | None ->
                            if isF then
                                let v = if inst.Saturate then (if Single.IsNaN resF then 0.0f else MathF.Min(1.0f, MathF.Max(0.0f, resF))) else resF
                                g.CondTrue cmod true v 0L
                            else
                                let v = if inst.Saturate then (let (lo, hi) = intRange dst.Type in Math.Clamp(resI, lo, hi)) else resI
                                let v = Group.TruncI dst.Type v
                                if dstUnsigned then (match cmod with Cond.G -> uint64 v > 0UL | Cond.L -> false | _ -> g.CondTrue cmod false 0.0f v)
                                else g.CondTrue cmod false 0.0f v
                    g.SetFlagBit inst ch r

    // --- control flow --------------------------------------------------------

    member g.BranchTargets (inst: Inst) : struct (uint64 * uint64) =
        let jip = int64 (int32 (uint32 inst.Src0.Imm))
        let uip = int64 (int32 (uint32 inst.Src1.Imm))
        struct (uint64 (int64 curIp + jip), uint64 (int64 curIp + uip))

    member g.AnyActiveAt (inst: Inst) (ip: uint64) : bool =
        let mutable any = false
        for i in 0 .. inst.ExecSize - 1 do
            let ch = inst.ChanOffset + i
            if ch < 32 && (cur.Dispatch >>> ch) &&& 1u <> 0u && (cur.Active.[ch] || cur.Wait.[ch] = ip) then any <- true
        any

    member g.ExecBranch (inst: Inst) (size: int) : uint64 =
        let next = curIp + uint64 size
        let op = inst.Op
        if inst.Src0.File <> File.Imm then unsupported "register-indirect branch"
        let struct (jip, uip) = g.BranchTargets inst
        let flag = if inst.PredControl <> 0 then g.FlagReg inst else 0u
        let pred ch = inst.PredControl = 0 || g.PredBit inst flag ch
        let forActive (f: int -> unit) =
            for i in 0 .. inst.ExecSize - 1 do
                let ch = inst.ChanOffset + i
                if ch < 32 && (cur.Dispatch >>> ch) &&& 1u <> 0u && cur.Active.[ch] then f ch
        let disable ch (target: uint64) =
            cur.Active.[ch] <- false
            cur.Wait.[ch] <- target
        if op = Ops.IF then
            forActive (fun ch -> if not (pred ch) then disable ch jip)
            if g.AnyActiveAt inst next then next else jip
        elif op = Ops.ELSE then
            forActive (fun ch -> disable ch jip)
            if g.AnyActiveAt inst next then next else jip
        elif op = Ops.ENDIF then
            if g.AnyActiveAt inst next then next else jip
        elif op = Ops.WHILE then
            let mutable loop = false
            forActive (fun ch -> if pred ch then loop <- true else disable ch next)
            if loop then jip else next
        elif op = Ops.BREAK then
            // UIP points at the loop's WHILE; broken channels resume after it.
            let whileSize = (g.Fetch uip).Size
            let after = uip + uint64 whileSize
            forActive (fun ch -> if pred ch then disable ch after)
            if g.AnyActiveAt inst next then next else jip
        elif op = Ops.CONT then
            // UIP points at the WHILE, where continuing channels re-evaluate.
            forActive (fun ch -> if pred ch then disable ch uip)
            if g.AnyActiveAt inst next then next else jip
        elif op = Ops.JMPI then
            let mutable take = inst.PredControl = 0
            if not take then
                for i in 0 .. inst.ExecSize - 1 do
                    if g.PredBit inst flag (inst.ChanOffset + i) then take <- true
            if take then uint64 (int64 next + int64 (int32 (uint32 inst.Src0.Imm))) else next
        else unsupported ("branch " + Ops.name op)

    // --- surfaces ------------------------------------------------------------

    member g.BindingTableBase =
        (if st.BindingTablePoolEnabled then st.BindingTablePoolBase else st.SurfaceStateBase) + uint64 st.BindingTablePointer

    member g.ReadSurfaceStateAt (va: uint64) : Surface =
        let b = Array.zeroCreate 64
        g.MemRead va b 0 64
        let dw k = BitConverter.ToUInt32(b, 4 * k)
        let d0 = dw 0
        let ty = int (d0 >>> 29)
        let width = int (dw 2 &&& 0x3FFFu)
        let height = int ((dw 2 >>> 16) &&& 0x3FFFu)
        let depth = int (dw 3 >>> 21)
        {
            Type = ty
            Format = int ((d0 >>> 18) &&& 0x3FFu)
            Tile = int ((d0 >>> 12) &&& 3u)
            Width = width + 1
            Height = height + 1
            Depth = depth + 1
            Pitch = int (dw 3 &&& 0x3FFFFu) + 1
            QPitch = int (dw 1 &&& 0x7FFFu)
            Base = uint64 (dw 8) ||| (uint64 (dw 9) <<< 32)
            BufferEntries = (uint64 depth <<< 21 ||| uint64 height <<< 7 ||| uint64 width) + 1UL
        }

    member g.Surface (bti: uint32) (exDesc: uint32) : Surface =
        if bti = 252u then
            // bindless: ex_desc[31:12] = surface state offset bits [25:6]
            let off = uint64 (exDesc >>> 12) <<< 6
            g.ReadSurfaceStateAt (st.BindlessSurfaceStateBase + off)
        else
            let entry = g.Read32 (g.BindingTableBase + 4UL * uint64 bti)
            g.ReadSurfaceStateAt (st.SurfaceStateBase + uint64 (entry &&& ~~~0x3Fu))

    // --- message payload helpers ---------------------------------------------

    member _.Payload (inst: Inst) (mlen: int) (exMlen: int) : byte[] =
        let p = Array.zeroCreate ((mlen + exMlen) * 32)
        if mlen > 0 then
            if inst.Src0.Nr + mlen > 128 then unsupported "send payload out of range"
            Array.blit cur.Grf (inst.Src0.Nr * 32) p 0 (mlen * 32)
        if exMlen > 0 && not (inst.Src1.File = File.Arf && inst.Src1.Nr = Arf.Null) then
            if inst.Src1.Nr + exMlen > 128 then unsupported "send payload out of range"
            Array.blit cur.Grf (inst.Src1.Nr * 32) p (mlen * 32) (exMlen * 32)
        p

    member _.DstHasReg (inst: Inst) = not (inst.Dst.File = File.Arf && inst.Dst.Nr = Arf.Null)

    member g.WriteResp32 (inst: Inst) (reg: int) (lane: int) (v: uint32) =
        if g.DstHasReg inst then
            let r = inst.Dst.Nr + reg + lane / 8
            if r >= 128 then unsupported "send response out of range"
            BitConverter.TryWriteBytes(Span<byte>(cur.Grf, r * 32 + (lane % 8) * 4, 4), v) |> ignore

    // Typed/untyped element access with bounds checks. Returns false if OOB.
    member g.SurfRead (s: Surface) (offset: uint64) (buf: byte[]) (len: int) : bool =
        if s.Type = 7 then false
        elif offset + uint64 len > s.BufferEntries then false
        else (g.MemRead (s.Base + offset) buf 0 len; true)

    member g.SurfWrite (s: Surface) (offset: uint64) (buf: byte[]) (len: int) =
        if s.Type = 7 then ()
        elif offset + uint64 len > s.BufferEntries then ()
        else g.MemWrite (s.Base + offset) buf 0 len

    member g.SlmRead (offset: uint64) (buf: byte[]) (len: int) : bool =
        if offset + uint64 len > uint64 slm.Length then false
        else (Array.blit slm (int offset) buf 0 len; true)

    member g.SlmWrite (offset: uint64) (buf: byte[]) (len: int) =
        if offset + uint64 len <= uint64 slm.Length then Array.blit buf 0 slm (int offset) len

    /// A32 untyped access for bti: SLM (254), stateless (253/255, offset from
    /// GeneralStateBase plus the header's base offset) or a surface.
    member g.A32Read (bti: uint32) (exDesc: uint32) (stBase: uint64) (offset: uint64) (buf: byte[]) (len: int) : bool =
        if bti = 254u then g.SlmRead offset buf len
        elif bti = 253u || bti = 255u then
            let va = st.GeneralStateBase + stBase + (offset &&& 0xFFFFFFFFUL)
            g.MemRead va buf 0 len; true
        else g.SurfRead (g.Surface bti exDesc) offset buf len

    member g.A32Write (bti: uint32) (exDesc: uint32) (stBase: uint64) (offset: uint64) (buf: byte[]) (len: int) =
        if bti = 254u then g.SlmWrite offset buf len
        elif bti = 253u || bti = 255u then
            let va = st.GeneralStateBase + stBase + (offset &&& 0xFFFFFFFFUL)
            g.MemWrite va buf 0 len
        else g.SurfWrite (g.Surface bti exDesc) offset buf len

    static member Atomic (aop: int) (old: uint32) (s0: uint32) (s1: uint32) : uint32 =
        match aop with
        | 1 -> old &&& s0
        | 2 -> old ||| s0
        | 3 -> old ^^^ s0
        | 4 -> s0
        | 5 -> old + 1u
        | 6 -> old - 1u
        | 7 -> old + s0
        | 8 -> old - s0
        | 9 -> s0 - old
        | 10 -> uint32 (max (int32 old) (int32 s0))
        | 11 -> uint32 (min (int32 old) (int32 s0))
        | 12 -> max old s0
        | 13 -> min old s0
        | 14 -> if old = s0 then s1 else old
        | 15 -> old - 1u
        | _ -> unsupported "atomic op"

    static member Atomic64 (aop: int) (old: uint64) (s0: uint64) (s1: uint64) : uint64 =
        match aop with
        | 1 -> old &&& s0
        | 2 -> old ||| s0
        | 3 -> old ^^^ s0
        | 4 -> s0
        | 5 -> old + 1UL
        | 6 -> old - 1UL
        | 7 -> old + s0
        | 8 -> old - s0
        | 9 -> s0 - old
        | 10 -> uint64 (max (int64 old) (int64 s0))
        | 11 -> uint64 (min (int64 old) (int64 s0))
        | 12 -> max old s0
        | 13 -> min old s0
        | 14 -> if old = s0 then s1 else old
        | 15 -> old - 1UL
        | _ -> unsupported "atomic op"

    static member AtomicF (aop: int) (old: uint32) (s0: uint32) (s1: uint32) : uint32 =
        let f (x: uint32) = BitConverter.Int32BitsToSingle(int x)
        let b (x: float32) = uint32 (BitConverter.SingleToInt32Bits x)
        match aop with
        | 1 -> b (MathF.Max(f old, f s0))
        | 2 -> b (MathF.Min(f old, f s0))
        | 3 -> if f old = f s0 then s1 else old
        | 4 -> b (f old + f s0)
        | _ -> unsupported "float atomic op"

    // --- sends ---------------------------------------------------------------

    // --- LSC (Gfx12.5+: send.ugm / send.slm) ------------------------------------
    //
    // Message descriptor (gen_lsc_msg_desc / Mesa's lsc_msg_desc):
    //   [5:0] opcode, [8:7] address size (1 a16, 2 a32, 3 a64), [11:9] data
    //   size (0 d8, 1 d16, 2 d32, 3 d64, 4 d8u32, 5 d16u32, 6 d16u32h),
    //   [14:12] vector size (1,2,3,4,8,16,32,64) or [15:12] component mask
    //   for the *_CMASK ops, [15] transpose, [19:17] cache control,
    //   [24:20] rlen, [28:25] mlen, [30:29] address type (0 flat, 1 BSS,
    //   2 SS, 3 BTI).
    // Extended descriptor: BTI index [31:24]; SS/BSS surface state offset
    // [31:6] (64-byte units). Immediate base offsets ([23:12] / [31:12]) are
    // Xe2+ only (brw_lsc_supports_base_offset), so they must be zero here.
    // Payload: per-lane addresses (4 or 8 bytes each) in src0, data in src1
    // as one block per vector component of lanes x data-register-size, each
    // block rounded up to whole GRFs; the response has the same layout.
    // Transposed (block) messages are SIMD1: one address, `vect` contiguous
    // elements packed into the registers.

    /// src1 length: ex_desc[10:6], or the instruction's own field when a
    /// register ex_desc comes with ExBSO (Gfx12.5+).
    member g.ExMlen (inst: Inst) (exDesc: uint32) : int =
        if inst.ExDescIsReg && inst.ExBso then inst.Src1Len else int ((exDesc >>> 6) &&& 0x1Fu)

    member g.LscSurfaceAt (va: uint64) : Surface = g.ReadSurfaceStateAt va

    member g.ExecLsc (inst: Inst) (desc: uint32) (exDesc: uint32) (p: byte[]) (mlen: int) (mask: uint32) =
        let sfid = inst.SendSfid
        let op = int (desc &&& 0x3Fu)
        let addrSize = int ((desc >>> 7) &&& 3u)
        let dataSize = int ((desc >>> 9) &&& 7u)
        let transpose = (desc >>> 15) &&& 1u <> 0u
        let rlen = int ((desc >>> 20) &&& 0x1Fu)
        let addrType = int ((desc >>> 29) &&& 3u)
        let lanes = inst.ExecSize
        let laneOn lane = lane < lanes && (mask >>> lane) &&& 1u <> 0u
        let isCmask = (op = 2 || op = 6)
        let vect =
            if isCmask then 0
            else match int ((desc >>> 12) &&& 7u) with 0 -> 1 | 1 -> 2 | 2 -> 3 | 3 -> 4 | 4 -> 8 | 5 -> 16 | 6 -> 32 | _ -> 64
        let comps =
            if isCmask then [ for c in 0 .. 3 do if (desc >>> (12 + c)) &&& 1u <> 0u then yield c ]
            else [ 0 .. vect - 1 ]
        // memory bytes per element, register bytes per element
        let isFence = (op = 31)
        let memBytes = match dataSize with 0 | 4 -> 1 | 1 | 5 | 6 -> 2 | 2 -> 4 | 3 -> 8 | _ -> unsupported "LSC data size"
        let regBytes = match dataSize with 0 -> 1 | 1 -> 2 | 3 -> 8 | _ -> 4
        if not isFence then
            if (dataSize = 0 || dataSize = 1) && not transpose then
                unsupported "LSC d8/d16 packed data needs a transposed message"
            if addrSize <> 2 && addrSize <> 3 then unsupported "LSC a16 addressing"
            if addrType = 0 && sfid = Sfid.Ugm && addrSize <> 3 then unsupported "LSC flat UGM access needs a64 addresses"
        let addrBytes = if addrSize = 3 then 8 else 4
        // base offsets in the immediate extended descriptor are Xe2+
        if not inst.ExDescIsReg then
            if addrType = 3 && (exDesc >>> 12) &&& 0xFFFu <> 0u then unsupported "LSC BTI base offset (Xe2+)"
            if addrType = 0 && (exDesc >>> 12) <> 0u then unsupported "LSC flat base offset (Xe2+)"
        let surface =
            lazy (
                match addrType with
                | 3 -> g.Surface (exDesc >>> 24) exDesc
                | 2 -> g.LscSurfaceAt (st.SurfaceStateBase + uint64 (exDesc >>> 6) * 64UL)
                | 1 -> g.LscSurfaceAt (st.BindlessSurfaceStateBase + uint64 (exDesc >>> 6) * 64UL)
                | _ -> unsupported "LSC flat surface")
        let buf = Array.zeroCreate 16
        /// Memory access at element address `a` (bytes): reads go to buf.
        let access (write: bool) (a: uint64) (n: int) : bool =
            if sfid = Sfid.Slm then
                if addrType <> 0 then unsupported "LSC SLM access must be flat"
                if write then (g.SlmWrite (a &&& 0xFFFFFFFFUL) buf n; true)
                else g.SlmRead (a &&& 0xFFFFFFFFUL) buf n
            elif addrType = 0 then
                if write then g.MemWrite a buf 0 n else g.MemRead a buf 0 n
                true
            else
                let s = surface.Force()
                if s.Type = 6 then
                    // SURFTYPE_SCRATCH: per-thread slot of Pitch bytes
                    let slot = uint64 cur.Index
                    if a + uint64 n > uint64 s.Pitch || slot >= s.BufferEntries then false
                    else
                        let va = s.Base + slot * uint64 s.Pitch + a
                        if write then g.MemWrite va buf 0 n else g.MemRead va buf 0 n
                        true
                elif write then (g.SurfWrite s a buf n; true)
                else g.SurfRead s a buf n
        let laneAddr (lane: int) : uint64 =
            if addrBytes = 8 then BitConverter.ToUInt64(p, lane * 8)
            else uint64 (BitConverter.ToUInt32(p, lane * 4))
        let addrRegs = if transpose then 1 else (lanes * addrBytes + 31) / 32
        let compRegs = (lanes * regBytes + 31) / 32
        let dataOff = mlen * 32           // src1 data follows the src0 address block
        let readReg (off: int) : uint64 =
            match regBytes with
            | 8 -> BitConverter.ToUInt64(p, off)
            | 4 -> uint64 (BitConverter.ToUInt32(p, off))
            | 2 -> uint64 (BitConverter.ToUInt16(p, off))
            | _ -> uint64 p.[off]
        let toMem (v: uint64) =
            let v = if dataSize = 6 then v >>> 16 else v
            BitConverter.TryWriteBytes(Span<byte>(buf, 0, 8), v) |> ignore
        let fromMem () : uint64 =
            let v =
                match memBytes with
                | 8 -> BitConverter.ToUInt64(buf, 0)
                | 4 -> uint64 (BitConverter.ToUInt32(buf, 0))
                | 2 -> uint64 (BitConverter.ToUInt16(buf, 0))
                | _ -> uint64 buf.[0]
            if dataSize = 6 then v <<< 16 else v
        let resp = Array.zeroCreate (max 1 rlen * 32)
        let writeResp (off: int) (v: uint64) =
            if off + regBytes <= resp.Length then
                match regBytes with
                | 8 -> BitConverter.TryWriteBytes(Span<byte>(resp, off, 8), v) |> ignore
                | 4 -> BitConverter.TryWriteBytes(Span<byte>(resp, off, 4), uint32 v) |> ignore
                | 2 -> BitConverter.TryWriteBytes(Span<byte>(resp, off, 2), uint16 v) |> ignore
                | _ -> resp.[off] <- byte v
        ignore addrRegs
        match op with
        | 0 | 2 | 4 | 6 ->
            let isLoad = (op = 0 || op = 2)
            if transpose then
                if isCmask then unsupported "LSC transposed cmask message"
                // SIMD1 block: lane 0's address, vect contiguous elements
                let a = laneAddr 0
                let mutable k = 0
                for c in comps do
                    let ea = a + uint64 (c * memBytes)
                    if isLoad then
                        Array.Clear buf
                        let ok = access false ea memBytes
                        writeResp (k * regBytes) (if ok then fromMem () else 0UL)
                    else
                        toMem (readReg (dataOff + k * regBytes))
                        access true ea memBytes |> ignore
                    k <- k + 1
            else
                let mutable k = 0
                for c in comps do
                    for lane in 0 .. lanes - 1 do
                        if laneOn lane then
                            let ea = laneAddr lane + uint64 (c * memBytes)
                            let roff = k * compRegs * 32 + lane * regBytes
                            if isLoad then
                                Array.Clear buf
                                let ok = access false ea memBytes
                                writeResp roff (if ok then fromMem () else 0UL)
                            else
                                toMem (readReg (dataOff + roff))
                                access true ea memBytes |> ignore
                    k <- k + 1
        | _ when op >= 8 && op <= 26 ->
            if transpose || vect <> 1 then unsupported "LSC vector/transposed atomic"
            if memBytes <> 4 && memBytes <> 8 then unsupported "LSC atomic data size"
            let nsrc =
                match op with
                | 8 | 9 | 10 -> 0
                | 18 | 23 -> 2
                | _ -> 1
            for lane in 0 .. lanes - 1 do
                if laneOn lane then
                    let ea = laneAddr lane
                    let src k = readReg (dataOff + k * compRegs * 32 + lane * regBytes)
                    Array.Clear buf
                    let ok = access false ea memBytes
                    let old = if ok then fromMem () else 0UL
                    let s0 = if nsrc >= 1 then src 0 else 0UL
                    let s1 = if nsrc >= 2 then src 1 else 0UL
                    let nv =
                        let i32 f = uint64 (f (uint32 old) (uint32 s0) (uint32 s1))
                        let fl (x: uint64) = BitConverter.Int32BitsToSingle(int (uint32 x))
                        let fb (x: float32) = uint64 (uint32 (BitConverter.SingleToInt32Bits x))
                        let legacy aop =
                            if memBytes = 8 then Group.Atomic64 aop old s0 s1
                            else i32 (Group.Atomic aop)
                        match op with
                        | 8 -> legacy 5 | 9 -> legacy 6 | 10 -> old | 11 -> legacy 4
                        | 12 -> legacy 7 | 13 -> legacy 8 | 14 -> legacy 11 | 15 -> legacy 10
                        | 16 -> legacy 13 | 17 -> legacy 12 | 18 -> legacy 14
                        | 24 -> legacy 1 | 25 -> legacy 2 | 26 -> legacy 3
                        | _ when memBytes = 4 ->
                            match op with
                            | 19 -> i32 (Group.AtomicF 4)
                            | 20 -> fb (fl old - fl s0)
                            | 21 -> i32 (Group.AtomicF 2)
                            | 22 -> i32 (Group.AtomicF 1)
                            | 23 -> i32 (Group.AtomicF 3)
                            | _ -> unsupported "LSC atomic op"
                        | _ -> unsupported "LSC 64-bit float atomic"
                    if ok && op <> 10 then
                        BitConverter.TryWriteBytes(Span<byte>(buf, 0, 8), nv) |> ignore
                        access true ea memBytes |> ignore
                    if rlen > 0 then writeResp (lane * regBytes) old
        | 31 ->
            // fence: every access is already globally visible in this model
            ()
        | _ -> unsupported (sprintf "LSC opcode %d" op)
        if rlen > 0 && g.DstHasReg inst then
            if inst.Dst.Nr + rlen > 128 then unsupported "send response out of range"
            Array.blit resp 0 cur.Grf (inst.Dst.Nr * 32) (rlen * 32)

    member g.ExecSend (inst: Inst) : bool =
        // returns true if the thread ended
        let desc =
            if inst.DescIsReg then BitConverter.ToUInt32(cur.Arf, 1 * 128) else inst.DescImm
        let exDesc =
            if inst.ExDescIsReg then BitConverter.ToUInt32(cur.Arf, 1 * 128 + inst.ExDescSubNr) else inst.ExDescImm
        let mlen = int ((desc >>> 25) &&& 0xFu)
        let rlen = int ((desc >>> 20) &&& 0x1Fu)
        let header = (desc >>> 19) &&& 1u <> 0u
        let exMlen = g.ExMlen inst exDesc
        let mask = g.ExecMask inst true
        // compute threads end with EOT to the thread spawner on Gfx12.0 and
        // to the message gateway on Gfx12.5 (Mesa: GEN_SFID_MESSAGE_GATEWAY)
        let eotSfid = if st.Dev.Verx10 >= 125 then Sfid.Gateway else Sfid.ThreadSpawner
        g.MaskBits <- mask
        let sfid = inst.SendSfid
        let sf = st.SharedFunctions
        if not (isNull sf)
           && (sfid = Sfid.Sampler || sfid = Sfid.RenderCache || sfid = Sfid.Urb || sfid = Sfid.PixelInterp
               || (inst.Eot && sfid <> eotSfid)) then
            let p = g.Payload inst mlen exMlen
            let req =
                { Sfid = sfid; Desc = desc; ExDesc = exDesc; Payload = p; Mlen = mlen; ExMlen = exMlen
                  Rlen = rlen; Header = header; ExecSize = inst.ExecSize; ChanOffset = inst.ChanOffset
                  ExecMask = mask; Eot = inst.Eot; Thread = cur.Index; Ip = curIp }
            let resp =
                try sf.Send req with
                | EuSharedUnsupported m -> unsupported m
                | EuSharedFault(va, w, size, m) -> g.Fault va w size m
            if rlen > 0 && g.DstHasReg inst && not (isNull resp) then
                if inst.Dst.Nr + rlen > 128 then unsupported "send response out of range"
                Array.blit resp 0 cur.Grf (inst.Dst.Nr * 32) (min resp.Length (rlen * 32))
            inst.Eot
        elif inst.Eot then
            if sfid <> eotSfid then unsupported (sprintf "EOT on a message to SFID %d (Gfx%d expects %d)" sfid st.Dev.Verx10 eotSfid)
            true
        else
            let p = g.Payload inst mlen exMlen
            let pdw (reg: int) (lane: int) = BitConverter.ToUInt32(p, reg * 32 + lane * 4)
            let hdr = if header then 1 else 0
            let hdrBase = if header then uint64 (pdw 0 5 &&& 0xFFFFFC00u) else 0UL
            let laneOn lane = lane < inst.ExecSize && (mask >>> lane) &&& 1u <> 0u
            let bti = desc &&& 0xFFu
            let mc = int ((desc >>> 8) &&& 0x3Fu)
            let mt = int ((desc >>> 14) &&& 0x1Fu)
            let buf = Array.zeroCreate 16
            let regsPerComp lanes = max 1 (lanes / 8)
            let cmaskComps () =
                let mutable l = []
                for c in 3 .. -1 .. 0 do
                    if (mc >>> c) &&& 1 = 0 then l <- c :: l
                l
            match sfid with
            | Sfid.Ugm | Sfid.Slm when st.Dev.Verx10 >= 125 ->
                g.ExecLsc inst desc exDesc p mlen mask
                false
            | Sfid.Gateway ->
                let sub = desc &&& 0xFFu
                if sub = 4u then
                    cur.BarrierGen <- barrierGen
                    barrierArrived <- barrierArrived + 1
                    if barrierArrived >= barrierCount then
                        barrierArrived <- 0
                        barrierGen <- barrierGen + 1
                else unsupported "gateway message"
                false
            | Sfid.Hdc0 | Sfid.Hdc1 | Sfid.HdcReadOnly ->
                let surfaceRw (read: bool) (lanes: int) =
                    let comps = cmaskComps ()
                    let rpc = regsPerComp lanes
                    let addrRegs = rpc
                    let mutable k = 0
                    for c in comps do
                        for lane in 0 .. lanes - 1 do
                            if laneOn lane then
                                let addr = uint64 (pdw (hdr + lane / 8) (lane % 8)) + uint64 (4 * c)
                                if read then
                                    let v = if g.A32Read bti exDesc hdrBase addr buf 4 then BitConverter.ToUInt32(buf, 0) else 0u
                                    g.WriteResp32 inst (k * rpc) lane v
                                else
                                    let d = pdw (hdr + addrRegs + k * rpc + lane / 8) (lane % 8)
                                    BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), d) |> ignore
                                    g.A32Write bti exDesc hdrBase addr buf 4
                        k <- k + 1
                let a64Rw (read: bool) (lanes: int) =
                    let comps = cmaskComps ()
                    let rpc = regsPerComp lanes
                    let addrRegs = 2 * rpc
                    let mutable k = 0
                    for c in comps do
                        for lane in 0 .. lanes - 1 do
                            if laneOn lane then
                                let ab = hdr * 32 + lane * 8
                                let addr = BitConverter.ToUInt64(p, ab) + uint64 (4 * c)
                                if read then
                                    g.MemRead addr buf 0 4
                                    g.WriteResp32 inst (k * rpc) lane (BitConverter.ToUInt32(buf, 0))
                                else
                                    let d = pdw (hdr + addrRegs + k * rpc + lane / 8) (lane % 8)
                                    BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), d) |> ignore
                                    g.MemWrite addr buf 0 4
                        k <- k + 1
                let untypedAtomic (lanes: int) (aop: int) (isFloat: bool) (ret: bool) =
                    let rpc = regsPerComp lanes
                    let nsrc = if isFloat then (if aop = 3 then 2 else 1) else (match aop with 5 | 6 | 15 -> 0 | 14 -> 2 | _ -> 1)
                    for lane in 0 .. lanes - 1 do
                        if laneOn lane then
                            let addr = uint64 (pdw (hdr + lane / 8) (lane % 8))
                            let s0 = if nsrc >= 1 then pdw (hdr + rpc + lane / 8) (lane % 8) else 0u
                            let s1 = if nsrc >= 2 then pdw (hdr + 2 * rpc + lane / 8) (lane % 8) else 0u
                            let old = if g.A32Read bti exDesc hdrBase addr buf 4 then BitConverter.ToUInt32(buf, 0) else 0u
                            let nv = if isFloat then Group.AtomicF aop old s0 s1 else Group.Atomic aop old s0 s1
                            BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), nv) |> ignore
                            g.A32Write bti exDesc hdrBase addr buf 4
                            if ret && rlen > 0 then g.WriteResp32 inst 0 lane old
                let a64Atomic (aop: int) (isFloat: bool) (is64: bool) (ret: bool) =
                    // SIMD8 only on Gfx12; addresses are 2 GRFs
                    let lanes = 8
                    let dataRegs = if is64 then 2 else 1
                    let nsrc = if isFloat then (if aop = 3 then 2 else 1) else (match aop with 5 | 6 | 15 -> 0 | 14 -> 2 | _ -> 1)
                    for lane in 0 .. lanes - 1 do
                        if laneOn lane then
                            let addr = BitConverter.ToUInt64(p, hdr * 32 + lane * 8)
                            let sz = if is64 then 8 else 4
                            let src k =
                                if k >= nsrc then 0UL
                                elif is64 then BitConverter.ToUInt64(p, (hdr + 2 + k * dataRegs) * 32 + lane * 8)
                                else uint64 (pdw (hdr + 2 + k) lane)
                            g.MemRead addr buf 0 sz
                            if is64 then
                                let old = BitConverter.ToUInt64(buf, 0)
                                let nv = Group.Atomic64 aop old (src 0) (src 1)
                                BitConverter.TryWriteBytes(Span<byte>(buf, 0, 8), nv) |> ignore
                                g.MemWrite addr buf 0 8
                                if ret && rlen > 0 && g.DstHasReg inst then
                                    BitConverter.TryWriteBytes(Span<byte>(cur.Grf, inst.Dst.Nr * 32 + lane * 8, 8), old) |> ignore
                            else
                                let old = BitConverter.ToUInt32(buf, 0)
                                let nv = if isFloat then Group.AtomicF aop old (uint32 (src 0)) (uint32 (src 1)) else Group.Atomic aop old (uint32 (src 0)) (uint32 (src 1))
                                BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), nv) |> ignore
                                g.MemWrite addr buf 0 4
                                if ret && rlen > 0 then g.WriteResp32 inst 0 lane old
                let scattered (read: bool) (lanes: int) (size: int) (a64: bool) =
                    let addrRegs = if a64 then 2 * regsPerComp lanes else regsPerComp lanes
                    for lane in 0 .. lanes - 1 do
                        if laneOn lane then
                            if read then
                                let v =
                                    if a64 then
                                        let addr = BitConverter.ToUInt64(p, hdr * 32 + lane * 8)
                                        g.MemRead addr buf 0 size
                                        true
                                    else
                                        let addr = uint64 (pdw (hdr + lane / 8) (lane % 8))
                                        g.A32Read bti exDesc hdrBase addr buf size
                                let x = if not v then 0u else (match size with 1 -> uint32 buf.[0] | 2 -> uint32 (BitConverter.ToUInt16(buf, 0)) | _ -> BitConverter.ToUInt32(buf, 0))
                                g.WriteResp32 inst 0 lane x
                            else
                                let d = pdw (hdr + addrRegs + lane / 8) (lane % 8)
                                BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), d) |> ignore
                                if a64 then g.MemWrite (BitConverter.ToUInt64(p, hdr * 32 + lane * 8)) buf 0 size
                                else g.A32Write bti exDesc hdrBase (uint64 (pdw (hdr + lane / 8) (lane % 8))) buf size
                let owordBlock (read: bool) (aligned: bool) (a64: bool) =
                    let bytes =
                        match mc &&& 7 with
                        | 0 | 1 -> 16 | 2 -> 32 | 3 -> 64 | 4 -> 128 | 5 -> 256 | _ -> unsupported "oword block size"
                    let dstOff = if (mc &&& 7) = 1 then 16 else 0
                    let data = Array.zeroCreate bytes
                    if a64 then
                        let addr = BitConverter.ToUInt64(p, 0)
                        if read then g.MemRead addr data 0 bytes
                        else
                            Array.blit p 32 data 0 bytes
                            g.MemWrite addr data 0 bytes
                    else
                        let off = uint64 (pdw 0 2) * (if aligned then 16UL else 1UL)
                        // stateless block messages are relative to the
                        // per-thread scratch pointer in M0.5 (this is how
                        // Mesa's Gfx12.0 spills/fills address scratch)
                        let stBase = if bti = 253u || bti = 255u then hdrBase else 0UL
                        if read then
                            for k in 0 .. bytes / 16 - 1 do
                                let tmp = Array.zeroCreate 16
                                if g.A32Read bti exDesc stBase (off + uint64 (16 * k)) tmp 16 then Array.blit tmp 0 data (16 * k) 16
                        else
                            Array.blit p 32 data 0 bytes
                            for k in 0 .. bytes / 16 - 1 do
                                let tmp = Array.sub data (16 * k) 16
                                g.A32Write bti exDesc stBase (off + uint64 (16 * k)) tmp 16
                    if read && g.DstHasReg inst then
                        let start = inst.Dst.Nr * 32 + dstOff
                        if start + bytes > 4096 then unsupported "send response out of range"
                        Array.blit data 0 cur.Grf start bytes
                let typed (kind: int) =
                    // kind: 0 read, 1 write, 2 atomic. SIMD8 (slot group via exec offset).
                    let lanes = 8
                    let s = g.Surface bti exDesc
                    let (bpe, ncomp) = formatInfo s.Format
                    if bpe = 0 && s.Type <> 7 then unsupported ("typed surface format " + string s.Format)
                    let ncoord = mlen - hdr
                    let coord lane k = if k < ncoord then int (pdw (hdr + k) lane) else 0
                    let elemAddr (lane: int) : uint64 option =
                        let u = coord lane 0
                        let v = if s.Type = 0 || s.Type = 4 then 0 else coord lane 1
                        let r = if ncoord >= 3 && s.Type <> 0 then coord lane 2 else 0
                        if s.Type = 7 then None
                        elif s.Type = 4 then
                            if u < 0 || uint64 u >= s.BufferEntries then None else Some (s.Base + uint64 u * uint64 bpe)
                        elif u < 0 || v < 0 || r < 0 || u >= s.Width || v >= s.Height || r >= s.Depth then None
                        else
                            let rows = v + r * (if s.QPitch > 0 then s.QPitch else s.Height)
                            let xb = u * bpe
                            match s.Tile with
                            | 0 -> Some (s.Base + uint64 rows * uint64 s.Pitch + uint64 xb)
                            | 3 ->
                                let tilesPerRow = s.Pitch / 128
                                let tileOff = ((rows / 32) * tilesPerRow + xb / 128) * 4096
                                let inTile = ((xb % 128) / 16) * 512 + (rows % 32) * 16 + (xb % 16)
                                Some (s.Base + uint64 tileOff + uint64 inTile)
                            | 2 ->
                                let tilesPerRow = s.Pitch / 512
                                let tileOff = ((rows / 8) * tilesPerRow + xb / 512) * 4096
                                let inTile = (rows % 8) * 512 + (xb % 512)
                                Some (s.Base + uint64 tileOff + uint64 inTile)
                            | _ -> unsupported "tile mode"
                    let comps = cmaskComps ()
                    if kind = 0 then
                        for lane in 0 .. lanes - 1 do
                            if laneOn lane then
                                let vals = Array.zeroCreate<uint32> 4
                                match elemAddr lane with
                                | None -> ()
                                | Some a ->
                                    let eb = Array.zeroCreate bpe
                                    g.MemRead a eb 0 bpe
                                    let f = s.Format
                                    let one = if formatIsFloat f then 0x3F800000u else 1u
                                    vals.[3] <- one
                                    if f = Fmt.R8G8B8A8_UNORM then
                                        for c in 0 .. 3 do vals.[c] <- uint32 (BitConverter.SingleToInt32Bits(float32 eb.[c] / 255.0f))
                                    elif f = Fmt.R8G8B8A8_UINT then
                                        for c in 0 .. 3 do vals.[c] <- uint32 eb.[c]
                                    elif f = Fmt.R16G16B16A16_FLOAT then
                                        for c in 0 .. 3 do vals.[c] <- uint32 (BitConverter.SingleToInt32Bits(float32 (BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(eb, 2 * c)))))
                                    elif f = Fmt.R16_FLOAT then
                                        vals.[0] <- uint32 (BitConverter.SingleToInt32Bits(float32 (BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(eb, 0)))))
                                    elif f = Fmt.R16_UINT then vals.[0] <- uint32 (BitConverter.ToUInt16(eb, 0))
                                    elif f = Fmt.R8_UINT || f = Fmt.RAW then vals.[0] <- uint32 eb.[0]
                                    else
                                        for c in 0 .. ncomp - 1 do vals.[c] <- BitConverter.ToUInt32(eb, 4 * c)
                                let mutable k = 0
                                for c in comps do
                                    g.WriteResp32 inst k lane vals.[c]
                                    k <- k + 1
                    elif kind = 1 then
                        let exBase = mlen
                        for lane in 0 .. lanes - 1 do
                            if laneOn lane then
                                match elemAddr lane with
                                | None -> ()
                                | Some a ->
                                    let vals = Array.zeroCreate<uint32> 4
                                    let mutable k = 0
                                    for c in comps do
                                        vals.[c] <- pdw (exBase + k) lane
                                        k <- k + 1
                                    let eb = Array.zeroCreate bpe
                                    let f = s.Format
                                    // channels not present in the message keep memory contents
                                    g.MemRead a eb 0 bpe
                                    let present c = List.contains c comps
                                    if f = Fmt.R8G8B8A8_UNORM then
                                        for c in 0 .. 3 do
                                            if present c then
                                                let x = BitConverter.Int32BitsToSingle(int vals.[c])
                                                let x = if Single.IsNaN x then 0.0f else MathF.Min(1.0f, MathF.Max(0.0f, x))
                                                eb.[c] <- byte (MathF.Round(x * 255.0f, MidpointRounding.ToEven))
                                    elif f = Fmt.R8G8B8A8_UINT then
                                        for c in 0 .. 3 do if present c then eb.[c] <- byte vals.[c]
                                    elif f = Fmt.R16G16B16A16_FLOAT then
                                        for c in 0 .. 3 do
                                            if present c then
                                                let h = BitConverter.HalfToUInt16Bits(Half.op_Explicit (BitConverter.Int32BitsToSingle(int vals.[c])))
                                                BitConverter.TryWriteBytes(Span<byte>(eb, 2 * c, 2), h) |> ignore
                                    elif f = Fmt.R16_FLOAT then
                                        if present 0 then
                                            let h = BitConverter.HalfToUInt16Bits(Half.op_Explicit (BitConverter.Int32BitsToSingle(int vals.[0])))
                                            BitConverter.TryWriteBytes(Span<byte>(eb, 0, 2), h) |> ignore
                                    elif f = Fmt.R16_UINT then
                                        if present 0 then BitConverter.TryWriteBytes(Span<byte>(eb, 0, 2), uint16 vals.[0]) |> ignore
                                    elif f = Fmt.R8_UINT || f = Fmt.RAW then
                                        if present 0 then eb.[0] <- byte vals.[0]
                                    else
                                        for c in 0 .. ncomp - 1 do
                                            if present c then BitConverter.TryWriteBytes(Span<byte>(eb, 4 * c, 4), vals.[c]) |> ignore
                                    g.MemWrite a eb 0 bpe
                    else
                        let aop = mc &&& 0xF
                        let ret = rlen > 0
                        let nsrc = match aop with 5 | 6 | 15 -> 0 | 14 -> 2 | _ -> 1
                        let exBase = mlen
                        for lane in 0 .. lanes - 1 do
                            if laneOn lane then
                                match elemAddr lane with
                                | None -> if ret then g.WriteResp32 inst 0 lane 0u
                                | Some a ->
                                    if bpe <> 4 then unsupported "typed atomic on non-32-bit format"
                                    g.MemRead a buf 0 4
                                    let old = BitConverter.ToUInt32(buf, 0)
                                    let s0 = if nsrc >= 1 then pdw exBase lane else 0u
                                    let s1 = if nsrc >= 2 then pdw (exBase + 1) lane else 0u
                                    let nv = Group.Atomic aop old s0 s1
                                    BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), nv) |> ignore
                                    g.MemWrite a buf 0 4
                                    if ret then g.WriteResp32 inst 0 lane old
                let simdLanes () =
                    match (mc >>> 4) &&& 3 with
                    | 1 -> 16
                    | 2 -> 8
                    | _ -> unsupported "SIMD4x2 surface message"
                if sfid = Sfid.Hdc1 then
                    match mt with
                    | 0x01 -> surfaceRw true (simdLanes ())
                    | 0x09 -> surfaceRw false (simdLanes ())
                    | 0x02 -> untypedAtomic (if (mc >>> 4) &&& 1 <> 0 then 8 else 16) (mc &&& 0xF) false ((mc >>> 5) &&& 1 <> 0)
                    | 0x1b -> untypedAtomic (if (mc >>> 4) &&& 1 <> 0 then 8 else 16) (mc &&& 0xF) true ((mc >>> 5) &&& 1 <> 0)
                    | 0x05 -> typed 0
                    | 0x0d -> typed 1
                    | 0x06 -> typed 2
                    | 0x11 -> a64Rw true (simdLanes ())
                    | 0x19 -> a64Rw false (simdLanes ())
                    | 0x12 -> a64Atomic (mc &&& 0xF) false ((mc >>> 4) &&& 1 <> 0) ((mc >>> 5) &&& 1 <> 0)
                    | 0x1d -> a64Atomic (mc &&& 0xF) true false ((mc >>> 5) &&& 1 <> 0)
                    | 0x10 | 0x1a ->
                        let size = match (mc >>> 2) &&& 3 with 0 -> 1 | 1 -> 2 | _ -> 4
                        scattered (mt = 0x10) (if mc &&& 1 <> 0 then 16 else 8) size true
                    | 0x14 -> owordBlock true true true
                    | 0x15 -> owordBlock false true true
                    | _ -> unsupported ("HDC1 message type " + string mt)
                elif sfid = Sfid.Hdc0 then
                    match mt with
                    | 0 -> owordBlock true true false
                    | 1 -> owordBlock true false false
                    | 8 -> owordBlock false true false
                    | 5 -> surfaceRw true (simdLanes ())
                    | 13 -> surfaceRw false (simdLanes ())
                    | 3 | 11 -> scattered (mt = 3) (if mc &&& 1 <> 0 then 16 else 8) 4 false
                    | 4 | 12 ->
                        let size = match (mc >>> 2) &&& 3 with 0 -> 1 | 1 -> 2 | _ -> 4
                        scattered (mt = 4) (if mc &&& 1 <> 0 then 16 else 8) size false
                    | 6 -> untypedAtomic (if (mc >>> 4) &&& 1 <> 0 then 8 else 16) (mc &&& 0xF) false ((mc >>> 5) &&& 1 <> 0)
                    | 7 ->
                        // memory fence: everything is already globally visible
                        if g.DstHasReg inst then
                            for r in 0 .. rlen - 1 do Array.Clear(cur.Grf, (inst.Dst.Nr + r) * 32, 32)
                    | _ -> unsupported ("HDC0 message type " + string mt)
                else
                    match mt with
                    | 0 -> owordBlock true true false
                    | 1 -> owordBlock true false false
                    | _ -> unsupported ("HDC_RO message type " + string mt)
                false
            | _ -> unsupported ("send to SFID " + string sfid)

    // --- software scoreboard (strict mode) -----------------------------------
    //
    // Gfx12.0 model, following Mesa's brw_lower_scoreboard.cpp:
    //  * in-order instructions (all but send/math/sync) form one pipe on
    //    Gfx12.0 and get consecutive ordered addresses; RegDist N on an
    //    instruction at address c means every in-order instruction at
    //    address <= c - N has completed. An in-order producer more than 10
    //    addresses back is complete without a wait.
    //  * send and math are out-of-order: each must set an SBID ($n); a
    //    consumer of their destination needs $n.dst, an overwrite of their
    //    sources needs $n.src (or .dst). Setting an SBID that is still busy
    //    stalls until its previous op is done (Mesa allocates round-robin
    //    relying on this).
    //  * RaW needs the dependency; WaW too unless both writers are
    //    in-order; WaR only when the writer or the reader is out-of-order.
    //  * Wa_1407528679: an instruction executed with every channel disabled
    //    (not NoMask) does not perform its SWSB waits.
    //  * distances are counted on the path actually executed, as Mesa's
    //    dataflow does across CFG edges.
    // Tracked: the GRF and explicit accumulator operands (as Mesa does on
    // Gfx12.0's single pipe; flags and implicit accumulator use need no
    // SWSB there).

    member g.SendLens (inst: Inst) : struct (int * int * int) =
        let desc = if inst.DescIsReg then BitConverter.ToUInt32(cur.Arf, 1 * 128) else inst.DescImm
        let exDesc =
            if inst.ExDescIsReg then BitConverter.ToUInt32(cur.Arf, 1 * 128 + inst.ExDescSubNr) else inst.ExDescImm
        struct (int ((desc >>> 25) &&& 0xFu), g.ExMlen inst exDesc, int ((desc >>> 20) &&& 0x1Fu))

    member g.SwsbFootprint (inst: Inst) (reads: HashSet<int>) (writes: HashSet<int>) =
        let op = inst.Op
        let fmt = Ops.format op
        let addRange (set: HashSet<int>) (o: Operand) (n: int) =
            if o.File = File.Grf then
                for r in o.Nr .. min 127 (o.Nr + n - 1) do set.Add r |> ignore
        match fmt with
        | Format.Send ->
            let struct (mlen, exMlen, rlen) = g.SendLens inst
            addRange reads inst.Src0 mlen
            addRange reads inst.Src1 exMlen
            addRange writes inst.Dst rlen
        | Format.OneSrc | Format.TwoSrc | Format.ThreeSrc ->
            let three = (fmt = Format.ThreeSrc)
            for k in 0 .. numSources inst - 1 do
                let o = inst.Src k
                if o.File = File.Grf then
                    let size = Ty.sizeBytes o.Type
                    for i in 0 .. inst.ExecSize - 1 do
                        let struct (_, off) = g.SrcLoc o i (three && k = 2)
                        reads.Add (off / 32) |> ignore
                        reads.Add ((off + size - 1) / 32) |> ignore
                elif g.IsAcc o then
                    // explicit accumulator sources (Mesa tracks these; implicit
                    // accumulator use only matters across pipes, i.e. 12.5+)
                    let size = Ty.sizeBytes o.Type
                    for i in 0 .. inst.ExecSize - 1 do
                        let struct (_, off) = g.SrcLoc o i (three && k = 2)
                        let a = (off - 2 * 128) / 32
                        if a >= 0 && a < 10 then reads.Add (128 + a) |> ignore
                        let a2 = (off + size - 1 - 2 * 128) / 32
                        if a2 >= 0 && a2 < 10 then reads.Add (128 + a2) |> ignore
            let d = inst.Dst
            if Ops.hasDst op && d.File = File.Grf then
                let size = Ty.sizeBytes d.Type
                for i in 0 .. inst.ExecSize - 1 do
                    let struct (_, off) = g.DstLoc d i
                    writes.Add (off / 32) |> ignore
                    writes.Add ((off + size - 1) / 32) |> ignore
            elif Ops.hasDst op && g.IsAcc d then
                let size = Ty.sizeBytes d.Type
                for i in 0 .. inst.ExecSize - 1 do
                    let struct (_, off) = g.DstLoc d i
                    for o in [ off; off + size - 1 ] do
                        let a = (o - 2 * 128) / 32
                        if a >= 0 && a < 10 then writes.Add (128 + a) |> ignore
        | _ -> ()

    member g.SwsbHazard (msg: string) : 'a =
        raise (FaultExn { Va = 0UL; IsWrite = false; Size = 0; Ip = curIp; Thread = cur.Index
                          Message = "SWSB hazard: " + msg })

    // Gfx12.5 model (Mesa brw_lower_scoreboard.cpp for verx10 125):
    //  * in-order instructions run on one of three asynchronous pipes (float,
    //    int, long; Gen12Decode.execPipe125), each with its own ordered
    //    address counter. Instructions on one pipe complete in order; pipes
    //    do not complete in order relative to each other.
    //  * RegDist N with pipe P (F@N / I@N / L@N): every instruction on P at
    //    least N back (on P's counter) has completed. A@N: the same on every
    //    pipe. No pipe letter: the pipe given by the instruction's source
    //    types (Gen12Decode.syncPipe125); a send has none, so a RegDist on a
    //    send must name its pipe. A producer more than 10 back on its pipe
    //    (14 on the long pipe) is complete without a wait.
    //  * RaW always needs the dependency. WaW and WaR are only safe between
    //    instructions on the same pipe.
    //  * flag registers: dependencies across pipes need a RegDist (the
    //    hardware interlocks flags only within a pipe).
    //  * SBID tokens: 16, as on Gfx12.0 (32 only from Xe2).
    member g.SwsbCheck125 (t: Thread) (inst: Inst) =
        let s = t.Sb
        let rn (r: int) =
            if r < 128 then sprintf "r%d" r elif r < 138 then sprintf "acc%d" (r - 128) else sprintf "f%d" (r - 138)
        let pn (p: int) = match p with 1 -> "float" | 2 -> "int" | 3 -> "long" | _ -> "?"
        let op = inst.Op
        let sw = inst.Swsb
        let isSend = Ops.isSend op
        let unordered = isUnordered op
        let pipe = execPipe125 inst
        let inOrder = pipe <> Pipe.None
        let pi = pipe - 1
        let enabled = inst.NoMask || g.ExecMask inst false <> 0u
        if enabled then
            if sw.RegDist > 0 then
                let waitOn (q: int) =
                    s.PDone.[q] <- max s.PDone.[q] (s.PJp.[q] - int64 sw.RegDist)
                match sw.Pipe with
                | Pipe.Float | Pipe.Int | Pipe.Long -> waitOn (sw.Pipe - 1)
                | Pipe.All -> for q in 0 .. 2 do waitOn q
                | _ ->
                    let sp = syncPipe125 inst
                    if sp = Pipe.None then
                        g.SwsbHazard "RegDist without a pipe on a send (no defined sync pipe on Gfx12.5)"
                    waitOn (sp - 1)
            if sw.Mode = SbidMode.Dst then
                s.TokDstDone.[sw.Sbid] <- true
                s.TokSrcDone.[sw.Sbid] <- true
            elif sw.Mode = SbidMode.Src then s.TokSrcDone.[sw.Sbid] <- true
            if op = Ops.SYNC && inst.SyncFunc = 3 then           // sync.allwr
                for k in 0 .. 15 do s.TokDstDone.[k] <- true; s.TokSrcDone.[k] <- true
            elif op = Ops.SYNC && inst.SyncFunc = 2 then         // sync.allrd
                for k in 0 .. 15 do s.TokSrcDone.[k] <- true
            if sw.Mode = SbidMode.Set && not unordered then
                g.SwsbHazard (sprintf "SBID $%d set on an in-order instruction" sw.Sbid)
            let reads = HashSet<int>()
            let writes = HashSet<int>()
            g.SwsbFootprint inst reads writes
            // flags: predicate read, conditional-modifier write
            let flagReads = HashSet<int>()
            let flagWrites = HashSet<int>()
            if inst.PredControl <> 0 then flagReads.Add (138 + inst.FlagNr) |> ignore
            if inst.Cmod <> 0 && op <> OP_SEL && op <> Ops.IF && op <> Ops.WHILE then
                flagWrites.Add (138 + inst.FlagNr) |> ignore
            let maxDist (q: int) = if q = 2 then 14L else 10L
            let doneAt (q: int) (p: int64) = p <= s.PDone.[q] || s.PJp.[q] - p > maxDist q
            let dstDone (tok: int) (seq: int64) = s.TokSeq.[tok] <> seq || s.TokDstDone.[tok]
            let srcDone (tok: int) (seq: int64) = s.TokSeq.[tok] <> seq || s.TokSrcDone.[tok] || s.TokDstDone.[tok]
            let checkWriter (r: int) (what: string) (crossPipeOnly: bool) =
                match s.WKind.[r] with
                | 1uy when not (doneAt s.WPipe.[r] s.WJp.[r]) && not (crossPipeOnly && inOrder && s.WPipe.[r] = pi) ->
                    g.SwsbHazard (sprintf "%s %s written on the %s pipe at 0x%x, %d back on that pipe, without a wait"
                                    what (rn r) (pn (s.WPipe.[r] + 1)) s.WIp.[r] (s.PJp.[s.WPipe.[r]] - s.WJp.[r]))
                | 2uy when not (dstDone s.WTok.[r] s.WSeq.[r]) ->
                    g.SwsbHazard (sprintf "%s %s written by out-of-order instruction at 0x%x without waiting $%d.dst"
                                    what (rn r) s.WIp.[r] s.WTok.[r])
                | _ -> ()
            let checkReaders (r: int) =
                for q in 0 .. 2 do
                    let rj = s.PRJp.[q].[r]
                    if rj > Int64.MinValue && not (inOrder && q = pi) && not (doneAt q rj) then
                        g.SwsbHazard (sprintf "write of %s read on the %s pipe %d back on that pipe without a wait"
                                        (rn r) (pn (q + 1)) (s.PJp.[q] - rj))
            for r in reads do checkWriter r "read of" false
            for r in flagReads do checkWriter r "read of" true
            for r in Seq.append writes flagWrites do
                checkWriter r "write of" true
                checkReaders r
                for struct (tok, seq, ip) in s.RUnord.[r] do
                    if not (srcDone tok seq) then
                        g.SwsbHazard (sprintf "write of %s still being read by out-of-order instruction at 0x%x without waiting $%d.src" (rn r) ip tok)
                s.RUnord.[r].Clear()
            if unordered && not (isSend && inst.Eot) then
                if sw.Mode <> SbidMode.Set then
                    g.SwsbHazard "out-of-order instruction (send/math) without an SBID set"
                let tok = sw.Sbid
                let seq = s.NextSeq
                s.NextSeq <- seq + 1L
                s.TokSeq.[tok] <- seq
                s.TokSrcDone.[tok] <- false
                s.TokDstDone.[tok] <- false
                for r in writes do
                    s.WKind.[r] <- 2uy; s.WTok.[r] <- tok; s.WSeq.[r] <- seq; s.WIp.[r] <- curIp
                // the predicate is sampled at issue (Mesa records an
                // out-of-order instruction's flag read as an ordered source
                // dependency), so only its GRF reads stay in flight
                for r in reads do
                    s.RUnord.[r].RemoveAll(fun (struct (tk, sq, _)) -> srcDone tk sq) |> ignore
                    s.RUnord.[r].Add(struct (tok, seq, curIp))
            elif inOrder then
                let c = s.PJp.[pi]
                for r in Seq.append writes flagWrites do
                    s.WKind.[r] <- 1uy; s.WPipe.[r] <- pi; s.WJp.[r] <- c; s.WIp.[r] <- curIp
                for r in Seq.append reads flagReads do s.PRJp.[pi].[r] <- c
        if inOrder then s.PJp.[pi] <- s.PJp.[pi] + 1L

    member g.SwsbCheck (t: Thread) (inst: Inst) =
        let s = t.Sb
        let rn (r: int) = if r < 128 then sprintf "r%d" r else sprintf "acc%d" (r - 128)
        let op = inst.Op
        let sw = inst.Swsb
        let isSend = Ops.isSend op
        let unordered = isUnordered op
        let inOrder = not unordered && op <> Ops.SYNC
        let c = s.Jp
        let enabled = inst.NoMask || g.ExecMask inst false <> 0u
        if enabled then
            if sw.RegDist > 0 then s.DoneUpTo <- max s.DoneUpTo (c - int64 sw.RegDist)
            if sw.Mode = SbidMode.Dst then
                s.TokDstDone.[sw.Sbid] <- true
                s.TokSrcDone.[sw.Sbid] <- true
            elif sw.Mode = SbidMode.Src then s.TokSrcDone.[sw.Sbid] <- true
            if op = Ops.SYNC && inst.SyncFunc = 3 then           // sync.allwr
                for k in 0 .. 15 do s.TokDstDone.[k] <- true; s.TokSrcDone.[k] <- true
            elif op = Ops.SYNC && inst.SyncFunc = 2 then         // sync.allrd
                for k in 0 .. 15 do s.TokSrcDone.[k] <- true
            if sw.Mode = SbidMode.Set && not unordered then
                g.SwsbHazard (sprintf "SBID $%d set on an in-order instruction" sw.Sbid)
            let reads = HashSet<int>()
            let writes = HashSet<int>()
            g.SwsbFootprint inst reads writes
            let inOrderDone (p: int64) = p <= s.DoneUpTo || c - p > 10L
            let dstDone (tok: int) (seq: int64) = s.TokSeq.[tok] <> seq || s.TokDstDone.[tok]
            let srcDone (tok: int) (seq: int64) = s.TokSeq.[tok] <> seq || s.TokSrcDone.[tok] || s.TokDstDone.[tok]
            let checkWriter (r: int) (what: string) =
                match s.WKind.[r] with
                | 1uy when not (inOrderDone s.WJp.[r]) ->
                    g.SwsbHazard (sprintf "%s %s written by in-order instruction at 0x%x, %d back, without RegDist <= %d"
                                    what (rn r) s.WIp.[r] (c - s.WJp.[r]) (c - s.WJp.[r]))
                | 2uy when not (dstDone s.WTok.[r] s.WSeq.[r]) ->
                    g.SwsbHazard (sprintf "%s %s written by out-of-order instruction at 0x%x without waiting $%d.dst"
                                    what (rn r) s.WIp.[r] s.WTok.[r])
                | _ -> ()
            for r in reads do checkWriter r "read of"
            for r in writes do
                // WaW between in-order instructions is safe: Gfx12.0 has a
                // single in-order pipe that retires in order (brw's generator
                // relies on this inside its multi-instruction expansions).
                if not (inOrder && s.WKind.[r] = 1uy) then checkWriter r "write of"
                for struct (tok, seq, ip) in s.RUnord.[r] do
                    if not (srcDone tok seq) then
                        g.SwsbHazard (sprintf "write of %s still being read by out-of-order instruction at 0x%x without waiting $%d.src" (rn r) ip tok)
                s.RUnord.[r].Clear()
                if unordered && s.RJp.[r] > Int64.MinValue && not (inOrderDone s.RJp.[r]) then
                    g.SwsbHazard (sprintf "out-of-order write of %s read by an in-order instruction %d back without RegDist" (rn r) (c - s.RJp.[r]))
            if unordered && not (isSend && inst.Eot) then
                if sw.Mode <> SbidMode.Set then
                    g.SwsbHazard "out-of-order instruction (send/math) without an SBID set"
                let tok = sw.Sbid
                let seq = s.NextSeq
                s.NextSeq <- seq + 1L
                // a busy SBID stalls the setter until its previous op is done
                s.TokSeq.[tok] <- seq
                s.TokSrcDone.[tok] <- false
                s.TokDstDone.[tok] <- false
                for r in writes do
                    s.WKind.[r] <- 2uy; s.WTok.[r] <- tok; s.WSeq.[r] <- seq; s.WIp.[r] <- curIp
                for r in reads do
                    s.RUnord.[r].RemoveAll(fun (struct (tk, sq, _)) -> srcDone tk sq) |> ignore
                    s.RUnord.[r].Add(struct (tok, seq, curIp))
            elif inOrder then
                for r in writes do
                    s.WKind.[r] <- 1uy; s.WJp.[r] <- c; s.WIp.[r] <- curIp
                for r in reads do s.RJp.[r] <- c
        if inOrder then s.Jp <- c + 1L

    // --- thread stepping ---------------------------------------------------

    /// Execute one instruction of t. Returns false if t is blocked.
    member g.Step (t: Thread) : bool =
        cur <- t
        let ip = t.Ip
        curIp <- ip
        // channels waiting for this IP become active
        for c in 0 .. 31 do
            if not t.Active.[c] && t.Wait.[c] = ip && (t.Dispatch >>> c) &&& 1u <> 0u then
                t.Active.[c] <- true
                t.Wait.[c] <- 0UL
        let ci = g.Fetch ip
        let inst = ci.Inst
        curInst <- inst
        if not (isNull traceHook) then traceHook.Invoke(t.Index, ip, inst)
        let op = inst.Op
        if op = Ops.SYNC && inst.SyncFunc = 0xe && t.BarrierGen >= barrierGen then
            false // sync.bar: wait for the barrier to complete
        else
            if st.StrictSwsb then
                if st.Dev.Verx10 >= 125 then g.SwsbCheck125 t inst else g.SwsbCheck t inst
            t.Instrs <- t.Instrs + 1L
            let fmt = Ops.format op
            match fmt with
            | Format.Branch1 | Format.Branch2 ->
                t.Ip <- g.ExecBranch inst ci.Size
            | Format.Send ->
                if g.ExecSend inst then t.Done <- true
                t.Ip <- ip + uint64 ci.Size
            | Format.Nop ->
                t.Ip <- ip + uint64 ci.Size
            | Format.Illegal -> unsupported "illegal opcode"
            | _ ->
                if op = Ops.SYNC then
                    if inst.SyncFunc = 0xe then t.BarrierGen <- -1
                    elif inst.SyncFunc = 0xf then unsupported "sync.host"
                elif op = Ops.WAIT then ()
                elif op = Ops.DPAS then unsupported "dpas"
                else g.ExecAlu inst
                t.Ip <- ip + uint64 ci.Size
            if not (isNull grfHook) then grfHook.Invoke(t.Index, t.Grf)
            true

    member g.Run (maxSteps: int64) : EuResult =
        let mutable steps = 0L
        let mutable result = None
        let total () = threads |> Array.sumBy (fun t -> t.Instrs)
        try
            while result.IsNone do
                let mutable progressed = false
                let mutable live = 0
                for t in threads do
                    if not t.Done then
                        live <- live + 1
                        // run a burst until blocked, done or 64 instructions
                        let mutable n = 0
                        let mutable go = true
                        while go && n < 64 && not t.Done && steps < maxSteps do
                            if g.Step t then
                                progressed <- true
                                n <- n + 1
                                steps <- steps + 1L
                            else go <- false
                if live = 0 then result <- Some (Completed (total ()))
                elif steps >= maxSteps then result <- Some (StepLimit (total ()))
                elif not progressed then result <- Some (StepLimit (total ()))
            result.Value
        with
        | FaultExn f -> Fault f
        | UnsupportedExn m -> Unsupported (curIp, m)

/// Run one thread group to completion (or fault / step limit). Threads run
/// in order, interleaved at bursts and barriers; SLM is fresh per call.
let runThreadGroup (mem: IEuMemory) (st: EuState) (threads: EuThreadInit[]) (maxSteps: int64) : EuResult =
    if st.InstructionBase <> icacheBase then
        icache.Clear()
        icacheBase <- st.InstructionBase
    let start = st.InstructionBase + st.KernelStartOffset
    let ts = threads |> Array.mapi (fun i ti -> let t = Thread(i, ti, start) in t.InitArf (if isNull st.PixelMasks then ti.ChannelMask else st.PixelMasks.[i]); t)
    let g = Group(mem, st, ts)
    g.Run maxSteps
