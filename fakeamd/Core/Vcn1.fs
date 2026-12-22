/// VCN 1.0 + JPEG 1.0 (Raven/Picasso): power-gating FSM, the VCPU (boot,
/// idle, LMI clean status), the decode ring (RBC, PACKET0 + GPCOM VCPU
/// commands), the two encode rings and the JPEG ring (JRBC, PACKETJ).  The
/// codec engines themselves are not modelled: decode/encode session messages
/// are accepted and completed, which is what amdgpu's ring and IB tests
/// observe.  Rings are fetched through the MMHUB.  IVs: client VCN (0x10),
/// src 124 dec, 119/120 enc0/1, 126 jpeg.
/// Sources: amdgpu/vcn_v1_0.c, jpeg_v1_0.c, amdgpu_vcn.[ch], amdgpu_jpeg.c,
/// spec_gfx_sdma_vcn.txt section C.
namespace FakeAmd

open System
open FakeAmd.RavenRegs

type Vcn1(ctx: Ctx, gmc: Gmc9, ih: Ih4) =
    inherit IpBlock(ctx, VCN)
    let r = ctx.Regs
    let views = Array.init 16 (fun v -> VmView(gmc.Mm, gmc.Mem, v))
    let fw = FwSlot "VCN"
    let mutable runner : Runner = Unchecked.defaultof<_>
    let mutable decPos = 0          // dec ring read position, dwords
    let mutable encRptr = [| 0u; 0u |]
    let mutable jpegRptr = 0u
    let mutable fences = 0L
    let mutable msgs = 0L
    let unknown = Collections.Generic.HashSet<string>()
    let maxIbDwords = 0x40000 // 1 MiB sanity bound (matches Navi22.maxIbDwords)
    let maxEncRingDwords = 0x100000u // 4 MiB sanity bound (parity with Gfx9/Sdma4/Navi22 ring bounds)
    let tmp4 = Array.zeroCreate<byte> 4
    let tryWrite32 (view: VmView) (va: uint64) (v: uint32) =
        BitConverter.TryWriteBytes(Span(tmp4), v) |> ignore
        view.WriteBytes(va, tmp4, 0, 4)
    let mc (lo: uint32) (hi: uint32) = uint64 lo ||| (uint64 hi <<< 32)
    let lint key detail = if unknown.Add key then ctx.Lint("vcn", key, detail)

    let vcpuRunning () =
        r.[Vcn.UVD_VCPU_CNTL] &&& 0x200u <> 0u && r.[Vcn.UVD_SOFT_RESET] &&& 8u = 0u
    let trap src = ih.Post(Iv.make IhClient.VCN src 0)

    // ---------------------------------------------------------------- decode (RBC)
    /// A VCPU command (UVD_GPCOM_VCPU_CMD = cmd << 1).  `inIb`: a command in
    /// an IB with DATA0/1 = message address is a decoder message.
    let vcpuCmd (inIb: bool) (v: uint32) : bool =
        let d0, d1 = r.[Vcn.UVD_GPCOM_VCPU_DATA0], r.[Vcn.UVD_GPCOM_VCPU_DATA1]
        match v >>> 1 with
        | 0u when inIb ->
            msgs <- msgs + 1L                  // decode message (create/destroy/decode): accepted
            true
        | 0u ->
            let a = mc d0 (d1 &&& 0xFFu)
            if tryWrite32 views.[0] a r.[Vcn.UVD_CONTEXT_ID] then
                fences <- fences + 1L
            else
                ctx.Lint("vcn_dec_fence_fault", "dec", $"VCN dec: fence write fault at 0x{a:x}")
            true
        | 1u -> trap 124; true
        | 4u -> r.Write(int (d0 >>> 2), d1); true
        | 6u -> (r.Read(int (d0 >>> 2)) &&& r.[Vcn.UVD_GP_SCRATCH8]) = d1
        | 0xAu | 0xBu -> true
        | c -> lint ($"""vcpu_cmd_{c:x}""") ($"""VCN dec: VCPU command 0x{c:x} not modelled"""); true

    /// Run PACKET0 pairs from buf; returns dwords consumed and whether blocked.
    let rec runPacket0 (inIb: bool) (vmid: int) (buf: uint32[]) : int * bool =
        let mutable p = 0
        let mutable blocked = false
        while not blocked && p + 1 < buf.Length do
            let h = buf.[p]
            let cnt = int ((h >>> 16) &&& 0x3FFFu) + 1
            if h >>> 30 <> 0u then
                lint ($"""dec_hdr_{h >>> 30:x}""") ($"""VCN dec: packet type {h >>> 30} (header 0x{h:x8}) not modelled""")
                p <- p + 1
            elif p + 1 + cnt > buf.Length then p <- buf.Length
            else
                let reg = int (h &&& 0xFFFFu)
                let mutable i = 0
                while not blocked && i < cnt do
                    let v = buf.[p + 1 + i]
                    let a = reg + i
                    if a = Vcn.UVD_GPCOM_VCPU_CMD then
                        if not (vcpuCmd inIb v) then blocked <- true
                    elif a = Vcn.UVD_RBC_IB_SIZE then
                        r.[a] <- v
                        let ib = mc r.[Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH]
                        let ibVmid = int (r.[Vcn.UVD_LMI_RBC_IB_VMID] &&& 0xFu)
                        if v = 0u then ()
                        elif inIb then
                            ctx.Lint("vcn_nested_ib", $"{ibVmid}", $"VCN dec: nested IB inside IB at 0x{ib:x} (vmid {ibVmid}, ignored)")
                        elif v > uint32 maxIbDwords then
                            ctx.Lint("vcn_ib_size", $"{ibVmid}", $"VCN dec: invalid IB size {v} dw at 0x{ib:x} (vmid {ibVmid}, max {maxIbDwords})")
                        elif ib > UInt64.MaxValue - uint64 (int v * 4 - 1) then
                            ctx.Lint("vcn_ib_fault", $"{ibVmid}:overflow", $"VCN dec: IB address overflow at 0x{ib:x} ({v} dw, vmid {ibVmid})")
                        else
                            let ibDw = int v
                            let raw = Array.zeroCreate<byte> (ibDw * 4)
                            if not (views.[ibVmid].ReadBytes(ib, raw, 0, raw.Length)) then
                                ctx.Lint("vcn_ib_fault", $"{ibVmid}", $"VCN dec: IB read fault at 0x{ib:x} ({ibDw} dw, vmid {ibVmid})")
                            else
                                let ibBuf = Array.zeroCreate<uint32> ibDw
                                Buffer.BlockCopy(raw, 0, ibBuf, 0, raw.Length)
                                let _, b = runPacket0 true ibVmid ibBuf
                                if b then lint "dec_ib_wait" "VCN dec: REG_READ_COND_WAIT inside an IB never satisfied (dropped)"
                    elif a = 0 || a = Vcn.UVD_NO_OP then ()
                    else r.Write(a, v)
                    if not blocked then i <- i + 1
                if not blocked then p <- p + 1 + cnt
        ignore vmid
        p, blocked

    let decRun () =
        let cntl = r.[Vcn.UVD_RBC_RB_CNTL]
        if cntl &&& (1u <<< 16) <> 0u || not (vcpuRunning ()) then Idle
        else
            let shift = cntl &&& 0x1Fu
            if shift >= 25u then
                ctx.Lint("vcn_dec_rb_size", $"{shift}", $"VCN dec: invalid ring size shift {shift} (UVD_RBC_RB_CNTL=0x{cntl:x})")
                Idle
            else
                let sizeDw = max 16 ((1 <<< int shift) / 4)
                let rp = int (r.[Vcn.UVD_RBC_RB_RPTR] % uint32 sizeDw)
                let wp = int (r.[Vcn.UVD_RBC_RB_WPTR] % uint32 sizeDw)
                if rp = wp then Idle
                else
                    let n = (wp - rp + sizeDw) % sizeDw
                    let baseA = mc r.[Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH]
                    let first = min n (sizeDw - rp)
                    let rpOff = uint64 rp * 4UL
                    let firstOverflow = baseA > UInt64.MaxValue - rpOff || baseA + rpOff > UInt64.MaxValue - uint64 (first * 4 - 1)
                    let wrapOverflow = n > first && baseA > UInt64.MaxValue - uint64 ((n - first) * 4 - 1)
                    if firstOverflow || wrapOverflow then
                        ctx.Lint("vcn_dec_ring_fault", "dec:overflow", $"VCN dec: ring address overflow at 0x{baseA:x} (rp {rp}, {n} dw)")
                        Idle
                    else
                        let raw = Array.zeroCreate<byte> (n * 4)
                        let firstOk = views.[0].ReadBytes(baseA + rpOff, raw, 0, first * 4)
                        let wrapOk = not firstOk || n <= first || views.[0].ReadBytes(baseA, raw, first * 4, (n - first) * 4)
                        if not firstOk || not wrapOk then
                            let faultAddr = if not firstOk then baseA + rpOff else baseA
                            ctx.Lint("vcn_dec_ring_fault", "dec", $"VCN dec: ring read fault at 0x{faultAddr:x} ({n} dw)")
                            Idle
                        else
                            let buf = Array.zeroCreate<uint32> n
                            Buffer.BlockCopy(raw, 0, buf, 0, raw.Length)
                            let used, blocked = runPacket0 false 0 buf
                            r.[Vcn.UVD_RBC_RB_RPTR] <- uint32 ((rp + used) % sizeDw)
                            if blocked then Waiting 10000L else Idle

    // ---------------------------------------------------------------- encode rings
    let encRegs i =
        if i = 0 then Vcn.UVD_RB_BASE_LO, Vcn.UVD_RB_BASE_HI, Vcn.UVD_RB_SIZE, Vcn.UVD_RB_RPTR, Vcn.UVD_RB_WPTR
        else Vcn.UVD_RB_BASE_LO2, Vcn.UVD_RB_BASE_HI2, Vcn.UVD_RB_SIZE2, Vcn.UVD_RB_RPTR2, Vcn.UVD_RB_WPTR2

    let encRun (i: int) =
        let lo, hi, sz, rpR, wpR = encRegs i
        let rawSize = r.[sz]
        if not (vcpuRunning ()) || rawSize = 0u then Idle
        elif rawSize > maxEncRingDwords then
            ctx.Lint("vcn_enc_rb_size", $"enc{i}", $"VCN enc{i}: invalid ring size {rawSize} dw (max {maxEncRingDwords})")
            Idle
        else
            let size = int rawSize
            let baseA = mc r.[lo] r.[hi]
            let tmp = Array.zeroCreate<byte> 4
            let mutable faulted = false
            let mutable rp = int (r.[rpR] % uint32 size)
            let wp = int (r.[wpR] % uint32 size)
            let tryRd (k: uint32) =
                let off = (uint64 rp + uint64 k) % uint64 size * 4UL
                if baseA > UInt64.MaxValue - off || baseA + off > UInt64.MaxValue - 3UL then
                    ctx.Lint("vcn_enc_ring_fault", $"enc{i}:overflow", $"VCN enc{i}: ring address overflow at 0x{baseA:x} (off 0x{off:x})")
                    faulted <- true
                    None
                else
                    let addr = baseA + off
                    if views.[0].ReadBytes(addr, tmp, 0, 4) then
                        Some (BitConverter.ToUInt32(tmp, 0))
                    else
                        ctx.Lint("vcn_enc_ring_fault", $"enc{i}", $"VCN enc{i}: ring read fault at 0x{addr:x}")
                        faulted <- true
                        None
            let mutable res = Idle
            let mutable stop = false
            // Pre-check the active ring span [rp, wp) for 64-bit wraparound overflow before any
            // ReadBytes call, matching decRun/jpegRun so multi-dword commands cannot emit partial
            // VM faults or normal read-fault lints before detecting overflow.
            if rp <> wp then
                let span = if wp >= rp then wp - rp else size - rp + wp
                let first = min span (size - rp)
                let rpOff = uint64 rp * 4UL
                let firstOverflow = baseA > UInt64.MaxValue - rpOff || baseA + rpOff > UInt64.MaxValue - uint64 (first * 4 - 1)
                let wrapOverflow = span > first && baseA > UInt64.MaxValue - uint64 ((span - first) * 4 - 1)
                if firstOverflow || wrapOverflow then
                    ctx.Lint("vcn_enc_ring_fault", $"enc{i}:overflow", $"VCN enc{i}: ring address overflow at 0x{baseA:x} (rp {rp}, {span} dw)")
                    stop <- true
            while not stop && rp <> wp do
                let avail = if wp >= rp then wp - rp else size - rp + wp
                match tryRd 0u with
                | None -> stop <- true
                | Some cmd ->
                    let len =
                        match cmd with
                        | 0u | 1u | 4u -> 1
                        | 2u -> 5
                        | 3u -> 4
                        | 0xBu -> 3
                        | 0xCu -> 4
                        | c -> lint ($"""enc_cmd_{c:x}""") ($"""VCN enc{i}: command 0x{c:x} not modelled"""); 1
                    if len > avail then stop <- true
                    else
                        let args = Array.zeroCreate<uint32> len
                        args.[0] <- cmd
                        let mutable k = 1
                        while not faulted && k < len do
                            match tryRd (uint32 k) with
                            | Some v -> args.[k] <- v; k <- k + 1
                            | None -> stop <- true
                        if not faulted then
                            let mutable ok = true
                            match cmd with
                            | 2u -> msgs <- msgs + 1L          // session IB (create/destroy/encode): accepted
                            | 3u ->
                                let a = mc args.[1] args.[2]
                                if a > UInt64.MaxValue - 3UL then
                                    ctx.Lint("vcn_enc_fence_fault", $"enc{i}:overflow", $"VCN enc{i}: fence address overflow at 0x{a:x}")
                                elif tryWrite32 views.[0] a args.[3] then
                                    fences <- fences + 1L
                                else
                                    ctx.Lint("vcn_enc_fence_fault", $"enc{i}", $"VCN enc{i}: fence write fault at 0x{a:x}")
                            | 4u -> trap (if i = 0 then 119 else 120)
                            | 0xBu -> r.Write(int (args.[1] >>> 2), args.[2])
                            | 0xCu -> ok <- (r.Read(int (args.[1] >>> 2)) &&& args.[2]) = args.[3]
                            | _ -> ()
                            if ok then rp <- int ((uint32 rp + uint32 len) % uint32 size)
                            else
                                res <- Waiting 10000L
                                stop <- true
            r.[rpR] <- uint32 rp
            res

    // ---------------------------------------------------------------- JPEG (JRBC)
    let jpegWrite (reg: int) (v: uint32) (inIb: bool) =
        let target = if reg = 0 then int (r.[Vcn.UVD_JRBC_EXTERNAL_REG_BASE] >>> 2) else reg
        if target = Vcn.UVD_JPEG_GPCOM_CMD then
            r.[target] <- v
            if v = 8u then
                let a = mc r.[Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_HIGH]
                if a > UInt64.MaxValue - 3UL then
                    ctx.Lint("vcn_jpeg_fence_fault", "jpeg:overflow", $"JPEG: fence address overflow at 0x{a:x}")
                elif tryWrite32 views.[0] a r.[Vcn.UVD_JPEG_GPCOM_DATA0] then
                    fences <- fences + 1L
                else
                    ctx.Lint("vcn_jpeg_fence_fault", "jpeg", $"JPEG: fence write fault at 0x{a:x}")
        elif target = Vcn.UVD_JRBC_RB_RPTR && not inIb then jpegRptr <- v
        elif target = 0xFEF then ()               // byte 0x3fbc after a fence: unidentified, no observable effect
        else r.Write(target, v)

    let rec runPacketJ (inIb: bool) (vmid: int) (buf: uint32[]) : int * bool =
        let mutable p = 0
        let mutable blocked = false
        while not blocked && p + 1 < buf.Length do
            let h = buf.[p]
            let v = buf.[p + 1]
            let typ = h >>> 28
            let cond = (h >>> 24) &&& 0xFu
            let reg = int (h &&& 0x3FFFFu)
            match typ with
            | 0u ->
                if reg = Vcn.UVD_JRBC_IB_SIZE then
                    r.[reg] <- v
                    let ib = mc r.[Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_HIGH]
                    let ibVmid = int (r.[Vcn.UVD_LMI_JPEG_VMID] &&& 0xFu)
                    if v = 0u then
                        r.[Vcn.UVD_JRBC_STATUS] <- r.[Vcn.UVD_JRBC_STATUS] ||| 2u     // IB_JOB_DONE
                    elif inIb then
                        ctx.Lint("vcn_jpeg_nested_ib", $"{ibVmid}", $"JPEG: nested IB inside IB at 0x{ib:x} (vmid {ibVmid}, ignored)")
                    elif v > uint32 maxIbDwords then
                        ctx.Lint("vcn_jpeg_ib_size", $"{ibVmid}", $"JPEG: invalid IB size {v} dw at 0x{ib:x} (vmid {ibVmid}, max {maxIbDwords})")
                    elif ib > UInt64.MaxValue - uint64 (int v * 4 - 1) then
                        ctx.Lint("vcn_jpeg_ib_fault", $"{ibVmid}:overflow", $"JPEG: IB address overflow at 0x{ib:x} ({v} dw, vmid {ibVmid})")
                    else
                        let ibDw = int v
                        let raw = Array.zeroCreate<byte> (ibDw * 4)
                        if not (views.[ibVmid].ReadBytes(ib, raw, 0, raw.Length)) then
                            ctx.Lint("vcn_jpeg_ib_fault", $"{ibVmid}", $"JPEG: IB read fault at 0x{ib:x} ({ibDw} dw, vmid {ibVmid})")
                        else
                            let ibBuf = Array.zeroCreate<uint32> ibDw
                            Buffer.BlockCopy(raw, 0, ibBuf, 0, raw.Length)
                            let _, b = runPacketJ true ibVmid ibBuf
                            if b then lint "jpeg_ib_wait" "JPEG: conditional wait inside an IB never satisfied (dropped)"
                            r.[Vcn.UVD_JRBC_STATUS] <- r.[Vcn.UVD_JRBC_STATUS] ||| 2u     // IB_JOB_DONE
                else jpegWrite reg v inIb
            | 2u ->
                if cond = 3u then
                    let a = mc r.[Vcn.UVD_LMI_JRBC_RB_MEM_RD_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_JRBC_RB_MEM_RD_64BIT_BAR_HIGH]
                    let tmp = Array.zeroCreate<byte> 4
                    if a > UInt64.MaxValue - 3UL then
                        ctx.Lint("vcn_jpeg_mem_fault", "jpeg:overflow", $"JPEG: PACKETJ mem read address overflow at 0x{a:x}")
                        blocked <- true
                    elif not (views.[0].ReadBytes(a, tmp, 0, 4)) then
                        ctx.Lint("vcn_jpeg_mem_fault", "jpeg", $"JPEG: PACKETJ mem read fault at 0x{a:x}")
                        blocked <- true
                    elif (BitConverter.ToUInt32(tmp, 0) &&& v) <> r.[Vcn.UVD_JRBC_RB_REF_DATA] then
                        blocked <- true
            | 3u ->
                if cond = 3u then
                    let target = if reg = 0 then int (r.[Vcn.UVD_JRBC_EXTERNAL_REG_BASE] >>> 2) else reg
                    if (r.Read target &&& v) <> r.[Vcn.UVD_JRBC_RB_REF_DATA] then blocked <- true
            | 4u | 6u -> ()
            | 7u -> trap 126
            | t -> lint ($"""packetj_{t}""") ($"""JPEG: PACKETJ type {t} (0x{h:x8}) not modelled""")
            if not blocked then p <- p + 2
        ignore vmid
        p, blocked

    let jpegRun () =
        let cntl = r.[Vcn.UVD_JRBC_RB_CNTL]
        if cntl &&& 1u <> 0u || not (vcpuRunning ()) then Idle
        else
            let size = 1024
            let rp = int (jpegRptr % uint32 size)
            let wp = int (r.[Vcn.UVD_JRBC_RB_WPTR] % uint32 size)
            if rp = wp then Idle
            else
                let n = (wp - rp + size) % size
                let baseA = mc r.[Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW] r.[Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH]
                let first = min n (size - rp)
                let rpOff = uint64 rp * 4UL
                let firstOverflow = baseA > UInt64.MaxValue - rpOff || baseA + rpOff > UInt64.MaxValue - uint64 (first * 4 - 1)
                let wrapOverflow = n > first && baseA > UInt64.MaxValue - uint64 ((n - first) * 4 - 1)
                if firstOverflow || wrapOverflow then
                    ctx.Lint("vcn_jpeg_ring_fault", "jpeg:overflow", $"JPEG: ring address overflow at 0x{baseA:x} (rp {rp}, {n} dw)")
                    Idle
                else
                    let raw = Array.zeroCreate<byte> (n * 4)
                    let firstOk = views.[0].ReadBytes(baseA + rpOff, raw, 0, first * 4)
                    let wrapOk = not firstOk || n <= first || views.[0].ReadBytes(baseA, raw, first * 4, (n - first) * 4)
                    if not firstOk || not wrapOk then
                        let faultAddr = if not firstOk then baseA + rpOff else baseA
                        ctx.Lint("vcn_jpeg_ring_fault", "jpeg", $"JPEG: ring read fault at 0x{faultAddr:x} ({n} dw)")
                        Idle
                    else
                        let buf = Array.zeroCreate<uint32> n
                        Buffer.BlockCopy(raw, 0, buf, 0, raw.Length)
                        let used, blocked = runPacketJ false 0 buf
                        jpegRptr <- uint32 ((rp + used) % size)
                        if blocked then Waiting 10000L else Idle

    let run () =
        if not fw.Present then
            if fw.ReportMissing() then
                ctx.Lint("engine_without_firmware", "vcn", "VCN rings kicked but the VCN firmware was never loaded")
            Idle
        else
            let rs = [ decRun (); encRun 0; encRun 1; jpegRun () ]
            rs |> List.fold (fun acc x ->
                match acc, x with
                | Busy, _ | _, Busy -> Busy
                | Waiting a, Waiting b -> Waiting (min a b)
                | Waiting a, Idle | Idle, Waiting a -> Waiting a
                | _ -> Idle) Idle

    do runner <- Runner(ctx.Clock, run)

    member _.Firmware = fw
    member _.Fences = fences
    member _.Messages = msgs

    override _.Reset() =
        runner.Cancel()
        decPos <- 0; encRptr <- [| 0u; 0u |]; jpegRptr <- 0u; fw.Clear()
        // all UVD/JPEG registers are storage unless claimed below
        for a in 0x7800 .. 0x7FFF do r.Claim a
        for a in 0x8000 .. 0x85FF do r.Claim a
        // power-gating FSM: STATUS follows CONFIG (1 = on -> 0, 2 = off -> 2), tiles start off
        r.Plain(Vcn.UVD_PGFSM_STATUS, 0x2AAAAAu)
        r.OnWrite(Vcn.UVD_PGFSM_CONFIG, fun a v ->
            r.[a] <- v
            let mutable s = r.[Vcn.UVD_PGFSM_STATUS]
            for f in 0 .. 10 do
                match (v >>> (2 * f)) &&& 3u with
                | 1u -> s <- s &&& ~~~(3u <<< (2 * f))
                | 2u -> s <- (s &&& ~~~(3u <<< (2 * f))) ||| (2u <<< (2 * f))
                | _ -> ()
            r.[Vcn.UVD_PGFSM_STATUS] <- s)
        r.Plain(Vcn.UVD_POWER_STATUS, 1u)
        r.Plain(Vcn.UVD_SOFT_RESET, 0x0000200Du)          // VCPU, LMI, LMI_UMC, RBC held in reset
        r.OnRead(Vcn.UVD_STATUS, fun a -> r.[a] ||| (if vcpuRunning () && fw.Present then 2u else 0u))
        r.Plain(Vcn.UVD_LMI_STATUS, 0x24Fu)
        r.OnRead(Vcn.UVD_LMI_STATUS, fun _ -> 0x24Fu)
        // kicks
        r.OnWrite(Vcn.UVD_RBC_RB_WPTR, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_RBC_RB_CNTL, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_RB_WPTR, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_RB_WPTR2, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_JRBC_RB_WPTR, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_JRBC_RB_CNTL, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_JRBC_RB_RPTR, fun a v -> r.[a] <- v; jpegRptr <- v)
        r.OnRead(Vcn.UVD_JRBC_RB_RPTR, fun _ -> jpegRptr)
        r.OnWrite(Vcn.UVD_SOFT_RESET, fun a v -> r.[a] <- v; runner.Kick())
        r.OnWrite(Vcn.UVD_VCPU_CNTL, fun a v -> r.[a] <- v; runner.Kick())
