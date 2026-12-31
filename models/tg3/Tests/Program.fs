module FakeTg3.Tests.Program

open System
open System.Collections.Generic
open FakeTg3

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

    interface ITg3Dma with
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

let private makeDriver (mem: TestHostMem) (dev: Tg3Device) : Tg3.Tg3State =
    let bus : Tg3.Tg3Bus = {
        Read32 = fun off -> dev.MmioRead32 off
        Write32 = fun off v -> dev.MmioWrite32(off, v)
    }
    let dma : Tg3.Tg3DmaOps = {
        ReadMem = fun a dst off len -> (mem :> ITg3Dma).ReadPhys(a, dst, off, len)
        WriteMem = fun a src off len -> (mem :> ITg3Dma).WritePhys(a, src, off, len)
        Wmb = fun () -> System.Threading.Thread.MemoryBarrier()
        Rmb = fun () -> System.Threading.Thread.MemoryBarrier()
    }
    let pci : Tg3.Tg3PciOps = {
        Read16 = fun off -> uint16 (dev.Pci.Read(off, 2))
        Write16 = fun off v -> dev.Pci.Write(off, 2, uint32 v)
        Read32 = fun off -> dev.Pci.Read(off, 4)
        Write32 = fun off v -> dev.Pci.Write(off, 4, v)
    }
    Tg3.createState bus dma pci

let private bringUp (st: Tg3.Tg3State) (ringLen: int) (rxMaxCoal: uint32) (txMaxCoal: uint32) =
    match Tg3.probePci st with
    | Tg3.Tg3Err e -> failwith $"probePci: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.resetChip st with
    | Tg3.Tg3Err e -> failwith $"resetChip: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.readMacAddress st with
    | Tg3.Tg3Err e -> failwith $"readMacAddress: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.phyInitGigabit st with
    | Tg3.Tg3Err e -> failwith $"phyInitGigabit: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.pollLink st with
    | Tg3.Tg3Err e -> failwith $"pollLink: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.initStatusBlock st 0x01000UL with
    | Tg3.Tg3Err e -> failwith $"initStatusBlock: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.initTxRing st 0x02000UL 0x10000UL 2048 ringLen with
    | Tg3.Tg3Err e -> failwith $"initTxRing: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.initRxStdRing st 0x04000UL 0x90000UL 2048 ringLen with
    | Tg3.Tg3Err e -> failwith $"initRxStdRing: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.initRxRetRing st 0x08000UL ringLen with
    | Tg3.Tg3Err e -> failwith $"initRxRetRing: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.startHardware st 10u 10u rxMaxCoal txMaxCoal with
    | Tg3.Tg3Err e -> failwith $"startHardware: {e}"
    | Tg3.Tg3Ok _ -> ()
    match Tg3.refillRxStdPool st (ringLen - 1) with
    | Tg3.Tg3Err e -> failwith $"refillRxStdPool: {e}"
    | Tg3.Tg3Ok _ -> ()

// ---------------------------------------------------------------------------
// 1. PCI probe, BAR0 64 KiB sizing, indirect register & SRAM access
// ---------------------------------------------------------------------------
let testPciAndIndirect () =
    let mem = TestHostMem(0x200000)
    let dev = Tg3Device(mem)
    let st = makeDriver mem dev
    checkEq "pci: vendor+device 14e4:1686" (dev.Pci.Read(0x00, 4)) 0x168614E4u
    checkEq "pci: class 0x020000" (dev.Pci.Read(0x08, 4) >>> 8) 0x020000u
    // BAR0 64-bit 64 KiB sizing
    dev.Pci.Write(0x10, 4, 0xFFFFFFFFu)
    dev.Pci.Write(0x14, 4, 0xFFFFFFFFu)
    checkEq "pci: BAR0 64 KiB 64-bit mask" (dev.Pci.Read(0x10, 4)) 0xFFFF0004u
    dev.Pci.Write(0x10, 4, 0xB0200000u)
    dev.Pci.Write(0x14, 4, 0u)
    checkEq "pci: BAR0 assigned 0xB0200000" dev.Pci.Bar0Address 0xB0200000UL
    match Tg3.probePci st with
    | Tg3.Tg3Ok cmd ->
        check "pci: probePci enables MEM+BusMaster and reads BCM57766 ASIC rev"
            ((cmd &&& 0x0006us) = 0x0006us && st.DeviceId = 0x1686us && st.AsicRev = 0x57766001u)
            $"cmd=0x{cmd:x} rev=0x{st.AsicRev:x}"
    | Tg3.Tg3Err e -> check "pci: probePci ok" false $"{e}"

    // Indirect PCI register read/write & NIC SRAM memWin read/write
    Tg3.indirectWr32 st Tg3.MAC_LED_CTRL 0x00000800u
    checkEq "indirect: PCI reg write visible via direct MMIO" (Tg3.rd32 st Tg3.MAC_LED_CTRL) 0x00000800u
    checkEq "indirect: PCI reg read matches direct MMIO" (Tg3.indirectRd32 st Tg3.MAC_LED_CTRL) 0x00000800u
    Tg3.memWinWr32 st 0x0500u 0xDEADBEEFu
    checkEq "indirect: MEM_WIN write visible via BAR0 SRAM window" (Tg3.sramRd32 st 0x0500u) 0xDEADBEEFu
    checkEq "indirect: MEM_WIN read matches" (Tg3.memWinRd32 st 0x0500u) 0xDEADBEEFu

// ---------------------------------------------------------------------------
// 2. Full GRC reset, 64-bit DMA enable & NVM/OTP MAC address read
// ---------------------------------------------------------------------------
let testResetAndMac () =
    let mem = TestHostMem(0x200000)
    let dev = Tg3Device(mem)
    let customMac = [| 0x02uy; 0x10uy; 0x6Buy; 0x57uy; 0x76uy; 0x66uy |]
    dev.SetMacAddress customMac
    let st = makeDriver mem dev
    Tg3.probePci st |> ignore
    match Tg3.resetChip st with
    | Tg3.Tg3Ok () ->
        check "reset: GRC_MISC_CFG reset cleared and GRC_MODE/MEMARB/DMA_RW_CTRL set"
            ((Tg3.rd32 st Tg3.GRC_MISC_CFG &&& Tg3.GRC_MISC_CFG_CORECLK_RESET) = 0u
             && Tg3.rd32 st Tg3.GRC_MODE = Tg3.GRC_MODE_DEFAULT
             && Tg3.rd32 st Tg3.MEMARB_MODE = Tg3.MEMARB_MODE_ENABLE
             && dev.Pci.Read(Tg3.TG3PCI_DMA_RW_CTRL, 4) = Tg3.DMA_RWCTRL_DEFAULT)
            "bad post-reset register state"
    | Tg3.Tg3Err e -> check "reset: resetChip ok" false $"{e}"

    match Tg3.readMacAddress st with
    | Tg3.Tg3Ok m -> checkEq "mac: MAC_ADDR_0_HIGH/LOW matches provisioned Apple MAC" m customMac
    | Tg3.Tg3Err e -> check "mac: readMacAddress ok" false $"{e}"

    // Clear MAC_ADDR_0 regs and verify NVM/OTP indirect fallback at 0x7C works
    Tg3.wr32 st Tg3.MAC_ADDR_0_HIGH 0u
    Tg3.wr32 st Tg3.MAC_ADDR_0_LOW 0u
    match Tg3.readMacAddress st with
    | Tg3.Tg3Ok m -> checkEq "mac: NVM fallback at 0x7C recovers MAC" m customMac
    | Tg3.Tg3Err e -> check "mac: NVM fallback ok" false $"{e}"

// ---------------------------------------------------------------------------
// 3. MII/GPHY Gigabit auto-neg & link transitions (1000/100/down)
// ---------------------------------------------------------------------------
let testPhyAndLink () =
    let mem = TestHostMem(0x200000)
    let dev = Tg3Device(mem)
    let st = makeDriver mem dev
    Tg3.probePci st |> ignore
    Tg3.resetChip st |> ignore
    match Tg3.phyRead st Tg3.MII_PHYSID1, Tg3.phyRead st Tg3.MII_PHYSID2 with
    | Tg3.Tg3Ok id1, Tg3.Tg3Ok id2 ->
        check "phy: Broadcom GPHY ID 0362:5d60" (id1 = 0x0362us && id2 = 0x5D60us) $"id={id1:x4}:{id2:x4}"
    | _ -> check "phy: read PHYSID1/2" false "MII read failed"

    check "phy: phyInitGigabit succeeds" (match Tg3.phyInitGigabit st with Tg3.Tg3Ok () -> true | _ -> false) "phyInitGigabit failed"
    match Tg3.pollLink st with
    | Tg3.Tg3Ok ls ->
        check "phy: 1000 Mbps full-duplex link up + GMII MAC_MODE"
            (ls.Up && ls.SpeedMbps = 1000 && ls.FullDuplex
             && (Tg3.rd32 st Tg3.MAC_MODE &&& Tg3.MAC_MODE_PORT_MODE_MASK) = Tg3.MAC_MODE_PORT_MODE_GMII)
            $"ls={ls}"
    | Tg3.Tg3Err e -> check "phy: pollLink 1000F" false $"{e}"

    dev.SetLinkState(true, 100, false)
    match Tg3.pollLink st with
    | Tg3.Tg3Ok ls ->
        check "phy: 100 Mbps half-duplex updates MAC_MODE to MII+HD"
            (ls.Up && ls.SpeedMbps = 100 && not ls.FullDuplex
             && (Tg3.rd32 st Tg3.MAC_MODE &&& Tg3.MAC_MODE_PORT_MODE_MASK) = Tg3.MAC_MODE_PORT_MODE_MII
             && (Tg3.rd32 st Tg3.MAC_MODE &&& Tg3.MAC_MODE_HALF_DUPLEX) <> 0u)
            $"ls={ls}"
    | Tg3.Tg3Err e -> check "phy: pollLink 100H" false $"{e}"

    dev.SetLinkState(false, 0, false)
    match Tg3.pollLink st with
    | Tg3.Tg3Ok ls -> check "phy: link down detected" (not ls.Up && ls.SpeedMbps = 0) $"ls={ls}"
    | Tg3.Tg3Err e -> check "phy: pollLink down" false $"{e}"

// ---------------------------------------------------------------------------
// 4. Status block DMA, 64-frame zero-alloc TX/RX wraparound loopback & MSI coalesce/ack
// ---------------------------------------------------------------------------
let testTxRxWraparoundAndZeroAlloc () =
    let mem = TestHostMem(0x200000)
    let dev = Tg3Device(mem)
    dev.LoopbackEnabled <- true
    // Enable MSI in PCI config
    dev.Pci.Write(0x5A, 2, 0x0081u)
    let st = makeDriver mem dev
    // Ring size 32 -> 64 frames wraps TX, RX Std, and RX Ret rings twice!
    bringUp st 32 4u 4u

    let txBuf = Array.zeroCreate<byte> 128
    let rxBuf = Array.zeroCreate<byte> 2048

    // Warm up one frame so JIT/tiering completes before zero-alloc measurement
    for j in 0 .. 63 do txBuf.[j] <- byte (j ^^^ 0x5A)
    if Tg3.submitTxFrameFast st txBuf 0 64 Tg3.TXD_FLAG_COAL_NOW < 0 then failwith "warmup tx failed"
    if not (Tg3.readStatusBlockFast st) then failwith "warmup status failed"
    let sb0 = st.LastStatus
    Tg3.reapTxCount st sb0.TxConsumer |> ignore
    if Tg3.reapRxFrameIntoFast st sb0.RxRetProducer rxBuf 0 <> 1 then failwith "warmup rx failed"
    Tg3.ackInterrupt st sb0.Tag

    // Measure allocations across 64-frame TX/RX wraparound loopback (coalesce batch = 4)
    let allocBefore = GC.GetAllocatedBytesForCurrentThread()
    let mutable allMatched = true
    let mutable reapedTx = 0
    let mutable reapedRx = 0
    let mutable statusTagsSeen = 0
    let mutable prevTag = st.LastStatusTag
    let mutable i = 0
    while i < 64 && allMatched do
        let flen = 64 + (i % 48)
        for b in 0 .. flen - 1 do
            txBuf.[b] <- byte ((i * 17 + b * 3 + 0x21) &&& 0xFF)
        let flags = if (i % 4) = 3 then Tg3.TXD_FLAG_COAL_NOW else 0u
        if Tg3.submitTxFrameFast st txBuf 0 flen flags < 0 then allMatched <- false
        if (i % 4) = 3 then
            if not (Tg3.readStatusBlockFast st) then allMatched <- false
            else
                let sb = st.LastStatus
                if (sb.Status &&& Tg3.SD_STATUS_UPDATED) = 0u || sb.Tag = prevTag then
                    allMatched <- false
                prevTag <- sb.Tag
                statusTagsSeen <- statusTagsSeen + 1
                reapedTx <- reapedTx + Tg3.reapTxCount st sb.TxConsumer
                let mutable rxDone = false
                while not rxDone do
                    let rc = Tg3.reapRxFrameIntoFast st sb.RxRetProducer rxBuf 0
                    if rc = 1 then
                        let meta = st.LastRxMeta
                        let expIdx = reapedRx
                        let expLen = 64 + (expIdx % 48)
                        if meta.FrameLen <> expLen || meta.HasError || not meta.IpCsumOk then
                            allMatched <- false
                        else
                            for b in 0 .. expLen - 1 do
                                let expByte = byte ((expIdx * 17 + b * 3 + 0x21) &&& 0xFF)
                                if rxBuf.[b] <> expByte then allMatched <- false
                        reapedRx <- reapedRx + 1
                    elif rc = 0 then rxDone <- true
                    else allMatched <- false; rxDone <- true
                Tg3.ackInterrupt st sb.Tag
        i <- i + 1
    let allocAfter = GC.GetAllocatedBytesForCurrentThread()
    let deltaAlloc = allocAfter - allocBefore

    check "loopback: 64 frames wraparound TX+RX bit-exact across 32-entry rings"
        (allMatched && reapedTx = 64 && reapedRx = 64)
        $"matched={allMatched} tx={reapedTx} rx={reapedRx}"
    check "status-block + msi-coalesce: 16 coalesced batches (4 frames/batch) + tagged acks"
        (statusTagsSeen = 16 && dev.IrqAcksCount >= 16UL && dev.StatusWritesCount >= 16UL)
        $"tags={statusTagsSeen} acks={dev.IrqAcksCount} sw={dev.StatusWritesCount}"
    check "hot-path: zero heap allocations across 64 TX/RX wraparound frames"
        (deltaAlloc = 0L)
        $"allocated {deltaAlloc} bytes on TX/RX hot path"

// ---------------------------------------------------------------------------
// 5. MSI mask/unmask stale-tag re-fire + FLR recovery
// ---------------------------------------------------------------------------
let testMsiAckAndFlrRecovery () =
    let mem = TestHostMem(0x200000)
    let dev = Tg3Device(mem)
    dev.LoopbackEnabled <- true
    let st = makeDriver mem dev
    bringUp st 16 1u 1u

    // Mask IRQ, transmit a frame so statusTag advances, then ack with STALE tag 0 -> IRQ must re-assert!
    Tg3.maskInterrupts st
    let pkt = Array.init 64 (fun i -> byte (0xA0 + i))
    check "msi: submit while masked succeeds" (match Tg3.submitTxFrame st pkt 0 64 Tg3.TXD_FLAG_COAL_NOW with Tg3.Tg3Ok _ -> true | _ -> false) "tx fail"
    let tagNow = dev.LastStatusTag
    mem.ClearTransitions()
    Tg3.ackInterrupt st 0u // stale tag != tagNow
    check "msi: stale-tag ack re-asserts IRQ immediately" dev.IrqLineAsserted "IRQ did not re-assert on stale tag"
    Tg3.ackInterrupt st tagNow // matching tag clears IRQ
    check "msi: matching-tag ack clears IRQ line" (not dev.IrqLineAsserted) "IRQ remained asserted"

    // Trigger PCIe Function Level Reset (FLR via DevCtl bit 15 at 0xD4)
    let flrBefore = dev.FlrCount
    dev.Pci.Write(0xD4, 2, 0x8000u)
    check "flr: DevCtl bit 15 increments FlrCount and clears MAC_TX_MODE/RX_MODE"
        (dev.FlrCount = flrBefore + 1 && Tg3.rd32 st Tg3.MAC_TX_MODE = 0u && Tg3.rd32 st Tg3.MAC_RX_MODE = 0u)
        $"flr={dev.FlrCount}"

    // Re-bring-up after FLR and verify traffic flows cleanly again!
    bringUp st 16 1u 1u
    let rxOut = Array.zeroCreate<byte> 128
    match Tg3.submitTxFrame st pkt 0 64 Tg3.TXD_FLAG_COAL_NOW with
    | Tg3.Tg3Ok _ ->
        match Tg3.readStatusBlock st with
        | Tg3.Tg3Ok sb ->
            Tg3.reapTxCompletions st sb.TxConsumer (fun _ -> ()) |> ignore
            match Tg3.reapRxFrameInto st sb.RxRetProducer rxOut 0 with
            | Tg3.Tg3Ok (Some meta) ->
                let eq = meta.FrameLen = 64 && Array.forall2 (=) pkt rxOut.[0..63]
                check "flr-recovery: post-FLR TX/RX loopback delivers exact frame" eq $"len={meta.FrameLen}"
                Tg3.ackInterrupt st sb.Tag
            | other -> check "flr-recovery: post-FLR RX" false $"{other}"
        | Tg3.Tg3Err e -> check "flr-recovery: status block" false $"{e}"
    | Tg3.Tg3Err e -> check "flr-recovery: post-FLR TX" false $"{e}"

    checkEq "dma: zero DMA errors across all normal & FLR tests" dev.DmaErrorCount 0

[<EntryPoint>]
let main _ =
    testPciAndIndirect ()
    testResetAndMac ()
    testPhyAndLink ()
    testTxRxWraparoundAndZeroAlloc ()
    testMsiAckAndFlrRecovery ()
    printfn "Summary: %d passed, %d failed" passed failed
    if failed = 0 then 0 else 1
