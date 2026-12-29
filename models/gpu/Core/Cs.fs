/// Gen9 and Gen12 command streamer: per-engine state and the MI /
/// PIPE_CONTROL / 2D command parser that executes a context's ring and
/// batch buffers on guest memory through GGTT / PPGTT (Ppgtt.fs).
///
/// Execution is driven by Execlists.fs in model-time slices: `run` executes
/// commands until the engine's local clock passes a deadline, the ring is
/// empty (TAIL reached), a poll-mode semaphore is unsatisfied, an
/// arbitration point is reached while a new ELSP submission is pending, or
/// the engine halts (error / STOP_RING).
///
/// References: i915 intel_gpu_commands.h, gen8_engine_cs.c, intel_lrc.c;
/// Mesa genxml gen120.xml (field layouts, CmdTable.fs); IGT igt_dummyload.c.
module FakeGpu.Cs

open System
open System.Collections.Generic
open FakeGpu.Ppgtt

type EngineDef =
    { Name: string; Base: int; Bank: int; Bit: int; Class: int; Inst: int
      EnableReg: int; EnableShift: int; MaskReg: int; MaskShift: int
      /// GEN6_GDRST domain bit (GEN11_GRDOM_*).
      ResetBit: uint32
      /// CmdTable engine flag: 1 render, 2 blitter, 4 video, 0 MI/GSC only.
      CmdFlag: int
      /// GEN12_*_AUX_INV register (self-clearing AUX table invalidate).
      AuxInv: int }

/// ADL-S / ADL-P engines (rcs0, bcs0, vcs0, vcs2, vecs0).
let adlEngines =
    [| { Name = "rcs0"; Base = 0x2000; Bank = 0; Bit = 0; Class = 0; Inst = 0
         EnableReg = 0x190030; EnableShift = 16; MaskReg = 0x190090; MaskShift = 16
         ResetBit = 1u <<< 1; CmdFlag = 1; AuxInv = 0x4208 }
       { Name = "bcs0"; Base = 0x22000; Bank = 0; Bit = 15; Class = 3; Inst = 0
         EnableReg = 0x190030; EnableShift = 0; MaskReg = 0x1900A0; MaskShift = 16
         ResetBit = 1u <<< 2; CmdFlag = 2; AuxInv = 0x4248 }
       { Name = "vcs0"; Base = 0x1C0000; Bank = 1; Bit = 0; Class = 1; Inst = 0
         EnableReg = 0x190034; EnableShift = 16; MaskReg = 0x1900A8; MaskShift = 16
         ResetBit = 1u <<< 5; CmdFlag = 4; AuxInv = 0x4218 }
       { Name = "vcs2"; Base = 0x1D0000; Bank = 1; Bit = 2; Class = 1; Inst = 2
         EnableReg = 0x190034; EnableShift = 16; MaskReg = 0x1900AC; MaskShift = 16
         ResetBit = 1u <<< 7; CmdFlag = 4; AuxInv = 0x4298 }
       { Name = "vecs0"; Base = 0x1C8000; Bank = 1; Bit = 31; Class = 2; Inst = 0
         EnableReg = 0x190034; EnableShift = 0; MaskReg = 0x1900D0; MaskShift = 16
         ResetBit = 1u <<< 13; CmdFlag = 4; AuxInv = 0x4238 } |]

/// KBL GT2: RCS/BCS share GT0, VCS uses GT1 and VECS uses GT3.
/// Media rings implement MI submission, not the Gen12 codec packets.
let private gen9Engines =
    let engine i mmio bank shift reset =
        { adlEngines.[i] with
            Base = mmio; Bank = bank; Bit = 2 * bank + shift / 16
            EnableReg = Regs.I915_GEN8_GT_IER + bank * 16; EnableShift = shift
            MaskReg = Regs.I915_GEN8_GT_IMR + bank * 16; MaskShift = shift
            ResetBit = reset; AuxInv = -1 }
    [| engine 0 0x2000  0 0  2u
       engine 1 0x22000 0 16 8u
       engine 2 0x12000 1 0  4u
       engine 4 0x1A000 3 0  16u |]

/// DG2 (Xe-HPG, IP 12.55) engines: rcs0, bcs0, vcs0, vcs2, vecs0, vecs1 and
/// ccs0-3 (i915 v7.0 intel_engine_cs.c intel_engines[], intel_gt_regs.h).
/// Every CCS shares GRDOM_RENDER with rcs0 (a render-domain reset takes all
/// of them); CCS interrupts: enable GEN12_CCS_RSVD_INTR_ENABLE 0x190048
/// (one class enable in 31:16), masks GEN12_CCS0_CCS1 / CCS2_CCS3_INTR_MASK
/// (even instance in 31:16).  All four CCS are listed; fused-off ones just
/// never get work (i915 decides from the fuse registers).
let dg2Engines =
    let ccs i =
        { Name = $"ccs{i}"; Base = [| 0x1A000; 0x1C000; 0x1E000; 0x26000 |].[i]; Bank = 0; Bit = 4 + i
          Class = 5; Inst = i; EnableReg = 0x190048; EnableShift = 16
          MaskReg = (if i < 2 then 0x190100 else 0x190104); MaskShift = (if i % 2 = 0 then 16 else 0)
          ResetBit = 1u <<< 1; CmdFlag = 1; AuxInv = 0x42C8 }
    Array.append adlEngines
        [| { Name = "vecs1"; Base = 0x1D8000; Bank = 1; Bit = 30; Class = 2; Inst = 1
             EnableReg = 0x190034; EnableShift = 0; MaskReg = 0x1900D0; MaskShift = 0
             ResetBit = 1u <<< 14; CmdFlag = 4; AuxInv = 0x4238 }
           ccs 0; ccs 1; ccs 2; ccs 3 |]

/// MTL adds CCS0 to the primary GT and GSCCS to the standalone media GT.
/// The latter reports OTHER class, instance 6, via the CSME interrupt.
let mtlEngines =
    Array.append adlEngines
        [| dg2Engines |> Array.find (fun d -> d.Class = 5 && d.Inst = 0)
           { Name = "gsc0"; Base = 0x11A000; Bank = 0; Bit = 31; Class = 4; Inst = 6
             EnableReg = 0x190044; EnableShift = 0; MaskReg = 0x1900F4; MaskShift = 0
             ResetBit = 1u <<< 21; CmdFlag = 0; AuxInv = -1 } |]

let mediaEngine (d: EngineDef) = d.Class = 1 || d.Class = 2 || d.Class = 4

/// The engine table of this device's platform (indices are engine slots:
/// Execlists Eng.Idx, Gpu.GtPending).
let enginesOf (g: Gpu) =
    if g.Desc.GraphicsVer = 900 then gen9Engines
    elif g.Desc.IsDgfx then dg2Engines
    elif g.Desc.HasMediaGt then mtlEngines
    else adlEngines

// GT engine interrupt bits (intel_gt_regs.h)
let GT_RENDER_USER_INTERRUPT = 1u
let GT_CONTEXT_SWITCH_INTERRUPT = 1u <<< 8
let GT_WAIT_SEMAPHORE_INTERRUPT = 1u <<< 11
let GT_CS_MASTER_ERROR_INTERRUPT = 1u <<< 15

// Engine register offsets (intel_engine_regs.h)
let RING_TAIL = 0x30
let RING_HEAD = 0x34
let RING_START = 0x38
let RING_CTL = 0x3C
let RING_IPEIR = 0x64
let RING_IPEHR = 0x68
let RING_INSTDONE = 0x6C
let RING_ACTHD = 0x74
let RING_ACTHD_UDW = 0x5C
let RING_HWS_PGA = 0x80
let RING_MI_MODE = 0x9C
let RING_EIR = 0xB0
let RING_EMR = 0xB4
let RING_ESR = 0xB8
let RING_BB_STATE = 0x110
let RING_BBADDR = 0x140
let RING_BBADDR_UDW = 0x168
let RING_CONTEXT_CONTROL = 0x244
let RING_EXECLIST_STATUS_LO = 0x234
let RING_EXECLIST_STATUS_HI = 0x238
let RING_MODE_GEN7 = 0x29C
let RING_TIMESTAMP = 0x358
let RING_CONTEXT_STATUS_PTR = 0x3A0
let RING_CTX_TIMESTAMP = 0x3A8
let RING_PREDICATE_RESULT = 0x3B8
let MI_PREDICATE_RESULT_2 = 0x3BC
let MI_PREDICATE_SRC0 = 0x400
let MI_PREDICATE_SRC1 = 0x408
let MI_PREDICATE_DATA = 0x410
let MI_PREDICATE_RESULT = 0x418
let RING_FORCE_TO_NONPRIV = 0x4D0
let EXECLIST_SQ = 0x510
let EXECLIST_CONTROL = 0x550
let CS_GPR0 = 0x600
let STOP_RING = 1u <<< 8
let MODE_IDLE = 1u <<< 9
/// RING_EIR / EMR: I915_ERROR_INSTRUCTION.
let ERROR_INSTRUCTION = 1u
/// BCS_SWCTRL (blitter tiling select for XY_SRC_COPY / XY_COLOR).
let BCS_SWCTRL = 0x22200

/// CS timestamp: 19.2 MHz crystal (RPM_CONFIG0 reports it, see Gt.fs).
let tsTicks (ns: int64) = uint64 (ns / 1000L) * 192UL / 10UL + uint64 (ns % 1000L) * 192UL / 10000UL

/// Engine interrupt: latch enabled, unmasked bits and flag the bank.
let raise (g: Gpu) (idx: int) (bits: uint32) =
    let e = (enginesOf g).[idx]
    let enabled = (g.U32 e.EnableReg >>> e.EnableShift) &&& 0xFFFFu
    let masked = (g.U32 e.MaskReg >>> e.MaskShift) &&& 0xFFFFu
    let b = bits &&& enabled &&& ~~~masked
    if g.Desc.GraphicsVer = 900 then
        let event = (bits &&& ~~~masked) <<< e.MaskShift
        if event <> 0u then
            let iir = e.EnableReg - 4
            g.Put(iir, g.U32 iir ||| event)
            Irq.updateLine g
    elif b <> 0u then
        g.GtPending.[idx] <- g.GtPending.[idx] ||| b
        let r = 0x190018 + 4 * e.Bank
        g.Put(r, g.U32 r ||| (1u <<< e.Bit))
        Irq.updateLine g

/// A batch buffer level being executed.
[<AllowNullLiteral>]
type Frame(va: uint64, space: Space, priv: bool, limit: uint64) =
    member val Va = va with get, set
    member val Space = space with get, set
    member val Priv = priv with get, set
    /// End address for size-limited buffers (INDIRECT_CTX); 0 = until BB_END.
    member _.Limit = limit

/// Execution state saved with a context when it is switched out mid-batch
/// (the hardware keeps it in the context image's BB state).
type SavedExec = { Head: uint32; Frames: Frame list; Arb: bool }

/// Render / compute front-end state. On the Gen9 RCS each instance belongs to
/// one context and moves by reference between Eng.Frontend (loaded) and
/// Eng.Frontends (switched out). The hardware keeps it in the engine part of
/// the context image, whose layout is not modelled. Stamp (the CTX_TIMESTAMP
/// written to the image by the last save) and Space (its PPGTT) tie it to
/// that image.
[<AllowNullLiteral>]
type Frontend(diag: Render.RDiag) =
    member val Render = Render.RState(diag)
    member val Compute = Compute.CsState()
    member val Stamp = 0u with get, set
    member val Space = Ggtt with get, set

type Stop =
    | Budget
    | Tail
    | Blocked
    | ArbPoint
    | Halted

type Eng(def: EngineDef, idx: int) =
    let renderDiag = Render.RDiag()
    member _.Def = def
    member _.Idx = idx
    /// Command set of the engine's GT: Gen12 (gen120.xml) or, on Xe-HP
    /// and Xe-LPG (DG2/MTL), gen125.xml (CmdTableXeHp).
    member val XeHp = false with get, set
    member val Gen9 = false with get, set
    /// Before Gen11 four successive writes to a single ELSP latch a pair.
    member val ElspDword = 0 with get, set
    member val ElspPort1 = 0UL with get, set
    member val ElspHigh = 0u with get, set
    member val ElspSlot = 1 with get, set
    member this.Timestamp(ns: int64) =
        if this.Gen9 then uint64 ns * 3UL / 125UL else tsTicks ns
    // --- execlists ---
    /// Current element list (ELSP port descriptors) and the running port.
    member val Ports : uint64[] = [| 0UL; 0UL |] with get, set
    member val PortIdx = 0 with get, set
    /// A context is loaded (between restore and save).
    member val Active = false with get, set
    member val Desc = 0UL with get, set
    member val Lrca = 0UL with get, set
    member val Space = Ggtt with get, set
    /// Register slots of the loaded image: (dword index in the state page, register).
    member val Slots : struct (int * int)[] = [||] with get, set
    /// ELSP load not yet taken by the hardware.
    member val Pending : uint64[] = null with get, set
    member val CsbWrite = 11 with get, set
    member val Saved = Dictionary<uint64, SavedExec>()
    /// Gen9 RCS only: front-end state of the switched-out contexts by LRCA;
    /// the loaded context has no entry. Null until the first save, and
    /// always on other engines.
    member val Frontends : Dictionary<uint64, Frontend> = null with get, set
    // --- command streamer ---
    member val RingStart = 0UL with get, set
    member val RingSize = 4096 with get, set
    member val Head = 0u with get, set
    member val Tail = 0u with get, set
    member val Frames = Stack<Frame>()
    member val WaQueue = Queue<Frame>()
    member val Arb = true with get, set
    member val SetPred = 0u with get, set
    /// Blocked on a semaphore: next poll and backoff.
    member val Waiting = false with get, set
    member val SemIrqSent = false with get, set
    member val PollNs = 1000L with get, set
    member val Hung = false with get, set
    /// Engine-local clock (model ns) and the time execution is due next.
    member val Time = 0L with get, set
    member val NextDue = Int64.MaxValue with get, set
    /// CTX_TIMESTAMP: value at restore and when the context started.
    member val CtxTsBase = 0UL with get, set
    member val CtxStartNs = 0L with get, set
    member val LogCount = 0 with get, set
    member val Cmds = 0L with get, set
    member val Submits = 0L with get, set
    /// Scheduled by the GuC firmware (GuC submission) instead of ELSP.
    member val GucOwned = false with get, set
    /// VDBox (MFX + VDEnc) state (video engines).
    member val Media = FakeGpu.Media.Vdbox.VState()
    /// Live GPGPU and 3D front-end state (render engine). On the Gen9 RCS
    /// it is owned by the loaded context, and null after a save or reset
    /// until the next restore.
    member val Frontend : Frontend = Frontend(renderDiag) with get, set
    /// Default front-end state, for a context without a saved one.
    member _.NewFrontend() = Frontend(renderDiag)
    member this.Compute = this.Frontend.Compute
    member this.Render = this.Frontend.Render
    member val LoggedPrimitive = false with get, set
    member this.Reg(off: int) = def.Base + off
    member this.Idle = not this.Active

let private log (g: Gpu) (e: Eng) (msg: string) =
    if e.LogCount < 64 then
        e.LogCount <- e.LogCount + 1
        g.Log($"[vfio-fakegpu] i915 gt {e.Def.Name} " + msg)

// ------------------------------------------------------------ helpers ----

let inline private addr48 (lo: uint32) (hi: uint32) = ((uint64 (hi &&& 0xFFFFu) <<< 32) ||| uint64 lo)

let gpr (g: Gpu) (e: Eng) (n: int) =
    let r = e.Reg(CS_GPR0 + 8 * n)
    (uint64 (g.U32(r + 4)) <<< 32) ||| uint64 (g.U32 r)
let setGpr (g: Gpu) (e: Eng) (n: int) (v: uint64) =
    let r = e.Reg(CS_GPR0 + 8 * n)
    g.Put(r, uint32 v)
    g.Put(r + 4, uint32 (v >>> 32))
let private reg64 (g: Gpu) (r: int) = (uint64 (g.U32(r + 4)) <<< 32) ||| uint64 (g.U32 r)

/// Current position of the streamer (for ACTHD / error state).
let acthd (e: Eng) =
    if e.Frames.Count > 0 then e.Frames.Peek().Va else e.RingStart + uint64 e.Head

/// Privileged MMIO for a non-privileged (PPGTT) batch: LRI / LRR / LRM
/// writes to these are dropped unless a RING_FORCE_TO_NONPRIV slot covers
/// them.  Everything else (3D / media / L3 / HDC state such as L3ALLOC
/// 0xB134, CACHE_MODE_0/1, CS_DEBUG_MODE2 0x20D8, GFX_AUX_TABLE_BASE_ADDR
/// 0x4200, the CS GPRs and predicate registers) is user-writable, as Mesa's
/// iris / anv rely on: they program these from user batches on Gen9-12 with
/// no kernel whitelist and no command parser.  The privileged set follows
/// the hardware's protection classes as evidenced by i915: every register
/// i915 must FORCE_TO_NONPRIV for userspace on gen9-12 (intel_workarounds.c
/// *_whitelist_build: CS_CHICKEN1, CTX_PREEMPT_REG, COMMON_SLICE_CHICKEN*,
/// HDC/half-slice/sampler chickens, L3SQCREG4, SLICE_COMMON_ECO_CHICKEN1,
/// PS_* statistics) plus ring / context / execlist control, GT-global
/// control (reset, PM, forcewake, interrupts, GuC/TLB, fences, GGTT) and
/// display.
let private privileged (g: Gpu) (e: Eng) (r: int) =
    let ringCtlAt (b: int) =
        let o = r - b
        o >= 0 && o < 0x1000
        && (o < 0x40                                              // RING_TAIL/HEAD/START/CTL ...
            || o = 0x80 || o = 0x98 || o = 0x9C || o = 0xA8       // HWS_PGA, HWSTAM, MI_MODE, IMR
            || (o >= 0xB0 && o < 0xBC)                            // EIR / EMR / ESR
            || o = 0x244 || o = 0x248 || o = 0x29C                // CONTEXT_CONTROL, CTX_PREEMPT, RING_MODE
            || (o >= 0x220 && o < 0x230)                          // PP_DIR_*
            || (o >= 0x270 && o < 0x2B0) || o = 0x3A8             // PDPs, CTX timestamp
            || o = 0x3A0 || (o >= 0x370 && o < 0x3A0)             // CSB pointer / buffer
            || (o >= 0x4D0 && o < 0x560)                          // FORCE_TO_NONPRIV, ELSQ, EXECLIST_CONTROL
            || o = 0x580)                                         // CS_CHICKEN1 (rcs 0x2580)
    // any engine's ring / context control, not just the executing one
    let ringCtl = enginesOf g |> Array.exists (fun d -> ringCtlAt d.Base)
    let chicken =
        (r >= 0x7010 && r < 0x701C)                               // COMMON_SLICE_CHICKEN1/2, 0x7018
        || (r >= 0x7300 && r < 0x7320)                            // COMMON_SLICE_CHICKEN3, HDC_CHICKEN1, ECO_CHICKEN1
        || (r >= 0xE180 && r < 0xE200)                            // SAMPLER_MODE, HALF_SLICE_CHICKEN*
        || r = 0xB118                                             // L3SQCREG4
        || (r >= 0x2348 && r < 0x2360 && e.Def.Class = 0)         // PS_DEPTH / PS_INVOCATION_COUNT
    let gtGlobal =
        r < 0x2000
        || (r >= 0x9000 && r < 0x9800)                            // GDRST, GT mode / power control
        || (r >= 0xA000 && r < 0xB000)                            // PM, RC6, forcewake
        || (r >= 0xC000 && r < 0xD000)                            // GuC, TLB invalidation, fault regs
        || (r >= 0x40000 && r < 0x100000)                         // display
        || (r >= 0x100000 && r < 0x110000)                        // fence registers
        || r >= 0x130000                                          // GT interrupts, media wells, GGTT
    (ringCtl || chicken || gtGlobal)
    // Blitter tiling select stays user-accessible on the copy engine (IGT
    // gem_blits writes it from unprivileged batches for Y-tiled XY_SRC_COPY).
    && not (e.Def.Class = 3 && r = BCS_SWCTRL)
    // The CS general purpose registers (engine base + 0x600..0x67F) of every
    // engine are user state, also on the media engines above 0x130000: iHD
    // runs MI_MATH / MI_ATOMIC status sequences on GPR0/GPR4 of vcs from its
    // non-privileged encode batches (CodechalEncoderState status counter).
    && not (enginesOf g |> Array.exists (fun d -> r >= d.Base + 0x600 && r < d.Base + 0x680))

let private forcedNonpriv (g: Gpu) (e: Eng) (r: int) =
    let b = e.Def.Base
    let mutable ok = false
    for i in 0 .. 15 do
        let v = g.U32(b + RING_FORCE_TO_NONPRIV + 4 * i)
        let a = int (v &&& 0x03FFFFFCu)
        let n = match v &&& 3u with 0u -> 1 | 1u -> 4 | 2u -> 16 | _ -> 64
        let access = (v >>> 28) &&& 3u
        if v &&& (1u <<< 30) = 0u && (access = 0u || access = 2u) && r >= a && r < a + 4 * n then ok <- true
    ok

/// Whether a non-privileged batch's register write takes effect.
let private nonprivWriteOk (g: Gpu) (e: Eng) (r: int) =
    not (privileged g e r) || forcedNonpriv g e r

let private regOk (g: Gpu) (r: int) = r >= 0 && int64 r + 4L <= g.Bar0Len && r < Regs.I915_GGTT_BASE

// ---------------------------------------------------------- MI_MATH ----

type private Alu() =
    member val Acc = 0UL with get, set
    member val A = 0UL with get, set
    member val B = 0UL with get, set
    member val Zf = 0UL with get, set
    member val Cf = 0UL with get, set

let private aluOp (g: Gpu) (e: Eng) (s: Alu) (ins: uint32) =
    let opc = ins >>> 20
    let op1 = int ((ins >>> 10) &&& 0x3FFu)
    let op2 = int (ins &&& 0x3FFu)
    let read (o: int) =
        match o with
        | x when x < 16 -> gpr g e x
        | 0x20 -> s.A
        | 0x21 -> s.B
        | 0x31 -> s.Acc
        | 0x32 -> s.Zf
        | 0x33 -> s.Cf
        | _ -> 0UL
    let setFlags (r: uint64) (carry: bool) =
        s.Acc <- r
        s.Zf <- (if r = 0UL then UInt64.MaxValue else 0UL)
        s.Cf <- (if carry then UInt64.MaxValue else 0UL)
    match opc with
    | 0x000u -> true
    | 0x080u | 0x480u ->
        let v = read op2
        let v = if opc = 0x480u then ~~~v else v
        (if op1 = 0x20 then s.A <- v elif op1 = 0x21 then s.B <- v)
        true
    | 0x081u | 0x481u ->
        let v = if opc = 0x481u then 1UL else 0UL
        (if op1 = 0x20 then s.A <- v elif op1 = 0x21 then s.B <- v)
        true
    | 0x100u -> let r = s.A + s.B in setFlags r (r < s.A); true
    | 0x101u -> setFlags (s.A - s.B) (s.A < s.B); true
    | 0x102u -> setFlags (s.A &&& s.B) false; true
    | 0x103u -> setFlags (s.A ||| s.B) false; true
    | 0x104u -> setFlags (s.A ^^^ s.B) false; true
    | 0x180u | 0x580u ->
        let v = read op2
        let v = if opc = 0x580u then ~~~v else v
        if op1 < 16 then setGpr g e op1 v
        true
    | _ -> false

// ---------------------------------------------------- command length ----

/// MI opcodes Gen12 decodes (others are invalid instructions).
let private miValid =
    let s = HashSet<uint32>()
    for o in [ 0x00; 0x01; 0x02; 0x03; 0x04; 0x05; 0x06; 0x07; 0x08; 0x09; 0x0A; 0x0B; 0x0C; 0x0D; 0x0E; 0x0F
               0x12; 0x13; 0x14; 0x18; 0x19; 0x1A; 0x1B; 0x1C; 0x1D; 0x20; 0x21; 0x22; 0x23; 0x24; 0x26
               0x27; 0x28; 0x29; 0x2A; 0x2B; 0x2C; 0x2D; 0x2E; 0x2F; 0x31; 0x36 ] do s.Add(uint32 o) |> ignore
    s

/// Gen9 render state (gen90.xml and inherited packets). Use Gen9 lengths
/// even for opcodes shared with Xe; the SO declaration list has a 9-bit
/// length. The fixed-function path programs Render.RState and executes
/// primitive assembly/statistics, including i915's initial null draw.
let private gen9RenderCmd (h: uint32) =
    let packet name = struct (int (h &&& 0xFFu) + 2, name)
    match h with
    | 0x61020001u -> packet "STATE_SIP"
    | 0x680B0000u | 0x680B0001u -> struct (1, "3DSTATE_VF_STATISTICS")
    | 0x78040001u -> packet "3DSTATE_CLEAR_PARAMS"
    | 0x78050006u -> packet "3DSTATE_DEPTH_BUFFER"
    | 0x78060003u -> packet "3DSTATE_STENCIL_BUFFER"
    | 0x78070003u -> packet "3DSTATE_HIER_DEPTH_BUFFER"
    | _ when h &&& 0xFFFFFF03u = 0x78080003u -> packet "3DSTATE_VERTEX_BUFFERS"
    | _ when h &&& 0xFFFFFF01u = 0x78090001u -> packet "3DSTATE_VERTEX_ELEMENTS"
    | 0x780A0003u -> packet "3DSTATE_INDEX_BUFFER"
    | _ when h &&& 0xFFFFF8FFu = 0x780C0000u -> packet "3DSTATE_VF"
    | 0x780D0000u -> packet "3DSTATE_MULTISAMPLE"
    | 0x780E0000u -> packet "3DSTATE_CC_STATE_POINTERS"
    | 0x780F0000u -> packet "3DSTATE_SCISSOR_STATE_POINTERS"
    | 0x78100007u -> packet "3DSTATE_VS"
    | 0x78110008u -> packet "3DSTATE_GS"
    | 0x78120002u -> packet "3DSTATE_CLIP"
    | 0x78130002u -> packet "3DSTATE_SF"
    | 0x78140000u -> packet "3DSTATE_WM"
    // Gen9 embeds MOCS in DW0[14:8] on all five constant packets.
    | _ when h &&& 0xFFFF80FFu = 0x78150009u -> packet "3DSTATE_CONSTANT_VS"
    | _ when h &&& 0xFFFF80FFu = 0x78160009u -> packet "3DSTATE_CONSTANT_GS"
    | _ when h &&& 0xFFFF80FFu = 0x78170009u -> packet "3DSTATE_CONSTANT_PS"
    | 0x78180000u -> packet "3DSTATE_SAMPLE_MASK"
    | _ when h &&& 0xFFFF80FFu = 0x78190009u -> packet "3DSTATE_CONSTANT_HS"
    | _ when h &&& 0xFFFF80FFu = 0x781A0009u -> packet "3DSTATE_CONSTANT_DS"
    | 0x781B0007u -> packet "3DSTATE_HS"
    | 0x781C0002u -> packet "3DSTATE_TE"
    | 0x781D0009u -> packet "3DSTATE_DS"
    | 0x781E0003u -> packet "3DSTATE_STREAMOUT"
    | 0x781F0004u -> packet "3DSTATE_SBE"
    | 0x7820000Au -> packet "3DSTATE_PS"
    | 0x78210000u -> packet "3DSTATE_VIEWPORT_STATE_POINTERS_SF_CLIP"
    | 0x78230000u -> packet "3DSTATE_VIEWPORT_STATE_POINTERS_CC"
    | 0x78240000u -> packet "3DSTATE_BLEND_STATE_POINTERS"
    | 0x78260000u -> packet "3DSTATE_BINDING_TABLE_POINTERS_VS"
    | 0x78270000u -> packet "3DSTATE_BINDING_TABLE_POINTERS_HS"
    | 0x78280000u -> packet "3DSTATE_BINDING_TABLE_POINTERS_DS"
    | 0x78290000u -> packet "3DSTATE_BINDING_TABLE_POINTERS_GS"
    | 0x782A0000u -> packet "3DSTATE_BINDING_TABLE_POINTERS_PS"
    | 0x782B0000u -> packet "3DSTATE_SAMPLER_STATE_POINTERS_VS"
    | 0x782C0000u -> packet "3DSTATE_SAMPLER_STATE_POINTERS_HS"
    | 0x782D0000u -> packet "3DSTATE_SAMPLER_STATE_POINTERS_DS"
    | 0x782E0000u -> packet "3DSTATE_SAMPLER_STATE_POINTERS_GS"
    | 0x782F0000u -> packet "3DSTATE_SAMPLER_STATE_POINTERS_PS"
    | 0x78300000u -> packet "3DSTATE_URB_VS"
    | 0x78310000u -> packet "3DSTATE_URB_HS"
    | 0x78320000u -> packet "3DSTATE_URB_DS"
    | 0x78330000u -> packet "3DSTATE_URB_GS"
    | 0x78490001u -> packet "3DSTATE_VF_INSTANCING"
    | 0x784A0000u -> packet "3DSTATE_VF_SGVS"
    | 0x784B0000u -> packet "3DSTATE_VF_TOPOLOGY"
    | 0x784C0000u -> packet "3DSTATE_WM_CHROMAKEY"
    | 0x784D0000u -> packet "3DSTATE_PS_BLEND"
    | 0x784E0002u -> packet "3DSTATE_WM_DEPTH_STENCIL"
    | 0x784F0000u -> packet "3DSTATE_PS_EXTRA"
    | 0x78500003u -> packet "3DSTATE_RASTER"
    | 0x78510009u -> packet "3DSTATE_SBE_SWIZ"
    | 0x78520003u -> packet "3DSTATE_WM_HZ_OP"
    | 0x78550003u -> packet "3DSTATE_VF_COMPONENT_PACKING"
    | 0x79000002u -> packet "3DSTATE_DRAWING_RECTANGLE"
    | _ when h >>> 8 = 0x790200u -> packet "3DSTATE_SAMPLER_PALETTE_LOAD0"
    | 0x79040002u -> packet "3DSTATE_CHROMA_KEY"
    | 0x79060000u -> packet "3DSTATE_POLY_STIPPLE_OFFSET"
    | 0x7907001Fu -> packet "3DSTATE_POLY_STIPPLE_PATTERN"
    | 0x79080001u -> packet "3DSTATE_LINE_STIPPLE"
    | 0x790A0001u -> packet "3DSTATE_AA_LINE_PARAMETERS"
    | _ when h >>> 8 = 0x790C00u -> packet "3DSTATE_SAMPLER_PALETTE_LOAD1"
    | 0x79110000u -> packet "3DSTATE_MONOFILTER_SIZE"
    | 0x79120000u -> packet "3DSTATE_PUSH_CONSTANT_ALLOC_VS"
    | 0x79130000u -> packet "3DSTATE_PUSH_CONSTANT_ALLOC_HS"
    | 0x79140000u -> packet "3DSTATE_PUSH_CONSTANT_ALLOC_DS"
    | 0x79150000u -> packet "3DSTATE_PUSH_CONSTANT_ALLOC_GS"
    | 0x79160000u -> packet "3DSTATE_PUSH_CONSTANT_ALLOC_PS"
    | _ when h &&& 0xFFFFFE01u = 0x79170001u ->
        struct (int (h &&& 0x1FFu) + 2, "3DSTATE_SO_DECL_LIST")
    | 0x79180006u -> packet "3DSTATE_SO_BUFFER"
    | 0x79190002u -> packet "3DSTATE_BINDING_TABLE_POOL_ALLOC"
    | 0x791A0002u -> packet "3DSTATE_GATHER_POOL_ALLOC"
    | 0x791B0002u -> packet "3DSTATE_DX9_CONSTANT_BUFFER_POOL_ALLOC"
    | 0x791C0007u -> packet "3DSTATE_SAMPLE_PATTERN"
    | _ when h &&& 0xFFFFF8FFu = 0x7B000005u -> packet "3DPRIMITIVE"
    | _ -> struct (0, null)

/// Mesa genxml gen90.xml + inherited gen80.xml. Only the implemented
/// encodings are accepted: in particular no MMIO remap, semaphore token,
/// XY_BLOCK_COPY, XY_FAST_COLOR, 22-DW SBA or Xe shader state.
let private gen9Cmd (e: Eng) (h: uint32) =
    let rcs = e.Def.Class = 0
    let invalid = struct (0, null)
    let mi n = struct (n, null)
    match h with
    | 0x01000000u | 0x02800000u | 0x04000000u | 0x04000001u | 0x05000000u -> mi 1
    | _ when h >>> 23 = 0u -> mi 1
    | _ when h &&& ~~~0x0040F000u = 0x0E000002u && (h >>> 12) &&& 7u <= 5u -> mi 4
    | 0x10000002u | 0x10400002u | 0x12000002u | 0x12400002u | 0x14800002u | 0x14C00002u -> mi 4
    | _ when h &&& ~~~0x000010FEu = 0x11000001u -> mi (int (h &&& 255u) + 2)
    | _ when not rcs && h &&& ~~~0x0024C181u = 0x13000002u && h &&& 0xC000u <> 0x8000u
             && (h &&& 0x80u = 0u || e.Def.Class = 1) -> // MI_INVALIDATE_BSD only on VCS
        mi (int (h &&& 1u) + 4)
    | _ when h &&& ~~~0x00400100u = 0x18800001u -> mi 3
    | _ when e.Def.Class = 3 && h &&& ~~~0x00300800u = 0x54000005u -> mi 7
    | _ when e.Def.Class = 3 && h &&& ~~~0x00308800u = 0x54C00008u -> mi 10
    | _ when not rcs -> invalid
    | 0x7A000004u -> struct (6, "PIPE_CONTROL")
    | 0x69040300u | 0x69040302u -> struct (1, "PIPELINE_SELECT")
    | 0x61010011u -> struct (19, "STATE_BASE_ADDRESS")
    | 0x70000007u -> struct (9, "MEDIA_VFE_STATE")
    | 0x70010002u -> struct (4, "MEDIA_CURBE_LOAD")
    | 0x70020002u -> struct (4, "MEDIA_INTERFACE_DESCRIPTOR_LOAD")
    | 0x70040000u -> struct (2, "MEDIA_STATE_FLUSH")
    | 0x7105000Du -> struct (15, "GPGPU_WALKER")
    | _ -> gen9RenderCmd h

/// (length in dwords, CmdTable name) of a command; length 0 = invalid on this engine.
let cmdLength (e: Eng) (dw0: uint32) : struct (int * string) =
    if e.Gen9 then gen9Cmd e dw0
    else
    match dw0 >>> 29 with
    | 0u ->
        let op = (dw0 >>> 23) &&& 0x3Fu
        if not (miValid.Contains op) then struct (0, null)
        elif op < 0x10u then struct (1, null)
        else
            match op with
            | 0x12u | 0x13u | 0x26u | 0x28u -> struct (int (dw0 &&& 0x3Fu) + 2, null)
            | 0x20u | 0x23u | 0x27u -> struct (int (dw0 &&& 0x3FFu) + 2, null)
            | _ -> struct (int (dw0 &&& 0xFFu) + 2, null)
    | 2u when e.Def.Class = 4 ->
        if dw0 = Gsc.FW_LOAD then struct (4, "GSC_FW_LOAD")
        elif dw0 = Gsc.HECI_CMD_PKT then struct (8, "GSC_HECI_CMD_PKT")
        else struct (0, null)
    | 2u -> if e.Def.CmdFlag = 2 then struct (int (dw0 &&& 0xFFu) + 2, null) else struct (0, null)
    | 3u ->
        let mutable r = struct (0, null)
        let mutable i = 0
        let t = if e.XeHp then CmdTableXeHp.cmd3d else CmdTable.cmd3d
        while i < t.Length do
            let struct (mask, value, lmask, bias, engs, name) = t.[i]
            if dw0 &&& mask = value && engs &&& e.Def.CmdFlag <> 0 then
                r <- struct (int (dw0 &&& lmask) + bias, name)
                i <- t.Length
            i <- i + 1
        r
    | _ -> struct (0, null)

// ------------------------------------------------------------ the CS ----

/// Per-command time on the engine (ns): fixed parse cost.
let private CMD_NS = 20L
let private NOOP_NS = 1L
/// Slice granularity: how far ahead of the deadline a run may go.
let private MAX_DWORDS = 1 <<< 20

/// Result of executing one command.
type private Act =
    | Next
    | Block
    | Arb
    | Halt

/// Execute commands until `deadline` (engine time) or a stop condition.
let run (g: Gpu) (mem: GtMem) (e: Eng) (deadline: int64) (pending: unit -> bool) : Stop =
    mem.EngineId <-
        if e.Gen9 then
            match e.Def.Class with
            | 1 -> 1u // VCS0
            | 2 -> 3u // VECS
            | 3 -> 4u // BCS
            | _ -> 0u
        else uint32 ((e.Def.Class <<< 3) ||| e.Def.Inst)
    let base' = e.Def.Base
    let buf = Array.zeroCreate<uint32> 256
    let mutable stop = Budget
    let mutable go = true
    let mutable guard = 0
    // Pure-loop fast-forward (IGT spinners: ARB_CHECK, NOOPs, COND_BBE, BB_START back
    // to the start).  Within one run guest memory and the engine's inputs do not
    // change, so every iteration of a loop that only re-reads memory and does not
    // arbitrate is identical: skip whole iterations up to the deadline.
    let mutable loopVa = UInt64.MaxValue
    let mutable loopSpace = Ggtt
    let mutable loopPriv = false
    let mutable loopDepth = -1
    let mutable loopT0 = 0L
    let mutable loopC0 = 0L
    let mutable loopPure = false
    // Error: invalid instruction (RING_EIR) -> CS master error interrupt, engine halts.
    let invalid (dw0: uint32) (why: string) =
        log g e ($"invalid instruction 0x{dw0:x8} at 0x{acthd e:x} ({why}); engine halted")
        g.Put(e.Reg RING_IPEHR, dw0)
        g.Put(e.Reg RING_IPEIR, 0u)
        g.Put(e.Reg RING_EIR, g.U32(e.Reg RING_EIR) ||| ERROR_INSTRUCTION)
        g.Put(e.Reg RING_ESR, g.U32(e.Reg RING_ESR) ||| ERROR_INSTRUCTION)
        e.Hung <- true
        if ERROR_INSTRUCTION &&& ~~~(g.U32(e.Reg RING_EMR)) <> 0u then
            raise g e.Idx (if e.Gen9 then 8u else GT_CS_MASTER_ERROR_INTERRUPT)
    // Malformed / desynced command stream.  Real hardware executes whatever
    // the dwords decode to (garbage, a hang or a CS error); the model does
    // the same but says so: a header whose DWord Length disagrees with the
    // gen12 spec length, or an MI header with must-be-zero bits set, almost
    // always means the batch (or a previous command's length) is wrong.
    let desync (kind: string) (dw0: uint32) (what: string) =
        let where = if e.Frames.Count > 0 then "batch" else "ring"
        Lint.report g kind (int (dw0 >>> 16))
            ($"{e.Def.Name}: {what} (header 0x{dw0:x8} at {where} 0x{acthd e:x})")
        log g e ($"{kind}: {what} header 0x{dw0:x8} at 0x{acthd e:x}")
    // A legal command the model does not execute: lint, then hang like a stuck engine.
    let unsupported (dw0: uint32) (what: string) =
        Lint.report g "gt_unimplemented_cmd" (int (dw0 >>> 16)) ($"{e.Def.Name}: {what} at 0x{acthd e:x}")
        log g e ($"unimplemented {what}; engine hangs")
        e.Hung <- true
    let fetch (i: int) =
        if e.Frames.Count = 0 then
            let off = (int64 e.Head + 4L * int64 i) % int64 e.RingSize
            mem.Read32(Ggtt, e.RingStart + uint64 off)
        else
            let f = e.Frames.Peek()
            mem.Read32(f.Space, f.Va + uint64 (4 * i))
    let advance (n: int) =
        if e.Frames.Count = 0 then e.Head <- uint32 ((int64 e.Head + 4L * int64 n) % int64 e.RingSize)
        else
            let f = e.Frames.Peek()
            f.Va <- f.Va + uint64 (4 * n)
    let ringAvail () = int (((int64 e.Tail - int64 e.Head) % int64 e.RingSize + int64 e.RingSize) % int64 e.RingSize) / 4
    let priv () = e.Frames.Count = 0 || e.Frames.Peek().Priv
    /// Address space of a memory operand with a "use global GTT" bit.
    let spaceOf (ggttBit: bool) = if ggttBit && priv () then Ggtt else e.Space
    let pphwsp () = e.Lrca
    let hwsp () = uint64 (g.U32(e.Reg RING_HWS_PGA) &&& 0xFFFFF000u)
    // CS-relative (MMIO remap / "add CS MMIO start offset", DW0 bit 19): the
    // offset is relative to the engine's 16 KiB MMIO range, which on the video
    // engines includes the HuC block (vcs0 HUC_STATUS2 = 0x1C0000 + 0x23B0).
    let regAddr (dw: uint32) (csRel: bool) =
        if csRel then base' + int (dw &&& 0x3FFCu) else int (dw &&& 0x7FFFFCu)
    let readReg (r: int) = if regOk g r then g.ReadReg r else 0u
    let writeReg (r: int) (v: uint32) =
        if not (regOk g r) then ()
        elif not (priv ()) && not (nonprivWriteOk g e r) then
            log g e ($"non-privileged write to 0x{r:x} dropped")
        else g.WriteReg r v
    let predResult () = g.U32(e.Reg MI_PREDICATE_RESULT) &&& 1u <> 0u
    let user () = raise g e.Idx GT_RENDER_USER_INTERRUPT
    let ts () = e.Timestamp e.Time
    while go do
        guard <- guard + 1
        if e.Hung then stop <- Halted; go <- false
        elif g.U32(e.Reg RING_MI_MODE) &&& STOP_RING <> 0u then stop <- Halted; go <- false
        elif e.Time >= deadline || guard > MAX_DWORDS then stop <- Budget; go <- false
        else
            // Level bookkeeping: size-limited WA buffers, queued WA buffers, ring end.
            if e.Frames.Count > 0 && e.Frames.Peek().Limit <> 0UL && e.Frames.Peek().Va >= e.Frames.Peek().Limit then
                e.Frames.Pop() |> ignore
            if e.Frames.Count = 0 && e.WaQueue.Count > 0 then e.Frames.Push(e.WaQueue.Dequeue())
            if e.Frames.Count = 0 && e.Head = e.Tail then stop <- Tail; go <- false
            else
            let dw0 = fetch 0
            if dw0 = 0u then
                // MI_NOOP run: skip quickly within the current page.
                advance 1
                e.Time <- e.Time + NOOP_NS
                if e.Frames.Count > 0 then
                    let f = e.Frames.Peek()
                    let struct (page, off) = mem.FetchPage(f.Space, f.Va)
                    if not (isNull page) then
                        let mutable o = off
                        let lim = if f.Limit <> 0UL then int (min 4096UL (uint64 off + (f.Limit - f.Va))) else 4096
                        while o < lim && BitConverter.ToUInt32(page, o) = 0u do o <- o + 4
                        let n = (o - off) / 4
                        if n > 0 then
                            f.Va <- f.Va + uint64 (4 * n)
                            e.Time <- e.Time + int64 n * NOOP_NS
            else
            let struct (len, name3d) = cmdLength e dw0
            if len = 0 then
                desync "cs_desync" dw0 "header does not decode to a supported command on this engine"
                invalid dw0 "unknown opcode"; stop <- Halted; go <- false
            else
            if not e.Gen9 && dw0 >>> 29 = 3u && not (isNull name3d) && e.Def.CmdFlag <> 4 then
                match CmdTable.specLength.TryGetValue name3d with
                | true, struct (lmask, bias, specLen, variable) ->
                    let hdrLen = int (dw0 &&& lmask) + bias
                    let rel = if variable then ">= " else ""
                    if hdrLen < specLen && (dw0 >>> 24) &&& 7u = 0u then
                        // 3DSTATE_* (3D opcode 0) shorter than the gen12 layout:
                        // the CS parses by DWord Length and real ADL accepts the
                        // older short forms (IGT rendercopy emits the 5-dword gfx9
                        // 3DSTATE_STENCIL_BUFFER on gen12 and passes CI). Note only.
                        log g e ($"cs_short_state: {name3d} DWord Length gives {hdrLen} dwords, spec {rel}{specLen}")
                    elif (not variable && hdrLen <> specLen) || hdrLen < specLen then
                        desync "cs_bad_length" dw0
                            ($"{name3d} DWord Length gives {hdrLen} dwords, spec {rel}{specLen}")
                    elif hdrLen <> len then
                        // the model's own command table disagrees with the spec
                        desync "cs_model_length" dw0 ($"{name3d}: model table length {len}, header/spec {hdrLen}")
                | _ -> ()
            elif dw0 >>> 23 = 0x0Au && dw0 &&& 0x007FFFFEu <> 0u then
                desync "cs_desync" dw0 "MI_BATCH_BUFFER_END with must-be-zero bits set"
            if e.Frames.Count = 0 && len > ringAvail () then
                // The command runs past TAIL: wait for more ring data.
                stop <- Tail; go <- false
            else
            let c = if len <= buf.Length then buf else Array.zeroCreate len
            c.[0] <- dw0
            for i in 1 .. len - 1 do c.[i] <- fetch i
            let start = acthd e
            let depth0 = e.Frames.Count
            advance len
            e.Time <- e.Time + CMD_NS + int64 len
            e.Cmds <- e.Cmds + 1L
            if e.Def.CmdFlag = 4 && FakeGpu.Media.Vdbox.Trace.enabled then
                FakeGpu.Media.Vdbox.Trace.cmd e.Def.Name (if e.Frames.Count > 0 then "bb" else "ring") start name3d c len
            let typ = dw0 >>> 29
            let miOp = (dw0 >>> 23) &&& 0x3Fu
            // MI_SET_PREDICATE: NOOP commands while the selected predicate holds.
            let predicated =
                e.SetPred <> 0u && not (typ = 0u && miOp = 0x01u)
                && (match e.SetPred with
                    | 1u -> g.U32(e.Reg MI_PREDICATE_RESULT_2) &&& 1u = 0u
                    | 2u -> g.U32(e.Reg MI_PREDICATE_RESULT_2) &&& 1u <> 0u
                    | 3u -> not (predResult ())
                    | 4u -> predResult ()
                    | 15u -> true
                    | _ -> false)
            let act =
                if predicated then Next
                elif e.Gen9 && name3d = "3DSTATE_WM_CHROMAKEY" && c.[1] &&& 0x80000000u <> 0u then
                    unsupported dw0 "chroma key kill"; Halt
                elif e.Gen9 && name3d = "PIPE_CONTROL" && c.[1] &&& 0xF2C20040u <> 0u then
                    // gen90.xml plus i915 WaClearSlmSpaceAtContextSwitch
                    // (FLUSH_L3, bit 27). No Xe HDC flush or LRI post-sync.
                    invalid dw0 "unsupported Gen9 PIPE_CONTROL flags"; Halt
                elif typ = 0u then
                    match miOp with
                    | 0x00u | 0x07u | 0x0Bu | 0x0Du | 0x0Eu | 0x06u | 0x0Fu | 0x09u -> Next
                    | 0x01u -> e.SetPred <- dw0 &&& 0xFu; Next                       // MI_SET_PREDICATE
                    | 0x02u -> user (); Next                                         // MI_USER_INTERRUPT
                    | 0x05u ->                                                       // MI_ARB_CHECK
                        if e.Arb && pending () then Arb else Next
                    | 0x08u -> e.Arb <- dw0 &&& 1u <> 0u; Next                      // MI_ARB_ON_OFF
                    | 0x0Au ->                                                       // MI_BATCH_BUFFER_END
                        if e.Frames.Count > 0 then e.Frames.Pop() |> ignore
                        Next
                    | 0x0Cu ->                                                       // MI_PREDICATE
                        let s0 = reg64 g (e.Reg MI_PREDICATE_SRC0)
                        let s1 = reg64 g (e.Reg MI_PREDICATE_SRC1)
                        let cond =
                            match dw0 &&& 3u with
                            | 0u -> true
                            | 1u -> false
                            | 2u -> s0 = s1
                            | _ -> (s0 - s1) = reg64 g (e.Reg MI_PREDICATE_DATA)
                        let cur = predResult ()
                        let v =
                            match (dw0 >>> 6) &&& 3u with
                            | 2u -> cond
                            | 3u -> not cond
                            | _ -> cur
                        let r =
                            match (dw0 >>> 3) &&& 3u with
                            | 0u -> v
                            | 1u -> cur && v
                            | 2u -> cur || v
                            | _ -> cur <> v
                        g.Put(e.Reg MI_PREDICATE_RESULT, if r then 1u else 0u)
                        Next
                    | 0x03u | 0x04u -> unsupported dw0 "MI_WAIT_FOR_EVENT"; Halt
                    | 0x12u | 0x13u -> unsupported dw0 "MI_LOAD_SCAN_LINES"; Halt
                    | 0x14u -> unsupported dw0 "MI_DISPLAY_FLIP"; Halt
                    | 0x18u | 0x19u | 0x1Bu | 0x1Du | 0x27u | 0x2Bu | 0x2Cu | 0x2Du -> Next
                    | 0x1Au ->                                                       // MI_MATH
                        let alu = Alu()
                        let mutable ok = true
                        for i in 1 .. len - 1 do
                            if ok && not (aluOp g e alu c.[i]) then
                                ok <- false
                                unsupported dw0 ($"MI_MATH ALU opcode 0x{c.[i] >>> 20:x3}")
                        if ok then Next else Halt
                    | 0x1Cu ->                                                       // MI_SEMAPHORE_WAIT(_TOKEN)
                        let sdd = c.[1]
                        let sad =
                            if dw0 &&& (1u <<< 16) <> 0u then readReg (int (c.[2] &&& 0x7FFFFCu))
                            else mem.Read32(spaceOf (dw0 &&& (1u <<< 22) <> 0u), addr48 (c.[2] &&& ~~~3u) c.[3])
                        let ok =
                            match (dw0 >>> 12) &&& 7u with
                            | 0u -> sad > sdd
                            | 1u -> sad >= sdd
                            | 2u -> sad < sdd
                            | 3u -> sad <= sdd
                            | 4u -> sad = sdd
                            | 5u -> sad <> sdd
                            | _ -> true
                        if ok then
                            e.Waiting <- false
                            e.SemIrqSent <- false
                            Next
                        else
                            // Unsuccessful wait: rewind, poll again later (preemptible).
                            if e.Frames.Count = 0 then e.Head <- uint32 (start - e.RingStart)
                            else e.Frames.Peek().Va <- start
                            if not e.SemIrqSent then
                                e.SemIrqSent <- true
                                raise g e.Idx GT_WAIT_SEMAPHORE_INTERRUPT
                            e.Waiting <- true
                            Block
                    | 0x20u ->                                                       // MI_STORE_DATA_IMM
                        let sp = spaceOf (dw0 &&& (1u <<< 22) <> 0u)
                        let a = addr48 (c.[1] &&& ~~~3u) c.[2]
                        for i in 3 .. len - 1 do mem.Write32(sp, a + uint64 (4 * (i - 3)), c.[i])
                        Next
                    | 0x21u ->                                                       // MI_STORE_DATA_INDEX
                        let pageBase = if dw0 &&& (1u <<< 21) <> 0u then pphwsp () else hwsp ()
                        let a = pageBase + uint64 (c.[1] &&& 0xFFCu)
                        for i in 2 .. len - 1 do mem.Write32(Ggtt, a + uint64 (4 * (i - 2)), c.[i])
                        Next
                    | 0x22u ->                                                       // MI_LOAD_REGISTER_IMM
                        let csRel = dw0 &&& (1u <<< 19) <> 0u
                        let bwd = (dw0 >>> 8) &&& 0xFu
                        let mutable i = 1
                        while i + 1 < len do
                            let r = regAddr c.[i] csRel
                            let v =
                                if bwd = 0u then c.[i + 1]
                                else
                                    let keep = (if bwd &&& 1u <> 0u then 0xFFu else 0u) ||| (if bwd &&& 2u <> 0u then 0xFF00u else 0u)
                                               ||| (if bwd &&& 4u <> 0u then 0xFF0000u else 0u) ||| (if bwd &&& 8u <> 0u then 0xFF000000u else 0u)
                                    (readReg r &&& keep) ||| (c.[i + 1] &&& ~~~keep)
                            writeReg r v
                            i <- i + 2
                        Next
                    | 0x23u ->                                                       // MI_UPDATE_GTT
                        // i915 intel_ggtt.c: the MTL binder submits up to 511
                        // PTEs via BCS. DW1 is a GGTT byte address, not a GSM offset.
                        if not (priv ()) then invalid dw0 "non-privileged MI_UPDATE_GTT"; Halt
                        elif len < 4 || len % 2 <> 0 then invalid dw0 "invalid MI_UPDATE_GTT length"; Halt
                        else
                            let ptes = Runtime.InteropServices.MemoryMarshal.Cast<uint32, uint64>(ReadOnlySpan<uint32>(c, 2, len - 2))
                            if Ggtt.updateEntries g (int (c.[1] >>> 12)) ptes then
                                mem.InvalidateTlb()
                                Next
                            else invalid dw0 "MI_UPDATE_GTT outside GSM"; Halt
                    | 0x24u ->                                                       // MI_STORE_REGISTER_MEM
                        if dw0 &&& (1u <<< 21) <> 0u && not (predResult ()) then Next
                        else
                            let r = regAddr c.[1] (dw0 &&& (1u <<< 19) <> 0u)
                            let sp = spaceOf (dw0 &&& (1u <<< 22) <> 0u)
                            let a = addr48 (c.[2] &&& ~~~3u) c.[3]
                            mem.Write32(sp, a, readReg r)
                            if len >= 5 then mem.Write32(sp, a + 4UL, readReg (r + 4))
                            Next
                    | 0x26u ->                                                       // MI_FLUSH_DW
                        if e.Def.CmdFlag = 1 then invalid dw0 "MI_FLUSH_DW on render"; Halt
                        else
                            if dw0 &&& (1u <<< 18) <> 0u then mem.InvalidateTlb()
                            let op = (dw0 >>> 14) &&& 3u
                            if op <> 0u then
                                let a, sp =
                                    if dw0 &&& (1u <<< 21) <> 0u then pphwsp () + uint64 (c.[1] &&& 0xFF8u), Ggtt
                                    else addr48 (c.[1] &&& ~~~7u) c.[2], spaceOf (c.[1] &&& 4u <> 0u)
                                if op = 3u then mem.Write64(sp, a, ts ())
                                else
                                    mem.Write32(sp, a, c.[3])
                                    if len >= 5 then mem.Write32(sp, a + 4UL, c.[4])
                            if dw0 &&& (1u <<< 8) <> 0u then user ()
                            Next
                    | 0x28u -> unsupported dw0 "MI_REPORT_PERF_COUNT"; Halt
                    | 0x29u ->                                                       // MI_LOAD_REGISTER_MEM
                        let r = regAddr c.[1] (dw0 &&& (1u <<< 19) <> 0u)
                        let v = mem.Read32(spaceOf (dw0 &&& (1u <<< 22) <> 0u), addr48 (c.[2] &&& ~~~3u) c.[3])
                        writeReg r v
                        Next
                    | 0x2Au ->                                                       // MI_LOAD_REGISTER_REG
                        let src = regAddr c.[1] (dw0 &&& (1u <<< 18) <> 0u)
                        let dst = regAddr c.[2] (dw0 &&& (1u <<< 19) <> 0u)
                        writeReg dst (readReg src)
                        Next
                    | 0x2Eu ->                                                       // MI_COPY_MEM_MEM
                        let v = mem.Read32(spaceOf (dw0 &&& (1u <<< 22) <> 0u), addr48 (c.[3] &&& ~~~3u) c.[4])
                        mem.Write32(spaceOf (dw0 &&& (1u <<< 21) <> 0u), addr48 (c.[1] &&& ~~~3u) c.[2], v)
                        Next
                    | 0x2Fu ->                                                       // MI_ATOMIC
                        let sp = spaceOf (dw0 &&& (1u <<< 22) <> 0u)
                        let a = addr48 (c.[1] &&& ~~~3u) c.[2]
                        let size = (dw0 >>> 19) &&& 3u
                        let op = (dw0 >>> 8) &&& 0x1Fu
                        let inl = dw0 &&& (1u <<< 18) <> 0u
                        let d i = if i < len then c.[i] else 0u
                        if size > 1u then unsupported dw0 "MI_ATOMIC 16B"; Halt
                        else
                            let q = size = 1u
                            let op1 = if inl then (if q then (uint64 (d 5) <<< 32) ||| uint64 (d 3) else uint64 (d 3)) else gpr g e 0
                            let op2 = if inl then (if q then (uint64 (d 6) <<< 32) ||| uint64 (d 4) else uint64 (d 4)) else gpr g e 1
                            let old = if q then mem.Read64(sp, a) else uint64 (mem.Read32(sp, a))
                            let mask = if q then UInt64.MaxValue else 0xFFFF_FFFFUL
                            let sx (v: uint64) = if q then int64 v else int64 (int32 (uint32 v))
                            let nv =
                                match op with
                                | 0x01u -> Some(old &&& op1)
                                | 0x02u -> Some(old ||| op1)
                                | 0x03u -> Some(old ^^^ op1)
                                | 0x04u -> Some op1
                                | 0x05u -> Some(old + 1UL)
                                | 0x06u | 0x0Fu -> Some(old - 1UL)
                                | 0x07u -> Some(old + op1)
                                | 0x08u -> Some(old - op1)
                                | 0x09u -> Some(op1 - old)
                                | 0x0Au -> Some(if sx op1 > sx old then op1 else old)
                                | 0x0Bu -> Some(if sx op1 < sx old then op1 else old)
                                | 0x0Cu -> Some(if (op1 &&& mask) > old then op1 else old)
                                | 0x0Du -> Some(if (op1 &&& mask) < old then op1 else old)
                                | 0x0Eu -> Some(if old = (op1 &&& mask) then op2 else old)
                                | _ -> None
                            match nv with
                            | None -> unsupported dw0 ($"MI_ATOMIC opcode 0x{op:x}"); Halt
                            | Some v ->
                                if q then mem.Write64(sp, a, v) else mem.Write32(sp, a, uint32 v)
                                if dw0 &&& (1u <<< 16) <> 0u then setGpr g e 0 old
                                Next
                    | 0x31u ->                                                       // MI_BATCH_BUFFER_START
                        if dw0 &&& (1u <<< 15) <> 0u && not (predResult ()) then Next
                        else
                            let ppgtt = dw0 &&& (1u <<< 8) <> 0u
                            let target = addr48 (c.[1] &&& ~~~3u) c.[2]
                            let p = priv () && not ppgtt
                            let sp = if p then Ggtt else e.Space
                            if e.Frames.Count = 0 then e.Frames.Push(Frame(target, sp, p, 0UL))
                            elif dw0 &&& (1u <<< 22) <> 0u && e.Frames.Count < 3 then e.Frames.Push(Frame(target, sp, p, 0UL))
                            else
                                let f = e.Frames.Peek()
                                if f.Limit <> 0UL then e.Frames.Push(Frame(target, sp, p, 0UL))
                                else
                                    f.Va <- target
                                    f.Space <- sp
                                    f.Priv <- p
                            Next
                    | 0x36u ->                                                       // MI_CONDITIONAL_BATCH_BUFFER_END
                        let endIt =
                            if dw0 &&& (1u <<< 21) = 0u then true
                            else
                                let sp = spaceOf (dw0 &&& (1u <<< 22) <> 0u)
                                let a = addr48 (c.[2] &&& ~~~7u) c.[3]
                                let m = mem.Read32(sp, a)
                                let m = if dw0 &&& (1u <<< 19) <> 0u then m &&& mem.Read32(sp, a + 4UL) else m
                                let d = c.[1]
                                let cont =
                                    match (dw0 >>> 12) &&& 7u with
                                    | 0u -> m > d
                                    | 1u -> m >= d
                                    | 2u -> m < d
                                    | 3u -> m <= d
                                    | 4u -> m = d
                                    | 5u -> m <> d
                                    | _ -> true
                                not cont
                        if endIt && e.Frames.Count > 0 then
                            if dw0 &&& (1u <<< 18) <> 0u then e.Frames.Pop() |> ignore
                            else e.Frames.Clear()
                        Next
                    | _ -> invalid dw0 "MI opcode"; Halt
                elif typ = 2u && e.Def.Class = 4 then
                    if priv () then Gsc.execute g mem c; Next
                    else invalid dw0 "privileged GSCCS packet"; Halt
                elif typ = 2u then
                    let cmd = Array.sub c 0 len
                    let r =
                        // XY_CTRL_SURF_COPY_BLT: Xe-HP flat CCS (DG2) only.
                        if g.Desc.IsDgfx && (dw0 >>> 22) &&& 0x7Fu = 0x48u then
                            Blt.ctrlSurfCopy mem e.Space ((uint64 (g.U32 0x4910) >>> 8) * 0x10000UL) cmd
                        else Blt.exec mem e.Space (g.U32 BCS_SWCTRL) cmd
                    match r with
                    | Blt.Done ns -> e.Time <- e.Time + ns; Next
                    | Blt.Unsupported what -> unsupported dw0 what; Halt
                else
                    // Command type 3: PIPE_CONTROL, render / media / video state.
                    if dw0 &&& 0xFFFF0000u = 0x7A000000u then
                        let flags = c.[1]
                        if flags &&& (1u <<< 18) <> 0u then mem.InvalidateTlb()
                        let op = (flags >>> 14) &&& 3u
                        if op <> 0u && len >= 4 then
                            let a, sp =
                                if flags &&& (1u <<< 21) <> 0u then pphwsp () + uint64 (c.[2] &&& 0xFF8u), Ggtt
                                else addr48 (c.[2] &&& ~~~3u) c.[3], spaceOf (flags &&& (1u <<< 24) <> 0u)
                            match op with
                            | 1u ->
                                mem.Write32(sp, a, (if len > 4 then c.[4] else 0u))
                                if len > 5 then mem.Write32(sp, a + 4UL, c.[5])
                            | 2u -> mem.Write64(sp, a, reg64 g 0x2350)          // PS_DEPTH_COUNT
                            | _ -> mem.Write64(sp, a, ts ())
                        if flags &&& (1u <<< 8) <> 0u then user ()
                        Next
                    else
                        // In Gen9 secure batches, state addresses are GGTT
                        // relocations (intel_renderstate_emit). User batches
                        // and their indirect state use the context's PPGTT.
                        let stateSpace = if e.Gen9 && e.Frames.Count > 0 then e.Frames.Peek().Space else e.Space
                        let compute (o: Compute.Outcome) =
                            match o with
                            | Compute.Done ns -> e.Time <- e.Time + ns; Next
                            | Compute.Unsupported what -> unsupported dw0 what; Halt
                            | Compute.Hang why -> log g e ($"GPGPU hang: {why}"); e.Hung <- true; Halt
                        match name3d with
                        | "STATE_BASE_ADDRESS" | "3DSTATE_BINDING_TABLE_POOL_ALLOC" | "MEDIA_VFE_STATE"
                        | "MEDIA_CURBE_LOAD" | "MEDIA_INTERFACE_DESCRIPTOR_LOAD" ->
                            compute (Compute.state e.Compute mem stateSpace name3d c len)
                        | "GPGPU_WALKER" ->
                            if e.Gen9 && e.Render.Pipeline <> 2 then invalid dw0 "GPGPU pipeline not selected"; Halt
                            elif dw0 &&& (1u <<< 8) <> 0u && not (predResult ()) then Next
                            else
                                let dim (i: int) = g.U32(0x2500 + 4 * i)
                                compute (Compute.walker e.Gen9 e.Compute mem stateSpace c len dim (fun m -> log g e m))
                        | "3DPRIMITIVE" when e.Gen9 && e.Render.Pipeline <> 0 ->
                            invalid dw0 "3D pipeline not selected"; Halt
                        | n when n.StartsWith "3DSTATE_" || n = "3DPRIMITIVE" || n = "3DPRIMITIVE_EXTENDED"
                                 || n = "PIPELINE_SELECT" || n = "STATE_SIP" ->
                            let result = Render.exec g e.Render e.Compute mem stateSpace name3d c len readReg (predResult ()) (fun m -> log g e m)
                            if e.Gen9 && not e.LoggedPrimitive && n = "3DPRIMITIVE" && c.[2] >= 3u && c.[4] > 0u then
                                match result with
                                | Compute.Done _ ->
                                    log g e ($"Gen9 3DPRIMITIVE vertices={c.[2]} instances={c.[4]}")
                                    e.LoggedPrimitive <- true
                                | _ -> ()
                            compute result
                        | "MEDIA_OBJECT" | "MEDIA_OBJECT_PRT"
                        | "MEDIA_OBJECT_WALKER" | "MEDIA_OBJECT_GRPID" ->
                            unsupported dw0 name3d; Halt
                        | n when n.StartsWith "MF" || n.StartsWith "HCP_" || n.StartsWith "HUC_" || n.StartsWith "AVP_"
                                 || n.StartsWith "VDENC_" || n.StartsWith "SFC_" || n.StartsWith "VD_" ->
                            if e.Def.CmdFlag = 4 then
                                compute (FakeGpu.Media.Vdbox.exec g e.Media mem e.Space e.Def.Base n c len (fun m -> log g e m))
                            elif n.EndsWith "OBJECT" || n = "HUC_START" || n = "SFC_FRAME_START" || n = "VDENC_WALKER_STATE" then
                                unsupported dw0 n; Halt
                            else Next
                        | _ -> Next                                              // state: no effect yet
            if e.Def.CmdFlag = 4 && FakeGpu.Media.Vdbox.Trace.enabled && typ = 0u && not predicated then
                match miOp with
                | 0x24u | 0x29u ->
                    let r = regAddr c.[1] (dw0 &&& (1u <<< 19) <> 0u)
                    FakeGpu.Media.Vdbox.Trace.line ($"  -> reg 0x{r:x} = 0x{readReg r:x8}")
                | 0x2Fu ->
                    let a = addr48 (c.[1] &&& ~~~3u) c.[2]
                    FakeGpu.Media.Vdbox.Trace.line ($"  -> mem 0x{a:x} = 0x{mem.Read32(spaceOf (dw0 &&& (1u <<< 22) <> 0u), a):x8} gpr0=0x{gpr g e 0:x}")
                | _ -> ()
            let pureCmd =
                act = Next && typ = 0u && not predicated && e.SetPred = 0u
                && (miOp = 0x05u || miOp = 0x31u || (miOp = 0x36u && e.Frames.Count = depth0))
            if not pureCmd then loopPure <- false
            elif miOp = 0x31u && e.Frames.Count > 0 then
                let f = e.Frames.Peek()
                if loopPure && f.Va = loopVa && f.Space = loopSpace && f.Priv = loopPriv && e.Frames.Count = loopDepth && e.Time > loopT0 then
                    let dt = e.Time - loopT0
                    let n = (deadline - e.Time) / dt - 1L
                    if n > 0L then
                        e.Time <- e.Time + n * dt
                        e.Cmds <- e.Cmds + n * (e.Cmds - loopC0)
                loopVa <- f.Va
                loopSpace <- f.Space
                loopPriv <- f.Priv
                loopDepth <- e.Frames.Count
                loopT0 <- e.Time
                loopC0 <- e.Cmds
                loopPure <- true
            match act with
            | Next -> ()
            | Block -> stop <- Blocked; go <- false
            | Arb -> stop <- ArbPoint; go <- false
            | Halt -> stop <- Halted; go <- false
    stop
