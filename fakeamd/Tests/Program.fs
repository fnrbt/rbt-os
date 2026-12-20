/// fakeamd self-test: the init-time contracts amdgpu relies on, checked
/// against the model directly (deterministic, ~1 s).  The Linux boot
/// (multi/vega) is the authority; this catches regressions cheaply.
module FakeAmd.Tests.Program

open System
open FakeAmd
open FakeAmd.RavenRegs

let mutable failures = 0
let check (name: string) (ok: bool) (detail: string) =
    if ok then Console.WriteLine("  ok    " + name)
    else
        failures <- failures + 1
        Console.WriteLine("  FAIL  " + name + ": " + detail)

type TestHost(size: int) =
    let ram = Array.zeroCreate<byte> size
    let vectors = Collections.Generic.List<int>()
    member _.Ram = ram
    member _.Vectors = vectors
    member _.R32(a: uint64) = BitConverter.ToUInt32(ram, int a)
    member _.W32(a: uint64, v: uint32) = BitConverter.TryWriteBytes(Span(ram, int a, 4), v) |> ignore
    member _.W64(a: uint64, v: uint64) = BitConverter.TryWriteBytes(Span(ram, int a, 8), v) |> ignore
    interface IAmdHost with
        member _.DmaRead(a, b, o, l) =
            if a + uint64 l > uint64 size then false else (Buffer.BlockCopy(ram, int a, b, o, l); true)
        member _.DmaWrite(a, b, o, l) =
            if a + uint64 l > uint64 size then false else (Buffer.BlockCopy(b, o, ram, int a, l); true)
        member _.RaiseVector v = vectors.Add v
        member _.IrqMode() = 1
        member _.SetIntx _ = ()
        member _.Log(level, msg) = if level > 0 then Console.WriteLine("  [model] " + msg)

let run (chipName: string) =
    Console.WriteLine("fakeamd self-test: " + chipName)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64"; "--scanout" |]
    let host = TestHost(64 * 1048576)
    let clock = ManualClock()
    let dev = AmdApu(opts, host, clock)
    dev.Reset()
    let buf = Array.zeroCreate<byte> 8
    let wreg (dw: int) (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 dw * 4UL, buf, 4)
    let rreg (dw: int) =
        dev.BarRead(5, uint64 dw * 4UL, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let doorbell64 (dw: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dw * 4UL, buf, 8)
    let settle () = clock.Advance 1_000_000L
    let vram = dev.VramBase
    let fb = Gmc9.FbMcBase                      // MC address of VRAM offset 0
    let mcOf (off: uint64) = fb + off
    let phys (off: uint64) = vram + off

    // A high-only write cannot change the active image. Hold the low write
    // over a vupdate with UPDATE_LOCK, unlock, then change only the high
    // register before the next frame. The submitted pair must be immutable.
    let flip, low, high, active = 0x3A4E, 0x3A3D, 0x3A3E, 0x3A57
    let front () = (uint64 (rreg (active + 1)) <<< 32) ||| uint64 (rreg active)
    let initial = front ()
    let next = mcOf 0x800000UL
    wreg flip 1u
    wreg high (uint32 (next >>> 32))
    wreg low (uint32 next)
    clock.Advance 17_000_000L
    check "DCN1 update lock holds the current scanout" (front () = initial) "locked write latched"
    wreg flip 0u
    wreg high 0u
    check "DCN1 pending waits for vupdate" (rreg flip >>> 31 = 1u && front () = initial) "premature flip"
    clock.Advance 17_000_000L
    check "DCN1 low triggers the staged 48-bit address"
        (front () = next && rreg flip >>> 31 = 0u && rreg 0x3A53 = uint32 next) "in-use or pending mismatch"
    wreg high (uint32 (next >>> 32))
    wreg low (uint32 (next + 4096UL))
    dev.Reset()
    clock.Advance 17_000_000L
    check "DCN1 reset cancels pending flips" (front () = initial && rreg flip = 0u) "stale vupdate"

    // ---- identity
    let strap = rreg Nbio.RCC_DEV0_EPF0_STRAP0
    check "NBIO strap device id" (strap &&& 0xFFFFu = uint32 dev.Chip.DeviceId) $"""0x{strap:x8}"""
    check "BIOS_SCRATCH_7 posted" (rreg (Nbio.BIOS_SCRATCH_0 + 7) &&& 0x200u <> 0u) "ASIC not marked posted"
    check "GB_ADDR_CONFIG golden" (rreg Gc.GB_ADDR_CONFIG = 0x24000042u) $"""0x{rreg Gc.GB_ADDR_CONFIG:x8}"""

    // ---- SMU10 mailbox (smu10_smumgr: wait resp, clear, arg, msg, wait resp)
    let smu msg arg =
        wreg Mp.MP1_SMN_C2PMSG_90 0u
        wreg Mp.MP1_SMN_C2PMSG_82 arg
        wreg Mp.MP1_SMN_C2PMSG_66 msg
        rreg Mp.MP1_SMN_C2PMSG_90, rreg Mp.MP1_SMN_C2PMSG_82
    check "SMU response reset value" (rreg Mp.MP1_SMN_C2PMSG_90 = 1u) "C2PMSG_90 must read 1 before the first message"
    let r1, v1 = smu Ppsmc.GetDriverIfVersion 0u
    check "SMU GetDriverIfVersion" (r1 = 1u && v1 = 6u) $"""resp {r1} value {v1}"""
    let r2, v2 = smu Ppsmc.GetSmuVersion 0u
    check "SMU GetSmuVersion" (r2 = 1u && v2 <> 0u) $"""resp {r2} value 0x{v2:x}"""
    smu Ppsmc.DisableGfxOff 0u |> ignore
    check "PWR GFXOFF status = on" ((rreg Pwr.PWR_MISC_CNTL_STATUS >>> 1) &&& 3u = 2u) "PWR_GFXOFF_STATUS must read 2"
    // DpmClocks table to driver DRAM (VRAM offset 0x10000)
    smu Ppsmc.SetDriverDramAddrHigh (uint32 (mcOf 0x10000UL >>> 32)) |> ignore
    smu Ppsmc.SetDriverDramAddrLow (uint32 (mcOf 0x10000UL)) |> ignore
    smu Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_DPMCLOCKS |> ignore
    check "SMU DpmClocks table written" (host.R32(phys 0x10000UL) <> 0u) "first DCEF clock is 0"

    // ---- PSP10: ring create, SETUP_TMR, LOAD_IP_FW(SDMA0, CP_ME, CP_PFP, CP_MEC)
    let ringOff, cmdOff, fenceOff, tmrOff, fwOff = 0x100000UL, 0x200000UL, 0x300000UL, 0x400000UL, 0x500000UL
    wreg Mp.MP0_SMN_C2PMSG_69 (uint32 (mcOf ringOff))
    wreg Mp.MP0_SMN_C2PMSG_70 (uint32 (mcOf ringOff >>> 32))
    wreg Mp.MP0_SMN_C2PMSG_71 0x1000u
    wreg Mp.MP0_SMN_C2PMSG_64 0x20000u
    let s64 = rreg Mp.MP0_SMN_C2PMSG_64
    check "PSP ring create" (s64 &&& 0x8000FFFFu = 0x80000000u) $"""C2PMSG_64 0x{s64:x8}"""
    let mutable wp = 0u
    let mutable fenceVal = 0u
    let pspCmd (id: uint32) (fill: uint64 -> unit) =
        Array.Clear(host.Ram, int (phys cmdOff), 1024)
        host.W32(phys cmdOff + 8UL, id)
        fill (phys cmdOff + 28UL)
        let fr = phys ringOff + uint64 wp * 4UL
        Array.Clear(host.Ram, int fr, 64)
        host.W64(fr, mcOf cmdOff)
        host.W32(fr + 12UL, uint32 (mcOf fenceOff))
        host.W32(fr + 16UL, uint32 (mcOf fenceOff >>> 32))
        fenceVal <- fenceVal + 1u
        host.W32(fr + 20UL, fenceVal)
        wp <- (wp + 16u) % (0x1000u / 4u)
        wreg Mp.MP0_SMN_C2PMSG_67 wp
        host.R32(phys fenceOff) = fenceVal && host.R32(phys cmdOff + 864UL) = 0u
    check "PSP SETUP_TMR" (pspCmd 5u (fun u -> host.W64(u, mcOf tmrOff); host.W32(u + 8UL, 0x100000u))) "fence or status"
    for t, name in [ PspFw.SDMA0, "SDMA0"; PspFw.CP_ME, "CP_ME"; PspFw.CP_PFP, "CP_PFP"; PspFw.CP_MEC, "CP_MEC" ] do
        host.W32(phys fwOff, 0xC0DE0000u + uint32 t)
        let ok = pspCmd 6u (fun u -> host.W64(u, mcOf fwOff); host.W32(u + 8UL, 0x1000u); host.W32(u + 12UL, uint32 t))
        check ("PSP LOAD_IP_FW " + name) (ok && dev.Psp.Loaded t) "not acknowledged / not recorded"
    check "PSP firmware copied into the TMR" (host.R32(phys tmrOff) = 0xC0DE0000u + uint32 PspFw.SDMA0) $"""TMR[0] 0x{host.R32(phys tmrOff):x8}"""

    // ---- doorbell aperture + ranges (nbio_v7_0 / soc15 doorbell init)
    wreg Nbio.RCC_DOORBELL_APER_EN 1u
    wreg Nbio.BIF_SDMA0_DOORBELL_RANGE ((0x1E0u <<< 2) ||| (4u <<< 16) ||| 0x10000000u)
    wreg Nbio.BIF_IH_DOORBELL_RANGE ((0x1E8u <<< 2) ||| (2u <<< 16) ||| 0x10000000u)

    // ---- SDMA0 ring test (sdma_v4_0_ring_test_ring): WRITE_LINEAR to a wb slot
    let sdmaRing, wbOff = 0x600000UL, 0x700000UL
    host.W32(phys wbOff, 0xCAFEDEADu)
    wreg Sdma0.SDMA0_GFX_RB_CNTL (11u <<< 1)
    wreg Sdma0.SDMA0_GFX_RB_BASE (uint32 (mcOf sdmaRing >>> 8))
    wreg Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (mcOf sdmaRing >>> 40))
    wreg Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO (uint32 (mcOf (wbOff + 0x40UL)))
    wreg Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI (uint32 (mcOf (wbOff + 0x40UL) >>> 32))
    wreg Sdma0.SDMA0_GFX_DOORBELL (1u <<< 28)
    wreg Sdma0.SDMA0_GFX_DOORBELL_OFFSET (0x1E0u <<< 2)
    wreg Sdma0.SDMA0_F32_CNTL 0u
    wreg Sdma0.SDMA0_GFX_RB_CNTL ((11u <<< 1) ||| 1u ||| (1u <<< 12))
    wreg Sdma0.SDMA0_GFX_IB_CNTL 1u
    let pkt = [| 2u; uint32 (mcOf wbOff); uint32 (mcOf wbOff >>> 32); 0u; 0xDEADBEEFu |]
    pkt |> Array.iteri (fun i d -> host.W32(phys sdmaRing + uint64 (4 * i), d))
    doorbell64 0x1E0 (uint64 (pkt.Length * 4))
    settle ()
    check "SDMA ring test (WRITE_LINEAR via doorbell)" (host.R32(phys wbOff) = 0xDEADBEEFu) $"""wb 0x{host.R32(phys wbOff):x8}"""
    check "SDMA rptr writeback (bytes)" (host.R32(phys wbOff + 0x40UL) = 20u) $"""rptr {host.R32(phys wbOff + 0x40UL)}"""

    // A one-byte element, single-layer blit with odd row widths. An
    // incomplete header/body on the ring must not touch the destination.
    let src, dst = wbOff + 0x100UL, wbOff + 0x200UL
    host.W32(phys src, 0x44332211u)
    host.W32(phys src + 8UL, 0x88776655u)
    host.W32(phys dst, 0xAAAAAAAAu)
    host.W32(phys dst + 12UL, 0xBBBBBBBBu)
    let rect =
        [| 0x401u
           uint32 (mcOf src); uint32 (mcOf src >>> 32); 1u; 7u <<< 13; 0u
           uint32 (mcOf dst); uint32 (mcOf dst >>> 32); 0u; 11u <<< 13; 0u
           0x10002u; 0u |]
    rect |> Array.iteri (fun i d -> host.W32(phys sdmaRing + uint64 (4 * (i + pkt.Length)), d))
    let endPtr = uint64 (4 * (pkt.Length + rect.Length))
    doorbell64 0x1E0 (endPtr - 4UL)
    settle ()
    check "SDMA waits for entire COPY_LINEAR_SUBWIN"
        (host.R32(phys dst) = 0xAAAAAAAAu && host.R32(phys wbOff + 0x40UL) = 20u) "partial packet consumed"
    doorbell64 0x1E0 endPtr
    settle ()
    check "SDMA byte subwindow honors row pitches and guards"
        (host.R32(phys dst) = 0xAA443322u && host.R32(phys dst + 12UL) = 0xBB887766u &&
         host.R32(phys wbOff + 0x40UL) = uint32 endPtr) "wrong data, row padding or packet length"

    // ---- CP gfx ring test (gfx_v9_0_ring_test_ring): SET_UCONFIG_REG SCRATCH_REG0
    let gfxRing = 0x800000UL
    wreg Gc.SCRATCH_REG0 0xCAFEDEADu
    wreg Gc.CP_RB0_CNTL 10u
    wreg Gc.CP_RB0_BASE (uint32 (mcOf gfxRing >>> 8))
    wreg Gc.CP_RB0_BASE_HI (uint32 (mcOf gfxRing >>> 40))
    wreg Gc.CP_RB_DOORBELL_CONTROL ((0x116u <<< 2) ||| (1u <<< 30))
    wreg Gc.CP_ME_CNTL 0u
    let pm4 = [| 0xC0017900u; 0x40u; 0xDEADBEEFu |]
    pm4 |> Array.iteri (fun i d -> host.W32(phys gfxRing + uint64 (4 * i), d))
    doorbell64 0x116 3UL
    settle ()
    check "CP gfx ring test (SET_UCONFIG_REG)" (rreg Gc.SCRATCH_REG0 = 0xDEADBEEFu) $"""SCRATCH_REG0 0x{rreg Gc.SCRATCH_REG0:x8}"""

    // A non-returning 32-bit SDMA signed min must not consume the next
    // dword, even with a non-zero high operand. Then a looping CAS stalls
    // the ring before the fence until the comparison actually matches.
    let atom = wbOff + 0x300UL
    let lo, hi = uint32 (mcOf atom), uint32 (mcOf atom >>> 32)
    host.W64(phys atom, 0x13579BDF00000007UL)
    host.W32(phys atom + 8UL, 0u)
    let atomics =
        [| (0x51u <<< 25) ||| 10u; lo; hi; 0xFFFFFFFFu; 0xABCDu; 0u; 0u; 0u
           (8u <<< 25) ||| 0x1000Au; lo; hi; 0xBEEFu; 0u; 3u; 1u; 32u
           5u; lo + 8u; hi; 0xD00Du |]
    atomics |> Array.iteri (fun i d -> host.W32(phys sdmaRing + endPtr + uint64 (4 * i), d))
    let atomEnd = endPtr + uint64 (atomics.Length * 4)
    doorbell64 0x1E0 (endPtr + 28UL)
    settle ()
    check "SDMA incomplete ATOMIC leaves memory and rptr unchanged"
        (host.R32(phys atom) = 7u && host.R32(phys wbOff + 0x40UL) = uint32 endPtr) "consumed seven of eight dwords"
    doorbell64 0x1E0 atomEnd
    settle ()
    check "SDMA signed min then blocked CAS32"
        (host.R32(phys atom) = 0xFFFFFFFFu && host.R32(phys atom + 4UL) = 0x13579BDFu &&
         host.R32(phys atom + 8UL) = 0u && host.R32(phys wbOff + 0x40UL) = uint32 endPtr + 32u) "wrong width, comparison or rptr"
    host.W32(phys atom, 3u)
    settle ()
    check "SDMA CAS32 resumes in place and releases fence"
        (host.R32(phys atom) = 0xBEEFu && host.R32(phys atom + 4UL) = 0x13579BDFu &&
         host.R32(phys atom + 8UL) = 0xD00Du && host.R32(phys wbOff + 0x40UL) = uint32 atomEnd) "wrong exchange, fence or rptr"

    // Exercise all fill widths, including the page-crossing tail. No
    // rounded-up store may clobber the bytes past COUNT.
    let target = mcOf 0x70FFF8UL
    let fill =
        [| 0x8000000Bu; uint32 target; uint32 (target >>> 32); 0x12345678u; 4099u
           0x4000000Bu; uint32 target; uint32 (target >>> 32); 0xAABBCCDDu; 5u
           11u; uint32 target; uint32 (target >>> 32); 0xFFEEDD11u; 2u |]
    fill |> Array.iteri (fun i d -> host.W32(phys sdmaRing + atomEnd + uint64 (4 * i), d))
    host.W32(phys 0x70FFF8UL + 4100UL, 0xBADCAFEu)
    let fillEnd = atomEnd + uint64 (4 * fill.Length)
    doorbell64 0x1E0 fillEnd
    settle ()
    check "SDMA byte, word and dword fill repeat and stop at the encoded byte count"
        (host.R32(phys 0x70FFF8UL) = 0xCC111111u && host.R32(phys 0x70FFFCUL) = 0x1234CCDDu &&
         host.R32(phys 0x710FF8UL) = 0x12345678u && host.R32(phys 0x710FFCUL) = 0xBADCAFEu)
        "wrong pattern width, tail or guard"

    // IF_THEN false must not fetch either IB. Compare a dword-aligned
    // qword straddling a page, with mask bits set in both halves.
    let predicate, call, leaf = wbOff + 0xFFCUL, 0x840000UL, 0x850000UL
    let predLo, predHi = uint32 (mcOf predicate), uint32 (mcOf predicate >>> 32)
    host.W64(phys predicate, 0xAA000001BB000002UL)
    let putIb offset words =
        words |> Array.iteri (fun i d -> host.W32(phys offset + uint64 (4 * i), d))
    let writeScratch v = [| 0xC0017900u; 0x40u; v |]
    let cond =
        [| 0xC00C3F00u; 0x301u; predLo; predHi; 0xFFu; 0xFFu; 2u; 2u
           uint32 (mcOf call); uint32 (mcOf call >>> 32); 7u
           uint32 (mcOf leaf); uint32 (mcOf leaf >>> 32); 12u |]
    let jump = [| 0xC0023F00u; uint32 (mcOf leaf); uint32 (mcOf leaf >>> 32); 0x10000Cu |]
    let wait64 = [| 0xC0079300u; 0x13u; lo; hi; 0xEFu; 0x08u; 0xFFu; 0xFFu; 32u |]
    putIb call (Array.append jump (writeScratch 0xBADu))
    putIb leaf (Array.append wait64 (writeScratch 0xCA11u))
    let firstCond = gfxRing + uint64 (pm4.Length * 4)
    host.W32(phys atom + 4UL, 8u) // an unexpected branch must not block before writing scratch
    putIb firstCond cond
    let condEnd = uint64 (pm4.Length + cond.Length)
    doorbell64 0x116 condEnd
    settle ()
    check "CP IF_THEN skips both arms on failed high dword"
        (uint64 (rreg Gc.CP_RB0_RPTR) = condEnd && rreg Gc.SCRATCH_REG0 = 0xDEADBEEFu) "unexpected branch"
    host.W64(phys predicate, 0xAA000002BB000002UL)
    host.W32(phys atom + 4UL, 7u)
    putIb (firstCond + uint64 (cond.Length * 4)) cond
    let tail = condEnd + uint64 cond.Length
    putIb (gfxRing + tail * 4UL) [| 0xC0017900u; 0x41u; 0xD00Du |]
    doorbell64 0x116 (tail - 1UL)
    settle ()
    check "CP waits for complete conditional IB"
        (uint64 (rreg Gc.CP_RB0_RPTR) = condEnd) "partial branch consumed"
    doorbell64 0x116 (tail + 3UL)
    settle ()
    check "CP chained WAIT_REG_MEM64 blocks ring continuation"
        (uint64 (rreg Gc.CP_RB0_RPTR) = tail && rreg Gc.SCRATCH_REG0 = 0xDEADBEEFu) "wait ignored or low word only"
    host.W32(phys atom + 4UL, 0x12340008u)
    settle ()
    check "CP masked wait resumes, chain drops caller tail and returns to ring"
        (uint64 (rreg Gc.CP_RB0_RPTR) = tail + 3UL && rreg Gc.SCRATCH_REG0 = 0xCA11u &&
         rreg (Gc.SCRATCH_REG0 + 1) = 0xD00Du) "wrong chain continuation or mask"

    // COPY_BROADCAST_LINEAR shares the first seven dwords of COPY_LINEAR.
    // A split doorbell must not publish half of the transfer, even when
    // the entire first address and the low second address have arrived.
    let dst2 = dst + 32UL
    let broadcast =
        [| 0x08000001u; 2u; 0u
           uint32 (mcOf src); uint32 (mcOf src >>> 32)
           uint32 (mcOf dst); uint32 (mcOf dst >>> 32)
           uint32 (mcOf dst2); uint32 (mcOf dst2 >>> 32) |]
    host.W32(phys dst2, 0xBBBBBBBBu)
    putIb (sdmaRing + fillEnd) broadcast
    let copyEnd = fillEnd + uint64 (broadcast.Length * 4)
    doorbell64 0x1E0 (copyEnd - 4UL)
    settle ()
    check "SDMA waits for both broadcast addresses"
        (host.R32(phys dst) = 0xAA443322u && host.R32(phys dst2) = 0xBBBBBBBBu &&
         host.R32(phys wbOff + 0x40UL) = uint32 fillEnd) "partial broadcast treated as ordinary copy"
    doorbell64 0x1E0 copyEnd
    settle ()
    check "SDMA three-byte broadcast preserves different tail bytes"
        (host.R32(phys dst) = 0xAA332211u && host.R32(phys dst2) = 0xBB332211u &&
         host.R32(phys wbOff + 0x40UL) = uint32 copyEnd) "wrong count, address or packet length"

    // A disabled packet is still a whole packet. Split its payload over
    // two kicks and change the predicate source after SET_PREDICATION.
    let start = tail + 3UL
    let gated =
        [| 0xC0022000u; 0x40100u; lo; hi
           0xC0033701u; 5u <<< 8; lo + 8u; hi; 0xBADu
           0xC0022000u; 0u; 0u; 0u
           0xC0033701u; 5u <<< 8; lo + 12u; hi; 0xCAFEu |]
    host.W32(phys atom, 0u)
    putIb (gfxRing + start * 4UL) gated
    doorbell64 0x116 (start + 8UL)
    settle ()
    check "PFP waits for a complete predicated WRITE_DATA"
        (uint64 (rreg Gc.CP_RB0_RPTR) = start + 4UL) "partial predicated write consumed"
    host.W32(phys atom, 1u)
    doorbell64 0x116 (start + uint64 gated.Length)
    settle ()
    check "PFP latches predicate until clear"
        (host.R32(phys atom + 8UL) = 0xD00Du && host.R32(phys atom + 12UL) = 0xCAFEu)
        "predicate re-read between kicks or leaked past clear"

    // KFD can publish the HIQ doorbell immediately after committing
    // MAP_QUEUES to the KIQ. No clock advance between the two doorbells.
    let kiq, hiq, mqd = 0x810000UL, 0x820000UL, 0x830000UL
    let mqdReg reg d = host.W32(phys mqd + uint64 (4 * (128 + reg - Gc.CP_MQD_BASE_ADDR)), d)
    mqdReg Gc.CP_HQD_PQ_BASE (uint32 (mcOf hiq >>> 8))
    mqdReg Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOf hiq >>> 40))
    mqdReg Gc.CP_HQD_PQ_CONTROL 4u
    let hiqPacket = [| 0xC0033700u; 5u <<< 8; lo; hi; 0x12345678u |]
    hiqPacket |> Array.iteri (fun i d -> host.W32(phys hiq + uint64 (4 * i), d))
    let map =
        [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 26) ||| (1u <<< 18); 0x330u <<< 2
           uint32 (mcOf mqd); uint32 (mcOf mqd >>> 32); 0u; 0u |]
    map |> Array.iteri (fun i d -> host.W32(phys kiq + uint64 (4 * i), d))
    wreg Gc.CP_MEC_CNTL 0u
    wreg Gc.GRBM_GFX_CNTL (1u <<< 2)
    wreg Gc.RLC_CP_SCHEDULERS 0xA0u
    wreg Gc.CP_HQD_PQ_BASE (uint32 (mcOf kiq >>> 8))
    wreg Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOf kiq >>> 40))
    wreg Gc.CP_HQD_PQ_CONTROL 4u
    wreg Gc.CP_HQD_PQ_DOORBELL_CONTROL ((1u <<< 30) ||| (0x40u <<< 2))
    wreg Gc.CP_HQD_ACTIVE 1u
    doorbell64 0x40 (uint64 map.Length)
    doorbell64 0x330 (uint64 hiqPacket.Length)
    settle ()
    check "KIQ maps HIQ with a posted doorbell"
        (host.R32(phys atom) = 0x12345678u) "first HIQ write lost before MAP_QUEUES"

    // ---- GMC invalidation: write-then-wait handshake used by the KIQ VM flush
    wreg (Gc.VM_INVALIDATE_ENG0_REQ + 17) 0x00F80001u
    check "GFXHUB invalidate ACK" (rreg (Gc.VM_INVALIDATE_ENG0_ACK + 17) &&& 1u = 1u) "ACK bit for VMID 0"

    check "no HWLINT findings" (dev.Lint.Count = 0) $"""{dev.Lint.Count} finding(s)"""
    Console.WriteLine("  " + dev.Summary())

let testDiscovery () =
    let navi, raven = Chips.navi22, Chips.raven
    check "Navi IP generations differ from Raven"
        (not navi.IsApu && raven.IsApu &&
         Chips.ipVersion navi GC = Some (IpVersion.v 10 3 2) &&
         Chips.ipVersion navi VCN = Some (IpVersion.v 3 0 0) &&
         Chips.ipVersion navi DCE = Some (IpVersion.v 3 0 0) &&
         Chips.ipVersion navi MP0 = Some (IpVersion.v 11 0 11) &&
         Chips.ipVersion raven GC = Some (IpVersion.v 9 1 0) &&
         Chips.ipVersion raven VCN = Some (IpVersion.v 1 0 0))
        "incorrect Navi/Raven generation"
    // Synthetic register bases exercise the Linux wire format, not silicon topology.
    let ips : DiscoveryBinary.Ip[] =
        [| { HwId = 11us; Instance = 0uy; Version = IpVersion.v 10 3 2; Bases = [| 0x1234u; 0x5678u |] }
           { HwId = 255us; Instance = 0uy; Version = IpVersion.v 11 0 11; Bases = [| 0x16000u |] } |]
    let b = DiscoveryBinary.create ips
    DiscoveryBinary.validateNavi22 b
    let rejects data =
        try DiscoveryBinary.validateNavi22 data; false
        with :? ArgumentException -> true
    let wrong = DiscoveryBinary.create [| { ips.[0] with Version = IpVersion.v 10 3 1 }; ips.[1] |]
    let duplicate = DiscoveryBinary.create [| ips.[0]; ips.[1]; { ips.[1] with Bases = [||] } |]
    let damaged = Array.copy b
    damaged.[damaged.Length - 1] <- 1uy
    check "discovery rejects damaged, truncated, duplicate and non-Navi captures"
        (rejects damaged && rejects b.[0..59] && rejects duplicate && rejects wrong) "invalid discovery capture accepted"
    let u16 o = int (BitConverter.ToUInt16(b, o))
    let u32 o = BitConverter.ToUInt32(b, o)
    let sum off len = b.[off .. off + len - 1] |> Array.sumBy int |> fun n -> n &&& 0xffff
    let table = u16 12
    let die = u16 (table + 16)
    let first = die + 4
    let second = first + 8 + 4 * int b.[first + 3]
    let harvest = u16 28
    let harvestLength = 8 + 32 * 4
    check "discovery Linux header and checksums"
        (u32 0 = 0x28211407u && u16 10 = b.Length &&
         u16 8 = sum 10 (b.Length - 10) && u32 table = 0x53445049u &&
         u16 (table + 4) = 4 && u16 (table + 6) = harvest - table &&
         u16 14 = sum table (harvest - table)) "invalid binary or IP table"
    check "discovery harvest table describes no disabled modeled IPs"
        (harvest = second + 8 + 4 * int b.[second + 3] && u16 32 = harvestLength &&
         harvest + harvestLength = b.Length && u32 harvest = 0x56524148u &&
         u16 30 = sum harvest harvestLength && sum (harvest + 8) (harvestLength - 8) = 0)
        "missing, overlapping or nonempty harvest table"
    // Recompute the enclosing checksum so rejection must come from the harvest table.
    let w16 (data: byte[]) off (v: int) =
        BitConverter.TryWriteBytes(Span(data, off, 2), uint16 v) |> ignore
    let w32 (data: byte[]) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(data, off, 4), v) |> ignore
    let updateChecksum (data: byte[]) =
        let mutable total = 0
        for i = 10 to int (BitConverter.ToUInt16(data, 10)) - 1 do total <- total + int data.[i]
        w16 data 8 (total &&& 0xffff)
    // v4 captures can use 64-bit segments; only low 30 dword-address bits
    // enter Linux's reg_offset[] even when the remaining bits are nonzero.
    let wide = Array.zeroCreate<byte> (b.Length + 12)
    let wideSecond, wideHarvest = second + 8, harvest + 12
    Array.Copy(b, 0, wide, 0, first + 8)
    Array.Copy(b, second, wide, wideSecond, 8)
    Array.Copy(b, harvest, wide, wideHarvest, harvestLength)
    wide.[table + 78] <- 1uy
    w32 wide (first + 8) 0x1234u
    w32 wide (first + 16) 0x5678u
    w32 wide (wideSecond + 8) 0xC0016000u
    w32 wide (wideSecond + 12) 0xDEADBEEFu
    let wideIpLength = wideHarvest - table
    w16 wide (table + 6) wideIpLength
    w16 wide 14 (wide.[table .. wideHarvest - 1] |> Array.sumBy int)
    w16 wide 16 wideIpLength
    w16 wide 28 wideHarvest
    w16 wide 10 wide.Length
    updateChecksum wide
    check "capture decodes MP0 in a v4 table of 64-bit segment addresses"
        (not (rejects wide)) "Navi 22 capture with valid wide MP0 base was rejected"
    let metadata = Array.zeroCreate<byte> (b.Length + 88 + 96)
    b.CopyTo(metadata, 0)
    let addMetadata entry tableId off length =
        w32 metadata off tableId
        w16 metadata (off + 4) 1
        w32 metadata (off + 8) (uint32 length)
        let sum = metadata.[off .. off + length - 1] |> Array.sumBy int
        w16 metadata entry off
        w16 metadata (entry + 2) sum
        w16 metadata (entry + 4) length
    addMetadata 20 0x4347u b.Length 88     // GC v1.0
    addMetadata 36 0x004E4356u (b.Length + 88) 96 // VCN v1.0
    w16 metadata 10 metadata.Length
    updateChecksum metadata
    let badGc = Array.copy metadata
    w32 badGc (b.Length + 8) UInt32.MaxValue
    updateChecksum badGc
    let badVcn = Array.copy metadata
    badVcn.[badVcn.Length - 1] <- 1uy
    updateChecksum badVcn
    check "capture checks optional GC and VCN table length and checksum like Linux"
        (not (rejects metadata) && rejects badGc && rejects badVcn) "optional table validation did not distinguish valid and malformed metadata"
    let harvested = Array.copy b
    w16 harvested (harvest + 8) 12 // UVD/VCN instance zero disabled in a supplied capture.
    w16 harvested 30 (u16 30 + 12)
    updateChecksum harvested
    let badHarvest = Array.copy harvested
    badHarvest.[harvest + harvestLength - 1] <- 1uy
    updateChecksum badHarvest
    let truncatedHarvest = Array.copy b
    w16 truncatedHarvest 10 (b.Length - 4)
    updateChecksum truncatedHarvest
    let noHarvest = b.[0 .. harvest - 1]
    w16 noHarvest 28 0
    w16 noHarvest 30 0
    w16 noHarvest 32 0
    w16 noHarvest 10 noHarvest.Length
    updateChecksum noHarvest
    check "capture accepts valid or absent harvest metadata and rejects malformed tables"
        (not (rejects harvested) && not (rejects noHarvest) && rejects badHarvest && rejects truncatedHarvest)
        "capture harvest validation did not distinguish valid, absent and invalid tables"
    check "discovery variable IP records"
        (u16 (table + 12) = 1 && die = table + 80 && u16 (die + 2) = 2 &&
         u16 first = 11 && b.[first + 4] = 10uy && b.[first + 5] = 3uy &&
         b.[first + 6] = 2uy && u32 (first + 8) = 0x1234u &&
         u32 (first + 12) = 0x5678u && u16 second = 255 &&
         b.[second + 4] = 11uy && b.[second + 6] = 11uy &&
         u32 (second + 8) = 0x16000u) "incorrect IP records"

let testNavi22Framebuffer () =
    let dev = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    let buf = Array.zeroCreate<byte> 4
    let rreg dword =
        dev.BarRead(5, 4UL * dword, buf, buf.Length)
        BitConverter.ToUInt32(buf, 0)
    let mib, base16, last16, offset16 =
        rreg 0xde3UL, rreg 0x295cUL, rreg 0x295dUL, rreg 0x2947UL
    check "Navi memory-controller aperture covers the 12 GiB local backing"
        (mib = 12288u && base16 = 0u && offset16 = 0u &&
         (uint64 last16 + 1UL) * 16UL = uint64 mib &&
         uint64 mib <<< 20 = dev.VramSize)
        $"size={mib} MiB base={base16:x} top={last16:x} offset={offset16:x}"

let testNavi22Rom () =
    // Opaque transport bytes, deliberately not a VBIOS. The second model has
    // no image and must not observe the first model's cursor or contents.
    let a = Navi22(TestHost(0), None, ReadOnlyMemory<byte>([| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy |]))
    let b = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    let buf = Array.zeroCreate<byte> 4
    let index, data = 0x168E4UL * 4UL, 0x168E5UL * 4UL
    let get (dev: Navi22) reg =
        dev.BarRead(5, reg, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set (dev: Navi22) reg (value: uint32) =
        BitConverter.TryWriteBytes(Span(buf), value) |> ignore
        dev.BarWrite(5, reg, buf, 4)
    set a index 0u
    set b index 4u
    let first = get a data
    let absent = get b data
    set a data 0u
    let tail = get a data
    let endOfImage = get a data
    set a index 0xFFFFFFFCu
    let erasedAtLimit = get a data
    let wrapped = get a data
    set a index 4u
    a.Reset()
    check "Navi SMUIO stream is read-only, bounded, wraps at 24 bits, resets and stays instance-local"
        (first = 0x04030201u && absent = 0xFFFFFFFFu && tail = 0xFFFF0605u &&
         endOfImage = 0xFFFFFFFFu && erasedAtLimit = 0xFFFFFFFFu && wrapped = first &&
         get a data = first && get b index = 8u)
        $"first={first:x8} absent={absent:x8} tail={tail:x8} end={endOfImage:x8} wrapped={wrapped:x8}"

let testNavi22BiosScratchReset () =
    let make () = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    let a, b = make (), make ()
    let buf = Array.zeroCreate<byte> 4
    let first, scratch7, last = 0x130UL, 0x14CUL, 0x16CUL
    let bootStatus = 4UL * 0x16091UL
    let get (dev: Navi22) off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set (dev: Navi22) off (value: uint32) =
        BitConverter.TryWriteBytes(Span(buf), value) |> ignore
        dev.BarWrite(5, off, buf, 4)
    set a first 0xDEADBEEFu
    set a last 0x12345678u
    set a scratch7 0x200u
    set a bootStatus 1u
    check "Navi ASIC scratch and guest writes cannot signal a running PSP"
        (get a scratch7 = 0x200u && get a bootStatus = 0u)
        "ASIC scratch or a guest mailbox write falsely signalled a running PSP"
    let independent = get a first = 0xDEADBEEFu && get a last = 0x12345678u && get b last = 0u
    set b last 0xBAD1DEAu
    a.Reset()
    check "Navi BIOS scratch clears only on the reset device"
        (independent && get a first = 0u && get a scratch7 = 0u && get a last = 0u && get b last = 0xBAD1DEAu)
        "scratch registers were lost on the wrong device or survived reset"

[<EntryPoint>]
let main argv =
    testDiscovery ()
    let chips = if argv.Length > 0 then argv else [| "raven"; "picasso"; "navi22" |]
    for c in chips do
        if c = "navi22" then
            testNavi22Framebuffer ()
            testNavi22Rom ()
            testNavi22BiosScratchReset ()
        else run c
    if failures = 0 then Console.WriteLine("fakeamd self-test: PASS"); 0
    else Console.WriteLine($"""fakeamd self-test: FAIL ({failures})"""); 1
