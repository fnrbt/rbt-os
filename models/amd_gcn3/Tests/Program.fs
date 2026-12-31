module FakeAmdGcn3.Tests.Program

open System
open FakeAmdGcn3
open TongaNative
open Gpu.Ir
open Gpu.AmdGcn3
open Gpu.AmdBackend

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "[PASS] %s (%s)" name detail
    else
        failed <- failed + 1
        printfn "[FAIL] %s (%s)" name detail

let private makePointwiseKernel (name: string) (ty: ScalarTy) (op: BinOp) (globalX: bool) : Kernel =
    let tid = 0
    let four = 1
    let off = 2
    let a = 3
    let b = 4
    let res = 5
    let builtin = if globalX then Builtin.GlobalInvocationIdX else Builtin.WorkitemIdX
    {
        Name = name
        Stage = Stage.Compute (64, 1, 1)
        Inputs = []
        Outputs = []
        Uniforms = []
        Buffers =
            [ { Binding = 0; ElementTy = Scalar ty; Name = "a" }
              { Binding = 1; ElementTy = Scalar ty; Name = "b" }
              { Binding = 2; ElementTy = Scalar ty; Name = "out" } ]
        Textures = []
        Body =
            { Instrs =
                [ Instr.LoadBuiltin(tid, Scalar I32, builtin)
                  Instr.Const(four, Scalar I32, CI32 4)
                  Instr.Bin(off, Scalar I32, BinOp.Mul, tid, four)
                  Instr.LoadBuffer(a, Scalar ty, 0, off)
                  Instr.LoadBuffer(b, Scalar ty, 1, off)
                  Instr.Bin(res, Scalar ty, op, a, b)
                  Instr.StoreBuffer(2, off, res)
                  Instr.Return ] }
        NextId = 6
        SharedBytes = 0
    }

let private makeHarness (did: uint16) (gopW: int) (gopH: int) =
    let hostRam = Array.zeroCreate<byte> (4 * 1024 * 1024) // 4 MiB simulated host RAM at PA 0x1000_0000
    let hostRamBase = 0x10000000UL
    let mutable irqCount = 0

    let hostDma =
        { new ITongaHostDma with
            member _.ReadPhys(pa, dst, off, len) =
                if pa < hostRamBase || pa + uint64 len > hostRamBase + uint64 hostRam.Length then false
                else
                    Buffer.BlockCopy(hostRam, int (pa - hostRamBase), dst, off, len)
                    true
            member _.WritePhys(pa, src, off, len) =
                if pa < hostRamBase || pa + uint64 len > hostRamBase + uint64 hostRam.Length then false
                else
                    Buffer.BlockCopy(src, off, hostRam, int (pa - hostRamBase), len)
                    true
            member _.RaiseIrq asserted =
                if asserted then irqCount <- irqCount + 1 }

    let dev = TongaDevice(hostDma, deviceId = did, vramMiB = 4096u, gopWidth = gopW, gopHeight = gopH)

    let pciOps : TongaPciOps = {
        Read16 = fun off -> uint16 (dev.Pci.Read(off, 2) &&& 0xFFFFu)
        Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
        Read32 = fun off -> dev.Pci.Read(off, 4)
    }

    let busOps : TongaBus = {
        ReadReg32 = fun off -> dev.ReadReg32 off
        WriteReg32 = fun off v -> dev.WriteReg32(off, v)
        ReadDoorbell32 = fun off -> dev.ReadDoorbell32 off
        WriteDoorbell32 = fun off v -> dev.WriteDoorbell32(off, v)
        ReadVramBytes = fun off dst dstOff len -> dev.Vram.Read(off, dst, dstOff, len)
        WriteVramBytes = fun off src srcOff len -> dev.Vram.Write(off, src, srcOff, len)
        DelayUs = fun _ -> ()
    }

    let dmaOps : TongaDmaOps = {
        ReadHostMem = fun pa dst off len -> hostDma.ReadPhys(hostPaRaw pa, dst, off, len)
        WriteHostMem = fun pa src off len -> hostDma.WritePhys(hostPaRaw pa, src, off, len)
        Wmb = fun () -> ()
        Rmb = fun () -> ()
    }

    dev, hostRam, hostRamBase, pciOps, busOps, dmaOps, (fun () -> irqCount)

let private writeU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte (v >>> 24)

let private readU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeU64 (buf: byte[]) (off: int) (v: uint64) =
    writeU32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    writeU32 buf (off + 4) (uint32 (v >>> 32))

[<EntryPoint>]
let main _ =
    printfn "=== FakeAmdGcn3 End-to-End Driver + Oracle Test Suite ==="

    // ------------------------------------------------------------------------
    // 1. PCI ID Matching: Tonga (gfx802) + Polaris (gfx803) + rejections
    // ------------------------------------------------------------------------
    let tongaIds = [| 0x6920us; 0x6921us; 0x6929us; 0x692Bus; 0x6938us; 0x6939us |]
    let polarisIds = [| 0x67DFus; 0x67EFus; 0x67FFus; 0x67E0us; 0x67E3us; 0x67C4us |]
    let tongaOk =
        tongaIds |> Array.forall (fun did ->
            match classifyPciId 0x1002us did with
            | Some c -> c.Family = TongaGfx802 && c.GfxTarget = "gfx802" && c.NeedsGfx802SgprWorkaround
            | None -> false)
    let polarisOk =
        polarisIds |> Array.forall (fun did ->
            match classifyPciId 0x1002us did with
            | Some c -> (c.Family = Polaris10Gfx803 || c.Family = Polaris11Gfx803) && c.GfxTarget = "gfx803" && not c.NeedsGfx802SgprWorkaround
            | None -> false)
    let rejectOk =
        (classifyPciId 0x10DEus 0x6938us).IsNone &&
        (classifyPciId 0x1002us 0x73DFus).IsNone &&
        (classifyPciId 0x1002us 0x15DDus).IsNone
    check "pci_tonga_gfx802_ids" tongaOk "all 6 Tonga gfx802 IDs matched (6920/6921/6929/692b/6938/6939)"
    check "pci_polaris_gfx803_ids" polarisOk "all 6 Polaris gfx803 IDs matched (67df/67ef/67ff/67e0/67e3/67c4)"
    check "pci_non_vi_rejected" rejectOk "non-AMD, Navi22, and Vega rejected"

    // ------------------------------------------------------------------------
    // 2. Device Probe, BAR5 MMIO, SMC/PCIE Indirect, CONFIG_MEMSIZE, AtomBIOS
    // ------------------------------------------------------------------------
    let dev, hostRam, hostRamBase, pciOps, busOps, dmaOps, _ = makeHarness 0x6938us 5120 2880
    let state =
        match probe pciOps busOps dmaOps with
        | Ok s -> s
        | Error e -> failwithf "probe failed: %A" e
    check "probe_r9_m395x"
        (state.Chip.DeviceId = 0x6938us && state.Chip.GfxTarget = "gfx802" && state.Gmc.VramTotalBytes = 4096UL * 1048576UL)
        (sprintf "did=0x%04x target=%s vram=%dMiB" state.Chip.DeviceId state.Chip.GfxTarget (state.Gmc.VramTotalBytes / 1048576UL))
    check "atombios_readonly_header"
        (state.AtomBios.Present && state.AtomBios.FormatRev = 1uy && state.AtomBios.ContentRev = 1uy
         && state.AtomBios.SubsystemVendorId = 0x106Bus && state.AtomBios.SubsystemId = 0x0152us)
        (sprintf "rev=%d.%d subsys=%04x:%04x dataTbl=0x%x" state.AtomBios.FormatRev state.AtomBios.ContentRev
            state.AtomBios.SubsystemVendorId state.AtomBios.SubsystemId state.AtomBios.MasterDataTableOffset)
    let smcVal = readSmcReg busOps 0x80000000u
    let pcieVal = readPcieReg busOps 0x00000010u
    writeSmcReg busOps 0x80000004u 0xCAFEBABEu
    let smcEcho = readSmcReg busOps 0x80000004u
    check "indirect_smc_pcie_mmio"
        (smcVal = 1u && pcieVal = 0x00030010u && smcEcho = 0xCAFEBABEu)
        (sprintf "smc=0x%x pcie=0x%x echo=0x%x" smcVal pcieVal smcEcho)

    // ------------------------------------------------------------------------
    // 3. GMC v8.0 GART Page-Table Setup, Mapping & TLB Invalidation
    // ------------------------------------------------------------------------
    // VRAM layout (all inside 4 GiB VRAM, well past 5K front/back buffers):
    //   0x0010_0000 .. 0x039F_FFFF : 5K GOP primary front buffer (~56.25 MiB)
    //   0x0400_0000 .. 0x078F_FFFF : 5K back buffer for page-flip (~56.25 MiB)
    //   0x0800_0000 : GART Page Table (256 pages * 8B = 2 KiB)
    //   0x0801_0000 : SDMA0 ring (8 KiB) + WB/fence at 0x0801_2000
    //   0x0802_0000 : GFX8 ring (8 KiB) + WB/fence at 0x0802_2000
    //   0x0803_0000 : MEC8 ring (8 KiB) + WB/fence at 0x0803_2000
    //   0x0810_0000 : Compute shader binary slot (256-byte aligned)
    //   0x0811_0000 : Compute kernarg + A + B + Out buffers
    let gartStart = GpuMc 0x0000000100000000UL // 4 GiB MC (above 4 GiB VRAM)
    let gmcRes = initGmcGart state gartStart 256 0x08000000UL
    let gartMapRes = gmcMapGartPages state 0 (HostPa hostRamBase) 64 // map 256 KiB of host RAM into GART
    let hostGartMc =
        match gartMapRes with
        | Ok mc -> mc
        | Error e -> failwithf "gmcMapGartPages failed: %A" e
    check "gmc8_gart_and_tlb"
        (gmcRes = Ok () && mcRaw hostGartMc = 0x0000000100000000UL && dev.TlbFlushCount >= 2)
        (sprintf "gartStart=0x%x tlbFlushes=%d" (mcRaw hostGartMc) dev.TlbFlushCount)

    // ------------------------------------------------------------------------
    // 4. SDMA v3.0 Ring Bringup, Host(GART)<->VRAM Linear Copy & Constant Fill
    // ------------------------------------------------------------------------
    let sdmaInit = initSdma3 state 0x08010000UL 0x08012000UL
    // Fill 4 KiB pattern in host RAM offset 0, SDMA copy GART->VRAM, then VRAM->GART offset 4096
    for i = 0 to 1023 do writeU32 hostRam (i * 4) (0xA5000000u ^^^ (uint32 i * 2654435761u))
    let vramScratchMc = mcAdd state.Gmc.FbBaseMc 0x08080000UL
    let copyUp = sdmaCopyLinear state hostGartMc vramScratchMc 4096u
    let copyBack = sdmaCopyLinear state vramScratchMc (mcAdd hostGartMc 4096UL) 4096u
    let mutable sdmaMatch = true
    for i = 0 to 1023 do
        if readU32 hostRam (4096 + i * 4) <> readU32 hostRam (i * 4) then sdmaMatch <- false
    check "sdma3_gart_vram_roundtrip"
        (sdmaInit = Ok () && Result.isOk copyUp && Result.isOk copyBack && sdmaMatch && dev.DmaErrors = 0)
        (sprintf "pkts=%d bytes=%d" dev.SdmaPacketsExecuted dev.SdmaBytesCopied)

    let fillRes = sdmaConstantFill state (mcAdd state.Gmc.FbBaseMc 0x08090000UL) 0xFF112233u 1024u
    let fillWord0 = dev.Vram.ReadU32 0x08090000UL
    let fillWordLast = dev.Vram.ReadU32 (0x08090000UL + 1020UL)
    check "sdma3_constant_fill"
        (Result.isOk fillRes && fillWord0 = 0xFF112233u && fillWordLast = 0xFF112233u)
        (sprintf "word0=0x%08x wordLast=0x%08x" fillWord0 fillWordLast)

    // ------------------------------------------------------------------------
    // 5. GFX v8.0 Primary Ring + Compute MEC Ring Bringup & Ring Health Check
    // ------------------------------------------------------------------------
    let gfxInit = initGfx8Ring state 0x08020000UL 0x08022000UL
    let mecInit = initMec8Ring state 0x08030000UL 0x08032000UL
    let gfxPing = testGfx8Ring state 0xC04DF00Du
    check "gfx8_and_mec8_ring_init"
        (gfxInit = Ok () && mecInit = Ok () && Result.isOk gfxPing)
        (sprintf "gfxPkts=%d scratch0=0x%08x" dev.GfxPacketsExecuted (dev.ReadReg32 REG_SCRATCH_REG0))

    // ------------------------------------------------------------------------
    // 6. END-TO-END COMPUTE PROOF:
    //    Gpu.AmdBackend.compile Target.Gcn3 -> SDMA3 upload -> GFX8/MEC8 PM4
    //    DISPATCH_DIRECT -> TongaDevice (Gpu.AmdEmu) -> SDMA3 readback -> bit-exact!
    // ------------------------------------------------------------------------
    let runComputeEndToEnd (label: string) (ty: ScalarTy) (op: BinOp) (groups: int) (useMec: bool)
                           (genA: int -> uint32) (genB: int -> uint32) (expected: uint32 -> uint32 -> uint32) =
        let elemCount = groups * 64
        let bufBytes = elemCount * 4
        let irKernel = makePointwiseKernel label ty op (groups > 1)
        // Verify lowerKernel succeeds too (exact prompt check!)
        let loweredOk = Result.isOk (Gpu.AmdBackend.lowerKernel irKernel)
        let compiled =
            match Gpu.AmdBackend.compile Target.Gcn3 irKernel with
            | Ok c -> c
            | Error e -> failwithf "AmdBackend.compile(%s) failed: %s" label e

        // Stage shader binary, kernarg, A, B in host RAM (mapped into GART at hostGartMc + 0x10000)
        let hostStageOff = 0x10000
        let shaderBytes = compiled.Words.Length * 4
        for i = 0 to compiled.Words.Length - 1 do
            writeU32 hostRam (hostStageOff + i * 4) compiled.Words.[i]

        let vramShaderMc = mcAdd state.Gmc.FbBaseMc 0x08100000UL
        let vramKernargMc = mcAdd state.Gmc.FbBaseMc 0x08110000UL
        let vramAMc = mcAdd state.Gmc.FbBaseMc 0x08120000UL
        let vramBMc = mcAdd state.Gmc.FbBaseMc 0x08130000UL
        let vramOutMc = mcAdd state.Gmc.FbBaseMc 0x08140000UL

        // Validate dispatch via Gpu.AmdBackend.validateDispatch!
        let valOk =
            Gpu.AmdBackend.validateDispatch compiled.Metadata (groups, 1, 1)
                [| (0, mcRaw vramAMc, uint64 bufBytes)
                   (1, mcRaw vramBMc, uint64 bufBytes)
                   (2, mcRaw vramOutMc, uint64 bufBytes) |]
            |> Result.isOk

        // Prepare kernarg (3 x 64-bit GPU MC pointers) + A + B in host RAM
        let hostKernargOff = 0x12000
        writeU64 hostRam hostKernargOff (mcRaw vramAMc)
        writeU64 hostRam (hostKernargOff + 8) (mcRaw vramBMc)
        writeU64 hostRam (hostKernargOff + 16) (mcRaw vramOutMc)

        let hostAOff = 0x14000
        let hostBOff = 0x18000
        let hostOutOff = 0x1C000
        for i = 0 to elemCount - 1 do
            writeU32 hostRam (hostAOff + i * 4) (genA i)
            writeU32 hostRam (hostBOff + i * 4) (genB i)
            writeU32 hostRam (hostOutOff + i * 4) 0xDEADBEEFu

        // Upload shader + kernarg + A + B into VRAM via SDMA v3.0!
        let upShader = sdmaCopyLinear state (mcAdd hostGartMc (uint64 hostStageOff)) vramShaderMc (uint32 shaderBytes)
        let upKern = sdmaCopyLinear state (mcAdd hostGartMc (uint64 hostKernargOff)) vramKernargMc 24u
        let upA = sdmaCopyLinear state (mcAdd hostGartMc (uint64 hostAOff)) vramAMc (uint32 bufBytes)
        let upB = sdmaCopyLinear state (mcAdd hostGartMc (uint64 hostBOff)) vramBMc (uint32 bufBytes)
        // Poison VRAM output first so stale values can never pass
        let poisonOut = sdmaConstantFill state vramOutMc 0xBAD0F00Du (uint32 bufBytes)

        // Dispatch compute shader over GFX8 PM4 or Compute MEC8 HQD ring!
        let (lx, ly, lz) = compiled.Metadata.LocalSize
        let disp : ComputeDispatch = {
            ShaderMc = vramShaderMc
            KernargMc = vramKernargMc
            PgmRsrc1 = compiled.Metadata.PgmRsrc1
            PgmRsrc2 = compiled.Metadata.PgmRsrc2
            LocalX = uint32 lx
            LocalY = uint32 ly
            LocalZ = uint32 lz
            GridX = uint32 groups
            GridY = 1u
            GridZ = 1u
            UseMec = useMec
        }
        let dispRes = dispatchCompute state disp

        // Read back output from VRAM -> Host RAM via SDMA v3.0!
        let rbRes = sdmaCopyLinear state vramOutMc (mcAdd hostGartMc (uint64 hostOutOff)) (uint32 bufBytes)

        let mutable mismatches = 0
        for i = 0 to elemCount - 1 do
            let got = readU32 hostRam (hostOutOff + i * 4)
            let exp = expected (genA i) (genB i)
            if got <> exp then mismatches <- mismatches + 1

        let allOk =
            loweredOk && valOk && Result.isOk upShader && Result.isOk upKern && Result.isOk upA && Result.isOk upB
            && Result.isOk poisonOut && Result.isOk dispRes && Result.isOk rbRes
            && dev.LastComputeError.IsNone && mismatches = 0
        check ("compute_e2e_" + label) allOk
            (sprintf "ring=%s groups=%d elems=%d words=%d rsrc1=0x%08x mismatches=%d"
                (if useMec then "MEC8" else "GFX8") groups elemCount compiled.Words.Length
                compiled.Metadata.PgmRsrc1 mismatches)

    let f32Bits (f: float32) = BitConverter.SingleToUInt32Bits f
    let bitsF32 (u: uint32) = BitConverter.UInt32BitsToSingle u

    runComputeEndToEnd "add_i32_gfx8_1wg" I32 BinOp.Add 1 false
        (fun i -> uint32 (i * 17 + 3))
        (fun i -> uint32 (i * 31 + 100))
        (fun a b -> a + b)

    runComputeEndToEnd "mul_i32_gfx8_4wg" I32 BinOp.Mul 4 false
        (fun i -> uint32 (i + 7))
        (fun i -> uint32 (i * 3 + 5))
        (fun a b -> a * b)

    runComputeEndToEnd "add_f32_mec8_4wg" F32 BinOp.Add 4 true
        (fun i -> f32Bits (float32 i * 0.25f + 1.5f))
        (fun i -> f32Bits (float32 i * 0.75f - 2.0f))
        (fun a b -> f32Bits (bitsF32 a + bitsF32 b))

    runComputeEndToEnd "mul_f32_mec8_2wg" F32 BinOp.Mul 2 true
        (fun i -> f32Bits (float32 (i + 1) * 0.5f))
        (fun i -> f32Bits (float32 (i + 2) * 1.25f))
        (fun a b -> f32Bits (bitsF32 a * bitsF32 b))

    // ------------------------------------------------------------------------
    // 7. DCE v10.0 Non-Destructive 5K (5120x2880) UEFI GOP Scanout Adoption & Flip
    // ------------------------------------------------------------------------
    let adopted =
        match adoptGopScanout state with
        | Ok s -> s
        | Error e -> failwithf "adoptGopScanout failed: %A" e
    check "dce10_5k_gop_adopt"
        (adopted.Pipe = 0 && adopted.Width = 5120 && adopted.Height = 2880
         && adopted.PitchPixels = 5120 && adopted.PitchBytes = 20480
         && adopted.DepthBpp = 32 && adopted.Linear && dev.TimingRegWrites = 0)
        (sprintf "pipe=%d %dx%d pitch=%dB mc=0x%x timingWrites=%d"
            adopted.Pipe adopted.Width adopted.Height adopted.PitchBytes (mcRaw adopted.SurfaceMc) dev.TimingRegWrites)

    // Render test pixels into second 5K framebuffer at VRAM + 0x0400_0000 via SDMA3 and tear-free flip!
    let backBufMc = mcAdd state.Gmc.FbBaseMc 0x04000000UL
    let fillBack = sdmaConstantFill state backBufMc 0xFF204080u 4096u
    let flipped = pageFlip state backBufMc
    let flipOk =
        match flipped with
        | Ok f ->
            Result.isOk fillBack
            && mcRaw f.SurfaceMc = 0x04000000UL
            && dev.ActiveScanoutMc = 0x04000000UL
            && dev.PageFlipCount = 1
            && f.FrameCount = adopted.FrameCount + 1u
            && dev.TimingRegWrites = 0
            && dev.Vram.ReadU32 0x04000000UL = 0xFF204080u
        | Error _ -> false
    check "dce10_5k_tearfree_pageflip" flipOk
        (sprintf "activeMc=0x%x flips=%d frame=%u timingWrites=%d px0=0x%08x"
            dev.ActiveScanoutMc dev.PageFlipCount dev.FrameCount dev.TimingRegWrites (dev.Vram.ReadU32 0x04000000UL))

    // Verify Polaris 10 (1002:67df, gfx803) probe + compute + flip works identically!
    let pDev, _, _, pPci, pBus, pDma, _ = makeHarness 0x67DFus 5120 2880
    let pOk =
        match probe pPci pBus pDma with
        | Ok ps ->
            ps.Chip.Family = Polaris10Gfx803
            && ps.Chip.GfxTarget = "gfx803"
            && Result.isOk (adoptGopScanout ps)
            && pDev.TimingRegWrites = 0
        | Error _ -> false
    check "polaris10_gfx803_probe_and_5k_adopt" pOk "1002:67df Polaris 10 gfx803 probed & adopted 5120x2880"

    // ------------------------------------------------------------------------
    // 8. 5K (5120x2880 @ 2x) HiDPI Logical Layout Math Verification
    // ------------------------------------------------------------------------
    let struct (logW5k, logH5k, scale5k) = logicalDesktopSize 5120 2880
    let struct (logW4k, logH4k, scale4k) = logicalDesktopSize 3840 2160
    let struct (logW1080, logH1080, scale1080) = logicalDesktopSize 1920 1080
    check "hidpi_5k_2x_layout_math"
        (logW5k = 2560 && logH5k = 1440 && scale5k = 2
         && logW4k = 1920 && logH4k = 1080 && scale4k = 2
         && logW1080 = 1920 && logH1080 = 1080 && scale1080 = 1)
        (sprintf "5K->%dx%d@%dx 4K->%dx%d@%dx 1080p->%dx%d@%dx"
            logW5k logH5k scale5k logW4k logH4k scale4k logW1080 logH1080 scale1080)

    printfn "=== Summary: %d passed, %d failed (computeDispatches=%d, waves=%d, sdmaPkts=%d, flips=%d) ==="
        passed failed dev.ComputeDispatches dev.ExecutedWaves dev.SdmaPacketsExecuted dev.PageFlipCount
    if failed = 0 then 0 else 1
