module FakeBrcmfmac.Tests.Program

open System
open System.Collections.Generic
open System.IO
open System.Text
open FakeBrcmfmac

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "PASS %s" name
    else
        failed <- failed + 1
        eprintfn "FAIL %s: %s" name detail

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    check name (actual = expected) $"expected {expected}, got {actual}"

type TestHostMem(size: int) =
    let ram = Array.zeroCreate<byte> size
    let irqTransitions = List<bool>(1024)
    let mutable irqLine = false

    member _.Ram = ram
    member _.IrqLine = irqLine
    member _.IrqTransitions = irqTransitions
    member _.ClearTransitions() = irqTransitions.Clear()

    interface IBrcmfmacDma with
        member _.ReadPhys(addr, dst, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit ram (int addr) dst offset len
                true
        member _.WritePhys(addr, src, offset, len) =
            if addr + uint64 len > uint64 ram.Length then false
            else
                Array.blit src offset ram (int addr) len
                true
        member _.RaiseIrq(asserted) =
            irqLine <- asserted
            irqTransitions.Add asserted

let private makeDriver (mem: TestHostMem) (dev: BrcmfmacDevice) : Brcmfmac.BrcmfmacState =
    let bus : Brcmfmac.BrcmfmacBus = {
        Bar0Read32 = fun off -> dev.Bar0Read32 off
        Bar0Write32 = fun off v -> dev.Bar0Write32(off, v)
        Bar2Read32 = fun off -> dev.Bar2Read32 off
        Bar2Write32 = fun off v -> dev.Bar2Write32(off, v)
        Bar2Read16 = fun off -> dev.Bar2Read16 off
        Bar2Write16 = fun off v -> dev.Bar2Write16(off, v)
        Bar2WriteBytes = fun off src srcOff len -> dev.Bar2WriteBytes(off, src, srcOff, len)
    }
    let dma : Brcmfmac.BrcmfmacDmaOps = {
        ReadMem = fun a dst off len -> (mem :> IBrcmfmacDma).ReadPhys(a, dst, off, len)
        WriteMem = fun a src off len -> (mem :> IBrcmfmacDma).WritePhys(a, src, off, len)
        Wmb = fun () -> System.Threading.Thread.MemoryBarrier()
        Rmb = fun () -> System.Threading.Thread.MemoryBarrier()
    }
    let pci : Brcmfmac.BrcmfmacPciOps = {
        Read16 = fun off -> uint16 (dev.Pci.Read(off, 2))
        Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
        Read32 = fun off -> dev.Pci.Read(off, 4)
        Write32 = fun off v -> dev.Pci.Write(off, 4, v)
    }
    Brcmfmac.createState bus dma pci

let private makeSyntheticFw (len: int) : byte[] =
    let fw = Array.zeroCreate<byte> len
    // Authentic BCM43602 ARM CR4 reset vector (0xB840F180)
    fw.[0] <- 0x80uy; fw.[1] <- 0xF1uy; fw.[2] <- 0x40uy; fw.[3] <- 0xB8uy
    for i in 4 .. len - 1 do fw.[i] <- byte ((i * 7 + 0x13) &&& 0xFF)
    fw

let private defaultNvram () : byte[] =
    Encoding.ASCII.GetBytes("manfid=0x2d0\0prodid=0x0726\0vendid=0x14e4\0devid=0x43ba\0boardtype=0x0726\0boardrev=0x1101\0ccode=US\0\0")

let private setupCommonRingsAndPools (st: Brcmfmac.BrcmfmacState) (ringDepth: int) =
    let rings =
        [| (Brcmfmac.RING_H2D_CTRL_SUBMIT, 0x01000UL, 32)
           (Brcmfmac.RING_H2D_RXPOST, 0x02000UL, ringDepth)
           (Brcmfmac.RING_D2H_CTRL_COMPLETE, 0x04000UL, 32)
           (Brcmfmac.RING_D2H_TX_COMPLETE, 0x06000UL, ringDepth)
           (Brcmfmac.RING_D2H_RX_COMPLETE, 0x08000UL, ringDepth) |]
    for id, bus, depth in rings do
        match Brcmfmac.initCommonRing st id bus depth with
        | Brcmfmac.BrcmfOk () -> ()
        | Brcmfmac.BrcmfErr e -> failwith $"initCommonRing {id} failed: {e}"
    Brcmfmac.initIoctlBuffers st 0x0C000UL 0x0D000UL 1024
    Brcmfmac.initDataPools st 0x20000UL 2048 ringDepth 0x80000UL 2048 ringDepth
    Brcmfmac.enableHostReadyAndIrqs st
    match Brcmfmac.refillRxPool st (ringDepth - 1) with
    | Brcmfmac.BrcmfOk _ -> ()
    | Brcmfmac.BrcmfErr e -> failwith $"refillRxPool failed: {e}"

let private fullBringUp (st: Brcmfmac.BrcmfmacState) (fw: byte[]) (ringDepth: int) =
    match Brcmfmac.probePci st with
    | Brcmfmac.BrcmfErr e -> failwith $"probePci: {e}"
    | Brcmfmac.BrcmfOk _ -> ()
    match Brcmfmac.recognizeChip st with
    | Brcmfmac.BrcmfErr e -> failwith $"recognizeChip: {e}"
    | Brcmfmac.BrcmfOk _ -> ()
    match Brcmfmac.uploadFirmwareAndNvram st fw (defaultNvram ()) with
    | Brcmfmac.BrcmfErr e -> failwith $"uploadFirmwareAndNvram: {e}"
    | Brcmfmac.BrcmfOk _ -> ()
    match Brcmfmac.handshakeSharedInfo st with
    | Brcmfmac.BrcmfErr e -> failwith $"handshakeSharedInfo: {e}"
    | Brcmfmac.BrcmfOk _ -> ()
    setupCommonRingsAndPools st ringDepth

// ---------------------------------------------------------------------------
// 1. PCI probe, dual-BAR sizing (BAR0 32 KiB, BAR2 4 MiB) & Axi windowing
// ---------------------------------------------------------------------------
let testPciAndAxiWindowing () =
    let mem = TestHostMem(0x200000)
    let dev = BrcmfmacDevice(mem)
    let st = makeDriver mem dev
    checkEq "pci: vendor+device 14e4:43ba" (dev.Pci.Read(0x00, 4)) 0x43BA14E4u
    checkEq "pci: class 0x028000" (dev.Pci.Read(0x08, 4) >>> 8) 0x028000u
    // BAR0 (32 KiB) + BAR2 (4 MiB) 64-bit sizing
    dev.Pci.Write(0x10, 4, 0xFFFFFFFFu); dev.Pci.Write(0x14, 4, 0xFFFFFFFFu)
    checkEq "pci: BAR0 32 KiB 64-bit mask" (dev.Pci.Read(0x10, 4)) 0xFFFF8004u
    dev.Pci.Write(0x10, 4, 0xA0000000u); dev.Pci.Write(0x14, 4, 0u)
    dev.Pci.Write(0x18, 4, 0xFFFFFFFFu); dev.Pci.Write(0x1C, 4, 0xFFFFFFFFu)
    checkEq "pci: BAR2 4 MiB 64-bit mask" (dev.Pci.Read(0x18, 4)) 0xFFC00004u
    dev.Pci.Write(0x18, 4, 0xA0400000u); dev.Pci.Write(0x1C, 4, 0u)
    check "pci: BAR0 & BAR2 assigned" (dev.Pci.Bar0Address = 0xA0000000UL && dev.Pci.Bar2Address = 0xA0400000UL) "bad BAR assignment"
    checkEq "fw-policy: brcm/brcmfmac43602-pcie.bin" Brcmfmac.FW_POLICY_BCM43602 "brcm/brcmfmac43602-pcie.bin"

    match Brcmfmac.probePci st with
    | Brcmfmac.BrcmfOk cmd -> check "pci: probePci enables MEM+BusMaster" ((cmd &&& 0x0006us) = 0x0006us) $"cmd=0x{cmd:x}"
    | Brcmfmac.BrcmfErr e -> check "pci: probePci ok" false $"{e}"

    match Brcmfmac.recognizeChip st with
    | Brcmfmac.BrcmfOk (cid, rev) ->
        check "axi: ChipCommon recognized BCM43602 (43602 rev 1)" (cid = 43602u && rev = 1u) $"cid={cid} rev={rev}"
    | Brcmfmac.BrcmfErr e -> check "axi: recognizeChip ok" false $"{e}"

    // Verify Axi backplane & wrapper window switching
    let cr4Cap = Brcmfmac.bpRead32 st Brcmfmac.BCMA_CORE_ARM_CR4_BASE Brcmfmac.ARMCR4_CAP
    check "axi: BAR0_WINDOW switches to ARM CR4 core (cap=10 banks)" (cr4Cap = 10u && dev.Pci.Bar0Window = Brcmfmac.BCMA_CORE_ARM_CR4_BASE) $"cap={cr4Cap}"
    Brcmfmac.haltArmCr4 st
    let ioctl = Brcmfmac.wrapRead32 st Brcmfmac.BCMA_WRAP_ARM_CR4 Brcmfmac.BCMA_IOCTL
    let rst = Brcmfmac.wrapRead32 st Brcmfmac.BCMA_WRAP_ARM_CR4 Brcmfmac.BCMA_RESET_CTL
    check "cr4: halt sets CPUHALT + RESET via BAR0_WRAPPERBASE"
        ((ioctl &&& Brcmfmac.ARMCR4_BCMA_IOCTL_CPUHALT) <> 0u && rst = Brcmfmac.BCMA_RESET_CTL_RESET)
        $"ioctl=0x{ioctl:x} rst=0x{rst:x}"

// ---------------------------------------------------------------------------
// 2. Firmware + NVRAM TCM download (real brcmfmac43602-pcie.bin if available!)
//    and shared_info v5/v6/v7 handshake
// ---------------------------------------------------------------------------
let testFirmwareAndSharedInfoVersions () =
    // Load real host firmware if present (via BRCMFMAC_REAL_FW or /lib/firmware/brcm/)
    let envFw = Environment.GetEnvironmentVariable("BRCMFMAC_REAL_FW")
    let candidates =
        [| if not (String.IsNullOrEmpty envFw) then envFw
           "/lib/firmware/brcm/brcmfmac43602-pcie.bin" |]
    let fwBytes, isReal =
        match candidates |> Array.tryFind File.Exists with
        | Some p -> File.ReadAllBytes p, true
        | None -> makeSyntheticFw 65536, false

    for ver in [| 5u; 6u; 7u |] do
        let mem = TestHostMem(0x200000)
        let dev = BrcmfmacDevice(mem)
        dev.SharedVersion <- ver
        let st = makeDriver mem dev
        Brcmfmac.probePci st |> ignore
        Brcmfmac.recognizeChip st |> ignore
        match Brcmfmac.uploadFirmwareAndNvram st fwBytes (defaultNvram ()) with
        | Brcmfmac.BrcmfOk resetVec ->
            check $"fw(v{ver}): TCM download ({fwBytes.Length} B, real={isReal}) + CR4 boot" (resetVec = 0xB840F180u && dev.FwBooted) $"vec=0x{resetVec:x}"
        | Brcmfmac.BrcmfErr e -> check $"fw(v{ver}): upload ok" false $"{e}"

        match Brcmfmac.handshakeSharedInfo st with
        | Brcmfmac.BrcmfOk si ->
            check $"shared-info(v{ver}): version={si.Version} fwid=0x{si.FwId:x} maxFlow={si.MaxFlowRings}"
                (si.Version = ver && si.FwId = 0xEA662A8Cu && si.MaxFlowRings = 8us)
                $"si={si}"
        | Brcmfmac.BrcmfErr e -> check $"shared-info(v{ver}): handshake ok" false $"{e}"

// ---------------------------------------------------------------------------
// 3. IOCTL / IOVAR: cur_etheraddr, WLC_UP, escan, WPA2-PSK connect & wrong-PSK reject
// ---------------------------------------------------------------------------
let testIoctlsScanAndConnect () =
    let mem = TestHostMem(0x200000)
    let dev = BrcmfmacDevice(mem)
    let appleMac = [| 0x02uy; 0x10uy; 0x6Buy; 0x43uy; 0xBAuy; 0x71uy |]
    dev.SetMacAddress appleMac
    let st = makeDriver mem dev
    fullBringUp st (makeSyntheticFw 16384) 32

    match Brcmfmac.getMacAddress st with
    | Brcmfmac.BrcmfOk mac -> checkEq "ioctl: WLC_GET_VAR cur_etheraddr matches Apple MAC" mac appleMac
    | Brcmfmac.BrcmfErr e -> check "ioctl: cur_etheraddr ok" false $"{e}"

    match Brcmfmac.interfaceUp st with
    | Brcmfmac.BrcmfOk () -> check "ioctl: WLC_UP brings firmware interface up" dev.IfaceUp "iface not up"
    | Brcmfmac.BrcmfErr e -> check "ioctl: WLC_UP ok" false $"{e}"

    let bssBuf = Array.zeroCreate<byte> (4 * 48)
    match Brcmfmac.scanNetworks st bssBuf 4 with
    | Brcmfmac.BrcmfOk count ->
        let ssid0Len = int bssBuf.[9]
        let ssid0 = Encoding.ASCII.GetString(bssBuf, 10, ssid0Len)
        let ch0 = int bssBuf.[6]
        let wpa2_0 = bssBuf.[8] = 1uy
        check "iovar: escan returns 2 virtual APs including RBT-AirPort-5G ch=36 WPA2"
            (count = 2 && ssid0 = "RBT-AirPort-5G" && ch0 = 36 && wpa2_0)
            $"count={count} ssid0='{ssid0}' ch={ch0} wpa2={wpa2_0}"
    | Brcmfmac.BrcmfErr e -> check "iovar: escan ok" false $"{e}"

    // Wrong WPA2 passphrase must fail association
    match Brcmfmac.connectWpa2 st "RBT-AirPort-5G" "wrong-password" with
    | Brcmfmac.BrcmfErr (Brcmfmac.ErrIoctlStatus s) ->
        check "wpa2: wrong passphrase rejected with EACCES (-13)" (s = -13 && not dev.Associated) $"status={s}"
    | other -> check "wpa2: wrong passphrase rejected" false $"{other}"

    // Correct WPA2 passphrase associates cleanly
    match Brcmfmac.connectWpa2 st "RBT-AirPort-5G" "rbt-imac-wpa2-password" with
    | Brcmfmac.BrcmfOk () ->
        check "wpa2: connectWpa2 associates to RBT-AirPort-5G"
            (dev.Associated && st.Connected && dev.ConnectedSsid = "RBT-AirPort-5G")
            $"assoc={dev.Associated} ssid={dev.ConnectedSsid}"
    | Brcmfmac.BrcmfErr e -> check "wpa2: connectWpa2 ok" false $"{e}"

// ---------------------------------------------------------------------------
// 4. Dynamic Flow-Ring Create/Delete + 64-Frame Zero-Alloc TX/RX Wraparound Loopback
// ---------------------------------------------------------------------------
let testFlowRingAndZeroAllocLoopback () =
    let mem = TestHostMem(0x200000)
    let dev = BrcmfmacDevice(mem)
    dev.LoopbackEnabled <- true
    let st = makeDriver mem dev
    // Ring depth 32 -> 64 frames wraps TX flow-ring, D2H TX complete, H2D RX post, D2H RX complete twice!
    fullBringUp st (makeSyntheticFw 16384) 32
    Brcmfmac.getMacAddress st |> ignore
    Brcmfmac.interfaceUp st |> ignore

    let da = [| 0x02uy; 0x10uy; 0x6Buy; 0xAAuy; 0xBBuy; 0x01uy |]
    match Brcmfmac.createFlowRing st 0 0x10000UL 32 da with
    | Brcmfmac.BrcmfOk fid -> check "flowring: createFlowRing ID=2 succeeds" (fid = 2 && dev.FlowCreateCount = 1) $"fid={fid}"
    | Brcmfmac.BrcmfErr e -> check "flowring: createFlowRing ok" false $"{e}"

    let txBuf = Array.zeroCreate<byte> 128
    let rxBuf = Array.zeroCreate<byte> 2048

    // Warm up one frame before measuring hot-path allocations
    for b in 0 .. 63 do txBuf.[b] <- byte (b ^^^ 0x33)
    if Brcmfmac.submitTxFrameFast st 0 txBuf 0 64 < 0 then failwith "warmup tx failed"
    if Brcmfmac.reapTxCompleteFast st <> 1 then failwith "warmup tx cmplt failed"
    if Brcmfmac.reapRxFrameIntoFast st rxBuf 0 <> 1 then failwith "warmup rx failed"
    Brcmfmac.readAndAckMailboxIrq st |> ignore

    // 64-frame wraparound TX/RX zero-alloc loopback
    let allocBefore = GC.GetAllocatedBytesForCurrentThread()
    let mutable allOk = true
    let mutable txDone = 0
    let mutable rxDone = 0
    let mutable i = 0
    while i < 64 && allOk do
        let flen = 64 + (i % 48)
        for b in 0 .. 5 do txBuf.[b] <- da.[b]
        for b in 0 .. 5 do txBuf.[6 + b] <- st.Mac.[b]
        txBuf.[12] <- 0x08uy; txBuf.[13] <- 0x00uy
        for b in 14 .. flen - 1 do txBuf.[b] <- byte ((i * 23 + b * 5 + 0x11) &&& 0xFF)
        let pktId = Brcmfmac.submitTxFrameFast st 0 txBuf 0 flen
        if pktId <= 0 then allOk <- false
        if Brcmfmac.reapTxCompleteFast st = 1 then
            if st.LastTxCmplt.RequestId <> uint32 pktId || st.LastTxCmplt.FlowRingId <> 2us || st.LastTxCmplt.Status <> 0us then
                allOk <- false
            txDone <- txDone + 1
        else allOk <- false
        if Brcmfmac.reapRxFrameIntoFast st rxBuf 0 = 1 then
            if st.LastRxCmplt.DataLen <> flen then allOk <- false
            else
                for b in 0 .. flen - 1 do
                    if rxBuf.[b] <> txBuf.[b] then allOk <- false
            rxDone <- rxDone + 1
        else allOk <- false
        let _ = Brcmfmac.readAndAckMailboxIrq st
        i <- i + 1
    let allocAfter = GC.GetAllocatedBytesForCurrentThread()
    let deltaAlloc = allocAfter - allocBefore

    check "loopback: 64 frames wraparound TX+RX bit-exact across 32-entry MsgBuf rings"
        (allOk && txDone = 64 && rxDone = 64)
        $"ok={allOk} tx={txDone} rx={rxDone}"
    check "hot-path: zero heap allocations across 64 MsgBuf TX/RX wraparound frames"
        (deltaAlloc = 0L)
        $"allocated {deltaAlloc} bytes on TX/RX hot path"

    match Brcmfmac.deleteFlowRing st 0 with
    | Brcmfmac.BrcmfOk () -> check "flowring: deleteFlowRing ID=2 succeeds" (dev.FlowDeleteCount = 1 && not st.FlowRings.[0].Active) "delete mismatch"
    | Brcmfmac.BrcmfErr e -> check "flowring: deleteFlowRing ok" false $"{e}"

// ---------------------------------------------------------------------------
// 5. PCIe FLR Reset & Full Re-Boot Recovery
// ---------------------------------------------------------------------------
let testFlrResetRecovery () =
    let mem = TestHostMem(0x200000)
    let dev = BrcmfmacDevice(mem)
    dev.LoopbackEnabled <- true
    let st = makeDriver mem dev
    fullBringUp st (makeSyntheticFw 16384) 16
    Brcmfmac.getMacAddress st |> ignore

    // Trigger FLR via PCIe DevCtl bit 15 at 0xB4
    let flrBefore = dev.FlrCount
    dev.Pci.Write(0xB4, 2, 0x8000u)
    check "flr: DevCtl bit 15 clears FwBooted + HostReady and increments FlrCount"
        (dev.FlrCount = flrBefore + 1 && not dev.FwBooted && not dev.HostReady)
        $"flr={dev.FlrCount} fw={dev.FwBooted}"

    // Re-boot firmware, re-handshake, re-create flow-ring, and verify frame passes!
    fullBringUp st (makeSyntheticFw 16384) 16
    Brcmfmac.getMacAddress st |> ignore
    let da = [| 0x02uy; 0x10uy; 0x6Buy; 0xAAuy; 0xBBuy; 0x01uy |]
    check "flr-recovery: flowring recreate succeeds" (match Brcmfmac.createFlowRing st 0 0x10000UL 16 da with Brcmfmac.BrcmfOk 2 -> true | _ -> false) "flowring recreate failed"
    let pkt = Array.init 64 (fun i -> byte (0x60 + i))
    let rxOut = Array.zeroCreate<byte> 128
    let pid = Brcmfmac.submitTxFrameFast st 0 pkt 0 64
    let txOk = Brcmfmac.reapTxCompleteFast st = 1 && st.LastTxCmplt.RequestId = uint32 pid
    let rxOk = Brcmfmac.reapRxFrameIntoFast st rxOut 0 = 1 && st.LastRxCmplt.DataLen = 64 && Array.forall2 (=) pkt rxOut.[0..63]
    check "flr-recovery: post-FLR TX/RX loopback delivers exact frame" (txOk && rxOk) $"txOk={txOk} rxOk={rxOk}"
    checkEq "dma: zero DMA errors across all brcmfmac tests" dev.DmaErrorCount 0

[<EntryPoint>]
let main _ =
    testPciAndAxiWindowing ()
    testFirmwareAndSharedInfoVersions ()
    testIoctlsScanAndConnect ()
    testFlowRingAndZeroAllocLoopback ()
    testFlrResetRecovery ()
    printfn "Summary: %d passed, %d failed" passed failed
    if failed = 0 then 0 else 1
