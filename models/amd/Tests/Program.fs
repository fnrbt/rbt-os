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
    mqdReg Gc.CP_MQD_BASE_ADDR (uint32 (mcOf mqd))
    mqdReg Gc.CP_MQD_BASE_ADDR_HI (uint32 (mcOf mqd >>> 32))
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

    // ---- DCN1 flip/vblank/pitch edge cases (on an isolated scanout instance)
    let dcnOpts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64"; "--scanout" |]
    let dcnHost = TestHost(64 * 1048576)
    let dcnClock = ManualClock()
    let dcnDev = AmdApu(dcnOpts, dcnHost, dcnClock)
    dcnDev.Reset()
    let dcnWreg dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dcnDev.BarWrite(5, uint64 dw * 4UL, buf, 4)
    let dcnRreg dw =
        dcnDev.BarRead(5, uint64 dw * 4UL, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let dcnFront () = (uint64 (dcnRreg (active + 1)) <<< 32) ||| uint64 (dcnRreg active)
    let dcnBase = dcnFront ()
    let otgFrame = 0x34C0 + 0x1B4C
    let pitchReg = 0x34C0 + 0x57B
    let f0 = dcnRreg otgFrame
    dcnClock.Advance 34_000_000L
    let f1 = dcnRreg otgFrame
    check "DCN1 OTG frame counter advances at 60 Hz" (f1 = f0 + 2u) $"f0={f0} f1={f1}"
    // Immediate flip cancels a pending synchronous flip.
    let syncAddr, immAddr = mcOf 0x400000UL, mcOf 0x500000UL
    dcnWreg high (uint32 (syncAddr >>> 32))
    dcnWreg low (uint32 syncAddr)
    let syncPending = dcnRreg flip >>> 31 = 1u && dcnFront () = dcnBase
    dcnWreg flip 2u
    dcnWreg high (uint32 (immAddr >>> 32))
    dcnWreg low (uint32 immAddr)
    dcnClock.Advance 17_000_000L
    check "DCN1 immediate flip cancels pending sync flip"
        (syncPending && dcnFront () = immAddr && dcnRreg flip >>> 31 = 0u) "immediate flip did not preempt pending sync"
    // Locked write unlocked with immediate flip latches immediately without waiting for vupdate.
    let lockImmAddr = mcOf 0x600000UL
    dcnWreg flip 1u
    dcnWreg high (uint32 (lockImmAddr >>> 32))
    dcnWreg low (uint32 lockImmAddr)
    let heldLocked = dcnFront () = immAddr
    dcnWreg flip 2u
    check "DCN1 unlock with immediate flip latches immediately"
        (heldLocked && dcnFront () = lockImmAddr && dcnRreg flip >>> 31 = 0u) "unlock immediate flip did not latch"
    // Invalid flips (misaligned, narrow pitch, out-of-VRAM) report dcn_surface, keep front buffer, clear pending.
    dcnWreg flip 0u
    let badAlign = immAddr + 0x80UL
    let lint0 = dcnDev.Lint.Count
    dcnWreg high (uint32 (badAlign >>> 32))
    dcnWreg low (uint32 badAlign)
    dcnClock.Advance 17_000_000L
    check "DCN1 rejects misaligned surface and clears pending"
        (dcnDev.Lint.Count = lint0 + 1 && dcnFront () = lockImmAddr && dcnRreg flip >>> 31 = 0u) "misaligned flip accepted or hung"
    dcnWreg pitchReg 1022u // 1023 px < 1024 px minimum
    dcnWreg high (uint32 (immAddr >>> 32))
    dcnWreg low (uint32 immAddr)
    dcnClock.Advance 17_000_000L
    check "DCN1 rejects narrow pitch and keeps prior front buffer"
        (dcnFront () = lockImmAddr && dcnRreg flip >>> 31 = 0u) "narrow pitch accepted"
    dcnWreg pitchReg 1087u
    let oobAddr = mcOf (16UL * 1048576UL - 4096UL)
    dcnWreg high (uint32 (oobAddr >>> 32))
    dcnWreg low (uint32 oobAddr)
    dcnClock.Advance 17_000_000L
    check "DCN1 rejects out-of-VRAM surface and keeps prior front buffer"
        (dcnFront () = lockImmAddr && dcnRreg flip >>> 31 = 0u) "out-of-VRAM flip accepted"

    // ---- SDMA4 POLL_REGMEM MEM_POLL + bit 26 must not clobber MMIO register
    let pollTarget = wbOff + 0x400UL
    let pollLo, pollHi = uint32 (mcOf pollTarget), uint32 (mcOf pollTarget >>> 32)
    host.W32(phys pollTarget, 0x7777u)
    host.W32(phys pollTarget + 4UL, 0u)
    let pollLintBefore = dev.Lint.Count
    let pollAndFence =
        [| 0xB4000008u; pollLo; pollHi; 0x7777u; 0xFFFFFFFFu; 0x10u // MEM_POLL=1, HDP_FLUSH=1 (bit 26), FUNC=EQ
           5u; pollLo + 4u; pollHi; 0xABCD1234u |]
    putIb (sdmaRing + copyEnd) pollAndFence
    let pollEnd = copyEnd + uint64 (pollAndFence.Length * 4)
    doorbell64 0x1E0 pollEnd
    settle ()
    check "SDMA POLL_REGMEM with MEM_POLL ignores HDP_FLUSH bit"
        (host.R32(phys pollTarget + 4UL) = 0xABCD1234u && dev.Lint.Count = pollLintBefore)
        "memory poll clobbered MMIO register"

    // ---- GFX9 ATOMIC_MEM + COPY_DATA(SRC_SEL=6) + COND_EXEC on HIQ + UNMAP_QUEUES
    let atomDst = wbOff + 0x500UL
    let adLo, adHi = uint32 (mcOf atomDst), uint32 (mcOf atomDst >>> 32)
    host.W32(phys atomDst, 0x20u)
    host.W32(phys atomDst + 4UL, 0u)
    host.W32(phys atomDst + 8UL, 0x11u)
    host.W32(phys atomDst + 12UL, 0x22u)
    host.W32(phys atomDst + 16UL, 0u) // COND_EXEC false flag
    let gfxAtomStart = start + uint64 gated.Length
    let gfxAtom =
        [| 0xC0071E00u; 0x0Fu; adLo; adHi; 5u; 0u; 0u; 0u; 0u // ATOMIC_MEM ADD +5
           0xC0044000u; (5u <<< 8) ||| 6u; 0u; 0u; adLo + 4u; adHi |] // COPY_DATA atomic return -> mem
    putIb (gfxRing + gfxAtomStart * 4UL) gfxAtom
    doorbell64 0x116 (gfxAtomStart + uint64 gfxAtom.Length)
    settle ()
    check "GFX9 ATOMIC_MEM returns old value via COPY_DATA SRC_SEL=6"
        (host.R32(phys atomDst) = 0x25u && host.R32(phys atomDst + 4UL) = 0x20u) "wrong atomic result or return copy"

    // COND_EXEC on HIQ: skip first write (flag=0), execute second write (flag=1).
    let hiqCond =
        [| 0xC0032200u; adLo + 16u; adHi; 0u; 5u
           0xC0033700u; 5u <<< 8; adLo + 8u; adHi; 0xBADu
           0xC0032200u; adLo; adHi; 0u; 5u
           0xC0033700u; 5u <<< 8; adLo + 12u; adHi; 0x600Du |]
    let hiqCondOff = uint64 hiqPacket.Length
    hiqCond |> Array.iteri (fun i d -> host.W32(phys hiq + (hiqCondOff + uint64 i) * 4UL, d))
    // Wait on partial skip block first (only header + 2 dwords of the 5-dword body).
    doorbell64 0x330 (hiqCondOff + 8UL)
    settle ()
    let partialStalled = host.R32(phys atomDst + 8UL) = 0x11u && host.R32(phys atomDst + 12UL) = 0x22u
    doorbell64 0x330 (hiqCondOff + uint64 hiqCond.Length)
    settle ()
    check "KIQ/HIQ COND_EXEC waits for full skip block then skips and executes"
        (partialStalled && host.R32(phys atomDst + 8UL) = 0x11u && host.R32(phys atomDst + 12UL) = 0x600Du)
        "COND_EXEC did not stall, skip or execute properly"

    // UNMAP_QUEUES clears ACTIVE and writes back rptr/wptr into MQD.
    let unmap = [| 0xC004A300u; 0u; 0x330u <<< 2; 0u; 0u; 0u |]
    let kiqUnmapOff = uint64 map.Length
    unmap |> Array.iteri (fun i d -> host.W32(phys kiq + (kiqUnmapOff + uint64 i) * 4UL, d))
    doorbell64 0x40 (kiqUnmapOff + uint64 unmap.Length)
    settle ()
    let mqdRptr = host.R32(phys mqd + 138UL * 4UL)
    let mqdWptr = host.R32(phys mqd + 182UL * 4UL)
    check "KIQ UNMAP_QUEUES writes back HIQ rptr and wptr"
        (mqdRptr = uint32 (hiqCondOff + uint64 hiqCond.Length) && mqdWptr = mqdRptr)
        $"mqd rptr={mqdRptr} wptr={mqdWptr}"

    // ---- Error handling & fault isolation (on a dedicated errDev instance)
    let errHost = TestHost(64 * 1048576)
    let errClock = ManualClock()
    let errDev = AmdApu(opts, errHost, errClock)
    errDev.Reset()
    let eBuf = Array.zeroCreate<byte> 8
    let ewreg dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(eBuf, 0, 4), v) |> ignore
        errDev.BarWrite(5, uint64 dw * 4UL, eBuf, 4)
    let erreg dw =
        errDev.BarRead(5, uint64 dw * 4UL, eBuf, 4)
        BitConverter.ToUInt32(eBuf, 0)
    let edoorbell64 dw (v: uint64) =
        BitConverter.TryWriteBytes(Span(eBuf, 0, 8), v) |> ignore
        errDev.BarWrite(2, uint64 dw * 4UL, eBuf, 8)
    let eSettle () = errClock.Advance 1_000_000L
    // Load firmware directly for SDMA + GFX9 ME/PFP/MEC.
    ewreg Sdma0.SDMA0_UCODE_DATA 1u
    ewreg Gc.CP_ME_RAM_DATA 1u
    ewreg Gc.CP_PFP_UCODE_DATA 1u
    ewreg Gc.CP_MEC_ME1_UCODE_DATA 1u
    ewreg Nbio.RCC_DOORBELL_APER_EN 1u
    ewreg Nbio.BIF_SDMA0_DOORBELL_RANGE ((0x1E0u <<< 2) ||| (4u <<< 16) ||| 0x10000000u)
    // SDMA4: invalid subwindow element shift, unmapped VMID1 IB fault, unknown opcode skip.
    let eRing, eWb = 0x600000UL, 0x700000UL
    let eWbLo, eWbHi = uint32 (mcOf eWb), uint32 (mcOf eWb >>> 32)
    ewreg Sdma0.SDMA0_GFX_RB_CNTL (11u <<< 1)
    ewreg Sdma0.SDMA0_GFX_RB_BASE (uint32 (mcOf eRing >>> 8))
    ewreg Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (mcOf eRing >>> 40))
    ewreg Sdma0.SDMA0_GFX_DOORBELL (1u <<< 28)
    ewreg Sdma0.SDMA0_GFX_DOORBELL_OFFSET (0x1E0u <<< 2)
    ewreg Sdma0.SDMA0_F32_CNTL 0u
    ewreg Sdma0.SDMA0_GFX_RB_CNTL ((11u <<< 1) ||| 1u)
    ewreg Sdma0.SDMA0_GFX_IB_CNTL 1u
    let badSdma =
        [| (5u <<< 29) ||| 0x401u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u // invalid shift=5
           (1u <<< 16) ||| 4u; 0x1000u; 0u; 4u; 0u; 0u // INDIRECT VMID1 unmapped fault
           0xFFu // unknown opcode (skips 1 dword)
           5u; eWbLo; eWbHi; 0xE220u |]
    badSdma |> Array.iteri (fun i d -> errHost.W32(phys eRing + uint64 (4 * i), d))
    edoorbell64 0x1E0 (uint64 (badSdma.Length * 4))
    eSettle ()
    check "SDMA4 rejects bad subwin shift, latches IB fault, skips unknown opcode"
        (errHost.R32(phys eWb) = 0xE220u && (erreg Mmhub.VM_L2_PROTECTION_FAULT_STATUS &&& (1u <<< 8)) <> 0u)
        $"wb=0x{errHost.R32(phys eWb):x} mmFault=0x{erreg Mmhub.VM_L2_PROTECTION_FAULT_STATUS:x}"
    // GFX9: DISPATCH_DIRECT, invalid SET_PREDICATION, invalid WAIT_REG_MEM64, unmapped MQD.
    let eGfxRing = 0x800000UL
    ewreg Gc.CP_RB0_CNTL 10u
    ewreg Gc.CP_RB0_BASE (uint32 (mcOf eGfxRing >>> 8))
    ewreg Gc.CP_RB0_BASE_HI (uint32 (mcOf eGfxRing >>> 40))
    ewreg Gc.CP_RB_DOORBELL_CONTROL ((0x116u <<< 2) ||| (1u <<< 30))
    ewreg Gc.CP_ME_CNTL 0u
    let eGfxBad =
        [| 0xC0021500u; 1u; 1u; 1u // DISPATCH_DIRECT -> pm4_dispatch
           0xC0022000u; (5u <<< 16); 0u; 0u // SET_PREDICATION invalid kind 5
           0xC0079300u; 0x03u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |] // WAIT_REG_MEM64 space=0 invalid
    eGfxBad |> Array.iteri (fun i d -> errHost.W32(phys eGfxRing + uint64 (4 * i), d))
    let lintBeforeGfx = errDev.Lint.Count
    edoorbell64 0x116 (uint64 eGfxBad.Length)
    eSettle ()
    // Unmapped MQD via KIQ (MAP_QUEUES is KIQ-only).
    let eKiqRing = 0x810000UL
    let eKiqMap = [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 18); 0x340u <<< 2; 0x1000u; 0x1000u; 0u; 0u |]
    eKiqMap |> Array.iteri (fun i d -> errHost.W32(phys eKiqRing + uint64 (4 * i), d))
    ewreg Gc.CP_MEC_CNTL 0u
    ewreg Gc.RLC_CP_SCHEDULERS (1u <<< 5)
    ewreg Gc.GRBM_GFX_CNTL (1u <<< 2)
    ewreg Gc.CP_HQD_PQ_BASE (uint32 (mcOf eKiqRing >>> 8))
    ewreg Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOf eKiqRing >>> 40))
    ewreg Gc.CP_HQD_PQ_CONTROL 4u
    ewreg Gc.CP_HQD_PQ_DOORBELL_CONTROL ((1u <<< 30) ||| (0x41u <<< 2))
    ewreg Gc.CP_HQD_VMID 0u
    ewreg Gc.CP_HQD_ACTIVE 1u
    edoorbell64 0x41 (uint64 eKiqMap.Length)
    eSettle ()
    check "GFX9 reports dispatch, invalid predication, invalid wait64, and MQD fault"
        (errDev.Lint.Count >= lintBeforeGfx + 4 && (erreg Gc.VM_L2_PROTECTION_FAULT_STATUS &&& (1u <<< 8)) <> 0u)
        $"lint delta={errDev.Lint.Count - lintBeforeGfx} gfxFault=0x{erreg Gc.VM_L2_PROTECTION_FAULT_STATUS:x}"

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

let testNavi22GfxHubAndSdma52 () =
    let dev = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    let buf = Array.zeroCreate<byte> 4
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    // GFXHUB v2.1 aperture defaults & invalidation ACK
    let l2Status = get (gcOff Navi22Regs.GCVM_L2_STATUS)
    let agpBot = get (gcOff Navi22Regs.GCMC_VM_AGP_BOT)
    let agpTop = get (gcOff Navi22Regs.GCMC_VM_AGP_TOP)
    let sysHi = get (gcOff Navi22Regs.GCMC_VM_SYSTEM_APERTURE_HIGH_ADDR)
    set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + 17)) 0x00F80005u
    let invAck = get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 17))
    check "Navi GFXHUB v2.1 defaults and invalidation ACK"
        (l2Status = 0u && agpBot = 0xFFFFFFu && agpTop = 0u &&
         sysHi = uint32 ((dev.VramSize - 1UL) >>> 18) && invAck = 5u)
        $"l2={l2Status} agp=[{agpBot:x},{agpTop:x}] sysHi={sysHi:x} ack={invAck:x}"
    // VMID0 translation: VRAM direct, AGP window, fault latch + MORE_FAULTS + clear
    let vramOk = dev.TranslateVmid0 0x123456UL = Some 0x123456UL
    let fault1 = dev.TranslateVmid0 (dev.VramSize + 0x2000UL)
    let fs1 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let fa1 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let fault2 = dev.TranslateVmid0 (dev.VramSize + 0x4000UL)
    let fs2 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let fsCleared = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    set (gcOff Navi22Regs.GCMC_VM_AGP_BOT) 0x400u
    set (gcOff Navi22Regs.GCMC_VM_AGP_TOP) 0x4FFu
    set (gcOff Navi22Regs.GCMC_VM_AGP_BASE) 0x800u
    let agpOk = dev.TranslateVmid0 ((0x400UL <<< 24) + 0x100UL) = Some ((0x800UL <<< 24) + 0x100UL)
    // Enabling GART without attached lmem faults cleanly instead of reading garbage.
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32) 0x1000u
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32) 0x100Fu
    set (gcOff Navi22Regs.GCVM_CONTEXT0_CNTL) 1u
    let gartFault = dev.TranslateVmid0 (0x1000UL <<< 12)
    check "Navi GFXHUB v2.1 VMID0 aperture, AGP, GART fault and clear"
        (vramOk && fault1.IsNone && fault2.IsNone &&
         (fs1 &&& (1u <<< 8)) <> 0u && fa1 = uint32 ((dev.VramSize + 0x2000UL) >>> 12) &&
         (fs2 &&& 1u) <> 0u && fsCleared = 0u && agpOk && gartFault.IsNone)
        $"fs1={fs1:x} fs2={fs2:x} cleared={fsCleared:x} agpOk={agpOk}"
    // SDMA v5.2 instances 0 & 1 halted/idle at reset, independent ucode tracking
    let s0F32 = get (gcOff Navi22Regs.SDMA0_F32_CNTL)
    let s0Stat = get (gcOff Navi22Regs.SDMA0_STATUS_REG)
    let s1F32 = get (gcOff (Navi22Regs.SDMA0_F32_CNTL + Navi22Regs.SDMA_INSTANCE_STRIDE))
    let s1Stat = get (gcOff (Navi22Regs.SDMA0_STATUS_REG + Navi22Regs.SDMA_INSTANCE_STRIDE))
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 0x1111u
    let onlySdma0 = dev.SdmaUcodeLoaded 0 && not (dev.SdmaUcodeLoaded 1)
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 0x2222u
    let bothLoaded = dev.SdmaUcodeLoaded 0 && dev.SdmaUcodeLoaded 1
    dev.Reset()
    check "Navi SDMA v5.2 instance registers and ucode tracking reset"
        (s0F32 = 1u && s0Stat = 1u && s1F32 = 1u && s1Stat = 1u &&
         onlySdma0 && bothLoaded &&
         not (dev.SdmaUcodeLoaded 0) && not (dev.SdmaUcodeLoaded 1) &&
         get (gcOff Navi22Regs.GCMC_VM_AGP_BOT) = 0xFFFFFFu)
        "SDMA v5.2 reset or ucode isolation failed"

let testNavi22Psp11AndSmu11 () =
    let dev = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty, true)
    let buf = Array.zeroCreate<byte> 4
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    // PSP v11 bootloader + ring handshake
    let blInit = get (mpOff Navi22Regs.MP0_C2PMSG_35)
    let sosCold = get (mpOff Navi22Regs.MP0_C2PMSG_81)
    set (mpOff Navi22Regs.MP0_C2PMSG_36) 0x10u
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SYSDRV
    let afterSysdrv = not dev.PspSosAlive && get (mpOff Navi22Regs.MP0_C2PMSG_35) = 0x80000000u
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    let afterSos = dev.PspSosAlive && get (mpOff Navi22Regs.MP0_C2PMSG_81) = 1u &&
                   get (mpOff Navi22Regs.MP0_C2PMSG_64) = 0x80000000u
    set (mpOff Navi22Regs.MP0_C2PMSG_69) 0x200000u
    set (mpOff Navi22Regs.MP0_C2PMSG_70) 0x1u
    set (mpOff Navi22Regs.MP0_C2PMSG_71) 0x20u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    let smallRejected = not dev.PspKmRingActive
    set (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    let ringUp = dev.PspKmRingActive && dev.PspKmRingBase = 0x100200000UL &&
                 get (mpOff Navi22Regs.MP0_C2PMSG_64) = (0x80000000u ||| Navi22Regs.PSP_CMD_INIT_GPCOM_RING)
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let wptrOk = dev.PspKmRingWptr = 16u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS
    let ringDown = not dev.PspKmRingActive
    check "Navi PSP v11 opt-in bootloader and KM ring handshake"
        (blInit = 0x80000000u && sosCold = 0u && afterSysdrv && afterSos &&
         smallRejected && ringUp && wptrOk && ringDown)
        $"bl={blInit:x} sos={sosCold} sys={afterSysdrv} afterSos={afterSos} ringUp={ringUp} wptr={wptrOk}"
    // SMU v11 minimal mailbox
    let smu msg arg =
        set (mpOff Navi22Regs.MP1_C2PMSG_90) 0u
        set (mpOff Navi22Regs.MP1_C2PMSG_82) arg
        set (mpOff Navi22Regs.MP1_C2PMSG_66) msg
        get (mpOff Navi22Regs.MP1_C2PMSG_90), get (mpOff Navi22Regs.MP1_C2PMSG_82)
    let rReset = get (mpOff Navi22Regs.MP1_C2PMSG_90)
    let rTest, vTest = smu Navi22Regs.PPSMC_MSG_TestMessage 0x41u
    let rIf, vIf = smu Navi22Regs.PPSMC_MSG_GetDriverIfVersion 0u
    let rVer, vVer = smu Navi22Regs.PPSMC_MSG_GetSmuVersion 0u
    smu Navi22Regs.PPSMC_MSG_SetDriverDramAddrHigh 0xABu |> ignore
    smu Navi22Regs.PPSMC_MSG_SetDriverDramAddrLow 0x12345678u |> ignore
    smu Navi22Regs.PPSMC_MSG_AllowGfxOff 0u |> ignore
    let gfxOffOn = dev.SmuGfxOffAllowed
    smu Navi22Regs.PPSMC_MSG_DisallowGfxOff 0u |> ignore
    let rUnk, _ = smu 0xFFu 0u
    dev.Reset()
    check "Navi SMU v11 opt-in mailbox and reset"
        (rReset = 1u && rTest = 1u && vTest = 0x42u &&
         rIf = 1u && vIf = Navi22Regs.SMU11_DRIVER_IF_VERSION_NAVY_FLOUNDER &&
         rVer = 1u && vVer <> 0u && gfxOffOn && not dev.SmuGfxOffAllowed &&
         rUnk = Navi22Regs.PPSMC_Result_UnknownCmd &&
         not dev.PspSosAlive && not dev.PspKmRingActive && dev.SmuDramAddr = 0UL &&
         get (mpOff Navi22Regs.MP1_C2PMSG_90) = 1u)
        $"rReset={rReset} vTest={vTest:x} vIf={vIf:x} vVer={vVer:x} rUnk={rUnk:x}"

let testNavi22SparseAndPageWalk () =
    let host = TestHost(0)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 4
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    // Sparse memory cross-page R/W, bounds check, discovery ready, indirect > 4 GiB.
    let pattern = Array.init 32 (fun i -> byte (i * 3 + 7))
    let crossAddr = 0x2_0000_0FF0UL // 8 GiB + 4096 - 16 (crosses 4 KiB page boundary)
    let wrOk = mem.WriteBytes(crossAddr, pattern, 0, pattern.Length)
    let rd = Array.zeroCreate<byte> pattern.Length
    let rdOk = mem.ReadBytes(crossAddr, rd, 0, rd.Length)
    let untouched = mem.Read64(0x1_5000_0000UL)
    let oob = mem.ReadBytes(dev.VramSize - 4UL, rd, 0, 8)
    let ready = get (mpOff Navi22Regs.MP0_C2PMSG_33)
    let highAddr = 0x1_8000_0100UL
    mem.Write32(highAddr, 0xCAFEBABEu)
    set 24UL (uint32 (highAddr >>> 31))
    set 0UL (0x80000000u ||| (uint32 highAddr &&& 0x7FFFFFFFu))
    let indirectHi = get 4UL
    check "Navi sparse 12 GiB memory supports cross-page R/W, discovery, and indirect > 4 GiB"
        (wrOk && rdOk && rd = pattern && untouched = 0UL && not oob &&
         ready = 0x80000000u && indirectHi = 0xCAFEBABEu && mem.AllocatedPages <= 8)
        $"wr={wrOk} rd={rdOk} oob={oob} ready={ready:x} hi={indirectHi:x} pages={mem.AllocatedPages}"
    // Flat GART (depth = 0)
    let gartPt = 0x0100_0000UL
    let flatStart = 0x0010_0000UL
    let flatEnd = 0x0010_FFFFUL
    mem.Write64(gartPt + 3UL * 8UL, 0x0200_5000UL ||| 1UL) // page 3 -> phys 0x0200_5000
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32) (uint32 gartPt)
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32) (uint32 (gartPt >>> 32))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32) (uint32 (flatStart >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32) (uint32 (flatStart >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32) (uint32 (flatEnd >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32) (uint32 (flatEnd >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_CNTL) 1u // ENABLE_CONTEXT, depth=0
    let flatHit = dev.TranslateVmid0 (flatStart + 0x3456UL) = Some 0x0200_5456UL
    let flatMiss = dev.TranslateVmid0 (flatStart + 0x4000UL)
    let flatFault = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    // 4-level walk (depth = 3, block_size = 0 => 9-bit PTB, PDB0@21, PDB1@30, PDB2@39)
    let pdb2 = 0x0300_0000UL
    let pdb1 = 0x0300_1000UL
    let pdb0 = 0x0300_2000UL
    let ptb  = 0x0300_3000UL
    let vaStart = 0x0080_0000_0000UL // 512 GiB base (48-bit VA space)
    let vaEnd   = 0x0FFF_FFFF_FFFFUL // 16 TiB end (covers PDB2 indices 0..30)
    let vaOff = (2UL <<< 39) + (3UL <<< 30) + (4UL <<< 21) + (5UL <<< 12) + 0x789UL
    mem.Write64(pdb2 + 2UL * 8UL, pdb1 ||| 1UL)
    mem.Write64(pdb1 + 3UL * 8UL, pdb0 ||| 1UL)
    mem.Write64(pdb0 + 4UL * 8UL, ptb  ||| 1UL)
    mem.Write64(ptb  + 5UL * 8UL, 0x0500_A000UL ||| 1UL)
    // Huge-page PDE at PDB0 index 6 (2 MiB leaf, bit 54 = AMDGPU_PDE_PTE)
    let huge2mOff = (2UL <<< 39) + (3UL <<< 30) + (6UL <<< 21) + 0x12_3456UL
    mem.Write64(pdb0 + 6UL * 8UL, 0x0600_0000UL ||| (1UL <<< 54) ||| 1UL)
    // Huge-page PDE at PDB1 index 7 (1 GiB leaf, bit 54 = AMDGPU_PDE_PTE)
    let huge1gOff = (2UL <<< 39) + (7UL <<< 30) + 0x0123_4567UL
    mem.Write64(pdb1 + 7UL * 8UL, 0x4000_0000UL ||| (1UL <<< 54) ||| 1UL)
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32) (uint32 pdb2)
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32) (uint32 (pdb2 >>> 32))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32) (uint32 (vaStart >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32) (uint32 (vaStart >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32) (uint32 (vaEnd >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32) (uint32 (vaEnd >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_CNTL) (1u ||| (3u <<< 1)) // ENABLE_CONTEXT | PAGE_TABLE_DEPTH=3
    let walk4Hit = dev.TranslateVmid0 (vaStart + vaOff) = Some 0x0500_A789UL
    let huge2mHit = dev.TranslateVmid0 (vaStart + huge2mOff) = Some 0x0612_3456UL
    let huge1gHit = dev.TranslateVmid0 (vaStart + huge1gOff) = Some 0x4123_4567UL
    let badVa = vaStart + (9UL <<< 39) + 0x1000UL
    let badPde = dev.TranslateVmid0 badVa
    let badFaultStatus = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let badFaultLo = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let badFaultHi = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let badFaultGfn = uint64 badFaultLo ||| (uint64 badFaultHi <<< 32)
    check "Navi GFXHUB v2.1 flat GART and 4-level PDE/PTE walk (incl. 2 MiB/1 GiB huge pages & faults)"
        (flatHit && flatMiss.IsNone && (flatFault &&& (1u <<< 8)) <> 0u &&
         walk4Hit && huge2mHit && huge1gHit && badPde.IsNone &&
         (badFaultStatus &&& (1u <<< 8)) <> 0u && badFaultGfn = (badVa >>> 12) &&
         mem.AllocatedPages < 32)
        $"flat={flatHit} walk4={walk4Hit} h2m={huge2mHit} h1g={huge1gHit} fault={badFaultStatus:x} gfn={badFaultGfn:x} pages={mem.AllocatedPages}"

let testNavi22Psp11RingAndSdma52 () =
    // Verify default 3-arg cold Navi22 ignores BAR 2 doorbell writes.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let dbBuf = Array.zeroCreate<byte> 8
    BitConverter.TryWriteBytes(Span(dbBuf), 32UL) |> ignore
    cold.BarWrite(2, 0x40UL, dbBuf, 8)
    let coldIntact = not cold.PspSosAlive && cold.SdmaExecuted 0 = 0L

    let host = TestHost(0)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let doorbell (dwOff: int) (wptrBytes: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), wptrBytes) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)

    // Boot PSP v11 and initialize a 128-byte (2-slot) GPCOM ring to exercise wrap-around.
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    let ringBase = 0x1000_0000UL
    let ringSize = 128u // 2 x 64-byte frames
    let cmdAddr = 0x1000_1000UL
    let fenceAddr = 0x1000_2000UL
    let tmrAddr = 0x1010_0000UL
    let fwSrcAddr = 0x1020_0000UL
    let fwImg = Array.init 256 (fun i -> byte (0xA0 + (i &&& 0x3F)))
    BitConverter.TryWriteBytes(Span(fwImg, 0, 4), 0x00520201u) |> ignore
    mem.WriteBytes(fwSrcAddr, fwImg, 0, fwImg.Length) |> ignore
    set (mpOff Navi22Regs.MP0_C2PMSG_69) (uint32 ringBase)
    set (mpOff Navi22Regs.MP0_C2PMSG_70) (uint32 (ringBase >>> 32))
    set (mpOff Navi22Regs.MP0_C2PMSG_71) ringSize
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    let mutable pspWptr = 0u
    let submitPsp (cmdId: uint32) (a0: uint32) (a1: uint32) (a2: uint32) (a3: uint32) (fenceVal: uint32) =
        let cmd = Array.zeroCreate<byte> 1024
        BitConverter.TryWriteBytes(Span(cmd, 0, 4), 1024u) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 4, 4), Navi22Regs.PSP_GFX_CMD_BUF_VERSION) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 8, 4), cmdId) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 28, 4), a0) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 32, 4), a1) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 36, 4), a2) |> ignore
        BitConverter.TryWriteBytes(Span(cmd, 40, 4), a3) |> ignore
        mem.WriteBytes(cmdAddr, cmd, 0, cmd.Length) |> ignore
        let slot = ringBase + uint64 (pspWptr % (ringSize / 4u)) * 4UL
        mem.Write32(slot + 0UL, uint32 cmdAddr)
        mem.Write32(slot + 4UL, uint32 (cmdAddr >>> 32))
        mem.Write32(slot + 8UL, 1024u)
        mem.Write32(slot + 12UL, uint32 fenceAddr)
        mem.Write32(slot + 16UL, uint32 (fenceAddr >>> 32))
        mem.Write32(slot + 20UL, fenceVal)
        pspWptr <- pspWptr + 16u
        set (mpOff Navi22Regs.MP0_C2PMSG_67) pspWptr
        mem.Read32(cmdAddr + 864UL), mem.Read32(cmdAddr + 872UL), mem.Read32(cmdAddr + 876UL), mem.Read32 fenceAddr

    // 1. Misaligned SETUP_TMR rejected
    let badTmrSt, _, _, badTmrFence = submitPsp Navi22Regs.GFX_CMD_ID_SETUP_TMR (uint32 (tmrAddr + 128UL)) 0u 0x2000u 0u 11u
    // 2. Valid 8 KiB SETUP_TMR
    let tmrSt, _, _, tmrFence = submitPsp Navi22Regs.GFX_CMD_ID_SETUP_TMR (uint32 tmrAddr) (uint32 (tmrAddr >>> 32)) 0x2000u 0u 12u
    // 3. LOAD_IP_FW SDMA0 (wraps ring slot 0)
    let fwSt, fwLo, fwHi, fwFence =
        submitPsp Navi22Regs.GFX_CMD_ID_LOAD_IP_FW (uint32 fwSrcAddr) (uint32 (fwSrcAddr >>> 32)) (uint32 fwImg.Length) (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) 13u
    let tmrCopy = Array.zeroCreate<byte> fwImg.Length
    let fwDst = uint64 fwLo ||| (uint64 fwHi <<< 32)
    mem.ReadBytes(fwDst, tmrCopy, 0, tmrCopy.Length) |> ignore
    // 4. Oversized LOAD_IP_FW rejected without overwriting SDMA1
    let bigFwSt, _, _, bigFwFence =
        submitPsp Navi22Regs.GFX_CMD_ID_LOAD_IP_FW (uint32 fwSrcAddr) 0u 0x4000u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA1) 14u
    // 5. Unsupported command rejected
    let unkSt, _, _, unkFence = submitPsp 0x99u 0u 0u 0u 0u 15u
    let sdma0Fw = dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0
    check "Navi PSP v11 GPCOM ring executes SETUP_TMR, LOAD_IP_FW, wrap-around, and status checks"
        (coldIntact &&
         badTmrSt = Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM && badTmrFence = 11u &&
         tmrSt = 0u && tmrFence = 12u && dev.PspTmrBase = tmrAddr && dev.PspTmrSize = 0x2000UL &&
         fwSt = 0u && fwFence = 13u && fwDst = tmrAddr && tmrCopy = fwImg &&
         dev.SdmaUcodeLoaded 0 && not (dev.SdmaUcodeLoaded 1) &&
         sdma0Fw.IsSome && sdma0Fw.Value.Version = 0x00520201u &&
         bigFwSt = Navi22Regs.PSP_GFX_STATUS_NO_MEM && bigFwFence = 14u &&
         unkSt = Navi22Regs.PSP_GFX_STATUS_UNSUPPORTED && unkFence = 15u &&
         dev.PspCommands = 5 && dev.PspFailures = 3)
        $"badTmr={badTmrSt:x} tmr={tmrSt:x} fw={fwSt:x} big={bigFwSt:x} unk={unkSt:x} cmds={dev.PspCommands} fails={dev.PspFailures}"

    // Configure 4-level GART mapping for SDMA v5.2 ring, WB, IB, and cross-page copy buffers.
    let pdb2, pdb1, pdb0, ptb = 0x0400_0000UL, 0x0400_1000UL, 0x0400_2000UL, 0x0400_3000UL
    let vaBase = 0x0040_0000_0000UL
    mem.Write64(pdb2, pdb1 ||| 1UL)
    mem.Write64(pdb1, pdb0 ||| 1UL)
    mem.Write64(pdb0, ptb  ||| 1UL)
    // Map pages 0..6 to non-contiguous physical VRAM frames; leave page 7 unmapped for fault test.
    let physPages = [| 0x1100_0000UL; 0x1105_0000UL; 0x1102_0000UL; 0x1109_0000UL; 0x1101_0000UL; 0x110B_0000UL; 0x1104_0000UL |]
    for i = 0 to physPages.Length - 1 do
        mem.Write64(ptb + uint64 i * 8UL, physPages.[i] ||| 1UL)
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32) (uint32 pdb2)
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32) (uint32 (pdb2 >>> 32))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32) (uint32 (vaBase >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32) (uint32 (vaBase >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32) (uint32 ((vaBase + 0xFFFFFUL) >>> 12))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32) (uint32 ((vaBase + 0xFFFFFUL) >>> 44))
    set (gcOff Navi22Regs.GCVM_CONTEXT0_CNTL) (1u ||| (3u <<< 1))

    // SDMA0 ring @ page 0, WB @ page 1, src @ page 2..3 (cross-page), dst @ page 4..5 (cross-page), IB @ page 6.
    let rbVa  = vaBase + 0x0000UL
    let wbVa  = vaBase + 0x1000UL
    let srcVa = vaBase + 0x2FF0UL // crosses into page 3
    let dstVa = vaBase + 0x4FF0UL // crosses into page 5
    let ibVa  = vaBase + 0x6000UL
    let pollVa = wbVa + 0x100UL
    let ibFenceVa = wbVa + 0x110UL
    let mainFenceVa = wbVa + 0x120UL
    let fillVa = vaBase + 0x4000UL
    let badDstVa = vaBase + 0x7000UL // unmapped page 7

    // Seed RB_SIZE = 2048 bytes (4 << 9) and enable SDMA0 with doorbell at dword 0x10.
    let rbCntl = 1u ||| (9u <<< 1) ||| (1u <<< 12) // RB_ENABLE | 2048B | RPTR_WRITEBACK_ENABLE
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbVa >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbVa >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 wbVa)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 (wbVa >>> 32))
    set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_CNTL) 1u // TRAP_ENABLE
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x10u <<< 2)
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) rbCntl
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u // unhalt

    // SDMA1 must remain idle/unexecuted without firmware even if kicked.
    let s1d = Navi22Regs.SDMA_INSTANCE_STRIDE
    set (gcOff (Navi22Regs.SDMA0_GFX_RB_BASE + s1d)) (uint32 (rbVa >>> 8))
    set (gcOff (Navi22Regs.SDMA0_GFX_RB_BASE_HI + s1d)) (uint32 (rbVa >>> 40))
    set (gcOff (Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET + s1d)) (0x20u <<< 2)
    set (gcOff (Navi22Regs.SDMA0_GFX_DOORBELL + s1d)) (1u <<< 28)
    set (gcOff (Navi22Regs.SDMA0_GFX_RB_CNTL + s1d)) (1u ||| (9u <<< 1))
    set (gcOff (Navi22Regs.SDMA0_F32_CNTL + s1d)) 0u
    doorbell 0x20 16UL
    let sdma1Skipped = dev.SdmaExecuted 1 = 0L && dev.SdmaRptr 1 = 0UL

    // Build IB: POLL_REGMEM (wait for pollVa == 0xBEEFu) then FENCE(ibFenceVa, 0x7777u).
    let ibPkts =
        [| 8u ||| (3u <<< 28) ||| 0x80000000u; uint32 pollVa; uint32 (pollVa >>> 32); 0xBEEFu; 0xFFFFFFFFu; 0u
           5u; uint32 ibFenceVa; uint32 (ibFenceVa >>> 32); 0x7777u |]
    let ibBytes = Array.zeroCreate<byte> (ibPkts.Length * 4)
    Buffer.BlockCopy(ibPkts, 0, ibBytes, 0, ibBytes.Length)
    mem.WriteBytes(physPages.[6], ibBytes, 0, ibBytes.Length) |> ignore

    // Build ring: NOP, WRITE_LINEAR (8 dwords across src page 2->3), COPY_LINEAR (32B src->dst across page 4->5),
    // CONST_FILL (16B dword pattern), FENCE, TRAP, INDIRECT (blocks on POLL_REGMEM), FENCE(mainFenceVa).
    let rbList = Collections.Generic.List<uint32>()
    rbList.Add(0u) // NOP
    rbList.Add(2u); rbList.Add(uint32 srcVa); rbList.Add(uint32 (srcVa >>> 32)); rbList.Add(7u) // 8 dwords
    for i = 0 to 7 do rbList.Add(0x11220000u + uint32 i)
    rbList.Add(1u); rbList.Add(31u); rbList.Add(0u) // COPY_LINEAR 32 bytes
    rbList.Add(uint32 srcVa); rbList.Add(uint32 (srcVa >>> 32))
    rbList.Add(uint32 dstVa); rbList.Add(uint32 (dstVa >>> 32))
    rbList.Add(11u ||| (2u <<< 30)); rbList.Add(uint32 fillVa); rbList.Add(uint32 (fillVa >>> 32)); rbList.Add(0x5A5A3344u); rbList.Add(15u)
    rbList.Add(5u); rbList.Add(uint32 mainFenceVa); rbList.Add(uint32 (mainFenceVa >>> 32)); rbList.Add(0x1234u)
    rbList.Add(6u); rbList.Add(0u) // TRAP
    rbList.Add(4u); rbList.Add(uint32 ibVa); rbList.Add(uint32 (ibVa >>> 32)); rbList.Add(uint32 ibPkts.Length); rbList.Add(0u); rbList.Add(0u)
    rbList.Add(5u); rbList.Add(uint32 mainFenceVa); rbList.Add(uint32 (mainFenceVa >>> 32)); rbList.Add(0x5678u)

    let rbArr = rbList.ToArray()
    let rbBytes = Array.zeroCreate<byte> (rbArr.Length * 4)
    Buffer.BlockCopy(rbArr, 0, rbBytes, 0, rbBytes.Length)
    mem.WriteBytes(physPages.[0], rbBytes, 0, rbBytes.Length) |> ignore

    doorbell 0x10 (uint64 rbBytes.Length)
    // Verify copy across non-contiguous physical pages 4 & 5, fill, trap, WB rptr, and IB poll block.
    let copyOk =
        mem.Read32(physPages.[4] + 0xFF0UL) = 0x11220000u &&
        mem.Read32(physPages.[4] + 0xFFCUL) = 0x11220003u &&
        mem.Read32(physPages.[5] + 0x000UL) = 0x11220004u &&
        mem.Read32(physPages.[5] + 0x00CUL) = 0x11220007u
    let fillOk =
        mem.Read32(physPages.[4] + 0x000UL) = 0x5A5A3344u &&
        mem.Read32(physPages.[4] + 0x00CUL) = 0x5A5A3344u
    let blockedWhilePolling =
        dev.SdmaBlocked 0 &&
        get (gcOff Navi22Regs.SDMA0_STATUS_REG) = 0u &&
        mem.Read32(physPages.[1] + 0x110UL) = 0u &&
        mem.Read32(physPages.[1] + 0x120UL) = 0x1234u &&
        dev.SdmaTraps 0 = 1L &&
        host.Vectors.Count = 1 && host.Vectors.[0] = 0
    // Release poll and resume SDMA0.
    mem.Write32(physPages.[1] + 0x100UL, 0xBEEFu)
    dev.PollSdma 0
    let resumedOk =
        not (dev.SdmaBlocked 0) &&
        get (gcOff Navi22Regs.SDMA0_STATUS_REG) = 1u &&
        mem.Read32(physPages.[1] + 0x110UL) = 0x7777u &&
        mem.Read32(physPages.[1] + 0x120UL) = 0x5678u &&
        mem.Read64(physPages.[1]) = uint64 rbBytes.Length

    // Unmapped GART write latches GFXHUB write fault (RW bit 18) and flags SdmaFaulted.
    let faultPkt = [| 5u; uint32 badDstVa; uint32 (badDstVa >>> 32); 0xDEADu |]
    let faultBytes = Array.zeroCreate<byte> (faultPkt.Length * 4)
    Buffer.BlockCopy(faultPkt, 0, faultBytes, 0, faultBytes.Length)
    mem.WriteBytes(physPages.[0] + uint64 rbBytes.Length, faultBytes, 0, faultBytes.Length) |> ignore
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    doorbell 0x10 (uint64 (rbBytes.Length + faultBytes.Length))
    let faultStatus = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeFaultOk = dev.SdmaFaulted 0 && (faultStatus &&& (1u <<< 18)) <> 0u && (faultStatus &&& (1u <<< 8)) <> 0u

    // Non-zero RB_VMID on SDMA0 must be rejected rather than aliasing to VMID 0.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (rbCntl ||| (1u <<< 24))
    let rptrBeforeVmid1 = dev.SdmaRptr 0
    doorbell 0x10 (uint64 (rbBytes.Length + faultBytes.Length + 16))
    let nonZeroVmidRejected = dev.SdmaFaulted 0 && dev.SdmaRptr 0 = rptrBeforeVmid1

    dev.Reset()
    check "Navi SDMA v5.2 doorbell/4-level GART/copy/fill/IB-poll/trap/RPTR-WB/fault & reset"
        (sdma1Skipped && copyOk && fillOk && blockedWhilePolling && resumedOk && writeFaultOk && nonZeroVmidRejected &&
         dev.PspCommands = 0 && dev.PspTmrSize = 0UL && dev.SdmaExecuted 0 = 0L && not (dev.SdmaUcodeLoaded 0))
        $"s1={sdma1Skipped} copy={copyOk} fill={fillOk} blk={blockedWhilePolling} res={resumedOk} wf={writeFaultOk} vmid={nonZeroVmidRejected} fs={faultStatus:x}"

let private makeNavi22TestEnv () =
    let host = TestHost(0)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db32 (dwOff: int) (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let map4Level (vmid: int) (ptBase: uint64) (vaBase: uint64) (vaEnd: uint64) (physPages: uint64[]) =
        let pdb2 = ptBase
        let pdb1 = ptBase + 0x1000UL
        let pdb0 = ptBase + 0x2000UL
        let ptb  = ptBase + 0x3000UL
        mem.Write64(pdb2, pdb1 ||| 1UL)
        mem.Write64(pdb1, pdb0 ||| 1UL)
        mem.Write64(pdb0, ptb  ||| 1UL)
        for i = 0 to physPages.Length - 1 do
            mem.Write64(ptb + uint64 i * 8UL, physPages.[i] ||| 1UL)
        let cd = vmid * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
        let ad = vmid * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad)) (uint32 pdb2)
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad)) (uint32 (pdb2 >>> 32))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad)) (uint32 (vaBase >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad)) (uint32 (vaBase >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad)) (uint32 (vaEnd >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad)) (uint32 (vaEnd >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd)) (1u ||| (3u <<< 1))
    let readIv (ringBase: uint64) (slot: int) =
        let a = ringBase + uint64 (slot * 32)
        mem.Read32 a, mem.Read32 (a + 4UL), mem.Read32 (a + 12UL), mem.Read32 (a + 16UL), mem.Read32 (a + 20UL), mem.Read32 (a + 24UL)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    host, dev, mem, gcOff, gc1Off, ossOff, get, set, db32, db64, map4Level, readIv, writeDwords

let testNavi22Ih50RingAndDelivery () =
    // Default cold 3-arg Navi22 keeps IH disabled and ignores BAR 2 IH doorbell writes.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let b4 = Array.zeroCreate<byte> 4
    BitConverter.TryWriteBytes(Span(b4), 64u) |> ignore
    cold.BarWrite(2, 0xC0UL, b4, 4)
    let coldOk = not cold.IhEnabled && cold.IhPosted = 0L && cold.IhRptr = 0u

    let host, dev, mem, gcOff, gc1Off, ossOff, get, set, db32, db64, _, readIv, writeDwords = makeNavi22TestEnv ()
    let ihRing = 0x0500_0000UL
    let ihWb = 0x0500_1000UL
    // 128-byte ring (4 x 32-byte slots, 3 usable before full): RB_SIZE = 5 => 4 << 5 = 128.
    let ihCntl =
        1u ||| (5u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
        // RB_ENABLE | RB_SIZE=128B | WPTR_WRITEBACK_ENABLE | WPTR_OVERFLOW_ENABLE | ENABLE_INTR | RPTR_REARM
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x1234u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 ihWb)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (ihWb >>> 32))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR) ((1u <<< 28) ||| 0x30u)
    set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl

    // Bring up SDMA0 directly via UCODE_DATA so we can generate real TRAP IVs.
    let sdmaRb = 0x0510_0000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sdmaRb >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sdmaRb >>> 40))
    set (gcOff Navi22Regs.SDMA0_CNTL) 1u // TRAP_ENABLE
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x10u <<< 2)
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1))
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u

    // IV 0: SDMA0 TRAP with cookie 0xA1B2C3D4.
    writeDwords sdmaRb [| 6u; 0xA1B2C3D4u |]
    db64 0x10 8UL
    let h0, ts0, pasid0, d0_0, _, _ = readIv ihRing 0
    let trap0Ok =
        (h0 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_SDMA0 &&
        ((h0 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.SDMA0_5_0_SRCID_SDMA_TRAP &&
        ((h0 >>> 24) &&& 0xFu) = 0u &&
        ts0 > 0u && pasid0 = 0u && d0_0 = 0xA1B2C3D4u &&
        mem.Read32 ihWb = 32u

    // IV 1: GFXHUB write fault on disabled VMID 2 (PASID 0x1234).
    let badVa = 0x0002_3456_7000UL
    let missed = dev.TranslateVmid(2, badVa, true)
    let h1, ts1, pasid1, d0_1, d1_1, d2_1 = readIv ihRing 1
    let faultIvOk =
        missed.IsNone &&
        (h1 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h1 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h1 >>> 24) &&& 0xFu) = 2u &&
        ts1 > ts0 && pasid1 = 0x1234u &&
        (uint64 d0_1 ||| (uint64 d1_1 <<< 32)) = (badVa >>> 12) &&
        (d2_1 &&& (1u <<< 18)) <> 0u && (d2_1 &&& (1u <<< 8)) <> 0u &&
        mem.Read32 ihWb = 64u

    // IV 2: SDMA0 TRAP #2 fills the 3rd usable slot (wptr = 96).
    writeDwords (sdmaRb + 8UL) [| 6u; 0x22222222u |]
    db64 0x10 16UL

    // IV 3: 4th event hits full ring -> RB_OVERFLOW latched and dropped.
    writeDwords (sdmaRb + 16UL) [| 6u; 0x33333333u |]
    db64 0x10 24UL
    let overflowOk =
        dev.IhPosted = 3L && dev.IhDropped = 1L && dev.IhOverflow &&
        get (ossOff Navi22Regs.IH_RB_WPTR) = 97u && mem.Read32 ihWb = 97u

    // Clear overflow via IH_RB_CNTL bit 31, then advance rptr to 64 via 32-bit BAR 2 doorbell (RPTR_REARM).
    set (ossOff Navi22Regs.IH_RB_CNTL) (ihCntl ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl
    let vecBeforeRearm = host.Vectors.Count
    db32 0x30 64u
    let clearAndRearmOk =
        not dev.IhOverflow && get (ossOff Navi22Regs.IH_RB_WPTR) = 96u &&
        dev.IhRptr = 64u && host.Vectors.Count = vecBeforeRearm + 1

    // Wrap-around: next 2 TRAPs write slot 3 (offset 96 -> wptr 0) and slot 0 (offset 0 -> wptr 32).
    writeDwords (sdmaRb + 24UL) [| 6u; 0x44444444u; 6u; 0x55555555u |]
    db64 0x10 40UL
    let _, _, _, d0_3, _, _ = readIv ihRing 3
    let _, _, _, d0_wrap0, _, _ = readIv ihRing 0
    let wrapOk =
        dev.IhPosted = 5L && not dev.IhOverflow && dev.IhWptr = 32u &&
        mem.Read32 ihWb = 32u && d0_3 = 0x44444444u && d0_wrap0 = 0x55555555u

    dev.Reset()
    let resetOk =
        not dev.IhEnabled && dev.IhPosted = 0L && dev.IhDropped = 0L &&
        not dev.IhOverflow && dev.IhRptr = 0u && dev.IhWptr = 0u
    check "Navi IH v5.0 OSSSYS ring 0, wptr WB, rptr doorbell, rearm, overflow, wrap & reset"
        (coldOk && trap0Ok && faultIvOk && overflowOk && clearAndRearmOk && wrapOk && resetOk)
        $"cold={coldOk} trap0={trap0Ok} flt={faultIvOk} ovf={overflowOk} clr={clearAndRearmOk} wrap={wrapOk} rst={resetOk}"

let testNavi22MultiVmidSdma () =
    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    // Enable IH v5.0 to verify per-VMID fault IVs and PASIDs.
    let ihRing = 0x0600_0000UL
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 3)) 0x3003u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) (1u ||| (8u <<< 1) ||| (1u <<< 17)) // 1024B

    // Map VMID 2 and VMID 3 to the exact same VA range, backed by disjoint physical frames.
    let sharedVa = 0x0040_0000_0000UL
    let vaEnd = sharedVa + 0xFFFFFUL
    let v2Phys = [| 0x2000_0000UL; 0x2001_0000UL; 0x2002_0000UL; 0x2003_0000UL |] // rb, wb, src, dst
    let v3Phys = [| 0x3000_0000UL; 0x3001_0000UL; 0x3002_0000UL; 0x3003_0000UL |] // ib, wb/poll, dst, fill
    map4Level 2 0x0610_0000UL sharedVa vaEnd v2Phys
    map4Level 3 0x0620_0000UL sharedVa vaEnd v3Phys

    let isolationOk =
        dev.TranslateVmid(2, sharedVa + 0x2000UL, false) = Some (v2Phys.[2]) &&
        dev.TranslateVmid(3, sharedVa + 0x2000UL, false) = Some (v3Phys.[2])

    // GCVM_CONTEXTS_DISABLE bit 3 blocks VMID 3 even though its page table is valid.
    set (gcOff Navi22Regs.GCVM_CONTEXTS_DISABLE) (1u <<< 3)
    let ctxDisabledOk = dev.TranslateVmid(3, sharedVa, false).IsNone
    set (gcOff Navi22Regs.GCVM_CONTEXTS_DISABLE) 0u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u

    // Run SDMA0 directly with RB_VMID = 2 (ring, WB, WRITE_LINEAR, COPY_LINEAR, FENCE, TRAP).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sharedVa >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sharedVa >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 (sharedVa + 0x1000UL))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 ((sharedVa + 0x1000UL) >>> 32))
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x10u <<< 2)
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    let v2RbCntl = 1u ||| (9u <<< 1) ||| (1u <<< 12) ||| (2u <<< 24) // RB_VMID = 2
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) v2RbCntl
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u

    let v2Src = sharedVa + 0x2000UL
    let v2Dst = sharedVa + 0x3000UL
    let v2Fence = sharedVa + 0x1100UL
    let v2Pkts =
        [| 2u; uint32 v2Src; uint32 (v2Src >>> 32); 1u; 0xAAAA1111u; 0xBBBB2222u
           1u; 7u; 0u; uint32 v2Src; uint32 (v2Src >>> 32); uint32 v2Dst; uint32 (v2Dst >>> 32)
           5u; uint32 v2Fence; uint32 (v2Fence >>> 32); 0xC0DEC0DEu
           6u; 0x00020002u |]
    writeDwords v2Phys.[0] v2Pkts
    db64 0x10 (uint64 (v2Pkts.Length * 4))
    let v2RunOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read32 v2Phys.[3] = 0xAAAA1111u &&
        mem.Read32 (v2Phys.[3] + 4UL) = 0xBBBB2222u &&
        mem.Read32 (v2Phys.[1] + 0x100UL) = 0xC0DEC0DEu &&
        mem.Read64 v2Phys.[1] = uint64 (v2Pkts.Length * 4) &&
        mem.Read32 v3Phys.[3] = 0u &&
        mem.Read32 v3Phys.[2] = 0u

    // Now switch SDMA0 ring to VMID 0 and submit an INDIRECT IB with ibVmid = 3 (incl. POLL_REGMEM resume + unmapped fault).
    let kRb = 0x0630_0000UL
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (kRb >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (kRb >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1)) // RB_VMID = 0
    let v3Poll = sharedVa + 0x1000UL
    let v3Dst = sharedVa + 0x2000UL
    let v3Fill = sharedVa + 0x3000UL
    let v3Fence = sharedVa + 0x1010UL
    let v3Ib =
        [| 8u ||| (3u <<< 28) ||| 0x80000000u; uint32 v3Poll; uint32 (v3Poll >>> 32); 0x55AAu; 0xFFFFu; 0u
           2u; uint32 v3Dst; uint32 (v3Dst >>> 32); 0u; 0x33339999u
           11u ||| (2u <<< 30); uint32 v3Fill; uint32 (v3Fill >>> 32); 0x77778888u; 7u
           5u; uint32 v3Fence; uint32 (v3Fence >>> 32); 0xFACE3333u |]
    writeDwords v3Phys.[0] v3Ib
    let ibHdr = 4u ||| (3u <<< 16) // ibVmid = 3
    writeDwords kRb [| ibHdr; uint32 sharedVa; uint32 (sharedVa >>> 32); uint32 v3Ib.Length; 0u; 0u |]
    db64 0x10 24UL
    let v3Blocked = dev.SdmaBlocked 0 && mem.Read32 v3Phys.[2] = 0u
    mem.Write32(v3Phys.[1], 0x55AAu)
    dev.PollSdma 0
    let v3IbOk =
        v3Blocked && not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) &&
        mem.Read32 v3Phys.[2] = 0x33339999u &&
        mem.Read32 v3Phys.[3] = 0x77778888u &&
        mem.Read32 (v3Phys.[1] + 0x10UL) = 0xFACE3333u &&
        mem.Read32 v2Phys.[2] = 0xAAAA1111u // untouched!

    // Fault inside an IB running in VMID 3 (page 4 is unmapped).
    let v3Bad = sharedVa + 0x4000UL
    let v3FaultIb = [| 5u; uint32 v3Bad; uint32 (v3Bad >>> 32); 0xDEADu |]
    writeDwords (v3Phys.[0] + 0x100UL) v3FaultIb
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let ihBeforeFault = int dev.IhPosted
    writeDwords (kRb + 24UL) [| ibHdr; uint32 (sharedVa + 0x100UL); uint32 ((sharedVa + 0x100UL) >>> 32); uint32 v3FaultIb.Length; 0u; 0u |]
    db64 0x10 48UL
    let fs = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let ihH, _, ihPasid, ihGfn, _, _ = readIv ihRing ihBeforeFault
    let v3FaultOk =
        dev.SdmaFaulted 0 &&
        ((fs >>> 20) &&& 0xFu) = 3u && (fs &&& (1u <<< 18)) <> 0u && (fs &&& (1u <<< 8)) <> 0u &&
        (ihH &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((ihH >>> 24) &&& 0xFu) = 3u &&
        ihPasid = 0x3003u &&
        ihGfn = uint32 (v3Bad >>> 12)

    check "Navi VMID 1..15 isolation, SDMA RB_VMID=2, IB VMID=3 resume & per-VMID fault IV"
        (isolationOk && ctxDisabledOk && v2RunOk && v3IbOk && v3FaultOk)
        $"iso={isolationOk} dis={ctxDisabledOk} v2={v2RunOk} v3={v3IbOk} flt={v3FaultOk} fs={fs:x}"

let testNavi22Gfx10CpStub () =
    // Cold default 3-arg Navi22 ignores BAR 2 GFX10 doorbell writes.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let b8 = Array.zeroCreate<byte> 8
    BitConverter.TryWriteBytes(Span(b8), 16UL) |> ignore
    cold.BarWrite(2, 0x100UL, b8, 8)
    let coldOk = cold.CpExecuted = 0L && cold.CpEops = 0L

    let _, dev, mem, gcOff, _, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let ihRing = 0x0700_0000UL
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x2002u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) (1u ||| (8u <<< 1) ||| (1u <<< 17)) // 1024B

    // VMID 2 address space for GFX10 INDIRECT_BUFFER.
    let ibVa = 0x0050_0000_0000UL
    let v2Phys = [| 0x4000_0000UL; 0x4001_0000UL |] // IB code, IB data/fence
    map4Level 2 0x0710_0000UL ibVa (ibVa + 0xFFFFFUL) v2Phys

    let cpRb = 0x0720_0000UL
    let cpWb = 0x0720_1000UL
    let v0Dst = 0x0720_2000UL
    let v0Fence = 0x0720_2100UL
    let v2Dst = ibVa + 0x1000UL
    let v2Fence = ibVa + 0x1100UL
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // Configure GFX10 ring 0: RB_BUFSZ = 5 => 64 dwords (256 bytes) to exercise wrap-around.
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR) (uint32 cpWb)
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR_HI) (uint32 (cpWb >>> 32))
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26) // TIME_STAMP_INT_ENABLE
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x40u <<< 2))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 5u // 64 dwords
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u // unhalt CE/PFP/ME
    let idleOk = get (gcOff Navi22Regs.GRBM_STATUS) = 0u && get (gcOff Navi22Regs.CP_STAT) = 0u

    // Build VMID 2 IB: WRITE_DATA (2 dwords) + RELEASE_MEM (64-bit write + EOP IV).
    let ibPkts =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 4; (2u <<< 8); uint32 v2Dst; uint32 (v2Dst >>> 32); 0xCAFE0001u; 0xCAFE0002u
           pm4 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29) ||| (2u <<< 24); uint32 v2Fence; uint32 (v2Fence >>> 32); 0x11223344u; 0x55667788u |]
    writeDwords v2Phys.[0] ibPkts

    // Build ring 0 batch: NOP, type-2 NOP, SET_UCONFIG_REG (0xC100/0xC101), WRITE_DATA (VMID 0), IB (VMID 2), RELEASE_MEM (VMID 0).
    let ringPkts =
        [| pm4 Navi22Regs.PACKET3_NOP 0; 0u
           0x80000000u // type-2 filler NOP
           pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 2; 0x100u; 0xDEAD0100u; 0xDEAD0101u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 4; (2u <<< 8); uint32 v0Dst; uint32 (v0Dst >>> 32); 0xB0B00001u; 0xB0B00002u
           pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 ibVa; uint32 (ibVa >>> 32); uint32 ibPkts.Length ||| (2u <<< 24)
           pm4 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (1u <<< 29) ||| (2u <<< 24); uint32 v0Fence; uint32 (v0Fence >>> 32); 0xF00D0001u; 0u |]
    writeDwords cpRb ringPkts
    db64 0x40 (uint64 ringPkts.Length)

    let ih0, _, pas0, d0_0, _, _ = readIv ihRing 0
    let ih1, _, _, d0_1, _, _ = readIv ihRing 1
    let batchOk =
        not dev.CpFaulted &&
        dev.ReadUconfigReg (Navi22Regs.PACKET3_SET_UCONFIG_REG_START + 0x100) = 0xDEAD0100u &&
        dev.ReadUconfigReg (Navi22Regs.PACKET3_SET_UCONFIG_REG_START + 0x101) = 0xDEAD0101u &&
        mem.Read32 v0Dst = 0xB0B00001u && mem.Read32 (v0Dst + 4UL) = 0xB0B00002u &&
        mem.Read32 v2Phys.[1] = 0xCAFE0001u && mem.Read32 (v2Phys.[1] + 4UL) = 0xCAFE0002u &&
        mem.Read64 (v2Phys.[1] + 0x100UL) = 0x5566778811223344UL &&
        mem.Read32 v0Fence = 0xF00D0001u &&
        dev.CpEops = 2L &&
        mem.Read32 cpWb = uint32 ringPkts.Length &&
        get (gcOff Navi22Regs.CP_RB0_RPTR) = uint32 ringPkts.Length &&
        (ih0 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_GRBM_CP &&
        ((ih0 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT &&
        ((ih0 >>> 24) &&& 0xFu) = 2u && pas0 = 0x2002u && d0_0 = 0x11223344u &&
        (ih1 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_GRBM_CP &&
        ((ih1 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT &&
        ((ih1 >>> 24) &&& 0xFu) = 0u && d0_1 = 0xF00D0001u

    // Ring wrap-around check: fill tail with NOPs to wrap past 64 dwords and write a marker at offset 0.
    let pad = 64 - ringPkts.Length
    let wrapPad = Array.create pad 0x80000000u
    writeDwords (cpRb + uint64 (ringPkts.Length * 4)) wrapPad
    let wrapPkt = [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 (v0Dst + 0x10UL); uint32 (v0Dst >>> 32); 0x99887766u |]
    writeDwords cpRb wrapPkt
    db64 0x40 (uint64 (64 + wrapPkt.Length))
    let wrapOk = not dev.CpFaulted && mem.Read32 (v0Dst + 0x10UL) = 0x99887766u && dev.CpRptr = uint64 wrapPkt.Length

    // Bad opcode posts CP_BAD_OPCODE_ERROR IV (src 183) and sets CpFaulted.
    let ihBeforeBad = int dev.IhPosted
    writeDwords (cpRb + uint64 (wrapPkt.Length * 4)) [| pm4 0xFEu 0; 0u |]
    db64 0x40 (uint64 (64 + wrapPkt.Length + 2))
    let badH, _, _, badOp, _, _ = readIv ihRing ihBeforeBad
    let badOpOk =
        dev.CpFaulted &&
        (badH &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_GRBM_CP &&
        ((badH >>> 8) &&& 0xFFu) = uint32 Navi22Regs.GFX_10_1_SRCID_CP_BAD_OPCODE_ERROR &&
        badOp = 0xFEu

    dev.Reset()
    let resetOk =
        dev.CpExecuted = 0L && dev.CpEops = 0L && dev.CpRptr = 0UL && dev.CpWptr = 0UL &&
        not dev.CpFaulted && dev.ReadUconfigReg (Navi22Regs.PACKET3_SET_UCONFIG_REG_START + 0x100) = 0u
    check "Navi GFX10 CP stub: NOP/SET_UCONFIG/WRITE_DATA/VMID-IB/RELEASE_MEM EOP/wrap/bad-op & reset"
        (coldOk && idleOk && batchOk && wrapOk && badOpOk && resetOk)
        $"cold={coldOk} idle={idleOk} batch={batchOk} wrap={wrapOk} bad={badOpOk} rst={resetOk}"

let testNavi22Gfx10CpWave4 () =
    let _, dev, mem, gcOff, _, _, get, set, _, db64, _, _, writeDwords = makeNavi22TestEnv ()
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let cpRb = 0x0800_0000UL
    let baseMem = 0x0810_0000UL
    let wait32Addr = baseMem
    let wait64Addr = baseMem + 0x10UL
    let atom32Addr = baseMem + 0x20UL
    let atom64Addr = baseMem + 0x30UL
    let copyImmDst = baseMem + 0x40UL
    let copyRetDst = baseMem + 0x50UL
    let copyTsDst = baseMem + 0x60UL
    let afterIbDst = baseMem + 0x70UL
    let ibAddr = 0x0820_0000UL
    let ibWaitAddr = baseMem + 0x80UL
    let ibDoneDst = baseMem + 0x90UL
    let regTarget = Navi22Regs.PACKET3_SET_UCONFIG_REG_START + 0x120

    // Configure GFX10 ring 0: RB_BUFSZ = 8 => 512 dwords (2048 bytes).
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x44u <<< 2))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u

    // Test 1: WAIT_REG_MEM (mem) blocks until satisfied, then ATOMIC_MEM + COPY_DATA run.
    mem.Write32(wait32Addr, 0u)
    mem.Write32(atom32Addr, 10u)
    let batch1 =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 wait32Addr; uint32 (wait32Addr >>> 32); 0x55AAu; 0xFFFFu; 4u
           pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; uint32 atom32Addr; uint32 (atom32Addr >>> 32); 7u; 0u; 0u; 0u; 0u // ADD 7 -> old=10, new=17
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; 6u ||| (2u <<< 8); 0u; 0u; uint32 copyRetDst; uint32 (copyRetDst >>> 32) // copy atomic return (10)
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x12345678u; 0x9ABCDEF0u; uint32 copyImmDst; uint32 (copyImmDst >>> 32)
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 copyTsDst; uint32 (copyTsDst >>> 32)
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (0u <<< 8); 0xCAFEBABEu; 0u; uint32 regTarget; 0u |]
    writeDwords cpRb batch1
    db64 0x44 (uint64 batch1.Length)
    let b1Blocked = dev.CpBlocked && not dev.CpFaulted && mem.Read32 atom32Addr = 10u && dev.CpRptr = 0UL
    mem.Write32(wait32Addr, 0x123455AAu) // high bits ignored by mask 0xFFFF
    dev.PollCp()
    let b1Ok =
        b1Blocked && not dev.CpBlocked && not dev.CpFaulted &&
        mem.Read32 atom32Addr = 17u &&
        dev.CpAtomicReturn = 10UL &&
        mem.Read32 copyRetDst = 10u &&
        mem.Read64 copyImmDst = 0x9ABCDEF012345678UL &&
        mem.Read64 copyTsDst > 0UL &&
        dev.ReadUconfigReg regTarget = 0xCAFEBABEu

    // Test 2: WAIT_REG_MEM64 + looping ATOMIC_MEM CMPSWAP (command = 1) + 64-bit ATOMIC_MEM OR.
    mem.Write64(wait64Addr, 0UL)
    mem.Write64(atom64Addr, 0x0000_0001_0000_0000UL)
    let wptr1 = batch1.Length
    let batch2 =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM64 7; (1u <<< 4) ||| 3u; uint32 wait64Addr; uint32 (wait64Addr >>> 32); 0x11223344u; 0x00000055u; 0xFFFFFFFFu; 0x000000FFu; 4u
           pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; (0x20u ||| 8u) ||| (1u <<< 8); uint32 atom64Addr; uint32 (atom64Addr >>> 32); 0x2222u; 0x3333u; 0x00000002u; 0x00000000u; 4u
           pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; (0x20u ||| 0x16u); uint32 atom64Addr; uint32 (atom64Addr >>> 32); 0x100u; 0x0u; 0u; 0u; 0u |]
    writeDwords (cpRb + uint64 (wptr1 * 4)) batch2
    db64 0x44 (uint64 (wptr1 + batch2.Length))
    let w64Blocked = dev.CpBlocked && not dev.CpFaulted && dev.CpRptr = uint64 wptr1
    mem.Write64(wait64Addr, 0xFF00_0055_1122_3344UL)
    dev.PollCp()
    let casBlocked = dev.CpBlocked && not dev.CpFaulted && mem.Read64 atom64Addr = 0x0000_0001_0000_0000UL
    mem.Write64(atom64Addr, 0x0000_0000_0000_0002UL)
    dev.PollCp()
    let b2Ok =
        w64Blocked && casBlocked && not dev.CpBlocked && not dev.CpFaulted &&
        mem.Read64 atom64Addr = 0x0000_3333_0000_2322UL &&
        dev.CpAtomicReturn = 0x0000_3333_0000_2222UL

    // Test 3: IB containing WAIT_REG_MEM pauses, resumes on PollCp, then executes following ring packet.
    mem.Write32(ibWaitAddr, 0u)
    let ibPkts =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 ibWaitAddr; uint32 (ibWaitAddr >>> 32); 1u; 1u; 4u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 ibDoneDst; uint32 (ibDoneDst >>> 32); 0xA5A5A5A5u |]
    writeDwords ibAddr ibPkts
    let wptr2 = wptr1 + batch2.Length
    let batch3 =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 ibAddr; uint32 (ibAddr >>> 32); uint32 ibPkts.Length
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 afterIbDst; uint32 (afterIbDst >>> 32); 0x5A5A5A5Au |]
    writeDwords (cpRb + uint64 (wptr2 * 4)) batch3
    db64 0x44 (uint64 (wptr2 + batch3.Length))
    let ibPaused = dev.CpBlocked && not dev.CpFaulted && mem.Read32 ibDoneDst = 0u && mem.Read32 afterIbDst = 0u
    mem.Write32(ibWaitAddr, 1u)
    dev.PollCp()
    let ibResumedOk =
        ibPaused && not dev.CpBlocked && not dev.CpFaulted &&
        mem.Read32 ibDoneDst = 0xA5A5A5A5u &&
        mem.Read32 afterIbDst = 0x5A5A5A5Au

    // Test 4: Oversize CP INDIRECT_BUFFER is rejected cleanly without allocating 4 MiB.
    let wptr3 = wptr2 + batch3.Length
    let badIb = [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 ibAddr; uint32 (ibAddr >>> 32); 0x80000u |]
    writeDwords (cpRb + uint64 (wptr3 * 4)) badIb
    db64 0x44 (uint64 (wptr3 + badIb.Length))
    let oversizeOk = dev.CpFaulted

    // Test 5: Unaligned ATOMIC_MEM faults cleanly.
    let badAtom = [| pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x2Fu; uint32 (atom64Addr + 4UL); uint32 (atom64Addr >>> 32); 1u; 0u; 0u; 0u; 0u |]
    writeDwords cpRb badAtom
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    let alignCleared = not dev.CpFaulted
    set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 badAtom.Length)
    let alignFaultOk = alignCleared && dev.CpFaulted && get (gcOff Navi22Regs.CP_RB0_RPTR) = uint32 badAtom.Length

    check "Navi GFX10 CP Wave 4: WAIT_REG_MEM/64, COPY_DATA, ATOMIC_MEM, IB resume & bounds"
        (b1Ok && b2Ok && ibResumedOk && oversizeOk && alignFaultOk)
        $"b1={b1Ok} b2={b2Ok} ib={ibResumedOk} ov={oversizeOk} aln={alignFaultOk}"

let testNavi22IhRings1And2 () =
    let host, dev, mem, _, _, ossOff, get, set, db32, _, _, readIv, _ = makeNavi22TestEnv ()
    let ring0 = 0x0900_0000UL
    let ring1 = 0x0901_0000UL
    let ring2 = 0x0902_0000UL
    // 128-byte rings (4 x 32B slots, 3 usable): RB_SIZE = 5 => 4 << 5 = 128.
    let cntlNoWb = 1u ||| (5u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntlNoWb

    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x34u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntlNoWb

    set (ossOff Navi22Regs.IH_RB_BASE_RING2) (uint32 (ring2 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING2) (uint32 (ring2 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING2) ((1u <<< 28) ||| 0x38u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntlNoWb

    let p0 = dev.PostIvToRing(0, 0x08, 224, 0, 0, 0x100u, 0u, 0u, 0u)
    let p1 = dev.PostIvToRing(1, 0x1B, 0, 0, 3, 0x201u, 0u, 0u, 0u)
    let p2 = dev.PostIvToRing(2, 0x14, 181, 0, 1, 0x302u, 0u, 0u, 0u)
    let _, ts0, _, d0, _, _ = readIv ring0 0
    let _, ts1, _, d1, _, _ = readIv ring1 0
    let _, ts2, _, d2, _, _ = readIv ring2 0
    let multiOk =
        p0 && p1 && p2 &&
        dev.IhRingPosted 0 = 1L && dev.IhRingPosted 1 = 1L && dev.IhRingPosted 2 = 1L &&
        d0 = 0x100u && d1 = 0x201u && d2 = 0x302u &&
        ts0 < ts1 && ts1 < ts2 &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 32u &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 32u

    // Fill ring 1 to overflow, verify ring 0 and ring 2 unaffected, clear via bit 31, rearm via ring 1 doorbell.
    dev.PostIvToRing(1, 0x1B, 0, 0, 3, 0x202u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(1, 0x1B, 0, 0, 3, 0x203u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(1, 0x1B, 0, 0, 3, 0x204u, 0u, 0u, 0u) |> ignore // overflow!
    let ovfOk =
        dev.IhRingOverflow 1 && not (dev.IhRingOverflow 0) && not (dev.IhRingOverflow 2) &&
        dev.IhRingDropped 1 = 1L && dev.IhRingWptr 1 = 97u
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) (cntlNoWb ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntlNoWb
    let vecBefore = host.Vectors.Count
    db32 0x34 64u
    let rearmOk =
        not (dev.IhRingOverflow 1) && dev.IhRingWptr 1 = 96u &&
        dev.IhRingRptr 1 = 64u && host.Vectors.Count = vecBefore + 1

    // Wrap ring 2 past end of 128-byte ring.
    dev.PostIvToRing(2, 0x14, 181, 0, 1, 0x303u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(2, 0x14, 181, 0, 1, 0x304u, 0u, 0u, 0u) |> ignore
    db32 0x38 64u
    dev.PostIvToRing(2, 0x14, 181, 0, 1, 0x305u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(2, 0x14, 181, 0, 1, 0x306u, 0u, 0u, 0u) |> ignore
    let _, _, _, w2_3, _, _ = readIv ring2 3
    let _, _, _, w2_0, _, _ = readIv ring2 0
    let wrapOk = w2_3 = 0x305u && w2_0 = 0x306u && dev.IhRingWptr 2 = 32u

    // Invalid ring index and out-of-range RB_SIZE (shift 20 > 16) are rejected cleanly.
    let badRingRejected = not (dev.PostIvToRing(3, 0, 0, 0, 0, 0u, 0u, 0u, 0u))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (1u ||| (20u <<< 1) ||| (1u <<< 17))
    let badSizeRejected = not (dev.PostIvToRing(2, 0, 0, 0, 0, 0u, 0u, 0u, 0u))

    dev.Reset()
    let rstOk =
        not (dev.IhRingEnabled 1) && not (dev.IhRingEnabled 2) &&
        dev.IhRingPosted 1 = 0L && dev.IhRingPosted 2 = 0L &&
        dev.IhRingWptr 1 = 0u && dev.IhRingWptr 2 = 0u
    check "Navi IH v5.0 rings 1 & 2: independent posting, doorbell, rearm, overflow, wrap, bounds & reset"
        (multiOk && ovfOk && rearmOk && wrapOk && badRingRejected && badSizeRejected && rstOk)
        $"multi={multiOk} ovf={ovfOk} rearm={rearmOk} wrap={wrapOk} badR={badRingRejected} badS={badSizeRejected} rst={rstOk}"

let testNavi22SdmaNestedIndirectAndBounds () =
    let _, dev, mem, gcOff, gc1Off, _, _, set, _, db64, _, _, writeDwords = makeNavi22TestEnv ()
    let rb = 0x0A00_0000UL
    let ib = 0x0A01_0000UL
    let fenceAfter = 0x0A02_0000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x12u <<< 2)
    set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1))
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u

    // Full nested INDIRECT inside IB must fault and prevent following ring FENCE from running.
    let nestedIb = [| 4u; uint32 ib; uint32 (ib >>> 32); 6u; 0u; 0u |]
    writeDwords ib nestedIb
    let ring1 =
        [| 4u; uint32 ib; uint32 (ib >>> 32); uint32 nestedIb.Length; 0u; 0u
           5u; uint32 fenceAfter; uint32 (fenceAfter >>> 32); 0xBAD00001u |]
    writeDwords rb ring1
    db64 0x12 (uint64 (ring1.Length * 4))
    let nestedFaultOk = dev.SdmaFaulted 0 && mem.Read32 fenceAfter = 0u

    // Truncated nested INDIRECT (only 2 dwords inside IB) must also fault cleanly.
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
    let truncNestedIb = [| 4u; 0x1234u |]
    writeDwords ib truncNestedIb
    writeDwords rb [| 4u; uint32 ib; uint32 (ib >>> 32); uint32 truncNestedIb.Length; 0u; 0u |]
    db64 0x12 24UL
    let truncFaultOk = dev.SdmaFaulted 0

    // Oversize INDIRECT (0x80000 dwords > 1 MiB bound) must fault cleanly.
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
    writeDwords rb [| 4u; uint32 ib; uint32 (ib >>> 32); 0x80000u; 0u; 0u |]
    db64 0x12 24UL
    let oversizeOk = dev.SdmaFaulted 0

    // Address wraparound INDIRECT must fault cleanly.
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
    writeDwords rb [| 4u; 0xFFFFFFE0u; 0xFFFFFFFFu; 16u; 0u; 0u |]
    db64 0x12 24UL
    let wrapFaultOk = dev.SdmaFaulted 0

    check "Navi SDMA v5.2 INDIRECT hygiene: nested, truncated nested, oversize & wraparound rejected"
        (nestedFaultOk && truncFaultOk && oversizeOk && wrapFaultOk)
        $"nest={nestedFaultOk} trunc={truncFaultOk} ov={oversizeOk} wrap={wrapFaultOk}"

let testNavi22EnginesOption () =
    let cold = AmdOptions.parse [| "--chip"; "navi22" |]
    let active = AmdOptions.parse [| "--chip"; "navi22"; "--navi22-engines" |]
    let apuRejected =
        try
            AmdOptions.parse [| "--chip"; "raven"; "--navi22-engines" |] |> ignore
            false
        with :? ArgumentException -> true
    check "Navi --navi22-engines option defaults cold, enables on navi22, rejects APU"
        (not cold.Navi22Engines && active.Navi22Engines && apuRejected)
        $"cold={cold.Navi22Engines} active={active.Navi22Engines} apuRej={apuRejected}"

let testNavi22IhRing1RetryFault () =
    let _, dev, mem, gcOff, _, ossOff, _, set, _, _, _, readIv, _ = makeNavi22TestEnv ()
    let ring0 = 0x0B00_0000UL
    let ring1 = 0x0B01_0000UL
    let cntlNoWb = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) // 1024B
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 3)) 0x3333u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntlNoWb
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntlNoWb

    // Case A: CNTL=0 (no retry mode) -> ring 0.
    let vaA = 0x0003_1111_0000UL
    dev.TranslateVmid(3, vaA, true) |> ignore
    let hA, _, pA, d0A, d1A, _ = readIv ring0 0
    let caseAOk =
        dev.IhRingPosted 0 = 1L && dev.IhRingPosted 1 = 0L &&
        (hA &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        pA = 0x3333u && (uint64 d0A ||| (uint64 d1A <<< 32)) = (vaA >>> 12)

    // Case B: CRASH_ON_RETRY_FAULT (bit 31) set -> ring 0.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY ||| Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let vaB = 0x0003_2222_0000UL
    dev.TranslateVmid(3, vaB, false) |> ignore
    let caseBOk = dev.IhRingPosted 0 = 2L && dev.IhRingPosted 1 = 0L

    // Case C: Retry mode via GCVM_L2_PROTECTION_FAULT_CNTL (enable default bits, CRASH_ON_RETRY=0) -> ring 1 write fault.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let vaC = 0x0003_3333_0000UL
    dev.TranslateVmid(3, vaC, true) |> ignore
    let hC, _, pC, d0C, d1C, d2C = readIv ring1 0
    let caseCOk =
        dev.IhRingPosted 0 = 2L && dev.IhRingPosted 1 = 1L &&
        (hC &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((hC >>> 16) &&& 0xFFu) = 1u &&
        ((hC >>> 24) &&& 0xFu) = 3u && pC = 0x3333u &&
        d0C = uint32 (vaC >>> 12) &&
        (d1C &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1C &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE) <> 0u &&
        (d1C &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ) = 0u &&
        (d1C &&& 0xFu) = (uint32 (vaC >>> 44) &&& 0xFu) &&
        (d2C &&& (1u <<< 18)) <> 0u

    // Case D: Retry mode via GCVM_L2_PROTECTION_FAULT_CNTL2.ENABLE_RETRY_FAULT_INTERRUPT (bit 19) -> ring 1 read fault.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT
    let vaD = 0x0003_4444_0000UL
    dev.TranslateVmid(3, vaD, false) |> ignore
    let _, _, _, d0D, d1D, d2D = readIv ring1 1
    let caseDOk =
        dev.IhRingPosted 0 = 2L && dev.IhRingPosted 1 = 2L &&
        d0D = uint32 (vaD >>> 12) &&
        (d1D &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1D &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ) <> 0u &&
        (d1D &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE) = 0u &&
        (d2D &&& (1u <<< 18)) = 0u

    // Case E: Disable ring 1 while retry mode stays set -> falls back to ring 0.
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) 0u
    let vaE = 0x0003_5555_0000UL
    dev.TranslateVmid(3, vaE, false) |> ignore
    let caseEOk = dev.IhRingPosted 0 = 3L && dev.IhRingPosted 1 = 2L

    check "Navi IH ring 1 automatic GFXHUB retry-fault routing"
        (caseAOk && caseBOk && caseCOk && caseDOk && caseEOk)
        $"a={caseAOk} b={caseBOk} c={caseCOk} d={caseDOk} e={caseEOk}"

let testNavi22MecKiqStub () =
    // Cold default 3-arg Navi22 keeps CP_MEC_CNTL halted and ignores HQD doorbells.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let b4 = Array.zeroCreate<byte> 4
    let b8 = Array.zeroCreate<byte> 8
    cold.BarRead(5, uint64 (Chips.reg Chips.navi22 HwIp.GC 0 Navi22Regs.CP_MEC_CNTL) * 4UL, b4, 4)
    let coldMecHalted = BitConverter.ToUInt32(b4, 0) = ((1u <<< 28) ||| (1u <<< 30))
    BitConverter.TryWriteBytes(Span(b8), 16UL) |> ignore
    cold.BarWrite(2, 0x50UL * 4UL, b8, 8)
    let coldOk = coldMecHalted && not (cold.HqdActive(1, 0, 0))

    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)

    // Enable IH ring 0 for MEC EOP verification.
    let ihRing = 0x0C00_0000UL
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x2222u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) (1u ||| (8u <<< 1) ||| (1u <<< 17))

    // Verify independent HQD banking via GRBM_GFX_CNTL.
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) 0x1111u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 1 0)
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) 0x2222u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    let bankOk = get (gcOff Navi22Regs.CP_HQD_PQ_BASE) = 0x1111u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 1 0)
    let bankOk = bankOk && get (gcOff Navi22Regs.CP_HQD_PQ_BASE) = 0x2222u

    // Configure VMID 2 for compute queue 1.1.0.
    let vaBase = 0x0060_0000_0000UL
    let v2Phys = [| 0x5000_0000UL; 0x5001_0000UL |] // ring, data/fence/wb
    map4Level 2 0x0C10_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys

    // Configure KIQ on MEC 1, pipe 0, queue 0 (RLC_CP_SCHEDULERS enable bit 0x80).
    let kiqRb = 0x0C20_0000UL
    let qsDst = 0x0C21_0000UL
    let mqd1 = 0x0C22_0000UL
    let mqd2 = 0x0C23_0000UL
    let q2Rb = 0x0C24_0000UL
    let q2Dst = 0x0C25_0000UL
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) ((1u <<< 5) ||| (0u <<< 3) ||| 0u ||| 0x80u)
    set (gcOff (Navi22Regs.CP_ME1_PIPE0_INT_CNTL + 1)) (1u <<< 26) // TIME_STAMP_INT_ENABLE on pipe 1
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28) // unhalt MEC1, keep MEC2 halted
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u // 512 dwords
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x50u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    // Prepare v10_compute_mqd for queue 1.1.0 (VMID 2, doorbell 0x54).
    let q1WbVa = vaBase + 0x1000UL
    let q1WaitVa = vaBase + 0x1010UL
    let q1AtomVa = vaBase + 0x1020UL
    let q1DstVa = vaBase + 0x1030UL
    let q1FenceVa = vaBase + 0x1040UL
    let writeMqdField (mqdBase: uint64) (dwOff: int) (v: uint32) = mem.Write32(mqdBase + uint64 dwOff * 4UL, v)
    writeMqdField mqd1 128 (uint32 mqd1)
    writeMqdField mqd1 129 (uint32 (mqd1 >>> 32))
    writeMqdField mqd1 131 2u // VMID 2
    writeMqdField mqd1 136 (uint32 (vaBase >>> 8))
    writeMqdField mqd1 137 (uint32 (vaBase >>> 40))
    writeMqdField mqd1 139 (uint32 q1WbVa)
    writeMqdField mqd1 140 (uint32 (q1WbVa >>> 32))
    writeMqdField mqd1 145 8u // 512 dwords

    // KIQ batch 1: MAP_QUEUES (1.1.0 -> db 0x54) + QUERY_STATUS.
    let kiqMap1 =
        [| pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (0u <<< 18) ||| (1u <<< 16) ||| (0u <<< 13) // numQ=1, me=1(0), pipe=1, queue=0
           (0x54u <<< 2); uint32 mqd1; uint32 (mqd1 >>> 32); 0u; 0u
           pm4 Navi22Regs.PACKET3_QUERY_STATUS 5
           0u; 0u; uint32 qsDst; uint32 (qsDst >>> 32); 0x89ABCDEFu; 0x01234567u |]
    writeDwords kiqRb kiqMap1
    db64 0x50 (uint64 kiqMap1.Length)
    let mapOk =
        dev.HqdActive(1, 1, 0) && dev.HqdDoorbell(1, 1, 0) = 0x54 &&
        not (dev.HqdFaulted(1, 0, 0)) && mem.Read64 qsDst = 0x0123_4567_89AB_CDEFUL

    // Submit compute batch on 1.1.0: WAIT_REG_MEM -> ATOMIC_MEM -> WRITE_DATA -> RELEASE_MEM (EOP IV).
    mem.Write32(v2Phys.[1] + 0x10UL, 0u)
    mem.Write32(v2Phys.[1] + 0x20UL, 4u)
    let q1Batch =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 q1WaitVa; uint32 (q1WaitVa >>> 32); 0x77u; 0xFFu; 4u
           pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; uint32 q1AtomVa; uint32 (q1AtomVa >>> 32); 6u; 0u; 0u; 0u; 0u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 q1DstVa; uint32 (q1DstVa >>> 32); 0xC001C0DEu
           pm4 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (1u <<< 29) ||| (2u <<< 24); uint32 q1FenceVa; uint32 (q1FenceVa >>> 32); 0xE09E0901u; 0u |]
    writeDwords v2Phys.[0] q1Batch
    db64 0x54 (uint64 q1Batch.Length)
    let q1Blocked = dev.HqdBlocked(1, 1, 0) && mem.Read32 (v2Phys.[1] + 0x20UL) = 4u
    mem.Write32(v2Phys.[1] + 0x10UL, 0x77u)
    dev.PollMec()
    let ivH, _, ivPasid, ivD0, _, _ = readIv ihRing 0
    let expectedRingId = ((0 &&& 7) <<< 4) ||| ((1 &&& 3) <<< 2) ||| (1 &&& 3) // 5
    let q1RunOk =
        q1Blocked && not (dev.HqdBlocked(1, 1, 0)) && not (dev.HqdFaulted(1, 1, 0)) &&
        mem.Read32 (v2Phys.[1] + 0x20UL) = 10u &&
        mem.Read32 (v2Phys.[1] + 0x30UL) = 0xC001C0DEu &&
        mem.Read32 (v2Phys.[1] + 0x40UL) = 0xE09E0901u &&
        mem.Read32 (v2Phys.[1]) = uint32 q1Batch.Length &&
        dev.HqdEops(1, 1, 0) = 1L &&
        (ivH &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_GRBM_CP &&
        ((ivH >>> 8) &&& 0xFFu) = uint32 Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT &&
        ((ivH >>> 16) &&& 0xFFu) = uint32 expectedRingId &&
        ((ivH >>> 24) &&& 0xFu) = 2u && ivPasid = 0x2222u && ivD0 = 0xE09E0901u

    // UNMAP_QUEUES (1.1.0 by doorbell 0x54) writes back rptr/wptr to MQD while keeping KIQ active.
    let kiqUnmap1 =
        [| pm4 Navi22Regs.PACKET3_UNMAP_QUEUES 4
           (1u <<< 29) ||| (0u <<< 4) ||| 0u // numQ=1, queueSel=0 (doorbell list), action=PREEMPT_QUEUES
           (0x54u <<< 2); 0u; 0u; 0u |]
    let kW1 = kiqMap1.Length
    writeDwords (kiqRb + uint64 (kW1 * 4)) kiqUnmap1
    db64 0x50 (uint64 (kW1 + kiqUnmap1.Length))
    let unmapOk =
        dev.HqdActive(1, 0, 0) && not (dev.HqdActive(1, 1, 0)) &&
        mem.Read32 (mqd1 + 138UL * 4UL) = uint32 q1Batch.Length &&
        mem.Read64 (mqd1 + 182UL * 4UL) = uint64 q1Batch.Length

    // Posted doorbell before MAP_QUEUES claims it: pause KIQ on WAIT_REG_MEM right before MAP_QUEUES
    // for 1.2.0 (db 0x58), ring db 0x58 while kiqPending() is true, then release WAIT_REG_MEM and
    // verify 1.2.0 claims the posted doorbell and executes immediately without a second doorbell write.
    let kiqWait = 0x0C26_0000UL
    mem.Write32(kiqWait, 0u)
    writeMqdField mqd2 128 (uint32 mqd2)
    writeMqdField mqd2 129 (uint32 (mqd2 >>> 32))
    writeMqdField mqd2 131 0u // VMID 0
    writeMqdField mqd2 136 (uint32 (q2Rb >>> 8))
    writeMqdField mqd2 137 (uint32 (q2Rb >>> 40))
    writeMqdField mqd2 145 8u
    let q2Batch = [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 q2Dst; uint32 (q2Dst >>> 32); 0x55667788u |]
    writeDwords q2Rb q2Batch
    let kiqMap2 =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 kiqWait; uint32 (kiqWait >>> 32); 1u; 1u; 4u
           pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (0u <<< 18) ||| (2u <<< 16) ||| (0u <<< 13)
           (0x58u <<< 2); uint32 mqd2; uint32 (mqd2 >>> 32); 0u; 0u |]
    let kW2 = kW1 + kiqUnmap1.Length
    writeDwords (kiqRb + uint64 (kW2 * 4)) kiqMap2
    db64 0x50 (uint64 (kW2 + kiqMap2.Length))
    let kiqBlocked = dev.HqdBlocked(1, 0, 0) && not (dev.HqdActive(1, 2, 0))
    // Ring db 0x58 BEFORE MAP_QUEUES runs (buffered in hqdPostedDoorbells).
    db64 0x58 (uint64 q2Batch.Length)
    let q2StillZero = mem.Read32 q2Dst = 0u
    mem.Write32(kiqWait, 1u)
    dev.PollMec()
    let q2Ok =
        kiqBlocked && q2StillZero &&
        dev.HqdActive(1, 2, 0) && dev.HqdDoorbell(1, 2, 0) = 0x58 &&
        mem.Read32 q2Dst = 0x55667788u

    // MMIO CP_HQD_DEQUEUE_REQUEST unmaps 1.2.0.
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 2 0)
    set (gcOff Navi22Regs.CP_HQD_DEQUEUE_REQUEST) 1u
    let deqOk = not (dev.HqdActive(1, 2, 0))

    // KIQ opcodes on GFX ring 0 must fault cleanly.
    let cpRb = 0x0C30_0000UL
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    let badKiq = [| pm4 Navi22Regs.PACKET3_QUERY_STATUS 5; 0u; 0u; 0u; 0u; 0u; 0u |]
    writeDwords cpRb badKiq
    set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 badKiq.Length)
    let ring0RejectOk = dev.CpFaulted

    dev.Reset()
    let rstOk =
        not (dev.HqdActive(1, 0, 0)) && not (dev.HqdActive(1, 1, 0)) &&
        get (gcOff Navi22Regs.CP_MEC_CNTL) = ((1u <<< 28) ||| (1u <<< 30))
    check "Navi GFX10 MEC/KIQ stub: HQD banking, MAP/UNMAP/QUERY_STATUS, VMID2 EOP, dequeue & reset"
        (coldOk && bankOk && mapOk && q1RunOk && unmapOk && q2Ok && deqOk && ring0RejectOk && rstOk)
        $"cold={coldOk} bank={bankOk} map={mapOk} q1={q1RunOk} unmap={unmapOk} q2={q2Ok} deq={deqOk} r0={ring0RejectOk} rst={rstOk}"

let testNavi22Gfx10CpWave6 () =
    // Cold default 3-arg Navi22 keeps SH regs zero and stays halted.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk = cold.ReadShReg 0x2E0C = 0u

    let _, dev, mem, gcOff, gc1Off, _, get, set, _, db64, map4Level, _, writeDwords = makeNavi22TestEnv ()
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let cpRb = 0x0D00_0000UL
    let data0 = 0x0D10_0000UL
    let vaBase = 0x0070_0000_0000UL
    // Two non-contiguous physical pages for VMID 2 cross-page tests, plus extra pages for IBs/ring/poll.
    let v2Phys = [| 0x5100_0000UL; 0x5105_0000UL; 0x5109_0000UL; 0x510D_0000UL; 0x5110_0000UL |]
    map4Level 2 0x0D20_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys

    let resetCpRing rbBase rbLog2Dw =
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rbBase >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rbBase >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) rbLog2Dw
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x44u <<< 2))
        set (gcOff Navi22Regs.CP_RB_VMID) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u

    // ---- SET_SH_REG (0x76): multi-dword write, BarRead, COPY_DATA srcSel=0, bounds & short faults.
    resetCpRing cpRb 8u // 512 dwords
    let shOut = data0
    let shBatch =
        [| pm4 Navi22Regs.PACKET3_SET_SH_REG 2; 0x20Cu; 0xABCD1234u; 0x5678EF01u // 0x2E0C, 0x2E0D
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; (5u <<< 8) ||| 0u ||| (1u <<< 16); 0x2E0Cu; 0u; uint32 shOut; uint32 (shOut >>> 32) |]
    writeDwords cpRb shBatch
    db64 0x44 (uint64 shBatch.Length)
    let shOk =
        not dev.CpFaulted &&
        dev.ReadShReg 0x2E0C = 0xABCD1234u &&
        dev.ReadShReg 0x2E0D = 0x5678EF01u &&
        get (uint64 0x2E0C * 4UL) = 0xABCD1234u &&
        mem.Read64 shOut = 0x5678_EF01_ABCD_1234UL

    // Out-of-range SET_SH_REG (0x2C00 + 0x3FF, count 2 -> exceeds 0x3000) faults cleanly.
    resetCpRing cpRb 8u
    let badShOob = [| pm4 Navi22Regs.PACKET3_SET_SH_REG 2; 0x3FFu; 1u; 2u |]
    writeDwords cpRb badShOob
    db64 0x44 (uint64 badShOob.Length)
    let shOobFault = dev.CpFaulted

    // Too-short SET_SH_REG (cnt=0) faults cleanly.
    resetCpRing cpRb 8u
    let badShShort = [| pm4 Navi22Regs.PACKET3_SET_SH_REG 0; 0x20Cu |]
    writeDwords cpRb badShShort
    db64 0x44 (uint64 badShShort.Length)
    let shShortFault = dev.CpFaulted

    // ---- COND_EXEC (0x22): partial skip block waits, skip on 0, exec on nonzero, IB bounds & length faults.
    resetCpRing cpRb 8u
    let condFlag0 = data0 + 0x10UL
    let condFlag1 = data0 + 0x14UL
    let condDst0 = data0 + 0x20UL
    let condDst1 = data0 + 0x24UL
    mem.Write32(condFlag0, 0u)
    mem.Write32(condFlag1, 1u)
    mem.Write32(condDst0, 0x11u)
    mem.Write32(condDst1, 0x22u)
    let condRing =
        [| pm4 Navi22Regs.PACKET3_COND_EXEC 3; uint32 condFlag0; uint32 (condFlag0 >>> 32); 0u; 5u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 condDst0; uint32 (condDst0 >>> 32); 0xBAD00001u
           pm4 Navi22Regs.PACKET3_COND_EXEC 3; uint32 condFlag1; uint32 (condFlag1 >>> 32); 0u; 5u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 condDst1; uint32 (condDst1 >>> 32); 0x600D0002u |]
    writeDwords cpRb condRing
    // Submit partial skip block first (5-dword COND_EXEC + only 2 dwords of body).
    db64 0x44 7UL
    let condPartialStalled = not dev.CpFaulted && dev.CpRptr = 0UL && mem.Read32 condDst0 = 0x11u && mem.Read32 condDst1 = 0x22u
    db64 0x44 (uint64 condRing.Length)
    let condOk =
        condPartialStalled && not dev.CpFaulted &&
        mem.Read32 condDst0 = 0x11u && mem.Read32 condDst1 = 0x600D0002u

    // COND_EXEC inside IB with skip exceeding IB bounds must fault cleanly.
    let badCondIb = data0 + 0x200UL
    writeDwords badCondIb [| pm4 Navi22Regs.PACKET3_COND_EXEC 3; uint32 condFlag0; uint32 (condFlag0 >>> 32); 0u; 20u |]
    resetCpRing cpRb 8u
    let callBadCondIb = [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 badCondIb; uint32 (badCondIb >>> 32); 5u |]
    writeDwords cpRb callBadCondIb
    db64 0x44 (uint64 callBadCondIb.Length)
    let condIbFault = dev.CpFaulted

    // Wrong length COND_EXEC faults cleanly.
    resetCpRing cpRb 8u
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_COND_EXEC 2; uint32 condFlag0; uint32 (condFlag0 >>> 32); 0u |]
    db64 0x44 4UL
    let condLenFault = dev.CpFaulted

    // Unmapped COND_EXEC address in VMID 2 latches GFXHUB fault.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    resetCpRing cpRb 8u
    set (gcOff Navi22Regs.CP_RB_VMID) 2u
    let badVa = vaBase + 0x80000UL
    writeDwords v2Phys.[0] [| pm4 Navi22Regs.PACKET3_COND_EXEC 3; uint32 badVa; uint32 (badVa >>> 32); 0u; 0u |]
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (vaBase >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (vaBase >>> 40))
    db64 0x44 5UL
    let condUnmappedFault = dev.CpFaulted && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // ---- DMA_DATA (0x50): mem->mem cross-page (VMID 2), L2->L2, immediate pattern >4 KiB, 0 bytes, error cases.
    let srcOff = 0xF80UL
    let dstOff = 0xF00UL
    let dmaLen = 0x140 // 320 bytes crossing page 0->1 and page 2->3
    for i in 0 .. dmaLen - 1 do
        let p = if srcOff + uint64 i < 0x1000UL then v2Phys.[0] + srcOff + uint64 i else v2Phys.[1] + (srcOff + uint64 i - 0x1000UL)
        mem.WriteBytes(p, [| byte ((i * 7 + 3) &&& 0xFF) |], 0, 1) |> ignore
    let dmaSrcVa = vaBase + srcOff
    let dmaDstVa = vaBase + 0x2000UL + dstOff
    let dmaL2DstVa = vaBase + 0x3000UL + 0x100UL
    let dmaPatDst = data0 + 0x1000UL
    let dmaPatLen = 4100 // crosses 4096-byte staging buffer
    let dmaIb =
        [| // mem -> mem cross-page (srcSel=0, dstSel=0)
           pm4 Navi22Regs.PACKET3_DMA_DATA 5; 0u; uint32 dmaSrcVa; uint32 (dmaSrcVa >>> 32); uint32 dmaDstVa; uint32 (dmaDstVa >>> 32); uint32 dmaLen
           // L2 -> L2 (srcSel=3, dstSel=3)
           pm4 Navi22Regs.PACKET3_DMA_DATA 5; (3u <<< 29) ||| (3u <<< 20); uint32 dmaDstVa; uint32 (dmaDstVa >>> 32); uint32 dmaL2DstVa; uint32 (dmaL2DstVa >>> 32); uint32 dmaLen
           // 0-byte DMA_DATA no-op
           pm4 Navi22Regs.PACKET3_DMA_DATA 5; 0u; 0u; 0u; 0u; 0u; 0u |]
    resetCpRing cpRb 8u
    let dmaIbPhys = v2Phys.[4]
    let dmaIbVa = vaBase + 0x4000UL
    writeDwords dmaIbPhys dmaIb
    let callDmaIb = [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 dmaIbVa; uint32 (dmaIbVa >>> 32); uint32 dmaIb.Length ||| (2u <<< 24) |]
    writeDwords cpRb callDmaIb
    db64 0x44 (uint64 callDmaIb.Length)
    let mutMatches =
        let mutable ok = true
        let b = Array.zeroCreate<byte> 1
        for i in 0 .. dmaLen - 1 do
            let exp = byte ((i * 7 + 3) &&& 0xFF)
            let pd = if dstOff + uint64 i < 0x1000UL then v2Phys.[2] + dstOff + uint64 i else v2Phys.[3] + (dstOff + uint64 i - 0x1000UL)
            let pl = v2Phys.[3] + 0x100UL + uint64 i
            ok <- ok && mem.ReadBytes(pd, b, 0, 1) && b.[0] = exp && mem.ReadBytes(pl, b, 0, 1) && b.[0] = exp
        ok

    // Immediate pattern fill (> 4096 bytes) on ring 0.
    resetCpRing cpRb 8u
    let patVal = 0x11223344u
    let dmaPatBatch = [| pm4 Navi22Regs.PACKET3_DMA_DATA 5; (2u <<< 29); patVal; 0u; uint32 dmaPatDst; uint32 (dmaPatDst >>> 32); uint32 dmaPatLen |]
    writeDwords cpRb dmaPatBatch
    db64 0x44 (uint64 dmaPatBatch.Length)
    let patOk =
        not dev.CpFaulted &&
        mem.Read32 dmaPatDst = patVal &&
        mem.Read32 (dmaPatDst + 4092UL) = patVal &&
        mem.Read32 (dmaPatDst + 4096UL) = patVal
    let dmaOk = mutMatches && patOk

    // DMA_DATA error cases: unsupported DST_SEL, unsupported SRC_SEL, wrong length, address wraparound.
    resetCpRing cpRb 8u
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_DMA_DATA 5; (1u <<< 20); 0u; 0u; 0u; 0u; 16u |]
    db64 0x44 7UL
    let dmaBadDst = dev.CpFaulted

    resetCpRing cpRb 8u
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_DMA_DATA 5; (1u <<< 29); 0u; 0u; 0u; 0u; 16u |]
    db64 0x44 7UL
    let dmaBadSrc = dev.CpFaulted

    resetCpRing cpRb 8u
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_DMA_DATA 4; 0u; 0u; 0u; 0u; 0u |]
    db64 0x44 6UL
    let dmaBadLen = dev.CpFaulted

    resetCpRing cpRb 8u
    let wrapAddr = UInt64.MaxValue - 2UL
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_DMA_DATA 5; (2u <<< 29); 0xAAu; 0u; uint32 wrapAddr; uint32 (wrapAddr >>> 32); 8u |]
    db64 0x44 7UL
    let dmaWrapFault = dev.CpFaulted

    // DMA_DATA unmapped destination in VMID 2 latches write fault (RW bit 18).
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    resetCpRing cpRb 8u
    let dmaFaultIb = [| pm4 Navi22Regs.PACKET3_DMA_DATA 5; (2u <<< 29); 0x55u; 0u; uint32 badVa; uint32 (badVa >>> 32); 16u |]
    writeDwords dmaIbPhys dmaFaultIb
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 dmaIbVa; uint32 (dmaIbVa >>> 32); uint32 dmaFaultIb.Length ||| (2u <<< 24) |]
    db64 0x44 4UL
    let dmaFaultSt = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let dmaUnmapFault = dev.CpFaulted && (dmaFaultSt &&& (1u <<< 8)) <> 0u && (dmaFaultSt &&& (1u <<< 18)) <> 0u

    // ---- COND_INDIRECT_BUFFER (0x3F, 14 dwords): mode=1 if, mode=2 if/else, pause/resume, nested IB, error cases.
    let cIbVal = data0 + 0x2000UL
    let cIbWait = data0 + 0x2008UL
    let cIbThenDst = data0 + 0x2010UL
    let cIbElseDst = data0 + 0x2014UL
    let cIbAfterDst = data0 + 0x2018UL
    let cIbOuterAfter = data0 + 0x201CUL
    let cIbThen = data0 + 0x2100UL
    let cIbElse = data0 + 0x2200UL
    let cIbOuter = data0 + 0x2300UL
    mem.Write64(cIbVal, 0x0000_0005_DEAD_BEEFUL) // match high dword masked with 0x0000_00FF_0000_0000
    mem.Write32(cIbWait, 0u)
    mem.Write32(cIbThenDst, 0u)
    mem.Write32(cIbElseDst, 0u)
    mem.Write32(cIbAfterDst, 0u)
    mem.Write32(cIbOuterAfter, 0u)
    let thenPkts =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 cIbWait; uint32 (cIbWait >>> 32); 1u; 1u; 4u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 cIbThenDst; uint32 (cIbThenDst >>> 32); 0x74E00001u |]
    let elsePkts =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 cIbElseDst; uint32 (cIbElseDst >>> 32); 0xE15E0002u |]
    writeDwords cIbThen thenPkts
    writeDwords cIbElse elsePkts
    let condIbPkt mode func condAddr mask refVal (thenA: uint64) thenLen (elseA: uint64) elseLen =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 12
           mode ||| (func <<< 8)
           uint32 condAddr; uint32 (condAddr >>> 32)
           uint32 mask; uint32 (mask >>> 32)
           uint32 refVal; uint32 (refVal >>> 32)
           uint32 thenA; uint32 (thenA >>> 32); uint32 thenLen
           uint32 elseA; uint32 (elseA >>> 32); uint32 elseLen |]
    // Case 1: mode=1 (if), match passes -> then pauses on WAIT_REG_MEM, PollCp resumes both then & trailing ring write.
    resetCpRing cpRb 8u
    let cBatch1 =
        Array.append
            (condIbPkt 1u 3u cIbVal 0x0000_00FF_0000_0000UL 0x0000_0005_0000_0000UL cIbThen thenPkts.Length cIbElse elsePkts.Length)
            [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 cIbAfterDst; uint32 (cIbAfterDst >>> 32); 0xAF7E0003u |]
    writeDwords cpRb cBatch1
    db64 0x44 (uint64 cBatch1.Length)
    let c1Paused = dev.CpBlocked && not dev.CpFaulted && mem.Read32 cIbThenDst = 0u && mem.Read32 cIbAfterDst = 0u
    mem.Write32(cIbWait, 1u)
    dev.PollCp()
    let c1Ok = c1Paused && not dev.CpBlocked && not dev.CpFaulted && mem.Read32 cIbThenDst = 0x74E00001u && mem.Read32 cIbElseDst = 0u && mem.Read32 cIbAfterDst = 0xAF7E0003u

    // Case 2: mode=1 (if), condition fails -> skipped cleanly.
    resetCpRing cpRb 8u
    mem.Write32(cIbThenDst, 0u)
    let cBatch2 = condIbPkt 1u 3u cIbVal 0x0000_00FF_0000_0000UL 0x0000_0006_0000_0000UL cIbThen thenPkts.Length cIbElse elsePkts.Length
    writeDwords cpRb cBatch2
    db64 0x44 (uint64 cBatch2.Length)
    let c2Ok = not dev.CpBlocked && not dev.CpFaulted && mem.Read32 cIbThenDst = 0u && mem.Read32 cIbElseDst = 0u

    // Case 3: mode=2 (if/else), condition fails -> else branch executes.
    resetCpRing cpRb 8u
    let cBatch3 = condIbPkt 2u 3u cIbVal 0x0000_00FF_0000_0000UL 0x0000_0006_0000_0000UL cIbThen thenPkts.Length cIbElse elsePkts.Length
    writeDwords cpRb cBatch3
    db64 0x44 (uint64 cBatch3.Length)
    let c3Ok = not dev.CpFaulted && mem.Read32 cIbThenDst = 0u && mem.Read32 cIbElseDst = 0xE15E0002u

    // Case 4: nested COND_INDIRECT_BUFFER inside outer IB pauses and resumes outer tail.
    mem.Write32(cIbWait, 0u)
    mem.Write32(cIbThenDst, 0u)
    let outerPkts =
        Array.append
            (condIbPkt 1u 3u cIbVal 0x0000_00FF_0000_0000UL 0x0000_0005_0000_0000UL cIbThen thenPkts.Length 0UL 0)
            [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 cIbOuterAfter; uint32 (cIbOuterAfter >>> 32); 0x007E0004u |]
    writeDwords cIbOuter outerPkts
    resetCpRing cpRb 8u
    let callOuter = [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 cIbOuter; uint32 (cIbOuter >>> 32); uint32 outerPkts.Length |]
    writeDwords cpRb callOuter
    db64 0x44 (uint64 callOuter.Length)
    let c4Paused = dev.CpBlocked && mem.Read32 cIbOuterAfter = 0u
    mem.Write32(cIbWait, 1u)
    dev.PollCp()
    let c4Ok = c4Paused && not dev.CpBlocked && not dev.CpFaulted && mem.Read32 cIbThenDst = 0x74E00001u && mem.Read32 cIbOuterAfter = 0x007E0004u

    // Error cases: invalid mode=0, func=7, bad IB length=6.
    resetCpRing cpRb 8u
    writeDwords cpRb (condIbPkt 0u 3u cIbVal 0UL 0UL cIbThen thenPkts.Length 0UL 0)
    db64 0x44 14UL
    let cBadMode = dev.CpFaulted

    resetCpRing cpRb 8u
    writeDwords cpRb (condIbPkt 1u 7u cIbVal 0UL 0UL cIbThen thenPkts.Length 0UL 0)
    db64 0x44 14UL
    let cBadFunc = dev.CpFaulted

    resetCpRing cpRb 8u
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 4; 0u; 0u; 0u; 0u; 0u |]
    db64 0x44 6UL
    let cBadLen = dev.CpFaulted

    let condIbOk = c1Ok && c2Ok && c3Ok && c4Ok && cBadMode && cBadFunc && cBadLen

    // ---- CP_HQD_PQ_WPTR_POLL_ADDR on MEC queue 1.0.0 (VMID 2): initial poll, PollMec update, doorbell non-clobber, unmapped poll fault.
    let pollVa = vaBase + 0x1000UL
    let pollPhys = v2Phys.[1]
    let mqOutVa = vaBase + 0x1010UL
    let mqOutPhys = v2Phys.[1] + 0x10UL
    let mqShOutVa = vaBase + 0x1020UL
    let mqShOutPhys = v2Phys.[1] + 0x20UL
    let mqPkt1 =
        [| pm4 Navi22Regs.PACKET3_SET_SH_REG 1; 0x212u; 0xCAFEBABEu // 0x2E12
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 mqOutVa; uint32 (mqOutVa >>> 32); 0x11112222u |]
    writeDwords v2Phys.[0] mqPkt1
    mem.Write64(pollPhys, uint64 mqPkt1.Length)
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0u // normal compute queue
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28) // unhalt MEC1
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 2u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (vaBase >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (vaBase >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 pollVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (pollVa >>> 32))
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x60u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let pollInitOk =
        not (dev.HqdFaulted(1, 0, 0)) &&
        dev.ReadShReg 0x2E12 = 0xCAFEBABEu &&
        mem.Read32 mqOutPhys = 0x11112222u &&
        dev.HqdRptr(1, 0, 0) = uint64 mqPkt1.Length

    // Update poll slot and trigger PollMec().
    let mqPkt2 =
        [| pm4 Navi22Regs.PACKET3_COPY_DATA 4; (5u <<< 8) ||| 0u; 0x2E12u; 0u; uint32 mqShOutVa; uint32 (mqShOutVa >>> 32) |]
    writeDwords (v2Phys.[0] + uint64 (mqPkt1.Length * 4)) mqPkt2
    mem.Write64(pollPhys, uint64 (mqPkt1.Length + mqPkt2.Length))
    dev.PollMec()
    let pollUpdateOk =
        not (dev.HqdFaulted(1, 0, 0)) &&
        mem.Read32 mqShOutPhys = 0xCAFEBABEu &&
        dev.HqdRptr(1, 0, 0) = uint64 (mqPkt1.Length + mqPkt2.Length)

    // Interleaved doorbell write is not clobbered by PollMec() when poll memory didn't change.
    let mqPkt3 =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 mqOutVa; uint32 (mqOutVa >>> 32); 0x33334444u |]
    let off3 = mqPkt1.Length + mqPkt2.Length
    writeDwords (v2Phys.[0] + uint64 (off3 * 4)) mqPkt3
    db64 0x60 (uint64 (off3 + mqPkt3.Length))
    dev.PollMec()
    let pollNoClobberOk =
        mem.Read32 mqOutPhys = 0x33334444u &&
        dev.HqdWptr(1, 0, 0) = uint64 (off3 + mqPkt3.Length) &&
        not (dev.HqdFaulted(1, 0, 0))

    // Unmapped CP_HQD_PQ_WPTR_POLL_ADDR faults cleanly on PollMec().
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 1 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 2u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (vaBase >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (vaBase >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 badVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (badVa >>> 32))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    dev.PollMec()
    let pollUnmapFault = dev.HqdFaulted(1, 1, 0) && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    dev.Reset()
    let rstOk = dev.ReadShReg 0x2E0C = 0u && dev.ReadShReg 0x2E12 = 0u

    check "Navi GFX10 CP/MEC Wave 6: SET_SH_REG, COND_EXEC, DMA_DATA, COND_IB & WPTR_POLL_ADDR"
        (coldOk && shOk && shOobFault && shShortFault && condOk && condIbFault && condLenFault && condUnmappedFault &&
         dmaOk && dmaBadDst && dmaBadSrc && dmaBadLen && dmaWrapFault && dmaUnmapFault &&
         condIbOk && pollInitOk && pollUpdateOk && pollNoClobberOk && pollUnmapFault && rstOk)
        $"cold={coldOk} sh={shOk}/{shOobFault}/{shShortFault} cond={condOk}/{condIbFault}/{condLenFault}/{condUnmappedFault} dma={dmaOk}/{dmaBadDst}/{dmaBadSrc}/{dmaBadLen}/{dmaWrapFault}/{dmaUnmapFault} cib={condIbOk} poll={pollInitOk}/{pollUpdateOk}/{pollNoClobberOk}/{pollUnmapFault} rst={rstOk}"

let testNavi22Sdma52SubwinAndAtomic () =
    let _, dev, mem, gcOff, gc1Off, _, get, set, _, db64, map4Level, _, writeDwords = makeNavi22TestEnv ()
    let sdmaRb = 0x0E00_0000UL
    let vaBase = 0x0080_0000_0000UL
    let v2Phys = [| 0x5200_0000UL; 0x5205_0000UL; 0x520A_0000UL; 0x520E_0000UL; 0x5212_0000UL |]
    map4Level 2 0x0E10_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys
    let sdmaRbV2Va = vaBase + 0x4400UL
    let sdmaRbV2Phys = v2Phys.[4] + 0x400UL

    let resetSdma0 vmid =
        let rbAddr = if vmid = 0 then sdmaRb else sdmaRbV2Va
        set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbAddr >>> 8))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbAddr >>> 40))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x20u <<< 2)
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (8u <<< 1) ||| (uint32 vmid <<< 24)) // 1024 B ring
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u

    // ---- COPY_LINEAR_SUBWIN (op=1, sub=4, 13 dwords): 17x4x2 4-byte elements across non-contiguous VMID 2 pages.
    let srcPitchEl, srcSliceEl = 32, 32 * 8 // 128 B/row, 1024 B/slice
    let dstPitchEl, dstSliceEl = 24, 24 * 6 // 96 B/row, 576 B/slice
    let srcX, srcY, srcZ = 3, 2, 1
    let dstX, dstY, dstZ = 5, 1, 1
    let w, h, d = 17, 4, 2
    // Place src across VMID 2 page 0->1 boundary (0x0E00), dst across page 2->3 boundary (0x0E00).
    let srcVa = vaBase + 0x0E00UL
    let dstVa = vaBase + 0x2E00UL
    let v2At va =
        let pg = int ((va - vaBase) >>> 12)
        v2Phys.[pg] + ((va - vaBase) &&& 0xFFFUL)
    let wrU32Va va v = mem.Write32(v2At va, v)
    let rdU32Va va = mem.Read32(v2At va)
    // Fill source and sentinel destination.
    for z in 0 .. 3 do
        for y in 0 .. 7 do
            for x in 0 .. srcPitchEl - 1 do
                wrU32Va (srcVa + uint64 (((z * srcSliceEl) + (y * srcPitchEl) + x) * 4)) (0x10000000u ||| uint32 (z <<< 16) ||| uint32 (y <<< 8) ||| uint32 x)
    for z in 0 .. 3 do
        for y in 0 .. 5 do
            for x in 0 .. dstPitchEl - 1 do
                wrU32Va (dstVa + uint64 (((z * dstSliceEl) + (y * dstPitchEl) + x) * 4)) 0xAAAAAAAAu

    let subwinPkt shift extraHdr extraDw12 sA sP sSl dA dP dSl =
        [| (1u ||| (4u <<< 8) ||| (uint32 shift <<< 29) ||| extraHdr)
           uint32 sA; uint32 (sA >>> 32)
           uint32 srcX ||| (uint32 srcY <<< 16)
           uint32 srcZ ||| (uint32 (sP - 1) <<< 13)
           uint32 (sSl - 1)
           uint32 dA; uint32 (dA >>> 32)
           uint32 dstX ||| (uint32 dstY <<< 16)
           uint32 dstZ ||| (uint32 (dP - 1) <<< 13)
           uint32 (dSl - 1)
           uint32 (w - 1) ||| (uint32 (h - 1) <<< 16)
           uint32 (d - 1) ||| extraDw12 |]
    let sw = subwinPkt 2 0u 0u srcVa srcPitchEl srcSliceEl dstVa dstPitchEl dstSliceEl
    resetSdma0 2
    writeDwords sdmaRbV2Phys sw
    // Wait on incomplete packet (only 8 of 13 dwords).
    db64 0x20 (8UL * 4UL)
    let swWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL
    db64 0x20 (uint64 (sw.Length * 4))
    let mutable swDataOk = swWaited && not (dev.SdmaFaulted 0)
    for z in 0 .. 3 do
        for y in 0 .. 5 do
            for x in 0 .. dstPitchEl - 1 do
                let got = rdU32Va (dstVa + uint64 (((z * dstSliceEl) + (y * dstPitchEl) + x) * 4))
                let inBox = x >= dstX && x < dstX + w && y >= dstY && y < dstY + h && z >= dstZ && z < dstZ + d
                let exp =
                    if inBox then
                        let sx, sy, sz = srcX + (x - dstX), srcY + (y - dstY), srcZ + (z - dstZ)
                        0x10000000u ||| uint32 (sz <<< 16) ||| uint32 (sy <<< 8) ||| uint32 sx
                    else 0xAAAAAAAAu
                swDataOk <- swDataOk && (got = exp)

    // 1-byte and 16-byte element sizes.
    let eSrc = 0x0E20_0000UL
    let eDst = 0x0E20_1000UL
    for i in 0 .. 63 do mem.WriteBytes(eSrc + uint64 i, [| byte (i + 1) |], 0, 1) |> ignore
    resetSdma0 0
    let sw1 = [| 1u ||| (4u <<< 8); uint32 eSrc; uint32 (eSrc >>> 32); 0u; 15u <<< 13; 63u; uint32 eDst; uint32 (eDst >>> 32); 0u; 15u <<< 13; 63u; 7u ||| (1u <<< 16); 0u |]
    let sw16 = [| 1u ||| (4u <<< 8) ||| (4u <<< 29); uint32 (eSrc + 32UL); uint32 (eSrc >>> 32); 0u; 1u <<< 13; 3u; uint32 (eDst + 32UL); uint32 (eDst >>> 32); 0u; 1u <<< 13; 3u; 0u; 0u |]
    writeDwords sdmaRb (Array.append sw1 sw16)
    db64 0x20 (uint64 ((sw1.Length + sw16.Length) * 4))
    let swElemOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read64 eDst = 0x0807060504030201UL &&
        mem.Read64 (eDst + 16UL) = 0x1817161514131211UL &&
        mem.Read64 (eDst + 32UL) = 0x2827262524232221UL &&
        mem.Read64 (eDst + 40UL) = 0x302F2E2D2C2B2A29UL

    // Reject TMZ, byte-swap, invalid elementSize=5, address wraparound, unmapped dst fault.
    resetSdma0 0
    writeDwords sdmaRb (subwinPkt 2 (1u <<< 18) 0u eSrc 16 64 eDst 16 64)
    db64 0x20 (13UL * 4UL)
    let swTmzFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (subwinPkt 2 0u (1u <<< 16) eSrc 16 64 eDst 16 64)
    db64 0x20 (13UL * 4UL)
    let swSwapFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (subwinPkt 5 0u 0u eSrc 16 64 eDst 16 64)
    db64 0x20 (13UL * 4UL)
    let swShiftFault = dev.SdmaFaulted 0

    resetSdma0 0
    let wrapA = UInt64.MaxValue - 4UL
    writeDwords sdmaRb (subwinPkt 2 0u 0u eSrc 16 64 wrapA 16 64)
    db64 0x20 (13UL * 4UL)
    let swWrapFault = dev.SdmaFaulted 0

    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    resetSdma0 2
    let badVa = vaBase + 0x80000UL
    writeDwords sdmaRbV2Phys (subwinPkt 2 0u 0u srcVa 16 64 badVa 16 64)
    db64 0x20 (13UL * 4UL)
    let swUnmapSt = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let swUnmapFault = dev.SdmaFaulted 0 && (swUnmapSt &&& (1u <<< 8)) <> 0u && (swUnmapSt &&& (1u <<< 18)) <> 0u

    // ---- ATOMIC (op=10, 8 dwords): 32/64-bit integer ops, single-pass & looping CAS (ring & IB), error cases.
    let atBase = 0x0E30_0000UL
    let atPkt aop loopBit (addr: uint64) (src: uint64) (cmp: uint64) =
        [| 10u ||| (loopBit <<< 16) ||| (aop <<< 25)
           uint32 addr; uint32 (addr >>> 32)
           uint32 src; uint32 (src >>> 32)
           uint32 cmp; uint32 (cmp >>> 32)
           4u |]
    mem.Write32(atBase, 10u)
    mem.Write64(atBase + 8UL, 0x0000_0000_FFFF_FFFEUL)
    mem.Write32(atBase + 16UL, 0x42u)
    mem.Write64(atBase + 24UL, 5UL)
    mem.Write32(atBase + 32UL, 0x10u)
    mem.Write32(atBase + 36UL, 0xF0u)
    mem.Write32(atBase + 40UL, 0x01u)
    let batchAt =
        Array.concat
            [| atPkt 0x4Fu 0u atBase 7UL 0UL                      // 32-bit ADD (non-returning bit 6)
               atPkt 0x2Fu 0u (atBase + 8UL) 5UL 0UL              // 64-bit ADD crossing dword boundary
               atPkt 0x08u 0u (atBase + 16UL) 0x99UL 0x1234UL     // 32-bit failed single-pass CAS
               atPkt 0x39u 0u (atBase + 24UL) 100UL 0UL           // 64-bit DEC (5 -> 4)
               atPkt 0x11u 0u (atBase + 32UL) 0xFFFF_FFFFUL 0UL   // 32-bit SMIN(0x10, -1) -> -1
               atPkt 0x15u 0u (atBase + 36UL) 0x3CUL 0UL          // 32-bit AND(0xF0, 0x3C) -> 0x30
               atPkt 0x18u 0u (atBase + 40UL) 1UL 0UL |]          // 32-bit INC(1, max=1) -> 0
    resetSdma0 0
    writeDwords sdmaRb batchAt
    // Wait on incomplete packet (5 of 8 dwords).
    db64 0x20 (5UL * 4UL)
    let atWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && mem.Read32 atBase = 10u
    db64 0x20 (uint64 (batchAt.Length * 4))
    let atOpsOk =
        atWaited && not (dev.SdmaFaulted 0) &&
        mem.Read32 atBase = 17u &&
        mem.Read64 (atBase + 8UL) = 0x0000_0001_0000_0003UL &&
        mem.Read32 (atBase + 16UL) = 0x42u &&
        mem.Read64 (atBase + 24UL) = 4UL &&
        mem.Read32 (atBase + 32UL) = 0xFFFF_FFFFu &&
        mem.Read32 (atBase + 36UL) = 0x30u &&
        mem.Read32 (atBase + 40UL) = 0u

    // Looping 64-bit CAS at ring level.
    let casAddr = atBase + 0x100UL
    mem.Write64(casAddr, 1UL)
    resetSdma0 0
    writeDwords sdmaRb (atPkt 0x28u 1u casAddr 0x1234_5678_9ABC_DEF0UL 99UL)
    db64 0x20 (8UL * 4UL)
    let casBlocked = dev.SdmaBlocked 0 && not (dev.SdmaFaulted 0) && mem.Read64 casAddr = 1UL
    mem.Write64(casAddr, 99UL)
    dev.PollSdma 0
    let casResumed = not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) && mem.Read64 casAddr = 0x1234_5678_9ABC_DEF0UL

    // Looping 32-bit CAS inside an INDIRECT IB (VMID 2).
    let casIbVa = vaBase + 0x4000UL
    let casIbDstVa = vaBase + 0x4100UL
    mem.Write32(v2Phys.[4] + 0x100UL, 5u)
    let casIb = atPkt 0x08u 1u casIbDstVa 0x7777UL 42UL
    writeDwords v2Phys.[4] casIb
    resetSdma0 2
    writeDwords sdmaRbV2Phys [| 4u ||| (2u <<< 16); uint32 casIbVa; uint32 (casIbVa >>> 32); uint32 casIb.Length; 0u; 0u |]
    db64 0x20 (6UL * 4UL)
    let casIbBlocked = dev.SdmaBlocked 0 && mem.Read32 (v2Phys.[4] + 0x100UL) = 5u
    mem.Write32(v2Phys.[4] + 0x100UL, 42u)
    dev.PollSdma 0
    let casIbResumed = not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) && mem.Read32 (v2Phys.[4] + 0x100UL) = 0x7777u

    // ATOMIC error cases: TMZ, misaligned 64-bit, loop=1 with ADD, invalid op, wraparound, unmapped fault.
    resetSdma0 0
    writeDwords sdmaRb [| 10u ||| (1u <<< 18) ||| (0x0Fu <<< 25); uint32 atBase; uint32 (atBase >>> 32); 1u; 0u; 0u; 0u; 0u |]
    db64 0x20 (8UL * 4UL)
    let atTmzFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (atPkt 0x2Fu 0u (atBase + 4UL) 1UL 0UL)
    db64 0x20 (8UL * 4UL)
    let atMisalignFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (atPkt 0x0Fu 1u atBase 1UL 0UL)
    db64 0x20 (8UL * 4UL)
    let atLoopNonCasFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (atPkt 0x01u 0u atBase 1UL 0UL)
    db64 0x20 (8UL * 4UL)
    let atBadOpFault = dev.SdmaFaulted 0

    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    resetSdma0 2
    writeDwords sdmaRbV2Phys (atPkt 0x0Fu 0u badVa 1UL 0UL)
    db64 0x20 (8UL * 4UL)
    let atUnmapFault = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    check "Navi SDMA v5.2: COPY_LINEAR_SUBWIN & 32/64-bit ATOMIC (parity, loop/IB & faults)"
        (swDataOk && swElemOk && swTmzFault && swSwapFault && swShiftFault && swWrapFault && swUnmapFault &&
         atOpsOk && casBlocked && casResumed && casIbBlocked && casIbResumed &&
         atTmzFault && atMisalignFault && atLoopNonCasFault && atBadOpFault && atUnmapFault)
        $"sw={swDataOk}/{swElemOk}/{swTmzFault}/{swSwapFault}/{swShiftFault}/{swWrapFault}/{swUnmapFault} at={atOpsOk}/{casBlocked}/{casResumed}/{casIbBlocked}/{casIbResumed}/{atTmzFault}/{atMisalignFault}/{atLoopNonCasFault}/{atBadOpFault}/{atUnmapFault}"

let testNavi22Sdma52PtePdeTimestampSrbm () =
    let _, dev, mem, gcOff, gc1Off, _, get, set, _, db64, map4Level, _, writeDwords = makeNavi22TestEnv ()
    let sdmaRb = 0x0E20_0000UL
    let vaBase = 0x0088_0000_0000UL
    let badVa = vaBase + 0x9000UL
    let v2Phys = [| 0x5300_0000UL; 0x5305_0000UL; 0x530A_0000UL |]
    map4Level 2 0x0E30_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys
    let sdmaRbV2Phys = v2Phys.[0]

    let resetSdma0 vmid =
        let rbAddr = if vmid = 0 then sdmaRb else vaBase
        set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbAddr >>> 8))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbAddr >>> 40))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x20u <<< 2)
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (8u <<< 1) ||| (uint32 vmid <<< 24))
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u

    let pteGenPkt (pe: uint64) (flags: uint64) (addr: uint64) (incr: uint64) (count: uint32) =
        [| 12u; uint32 pe; uint32 (pe >>> 32); uint32 flags; uint32 (flags >>> 32)
           uint32 addr; uint32 (addr >>> 32); uint32 incr; uint32 (incr >>> 32); count - 1u |]
    let pteCopyPkt (src: uint64) (dst: uint64) (mask: uint64) (count: uint32) =
        [| 12u ||| (1u <<< 8); uint32 src; uint32 (src >>> 32); uint32 dst; uint32 (dst >>> 32)
           uint32 mask; uint32 (mask >>> 32); count - 1u |]

    // 1. PTEPDE_GEN (10 dwords): partial wait + VMID 2 generation + guard untouched.
    let genVa = vaBase + 0x1000UL
    let genPa = v2Phys.[1]
    mem.Write64(genPa + 32UL, 0xCAFE_BABE_DEAD_BEEFUL)
    let genPkt = pteGenPkt genVa 0x71UL 0x0000_0001_0000_0000UL 0x1000UL 4u
    resetSdma0 2
    writeDwords sdmaRbV2Phys genPkt
    db64 0x20 (7UL * 4UL)
    let genPartialWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && mem.Read64 genPa = 0UL
    db64 0x20 (10UL * 4UL)
    let genOk =
        genPartialWaited && not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 40UL &&
        mem.Read64 genPa = 0x0000_0001_0000_0071UL &&
        mem.Read64 (genPa + 8UL) = 0x0000_0001_0000_1071UL &&
        mem.Read64 (genPa + 16UL) = 0x0000_0001_0000_2071UL &&
        mem.Read64 (genPa + 24UL) = 0x0000_0001_0000_3071UL &&
        mem.Read64 (genPa + 32UL) = 0xCAFE_BABE_DEAD_BEEFUL

    // PTEPDE_GEN error cases: misaligned, pe wraparound, addr+incr overflow, unmapped VMID 2.
    resetSdma0 0
    writeDwords sdmaRb (pteGenPkt 0x0E21_0004UL 0x71UL 0x1000UL 0x1000UL 2u)
    db64 0x20 40UL
    let genMisalignFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteGenPkt 0xFFFF_FFFF_FFFF_FFF8UL 0x71UL 0x1000UL 0x1000UL 2u)
    db64 0x20 40UL
    let genPeWrapFault = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteGenPkt 0x0E21_0000UL 0x71UL 0xFFFF_FFFF_FFFF_F000UL 0x2000UL 2u)
    db64 0x20 40UL
    let genAddrWrapFault = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys (pteGenPkt badVa 0x71UL 0x1000UL 0x1000UL 2u)
    db64 0x20 40UL
    let genUnmapFault = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 2. PTEPDE_COPY (8 dwords): partial wait + masked copy across VMID 2 pages + guard untouched.
    let copyDstVa = vaBase + 0x2000UL
    let copyDstPa = v2Phys.[2]
    mem.Write64(copyDstPa + 32UL, 0x1122_3344_5566_7788UL)
    let copyPkt = pteCopyPkt genVa copyDstVa 0xFFFF_FFFF_FFFF_F011UL 4u
    resetSdma0 2
    writeDwords sdmaRbV2Phys copyPkt
    db64 0x20 (5UL * 4UL)
    let copyPartialWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && mem.Read64 copyDstPa = 0UL
    db64 0x20 (8UL * 4UL)
    let copyOk =
        copyPartialWaited && not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 32UL &&
        mem.Read64 copyDstPa = 0x0000_0001_0000_0011UL &&
        mem.Read64 (copyDstPa + 8UL) = 0x0000_0001_0000_1011UL &&
        mem.Read64 (copyDstPa + 16UL) = 0x0000_0001_0000_2011UL &&
        mem.Read64 (copyDstPa + 24UL) = 0x0000_0001_0000_3011UL &&
        mem.Read64 (copyDstPa + 32UL) = 0x1122_3344_5566_7788UL

    // PTEPDE_COPY error cases: misaligned src, misaligned dst, wraparound, unmapped VMID 2.
    resetSdma0 0
    writeDwords sdmaRb (pteCopyPkt 0x0E21_0004UL 0x0E21_1000UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let copyMisalignSrc = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteCopyPkt 0x0E21_0000UL 0x0E21_1004UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let copyMisalignDst = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteCopyPkt 0xFFFF_FFFF_FFFF_FFF8UL 0x0E21_1000UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let copyWrapFault = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys (pteCopyPkt genVa badVa UInt64.MaxValue 2u)
    db64 0x20 32UL
    let copyUnmapFault = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 3. TIMESTAMP (op=13, 3 dwords): partial wait, SET noop, GET & GET_GLOBAL monotonic, bad subop, unmapped fault.
    let tsDstVa = vaBase + 0x1100UL
    let tsDstPa = genPa + 0x100UL
    let tsBatch =
        [| 13u; 0u; 0u                                                                   // SET (noop)
           13u ||| (1u <<< 8); uint32 (tsDstVa ||| 3UL); uint32 (tsDstVa >>> 32)         // GET (aligns down by 8)
           13u ||| (2u <<< 8); uint32 (tsDstVa + 8UL); uint32 ((tsDstVa + 8UL) >>> 32) |] // GET_GLOBAL
    resetSdma0 2
    writeDwords sdmaRbV2Phys tsBatch
    db64 0x20 (2UL * 4UL)
    let tsPartialWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL
    db64 0x20 (uint64 (tsBatch.Length * 4))
    let ts1 = mem.Read64 tsDstPa
    let ts2 = mem.Read64 (tsDstPa + 8UL)
    let tsOk = tsPartialWaited && not (dev.SdmaFaulted 0) && ts1 > 0UL && ts2 > ts1

    resetSdma0 0
    writeDwords sdmaRb [| 13u ||| (3u <<< 8); 0x0E21_0000u; 0u |]
    db64 0x20 12UL
    let tsBadSubFault = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys [| 13u ||| (1u <<< 8); uint32 badVa; uint32 (badVa >>> 32) |]
    db64 0x20 12UL
    let tsUnmapFault = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 4. SRBM_WRITE (op=14, 3 dwords): partial wait, full write, byte-en mask (0x5, 0xA, 0x0), bad subop.
    let srbmRegDw = uint32 (Navi22Regs.PACKET3_SET_SH_REG_START + 0x10)
    let srbmBatch =
        [| 14u ||| (0xFu <<< 28); srbmRegDw; 0x11223344u   // full write
           14u ||| (0x5u <<< 28); srbmRegDw; 0xAABBCCDDu   // bytes 0 and 2 -> 0x11BB33DD
           14u ||| (0xAu <<< 28); srbmRegDw; 0x55667788u   // bytes 1 and 3 -> 0x55BB77DD
           14u ||| (0x0u <<< 28); srbmRegDw; 0xDEADBEEFu |] // no bytes -> stays 0x55BB77DD
    resetSdma0 0
    writeDwords sdmaRb srbmBatch
    db64 0x20 (2UL * 4UL)
    let srbmPartialWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && dev.ReadShReg (int srbmRegDw) = 0u
    db64 0x20 (uint64 (srbmBatch.Length * 4))
    let srbmOk = srbmPartialWaited && not (dev.SdmaFaulted 0) && dev.ReadShReg (int srbmRegDw) = 0x55BB77DDu

    resetSdma0 0
    writeDwords sdmaRb [| 14u ||| (1u <<< 8) ||| (0xFu <<< 28); srbmRegDw; 0x12345678u |]
    db64 0x20 12UL
    let srbmBadSubFault = dev.SdmaFaulted 0

    check "Navi SDMA v5.2: PTEPDE_GEN/COPY, TIMESTAMP & SRBM_WRITE (partial/bounds/byte-en/faults)"
        (genOk && genMisalignFault && genPeWrapFault && genAddrWrapFault && genUnmapFault &&
         copyOk && copyMisalignSrc && copyMisalignDst && copyWrapFault && copyUnmapFault &&
         tsOk && tsBadSubFault && tsUnmapFault && srbmOk && srbmBadSubFault)
        $"gen={genOk}/{genMisalignFault}/{genPeWrapFault}/{genAddrWrapFault}/{genUnmapFault} copy={copyOk}/{copyMisalignSrc}/{copyMisalignDst}/{copyWrapFault}/{copyUnmapFault} ts={tsOk}/{tsBadSubFault}/{tsUnmapFault} srbm={srbmOk}/{srbmBadSubFault}"

let testNavi22Gfx10CpWave7 () =
    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let pm4Pred op cnt = pm4 op cnt ||| 1u
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let cpRb = 0x0E40_0000UL
    let dataBase = 0x0E41_0000UL
    let ibBase = 0x0E42_0000UL
    let ihRing = 0x0E43_0000UL
    let vaBase = 0x0090_0000_0000UL
    let badVa = vaBase + 0x8000UL
    let v2Phys = [| 0x5400_0000UL; 0x5405_0000UL |]
    map4Level 2 0x0E50_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys

    // Enable OSSSYS v5.0 IH ring 0 (RB_ENABLE | ENABLE_INTR) + CP EOP interrupt.
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) ((9u <<< 1) ||| (1u <<< 17) ||| 1u)
    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)

    let resetCpRing vmid =
        let rb = if vmid = 0 then cpRb else vaBase
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 10u // 2048 dwords
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x44u <<< 2))
        set (gcOff Navi22Regs.CP_RB_VMID) (uint32 vmid)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u

    let writeDataPkt pred (dst: uint64) (v: uint32) =
        let h = if pred then pm4Pred Navi22Regs.PACKET3_WRITE_DATA 3 else pm4 Navi22Regs.PACKET3_WRITE_DATA 3
        [| h; 2u <<< 8; uint32 dst; uint32 (dst >>> 32); v |]
    let setPredPkt (kind: uint32) (predBool: bool) (addr: uint64) =
        let ctl = (kind <<< 16) ||| (if predBool then 0x100u else 0u)
        [| pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; ctl; uint32 addr; uint32 (addr >>> 32) |]
    let ctxCtlPkt (dw1: uint32) =
        [| pm4 Navi22Regs.PACKET3_CONTEXT_CONTROL 1; dw1; 0u |]
    let eopPkt (dataSel: uint32) (intSel: uint32) (addr: uint64) (dLo: uint32) (dHi: uint32) =
        let hi = (uint32 (addr >>> 32) &&& 0xFFFFu) ||| (intSel <<< 24) ||| (dataSel <<< 29)
        [| pm4 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 addr; hi; dLo; dHi |]
    let condIbPkt (mode: uint32) (func: uint32) (condAddr: uint64) (mask: uint64) (refVal: uint64) (tAddr: uint64) (tLen: uint32) (tChain: bool) (eAddr: uint64) (eLen: uint32) (eChain: bool) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 12
           mode ||| (func <<< 8)
           uint32 condAddr; uint32 (condAddr >>> 32)
           uint32 mask; uint32 (mask >>> 32)
           uint32 refVal; uint32 (refVal >>> 32)
           uint32 tAddr; uint32 (tAddr >>> 32); tLen ||| (if tChain then 1u <<< 20 else 0u)
           uint32 eAddr; uint32 (eAddr >>> 32); eLen ||| (if eChain then 1u <<< 20 else 0u) |]

    // 1. SET_PREDICATION (Boolean64 vs Boolean32 with upper-dword-only value, split packet, disable, CONTEXT_CONTROL).
    let predValAddr = dataBase
    let predOut = dataBase + 0x20UL
    mem.Write64(predValAddr, 0x0000_0001_0000_0000UL) // low dword = 0, high dword = 1
    let pBatch1 =
        Array.concat [|
            setPredPkt 3u true predValAddr            // Bool64, draw if nonzero -> TRUE
            writeDataPkt true predOut 0x1111u         // executes
            setPredPkt 4u true predValAddr            // Bool32, draw if nonzero -> FALSE (low dword is 0)
            writeDataPkt true (predOut + 4UL) 0x2222u // skipped
            setPredPkt 4u false predValAddr           // Bool32, draw if zero -> TRUE
            writeDataPkt true (predOut + 8UL) 0x3333u // executes
            setPredPkt 3u false predValAddr           // Bool64, draw if zero -> FALSE
            writeDataPkt true (predOut + 12UL) 0x4444u // skipped
            ctxCtlPkt 0x80000000u                     // no per-context bit -> stays FALSE
            writeDataPkt true (predOut + 16UL) 0x5555u // skipped
            ctxCtlPkt 0x80000002u                     // LOAD_ENABLE | LOAD_PER_CONTEXT_STATE -> resets TRUE
            writeDataPkt true (predOut + 20UL) 0x6666u // executes
            setPredPkt 3u true predValAddr            // TRUE
            setPredPkt 4u true predValAddr            // FALSE
            writeDataPkt true (predOut + 24UL) 0xBAD0u // split across doorbells -> must wait then skip
        |]
    resetCpRing 0
    writeDwords cpRb pBatch1
    db64 0x44 (uint64 (pBatch1.Length - 2))
    let splitPredWaited =
        not dev.CpFaulted && dev.CpRptr = uint64 (pBatch1.Length - 5) && not dev.CpGfxPredicate &&
        mem.Read32 (dataBase + 0x20UL) = 0x1111u &&
        mem.Read32 (dataBase + 0x24UL) = 0u &&
        mem.Read32 (dataBase + 0x28UL) = 0x3333u &&
        mem.Read32 (dataBase + 0x2CUL) = 0u &&
        mem.Read32 (dataBase + 0x30UL) = 0u &&
        mem.Read32 (dataBase + 0x34UL) = 0x6666u
    // Flip memory AFTER SET_PREDICATION already latched false, then deliver tail of predicated WRITE_DATA.
    mem.Write64(predValAddr, 1UL)
    db64 0x44 (uint64 pBatch1.Length)
    let splitPredSkipped = not dev.CpFaulted && dev.CpRptr = uint64 pBatch1.Length && mem.Read32 (dataBase + 0x38UL) = 0u

    // Disable predication (kind = 0).
    let disableBatch =
        Array.concat [| setPredPkt 0u false 0UL; writeDataPkt true (predOut + 28UL) 0x7777u |]
    resetCpRing 0
    writeDwords cpRb disableBatch
    db64 0x44 (uint64 disableBatch.Length)
    let predDisableOk = not dev.CpFaulted && dev.CpGfxPredicate && mem.Read32 (dataBase + 0x3CUL) = 0x7777u

    // SET_PREDICATION & CONTEXT_CONTROL error cases.
    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; 5u <<< 16; 0u; 0u |]
    db64 0x44 4UL
    let predBadKindFault = dev.CpFaulted

    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; (1u <<< 31) ||| (3u <<< 16); 0u; 0u |]
    db64 0x44 4UL
    let predHighBitFault = dev.CpFaulted

    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_CONTEXT_CONTROL 0; 0x80000002u |]
    db64 0x44 2UL
    let ctxCtlLenFault = dev.CpFaulted

    resetCpRing 2
    writeDwords v2Phys.[0] (setPredPkt 4u true badVa)
    db64 0x44 4UL
    let predUnmapFault = dev.CpFaulted && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 2. EVENT_WRITE_EOP (dataSel 0/1/2/3, intSel 0/1, short packet, unmapped fault).
    let eopBase = dataBase + 0x100UL
    let eopsBefore = dev.CpEops
    let ihBefore = dev.IhPosted
    let eopBatch =
        Array.concat [|
            eopPkt 1u 1u eopBase 0xE0F1_0001u 0u                 // 32-bit + EOP IV
            eopPkt 2u 0u (eopBase + 8UL) 0xAAAA_BBBBu 0xCCCC_DDDDu // 64-bit, no IV
            eopPkt 3u 0u (eopBase + 16UL) 0u 0u                  // timestamp 1
            eopPkt 3u 0u (eopBase + 24UL) 0u 0u                  // timestamp 2 (> 1)
            eopPkt 0u 1u (eopBase + 32UL) 0xCAFEu 0u             // no write + EOP IV
        |]
    resetCpRing 0
    writeDwords cpRb eopBatch
    db64 0x44 (uint64 eopBatch.Length)
    let eopTs1 = mem.Read64 (dataBase + 0x110UL)
    let eopTs2 = mem.Read64 (dataBase + 0x118UL)
    let iv1Dw0, _, _, iv1D0, _, _ = readIv ihRing (int ihBefore)
    let iv2Dw0, _, _, iv2D0, _, _ = readIv ihRing (int ihBefore + 1)
    let eopOk =
        not dev.CpFaulted &&
        mem.Read32 (dataBase + 0x100UL) = 0xE0F1_0001u &&
        mem.Read64 (dataBase + 0x108UL) = 0xCCCC_DDDD_AAAA_BBBBUL &&
        eopTs1 > 0UL && eopTs2 > eopTs1 &&
        mem.Read32 (dataBase + 0x120UL) = 0u &&
        dev.CpEops = eopsBefore + 2L &&
        dev.IhPosted = ihBefore + 2L &&
        int (iv1Dw0 &&& 0xFFu) = Navi22Regs.IH_CLIENTID_GRBM_CP && int ((iv1Dw0 >>> 8) &&& 0xFFu) = Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT && iv1D0 = 0xE0F1_0001u &&
        int (iv2Dw0 &&& 0xFFu) = Navi22Regs.IH_CLIENTID_GRBM_CP && int ((iv2Dw0 >>> 8) &&& 0xFFu) = Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT && iv2D0 = 0xCAFEu

    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_EVENT_WRITE_EOP 3; 0x28u; uint32 eopBase; 0u; 0u |]
    db64 0x44 5UL
    let eopShortFault = dev.CpFaulted

    resetCpRing 2
    writeDwords v2Phys.[0] (eopPkt 1u 0u badVa 0x1234u 0u)
    db64 0x44 6UL
    let eopUnmapFault = dev.CpFaulted && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 3. Chained INDIRECT_BUFFER & COND_INDIRECT_BUFFER (frame replacement, dropped tail, pause/resume).
    let chainFlag = dataBase + 0x200UL
    let chainWait = dataBase + 0x208UL
    let chainGood = dataBase + 0x210UL
    let chainBad = dataBase + 0x214UL
    let chainAfter = dataBase + 0x218UL
    mem.Write64(chainFlag, 0xAA00_0002_BB00_0002UL)
    mem.Write32(chainWait, 7u)

    let leafIb = ibBase + 0x100UL
    let callIb = ibBase + 0x200UL
    let leafDws =
        Array.concat [|
            [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM64 7; 0x13u
               uint32 chainWait; uint32 (chainWait >>> 32); 0x8u; 0u; 0xFFu; 0u; 16u |]
            writeDataPkt false chainGood 0xCA11_600Du
        |]
    let callDws =
        Array.concat [|
            [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
               uint32 leafIb; uint32 (leafIb >>> 32); uint32 leafDws.Length ||| (1u <<< 20) |]
            writeDataPkt false chainBad 0xBAD0_DEADu // must be dropped by chain=true
        |]
    writeDwords leafIb leafDws
    writeDwords callIb callDws

    let chainBatch1 =
        Array.concat [|
            condIbPkt 1u 3u chainFlag 0xFF_0000_00FFUL 0x02_0000_0002UL callIb (uint32 callDws.Length) false 0UL 0u false
            writeDataPkt false chainAfter 0xAF7E_0001u
        |]
    resetCpRing 0
    writeDwords cpRb chainBatch1
    db64 0x44 (uint64 chainBatch1.Length)
    let chainPaused = dev.CpBlocked && not dev.CpFaulted && mem.Read32 chainGood = 0u && mem.Read32 chainAfter = 0u
    mem.Write32(chainWait, 8u)
    dev.PollCp()
    let chainReplaceOk =
        chainPaused && not dev.CpBlocked && not dev.CpFaulted &&
        mem.Read32 chainGood = 0xCA11_600Du &&
        mem.Read32 chainBad = 0u &&
        mem.Read32 chainAfter = 0xAF7E_0001u

    // Case 2: 14-dword COND_INDIRECT_BUFFER with chain=true on ELSE inside an outer IB drops outer tail.
    let outerIb = ibBase + 0x300UL
    let branchIb = ibBase + 0x400UL
    let outerBad = dataBase + 0x220UL
    let branchOut = dataBase + 0x224UL
    let outerRet = dataBase + 0x228UL
    let branchDws = writeDataPkt false branchOut 0xB8A4_C401u
    writeDwords branchIb branchDws
    let outerChainDws =
        Array.concat [|
            condIbPkt 2u 3u chainFlag 0xFFUL 0x99UL 0UL 0u false branchIb (uint32 branchDws.Length) true // ELSE chained
            writeDataPkt false outerBad 0xBAD1_BAD1u // must be dropped
        |]
    writeDwords outerIb outerChainDws
    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 outerIb; uint32 (outerIb >>> 32); uint32 outerChainDws.Length |]
    db64 0x44 4UL
    let condElseChainOk = not dev.CpFaulted && mem.Read32 branchOut = 0xB8A4_C401u && mem.Read32 outerBad = 0u

    // Non-chained COND_INDIRECT_BUFFER inside outer IB returns to outer tail.
    let outerCallIb = ibBase + 0x500UL
    let outerCallDws =
        Array.concat [|
            condIbPkt 1u 3u chainFlag 0xFFUL 0x02UL branchIb (uint32 branchDws.Length) false 0UL 0u false
            writeDataPkt false outerRet 0x7E70_0002u
        |]
    writeDwords outerCallIb outerCallDws
    mem.Write32(branchOut, 0u)
    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 outerCallIb; uint32 (outerCallIb >>> 32); uint32 outerCallDws.Length |]
    db64 0x44 4UL
    let condCallReturnOk = not dev.CpFaulted && mem.Read32 branchOut = 0xB8A4_C401u && mem.Read32 outerRet = 0x7E70_0002u

    // Case 3: PAL-style While/EndWhile chained loop (69 iterations > ibDepth 4) without hitting depth limit.
    let loopCntAddr = dataBase + 0x300UL
    let loopExitAddr = dataBase + 0x308UL
    let loopCondIb = ibBase + 0x600UL
    let loopBodyIb = ibBase + 0x700UL
    let loopExitIb = ibBase + 0x800UL
    mem.Write64(loopCntAddr, 69UL)
    mem.Write64(loopExitAddr, 0UL)
    let loopExitDws = writeDataPkt false loopExitAddr 0xE217_0069u
    let loopBodyDws =
        Array.concat [|
            // Atomic 64-bit DEC (op = 0x39, command = 0, src = 100)
            [| pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x39u
               uint32 loopCntAddr; uint32 (loopCntAddr >>> 32); 100u; 0u; 0u; 0u; 0u |]
            // Chain back to loopCondIb (frame replacement keeps ibDepth = 1)
            [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
               uint32 loopCondIb; uint32 (loopCondIb >>> 32); 14u ||| (1u <<< 20) |]
        |]
    // While (*loopCnt != 0) -> loopBody (chained), else -> loopExit (chained). func 6 = NEQ.
    let loopCondDws =
        condIbPkt 2u 6u loopCntAddr UInt64.MaxValue 0UL
            loopBodyIb (uint32 loopBodyDws.Length) true
            loopExitIb (uint32 loopExitDws.Length) true
    writeDwords loopExitIb loopExitDws
    writeDwords loopBodyIb loopBodyDws
    writeDwords loopCondIb loopCondDws
    resetCpRing 0
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 loopCondIb; uint32 (loopCondIb >>> 32); uint32 loopCondDws.Length |]
    db64 0x44 4UL
    let loopOk =
        not dev.CpFaulted && not dev.CpBlocked &&
        mem.Read64 loopCntAddr = 0UL &&
        mem.Read32 loopExitAddr = 0xE217_0069u

    // Case 4: MEC compute queue rejects SET_PREDICATION and executes EVENT_WRITE_EOP.
    let mecRb = 0x0E44_0000UL
    let mecEop = dataBase + 0x400UL
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0u
    set (gcOff Navi22Regs.CP_ME1_PIPE0_INT_CNTL) (1u <<< 26)
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28) // unhalt MEC1
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (mecRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (mecRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x62u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let mecEopPkt = eopPkt 2u 1u mecEop 0x1234_5678u 0x9ABC_DEF0u
    writeDwords mecRb mecEopPkt
    db64 0x62 (uint64 mecEopPkt.Length)
    let mecEopOk =
        not (dev.HqdFaulted(1, 0, 0)) &&
        mem.Read64 mecEop = 0x9ABC_DEF0_1234_5678UL &&
        dev.HqdEops(1, 0, 0) = 1L
    writeDwords (mecRb + uint64 (mecEopPkt.Length * 4)) (setPredPkt 0u false 0UL)
    db64 0x62 (uint64 (mecEopPkt.Length + 4))
    let mecPredFault = dev.HqdFaulted(1, 0, 0)

    // Case 5: Reset restores CpGfxPredicate = true; cold default 3-arg Navi22 stays cold.
    mem.Write64(predValAddr, 0UL)
    resetCpRing 0
    writeDwords cpRb (setPredPkt 4u true predValAddr)
    db64 0x44 4UL
    let predWasFalse = not dev.CpGfxPredicate
    dev.Reset()
    let resetOk = predWasFalse && dev.CpGfxPredicate && dev.CpExecuted = 0L

    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldBuf = Array.zeroCreate<byte> 4
    cold.BarRead(5, uint64 (Chips.reg Chips.navi22 MP0 0 Navi22Regs.MP0_C2PMSG_81) * 4UL, coldBuf, 4)
    let coldOk = cold.CpGfxPredicate && cold.CpExecuted = 0L && BitConverter.ToUInt32(coldBuf, 0) = 0u

    check "Navi GFX10 CP Wave 7: SET_PREDICATION, CONTEXT_CONTROL, EVENT_WRITE_EOP & chained COND_IB"
        (splitPredWaited && splitPredSkipped && predDisableOk && predBadKindFault && predHighBitFault &&
         ctxCtlLenFault && predUnmapFault && eopOk && eopShortFault && eopUnmapFault &&
         chainReplaceOk && condElseChainOk && condCallReturnOk && loopOk &&
         mecEopOk && mecPredFault && resetOk && coldOk)
        $"pred={splitPredWaited}/{splitPredSkipped}/{predDisableOk}/{predBadKindFault}/{predHighBitFault}/{ctxCtlLenFault}/{predUnmapFault} eop={eopOk}/{eopShortFault}/{eopUnmapFault} chain={chainReplaceOk}/{condElseChainOk}/{condCallReturnOk}/{loopOk} mec={mecEopOk}/{mecPredFault} rst={resetOk} cold={coldOk}"

let testNavi22Sdma52Wave8 () =
    let _, dev, mem, gcOff, gc1Off, _, get, set, _, db64, map4Level, _, writeDwords = makeNavi22TestEnv ()
    let sdmaRb = 0x0E60_0000UL
    let vaBase = 0x0098_0000_0000UL
    let badVa = vaBase + 0x9000UL
    let v2Phys = [| 0x5500_0000UL; 0x5505_0000UL; 0x550A_0000UL; 0x550F_0000UL; 0x5514_0000UL |]
    map4Level 2 0x0E70_0000UL vaBase (vaBase + 0xFFFFFUL) v2Phys
    let sdmaRbV2Phys = v2Phys.[0]

    let resetSdma0 vmid =
        let rbAddr = if vmid = 0 then sdmaRb else vaBase
        set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbAddr >>> 8))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbAddr >>> 40))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x20u <<< 2)
        set (gcOff Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (8u <<< 1) ||| (uint32 vmid <<< 24))
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 0u
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u

    let pteRmwPkt (pe: uint64) (mask: uint64) (value: uint64) (count: uint32) =
        [| 12u ||| (2u <<< 8); uint32 pe; uint32 (pe >>> 32)
           uint32 mask; uint32 (mask >>> 32)
           uint32 value; uint32 (value >>> 32); count - 1u |]
    let pteCopyBackPkt (src: uint64) (dst: uint64) (mask: uint64) (count: uint32) =
        [| 12u ||| (3u <<< 8); uint32 src; uint32 (src >>> 32)
           uint32 dst; uint32 (dst >>> 32)
           uint32 mask; uint32 (mask >>> 32); count - 1u |]

    // 1. PTEPDE_RMW (op=12, sub=2, 8 dwords): incomplete wait + VMID 2 (old & mask) | value + guard.
    let rmwVa = vaBase + 0x1000UL
    let rmwPa = v2Phys.[1]
    mem.Write64(rmwPa + 0UL, 0x0000_0001_0000_1073UL)
    mem.Write64(rmwPa + 8UL, 0x0000_0001_0000_2073UL)
    mem.Write64(rmwPa + 16UL, 0x0000_0001_0000_3073UL)
    mem.Write64(rmwPa + 24UL, 0xDEAD_BEEF_CAFE_BABEUL) // guard
    // Clear bits 1 and 6 (keep ~0x42UL), set bit 5 (0x20UL).
    let rmwPkt = pteRmwPkt rmwVa 0xFFFF_FFFF_FFFF_FFBDUL 0x0000_0000_0000_0020UL 3u
    resetSdma0 2
    writeDwords sdmaRbV2Phys rmwPkt
    db64 0x20 (5UL * 4UL)
    let rmwWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && mem.Read64 rmwPa = 0x0000_0001_0000_1073UL
    db64 0x20 (8UL * 4UL)
    let rmwOk =
        rmwWaited && not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 32UL &&
        mem.Read64 (rmwPa + 0UL) = 0x0000_0001_0000_1031UL &&
        mem.Read64 (rmwPa + 8UL) = 0x0000_0001_0000_2031UL &&
        mem.Read64 (rmwPa + 16UL) = 0x0000_0001_0000_3031UL &&
        mem.Read64 (rmwPa + 24UL) = 0xDEAD_BEEF_CAFE_BABEUL

    // PTEPDE_RMW errors: misaligned, wraparound, unmapped VMID 2.
    resetSdma0 0
    writeDwords sdmaRb (pteRmwPkt 0x0E61_0004UL UInt64.MaxValue 1UL 2u)
    db64 0x20 32UL
    let rmwMisalign = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteRmwPkt 0xFFFF_FFFF_FFFF_FFF8UL UInt64.MaxValue 1UL 2u)
    db64 0x20 32UL
    let rmwWrap = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys (pteRmwPkt badVa UInt64.MaxValue 1UL 2u)
    db64 0x20 32UL
    let rmwUnmap = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    // 2. PTEPDE_COPY_BACKWARDS (op=12, sub=3, 8 dwords): incomplete wait + overlapping dst > src + guard.
    let cbVa = vaBase + 0x2000UL
    let cbPa = v2Phys.[2]
    mem.Write64(cbPa + 0UL, 0x0000_0002_0000_1077UL)
    mem.Write64(cbPa + 8UL, 0x0000_0002_0000_2077UL)
    mem.Write64(cbPa + 16UL, 0x0000_0002_0000_3077UL)
    mem.Write64(cbPa + 24UL, 0x0000_0002_0000_4077UL)
    mem.Write64(cbPa + 32UL, 0x1111_2222_3333_4444UL) // guard
    // Overlap: copy 3 entries from cbVa to cbVa+8 with mask clearing bit 2 (0x04).
    let cbPkt = pteCopyBackPkt cbVa (cbVa + 8UL) 0xFFFF_FFFF_FFFF_FFFBUL 3u
    resetSdma0 2
    writeDwords sdmaRbV2Phys cbPkt
    db64 0x20 (6UL * 4UL)
    let cbWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL && mem.Read64 (cbPa + 24UL) = 0x0000_0002_0000_4077UL
    db64 0x20 (8UL * 4UL)
    let cbOk =
        cbWaited && not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 32UL &&
        mem.Read64 (cbPa + 0UL) = 0x0000_0002_0000_1077UL &&
        mem.Read64 (cbPa + 8UL) = 0x0000_0002_0000_1073UL &&
        mem.Read64 (cbPa + 16UL) = 0x0000_0002_0000_2073UL &&
        mem.Read64 (cbPa + 24UL) = 0x0000_0002_0000_3073UL &&
        mem.Read64 (cbPa + 32UL) = 0x1111_2222_3333_4444UL

    // PTEPDE_COPY_BACKWARDS errors: misaligned src/dst, wraparound src/dst, unmapped dst, invalid subop 4.
    resetSdma0 0
    writeDwords sdmaRb (pteCopyBackPkt 0x0E61_0004UL 0x0E61_1000UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let cbMisalignSrc = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteCopyBackPkt 0x0E61_0000UL 0x0E61_1004UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let cbMisalignDst = dev.SdmaFaulted 0

    resetSdma0 0
    writeDwords sdmaRb (pteCopyBackPkt 0x0E61_0000UL 0xFFFF_FFFF_FFFF_FFF8UL UInt64.MaxValue 2u)
    db64 0x20 32UL
    let cbWrap = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys (pteCopyBackPkt cbVa badVa UInt64.MaxValue 2u)
    db64 0x20 32UL
    let cbUnmap = dev.SdmaFaulted 0 && (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u

    resetSdma0 0
    writeDwords sdmaRb [| 12u ||| (4u <<< 8) |]
    db64 0x20 4UL
    let pteBadSub = dev.SdmaFaulted 0

    // 3. COPY_LINEAR broadcast (op=1, sub=0, bit 27, 9 dwords): incomplete wait, cross-page VMID 2, dst2 swap reject & fault.
    let bcSrcVa = vaBase + 0x1F80UL
    let bcDst1Va = vaBase + 0x3000UL
    let bcDst2Va = vaBase + 0x3800UL
    let bcLen = 0xA0 // crosses page 1 -> page 2
    for i in 0 .. bcLen - 1 do
        let p = if 0xF80 + i < 0x1000 then v2Phys.[1] + uint64 (0xF80 + i) else v2Phys.[2] + uint64 (0xF80 + i - 0x1000)
        mem.WriteBytes(p, [| byte ((i * 11 + 5) &&& 0xFF) |], 0, 1) |> ignore
    mem.WriteBytes(v2Phys.[3] + uint64 bcLen, [| 0xEEuy |], 0, 1) |> ignore
    mem.WriteBytes(v2Phys.[3] + 0x800UL + uint64 bcLen, [| 0xDDuy |], 0, 1) |> ignore
    let bcPkt flags dw2 (s: uint64) (d1: uint64) (d2: uint64) len =
        [| 1u ||| (1u <<< 27) ||| flags; uint32 (len - 1); dw2
           uint32 s; uint32 (s >>> 32); uint32 d1; uint32 (d1 >>> 32); uint32 d2; uint32 (d2 >>> 32) |]
    resetSdma0 2
    writeDwords sdmaRbV2Phys (bcPkt 0u 0u bcSrcVa bcDst1Va bcDst2Va bcLen)
    db64 0x20 (7UL * 4UL) // wait for both broadcast addresses
    let bcWaited = not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 0UL
    db64 0x20 (9UL * 4UL)
    let bcOk =
        let mutable ok = bcWaited && not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 36UL
        let g1 = Array.zeroCreate<byte> 1
        let g2 = Array.zeroCreate<byte> 1
        for i in 0 .. bcLen - 1 do
            let exp = byte ((i * 11 + 5) &&& 0xFF)
            ok <- ok && mem.ReadBytes(v2Phys.[3] + uint64 i, g1, 0, 1) && g1.[0] = exp &&
                        mem.ReadBytes(v2Phys.[3] + 0x800UL + uint64 i, g2, 0, 1) && g2.[0] = exp
        ok <- ok && mem.ReadBytes(v2Phys.[3] + uint64 bcLen, g1, 0, 1) && g1.[0] = 0xEEuy &&
                    mem.ReadBytes(v2Phys.[3] + 0x800UL + uint64 bcLen, g2, 0, 1) && g2.[0] = 0xDDuy
        ok

    resetSdma0 0
    writeDwords sdmaRb (bcPkt 0u (1u <<< 8) 0x0E61_0000UL 0x0E61_1000UL 0x0E61_2000UL 16) // dst2 swap bit
    db64 0x20 36UL
    let bcSwapFault = dev.SdmaFaulted 0

    resetSdma0 2
    writeDwords sdmaRbV2Phys (bcPkt 0u 0u bcSrcVa bcDst1Va badVa 16) // unmapped dst2 write fault
    db64 0x20 36UL
    let bcDst2St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let bcUnmapFault = dev.SdmaFaulted 0 && (bcDst2St &&& (1u <<< 8)) <> 0u && (bcDst2St &&& (1u <<< 18)) <> 0u

    check "Navi SDMA v5.2 Wave 8: PTEPDE RMW/COPY_BACKWARDS, bad subop & COPY_LINEAR broadcast"
        (rmwOk && rmwMisalign && rmwWrap && rmwUnmap &&
         cbOk && cbMisalignSrc && cbMisalignDst && cbWrap && cbUnmap && pteBadSub &&
         bcOk && bcSwapFault && bcUnmapFault)
        $"rmw={rmwOk}/{rmwMisalign}/{rmwWrap}/{rmwUnmap} cb={cbOk}/{cbMisalignSrc}/{cbMisalignDst}/{cbWrap}/{cbUnmap}/{pteBadSub} bc={bcOk}/{bcSwapFault}/{bcUnmapFault}"

let testNavi22Gfx10CpWave8 () =
    // Cold default 3-arg Navi22 keeps config/context regs zero and dispatch count zero.
    let coldHost = TestHost(0)
    let cold = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldBuf = Array.zeroCreate<byte> 4
    cold.BarRead(5, uint64 (Chips.reg Chips.navi22 MP0 0 Navi22Regs.MP0_C2PMSG_81) * 4UL, coldBuf, 4)
    let coldOk =
        cold.ReadConfigReg 0x2010 = 0u && cold.ReadContextReg 0xA010 = 0u &&
        cold.CpDispatches = 0L && BitConverter.ToUInt32(coldBuf, 0) = 0u

    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let get off = dev.BarRead(5, off, buf, 4); BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore; dev.BarWrite(5, off, buf, 4)
    let db64 dw (w: uint64) = BitConverter.TryWriteBytes(Span(buf, 0, 8), w) |> ignore; dev.BarWrite(2, uint64 dw * 4UL, buf, 8)
    let writeDwords addr (dws: uint32[]) =
        let raw = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, raw, 0, raw.Length)
        mem.WriteBytes(addr, raw, 0, raw.Length) |> ignore

    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let pm4Pred op cnt = pm4 op cnt ||| 1u
    let pm0 reg cnt = (uint32 (cnt - 1) <<< 16) ||| (uint32 reg &&& 0xFFFFu)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)

    let cpRb = 0x0E80_0000UL
    let dataBase = 0x0E81_0000UL
    let ihRing = 0x0E82_0000UL
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) ((9u <<< 1) ||| (1u <<< 17) ||| 1u)

    let resetCpRing () =
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 10u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x44u <<< 2))
        set (gcOff Navi22Regs.CP_RB_VMID) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u

    // 1. SET_CONFIG_REG (0x68): unmodeled regs, live GRBM_GFX_CNTL, read-only GRBM_STATUS ignored, OOB/short faults.
    let grbmGfxDw = Chips.reg Chips.navi22 HwIp.GC 0 Navi22Regs.GRBM_GFX_CNTL // 0x2022
    let grbmStatDw = Chips.reg Chips.navi22 HwIp.GC 0 Navi22Regs.GRBM_STATUS  // 0x2004
    let cfgBatch =
        [| pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 2; 0x10u; 0x1234_5678u; 0x9ABC_DEF0u // 0x2010, 0x2011
           pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 1; uint32 (grbmGfxDw - 0x2000); 0x0000_0105u
           pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 1; uint32 (grbmStatDw - 0x2000); 0xDEAD_BEEFu |]
    resetCpRing ()
    writeDwords cpRb cfgBatch
    db64 0x44 (uint64 cfgBatch.Length)
    let cfgOk =
        not dev.CpFaulted &&
        dev.ReadConfigReg 0x2010 = 0x1234_5678u &&
        dev.ReadConfigReg 0x2011 = 0x9ABC_DEF0u &&
        get (uint64 0x2010 * 4UL) = 0x1234_5678u &&
        dev.ReadConfigReg grbmGfxDw = 0x0000_0105u &&
        get (gcOff Navi22Regs.GRBM_GFX_CNTL) = 0x0000_0105u &&
        get (gcOff Navi22Regs.GRBM_STATUS) = 0u &&
        dev.ReadConfigReg 0x1000 = 0u

    resetCpRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 2; 0xBFFu; 1u; 2u |]
    db64 0x44 4UL
    let cfgOobFault = dev.CpFaulted

    resetCpRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 0; 0x10u |]
    db64 0x44 2UL
    let cfgShortFault = dev.CpFaulted

    // 2. SET_CONTEXT_REG (0x69): multi-dword write, BarRead, COPY_DATA interop, OOB/short faults.
    let ctxOut = dataBase
    let ctxBatch =
        [| pm4 Navi22Regs.PACKET3_SET_CONTEXT_REG 2; 0x10u; 0xCAFE_0001u; 0xBABE_0002u // 0xA010, 0xA011
           pm4 Navi22Regs.PACKET3_COPY_DATA 4; (5u <<< 8) ||| (1u <<< 16); 0xA010u; 0u; uint32 ctxOut; uint32 (ctxOut >>> 32) |]
    resetCpRing ()
    writeDwords cpRb ctxBatch
    db64 0x44 (uint64 ctxBatch.Length)
    let ctxOk =
        not dev.CpFaulted &&
        dev.ReadContextReg 0xA010 = 0xCAFE_0001u &&
        dev.ReadContextReg 0xA011 = 0xBABE_0002u &&
        get (uint64 0xA010 * 4UL) = 0xCAFE_0001u &&
        mem.Read64 ctxOut = 0xBABE_0002_CAFE_0001UL

    resetCpRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_CONTEXT_REG 2; 0x3FFu; 1u; 2u |]
    db64 0x44 4UL
    let ctxOobFault = dev.CpFaulted

    resetCpRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_CONTEXT_REG 0; 0x10u |]
    db64 0x44 2UL
    let ctxShortFault = dev.CpFaulted

    // 3. DISPATCH_DIRECT (0x15) / DISPATCH_INDIRECT (0x16): non-faulting stub report parity, predication skip, trailing write.
    let dispFlag = dataBase + 0x10UL
    let dispOut = dataBase + 0x20UL
    mem.Write32(dispFlag, 0u)
    let ihBefore = dev.IhPosted
    let dispBatch =
        [| pm4 Navi22Regs.PACKET3_DISPATCH_DIRECT 3; 1u; 1u; 1u; 0x41u
           pm4 Navi22Regs.PACKET3_DISPATCH_INDIRECT 1; 0x100u; 0x41u
           pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; (4u <<< 16) ||| 0x100u; uint32 dispFlag; uint32 (dispFlag >>> 32)
           pm4Pred Navi22Regs.PACKET3_DISPATCH_DIRECT 2; 2u; 2u; 2u // predicated off -> skipped
           pm4 Navi22Regs.PACKET3_CONTEXT_CONTROL 1; 0x80000002u; 0u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; 2u <<< 8; uint32 dispOut; uint32 (dispOut >>> 32); 0xD159_600Du |]
    resetCpRing ()
    writeDwords cpRb dispBatch
    db64 0x44 (uint64 dispBatch.Length)
    let dispOk =
        not dev.CpFaulted &&
        dev.CpDispatches = 2L &&
        dev.IhPosted = ihBefore &&
        mem.Read32 dispOut = 0xD159_600Du &&
        (logs |> Seq.exists (fun m -> m.Contains("DISPATCH_DIRECT"))) &&
        (logs |> Seq.exists (fun m -> m.Contains("DISPATCH_INDIRECT")))

    // 4. PM4 type-0 register write: partial wait across doorbells, writes config/context/sh, ignores read-only status.
    let t0Out = dataBase + 0x30UL
    let t0Batch =
        [| pm0 0x2020 2; 0x0A0A_0B0Bu; 0x0C0C_0D0Du
           pm0 0x2E20 1; 0x5E5E_6F6Fu
           pm0 0xA020 1; 0x7A7A_8B8Bu
           pm0 grbmStatDw 1; 0xBAD0_BAD0u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; 2u <<< 8; uint32 t0Out; uint32 (t0Out >>> 32); 0x7000_0001u |]
    resetCpRing ()
    writeDwords cpRb t0Batch
    db64 0x44 2UL // incomplete type-0 (needs 3 dwords)
    let t0Waited = not dev.CpFaulted && dev.CpRptr = 0UL && dev.ReadConfigReg 0x2020 = 0u
    db64 0x44 (uint64 t0Batch.Length)
    let t0Ok =
        t0Waited && not dev.CpFaulted &&
        dev.ReadConfigReg 0x2020 = 0x0A0A_0B0Bu &&
        dev.ReadConfigReg 0x2021 = 0x0C0C_0D0Du &&
        dev.ReadShReg 0x2E20 = 0x5E5E_6F6Fu &&
        dev.ReadContextReg 0xA020 = 0x7A7A_8B8Bu &&
        get (gcOff Navi22Regs.GRBM_STATUS) = 0u &&
        mem.Read32 t0Out = 0x7000_0001u

    // 5. MEC compute queue also accepts DISPATCH_DIRECT without faulting.
    let mecRb = 0x0E84_0000UL
    let mecOut = dataBase + 0x40UL
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0u
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28)
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (mecRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (mecRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x64u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let mecBatch =
        [| pm4 Navi22Regs.PACKET3_DISPATCH_DIRECT 3; 4u; 1u; 1u; 0x41u
           pm4 Navi22Regs.PACKET3_WRITE_DATA 3; 2u <<< 8; uint32 mecOut; uint32 (mecOut >>> 32); 0xC001_D159u |]
    writeDwords mecRb mecBatch
    db64 0x64 (uint64 mecBatch.Length)
    let mecDispOk = not (dev.HqdFaulted(1, 0, 0)) && dev.CpDispatches = 3L && mem.Read32 mecOut = 0xC001_D159u

    // 6. Reset clears configRegs, contextRegs, and CpDispatches.
    dev.Reset()
    let rstOk =
        dev.ReadConfigReg 0x2010 = 0u && dev.ReadConfigReg 0x2020 = 0u &&
        dev.ReadContextReg 0xA010 = 0u && dev.ReadContextReg 0xA020 = 0u &&
        dev.CpDispatches = 0L

    check "Navi GFX10 CP Wave 8: SET_CONFIG/CONTEXT_REG, DISPATCH_* stub, type-0 writes & reset"
        (coldOk && cfgOk && cfgOobFault && cfgShortFault &&
         ctxOk && ctxOobFault && ctxShortFault &&
         dispOk && t0Ok && mecDispOk && rstOk)
        $"cold={coldOk} cfg={cfgOk}/{cfgOobFault}/{cfgShortFault} ctx={ctxOk}/{ctxOobFault}/{ctxShortFault} disp={dispOk} t0={t0Ok} mec={mecDispOk} rst={rstOk}"

let private testNavi22Gfx10CpWave9 () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let get off = dev.BarRead(5, off, buf, 4); BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore; dev.BarWrite(5, off, buf, 4)
    let db64 dw (w: uint64) = BitConverter.TryWriteBytes(Span(buf, 0, 8), w) |> ignore; dev.BarWrite(2, uint64 dw * 4UL, buf, 8)
    let writeDwords addr (dws: uint32[]) =
        let raw = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, raw, 0, raw.Length)
        mem.WriteBytes(addr, raw, 0, raw.Length) |> ignore
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let condWrite ctl pollAddr refv mask writeAddr writeData =
        [| pm4 Navi22Regs.PACKET3_COND_WRITE 7; ctl
           uint32 pollAddr; uint32 (pollAddr >>> 32); refv; mask
           uint32 writeAddr; uint32 (writeAddr >>> 32); writeData |]
    let condWriteReg ctl pollReg refv mask writeReg writeData =
        [| pm4 Navi22Regs.PACKET3_COND_WRITE 7; ctl
           uint32 pollReg; 0u; refv; mask
           uint32 writeReg; 0u; writeData |]

    // Setup VMID 0 flat and VMID 2 single-page mapping for fault tests.
    let v2PtBase = 0x2200_0000UL
    let v2Va = 0x5000_0000UL
    let v2Pa = 0x2210_0000UL
    let v2BadVa = 0x5000_2000UL
    mem.Write64(v2PtBase, v2Pa ||| 1UL ||| 0x40UL)
    let addr2 = 2 * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
    let cntl2 = 2 * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + addr2)) (uint32 (v2Va >>> 12))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + addr2)) (uint32 (v2Va >>> 44))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + addr2)) (uint32 ((v2Va + 0x10000UL) >>> 12))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + addr2)) (uint32 ((v2Va + 0x10000UL) >>> 44))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + addr2)) (uint32 v2PtBase ||| 1u)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + addr2)) (uint32 (v2PtBase >>> 32))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cntl2)) 1u // 1-level, enable

    // Setup CP ring 0.
    let cpRb = 0x2000_0000UL
    let dataBase = 0x2100_0000UL
    let setupRing () =
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // 512 dwords
        set (gcOff Navi22Regs.CP_RB0_RPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x40u <<< 2))
        set (gcOff Navi22Regs.CP_RB_VMID) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    setupRing ()

    // 1. SET_UCONFIG_REG upper-bound validation (PACKET3_SET_UCONFIG_REG_END = 0xC400).
    let ucfgLast = uint32 (Navi22Regs.PACKET3_SET_UCONFIG_REG_END - 1 - Navi22Regs.PACKET3_SET_UCONFIG_REG_START)
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 1; ucfgLast; 0xCAFE_C3FFu |]
    db64 0x40 3UL
    let ucfgEdgeOk = not dev.CpFaulted && dev.ReadUconfigReg 0xC3FF = 0xCAFE_C3FFu

    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 1; ucfgLast + 1u; 0xBAD0_C400u |]
    db64 0x40 3UL
    let ucfgOobStartFault = dev.CpFaulted && dev.ReadUconfigReg 0xC400 = 0u

    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 2; ucfgLast; 0x1111_1111u; 0x2222_2222u |]
    db64 0x40 4UL
    let ucfgOobCrossFault = dev.CpFaulted && dev.ReadUconfigReg 0xC3FF = 0xCAFE_C3FFu && dev.ReadUconfigReg 0xC400 = 0u

    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 0; 0x10u |]
    db64 0x40 2UL
    let ucfgShortFault = dev.CpFaulted

    // 2. COND_WRITE (0x45): mem->mem, reg->reg, cross-space, mask, invalid len/func, VM faults, predication.
    let cwPoll = dataBase + 0x00UL
    let cwDst1 = dataBase + 0x10UL
    let cwDst2 = dataBase + 0x14UL
    let cwDst3 = dataBase + 0x18UL
    let cwRegPoll = 0xC110
    let cwRegDst = 0xC114
    mem.Write32(cwPoll, 0xABCD_0005u)
    mem.Write32(cwDst1, 0x1111_1111u)
    mem.Write32(cwDst2, 0x2222_2222u)
    mem.Write32(cwDst3, 0x3333_3333u)

    let cwBatch =
        Array.concat
            [| // Seed uconfig registers via PM4 SET_UCONFIG_REG (BAR5 writes don't populate uconfigRegs).
               [| pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 1; uint32 (cwRegPoll - Navi22Regs.PACKET3_SET_UCONFIG_REG_START); 0x55AA_0009u
                  pm4 Navi22Regs.PACKET3_SET_UCONFIG_REG 1; uint32 (cwRegDst - Navi22Regs.PACKET3_SET_UCONFIG_REG_START); 0x4444_4444u |]
               // mem->mem EQ with mask 0xFF (matches 0x05) -> writes 0xA1
               condWrite (3u ||| (1u <<< 4) ||| (1u <<< 8)) cwPoll 0x9999_0005u 0xFFu cwDst1 0x0000_00A1u
               // mem->mem EQ with mask 0xFF (0x05 <> 0x06) -> skips without stalling
               condWrite (3u ||| (1u <<< 4) ||| (1u <<< 8)) cwPoll 0x0000_0006u 0xFFu cwDst2 0xBAD0_00A2u
               // reg->reg NE (0x09 <> 0x00) -> writes cwRegDst = 0x0000_00B1
               condWriteReg 4u cwRegPoll 0u 0xFFFFu cwRegDst 0x0000_00B1u
               // reg->mem LT (0x09 < 0x10) -> writes cwDst3 = 0x0000_00C1
               [| pm4 Navi22Regs.PACKET3_COND_WRITE 7; (1u ||| (1u <<< 8))
                  uint32 cwRegPoll; 0u; 0x10u; 0xFFFFu
                  uint32 cwDst3; uint32 (cwDst3 >>> 32); 0x0000_00C1u |]
               // mem->reg GT (0x05 > 0x09 false) -> leaves cwRegDst untouched
               [| pm4 Navi22Regs.PACKET3_COND_WRITE 7; (6u ||| (1u <<< 4))
                  uint32 cwPoll; uint32 (cwPoll >>> 32); 0x09u; 0xFFu
                  uint32 cwRegDst; 0u; 0xBAD0_00D1u |] |]
    setupRing ()
    writeDwords cpRb cwBatch
    db64 0x40 (uint64 cwBatch.Length)
    let cwOk =
        not dev.CpFaulted && not dev.CpBlocked &&
        mem.Read32 cwDst1 = 0xA1u &&
        mem.Read32 cwDst2 = 0x2222_2222u &&
        get (uint64 cwRegDst * 4UL) = 0xB1u &&
        mem.Read32 cwDst3 = 0xC1u

    // Predicated-off COND_WRITE must skip cleanly without writing.
    let predFlag = dataBase + 0x20UL
    let predOut = dataBase + 0x28UL
    mem.Write64(predFlag, 0UL)
    mem.Write32(predOut, 0x7777_7777u)
    let cwPredBatch =
        Array.concat
            [| [| pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; (3u <<< 16) ||| 0x100u; uint32 predFlag; uint32 (predFlag >>> 32) |]
               [| pm4 Navi22Regs.PACKET3_COND_WRITE 7 ||| 1u; (0u ||| (1u <<< 8))
                  0u; 0u; 0u; 0u
                  uint32 predOut; uint32 (predOut >>> 32); 0xBAD0_F00Du |]
               [| pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; 0u; 0u; 0u |] |]
    setupRing ()
    writeDwords cpRb cwPredBatch
    db64 0x40 (uint64 cwPredBatch.Length)
    let cwPredOk = not dev.CpFaulted && mem.Read32 predOut = 0x7777_7777u

    // COND_WRITE invalid length and invalid func must fault.
    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_COND_WRITE 6; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    db64 0x40 8UL
    let cwLenFault = dev.CpFaulted

    setupRing ()
    writeDwords cpRb (condWrite 7u cwPoll 0u 0xFFFFFFFFu cwDst1 0x1u)
    db64 0x40 9UL
    let cwFuncFault = dev.CpFaulted

    // COND_WRITE VMID 2 poll fault and write fault via IB.
    let v2IbPollFault = v2Va + 0x100UL
    let v2IbWriteFault = v2Va + 0x200UL
    writeDwords (v2Pa + 0x100UL) (condWrite (0u ||| (1u <<< 4) ||| (1u <<< 8)) v2BadVa 0u 0xFFFFFFFFu v2Va 0x1u)
    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 v2IbPollFault; uint32 (v2IbPollFault >>> 32); 9u ||| (2u <<< 24) |]
    db64 0x40 4UL
    let cwVmPollFault = dev.CpFaulted

    writeDwords (v2Pa + 0x200UL) (condWrite (0u ||| (1u <<< 8)) 0UL 0u 0u v2BadVa 0x1u)
    setupRing ()
    writeDwords cpRb [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 v2IbWriteFault; uint32 (v2IbWriteFault >>> 32); 9u ||| (2u <<< 24) |]
    db64 0x40 4UL
    let cwVmWriteFault = dev.CpFaulted

    // 3. PFP_SYNC_ME (0x42) and cache-sync no-op parity with Gfx9.fs.
    let noopOps =
        [| 0x11u; 0x12u; 0x42u; 0x43u; 0x46u; 0x4Au; 0x58u; 0x8Bu; 0x90u
           0xD7u; 0x98u; 0xA0u; 0x80u; 0x81u; 0x83u; 0x84u; 0x85u; 0x86u; 0x88u |]
    let syncOut = dataBase + 0x40UL
    let syncBatch =
        Array.concat
            [| noopOps |> Array.collect (fun op -> [| pm4 op 0; 0u |])
               [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; 2u <<< 8; uint32 syncOut; uint32 (syncOut >>> 32); 0x51C0_4258u |] |]
    setupRing ()
    writeDwords cpRb syncBatch
    db64 0x40 (uint64 syncBatch.Length)
    let syncOk = not dev.CpFaulted && mem.Read32 syncOut = 0x51C0_4258u

    // 4. COND_WRITE on MEC compute queue (1.0.0).
    let mecRb = 0x2010_0000UL
    let mecOut = dataBase + 0x60UL
    mem.Write32(mecOut, 0x0u)
    set (gc1Off Navi22Regs.CP_MEC_ME1_UCODE_DATA) 0x1u
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (0u <<< 0) ||| (0u <<< 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (mecRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (mecRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x68u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let mecBatch = condWrite (3u ||| (1u <<< 4) ||| (1u <<< 8)) cwPoll 0x05u 0xFFu mecOut 0xC0DE_0045u
    writeDwords mecRb mecBatch
    db64 0x68 (uint64 mecBatch.Length)
    let mecCwOk = not (dev.HqdFaulted(1, 0, 0)) && mem.Read32 mecOut = 0xC0DE_0045u

    let loggedUnsupported =
        logs |> Seq.exists (fun m ->
            m.Contains("PM4 opcode 0x42") || m.Contains("PM4 opcode 0x43") ||
            m.Contains("PM4 opcode 0x46") || m.Contains("PM4 opcode 0x58"))
    check "Navi GFX10 CP Wave 9: SET_UCONFIG_REG bounds, COND_WRITE, PFP_SYNC_ME & cache-sync no-ops"
        (ucfgEdgeOk && ucfgOobStartFault && ucfgOobCrossFault && ucfgShortFault &&
         cwOk && cwPredOk && cwLenFault && cwFuncFault && cwVmPollFault && cwVmWriteFault &&
         syncOk && mecCwOk && not loggedUnsupported)
        $"ucfg={ucfgEdgeOk}/{ucfgOobStartFault}/{ucfgOobCrossFault}/{ucfgShortFault} cw={cwOk}(f={dev.CpFaulted},d1=0x{mem.Read32 cwDst1:x},d2=0x{mem.Read32 cwDst2:x},r=0x{get (uint64 cwRegDst * 4UL):x},d3=0x{mem.Read32 cwDst3:x})/{cwPredOk}(p=0x{mem.Read32 predOut:x})/{cwLenFault}/{cwFuncFault}/{cwVmPollFault}/{cwVmWriteFault} sync={syncOk} mec={mecCwOk}(f={dev.HqdFaulted(1,0,0)},m=0x{mem.Read32 mecOut:x}) log={loggedUnsupported}"

let private testNavi22Sdma52Wave9 () =
    let host = TestHost(0)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let get off = dev.BarRead(5, off, buf, 4); BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore; dev.BarWrite(5, off, buf, 4)
    let db64 dw (w: uint64) = BitConverter.TryWriteBytes(Span(buf, 0, 8), w) |> ignore; dev.BarWrite(2, uint64 dw * 4UL, buf, 8)
    let writeDwords addr (dws: uint32[]) =
        let raw = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, raw, 0, raw.Length)
        mem.WriteBytes(addr, raw, 0, raw.Length) |> ignore

    // Setup IH ring 0 (32-byte IV entries).
    let ihBase = 0x3000_0000UL
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihBase >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihBase >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) ((1u <<< 0) ||| (9u <<< 1) ||| (1u <<< 17)) // ENABLE, 512 bytes, ENABLE_INTR
    set (ossOff Navi22Regs.IH_RB_RPTR) 0u
    set (ossOff Navi22Regs.IH_RB_WPTR) 0u

    // Setup SDMA0 ring (ucode loaded).
    let rb0 = 0x3100_0000UL
    let data = 0x3200_0000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb0 >>> 8))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb0 >>> 40))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (8u <<< 1)) // 1024 bytes
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x20u <<< 2)
    set (sdmaOff 0 Navi22Regs.SDMA0_CNTL) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u

    // 1. SDMA_OP_DUMMY_TRAP (16u) consumes 1 dword, no trap counter or IH IV.
    let f0 = data + 0x00UL
    let batch0 = [| 16u; 5u; uint32 f0; uint32 (f0 >>> 32); 0xD016_0001u |]
    writeDwords rb0 batch0
    db64 0x20 (uint64 (batch0.Length * 4))
    let dummyTrapOk =
        not (dev.SdmaFaulted 0) &&
        dev.SdmaExecuted 0 = 2L &&
        dev.SdmaTraps 0 = 0L &&
        get (ossOff Navi22Regs.IH_RB_WPTR) = 0u &&
        mem.Read32 f0 = 0xD016_0001u

    // 2. SDMA_OP_POLL_REGMEM HDP_FLUSH (bit 26) reg-poll write+poll and mem-poll ignore.
    let hdpReqOff = uint32 (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI)
    let hdpDoneOff = uint32 (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO)
    let f1 = data + 0x08UL
    let f2 = data + 0x10UL
    let pollMem = data + 0x18UL
    set (uint64 hdpReqOff) 0u
    set (uint64 hdpDoneOff) 0u
    mem.Write32(pollMem, 0x7777u)
    // Reg poll with HDP_FLUSH=1: writes 0x4D90_0001 to hdpReqOff, blocks until hdpDoneOff matches.
    let hdpBatch =
        [| 8u ||| (3u <<< 28) ||| (1u <<< 26); hdpDoneOff; hdpReqOff; 0x4D90_0001u; 0xFFFFFFFFu; 0x10u
           5u; uint32 f1; uint32 (f1 >>> 32); 0xF1F1_0001u |]
    writeDwords (rb0 + 20UL) hdpBatch
    db64 0x20 60UL
    let hdpWroteAndBlocked =
        dev.SdmaBlocked 0 && not (dev.SdmaFaulted 0) &&
        get (uint64 hdpReqOff) = 0x4D90_0001u &&
        mem.Read32 f1 = 0u
    set (uint64 hdpDoneOff) 0x4D90_0001u
    dev.PollSdma 0
    let hdpResumed = not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) && mem.Read32 f1 = 0xF1F1_0001u

    // Mem poll with HDP_FLUSH=1: must ignore bit 26 and NOT clobber register at dw2.
    let memPollHdp =
        [| 8u ||| (3u <<< 28) ||| (1u <<< 26) ||| 0x80000000u; uint32 pollMem; uint32 (pollMem >>> 32); 0x7777u; 0xFFFFFFFFu; 0x10u
           5u; uint32 f2; uint32 (f2 >>> 32); 0xF2F2_0002u |]
    writeDwords (rb0 + 60UL) memPollHdp
    db64 0x20 100UL
    let memPollIgnoredHdp =
        not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) &&
        get (uint64 hdpReqOff) = 0x4D90_0001u &&
        mem.Read32 f2 = 0xF2F2_0002u

    // 3. SDMA1 (instance 1) ring/doorbell/trap smoke parity test.
    let exec0Before = dev.SdmaExecuted 0
    let rb1 = 0x3300_0000UL
    let src1 = data + 0x100UL
    let dst1 = data + 0x200UL
    let fSdma1 = data + 0x300UL
    mem.Write32(src1, 0x51A1_C097u)
    mem.Write32(src1 + 4UL, 0x51A1_C098u)
    set (sdmaOff 1 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb1 >>> 8))
    set (sdmaOff 1 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb1 >>> 40))
    set (sdmaOff 1 Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (8u <<< 1)) // 1024 bytes
    set (sdmaOff 1 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (sdmaOff 1 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x28u <<< 2)
    set (sdmaOff 1 Navi22Regs.SDMA0_CNTL) 1u
    set (sdmaOff 1 Navi22Regs.SDMA0_F32_CNTL) 0u
    let sdma1Batch =
        [| 1u; 7u; 0u; uint32 src1; uint32 (src1 >>> 32); uint32 dst1; uint32 (dst1 >>> 32) // COPY 8 bytes
           16u                                                                              // DUMMY_TRAP (no IV)
           5u; uint32 fSdma1; uint32 (fSdma1 >>> 32); 0x51A1_FECEu                          // FENCE
           6u; 0x51A1_00AAu |]                                                              // TRAP
    writeDwords rb1 sdma1Batch
    // Kick SDMA1 BEFORE loading SDMA1 ucode (even though SDMA0 ucode is loaded): must NOT run.
    db64 0x28 (uint64 (sdma1Batch.Length * 4))
    let sdma1Gated = dev.SdmaExecuted 1 = 0L && dev.SdmaTraps 1 = 0L && mem.Read32 fSdma1 = 0u
    // Load SDMA1 ucode and re-trigger via doorbell.
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    db64 0x28 (uint64 (sdma1Batch.Length * 4))
    let ihWptr = get (ossOff Navi22Regs.IH_RB_WPTR)
    let iv0 = mem.Read32 ihBase
    let ivClient = int (iv0 &&& 0xFFu)
    let ivSrc = int ((iv0 >>> 8) &&& 0xFFu)
    let ivCtx0 = mem.Read32 (ihBase + 16UL)
    let sdma1Ok =
        not (dev.SdmaFaulted 1) && not (dev.SdmaBlocked 1) &&
        dev.SdmaExecuted 1 = 4L && dev.SdmaTraps 1 = 1L &&
        mem.Read32 dst1 = 0x51A1_C097u && mem.Read32 (dst1 + 4UL) = 0x51A1_C098u &&
        mem.Read32 fSdma1 = 0x51A1_FECEu &&
        (get (sdmaOff 1 Navi22Regs.SDMA0_STATUS_REG) &&& 1u) = 1u &&
        ihWptr = 32u && ivClient = Navi22Regs.IH_CLIENTID_SDMA1 && ivSrc = Navi22Regs.SDMA1_5_0_SRCID_SDMA_TRAP && ivCtx0 = 0x51A1_00AAu &&
        dev.SdmaExecuted 0 = exec0Before && dev.SdmaTraps 0 = 0L

    check "Navi SDMA v5.2 Wave 9: DUMMY_TRAP, POLL_REGMEM HDP_FLUSH & SDMA1 smoke parity"
        (dummyTrapOk && hdpWroteAndBlocked && hdpResumed && memPollIgnoredHdp && sdma1Gated && sdma1Ok)
        $"dummy={dummyTrapOk} hdp={hdpWroteAndBlocked}/{hdpResumed}/memIgn={memPollIgnoredHdp} sdma1={sdma1Gated}/{sdma1Ok}(ex={dev.SdmaExecuted 1},tr={dev.SdmaTraps 1},ih={ihWptr},cl={ivClient},src={ivSrc},ctx=0x{ivCtx0:x},ex0={dev.SdmaExecuted 0}/{exec0Before})"

let private testNavi22HdpFlushLoopback () =
    let host, dev, mem, _, gc1Off, _, get, set, _, db64, _, _, writeDwords = makeNavi22TestEnv ()
    let buf = Array.zeroCreate<byte> 8
    let sdmaOff inst rel = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)) * 4UL

    // Setup SDMA0 ring (ucode loaded).
    let rb0 = 0x3500_0000UL
    let data = 0x3510_0000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb0 >>> 8))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb0 >>> 40))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (8u <<< 1)) // 1024 bytes
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x30u <<< 2)
    set (sdmaOff 0 Navi22Regs.SDMA0_CNTL) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u

    // 1. Generic unmodeled adjacent REQ/DONE pair (synthetic NBIO-style offsets, NOT hardcoded NBIO 2.3).
    let genReq = 0x03F0_0u
    let genDone = 0x03F0_4u
    let f0 = data + 0x00UL
    let f1 = data + 0x08UL
    let genBatch =
        [| 8u ||| (3u <<< 28) ||| (1u <<< 26); genDone; genReq; 0x0000_0001u; 0x0000_0001u; 0x10u
           5u; uint32 f0; uint32 (f0 >>> 32); 0x4D90_0001u |]
    writeDwords rb0 genBatch
    db64 0x30 (uint64 (genBatch.Length * 4))
    let genOk =
        not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) &&
        get (uint64 genReq) = 1u && get (uint64 genDone) = 1u &&
        mem.Read32 f0 = 0x4D90_0001u

    // HDP_FLUSH=0 must NOT auto-loopback even on an adjacent pair.
    let genReq2 = 0x03F1_0u
    let genDone2 = 0x03F1_4u
    let noFlushBatch =
        [| 8u ||| (3u <<< 28); genDone2; genReq2; 0x0000_0002u; 0x0000_0002u; 0x10u
           5u; uint32 f1; uint32 (f1 >>> 32); 0x4D90_0002u |]
    writeDwords (rb0 + 40UL) noFlushBatch
    db64 0x30 80UL
    let noFlushBlocked = dev.SdmaBlocked 0 && not (dev.SdmaFaulted 0) && mem.Read32 f1 = 0u

    // 2. Explicitly configured non-adjacent loopback pair (validates ConfigureHdpFlushLoopback + BAR5 + Reset).
    let dev2 = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem2 = SparseNavi22Memory(dev2.VramSize)
    dev2.AttachMemory(mem2)
    let cfgReq = 0x03F4_0UL
    let cfgDone = 0x03F6_0UL
    let invalidRejected =
        let throws f = try f (); false with :? ArgumentException -> true
        throws (fun () -> dev2.ConfigureHdpFlushLoopback(0UL, cfgDone)) &&
        throws (fun () -> dev2.ConfigureHdpFlushLoopback(cfgReq, 0UL)) &&
        throws (fun () -> dev2.ConfigureHdpFlushLoopback(cfgReq, cfgReq)) &&
        throws (fun () -> dev2.ConfigureHdpFlushLoopback(cfgReq + 2UL, cfgDone))
    dev2.ConfigureHdpFlushLoopback(cfgReq, cfgDone)
    let get2 off = dev2.BarRead(5, off, buf, 4); BitConverter.ToUInt32(buf, 0)
    let set2 off (v: uint32) = BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore; dev2.BarWrite(5, off, buf, 4)
    let writeDwords2 addr (dws: uint32[]) =
        let raw = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, raw, 0, raw.Length)
        mem2.WriteBytes(addr, raw, 0, raw.Length) |> ignore
    let db64_2 dw (w: uint64) = BitConverter.TryWriteBytes(Span(buf, 0, 8), w) |> ignore; dev2.BarWrite(2, uint64 dw * 4UL, buf, 8)
    set2 cfgReq 0x0000_0008u
    let bar5LoopOk = get2 cfgReq = 0x0000_0008u && get2 cfgDone = 0x0000_0008u
    set2 (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set2 (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb0 >>> 8))
    set2 (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb0 >>> 40))
    set2 (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (8u <<< 1))
    set2 (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set2 (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x30u <<< 2)
    set2 (sdmaOff 0 Navi22Regs.SDMA0_CNTL) 1u
    set2 (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u
    let f2 = data + 0x10UL
    let cfgBatch =
        [| 8u ||| (3u <<< 28) ||| (1u <<< 26); uint32 cfgDone; uint32 cfgReq; 0x0000_0020u; 0x0000_0020u; 0x10u
           5u; uint32 f2; uint32 (f2 >>> 32); 0x4D90_0020u |]
    writeDwords2 rb0 cfgBatch
    db64_2 0x30 (uint64 (cfgBatch.Length * 4))
    let sdmaCfgOk =
        not (dev2.SdmaBlocked 0) && not (dev2.SdmaFaulted 0) &&
        get2 cfgReq = 0x20u && get2 cfgDone = 0x20u &&
        mem2.Read32 f2 = 0x4D90_0020u
    dev2.Reset()
    let resetCleared = get2 cfgReq = 0u && get2 cfgDone = 0u

    // 3. Default cold 3-arg Navi22 remains cold and unconfigured.
    let cold = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    cold.BarRead(5, uint64 genReq, buf, 4)
    let coldZero = BitConverter.ToUInt32(buf, 0) = 0u

    check "Navi NBIO generic GPU_HDP_FLUSH_REQ/DONE loopback"
        (genOk && noFlushBlocked && invalidRejected && bar5LoopOk && sdmaCfgOk && resetCleared && coldZero)
        $"gen={genOk} noFlushBlk={noFlushBlocked} inv={invalidRejected} bar5={bar5LoopOk} cfg={sdmaCfgOk} rst={resetCleared} cold={coldZero}"

let private testNavi22Sdma1RetryFaultStress () =
    let host, dev, mem, gcOff, gc1Off, ossOff, get, set, db32, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)

    // IH ring 0 (512B) for SDMA0/SDMA1 traps; IH ring 1 (256B = 8 slots, 7 usable) for UTCL2 retry faults.
    let ring0 = 0x0C00_0000UL
    let ring1 = 0x0C01_0000UL
    let cntl0 = 1u ||| (9u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 512B, overflow+intr+rearm
    let cntl1 = 1u ||| (6u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 256B (8 slots), overflow+intr+rearm
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 1)) 0x1111u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x2222u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_RPTR) 0u
    set (ossOff Navi22Regs.IH_RB_WPTR) 0u
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1
    set (ossOff Navi22Regs.IH_RB_RPTR_RING1) 0u
    set (ossOff Navi22Regs.IH_RB_WPTR_RING1) 0u
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x40u)

    // Enable GFXHUB v2.1 retry-fault interrupt routing to IH ring 1 (CRASH_ON_RETRY = 0).
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    // Map VMID 0 flat GART for ring buffers/fences/data; map VMID 2 only for page 0x0002_0000_0000 (leave 0x0002_0010_0000.. unmapped).
    let rb0 = 0x2400_0000UL
    let rb1 = 0x2401_0000UL
    let data0 = 0x2402_0000UL
    let data1 = 0x2403_0000UL
    let src0 = data0 + 0x00UL
    let dst0 = data0 + 0x100UL
    let f0 = data0 + 0x200UL
    let src1Phys = data1 + 0x00UL
    let dst1Phys = data1 + 0x100UL
    let f1 = data1 + 0x200UL
    let ptVmid2 = 0x2404_0000UL
    map4Level 2 ptVmid2 0x0002_0000_0000UL 0x0002_0010_0000UL [| src1Phys; dst1Phys |]

    // Enable both SDMA0 and SDMA1 (separate ucode, rings, doorbells).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let setupSdma inst rbBase dbDw =
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbBase >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbBase >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (9u <<< 1)) // 2048 bytes
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
    setupSdma 0 rb0 0x20
    setupSdma 1 rb1 0x28
    mem.Write32(src1Phys, 0xBEEF_1234u)

    let mutable wp0 = 0UL
    let mutable wp1 = 0UL
    let submit0 (dws: uint32[]) =
        writeDwords (rb0 + (wp0 % 2048UL)) dws
        wp0 <- wp0 + uint64 (dws.Length * 4)
        db64 0x20 wp0
    let submit1 (dws: uint32[]) =
        writeDwords (rb1 + (wp1 % 2048UL)) dws
        wp1 <- wp1 + uint64 (dws.Length * 4)
        db64 0x28 wp1

    let sdmaCopy bytes src dst =
        [| 1u; bytes - 1u; 0u
           uint32 src; uint32 (src >>> 32)
           uint32 dst; uint32 (dst >>> 32) |]
    let sdmaIbCopyVmid2 (ibSlot: int) bytes src dst =
        let ibVa = 0x0002_0000_0000UL + 0x200UL + uint64 (ibSlot * 0x40)
        let ibPhys = src1Phys + 0x200UL + uint64 (ibSlot * 0x40)
        let ibDws = sdmaCopy bytes src dst
        writeDwords ibPhys ibDws
        [| 4u ||| (2u <<< 16); uint32 ibVa; uint32 (ibVa >>> 32); uint32 ibDws.Length; 0u; 0u |]
    let sdmaFence addr v = [| 5u; uint32 addr; uint32 (addr >>> 32); v |]
    let sdmaTrap ctx = [| 6u; ctx |]

    // Phase 1: Fire 2 unmapped VMID 2 retry faults on SDMA1 (first write, second read).
    // Confirm FIRST fault address latches, SECOND sets MORE_FAULTS (bit 0), both land on IH ring 1.
    let faultWriteVa0 = 0x0002_0000_2000UL
    let faultReadVa1  = 0x0002_0002_0000UL
    submit1 (sdmaIbCopyVmid2 0 4u 0x0002_0000_0000UL faultWriteVa0)
    let stAfterFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loAfterFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let hiAfterFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let firstFaultOk =
        dev.SdmaFaulted 1 && not (dev.SdmaFaulted 0) &&
        (stAfterFirst &&& 1u) = 0u &&
        ((stAfterFirst >>> 8) &&& 1u) = 1u &&
        ((stAfterFirst >>> 18) &&& 1u) = 1u &&
        ((stAfterFirst >>> 20) &&& 0xFu) = 2u &&
        (uint64 loAfterFirst ||| (uint64 hiAfterFirst <<< 32)) = (faultWriteVa0 >>> 12)

    submit1 (sdmaIbCopyVmid2 1 4u faultReadVa1 0x0002_0000_1000UL)
    let stAfterSecond = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loAfterSecond = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let moreFaultsOk =
        dev.SdmaFaulted 1 && not (dev.SdmaFaulted 0) &&
        (stAfterSecond &&& 1u) = 1u &&
        loAfterSecond = loAfterFirst &&
        dev.IhRingPosted 1 = 2L && dev.IhRingPosted 0 = 0L

    // Verify both IVs in ring 1 match write/read direction, UTCL2, ringId=1, vmid=2, pasid=0x2222, RETRY bit.
    let h0, _, p0, d0_0, d1_0, d2_0 = readIv ring1 0
    let h1, _, p1, d0_1, d1_1, d2_1 = readIv ring1 1
    let ivPairOk =
        (h0 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h0 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h0 >>> 16) &&& 0xFFu) = 1u && ((h0 >>> 24) &&& 0xFu) = 2u && p0 = 0x2222u &&
        d0_0 = uint32 (faultWriteVa0 >>> 12) &&
        (d1_0 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1_0 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE) <> 0u &&
        (d2_0 &&& (1u <<< 18)) <> 0u &&
        (h1 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h1 >>> 16) &&& 0xFFu) = 1u && p1 = 0x2222u &&
        d0_1 = uint32 (faultReadVa1 >>> 12) &&
        (d1_1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1_1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ) <> 0u &&
        (d2_1 &&& 1u) = 1u

    // Phase 2: Interleave healthy SDMA0 work while SDMA1 is faulted (verify complete isolation).
    mem.Write32(src0, 0x0D00_CAFEu)
    submit0 (Array.concat [| sdmaCopy 4u src0 dst0; sdmaFence f0 0x0D00_FE01u; sdmaTrap 0x5D00_0001u |])
    let sh0, _, _, _, _, _ = readIv ring0 0
    let sdma0Isolated1 =
        not (dev.SdmaFaulted 0) && not (dev.SdmaBlocked 0) &&
        dev.SdmaFaulted 1 &&
        mem.Read32 dst0 = 0x0D00_CAFEu && mem.Read32 f0 = 0x0D00_FE01u &&
        dev.IhRingPosted 0 = 1L &&
        (sh0 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_SDMA0 &&
        ((sh0 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.SDMA0_5_0_SRCID_SDMA_TRAP

    // Phase 3: Fill IH ring 1 (7 usable slots total; 2 already posted -> 5 more fill, +2 overflow/drop).
    for i in 0 .. 6 do
        let va = 0x0002_0030_0000UL + uint64 i * 0x1000UL
        submit1 (sdmaIbCopyVmid2 (2 + i) 4u va 0x0002_0000_1000UL)
    let wptrOv = get (ossOff Navi22Regs.IH_RB_WPTR_RING1)
    let overflowOk =
        dev.IhRingPosted 1 = 7L && dev.IhRingDropped 1 = 2L &&
        dev.IhRingOverflow 1 && (wptrOv &&& 1u) = 1u

    // Clear overflow via IH_RB_CNTL_RING1 bit 31 and drain via BAR2 RPTR doorbell verifying RPTR_REARM.
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) (cntl1 ||| 0x80000000u)
    let overflowCleared = not (dev.IhRingOverflow 1) && (get (ossOff Navi22Regs.IH_RB_WPTR_RING1) &&& 1u) = 0u
    let vecBeforeRearm = host.Vectors.Count
    db32 0x40 64u // advance RPTR partway (2 entries consumed, 5 remain) -> must re-raise vector 0
    let rearmedWhileUnread = host.Vectors.Count > vecBeforeRearm
    let vecBeforeDrain = host.Vectors.Count
    db32 0x40 (wptrOv &&& 0x3FFFCu) // drain to WPTR -> must NOT re-raise vector 0
    let silentWhenDrained = host.Vectors.Count = vecBeforeDrain

    // Phase 4: Clear GCVM fault latch, fire 3 more faults across ring-1 wraparound (slots 7, 0, 1).
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let clearedOk =
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u
    let mutable wrapAllOk = true
    for i in 0 .. 2 do
        let va = 0x0002_0080_0000UL + uint64 i * 0x1000UL
        submit1 (sdmaIbCopyVmid2 (9 + i) 4u 0x0002_0000_0000UL va)
        let st = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
        let lo = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
        if not (dev.SdmaFaulted 1) || (st &&& 1u) <> 0u || lo <> uint32 (va >>> 12) then
            wrapAllOk <- false
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let wrapOk = wrapAllOk && dev.IhRingPosted 1 = 10L && dev.IhRingDropped 1 = 2L && not (dev.SdmaFaulted 0)

    // Drain ring 1 after wraparound.
    db32 0x40 (get (ossOff Navi22Regs.IH_RB_WPTR_RING1) &&& 0x3FFFCu)

    // Phase 5: Remap the faulting VMID 2 page, invalidate TLB (ENG0 REQ->ACK), recover SDMA1,
    // verify SDMA1 trap lands on IH ring 0 while SDMA0 completes a second isolated batch.
    let recoveredPhys = data1 + 0x1000UL
    map4Level 2 ptVmid2 0x0002_0000_0000UL 0x0002_0010_0000UL [| src1Phys; dst1Phys; recoveredPhys |]
    set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< 2)
    let invAckOk = (get (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_ACK) &&& (1u <<< 2)) <> 0u
    mem.Write32(src1Phys, 0xA1B2_C3D4u)
    submit1 (Array.concat [| sdmaIbCopyVmid2 12 4u 0x0002_0000_0000UL faultWriteVa0; sdmaFence f1 0x51A1_00FFu; sdmaTrap 0x51A1_7777u |])
    let sh1, _, _, sd1_0, _, _ = readIv ring0 1
    let sdma1Recovered =
        not (dev.SdmaFaulted 1) && not (dev.SdmaBlocked 1) &&
        mem.Read32 recoveredPhys = 0xA1B2_C3D4u && mem.Read32 f1 = 0x51A1_00FFu &&
        dev.IhRingPosted 0 = 2L && dev.IhRingPosted 1 = 10L &&
        (sh1 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_SDMA1 &&
        ((sh1 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.SDMA1_5_0_SRCID_SDMA_TRAP &&
        sd1_0 = 0x51A1_7777u

    mem.Write32(src0, 0x0D00_BEEFu)
    submit0 (Array.concat [| sdmaCopy 4u src0 dst0; sdmaFence f0 0x0D00_FE02u; sdmaTrap 0x5D00_0002u |])
    let sdma0Isolated2 =
        not (dev.SdmaFaulted 0) && mem.Read32 dst0 = 0x0D00_BEEFu && mem.Read32 f0 = 0x0D00_FE02u &&
        dev.IhRingPosted 0 = 3L && dev.SdmaTraps 0 = 2L && dev.SdmaTraps 1 = 1L

    check "Navi IH ring 1 / GCVM SDMA1 retry-fault recovery stress & SDMA0 isolation"
        (firstFaultOk && moreFaultsOk && ivPairOk && sdma0Isolated1 && overflowOk && overflowCleared &&
         rearmedWhileUnread && silentWhenDrained && clearedOk && wrapOk && invAckOk && sdma1Recovered && sdma0Isolated2)
        $"f1={firstFaultOk} f2={moreFaultsOk} iv={ivPairOk} iso1={sdma0Isolated1} ovf={overflowOk}/{overflowCleared} rearm={rearmedWhileUnread}/{silentWhenDrained} clr={clearedOk} wrap={wrapOk} inv={invAckOk} rec={sdma1Recovered} iso2={sdma0Isolated2}"

/// Corrupted-table edge-case tests mirroring drivers/graphics/amd/gpu_amd.fs amdValidateNavi22DiscoveryTable
/// and amdProbeNavi22Table preconditions against FakeAmd.DiscoveryBinary.validateNavi22.
let private testDiscoveryEdgeCases () =
    let rd8 (data: byte[]) off = int data.[off] &&& 0xFF
    let rd16 (data: byte[]) off = (int data.[off] &&& 0xFF) ||| ((int data.[off + 1] &&& 0xFF) <<< 8)
    let rd32 (data: byte[]) off =
        (int data.[off] &&& 0xFF) |||
        ((int data.[off + 1] &&& 0xFF) <<< 8) |||
        ((int data.[off + 2] &&& 0xFF) <<< 16) |||
        ((int data.[off + 3] &&& 0xFF) <<< 24)
    let osChecksum (data: byte[]) off len =
        let mutable sum = 0
        for i = 0 to len - 1 do sum <- sum + (rd8 data (off + i) &&& 0xFF)
        sum &&& 0xFFFF
    let osOptTable (data: byte[]) size entry signature minSize fixedSize =
        let off = rd16 data entry &&& 0xFFFF
        if off = 0 then struct (true, 0, 0)
        elif off < 60 || off > size || minSize > size - off || rd32 data off <> signature then
            struct (false, 0, 0)
        else
            let len = if fixedSize > 0 then fixedSize else rd32 data (off + 8)
            let expected = rd16 data (entry + 2) &&& 0xFFFF
            if len < minSize || len > size - off || expected <> osChecksum data off len then
                struct (false, 0, 0)
            else struct (true, off, off + len)
    let osOverlap aStart aStop bStart bStop = aStart < bStop && bStart < aStop
    // Exact byte-level mirror of drivers/graphics/amd/gpu_amd.fs amdValidateNavi22DiscoveryTable.
    let osValidateTable (data: byte[] option) maxLen =
        let cap = if maxLen > 10240 then 10240 else maxLen
        match data with
        | None -> struct (false, 0)
        | Some b when cap < 60 || b.Length < cap && b.Length < 60 -> struct (false, 0)
        | Some b when rd32 b 0 <> 0x28211407 -> struct (false, 0)
        | Some b ->
            let size = rd16 b 10 &&& 0xFFFF
            let binSum = rd16 b 8 &&& 0xFFFF
            if size < 60 || size > cap || size > b.Length || binSum <> osChecksum b 10 (size - 10) then
                struct (false, 0)
            else
                let table = rd16 b 12 &&& 0xFFFF
                if table < 60 || table + 80 > size || rd32 b table <> 0x53445049 then struct (false, 0)
                else
                    let version = rd16 b (table + 4) &&& 0xFFFF
                    let length = rd16 b (table + 6) &&& 0xFFFF
                    let numDies = rd16 b (table + 12) &&& 0xFFFF
                    let ipSum = rd16 b 14 &&& 0xFFFF
                    let limit = table + length
                    if version < 1 || version > 4 || length < 84 || length > size - table ||
                       numDies <> 1 || ipSum <> osChecksum b table length then struct (false, 0)
                    else
                        let struct (gcOk, gcStart, gcStop) = osOptTable b size 20 0x4347 12 0
                        let struct (hvOk, hvStart, hvStop) = osOptTable b size 28 0x56524148 136 136
                        let struct (vcnOk, vcnStart, vcnStop) = osOptTable b size 36 0x004E4356 12 0
                        let noOverlap =
                            not (osOverlap table limit gcStart gcStop ||
                                 osOverlap table limit hvStart hvStop ||
                                 osOverlap table limit vcnStart vcnStop ||
                                 osOverlap gcStart gcStop hvStart hvStop ||
                                 osOverlap gcStart gcStop vcnStart vcnStop ||
                                 osOverlap hvStart hvStop vcnStart vcnStop)
                        if not (gcOk && hvOk && vcnOk && noOverlap) then struct (false, 0)
                        else
                            let die = rd16 b (table + 16) &&& 0xFFFF
                            if die < table + 80 || die + 4 > limit || (rd16 b die &&& 0xFFFF) <> 0 then struct (false, 0)
                            else
                                let stride = if version = 4 && (rd8 b (table + 78) &&& 1) <> 0 then 8 else 4
                                let ipCount = rd16 b (die + 2) &&& 0xFFFF
                                let mutable pos = die + 4
                                let mutable idx = 0
                                let mutable ok = true
                                let mutable seenGc = false
                                let mutable seenMp0 = false
                                while ok && idx < ipCount do
                                    if pos + 8 > limit then ok <- false
                                    else
                                        let numBase = rd8 b (pos + 3) &&& 0xFF
                                        let next = pos + 8 + stride * numBase
                                        if next > limit then ok <- false
                                        else
                                            let inst = rd8 b (pos + 2) &&& 0xFF
                                            if inst = 0 then
                                                let hwId = rd16 b pos &&& 0xFFFF
                                                let maj = rd8 b (pos + 4) &&& 0xFF
                                                let minv = rd8 b (pos + 5) &&& 0xFF
                                                let rev = rd8 b (pos + 6) &&& 0xFF
                                                if hwId = 11 then
                                                    if seenGc || numBase = 0 || maj <> 10 || minv <> 3 || rev <> 2 then ok <- false
                                                    else seenGc <- true
                                                elif hwId = 255 then
                                                    if seenMp0 || numBase = 0 || maj <> 11 || minv <> 0 || rev <> 11 then ok <- false
                                                    else
                                                        let first = rd32 b (pos + 8)
                                                        let base0 = if stride = 8 then first &&& 0x3FFFFFFF else first
                                                        if base0 <> 0x16000 then ok <- false
                                                        else seenMp0 <- true
                                            pos <- next
                                    idx <- idx + 1
                                if ok && seenGc && seenMp0 then struct (true, ipCount)
                                else struct (false, 0)

    let wr16 (data: byte[]) off (v: uint16) =
        data.[off] <- byte (v &&& 0xFFus)
        data.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)
    let wr32 (data: byte[]) off (v: uint32) =
        data.[off] <- byte (v &&& 0xFFu)
        data.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
        data.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
        data.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)
    let recomputeSums (data: byte[]) =
        let size = rd16 data 10
        let table = rd16 data 12
        let ipLen = rd16 data (table + 6)
        wr16 data 14 (uint16 (osChecksum data table ipLen))
        wr16 data 8 (uint16 (osChecksum data 10 (size - 10)))
    let modelAccepts (data: byte[]) =
        try DiscoveryBinary.validateNavi22 data; true with :? ArgumentException -> false
    let expectBoth label (data: byte[]) expected =
        let m = modelAccepts data
        let struct (o, _) = osValidateTable (Some data) data.Length
        check label (m = expected && o = expected) $"model={m} osMirror={o} expected={expected}"

    // Helper: construct a valid Navi 22 discovery table matching DiscoveryBinary.navi22().
    let baseTbl =
        let chip = Chips.navi22
        [| 1us, MP1; 4us, SMUIO; 11us, HwIp.GC; 12us, UVD; 34us, MMHUB; 35us, ATHUB
           40us, OSSSYS; 41us, HDP; 42us, SDMA0; 43us, SDMA1
           108us, NBIO; 255us, MP0; 271us, DCE |]
        |> Array.map (fun (id, ip) ->
            { DiscoveryBinary.HwId = id
              DiscoveryBinary.Instance = (if ip = SDMA1 then 1uy else 0uy)
              DiscoveryBinary.Version = chip.Ip.[ip]
              DiscoveryBinary.Bases = Array.map uint32 chip.Bases.[ip] })
        |> DiscoveryBinary.create
    expectBoth "discovery edge: valid baseline" baseTbl true

    let mkWithOptTables gcLen vcnLen =
        let extra = gcLen + vcnLen
        let d = Array.zeroCreate<byte> (baseTbl.Length + extra)
        Array.Copy(baseTbl, d, baseTbl.Length)
        let mutable cur = baseTbl.Length
        if gcLen > 0 then
            wr32 d cur 0x4347u
            wr32 d (cur + 8) (uint32 gcLen)
            wr16 d 20 (uint16 cur)
            wr16 d 22 (uint16 (osChecksum d cur gcLen))
            wr16 d 24 (uint16 gcLen)
            cur <- cur + gcLen
        if vcnLen > 0 then
            wr32 d cur 0x004E4356u
            wr32 d (cur + 8) (uint32 vcnLen)
            wr16 d 36 (uint16 cur)
            wr16 d 38 (uint16 (osChecksum d cur vcnLen))
            wr16 d 40 (uint16 vcnLen)
            cur <- cur + vcnLen
        wr16 d 10 (uint16 d.Length)
        wr16 d 8 (uint16 (osChecksum d 10 (d.Length - 10)))
        d

    let withGcAndVcn = mkWithOptTables 16 20
    expectBoth "discovery edge: valid touching GC+harvest+VCN" withGcAndVcn true

    // Overlap cases: GC vs IP table, VCN vs IP table, GC vs harvest, VCN vs harvest, VCN vs GC.
    let gcOverlapIp = Array.copy withGcAndVcn
    let tableOff = rd16 gcOverlapIp 12
    let ipEnd = tableOff + rd16 gcOverlapIp (tableOff + 6)
    let ovGc = ipEnd - 4
    wr32 gcOverlapIp ovGc 0x4347u
    wr32 gcOverlapIp (ovGc + 8) 12u
    wr16 gcOverlapIp 20 (uint16 ovGc)
    wr16 gcOverlapIp 22 (uint16 (osChecksum gcOverlapIp ovGc 12))
    recomputeSums gcOverlapIp
    expectBoth "discovery edge: GC overlaps IP table rejected" gcOverlapIp false

    let vcnOverlapGc = Array.copy withGcAndVcn
    let gcStart = rd16 vcnOverlapGc 20
    let ovVcn = gcStart + 8
    wr32 vcnOverlapGc ovVcn 0x004E4356u
    wr32 vcnOverlapGc (ovVcn + 8) 12u
    wr16 vcnOverlapGc 36 (uint16 ovVcn)
    wr16 vcnOverlapGc 38 (uint16 (osChecksum vcnOverlapGc ovVcn 12))
    recomputeSums vcnOverlapGc
    expectBoth "discovery edge: VCN overlaps GC table rejected" vcnOverlapGc false

    let vcnOverlapHv = Array.copy withGcAndVcn
    let hvStart = rd16 vcnOverlapHv 28
    let ovVcnHv = hvStart + 12
    wr32 vcnOverlapHv ovVcnHv 0x004E4356u
    wr32 vcnOverlapHv (ovVcnHv + 8) 12u
    wr16 vcnOverlapHv 36 (uint16 ovVcnHv)
    wr16 vcnOverlapHv 38 (uint16 (osChecksum vcnOverlapHv ovVcnHv 12))
    recomputeSums vcnOverlapHv
    expectBoth "discovery edge: VCN overlaps harvest table rejected" vcnOverlapHv false

    // Optional table negative signed int32 length (0x8000_0000u) and bad optional checksum.
    let vcnNegLen = Array.copy withGcAndVcn
    let vcnOff = rd16 vcnNegLen 36
    wr32 vcnNegLen (vcnOff + 8) 0x8000_0000u
    wr16 vcnNegLen 8 (uint16 (osChecksum vcnNegLen 10 (vcnNegLen.Length - 10)))
    expectBoth "discovery edge: VCN negative int32 length rejected" vcnNegLen false

    let gcBadSum = Array.copy withGcAndVcn
    wr16 gcBadSum 22 (uint16 ((rd16 gcBadSum 22) ^^^ 1))
    wr16 gcBadSum 8 (uint16 (osChecksum gcBadSum 10 (gcBadSum.Length - 10)))
    expectBoth "discovery edge: GC bad checksum rejected" gcBadSum false

    // Bad binary checksum & bad IP checksum (with valid binary checksum).
    let badBinSum = Array.copy baseTbl
    badBinSum.[badBinSum.Length - 1] <- badBinSum.[badBinSum.Length - 1] ^^^ 0x40uy
    expectBoth "discovery edge: bad binary checksum rejected" badBinSum false

    let badIpSum = Array.copy baseTbl
    wr16 badIpSum 14 (uint16 ((rd16 badIpSum 14) ^^^ 1))
    wr16 badIpSum 8 (uint16 (osChecksum badIpSum 10 (badIpSum.Length - 10)))
    expectBoth "discovery edge: bad IP table checksum rejected" badIpSum false

    // Truncated headers & bounds.
    let trunc59 = Array.zeroCreate<byte> 59
    expectBoth "discovery edge: truncated 59-byte header rejected" trunc59 false

    let sizeTooSmall = Array.copy baseTbl
    wr16 sizeTooSmall 10 59us
    expectBoth "discovery edge: size < 60 rejected" sizeTooSmall false

    let sizePastBuf = Array.copy baseTbl
    wr16 sizePastBuf 10 (uint16 (baseTbl.Length + 16))
    expectBoth "discovery edge: size > buffer length rejected" sizePastBuf false

    let tableUnder60 = Array.copy baseTbl
    wr16 tableUnder60 12 56us
    wr16 tableUnder60 8 (uint16 (osChecksum tableUnder60 10 (tableUnder60.Length - 10)))
    expectBoth "discovery edge: table offset < 60 rejected" tableUnder60 false

    let ipLen80 = Array.copy baseTbl
    wr16 ipLen80 (tableOff + 6) 80us
    wr16 ipLen80 14 (uint16 (osChecksum ipLen80 tableOff 80))
    wr16 ipLen80 8 (uint16 (osChecksum ipLen80 10 (ipLen80.Length - 10)))
    expectBoth "discovery edge: IP table length 80 < 84 rejected" ipLen80 false

    let twoDies = Array.copy baseTbl
    wr16 twoDies (tableOff + 12) 2us
    recomputeSums twoDies
    expectBoth "discovery edge: numDies = 2 rejected" twoDies false

    // Minimal v4 table with 64-bit base stride (table + 78 bit 0 = 1).
    let mkMinV4 (version: uint16) (strideFlag: byte) (mp0Low: uint32) (segBytes: int) =
        let table = 60
        let die = table + 80
        let gcRec = die + 4
        let stride = if strideFlag <> 0uy then 8 else 4
        let mp0Rec = gcRec + 8 + stride
        let ipEndPos = mp0Rec + 8 + segBytes
        let d = Array.zeroCreate<byte> ipEndPos
        wr32 d 0 0x28211407u
        wr16 d 10 (uint16 d.Length)
        wr16 d 12 (uint16 table)
        wr16 d 16 (uint16 (ipEndPos - table))
        wr32 d table 0x53445049u
        wr16 d (table + 4) version
        wr16 d (table + 6) (uint16 (ipEndPos - table))
        wr16 d (table + 12) 1us
        wr16 d (table + 16) (uint16 die)
        d.[table + 78] <- strideFlag
        wr16 d die 0us
        wr16 d (die + 2) 2us
        // GC 10.3.2 (hwId=11, inst=0, 1 base)
        wr16 d gcRec 11us
        d.[gcRec + 2] <- 0uy
        d.[gcRec + 3] <- 1uy
        d.[gcRec + 4] <- 10uy; d.[gcRec + 5] <- 3uy; d.[gcRec + 6] <- 2uy
        // MP0 11.0.11 (hwId=255, inst=0, 1 base)
        wr16 d mp0Rec 255us
        d.[mp0Rec + 2] <- 0uy
        d.[mp0Rec + 3] <- 1uy
        d.[mp0Rec + 4] <- 11uy; d.[mp0Rec + 5] <- 0uy; d.[mp0Rec + 6] <- 11uy
        wr32 d (mp0Rec + 8) mp0Low
        recomputeSums d
        d

    expectBoth "discovery edge: v4 64-bit stride masks MP0 base to 30 bits" (mkMinV4 4us 1uy 0xC001_6000u 8) true
    expectBoth "discovery edge: v4 64-bit stride wrong MP0 base rejected" (mkMinV4 4us 1uy 0xC001_7000u 8) false
    expectBoth "discovery edge: v3 ignores 64-bit flag so high bits rejected" (mkMinV4 3us 1uy 0xC001_6000u 4) false
    expectBoth "discovery edge: v4 64-bit stride truncated segment rejected" (mkMinV4 4us 1uy 0x0001_6000u 4) false

    // amdProbeNavi22Table / amdValidateNavi22DiscoveryTable cap & null-pointer checks.
    let struct (nullOk, _) = osValidateTable None 10240
    let struct (cap59Ok, _) = osValidateTable (Some baseTbl) 59
    let struct (cap20kOk, cap20kIps) = osValidateTable (Some baseTbl) 20000
    check "discovery edge: drivers/graphics/amd/gpu_amd.fs null/cap preconditions"
        (not nullOk && not cap59Ok && cap20kOk && cap20kIps = 13)
        $"null={nullOk} cap59={cap59Ok} cap20k={cap20kOk}(ips={cap20kIps})"

let private testNavi22IhRing2Stress () =
    let host, dev, mem, _, _, ossOff, get, set, db32, _, _, readIv, _ = makeNavi22TestEnv ()
    let ring0 = 0x0D00_0000UL
    let ring1 = 0x0D01_0000UL
    let ring2 = 0x0D02_0000UL
    let wb0Addr = 0x0D03_0000UL
    mem.Write32(wb0Addr, 0xDEAD_BEEFu)

    // Configure ring 0 (512B, WB enabled), ring 1 (256B, no WB), ring 2 (256B = 8 slots / 7 usable, WB bit set to confirm ignored).
    let cntl0 = 1u ||| (7u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 512B
    let cntl1 = 1u ||| (6u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 256B
    let cntl2 = 1u ||| (6u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 256B
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 4)) 0x4444u
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 wb0Addr)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (wb0Addr >>> 32))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR) ((1u <<< 28) ||| 0x3Cu)
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0

    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x40u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1

    // Disabled/misconfigured ring 2 must drop cleanly before enable.
    let dropBeforeEnable =
        not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xBAD0u, 0u, 0u, 0u)) &&
        dev.IhRingDropped 2 = 1L && dev.IhRingPosted 2 = 0L
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (1u ||| (6u <<< 1)) // ENABLE_INTR = 0
    let dropNoIntr = not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xBAD1u, 0u, 0u, 0u)) && dev.IhRingDropped 2 = 2L
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2 // BASE = 0
    let dropZeroBase = not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xBAD2u, 0u, 0u, 0u)) && dev.IhRingDropped 2 = 3L
    set (ossOff Navi22Regs.IH_RB_BASE_RING2) (uint32 (ring2 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING2) (uint32 (ring2 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (1u ||| (3u <<< 1) ||| (1u <<< 17)) // size shift 3 (< 4)
    let dropSmallSize = not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xBAD3u, 0u, 0u, 0u)) && dev.IhRingDropped 2 = 4L
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (1u ||| (17u <<< 1) ||| (1u <<< 17)) // size shift 17 (> 16)
    let dropLargeSize = not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xBAD4u, 0u, 0u, 0u)) && dev.IhRingDropped 2 = 5L

    // Enable ring 2 with disabled doorbell first, then enable doorbell 0x48.
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING2) 0x48u // bit 28 = 0
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2
    let initDrops = dev.IhRingDropped 2

    // Baseline posts to rings 0 and 1.
    dev.PostIvToRing(0, 0x08, 224, 0, 1, 0xA000_0001u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(1, 0x1B, 0, 1, 2, 0xB000_0001u, 0u, 0u, 0u) |> ignore
    let wb0AfterR0 = mem.Read32 wb0Addr
    let r0Posted0 = dev.IhRingPosted 0
    let r1Posted0 = dev.IhRingPosted 1
    let r0Wptr0 = dev.IhRingWptr 0
    let r1Wptr0 = dev.IhRingWptr 1

    // Disabled doorbell write must not alter IH_RB_RPTR_RING2.
    db32 0x48 32u
    let disabledDbIgnored = dev.IhRingRptr 2 = 0u
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING2) ((1u <<< 28) ||| 0x48u)

    // Fill ring 2 (7 usable slots) + 3 overflow drops (total 10 posts).
    let mutOk =
        [| for i in 0 .. 9 ->
            dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xC000_0000u + uint32 i, uint32 i, 0u, 0u) |]
        |> Array.forall id
    let wptrOv = get (ossOff Navi22Regs.IH_RB_WPTR_RING2)
    let ovfOk =
        mutOk &&
        dev.IhRingPosted 2 = 7L &&
        dev.IhRingDropped 2 = initDrops + 3L &&
        dev.IhRingOverflow 2 && (wptrOv &&& 1u) = 1u && wptrOv = 225u &&
        // Complete isolation from rings 0 and 1 and ring 0 writeback pointer.
        not (dev.IhRingOverflow 0) && not (dev.IhRingOverflow 1) &&
        dev.IhRingPosted 0 = r0Posted0 && dev.IhRingPosted 1 = r1Posted0 &&
        dev.IhRingWptr 0 = r0Wptr0 && dev.IhRingWptr 1 = r1Wptr0 &&
        dev.IhRingDropped 0 = 0L && dev.IhRingDropped 1 = 0L &&
        mem.Read32 wb0Addr = wb0AfterR0

    // Clear overflow via IH_RB_CNTL_RING2 bit 31 and drain with RPTR_REARM.
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (cntl2 ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2
    let ovfCleared = not (dev.IhRingOverflow 2) && get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 224u
    let vecBeforeDb1 = host.Vectors.Count
    db32 0x48 96u // partial drain via BAR2 doorbell (slots 0..2 consumed, 3..6 remain)
    let dbRearmOk = host.Vectors.Count = vecBeforeDb1 + 1 && dev.IhRingRptr 2 = 96u
    let vecBeforeMmio1 = host.Vectors.Count
    set (ossOff Navi22Regs.IH_RB_RPTR_RING2) 128u // partial drain via MMIO
    let mmioRearmOk = host.Vectors.Count = vecBeforeMmio1 + 1 && dev.IhRingRptr 2 = 128u
    let vecBeforeFull = host.Vectors.Count
    db32 0x48 224u // exact drain
    let exactSilent = host.Vectors.Count = vecBeforeFull

    // Wraparound stress: RPTR is at 224 (slot 7). Post 7 entries (slots 7, 0, 1, 2, 3, 4, 5) + 2 overflow drops.
    let dropBeforeWrap = dev.IhRingDropped 2
    for i in 0 .. 8 do
        dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xC100_0000u + uint32 i, 0u, 0u, 0u) |> ignore
    let _, _, pSlot7, dSlot7, _, _ = readIv ring2 7
    let _, _, pSlot0, dSlot0, _, _ = readIv ring2 0
    let _, _, pSlot5, dSlot5, _, _ = readIv ring2 5
    let wptrWrap = get (ossOff Navi22Regs.IH_RB_WPTR_RING2)
    let wrapFillOk =
        dev.IhRingPosted 2 = 14L && dev.IhRingDropped 2 = dropBeforeWrap + 2L &&
        dev.IhRingOverflow 2 && (wptrWrap &&& 0x3FFFCu) = 192u && (wptrWrap &&& 1u) = 1u &&
        pSlot7 = 0x4444u && dSlot7 = 0xC100_0000u &&
        pSlot0 = 0x4444u && dSlot0 = 0xC100_0001u &&
        pSlot5 = 0x4444u && dSlot5 = 0xC100_0006u

    // Clear overflow and test unmasked wrapped RPTR_REARM (256 + 192 = 448 == 192 mod 256 -> silent; 256 + 160 -> re-arm).
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (cntl2 ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2
    let vecBeforeUnmaskedRearm = host.Vectors.Count
    db32 0x48 (256u + 160u) // slot 5 unread
    let unmaskedRearmOk = host.Vectors.Count = vecBeforeUnmaskedRearm + 1
    let vecBeforeUnmaskedSilent = host.Vectors.Count
    db32 0x48 (256u + 192u) // equals WPTR 192 mod 256 -> must NOT spuriously re-raise
    let unmaskedSilentDbOk = host.Vectors.Count = vecBeforeUnmaskedSilent
    let vecBeforeUnmaskedMmio = host.Vectors.Count
    set (ossOff Navi22Regs.IH_RB_RPTR_RING2) (256u + 192u)
    let unmaskedSilentMmioOk = host.Vectors.Count = vecBeforeUnmaskedMmio
    db32 0x48 192u

    // RPTR_REARM = 0 must stay silent even when unread entries remain.
    let cntl2NoRearm = cntl2 &&& ~~~(1u <<< 21)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2NoRearm
    dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xC200_0001u, 0u, 0u, 0u) |> ignore
    dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xC200_0002u, 0u, 0u, 0u) |> ignore
    let vecNoRearm = host.Vectors.Count
    db32 0x48 224u // 1 unread entry remains
    let noRearmSilent = host.Vectors.Count = vecNoRearm
    db32 0x48 0u

    // WPTR_OVERFLOW_ENABLE = 0 drops entries and raises vector 0 without setting RB_OVERFLOW bit 0.
    let cntl2NoOvf = 1u ||| (6u <<< 1) ||| (1u <<< 17)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2NoOvf
    let dropNoOvfBefore = dev.IhRingDropped 2
    for i in 0 .. 7 do
        dev.PostIvToRing(2, 0x14, 181, 2, 4, 0xC300_0000u + uint32 i, 0u, 0u, 0u) |> ignore
    let noOvfFlagOk =
        not (dev.IhRingOverflow 2) && (get (ossOff Navi22Regs.IH_RB_WPTR_RING2) &&& 1u) = 0u &&
        dev.IhRingDropped 2 = dropNoOvfBefore + 1L

    // Direct MMIO write to IH_RB_WPTR_RING2 clears overflow and masks 32-byte alignment bits.
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntl2
    db32 0x48 0u
    set (ossOff Navi22Regs.IH_RB_WPTR_RING2) 0x3FFFFu
    let mmioWptrOk = get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 0x3FFE0u && not (dev.IhRingOverflow 2)

    // Verify ring 0 and ring 1 IV contents and WB0 remained completely intact.
    let _, ts0, _, d0_0, _, _ = readIv ring0 0
    let _, ts1, _, d1_0, _, _ = readIv ring1 0
    let _, ts2, _, _, _, _ = readIv ring2 7
    let crossRingOk =
        d0_0 = 0xA000_0001u && d1_0 = 0xB000_0001u &&
        ts0 < ts1 && ts1 < ts2 &&
        mem.Read32 wb0Addr = wb0AfterR0 &&
        dev.IhRingPosted 0 = r0Posted0 && dev.IhRingPosted 1 = r1Posted0

    // Reset() must clean all IH ring 2 (and ring 0/1) state and registers.
    dev.Reset()
    let rstOk =
        not (dev.IhRingEnabled 0) && not (dev.IhRingEnabled 1) && not (dev.IhRingEnabled 2) &&
        dev.IhRingPosted 2 = 0L && dev.IhRingDropped 2 = 0L && not (dev.IhRingOverflow 2) &&
        dev.IhRingRptr 2 = 0u && dev.IhRingWptr 2 = 0u &&
        get (ossOff Navi22Regs.IH_RB_CNTL_RING2) = 0u &&
        get (ossOff Navi22Regs.IH_RB_BASE_RING2) = 0u &&
        get (ossOff Navi22Regs.IH_RB_BASE_HI_RING2) = 0u &&
        get (ossOff Navi22Regs.IH_RB_RPTR_RING2) = 0u &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 0u &&
        get (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING2) = 0u &&
        not (dev.PostIvToRing(2, 0x14, 181, 2, 4, 1u, 0u, 0u, 0u)) &&
        dev.IhRingDropped 2 = 1L

    check "Navi IH v5.0 ring 2 stress: gating, overflow, wraparound, RPTR_REARM, isolation & reset"
        (dropBeforeEnable && dropNoIntr && dropZeroBase && dropSmallSize && dropLargeSize &&
         disabledDbIgnored && ovfOk && ovfCleared && dbRearmOk && mmioRearmOk && exactSilent &&
         wrapFillOk && unmaskedRearmOk && unmaskedSilentDbOk && unmaskedSilentMmioOk &&
         noRearmSilent && noOvfFlagOk && mmioWptrOk && crossRingOk && rstOk)
        $"gate={dropBeforeEnable}/{dropNoIntr}/{dropZeroBase}/{dropSmallSize}/{dropLargeSize} dbDis={disabledDbIgnored} ovf={ovfOk}/{ovfCleared} rearm={dbRearmOk}/{mmioRearmOk}/{exactSilent} wrap={wrapFillOk}/{unmaskedRearmOk}/{unmaskedSilentDbOk}/{unmaskedSilentMmioOk} noRearm={noRearmSilent} noOvf={noOvfFlagOk} wptr={mmioWptrOk} iso={crossRingOk} rst={rstOk}"

let private testNavi22MultiVmidFaultStress () =
    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)

    // IH ring 0 (1024B) for traps/EOPs; IH ring 1 (512B = 16 slots, 15 usable) for UTCL2 retry faults.
    let ring0 = 0x0E00_0000UL
    let ring1 = 0x0E01_0000UL
    let cntl0 = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 1024B
    let cntl1 = 1u ||| (7u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 512B
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 1)) 0x1111u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x2222u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 3)) 0x3333u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x44u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1

    // Enable retry-fault routing to IH ring 1 (CRASH_ON_RETRY = 0).
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    // Independent 4-level page tables for VMID 1 (SDMA0), VMID 2 (SDMA1), VMID 3 (GFX10).
    let basePhys = 0x2600_0000UL
    let rbSdma0 = basePhys + 0x00_0000UL
    let rbSdma1 = basePhys + 0x01_0000UL
    let rbGfx = basePhys + 0x02_0000UL
    let pt1 = basePhys + 0x03_0000UL
    let pt2 = basePhys + 0x04_0000UL
    let pt3 = basePhys + 0x05_0000UL
    let v1Src = basePhys + 0x06_0000UL
    let v1Ib  = basePhys + 0x06_1000UL
    let v1Rec = basePhys + 0x06_2000UL
    let v2Src = basePhys + 0x07_0000UL
    let v2Ib  = basePhys + 0x07_1000UL
    let v2Rec = basePhys + 0x07_2000UL
    let v3Ib  = basePhys + 0x08_0000UL
    let v3Rec = basePhys + 0x08_1000UL
    let fence1 = basePhys + 0x09_0000UL
    let fence2 = basePhys + 0x09_0100UL
    let eopAddr = basePhys + 0x09_0200UL

    let va1Base = 0x0001_0000_0000UL
    let va2Base = 0x0002_0000_0000UL
    let va3Base = 0x0003_0000_0000UL
    map4Level 1 pt1 va1Base (va1Base + 0x10_0000UL) [| v1Src; v1Ib |]
    map4Level 2 pt2 va2Base (va2Base + 0x10_0000UL) [| v2Src; v2Ib |]
    map4Level 3 pt3 va3Base (va3Base + 0x10_0000UL) [| v3Ib |]

    // Setup SDMA0 (db 0x20), SDMA1 (db 0x28), GFX10 CP ring 0 (db 0x30).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let setupSdma inst rbBase dbDw =
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbBase >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbBase >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (9u <<< 1)) // 2048B
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
    setupSdma 0 rbSdma0 0x20
    setupSdma 1 rbSdma1 0x28

    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rbGfx >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rbGfx >>> 40))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // 1024 dwords = 4096 bytes
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x30u <<< 2))
    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    let sdmaWps = [| 0UL; 0UL |]
    let mutable cpWp = 0UL
    let submitSdma inst rb dbDw (dws: uint32[]) =
        writeDwords (rb + (sdmaWps.[inst] % 2048UL)) dws
        sdmaWps.[inst] <- sdmaWps.[inst] + uint64 (dws.Length * 4)
        db64 dbDw sdmaWps.[inst]
    let submitCp (dws: uint32[]) =
        writeDwords (rbGfx + (cpWp % 1024UL) * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        db64 0x30 cpWp

    let sdmaCopy bytes src dst =
        [| 1u; bytes - 1u; 0u; uint32 src; uint32 (src >>> 32); uint32 dst; uint32 (dst >>> 32) |]
    let sdmaIbCopy vmid ibPhys ibVa slot bytes src dst =
        let off = uint64 (slot * 0x40)
        let dws = sdmaCopy bytes src dst
        writeDwords (ibPhys + off) dws
        let va = ibVa + off
        [| 4u ||| (uint32 vmid <<< 16); uint32 va; uint32 (va >>> 32); uint32 dws.Length; 0u; 0u |]
    let gfxIb pktLen vmid (ibVa: uint64) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
           uint32 ibVa; uint32 (ibVa >>> 32)
           uint32 pktLen ||| (uint32 vmid <<< 24) |]
    let gfxWriteDataMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxReleaseMemEop (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_RELEASE_MEM 5
           0u
           (1u <<< 29) ||| (2u <<< 24)
           uint32 dst; uint32 (dst >>> 32); v; 0u |]

    // Phase 1: Interleaved read/write faults across VMIDs 1, 2, 3 and SDMA0, SDMA1, GFX10.
    let fault1W = va1Base + 0x2000UL
    let fault1R = va1Base + 0x3000UL
    let fault2R = va2Base + 0x2000UL
    let fault2W = va2Base + 0x3000UL
    let fault3W = va3Base + 0x2000UL
    let fault3IbR = va3Base + 0x4000UL

    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 0 4u va1Base fault1W)
    let stFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let hiFirst = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let firstOk =
        dev.SdmaFaulted 0 && not (dev.SdmaFaulted 1) && not dev.CpFaulted &&
        (stFirst &&& 1u) = 0u && ((stFirst >>> 8) &&& 1u) = 1u &&
        ((stFirst >>> 18) &&& 1u) = 1u && ((stFirst >>> 20) &&& 0xFu) = 1u &&
        (uint64 loFirst ||| (uint64 hiFirst <<< 32)) = (fault1W >>> 12)

    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 0 4u fault2R va2Base)
    let v3WriteIb = gfxWriteDataMem fault3W 0x3333_CAFEu
    writeDwords v3Ib v3WriteIb
    submitCp (gfxIb v3WriteIb.Length 3 va3Base)
    submitCp (gfxIb 4 3 fault3IbR)
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 1 4u fault1R va1Base)
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 1 4u va2Base fault2W)

    let stAfter6 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loAfter6 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let hiAfter6 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let latchedFirstPreserved =
        dev.SdmaFaulted 0 && dev.SdmaFaulted 1 && dev.CpFaulted &&
        (stAfter6 &&& 1u) = 1u && ((stAfter6 >>> 18) &&& 1u) = 1u &&
        ((stAfter6 >>> 20) &&& 0xFu) = 1u &&
        loAfter6 = loFirst && hiAfter6 = hiFirst &&
        dev.IhRingPosted 1 = 6L && dev.IhRingPosted 0 = 0L

    let checkFaultIv slot expectVmid expectPasid (expectVa: uint64) expectWrite expectMore =
        let h, _, p, d0, d1, d2 = readIv ring1 slot
        let dirBit = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
        let otherDir = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 1u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1 &&& dirBit) <> 0u && (d1 &&& otherDir) = 0u &&
        ((d2 &&& 1u) <> 0u) = expectMore
    let ivsOk =
        checkFaultIv 0 1 0x1111 fault1W true false &&
        checkFaultIv 1 2 0x2222 fault2R false true &&
        checkFaultIv 2 3 0x3333 fault3W true true &&
        checkFaultIv 3 3 0x3333 fault3IbR false true &&
        checkFaultIv 4 1 0x1111 fault1R false true &&
        checkFaultIv 5 2 0x2222 fault2W true true

    // Phase 2: Clear fault latch, verify fresh high-address (bit 44+ nibble) read fault latches cleanly.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let clearedOk =
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u
    let highVa3R = 0x0000_5000_3000_0000UL
    submitCp (gfxIb 4 3 highVa3R)
    let stHi = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loHi = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let hiHi = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let highFaultOk =
        (stHi &&& 1u) = 0u && ((stHi >>> 18) &&& 1u) = 0u && ((stHi >>> 20) &&& 0xFu) = 3u &&
        loHi = uint32 (highVa3R >>> 12) && hiHi = 5u &&
        checkFaultIv 6 3 0x3333 highVa3R false false
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u

    // Phase 3: Per-VMID TLB invalidation isolation across ENG0, ENG1, ENG2.
    set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + 0)) (1u <<< 1)
    set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + 1)) (1u <<< 2)
    set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + 2)) (1u <<< 3)
    let tlbIso1 =
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 0)) = (1u <<< 1) &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 1)) = (1u <<< 2) &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 2)) = (1u <<< 3) &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 3)) = 0u
    set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + 0)) (1u <<< 2)
    let tlbIso2 =
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 0)) = (1u <<< 2) &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 2)) = (1u <<< 3)

    // Phase 4: Remap VMIDs 1, 2, 3 and resume SDMA0, SDMA1, GFX10 cleanly.
    map4Level 1 pt1 va1Base (va1Base + 0x10_0000UL) [| v1Src; v1Ib; v1Rec |]
    map4Level 2 pt2 va2Base (va2Base + 0x10_0000UL) [| v2Src; v2Ib; v2Rec |]
    map4Level 3 pt3 va3Base (va3Base + 0x10_0000UL) [| v3Ib; basePhys + 0x08_2000UL; v3Rec |]
    mem.Write32(v1Src, 0x1111_BEEFu)
    mem.Write32(v2Src, 0x2222_BEEFu)

    submitSdma 0 rbSdma0 0x20 (Array.concat [| sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 2 4u va1Base fault1W; [| 5u; uint32 fence1; uint32 (fence1 >>> 32); 0xF101u; 6u; 0x1001u |] |])
    submitSdma 1 rbSdma1 0x28 (Array.concat [| sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 2 4u va2Base (va2Base + 0x2000UL); [| 5u; uint32 fence2; uint32 (fence2 >>> 32); 0xF202u; 6u; 0x2002u |] |])
    let v3RecIb = gfxWriteDataMem fault3W 0x3333_BEEFu
    writeDwords (v3Ib + 0x100UL) v3RecIb
    submitCp (Array.concat [| gfxIb v3RecIb.Length 3 (va3Base + 0x100UL); gfxReleaseMemEop eopAddr 0xE030u |])

    let r0c0, _, _, _, _, _ = readIv ring0 0
    let r0c1, _, _, _, _, _ = readIv ring0 1
    let r0c2, _, _, _, _, _ = readIv ring0 2
    let resumeOk =
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) && not dev.CpFaulted &&
        mem.Read32 v1Rec = 0x1111_BEEFu && mem.Read32 fence1 = 0xF101u &&
        mem.Read32 v2Rec = 0x2222_BEEFu && mem.Read32 fence2 = 0xF202u &&
        mem.Read32 v3Rec = 0x3333_BEEFu && mem.Read32 eopAddr = 0xE030u &&
        dev.IhRingPosted 1 = 7L && dev.IhRingPosted 0 = 3L &&
        (r0c0 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_SDMA0 &&
        (r0c1 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_SDMA1 &&
        (r0c2 &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_GRBM_CP &&
        ((r0c2 >>> 8) &&& 0xFFu) = uint32 Navi22Regs.GFX_10_1_SRCID_CP_EOP_INTERRUPT

    // Phase 5: Reset() cleanup.
    dev.Reset()
    let rstOk =
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) && not dev.CpFaulted &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 0)) = 0u &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 1)) = 0u &&
        get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + 2)) = 0u

    check "Navi multi-VMID concurrent GCVM_L2_PROTECTION_FAULT routing, TLB isolation & resume"
        (firstOk && latchedFirstPreserved && ivsOk && clearedOk && highFaultOk && tlbIso1 && tlbIso2 && resumeOk && rstOk)
        $"f1={firstOk} latch={latchedFirstPreserved} ivs={ivsOk} clr={clearedOk} hi={highFaultOk} tlb={tlbIso1}/{tlbIso2} rec={resumeOk} rst={rstOk}"

let private testNavi22Gfx10WaitRegMemHdpFlushParity () =
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let buf = Array.zeroCreate<byte> 8
    let makeCpEnv () =
        let _, dev, mem, gcOff, _, _, get, set, _, db64, _, _, writeDwords = makeNavi22TestEnv ()
        let rb = 0x3600_0000UL
        let data = 0x3610_0000UL
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // 1024 dwords
        set (gcOff Navi22Regs.CP_RB_VMID) 0u
        set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x34u <<< 2))
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        let mutable wp = 0UL
        dev, mem, get, set, data, (fun (dws: uint32[]) ->
            writeDwords (rb + (wp % 1024UL) * 4UL) dws
            wp <- wp + uint64 dws.Length
            db64 0x34 wp)
    let waitRegMem ctl regReqDw regDoneDw refv mask =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; ctl; regReqDw; regDoneDw; refv; mask; 0x20u |]
    let writeDataMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (5u <<< 8) ||| (1u <<< 20); uint32 dst; uint32 (dst >>> 32); v |]
    let op1Eq = (1u <<< 6) ||| 3u // op1=1 (write, wait, write), memSpace=0, func=3 (equal)
    let op0Eq = 3u // op1=0 (wait only), memSpace=0, func=3 (equal)

    // 1. Explicit ConfigureHdpFlushLoopback (non-adjacent REQ/DONE pair).
    let dev1, mem1, get1, set1, data1, submit1 = makeCpEnv ()
    let cfgReq = 0x03F4_0UL
    let cfgDone = 0x03F6_0UL
    dev1.ConfigureHdpFlushLoopback(cfgReq, cfgDone)
    let f1 = data1 + 0x00UL
    let f2 = data1 + 0x04UL
    let f3 = data1 + 0x08UL
    let f4 = data1 + 0x0CUL
    submit1 (Array.concat [| waitRegMem op1Eq (uint32 (cfgReq >>> 2)) (uint32 (cfgDone >>> 2)) 0x40u 0x40u; writeDataMem f1 0x4D10_0001u |])
    let cfgOk =
        not dev1.CpBlocked && not dev1.CpFaulted &&
        get1 cfgReq = 0x40u && get1 cfgDone = 0x40u && mem1.Read32 f1 = 0x4D10_0001u

    // Masked compare with extra set bits passes identically.
    submit1 (Array.concat [| waitRegMem op1Eq (uint32 (cfgReq >>> 2)) (uint32 (cfgDone >>> 2)) 0x81u 0x80u; writeDataMem f2 0x4D10_0002u |])
    let maskOk =
        not dev1.CpBlocked && not dev1.CpFaulted &&
        get1 cfgReq = 0x81u && get1 cfgDone = 0x81u && mem1.Read32 f2 = 0x4D10_0002u

    // op1=0 (poll only) on cfgDone must NOT auto-write cfgReq; unblocks on external BAR5 write to cfgReq.
    submit1 (Array.concat [| waitRegMem op0Eq (uint32 (cfgDone >>> 2)) 0u 0x200u 0x200u; writeDataMem f3 0x4D10_0003u |])
    let op0Blocked = dev1.CpBlocked && not dev1.CpFaulted && mem1.Read32 f3 = 0u && get1 cfgReq = 0x81u
    set1 cfgReq 0x200u
    dev1.PollCp()
    let op0Resumed = not dev1.CpBlocked && not dev1.CpFaulted && get1 cfgDone = 0x200u && mem1.Read32 f3 = 0x4D10_0003u

    // Mismatched DONE register blocks even with op1=1.
    submit1 (Array.concat [| waitRegMem op1Eq (uint32 (cfgReq >>> 2)) (uint32 ((cfgDone + 8UL) >>> 2)) 0x400u 0x400u; writeDataMem f4 0x4D10_0004u |])
    let mismatchBlocked = dev1.CpBlocked && not dev1.CpFaulted && mem1.Read32 f4 = 0u
    dev1.Reset()
    let cfgResetOk = get1 cfgReq = 0u && get1 cfgDone = 0u

    // 2. Unconfigured generic adjacent pair parity with SDMA_OP_POLL_REGMEM.
    let dev2, mem2, get2, _, data2, submit2 = makeCpEnv ()
    let genReq = 0x03F0_0UL
    let genDone = 0x03F0_4UL
    let g1 = data2 + 0x00UL
    let g2 = data2 + 0x04UL
    let g3 = data2 + 0x08UL
    submit2 (Array.concat [| waitRegMem op1Eq (uint32 (genReq >>> 2)) (uint32 (genDone >>> 2)) 0x10u 0x10u; writeDataMem g1 0x4D10_0010u |])
    let genOk =
        not dev2.CpBlocked && not dev2.CpFaulted &&
        get2 genReq = 0x10u && get2 genDone = 0x10u && mem2.Read32 g1 = 0x4D10_0010u

    // Non-adjacent unconfigured pair must NOT auto-loopback.
    let genReq2 = 0x03F2_0UL
    let genDone2 = 0x03F2_8UL
    submit2 (Array.concat [| waitRegMem op1Eq (uint32 (genReq2 >>> 2)) (uint32 (genDone2 >>> 2)) 0x20u 0x20u; writeDataMem g2 0x4D10_0020u |])
    let nonAdjBlocked = dev2.CpBlocked && not dev2.CpFaulted && mem2.Read32 g2 = 0u

    // Modeled adjacent register pair (SDMA0 WPTR_POLL_ADDR_HI/LO) must NOT auto-loopback.
    let dev3, mem3, _, _, data3, submit3 = makeCpEnv ()
    let modReq = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI)
    let modDone = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO)
    submit3 (Array.concat [| waitRegMem op1Eq (uint32 modReq) (uint32 modDone) 0x55u 0xFFu; writeDataMem g3 0x4D10_0030u |])
    let modeledBlocked = dev3.CpBlocked && not dev3.CpFaulted && mem3.Read32 g3 = 0u

    dev2.Reset()
    let genResetOk = get2 genReq = 0u && get2 genDone = 0u

    // 3. Default cold 3-arg Navi22 remains cold.
    let cold = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    cold.BarRead(5, genReq, buf, 4)
    let coldZero = BitConverter.ToUInt32(buf, 0) = 0u

    check "Navi GFX10 PACKET3_WAIT_REG_MEM HDP flush parity with ConfigureHdpFlushLoopback"
        (cfgOk && maskOk && op0Blocked && op0Resumed && mismatchBlocked && cfgResetOk &&
         genOk && nonAdjBlocked && modeledBlocked && genResetOk && coldZero)
        $"cfg={cfgOk} mask={maskOk} op0={op0Blocked}/{op0Resumed} mis={mismatchBlocked} cfgRst={cfgResetOk} gen={genOk} nonAdj={nonAdjBlocked} mod={modeledBlocked} genRst={genResetOk} cold={coldZero}"

let private testNavi22MultiVmidOverflowCrashOnRetryStress () =
    let host, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)

    // IH ring 0 (1024B = 32 slots, 31 usable) receives traps/EOPs and CRASH_ON_RETRY faults.
    // IH ring 1 (256B = 8 slots, 7 usable) receives UTCL2 retry faults with overflow + RPTR_REARM.
    let ring0 = 0x0F00_0000UL
    let ring1 = 0x0F01_0000UL
    let cntl0 = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 1024B
    let cntl1 = 1u ||| (6u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 256B (8 slots, 7 usable)
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 1)) 0x1111u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 2)) 0x2222u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 3)) 0x3333u
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 4)) 0x4444u
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x44u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1

    // Enable GFXHUB v2.1 retry-fault routing to IH ring 1 (CRASH_ON_RETRY = 0).
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    // Independent 4-level page tables for VMID 1 (SDMA0), 2 (SDMA1), 3 (GFX10), 4 (MEC/HQD).
    let basePhys = 0x2800_0000UL
    let rbSdma0 = basePhys + 0x00_0000UL
    let rbSdma1 = basePhys + 0x01_0000UL
    let rbGfx   = basePhys + 0x02_0000UL
    let rbKiq   = basePhys + 0x03_0000UL
    let mqd4    = basePhys + 0x03_1000UL
    let pt1     = basePhys + 0x04_0000UL
    let pt2     = basePhys + 0x05_0000UL
    let pt3     = basePhys + 0x06_0000UL
    let pt4     = basePhys + 0x07_0000UL
    let v1Src   = basePhys + 0x08_0000UL
    let v1Ib    = basePhys + 0x08_1000UL
    let v1Rec   = basePhys + 0x08_2000UL
    let v2Src   = basePhys + 0x09_0000UL
    let v2Ib    = basePhys + 0x09_1000UL
    let v2Rec   = basePhys + 0x09_2000UL
    let v3Ib    = basePhys + 0x0A_0000UL
    let v3Rec   = basePhys + 0x0A_1000UL
    let v4Rb    = basePhys + 0x0B_0000UL
    let v4Ib    = basePhys + 0x0B_1000UL
    let v4Rec   = basePhys + 0x0B_2000UL
    let v4Wb    = basePhys + 0x0B_3000UL
    let fence1  = basePhys + 0x0C_0000UL
    let fence2  = basePhys + 0x0C_0100UL
    let eopGfx  = basePhys + 0x0C_0200UL

    let va1Base = 0x0001_0000_0000UL
    let va2Base = 0x0002_0000_0000UL
    let va3Base = 0x0003_0000_0000UL
    let va4Base = 0x0004_0000_0000UL
    map4Level 1 pt1 va1Base (va1Base + 0x10_0000UL) [| v1Src; v1Ib |]
    map4Level 2 pt2 va2Base (va2Base + 0x10_0000UL) [| v2Src; v2Ib |]
    map4Level 3 pt3 va3Base (va3Base + 0x10_0000UL) [| v3Ib |]
    map4Level 4 pt4 va4Base (va4Base + 0x10_0000UL) [| v4Rb; v4Ib; v4Wb |]

    // Setup SDMA0 (db 0x20), SDMA1 (db 0x28).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let setupSdma inst rbBase dbDw =
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbBase >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbBase >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (9u <<< 1)) // 2048B
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
    setupSdma 0 rbSdma0 0x20
    setupSdma 1 rbSdma1 0x28

    // Setup GFX10 CP ring 0 (db 0x30).
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rbGfx >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rbGfx >>> 40))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // 1024 dwords = 4096 bytes
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x30u <<< 2))
    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    // Setup KIQ (MEC 1.0.0, db 0x50) and map compute queue 1.1.0 (VMID 4, db 0x54).
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) ((1u <<< 5) ||| (0u <<< 3) ||| 0u ||| 0x80u)
    set (gcOff (Navi22Regs.CP_ME1_PIPE0_INT_CNTL + 1)) (1u <<< 26)
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28) // unhalt MEC1
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (rbKiq >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (rbKiq >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 9u // 1024 dwords
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x50u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    let writeMqdField (mqdBase: uint64) (dwOff: int) (v: uint32) = mem.Write32(mqdBase + uint64 dwOff * 4UL, v)
    writeMqdField mqd4 128 (uint32 mqd4)
    writeMqdField mqd4 129 (uint32 (mqd4 >>> 32))
    writeMqdField mqd4 131 4u // VMID 4
    writeMqdField mqd4 136 (uint32 (va4Base >>> 8))
    writeMqdField mqd4 137 (uint32 (va4Base >>> 40))
    writeMqdField mqd4 139 (uint32 (va4Base + 0x2000UL))
    writeMqdField mqd4 140 (uint32 ((va4Base + 0x2000UL) >>> 32))
    writeMqdField mqd4 145 9u // 1024 dwords
    let kiqMap =
        [| pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (0u <<< 18) ||| (1u <<< 16) ||| (0u <<< 13)
           (0x54u <<< 2); uint32 mqd4; uint32 (mqd4 >>> 32); 0u; 0u |]
    writeDwords rbKiq kiqMap
    db64 0x50 (uint64 kiqMap.Length)
    let mecMapped = dev.HqdActive(1, 1, 0) && dev.HqdDoorbell(1, 1, 0) = 0x54

    let sdmaWps = [| 0UL; 0UL |]
    let mutable cpWp = 0UL
    let mutable mecWp = 0UL
    let submitSdma inst rb dbDw (dws: uint32[]) =
        writeDwords (rb + (sdmaWps.[inst] % 2048UL)) dws
        sdmaWps.[inst] <- sdmaWps.[inst] + uint64 (dws.Length * 4)
        db64 dbDw sdmaWps.[inst]
    let submitCp (dws: uint32[]) =
        writeDwords (rbGfx + (cpWp % 1024UL) * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        db64 0x30 cpWp
    let submitMec (dws: uint32[]) =
        writeDwords (v4Rb + (mecWp % 1024UL) * 4UL) dws
        mecWp <- mecWp + uint64 dws.Length
        db64 0x54 mecWp

    let sdmaCopy bytes src dst =
        [| 1u; bytes - 1u; 0u; uint32 src; uint32 (src >>> 32); uint32 dst; uint32 (dst >>> 32) |]
    let sdmaIbCopy vmid ibPhys ibVa slot bytes src dst =
        let off = uint64 (slot * 0x40)
        let dws = sdmaCopy bytes src dst
        writeDwords (ibPhys + off) dws
        let va = ibVa + off
        [| 4u ||| (uint32 vmid <<< 16); uint32 va; uint32 (va >>> 32); uint32 dws.Length; 0u; 0u |]
    let gfxIb pktLen vmid (ibVa: uint64) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
           uint32 ibVa; uint32 (ibVa >>> 32)
           uint32 pktLen ||| (uint32 vmid <<< 24) |]
    let gfxWriteDataMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxReleaseMemEop (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_RELEASE_MEM 5
           0u
           (1u <<< 29) ||| (2u <<< 24)
           uint32 dst; uint32 (dst >>> 32); v; 0u |]

    let checkRetryIv slot expectVmid expectPasid (expectVa: uint64) expectWrite expectMore =
        let h, _, p, d0, d1, d2 = readIv ring1 slot
        let dirBit = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
        let otherDir = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 1u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1 &&& dirBit) <> 0u && (d1 &&& otherDir) = 0u &&
        ((d2 &&& 1u) <> 0u) = expectMore
    let checkRing0FaultIv slot expectVmid expectPasid (expectVa: uint64) expectMore =
        let h, _, p, d0, d1, d2 = readIv ring0 slot
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 0u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        d1 = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) = 0u &&
        ((d2 &&& 1u) <> 0u) = expectMore

    // Phase 1: Interleave 7 retry faults across VMIDs 1..4 (SDMA0, SDMA1, GFX10, MEC/HQD) to fill IH ring 1, then overflow with 2 more.
    let f1W = va1Base + 0x2000UL
    let f1R = va1Base + 0x3000UL
    let f2R = va2Base + 0x2000UL
    let f2W = va2Base + 0x3000UL
    let f3W = va3Base + 0x2000UL
    let f3R = va3Base + 0x4000UL
    let f4W = va4Base + 0x3000UL
    let f4R = va4Base + 0x4000UL
    let f4W2 = va4Base + 0x5000UL

    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 0 4u va1Base f1W) // slot 0
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 0 4u f2R va2Base) // slot 1
    let v3IbW = gfxWriteDataMem f3W 0x3333_0001u
    writeDwords v3Ib v3IbW
    submitCp (gfxIb v3IbW.Length 3 va3Base)                                            // slot 2
    let v4IbW = gfxWriteDataMem f4W 0x4444_0001u
    writeDwords v4Ib v4IbW
    submitMec (gfxIb v4IbW.Length 4 (va4Base + 0x1000UL))                              // slot 3
    submitMec (gfxIb 4 4 f4R)                                                          // slot 4
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 1 4u f1R va1Base) // slot 5
    submitCp (gfxIb 4 3 f3R)                                                           // slot 6

    let stP1 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let loP1 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let hiP1 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32)
    let fillOk =
        dev.SdmaFaulted 0 && dev.SdmaFaulted 1 && dev.CpFaulted && dev.HqdFaulted(1, 1, 0) &&
        dev.IhRingPosted 1 = 7L && dev.IhRingDropped 1 = 0L && not (dev.IhRingOverflow 1) &&
        dev.IhRingPosted 0 = 0L && dev.IhRingWptr 1 = 224u &&
        (stP1 &&& 1u) = 1u && ((stP1 >>> 18) &&& 1u) = 1u && ((stP1 >>> 20) &&& 0xFu) = 1u &&
        (uint64 loP1 ||| (uint64 hiP1 <<< 32)) = (f1W >>> 12) &&
        checkRetryIv 0 1 0x1111 f1W true false &&
        checkRetryIv 1 2 0x2222 f2R false true &&
        checkRetryIv 2 3 0x3333 f3W true true &&
        checkRetryIv 3 4 0x4444 f4W true true &&
        checkRetryIv 4 4 0x4444 f4R false true &&
        checkRetryIv 5 1 0x1111 f1R false true &&
        checkRetryIv 6 3 0x3333 f3R false true

    // 2 more faults overflow IH ring 1 (next = 0 = rptr).
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 1 4u va2Base f2W)
    submitMec (gfxWriteDataMem f4W2 0x4444_0002u)
    let ov1Ok =
        dev.IhRingOverflow 1 && (dev.IhRingWptr 1 &&& 1u) = 1u &&
        dev.IhRingPosted 1 = 7L && dev.IhRingDropped 1 = 2L && dev.IhRingPosted 0 = 0L

    // Phase 2: Partial drain (4 slots -> rptr = 128), clear overflow via bit 31, wrap around wptr (7 -> 0 -> 1 -> 2), trigger 2nd overflow.
    let db32 = Array.zeroCreate<byte> 4
    let dbRing1 (v: uint32) =
        BitConverter.TryWriteBytes(Span(db32), v) |> ignore
        dev.BarWrite(2, 0x44UL * 4UL, db32, 4)
    host.Vectors.Clear()
    dbRing1 128u
    let drainStillOv = dev.IhRingRptr 1 = 128u && dev.IhRingOverflow 1 && host.Vectors.Count = 1
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) (cntl1 ||| 0x80000000u)
    let ovCleared = not (dev.IhRingOverflow 1) && dev.IhRingWptr 1 = 224u

    let w1W = va1Base + 0x6000UL
    let w2R = va2Base + 0x6000UL
    let w3W = va3Base + 0x6000UL
    let w4R = va4Base + 0x6000UL
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 2 4u va1Base w1W) // slot 7 (224 -> 0)
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 2 4u w2R va2Base) // slot 0 (0 -> 32)
    let v3IbW2 = gfxWriteDataMem w3W 0x3333_0002u
    writeDwords (v3Ib + 0x40UL) v3IbW2
    submitCp (gfxIb v3IbW2.Length 3 (va3Base + 0x40UL))                                 // slot 1 (32 -> 64)
    submitMec (gfxIb 4 4 w4R)                                                          // slot 2 (64 -> 96)
    let wrapFillOk =
        dev.IhRingPosted 1 = 11L && dev.IhRingWptr 1 = 96u && not (dev.IhRingOverflow 1) &&
        checkRetryIv 7 1 0x1111 w1W true true &&
        checkRetryIv 0 2 0x2222 w2R false true &&
        checkRetryIv 1 3 0x3333 w3W true true &&
        checkRetryIv 2 4 0x4444 w4R false true

    // Overflow across wraparound (next = (96 + 32) % 256 = 128 = rptr).
    let w4R2 = va4Base + 0x7000UL
    submitMec (gfxIb 4 4 w4R2)
    let ov2Ok =
        dev.IhRingOverflow 1 && (dev.IhRingWptr 1 &&& 1u) = 1u &&
        dev.IhRingPosted 1 = 11L && dev.IhRingDropped 1 = 3L

    // Drain ring 1 using an unmasked wrapped RPTR (256 + 96 = 352) via BAR2 doorbell; overflow stays latched and RPTR_REARM does NOT spuriously re-raise.
    host.Vectors.Clear()
    dbRing1 (256u + 96u)
    let wrapDrainOk = dev.IhRingRptr 1 = 352u && dev.IhRingOverflow 1 && host.Vectors.Count = 0

    // Phase 3: Dynamic CRASH_ON_RETRY transitions (0 -> 1 -> 0 -> 1).
    // 3a: Set CRASH_ON_RETRY=1 WITHOUT bit 0 (clear) while ring 1 is enabled AND overflowed.
    // Latch must be preserved; MEC and SDMA0 faults must route to ring 0 (no RETRY bit), leaving ring 1 untouched.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY
    let latchPreserved =
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = stP1 &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = loP1 &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = hiP1
    let c4W = va4Base + 0x8000UL
    let c1R = va1Base + 0x8000UL
    submitMec (gfxWriteDataMem c4W 0x4444_C0DEu)
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 3 4u c1R va1Base)
    let crashTransitionOk =
        dev.IhRingPosted 0 = 2L && dev.IhRingPosted 1 = 11L &&
        dev.IhRingDropped 1 = 3L && dev.IhRingOverflow 1 &&
        checkRing0FaultIv 0 4 0x4444 c4W true &&
        checkRing0FaultIv 1 1 0x1111 c1R false |> not &&
        checkRing0FaultIv 1 1 0x1111 c1R true

    // 3b: Clear CRASH_ON_RETRY (bit 31 -> 0) AND clear fault latch (bit 0 -> 1), plus clear ring 1 overflow.
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) (cntl1 ||| 0x80000000u)
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let clearedBeforeReturn =
        not (dev.IhRingOverflow 1) &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = 0u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u
    let hiVa4 = 0x0000_6000_4000_0000UL
    let hiVa3 = va3Base + 0x8000UL
    submitMec (gfxIb 4 4 hiVa4)      // slot 3 (96 -> 128), first fault (MORE_FAULTS = 0)
    submitCp (gfxIb 4 3 hiVa3)       // slot 4 (128 -> 160), MORE_FAULTS = 1
    let stHi4 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let returnRetryOk =
        dev.IhRingPosted 1 = 13L && dev.IhRingPosted 0 = 2L &&
        ((stHi4 >>> 20) &&& 0xFu) = 4u && (stHi4 &&& 1u) = 1u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 6u &&
        checkRetryIv 3 4 0x4444 hiVa4 false false &&
        checkRetryIv 4 3 0x3333 hiVa3 false true

    // 3c: Set CRASH_ON_RETRY | bit 0 simultaneously -> clears latch and switches back to ring 0.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY ||| 1u)
    let hiVa2 = 0x0000_7000_2000_0000UL
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 3 4u hiVa2 va2Base)
    let stHi2 = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let crashClearOk =
        dev.IhRingPosted 0 = 3L && dev.IhRingPosted 1 = 13L &&
        (stHi2 &&& 1u) = 0u && ((stHi2 >>> 20) &&& 0xFu) = 2u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = 7u &&
        checkRing0FaultIv 2 2 0x2222 hiVa2 false

    // Phase 4: Remap all 4 VMIDs, invalidate ENG0..3, resume all 4 engines cleanly onto IH ring 0.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    map4Level 1 pt1 va1Base (va1Base + 0x10_0000UL) [| v1Src; v1Ib; v1Rec |]
    map4Level 2 pt2 va2Base (va2Base + 0x10_0000UL) [| v2Src; v2Ib; v2Rec |]
    map4Level 3 pt3 va3Base (va3Base + 0x10_0000UL) [| v3Ib; basePhys + 0x0A_2000UL; v3Rec |]
    map4Level 4 pt4 va4Base (va4Base + 0x10_0000UL) [| v4Rb; v4Ib; v4Wb; v4Rec |]
    for eng in 0 .. 3 do
        set (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_REQ + eng)) (1u <<< (eng + 1))
    let invOk =
        [ 0 .. 3 ] |> List.forall (fun eng -> get (gcOff (Navi22Regs.GCVM_INVALIDATE_ENG0_ACK + eng)) = (1u <<< (eng + 1)))

    mem.Write32(v1Src, 0x1111_F00Du)
    mem.Write32(v2Src, 0x2222_F00Du)
    submitSdma 0 rbSdma0 0x20 (Array.concat [| sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 4 4u va1Base f1W; [| 5u; uint32 fence1; uint32 (fence1 >>> 32); 0xF110u; 6u; 0x1100u |] |])
    submitSdma 1 rbSdma1 0x28 (Array.concat [| sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 4 4u va2Base (va2Base + 0x2000UL); [| 5u; uint32 fence2; uint32 (fence2 >>> 32); 0xF220u; 6u; 0x2200u |] |])
    let v3RecIb = gfxWriteDataMem f3W 0x3333_F00Du
    writeDwords (v3Ib + 0x100UL) v3RecIb
    submitCp (Array.concat [| gfxIb v3RecIb.Length 3 (va3Base + 0x100UL); gfxReleaseMemEop eopGfx 0xE033u |])
    let eopMecVa = va4Base + 0x2100UL
    let eopMecPhys = v4Wb + 0x100UL
    let v4RecIb = gfxWriteDataMem f4W 0x4444_F00Du
    writeDwords (v4Ib + 0x100UL) v4RecIb
    submitMec (Array.concat [| gfxIb v4RecIb.Length 4 (va4Base + 0x1100UL); gfxReleaseMemEop eopMecVa 0xE044u |])

    let recoveryOk =
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) && not dev.CpFaulted && not (dev.HqdFaulted(1, 1, 0)) &&
        mem.Read32 v1Rec = 0x1111_F00Du && mem.Read32 fence1 = 0xF110u &&
        mem.Read32 v2Rec = 0x2222_F00Du && mem.Read32 fence2 = 0xF220u &&
        mem.Read32 v3Rec = 0x3333_F00Du && mem.Read32 eopGfx = 0xE033u &&
        mem.Read32 v4Rec = 0x4444_F00Du && mem.Read32 eopMecPhys = 0xE044u &&
        dev.IhRingPosted 0 = 7L && dev.IhRingPosted 1 = 13L &&
        dev.CpEops = 1L && dev.HqdEops(1, 1, 0) = 1L

    dev.Reset()
    let resetOk =
        dev.IhRingPosted 0 = 0L && dev.IhRingPosted 1 = 0L &&
        dev.IhRingDropped 1 = 0L && not (dev.IhRingOverflow 1) &&
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) && not dev.CpFaulted &&
        not (dev.HqdActive(1, 1, 0))

    check "Navi multi-VMID (SDMA0/SDMA1/GFX10/MEC) retry-fault IH1 overflow/wrap & CRASH_ON_RETRY stress"
        (mecMapped && fillOk && ov1Ok && drainStillOv && ovCleared && wrapFillOk && ov2Ok && wrapDrainOk &&
         latchPreserved && crashTransitionOk && clearedBeforeReturn && returnRetryOk && crashClearOk &&
         invOk && recoveryOk && resetOk)
        $"mec={mecMapped} fill={fillOk} ov1={ov1Ok} dr={drainStillOv}/{ovCleared} wrap={wrapFillOk} ov2={ov2Ok} wdr={wrapDrainOk} lp={latchPreserved} cr={crashTransitionOk} clr={clearedBeforeReturn} ret={returnRetryOk} crClr={crashClearOk} inv={invOk} rec={recoveryOk} rst={resetOk}"

let private testVegaWraparoundRegressions (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let host = TestHost(4 * 1048576)
    let clock = ManualClock()
    let lint = Lint(fun _ -> ())
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let sdma = Sdma4(ctx, gmc, ih)
    let gfx = Gfx9(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); sdma.Reset(); gfx.Reset()

    // 1. Ih4 RPTR_REARM & Post ring-full check across unmasked wrapped RPTR values.
    let ringBase = 0x10_0000UL
    let wbAddr = 0x10_2000UL
    host.W32(wbAddr, 0xCAFE_0000u)
    let cntl = 1u ||| (6u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21) // 256B (8 slots, 7 usable), WB + overflow + RPTR_REARM
    regs.Write(Osssys.IH_RB_WPTR_ADDR_LO, uint32 wbAddr)
    regs.Write(Osssys.IH_RB_WPTR_ADDR_HI, uint32 (wbAddr >>> 32))
    regs.Write(Osssys.IH_RB_BASE, uint32 (ringBase >>> 8))
    regs.Write(Osssys.IH_RB_BASE_HI, uint32 (ringBase >>> 40))
    regs.Write(Osssys.IH_RB_CNTL, cntl)
    for _ in 1 .. 3 do ih.Post(Iv.make IhClient.SDMA0 224 0) // wptr = 96
    host.Vectors.Clear()
    ih.DoorbellRptr(256u + 96u) // unmasked wrapped RPTR equal to wptr mod size
    let noSpuriousRearm = host.Vectors.Count = 0
    ih.DoorbellRptr(256u + 32u) // unmasked wrapped RPTR behind wptr mod size
    let wrappedRearmFires = host.Vectors.Count = 1
    // Set unmasked wrapped RPTR to slot 2 (64 mod 256); wptr is at slot 3 (96).
    // 6 more IVs fill slots 3..7,0 (next = 64 on 7th) -> 7th overflows without overwriting slot 2.
    let slot2Before = host.R32(ringBase + 64UL)
    ih.DoorbellRptr(256u + 64u)
    let postedBefore = ih.Posted
    let droppedBefore = ih.Dropped
    for _ in 1 .. 7 do ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    let ovWptr = regs.Read(Osssys.IH_RB_WPTR)
    let wrappedOverflowOk =
        ih.Posted = postedBefore + 6L &&
        ih.Dropped = droppedBefore + 1L &&
        ovWptr = 33u &&
        host.R32(wbAddr) = 33u &&
        host.R32(ringBase + 64UL) = slot2Before
    // Overflow-clear WB deferral parity with Navi22: IH_RB_CNTL bit 31 clears MMIO bit 0 while leaving WB stale until next post.
    regs.Write(Osssys.IH_RB_CNTL, cntl ||| 0x80000000u)
    regs.Write(Osssys.IH_RB_CNTL, cntl)
    let bit31DeferOk = regs.Read(Osssys.IH_RB_WPTR) = 32u && host.R32(wbAddr) = 33u
    ih.DoorbellRptr(96u) // free space
    ih.Post(Iv.make IhClient.GRBM_CP 181 0) // next post updates WB -> 64
    let bit31PostWbOk = regs.Read(Osssys.IH_RB_WPTR) = 64u && host.R32(wbAddr) = 64u
    // Second overflow cleared via MMIO IH_RB_WPTR write (with unmasked wrapped value + bit 0): WB stays stale until next post.
    for _ in 1 .. 7 do ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    let ov2Ok = regs.Read(Osssys.IH_RB_WPTR) = 65u && host.R32(wbAddr) = 65u
    regs.Write(Osssys.IH_RB_WPTR, 256u + 64u + 1u)
    let mmioDeferOk = regs.Read(Osssys.IH_RB_WPTR) = 320u && host.R32(wbAddr) = 65u
    ih.DoorbellRptr(128u)
    ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    let mmioPostWbOk = regs.Read(Osssys.IH_RB_WPTR) = 96u && host.R32(wbAddr) = 96u
    let wbDeferParityOk = bit31DeferOk && bit31PostWbOk && ov2Ok && mmioDeferOk && mmioPostWbOk

    // 1b. Ih4 wbAddr <> 0UL safety guard: WPTR_WRITEBACK_ENABLE with addr 0 must NOT clobber phys 0.
    host.W32(0UL, 0xCAFE_BABEu)
    regs.Write(Osssys.IH_RB_WPTR_ADDR_LO, 0u)
    regs.Write(Osssys.IH_RB_WPTR_ADDR_HI, 0u)
    let postedZeroWb = ih.Posted
    let droppedZeroWb = ih.Dropped
    ih.DoorbellRptr(96u) // equal to wptr=96; space for 7 posts before overflow
    for _ in 1 .. 8 do ih.Post(Iv.make IhClient.SDMA0 224 0)
    let zeroWbSafe =
        host.R32(0UL) = 0xCAFE_BABEu &&
        ih.Posted = postedZeroWb + 7L &&
        ih.Dropped = droppedZeroWb + 1L &&
        (regs.Read(Osssys.IH_RB_WPTR) &&& 1u) = 1u
    // Restore non-zero wbAddr & clear overflow.
    regs.Write(Osssys.IH_RB_WPTR_ADDR_LO, uint32 wbAddr)
    regs.Write(Osssys.IH_RB_WPTR_ADDR_HI, uint32 (wbAddr >>> 32))
    regs.Write(Osssys.IH_RB_CNTL, cntl ||| 0x80000000u)
    regs.Write(Osssys.IH_RB_CNTL, cntl)

    // 1c. Ih4 RB_SIZE bounds clamping ([4..16]): invalid shifts drop cleanly & suppress RPTR_REARM; boundaries 4 & 16 work.
    let wbSaved = host.R32(wbAddr)
    let mutable badSizeOk = true
    for badShift in [| 0u; 3u; 17u; 30u; 31u |] do
        let badCntl = 1u ||| (badShift <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
        regs.Write(Osssys.IH_RB_CNTL, badCntl)
        let pBefore = ih.Posted
        let dBefore = ih.Dropped
        host.Vectors.Clear()
        ih.Post(Iv.make IhClient.GRBM_CP 181 0)
        ih.DoorbellRptr(regs.Read(Osssys.IH_RB_WPTR) + 32u)
        if ih.Posted <> pBefore || ih.Dropped <> dBefore + 1L || host.Vectors.Count <> 0 || host.R32(wbAddr) <> wbSaved then
            badSizeOk <- false
    // Boundary RB_SIZE = 4 (64B = 2 slots, 1 usable).
    let cntl64 = 1u ||| (4u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    regs.Write(Osssys.IH_RB_CNTL, cntl64)
    regs.Write(Osssys.IH_RB_WPTR, 0u)
    ih.DoorbellRptr(0u)
    host.Vectors.Clear()
    ih.Post(Iv.make IhClient.SDMA0 224 0)
    let b4PostOk = regs.Read(Osssys.IH_RB_WPTR) = 32u && host.R32(wbAddr) = 32u && host.Vectors.Count = 1
    ih.Post(Iv.make IhClient.SDMA0 224 0) // overflows 64B ring
    let b4OvOk = regs.Read(Osssys.IH_RB_WPTR) = 33u && host.R32(wbAddr) = 33u
    host.Vectors.Clear()
    ih.DoorbellRptr(64u + 32u) // wrapped equal -> silent
    let b4Silent = host.Vectors.Count = 0
    ih.DoorbellRptr(64u) // wrapped behind -> rearm
    let b4Rearm = host.Vectors.Count = 1
    // Boundary RB_SIZE = 16 (256 KiB = 0x40000B, fits within 4 MiB TestHost at ringBase 0x10_0000).
    let cntl256k = 1u ||| (16u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    regs.Write(Osssys.IH_RB_CNTL, cntl256k)
    regs.Write(Osssys.IH_RB_WPTR, 0x3FFE0u) // last 32B slot in 256 KiB ring; clears overflow
    ih.DoorbellRptr(0x3FFE0u)
    host.Vectors.Clear()
    ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    let b16WrapOk =
        regs.Read(Osssys.IH_RB_WPTR) = 0u && host.R32(wbAddr) = 0u &&
        host.Vectors.Count = 1 && (host.R32(ringBase + 0x3FFE0UL) &&& 0xFFFFu) = (uint32 IhClient.GRBM_CP ||| (181u <<< 8))
    host.Vectors.Clear()
    ih.DoorbellRptr(0x3FFE0u) // behind 0u -> rearm
    let b16RearmOk = host.Vectors.Count = 1
    let ihBoundsAndWbOk = zeroWbSafe && badSizeOk && b4PostOk && b4OvOk && b4Silent && b4Rearm && b16WrapOk && b16RearmOk

    // 1d. Ih4 ringBase () = 0UL safety guard (parity with Navi22.postIvToRing): drops cleanly without clobbering phys 0.
    regs.Write(Osssys.IH_RB_CNTL, cntl)
    regs.Write(Osssys.IH_RB_WPTR, 0u)
    ih.DoorbellRptr(0u)
    host.W32(0UL, 0xDEAD_BEEFu)
    host.W32(wbAddr, 0xABCD_1234u)
    regs.Write(Osssys.IH_RB_BASE, 0u)
    regs.Write(Osssys.IH_RB_BASE_HI, 0u)
    let postedZeroBase = ih.Posted
    let droppedZeroBase = ih.Dropped
    host.Vectors.Clear()
    ih.Post(Iv.make IhClient.SDMA0 224 0)
    let zeroBaseSafe =
        host.R32(0UL) = 0xDEAD_BEEFu &&
        host.R32(wbAddr) = 0xABCD_1234u &&
        regs.Read(Osssys.IH_RB_WPTR) = 0u &&
        ih.Posted = postedZeroBase &&
        ih.Dropped = droppedZeroBase + 1L &&
        host.Vectors.Count = 0
    regs.Write(Osssys.IH_RB_BASE, uint32 (ringBase >>> 8))
    regs.Write(Osssys.IH_RB_BASE_HI, uint32 (ringBase >>> 40))

    // 2. Sdma4 SDMA0_STATUS_REG IDLE bit with unmasked wrapped rptr (via MINOR_PTR_UPDATE=1).
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, 6u <<< 1) // 256B
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 1u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR, 256u)
    let sdmaIdleWrapped = regs.Read(Sdma0.SDMA0_STATUS_REG) = 0x46DEE567u

    // 2b. Sdma4 RB_SIZE bounds ([4..20] = 64 B .. 4 MiB) and writeRptr addr-0 guard.
    let gartPt = 0x10_3000UL
    let sdmaRb = 0x10_4000UL
    let gfxRb = 0x10_5000UL
    let hqdRb = 0x10_6000UL
    let scratchOut = 0x10_7000UL
    // Map VA 0x0 -> phys 0x0, VA 0x1000..0x4000 -> sdmaRb/gfxRb/hqdRb/scratchOut in both hubs (VMID 0 flat GART).
    host.W64(gartPt + 0UL, 0UL ||| 1UL)
    host.W64(gartPt + 8UL, sdmaRb ||| 1UL)
    host.W64(gartPt + 16UL, gfxRb ||| 1UL)
    host.W64(gartPt + 24UL, hqdRb ||| 1UL)
    host.W64(gartPt + 32UL, scratchOut ||| 1UL)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 4u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    // Load SDMA0 firmware, write a FENCE packet at VA 0x1000, and test invalid RB_SIZE shifts.
    regs.Write(Sdma0.SDMA0_UCODE_DATA, 1u)
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, uint32 (0x1000UL >>> 8))
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)
    host.W32(sdmaRb + 0UL, 5u) // SDMA_OP_FENCE
    host.W32(sdmaRb + 4UL, 0x4000u)
    host.W32(sdmaRb + 8UL, 0u)
    host.W32(sdmaRb + 12UL, 0x5D14_0001u)
    host.W32(scratchOut, 0u)
    host.W32(0UL, 0xCAFE_1234u)
    let mutable sdmaBadSizeOk = true
    for badShift in [| 0u; 3u; 21u; 30u; 31u |] do
        regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, 1u ||| (badShift <<< 1) ||| (1u <<< 12))
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
        clock.Advance(1_000_000L)
        if regs.Read(Sdma0.SDMA0_STATUS_REG) <> 0x46DEE567u || host.R32(scratchOut) <> 0u || sdma.Executed <> 0L then
            sdmaBadSizeOk <- false
    // Valid min RB_SIZE = 4 (64 B) executes FENCE, advances rptr, and leaves phys 0 untouched when wbAddr = 0.
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, 1u ||| (4u <<< 1) ||| (1u <<< 12))
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
    clock.Advance(1_000_000L)
    let sdmaMinSizeAndWb0Ok =
        host.R32(scratchOut) = 0x5D14_0001u &&
        regs.Read(Sdma0.SDMA0_GFX_RB_RPTR) = 16u &&
        host.R32(0UL) = 0xCAFE_1234u &&
        sdma.Executed = 1L
    let sdmaBoundsOk = sdmaBadSizeOk && sdmaMinSizeAndWb0Ok

    // 3. Gfx9 GRBM_STATUS idle with unmasked wrapped CP_HQD_PQ_RPTR.
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2) ||| 0u ||| (0u <<< 8)) // ME=1, pipe=0, queue=0
    regs.Write(Gc.CP_HQD_PQ_CONTROL, 8u) // 512 dwords
    regs.Write(Gc.CP_HQD_PQ_RPTR, 512u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
    regs.Write(Gc.CP_HQD_ACTIVE, 1u)
    let gfxIdleWrapped = regs.Read(Gc.GRBM_STATUS) = 0x00003028u

    // 3b. Gfx9 CP_RB0_CNTL & CP_HQD_PQ_CONTROL bounds ([3..19] = 16 dw .. 4 MiB; guards 2UL <<< 63 = 0 div0).
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, uint32 (0x2000UL >>> 8))
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    let gPkt = writePkt 0x4000UL 0x6F00_0001u
    for i = 0 to gPkt.Length - 1 do host.W32(gfxRb + uint64 (i * 4), gPkt.[i])
    host.W32(scratchOut, 0u)
    let mutable gfxBadSizeOk = true
    for badShift in [| 0u; 2u; 20u; 62u; 63u |] do
        regs.Write(Gc.CP_RB0_CNTL, badShift)
        regs.Write(Gc.CP_RB0_WPTR, 5u)
        clock.Advance(1_000_000L)
        if regs.Read(Gc.GRBM_STATUS) <> 0x00003028u || host.R32(scratchOut) <> 0u then
            gfxBadSizeOk <- false
    // Valid min CP_RB0_CNTL = 3 (16 dwords = 64 B) executes WRITE_DATA.
    regs.Write(Gc.CP_RB0_CNTL, 3u)
    regs.Write(Gc.CP_RB0_WPTR, 5u)
    clock.Advance(1_000_000L)
    let gfxMinSizeOk = host.R32(scratchOut) = 0x6F00_0001u && regs.Read(Gc.CP_RB0_RPTR) = 5u
    // HQD bounds ([3..19]) including 62 & 63.
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2) ||| 0u ||| (0u <<< 8))
    regs.Write(Gc.CP_HQD_ACTIVE, 0u)
    regs.Write(Gc.CP_HQD_VMID, 0u)
    regs.Write(Gc.CP_HQD_PQ_BASE, uint32 (0x3000UL >>> 8))
    regs.Write(Gc.CP_HQD_PQ_BASE_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_RPTR_REPORT_ADDR, 0u)
    regs.Write(Gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI, 0u)
    regs.Write(Gc.CP_MEC_CNTL, 0u)
    let hPkt = writePkt 0x4000UL 0x6F00_0002u
    for i = 0 to hPkt.Length - 1 do host.W32(hqdRb + uint64 (i * 4), hPkt.[i])
    host.W32(scratchOut, 0u)
    let mutable hqdBadSizeOk = true
    for badShift in [| 0u; 2u; 20u; 62u; 63u |] do
        regs.Write(Gc.CP_HQD_ACTIVE, 0u)
        regs.Write(Gc.CP_HQD_PQ_CONTROL, badShift)
        regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
        regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 5u)
        regs.Write(Gc.CP_HQD_ACTIVE, 1u)
        clock.Advance(1_000_000L)
        if regs.Read(Gc.GRBM_STATUS) <> 0x00003028u || host.R32(scratchOut) <> 0u then
            hqdBadSizeOk <- false
    regs.Write(Gc.CP_HQD_ACTIVE, 0u)
    regs.Write(Gc.CP_HQD_PQ_CONTROL, 3u)
    regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 5u)
    regs.Write(Gc.CP_HQD_ACTIVE, 1u)
    clock.Advance(1_000_000L)
    let hqdMinSizeOk = host.R32(scratchOut) = 0x6F00_0002u && regs.Read(Gc.CP_HQD_PQ_RPTR) = 5u
    let gfxBoundsOk = gfxBadSizeOk && gfxMinSizeOk && hqdBadSizeOk && hqdMinSizeOk

    check $"{chipName} Vega IH4/SDMA4/GFX9 wraparound & bounds regressions"
        (noSpuriousRearm && wrappedRearmFires && wrappedOverflowOk && wbDeferParityOk && ihBoundsAndWbOk && zeroBaseSafe && sdmaIdleWrapped && sdmaBoundsOk && gfxIdleWrapped && gfxBoundsOk)
        $"noRearm={noSpuriousRearm} rearm={wrappedRearmFires} ov={wrappedOverflowOk} wbDef={wbDeferParityOk}({bit31DeferOk}/{bit31PostWbOk}/{ov2Ok}/{mmioDeferOk}/{mmioPostWbOk}) ihBnd={ihBoundsAndWbOk}(wb0={zeroWbSafe}/bad={badSizeOk}/b4={b4PostOk}/{b4OvOk}/{b4Silent}/{b4Rearm}/b16={b16WrapOk}/{b16RearmOk}/base0={zeroBaseSafe}) sdma={sdmaIdleWrapped}/{sdmaBoundsOk}({sdmaBadSizeOk}/{sdmaMinSizeAndWb0Ok}) gfx={gfxIdleWrapped}/{gfxBoundsOk}({gfxBadSizeOk}/{gfxMinSizeOk}/{hqdBadSizeOk}/{hqdMinSizeOk})"

let private testNavi22MecRingFetchFaultAndWraparoundStress () =
    let logs = Collections.Generic.List<string>()
    let vectors = Collections.Generic.List<int>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector v = vectors.Add v
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db32 (dwOff: int) (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let map4Level (vmid: int) (ptBase: uint64) (vaBase: uint64) (vaEnd: uint64) (physPages: uint64[]) =
        let pdb2 = ptBase
        let pdb1 = ptBase + 0x1000UL
        let pdb0 = ptBase + 0x2000UL
        let ptb  = ptBase + 0x3000UL
        mem.Write64(pdb2, pdb1 ||| 1UL)
        mem.Write64(pdb1, pdb0 ||| 1UL)
        mem.Write64(pdb0, ptb  ||| 1UL)
        for i = 0 to physPages.Length - 1 do
            mem.Write64(ptb + uint64 i * 8UL, physPages.[i] ||| 1UL)
        let cd = vmid * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
        let ad = vmid * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad)) (uint32 pdb2)
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad)) (uint32 (pdb2 >>> 32))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad)) (uint32 (vaBase >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad)) (uint32 (vaBase >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad)) (uint32 (vaEnd >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad)) (uint32 (vaEnd >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd)) (1u ||| (3u <<< 1))
    let readIv (ringBase: uint64) (slot: int) =
        let a = ringBase + uint64 (slot * 32)
        mem.Read32 a, mem.Read32 (a + 4UL), mem.Read32 (a + 12UL), mem.Read32 (a + 16UL), mem.Read32 (a + 20UL), mem.Read32 (a + 24UL)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let writeRingDwords (ringBase: uint64) (sizeDw: int) (startDw: int) (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do
            let idx = (startDw + i) % sizeDw
            mem.Write32(ringBase + uint64 idx * 4UL, dws.[i])
    let writeRingDwordsSplit (page0: uint64) (page1: uint64) (baseOff: uint64) (sizeDw: int) (startDw: int) (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do
            let idx = (startDw + i) % sizeDw
            let rel = baseOff + uint64 idx * 4UL
            let addr = if rel < 0x1000UL then page0 + rel else page1 + (rel - 0x1000UL)
            mem.Write32(addr, dws.[i])
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let nopDws (totalDw: int) =
        let dws = Array.zeroCreate<uint32> totalDw
        dws.[0] <- pm4 Navi22Regs.PACKET3_NOP (totalDw - 2)
        dws
    let mapQueuePkt pipe queue dbDw mqd =
        [| pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (uint32 pipe <<< 16) ||| (0u <<< 18) ||| (uint32 queue <<< 13)
           (uint32 dbDw <<< 2); uint32 mqd; uint32 (mqd >>> 32); 0u; 0u |]
    let gfxIb pktLen vmid (ibVa: uint64) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
           uint32 ibVa; uint32 (ibVa >>> 32)
           uint32 pktLen ||| (uint32 vmid <<< 24) |]
    let gfxWriteDataMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxReleaseMemEop (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_RELEASE_MEM 5
           0u
           (1u <<< 29) ||| (2u <<< 24)
           uint32 dst; uint32 (dst >>> 32); v; 0u |]
    let sdmaIbCopy vmid ibPhys ibVa slot bytes src dst =
        let off = uint64 (slot * 0x40)
        let dws = [| 1u; bytes - 1u; 0u; uint32 src; uint32 (src >>> 32); uint32 dst; uint32 (dst >>> 32) |]
        writeDwords (ibPhys + off) dws
        let va = ibVa + off
        [| 4u ||| (uint32 vmid <<< 16); uint32 va; uint32 (va >>> 32); uint32 dws.Length; 0u; 0u |]
    let checkRetryIv ringBase slot expectVmid expectPasid (expectVa: uint64) expectWrite expectMore =
        let h, _, p, d0, d1, d2 = readIv ringBase slot
        let dirBit = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
        let otherDir = if expectWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 1u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1 &&& dirBit) <> 0u && (d1 &&& otherDir) = 0u &&
        ((d2 &&& 1u) <> 0u) = expectMore

    // Setup IH ring 0 (1024B) and IH ring 1 (256B = 8 slots, 7 usable, overflow + RPTR_REARM).
    let ring0 = 0x1000_0000UL
    let ring1 = 0x1001_0000UL
    let cntl0 = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    let cntl1 = 1u ||| (6u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    for v in 1 .. 5 do set (ossOff (Navi22Regs.IH_VMID_0_LUT + v)) (uint32 (v * 0x1111))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x44u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    let basePhys = 0x3000_0000UL
    let rbSdma0 = basePhys + 0x00_0000UL
    let rbSdma1 = basePhys + 0x01_0000UL
    let rbGfx   = basePhys + 0x02_0000UL
    let rbKiq   = basePhys + 0x03_0000UL
    let mqd4    = basePhys + 0x03_1000UL
    let mqd5    = basePhys + 0x03_2000UL
    let pt1     = basePhys + 0x04_0000UL
    let pt2     = basePhys + 0x05_0000UL
    let pt3     = basePhys + 0x06_0000UL
    let pt4     = basePhys + 0x07_0000UL
    let pt5     = basePhys + 0x08_0000UL
    let v1Src   = basePhys + 0x09_0000UL
    let v1Ib    = basePhys + 0x09_1000UL
    let v2Src   = basePhys + 0x0A_0000UL
    let v2Ib    = basePhys + 0x0A_1000UL
    let v3Ib    = basePhys + 0x0B_0000UL
    let v4Rb0   = basePhys + 0x0C_0000UL
    let v4Rb1   = basePhys + 0x0C_1000UL
    let v4Wb    = basePhys + 0x0C_2000UL

    let va1Base = 0x0001_0000_0000UL
    let va2Base = 0x0002_0000_0000UL
    let va3Base = 0x0003_0000_0000UL
    let va4Base = 0x0004_0000_0000UL
    let va5Base = 0x0005_0000_0000UL
    map4Level 1 pt1 va1Base (va1Base + 0x10_0000UL) [| v1Src; v1Ib |]
    map4Level 2 pt2 va2Base (va2Base + 0x10_0000UL) [| v2Src; v2Ib |]
    map4Level 3 pt3 va3Base (va3Base + 0x10_0000UL) [| v3Ib |]
    // VMID 4: map page 0 (v4Rb0) only; leave page 1 (va4Base + 0x1000) unmapped for straddling ring-fetch fault.
    map4Level 4 pt4 va4Base (va4Base + 0x10_0000UL) [| v4Rb0 |]
    // VMID 5: valid table range but zero mapped pages so queue 1.2.0 ring fetch faults immediately at va5Base.
    map4Level 5 pt5 va5Base (va5Base + 0x10_0000UL) [||]

    // Setup SDMA0 and SDMA1 (256B rings) and verify SDMA0_STATUS_REG idle with unmasked wrapped rptr.
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let setupSdma inst rbBase dbDw =
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbBase >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbBase >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (6u <<< 1)) // 256B
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
    setupSdma 0 rbSdma0 0x20
    setupSdma 1 rbSdma1 0x28

    let mutable sdmaStatusWrapOk = true
    for inst in 0 .. 1 do
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR) 256u // wrapped equal to wptr=0 mod 256
        let idleWrapped = get (sdmaOff inst Navi22Regs.SDMA0_STATUS_REG) = 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR) (256u + 32u) // wrapped non-equal mod 256
        let busyWrapped = get (sdmaOff inst Navi22Regs.SDMA0_STATUS_REG) = 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR) 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 0u
        let idleReset = get (sdmaOff inst Navi22Regs.SDMA0_STATUS_REG) = 1u
        if not (idleWrapped && busyWrapped && idleReset) then sdmaStatusWrapOk <- false

    // Setup GFX10 CP ring 0 (db 0x30).
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (rbGfx >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (rbGfx >>> 40))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // 1024 dwords
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x30u <<< 2))
    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    // Setup KIQ (ME=1, pipe=0, queue=0, db 0x50) with a 32-dword ring (CP_HQD_PQ_CONTROL = 4).
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) ((1u <<< 5) ||| (0u <<< 3) ||| 0u ||| 0x80u)
    set (gcOff (Navi22Regs.CP_ME1_PIPE0_INT_CNTL + 1)) (1u <<< 26)
    set (gcOff (Navi22Regs.CP_ME1_PIPE0_INT_CNTL + 2)) (1u <<< 26)
    set (gcOff Navi22Regs.CP_MEC_CNTL) (1u <<< 28) // unhalt MEC1
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (rbKiq >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (rbKiq >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 4u // 32 dwords
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x50u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    // Phase 1: Unmasked wrapped CP_HQD_PQ_RPTR on KIQ must NOT make kiqPending() true.
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 32u // wrapped == wptr (0 mod 32)
    logs.Clear()
    db64 0x77 1UL // unrouted doorbell: must be reported immediately, not queued behind kiqPending()
    let kiqIdleWrappedOk = logs |> Seq.exists (fun m -> m.Contains("BAR2 write 0x1dc"))

    // Advance KIQ to slot 28 via NOP, set unmasked wrapped RPTR = 32 + 28, verify still idle,
    // then map compute queues 1.1.0 (VMID 4, 64-dw straddling ring) and 1.2.0 (VMID 5, unmapped ring)
    // using MAP_QUEUES packets wrapping across KIQ slot 31 -> 0!
    writeRingDwords rbKiq 32 0 (nopDws 28)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    db64 0x50 28UL
    let kiqAt28 = dev.HqdRptr(1, 0, 0) = 28UL
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) (32u + 28u) // unmasked wrapped equal to wptr mod 32
    logs.Clear()
    db64 0x78 1UL // distinct unrouted doorbell dword
    let kiqIdleWrapped28Ok = logs |> Seq.exists (fun m -> m.Contains("BAR2 write 0x1e0"))

    let writeMqdField (mqdBase: uint64) (dwOff: int) (v: uint32) = mem.Write32(mqdBase + uint64 dwOff * 4UL, v)
    let rb4Va = va4Base + 0xF00UL // 128 dwords = 512 bytes (256B-aligned): [0..63] in mapped va4Base, [64..127] in va4Base+0x1000
    writeMqdField mqd4 128 (uint32 mqd4)
    writeMqdField mqd4 129 (uint32 (mqd4 >>> 32))
    writeMqdField mqd4 131 4u
    writeMqdField mqd4 136 (uint32 (rb4Va >>> 8))
    writeMqdField mqd4 137 (uint32 (rb4Va >>> 40))
    writeMqdField mqd4 145 6u // 128 dwords

    writeMqdField mqd5 128 (uint32 mqd5)
    writeMqdField mqd5 129 (uint32 (mqd5 >>> 32))
    writeMqdField mqd5 131 5u
    writeMqdField mqd5 136 (uint32 (va5Base >>> 8))
    writeMqdField mqd5 137 (uint32 (va5Base >>> 40))
    writeMqdField mqd5 145 4u // 32 dwords

    // Double-wrapped wptr (64 + 3 = 67) wraps MAP_QUEUES across KIQ slots 28..31, 0..2.
    writeRingDwords rbKiq 32 28 (mapQueuePkt 1 0 0x54 mqd4)
    db64 0x50 67UL
    let q4Mapped = dev.HqdActive(1, 1, 0) && dev.HqdRptr(1, 0, 0) = 3UL
    // Map queue 1.2.0 via unmasked wrapped RPTR = 32 + 3 -> wptr = 32 + 10.
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) (32u + 3u)
    writeRingDwords rbKiq 32 3 (mapQueuePkt 2 0 0x58 mqd5)
    db64 0x50 (32UL + 10UL)
    let q5Mapped = dev.HqdActive(1, 2, 0) && dev.HqdRptr(1, 0, 0) = 10UL
    let kiqOk = kiqIdleWrappedOk && kiqAt28 && kiqIdleWrapped28Ok && q4Mapped && q5Mapped

    // Phase 2: MEC/HQD ring-fetch VM faults (direct, page-straddling, and wrapped second segment).
    // 2a: Direct ring-fetch fault on queue 1.2.0 (VMID 5, unmapped va5Base).
    db64 0x58 4UL
    let rfDirectOk =
        dev.HqdFaulted(1, 2, 0) && not (dev.HqdBlocked(1, 2, 0)) &&
        dev.HqdRptr(1, 2, 0) = 0UL && dev.IhRingPosted 1 = 1L &&
        checkRetryIv ring1 0 5 0x5555 va5Base false false

    // 2b: Page-straddling ring-fetch fault on queue 1.1.0 (VMID 4):
    // execute 60-dw NOP in mapped v4Rb0, then kick [60..67] straddling into unmapped va4Base+0x1000.
    writeRingDwordsSplit v4Rb0 v4Rb1 0xF00UL 128 0 (nopDws 60)
    db64 0x54 60UL
    let q4PreStraddleOk = not (dev.HqdFaulted(1, 1, 0)) && dev.HqdRptr(1, 1, 0) = 60UL
    db64 0x54 68UL
    let rfStraddleOk =
        dev.HqdFaulted(1, 1, 0) && not (dev.HqdBlocked(1, 1, 0)) &&
        dev.HqdRptr(1, 1, 0) = 60UL && dev.IhRingPosted 1 = 2L &&
        checkRetryIv ring1 1 4 0x4444 (va4Base + 0x1000UL) false true

    // 2c: Wrapped second-segment ring-fetch fault on queue 1.1.0 (VMID 4):
    // map v4Rb1, invalidate ENG0, advance rptr to 124 (inside v4Rb1), then unmap v4Rb0 and kick wrap [124..127, 0..5].
    map4Level 4 pt4 va4Base (va4Base + 0x10_0000UL) [| v4Rb0; v4Rb1 |]
    set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< 4)
    writeRingDwordsSplit v4Rb0 v4Rb1 0xF00UL 128 60 (nopDws 64)
    db64 0x54 124UL
    let q4At60 = not (dev.HqdFaulted(1, 1, 0)) && dev.HqdRptr(1, 1, 0) = 124UL
    mem.Write64(pt4 + 0x3000UL, 0UL) // unmap page 0 (va4Base)
    set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< 4)
    db64 0x54 (128UL + 6UL) // wrapped wptr: firstDw=4 from mapped v4Rb1, second segment from unmapped va4Base
    let rfWrapOk =
        dev.HqdFaulted(1, 1, 0) && not (dev.HqdBlocked(1, 1, 0)) &&
        dev.HqdRptr(1, 1, 0) = 124UL && dev.IhRingPosted 1 = 3L &&
        checkRetryIv ring1 2 4 0x4444 va4Base false true

    // Remap page 0 + page 2 (v4Wb), wrap a NOP(4) + RELEASE_MEM(7) across [124..127, 0..6], resume.
    map4Level 4 pt4 va4Base (va4Base + 0x10_0000UL) [| v4Rb0; v4Rb1; v4Wb |]
    set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< 4)
    writeRingDwordsSplit v4Rb0 v4Rb1 0xF00UL 128 124 (Array.concat [| nopDws 4; gfxReleaseMemEop (va4Base + 0x2000UL) 0xE044u |])
    // Ensure wptr is 7 (slots 124..127 + 0..6 = 11 dwords) and resume queue 1.1.0.
    db64 0x54 7UL
    let rfRecoverOk =
        not (dev.HqdFaulted(1, 1, 0)) && dev.HqdRptr(1, 1, 0) = 7UL &&
        dev.HqdEops(1, 1, 0) = 1L && mem.Read32 v4Wb = 0xE044u

    // Phase 3: Unmasked wrapped CP_HQD_PQ_RPTR on active compute queue 1.1.0.
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 1 0)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) (128u + 7u) // 135u, equal to wptr=7 mod 128
    let hqdRptrReadbackOk = get (gcOff Navi22Regs.CP_HQD_PQ_RPTR) = 135u && dev.HqdRptr(1, 1, 0) = 135UL
    let execBeforeNoop = dev.HqdExecuted(1, 1, 0)
    db64 0x54 (128UL + 7UL)
    let hqdNoSpuriousExec = dev.HqdExecuted(1, 1, 0) = execBeforeNoop && dev.HqdEops(1, 1, 0) = 1L
    writeRingDwordsSplit v4Rb0 v4Rb1 0xF00UL 128 7 (gfxReleaseMemEop (va4Base + 0x2004UL) 0xE045u)
    db64 0x54 (256UL + 14UL) // double-wrapped wptr
    let hqdWrapExecOk =
        not (dev.HqdFaulted(1, 1, 0)) && dev.HqdRptr(1, 1, 0) = 14UL &&
        dev.HqdEops(1, 1, 0) = 2L && mem.Read32 (v4Wb + 4UL) = 0xE045u
    let hqdWrapOk = hqdRptrReadbackOk && hqdNoSpuriousExec && hqdWrapExecOk

    // Phase 4: Fill IH ring 1 across SDMA0/SDMA1/GFX10/MEC, overflow, clear via IH_RB_WPTR_RING1 MMIO write
    // (including unmasked wrapped WPTR write), wrap around, overflow a 2nd time, and clear again via MMIO.
    let sdmaWps = [| 0UL; 0UL |]
    let mutable cpWp = 0UL
    let submitSdma inst rb dbDw (dws: uint32[]) =
        writeDwords (rb + (sdmaWps.[inst] % 256UL)) dws
        sdmaWps.[inst] <- sdmaWps.[inst] + uint64 (dws.Length * 4)
        db64 dbDw sdmaWps.[inst]
    let submitCp (dws: uint32[]) =
        writeDwords (rbGfx + (cpWp % 1024UL) * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        db64 0x30 cpWp

    let f1W = va1Base + 0x3000UL
    let f2R = va2Base + 0x3000UL
    let f3W = va3Base + 0x3000UL
    let f1R = va1Base + 0x4000UL
    let f2W = va2Base + 0x4000UL
    let f3R = va3Base + 0x4000UL
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 0 4u va1Base f1W) // slot 3
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 0 4u f2R va2Base) // slot 4
    let v3IbW = gfxWriteDataMem f3W 0x3333_1301u
    writeDwords v3Ib v3IbW
    submitCp (gfxIb v3IbW.Length 3 va3Base)                                            // slot 5
    db64 0x58 8UL                                                                      // slot 6 (MEC ring-fetch fault)
    let fillOk =
        dev.IhRingPosted 1 = 7L && dev.IhRingDropped 1 = 0L && not (dev.IhRingOverflow 1) &&
        dev.IhRingWptr 1 = 224u &&
        checkRetryIv ring1 3 1 0x1111 f1W true true &&
        checkRetryIv ring1 4 2 0x2222 f2R false true &&
        checkRetryIv ring1 5 3 0x3333 f3W true true &&
        checkRetryIv ring1 6 5 0x5555 va5Base false true

    // Overflow IH ring 1 with 2 more faults (next = 0 = rptr).
    db64 0x58 12UL
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 1 4u f1R va1Base)
    let ov1Ok =
        dev.IhRingOverflow 1 && get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 225u &&
        dev.IhRingPosted 1 = 7L && dev.IhRingDropped 1 = 2L

    // Partial drain (rptr = 128), then clear overflow via MMIO write to IH_RB_WPTR_RING1 with an unmasked wrapped value!
    vectors.Clear()
    db32 0x44 128u
    let drainStillOv = dev.IhRingRptr 1 = 128u && dev.IhRingOverflow 1 && vectors.Count = 1
    set (ossOff Navi22Regs.IH_RB_WPTR_RING1) (256u + 224u)
    let wptrMmioClearOk =
        not (dev.IhRingOverflow 1) &&
        (get (ossOff Navi22Regs.IH_RB_WPTR_RING1) &&& 1u) = 0u &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 480u
    vectors.Clear()
    db32 0x44 (256u + 224u) // wrapped RPTR equal to wrapped WPTR mod 256 -> must NOT re-raise
    let noSpuriousRearmWrapped = vectors.Count = 0
    db32 0x44 (256u + 128u) // wrapped RPTR behind wrapped WPTR mod 256 -> must re-raise
    let wrappedRearmFires = vectors.Count = 1

    // Wraparound fill: slots 7 -> 0 -> 1 -> 2 (normalizing wptr from 480 -> 0 -> 32 -> 64 -> 96).
    db64 0x58 16UL                                                                     // slot 7 (480 -> 0)
    submitSdma 0 rbSdma0 0x20 (sdmaIbCopy 1 v1Ib (va1Base + 0x1000UL) 2 4u f1R va1Base) // slot 0 (0 -> 32)
    submitSdma 1 rbSdma1 0x28 (sdmaIbCopy 2 v2Ib (va2Base + 0x1000UL) 1 4u va2Base f2W) // slot 1 (32 -> 64)
    submitCp (gfxIb 4 3 f3R)                                                           // slot 2 (64 -> 96)
    let wrapFillOk =
        dev.IhRingPosted 1 = 11L && dev.IhRingDropped 1 = 2L &&
        not (dev.IhRingOverflow 1) && dev.IhRingWptr 1 = 96u &&
        checkRetryIv ring1 7 5 0x5555 va5Base false true &&
        checkRetryIv ring1 0 1 0x1111 f1R false true &&
        checkRetryIv ring1 1 2 0x2222 f2W true true &&
        checkRetryIv ring1 2 3 0x3333 f3R false true

    // Second overflow across wraparound (next = 128 = rptr mod 256), cleared via masked IH_RB_WPTR_RING1 MMIO write.
    db64 0x58 20UL
    let ov2Ok =
        dev.IhRingOverflow 1 && get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 97u &&
        dev.IhRingPosted 1 = 11L && dev.IhRingDropped 1 = 3L
    set (ossOff Navi22Regs.IH_RB_WPTR_RING1) 96u
    vectors.Clear()
    db32 0x44 (512u + 96u) // triple-wrapped drain equal to wptr mod 256
    let ov2ClearedOk =
        not (dev.IhRingOverflow 1) && get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 96u &&
        vectors.Count = 0

    dev.Reset()
    let resetOk =
        dev.IhRingPosted 1 = 0L && dev.IhRingDropped 1 = 0L && not (dev.IhRingOverflow 1) &&
        not (dev.HqdActive(1, 1, 0)) && not (dev.HqdActive(1, 2, 0)) &&
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) && not dev.CpFaulted

    check "Navi MEC/HQD ring-fetch faults, unmasked CP_HQD_PQ_RPTR/SDMA wrap & IH1 WPTR MMIO clear stress"
        (sdmaStatusWrapOk && kiqOk && rfDirectOk && q4PreStraddleOk && rfStraddleOk &&
         q4At60 && rfWrapOk && rfRecoverOk && hqdWrapOk && fillOk && ov1Ok && drainStillOv &&
         wptrMmioClearOk && noSpuriousRearmWrapped && wrappedRearmFires && wrapFillOk &&
         ov2Ok && ov2ClearedOk && resetOk)
        $"sdma={sdmaStatusWrapOk} kiq={kiqOk}({kiqIdleWrappedOk}/{kiqAt28}/{kiqIdleWrapped28Ok}/{q4Mapped}/{q5Mapped}) rfDir={rfDirectOk} preStr={q4PreStraddleOk} rfStr={rfStraddleOk} at60={q4At60} rfWrap={rfWrapOk} rfRec={rfRecoverOk} hqd={hqdWrapOk}({hqdRptrReadbackOk}/{hqdNoSpuriousExec}/{hqdWrapExecOk}) fill={fillOk} ov1={ov1Ok} dr={drainStillOv} clr={wptrMmioClearOk} noRe={noSpuriousRearmWrapped} re={wrappedRearmFires} wf={wrapFillOk} ov2={ov2Ok} clr2={ov2ClearedOk} rst={resetOk}"

let private testNavi22CpAndSdmaRingFetchFaultAndPollStress () =
    let host, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let nopDws (totalDw: int) =
        let dws = Array.zeroCreate<uint32> totalDw
        dws.[0] <- pm4 Navi22Regs.PACKET3_NOP (totalDw - 2)
        dws
    let gfxWriteDataMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxReleaseMemEop (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_RELEASE_MEM 5
           0u
           (1u <<< 29) ||| (2u <<< 24)
           uint32 dst; uint32 (dst >>> 32); v; 0u |]
    let writeRingDwordsSplit (page0: uint64) (page1: uint64) (baseOff: uint64) (sizeDw: int) (startDw: int) (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do
            let idx = (startDw + i) % sizeDw
            let rel = baseOff + uint64 idx * 4UL
            let addr = if rel < 0x1000UL then page0 + rel else page1 + (rel - 0x1000UL)
            mem.Write32(addr, dws.[i])
    let checkRetryIv ringBase slot expectVmid expectPasid (expectVa: uint64) expectMore =
        let h, _, p, d0, d1, d2 = readIv ringBase slot
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 1u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ) <> 0u &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE) = 0u &&
        ((d2 &&& 1u) <> 0u) = expectMore
    let clearFault () = set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let invEng0 vmid = set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< vmid)

    // IH ring 0 (1024B) + IH ring 1 (1024B = 32 slots, 31 usable, retry mode).
    let ring0 = 0x1100_0000UL
    let ring1 = 0x1101_0000UL
    let cntl = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    for v in 1 .. 4 do set (ossOff (Navi22Regs.IH_VMID_0_LUT + v)) (uint32 (v * 0x1111))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl
    clearFault ()
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    let basePhys = 0x3200_0000UL
    let pt1 = basePhys + 0x00_0000UL
    let pt2 = basePhys + 0x01_0000UL
    let pt3 = basePhys + 0x02_0000UL
    let pt4 = basePhys + 0x03_0000UL
    let p1Rb0 = basePhys + 0x04_0000UL
    let p1Rb1 = basePhys + 0x04_1000UL
    let p1Wb  = basePhys + 0x04_2000UL
    let p1Poll = basePhys + 0x04_3000UL
    let p2Rb0 = basePhys + 0x05_0000UL
    let p2Rb1 = basePhys + 0x05_1000UL
    let p2Wb  = basePhys + 0x05_2000UL
    let p2Poll = basePhys + 0x05_3000UL
    let p3Rb0 = basePhys + 0x06_0000UL
    let p3Rb1 = basePhys + 0x06_1000UL
    let p3Wb  = basePhys + 0x06_2000UL
    let p3Poll = basePhys + 0x06_3000UL
    let p1Poll2 = basePhys + 0x04_4000UL
    let p2Poll2 = basePhys + 0x05_4000UL
    let p3Poll2 = basePhys + 0x06_4000UL

    let va1 = 0x0001_0000_0000UL
    let va2 = 0x0002_0000_0000UL
    let va3 = 0x0003_0000_0000UL
    let va4 = 0x0004_0000_0000UL
    let mutable ivIdx = 0

    // ---- Part 1: GFX10 CP ring 0 (VMID 4 direct fault, VMID 3 straddle/wrap/WPTR_POLL_ADDR).
    map4Level 4 pt4 va4 (va4 + 0x10_0000UL) [||]
    map4Level 3 pt3 va3 (va3 + 0x10_0000UL) [| p3Rb0 |] // page 1 intentionally unmapped

    set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x30u <<< 2))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 6u // 128 dwords = 512 bytes
    set (gcOff Navi22Regs.CP_RB_VMID) 4u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (va4 >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (va4 >>> 40))
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    // 1a: Direct ring-fetch fault on VMID 4 (unmapped va4).
    db64 0x30 4UL
    let cpDirOk =
        dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 0UL &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx 4 0x4444 va4 false
    ivIdx <- ivIdx + 1

    // 1b: Page-straddling 128-dword ring on VMID 3 at va3 + 0xF00 (first 64 dw mapped, last 64 dw unmapped).
    let cpRbVa = va3 + 0xF00UL
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_RB_VMID) 3u
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRbVa >>> 40))
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRbVa >>> 8))
    set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 0 (nopDws 60)
    clearFault ()
    db64 0x30 60UL
    let cpPreStraddleOk = not dev.CpFaulted && dev.CpRptr = 60UL
    db64 0x30 68UL
    let cpStraddleOk =
        dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 60UL &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx 3 0x3333 (va3 + 0x1000UL) false
    ivIdx <- ivIdx + 1

    // 1c: Wrapped second-segment ring-fetch fault on CP ring 0.
    map4Level 3 pt3 va3 (va3 + 0x10_0000UL) [| p3Rb0; p3Rb1 |]
    invEng0 3
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 60 (nopDws 64)
    db64 0x30 124UL
    let cpAt124Ok = not dev.CpFaulted && dev.CpRptr = 124UL
    mem.Write64(pt3 + 0x3000UL, 0UL) // unmap page 0 (va3)
    invEng0 3
    clearFault ()
    db64 0x30 (128UL + 6UL) // firstDw=4 in mapped page 1, second segment faults at va3
    let cpWrapFaultOk =
        dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 124UL &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx 3 0x3333 va3 false
    ivIdx <- ivIdx + 1

    // Remap page 0 + page 2 (wb) + page 3 (poll) and wrap NOP(4) + RELEASE_MEM(EOP).
    map4Level 3 pt3 va3 (va3 + 0x10_0000UL) [| p3Rb0; p3Rb1; p3Wb; p3Poll |]
    invEng0 3
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 124 (Array.concat [| nopDws 4; gfxReleaseMemEop (va3 + 0x2000UL) 0xC033u |])
    db64 0x30 7UL
    let cpRecoverOk =
        not dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 7UL &&
        dev.CpEops = 1L && mem.Read32 p3Wb = 0xC033u

    // 1d: CP_RB_WPTR_POLL_ADDR initial poll, PollCp update, doorbell non-clobber, unmapped poll fault & resume.
    let cpPollVa = va3 + 0x3000UL
    let cpBadPollVa = va3 + 0x4000UL
    let cpPkt1 = gfxWriteDataMem (va3 + 0x2004UL) 0xC034u
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 7 cpPkt1
    mem.Write64(p3Poll, uint64 (7 + cpPkt1.Length))
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpPollVa)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpPollVa >>> 32))
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let cpPollInitOk =
        not dev.CpFaulted && dev.CpRptr = 12UL && mem.Read32 (p3Wb + 4UL) = 0xC034u

    let cpPkt2 = gfxWriteDataMem (va3 + 0x2008UL) 0xC035u
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 12 cpPkt2
    mem.Write64(p3Poll, 17UL)
    dev.PollCp()
    let cpPollUpdateOk =
        not dev.CpFaulted && dev.CpRptr = 17UL && mem.Read32 (p3Wb + 8UL) = 0xC035u

    let cpPkt3 = gfxWriteDataMem (va3 + 0x200CUL) 0xC036u
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 17 cpPkt3
    db64 0x30 22UL
    dev.PollCp() // stale poll slot (17) must NOT clobber wptr=22
    let cpPollNoClobberOk =
        not dev.CpFaulted && dev.CpWptr = 22UL && dev.CpRptr = 22UL && mem.Read32 (p3Wb + 12UL) = 0xC036u

    clearFault ()
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpBadPollVa)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpBadPollVa >>> 32))
    dev.PollCp()
    let cpPollFaultOk =
        dev.CpFaulted && not dev.CpBlocked &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx 3 0x3333 cpBadPollVa false
    ivIdx <- ivIdx + 1

    map4Level 3 pt3 va3 (va3 + 0x10_0000UL) [| p3Rb0; p3Rb1; p3Wb; p3Poll; p3Poll2 |]
    invEng0 3
    let cpPkt4 = gfxWriteDataMem (va3 + 0x2010UL) 0xC037u
    writeRingDwordsSplit p3Rb0 p3Rb1 0xF00UL 128 22 cpPkt4
    mem.Write64(p3Poll2, 27UL)
    dev.PollCp()
    let cpPollResumeOk =
        not dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 27UL && mem.Read32 (p3Wb + 16UL) = 0xC037u

    // ---- Part 2: SDMA0 (VMID 1, F32_POLL_ENABLE=2) and SDMA1 (VMID 2, ENABLE=1).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let testSdma inst vmid pasid pt va rb0 rb1 wb pollP0 pollP1 dbDw pollCntlEnable =
        // 2a: Direct unmapped ring-fetch fault on va (zero mapped pages).
        map4Level vmid pt va (va + 0x10_0000UL) [||]
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (va >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (va >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (7u <<< 1) ||| (uint32 vmid <<< 24)) // 512B
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
        clearFault ()
        db64 dbDw 16UL
        let dirOk =
            dev.SdmaFaulted inst && not (dev.SdmaBlocked inst) && dev.SdmaRptr inst = 0UL &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx vmid pasid va false
        ivIdx <- ivIdx + 1

        // 2b: Page-straddling 512B ring at va + 0xF00 (first 256B mapped, last 256B unmapped).
        map4Level vmid pt va (va + 0x10_0000UL) [| rb0 |]
        invEng0 vmid
        let rbVa = va + 0xF00UL
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) (7u <<< 1 ||| (uint32 vmid <<< 24))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbVa >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbVa >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) ((1u <<< 0) ||| (7u <<< 1) ||| (uint32 vmid <<< 24))
        // 60 NOP dwords = 240 bytes in mapped page 0.
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 0 (Array.zeroCreate<uint32> 60)
        clearFault ()
        db64 dbDw 240UL
        let preStraddleOk = not (dev.SdmaFaulted inst) && dev.SdmaRptr inst = 240UL
        // Kick wptr=272 bytes -> straddles into unmapped va + 0x1000.
        db64 dbDw 272UL
        let straddleOk =
            dev.SdmaFaulted inst && not (dev.SdmaBlocked inst) && dev.SdmaRptr inst = 240UL &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx vmid pasid (va + 0x1000UL) false
        ivIdx <- ivIdx + 1

        // 2c: Wrapped second-segment ring-fetch fault (including clearing a prior Blocked state).
        map4Level vmid pt va (va + 0x10_0000UL) [| rb0; rb1; wb; pollP0 |]
        invEng0 vmid
        // Fill bytes [240..496) with NOPs (64 dwords = 256 bytes).
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 60 (Array.zeroCreate<uint32> 64)
        db64 dbDw 496UL
        let at496Ok = not (dev.SdmaFaulted inst) && dev.SdmaRptr inst = 496UL
        mem.Write64(pt + 0x3000UL, 0UL) // unmap page 0 (va)
        invEng0 vmid
        clearFault ()
        db64 dbDw (512UL + 24UL) // firstDw=4 from mapped rb1, second segment faults at va
        let wrapFaultOk =
            dev.SdmaFaulted inst && not (dev.SdmaBlocked inst) && dev.SdmaRptr inst = 496UL &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx vmid pasid va false
        ivIdx <- ivIdx + 1

        // Remap page 0, wrap 4 NOP dwords [496..512) + TRAP(8 bytes) [0..8).
        map4Level vmid pt va (va + 0x10_0000UL) [| rb0; rb1; wb; pollP0 |]
        invEng0 vmid
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 124 [| 0u; 0u; 0u; 0u; 6u; 0x5A00_0001u + uint32 inst |]
        db64 dbDw 8UL
        let recoverOk =
            not (dev.SdmaFaulted inst) && not (dev.SdmaBlocked inst) &&
            dev.SdmaRptr inst = 8UL && dev.SdmaTraps inst = 1L

        // 2d: SDMA0_GFX_RB_WPTR_POLL_ADDR gating (POLL_CNTL=0 ignored) and active polling / fault / resume.
        let pollVa = va + 0x3000UL
        let badPollVa = va + 0x4000UL
        clearFault ()
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 badPollVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (badPollVa >>> 32))
        dev.PollSdma inst
        let pollDisabledOk = not (dev.SdmaFaulted inst) && dev.IhRingPosted 1 = int64 ivIdx

        // Enable polling with valid pollVa holding TRAP #2 (wptr = 16).
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 2 [| 6u; 0x5A00_0002u |]
        mem.Write64(pollP0, 16UL)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 pollVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (pollVa >>> 32))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) pollCntlEnable
        dev.PollSdma inst
        let pollExecOk = not (dev.SdmaFaulted inst) && dev.SdmaRptr inst = 16UL && dev.SdmaTraps inst = 2L

        // Doorbell write with stale poll slot (16) must NOT clobber wptr=24.
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 4 [| 6u; 0x5A00_0003u |]
        db64 dbDw 24UL
        dev.PollSdma inst
        let pollNoClobberOk =
            not (dev.SdmaFaulted inst) && dev.SdmaWptr inst = 24UL &&
            dev.SdmaRptr inst = 24UL && dev.SdmaTraps inst = 3L

        // Switch POLL_ADDR to unmapped badPollVa -> PollSdma faults cleanly.
        clearFault ()
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 badPollVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (badPollVa >>> 32))
        dev.PollSdma inst
        let pollFaultOk =
            dev.SdmaFaulted inst && not (dev.SdmaBlocked inst) &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) && checkRetryIv ring1 ivIdx vmid pasid badPollVa false
        ivIdx <- ivIdx + 1

        // Remap badPollVa holding TRAP #4 (wptr = 32), invalidate, and resume cleanly.
        map4Level vmid pt va (va + 0x10_0000UL) [| rb0; rb1; wb; pollP0; pollP1 |]
        invEng0 vmid
        writeRingDwordsSplit rb0 rb1 0xF00UL 128 6 [| 6u; 0x5A00_0004u |]
        mem.Write64(pollP1, 32UL)
        dev.PollSdma inst
        let pollResumeOk =
            not (dev.SdmaFaulted inst) && not (dev.SdmaBlocked inst) &&
            dev.SdmaRptr inst = 32UL && dev.SdmaTraps inst = 4L

        dirOk && preStraddleOk && straddleOk && at496Ok && wrapFaultOk && recoverOk &&
        pollDisabledOk && pollExecOk && pollNoClobberOk && pollFaultOk && pollResumeOk

    let sdma0Ok = testSdma 0 1 0x1111 pt1 va1 p1Rb0 p1Rb1 p1Wb p1Poll p1Poll2 0x20 2u // F32_POLL_ENABLE
    let sdma1Ok = testSdma 1 2 0x2222 pt2 va2 p2Rb0 p2Rb1 p2Wb p2Poll p2Poll2 0x28 1u // ENABLE

    dev.Reset()
    let resetOk =
        not dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 0UL &&
        not (dev.SdmaFaulted 0) && not (dev.SdmaBlocked 0) && dev.SdmaRptr 0 = 0UL &&
        not (dev.SdmaFaulted 1) && not (dev.SdmaBlocked 1) && dev.SdmaRptr 1 = 0UL &&
        dev.IhRingPosted 1 = 0L

    let cold = Navi22(TestHost(0), None, ReadOnlyMemory<byte>.Empty)
    let coldOk = not cold.IhEnabled && not cold.CpFaulted && not (cold.SdmaFaulted 0) && not (cold.SdmaFaulted 1)

    check "Navi CP ring-0 & SDMA0/1 ring-fetch faults, wrap second-segment & WPTR_POLL_ADDR stress"
        (cpDirOk && cpPreStraddleOk && cpStraddleOk && cpAt124Ok && cpWrapFaultOk && cpRecoverOk &&
         cpPollInitOk && cpPollUpdateOk && cpPollNoClobberOk && cpPollFaultOk && cpPollResumeOk &&
         sdma0Ok && sdma1Ok && resetOk && coldOk)
        $"cp={cpDirOk}/{cpPreStraddleOk}/{cpStraddleOk}/{cpAt124Ok}/{cpWrapFaultOk}/{cpRecoverOk} cpPoll={cpPollInitOk}/{cpPollUpdateOk}/{cpPollNoClobberOk}/{cpPollFaultOk}/{cpPollResumeOk} sdma0={sdma0Ok} sdma1={sdma1Ok} rst={resetOk} cold={coldOk}"

let private testNavi22IhWptrParityAndBounds () =
    let host, dev, mem, _, _, ossOff, get, set, db32, _, _, readIv, _ = makeNavi22TestEnv ()
    let ring0 = 0x1200_0000UL
    let ring1 = 0x1201_0000UL
    let ring2 = 0x1202_0000UL
    let wb0 = 0x1203_0000UL
    mem.Write32(wb0, 0xCAFE_0000u)

    // 256B rings (8 slots, 7 usable), WB bit set on all 3 to verify only ring 0 writes wb0.
    let cntlWb = 1u ||| (6u <<< 1) ||| (1u <<< 8) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 wb0)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (wb0 >>> 32))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR) ((1u <<< 28) ||| 0x40u)
    set (ossOff Navi22Regs.IH_RB_CNTL) cntlWb

    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING1) ((1u <<< 28) ||| 0x44u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntlWb

    set (ossOff Navi22Regs.IH_RB_BASE_RING2) (uint32 (ring2 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING2) (uint32 (ring2 >>> 40))
    set (ossOff Navi22Regs.IH_DOORBELL_RPTR_RING2) ((1u <<< 28) ||| 0x48u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntlWb

    // 1. Ring 0 fill (7 slots), overflow, partial drain, unmasked wrapped MMIO WPTR clear (matching Ih4).
    for i in 0 .. 7 do
        dev.PostIvToRing(0, 0x08, 224, 0, 0, 0x1000u + uint32 i, 0u, 0u, 0u) |> ignore
    let r0OvOk =
        dev.IhRingPosted 0 = 7L && dev.IhRingDropped 0 = 1L && dev.IhRingOverflow 0 &&
        get (ossOff Navi22Regs.IH_RB_WPTR) = 225u && mem.Read32 wb0 = 225u
    host.Vectors.Clear()
    db32 0x40 128u
    let r0DrainRearmOk = host.Vectors.Count = 1 && dev.IhRingRptr 0 = 128u && dev.IhRingOverflow 0
    // Unmasked wrapped MMIO write with overflow bit 0 set: bit 0 cleared, wrapped offset retained, wb0 unchanged (matches Ih4).
    set (ossOff Navi22Regs.IH_RB_WPTR) (256u + 224u + 1u)
    let r0MmioClearOk =
        not (dev.IhRingOverflow 0) && get (ossOff Navi22Regs.IH_RB_WPTR) = 480u && mem.Read32 wb0 = 225u
    host.Vectors.Clear()
    db32 0x40 (256u + 224u)
    let r0WrapSilent = host.Vectors.Count = 0
    db32 0x40 (256u + 128u)
    let r0WrapRearm = host.Vectors.Count = 1
    // Next post wraps 480 -> 0 and updates wb0 to 0.
    dev.PostIvToRing(0, 0x08, 224, 0, 0, 0x1099u, 0u, 0u, 0u) |> ignore
    let _, _, _, d0Slot7, _, _ = readIv ring0 7
    let r0WrapPostOk =
        dev.IhRingPosted 0 = 8L && dev.IhRingWptr 0 = 0u && mem.Read32 wb0 = 0u && d0Slot7 = 0x1099u

    // 2. Ring 0 second overflow cleared via IH_RB_CNTL bit 31 (wb0 stays stale until next post, matching Ih4).
    db32 0x40 0u
    for i in 0 .. 7 do
        dev.PostIvToRing(0, 0x14, 181, 0, 0, 0x2000u + uint32 i, 0u, 0u, 0u) |> ignore
    let r0Ov2Ok = dev.IhRingOverflow 0 && get (ossOff Navi22Regs.IH_RB_WPTR) = 225u && mem.Read32 wb0 = 225u
    set (ossOff Navi22Regs.IH_RB_CNTL) (cntlWb ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL) cntlWb
    let r0Bit31Ok = not (dev.IhRingOverflow 0) && get (ossOff Navi22Regs.IH_RB_WPTR) = 224u && mem.Read32 wb0 = 225u
    db32 0x40 32u
    dev.PostIvToRing(0, 0x14, 181, 0, 0, 0x2099u, 0u, 0u, 0u) |> ignore
    let r0PostAfterBit31Ok = dev.IhRingWptr 0 = 0u && mem.Read32 wb0 = 0u

    // Upper-bit / low-bit masking on IH_RB_WPTR matches Ih4 (0x3FFFCu).
    set (ossOff Navi22Regs.IH_RB_WPTR) 0x8000_0023u
    let r0MaskOk = get (ossOff Navi22Regs.IH_RB_WPTR) = 0x20u && not (dev.IhRingOverflow 0)
    // Align r0 cleanly for isolation checks.
    set (ossOff Navi22Regs.IH_RB_WPTR) 0u
    let wb0Frozen = mem.Read32 wb0

    // 3. Cross-ring isolation & wrapped MMIO clear on rings 1 & 2 (never touch wb0 or each other).
    for r in 1 .. 2 do
        for i in 0 .. 7 do
            dev.PostIvToRing(r, 0x1B, 0, r, 0, (uint32 r <<< 16) + uint32 i, 0u, 0u, 0u) |> ignore
    let r12OvOk =
        dev.IhRingOverflow 1 && dev.IhRingOverflow 2 &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 225u &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 225u &&
        mem.Read32 wb0 = wb0Frozen
    set (ossOff Navi22Regs.IH_RB_WPTR_RING1) (512u + 224u + 1u) // double-wrapped + overflow bit
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) (cntlWb ||| 0x80000000u)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) cntlWb
    host.Vectors.Clear()
    db32 0x44 (256u + 224u) // ring 1 wrapped equal -> silent
    db32 0x48 (768u + 224u) // ring 2 triple-wrapped equal -> silent
    let r12ClearSilent =
        not (dev.IhRingOverflow 1) && not (dev.IhRingOverflow 2) &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING1) = 736u &&
        get (ossOff Navi22Regs.IH_RB_WPTR_RING2) = 224u &&
        host.Vectors.Count = 0 && mem.Read32 wb0 = wb0Frozen
    db32 0x44 (256u + 192u) // ring 1 behind -> rearm
    db32 0x48 (768u + 192u) // ring 2 behind -> rearm
    let r12RearmOk = host.Vectors.Count = 2 && mem.Read32 wb0 = wb0Frozen

    // 4. Invalid RB_SIZE (< 64B, shift=3) drops IVs and must NOT fire spurious RPTR_REARM.
    let badCntl = 1u ||| (3u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    set (ossOff Navi22Regs.IH_RB_CNTL_RING2) badCntl
    let droppedBefore = dev.IhRingDropped 2
    let dropOk = not (dev.PostIvToRing(2, 0x14, 181, 2, 0, 0xBADu, 0u, 0u, 0u)) && dev.IhRingDropped 2 = droppedBefore + 1L
    host.Vectors.Clear()
    db32 0x48 64u
    set (ossOff Navi22Regs.IH_RB_RPTR_RING2) 96u
    let badSizeNoRearm = host.Vectors.Count = 0

    dev.Reset()
    let resetOk =
        [| 0; 1; 2 |] |> Array.forall (fun r ->
            dev.IhRingPosted r = 0L && dev.IhRingDropped r = 0L &&
            not (dev.IhRingOverflow r) && dev.IhRingWptr r = 0u && dev.IhRingRptr r = 0u)

    check "Navi IH_RB_WPTR_RING{0,1,2} Ih4 parity, wraparound WB, overflow clear & invalid RB_SIZE"
        (r0OvOk && r0DrainRearmOk && r0MmioClearOk && r0WrapSilent && r0WrapRearm && r0WrapPostOk &&
         r0Ov2Ok && r0Bit31Ok && r0PostAfterBit31Ok && r0MaskOk &&
         r12OvOk && r12ClearSilent && r12RearmOk && dropOk && badSizeNoRearm && resetOk)
        $"r0={r0OvOk}/{r0DrainRearmOk}/{r0MmioClearOk}/{r0WrapSilent}/{r0WrapRearm}/{r0WrapPostOk} ov2={r0Ov2Ok}/{r0Bit31Ok}/{r0PostAfterBit31Ok} mask={r0MaskOk} r12={r12OvOk}/{r12ClearSilent}/{r12RearmOk} bad={dropOk}/{badSizeNoRearm} rst={resetOk}"

let private testNavi22RptrWbFaultAndPausedIbPollStress () =
    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let gfxWriteMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxWaitMemEq (addr: uint64) (refVal: uint32) =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5
           (1u <<< 4) ||| 3u
           uint32 addr; uint32 (addr >>> 32); refVal; 0xFFFFFFFFu; 1u |]
    let gfxIb (vmid: int) (va: uint64) (sizeDw: int) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
           uint32 va; uint32 (va >>> 32); uint32 sizeDw ||| (uint32 vmid <<< 24) |]
    let sdmaFence (addr: uint64) (v: uint32) =
        [| 5u; uint32 addr; uint32 (addr >>> 32); v |]
    let sdmaPollMemEq (addr: uint64) (refVal: uint32) =
        [| 8u ||| (3u <<< 28) ||| 0x80000000u
           uint32 addr; uint32 (addr >>> 32); refVal; 0xFFFFFFFFu; 1u |]
    let sdmaIb (vmid: int) (va: uint64) (sizeDw: int) =
        [| 4u ||| (uint32 vmid <<< 16)
           uint32 va; uint32 (va >>> 32); uint32 sizeDw; 0u; 0u |]
    let checkRetryWriteIv ringBase slot expectVmid expectPasid (expectVa: uint64) isWrite =
        let h, _, p, d0, d1, _ = readIv ringBase slot
        let expectDir = if isWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
        let wrongDir = if isWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = 1u && ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
        (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
        (d1 &&& expectDir) <> 0u &&
        (d1 &&& wrongDir) = 0u
    let clearFault () = set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let invEng0 vmid = set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< vmid)

    // IH ring 0 (1024B) + IH ring 1 (2048B = 64 slots, retry mode).
    let ring0 = 0x1300_0000UL
    let ring1 = 0x1301_0000UL
    let cntl0 = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    let cntl1 = 1u ||| (9u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    for v in 0 .. 4 do set (ossOff (Navi22Regs.IH_VMID_0_LUT + v)) (uint32 ((v + 1) * 0x1111))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1
    clearFault ()
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    let mutable ivIdx = 0
    let basePhys = 0x3500_0000UL
    let pt0 = basePhys + 0x00_0000UL
    let pt1 = basePhys + 0x01_0000UL
    let pt2 = basePhys + 0x02_0000UL
    let pt3 = basePhys + 0x03_0000UL
    let pt4 = basePhys + 0x04_0000UL
    let va0 = 0x0004_0000_0000UL // above 12 GiB VRAM so VMID 0 uses GART page table
    let va1 = 0x0001_0000_0000UL
    let va2 = 0x0002_0000_0000UL
    let va3 = 0x0003_0000_0000UL
    let va4 = 0x0005_0000_0000UL

    let mapPages vmid pt va (pages: (uint64 * uint64)[]) =
        map4Level vmid pt va (va + 0x20_0000UL) [||]
        for pageIdx, phys in pages do
            mem.Write64(pt + 0x3000UL + pageIdx * 8UL, phys ||| 1UL)
        invEng0 vmid

    // ---- Part 1: SDMA0 (VMID 1, F32_POLL_ENABLE) & SDMA1 (VMID 2, ENABLE)
    let testSdma inst vmid pollBit =
        let pt = if inst = 0 then pt1 else pt2
        let va = if inst = 0 then va1 else va2
        let pasid = (vmid + 1) * 0x1111
        let pgBase = basePhys + 0x05_0000UL + uint64 inst * 0x01_0000UL
        let pRb   = pgBase + 0x0000UL
        let pIb   = pgBase + 0x1000UL
        let pData = pgBase + 0x2000UL
        let pWb0  = pgBase + 0x3000UL
        let pWb1  = pgBase + 0x4000UL
        let pPoll1 = pgBase + 0x5000UL
        let pPoll2 = pgBase + 0x6000UL
        // Page layout: 0=RB, 1=IB, 2=Data, 3=Wb0 (Wb1=page 4 unmapped initially), 5=Poll1, 6=Poll2, 7=badPoll(unmapped)
        mapPages vmid pt va [| (0UL, pRb); (1UL, pIb); (2UL, pData); (3UL, pWb0); (5UL, pPoll1); (6UL, pPoll2) |]
        let dataVa = va + 0x2000UL
        let flagVa = dataVa + 0x100UL
        let wb0Va  = va + 0x3000UL
        let wbBadVa = va + 0x4000UL
        let wbStraddleVa = va + 0x3FFCUL // low dword on mapped page 3, high dword on unmapped page 4
        let poll1Va = va + 0x5000UL
        let poll2Va = va + 0x6000UL
        let badPollVa = va + 0x7000UL
        let rbCntlOn  = 1u ||| (8u <<< 1) ||| (1u <<< 12) ||| (uint32 vmid <<< 24) // 1024B = 256 dw, WB enable
        let rbCntlOff = 1u ||| (8u <<< 1) ||| (uint32 vmid <<< 24) // WB disabled
        let dbOff = 0x50 + inst * 4
        let ucodeAddr = if inst = 0 then Navi22Regs.SDMA0_UCODE_ADDR else Navi22Regs.SDMA1_UCODE_ADDR
        let ucodeData = if inst = 0 then Navi22Regs.SDMA0_UCODE_DATA else Navi22Regs.SDMA1_UCODE_DATA
        set (gc1Off ucodeAddr) 0u
        set (gc1Off ucodeData) 0x1234u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (va >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (va >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbOff <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 wbBadVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 (wbBadVa >>> 32))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 0u
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) rbCntlOff
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u

        // 1a: WB disabled (bit 12 = 0) with unmapped RPTR_ADDR -> NO fault.
        let p0 = sdmaFence dataVa 0xA001u
        writeDwords pRb p0
        clearFault ()
        db64 dbOff (uint64 (p0.Length * 4))
        let disOk =
            not (dev.SdmaFaulted inst) && dev.SdmaRptr inst = 16UL &&
            mem.Read32 pData = 0xA001u && dev.IhRingPosted 1 = int64 ivIdx

        // 1b: Enable WB with unmapped wbBadVa -> faults with RW=1, RPTR reg & state still updated.
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) rbCntlOn
        let p1 = sdmaFence (dataVa + 4UL) 0xA002u
        writeDwords (pRb + 16UL) p1
        db64 dbOff 32UL
        let unmapOk =
            dev.SdmaFaulted inst && not (dev.SdmaBlocked inst) &&
            dev.SdmaRptr inst = 32UL && get (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR) = 32u &&
            mem.Read32 (pData + 4UL) = 0xA002u &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
            checkRetryWriteIv ring1 ivIdx vmid pasid wbBadVa true
        ivIdx <- ivIdx + 1

        // 1c: Page-straddling 8-byte RPTR writeback (+0xFFC -> low mapped, high unmapped page 4).
        // Two-phase translate-then-write leaves mapped page 3 untouched while still faulting on page 4.
        clearFault ()
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 wbStraddleVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 (wbStraddleVa >>> 32))
        let p2 = sdmaFence (dataVa + 8UL) 0xA003u
        writeDwords (pRb + 32UL) p2
        db64 dbOff 48UL
        let straddleOk =
            dev.SdmaFaulted inst && dev.SdmaRptr inst = 48UL &&
            mem.Read32 (pWb0 + 0xFFCUL) = 0u &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
            checkRetryWriteIv ring1 ivIdx vmid pasid wbBadVa true
        ivIdx <- ivIdx + 1

        // Remap page 4 + invalidate + clear fault + submit next packet -> recovers cleanly & writes full 64-bit RPTR.
        mem.Write64(pt + 0x3000UL + 4UL * 8UL, pWb1 ||| 1UL)
        invEng0 vmid
        clearFault ()
        mem.Write32(pWb1, 0xDEAD_BEEFu)
        let p3 = sdmaFence (dataVa + 12UL) 0xA004u
        writeDwords (pRb + 48UL) p3
        db64 dbOff 64UL
        let recoverOk =
            not (dev.SdmaFaulted inst) && dev.SdmaRptr inst = 64UL &&
            mem.Read32 (pWb0 + 0xFFCUL) = 64u && mem.Read32 pWb1 = 0u

        // 1d: Paused runSdmaIb + WPTR_POLL_ADDR update & retarget (same numeric wptr -> PollForce) + unmapped RPTR fault retention.
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 wb0Va)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 (wb0Va >>> 32))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 poll1Va)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (poll1Va >>> 32))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) pollBit
        mem.Write32(pData + 0x100UL, 0u) // flag = 0
        let ibDws = Array.concat [| sdmaFence (dataVa + 0x20UL) 0xB001u; sdmaPollMemEq flagVa 1u; sdmaFence (dataVa + 0x24UL) 0xB002u |]
        writeDwords pIb ibDws
        let launch = Array.concat [| sdmaIb vmid (va + 0x1000UL) ibDws.Length; sdmaFence (dataVa + 0x28UL) 0xB003u |] // 6 + 4 = 10 dw (40B)
        writeDwords (pRb + 64UL) launch
        mem.Write64(pPoll1, 64UL + 40UL) // 104
        // Unmap page 3 (wb0Va) temporarily to verify fault stays latched while IB stays blocked.
        mem.Write64(pt + 0x3000UL + 3UL * 8UL, 0UL)
        invEng0 vmid
        clearFault ()
        dev.PollSdma inst
        let pausedFaultLatchOk =
            dev.SdmaBlocked inst && dev.SdmaFaulted inst &&
            dev.SdmaRptr inst = 88UL && // past 24B IB packet
            mem.Read32 (pData + 0x20UL) = 0xB001u &&
            mem.Read32 (pData + 0x24UL) = 0u &&
            mem.Read32 (pData + 0x28UL) = 0u &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
            checkRetryWriteIv ring1 ivIdx vmid pasid wb0Va true
        ivIdx <- ivIdx + 1

        // Poll again while still blocked: Faulted MUST remain true, active IB must remain intact.
        writeDwords (pRb + 104UL) (sdmaFence (dataVa + 0x2CUL) 0xB004u)
        mem.Write64(pPoll1, 120UL)
        dev.PollSdma inst
        let stillPausedOk =
            dev.SdmaBlocked inst && dev.SdmaFaulted inst &&
            dev.SdmaRptr inst = 88UL && mem.Read32 (pData + 0x24UL) = 0u

        // Retarget POLL_ADDR to poll2Va with the SAME numeric wptr (120) + append one more packet at 120 -> 136 while paused.
        writeDwords (pRb + 120UL) (sdmaFence (dataVa + 0x30UL) 0xB005u)
        mem.Write64(pPoll2, 136UL)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 poll2Va)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (poll2Va >>> 32))
        dev.PollSdma inst
        let retargetWhilePausedOk = dev.SdmaBlocked inst && dev.SdmaFaulted inst && mem.Read32 (pData + 0x30UL) = 0u

        // Remap wb0Va, unblock IB, poll once -> IB tail + all 3 pending ring packets complete cleanly, Faulted clears.
        mem.Write64(pt + 0x3000UL + 3UL * 8UL, pWb0 ||| 1UL)
        invEng0 vmid
        clearFault ()
        mem.Write32(pData + 0x100UL, 1u)
        dev.PollSdma inst
        let resumeAllOk =
            not (dev.SdmaBlocked inst) && not (dev.SdmaFaulted inst) &&
            dev.SdmaRptr inst = 136UL && mem.Read64 pWb0 = 136UL &&
            mem.Read32 (pData + 0x24UL) = 0xB002u &&
            mem.Read32 (pData + 0x28UL) = 0xB003u &&
            mem.Read32 (pData + 0x2CUL) = 0xB004u &&
            mem.Read32 (pData + 0x30UL) = 0xB005u

        // 1e: Retarget POLL_ADDR to unmapped VA while paused mid-IB -> no fault until IB finishes, no lost ring work.
        mem.Write32(pData + 0x100UL, 0u)
        let ib2 = Array.concat [| sdmaFence (dataVa + 0x40UL) 0xC001u; sdmaPollMemEq flagVa 1u; sdmaFence (dataVa + 0x44UL) 0xC002u |]
        writeDwords (pIb + 0x100UL) ib2
        let launch2 = Array.concat [| sdmaIb vmid (va + 0x1100UL) ib2.Length; sdmaFence (dataVa + 0x48UL) 0xC003u |]
        writeDwords (pRb + 136UL) launch2
        mem.Write64(pPoll2, 176UL)
        dev.PollSdma inst
        clearFault ()
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 badPollVa)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (badPollVa >>> 32))
        dev.PollSdma inst
        let badPollDeferredOk =
            dev.SdmaBlocked inst && not (dev.SdmaFaulted inst) &&
            mem.Read32 (pData + 0x40UL) = 0xC001u && dev.IhRingPosted 1 = int64 ivIdx
        // Unblock IB: IB tail finishes cleanly, then poll faults cleanly without losing pending ring write at 160..176.
        mem.Write32(pData + 0x100UL, 1u)
        dev.PollSdma inst
        let badPollAfterIbOk =
            not (dev.SdmaBlocked inst) && dev.SdmaFaulted inst &&
            mem.Read32 (pData + 0x44UL) = 0xC002u && mem.Read32 (pData + 0x48UL) = 0u &&
            dev.SdmaRptr inst = 160UL &&
            dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
            checkRetryWriteIv ring1 ivIdx vmid pasid badPollVa false
        ivIdx <- ivIdx + 1
        // Switch back to mapped poll1Va with same 176 (tests PollForce) -> drains lost-free pending write at 160..176.
        mem.Write64(pPoll1, 176UL)
        clearFault ()
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 poll1Va)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (poll1Va >>> 32))
        dev.PollSdma inst
        let badPollRecoverOk =
            not (dev.SdmaBlocked inst) && not (dev.SdmaFaulted inst) &&
            dev.SdmaRptr inst = 176UL && mem.Read64 pWb0 = 176UL &&
            mem.Read32 (pData + 0x48UL) = 0xC003u

        disOk && unmapOk && straddleOk && recoverOk &&
        pausedFaultLatchOk && stillPausedOk && retargetWhilePausedOk && resumeAllOk &&
        badPollDeferredOk && badPollAfterIbOk && badPollRecoverOk

    let sdma0Ok = testSdma 0 1 2u // F32_POLL_ENABLE
    let sdma1Ok = testSdma 1 2 1u // ENABLE

    // ---- Part 2: GFX10 CP ring 0 (VMID 3 ring, VMID 0 GART CP_RB0_RPTR_ADDR) + nested paused IB
    let cpRb = basePhys + 0x08_0000UL
    let cpIb1 = basePhys + 0x08_1000UL
    let cpIb2 = basePhys + 0x08_2000UL
    let cpData = basePhys + 0x08_3000UL
    let cpPoll1 = basePhys + 0x08_4000UL
    let cpPoll2 = basePhys + 0x08_5000UL
    let cpWb = basePhys + 0x08_6000UL
    mapPages 0 pt0 va0 [||] // VMID 0 wb page va0 initially unmapped
    mapPages 3 pt3 va3 [| (0UL, cpRb); (1UL, cpIb1); (2UL, cpIb2); (3UL, cpData); (4UL, cpPoll1); (5UL, cpPoll2) |]
    let cpDataVa = va3 + 0x3000UL
    let cpFlagVa = cpDataVa + 0x100UL
    let cpPoll1Va = va3 + 0x4000UL
    let cpPoll2Va = va3 + 0x5000UL
    let cpBadPollVa = va3 + 0x6000UL
    let cpWbVa = va0
    set (gcOff Navi22Regs.CP_RB_VMID) 3u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (va3 >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (va3 >>> 40))
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR) (uint32 cpWbVa)
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR_HI) (uint32 (cpWbVa >>> 32))
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x60u <<< 2))
    set (gcOff Navi22Regs.CP_RB0_CNTL) (7u ||| (1u <<< 27)) // 256 dwords, RPTR writeback disabled
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    // 2a: Bit 27 (NO_UPDATE) set with unmapped CP_RB0_RPTR_ADDR -> NO fault.
    clearFault ()
    let c0 = gfxWriteMem cpDataVa 0xD001u
    writeDwords cpRb c0
    db64 0x60 (uint64 c0.Length)
    let cpDisOk =
        not dev.CpFaulted && dev.CpRptr = 5UL && mem.Read32 cpData = 0xD001u &&
        dev.IhRingPosted 1 = int64 ivIdx

    // 2b: Enable CP RPTR writeback (clear bit 27) with unmapped VMID 0 GART cpWbVa -> faults with VMID 0, RW=1.
    set (gcOff Navi22Regs.CP_RB0_CNTL) 7u
    let c1 = gfxWriteMem (cpDataVa + 4UL) 0xD002u
    writeDwords (cpRb + 20UL) c1
    db64 0x60 10UL
    let cpUnmapOk =
        dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 10UL &&
        get (gcOff Navi22Regs.CP_RB0_RPTR) = 10u && mem.Read32 (cpData + 4UL) = 0xD002u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 0 0x1111 cpWbVa true
    ivIdx <- ivIdx + 1

    // Remap VMID 0 cpWbVa + next packet -> clears CpFaulted & writes WB.
    mem.Write64(pt0 + 0x3000UL, cpWb ||| 1UL)
    invEng0 0
    clearFault ()
    let c2 = gfxWriteMem (cpDataVa + 8UL) 0xD003u
    writeDwords (cpRb + 40UL) c2
    db64 0x60 15UL
    let cpRecOk = not dev.CpFaulted && dev.CpRptr = 15UL && mem.Read32 cpWb = 15u

    // 2c: Nested paused IB (depth 2) + unmapped CP_RB0_RPTR_ADDR retention + WPTR_POLL_ADDR retarget & unmapped poll deferral.
    mem.Write32(cpData + 0x100UL, 0u)
    let cpInner = Array.concat [| gfxWriteMem (cpDataVa + 0x20UL) 0xE001u; gfxWaitMemEq cpFlagVa 1u; gfxWriteMem (cpDataVa + 0x24UL) 0xE002u |]
    writeDwords cpIb2 cpInner
    let cpOuter = Array.concat [| gfxIb 3 (va3 + 0x2000UL) cpInner.Length; gfxWriteMem (cpDataVa + 0x28UL) 0xE003u |]
    writeDwords cpIb1 cpOuter
    let cLaunch = Array.concat [| gfxIb 3 (va3 + 0x1000UL) cpOuter.Length; gfxWriteMem (cpDataVa + 0x2CUL) 0xE004u |] // 4 + 5 = 9 dw
    writeDwords (cpRb + 60UL) cLaunch
    mem.Write64(cpPoll1, 24UL)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpPoll1Va)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpPoll1Va >>> 32))
    mem.Write64(pt0 + 0x3000UL, 0UL) // unmap cpWbVa on IB launch
    invEng0 0
    clearFault ()
    dev.PollCp()
    let cpPausedFaultOk =
        dev.CpBlocked && dev.CpFaulted && dev.CpRptr = 19UL &&
        mem.Read32 (cpData + 0x20UL) = 0xE001u && mem.Read32 (cpData + 0x24UL) = 0u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 0 0x1111 cpWbVa true
    ivIdx <- ivIdx + 1
    // Append packet at 24..29, switch POLL_ADDR to cpPoll2Va while paused, verify fault stays latched & IB stays intact.
    writeDwords (cpRb + 96UL) (gfxWriteMem (cpDataVa + 0x30UL) 0xE005u)
    mem.Write64(cpPoll2, 29UL)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpPoll2Va)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpPoll2Va >>> 32))
    dev.PollCp()
    let cpStillPausedOk = dev.CpBlocked && dev.CpFaulted && dev.CpRptr = 19UL && mem.Read32 (cpData + 0x30UL) = 0u
    // Remap cpWbVa, unblock nested IB, verify outer+inner tails + both pending ring writes complete.
    mem.Write64(pt0 + 0x3000UL, cpWb ||| 1UL)
    invEng0 0
    clearFault ()
    mem.Write32(cpData + 0x100UL, 1u)
    dev.PollCp()
    let cpResumeAllOk =
        not dev.CpBlocked && not dev.CpFaulted && dev.CpRptr = 29UL && mem.Read32 cpWb = 29u &&
        mem.Read32 (cpData + 0x24UL) = 0xE002u && mem.Read32 (cpData + 0x28UL) = 0xE003u &&
        mem.Read32 (cpData + 0x2CUL) = 0xE004u && mem.Read32 (cpData + 0x30UL) = 0xE005u
    // Unmapped poll VA while paused mid-IB defers fault until IB finishes.
    mem.Write32(cpData + 0x100UL, 0u)
    let cpIb3 = Array.concat [| gfxWriteMem (cpDataVa + 0x40UL) 0xE011u; gfxWaitMemEq cpFlagVa 1u; gfxWriteMem (cpDataVa + 0x44UL) 0xE012u |]
    writeDwords (cpIb2 + 0x100UL) cpIb3
    let cLaunch2 = Array.concat [| gfxIb 3 (va3 + 0x2100UL) cpIb3.Length; gfxWriteMem (cpDataVa + 0x48UL) 0xE013u |]
    writeDwords (cpRb + 116UL) cLaunch2
    mem.Write64(cpPoll2, 38UL)
    dev.PollCp()
    clearFault ()
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpBadPollVa)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpBadPollVa >>> 32))
    dev.PollCp()
    let cpBadPollDefOk = dev.CpBlocked && not dev.CpFaulted && dev.IhRingPosted 1 = int64 ivIdx
    mem.Write32(cpData + 0x100UL, 1u)
    dev.PollCp()
    let cpBadPollAfterOk =
        not dev.CpBlocked && dev.CpFaulted && dev.CpRptr = 33UL &&
        mem.Read32 (cpData + 0x44UL) = 0xE012u && mem.Read32 (cpData + 0x48UL) = 0u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 3 0x4444 cpBadPollVa false
    ivIdx <- ivIdx + 1
    mem.Write64(cpPoll1, 38UL)
    clearFault ()
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpPoll1Va)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpPoll1Va >>> 32))
    dev.PollCp()
    let cpBadPollRecOk =
        not dev.CpBlocked && not dev.CpFaulted && dev.CpRptr = 38UL && mem.Read32 cpWb = 38u &&
        mem.Read32 (cpData + 0x48UL) = 0xE013u

    // ---- Part 3: MEC HQD 1.0.0 (VMID 4) RPTR_REPORT_ADDR fault + paused IB WPTR_POLL_ADDR MMIO retarget
    let mqRb = basePhys + 0x09_0000UL
    let mqIb = basePhys + 0x09_1000UL
    let mqData = basePhys + 0x09_2000UL
    let mqWb = basePhys + 0x09_3000UL
    let mqPoll1 = basePhys + 0x09_4000UL
    let mqPoll2 = basePhys + 0x09_5000UL
    mapPages 4 pt4 va4 [| (0UL, mqRb); (1UL, mqIb); (2UL, mqData); (4UL, mqPoll1); (5UL, mqPoll2) |] // page 3 (wb) unmapped
    let mqDataVa = va4 + 0x2000UL
    let mqFlagVa = mqDataVa + 0x100UL
    let mqWbVa = va4 + 0x3000UL
    let mqPoll1Va = va4 + 0x4000UL
    let mqPoll2Va = va4 + 0x5000UL
    let mqBadPollVa = va4 + 0x6000UL
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (1u <<< 2) // ME=1, pipe=0, queue=0
    set (gcOff Navi22Regs.CP_HQD_VMID) 4u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (va4 >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (va4 >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 7u // 256 dwords
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) (uint32 mqWbVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) (uint32 (mqWbVa >>> 32))
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x70u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqPoll1Va)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqPoll1Va >>> 32))
    mem.Write64(mqPoll1, 0UL)
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    // 3a: Unmapped CP_HQD_PQ_RPTR_REPORT_ADDR faults with VMID 4, RW=1, RPTR updated.
    let m0 = gfxWriteMem mqDataVa 0xF001u
    writeDwords mqRb m0
    clearFault ()
    db64 0x70 (uint64 m0.Length)
    let mqUnmapOk =
        dev.HqdFaulted(1, 0, 0) && not (dev.HqdBlocked(1, 0, 0)) &&
        dev.HqdRptr(1, 0, 0) = 5UL && get (gcOff Navi22Regs.CP_HQD_PQ_RPTR) = 5u &&
        mem.Read32 mqData = 0xF001u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 4 0x5555 mqWbVa true
    ivIdx <- ivIdx + 1

    // Remap wb page + next packet -> clears HqdFaulted & writes WB.
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, mqWb ||| 1UL)
    invEng0 4
    clearFault ()
    let m1 = gfxWriteMem (mqDataVa + 4UL) 0xF002u
    writeDwords (mqRb + 20UL) m1
    db64 0x70 10UL
    let mqRecOk = not (dev.HqdFaulted(1, 0, 0)) && dev.HqdRptr(1, 0, 0) = 10UL && mem.Read32 mqWb = 10u

    // 3b: Paused MEC IB + unmapped RPTR_REPORT_ADDR fault retention + live MMIO retarget of CP_HQD_PQ_WPTR_POLL_ADDR.
    mem.Write32(mqData + 0x100UL, 0u)
    let mIb = Array.concat [| gfxWriteMem (mqDataVa + 0x20UL) 0xF101u; gfxWaitMemEq mqFlagVa 1u; gfxWriteMem (mqDataVa + 0x24UL) 0xF102u |]
    writeDwords mqIb mIb
    let mLaunch = Array.concat [| gfxIb 4 (va4 + 0x1000UL) mIb.Length; gfxWriteMem (mqDataVa + 0x28UL) 0xF103u |]
    writeDwords (mqRb + 40UL) mLaunch
    mem.Write64(mqPoll1, 19UL)
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, 0UL) // unmap wb page
    invEng0 4
    clearFault ()
    dev.PollMec()
    let mqPausedFaultOk =
        dev.HqdBlocked(1, 0, 0) && dev.HqdFaulted(1, 0, 0) && dev.HqdRptr(1, 0, 0) = 14UL &&
        mem.Read32 (mqData + 0x20UL) = 0xF101u && mem.Read32 (mqData + 0x24UL) = 0u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 4 0x5555 mqWbVa true
    ivIdx <- ivIdx + 1
    // Append packet at 19..24 and retarget CP_HQD_PQ_WPTR_POLL_ADDR via MMIO while paused (no CP_HQD_ACTIVE toggle).
    writeDwords (mqRb + 76UL) (gfxWriteMem (mqDataVa + 0x2CUL) 0xF104u)
    mem.Write64(mqPoll2, 24UL)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqPoll2Va)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqPoll2Va >>> 32))
    dev.PollMec()
    let mqStillPausedOk = dev.HqdBlocked(1, 0, 0) && dev.HqdFaulted(1, 0, 0) && mem.Read32 (mqData + 0x2CUL) = 0u
    // Remap wb page, unblock IB, poll -> IB tail + both pending ring packets execute, fault clears.
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, mqWb ||| 1UL)
    invEng0 4
    clearFault ()
    mem.Write32(mqData + 0x100UL, 1u)
    dev.PollMec()
    let mqResumeAllOk =
        not (dev.HqdBlocked(1, 0, 0)) && not (dev.HqdFaulted(1, 0, 0)) &&
        dev.HqdRptr(1, 0, 0) = 24UL && mem.Read32 mqWb = 24u &&
        mem.Read32 (mqData + 0x24UL) = 0xF102u && mem.Read32 (mqData + 0x28UL) = 0xF103u &&
        mem.Read32 (mqData + 0x2CUL) = 0xF104u
    // Unmapped poll VA retarget while paused mid-IB defers fault until IB finishes.
    mem.Write32(mqData + 0x100UL, 0u)
    let mIb2 = Array.concat [| gfxWriteMem (mqDataVa + 0x40UL) 0xF201u; gfxWaitMemEq mqFlagVa 1u; gfxWriteMem (mqDataVa + 0x44UL) 0xF202u |]
    writeDwords (mqIb + 0x100UL) mIb2
    let mLaunch2 = Array.concat [| gfxIb 4 (va4 + 0x1100UL) mIb2.Length; gfxWriteMem (mqDataVa + 0x48UL) 0xF203u |]
    writeDwords (mqRb + 96UL) mLaunch2
    mem.Write64(mqPoll2, 33UL)
    dev.PollMec()
    clearFault ()
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqBadPollVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqBadPollVa >>> 32))
    dev.PollMec()
    let mqBadPollDefOk = dev.HqdBlocked(1, 0, 0) && not (dev.HqdFaulted(1, 0, 0)) && dev.IhRingPosted 1 = int64 ivIdx
    mem.Write32(mqData + 0x100UL, 1u)
    dev.PollMec()
    let mqBadPollAfterOk =
        not (dev.HqdBlocked(1, 0, 0)) && dev.HqdFaulted(1, 0, 0) && dev.HqdRptr(1, 0, 0) = 28UL &&
        mem.Read32 (mqData + 0x44UL) = 0xF202u && mem.Read32 (mqData + 0x48UL) = 0u &&
        dev.IhRingPosted 1 = int64 (ivIdx + 1) &&
        checkRetryWriteIv ring1 ivIdx 4 0x5555 mqBadPollVa false
    mem.Write64(mqPoll1, 33UL)
    clearFault ()
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqPoll1Va)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqPoll1Va >>> 32))
    dev.PollMec()
    let mqBadPollRecOk =
        not (dev.HqdBlocked(1, 0, 0)) && not (dev.HqdFaulted(1, 0, 0)) &&
        dev.HqdRptr(1, 0, 0) = 33UL && mem.Read32 mqWb = 33u && mem.Read32 (mqData + 0x48UL) = 0xF203u

    dev.Reset()
    let resetOk =
        not (dev.SdmaFaulted 0) && not (dev.SdmaFaulted 1) &&
        not dev.CpFaulted && not dev.CpBlocked &&
        not (dev.HqdFaulted(1, 0, 0)) && not (dev.HqdBlocked(1, 0, 0))

    // Cold 3-arg Navi22 remains silent.
    let coldLogs = Collections.Generic.List<string>()
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = coldLogs.Add msg }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldBuf = Array.zeroCreate<byte> 4
    coldDev.BarRead(5, uint64 (Chips.reg Chips.navi22 HwIp.MP0 0 Navi22Regs.MP0_C2PMSG_81) * 4UL, coldBuf, 4)
    let coldOk = BitConverter.ToUInt32(coldBuf, 0) = 0u

    let cpOk = cpDisOk && cpUnmapOk && cpRecOk && cpPausedFaultOk && cpStillPausedOk && cpResumeAllOk && cpBadPollDefOk && cpBadPollAfterOk && cpBadPollRecOk
    let mqOk = mqUnmapOk && mqRecOk && mqPausedFaultOk && mqStillPausedOk && mqResumeAllOk && mqBadPollDefOk && mqBadPollAfterOk && mqBadPollRecOk
    check "Navi SDMA/CP/MEC RPTR WB faults, remap recovery & paused-IB WPTR_POLL_ADDR stress"
        (sdma0Ok && sdma1Ok && cpOk && mqOk && resetOk && coldOk)
        $"sdma0={sdma0Ok} sdma1={sdma1Ok} cp={cpOk}({cpDisOk}/{cpUnmapOk}/{cpRecOk}/{cpPausedFaultOk}/{cpStillPausedOk}/{cpResumeAllOk}/{cpBadPollDefOk}/{cpBadPollAfterOk}/{cpBadPollRecOk}) mq={mqOk}({mqUnmapOk}/{mqRecOk}/{mqPausedFaultOk}/{mqStillPausedOk}/{mqResumeAllOk}/{mqBadPollDefOk}/{mqBadPollAfterOk}/{mqBadPollRecOk}) rst={resetOk} cold={coldOk}"

let private testNavi22SimultaneousFaultAndCrashOnRetryStress () =
    let _, dev, mem, gcOff, gc1Off, ossOff, get, set, _, db64, map4Level, readIv, writeDwords = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4 op cnt = (3u <<< 30) ||| ((uint32 cnt &&& 0x3FFFu) <<< 16) ||| (op <<< 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let gfxWriteMem (dst: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) ||| (1u <<< 20)
           uint32 dst; uint32 (dst >>> 32); v |]
    let gfxWaitMemEq (addr: uint64) (refVal: uint32) =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5
           (1u <<< 4) ||| 3u
           uint32 addr; uint32 (addr >>> 32); refVal; 0xFFFFFFFFu; 1u |]
    let gfxIb (vmid: int) (va: uint64) (sizeDw: int) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2
           uint32 va; uint32 (va >>> 32); uint32 sizeDw ||| (uint32 vmid <<< 24) |]
    let sdmaFence (addr: uint64) (v: uint32) =
        [| 5u; uint32 addr; uint32 (addr >>> 32); v |]
    let sdmaIb (vmid: int) (va: uint64) (sizeDw: int) =
        [| 4u ||| (uint32 vmid <<< 16)
           uint32 va; uint32 (va >>> 32); uint32 sizeDw; 0u; 0u |]
    let checkIv ringBase slot expectRing expectVmid expectPasid (expectVa: uint64) expectRetry isWrite expectMore =
        let h, _, p, d0, d1, d2 = readIv ringBase slot
        let d1Ok =
            if expectRetry then
                let expectDir = if isWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
                let wrongDir = if isWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
                (d1 &&& 0xFu) = (uint32 (expectVa >>> 44) &&& 0xFu) &&
                (d1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u &&
                (d1 &&& expectDir) <> 0u && (d1 &&& wrongDir) = 0u
            else
                d1 = (uint32 (expectVa >>> 44) &&& 0xFu)
        (h &&& 0xFFu) = uint32 Navi22Regs.IH_CLIENTID_UTCL2 &&
        ((h >>> 8) &&& 0xFFu) = uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT &&
        ((h >>> 16) &&& 0xFFu) = uint32 expectRing &&
        ((h >>> 24) &&& 0xFu) = uint32 expectVmid &&
        p = uint32 expectPasid &&
        d0 = uint32 (expectVa >>> 12) &&
        d1Ok &&
        ((d2 &&& 1u) <> 0u) = expectMore
    let checkFaultAddr (expectVa: uint64) =
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = uint32 (expectVa >>> 12) &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = (uint32 (expectVa >>> 44) &&& 0xFu)
    let clearFault () = set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) 1u
    let invEng0 vmid = set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< vmid)
    let writeMqdField (mqdBase: uint64) (dwOff: int) (v: uint32) = mem.Write32(mqdBase + uint64 dwOff * 4UL, v)

    // IH ring 0 (1024B = 32 slots) + IH ring 1 (2048B = 64 slots, retry mode).
    let ring0 = 0x1400_0000UL
    let ring1 = 0x1401_0000UL
    let cntl0 = 1u ||| (8u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    let cntl1 = 1u ||| (9u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) ||| (1u <<< 21)
    for v in 0 .. 4 do set (ossOff (Navi22Regs.IH_VMID_0_LUT + v)) (uint32 ((v + 1) * 0x1111))
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) cntl0
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) cntl1
    clearFault ()
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2) Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL2_ENABLE_RETRY_INT

    let mutable iv1 = 0
    let basePhys = 0x3800_0000UL
    let pt0 = basePhys + 0x00_0000UL
    let pt1 = basePhys + 0x01_0000UL
    let pt3 = basePhys + 0x03_0000UL
    let pt4 = basePhys + 0x04_0000UL
    let va0 = 0x0004_0000_0000UL // > 12 GiB so VMID 0 uses GART page table
    let va1 = 0x0001_0000_0000UL
    let va3 = 0x0003_0000_0000UL
    let va4 = 0x0005_0000_0000UL
    let mapPages vmid pt va (pages: (uint64 * uint64)[]) =
        map4Level vmid pt va (va + 0x20_0000UL) [||]
        for pageIdx, phys in pages do
            mem.Write64(pt + 0x3000UL + pageIdx * 8UL, phys ||| 1UL)
        invEng0 vmid

    // ---- Part A: CP_HQD_ACTIVE & KIQ MAP_QUEUES re-map with unmapped RPTR_REPORT_ADDR (VMID 4)
    let mqRb1 = basePhys + 0x05_0000UL
    let mqIb1 = basePhys + 0x05_1000UL
    let mqData1 = basePhys + 0x05_2000UL
    let mqWb1 = basePhys + 0x05_3000UL
    let mqRb2 = basePhys + 0x05_4000UL
    let mqData2 = basePhys + 0x05_5000UL
    let mqWb2 = basePhys + 0x05_6000UL
    let mqPoll2 = basePhys + 0x05_7000UL
    // Pages: 0=rb1, 1=ib1, 2=data1, 3=wb1 (unmapped initially), 4=rb2, 5=data2, 6=wb2, 7=wbBad(unmapped), 8=poll2, 9=badPoll(unmapped)
    mapPages 4 pt4 va4 [| (0UL, mqRb1); (1UL, mqIb1); (2UL, mqData1); (4UL, mqRb2); (5UL, mqData2); (6UL, mqWb2); (8UL, mqPoll2) |]
    let mqData1Va = va4 + 0x2000UL
    let mqFlag1Va = mqData1Va + 0x100UL
    let mqWb1Va = va4 + 0x3000UL
    let mqRb2Va = va4 + 0x4000UL
    let mqData2Va = va4 + 0x5000UL
    let mqWb2Va = va4 + 0x6000UL
    let mqWbBadVa = va4 + 0x7000UL
    let mqPoll2Va = va4 + 0x8000UL
    let mqBadPollVa = va4 + 0x9000UL

    // A1: CP_HQD_ACTIVE re-map on ME=1, pipe=0, queue=1 (VMID 4)
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) ((1u <<< 5) ||| (0u <<< 3) ||| 0u ||| 0x80u) // KIQ is 1.0.0
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 1)
    set (gcOff Navi22Regs.CP_HQD_VMID) 4u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (va4 >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (va4 >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 7u // 256 dw
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) (uint32 mqWb1Va)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) (uint32 (mqWb1Va >>> 32))
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x71u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let a1EmptyOk = not (dev.HqdFaulted(1, 0, 1)) && dev.IhRingPosted 1 = int64 iv1

    // Deactivate, write paused-IB launch (4 dw) + trailing write (5 dw), re-activate with unmapped RPTR_REPORT_ADDR.
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    mem.Write32(mqData1 + 0x100UL, 0u)
    let a1Ib = Array.concat [| gfxWriteMem mqData1Va 0xA101u; gfxWaitMemEq mqFlag1Va 1u |]
    writeDwords mqIb1 a1Ib
    let a1Launch = Array.concat [| gfxIb 4 (va4 + 0x1000UL) a1Ib.Length; gfxWriteMem (mqData1Va + 4UL) 0xA102u |]
    writeDwords mqRb1 a1Launch
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) (uint32 a1Launch.Length)
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let a1PauseFaultOk =
        dev.HqdBlocked(1, 0, 1) && dev.HqdFaulted(1, 0, 1) &&
        dev.HqdRptr(1, 0, 1) = 4UL && mem.Read32 mqData1 = 0xA101u && mem.Read32 (mqData1 + 4UL) = 0u &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqWb1Va true true false
    iv1 <- iv1 + 1

    // Re-activate again (CP_HQD_ACTIVE 0 -> 1) from RPTR=4 with RPTR_REPORT_ADDR still unmapped: clears stale paused IB & faults again.
    clearFault ()
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 4u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let a1RemapFaultOk =
        not (dev.HqdBlocked(1, 0, 1)) && dev.HqdFaulted(1, 0, 1) &&
        dev.HqdRptr(1, 0, 1) = 9UL && mem.Read32 (mqData1 + 4UL) = 0xA102u &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqWb1Va true true false
    iv1 <- iv1 + 1

    // Map wb1 page + re-activate with packet 9..14 -> recovers cleanly.
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, mqWb1 ||| 1UL)
    invEng0 4
    clearFault ()
    writeDwords (mqRb1 + 36UL) (gfxWriteMem (mqData1Va + 8UL) 0xA103u)
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 9u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 14u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let a1RecoverOk =
        not (dev.HqdFaulted(1, 0, 1)) && dev.HqdRptr(1, 0, 1) = 14UL &&
        mem.Read32 mqWb1 = 14u && mem.Read32 (mqData1 + 8UL) = 0xA103u

    // A2: KIQ MAP_QUEUES / UNMAP_QUEUES re-map on ME=1, pipe=0, queue=2 (VMID 4) with unmapped RPTR_REPORT_ADDR.
    let kiqRb = basePhys + 0x06_0000UL
    let mqd2 = basePhys + 0x06_1000UL
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 7u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x70u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    writeMqdField mqd2 128 (uint32 mqd2)
    writeMqdField mqd2 129 (uint32 (mqd2 >>> 32))
    writeMqdField mqd2 131 4u // VMID 4
    writeMqdField mqd2 136 (uint32 (mqRb2Va >>> 8))
    writeMqdField mqd2 137 (uint32 (mqRb2Va >>> 40))
    writeMqdField mqd2 139 (uint32 mqWb2Va)
    writeMqdField mqd2 140 (uint32 (mqWb2Va >>> 32))
    writeMqdField mqd2 145 7u // 256 dw

    let mapQ2 (pollVa: uint64) =
        [| pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (0u <<< 18) ||| (0u <<< 16) ||| (2u <<< 13) // ME=1, pipe=0, queue=2
           (0x72u <<< 2); uint32 mqd2; uint32 (mqd2 >>> 32); uint32 pollVa; uint32 (pollVa >>> 32) |]
    let unmapQ2 =
        [| pm4 Navi22Regs.PACKET3_UNMAP_QUEUES 4
           (1u <<< 29) ||| (0u <<< 4) ||| 0u
           (0x72u <<< 2); 0u; 0u; 0u |]

    let mutable kW = 0
    let sendKiq (pkts: uint32[]) =
        writeDwords (kiqRb + uint64 (kW * 4)) pkts
        kW <- kW + pkts.Length
        db64 0x70 (uint64 kW)

    // Initial map (mapped WB) + execute 5 dw -> unmap writes back RPTR=5, WPTR=5 to MQD.
    writeDwords mqRb2 (gfxWriteMem mqData2Va 0xA201u)
    mem.Write64(mqPoll2, 5UL)
    sendKiq (mapQ2 mqPoll2Va)
    let a2InitOk =
        dev.HqdActive(1, 0, 2) && not (dev.HqdFaulted(1, 0, 2)) && not (dev.HqdFaulted(1, 0, 0)) &&
        dev.HqdRptr(1, 0, 2) = 5UL && mem.Read32 mqWb2 = 5u && mem.Read32 mqData2 = 0xA201u
    sendKiq unmapQ2
    let a2UnmapOk = not (dev.HqdActive(1, 0, 2)) && mem.Read32 (mqd2 + 138UL * 4UL) = 5u && mem.Read64 (mqd2 + 182UL * 4UL) = 5UL

    // Re-map via MAP_QUEUES with unmapped RPTR_REPORT_ADDR (mqWbBadVa) + pending work at 5..10 via poll2Va.
    writeMqdField mqd2 139 (uint32 mqWbBadVa)
    writeMqdField mqd2 140 (uint32 (mqWbBadVa >>> 32))
    writeDwords (mqRb2 + 20UL) (gfxWriteMem (mqData2Va + 4UL) 0xA202u)
    mem.Write64(mqPoll2, 10UL)
    clearFault ()
    sendKiq (mapQ2 mqPoll2Va)
    let a2RemapFaultOk =
        dev.HqdActive(1, 0, 2) && not (dev.HqdFaulted(1, 0, 0)) && dev.HqdFaulted(1, 0, 2) &&
        dev.HqdRptr(1, 0, 2) = 10UL && mem.Read32 (mqData2 + 4UL) = 0xA202u &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqWbBadVa true true false
    iv1 <- iv1 + 1

    // Unmap, restore mapped WB in MQD, re-map with packet 10..15 -> recovers cleanly.
    sendKiq unmapQ2
    writeMqdField mqd2 139 (uint32 mqWb2Va)
    writeMqdField mqd2 140 (uint32 (mqWb2Va >>> 32))
    writeDwords (mqRb2 + 40UL) (gfxWriteMem (mqData2Va + 8UL) 0xA203u)
    mem.Write64(mqPoll2, 15UL)
    clearFault ()
    sendKiq (mapQ2 mqPoll2Va)
    let a2RecoverOk =
        dev.HqdActive(1, 0, 2) && not (dev.HqdFaulted(1, 0, 2)) &&
        dev.HqdRptr(1, 0, 2) = 15UL && mem.Read32 mqWb2 = 15u && mem.Read32 (mqData2 + 8UL) = 0xA203u

    // ---- Part B: SDMA0 & CP simultaneous unmapped RPTR writeback + IB packet fault (MORE_FAULTS bit 0 & recovery)
    // B1: SDMA0 (VMID 1)
    let sRb = basePhys + 0x07_0000UL
    let sIb = basePhys + 0x07_1000UL
    let sData = basePhys + 0x07_2000UL
    let sWb = basePhys + 0x07_3000UL
    let sIbFault = basePhys + 0x07_4000UL
    // Pages 3 (wb) and 4 (ibFault) unmapped initially; page 5 (badPoll) always unmapped.
    mapPages 1 pt1 va1 [| (0UL, sRb); (1UL, sIb); (2UL, sData) |]
    let sDataVa = va1 + 0x2000UL
    let sWbVa = va1 + 0x3000UL
    let sIbFaultVa = va1 + 0x4000UL
    let sBadPollVa = va1 + 0x5000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_ADDR) 0u
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 0x1234u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (va1 >>> 8))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (va1 >>> 40))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x50u <<< 2)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) (uint32 sWbVa)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) (uint32 (sWbVa >>> 32))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (8u <<< 1) ||| (1u <<< 12) ||| (1u <<< 24)) // 1024B, WB, VMID 1
    set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u

    let sIbBad = Array.concat [| sdmaFence sDataVa 0xB101u; sdmaFence sIbFaultVa 0xBAD1u; sdmaFence (sDataVa + 4UL) 0xB102u |]
    writeDwords sIb sIbBad
    let sLaunchBad = Array.concat [| sdmaIb 1 (va1 + 0x1000UL) sIbBad.Length; sdmaFence (sDataVa + 8UL) 0xB103u |] // 6 + 4 = 10 dw (40B)
    writeDwords sRb sLaunchBad
    clearFault ()
    db64 0x50 (uint64 (sLaunchBad.Length * 4))
    let b1St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b1Ok =
        dev.SdmaFaulted 0 && not (dev.SdmaBlocked 0) && dev.SdmaRptr 0 = 24UL &&
        mem.Read32 sData = 0xB101u && mem.Read32 (sData + 4UL) = 0u && mem.Read32 (sData + 8UL) = 0u &&
        (b1St &&& 1u) <> 0u && ((b1St >>> 20) &&& 0xFu) = 1u && (b1St &&& (1u <<< 18)) <> 0u && (b1St &&& (1u <<< 8)) <> 0u &&
        checkFaultAddr sIbFaultVa &&
        dev.IhRingPosted 1 = int64 (iv1 + 2) &&
        checkIv ring1 iv1 1 1 0x2222 sIbFaultVa true true false &&
        checkIv ring1 (iv1 + 1) 1 1 0x2222 sWbVa true true true
    iv1 <- iv1 + 2

    // Recovery: map both pages, invalidate, clear fault, submit clean follow-up IB + trailing ring fence.
    mem.Write64(pt1 + 0x3000UL + 3UL * 8UL, sWb ||| 1UL)
    mem.Write64(pt1 + 0x3000UL + 4UL * 8UL, sIbFault ||| 1UL)
    invEng0 1
    clearFault ()
    let sIbGood = Array.concat [| sdmaFence (sDataVa + 12UL) 0xB111u; sdmaFence sIbFaultVa 0xB112u |]
    writeDwords (sIb + 0x100UL) sIbGood
    let sLaunchGood = Array.concat [| sdmaIb 1 (va1 + 0x1100UL) sIbGood.Length; sdmaFence (sDataVa + 16UL) 0xB113u |]
    writeDwords (sRb + 24UL) sLaunchGood
    db64 0x50 64UL
    let b1RecOk =
        not (dev.SdmaFaulted 0) && dev.SdmaRptr 0 = 64UL && mem.Read64 sWb = 64UL &&
        mem.Read32 (sData + 12UL) = 0xB111u && mem.Read32 sIbFault = 0xB112u && mem.Read32 (sData + 16UL) = 0xB113u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        dev.IhRingPosted 1 = int64 iv1

    // B2: CP (VMID 3 ring/IB, VMID 0 GART CP_RB0_RPTR_ADDR)
    let cpRb = basePhys + 0x08_0000UL
    let cpIb = basePhys + 0x08_1000UL
    let cpData = basePhys + 0x08_2000UL
    let cpIbFault = basePhys + 0x08_3000UL
    let cpWb = basePhys + 0x08_4000UL
    mapPages 0 pt0 va0 [||] // va0 (cpWbVa) initially unmapped
    mapPages 3 pt3 va3 [| (0UL, cpRb); (1UL, cpIb); (2UL, cpData) |] // page 3 (cpIbFaultVa) unmapped, page 4 (badPoll) unmapped
    let cpDataVa = va3 + 0x2000UL
    let cpIbFaultVa = va3 + 0x3000UL
    let cpBadPollVa = va3 + 0x4000UL
    let cpWbVa = va0
    set (gcOff Navi22Regs.CP_RB_VMID) 3u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (va3 >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (va3 >>> 40))
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR) (uint32 cpWbVa)
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR_HI) (uint32 (cpWbVa >>> 32))
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x60u <<< 2))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 7u // 256 dw, WB enabled (bit 27 = 0)
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u

    let cIbBad = Array.concat [| gfxWriteMem cpDataVa 0xB201u; gfxWriteMem cpIbFaultVa 0xBAD2u; gfxWriteMem (cpDataVa + 4UL) 0xB202u |]
    writeDwords cpIb cIbBad
    let cLaunchBad = Array.concat [| gfxIb 3 (va3 + 0x1000UL) cIbBad.Length; gfxWriteMem (cpDataVa + 8UL) 0xB203u |] // 4 + 5 = 9 dw
    writeDwords cpRb cLaunchBad
    clearFault ()
    db64 0x60 (uint64 cLaunchBad.Length)
    let b2St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b2Ok =
        dev.CpFaulted && not dev.CpBlocked && dev.CpRptr = 4UL &&
        mem.Read32 cpData = 0xB201u && mem.Read32 (cpData + 4UL) = 0u && mem.Read32 (cpData + 8UL) = 0u &&
        (b2St &&& 1u) <> 0u && ((b2St >>> 20) &&& 0xFu) = 3u && (b2St &&& (1u <<< 18)) <> 0u && (b2St &&& (1u <<< 8)) <> 0u &&
        checkFaultAddr cpIbFaultVa &&
        dev.IhRingPosted 1 = int64 (iv1 + 2) &&
        checkIv ring1 iv1 1 3 0x4444 cpIbFaultVa true true false &&
        checkIv ring1 (iv1 + 1) 1 0 0x1111 cpWbVa true true true
    iv1 <- iv1 + 2

    // Recovery: map both pages, invalidate VMIDs 0 & 3, clear fault, submit clean follow-up IB + trailing ring packet.
    mem.Write64(pt0 + 0x3000UL, cpWb ||| 1UL)
    mem.Write64(pt3 + 0x3000UL + 3UL * 8UL, cpIbFault ||| 1UL)
    invEng0 0
    invEng0 3
    clearFault ()
    let cIbGood = Array.concat [| gfxWriteMem (cpDataVa + 12UL) 0xB211u; gfxWriteMem cpIbFaultVa 0xB212u |]
    writeDwords (cpIb + 0x100UL) cIbGood
    let cLaunchGood = Array.concat [| gfxIb 3 (va3 + 0x1100UL) cIbGood.Length; gfxWriteMem (cpDataVa + 16UL) 0xB213u |]
    writeDwords (cpRb + 16UL) cLaunchGood
    db64 0x60 13UL
    let b2RecOk =
        not dev.CpFaulted && dev.CpRptr = 13UL && mem.Read32 cpWb = 13u &&
        mem.Read32 (cpData + 12UL) = 0xB211u && mem.Read32 cpIbFault = 0xB212u && mem.Read32 (cpData + 16UL) = 0xB213u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        dev.IhRingPosted 1 = int64 iv1

    // ---- Part C: CRASH_ON_RETRY = 1 during RPTR writeback & WPTR_POLL_ADDR faults (SDMA0, CP, MEC)
    let crashOn =
        Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY |||
        Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u
    let ih1Frozen = dev.IhRingPosted 1
    let mutable iv0 = int (dev.IhRingPosted 0)

    // C1: SDMA0 unmapped RPTR WB + unmapped WPTR_POLL_ADDR with CRASH_ON_RETRY=1 -> both on IH ring 0!
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) crashOn
    mem.Write64(pt1 + 0x3000UL + 3UL * 8UL, 0UL) // unmap sWbVa
    invEng0 1
    writeDwords (sRb + 64UL) (sdmaFence (sDataVa + 20UL) 0xC101u)
    db64 0x50 80UL
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 sBadPollVa)
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (sBadPollVa >>> 32))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 1u
    dev.PollSdma 0
    let c1Ok =
        dev.SdmaFaulted 0 && checkFaultAddr sWbVa &&
        (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& 1u) <> 0u &&
        dev.IhRingPosted 0 = int64 (iv0 + 2) &&
        checkIv ring0 iv0 0 1 0x2222 sWbVa false true false &&
        checkIv ring0 (iv0 + 1) 0 1 0x2222 sBadPollVa false false true
    iv0 <- iv0 + 2

    // C2: CP unmapped VMID 0 RPTR WB + unmapped VMID 3 WPTR_POLL_ADDR with CRASH_ON_RETRY=1 -> both on IH ring 0!
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) crashOn
    mem.Write64(pt0 + 0x3000UL, 0UL) // unmap cpWbVa
    invEng0 0
    writeDwords (cpRb + 52UL) (gfxWriteMem (cpDataVa + 20UL) 0xC201u)
    db64 0x60 18UL
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cpBadPollVa)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cpBadPollVa >>> 32))
    dev.PollCp()
    let c2Ok =
        dev.CpFaulted && checkFaultAddr cpWbVa &&
        (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& 1u) <> 0u &&
        dev.IhRingPosted 0 = int64 (iv0 + 2) &&
        checkIv ring0 iv0 0 0 0x1111 cpWbVa false true false &&
        checkIv ring0 (iv0 + 1) 0 3 0x4444 cpBadPollVa false false true
    iv0 <- iv0 + 2

    // C3: MEC HQD (1, 0, 1) unmapped RPTR_REPORT_ADDR + unmapped WPTR_POLL_ADDR with CRASH_ON_RETRY=1 -> both on IH ring 0!
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) crashOn
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 1)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) (uint32 mqWbBadVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) (uint32 (mqWbBadVa >>> 32))
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) 0u
    writeDwords (mqRb1 + 56UL) (gfxWriteMem (mqData1Va + 12UL) 0xC301u)
    db64 0x71 19UL
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqBadPollVa)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqBadPollVa >>> 32))
    dev.PollMec()
    let c3Ok =
        dev.HqdFaulted(1, 0, 1) && checkFaultAddr mqWbBadVa &&
        (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& 1u) <> 0u &&
        dev.IhRingPosted 0 = int64 (iv0 + 2) &&
        checkIv ring0 iv0 0 4 0x5555 mqWbBadVa false true false &&
        checkIv ring0 (iv0 + 1) 0 4 0x5555 mqBadPollVa false false true
    let cIh1Silent = dev.IhRingPosted 1 = ih1Frozen

    // C4: Dynamic flip CRASH_ON_RETRY: 1 -> 0 restores IH ring 1 retry routing on WPTR_POLL_ADDR read fault.
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    dev.PollSdma 0
    let c4Ok =
        dev.IhRingPosted 1 = ih1Frozen + 1L &&
        checkIv ring1 (int ih1Frozen) 1 1 0x2222 sBadPollVa true false false

    dev.Reset()
    let resetOk =
        not (dev.SdmaFaulted 0) && not dev.CpFaulted && not (dev.HqdFaulted(1, 0, 1)) &&
        dev.IhRingPosted 0 = 0L && dev.IhRingPosted 1 = 0L

    let aOk = a1EmptyOk && a1PauseFaultOk && a1RemapFaultOk && a1RecoverOk && a2InitOk && a2UnmapOk && a2RemapFaultOk && a2RecoverOk
    let bOk = b1Ok && b1RecOk && b2Ok && b2RecOk
    let cOk = c1Ok && c2Ok && c3Ok && cIh1Silent && c4Ok
    check "Navi SDMA/CP/MEC simultaneous IB+RPTR faults, MAP_QUEUES/HQD re-map & CRASH_ON_RETRY stress"
        (aOk && bOk && cOk && resetOk)
        $"A={aOk}({a1EmptyOk}/{a1PauseFaultOk}/{a1RemapFaultOk}/{a1RecoverOk}/{a2InitOk}/{a2UnmapOk}/{a2RemapFaultOk}/{a2RecoverOk}) B={bOk}({b1Ok}/{b1RecOk}/{b2Ok}/{b2RecOk}) C={cOk}({c1Ok}/{c2Ok}/{c3Ok}/{cIh1Silent}/{c4Ok}) rst={resetOk}"

let private testNavi22MecSimultaneousFaultAndMapWptrFault () =
    let logs = Collections.Generic.List<string>()
    let vectors = Collections.Generic.List<int>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector v = vectors.Add v
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let gfxWriteMem (addr: uint64) (v: uint32) =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 addr; uint32 (addr >>> 32); v |]
    let gfxWaitMemEq (addr: uint64) (refVal: uint32) =
        [| pm4 Navi22Regs.PACKET3_WAIT_REG_MEM 5; (1u <<< 4) ||| 3u; uint32 addr; uint32 (addr >>> 32); refVal; 0xFFFFFFFFu; 1u |]
    let gfxIb (vmid: int) (va: uint64) (sizeDw: int) =
        [| pm4 Navi22Regs.PACKET3_INDIRECT_BUFFER 2; uint32 va; uint32 (va >>> 32); uint32 sizeDw ||| (uint32 vmid <<< 24) |]
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let writeMqdField (mqdPhys: uint64) (dwIdx: int) (v: uint32) =
        mem.Write32(mqdPhys + uint64 dwIdx * 4UL, v)
    let mapPages (vmid: int) (ptBase: uint64) (vaBase: uint64) (mapped: (uint64 * uint64)[]) =
        let pdb2 = ptBase
        let pdb1 = ptBase + 0x1000UL
        let pdb0 = ptBase + 0x2000UL
        let ptb  = ptBase + 0x3000UL
        mem.Write64(pdb2, pdb1 ||| 1UL)
        mem.Write64(pdb1, pdb0 ||| 1UL)
        mem.Write64(pdb0, ptb  ||| 1UL)
        for (pageIdx, phys) in mapped do
            mem.Write64(ptb + pageIdx * 8UL, phys ||| 1UL)
        let cd = vmid * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
        let ad = vmid * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
        let vaEnd = vaBase + 0x1FFFFFUL
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad)) (uint32 pdb2)
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad)) (uint32 (pdb2 >>> 32))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad)) (uint32 (vaBase >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad)) (uint32 (vaBase >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad)) (uint32 (vaEnd >>> 12))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad)) (uint32 (vaEnd >>> 44))
        set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd)) (1u ||| (3u <<< 1))
    let invEng0 (vmid: int) =
        set (gcOff Navi22Regs.GCVM_INVALIDATE_ENG0_REQ) (1u <<< vmid)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let checkFaultAddr (va: uint64) =
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32) = uint32 (va >>> 12) &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_HI32) = (uint32 (va >>> 44) &&& 0xFu)
    let readIv (ringBase: uint64) (slot: int) =
        let a = ringBase + uint64 (slot * 32)
        mem.Read32 a, mem.Read32 (a + 12UL), mem.Read32 (a + 16UL), mem.Read32 (a + 20UL), mem.Read32 (a + 24UL)
    let checkIv (ringBase: uint64) (slot: int) (expRing: int) (expVmid: int) (expPasid: int) (expVa: uint64) (expRetry: bool) (expWrite: bool) (expMore: bool) =
        let d0, pasid, ivD0, ivD1, status = readIv ringBase slot
        let expHdr =
            uint32 Navi22Regs.IH_CLIENTID_UTCL2 |||
            (uint32 Navi22Regs.UTCL2_1_0_SRCID_FAULT <<< 8) |||
            (uint32 expRing <<< 16) |||
            (uint32 expVmid <<< 24)
        let expStatus =
            (uint32 expVmid <<< 20) |||
            (if expWrite then 1u <<< 18 else 0u) |||
            (1u <<< 8) |||
            (if expMore then 1u else 0u)
        let gotRetry = (ivD1 &&& Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY) <> 0u
        let expDir =
            if not expRetry then 0u
            elif expWrite then Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE
            else Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ
        let gotDir = ivD1 &&& (Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_WRITE ||| Navi22Regs.AMDGPU_GMC9_FAULT_SOURCE_DATA_READ)
        let gotVaGfn = uint64 ivD0 ||| (uint64 (ivD1 &&& 0xFu) <<< 32)
        d0 = expHdr && pasid = uint32 expPasid && gotRetry = expRetry && gotDir = expDir && gotVaGfn = (expVa >>> 12) && status = expStatus

    let basePhys = 0x1800_0000UL
    let ring0 = basePhys + 0x00_0000UL
    let ring1 = basePhys + 0x00_1000UL
    let pt4 = basePhys + 0x01_0000UL
    let va4 = 0x0002_0000_0000UL
    let mqRb1 = basePhys + 0x02_0000UL
    let mqIb1 = basePhys + 0x02_1000UL
    let mqData1 = basePhys + 0x02_2000UL
    let mqIbFault = basePhys + 0x02_3000UL
    let mqWb1 = basePhys + 0x02_4000UL
    let mqPoll1 = basePhys + 0x02_5000UL
    let kiqRb = basePhys + 0x03_0000UL
    let mqd1 = basePhys + 0x03_1000UL

    // Enable IH ring 0 and ring 1 (16 slots each = 512 B).
    let ihCntl = 1u ||| (7u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17)
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ring0 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ring0 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ring1 >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ring1 >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) ihCntl
    set (ossOff (Navi22Regs.IH_VMID_0_LUT + 4)) 0x5555u

    // VMID 4 pages: 0=rb1, 1=ib1, 2=data1. Pages 3=ibFault, 4=wb1, 5=poll1 initially unmapped.
    mapPages 4 pt4 va4 [| (0UL, mqRb1); (1UL, mqIb1); (2UL, mqData1) |]
    let mqIb1Va = va4 + 0x1000UL
    let mqData1Va = va4 + 0x2000UL
    let mqIbFaultVa = va4 + 0x3000UL
    let mqWb1Va = va4 + 0x4000UL
    let mqPoll1Va = va4 + 0x5000UL

    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) (0x80u ||| (1u <<< 5) ||| (0u <<< 3) ||| 0u) // KIQ = 1.0.0
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u

    // Setup KIQ = (1, 0, 0) on VMID 0.
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 7u // 256 dw
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x70u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u

    let mutable kW = 0
    let sendKiq (pkts: uint32[]) =
        writeDwords (kiqRb + uint64 (kW * 4)) pkts
        kW <- kW + pkts.Length
        db64 0x70 (uint64 kW)
    let mapQ1 (pollVa: uint64) =
        [| pm4 Navi22Regs.PACKET3_MAP_QUEUES 5
           (1u <<< 29) ||| (0u <<< 18) ||| (0u <<< 16) ||| (1u <<< 13) // ME=1, pipe=0, queue=1
           (0x71u <<< 2); uint32 mqd1; uint32 (mqd1 >>> 32); uint32 pollVa; uint32 (pollVa >>> 32) |]
    let unmapQ1 =
        [| pm4 Navi22Regs.PACKET3_UNMAP_QUEUES 4
           (1u <<< 29) ||| (0u <<< 4) ||| 0u
           (0x71u <<< 2); 0u; 0u; 0u |]

    writeMqdField mqd1 128 (uint32 mqd1)
    writeMqdField mqd1 129 (uint32 (mqd1 >>> 32))
    writeMqdField mqd1 131 4u // VMID 4
    writeMqdField mqd1 136 (uint32 (va4 >>> 8))
    writeMqdField mqd1 137 (uint32 (va4 >>> 40))
    writeMqdField mqd1 139 (uint32 mqWb1Va)
    writeMqdField mqd1 140 (uint32 (mqWb1Va >>> 32))
    writeMqdField mqd1 145 7u // 256 dw

    let mutable iv0 = 0
    let mutable iv1 = 0

    // ---- Part A: MEC HQD (1,0,1) simultaneous IB packet fault + unmapped CP_HQD_PQ_RPTR_REPORT_ADDR.
    let ibBad = Array.concat [| gfxWriteMem mqData1Va 0xE101u; gfxWriteMem mqIbFaultVa 0xBAD4u; gfxWriteMem (mqData1Va + 4UL) 0xE102u |]
    writeDwords mqIb1 ibBad
    let launchBad = Array.concat [| gfxIb 4 mqIb1Va ibBad.Length; gfxWriteMem (mqData1Va + 8UL) 0xE103u |] // 4 + 5 = 9 dw
    writeDwords mqRb1 launchBad
    clearFault ()
    sendKiq (mapQ1 0UL)
    db64 0x71 (uint64 launchBad.Length)
    let aSt = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let aRetryOk =
        dev.HqdFaulted(1, 0, 1) && not (dev.HqdBlocked(1, 0, 1)) && dev.HqdRptr(1, 0, 1) = 4UL &&
        mem.Read32 mqData1 = 0xE101u && mem.Read32 (mqData1 + 4UL) = 0u && mem.Read32 (mqData1 + 8UL) = 0u &&
        (aSt &&& 1u) <> 0u && ((aSt >>> 20) &&& 0xFu) = 4u && (aSt &&& (1u <<< 18)) <> 0u && (aSt &&& (1u <<< 8)) <> 0u &&
        checkFaultAddr mqIbFaultVa &&
        dev.IhRingPosted 0 = int64 iv0 &&
        dev.IhRingPosted 1 = int64 (iv1 + 2) &&
        checkIv ring1 iv1 1 4 0x5555 mqIbFaultVa true true false &&
        checkIv ring1 (iv1 + 1) 1 4 0x5555 mqWb1Va true true true
    iv1 <- iv1 + 2

    // Recover: map ibFault & wb1 pages, invalidate VMID 4, clear fault, submit clean IB + trailing ring packet.
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, mqIbFault ||| 1UL)
    mem.Write64(pt4 + 0x3000UL + 4UL * 8UL, mqWb1 ||| 1UL)
    invEng0 4
    clearFault ()
    let ibGood = Array.concat [| gfxWriteMem (mqData1Va + 12UL) 0xE111u; gfxWriteMem mqIbFaultVa 0xE112u |]
    writeDwords (mqIb1 + 0x100UL) ibGood
    let launchGood = Array.concat [| gfxIb 4 (mqIb1Va + 0x100UL) ibGood.Length; gfxWriteMem (mqData1Va + 16UL) 0xE113u |]
    writeDwords (mqRb1 + 16UL) launchGood
    db64 0x71 13UL
    let aRecOk =
        not (dev.HqdFaulted(1, 0, 1)) && dev.HqdRptr(1, 0, 1) = 13UL && mem.Read32 mqWb1 = 13u &&
        mem.Read32 (mqData1 + 12UL) = 0xE111u && mem.Read32 mqIbFault = 0xE112u && mem.Read32 (mqData1 + 16UL) = 0xE113u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        dev.IhRingPosted 1 = int64 iv1

    // Same simultaneous IB + RPTR_REPORT_ADDR fault with CRASH_ON_RETRY = 1 -> both route to IH ring 0!
    let crashOn =
        Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_CRASH_ON_RETRY |||
        Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u
    mem.Write64(pt4 + 0x3000UL + 3UL * 8UL, 0UL)
    mem.Write64(pt4 + 0x3000UL + 4UL * 8UL, 0UL)
    invEng0 4
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) crashOn
    writeDwords (mqIb1 + 0x200UL) ibBad
    let launchBad2 = Array.concat [| gfxIb 4 (mqIb1Va + 0x200UL) ibBad.Length; gfxWriteMem (mqData1Va + 20UL) 0xE123u |]
    writeDwords (mqRb1 + 52UL) launchBad2
    db64 0x71 22UL
    let aCrashOk =
        dev.HqdFaulted(1, 0, 1) && not (dev.HqdBlocked(1, 0, 1)) && dev.HqdRptr(1, 0, 1) = 17UL &&
        mem.Read32 (mqData1 + 20UL) = 0u &&
        (get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) &&& 1u) <> 0u &&
        checkFaultAddr mqIbFaultVa &&
        dev.IhRingPosted 1 = int64 iv1 &&
        dev.IhRingPosted 0 = int64 (iv0 + 2) &&
        checkIv ring0 iv0 0 4 0x5555 mqIbFaultVa false true false &&
        checkIv ring0 (iv0 + 1) 0 4 0x5555 mqWb1Va false true true
    iv0 <- iv0 + 2

    // ---- Part B: MAP_QUEUES & CP_HQD_ACTIVE re-map with unmapped wptrAddr -> single fault only (no double fault).
    // Restore mapped wb1, keep poll1 (page 5) unmapped, unmap queue 1 (writes RPTR=17, WPTR=22 to MQD), set RPTR=WPTR=17.
    mem.Write64(pt4 + 0x3000UL + 4UL * 8UL, mqWb1 ||| 1UL)
    invEng0 4
    sendKiq unmapQ1
    writeMqdField mqd1 138 17u
    writeMqdField mqd1 182 17u
    writeMqdField mqd1 183 0u
    writeDwords (mqRb1 + 68UL) (gfxWriteMem (mqData1Va + 24UL) 0xE201u) // 5 dw at 17..22
    mem.Write32(mqData1 + 24UL, 0u)

    // B1: MAP_QUEUES with unmapped wptrAddr in retry mode (CRASH_ON_RETRY = 0) -> exactly 1 IV on IH1, MORE_FAULTS = 0.
    clearFault ()
    sendKiq (mapQ1 mqPoll1Va)
    let b1St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b1SingleRetryOk =
        dev.HqdActive(1, 0, 1) && not (dev.HqdFaulted(1, 0, 0)) && dev.HqdFaulted(1, 0, 1) && not (dev.HqdBlocked(1, 0, 1)) &&
        mem.Read32 (mqData1 + 24UL) = 0u &&
        (b1St &&& 1u) = 0u && ((b1St >>> 20) &&& 0xFu) = 4u && (b1St &&& (1u <<< 18)) = 0u &&
        checkFaultAddr mqPoll1Va &&
        dev.IhRingPosted 0 = int64 iv0 &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqPoll1Va true false false
    iv1 <- iv1 + 1

    // B2: MAP_QUEUES with unmapped wptrAddr in CRASH_ON_RETRY = 1 -> exactly 1 IV on IH0, MORE_FAULTS = 0.
    sendKiq unmapQ1
    set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) crashOn
    sendKiq (mapQ1 mqPoll1Va)
    let b2St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b2SingleCrashOk =
        dev.HqdActive(1, 0, 1) && not (dev.HqdFaulted(1, 0, 0)) && dev.HqdFaulted(1, 0, 1) &&
        mem.Read32 (mqData1 + 24UL) = 0u &&
        (b2St &&& 1u) = 0u &&
        checkFaultAddr mqPoll1Va &&
        dev.IhRingPosted 1 = int64 iv1 &&
        dev.IhRingPosted 0 = int64 (iv0 + 1) &&
        checkIv ring0 iv0 0 4 0x5555 mqPoll1Va false false false
    iv0 <- iv0 + 1

    // B3: MMIO CP_HQD_ACTIVE 0 -> 1 with unmapped CP_HQD_PQ_WPTR_POLL_ADDR -> exactly 1 IV, MORE_FAULTS = 0.
    clearFault ()
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 1)
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 17u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 17u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 mqPoll1Va)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (mqPoll1Va >>> 32))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let b3St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b3MmioSingleOk =
        dev.HqdFaulted(1, 0, 1) && mem.Read32 (mqData1 + 24UL) = 0u &&
        (b3St &&& 1u) = 0u &&
        checkFaultAddr mqPoll1Va &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqPoll1Va true false false
    iv1 <- iv1 + 1

    // B4: Map poll1 page with wptr=22, invalidate, clear fault, PollMec() -> PollForce still armed so executes 17..22!
    mem.Write64(pt4 + 0x3000UL + 5UL * 8UL, mqPoll1 ||| 1UL)
    mem.Write64(mqPoll1, 22UL)
    invEng0 4
    clearFault ()
    dev.PollMec()
    let b4RecoverOk =
        not (dev.HqdFaulted(1, 0, 1)) && dev.HqdRptr(1, 0, 1) = 22UL &&
        mem.Read32 mqWb1 = 22u && mem.Read32 (mqData1 + 24UL) = 0xE201u &&
        get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        dev.IhRingPosted 1 = int64 iv1

    // B5: MAP_QUEUES with buffered posted doorbell + unmapped wptrAddr -> single fault only on runHqdQueue.
    sendKiq unmapQ1
    mem.Write64(pt4 + 0x3000UL + 5UL * 8UL, 0UL)
    invEng0 4
    writeMqdField mqd1 138 22u
    writeMqdField mqd1 182 22u
    writeDwords (mqRb1 + 88UL) (gfxWriteMem (mqData1Va + 28UL) 0xE202u) // 5 dw at 22..27
    mem.Write32(mqData1 + 28UL, 0u)
    mem.Write32(mqData1 + 0x200UL, 0u)
    let kiqBatch = Array.concat [| gfxWaitMemEq (mqData1 + 0x200UL) 1u; mapQ1 mqPoll1Va |]
    writeDwords (kiqRb + uint64 (kW * 4)) kiqBatch
    kW <- kW + kiqBatch.Length
    db64 0x70 (uint64 kW)
    db64 0x71 27UL // buffered in hqdPostedDoorbells while KIQ waits
    clearFault ()
    mem.Write32(mqData1 + 0x200UL, 1u)
    dev.PollMec()
    let b5St = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let b5PostedDbOk =
        dev.HqdActive(1, 0, 1) && not (dev.HqdFaulted(1, 0, 0)) && dev.HqdFaulted(1, 0, 1) &&
        dev.HqdWptr(1, 0, 1) = 27UL && mem.Read32 (mqData1 + 28UL) = 0u &&
        (b5St &&& 1u) = 0u &&
        checkFaultAddr mqPoll1Va &&
        dev.IhRingPosted 1 = int64 (iv1 + 1) &&
        checkIv ring1 iv1 1 4 0x5555 mqPoll1Va true false false

    dev.Reset()
    let rstOk =
        not (dev.HqdFaulted(1, 0, 1)) && dev.IhRingPosted 0 = 0L && dev.IhRingPosted 1 = 0L

    let aOk = aRetryOk && aRecOk && aCrashOk
    let bOk = b1SingleRetryOk && b2SingleCrashOk && b3MmioSingleOk && b4RecoverOk && b5PostedDbOk
    check "Navi MEC HQD simultaneous IB+RPTR fault & MAP_QUEUES/HQD unmapped wptrAddr single-fault fix"
        (aOk && bOk && rstOk)
        $"A={aOk}({aRetryOk}/{aRecOk}/{aCrashOk}) B={bOk}({b1SingleRetryOk}/{b2SingleCrashOk}/{b3MmioSingleOk}/{b4RecoverOk}/{b5PostedDbOk}) rst={rstOk}"

let private testVegaRingFetchReadFaults (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let host = TestHost(4 * 1048576)
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let sdma = Sdma4(ctx, gmc, ih)
    let gfx = Gfx9(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); sdma.Reset(); gfx.Reset()

    let gartPt = 0x11_0000UL
    let pageA = 0x11_1000UL
    let pageB = 0x11_2000UL
    let scratchPhys = 0x11_3000UL
    let wbPhys = 0x11_4000UL
    // GART VAs: 0x0 -> pageA, 0x1000 -> pageB, 0x2000 -> scratchPhys, 0x3000 -> wbPhys.
    let setGart idx pte = host.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 3u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 2 (scratchPhys ||| 1UL)
    setGart 3 (wbPhys ||| 1UL)
    let writeSdmaFence phys off value =
        host.W32(phys + off + 0UL, 5u) // SDMA_OP_FENCE
        host.W32(phys + off + 4UL, 0x2000u)
        host.W32(phys + off + 8UL, 0u)
        host.W32(phys + off + 12UL, value)
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]

    // 1. Sdma4.fetchRing: first-piece fault, recovery, wrapped second-piece fault, recovery, Reset().
    regs.Write(Sdma0.SDMA0_UCODE_DATA, 1u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u) // VA 0x0 (pageA currently unmapped)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x3000u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)
    host.W32(wbPhys, 0xCAFE_5A01u)
    host.W32(scratchPhys, 0x1111_1111u)
    setGart 0 0UL
    let lint0 = lint.Count
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, 1u ||| (11u <<< 1) ||| (1u <<< 12)) // 8 KiB (2 pages), WB enabled
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
    clock.Advance(1_000_000L)
    let sdmaFirstFaultOk =
        sdma.Faulted &&
        sdma.Executed = 0L &&
        regs.Read(Sdma0.SDMA0_GFX_RB_RPTR) = 0u &&
        host.R32(wbPhys) = 0xCAFE_5A01u &&
        host.R32(scratchPhys) = 0x1111_1111u &&
        lint.Count = lint0 + 1 &&
        lintMsgs |> Seq.exists (fun m -> m.StartsWith("HWLINT sdma_ring_fault:")) &&
        (regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u &&
        regs.Read(Sdma0.SDMA0_STATUS_REG) = 0x46DEE566u
    // Recover by mapping pageA with a FENCE packet.
    setGart 0 (pageA ||| 1UL)
    setGart 1 (pageB ||| 1UL)
    writeSdmaFence pageA 0UL 0x5D14_F001u
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
    clock.Advance(1_000_000L)
    let sdmaRecoverOk =
        not sdma.Faulted &&
        sdma.Executed = 1L &&
        regs.Read(Sdma0.SDMA0_GFX_RB_RPTR) = 16u &&
        host.R32(wbPhys) = 16u &&
        host.R32(scratchPhys) = 0x5D14_F001u &&
        regs.Read(Sdma0.SDMA0_STATUS_REG) = 0x46DEE567u
    // Wrapped second-piece fault: position rptr at 8192 - 16 (pageB + 0xFF0, mapped), unmap pageA (wrap target).
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 1u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR, 8176u)
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 0u)
    writeSdmaFence pageB 0xFF0UL 0xBAD0_0001u
    writeSdmaFence pageA 0UL 0x5D14_F002u
    host.W32(wbPhys, 0xCAFE_5A02u)
    host.W32(scratchPhys, 0x2222_2222u)
    setGart 0 0UL // unmap wrapped pageA
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
    clock.Advance(1_000_000L)
    let sdmaWrapFaultOk =
        sdma.Faulted &&
        sdma.Executed = 1L &&
        regs.Read(Sdma0.SDMA0_GFX_RB_RPTR) = 8176u &&
        host.R32(wbPhys) = 0xCAFE_5A02u &&
        host.R32(scratchPhys) = 0x2222_2222u &&
        regs.Read(Sdma0.SDMA0_STATUS_REG) = 0x46DEE566u
    // Re-map pageA and kick: both pieces run, rptr wraps cleanly to 16.
    setGart 0 (pageA ||| 1UL)
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 16u)
    clock.Advance(1_000_000L)
    let sdmaWrapRecoverOk =
        not sdma.Faulted &&
        sdma.Executed = 3L &&
        regs.Read(Sdma0.SDMA0_GFX_RB_RPTR) = 16u &&
        host.R32(wbPhys) = 16u &&
        host.R32(scratchPhys) = 0x5D14_F002u
    // Verify Reset() clears Faulted.
    setGart 0 0UL
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 32u)
    clock.Advance(1_000_000L)
    let sdmaPreResetFault = sdma.Faulted
    sdma.Reset()
    let sdmaResetOk = sdmaPreResetFault && not sdma.Faulted

    // 2. Gfx9.runQueue: GFX ring 0 first-piece fault, recovery, wrapped second-piece fault, HQD fault, Reset().
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u) // VA 0x0 (pageA unmapped)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u) // 2048 dwords = 8 KiB (2 pages)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    host.W32(wbPhys, 0xCAFE_6F01u)
    host.W32(scratchPhys, 0x3333_3333u)
    let pktBefore = gfx.Packets
    let lintGfx0 = lint.Count
    regs.Write(Gc.CP_RB0_WPTR, 5u)
    clock.Advance(1_000_000L)
    let gfxFirstFaultOk =
        gfx.GfxFaulted &&
        gfx.Packets = pktBefore &&
        regs.Read(Gc.CP_RB0_RPTR) = 0u &&
        host.R32(wbPhys) = 0xCAFE_6F01u &&
        host.R32(scratchPhys) = 0x3333_3333u &&
        lint.Count = lintGfx0 + 1 &&
        lintMsgs |> Seq.exists (fun m -> m.StartsWith("HWLINT cp_ring_fault:") && m.Contains("CP gfx:")) &&
        (regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) &&& (1u <<< 8)) <> 0u &&
        regs.Read(Gc.GRBM_STATUS) = 0xA0003028u
    // Recover by mapping pageA with WRITE_DATA.
    setGart 0 (pageA ||| 1UL)
    setGart 1 (pageB ||| 1UL)
    let gp1 = writePkt 0x2000UL 0x6F10_0001u
    for i = 0 to gp1.Length - 1 do host.W32(pageA + uint64 (i * 4), gp1.[i])
    regs.Write(Gc.CP_RB0_WPTR, 5u)
    clock.Advance(1_000_000L)
    let gfxRecoverOk =
        not gfx.GfxFaulted &&
        gfx.Packets = pktBefore + 1L &&
        regs.Read(Gc.CP_RB0_RPTR) = 5u &&
        host.R32(wbPhys) = 5u &&
        host.R32(scratchPhys) = 0x6F10_0001u &&
        regs.Read(Gc.GRBM_STATUS) = 0x00003028u
    // Wrapped second-piece fault on GFX ring 0: advance via NOPs to rptr = 2042 (6 dw left on pageB), unmap pageA.
    let fillNops = Array.create (2042 - 5) 0xFFFF_1000u
    for i = 0 to fillNops.Length - 1 do
        let dwIdx = 5 + i
        let phys = (if dwIdx < 1024 then pageA else pageB) + uint64 ((dwIdx % 1024) * 4)
        host.W32(phys, fillNops.[i])
    regs.Write(Gc.CP_RB0_WPTR, 2042u)
    clock.Advance(1_000_000L)
    let preWrapOk = not gfx.GfxFaulted && regs.Read(Gc.CP_RB0_RPTR) = 2042u
    let gpBad = writePkt 0x2000UL 0xBAD0_0002u
    for i = 0 to gpBad.Length - 1 do host.W32(pageB + uint64 ((1018 + i) * 4), gpBad.[i])
    host.W32(pageB + uint64 (1023 * 4), 0xFFFF_1000u) // 1-dw NOP filling dword 2047
    for i = 0 to 3 do host.W32(pageA + uint64 (i * 4), 0xFFFF_1000u) // 4 NOPs at wrapped start
    let pktsBeforeWrap = gfx.Packets
    host.W32(wbPhys, 0xCAFE_6F02u)
    host.W32(scratchPhys, 0x4444_4444u)
    setGart 0 0UL // unmap wrapped pageA
    regs.Write(Gc.CP_RB0_WPTR, 4u)
    clock.Advance(1_000_000L)
    let gfxWrapFaultOk =
        gfx.GfxFaulted &&
        gfx.Packets = pktsBeforeWrap &&
        regs.Read(Gc.CP_RB0_RPTR) = 2042u &&
        host.R32(wbPhys) = 0xCAFE_6F02u &&
        host.R32(scratchPhys) = 0x4444_4444u &&
        regs.Read(Gc.GRBM_STATUS) = 0xA0003028u
    setGart 0 (pageA ||| 1UL)
    regs.Write(Gc.CP_RB0_WPTR, 4u)
    clock.Advance(1_000_000L)
    let gfxWrapRecoverOk =
        not gfx.GfxFaulted &&
        gfx.Packets = pktsBeforeWrap + 6L && // WRITE_DATA + 1 NOP + 4 NOPs
        regs.Read(Gc.CP_RB0_RPTR) = 4u &&
        host.R32(wbPhys) = 4u &&
        host.R32(scratchPhys) = 0xBAD0_0002u
    // Compute HQD (comp_1.0.0) first-piece fault + recovery.
    setGart 0 0UL
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2) ||| 0u ||| (0u <<< 8))
    regs.Write(Gc.CP_HQD_VMID, 0u)
    regs.Write(Gc.CP_HQD_PQ_BASE, 0u)
    regs.Write(Gc.CP_HQD_PQ_BASE_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_CONTROL, 3u) // 16 dw
    regs.Write(Gc.CP_HQD_PQ_DOORBELL_CONTROL, (1u <<< 30) ||| (0x44u <<< 2))
    regs.Write(Gc.CP_HQD_PQ_RPTR_REPORT_ADDR, 0x3000u)
    regs.Write(Gc.CP_HQD_PQ_RPTR_REPORT_ADDR_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 5u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
    regs.Write(Gc.CP_MEC_CNTL, 0u)
    host.W32(wbPhys, 0xCAFE_6F03u)
    host.W32(scratchPhys, 0x5555_5555u)
    let pktsHqd0 = gfx.Packets
    let lintHqd0 = lint.Count
    regs.Write(Gc.CP_HQD_ACTIVE, 1u)
    clock.Advance(1_000_000L)
    let hqdFaultOk =
        gfx.HqdFaulted(1, 0, 0) &&
        gfx.Packets = pktsHqd0 &&
        regs.Read(Gc.CP_HQD_PQ_RPTR) = 0u &&
        host.R32(wbPhys) = 0xCAFE_6F03u &&
        host.R32(scratchPhys) = 0x5555_5555u &&
        lint.Count = lintHqd0 + 1 &&
        lintMsgs |> Seq.exists (fun m -> m.Contains("CP comp_1.0.0:"))
    setGart 0 (pageA ||| 1UL)
    let hp = writePkt 0x2000UL 0x6F20_0003u
    for i = 0 to hp.Length - 1 do host.W32(pageA + uint64 (i * 4), hp.[i])
    let hqdDbOk = gfx.Doorbell(0x44, 5UL)
    clock.Advance(1_000_000L)
    let hqdRecoverOk =
        hqdDbOk &&
        not (gfx.HqdFaulted(1, 0, 0)) &&
        gfx.Packets = pktsHqd0 + 1L &&
        regs.Read(Gc.CP_HQD_PQ_RPTR) = 5u &&
        host.R32(wbPhys) = 5u &&
        host.R32(scratchPhys) = 0x6F20_0003u
    // Verify Reset() clears GfxFaulted.
    setGart 0 0UL
    regs.Write(Gc.CP_RB0_WPTR, 9u)
    clock.Advance(1_000_000L)
    let gfxPreResetFault = gfx.GfxFaulted
    gfx.Reset()
    let gfxResetOk = gfxPreResetFault && not gfx.GfxFaulted

    let sdmaOk = sdmaFirstFaultOk && sdmaRecoverOk && sdmaWrapFaultOk && sdmaWrapRecoverOk && sdmaResetOk
    let gfxOk = gfxFirstFaultOk && gfxRecoverOk && preWrapOk && gfxWrapFaultOk && gfxWrapRecoverOk && hqdFaultOk && hqdRecoverOk && gfxResetOk
    check $"{chipName} Vega Sdma4.fetchRing & Gfx9.runQueue ReadBytes fault handling"
        (sdmaOk && gfxOk)
        $"sdma={sdmaOk}({sdmaFirstFaultOk}/{sdmaRecoverOk}/{sdmaWrapFaultOk}/{sdmaWrapRecoverOk}/{sdmaResetOk}) gfx={gfxOk}({gfxFirstFaultOk}/{gfxRecoverOk}/{preWrapOk}/{gfxWrapFaultOk}/{gfxWrapRecoverOk}/{hqdFaultOk}/{hqdRecoverOk}/{gfxResetOk})"

let private testNavi22RbSizeBounds () =
    let _, dev, mem, gcOff, gc1Off, _, get, set, _, db64, _, _, _ = makeNavi22TestEnv ()
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeFence addr v =
        mem.Write32(addr + 0UL, 5u) // SDMA_OP_FENCE
        mem.Write32(addr + 4UL, uint32 0x1302_0000UL)
        mem.Write32(addr + 8UL, 0u)
        mem.Write32(addr + 12UL, v)
    let writeGfxPkt addr target v =
        mem.Write32(addr + 0UL, pm4Hdr 0x37u 3)
        mem.Write32(addr + 4UL, 2u <<< 8)
        mem.Write32(addr + 8UL, uint32 target)
        mem.Write32(addr + 12UL, uint32 (target >>> 32))
        mem.Write32(addr + 16UL, v)

    let sdmaRb0 = 0x1300_0000UL
    let sdmaRb1 = 0x1300_1000UL
    let cpRb = 0x1301_0000UL
    let scratch = 0x1302_0000UL
    mem.Write32(scratch, 0u)

    // 1. SDMA0 & SDMA1 RB_SIZE bounds ([4..20] = 64 B .. 4 MiB).
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gc1Off Navi22Regs.SDMA1_UCODE_DATA) 1u
    let checkSdmaBounds inst rbAddr dbDw tag =
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rbAddr >>> 8))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rbAddr >>> 40))
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (uint32 dbDw <<< 2)
        set (sdmaOff inst Navi22Regs.SDMA0_F32_CNTL) 0u
        writeFence rbAddr tag
        mem.Write32(scratch, 0u)
        let mutable badOk = true
        for badShift in [| 0u; 3u; 21u; 30u; 31u |] do
            set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (badShift <<< 1))
            db64 dbDw 16UL
            if get (sdmaOff inst Navi22Regs.SDMA0_STATUS_REG) <> 1u ||
               dev.SdmaExecuted inst <> 0L ||
               dev.SdmaFaulted inst ||
               mem.Read32 scratch <> 0u then
                badOk <- false
        // Min valid RB_SIZE = 4 (64 B).
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (4u <<< 1))
        db64 dbDw 16UL
        let minOk =
            not (dev.SdmaFaulted inst) &&
            dev.SdmaExecuted inst = 1L &&
            dev.SdmaRptr inst = 16UL &&
            mem.Read32 scratch = tag
        // Max valid RB_SIZE = 20 (4 MiB = 0x400000 B).
        writeFence (rbAddr + 16UL) (tag + 1u)
        set (sdmaOff inst Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (20u <<< 1))
        db64 dbDw 32UL
        let maxOk =
            not (dev.SdmaFaulted inst) &&
            dev.SdmaExecuted inst = 2L &&
            dev.SdmaRptr inst = 32UL &&
            mem.Read32 scratch = tag + 1u
        badOk && minOk && maxOk
    let sdma0Ok = checkSdmaBounds 0 sdmaRb0 0x10 0x5D00_0001u
    let sdma1Ok = checkSdmaBounds 1 sdmaRb1 0x14 0x5D10_0001u

    // 2. CP_RB0_CNTL RB_BUFSZ bounds ([3..19] = 16 dw .. 4 MiB).
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
    set (gcOff Navi22Regs.CP_RB_VMID) 0u
    set (gcOff Navi22Regs.CP_RB_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x20u <<< 2))
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    writeGfxPkt cpRb scratch 0xC000_0001u
    mem.Write32(scratch, 0u)
    let mutable cpBadOk = true
    for badShift in [| 0u; 2u; 20u; 62u; 63u |] do
        set (gcOff Navi22Regs.CP_RB0_CNTL) badShift
        db64 0x20 5UL
        if dev.CpExecuted <> 0L || dev.CpFaulted || dev.CpRptr <> 0UL || mem.Read32 scratch <> 0u then
            cpBadOk <- false
    // Min valid RB_BUFSZ = 3 (16 dw = 64 B).
    set (gcOff Navi22Regs.CP_RB0_CNTL) 3u
    db64 0x20 5UL
    let cpMinOk = not dev.CpFaulted && dev.CpExecuted = 1L && dev.CpRptr = 5UL && mem.Read32 scratch = 0xC000_0001u
    // Max valid RB_BUFSZ = 19 (0x100000 dw = 4 MiB).
    writeGfxPkt (cpRb + 20UL) scratch 0xC000_0002u
    set (gcOff Navi22Regs.CP_RB0_CNTL) 19u
    db64 0x20 10UL
    let cpMaxOk = not dev.CpFaulted && dev.CpExecuted = 2L && dev.CpRptr = 10UL && mem.Read32 scratch = 0xC000_0002u
    let cpOk = cpBadOk && cpMinOk && cpMaxOk

    check "Navi22 sdmaRbSize & cpRbSizeDw 4 MiB upper-bound parity"
        (sdma0Ok && sdma1Ok && cpOk)
        $"sdma0={sdma0Ok} sdma1={sdma1Ok} cp={cpOk}({cpBadOk}/{cpMinOk}/{cpMaxOk})"

let private testVegaEngineReadFaults (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let host = TestHost(4 * 1048576)
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let vcn = Vcn1(ctx, gmc, ih)
    let smu = Smu10(ctx, gmc)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); vcn.Reset(); smu.Reset()

    let gartPt = 0x12_0000UL
    let pRing = 0x12_1000UL      // VA 0x0000
    let pIb = 0x12_2000UL        // VA 0x1000
    let pData = 0x12_3000UL      // VA 0x2000
    let pTmr = 0x12_4000UL       // VA 0x3000
    let pExtra = 0x12_5000UL     // VA 0x4000 (starts unmapped)
    let pFault = 0x12_6000UL     // VA 0x5000 (starts unmapped)
    let setGart idx pte = host.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 5u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pIb ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pTmr ||| 1UL)
    setGart 4 0UL
    setGart 5 0UL

    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let ibPkt va sz = [| pm4Hdr 0x3Fu 2; uint32 va; uint32 (va >>> 32); uint32 sz |]
    let dmaDataPkt srcSel dstSel srcVa dstVa bytes =
        [| pm4Hdr 0x50u 5
           ((uint32 srcSel <<< 29) ||| (uint32 dstSel <<< 20))
           uint32 srcVa; uint32 (srcVa >>> 32)
           uint32 dstVa; uint32 (dstVa >>> 32)
           uint32 bytes |]
    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do host.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (prefix: string) = lintMsgs |> Seq.exists (fun m -> m.StartsWith(prefix))

    // 1. Gfx9.loadIb (top-level & nested) + DMA_DATA (SRC_SEL 0 & 3) read-fault propagation.
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u) // 2048 dw
    regs.Write(Gc.CP_ME_CNTL, 0u)

    // Top-level IB fault at unmapped VA 0x5000 followed by trailing WRITE_DATA sentinel.
    host.W32(pData, 0xDEAD_1B00u)
    regs.Write(Gc.SCRATCH_REG0, 0x1122_3344u)
    let rb0 = Array.concat [| ibPkt 0x5000UL 4; writePkt 0x2000UL 0xBAD0_1B01u |]
    writeDws pRing 0UL rb0
    let pkts0 = gfx.Packets
    regs.Write(Gc.CP_RB0_WPTR, uint32 rb0.Length)
    clock.Advance(1_000_000L)
    let gfxIbFaultOk =
        gfx.GfxFaulted &&
        gfx.Packets = pkts0 &&
        regs.Read(Gc.SCRATCH_REG0) = 0x1122_3344u &&
        host.R32(pData) = 0xDEAD_1B00u &&
        regs.Read(Gc.CP_RB0_RPTR) = 4u &&
        hasLint "HWLINT cp_ib_fault:"

    // Recover with a valid outer IB at VA 0x1000 that calls a faulted nested IB at VA 0x5000.
    // Trailing WRITE_DATA in the outer IB must NOT run once the nested IB fails to load.
    regs.Write(Gc.CP_RB0_RPTR, 0u)
    let outerIb = Array.concat [| ibPkt 0x5000UL 4; writePkt 0x2000UL 0xBAD0_1B02u |]
    writeDws pIb 0UL outerIb
    let rb1 = ibPkt 0x1000UL outerIb.Length
    writeDws pRing 0UL rb1
    let pkts1 = gfx.Packets
    regs.Write(Gc.CP_RB0_WPTR, uint32 rb1.Length)
    clock.Advance(1_000_000L)
    let gfxNestedIbFaultOk =
        gfx.GfxFaulted &&
        gfx.Packets = pkts1 &&
        host.R32(pData) = 0xDEAD_1B00u

    // DMA_DATA SRC_SEL=0 (read fault) and SRC_SEL=3 (read fault): dest must keep sentinel.
    host.W32(pData, 0xDEAD_BEEFu)
    let dma0 = dmaDataPkt 0 0 0x5000UL 0x2000UL 16
    writeDws pRing 16UL dma0
    regs.Write(Gc.CP_RB0_WPTR, uint32 (4 + dma0.Length))
    clock.Advance(1_000_000L)
    let gfxDma0FaultOk =
        gfx.GfxFaulted &&
        host.R32(pData) = 0xDEAD_BEEFu &&
        hasLint "HWLINT cp_dma_data_fault:"

    let dma3 = dmaDataPkt 3 3 0x5000UL 0x2000UL 16
    writeDws pRing 44UL dma3
    regs.Write(Gc.CP_RB0_WPTR, uint32 (4 + dma0.Length + dma3.Length))
    clock.Advance(1_000_000L)
    let gfxDma3FaultOk =
        gfx.GfxFaulted &&
        host.R32(pData) = 0xDEAD_BEEFu

    // Map VA 0x5000 and verify DMA_DATA SRC_SEL=3 recovers cleanly.
    setGart 5 (pFault ||| 1UL)
    host.W32(pFault, 0x5A6B_7C8Du)
    let dmaOkPkt = dmaDataPkt 3 3 0x5000UL 0x2000UL 4
    writeDws pRing 72UL dmaOkPkt
    regs.Write(Gc.CP_RB0_WPTR, uint32 (4 + dma0.Length + dma3.Length + dmaOkPkt.Length))
    clock.Advance(1_000_000L)
    let gfxDmaRecoverOk =
        not gfx.GfxFaulted &&
        host.R32(pData) = 0x5A6B_7C8Du
    setGart 5 0UL

    // 2. Psp10: GPCOM ring frame fault, cmdBuf fault, and LOAD_IP_FW read fault.
    setGart 0 0UL // unmap ring page VA 0x0000
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16) // INIT_GPCOM_RING
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspRingFaultOk =
        psp.Failures = 1 &&
        psp.Commands = 0 &&
        hasLint "HWLINT psp_ring_fault:"

    // Map ring page VA 0x0000; frame 0 points cmdMc to unmapped VA 0x5000.
    setGart 0 (pRing ||| 1UL)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        host.W64(pRing + off + 0UL, cmdMc)
        host.W64(pRing + off + 12UL, fenceMc)
        host.W32(pRing + off + 20UL, fenceVal)
    host.W32(pData, 0xCAFE_1111u)
    writePspFrame 0 0x5000UL 0x2000UL 0xF00Du
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspCmdFaultOk =
        psp.Failures = 2 &&
        psp.Commands = 0 &&
        host.R32(pData) = 0xCAFE_1111u &&
        hasLint "HWLINT psp_cmd_fault:"

    // Frame 1: valid SETUP_TMR at VA 0x1000 -> TMR at VA 0x3000 size 0x1000.
    for i = 0 to 255 do host.W32(pIb + uint64 (i * 4), 0u)
    host.W32(pIb + 8UL, 5u)      // SETUP_TMR
    host.W64(pIb + 28UL, 0x3000UL)
    host.W32(pIb + 36UL, 0x1000u)
    writePspFrame 1 0x1000UL 0x2000UL 0xF00Eu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspSetupOk = psp.Commands = 1 && host.R32(pData) = 0xF00Eu

    // Frame 2: LOAD_IP_FW from unmapped VA 0x5000 -> status 0xFFFF0005, TMR untouched, not loaded.
    for i = 0 to 255 do host.W32(pIb + uint64 (i * 4), 0u)
    host.W32(pTmr, 0xCAFE_2222u)
    host.W32(pIb + 8UL, 6u)      // LOAD_IP_FW
    host.W64(pIb + 28UL, 0x5000UL)
    host.W32(pIb + 36UL, 64u)
    host.W32(pIb + 40UL, uint32 PspFw.SDMA0)
    writePspFrame 2 0x1000UL 0x2000UL 0xF00Fu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspFwFaultOk =
        psp.Failures = 3 &&
        psp.Commands = 2 &&
        not (psp.Loaded PspFw.SDMA0) &&
        host.R32(pIb + 864UL) = 0xFFFF0005u &&
        host.R32(pTmr) = 0xCAFE_2222u &&
        host.R32(pData) = 0xF00Fu &&
        hasLint "HWLINT psp_fw_fault:"

    // 3. Vcn1 dec IB read fault (UVD_RBC_IB_SIZE).
    vcn.Firmware.Load()
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW, 0u)
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH, 0u)
    regs.Write(Vcn.UVD_RBC_RB_CNTL, 0u)
    regs.Write(Vcn.UVD_RBC_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_CONTEXT_ID, 0x7777_8888u)
    regs.Write(Vcn.UVD_SOFT_RESET, 0u)
    regs.Write(Vcn.UVD_VCPU_CNTL, 0x200u)
    let vcnPkt0 reg v = [| uint32 reg; v |]
    let vcnBatch =
        Array.concat
            [| vcnPkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW 0x5000u
               vcnPkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH 0u
               vcnPkt0 Vcn.UVD_LMI_RBC_IB_VMID 0u
               vcnPkt0 Vcn.UVD_RBC_IB_SIZE 4u |]
    writeDws pRing 0UL vcnBatch
    regs.Write(Vcn.UVD_RBC_RB_WPTR, uint32 vcnBatch.Length)
    clock.Advance(1_000_000L)
    let vcnFaultOk =
        regs.Read(Vcn.UVD_RBC_RB_RPTR) = uint32 vcnBatch.Length &&
        regs.Read(Vcn.UVD_CONTEXT_ID) = 0x7777_8888u &&
        hasLint "HWLINT vcn_ib_fault:"
    // Map VA 0x5000 with a valid dec IB that updates UVD_CONTEXT_ID.
    setGart 5 (pFault ||| 1UL)
    writeDws pFault 0UL (Array.concat [| vcnPkt0 Vcn.UVD_CONTEXT_ID 0x55AA_1234u; [| 0u; 0u |] |])
    writeDws pRing (uint64 (vcnBatch.Length * 4)) (vcnPkt0 Vcn.UVD_RBC_IB_SIZE 4u)
    regs.Write(Vcn.UVD_RBC_RB_WPTR, uint32 (vcnBatch.Length + 2))
    clock.Advance(1_000_000L)
    let vcnRecoverOk = regs.Read(Vcn.UVD_CONTEXT_ID) = 0x55AA_1234u
    setGart 5 0UL

    // 4. Smu10 TABLE_WATERMARKS read fault (does not clobber valid table, returns Result_Failed).
    let smuSend msg arg =
        regs.Write(Mp.MP1_SMN_C2PMSG_82, arg)
        regs.Write(Mp.MP1_SMN_C2PMSG_66, msg)
        regs.Read(Mp.MP1_SMN_C2PMSG_90)
    host.W32(pData, 0x1122_3344u)
    host.W32(pData + 120UL, 0xAABB_CCDDu)
    ignore (smuSend Ppsmc.SetDriverDramAddrHigh 0u)
    ignore (smuSend Ppsmc.SetDriverDramAddrLow 0x2000u)
    let smuLoadOk = smuSend Ppsmc.TransferTableDram2Smu Smu10Tables.TABLE_WATERMARKS = Ppsmc.Result_OK
    ignore (smuSend Ppsmc.SetDriverDramAddrLow 0x5000u) // unmapped VA
    let smuFaultResp = smuSend Ppsmc.TransferTableDram2Smu Smu10Tables.TABLE_WATERMARKS
    let smuFaultLint = hasLint "HWLINT smu_table_fault:"
    host.W32(pTmr, 0u)
    host.W32(pTmr + 120UL, 0u)
    ignore (smuSend Ppsmc.SetDriverDramAddrLow 0x3000u)
    let smuReadbackOk =
        smuSend Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_WATERMARKS = Ppsmc.Result_OK &&
        host.R32(pTmr) = 0x1122_3344u &&
        host.R32(pTmr + 120UL) = 0xAABB_CCDDu
    let smuOk = smuLoadOk && smuFaultResp = Ppsmc.Result_Failed && smuFaultLint && smuReadbackOk

    let gfxOk = gfxIbFaultOk && gfxNestedIbFaultOk && gfxDma0FaultOk && gfxDma3FaultOk && gfxDmaRecoverOk
    let pspOk = pspRingFaultOk && pspCmdFaultOk && pspSetupOk && pspFwFaultOk
    let vcnOk = vcnFaultOk && vcnRecoverOk
    check $"{chipName} Vega Gfx9/Psp10/Vcn1/Smu10 ReadBytes fault propagation"
        (gfxOk && pspOk && vcnOk && smuOk)
        $"gfx={gfxOk}({gfxIbFaultOk}/{gfxNestedIbFaultOk}/{gfxDma0FaultOk}/{gfxDma3FaultOk}/{gfxDmaRecoverOk}) psp={pspOk}({pspRingFaultOk}/{pspCmdFaultOk}/{pspSetupOk}/{pspFwFaultOk}) vcn={vcnOk}({vcnFaultOk}/{vcnRecoverOk}) smu={smuOk}({smuLoadOk}/{smuFaultResp:x}/{smuFaultLint}/{smuReadbackOk})"

let private testNavi22HqdSizeBoundsAndKiqPending () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let selectMec me pipe queue = (uint32 me <<< 2) ||| uint32 pipe ||| (uint32 queue <<< 8)
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeGfxPkt addr target v =
        mem.Write32(addr + 0UL, pm4Hdr 0x37u 3)
        mem.Write32(addr + 4UL, 2u <<< 8)
        mem.Write32(addr + 8UL, uint32 target)
        mem.Write32(addr + 12UL, uint32 (target >>> 32))
        mem.Write32(addr + 16UL, v)
    let hasUnmatchedDb (dwOff: int) =
        let needle = $"BAR2 write 0x{uint64 dwOff * 4UL:x}"
        logs |> Seq.exists (fun m -> m.Contains needle)

    let kiqRb = 0x1304_0000UL
    let scratch = 0x1305_0000UL
    writeGfxPkt kiqRb scratch 0x7100_0001u
    mem.Write32(scratch, 0u)

    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0x80u // KIQ = ME1, pipe 0, queue 0
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRb >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRb >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) ((1u <<< 30) ||| (0x30u <<< 2))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 5u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u

    // Invalid CP_HQD_PQ_CONTROL values outside [3..19] must clamp hqdSizeDw to 0 and keep kiqPending false.
    let mutable badOk = true
    let mutable dbIdx = 0x70
    for badShift in [| 0u; 2u; 20u; 62u; 63u |] do
        set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) badShift
        set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
        set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 5u
        set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
        db64 0x30 5UL
        let beforeCount = logs.Count
        db64 dbIdx 1UL
        let unmatched = logs.Count > beforeCount && hasUnmatchedDb dbIdx
        dbIdx <- dbIdx + 1
        if dev.HqdExecuted(1, 0, 0) <> 0L || dev.HqdFaulted(1, 0, 0) || mem.Read32 scratch <> 0u || not unmatched then
            badOk <- false

    // Min valid CP_HQD_PQ_CONTROL = 3 (16 dw = 64 B) executes cleanly.
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 3u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    db64 0x30 5UL
    let minOk =
        not (dev.HqdFaulted(1, 0, 0)) &&
        dev.HqdExecuted(1, 0, 0) = 1L &&
        dev.HqdRptr(1, 0, 0) = 5UL &&
        mem.Read32 scratch = 0x7100_0001u

    // Max valid CP_HQD_PQ_CONTROL = 19 (0x100000 dw = 4 MiB) executes cleanly.
    writeGfxPkt (kiqRb + 20UL) scratch 0x7100_0002u
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 19u
    db64 0x30 10UL
    let maxOk =
        not (dev.HqdFaulted(1, 0, 0)) &&
        dev.HqdExecuted(1, 0, 0) = 2L &&
        dev.HqdRptr(1, 0, 0) = 10UL &&
        mem.Read32 scratch = 0x7100_0002u

    check "Navi22 hqdSizeDw bounds & kiqPending invalid RB_SIZE guard"
        (badOk && minOk && maxOk)
        $"bad={badOk} min={minOk} max={maxOk}"

let private testVegaW20FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let host = TestHost(4 * 1048576)
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let vcn = Vcn1(ctx, gmc, ih)
    let smu = Smu10(ctx, gmc)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); vcn.Reset(); smu.Reset()

    let gartPt = 0x13_0000UL
    let pRing = 0x13_1000UL      // VA 0x0000
    let pIb = 0x13_2000UL        // VA 0x1000
    let pData = 0x13_3000UL      // VA 0x2000
    let pShm = 0x13_4000UL       // VA 0x3000
    let pPage4 = 0x13_5000UL     // VA 0x4000 (starts unmapped)
    let pPage5 = 0x13_6000UL     // VA 0x5000 (starts unmapped)
    let setGart idx pte = host.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 5u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pIb ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pShm ||| 1UL)
    setGart 4 0UL
    setGart 5 0UL

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do host.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Psp10 TA shared-buffer read & write faults (emit HWLINT, fail cleanly without advancing state).
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16) // INIT_GPCOM_RING
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        host.W64(pRing + off + 0UL, cmdMc)
        host.W64(pRing + off + 12UL, fenceMc)
        host.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do host.W32(pIb + uint64 (i * 4), 0u)

    // Frame 0: LOAD_TA registering unmapped shm VA 0x5000 -> session 1.
    clearCmd ()
    host.W32(pIb + 8UL, 1u) // LOAD_TA
    host.W32(pIb + 36UL, 64u)
    host.W64(pIb + 44UL, 0x5000UL) // cmd_buf_phy_addr (u+16/u+20)
    writePspFrame 0 0x1000UL 0x2000UL 0xA001u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspLoad1Ok = psp.Commands = 1 && psp.Failures = 0 && host.R32(pData) = 0xA001u

    // Frame 1: INVOKE_CMD (taCmd=1u) on unmapped shm VA 0x5000 -> read fault, no state advance.
    clearCmd ()
    host.W32(pData, 0xDEAD_A002u)
    host.W32(pIb + 8UL, 3u) // INVOKE_CMD
    host.W32(pIb + 28UL, 1u) // session 1
    host.W32(pIb + 32UL, 1u) // taCmd = 1 (QUERY_TA reads shm)
    writePspFrame 1 0x1000UL 0x2000UL 0xA002u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspTaReadFaultOk =
        psp.Commands = 1 &&
        psp.Failures = 1 &&
        host.R32(pData) = 0xDEAD_A002u &&
        hasLint "HWLINT psp_ta_fault: PSP: TA shared buffer read fault at 0x5000"

    // Map VA 0x5000 with QUERY_TA header (1, 1, 0) and retry the SAME frame -> advances cleanly.
    setGart 5 (pPage5 ||| 1UL)
    host.W32(pPage5 + 0UL, 1u)
    host.W32(pPage5 + 4UL, 1u)
    host.W32(pPage5 + 8UL, 0u)
    host.W32(pPage5 + 32UL, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspTaRetryOk =
        psp.Commands = 2 &&
        psp.Failures = 1 &&
        host.R32(pData) = 0xA002u &&
        host.R32(pPage5 + 4UL) = 0u &&
        host.R32(pPage5 + 32UL) = 0xABu

    // Frame 2: LOAD_TA registering cross-page shm VA 0x3FF8 (0x3FF8 mapped, 0x4000 unmapped) -> session 2.
    clearCmd ()
    host.W32(pIb + 8UL, 1u) // LOAD_TA
    host.W32(pIb + 36UL, 64u)
    host.W64(pIb + 44UL, 0x3FF8UL)
    writePspFrame 2 0x1000UL 0x2000UL 0xA003u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspLoad2Ok = psp.Commands = 3 && host.R32(pData) = 0xA003u

    // Frame 3: INVOKE_CMD (taCmd=2u) writes shm+8 (VA 0x4000, unmapped) -> write fault, no state advance.
    clearCmd ()
    host.W32(pData, 0xDEAD_A004u)
    host.W32(pIb + 8UL, 3u) // INVOKE_CMD
    host.W32(pIb + 28UL, 2u) // session 2
    host.W32(pIb + 32UL, 2u) // taCmd = 2 (writes shm+8 = 0)
    writePspFrame 3 0x1000UL 0x2000UL 0xA004u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let pspTaWriteFaultOk =
        psp.Commands = 3 &&
        psp.Failures = 2 &&
        host.R32(pData) = 0xDEAD_A004u &&
        hasLint "HWLINT psp_ta_fault: PSP: TA shared buffer write fault at 0x4000"

    // Map VA 0x4000 and retry frame 3 -> completes cleanly.
    setGart 4 (pPage4 ||| 1UL)
    host.W32(pPage4, 0xCAFE_9999u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let pspTaWriteRetryOk =
        psp.Commands = 4 &&
        psp.Failures = 2 &&
        host.R32(pData) = 0xA004u &&
        host.R32(pPage4) = 0u
    setGart 4 0UL
    setGart 5 0UL
    let pspOk = pspLoad1Ok && pspTaReadFaultOk && pspTaRetryOk && pspLoad2Ok && pspTaWriteFaultOk && pspTaWriteRetryOk

    // 2. Vcn1 oversized/negative UVD_RBC_IB_SIZE rejection, UVD_JRBC_IB_SIZE rejection/fault,
    //    and dec/enc/JPEG ring read faults.
    vcn.Firmware.Load()
    regs.Write(Vcn.UVD_SOFT_RESET, 0u)
    regs.Write(Vcn.UVD_VCPU_CNTL, 0x200u)
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW, 0u)
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH, 0u)
    regs.Write(Vcn.UVD_RBC_RB_CNTL, 0u)
    regs.Write(Vcn.UVD_RBC_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_CONTEXT_ID, 0x1357_2468u)
    let vcnPkt0 reg v = [| uint32 reg; v |]
    let badSizes =
        Array.concat
            [| vcnPkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW 0x1000u
               vcnPkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH 0u
               vcnPkt0 Vcn.UVD_LMI_RBC_IB_VMID 0u
               vcnPkt0 Vcn.UVD_RBC_IB_SIZE 0x0004_0001u   // > maxIbDwords (0x40000)
               vcnPkt0 Vcn.UVD_RBC_IB_SIZE 0x8000_0000u   // negative as int32
               vcnPkt0 Vcn.UVD_RBC_IB_SIZE 0xFFFF_FFFFu |] // -1 as int32
    writeDws pRing 0UL badSizes
    regs.Write(Vcn.UVD_RBC_RB_WPTR, uint32 badSizes.Length)
    clock.Advance(1_000_000L)
    let vcnBadIbSizeOk =
        regs.Read(Vcn.UVD_RBC_RB_RPTR) = uint32 badSizes.Length &&
        regs.Read(Vcn.UVD_CONTEXT_ID) = 0x1357_2468u &&
        hasLint "HWLINT vcn_ib_size:"

    // Enc0 ring read fault (base at unmapped VA 0x5000).
    regs.Write(Vcn.UVD_RB_BASE_LO, 0x5000u)
    regs.Write(Vcn.UVD_RB_BASE_HI, 0u)
    regs.Write(Vcn.UVD_RB_SIZE, 64u)
    regs.Write(Vcn.UVD_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_RB_WPTR, 4u)
    clock.Advance(1_000_000L)
    let vcnEncRingFaultOk =
        regs.Read(Vcn.UVD_RB_RPTR) = 0u &&
        vcn.Messages = 0L &&
        hasLint "HWLINT vcn_enc_ring_fault:"

    // Dec ring read fault (base at unmapped VA 0x5000).
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW, 0x5000u)
    regs.Write(Vcn.UVD_RBC_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_RBC_RB_WPTR, 2u)
    clock.Advance(1_000_000L)
    let vcnDecRingFaultOk =
        regs.Read(Vcn.UVD_RBC_RB_RPTR) = 0u &&
        hasLint "HWLINT vcn_dec_ring_fault:"

    // JPEG ring read fault (base at unmapped VA 0x5000).
    regs.Write(Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW, 0x5000u)
    regs.Write(Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_CNTL, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_WPTR, 2u)
    clock.Advance(1_000_000L)
    let vcnJpegRingFaultOk =
        regs.Read(Vcn.UVD_JRBC_RB_RPTR) = 0u &&
        hasLint "HWLINT vcn_jpeg_ring_fault:"

    // JPEG IB oversized/negative & read fault (valid ring at VA 0x0000).
    let pktJ reg v = [| uint32 reg; v |]
    regs.Write(Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW, 0u)
    regs.Write(Vcn.UVD_JRBC_STATUS, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_RPTR, 0u)
    let jpegBad =
        Array.concat
            [| pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_LOW 0x5000u
               pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_HIGH 0u
               pktJ Vcn.UVD_LMI_JPEG_VMID 0u
               pktJ Vcn.UVD_JRBC_IB_SIZE 0x8000_0000u
               pktJ Vcn.UVD_JRBC_IB_SIZE 4u |]
    writeDws pRing 0UL jpegBad
    regs.Write(Vcn.UVD_JRBC_RB_WPTR, uint32 jpegBad.Length)
    clock.Advance(1_000_000L)
    let vcnJpegIbOk =
        (regs.Read(Vcn.UVD_JRBC_STATUS) &&& 2u) = 0u &&
        regs.Read(Vcn.UVD_JRBC_RB_RPTR) = uint32 jpegBad.Length &&
        hasLint "HWLINT vcn_jpeg_ib_size:" &&
        hasLint "HWLINT vcn_jpeg_ib_fault:"
    let vcnOk = vcnBadIbSizeOk && vcnEncRingFaultOk && vcnDecRingFaultOk && vcnJpegRingFaultOk && vcnJpegIbOk

    // 3. Smu10 TransferTableSmu2Dram write fault returns Ppsmc.Result_Failed (0xFFu) with HWLINT.
    let smuSend msg arg =
        regs.Write(Mp.MP1_SMN_C2PMSG_82, arg)
        regs.Write(Mp.MP1_SMN_C2PMSG_66, msg)
        regs.Read(Mp.MP1_SMN_C2PMSG_90)
    host.W32(pData, 0x2233_4455u)
    ignore (smuSend Ppsmc.SetDriverDramAddrHigh 0u)
    ignore (smuSend Ppsmc.SetDriverDramAddrLow 0x2000u)
    let smuLoadOk = smuSend Ppsmc.TransferTableDram2Smu Smu10Tables.TABLE_WATERMARKS = Ppsmc.Result_OK
    ignore (smuSend Ppsmc.SetDriverDramAddrLow 0x5000u) // unmapped VA
    let smuDpmFault = smuSend Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_DPMCLOCKS
    let smuWmFault = smuSend Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_WATERMARKS
    let smuLintDpm = hasLint "HWLINT smu_table_fault: SMU: TABLE_DPMCLOCKS write fault at 0x5000"
    let smuLintWm = hasLint "HWLINT smu_table_fault: SMU: TABLE_WATERMARKS write fault at 0x5000"
    let smuOk =
        smuLoadOk &&
        smuDpmFault = 0xFFu &&
        smuWmFault = 0xFFu &&
        smuLintDpm &&
        smuLintWm

    // 4. Gfx9.runQueue fault-reset check: loadIb / DMA_DATA fault stays latched when no
    //    subsequent ring packet runs, and clears only when a subsequent ring packet executes.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let ibPkt va sz = [| pm4Hdr 0x3Fu 2; uint32 va; uint32 (va >>> 32); uint32 sz |]
    let dmaDataPkt srcSel dstSel srcVa dstVa bytes =
        [| pm4Hdr 0x50u 5
           ((uint32 srcSel <<< 29) ||| (uint32 dstSel <<< 20))
           uint32 srcVa; uint32 (srcVa >>> 32)
           uint32 dstVa; uint32 (dstVa >>> 32)
           uint32 bytes |]
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u) // 2048 dw
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    // loadIb fault -> idle ticks / same-wptr kick -> still faulted -> valid packet clears fault.
    let ibBad = ibPkt 0x5000UL 4
    writeDws pRing 0UL ibBad
    regs.Write(Gc.CP_RB0_WPTR, uint32 ibBad.Length)
    clock.Advance(1_000_000L)
    let ibFaultSet = gfx.GfxFaulted
    clock.Advance(5_000_000L)
    regs.Write(Gc.CP_RB0_WPTR, uint32 ibBad.Length) // avail = 0 (no subsequent packet)
    clock.Advance(5_000_000L)
    let ibFaultSticky = gfx.GfxFaulted
    host.W32(pData, 0u)
    let okPkt1 = writePkt 0x2000UL 0xC001_0001u
    writeDws pRing (uint64 (ibBad.Length * 4)) okPkt1
    regs.Write(Gc.CP_RB0_WPTR, uint32 (ibBad.Length + okPkt1.Length))
    clock.Advance(1_000_000L)
    let ibFaultCleared = not gfx.GfxFaulted && host.R32(pData) = 0xC001_0001u

    // DMA_DATA fault -> idle ticks / same-wptr kick -> still faulted -> valid packet clears fault.
    let offDma = ibBad.Length + okPkt1.Length
    let dmaBad = dmaDataPkt 0 0 0x5000UL 0x2000UL 16
    writeDws pRing (uint64 (offDma * 4)) dmaBad
    regs.Write(Gc.CP_RB0_WPTR, uint32 (offDma + dmaBad.Length))
    clock.Advance(1_000_000L)
    let dmaFaultSet = gfx.GfxFaulted && host.R32(pData) = 0xC001_0001u
    clock.Advance(5_000_000L)
    regs.Write(Gc.CP_RB0_WPTR, uint32 (offDma + dmaBad.Length)) // avail = 0 (no subsequent packet)
    clock.Advance(5_000_000L)
    let dmaFaultSticky = gfx.GfxFaulted
    let offOk2 = offDma + dmaBad.Length
    let okPkt2 = writePkt 0x2000UL 0xC001_0002u
    writeDws pRing (uint64 (offOk2 * 4)) okPkt2
    regs.Write(Gc.CP_RB0_WPTR, uint32 (offOk2 + okPkt2.Length))
    clock.Advance(1_000_000L)
    let dmaFaultCleared = not gfx.GfxFaulted && host.R32(pData) = 0xC001_0002u
    let gfxOk = ibFaultSet && ibFaultSticky && ibFaultCleared && dmaFaultSet && dmaFaultSticky && dmaFaultCleared

    check $"{chipName} Vega W20 Psp10/Vcn1/Smu10/Gfx9 fault & bounds paths"
        (pspOk && vcnOk && smuOk && gfxOk)
        $"psp={pspOk}({pspLoad1Ok}/{pspTaReadFaultOk}/{pspTaRetryOk}/{pspLoad2Ok}/{pspTaWriteFaultOk}/{pspTaWriteRetryOk}) vcn={vcnOk}({vcnBadIbSizeOk}/{vcnEncRingFaultOk}/{vcnDecRingFaultOk}/{vcnJpegRingFaultOk}/{vcnJpegIbOk}) smu={smuOk}({smuLoadOk}/{smuDpmFault:x}/{smuWmFault:x}/{smuLintDpm}/{smuLintWm}) gfx={gfxOk}({ibFaultSet}/{ibFaultSticky}/{ibFaultCleared}/{dmaFaultSet}/{dmaFaultSticky}/{dmaFaultCleared})"

let private testVegaW21FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteEnd > denyWriteStart && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let vcn = Vcn1(ctx, gmc, ih)
    psp.Bind(PspFw.VCN, vcn.Firmware)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); vcn.Reset()

    let gartPt = 0x14_0000UL
    let pRing = 0x14_1000UL      // VA 0x0000
    let pIb = 0x14_2000UL        // VA 0x1000
    let pData = 0x14_3000UL      // VA 0x2000
    let pShm = 0x14_4000UL       // VA 0x3000
    let pPage4 = 0x14_5000UL     // VA 0x4000 (starts unmapped)
    let pPage5 = 0x14_6000UL     // VA 0x5000 (starts unmapped)
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 5u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pIb ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pShm ||| 1UL)
    setGart 4 0UL
    setGart 5 0UL

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Psp10: copyToTmr write fault, response WriteBytes fault, fence Write32 fault.
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16) // INIT_GPCOM_RING
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pIb + uint64 (i * 4), 0u)

    // Frame 0: SETUP_TMR pointing at unmapped VA 0x5000 (size 0x2000).
    clearCmd ()
    rawHost.W32(pIb + 8UL, 5u) // SETUP_TMR
    rawHost.W64(pIb + 28UL, 0x5000UL)
    rawHost.W32(pIb + 36UL, 0x2000u)
    writePspFrame 0 0x1000UL 0x2000UL 0xB001u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspSetupOk = psp.Commands = 1 && psp.Failures = 0 && rawHost.R32(pData) = 0xB001u

    // Frame 1: LOAD_IP_FW VCN into unmapped TMR -> write fault, not loaded, tmrNext unchanged.
    clearCmd ()
    rawHost.W32(pData + 0x100UL, 0x56434E31u) // FW version dword
    rawHost.W32(pIb + 8UL, 6u) // LOAD_IP_FW
    rawHost.W64(pIb + 28UL, 0x2100UL)
    rawHost.W32(pIb + 36UL, 0x100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.VCN)
    writePspFrame 1 0x1000UL 0x2000UL 0xB002u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspTmrWriteFaultOk =
        psp.Commands = 2 &&
        psp.Failures = 1 &&
        not (psp.Loaded PspFw.VCN) &&
        not vcn.Firmware.Present &&
        rawHost.R32(pIb + 864UL) = 0xFFFF0005u &&
        rawHost.R32(pData) = 0xB002u &&
        hasLint "HWLINT psp_fw_fault: PSP: LOAD_IP_FW VCN write fault at 0x5000"

    // Frame 2: Map TMR page VA 0x5000 and load VCN FW -> lands at 0x5000 (proving tmrNext stayed 0).
    setGart 5 (pPage5 ||| 1UL)
    clearCmd ()
    rawHost.W32(pIb + 8UL, 6u)
    rawHost.W64(pIb + 28UL, 0x2100UL)
    rawHost.W32(pIb + 36UL, 0x100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.VCN)
    writePspFrame 2 0x1000UL 0x2000UL 0xB003u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspTmrRetryOk =
        psp.Commands = 3 &&
        psp.Failures = 1 &&
        psp.Loaded PspFw.VCN &&
        vcn.Firmware.Present &&
        (match psp.Firmware PspFw.VCN with Some fw -> fw.TmrMc = 0x5000UL && fw.Version = 0x56434E31u | None -> false) &&
        rawHost.R32(pIb + 864UL) = 0u &&
        rawHost.R32(pData) = 0xB003u

    // Frame 3: Response WriteBytes fault (deny write at pIb + 864).
    clearCmd ()
    rawHost.W32(pData, 0xDEAD_B004u)
    rawHost.W32(pIb + 8UL, 2u) // UNLOAD_TA (idempotent)
    rawHost.W32(pIb + 28UL, 99u)
    writePspFrame 3 0x1000UL 0x2000UL 0xB004u
    denyWriteStart <- pIb + 864UL
    denyWriteEnd <- pIb + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let pspRespFaultOk =
        psp.Failures = 2 &&
        rawHost.R32(pData) = 0xDEAD_B004u &&
        hasLint "HWLINT psp_resp_fault: PSP: response write fault at 0x1360"
    // Retry same frame 3 with writes enabled -> completes cleanly.
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let pspRespRetryOk =
        psp.Failures = 2 &&
        rawHost.R32(pData) = 0xB004u

    // Frame 4: Fence Write32 fault (unmapped VA 0x4000).
    clearCmd ()
    rawHost.W32(pIb + 8UL, 2u) // UNLOAD_TA (idempotent)
    rawHost.W32(pIb + 28UL, 99u)
    writePspFrame 4 0x1000UL 0x4000UL 0xB005u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let pspFenceFaultOk =
        psp.Failures = 3 &&
        hasLint "HWLINT psp_fence_fault: PSP: fence write fault at 0x4000"
    // Map VA 0x4000 and retry frame 4 -> completes cleanly.
    setGart 4 (pPage4 ||| 1UL)
    rawHost.W32(pPage4, 0xDEAD_B005u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let pspFenceRetryOk =
        psp.Failures = 3 &&
        rawHost.R32(pPage4) = 0xB005u
    setGart 4 0UL
    let pspOk = pspSetupOk && pspTmrWriteFaultOk && pspTmrRetryOk && pspRespFaultOk && pspRespRetryOk && pspFenceFaultOk && pspFenceRetryOk

    // 2. Vcn1: dec/enc/JPEG fence write faults, dec shift overflow (>= 25u), negative int rptr/wptr guards.
    regs.Write(Vcn.UVD_SOFT_RESET, 0u)
    regs.Write(Vcn.UVD_VCPU_CNTL, 0x200u)
    let pkt0 reg v = [| uint32 reg; v |]

    // Dec shift overflow guard (cntl = 25 and 31).
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW, 0u)
    regs.Write(Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH, 0u)
    regs.Write(Vcn.UVD_RBC_RB_RPTR, 0u)
    regs.Write(Vcn.UVD_RBC_RB_CNTL, 25u)
    regs.Write(Vcn.UVD_RBC_RB_WPTR, 4u)
    clock.Advance(1_000_000L)
    let decShift25Ok = regs.Read(Vcn.UVD_RBC_RB_RPTR) = 0u && hasLint "HWLINT vcn_dec_rb_size: VCN dec: invalid ring size shift 25"
    regs.Write(Vcn.UVD_RBC_RB_CNTL, 31u)
    regs.Write(Vcn.UVD_RBC_RB_WPTR, 6u)
    clock.Advance(1_000_000L)
    let decShift31Ok = regs.Read(Vcn.UVD_RBC_RB_RPTR) = 0u && hasLint "HWLINT vcn_dec_rb_size: VCN dec: invalid ring size shift 31"

    // Dec fence write fault + negative int rptr/wptr guard.
    regs.Write(Vcn.UVD_RBC_RB_CNTL, 0u) // sizeDw = 16
    regs.Write(Vcn.UVD_RBC_RB_RPTR, 0x8000_0000u)
    regs.Write(Vcn.UVD_CONTEXT_ID, 0xDEC0_0001u)
    let decFaultFence =
        Array.concat
            [| pkt0 Vcn.UVD_GPCOM_VCPU_DATA0 0x4000u
               pkt0 Vcn.UVD_GPCOM_VCPU_DATA1 0u
               pkt0 Vcn.UVD_GPCOM_VCPU_CMD 0u |]
    writeDws pRing 0UL decFaultFence
    regs.Write(Vcn.UVD_RBC_RB_WPTR, 0x8000_0000u + uint32 decFaultFence.Length)
    clock.Advance(1_000_000L)
    let vcnDecFenceFaultOk =
        vcn.Fences = 0L &&
        regs.Read(Vcn.UVD_RBC_RB_RPTR) = uint32 decFaultFence.Length &&
        hasLint "HWLINT vcn_dec_fence_fault: VCN dec: fence write fault at 0x4000"

    // Enc0 fence write fault + valid fence + negative int rptr/wptr guard.
    regs.Write(Vcn.UVD_RB_BASE_LO, 0u)
    regs.Write(Vcn.UVD_RB_BASE_HI, 0u)
    regs.Write(Vcn.UVD_RB_SIZE, 64u)
    regs.Write(Vcn.UVD_RB_RPTR, 0x8000_0000u)
    rawHost.W32(pData, 0u)
    let encCmds =
        [| 3u; 0x4000u; 0u; 0xE0C0_0000u
           3u; 0x2000u; 0u; 0xE0C0_0001u |]
    writeDws pRing 0UL encCmds
    regs.Write(Vcn.UVD_RB_WPTR, 0x8000_0000u + uint32 encCmds.Length)
    clock.Advance(1_000_000L)
    let vcnEncFenceFaultOk =
        vcn.Fences = 1L &&
        rawHost.R32(pData) = 0xE0C0_0001u &&
        regs.Read(Vcn.UVD_RB_RPTR) = uint32 encCmds.Length &&
        hasLint "HWLINT vcn_enc_fence_fault: VCN enc0: fence write fault at 0x4000"

    // JPEG fence write fault + valid fence + negative int rptr/wptr guard.
    regs.Write(Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW, 0u)
    regs.Write(Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_CNTL, 0u)
    regs.Write(Vcn.UVD_JRBC_RB_RPTR, 0x8000_0000u)
    let jpegCmds =
        Array.concat
            [| pkt0 Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_LOW 0x4000u
               pkt0 Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_HIGH 0u
               pkt0 Vcn.UVD_JPEG_GPCOM_DATA0 0x9999_0001u
               pkt0 Vcn.UVD_JPEG_GPCOM_CMD 8u
               pkt0 Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_LOW 0x2000u
               pkt0 Vcn.UVD_JPEG_GPCOM_DATA0 0x9999_0002u
               pkt0 Vcn.UVD_JPEG_GPCOM_CMD 8u |]
    writeDws pRing 0UL jpegCmds
    regs.Write(Vcn.UVD_JRBC_RB_WPTR, 0x8000_0000u + uint32 jpegCmds.Length)
    clock.Advance(1_000_000L)
    let vcnJpegFenceFaultOk =
        vcn.Fences = 2L &&
        rawHost.R32(pData) = 0x9999_0002u &&
        regs.Read(Vcn.UVD_JRBC_RB_RPTR) = uint32 jpegCmds.Length &&
        hasLint "HWLINT vcn_jpeg_fence_fault: JPEG: fence write fault at 0x4000"
    let vcnOk = decShift25Ok && decShift31Ok && vcnDecFenceFaultOk && vcnEncFenceFaultOk && vcnJpegFenceFaultOk

    // 3. Gfx9: COND_EXEC read fault (ring & IB), DMA_DATA write fault,
    //    and Faulted preserved across Wait and Partial retries of the same batch.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let condExecPkt va skip = [| pm4Hdr 0x22u 3; uint32 va; uint32 (va >>> 32); 0u; uint32 skip |]
    let ibPkt va sz = [| pm4Hdr 0x3Fu 2; uint32 va; uint32 (va >>> 32); uint32 sz |]
    let waitRegMemPkt va refVal = [| pm4Hdr 0x3Cu 5; (1u <<< 4) ||| 3u; uint32 va; uint32 (va >>> 32); refVal; 0xFFFF_FFFFu; 4u |]
    let dmaDataPkt srcSel dstSel srcVa dstVa bytes =
        [| pm4Hdr 0x50u 5
           ((uint32 srcSel <<< 29) ||| (uint32 dstSel <<< 20))
           uint32 srcVa; uint32 (srcVa >>> 32)
           uint32 dstVa; uint32 (dstVa >>> 32)
           uint32 bytes |]
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u) // 2048 dw
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    // 3a. COND_EXEC read fault on ring: body is NOT executed, rptr skips past body, Faulted = true.
    rawHost.W32(pData, 0xAAAA_0001u)
    let ceRing = Array.append (condExecPkt 0x4000UL 5) (writePkt 0x2000UL 0xBAD0_0001u)
    writeDws pRing 0UL ceRing
    regs.Write(Gc.CP_RB0_WPTR, uint32 ceRing.Length)
    clock.Advance(1_000_000L)
    let ceRingFaultOk =
        gfx.GfxFaulted &&
        rawHost.R32(pData) = 0xAAAA_0001u &&
        regs.Read(Gc.CP_RB0_RPTR) = uint32 ceRing.Length &&
        hasLint "HWLINT cp_cond_exec_fault: CP gfx: COND_EXEC read fault at 0x4000"

    // 3b. COND_EXEC read fault inside IB: IB aborts and stops ring before trailing WRITE_DATA.
    let mutable off = ceRing.Length
    let ceIbBody = Array.append (condExecPkt 0x4000UL 5) (writePkt 0x2000UL 0xBAD0_0002u)
    writeDws pIb 0UL ceIbBody
    let ceIbRing = Array.append (ibPkt 0x1000UL ceIbBody.Length) (writePkt 0x2000UL 0xBAD0_0003u)
    writeDws pRing (uint64 (off * 4)) ceIbRing
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + ceIbRing.Length))
    clock.Advance(1_000_000L)
    let ceIbFaultOk =
        gfx.GfxFaulted &&
        rawHost.R32(pData) = 0xAAAA_0001u &&
        regs.Read(Gc.CP_RB0_RPTR) = uint32 (off + 4)

    // Advance ring base cleanly to reset rptr/fault state.
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)
    regs.Write(Gc.CP_RB0_WPTR, 0u)
    off <- 0

    // 3c. DMA_DATA destination write fault.
    lintMsgs.Clear()
    let dmaWrBad = dmaDataPkt 2 0 0x12345678UL 0x4000UL 16
    writeDws pRing 0UL dmaWrBad
    regs.Write(Gc.CP_RB0_WPTR, uint32 dmaWrBad.Length)
    clock.Advance(1_000_000L)
    let dmaWrFaultOk =
        gfx.GfxFaulted &&
        hasLint "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA write fault at 0x4000"

    // 3d. runQueue preserves Faulted across Wait retry of the same batch.
    off <- dmaWrBad.Length
    rawHost.W32(pData, 0u)
    let waitBatch = Array.append (dmaDataPkt 2 0 0x11112222UL 0x4000UL 8) (waitRegMemPkt 0x2000UL 0x55AA_1111u)
    writeDws pRing (uint64 (off * 4)) waitBatch
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + waitBatch.Length))
    clock.Advance(1_000_000L)
    let waitSet = gfx.GfxFaulted
    clock.Advance(5_000_000L) // Wait retry while still unmet
    clock.Advance(5_000_000L)
    let waitSticky = gfx.GfxFaulted
    rawHost.W32(pData, 0x55AA_1111u) // Satisfy WAIT_REG_MEM
    clock.Advance(5_000_000L)
    let waitDoneStillFaulted = gfx.GfxFaulted && regs.Read(Gc.CP_RB0_RPTR) = uint32 (off + waitBatch.Length)
    off <- off + waitBatch.Length
    let okAfterWait = writePkt 0x2000UL 0x1234_5678u
    writeDws pRing (uint64 (off * 4)) okAfterWait
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + okAfterWait.Length))
    clock.Advance(1_000_000L)
    let waitCleared = not gfx.GfxFaulted && rawHost.R32(pData) = 0x1234_5678u

    // 3e. runQueue preserves Faulted across Partial retry of the same batch.
    off <- off + okAfterWait.Length
    let partWrite = writePkt 0x2000UL 0x7788_99AAu
    let partBatch = Array.append (dmaDataPkt 2 0 0x33334444UL 0x4000UL 8) partWrite
    writeDws pRing (uint64 (off * 4)) (Array.sub partBatch 0 (7 + 2)) // only 2 of 5 dw of WRITE_DATA
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + 7 + 2))
    clock.Advance(1_000_000L)
    let partSet = gfx.GfxFaulted && rawHost.R32(pData) = 0x1234_5678u
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + 7 + 2)) // re-kick while still Partial
    clock.Advance(1_000_000L)
    let partSticky = gfx.GfxFaulted && rawHost.R32(pData) = 0x1234_5678u
    writeDws pRing (uint64 ((off + 7) * 4)) partWrite // finish remaining 3 dw
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + partBatch.Length))
    clock.Advance(1_000_000L)
    let partDoneStillFaulted = gfx.GfxFaulted && rawHost.R32(pData) = 0x7788_99AAu
    off <- off + partBatch.Length
    let okAfterPart = writePkt 0x2000UL 0x1122_3344u
    writeDws pRing (uint64 (off * 4)) okAfterPart
    regs.Write(Gc.CP_RB0_WPTR, uint32 (off + okAfterPart.Length))
    clock.Advance(1_000_000L)
    let partCleared = not gfx.GfxFaulted && rawHost.R32(pData) = 0x1122_3344u

    let gfxOk =
        ceRingFaultOk && ceIbFaultOk && dmaWrFaultOk &&
        waitSet && waitSticky && waitDoneStillFaulted && waitCleared &&
        partSet && partSticky && partDoneStillFaulted && partCleared

    check $"{chipName} Vega W21 Psp10/Vcn1/Gfx9 write/read/shift/retry fault paths"
        (pspOk && vcnOk && gfxOk)
        $"psp={pspOk}({pspSetupOk}/{pspTmrWriteFaultOk}/{pspTmrRetryOk}/{pspRespFaultOk}/{pspRespRetryOk}/{pspFenceFaultOk}/{pspFenceRetryOk}) vcn={vcnOk}({decShift25Ok}/{decShift31Ok}/{vcnDecFenceFaultOk}/{vcnEncFenceFaultOk}/{vcnJpegFenceFaultOk}) gfx={gfxOk}({ceRingFaultOk}/{ceIbFaultOk}/{dmaWrFaultOk}/{waitSet}/{waitSticky}/{waitDoneStillFaulted}/{waitCleared}/{partSet}/{partSticky}/{partDoneStillFaulted}/{partCleared})"

let private testVegaW22FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteEnd > denyWriteStart && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); sdma.Reset()

    let gartPt = 0x15_0000UL
    let pRing = 0x15_1000UL      // VA 0x0000
    let pIb = 0x15_2000UL        // VA 0x1000
    let pData = 0x15_3000UL      // VA 0x2000
    let pShm = 0x15_4000UL       // VA 0x3000
    // VA 0x4000 unmapped
    let pTmr0 = 0x15_5000UL      // VA 0x5000
    let pTmr1 = 0x15_6000UL      // VA 0x6000
    let pFwSrc0 = 0x15_7000UL    // VA 0x7000
    let pFwSrc1 = 0x15_8000UL    // VA 0x8000
    let pKiqRing = 0x15_9000UL   // VA 0x9000
    let pMqd = 0x15_A000UL       // VA 0xA000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 10u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pIb ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pShm ||| 1UL)
    setGart 4 0UL
    setGart 5 (pTmr0 ||| 1UL)
    setGart 6 (pTmr1 ||| 1UL)
    setGart 7 (pFwSrc0 ||| 1UL)
    setGart 8 (pFwSrc1 ||| 1UL)
    setGart 9 (pKiqRing ||| 1UL)
    setGart 10 (pMqd ||| 1UL)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Psp10: unaligned TMR underflow guard + LOAD_TA idempotent retry after resp/fence write fault.
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pIb + uint64 (i * 4), 0u)

    // SETUP_TMR with unaligned size 0x1500 at VA 0x5000 (pages 5 and 6 mapped).
    clearCmd ()
    rawHost.W32(pIb + 8UL, 5u) // SETUP_TMR
    rawHost.W64(pIb + 28UL, 0x5000UL)
    rawHost.W32(pIb + 36UL, 0x1500u)
    writePspFrame 0 0x1000UL 0x2000UL 0xC001u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)

    // Load 0x1100 bytes -> succeeds, tmrNext rounds up to 0x2000 > tmrSize (0x1500).
    clearCmd ()
    rawHost.W32(pFwSrc0, 0x1122_3344u)
    rawHost.W32(pIb + 8UL, 6u) // LOAD_IP_FW
    rawHost.W64(pIb + 28UL, 0x7000UL)
    rawHost.W32(pIb + 36UL, 0x1100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.SDMA0)
    writePspFrame 1 0x1000UL 0x2000UL 0xC002u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspFirstFwOk = psp.Loaded PspFw.SDMA0 && rawHost.R32(pIb + 864UL) = 0u

    // Second LOAD_IP_FW (0x100 bytes): previously underflowed tmrSize - tmrNext! Must fail with 0xFFFF0005u.
    clearCmd ()
    rawHost.W32(pIb + 8UL, 6u)
    rawHost.W64(pIb + 28UL, 0x7000UL)
    rawHost.W32(pIb + 36UL, 0x100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.RLC_G)
    writePspFrame 2 0x1000UL 0x2000UL 0xC003u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspTmrNoUnderflowOk =
        not (psp.Loaded PspFw.RLC_G) &&
        rawHost.R32(pIb + 864UL) = 0xFFFF0005u &&
        rawHost.R32(pData) = 0xC003u

    // LOAD_TA response write fault -> rollback session id so retry gets session 1 (no leak), no double-count.
    let cmdsBeforeTa = psp.Commands
    clearCmd ()
    rawHost.W32(pIb + 8UL, 1u) // LOAD_TA
    rawHost.W32(pIb + 36UL, 64u)
    rawHost.W64(pIb + 44UL, 0x3000UL) // shm VA 0x3000
    writePspFrame 3 0x1000UL 0x2000UL 0xC004u
    denyWriteStart <- pIb + 864UL
    denyWriteEnd <- pIb + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let taRespFaultOk = psp.Commands = cmdsBeforeTa && hasLint "HWLINT psp_resp_fault:"
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let taRespRetrySid = rawHost.R32(pIb + 868UL)
    let taRespRetryOk = psp.Commands = cmdsBeforeTa + 1 && taRespRetrySid = 1u && rawHost.R32(pData) = 0xC004u

    // LOAD_TA fence write fault -> response wrote sid 2, fence fault rolls back so retry ALSO gets sid 2!
    clearCmd ()
    rawHost.W32(pIb + 8UL, 1u) // LOAD_TA
    rawHost.W32(pIb + 36UL, 64u)
    rawHost.W64(pIb + 44UL, 0x3000UL)
    writePspFrame 4 0x1000UL 0x4000UL 0xC005u // unmapped fence VA 0x4000
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let taFenceFaultSid = rawHost.R32(pIb + 868UL)
    let taFenceFaultOk = taFenceFaultSid = 2u && psp.Commands = cmdsBeforeTa + 1 && hasLint "HWLINT psp_fence_fault:"
    // Fix fence address in frame 4 and retry -> same sid 2, commands = +2.
    writePspFrame 4 0x1000UL 0x2000UL 0xC005u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let taFenceRetrySid = rawHost.R32(pIb + 868UL)
    let taFenceRetryOk = taFenceRetrySid = 2u && psp.Commands = cmdsBeforeTa + 2 && rawHost.R32(pData) = 0xC005u

    // INVOKE_CMD on session 2 (QUERY_TA) uses shm registered on committed retry!
    rawHost.W32(pShm + 0UL, 1u); rawHost.W32(pShm + 4UL, 1u); rawHost.W32(pShm + 8UL, 0u); rawHost.W32(pShm + 32UL, 0u)
    clearCmd ()
    rawHost.W32(pIb + 8UL, 3u) // INVOKE_CMD
    rawHost.W32(pIb + 28UL, 2u)
    rawHost.W32(pIb + 32UL, 1u)
    writePspFrame 5 0x1000UL 0x2000UL 0xC006u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    let taInvokeOk = rawHost.R32(pShm + 4UL) = 0u && rawHost.R32(pShm + 32UL) = 0xABu
    let pspOk = pspFirstFwOk && pspTmrNoUnderflowOk && taRespFaultOk && taRespRetryOk && taFenceFaultOk && taFenceRetryOk && taInvokeOk

    // 2. Gfx9: short COND_EXEC + remaining unchecked reads/writes + reportRptr + KIQ mapQueue wptr/unmapQueue MQD wb + QUERY_STATUS.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let condExecShortPkt () = [| pm4Hdr 0x22u 2; 0x2000u; 0u; 0u |] // len = 4 (< 5)
    let waitRegMemPkt va refVal = [| pm4Hdr 0x3Cu 5; (1u <<< 4) ||| 3u; uint32 va; uint32 (va >>> 32); refVal; 0xFFFF_FFFFu; 4u |]
    let waitRegMem64Pkt va = [| pm4Hdr 0x93u 7; (1u <<< 4) ||| 3u; uint32 va; uint32 (va >>> 32); 1u; 0u; 0xFFFF_FFFFu; 0xFFFF_FFFFu; 4u |]
    let copyDataMemPkt srcVa dstVa = [| pm4Hdr 0x40u 4; (1u <<< 8) ||| 1u; uint32 srcVa; uint32 (srcVa >>> 32); uint32 dstVa; uint32 (dstVa >>> 32) |]
    let releaseMemPkt va = [| pm4Hdr 0x49u 5; 0u; (1u <<< 29) ||| (2u <<< 24); uint32 va; uint32 (va >>> 32); 0xDEADu; 0u |]
    let eopPkt va = [| pm4Hdr 0x47u 4; 0u; uint32 va; (uint32 (va >>> 32) &&& 0xFFFFu) ||| (1u <<< 29) ||| (2u <<< 24); 0xBEEFu; 0u |]
    let setPredPkt va = [| pm4Hdr 0x20u 2; (4u <<< 16); uint32 va; uint32 (va >>> 32) |]
    let condIbPkt va = [| pm4Hdr 0x3Fu 12; (1u <<< 0) ||| (3u <<< 8); uint32 va; uint32 (va >>> 32); 0xFFFFu; 0u; 1u; 0u; 0x1000u; 0u; 4u; 0x1000u; 0u; 4u |]
    let mapQueuePkt me pipe queue db mqd wptr =
        [| pm4Hdr 0xA2u 5
           ((1u <<< 29) ||| (uint32 (me - 1) <<< 18) ||| (uint32 pipe <<< 16) ||| (uint32 queue <<< 13))
           (uint32 db <<< 2)
           uint32 mqd; uint32 (mqd >>> 32)
           uint32 wptr; uint32 (wptr >>> 32) |]
    let unmapQueuePkt db = [| pm4Hdr 0xA3u 4; (1u <<< 29); (uint32 db <<< 2); 0u; 0u; 0u |]
    let queryStatusPkt va = [| pm4Hdr 0xA4u 5; 0u; 0u; uint32 va; uint32 (va >>> 32); 0x1111u; 0x2222u |]

    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_INT_CNTL_RING0, 1u <<< 26)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    let mutable gOff = 0
    let runGfx (pkts: uint32[]) =
        writeDws pRing (uint64 (gOff * 4)) pkts
        gOff <- gOff + pkts.Length
        regs.Write(Gc.CP_RB0_WPTR, uint32 gOff)
        clock.Advance(1_000_000L)

    // 2a. Short COND_EXEC on ring (len = 4) -> Faulted, trailing write aborted.
    rawHost.W32(pData, 0xCAFE_1111u)
    runGfx (Array.append (condExecShortPkt ()) (writePkt 0x2000UL 0xBAD0_0001u))
    let gShortCeOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xCAFE_1111u && hasLint "HWLINT pm4_cond_exec:"

    // 2b. WAIT_REG_MEM read fault.
    lintMsgs.Clear()
    runGfx (waitRegMemPkt 0x4000UL 0x1234u)
    let gWaitOk = gfx.GfxFaulted && hasLint "HWLINT cp_wait_fault: CP gfx: WAIT_REG_MEM read fault at 0x4000"

    // 2c. WAIT_REG_MEM64 read fault.
    lintMsgs.Clear()
    runGfx (waitRegMem64Pkt 0x4000UL)
    let gWait64Ok = gfx.GfxFaulted && hasLint "HWLINT cp_wait_fault: CP gfx: WAIT_REG_MEM64 read fault at 0x4000"

    // 2d. COPY_DATA read fault does NOT overwrite dst, and write fault sets Faulted.
    lintMsgs.Clear()
    rawHost.W32(pData, 0x55AA_66BBu)
    runGfx (copyDataMemPkt 0x4000UL 0x2000UL)
    let gCopyRdOk = gfx.GfxFaulted && rawHost.R32(pData) = 0x55AA_66BBu && hasLint "HWLINT cp_copy_data_fault: CP gfx: COPY_DATA read fault at 0x4000"
    lintMsgs.Clear()
    runGfx (copyDataMemPkt 0x2000UL 0x4000UL)
    let gCopyWrOk = gfx.GfxFaulted && hasLint "HWLINT cp_copy_data_fault: CP gfx: COPY_DATA write fault at 0x4000"

    // 2e. RELEASE_MEM write fault suppresses EOP.
    lintMsgs.Clear()
    let eopsBefore = gfx.Eops
    runGfx (releaseMemPkt 0x4000UL)
    let gRelMemOk = gfx.GfxFaulted && gfx.Eops = eopsBefore && hasLint "HWLINT cp_release_mem_fault:"

    // 2f. EVENT_WRITE_EOP write fault suppresses EOP.
    lintMsgs.Clear()
    runGfx (eopPkt 0x4000UL)
    let gEopOk = gfx.GfxFaulted && gfx.Eops = eopsBefore && hasLint "HWLINT cp_eop_fault:"

    // 2g. SET_PREDICATION read fault.
    lintMsgs.Clear()
    runGfx (setPredPkt 0x4000UL)
    let gPredOk = gfx.GfxFaulted && hasLint "HWLINT cp_predication_fault:"

    // 2h. WRITE_DATA write fault.
    lintMsgs.Clear()
    runGfx (writePkt 0x4000UL 0x9999u)
    let gWriteDataOk = gfx.GfxFaulted && hasLint "HWLINT cp_write_data_fault:"

    // 2i. COND_IB read fault.
    lintMsgs.Clear()
    runGfx (condIbPkt 0x4000UL)
    let gCondIbOk = gfx.GfxFaulted && hasLint "HWLINT cp_cond_ib_fault:"

    // 2j. reportRptr writeback fault.
    lintMsgs.Clear()
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x4000u)
    runGfx [| pm4Hdr 0x10u 0 |]
    let gRptrWbOk = gfx.GfxFaulted && hasLint "HWLINT cp_rptr_fault:"
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)

    // 2k. KIQ: MAP_QUEUES wptrAddr read fault, QUERY_STATUS write fault, unmapQueue MQD writeback fault.
    for i = 0 to 255 do rawHost.W32(pMqd + uint64 (i * 4), 0u)
    rawHost.W32(pMqd + uint64 (Gc.CP_MQD_BASE_ADDR - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0xA000u)
    rawHost.W32(pMqd + uint64 (Gc.CP_MQD_BASE_ADDR_HI - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0u)
    rawHost.W32(pMqd + uint64 (Gc.CP_HQD_PQ_BASE - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0u)
    rawHost.W32(pMqd + uint64 (Gc.CP_HQD_PQ_BASE_HI - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0u)
    rawHost.W32(pMqd + uint64 (Gc.CP_HQD_PQ_CONTROL - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 10u)
    rawHost.W32(pMqd + uint64 (Gc.CP_HQD_VMID - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0u)
    regs.Write(Gc.CP_MEC_CNTL, 0u)
    regs.Write(Gc.RLC_CP_SCHEDULERS, (1u <<< 5) ||| (0u <<< 3) ||| 0u) // KIQ = 1.0.0
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2)) // select me=1, pipe=0, queue=0
    regs.Write(Gc.CP_HQD_PQ_BASE, 0x9000u >>> 8)
    regs.Write(Gc.CP_HQD_PQ_BASE_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_CONTROL, 10u)
    regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_DOORBELL_CONTROL, (0x30u <<< 2) ||| (1u <<< 30))
    regs.Write(Gc.CP_HQD_VMID, 0u)
    regs.Write(Gc.CP_HQD_ACTIVE, 1u)

    lintMsgs.Clear()
    let kiqMapBad = mapQueuePkt 1 0 1 0x40 0xA000UL 0x4000UL
    writeDws pKiqRing 0UL kiqMapBad
    ignore (gfx.Doorbell(0x30, uint64 kiqMapBad.Length))
    clock.Advance(1_000_000L)
    let gKiqWptrOk =
        gfx.HqdFaulted(1, 0, 0) &&
        gfx.HqdFaulted(1, 0, 1) &&
        hasLint "HWLINT kiq_wptr_fault: KIQ: wptr read fault at 0x4000"

    lintMsgs.Clear()
    let kOff1 = kiqMapBad.Length
    let kiqQueryBad = queryStatusPkt 0x4000UL
    writeDws pKiqRing (uint64 (kOff1 * 4)) kiqQueryBad
    ignore (gfx.Doorbell(0x30, uint64 (kOff1 + kiqQueryBad.Length)))
    clock.Advance(1_000_000L)
    let gKiqQueryOk = gfx.HqdFaulted(1, 0, 0) && hasLint "HWLINT cp_query_status_fault:"

    lintMsgs.Clear()
    let kOff2 = kOff1 + kiqQueryBad.Length
    let kiqUnmap = unmapQueuePkt 0x40
    writeDws pKiqRing (uint64 (kOff2 * 4)) kiqUnmap
    denyWriteStart <- pMqd
    denyWriteEnd <- pMqd + 4096UL
    ignore (gfx.Doorbell(0x30, uint64 (kOff2 + kiqUnmap.Length)))
    clock.Advance(1_000_000L)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let gKiqUnmapWbOk = gfx.HqdFaulted(1, 0, 1) && hasLint "HWLINT kiq_mqd_wb_fault:"

    let gfxOk =
        gShortCeOk && gWaitOk && gWait64Ok && gCopyRdOk && gCopyWrOk &&
        gRelMemOk && gEopOk && gPredOk && gWriteDataOk && gCondIbOk &&
        gRptrWbOk && gKiqWptrOk && gKiqQueryOk && gKiqUnmapWbOk

    // 3. Sdma4: unchecked read/write faults + POLL/IB abort + retrying fault preservation.
    sdma.Firmware.Load()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x3000u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (1u <<< 12) ||| (8u <<< 1) ||| 1u) // 1024 B ring
    regs.Write(Sdma0.SDMA0_GFX_IB_CNTL, 0x101u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)
    let mutable sOff = 0
    let runSdma (pkts: uint32[]) =
        writeDws pRing (uint64 (sOff * 4)) pkts
        sOff <- (sOff + pkts.Length) % 256
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, uint32 (sOff * 4))
        clock.Advance(1_000_000L)

    lintMsgs.Clear()
    runSdma [| 2u; 0x4000u; 0u; 0u; 0x1234_5678u |] // WRITE_LINEAR 1 dw
    let sWriteOk = sdma.Faulted && hasLint "HWLINT sdma_write_fault:"

    lintMsgs.Clear()
    runSdma [| 5u; 0x4000u; 0u; 0xDEADu |] // FENCE
    let sFenceOk = sdma.Faulted && hasLint "HWLINT sdma_fence_fault:"

    lintMsgs.Clear()
    runSdma [| 1u; 3u; 0u; 0x2000u; 0u; 0x4000u; 0u |] // COPY_LINEAR 4 B
    let sCopyOk = sdma.Faulted && hasLint "HWLINT sdma_copy_fault:"

    lintMsgs.Clear()
    runSdma [| (2u <<< 30) ||| 11u; 0x4000u; 0u; 0x55u; 3u |] // CONST_FILL 4 B
    let sFillOk = sdma.Faulted && hasLint "HWLINT sdma_fill_fault:"

    lintMsgs.Clear()
    runSdma [| 12u; 0x4000u; 0u; 1u; 0u; 0x2000u; 0u; 0x1000u; 0u; 0u |] // PTEPDE GEN
    let sPteGenOk = sdma.Faulted && hasLint "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE GEN"

    lintMsgs.Clear()
    runSdma [| (1u <<< 8) ||| 12u; 0x4000u; 0u; 0x2000u; 0u; 0xFFFFu; 0u; 0u |] // PTEPDE COPY
    let sPteCopyOk = sdma.Faulted && hasLint "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE COPY"

    lintMsgs.Clear()
    runSdma [| (1u <<< 8) ||| 13u; 0x4000u; 0u |] // TIMESTAMP GET
    let sTsOk = sdma.Faulted && hasLint "HWLINT sdma_timestamp_fault:"

    // POLL_REGMEM read fault aborts trailing FENCE.
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_BBBBu)
    runSdma [| 0x8000_0008u ||| (3u <<< 28); 0x4000u; 0u; 1u; 0xFFFFu; 4u
               5u; 0x2000u; 0u; 0xBAD0_0001u |]
    let sPollOk = sdma.Faulted && rawHost.R32(pData) = 0xAAAA_BBBBu && hasLint "HWLINT sdma_poll_fault:"

    // INDIRECT IB read fault latches faulted & emits HWLINT (and continues ring per SDMA4 contract).
    lintMsgs.Clear()
    rawHost.W32(pData, 0u)
    runSdma [| 4u; 0x4000u; 0u; 4u; 0u; 0u
               5u; 0x2000u; 0u; 0x0000_E220u |]
    let sIbOk = sdma.Faulted && rawHost.R32(pData) = 0x0000_E220u && hasLint "HWLINT sdma_ib_fault:"

    // writeRptr fault.
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x4000u)
    runSdma [| 0u |] // NOP
    let sRptrOk = sdma.Faulted && hasLint "HWLINT sdma_rptr_fault:"
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x3000u)

    // Faulted preserved across Block retry (WRITE_LINEAR fault + POLL_REGMEM waiting on pData).
    rawHost.W32(pData, 0u)
    runSdma [| 2u; 0x4000u; 0u; 0u; 0x1111u
               0x8000_0008u ||| (3u <<< 28); 0x2000u; 0u; 0x7777u; 0xFFFFu; 4u |]
    let sRetrySet = sdma.Faulted
    clock.Advance(5_000_000L) // Block retry
    let sRetrySticky = sdma.Faulted
    rawHost.W32(pData, 0x7777u)
    clock.Advance(5_000_000L)
    let sRetryDoneFaulted = sdma.Faulted
    runSdma [| 0u |] // clean NOP clears fault on next batch
    let sRetryCleared = not sdma.Faulted

    let sdmaOk =
        sWriteOk && sFenceOk && sCopyOk && sFillOk && sPteGenOk && sPteCopyOk &&
        sTsOk && sPollOk && sIbOk && sRptrOk &&
        sRetrySet && sRetrySticky && sRetryDoneFaulted && sRetryCleared

    // 4. Ih4: ring IV write fault and wptr writeback fault.
    regs.Write(Osssys.IH_RB_BASE, uint32 (pShm >>> 8))
    regs.Write(Osssys.IH_RB_BASE_HI, uint32 (pShm >>> 40))
    regs.Write(Osssys.IH_RB_WPTR_ADDR_LO, uint32 pData)
    regs.Write(Osssys.IH_RB_WPTR_ADDR_HI, uint32 (pData >>> 32))
    regs.Write(Osssys.IH_RB_WPTR, 0u)
    regs.Write(Osssys.IH_RB_RPTR, 0u)
    regs.Write(Osssys.IH_RB_CNTL, (1u <<< 17) ||| (1u <<< 8) ||| (8u <<< 1) ||| 1u) // 1024 B

    lintMsgs.Clear()
    denyWriteStart <- pShm
    denyWriteEnd <- pShm + 32UL
    ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let ihRingFaultOk =
        ih.Posted = 0L && ih.Dropped = 1L &&
        regs.Read(Osssys.IH_RB_WPTR) = 0u &&
        hasLint "HWLINT ih_ring_fault:"

    lintMsgs.Clear()
    denyWriteStart <- pData
    denyWriteEnd <- pData + 4UL
    ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let ihWbFaultOk =
        ih.Posted = 1L && ih.Dropped = 1L &&
        regs.Read(Osssys.IH_RB_WPTR) = 32u &&
        hasLint "HWLINT ih_wb_fault:"
    let ihOk = ihRingFaultOk && ihWbFaultOk

    check $"{chipName} Vega W22 Psp10/Gfx9/Sdma4/Ih4 fault & idempotency paths"
        (pspOk && gfxOk && sdmaOk && ihOk)
        $"psp={pspOk}({pspFirstFwOk}/{pspTmrNoUnderflowOk}/{taRespFaultOk}/{taRespRetryOk}/{taFenceFaultOk}/{taFenceRetryOk}/{taInvokeOk}) gfx={gfxOk}({gShortCeOk}/{gWaitOk}/{gWait64Ok}/{gCopyRdOk}/{gCopyWrOk}/{gRelMemOk}/{gEopOk}/{gPredOk}/{gWriteDataOk}/{gCondIbOk}/{gRptrWbOk}/{gKiqWptrOk}/{gKiqQueryOk}/{gKiqUnmapWbOk}) sdma={sdmaOk}({sWriteOk}/{sFenceOk}/{sCopyOk}/{sFillOk}/{sPteGenOk}/{sPteCopyOk}/{sTsOk}/{sPollOk}/{sIbOk}/{sRptrOk}/{sRetrySet}/{sRetrySticky}/{sRetryDoneFaulted}/{sRetryCleared}) ih={ihOk}({ihRingFaultOk}/{ihWbFaultOk})"

let testVegaW23FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteEnd > denyWriteStart && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); sdma.Reset()
    psp.Bind(PspFw.SDMA0, sdma.Firmware)
    let rlcSlot = FwSlot("RLC_G")
    psp.Bind(PspFw.RLC_G, rlcSlot)

    let gartPt = 0x16_0000UL
    let pRing = 0x16_1000UL      // VMID0 VA 0x0000
    let pIb = 0x16_2000UL        // VMID0 VA 0x1000
    let pData = 0x16_3000UL      // VMID0 VA 0x2000
    let pShm = 0x16_4000UL       // VMID0 VA 0x3000
    // VMID0 VA 0x4000 unmapped
    let pTmr0 = 0x16_5000UL      // VMID0 VA 0x5000
    let pTmr1 = 0x16_6000UL      // VMID0 VA 0x6000
    let pFwSrc = 0x16_7000UL     // VMID0 VA 0x7000
    let pKiqRing1 = 0x16_8000UL  // VMID1 VA 0x0000
    let pMqd1 = 0x16_9000UL      // VMID1 VA 0x1000
    let pCompRing1 = 0x16_A000UL // VMID1 VA 0x2000
    let vmid1Pt = 0x16_B000UL
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 8u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pIb ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pShm ||| 1UL)
    setGart 4 0UL
    setGart 5 (pTmr0 ||| 1UL)
    setGart 6 (pTmr1 ||| 1UL)
    setGart 7 (pFwSrc ||| 1UL)
    // VMID1 flat page table (depth=0) in GFXHUB: VA 0x0000 -> pKiqRing1, 0x1000 -> pMqd1, 0x2000 -> pCompRing1.
    rawHost.W64(vmid1Pt + 0UL, pKiqRing1 ||| 1UL)
    rawHost.W64(vmid1Pt + 8UL, pMqd1 ||| 1UL)
    rawHost.W64(vmid1Pt + 16UL, pCompRing1 ||| 1UL)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + 2, uint32 vmid1Pt)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + 2, uint32 (vmid1Pt >>> 32))
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + 2, 3u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_CNTL + 1, 1u) // ENABLE_CONTEXT, depth=0
    let r64 a = uint64 (rawHost.R32 a) ||| (uint64 (rawHost.R32 (a + 4UL)) <<< 32)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Psp10: LOAD_IP_FW rollback/idempotency on resp & fence fault + UNLOAD_TA retry idempotency.
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pIb + uint64 (i * 4), 0u)

    // Frame 0: SETUP_TMR at VA 0x5000, size 0x2000.
    clearCmd ()
    rawHost.W32(pIb + 8UL, 5u)
    rawHost.W64(pIb + 28UL, 0x5000UL)
    rawHost.W32(pIb + 36UL, 0x2000u)
    writePspFrame 0 0x1000UL 0x2000UL 0xD001u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)

    // Frame 1: LOAD_IP_FW SDMA0 with response write fault -> NOT loaded, fwSlot NOT set, tmrNext NOT advanced.
    let cmds0 = psp.Commands
    clearCmd ()
    rawHost.W32(pFwSrc, 0x5344_4D41u)
    rawHost.W32(pIb + 8UL, 6u)
    rawHost.W64(pIb + 28UL, 0x7000UL)
    rawHost.W32(pIb + 36UL, 0x100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.SDMA0)
    writePspFrame 1 0x1000UL 0x2000UL 0xD002u
    lintMsgs.Clear()
    denyWriteStart <- pIb + 864UL
    denyWriteEnd <- pIb + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let pspFwRespFaultOk =
        not (psp.Loaded PspFw.SDMA0) &&
        not sdma.Firmware.Present &&
        psp.Commands = cmds0 &&
        hasLint "HWLINT psp_resp_fault:"
    // Retry frame 1 -> lands at TMR 0x5000 (proving tmrNext stayed 0).
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let pspFwRespRetryOk =
        psp.Loaded PspFw.SDMA0 &&
        sdma.Firmware.Present &&
        psp.Commands = cmds0 + 1 &&
        (match psp.Firmware PspFw.SDMA0 with Some fw -> fw.TmrMc = 0x5000UL && fw.Version = 0x5344_4D41u | None -> false) &&
        rawHost.R32(pData) = 0xD002u

    // Frame 2: LOAD_IP_FW RLC_G with fence write fault -> NOT loaded, fwSlot NOT set, tmrNext stayed 0x1000.
    clearCmd ()
    rawHost.W32(pFwSrc, 0x524C_4347u)
    rawHost.W32(pIb + 8UL, 6u)
    rawHost.W64(pIb + 28UL, 0x7000UL)
    rawHost.W32(pIb + 36UL, 0x100u)
    rawHost.W32(pIb + 40UL, uint32 PspFw.RLC_G)
    writePspFrame 2 0x1000UL 0x4000UL 0xD003u // unmapped fence
    lintMsgs.Clear()
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspFwFenceFaultOk =
        not (psp.Loaded PspFw.RLC_G) &&
        not rlcSlot.Present &&
        psp.Commands = cmds0 + 1 &&
        hasLint "HWLINT psp_fence_fault:"
    // Fix fence VA and retry frame 2 -> lands at TMR 0x6000 (proving tmrNext stayed 0x1000).
    writePspFrame 2 0x1000UL 0x2000UL 0xD003u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let pspFwFenceRetryOk =
        psp.Loaded PspFw.RLC_G &&
        rlcSlot.Present &&
        psp.Commands = cmds0 + 2 &&
        (match psp.Firmware PspFw.RLC_G with Some fw -> fw.TmrMc = 0x6000UL && fw.Version = 0x524C_4347u | None -> false) &&
        rawHost.R32(pData) = 0xD003u

    // Frame 3: LOAD_TA session 1 with shm at VA 0x3000.
    clearCmd ()
    rawHost.W32(pIb + 8UL, 1u)
    rawHost.W32(pIb + 36UL, 64u)
    rawHost.W64(pIb + 44UL, 0x3000UL)
    writePspFrame 3 0x1000UL 0x2000UL 0xD004u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let taLoadedSid = rawHost.R32(pIb + 868UL)

    // Frame 4: UNLOAD_TA session 1 with response write fault -> session/taShared still alive!
    let cmdsBeforeUnload = psp.Commands
    let failsBeforeUnload = psp.Failures
    clearCmd ()
    rawHost.W32(pIb + 8UL, 2u)
    rawHost.W32(pIb + 28UL, taLoadedSid)
    writePspFrame 4 0x1000UL 0x2000UL 0xD005u
    denyWriteStart <- pIb + 864UL
    denyWriteEnd <- pIb + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let unloadRespFaultOk = psp.Commands = cmdsBeforeUnload && psp.Failures = failsBeforeUnload + 1

    // Prove taShared is still intact after resp fault by invoking QUERY_TA on slot 4.
    rawHost.W32(pShm + 0UL, 1u); rawHost.W32(pShm + 4UL, 1u); rawHost.W32(pShm + 8UL, 0u); rawHost.W32(pShm + 32UL, 0u)
    clearCmd ()
    rawHost.W32(pIb + 8UL, 3u)
    rawHost.W32(pIb + 28UL, taLoadedSid)
    rawHost.W32(pIb + 32UL, 1u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let stillAliveAfterRespFault = rawHost.R32(pShm + 4UL) = 0u && rawHost.R32(pShm + 32UL) = 0xABu

    // Frame 5: UNLOAD_TA session 1 with fence write fault -> session/taShared still alive!
    let cmdsBeforeUnloadFence = psp.Commands
    let failsBeforeUnloadFence = psp.Failures
    clearCmd ()
    rawHost.W32(pIb + 8UL, 2u)
    rawHost.W32(pIb + 28UL, taLoadedSid)
    writePspFrame 5 0x1000UL 0x4000UL 0xD006u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    let unloadFenceFaultOk = psp.Commands = cmdsBeforeUnloadFence && psp.Failures = failsBeforeUnloadFence + 1

    // Fix fence on slot 5 and retry UNLOAD_TA -> commits cleanly.
    writePspFrame 5 0x1000UL 0x2000UL 0xD006u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    let unloadFenceRetryOk = psp.Commands = cmdsBeforeUnloadFence + 1 && rawHost.R32(pIb + 864UL) = 0u && rawHost.R32(pData) = 0xD006u

    // Frame 6: INVOKE_CMD after committed UNLOAD_TA does NOT touch shm (taShared removed on commit).
    rawHost.W32(pShm + 0UL, 1u); rawHost.W32(pShm + 4UL, 1u); rawHost.W32(pShm + 8UL, 0u); rawHost.W32(pShm + 32UL, 0x55u)
    clearCmd ()
    rawHost.W32(pIb + 8UL, 3u)
    rawHost.W32(pIb + 28UL, taLoadedSid)
    rawHost.W32(pIb + 32UL, 1u)
    writePspFrame 6 0x1000UL 0x2000UL 0xD007u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 112u)
    let invokeAfterUnloadClean = rawHost.R32(pShm + 4UL) = 1u && rawHost.R32(pShm + 32UL) = 0x55u

    // Frame 7: Repeat UNLOAD_TA on already-unloaded session -> idempotent status 0.
    clearCmd ()
    rawHost.W32(pIb + 8UL, 2u)
    rawHost.W32(pIb + 28UL, taLoadedSid)
    writePspFrame 7 0x1000UL 0x2000UL 0xD008u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 128u)
    let unloadRepeatOk = rawHost.R32(pIb + 864UL) = 0u && rawHost.R32(pData) = 0xD008u

    let pspOk =
        pspFwRespFaultOk && pspFwRespRetryOk && pspFwFenceFaultOk && pspFwFenceRetryOk &&
        unloadRespFaultOk && stillAliveAfterRespFault && unloadFenceFaultOk && unloadFenceRetryOk &&
        invokeAfterUnloadClean && unloadRepeatOk

    // 2. Gfx9: short WRITE_DATA / WAIT_REG_MEM / COPY_DATA guards + unmapQueue MQD writeback VMID.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let mapQueuePkt me pipe queue db mqd wptr =
        [| pm4Hdr 0xA2u 5
           ((1u <<< 29) ||| (uint32 (me - 1) <<< 18) ||| (uint32 pipe <<< 16) ||| (uint32 queue <<< 13))
           (uint32 db <<< 2)
           uint32 mqd; uint32 (mqd >>> 32)
           uint32 wptr; uint32 (wptr >>> 32) |]
    let unmapQueuePkt db = [| pm4Hdr 0xA3u 4; (1u <<< 29); (uint32 db <<< 2); 0u; 0u; 0u |]

    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0x3000u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    let mutable gOff = 0
    let runGfx (pkts: uint32[]) =
        writeDws pRing (uint64 (gOff * 4)) pkts
        gOff <- gOff + pkts.Length
        regs.Write(Gc.CP_RB0_WPTR, uint32 gOff)
        clock.Advance(1_000_000L)

    // 2a. Short WRITE_DATA (cnt=0, cnt=1).
    let resetGfxRing () =
        gOff <- 0
        regs.Write(Gc.CP_RB0_WPTR, 0u)
        regs.Write(Gc.CP_RB0_BASE, 0u) // resets rptr, faulted, retrying
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_0001u)
    runGfx (Array.append [| pm4Hdr 0x37u 0; 0u |] (writePkt 0x2000UL 0xBAD0_0001u))
    let gShortWd0Ok = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_0001u && hasLint "HWLINT pm4_write_data:"
    resetGfxRing ()
    rawHost.W32(pData, 0xAAAA_0002u)
    runGfx (Array.append [| pm4Hdr 0x37u 1; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_0002u))
    let gShortWd1Ok = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_0002u

    // 2b. Short WAIT_REG_MEM (len=5, cnt=3).
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_0003u)
    runGfx (Array.append [| pm4Hdr 0x3Cu 3; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_0003u))
    let gShortWrmOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_0003u && hasLint "HWLINT pm4_wait_reg_mem:"

    // 2c. Short COPY_DATA (len=5, cnt=3).
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_0004u)
    runGfx (Array.append [| pm4Hdr 0x40u 3; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_0004u))
    let gShortCdOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_0004u && hasLint "HWLINT pm4_copy_data:"

    // 2d. unmapQueue MQD writeback uses caller VMID (KIQ on VMID1) & saved MqdVmid (MMIO dequeue).
    for i = 0 to 255 do
        rawHost.W32(pMqd1 + uint64 (i * 4), 0u)
        rawHost.W32(pIb + uint64 (i * 4), 0x7777_8888u) // VMID0 canary at VA 0x1000
    rawHost.W32(pMqd1 + 128UL * 4UL, 0x1000u) // CP_MQD_BASE_ADDR (VA 0x1000 in VMID1)
    rawHost.W32(pMqd1 + 129UL * 4UL, 0u)      // CP_MQD_BASE_ADDR_HI
    rawHost.W32(pMqd1 + uint64 (Gc.CP_HQD_PQ_BASE - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0x2000u >>> 8)
    rawHost.W32(pMqd1 + uint64 (Gc.CP_HQD_PQ_BASE_HI - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 0u)
    rawHost.W32(pMqd1 + uint64 (Gc.CP_HQD_PQ_CONTROL - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 10u)
    rawHost.W32(pMqd1 + uint64 (Gc.CP_HQD_VMID - Gc.CP_MQD_BASE_ADDR + 128) * 4UL, 1u)
    // Put 2 one-dw NOPs in compute ring (VMID1 VA 0x2000).
    rawHost.W32(pCompRing1 + 0UL, pm4Hdr 0x10u 0x3FFF)
    rawHost.W32(pCompRing1 + 4UL, pm4Hdr 0x10u 0x3FFF)

    regs.Write(Gc.CP_MEC_CNTL, 0u)
    regs.Write(Gc.RLC_CP_SCHEDULERS, (1u <<< 5)) // KIQ = 1.0.0
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2))     // select 1.0.0
    regs.Write(Gc.CP_HQD_PQ_BASE, 0u)            // VMID1 VA 0x0000 -> pKiqRing1
    regs.Write(Gc.CP_HQD_PQ_BASE_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_CONTROL, 10u)
    regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 0u)
    regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
    regs.Write(Gc.CP_HQD_PQ_DOORBELL_CONTROL, (0x30u <<< 2) ||| (1u <<< 30))
    regs.Write(Gc.CP_HQD_VMID, 1u)               // KIQ runs in VMID1
    regs.Write(Gc.CP_HQD_ACTIVE, 1u)

    let mutable kOff = 0
    let runKiq (pkts: uint32[]) =
        writeDws pKiqRing1 (uint64 (kOff * 4)) pkts
        kOff <- kOff + pkts.Length
        ignore (gfx.Doorbell(0x30, uint64 kOff))
        clock.Advance(1_000_000L)

    // Map 1.0.1 from VMID1 VA 0x1000, ring wptr=2, unmap via KIQ UNMAP_QUEUES.
    runKiq (mapQueuePkt 1 0 1 0x40 0x1000UL 0UL)
    ignore (gfx.Doorbell(0x40, 2UL))
    clock.Advance(1_000_000L)
    runKiq (unmapQueuePkt 0x40)
    let gUnmapVmid1KiqOk =
        rawHost.R32(pMqd1 + 138UL * 4UL) = 2u &&
        r64 (pMqd1 + 182UL * 4UL) = 2UL &&
        rawHost.R32(pIb + 138UL * 4UL) = 0x7777_8888u

    // Re-map 1.0.1 via KIQ VMID1, advance to 4, unmap via MMIO CP_HQD_DEQUEUE_REQUEST -> writes to pMqd1, not pIb.
    rawHost.W32(pMqd1 + 138UL * 4UL, 0u)
    rawHost.W64(pMqd1 + 182UL * 4UL, 0UL)
    rawHost.W32(pCompRing1 + 8UL, pm4Hdr 0x10u 0x3FFF)
    rawHost.W32(pCompRing1 + 12UL, pm4Hdr 0x10u 0x3FFF)
    runKiq (mapQueuePkt 1 0 1 0x40 0x1000UL 0UL)
    ignore (gfx.Doorbell(0x40, 4UL))
    clock.Advance(1_000_000L)
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2) ||| (1u <<< 8)) // select 1.0.1 (me=1, pipe=0, queue=1)
    regs.Write(Gc.CP_HQD_DEQUEUE_REQUEST, 1u)
    let gUnmapVmid1MmioOk =
        rawHost.R32(pMqd1 + 138UL * 4UL) = 4u &&
        r64 (pMqd1 + 182UL * 4UL) = 4UL &&
        rawHost.R32(pIb + 138UL * 4UL) = 0x7777_8888u

    // Unmap VMID1 MQD PTE and verify KIQ UNMAP_QUEUES fault reports (vmid 1).
    runKiq (mapQueuePkt 1 0 1 0x40 0x1000UL 0UL)
    rawHost.W64(vmid1Pt + 8UL, 0UL)
    lintMsgs.Clear()
    runKiq (unmapQueuePkt 0x40)
    let gUnmapVmid1FaultOk =
        gfx.HqdFaulted(1, 0, 1) &&
        hasLint "HWLINT kiq_mqd_wb_fault:" &&
        hasLint "(vmid 1)"

    let gfxOk = gShortWd0Ok && gShortWd1Ok && gShortWrmOk && gShortCdOk && gUnmapVmid1KiqOk && gUnmapVmid1MmioOk && gUnmapVmid1FaultOk

    // 3. Sdma4: unaligned rptr guard + distinct read/write lint keys on same VMID.
    sdma.Firmware.Load()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x3000u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (1u <<< 12) ||| (8u <<< 1) ||| 1u) // 1024 B ring
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)

    // 3a. Unaligned rptr = 2 (even when wptr = 2) -> faulted + HWLINT.
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 1u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR, 2u)
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 8u)
    clock.Advance(1_000_000L)
    let sAlignFaultOk = sdma.Faulted && hasLint "HWLINT sdma_ring_fault: SDMA0: unaligned ring rptr 0x2"

    // 3b. Distinct :align vs :read keys on same VMID 0 (subsequent ring read fault NOT suppressed).
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0x4000u >>> 8) // resets rptr to 0, unmapped ring VA 0x4000
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 4u)
    clock.Advance(1_000_000L)
    let sRingReadDistinctOk = sdma.Faulted && hasLint "HWLINT sdma_ring_fault: SDMA0: ring read fault at 0x4000"

    // Reset ring to valid VA 0x0000 for packet fault tests.
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 0u)
    let mutable sOff = 0
    let runSdma (pkts: uint32[]) =
        writeDws pRing (uint64 (sOff * 4)) pkts
        sOff <- (sOff + pkts.Length) % 256
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, uint32 (sOff * 4))
        clock.Advance(1_000_000L)

    // 3c. Distinct linear copy read vs write keys on VMID 0.
    lintMsgs.Clear()
    runSdma [| 1u; 3u; 0u; 0x4000u; 0u; 0x2000u; 0u |]
    let sCopyLinRdOk = sdma.Faulted && hasLint "HWLINT sdma_copy_fault: SDMA0: linear copy read fault at 0x4000"
    lintMsgs.Clear()
    runSdma [| 1u; 3u; 0u; 0x2000u; 0u; 0x4000u; 0u |]
    let sCopyLinWrOk = sdma.Faulted && hasLint "HWLINT sdma_copy_fault: SDMA0: linear copy write fault at 0x4000"

    // 3d. Distinct subwindow copy read vs write keys on VMID 0.
    let subwinPkt src dst = [| (4u <<< 8) ||| 1u; uint32 src; uint32 (src >>> 32); 0u; 0u; 0u; uint32 dst; uint32 (dst >>> 32); 0u; 0u; 0u; 0u; 0u |]
    lintMsgs.Clear()
    runSdma (subwinPkt 0x4000UL 0x2000UL)
    let sCopySubRdOk = sdma.Faulted && hasLint "HWLINT sdma_copy_fault: SDMA0: subwindow copy read fault at 0x4000"
    lintMsgs.Clear()
    runSdma (subwinPkt 0x2000UL 0x4000UL)
    let sCopySubWrOk = sdma.Faulted && hasLint "HWLINT sdma_copy_fault: SDMA0: subwindow copy write fault at 0x4000"

    // 3e. Distinct PTEPDE GEN / COPY read / COPY write keys on VMID 0.
    lintMsgs.Clear()
    runSdma [| 12u; 0x4000u; 0u; 1u; 0u; 0x2000u; 0u; 0x1000u; 0u; 0u |]
    let sPteGenOk = sdma.Faulted && hasLint "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE GEN write fault"
    lintMsgs.Clear()
    runSdma [| (1u <<< 8) ||| 12u; 0x4000u; 0u; 0x2000u; 0u; 0xFFFFu; 0u; 0u |]
    let sPteCopyRdOk = sdma.Faulted && hasLint "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE COPY read fault"
    lintMsgs.Clear()
    runSdma [| (1u <<< 8) ||| 12u; 0x2000u; 0u; 0x4000u; 0u; 0xFFFFu; 0u; 0u |]
    let sPteCopyWrOk = sdma.Faulted && hasLint "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE COPY write fault"

    let sdmaOk =
        sAlignFaultOk && sRingReadDistinctOk &&
        sCopyLinRdOk && sCopyLinWrOk && sCopySubRdOk && sCopySubWrOk &&
        sPteGenOk && sPteCopyRdOk && sPteCopyWrOk

    check $"{chipName} Vega W23 Psp10/Gfx9/Sdma4 rollback, length guards, VMID wb & align/lint paths"
        (pspOk && gfxOk && sdmaOk)
        $"psp={pspOk}({pspFwRespFaultOk}/{pspFwRespRetryOk}/{pspFwFenceFaultOk}/{pspFwFenceRetryOk}/{unloadRespFaultOk}/{stillAliveAfterRespFault}/{unloadFenceFaultOk}/{unloadFenceRetryOk}/{invokeAfterUnloadClean}/{unloadRepeatOk}) gfx={gfxOk}({gShortWd0Ok}/{gShortWd1Ok}/{gShortWrmOk}/{gShortCdOk}/{gUnmapVmid1KiqOk}/{gUnmapVmid1MmioOk}/{gUnmapVmid1FaultOk}) sdma={sdmaOk}({sAlignFaultOk}/{sRingReadDistinctOk}/{sCopyLinRdOk}/{sCopyLinWrOk}/{sCopySubRdOk}/{sCopySubWrOk}/{sPteGenOk}/{sPteCopyRdOk}/{sPteCopyWrOk})"

let testVegaW24FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteEnd > denyWriteStart && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); sdma.Reset()
    psp.Bind(PspFw.SDMA0, sdma.Firmware)
    let rlcSlot = FwSlot("RLC_G")
    let meSlot = FwSlot("CP_ME")
    let pfpSlot = FwSlot("CP_PFP")
    psp.Bind(PspFw.RLC_G, rlcSlot)
    psp.Bind(PspFw.CP_ME, meSlot)
    psp.Bind(PspFw.CP_PFP, pfpSlot)

    let gartPt = 0x17_0000UL
    let pRing = 0x17_1000UL      // VMID0 VA 0x0000
    let pCmd = 0x17_2000UL       // VMID0 VA 0x1000
    let pData = 0x17_3000UL      // VMID0 VA 0x2000
    let pKiqRing = 0x17_4000UL   // VMID0 VA 0x3000
    // VMID0 VA 0x4000 unmapped
    let pTmr0 = 0x17_5000UL      // VMID0 VA 0x5000
    let pTmr1 = 0x17_6000UL      // VMID0 VA 0x6000
    let pFwSrc = 0x17_7000UL     // VMID0 VA 0x7000
    let pTmrAlt = 0x17_8000UL    // VMID0 VA 0x8000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 9u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pKiqRing ||| 1UL)
    setGart 4 0UL
    setGart 5 (pTmr0 ||| 1UL)
    setGart 6 (pTmr1 ||| 1UL)
    setGart 7 (pFwSrc ||| 1UL)
    setGart 8 (pTmrAlt ||| 1UL)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Gfx9: remaining packet-length guards for fixed dw reads (gfx ring + KIQ).
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let releaseMemPkt va v = [| pm4Hdr 0x49u 5; 0u; (1u <<< 29); uint32 va; uint32 (va >>> 32); v; 0u |]
    let eopPkt va v = [| pm4Hdr 0x47u 4; 0u; uint32 va; (uint32 (va >>> 32) &&& 0xFFFFu) ||| (1u <<< 29); v; 0u |]

    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    let mutable gOff = 0
    let resetGfxRing () =
        gOff <- 0
        regs.Write(Gc.CP_RB0_WPTR, 0u)
        regs.Write(Gc.CP_RB0_BASE, 0u)
    let runGfx (pkts: uint32[]) =
        writeDws pRing (uint64 (gOff * 4)) pkts
        gOff <- gOff + pkts.Length
        regs.Write(Gc.CP_RB0_WPTR, uint32 gOff)
        clock.Advance(1_000_000L)

    // 1a. Short RELEASE_MEM (0x49u, len=6 < 7).
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1001u)
    runGfx (Array.append [| pm4Hdr 0x49u 4; 0u; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1001u))
    let gShortRelMemOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_1001u && hasLint "HWLINT pm4_release_mem:"

    // 1b. Short EVENT_WRITE_EOP (0x47u, len=5 < 6).
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1002u)
    runGfx (Array.append [| pm4Hdr 0x47u 3; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1002u))
    let gShortEopOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_1002u && hasLint "HWLINT pm4_event_write_eop:"

    // 1c. Short DMA_DATA (0x50u, len=6 < 7).
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1003u)
    runGfx (Array.append [| pm4Hdr 0x50u 4; 0u; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1003u))
    let gShortDmaDataOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_1003u && hasLint "HWLINT pm4_dma_data:"

    // 1d. Valid-length RELEASE_MEM (len=7) and EVENT_WRITE_EOP (len=6) still execute cleanly.
    resetGfxRing ()
    rawHost.W32(pData, 0u)
    rawHost.W32(pData + 8UL, 0u)
    runGfx (Array.append (releaseMemPkt 0x2000UL 0x5AFE_0001u) (eopPkt 0x2008UL 0x5AFE_0002u))
    let gValidFenceOk =
        not gfx.GfxFaulted &&
        rawHost.R32(pData) = 0x5AFE_0001u &&
        rawHost.R32(pData + 8UL) = 0x5AFE_0002u

    // 1e-1g. Short MAP_QUEUES (0xA2u, len=6 < 7), UNMAP_QUEUES (0xA3u, len=5 < 6), QUERY_STATUS (0xA4u, len=6 < 7) on KIQ.
    regs.Write(Gc.CP_MEC_CNTL, 0u)
    regs.Write(Gc.RLC_CP_SCHEDULERS, (1u <<< 5))
    regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2))
    let mutable kOff = 0
    let resetKiqRing () =
        kOff <- 0
        regs.Write(Gc.CP_HQD_ACTIVE, 0u)
        regs.Write(Gc.CP_HQD_PQ_BASE, 0x3000u >>> 8)
        regs.Write(Gc.CP_HQD_PQ_BASE_HI, 0u)
        regs.Write(Gc.CP_HQD_PQ_CONTROL, 10u)
        regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
        regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 0u)
        regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
        regs.Write(Gc.CP_HQD_PQ_DOORBELL_CONTROL, (0x30u <<< 2) ||| (1u <<< 30))
        regs.Write(Gc.CP_HQD_VMID, 0u)
        regs.Write(Gc.CP_HQD_ACTIVE, 1u)
    let runKiq (pkts: uint32[]) =
        writeDws pKiqRing (uint64 (kOff * 4)) pkts
        kOff <- kOff + pkts.Length
        ignore (gfx.Doorbell(0x30, uint64 kOff))
        clock.Advance(1_000_000L)

    resetKiqRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1004u)
    runKiq (Array.append [| pm4Hdr 0xA2u 4; 0u; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1004u))
    let gShortMapOk = gfx.HqdFaulted(1, 0, 0) && rawHost.R32(pData) = 0xAAAA_1004u && hasLint "HWLINT pm4_map_queues:"

    resetKiqRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1005u)
    runKiq (Array.append [| pm4Hdr 0xA3u 3; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1005u))
    let gShortUnmapOk = gfx.HqdFaulted(1, 0, 0) && rawHost.R32(pData) = 0xAAAA_1005u && hasLint "HWLINT pm4_unmap_queues:"

    resetKiqRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_1006u)
    runKiq (Array.append [| pm4Hdr 0xA4u 4; 0u; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_1006u))
    let gShortQueryOk = gfx.HqdFaulted(1, 0, 0) && rawHost.R32(pData) = 0xAAAA_1006u && hasLint "HWLINT pm4_query_status:"

    let gfxOk =
        gShortRelMemOk && gShortEopOk && gShortDmaDataOk && gValidFenceOk &&
        gShortMapOk && gShortUnmapOk && gShortQueryOk

    // 2. Psp10: PendingCommit deferral for SETUP_TMR / DESTROY_TMR on response & fence faults.
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let prepSetupTmr mc size =
        clearCmd ()
        rawHost.W32(pCmd + 8UL, 5u)
        rawHost.W64(pCmd + 28UL, mc)
        rawHost.W32(pCmd + 36UL, size)
    let prepDestroyTmr () =
        clearCmd ()
        rawHost.W32(pCmd + 8UL, 7u)
    let prepLoadFw fwType ver =
        clearCmd ()
        rawHost.W32(pFwSrc, ver)
        rawHost.W32(pCmd + 8UL, 6u)
        rawHost.W64(pCmd + 28UL, 0x7000UL)
        rawHost.W32(pCmd + 36UL, 0x100u)
        rawHost.W32(pCmd + 40UL, uint32 fwType)

    // 2a. Initial SETUP_TMR response write fault -> TMR remains empty (size=0).
    let cmds0 = psp.Commands
    prepSetupTmr 0x5000UL 0x2000u
    writePspFrame 0 0x1000UL 0x2000UL 0xE001u
    lintMsgs.Clear()
    denyWriteStart <- pCmd + 864UL
    denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let setupRespFaultOk = psp.Commands = cmds0 && hasLint "HWLINT psp_resp_fault:"
    // Probe with LOAD_IP_FW on same slot 0 -> fails with no room in TMR (0xFFFF0005u).
    prepLoadFw PspFw.SDMA0 0x1111_0001u
    writePspFrame 0 0x1000UL 0x2000UL 0xE002u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let setupRespNoMutateOk = rawHost.R32(pCmd + 864UL) = 0xFFFF0005u && not (psp.Loaded PspFw.SDMA0)

    // 2b. Initial SETUP_TMR fence write fault -> TMR remains empty (size=0).
    let cmds1 = psp.Commands
    prepSetupTmr 0x5000UL 0x2000u
    writePspFrame 1 0x1000UL 0x4000UL 0xE003u // unmapped fence
    lintMsgs.Clear()
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let setupFenceFaultOk = psp.Commands = cmds1 && hasLint "HWLINT psp_fence_fault:"
    prepLoadFw PspFw.SDMA0 0x1111_0002u
    writePspFrame 1 0x1000UL 0x2000UL 0xE004u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let setupFenceNoMutateOk = rawHost.R32(pCmd + 864UL) = 0xFFFF0005u && not (psp.Loaded PspFw.SDMA0)

    // 2c. Commit SETUP_TMR at 0x5000 size 0x2000, load SDMA0 at 0x5000 (tmrNext becomes 0x1000).
    prepSetupTmr 0x5000UL 0x2000u
    writePspFrame 2 0x1000UL 0x2000UL 0xE005u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    prepLoadFw PspFw.SDMA0 0x5344_4D41u
    writePspFrame 3 0x1000UL 0x2000UL 0xE006u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let setupCommitOk =
        psp.Loaded PspFw.SDMA0 && sdma.Firmware.Present &&
        (match psp.Firmware PspFw.SDMA0 with Some fw -> fw.TmrMc = 0x5000UL | None -> false)

    // 2d. Faulted SETUP_TMR overwrite (0x8000 size 0x1000) does NOT clobber tmrMc/tmrSize/tmrNext.
    prepSetupTmr 0x8000UL 0x1000u
    writePspFrame 4 0x1000UL 0x2000UL 0xE007u
    denyWriteStart <- pCmd + 864UL
    denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    prepLoadFw PspFw.RLC_G 0x524C_4347u
    writePspFrame 4 0x1000UL 0x2000UL 0xE008u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    let setupOverwriteNoMutateOk =
        psp.Loaded PspFw.RLC_G && rlcSlot.Present &&
        (match psp.Firmware PspFw.RLC_G with Some fw -> fw.TmrMc = 0x6000UL | None -> false)

    // 2e. DESTROY_TMR response write fault & fence write fault do NOT clear tmrMc/tmrSize/tmrNext.
    let cmdsBeforeDestroy = psp.Commands
    let failsBeforeDestroy = psp.Failures
    prepDestroyTmr ()
    writePspFrame 5 0x1000UL 0x2000UL 0xE009u
    denyWriteStart <- pCmd + 864UL
    denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let destroyRespFaultOk = psp.Commands = cmdsBeforeDestroy && psp.Failures = failsBeforeDestroy + 1

    prepDestroyTmr ()
    writePspFrame 5 0x1000UL 0x4000UL 0xE00Au // unmapped fence
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    let destroyFenceFaultOk = psp.Commands = cmdsBeforeDestroy && psp.Failures = failsBeforeDestroy + 2

    // Re-load SDMA0 on slot 5 -> must succeed with new version at 0x5000 + 0x1000 = 0x6000?
    // Actually tmrNext is now 0x2000 (full!) after SDMA0 (0x1000) + RLC_G (0x1000), so let's commit
    // a fresh 0x3000 TMR on slot 5, load CP_ME (0x1000), fault DESTROY_TMR, then load CP_PFP -> lands at 0x6000!
    prepSetupTmr 0x5000UL 0x2000u
    writePspFrame 5 0x1000UL 0x2000UL 0xE00Bu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    prepLoadFw PspFw.CP_ME 0x4350_4D45u
    writePspFrame 6 0x1000UL 0x2000UL 0xE00Cu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 112u)
    let meReloadOk =
        psp.Loaded PspFw.CP_ME && meSlot.Present &&
        (match psp.Firmware PspFw.CP_ME with Some fw -> fw.TmrMc = 0x5000UL | None -> false)

    // Fault DESTROY_TMR on slot 7 (resp fault), then again (fence fault), then probe CP_PFP -> lands at 0x6000!
    let cmdsBeforeD2 = psp.Commands
    prepDestroyTmr ()
    writePspFrame 7 0x1000UL 0x2000UL 0xE00Du
    denyWriteStart <- pCmd + 864UL
    denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 128u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    prepDestroyTmr ()
    writePspFrame 7 0x1000UL 0x4000UL 0xE00Eu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 128u)
    let destroyStillDeferred = psp.Commands = cmdsBeforeD2
    prepLoadFw PspFw.CP_PFP 0x4350_5046u
    writePspFrame 7 0x1000UL 0x2000UL 0xE00Fu
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 128u)
    let destroyNoMutateOk =
        destroyStillDeferred &&
        psp.Loaded PspFw.CP_PFP && pfpSlot.Present &&
        (match psp.Firmware PspFw.CP_PFP with Some fw -> fw.TmrMc = 0x6000UL | None -> false)

    // Now commit DESTROY_TMR cleanly on slot 8 -> subsequent LOAD_IP_FW fails with 0xFFFF0005u.
    prepDestroyTmr ()
    writePspFrame 8 0x1000UL 0x2000UL 0xE010u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 144u)
    prepLoadFw PspFw.CP_CE 0x4350_4345u
    writePspFrame 9 0x1000UL 0x2000UL 0xE011u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 160u)
    let destroyCommitOk = rawHost.R32(pCmd + 864UL) = 0xFFFF0005u && not (psp.Loaded PspFw.CP_CE)

    let pspOk =
        setupRespFaultOk && setupRespNoMutateOk && setupFenceFaultOk && setupFenceNoMutateOk &&
        setupCommitOk && setupOverwriteNoMutateOk && destroyRespFaultOk && destroyFenceFaultOk &&
        meReloadOk && destroyNoMutateOk && destroyCommitOk

    // 3. Sdma4: unaligned wptr guard + distinct lint keys (:align, :wptr_align, :read) on VMID 0.
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0x2000u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (1u <<< 12) ||| (8u <<< 1) ||| 1u) // 1024 B ring
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)

    // 3a. Unaligned wptr = 2 with rptr = 0 (avail would otherwise truncate to 0; key 0:wptr_align).
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 2u)
    clock.Advance(1_000_000L)
    let sWptrAlignOnlyOk = sdma.Faulted && hasLint "HWLINT sdma_ring_fault: SDMA0: unaligned ring wptr 0x2"

    // 3b. Distinct :align key on same VMID 0 (not suppressed by :wptr_align).
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 1u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR, 2u)
    regs.Write(Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 8u)
    clock.Advance(1_000_000L)
    let sDistinctRptrAlignOk = sdma.Faulted && hasLint "HWLINT sdma_ring_fault: SDMA0: unaligned ring rptr 0x2"

    // 3c. Distinct :read key on same VMID 0 (not suppressed by :wptr_align or :align).
    lintMsgs.Clear()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0x4000u >>> 8) // resets rptr to 0, unmapped ring VA 0x4000
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 4u)
    clock.Advance(1_000_000L)
    let sDistinctRingReadOk = sdma.Faulted && hasLint "HWLINT sdma_ring_fault: SDMA0: ring read fault at 0x4000"

    // 3d. Recovery after valid ring base and aligned wptr with a NOP packet.
    rawHost.W32(pRing, 0u) // SDMA NOP (1 dw)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 4u)
    clock.Advance(1_000_000L)
    let sRecoverOk = not sdma.Faulted && sdma.Executed >= 1L

    let sdmaOk =
        sWptrAlignOnlyOk && sDistinctRptrAlignOk && sDistinctRingReadOk && sRecoverOk

    check $"{chipName} Vega W24 Gfx9 length guards, Psp10 TMR commit deferral & Sdma4 wptr align"
        (gfxOk && pspOk && sdmaOk)
        $"gfx={gfxOk}({gShortRelMemOk}/{gShortEopOk}/{gShortDmaDataOk}/{gValidFenceOk}/{gShortMapOk}/{gShortUnmapOk}/{gShortQueryOk}) psp={pspOk}({setupRespFaultOk}/{setupRespNoMutateOk}/{setupFenceFaultOk}/{setupFenceNoMutateOk}/{setupCommitOk}/{setupOverwriteNoMutateOk}/{destroyRespFaultOk}/{destroyFenceFaultOk}/{meReloadOk}/{destroyNoMutateOk}/{destroyCommitOk}) sdma={sdmaOk}({sWptrAlignOnlyOk}/{sDistinctRptrAlignOk}/{sDistinctRingReadOk}/{sRecoverOk})"

let testVegaW25FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteEnd > denyWriteStart && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); sdma.Reset()

    let gartPt = 0x18_0000UL
    let pRing = 0x18_1000UL      // VMID0 VA 0x0000
    let pCmd = 0x18_2000UL       // VMID0 VA 0x1000
    let pData = 0x18_3000UL      // VMID0 VA 0x2000
    let pShm = 0x18_4000UL       // VMID0 VA 0x3000
    let pDst = 0x18_5000UL       // VMID0 VA 0x4000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 6u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pShm ||| 1UL)
    setGart 4 (pDst ||| 1UL)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let r64 a = uint64 (rawHost.R32 a) ||| (uint64 (rawHost.R32 (a + 4UL)) <<< 32)
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. Gfx9: SET_*_REG cnt<1, WAIT_REG_MEM64/ATOMIC_MEM/SET_PREDICATION length guards, CONTEXT_CONTROL len=2, DMA_DATA overflow.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    let dmaDataPkt srcSel dstSel src dst bytes =
        [| pm4Hdr 0x50u 5
           ((srcSel <<< 29) ||| (dstSel <<< 20))
           uint32 src; uint32 (src >>> 32)
           uint32 dst; uint32 (dst >>> 32)
           uint32 bytes |]

    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    let mutable gOff = 0
    let resetGfxRing () =
        gOff <- 0
        regs.Write(Gc.CP_RB0_WPTR, 0u)
        regs.Write(Gc.CP_RB0_BASE, 0u)
    let runGfx (pkts: uint32[]) =
        writeDws pRing (uint64 (gOff * 4)) pkts
        gOff <- gOff + pkts.Length
        regs.Write(Gc.CP_RB0_WPTR, uint32 gOff)
        clock.Advance(1_000_000L)

    // 1a. SET_{UCONFIG,CONFIG,CONTEXT,SH}_REG with cnt=0 (len=2) -> Faulted + trailing write aborted.
    let gSetRegOk =
        [ 0x79u; 0x68u; 0x69u; 0x76u ]
        |> List.forall (fun op ->
            resetGfxRing ()
            lintMsgs.Clear()
            rawHost.W32(pData, 0xAAAA_2000u ||| op)
            runGfx (Array.append [| pm4Hdr op 0; 0u |] (writePkt 0x2000UL 0xBAD0_2000u))
            gfx.GfxFaulted && rawHost.R32(pData) = (0xAAAA_2000u ||| op) && hasLint "HWLINT pm4_set_reg:")

    // 1b. WAIT_REG_MEM64 short (len=2, len=8) -> Faulted + trailing write aborted.
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_2010u)
    runGfx (Array.append [| pm4Hdr 0x93u 0; 0u |] (writePkt 0x2000UL 0xBAD0_2010u))
    let gWrm64Len2Ok = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2010u && hasLint "HWLINT pm4_wait_reg_mem64:"
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_2011u)
    runGfx (Array.append [| pm4Hdr 0x93u 6; 0u; 0u; 0u; 0u; 0u; 0u; 0u |] (writePkt 0x2000UL 0xBAD0_2011u))
    let gWrm64Len8Ok = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2011u

    // 1c. ATOMIC_MEM short (len=2) -> Faulted + trailing write aborted.
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_2020u)
    runGfx (Array.append [| pm4Hdr 0x1Eu 0; 0u |] (writePkt 0x2000UL 0xBAD0_2020u))
    let gAtomicShortOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2020u && hasLint "HWLINT pm4_atomic_mem:"

    // 1d. SET_PREDICATION short (len=2) -> Faulted + trailing write aborted.
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_2030u)
    runGfx (Array.append [| pm4Hdr 0x20u 0; 0u |] (writePkt 0x2000UL 0xBAD0_2030u))
    let gPredShortOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2030u && hasLint "HWLINT pm4_predication:"

    // 1e. CONTEXT_CONTROL len=2 (cnt=0) clears predicate without faulting.
    resetGfxRing ()
    rawHost.W32(pData, 0u)
    rawHost.W32(pData + 4UL, 0xCAFE_0001u)
    let predOff = [| pm4Hdr 0x20u 2; (4u <<< 16); 0x2000u; 0u |]
    let predicatedWrite = [| pm4Hdr 0x37u 3 ||| 1u; (2u <<< 8); 0x2004u; 0u; 0xBAD0_2040u |]
    let ctxCtl2 = [| pm4Hdr 0x28u 0; 0x8000_0002u |]
    let predicatedWrite2 = [| pm4Hdr 0x37u 3 ||| 1u; (2u <<< 8); 0x2004u; 0u; 0x5AFE_2040u |]
    runGfx (Array.concat [| predOff; predicatedWrite; ctxCtl2; predicatedWrite2 |])
    let gCtxCtlOk = not gfx.GfxFaulted && rawHost.R32(pData + 4UL) = 0x5AFE_2040u

    // 1f. DMA_DATA address overflow checks (srcSel=0, srcSel=3, dst overflow with srcSel=2) + valid fill.
    let overflowAddr = 0xFFFF_FFFF_FFFF_FFF8UL
    resetGfxRing ()
    lintMsgs.Clear()
    rawHost.W32(pData, 0xAAAA_2050u)
    runGfx (Array.append (dmaDataPkt 0u 0u overflowAddr 0x2000UL 16) (writePkt 0x2000UL 0xBAD0_2050u))
    let gDmaSrc0OvOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2050u && hasLint "DMA_DATA address overflow"

    resetGfxRing ()
    rawHost.W32(pData, 0xAAAA_2051u)
    runGfx (Array.append (dmaDataPkt 3u 0u overflowAddr 0x2000UL 16) (writePkt 0x2000UL 0xBAD0_2051u))
    let gDmaSrc3OvOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2051u

    resetGfxRing ()
    rawHost.W32(pData, 0xAAAA_2052u)
    runGfx (Array.append (dmaDataPkt 2u 0u 0x1234_5678UL overflowAddr 16) (writePkt 0x2000UL 0xBAD0_2052u))
    let gDmaDstOvOk = gfx.GfxFaulted && rawHost.R32(pData) = 0xAAAA_2052u

    resetGfxRing ()
    rawHost.W32(pData, 0u)
    runGfx (dmaDataPkt 2u 0u 0x5AFE_1234UL 0x2000UL 4)
    let gDmaValidOk = not gfx.GfxFaulted && rawHost.R32(pData) = 0x5AFE_1234u

    let gfxOk =
        gSetRegOk && gWrm64Len2Ok && gWrm64Len8Ok && gAtomicShortOk && gPredShortOk &&
        gCtxCtlOk && gDmaSrc0OvOk && gDmaSrc3OvOk && gDmaDstOvOk && gDmaValidOk

    // 2. Psp10: LOAD_ASD / LOAD_TA / taShared committed atomically via PendingCommit.
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let prepLoadAsd len =
        clearCmd ()
        rawHost.W32(pCmd + 8UL, 4u)
        rawHost.W32(pCmd + 36UL, len)
    let prepLoadTa len shmMc =
        clearCmd ()
        rawHost.W32(pCmd + 8UL, 1u)
        rawHost.W32(pCmd + 36UL, len)
        rawHost.W64(pCmd + 44UL, shmMc)
    let prepInvokeTa sid taCmd =
        clearCmd ()
        rawHost.W32(pCmd + 8UL, 3u)
        rawHost.W32(pCmd + 28UL, sid)
        rawHost.W32(pCmd + 32UL, taCmd)
    let initShm () =
        rawHost.W32(pShm + 0UL, 1u)
        rawHost.W32(pShm + 4UL, 1u)
        rawHost.W32(pShm + 8UL, 0u)
        rawHost.W32(pShm + 32UL, 0xDEAD_BEEFu)

    // 2a. LOAD_ASD response write fault -> no session consumed.
    lintMsgs.Clear()
    prepLoadAsd 0x200u
    writePspFrame 0 0x1000UL 0x2000UL 0xF001u
    denyWriteStart <- pCmd + 864UL; denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let asdRespFaultOk = hasLint "HWLINT psp_resp_fault:" && psp.Commands = 0

    // 2b. LOAD_ASD fence write fault -> no session consumed.
    lintMsgs.Clear()
    prepLoadAsd 0x200u
    writePspFrame 0 0x1000UL 0x2000UL 0xF002u
    denyWriteStart <- pData; denyWriteEnd <- pData + 4UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let asdFenceFaultOk = hasLint "HWLINT psp_fence_fault:" && psp.Commands = 0

    // 2c. LOAD_TA response write fault -> no session consumed, no taShared entry.
    lint.Reset()
    lintMsgs.Clear()
    prepLoadTa 0x400u 0x3000UL
    writePspFrame 0 0x1000UL 0x2000UL 0xF003u
    denyWriteStart <- pCmd + 864UL; denyWriteEnd <- pCmd + 960UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let taRespFaultOk = hasLint "HWLINT psp_resp_fault:" && psp.Commands = 0

    // 2d. LOAD_TA fence write fault -> no session consumed, no taShared entry.
    lint.Reset()
    lintMsgs.Clear()
    prepLoadTa 0x400u 0x3000UL
    writePspFrame 0 0x1000UL 0x2000UL 0xF004u
    denyWriteStart <- pData; denyWriteEnd <- pData + 4UL
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let taFenceFaultOk = hasLint "HWLINT psp_fence_fault:" && psp.Commands = 0

    // Verify session 1 was NOT registered in taShared: INVOKE_CMD(sid=1) leaves shm untouched.
    initShm ()
    prepInvokeTa 1u 1u
    writePspFrame 0 0x1000UL 0x2000UL 0xF005u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let taNotRegisteredOk = rawHost.R32(pShm + 4UL) = 1u && rawHost.R32(pShm + 32UL) = 0xDEAD_BEEFu

    // 2e. Clean LOAD_TA commits -> MUST get session 1 (proving none of the 4 faults bumped nextSession) and register taShared.
    prepLoadTa 0x400u 0x3000UL
    writePspFrame 1 0x1000UL 0x2000UL 0xF006u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let taCommitSid = rawHost.R32(pCmd + 868UL)
    initShm ()
    prepInvokeTa 1u 1u
    writePspFrame 2 0x1000UL 0x2000UL 0xF007u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let taCommitOk =
        taCommitSid = 1u &&
        rawHost.R32(pShm + 4UL) = 0u &&
        rawHost.R32(pShm + 32UL) = 0xABu

    // 2f. Clean LOAD_ASD after that gets session 2.
    prepLoadAsd 0x200u
    writePspFrame 3 0x1000UL 0x2000UL 0xF008u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let asdCommitOk = rawHost.R32(pCmd + 868UL) = 2u

    let pspOk =
        asdRespFaultOk && asdFenceFaultOk && taRespFaultOk && taFenceFaultOk &&
        taNotRegisteredOk && taCommitOk && asdCommitOk

    // 3. Sdma4: address-overflow guards for COPY_LINEAR, CONST_FILL, PTEPDE GEN & COPY.
    sdma.Firmware.Load()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (8u <<< 1) ||| 1u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)

    let mutable sOff = 0
    let resetSdmaRing () =
        sOff <- 0
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 0u)
        regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    let runSdma (pkts: uint32[]) =
        writeDws pRing (uint64 (sOff * 4)) pkts
        sOff <- sOff + pkts.Length
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, uint32 (sOff * 4))
        clock.Advance(1_000_000L)

    let wrapAddr = 0xFFFF_FFFF_FFFF_F800UL
    let pteWrapAddr = 0xFFFF_FFFF_FFFF_FFF8UL

    // 3a. COPY_LINEAR src overflow.
    resetSdmaRing ()
    lintMsgs.Clear()
    rawHost.W32(pDst, 0xAAAA_3001u)
    runSdma [| 1u; 0xFFFu; 0u; uint32 wrapAddr; uint32 (wrapAddr >>> 32); 0x4000u; 0u |]
    let sCopySrcOvOk = sdma.Faulted && rawHost.R32(pDst) = 0xAAAA_3001u && hasLint "linear copy address overflow"

    // 3b. COPY_LINEAR dst overflow.
    resetSdmaRing ()
    rawHost.W32(pDst, 0xAAAA_3002u)
    runSdma [| 1u; 0xFFFu; 0u; 0x2000u; 0u; uint32 wrapAddr; uint32 (wrapAddr >>> 32) |]
    let sCopyDstOvOk = sdma.Faulted

    // 3c. COPY_BROADCAST_LINEAR dst2 overflow.
    resetSdmaRing ()
    rawHost.W32(pDst, 0xAAAA_3003u)
    runSdma [| 1u ||| (1u <<< 27); 0xFFFu; 0u; 0x2000u; 0u; 0x4000u; 0u; uint32 wrapAddr; uint32 (wrapAddr >>> 32) |]
    let sCopyBcastOvOk = sdma.Faulted && rawHost.R32(pDst) = 0xAAAA_3003u

    // 3d. CONST_FILL dst overflow.
    resetSdmaRing ()
    lintMsgs.Clear()
    runSdma [| (2u <<< 30) ||| 11u; uint32 wrapAddr; uint32 (wrapAddr >>> 32); 0x5555_5555u; 0xFFFu |]
    let sFillOvOk = sdma.Faulted && hasLint "CONST_FILL address overflow"

    // 3e. PTEPDE GEN misaligned pe, pe overflow, and addr+incr overflow.
    resetSdmaRing ()
    lintMsgs.Clear()
    runSdma [| 12u; 0x4004u; 0u; 1u; 0u; 0x2000u; 0u; 0x1000u; 0u; 0u |]
    let sPteGenMisalignOk = sdma.Faulted && hasLint "PTEPDE GEN invalid/address overflow"

    resetSdmaRing ()
    runSdma [| 12u; uint32 pteWrapAddr; uint32 (pteWrapAddr >>> 32); 1u; 0u; 0x2000u; 0u; 0x1000u; 0u; 1u |]
    let sPteGenPeOvOk = sdma.Faulted

    resetSdmaRing ()
    lintMsgs.Clear()
    rawHost.W64(pDst, 0xAAAA_AAAA_3004_3004UL)
    let bigAddr = 0xFFFF_FFFF_FFFF_F000UL
    runSdma [| 12u; 0x4000u; 0u; 1u; 0u; uint32 bigAddr; uint32 (bigAddr >>> 32); 0x1000u; 0u; 1u |]
    let sPteGenAddrOvOk = sdma.Faulted && r64 pDst = 0xAAAA_AAAA_3004_3004UL && hasLint "PTEPDE GEN address overflow"

    // 3f. PTEPDE COPY misaligned, src overflow, dst overflow.
    resetSdmaRing ()
    lintMsgs.Clear()
    runSdma [| (1u <<< 8) ||| 12u; 0x2004u; 0u; 0x4000u; 0u; 0xFFFFu; 0u; 0u |]
    let sPteCopyMisalignOk = sdma.Faulted && hasLint "PTEPDE COPY invalid/address overflow"

    resetSdmaRing ()
    rawHost.W64(pDst, 0xAAAA_AAAA_3005_3005UL)
    runSdma [| (1u <<< 8) ||| 12u; uint32 pteWrapAddr; uint32 (pteWrapAddr >>> 32); 0x4000u; 0u; 0xFFFFu; 0u; 1u |]
    let sPteCopySrcOvOk = sdma.Faulted && r64 pDst = 0xAAAA_AAAA_3005_3005UL

    resetSdmaRing ()
    runSdma [| (1u <<< 8) ||| 12u; 0x2000u; 0u; uint32 pteWrapAddr; uint32 (pteWrapAddr >>> 32); 0xFFFFu; 0u; 1u |]
    let sPteCopyDstOvOk = sdma.Faulted

    // 3g. Valid COPY_LINEAR, CONST_FILL, PTEPDE GEN, PTEPDE COPY still succeed cleanly.
    resetSdmaRing ()
    rawHost.W32(pData, 0x1234_5678u)
    rawHost.W32(pDst, 0u)
    rawHost.W64(pDst + 8UL, 0UL)
    rawHost.W64(pDst + 16UL, 0UL)
    let validSdma =
        [| 1u; 3u; 0u; 0x2000u; 0u; 0x4000u; 0u
           (2u <<< 30) ||| 11u; 0x4004u; 0u; 0xCAFE_BABEu; 3u
           12u; 0x4008u; 0u; 1u; 0u; 0x9000u; 0u; 0x1000u; 0u; 0u
           (1u <<< 8) ||| 12u; 0x4008u; 0u; 0x4010u; 0u; 0xFFFFu; 0u; 0u |]
    runSdma validSdma
    let sValidOk =
        not sdma.Faulted &&
        rawHost.R32(pDst) = 0x1234_5678u &&
        rawHost.R32(pDst + 4UL) = 0xCAFE_BABEu &&
        r64 (pDst + 8UL) = 0x9001UL &&
        r64 (pDst + 16UL) = 0x9001UL

    let sdmaOk =
        sCopySrcOvOk && sCopyDstOvOk && sCopyBcastOvOk && sFillOvOk &&
        sPteGenMisalignOk && sPteGenPeOvOk && sPteGenAddrOvOk &&
        sPteCopyMisalignOk && sPteCopySrcOvOk && sPteCopyDstOvOk && sValidOk

    check $"{chipName} Vega W25 Gfx9 dw1/DMA overflow guards, Psp10 session PendingCommit & Sdma4 overflow guards"
        (gfxOk && pspOk && sdmaOk)
        $"gfx={gfxOk}({gSetRegOk}/{gWrm64Len2Ok}/{gWrm64Len8Ok}/{gAtomicShortOk}/{gPredShortOk}/{gCtxCtlOk}/{gDmaSrc0OvOk}/{gDmaSrc3OvOk}/{gDmaDstOvOk}/{gDmaValidOk}) psp={pspOk}({asdRespFaultOk}/{asdFenceFaultOk}/{taRespFaultOk}/{taFenceFaultOk}/{taNotRegisteredOk}/{taCommitOk}/{asdCommitOk}) sdma={sdmaOk}({sCopySrcOvOk}/{sCopyDstOvOk}/{sCopyBcastOvOk}/{sFillOvOk}/{sPteGenMisalignOk}/{sPteGenPeOvOk}/{sPteGenAddrOvOk}/{sPteCopyMisalignOk}/{sPteCopySrcOvOk}/{sPteCopyDstOvOk}/{sValidOk})"

let testVegaW26FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let gfx = Gfx9(ctx, gmc, ih)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); gfx.Reset(); psp.Reset(); sdma.Reset()

    let gartPt = 0x18_0000UL
    let pRing = 0x18_1000UL      // VMID0 VA 0x0000
    let pCmd = 0x18_2000UL       // VMID0 VA 0x1000
    let pData = 0x18_3000UL      // VMID0 VA 0x2000
    let pDst = 0x18_4000UL       // VMID0 VA 0x3000
    let pKiqRing = 0x18_5000UL   // VMID0 VA 0x4000
    let pCompRing = 0x18_6000UL  // VMID0 VA 0x5000
    let pIb = 0x18_7000UL        // VMID0 VA 0x6000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    for (ptbLo, ptbHi, sLo, sHi, eLo, eHi, c0) in
        [ (Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Mmhub.VM_CONTEXT0_CNTL)
          (Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32,
           Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32,
           Gc.VM_CONTEXT0_CNTL) ] do
        regs.Write(ptbLo, uint32 gartPt); regs.Write(ptbHi, uint32 (gartPt >>> 32))
        regs.Write(sLo, 0u); regs.Write(sHi, 0u)
        regs.Write(eLo, 7u); regs.Write(eHi, 0u)
        regs.Write(c0, 1u)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pDst ||| 1UL)
    setGart 4 (pKiqRing ||| 1UL)
    setGart 5 (pCompRing ||| 1UL)
    setGart 6 (pIb ||| 1UL)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let r64 a = uint64 (rawHost.R32 a) ||| (uint64 (rawHost.R32 (a + 4UL)) <<< 32)
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)
    let clearLint () = lint.Reset(); lintMsgs.Clear()

    // 1. Sdma4: overflow guards for copySubwindow, WRITE_LINEAR, INDIRECT, and TIMESTAMP.
    sdma.Firmware.Load()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (9u <<< 1) ||| 1u)
    regs.Write(Sdma0.SDMA0_GFX_IB_CNTL, 1u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)

    let mutable sOff = 0
    let resetSdmaRing () =
        sOff <- 0
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 0u)
        regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    let runSdma (pkts: uint32[]) =
        writeDws pRing (uint64 (sOff * 4)) pkts
        sOff <- sOff + pkts.Length
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, uint32 (sOff * 4))
        clock.Advance(1_000_000L)

    let subwinPkt (shift: uint32) (srcBase: uint64) (srcXy: uint32) (srcZp: uint32) (srcSlice: uint32)
                  (dstBase: uint64) (dstXy: uint32) (dstZp: uint32) (dstSlice: uint32) (wh: uint32) (d: uint32) =
        [| (shift <<< 29) ||| 0x401u
           uint32 srcBase; uint32 (srcBase >>> 32); srcXy; srcZp; srcSlice
           uint32 dstBase; uint32 (dstBase >>> 32); dstXy; dstZp; dstSlice
           wh; d |]

    // 1a. Subwindow surface origin overflow (base + xOff).
    resetSdmaRing ()
    clearLint ()
    rawHost.W32(pDst, 0xAAAA_4001u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFFEUL 4u 0u 0u 0x3000UL 0u 0u 0u 0u 0u)
    let sSubSrcXOvOk = sdma.Faulted && rawHost.R32(pDst) = 0xAAAA_4001u && hasLint "subwindow copy address overflow"

    // 1b. Subwindow surface origin overflow (dst base + y * pitch).
    resetSdmaRing ()
    clearLint ()
    runSdma (subwinPkt 0u 0x2000UL 0u 0u 0u 0xFFFF_FFFF_FFFF_FFF0UL (2u <<< 16) (15u <<< 13) 0u 0u 0u)
    let sSubDstYOvOk = sdma.Faulted && hasLint "subwindow copy address overflow"

    // 1c. Subwindow layer loop overflow (src + layer * srcSlice).
    resetSdmaRing ()
    clearLint ()
    rawHost.W32(pDst, 0xAAAA_4003u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFE0UL 0u 0u 0x3Fu 0x3000UL 0u 0u 0x3Fu 0u 1u)
    let sSubLayerOvOk = sdma.Faulted && rawHost.R32(pDst) = 0xAAAA_4003u && hasLint "subwindow copy address overflow"

    // 1d. Subwindow row loop overflow (dstBase + row * dstPitch).
    resetSdmaRing ()
    clearLint ()
    runSdma (subwinPkt 0u 0x2000UL 0u (15u <<< 13) 0u 0xFFFF_FFFF_FFFF_FFF0UL 0u (31u <<< 13) 0u (1u <<< 16) 0u)
    let sSubRowOvOk = sdma.Faulted && hasLint "subwindow copy address overflow"

    // 1e. Subwindow row-bytes tail overflow (srcRow + (rowBytes - 1)).
    resetSdmaRing ()
    clearLint ()
    rawHost.W32(pDst, 0xAAAA_4005u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFFCUL 0u 0u 0u 0x3000UL 0u 0u 0u 7u 0u)
    let sSubTailOvOk = sdma.Faulted && rawHost.R32(pDst) = 0xAAAA_4005u && hasLint "subwindow copy address overflow"

    // 1f. Valid subwindow copy still succeeds cleanly.
    resetSdmaRing ()
    rawHost.W32(pData, 0x4433_2211u)
    rawHost.W32(pDst, 0xDEAD_0000u)
    runSdma (subwinPkt 0u 0x2000UL 0u 0u 0u 0x3000UL 0u 0u 0u 2u 0u)
    let sSubValidOk = not sdma.Faulted && rawHost.R32(pDst) = 0xDE33_2211u

    // 1g. WRITE_LINEAR dst overflow (0xFFFF_FFFF_FFFF_FFFCUL, count=2 -> 8 bytes).
    resetSdmaRing ()
    clearLint ()
    let wlOv = 0xFFFF_FFFF_FFFF_FFFCUL
    runSdma [| 2u; uint32 wlOv; uint32 (wlOv >>> 32); 1u; 0x1111u; 0x2222u |]
    let sWriteOvOk = sdma.Faulted && hasLint "WRITE_LINEAR address overflow"

    // 1h. INDIRECT IB address overflow (0xFFFF_FFFF_FFFF_FFE0UL, sz=9 -> 36 bytes) + sz=0 no-fault + valid IB.
    resetSdmaRing ()
    clearLint ()
    let ibOv = 0xFFFF_FFFF_FFFF_FFE0UL
    runSdma [| 4u; uint32 ibOv; uint32 (ibOv >>> 32); 9u; 0u; 0u |]
    let sIbOvOk = sdma.Faulted && hasLint "IB address overflow"
    resetSdmaRing ()
    runSdma [| 4u; 0u; 0u; 0u; 0u; 0u |]
    let sIbZeroOk = not sdma.Faulted
    resetSdmaRing ()
    rawHost.W32(pDst, 0u)
    writeDws pIb 0UL [| 5u; 0x3000u; 0u; 0x1B00_2600u |]
    runSdma [| 4u; 0x6000u; 0u; 4u; 0u; 0u |]
    let sIbValidOk = not sdma.Faulted && rawHost.R32(pDst) = 0x1B00_2600u

    // 1i. TIMESTAMP GET & GET_GLOBAL write cleanly.
    resetSdmaRing ()
    rawHost.W64(pDst + 8UL, 0UL)
    rawHost.W64(pDst + 16UL, 0UL)
    runSdma [| (1u <<< 8) ||| 13u; 0x3008u; 0u
               (2u <<< 8) ||| 13u; 0x3010u; 0u |]
    let sTsOk = not sdma.Faulted && r64 (pDst + 8UL) > 0UL && r64 (pDst + 16UL) > 0UL

    let sdmaOk =
        sSubSrcXOvOk && sSubDstYOvOk && sSubLayerOvOk && sSubRowOvOk && sSubTailOvOk &&
        sSubValidOk && sWriteOvOk && sIbOvOk && sIbZeroOk && sIbValidOk && sTsOk

    // 2. Gfx9: SET_*_REG upper aperture bounds & isKiq gating on MAP/UNMAP/QUERY_STATUS.
    let pm4Hdr op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writePkt va v = [| pm4Hdr 0x37u 3; (2u <<< 8); uint32 va; uint32 (va >>> 32); v |]
    regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
    regs.Write(Gc.CP_ME_RAM_DATA, 1u)
    regs.Write(Gc.CP_MEC_ME1_UCODE_DATA, 1u)
    regs.Write(Gc.CP_RB0_BASE, 0u)
    regs.Write(Gc.CP_RB0_BASE_HI, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR, 0u)
    regs.Write(Gc.CP_RB0_RPTR_ADDR_HI, 0u)
    regs.Write(Gc.CP_RB0_CNTL, 10u)
    regs.Write(Gc.CP_ME_CNTL, 0u)
    regs.Write(Gc.CP_MEC_CNTL, 0u)
    regs.Write(Gc.CP_RB0_RPTR, 0u)

    let mutable gOff = 0
    let resetGfxRing () =
        gOff <- 0
        regs.Write(Gc.CP_RB0_WPTR, 0u)
        regs.Write(Gc.CP_RB0_BASE, 0u)
    let runGfx (pkts: uint32[]) =
        writeDws pRing (uint64 (gOff * 4)) pkts
        gOff <- gOff + pkts.Length
        regs.Write(Gc.CP_RB0_WPTR, uint32 gOff)
        clock.Advance(1_000_000L)

    // 2a. SET_{CONFIG,SH,CONTEXT,UCONFIG}_REG last-in-range OK, out-of-range Fault, straddling Fault (no partial write).
    let setRegSpecs =
        [ (0x68u, 0x2000, 0x2C00)
          (0x76u, 0x2C00, 0x3000)
          (0x69u, 0xA000, 0xA400)
          (0x79u, 0xC000, 0xC400) ]
    let gSetRegBoundsOk =
        setRegSpecs
        |> List.forall (fun (op, baseR, endR) ->
            let lastOff = uint32 (endR - baseR - 1)
            let pastOff = uint32 (endR - baseR)
            // In-bounds last dword succeeds.
            resetGfxRing ()
            clearLint ()
            runGfx [| pm4Hdr op 1; lastOff; 0x5A5A_2600u |]
            let inOk = not gfx.GfxFaulted && not (hasLint "out of range")
            // For SH/CONTEXT (plain backing), confirm exact value stored and straddling write does not clobber it.
            let checkStored = op = 0x76u || op = 0x69u
            let storedOk = not checkStored || regs.Read(endR - 1) = 0x5A5A_2600u
            // Out-of-bounds single dword faults and aborts trailing write.
            resetGfxRing ()
            clearLint ()
            rawHost.W32(pData, 0xAAAA_5000u ||| op)
            runGfx (Array.append [| pm4Hdr op 1; pastOff; 0xBADu |] (writePkt 0x2000UL 0xBAD0_5000u))
            let pastOk = gfx.GfxFaulted && rawHost.R32(pData) = (0xAAAA_5000u ||| op) && hasLint "out of range"
            // Straddling write (lastOff, cnt=2) faults without modifying last dword.
            resetGfxRing ()
            clearLint ()
            rawHost.W32(pData, 0xBBBB_5000u ||| op)
            runGfx (Array.append [| pm4Hdr op 2; lastOff; 0xDEAD_BEEFu; 0xBADu |] (writePkt 0x2000UL 0xBAD0_5001u))
            let straddleOk =
                gfx.GfxFaulted && rawHost.R32(pData) = (0xBBBB_5000u ||| op) &&
                hasLint "out of range" && (not checkStored || regs.Read(endR - 1) = 0x5A5A_2600u)
            inOk && storedOk && pastOk && straddleOk)

    // 2b. MAP_QUEUES / UNMAP_QUEUES / QUERY_STATUS rejected on GFX ring 0 even when RLC_CP_SCHEDULERS = 0.
    let mapPkt = [| pm4Hdr 0xA2u 5; (1u <<< 29) ||| (1u <<< 18); 0x40u <<< 2; 0x1000u; 0u; 0u; 0u |]
    let unmapPkt = [| pm4Hdr 0xA3u 4; (1u <<< 29); 0x40u <<< 2; 0u; 0u; 0u |]
    let queryPkt va = [| pm4Hdr 0xA4u 5; 0u; 0u; uint32 va; uint32 (va >>> 32); 0x1122_3344u; 0x5566_7788u |]
    let gGfxKiqRejectOk =
        [ 0u; (1u <<< 5) ]
        |> List.forall (fun sched ->
            regs.Write(Gc.RLC_CP_SCHEDULERS, sched)
            [ ("pm4_map_queues", mapPkt)
              ("pm4_unmap_queues", unmapPkt)
              ("pm4_query_status", queryPkt 0x3000UL) ]
            |> List.forall (fun (tag, pkt) ->
                resetGfxRing ()
                clearLint ()
                rawHost.W64(pDst, 0xAAAA_AAAA_AAAA_AAAAUL)
                runGfx (Array.append pkt (writePkt 0x2000UL 0xBAD0_6000u))
                gfx.GfxFaulted && r64 pDst = 0xAAAA_AAAA_AAAA_AAAAUL && hasLint $"HWLINT {tag}:"))

    // 2c. Non-KIQ compute HQD (1.0.1) rejects MAP/UNMAP/QUERY_STATUS; KIQ (1.0.0) accepts QUERY_STATUS.
    regs.Write(Gc.RLC_CP_SCHEDULERS, (1u <<< 5)) // KIQ = 1.0.0
    let setupHqd pipe queue baseVa doorbell =
        regs.Write(Gc.GRBM_GFX_CNTL, (1u <<< 2) ||| (uint32 pipe <<< 0) ||| (uint32 queue <<< 8))
        regs.Write(Gc.CP_HQD_ACTIVE, 0u)
        regs.Write(Gc.CP_HQD_PQ_BASE, uint32 (baseVa >>> 8))
        regs.Write(Gc.CP_HQD_PQ_BASE_HI, uint32 (baseVa >>> 40))
        regs.Write(Gc.CP_HQD_PQ_CONTROL, 10u)
        regs.Write(Gc.CP_HQD_PQ_RPTR, 0u)
        regs.Write(Gc.CP_HQD_PQ_WPTR_LO, 0u)
        regs.Write(Gc.CP_HQD_PQ_WPTR_HI, 0u)
        regs.Write(Gc.CP_HQD_PQ_DOORBELL_CONTROL, (uint32 doorbell <<< 2) ||| (1u <<< 30))
        regs.Write(Gc.CP_HQD_VMID, 0u)
        regs.Write(Gc.CP_HQD_ACTIVE, 1u)
    let mutable cOff = 0
    let gNonKiqRejectOk =
        [ ("pm4_map_queues", mapPkt)
          ("pm4_unmap_queues", unmapPkt)
          ("pm4_query_status", queryPkt 0x3000UL) ]
        |> List.forall (fun (tag, pkt) ->
            cOff <- 0
            setupHqd 0 1 0x5000UL 0x31
            clearLint ()
            rawHost.W64(pDst, 0xBBBB_BBBB_BBBB_BBBBUL)
            writeDws pCompRing 0UL pkt
            cOff <- pkt.Length
            ignore (gfx.Doorbell(0x31, uint64 cOff))
            clock.Advance(1_000_000L)
            gfx.HqdFaulted(1, 0, 1) && r64 pDst = 0xBBBB_BBBB_BBBB_BBBBUL && hasLint $"HWLINT {tag}:")
    setupHqd 0 0 0x4000UL 0x30
    clearLint ()
    rawHost.W64(pDst, 0UL)
    writeDws pKiqRing 0UL (queryPkt 0x3000UL)
    ignore (gfx.Doorbell(0x30, 7UL))
    clock.Advance(1_000_000L)
    let gKiqQueryOk = not (gfx.HqdFaulted(1, 0, 0)) && r64 pDst = 0x5566_7788_1122_3344UL

    let gfxOk = gSetRegBoundsOk && gGfxKiqRejectOk && gNonKiqRejectOk && gKiqQueryOk

    // 3. Psp10: nextSession resets cleanly to 1u on Reset().
    let initPspRing () =
        regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
        regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let sendLoadAsd slot wptr fenceVal =
        Array.Clear(rawHost.Ram, int pCmd, 1024)
        rawHost.W32(pCmd + 8UL, 4u)
        rawHost.W32(pCmd + 28UL + 8UL, 0x200u)
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, 0x1000UL)
        rawHost.W32(fr + 12UL, 0x2000u)
        rawHost.W32(fr + 16UL, 0u)
        rawHost.W32(fr + 20UL, fenceVal)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, wptr)
        rawHost.R32(pCmd + 868UL)
    initPspRing ()
    let sid1 = sendLoadAsd 0 16u 0x1001u
    let sid2 = sendLoadAsd 1 32u 0x1002u
    psp.Reset()
    initPspRing ()
    let sidAfterReset = sendLoadAsd 0 16u 0x1003u
    let pspOk = sid1 = 1u && sid2 = 2u && sidAfterReset = 1u

    check $"{chipName} Vega W26 Sdma4 overflow guards, Gfx9 SET_REG bounds/isKiq gating & Psp10 Reset nextSession"
        (sdmaOk && gfxOk && pspOk)
        $"sdma={sdmaOk}({sSubSrcXOvOk}/{sSubDstYOvOk}/{sSubLayerOvOk}/{sSubRowOvOk}/{sSubTailOvOk}/{sSubValidOk}/{sWriteOvOk}/{sIbOvOk}/{sIbZeroOk}/{sIbValidOk}/{sTsOk}) gfx={gfxOk}({gSetRegBoundsOk}/{gGfxKiqRejectOk}/{gNonKiqRejectOk}/{gKiqQueryOk}) psp={pspOk}({sid1}/{sid2}/{sidAfterReset})"

let private testNavi22W27SubwinRangeOk () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)

    let rb = 0x1A00_0000UL
    let src = 0x1A00_1000UL
    let dst = 0x1A00_2000UL
    let initSdma () =
        set (gc1Off Navi22Regs.SDMA0_UCODE_ADDR) 0u
        set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb >>> 40))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x55u <<< 2)
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1)) // 2 KiB, VMID 0
        set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u

    let mutable wp = 0UL
    let resetSdma () =
        dev.Reset()
        wp <- 0UL
        logs.Clear()
        clearFault ()
        initSdma ()
    let runSdma (pkts: uint32[]) =
        writeDwords (rb + wp) pkts
        wp <- wp + uint64 (pkts.Length * 4)
        db64 0x55 wp

    let subwinPkt (shift: uint32) (srcBase: uint64) (srcXy: uint32) (srcZp: uint32) (srcSlice: uint32)
                  (dstBase: uint64) (dstXy: uint32) (dstZp: uint32) (dstSlice: uint32) (wh: uint32) (d: uint32) =
        [| (shift <<< 29) ||| 0x401u
           uint32 srcBase; uint32 (srcBase >>> 32); srcXy; srcZp; srcSlice
           uint32 dstBase; uint32 (dstBase >>> 32); dstXy; dstZp; dstSlice
           wh; d |]

    // 1. Later-layer overflow (src + 1 * 0x40 overflows UInt64.MaxValue): no partial copy, no VM fault.
    resetSdma ()
    mem.Write32(dst, 0xAAAA_7001u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFE0UL 0u 0u 0x3Fu dst 0u 0u 0x3Fu 0u 1u)
    let layerOvOk =
        dev.SdmaFaulted 0 && mem.Read32 dst = 0xAAAA_7001u &&
        faultStatus () = 0u && hasLog "COPY_LINEAR_SUBWIN address overflow"

    // 2. Later-row overflow (src + 1 * 0x20 overflows UInt64.MaxValue): no partial copy, no VM fault.
    resetSdma ()
    mem.Write32(dst, 0xAAAA_7002u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFF0UL 0u (31u <<< 13) 0u dst 0u (15u <<< 13) 0u (1u <<< 16) 0u)
    let rowOvOk =
        dev.SdmaFaulted 0 && mem.Read32 dst = 0xAAAA_7002u &&
        faultStatus () = 0u && hasLog "COPY_LINEAR_SUBWIN address overflow"

    // 3. Row-bytes tail overflow (src + (8 - 1) overflows UInt64.MaxValue): no partial copy, no VM fault.
    resetSdma ()
    mem.Write32(dst, 0xAAAA_7003u)
    runSdma (subwinPkt 0u 0xFFFF_FFFF_FFFF_FFFCUL 0u 0u 0u dst 0u 0u 0u 7u 0u)
    let tailOvOk =
        dev.SdmaFaulted 0 && mem.Read32 dst = 0xAAAA_7003u &&
        faultStatus () = 0u && hasLog "COPY_LINEAR_SUBWIN address overflow"

    // 4. Valid 2D/3D subwindow copy succeeds cleanly (2 layers, 2 rows, 4 bytes/row).
    resetSdma ()
    mem.Write32(src, 0x1111_0001u)
    mem.Write32(src + 0x10UL, 0x1111_0002u)
    mem.Write32(src + 0x40UL, 0x2222_0001u)
    mem.Write32(src + 0x50UL, 0x2222_0002u)
    mem.Write32(dst, 0u); mem.Write32(dst + 0x10UL, 0u)
    mem.Write32(dst + 0x40UL, 0u); mem.Write32(dst + 0x50UL, 0u)
    runSdma (subwinPkt 0u src 0u (15u <<< 13) 0x3Fu dst 0u (15u <<< 13) 0x3Fu (3u ||| (1u <<< 16)) 1u)
    let validSubOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read32 dst = 0x1111_0001u && mem.Read32 (dst + 0x10UL) = 0x1111_0002u &&
        mem.Read32 (dst + 0x40UL) = 0x2222_0001u && mem.Read32 (dst + 0x50UL) = 0x2222_0002u

    // 5. FENCE & POLL_REGMEM at 0xFFFF_FFFF_FFFF_FFFCUL cleanly fault without wraparound.
    clearFault ()
    let hiAddr = 0xFFFF_FFFF_FFFF_FFFCUL
    runSdma [| 5u; uint32 hiAddr; uint32 (hiAddr >>> 32); 0x55AA_55AAu |]
    let fenceHiOk = dev.SdmaFaulted 0 && (faultStatus () &&& (1u <<< 8)) <> 0u

    clearFault ()
    runSdma [| 0x8000_0008u ||| (3u <<< 28); uint32 hiAddr; uint32 (hiAddr >>> 32); 1u; 0xFFFFu; 4u |]
    let pollHiOk = dev.SdmaFaulted 0 && (faultStatus () &&& (1u <<< 8)) <> 0u

    // 6. Default 3-arg Navi22 remains cold (sanity check).
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    cold.AttachMemory(mem)
    let coldBuf = Array.zeroCreate<byte> 4
    cold.BarRead(5, uint64 (Chips.reg Chips.navi22 MP0 0 Navi22Regs.MP0_C2PMSG_81) * 4UL, coldBuf, 4)
    let coldOk = BitConverter.ToUInt32(coldBuf, 0) = 0u

    check "Navi W27 copySdmaSubwindow upfront rangeOk & FENCE/POLL high-addr parity"
        (layerOvOk && rowOvOk && tailOvOk && validSubOk && fenceHiOk && pollHiOk && coldOk)
        $"layer={layerOvOk} row={rowOvOk} tail={tailOvOk} valid={validSubOk} fenceHi={fenceHiOk} pollHi={pollHiOk} cold={coldOk}"

let testVegaW27FaultPaths (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let ih = Ih4(ctx, mem)
    let psp = Psp10(ctx, gmc)
    let sdma = Sdma4(ctx, gmc, ih)
    gmc.Reset(); ih.Reset(); psp.Reset(); sdma.Reset()

    let gartPt = 0x19_0000UL
    let pRing = 0x19_1000UL      // VMID0 VA 0x0000
    let pCmd = 0x19_2000UL       // VMID0 VA 0x1000
    let pData = 0x19_3000UL      // VMID0 VA 0x2000
    let pDst = 0x19_4000UL       // VMID0 VA 0x3000
    let pIb = 0x19_5000UL        // VMID0 VA 0x4000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pData ||| 1UL)
    setGart 3 (pDst ||| 1UL)
    setGart 4 (pIb ||| 1UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 4u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)

    let writeDws phys off (dws: uint32[]) =
        for i = 0 to dws.Length - 1 do rawHost.W32(phys + off + uint64 (i * 4), dws.[i])
    let r64 a = uint64 (rawHost.R32 a) ||| (uint64 (rawHost.R32 (a + 4UL)) <<< 32)
    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)
    let clearLint () = lint.Reset(); lintMsgs.Clear()

    // 1. Sdma4: maxIbDwords bound on INDIRECT, TIMESTAMP invalid subop lint, FENCE/POLL_REGMEM high-addr parity.
    sdma.Firmware.Load()
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_BASE_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI, 0u)
    regs.Write(Sdma0.SDMA0_GFX_RB_CNTL, (9u <<< 1) ||| 1u)
    regs.Write(Sdma0.SDMA0_GFX_IB_CNTL, 1u)
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)

    let mutable sOff = 0
    let resetSdmaRing () =
        sOff <- 0
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, 0u)
        regs.Write(Sdma0.SDMA0_GFX_RB_BASE, 0u)
    let runSdma (pkts: uint32[]) =
        writeDws pRing (uint64 (sOff * 4)) pkts
        sOff <- sOff + pkts.Length
        regs.Write(Sdma0.SDMA0_GFX_RB_WPTR, uint32 (sOff * 4))
        clock.Advance(1_000_000L)

    // 1a. INDIRECT size = maxIbDwords + 1 (0x40001) & max field (0xFFFFF) fault with size-bound lint.
    resetSdmaRing (); clearLint ()
    runSdma [| 4u; 0x4000u; 0u; 0x40001u; 0u; 0u |]
    let ibOver1Ok = sdma.Faulted && hasLint "exceeds bound"

    resetSdmaRing (); clearLint ()
    runSdma [| 4u; 0x4000u; 0u; 0xFFFFFu; 0u; 0u |]
    let ibOverMaxOk = sdma.Faulted && hasLint "exceeds bound"

    // 1b. INDIRECT size = maxIbDwords (0x40000) passes size guard (hits normal unmapped read fault, not size bound).
    resetSdmaRing (); clearLint ()
    runSdma [| 4u; 0x9000u; 0u; 0x40000u; 0u; 0u |]
    let ibExactOk = sdma.Faulted && hasLint "HWLINT sdma_ib_fault:" && not (hasLint "exceeds bound")

    // 1c. Valid INDIRECT IB still succeeds.
    resetSdmaRing (); clearLint ()
    rawHost.W32(pDst, 0u)
    writeDws pIb 0UL [| 5u; 0x3000u; 0u; 0x2700_1B00u |]
    runSdma [| 4u; 0x4000u; 0u; 4u; 0u; 0u |]
    let ibValidOk = not sdma.Faulted && rawHost.R32(pDst) = 0x2700_1B00u

    // 1d. TIMESTAMP: sub=0 (SET) ok, sub=1/2 (GET/GET_GLOBAL) ok, sub=3 and sub=0xFF fault with lint.
    resetSdmaRing (); clearLint ()
    runSdma [| (0u <<< 8) ||| 13u; 0x3008u; 0u |]
    let tsSetOk = not sdma.Faulted && not (hasLint "HWLINT sdma_timestamp_fault:")

    resetSdmaRing (); clearLint ()
    rawHost.W64(pDst + 8UL, 0UL)
    rawHost.W64(pDst + 16UL, 0UL)
    runSdma [| (1u <<< 8) ||| 13u; 0x3008u; 0u; (2u <<< 8) ||| 13u; 0x3010u; 0u |]
    let tsGetOk = not sdma.Faulted && r64 (pDst + 8UL) > 0UL && r64 (pDst + 16UL) > 0UL

    resetSdmaRing (); clearLint ()
    runSdma [| (3u <<< 8) ||| 13u; 0x3008u; 0u |]
    let tsSub3Ok = sdma.Faulted && hasLint "HWLINT sdma_timestamp_fault:" && hasLint "unsupported TIMESTAMP subop 3"

    resetSdmaRing (); clearLint ()
    runSdma [| (0xFFu <<< 8) ||| 13u; 0x3008u; 0u |]
    let tsSubFFOk = sdma.Faulted && hasLint "HWLINT sdma_timestamp_fault:" && hasLint "unsupported TIMESTAMP subop 255"

    // 1e. FENCE & POLL_REGMEM at 0xFFFF_FFFF_FFFF_FFFCUL cleanly fault without wraparound.
    let hiAddr = 0xFFFF_FFFF_FFFF_FFFCUL
    resetSdmaRing (); clearLint ()
    runSdma [| 5u; uint32 hiAddr; uint32 (hiAddr >>> 32); 0x55AA_55AAu |]
    let fenceHiOk = sdma.Faulted && hasLint "HWLINT sdma_fence_fault:"

    resetSdmaRing (); clearLint ()
    rawHost.W32(pData, 0xAAAA_2700u)
    runSdma [| 0x8000_0008u ||| (3u <<< 28); uint32 hiAddr; uint32 (hiAddr >>> 32); 1u; 0xFFFFu; 4u
               5u; 0x2000u; 0u; 0xBAD0_2700u |]
    let pollHiOk = sdma.Faulted && rawHost.R32(pData) = 0xAAAA_2700u && hasLint "HWLINT sdma_poll_fault:"

    let sdmaOk =
        ibOver1Ok && ibOverMaxOk && ibExactOk && ibValidOk &&
        tsSetOk && tsGetOk && tsSub3Ok && tsSubFFOk && fenceHiOk && pollHiOk

    // 2. Psp10.Reset() resets ringBase, ringSize, commands, failures (and nextSession/ringActive).
    let initPspRing () =
        regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
        regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let sendFrame slot wptr cmdVa fenceVal =
        Array.Clear(rawHost.Ram, int pCmd, 1024)
        rawHost.W32(pCmd + 8UL, 4u) // LOAD_ASD
        rawHost.W32(pCmd + 28UL + 8UL, 0x200u)
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, cmdVa)
        rawHost.W32(fr + 12UL, 0x2000u)
        rawHost.W32(fr + 16UL, 0u)
        rawHost.W32(fr + 20UL, fenceVal)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, wptr)
    initPspRing ()
    sendFrame 0 16u 0x1000UL 0x2701u // valid command -> Commands = 1
    let sidBefore = rawHost.R32(pCmd + 868UL)
    sendFrame 1 32u 0x9000UL 0x2702u // unmapped cmd buf -> Failures = 1
    let preResetOk = psp.Commands = 1 && psp.Failures = 1 && sidBefore = 1u
    psp.Reset()
    let postResetZeroOk =
        psp.Commands = 0 && psp.Failures = 0 &&
        regs.Read(Mp.MP0_SMN_C2PMSG_69) = 0u &&
        regs.Read(Mp.MP0_SMN_C2PMSG_70) = 0u &&
        regs.Read(Mp.MP0_SMN_C2PMSG_71) = 0u
    // Writing doorbell without re-init must not process stale ring.
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let inactiveOk = psp.Commands = 0 && psp.Failures = 0
    // Re-init works cleanly with session 1 (INIT_GPCOM_RING seeds rptr from current C2PMSG_67 = 16u).
    initPspRing ()
    sendFrame 1 32u 0x1000UL 0x2703u
    let reinitOk = psp.Commands = 1 && psp.Failures = 0 && rawHost.R32(pCmd + 868UL) = 1u
    let pspOk = preResetOk && postResetZeroOk && inactiveOk && reinitOk

    check $"{chipName} Vega W27 Sdma4 maxIbDwords/TIMESTAMP/FENCE/POLL & Psp10 Reset"
        (sdmaOk && pspOk)
        $"sdma={sdmaOk}({ibOver1Ok}/{ibOverMaxOk}/{ibExactOk}/{ibValidOk}/{tsSetOk}/{tsGetOk}/{tsSub3Ok}/{tsSubFFOk}/{fenceHiOk}/{pollHiOk}) psp={pspOk}({preResetOk}/{postResetZeroOk}/{inactiveOk}/{reinitOk})"

let private testNavi22W28SdmaOverflowGuards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)

    let rb = 0x1B00_0000UL
    let src = 0x1B00_1000UL
    let dst = 0x1B00_4000UL
    let dst2 = 0x1B00_8000UL
    let mutable wp = 0UL
    let resetSdma () =
        dev.Reset()
        wp <- 0UL
        logs.Clear()
        clearFault ()
        set (gc1Off Navi22Regs.SDMA0_UCODE_ADDR) 0u
        set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb >>> 40))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL) (1u <<< 28)
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_DOORBELL_OFFSET) (0x56u <<< 2)
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1)) // 2 KiB, VMID 0
        set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u
    let runSdma (pkts: uint32[]) =
        writeDwords (rb + wp) pkts
        wp <- wp + uint64 (pkts.Length * 4)
        db64 0x56 wp

    // 1. COPY_LINEAR src overflow (multi-chunk 8 KiB span crossing UInt64.MaxValue): no partial write, no VM fault.
    resetSdma ()
    mem.Write32(dst, 0xAAAA_8001u)
    let hiSrc = 0xFFFF_FFFF_FFFF_EC00UL // + 8191 crosses UInt64.MaxValue
    runSdma [| 1u; 8191u; 0u; uint32 hiSrc; uint32 (hiSrc >>> 32); uint32 dst; uint32 (dst >>> 32) |]
    let copySrcOvOk =
        dev.SdmaFaulted 0 && mem.Read32 dst = 0xAAAA_8001u &&
        faultStatus () = 0u && hasLog "COPY_LINEAR address overflow"

    // 2. COPY_LINEAR dst overflow (multi-chunk 8 KiB span crossing UInt64.MaxValue): no partial write, no VM fault.
    resetSdma ()
    mem.Write32(src, 0x1122_3344u)
    let hiDst = 0xFFFF_FFFF_FFFF_EC00UL
    runSdma [| 1u; 8191u; 0u; uint32 src; uint32 (src >>> 32); uint32 hiDst; uint32 (hiDst >>> 32) |]
    let copyDstOvOk =
        dev.SdmaFaulted 0 && faultStatus () = 0u && hasLog "COPY_LINEAR address overflow"

    // 3. COPY_BROADCAST_LINEAR dst2 overflow: primary dst MUST remain untouched (no partial write).
    resetSdma ()
    mem.Write32(src, 0x5566_7788u)
    mem.Write32(dst, 0xAAAA_8002u)
    let hiDst2 = 0xFFFF_FFFF_FFFF_FFFCUL
    runSdma [| 1u ||| (1u <<< 27); 7u; 0u
               uint32 src; uint32 (src >>> 32)
               uint32 dst; uint32 (dst >>> 32)
               uint32 hiDst2; uint32 (hiDst2 >>> 32) |]
    let copyBcastOvOk =
        dev.SdmaFaulted 0 && mem.Read32 dst = 0xAAAA_8002u &&
        faultStatus () = 0u && hasLog "COPY_LINEAR address overflow"

    // 4. Valid COPY_BROADCAST_LINEAR succeeds.
    resetSdma ()
    mem.Write32(src, 0xCAFE_B0BAu)
    mem.Write32(src + 4UL, 0xDEED_BEEFu)
    mem.Write32(dst, 0u); mem.Write32(dst2, 0u)
    runSdma [| 1u ||| (1u <<< 27); 7u; 0u
               uint32 src; uint32 (src >>> 32)
               uint32 dst; uint32 (dst >>> 32)
               uint32 dst2; uint32 (dst2 >>> 32) |]
    let copyValidOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read32 dst = 0xCAFE_B0BAu && mem.Read32 (dst + 4UL) = 0xDEED_BEEFu &&
        mem.Read32 dst2 = 0xCAFE_B0BAu && mem.Read32 (dst2 + 4UL) = 0xDEED_BEEFu

    // 5. WRITE_LINEAR overflow: 2 dwords at 0xFFFF_FFFF_FFFF_FFFCUL and multi-dword crossing UInt64.MaxValue.
    resetSdma ()
    let hiWr = 0xFFFF_FFFF_FFFF_FFFCUL
    runSdma [| 2u; uint32 hiWr; uint32 (hiWr >>> 32); 1u; 0xBAD0_8001u; 0xBAD0_8002u |]
    let writeOvOk =
        dev.SdmaFaulted 0 && faultStatus () = 0u && hasLog "WRITE_LINEAR address overflow"

    resetSdma ()
    mem.Write32(dst, 0u)
    runSdma [| 2u; uint32 dst; uint32 (dst >>> 32); 1u; 0x1234_5678u; 0x9ABC_DEF0u |]
    let writeValidOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read32 dst = 0x1234_5678u && mem.Read32 (dst + 4UL) = 0x9ABC_DEF0u

    // 6. CONST_FILL overflow: single-dword wrap and multi-chunk 8 KiB span crossing UInt64.MaxValue.
    resetSdma ()
    let hiFill1 = 0xFFFF_FFFF_FFFF_FFFCUL
    runSdma [| 11u ||| (2u <<< 30); uint32 hiFill1; uint32 (hiFill1 >>> 32); 0xFACE_0001u; 7u |]
    let fillOv1Ok =
        dev.SdmaFaulted 0 && faultStatus () = 0u && hasLog "CONST_FILL address overflow"

    resetSdma ()
    let hiFill2 = 0xFFFF_FFFF_FFFF_EC00UL
    runSdma [| 11u ||| (2u <<< 30); uint32 hiFill2; uint32 (hiFill2 >>> 32); 0xFACE_0002u; 8191u |]
    let fillOv2Ok =
        dev.SdmaFaulted 0 && faultStatus () = 0u && hasLog "CONST_FILL address overflow"

    resetSdma ()
    mem.Write32(dst, 0u); mem.Write32(dst + 4UL, 0u)
    runSdma [| 11u ||| (2u <<< 30); uint32 dst; uint32 (dst >>> 32); 0xFEED_F00Du; 7u |]
    let fillValidOk =
        not (dev.SdmaFaulted 0) &&
        mem.Read32 dst = 0xFEED_F00Du && mem.Read32 (dst + 4UL) = 0xFEED_F00Du

    // 7. Default 3-arg Navi22 remains cold (MP0/MP1/SDMA inactive).
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    cold.AttachMemory(mem)
    let coldBuf = Array.zeroCreate<byte> 4
    let coldGet off =
        cold.BarRead(5, off, coldBuf, 4)
        BitConverter.ToUInt32(coldBuf, 0)
    let coldSet off (v: uint32) =
        BitConverter.TryWriteBytes(Span(coldBuf, 0, 4), v) |> ignore
        cold.BarWrite(5, off, coldBuf, 4)
    coldSet (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    coldSet (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (rb >>> 8))
    coldSet (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (rb >>> 40))
    coldSet (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) (1u ||| (9u <<< 1))
    coldSet (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u
    coldSet (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR) 28u
    let coldOk =
        coldGet (uint64 (Chips.reg Chips.navi22 MP0 0 Navi22Regs.MP0_C2PMSG_81) * 4UL) = 0u &&
        not cold.PspSosAlive && cold.PspCommands = 0 &&
        cold.SdmaExecuted 0 = 0L && not (cold.SdmaFaulted 0)

    check "Navi W28 SDMA COPY/WRITE/CONST_FILL overflow guards & cold 3-arg Navi22"
        (copySrcOvOk && copyDstOvOk && copyBcastOvOk && copyValidOk &&
         writeOvOk && writeValidOk && fillOv1Ok && fillOv2Ok && fillValidOk && coldOk)
        $"copy={copySrcOvOk}/{copyDstOvOk}/{copyBcastOvOk}/{copyValidOk} write={writeOvOk}/{writeValidOk} fill={fillOv1Ok}/{fillOv2Ok}/{fillValidOk} cold={coldOk}"

let testVegaW28Psp10Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lintMsgs = ResizeArray<string>()
    let lint = Lint(fun m -> lintMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let psp = Psp10(ctx, gmc)
    gmc.Reset(); psp.Reset()

    let gartPt = 0x1A_0000UL
    let pRing = 0x1A_1000UL      // VMID0 VA 0x0000
    let pCmd = 0x1A_2000UL       // VMID0 VA 0x1000
    let pFw = 0x1A_3000UL        // VMID0 VA 0x2000
    let pFence = 0x1A_4000UL     // VMID0 VA 0x3000
    let pShm = 0x1A_5000UL       // VMID0 VA 0x4000
    let pTmr = 0x1A_6000UL       // VMID0 VA 0x5000
    let pTmr2 = 0x1A_7000UL      // VMID0 VA 0x6000
    let setGart idx pte = rawHost.W64(gartPt + uint64 (idx * 8), pte)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pFw ||| 1UL)
    setGart 3 (pFence ||| 1UL)
    setGart 4 (pShm ||| 1UL)
    setGart 5 (pTmr ||| 1UL)
    setGart 6 (pTmr2 ||| 1UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 6u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)

    let hasLint (substr: string) = lintMsgs |> Seq.exists (fun m -> m.Contains substr)
    let clearLint () = lint.Reset(); lintMsgs.Clear()
    let clearCmd () = Array.Clear(rawHost.Ram, int pCmd, 1024)
    let writeFrame slot cmdVa fenceVa fenceVal =
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, cmdVa)
        rawHost.W32(fr + 12UL, uint32 fenceVa)
        rawHost.W32(fr + 16UL, uint32 (fenceVa >>> 32))
        rawHost.W32(fr + 20UL, fenceVal)
    let initRing (baseVa: uint64) (sizeBytes: uint32) =
        regs.Write(Mp.MP0_SMN_C2PMSG_69, uint32 baseVa)
        regs.Write(Mp.MP0_SMN_C2PMSG_70, uint32 (baseVa >>> 32))
        regs.Write(Mp.MP0_SMN_C2PMSG_71, sizeBytes)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let resetPspAndRing () =
        psp.Reset()
        clearLint ()
        Array.Clear(rawHost.Ram, int pRing, 4096)
        Array.Clear(rawHost.Ram, int pFence, 4096)
        initRing 0UL 0x1000u

    // 1. DESTROY_RINGS (cmd 3u) clears ringBase/ringSize/ringActive/rptr.
    resetPspAndRing ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 4u) // LOAD_ASD
    rawHost.W32(pCmd + 28UL + 8UL, 0x200u)
    writeFrame 0 0x1000UL 0x3000UL 0x2801u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let preDestroyOk = psp.Commands = 1 && rawHost.R32(pFence) = 0x2801u
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 3u <<< 16) // DESTROY_RINGS
    let destroyAckOk = regs.Read(Mp.MP0_SMN_C2PMSG_64) = (0x80000000u ||| (3u <<< 16))
    writeFrame 1 0x1000UL 0x3000UL 0x2802u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let inactiveAfterDestroyOk = psp.Commands = 1 && rawHost.R32(pFence) = 0x2801u
    // Re-init with size=0 stays inactive; re-init with valid ring runs cleanly from rptr=0.
    initRing 0UL 0u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let zeroSizeInactiveOk = psp.Commands = 1
    initRing 0UL 0x1000u
    writeFrame 0 0x1000UL 0x3000UL 0x2803u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let reinitAfterDestroyOk = psp.Commands = 2 && rawHost.R32(pFence) = 0x2803u
    let destroyOk = preDestroyOk && destroyAckOk && inactiveAfterDestroyOk && zeroSizeInactiveOk && reinitAfterDestroyOk

    // 2. LOAD_IP_FW src + size and TMR dst + size wraparound guards.
    resetPspAndRing ()
    // Setup valid TMR at 0x5000 size 0x2000.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writeFrame 0 0x1000UL 0x3000UL 0x2810u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    // 2a. src = 0xFFFF_FFFF_FFFF_FFF8UL, size = 16 -> read overflow, no wraparound read from VA 0.
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0xFFFF_FFFF_FFFF_FFF8UL)
    rawHost.W32(pCmd + 36UL, 16u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writeFrame 1 0x1000UL 0x3000UL 0x2811u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let fwSrcOvOk =
        rawHost.R32(pCmd + 864UL) = 0xFFFF0005u &&
        not (psp.Loaded PspFw.VCN) && psp.Failures = 1 &&
        hasLint "HWLINT psp_fw_fault:" && hasLint "read address overflow"

    // 2b. tmrMc = 0xFFFF_FFFF_FFFF_F000UL, size = 0x2000 wraps past UInt64.MaxValue -> rejected at SETUP_TMR
    // (W37 front-door guard); prior valid TMR (0x5000, 0x2000) stays intact.
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0xFFFF_FFFF_FFFF_F000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writeFrame 2 0x1000UL 0x3000UL 0x2812u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 48u)
    let tmrOvRejectOk =
        rawHost.R32(pCmd + 864UL) = 0xFFFF0003u &&
        psp.Failures = 2 &&
        hasLint "HWLINT psp_tmr_fault:" && hasLint "address overflow"
    rawHost.W32(pRing, 0xAAAA_2800u)
    rawHost.W32(pFw, 0xDEAD_BEEFu)
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x2000UL)
    rawHost.W32(pCmd + 36UL, 0x2004u) // larger than preserved 0x2000 TMR -> rejected with no room
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writeFrame 3 0x1000UL 0x3000UL 0x2813u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 64u)
    let fwDstOvOk =
        tmrOvRejectOk &&
        rawHost.R32(pCmd + 864UL) = 0xFFFF0005u &&
        not (psp.Loaded PspFw.VCN) && psp.Failures = 3 &&
        rawHost.R32(pRing) = 0xAAAA_2800u

    // 2c. Valid TMR + LOAD_IP_FW succeeds.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writeFrame 4 0x1000UL 0x3000UL 0x2814u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 80u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x2000UL)
    rawHost.W32(pCmd + 36UL, 16u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writeFrame 5 0x1000UL 0x3000UL 0x2815u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 96u)
    let fwValidOk = rawHost.R32(pCmd + 864UL) = 0u && psp.Loaded PspFw.VCN && rawHost.R32(pTmr) = 0xDEAD_BEEFu

    // 3. INVOKE_CMD (3u) TA shared buffer wraparound guards (taCmd=1 QUERY_TA and taCmd=2).
    resetPspAndRing ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u) // LOAD_TA with shm = 0xFFFF_FFFF_FFFF_FFE0UL (shm + 32 wraps to VA 0!)
    rawHost.W32(pCmd + 28UL + 8UL, 0x100u)
    rawHost.W64(pCmd + 28UL + 16UL, 0xFFFF_FFFF_FFFF_FFE0UL)
    writeFrame 0 0x1000UL 0x3000UL 0x2820u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let sidOv1 = rawHost.R32(pCmd + 868UL)
    rawHost.W32(pRing, 0xAAAA_2801u)
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u) // INVOKE_CMD QUERY_TA
    rawHost.W32(pCmd + 28UL, sidOv1)
    rawHost.W32(pCmd + 32UL, 1u)
    writeFrame 1 0x1000UL 0x3000UL 0x2821u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let invokeQueryOvOk =
        psp.Failures = 1 && rawHost.R32(pRing) = 0xAAAA_2801u &&
        hasLint "HWLINT psp_ta_fault:" && hasLint "address overflow"

    resetPspAndRing ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u) // LOAD_TA with shm = 0xFFFF_FFFF_FFFF_FFF8UL (shm + 8 wraps to VA 0!)
    rawHost.W32(pCmd + 28UL + 8UL, 0x100u)
    rawHost.W64(pCmd + 28UL + 16UL, 0xFFFF_FFFF_FFFF_FFF8UL)
    writeFrame 0 0x1000UL 0x3000UL 0x2822u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let sidOv2 = rawHost.R32(pCmd + 868UL)
    rawHost.W32(pRing, 0xAAAA_2802u)
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u) // INVOKE_CMD taCmd=2
    rawHost.W32(pCmd + 28UL, sidOv2)
    rawHost.W32(pCmd + 32UL, 2u)
    writeFrame 1 0x1000UL 0x3000UL 0x2823u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let invokeOtherOvOk =
        psp.Failures = 1 && rawHost.R32(pRing) = 0xAAAA_2802u &&
        hasLint "HWLINT psp_ta_fault:" && hasLint "address overflow"

    // Valid INVOKE_CMD QUERY_TA still works cleanly.
    resetPspAndRing ()
    rawHost.W32(pShm + 0UL, 1u); rawHost.W32(pShm + 4UL, 1u); rawHost.W32(pShm + 8UL, 0u); rawHost.W32(pShm + 32UL, 0u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u)
    rawHost.W32(pCmd + 28UL + 8UL, 0x100u)
    rawHost.W64(pCmd + 28UL + 16UL, 0x4000UL)
    writeFrame 0 0x1000UL 0x3000UL 0x2824u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let sidValid = rawHost.R32(pCmd + 868UL)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, sidValid)
    rawHost.W32(pCmd + 32UL, 1u)
    writeFrame 1 0x1000UL 0x3000UL 0x2825u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let invokeValidOk =
        psp.Failures = 0 && rawHost.R32(pShm + 4UL) = 0u && rawHost.R32(pShm + 32UL) = 0xABu

    // 4. processRing frameAddr / cmdMc / fenceMc wraparound guards.
    psp.Reset(); clearLint ()
    rawHost.W32(pRing, 0xAAAA_2803u)
    initRing 0xFFFF_FFFF_FFFF_FFE0UL 128u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let ringOvOk =
        psp.Failures = 1 && psp.Commands = 0 &&
        hasLint "HWLINT psp_ring_fault:" && hasLint "address overflow"

    resetPspAndRing ()
    writeFrame 0 0xFFFF_FFFF_FFFF_FC04UL 0x3000UL 0x2830u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let cmdOvOk =
        psp.Failures = 1 && psp.Commands = 0 &&
        hasLint "HWLINT psp_cmd_fault:" && hasLint "address overflow"

    resetPspAndRing ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 7u) // DESTROY_TMR (advance rptr to slot 1)
    writeFrame 0 0x1000UL 0x3000UL 0x2830u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    rawHost.W32(pRing, 0xAAAA_2804u)
    clearLint ()
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writeFrame 1 0x1000UL 0xFFFF_FFFF_FFFF_FFFEUL 0x2831u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let fenceOvOk =
        psp.Failures = 1 && psp.Commands = 1 && rawHost.R32(pRing) = 0xAAAA_2804u &&
        hasLint "HWLINT psp_fence_fault:" && hasLint "address overflow"

    check $"{chipName} Vega W28 Psp10 DESTROY_RINGS & LOAD_IP_FW/INVOKE_CMD/GPCOM wraparound guards"
        (destroyOk && fwSrcOvOk && fwDstOvOk && fwValidOk &&
         invokeQueryOvOk && invokeOtherOvOk && invokeValidOk &&
         ringOvOk && cmdOvOk && fenceOvOk)
        $"destroy={destroyOk}({preDestroyOk}/{destroyAckOk}/{inactiveAfterDestroyOk}/{zeroSizeInactiveOk}/{reinitAfterDestroyOk}) fw={fwSrcOvOk}/{fwDstOvOk}/{fwValidOk} inv={invokeQueryOvOk}/{invokeOtherOvOk}/{invokeValidOk} gpcom={ringOvOk}/{cmdOvOk}/{fenceOvOk}"

let private testVegaW29VmViewGuards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(level, msg) = (rawHost :> IAmdHost).Log(level, msg) }
    let clock = ManualClock()
    let lint = Lint(fun _ -> ())
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    gmc.Reset()

    let gartPt = 0x10_0000UL
    let pZero = 0x11_0000UL
    rawHost.W64(gartPt, pZero ||| 1UL) // GART VA 0x0 -> pZero
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)

    let view = VmView(gmc.Mm, mem, 0)
    let clearFault () = regs.Write(Mmhub.VM_L2_PROTECTION_FAULT_CNTL, 1u)
    let faultStatus () = regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_STATUS)
    let fill (b: byte[]) v = Array.Fill(b, v)
    let allEq (b: byte[]) v = b |> Array.forall ((=) v)

    rawHost.W32(pZero, 0xCAFE_BABEu)
    let buf = Array.zeroCreate<byte> 8

    // ReadBytes negative/bounds guards
    clearFault ()
    fill buf 0x5Auy
    let rdNegLenOk = not (view.ReadBytes(0UL, buf, 0, -1)) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdNegOffOk = not (view.ReadBytes(0UL, buf, -1, 4)) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdOffOverOk = not (view.ReadBytes(0UL, buf, 9, 0)) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdLenOverOk = not (view.ReadBytes(0UL, buf, 6, 4)) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdMaxLenOk = not (view.ReadBytes(0UL, buf, 1, Int32.MaxValue)) && allEq buf 0x5Auy && faultStatus () = 0u

    // ReadBytes UInt64.MaxValue wraparound guards (must NOT wrap to VA 0 or latch a fault)
    let rdWrap4Ok = not (view.ReadBytes(UInt64.MaxValue - 2UL, buf, 0, 4)) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdWrap2Ok = not (view.ReadBytes(UInt64.MaxValue, buf, 0, 2)) && allEq buf 0x5Auy && faultStatus () = 0u

    // ReadBytes exact top-byte edge (len=1 at MaxValue): passes guard, faults cleanly without wrap
    clearFault ()
    fill buf 0x5Auy
    let rdTop1EdgeOk =
        not (view.ReadBytes(UInt64.MaxValue, buf, 0, 1)) &&
        buf.[0] = 0uy && buf.[1] = 0x5Auy && faultStatus () <> 0u

    // ReadBytes len=0 at MaxValue and valid read at VA 0
    clearFault ()
    fill buf 0x5Auy
    let rdZeroLenOk = view.ReadBytes(UInt64.MaxValue, buf, 0, 0) && allEq buf 0x5Auy && faultStatus () = 0u
    let rdValidOk = view.ReadBytes(0UL, buf, 0, 4) && BitConverter.ToUInt32(buf, 0) = 0xCAFE_BABEu && faultStatus () = 0u

    // WriteBytes negative/bounds guards
    clearFault ()
    rawHost.W32(pZero, 0xDEAD_BEEFu)
    fill buf 0xA5uy
    let wrNegLenOk = not (view.WriteBytes(0UL, buf, 0, -1)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrNegOffOk = not (view.WriteBytes(0UL, buf, -1, 4)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrOffOverOk = not (view.WriteBytes(0UL, buf, 9, 0)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrLenOverOk = not (view.WriteBytes(0UL, buf, 6, 4)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrMaxLenOk = not (view.WriteBytes(0UL, buf, 1, Int32.MaxValue)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u

    // WriteBytes UInt64.MaxValue wraparound guards (must NOT wrap to VA 0 or latch a fault)
    let wrWrap4Ok = not (view.WriteBytes(UInt64.MaxValue - 2UL, buf, 0, 4)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrWrap2Ok = not (view.WriteBytes(UInt64.MaxValue, buf, 0, 2)) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u

    // WriteBytes exact top-byte edge (len=1 at MaxValue): passes guard, faults cleanly without touching VA 0
    clearFault ()
    let wrTop1EdgeOk =
        not (view.WriteBytes(UInt64.MaxValue, buf, 0, 1)) &&
        rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () <> 0u

    // WriteBytes len=0 at MaxValue and valid write at VA 0
    clearFault ()
    BitConverter.TryWriteBytes(Span(buf, 0, 4), 0x1234_5678u) |> ignore
    let wrZeroLenOk = view.WriteBytes(UInt64.MaxValue, buf, 0, 0) && rawHost.R32(pZero) = 0xDEAD_BEEFu && faultStatus () = 0u
    let wrValidOk = view.WriteBytes(0UL, buf, 0, 4) && rawHost.R32(pZero) = 0x1234_5678u && faultStatus () = 0u

    let rdOk = rdNegLenOk && rdNegOffOk && rdOffOverOk && rdLenOverOk && rdMaxLenOk && rdWrap4Ok && rdWrap2Ok && rdTop1EdgeOk && rdZeroLenOk && rdValidOk
    let wrOk = wrNegLenOk && wrNegOffOk && wrOffOverOk && wrLenOverOk && wrMaxLenOk && wrWrap4Ok && wrWrap2Ok && wrTop1EdgeOk && wrZeroLenOk && wrValidOk
    check $"{chipName} Vega W29 VmView ReadBytes/WriteBytes bounds & wraparound guards"
        (rdOk && wrOk)
        $"rd={rdOk}({rdNegLenOk}/{rdNegOffOk}/{rdOffOverOk}/{rdLenOverOk}/{rdMaxLenOk}/{rdWrap4Ok}/{rdWrap2Ok}/{rdTop1EdgeOk}/{rdZeroLenOk}/{rdValidOk}) wr={wrOk}({wrNegLenOk}/{wrNegOffOk}/{wrOffOverOk}/{wrLenOverOk}/{wrMaxLenOk}/{wrWrap4Ok}/{wrWrap2Ok}/{wrTop1EdgeOk}/{wrZeroLenOk}/{wrValidOk})"

let private testNavi22W29Guards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let sdmaOff inst rel = gcOff (rel + inst * Navi22Regs.SDMA_INSTANCE_STRIDE)
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldSos0 = getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81)
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_69) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS
    let coldOk =
        coldSos0 = 0u && not cold.PspSosAlive && not cold.PspKmRingActive &&
        cold.PspKmRingBase = 0UL && cold.PspKmRingSize = 0u && cold.PspKmRingRptr = 0u &&
        cold.PspCommands = 0 && cold.PspFailures = 0

    // 2. Opt-in Navi22 PSP / CP / SDMA / HQD W29 guards.
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let mem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let db64 (dwOff: int) (v: uint64) =
        BitConverter.TryWriteBytes(Span(buf, 0, 8), v) |> ignore
        dev.BarWrite(2, uint64 dwOff * 4UL, buf, 8)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        mem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)

    let pspRing = 0x1C00_0000UL
    let pspCmd = 0x1C00_2000UL
    let pspFence = 0x1C00_3000UL
    let pspTmr = 0x1C01_0000UL
    let fwSrc = 0x1C02_0000UL
    mem.Write32(fwSrc, 0x0102_0304u)
    mem.Write32(fwSrc + 4UL, 0x0506_0708u)
    let initPspRing (baseAddr: uint64) (sizeBytes: uint32) =
        set (mpOff Navi22Regs.MP0_C2PMSG_69) (uint32 baseAddr)
        set (mpOff Navi22Regs.MP0_C2PMSG_70) (uint32 (baseAddr >>> 32))
        set (mpOff Navi22Regs.MP0_C2PMSG_71) sizeBytes
        set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    let submitPsp (ringBase: uint64) (slot: int) (cmdId: uint32) (p0: uint64) (p1: uint32) (p2: uint32) (fenceVal: uint32) =
        let cmdBytes = Array.zeroCreate<byte> 1024
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 0, 4), 1024u)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 8, 4), cmdId)
        Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(cmdBytes, 28, 8), p0)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 36, 4), p1)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 40, 4), p2)
        mem.WriteBytes(pspCmd, cmdBytes, 0, cmdBytes.Length) |> ignore
        let fr = Array.zeroCreate<byte> 64
        Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(fr, 0, 8), pspCmd)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 12, 4), uint32 pspFence)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 16, 4), uint32 (pspFence >>> 32))
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 20, 4), fenceVal)
        mem.WriteBytes(ringBase + uint64 (slot * 64), fr, 0, fr.Length) |> ignore
        mem.Write32(pspFence, 0u)
        set (mpOff Navi22Regs.MP0_C2PMSG_67) (uint32 ((slot + 1) * 16))
        mem.Read32(pspCmd + 864UL), mem.Read32(pspFence)

    // 2a. PSP_CMD_DESTROY_RINGS clears base, size, active, rptr (parity with Psp10.fs).
    logs.Clear()
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    initPspRing pspRing 0x1000u
    let st0, fn0 = submitPsp pspRing 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u 0x2901u
    let preDestroyOk =
        st0 = Navi22Regs.PSP_GFX_STATUS_OK && fn0 = 0x2901u &&
        dev.PspKmRingActive && dev.PspKmRingBase = pspRing && dev.PspKmRingSize = 0x1000u && dev.PspKmRingRptr = 16u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS
    let destroyClearedOk =
        not dev.PspKmRingActive && dev.PspKmRingBase = 0UL && dev.PspKmRingSize = 0u && dev.PspKmRingRptr = 0u &&
        get (mpOff Navi22Regs.MP0_C2PMSG_64) = (0x80000000u ||| Navi22Regs.PSP_CMD_DESTROY_RINGS)
    let cmdsBefore = dev.PspCommands
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 32u
    let destroyInactiveOk = dev.PspCommands = cmdsBefore

    // 2b. PSP GPCOM ring address wraparound guard.
    logs.Clear()
    initPspRing 0xFFFF_FFFF_FFFF_FFD0UL 0x100u
    let cmdsPreRingOv = dev.PspCommands
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspRingOvOk = dev.PspCommands = cmdsPreRingOv && hasLog "PSP GPCOM ring address overflow"
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS

    // 2c. PSP executePspCmd LOAD_IP_FW guards (oversized/negative fwSize, src wrap, dst wrap, valid follow-up).
    logs.Clear()
    mem.Write32(0UL, 0xDEAD_BEEFu)
    initPspRing pspRing 0x1000u
    let tmrBigSt, _ = submitPsp pspRing 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0xFFFF_F000u 0u 0x2910u
    let fwNegSt, _ = submitPsp pspRing 1 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 0x8000_0000u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) 0x2911u
    let fwBigSt, _ = submitPsp pspRing 2 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 0x0200_0000u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) 0x2912u
    let fwSrcOvSt, _ = submitPsp pspRing 3 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW 0xFFFF_FFFF_FFFF_FFFEUL 16u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) 0x2913u
    let fwGuards1Ok =
        tmrBigSt = Navi22Regs.PSP_GFX_STATUS_OK &&
        fwNegSt = Navi22Regs.PSP_GFX_STATUS_NO_MEM &&
        fwBigSt = Navi22Regs.PSP_GFX_STATUS_NO_MEM &&
        fwSrcOvSt = Navi22Regs.PSP_GFX_STATUS_NO_MEM &&
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0).IsNone &&
        hasLog "PSP LOAD_IP_FW address overflow"

    logs.Clear()
    let tmrHiSt, _ = submitPsp pspRing 4 Navi22Regs.GFX_CMD_ID_SETUP_TMR 0xFFFF_FFFF_FFFF_F000UL 0x2000u 0u 0x2914u
    // W37 rejects overflowing SETUP_TMR upfront, keeping the prior TMR (pspTmr, 0xFFFF_F000u) intact.
    let fwDstOvOk =
        tmrHiSt = Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM &&
        dev.PspTmrBase = pspTmr && dev.PspTmrSize = 0xFFFF_F000UL &&
        mem.Read32(0UL) = 0xDEAD_BEEFu &&
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0).IsNone

    let tmrGoodSt, _ = submitPsp pspRing 6 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u 0x2916u
    let fwGoodSt, _ = submitPsp pspRing 7 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) 0x2917u
    let fwValidOk =
        tmrGoodSt = Navi22Regs.PSP_GFX_STATUS_OK &&
        fwGoodSt = Navi22Regs.PSP_GFX_STATUS_OK &&
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0).IsSome

    let pspOk = preDestroyOk && destroyClearedOk && destroyInactiveOk && pspRingOvOk && fwGuards1Ok && fwDstOvOk && fwValidOk

    // 2d. GFX10 CP packets: WRITE_DATA, DMA_DATA, COND_WRITE wraparound guards.
    let cpRb = 0x1C04_0000UL
    let cpDst = 0x1C05_0000UL
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u // 512 dwords
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (cpRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    mem.Write32(0UL, 0xDEAD_BEEFu)
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_WRITE_DATA 4; (5u <<< 8); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0x1111_2222u; 0x3333_4444u |]
    let wdOvOk = dev.CpFaulted && faultStatus () = 0u && mem.Read32(0UL) = 0xDEAD_BEEFu && hasLog "GFX10 WRITE_DATA address overflow"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_WRITE_DATA 4; (5u <<< 8); uint32 cpDst; uint32 (cpDst >>> 32); 0xAAAA_5555u; 0xBBBB_6666u |]
    let wdValidOk = not dev.CpFaulted && mem.Read32(cpDst) = 0xAAAA_5555u && mem.Read32(cpDst + 4UL) = 0xBBBB_6666u

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_DMA_DATA 5; (2u <<< 29) ||| (3u <<< 20); 0xCAFE_1234u; 0u; 0xFFFF_FFF8u; 0xFFFF_FFFFu; 16u |]
    let dmaDstOvOk = dev.CpFaulted && faultStatus () = 0u && mem.Read32(0UL) = 0xDEAD_BEEFu && hasLog "GFX10 DMA_DATA address overflow"

    resetCp ()
    mem.Write32(cpDst, 0x7777_8888u)
    runCpPkt [| pkt3 Navi22Regs.PACKET3_DMA_DATA 5; (3u <<< 29) ||| (3u <<< 20); 0xFFFF_FFF8u; 0xFFFF_FFFFu; uint32 cpDst; uint32 (cpDst >>> 32); 16u |]
    let dmaSrcOvOk = dev.CpFaulted && faultStatus () = 0u && mem.Read32(cpDst) = 0x7777_8888u && hasLog "GFX10 DMA_DATA address overflow"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; (1u <<< 4) ||| (1u <<< 8) ||| 3u; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0u; 0xFFFFFFFFu; uint32 cpDst; uint32 (cpDst >>> 32); 0x9999u |]
    let cwHighOk = dev.CpFaulted && mem.Read32(cpDst) = 0x7777_8888u && mem.Read32(0UL) = 0xDEAD_BEEFu

    resetCp ()
    mem.Write32(cpDst + 16UL, 0x1234u)
    mem.Write32(cpDst + 20UL, 0u)
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; (1u <<< 4) ||| (1u <<< 8) ||| 3u; uint32 (cpDst + 16UL); uint32 ((cpDst + 16UL) >>> 32); 0x1234u; 0xFFFFFFFFu; uint32 (cpDst + 20UL); uint32 ((cpDst + 20UL) >>> 32); 0x5678u |]
    let cwValidOk = not dev.CpFaulted && mem.Read32(cpDst + 20UL) = 0x5678u

    // 2e. Ring-fetch wraparound guards: SDMA0, CP ring 0, and HQD(1,0,1).
    let hiRbBase = 0xFFFF_FFFF_FFFF_FF00UL
    // SDMA0: rMod = 0x100 -> rbBase + rMod wraps to 0UL.
    logs.Clear()
    clearFault ()
    set (gc1Off Navi22Regs.SDMA0_UCODE_ADDR) 0u
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 0x1u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (hiRbBase >>> 8))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (hiRbBase >>> 40))
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 1u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR) 0x100u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR_HI) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) ((7u <<< 1) ||| 1u) // 512 B
    set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
    set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR) 0x120u
    let sdmaRingOvOk = dev.SdmaFaulted 0 && faultStatus () = 0u && hasLog "SDMA0 ring fetch address overflow"

    // CP ring 0: rMod = 0, availDw = 65 (260 B) -> rbBase + 259 wraps past UInt64.MaxValue.
    logs.Clear()
    clearFault ()
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (hiRbBase >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (hiRbBase >>> 40))
    set (gcOff Navi22Regs.CP_RB0_CNTL) 8u // 512 dwords
    set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 65u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let cpRingOvOk = dev.CpFaulted && faultStatus () = 0u && hasLog "GFX10 CP ring fetch address overflow"

    // HQD(1,0,1): rMod = 0x40 dw (rOff = 0x100 B) -> rbBase + rOff wraps to 0UL.
    logs.Clear()
    clearFault ()
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (0u <<< 0) ||| (1u <<< 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hiRbBase >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hiRbBase >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u // 512 dwords
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0x40u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0x48u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let hqdRingOvOk = dev.HqdFaulted(1, 0, 1) && faultStatus () = 0u && hasLog "GFX10 HQD(1,0,1) ring fetch address overflow"

    let cpOk = wdOvOk && wdValidOk && dmaDstOvOk && dmaSrcOvOk && cwHighOk && cwValidOk
    let ringOvOk = sdmaRingOvOk && cpRingOvOk && hqdRingOvOk
    check "Navi22 W29 cold 3-arg, PSP11 DESTROY_RINGS/LOAD_IP_FW, CP packet & ring-fetch wraparound guards"
        (coldOk && pspOk && cpOk && ringOvOk)
        $"cold={coldOk} psp={pspOk}({preDestroyOk}/{destroyClearedOk}/{destroyInactiveOk}/{pspRingOvOk}/{fwGuards1Ok}/{fwDstOvOk}/{fwValidOk}) cp={cpOk}({wdOvOk}/{wdValidOk}/{dmaDstOvOk}/{dmaSrcOvOk}/{cwHighOk}/{cwValidOk}) ring={ringOvOk}({sdmaRingOvOk}/{cpRingOvOk}/{hqdRingOvOk})"

let private testVegaW30Psp10Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let logMsgs = ResizeArray<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let clock = ManualClock()
    let lint = Lint(fun m -> logMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let psp = Psp10(ctx, gmc)
    gmc.Reset()
    psp.Reset()
    let gartPt, pRing, pCmd, pFw, pFence, pTmr = 0x10000UL, 0x20000UL, 0x21000UL, 0x22000UL, 0x23000UL, 0x24000UL
    let setGart i pte = rawHost.W64(gartPt + uint64 (i * 8), pte)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pFw ||| 1UL)
    setGart 3 (pFence ||| 1UL)
    setGart 4 (pTmr ||| 1UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 4u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let submitPsp slot id p0 p1 p2 fv =
        Array.Clear(rawHost.Ram, int pCmd, 1024)
        rawHost.W32(pCmd + 8UL, id)
        rawHost.W64(pCmd + 28UL, p0)
        rawHost.W32(pCmd + 36UL, p1)
        rawHost.W32(pCmd + 40UL, p2)
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, 0x1000UL)
        rawHost.W32(fr + 12UL, 0x3000u)
        rawHost.W32(fr + 16UL, 0u)
        rawHost.W32(fr + 20UL, fv)
        rawHost.W32(pFence, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, uint32 ((slot + 1) * 16))
        rawHost.R32(pCmd + 864UL), rawHost.R32(pFence)
    // Setup a 32 MiB TMR so only maxPspFwBytes (16 MiB) blocks 0x0100_0001 and 0x0200_0000.
    rawHost.W32(pFw, 0x55AA_3001u)
    let stTmr, fnTmr = submitPsp 0 5u 0x4000UL 0x0200_0000u 0u 0x3001u
    let stOver1, fnOver1 = submitPsp 1 6u 0x2000UL 0x0100_0001u (uint32 PspFw.SDMA0) 0x3002u
    let stOver32, fnOver32 = submitPsp 2 6u 0x2000UL 0x0200_0000u (uint32 PspFw.SDMA0) 0x3003u
    let stNeg, fnNeg = submitPsp 3 6u 0x2000UL 0x8000_0000u (uint32 PspFw.SDMA0) 0x3004u
    let rejectsOk =
        stTmr = 0u && fnTmr = 0x3001u &&
        stOver1 = 0xFFFF0005u && fnOver1 = 0x3002u &&
        stOver32 = 0xFFFF0005u && fnOver32 = 0x3003u &&
        stNeg = 0xFFFF0005u && fnNeg = 0x3004u &&
        not (psp.Loaded PspFw.SDMA0) &&
        psp.Failures = 3 &&
        (logMsgs |> Seq.exists (fun m -> m.Contains "no room in TMR"))
    let stGood, fnGood = submitPsp 4 6u 0x2000UL 0x1000u (uint32 PspFw.SDMA0) 0x3005u
    let goodOk =
        stGood = 0u && fnGood = 0x3005u &&
        psp.Loaded PspFw.SDMA0 &&
        rawHost.R32(pTmr) = 0x55AA_3001u &&
        psp.Commands = 5
    check $"{chipName} Vega W30 Psp10 LOAD_IP_FW maxPspFwBytes (16 MiB) guard"
        (rejectsOk && goodOk)
        $"rejects={rejectsOk}(st={stOver1:x}/{stOver32:x}/{stNeg:x},fails={psp.Failures}) good={goodOk}(st={stGood:x},cmds={psp.Commands})"

type private FaultInjectingNavi22Memory(inner: INavi22Memory) =
    member val FailWriteRange : (uint64 * uint64) option = None with get, set
    interface INavi22Memory with
        member _.Size = inner.Size
        member _.ReadBytes(addr, dst, dstOff, len) = inner.ReadBytes(addr, dst, dstOff, len)
        member this.WriteBytes(addr, src, srcOff, len) =
            match this.FailWriteRange with
            | Some (lo, hi) when len > 0 && addr <= hi && addr + uint64 (len - 1) >= lo -> false
            | _ -> inner.WriteBytes(addr, src, srcOff, len)

let private testNavi22W30Guards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldSos0 = getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81)
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_69) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let coldOk =
        coldSos0 = 0u && not cold.PspSosAlive && not cold.PspKmRingActive &&
        cold.PspTmrBase = 0UL && cold.PspTmrSize = 0UL &&
        not (cold.SdmaUcodeLoaded 0) && not (cold.SdmaUcodeLoaded 1) &&
        cold.PspCommands = 0 && cold.PspFailures = 0 &&
        not cold.CpFaulted && cold.CpExecuted = 0L

    // 2. Deferred PSP v11 executePspCmd commits on response/fence faults.
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    let mem = FaultInjectingNavi22Memory(rawMem)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    let pspRing = 0x1D00_0000UL
    let pspCmd = 0x1D00_2000UL
    let pspFence = 0x1D00_3000UL
    let pspTmr = 0x1D01_0000UL
    let fwSrc = 0x1D02_0000UL
    rawMem.Write32(fwSrc, 0x3000_0001u)
    rawMem.Write32(fwSrc + 4UL, 0x3000_0002u)
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    set (mpOff Navi22Regs.MP0_C2PMSG_69) (uint32 pspRing)
    set (mpOff Navi22Regs.MP0_C2PMSG_70) (uint32 (pspRing >>> 32))
    set (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING

    let stageAndKick slot cmdId p0 p1 p2 fenceAddr fenceVal =
        let cmdBytes = Array.zeroCreate<byte> 1024
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 0, 4), 1024u)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 8, 4), cmdId)
        Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(cmdBytes, 28, 8), p0)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 36, 4), p1)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 40, 4), p2)
        rawMem.WriteBytes(pspCmd, cmdBytes, 0, cmdBytes.Length) |> ignore
        let fr = Array.zeroCreate<byte> 64
        Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(fr, 0, 8), pspCmd)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 12, 4), uint32 fenceAddr)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 16, 4), uint32 (fenceAddr >>> 32))
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 20, 4), fenceVal)
        rawMem.WriteBytes(pspRing + uint64 (slot * 64), fr, 0, fr.Length) |> ignore
        rawMem.Write32(pspFence, 0u)
        set (mpOff Navi22Regs.MP0_C2PMSG_67) (uint32 ((slot + 1) * 16))
        rawMem.Read32(pspCmd + 864UL), rawMem.Read32(pspFence)

    // 2a. SETUP_TMR: response fault, fence overflow, fence fault, then clean retry on slot 0.
    logs.Clear()
    mem.FailWriteRange <- Some (pspCmd + 864UL, pspCmd + 959UL)
    stageAndKick 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u pspFence 0x3010u |> ignore
    let setupRespFailOk =
        dev.PspTmrBase = 0UL && dev.PspTmrSize = 0UL && dev.PspCommands = 0 &&
        dev.PspKmRingRptr = 0u && dev.PspFailures = 1 && hasLog "PSP response write fault"
    logs.Clear()
    mem.FailWriteRange <- None
    stageAndKick 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u 0xFFFF_FFFF_FFFF_FFFEUL 0x3011u |> ignore
    let setupFenceOvOk =
        dev.PspTmrBase = 0UL && dev.PspTmrSize = 0UL && dev.PspCommands = 0 &&
        dev.PspKmRingRptr = 0u && dev.PspFailures = 2 && hasLog "PSP fence address overflow"
    logs.Clear()
    mem.FailWriteRange <- Some (pspFence, pspFence + 3UL)
    stageAndKick 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u pspFence 0x3012u |> ignore
    let setupFenceFailOk =
        dev.PspTmrBase = 0UL && dev.PspTmrSize = 0UL && dev.PspCommands = 0 &&
        dev.PspKmRingRptr = 0u && dev.PspFailures = 3 && hasLog "PSP fence write fault"
    mem.FailWriteRange <- None
    let stSetup, fnSetup = stageAndKick 0 Navi22Regs.GFX_CMD_ID_SETUP_TMR pspTmr 0x4000u 0u pspFence 0x3013u
    let setupRetryOk =
        stSetup = Navi22Regs.PSP_GFX_STATUS_OK && fnSetup = 0x3013u &&
        dev.PspTmrBase = pspTmr && dev.PspTmrSize = 0x4000UL &&
        dev.PspCommands = 1 && dev.PspKmRingRptr = 16u && dev.PspFailures = 3

    // 2b. LOAD_IP_FW SDMA0: response fault, fence fault, then clean retry on slot 1.
    mem.FailWriteRange <- Some (pspCmd + 864UL, pspCmd + 959UL)
    stageAndKick 1 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) pspFence 0x3020u |> ignore
    let fw0RespFailOk =
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0).IsNone && not (dev.SdmaUcodeLoaded 0) &&
        dev.PspCommands = 1 && dev.PspKmRingRptr = 16u && dev.PspFailures = 4
    mem.FailWriteRange <- Some (pspFence, pspFence + 3UL)
    stageAndKick 1 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) pspFence 0x3021u |> ignore
    let fw0FenceFailOk =
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0).IsNone && not (dev.SdmaUcodeLoaded 0) &&
        dev.PspCommands = 1 && dev.PspKmRingRptr = 16u && dev.PspFailures = 5
    mem.FailWriteRange <- None
    let stFw0, fnFw0 = stageAndKick 1 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA0) pspFence 0x3022u
    let fw0RetryOk =
        stFw0 = Navi22Regs.PSP_GFX_STATUS_OK && fnFw0 = 0x3022u &&
        dev.SdmaUcodeLoaded 0 && dev.PspCommands = 2 && dev.PspKmRingRptr = 32u &&
        match dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA0 with
        | Some fw -> fw.TmrMc = pspTmr && fw.Size = 8 && fw.Version = 0x3000_0001u
        | None -> false

    // 2c. LOAD_IP_FW SDMA1: fence fault must NOT advance tmrNext; retry lands at pspTmr + 0x1000.
    mem.FailWriteRange <- Some (pspFence, pspFence + 3UL)
    stageAndKick 2 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA1) pspFence 0x3023u |> ignore
    let fw1FenceFailOk =
        (dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA1).IsNone && not (dev.SdmaUcodeLoaded 1) &&
        dev.PspCommands = 2 && dev.PspKmRingRptr = 32u && dev.PspFailures = 6
    mem.FailWriteRange <- None
    let stFw1, fnFw1 = stageAndKick 2 Navi22Regs.GFX_CMD_ID_LOAD_IP_FW fwSrc 8u (uint32 Navi22Regs.GFX_FW_TYPE_SDMA1) pspFence 0x3024u
    let fw1RetryOk =
        stFw1 = Navi22Regs.PSP_GFX_STATUS_OK && fnFw1 = 0x3024u &&
        dev.SdmaUcodeLoaded 1 && dev.PspCommands = 3 && dev.PspKmRingRptr = 48u &&
        match dev.PspLoadedFw Navi22Regs.GFX_FW_TYPE_SDMA1 with
        | Some fw -> fw.TmrMc = pspTmr + 0x1000UL && fw.Size = 8
        | None -> false

    // 2d. DESTROY_TMR: response fault & fence fault preserve TMR; retry clears TMR.
    mem.FailWriteRange <- Some (pspCmd + 864UL, pspCmd + 959UL)
    stageAndKick 3 Navi22Regs.GFX_CMD_ID_DESTROY_TMR 0UL 0u 0u pspFence 0x3030u |> ignore
    let destroyRespFailOk = dev.PspTmrBase = pspTmr && dev.PspTmrSize = 0x4000UL && dev.PspCommands = 3 && dev.PspKmRingRptr = 48u
    mem.FailWriteRange <- Some (pspFence, pspFence + 3UL)
    stageAndKick 3 Navi22Regs.GFX_CMD_ID_DESTROY_TMR 0UL 0u 0u pspFence 0x3031u |> ignore
    let destroyFenceFailOk = dev.PspTmrBase = pspTmr && dev.PspTmrSize = 0x4000UL && dev.PspCommands = 3 && dev.PspKmRingRptr = 48u
    mem.FailWriteRange <- None
    let stDst, fnDst = stageAndKick 3 Navi22Regs.GFX_CMD_ID_DESTROY_TMR 0UL 0u 0u pspFence 0x3032u
    let destroyRetryOk =
        stDst = Navi22Regs.PSP_GFX_STATUS_OK && fnDst = 0x3032u &&
        dev.PspTmrBase = 0UL && dev.PspTmrSize = 0UL && dev.PspCommands = 4 && dev.PspKmRingRptr = 64u

    let pspDeferOk =
        setupRespFailOk && setupFenceOvOk && setupFenceFailOk && setupRetryOk &&
        fw0RespFailOk && fw0FenceFailOk && fw0RetryOk &&
        fw1FenceFailOk && fw1RetryOk &&
        destroyRespFailOk && destroyFenceFailOk && destroyRetryOk

    // 3. Explicit UInt64.MaxValue - 7UL checks at 4-byte-aligned 0xFFFF_FFFF_FFFF_FFFCUL.
    let cpRb = 0x1D04_0000UL
    let cpDst = 0x1D05_0000UL
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (cpRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    rawMem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)
    rawMem.Write64(cpDst, 0x1111_2222_3333_4444UL)

    // 3a. PACKET3_COPY_DATA is64=true src & dst at 0xFFFF_FFFF_FFFF_FFFCUL, plus valid 64-bit copy.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 1u ||| (2u <<< 8) ||| (1u <<< 16); 0xFFFF_FFFCu; 0xFFFF_FFFFu; uint32 cpDst; uint32 (cpDst >>> 32) |]
    let cdSrcOvOk =
        dev.CpFaulted && faultStatus () = 0u && rawMem.Read64(cpDst) = 0x1111_2222_3333_4444UL &&
        hasLog "GFX10 COPY_DATA src address overflow"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0xAAAA_BBBBu; 0xCCCC_DDDDu; 0xFFFF_FFFCu; 0xFFFF_FFFFu |]
    let cdDstOvOk =
        dev.CpFaulted && faultStatus () = 0u && rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 COPY_DATA dst address overflow"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x5566_7788u; 0x1122_3344u; uint32 cpDst; uint32 (cpDst >>> 32) |]
    let cdValidOk = not dev.CpFaulted && rawMem.Read64(cpDst) = 0x1122_3344_5566_7788UL

    // 3b. PACKET3_RELEASE_MEM dataSel=2 and dataSel=3 at 0xFFFF_FFFF_FFFF_FFFCUL, plus valid dataSel=2.
    let eopsBefore = dev.CpEops
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29) ||| (2u <<< 24); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0x1234_5678u; 0x9ABC_DEF0u |]
    let rm2OvOk =
        dev.CpFaulted && faultStatus () = 0u && dev.CpEops = eopsBefore &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL && hasLog "GFX10 RELEASE_MEM dataSel=2 address overflow"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29) ||| (2u <<< 24); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0u; 0u |]
    let rm3OvOk =
        dev.CpFaulted && faultStatus () = 0u && dev.CpEops = eopsBefore &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL && hasLog "GFX10 RELEASE_MEM dataSel=3 address overflow"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29); uint32 (cpDst + 16UL); uint32 ((cpDst + 16UL) >>> 32); 0xCAFE_BABEu; 0xDEAD_BEEFu |]
    let rmValidOk = not dev.CpFaulted && rawMem.Read64(cpDst + 16UL) = 0xDEAD_BEEF_CAFE_BABEUL

    // 3c. PACKET3_QUERY_STATUS (KIQ HQD 1,0,0) at 0xFFFF_FFFF_FFFF_FFFCUL, plus valid write.
    let kiqRb = 0x1D06_0000UL
    let qsPkt addrLo addrHi vLo vHi =
        [| pkt3 Navi22Regs.PACKET3_QUERY_STATUS 5; 0u; 0u; addrLo; addrHi; vLo; vHi |]
    let runKiqPkt (dws: uint32[]) =
        logs.Clear()
        clearFault ()
        writeDwords kiqRb dws
        set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
        set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0xA0u
        set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (0u <<< 0) ||| (0u <<< 8))
        set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRb >>> 8))
        set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRb >>> 40))
        set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 8u
        set (gcOff Navi22Regs.CP_HQD_VMID) 0u
        set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
        set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) (uint32 dws.Length)
        set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    runKiqPkt (qsPkt 0xFFFF_FFFCu 0xFFFF_FFFFu 0x1111_1111u 0x2222_2222u)
    let qsOvOk =
        dev.HqdFaulted(1, 0, 0) && faultStatus () = 0u &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL && hasLog "GFX10 QUERY_STATUS address overflow"
    runKiqPkt (qsPkt (uint32 (cpDst + 32UL)) (uint32 ((cpDst + 32UL) >>> 32)) 0x3333_4444u 0x5555_6666u)
    let qsValidOk = not (dev.HqdFaulted(1, 0, 0)) && rawMem.Read64(cpDst + 32UL) = 0x5555_6666_3333_4444UL

    let cp64OvOk = cdSrcOvOk && cdDstOvOk && cdValidOk && rm2OvOk && rm3OvOk && rmValidOk && qsOvOk && qsValidOk
    check "Navi22 W30 cold 3-arg, PSP11 deferred commits & 4-byte-aligned 64-bit packet overflow guards"
        (coldOk && pspDeferOk && cp64OvOk)
        $"cold={coldOk} psp={pspDeferOk}({setupRespFailOk}/{setupFenceOvOk}/{setupFenceFailOk}/{setupRetryOk}/{fw0RespFailOk}/{fw0FenceFailOk}/{fw0RetryOk}/{fw1FenceFailOk}/{fw1RetryOk}/{destroyRespFailOk}/{destroyFenceFailOk}/{destroyRetryOk}) cp64={cp64OvOk}({cdSrcOvOk}/{cdDstOvOk}/{cdValidOk}/{rm2OvOk}/{rm3OvOk}/{rmValidOk}/{qsOvOk}/{qsValidOk})"

let private testVegaW31Psp10Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let logMsgs = ResizeArray<string>()
    let mutable denyWriteStart = 0UL
    let mutable denyWriteEnd = 0UL
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if denyWriteStart <> denyWriteEnd && l > 0 && a < denyWriteEnd && a + uint64 l > denyWriteStart then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let clock = ManualClock()
    let lint = Lint(fun m -> logMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let psp = Psp10(ctx, gmc)
    gmc.Reset()
    psp.Reset()
    let gartPt, pRing, pCmd, pFw, pFence, pTmr = 0x10000UL, 0x20000UL, 0x21000UL, 0x22000UL, 0x23000UL, 0x24000UL
    let setGart i pte = rawHost.W64(gartPt + uint64 (i * 8), pte)
    setGart 0 (pRing ||| 1UL)
    setGart 1 (pCmd ||| 1UL)
    setGart 2 (pFw ||| 1UL)
    setGart 3 (pFence ||| 1UL)
    setGart 4 (pTmr ||| 1UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 4u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)
    regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)
    let submitPspAt slot id p0 p1 p2 fenceVa fv =
        Array.Clear(rawHost.Ram, int pCmd, 1024)
        rawHost.W32(pCmd + 8UL, id)
        rawHost.W64(pCmd + 28UL, p0)
        rawHost.W32(pCmd + 36UL, p1)
        rawHost.W32(pCmd + 40UL, p2)
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, 0x1000UL)
        rawHost.W32(fr + 12UL, uint32 fenceVa)
        rawHost.W32(fr + 16UL, uint32 (fenceVa >>> 32))
        rawHost.W32(fr + 20UL, fv)
        rawHost.W32(pFence, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, uint32 ((slot + 1) * 16))
        rawHost.R32(pCmd + 864UL), rawHost.R32(pFence)

    rawHost.W32(pFw, 0x55AA_3101u)
    let stTmr, fnTmr = submitPspAt 0 5u 0x4000UL 0x10000u 0u 0x3000UL 0x3100u

    // 1. LOAD_IP_FW sizeU = 0u is rejected cleanly (parity with Navi22).
    logMsgs.Clear()
    let stZero, fnZero = submitPspAt 1 6u 0x2000UL 0u (uint32 PspFw.SDMA0) 0x3000UL 0x3101u
    let zeroRejectOk =
        stTmr = 0u && fnTmr = 0x3100u &&
        stZero = 0xFFFF0005u && fnZero = 0x3101u &&
        not (psp.Loaded PspFw.SDMA0) &&
        psp.Commands = 2 && psp.Failures = 1 &&
        hasMsg "no room in TMR"

    // 2. Failing status (sizeU = 0u) + response write fault must NOT double-count failures.
    logMsgs.Clear()
    denyWriteStart <- pCmd + 864UL
    denyWriteEnd <- pCmd + 960UL
    submitPspAt 2 6u 0x2000UL 0u (uint32 PspFw.SDMA0) 0x3000UL 0x3102u |> ignore
    denyWriteStart <- 0UL; denyWriteEnd <- 0UL
    let respNoDoubleOk =
        psp.Commands = 2 && psp.Failures = 2 && hasMsg "PSP: response write fault"

    // 3. Failing status (sizeU = 0u) + fence overflow must NOT double-count failures.
    logMsgs.Clear()
    submitPspAt 2 6u 0x2000UL 0u (uint32 PspFw.SDMA0) 0xFFFF_FFFF_FFFF_FFFEUL 0x3103u |> ignore
    let fenceOvNoDoubleOk =
        psp.Commands = 2 && psp.Failures = 3 && hasMsg "PSP: fence address overflow"

    // 4. Failing status (sizeU = 0u) + fence write fault (unmapped VA 0x5000) must NOT double-count failures.
    logMsgs.Clear()
    submitPspAt 2 6u 0x2000UL 0u (uint32 PspFw.SDMA0) 0x5000UL 0x3104u |> ignore
    let fenceFaultNoDoubleOk =
        psp.Commands = 2 && psp.Failures = 4 && hasMsg "PSP: fence write fault"

    // 5. Valid follow-up LOAD_IP_FW on slot 2 succeeds without bumping failures.
    let stGood, fnGood = submitPspAt 2 6u 0x2000UL 0x1000u (uint32 PspFw.SDMA0) 0x3000UL 0x3105u
    let goodOk =
        stGood = 0u && fnGood = 0x3105u &&
        psp.Loaded PspFw.SDMA0 &&
        rawHost.R32(pTmr) = 0x55AA_3101u &&
        psp.Commands = 3 && psp.Failures = 4

    check $"{chipName} Vega W31 Psp10 LOAD_IP_FW size=0 reject & deferred failure counting"
        (zeroRejectOk && respNoDoubleOk && fenceOvNoDoubleOk && fenceFaultNoDoubleOk && goodOk)
        $"zero={zeroRejectOk} resp={respNoDoubleOk} fenceOv={fenceOvNoDoubleOk} fenceFault={fenceFaultNoDoubleOk} good={goodOk}(cmds={psp.Commands},fails={psp.Failures})"

let private testNavi22W31Guards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldSos0 = getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81)
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_69) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let coldOk =
        coldSos0 = 0u && not cold.PspSosAlive && not cold.PspKmRingActive &&
        cold.PspTmrBase = 0UL && cold.PspTmrSize = 0UL &&
        not (cold.SdmaUcodeLoaded 0) && not (cold.SdmaUcodeLoaded 1) &&
        cold.PspCommands = 0 && cold.PspFailures = 0 &&
        not cold.CpFaulted && cold.CpExecuted = 0L

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(rawMem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    let cpRb = 0x1D08_0000UL
    let cpDst = 0x1D09_0000UL
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (cpRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    rawMem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)
    rawMem.Write64(cpDst, 0x10UL)

    // 2. PACKET3_ATOMIC_MEM wide overflow report log, unaligned normal addr, and valid op.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x2Fu; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 5u; 0u; 0u; 0u; 0u |]
    let atomOvOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 ATOMIC_MEM address overflow 0xfffffffffffffffc"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x2Fu; uint32 (cpDst + 4UL); uint32 ((cpDst + 4UL) >>> 32); 5u; 0u; 0u; 0u; 0u |]
    let atomUnalignedOk =
        dev.CpFaulted && hasLog "GFX10 ATOMIC_MEM invalid op"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x2Fu; uint32 cpDst; uint32 (cpDst >>> 32); 7u; 0u; 0u; 0u; 0u |]
    let atomValidOk =
        not dev.CpFaulted && rawMem.Read64(cpDst) = 0x17UL

    // 3. PACKET3_WAIT_REG_MEM64 keeps 8-byte mask (no overflow log) and valid wait passes.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_WAIT_REG_MEM64 7; (1u <<< 4) ||| 3u; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0u; 0u; 0xFFFF_FFFFu; 0xFFFF_FFFFu; 4u |]
    let wait64MaskOk =
        dev.CpFaulted && not (hasLog "GFX10 WAIT_REG_MEM64 address overflow")
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_WAIT_REG_MEM64 7; (1u <<< 4) ||| 3u; uint32 cpDst; uint32 (cpDst >>> 32); 0x17u; 0u; 0xFFFF_FFFFu; 0xFFFF_FFFFu; 4u |]
    let wait64ValidOk = not dev.CpFaulted

    // 4. PACKET3_SET_PREDICATION kind=3 keeps 40-bit mask (no overflow log) and valid predication passes.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_SET_PREDICATION 2; (3u <<< 16) ||| 0x100u; 0xFFFF_FFFCu; 0xFFFF_FFFFu |]
    let predMaskOk =
        dev.CpFaulted && not (hasLog "GFX10 SET_PREDICATION address overflow")
    resetCp ()
    rawMem.Write64(cpDst + 8UL, 1UL)
    rawMem.Write32(cpDst + 32UL, 0x1111_2222u)
    runCpPkt [| pkt3 Navi22Regs.PACKET3_SET_PREDICATION 2; (3u <<< 16) ||| 0x100u; uint32 (cpDst + 8UL); uint32 ((cpDst + 8UL) >>> 32)
                pkt3 Navi22Regs.PACKET3_WRITE_DATA 3; 5u <<< 8; uint32 (cpDst + 32UL); uint32 ((cpDst + 32UL) >>> 32); 0x3333_4444u |]
    let predValidOk = not dev.CpFaulted && rawMem.Read32(cpDst + 32UL) = 0x3333_4444u

    // 5. PACKET3_COPY_DATA srcSel=9 validates dst overflow BEFORE incrementing ihTimestamp.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 (cpDst + 16UL); uint32 ((cpDst + 16UL) >>> 32) |]
    let ts1 = rawMem.Read64(cpDst + 16UL)
    let ts1Ok = not dev.CpFaulted && ts1 >= 1UL
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; 0xFFFF_FFFCu; 0xFFFF_FFFFu |]
    let tsOvOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 COPY_DATA dst address overflow 0xfffffffffffffffc"
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 (cpDst + 24UL); uint32 ((cpDst + 24UL) >>> 32) |]
    let ts2 = rawMem.Read64(cpDst + 24UL)
    let tsNoBumpOk = not dev.CpFaulted && ts2 = ts1 + 1UL

    check "Navi22 W31 cold 3-arg, 64-bit CP overflow logs & COPY_DATA ihTimestamp guard"
        (coldOk && atomOvOk && atomUnalignedOk && atomValidOk && wait64MaskOk && wait64ValidOk && predMaskOk && predValidOk && ts1Ok && tsOvOk && tsNoBumpOk)
        $"cold={coldOk} atom={atomOvOk}/{atomUnalignedOk}/{atomValidOk} wait64={wait64MaskOk}/{wait64ValidOk} pred={predMaskOk}/{predValidOk} ts={ts1Ok}/{tsOvOk}/{tsNoBumpOk}(ts1={ts1},ts2={ts2})"

let private testVegaW32Psp10Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let logMsgs = ResizeArray<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let clock = ManualClock()
    let lint = Lint(fun m -> logMsgs.Add m)
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    let psp = Psp10(ctx, gmc)
    let gartPt, pRing, pCmd, pFence = 0x10000UL, 0x20000UL, 0x21000UL, 0x23000UL
    let setGart i pte = rawHost.W64(gartPt + uint64 (i * 8), pte)
    let resetRing () =
        logMsgs.Clear()
        gmc.Reset(); psp.Reset()
        setGart 0 (pRing ||| 1UL)
        setGart 1 (pCmd ||| 1UL)
        setGart 3 (pFence ||| 1UL)
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 3u)
        regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
        regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)
        regs.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
        regs.Write(Mp.MP0_SMN_C2PMSG_67, 0u)
        regs.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    let writeFrame slot cmdMc fenceVa fv =
        let fr = pRing + uint64 (slot * 64)
        Array.Clear(rawHost.Ram, int fr, 64)
        rawHost.W64(fr, cmdMc)
        rawHost.W32(fr + 12UL, uint32 fenceVa)
        rawHost.W32(fr + 16UL, uint32 (fenceVa >>> 32))
        rawHost.W32(fr + 20UL, fv)
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    // 1. cmdMc address overflow advances rptr past slot 0 and stops; valid slot 1 runs next.
    resetRing ()
    writeFrame 0 0xFFFF_FFFF_FFFF_FC04UL 0x3000UL 0x3201u
    rawHost.W32(pFence, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let ovFaultOk =
        psp.Failures = 1 && psp.Commands = 0 && rawHost.R32(pFence) = 0u &&
        hasMsg "HWLINT psp_cmd_fault:" && hasMsg "address overflow"
    Array.Clear(rawHost.Ram, int pCmd, 1024)
    rawHost.W32(pCmd + 8UL, 7u) // DESTROY_TMR
    writeFrame 1 0x1000UL 0x3000UL 0x3202u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let ovSkipOk = psp.Commands = 1 && psp.Failures = 1 && rawHost.R32(pFence) = 0x3202u

    // 2. cmdMc read fault advances rptr past slot 0 and stops; valid slot 1 runs next.
    resetRing ()
    writeFrame 0 0x5000UL 0x3000UL 0x3203u
    rawHost.W32(pFence, 0u)
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let rdFaultOk =
        psp.Failures = 1 && psp.Commands = 0 && rawHost.R32(pFence) = 0u &&
        hasMsg "HWLINT psp_cmd_fault:" && hasMsg "read fault"
    Array.Clear(rawHost.Ram, int pCmd, 1024)
    rawHost.W32(pCmd + 8UL, 7u) // DESTROY_TMR
    writeFrame 1 0x1000UL 0x3000UL 0x3204u
    regs.Write(Mp.MP0_SMN_C2PMSG_67, 32u)
    let rdSkipOk = psp.Commands = 1 && psp.Failures = 1 && rawHost.R32(pFence) = 0x3204u

    check $"{chipName} Vega W32 Psp10 cmdMc overflow/read-fault rptr skip consistency"
        (ovFaultOk && ovSkipOk && rdFaultOk && rdSkipOk)
        $"ov={ovFaultOk}/{ovSkipOk} rd={rdFaultOk}/{rdSkipOk}(cmds={psp.Commands},fails={psp.Failures})"

let private testNavi22W32Guards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldSos0 = getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81)
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_69) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    setOn cold (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    setOn cold (gcOff Navi22Regs.CP_RB0_WPTR) 4u
    let coldOk =
        coldSos0 = 0u && not cold.PspSosAlive && not cold.PspKmRingActive &&
        cold.PspTmrBase = 0UL && cold.PspTmrSize = 0UL &&
        not (cold.SdmaUcodeLoaded 0) && not (cold.SdmaUcodeLoaded 1) &&
        cold.PspCommands = 0 && cold.PspFailures = 0 &&
        not cold.CpFaulted && cold.CpExecuted = 0L

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    dev.AttachMemory(rawMem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    let cpRb = 0x1D08_0000UL
    let cpDst = 0x1D09_0000UL
    let unmappedVa = 0x8_0000_0000UL // > 12 GiB VRAM, outside AGP/GART for vmid 0 (IH disabled -> no fault IV bump)
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (cpRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    // 2. PACKET3_COPY_DATA srcSel=9: invalid dstSel, overflow, 64-bit write fault, 32-bit write fault
    //    must never increment ihTimestamp; valid mem/reg dst must advance by exactly 1.
    rawMem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 cpDst; uint32 (cpDst >>> 32) |]
    let cdTs0 = rawMem.Read64(cpDst)
    let cdTs0Ok = not dev.CpFaulted && cdTs0 = 1UL

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (3u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 (cpDst + 8UL); uint32 ((cpDst + 8UL) >>> 32) |]
    let cdBadDstOk = dev.CpFaulted && faultStatus () = 0u && hasLog "GFX10 COPY_DATA DST_SEL 3"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; 0xFFFF_FFFCu; 0xFFFF_FFFFu |]
    let cdOvOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 COPY_DATA dst address overflow 0xfffffffffffffffc"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 unmappedVa; uint32 (unmappedVa >>> 32) |]
    let cdWr64FaultOk = dev.CpFaulted && faultStatus () <> 0u

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8); 0u; 0u; uint32 unmappedVa; uint32 (unmappedVa >>> 32) |]
    let cdWr32FaultOk = dev.CpFaulted && faultStatus () <> 0u

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 (cpDst + 8UL); uint32 ((cpDst + 8UL) >>> 32) |]
    let cdTs1 = rawMem.Read64(cpDst + 8UL)
    let cdNoBumpOk = not dev.CpFaulted && cdTs1 = cdTs0 + 1UL

    // Register destination (dstSel = 0) succeeds and increments ihTimestamp by 1.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (0u <<< 8) ||| (1u <<< 16); 0u; 0u; 0xC110u; 0u
                pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 0u ||| (2u <<< 8) ||| (1u <<< 16); 0xC110u; 0u; uint32 (cpDst + 16UL); uint32 ((cpDst + 16UL) >>> 32)
                pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 (cpDst + 24UL); uint32 ((cpDst + 24UL) >>> 32) |]
    let cdRegTs = rawMem.Read64(cpDst + 16UL)
    let cdTs2 = rawMem.Read64(cpDst + 24UL)
    let cdRegOk = not dev.CpFaulted && cdRegTs = cdTs1 + 1UL && cdTs2 = cdTs1 + 2UL

    // 3. PACKET3_RELEASE_MEM dataSel=3: overflow & unmapped write fault must not increment ihTimestamp
    //    (and write fault suppresses EOP interrupt).
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29); uint32 (cpDst + 32UL); uint32 ((cpDst + 32UL) >>> 32); 0u; 0u |]
    let rmTs0 = rawMem.Read64(cpDst + 32UL)
    let rmTs0Ok = not dev.CpFaulted && rmTs0 = cdTs2 + 1UL

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29) ||| (2u <<< 24); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0u; 0u |]
    let rmOvOk =
        dev.CpFaulted && faultStatus () = 0u && dev.CpEops = 0L &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 RELEASE_MEM dataSel=3 address overflow 0xfffffffffffffffc"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29) ||| (2u <<< 24); uint32 unmappedVa; uint32 (unmappedVa >>> 32); 0u; 0u |]
    let rmWrFaultOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29); uint32 (cpDst + 40UL); uint32 ((cpDst + 40UL) >>> 32); 0u; 0u |]
    let rmTs1 = rawMem.Read64(cpDst + 40UL)
    let rmNoBumpOk = not dev.CpFaulted && rmTs1 = rmTs0 + 1UL && dev.CpEops = 0L

    // 4. PACKET3_EVENT_WRITE_EOP dataSel=3: unmapped write fault must not increment ihTimestamp
    //    (and suppresses EOP interrupt).
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 (cpDst + 48UL); (3u <<< 29) ||| uint32 ((cpDst + 48UL) >>> 32); 0u; 0u |]
    let eopTs0 = rawMem.Read64(cpDst + 48UL)
    let eopTs0Ok = not dev.CpFaulted && eopTs0 = rmTs1 + 1UL && dev.CpEops = 0L

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 unmappedVa; (3u <<< 29) ||| (1u <<< 24) ||| uint32 (unmappedVa >>> 32); 0u; 0u |]
    let eopWrFaultOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 (cpDst + 56UL); (3u <<< 29) ||| uint32 ((cpDst + 56UL) >>> 32); 0u; 0u |]
    let eopTs1 = rawMem.Read64(cpDst + 56UL)
    let eopNoBumpOk = not dev.CpFaulted && eopTs1 = eopTs0 + 1UL && dev.CpEops = 0L

    let cdOk = cdTs0Ok && cdBadDstOk && cdOvOk && cdWr64FaultOk && cdWr32FaultOk && cdNoBumpOk && cdRegOk
    let rmOk = rmTs0Ok && rmOvOk && rmWrFaultOk && rmNoBumpOk
    let eopOk = eopTs0Ok && eopWrFaultOk && eopNoBumpOk
    check "Navi22 W32 cold 3-arg & deferred ihTimestamp on COPY_DATA/RELEASE_MEM/EVENT_WRITE_EOP"
        (coldOk && cdOk && rmOk && eopOk)
        $"cold={coldOk} cd={cdOk}({cdTs0Ok}/{cdBadDstOk}/{cdOvOk}/{cdWr64FaultOk}/{cdWr32FaultOk}/{cdNoBumpOk}/{cdRegOk}) rm={rmOk}({rmTs0Ok}/{rmOvOk}/{rmWrFaultOk}/{rmNoBumpOk}) eop={eopOk}({eopTs0Ok}/{eopWrFaultOk}/{eopNoBumpOk})"

let private testNavi22W33Guards () =
    let logs = Collections.Generic.List<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = ()
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let gc1Off off = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 off) * 4UL
    let sdmaOff inst off = uint64 (Chips.reg Chips.navi22 (if inst = 0 then HwIp.SDMA0 else HwIp.SDMA1) 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldSos0 = getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81)
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_69) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_71) 0x1000u
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    setOn cold (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    setOn cold (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    setOn cold (gcOff Navi22Regs.CP_RB0_WPTR) 4u
    setOn cold (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) 1u
    setOn cold (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR) 12u
    let coldOk =
        coldSos0 = 0u && not cold.PspSosAlive && not cold.PspKmRingActive &&
        cold.PspTmrBase = 0UL && cold.PspTmrSize = 0UL &&
        not (cold.SdmaUcodeLoaded 0) && not (cold.SdmaUcodeLoaded 1) &&
        cold.PspCommands = 0 && cold.PspFailures = 0 &&
        not cold.CpFaulted && cold.CpExecuted = 0L &&
        not (cold.SdmaFaulted 0) && cold.SdmaExecuted 0 = 0L

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    let mem = FaultInjectingNavi22Memory(rawMem)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    let unmappedVa = 0x8_0000_0000UL // > 12 GiB VRAM, outside AGP/GART for vmid 0
    rawMem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)

    // 2. SDMA_OP_TIMESTAMP (subop 1/2): overflow, VM fault, and backing write fault must not increment ihTimestamp.
    let sdmaRb = 0x1D0A_0000UL
    let sdmaDst = 0x1D0B_0000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_ADDR) 0u
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 0x1u
    let runSdma0With (failWrite: (uint64 * uint64) option) (dws: uint32[]) =
        logs.Clear()
        clearFault ()
        mem.FailWriteRange <- failWrite
        writeDwords sdmaRb dws
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sdmaRb >>> 8))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sdmaRb >>> 40))
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 1u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_RPTR_HI) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_CNTL) ((9u <<< 1) ||| 1u) // 2048 B ring
        set (sdmaOff 0 Navi22Regs.SDMA0_F32_CNTL) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
        set (sdmaOff 0 Navi22Regs.SDMA0_GFX_RB_WPTR) (uint32 (dws.Length * 4))
    let runSdma0 dws = runSdma0With None dws
    let runSdma0FailWrite failLo failHi dws = runSdma0With (Some (failLo, failHi)) dws

    runSdma0 [| 13u ||| (1u <<< 8); uint32 sdmaDst; uint32 (sdmaDst >>> 32) |]
    let sTs0 = rawMem.Read64(sdmaDst)
    let sTs0Ok = not (dev.SdmaFaulted 0) && sTs0 = 1UL

    runSdma0 [| 13u ||| (1u <<< 8); 0xFFFF_FFF8u; 0xFFFF_FFFFu |]
    let sTsHighOk =
        dev.SdmaFaulted 0 && faultStatus () <> 0u &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    runSdma0 [| 13u ||| (1u <<< 8); uint32 unmappedVa; uint32 (unmappedVa >>> 32) |]
    let sTsGetFaultOk = dev.SdmaFaulted 0 && faultStatus () <> 0u

    runSdma0FailWrite (sdmaDst + 8UL) (sdmaDst + 15UL) [| 13u ||| (2u <<< 8); uint32 (sdmaDst + 8UL); uint32 ((sdmaDst + 8UL) >>> 32) |]
    let sTsGlobalFaultOk = dev.SdmaFaulted 0 && rawMem.Read64(sdmaDst + 8UL) = 0UL
    mem.FailWriteRange <- None

    runSdma0 [| 13u ||| (2u <<< 8); uint32 (sdmaDst + 16UL); uint32 ((sdmaDst + 16UL) >>> 32) |]
    let sTs1 = rawMem.Read64(sdmaDst + 16UL)
    let sTsNoBumpOk = not (dev.SdmaFaulted 0) && sTs1 = sTs0 + 1UL
    let sdmaTsOk = sTs0Ok && sTsHighOk && sTsGetFaultOk && sTsGlobalFaultOk && sTsNoBumpOk

    // 3. processPspRing: frameAddr overflow/read fault and cmdMc overflow/read fault report & increment PspFailures.
    let pspRing = 0x1D0C_0000UL
    let pspCmd = 0x1D0C_2000UL
    let pspFence = 0x1D0C_3000UL
    let pspTmr = 0x1D0D_0000UL
    let initPspRing baseAddr len =
        set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
        set (mpOff Navi22Regs.MP0_C2PMSG_69) (uint32 baseAddr)
        set (mpOff Navi22Regs.MP0_C2PMSG_70) (uint32 (baseAddr >>> 32))
        set (mpOff Navi22Regs.MP0_C2PMSG_71) len
        set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    let stageFrame slot cmdAddr fenceAddr fenceVal =
        let fr = Array.zeroCreate<byte> 64
        Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(fr, 0, 8), cmdAddr)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 12, 4), uint32 fenceAddr)
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 16, 4), uint32 (fenceAddr >>> 32))
        Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(fr, 20, 4), fenceVal)
        rawMem.WriteBytes(pspRing + uint64 (slot * 64), fr, 0, fr.Length) |> ignore

    // 3a. frameAddr overflow
    logs.Clear()
    initPspRing 0xFFFF_FFFF_FFFF_FFD0UL 0x100u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspFrameOvOk =
        dev.PspCommands = 0 && dev.PspKmRingRptr = 0u && dev.PspFailures = 1 &&
        hasLog "PSP GPCOM ring address overflow"
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS

    // 3b. frameAddr read fault
    logs.Clear()
    initPspRing unmappedVa 0x100u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspFrameRdOk =
        dev.PspCommands = 0 && dev.PspKmRingRptr = 0u && dev.PspFailures = 2 &&
        hasLog "PSP GPCOM ring read fault"
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_DESTROY_RINGS

    // 3c. cmdMc overflow (> UInt64.MaxValue - 1023UL = 0xFFFF_FFFF_FFFF_FC00UL)
    logs.Clear()
    initPspRing pspRing 0x1000u
    stageFrame 0 0xFFFF_FFFF_FFFF_FC01UL pspFence 0x3301u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspCmdOvOk =
        dev.PspCommands = 0 && dev.PspKmRingRptr = 0u && dev.PspFailures = 3 &&
        hasLog "PSP command buffer address overflow addr=0xfffffffffffffc01"

    // 3d. cmdMc exact boundary (0xFFFF_FFFF_FFFF_FC00UL) is NOT an overflow -> read fault
    logs.Clear()
    stageFrame 0 0xFFFF_FFFF_FFFF_FC00UL pspFence 0x3302u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspCmdBoundaryOk =
        dev.PspCommands = 0 && dev.PspKmRingRptr = 0u && dev.PspFailures = 4 &&
        hasLog "PSP command buffer read fault addr=0xfffffffffffffc00"

    // 3e. cmdMc unmapped read fault
    logs.Clear()
    stageFrame 0 unmappedVa pspFence 0x3303u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspCmdRdOk =
        dev.PspCommands = 0 && dev.PspKmRingRptr = 0u && dev.PspFailures = 5 &&
        hasLog "PSP command buffer read fault"

    // 3f. Clean retry on slot 0 succeeds and leaves PspFailures at 5.
    logs.Clear()
    let cmdBytes = Array.zeroCreate<byte> 1024
    Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 0, 4), 1024u)
    Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 8, 4), Navi22Regs.GFX_CMD_ID_SETUP_TMR)
    Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Span(cmdBytes, 28, 8), pspTmr)
    Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(Span(cmdBytes, 36, 4), 0x4000u)
    rawMem.WriteBytes(pspCmd, cmdBytes, 0, cmdBytes.Length) |> ignore
    rawMem.Write32(pspFence, 0u)
    stageFrame 0 pspCmd pspFence 0x3304u
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspRetryOk =
        rawMem.Read32(pspCmd + 864UL) = Navi22Regs.PSP_GFX_STATUS_OK &&
        rawMem.Read32(pspFence) = 0x3304u &&
        dev.PspCommands = 1 && dev.PspKmRingRptr = 16u && dev.PspFailures = 5
    let pspOk = pspFrameOvOk && pspFrameRdOk && pspCmdOvOk && pspCmdBoundaryOk && pspCmdRdOk && pspRetryOk

    // 4. CP edge cases: RELEASE_MEM dataSel=1/2, EVENT_WRITE_EOP dataSel=1/2 & short, COND_WRITE len/func/poll/write/skip.
    let cpRb = 0x1D0E_0000UL
    let cpDst = 0x1D0F_0000UL
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        mem.FailWriteRange <- None
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cpRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (cpRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    // 4a. RELEASE_MEM dataSel=1 unmapped & high-aligned, dataSel=2 overflow & unmapped.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (1u <<< 29) ||| (2u <<< 24); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0xABCD_1234u; 0u |]
    let rm1HighOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L && rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29) ||| (2u <<< 24); 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0x1111_2222u; 0x3333_4444u |]
    let rm2OvOk =
        dev.CpFaulted && faultStatus () = 0u && dev.CpEops = 0L &&
        rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL &&
        hasLog "GFX10 RELEASE_MEM dataSel=2 address overflow 0xfffffffffffffffc"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29) ||| (2u <<< 24); uint32 unmappedVa; uint32 (unmappedVa >>> 32); 0x1111_2222u; 0x3333_4444u |]
    let rm2FaultOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L

    // 4b. EVENT_WRITE_EOP dataSel=1/2 unmapped, dataSel=2 48-bit boundary, short packet.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 unmappedVa; (1u <<< 29) ||| (1u <<< 24) ||| uint32 (unmappedVa >>> 32); 0x5566_7788u; 0u |]
    let eop1FaultOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; 0xFFFF_FFFCu; (2u <<< 29) ||| (1u <<< 24) ||| 0xFFFFu; 0x5566_7788u; 0x99AA_BBCCu |]
    let eop2BoundaryOk = dev.CpFaulted && faultStatus () <> 0u && dev.CpEops = 0L

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 3; 0x28u; uint32 cpDst; 0u; 0u |]
    let eopShortOk = dev.CpFaulted && faultStatus () = 0u && hasLog "GFX10 EVENT_WRITE_EOP too short len=5"

    // 4c. COND_WRITE bad len, bad func, high poll fault, high write fault (match), skipped high write (mismatch).
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 6; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    let cwLenOk = dev.CpFaulted && faultStatus () = 0u && hasLog "GFX10 COND_WRITE length 8, expected 9"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; 7u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    let cwFuncOk = dev.CpFaulted && faultStatus () = 0u && hasLog "GFX10 COND_WRITE unsupported function 7"

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; (1u <<< 4) ||| (1u <<< 8) ||| 3u; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0u; 0xFFFFFFFFu; uint32 cpDst; uint32 (cpDst >>> 32); 0x9999u |]
    let cwPollHighOk = dev.CpFaulted && faultStatus () <> 0u && rawMem.Read32(cpDst) = 0u && rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    rawMem.Write32(cpDst, 0x1234u)
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; (1u <<< 4) ||| (1u <<< 8) ||| 3u; uint32 cpDst; uint32 (cpDst >>> 32); 0x1234u; 0xFFFFFFFFu; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0x7777u |]
    let cwWrHighOk = dev.CpFaulted && faultStatus () <> 0u && rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COND_WRITE 7; (1u <<< 4) ||| (1u <<< 8) ||| 3u; uint32 cpDst; uint32 (cpDst >>> 32); 0x9999u; 0xFFFFFFFFu; 0xFFFF_FFFCu; 0xFFFF_FFFFu; 0x7777u |]
    let cwSkipOk = not dev.CpFaulted && faultStatus () = 0u && rawMem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    let cpOk = rm1HighOk && rm2OvOk && rm2FaultOk && eop1FaultOk && eop2BoundaryOk && eopShortOk && cwLenOk && cwFuncOk && cwPollHighOk && cwWrHighOk && cwSkipOk
    check "Navi22 W33 cold 3-arg, SDMA TIMESTAMP deferred, PSP ring failures & CP edge cases"
        (coldOk && sdmaTsOk && pspOk && cpOk)
        $"cold={coldOk} sdmaTs={sdmaTsOk}({sTs0Ok}/{sTsHighOk}/{sTsGetFaultOk}/{sTsGlobalFaultOk}/{sTsNoBumpOk}) psp={pspOk}({pspFrameOvOk}/{pspFrameRdOk}/{pspCmdOvOk}/{pspCmdBoundaryOk}/{pspCmdRdOk}/{pspRetryOk}) cp={cpOk}({rm1HighOk}/{rm2OvOk}/{rm2FaultOk}/{eop1FaultOk}/{eop2BoundaryOk}/{eopShortOk}/{cwLenOk}/{cwFuncOk}/{cwPollHighOk}/{cwWrHighOk}/{cwSkipOk})"

let private testNavi22W34Guards () =
    let logs = Collections.Generic.List<string>()
    let mutable irqs = 0
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = irqs <- irqs + 1
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold (including IH rings).
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldIhBase = 0x1D10_0000UL
    setOn cold (ossOff Navi22Regs.IH_RB_BASE) (uint32 (coldIhBase >>> 8))
    setOn cold (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (coldIhBase >>> 40))
    setOn cold (ossOff Navi22Regs.IH_RB_CNTL) ((1u <<< 17) ||| (6u <<< 1) ||| 1u)
    let coldPostOk = not (cold.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 1u, 2u, 3u, 4u))
    let coldOk =
        getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81) = 0u &&
        not cold.PspSosAlive && not cold.PspKmRingActive &&
        not cold.IhEnabled && coldPostOk &&
        cold.IhPosted = 0L && cold.IhDropped = 1L && cold.IhWptr = 0u &&
        irqs = 0 && coldMem.Read64(coldIhBase) = 0UL

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    let mem = FaultInjectingNavi22Memory(rawMem)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let faultAddrLo () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    // 2. Two-phase atomic cross-page 4-byte-aligned 64-bit writes on VMID 1 (flat GART, depth = 0).
    let physRb = 0x1D10_0000UL
    let ptRoot = 0x1D11_0000UL
    let physPage1 = 0x1D12_0000UL
    let physPage2 = 0x1D13_0000UL
    let physDst = 0x1D14_0000UL
    let sentinel = 0xDEAD_BEEFu
    let vaRb = 0x0000UL
    let vaPage1 = 0x1000UL
    let vaPage2 = 0x2000UL
    let vaDst = 0x3000UL
    let crossVa = 0x1FFCUL
    let expectedFaultStatus = (1u <<< 20) ||| (1u <<< 18) ||| (1u <<< 8)

    rawMem.Write64(ptRoot + 0UL, physRb ||| 1UL)
    rawMem.Write64(ptRoot + 8UL, physPage1 ||| 1UL)
    rawMem.Write64(ptRoot + 16UL, 0UL) // page 2 unmapped
    rawMem.Write64(ptRoot + 24UL, physDst ||| 1UL)
    let cd1 = 1 * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
    let ad1 = 1 * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad1)) 3u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad1)) (uint32 ptRoot)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad1)) (uint32 (ptRoot >>> 32))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd1)) 1u // enabled, depth 0

    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        mem.FailWriteRange <- None
        rawMem.Write32(physPage1 + 0xFFCUL, sentinel)
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB_VMID) 1u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (vaRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (vaRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (physRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)
    let checkRollback () =
        dev.CpFaulted &&
        dev.CpEops = 0L &&
        rawMem.Read32(physPage1 + 0xFFCUL) = sentinel &&
        faultStatus () = expectedFaultStatus &&
        faultAddrLo () = uint32 (vaPage2 >>> 12)

    // Baseline timestamp via RELEASE_MEM dataSel=3 on vaDst.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29); uint32 vaDst; uint32 (vaDst >>> 32); 0u; 0u |]
    let tsBase = rawMem.Read64(physDst)
    let tsBaseOk = not dev.CpFaulted && tsBase = 1UL

    // 2a. RELEASE_MEM dataSel=2 & dataSel=3 cross-page rollback.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (2u <<< 29) ||| (2u <<< 24); uint32 crossVa; uint32 (crossVa >>> 32); 0x1122_3344u; 0x5566_7788u |]
    let rm2RbOk = checkRollback ()

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29) ||| (2u <<< 24); uint32 crossVa; uint32 (crossVa >>> 32); 0u; 0u |]
    let rm3RbOk = checkRollback ()

    // 2b. EVENT_WRITE_EOP dataSel=2 & dataSel=3 cross-page rollback.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 crossVa; (2u <<< 29) ||| (1u <<< 24) ||| uint32 (crossVa >>> 32); 0xAAAA_BBBBu; 0xCCCC_DDDDu |]
    let eop2RbOk = checkRollback ()

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_EVENT_WRITE_EOP 4; 0x28u; uint32 crossVa; (3u <<< 29) ||| (1u <<< 24) ||| uint32 (crossVa >>> 32); 0u; 0u |]
    let eop3RbOk = checkRollback ()

    // 2c. COPY_DATA dstSel=2 is64=true srcSel=5 & srcSel=9 cross-page rollback.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x1357_9BDFu; 0x2468_ACE0u; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let cd5RbOk = checkRollback ()

    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 9u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let cd9RbOk = checkRollback ()

    // Verify none of the 3 failed timestamp writes incremented ihTimestamp.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_RELEASE_MEM 5; 0u; (3u <<< 29); uint32 (vaDst + 8UL); uint32 ((vaDst + 8UL) >>> 32); 0u; 0u |]
    let tsAfterRb = rawMem.Read64(physDst + 8UL)
    let tsAfterRbOk = not dev.CpFaulted && tsAfterRb = tsBase + 1UL

    // Positive control: once page 2 is mapped, cross-page 64-bit write succeeds across both pages.
    rawMem.Write64(ptRoot + 16UL, physPage2 ||| 1UL)
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0xCAFE_0123u; 0x4567_BABEu; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let crossOk =
        not dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physPage1 + 0xFFCUL) = 0xCAFE_0123u &&
        rawMem.Read32(physPage2 + 0UL) = 0x4567_BABEu

    // 3. IH ring writePhysBytes failure preserves ihTimestamp, wptr, posted, and emits clean report.
    let ihRing0Base = 0x1D15_0000UL
    let ihRing1SysBase = dev.VramSize + 0x1000UL
    let ihCntl = (1u <<< 17) ||| (6u <<< 1) ||| 1u // 256 B ring, enabled
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing0Base >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing0Base >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl
    set (ossOff Navi22Regs.IH_RB_BASE_RING1) (uint32 (ihRing1SysBase >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI_RING1) (uint32 (ihRing1SysBase >>> 40))
    set (ossOff Navi22Regs.IH_RB_CNTL_RING1) ihCntl
    let readIvTs (slot: int) =
        let lo = uint64 (rawMem.Read32(ihRing0Base + uint64 (slot * 32) + 4UL))
        let hi = uint64 (rawMem.Read32(ihRing0Base + uint64 (slot * 32) + 8UL) &&& 0xFFFFu)
        lo ||| (hi <<< 32)

    irqs <- 0
    logs.Clear()
    let iv0Ok = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x10u, 0u, 0u, 0u)
    let ivTs0 = readIvTs 0
    let ih0Ok = iv0Ok && ivTs0 = tsAfterRb + 1UL && dev.IhPosted = 1L && dev.IhDropped = 0L && dev.IhWptr = 32u && irqs = 1

    // 3a. Fail VRAM writePhysBytes on ring 0 slot 1.
    mem.FailWriteRange <- Some (ihRing0Base + 32UL, ihRing0Base + 63UL)
    let ivFailVram = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x20u, 0u, 0u, 0u)
    mem.FailWriteRange <- None
    let ihFailVramOk =
        not ivFailVram && dev.IhPosted = 1L && dev.IhDropped = 1L && dev.IhWptr = 32u && irqs = 1 &&
        rawMem.Read64(ihRing0Base + 32UL) = 0UL &&
        hasLog ($"IH ring 0 write fault addr=0x{ihRing0Base + 32UL:x}")

    // 3b. Fail system DMA writePhysBytes on ring 1 (host.DmaWrite returns false).
    let ivFailSys = dev.PostIvToRing(1, Navi22Regs.IH_CLIENTID_UTCL2, 0, 1, 1, 0x30u, 0u, 0u, 0u)
    let ihFailSysOk =
        not ivFailSys && dev.IhRingPosted 1 = 0L && dev.IhRingDropped 1 = 1L && dev.IhRingWptr 1 = 0u && irqs = 1 &&
        hasLog ($"IH ring 1 write fault addr=0x{ihRing1SysBase:x}")

    // 3c. Next successful ring 0 IV must advance ihTimestamp by exactly 1 from ivTs0.
    let iv1Ok = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x40u, 0u, 0u, 0u)
    let ivTs1 = readIvTs 1
    let ih1Ok = iv1Ok && ivTs1 = ivTs0 + 1UL && dev.IhPosted = 2L && dev.IhDropped = 1L && dev.IhWptr = 64u && irqs = 2

    let rollbackOk = tsBaseOk && rm2RbOk && rm3RbOk && eop2RbOk && eop3RbOk && cd5RbOk && cd9RbOk && tsAfterRbOk && crossOk
    let ihOk = ih0Ok && ihFailVramOk && ihFailSysOk && ih1Ok
    check "Navi22 W34 cold 3-arg, cross-page 64-bit atomic rollback & IH write-fault timestamp preservation"
        (coldOk && rollbackOk && ihOk)
        $"cold={coldOk} rollback={rollbackOk}({tsBaseOk}/{rm2RbOk}/{rm3RbOk}/{eop2RbOk}/{eop3RbOk}/{cd5RbOk}/{cd9RbOk}/{tsAfterRbOk}/{crossOk}) ih={ihOk}({ih0Ok}/{ihFailVramOk}/{ihFailSysOk}/{ih1Ok})"

let private testVegaW35WriteBytesAtomicity (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let host = rawHost :> IAmdHost
    let clock = ManualClock()
    let lint = Lint(fun _ -> ())
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    gmc.Reset()

    let gartPt = 0x10_0000UL
    let vm1Pt = 0x10_1000UL
    let pPage0 = 0x11_0000UL
    let pPage1 = 0x11_1000UL
    let pPage2 = 0x11_2000UL

    // VMID 0 (GART) on MMHUB: page 0 mapped, page 1 unmapped, page 2 unmapped.
    rawHost.W64(gartPt + 0UL, pPage0 ||| 1UL)
    rawHost.W64(gartPt + 8UL, 0UL)
    rawHost.W64(gartPt + 16UL, 0UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 2u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)

    // VMID 1 (flat depth 0) on GFXHUB: page 0 mapped, page 1 mapped, page 2 unmapped.
    rawHost.W64(vm1Pt + 0UL, pPage0 ||| 1UL)
    rawHost.W64(vm1Pt + 8UL, pPage1 ||| 1UL)
    rawHost.W64(vm1Pt + 16UL, 0UL)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + 2, uint32 vm1Pt)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + 2, uint32 (vm1Pt >>> 32))
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + 2, 2u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_CNTL + 1, 1u)

    let mmView = VmView(gmc.Mm, mem, 0)
    let gfxView = VmView(gmc.Gfx, mem, 1)
    let clearMm () = regs.Write(Mmhub.VM_L2_PROTECTION_FAULT_CNTL, 1u)
    let clearGfx () = regs.Write(Gc.VM_L2_PROTECTION_FAULT_CNTL, 1u)
    let sentinel = 0xDEAD_BEEFu

    // 1. MMHUB VMID 0 two-page write straddling mapped page 0 / unmapped page 1.
    clearMm ()
    rawHost.W32(pPage0 + 0xFFCUL, sentinel)
    rawHost.W32(pPage1, 0xCAFE_BABEu)
    let payload8 = [| 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy |]
    let mm2FailOk =
        not (mmView.WriteBytes(0xFFCUL, payload8, 0, 8)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel &&
        rawHost.R32(pPage1) = 0xCAFE_BABEu &&
        not (isNull mmView.LastFault) &&
        regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_STATUS) = ((1u <<< 18) ||| (1u <<< 8)) &&
        regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32) = 1u &&
        regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u

    // Positive control: map page 1, write succeeds across both pages.
    rawHost.W64(gartPt + 8UL, pPage1 ||| 1UL)
    clearMm ()
    let mm2PassOk =
        mmView.WriteBytes(0xFFCUL, payload8, 0, 8) &&
        regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        rawHost.R32(pPage0 + 0xFFCUL) = 0x4433_2211u &&
        rawHost.R32(pPage1) = 0x8877_6655u

    // 2. GFXHUB VMID 1 three-page write: pages 0 & 1 mapped, page 2 unmapped.
    clearGfx ()
    rawHost.W32(pPage0 + 0xFFCUL, sentinel)
    rawHost.W32(pPage1 + 0x0UL, 0xAAAA_BBBBu)
    rawHost.W32(pPage1 + 0xFFCUL, 0xCCCC_DDDDu)
    rawHost.W32(pPage2 + 0x0UL, 0x5555_6666u)
    let payload3 = Array.init 4104 (fun i -> byte ((i * 7 + 3) &&& 0xFF))
    let gfx3FailOk =
        not (gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel &&
        rawHost.R32(pPage1 + 0x0UL) = 0xAAAA_BBBBu &&
        rawHost.R32(pPage1 + 0xFFCUL) = 0xCCCC_DDDDu &&
        rawHost.R32(pPage2 + 0x0UL) = 0x5555_6666u &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) = ((1u <<< 20) ||| (1u <<< 18) ||| (1u <<< 8)) &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_ADDR_LO32) = 2u &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_ADDR_HI32) = 0u

    // Positive control: map page 2, 3-page write lands across all three pages.
    rawHost.W64(vm1Pt + 16UL, pPage2 ||| 1UL)
    clearGfx ()
    let gfx3PassOk =
        gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length) &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        rawHost.R32(pPage0 + 0xFFCUL) = BitConverter.ToUInt32(payload3, 0) &&
        rawHost.R32(pPage1 + 0x0UL) = BitConverter.ToUInt32(payload3, 4) &&
        rawHost.R32(pPage2 + 0x0UL) = BitConverter.ToUInt32(payload3, 4100)

    check $"{chipName} Vega W35 VmView.WriteBytes two-phase cross-page atomicity"
        (mm2FailOk && mm2PassOk && gfx3FailOk && gfx3PassOk)
        $"mm2Fail={mm2FailOk} mm2Pass={mm2PassOk} gfx3Fail={gfx3FailOk} gfx3Pass={gfx3PassOk}"

type private SizedFaultNavi22Memory(inner: INavi22Memory) =
    member val ReportedSize = inner.Size with get, set
    member val FailWriteRange : (uint64 * uint64) option = None with get, set
    member val WriteCalls = 0 with get, set
    interface INavi22Memory with
        member this.Size = this.ReportedSize
        member _.ReadBytes(addr, dst, dstOff, len) = inner.ReadBytes(addr, dst, dstOff, len)
        member this.WriteBytes(addr, src, srcOff, len) =
            this.WriteCalls <- this.WriteCalls + 1
            match this.FailWriteRange with
            | Some (lo, hi) when len > 0 && addr <= hi && addr + uint64 (len - 1) >= lo -> false
            | _ -> inner.WriteBytes(addr, src, srcOff, len)

let private testNavi22W35Guards () =
    let logs = Collections.Generic.List<string>()
    let mutable irqs = 0
    let host =
        { new IAmdHost with
            member _.DmaRead(_, _, _, _) = false
            member _.DmaWrite(_, _, _, _) = false
            member _.RaiseVector _ = irqs <- irqs + 1
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldIhBase = 0x1D10_0000UL
    setOn cold (ossOff Navi22Regs.IH_RB_BASE) (uint32 (coldIhBase >>> 8))
    setOn cold (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (coldIhBase >>> 40))
    setOn cold (ossOff Navi22Regs.IH_RB_CNTL) ((1u <<< 17) ||| (6u <<< 1) ||| 1u)
    let coldPostOk = not (cold.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 1u, 2u, 3u, 4u))
    let coldOk =
        getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81) = 0u &&
        not cold.PspSosAlive && not cold.PspKmRingActive &&
        not cold.IhEnabled && coldPostOk &&
        cold.IhPosted = 0L && cold.IhDropped = 1L && cold.IhWptr = 0u &&
        irqs = 0 && coldMem.Read64(coldIhBase) = 0UL

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    let rawMem = SparseNavi22Memory(dev.VramSize)
    let mem = FaultInjectingNavi22Memory(rawMem)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let hasLog (substr: string) = logs |> Seq.exists (fun m -> m.Contains substr)
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore

    // 2. writeMcBytesV phase-1 VRAM bounds pre-check & phase-2 phys-write rollback.
    let physRb = 0x1D10_0000UL
    let ptRoot = 0x1D11_0000UL
    let physPage1 = 0x1D12_0000UL
    let physPage2 = 0x1D13_0000UL
    let physPage3 = 0x1D14_0000UL
    let sysPage = dev.VramSize + 0x4000UL
    let sentinel1 = 0xDEAD_BEEFu
    let sentinel2 = 0x1234_ABCDu
    let vaRb = 0x0000UL
    let crossVa = 0x1FFCUL
    let cd1 = 1 * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
    let ad1 = 1 * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad1)) 3u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad1)) (uint32 ptRoot)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad1)) (uint32 (ptRoot >>> 32))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd1)) 1u
    rawMem.Write64(ptRoot + 0UL, physRb ||| 1UL)
    rawMem.Write64(ptRoot + 8UL, physPage1 ||| 1UL)
    rawMem.Write64(ptRoot + 16UL, physPage2 ||| 1UL)
    rawMem.Write64(ptRoot + 24UL, physPage3 ||| 1UL)

    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let mutable cpWp = 0UL
    let resetCp () =
        logs.Clear()
        clearFault ()
        mem.FailWriteRange <- None
        rawMem.Write32(physPage1 + 0xFFCUL, sentinel1)
        rawMem.Write32(physPage2 + 0x0UL, sentinel2)
        cpWp <- 0UL
        set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB_VMID) 1u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (vaRb >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (vaRb >>> 40))
        set (gcOff Navi22Regs.CP_RB0_CNTL) 8u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    let runCpPkt (dws: uint32[]) =
        writeDwords (physRb + cpWp * 4UL) dws
        cpWp <- cpWp + uint64 dws.Length
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) (uint32 (cpWp >>> 32))
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 cpWp)

    // 2a. Phase-1 VRAM bounds pre-check rejects page 2 beyond m.Size before any write to page 1.
    let smallMem = SizedFaultNavi22Memory(rawMem)
    dev.AttachMemory(smallMem)
    smallMem.ReportedSize <- physPage2
    resetCp ()
    smallMem.WriteCalls <- 0
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x1111_2222u; 0x3333_4444u; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let phase1BoundsOk =
        dev.CpFaulted && faultStatus () = 0u &&
        smallMem.WriteCalls = 0 &&
        rawMem.Read32(physPage1 + 0xFFCUL) = sentinel1 &&
        rawMem.Read32(physPage2 + 0x0UL) = sentinel2
    dev.AttachMemory(mem)

    // 2b. Phase-2 rollback when VRAM writePhysBytes fails on page 2.
    resetCp ()
    mem.FailWriteRange <- Some (physPage2, physPage2 + 3UL)
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x5555_6666u; 0x7777_8888u; uint32 crossVa; uint32 (crossVa >>> 32) |]
    mem.FailWriteRange <- None
    let rbVramOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physPage1 + 0xFFCUL) = sentinel1 &&
        rawMem.Read32(physPage2 + 0x0UL) = sentinel2

    // 2c. Phase-2 rollback when system DMA writePhysBytes fails on page 2.
    rawMem.Write64(ptRoot + 16UL, sysPage ||| 1UL)
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x9999_AAAAu; 0xBBBB_CCCCu; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let rbSysOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physPage1 + 0xFFCUL) = sentinel1
    rawMem.Write64(ptRoot + 16UL, physPage2 ||| 1UL)

    // 2d. Positive control: both pages writable succeeds across page boundary.
    resetCp ()
    runCpPkt [| pkt3 Navi22Regs.PACKET3_COPY_DATA 4; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0xCAFE_0123u; 0x4567_BABEu; uint32 crossVa; uint32 (crossVa >>> 32) |]
    let writeCrossOk =
        not dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physPage1 + 0xFFCUL) = 0xCAFE_0123u &&
        rawMem.Read32(physPage2 + 0x0UL) = 0x4567_BABEu

    // 3. IH ring 0 wptr writeback failure reporting (distinct from ring entry write failure).
    let ihRing0Base = 0x1D15_0000UL
    let ihWbAddr = 0x1D15_1000UL
    let ihSysWbAddr = dev.VramSize + 0x2000UL
    let ihCntl = (1u <<< 17) ||| (1u <<< 16) ||| (1u <<< 8) ||| (6u <<< 1) ||| 1u // 256 B ring, overflow en, wb en, enabled
    set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing0Base >>> 8))
    set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing0Base >>> 40))
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 ihWbAddr)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (ihWbAddr >>> 32))
    set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl

    // 3a. Baseline IV post writes entry and writeback.
    irqs <- 0
    logs.Clear()
    let wbBaseOk =
        dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x10u, 0u, 0u, 0u) &&
        dev.IhPosted = 1L && dev.IhDropped = 0L && dev.IhWptr = 32u && irqs = 1 &&
        rawMem.Read32(ihWbAddr) = 32u &&
        not (hasLog "wptr writeback fault")

    // 3b. Writeback VRAM failure: IV still posts, distinct wptr writeback fault logged.
    logs.Clear()
    mem.FailWriteRange <- Some (ihWbAddr, ihWbAddr + 3UL)
    let wbFailPosted = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x20u, 0u, 0u, 0u)
    mem.FailWriteRange <- None
    let wbFailVramOk =
        wbFailPosted &&
        dev.IhPosted = 2L && dev.IhDropped = 0L && dev.IhWptr = 64u && irqs = 2 &&
        rawMem.Read32(ihRing0Base + 32UL + 16UL) = 0x20u &&
        rawMem.Read32(ihWbAddr) = 32u &&
        hasLog ($"IH ring 0 wptr writeback fault addr=0x{ihWbAddr:x}") &&
        not (hasLog "IH ring 0 write fault")

    // 3c. Ring entry write failure logs distinct "IH ring 0 write fault" message.
    logs.Clear()
    mem.FailWriteRange <- Some (ihRing0Base + 64UL, ihRing0Base + 95UL)
    let entryFailPosted = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x30u, 0u, 0u, 0u)
    mem.FailWriteRange <- None
    let entryFailOk =
        not entryFailPosted &&
        dev.IhPosted = 2L && dev.IhDropped = 1L && dev.IhWptr = 64u && irqs = 2 &&
        hasLog ($"IH ring 0 write fault addr=0x{ihRing0Base + 64UL:x}") &&
        not (hasLog "wptr writeback fault")

    // 3d. Writeback system DMA failure reports distinct fault on system address.
    logs.Clear()
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 ihSysWbAddr)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (ihSysWbAddr >>> 32))
    let wbSysPosted = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0x40u, 0u, 0u, 0u)
    let wbSysOk =
        wbSysPosted &&
        dev.IhPosted = 3L && dev.IhDropped = 1L && dev.IhWptr = 96u && irqs = 3 &&
        hasLog ($"IH ring 0 wptr writeback fault addr=0x{ihSysWbAddr:x}")

    // 3e. Ring-full overflow path writeback failure reports distinct fault.
    let ihWbOverflowAddr = 0x1D15_2000UL
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_LO) (uint32 ihWbOverflowAddr)
    set (ossOff Navi22Regs.IH_RB_WPTR_ADDR_HI) (uint32 (ihWbOverflowAddr >>> 32))
    // 256 B ring holds 7 entries before (wptr+32)%256 = rptr (0); posted 3 so 4 more fill it.
    for k in 1 .. 4 do
        dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, uint32 k, 0u, 0u, 0u) |> ignore
    logs.Clear()
    mem.FailWriteRange <- Some (ihWbOverflowAddr, ihWbOverflowAddr + 3UL)
    let ovPosted = dev.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 0xFFu, 0u, 0u, 0u)
    mem.FailWriteRange <- None
    let wbOverflowOk =
        ovPosted && dev.IhOverflow &&
        dev.IhPosted = 7L && dev.IhDropped = 2L &&
        hasLog ($"IH ring 0 wptr writeback fault addr=0x{ihWbOverflowAddr:x}") &&
        not (hasLog "IH ring 0 write fault")

    let writeOk = phase1BoundsOk && rbVramOk && rbSysOk && writeCrossOk
    let wbOk = wbBaseOk && wbFailVramOk && entryFailOk && wbSysOk && wbOverflowOk
    check "Navi22 W35 cold 3-arg, writeMcBytesV bounds/rollback & IH wptr writeback fault reporting"
        (coldOk && writeOk && wbOk)
        $"cold={coldOk} write={writeOk}({phase1BoundsOk}/{rbVramOk}/{rbSysOk}/{writeCrossOk}) wb={wbOk}({wbBaseOk}/{wbFailVramOk}/{entryFailOk}/{wbSysOk}/{wbOverflowOk})"

type private FaultLoggingHost(inner: TestHost) =
    let innerHost = inner :> IAmdHost
    member val FailWriteRange : (uint64 * uint64) option = None with get, set
    member val FailReadRange : (uint64 * uint64) option = None with get, set
    member val WriteLog = Collections.Generic.List<uint64 * int>()
    member val ReadLog = Collections.Generic.List<uint64 * int>()
    interface IAmdHost with
        member this.DmaRead(addr, buf, off, len) =
            this.ReadLog.Add((addr, len))
            match this.FailReadRange with
            | Some (lo, hi) when len > 0 && addr <= hi && addr + uint64 (len - 1) >= lo -> false
            | _ -> innerHost.DmaRead(addr, buf, off, len)
        member this.DmaWrite(addr, buf, off, len) =
            this.WriteLog.Add((addr, len))
            match this.FailWriteRange with
            | Some (lo, hi) when len > 0 && addr <= hi && addr + uint64 (len - 1) >= lo -> false
            | _ -> innerHost.DmaWrite(addr, buf, off, len)
        member _.RaiseVector v = innerHost.RaiseVector v
        member _.IrqMode() = innerHost.IrqMode()
        member _.SetIntx v = innerHost.SetIntx v
        member _.Log(lvl, msg) = innerHost.Log(lvl, msg)

let private testVegaW36WriteBytesRollback (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(4 * 1048576)
    let fhost = FaultLoggingHost(rawHost)
    let host = fhost :> IAmdHost
    let clock = ManualClock()
    let lint = Lint(fun _ -> ())
    let regs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx =
        { Chip = opts.Chip; Opts = opts; Regs = regs; Host = host; Clock = clock
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint }
    let mem = PhysMem(host)
    let gmc = Gmc9(ctx, mem)
    gmc.Reset()

    let gartPt = 0x10_0000UL
    let vm1Pt = 0x10_1000UL
    let pPage0 = 0x11_0000UL
    let pPage1 = 0x11_1000UL
    let pPage2 = 0x11_2000UL

    // VMID 0 (GART) on MMHUB: pages 0 & 1 mapped.
    rawHost.W64(gartPt + 0UL, pPage0 ||| 1UL)
    rawHost.W64(gartPt + 8UL, pPage1 ||| 1UL)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 1u)
    regs.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
    regs.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)

    // VMID 1 (flat depth 0) on GFXHUB: pages 0, 1 & 2 mapped.
    rawHost.W64(vm1Pt + 0UL, pPage0 ||| 1UL)
    rawHost.W64(vm1Pt + 8UL, pPage1 ||| 1UL)
    rawHost.W64(vm1Pt + 16UL, pPage2 ||| 1UL)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + 2, uint32 vm1Pt)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + 2, uint32 (vm1Pt >>> 32))
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + 2, 2u)
    regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + 2, 0u)
    regs.Write(Gc.VM_CONTEXT0_CNTL + 1, 1u)

    let mmView = VmView(gmc.Mm, mem, 0)
    let gfxView = VmView(gmc.Gfx, mem, 1)
    let clearMm () = regs.Write(Mmhub.VM_L2_PROTECTION_FAULT_CNTL, 1u)
    let clearGfx () = regs.Write(Gc.VM_L2_PROTECTION_FAULT_CNTL, 1u)
    let sentinel0 = 0xDEAD_BEEFu
    let sentinel2 = 0x5555_6666u
    let origPage1 = Array.init 4096 (fun i -> byte ((i * 13 + 0x5A) &&& 0xFF))
    let payload8 = [| 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy |]
    let payload3 = Array.init 4104 (fun i -> byte ((i * 7 + 3) &&& 0xFF))
    let resetPages () =
        fhost.FailWriteRange <- None
        fhost.FailReadRange <- None
        rawHost.W32(pPage0 + 0xFFCUL, sentinel0)
        (rawHost :> IAmdHost).DmaWrite(pPage1, origPage1, 0, origPage1.Length) |> ignore
        rawHost.W32(pPage2 + 0x0UL, sentinel2)
        fhost.WriteLog.Clear()
        fhost.ReadLog.Clear()
    let readPage (addr: uint64) =
        let b = Array.zeroCreate<byte> 4096
        (rawHost :> IAmdHost).DmaRead(addr, b, 0, b.Length) |> ignore
        b

    // 1. MMHUB VMID 0: 2-page write fails on page 1 -> page 0 rolled back.
    resetPages ()
    clearMm ()
    fhost.FailWriteRange <- Some (pPage1, pPage1 + 3UL)
    let mmRbOk =
        not (mmView.WriteBytes(0xFFCUL, payload8, 0, 8)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel0 &&
        readPage pPage1 = origPage1 &&
        regs.Read(Mmhub.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        (fhost.WriteLog |> Seq.toList) = [ (pPage0 + 0xFFCUL, 4); (pPage1, 4); (pPage0 + 0xFFCUL, 4) ]

    // 2. GFXHUB VMID 1: 3-page write fails on page 2 -> pages 1 & 0 restored in reverse order.
    resetPages ()
    clearGfx ()
    fhost.FailWriteRange <- Some (pPage2, pPage2 + 3UL)
    let gfx3RbOk =
        not (gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel0 &&
        readPage pPage1 = origPage1 &&
        rawHost.R32(pPage2 + 0x0UL) = sentinel2 &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        (fhost.WriteLog |> Seq.toList) =
            [ (pPage0 + 0xFFCUL, 4); (pPage1, 4096); (pPage2, 4); (pPage1, 4096); (pPage0 + 0xFFCUL, 4) ]

    // 3. GFXHUB VMID 1: 3-page write with unreadable/write-only page 1 skips restoring page 1, still restores page 0.
    resetPages ()
    clearGfx ()
    fhost.FailReadRange <- Some (pPage1, pPage1 + 0xFFFUL)
    fhost.FailWriteRange <- Some (pPage2, pPage2 + 3UL)
    let expectedP1After = payload3.[4 .. 4099]
    let skipReadOk =
        not (gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel0 &&
        readPage pPage1 = expectedP1After &&
        rawHost.R32(pPage2 + 0x0UL) = sentinel2 &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        (fhost.ReadLog |> Seq.exists (fun (a, n) -> a = pPage1 && n = 4096)) &&
        (fhost.WriteLog |> Seq.toList) =
            [ (pPage0 + 0xFFCUL, 4); (pPage1, 4096); (pPage2, 4); (pPage0 + 0xFFCUL, 4) ]

    // 4. GFXHUB VMID 1: first-segment failure performs no later writes and no rollbacks.
    resetPages ()
    clearGfx ()
    fhost.FailWriteRange <- Some (pPage0 + 0xFFCUL, pPage0 + 0xFFFUL)
    let firstFailOk =
        not (gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length)) &&
        rawHost.R32(pPage0 + 0xFFCUL) = sentinel0 &&
        readPage pPage1 = origPage1 &&
        rawHost.R32(pPage2 + 0x0UL) = sentinel2 &&
        (fhost.WriteLog |> Seq.toList) = [ (pPage0 + 0xFFCUL, 4) ]

    // 5. Positive control: no faults -> 3-page write lands completely.
    resetPages ()
    clearGfx ()
    let passOk =
        gfxView.WriteBytes(0xFFCUL, payload3, 0, payload3.Length) &&
        regs.Read(Gc.VM_L2_PROTECTION_FAULT_STATUS) = 0u &&
        rawHost.R32(pPage0 + 0xFFCUL) = BitConverter.ToUInt32(payload3, 0) &&
        readPage pPage1 = expectedP1After &&
        rawHost.R32(pPage2 + 0x0UL) = BitConverter.ToUInt32(payload3, 4100)

    check $"{chipName} Vega W36 VmView.WriteBytes phase-2 rollback"
        (mmRbOk && gfx3RbOk && skipReadOk && firstFailOk && passOk)
        $"mmRb={mmRbOk} gfx3Rb={gfx3RbOk} skipRead={skipReadOk} firstFail={firstFailOk} pass={passOk}"

type private LoggingFaultNavi22Memory(inner: INavi22Memory, writeLog: Collections.Generic.List<uint64 * int>) =
    member val FailWriteRange : (uint64 * uint64) option = None with get, set
    interface INavi22Memory with
        member _.Size = inner.Size
        member _.ReadBytes(addr, dst, dstOff, len) = inner.ReadBytes(addr, dst, dstOff, len)
        member this.WriteBytes(addr, src, srcOff, len) =
            writeLog.Add((addr, len))
            match this.FailWriteRange with
            | Some (lo, hi) when len > 0 && addr <= hi && addr + uint64 (len - 1) >= lo -> false
            | _ -> inner.WriteBytes(addr, src, srcOff, len)

let private testNavi22W36Guards () =
    let logs = Collections.Generic.List<string>()
    let writeLog = Collections.Generic.List<uint64 * int>()
    let dmaReadLog = Collections.Generic.List<uint64 * int>()
    let mutable irqs = 0
    let sysWoBase = (1UL <<< 33) + 0x4000UL // set below to dev.VramSize + 0x4000UL
    let mutable woPageAddr = sysWoBase
    let woPageBuf = Array.zeroCreate<byte> 4096
    let host =
        { new IAmdHost with
            member _.DmaRead(addr, _, _, len) =
                dmaReadLog.Add((addr, len))
                false
            member _.DmaWrite(addr, src, srcOff, len) =
                writeLog.Add((addr, len))
                if addr >= woPageAddr && addr + uint64 len <= woPageAddr + uint64 woPageBuf.Length && len >= 0 then
                    Buffer.BlockCopy(src, srcOff, woPageBuf, int (addr - woPageAddr), len)
                    true
                else
                    false
            member _.RaiseVector _ = irqs <- irqs + 1
            member _.IrqMode() = 1
            member _.SetIntx _ = ()
            member _.Log(_, msg) = logs.Add msg }
    let buf = Array.zeroCreate<byte> 8
    let mpOff off = uint64 (Chips.reg Chips.navi22 MP0 0 off) * 4UL
    let gcOff off = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 off) * 4UL
    let ossOff off = uint64 (Chips.reg Chips.navi22 OSSSYS 0 off) * 4UL
    let getOn (d: Navi22) off =
        d.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let setOn (d: Navi22) off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        d.BarWrite(5, off, buf, 4)

    // 1. Default 3-arg Navi22 remains completely cold.
    let cold = Navi22(host, None, ReadOnlyMemory<byte>.Empty)
    let coldMem = SparseNavi22Memory(cold.VramSize)
    cold.AttachMemory(coldMem)
    let coldIhBase = 0x1D10_0000UL
    setOn cold (ossOff Navi22Regs.IH_RB_BASE) (uint32 (coldIhBase >>> 8))
    setOn cold (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (coldIhBase >>> 40))
    setOn cold (ossOff Navi22Regs.IH_RB_CNTL) ((1u <<< 17) ||| (6u <<< 1) ||| 1u)
    let coldPostOk = not (cold.PostIvToRing(0, Navi22Regs.IH_CLIENTID_SDMA0, 224, 0, 0, 1u, 2u, 3u, 4u))
    let coldOk =
        getOn cold (mpOff Navi22Regs.MP0_C2PMSG_81) = 0u &&
        not cold.PspSosAlive && not cold.PspKmRingActive &&
        not cold.IhEnabled && coldPostOk &&
        cold.IhPosted = 0L && cold.IhDropped = 1L && cold.IhWptr = 0u &&
        irqs = 0 && coldMem.Read64(coldIhBase) = 0UL

    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    woPageAddr <- dev.VramSize + 0x4000UL
    let rawMem = SparseNavi22Memory(dev.VramSize)
    let mem = LoggingFaultNavi22Memory(rawMem, writeLog)
    dev.AttachMemory(mem)
    let get off = getOn dev off
    let set off (v: uint32) = setOn dev off v
    let clearFault () =
        set (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL) (Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL_ENABLE_DEFAULT_MASK ||| 1u)
    let faultStatus () = get (gcOff Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS)
    let writeDwords (addr: uint64) (dws: uint32[]) =
        let b = Array.zeroCreate<byte> (dws.Length * 4)
        Buffer.BlockCopy(dws, 0, b, 0, b.Length)
        rawMem.WriteBytes(addr, b, 0, b.Length) |> ignore
    let readPage (addr: uint64) =
        let b = Array.zeroCreate<byte> 4096
        rawMem.ReadBytes(addr, b, 0, b.Length) |> ignore
        b

    // VMID 1 flat page table: VA 0x0000..0x1FFF = 2-page CP ring, VA 0x2000..0x4FFF = 3-page target.
    let physRb0 = 0x1D20_0000UL
    let physRb1 = 0x1D20_1000UL
    let ptRoot = 0x1D21_0000UL
    let physP0 = 0x1D22_0000UL
    let physP1 = 0x1D23_0000UL
    let physP2 = 0x1D24_0000UL
    let crossVa = 0x2FFCUL // 4 B on page 2, 4096 B on page 3, 4 B on page 4
    let sentinel0 = 0xDEAD_BEEFu
    let sentinel2 = 0xCAFE_1234u
    let origP1 = Array.init 4096 (fun i -> byte ((i * 11 + 0x3C) &&& 0xFF))
    let payloadDws = Array.init 1026 (fun i -> 0xA000_0000u + uint32 i * 0x0101u)
    let payloadBytes = Array.zeroCreate<byte> (payloadDws.Length * 4)
    Buffer.BlockCopy(payloadDws, 0, payloadBytes, 0, payloadBytes.Length)
    let expectedP1After = payloadBytes.[4 .. 4099]

    let cd1 = 1 * Navi22Regs.GCVM_CONTEXT_CNTL_STRIDE
    let ad1 = 1 * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad1)) 4u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad1)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad1)) (uint32 ptRoot)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad1)) (uint32 (ptRoot >>> 32))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + cd1)) 1u
    rawMem.Write64(ptRoot + 0UL, physRb0 ||| 1UL)
    rawMem.Write64(ptRoot + 8UL, physRb1 ||| 1UL)
    rawMem.Write64(ptRoot + 16UL, physP0 ||| 1UL)
    rawMem.Write64(ptRoot + 24UL, physP1 ||| 1UL)
    rawMem.Write64(ptRoot + 32UL, physP2 ||| 1UL)

    // PACKET3_WRITE_DATA: header + ctl + addrLo + addrHi + 1026 data dwords = 1030 dwords (4120 B).
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeDataPkt = Array.zeroCreate<uint32> (4 + payloadDws.Length)
    writeDataPkt.[0] <- pkt3 Navi22Regs.PACKET3_WRITE_DATA (2 + payloadDws.Length)
    writeDataPkt.[1] <- (5u <<< 8) // DST_SEL=MEM, WR_ONE_ADDR=0 (increment)
    writeDataPkt.[2] <- uint32 crossVa
    writeDataPkt.[3] <- uint32 (crossVa >>> 32)
    Array.Copy(payloadDws, 0, writeDataPkt, 4, payloadDws.Length)

    let resetCpAndTarget () =
        logs.Clear()
        clearFault ()
        mem.FailWriteRange <- None
        rawMem.Write32(physP0 + 0xFFCUL, sentinel0)
        rawMem.WriteBytes(physP1, origP1, 0, origP1.Length) |> ignore
        Array.Fill(woPageBuf, 0xA5uy)
        rawMem.Write32(physP2 + 0x0UL, sentinel2)
        // Stage packet in ring before clearing write/read logs.
        writeDwords physRb0 writeDataPkt
        set (gcOff Navi22Regs.CP_INT_CNTL_RING0) (1u <<< 26)
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 0u
        set (gcOff Navi22Regs.CP_RB_VMID) 1u
        set (gcOff Navi22Regs.CP_RB0_BASE) 0u
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_CNTL) 10u // 2048 dw = 8192 B (2 pages)
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        writeLog.Clear()
        dmaReadLog.Clear()
    let kickCp () =
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 writeDataPkt.Length)

    // 2. Dedicated 3-page writeMcBytesV rollback: pages 0 & 1 saved, page 2 fails -> reverse-order restore.
    resetCpAndTarget ()
    mem.FailWriteRange <- Some (physP2, physP2 + 3UL)
    kickCp ()
    mem.FailWriteRange <- None
    let rb3Ok =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physP0 + 0xFFCUL) = sentinel0 &&
        readPage physP1 = origP1 &&
        rawMem.Read32(physP2 + 0x0UL) = sentinel2 &&
        (writeLog |> Seq.toList) =
            [ (physP0 + 0xFFCUL, 4); (physP1, 4096); (physP2, 4); (physP1, 4096); (physP0 + 0xFFCUL, 4) ]

    // 3. Write-only/unreadable page 1 (DmaRead = false, DmaWrite = true): backup skip path.
    rawMem.Write64(ptRoot + 24UL, woPageAddr ||| 1UL)
    resetCpAndTarget ()
    mem.FailWriteRange <- Some (physP2, physP2 + 3UL)
    kickCp ()
    mem.FailWriteRange <- None
    let woSkipOk =
        dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physP0 + 0xFFCUL) = sentinel0 &&
        woPageBuf = expectedP1After &&
        rawMem.Read32(physP2 + 0x0UL) = sentinel2 &&
        (dmaReadLog |> Seq.exists (fun (a, n) -> a = woPageAddr && n = 4096)) &&
        (writeLog |> Seq.toList) =
            [ (physP0 + 0xFFCUL, 4); (woPageAddr, 4096); (physP2, 4); (physP0 + 0xFFCUL, 4) ]

    // 4. Positive control: all 3 VRAM pages writable -> full 3-page write lands.
    rawMem.Write64(ptRoot + 24UL, physP1 ||| 1UL)
    resetCpAndTarget ()
    kickCp ()
    let pass3Ok =
        not dev.CpFaulted && faultStatus () = 0u &&
        rawMem.Read32(physP0 + 0xFFCUL) = payloadDws.[0] &&
        readPage physP1 = expectedP1After &&
        rawMem.Read32(physP2 + 0x0UL) = payloadDws.[1025]

    check "Navi22 W36 cold 3-arg, 3-page writeMcBytesV rollback & write-only page backup skip"
        (coldOk && rb3Ok && woSkipOk && pass3Ok)
        $"cold={coldOk} rb3={rb3Ok} woSkip={woSkipOk} pass3={pass3Ok}"

let private testVegaW37Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(64 * 1048576)
    let logMsgs = ResizeArray<string>()
    let mutable failReadRange : (uint64 * uint64) option = None
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) =
                match failReadRange with
                | Some (lo, hi) when l > 0 && a <= hi && a + uint64 (l - 1) >= lo -> false
                | _ -> (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    // --- 1. VmView.ReadBytes clears destination slice and sets LastFault on physical read failure.
    let clock1 = ManualClock()
    let lint1 = Lint(fun m -> logMsgs.Add m)
    let regs1 = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx1 =
        { Chip = opts.Chip; Opts = opts; Regs = regs1; Host = host; Clock = clock1
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint1 }
    let mem1 = PhysMem(host)
    let gmc1 = Gmc9(ctx1, mem1)
    gmc1.Reset()
    let fbMc = Gmc9.FbMcBase
    let view0 = VmView(gmc1.Gfx, mem1, 0)
    let physBase = AmdOptions.vramBase opts + 0x10000UL
    let rdBuf = Array.create 8 0xAAuy
    failReadRange <- Some (physBase, physBase + 7UL)
    let rdOk = view0.ReadBytes(fbMc + 0x10000UL, rdBuf, 0, 8)
    failReadRange <- None
    let vmReadFaultOk =
        not rdOk && (rdBuf |> Array.forall ((=) 0uy)) &&
        not (isNull view0.LastFault) && view0.LastFault.Contains("physical read fault")

    // --- 2. Ih4: PasidOf masks vmid &&& 0xF and ring-full sets raw IH_RB_WPTR overflow bit.
    let ih1 = Ih4(ctx1, mem1)
    ih1.Reset()
    regs1.Write(Osssys.IH_VMID_0_LUT + 3, 0x1234u)
    regs1.Write(Osssys.IH_VMID_0_LUT_MM + 5, 0x5678u)
    let pasidMaskOk = ih1.PasidOf(0x13, false) = 0x1234 && ih1.PasidOf(0x25, true) = 0x5678
    let ihRingPhys = 0x40000UL
    regs1.Write(Osssys.IH_RB_BASE, uint32 (ihRingPhys >>> 8))
    regs1.Write(Osssys.IH_RB_BASE_HI, uint32 (ihRingPhys >>> 40))
    regs1.Write(Osssys.IH_RB_RPTR, 0u)
    regs1.Write(Osssys.IH_RB_WPTR, 0u)
    // 64-byte ring (bits=4 -> 4<<4=64 B = 2 slots; 1 usable slot before full), WPTR_OVERFLOW_ENABLE (bit 16), ENABLE (0), MC_SPACE/ENABLE_INTR (17).
    regs1.Write(Osssys.IH_RB_CNTL, 1u ||| (4u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17))
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    let ihOverflowRawOk = (regs1.[Osssys.IH_RB_WPTR] &&& 1u) = 1u && ih1.Dropped = 1L && ih1.Posted = 1L

    // --- 3. Psp10: SETUP_TMR overflow guard, non-64B-aligned ring rejected, partial frame (<16 dw) stopped.
    let psp1 = Psp10(ctx1, gmc1)
    let gartPt, pRing, pCmd, pFence = 0x10000UL, 0x20000UL, 0x21000UL, 0x23000UL
    let setGart i pte = rawHost.W64(gartPt + uint64 (i * 8), pte)
    let resetPsp () =
        logMsgs.Clear()
        gmc1.Reset(); psp1.Reset()
        setGart 0 (pRing ||| 1UL)
        setGart 1 (pCmd ||| 1UL)
        setGart 3 (pFence ||| 1UL)
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32, uint32 gartPt)
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32, uint32 (gartPt >>> 32))
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32, 0u)
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32, 0u)
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32, 3u)
        regs1.Write(Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32, 0u)
        regs1.Write(Mmhub.VM_CONTEXT0_CNTL, 1u)
        regs1.Write(Mp.MP0_SMN_C2PMSG_69, 0u)
        regs1.Write(Mp.MP0_SMN_C2PMSG_70, 0u)
        regs1.Write(Mp.MP0_SMN_C2PMSG_71, 0x1000u)
        regs1.Write(Mp.MP0_SMN_C2PMSG_67, 0u)
        regs1.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    resetPsp ()
    Array.Clear(rawHost.Ram, int pCmd, 1024)
    rawHost.W32(pCmd + 8UL, 5u) // SETUP_TMR
    rawHost.W64(pCmd + 28UL, 0xFFFF_FFFF_FFFF_F000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u) // wraps past UInt64.MaxValue
    Array.Clear(rawHost.Ram, int pRing, 64)
    rawHost.W64(pRing, 0x1000UL)
    rawHost.W64(pRing + 12UL, 0x3000UL)
    rawHost.W32(pRing + 20UL, 0x3701u)
    rawHost.W32(pFence, 0u)
    regs1.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspTmrOvOk =
        psp1.Failures = 1 && psp1.Commands = 1 &&
        rawHost.R32(pCmd + 864UL) = 0xFFFF0003u &&
        rawHost.R32(pFence) = 0x3701u &&
        hasMsg "HWLINT psp_tmr_fault:"

    // Non-64B-aligned ring size stays inactive (must not read past end).
    resetPsp ()
    regs1.Write(Mp.MP0_SMN_C2PMSG_71, 68u) // not a multiple of 64 bytes
    regs1.Write(Mp.MP0_SMN_C2PMSG_64, 2u <<< 16)
    rawHost.W32(pFence, 0u)
    regs1.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspAlignOk = psp1.Commands = 0 && psp1.Failures = 0 && rawHost.R32(pFence) = 0u

    // Partial frame (< 16 dw) stops cleanly without advancing rptr or reading frame.
    resetPsp ()
    rawHost.W32(pFence, 0u)
    regs1.Write(Mp.MP0_SMN_C2PMSG_67, 8u) // only 8 dw available
    let pspPartialOk = psp1.Commands = 0 && psp1.Failures = 0 && rawHost.R32(pFence) = 0u && not (hasMsg "HWLINT psp_")
    // Now finish publishing the 16-dw frame (valid DESTROY_TMR) — must execute cleanly!
    Array.Clear(rawHost.Ram, int pCmd, 1024)
    rawHost.W32(pCmd + 8UL, 7u) // DESTROY_TMR
    Array.Clear(rawHost.Ram, int pRing, 64)
    rawHost.W64(pRing, 0x1000UL)
    rawHost.W64(pRing + 12UL, 0x3000UL)
    rawHost.W32(pRing + 20UL, 0x3702u)
    regs1.Write(Mp.MP0_SMN_C2PMSG_67, 16u)
    let pspPartialResumeOk = psp1.Commands = 1 && psp1.Failures = 0 && rawHost.R32(pFence) = 0x3702u

    // --- 4. Vcn1: nested IB rejection, IB overflow, ring overflow (dec, enc, jpeg).
    let devV = AmdApu(opts, host, ManualClock())
    let vBuf = Array.zeroCreate<byte> 8
    let vw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(vBuf, 0, 4), v) |> ignore
        devV.BarWrite(5, uint64 dw * 4UL, vBuf, 4)
    let vr dw =
        devV.BarRead(5, uint64 dw * 4UL, vBuf, 4)
        BitConverter.ToUInt32(vBuf, 0)
    let vClock = devV.Ctx.Clock :?> ManualClock
    let vSettle () = vClock.Advance 1_000_000L
    let mcOfV (p: uint64) = Gmc9.FbMcBase + (p - AmdOptions.vramBase opts)
    let vVram = AmdOptions.vramBase opts
    let vGart = 0x100000UL
    let vRingDec = vVram + 0x20000UL
    let vIbDec = vVram + 0x24000UL
    let vRingJpeg = vVram + 0x28000UL
    let vIbJpeg = vVram + 0x2C000UL
    let pkt0 (reg: int) (v: uint32) = [| uint32 reg; v |]
    let pktJ (reg: int) (v: uint32) = [| uint32 reg; v |]
    let setupVcn () =
        logMsgs.Clear()
        devV.Reset()
        devV.Vcn.Firmware.Load()
        vw Vcn.UVD_VCPU_CNTL 0x200u
        vw Vcn.UVD_SOFT_RESET 0u
    // 4a. VCN dec nested IB rejected without stack overflow.
    setupVcn ()
    let decNestedIb = [| yield! pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW (uint32 (mcOfV vIbDec))
                         yield! pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH (uint32 (mcOfV vIbDec >>> 32))
                         yield! pkt0 Vcn.UVD_LMI_RBC_IB_VMID 0u
                         yield! pkt0 Vcn.UVD_RBC_IB_SIZE 8u |]
    decNestedIb |> Array.iteri (fun i d -> rawHost.W32(vIbDec + uint64 (i * 4), d))
    decNestedIb |> Array.iteri (fun i d -> rawHost.W32(vRingDec + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingDec))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingDec >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 10u // 1024 B ring
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR (uint32 decNestedIb.Length)
    vSettle ()
    let vcnDecNestedOk = hasMsg "HWLINT vcn_nested_ib:"
    // 4b. VCN dec IB address overflow.
    setupVcn ()
    let decOvIb = [| yield! pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW 0xFFFFFFFCu
                     yield! pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH 0xFFFFFFFFu
                     yield! pkt0 Vcn.UVD_LMI_RBC_IB_VMID 0u
                     yield! pkt0 Vcn.UVD_RBC_IB_SIZE 4u |]
    decOvIb |> Array.iteri (fun i d -> rawHost.W32(vRingDec + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingDec))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingDec >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 10u
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR (uint32 decOvIb.Length)
    vSettle ()
    let vcnDecIbOvOk = hasMsg "HWLINT vcn_ib_fault:" && hasMsg "address overflow"
    // 4c. VCN dec ring address overflow.
    setupVcn ()
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW 0xFFFFFFFCu
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH 0xFFFFFFFFu
    vw Vcn.UVD_RBC_RB_CNTL 10u
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR 4u
    vSettle ()
    let vcnDecRingOvOk = hasMsg "HWLINT vcn_dec_ring_fault:" && hasMsg "address overflow"
    // 4d. VCN enc0 ring address overflow (0xFFFF_FFFF_FFFF_FFFE + 3 overflows UInt64.MaxValue).
    setupVcn ()
    vw Vcn.UVD_RB_BASE_LO 0xFFFFFFFEu
    vw Vcn.UVD_RB_BASE_HI 0xFFFFFFFFu
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 0u
    vw Vcn.UVD_RB_WPTR 4u
    vSettle ()
    let vcnEncRingOvOk = hasMsg "HWLINT vcn_enc_ring_fault:" && hasMsg "address overflow"
    // 4e. JPEG nested IB, IB overflow, ring overflow.
    setupVcn ()
    let jpegNestedIb = [| yield! pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_LOW (uint32 (mcOfV vIbJpeg))
                          yield! pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_HIGH (uint32 (mcOfV vIbJpeg >>> 32))
                          yield! pktJ Vcn.UVD_LMI_JPEG_VMID 0u
                          yield! pktJ Vcn.UVD_JRBC_IB_SIZE 8u |]
    jpegNestedIb |> Array.iteri (fun i d -> rawHost.W32(vIbJpeg + uint64 (i * 4), d))
    jpegNestedIb |> Array.iteri (fun i d -> rawHost.W32(vRingJpeg + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingJpeg))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingJpeg >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR (uint32 jpegNestedIb.Length)
    vSettle ()
    let vcnJpegNestedOk = hasMsg "HWLINT vcn_jpeg_nested_ib:"
    setupVcn ()
    let jpegOvIb = [| yield! pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_LOW 0xFFFFFFFCu
                      yield! pktJ Vcn.UVD_LMI_JRBC_IB_64BIT_BAR_HIGH 0xFFFFFFFFu
                      yield! pktJ Vcn.UVD_LMI_JPEG_VMID 0u
                      yield! pktJ Vcn.UVD_JRBC_IB_SIZE 4u |]
    jpegOvIb |> Array.iteri (fun i d -> rawHost.W32(vRingJpeg + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingJpeg))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingJpeg >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR (uint32 jpegOvIb.Length)
    vSettle ()
    let vcnJpegIbOvOk = hasMsg "HWLINT vcn_jpeg_ib_fault:" && hasMsg "address overflow"
    setupVcn ()
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW 0xFFFFFFFCu
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH 0xFFFFFFFFu
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR 4u
    vSettle ()
    let vcnJpegRingOvOk = hasMsg "HWLINT vcn_jpeg_ring_fault:" && hasMsg "address overflow"
    ignore vGart

    // --- 5. Gfx9: IB size cap, IB address overflow, size=0 IB clean, ring overflow, MQD map/unmap overflow.
    let devG = AmdApu(opts, host, ManualClock())
    let gBuf = Array.zeroCreate<byte> 8
    let gw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(gBuf, 0, 4), v) |> ignore
        devG.BarWrite(5, uint64 dw * 4UL, gBuf, 4)
    let gClock = devG.Ctx.Clock :?> ManualClock
    let gSettle () = gClock.Advance 1_000_000L
    let gVram = AmdOptions.vramBase opts
    let gRing = gVram + 0x30000UL
    let mcOfG (p: uint64) = Gmc9.FbMcBase + (p - gVram)
    let setupGfx () =
        logMsgs.Clear()
        devG.Reset()
        gw Gc.CP_ME_RAM_DATA 1u
        gw Gc.CP_PFP_UCODE_DATA 1u
        gw Gc.CP_MEC_ME1_UCODE_DATA 1u
        gw Gc.CP_RB0_CNTL 10u // 2048 dw
        gw Gc.CP_RB0_BASE (uint32 (mcOfG gRing >>> 8))
        gw Gc.CP_RB0_BASE_HI (uint32 (mcOfG gRing >>> 40))
        gw Gc.CP_ME_CNTL 0u
    let pm4Ib (addr: uint64) (szDw: uint32) (vmid: uint32) =
        [| 0xC0023F00u; uint32 addr &&& 0xFFFFFFFCu; uint32 (addr >>> 32) &&& 0xFFFFu; (vmid <<< 24) ||| (szDw &&& 0xFFFFFu) |]
    // 5a. IB size > maxIbDwords (0x40000).
    setupGfx ()
    let bigIb = pm4Ib (mcOfG (gVram + 0x34000UL)) 0x40001u 0u
    bigIb |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 bigIb.Length)
    gSettle ()
    let gfxIbSizeOk = devG.Gfx.GfxFaulted && hasMsg "HWLINT cp_ib_fault:" && hasMsg "exceeds bound"
    // 5b. IB size = 0 clean no-op (HWLINT 0, not faulted).
    setupGfx ()
    let zeroIb = pm4Ib (mcOfG (gVram + 0x34000UL)) 0u 0u
    zeroIb |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 zeroIb.Length)
    gSettle ()
    let gfxZeroIbOk = not devG.Gfx.GfxFaulted && logMsgs |> Seq.forall (fun m -> not (m.Contains "HWLINT"))
    // 5c. Ring fetch address overflow (0xFFFF_FFFF_FFFF_FF00 + 65*4 wraps past UInt64.MaxValue).
    setupGfx ()
    gw Gc.CP_RB0_BASE 0xFFFFFFFFu
    gw Gc.CP_RB0_BASE_HI 0x00FFFFFFu // 0xFFFF_FFFF_FFFF_FF00
    gw Gc.CP_RB0_WPTR 65u
    gSettle ()
    let gfxRingOvOk = devG.Gfx.GfxFaulted && hasMsg "HWLINT cp_ring_fault:" && hasMsg "address overflow"
    // 5d. KIQ MAP_QUEUES MQD address overflow & UNMAP_QUEUES MQD writeback overflow.
    setupGfx ()
    let gKiqRing = gVram + 0x38000UL
    let mapOv = [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 18); 0x350u <<< 2; 0xFFFFFE00u; 0xFFFFFFFFu; 0u; 0u |]
    mapOv |> Array.iteri (fun i d -> rawHost.W32(gKiqRing + uint64 (i * 4), d))
    gw Gc.GRBM_GFX_CNTL (1u <<< 2) // ME=1, pipe=0, queue=0
    gw Gc.RLC_CP_SCHEDULERS (1u <<< 5)
    gw Gc.CP_HQD_PQ_BASE (uint32 (mcOfG gKiqRing >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOfG gKiqRing >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u
    gw Gc.CP_HQD_PQ_RPTR 0u
    gw Gc.CP_HQD_PQ_WPTR_LO (uint32 mapOv.Length)
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gfxMapOvOk = devG.Gfx.HqdFaulted(1, 0, 0) && hasMsg "HWLINT kiq_mqd_fault:" && hasMsg "address overflow"
    // Activate queue 1.0.1 with overflowing CP_MQD_BASE_ADDR and trigger UNMAP via DEQUEUE_REQUEST.
    logMsgs.Clear()
    gw Gc.GRBM_GFX_CNTL ((1u <<< 2) ||| (1u <<< 8)) // ME=1, pipe=0, queue=1
    gw Gc.CP_MQD_BASE_ADDR 0xFFFFFE00u
    gw Gc.CP_MQD_BASE_ADDR_HI 0xFFFFFFFFu
    gw Gc.CP_HQD_PQ_CONTROL 10u
    gw Gc.CP_HQD_ACTIVE 1u
    gw Gc.CP_HQD_DEQUEUE_REQUEST 1u
    let gfxUnmapOvOk = devG.Gfx.HqdFaulted(1, 0, 1) && hasMsg "HWLINT kiq_mqd_wb_fault:" && hasMsg "address overflow"

    // --- 6. Sdma4: fetchRing address overflow & rptr near UInt64.MaxValue wraparound.
    let devS = AmdApu(opts, host, ManualClock())
    let sBuf = Array.zeroCreate<byte> 8
    let sw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(sBuf, 0, 4), v) |> ignore
        devS.BarWrite(5, uint64 dw * 4UL, sBuf, 4)
    let sr dw =
        devS.BarRead(5, uint64 dw * 4UL, sBuf, 4)
        BitConverter.ToUInt32(sBuf, 0)
    let sClock = devS.Ctx.Clock :?> ManualClock
    let sSettle () = sClock.Advance 1_000_000L
    let sVram = AmdOptions.vramBase opts
    let sRing = sVram + 0x40000UL
    let mcOfS (p: uint64) = Gmc9.FbMcBase + (p - sVram)
    // 6a. fetchRing address overflow (0xFFFF_FFFF_FFFF_FF00 + 260 wraps past UInt64.MaxValue).
    logMsgs.Clear()
    devS.Reset()
    sw Sdma0.SDMA0_UCODE_DATA 1u
    sw Sdma0.SDMA0_GFX_RB_CNTL (8u <<< 1) // 1024 B
    sw Sdma0.SDMA0_GFX_RB_BASE 0xFFFFFFFFu
    sw Sdma0.SDMA0_GFX_RB_BASE_HI 0x00FFFFFFu // 0xFFFF_FFFF_FFFF_FF00
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((8u <<< 1) ||| 1u)
    sw Sdma0.SDMA0_GFX_RB_WPTR 260u
    sSettle ()
    let sdmaRingOvOk = devS.Sdma.Faulted && hasMsg "HWLINT sdma_ring_fault:" && hasMsg "address overflow"
    // 6b. rptr set near UInt64.MaxValue via MINOR_PTR_UPDATE=1 wraps cleanly modulo size.
    logMsgs.Clear()
    devS.Reset()
    sw Sdma0.SDMA0_UCODE_DATA 1u
    sw Sdma0.SDMA0_GFX_RB_CNTL (8u <<< 1) // 1024 B (0x400)
    sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (mcOfS sRing >>> 8))
    sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (mcOfS sRing >>> 40))
    // Place a 4-byte NOP at offset 0x3FC (last dword of 1024 B ring).
    rawHost.W32(sRing + 0x3FCUL, 0u)
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
    sw Sdma0.SDMA0_GFX_RB_RPTR 0xFFFFFFFCu
    sw Sdma0.SDMA0_GFX_RB_RPTR_HI 0xFFFFFFFFu // rptr = 0xFFFF_FFFF_FFFF_FFFC; mod 0x400 = 0x3FC
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((8u <<< 1) ||| 1u)
    sw Sdma0.SDMA0_GFX_RB_WPTR 0u
    sSettle ()
    let sdmaRptrWrapOk = not devS.Sdma.Faulted && sr Sdma0.SDMA0_GFX_RB_RPTR = 0u && sr Sdma0.SDMA0_GFX_RB_RPTR_HI = 0u

    check (chipName + " Vega W37 VCN/GFX9/SDMA4/PSP10/IH4/GMC guards")
        (vmReadFaultOk && pasidMaskOk && ihOverflowRawOk &&
         pspTmrOvOk && pspAlignOk && pspPartialOk && pspPartialResumeOk &&
         vcnDecNestedOk && vcnDecIbOvOk && vcnDecRingOvOk && vcnEncRingOvOk &&
         vcnJpegNestedOk && vcnJpegIbOvOk && vcnJpegRingOvOk &&
         gfxIbSizeOk && gfxZeroIbOk && gfxRingOvOk && gfxMapOvOk && gfxUnmapOvOk &&
         sdmaRingOvOk && sdmaRptrWrapOk)
        ($"vmRd={vmReadFaultOk} pasid={pasidMaskOk} ihOv={ihOverflowRawOk} pspTmr={pspTmrOvOk} pspAl={pspAlignOk} pspPt={pspPartialOk}/{pspPartialResumeOk} " +
         $"vcn=({vcnDecNestedOk},{vcnDecIbOvOk},{vcnDecRingOvOk},{vcnEncRingOvOk},{vcnJpegNestedOk},{vcnJpegIbOvOk},{vcnJpegRingOvOk}) " +
         $"gfx=({gfxIbSizeOk},{gfxZeroIbOk},{gfxRingOvOk},{gfxMapOvOk},{gfxUnmapOvOk}) sdma=({sdmaRingOvOk},{sdmaRptrWrapOk})")

let private testNavi22W37Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldLogs = ResizeArray<string>()
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, msg) = coldLogs.Add msg }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    // Active mailbox/engine Navi22 instance.
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let get off =
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let mpOff reg = uint64 (Chips.reg Chips.navi22 MP0 0 reg) * 4UL
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gcOff1 reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)

    // 2. PSP11 SETUP_TMR address overflow rejected with INVALID_PARAM (no commit).
    logs.Clear()
    set (mpOff Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    let pRing, pCmd, pFence = 0x100000UL, 0x101000UL, 0x102000UL
    set (mpOff Navi22Regs.MP0_C2PMSG_69) (uint32 pRing)
    set (mpOff Navi22Regs.MP0_C2PMSG_70) (uint32 (pRing >>> 32))
    set (mpOff Navi22Regs.MP0_C2PMSG_71) 128u
    set (mpOff Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    mem.Write32(pCmd, 960u)
    mem.Write32(pCmd + 8UL, Navi22Regs.GFX_CMD_ID_SETUP_TMR)
    mem.Write64(pCmd + 28UL, 0xFFFF_FFFF_FFFF_F000UL)
    mem.Write32(pCmd + 36UL, 0x2000u)
    mem.Write64(pRing, pCmd)
    mem.Write64(pRing + 12UL, pFence)
    mem.Write32(pRing + 20UL, 0x3711u)
    mem.Write32(pFence, 0u)
    set (mpOff Navi22Regs.MP0_C2PMSG_67) 16u
    let pspTmrOvOk =
        mem.Read32(pCmd + 864UL) = Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM &&
        mem.Read32(pFence) = 0x3711u &&
        dev.PspTmrBase = 0UL && dev.PspTmrSize = 0UL && dev.PspFailures = 1

    // 3. SDMA v5.2 unaligned rptr/wptr rejected with SdmaFaulted and log.
    logs.Clear()
    set (gcOff1 Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (8u <<< 1) // 1024 B
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (0x200000UL >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) 0u
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((8u <<< 1) ||| 1u)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 6u // unaligned wptr
    let sdmaAlignOk = dev.SdmaFaulted 0 && hasLog "unaligned ring pointer"

    // 4. unmapHqdQueue: MQD writeback fault & overflow set HqdFaulted and report.
    logs.Clear()
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (0u <<< 8)) // ME=1, pipe=0, queue=0
    set (gcOff Navi22Regs.CP_MQD_BASE_ADDR) 0xFFFFFE00u
    set (gcOff Navi22Regs.CP_MQD_BASE_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 10u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_HQD_DEQUEUE_REQUEST) 1u
    let hqdWbOvOk = dev.HqdFaulted(1, 0, 0) && hasLog "MQD writeback address overflow"

    // 4b. Unmapped MQD in VMID 2 (mapped via KIQ MAP_QUEUES) fails writeback on UNMAP using q.MqdVmid.
    logs.Clear()
    // Build minimal VMID 2 flat table mapping only page 0x100000 (MQD) -> phys 0x300000.
    let pt2 = 0x310000UL
    let mqdPhys = 0x300000UL
    let mqdVa = 0x200000UL
    let ad2 = 2 * Navi22Regs.GCVM_CONTEXT_ADDR_STRIDE
    mem.Write64(pt2, mqdPhys ||| 1UL)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + ad2)) (uint32 pt2)
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + ad2)) (uint32 (pt2 >>> 32))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + ad2)) (uint32 (mqdVa >>> 12))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + ad2)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + ad2)) (uint32 (mqdVa >>> 12))
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + ad2)) 0u
    set (gcOff (Navi22Regs.GCVM_CONTEXT0_CNTL + 2)) 1u // depth 0, enabled
    // Put MQD self-pointer at dw 128/129 to mqdVa (VMID 2), and KIQs ring in VMID 0.
    mem.Write64(mqdPhys + 128UL * 4UL, mqdVa)
    mem.Write32(mqdPhys + uint64 (128 + (Navi22Regs.CP_HQD_PQ_CONTROL - Navi22Regs.CP_MQD_BASE_ADDR)) * 4UL, 10u)
    // Now unmap after clearing VMID 2 PTE -> writeback must fail using q.MqdVmid (2) rather than VMID 0!
    // First activate a VMID 0 KIQ at 1.0.1 and use a VMID 2 KIQ? Easier: map 1.1.0 with VMID 2 KIQ ring at mqdVa.
    let kiqRingVa = mqdVa + 0x800UL
    let mapPkt = [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 16); 0x55u <<< 2; uint32 mqdVa; uint32 (mqdVa >>> 32); 0u; 0u |]
    mapPkt |> Array.iteri (fun i d -> mem.Write32(mqdPhys + 0x800UL + uint64 (i * 4), d))
    set (gcOff1 Navi22Regs.RLC_CP_SCHEDULERS) (0x80u ||| (1u <<< 5) ||| 1u) // ME=1, pipe=0, queue=1
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (1u <<< 8))
    set (gcOff Navi22Regs.CP_HQD_VMID) 2u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRingVa >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRingVa >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 9u // 1024 dw
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) (uint32 mapPkt.Length)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let mappedOk = dev.HqdActive(1, 1, 0)
    // Invalidate VMID 2 PTE so mqdVa is unmapped in VMID 2 (while still valid physical address in VMID 0!).
    mem.Write64(pt2, 0UL)
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (1u <<< 0)) // ME=1, pipe=1, queue=0
    set (gcOff Navi22Regs.CP_HQD_DEQUEUE_REQUEST) 1u
    let hqdLogOk = hasLog "MQD rptr writeback fault"
    let hqdWbVmidOk = mappedOk && dev.HqdFaulted(1, 1, 0) && hqdLogOk
    let hqdLogsJoined = String.concat "; " logs

    check "Navi22 W37 cold 3-arg, PSP11 TMR overflow, SDMA align & HQD MQD WB VMID/fault"
        (coldOk && pspTmrOvOk && sdmaAlignOk && hqdWbOvOk && hqdWbVmidOk)
        $"cold={coldOk} pspTmr={pspTmrOvOk} sdmaAl={sdmaAlignOk} hqdOv={hqdWbOvOk} hqdVmid={hqdWbVmidOk} (mapped={mappedOk}, fault={dev.HqdFaulted(1, 1, 0)}, log={hqdLogOk}, logs={hqdLogsJoined})"

let private testVegaW38Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let rawHost = TestHost(64 * 1048576)
    let logMsgs = ResizeArray<string>()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    // --- 1. Ih4: non-32B-aligned IH_RB_RPTR / IH_RB_WPTR lint and still enforce ring-full.
    let clock1 = ManualClock()
    let lint1 = Lint(fun m -> logMsgs.Add m)
    let regs1 = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ctx1 =
        { Chip = opts.Chip; Opts = opts; Regs = regs1; Host = host; Clock = clock1
          VramBase = AmdOptions.vramBase opts; VramSize = 16UL * 1048576UL; Linter = lint1 }
    let mem1 = PhysMem(host)
    let ih1 = Ih4(ctx1, mem1)
    let ihRingPhys = 0x40000UL
    let setupIh () =
        logMsgs.Clear()
        lint1.Reset()
        ih1.Reset()
        regs1.Write(Osssys.IH_RB_BASE, uint32 (ihRingPhys >>> 8))
        regs1.Write(Osssys.IH_RB_BASE_HI, uint32 (ihRingPhys >>> 40))
        regs1.Write(Osssys.IH_RB_RPTR, 0u)
        regs1.Write(Osssys.IH_RB_WPTR, 0u)
        // 64B ring (bits=4), WPTR_OVERFLOW_ENABLE (16), ENABLE (0), ENABLE_INTR (17).
        regs1.Write(Osssys.IH_RB_CNTL, 1u ||| (4u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17))
    // 1a. Unaligned RPTR (0x24 -> aligns to 0x20) via MMIO cannot bypass ring-full.
    setupIh ()
    let posted0 = ih1.Posted
    let dropped0 = ih1.Dropped
    regs1.Write(Osssys.IH_RB_RPTR, 0x24u)
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    let ihRptrMmioOk =
        hasMsg "HWLINT ih_rptr_align:" &&
        (regs1.[Osssys.IH_RB_WPTR] &&& 1u) = 1u &&
        ih1.Posted = posted0 && ih1.Dropped = dropped0 + 1L
    // 1b. Unaligned RPTR via doorbell (0x24) lints and enforces ring-full.
    setupIh ()
    let posted1 = ih1.Posted
    let dropped1 = ih1.Dropped
    ih1.DoorbellRptr(0x24u)
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    let ihRptrDbOk =
        hasMsg "HWLINT ih_rptr_align:" &&
        (regs1.[Osssys.IH_RB_WPTR] &&& 1u) = 1u &&
        ih1.Posted = posted1 && ih1.Dropped = dropped1 + 1L
    // 1c. Unaligned WPTR (0x04 -> aligns to 0x00) lints and still fills/overflows at slot 1.
    setupIh ()
    let posted2 = ih1.Posted
    let dropped2 = ih1.Dropped
    regs1.Write(Osssys.IH_RB_WPTR, 0x04u)
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    ih1.Post(Iv.make IhClient.SDMA0 224 0)
    let ihWptrOk =
        hasMsg "HWLINT ih_wptr_align:" &&
        (regs1.[Osssys.IH_RB_WPTR] &&& 1u) = 1u &&
        (regs1.[Osssys.IH_RB_WPTR] &&& 0x1Cu) = 0u &&
        ih1.Posted = posted2 + 1L && ih1.Dropped = dropped2 + 1L

    // --- 2. Gfx9: ATOMIC_MEM rejected sets Faulted, RPTR WB & RELEASE_MEM overflow lint.
    let devG = AmdApu(opts, host, ManualClock())
    let gBuf = Array.zeroCreate<byte> 8
    let gw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(gBuf, 0, 4), v) |> ignore
        devG.BarWrite(5, uint64 dw * 4UL, gBuf, 4)
    let gClock = devG.Ctx.Clock :?> ManualClock
    let gSettle () = gClock.Advance 1_000_000L
    let gVram = AmdOptions.vramBase opts
    let gRing = gVram + 0x30000UL
    let mcOfG (p: uint64) = Gmc9.FbMcBase + (p - gVram)
    let setupGfx () =
        logMsgs.Clear()
        devG.Reset()
        gw Gc.CP_ME_RAM_DATA 1u
        gw Gc.CP_PFP_UCODE_DATA 1u
        gw Gc.CP_MEC_ME1_UCODE_DATA 1u
        gw Gc.CP_RB0_CNTL 10u
        gw Gc.CP_RB0_BASE (uint32 (mcOfG gRing >>> 8))
        gw Gc.CP_RB0_BASE_HI (uint32 (mcOfG gRing >>> 40))
        gw Gc.CP_ME_CNTL 0u
    // 2a. Unaligned 64-bit ATOMIC_MEM -> TcAtomic Rejected -> GfxFaulted = true.
    setupGfx ()
    let badAtom = [| 0xC0071E00u; 0x2Fu; 0x1004u; 0u; 1u; 0u; 0u; 0u; 0u |]
    badAtom |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 badAtom.Length)
    gSettle ()
    let gfxAtomRejectOk = devG.Gfx.GfxFaulted && hasMsg "HWLINT tc_atomic:"
    // 2b. Unmapped ATOMIC_MEM -> TcAtomic Rejected -> GfxFaulted = true.
    setupGfx ()
    let faultAtom = [| 0xC0071E00u; 0x0Fu; 0x00001000u; 0x00F00000u; 1u; 0u; 0u; 0u; 0u |]
    faultAtom |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 faultAtom.Length)
    gSettle ()
    let gfxAtomFaultOk = devG.Gfx.GfxFaulted
    // 2c. CP RB0 RPTR WB address 0xFFFF_FFFF_FFFF_FFFC -> overflow lint & Faulted.
    setupGfx ()
    gw Gc.CP_RB0_RPTR_ADDR 0xFFFFFFFCu
    gw Gc.CP_RB0_RPTR_ADDR_HI 0xFFFFFFFFu
    rawHost.W32(gRing, 0xFFFF1000u) // NOP
    gw Gc.CP_RB0_WPTR 1u
    gSettle ()
    let gfxRptrOvOk = devG.Gfx.GfxFaulted && hasMsg "HWLINT cp_rptr_fault:" && hasMsg "address overflow"
    // 2d. RELEASE_MEM dataSel=2 address 0xFFFF_FFFF_FFFF_FFFC -> overflow lint & Faulted.
    setupGfx ()
    let relOv = [| 0xC0054900u; 0u; (2u <<< 29); 0xFFFFFFFCu; 0xFFFFFFFFu; 0x11223344u; 0x55667788u |]
    relOv |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 relOv.Length)
    gSettle ()
    let gfxRelOvOk = devG.Gfx.GfxFaulted && hasMsg "HWLINT cp_release_mem_fault:" && hasMsg "address overflow"

    // --- 3. Sdma4: ATOMIC rejected sets Faulted, RPTR WB overflow lint.
    let devS = AmdApu(opts, host, ManualClock())
    let sBuf = Array.zeroCreate<byte> 8
    let sw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(sBuf, 0, 4), v) |> ignore
        devS.BarWrite(5, uint64 dw * 4UL, sBuf, 4)
    let sClock = devS.Ctx.Clock :?> ManualClock
    let sSettle () = sClock.Advance 1_000_000L
    let sVram = AmdOptions.vramBase opts
    let sRing = sVram + 0x40000UL
    let mcOfS (p: uint64) = Gmc9.FbMcBase + (p - sVram)
    let setupSdma (wbLo: uint32) (wbHi: uint32) =
        logMsgs.Clear()
        devS.Reset()
        sw Sdma0.SDMA0_UCODE_DATA 1u
        sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (mcOfS sRing >>> 8))
        sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (mcOfS sRing >>> 40))
        sw Sdma0.SDMA0_GFX_RB_RPTR_ADDR_LO wbLo
        sw Sdma0.SDMA0_GFX_RB_RPTR_ADDR_HI wbHi
        sw Sdma0.SDMA0_F32_CNTL 0u
        let wbBit = if wbLo <> 0u || wbHi <> 0u then 1u <<< 12 else 0u
        sw Sdma0.SDMA0_GFX_RB_CNTL ((8u <<< 1) ||| 1u ||| wbBit)
    // 3a. Unaligned 64-bit SDMA ATOMIC -> Rejected -> Faulted = true.
    setupSdma 0u 0u
    let sdmaBadAtom = [| (0x2Fu <<< 25) ||| 10u; 0x1004u; 0u; 1u; 0u; 0u; 0u; 0u |]
    sdmaBadAtom |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    sw Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sdmaBadAtom.Length * 4))
    sSettle ()
    let sdmaAtomRejectOk = devS.Sdma.Faulted && hasMsg "HWLINT tc_atomic:"
    // 3b. SDMA RPTR WB address 0xFFFF_FFFF_FFFF_FFFC -> overflow lint & Faulted.
    setupSdma 0xFFFFFFFCu 0xFFFFFFFFu
    rawHost.W32(sRing, 0u) // NOP
    sw Sdma0.SDMA0_GFX_RB_WPTR 4u
    sSettle ()
    let sdmaRptrOvOk = devS.Sdma.Faulted && hasMsg "HWLINT sdma_rptr_fault:" && hasMsg "address overflow"

    // --- 4. Vcn1: UVD_RB_SIZE upper bound, enc/jpeg fence overflow, jpeg mem read overflow.
    let devV = AmdApu(opts, host, ManualClock())
    let vBuf = Array.zeroCreate<byte> 8
    let vw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(vBuf, 0, 4), v) |> ignore
        devV.BarWrite(5, uint64 dw * 4UL, vBuf, 4)
    let vClock = devV.Ctx.Clock :?> ManualClock
    let vSettle () = vClock.Advance 1_000_000L
    let vVram = AmdOptions.vramBase opts
    let vRingEnc = vVram + 0x20000UL
    let vRingJpeg = vVram + 0x28000UL
    let mcOfV (p: uint64) = Gmc9.FbMcBase + (p - vVram)
    let setupVcn () =
        logMsgs.Clear()
        devV.Reset()
        devV.Vcn.Firmware.Load()
        vw Vcn.UVD_VCPU_CNTL 0x200u
        vw Vcn.UVD_SOFT_RESET 0u
    // 4a. UVD_RB_SIZE > maxEncRingDwords (0x100000u).
    setupVcn ()
    vw Vcn.UVD_RB_BASE_LO (uint32 (mcOfV vRingEnc))
    vw Vcn.UVD_RB_BASE_HI (uint32 (mcOfV vRingEnc >>> 32))
    vw Vcn.UVD_RB_SIZE 0x100001u
    vw Vcn.UVD_RB_RPTR 0u
    vw Vcn.UVD_RB_WPTR 4u
    vSettle ()
    let vcnEncSizeOk = hasMsg "HWLINT vcn_enc_rb_size:"
    // 4b. enc0 fence cmd=3 with overflowing 64-bit address.
    setupVcn ()
    let encFenceOv = [| 3u; 0xFFFFFFFEu; 0xFFFFFFFFu; 0x1234u |]
    encFenceOv |> Array.iteri (fun i d -> rawHost.W32(vRingEnc + uint64 (i * 4), d))
    vw Vcn.UVD_RB_BASE_LO (uint32 (mcOfV vRingEnc))
    vw Vcn.UVD_RB_BASE_HI (uint32 (mcOfV vRingEnc >>> 32))
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 0u
    vw Vcn.UVD_RB_WPTR (uint32 encFenceOv.Length)
    vSettle ()
    let vcnEncFenceOvOk = hasMsg "HWLINT vcn_enc_fence_fault:" && hasMsg "address overflow" && devV.Vcn.Fences = 0L
    // 4c. JPEG fence cmd=8 with overflowing 64-bit address.
    setupVcn ()
    let pktJ (reg: int) (v: uint32) = [| uint32 reg; v |]
    let jpegFenceOv = [| yield! pktJ Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_LOW 0xFFFFFFFEu
                         yield! pktJ Vcn.UVD_LMI_JRBC_RB_MEM_WR_64BIT_BAR_HIGH 0xFFFFFFFFu
                         yield! pktJ Vcn.UVD_JPEG_GPCOM_DATA0 0xABCDu
                         yield! pktJ Vcn.UVD_JPEG_GPCOM_CMD 8u |]
    jpegFenceOv |> Array.iteri (fun i d -> rawHost.W32(vRingJpeg + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingJpeg))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingJpeg >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR (uint32 jpegFenceOv.Length)
    vSettle ()
    let vcnJpegFenceOvOk = hasMsg "HWLINT vcn_jpeg_fence_fault:" && hasMsg "address overflow" && devV.Vcn.Fences = 0L
    // 4d. JPEG PACKETJ type 2 mem read with overflowing 64-bit address.
    setupVcn ()
    let jpegMemOv = [| yield! pktJ Vcn.UVD_LMI_JRBC_RB_MEM_RD_64BIT_BAR_LOW 0xFFFFFFFEu
                       yield! pktJ Vcn.UVD_LMI_JRBC_RB_MEM_RD_64BIT_BAR_HIGH 0xFFFFFFFFu
                       yield! [| (2u <<< 28) ||| (3u <<< 24); 0xFFFFFFFFu |] |]
    jpegMemOv |> Array.iteri (fun i d -> rawHost.W32(vRingJpeg + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 (mcOfV vRingJpeg))
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV vRingJpeg >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR (uint32 jpegMemOv.Length)
    vSettle ()
    let vcnJpegMemOvOk = hasMsg "HWLINT vcn_jpeg_mem_fault:" && hasMsg "address overflow"

    // --- 5. Device.fs: BAR2 out-of-range doorbell writes lint doorbell_oob without throwing.
    logMsgs.Clear()
    devG.Reset()
    gw Nbio.RCC_DOORBELL_APER_EN 1u
    let dbBarSize = uint64 devG.Chip.DoorbellBarSize
    let dbOk =
        try
            devG.BarWrite(2, dbBarSize, gBuf, 4)
            devG.BarWrite(2, dbBarSize - 4UL, gBuf, 8)
            devG.BarWrite(2, 0xFFFFFFFFFFFFFFF8UL, gBuf, 8)
            hasMsg "HWLINT doorbell_oob:" && devG.Lint.Count >= 3
        with ex ->
            logMsgs.Add ($"EXCEPTION: {ex.Message}")
            false

    check (chipName + " Vega W38 IH align, atomic fault, 64-bit WB overflow, VCN1 & BAR2 bounds")
        (ihRptrMmioOk && ihRptrDbOk && ihWptrOk &&
         gfxAtomRejectOk && gfxAtomFaultOk && gfxRptrOvOk && gfxRelOvOk &&
         sdmaAtomRejectOk && sdmaRptrOvOk &&
         vcnEncSizeOk && vcnEncFenceOvOk && vcnJpegFenceOvOk && vcnJpegMemOvOk &&
         dbOk)
        ($"ih=({ihRptrMmioOk},{ihRptrDbOk},{ihWptrOk}) gfx=({gfxAtomRejectOk},{gfxAtomFaultOk},{gfxRptrOvOk},{gfxRelOvOk}) " +
         $"sdma=({sdmaAtomRejectOk},{sdmaRptrOvOk}) vcn=({vcnEncSizeOk},{vcnEncFenceOvOk},{vcnJpegFenceOvOk},{vcnJpegMemOvOk}) db={dbOk}")

let private testNavi22W38Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    // Active mailbox/engine Navi22 instance.
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let ossOff reg = uint64 (Chips.reg Chips.navi22 HwIp.OSSSYS 0 reg) * 4UL
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gcOff1 reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)

    // 2. IH non-32B-aligned RPTR (MMIO & doorbell) and WPTR report and enforce ring-full.
    let ihRing = 0x100000UL
    let ihCntl = 1u ||| (4u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17) // 64B ring (1 usable slot)
    let setupIh () =
        logs.Clear()
        set (ossOff Navi22Regs.IH_RB_CNTL) 0u
        set (ossOff Navi22Regs.IH_RB_BASE) (uint32 (ihRing >>> 8))
        set (ossOff Navi22Regs.IH_RB_BASE_HI) (uint32 (ihRing >>> 40))
        set (ossOff Navi22Regs.IH_RB_RPTR) 0u
        set (ossOff Navi22Regs.IH_RB_WPTR) 0u
        set (ossOff Navi22Regs.IH_DOORBELL_RPTR) ((1u <<< 28) ||| 0x40u)
        set (ossOff Navi22Regs.IH_RB_CNTL) (ihCntl ||| 0x80000000u)
        set (ossOff Navi22Regs.IH_RB_CNTL) ihCntl
    let triggerIrq () =
        dev.PostIvToRing(0, 0x14, 181, 0, 0, 0x3801u, 0u, 0u, 0u) |> ignore
    // 2a. Unaligned IH_RB_RPTR via MMIO (0x24 -> aligns to 0x20).
    setupIh ()
    let p0, d0 = dev.IhPosted, dev.IhDropped
    set (ossOff Navi22Regs.IH_RB_RPTR) 0x24u
    triggerIrq ()
    let ihRptrMmioOk =
        hasLog "IH ring 0 unaligned rptr write 0x24" &&
        dev.IhOverflow && dev.IhPosted = p0 && dev.IhDropped = d0 + 1L
    // 2b. Unaligned IH_RB_RPTR via BAR2 doorbell (0x24 -> aligns to 0x20).
    setupIh ()
    let p1, d1 = dev.IhPosted, dev.IhDropped
    BitConverter.TryWriteBytes(Span(buf, 0, 4), 0x24u) |> ignore
    dev.BarWrite(2, 0x40UL * 4UL, buf, 4)
    triggerIrq ()
    let ihRptrDbOk =
        hasLog "IH ring 0 unaligned rptr doorbell 0x24" &&
        dev.IhOverflow && dev.IhPosted = p1 && dev.IhDropped = d1 + 1L
    // 2c. Unaligned IH_RB_WPTR via MMIO (0x04 -> aligns to 0x00).
    setupIh ()
    let p2, d2 = dev.IhPosted, dev.IhDropped
    set (ossOff Navi22Regs.IH_RB_WPTR) 0x04u
    triggerIrq ()
    triggerIrq ()
    let ihWptrOk =
        hasLog "IH ring 0 unaligned wptr write 0x4" &&
        dev.IhOverflow && (dev.IhWptr &&& 0x1Cu) = 0u &&
        dev.IhPosted = p2 + 1L && dev.IhDropped = d2 + 1L

    // 3. SDMA0 RPTR WB address 0xFFFF_FFFF_FFFF_FFFC emits explicit overflow log and faults.
    logs.Clear()
    let sRing = 0x200000UL
    mem.Write32(sRing, 0u) // NOP
    set (gcOff1 Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (8u <<< 1)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_LO) 0xFFFFFFFCu
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((8u <<< 1) ||| 1u ||| (1u <<< 12))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 4u
    let sdmaWbOvOk = dev.SdmaFaulted 0 && hasLog "SDMA0 RPTR writeback address overflow"

    // 4. CP ring-0 RPTR WB address 0xFFFF_FFFF_FFFF_FFFC emits explicit overflow log and faults.
    logs.Clear()
    let cRing = 0x240000UL
    mem.Write32(cRing, 0xFFFF1000u) // NOP
    set (gcOff Navi22Regs.CP_RB0_CNTL) 9u // RPTR WB enabled
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cRing >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cRing >>> 40))
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR) 0xFFFFFFFCu
    set (gcOff Navi22Regs.CP_RB0_RPTR_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.CP_RB0_RPTR) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 1u
    let cpWbOvOk = dev.CpFaulted && hasLog "GFX10 CP RPTR writeback address overflow"

    // 5. MEC HQD RPTR WB address 0xFFFF_FFFF_FFFF_FFFC emits explicit overflow log and faults.
    logs.Clear()
    let hRing = 0x280000UL
    mem.Write32(hRing, 0xFFFF1000u) // NOP
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| (2u <<< 8)) // ME=1, pipe=0, queue=2
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hRing >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hRing >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 9u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR) 0xFFFFFFFCu
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR_REPORT_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 1u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    let hqdWbOvOk = dev.HqdFaulted(1, 0, 2) && hasLog "MEC HQD 1.0.2 RPTR writeback address overflow"

    check "Navi22 W38 cold 3-arg, IH 32B align & 64-bit RPTR WB overflow lints"
        (coldOk && ihRptrMmioOk && ihRptrDbOk && ihWptrOk && sdmaWbOvOk && cpWbOvOk && hqdWbOvOk)
        $"cold={coldOk} ih=({ihRptrMmioOk},{ihRptrDbOk},{ihWptrOk}) sdmaWb={sdmaWbOvOk} cpWb={cpWbOvOk} hqdWb={hqdWbOvOk}"

let private testVegaW39Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let mutable failWritesAt = UInt64.MaxValue
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                if a = failWritesAt then false
                else (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    // --- 1. Gfx9: TcAtomic overflow/read/write fault lints + WRITE_DATA/COPY_DATA :overflow keys + clean path.
    let devG = AmdApu(opts, host, ManualClock())
    let gBuf = Array.zeroCreate<byte> 8
    let gw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(gBuf, 0, 4), v) |> ignore
        devG.BarWrite(5, uint64 dw * 4UL, gBuf, 4)
    let gClock = devG.Ctx.Clock :?> ManualClock
    let gSettle () = gClock.Advance 1_000_000L
    let gVram = AmdOptions.vramBase opts
    let gRing = gVram + 0x30000UL
    let gData = gVram + 0x34000UL
    let mcOfG (p: uint64) = Gmc9.FbMcBase + (p - gVram)
    let setupGfx () =
        logMsgs.Clear()
        failWritesAt <- UInt64.MaxValue
        devG.Reset()
        gw Gc.CP_ME_RAM_DATA 1u
        gw Gc.CP_PFP_UCODE_DATA 1u
        gw Gc.CP_MEC_ME1_UCODE_DATA 1u
        gw Gc.CP_RB0_CNTL 10u
        gw Gc.CP_RB0_BASE (uint32 (mcOfG gRing >>> 8))
        gw Gc.CP_RB0_BASE_HI (uint32 (mcOfG gRing >>> 40))
        gw Gc.CP_ME_CNTL 0u
    let runGfx (pkts: uint32[]) =
        pkts |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
        gw Gc.CP_RB0_WPTR (uint32 pkts.Length)
        gSettle ()

    // 1a. 64-bit ATOMIC_MEM overflow at 0xFFFF_FFFF_FFFF_FFFC -> tc_atomic_fault (:overflow), no VM fault latch.
    setupGfx ()
    runGfx [| 0xC0071E00u; 0x2Fu; 0xFFFFFFFCu; 0xFFFFFFFFu; 1u; 0u; 0u; 0u; 0u |]
    let gAtom64OvOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT tc_atomic_fault:" &&
        hasMsg "address overflow at 0xfffffffffffffffc" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1b. 32-bit ATOMIC_MEM overflow at 0xFFFF_FFFF_FFFF_FFFD -> tc_atomic_fault (:overflow), no VM fault latch.
    setupGfx ()
    runGfx [| 0xC0071E00u; 0x0Fu; 0xFFFFFFFDu; 0xFFFFFFFFu; 1u; 0u; 0u; 0u; 0u |]
    let gAtom32OvOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT tc_atomic_fault:" &&
        hasMsg "address overflow at 0xfffffffffffffffd" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1c. Unmapped ATOMIC_MEM read fault -> tc_atomic_fault (read fault).
    setupGfx ()
    runGfx [| 0xC0071E00u; 0x0Fu; 0x00001000u; 0x00F00000u; 1u; 0u; 0u; 0u; 0u |]
    let gAtomRdFaultOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT tc_atomic_fault:" &&
        hasMsg "TC atomic read fault"

    // 1d. Mapped ATOMIC_MEM write fault (host refuses DmaWrite) -> tc_atomic_fault (write fault).
    setupGfx ()
    let gdMc = mcOfG gData
    rawHost.W32(gData, 0x10u)
    failWritesAt <- gData
    runGfx [| 0xC0071E00u; 0x0Fu; uint32 gdMc; uint32 (gdMc >>> 32); 5u; 0u; 0u; 0u; 0u |]
    failWritesAt <- UInt64.MaxValue
    let gAtomWrFaultOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT tc_atomic_fault:" &&
        hasMsg "TC atomic write fault" &&
        rawHost.R32(gData) = 0x10u

    // 1e. WRITE_DATA 2-dword burst at 0xFFFF_FFFF_FFFF_FFFC -> :overflow key distinct from normal write fault.
    setupGfx ()
    runGfx [| 0xC0043700u; (2u <<< 8); 0xFFFFFFFCu; 0xFFFFFFFFu; 0x1111u; 0x2222u |]
    let gWdOvOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT cp_write_data_fault:" &&
        hasMsg "WRITE_DATA address overflow at 0xfffffffffffffffc" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u
    // Follow with normal unmapped WRITE_DATA on same queue (lint key gfx vs gfx:overflow).
    let wdNorm = [| 0xC0033700u; (2u <<< 8); 0x00001000u; 0x00F00000u; 0x3333u |]
    wdNorm |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (6 * 4 + i * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 (6 + wdNorm.Length))
    gSettle ()
    let gWdDistinctKeyOk = hasMsg "WRITE_DATA write fault at 0xf0000000001000"

    // 1f. COPY_DATA 64-bit read overflow at 0xFFFF_FFFF_FFFF_FFFC -> :read:overflow.
    setupGfx ()
    runGfx [| 0xC0044000u; 2u ||| (0u <<< 8) ||| (1u <<< 16); 0xFFFFFFFCu; 0xFFFFFFFFu; 0u; 0u |]
    let gCdRdOvOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT cp_copy_data_fault:" &&
        hasMsg "COPY_DATA read address overflow at 0xfffffffffffffffc" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1g. COPY_DATA 64-bit write overflow at 0xFFFF_FFFF_FFFF_FFFC -> :write:overflow.
    setupGfx ()
    runGfx [| 0xC0044000u; 5u ||| (2u <<< 8) ||| (1u <<< 16); 0x1234u; 0x5678u; 0xFFFFFFFCu; 0xFFFFFFFFu |]
    let gCdWrOvOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT cp_copy_data_fault:" &&
        hasMsg "COPY_DATA write address overflow at 0xfffffffffffffffc" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1h. Clean Gfx9 path (WRITE_DATA + ATOMIC_MEM + COPY_DATA + WAIT_REG_MEM) -> HWLINT 0 (+0 info).
    setupGfx ()
    let gLintBefore, gInfoBefore = devG.Lint.Count, devG.Lint.Infos
    rawHost.W32(gData, 0x20u)
    let gdLo, gdHi = uint32 gdMc, uint32 (gdMc >>> 32)
    runGfx [|
        0xC0043700u; (2u <<< 8); gdLo; gdHi; 0x10u; 0x0u                                       // WRITE_DATA 64-bit 0x10
        0xC0071E00u; 0x2Fu; gdLo; gdHi; 0x5u; 0x0u; 0u; 0u; 0u                                 // 64-bit ATOMIC ADD +5 -> 0x15
        0xC0044000u; 6u ||| (2u <<< 8) ||| (1u <<< 16); 0u; 0u; gdLo + 8u; gdHi                // COPY_DATA old (0x10)
        0xC0053C00u; (1u <<< 4) ||| 3u; gdLo; gdHi; 0x15u; 0xFFFFFFFFu; 0u                     // WAIT_REG_MEM == 0x15
    |]
    let gCleanOk =
        not devG.Gfx.GfxFaulted &&
        devG.Lint.Count = gLintBefore && devG.Lint.Infos = gInfoBefore && logMsgs.Count = 0 &&
        rawHost.R32(gData) = 0x15u && rawHost.R32(gData + 8UL) = 0x10u

    // --- 2. Sdma4: TcAtomic overflow lint + clean atomic path.
    let devS = AmdApu(opts, host, ManualClock())
    let sBuf = Array.zeroCreate<byte> 8
    let sw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(sBuf, 0, 4), v) |> ignore
        devS.BarWrite(5, uint64 dw * 4UL, sBuf, 4)
    let sClock = devS.Ctx.Clock :?> ManualClock
    let sSettle () = sClock.Advance 1_000_000L
    let sVram = AmdOptions.vramBase opts
    let sRing = sVram + 0x40000UL
    let sData = sVram + 0x44000UL
    let mcOfS (p: uint64) = Gmc9.FbMcBase + (p - sVram)
    let setupSdma () =
        logMsgs.Clear()
        failWritesAt <- UInt64.MaxValue
        devS.Reset()
        sw Sdma0.SDMA0_UCODE_DATA 1u
        sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (mcOfS sRing >>> 8))
        sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (mcOfS sRing >>> 40))
        sw Sdma0.SDMA0_F32_CNTL 0u
        sw Sdma0.SDMA0_GFX_RB_CNTL ((8u <<< 1) ||| 1u)
    // 2a. 64-bit SDMA ATOMIC overflow at 0xFFFF_FFFF_FFFF_FFFC.
    setupSdma ()
    let sAtomOv = [| (0x2Fu <<< 25) ||| 10u; 0xFFFFFFFCu; 0xFFFFFFFFu; 1u; 0u; 0u; 0u; 0u |]
    sAtomOv |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    sw Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sAtomOv.Length * 4))
    sSettle ()
    let sAtomOvOk =
        devS.Sdma.Faulted &&
        hasMsg "HWLINT tc_atomic_fault:" &&
        hasMsg "address overflow at 0xfffffffffffffffc" &&
        devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS] = 0u
    // 2b. Clean SDMA ATOMIC -> HWLINT 0 (+0 info).
    setupSdma ()
    let sLintBefore, sInfoBefore = devS.Lint.Count, devS.Lint.Infos
    let sdMc = mcOfS sData
    rawHost.W32(sData, 7u)
    let sAtomOkPkt = [| (0x0Fu <<< 25) ||| 10u; uint32 sdMc; uint32 (sdMc >>> 32); 3u; 0u; 0u; 0u; 0u |]
    sAtomOkPkt |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    sw Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sAtomOkPkt.Length * 4))
    sSettle ()
    let sCleanOk =
        not devS.Sdma.Faulted &&
        devS.Lint.Count = sLintBefore && devS.Lint.Infos = sInfoBefore && logMsgs.Count = 0 &&
        rawHost.R32(sData) = 10u

    // --- 3. Vcn1.encRun: multi-dword wraparound (clean, partial, overflow pre-check).
    let devV = AmdApu(opts, host, ManualClock())
    let vBuf = Array.zeroCreate<byte> 8
    let vw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(vBuf, 0, 4), v) |> ignore
        devV.BarWrite(5, uint64 dw * 4UL, vBuf, 4)
    let vClock = devV.Ctx.Clock :?> ManualClock
    let vSettle () = vClock.Advance 1_000_000L
    let vVram = AmdOptions.vramBase opts
    let vRingEnc = vVram + 0x20000UL
    let vFence = vVram + 0x22000UL
    let mcOfV (p: uint64) = Gmc9.FbMcBase + (p - vVram)
    let setupVcn () =
        logMsgs.Clear()
        failWritesAt <- UInt64.MaxValue
        devV.Lint.Reset()
        devV.Reset()
        devV.Vcn.Firmware.Load()
        vw Vcn.UVD_VCPU_CNTL 0x200u
        vw Vcn.UVD_SOFT_RESET 0u

    // 3a. Clean wrapping 4-dword fence command (cmd=3) at slots 14, 15, 0, 1 of a 16-dword ring.
    setupVcn ()
    let vfMc = mcOfV vFence
    rawHost.W32(vFence, 0u)
    rawHost.W32(vRingEnc + 14UL * 4UL, 3u)
    rawHost.W32(vRingEnc + 15UL * 4UL, uint32 vfMc)
    rawHost.W32(vRingEnc + 0UL * 4UL, uint32 (vfMc >>> 32))
    rawHost.W32(vRingEnc + 1UL * 4UL, 0xCAFEBABEu)
    vw Vcn.UVD_RB_BASE_LO (uint32 (mcOfV vRingEnc))
    vw Vcn.UVD_RB_BASE_HI (uint32 (mcOfV vRingEnc >>> 32))
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 14u
    vw Vcn.UVD_RB_WPTR 2u
    vSettle ()
    let vcnEncWrapCleanOk =
        devV.Lint.Count = 0 && devV.Lint.Infos = 0 &&
        devV.Vcn.Fences = 1L &&
        rawHost.R32(vFence) = 0xCAFEBABEu &&
        devV.Ctx.Regs.[Vcn.UVD_RB_RPTR] = 2u

    // 3b. Partial multi-dword wrapping command (avail=2 < len=4): holds rp=14, zero lints.
    setupVcn ()
    let vFencesBefore = devV.Vcn.Fences
    rawHost.W32(vRingEnc + 14UL * 4UL, 3u)
    rawHost.W32(vRingEnc + 15UL * 4UL, uint32 vfMc)
    vw Vcn.UVD_RB_BASE_LO (uint32 (mcOfV vRingEnc))
    vw Vcn.UVD_RB_BASE_HI (uint32 (mcOfV vRingEnc >>> 32))
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 14u
    vw Vcn.UVD_RB_WPTR 0u
    vSettle ()
    let vcnEncWrapPartialOk =
        devV.Lint.Count = 0 && devV.Lint.Infos = 0 &&
        devV.Vcn.Fences = vFencesBefore &&
        devV.Ctx.Regs.[Vcn.UVD_RB_RPTR] = 14u

    // 3c. Mid-command 64-bit overflow (baseA = 0xFFFF_FFFF_FFFF_FFF8, rp=0, wp=4):
    //     pre-check catches overflow before ReadBytes, emits :overflow lint, zero VM fault latch.
    setupVcn ()
    vw Vcn.UVD_RB_BASE_LO 0xFFFFFFF8u
    vw Vcn.UVD_RB_BASE_HI 0xFFFFFFFFu
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 0u
    vw Vcn.UVD_RB_WPTR 4u
    vSettle ()
    let vcnEncOvPrecheckOk =
        hasMsg "HWLINT vcn_enc_ring_fault:" &&
        hasMsg "ring address overflow at 0xfffffffffffffff8" &&
        devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS] = 0u &&
        devV.Ctx.Regs.[Vcn.UVD_RB_RPTR] = 0u

    // 3d. Wraparound overflow (baseA = 0xFFFF_FFFF_FFFF_FFD8, rp=8, wp=2, size=16):
    //     rp=8..9 valid (<2^64), rp=10 overflows -> caught before any ReadBytes, zero VM fault latch.
    setupVcn ()
    vw Vcn.UVD_RB_BASE_LO 0xFFFFFFD8u
    vw Vcn.UVD_RB_BASE_HI 0xFFFFFFFFu
    vw Vcn.UVD_RB_SIZE 16u
    vw Vcn.UVD_RB_RPTR 8u
    vw Vcn.UVD_RB_WPTR 2u
    vSettle ()
    let vcnEncWrapOvOk =
        hasMsg "HWLINT vcn_enc_ring_fault:" &&
        hasMsg "ring address overflow at 0xffffffffffffffd8" &&
        devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS] = 0u &&
        devV.Ctx.Regs.[Vcn.UVD_RB_RPTR] = 8u

    check (chipName + " Vega W39 TcAtomic fault/overflow, Gfx9/Sdma4 :overflow keys & VCN1 encRun wraparound")
        (gAtom64OvOk && gAtom32OvOk && gAtomRdFaultOk && gAtomWrFaultOk &&
         gWdOvOk && gWdDistinctKeyOk && gCdRdOvOk && gCdWrOvOk && gCleanOk &&
         sAtomOvOk && sCleanOk &&
         vcnEncWrapCleanOk && vcnEncWrapPartialOk && vcnEncOvPrecheckOk && vcnEncWrapOvOk)
        ($"gAtom=({gAtom64OvOk},{gAtom32OvOk},{gAtomRdFaultOk},{gAtomWrFaultOk}) " +
         $"gOv=({gWdOvOk},{gWdDistinctKeyOk},{gCdRdOvOk},{gCdWrOvOk}) gClean={gCleanOk} " +
         $"sdma=({sAtomOvOk},{sCleanOk}) vcn=({vcnEncWrapCleanOk},{vcnEncWrapPartialOk},{vcnEncOvPrecheckOk},{vcnEncWrapOvOk})")

let private testNavi22W39Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gcOff1 reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeDwords baseAddr (dws: uint32[]) =
        dws |> Array.iteri (fun i d -> mem.Write32(baseAddr + uint64 (i * 4), d))

    // 2. CP PACKET3_ATOMIC_MEM 32-bit overflow emits explicit address overflow log.
    let cRing = 0x240000UL
    let cData = 0x244000UL
    let runCp (pkts: uint32[]) =
        logs.Clear()
        writeDwords cRing pkts
        set (gcOff Navi22Regs.CP_RB0_CNTL) 9u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cRing >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cRing >>> 40))
        set (gcOff Navi22Regs.CP_RB0_RPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 pkts.Length)
    mem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)
    runCp [| pkt3 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; 0xFFFFFFFDu; 0xFFFFFFFFu; 5u; 0u; 0u; 0u; 0u |]
    let cpAtom32OvOk =
        dev.CpFaulted &&
        hasLog "GFX10 ATOMIC_MEM address overflow 0xfffffffffffffffd" &&
        mem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL
    // Clean CP ATOMIC_MEM.
    mem.Write32(cData, 10u)
    runCp [| pkt3 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; uint32 cData; uint32 (cData >>> 32); 7u; 0u; 0u; 0u; 0u |]
    let cpAtomCleanOk = not dev.CpFaulted && logs.Count = 0 && mem.Read32(cData) = 17u

    // 3. SDMA0 ATOMIC 32-bit and 64-bit overflows emit explicit address overflow logs.
    let sRing = 0x200000UL
    let sData = 0x204000UL
    let runSdma (pkts: uint32[]) =
        logs.Clear()
        writeDwords sRing pkts
        set (gcOff1 Navi22Regs.SDMA0_UCODE_DATA) 1u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) (8u <<< 1)
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
        set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 0u
        set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
        set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((8u <<< 1) ||| 1u)
        set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) (uint32 (pkts.Length * 4))
    runSdma [| (0x0Fu <<< 25) ||| 10u; 0xFFFFFFFDu; 0xFFFFFFFFu; 1u; 0u; 0u; 0u; 0u |]
    let sdmaAtom32OvOk =
        dev.SdmaFaulted 0 &&
        hasLog "SDMA0 ATOMIC address overflow 0xfffffffffffffffd" &&
        mem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL
    runSdma [| (0x2Fu <<< 25) ||| 10u; 0xFFFFFFFCu; 0xFFFFFFFFu; 1u; 0u; 0u; 0u; 0u |]
    let sdmaAtom64OvOk =
        dev.SdmaFaulted 0 &&
        hasLog "SDMA0 ATOMIC address overflow 0xfffffffffffffffc" &&
        mem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL
    // Clean SDMA ATOMIC.
    mem.Write32(sData, 3u)
    runSdma [| (0x0Fu <<< 25) ||| 10u; uint32 sData; uint32 (sData >>> 32); 4u; 0u; 0u; 0u; 0u |]
    let sdmaAtomCleanOk = not (dev.SdmaFaulted 0) && logs.Count = 0 && mem.Read32(sData) = 7u

    check "Navi22 W39 cold 3-arg & 32/64-bit ATOMIC address overflow logs"
        (coldOk && cpAtom32OvOk && cpAtomCleanOk && sdmaAtom32OvOk && sdmaAtom64OvOk && sdmaAtomCleanOk)
        $"cold={coldOk} cp=({cpAtom32OvOk},{cpAtomCleanOk}) sdma=({sdmaAtom32OvOk},{sdmaAtom64OvOk},{sdmaAtomCleanOk})"

let private testVegaW40Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    // Helper: program a flat 4 KiB GART table in VMID 0 on GFXHUB or MMHUB.
    let setupGart (writeReg: int -> uint32 -> unit) (isMm: bool) (ptPhys: uint64) (vaStartPage: uint64) (numPages: int) (entries: (int * uint64) list) =
        for i in 0 .. numPages - 1 do
            rawHost.W64(ptPhys + uint64 i * 8UL, 0UL)
        for idx, phys in entries do
            rawHost.W64(ptPhys + uint64 idx * 8UL, phys ||| 1UL)
        if isMm then
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptPhys >>> 12) <<< 12)
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptPhys >>> 32))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 (uint32 vaStartPage)
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 (uint32 (vaStartPage >>> 32))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 (uint32 (vaStartPage + uint64 (numPages - 1)))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 (uint32 ((vaStartPage + uint64 (numPages - 1)) >>> 32))
            writeReg Mmhub.VM_CONTEXT0_CNTL 1u
        else
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptPhys >>> 12) <<< 12)
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptPhys >>> 32))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 (uint32 vaStartPage)
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 (uint32 (vaStartPage >>> 32))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 (uint32 (vaStartPage + uint64 (numPages - 1)))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 (uint32 ((vaStartPage + uint64 (numPages - 1)) >>> 32))
            writeReg Gc.VM_CONTEXT0_CNTL 1u

    // --- 1. Gfx9: DMA_DATA/COND_IB/QUERY_STATUS/MAP_QUEUES :overflow keys distinct from normal faults + clean path.
    let devG = AmdApu(opts, host, ManualClock())
    let gBuf = Array.zeroCreate<byte> 8
    let gw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(gBuf, 0, 4), v) |> ignore
        devG.BarWrite(5, uint64 dw * 4UL, gBuf, 4)
    let gClock = devG.Ctx.Clock :?> ManualClock
    let gSettle () = gClock.Advance 1_000_000L
    let gVram = AmdOptions.vramBase opts
    let gRing = gVram + 0x30000UL
    let gData = gVram + 0x34000UL
    let gKiqRing = gVram + 0x38000UL
    let gMqd = gVram + 0x3C000UL
    let gPt = gVram + 0x40000UL
    let mcOfG (p: uint64) = Gmc9.FbMcBase + (p - gVram)
    let setupGfx () =
        logMsgs.Clear()
        devG.Lint.Reset()
        devG.Reset()
        gw Gc.CP_ME_RAM_DATA 1u
        gw Gc.CP_PFP_UCODE_DATA 1u
        gw Gc.CP_MEC_ME1_UCODE_DATA 1u
        gw Gc.CP_RB0_CNTL 10u
        gw Gc.CP_RB0_BASE (uint32 (mcOfG gRing >>> 8))
        gw Gc.CP_RB0_BASE_HI (uint32 (mcOfG gRing >>> 40))
        gw Gc.CP_ME_CNTL 0u
    let runGfx (pkts: uint32[]) =
        pkts |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
        gw Gc.CP_RB0_WPTR (uint32 pkts.Length)
        gSettle ()

    // 1a. DMA_DATA overflow (:overflow key) followed by normal DMA_DATA read fault (q.Name key) on same queue.
    setupGfx ()
    let l1a = devG.Lint.Count
    let dmaOv = [| 0xC0055000u; 0u; 0xFFFFFFFCu; 0xFFFFFFFFu; uint32 (mcOfG gData); uint32 (mcOfG gData >>> 32); 8u |]
    let dmaRd = [| 0xC0055000u; 0u; 0x00001000u; 0x00F00000u; uint32 (mcOfG gData); uint32 (mcOfG gData >>> 32); 8u |]
    runGfx dmaOv
    dmaRd |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 ((dmaOv.Length + i) * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 (dmaOv.Length + dmaRd.Length))
    gSettle ()
    let gDmaDistinctOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA address overflow src=0xfffffffffffffffc" &&
        hasMsg "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA read fault at 0xf0000000001000" &&
        devG.Lint.Count - l1a = 2

    // 1b. COND_IB overflow (:overflow key) followed by normal COND_IB read fault (q.Name key).
    setupGfx ()
    let l1b = devG.Lint.Count
    let condIbOv =
        [| 0xC00C3F00u; 1u ||| (3u <<< 8); 0xFFFFFFFCu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    let condIbRd =
        [| 0xC00C3F00u; 1u ||| (3u <<< 8); 0x00001000u; 0x00F00000u; 0xFFFFFFFFu; 0xFFFFFFFFu; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    runGfx condIbOv
    condIbRd |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 ((condIbOv.Length + i) * 4), d))
    gw Gc.CP_RB0_WPTR (uint32 (condIbOv.Length + condIbRd.Length))
    gSettle ()
    let gCondIbDistinctOk =
        devG.Gfx.GfxFaulted &&
        hasMsg "HWLINT cp_cond_ib_fault: CP gfx: COND_IB address overflow at 0xfffffffffffffffc" &&
        hasMsg "HWLINT cp_cond_ib_fault: CP gfx: COND_IB read fault at 0xf0000000001000" &&
        devG.Lint.Count - l1b = 2

    // Verify COND_IB overflow alone leaves VM_L2_PROTECTION_FAULT_STATUS clear.
    setupGfx ()
    runGfx condIbOv
    let gCondIbNoVmFaultOk = devG.Gfx.GfxFaulted && devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1c. KIQ QUERY_STATUS overflow (:overflow key) followed by normal write fault (q.Name key),
    //     plus MAP_QUEUES wptrAddr overflow (:overflow key) with zero VM fault latch.
    setupGfx ()
    let l1c = devG.Lint.Count
    let qsOv = [| 0xC005A400u; 0u; 0u; 0xFFFFFFFCu; 0xFFFFFFFFu; 0x1111u; 0x2222u |]
    let qsWr = [| 0xC005A400u; 0u; 0u; 0x00001000u; 0x00F00000u; 0x1111u; 0x2222u |]
    let kiqPkts = Array.append qsOv qsWr
    kiqPkts |> Array.iteri (fun i d -> rawHost.W32(gKiqRing + uint64 (i * 4), d))
    gw Gc.GRBM_GFX_CNTL (1u <<< 2) // ME=1, pipe=0, queue=0
    gw Gc.RLC_CP_SCHEDULERS (1u <<< 5)
    gw Gc.CP_HQD_PQ_BASE (uint32 (mcOfG gKiqRing >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOfG gKiqRing >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u
    gw Gc.CP_HQD_PQ_RPTR 0u
    gw Gc.CP_HQD_PQ_WPTR_LO (uint32 kiqPkts.Length)
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gQsDistinctOk =
        devG.Gfx.HqdFaulted(1, 0, 0) &&
        hasMsg "HWLINT cp_query_status_fault: CP comp_1.0.0: QUERY_STATUS address overflow at 0xfffffffffffffffc" &&
        hasMsg "HWLINT cp_query_status_fault: CP comp_1.0.0: QUERY_STATUS write fault at 0xf0000000001000" &&
        devG.Lint.Count - l1c = 2

    setupGfx ()
    // Valid MQD for queue 1.0.1 with wptrAddr = 0xFFFF_FFFF_FFFF_FFFC.
    Array.Clear(rawHost.Ram, int gMqd, 256 * 4)
    rawHost.W32(gMqd + uint64 ((128 + (Gc.CP_HQD_PQ_WPTR_LO - Gc.CP_MQD_BASE_ADDR)) * 4), 0x12u)
    let mapWptrOv = [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 13); 0x351u <<< 2; uint32 (mcOfG gMqd); uint32 (mcOfG gMqd >>> 32); 0xFFFFFFFCu; 0xFFFFFFFFu |]
    mapWptrOv |> Array.iteri (fun i d -> rawHost.W32(gKiqRing + uint64 (i * 4), d))
    gw Gc.GRBM_GFX_CNTL (1u <<< 2)
    gw Gc.RLC_CP_SCHEDULERS (1u <<< 5)
    gw Gc.CP_HQD_PQ_BASE (uint32 (mcOfG gKiqRing >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (mcOfG gKiqRing >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u
    gw Gc.CP_HQD_PQ_RPTR 0u
    gw Gc.CP_HQD_PQ_WPTR_LO (uint32 mapWptrOv.Length)
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gMapWptrOvOk =
        devG.Gfx.HqdFaulted(1, 0, 1) &&
        hasMsg "HWLINT kiq_wptr_fault: KIQ: wptr address overflow at 0xfffffffffffffffc" &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u

    // 1d. Clean Gfx9 DMA_DATA + COND_IB -> HWLINT 0 (+0 info).
    setupGfx ()
    let l1d, i1d = devG.Lint.Count, devG.Lint.Infos
    let gdMc = mcOfG gData
    rawHost.W32(gData, 0xA5A5_5A5Au)
    rawHost.W64(gData + 0x10UL, 0x55UL)
    let gdDst = gdMc + 0x20UL
    let gCleanPkts = [|
        0xC0055000u; 0u; uint32 gdMc; uint32 (gdMc >>> 32); uint32 gdDst; uint32 (gdDst >>> 32); 4u
        0xC00C3F00u; 1u ||| (3u <<< 8); uint32 (gdMc + 0x10UL); uint32 ((gdMc + 0x10UL) >>> 32); 0xFFu; 0u; 0x99u; 0u; 0u; 0u; 0u; 0u; 0u; 0u
    |]
    runGfx gCleanPkts
    let gCleanOk =
        not devG.Gfx.GfxFaulted &&
        devG.Lint.Count = l1d && devG.Lint.Infos = i1d &&
        rawHost.R32(gData + 0x20UL) = 0xA5A5_5A5Au

    // 1e. Gfx9 wrapped ring fetch (HQD 1.0.0): first half faults AND wrapped page 0 is also unmapped -> MORE_FAULTS stays 0.
    setupGfx ()
    let gVaStart = 0x0010_0000UL // page 0x100
    // Use both pages unmapped so firstOk fails AND wrap page would also fail if not short-circuited.
    setupGart gw false gPt (gVaStart >>> 12) 2 []
    gw Gc.GRBM_GFX_CNTL (1u <<< 2) // ME=1, pipe=0, queue=0
    gw Gc.CP_HQD_PQ_BASE (uint32 (gVaStart >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (gVaStart >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u // 2048 dw (8 KiB = 2 pages)
    gw Gc.CP_HQD_PQ_RPTR 2044u
    gw Gc.CP_HQD_PQ_WPTR_LO 4u
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gFs = devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS]
    let gFa = devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let gWrapShortCircuitOk =
        devG.Gfx.HqdFaulted(1, 0, 0) &&
        (gFs &&& 1u) = 0u && // MORE_FAULTS = 0
        ((gFs >>> 8) &&& 1u) = 1u &&
        ((gFs >>> 18) &&& 1u) = 0u && // read
        ((gFs >>> 20) &&& 0xFu) = 0u && // vmid 0
        gFa = uint32 ((gVaStart + 0x1000UL) >>> 12)

    // --- 2. Sdma4 wrapped ring fetch: first half faults AND wrapped page 0 is also unmapped -> MORE_FAULTS stays 0.
    let devS = AmdApu(opts, host, ManualClock())
    let sBuf = Array.zeroCreate<byte> 8
    let sw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(sBuf, 0, 4), v) |> ignore
        devS.BarWrite(5, uint64 dw * 4UL, sBuf, 4)
    let sClock = devS.Ctx.Clock :?> ManualClock
    let sSettle () = sClock.Advance 1_000_000L
    let sVram = AmdOptions.vramBase opts
    let sPt = sVram + 0x48000UL
    let sVaStart = 0x0020_0000UL
    logMsgs.Clear()
    devS.Lint.Reset()
    devS.Reset()
    setupGart sw true sPt (sVaStart >>> 12) 2 [] // both pages unmapped
    sw Sdma0.SDMA0_UCODE_DATA 1u
    sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (sVaStart >>> 8))
    sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (sVaStart >>> 40))
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
    sw Sdma0.SDMA0_GFX_RB_RPTR (2044u * 4u)
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((11u <<< 1) ||| 1u) // 8192 B = 2048 dw = 2 pages
    sw Sdma0.SDMA0_GFX_RB_WPTR (4u * 4u)
    sSettle ()
    let sFs = devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let sFa = devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let sWrapShortCircuitOk =
        (sFs &&& 1u) = 0u && // MORE_FAULTS = 0
        ((sFs >>> 8) &&& 1u) = 1u &&
        ((sFs >>> 18) &&& 1u) = 0u && // read
        ((sFs >>> 20) &&& 0xFu) = 0u && // vmid 0
        sFa = uint32 ((sVaStart + 0x1000UL) >>> 12) &&
        hasMsg "HWLINT sdma_ring_fault:"

    // --- 3. Vcn1: encRun partial wrapped read fault, decRun/jpegRun wrapped hole rollback & short-circuit, ibVmid fault, clean path.
    let devV = AmdApu(opts, host, ManualClock())
    let vBuf = Array.zeroCreate<byte> 8
    let vw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(vBuf, 0, 4), v) |> ignore
        devV.BarWrite(5, uint64 dw * 4UL, vBuf, 4)
    let vClock = devV.Ctx.Clock :?> ManualClock
    let vSettle () = vClock.Advance 1_000_000L
    let vVram = AmdOptions.vramBase opts
    let vPt = vVram + 0x50000UL
    let vP1 = vVram + 0x51000UL
    let vFence = vVram + 0x52000UL
    let vVaStart = 0x0030_0000UL
    let mcOfV (p: uint64) = Gmc9.FbMcBase + (p - vVram)
    let setupVcn () =
        logMsgs.Clear()
        devV.Lint.Reset()
        devV.Reset()
        devV.Vcn.Firmware.Load()
        vw Vcn.UVD_VCPU_CNTL 0x200u
        vw Vcn.UVD_SOFT_RESET 0u

    // 3a. encRun partial wrapped read fault: page 1 mapped (NOP at 2046, cmd=3 fence at 2047), page 0 hole.
    //     NOP advances rp 2046 -> 2047, then fence wraps into page 0 hole -> rp stays 2047, fences=0, MMHUB vmid=0 rw=0 MORE_FAULTS=0.
    setupVcn ()
    setupGart vw true vPt (vVaStart >>> 12) 2 [ (1, vP1) ]
    rawHost.W32(vP1 + 0xFF8UL, 0u) // slot 2046: NOP (len=1)
    rawHost.W32(vP1 + 0xFFCUL, 3u) // slot 2047: FENCE (len=4), args wrap to 0, 1, 2 (hole)
    vw Vcn.UVD_RB_BASE_LO (uint32 vVaStart)
    vw Vcn.UVD_RB_BASE_HI (uint32 (vVaStart >>> 32))
    vw Vcn.UVD_RB_SIZE 2048u
    vw Vcn.UVD_RB_RPTR 2046u
    vw Vcn.UVD_RB_WPTR 3u
    vSettle ()
    let vEncFs = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let vEncFa = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let vEncPartialWrapFaultOk =
        devV.Ctx.Regs.[Vcn.UVD_RB_RPTR] = 2047u &&
        devV.Vcn.Fences = 0L &&
        (vEncFs &&& 1u) = 0u &&
        ((vEncFs >>> 8) &&& 1u) = 1u &&
        ((vEncFs >>> 18) &&& 1u) = 0u && // read
        ((vEncFs >>> 20) &&& 0xFu) = 0u && // vmid 0
        vEncFa = uint32 (vVaStart >>> 12) &&
        hasMsg "HWLINT vcn_enc_ring_fault: VCN enc0: ring read fault at 0x300000"

    // 3b. decRun wrapped ring fetch: first half faults AND wrapped page 0 is also unmapped -> rp clean, MORE_FAULTS=0.
    setupVcn ()
    setupGart vw true vPt (vVaStart >>> 12) 2 []
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 vVaStart)
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (vVaStart >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 13u // 8192 B = 2048 dw = 2 pages
    vw Vcn.UVD_RBC_RB_RPTR 2044u
    vw Vcn.UVD_RBC_RB_WPTR 4u
    vSettle ()
    let vDecFs1 = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let vDecFa1 = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let vDecFirstFaultOk =
        devV.Ctx.Regs.[Vcn.UVD_RBC_RB_RPTR] = 2044u &&
        (vDecFs1 &&& 1u) = 0u && // MORE_FAULTS = 0
        ((vDecFs1 >>> 8) &&& 1u) = 1u &&
        ((vDecFs1 >>> 18) &&& 1u) = 0u &&
        ((vDecFs1 >>> 20) &&& 0xFu) = 0u &&
        vDecFa1 = uint32 ((vVaStart + 0x1000UL) >>> 12)

    // 3c. decRun wrapped ring fetch: first half mapped, wrapped page 0 hole -> rp clean, exact wrapped fault addr.
    setupVcn ()
    setupGart vw true vPt (vVaStart >>> 12) 2 [ (1, vP1) ]
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 vVaStart)
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (vVaStart >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 13u
    vw Vcn.UVD_RBC_RB_RPTR 2044u
    vw Vcn.UVD_RBC_RB_WPTR 4u
    vSettle ()
    let vDecFs2 = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let vDecFa2 = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let vDecWrapFaultOk =
        devV.Ctx.Regs.[Vcn.UVD_RBC_RB_RPTR] = 2044u &&
        (vDecFs2 &&& 1u) = 0u &&
        ((vDecFs2 >>> 8) &&& 1u) = 1u &&
        ((vDecFs2 >>> 18) &&& 1u) = 0u &&
        ((vDecFs2 >>> 20) &&& 0xFu) = 0u &&
        vDecFa2 = uint32 (vVaStart >>> 12)

    // 3d. decRun IB read fault with non-zero ibVmid=3 -> MMHUB latches exact vmid=3 and lint reports vmid 3.
    setupVcn ()
    let vfMc = mcOfV vFence
    let decRing = vVram + 0x54000UL
    let ibVmid3Va = 0x0040_0000UL
    let pkt0 reg (v: uint32) = [| uint32 reg; v |]
    let decIbPkts =
        Array.concat [|
            pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_LOW (uint32 ibVmid3Va)
            pkt0 Vcn.UVD_LMI_RBC_IB_64BIT_BAR_HIGH (uint32 (ibVmid3Va >>> 32))
            pkt0 Vcn.UVD_LMI_RBC_IB_VMID 3u
            pkt0 Vcn.UVD_RBC_IB_SIZE 4u
        |]
    decIbPkts |> Array.iteri (fun i d -> rawHost.W32(decRing + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 (mcOfV decRing))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV decRing >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 10u
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR (uint32 decIbPkts.Length)
    vSettle ()
    let vIbFs = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let vIbVmidOk =
        ((vIbFs >>> 8) &&& 1u) = 1u &&
        ((vIbFs >>> 18) &&& 1u) = 0u &&
        ((vIbFs >>> 20) &&& 0xFu) = 3u && // exact ibVmid 3
        hasMsg "HWLINT vcn_ib_fault: VCN dec: IB read fault" &&
        hasMsg "(4 dw, vmid 3)"

    // 3e. Clean Vcn1 decRun + vcpuCmd fence -> HWLINT 0 (+0 info).
    setupVcn ()
    let l3e, i3e = devV.Lint.Count, devV.Lint.Infos
    rawHost.W32(vFence, 0u)
    let decCleanPkts =
        Array.concat [|
            pkt0 Vcn.UVD_GPCOM_VCPU_DATA0 (uint32 vfMc)
            pkt0 Vcn.UVD_GPCOM_VCPU_DATA1 (uint32 (vfMc >>> 32))
            pkt0 Vcn.UVD_CONTEXT_ID 0x1357_2468u
            pkt0 Vcn.UVD_GPCOM_VCPU_CMD 0u
        |]
    decCleanPkts |> Array.iteri (fun i d -> rawHost.W32(decRing + uint64 (i * 4), d))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 (mcOfV decRing))
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (mcOfV decRing >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 10u
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR (uint32 decCleanPkts.Length)
    vSettle ()
    let vCleanOk =
        devV.Lint.Count = l3e && devV.Lint.Infos = i3e &&
        devV.Vcn.Fences = 1L &&
        rawHost.R32(vFence) = 0x1357_2468u

    // 3f. jpegRun wrapped ring fetch: first half faults AND wrapped page 0 is also unmapped -> jpegRptr clean, MORE_FAULTS=0.
    setupVcn ()
    setupGart vw true vPt (vVaStart >>> 12) 2 []
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 vVaStart)
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (vVaStart >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 1020u
    vw Vcn.UVD_JRBC_RB_WPTR 4u
    vSettle ()
    let vJpegFs = devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let vJpegShortCircuitOk =
        devV.Ctx.Regs.[Vcn.UVD_JRBC_RB_RPTR] = 1020u &&
        (vJpegFs &&& 1u) = 0u && // MORE_FAULTS = 0
        ((vJpegFs >>> 8) &&& 1u) = 1u &&
        ((vJpegFs >>> 18) &&& 1u) = 0u &&
        ((vJpegFs >>> 20) &&& 0xFu) = 0u &&
        hasMsg "HWLINT vcn_jpeg_ring_fault:"

    check (chipName + " Vega W40 :overflow keys, wrapped ring fault short-circuit & VCN1 rollback/VMID")
        (gDmaDistinctOk && gCondIbDistinctOk && gCondIbNoVmFaultOk && gQsDistinctOk && gMapWptrOvOk &&
         gCleanOk && gWrapShortCircuitOk && sWrapShortCircuitOk &&
         vEncPartialWrapFaultOk && vDecFirstFaultOk && vDecWrapFaultOk && vIbVmidOk && vCleanOk && vJpegShortCircuitOk)
        ($"gfx=({gDmaDistinctOk},{gCondIbDistinctOk},{gCondIbNoVmFaultOk},{gQsDistinctOk},{gMapWptrOvOk},{gCleanOk},{gWrapShortCircuitOk}) " +
         $"sdma={sWrapShortCircuitOk} " +
         $"vcn=({vEncPartialWrapFaultOk},{vDecFirstFaultOk},{vDecWrapFaultOk},{vIbVmidOk},{vCleanOk},{vJpegShortCircuitOk})")

let private testNavi22W40Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeDwords baseAddr (dws: uint32[]) =
        dws |> Array.iteri (fun i d -> mem.Write32(baseAddr + uint64 (i * 4), d))

    let cRing = 0x240000UL
    let cData = 0x244000UL
    let runCp (pkts: uint32[]) =
        logs.Clear()
        writeDwords cRing pkts
        set (gcOff Navi22Regs.CP_RB0_CNTL) 9u
        set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cRing >>> 8))
        set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cRing >>> 40))
        set (gcOff Navi22Regs.CP_RB0_RPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR_HI) 0u
        set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
        set (gcOff Navi22Regs.CP_ME_CNTL) 0u
        set (gcOff Navi22Regs.CP_RB0_WPTR) (uint32 pkts.Length)

    // 2. COND_INDIRECT_BUFFER 64-bit address overflow emits explicit overflow log and leaves 0UL intact.
    mem.Write64(0UL, 0xDEAD_BEEF_CAFE_BABEUL)
    runCp [| pkt3 Navi22Regs.PACKET3_INDIRECT_BUFFER 12; 1u ||| (3u <<< 8); 0xFFFFFFFCu; 0xFFFFFFFFu; 0xFFu; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    let condIbOvOk =
        dev.CpFaulted &&
        hasLog "GFX10 COND_INDIRECT_BUFFER address overflow 0xfffffffffffffffc" &&
        mem.Read64(0UL) = 0xDEAD_BEEF_CAFE_BABEUL

    // 3. Clean COND_INDIRECT_BUFFER (branch not taken, mode=1) -> zero logs, !CpFaulted.
    mem.Write64(cData, 0x42UL)
    runCp [| pkt3 Navi22Regs.PACKET3_INDIRECT_BUFFER 12; 1u ||| (3u <<< 8); uint32 cData; uint32 (cData >>> 32); 0xFFu; 0u; 0x99u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    let condIbCleanOk = not dev.CpFaulted && logs.Count = 0

    check "Navi22 W40 cold 3-arg & COND_INDIRECT_BUFFER address overflow log"
        (coldOk && condIbOvOk && condIbCleanOk)
        $"cold={coldOk} ov={condIbOvOk} clean={condIbCleanOk}"

let private testVegaW41Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    let setupGart (writeReg: int -> uint32 -> unit) (isMm: bool) (ptPhys: uint64) (vaStartPage: uint64) (numPages: int) (entries: (int * uint64) list) =
        for i in 0 .. numPages - 1 do
            rawHost.W64(ptPhys + uint64 i * 8UL, 0UL)
        for idx, phys in entries do
            rawHost.W64(ptPhys + uint64 idx * 8UL, phys ||| 1UL)
        if isMm then
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptPhys >>> 12) <<< 12)
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptPhys >>> 32))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 (uint32 vaStartPage)
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 (uint32 (vaStartPage >>> 32))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 (uint32 (vaStartPage + uint64 (numPages - 1)))
            writeReg Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 (uint32 ((vaStartPage + uint64 (numPages - 1)) >>> 32))
            writeReg Mmhub.VM_CONTEXT0_CNTL 1u
        else
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptPhys >>> 12) <<< 12)
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptPhys >>> 32))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 (uint32 vaStartPage)
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 (uint32 (vaStartPage >>> 32))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 (uint32 (vaStartPage + uint64 (numPages - 1)))
            writeReg Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 (uint32 ((vaStartPage + uint64 (numPages - 1)) >>> 32))
            writeReg Gc.VM_CONTEXT0_CNTL 1u

    let setupFlatVm (writeReg: int -> uint32 -> unit) (isMm: bool) (vmid: int) (ptPhys: uint64) (vaStartPage: uint64) (numPages: int) (entries: (int * uint64) list) =
        for i in 0 .. numPages - 1 do
            rawHost.W64(ptPhys + uint64 i * 8UL, 0UL)
        for idx, phys in entries do
            rawHost.W64(ptPhys + uint64 idx * 8UL, phys ||| 1UL)
        let baseLo = (if isMm then Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 else Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32) + 2 * vmid
        let startLo = (if isMm then Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 else Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32) + 2 * vmid
        let endLo = (if isMm then Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 else Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32) + 2 * vmid
        let cntl = (if isMm then Mmhub.VM_CONTEXT0_CNTL else Gc.VM_CONTEXT0_CNTL) + vmid
        writeReg baseLo (uint32 (ptPhys >>> 12) <<< 12)
        writeReg (baseLo + 1) (uint32 (ptPhys >>> 32))
        writeReg startLo (uint32 vaStartPage)
        writeReg (startLo + 1) (uint32 (vaStartPage >>> 32))
        writeReg endLo (uint32 (vaStartPage + uint64 (numPages - 1)))
        writeReg (endLo + 1) (uint32 ((vaStartPage + uint64 (numPages - 1)) >>> 32))
        writeReg cntl 1u

    // --- 1. Gfx9 WrappedRing.fetch: clean wrapped execution, non-zero VMID short-circuit, overflow pre-check.
    let devG = AmdApu(opts, host, ManualClock())
    let gBuf = Array.zeroCreate<byte> 8
    let gw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(gBuf, 0, 4), v) |> ignore
        devG.BarWrite(5, uint64 dw * 4UL, gBuf, 4)
    let gClock = devG.Ctx.Clock :?> ManualClock
    let gSettle () = gClock.Advance 1_000_000L
    let gVram = AmdOptions.vramBase opts
    let gP0 = gVram + 0x30000UL
    let gP1 = gVram + 0x31000UL
    let gData = gVram + 0x32000UL
    let gPt = gVram + 0x34000UL
    let gVa = 0x0010_0000UL
    let mcOfG (p: uint64) = Gmc9.FbMcBase + (p - gVram)
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let setupGfx () =
        logMsgs.Clear()
        devG.Lint.Reset()
        devG.Reset()
        gw Gc.CP_ME_RAM_DATA 1u
        gw Gc.CP_PFP_UCODE_DATA 1u
        gw Gc.CP_MEC_ME1_UCODE_DATA 1u

    // 1a. Clean wrapped WRITE_DATA on HQD 1.0.0 spanning tail of page 1 (2 dw) + head of page 0 (3 dw) -> HWLINT 0 (+0 info).
    setupGfx ()
    let gL0, gI0 = devG.Lint.Count, devG.Lint.Infos
    setupGart gw false gPt (gVa >>> 12) 2 [ (0, gP0); (1, gP1) ]
    rawHost.W32(gData, 0u)
    let gDstMc = mcOfG gData
    let gPkt = [| pkt3 0x37u 3; (5u <<< 8); uint32 gDstMc; uint32 (gDstMc >>> 32); 0x4142_4344u |]
    rawHost.W32(gP1 + 0xFF8UL, gPkt.[0])
    rawHost.W32(gP1 + 0xFFCUL, gPkt.[1])
    rawHost.W32(gP0 + 0x000UL, gPkt.[2])
    rawHost.W32(gP0 + 0x004UL, gPkt.[3])
    rawHost.W32(gP0 + 0x008UL, gPkt.[4])
    gw Gc.GRBM_GFX_CNTL (1u <<< 2)
    gw Gc.CP_HQD_VMID 0u
    gw Gc.CP_HQD_PQ_BASE (uint32 (gVa >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (gVa >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u // 2048 dw (8 KiB = 2 pages)
    gw Gc.CP_HQD_PQ_RPTR 2046u
    gw Gc.CP_HQD_PQ_WPTR_LO 3u
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gWrapCleanOk =
        not (devG.Gfx.HqdFaulted(1, 0, 0)) &&
        devG.Lint.Count = gL0 && devG.Lint.Infos = gI0 &&
        rawHost.R32(gData) = 0x4142_4344u

    // 1b. Non-zero VMID=2 wrapped ring fetch where both pages fault -> VMID 2, MORE_FAULTS=0, first segment fault addr.
    setupGfx ()
    setupFlatVm gw false 2 gPt (gVa >>> 12) 2 []
    gw Gc.GRBM_GFX_CNTL (1u <<< 2)
    gw Gc.CP_HQD_VMID 2u
    gw Gc.CP_HQD_PQ_BASE (uint32 (gVa >>> 8))
    gw Gc.CP_HQD_PQ_BASE_HI (uint32 (gVa >>> 40))
    gw Gc.CP_HQD_PQ_CONTROL 10u
    gw Gc.CP_HQD_PQ_RPTR 2044u
    gw Gc.CP_HQD_PQ_WPTR_LO 4u
    gw Gc.CP_HQD_PQ_WPTR_HI 0u
    gw Gc.CP_MEC_CNTL 0u
    gw Gc.CP_HQD_ACTIVE 1u
    gSettle ()
    let gFs2 = devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS]
    let gFa2 = devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let gVmidShortCircuitOk =
        devG.Gfx.HqdFaulted(1, 0, 0) &&
        (gFs2 &&& 1u) = 0u &&
        ((gFs2 >>> 8) &&& 1u) = 1u &&
        ((gFs2 >>> 18) &&& 1u) = 0u &&
        ((gFs2 >>> 20) &&& 0xFu) = 2u &&
        gFa2 = uint32 ((gVa + 0x1000UL) >>> 12) &&
        hasMsg "HWLINT cp_ring_fault:"

    // 1c. Overflow pre-check on Gfx9 ring (65 dw = 260 B from 0xffffffffffffff00 overflows uint64) -> overflow lint, zero VM fault latched.
    setupGfx ()
    let gOvBase = 0xFFFFFFFFFFFFFF00UL
    gw Gc.CP_RB0_CNTL 8u // 512 dw
    gw Gc.CP_RB0_BASE (uint32 (gOvBase >>> 8))
    gw Gc.CP_RB0_BASE_HI (uint32 (gOvBase >>> 40))
    gw Gc.CP_RB0_RPTR 0u
    gw Gc.CP_ME_CNTL 0u
    gw Gc.CP_RB0_WPTR 65u
    gSettle ()
    let gOvOk =
        devG.Gfx.GfxFaulted &&
        devG.Ctx.Regs.[Gc.VM_L2_PROTECTION_FAULT_STATUS] = 0u &&
        hasMsg "HWLINT cp_ring_fault: CP gfx: ring address overflow at 0xffffffffffffff00"

    // --- 2. Sdma4 WrappedRing.fetch: clean wrapped execution, non-zero VMID short-circuit, overflow pre-check.
    let devS = AmdApu(opts, host, ManualClock())
    let sBuf = Array.zeroCreate<byte> 8
    let sw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(sBuf, 0, 4), v) |> ignore
        devS.BarWrite(5, uint64 dw * 4UL, sBuf, 4)
    let sClock = devS.Ctx.Clock :?> ManualClock
    let sSettle () = sClock.Advance 1_000_000L
    let sVram = AmdOptions.vramBase opts
    let sP0 = sVram + 0x38000UL
    let sP1 = sVram + 0x39000UL
    let sData = sVram + 0x3A000UL
    let sPt = sVram + 0x3C000UL
    let sVa = 0x0020_0000UL
    let mcOfS (p: uint64) = Gmc9.FbMcBase + (p - sVram)
    let setupSdma () =
        logMsgs.Clear()
        devS.Lint.Reset()
        devS.Reset()
        sw Sdma0.SDMA0_UCODE_DATA 1u

    // 2a. Clean wrapped SDMA FENCE (4 dw: 2 tail + 2 head) -> HWLINT 0 (+0 info).
    setupSdma ()
    let sL0, sI0 = devS.Lint.Count, devS.Lint.Infos
    setupGart sw true sPt (sVa >>> 12) 2 [ (0, sP0); (1, sP1) ]
    rawHost.W32(sData, 0u)
    let sDstMc = mcOfS sData
    rawHost.W32(sP1 + 0xFF8UL, 5u) // SDMA_OP_FENCE
    rawHost.W32(sP1 + 0xFFCUL, uint32 sDstMc)
    rawHost.W32(sP0 + 0x000UL, uint32 (sDstMc >>> 32))
    rawHost.W32(sP0 + 0x004UL, 0xBEEF_4141u)
    sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (sVa >>> 8))
    sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (sVa >>> 40))
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
    sw Sdma0.SDMA0_GFX_RB_RPTR (2046u * 4u)
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((11u <<< 1) ||| 1u) // 8192 B = 2048 dw
    sw Sdma0.SDMA0_GFX_RB_WPTR (2u * 4u)
    sSettle ()
    let sWrapCleanOk =
        not devS.Sdma.Faulted &&
        devS.Lint.Count = sL0 && devS.Lint.Infos = sI0 &&
        rawHost.R32(sData) = 0xBEEF_4141u

    // 2b. Non-zero VMID=3 wrapped fetch fault -> VMID 3, MORE_FAULTS=0, first segment fault addr.
    setupSdma ()
    setupFlatVm sw true 3 sPt (sVa >>> 12) 2 []
    sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (sVa >>> 8))
    sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (sVa >>> 40))
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
    sw Sdma0.SDMA0_GFX_RB_RPTR (2044u * 4u)
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((11u <<< 1) ||| (3u <<< 24) ||| 1u)
    sw Sdma0.SDMA0_GFX_RB_WPTR (4u * 4u)
    sSettle ()
    let sFs3 = devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let sFa3 = devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let sVmidShortCircuitOk =
        (sFs3 &&& 1u) = 0u &&
        ((sFs3 >>> 8) &&& 1u) = 1u &&
        ((sFs3 >>> 18) &&& 1u) = 0u &&
        ((sFs3 >>> 20) &&& 0xFu) = 3u &&
        sFa3 = uint32 ((sVa + 0x1000UL) >>> 12) &&
        hasMsg "HWLINT sdma_ring_fault:"

    // 2c. Overflow pre-check on Sdma4 ring (260 B from 0xffffffffffffff00 overflows uint64) -> overflow lint, zero VM fault latched.
    setupSdma ()
    let sOvBase = 0xFFFFFFFFFFFFFF00UL
    sw Sdma0.SDMA0_GFX_RB_BASE (uint32 (sOvBase >>> 8))
    sw Sdma0.SDMA0_GFX_RB_BASE_HI (uint32 (sOvBase >>> 40))
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
    sw Sdma0.SDMA0_GFX_RB_RPTR 0u
    sw Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
    sw Sdma0.SDMA0_F32_CNTL 0u
    sw Sdma0.SDMA0_GFX_RB_CNTL ((7u <<< 1) ||| 1u) // 512 B
    sw Sdma0.SDMA0_GFX_RB_WPTR 260u
    sSettle ()
    let sOvOk =
        devS.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS] = 0u &&
        hasMsg "HWLINT sdma_ring_fault: SDMA0: ring address overflow at 0xffffffffffffff00"

    // --- 3. Vcn1 WrappedRing.fetch (decRun/jpegRun) + WrappedRing.hasOverflow (encRun).
    let devV = AmdApu(opts, host, ManualClock())
    let vBuf = Array.zeroCreate<byte> 8
    let vw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(vBuf, 0, 4), v) |> ignore
        devV.BarWrite(5, uint64 dw * 4UL, vBuf, 4)
    let vClock = devV.Ctx.Clock :?> ManualClock
    let vSettle () = vClock.Advance 1_000_000L
    let vVram = AmdOptions.vramBase opts
    let vP0 = vVram + 0x40000UL
    let vP1 = vVram + 0x41000UL
    let vFence = vVram + 0x42000UL
    let vPt = vVram + 0x44000UL
    let vVa = 0x0030_0000UL
    let mcOfV (p: uint64) = Gmc9.FbMcBase + (p - vVram)
    let setupVcn () =
        logMsgs.Clear()
        devV.Lint.Reset()
        devV.Reset()
        devV.Vcn.Firmware.Load()
        vw Vcn.UVD_VCPU_CNTL 0x200u
        vw Vcn.UVD_SOFT_RESET 0u

    // 3a. Clean wrapped decRun PACKET0 sequence (8 dw: 4 tail + 4 head) -> fence written, HWLINT 0 (+0 info).
    setupVcn ()
    let vL0, vI0 = devV.Lint.Count, devV.Lint.Infos
    setupGart vw true vPt (vVa >>> 12) 2 [ (0, vP0); (1, vP1) ]
    rawHost.W32(vFence, 0u)
    let vfMc = mcOfV vFence
    rawHost.W32(vP1 + 0xFF0UL, uint32 Vcn.UVD_GPCOM_VCPU_DATA0)
    rawHost.W32(vP1 + 0xFF4UL, uint32 vfMc)
    rawHost.W32(vP1 + 0xFF8UL, uint32 Vcn.UVD_GPCOM_VCPU_DATA1)
    rawHost.W32(vP1 + 0xFFCUL, uint32 (vfMc >>> 32))
    rawHost.W32(vP0 + 0x000UL, uint32 Vcn.UVD_CONTEXT_ID)
    rawHost.W32(vP0 + 0x004UL, 0xCAFE_4141u)
    rawHost.W32(vP0 + 0x008UL, uint32 Vcn.UVD_GPCOM_VCPU_CMD)
    rawHost.W32(vP0 + 0x00CUL, 0u)
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 vVa)
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (vVa >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 13u // 2048 dw (8 KiB = 2 pages)
    vw Vcn.UVD_RBC_RB_RPTR 2044u
    vw Vcn.UVD_RBC_RB_WPTR 4u
    vSettle ()
    let vDecWrapCleanOk =
        devV.Lint.Count = vL0 && devV.Lint.Infos = vI0 &&
        devV.Vcn.Fences = 1L &&
        rawHost.R32(vFence) = 0xCAFE_4141u

    // 3b. Clean wrapped jpegRun (4 dw: 2 tail PACKETJ NOP type=4 + 2 head PACKETJ reg write UVD_CONTEXT_ID) -> HWLINT 0 (+0 info).
    setupVcn ()
    let jL0, jI0 = devV.Lint.Count, devV.Lint.Infos
    setupGart vw true vPt (vVa >>> 12) 1 [ (0, vP0) ]
    rawHost.W32(vP0 + 0xFF8UL, 4u <<< 28) // slot 1022: PACKETJ NOP (typ = h >>> 28 = 4)
    rawHost.W32(vP0 + 0xFFCUL, 0u)
    rawHost.W32(vP0 + 0x000UL, uint32 Vcn.UVD_CONTEXT_ID) // slot 0: PACKETJ type 0 write
    rawHost.W32(vP0 + 0x004UL, 0xCAFE_BEEFu)
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 vVa)
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (vVa >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 1022u
    vw Vcn.UVD_JRBC_RB_WPTR 2u
    vSettle ()
    let vJpegWrapCleanOk =
        devV.Lint.Count = jL0 && devV.Lint.Infos = jI0 &&
        devV.Ctx.Regs.[Vcn.UVD_CONTEXT_ID] = 0xCAFE_BEEFu

    // 3c. decRun + encRun + jpegRun overflow pre-check (via WrappedRing) -> overflow lints, zero VM fault latched.
    setupVcn ()
    let vOvBase = 0xFFFFFFFFFFFFFFF8UL
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_LOW (uint32 vOvBase)
    vw Vcn.UVD_LMI_RBC_RB_64BIT_BAR_HIGH (uint32 (vOvBase >>> 32))
    vw Vcn.UVD_RBC_RB_CNTL 13u
    vw Vcn.UVD_RBC_RB_RPTR 0u
    vw Vcn.UVD_RBC_RB_WPTR 4u
    vw Vcn.UVD_RB_BASE_LO (uint32 vOvBase)
    vw Vcn.UVD_RB_BASE_HI (uint32 (vOvBase >>> 32))
    vw Vcn.UVD_RB_SIZE 64u
    vw Vcn.UVD_RB_RPTR 0u
    vw Vcn.UVD_RB_WPTR 4u
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_LOW (uint32 vOvBase)
    vw Vcn.UVD_LMI_JRBC_RB_64BIT_BAR_HIGH (uint32 (vOvBase >>> 32))
    vw Vcn.UVD_JRBC_RB_CNTL 0u
    vw Vcn.UVD_JRBC_RB_RPTR 0u
    vw Vcn.UVD_JRBC_RB_WPTR 4u
    vSettle ()
    let vAllOvOk =
        devV.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS] = 0u &&
        hasMsg "HWLINT vcn_dec_ring_fault: VCN dec: ring address overflow at 0xfffffffffffffff8" &&
        hasMsg "HWLINT vcn_enc_ring_fault: VCN enc0: ring address overflow at 0xfffffffffffffff8" &&
        hasMsg "HWLINT vcn_jpeg_ring_fault: JPEG: ring address overflow at 0xfffffffffffffff8"

    // --- 4. Psp10 psp_ta_fault key uniqueness: read vs write at same VA & overflow across distinct sessions.
    let devP = AmdApu(opts, host, ManualClock())
    let pBuf = Array.zeroCreate<byte> 8
    let pw dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(pBuf, 0, 4), v) |> ignore
        devP.BarWrite(5, uint64 dw * 4UL, pBuf, 4)
    let pVram = AmdOptions.vramBase opts
    let pPt = pVram + 0x50000UL
    let pRing = pVram + 0x51000UL
    let pCmd = pVram + 0x52000UL
    let pFence = pVram + 0x53000UL
    let pShmPage = pVram + 0x54000UL
    let pClearCmd () = for i = 0 to 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    logMsgs.Clear()
    devP.Lint.Reset()
    devP.Reset()
    // Map VA 0x0000->pRing, 0x1000->pCmd, 0x2000->pFence, 0x3000->pShmPage; leave 0x4000 unmapped.
    setupGart pw true pPt 0UL 6 [ (0, pRing); (1, pCmd); (2, pFence); (3, pShmPage) ]
    pw Mp.MP0_SMN_C2PMSG_69 0u
    pw Mp.MP0_SMN_C2PMSG_70 0u
    pw Mp.MP0_SMN_C2PMSG_71 0x1000u
    pw Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)

    // Session 1: shm = 0x3FFC (mapped word0=1u, shm+4 = 0x4000 unmapped -> read fault).
    rawHost.W32(pShmPage + 0xFFCUL, 1u)
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 1u)
    rawHost.W32(pCmd + 36UL, 64u)
    rawHost.W64(pCmd + 44UL, 0x3FFCUL)
    writePspFrame 0 0x1000UL 0x2000UL 0xB001u
    pw Mp.MP0_SMN_C2PMSG_67 16u
    let pL1 = devP.Lint.Count
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 1u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 1 0x1000UL 0x2000UL 0xB002u
    pw Mp.MP0_SMN_C2PMSG_67 32u
    let pReadFaultOk =
        devP.Lint.Count = pL1 + 1 &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer read fault at 0x4000 (session 1)"

    // Advance past slot 1 by clearing/re-initing? No — map 0x4000 temporarily to drain, or simply reset ring after checking!
    // Use a fresh ring sequence with session 2 already loaded before invoking faults:
    devP.Reset()
    logMsgs.Clear()
    devP.Lint.Reset()
    setupGart pw true pPt 0UL 6 [ (0, pRing); (1, pCmd); (2, pFence); (3, pShmPage) ]
    pw Mp.MP0_SMN_C2PMSG_69 0u
    pw Mp.MP0_SMN_C2PMSG_70 0u
    pw Mp.MP0_SMN_C2PMSG_71 0x1000u
    pw Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    // Load session 1 (shm=0x3FFC), session 2 (shm=0x3FF8), session 3 & 4 (overflow shm=0xFFFFFFFFFFFFFFF0UL)
    let loadTa slot shm fenceVal =
        pClearCmd ()
        rawHost.W32(pCmd + 8UL, 1u)
        rawHost.W32(pCmd + 36UL, 64u)
        rawHost.W64(pCmd + 44UL, shm)
        writePspFrame slot 0x1000UL 0x2000UL fenceVal
        pw Mp.MP0_SMN_C2PMSG_67 (uint32 ((slot + 1) * 16))
    let pL2 = devP.Lint.Count
    let pI2 = devP.Lint.Infos
    loadTa 0 0x3FFCUL 0xC001u
    loadTa 1 0x3FF8UL 0xC002u
    loadTa 2 0xFFFFFFFFFFFFFFF0UL 0xC003u
    loadTa 3 0xFFFFFFFFFFFFFFF0UL 0xC004u
    let pLoadOk = devP.Psp.Commands = 4 && devP.Lint.Count = pL2 && devP.Lint.Infos = pI2

    // Frame 4: session 1 read fault at 0x4000 (then map 0x4000, wait—let's retry to drain slot 4!).
    rawHost.W32(pShmPage + 0xFFCUL, 1u)
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 1u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 4 0x1000UL 0x2000UL 0xC005u
    pw Mp.MP0_SMN_C2PMSG_67 80u
    let pAfterRead = devP.Lint.Count
    // Map 0x4000 briefly so slot 4 drains cleanly, then unmap 0x4000 again for session 2 write fault.
    let pTmp4 = pVram + 0x55000UL
    rawHost.W64(pPt + 4UL * 8UL, pTmp4 ||| 1UL)
    pw Mp.MP0_SMN_C2PMSG_67 80u
    rawHost.W64(pPt + 4UL * 8UL, 0UL)
    // Frame 5: session 2 write fault at SAME VA 0x4000!
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 2u)
    rawHost.W32(pCmd + 32UL, 2u)
    writePspFrame 5 0x1000UL 0x2000UL 0xC006u
    pw Mp.MP0_SMN_C2PMSG_67 96u
    let pAfterWrite = devP.Lint.Count
    // Drain slot 5 by mapping 0x4000.
    rawHost.W64(pPt + 4UL * 8UL, pTmp4 ||| 1UL)
    pw Mp.MP0_SMN_C2PMSG_67 96u
    // Verify session 3 overflow key at shm=0xFFFFFFFFFFFFFFF0UL.
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 3u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 6 0x1000UL 0x2000UL 0xC007u
    pw Mp.MP0_SMN_C2PMSG_67 112u
    let pAfterOv3 = devP.Lint.Count
    // 3c. Verify distinct overflow key for session 4 at SAME shm=0xFFFFFFFFFFFFFFF0UL via DESTROY_RINGS + INIT_GPCOM_RING (preserves sessions & Lint.seen).
    pw Mp.MP0_SMN_C2PMSG_64 (3u <<< 16) // DESTROY_RINGS
    pw Mp.MP0_SMN_C2PMSG_67 0u
    pw Mp.MP0_SMN_C2PMSG_69 0u
    pw Mp.MP0_SMN_C2PMSG_70 0u
    pw Mp.MP0_SMN_C2PMSG_71 0x1000u
    pw Mp.MP0_SMN_C2PMSG_64 (2u <<< 16) // INIT_GPCOM_RING (rptr = 0)
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 4u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 0 0x1000UL 0x2000UL 0xC008u
    pw Mp.MP0_SMN_C2PMSG_67 16u
    let pAfterOv4 = devP.Lint.Count
    let pTaUniqueOk =
        pReadFaultOk && pLoadOk &&
        pAfterRead = pL2 + 1 && pAfterWrite = pL2 + 2 && pAfterOv3 = pL2 + 3 && pAfterOv4 = pL2 + 4 &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer read fault at 0x4000 (session 1)" &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer write fault at 0x4000 (session 2)" &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer address overflow at 0xfffffffffffffff0 (session 3)" &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer address overflow at 0xfffffffffffffff0 (session 4)"

    // Verify clean TA invoke -> HWLINT 0 (+0 info).
    devP.Reset()
    logMsgs.Clear()
    devP.Lint.Reset()
    let pCL0, pCI0 = devP.Lint.Count, devP.Lint.Infos
    setupGart pw true pPt 0UL 6 [ (0, pRing); (1, pCmd); (2, pFence); (3, pShmPage) ]
    pw Mp.MP0_SMN_C2PMSG_69 0u
    pw Mp.MP0_SMN_C2PMSG_70 0u
    pw Mp.MP0_SMN_C2PMSG_71 0x1000u
    pw Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    rawHost.W32(pShmPage, 1u)
    rawHost.W32(pShmPage + 4UL, 1u)
    rawHost.W32(pShmPage + 8UL, 0u)
    rawHost.W32(pShmPage + 32UL, 0u)
    loadTa 0 0x3000UL 0xD001u
    pClearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 1u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 1 0x1000UL 0x2000UL 0xD002u
    pw Mp.MP0_SMN_C2PMSG_67 32u
    let pCleanOk =
        devP.Lint.Count = pCL0 && devP.Lint.Infos = pCI0 &&
        rawHost.R32(pShmPage + 4UL) = 0u &&
        rawHost.R32(pShmPage + 32UL) = 0xABu

    check (chipName + " Vega W41 WrappedRing consolidation & Psp10 psp_ta_fault key uniqueness")
        (gWrapCleanOk && gVmidShortCircuitOk && gOvOk &&
         sWrapCleanOk && sVmidShortCircuitOk && sOvOk &&
         vDecWrapCleanOk && vJpegWrapCleanOk && vAllOvOk &&
         pTaUniqueOk && pCleanOk)
        ($"gfx=({gWrapCleanOk},{gVmidShortCircuitOk},{gOvOk}) " +
         $"sdma=({sWrapCleanOk},{sVmidShortCircuitOk},{sOvOk}) " +
         $"vcn=({vDecWrapCleanOk},{vJpegWrapCleanOk},{vAllOvOk}) " +
         $"psp=({pTaUniqueOk}[r={pReadFaultOk},l={pLoadOk},c={pAfterRead}/{pAfterWrite}/{pAfterOv3}/{pAfterOv4}],{pCleanOk}[cnt={devP.Lint.Count},inf={devP.Lint.Infos},w4={rawHost.R32(pShmPage + 4UL)},w32={rawHost.R32(pShmPage + 32UL)}])")

let private testNavi22W41Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 8
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gc1Off reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // 2. pollSdmaWptr overflow emits explicit "address overflow" log and latches SdmaFaulted 0.
    logs.Clear()
    let sRing = 0x200000UL
    let sPoll = 0x204000UL
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_HI) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) 0xFFFFFFFCu
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((9u <<< 1) ||| 1u)
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 4u
    let sdmaPollOvOk =
        dev.SdmaFaulted 0 &&
        hasLog "SDMA0 WPTR poll address overflow 0xfffffffffffffffc"

    // Clean pollSdmaWptr with mapped pollAddr executes NOP cleanly with zero logs.
    logs.Clear()
    mem.Write32(sRing, 0u) // SDMA_OP_NOP
    mem.Write64(sPoll, 4UL)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_LO) (uint32 sPoll)
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_ADDR_HI) (uint32 (sPoll >>> 32))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_POLL_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 4u
    let sdmaPollCleanOk = not (dev.SdmaFaulted 0) && logs.Count = 0 && dev.SdmaExecuted 0 >= 1L

    // 3. pollCpWptr overflow emits explicit "address overflow" log and latches CpFaulted.
    logs.Clear()
    let cRing = 0x210000UL
    let cPoll = 0x214000UL
    set (gcOff Navi22Regs.CP_RB0_CNTL) 9u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cRing >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cRing >>> 40))
    set (gcOff Navi22Regs.CP_RB0_RPTR) 0u
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) 0xFFFFFFFCu
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 1u
    let cpPollOvOk =
        dev.CpFaulted &&
        hasLog "GFX10 CP WPTR poll address overflow 0xfffffffffffffffc"

    // Clean pollCpWptr with mapped pollAddr executes Type-2 1-dword NOP cleanly with zero logs.
    logs.Clear()
    mem.Write32(cRing, 0x8000_0000u) // Type-2 filler NOP (1 dw)
    mem.Write64(cPoll, 1UL)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_LO) (uint32 cPoll)
    set (gcOff Navi22Regs.CP_RB_WPTR_POLL_ADDR_HI) (uint32 (cPoll >>> 32))
    set (gcOff Navi22Regs.CP_RB0_WPTR) 1u
    let cpPollCleanOk = not dev.CpFaulted && logs.Count = 0 && dev.CpExecuted >= 1L

    // 4. pollHqdWptr overflow emits explicit "address overflow" log and latches HqdFaulted(1, 0, 0).
    logs.Clear()
    let hRing = 0x220000UL
    let hPoll = 0x224000UL
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (1u <<< 2) // ME=1, pipe=0, queue=0
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hRing >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hRing >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 9u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) 0xFFFFFFFCu
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) 0xFFFFFFFFu
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    dev.PollMec()
    let hqdPollOvOk =
        dev.HqdFaulted(1, 0, 0) &&
        hasLog "MEC HQD 1.0.0 WPTR poll address overflow 0xfffffffffffffffc"

    // Clean pollHqdWptr with mapped pollAddr executes Type-2 1-dword NOP cleanly with zero logs.
    logs.Clear()
    mem.Write32(hRing, 0x8000_0000u) // Type-2 filler NOP (1 dw)
    mem.Write64(hPoll, 1UL)
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR) (uint32 hPoll)
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_POLL_ADDR_HI) (uint32 (hPoll >>> 32))
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    dev.PollMec()
    let hqdPollCleanOk = not (dev.HqdFaulted(1, 0, 0)) && logs.Count = 0

    check "Navi22 W41 cold 3-arg & pollSdmaWptr/pollCpWptr/pollHqdWptr address overflow logs"
        (coldOk && sdmaPollOvOk && sdmaPollCleanOk && cpPollOvOk && cpPollCleanOk && hqdPollOvOk && hqdPollCleanOk)
        ($"cold={coldOk} sdma=({sdmaPollOvOk},{sdmaPollCleanOk}) cp=({cpPollOvOk},{cpPollCleanOk}) hqd=({hqdPollOvOk},{hqdPollCleanOk})")

let private testVegaW42Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    let dev = AmdApu(opts, host, ManualClock())
    let buf = Array.zeroCreate<byte> 8
    let wr dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 dw * 4UL, buf, 4)
    let vram = AmdOptions.vramBase opts
    let pt = vram + 0x50000UL
    let pRing = vram + 0x51000UL
    let pCmd = vram + 0x52000UL
    let pFence = vram + 0x53000UL
    let pSrc = vram + 0x54000UL
    let pTmr = vram + 0x55000UL
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    let setupGart entries =
        for i in 0 .. 7 do
            rawHost.W64(pt + uint64 i * 8UL, 0UL)
        for idx, phys in entries do
            rawHost.W64(pt + uint64 idx * 8UL, phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (pt >>> 12) <<< 12)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (pt >>> 32))
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 7u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u
    let initRing () =
        wr Mp.MP0_SMN_C2PMSG_69 0u
        wr Mp.MP0_SMN_C2PMSG_70 0u
        wr Mp.MP0_SMN_C2PMSG_71 0x1000u
        wr Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)

    // 1. Psp10 psp_fw_fault deduplication key includes :{op} so write, read, read_overflow,
    //    and write_overflow for the SAME firmware type (VCN) each emit a distinct lint entry.
    logMsgs.Clear()
    dev.Lint.Reset()
    dev.Reset()
    // Map VA 0->ring, 1->cmd, 2->fence, 3->src; leave 4 (read fault) and 5 (TMR write fault) unmapped.
    setupGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pSrc) ]
    initRing ()
    let l0, i0 = dev.Lint.Count, dev.Lint.Infos

    // Frame 0: SETUP_TMR at unmapped VA 0x5000 (size 0x2000).
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writePspFrame 0 0x1000UL 0x2000UL 0xE001u
    wr Mp.MP0_SMN_C2PMSG_67 16u

    // Frame 1: LOAD_IP_FW VCN reading mapped 0x3000 -> writing unmapped TMR 0x5000 (write fault).
    rawHost.W32(pSrc, 0x56434E42u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x3000UL)
    rawHost.W32(pCmd + 36UL, 0x100u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writePspFrame 1 0x1000UL 0x2000UL 0xE002u
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let cAfterWrite = dev.Lint.Count

    // Frame 2: LOAD_IP_FW VCN reading unmapped 0x4000 (read fault) -> MUST NOT collapse with VCN:write.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x4000UL)
    rawHost.W32(pCmd + 36UL, 0x100u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writePspFrame 2 0x1000UL 0x2000UL 0xE003u
    wr Mp.MP0_SMN_C2PMSG_67 48u
    let cAfterRead = dev.Lint.Count

    // Frame 3: LOAD_IP_FW VCN with overflowing src (read_overflow) -> distinct key.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0xFFFFFFFFFFFFFF80UL)
    rawHost.W32(pCmd + 36UL, 0x100u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writePspFrame 3 0x1000UL 0x2000UL 0xE004u
    wr Mp.MP0_SMN_C2PMSG_67 64u
    let cAfterReadOv = dev.Lint.Count

    // Frame 4: SETUP_TMR at overflowing address, then Frame 5: LOAD_IP_FW VCN (write_overflow).
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0xFFFFFFFFFFFFFF80UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writePspFrame 4 0x1000UL 0x2000UL 0xE005u
    wr Mp.MP0_SMN_C2PMSG_67 80u
    // Confirm read_overflow + read + write all logged distinctly; write_overflow is gated by SETUP_TMR overflow check.
    let keyUniqueOk =
        cAfterWrite = l0 + 1 &&
        cAfterRead = l0 + 2 &&
        cAfterReadOv = l0 + 3 &&
        hasMsg "HWLINT psp_fw_fault: PSP: LOAD_IP_FW VCN write fault at 0x5000 (256 bytes)" &&
        hasMsg "HWLINT psp_fw_fault: PSP: LOAD_IP_FW VCN read fault at 0x4000 (256 bytes)" &&
        hasMsg "HWLINT psp_fw_fault: PSP: LOAD_IP_FW VCN read address overflow at 0xffffffffffffff80 (256 bytes)" &&
        hasMsg "HWLINT psp_tmr_fault: PSP: SETUP_TMR address overflow at 0xffffffffffffff80 (size 0x2000)" &&
        dev.Lint.Infos = i0

    // 2. Clean LOAD_IP_FW VCN path -> HWLINT 0 (+0 info).
    dev.Reset()
    logMsgs.Clear()
    dev.Lint.Reset()
    setupGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pSrc); (5, pTmr) ]
    initRing ()
    let cl0, ci0 = dev.Lint.Count, dev.Lint.Infos
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writePspFrame 0 0x1000UL 0x2000UL 0xE101u
    wr Mp.MP0_SMN_C2PMSG_67 16u
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x3000UL)
    rawHost.W32(pCmd + 36UL, 0x100u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writePspFrame 1 0x1000UL 0x2000UL 0xE102u
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let cleanOk =
        dev.Lint.Count = cl0 && dev.Lint.Infos = ci0 &&
        dev.Psp.Loaded PspFw.VCN &&
        rawHost.R32(pCmd + 864UL) = 0u

    check (chipName + " Vega W42 Psp10 psp_fw_fault :{op} key uniqueness")
        (keyUniqueOk && cleanOk)
        ($"unique=({keyUniqueOk}[w={cAfterWrite},r={cAfterRead},rov={cAfterReadOv},i={dev.Lint.Infos}]) clean=({cleanOk}[cnt={dev.Lint.Count},inf={dev.Lint.Infos}])")

let private testNavi22W42Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    let newDev () =
        let logs = ResizeArray<string>()
        let rawHost = TestHost(4 * 1048576)
        let host =
            { new IAmdHost with
                member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
                member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
                member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
                member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
                member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
                member _.Log(_, msg) = logs.Add msg }
        let mem = SparseNavi22Memory(12UL <<< 30)
        let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
        dev.AttachMemory(mem)
        let buf = Array.zeroCreate<byte> 8
        let set off (v: uint32) =
            BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
            dev.BarWrite(5, off, buf, 4)
        let get off =
            dev.BarRead(5, off, buf, 4)
            BitConverter.ToUInt32(buf, 0)
        let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
        let gc1Off reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
        let hasLog (sub: string) = logs |> Seq.exists (fun m -> m.Contains sub)
        dev, mem, logs, set, get, gcOff, gc1Off, hasLog

    // 2. Consolidated fetchWrappedRing: clean wrap + overflow + first-segment read fault short-circuit
    //    across SDMA0, CP, and HQD(1, 0, 0).
    let dev, mem, logs, set, _, gcOff, gc1Off, hasLog = newDev ()
    let sRing = 0x200000UL // 512 B (bits=7 -> 4UL <<< 7 = 512 B = 128 dw)
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((7u <<< 1) ||| 1u)
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    // Clean wrapped SDMA0: set rptr=508 via MINOR_PTR_UPDATE, wp=4 -> 2 NOPs wrapping across end of ring.
    logs.Clear()
    mem.Write32(sRing + 508UL, 0u)
    mem.Write32(sRing + 0UL, 0u)
    set (gcOff Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR) 508u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_RPTR_HI) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 4u
    let sdmaWrapCleanOk = not (dev.SdmaFaulted 0) && logs.Count = 0 && dev.SdmaExecuted 0 = 2L

    // Overflow SDMA0: base=0xFFFFFFFFFFFFFF00UL, rptr reset to 0 by BASE write, wp=260 (65 dw = 260 B -> overflows).
    logs.Clear()
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 260u
    let sdmaWrapOvOk =
        dev.SdmaFaulted 0 &&
        hasLog "SDMA0 ring fetch address overflow base=0xffffffffffffff00 rMod=0x0 availDw=65"

    // Clean wrapped CP: sizeDw = 128 (bits=6 -> 2UL <<< 6 = 128 dw).
    // Advance cpRptr from 0 to 127 via Type-2 NOPs, then kick wp=129 (wrapping to slot 0).
    logs.Clear()
    let cRing = 0x210000UL
    for i in 0 .. 127 do
        mem.Write32(cRing + uint64 i * 4UL, 0x8000_0000u)
    set (gcOff Navi22Regs.CP_RB0_CNTL) 6u
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (cRing >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (cRing >>> 40))
    set (gcOff Navi22Regs.CP_RB_ACTIVE) 1u
    set (gcOff Navi22Regs.CP_ME_CNTL) 0u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 127u
    set (gcOff Navi22Regs.CP_RB0_WPTR) 129u
    let cpWrapCleanOk = not dev.CpFaulted && logs.Count = 0 && dev.CpExecuted = 129L

    // Overflow CP: base=0xFFFFFFFFFFFFFF00UL, cpRptr reset to 0 by BASE write, wp=65 (65 dw = 260 B -> overflows).
    logs.Clear()
    set (gcOff Navi22Regs.CP_RB0_BASE) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 8))
    set (gcOff Navi22Regs.CP_RB0_BASE_HI) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 40))
    set (gcOff Navi22Regs.CP_RB0_WPTR) 65u
    let cpWrapOvOk =
        dev.CpFaulted &&
        hasLog "GFX10 CP ring fetch address overflow base=0xffffffffffffff00 rMod=0x0 availDw=65"

    // Clean wrapped HQD(1,0,0): sizeDw = 128 (bits=6), rp=127, wp=1.
    logs.Clear()
    let hRing = 0x220000UL
    mem.Write32(hRing + 127UL * 4UL, 0x8000_0000u)
    mem.Write32(hRing + 0UL, 0x8000_0000u)
    set (gcOff Navi22Regs.GRBM_GFX_CNTL) (1u <<< 2)
    set (gcOff Navi22Regs.CP_HQD_VMID) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hRing >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hRing >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_CONTROL) 6u
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 127u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 1u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    dev.PollMec()
    let hqdWrapCleanOk = not (dev.HqdFaulted(1, 0, 0)) && logs.Count = 0

    // Overflow wrapped HQD(1,0,0).
    logs.Clear()
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 0u
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 8))
    set (gcOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (0xFFFFFFFFFFFFFF00UL >>> 40))
    set (gcOff Navi22Regs.CP_HQD_PQ_RPTR) 63u
    set (gcOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 65u
    set (gcOff Navi22Regs.CP_HQD_ACTIVE) 1u
    dev.PollMec()
    let hqdWrapOvOk =
        dev.HqdFaulted(1, 0, 0) &&
        hasLog "GFX10 HQD(1,0,0) ring fetch address overflow base=0xffffffffffffff00 rMod=0x3f availDw=2"

    // First-segment read fault short-circuit on non-zero VMID (unmapped VMID 2):
    // wrap segment must NOT be fetched -> GCVM_L2_PROTECTION_FAULT_STATUS valid (bit 8)
    // with MORE_FAULTS (bit 0) = 0, and FAULT_ADDR points to the first (tail) segment page.
    let dF, memF, _, setF, getF, gcF, gc1F, _ = newDev ()
    let fStOff = gcF Navi22Regs.GCVM_L2_PROTECTION_FAULT_STATUS
    let fAddrLoOff = gcF Navi22Regs.GCVM_L2_PROTECTION_FAULT_ADDR_LO32
    let fCntlOff = gcF Navi22Regs.GCVM_L2_PROTECTION_FAULT_CNTL
    // Place rings across a 4 KiB page boundary so first segment and wrap segment are on distinct pages.
    // 8 KiB ring (SDMA: bits=11 -> 4<<11 = 8192 B; CP/HQD: bits=10 -> 2<<10 = 2048 dw = 8192 B).
    let sFRing = 0x200000UL // first segment at 0x201FFC (page 0x201), wrap at 0x200000 (page 0x200).
    setF (gc1F Navi22Regs.SDMA0_UCODE_DATA) 1u
    setF (gcF Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sFRing >>> 8))
    setF (gcF Navi22Regs.SDMA0_GFX_RB_BASE_HI) 0u
    setF (gcF Navi22Regs.SDMA0_GFX_RB_CNTL) ((2u <<< 24) ||| (11u <<< 1) ||| 1u)
    setF (gcF Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 1u
    setF (gcF Navi22Regs.SDMA0_GFX_RB_RPTR) 8188u
    setF (gcF Navi22Regs.SDMA0_GFX_MINOR_PTR_UPDATE) 0u
    setF (gcF Navi22Regs.SDMA0_GFX_RB_WPTR) 4u
    setF fCntlOff 1u
    setF (gcF Navi22Regs.SDMA0_F32_CNTL) 0u
    let sSt = getF fStOff
    let sAddr = getF fAddrLoOff
    let sdmaShortCircuitOk = dF.SdmaFaulted 0 && (sSt &&& 0x100u) <> 0u && (sSt &&& 1u) = 0u && sAddr = 0x201u

    // CP: advance cpRptr to 2047 on VMID 0, then switch CP_RB_VMID=2 and kick wp=2049 (wraps 0x211FFC -> 0x210000).
    let cFRing = 0x210000UL
    for i in 0 .. 2047 do
        memF.Write32(cFRing + uint64 i * 4UL, 0x8000_0000u)
    setF (gcF Navi22Regs.CP_RB0_CNTL) 10u
    setF (gcF Navi22Regs.CP_RB_VMID) 0u
    setF (gcF Navi22Regs.CP_RB0_BASE) (uint32 (cFRing >>> 8))
    setF (gcF Navi22Regs.CP_RB0_BASE_HI) 0u
    setF (gcF Navi22Regs.CP_RB_ACTIVE) 1u
    setF (gcF Navi22Regs.CP_ME_CNTL) 0u
    setF (gcF Navi22Regs.CP_RB0_WPTR) 2047u
    setF fCntlOff 1u
    setF (gcF Navi22Regs.CP_RB_VMID) 2u
    setF (gcF Navi22Regs.CP_RB0_WPTR) 2049u
    let cSt = getF fStOff
    let cAddr = getF fAddrLoOff
    let cpShortCircuitOk = dF.CpFaulted && (cSt &&& 0x100u) <> 0u && (cSt &&& 1u) = 0u && cAddr = 0x211u

    // HQD(1,0,0): unmapped VMID 2, rp=2047, wp=1 (wraps 0x221FFC -> 0x220000).
    setF (gcF Navi22Regs.GRBM_GFX_CNTL) (1u <<< 2)
    setF (gcF Navi22Regs.CP_HQD_VMID) 2u
    setF (gcF Navi22Regs.CP_HQD_PQ_BASE) (uint32 (0x220000UL >>> 8))
    setF (gcF Navi22Regs.CP_HQD_PQ_BASE_HI) 0u
    setF (gcF Navi22Regs.CP_HQD_PQ_CONTROL) 10u
    setF (gcF Navi22Regs.CP_HQD_PQ_RPTR) 2047u
    setF (gcF Navi22Regs.CP_HQD_PQ_WPTR_LO) 1u
    setF (gcF Navi22Regs.CP_HQD_ACTIVE) 1u
    setF fCntlOff 1u
    setF (gcF Navi22Regs.CP_MEC_CNTL) 0u
    let hSt = getF fStOff
    let hAddr = getF fAddrLoOff
    let hqdShortCircuitOk = dF.HqdFaulted(1, 0, 0) && (hSt &&& 0x100u) <> 0u && (hSt &&& 1u) = 0u && hAddr = 0x221u

    // 3. Normalized SDMA PTEPDE_* overflow logs all contain "address overflow".
    let dP, memP, logsP, setP, _, gcP, gc1P, hasLogP = newDev ()
    let pRing = 0x230000UL
    let mutable pWp = 0
    let pushPkt (dws: uint32[]) =
        for d in dws do
            memP.Write32(pRing + uint64 (pWp % 512), d)
            pWp <- pWp + 4
        setP (gcP Navi22Regs.SDMA0_GFX_RB_WPTR) (uint32 pWp)
    let pteHdr sub = 12u ||| (sub <<< 8)
    setP (gc1P Navi22Regs.SDMA0_UCODE_DATA) 1u
    setP (gcP Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (pRing >>> 8))
    setP (gcP Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (pRing >>> 40))
    setP (gcP Navi22Regs.SDMA0_GFX_RB_RPTR) 0u
    setP (gcP Navi22Regs.SDMA0_GFX_RB_CNTL) ((7u <<< 1) ||| 1u)
    setP (gcP Navi22Regs.SDMA0_F32_CNTL) 0u

    // PTEPDE_GEN pe overflow
    logsP.Clear()
    pushPkt [| pteHdr 0u; 0xFFFFFFF8u; 0xFFFFFFFFu; 0u; 0u; 0u; 0u; 0u; 0u; 1u |]
    let genPeOvOk = dP.SdmaFaulted 0 && hasLogP "SDMA0 PTEPDE_GEN invalid/address overflow"

    // PTEPDE_GEN addr+incr overflow
    logsP.Clear()
    pushPkt [| pteHdr 0u; 0x240000u; 0u; 0u; 0u; 0xFFFFFFF0u; 0xFFFFFFFFu; 0x20u; 0u; 1u |]
    let genAddrOvOk = dP.SdmaFaulted 0 && hasLogP "SDMA0 PTEPDE_GEN address overflow"

    // PTEPDE_COPY overflow
    logsP.Clear()
    pushPkt [| pteHdr 1u; 0xFFFFFFF8u; 0xFFFFFFFFu; 0x240000u; 0u; 0xFFFFFFFFu; 0xFFFFFFFFu; 1u |]
    let copyOvOk = dP.SdmaFaulted 0 && hasLogP "SDMA0 PTEPDE_COPY invalid/address overflow"

    // PTEPDE_COPY_BACKWARDS overflow
    logsP.Clear()
    pushPkt [| pteHdr 3u; 0x240000u; 0u; 0xFFFFFFF8u; 0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu; 1u |]
    let copyBackOvOk = dP.SdmaFaulted 0 && hasLogP "SDMA0 PTEPDE_COPY_BACKWARDS invalid/address overflow"

    // PTEPDE_RMW overflow
    logsP.Clear()
    pushPkt [| pteHdr 2u; 0xFFFFFFF8u; 0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0u; 0u; 1u |]
    let rmwOvOk = dP.SdmaFaulted 0 && hasLogP "SDMA0 PTEPDE_RMW invalid/address overflow"

    check "Navi22 W42 fetchWrappedRing consolidation & PTEPDE address overflow logs"
        (coldOk &&
         sdmaWrapCleanOk && sdmaWrapOvOk &&
         cpWrapCleanOk && cpWrapOvOk &&
         hqdWrapCleanOk && hqdWrapOvOk &&
         sdmaShortCircuitOk && cpShortCircuitOk && hqdShortCircuitOk &&
         genPeOvOk && genAddrOvOk && copyOvOk && copyBackOvOk && rmwOvOk)
        ($"cold={coldOk} sdma=({sdmaWrapCleanOk},{sdmaWrapOvOk},{sdmaShortCircuitOk}[f={dF.SdmaFaulted 0},st=0x{sSt:x},a=0x{sAddr:x}]) " +
         $"cp=({cpWrapCleanOk},{cpWrapOvOk},{cpShortCircuitOk}) " +
         $"hqd=({hqdWrapCleanOk},{hqdWrapOvOk},{hqdShortCircuitOk}[f={dF.HqdFaulted(1, 0, 0)},st=0x{hSt:x},a=0x{hAddr:x}]) " +
         $"ptepde=({genPeOvOk},{genAddrOvOk},{copyOvOk},{copyBackOvOk},{rmwOvOk})")

let private testVegaW43Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    let dev = AmdApu(opts, host, ManualClock())
    let clock = dev.Ctx.Clock :?> ManualClock
    let settle () = clock.Advance 1_000_000L
    let buf = Array.zeroCreate<byte> 8
    let wr dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 dw * 4UL, buf, 4)
    let vram = AmdOptions.vramBase opts
    let ptMm = vram + 0x60000UL
    let ptGfx = vram + 0x61000UL
    let pRing = vram + 0x62000UL
    let pData = vram + 0x63000UL
    let pDst = vram + 0x64000UL
    let pMqd0 = vram + 0x65000UL
    let pMqd1 = vram + 0x66000UL
    let pCmd = vram + 0x67000UL
    let pFence = vram + 0x68000UL
    let pSrc = vram + 0x69000UL
    let pTmr = vram + 0x6A000UL
    let setupMmGart entries =
        for i in 0 .. 15 do rawHost.W64(ptMm + uint64 i * 8UL, 0UL)
        for idx, phys in entries do rawHost.W64(ptMm + uint64 idx * 8UL, phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptMm >>> 12) <<< 12)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptMm >>> 32))
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 15u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u
    let setupGfxGart entries =
        for i in 0 .. 15 do rawHost.W64(ptGfx + uint64 i * 8UL, 0UL)
        for idx, phys in entries do rawHost.W64(ptGfx + uint64 idx * 8UL, phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptGfx >>> 12) <<< 12)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptGfx >>> 32))
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 15u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u
    let setupSdma () =
        setupMmGart [ (0, pRing); (1, pData); (2, pDst) ]
        wr Sdma0.SDMA0_UCODE_DATA 1u
        wr Sdma0.SDMA0_GFX_RB_BASE (0x0u)
        wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
        wr Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 1u
        wr Sdma0.SDMA0_GFX_RB_RPTR 0u
        wr Sdma0.SDMA0_GFX_RB_RPTR_HI 0u
        wr Sdma0.SDMA0_GFX_MINOR_PTR_UPDATE 0u
        wr Sdma0.SDMA0_GFX_RB_WPTR 0u
        wr Sdma0.SDMA0_GFX_RB_WPTR_HI 0u
        wr Sdma0.SDMA0_GFX_RB_CNTL ((7u <<< 1) ||| 1u) // 512 B ring, VMID 0
        wr Sdma0.SDMA0_F32_CNTL 0u
    let mutable sWp = 0u
    let runSdma (pkts: uint32[]) =
        for d in pkts do
            rawHost.W32(pRing + uint64 (sWp % 512u), d)
            sWp <- sWp + 4u
        wr Sdma0.SDMA0_GFX_RB_WPTR sWp
        settle ()

    // 1. Sdma4: normalized PTEPDE_* "address overflow" strings + distinct subwin_overflow / subwin_origin_overflow keys.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset(); sWp <- 0u
    setupSdma ()
    let sl0, si0 = dev.Lint.Count, dev.Lint.Infos
    runSdma [| 12u; 0x4u; 0u; 1u; 0u; 0x2000u; 0u; 0x1000u; 0u; 0u |]
    runSdma [| 12u; 0x2000u; 0u; 1u; 0u; 0xFFFFF000u; 0xFFFFFFFFu; 0x1000u; 0u; 1u |]
    runSdma [| (1u <<< 8) ||| 12u; 0x1004u; 0u; 0x2000u; 0u; 0xFFFFu; 0u; 0u |]
    // subwin origin overflow (base=0xFFFFFFFFFFFFFFF0, x=0x20) vs subwin range overflow (base=0xFFFFFFFFFFFFFFF0, x=0, width=0x20).
    let subwinHdr = 1u ||| (4u <<< 8)
    runSdma [| subwinHdr; 0xFFFFFFF0u; 0xFFFFFFFFu; 0x20u; 0u; 0u; 0x2000u; 0u; 0u; 0u; 0u; 0u; 0u |]
    runSdma [| subwinHdr; 0xFFFFFFF0u; 0xFFFFFFFFu; 0u; 0u; 0u; 0x2000u; 0u; 0u; 0u; 0u; 0x1Fu; 0u |]
    let sdmaLintOk =
        dev.Lint.Count = sl0 + 5 && dev.Lint.Infos = si0 &&
        hasMsg "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE GEN invalid/address overflow" &&
        hasMsg "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE GEN address overflow" &&
        hasMsg "HWLINT sdma_ptepde_fault: SDMA0: PTEPDE COPY invalid/address overflow" &&
        hasMsg "HWLINT sdma_copy_fault: SDMA0: subwindow copy address overflow (vmid 0)" &&
        hasMsg "HWLINT sdma_copy_fault: SDMA0: subwindow copy address overflow at 0xfffffffffffffff0 (vmid 0)"

    // Clean Sdma4 path -> HWLINT 0 (+0 info).
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset(); sWp <- 0u
    let sc0, sci0 = dev.Lint.Count, dev.Lint.Infos
    setupSdma ()
    runSdma [| 12u; 0x2000u; 0u; 1u; 0u; 0x9000u; 0u; 0x1000u; 0u; 0u
               (1u <<< 8) ||| 12u; 0x2000u; 0u; 0x2008u; 0u; 0xFFFFu; 0u; 0u |]
    let sdmaCleanOk =
        dev.Lint.Count = sc0 && dev.Lint.Infos = sci0 && not dev.Sdma.Faulted &&
        (uint64 (rawHost.R32(pDst + 8UL)) ||| (uint64 (rawHost.R32(pDst + 12UL)) <<< 32)) = 0x9001UL

    // 2. Gfx9: distinct lint keys for cp_dma_data_fault (:overflow/:read/:write),
    //    pm4_set_reg (:malformed/:range), and kiq_mqd_wb_fault (:overflow/:rptr/:wptr).
    let setupGfx () =
        setupGfxGart [ (0, pRing); (1, pData); (2, pDst) ]
        wr Gc.CP_PFP_UCODE_DATA 1u
        wr Gc.CP_ME_RAM_DATA 1u
        wr Gc.CP_MEC_ME1_UCODE_DATA 1u
        wr Gc.CP_RB0_BASE 0u
        wr Gc.CP_RB0_BASE_HI 0u
        wr Gc.CP_RB_VMID 0u
        wr Gc.CP_RB0_CNTL 6u // 128 dw (512 B)
        wr Gc.CP_RB0_WPTR 0u
        wr Gc.CP_RB0_WPTR_HI 0u
        wr Gc.CP_ME_CNTL 0u
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let gl0, gi0 = dev.Lint.Count, dev.Lint.Infos
    setupGfx ()
    let mutable gWp = 0u
    let runGfx (pkts: uint32[]) =
        for d in pkts do
            rawHost.W32(pRing + uint64 ((gWp % 128u) * 4u), d)
            gWp <- gWp + 1u
        wr Gc.CP_RB0_WPTR gWp
        settle ()
    // cp_dma_data_fault: overflow, read (unmapped 0x9000), write (unmapped 0x9000).
    runGfx [| 0xC0055000u; 0u; 0xFFFFFFFCu; 0xFFFFFFFFu; 0x2000u; 0u; 8u |]
    runGfx [| 0xC0055000u; 0u; 0x9000u; 0u; 0x2000u; 0u; 4u |]
    runGfx [| 0xC0055000u; 0u; 0x1000u; 0u; 0x9000u; 0u; 4u |]
    // pm4_set_reg: malformed (cnt=0) and out-of-range (0xC000 + 0x500 + 1 > 0xC400).
    runGfx [| 0xC0007900u; 0u |]
    runGfx [| 0xC0017900u; 0x500u; 0u |]
    let gfxLintOk =
        dev.Lint.Count = gl0 + 5 && dev.Lint.Infos = gi0 &&
        hasMsg "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA address overflow" &&
        hasMsg "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA read fault at 0x9000" &&
        hasMsg "HWLINT cp_dma_data_fault: CP gfx: DMA_DATA write fault at 0x9000" &&
        hasMsg "HWLINT pm4_set_reg: CP gfx: malformed SET_REG op 0x79" &&
        hasMsg "HWLINT pm4_set_reg: CP gfx: SET_REG op 0x79 out of range"

    // kiq_mqd_wb_fault (:rptr, :wptr, :overflow) on comp_1.0.1 via KIQ MAP/UNMAP_QUEUES.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let kl0, ki0 = dev.Lint.Count, dev.Lint.Infos
    setupGfxGart [ (0, pRing); (1, pData); (2, pMqd0); (3, pMqd1) ]
    wr Gc.CP_MEC_ME1_UCODE_DATA 1u
    wr Gc.CP_MEC_CNTL 0u
    // KIQ = comp_1.0.0 (RLC_CP_SCHEDULERS = (1<<5)|(0<<3)|0 = 0x20).
    wr Gc.RLC_CP_SCHEDULERS 0x20u
    wr Gc.GRBM_GFX_CNTL (1u <<< 2) // me=1, pipe=0, queue=0
    wr Gc.CP_HQD_PQ_BASE 0u
    wr Gc.CP_HQD_PQ_BASE_HI 0u
    wr Gc.CP_HQD_PQ_CONTROL 6u
    wr Gc.CP_HQD_VMID 0u
    wr Gc.CP_HQD_PQ_RPTR 0u
    wr Gc.CP_HQD_PQ_WPTR_LO 0u
    wr Gc.CP_HQD_PQ_WPTR_HI 0u
    wr Gc.CP_HQD_PQ_DOORBELL_CONTROL ((0x20u <<< 2) ||| (1u <<< 30))
    wr Gc.CP_HQD_ACTIVE 1u
    let mutable kWp = 0u
    let runKiq (pkts: uint32[]) =
        for d in pkts do
            rawHost.W32(pRing + uint64 ((kWp % 128u) * 4u), d)
            kWp <- kWp + 1u
        dev.Gfx.Doorbell(0x20, uint64 kWp) |> ignore
        settle ()
    // Place MQD at VA 0x2D30 so dw138 (rptr) is at 0x2F58 (page 2) and dw182 (wptr) is at 0x3008 (page 3).
    let mqdSplit = 0x2D30UL
    let mapPkt (mqdVa: uint64) =
        [| 0xC005A200u; (1u <<< 29) ||| (1u <<< 13); (0x10u <<< 2)
           uint32 mqdVa; uint32 (mqdVa >>> 32); 0u; 0u |]
    let unmapPkt = [| 0xC004A300u; (1u <<< 29); (0x10u <<< 2); 0u; 0u; 0u |]
    // Case A: rptr WB fault (unmap page 2 after mapping).
    rawHost.W32(pMqd0 + 0xD30UL + 128UL * 4UL, uint32 mqdSplit)
    rawHost.W32(pMqd0 + 0xD30UL + 129UL * 4UL, uint32 (mqdSplit >>> 32))
    rawHost.W32(pMqd0 + 0xD30UL + 128UL * 4UL + uint64 (Gc.CP_HQD_PQ_CONTROL - Gc.CP_MQD_BASE_ADDR) * 4UL, 6u)
    runKiq (mapPkt mqdSplit)
    rawHost.W64(ptGfx + 2UL * 8UL, 0UL) // unmap page 2 -> rptr WB fault at 0x2F58
    runKiq unmapPkt
    // Case B: wptr WB fault (page 2 mapped, page 3 unmapped after mapping).
    setupGfxGart [ (0, pRing); (1, pData); (2, pMqd0); (3, pMqd1) ]
    runKiq (mapPkt mqdSplit)
    rawHost.W64(ptGfx + 3UL * 8UL, 0UL) // unmap page 3 -> wptr WB fault at 0x3008
    runKiq unmapPkt
    // Case C: MQD writeback address overflow (write CP_MQD_BASE_ADDR on comp_1.0.1 directly then dequeue).
    setupGfxGart [ (0, pRing); (1, pData); (2, pMqd0); (3, pMqd1) ]
    runKiq (mapPkt mqdSplit)
    wr Gc.GRBM_GFX_CNTL ((1u <<< 2) ||| (1u <<< 8)) // me=1, pipe=0, queue=1
    wr Gc.CP_MQD_BASE_ADDR 0xFFFFFE00u
    wr Gc.CP_MQD_BASE_ADDR_HI 0xFFFFFFFFu
    wr Gc.CP_HQD_DEQUEUE_REQUEST 1u
    let kAfterC = dev.Lint.Count
    let kiqLintOk =
        kAfterC = kl0 + 3 && dev.Lint.Infos = ki0 &&
        hasMsg "HWLINT kiq_mqd_wb_fault: KIQ: MQD rptr writeback fault at 0x2f58" &&
        hasMsg "HWLINT kiq_mqd_wb_fault: KIQ: MQD wptr writeback fault at 0x3008" &&
        hasMsg "HWLINT kiq_mqd_wb_fault: KIQ: MQD writeback address overflow at 0xfffffffffffffe00"

    // Clean Gfx9 path -> HWLINT 0 (+0 info).
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let gc0, gci0 = dev.Lint.Count, dev.Lint.Infos
    setupGfx ()
    gWp <- 0u
    rawHost.W32(pData, 0xCAFE_4301u)
    runGfx [| 0xC0055000u; 0u; 0x1000u; 0u; 0x2000u; 0u; 4u |]
    let gfxCleanOk =
        dev.Lint.Count = gc0 && dev.Lint.Infos = gci0 && not dev.Gfx.GfxFaulted &&
        rawHost.R32(pDst) = 0xCAFE_4301u

    // 3. Ih4: distinct lint keys for ih_rptr_align (:write/:read/:doorbell) and ih_wptr_align (:write).
    let ihLogs = ResizeArray<string>()
    let ihLint = Lint(fun m -> ihLogs.Add m)
    let ihRegs = RegFile(int (opts.Chip.MmioBarSize / 4L), fun _ _ -> ())
    let ihCtx : Ctx =
        { Chip = opts.Chip; Opts = opts; Regs = ihRegs; Host = host; Clock = ManualClock()
          VramBase = vram; VramSize = 16UL * 1048576UL; Linter = ihLint }
    let ih = Ih4(ihCtx, PhysMem(host))
    let ihPhys = 0x80000UL
    ih.Reset()
    ihRegs.Write(Osssys.IH_RB_BASE, uint32 (ihPhys >>> 8))
    ihRegs.Write(Osssys.IH_RB_BASE_HI, uint32 (ihPhys >>> 40))
    ihRegs.Write(Osssys.IH_RB_CNTL, 1u ||| (4u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17))
    ihRegs.Write(Osssys.IH_RB_RPTR, 0x24u)  // ih_rptr_align@ih0:write
    ih.Post(Iv.make IhClient.SDMA0 224 0)   // ih_rptr_align@ih0:read
    ih.DoorbellRptr(0x24u)                  // ih_rptr_align@ih0:doorbell
    ihRegs.Write(Osssys.IH_RB_WPTR, 0x04u)  // ih_wptr_align@ih0:write
    let ihHas (sub: string) = ihLogs |> Seq.exists (fun m -> m.Contains sub)
    let ihLintOk =
        ihLint.Count = 4 && ihLint.Infos = 0 &&
        ihHas "HWLINT ih_rptr_align: IH: unaligned IH_RB_RPTR write 0x24" &&
        ihHas "HWLINT ih_rptr_align: IH: unaligned IH_RB_RPTR 0x24" &&
        ihHas "HWLINT ih_rptr_align: IH: unaligned IH_RB_RPTR doorbell 0x24" &&
        ihHas "HWLINT ih_wptr_align: IH: unaligned IH_RB_WPTR write 0x4"
    // Clean Ih4 path -> HWLINT 0 (+0 info).
    ihLogs.Clear(); ihLint.Reset(); ih.Reset()
    let ic0, ici0 = ihLint.Count, ihLint.Infos
    ihRegs.Write(Osssys.IH_RB_BASE, uint32 (ihPhys >>> 8))
    ihRegs.Write(Osssys.IH_RB_BASE_HI, uint32 (ihPhys >>> 40))
    ihRegs.Write(Osssys.IH_RB_CNTL, 1u ||| (4u <<< 1) ||| (1u <<< 16) ||| (1u <<< 17))
    ih.Post(Iv.make IhClient.SDMA0 224 0)
    let ihCleanOk = ihLint.Count = ic0 && ihLint.Infos = ici0 && ih.Posted = 1L

    // 4. Psp10: SETUP_TMR overflow rejected while preserving prior valid TMR (defense-in-depth invariant
    //    behind LOAD_IP_FW write_base_overflow/write_overflow), then LOAD_IP_FW succeeds into prior TMR.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pSrc); (5, pTmr) ]
    let clearCmd () = for i = 0 to 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    wr Mp.MP0_SMN_C2PMSG_69 0u
    wr Mp.MP0_SMN_C2PMSG_70 0u
    wr Mp.MP0_SMN_C2PMSG_71 0x1000u
    wr Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    // Frame 0: valid SETUP_TMR at VA 0x5000 size 0x1000.
    let pBase0, piBase0 = dev.Lint.Count, dev.Lint.Infos
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0x5000UL)
    rawHost.W32(pCmd + 36UL, 0x1000u)
    writePspFrame 0 0x1000UL 0x2000UL 0x4301u
    wr Mp.MP0_SMN_C2PMSG_67 16u
    let pl0, pi0 = dev.Lint.Count, dev.Lint.Infos
    // Frame 1: overflowing SETUP_TMR rejected with 0xFFFF0003u, prior TMR preserved.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 5u)
    rawHost.W64(pCmd + 28UL, 0xFFFFFFFFFFFFFF80UL)
    rawHost.W32(pCmd + 36UL, 0x2000u)
    writePspFrame 1 0x1000UL 0x2000UL 0x4302u
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let tmrRejectSt = rawHost.R32(pCmd + 864UL)
    // Frame 2: LOAD_IP_FW VCN lands cleanly in preserved TMR at 0x5000.
    rawHost.W32(pSrc, 0x56434E43u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 6u)
    rawHost.W64(pCmd + 28UL, 0x3000UL)
    rawHost.W32(pCmd + 36UL, 0x100u)
    rawHost.W32(pCmd + 40UL, uint32 PspFw.VCN)
    writePspFrame 2 0x1000UL 0x2000UL 0x4303u
    wr Mp.MP0_SMN_C2PMSG_67 48u
    let pspInvOk =
        pl0 = pBase0 && pi0 = piBase0 &&
        tmrRejectSt = 0xFFFF0003u &&
        dev.Lint.Count = pl0 + 1 && dev.Lint.Infos = pi0 &&
        hasMsg "HWLINT psp_tmr_fault: PSP: SETUP_TMR address overflow" &&
        rawHost.R32(pCmd + 864UL) = 0u &&
        dev.Psp.Loaded PspFw.VCN &&
        rawHost.R32(pTmr) = 0x56434E43u

    check (chipName + " Vega W43 PTEPDE normalization, lint key uniqueness & Psp10 TMR invariant")
        (sdmaLintOk && sdmaCleanOk && gfxLintOk && kiqLintOk && gfxCleanOk && ihLintOk && ihCleanOk && pspInvOk)
        ($"sdma=({sdmaLintOk},{sdmaCleanOk}) gfx=({gfxLintOk},{kiqLintOk}[c={kAfterC},kl0={kl0}],{gfxCleanOk}) ih=({ihLintOk}[c={ihLint.Count}],{ihCleanOk}) psp={pspInvOk}[st=0x{tmrRejectSt:x}]")

let private testNavi22W43Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    // 2. PSP11 SETUP_TMR overflow preserves prior valid TMR, LOAD_IP_FW src overflow contains "address overflow",
    //    and clean LOAD_IP_FW emits zero logs.
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 4
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let mp0Off reg = uint64 (Chips.reg Chips.navi22 HwIp.MP0 0 reg) * 4UL
    let pRing = 0x300000UL
    let pCmd = 0x301000UL
    let pFence = 0x302000UL
    let pSrc = 0x303000UL
    let pTmr = 0x304000UL
    let mutable pWp = 0u
    let submit id (a: uint64) (sz: uint32) (fwType: uint32) (fenceVal: uint32) =
        for i in 0 .. 255 do mem.Write32(pCmd + uint64 (i * 4), 0u)
        mem.Write32(pCmd + 0UL, 960u)
        mem.Write32(pCmd + 8UL, id)
        mem.Write64(pCmd + 28UL, a)
        mem.Write32(pCmd + 36UL, sz)
        mem.Write32(pCmd + 40UL, fwType)
        let fOff = uint64 ((pWp % 1024u) * 4u)
        mem.Write64(pRing + fOff + 0UL, pCmd)
        mem.Write64(pRing + fOff + 12UL, pFence)
        mem.Write32(pRing + fOff + 20UL, fenceVal)
        pWp <- pWp + 16u
        set (mp0Off Navi22Regs.MP0_C2PMSG_67) pWp
        mem.Read32(pCmd + 864UL)
    // Init PSP11 GPCOM ring (boot sOS first).
    set (mp0Off Navi22Regs.MP0_C2PMSG_35) Navi22Regs.PSP_BL_LOAD_SOSDRV
    set (mp0Off Navi22Regs.MP0_C2PMSG_69) (uint32 pRing)
    set (mp0Off Navi22Regs.MP0_C2PMSG_70) (uint32 (pRing >>> 32))
    set (mp0Off Navi22Regs.MP0_C2PMSG_71) 0x1000u
    set (mp0Off Navi22Regs.MP0_C2PMSG_64) Navi22Regs.PSP_CMD_INIT_GPCOM_RING
    logs.Clear()
    let stSetup = submit Navi22Regs.GFX_CMD_ID_SETUP_TMR pTmr 0x2000u 0u 0x4311u
    let stOv = submit Navi22Regs.GFX_CMD_ID_SETUP_TMR 0xFFFFFFFFFFFFF000UL 0x2000u 0u 0x4312u
    mem.Write32(pSrc, 0x56434E44u)
    let stLoadClean = submit Navi22Regs.GFX_CMD_ID_LOAD_IP_FW pSrc 0x100u (uint32 PspFw.VCN) 0x4313u
    let cleanOk = stSetup = 0u && stOv = Navi22Regs.PSP_GFX_STATUS_INVALID_PARAM && stLoadClean = 0u && logs.Count = 0
    let stSrcOv = submit Navi22Regs.GFX_CMD_ID_LOAD_IP_FW 0xFFFFFFFFFFFFFF80UL 0x100u (uint32 PspFw.VCN) 0x4314u
    let srcOvOk =
        stSrcOv = Navi22Regs.PSP_GFX_STATUS_NO_MEM &&
        (logs |> Seq.exists (fun m -> m.Contains "PSP LOAD_IP_FW address overflow"))

    check "Navi22 W43 cold 3-arg & PSP11 TMR invariant / address overflow log"
        (coldOk && cleanOk && srcOvOk)
        ($"cold={coldOk} clean=({cleanOk}[s={stSetup:x},ov={stOv:x},l={stLoadClean:x},logs={logs.Count}]) srcOv={srcOvOk}")

let private testVegaW44Guards (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(64 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let hasMsg (substr: string) = logMsgs |> Seq.exists (fun m -> m.Contains substr)

    let dev = AmdApu(opts, host, ManualClock())
    let clock = dev.Ctx.Clock :?> ManualClock
    let settle () = clock.Advance 1_000_000L
    let buf = Array.zeroCreate<byte> 8
    let wr dw (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 dw * 4UL, buf, 4)
    let vram = AmdOptions.vramBase opts
    let ptMm = vram + 0x70000UL
    let ptGfx = vram + 0x71000UL
    let pRing = vram + 0x72000UL
    let pData = vram + 0x73000UL
    let pCmd = vram + 0x74000UL
    let pFence = vram + 0x75000UL
    let pShm0 = vram + 0x76000UL
    let pShm1 = vram + 0x77000UL
    let setupMmGart entries =
        for i in 0 .. 15 do rawHost.W64(ptMm + uint64 i * 8UL, 0UL)
        for idx, phys in entries do rawHost.W64(ptMm + uint64 idx * 8UL, phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptMm >>> 12) <<< 12)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptMm >>> 32))
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x100u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u
    let setupGfxGart entries =
        for i in 0 .. 15 do rawHost.W64(ptGfx + uint64 i * 8UL, 0UL)
        for idx, phys in entries do rawHost.W64(ptGfx + uint64 idx * 8UL, phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 (ptGfx >>> 12) <<< 12)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptGfx >>> 32))
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x100u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u

    // --- 1. VmView.ReadBytes multi-page short-circuit: two unmapped trailing pages latch MORE_FAULTS=0 and zero unread tail.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0, pData) ] // page 1 & page 2 intentionally unmapped
    for i in 0 .. 1023 do rawHost.W32(pData + uint64 (i * 4), 0xAAAA_AAAAu)
    let rdBuf = Array.create 0x2000 0x55uy
    let view0 = VmView(dev.Gmc.Mm, dev.Gmc.Mem, 0)
    let rdOk = view0.ReadBytes(0x800UL, rdBuf, 0, rdBuf.Length)
    let fs = dev.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_STATUS]
    let faLo = dev.Ctx.Regs.[Mmhub.VM_L2_PROTECTION_FAULT_ADDR_LO32]
    let headOk = rdBuf.[0] = 0xAAuy && rdBuf.[0x7FF] = 0xAAuy
    let tailCleared = rdBuf.[0x800] = 0uy && rdBuf.[0x1000] = 0uy && rdBuf.[0x1FFF] = 0uy
    let readShortOk = not rdOk && headOk && tailCleared && faLo = 1u && (fs &&& 1u) = 0u

    // --- 2. TcAtomic :align vs :unsupported key disambiguation & diagnostic message.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let al0, ai0 = dev.Lint.Count, dev.Lint.Infos
    setupGfxGart [ (0, pRing); (1, pData) ]
    wr Gc.CP_PFP_UCODE_DATA 1u
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_MEC_ME1_UCODE_DATA 1u
    wr Gc.CP_RB0_BASE 0u
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB_VMID 0u
    wr Gc.CP_RB0_CNTL 6u
    wr Gc.CP_RB0_WPTR 0u
    wr Gc.CP_RB0_WPTR_HI 0u
    wr Gc.CP_ME_CNTL 0u
    let mutable gWp = 0u
    let runGfx (pkts: uint32[]) =
        for d in pkts do
            rawHost.W32(pRing + uint64 ((gWp % 128u) * 4u), d)
            gWp <- gWp + 1u
        wr Gc.CP_RB0_WPTR gWp
        settle ()
    // Valid 64-bit op 0x2F with misaligned address 0x1004 -> :align message.
    runGfx [| 0xC0071E00u; 0x2Fu; 0x1004u; 0u; 1u; 0u; 0u; 0u; 0u |]
    // Unsupported op 0x01 at aligned address 0x1000 -> :unsupported message.
    runGfx [| 0xC0071E00u; 0x01u; 0x1000u; 0u; 1u; 0u; 0u; 0u; 0u |]
    let tcAtomOk =
        dev.Lint.Count = al0 + 2 && dev.Lint.Infos = ai0 &&
        hasMsg "HWLINT tc_atomic: Unaligned TC atomic op 0x2f, command 0, address 0x1004 (8 B)" &&
        hasMsg "HWLINT tc_atomic: Invalid or unsupported TC atomic op 0x1, command 0, address 0x1000"

    // --- 3. Psp10 QueryTa cross-page write fault rolls back shm+4 from 0u to 1u so retry succeeds cleanly.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pShm0) ]
    let clearCmd () = for i in 0 .. 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    wr Mp.MP0_SMN_C2PMSG_69 0u
    wr Mp.MP0_SMN_C2PMSG_70 0u
    wr Mp.MP0_SMN_C2PMSG_71 0x1000u
    wr Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    let shmVa = 0x3FE4UL // +0..+8 on page 3 (mapped), +32 at 0x4004 on page 4 (unmapped initially)
    rawHost.W32(pShm0 + 0xFE4UL, 1u)
    rawHost.W32(pShm0 + 0xFE8UL, 1u)
    rawHost.W32(pShm0 + 0xFECUL, 0u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u) // LOAD_TA
    rawHost.W32(pCmd + 36UL, 64u)
    rawHost.W64(pCmd + 44UL, shmVa)
    writePspFrame 0 0x1000UL 0x2000UL 0x4401u
    wr Mp.MP0_SMN_C2PMSG_67 16u
    let pl0 = dev.Lint.Count
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u) // INVOKE_CMD
    rawHost.W32(pCmd + 28UL, 1u) // sid 1
    rawHost.W32(pCmd + 32UL, 1u) // taCmd = 1 (QueryTa)
    writePspFrame 1 0x1000UL 0x2000UL 0x4402u
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let w1AfterFault = rawHost.R32(pShm0 + 0xFE8UL)
    let pspFaultOk =
        dev.Lint.Count = pl0 + 1 &&
        w1AfterFault = 1u &&
        hasMsg "HWLINT psp_ta_fault: PSP: TA shared buffer write fault at 0x4004 (session 1)"
    // Map page 4 and retry slot 1.
    rawHost.W32(pShm1 + 4UL, 0u)
    rawHost.W64(ptMm + 4UL * 8UL, pShm1 ||| 1UL)
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let pspRetryOk =
        rawHost.R32(pShm0 + 0xFE8UL) = 0u &&
        rawHost.R32(pShm1 + 4UL) = 0xABu

    // --- 4. Device.fs sub-dword OOB write safety & reset clearing doorbellHi/doorbellReported.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let oobOk =
        try
            dev.BarWrite(5, uint64 dev.Regs.Size * 4UL + 16UL, [| 0x42uy |], 1)
            dev.BarWrite(5, uint64 dev.Regs.Size * 4UL + 20UL, [| 0x42uy; 0x99uy |], 2)
            true
        with _ -> false
    wr Nbio.RCC_DOORBELL_APER_EN 1u
    let dbBuf = Array.zeroCreate<byte> 8
    BitConverter.TryWriteBytes(Span(dbBuf, 0, 8), 0x12345678_00000001UL) |> ignore
    dev.BarWrite(2, 0UL, dbBuf, 8)
    let dbCnt1 = logMsgs |> Seq.filter (fun m -> m.Contains "HWLINT unrouted_doorbell:") |> Seq.length
    dev.BarWrite(2, 0UL, dbBuf, 8)
    let dbCnt2 = logMsgs |> Seq.filter (fun m -> m.Contains "HWLINT unrouted_doorbell:") |> Seq.length
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    wr Nbio.RCC_DOORBELL_APER_EN 1u
    BitConverter.TryWriteBytes(Span(dbBuf, 0, 4), 0x00000002u) |> ignore
    dev.BarWrite(2, 0UL, dbBuf, 4)
    let dbMsgAfterReset = logMsgs |> Seq.tryFind (fun m -> m.Contains "HWLINT unrouted_doorbell:")
    let dbResetOk =
        dbCnt1 = 1 && dbCnt2 = 1 &&
        (match dbMsgAfterReset with
         | Some m -> m.Contains "0x2" && not (m.Contains "12345678")
         | None -> false)

    check (chipName + " Vega W44 ReadBytes short-circuit, TcAtomic keys, QueryTa rollback & Device reset/OOB")
        (readShortOk && tcAtomOk && pspFaultOk && pspRetryOk && oobOk && dbResetOk)
        ($"rd={readShortOk}[ok={rdOk},h={headOk},t={tailCleared},fa={faLo},fs=0x{fs:x}] tc={tcAtomOk} psp=({pspFaultOk}[w1={w1AfterFault}],{pspRetryOk}) dev=({oobOk},{dbResetOk}[c={dbCnt1}/{dbCnt2}])")

let private testNavi22W44Guards () =
    // 1. Default 3-arg Navi22 constructor stays strictly cold.
    let coldRaw = TestHost(4096)
    let coldHost =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (coldRaw :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (coldRaw :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (coldRaw :> IAmdHost).RaiseVector v
            member _.IrqMode() = (coldRaw :> IAmdHost).IrqMode()
            member _.SetIntx s = (coldRaw :> IAmdHost).SetIntx s
            member _.Log(_, _) = () }
    let coldDev = Navi22(coldHost, None, ReadOnlyMemory<byte>.Empty)
    let coldOk =
        not coldDev.PspSosAlive && not coldDev.IhEnabled &&
        coldDev.SdmaExecuted 0 = 0L && coldDev.CpExecuted = 0L

    // 2. runSdmaIb step-limit (> 4096 NOPs + trailing FENCE) pauses cleanly and completes on second PollSdma.
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 4
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gc1Off reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let sRing = 0x200000UL
    let sIb = 0x210000UL
    let sFence = 0x220000UL
    let nopCount = 4100
    for i in 0 .. nopCount - 1 do
        mem.Write32(sIb + uint64 (i * 4), 0u) // SDMA_OP_NOP (1 dw)
    let fOff = uint64 (nopCount * 4)
    mem.Write32(sIb + fOff + 0UL, 5u) // SDMA_OP_FENCE
    mem.Write32(sIb + fOff + 4UL, uint32 sFence)
    mem.Write32(sIb + fOff + 8UL, uint32 (sFence >>> 32))
    mem.Write32(sIb + fOff + 12UL, 0x4444_BEEFu)
    mem.Write32(sFence, 0u)

    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
    set (gcOff Navi22Regs.SDMA0_GFX_IB_CNTL) 1u
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((8u <<< 1) ||| 1u)
    // Submit SDMA_OP_INDIRECT (6 dw) pointing at sIb with size = nopCount + 4 dw.
    mem.Write32(sRing + 0UL, 4u)
    mem.Write32(sRing + 4UL, uint32 sIb)
    mem.Write32(sRing + 8UL, uint32 (sIb >>> 32))
    mem.Write32(sRing + 12UL, uint32 (nopCount + 4))
    mem.Write32(sRing + 16UL, 0u)
    mem.Write32(sRing + 20UL, 0u)
    logs.Clear()
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
    // Writing SDMA0_GFX_RB_WPTR with MINOR_PTR_UPDATE=0 invokes runSdma 0 synchronously,
    // which hits the 4096-step budget inside the IB -> paused, not faulted, fence not yet written.
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) 24u
    let pass1Ok =
        dev.SdmaBlocked 0 && not (dev.SdmaFaulted 0) &&
        mem.Read32 sFence = 0u && dev.SdmaExecuted 0 = 4097L
    // PollSdma 0 resumes at ip=4096 and delivers the trailing FENCE cleanly.
    dev.PollSdma 0
    let pass2Ok =
        not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) &&
        mem.Read32 sFence = 0x4444_BEEFu &&
        dev.SdmaExecuted 0 = 4102L && logs.Count = 0

    check "Navi22 W44 cold 3-arg & runSdmaIb step-limit resume"
        (coldOk && pass1Ok && pass2Ok)
        ($"cold={coldOk} p1=({pass1Ok}[blk={dev.SdmaBlocked 0},flt={dev.SdmaFaulted 0},exec={dev.SdmaExecuted 0}]) p2=({pass2Ok}[f=0x{mem.Read32 sFence:x},logs={logs.Count}])")

let private testVegaW45Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let mutable failWriteAddr : uint64 option = None
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) =
                match failWriteAddr with
                | Some fa when a = fa -> false
                | _ -> (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let dev = AmdApu(opts, host, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)
    let hasMsg (needle: string) = logMsgs |> Seq.exists (fun m -> m.Contains needle)
    let ptMm = 0x10000UL
    let pRing = 0x20000UL
    let pCmd = 0x21000UL
    let pFence = 0x22000UL
    let pShm = 0x23000UL
    let setupMmGart (entries: (int * uint64) list) =
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 ptMm)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptMm >>> 32))
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x1Fu
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u
        for i in 0 .. 31 do rawHost.W64(ptMm + uint64 i * 8UL, 0UL)
        for idx, pa in entries do rawHost.W64(ptMm + uint64 idx * 8UL, pa ||| 1UL)

    // --- 1. Psp10 QueryTa rolls back shm+4 on fence write fault so retry re-runs QueryTa.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pShm) ]
    let clearCmd () = for i in 0 .. 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    wr Mp.MP0_SMN_C2PMSG_69 0u
    wr Mp.MP0_SMN_C2PMSG_70 0u
    wr Mp.MP0_SMN_C2PMSG_71 0x1000u
    wr Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    let shmVa = 0x3000UL
    rawHost.W32(pShm + 0UL, 1u)
    rawHost.W32(pShm + 4UL, 1u)
    rawHost.W32(pShm + 8UL, 0u)
    rawHost.W32(pShm + 32UL, 0u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u) // LOAD_TA
    rawHost.W32(pCmd + 36UL, 64u)
    rawHost.W64(pCmd + 44UL, shmVa)
    writePspFrame 0 0x1000UL 0x2000UL 0x4501u
    wr Mp.MP0_SMN_C2PMSG_67 16u
    let pl0 = dev.Lint.Count
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u) // INVOKE_CMD
    rawHost.W32(pCmd + 28UL, 1u) // sid 1
    rawHost.W32(pCmd + 32UL, 1u) // taCmd = 1 (QueryTa)
    // Unmapped fenceMc = 0x5000UL causes fence write fault AFTER QueryTa updated shm.
    writePspFrame 1 0x1000UL 0x5000UL 0x4502u
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let w1AfterFenceFault = rawHost.R32(pShm + 4UL)
    let pspFaultOk =
        dev.Lint.Count = pl0 + 1 &&
        w1AfterFenceFault = 1u &&
        hasMsg "HWLINT psp_fence_fault: PSP: fence write fault at 0x5000"
    // Clear shm+32 to prove retry takes the QueryTa branch (Some true) again.
    rawHost.W32(pShm + 32UL, 0u)
    rawHost.W64(ptMm + 5UL * 8UL, pFence ||| 1UL)
    rawHost.W32(pFence, 0u)
    wr Mp.MP0_SMN_C2PMSG_67 32u
    let pspRetryOk =
        rawHost.R32(pShm + 4UL) = 0u &&
        rawHost.R32(pShm + 32UL) = 0xABu &&
        rawHost.R32(pFence) = 0x4502u

    // --- 2. Gmc VmView.WriteBytes sets LastFault on physical write failure (single & multi-page).
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let pW0 = 0x24000UL
    let pW1 = 0x25000UL
    setupMmGart [ (0, pW0); (1, pW1) ]
    let view = VmView(dev.Gmc.Mm, dev.Gmc.Mem, 0)
    rawHost.W32(pW0, 0x11223344u)
    failWriteAddr <- Some pW0
    let spOk = not (view.WriteBytes(0UL, [| 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |], 0, 4))
    let spFault = view.LastFault
    let spIntact = rawHost.R32(pW0) = 0x11223344u
    rawHost.W32(pW0 + 0xFFCUL, 0x55667788u)
    failWriteAddr <- Some pW1
    let mpBuf = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy; 0xCAuy; 0xFEuy; 0xBAuy; 0xBEuy |]
    let mpOk = not (view.WriteBytes(0xFFCUL, mpBuf, 0, 8))
    let mpFault = view.LastFault
    let mpRollback = rawHost.R32(pW0 + 0xFFCUL) = 0x55667788u
    failWriteAddr <- None
    let vmFaultOk =
        spOk && spIntact && spFault = $"physical write fault at 0x{pW0:x}" &&
        mpOk && mpRollback && mpFault = $"physical write fault at 0x{pW1:x}"

    // --- 3. PciConfig bounds / signed-overflow hardening.
    let pci = PciConfig()
    pci.Init()
    let beforePmcsr = pci.Read(0x54, 2)
    pci.Write(0x54, 0, 0xFFFFu)
    pci.Write(0x54, -1, 0xFFFFu)
    pci.Write(0x54, 5, 0xFFFFu)
    pci.Write(0x54, Int32.MaxValue, 0xFFFFu)
    pci.Write(0xFFE, 4, 0xFFFFu)
    let afterPmcsr = pci.Read(0x54, 2)
    let pciOk =
        pci.Read(0x50, 0).IsNone &&
        pci.Read(0x50, -1).IsNone &&
        pci.Read(0x50, 5).IsNone &&
        pci.Read(0x50, Int32.MaxValue).IsNone &&
        pci.Read(0xFFE, 4).IsNone &&
        pci.Read(0x50, 1) = Some 1u &&
        beforePmcsr = Some 0x0008u &&
        afterPmcsr = Some 0x0008u

    check (chipName + " Vega W45 QueryTa fence-fault rollback, WriteBytes LastFault & PciConfig bounds")
        (pspFaultOk && pspRetryOk && vmFaultOk && pciOk)
        ($"psp=({pspFaultOk}[w1={w1AfterFenceFault}],{pspRetryOk}[ret=0x{rawHost.R32(pShm + 32UL):x},f=0x{rawHost.R32(pFence):x}]) vm={vmFaultOk}[sp={spFault},mp={mpFault}] pci={pciOk}")

let private testNavi22W45Guards () =
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let mem = SparseNavi22Memory(12UL <<< 30)
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf = Array.zeroCreate<byte> 4
    let set off (v: uint32) =
        BitConverter.TryWriteBytes(Span(buf), v) |> ignore
        dev.BarWrite(5, off, buf, 4)
    let gcOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let gc1Off reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 1 reg) * 4UL
    let setDb barOff (v: uint64) =
        let b8 = Array.zeroCreate<byte> 8
        BitConverter.TryWriteBytes(Span(b8), v) |> ignore
        dev.BarWrite(2, barOff, b8, 8)

    // --- 1. runSdma ring step-limit (> 4096 NOPs + trailing FENCE directly on SDMA0 ring).
    let sRing = 0x200000UL
    let sFence = 0x220000UL
    let nopCount = 4100
    for i in 0 .. nopCount - 1 do
        mem.Write32(sRing + uint64 (i * 4), 0u) // SDMA_OP_NOP (1 dw)
    let fOff = uint64 (nopCount * 4)
    mem.Write32(sRing + fOff + 0UL, 5u) // SDMA_OP_FENCE
    mem.Write32(sRing + fOff + 4UL, uint32 sFence)
    mem.Write32(sRing + fOff + 8UL, uint32 (sFence >>> 32))
    mem.Write32(sRing + fOff + 12UL, 0x4545_BEEFu)
    mem.Write32(sFence, 0u)
    set (gc1Off Navi22Regs.SDMA0_UCODE_DATA) 1u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE) (uint32 (sRing >>> 8))
    set (gcOff Navi22Regs.SDMA0_GFX_RB_BASE_HI) (uint32 (sRing >>> 40))
    set (gcOff Navi22Regs.SDMA0_F32_CNTL) 0u
    // Ring size shift 13 -> 4 <<< 13 = 32768 bytes (8192 dw).
    set (gcOff Navi22Regs.SDMA0_GFX_RB_CNTL) ((13u <<< 1) ||| 1u)
    logs.Clear()
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR_HI) 0u
    set (gcOff Navi22Regs.SDMA0_GFX_RB_WPTR) (uint32 ((nopCount + 4) * 4))
    let sdmaP1Ok =
        dev.SdmaBlocked 0 && not (dev.SdmaFaulted 0) &&
        mem.Read32 sFence = 0u && dev.SdmaExecuted 0 = 4096L
    dev.PollSdma 0
    let sdmaP2Ok =
        not (dev.SdmaBlocked 0) && not (dev.SdmaFaulted 0) &&
        mem.Read32 sFence = 0x4545_BEEFu &&
        dev.SdmaExecuted 0 = 4101L && logs.Count = 0

    // --- 2. runMec KIQ deduplication: a self-remapping KIQ executes once per runMec pass.
    let kiqRing1 = 0x300000UL
    let kiqRing2 = 0x301000UL
    let kiqMqd2 = 0x302000UL
    let mark1 = 0x303000UL
    let mark2 = 0x303004UL
    let hqdOff reg = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 reg) * 4UL
    let pkt3 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let writeDataM (addr: uint64) (v: uint32) =
        [| pkt3 Navi22Regs.PACKET3_WRITE_DATA 3
           (5u <<< 8) // DST_SEL=memory
           uint32 addr
           uint32 (addr >>> 32)
           v |]
    let mapQueuePkt me pipe queue db (mqd: uint64) =
        let ctl = (1u <<< 29) ||| (uint32 (me - 1) <<< 18) ||| (uint32 pipe <<< 16) ||| (uint32 queue <<< 13)
        [| pkt3 Navi22Regs.PACKET3_MAP_QUEUES 5
           ctl
           uint32 (db <<< 2)
           uint32 mqd
           uint32 (mqd >>> 32)
           0u
           0u |]
    let writeDws baseA (dws: uint32[]) =
        dws |> Array.iteri (fun i d -> mem.Write32(baseA + uint64 (i * 4), d))
    let r1 = Array.append (writeDataM mark1 0x1111_2222u) (mapQueuePkt 1 0 0 0x100 kiqMqd2)
    let r2 = writeDataM mark2 0x3333_4444u
    writeDws kiqRing1 r1
    writeDws kiqRing2 r2
    // Build MQD2 pointing at kiqRing2 with wptr = r2.Length.
    let mqdBaseOff = 128UL * 4UL
    let hqdFieldOff reg = mqdBaseOff + uint64 (reg - Navi22Regs.CP_MQD_BASE_ADDR) * 4UL
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_BASE, uint32 (kiqRing2 >>> 8))
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_BASE_HI, uint32 (kiqRing2 >>> 40))
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_CONTROL, 6u) // 128 dw
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_RPTR, 0u)
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_WPTR_LO, uint32 r2.Length)
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_WPTR_HI, 0u)
    mem.Write32(kiqMqd2 + hqdFieldOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL, (0x100u <<< 2) ||| (1u <<< 30))
    mem.Write32(mark1, 0u)
    mem.Write32(mark2, 0u)
    // Configure KIQ at (1, 0, 0) via RLC_CP_SCHEDULERS (enable bit 7, me=1, pipe=0, q=0 -> 0xA0).
    set (gc1Off Navi22Regs.RLC_CP_SCHEDULERS) 0xA0u
    set (gcOff Navi22Regs.CP_MEC_CNTL) 0u
    set (hqdOff Navi22Regs.GRBM_GFX_CNTL) ((1u <<< 2) ||| 0u)
    set (hqdOff Navi22Regs.CP_HQD_PQ_BASE) (uint32 (kiqRing1 >>> 8))
    set (hqdOff Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (kiqRing1 >>> 40))
    set (hqdOff Navi22Regs.CP_HQD_PQ_CONTROL) 6u // 128 dw
    set (hqdOff Navi22Regs.CP_HQD_PQ_RPTR) 0u
    set (hqdOff Navi22Regs.CP_HQD_PQ_WPTR_LO) 0u
    set (hqdOff Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    set (hqdOff Navi22Regs.CP_HQD_PQ_DOORBELL_CONTROL) (0x100u <<< 2 ||| (1u <<< 30))
    set (hqdOff Navi22Regs.CP_HQD_ACTIVE) 1u
    logs.Clear()
    setDb (0x100UL * 4UL) (uint64 r1.Length)
    let kiqPass1Ok =
        mem.Read32 mark1 = 0x1111_2222u &&
        mem.Read32 mark2 = 0u
    dev.PollMec()
    let kiqPass2Ok =
        mem.Read32 mark2 = 0x3333_4444u &&
        logs.Count = 0

    check "Navi22 W45 runSdma step-limit resume & runMec KIQ dedup"
        (sdmaP1Ok && sdmaP2Ok && kiqPass1Ok && kiqPass2Ok)
        ($"sdma=({sdmaP1Ok}[blk={dev.SdmaBlocked 0},exec={dev.SdmaExecuted 0}],{sdmaP2Ok}[f=0x{mem.Read32 sFence:x}]) kiq=({kiqPass1Ok}[m1=0x{mem.Read32 mark1:x},m2=0x{mem.Read32 mark2:x}],{kiqPass2Ok}[logs={logs.Count}])")

let private testVegaW46Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let dev = AmdApu(opts, rawHost, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let rdBuf = Array.zeroCreate<byte> 4
    let wr bar (off: uint64) (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(bar, off, wrBuf, 4)
    let rd bar (off: uint64) =
        Array.Clear(rdBuf, 0, 4)
        dev.BarRead(bar, off, rdBuf, 4)
        BitConverter.ToUInt32(rdBuf, 0)
    let wrReg reg (v: uint32) = wr 5 (uint64 reg * 4UL) v
    let rdReg reg = rd 5 (uint64 reg * 4UL)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let devL = AmdApu(opts, host, clock)
    let wrL reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        devL.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)

    // --- 1. Device.fs BAR4 ioIndexHi & Nbio.fs MM_INDEX_HI must not wrap/alias register 0.
    dev.Reset()
    let origReg0 = 0x1357_2468u
    dev.Regs.[0] <- origReg0
    // (8UL <<< 31) >>> 2 = 0x1_0000_0000UL -> int truncates to 0 without bounds check!
    wr 4 0x18UL 8u
    wr 4 0x00UL 0u
    let bar4Rd = rd 4 0x04UL
    wr 4 0x04UL 0xAAAA_BBBBu
    let bar4Ok = bar4Rd = 0u && dev.Regs.[0] = origReg0

    wrReg Nbio.MM_INDEX_HI 8u
    wrReg Nbio.MM_INDEX 0u
    let nbioRd = rdReg Nbio.MM_DATA
    wrReg Nbio.MM_DATA 0xCCCC_DDDDu
    let nbioOk = nbioRd = 0u && dev.Regs.[0] = origReg0

    // Invalid sub-dword MMIO write lengths (0 and 5) must be ignored cleanly.
    let badBuf = [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
    dev.BarWrite(5, 0UL, badBuf, 0)
    dev.BarWrite(5, 0UL, badBuf, 5)
    let subDwOk = dev.Regs.[0] = origReg0

    // --- 2. PciConfig.HostOwned avoids signed off + len overflow.
    let pciHostOwnedOk =
        PciConfig.HostOwned(0x40, Int32.MaxValue) &&
        not (PciConfig.HostOwned(0xA0, 0)) &&
        not (PciConfig.HostOwned(0xA0, -4)) &&
        not (PciConfig.HostOwned(Int32.MaxValue, 4))

    // --- 3. Psp10 rolls back shm+32 (QUERY_TA) and shm+8 (non-QUERY_TA) on fence write fault.
    devL.Reset(); logMsgs.Clear(); devL.Lint.Reset()
    let ptMm = 0x10000UL
    let pRing = 0x20000UL
    let pCmd = 0x21000UL
    let pFence = 0x22000UL
    let pShm = 0x23000UL
    let setupMmGart (entries: (int * uint64) list) =
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 ptMm)
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 (uint32 (ptMm >>> 32))
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x1Fu
        wrL Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wrL Mmhub.VM_CONTEXT0_CNTL 1u
        for i in 0 .. 31 do rawHost.W64(ptMm + uint64 i * 8UL, 0UL)
        for idx, pa in entries do rawHost.W64(ptMm + uint64 idx * 8UL, pa ||| 1UL)
    setupMmGart [ (0, pRing); (1, pCmd); (2, pFence); (3, pShm) ]
    let clearCmd () = for i in 0 .. 255 do rawHost.W32(pCmd + uint64 (i * 4), 0u)
    let writePspFrame slot cmdMc fenceMc fenceVal =
        let off = uint64 (slot * 64)
        rawHost.W64(pRing + off + 0UL, cmdMc)
        rawHost.W64(pRing + off + 12UL, fenceMc)
        rawHost.W32(pRing + off + 20UL, fenceVal)
    wrL Mp.MP0_SMN_C2PMSG_69 0u
    wrL Mp.MP0_SMN_C2PMSG_70 0u
    wrL Mp.MP0_SMN_C2PMSG_71 0x1000u
    wrL Mp.MP0_SMN_C2PMSG_64 (2u <<< 16)
    let shmVa = 0x3000UL
    rawHost.W32(pShm + 0UL, 1u)
    rawHost.W32(pShm + 4UL, 1u)
    rawHost.W32(pShm + 8UL, 0u)
    rawHost.W32(pShm + 32UL, 0x1234_5678u)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 1u) // LOAD_TA
    rawHost.W32(pCmd + 36UL, 64u)
    rawHost.W64(pCmd + 44UL, shmVa)
    writePspFrame 0 0x1000UL 0x2000UL 0x4601u
    wrL Mp.MP0_SMN_C2PMSG_67 16u
    // QUERY_TA with unmapped fenceMc 0x5000UL -> rollback shm+4 AND shm+32.
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 1u)
    rawHost.W32(pCmd + 32UL, 1u)
    writePspFrame 1 0x1000UL 0x5000UL 0x4602u
    wrL Mp.MP0_SMN_C2PMSG_67 32u
    let pspQueryRbOk =
        rawHost.R32(pShm + 4UL) = 1u &&
        rawHost.R32(pShm + 32UL) = 0x1234_5678u
    // Map fence and retry QUERY_TA -> commits cleanly.
    rawHost.W64(ptMm + 5UL * 8UL, pFence ||| 1UL)
    rawHost.W32(pFence, 0u)
    wrL Mp.MP0_SMN_C2PMSG_67 32u
    let pspQueryRetryOk =
        rawHost.R32(pShm + 4UL) = 0u &&
        rawHost.R32(pShm + 32UL) = 0xABu &&
        rawHost.R32(pFence) = 0x4602u
    // Non-QUERY_TA (taCmd = 2) with unmapped fenceMc 0x6000UL -> rollback shm+8.
    rawHost.W32(pShm + 8UL, 0xDEAD_BEEFu)
    clearCmd ()
    rawHost.W32(pCmd + 8UL, 3u)
    rawHost.W32(pCmd + 28UL, 1u)
    rawHost.W32(pCmd + 32UL, 2u)
    writePspFrame 2 0x1000UL 0x6000UL 0x4603u
    wrL Mp.MP0_SMN_C2PMSG_67 48u
    let pspDtmRbOk = rawHost.R32(pShm + 8UL) = 0xDEAD_BEEFu
    rawHost.W64(ptMm + 6UL * 8UL, pFence ||| 1UL)
    rawHost.W32(pFence, 0u)
    wrL Mp.MP0_SMN_C2PMSG_67 48u
    let pspDtmRetryOk = rawHost.R32(pShm + 8UL) = 0u && rawHost.R32(pFence) = 0x4603u

    // --- 4. Sdma4 resumed IB fault stops execution before subsequent ring packets.
    devL.Reset(); logMsgs.Clear(); devL.Lint.Reset()
    let sRing = 0x30000UL
    let sIb = 0x31000UL
    let sFlag = 0x32000UL
    let sFence = 0x33000UL
    setupMmGart [ (0x10, sRing); (0x11, sIb); (0x12, sFlag); (0x13, sFence) ]
    // IB: POLL_REGMEM (mem, eq, va=0x12000, ref=1, mask=1), then FENCE to unmapped 0x15000.
    rawHost.W32(sFlag, 0u)
    rawHost.W32(sFence, 0u)
    let ibDws =
        [| (1u <<< 31) ||| (3u <<< 28) ||| 8u // POLL_REGMEM mem EQ
           0x12000u; 0u; 1u; 1u; 1u
           5u; 0x15000u; 0u; 0xBAD0_0001u |] // FENCE to unmapped page
    ibDws |> Array.iteri (fun i d -> rawHost.W32(sIb + uint64 (i * 4), d))
    // Ring: INDIRECT to 0x11000 (10 dw), then FENCE to mapped 0x13000.
    let ringDws =
        [| 4u; 0x11000u; 0u; uint32 ibDws.Length; 0u; 0u
           5u; 0x13000u; 0u; 0x4646_BEEFu |]
    ringDws |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    wrL Sdma0.SDMA0_UCODE_DATA 1u
    wrL Sdma0.SDMA0_GFX_RB_BASE (uint32 (0x10000UL >>> 8))
    wrL Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wrL Sdma0.SDMA0_GFX_IB_CNTL 1u
    wrL Sdma0.SDMA0_GFX_RB_CNTL ((10u <<< 1) ||| 1u) // 4 KiB ring
    wrL Sdma0.SDMA0_F32_CNTL 0u
    wrL Sdma0.SDMA0_GFX_RB_WPTR_HI 0u
    wrL Sdma0.SDMA0_GFX_RB_WPTR (uint32 (ringDws.Length * 4))
    let sdmaBlockedOk = not devL.Sdma.Faulted && rawHost.R32 sFence = 0u
    // Unblock POLL_REGMEM; IB resumes, hits FENCE fault at 0x15000, must NOT execute ring FENCE at 0x13000.
    rawHost.W32(sFlag, 1u)
    clock.Advance(20_000L)
    let sdmaResumeFaultOk = devL.Sdma.Faulted && rawHost.R32 sFence = 0u

    check (chipName + " Vega W46 BAR4/MM_INDEX_HI alias, HostOwned overflow, Psp10 TA rollback & Sdma4 IB resume fault")
        (bar4Ok && nbioOk && subDwOk && pciHostOwnedOk && pspQueryRbOk && pspQueryRetryOk && pspDtmRbOk && pspDtmRetryOk && sdmaBlockedOk && sdmaResumeFaultOk)
        ($"bar4={bar4Ok} nbio={nbioOk} subDw={subDwOk} pci={pciHostOwnedOk} psp=({pspQueryRbOk},{pspQueryRetryOk},{pspDtmRbOk},{pspDtmRetryOk}) sdma=({sdmaBlockedOk},{sdmaResumeFaultOk})")

let private testNavi22W46Guards () =
    let mem = SparseNavi22Memory(12UL <<< 30)
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let buf8 = Array.zeroCreate<byte> 8
    let barSize = uint64 dev.Chip.DoorbellBarSize
    dev.BarWrite(2, barSize, buf8, 8)
    dev.BarWrite(2, barSize - 4UL, buf8, 8)
    dev.BarWrite(2, 0xFFFFFFFFFFFFFFF8UL, buf8, 8)
    let oobLogs = logs |> Seq.filter (fun m -> m.Contains "BAR2 doorbell OOB write") |> Seq.length
    let oobOk = oobLogs = 3
    check "Navi22 W46 BAR2 doorbell OOB bounds guard"
        oobOk
        ($"oobLogs={oobLogs}")

let private testVegaW47Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let dev = AmdApu(opts, host, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let rdBuf = Array.zeroCreate<byte> 4
    let wr reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)
    let rd bar (off: uint64) =
        Array.Fill(rdBuf, 0xA5uy)
        dev.BarRead(bar, off, rdBuf, 4)
        BitConverter.ToUInt32(rdBuf, 0)

    // --- 1. Device.fs BAR5 mmioRead/mmioWrite reject out-of-range offsets without wrapping int.
    let origReg0 = 0x2468_1357u
    dev.Regs.[0] <- origReg0
    let wrapOff = 1UL <<< 34 // (wrapOff >>> 2) = 0x1_0000_0000UL -> truncates to int 0
    let wrapRd = rd 5 wrapOff
    BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), 0xDEAD_BEEFu) |> ignore
    dev.BarWrite(5, wrapOff, wrBuf, 4)
    let mmioBoundsOk = wrapRd = 0u && dev.Regs.[0] = origReg0

    // --- 2. Mmio.fs RegFile.Reset() resets UnclaimedCount.
    dev.Regs.Read(0x1F000) |> ignore
    let hadUnclaimed = dev.Regs.UnclaimedCount > 0
    dev.Reset()
    let unclaimedResetOk = hadUnclaimed && dev.Regs.UnclaimedCount = 0

    // --- 3. Gmc.fs VmHub.Reset() avoids SysHigh underflow when VramSize = 0UL.
    let zeroVramOpts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "0"; "--low-ram-mb"; "64" |]
    let zeroDev = AmdApu(zeroVramOpts, rawHost, clock)
    let sysLow = zeroDev.Regs.[Gc.MC_VM_SYSTEM_APERTURE_LOW_ADDR]
    let sysHigh = zeroDev.Regs.[Gc.MC_VM_SYSTEM_APERTURE_HIGH_ADDR]
    let gmcZeroVramOk = sysHigh >= sysLow

    let setupMmGart (entries: (int * uint64) list) =
        let pt = 0x08000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u

    let setupGfxGart (entries: (int * uint64) list) =
        let pt = 0x09000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u

    // --- 4. Sdma4 clears retrying on resumed IB fault so a later valid batch clears Faulted.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let sRing, sIb, sFlag, sFence = 0x30000UL, 0x31000UL, 0x32000UL, 0x33000UL
    setupMmGart [ (0x10, sRing); (0x11, sIb); (0x12, sFlag); (0x13, sFence) ]
    rawHost.W32(sFlag, 0u)
    rawHost.W32(sFence, 0u)
    let sdmaIb =
        [| (1u <<< 31) ||| (3u <<< 28) ||| 8u; 0x12000u; 0u; 1u; 1u; 1u
           5u; 0x15000u; 0u; 0xBAD0_0047u |] // FENCE fault on unmapped 0x15000
    sdmaIb |> Array.iteri (fun i d -> rawHost.W32(sIb + uint64 (i * 4), d))
    let sdmaRing1 = [| 4u; 0x11000u; 0u; uint32 sdmaIb.Length; 0u; 0u |]
    sdmaRing1 |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    wr Sdma0.SDMA0_UCODE_DATA 1u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (0x10000UL >>> 8))
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_IB_CNTL 1u
    wr Sdma0.SDMA0_GFX_RB_CNTL ((10u <<< 1) ||| 1u)
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR_HI 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sdmaRing1.Length * 4))
    clock.Advance(20_000L)
    rawHost.W32(sFlag, 1u)
    clock.Advance(20_000L)
    let sdmaFaultedAfterIb = dev.Sdma.Faulted
    let sdmaRing2 = [| 5u; 0x13000u; 0u; 0x4747_1111u |]
    let off2 = sdmaRing1.Length * 4
    sdmaRing2 |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (off2 + i * 4), d))
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (off2 + sdmaRing2.Length * 4))
    clock.Advance(20_000L)
    let sdmaRecoveredOk = sdmaFaultedAfterIb && not dev.Sdma.Faulted && rawHost.R32 sFence = 0x4747_1111u

    // --- 5. Gfx9 resumed IB fault stops runQueue (does not execute trailing ring packet) & CP_RB0_BASE clears AtomicReturn.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let gRing, gIb, gFlag, gFence, gAtom, gCopy = 0x40000UL, 0x41000UL, 0x42000UL, 0x43000UL, 0x44000UL, 0x45000UL
    setupGfxGart [ (0x10, gRing); (0x11, gIb); (0x12, gFlag); (0x13, gFence); (0x14, gAtom); (0x15, gCopy) ]
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    rawHost.W32(gFlag, 0u)
    rawHost.W32(gFence, 0u)
    rawHost.W32(gAtom, 0x55u)
    rawHost.W32(gCopy, 0x99u)
    let gfxIb =
        [| pm4 0x3Cu 4; (1u <<< 4) ||| 3u; 0x12000u; 0u; 1u; 1u // WAIT_REG_MEM mem EQ
           pm4 0x37u 3; (1u <<< 8); 0x19000u; 0u; 0xBAD0_0047u |] // WRITE_DATA to unmapped 0x19000
    gfxIb |> Array.iteri (fun i d -> rawHost.W32(gIb + uint64 (i * 4), d))
    let gfxRing1 =
        [| pm4 0x1Eu 7; 0x0Fu; 0x14000u; 0u; 1u; 0u; 0u; 0u; 0u // ATOMIC_MEM ADD -> AtomicReturn = 0x55
           pm4 0x3Fu 2; 0x11000u; 0u; uint32 gfxIb.Length        // INDIRECT_BUFFER
           pm4 0x37u 3; (1u <<< 8); 0x13000u; 0u; 0x4747_2222u |] // trailing ring write (must NOT run on IB resume fault)
    gfxRing1 |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_PFP_UCODE_DATA 1u
    wr Gc.CP_RB_VMID 0u
    wr Gc.CP_RB0_BASE (uint32 (0x10000UL >>> 8))
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB0_CNTL 9u // 1024 dw
    wr Gc.CP_ME_CNTL 0u
    wr Gc.CP_RB0_WPTR_HI 0u
    wr Gc.CP_RB0_WPTR (uint32 gfxRing1.Length)
    clock.Advance(20_000L)
    let gfxBlockedOk = not dev.Gfx.GfxFaulted && rawHost.R32 gFence = 0u
    rawHost.W32(gFlag, 1u)
    clock.Advance(20_000L)
    let gfxResumeFaultOk = dev.Gfx.GfxFaulted && rawHost.R32 gFence = 0u
    // Write CP_RB0_BASE to reset ring 0; AtomicReturn must be cleared to 0.
    wr Gc.CP_RB0_BASE (uint32 (0x10000UL >>> 8))
    let gfxRing2 =
        [| pm4 0x40u 4; 6u ||| (2u <<< 8); 0u; 0u; 0x15000u; 0u |] // COPY_DATA AtomicReturn -> gCopy
    gfxRing2 |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    wr Gc.CP_RB0_WPTR (uint32 gfxRing2.Length)
    clock.Advance(20_000L)
    let gfxAtomicResetOk = not dev.Gfx.GfxFaulted && rawHost.R32 gCopy = 0u

    // --- 6. Vcn1.Reset() clears per-instance unknown lint dedup set.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let vRing = 0x50000UL
    setupMmGart [ (0x10, vRing) ]
    rawHost.W32(vRing, 0x0000_0099u) // unmodelled VCN enc command 0x99
    let runVcnUnknown () =
        wr Vcn.UVD_SOFT_RESET 0u
        wr Vcn.UVD_VCPU_CNTL 0x200u
        wr Vcn.UVD_RB_BASE_LO 0x10000u
        wr Vcn.UVD_RB_BASE_HI 0u
        wr Vcn.UVD_RB_SIZE 16u
        wr Vcn.UVD_RB_RPTR 0u
        dev.Vcn.Firmware.Load()
        wr Vcn.UVD_RB_WPTR 1u
        clock.Advance(20_000L)
    runVcnUnknown ()
    let vcnLint1 = logMsgs |> Seq.filter (fun m -> m.Contains "enc_cmd_99" || m.Contains "command 0x99 not modelled") |> Seq.length
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0x10, vRing) ]
    runVcnUnknown ()
    let vcnLint2 = logMsgs |> Seq.filter (fun m -> m.Contains "enc_cmd_99" || m.Contains "command 0x99 not modelled") |> Seq.length
    let vcnResetOk = vcnLint1 > 0 && vcnLint2 > 0

    check (chipName + " Vega W47 BAR5 bounds, RegFile reset, GMC 0-VRAM, SDMA/GFX9 IB resume & VCN1 reset")
        (mmioBoundsOk && unclaimedResetOk && gmcZeroVramOk && sdmaRecoveredOk && gfxBlockedOk && gfxResumeFaultOk && gfxAtomicResetOk && vcnResetOk)
        ($"mmio={mmioBoundsOk} unclaimed={unclaimedResetOk} gmc0={gmcZeroVramOk} sdma={sdmaRecoveredOk} (afterIb={sdmaFaultedAfterIb},f={dev.Sdma.Faulted},fence=0x{rawHost.R32 sFence:x}) gfx=({gfxBlockedOk},{gfxResumeFaultOk},{gfxAtomicResetOk},copy=0x{rawHost.R32 gCopy:x}) vcn={vcnResetOk} ({vcnLint1},{vcnLint2})")

let private testNavi22W47Guards () =
    let mem = SparseNavi22Memory(12UL <<< 30)
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let wrBuf = Array.zeroCreate<byte> 4
    let rdBuf = Array.zeroCreate<byte> 4
    let wr5 off (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, wrBuf, 4)
    let rd5 off =
        Array.Fill(rdBuf, 0xA5uy)
        dev.BarRead(5, off, rdBuf, 4)
        BitConverter.ToUInt32(rdBuf, 0)
    let gcReg r = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 r) * 4UL
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // Setup GFX10 ring 0 and run SET_CONFIG_REG + SET_PREDICATION(false) + ATOMIC_MEM.
    let cpRb = 0x400000UL
    let predAddr = 0x402000UL
    let atomAddr = 0x402100UL
    mem.Write32(predAddr, 0u)
    mem.Write32(atomAddr, 0x77u)
    let cfgOff = Navi22Regs.PACKET3_SET_CONFIG_REG_START + 0x10
    let ringDws =
        [| pm4 Navi22Regs.PACKET3_SET_CONFIG_REG 1; 0x10u; 0xCAFE_1234u
           pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; uint32 atomAddr; uint32 (atomAddr >>> 32); 1u; 0u; 0u; 0u; 0u
           pm4 Navi22Regs.PACKET3_SET_PREDICATION 2; (4u <<< 16) ||| 0x100u; uint32 predAddr; uint32 (predAddr >>> 32) |]
    ringDws |> Array.iteri (fun i d -> mem.Write32(cpRb + uint64 (i * 4), d))
    wr5 (gcReg Navi22Regs.CP_RB_VMID) 0u
    wr5 (gcReg Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    wr5 (gcReg Navi22Regs.CP_RB0_BASE_HI) 0u
    wr5 (gcReg Navi22Regs.CP_RB0_CNTL) 9u
    wr5 (gcReg Navi22Regs.CP_RB_ACTIVE) 1u
    wr5 (gcReg Navi22Regs.CP_ME_CNTL) 0u
    wr5 (gcReg Navi22Regs.CP_RB0_WPTR_HI) 0u
    wr5 (gcReg Navi22Regs.CP_RB0_WPTR) (uint32 ringDws.Length)

    // 1. Aligned BAR5 read hits configRegs; unaligned (+2) and truncated (1UL<<34) must NOT alias.
    let cfgByteOff = uint64 cfgOff * 4UL
    let alignedRd = rd5 cfgByteOff
    let unalignedRd = rd5 (cfgByteOff + 2UL)
    let truncRd = rd5 ((1UL <<< 34) + cfgByteOff)
    let bar5AliasOk = alignedRd = 0xCAFE_1234u && unalignedRd = 0u && truncRd = 0u

    // 2. Writing CP_RB0_BASE resets CpGfxPredicate and CpAtomicReturn.
    let beforeResetOk = not dev.CpGfxPredicate && dev.CpAtomicReturn = 0x77UL
    wr5 (gcReg Navi22Regs.CP_RB0_BASE) (uint32 (cpRb >>> 8))
    let afterResetOk = dev.CpGfxPredicate && dev.CpAtomicReturn = 0UL

    check "Navi22 W47 BAR5 indirect alignment/truncation & CP_RB0_BASE reset"
        (bar5AliasOk && beforeResetOk && afterResetOk)
        ($"alias=({alignedRd:x},{unalignedRd:x},{truncRd:x}) before={beforeResetOk} after={afterResetOk}")

let private testVegaW48Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let dev = AmdApu(opts, host, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)
    let rd bar (off: uint64) =
        let buf = Array.create 4 0xA5uy
        dev.BarRead(bar, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)

    // --- 1. Device.fs BAR2/BAR4/BAR5 buffer-length & len guards.
    let b2 = Array.create 2 0xCCuy
    let b4 = Array.create 4 0xA5uy
    let b8 = Array.create 8 0x5Auy
    let b16 = Array.create 16 0x33uy
    dev.BarRead(2, 0UL, b4, -1)
    dev.BarRead(2, 0UL, b4, 16)
    let bar2ClearOk = b4 |> Array.forall ((=) 0uy)
    Array.Fill(b4, 0xA5uy)
    dev.BarRead(4, 0UL, b4, -1)
    dev.BarRead(4, 0UL, b4, 8)
    let bar4ClearOk = b4 |> Array.forall ((=) 0uy)
    BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), 0x1234u) |> ignore
    dev.BarWrite(4, 0UL, wrBuf, 4)
    dev.BarWrite(4, 0UL, b8, 8)
    dev.BarWrite(4, 0UL, b2, 4)
    let bar4WriteIgnoredOk = rd 4 0UL = 0x1234u
    dev.Regs.[0] <- 0x55AA_1234u
    dev.BarWrite(5, 0UL, b2, 8)
    let bar5WriteIgnoredOk = dev.Regs.[0] = 0x55AA_1234u
    wr Nbio.RCC_DOORBELL_APER_EN 1u
    logMsgs.Clear(); dev.Lint.Reset()
    dev.BarWrite(2, 0UL, b4, 8)
    dev.BarWrite(2, 0UL, b16, 16)
    let bar2OobLintOk = logMsgs |> Seq.exists (fun m -> m.Contains "doorbell_oob")
    let barGuardsOk = bar2ClearOk && bar4ClearOk && bar4WriteIgnoredOk && bar5WriteIgnoredOk && bar2OobLintOk

    let setupMmGart (entries: (int * uint64) list) =
        let pt = 0x08000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u

    let setupGfxGart (entries: (int * uint64) list) =
        let pt = 0x09000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u

    // --- 2. Sdma4 SDMA0_GFX_RB_BASE clears suspended IB so stale IB does not resume after reset.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let sRing, sIb, sFlag, sStaleFence, sNewFence = 0x30000UL, 0x31000UL, 0x32000UL, 0x33000UL, 0x34000UL
    setupMmGart [ (0x10, sRing); (0x11, sIb); (0x12, sFlag); (0x13, sStaleFence); (0x14, sNewFence) ]
    rawHost.W32(sFlag, 0u)
    rawHost.W32(sStaleFence, 0u)
    rawHost.W32(sNewFence, 0u)
    let sdmaIb =
        [| (1u <<< 31) ||| (3u <<< 28) ||| 8u; 0x12000u; 0u; 1u; 1u; 1u // POLL_REGMEM until sFlag = 1
           5u; 0x13000u; 0u; 0xDEAD_4848u |]                             // stale FENCE (must NOT execute)
    sdmaIb |> Array.iteri (fun i d -> rawHost.W32(sIb + uint64 (i * 4), d))
    let sdmaRing1 = [| 4u; 0x11000u; 0u; uint32 sdmaIb.Length; 0u; 0u |]
    sdmaRing1 |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    wr Sdma0.SDMA0_UCODE_DATA 1u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (0x10000UL >>> 8))
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_IB_CNTL 1u
    wr Sdma0.SDMA0_GFX_RB_CNTL ((10u <<< 1) ||| 1u)
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR_HI 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sdmaRing1.Length * 4))
    clock.Advance(20_000L)
    let busyWhileBlocked = (dev.Regs.Read(Sdma0.SDMA0_STATUS_REG) &&& 1u) = 0u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (0x10000UL >>> 8))
    wr Sdma0.SDMA0_GFX_RB_WPTR 0u
    let idleAfterBaseReset = (dev.Regs.Read(Sdma0.SDMA0_STATUS_REG) &&& 1u) = 1u
    rawHost.W32(sFlag, 1u)
    let sdmaRing2 = [| 5u; 0x14000u; 0u; 0x4848_0001u |]
    sdmaRing2 |> Array.iteri (fun i d -> rawHost.W32(sRing + uint64 (i * 4), d))
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sdmaRing2.Length * 4))
    clock.Advance(20_000L)
    let sdmaIbResetOk =
        busyWhileBlocked && idleAfterBaseReset &&
        rawHost.R32 sStaleFence = 0u && rawHost.R32 sNewFence = 0x4848_0001u

    // --- 3. Sdma4 & Gfx9 Reset() clear unknownOps dedup sets.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let uSdmaRing, uGfxRing = 0x35000UL, 0x36000UL
    setupMmGart [ (0x10, uSdmaRing) ]
    setupGfxGart [ (0x10, uGfxRing) ]
    rawHost.W32(uSdmaRing, 0x0000_0099u) // unmodelled SDMA header 0x99
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    rawHost.W32(uGfxRing, pm4 0xEEu 0)   // unmodelled PM4 opcode 0xEE
    rawHost.W32(uGfxRing + 4UL, 0u)
    let runUnknowns () =
        wr Sdma0.SDMA0_UCODE_DATA 1u
        wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (0x10000UL >>> 8))
        wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
        wr Sdma0.SDMA0_GFX_RB_CNTL ((10u <<< 1) ||| 1u)
        wr Sdma0.SDMA0_F32_CNTL 0u
        wr Sdma0.SDMA0_GFX_RB_WPTR_HI 0u
        wr Sdma0.SDMA0_GFX_RB_WPTR 4u
        wr Gc.CP_ME_RAM_DATA 1u
        wr Gc.CP_PFP_UCODE_DATA 1u
        wr Gc.CP_RB_VMID 0u
        wr Gc.CP_RB0_BASE (uint32 (0x10000UL >>> 8))
        wr Gc.CP_RB0_BASE_HI 0u
        wr Gc.CP_RB0_CNTL 9u
        wr Gc.CP_ME_CNTL 0u
        wr Gc.CP_RB0_WPTR_HI 0u
        wr Gc.CP_RB0_WPTR 2u
        clock.Advance(20_000L)
    runUnknowns ()
    let sdmaLint1 = logMsgs |> Seq.filter (fun m -> m.Contains "sdma_packet" && m.Contains "0x00000099") |> Seq.length
    let gfxLint1 = logMsgs |> Seq.filter (fun m -> m.Contains "pm4_opcode" && m.Contains "0xee") |> Seq.length
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0x10, uSdmaRing) ]
    setupGfxGart [ (0x10, uGfxRing) ]
    runUnknowns ()
    let sdmaLint2 = logMsgs |> Seq.filter (fun m -> m.Contains "sdma_packet" && m.Contains "0x00000099") |> Seq.length
    let gfxLint2 = logMsgs |> Seq.filter (fun m -> m.Contains "pm4_opcode" && m.Contains "0xee") |> Seq.length
    let unknownResetOk = sdmaLint1 > 0 && sdmaLint2 > 0 && gfxLint1 > 0 && gfxLint2 > 0

    // --- 4. Smu10 table transfer 64-bit address overflow lints.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let wmPage = 0x37000UL
    setupMmGart [ (0x10, wmPage) ]
    let sendSmu msg arg =
        wr Mp.MP1_SMN_C2PMSG_82 arg
        wr Mp.MP1_SMN_C2PMSG_66 msg
        dev.Regs.[Mp.MP1_SMN_C2PMSG_90]
    let setSmuAddr (a: uint64) =
        sendSmu Ppsmc.SetDriverDramAddrHigh (uint32 (a >>> 32)) |> ignore
        sendSmu Ppsmc.SetDriverDramAddrLow (uint32 a) |> ignore
    setSmuAddr 0xFFFF_FFFF_FFFF_FFC0UL
    let rDpm = sendSmu Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_DPMCLOCKS
    let rWmRd = sendSmu Ppsmc.TransferTableDram2Smu Smu10Tables.TABLE_WATERMARKS
    setSmuAddr 0x10000UL
    let rWmLoad = sendSmu Ppsmc.TransferTableDram2Smu Smu10Tables.TABLE_WATERMARKS
    setSmuAddr 0xFFFF_FFFF_FFFF_FFC0UL
    let rWmWr = sendSmu Ppsmc.TransferTableSmu2Dram Smu10Tables.TABLE_WATERMARKS
    let smuOvOk =
        rDpm = Ppsmc.Result_Failed &&
        rWmRd = Ppsmc.Result_Failed &&
        rWmLoad = Ppsmc.Result_OK &&
        rWmWr = Ppsmc.Result_Failed &&
        (logMsgs |> Seq.exists (fun m -> m.Contains "smu_table_fault" && m.Contains "TABLE_DPMCLOCKS address overflow")) &&
        (logMsgs |> Seq.exists (fun m -> m.Contains "smu_table_fault" && m.Contains "TABLE_WATERMARKS read address overflow")) &&
        (logMsgs |> Seq.exists (fun m -> m.Contains "smu_table_fault" && m.Contains "TABLE_WATERMARKS address overflow"))

    // --- 5. Dcn1.Reset() with Scanout=true and 0-VRAM avoids FB_TOP underflow.
    let zOpts = { opts with VramMb = 0; Scanout = true }
    let zDev = AmdApu(zOpts, rawHost, clock)
    let fbBaseReg = Chips.reg zDev.Chip HwIp.DCE 2 0x493
    let fbTopReg = Chips.reg zDev.Chip HwIp.DCE 2 0x494
    let dcnZeroVramOk = zDev.Regs.[fbTopReg] >= zDev.Regs.[fbBaseReg]

    check (chipName + " Vega W48 BAR guards, SDMA IB base reset, unknownOps reset, SMU10 overflow & DCN1 0-VRAM")
        (barGuardsOk && sdmaIbResetOk && unknownResetOk && smuOvOk && dcnZeroVramOk)
        ($"bars=({bar2ClearOk},{bar4ClearOk},{bar4WriteIgnoredOk},{bar5WriteIgnoredOk},{bar2OobLintOk}) sdmaIb={sdmaIbResetOk} (busy={busyWhileBlocked},idle={idleAfterBaseReset},stale=0x{rawHost.R32 sStaleFence:x},new=0x{rawHost.R32 sNewFence:x}) unk={unknownResetOk} ({sdmaLint1},{sdmaLint2},{gfxLint1},{gfxLint2}) smu={smuOvOk} ({rDpm:x},{rWmRd:x},{rWmLoad:x},{rWmWr:x}) dcn0={dcnZeroVramOk}")

let private testNavi22W48Guards () =
    let mem = SparseNavi22Memory(12UL <<< 30)
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr5 off (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, wrBuf, 4)
    let rd5 off =
        let buf = Array.create 4 0xA5uy
        dev.BarRead(5, off, buf, 4)
        BitConverter.ToUInt32(buf, 0)
    let gcReg r = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 r) * 4UL
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // --- 1. Navi22 BAR2/BAR5 buffer-length & len bounds guards.
    let b2 = Array.create 2 0xCCuy
    let b4 = Array.create 4 0xA5uy
    dev.BarRead(5, 0UL, b4, -1)
    dev.BarRead(5, 0UL, b4, 16)
    dev.BarRead(5, 0UL, b2, 4)
    wr5 0UL 0x1122_3344u
    dev.BarWrite(5, 0UL, b2, 4)
    dev.BarWrite(2, 0UL, b4, 8)
    let barBoundsOk =
        (b4 |> Array.forall ((=) 0uy)) &&
        (b2 |> Array.forall ((=) 0uy)) &&
        rd5 0UL = 0x1122_3344u

    // --- 2. unmapHqdQueue clears stale q.Faulted before MQD writeback.
    let hqdRb = 0x410000UL
    let mqd = 0x412000UL
    let badAddr = 0xDEAD_0000_0000UL
    let ringDws =
        [| pm4 Navi22Regs.PACKET3_WRITE_DATA 3; (2u <<< 8); uint32 badAddr; uint32 (badAddr >>> 32); 0x4848u |]
    ringDws |> Array.iteri (fun i d -> mem.Write32(hqdRb + uint64 (i * 4), d))
    let selectMec me pipe queue = ((uint32 me &&& 3u) <<< 2) ||| (uint32 pipe &&& 3u) ||| ((uint32 queue &&& 7u) <<< 8)
    wr5 (gcReg Navi22Regs.CP_MEC_CNTL) 0u
    wr5 (gcReg Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    wr5 (gcReg Navi22Regs.CP_MQD_BASE_ADDR) (uint32 mqd)
    wr5 (gcReg Navi22Regs.CP_MQD_BASE_ADDR_HI) (uint32 (mqd >>> 32))
    wr5 (gcReg Navi22Regs.CP_HQD_VMID) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hqdRb >>> 8))
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hqdRb >>> 40))
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_CONTROL) 9u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_RPTR) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_WPTR_LO) (uint32 ringDws.Length)
    wr5 (gcReg Navi22Regs.CP_HQD_ACTIVE) 1u
    let faultedBeforeUnmap = dev.HqdFaulted(1, 0, 0)
    wr5 (gcReg Navi22Regs.CP_HQD_DEQUEUE_REQUEST) 1u
    let clearedAfterUnmap = not (dev.HqdActive(1, 0, 0)) && not (dev.HqdFaulted(1, 0, 0))
    let hqdUnmapOk = faultedBeforeUnmap && clearedAfterUnmap

    check "Navi22 W48 BAR buffer bounds & unmapHqdQueue fault clear"
        (barBoundsOk && hqdUnmapOk)
        ($"bars={barBoundsOk} hqdUnmap=({faultedBeforeUnmap},{clearedAfterUnmap})")

let private testVegaW49Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let dev = AmdApu(opts, host, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)

    let setupMmGart (entries: (int * uint64) list) =
        let pt = 0x08000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u

    let setupGfxGart (entries: (int * uint64) list) =
        let pt = 0x09000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u

    // --- 1. Smu10.Reset() clears Messages and Unknown counters.
    wr Mp.MP1_SMN_C2PMSG_82 0u
    wr Mp.MP1_SMN_C2PMSG_66 0xFFu
    let smuDirtyOk = dev.Smu.Messages = 1 && dev.Smu.Unknown = 1 && not dev.Passed
    dev.Reset()
    let smuResetOk = smuDirtyOk && dev.Smu.Messages = 0 && dev.Smu.Unknown = 0

    // --- 2. Sdma4.run() clears retrying when fetchRing() returns None.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0x10, 0x10000UL); (0x11, 0x11000UL); (0x12, 0x12000UL) ]
    wr Sdma0.SDMA0_UCODE_DATA 1u
    let sRb = 0x10000UL
    let sPoll = 0x11000UL
    let sFence = 0x12000UL
    let sDws =
        [| 8u ||| (3u <<< 28) ||| (1u <<< 31); uint32 sPoll; uint32 (sPoll >>> 32); 1u; 1u; 0u
           5u; uint32 sFence; uint32 (sFence >>> 32); 0xCAFE_4949u |]
    sDws |> Array.iteri (fun i d -> rawHost.W32(sRb + uint64 (i * 4), d))
    rawHost.W32(sPoll, 0u)
    rawHost.W32(sFence, 0u)
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (sRb >>> 8))
    wr Sdma0.SDMA0_GFX_RB_CNTL (1u ||| (8u <<< 1))
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sDws.Length * 4))
    clock.Advance 2000L
    let sdmaBlockedBefore = not dev.Sdma.Faulted && rawHost.R32 sFence = 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sDws.Length * 4 + 1))
    clock.Advance 5000L
    let sdmaFaultedOnFetchNone = dev.Sdma.Faulted
    rawHost.W32(sPoll, 1u)
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sDws.Length * 4))
    clock.Advance 5000L
    let sdmaClearedAfterRecovery = not dev.Sdma.Faulted && rawHost.R32 sFence = 0xCAFE_4949u
    let sdmaRetryResetOk = sdmaBlockedBefore && sdmaFaultedOnFetchNone && sdmaClearedAfterRecovery

    // --- 3. Gfx9.runQueue() clears q.Retrying on WrappedRingFetch.ReadFault.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupGfxGart [ (0x20, 0x20000UL); (0x21, 0x21000UL); (0x22, 0x22000UL) ]
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_PFP_UCODE_DATA 1u
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)
    let gRb = 0x20000UL
    let gWait = 0x21000UL
    let gOut = 0x22000UL
    let gDws =
        [| pm4 0x3Cu 5; 3u ||| (1u <<< 4); uint32 gWait; uint32 (gWait >>> 32); 1u; 1u; 0u
           pm4 0x37u 3; (2u <<< 8); uint32 gOut; uint32 (gOut >>> 32); 0xBEEF_4949u |]
    gDws |> Array.iteri (fun i d -> rawHost.W32(gRb + uint64 (i * 4), d))
    rawHost.W32(gWait, 0u)
    rawHost.W32(gOut, 0u)
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB0_BASE (uint32 (gRb >>> 8))
    wr Gc.CP_RB0_CNTL 7u
    wr Gc.CP_ME_CNTL 0u
    wr Gc.CP_RB0_WPTR (uint32 gDws.Length)
    clock.Advance 2000L
    let gfxBlockedBefore = not dev.Gfx.GfxFaulted && rawHost.R32 gOut = 0u
    wr Gc.CP_RB0_BASE_HI 0x100u
    clock.Advance 5000L
    let gfxFaultedOnReadFault = dev.Gfx.GfxFaulted
    wr Gc.CP_RB0_BASE_HI 0u
    rawHost.W32(gWait, 1u)
    wr Gc.CP_ME_CNTL 0u
    clock.Advance 5000L
    let gfxClearedAfterRecovery = not dev.Gfx.GfxFaulted && rawHost.R32 gOut = 0xBEEF_4949u
    let gfxRetryResetOk = gfxBlockedBefore && gfxFaultedOnReadFault && gfxClearedAfterRecovery

    check (chipName + " Vega W49 SMU10 reset & SDMA4/GFX9 stale retrying clear")
        (smuResetOk && sdmaRetryResetOk && gfxRetryResetOk)
        ($"smu=({smuDirtyOk},{smuResetOk}) sdma=({sdmaBlockedBefore},{sdmaFaultedOnFetchNone},{sdmaClearedAfterRecovery},out=0x{rawHost.R32 sFence:x}) gfx=({gfxBlockedBefore},{gfxFaultedOnReadFault},{gfxClearedAfterRecovery},out=0x{rawHost.R32 gOut:x})")

let private testNavi22W49Guards () =
    let mem = SparseNavi22Memory(12UL <<< 30)
    let logs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logs.Add msg }
    let dev = Navi22(host, None, ReadOnlyMemory<byte>.Empty, true)
    dev.AttachMemory(mem)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr5 off (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, off, wrBuf, 4)
    let gcReg r = uint64 (Chips.reg Chips.navi22 HwIp.GC 0 r) * 4UL
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // unmapHqdQueue clears stale q.AtomicReturn immediately on dequeue.
    let hqdRb = 0x418000UL
    let mqd = 0x41A000UL
    let atomAddr = 0x41C000UL
    mem.Write32(atomAddr, 0x55u)
    let ringDws =
        [| pm4 Navi22Regs.PACKET3_ATOMIC_MEM 7; 0x0Fu; uint32 atomAddr; uint32 (atomAddr >>> 32); 1u; 0u; 0u; 0u; 0u |]
    ringDws |> Array.iteri (fun i d -> mem.Write32(hqdRb + uint64 (i * 4), d))
    let selectMec me pipe queue = ((uint32 me &&& 3u) <<< 2) ||| (uint32 pipe &&& 3u) ||| ((uint32 queue &&& 7u) <<< 8)
    wr5 (gcReg Navi22Regs.CP_MEC_CNTL) 0u
    wr5 (gcReg Navi22Regs.GRBM_GFX_CNTL) (selectMec 1 0 0)
    wr5 (gcReg Navi22Regs.CP_MQD_BASE_ADDR) (uint32 mqd)
    wr5 (gcReg Navi22Regs.CP_MQD_BASE_ADDR_HI) (uint32 (mqd >>> 32))
    wr5 (gcReg Navi22Regs.CP_HQD_VMID) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_BASE) (uint32 (hqdRb >>> 8))
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_BASE_HI) (uint32 (hqdRb >>> 40))
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_CONTROL) 9u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_RPTR) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_WPTR_HI) 0u
    wr5 (gcReg Navi22Regs.CP_HQD_PQ_WPTR_LO) (uint32 ringDws.Length)
    wr5 (gcReg Navi22Regs.CP_HQD_ACTIVE) 1u
    let beforeVal = dev.HqdAtomicReturn(1, 0, 0)
    let memAfter = mem.Read32(atomAddr)
    wr5 (gcReg Navi22Regs.CP_HQD_DEQUEUE_REQUEST) 1u
    let afterVal = dev.HqdAtomicReturn(1, 0, 0)
    let ok = beforeVal = 0x55UL && memAfter = 0x56u && not (dev.HqdActive(1, 0, 0)) && afterVal = 0UL
    check "Navi22 W49 unmapHqdQueue AtomicReturn clear" ok
        ($"before=0x{beforeVal:x} mem=0x{memAfter:x} active={dev.HqdActive(1, 0, 0)} after=0x{afterVal:x}")

let private testVegaW50Guards (chipName: string) =
    let logMsgs = ResizeArray<string>()
    let rawHost = TestHost(4 * 1048576)
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let clock = ManualClock()
    let host =
        { new IAmdHost with
            member _.DmaRead(a, b, o, l) = (rawHost :> IAmdHost).DmaRead(a, b, o, l)
            member _.DmaWrite(a, b, o, l) = (rawHost :> IAmdHost).DmaWrite(a, b, o, l)
            member _.RaiseVector v = (rawHost :> IAmdHost).RaiseVector v
            member _.IrqMode() = (rawHost :> IAmdHost).IrqMode()
            member _.SetIntx s = (rawHost :> IAmdHost).SetIntx s
            member _.Log(_, msg) = logMsgs.Add msg }
    let dev = AmdApu(opts, host, clock)
    let wrBuf = Array.zeroCreate<byte> 4
    let wr reg (v: uint32) =
        BitConverter.TryWriteBytes(Span(wrBuf, 0, 4), v) |> ignore
        dev.BarWrite(5, uint64 reg * 4UL, wrBuf, 4)
    let setupMmGart (entries: (int * uint64) list) =
        let pt = 0x08000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Mmhub.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Mmhub.VM_CONTEXT0_CNTL 1u
    let setupGfxGart (entries: (int * uint64) list) =
        let pt = 0x09000UL
        for i in 0 .. 63 do rawHost.W64(pt + uint64 (i * 8), 0UL)
        for idx, phys in entries do rawHost.W64(pt + uint64 (idx * 8), phys ||| 1UL)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 (uint32 pt)
        wr Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 0x3Fu
        wr Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 0u
        wr Gc.VM_CONTEXT0_CNTL 1u
    let pm4 op cnt = (3u <<< 30) ||| (uint32 cnt <<< 16) ||| (op <<< 8)

    // --- 1. Ih4.Reset() clears Posted and Dropped counters.
    dev.Ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    wr Osssys.IH_RB_BASE (uint32 (0x0A000UL >>> 8))
    wr Osssys.IH_RB_BASE_HI 0u
    wr Osssys.IH_RB_RPTR 0u
    wr Osssys.IH_RB_WPTR 0u
    wr Osssys.IH_RB_CNTL (1u ||| (4u <<< 1) ||| (1u <<< 17))
    dev.Ih.Post(Iv.make IhClient.GRBM_CP 181 0)
    let ihDirtyOk = dev.Ih.Posted = 1L && dev.Ih.Dropped = 1L
    dev.Reset()
    let ihResetOk = ihDirtyOk && dev.Ih.Posted = 0L && dev.Ih.Dropped = 0L

    // --- 2. Vcn1.Reset() clears Fences and Messages counters.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let vRing = 0x10000UL
    let vFence = 0x11000UL
    setupMmGart [ (0x10, vRing); (0x11, vFence) ]
    let encDws = [| 2u; 0u; 0u; 0u; 0u; 3u; uint32 vFence; 0u; 0x5050_5050u |]
    encDws |> Array.iteri (fun i d -> rawHost.W32(vRing + uint64 (i * 4), d))
    rawHost.W32(vFence, 0u)
    wr Vcn.UVD_SOFT_RESET 0u
    wr Vcn.UVD_VCPU_CNTL 0x200u
    wr Vcn.UVD_RB_BASE_LO 0x10000u
    wr Vcn.UVD_RB_BASE_HI 0u
    wr Vcn.UVD_RB_SIZE 16u
    wr Vcn.UVD_RB_RPTR 0u
    dev.Vcn.Firmware.Load()
    wr Vcn.UVD_RB_WPTR (uint32 encDws.Length)
    clock.Advance 5000L
    let vcnDirtyOk = dev.Vcn.Messages = 1L && dev.Vcn.Fences = 1L && rawHost.R32 vFence = 0x5050_5050u
    dev.Reset()
    let vcnResetOk = vcnDirtyOk && dev.Vcn.Messages = 0L && dev.Vcn.Fences = 0L

    // --- 3. Sdma4.Reset() clears Executed and Traps counters.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let sRing = 0x12000UL
    setupMmGart [ (0x12, sRing) ]
    rawHost.W32(sRing, 6u)
    rawHost.W32(sRing + 4UL, 0u)
    wr Sdma0.SDMA0_CNTL 1u
    wr Sdma0.SDMA0_UCODE_DATA 1u
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (sRing >>> 8))
    wr Sdma0.SDMA0_GFX_RB_CNTL (1u ||| (8u <<< 1))
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR 8u
    clock.Advance 5000L
    let sdmaDirtyOk = dev.Sdma.Executed = 1L && dev.Sdma.Traps = 1L
    dev.Reset()
    let sdmaResetOk = sdmaDirtyOk && dev.Sdma.Executed = 0L && dev.Sdma.Traps = 0L

    // --- 4. Gfx9.Reset() clears Packets and Eops counters.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let gRing = 0x13000UL
    let gOut = 0x14000UL
    setupGfxGart [ (0x13, gRing); (0x14, gOut) ]
    let gEopDws = [| pm4 0x49u 5; 0u; (1u <<< 29) ||| (1u <<< 24); uint32 gOut; 0u; 0x1234u; 0u |]
    gEopDws |> Array.iteri (fun i d -> rawHost.W32(gRing + uint64 (i * 4), d))
    wr Gc.CP_INT_CNTL_RING0 (1u <<< 26)
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_PFP_UCODE_DATA 1u
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB0_BASE (uint32 (gRing >>> 8))
    wr Gc.CP_RB0_CNTL 7u
    wr Gc.CP_ME_CNTL 0u
    wr Gc.CP_RB0_WPTR (uint32 gEopDws.Length)
    clock.Advance 5000L
    let gfxDirtyOk = dev.Gfx.Packets = 1L && dev.Gfx.Eops = 1L
    dev.Reset()
    let gfxResetOk = gfxDirtyOk && dev.Gfx.Packets = 0L && dev.Gfx.Eops = 0L

    // --- 5. Sdma4.runIb() detects/aborts on IB fault even when faulted=true from prior ring fault,
    //        and preserves faulted=true when a clean IB runs after a prior ring fault.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let sRb = 0x15000UL
    let sIb = 0x16000UL
    let sIbFence = 0x17000UL
    let sRingFence = 0x18000UL
    let unmapped = 0x3F000UL
    setupMmGart [ (0x15, sRb); (0x16, sIb); (0x17, sIbFence); (0x18, sRingFence) ]
    // IB pkt 0 faults (unmapped fence -> Done); IB pkt 1 must NOT execute.
    let sIbDws =
        [| 5u; uint32 unmapped; 0u; 0xDEADu
           5u; uint32 sIbFence; 0u; 0xBAD1_5050u |]
    sIbDws |> Array.iteri (fun i d -> rawHost.W32(sIb + uint64 (i * 4), d))
    // Ring pkt 0 faults (sets faulted=true, returns Done); pkt 1 launches IB; pkt 2 must NOT execute.
    let sRbDws =
        [| 5u; uint32 unmapped; 0u; 0xBEEFu
           4u; uint32 sIb; 0u; uint32 sIbDws.Length; 0u; 0u
           5u; uint32 sRingFence; 0u; 0xBAD2_5050u |]
    sRbDws |> Array.iteri (fun i d -> rawHost.W32(sRb + uint64 (i * 4), d))
    rawHost.W32(sIbFence, 0u); rawHost.W32(sRingFence, 0u)
    wr Sdma0.SDMA0_UCODE_DATA 1u
    wr Sdma0.SDMA0_GFX_IB_CNTL 1u
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (sRb >>> 8))
    wr Sdma0.SDMA0_GFX_RB_CNTL (1u ||| (8u <<< 1))
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sRbDws.Length * 4))
    clock.Advance 5000L
    let sdmaIbAbortOk = dev.Sdma.Faulted && rawHost.R32 sIbFence = 0u && rawHost.R32 sRingFence = 0u

    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupMmGart [ (0x15, sRb); (0x16, sIb); (0x17, sIbFence); (0x18, sRingFence) ]
    let sCleanIb = [| 5u; uint32 sIbFence; 0u; 0x600D_5050u |]
    sCleanIb |> Array.iteri (fun i d -> rawHost.W32(sIb + uint64 (i * 4), d))
    let sRbCleanIb =
        [| 5u; uint32 unmapped; 0u; 0xBEEFu
           4u; uint32 sIb; 0u; uint32 sCleanIb.Length; 0u; 0u
           5u; uint32 sRingFence; 0u; 0x600D_5051u |]
    sRbCleanIb |> Array.iteri (fun i d -> rawHost.W32(sRb + uint64 (i * 4), d))
    rawHost.W32(sIbFence, 0u); rawHost.W32(sRingFence, 0u)
    wr Sdma0.SDMA0_UCODE_DATA 1u
    wr Sdma0.SDMA0_GFX_IB_CNTL 1u
    wr Sdma0.SDMA0_GFX_RB_BASE_HI 0u
    wr Sdma0.SDMA0_GFX_RB_BASE (uint32 (sRb >>> 8))
    wr Sdma0.SDMA0_GFX_RB_CNTL (1u ||| (8u <<< 1))
    wr Sdma0.SDMA0_F32_CNTL 0u
    wr Sdma0.SDMA0_GFX_RB_WPTR (uint32 (sRbCleanIb.Length * 4))
    clock.Advance 5000L
    let sdmaPriorPreservedOk = dev.Sdma.Faulted && rawHost.R32 sIbFence = 0x600D_5050u && rawHost.R32 sRingFence = 0x600D_5051u

    // --- 6. Gfx9.runQueue() detects IB fault even when q.Faulted=true from prior ring fault
    //        (both direct launch and resumed blocked IB).
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    let gRb2 = 0x20000UL
    let gIb2 = 0x21000UL
    let gWait2 = 0x22000UL
    let gRingOut2 = 0x23000UL
    let gUnmapped = 0x3F000UL
    setupGfxGart [ (0x20, gRb2); (0x21, gIb2); (0x22, gWait2); (0x23, gRingOut2) ]
    // Direct IB fault after prior ring RELEASE_MEM fault (Ok-returning).
    let gIbFaultDws = [| pm4 0x49u 5; 0u; (1u <<< 29); uint32 gUnmapped; 0u; 0xDEADu; 0u |]
    gIbFaultDws |> Array.iteri (fun i d -> rawHost.W32(gIb2 + uint64 (i * 4), d))
    let gRbFaultDws =
        [| pm4 0x49u 5; 0u; (1u <<< 29); uint32 gUnmapped; 0u; 0xBEEFu; 0u
           pm4 0x3Fu 3; uint32 gIb2; 0u; uint32 gIbFaultDws.Length
           pm4 0x37u 3; (2u <<< 8); uint32 gRingOut2; 0u; 0xBAD1_5050u |]
    gRbFaultDws |> Array.iteri (fun i d -> rawHost.W32(gRb2 + uint64 (i * 4), d))
    rawHost.W32(gRingOut2, 0u)
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_PFP_UCODE_DATA 1u
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB0_BASE (uint32 (gRb2 >>> 8))
    wr Gc.CP_RB0_CNTL 7u
    wr Gc.CP_ME_CNTL 0u
    wr Gc.CP_RB0_WPTR (uint32 gRbFaultDws.Length)
    clock.Advance 5000L
    let gfxDirectIbStopOk = dev.Gfx.GfxFaulted && rawHost.R32 gRingOut2 = 0u

    // Resumed blocked IB fault after prior ring RELEASE_MEM fault.
    dev.Reset(); logMsgs.Clear(); dev.Lint.Reset()
    setupGfxGart [ (0x20, gRb2); (0x21, gIb2); (0x22, gWait2); (0x23, gRingOut2) ]
    let gIbWaitFaultDws =
        [| pm4 0x3Cu 5; 3u ||| (1u <<< 4); uint32 gWait2; 0u; 1u; 1u; 0u
           pm4 0x49u 5; 0u; (1u <<< 29); uint32 gUnmapped; 0u; 0xDEADu; 0u |]
    gIbWaitFaultDws |> Array.iteri (fun i d -> rawHost.W32(gIb2 + uint64 (i * 4), d))
    let gRbWaitDws =
        [| pm4 0x49u 5; 0u; (1u <<< 29); uint32 gUnmapped; 0u; 0xBEEFu; 0u
           pm4 0x3Fu 3; uint32 gIb2; 0u; uint32 gIbWaitFaultDws.Length
           pm4 0x37u 3; (2u <<< 8); uint32 gRingOut2; 0u; 0xBAD2_5050u |]
    gRbWaitDws |> Array.iteri (fun i d -> rawHost.W32(gRb2 + uint64 (i * 4), d))
    rawHost.W32(gWait2, 0u); rawHost.W32(gRingOut2, 0u)
    wr Gc.CP_ME_RAM_DATA 1u
    wr Gc.CP_PFP_UCODE_DATA 1u
    wr Gc.CP_RB0_BASE_HI 0u
    wr Gc.CP_RB0_BASE (uint32 (gRb2 >>> 8))
    wr Gc.CP_RB0_CNTL 7u
    wr Gc.CP_ME_CNTL 0u
    wr Gc.CP_RB0_WPTR (uint32 gRbWaitDws.Length)
    clock.Advance 2000L
    let gfxResumedBefore = dev.Gfx.GfxFaulted && rawHost.R32 gRingOut2 = 0u
    rawHost.W32(gWait2, 1u)
    clock.Advance 5000L
    let gfxResumedIbStopOk = gfxResumedBefore && dev.Gfx.GfxFaulted && rawHost.R32 gRingOut2 = 0u

    check (chipName + " Vega W50 counter resets & SDMA4/GFX9 IB fault-masking fix")
        (ihResetOk && vcnResetOk && sdmaResetOk && gfxResetOk && sdmaIbAbortOk && sdmaPriorPreservedOk && gfxDirectIbStopOk && gfxResumedIbStopOk)
        ($"ih=({ihDirtyOk},{ihResetOk}) vcn=({vcnDirtyOk},{vcnResetOk}) sdma=({sdmaDirtyOk},{sdmaResetOk}) gfx=({gfxDirtyOk},{gfxResetOk}) sdmaIb=({sdmaIbAbortOk},{sdmaPriorPreservedOk}) gfxIb=({gfxDirectIbStopOk},{gfxResumedIbStopOk})")

/// Divergences found by the Linux oracle (run_oracle.sh, stock amdgpu v7.0).
let private testVegaLinuxOracleRegressions (chipName: string) =
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
    let host = TestHost(64 * 1048576)
    let clock = ManualClock()
    let dev = AmdApu(opts, host, clock)
    let regs = dev.Regs
    let lintBefore = dev.Lint.Count
    let step () = for _ in 1 .. 8 do clock.Advance 2_000_000L

    // Flat tables: VMID 0 maps ring/IB/data; VMID 3 maps the IB, data and CSA.
    let pt0, pt3 = 0x12_0000UL, 0x12_8000UL
    let pRing, pIb, pData, pCsa = 0x12_1000UL, 0x12_2000UL, 0x12_3000UL, 0x12_4000UL
    let context vmid (table: uint64) lastPfn =
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_LO32 + 2 * vmid, uint32 table)
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_BASE_ADDR_HI32 + 2 * vmid, 0u)
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_LO32 + 2 * vmid, 0u)
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_START_ADDR_HI32 + 2 * vmid, 0u)
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_LO32 + 2 * vmid, lastPfn)
        regs.Write(Gc.VM_CONTEXT0_PAGE_TABLE_END_ADDR_HI32 + 2 * vmid, 0u)
        regs.Write(Gc.VM_CONTEXT0_CNTL + vmid, 1u)
    [ pRing; pIb; pData ] |> List.iteri (fun i p -> host.W64(pt0 + uint64 (8 * i), p ||| 1UL))
    host.W64(pt3 + 8UL, pIb ||| 1UL)
    host.W64(pt3 + 16UL, pData ||| 1UL)
    host.W64(pt3 + 24UL, pCsa ||| 1UL)
    context 0 pt0 2u
    context 3 pt3 3u

    let mutable wptr = 0
    let hdr op (body: uint32[]) = Array.append [| (3u <<< 30) ||| (uint32 (body.Length - 1) <<< 16) ||| (op <<< 8) |] body
    let start () =
        regs.Write(Gc.CP_PFP_UCODE_DATA, 1u)
        regs.Write(Gc.CP_ME_RAM_DATA, 1u)
        regs.Write(Gc.CP_RB0_BASE, 0u)
        regs.Write(Gc.CP_RB0_BASE_HI, 0u)
        regs.Write(Gc.CP_RB0_CNTL, 9u)      // 1024 dw
        regs.Write(Gc.CP_ME_CNTL, 0u)
        wptr <- 0
    let submit (packets: uint32[] list) =
        for d in Array.concat packets do
            host.W32(pRing + uint64 (4 * wptr), d)
            wptr <- wptr + 1
        regs.Write(Gc.CP_RB0_WPTR, uint32 wptr)
        step ()
    let data va (v: uint32) = hdr 0x37u [| 2u <<< 8; uint32 va; 0u; v |]
    let meta va (v: uint32[]) = hdr 0x37u (Array.append [| (2u <<< 30) ||| (8u <<< 8) ||| (1u <<< 20); uint32 va; 0u |] v)
    let setReg reg v = hdr 0x37u [| 0u; uint32 reg; 0u; v |]
    let ib flags = hdr 0x3Fu [| 0x1000u; 0u; 8u ||| (3u <<< 24) ||| flags |]
    let writeIb (dws: uint32[]) = for i in 0 .. 7 do host.W32(pIb + uint64 (4 * i), (if i < dws.Length then dws.[i] else 0xFFFF1000u))
    let preEnb = 1u <<< 21

    // 1. CE meta data precedes every job, but only a preemptible IB stores it,
    //    and then through the job's VMID. 0x3000 is unmapped in VMID 0.
    start ()
    writeIb (data 0x2010 0xA1u)
    submit [ meta 0x3000 [| 0x11u; 0x22u |]; ib 0u; data 0x2000 0xB1u ]
    let dropped = host.R32 pCsa = 0u && host.R32(pData + 0x10UL) = 0xA1u && host.R32 pData = 0xB1u
    check $"{chipName} meta data without preemption is not stored" (dropped && dev.Lint.Count = lintBefore && not dev.Gfx.GfxFaulted)
        $"csa=0x{host.R32 pCsa:x} ib=0x{host.R32(pData + 0x10UL):x} ring=0x{host.R32 pData:x} lint={dev.Lint.Count - lintBefore}"
    submit [ meta 0x3000 [| 0x33u; 0x44u |]; ib preEnb ]
    check $"{chipName} meta data reaches the preemptible job's CSA" (host.R32 pCsa = 0x33u && host.R32(pCsa + 4UL) = 0x44u && dev.Lint.Count = lintBefore)
        $"csa=0x{host.R32 pCsa:x},0x{host.R32(pCsa + 4UL):x} lint={dev.Lint.Count - lintBefore}"

    // 2. An IB blocked for ever: CP_VMID_RESET aborts it, the ring goes on.
    let hangIb = hdr 0x3Cu [| 0x13u; 0x2020u; 0u; 1u; 0xFFFFFFFFu; 0x20u |]
    writeIb hangIb
    submit [ ib 0u; data 0x2000 0xB2u ]
    let blocked = host.R32 pData = 0xB1u && regs.Read Gc.GRBM_STATUS >>> 31 = 1u
    // The timeout handler dumps CP state while the queue hangs.
    for a in [ Gc.CP_STALLED_STAT1; Gc.CP_IB1_BASE_LO; Gc.CP_ME_HEADER_DUMP; Gc.SQ_UTCL1_STATUS ] do regs.Read a |> ignore
    check $"{chipName} state dump registers are modelled" (dev.Lint.Count = lintBefore) $"lint={dev.Lint.Count - lintBefore}"
    regs.Write(Gc.CP_VMID_RESET, 1u <<< 5)
    step ()
    let otherVmid = host.R32 pData = 0xB1u
    regs.Write(Gc.CP_VMID_RESET, 1u <<< 3)
    step ()
    let resumed = host.R32 pData = 0xB2u && regs.Read Gc.GRBM_STATUS >>> 31 = 0u
    writeIb (data 0x2010 0xA2u)
    submit [ ib 0u; setReg Gc.CP_VMID_RESET 0u ]
    let skipped = host.R32(pData + 0x10UL) = 0xA1u && regs.Read Gc.CP_VMID_RESET = 0u
    submit [ ib 0u ]
    let again = host.R32(pData + 0x10UL) = 0xA2u
    check $"{chipName} CP_VMID_RESET aborts a blocked gfx IB" (blocked && otherVmid && resumed && skipped && again)
        $"blocked={blocked} otherVmid={otherVmid} resumed={resumed} skipped={skipped} again={again}"

    // 3. SMU mode 2 (DeviceDriverReset) resets a hung GFX engine and SDMA.
    writeIb hangIb
    submit [ ib 0u; data 0x2000 0xB3u ]
    regs.Write(Sdma0.SDMA0_F32_CNTL, 0u)
    let busy = regs.Read Gc.GRBM_STATUS >>> 31 = 1u
    regs.Write(Mp.MP1_SMN_C2PMSG_82, 2u)
    regs.Write(Mp.MP1_SMN_C2PMSG_66, 0x1Eu)
    step ()
    let answered = regs.Read Mp.MP1_SMN_C2PMSG_90 = 1u
    let reset =
        regs.Read Gc.GRBM_STATUS >>> 31 = 0u && regs.Read Sdma0.SDMA0_F32_CNTL &&& 1u = 1u &&
        regs.Read Gc.CP_ME_CNTL &&& (1u <<< 28) <> 0u && host.R32 pData = 0xB2u
    writeIb (data 0x2010 0xA4u)
    start ()
    submit [ ib 0u; data 0x2000 0xB4u ]
    let usable = host.R32(pData + 0x10UL) = 0xA4u && host.R32 pData = 0xB4u
    check $"{chipName} SMU mode 2 reset clears hung engines" (busy && answered && reset && usable)
        $"busy={busy} answered={answered} reset={reset} usable={usable}"

[<EntryPoint>]
let main argv =
    testDiscovery ()
    let chips = if argv.Length > 0 then argv else [| "raven"; "picasso"; "navi22" |]
    for c in chips do
        if c = "navi22" then
            testNavi22Framebuffer ()
            testNavi22Rom ()
            testNavi22BiosScratchReset ()
            testNavi22GfxHubAndSdma52 ()
            testNavi22Psp11AndSmu11 ()
            testNavi22SparseAndPageWalk ()
            testNavi22Psp11RingAndSdma52 ()
            testNavi22Ih50RingAndDelivery ()
            testNavi22MultiVmidSdma ()
            testNavi22Gfx10CpStub ()
            testNavi22Gfx10CpWave4 ()
            testNavi22IhRings1And2 ()
            testNavi22SdmaNestedIndirectAndBounds ()
            testNavi22EnginesOption ()
            testNavi22IhRing1RetryFault ()
            testNavi22MecKiqStub ()
            testNavi22Gfx10CpWave6 ()
            testNavi22Sdma52SubwinAndAtomic ()
            testNavi22Sdma52PtePdeTimestampSrbm ()
            testNavi22Gfx10CpWave7 ()
            testNavi22Sdma52Wave8 ()
            testNavi22Gfx10CpWave8 ()
            testNavi22Gfx10CpWave9 ()
            testNavi22Sdma52Wave9 ()
            testNavi22HdpFlushLoopback ()
            testNavi22Sdma1RetryFaultStress ()
            testDiscoveryEdgeCases ()
            testNavi22IhRing2Stress ()
            testNavi22MultiVmidFaultStress ()
            testNavi22Gfx10WaitRegMemHdpFlushParity ()
            testNavi22MultiVmidOverflowCrashOnRetryStress ()
            testNavi22MecRingFetchFaultAndWraparoundStress ()
            testNavi22CpAndSdmaRingFetchFaultAndPollStress ()
            testNavi22IhWptrParityAndBounds ()
            testNavi22RptrWbFaultAndPausedIbPollStress ()
            testNavi22SimultaneousFaultAndCrashOnRetryStress ()
            testNavi22MecSimultaneousFaultAndMapWptrFault ()
            testNavi22RbSizeBounds ()
            testNavi22HqdSizeBoundsAndKiqPending ()
            testNavi22W27SubwinRangeOk ()
            testNavi22W28SdmaOverflowGuards ()
            testNavi22W29Guards ()
            testNavi22W30Guards ()
            testNavi22W31Guards ()
            testNavi22W32Guards ()
            testNavi22W33Guards ()
            testNavi22W34Guards ()
            testNavi22W35Guards ()
            testNavi22W36Guards ()
            testNavi22W37Guards ()
            testNavi22W38Guards ()
            testNavi22W39Guards ()
            testNavi22W40Guards ()
            testNavi22W41Guards ()
            testNavi22W42Guards ()
            testNavi22W43Guards ()
            testNavi22W44Guards ()
            testNavi22W45Guards ()
            testNavi22W46Guards ()
            testNavi22W47Guards ()
            testNavi22W48Guards ()
            testNavi22W49Guards ()
        else
            run c
            testVegaWraparoundRegressions c
            testVegaRingFetchReadFaults c
            testVegaEngineReadFaults c
            testVegaW20FaultPaths c
            testVegaW21FaultPaths c
            testVegaW22FaultPaths c
            testVegaW23FaultPaths c
            testVegaW24FaultPaths c
            testVegaW25FaultPaths c
            testVegaW26FaultPaths c
            testVegaW27FaultPaths c
            testVegaW28Psp10Guards c
            testVegaW29VmViewGuards c
            testVegaW35WriteBytesAtomicity c
            testVegaW36WriteBytesRollback c
            testVegaW30Psp10Guards c
            testVegaW31Psp10Guards c
            testVegaW32Psp10Guards c
            testVegaW37Guards c
            testVegaW38Guards c
            testVegaW39Guards c
            testVegaW40Guards c
            testVegaW41Guards c
            testVegaW42Guards c
            testVegaW43Guards c
            testVegaW44Guards c
            testVegaW45Guards c
            testVegaW46Guards c
            testVegaW47Guards c
            testVegaW48Guards c
            testVegaW49Guards c
            testVegaW50Guards c
            testVegaLinuxOracleRegressions c
    if failures = 0 then Console.WriteLine("fakeamd self-test: PASS"); 0
    else Console.WriteLine($"""fakeamd self-test: FAIL ({failures})"""); 1
