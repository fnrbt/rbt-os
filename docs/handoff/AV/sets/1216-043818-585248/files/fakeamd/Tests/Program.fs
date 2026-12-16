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
    let opts = AmdOptions.parse [| "--chip"; chipName; "--vram-mb"; "16"; "--low-ram-mb"; "64" |]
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

    // ---- GMC invalidation: write-then-wait handshake used by the KIQ VM flush
    wreg (Gc.VM_INVALIDATE_ENG0_REQ + 17) 0x00F80001u
    check "GFXHUB invalidate ACK" (rreg (Gc.VM_INVALIDATE_ENG0_ACK + 17) &&& 1u = 1u) "ACK bit for VMID 0"

    check "no HWLINT findings" (dev.Lint.Count = 0) $"""{dev.Lint.Count} finding(s)"""
    Console.WriteLine("  " + dev.Summary())

[<EntryPoint>]
let main argv =
    let chips = if argv.Length > 0 then argv else [| "raven"; "picasso" |]
    for c in chips do run c
    if failures = 0 then Console.WriteLine("fakeamd self-test: PASS"); 0
    else Console.WriteLine($"""fakeamd self-test: FAIL ({failures})"""); 1
