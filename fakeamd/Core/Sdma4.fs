/// SDMA 4.1 (Raven: one instance, gfx queue only; no page queue on 4.1.x).
/// The F32 micro-engine is modelled at its packet interface
/// (vega10_sdma_pkt_open.h): it fetches the gfx ring through the MMHUB with
/// RB_VMID, executes linear and pitched copies, atomics, writes, fills, fences,
/// traps, polls, SRBM writes, PTE-PDE packets and IBs, writes the byte rptr back, and posts
/// TRAP IVs (client SDMA0, src 224) when SDMA0_CNTL.TRAP_ENABLE is set.
/// Source: amdgpu/sdma_v4_0.c, include/vega10_sdma_pkt_open.h.
namespace FakeAmd

open System
open FakeAmd.RavenRegs

type private SdmaStep =
    | Done of int
    | Block
    | Incomplete
    | Fault of int
    | Indirect of addr: uint64 * sizeDw: int * vmid: int * len: int

type Sdma4(ctx: Ctx, gmc: Gmc9, ih: Ih4) =
    inherit IpBlock(ctx, SDMA0)
    /// In sdma0_4_2_offset.h (which sdma_v4_0.c uses) but not sdma0_4_1.
    let phase2Quantum = Sdma0.SDMA0_UCODE_ADDR + 0x4F
    let r = ctx.Regs
    let views = Array.init 16 (fun v -> VmView(gmc.Mm, gmc.Mem, v))
    let fw = FwSlot "SDMA0"
    let atomic = TcAtomic(ctx)
    let mutable rptr = 0UL          // bytes
    let mutable wptr = 0UL          // bytes
    let mutable ib : (uint32[] * int * int) option = None   // dwords, pos, vmid
    let mutable executed = 0L
    let mutable traps = 0L
    let mutable faulted = false
    let mutable retrying = false
    let unknownOps = Collections.Generic.HashSet<uint32>()
    let maxIbDwords = 0x40000 // 1 MiB sanity bound for INDIRECT fetches (parity with Navi22).
    let mutable runner : Runner = Unchecked.defaultof<_>

    let rbCntl () = r.[Sdma0.SDMA0_GFX_RB_CNTL]
    let rbEnabled () = rbCntl () &&& 1u <> 0u
    let rbSizeBytes () =
        // Require ring size in [64 B, 4 MiB] (parity with Navi22 SDMA min 64 B / 4 MiB sanity bound).
        let bits = int ((rbCntl () >>> 1) &&& 0x1Fu)
        if bits < 4 || bits > 20 then 0UL else 4UL <<< bits
    let rbVmid () = int ((rbCntl () >>> 24) &&& 0xFu)
    let rbBase () = (uint64 r.[Sdma0.SDMA0_GFX_RB_BASE] <<< 8) ||| (uint64 r.[Sdma0.SDMA0_GFX_RB_BASE_HI] <<< 40)
    let halted () = r.[Sdma0.SDMA0_F32_CNTL] &&& 1u <> 0u
    let ibEnabled () = r.[Sdma0.SDMA0_GFX_IB_CNTL] &&& 1u <> 0u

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

    let writeRptr () =
        r.[Sdma0.SDMA0_GFX_RB_RPTR] <- uint32 rptr
        r.[Sdma0.SDMA0_GFX_RB_RPTR_HI] <- uint32 (rptr >>> 32)
        if rbCntl () &&& (1u <<< 12) <> 0u then
            let a = uint64 (r.[Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO] &&& 0xFFFFFFFCu) ||| (uint64 r.[Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI] <<< 32)
            if a <> 0UL then
                if a > UInt64.MaxValue - 7UL then
                    faulted <- true
                    ctx.Lint("sdma_rptr_fault", $"{rbVmid ()}:overflow", $"SDMA0: RPTR writeback address overflow at 0x{a:x}")
                elif not (tryWrite64 views.[rbVmid ()] a rptr) then
                    faulted <- true
                    ctx.Lint("sdma_rptr_fault", $"{rbVmid ()}", $"SDMA0: RPTR writeback fault at 0x{a:x}")

    let mc lo hi = uint64 lo ||| (uint64 hi <<< 32)

    // One page of staging for the single SDMA queue. A broadcast reads
    // each chunk once and writes both destinations before fetching more.
    let copyBuffer = Array.zeroCreate<byte> 4096
    let copyBytes (view: VmView) src dst count broadcast dst2 : Result<unit, string * uint64> =
        let mutable off = 0
        let mutable err : (string * uint64) option = None
        while err.IsNone && off < count do
            let k = min copyBuffer.Length (count - off)
            let s = src + uint64 off
            let d = dst + uint64 off
            let d2 = dst2 + uint64 off
            if not (view.ReadBytes(s, copyBuffer, 0, k)) then err <- Some ("read", s)
            elif not (view.WriteBytes(d, copyBuffer, 0, k)) then err <- Some ("write", d)
            elif broadcast && not (view.WriteBytes(d2, copyBuffer, 0, k)) then err <- Some ("write", d2)
            off <- off + k
        match err with
        | None -> Ok ()
        | Some e -> Error e

    // SDMA_PKT_COPY_LINEAR_SUBWIN: coordinates are in elements; both
    // pitches and all three extents are encoded as element counts minus one.
    let copySubwindow (view: VmView) (buf: uint32[]) p =
        let dw i = buf.[p + i]
        let shift = int (dw 0 >>> 29)
        let x v = uint64 (v &&& 0x3FFFu)
        let y v = uint64 ((v >>> 16) &&& 0x3FFFu)
        let z v = uint64 (v &&& 0x7FFu)
        let addOk (a: uint64) (b: uint64) = a <= UInt64.MaxValue - b
        let surface i =
            let xy, zp = dw (i + 2), dw (i + 3)
            let baseAddr = mc (dw i) (dw (i + 1))
            let pitch = (uint64 (zp >>> 13) + 1UL) <<< shift
            let slice = (uint64 (dw (i + 4) &&& 0xFFFFFFFu) + 1UL) <<< shift
            let xOff = x xy <<< shift
            let yVal = y xy
            let zVal = z zp
            if pitch > 0UL && yVal > UInt64.MaxValue / pitch then None
            elif slice > 0UL && zVal > UInt64.MaxValue / slice then None
            else
                let yOff = yVal * pitch
                let zOff = zVal * slice
                if not (addOk baseAddr xOff) then None
                else
                    let o1 = baseAddr + xOff
                    if not (addOk o1 yOff) then None
                    else
                        let o2 = o1 + yOff
                        if not (addOk o2 zOff) then None
                        else Some struct (o2 + zOff, pitch, slice)
        let rangeOk (origin: uint64) (pitch: uint64) (slice: uint64) (depth: int) (height: int) (rowSpan: uint64) =
            let maxLayer = uint64 (depth - 1)
            let maxRow = uint64 (height - 1)
            if (slice > 0UL && maxLayer > UInt64.MaxValue / slice) ||
               (pitch > 0UL && maxRow > UInt64.MaxValue / pitch) then false
            else
                let layerSpan = maxLayer * slice
                let rowStepSpan = maxRow * pitch
                if not (addOk origin layerSpan) then false
                else
                    let o1 = origin + layerSpan
                    if not (addOk o1 rowStepSpan) then false
                    else addOk (o1 + rowStepSpan) rowSpan
        match surface 1, surface 6 with
        | Some struct (src, srcPitch, srcSlice), Some struct (dst, dstPitch, dstSlice) ->
            let rowBytes = int ((x (dw 11) + 1UL) <<< shift)
            let rowSpan = if rowBytes > 0 then uint64 (rowBytes - 1) else 0UL
            let height, depth = int (y (dw 11) + 1UL), int (z (dw 12) + 1UL)
            let srcOk = rangeOk src srcPitch srcSlice depth height rowSpan
            let dstOk = rangeOk dst dstPitch dstSlice depth height rowSpan
            if not srcOk || not dstOk then
                let badVa = if not srcOk then src else dst
                faulted <- true
                ctx.Lint("sdma_copy_fault", $"{view.Vmid}:subwin_overflow", $"SDMA0: subwindow copy address overflow at 0x{badVa:x} (vmid {view.Vmid})")
            else
                let mutable layer = 0
                let mutable err : (string * uint64) option = None
                while err.IsNone && layer < depth do
                    let srcBase = src + uint64 layer * srcSlice
                    let dstBase = dst + uint64 layer * dstSlice
                    let mutable row = 0
                    while err.IsNone && row < height do
                        match copyBytes view (srcBase + uint64 row * srcPitch) (dstBase + uint64 row * dstPitch) rowBytes false 0UL with
                        | Ok () -> ()
                        | Error e -> err <- Some e
                        row <- row + 1
                    layer <- layer + 1
                match err with
                | None -> ()
                | Some (op, va) ->
                    faulted <- true
                    ctx.Lint("sdma_copy_fault", $"{view.Vmid}:subwin_{op}", $"SDMA0: subwindow copy {op} fault at 0x{va:x} (vmid {view.Vmid})")
        | _ ->
            faulted <- true
            ctx.Lint("sdma_copy_fault", $"{view.Vmid}:subwin_overflow", $"SDMA0: subwindow copy address overflow (vmid {view.Vmid})")

    /// Execute one packet at buf.[p..]; `n` dwords are available.
    let exec (view: VmView) (buf: uint32[]) (p: int) (n: int) : SdmaStep =
        let h = buf.[p]
        let op = h &&& 0xFFu
        let sub = (h >>> 8) &&& 0xFFu
        let need k = if k > n then Incomplete else Done k
        let dw i = buf.[p + i]
        match op with
        | 0u -> // NOP (burst count in [29:16])
            need (1 + int ((h >>> 16) &&& 0x3FFFu))
        | 1u when sub = 0u -> // COPY_LINEAR / COPY_BROADCAST_LINEAR
            let broadcast = h &&& (1u <<< 27) <> 0u
            match need (if broadcast then 9 else 7) with
            | Done len ->
                if h &&& 0x50000u <> 0u || dw 2 &&& (if broadcast then 0x03030300u else 0x03030000u) <> 0u then
                    ctx.Lint("sdma_copy", "", "SDMA0: encrypted or byte-swapped linear copy not modelled")
                else
                    let count = int (dw 1 &&& 0x3FFFFFu) + 1
                    let src = mc (dw 3) (dw 4)
                    let dst = mc (dw 5) (dw 6)
                    let dst2 = if broadcast then mc (dw 7) (dw 8) else 0UL
                    let span = uint64 (count - 1)
                    if src > UInt64.MaxValue - span || dst > UInt64.MaxValue - span || (broadcast && dst2 > UInt64.MaxValue - span) then
                        faulted <- true
                        ctx.Lint("sdma_copy_fault", $"{view.Vmid}:linear_overflow", $"SDMA0: linear copy address overflow (src=0x{src:x} dst=0x{dst:x} dst2=0x{dst2:x} len={count}, vmid {view.Vmid})")
                    else
                        match copyBytes view src dst count broadcast dst2 with
                        | Ok () -> ()
                        | Error (op, va) ->
                            faulted <- true
                            ctx.Lint("sdma_copy_fault", $"{view.Vmid}:linear_{op}", $"SDMA0: linear copy {op} fault at 0x{va:x} (src=0x{src:x} dst=0x{dst:x} len={count}, vmid {view.Vmid})")
                Done len
            | s -> s
        | 1u when sub = 4u -> // COPY_LINEAR_SUB_WIND
            match need 13 with
            | Done _ ->
                if h &&& (1u <<< 18) <> 0u || dw 12 &&& 0x03030000u <> 0u || (h >>> 29) > 4u then
                    ctx.Lint("sdma_subwindow", "", "SDMA0: encrypted, byte-swapped or invalid element size subwindow")
                else
                    copySubwindow view buf p
                Done 13
            | s -> s
        | 2u -> // WRITE_LINEAR
            if n < 4 then Incomplete
            else
                let count = int (dw 3 &&& 0xFFFFFu) + 1
                match need (4 + count) with
                | Done len ->
                    let dst = mc (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                    let bytes = uint64 count * 4UL
                    if dst > UInt64.MaxValue - (bytes - 1UL) then
                        faulted <- true
                        ctx.Lint("sdma_write_fault", $"{view.Vmid}:overflow", $"SDMA0: WRITE_LINEAR address overflow at 0x{dst:x} ({bytes} B, vmid {view.Vmid})")
                    else
                        let b = Array.zeroCreate<byte> (count * 4)
                        Buffer.BlockCopy(buf, (p + 4) * 4, b, 0, count * 4)
                        if not (view.WriteBytes(dst, b, 0, b.Length)) then
                            faulted <- true
                            ctx.Lint("sdma_write_fault", $"{view.Vmid}:write", $"SDMA0: WRITE_LINEAR write fault at 0x{dst:x} ({b.Length} B, vmid {view.Vmid})")
                    Done len
                | s -> s
        | 4u -> // INDIRECT
            match need 6 with
            | Done _ -> Indirect(mc (dw 1 &&& 0xFFFFFFE0u) (dw 2), int (dw 3 &&& 0xFFFFFu), int ((h >>> 16) &&& 0xFu), 6)
            | s -> s
        | 5u -> // FENCE
            match need 4 with
            | Done _ ->
                let a = mc (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                if a > UInt64.MaxValue - 3UL then
                    faulted <- true
                    ctx.Lint("sdma_fence_fault", $"{view.Vmid}:overflow", $"SDMA0: FENCE address overflow at 0x{a:x} (vmid {view.Vmid})")
                elif not (tryWrite32 view a (dw 3)) then
                    faulted <- true
                    ctx.Lint("sdma_fence_fault", $"{view.Vmid}", $"SDMA0: FENCE write fault at 0x{a:x} (vmid {view.Vmid})")
                Done 4
            | s -> s
        | 6u -> // TRAP
            match need 2 with
            | Done _ ->
                if r.[Sdma0.SDMA0_CNTL] &&& 1u <> 0u then
                    traps <- traps + 1L
                    ih.Post(Iv.make IhClient.SDMA0 224 0)
                Done 2
            | s -> s
        | 8u -> // POLL_REGMEM
            match need 6 with
            | Done _ ->
                let func = (h >>> 28) &&& 7u
                let memPoll = h &&& 0x80000000u <> 0u
                let hdpFlush = h &&& (1u <<< 26) <> 0u
                let refv, mask = dw 3, dw 4
                if hdpFlush && not memPoll then r.Write(int (dw 2 >>> 2), refv)
                let valOpt =
                    if memPoll then
                        let a = mc (dw 1 &&& 0xFFFFFFFCu) (dw 2)
                        if a > UInt64.MaxValue - 3UL then
                            faulted <- true
                            ctx.Lint("sdma_poll_fault", $"{view.Vmid}:overflow", $"SDMA0: POLL_REGMEM address overflow at 0x{a:x} (vmid {view.Vmid})")
                            None
                        else
                            match tryRead32 view a with
                            | Some v -> Some v
                            | None ->
                                faulted <- true
                                ctx.Lint("sdma_poll_fault", $"{view.Vmid}", $"SDMA0: POLL_REGMEM read fault at 0x{a:x} (vmid {view.Vmid})")
                                None
                    else Some (r.Read(int (dw 1 >>> 2)))
                match valOpt with
                | None -> Fault 6
                | Some v -> if Cmp.test func (v &&& mask) (refv &&& mask) then Done 6 else Block
            | s -> s
        | 10u -> // ATOMIC
            match need 8 with
            | Done _ when h &&& (1u <<< 18) <> 0u ->
                ctx.Lint("sdma_atomic", "tmz", "SDMA0: encrypted atomic not modelled")
                Done 8
            | Done _ ->
                match atomic.Execute(view, h >>> 25, (h >>> 16) &&& 1u, buf, p + 1) with
                | AtomicResult.Retry -> Block
                | AtomicResult.Complete _ -> Done 8
                | AtomicResult.Rejected ->
                    faulted <- true
                    Fault 8
            | s -> s
        | 11u when sub = 0u -> // CONST_FILL: count is bytes minus one, even for dword fills
            match need 5 with
            | Done _ ->
                let dst = mc (dw 1) (dw 2)
                let count = int (dw 4 &&& 0x3FFFFFu) + 1
                let size = 1 <<< int (h >>> 30)
                if size > 4 || h &&& 0x30000u <> 0u || (dst ||| uint64 count) &&& uint64 (size - 1) <> 0UL then
                    ctx.Lint("sdma_fill", "", "SDMA0: unsupported or misaligned constant fill")
                elif dst > UInt64.MaxValue - uint64 (count - 1) then
                    faulted <- true
                    ctx.Lint("sdma_fill_fault", $"{view.Vmid}:overflow", $"SDMA0: CONST_FILL address overflow at 0x{dst:x} ({count} B, vmid {view.Vmid})")
                else
                    let data = dw 3
                    for i in 0 .. min count copyBuffer.Length - 1 do
                        copyBuffer.[i] <- byte (data >>> (8 * (i &&& (size - 1))))
                    let mutable pos = 0
                    while pos < count do
                        let n = min copyBuffer.Length (count - pos)
                        if view.WriteBytes(dst + uint64 pos, copyBuffer, 0, n) then pos <- pos + n
                        else
                            faulted <- true
                            ctx.Lint("sdma_fill_fault", $"{view.Vmid}", $"SDMA0: CONST_FILL write fault at 0x{dst + uint64 pos:x} ({n} B, vmid {view.Vmid})")
                            pos <- count
                Done 5
            | s -> s
        | 12u when sub = 0u -> // PTEPDE GEN
            match need 10 with
            | Done _ ->
                let pe = mc (dw 1) (dw 2)
                let flags = mc (dw 3) (dw 4)
                let addr = mc (dw 5) (dw 6)
                let incr = mc (dw 7) (dw 8)
                let count = int (dw 9 &&& 0x7FFFFu) + 1
                let span = uint64 count * 8UL
                if (pe &&& 7UL) <> 0UL || pe > UInt64.MaxValue - (span - 1UL) then
                    faulted <- true
                    ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:gen_overflow", $"SDMA0: PTEPDE GEN invalid/overflow pe=0x{pe:x} count={count} (vmid {view.Vmid})")
                elif incr <> 0UL && uint64 (count - 1) > (UInt64.MaxValue - addr) / incr then
                    faulted <- true
                    ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:gen_addr_overflow", $"SDMA0: PTEPDE GEN addr overflow addr=0x{addr:x} incr=0x{incr:x} count={count} (vmid {view.Vmid})")
                else
                    let mutable ok = true
                    let mutable i = 0
                    while ok && i < count do
                        if not (tryWrite64 view (pe + uint64 (8 * i)) ((addr + uint64 i * incr) ||| flags)) then
                            faulted <- true
                            ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:gen", $"SDMA0: PTEPDE GEN write fault at 0x{pe + uint64 (8 * i):x} (vmid {view.Vmid})")
                            ok <- false
                        i <- i + 1
                Done 10
            | s -> s
        | 12u when sub = 1u -> // PTEPDE COPY: src, dst, mask, count
            match need 8 with
            | Done _ ->
                let src = mc (dw 1) (dw 2)
                let dst = mc (dw 3) (dw 4)
                let mask = mc (dw 5) (dw 6)
                let count = int (dw 7 &&& 0x7FFFFu) + 1
                let span = uint64 count * 8UL
                if (src &&& 7UL) <> 0UL || (dst &&& 7UL) <> 0UL ||
                   src > UInt64.MaxValue - (span - 1UL) || dst > UInt64.MaxValue - (span - 1UL) then
                    faulted <- true
                    ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:copy_overflow", $"SDMA0: PTEPDE COPY invalid/overflow src=0x{src:x} dst=0x{dst:x} count={count} (vmid {view.Vmid})")
                else
                    let mutable ok = true
                    let mutable i = 0
                    while ok && i < count do
                        let o = uint64 (8 * i)
                        match tryRead64 view (src + o) with
                        | None ->
                            faulted <- true
                            ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:copy_rd", $"SDMA0: PTEPDE COPY read fault at 0x{src + o:x} (vmid {view.Vmid})")
                            ok <- false
                        | Some v ->
                            if not (tryWrite64 view (dst + o) (v &&& mask)) then
                                faulted <- true
                                ctx.Lint("sdma_ptepde_fault", $"{view.Vmid}:copy_wr", $"SDMA0: PTEPDE COPY write fault at 0x{dst + o:x} (vmid {view.Vmid})")
                                ok <- false
                        i <- i + 1
                Done 8
            | s -> s
        | 13u -> // TIMESTAMP (SET 3, GET 3, GET_GLOBAL 3)
            match need 3 with
            | Done _ ->
                if sub = 0u then
                    ()
                elif sub = 1u || sub = 2u then
                    let a = mc (dw 1 &&& 0xFFFFFFF8u) (dw 2)
                    if a > UInt64.MaxValue - 7UL then
                        faulted <- true
                        ctx.Lint("sdma_timestamp_fault", $"{view.Vmid}:overflow", $"SDMA0: TIMESTAMP address overflow at 0x{a:x} (vmid {view.Vmid})")
                    elif not (tryWrite64 view a (uint64 (ctx.Clock.NowNs() / 10L))) then
                        faulted <- true
                        ctx.Lint("sdma_timestamp_fault", $"{view.Vmid}", $"SDMA0: TIMESTAMP write fault at 0x{a:x} (vmid {view.Vmid})")
                else
                    faulted <- true
                    ctx.Lint("sdma_timestamp_fault", $"{view.Vmid}:subop_{sub}", $"SDMA0: unsupported TIMESTAMP subop {sub} (vmid {view.Vmid})")
                Done 3
            | s -> s
        | 14u -> // SRBM_WRITE
            match need 3 with
            | Done _ -> r.Write(int (dw 1 &&& 0x3FFFFu), dw 2); Done 3
            | s -> s
        | 16u -> need 1 // DUMMY_TRAP
        | _ ->
            if unknownOps.Add h then ctx.Lint("sdma_packet", h.ToString("x"), $"""SDMA0: unsupported packet header 0x{h:x8} (skipped one dword)""")
            Done 1

    let fetchRing () : uint32[] option =
        let size = rbSizeBytes ()
        let rp = rptr % size
        let wp = wptr % size
        if rp &&& 3UL <> 0UL then
            ctx.Lint("sdma_ring_fault", $"{rbVmid ()}:align", $"SDMA0: unaligned ring rptr 0x{rp:x} (vmid {rbVmid ()})")
            None
        elif wp &&& 3UL <> 0UL then
            ctx.Lint("sdma_ring_fault", $"{rbVmid ()}:wptr_align", $"SDMA0: unaligned ring wptr 0x{wp:x} (vmid {rbVmid ()})")
            None
        else
            let avail = int ((wp + size - rp) % size / 4UL)
            if avail = 0 then Some [||]
            else
                let view = views.[rbVmid ()]
                let baseA = rbBase ()
                // up to two contiguous pieces
                let first = min avail (int ((size - rp) / 4UL))
                let firstOverflow = baseA > UInt64.MaxValue - rp || baseA + rp > UInt64.MaxValue - uint64 (first * 4 - 1)
                let wrapOverflow = avail > first && baseA > UInt64.MaxValue - uint64 ((avail - first) * 4 - 1)
                if firstOverflow || wrapOverflow then
                    ctx.Lint("sdma_ring_fault", $"{rbVmid ()}:overflow", $"SDMA0: ring address overflow at 0x{baseA:x} (rp 0x{rp:x}, {avail} dw)")
                    None
                else
                    let tmp = Array.zeroCreate<byte> (avail * 4)
                    let firstOk = view.ReadBytes(baseA + rp, tmp, 0, first * 4)
                    let wrapOk = not firstOk || avail <= first || view.ReadBytes(baseA, tmp, first * 4, (avail - first) * 4)
                    if not firstOk || not wrapOk then
                        let faultAddr = if not firstOk then baseA + rp else baseA
                        ctx.Lint("sdma_ring_fault", $"{rbVmid ()}:read", $"SDMA0: ring read fault at 0x{faultAddr:x}")
                        None
                    else
                        let buf = Array.zeroCreate<uint32> avail
                        Buffer.BlockCopy(tmp, 0, buf, 0, tmp.Length)
                        Some buf

    /// Run the current IB to completion or to a block.
    let runIb () =
        match ib with
        | None -> true
        | Some (buf, pos, vmid) ->
            let mutable p = pos
            let mutable blocked = false
            while not blocked && p < buf.Length do
                match exec views.[vmid] buf p (buf.Length - p) with
                | Done k -> p <- p + k; executed <- executed + 1L
                | Block -> blocked <- true
                | Incomplete -> p <- buf.Length
                | Fault _ -> blocked <- false; p <- buf.Length
                | Indirect _ -> ctx.Lint("sdma_nested_ib", "", "SDMA0: INDIRECT inside an IB (ignored)"); p <- p + 6
            if blocked then
                ib <- Some (buf, p, vmid)
                false
            else
                ib <- None
                true

    let run () =
        let size = rbSizeBytes ()
        if not (rbEnabled ()) || halted () || size < 64UL then Idle
        elif not fw.Present then
            if fw.ReportMissing() then ctx.Lint("engine_without_firmware", "sdma0", "SDMA0 ring enabled and kicked but no SDMA firmware was loaded (PSP or UCODE_DATA)")
            Idle
        elif not (runIb ()) then Waiting 2000L
        else
            match fetchRing () with
            | None ->
                faulted <- true
                Idle
            | Some [||] ->
                retrying <- false
                Idle
            | Some buf ->
                if not retrying then faulted <- false
                let mutable p = 0
                let mutable result = Idle
                let mutable stop = false
                let mutable nextRetry = false
                while not stop && p < buf.Length do
                    match exec views.[rbVmid ()] buf p (buf.Length - p) with
                    | Done k -> p <- p + k; executed <- executed + 1L
                    | Block -> result <- Waiting 2000L; stop <- true; nextRetry <- true
                    | Incomplete -> stop <- true; nextRetry <- true
                    | Fault k -> p <- p + k; result <- Idle; stop <- true
                    | Indirect (a, sz, vmid, len) ->
                        p <- p + len
                        if ibEnabled () && sz > 0 then
                            let bytes = uint64 sz * 4UL
                            if sz > maxIbDwords then
                                faulted <- true
                                ctx.Lint("sdma_ib_fault", $"{vmid}:size", $"SDMA0: IB size {sz} dwords exceeds bound (vmid {vmid})")
                            elif a > UInt64.MaxValue - (bytes - 1UL) then
                                faulted <- true
                                ctx.Lint("sdma_ib_fault", $"{vmid}:overflow", $"SDMA0: IB address overflow at 0x{a:x} ({sz} dw, vmid {vmid})")
                            else
                                let b = Array.zeroCreate<byte> (sz * 4)
                                if views.[vmid].ReadBytes(a, b, 0, b.Length) then
                                    let d = Array.zeroCreate<uint32> sz
                                    Buffer.BlockCopy(b, 0, d, 0, b.Length)
                                    ib <- Some (d, 0, vmid)
                                    let prevFault = faulted
                                    if not (runIb ()) then
                                        result <- Waiting 2000L
                                        stop <- true
                                        nextRetry <- true
                                    elif not prevFault && faulted then
                                        result <- Idle
                                        stop <- true
                                else
                                    faulted <- true
                                    ctx.Lint("sdma_ib_fault", $"{vmid}", $"SDMA0: IB read fault at 0x{a:x} ({sz} dw, vmid {vmid})")
                retrying <- nextRetry
                let rMod = rptr % size
                rptr <- (rMod + uint64 (p * 4)) % size
                writeRptr ()
                result

    do runner <- Runner(ctx.Clock, run)

    member _.Firmware = fw
    member _.Executed = executed
    member _.Traps = traps
    member _.Faulted = faulted
    /// Doorbell (BIF_SDMA0_DOORBELL_RANGE): 64-bit wptr in bytes.
    member _.Doorbell(index: int, value: uint64) =
        let off = int ((r.[Sdma0.SDMA0_GFX_DOORBELL_OFFSET] >>> 2) &&& 0x3FFFFFFu)
        if r.[Sdma0.SDMA0_GFX_DOORBELL] &&& (1u <<< 28) <> 0u && index = off then
            wptr <- value
            r.[Sdma0.SDMA0_GFX_RB_WPTR] <- uint32 value
            r.[Sdma0.SDMA0_GFX_RB_WPTR_HI] <- uint32 (value >>> 32)
            runner.Kick()
        else ctx.Lint("sdma_doorbell", index.ToString("x"), $"""SDMA0: doorbell dword 0x{index:x} with GFX_DOORBELL {if r.[Sdma0.SDMA0_GFX_DOORBELL] &&& (1u <<< 28) <> 0u then "enabled" else "disabled"}, offset 0x{off:x}""")

    override _.Reset() =
        runner.Cancel()
        rptr <- 0UL; wptr <- 0UL; ib <- None; faulted <- false; retrying <- false; fw.Clear()
        for a in Sdma0.SDMA0_UCODE_ADDR .. Sdma0.SDMA0_UCODE_ADDR + 0x1FF do r.Claim a
        r.Plain(Sdma0.SDMA0_POWER_CNTL, 0x4003C050u)
        r.Plain(Sdma0.SDMA0_F32_CNTL, 1u)                    // halted until the driver starts it
        r.OnWrite(Sdma0.SDMA0_F32_CNTL, fun a v -> r.[a] <- v; if v &&& 1u = 0u then runner.Kick())
        r.OnRead(Sdma0.SDMA0_STATUS_REG, fun _ ->
            let size = rbSizeBytes ()
            let idle = ib.IsNone && (size < 64UL || rptr % size = wptr % size)
            if idle then 0x46DEE567u else 0x46DEE566u)       // reset value of an idle SDMA (IDLE bit0)
        r.OnWrite(Sdma0.SDMA0_UCODE_DATA, fun a v -> r.[a] <- v; fw.Load())
        r.OnWrite(Sdma0.SDMA0_GFX_RB_BASE, fun a v -> r.[a] <- v; rptr <- 0UL; faulted <- false; retrying <- false)
        r.OnWrite(Sdma0.SDMA0_GFX_RB_RPTR, fun a v ->
            r.[a] <- v
            if r.[Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u <> 0u then rptr <- (rptr &&& 0xFFFFFFFF00000000UL) ||| uint64 v)
        r.OnWrite(Sdma0.SDMA0_GFX_RB_RPTR_HI, fun a v ->
            r.[a] <- v
            if r.[Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u <> 0u then rptr <- (rptr &&& 0xFFFFFFFFUL) ||| (uint64 v <<< 32))
        r.OnWrite(Sdma0.SDMA0_GFX_RB_WPTR, fun a v ->
            r.[a] <- v
            wptr <- (wptr &&& 0xFFFFFFFF00000000UL) ||| uint64 v
            if r.[Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE] &&& 1u = 0u then runner.Kick())
        r.OnWrite(Sdma0.SDMA0_GFX_RB_WPTR_HI, fun a v -> r.[a] <- v; wptr <- (wptr &&& 0xFFFFFFFFUL) ||| (uint64 v <<< 32))
        r.OnWrite(Sdma0.SDMA0_GFX_RB_CNTL, fun a v -> r.[a] <- v; if v &&& 1u <> 0u then runner.Kick())
        for a in [ Sdma0.SDMA0_CNTL; Sdma0.SDMA0_CLK_CTRL; Sdma0.SDMA0_CHICKEN_BITS; Sdma0.SDMA0_GB_ADDR_CONFIG
                   Sdma0.SDMA0_GB_ADDR_CONFIG_READ; Sdma0.SDMA0_SEM_WAIT_FAIL_TIMER_CNTL; Sdma0.SDMA0_PHASE0_QUANTUM
                   Sdma0.SDMA0_PHASE1_QUANTUM; phase2Quantum; Sdma0.SDMA0_UTCL1_CNTL
                   Sdma0.SDMA0_UTCL1_WATERMK; Sdma0.SDMA0_UTCL1_TIMEOUT; Sdma0.SDMA0_UTCL1_PAGE
                   Sdma0.SDMA0_GFX_RB_WPTR_POLL_CNTL; Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI; Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO
                   Sdma0.SDMA0_GFX_IB_CNTL; Sdma0.SDMA0_GFX_DOORBELL; Sdma0.SDMA0_GFX_DOORBELL_OFFSET
                   Sdma0.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI; Sdma0.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO
                   Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE; Sdma0.SDMA0_GFX_CONTEXT_STATUS
                   Sdma0.SDMA0_RLC0_RB_WPTR_POLL_CNTL; Sdma0.SDMA0_RLC0_IB_CNTL
                   Sdma0.SDMA0_RLC1_RB_WPTR_POLL_CNTL; Sdma0.SDMA0_RLC1_IB_CNTL ] do
            r.Claim a
        r.[Sdma0.SDMA0_GFX_IB_CNTL] <- 0x100u
