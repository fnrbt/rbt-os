/// PSP 10.0 (MP0) high-level emulation: the secure OS is already running when
/// the driver starts (loaded by the SBIOS), so Linux talks to it through the
/// C2PMSG mailbox (ring create/destroy) and the GPCOM ring of 64-byte frames
/// pointing at 1 KiB command buffers.  Firmware images handed over with
/// LOAD_IP_FW are copied into the TMR (as the real PSP does) and recorded, so
/// the engines that need firmware (RLC, CP, SDMA, VCN, DMCU) can tell whether
/// theirs was loaded.  Sources: amdgpu/psp_v10_0.c, amdgpu_psp.c, psp_gfx_if.h.
namespace FakeAmd

open System
open System.Collections.Generic
open FakeAmd.RavenRegs

/// psp_gfx_if.h enum psp_gfx_fw_type (subset used on Raven).
module PspFw =
    let CP_ME = 1
    let CP_PFP = 2
    let CP_CE = 3
    let CP_MEC = 4
    let CP_MEC_ME1 = 5
    let CP_MEC_ME2 = 6
    let RLC_G = 8
    let SDMA0 = 9
    let DMCU_ERAM = 11
    let DMCU_ISR = 12
    let VCN = 13
    let RLC_RESTORE_LIST_GPM_MEM = 20
    let RLC_RESTORE_LIST_SRM_MEM = 21
    let RLC_RESTORE_LIST_SRM_CNTL = 22
    let name t =
        match t with
        | 1 -> "CP_ME" | 2 -> "CP_PFP" | 3 -> "CP_CE" | 4 -> "CP_MEC" | 5 -> "CP_MEC_ME1" | 6 -> "CP_MEC_ME2"
        | 8 -> "RLC_G" | 9 -> "SDMA0" | 11 -> "DMCU_ERAM" | 12 -> "DMCU_ISR" | 13 -> "VCN"
        | 20 -> "RLC_RESTORE_LIST_GPM_MEM" | 21 -> "RLC_RESTORE_LIST_SRM_MEM" | 22 -> "RLC_RESTORE_LIST_SRM_CNTL"
        | t -> $"""type{t}"""

type LoadedFw = { Type: int; Size: int; TmrMc: uint64; Version: uint32 }

type private PendingCommit =
    | NoCommit
    | CommitSetupTmr of mc: uint64 * size: uint64
    | CommitDestroyTmr
    | CommitFw of LoadedFw * uint64
    | CommitLoadSession of sid: uint32 * label: string * shm: uint64 option * isAsd: bool * len: uint32
    | CommitUnloadTa of uint32

type Psp10(ctx: Ctx, gmc: Gmc9) =
    inherit IpBlock(ctx, MP0)
    let r = ctx.Regs
    // PSP reaches memory through the MMHUB system context (FB aperture + GART).
    let view = VmView(gmc.Mm, gmc.Mem, 0)
    let loaded = Dictionary<int, LoadedFw>()
    let sessions = Dictionary<uint32, string>()
    let mutable nextSession = 1u
    let mutable ringBase = 0UL
    let mutable ringSize = 0u
    let mutable ringActive = false
    let mutable rptr = 0u                 // dwords
    let mutable tmrMc = 0UL
    let mutable tmrSize = 0UL
    let mutable tmrNext = 0UL
    let mutable commands = 0
    let mutable failures = 0
    let maxPspFwBytes = 0x1000000u // 16 MiB sanity bound for PSP LOAD_IP_FW allocations.
    let cmdBuf = Array.zeroCreate<byte> 1024
    let fwSlots = Dictionary<int, FwSlot>()
    let frame = Array.zeroCreate<byte> 64
    let tmp4 = Array.zeroCreate<byte> 4
    let rd32 (b: byte[]) o = BitConverter.ToUInt32(b, o)
    let wr32 (b: byte[]) o (v: uint32) = BitConverter.TryWriteBytes(Span(b, o, 4), v) |> ignore
    let tryRead32 (va: uint64) =
        if view.ReadBytes(va, tmp4, 0, 4) then Some (rd32 tmp4 0) else None
    // Side-effect-free snapshot for rollback so unmapped/write-only TA buffers
    // keep their existing write-fault semantics without latching a read fault.
    let trySnapshot32 (va: uint64) =
        if va > UInt64.MaxValue - 3UL then None
        else
            let firstOff = int (va &&& 0xFFFUL)
            if firstOff <= 4092 then
                match gmc.Mm.Translate(0, va, false) with
                | Phys p when gmc.Mem.Read(p, tmp4, 0, 4) -> Some (rd32 tmp4 0)
                | _ -> None
            else
                let n1 = 4096 - firstOff
                let n2 = 4 - n1
                match gmc.Mm.Translate(0, va, false), gmc.Mm.Translate(0, va + uint64 n1, false) with
                | Phys p1, Phys p2 when gmc.Mem.Read(p1, tmp4, 0, n1) && gmc.Mem.Read(p2, tmp4, n1, n2) ->
                    Some (rd32 tmp4 0)
                | _ -> None
    let tryWrite32 (va: uint64) (v: uint32) =
        wr32 tmp4 0 v
        view.WriteBytes(va, tmp4, 0, 4)
    let mc lo hi = uint64 lo ||| (uint64 hi <<< 32)

    /// Copy `len` bytes at MC `src` into the TMR without committing `tmrNext`;
    /// return the TMR MC address used, first dword of the image, and next TMR
    /// offset, or an error on read/write fault.
    let copyToTmr (src: uint64) (len: int) =
        let dst = tmrMc + tmrNext
        let buf = Array.zeroCreate<byte> len
        if not (view.ReadBytes(src, buf, 0, len)) then Error ("read", src)
        elif not (view.WriteBytes(dst, buf, 0, len)) then Error ("write", dst)
        else
            let first = if len >= 4 then rd32 buf 0 else 0u
            let nextTmr = (tmrNext + uint64 len + 0xFFFUL) &&& ~~~0xFFFUL
            Ok (dst, first, nextTmr)

    let taName (len: uint32) = $"""TA({len} bytes)"""

    /// Execute one GPCOM command (cmd_buf already read into cmdBuf).
    let execute () =
        let id = rd32 cmdBuf 8
        let u = 28                       // command union
        let mutable status = 0u
        let mutable fwLo = 0u
        let mutable fwHi = 0u
        let mutable session = 0u
        let mutable pending = NoCommit
        match id with
        | 5u -> // SETUP_TMR
            let nextTmrMc = mc (rd32 cmdBuf u) (rd32 cmdBuf (u + 4))
            let nextTmrSize = uint64 (rd32 cmdBuf (u + 8))
            if nextTmrSize > 0UL && nextTmrMc > UInt64.MaxValue - (nextTmrSize - 1UL) then
                ctx.Lint("psp_tmr_fault", "overflow", $"PSP: SETUP_TMR address overflow at 0x{nextTmrMc:x} (size 0x{nextTmrSize:x})")
                status <- 0xFFFF0003u
            else
                pending <- CommitSetupTmr (nextTmrMc, nextTmrSize)
        | 7u -> // DESTROY_TMR
            pending <- CommitDestroyTmr
        | 6u -> // LOAD_IP_FW
            let src = mc (rd32 cmdBuf u) (rd32 cmdBuf (u + 4))
            let sizeU = rd32 cmdBuf (u + 8)
            let size = int sizeU
            let t = int (rd32 cmdBuf (u + 12))
            if sizeU = 0u || sizeU > maxPspFwBytes || tmrSize = 0UL || tmrNext >= tmrSize || uint64 sizeU > tmrSize - tmrNext then
                ctx.Warn($"""PSP: LOAD_IP_FW {PspFw.name t}: no room in TMR""")
                status <- 0xFFFF0005u
            elif size > 0 && src > UInt64.MaxValue - uint64 (size - 1) then
                ctx.Lint("psp_fw_fault", $"{PspFw.name t}:read_overflow", $"PSP: LOAD_IP_FW {PspFw.name t} read address overflow at 0x{src:x} ({size} bytes)")
                status <- 0xFFFF0005u
            // Defense-in-depth: SETUP_TMR rejects nextTmrMc + nextTmrSize - 1 overflow and the
            // room check above enforces tmrNext + sizeU <= tmrSize, so both branches below are
            // unreachable via GPCOM unless that invariant is bypassed.
            elif tmrMc > UInt64.MaxValue - tmrNext then
                ctx.Lint("psp_fw_fault", $"{PspFw.name t}:write_base_overflow", $"PSP: LOAD_IP_FW {PspFw.name t} write address overflow at 0x{tmrMc:x} ({size} bytes)")
                status <- 0xFFFF0005u
            elif size > 0 && (tmrMc + tmrNext) > UInt64.MaxValue - uint64 (size - 1) then
                ctx.Lint("psp_fw_fault", $"{PspFw.name t}:write_overflow", $"PSP: LOAD_IP_FW {PspFw.name t} write address overflow at 0x{tmrMc + tmrNext:x} ({size} bytes)")
                status <- 0xFFFF0005u
            else
                match copyToTmr src size with
                | Error (op, va) ->
                    ctx.Lint("psp_fw_fault", $"{PspFw.name t}:{op}", $"PSP: LOAD_IP_FW {PspFw.name t} {op} fault at 0x{va:x} ({size} bytes)")
                    status <- 0xFFFF0005u
                | Ok (at, first, nextTmr) ->
                    fwLo <- uint32 at; fwHi <- uint32 (at >>> 32)
                    pending <- CommitFw ({ Type = t; Size = size; TmrMc = at; Version = first }, nextTmr)
        | 4u | 1u -> // LOAD_ASD / LOAD_TA
            let len = rd32 cmdBuf (u + 8)
            session <- nextSession
            let label = if id = 4u then "ASD" else taName len
            let shm = if id = 1u then Some (mc (rd32 cmdBuf (u + 16)) (rd32 cmdBuf (u + 20))) else None
            pending <- CommitLoadSession (session, label, shm, (id = 4u), len)
        | 2u -> // UNLOAD_TA
            pending <- CommitUnloadTa (rd32 cmdBuf u)
        | 3u -> // INVOKE_CMD: TA command in the TA's shared buffer (registered at LOAD_TA)
            let sid = rd32 cmdBuf u
            let taCmd = rd32 cmdBuf (u + 4)
            session <- sid
            ctx.Log($"""PSP: INVOKE_CMD session {sid} ta_cmd {taCmd}""")
        | x ->
            ctx.Lint("psp_cmd", x.ToString("x"), $"""PSP: unhandled GFX_CMD 0x{x:x} (acknowledged with status 0)""")
        // psp_gfx_resp at +864
        wr32 cmdBuf 864 status
        wr32 cmdBuf 868 session
        wr32 cmdBuf 872 fwLo
        wr32 cmdBuf 876 fwHi
        status, pending

    // TA shared buffers: LOAD_TA gives cmd_buf_phy_addr (u+16/u+20) and len;
    // remember them so INVOKE can answer in the TA's protocol.
    let taShared = Dictionary<uint32, uint64>()

    let processRing (wptr: uint32) =
        if ringActive && ringSize >= 64u && (ringSize &&& 63u) = 0u then
            let sizeDw = ringSize / 4u
            let target = wptr % sizeDw
            let mutable guard = 0
            let mutable stop = false
            while not stop && rptr <> target && guard < 64 do
                let availDw = (target + sizeDw - rptr) % sizeDw
                if availDw < 16u then
                    stop <- true
                else
                guard <- guard + 1
                let rptrBytes = uint64 rptr * 4UL
                let frameOverflow = ringBase > UInt64.MaxValue - rptrBytes || ringBase + rptrBytes > UInt64.MaxValue - 63UL
                let frameAddr = ringBase + rptrBytes
                if frameOverflow then
                    ctx.Lint("psp_ring_fault", "gpcom:overflow", $"PSP: GPCOM ring address overflow at 0x{ringBase:x} (rptr 0x{rptr:x})")
                    failures <- failures + 1
                    stop <- true
                elif not (view.ReadBytes(frameAddr, frame, 0, 64)) then
                    ctx.Lint("psp_ring_fault", "gpcom", $"PSP: GPCOM ring read fault at 0x{frameAddr:x}")
                    failures <- failures + 1
                    stop <- true
                else
                    let cmdMc = mc (rd32 frame 0) (rd32 frame 4)
                    let fenceMc = mc (rd32 frame 12) (rd32 frame 16)
                    let fenceVal = rd32 frame 20
                    // Unlike Navi22.processPspRing (which leaves rptr stationary for retry),
                    // Psp10 advances rptr past a bad cmdMc frame and stops the batch so
                    // subsequent frames can proceed: testVegaEngineReadFaults relies on
                    // slot 0's unmapped cmdMc read fault advancing rptr before slot 1 runs.
                    // Keep cmdMc overflow consistent with cmdMc read fault.
                    if cmdMc > UInt64.MaxValue - 1023UL then
                        ctx.Lint("psp_cmd_fault", $"0x{cmdMc:x}:overflow", $"PSP: command buffer address overflow at 0x{cmdMc:x}")
                        failures <- failures + 1
                        rptr <- (rptr + 16u) % sizeDw
                        stop <- true
                    elif not (view.ReadBytes(cmdMc, cmdBuf, 0, 1024)) then
                        ctx.Lint("psp_cmd_fault", $"0x{cmdMc:x}", $"PSP: command buffer read fault at 0x{cmdMc:x}")
                        failures <- failures + 1
                        rptr <- (rptr + 16u) % sizeDw
                        stop <- true
                    else
                        let id = rd32 cmdBuf 8
                        // Validate/update TA shared buffer before committing command state.
                        let mutable taOk = true
                        let mutable taRollback : (uint64 * uint32 option * bool) option = None
                        if id = 3u then
                            let sid = rd32 cmdBuf 28
                            match taShared.TryGetValue sid with
                            | true, shm when shm <> 0UL ->
                                let taCmd = rd32 cmdBuf 32
                                let taFault op (va: uint64) =
                                    ctx.Lint("psp_ta_fault", $"{sid}:0x{va:x}:{op}", $"PSP: TA shared buffer {op} fault at 0x{va:x} (session {sid})")
                                    taOk <- false
                                let shmSpan = if taCmd = 1u then 35UL else 11UL
                                if shm > UInt64.MaxValue - shmSpan then
                                    ctx.Lint("psp_ta_fault", $"{sid}:0x{shm:x}:overflow", $"PSP: TA shared buffer address overflow at 0x{shm:x} (session {sid})")
                                    taOk <- false
                                else
                                    // SECUREDISPLAY QUERY_TA: status 0, query_cmd_ret 0xAB.
                                    // DTM topology (2/3/4): dtm_status (+8) = 0.  Others: status 0.
                                    let isQueryTa =
                                        if taCmd <> 1u then Some false
                                        else
                                            match tryRead32 shm with
                                            | None -> taFault "read" shm; None
                                            | Some w0 when w0 <> 1u -> Some false
                                            | Some _ ->
                                                match tryRead32 (shm + 4UL) with
                                                | None -> taFault "read" (shm + 4UL); None
                                                | Some w1 when w1 <> 1u -> Some false
                                                | Some _ ->
                                                    match tryRead32 (shm + 8UL) with
                                                    | None -> taFault "read" (shm + 8UL); None
                                                    | Some w2 -> Some (w2 = 0u)
                                    match isQueryTa with
                                    | None -> ()
                                    | Some true ->
                                        let prevRet = trySnapshot32 (shm + 32UL)
                                        if not (tryWrite32 (shm + 4UL) 0u) then taFault "write" (shm + 4UL)
                                        elif not (tryWrite32 (shm + 32UL) 0xABu) then
                                            // Restore w1 (verified 1u on read above) so retry sees the original buffer.
                                            tryWrite32 (shm + 4UL) 1u |> ignore
                                            taFault "write" (shm + 32UL)
                                        else
                                            taRollback <- Some (shm, prevRet, true)
                                    | Some false ->
                                        let prevDtm = trySnapshot32 (shm + 8UL)
                                        if not (tryWrite32 (shm + 8UL) 0u) then taFault "write" (shm + 8UL)
                                        else taRollback <- Some (shm, prevDtm, false)
                            | _ -> ()
                        if not taOk then
                            failures <- failures + 1
                            stop <- true
                        else
                            let rollbackQueryTa () =
                                match taRollback with
                                | Some (shm, prevOpt, true) ->
                                    tryWrite32 (shm + 4UL) 1u |> ignore
                                    match prevOpt with
                                    | Some prev -> tryWrite32 (shm + 32UL) prev |> ignore
                                    | None -> ()
                                | Some (shm, Some prev, false) ->
                                    tryWrite32 (shm + 8UL) prev |> ignore
                                | _ -> ()
                            let status, pending = execute ()
                            if not (view.WriteBytes(cmdMc + 864UL, cmdBuf, 864, 96)) then   // response first
                                rollbackQueryTa ()
                                ctx.Lint("psp_resp_fault", $"0x{cmdMc + 864UL:x}", $"PSP: response write fault at 0x{cmdMc + 864UL:x}")
                                failures <- failures + 1
                                stop <- true
                            elif fenceMc > UInt64.MaxValue - 3UL then
                                rollbackQueryTa ()
                                ctx.Lint("psp_fence_fault", $"0x{fenceMc:x}:overflow", $"PSP: fence address overflow at 0x{fenceMc:x}")
                                failures <- failures + 1
                                stop <- true
                            elif not (tryWrite32 fenceMc fenceVal) then                     // then the fence
                                rollbackQueryTa ()
                                ctx.Lint("psp_fence_fault", $"0x{fenceMc:x}", $"PSP: fence write fault at 0x{fenceMc:x}")
                                failures <- failures + 1
                                stop <- true
                            else
                                match pending with
                                | NoCommit -> ()
                                | CommitSetupTmr (newMc, newSize) ->
                                    tmrMc <- newMc
                                    tmrSize <- newSize
                                    tmrNext <- 0UL
                                    ctx.Log($"""PSP: SETUP_TMR mc 0x{tmrMc:x} size 0x{tmrSize:x}""")
                                | CommitDestroyTmr ->
                                    tmrMc <- 0UL
                                    tmrSize <- 0UL
                                    tmrNext <- 0UL
                                | CommitFw (fw, nextTmr) ->
                                    tmrNext <- nextTmr
                                    loaded.[fw.Type] <- fw
                                    match fwSlots.TryGetValue fw.Type with
                                    | true, slot -> slot.Load()
                                    | _ -> ()
                                    ctx.Log($"""PSP: LOAD_IP_FW {PspFw.name fw.Type} {fw.Size} bytes -> TMR 0x{fw.TmrMc:x}""")
                                | CommitLoadSession (sid, label, shm, isAsd, len) ->
                                    sessions.[sid] <- label
                                    match shm with
                                    | Some addr -> taShared.[sid] <- addr
                                    | None -> ()
                                    nextSession <- sid + 1u
                                    ctx.Log($"""PSP: {if isAsd then "LOAD_ASD" else "LOAD_TA"} {len} bytes -> session {sid}""")
                                | CommitUnloadTa unloadSid ->
                                    sessions.Remove(unloadSid) |> ignore
                                    taShared.Remove(unloadSid) |> ignore
                                if status <> 0u then failures <- failures + 1
                                commands <- commands + 1
                                rptr <- (rptr + 16u) % sizeDw

    member _.Loaded(t: int) = loaded.ContainsKey t
    /// An engine's firmware slot, filled when LOAD_IP_FW delivers that type.
    member _.Bind(t: int, slot: FwSlot) = fwSlots.[t] <- slot
    member _.Firmware(t: int) = match loaded.TryGetValue t with | true, f -> Some f | _ -> None
    member _.Commands = commands
    member _.Failures = failures

    override _.Reset() =
        loaded.Clear(); sessions.Clear(); taShared.Clear()
        nextSession <- 1u
        ringBase <- 0UL; ringSize <- 0u; ringActive <- false; rptr <- 0u
        tmrMc <- 0UL; tmrSize <- 0UL; tmrNext <- 0UL
        commands <- 0; failures <- 0
        for a in [ Mp.MP0_SMN_C2PMSG_69; Mp.MP0_SMN_C2PMSG_70; Mp.MP0_SMN_C2PMSG_71; Mp.MP0_SMN_C2PMSG_81 ] do
            r.Plain(a, 0u)
        // sOS sign of life (non-zero when the secure OS runs)
        r.[Mp.MP0_SMN_C2PMSG_81] <- 0x00000001u
        r.Plain(Mp.MP0_SMN_C2PMSG_64, 0x80000000u)          // ready, no command pending
        r.OnWrite(Mp.MP0_SMN_C2PMSG_64, fun a v ->
            let cmd = (v >>> 16) &&& 0xFFu
            match cmd with
            | 2u -> // INIT_GPCOM_RING (KM ring)
                ringBase <- mc r.[Mp.MP0_SMN_C2PMSG_69] r.[Mp.MP0_SMN_C2PMSG_70]
                ringSize <- r.[Mp.MP0_SMN_C2PMSG_71]
                rptr <- r.[Mp.MP0_SMN_C2PMSG_67] % (max 1u (ringSize / 4u))
                ringActive <- ringSize >= 64u && (ringSize &&& 63u) = 0u
                ctx.Log($"""PSP: GPCOM ring at mc 0x{ringBase:x} size 0x{ringSize:x}""")
                r.[a] <- 0x80000000u ||| (cmd <<< 16)
            | 3u -> // DESTROY_RINGS
                ringBase <- 0UL
                ringSize <- 0u
                ringActive <- false
                rptr <- 0u
                r.[a] <- 0x80000000u ||| (cmd <<< 16)
            | _ ->
                ctx.Lint("psp_mailbox", v.ToString("x"), $"""PSP: unknown C2PMSG_64 command 0x{v:x}""")
                r.[a] <- 0x80000000u ||| (cmd <<< 16))
        r.Plain(Mp.MP0_SMN_C2PMSG_67, 0u)
        r.OnWrite(Mp.MP0_SMN_C2PMSG_67, fun a v -> r.[a] <- v; processRing v)
