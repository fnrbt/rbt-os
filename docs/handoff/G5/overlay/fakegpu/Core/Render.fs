/// Gen12 (Xe-LP, TGL/ADL) 3D pipeline on the render engine: the 3DSTATE_*
/// commands the command streamer (Cs.fs) hands over, and 3DPRIMITIVE, which
/// runs VF -> VS -> clip / viewport -> SF / raster -> WM / PS -> output
/// merger.  Shaders run on the EU emulator (../gpu Gen12Emu); the
/// fixed-function units the EUs send to (sampler, render cache, URB) are
/// modelled here through Gen12Emu's IEuSharedFunctions hook.
///
/// Field layouts: Mesa genxml gen120.xml.  Thread payloads: Mesa brw
/// (brw_thread_payload.cpp, brw_compile_fs.cpp, brw_lower_logical_sends.cpp)
/// for Gfx12.0.  Rasterization: top-left fill rule on an 8-bit sub-pixel
/// grid, pixel centres at +0.5 (3DSTATE_MULTISAMPLE Pixel Location CENTER).
///
/// Not modelled yet (reported as unimplemented: lint + engine hang, as an
/// engine that cannot make progress): HS/DS/TE, GS, stream output,
/// multisampling (> 1 sample), coarse pixel shading.
module FakeGpu.Render

open System
open System.Collections.Generic
open FakeGpu.Ppgtt
open FakeGpu.RenderSurf
open Gpu.Intel
open Gpu.Intel.Gen12Types
open Gpu.Intel.Gen12Emu

// ------------------------------------------------------------------ state --

/// 3D front-end state of one render engine (part of the logical context on
/// real HW; Mesa / IGT re-emit what they use in every batch).
type RState() =
    /// Last packet of each (non-array) 3DSTATE command, by genxml name.
    member val Pkts = Dictionary<string, uint32[]>()
    /// VERTEX_BUFFER_STATE per vertex buffer index (4 dwords).
    member val Vb : uint32[][] = Array.create 33 null
    /// VERTEX_ELEMENT_STATE array (2 dwords per element).
    member val Ve : uint32[] = [||] with get, set
    /// 3DSTATE_VF_INSTANCING per element: (enable, step rate).
    member val Instancing : struct (bool * uint32)[] = Array.create 34 (struct (false, 0u))
    /// 3DSTATE_CONSTANT_ALL per stage (VS HS DS GS PS): 4 x (read length, address).
    member val ConstAll : struct (int * uint64)[][] = Array.init 5 (fun _ -> Array.create 4 (struct (0, 0UL)))
    member val ConstAllValid : bool[] = Array.create 5 false
    /// PIPELINE_SELECT: 0 3D, 1 media, 2 GPGPU.
    member val Pipeline = 0 with get, set
    member val Draws = 0L with get, set
    member val Prims = 0L with get, set
    member val Pixels = 0L with get, set
    /// Unmodelled state the current draw uses (gap name -> first detail).
    member val DrawGaps = System.Collections.Generic.Dictionary<string, string>()
    /// Draws that used each gap.
    member val GapDraws = System.Collections.Generic.Dictionary<string, int64>()
    member val PsThreads = 0L with get, set
    /// Stream output write offset (bytes) per SO buffer.
    member val SoOffset : uint32[] = Array.zeroCreate 4
    member val VsThreads = 0L with get, set
    member val LogCount = 0 with get, set
    /// Last 3D commands seen (diagnostics for command-stream desyncs).
    member this.Pkt(name: string) =
        match this.Pkts.TryGetValue name with
        | true, p -> p
        | _ -> null

/// Result of a 3D command (shares the CS outcome type with the GPGPU path).
type Outcome = Compute.Outcome

let inline private bit (v: uint32) (n: int) = (v >>> n) &&& 1u <> 0u
let inline private bits (v: uint32) (hi: int) (lo: int) = (v >>> lo) &&& ((if hi - lo + 1 >= 32 then 0xFFFFFFFFu else (1u <<< (hi - lo + 1)) - 1u))
let inline private fbits (v: uint32) = BitConverter.UInt32BitsToSingle v
let inline private ubits (f: float32) = BitConverter.SingleToUInt32Bits f
let private addr64 (lo: uint32) (hi: uint32) = (uint64 hi <<< 32) ||| uint64 lo

/// Exception carrying an "unimplemented feature" message out of the draw.
/// A model gap: hardware would execute the command, the model cannot.  The
/// command is reported (HWLINT gt_unimplemented_state, which fails a strict
/// Linux verdict) and completed without its effect, so one gap does not hang
/// the engine and wedge i915 (reset=0) for the rest of a run.
exception RenderUnsupported of string
/// A shader thread that never ends: a GPU hang on hardware too.
exception RenderHang of string
let private unsupported (m: string) : 'a = raise (RenderUnsupported m)

/// Report a model gap met by a command and complete the command.
let private gapDone (g: Gpu) (log: string -> unit) (cmd: string) (m: string) =
    // key on the message without its numbers, so repeats of one gap dedupe
    let shape = String(m.ToCharArray() |> Array.filter (fun ch -> not (Char.IsDigit ch)))
    let key = shape |> Seq.fold (fun h ch -> (h ^^^ int ch) * 16777619) (int 0x811C9DC5u)
    log ($"render gap: {cmd}: {m} (not modelled; command completed without effect)")
    Lint.report g "gt_unimplemented_state" (key &&& 0x7FFFFFFF)
        ($"3D: {cmd}: {m} (not modelled; completed without effect, results would not match hardware)")

// --------------------------------------------------------- vertex fetch --

module Topo =
    let [<Literal>] PointList = 0x01
    let [<Literal>] LineList = 0x02
    let [<Literal>] LineStrip = 0x03
    let [<Literal>] TriList = 0x04
    let [<Literal>] TriStrip = 0x05
    let [<Literal>] TriFan = 0x06
    let [<Literal>] QuadList = 0x07
    let [<Literal>] QuadStrip = 0x08
    let [<Literal>] LineListAdj = 0x09
    let [<Literal>] LineStripAdj = 0x0A
    let [<Literal>] TriListAdj = 0x0B
    let [<Literal>] TriStripAdj = 0x0C
    let [<Literal>] TriStripReverse = 0x0D
    let [<Literal>] Polygon = 0x0E
    let [<Literal>] RectList = 0x0F
    let [<Literal>] LineLoop = 0x10
    let [<Literal>] PointListBf = 0x11
    let [<Literal>] LineStripCont = 0x12
    let [<Literal>] LineStripBf = 0x13
    let [<Literal>] LineStripContBf = 0x14
    let [<Literal>] TriFanNoStipple = 0x16

/// A processed vertex: its VUE (dwords) and, after clip / viewport, its
/// screen position.
type Vtx =
    { Vue: uint32[]
      mutable X: float32
      mutable Y: float32
      mutable Z: float32
      /// 1/w (perspective) of the clip-space position.
      mutable InvW: float32
      /// Point sprite texture coordinate at this (point corner) vertex.
      mutable S: float32
      mutable T: float32 }

let private vtxOf (vue: uint32[]) = { Vue = vue; X = 0.0f; Y = 0.0f; Z = 0.0f; InvW = 1.0f; S = 0.0f; T = 0.0f }

// ---------------------------------------------------------- draw context --

/// One PS thread in flight: its pixels and what the output merger needs.
type private PsThread =
    { /// Lane -> pixel (x, y) (window coordinates incl. drawing rectangle origin).
      Px: int[]
      Py: int[]
      /// Pixels covered (dispatch mask) after early depth / stencil.
      mutable Mask: uint32
      /// Interpolated depth per lane.
      Z: float32[]
      Front: bool
      /// Late depth test done (first RT write) and its result.
      mutable LateDone: bool
      mutable LatePass: uint32 }

/// Everything a draw needs, resolved from the RState and the CS state.
type private Draw =
    { G: Gpu
      St: RState
      Cs: Compute.CsState
      Mem: GtMem
      Space: Space
      Log: string -> unit
      Tm: TexMem
      /// AUX-TT / CCS of this engine's address space.
      Ccs: RenderCcs.Ccs }

let private pkt (d: Draw) (name: string) (i: int) =
    let p = d.St.Pkt name
    if isNull p || i >= p.Length then 0u else p.[i]

/// Binding table base for a stage (binding table pointer from
/// 3DSTATE_BINDING_TABLE_POINTERS_*).
/// Note that the current draw uses state the model does not implement.
let private gap (d: Draw) (name: string) (detail: string) =
    if not (d.St.DrawGaps.ContainsKey name) then d.St.DrawGaps.[name] <- detail

/// Binding table offset from a 3DSTATE_BINDING_TABLE_POINTERS_* dword 1.
/// With the binding table pool enabled (Gfx11-12.0), bits 20:5 hold the
/// offset from the pool base shifted right by 3; without the pool, bits
/// 15:5 are a plain offset from Surface State Base.
let private btOffset (d: Draw) (dw1: uint32) =
    if d.Cs.BindingTablePoolEnabled then (dw1 &&& 0x1FFFE0u) <<< 3 else dw1 &&& 0xFFE0u

let private bindingTableVa (d: Draw) (off: uint32) =
    if d.Cs.BindingTablePoolEnabled then d.Cs.BindingTablePoolBase + uint64 off
    else d.Cs.SurfaceStateBase + uint64 off

let private surfaceAt (d: Draw) (btVa: uint64) (bti: int) =
    let e = d.Mem.Read32(d.Space, btVa + 4UL * uint64 bti)
    readSurfaceState d.Mem d.Space (d.Cs.SurfaceStateBase + uint64 (e &&& ~~~0x3Fu))

/// EU data-port view of the engine's address space.
type private EuMem(mem: GtMem, space: Space) =
    interface IEuMemory with
        member _.Read(va, buf, off, len) = mem.Read(space, va, buf, off, len)
        member _.Write(va, buf, off, len) = mem.Write(space, va, buf, off, len)

/// Push constants of a stage: CONSTANT_ALL (if its stage bit was used) or
/// the 3DSTATE_CONSTANT_* body; buffers 0-3 in order, each `read length`
/// 32-byte units (Gen12: absolute GPU addresses).
let private pushConstants (d: Draw) (stage: int) (name: string) : byte[] =
    let bufs = ResizeArray<struct (int * uint64)>()
    if d.St.ConstAllValid.[stage] then
        for b in d.St.ConstAll.[stage] do bufs.Add b
    else
        let p = d.St.Pkt name
        if not (isNull p) && p.Length >= 11 then
            for i in 0 .. 3 do
                let rl = int (if i % 2 = 0 then p.[1 + i / 2] &&& 0xFFFFu else p.[1 + i / 2] >>> 16)
                let a = addr64 (p.[3 + 2 * i] &&& ~~~0x1Fu) p.[4 + 2 * i]
                bufs.Add(struct (rl, a))
    // Buffer 0 is an offset from Dynamic State Base Address unless
    // CS_DEBUG_MODE2 "CONSTANT_BUFFER Address Offset Disable" (bit 4) is set
    // (Mesa iris / anv set it in their context init batch).
    if bufs.Count > 0 && d.G.U32 0x20D8 &&& 0x10u = 0u then
        let struct (rl, a) = bufs.[0]
        bufs.[0] <- struct (rl, d.Cs.DynamicStateBase + a)
    let total = bufs |> Seq.sumBy (fun (struct (rl, _)) -> rl)
    let out = Array.zeroCreate<byte> (total * 32)
    let mutable o = 0
    for struct (rl, a) in bufs do
        if rl > 0 then
            d.Mem.Read(d.Space, a, out, o, rl * 32) |> ignore
            o <- o + rl * 32
    out

// ------------------------------------------------------------- the URB ----

/// URB write (SFID 6, Gfx8+ SIMD8 messages): handles in the first payload
/// GRF, optional per-slot offsets and channel masks, then one GRF per dword
/// of data.  Offsets are in 16-byte (vec4) units.  Handles index `vues`.
let private urbSend (vues: ResizeArray<uint32[]>) (req: EuSharedSend) : byte[] =
    let desc = req.Desc
    let op = int (desc &&& 0xFu)
    let globalOff = int ((desc >>> 4) &&& 0x7FFu)
    let perSlot = bit desc 17
    let chMask = bit desc 15
    let p = req.Payload
    let dw (reg: int) (lane: int) = BitConverter.ToUInt32(p, reg * 32 + 4 * lane)
    match op with
    | 7 ->
        let hdr = 1 + (if perSlot then 1 else 0) + (if chMask then 1 else 0)
        let nData = req.Mlen + req.ExMlen - hdr
        for lane in 0 .. 7 do
            if bit req.ExecMask lane then
                let h = int (dw 0 lane)
                if h >= 0 && h < vues.Count then
                    let v = vues.[h]
                    let slotOff = globalOff + (if perSlot then int (dw 1 lane) else 0)
                    let mask = if chMask then int ((dw (if perSlot then 2 else 1) lane) >>> 16) &&& 0xFF else 0xFF
                    for k in 0 .. nData - 1 do
                        let di = slotOff * 4 + k
                        if (k >= 8 || (mask >>> k) &&& 1 <> 0) && di < v.Length then v.[di] <- dw (hdr + k) lane
        null
    | 8 ->
        // SIMD8 read: rlen GRFs, one dword of the entry per GRF
        let r = Array.zeroCreate<byte> (req.Rlen * 32)
        for lane in 0 .. 7 do
            if bit req.ExecMask lane then
                let h = int (dw 0 lane)
                if h >= 0 && h < vues.Count then
                    let v = vues.[h]
                    let slotOff = globalOff + (if perSlot then int (dw 1 lane) else 0)
                    for k in 0 .. req.Rlen - 1 do
                        let di = slotOff * 4 + k
                        if di < v.Length then BitConverter.TryWriteBytes(Span<byte>(r, k * 32 + 4 * lane, 4), v.[di]) |> ignore
        r
    | _ -> raise (EuSharedUnsupported ($"URB message opcode {op}"))

// ------------------------------------------------------------- the VF ----

let private formatOrNull (id: int) = RenderSurf.format id

/// Fetch the VF output (element array -> VUE slots) for one vertex.
let private fetchVertex (d: Draw) (vueDw: int) (index: uint32) (instance: uint32) (startInstance: uint32)
                        (vertexIdForSgvs: uint32) (xp: uint32[]) : uint32[] =
    let vue = Array.zeroCreate<uint32> vueDw
    let ve = d.St.Ve
    let n = ve.Length / 2
    let tmp = Array.zeroCreate<uint32> 4
    let buf = Array.zeroCreate<byte> 32
    for e in 0 .. n - 1 do
        let d0 = ve.[2 * e]
        let d1 = ve.[2 * e + 1]
        if bit d0 25 then
            let vbi = int (bits d0 31 26)
            let fmtId = int (bits d0 24 16)
            let off = int (bits d0 11 0)
            let vb = d.St.Vb.[vbi]
            let f = formatOrNull fmtId
            tmp.[0] <- 0u; tmp.[1] <- 0u; tmp.[2] <- 0u; tmp.[3] <- (if not (isNull f) && f.IsInt then 1u else ubits 1.0f)
            let controls = [| int (bits d1 30 28); int (bits d1 26 24); int (bits d1 22 20); int (bits d1 18 16) |]
            let needSrc = controls |> Array.exists (fun c -> c = 1)
            if needSrc && not (isNull vb) && not (bit vb.[0] 13) && not (isNull f) then
                let pitch = int (bits vb.[0] 11 0)
                let baseA = addr64 vb.[1] vb.[2]
                let size = vb.[3]
                let struct (inst, rate) = d.St.Instancing.[e]
                let idx =
                    if inst then (if rate = 0u then startInstance else startInstance + instance / rate)
                    else index
                let byteOff = uint64 idx * uint64 pitch + uint64 off
                let cpp = max 1 (f.Bpb / 8)
                if byteOff + uint64 cpp <= uint64 size then
                    d.Mem.Read(d.Space, baseA + byteOff, buf, 0, cpp) |> ignore
                    decode f buf 0 tmp
                else
                    tmp.[0] <- 0u; tmp.[1] <- 0u; tmp.[2] <- 0u; tmp.[3] <- 0u
            for c in 0 .. 3 do
                let v =
                    match controls.[c] with
                    | 0 -> None
                    | 1 -> Some tmp.[c]
                    | 2 -> Some 0u
                    | 3 -> Some (ubits 1.0f)
                    | 4 -> Some 1u
                    | 7 -> Some 0u   // STORE_PID
                    | _ -> Some 0u
                match v with
                | Some x when 4 * e + c < vue.Length -> vue.[4 * e + c] <- x
                | _ -> ()
    // system generated values
    let sg = pkt d "3DSTATE_VF_SGVS" 1
    if bit sg 15 then
        let i = 4 * int (bits sg 5 0) + int (bits sg 14 13)
        if i < vue.Length then vue.[i] <- vertexIdForSgvs
    if bit sg 31 then
        let i = 4 * int (bits sg 21 16) + int (bits sg 30 29)
        if i < vue.Length then vue.[i] <- instance
    let sg2 = pkt d "3DSTATE_VF_SGVS_2" 1
    let sg2b = pkt d "3DSTATE_VF_SGVS_2" 2
    // XP0 (dw1 15, offset 5:0, comp 14:13), XP1 (dw1 31, 21:16, 30:29), XP2 (dw2 15, 5:0, 14:13)
    if bit sg2 15 then
        let i = 4 * int (bits sg2 5 0) + int (bits sg2 14 13)
        if i < vue.Length then vue.[i] <- xp.[0]
    if bit sg2 31 then
        let i = 4 * int (bits sg2 21 16) + int (bits sg2 30 29)
        if i < vue.Length then vue.[i] <- xp.[1]
    if bit sg2b 15 then
        let i = 4 * int (bits sg2b 5 0) + int (bits sg2b 14 13)
        if i < vue.Length then vue.[i] <- xp.[2]
    vue

// ------------------------------------------------------------- the VS ----

/// Run the VS (SIMD8) over `vues` in place (inputs read from the entry,
/// outputs written back to it, as on Gfx12 where Mesa reuses the entry).
let private runVs (d: Draw) (vues: ResizeArray<uint32[]>) : int64 =
    let vs = d.St.Pkt "3DSTATE_VS"
    if isNull vs || not (bit vs.[7] 0) then 0L
    else
    let ksp = addr64 (vs.[1] &&& ~~~0x3Fu) vs.[2]
    let readOff = int (bits vs.[6] 9 4)
    let readLen = int (bits vs.[6] 16 11)
    let grfStart = int (bits vs.[6] 24 20)
    let scratch = addr64 (vs.[4] &&& ~~~0x3FFu) vs.[5]
    let pts = int (bits vs.[4] 3 0)
    let consts = pushConstants d 0 "3DSTATE_CONSTANT_VS"
    let btPtr = btOffset d (pkt d "3DSTATE_BINDING_TABLE_POINTERS_VS" 1)
    let sampPtr = pkt d "3DSTATE_SAMPLER_STATE_POINTERS_VS" 1 &&& ~~~0x1Fu
    let es = EuState()
    es.GeneralStateBase <- d.Cs.GeneralStateBase
    es.SurfaceStateBase <- d.Cs.SurfaceStateBase
    es.DynamicStateBase <- d.Cs.DynamicStateBase
    es.InstructionBase <- d.Cs.InstructionBase
    es.BindlessSurfaceStateBase <- d.Cs.BindlessSurfaceStateBase
    es.BindlessSamplerStateBase <- d.Cs.BindlessSamplerStateBase
    es.BindingTablePoolBase <- d.Cs.BindingTablePoolBase
    es.BindingTablePoolEnabled <- d.Cs.BindingTablePoolEnabled
    es.KernelStartOffset <- ksp
    es.BindingTablePointer <- btPtr
    es.SamplerStatePointer <- sampPtr
    es.ScratchSpaceBasePointer <- scratch
    es.PerThreadScratchSpace <- pts
    es.SimdWidth <- 8
    let sctx : RenderSampler.SamplerCtx =
        { Mem = d.Mem; Space = d.Space; SurfaceStateBase = d.Cs.SurfaceStateBase; DynamicStateBase = d.Cs.DynamicStateBase
          BindlessSurfaceStateBase = d.Cs.BindlessSurfaceStateBase; BindlessSamplerStateBase = d.Cs.BindlessSamplerStateBase
          BindingTable = bindingTableVa d btPtr; SamplerStatePointer = sampPtr; Note = (fun n -> gap d n ""); Ccs = d.Ccs }
    es.SharedFunctions <-
        { new IEuSharedFunctions with
            member _.Send req =
                match req.Sfid with
                | Sfid.Urb -> urbSend vues req
                | Sfid.Sampler -> RenderSampler.send sctx req
                | s -> raise (EuSharedUnsupported ($"VS send to SFID {s}")) }
    let eu = EuMem(d.Mem, d.Space)
    let mutable instrs = 0L
    let n = vues.Count
    let mutable first = 0
    // Snapshot the inputs: the VS overwrites the entry it reads.
    let inputs = Array.init n (fun i -> Array.copy vues.[i])
    while first < n do
        let cnt = min 8 (n - first)
        let threads =
            [| let g = Array.zeroCreate<byte> 4096
               let put (r: int) (lane: int) (v: uint32) =
                   if r < 128 then BitConverter.TryWriteBytes(Span<byte>(g, r * 32 + 4 * lane, 4), v) |> ignore
               put 0 3 (sampPtr ||| uint32 pts)
               put 0 4 btPtr
               put 0 5 ((uint32 scratch &&& 0xFFFFFC00u))
               for l in 0 .. cnt - 1 do put 1 l (uint32 (first + l))
               // push constants then vertex data (SOA: one GRF per dword of the entry)
               let cregs = consts.Length / 32
               Array.blit consts 0 g (grfStart * 32) (min consts.Length (4096 - grfStart * 32))
               let dataStart = grfStart + cregs
               for k in 0 .. readLen * 8 - 1 do
                   for l in 0 .. cnt - 1 do
                       let src = inputs.[first + l]
                       let di = readOff * 8 + k
                       put (dataStart + k) l (if di < src.Length then src.[di] else 0u)
               yield { Grf = g; ChannelMask = (1u <<< cnt) - 1u } |]
        match runThreadGroup eu es threads Compute.MAX_STEPS_PER_GROUP with
        | Completed k -> instrs <- instrs + k
        | Fault f -> d.Log($"VS EU fault: va 0x{f.Va:x} ip 0x{f.Ip:x}: {f.Message}")
        | EuResult.Unsupported(ip, m) -> unsupported ($"VS EU 0x{ip:x}: {m}")
        | StepLimit _ -> raise (RenderHang "VS thread never ends")
        d.St.VsThreads <- d.St.VsThreads + 1L
        first <- first + cnt
    instrs

// ------------------------------------------------- clip, viewport, setup --

let private vpTransform (d: Draw) (v: Vtx) (vpIndex: int) (persp: bool) (vpEnable: bool) =
    let vue = v.Vue
    let x, y, z, w = fbits vue.[4], fbits vue.[5], fbits vue.[6], fbits vue.[7]
    let x, y, z, iw =
        if persp && w <> 0.0f then x / w, y / w, z / w, 1.0f / w else x, y, z, 1.0f
    v.InvW <- iw
    if vpEnable then
        let ptr = pkt d "3DSTATE_VIEWPORT_STATE_POINTERS_SF_CLIP" 1 &&& ~~~0x3Fu
        let va = d.Cs.DynamicStateBase + uint64 ptr + 64UL * uint64 vpIndex
        let m i = fbits (d.Mem.Read32(d.Space, va + 4UL * uint64 i))
        v.X <- m 0 * x + m 3
        v.Y <- m 1 * y + m 4
        v.Z <- m 2 * z + m 5
    else
        v.X <- x; v.Y <- y; v.Z <- z

/// Homogeneous clip of a convex polygon (clip-space VUEs) against the
/// planes dot(p, pos) >= 0; attributes interpolate linearly in clip space.
let private clipPoly (poly: uint32[] list) (planes: (float32 * float32 * float32 * float32) list) : uint32[] list =
    let mutable cur = poly
    for (a, b, c, e) in planes do
        if not cur.IsEmpty then
            let dist (v: uint32[]) = a * fbits v.[4] + b * fbits v.[5] + c * fbits v.[6] + e * fbits v.[7]
            let arr = List.toArray cur
            let out = ResizeArray<uint32[]>()
            for i in 0 .. arr.Length - 1 do
                let p = arr.[i]
                let q = arr.[(i + 1) % arr.Length]
                let dp = dist p
                let dq = dist q
                if dp >= 0.0f then out.Add p
                if (dp >= 0.0f) <> (dq >= 0.0f) then
                    let t = dp / (dp - dq)
                    let nv = Array.init p.Length (fun k -> ubits (fbits p.[k] + t * (fbits q.[k] - fbits p.[k])))
                    // non-float VUE dwords (header) taken from p
                    for k in 0 .. 3 do nv.[k] <- p.[k]
                    out.Add nv
            cur <- List.ofSeq out
    cur

/// Clip a line segment (clip-space VUEs) against the planes; None if it is
/// entirely outside.
let private clipSeg (a: uint32[]) (b: uint32[]) (planes: (float32 * float32 * float32 * float32) list) =
    let mutable t0, t1 = 0.0f, 1.0f
    let mutable keep = true
    for (pa, pb, pc, pe) in planes do
        if keep then
            let dist (v: uint32[]) = pa * fbits v.[4] + pb * fbits v.[5] + pc * fbits v.[6] + pe * fbits v.[7]
            let da, db = dist a, dist b
            if da < 0.0f && db < 0.0f then keep <- false
            elif da < 0.0f then t0 <- max t0 (da / (da - db))
            elif db < 0.0f then t1 <- min t1 (da / (da - db))
    if not keep || t0 > t1 then None
    else
        let at (t: float32) =
            if t = 0.0f then a elif t = 1.0f then b
            else
                let nv = Array.init a.Length (fun k -> ubits (fbits a.[k] + t * (fbits b.[k] - fbits a.[k])))
                for k in 0 .. 3 do nv.[k] <- a.[k]
                nv
        Some (at t0, at t1)

// ---------------------------------------------------------- output merger --

let private blendFactor (f: int) (src: float32[]) (src1: float32[]) (dst: float32[]) (cc: float32[]) (c: int) =
    match f with
    | 0x01 -> 1.0f
    | 0x02 -> src.[c]
    | 0x03 -> src.[3]
    | 0x04 -> dst.[3]
    | 0x05 -> dst.[c]
    | 0x06 -> if c = 3 then 1.0f else min src.[3] (1.0f - dst.[3])
    | 0x07 -> cc.[c]
    | 0x08 -> cc.[3]
    | 0x09 -> src1.[c]
    | 0x0A -> src1.[3]
    | 0x11 -> 0.0f
    | 0x12 -> 1.0f - src.[c]
    | 0x13 -> 1.0f - src.[3]
    | 0x14 -> 1.0f - dst.[3]
    | 0x15 -> 1.0f - dst.[c]
    | 0x17 -> 1.0f - cc.[c]
    | 0x18 -> 1.0f - cc.[3]
    | 0x19 -> 1.0f - src1.[c]
    | 0x1A -> 1.0f - src1.[3]
    | _ -> 0.0f

let private blendFunc (fn: int) (s: float32) (sf: float32) (dv: float32) (df: float32) =
    match fn with
    | 0 -> s * sf + dv * df
    | 1 -> s * sf - dv * df
    | 2 -> dv * df - s * sf
    | 3 -> min s dv
    | 4 -> max s dv
    | _ -> s * sf + dv * df

let private logicOp (op: int) (s: uint32) (dv: uint32) =
    match op with
    | 0 -> 0u
    | 1 -> ~~~(s ||| dv)
    | 2 -> ~~~s &&& dv
    | 3 -> ~~~s
    | 4 -> s &&& ~~~dv
    | 5 -> ~~~dv
    | 6 -> s ^^^ dv
    | 7 -> ~~~(s &&& dv)
    | 8 -> s &&& dv
    | 9 -> ~~~(s ^^^ dv)
    | 10 -> dv
    | 11 -> ~~~s ||| dv
    | 12 -> s
    | 13 -> s ||| ~~~dv
    | 14 -> s ||| dv
    | _ -> 0xFFFFFFFFu

let private compare (f: int) (s: float32) (dv: float32) =
    match f with
    | 0 -> true
    | 1 -> false
    | 2 -> s < dv
    | 3 -> s = dv
    | 4 -> s <= dv
    | 5 -> s > dv
    | 6 -> s <> dv
    | _ -> s >= dv

let private compareU (f: int) (s: uint32) (dv: uint32) =
    match f with
    | 0 -> true
    | 1 -> false
    | 2 -> s < dv
    | 3 -> s = dv
    | 4 -> s <= dv
    | 5 -> s > dv
    | 6 -> s <> dv
    | _ -> s >= dv

let private stencilOp (op: int) (cur: uint32) (refv: uint32) =
    match op with
    | 0 -> cur
    | 1 -> 0u
    | 2 -> refv &&& 0xFFu
    | 3 -> min 255u (cur + 1u)
    | 4 -> if cur = 0u then 0u else cur - 1u
    | 5 -> (cur + 1u) &&& 0xFFu
    | 6 -> (cur - 1u) &&& 0xFFu
    | _ -> (~~~cur) &&& 0xFFu

/// Depth / stencil buffers of the draw.
type private DepthBuf =
    { Surf: Surf option
      Fmt: int
      Write: bool
      Stencil: Surf option
      StencilWrite: bool
      Lod: int
      MinArray: int
      /// HiZ buffer when 3DSTATE_DEPTH_BUFFER enables it: base, pitch, QPitch (HiZ rows).
      Hiz: (uint64 * int * int) option }

let private depthSurf (d: Draw) : DepthBuf =
    let db = d.St.Pkt "3DSTATE_DEPTH_BUFFER"
    let sb = d.St.Pkt "3DSTATE_STENCIL_BUFFER"
    let mk (p: uint32[]) (fmtId: int) (cpp: int) (ha: int) (va: int) (pitchMask: uint32) (trmDw: int) =
        let w = int (bits p.[4] 14 1) + 1
        let h = int (bits p.[4] 30 17) + 1
        let depth = int (bits p.[5] 30 20) + 1
        let f = RenderSurf.format fmtId
        { Type = SurfType.S2D; FormatId = fmtId; Fmt = f; Tile = Tile.Y; Trm = int (bits p.[trmDw] 31 30)
          Width = w; Height = h; Depth = depth; Pitch = int (p.[1] &&& pitchMask) + 1
          QPitch = int (bits p.[7] 14 0) <<< 2; Base = addr64 p.[2] p.[3]; MipCount = 0; MinLod = 0
          HAlign = ha; VAlign = va; IsArray = depth > 1; MinArray = int (bits p.[5] 18 8)
          RtvExtent = int (bits p.[7] 31 21); XOff = 0; YOff = 0; Scs = [| 4; 5; 6; 7 |]; AuxMode = 0
          AuxBase = 0UL; AuxPitch = 0; ClearValueAddrEnable = false; ClearValueAddr = 0UL; NumSamples = 1
          Raw = [||] }
    let ds, fmt, wr, lod, minA =
        if isNull db || db.Length < 8 || bits db.[1] 31 29 = 7u then None, 0, false, 0, 0
        else
            let fmt = int (bits db.[1] 26 24)
            // D32_FLOAT 1 -> R32_FLOAT, D24_UNORM_X8 3 -> R24_UNORM_X8_TYPELESS, D16 5 -> R16_UNORM
            let fid, cpp = match fmt with 1 -> 0xD8, 4 | 3 -> 0xD9, 4 | _ -> 0x10A, 2
            let va = if fmt = 5 then 8 else 4
            Some (mk db fid cpp 8 va 0x3FFFFu 6), fmt, bit db.[1] 28, int (bits db.[7] 19 16), int (bits db.[5] 18 8)
    let ss, swr =
        if isNull sb || sb.Length < 8 || bits sb.[1] 31 29 = 7u then None, false
        else Some (mk sb 0x140 1 16 8 0x1FFFFu 6), bit sb.[1] 28
    { Surf = ds; Fmt = fmt; Write = wr; Stencil = ss; StencilWrite = swr; Lod = lod; MinArray = minA
      Hiz =
        let h = d.St.Pkt "3DSTATE_HIER_DEPTH_BUFFER"
        if ds.IsNone || not (bit db.[1] 22) || isNull h || h.Length < 5 then None
        else
            let hb = addr64 h.[2] h.[3]
            if hb = 0UL then None else Some (hb, int (h.[1] &&& 0x1FFFFu) + 1, int (bits h.[4] 14 0)) }

let private readDepthRaw (d: Draw) (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) =
    let va = elementVa s x y (slice + db.MinArray) db.Lod
    let b = d.Tm.ReadElem(va, if db.Fmt = 5 then 2 else 4)
    match db.Fmt with
    | 1 -> fbits (BitConverter.ToUInt32(b, 0))
    | 3 -> float32 (float (BitConverter.ToUInt32(b, 0) &&& 0xFFFFFFu) / 16777215.0)
    | _ -> float32 (float (BitConverter.ToUInt16(b, 0)) / 65535.0)

let private writeDepthRaw (d: Draw) (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) (z: float32) =
    let va = elementVa s x y (slice + db.MinArray) db.Lod
    let z = if Single.IsNaN z then 0.0f else z
    match db.Fmt with
    | 1 -> d.Tm.WriteElem(va, BitConverter.GetBytes(ubits z), 4)
    | 3 ->
        let old = BitConverter.ToUInt32(d.Tm.ReadElem(va, 4), 0)
        let v = uint32 (Math.Round(float (max 0.0f (min 1.0f z)) * 16777215.0))
        d.Tm.WriteElem(va, BitConverter.GetBytes((old &&& 0xFF000000u) ||| v), 4)
    | _ ->
        let v = uint16 (Math.Round(float (max 0.0f (min 1.0f z)) * 65535.0))
        d.Tm.WriteElem(va, BitConverter.GetBytes v, 2)

// ------------------------------------------------------------------ HiZ --
//
// The HiZ buffer holds one 16-byte element per 8x4 pixel block of the depth
// surface (Mesa isl: ISL_FORMAT_HIZ, Y-tiled; array slices QPitch rows
// apart).  The model keeps just the state the guest can observe: whether a
// block is fast-cleared.  A cleared block reads as the *current*
// 3DSTATE_CLEAR_PARAMS depth value (iris changes the clear value without a
// new WM_HZ_OP when the slice is already cleared, iris_clear.c
// fast_clear_depth); depth writes, depth resolves and partial clears fill
// it into the depth surface first.  Intel's HiZ encoding is undocumented: a
// cleared block carries the model's marker in its first dword, anything else
// means "the depth surface holds the data".

let private HizClear = 0x5A49484Du

let private hizVa (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) =
    match db.Hiz with
    | None -> 0UL
    | Some (hb, hp, hq) ->
        let ox, oy = lodOffset s db.Lod
        let bx = (x + ox) / 8
        let by = (y + oy) / 4 + (slice + db.MinArray) * hq
        hb + uint64 (tiledOffset Tile.Y hp (int64 bx * 16L) (int64 by))

let private hizIsClear (d: Draw) (va: uint64) = va <> 0UL && d.Mem.Read32(d.Space, va) = HizClear

let private hizMark (d: Draw) (va: uint64) (clear: bool) =
    if va <> 0UL then d.Mem.Write(d.Space, va, BitConverter.GetBytes(if clear then HizClear else 0u), 0, 4) |> ignore

let private clearDepthValue (d: Draw) = fbits (pkt d "3DSTATE_CLEAR_PARAMS" 1)

/// Fill the cleared 8x4 block holding (x, y) with the clear depth and unmark it.
let private hizMaterialize (d: Draw) (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) (va: uint64) =
    let w, h, _ = lodSize s db.Lod
    let cv = clearDepthValue d
    let x0, y0 = x / 8 * 8, y / 4 * 4
    for yy in y0 .. min (h - 1) (y0 + 3) do
        for xx in x0 .. min (w - 1) (x0 + 7) do writeDepthRaw d db s xx yy slice cv
    hizMark d va false

let private readDepth (d: Draw) (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) =
    if db.Hiz.IsSome && hizIsClear d (hizVa db s x y slice) then
        // as the depth surface would hold it
        let cv = clearDepthValue d
        match db.Fmt with
        | 1 -> cv
        | 3 -> float32 (Math.Round(float (max 0.0f (min 1.0f cv)) * 16777215.0) / 16777215.0)
        | _ -> float32 (Math.Round(float (max 0.0f (min 1.0f cv)) * 65535.0) / 65535.0)
    else readDepthRaw d db s x y slice

let private writeDepth (d: Draw) (db: DepthBuf) (s: Surf) (x: int) (y: int) (slice: int) (z: float32) =
    if db.Hiz.IsSome then
        let va = hizVa db s x y slice
        if hizIsClear d va then hizMaterialize d db s x y slice va
    writeDepthRaw d db s x y slice z

/// Depth bounds / stencil / depth test for one pixel; applies stencil and
/// depth writes.  Returns true if the pixel passes.
let private depthStencil (d: Draw) (db: DepthBuf) (x: int) (y: int) (slice: int) (z: float32) (front: bool) : bool =
    let wds = d.St.Pkt "3DSTATE_WM_DEPTH_STENCIL"
    let w1 = if isNull wds then 0u else wds.[1]
    let w2 = if isNull wds || wds.Length < 3 then 0u else wds.[2]
    let w3 = if isNull wds || wds.Length < 4 then 0u else wds.[3]
    // depth clamp to the CC viewport
    let ccPtr = pkt d "3DSTATE_VIEWPORT_STATE_POINTERS_CC" 1 &&& ~~~0x1Fu
    let z =
        if ccPtr <> 0u then
            let va = d.Cs.DynamicStateBase + uint64 ccPtr
            let mn = fbits (d.Mem.Read32(d.Space, va))
            let mx = fbits (d.Mem.Read32(d.Space, va + 4UL))
            max mn (min mx z)
        else z
    let depthTest = bit w1 1 && db.Surf.IsSome
    let depthWrite = bit w1 0 && db.Write && db.Surf.IsSome
    let stTest = bit w1 3 && db.Stencil.IsSome
    let mutable pass = true
    let mutable stencilVal = 0u
    let mutable stencilVa = 0UL
    // depth bounds
    let dbp = d.St.Pkt "3DSTATE_DEPTH_BOUNDS"
    if not (isNull dbp) && dbp.Length >= 4 && bit dbp.[1] 0 && db.Surf.IsSome then
        let cur = readDepth d db db.Surf.Value x y slice
        if cur < fbits dbp.[2] || cur > fbits dbp.[3] then pass <- false
    let back = not front && bit w1 4
    let sFunc = int (if back then bits w1 22 20 else bits w1 10 8)
    let sFail = int (if back then bits w1 19 17 else bits w1 31 29)
    let sZFail = int (if back then bits w1 16 14 else bits w1 28 26)
    let sPass = int (if back then bits w1 13 11 else bits w1 25 23)
    let sTestMask = if back then bits w2 15 8 else bits w2 31 24
    let sWriteMask = if back then bits w2 7 0 else bits w2 23 16
    let sRef = if back then bits w3 7 0 else bits w3 15 8
    let stencilUpdate (op: int) =
        if stTest && bit w1 2 && db.StencilWrite then
            let nv = stencilOp op stencilVal sRef
            let v = (stencilVal &&& ~~~sWriteMask) ||| (nv &&& sWriteMask)
            d.Tm.WriteElem(stencilVa, [| byte v |], 1)
    if pass && stTest then
        let s = db.Stencil.Value
        stencilVa <- elementVa s x y (slice + db.MinArray) db.Lod
        stencilVal <- uint32 (d.Tm.ReadElem(stencilVa, 1).[0])
        if not (compareU sFunc (sRef &&& sTestMask) (stencilVal &&& sTestMask)) then
            pass <- false
            stencilUpdate sFail
    if pass then
        let dpass =
            if depthTest then
                let cur = readDepth d db db.Surf.Value x y slice
                compare (int (bits w1 7 5)) z cur
            else true
        if dpass then
            if stTest then stencilUpdate sPass
            if depthWrite then writeDepth d db db.Surf.Value x y slice z
        else
            if stTest then stencilUpdate sZFail
            pass <- false
    pass

// ------------------------------------------------------------ PS / raster --

/// One render target write message (SFID 5, message type 12) from PS thread t.
let private rtWrite (d: Draw) (btVa: uint64) (th: PsThread) (db: DepthBuf) (lateZ: bool) (req: EuSharedSend) =
    let desc = req.Desc
    let bti = int (desc &&& 0xFFu)
    let mc = int ((desc >>> 8) &&& 7u)
    let slotGroup = int ((desc >>> 11) &&& 1u)
    let mt = int ((desc >>> 14) &&& 0xFu)
    if mt <> 12 then raise (EuSharedUnsupported ($"render cache message type {mt}"))
    let rtIndex = int ((req.ExDesc >>> 12) &&& 7u)
    let nullRt = bit req.ExDesc 20
    let src0Alpha = bit req.ExDesc 15
    let extra = d.St.Pkt "3DSTATE_PS_EXTRA"
    let e1 = if isNull extra then 0u else extra.[1]
    let oMask = bit e1 29
    let compDepth = bits e1 27 26 <> 0u
    let compStencil = bit e1 5
    // Lanes of the dispatch this message covers: the send's channel offset
    // (Mesa sets the group to 16 for the slot-group-1 half of SIMD32, 8 for
    // the upper dual-source SIMD8 message).
    let laneBase = req.ChanOffset
    ignore slotGroup
    let lanes, dualSrc, replicated =
        match mc with
        | 0 -> 16, false, false
        | 1 -> 16, false, true
        | 2 | 3 -> 8, true, false
        | 4 -> 8, false, false
        | _ -> raise (EuSharedUnsupported ($"RT write message control {mc}"))
    let p = req.Payload
    let rpc = if replicated then 0 else lanes / 8
    let mutable reg = if req.Header then 2 else 0
    let f32 (r: int) (lane: int) = fbits (BitConverter.ToUInt32(p, r * 32 + 4 * lane))
    let u32 (r: int) (lane: int) = BitConverter.ToUInt32(p, r * 32 + 4 * lane)
    let a0Reg = if src0Alpha then (let r = reg in reg <- reg + rpc; r) else -1
    let omReg = if oMask then (let r = reg in reg <- reg + 1; r) else -1
    let colReg = reg
    reg <- reg + (if replicated then 1 else 4 * rpc)
    let col1Reg = if dualSrc then (let r = reg in reg <- reg + 4 * rpc; r) else -1
    let depthReg = if compDepth then (let r = reg in reg <- reg + rpc; r) else -1
    let _stencilReg = if compStencil then (let r = reg in reg <- reg + 1; r) else -1
    let chan (baseReg: int) (c: int) (lane: int) =
        if replicated then u32 baseReg c
        else u32 (baseReg + c * rpc + lane / 8) (lane % 8)
    // pixels this message covers
    let mutable mask = 0u
    for i in 0 .. lanes - 1 do
        let pl = laneBase + i
        if bit req.ExecMask i && bit th.Mask pl then mask <- mask ||| (1u <<< i)
    // oMask (single sample: bit 0)
    if omReg >= 0 then
        for i in 0 .. lanes - 1 do
            let om = BitConverter.ToUInt16(p, omReg * 32 + 2 * ((laneBase + i) % 16))
            if om &&& 1us = 0us then mask <- mask &&& ~~~(1u <<< i)
    // late depth / stencil (first RT write of the thread)
    if lateZ then
        if not th.LateDone then
            th.LateDone <- true
            let mutable pass = 0u
            for i in 0 .. lanes - 1 do
                let pl = laneBase + i
                if bit mask i then
                    let z = if depthReg >= 0 then f32 (depthReg + i / 8) (i % 8) else th.Z.[pl]
                    if depthStencil d db th.Px.[pl] th.Py.[pl] 0 z th.Front then
                        pass <- pass ||| (1u <<< pl)
                        d.St.Pixels <- d.St.Pixels + 1L
            th.LatePass <- th.LatePass ||| pass
        for i in 0 .. lanes - 1 do
            if not (bit th.LatePass (laneBase + i)) then mask <- mask &&& ~~~(1u <<< i)
    if not nullRt && mask <> 0u then
        let rt = surfaceAt d btVa bti
        if rt.Type <> SurfType.Null && not (isNull rt.Fmt) then
            let f = rt.Fmt
            let isInt = f.IsInt
            // BLEND_STATE + entry
            let bsp = pkt d "3DSTATE_BLEND_STATE_POINTERS" 1 &&& ~~~0x3Fu
            let bsVa = d.Cs.DynamicStateBase + uint64 bsp
            let bs0 = d.Mem.Read32(d.Space, bsVa)
            let e0 = d.Mem.Read32(d.Space, bsVa + 4UL + 8UL * uint64 rtIndex)
            let e1b = d.Mem.Read32(d.Space, bsVa + 8UL + 8UL * uint64 rtIndex)
            let ccp = pkt d "3DSTATE_CC_STATE_POINTERS" 1 &&& ~~~0x3Fu
            let ccVa = d.Cs.DynamicStateBase + uint64 ccp
            let cc = Array.init 4 (fun i -> fbits (d.Mem.Read32(d.Space, ccVa + 8UL + 4UL * uint64 i)))
            let writeMask = (if bit e0 2 then 0 else 1) ||| (if bit e0 1 then 0 else 2) ||| (if bit e0 0 then 0 else 4) ||| (if bit e0 3 then 0 else 8)
            let blendOn = bit e0 31 && not isInt
            let indepAlpha = bit bs0 30
            let preClamp = bit e1b 1
            let postClamp = bit e1b 0
            let clampRange = int (bits e1b 3 2)
            let logicOn = bit e1b 31
            let alphaTest = bit bs0 27
            let alphaFunc = int (bits bs0 26 24)
            let alphaRef = fbits (d.Mem.Read32(d.Space, ccVa + 4UL))
            let a2one = bit bs0 29
            // fast clear / resolve ops: 3DSTATE_PS dw6 Fast Clear Enable (8),
            // Render Target Resolve Type (7:6).  Mesa: fast clear = enable;
            // ambiguate = enable + FAST_CLEAR_0; partial / full resolve.
            let ps = d.St.Pkt "3DSTATE_PS"
            let fcEn = not (isNull ps) && bit ps.[6] 8
            let rType = if isNull ps then 0 else int (bits ps.[6] 7 6)
            // 0 draw, 1 fast clear, 2 ambiguate, 3 partial resolve, 4 full resolve
            let op = if fcEn && rType = 2 then 2 elif fcEn then 1 elif rType = 1 then 3 elif rType = 3 then 4 else 0
            let fastClear = op = 1
            let resolve = op >= 2
            let ccsOn = RenderCcs.usesCcs rt.AuxMode && d.Ccs.Enabled
            let clearRaw =
                if rt.ClearValueAddrEnable then Array.init 4 (fun i -> d.Mem.Read32(d.Space, rt.ClearValueAddr + 4UL * uint64 i))
                else Array.zeroCreate 4
            // without a CCS a fast clear can only write the colour itself
            let clearColor = if fastClear && not ccsOn then clearRaw else null
            let clampF (x: float32) =
                match clampRange with
                | 0 -> max 0.0f (min 1.0f x)
                | 1 -> max -1.0f (min 1.0f x)
                | _ -> x
            let src = Array.zeroCreate<float32> 4
            let src1 = Array.zeroCreate<float32> 4
            let dstv = Array.zeroCreate<uint32> 4
            let dstf = Array.zeroCreate<float32> 4
            let outv = Array.zeroCreate<uint32> 4
            let cpp = f.Cpp
            let ebuf = Array.zeroCreate<byte> 16
            // a render target's "MIP Count / LOD" field is the LOD rendered to
            let rtLod = rt.MipCount
            if rt.AuxMode <> 0 && not (RenderCcs.usesCcs rt.AuxMode) then gap d ("rt_aux" + string rt.AuxMode) ""
            if RenderCcs.usesCcs rt.AuxMode && not d.Ccs.Enabled then gap d "rt_ccs_without_aux_table" ""
            if fastClear && not ccsOn then gap d "rt_fast_clear_without_ccs" ""
            let rtW, rtH = max 1 (rt.Width >>> rtLod), max 1 (rt.Height >>> rtLod)
            // the clear colour in the surface format (sRGB-encoded for sRGB formats)
            let clearNative () = RenderCcs.clearBytes d.Mem d.Space rt
            // a CLEAR block becomes real data: fill its 256 B with the clear colour
            let materialize (va: uint64) =
                let nb = clearNative ()
                let blk = Array.zeroCreate<byte> 256
                let mutable o = 0
                while o + cpp <= 256 do
                    Array.blit nb 0 blk o cpp
                    o <- o + cpp
                d.Mem.Write(d.Space, va &&& ~~~255UL, blk, 0, 256) |> ignore
            if fastClear && ccsOn && rt.ClearValueAddrEnable && cpp <= 8 then
                // the hardware stores the converted (surface format) clear value at +16
                d.Mem.Write(d.Space, rt.ClearValueAddr + 16UL, clearNative (), 0, 8) |> ignore
            if (fastClear && ccsOn) || resolve then
                for i in 0 .. lanes - 1 do
                    if bit mask i then
                        let pl = laneBase + i
                        let x, y = th.Px.[pl], th.Py.[pl]
                        if ccsOn && x >= 0 && y >= 0 && x < rtW && y < rtH then
                            let va = elementVa rt x y rt.MinArray rtLod
                            let st0 = d.Ccs.State va
                            match op with
                            | 1 -> if st0 <> RenderCcs.Clear then d.Ccs.SetState(va, RenderCcs.Clear)
                            | 2 -> if st0 <> RenderCcs.Uncompressed then d.Ccs.SetState(va, RenderCcs.Uncompressed)
                            | 3 ->
                                if st0 = RenderCcs.Clear then
                                    materialize va
                                    d.Ccs.SetState(va, RenderCcs.Uncompressed)
                            | _ ->
                                if st0 = RenderCcs.Clear then materialize va
                                if st0 <> RenderCcs.Uncompressed then d.Ccs.SetState(va, RenderCcs.Uncompressed)
            else
                for i in 0 .. lanes - 1 do
                    if bit mask i then
                        let pl = laneBase + i
                        let x, y = th.Px.[pl], th.Py.[pl]
                        if x >= 0 && y >= 0 && x < rtW && y < rtH then
                            let raw = Array.init 4 (fun c -> if not (isNull clearColor) then clearColor.[c] else chan colReg c i)
                            let mutable keep = true
                            if alphaTest && not isInt then
                                let a = if a0Reg >= 0 then f32 (a0Reg + i / 8) (i % 8) else fbits raw.[3]
                                if not (compare alphaFunc a alphaRef) then keep <- false
                            if keep then
                                let slice = rt.MinArray
                                let va = elementVa rt x y slice rtLod
                                let st0 = if ccsOn then d.Ccs.State va else RenderCcs.Uncompressed
                                if st0 = RenderCcs.Clear then materialize va
                                let cur = d.Tm.ReadElem(va, cpp)
                                Array.blit cur 0 ebuf 0 cpp
                                if isInt || (not blendOn && not logicOn) then
                                    for c in 0 .. 3 do
                                        outv.[c] <- if isInt then raw.[c] else ubits (if preClamp then clampF (fbits raw.[c]) else fbits raw.[c])
                                    if a2one && not isInt then outv.[3] <- ubits 1.0f
                                    if f.Srgb && not isInt then
                                        for c in 0 .. 2 do outv.[c] <- ubits (linearToSrgb (fbits outv.[c]))
                                    encode f outv writeMask ebuf 0
                                elif logicOn then
                                    // logic op on the encoded values
                                    for c in 0 .. 3 do outv.[c] <- raw.[c]
                                    let sb = Array.zeroCreate<byte> 16
                                    encode f outv 0xF sb 0
                                    let op = int (bits e1b 30 27)
                                    let nb = Array.zeroCreate<byte> 16
                                    for k in 0 .. (cpp + 3) / 4 - 1 do
                                        let s = BitConverter.ToUInt32(sb, 4 * k)
                                        let dd = BitConverter.ToUInt32(ebuf, 4 * k)
                                        BitConverter.TryWriteBytes(Span<byte>(nb, 4 * k, 4), logicOp op s dd) |> ignore
                                    decode f nb 0 outv
                                    encode f outv writeMask ebuf 0
                                else
                                    for c in 0 .. 3 do
                                        src.[c] <- (let v = fbits raw.[c] in if preClamp then clampF v else v)
                                        src1.[c] <- if col1Reg >= 0 then fbits (chan col1Reg c i) else 0.0f
                                    if a2one then src.[3] <- 1.0f
                                    decode f ebuf 0 dstv
                                    for c in 0 .. 3 do dstf.[c] <- fbits dstv.[c]
                                    if f.Srgb then
                                        for c in 0 .. 2 do dstf.[c] <- srgbToLinear dstf.[c]
                                    if not (f.Has 3) then dstf.[3] <- 1.0f
                                    let sf, df, fn = int (bits e0 30 26), int (bits e0 25 21), int (bits e0 20 18)
                                    let saf, daf, afn = (if indepAlpha then int (bits e0 17 13), int (bits e0 12 8), int (bits e0 7 5) else sf, df, fn)
                                    for c in 0 .. 3 do
                                        let s, dd, fnc = (if c = 3 then saf, daf, afn else sf, df, fn)
                                        let r = blendFunc fnc src.[c] (blendFactor s src src1 dstf cc c) dstf.[c] (blendFactor dd src src1 dstf cc c)
                                        let r = if postClamp then clampF r else r
                                        outv.[c] <- ubits r
                                    if f.Srgb then
                                        for c in 0 .. 2 do outv.[c] <- ubits (linearToSrgb (fbits outv.[c]))
                                    encode f outv writeMask ebuf 0
                                d.Tm.WriteElem(va, ebuf, cpp)
                                if ccsOn && st0 <> RenderCcs.Compressed then d.Ccs.SetState(va, RenderCcs.Compressed)
    null

/// Rasterize and shade.  `setup` = the 3 vertices whose attributes define
/// the interpolation planes (screen-space positions in X/Y/Z, 1/w in InvW,
/// provoking vertex first); `cover` = the convex coverage polygon (screen
/// space, any winding).
type private Raster =
    { D: Draw
      Db: DepthBuf
      BtVa: uint64
      Es: EuState
      Eu: EuMem
      Simd: int
      GrfStart: int
      Consts: byte[]
      /// Per attribute: 4 components x (source VUE dword or -1 / constant override), flat flag.
      Attrs: (uint32[] -> Vtx -> bool -> uint32[]) []
      NumAttrs: int
      Flat: uint32
      BaryModes: int
      SrcDepth: bool
      SrcW: bool
      PosOffset: bool
      SampleMask: bool
      VectorMask: bool
      EarlyZ: bool
      LateZ: bool
      /// Any of depth test, stencil test or depth bounds test enabled.
      DsActive: bool
      PsOn: bool
      Clip: int * int * int * int
      /// Viewport extents of the current primitive's viewport (SF_CLIP_VIEWPORT
      /// X/Y Min/Max ViewPort, inclusive, screen space): with guardband
      /// clipping the rasterizer discards pixels outside them.
      mutable VpClip: int * int * int * int
      /// Attributes replaced by the point sprite coordinate (3DSTATE_SBE dw2)
      /// while a point is rasterized; 0 otherwise.
      mutable Sprite: uint32
      Origin: int * int
      PixelOffset: float32
      Stats: bool
      mutable Instrs: int64 }

let private rasterize (r: Raster) (setup: Vtx[]) (cover: (float32 * float32)[]) (front: bool) =
    let d = r.D
    // snap to the 8-bit sub-pixel grid
    let sx (v: float32) = int64 (Math.Round(float v * 256.0))
    let pts = cover |> Array.map (fun (x, y) -> sx x, sx y)
    let n = pts.Length
    if not (n >= 3) then () else
    // orientation: make the polygon clockwise in y-down screen space (positive area)
    let mutable area2 = 0L
    for i in 0 .. n - 1 do
        let (x0, y0) = pts.[i]
        let (x1, y1) = pts.[(i + 1) % n]
        area2 <- area2 + (x0 * y1 - x1 * y0)
    if not (area2 <> 0L) then () else
    let pts = if area2 < 0L then Array.rev pts else pts
    // edges: inside when e(p) > 0, or = 0 on top / left edges
    let edges =
        Array.init n (fun i ->
            let (ax, ay) = pts.[i]
            let (bx, by) = pts.[(i + 1) % n]
            let dx, dy = bx - ax, by - ay
            let topLeft = (dy = 0L && dx > 0L) || dy < 0L
            (ax, ay, dx, dy, topLeft))
    let minX = pts |> Array.map fst |> Array.min
    let maxX = pts |> Array.map fst |> Array.max
    let minY = pts |> Array.map snd |> Array.min
    let maxY = pts |> Array.map snd |> Array.max
    let (cx0, cy0, cx1, cy1) =
        let (a0, b0, a1, b1) = r.Clip
        let (v0, w0, v1, w1) = r.VpClip
        max a0 v0, max b0 w0, min a1 v1, min b1 w1
    let off = int64 (r.PixelOffset * 256.0f)
    let px0 = max cx0 (int ((minX - off) >>> 8) - 1)
    let px1 = min cx1 (int ((maxX - off) >>> 8) + 1)
    let py0 = max cy0 (int ((minY - off) >>> 8) - 1)
    let py1 = min cy1 (int ((maxY - off) >>> 8) + 1)
    if not (px0 <= px1 && py0 <= py1) then () else
    let inside (x: int) (y: int) =
        let px = int64 x * 256L + off
        let py = int64 y * 256L + off
        let mutable ok = true
        for (ax, ay, dx, dy, tl) in edges do
            if ok then
                let e = dx * (py - ay) - dy * (px - ax)
                if e < 0L || (e = 0L && not tl) then ok <- false
        ok
    // interpolation planes from the setup triangle (screen space)
    let v0, v1, v2 = setup.[0], setup.[1], setup.[2]
    let det = float (v1.X - v0.X) * float (v2.Y - v0.Y) - float (v2.X - v0.X) * float (v1.Y - v0.Y)
    let bary (x: float32) (y: float32) =
        if det = 0.0 then 0.0, 0.0
        else
            let b1 = (float (x - v0.X) * float (v2.Y - v0.Y) - float (v2.X - v0.X) * float (y - v0.Y)) / det
            let b2 = (float (v1.X - v0.X) * float (y - v0.Y) - float (x - v0.X) * float (v1.Y - v0.Y)) / det
            b1, b2
    let persp (b1: float) (b2: float) =
        let b0 = 1.0 - b1 - b2
        let w0, w1, w2 = float v0.InvW, float v1.InvW, float v2.InvW
        let s = b0 * w0 + b1 * w1 + b2 * w2
        if s = 0.0 then b1, b2, 1.0 else b1 * w1 / s, b2 * w2 / s, 1.0 / s
    // attribute setup data: per attribute 2 GRFs (x,y | z,w), each comp (a1-a0, a2-a0, 0, a0)
    let setupData = Array.zeroCreate<byte> (r.NumAttrs * 64)
    for a in 0 .. r.NumAttrs - 1 do
        let flat = bit r.Flat a
        let attr (v: Vtx) =
            if (r.Sprite >>> a) &&& 1u <> 0u then [| ubits v.S; ubits v.T; 0u; ubits 1.0f |]
            else r.Attrs.[a] v.Vue v front
        let a0, a1, a2 = attr v0, attr v1, attr v2
        for c in 0 .. 3 do
            let o = a * 64 + c * 16
            let put k (v: float32) = BitConverter.TryWriteBytes(Span<byte>(setupData, o + 4 * k, 4), v) |> ignore
            if flat then
                BitConverter.TryWriteBytes(Span<byte>(setupData, o + 12, 4), a0.[c]) |> ignore
            else
                let f0, f1, f2 = fbits a0.[c], fbits a1.[c], fbits a2.[c]
                put 0 (f1 - f0); put 1 (f2 - f0); put 3 f0
    // collect covered pixels into 2x2 subspans
    let (ox, oy) = r.Origin
    let subspans = ResizeArray<struct (int * int * int)>()   // (x, y of the 2x2 top-left, mask 4 bits)
    let qx0 = px0 &&& ~~~1
    let qy0 = py0 &&& ~~~1
    let mutable qy = qy0
    while qy <= py1 do
        let mutable qx = qx0
        while qx <= px1 do
            let mutable m = 0
            for k in 0 .. 3 do
                let x = qx + (k &&& 1)
                let y = qy + (k >>> 1)
                if x >= px0 && x <= px1 && y >= py0 && y <= py1 && x >= cx0 && x <= cx1 && y >= cy0 && y <= cy1 && inside x y then
                    m <- m ||| (1 <<< k)
            if m <> 0 then subspans.Add(struct (qx, qy, m))
            qx <- qx + 2
        qy <- qy + 2
    if not (subspans.Count > 0) then () else
    let zAt (x: float32) (y: float32) =
        let b1, b2 = bary x y
        float32 ((1.0 - b1 - b2) * float v0.Z + b1 * float v1.Z + b2 * float v2.Z)
    // early depth / stencil
    let ss =
        if r.EarlyZ && r.DsActive then
            [| for struct (qx, qy, m) in subspans do
                let mutable m2 = 0
                for k in 0 .. 3 do
                    if (m >>> k) &&& 1 <> 0 then
                        let x = qx + (k &&& 1)
                        let y = qy + (k >>> 1)
                        let z = zAt (float32 x + r.PixelOffset) (float32 y + r.PixelOffset)
                        if depthStencil d r.Db x y 0 z front then
                            m2 <- m2 ||| (1 <<< k)
                            d.St.Pixels <- d.St.Pixels + 1L
                if m2 <> 0 then yield struct (qx, qy, m2) |]
        else
            if not r.LateZ || not r.DsActive then
                for struct (_, _, m) in subspans do
                    for k in 0 .. 3 do
                        if (m >>> k) &&& 1 <> 0 then d.St.Pixels <- d.St.Pixels + 1L
            subspans.ToArray()
    if r.PsOn && ss.Length > 0 then
        let perThread = r.Simd / 4
        let nThreads = (ss.Length + perThread - 1) / perThread
        let ths = Array.zeroCreate<PsThread> nThreads
        let inits =
            Array.init nThreads (fun t ->
                let g = Array.zeroCreate<byte> 4096
                let put (reg: int) (dw: int) (v: uint32) =
                    if reg < 128 then BitConverter.TryWriteBytes(Span<byte>(g, reg * 32 + 4 * dw, 4), v) |> ignore
                let putf (reg: int) (dw: int) (v: float32) = put reg dw (ubits v)
                let pxs = Array.create r.Simd -1
                let pys = Array.create r.Simd -1
                let zs = Array.zeroCreate<float32> r.Simd
                let mutable pmask = 0u
                let mutable vmask = 0u
                // r0
                put 0 3 (r.Es.SamplerStatePointer ||| uint32 r.Es.PerThreadScratchSpace)
                put 0 4 r.Es.BindingTablePointer
                put 0 5 (uint32 r.Es.ScratchSpaceBasePointer &&& 0xFFFFFC00u)
                let halves = max 1 (r.Simd / 16)
                for s in 0 .. perThread - 1 do
                    let si = t * perThread + s
                    if si < ss.Length then
                        let struct (qx, qy, m) = ss.[si]
                        let half = s / 4
                        let r1 = 1 + half
                        // subspan X/Y (window coordinates, incl. origin)
                        BitConverter.TryWriteBytes(Span<byte>(g, r1 * 32 + 8 + 4 * (s % 4), 2), uint16 (qx)) |> ignore
                        BitConverter.TryWriteBytes(Span<byte>(g, r1 * 32 + 10 + 4 * (s % 4), 2), uint16 (qy)) |> ignore
                        for k in 0 .. 3 do
                            let lane = 4 * s + k
                            pxs.[lane] <- qx + (k &&& 1)
                            pys.[lane] <- qy + (k >>> 1)
                            vmask <- vmask ||| (1u <<< lane)
                            if (m >>> k) &&& 1 <> 0 then pmask <- pmask ||| (1u <<< lane)
                for h in 0 .. halves - 1 do
                    let r1 = 1 + h
                    let pm = (pmask >>> (16 * h)) &&& 0xFFFFu
                    put r1 7 pm
                    // back-facing: bit 15 of r1.1
                    put r1 1 (if front then 0u else 0x8000u)
                // barycentrics etc. per 16-lane half
                let mutable reg = 1 + halves
                let pw = min 16 r.Simd
                for h in 0 .. halves - 1 do
                    for mode in 0 .. 5 do
                        if (r.BaryModes >>> mode) &&& 1 <> 0 then
                            for lane in 0 .. pw - 1 do
                                let gl = 16 * h + lane
                                let x = float32 (if pxs.[gl] >= 0 then pxs.[gl] else 0) + r.PixelOffset
                                let y = float32 (if pys.[gl] >= 0 then pys.[gl] else 0) + r.PixelOffset
                                let b1, b2 = bary x y
                                let b1, b2 = if mode < 3 then (let a, b, _ = persp b1 b2 in a, b) else b1, b2
                                let grp = lane / 8
                                putf (reg + grp * 2) (lane % 8) (float32 b1)
                                putf (reg + grp * 2 + 1) (lane % 8) (float32 b2)
                            reg <- reg + pw / 4
                    if r.SrcDepth then
                        for lane in 0 .. pw - 1 do
                            let gl = 16 * h + lane
                            let x = float32 (max 0 pxs.[gl]) + r.PixelOffset
                            let y = float32 (max 0 pys.[gl]) + r.PixelOffset
                            putf (reg + lane / 8) (lane % 8) (zAt x y)
                        reg <- reg + pw / 8
                    if r.SrcW then
                        for lane in 0 .. pw - 1 do
                            let gl = 16 * h + lane
                            let x = float32 (max 0 pxs.[gl]) + r.PixelOffset
                            let y = float32 (max 0 pys.[gl]) + r.PixelOffset
                            let b1, b2 = bary x y
                            let _, _, w = persp b1 b2
                            putf (reg + lane / 8) (lane % 8) (float32 w)
                        reg <- reg + pw / 8
                    if r.PosOffset then
                        // single sample at the pixel centre: offsets 8/16 in U4.4 bytes
                        for lane in 0 .. pw - 1 do
                            g.[reg * 32 + 2 * lane] <- 8uy
                            g.[reg * 32 + 2 * lane + 1] <- 8uy
                        reg <- reg + 1
                    if r.SampleMask then
                        for lane in 0 .. pw - 1 do
                            let gl = 16 * h + lane
                            put (reg + lane / 8) (lane % 8) (if bit pmask gl then 1u else 0u)
                        reg <- reg + pw / 8
                // constants + setup data
                let o = r.GrfStart * 32
                let cl = min r.Consts.Length (4096 - o)
                if cl > 0 then Array.blit r.Consts 0 g o cl
                let so = o + r.Consts.Length
                let sl = min setupData.Length (4096 - so)
                if sl > 0 then Array.blit setupData 0 g so sl
                for lane in 0 .. r.Simd - 1 do
                    if pxs.[lane] >= 0 then zs.[lane] <- zAt (float32 pxs.[lane] + r.PixelOffset) (float32 pys.[lane] + r.PixelOffset)
                ths.[t] <- { Px = pxs; Py = pys; Mask = pmask; Z = zs; Front = front; LateDone = false; LatePass = 0u }
                { Grf = g; ChannelMask = (if r.VectorMask then vmask else pmask) })
        let sctx : RenderSampler.SamplerCtx =
            { Mem = d.Mem; Space = d.Space; SurfaceStateBase = d.Cs.SurfaceStateBase; DynamicStateBase = d.Cs.DynamicStateBase
              BindlessSurfaceStateBase = d.Cs.BindlessSurfaceStateBase; BindlessSamplerStateBase = d.Cs.BindlessSamplerStateBase
              BindingTable = r.BtVa; SamplerStatePointer = r.Es.SamplerStatePointer; Note = (fun n -> gap d n ""); Ccs = d.Ccs }
        r.Es.SharedFunctions <-
            { new IEuSharedFunctions with
                member _.Send req =
                    match req.Sfid with
                    | Sfid.Sampler -> RenderSampler.send sctx req
                    | Sfid.RenderCache -> rtWrite d r.BtVa ths.[req.Thread] r.Db (r.LateZ && r.DsActive) req
                    | s -> raise (EuSharedUnsupported ($"PS send to SFID {s}")) }
        // sr0.2 = the pixels the thread was dispatched for (helpers excluded),
        // sr0.3 / execution = the vector mask of whole subspans (Gfx12).
        r.Es.PixelMasks <- ths |> Array.map (fun t -> t.Mask)
        match runThreadGroup r.Eu r.Es inits Compute.MAX_STEPS_PER_GROUP with
        | Completed k -> r.Instrs <- r.Instrs + k
        | Fault f -> d.Log($"PS EU fault: va 0x{f.Va:x} ip 0x{f.Ip:x}: {f.Message}")
        | EuResult.Unsupported(ip, m) ->
            let b = Array.zeroCreate<byte> 32
            let ok = d.Mem.Read(d.Space, ip, b, 0, 32)
            let hex = String.Join(" ", b |> Array.chunkBySize 4 |> Array.map (fun w -> $"{BitConverter.ToUInt32(w, 0):x8}"))
            unsupported ($"PS EU 0x{ip:x}: {m} (ksp 0x{r.Es.KernelStartOffset:x} ibase 0x{r.Es.InstructionBase:x} read={ok} [{hex}])")
        | StepLimit _ -> raise (RenderHang "PS thread never ends")
        d.St.PsThreads <- d.St.PsThreads + int64 nThreads

// -------------------------------------------------------- stream output --

/// Stream output (transform feedback) of one instance's primitives, stream 0
/// (no GS, so only stream 0 carries vertices): each primitive whose vertices
/// fit in every SO buffer stream 0 writes to is written vertex by vertex,
/// following 3DSTATE_SO_DECL_LIST; a primitive that does not fit is dropped
/// (it still counts in SO_PRIM_STORAGE_NEEDED).  Returns (written, needed).
let private streamOut (d: Draw) (prims: int[] seq) (vues: ResizeArray<uint32[]>) : int64 * int64 =
    let so2 = pkt d "3DSTATE_STREAMOUT" 2
    let so3 = pkt d "3DSTATE_STREAMOUT" 3
    let so4 = pkt d "3DSTATE_STREAMOUT" 4
    let decl = d.St.Pkt "3DSTATE_SO_DECL_LIST"
    if isNull decl || decl.Length < 3 then 0L, 0L else
    let nEnt = int (bits decl.[2] 7 0)
    let bufSel = bits decl.[1] 3 0
    let readOff = if bit so2 5 then 2 else 0
    let pitch b = int (match b with 0 -> bits so3 11 0 | 1 -> bits so3 27 16 | 2 -> bits so4 11 0 | _ -> bits so4 27 16)
    let buf b =
        let p = d.St.Pkt ($"3DSTATE_SO_BUFFER_INDEX_{b}")
        if isNull p || p.Length < 8 || not (bit p.[1] 31) then None
        else Some (addr64 (p.[2] &&& ~~~3u) p.[3], uint64 ((p.[4] &&& 0x3FFFFFFFu) + 1u) * 4UL)
    let bufs = Array.init 4 (fun b -> if (bufSel >>> b) &&& 1u <> 0u then buf b else None)
    let decls = [| for i in 0 .. nEnt - 1 do if 3 + 2 * i < decl.Length then yield decl.[3 + 2 * i] &&& 0xFFFFu |]
    let mutable written, needed = 0L, 0L
    for prim in prims do
        needed <- needed + 1L
        let nv = uint64 prim.Length
        let fits =
            bufs |> Array.mapi (fun b o -> b, o) |> Array.forall (fun (b, o) ->
                match o with
                | None -> true
                | Some (_, size) -> uint64 d.St.SoOffset.[b] + nv * uint64 (pitch b) <= size)
        if fits then
            written <- written + 1L
            for v in prim do
                let vue = vues.[v]
                let cursor = Array.init 4 (fun b -> uint64 d.St.SoOffset.[b])
                for e in decls do
                    let slot = int (bits e 13 12)
                    let mask = bits e 3 0
                    let reg = int (bits e 9 4)
                    if bit e 11 then
                        cursor.[slot] <- cursor.[slot] + 4UL * uint64 (System.Numerics.BitOperations.PopCount mask)
                    else
                        for c in 0 .. 3 do
                            if (mask >>> c) &&& 1u <> 0u then
                                match bufs.[slot] with
                                | Some (bva, _) ->
                                    let i = (readOff + reg) * 4 + c
                                    let v = if i < vue.Length then vue.[i] else 0u
                                    d.Mem.Write(d.Space, bva + cursor.[slot], BitConverter.GetBytes v, 0, 4) |> ignore
                                | None -> ()
                                cursor.[slot] <- cursor.[slot] + 4UL
                for b in 0 .. 3 do
                    if bufs.[b].IsSome then d.St.SoOffset.[b] <- d.St.SoOffset.[b] + uint32 (pitch b)
    written, needed

/// After a draw with stream output: write the SO offsets back where the
/// buffer state asks for it (Stream Offset Write Enable).
let private soWriteOffsets (d: Draw) =
    for b in 0 .. 3 do
        let p = d.St.Pkt ($"3DSTATE_SO_BUFFER_INDEX_{b}")
        if not (isNull p) && p.Length >= 8 && bit p.[1] 31 && bit p.[1] 21 && bit p.[1] 20 then
            d.Mem.Write(d.Space, addr64 (p.[5] &&& ~~~3u) p.[6], BitConverter.GetBytes d.St.SoOffset.[b], 0, 4) |> ignore

// ------------------------------------------------------------- the draw ----

let private psSetup (d: Draw) : Raster option =
    let ps = d.St.Pkt "3DSTATE_PS"
    let extra = d.St.Pkt "3DSTATE_PS_EXTRA"
    let wm = d.St.Pkt "3DSTATE_WM"
    let e1 = if isNull extra then 0u else extra.[1]
    let w1 = if isNull wm then 0u else wm.[1]
    let psValid = bit e1 31 && not (isNull ps)
    let p6 = if isNull ps then 0u else ps.[6]
    let en8, en16, en32 = bit p6 0, bit p6 1, bit p6 2
    // Mesa brw_fs_simd_width_for_ksp: KSP0 = 8 if enabled else 16 else 32,
    // KSP1 = 32 if 32 and another, KSP2 = 16 if 16 and another.
    let simd, ksp =
        if en16 then 16, (if en8 || en32 then 2 else 0)
        elif en8 then 8, 0
        elif en32 then 32, 0
        else 16, 0
    let kspAddr =
        if isNull ps then 0UL
        else match ksp with
             | 0 -> addr64 (ps.[1] &&& ~~~0x3Fu) ps.[2]
             | 1 -> addr64 (ps.[8] &&& ~~~0x3Fu) ps.[9]
             | _ -> addr64 (ps.[10] &&& ~~~0x3Fu) ps.[11]
    let grfStart =
        if isNull ps then 0
        else match ksp with
             | 0 -> int (bits ps.[7] 22 16)
             | 1 -> int (bits ps.[7] 14 8)
             | _ -> int (bits ps.[7] 6 0)
    let btPtr = btOffset d (pkt d "3DSTATE_BINDING_TABLE_POINTERS_PS" 1)
    let sampPtr = pkt d "3DSTATE_SAMPLER_STATE_POINTERS_PS" 1 &&& ~~~0x1Fu
    let es = EuState()
    es.GeneralStateBase <- d.Cs.GeneralStateBase
    es.SurfaceStateBase <- d.Cs.SurfaceStateBase
    es.DynamicStateBase <- d.Cs.DynamicStateBase
    es.InstructionBase <- d.Cs.InstructionBase
    es.BindlessSurfaceStateBase <- d.Cs.BindlessSurfaceStateBase
    es.BindlessSamplerStateBase <- d.Cs.BindlessSamplerStateBase
    es.BindingTablePoolBase <- d.Cs.BindingTablePoolBase
    es.BindingTablePoolEnabled <- d.Cs.BindingTablePoolEnabled
    es.KernelStartOffset <- kspAddr
    es.BindingTablePointer <- btPtr
    es.SamplerStatePointer <- sampPtr
    if not (isNull ps) then
        es.ScratchSpaceBasePointer <- addr64 (ps.[4] &&& ~~~0x3FFu) ps.[5]
        es.PerThreadScratchSpace <- int (bits ps.[4] 3 0)
    es.SimdWidth <- simd
    // SBE: attribute sources
    let sbe = d.St.Pkt "3DSTATE_SBE"
    let s1 = if isNull sbe then 0u else sbe.[1]
    let numAttrs = int (bits s1 27 22)
    let readOff = int (bits s1 10 5)
    let swizEn = bit s1 21
    let flat = if isNull sbe then 0u else sbe.[3]
    let swiz = d.St.Pkt "3DSTATE_SBE_SWIZ"
    let attrFn (a: int) : uint32[] -> Vtx -> bool -> uint32[] =
        let baseSlot = readOff * 2
        let det =
            if swizEn && a < 16 && not (isNull swiz) then
                let dw = swiz.[1 + a / 2]
                if a % 2 = 0 then dw &&& 0xFFFFu else dw >>> 16
            else uint32 a
        let srcAttr = int (det &&& 0x1Fu)
        let sel = if swizEn && a < 16 then int (bits det 7 6) else 0
        let constSrc = int (bits det 10 9)
        let ovr = if swizEn && a < 16 then int (bits det 15 12) else 0
        fun (vue: uint32[]) (_v: Vtx) (front: bool) ->
            let slot =
                baseSlot + srcAttr + (if (sel = 1 || sel = 3) && not front then 1 else 0)
            let res = Array.init 4 (fun c -> let i = slot * 4 + c in if i < vue.Length then vue.[i] else 0u)
            if sel >= 2 then res.[3] <- (let i = slot * 4 + 3 in if i < vue.Length then vue.[i] else 0u)
            if ovr <> 0 then
                let k =
                    match constSrc with
                    | 0 -> [| 0u; 0u; 0u; 0u |]
                    | 1 -> [| 0u; 0u; 0u; ubits 1.0f |]
                    | 2 -> [| ubits 1.0f; ubits 1.0f; ubits 1.0f; ubits 1.0f |]
                    | _ -> [| 0u; 0u; 0u; 0u |]
                for c in 0 .. 3 do
                    if (ovr >>> c) &&& 1 <> 0 then res.[c] <- k.[c]
            res
    // clip rectangle: drawing rectangle, scissor
    let dr = d.St.Pkt "3DSTATE_DRAWING_RECTANGLE"
    let mutable cx0, cy0, cx1, cy1 =
        if isNull dr then 0, 0, 16383, 16383
        else int (bits dr.[1] 15 0), int (bits dr.[1] 31 16), int (bits dr.[2] 15 0), int (bits dr.[2] 31 16)
    let ox, oy = if isNull dr then 0, 0 else int (int16 (uint16 (bits dr.[3] 15 0))), int (int16 (uint16 (bits dr.[3] 31 16)))
    let raster = pkt d "3DSTATE_RASTER" 1
    if bit raster 1 then
        let sp = pkt d "3DSTATE_SCISSOR_STATE_POINTERS" 1 &&& ~~~0x1Fu
        let va = d.Cs.DynamicStateBase + uint64 sp
        let a = d.Mem.Read32(d.Space, va)
        let b = d.Mem.Read32(d.Space, va + 4UL)
        cx0 <- max cx0 (int (a &&& 0xFFFFu)); cy0 <- max cy0 (int (a >>> 16))
        cx1 <- min cx1 (int (b &&& 0xFFFFu)); cy1 <- min cy1 (int (b >>> 16))
    let ms = pkt d "3DSTATE_MULTISAMPLE" 1
    if bits ms 3 1 <> 0u then unsupported "multisampled rendering"
    let pixOff = if bit ms 4 then 0.0f else 0.5f
    let ccDepthKill = bits e1 27 26 <> 0u || bit e1 28 || bit e1 29 || bit e1 5
    let bsp = pkt d "3DSTATE_BLEND_STATE_POINTERS" 1 &&& ~~~0x3Fu
    let bs0 = d.Mem.Read32(d.Space, d.Cs.DynamicStateBase + uint64 bsp)
    let alphaTestOrA2c = bit bs0 27 || bit bs0 31
    let edsc = int (bits w1 22 21)
    let early = edsc = 2 || (edsc = 0 && not ccDepthKill && not alphaTestOrA2c)
    let db = depthSurf d
    let wds1 = pkt d "3DSTATE_WM_DEPTH_STENCIL" 1
    let dbp = d.St.Pkt "3DSTATE_DEPTH_BOUNDS"
    // depth writes happen with the depth test disabled too (the test then
    // passes): blorp's slow depth clear relies on it (test off, write on)
    let dsActive =
        ((bit wds1 1 || (bit wds1 0 && db.Write)) && db.Surf.IsSome) || (bit wds1 3 && db.Stencil.IsSome)
        || (not (isNull dbp) && dbp.Length >= 2 && bit dbp.[1] 0 && db.Surf.IsSome)
    if (db.Surf.IsSome && db.Surf.Value.Trm <> 0) then unsupported "Yf/Ys tiled depth buffer"
    let psOn = psValid && (bit (pkt d "3DSTATE_PS_BLEND" 1) 30 || bit e1 31)
    Some
        { D = d; Db = db; BtVa = bindingTableVa d btPtr; Es = es; Eu = EuMem(d.Mem, d.Space); Simd = simd
          GrfStart = grfStart; Consts = pushConstants d 4 "3DSTATE_CONSTANT_PS"
          Attrs = Array.init (max numAttrs 1) attrFn; NumAttrs = numAttrs; Flat = flat
          BaryModes = int (bits w1 16 11); SrcDepth = bit e1 24; SrcW = bit e1 23
          PosOffset = bits p6 4 3 <> 0u; SampleMask = bits e1 1 0 <> 0u
          VectorMask = not (isNull ps) && bit ps.[3] 30
          EarlyZ = early; LateZ = not early; DsActive = dsActive; PsOn = psOn
          Clip = (cx0, cy0, cx1, cy1); VpClip = (Int32.MinValue, Int32.MinValue, Int32.MaxValue, Int32.MaxValue); Sprite = 0u; Origin = (ox, oy); PixelOffset = pixOff
          Stats = bit w1 31; Instrs = 0L }

/// Statistics register (64-bit) increment.
let private statAdd (g: Gpu) (reg: int) (n: int64) =
    if n <> 0L then
        let v = ((uint64 (g.U32(reg + 4)) <<< 32) ||| uint64 (g.U32 reg)) + uint64 n
        g.Put(reg, uint32 v)
        g.Put(reg + 4, uint32 (v >>> 32))

let private draw (d: Draw) (c: uint32[]) (len: int) (readReg: int -> uint32) : int64 =
    let dw i = if i < len then c.[i] else 0u
    let indirect = bit c.[0] 10
    let topo0 = int (bits (dw 1) 5 0)
    let topo = if topo0 = 0 then int (bits (pkt d "3DSTATE_VF_TOPOLOGY" 1) 5 0) else topo0
    let random = bit (dw 1) 8
    let vcount, start, icount, sinst, baseV =
        if indirect then readReg 0x2438, readReg 0x2434, readReg 0x243C, readReg 0x2440, int (readReg 0x2444)
        else dw 2, dw 3, dw 4, dw 5, int (dw 6)
    let xp = if bit c.[0] 11 then [| dw 7; dw 8; dw 9 |] else [| (if random then uint32 baseV else start); sinst; 0u |]
    // unmodelled stages
    let gs = d.St.Pkt "3DSTATE_GS"
    if not (isNull gs) && gs.Length > 7 && bit gs.[7] 0 then unsupported "geometry shader"
    let hs = d.St.Pkt "3DSTATE_HS"
    if not (isNull hs) && hs.Length > 2 && bit hs.[2] 31 then unsupported "hull shader / tessellation"
    let te = pkt d "3DSTATE_TE" 1
    if bit te 0 then unsupported "tessellation"
    let so = pkt d "3DSTATE_STREAMOUT" 1
    let soOn = bit so 31
    if soOn && bits so 28 27 <> 0u then gap d "so_render_stream" ($"{bits so 28 27}")
    if soOn && not (bit so 26) && (topo = Topo.TriStrip || topo = Topo.TriStripReverse) then gap d "so_reorder_leading" ""
    let mutable soWritten, soNeeded = 0L, 0L
    let renderingDisabled = bit so 30
    // URB entry size (vec4 slots): max of the VS output and the element count
    let vsP = d.St.Pkt "3DSTATE_VS"
    let urbVs = pkt d "3DSTATE_URB_VS" 1
    // entry size in 64-byte units minus one (Gfx12: 3DSTATE_URB_ALLOC_VS; older: URB_VS)
    let urbAlloc = pkt d "3DSTATE_URB_ALLOC_VS" 1
    let urbSlots = max ((int (bits urbVs 24 16) + 1) * 4) ((int (bits urbAlloc 9 0) + 1) * 4)
    let vueSlots = max 4 (max urbSlots (d.St.Ve.Length / 2 + 2))
    let vueDw = vueSlots * 4
    // index fetch
    let ib = d.St.Pkt "3DSTATE_INDEX_BUFFER"
    let vf0 = pkt d "3DSTATE_VF" 0
    let vfCut = pkt d "3DSTATE_VF" 1
    let idxFmt = if isNull ib then 0 else int (bits ib.[1] 9 8)
    let idxSize = match idxFmt with 0 -> 1 | 1 -> 2 | _ -> 4
    let fetchIndex (i: uint32) : uint32 option =
        // None = cut (primitive restart)
        if not random then Some (start + i)
        else
            if isNull ib then Some 0u
            else
                let ibAddr = addr64 ib.[2] ib.[3]
                let size = ib.[4]
                let off = uint64 (start + i) * uint64 idxSize
                let raw =
                    if off + uint64 idxSize > uint64 size then 0u
                    else
                        let v = d.Mem.Read32(d.Space, ibAddr + off)
                        match idxSize with 1 -> v &&& 0xFFu | 2 -> v &&& 0xFFFFu | _ -> v
                let cutVal = if bit vf0 8 then vfCut else 0xFFFFFFFFu
                let isCut =
                    bit vf0 8 && raw = (cutVal &&& (match idxSize with 1 -> 0xFFu | 2 -> 0xFFFFu | _ -> 0xFFFFFFFFu))
                if isCut then None else Some (uint32 (int raw + baseV))
    let clip = d.St.Pkt "3DSTATE_CLIP"
    let c1 = if isNull clip then 0u else clip.[1]
    let c2 = if isNull clip then 0u else clip.[2]
    let c3 = if isNull clip || clip.Length < 4 then 0u else clip.[3]
    let clipEnable = bit c2 31
    let clipMode = int (bits c2 15 13)
    let perspDivide = not (bit c2 9)
    let apiD3D = bit c2 30
    let sf = d.St.Pkt "3DSTATE_SF"
    let sf1 = if isNull sf then 0u else sf.[1]
    let sf3 = if isNull sf || sf.Length < 4 then 0u else sf.[3]
    let vpEnable = bit sf1 1
    let raster1 = pkt d "3DSTATE_RASTER" 1
    let cullMode = int (bits raster1 17 16)
    let frontCcw = bit raster1 21
    let zNearClip = bit raster1 0
    let zFarClip = bit raster1 26
    let maxVp = int (bits c3 3 0)
    let triPv = int (bits sf3 30 29)
    let linePv = int (bits sf3 28 27)
    let fanPv = int (bits sf3 26 25)
    let r = psSetup d
    // state the model does not implement (counted per draw; see RENDER_GAPS.md)
    let sm = d.St.Pkt "3DSTATE_SAMPLE_MASK"
    if not (isNull sm) && sm.Length > 1 && sm.[1] &&& 1u = 0u then gap d "sample_mask" ($"0x{sm.[1]:x}")
    let vcp = d.St.Pkt "3DSTATE_VF_COMPONENT_PACKING"
    if not (isNull vcp) && vcp |> Array.skip 1 |> Array.exists (fun v -> v <> 0u) then gap d "vf_component_packing" ""
    let wm1 = pkt d "3DSTATE_WM" 1
    if bit wm1 4 then gap d "polygon_stipple" ""
    if bit wm1 3 then gap d "line_stipple" ""
    if bits (pkt d "3DSTATE_PRIMITIVE_REPLICATION" 1) 3 0 <> 0u then gap d "primitive_replication" ""
    let mutable totalInstrs = 0L
    let mutable prims = 0L
    let mutable verts = 0L
    let mutable vsInv = 0L
    for inst in 0u .. (if icount = 0u then 0u else icount - 1u) do
        if icount > 0u then
            // vertex fetch (with cuts) and VS
            let entries = ResizeArray<uint32[]>()
            let order = ResizeArray<int>()   // per index position: entry index or -1 for cut
            for i in 0u .. (if vcount = 0u then 0u else vcount - 1u) do
                if vcount > 0u then
                    match fetchIndex i with
                    | None -> order.Add -1
                    | Some idx ->
                        let vid = if random then idx else start + i
                        entries.Add(fetchVertex d vueDw idx inst sinst vid xp)
                        order.Add(entries.Count - 1)
            verts <- verts + int64 vcount
            let vsOn = not (isNull vsP) && bit vsP.[7] 0
            if vsOn then
                totalInstrs <- totalInstrs + runVs d entries
                vsInv <- vsInv + int64 entries.Count
            // primitive assembly
            let segs = ResizeArray<int[]>()
            let cur = ResizeArray<int>()
            for o in order do
                if o < 0 then
                    if cur.Count > 0 then segs.Add(cur.ToArray()); cur.Clear()
                else cur.Add o
            if cur.Count > 0 then segs.Add(cur.ToArray())
            // triangles: (a, b, c, provoking position 0..2) in API order
            let tris = ResizeArray<struct (int * int * int * int)>()
            let lines = ResizeArray<struct (int * int)>()
            let points = ResizeArray<int>()
            let rects = ResizeArray<struct (int * int * int)>()
            for s in segs do
                let n = s.Length
                match topo with
                | Topo.TriList ->
                    for k in 0 .. n / 3 - 1 do tris.Add(struct (s.[3 * k], s.[3 * k + 1], s.[3 * k + 2], triPv))
                | Topo.TriStrip | Topo.TriStripReverse ->
                    for k in 0 .. n - 3 do
                        let odd = (k % 2 = 1) <> (topo = Topo.TriStripReverse)
                        if odd then tris.Add(struct (s.[k + 1], s.[k], s.[k + 2], (match triPv with 0 -> 1 | 1 -> 0 | p -> p)))
                        else tris.Add(struct (s.[k], s.[k + 1], s.[k + 2], triPv))
                | Topo.TriFan | Topo.TriFanNoStipple | Topo.Polygon ->
                    for k in 1 .. n - 2 do tris.Add(struct (s.[0], s.[k], s.[k + 1], (if topo = Topo.Polygon then 0 else fanPv)))
                | Topo.QuadList ->
                    for k in 0 .. n / 4 - 1 do
                        let a, b, cc, dd = s.[4 * k], s.[4 * k + 1], s.[4 * k + 2], s.[4 * k + 3]
                        tris.Add(struct (a, b, dd, 2)); tris.Add(struct (b, cc, dd, 2))
                | Topo.QuadStrip ->
                    for k in 0 .. n / 2 - 2 do
                        let a, b, cc, dd = s.[2 * k], s.[2 * k + 1], s.[2 * k + 3], s.[2 * k + 2]
                        tris.Add(struct (a, b, dd, 2)); tris.Add(struct (b, cc, dd, 2))
                | Topo.RectList ->
                    for k in 0 .. n / 3 - 1 do rects.Add(struct (s.[3 * k], s.[3 * k + 1], s.[3 * k + 2]))
                | Topo.LineList ->
                    for k in 0 .. n / 2 - 1 do lines.Add(struct (s.[2 * k], s.[2 * k + 1]))
                | Topo.LineStrip | Topo.LineStripBf | Topo.LineStripCont | Topo.LineStripContBf ->
                    for k in 0 .. n - 2 do lines.Add(struct (s.[k], s.[k + 1]))
                | Topo.LineLoop ->
                    for k in 0 .. n - 2 do lines.Add(struct (s.[k], s.[k + 1]))
                    if n > 1 then lines.Add(struct (s.[n - 1], s.[0]))
                | Topo.PointList | Topo.PointListBf ->
                    for k in 0 .. n - 1 do points.Add s.[k]
                | t -> unsupported ($"3DPRIMITIVE topology 0x{t:x}")
            prims <- prims + int64 (tris.Count + lines.Count + points.Count + rects.Count)
            if soOn then
                let ps =
                    seq { for struct (a, b, cc, _) in tris do yield [| a; b; cc |]
                          for struct (a, b) in lines do yield [| a; b |]
                          for p in points do yield [| p |] }
                let w, n = streamOut d ps entries
                soWritten <- soWritten + w
                soNeeded <- soNeeded + n
            if not renderingDisabled && r.IsSome then
                let rr = r.Value
                let vtx = entries |> Seq.map vtxOf |> Seq.toArray
                let vpIdx (v: Vtx) = if maxVp > 0 then min maxVp (int v.Vue.[2]) else 0
                let toScreen (v: Vtx) = vpTransform d v (vpIdx v) perspDivide vpEnable; v
                let isFront (a: Vtx) (b: Vtx) (cc: Vtx) =
                    let det = (b.X - a.X) * (cc.Y - a.Y) - (cc.X - a.X) * (b.Y - a.Y)
                    // det > 0: clockwise in y-down screen space
                    if frontCcw then det < 0.0f else det > 0.0f
                let culled (front: bool) =
                    match cullMode with
                    | 0 -> true
                    | 2 -> front
                    | 3 -> not front
                    | _ -> false
                let ox, oy = rr.Origin
                // viewport extents test (SF_CLIP_VIEWPORT dw12-15), for the
                // provoking vertex's viewport; only with the viewport transform
                // (blorp's RECTLISTs run with it disabled)
                let setVp (pvVue: uint32[]) =
                    rr.VpClip <-
                        if not vpEnable then (Int32.MinValue, Int32.MinValue, Int32.MaxValue, Int32.MaxValue)
                        else
                            let i = if maxVp > 0 then min maxVp (int pvVue.[2]) else 0
                            let va = d.Cs.DynamicStateBase + uint64 (pkt d "3DSTATE_VIEWPORT_STATE_POINTERS_SF_CLIP" 1 &&& ~~~0x3Fu) + 64UL * uint64 i
                            let m k = fbits (d.Mem.Read32(d.Space, va + 4UL * uint64 k))
                            let fl (f: float32) = int (Math.Floor(float f))
                            fl (m 12) + ox, fl (m 14) + oy, fl (m 13) + ox, fl (m 15) + oy
                let shade (sv: Vtx[]) (front: bool) =
                    let cover = sv |> Array.map (fun v -> v.X + float32 ox, v.Y + float32 oy)
                    let setup = sv |> Array.map (fun v -> { v with X = v.X + float32 ox; Y = v.Y + float32 oy })
                    rasterize rr setup cover front
                // rectangles: v0 lower right, v1 lower left, v2 upper left; v3 = v0 + v2 - v1
                for struct (a, b, cc) in rects do
                    setVp vtx.[a].Vue
                    let va, vb, vc = toScreen (vtxOf vtx.[a].Vue), toScreen (vtxOf vtx.[b].Vue), toScreen (vtxOf vtx.[cc].Vue)
                    let setup = [| va; vb; vc |] |> Array.map (fun v -> { v with X = v.X + float32 ox; Y = v.Y + float32 oy })
                    let x3, y3 = va.X + vc.X - vb.X, va.Y + vc.Y - vb.Y
                    let cover = [| va.X, va.Y; vb.X, vb.Y; vc.X, vc.Y; x3, y3 |] |> Array.map (fun (x, y) -> x + float32 ox, y + float32 oy)
                    rasterize rr setup cover true
                // clip planes (guardband x/y, near/far z, w > 0) in clip space
                let clipPlanes () =
                    let gb = d.Cs.DynamicStateBase + uint64 (pkt d "3DSTATE_VIEWPORT_STATE_POINTERS_SF_CLIP" 1 &&& ~~~0x3Fu)
                    let gm i = fbits (d.Mem.Read32(d.Space, gb + 4UL * uint64 i))
                    let gxmin, gxmax, gymin, gymax = gm 8, gm 9, gm 10, gm 11
                    let gxmin, gxmax = (if gxmin = 0.0f && gxmax = 0.0f then -1.0f, 1.0f else gxmin, gxmax)
                    let gymin, gymax = (if gymin = 0.0f && gymax = 0.0f then -1.0f, 1.0f else gymin, gymax)
                    [ yield (1.0f, 0.0f, 0.0f, -gxmin)
                      yield (-1.0f, 0.0f, 0.0f, gxmax)
                      yield (0.0f, 1.0f, 0.0f, -gymin)
                      yield (0.0f, -1.0f, 0.0f, gymax)
                      if zNearClip then yield (if apiD3D then (0.0f, 0.0f, 1.0f, 0.0f) else (0.0f, 0.0f, 1.0f, 1.0f))
                      if zFarClip then yield (0.0f, 0.0f, -1.0f, 1.0f)
                      yield (0.0f, 0.0f, 0.0f, 1.0f) ]
                for struct (a, b, cc, pv) in tris do
                    let tri = [| vtx.[a]; vtx.[b]; vtx.[cc] |]
                    let polys =
                        if clipEnable && clipMode = 3 then []
                        elif clipEnable && clipMode <> 4 then
                            let planes = clipPlanes ()
                            // trivially accept when inside everything
                            let inside (v: uint32[]) =
                                planes |> List.forall (fun (pa, pb, pc, pe) -> pa * fbits v.[4] + pb * fbits v.[5] + pc * fbits v.[6] + pe * fbits v.[7] >= 0.0f)
                            if tri |> Array.forall (fun v -> inside v.Vue) then [ tri |> Array.map (fun v -> v.Vue) |> List.ofArray ]
                            else
                                let p = clipPoly (tri |> Array.map (fun v -> v.Vue) |> List.ofArray) planes
                                if p.Length >= 3 then [ p ] else []
                        else [ tri |> Array.map (fun v -> v.Vue) |> List.ofArray ]
                    // provoking vertex's VUE is used for flat attributes on every clipped piece
                    let pvVue = tri.[pv].Vue
                    setVp pvVue
                    for poly in polys do
                        let sv = poly |> List.map (fun vue -> toScreen (vtxOf vue)) |> List.toArray
                        if sv.Length >= 3 then
                            let front = isFront sv.[0] sv.[1] sv.[2]
                            if not (culled front) then
                                // setup triangle: rotate so the provoking vertex comes first
                                if sv.Length = 3 && polys.Length = 1 && Object.ReferenceEquals(poly, poly) then
                                    let rot = [| sv.[pv]; sv.[(pv + 1) % 3]; sv.[(pv + 2) % 3] |]
                                    shade rot front
                                else
                                    // clipped polygon: fan of triangles, flat attributes from the provoking vertex
                                    for k in 1 .. sv.Length - 2 do
                                        let t = [| sv.[0]; sv.[k]; sv.[k + 1] |]
                                        let flatV = toScreen (vtxOf pvVue)
                                        let t0 = { t.[0] with Vue = Array.init t.[0].Vue.Length (fun i -> if bit rr.Flat ((i / 4) - (int (bits (pkt d "3DSTATE_SBE" 1) 10 5)) * 2) then pvVue.[i] else t.[0].Vue.[i]) }
                                        ignore flatV
                                        shade [| t0; t.[1]; t.[2] |] front
                // non-antialiased lines: GL-style parallelograms, the line
                // widened by its width along the minor axis
                // (3DSTATE_SF Line Width u11.7, 0 = thinnest line); attributes
                // vary along the line only, flat ones come from the provoking vertex
                if lines.Count > 0 || points.Count > 0 then
                    if bit raster1 2 then gap d "antialiased_lines" ""
                    if bit sf3 13 then gap d "smooth_points" ""
                let lineW = max 1.0f (float32 (bits sf1 29 12) / 128.0f)
                let clipOn = clipEnable && clipMode <> 4 && clipMode <> 3
                for struct (a, b) in lines do
                    let seg =
                        if clipEnable && clipMode = 3 then None
                        elif clipOn then clipSeg vtx.[a].Vue vtx.[b].Vue (clipPlanes ())
                        else Some (vtx.[a].Vue, vtx.[b].Vue)
                    match seg with
                    | None -> ()
                    | Some (ua, ub) ->
                        let pvFirst = linePv = 0
                        setVp (if pvFirst then vtx.[a].Vue else vtx.[b].Vue)
                        let va, vb = toScreen (vtxOf ua), toScreen (vtxOf ub)
                        let dx, dy = vb.X - va.X, vb.Y - va.Y
                        let hx, hy = if abs dx >= abs dy then 0.0f, lineW / 2.0f else lineW / 2.0f, 0.0f
                        let mv (v: Vtx) (sx: float32) = { v with X = v.X + sx * hx + float32 ox; Y = v.Y + sx * hy + float32 oy }
                        let a0, a1, b0, b1 = mv va -1.0f, mv va 1.0f, mv vb -1.0f, mv vb 1.0f
                        let setup = if pvFirst then [| a0; b0; a1 |] else [| b0; a0; b1 |]
                        rasterize rr setup [| a0.X, a0.Y; b0.X, b0.Y; b1.X, b1.Y; a1.X, a1.Y |] true
                // points: squares of the point width (3DSTATE_SF dw3: state or
                // the VUE header's point width), sprite coordinates per SBE
                let sbeP = d.St.Pkt "3DSTATE_SBE"
                let spriteMask = if isNull sbeP || sbeP.Length < 3 then 0u else sbeP.[2]
                let spriteLowerLeft = not (isNull sbeP) && bit sbeP.[1] 20
                for p in points do
                    let vue = vtx.[p].Vue
                    let w = fbits vue.[7]
                    let inside =
                        if not clipOn then true
                        else clipPlanes () |> List.forall (fun (pa, pb, pc, pe) ->
                                pa * fbits vue.[4] + pb * fbits vue.[5] + pc * fbits vue.[6] + pe * w >= 0.0f)
                    if inside && not (clipEnable && clipMode = 3) then
                        setVp vue
                        let v = toScreen (vtxOf vue)
                        // the SF clamps the width to the U8.3 range [0.125, 255.875]
                        let size = if bit sf3 11 then float32 (bits sf3 10 0) / 8.0f else fbits vue.[3]
                        let size = if Single.IsNaN size then 0.125f else max 0.125f (min 255.875f size)
                        let h = size / 2.0f
                        let corner (sx: float32) (sy: float32) =
                            let c = { v with X = v.X + sx * h + float32 ox; Y = v.Y + sy * h + float32 oy }
                            c.S <- (sx + 1.0f) / 2.0f
                            c.T <- if spriteLowerLeft then (1.0f - sy) / 2.0f else (sy + 1.0f) / 2.0f
                            c
                        let c0, c1, c2, c3 = corner -1.0f -1.0f, corner 1.0f -1.0f, corner 1.0f 1.0f, corner -1.0f 1.0f
                        rr.Sprite <- spriteMask
                        rasterize rr [| c0; c1; c3 |] [| c0.X, c0.Y; c1.X, c1.Y; c2.X, c2.Y; c3.X, c3.Y |] true
                        rr.Sprite <- 0u
                totalInstrs <- totalInstrs + rr.Instrs
                rr.Instrs <- 0L
    for kv in d.St.DrawGaps do
        let n = match d.St.GapDraws.TryGetValue kv.Key with | true, v -> v | _ -> 0L
        if n = 0L then
            d.Log ($"render gap {kv.Key} first used by draw {d.St.Draws} {kv.Value}")
            // a state the model does not implement must not pass by luck
            let key = kv.Key |> Seq.fold (fun h ch -> (h ^^^ int ch) * 16777619) (int 0x811C9DC5u)
            Lint.report d.G "gt_unimplemented_state" (key &&& 0x7FFFFFFF)
                ($"3D: {kv.Key} {kv.Value} first used by draw {d.St.Draws} (not modelled; results would not match hardware)")
        d.St.GapDraws.[kv.Key] <- n + 1L
    d.St.DrawGaps.Clear()
    if d.St.Draws % 500L = 0L && d.St.GapDraws.Count > 0 then
        let parts = d.St.GapDraws |> Seq.map (fun kv -> kv.Key + "=" + string kv.Value)
        d.Log ($"render gaps after {d.St.Draws} draws: " + String.Join(" ", parts))
    // statistics (3DSTATE_VF_STATISTICS gates the IA counters)
    let g = d.G
    if bit (pkt d "3DSTATE_VF_STATISTICS" 0) 0 then
        statAdd g 0x2310 verts
        statAdd g 0x2318 prims
    if not (isNull vsP) && bit vsP.[7] 10 then statAdd g 0x2320 vsInv
    if bit c1 10 then
        statAdd g 0x2338 prims
        statAdd g 0x2340 prims
    statAdd g 0x2350 d.St.Pixels
    if soOn then
        soWriteOffsets d
        if bit so 25 then
            statAdd g 0x5200 soWritten    // SO_NUM_PRIMS_WRITTEN0
            statAdd g 0x5240 soNeeded     // SO_PRIM_STORAGE_NEEDED0
    d.St.Pixels <- 0L
    d.St.Prims <- d.St.Prims + prims
    totalInstrs

// --------------------------------------------------------- HZ operations --

/// 3DSTATE_WM_HZ_OP: depth / stencil clears write the cleared values into
/// the depth / stencil buffers (the model keeps HiZ / CCS always resolved,
/// so resolves are no-ops).
let private hzOp (d: Draw) (c: uint32[]) =
    let w1 = c.[1]
    let depthClear = bit w1 30
    let stencilClear = bit w1 31
    if depthClear || stencilClear then
        let db = depthSurf d
        let x0, y0 = int (bits c.[2] 15 0), int (bits c.[2] 31 16)
        let x1, y1 = int (bits c.[3] 15 0), int (bits c.[3] 31 16)
        let full = bit w1 25
        let clearVal = clearDepthValue d
        let sval = byte (bits w1 23 16)
        let slices (s: Surf) = max 1 (s.RtvExtent + 1)
        if depthClear && db.Surf.IsSome then
            let s = db.Surf.Value
            let w, h, _ = lodSize s db.Lod
            let x0, y0, x1, y1 = if full then 0, 0, w, h else x0, y0, min x1 w, min y1 h
            for sl in 0 .. slices s - 1 do
                if db.Hiz.IsSome then
                    // whole 8x4 blocks (or blocks cut by the surface edge) become
                    // fast-cleared; the covered pixels of partial blocks are written
                    for by in y0 / 4 .. (y1 - 1) / 4 do
                        for bx in x0 / 8 .. (x1 - 1) / 8 do
                            let bxa, bya = bx * 8, by * 4
                            let whole = bxa >= x0 && bya >= y0 && (bxa + 8 <= x1 || x1 >= w) && (bya + 4 <= y1 || y1 >= h)
                            if whole then hizMark d (hizVa db s bxa bya sl) true
                            else
                                for y in max y0 bya .. min (y1 - 1) (bya + 3) do
                                    for x in max x0 bxa .. min (x1 - 1) (bxa + 7) do writeDepth d db s x y sl clearVal
                else
                    for y in y0 .. y1 - 1 do
                        for x in x0 .. x1 - 1 do writeDepth d db s x y sl clearVal
        if stencilClear && db.Stencil.IsSome then
            let s = db.Stencil.Value
            let w, h, _ = lodSize s db.Lod
            let x0, y0, x1, y1 = if full then 0, 0, w, h else x0, y0, min x1 w, min y1 h
            for sl in 0 .. slices s - 1 do
                for y in y0 .. y1 - 1 do
                    for x in x0 .. x1 - 1 do
                        d.Tm.WriteElem(elementVa s x y (sl + db.MinArray) db.Lod, [| sval |], 1)
    elif bit w1 28 || bit w1 27 then
        // depth resolve (28): cleared blocks are written into the depth
        // surface; HiZ resolve / ambiguate (27): the depth surface already
        // holds the data, HiZ forgets the clears
        let db = depthSurf d
        if db.Surf.IsSome && db.Hiz.IsSome then
            let s = db.Surf.Value
            let w, h, _ = lodSize s db.Lod
            let resolve = bit w1 28
            for sl in 0 .. max 1 (s.RtvExtent + 1) - 1 do
                for by in 0 .. (h - 1) / 4 do
                    for bx in 0 .. (w - 1) / 8 do
                        let va = hizVa db s (bx * 8) (by * 4) sl
                        if hizIsClear d va then
                            if resolve then hizMaterialize d db s (bx * 8) (by * 4) sl va
                            else hizMark d va false

// ------------------------------------------------------------ the entry ----

/// Engine time per draw: fixed setup plus EU work.
let private DRAW_NS = 500L

/// Execute a 3D command (3DSTATE_*, 3DPRIMITIVE, PIPELINE_SELECT, STATE_SIP)
/// on the render engine.  `readReg` reads MMIO (indirect draw parameters),
/// `pred` = MI_PREDICATE_RESULT.
let exec (g: Gpu) (st: RState) (cs: Compute.CsState) (mem: GtMem) (space: Space) (name: string) (c: uint32[])
         (len: int) (readReg: int -> uint32) (pred: bool) (log: string -> unit) : Outcome =
    let cmd = Array.sub c 0 len
    match name with
    | "PIPELINE_SELECT" ->
        let maskBits = bits c.[0] 15 8
        if maskBits &&& 3u <> 0u || true then st.Pipeline <- int (c.[0] &&& 3u)
        Compute.Done 0L
    | "STATE_SIP" -> st.Pkts.[name] <- cmd; Compute.Done 0L
    | "3DSTATE_SO_BUFFER" | "3DSTATE_SO_BUFFER_INDEX_0" | "3DSTATE_SO_BUFFER_INDEX_1" | "3DSTATE_SO_BUFFER_INDEX_2"
    | "3DSTATE_SO_BUFFER_INDEX_3" when len >= 8 ->
        // the write offset is set here: Stream Offset, or 0xFFFFFFFF = load it
        // from the offset address
        let idx = if name = "3DSTATE_SO_BUFFER" then int (bits c.[1] 30 29) else int (c.[0] >>> 16 &&& 3u)
        st.Pkts.[$"3DSTATE_SO_BUFFER_INDEX_{idx}"] <- cmd
        if c.[7] <> 0xFFFFFFFFu then st.SoOffset.[idx] <- c.[7]
        elif bit c.[1] 20 then st.SoOffset.[idx] <- mem.Read32(space, addr64 (c.[5] &&& ~~~3u) c.[6])
        Compute.Done 0L
    | "3DSTATE_VERTEX_BUFFERS" ->
        let mutable i = 1
        while i + 3 < len do
            let idx = int (bits c.[i] 31 26)
            if idx < st.Vb.Length then st.Vb.[idx] <- [| c.[i]; c.[i + 1]; c.[i + 2]; c.[i + 3] |]
            i <- i + 4
        Compute.Done 0L
    | "3DSTATE_VERTEX_ELEMENTS" ->
        st.Ve <- Array.sub c 1 (len - 1)
        Compute.Done 0L
    | "3DSTATE_VF_INSTANCING" ->
        let e = int (bits c.[1] 5 0)
        if e < st.Instancing.Length then st.Instancing.[e] <- struct (bit c.[1] 8, c.[2])
        Compute.Done 0L
    | "3DSTATE_CONSTANT_ALL" ->
        let stages = int (bits c.[0] 12 8)
        let ptrMask = int (bits c.[1] 19 16)
        let bodies = (len - 2) / 2
        for s in 0 .. 4 do
            if (stages >>> s) &&& 1 <> 0 then
                st.ConstAllValid.[s] <- true
                let mutable k = 0
                for b in 0 .. 3 do
                    if (ptrMask >>> b) &&& 1 <> 0 && k < bodies then
                        let lo = c.[2 + 2 * k]
                        st.ConstAll.[s].[b] <- struct (int (lo &&& 0x1Fu), addr64 (lo &&& ~~~0x1Fu) c.[3 + 2 * k])
                        k <- k + 1
                    else st.ConstAll.[s].[b] <- struct (0, 0UL)
        Compute.Done 0L
    | "3DSTATE_CONSTANT_VS" | "3DSTATE_CONSTANT_HS" | "3DSTATE_CONSTANT_DS" | "3DSTATE_CONSTANT_GS" | "3DSTATE_CONSTANT_PS" ->
        let s = match name with "3DSTATE_CONSTANT_VS" -> 0 | "3DSTATE_CONSTANT_HS" -> 1 | "3DSTATE_CONSTANT_DS" -> 2 | "3DSTATE_CONSTANT_GS" -> 3 | _ -> 4
        st.ConstAllValid.[s] <- false
        st.Pkts.[name] <- cmd
        Compute.Done 0L
    | "3DSTATE_DEPTH_BOUNDS" | "3DSTATE_WM_DEPTH_STENCIL" ->
        // dw0 "Modify Disable" bits keep the previous value of a field group.
        let prev = st.Pkt name
        let n = 4
        let cur = Array.init n (fun i -> if i < len then c.[i] else 0u)
        let old = if isNull prev then Array.zeroCreate<uint32> n else Array.init n (fun i -> if i < prev.Length then prev.[i] else 0u)
        let keep (dw: int) (mask: uint32) = cur.[dw] <- (cur.[dw] &&& ~~~mask) ||| (old.[dw] &&& mask)
        if name = "3DSTATE_DEPTH_BOUNDS" then
            if bit c.[0] 15 then keep 1 1u
            if bit c.[0] 14 then (keep 2 0xFFFFFFFFu; keep 3 0xFFFFFFFFu)
        else
            if bit c.[0] 12 then keep 1 0xE3u                 // depth write/test enable, depth function
            if bit c.[0] 11 then keep 1 (~~~0xE3u)            // stencil enables, functions, ops
            if bit c.[0] 10 then keep 2 0x00FF00FFu           // stencil write masks
            if bit c.[0] 9 then keep 2 0xFF00FF00u            // stencil test masks
            if bit c.[0] 8 then keep 3 0x0000FFFFu            // stencil reference values
        st.Pkts.[name] <- cur
        Compute.Done 0L
    | "3DSTATE_WM_HZ_OP" ->
        st.Pkts.[name] <- cmd
        let d = { G = g; St = st; Cs = cs; Mem = mem; Space = space; Log = log; Tm = TexMem(mem, space); Ccs = RenderCcs.Ccs(mem, space, readReg) }
        (try hzOp d cmd; Compute.Done 1000L
         with
         | RenderUnsupported m -> gapDone g log "3DSTATE_WM_HZ_OP" m; Compute.Done 1000L
         | RenderHang m -> Compute.Unsupported ("3DSTATE_WM_HZ_OP: " + m))
    | "3DPRIMITIVE" | "3DPRIMITIVE_EXTENDED" ->
        if bit c.[0] 8 && not pred then Compute.Done 0L
        else
            let d = { G = g; St = st; Cs = cs; Mem = mem; Space = space; Log = log; Tm = TexMem(mem, space); Ccs = RenderCcs.Ccs(mem, space, readReg) }
            // the guest may have rewritten shaders since the last draw
            invalidateICache ()
            st.Draws <- st.Draws + 1L
            try
                let instrs = draw d cmd len readReg
                Compute.Done (DRAW_NS + instrs / 96L)
            with
            | RenderUnsupported m -> gapDone g log "3DPRIMITIVE" m; Compute.Done DRAW_NS
            | RenderHang m -> Compute.Unsupported ("3DPRIMITIVE: " + m)
    | _ ->
        st.Pkts.[name] <- cmd
        Compute.Done 0L
