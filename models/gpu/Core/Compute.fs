/// Gen9 / Gen12 GPGPU pipeline on the render engine: the state commands
/// the media/GPGPU front end latches (STATE_BASE_ADDRESS,
/// 3DSTATE_BINDING_TABLE_POOL_ALLOC, MEDIA_VFE_STATE, MEDIA_CURBE_LOAD,
/// MEDIA_INTERFACE_DESCRIPTOR_LOAD) and GPGPU_WALKER, which dispatches
/// thread groups to the EU emulator (../gpu Gpu.Intel.Gen12Emu).
///
/// Field layouts: Mesa genxml gen120.xml. Thread payload: Gen12Payload
/// (r0 header + CURBE, no HW local IDs on Gfx12.0).
module FakeGpu.Compute

open System
open FakeGpu.Ppgtt
open Gpu.Intel.Gen12Emu
open Gpu.Intel

/// GPGPU front-end state. It is part of the logical context: software may
/// resume a context without re-emitting it. On the Gen9 RCS each context
/// owns one (Cs.Frontend); on later generations the model still keeps a
/// single engine-wide instance.
type CsState() =
    member val GeneralStateBase = 0UL with get, set
    member val SurfaceStateBase = 0UL with get, set
    member val DynamicStateBase = 0UL with get, set
    member val IndirectObjectBase = 0UL with get, set
    member val InstructionBase = 0UL with get, set
    member val BindlessSurfaceStateBase = 0UL with get, set
    member val BindlessSamplerStateBase = 0UL with get, set
    member val BindingTablePoolBase = 0UL with get, set
    member val BindingTablePoolEnabled = false with get, set
    member val ScratchSpaceBasePointer = 0UL with get, set
    member val PerThreadScratchSpace = 0 with get, set
    /// MEDIA_CURBE_LOAD data, read at load time.
    member val Curbe : byte[] = [||] with get, set
    /// MEDIA_INTERFACE_DESCRIPTOR_LOAD: the descriptors (8 dwords each).
    member val Idds : uint32[] = [||] with get, set
    member val Walkers = 0L with get, set
    member val Groups = 0L with get, set

/// Result of a GPGPU command for the CS.
type Outcome =
    | Done of ns: int64
    /// A legal command / feature the model does not execute.
    | Unsupported of string
    /// The kernel never finishes (infinite loop / barrier deadlock): the
    /// engine stays busy, as a real hung EU would leave it.
    | Hang of string

let private addr (lo: uint32) (hi: uint32) = ((uint64 (hi &&& 0xFFFFu) <<< 32) ||| uint64 lo) &&& ~~~0xFFFUL

/// Apply a GPGPU-relevant state command; ignores everything else.
let state (st: CsState) (mem: GtMem) (space: Space) (name: string) (c: uint32[]) (len: int) : Outcome =
    let dw i = if i < len then c.[i] else 0u
    match name with
    | "STATE_BASE_ADDRESS" ->
        let set (i: int) (f: uint64 -> unit) = if dw i &&& 1u <> 0u then f (addr (dw i) (dw (i + 1)))
        set 1 (fun a -> st.GeneralStateBase <- a)
        set 4 (fun a -> st.SurfaceStateBase <- a)
        set 6 (fun a -> st.DynamicStateBase <- a)
        set 8 (fun a -> st.IndirectObjectBase <- a)
        set 10 (fun a -> st.InstructionBase <- a)
        set 16 (fun a -> st.BindlessSurfaceStateBase <- a)
        set 19 (fun a -> st.BindlessSamplerStateBase <- a)
        Done 0L
    | "3DSTATE_BINDING_TABLE_POOL_ALLOC" ->
        st.BindingTablePoolEnabled <- dw 1 &&& (1u <<< 11) <> 0u
        st.BindingTablePoolBase <- addr (dw 1) (dw 2)
        Done 0L
    | "MEDIA_VFE_STATE" ->
        st.PerThreadScratchSpace <- int (dw 1 &&& 0xFu)
        st.ScratchSpaceBasePointer <- ((uint64 (dw 2 &&& 0xFFFFu) <<< 32) ||| uint64 (dw 1)) &&& ~~~0x3FFUL
        Done 0L
    | "MEDIA_CURBE_LOAD" ->
        let n = int (dw 2 &&& 0x1FFFFu)
        let b = Array.zeroCreate n
        if n > 0 then mem.Read(space, st.DynamicStateBase + uint64 (dw 3), b, 0, n) |> ignore
        st.Curbe <- b
        Done (int64 n / 16L)
    | "MEDIA_INTERFACE_DESCRIPTOR_LOAD" ->
        let n = int (dw 2 &&& 0x1FFFFu) / 4
        let b = Array.zeroCreate (n * 4)
        if n > 0 then mem.Read(space, st.DynamicStateBase + uint64 (dw 3 &&& ~~~0x3Fu), b, 0, n * 4) |> ignore
        st.Idds <- Array.init n (fun i -> BitConverter.ToUInt32(b, 4 * i))
        Done 0L
    | _ -> Done 0L

/// EU data-port view of the context's address space.
type private EuMem(mem: GtMem, space: Space) =
    interface IEuMemory with
        member _.Read(va, buf, off, len) = mem.Read(space, va, buf, off, len)
        member _.Write(va, buf, off, len) = mem.Write(space, va, buf, off, len)

/// EU instructions retired per ns across the GPU (96 EUs x ~1 instr/clk at
/// ~1 GHz, issue-limited): engine-time cost of a walker.
let private EU_INSTR_PER_NS = 96L
/// Per-group step limit: a kernel past this is treated as hung.
let MAX_STEPS_PER_GROUP = 200_000_000L

let SLM_BYTES (enc: uint32) = if enc = 0u then 0 else 1024 <<< int (enc - 1u)

/// GPGPU_WALKER. `dispatch` reads GPGPU_DISPATCHDIM{X,Y,Z} for indirect walkers.
let walker (gen9: bool) (st: CsState) (mem: GtMem) (space: Space) (c: uint32[]) (len: int)
           (dispatch: int -> uint32) (log: string -> unit) : Outcome =
    let dw i = if i < len && i < c.Length then c.[i] else 0u
    let idx = int (dw 1 &&& 0x3Fu)
    if len <> 15 || c.Length < len then Unsupported "GPGPU_WALKER length"
    elif dw 4 >>> 30 = 3u then Unsupported "GPGPU_WALKER reserved SIMD mode"
    elif dw 2 &&& 0x1FFFFu <> 0u then Unsupported "GPGPU_WALKER indirect data"
    elif (idx + 1) * 8 > st.Idds.Length then Unsupported "GPGPU_WALKER without interface descriptor"
    else
    let d i = st.Idds.[idx * 8 + i]
    let simd = match (dw 4 >>> 30) &&& 3u with 0u -> 8 | 1u -> 16 | _ -> 32
    let tw = int (dw 4 &&& 0x3Fu) + 1
    let th = int ((dw 4 >>> 8) &&& 0x3Fu) + 1
    let td = int ((dw 4 >>> 16) &&& 0x3Fu) + 1
    let indirect = dw 0 &&& (1u <<< 10) <> 0u
    let xDim, yDim, zDim =
        if indirect then dispatch 0, dispatch 1, dispatch 2 else dw 7, dw 10, dw 12
    let x0, y0, z0 = dw 5, dw 8, dw 11
    let right, bottom = dw 13, dw 14
    let es = EuState()
    es.GeneralStateBase <- st.GeneralStateBase
    es.SurfaceStateBase <- st.SurfaceStateBase
    es.DynamicStateBase <- st.DynamicStateBase
    es.InstructionBase <- st.InstructionBase
    es.BindlessSurfaceStateBase <- st.BindlessSurfaceStateBase
    es.BindlessSamplerStateBase <- st.BindlessSamplerStateBase
    es.BindingTablePoolBase <- st.BindingTablePoolBase
    es.BindingTablePoolEnabled <- st.BindingTablePoolEnabled
    es.KernelStartOffset <- ((uint64 (d 1 &&& 0xFFFFu) <<< 32) ||| uint64 (d 0)) &&& ~~~0x3FUL
    es.SamplerStatePointer <- d 3 &&& ~~~0x1Fu
    // Gfx11-12.0 with the binding table pool enabled: the field (20:5) holds
    // the pool offset >> 3 (Mesa IRIS_BT_OFFSET_SHIFT / blorp); else SSB offset.
    es.BindingTablePointer <-
        if st.BindingTablePoolEnabled then (d 4 &&& 0x1FFFE0u) <<< 3 else d 4 &&& 0xFFE0u
    es.ConstantUrbEntryReadLength <- int (d 5 >>> 16)
    es.NumberOfThreadsInGpgpuThreadGroup <- int (d 6 &&& 0x3FFu)
    es.SharedLocalMemorySize <- SLM_BYTES ((d 6 >>> 16) &&& 0x1Fu)
    es.BarrierEnable <- d 6 &&& (1u <<< 21) <> 0u
    es.CrossThreadConstantDataReadLength <- int (d 7 &&& 0xFFu)
    es.ScratchSpaceBasePointer <- st.ScratchSpaceBasePointer
    es.PerThreadScratchSpace <- st.PerThreadScratchSpace
    es.SimdWidth <- simd
    let nThreads = tw * th * td
    if d 5 &&& 0xFFFFu <> 0u then Unsupported "Constant URB Entry Read Offset"
    elif gen9 && (simd > 16 || nThreads > 64 || nThreads <> es.NumberOfThreadsInGpgpuThreadGroup) then
        Unsupported "Gen9 walker thread layout"
    elif gen9 && (es.BarrierEnable || es.SharedLocalMemorySize <> 0 || es.PerThreadScratchSpace <> 0) then
        Unsupported "Gen9 barriers, SLM or scratch"
    elif gen9 && es.CrossThreadConstantDataReadLength + es.ConstantUrbEntryReadLength > 127 then
        Unsupported "Gen9 CURBE payload exceeds GRF file"
    elif gen9 && (es.CrossThreadConstantDataReadLength + es.ConstantUrbEntryReadLength * nThreads) * 32 > st.Curbe.Length then
        Unsupported "Gen9 CURBE shorter than thread payloads"
    else
    // The guest may have rewritten kernels since the last walker.
    if not gen9 then invalidateICache ()
    let run = if gen9 then LegacyEu.runThreadGroup else runThreadGroup
    let eu = EuMem(mem, space)
    let mutable instrs = 0L
    let mutable outcome = None
    let mutable gz = z0
    while outcome.IsNone && gz < zDim do
        let mutable gy = y0
        while outcome.IsNone && gy < yDim do
            let mutable gx = x0
            while outcome.IsNone && gx < xDim do
                let threads =
                    Array.init nThreads (fun t ->
                        let w = t % tw
                        let h = (t / tw) % th
                        let mutable m = if simd >= 32 then 0xFFFFFFFFu else (1u <<< simd) - 1u
                        if w = tw - 1 then m <- m &&& right
                        if h = th - 1 then m <- m &&& bottom
                        { Grf = Gen12Payload.computeThreadGrf es gx gy gz t st.Curbe; ChannelMask = m })
                match run eu es threads MAX_STEPS_PER_GROUP with
                | Completed n -> instrs <- instrs + n
                | Fault f ->
                    // Unrecoverable EU page fault: the access is dropped and
                    // the thread group is abandoned; the CS continues.
                    let rw = if f.IsWrite then "write" else "read"
                    let reason = $"EU fault: {rw} va 0x{f.Va:x} size {f.Size} ip 0x{f.Ip:x} thread {f.Thread}: {f.Message}"
                    if gen9 then outcome <- Some(Hang reason) else log reason
                | EuResult.Unsupported(ip, m) -> outcome <- Some (Unsupported ($"EU 0x{ip:x}: {m}"))
                | StepLimit n -> outcome <- Some (Hang ($"thread group ({gx},{gy},{gz}) still running after {n} instructions"))
                st.Groups <- st.Groups + 1L
                gx <- gx + 1u
            gy <- gy + 1u
        gz <- gz + 1u
    st.Walkers <- st.Walkers + 1L
    match outcome with
    | Some o -> o
    | None -> Done (100L + instrs / (if gen9 then 24L else EU_INSTR_PER_NS))
