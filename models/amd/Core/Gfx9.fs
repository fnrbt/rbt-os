/// GC 9.1.0 (gfx902) on Raven/Picasso: RLC and the command processor (gfx
/// ME/PFP on ring 0, MEC1/MEC2 hardware queue descriptors with the KIQ),
/// modelled at the interface amdgpu drives: registers, MQDs, doorbells and
/// PM4.  The micro-engines' firmware is HLE: it is "present" once the PSP has
/// loaded it (or the driver streamed it through the direct-load ports), and
/// the CP then executes PM4 the way the shipped firmware does.
/// Sources: amdgpu/gfx_v9_0.c, soc15d.h, include/v9_structs.h,
/// spec_gfx_sdma_vcn.txt section A.
namespace FakeAmd

open System
open System.Collections.Generic
open FakeAmd.RavenRegs

type private Pm4Step =
    | Ok of int
    | Wait
    | Partial
    | Fault of int
    | Ib of addr: uint64 * sizeDw: int * vmid: int * len: int * chain: bool

/// One hardware queue: gfx ring 0 (Me = 0) or a MEC HQD (Me 1/2).
type CpQueue(me: int, pipe: int, queue: int) =
    member _.Me = me
    member _.Pipe = pipe
    member _.Queue = queue
    member val Rptr = 0UL with get, set          // dwords, mod size
    member val Wptr = 0UL with get, set          // dwords, monotonic (64-bit)
    member val WptrPollAddr = 0UL with get, set
    member val internal AtomicReturn = 0UL with get, set
    member val Faulted = false with get, set
    member val internal Retrying = false with get, set
    member val internal MqdVmid = 0 with get, set
    member val Ibs : (uint32[] * int * int) list = [] with get, set
    member _.Name = if me = 0 then "gfx" else $"""comp_{me}.{pipe}.{queue}"""
    member _.RingId = ((queue &&& 7) <<< 4) ||| ((me &&& 3) <<< 2) ||| (pipe &&& 3)

module private Hqd =
    let first = Gc.CP_MQD_BASE_ADDR                  // 0x3245 = MQD dword 128
    let last = Gc.CP_HQD_PQ_WPTR_HI                  // 0x327C = MQD dword 183
    let count = last - first + 1
    let idx (reg: int) = reg - first
    let key me pipe queue = (me <<< 6) ||| (pipe <<< 3) ||| queue

type Gfx9(ctx: Ctx, gmc: Gmc9, ih: Ih4) =
    inherit IpBlock(ctx, HwIp.GC)
    let r = ctx.Regs
    let views = Array.init 16 (fun v -> VmView(gmc.Gfx, gmc.Mem, v))
    let fwMe = FwSlot "CP_ME"
    let fwPfp = FwSlot "CP_PFP"
    let fwCe = FwSlot "CP_CE"
    let fwMec = FwSlot "CP_MEC"
    let fwRlc = FwSlot "RLC_G"
    let gfxQ = CpQueue(0, 0, 0)
    // PFP latches the result, not the address. MEC uses COND_EXEC instead.
    let mutable gfxPredicate = true
    let atomic = TcAtomic(ctx)
    let banks = Dictionary<int, uint32[]>()
    let queues = Dictionary<int, CpQueue>()
    let postedDoorbells = Dictionary<int, uint64>()
    let shMemConfig : uint32[] = Array.zeroCreate 16
    let shMemBases : uint32[] = Array.zeroCreate 16
    let unknownOps = HashSet<uint32>()
    let maxIbDwords = 0x40000 // 1 MiB sanity bound for INDIRECT_BUFFER fetches (parity with Sdma4/Vcn1/Navi22).
    /// CE/DE meta-data payloads latched from the gfx ring (WRITE_DATA
    /// DST_SEL 8), by address, until a preemptible IB consumes them.
    let metaWrites = Dictionary<uint64, uint32[]>()
    let mutable packets = 0L
    let mutable eops = 0L
    let mutable runner : Runner = Unchecked.defaultof<_>

    let mc (lo: uint32) (hi: uint32) = uint64 lo ||| (uint64 hi <<< 32)
    let tmp4 = Array.zeroCreate<byte> 4
    let tmp8 = Array.zeroCreate<byte> 8
    let tryRead32 (view: VmView) (va: uint64) =
        if view.ReadBytes(va, tmp4, 0, 4) then Some (BitConverter.ToUInt32(tmp4, 0)) else None
    let tryRead64 (view: VmView) (va: uint64) =
        if view.ReadBytes(va, tmp8, 0, 8) then Some (BitConverter.ToUInt64(tmp8, 0)) else None
    let tryWrite32 (view: VmView) (va: uint64) (v: uint32) =
        BitConverter.TryWriteBytes(Span(tmp4, 0, 4), v) |> ignore
        view.WriteBytes(va, tmp4, 0, 4)
    let tryWrite64 (view: VmView) (va: uint64) (v: uint64) =
        BitConverter.TryWriteBytes(Span(tmp8, 0, 8), v) |> ignore
        view.WriteBytes(va, tmp8, 0, 8)
    let sel () =
        let g = r.[Gc.GRBM_GFX_CNTL]
        int ((g >>> 2) &&& 3u), int (g &&& 3u), int ((g >>> 8) &&& 7u), int ((g >>> 4) &&& 0xFu)
    let bank me pipe queue =
        let k = Hqd.key me pipe queue
        match banks.TryGetValue k with
        | true, b -> b
        | _ ->
            let b = Array.zeroCreate<uint32> Hqd.count
            banks.[k] <- b
            b
    let queueOf me pipe queue =
        let k = Hqd.key me pipe queue
        match queues.TryGetValue k with
        | true, q -> q
        | _ ->
            let q = CpQueue(me, pipe, queue)
            queues.[k] <- q
            q
    let hqd (q: CpQueue) (reg: int) = (bank q.Me q.Pipe q.Queue).[Hqd.idx reg]
    let setHqd (q: CpQueue) (reg: int) v = (bank q.Me q.Pipe q.Queue).[Hqd.idx reg] <- v
    let active (q: CpQueue) =
        if q.Me = 0 then true else hqd q Gc.CP_HQD_ACTIVE &&& 1u <> 0u

    // ---- queue geometry
    let baseOf (q: CpQueue) =
        if q.Me = 0 then (uint64 r.[Gc.CP_RB0_BASE] <<< 8) ||| (uint64 r.[Gc.CP_RB0_BASE_HI] <<< 40)
        else (uint64 (hqd q Gc.CP_HQD_PQ_BASE) <<< 8) ||| (uint64 (hqd q Gc.CP_HQD_PQ_BASE_HI) <<< 40)
    let sizeDwOf (q: CpQueue) =
        // Require ring size in [16 dw (64 B), 0x100000 dw (4 MiB)] (parity with Navi22.maxHqdRingDw;
        // avoids 2UL <<< 63 = 0UL divide-by-zero and huge allocations).
        let bits =
            if q.Me = 0 then int (r.[Gc.CP_RB0_CNTL] &&& 0x3Fu)
            else int (hqd q Gc.CP_HQD_PQ_CONTROL &&& 0x3Fu)
        if bits < 3 || bits > 19 then 0UL else 2UL <<< bits
    let vmidOf (q: CpQueue) =
        if q.Me = 0 then int (r.[Gc.CP_RB_VMID] &&& 0xFu) else int (hqd q Gc.CP_HQD_VMID &&& 0xFu)
    let reportRptr (q: CpQueue) =
        let rp = uint32 q.Rptr
        if q.Me = 0 then
            r.[Gc.CP_RB0_RPTR] <- rp
            let a = mc (r.[Gc.CP_RB0_RPTR_ADDR] &&& 0xFFFFFFFCu) r.[Gc.CP_RB0_RPTR_ADDR_HI]
            if a <> 0UL then
                if a > UInt64.MaxValue - 7UL then
                    q.Faulted <- true
                    ctx.Lint("cp_rptr_fault", $"{q.Name}:overflow", $"CP {q.Name}: RPTR writeback address overflow at 0x{a:x}")
                elif not (tryWrite32 views.[0] a rp) then
                    q.Faulted <- true
                    ctx.Lint("cp_rptr_fault", q.Name, $"CP {q.Name}: RPTR writeback fault at 0x{a:x}")
        else
            setHqd q Gc.CP_HQD_PQ_RPTR rp
            let a = mc (hqd q Gc.CP_HQD_PQ_RPTR_REPORT_ADDR &&& 0xFFFFFFFCu) (hqd q Gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI)
            if a <> 0UL then
                if a > UInt64.MaxValue - 7UL then
                    q.Faulted <- true
                    ctx.Lint("cp_rptr_fault", $"{q.Name}:overflow", $"CP {q.Name}: RPTR writeback address overflow at 0x{a:x}")
                elif not (tryWrite32 views.[vmidOf q] a rp) then
                    q.Faulted <- true
                    ctx.Lint("cp_rptr_fault", q.Name, $"CP {q.Name}: RPTR writeback fault at 0x{a:x}")
    let fwReady (q: CpQueue) =
        if q.Me = 0 then fwMe.Present && fwPfp.Present else fwMec.Present
    let halted (q: CpQueue) =
        match q.Me with
        | 0 -> r.[Gc.CP_ME_CNTL] &&& ((1u <<< 24) ||| (1u <<< 26) ||| (1u <<< 28)) <> 0u
        | 1 -> r.[Gc.CP_MEC_CNTL] &&& (1u <<< 30) <> 0u
        | _ -> r.[Gc.CP_MEC_CNTL] &&& (1u <<< 28) <> 0u
    let doorbellOf (q: CpQueue) =
        let c = if q.Me = 0 then r.[Gc.CP_RB_DOORBELL_CONTROL] else hqd q Gc.CP_HQD_PQ_DOORBELL_CONTROL
        if c &&& (1u <<< 30) <> 0u then int ((c >>> 2) &&& 0x3FFFFFFu) else -1

    let raiseEop (q: CpQueue) =
        let en =
            match q.Me with
            | 0 -> r.[Gc.CP_INT_CNTL_RING0]
            | 1 -> r.[Gc.CP_ME1_PIPE0_INT_CNTL + q.Pipe]
            | _ -> r.[Gc.CP_ME2_PIPE0_INT_CNTL + q.Pipe]
        if en &&& (1u <<< 26) <> 0u then
            eops <- eops + 1L
            ih.Post(Iv.make IhClient.GRBM_CP 181 q.RingId)

    let gpuClock () = uint64 (ctx.Clock.NowNs() / 10L)       // 100 MHz reference

    // ---- KIQ: queue mapping
    let setQueueWptr q (value: uint64) =
        setHqd q Gc.CP_HQD_PQ_WPTR_LO (uint32 value)
        setHqd q Gc.CP_HQD_PQ_WPTR_HI (uint32 (value >>> 32))
        q.Wptr <- value

    let mapQueue (view: VmView) (me: int) (pipe: int) (queue: int) (doorbell: int) (mqd: uint64) (wptrAddr: uint64) : bool =
        if mqd > UInt64.MaxValue - uint64 ((128 + Hqd.count) * 4 - 1) then
            ctx.Lint("kiq_mqd_fault", $"{me}.{pipe}.{queue}:overflow", $"KIQ: MQD address overflow at 0x{mqd:x}")
            false
        else
        let raw = Array.zeroCreate<byte> (Hqd.count * 4)
        if not (view.ReadBytes(mqd + 128UL * 4UL, raw, 0, raw.Length)) then
            ctx.Lint("kiq_mqd_fault", $"{me}.{pipe}.{queue}", $"KIQ: MQD read fault at 0x{mqd:x}")
            false
        else
            let b = bank me pipe queue
            Buffer.BlockCopy(raw, 0, b, 0, raw.Length)
            b.[Hqd.idx Gc.CP_HQD_PQ_DOORBELL_CONTROL] <- (b.[Hqd.idx Gc.CP_HQD_PQ_DOORBELL_CONTROL] &&& ~~~0x0FFFFFFCu) ||| (uint32 doorbell <<< 2) ||| (1u <<< 30)
            b.[Hqd.idx Gc.CP_HQD_ACTIVE] <- 1u
            let q = queueOf me pipe queue
            q.Rptr <- uint64 b.[Hqd.idx Gc.CP_HQD_PQ_RPTR]
            q.AtomicReturn <- 0UL
            q.Faulted <- false
            q.Retrying <- false
            q.MqdVmid <- view.Vmid
            q.WptrPollAddr <- wptrAddr
            let mutable posted = 0UL
            let mutable wptrFault = false
            if postedDoorbells.Remove(doorbell, &posted) then setQueueWptr q posted
            elif wptrAddr <> 0UL then
                if wptrAddr > UInt64.MaxValue - 7UL then
                    wptrFault <- true
                    q.Faulted <- true
                    q.Wptr <- mc b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_LO] b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_HI]
                    ctx.Lint("kiq_wptr_fault", $"{q.Name}:overflow", $"KIQ: wptr address overflow at 0x{wptrAddr:x} (vmid {view.Vmid})")
                else
                    match tryRead64 view wptrAddr with
                    | Some v -> q.Wptr <- v
                    | None ->
                        wptrFault <- true
                        q.Faulted <- true
                        q.Wptr <- mc b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_LO] b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_HI]
                        ctx.Lint("kiq_wptr_fault", q.Name, $"KIQ: wptr read fault at 0x{wptrAddr:x} (vmid {view.Vmid})")
            else q.Wptr <- mc b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_LO] b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_HI]
            q.Ibs <- []
            ctx.Log($"""CP: MAP_QUEUES {q.Name} doorbell 0x{doorbell:x} ring 0x{baseOf q:x} ({sizeDwOf q} dw)""")
            if not wptrFault then runner.Kick()
            not wptrFault
    let unmapQueue (mqdView: VmView) (q: CpQueue) =
        setHqd q Gc.CP_HQD_ACTIVE 0u
        setHqd q Gc.CP_HQD_PQ_RPTR (uint32 q.Rptr)
        setHqd q Gc.CP_HQD_PQ_WPTR_LO (uint32 q.Wptr)
        setHqd q Gc.CP_HQD_PQ_WPTR_HI (uint32 (q.Wptr >>> 32))
        q.AtomicReturn <- 0UL
        q.Faulted <- false
        q.Retrying <- false
        q.Ibs <- []
        // the MQD gets the queue's state back (dw138 rptr, dw182/183 wptr)
        let mqd = mc (hqd q Gc.CP_MQD_BASE_ADDR) (hqd q Gc.CP_MQD_BASE_ADDR_HI)
        if mqd <> 0UL then
            if mqd > UInt64.MaxValue - uint64 (184 * 4 - 1) then
                q.Faulted <- true
                ctx.Lint("kiq_mqd_wb_fault", $"{q.Name}:overflow", $"KIQ: MQD writeback address overflow at 0x{mqd:x} (vmid {mqdView.Vmid})")
            elif not (tryWrite32 mqdView (mqd + 138UL * 4UL) (uint32 q.Rptr)) then
                q.Faulted <- true
                ctx.Lint("kiq_mqd_wb_fault", $"{q.Name}:rptr", $"KIQ: MQD rptr writeback fault at 0x{mqd + 138UL * 4UL:x} (vmid {mqdView.Vmid})")
            elif not (tryWrite64 mqdView (mqd + 182UL * 4UL) q.Wptr) then
                q.Faulted <- true
                ctx.Lint("kiq_mqd_wb_fault", $"{q.Name}:wptr", $"KIQ: MQD wptr writeback fault at 0x{mqd + 182UL * 4UL:x} (vmid {mqdView.Vmid})")
    let computeQueues () = queues.Values |> Seq.filter (fun q -> q.Me <> 0) |> Seq.toList
    let isKiq (q: CpQueue) =
        let s = r.[Gc.RLC_CP_SCHEDULERS]
        q.Me <> 0 && q.Me = int ((s >>> 5) &&& 3u) && q.Pipe = int ((s >>> 3) &&& 3u) && q.Queue = int (s &&& 7u)
    let kiqPending () =
        queues.Values |> Seq.exists (fun q ->
            let sz = sizeDwOf q
            q.Me <> 0 && isKiq q && active q && not (halted q) &&
            (not q.Ibs.IsEmpty || (sz >= 16UL && q.Rptr % sz <> q.Wptr % sz)))

    // ---- PM4
    let writeMem (q: CpQueue) (view: VmView) (a: uint64) (data: uint32[]) (oneAddr: bool) =
        if data.Length > 0 && not oneAddr && a > UInt64.MaxValue - uint64 (data.Length * 4 - 1) then
            q.Faulted <- true
            ctx.Lint("cp_write_data_fault", $"{q.Name}:overflow", $"CP {q.Name}: WRITE_DATA address overflow at 0x{a:x} ({data.Length * 4} B, vmid {view.Vmid})")
        // Defense-in-depth: WRITE_DATA currently masks `a` to 4-byte alignment, so the oneAddr branch
        // below is unreachable unless another caller passes an unaligned address.
        elif data.Length > 0 && oneAddr && a > UInt64.MaxValue - 3UL then
            q.Faulted <- true
            ctx.Lint("cp_write_data_fault", $"{q.Name}:one_addr_overflow", $"CP {q.Name}: WRITE_DATA address overflow at 0x{a:x} (4 B, vmid {view.Vmid})")
        else
            let ok =
                if oneAddr then
                    let mutable allOk = true
                    for d in data do
                        if allOk && not (tryWrite32 view a d) then allOk <- false
                    allOk
                else
                    let b = Array.zeroCreate<byte> (data.Length * 4)
                    Buffer.BlockCopy(data, 0, b, 0, b.Length)
                    view.WriteBytes(a, b, 0, b.Length)
            if not ok then
                q.Faulted <- true
                ctx.Lint("cp_write_data_fault", q.Name, $"CP {q.Name}: WRITE_DATA write fault at 0x{a:x} ({data.Length * 4} B, vmid {view.Vmid})")

    /// A type-3 packet with `cnt` = header count (body dwords - 1), complete in buf.
    let exec3 (q: CpQueue) (view: VmView) (buf: uint32[]) (p: int) (n: int) (h: uint32) (cnt: int) (op: uint32) (len: int) : Pm4Step =
        let dw i = buf.[p + i]
        match op with
        | 0x10u -> Ok len                                              // NOP
        | 0x79u | 0x68u | 0x69u | 0x76u ->                            // SET_{UCONFIG,CONFIG,CONTEXT,SH}_REG
            if cnt < 1 then
                q.Faulted <- true
                ctx.Lint("pm4_set_reg", $"{q.Name}:{op:x2}:malformed", $"CP {q.Name}: malformed SET_REG op 0x{op:x2} cnt {cnt} (length {len}), expected cnt >= 1")
                Fault len
            else
                let baseReg, endReg =
                    match op with
                    | 0x68u -> 0x2000, 0x2C00
                    | 0x76u -> 0x2C00, 0x3000
                    | 0x69u -> 0xA000, 0xA400
                    | _ -> 0xC000, 0xC400
                let reg = baseReg + int (dw 1 &&& 0xFFFFu)
                if reg + cnt > endReg then
                    q.Faulted <- true
                    ctx.Lint("pm4_set_reg", $"{q.Name}:{op:x2}:range", $"CP {q.Name}: SET_REG op 0x{op:x2} out of range 0x{reg:x} count {cnt} (end 0x{endReg:x})")
                    Fault len
                else
                    for i in 0 .. cnt - 1 do
                        if op = 0x79u || op = 0x68u then r.Write(reg + i, dw (2 + i))
                        else r.[reg + i] <- dw (2 + i)                         // context/SH state: latched for draws/dispatches
                    Ok len
        | 0x37u ->                                                     // WRITE_DATA
            if cnt < 2 then
                q.Faulted <- true
                ctx.Lint("pm4_write_data", q.Name, $"CP {q.Name}: malformed WRITE_DATA cnt {cnt} (length {len}), expected cnt >= 2")
                Fault len
            else
                let ctl = dw 1
                let dst = (ctl >>> 8) &&& 0xFu
                let oneAddr = ctl &&& (1u <<< 16) <> 0u
                let data = Array.sub buf (p + 4) (cnt - 2)
                match dst with
                | 0u ->
                    let reg = int (dw 2 &&& 0x3FFFFu)
                    data |> Array.iteri (fun i d -> r.Write((if oneAddr then reg else reg + i), d))
                | 8u when q.Me = 0 && view.Vmid = 0 ->
                    // Preemption meta data: the address belongs to the job's
                    // VM (its CSA), not to the ring's VMID 0. Linux emits the
                    // CE payload for every job (gfx_v9_ring_emit_cntxcntl) but
                    // maps the CSA only with MCBP or SR-IOV, so nothing may be
                    // stored unless the job's IB enables preemption.
                    metaWrites.[mc (dw 2 &&& 0xFFFFFFFCu) (dw 3)] <- data
                | 1u | 2u | 5u | 8u -> writeMem q view (mc (dw 2 &&& 0xFFFFFFFCu) (dw 3)) data oneAddr
                | d -> ctx.Lint("pm4_write_data_dst", string d, $"""CP {q.Name}: WRITE_DATA DST_SEL {d} not modelled""")
                Ok len
        | 0x3Cu ->                                                     // WAIT_REG_MEM
            if len < 6 then
                q.Faulted <- true
                ctx.Lint("pm4_wait_reg_mem", q.Name, $"CP {q.Name}: malformed WAIT_REG_MEM length {len}, expected >= 6")
                Fault len
            else
                let ctl = dw 1
                let func = ctl &&& 7u
                let memSpace = (ctl >>> 4) &&& 1u
                let op1 = (ctl >>> 6) &&& 3u
                let refv, mask = dw 4, dw 5
                if op1 = 1u && memSpace = 0u then r.Write(int (dw 2 &&& 0x3FFFFu), refv)
                let valOpt =
                    if memSpace = 1u then
                        let a = mc (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                        if a > UInt64.MaxValue - 3UL then
                            q.Faulted <- true
                            ctx.Lint("cp_wait_fault", $"{q.Name}:wrm:overflow", $"CP {q.Name}: WAIT_REG_MEM address overflow at 0x{a:x} (vmid {view.Vmid})")
                            None
                        else
                            match tryRead32 view a with
                            | Some v -> Some v
                            | None ->
                                q.Faulted <- true
                                ctx.Lint("cp_wait_fault", $"{q.Name}:wrm", $"CP {q.Name}: WAIT_REG_MEM read fault at 0x{a:x} (vmid {view.Vmid})")
                                None
                    elif op1 = 1u then Some (r.Read(int (dw 3 &&& 0x3FFFFu)))
                    else Some (r.Read(int (dw 2 &&& 0x3FFFFu)))
                match valOpt with
                | None -> Fault len
                | Some v ->
                    // the reference is masked too (write-then-wait passes the whole
                    // invalidate request as reference with mask = 1 << vmid)
                    if Cmp.test func (v &&& mask) (refv &&& mask) then Ok len else Wait
        | 0x93u ->                                                     // WAIT_REG_MEM64
            if len <> 9 then
                q.Faulted <- true
                ctx.Lint("pm4_wait_reg_mem64", q.Name, $"CP {q.Name}: malformed WAIT_REG_MEM64 length {len}, expected 9")
                Fault len
            else
                let ctl = dw 1
                let func = ctl &&& 7u
                let space = (ctl >>> 4) &&& 3u
                let operation = (ctl >>> 6) &&& 3u
                if space <> 1u || operation <> 0u || func = 7u then
                    ctx.Lint("pm4_wait_reg_mem64", string ctl, $"CP {q.Name}: unsupported WAIT_REG_MEM64 control 0x{ctl:x}, length {len}")
                    Ok len
                else
                    let a = mc (dw 2 &&& 0xFFFFFFF8u) (dw 3)
                    if a > UInt64.MaxValue - 7UL then
                        q.Faulted <- true
                        ctx.Lint("cp_wait_fault", $"{q.Name}:wrm64:overflow", $"CP {q.Name}: WAIT_REG_MEM64 address overflow at 0x{a:x} (vmid {view.Vmid})")
                        Fault len
                    else
                        match tryRead64 view a with
                        | None ->
                            q.Faulted <- true
                            ctx.Lint("cp_wait_fault", $"{q.Name}:wrm64", $"CP {q.Name}: WAIT_REG_MEM64 read fault at 0x{a:x} (vmid {view.Vmid})")
                            Fault len
                        | Some value ->
                            let reference = mc (dw 4) (dw 5)
                            let mask = mc (dw 6) (dw 7)
                            if Cmp.test func (value &&& mask) reference then Ok len else Wait
        | 0x1Eu ->                                                     // ATOMIC_MEM
            if len <> 9 then
                q.Faulted <- true
                ctx.Lint("pm4_atomic_mem", string len, $"CP {q.Name}: ATOMIC_MEM length {len}, expected 9")
                Fault len
            else
                let ctl = dw 1
                match atomic.Execute(view, ctl &&& 0x3Fu, (ctl >>> 8) &&& 0xFu, buf, p + 2) with
                | AtomicResult.Retry -> Wait
                | AtomicResult.Complete old -> q.AtomicReturn <- old; Ok len
                | AtomicResult.Rejected ->
                    q.Faulted <- true
                    Fault len
        | 0x40u ->                                                     // COPY_DATA
            if len < 6 then
                q.Faulted <- true
                ctx.Lint("pm4_copy_data", q.Name, $"CP {q.Name}: malformed COPY_DATA length {len}, expected >= 6")
                Fault len
            else
                let ctl = dw 1
                let srcSel = ctl &&& 0xFu
                let dstSel = (ctl >>> 8) &&& 0xFu
                let is64 = ctl &&& (1u <<< 16) <> 0u
                let valueOpt =
                    match srcSel with
                    | 0u -> Some (if is64 then mc (r.Read(int (dw 2 &&& 0x3FFFFu))) (r.Read(int (dw 2 &&& 0x3FFFFu) + 1)) else uint64 (r.Read(int (dw 2 &&& 0x3FFFFu))))
                    | 1u | 2u ->
                        let a = mc (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                        if a > UInt64.MaxValue - (if is64 then 7UL else 3UL) then
                            q.Faulted <- true
                            ctx.Lint("cp_copy_data_fault", $"{q.Name}:read:overflow", $"CP {q.Name}: COPY_DATA read address overflow at 0x{a:x} (vmid {view.Vmid})")
                            None
                        else
                            let res = if is64 then tryRead64 view a else tryRead32 view a |> Option.map uint64
                            if res.IsNone then
                                q.Faulted <- true
                                ctx.Lint("cp_copy_data_fault", $"{q.Name}:read", $"CP {q.Name}: COPY_DATA read fault at 0x{a:x} (vmid {view.Vmid})")
                            res
                    | 5u -> Some (if is64 then mc (dw 2) (dw 3) else uint64 (dw 2))
                    | 6u -> Some q.AtomicReturn
                    | 9u -> Some (gpuClock ())
                    | s -> ctx.Lint("pm4_copy_data_src", string s, $"""CP {q.Name}: COPY_DATA SRC_SEL {s} not modelled"""); Some 0UL
                match valueOpt with
                | None -> Fault len
                | Some value ->
                    match dstSel with
                    | 0u ->
                        r.Write(int (dw 4 &&& 0x3FFFFu), uint32 value)
                        if is64 then r.Write(int (dw 4 &&& 0x3FFFFu) + 1, uint32 (value >>> 32))
                        Ok len
                    | 1u | 2u | 5u ->
                        let a = mc (dw 4 &&& 0xFFFFFFFCu) (dw 5)
                        if a > UInt64.MaxValue - (if is64 then 7UL else 3UL) then
                            q.Faulted <- true
                            ctx.Lint("cp_copy_data_fault", $"{q.Name}:write:overflow", $"CP {q.Name}: COPY_DATA write address overflow at 0x{a:x} (vmid {view.Vmid})")
                            Fault len
                        else
                            let ok = if is64 then tryWrite64 view a value else tryWrite32 view a (uint32 value)
                            if not ok then
                                q.Faulted <- true
                                ctx.Lint("cp_copy_data_fault", $"{q.Name}:write", $"CP {q.Name}: COPY_DATA write fault at 0x{a:x} (vmid {view.Vmid})")
                                Fault len
                            else Ok len
                    | d ->
                        ctx.Lint("pm4_copy_data_dst", string d, $"""CP {q.Name}: COPY_DATA DST_SEL {d} not modelled""")
                        Ok len
        | 0x49u ->                                                     // RELEASE_MEM
            if len < 7 then
                q.Faulted <- true
                ctx.Lint("pm4_release_mem", q.Name, $"CP {q.Name}: malformed RELEASE_MEM length {len}, expected >= 7")
                Fault len
            else
                let sel2 = dw 2
                let dataSel = (sel2 >>> 29) &&& 7u
                let intSel = (sel2 >>> 24) &&& 7u
                let a = mc (dw 3 &&& 0xFFFFFFFCu) (dw 4)
                if (dataSel = 2u || dataSel = 3u) && a > UInt64.MaxValue - 7UL then
                    q.Faulted <- true
                    ctx.Lint("cp_release_mem_fault", $"{q.Name}:overflow", $"CP {q.Name}: RELEASE_MEM address overflow at 0x{a:x} (vmid {view.Vmid})")
                else
                    let ok =
                        match dataSel with
                        | 1u -> tryWrite32 view a (dw 5)
                        | 2u -> tryWrite64 view a (mc (dw 5) (dw 6))
                        | 3u -> tryWrite64 view a (gpuClock ())
                        | _ -> true
                    if not ok then
                        q.Faulted <- true
                        ctx.Lint("cp_release_mem_fault", q.Name, $"CP {q.Name}: RELEASE_MEM write fault at 0x{a:x} (vmid {view.Vmid})")
                    elif intSel <> 0u then raiseEop q
                Ok len
        | 0x47u ->                                                     // EVENT_WRITE_EOP
            if len < 6 then
                q.Faulted <- true
                ctx.Lint("pm4_event_write_eop", q.Name, $"CP {q.Name}: malformed EVENT_WRITE_EOP length {len}, expected >= 6")
                Fault len
            else
                let a = mc (dw 2 &&& 0xFFFFFFFCu) (dw 3 &&& 0xFFFFu)
                let dataSel = (dw 3 >>> 29) &&& 7u
                let intSel = (dw 3 >>> 24) &&& 3u
                if (dataSel = 2u || dataSel = 3u) && a > UInt64.MaxValue - 7UL then
                    q.Faulted <- true
                    ctx.Lint("cp_eop_fault", $"{q.Name}:overflow", $"CP {q.Name}: EVENT_WRITE_EOP address overflow at 0x{a:x} (vmid {view.Vmid})")
                else
                    let ok =
                        match dataSel with
                        | 1u -> tryWrite32 view a (dw 4)
                        | 2u -> tryWrite64 view a (mc (dw 4) (dw 5))
                        | 3u -> tryWrite64 view a (gpuClock ())
                        | _ -> true
                    if not ok then
                        q.Faulted <- true
                        ctx.Lint("cp_eop_fault", q.Name, $"CP {q.Name}: EVENT_WRITE_EOP write fault at 0x{a:x} (vmid {view.Vmid})")
                    elif intSel <> 0u then raiseEop q
                Ok len
        | 0x3Fu | 0x33u ->                                             // (COND_)INDIRECT_BUFFER(_CONST)
            // PAL's BuildCondIndirectBuffer uses the same opcode, but has
            // two branch descriptors and no VMID field. Fetch only the
            // selected descriptor, in the current address space.
            let target i vmid chain =
                Ib(mc (dw i &&& 0xFFFFFFFCu) (dw (i + 1) &&& 0xFFFFu),
                   int (dw (i + 2) &&& 0xFFFFFu), vmid, len, chain)
            match len with
            | 4 ->
                let vmid = int ((dw 3 >>> 24) &&& 0xFu)
                if q.Me = 0 && view.Vmid = 0 && dw 3 &&& (1u <<< 21) <> 0u then   // PRE_ENB
                    for KeyValue(a, data) in metaWrites do writeMem q views.[vmid] a data false
                    metaWrites.Clear()
                target 1 vmid (dw 3 &&& (1u <<< 20) <> 0u)
            | 14 ->
                let mode = dw 1 &&& 3u
                let func = (dw 1 >>> 8) &&& 7u
                if (mode <> 1u && mode <> 2u) || func = 7u then
                    ctx.Lint("pm4_cond_ib", string (dw 1), $"CP {q.Name}: invalid conditional IB control 0x{dw 1:x}")
                    Ok len
                else
                    // PAL accepts dword-aligned comparisons, not just qwords.
                    let a = mc (dw 2 &&& 0xFFFFFFFCu) (dw 3)
                    if a > UInt64.MaxValue - 7UL then
                        q.Faulted <- true
                        ctx.Lint("cp_cond_ib_fault", $"{q.Name}:overflow", $"CP {q.Name}: COND_IB address overflow at 0x{a:x} (vmid {view.Vmid})")
                        Fault len
                    else
                        match tryRead64 view a with
                        | None ->
                            q.Faulted <- true
                            ctx.Lint("cp_cond_ib_fault", q.Name, $"CP {q.Name}: COND_IB read fault at 0x{a:x} (vmid {view.Vmid})")
                            Fault len
                        | Some value ->
                            let mask = mc (dw 4) (dw 5)
                            let reference = mc (dw 6) (dw 7)
                            if Cmp.test func (value &&& mask) reference then target 8 view.Vmid false
                            elif mode = 2u then target 11 view.Vmid false
                            else Ok len
            | _ ->
                ctx.Lint("pm4_ib_size", string len, $"CP {q.Name}: invalid IB packet length {len}")
                Ok len
        | 0x20u ->                                                     // SET_PREDICATION
            if len <> 4 then
                q.Faulted <- true
                ctx.Lint("pm4_predication", q.Name, $"CP {q.Name}: malformed SET_PREDICATION length {len}, expected 4")
                Fault len
            else
                let ctl = dw 1
                let kind = (ctl >>> 16) &&& 7u
                if q.Me <> 0 || (kind <> 0u && kind <> 3u && kind <> 4u) || ctl >>> 31 <> 0u then
                    ctx.Lint("pm4_predication", string ctl, $"CP {q.Name}: unsupported SET_PREDICATION control 0x{ctl:x}, length {len}")
                    Ok len
                elif kind = 0u then
                    gfxPredicate <- true
                    Ok len
                else
                    // PAL BuildSetPredication: 40-bit address, Boolean64 (DX12)
                    // or Boolean32 (Vulkan); PRED_BOOL selects nonzero vs zero.
                    let addr = mc (dw 2) (dw 3 &&& 0xFFu)
                    let valOpt =
                        if kind = 3u then tryRead64 view addr |> Option.map (fun v -> v <> 0UL)
                        else tryRead32 view addr |> Option.map (fun v -> v <> 0u)
                    match valOpt with
                    | None ->
                        q.Faulted <- true
                        ctx.Lint("cp_predication_fault", q.Name, $"CP {q.Name}: SET_PREDICATION read fault at 0x{addr:x} (vmid {view.Vmid})")
                        Fault len
                    | Some nonzero ->
                        gfxPredicate <- nonzero = (ctl &&& 0x100u <> 0u)
                        Ok len
        | 0x28u ->                                                     // CONTEXT_CONTROL
            if len < 2 then
                q.Faulted <- true
                ctx.Lint("pm4_context_control", q.Name, $"CP {q.Name}: malformed CONTEXT_CONTROL length {len}, expected >= 2")
                Fault len
            else
                // gfx_v9_ring_emit_cntxcntl loads per-context state on a switch.
                // Never carry the outgoing context's predicate into the next one.
                if q.Me = 0 && dw 1 &&& 0x80000002u = 0x80000002u then gfxPredicate <- true
                Ok len
        | 0x22u ->                                                     // COND_EXEC
            if len < 5 then
                q.Faulted <- true
                ctx.Lint("pm4_cond_exec", q.Name, $"CP {q.Name}: malformed COND_EXEC length {len}, expected >= 5")
                Fault len
            else
                let a = mc (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                let skip = int (dw 4 &&& 0x3FFFu)
                match tryRead32 view a with
                | None ->
                    q.Faulted <- true
                    ctx.Lint("cp_cond_exec_fault", q.Name, $"CP {q.Name}: COND_EXEC read fault at 0x{a:x} (vmid {view.Vmid})")
                    Fault (min (len + skip) n)
                | Some v ->
                    if v <> 0u then Ok len
                    elif len + skip > n then Partial
                    else Ok (len + skip)
        | 0x50u ->                                                     // DMA_DATA
            if len < 7 then
                q.Faulted <- true
                ctx.Lint("pm4_dma_data", q.Name, $"CP {q.Name}: malformed DMA_DATA length {len}, expected >= 7")
                Fault len
            else
                let ctl = dw 1
                let srcSel = (ctl >>> 29) &&& 3u
                let dstSel = (ctl >>> 20) &&& 3u
                let bytes = int (dw 6 &&& 0x1FFFFFu)
                let dst = mc (dw 4) (dw 5)
                // soc15d.h: DST_SEL=3 routes the write through L2. The model
                // has a coherent memory view, as for SRC_SEL=3 below.
                if dstSel <> 0u && dstSel <> 3u then
                    ctx.Lint("pm4_dma_data_dst", string dstSel, $"""CP {q.Name}: DMA_DATA DST_SEL {dstSel} not modelled""")
                    Ok len
                elif bytes > 0 then
                    let src = mc (dw 2) (dw 3)
                    let span = uint64 (bytes - 1)
                    if dst > UInt64.MaxValue - span || ((srcSel = 0u || srcSel = 3u) && src > UInt64.MaxValue - span) then
                        q.Faulted <- true
                        ctx.Lint("cp_dma_data_fault", $"{q.Name}:overflow", $"CP {q.Name}: DMA_DATA address overflow src=0x{src:x} dst=0x{dst:x} ({bytes} B, vmid {view.Vmid})")
                        Fault len
                    else
                        let b = Array.zeroCreate<byte> bytes
                        let ready =
                            match srcSel with
                            | 2u ->
                                let pat = BitConverter.GetBytes(dw 2)
                                for i in 0 .. bytes - 1 do b.[i] <- pat.[i &&& 3]
                                true
                            | 0u | 3u ->
                                if view.ReadBytes(src, b, 0, bytes) then true
                                else
                                    q.Faulted <- true
                                    ctx.Lint("cp_dma_data_fault", $"{q.Name}:read", $"CP {q.Name}: DMA_DATA read fault at 0x{src:x} ({bytes} B, vmid {view.Vmid})")
                                    false
                            | s ->
                                ctx.Lint("pm4_dma_data_src", string s, $"""CP {q.Name}: DMA_DATA SRC_SEL {s} not modelled""")
                                false
                        if ready && not (view.WriteBytes(dst, b, 0, bytes)) then
                            q.Faulted <- true
                            ctx.Lint("cp_dma_data_fault", $"{q.Name}:write", $"CP {q.Name}: DMA_DATA write fault at 0x{dst:x} ({bytes} B, vmid {view.Vmid})")
                        Ok len
                else
                    Ok len
        | 0xA2u ->                                                     // MAP_QUEUES (KIQ)
            if not (isKiq q) || len < 7 then
                q.Faulted <- true
                ctx.Lint("pm4_map_queues", q.Name, $"CP {q.Name}: invalid MAP_QUEUES context/length (kiq={isKiq q}, len={len})")
                Fault len
            else
                let c = dw 1
                let queue = int ((c >>> 13) &&& 7u)
                let pipe = int ((c >>> 16) &&& 3u)
                let me = 1 + int ((c >>> 18) &&& 3u)
                let numQ = int ((c >>> 29) &&& 7u)
                if numQ <> 1 then ctx.Lint("kiq_map_queues", string numQ, $"""KIQ: MAP_QUEUES NUM_QUEUES={numQ} (only 1 modelled)""")
                if not (mapQueue view me pipe queue (int ((dw 2 >>> 2) &&& 0x3FFFFFFu)) (mc (dw 3) (dw 4)) (mc (dw 5) (dw 6))) then
                    q.Faulted <- true
                Ok len
        | 0xA3u ->                                                     // UNMAP_QUEUES (KIQ)
            if not (isKiq q) || len < 6 then
                q.Faulted <- true
                ctx.Lint("pm4_unmap_queues", q.Name, $"CP {q.Name}: invalid UNMAP_QUEUES context/length (kiq={isKiq q}, len={len})")
                Fault len
            else
                let c = dw 1
                let action = c &&& 3u
                let queueSel = (c >>> 4) &&& 3u
                let numQ = int ((c >>> 29) &&& 7u)
                let offsets =
                    [ yield int ((dw 2 >>> 2) &&& 0x3FFFFFFu)
                      if numQ > 1 && action <> 3u then yield int ((dw 3 >>> 2) &&& 0x3FFFFFFu)
                      if numQ > 2 then yield int ((dw 4 >>> 2) &&& 0x3FFFFFFu)
                      if numQ > 3 then yield int ((dw 5 >>> 2) &&& 0x3FFFFFFu) ]
                for cq in computeQueues () do
                    if active cq && not (isKiq cq) then
                        let hit = if queueSel >= 2u then true else List.contains (doorbellOf cq) offsets
                        if hit && action <> 3u then unmapQueue view cq
                Ok len
        | 0xA4u ->                                                     // QUERY_STATUS (KIQ)
            if not (isKiq q) || len < 7 then
                q.Faulted <- true
                ctx.Lint("pm4_query_status", q.Name, $"CP {q.Name}: invalid QUERY_STATUS context/length (kiq={isKiq q}, len={len})")
                Fault len
            else
                let a = mc (dw 3 &&& 0xFFFFFFFCu) (dw 4)
                if a <> 0UL then
                    if a > UInt64.MaxValue - 7UL then
                        q.Faulted <- true
                        ctx.Lint("cp_query_status_fault", $"{q.Name}:overflow", $"CP {q.Name}: QUERY_STATUS address overflow at 0x{a:x} (vmid {view.Vmid})")
                    elif not (tryWrite64 view a (mc (dw 5) (dw 6))) then
                        q.Faulted <- true
                        ctx.Lint("cp_query_status_fault", q.Name, $"CP {q.Name}: QUERY_STATUS write fault at 0x{a:x} (vmid {view.Vmid})")
                Ok len
        | 0x15u | 0x16u ->
            ctx.Lint("pm4_dispatch", q.Name, $"""CP {q.Name}: DISPATCH_{if op = 0x15u then "DIRECT" else "INDIRECT"} not yet connected to the shader engine""")
            Ok len
        // Known packets with no effect the driver can observe here (state
        // setup, cache/sync events: execution is in order and coherent).
        | 0x11u | 0x12u | 0x42u | 0x43u | 0x46u | 0x4Au | 0x58u | 0x8Bu | 0x90u
        | 0xD7u | 0x98u | 0xA0u | 0x80u | 0x81u | 0x83u | 0x84u | 0x85u | 0x86u | 0x88u -> Ok len
        | _ ->
            if unknownOps.Add op then
                ctx.Lint("pm4_opcode", op.ToString("x"), $"""CP {q.Name}: PM4 opcode 0x{op:x2} (header 0x{h:x8}) not modelled; skipped by count""")
            Ok len

    let exec (q: CpQueue) (view: VmView) (buf: uint32[]) (p: int) (n: int) : Pm4Step =
        let h = buf.[p]
        match h >>> 30 with
        | 2u -> Ok 1
        | 0u ->
            let cnt = int ((h >>> 16) &&& 0x3FFFu) + 1
            if 1 + cnt > n then Partial
            else
                let reg = int (h &&& 0xFFFFu)
                for i in 0 .. cnt - 1 do r.Write(reg + i, buf.[p + 1 + i])
                Ok (1 + cnt)
        | 1u ->
            ctx.Lint("pm4_type1", q.Name, $"""CP {q.Name}: type-1 PM4 header 0x{h:x8} (reserved)""")
            Ok 1
        | _ ->
            let cnt = int ((h >>> 16) &&& 0x3FFFu)
            let op = (h >>> 8) &&& 0xFFu
            if op = 0x10u && cnt = 0x3FFF then Ok 1                     // one-dword NOP
            elif cnt + 2 > n then Partial
            elif h &&& 1u <> 0u && q.Me = 0 && not gfxPredicate then Ok (cnt + 2)
            else exec3 q view buf p n h cnt op (cnt + 2)

    let loadIb (q: CpQueue) (addr: uint64) (size: int) (vmid: int) : uint32[] option =
        if size > maxIbDwords then
            q.Faulted <- true
            ctx.Lint("cp_ib_fault", $"{q.Name}:size", $"CP {q.Name}: IB size {size} dw exceeds bound {maxIbDwords} (vmid {vmid})")
            None
        elif size > 0 && addr > UInt64.MaxValue - uint64 (size * 4 - 1) then
            q.Faulted <- true
            ctx.Lint("cp_ib_fault", $"{q.Name}:overflow", $"CP {q.Name}: IB address overflow at 0x{addr:x} ({size} dw, vmid {vmid})")
            None
        else
            let b = Array.zeroCreate<byte> (size * 4)
            if not (views.[vmid].ReadBytes(addr, b, 0, b.Length)) then
                q.Faulted <- true
                ctx.Lint("cp_ib_fault", q.Name, $"CP {q.Name}: IB read fault at 0x{addr:x} ({size} dw, vmid {vmid})")
                None
            else
                let d = Array.zeroCreate<uint32> size
                Buffer.BlockCopy(b, 0, d, 0, b.Length)
                Some d

    // PAL implements loops by chaining back to a conditional IB. Yield
    // between blocks so even a loop waiting for another engine can progress.
    let ibBudget = 4096  // dwords per slice, charging at least 64 per block
    let rec runIbs (q: CpQueue) budget =
        match q.Ibs with
        | [] -> Idle
        | _ when budget <= 0 -> Busy
        | (buf, pos, vmid) :: rest ->
            let mutable p = pos
            let mutable blocked = false
            let mutable pending = rest
            while not blocked && p < buf.Length do
                match exec q views.[vmid] buf p (buf.Length - p) with
                | Ok k -> p <- p + k; packets <- packets + 1L
                | Wait -> blocked <- true
                | Partial -> p <- buf.Length
                | Fault _ ->
                    // Abort cleanly without executing subsequent packets.
                    pending <- []
                    blocked <- false
                    p <- buf.Length
                | Ib (a, sz, _, len, chain) ->
                    // Only a ring packet supplies a VMID. A chained jump
                    // replaces this block; a call returns to the next packet.
                    p <- p + len
                    let resume = not chain && p < buf.Length
                    if sz = 0 then
                        if chain then
                            pending <- rest
                            p <- buf.Length
                    elif resume && rest.Length >= 3 then
                        ctx.Lint("pm4_ib_depth", q.Name, $"CP {q.Name}: IB nesting deeper than the CP supports")
                    else
                        let stack = if resume then (buf, p, vmid) :: rest else rest
                        match loadIb q a sz vmid with
                        | Some d -> pending <- (d, 0, vmid) :: stack
                        | None ->
                            // Abort cleanly without executing zero-filled dwords.
                            pending <- []
                            blocked <- false
                        p <- buf.Length
            if blocked then
                q.Ibs <- (buf, p, vmid) :: rest
                Waiting 2000L
            else
                q.Ibs <- pending
                runIbs q (budget - max 64 (buf.Length - pos))

    /// CP_VMID_RESET.RESET_REQUEST: one bit per VMID whose gfx work is killed.
    let vmidInReset (vmid: int) = r.[Gc.CP_VMID_RESET] &&& (1u <<< vmid) <> 0u

    let runQueue (q: CpQueue) : RunResult =
        let size = sizeDwOf q
        if not (active q) || halted q || size < 16UL then Idle
        elif not (fwReady q) then
            let slot = if q.Me = 0 then (if fwMe.Present then fwPfp else fwMe) else fwMec
            if q.Wptr % size <> q.Rptr % size && slot.ReportMissing() then
                ctx.Lint("engine_without_firmware", slot.Name, $"""CP {q.Name} kicked but {slot.Name} firmware was never loaded""")
            Idle
        else
            let hadIbs = not q.Ibs.IsEmpty
            let pending, ibFault =
                if hadIbs then
                    let prevFault = q.Faulted
                    q.Faulted <- false
                    let res = runIbs q ibBudget
                    let faultedInIb = q.Faulted
                    q.Faulted <- prevFault || faultedInIb
                    res, faultedInIb
                else Idle, false
            if pending <> Idle then pending
            elif hadIbs && ibFault then
                q.Retrying <- false
                Idle
            else
                let rp = q.Rptr % size
                let avail = int ((q.Wptr % size + size - rp) % size)
                if avail = 0 then
                    q.Retrying <- false
                    Idle
                else
                    let view = views.[vmidOf q]
                    let baseA = baseOf q
                    match WrappedRing.fetch view baseA size rp avail with
                    | WrappedRingFetch.Overflow ->
                        q.Faulted <- true
                        q.Retrying <- false
                        ctx.Lint("cp_ring_fault", $"{q.Name}:overflow", $"CP {q.Name}: ring address overflow at 0x{baseA:x} (rp {rp}, {avail} dw)")
                        Idle
                    | WrappedRingFetch.ReadFault faultAddr ->
                        q.Faulted <- true
                        q.Retrying <- false
                        ctx.Lint("cp_ring_fault", q.Name, $"CP {q.Name}: ring read fault at 0x{faultAddr:x}")
                        Idle
                    | WrappedRingFetch.Data buf ->
                        if not q.Retrying then q.Faulted <- false
                        let mutable p = 0
                        let mutable result = Idle
                        let mutable stop = false
                        let mutable retrying = false
                        while not stop && p < avail do
                            match exec q view buf p (avail - p) with
                            | Ok k -> p <- p + k; packets <- packets + 1L
                            | Wait -> result <- Waiting 2000L; stop <- true; retrying <- true
                            | Partial -> stop <- true; retrying <- true
                            | Fault k ->
                                p <- p + k
                                result <- Idle
                                stop <- true
                            | Ib (a, sz, v, len, _) ->
                                p <- p + len
                                if sz = 0 || (q.Me = 0 && vmidInReset v) then
                                    packets <- packets + 1L
                                else
                                match loadIb q a sz v with
                                | Some d ->
                                    let prevFault = q.Faulted
                                    q.Faulted <- false
                                    q.Ibs <- [ (d, 0, v) ]
                                    result <- runIbs q ibBudget
                                    let ibFault = q.Faulted
                                    q.Faulted <- prevFault || ibFault
                                    retrying <- result <> Idle
                                    stop <- retrying || ibFault
                                | None ->
                                    q.Ibs <- []
                                    result <- Idle
                                    stop <- true
                        q.Retrying <- retrying
                        q.Rptr <- (rp + uint64 (min p avail)) % size
                        reportRptr q
                        result

    let run () =
        let mutable res = Idle
        let merge r2 =
            res <-
                match res, r2 with
                | Busy, _ | _, Busy -> Busy
                | Waiting a, Waiting b -> Waiting (min a b)
                | Waiting a, Idle | Idle, Waiting a -> Waiting a
                | _ -> Idle
        merge (runQueue gfxQ)
        for q in computeQueues () do merge (runQueue q)
        if postedDoorbells.Count <> 0 && not (kiqPending ()) then
            for KeyValue(index, value) in postedDoorbells do
                ctx.Lint("unrouted_doorbell", index.ToString("x"), $"doorbell dword 0x{index:x} <- 0x{value:x} has no owner after KIQ drain")
            postedDoorbells.Clear()
        res

    do runner <- Runner(ctx.Clock, run)

    member _.Firmware = [ PspFw.CP_ME, fwMe; PspFw.CP_PFP, fwPfp; PspFw.CP_CE, fwCe; PspFw.CP_MEC, fwMec; PspFw.RLC_G, fwRlc ]
    member _.Packets = packets
    member _.Eops = eops
    member _.GfxFaulted = gfxQ.Faulted
    member _.HqdFaulted(me: int, pipe: int, queue: int) =
        match queues.TryGetValue(Hqd.key me pipe queue) with
        | true, q -> q.Faulted
        | _ -> false
    member _.ShMemConfig(vmid: int) = shMemConfig.[vmid]
    member _.ShMemBases(vmid: int) = shMemBases.[vmid]

    /// A CP doorbell outside the SDMA/IH/VCN ranges. An unowned doorbell
    /// may be posted to an in-flight KIQ mapping; otherwise return false.
    member _.Doorbell(index: int, value: uint64) : bool =
        if doorbellOf gfxQ = index then
            gfxQ.Wptr <- value
            runner.Kick()
            true
        else
            match computeQueues () |> List.tryFind (fun q -> active q && doorbellOf q = index) with
            | Some q ->
                setQueueWptr q value
                runner.Kick()
                true
            | None when kiqPending () ->
                // kgd_gfx_v9_hiq_mqd_load commits MAP_QUEUES without
                // waiting for it. KFD can ring the HIQ before our next
                // clock callback processes the already published KIQ.
                postedDoorbells.[index] <- value
                true
            | None -> false

    override _.Reset() =
        runner.Cancel()
        banks.Clear(); queues.Clear(); postedDoorbells.Clear(); unknownOps.Clear(); metaWrites.Clear()
        gfxQ.Rptr <- 0UL; gfxQ.Wptr <- 0UL; gfxQ.Ibs <- []
        gfxQ.AtomicReturn <- 0UL
        gfxQ.Faulted <- false
        gfxQ.Retrying <- false
        gfxQ.MqdVmid <- 0
        gfxPredicate <- true
        packets <- 0L; eops <- 0L
        System.Array.Clear shMemConfig; System.Array.Clear shMemBases
        for f in [ fwMe; fwPfp; fwCe; fwMec; fwRlc ] do f.Clear()
        // --- identity / config (gfx_v9_0 golden: RAVEN_GB_ADDR_CONFIG_GOLDEN)
        r.Plain(Gc.GB_ADDR_CONFIG, 0x24000042u)
        r.Plain(Gc.CP_IQ_WAIT_TIME1, 0x40404040u)          // gc_9_0_default.h
        r.Plain(Gc.CP_IQ_WAIT_TIME2, 0x40404040u)
        r.Plain(Gc.GB_ADDR_CONFIG_READ, 0x24000042u)
        for a in [ Gc.GRBM_CNTL; Gc.GRBM_GFX_INDEX; Gc.CC_RB_BACKEND_DISABLE; Gc.GC_USER_RB_BACKEND_DISABLE
                   Gc.CC_GC_SHADER_ARRAY_CONFIG; Gc.GC_USER_SHADER_ARRAY_CONFIG; Gc.DB_DEBUG2; Gc.GB_GPU_ID
                   Gc.CB_HW_CONTROL; Gc.CB_HW_CONTROL_3; Gc.CPC_UTCL1_CNTL; Gc.CPF_UTCL1_CNTL; Gc.CPG_UTCL1_CNTL
                   Gc.IA_UTCL1_CNTL; Gc.PA_SC_BINNER_EVENT_CNTL_3; Gc.PA_SC_ENHANCE; Gc.PA_SC_ENHANCE_1
                   Gc.PA_SC_LINE_STIPPLE_STATE; Gc.PA_SC_MODE_CNTL_1; Gc.RMI_UTCL1_CNTL2; Gc.TD_CNTL; Gc.TA_CNTL_AUX
                   Gc.TCP_CHAN_STEER_HI; Gc.TCP_CHAN_STEER_LO; Gc.VGT_CACHE_INVALIDATION; Gc.VGT_GS_MAX_WAVE_ID
                   Gc.WD_UTCL1_CNTL; Gc.CP_MEC1_F32_INT_DIS; Gc.CP_MEC2_F32_INT_DIS; Gc.CP_DEBUG; Gc.CP_SD_CNTL
                   Gc.GRBM_CAM_INDEX; Gc.GRBM_CAM_DATA; Gc.RLC_GPM_UTCL1_CNTL_0; Gc.RLC_GPM_UTCL1_CNTL_1
                   Gc.RLC_GPM_UTCL1_CNTL_2; Gc.RLC_PREWALKER_UTCL1_CNTL; Gc.RLC_SPM_UTCL1_CNTL
                   Gc.SCRATCH_REG0; Gc.SCRATCH_REG1; Gc.SCRATCH_REG2; Gc.SCRATCH_REG3; Gc.VGT_INDEX_TYPE
                   Gc.CP_COHER_CNTL; Gc.SPI_WCL_PIPE_PERCENT_GFX; Gc.SPI_WCL_PIPE_PERCENT_CS0
                   Gc.SPI_WCL_PIPE_PERCENT_CS1; Gc.SPI_WCL_PIPE_PERCENT_CS2; Gc.SPI_WCL_PIPE_PERCENT_CS3
                   Gc.SPI_GDBG_TRAP_CONFIG; Gc.SPI_GDBG_TRAP_MASK; Gc.SPI_GDBG_TRAP_DATA0; Gc.SPI_GDBG_TRAP_DATA1
                   Gc.GDS_COMPUTE_MAX_WAVE_ID; Gc.CP_MEM_SLP_CNTL; Gc.CPC_INT_CNTL; Gc.CPC_INT_STATUS ] do
            r.Claim a
        for v in 0 .. 15 do
            for a in [ Gc.GDS_VMID0_BASE + 2 * v; Gc.GDS_VMID0_SIZE + 2 * v; Gc.GDS_GWS_VMID0 + v; Gc.GDS_OA_VMID0 + v ] do r.Claim a
        // GRBM status: idle unless a queue has work pending
        let qBusy (q: CpQueue) =
            let sz = sizeDwOf q
            not q.Ibs.IsEmpty || (sz >= 16UL && q.Rptr % sz <> q.Wptr % sz)
        let busy () =
            qBusy gfxQ || computeQueues () |> List.exists (fun q -> active q && qBusy q)
        r.OnRead(Gc.GRBM_STATUS, fun _ -> if busy () then 0xA0003028u else 0x00003028u)
        for a in [ Gc.GRBM_STATUS2; Gc.GRBM_STATUS_SE0; Gc.GRBM_STATUS_SE1; Gc.CP_STAT; Gc.CP_BUSY_STAT
                   Gc.CP_CPF_STATUS; Gc.CP_CPC_STATUS; Gc.RLC_STAT; Gc.RLC_GPM_STAT; Gc.GRBM_SOFT_RESET ] do r.Plain(a, 0u)
        // Read only by the job-timeout state dump (gc_reg_list_9, gc_cp_reg_list_9): stall, UTCL1
        // fault, instruction pointer, second-ring and IB status. They read 0;
        // the dump therefore does not name the IB a hung queue is executing.
        for a in [
                   Gc.CP_CE_HEADER_DUMP; Gc.CP_CE_IB1_BASE_HI; Gc.CP_CE_IB1_BASE_LO; Gc.CP_CE_IB1_BUFSZ;
                   Gc.CP_CE_IB1_CMD_BUFSZ; Gc.CP_CE_IB2_BASE_HI; Gc.CP_CE_IB2_BASE_LO; Gc.CP_CE_IB2_BUFSZ;
                   Gc.CP_CE_IB2_CMD_BUFSZ; Gc.CP_CE_INSTR_PNTR; Gc.CP_CPC_BUSY_STAT; Gc.CP_CPC_STALLED_STAT1;
                   Gc.CP_CPF_BUSY_STAT; Gc.CP_CPF_STALLED_STAT1; Gc.CPC_UTCL1_STATUS; Gc.CPF_UTCL1_STATUS;
                   Gc.CP_GFX_ERROR; Gc.CPG_UTCL1_STATUS; Gc.CP_HQD_GFX_STATUS; Gc.CP_IB1_BASE_HI;
                   Gc.CP_IB1_BASE_LO; Gc.CP_IB1_BUFSZ; Gc.CP_IB1_CMD_BUFSZ; Gc.CP_IB2_BASE_HI;
                   Gc.CP_IB2_BASE_LO; Gc.CP_IB2_BUFSZ; Gc.CP_IB2_CMD_BUFSZ; Gc.CP_MEC1_INSTR_PNTR;
                   Gc.CP_MEC2_INSTR_PNTR; Gc.CP_MEC_ME1_HEADER_DUMP; Gc.CP_MEC_ME2_HEADER_DUMP;
                   Gc.CP_ME_HEADER_DUMP; Gc.CP_ME_INSTR_PNTR; Gc.CP_PFP_HEADER_DUMP; Gc.CP_PFP_INSTR_PNTR;
                   Gc.CP_RB1_BASE; Gc.CP_RB1_RPTR; Gc.CP_RB1_WPTR; Gc.CP_RB2_BASE; Gc.CP_RB2_WPTR;
                   Gc.CP_STALLED_STAT1; Gc.CP_STALLED_STAT2; Gc.GDS_PROTECTION_FAULT;
                   Gc.GDS_VM_PROTECTION_FAULT; Gc.GRBM_STATUS_SE2; Gc.GRBM_STATUS_SE3; Gc.IA_UTCL1_STATUS;
                   Gc.PA_CL_CNTL_STATUS; Gc.RLC_UTCL1_STATUS; Gc.RMI_UTCL1_STATUS; Gc.SQC_DCACHE_UTCL1_STATUS;
                   Gc.SQC_ICACHE_UTCL1_STATUS; Gc.SQ_UTCL1_STATUS; Gc.TCP_UTCL1_STATUS; Gc.WD_UTCL1_STATUS ] do r.Plain(a, 0u)
        r.Plain(Gc.GRBM_GFX_CNTL, 0u)
        // SQ_CMD kills waves (gfx_v9_0_ring_soft_recovery); none run here.
        r.Plain(Gc.SQ_CMD, 0u)
        // Per-VMID reset (gfx_v9_0_reset_kgq): abort the gfx IB the VMID is
        // executing, even one blocked on a wait, and skip its later IBs until
        // the driver clears the request. The ring continues after the IB.
        r.Plain(Gc.CP_VMID_RESET, 0u)
        r.OnWrite(Gc.CP_VMID_RESET, fun a v ->
            r.[a] <- v
            match gfxQ.Ibs with
            | (_, _, vmid) :: _ when vmidInReset vmid ->
                ctx.Log($"CP: CP_VMID_RESET 0x{v:x} aborts the gfx IB of VMID {vmid}")
                gfxQ.Ibs <- []
                gfxQ.Retrying <- false
                gfxPredicate <- true
                metaWrites.Clear()
                runner.Kick()
            | _ -> ())
        // --- RLC
        r.Plain(Gc.RLC_CNTL, 0u)
        r.Plain(Gc.RLC_SAFE_MODE, 0u)
        r.OnWrite(Gc.RLC_SAFE_MODE, fun a v -> r.[a] <- v &&& ~~~1u)     // CMD acknowledged at once
        r.Plain(Gc.RLC_SERDES_CU_MASTER_BUSY, 0u)
        r.Plain(Gc.RLC_SERDES_NONCU_MASTER_BUSY, 0u)
        r.OnWrite(Gc.RLC_CAPTURE_GPU_CLOCK_COUNT, fun a v ->
            r.[a] <- v
            let c = gpuClock ()
            r.[Gc.RLC_GPU_CLOCK_COUNT_LSB] <- uint32 c
            r.[Gc.RLC_GPU_CLOCK_COUNT_MSB] <- uint32 (c >>> 32))
        r.Claim Gc.RLC_GPU_CLOCK_COUNT_LSB
        r.Claim Gc.RLC_GPU_CLOCK_COUNT_MSB
        for a in Gc.RLC_CNTL .. Gc.RLC_CNTL + 0xCF do
            if a <> Gc.RLC_SAFE_MODE && a <> Gc.RLC_CAPTURE_GPU_CLOCK_COUNT then r.Claim a   // RLC state: storage
        r.OnWrite(Gc.RLC_GPM_UCODE_DATA, fun a v -> r.[a] <- v; fwRlc.Load())
        r.Claim Gc.RLC_GPM_UCODE_ADDR
        // --- CP direct-load ports (fw_load_type=0)
        r.OnWrite(Gc.CP_PFP_UCODE_DATA, fun a v -> r.[a] <- v; fwPfp.Load())
        r.OnWrite(Gc.CP_ME_RAM_DATA, fun a v -> r.[a] <- v; fwMe.Load())
        r.OnWrite(Gc.CP_CE_UCODE_DATA, fun a v -> r.[a] <- v; fwCe.Load())
        r.OnWrite(Gc.CP_MEC_ME1_UCODE_DATA, fun a v -> r.[a] <- v; fwMec.Load())
        r.OnWrite(Gc.CP_MEC_ME2_UCODE_DATA, fun a v -> r.[a] <- v)
        for a in [ Gc.CP_PFP_UCODE_ADDR; Gc.CP_ME_RAM_WADDR; Gc.CP_CE_UCODE_ADDR; Gc.CP_MEC_ME1_UCODE_ADDR
                   Gc.CP_MEC_ME2_UCODE_ADDR; Gc.CP_CPC_IC_BASE_LO; Gc.CP_CPC_IC_BASE_HI; Gc.CP_CPC_IC_BASE_CNTL ] do r.Claim a
        // --- CP gfx ring 0
        r.Plain(Gc.CP_ME_CNTL, (1u <<< 24) ||| (1u <<< 26) ||| (1u <<< 28))
        r.OnWrite(Gc.CP_ME_CNTL, fun a v -> r.[a] <- v; runner.Kick())
        r.Plain(Gc.CP_MEC_CNTL, (1u <<< 28) ||| (1u <<< 30))
        r.OnWrite(Gc.CP_MEC_CNTL, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Gc.CP_RB0_BASE, fun a v -> r.[a] <- v; gfxQ.Rptr <- 0UL; gfxQ.Ibs <- []; gfxQ.AtomicReturn <- 0UL; gfxQ.Faulted <- false; gfxQ.Retrying <- false; gfxPredicate <- true)
        r.OnRead(Gc.CP_RB0_RPTR, fun _ -> uint32 gfxQ.Rptr)
        r.OnWrite(Gc.CP_RB0_WPTR, fun a v ->
            r.[a] <- v
            gfxQ.Wptr <- (gfxQ.Wptr &&& 0xFFFFFFFF00000000UL) ||| uint64 v
            runner.Kick())
        r.OnWrite(Gc.CP_RB0_WPTR_HI, fun a v -> r.[a] <- v; gfxQ.Wptr <- (gfxQ.Wptr &&& 0xFFFFFFFFUL) ||| (uint64 v <<< 32))
        for a in [ Gc.CP_RB0_BASE_HI; Gc.CP_RB0_CNTL; Gc.CP_RB0_RPTR_ADDR; Gc.CP_RB0_RPTR_ADDR_HI
                   Gc.CP_RB_WPTR_POLL_ADDR_LO; Gc.CP_RB_WPTR_POLL_ADDR_HI; Gc.CP_RB_WPTR_POLL_CNTL; Gc.CP_RB_WPTR_DELAY
                   Gc.CP_RB_VMID; Gc.CP_RB_DOORBELL_CONTROL; Gc.CP_RB_DOORBELL_RANGE_LOWER; Gc.CP_RB_DOORBELL_RANGE_UPPER
                   Gc.CP_MEC_DOORBELL_RANGE_LOWER; Gc.CP_MEC_DOORBELL_RANGE_UPPER; Gc.CP_MAX_CONTEXT; Gc.CP_DEVICE_ID
                   Gc.CP_INT_CNTL_RING0; Gc.CP_INT_STATUS_RING0; Gc.CP_PQ_WPTR_POLL_CNTL; Gc.CP_PQ_STATUS
                   Gc.CP_VMID_PREEMPT; Gc.RLC_CP_SCHEDULERS; Gc.SPI_COMPUTE_QUEUE_RESET ] do r.Claim a
        for p in 0 .. 3 do
            r.Claim(Gc.CP_ME1_PIPE0_INT_CNTL + p)
            r.Claim(Gc.CP_ME2_PIPE0_INT_CNTL + p)
        // --- HQD registers, banked by GRBM_GFX_CNTL (me, pipe, queue)
        for a in Hqd.first .. Hqd.last do
            r.OnRead(a, fun a ->
                let me, pipe, queue, _ = sel ()
                (bank me pipe queue).[Hqd.idx a])
            r.OnWrite(a, fun a v ->
                let me, pipe, queue, _ = sel ()
                let b = bank me pipe queue
                let q = queueOf me pipe queue
                b.[Hqd.idx a] <- v
                if a = Gc.CP_HQD_ACTIVE && v &&& 1u <> 0u then
                    q.Rptr <- uint64 b.[Hqd.idx Gc.CP_HQD_PQ_RPTR]
                    q.Wptr <- mc b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_LO] b.[Hqd.idx Gc.CP_HQD_PQ_WPTR_HI]
                    q.AtomicReturn <- 0UL
                    q.Faulted <- false
                    q.Retrying <- false
                    q.MqdVmid <- 0
                    q.Ibs <- []
                    ctx.Log($"""CP: HQD {q.Name} activated by MMIO, ring 0x{baseOf q:x} ({sizeDwOf q} dw) doorbell 0x{doorbellOf q:x}""")
                    runner.Kick()
                elif a = Gc.CP_HQD_DEQUEUE_REQUEST && v &&& 7u <> 0u && b.[Hqd.idx Gc.CP_HQD_ACTIVE] &&& 1u <> 0u then
                    unmapQueue views.[q.MqdVmid] q
                elif a = Gc.CP_HQD_PQ_RPTR then q.Rptr <- uint64 v
                elif a = Gc.CP_HQD_PQ_WPTR_LO then q.Wptr <- (q.Wptr &&& 0xFFFFFFFF00000000UL) ||| uint64 v
                elif a = Gc.CP_HQD_PQ_WPTR_HI then q.Wptr <- (q.Wptr &&& 0xFFFFFFFFUL) ||| (uint64 v <<< 32))
        r.OnRead(Gc.CP_HQD_PQ_RPTR, fun _ ->
            let me, pipe, queue, _ = sel ()
            let q = queueOf me pipe queue
            if active q then uint32 q.Rptr else (bank me pipe queue).[Hqd.idx Gc.CP_HQD_PQ_RPTR])
        // --- SH_MEM apertures, banked by GRBM_GFX_CNTL.VMID
        r.OnRead(Gc.SH_MEM_CONFIG, fun _ -> let _, _, _, v = sel () in shMemConfig.[v])
        r.OnWrite(Gc.SH_MEM_CONFIG, fun _ x -> let _, _, _, v = sel () in shMemConfig.[v] <- x)
        r.OnRead(Gc.SH_MEM_BASES, fun _ -> let _, _, _, v = sel () in shMemBases.[v])
        r.OnWrite(Gc.SH_MEM_BASES, fun _ x -> let _, _, _, v = sel () in shMemBases.[v] <- x)
