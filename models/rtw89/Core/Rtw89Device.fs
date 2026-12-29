/// Realtek RTL8852AE (10ec:8852) PCIe Wi-Fi 6 device model.
/// Combines PCIe config space, MAC/power/EFUSE/mailbox engine, WCPU firmware
/// download & H2C/C2H engine, and full AXIDMA TX/RX BD rings (CH0, CH12, RXQ, RPQ)
/// with interrupt masking, W1C status registers, fault injection, and reset recovery.
namespace FakeRtw89

open System

/// Host DMA & interrupt callback interface implemented by a hypervisor/harness/test.
type IRtw89Dma =
    abstract member ReadPhys: addr: uint64 * dst: byte[] * offset: int * len: int -> bool
    abstract member WritePhys: addr: uint64 * src: byte[] * offset: int * len: int -> bool
    abstract member RaiseIrq: asserted: bool -> unit

/// State of a single PCIe AXIDMA TX or RX buffer descriptor ring.
[<Struct>]
type Rtw89RingState =
    { mutable Desa: uint64
      mutable Num: uint16
      mutable HostIdx: uint16
      mutable HwIdx: uint16
      mutable Stopped: bool }

type Rtw89Device(dma: IRtw89Dma) =
    let mac = Rtw89Mac()
    let fw = Rtw89Fw()

    let mutable ach0 = { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
    let mutable ch12 = { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
    let mutable rxq  = { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
    let mutable rpq  = { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }

    let mutable pcieInitCfg1 = 0u
    let mutable pcieDmaStop1 = 0u
    let mutable himr00 = 0u
    let mutable hisr00 = 0u
    let mutable himr01 = 0u
    let mutable hisr01 = 0u
    let mutable himr10 = 0u
    let mutable hisr10 = 0u
    let mutable irqAsserted = false

    let mutable loopbackEnabled = false
    let mutable onTxFrame: (byte[] -> unit) = fun _ -> ()
    let mutable onCh12Trace: (byte[] -> unit) = fun _ -> ()
    let mutable faultDmaError = false

    let mutable txFramesCount = 0
    let mutable rxFramesCount = 0
    let mutable c2hFramesCount = 0
    let mutable droppedRxCount = 0
    let mutable dmaErrorCount = 0
    let scanBeacons = System.Collections.Generic.List<byte[]>()

    let mutable pciRef: Rtw89Pci = Unchecked.defaultof<Rtw89Pci>

    let updateIrq () =
        let pending =
            ((hisr00 &&& himr00) <> 0u)
            || ((hisr01 &&& himr01) <> 0u)
            || ((hisr10 &&& himr10) <> 0u)
        let shouldAssert = pending && not pciRef.IntxDisabled
        if shouldAssert <> irqAsserted then
            irqAsserted <- shouldAssert
            dma.RaiseIrq shouldAssert

    let raiseHisr00 (bits: uint32) =
        hisr00 <- hisr00 ||| bits
        updateIrq ()

    let raiseHisr01 (bits: uint32) =
        hisr01 <- hisr01 ||| bits
        hisr10 <- hisr10 ||| bits
        updateIrq ()

    let dmaRead (addr: uint64) (dst: byte[]) (offset: int) (len: int) : bool =
        if faultDmaError || not pciRef.BusMasterEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            raiseHisr01 Rtw89Regs.B_AX_TXDMA_ERR_INT_EN
            false
        else
            let ok = dma.ReadPhys(addr, dst, offset, len)
            if not ok then
                dmaErrorCount <- dmaErrorCount + 1
                raiseHisr01 Rtw89Regs.B_AX_TXDMA_ERR_INT_EN
            ok

    let dmaWrite (addr: uint64) (src: byte[]) (offset: int) (len: int) : bool =
        if faultDmaError || not pciRef.BusMasterEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            raiseHisr01 Rtw89Regs.B_AX_TXDMA_ERR_INT_EN
            false
        else
            let ok = dma.WritePhys(addr, src, offset, len)
            if not ok then
                dmaErrorCount <- dmaErrorCount + 1
                raiseHisr01 Rtw89Regs.B_AX_TXDMA_ERR_INT_EN
            ok

    let resetRings () =
        ach0 <- { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
        ch12 <- { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
        rxq  <- { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
        rpq  <- { Desa = 0UL; Num = 0us; HostIdx = 0us; HwIdx = 0us; Stopped = false }
        pcieInitCfg1 <- 0u
        pcieDmaStop1 <- 0u
        himr00 <- 0u
        hisr00 <- 0u
        himr01 <- 0u
        hisr01 <- 0u
        himr10 <- 0u
        hisr10 <- 0u
        if irqAsserted then
            irqAsserted <- false
            dma.RaiseIrq false

    let resetDevice () =
        mac.Reset()
        fw.Reset()
        faultDmaError <- false
        resetRings ()

    let pci =
        let p =
            Rtw89Pci(
                (fun () ->
                    // PCIe FLR resets internal MAC/FW/DMA state while preserving PCI config basics.
                    resetDevice ()),
                (fun _oldPs newPs ->
                    if newPs = 3 then
                        // D3hot: clear IRQ line and drop MAC power state.
                        if irqAsserted then
                            irqAsserted <- false
                            dma.RaiseIrq false),
                (fun _bm -> ())
            )
        p

    do pciRef <- pci

    let writeRxDescriptorBuffer (ring: byref<Rtw89RingState>) (pktType: int) (payload: byte[]) (fullIntBit: uint32) (doneIntBit: uint32) : bool =
        if ring.Num = 0us || ring.Desa = 0UL || ring.Stopped then
            droppedRxCount <- droppedRxCount + 1
            raiseHisr00 fullIntBit
            false
        else
            let nextHw = uint16 ((int ring.HwIdx + 1) % int ring.Num)
            if nextHw = ring.HostIdx then
                // Ring full (no posted free BD).
                droppedRxCount <- droppedRxCount + 1
                raiseHisr00 fullIntBit
                false
            else
                // Fetch `struct rtw89_pci_rx_bd_32` (8 bytes: buf_size u16, rsvd u16, dma u32).
                let bdAddr = ring.Desa + uint64 (int ring.HwIdx * 8)
                let bdBuf = Array.zeroCreate<byte> 8
                if not (dmaRead bdAddr bdBuf 0 8) then
                    false
                else
                    let bufSize = Le.u16 bdBuf 0
                    let bufAddr = uint64 (Le.u32 bdBuf 4)
                    let totalLen = Rtw89Regs.RTW89_RXBD_INFO_SIZE + Rtw89Regs.RTW89_RXD_SHORT_SIZE + payload.Length
                    if bufSize > 0 && totalLen > bufSize then
                        droppedRxCount <- droppedRxCount + 1
                        raiseHisr00 fullIntBit
                        false
                    else
                        let outBuf = Array.zeroCreate<byte> totalLen
                        // 4-byte `rtw89_pci_rxbd_info`: FS|LS + pktlen (RXD + payload).
                        let rxBdPayloadLen = Rtw89Regs.RTW89_RXD_SHORT_SIZE + payload.Length
                        let infoVal =
                            uint32 (rxBdPayloadLen &&& 0x3FFF)
                            ||| (uint32 Rtw89Regs.RTW89_PCI_RXBD_FS <<< 16)
                            ||| (uint32 Rtw89Regs.RTW89_PCI_RXBD_LS <<< 16)
                        Le.put32 outBuf 0 infoVal

                        // 24-byte short RXD at offset 4.
                        let rxdOff = Rtw89Regs.RTW89_RXBD_INFO_SIZE
                        let dword0 =
                            uint32 (payload.Length &&& 0x3FFF)
                            ||| (uint32 (pktType &&& 0xF) <<< 24)
                        Le.put32 outBuf rxdOff dword0

                        // Copy payload right after RXD.
                        Array.blit payload 0 outBuf (rxdOff + Rtw89Regs.RTW89_RXD_SHORT_SIZE) payload.Length

                        if not (dmaWrite bufAddr outBuf 0 totalLen) then
                            false
                        else
                            ring.HwIdx <- nextHw
                            raiseHisr00 doneIntBit
                            true

    let emitC2hOnRpq (pkt: byte[]) =
        if writeRxDescriptorBuffer &rpq Rtw89Regs.RTW89_PKT_TYPE_C2H pkt Rtw89Regs.B_AX_RPQBD_FULL_INT_EN Rtw89Regs.B_AX_RPQDMA_INT_EN then
            c2hFramesCount <- c2hFramesCount + 1

    let injectRxFrameInternal (frame: byte[]) =
        if writeRxDescriptorBuffer &rxq Rtw89Regs.RTW89_PKT_TYPE_WIFI frame Rtw89Regs.B_AX_RDU_INT_EN Rtw89Regs.B_AX_RXDMA_INT_EN then
            rxFramesCount <- rxFramesCount + 1
            true
        else
            false

    let drainTxRing (ring: byref<Rtw89RingState>) (intBit: uint32) (handler: byte[] -> unit) =
        if ring.Num > 0us && ring.Desa <> 0UL && not ring.Stopped then
            let mutable processedAny = false
            let mutable keepGoing = true
            let bdBuf = Array.zeroCreate<byte> 8
            while keepGoing && ring.HwIdx <> ring.HostIdx do
                let bdAddr = ring.Desa + uint64 (int ring.HwIdx * 8)
                if not (dmaRead bdAddr bdBuf 0 8) then
                    keepGoing <- false
                else
                    // `struct rtw89_pci_tx_bd_32`: length:u16, option:u16, dma:u32
                    let length = Le.u16 bdBuf 0
                    let bufAddr = uint64 (Le.u32 bdBuf 4)
                    if length = 0 then
                        ring.HwIdx <- uint16 ((int ring.HwIdx + 1) % int ring.Num)
                        processedAny <- true
                    else
                        let pkt = Array.zeroCreate<byte> length
                        if not (dmaRead bufAddr pkt 0 length) then
                            keepGoing <- false
                        else
                            ring.HwIdx <- uint16 ((int ring.HwIdx + 1) % int ring.Num)
                            processedAny <- true
                            handler pkt
            if processedAny then
                raiseHisr00 intBit

    let handleAch0Tx (pkt: byte[]) =
        txFramesCount <- txFramesCount + 1
        onTxFrame pkt
        if loopbackEnabled then
            injectRxFrameInternal pkt |> ignore

    do
        mac.SetC2hRegCallback(fun () -> raiseHisr00 Rtw89Regs.B_AX_C2HREG_INT_EN)
        mac.SetH2cRegAckCallback(fun () -> raiseHisr01 Rtw89Regs.B_AX_H2CREG_ACK_INT_EN)
        fw.SetEmitC2hCallback emitC2hOnRpq
        fw.SetFwdlErrorCallback(fun (st, msg) ->
            mac.SetFault($"FWDL failed: {st} ({msg})")
            raiseHisr01 Rtw89Regs.B_AX_FWDL_ERR_INT_EN)
        fw.SetFwReadyCallback(fun () ->
            mac.ClearFault())
        fw.SetScanHandler(fun _chCount ->
            for beacon in scanBeacons do
                injectRxFrameInternal beacon |> ignore)

    let packIdx (r: Rtw89RingState) =
        uint32 r.HostIdx ||| (uint32 r.HwIdx <<< 16)

    member _.Pci = pci
    member _.Mac = mac
    member _.Fw = fw
    member _.IrqAsserted = irqAsserted
    member _.Hisr00 = hisr00
    member _.Himr00 = himr00
    member _.Hisr01 = hisr01
    member _.Himr01 = himr01
    member _.TxFramesCount = txFramesCount
    member _.RxFramesCount = rxFramesCount
    member _.C2hFramesCount = c2hFramesCount
    member _.DroppedRxCount = droppedRxCount
    member _.DmaErrorCount = dmaErrorCount

    member _.Ach0Ring = ach0
    member _.Ch12Ring = ch12
    member _.RxqRing = rxq
    member _.RpqRing = rpq

    member _.LoopbackEnabled
        with get() = loopbackEnabled
        and set v = loopbackEnabled <- v

    member _.SetTxFrameHook(hook: byte[] -> unit) = onTxFrame <- hook
    member _.SetCh12TraceHook(hook: byte[] -> unit) = onCh12Trace <- hook
    member _.InjectDmaFault(enabled: bool) = faultDmaError <- enabled

    member _.TriggerSerFault(reason: string) =
        mac.SetFault reason
        raiseHisr01 Rtw89Regs.B_AX_SER_INT_EN

    /// Injects an incoming wireless/data frame into the RXQ BD ring.
    member _.InjectRxFrame(frame: byte[]) : bool =
        injectRxFrameInternal frame

    /// Registers a beacon/probe-response frame emitted onto RXQ when SCAN H2C executes.
    member _.AddScanBeacon(beacon: byte[]) =
        scanBeacons.Add(Array.copy beacon)

    member _.ClearScanBeacons() =
        scanBeacons.Clear()

    /// Injects a raw packet onto the RPQ ring with the specified RXD pkt_type (for C2H error/malformed tests).
    member _.InjectRawRpqPacket(pktType: int, payload: byte[]) : bool =
        if writeRxDescriptorBuffer &rpq pktType payload Rtw89Regs.B_AX_RPQBD_FULL_INT_EN Rtw89Regs.B_AX_RPQDMA_INT_EN then
            c2hFramesCount <- c2hFramesCount + 1
            true
        else
            false

    /// Full hardware reset (clears MAC, FW, rings, IRQs, fault injection flags).
    member _.Reset() =
        resetDevice ()
        pci.Reset()

    /// Re-evaluates INTx/IRQ line state (e.g. after PCI Command INTx Disable write).
    member _.RefreshIrq() = updateIrq ()

    member _.MmioRead32(offset: uint32) : uint32 =
        match offset with
        | Rtw89Regs.R_AX_WCPU_FW_CTRL -> fw.ReadCtrl()
        | Rtw89Regs.R_AX_PCIE_INIT_CFG1 -> pcieInitCfg1
        | Rtw89Regs.R_AX_PCIE_DMA_STOP1 -> pcieDmaStop1
        | Rtw89Regs.R_AX_RXQ_RXBD_NUM ->
            uint32 rxq.Num ||| (uint32 rpq.Num <<< 16)
        | Rtw89Regs.R_AX_ACH0_TXBD_NUM -> uint32 ach0.Num
        | Rtw89Regs.R_AX_CH12_TXBD_NUM -> uint32 ch12.Num
        | Rtw89Regs.R_AX_RXQ_RXBD_IDX -> packIdx rxq
        | Rtw89Regs.R_AX_RPQ_RXBD_IDX -> packIdx rpq
        | Rtw89Regs.R_AX_ACH0_TXBD_IDX -> packIdx ach0
        | Rtw89Regs.R_AX_CH12_TXBD_IDX -> packIdx ch12
        | Rtw89Regs.R_AX_PCIE_HIMR00 -> himr00
        | Rtw89Regs.R_AX_PCIE_HISR00 -> hisr00
        | Rtw89Regs.R_AX_PCIE_HIMR01 -> himr01
        | Rtw89Regs.R_AX_PCIE_HISR01 -> hisr01
        | Rtw89Regs.R_AX_PCIE_HIMR10 -> himr10
        | Rtw89Regs.R_AX_PCIE_HISR10 -> hisr10
        | Rtw89Regs.R_AX_RXQ_RXBD_DESA_L -> uint32 (rxq.Desa &&& 0xFFFFFFFFUL)
        | Rtw89Regs.R_AX_RXQ_RXBD_DESA_H -> uint32 (rxq.Desa >>> 32)
        | Rtw89Regs.R_AX_RPQ_RXBD_DESA_L -> uint32 (rpq.Desa &&& 0xFFFFFFFFUL)
        | Rtw89Regs.R_AX_RPQ_RXBD_DESA_H -> uint32 (rpq.Desa >>> 32)
        | Rtw89Regs.R_AX_ACH0_TXBD_DESA_L -> uint32 (ach0.Desa &&& 0xFFFFFFFFUL)
        | Rtw89Regs.R_AX_ACH0_TXBD_DESA_H -> uint32 (ach0.Desa >>> 32)
        | Rtw89Regs.R_AX_CH12_TXBD_DESA_L -> uint32 (ch12.Desa &&& 0xFFFFFFFFUL)
        | Rtw89Regs.R_AX_CH12_TXBD_DESA_H -> uint32 (ch12.Desa >>> 32)
        | _ ->
            match mac.Read32 offset with
            | Some v -> v
            | None -> 0u

    member _.MmioWrite32(offset: uint32, value: uint32) =
        match offset with
        | Rtw89Regs.R_AX_WCPU_FW_CTRL ->
            fw.WriteCtrl value
        | Rtw89Regs.R_AX_PCIE_INIT_CFG1 ->
            // B_AX_RST_BDRAM (BIT(3)) self-clears immediately once BDRAM reset finishes.
            pcieInitCfg1 <- value &&& ~~~Rtw89Regs.B_AX_RST_BDRAM
        | Rtw89Regs.R_AX_PCIE_DMA_STOP1 ->
            pcieDmaStop1 <- value
            // Real RTL8852AE R_AX_PCIE_DMA_STOP1 layout sets bits 8..19 for ACH/MGQ/HIQ
            // and clears BIT(18) (0x40000) for CH12 FWCMD and BIT(20) (0x100000) for RX/RPQ.
            // Keep legacy bit layout when none of bits 8..11 are set (used by drivers/network/rtw89.fs/tests).
            if (value &&& 0x00000F00u) <> 0u then
                ach0.Stopped <- (value &&& 0x00000100u) <> 0u
                ch12.Stopped <- (value &&& 0x00040000u) <> 0u
                rxq.Stopped  <- (value &&& 0x00100000u) <> 0u
                rpq.Stopped  <- (value &&& 0x00100000u) <> 0u
            else
                ach0.Stopped <- (value &&& Rtw89Regs.B_AX_STOP_ACH0) <> 0u
                ch12.Stopped <- (value &&& Rtw89Regs.B_AX_STOP_CH12) <> 0u
                rxq.Stopped  <- (value &&& Rtw89Regs.B_AX_STOP_RXQ) <> 0u
                rpq.Stopped  <- (value &&& Rtw89Regs.B_AX_STOP_RPQ) <> 0u
        | Rtw89Regs.R_AX_TXBD_RWPTR_CLR1 ->
            if (value &&& Rtw89Regs.B_AX_CLR_ACH0_IDX) <> 0u then
                ach0.HostIdx <- 0us
                ach0.HwIdx <- 0us
            if (value &&& Rtw89Regs.B_AX_CLR_CH12_IDX) <> 0u then
                ch12.HostIdx <- 0us
                ch12.HwIdx <- 0us
        | Rtw89Regs.R_AX_TXBD_RWPTR_CLR2 ->
            // Real RTL8852AE clears CH12 (FWCMD) indices via 0x1314.
            if (value &&& 0x3u) <> 0u then
                ch12.HostIdx <- 0us
                ch12.HwIdx <- 0us
        | Rtw89Regs.R_AX_RXBD_RWPTR_CLR ->
            if (value &&& Rtw89Regs.B_AX_CLR_RXQ_IDX) <> 0u then
                rxq.HostIdx <- 0us
                rxq.HwIdx <- 0us
            if (value &&& Rtw89Regs.B_AX_CLR_RPQ_IDX) <> 0u then
                rpq.HostIdx <- 0us
                rpq.HwIdx <- 0us
        | Rtw89Regs.R_AX_RXQ_RXBD_NUM ->
            rxq.Num <- uint16 (value &&& 0xFFFFu)
            if (value >>> 16) <> 0u then
                rpq.Num <- uint16 (value >>> 16)
        | Rtw89Regs.R_AX_ACH0_TXBD_NUM ->
            ach0.Num <- uint16 (value &&& 0xFFFFu)
        | Rtw89Regs.R_AX_CH12_TXBD_NUM ->
            ch12.Num <- uint16 (value &&& 0xFFFFu)
        | Rtw89Regs.R_AX_RXQ_RXBD_IDX ->
            rxq.HostIdx <- uint16 (value &&& 0xFFFFu)
        | Rtw89Regs.R_AX_RPQ_RXBD_IDX ->
            rpq.HostIdx <- uint16 (value &&& 0xFFFFu)
        | Rtw89Regs.R_AX_ACH0_TXBD_IDX ->
            ach0.HostIdx <- uint16 (value &&& 0xFFFFu)
            drainTxRing &ach0 Rtw89Regs.B_AX_TXDMA_CH0_INT_EN handleAch0Tx
        | Rtw89Regs.R_AX_CH12_TXBD_IDX ->
            ch12.HostIdx <- uint16 (value &&& 0xFFFFu)
            drainTxRing &ch12 Rtw89Regs.B_AX_TXDMA_CH12_INT_EN (fun pkt ->
                onCh12Trace pkt
                fw.ProcessCh12Packet pkt)
        | Rtw89Regs.R_AX_PCIE_HIMR00 ->
            himr00 <- value
            updateIrq ()
        | Rtw89Regs.R_AX_PCIE_HISR00 ->
            // Write-1-to-clear (W1C).
            hisr00 <- hisr00 &&& ~~~value
            updateIrq ()
        | Rtw89Regs.R_AX_PCIE_HIMR01 ->
            himr01 <- value
            updateIrq ()
        | Rtw89Regs.R_AX_PCIE_HISR01 ->
            hisr01 <- hisr01 &&& ~~~value
            updateIrq ()
        | Rtw89Regs.R_AX_PCIE_HIMR10 ->
            himr10 <- value
            updateIrq ()
        | Rtw89Regs.R_AX_PCIE_HISR10 ->
            hisr10 <- hisr10 &&& ~~~value
            updateIrq ()
        | Rtw89Regs.R_AX_RXQ_RXBD_DESA_L ->
            rxq.Desa <- (rxq.Desa &&& 0xFFFFFFFF00000000UL) ||| uint64 value
        | Rtw89Regs.R_AX_RXQ_RXBD_DESA_H ->
            rxq.Desa <- (rxq.Desa &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
        | Rtw89Regs.R_AX_RPQ_RXBD_DESA_L ->
            rpq.Desa <- (rpq.Desa &&& 0xFFFFFFFF00000000UL) ||| uint64 value
        | Rtw89Regs.R_AX_RPQ_RXBD_DESA_H ->
            rpq.Desa <- (rpq.Desa &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
        | Rtw89Regs.R_AX_ACH0_TXBD_DESA_L ->
            ach0.Desa <- (ach0.Desa &&& 0xFFFFFFFF00000000UL) ||| uint64 value
        | Rtw89Regs.R_AX_ACH0_TXBD_DESA_H ->
            ach0.Desa <- (ach0.Desa &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
        | Rtw89Regs.R_AX_CH12_TXBD_DESA_L ->
            ch12.Desa <- (ch12.Desa &&& 0xFFFFFFFF00000000UL) ||| uint64 value
        | Rtw89Regs.R_AX_CH12_TXBD_DESA_H ->
            ch12.Desa <- (ch12.Desa &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
        | _ ->
            mac.Write32(offset, value) |> ignore
            // Reset WCPU firmware state when WCPU_EN is explicitly cleared (e.g. reload).
            if offset = Rtw89Regs.R_AX_PLATFORM_ENABLE && (value &&& Rtw89Regs.B_AX_WCPU_EN) = 0u then
                fw.Reset()
            // When platform + MAC CPU enable completes, let WCPU advertise FWDL readiness.
            if offset = Rtw89Regs.R_AX_PLATFORM_ENABLE || offset = Rtw89Regs.R_AX_SYS_FUNC_EN then
                match mac.State with
                | MacEnabled | DmacEnabled | CmacEnabled -> fw.EnterBootRom()
                | _ -> ()

    /// Byte-granular BAR2 MMIO read supporting 1/2/4-byte accesses (including 16-bit regs like R_AX_SYS_FUNC_EN and *_NUM).
    member this.BarRead(offset: uint64, dst: byte[], len: int) =
        let off = uint32 offset
        if len = 2 && off = Rtw89Regs.R_AX_RPQ_RXBD_NUM then
            Le.put16 dst 0 (int rpq.Num)
        elif len = 2 && off = Rtw89Regs.R_AX_RXQ_RXBD_NUM then
            Le.put16 dst 0 (int rxq.Num)
        elif len = 2 && off = Rtw89Regs.R_AX_ACH0_TXBD_NUM then
            Le.put16 dst 0 (int ach0.Num)
        elif len = 2 && off = Rtw89Regs.R_AX_CH12_TXBD_NUM then
            Le.put16 dst 0 (int ch12.Num)
        elif len = 2 && off = Rtw89Regs.R_AX_SYS_FUNC_EN then
            Le.put16 dst 0 (int (this.MmioRead32 off &&& 0xFFFFu))
        elif len = 4 then
            Le.put32 dst 0 (this.MmioRead32 off)
        else
            for i in 0 .. len - 1 do
                let aligned = (off + uint32 i) &&& ~~~3u
                let shift = int (((off + uint32 i) &&& 3u) * 8u)
                dst.[i] <- byte (this.MmioRead32 aligned >>> shift)

    /// Byte-granular BAR2 MMIO write supporting 1/2/4-byte accesses (including 16-bit regs like R_AX_SYS_FUNC_EN and *_NUM).
    member this.BarWrite(offset: uint64, src: byte[], len: int) =
        let off = uint32 offset
        if len = 2 && off = Rtw89Regs.R_AX_RPQ_RXBD_NUM then
            rpq.Num <- uint16 (Le.u16 src 0)
        elif len = 2 && off = Rtw89Regs.R_AX_RXQ_RXBD_NUM then
            rxq.Num <- uint16 (Le.u16 src 0)
        elif len = 2 && off = Rtw89Regs.R_AX_ACH0_TXBD_NUM then
            ach0.Num <- uint16 (Le.u16 src 0)
        elif len = 2 && off = Rtw89Regs.R_AX_CH12_TXBD_NUM then
            ch12.Num <- uint16 (Le.u16 src 0)
        elif len = 2 && off = Rtw89Regs.R_AX_SYS_FUNC_EN then
            this.MmioWrite32(off, uint32 (Le.u16 src 0))
        elif len = 4 then
            this.MmioWrite32(off, Le.u32 src 0)
        else
            for i in 0 .. len - 1 do
                let aligned = (off + uint32 i) &&& ~~~3u
                let shift = int (((off + uint32 i) &&& 3u) * 8u)
                let cur = this.MmioRead32 aligned
                let next = (cur &&& ~~~(0xFFu <<< shift)) ||| (uint32 src.[i] <<< shift)
                this.MmioWrite32(aligned, next)
