/// Gen12 VDBox HuC: the HUC_* commands of the video command streamer, the
/// engine-relative HUC_STATUS / HUC_STATUS2 registers, and high-level
/// emulation of the AVC VDEnc bitrate-control firmware kernels that
/// intel-media-driver runs on it (kernel descriptor 4 = BRC init/reset,
/// 5 = BRC update; codechal_vdenc_avc.cpp HuCBrcInitReset / HuCBrcUpdate,
/// DMEM layouts in codechal_vdenc_avc_g12.cpp).
///
/// The firmware itself is a signed Intel binary; the model does not run it.
/// It reproduces the interface: DMEM in, the per-region buffers, the
/// second-level image-state batch out, the status registers, with its own
/// rate controller (see DERIVED.md).
module FakeGpu.Media.Huc

open System
open FakeGpu
open FakeGpu.Ppgtt

/// Engine-relative HuC registers (mhw_mmio_g12.h: vcs0 0x1C2000 / 0x1C23B0).
let HUC_STATUS = 0x2000
let HUC_STATUS2 = 0x23B0
/// HUC_STATUS2 bit 6: VALID IMEM LOADED, set by HUC_IMEM_STATE, cleared by
/// the hardware at the end of the workload (HUC_START with LastStreamObject).
let HUC_STATUS2_IMEM_LOADED = 1u <<< 6
/// GEN11_HUC_KERNEL_LOAD_INFO: bit 0 = HuC authenticated (Guc.fs).
let private HUC_KERNEL_LOAD_INFO = 0xC1DC

let KERNEL_BRC_INIT = 4u
let KERNEL_BRC_UPDATE = 5u

type HState() =
    member val Desc = 0u with get, set
    member val DmemVa = 0UL with get, set
    member val DmemLen = 0 with get, set
    member val Regions : uint64[] = Array.zeroCreate 16 with get, set
    member val Runs = 0L with get, set

let private addr48 (lo: uint32) (hi: uint32) = ((uint64 (hi &&& 0xFFFFu) <<< 32) ||| uint64 lo) &&& ~~~0x3FUL

let private readBytes (mem: GtMem) (space: Space) (va: uint64) (n: int) =
    let b = Array.zeroCreate<byte> n
    mem.Read(space, va, b, 0, n) |> ignore
    b

// ----------------------------------------------------------- BRC model ----

/// History buffer (region 0) layout of the model's BRC: firmware-private
/// state, opaque to the driver, kept in the driver's buffer so it follows the
/// encode context like the firmware's does.
module private Hist =
    let MAGIC = 0x43524246u                                   // "FBRC"
    let Magic, Flags, Rate, MaxRate, BufSize, Fullness = 0, 1, 2, 3, 4, 5
    let FrM, FrD, MinQp, MaxQp, InitQp, GopP = 6, 7, 8, 9, 10, 11
    let Count, PrevType, PrevQp, CI, CP, LastQpI, LastQpP = 12, 13, 14, 15, 16, 17, 18
    let InitFull = 19
    let N = 20

let private u32 (b: byte[]) (o: int) = BitConverter.ToUInt32(b, o)
let private u16 (b: byte[]) (o: int) = int (BitConverter.ToUInt16(b, o))
let private f32 (v: uint32) = BitConverter.Int32BitsToSingle(int v) |> float
let private bitsOf (f: float) = uint32 (BitConverter.SingleToInt32Bits(float32 f))

/// BrcInitDmem (codechal_vdenc_avc_g12.cpp) -> history.
let private brcInit (mem: GtMem) (space: Space) (h: HState) (dmem: byte[]) (log: string -> unit) =
    let hist = h.Regions.[0]
    let s = Array.zeroCreate<uint32> Hist.N
    s.[Hist.Magic] <- Hist.MAGIC
    s.[Hist.Flags] <- uint32 (u16 dmem 4)
    s.[Hist.Rate] <- u32 dmem 12
    s.[Hist.MaxRate] <- u32 dmem 20
    s.[Hist.BufSize] <- u32 dmem 24
    s.[Hist.Fullness] <- u32 dmem 28
    s.[Hist.InitFull] <- u32 dmem 28
    s.[Hist.FrM] <- max 1u (u32 dmem 36)
    s.[Hist.FrD] <- max 1u (u32 dmem 40)
    s.[Hist.GopP] <- uint32 (u16 dmem 44)
    s.[Hist.MinQp] <- uint32 (max 1 (u16 dmem 48))
    s.[Hist.MaxQp] <- uint32 (min 51 (max 1 (u16 dmem 50)))
    s.[Hist.InitQp] <- uint32 dmem.[76]
    s.[Hist.LastQpI] <- 0u
    s.[Hist.LastQpP] <- 0u
    // BRC reset (BRCFunc 2) keeps the rate history of the stream
    if dmem.[0] = 2uy then
        let old = readBytes mem space hist (4 * Hist.N)
        if u32 old 0 = Hist.MAGIC then
            for i in [ Hist.Count; Hist.CI; Hist.CP; Hist.LastQpI; Hist.LastQpP; Hist.PrevType; Hist.PrevQp ] do
                s.[i] <- u32 old (4 * i)
    for i in 0 .. Hist.N - 1 do mem.Write32(space, hist + uint64 (4 * i), s.[i])
    log ($"huc: brc init func={dmem.[0]} flags=0x{s.[Hist.Flags]:x} rate={s.[Hist.Rate]} max={s.[Hist.MaxRate]} buf={s.[Hist.BufSize]} full={s.[Hist.Fullness]} fps={s.[Hist.FrM]}/{s.[Hist.FrD]} gopP={s.[Hist.GopP]} qp=[{s.[Hist.MinQp]},{s.[Hist.MaxQp]}] init={s.[Hist.InitQp]}")

/// Rate model: bits(qp) = C * 2^(-(qp - 12) / 6), C tracked per picture type.
let private qpFor (c: float) (target: float) = 12.0 + 6.0 * Math.Log2(c / target)

/// BrcUpdateDmem -> the frame QP; the image-state batch (region 3, one SLBB)
/// is copied to region 6 with VDENC_IMG_STATE QpPrimeY set to it.
let private brcUpdate (mem: GtMem) (space: Space) (h: HState) (dmem: byte[]) (log: string -> unit) =
    let hist = h.Regions.[0]
    let hb = readBytes mem space hist (4 * Hist.N)
    if u32 hb 0 <> Hist.MAGIC then
        log "huc: brc update without a brc init (history buffer not initialised)"
        false
    else
    let s = Array.init Hist.N (fun i -> u32 hb (4 * i))
    let frameBytes = u32 dmem 20                               // FrameByteCount (PAK output, previous frame)
    let curType = int dmem.[331]                               // UPD_CurrFrameType_U8: 2 I, 0 P, 1/3 B
    let pass = int dmem.[350]                                  // UPD_PAKPassNum_U8
    let slbbSize = u16 dmem 376                                 // UPD_SLBB_Size_U16
    let bpf = float s.[Hist.Rate] * float s.[Hist.FrD] / float s.[Hist.FrM]
    let bufSize = max 1.0 (float s.[Hist.BufSize])
    let mutable full = float (int s.[Hist.Fullness])
    let mutable cI = f32 s.[Hist.CI]
    let mutable cP = f32 s.[Hist.CP]
    // account the previous frame (first pass only: a re-encode repeats it)
    if pass = 0 && s.[Hist.Count] > 0u && s.[Hist.PrevType] <> 0u then
        let actual = float frameBytes * 8.0
        full <- min bufSize (full + bpf - actual)
        let c = actual * Math.Pow(2.0, (float (int s.[Hist.PrevQp]) - 12.0) / 6.0)
        if s.[Hist.PrevType] = 1u then cI <- (if cI > 0.0 then 0.5 * cI + 0.5 * c else c)
        else cP <- (if cP > 0.0 then 0.5 * cP + 0.5 * c else c)
    let isI = curType = 2
    let gopP = float s.[Hist.GopP]
    let ratio = if cI > 0.0 && cP > 0.0 then Math.Clamp(cI / cP, 1.5, 20.0) else 4.0
    let target0 =
        if gopP <= 0.0 then bpf
        elif isI then bpf * (gopP + 1.0) * ratio / (ratio + gopP)
        else bpf * (gopP + 1.0) / (ratio + gopP)
    // steer the buffer back to its initial fullness (the HRD operating point
    // the stream was configured with): over a run the average rate is the target
    let dev = (full - float s.[Hist.InitFull]) / bufSize
    let target = max (bpf / 8.0) (target0 * Math.Clamp(1.0 + dev, 0.5, 1.5))
    let c = if isI then (if cI > 0.0 then cI elif cP > 0.0 then cP * 4.0 else 0.0)
            else (if cP > 0.0 then cP elif cI > 0.0 then cI / 4.0 else 0.0)
    let minQp, maxQp = int s.[Hist.MinQp], int s.[Hist.MaxQp]
    let last = int (if isI then s.[Hist.LastQpI] else s.[Hist.LastQpP])
    let qp0 =
        if c > 0.0 then int (Math.Round(qpFor c target))
        elif s.[Hist.InitQp] > 0u then int s.[Hist.InitQp]
        else 26
    let qp0 = if last > 0 then Math.Clamp(qp0, last - 6, last + 6) else qp0
    let qp = Math.Clamp(qp0, minQp, maxQp)
    // second-level image-state batch: region 3 (input) -> region 6 (output)
    let src, dst = h.Regions.[3], h.Regions.[6]
    if src = 0UL || dst = 0UL || slbbSize <= 0 then
        log "huc: brc update without image-state regions"
    else
        let b = readBytes mem space src slbbSize
        let mutable o = 0
        let mutable fin = false
        while not fin && o + 4 <= slbbSize do
            let dw0 = u32 b o
            if dw0 = 0u then o <- o + 4                        // MI_NOOP
            elif dw0 >>> 23 = 0x0Au then fin <- true           // MI_BATCH_BUFFER_END
            else
                let len = 4 * (int (dw0 &&& 0xFFFu) + 2)
                if dw0 >>> 16 = 0x7085u && o + 4 * 15 <= slbbSize then
                    // VDENC_IMG_STATE DW14[7:0] QpPrimeY
                    let v = (u32 b (o + 56) &&& ~~~0xFFu) ||| uint32 qp
                    Buffer.BlockCopy(BitConverter.GetBytes v, 0, b, o + 56, 4)
                o <- o + len
        mem.Write(space, dst, b, 0, slbbSize) |> ignore
    if pass = 0 then
        s.[Hist.Count] <- s.[Hist.Count] + 1u
        s.[Hist.PrevType] <- (if isI then 1u else 2u)
        s.[Hist.PrevQp] <- uint32 qp
        if isI then s.[Hist.LastQpI] <- uint32 qp else s.[Hist.LastQpP] <- uint32 qp
        s.[Hist.Fullness] <- uint32 (int (Math.Round full))
        s.[Hist.CI] <- bitsOf cI
        s.[Hist.CP] <- bitsOf cP
        for i in 0 .. Hist.N - 1 do mem.Write32(space, hist + uint64 (4 * i), s.[i])
    log ($"huc: brc update frame={s.[Hist.Count]} type={curType} pass={pass} prevBytes={frameBytes} full={int full}/{int bufSize} target={int target} qp={qp}")
    true

// ------------------------------------------------------------ commands ----

/// Apply one HUC_* command (opcode dw0[31:16] = 0x758x / 0x75Ax).
let exec (g: Gpu) (h: HState) (mem: GtMem) (space: Space) (base': int) (c: uint32[]) (len: int)
         (log: string -> unit) : FakeGpu.Compute.Outcome =
    let at (i: int) = if i < len then c.[i] else 0u
    match c.[0] >>> 16 with
    | 0x7580u -> FakeGpu.Compute.Done 0L                      // HUC_PIPE_MODE_SELECT
    | 0x7581u ->                                              // HUC_IMEM_STATE
        h.Desc <- at 4 &&& 0xFFu
        let st2 = g.U32(base' + HUC_STATUS2)
        // the kernel only loads into an authenticated HuC
        if g.U32 HUC_KERNEL_LOAD_INFO &&& 1u <> 0u && h.Desc <> 0u then
            g.Put(base' + HUC_STATUS2, st2 ||| HUC_STATUS2_IMEM_LOADED)
        else
            g.Put(base' + HUC_STATUS2, st2 &&& ~~~HUC_STATUS2_IMEM_LOADED)
            log ($"huc: HUC_IMEM_STATE descriptor {h.Desc} not loaded (HuC not authenticated)")
        FakeGpu.Compute.Done 0L
    | 0x7582u ->                                              // HUC_DMEM_STATE
        h.DmemVa <- addr48 (at 1) (at 2)
        h.DmemLen <- int (at 5 &&& 0x1FFC0u)
        FakeGpu.Compute.Done 0L
    | 0x7583u -> FakeGpu.Compute.Done 0L                      // HUC_IND_OBJ_BASE_ADDR_STATE
    | 0x7584u ->                                              // HUC_VIRTUAL_ADDR_STATE: 16 x (lo, hi, attr)
        h.Regions <- Array.init 16 (fun i -> addr48 (at (1 + 3 * i)) (at (2 + 3 * i)))
        FakeGpu.Compute.Done 0L
    | 0x75A0u -> FakeGpu.Compute.Done (int64 len)             // HUC_STREAM_OBJECT (BRC: dummy stream object)
    | 0x75A1u ->                                              // HUC_START
        let lastObj = at 1 &&& 1u <> 0u
        let st2 = g.U32(base' + HUC_STATUS2)
        let ok =
            if st2 &&& HUC_STATUS2_IMEM_LOADED = 0u then
                log "huc: HUC_START without a loaded kernel"
                false
            else
                let dmem = readBytes mem space h.DmemVa (max 512 h.DmemLen)
                h.Runs <- h.Runs + 1L
                match h.Desc with
                | d when d = KERNEL_BRC_INIT -> brcInit mem space h dmem log; true
                | d when d = KERNEL_BRC_UPDATE -> brcUpdate mem space h dmem log
                | d -> log ($"huc: kernel descriptor {d} not modelled"); false
        // HUC_STATUS: bit 31 = re-encode needed (never: single pass), error bits clear
        g.Put(base' + HUC_STATUS, if ok then 0u else (1u <<< 29))
        if lastObj then g.Put(base' + HUC_STATUS2, g.U32(base' + HUC_STATUS2) &&& ~~~HUC_STATUS2_IMEM_LOADED)
        // a BRC kernel run is ~100 us on the HuC
        FakeGpu.Compute.Done 100_000L
    | op -> FakeGpu.Compute.Unsupported ($"HuC command 0x{op:x4}")
