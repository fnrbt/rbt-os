namespace FakeTg3

open System
open System.Collections.Generic

/// Host DMA + IRQ callbacks implemented by NativeAOT C ABI (fsc-pci-model) or unit test harness.
type ITg3Dma =
    abstract ReadPhys: addr: uint64 * dst: byte[] * offset: int * len: int -> bool
    abstract WritePhys: addr: uint64 * src: byte[] * offset: int * len: int -> bool
    abstract RaiseIrq: asserted: bool -> unit

module internal Le =
    let u16 (b: byte[]) (o: int) : int =
        int b.[o] ||| (int b.[o + 1] <<< 8)
    let u32 (b: byte[]) (o: int) : uint32 =
        uint32 b.[o]
        ||| (uint32 b.[o + 1] <<< 8)
        ||| (uint32 b.[o + 2] <<< 16)
        ||| (uint32 b.[o + 3] <<< 24)
    let put16 (b: byte[]) (o: int) (v: int) =
        b.[o]     <- byte (v &&& 0xFF)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFF)
    let put32 (b: byte[]) (o: int) (v: uint32) =
        b.[o]     <- byte (v &&& 0xFFu)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
        b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
        b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

/// Emulated PCIe configuration space for Broadcom BCM57766 (14e4:1686).
/// BAR0 is 64-bit MMIO, 64 KiB (0x10000). Includes PM (0x48), MSI (0x58),
/// PCIe cap (0xCC, with FLR support), and Tigon3 indirect/host-ctrl registers (0x68..0xBC).
type Tg3PciConfig(onFlr: unit -> unit, onIndirectRegRd: uint32 -> uint32, onIndirectRegWr: uint32 -> uint32 -> unit, onMemWinRd: uint32 -> uint32, onMemWinWr: uint32 -> uint32 -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let mutable bar0Size = 0x10000UL
    let mutable bar0Base = 0UL
    let mutable bar0Sizing = false
    let mutable regBaseAddr = 0u
    let mutable memWinBaseAddr = 0u
    let mutable miscHostCtrl = 0x5776008Au
    let mutable dmaRwCtrl = 0x76180000u
    let mutable pciState = 0x00000004u
    let mutable clockCtrl = 0u

    let initDefaults () =
        Array.Clear(cfg, 0, cfg.Length)
        // Vendor 0x14E4, Device 0x1686 (BCM57766)
        Le.put16 cfg 0x00 0x14E4
        Le.put16 cfg 0x02 0x1686
        // Command = 0, Status = CapList (0x0010)
        Le.put16 cfg 0x04 0x0000
        Le.put16 cfg 0x06 0x0010
        // Rev 0x01, Class 0x020000 (Ethernet)
        Le.put32 cfg 0x08 0x02000001u
        // Header type 0
        cfg.[0x0E] <- 0x00uy
        // BAR0 64-bit memory
        Le.put32 cfg 0x10 0x00000004u
        // Subsystem Vendor 0x106B (Apple), Device 0x1686
        Le.put16 cfg 0x2C 0x106B
        Le.put16 cfg 0x2E 0x1686
        // Cap pointer -> 0x48 (PM)
        cfg.[0x34] <- 0x48uy
        // Interrupt pin INTA#
        cfg.[0x3D] <- 0x01uy

        // Cap 0x48: Power Management (next = 0x58)
        cfg.[0x48] <- 0x01uy
        cfg.[0x49] <- 0x58uy
        Le.put16 cfg 0x4A 0x0003 // PME v1.2

        // Cap 0x58: MSI (64-bit, 1 vector, next = 0xCC)
        cfg.[0x58] <- 0x05uy
        cfg.[0x59] <- 0xCCuy
        Le.put16 cfg 0x5A 0x0080 // 64-bit capable

        // Tigon3 PCI config registers
        miscHostCtrl <- 0x5776008Au
        dmaRwCtrl <- 0x76180000u
        pciState <- 0x00000004u
        clockCtrl <- 0u
        regBaseAddr <- 0u
        memWinBaseAddr <- 0u
        Le.put32 cfg 0x68 miscHostCtrl
        Le.put32 cfg 0x6C dmaRwCtrl
        Le.put32 cfg 0x70 pciState
        Le.put32 cfg 0x74 clockCtrl
        Le.put32 cfg 0xBC 0x57766001u // BCM57766 A1 ASIC rev

        // Cap 0xCC: PCIe Endpoint (next = 0x00)
        cfg.[0xCC] <- 0x10uy
        cfg.[0xCD] <- 0x00uy
        Le.put16 cfg 0xCE 0x0002 // PCIe v2 endpoint
        // DevCap (0xD0): FLR capable (bit 28)
        Le.put32 cfg 0xD0 0x10000001u
        // DevCtl (0xD4)
        Le.put16 cfg 0xD4 0x0000
        // LinkCap (0xD8): Gen1 x1
        Le.put32 cfg 0xD8 0x0003C411u
        // LinkSta (0xDE): 2.5GT/s x1
        Le.put16 cfg 0xDE 0x0011

    do initDefaults ()

    member _.VendorId = 0x14E4us
    member _.DeviceId = 0x1686us
    member _.ClassCode = 0x020000u
    member _.Bar0Size = bar0Size
    member _.Bar0Address = bar0Base
    member _.MiscHostCtrl = miscHostCtrl
    member _.IntxDisabled = (Le.u16 cfg 0x04 &&& 0x0400) <> 0
    member _.MsiEnabled = (Le.u16 cfg 0x5A &&& 0x0001) <> 0
    member _.BusMasterEnabled = (Le.u16 cfg 0x04 &&& 0x0004) <> 0
    member _.Reset() =
        let savedBar = bar0Base
        initDefaults ()
        bar0Base <- savedBar
        Le.put32 cfg 0x10 (uint32 (savedBar &&& 0xFFFFFFFFUL) ||| 0x04u)
        Le.put32 cfg 0x14 (uint32 (savedBar >>> 32))

    member _.Read(off: int, len: int) : uint32 =
        if off < 0 || off + len > cfg.Length then 0xFFFFFFFFu
        elif off = 0x10 && len = 4 && bar0Sizing then
            uint32 (~~~(bar0Size - 1UL) &&& 0xFFFFFFFFUL) ||| 0x04u
        elif off = 0x14 && len = 4 && bar0Sizing then
            uint32 (~~~(bar0Size - 1UL) >>> 32)
        elif off = 0x68 && len = 4 then miscHostCtrl
        elif off = 0x6C && len = 4 then dmaRwCtrl
        elif off = 0x70 && len = 4 then pciState
        elif off = 0x74 && len = 4 then clockCtrl
        elif off = 0x78 && len = 4 then regBaseAddr
        elif off = 0x7C && len = 4 then memWinBaseAddr
        elif off = 0x80 && len = 4 then onIndirectRegRd regBaseAddr
        elif off = 0x84 && len = 4 then onMemWinRd memWinBaseAddr
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do
                v <- v ||| (uint32 cfg.[off + i] <<< (i * 8))
            v

    member _.Write(off: int, len: int, value: uint32) =
        if off < 0 || off + len > cfg.Length then ()
        elif off = 0x10 && len = 4 then
            if value = 0xFFFFFFFFu then
                bar0Sizing <- true
            else
                bar0Sizing <- false
                bar0Base <- (bar0Base &&& 0xFFFFFFFF00000000UL) ||| (uint64 (value &&& ~~~0xFFFFu))
                Le.put32 cfg 0x10 ((value &&& ~~~0xFFFFu) ||| 0x04u)
        elif off = 0x14 && len = 4 then
            if value = 0xFFFFFFFFu then
                bar0Sizing <- true
            else
                bar0Sizing <- false
                bar0Base <- (bar0Base &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
                Le.put32 cfg 0x14 value
        elif off = 0x68 && len = 4 then
            // Preserve upper 16-bit ASIC chiprev ID
            miscHostCtrl <- (miscHostCtrl &&& 0xFFFF0000u) ||| (value &&& 0x0000FFFFu)
            Le.put32 cfg 0x68 miscHostCtrl
        elif off = 0x6C && len = 4 then
            dmaRwCtrl <- value
            Le.put32 cfg 0x6C value
        elif off = 0x70 && len = 4 then
            pciState <- value
            Le.put32 cfg 0x70 value
        elif off = 0x74 && len = 4 then
            clockCtrl <- value
            Le.put32 cfg 0x74 value
        elif off = 0x78 && len = 4 then
            regBaseAddr <- value
            Le.put32 cfg 0x78 value
        elif off = 0x7C && len = 4 then
            memWinBaseAddr <- value
            Le.put32 cfg 0x7C value
        elif off = 0x80 && len = 4 then
            onIndirectRegWr regBaseAddr value
        elif off = 0x84 && len = 4 then
            onMemWinWr memWinBaseAddr value
        elif off = 0xD4 && (len = 2 || len = 4) && (value &&& 0x8000u) <> 0u then
            // PCIe Function Level Reset (FLR)
            Le.put16 cfg 0xD4 (int (value &&& 0x7FFFu))
            onFlr ()
        else
            for i in 0 .. len - 1 do
                cfg.[off + i] <- byte ((value >>> (i * 8)) &&& 0xFFu)

/// Emulated Broadcom BCM57766 (14e4:1686) Gigabit Ethernet controller.
type Tg3Device(dma: ITg3Dma) =
    let regs = Array.zeroCreate<uint32> (0x8000 / 4)
    let sram = Array.zeroCreate<uint32> (0x8000 / 4)
    let nvm = Array.zeroCreate<uint32> (0x1000 / 4)
    let phyRegs = Array.zeroCreate<uint16> 32
    let mac = [| 0x02uy; 0x14uy; 0xE4uy; 0x57uy; 0x76uy; 0x66uy |]
    let statusBuf = Array.zeroCreate<byte> 64
    let txDescBuf = Array.zeroCreate<byte> 16
    let rxDescBuf = Array.zeroCreate<byte> 32
    let txFrameScratch = Array.zeroCreate<byte> 2048
    let rxQueue = Queue<byte[]>()

    let mutable linkUp = true
    let mutable linkSpeed = 1000
    let mutable linkFullDuplex = true
    let mutable loopbackEnabled = false
    let mutable dmaFaultEnabled = false
    let mutable txFrameHook : (byte[] -> unit) option = None

    // Hardware ring indices & coalescing state
    let mutable txProd = 0
    let mutable txCons = 0
    let mutable rxStdProd = 0
    let mutable rxStdCons = 0
    let mutable rxRetProd = 0
    let mutable rxRetCons = 0

    let mutable statusTag = 0u
    let mutable lastAckTag = 0u
    let mutable irqMasked = true
    let mutable irqPending = false
    let mutable irqLineAsserted = false
    let mutable pendingTxCoal = 0u
    let mutable pendingRxCoal = 0u
    let mutable statusDirty = false
    let mutable linkChangePending = false

    // Telemetry
    let mutable resetCount = 0
    let mutable flrCount = 0
    let mutable txFramesCount = 0UL
    let mutable rxFramesCount = 0UL
    let mutable statusWritesCount = 0UL
    let mutable irqRaisesCount = 0UL
    let mutable irqAcksCount = 0UL
    let mutable dmaErrorCount = 0

    let readPhys (addr: uint64) (dst: byte[]) (off: int) (len: int) =
        if dmaFaultEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            false
        else
            let ok = dma.ReadPhys(addr, dst, off, len)
            if not ok then dmaErrorCount <- dmaErrorCount + 1
            ok

    let writePhys (addr: uint64) (src: byte[]) (off: int) (len: int) =
        if dmaFaultEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            false
        else
            let ok = dma.WritePhys(addr, src, off, len)
            if not ok then dmaErrorCount <- dmaErrorCount + 1
            ok

    let syncMacToRegsAndNvm () =
        let hi = (uint32 mac.[0] <<< 8) ||| uint32 mac.[1]
        let lo = (uint32 mac.[2] <<< 24) ||| (uint32 mac.[3] <<< 16) ||| (uint32 mac.[4] <<< 8) ||| uint32 mac.[5]
        regs.[0x0410 / 4] <- hi
        regs.[0x0414 / 4] <- lo
        nvm.[0x7C / 4] <- hi
        nvm.[0x80 / 4] <- lo

    let syncPhyLinkRegs () =
        // BMSR: 1000/100/10 capable + AN complete + link status
        let mutable bmsr = 0x7949us
        if linkUp then bmsr <- bmsr ||| 0x0024us // ANEGCOMPLETE | LSTATUS
        phyRegs.[0x01] <- bmsr
        // Broadcom BCM57766 GPHY IDs
        phyRegs.[0x02] <- 0x0362us
        phyRegs.[0x03] <- 0x5D60us
        // Link partner abilities
        phyRegs.[0x05] <- if linkUp then 0x45E1us else 0x0000us
        phyRegs.[0x0A] <- if linkUp && linkSpeed = 1000 then (if linkFullDuplex then 0x0800us else 0x0400us) else 0x0000us
        // Broadcom AUX_STAT (0x19)
        let speedCode =
            if not linkUp then 0x0000us
            elif linkSpeed = 1000 then (if linkFullDuplex then 0x0700us else 0x0600us)
            elif linkSpeed = 100 then (if linkFullDuplex then 0x0500us else 0x0300us)
            else (if linkFullDuplex then 0x0200us else 0x0100us)
        phyRegs.[0x19] <- (if linkUp then 0x0004us else 0x0000us) ||| speedCode

    let mutable pciRef : Tg3PciConfig = Unchecked.defaultof<Tg3PciConfig>

    let updateIrqLine () =
        let hostMask = not (obj.ReferenceEquals(pciRef, null)) && (pciRef.MiscHostCtrl &&& 0x00000002u) <> 0u
        let wantAssert = irqPending && not irqMasked && not hostMask
        if wantAssert <> irqLineAsserted then
            irqLineAsserted <- wantAssert
            if wantAssert then irqRaisesCount <- irqRaisesCount + 1UL
            dma.RaiseIrq wantAssert
        elif wantAssert && not (obj.ReferenceEquals(pciRef, null)) && pciRef.MsiEnabled then
            // Edge-triggered MSI pulse on new status write
            irqRaisesCount <- irqRaisesCount + 1UL
            dma.RaiseIrq true

    let writeStatusBlock (forceIrq: bool) =
        let hostccMode = regs.[0x3C00 / 4]
        if (hostccMode &&& 0x02u) = 0u then ()
        else
            let sbHi = regs.[0x3C38 / 4]
            let sbLo = regs.[0x3C3C / 4]
            let sbAddr = (uint64 sbHi <<< 32) ||| uint64 sbLo
            if sbAddr <> 0UL then
                statusTag <- (statusTag + 1u) &&& 0xFFu
                if statusTag = 0u then statusTag <- 1u
                Array.Clear(statusBuf, 0, 64)
                let mutable stWord = 0x00000001u // SD_STATUS_UPDATED
                if linkChangePending then
                    stWord <- stWord ||| 0x00000002u // SD_STATUS_LINK_CHG
                    linkChangePending <- false
                Le.put32 statusBuf 0 stWord
                Le.put32 statusBuf 4 statusTag
                Le.put16 statusBuf 10 rxStdCons
                Le.put16 statusBuf 16 txCons
                Le.put16 statusBuf 18 rxRetProd
                if writePhys sbAddr statusBuf 0 64 then
                    statusWritesCount <- statusWritesCount + 1UL
                    statusDirty <- false
                    pendingTxCoal <- 0u
                    pendingRxCoal <- 0u
                    if forceIrq then
                        irqPending <- true
                        updateIrqLine ()

    let maybeCoalesceFlush () =
        let txMax = max 1u regs.[0x3C14 / 4]
        let rxMax = max 1u regs.[0x3C10 / 4]
        if statusDirty && (pendingTxCoal >= txMax || pendingRxCoal >= rxMax || linkChangePending) then
            writeStatusBlock true

    let deliverOneRxSlice (frame: byte[]) (frameLen: int) : bool =
        let macRxMode = regs.[0x0468 / 4]
        let rcvbdiMode = regs.[0x2C00 / 4]
        if (macRxMode &&& 0x02u) = 0u || (rcvbdiMode &&& 0x02u) = 0u then false
        else
            let stdHi = regs.[0x2450 / 4]
            let stdLo = regs.[0x2454 / 4]
            let stdInfo = regs.[0x2458 / 4]
            let stdRingAddr = (uint64 stdHi <<< 32) ||| uint64 stdLo
            let stdRingLen = int ((stdInfo >>> 16) &&& 0xFFFFu)

            let retHi = sram.[0x0200 / 4]
            let retLo = sram.[0x0204 / 4]
            let retInfo = sram.[0x0208 / 4]
            let retRingAddr = (uint64 retHi <<< 32) ||| uint64 retLo
            let retRingLen = int ((retInfo >>> 16) &&& 0xFFFFu)

            if stdRingAddr = 0UL || stdRingLen = 0 || retRingAddr = 0UL || retRingLen = 0 then false
            elif rxStdCons = rxStdProd then false
            elif ((rxRetProd + 1) % retRingLen) = rxRetCons then false
            else
                // Read Standard RX Producer BD at rxStdCons
                let stdBdAddr = stdRingAddr + uint64 (rxStdCons * 32)
                if not (readPhys stdBdAddr rxDescBuf 0 32) then false
                else
                    let bufAddr = (uint64 (Le.u32 rxDescBuf 0) <<< 32) ||| uint64 (Le.u32 rxDescBuf 4)
                    let idxLen = Le.u32 rxDescBuf 8
                    let bufCap = int (idxLen &&& 0xFFFFu)
                    let opaque = Le.u32 rxDescBuf 28
                    let copyLen = min frameLen bufCap
                    if bufAddr = 0UL || copyLen <= 0 then false
                    elif not (writePhys bufAddr frame 0 copyLen) then false
                    else
                        // Write completed RX Return BD at rxRetProd
                        let retBdAddr = retRingAddr + uint64 (rxRetProd * 32)
                        Array.Clear(rxDescBuf, 0, 32)
                        Le.put32 rxDescBuf 0 (uint32 (bufAddr >>> 32))
                        Le.put32 rxDescBuf 4 (uint32 (bufAddr &&& 0xFFFFFFFFUL))
                        Le.put32 rxDescBuf 8 ((uint32 rxStdCons <<< 16) ||| (uint32 copyLen &&& 0xFFFFu))
                        // RXD_FLAG_END | RXD_FLAG_IP_CSUM | RXD_FLAG_TCPUDP_CSUM
                        Le.put32 rxDescBuf 12 0x00003004u
                        Le.put32 rxDescBuf 16 0xFFFF0000u
                        Le.put32 rxDescBuf 20 0u
                        Le.put32 rxDescBuf 28 opaque
                        if not (writePhys retBdAddr rxDescBuf 0 32) then false
                        else
                            rxStdCons <- (rxStdCons + 1) % stdRingLen
                            rxRetProd <- (rxRetProd + 1) % retRingLen
                            rxFramesCount <- rxFramesCount + 1UL
                            pendingRxCoal <- pendingRxCoal + 1u
                            statusDirty <- true
                            true

    let deliverOneRx (frame: byte[]) : bool = deliverOneRxSlice frame frame.Length

    let drainQueuedRx () =
        let mutable cont = true
        while cont && rxQueue.Count > 0 do
            let pkt = rxQueue.Peek()
            if deliverOneRx pkt then
                rxQueue.Dequeue() |> ignore
            else
                cont <- false
        maybeCoalesceFlush ()

    let processTxRing () =
        let macTxMode = regs.[0x045C / 4]
        let sndMode = regs.[0x1800 / 4]
        if (macTxMode &&& 0x02u) = 0u || (sndMode &&& 0x02u) = 0u then ()
        else
            let txHi = sram.[0x0100 / 4]
            let txLo = sram.[0x0104 / 4]
            let txInfo = sram.[0x0108 / 4]
            let txRingAddr = (uint64 txHi <<< 32) ||| uint64 txLo
            let txRingLen = int ((txInfo >>> 16) &&& 0xFFFFu)
            if txRingAddr = 0UL || txRingLen = 0 then ()
            else
                while txCons <> txProd do
                    let bdAddr = txRingAddr + uint64 (txCons * 16)
                    if not (readPhys bdAddr txDescBuf 0 16) then
                        txCons <- txProd
                    else
                        let bufAddr = (uint64 (Le.u32 txDescBuf 0) <<< 32) ||| uint64 (Le.u32 txDescBuf 4)
                        let lenFlags = Le.u32 txDescBuf 8
                        let frameLen = int ((lenFlags >>> 16) &&& 0xFFFFu)
                        let coalNow = (lenFlags &&& 0x80u) <> 0u
                        txCons <- (txCons + 1) % txRingLen
                        if bufAddr <> 0UL && frameLen > 0 && frameLen <= 2048 then
                            if readPhys bufAddr txFrameScratch 0 frameLen then
                                txFramesCount <- txFramesCount + 1UL
                                pendingTxCoal <- pendingTxCoal + 1u
                                statusDirty <- true
                                match txFrameHook with
                                | Some hook ->
                                    let copy = Array.zeroCreate<byte> frameLen
                                    Array.blit txFrameScratch 0 copy 0 frameLen
                                    hook copy
                                | None -> ()
                                if loopbackEnabled then
                                    if not (deliverOneRxSlice txFrameScratch frameLen) then
                                        let copy = Array.zeroCreate<byte> frameLen
                                        Array.blit txFrameScratch 0 copy 0 frameLen
                                        rxQueue.Enqueue copy
                        if coalNow then
                            writeStatusBlock true
                maybeCoalesceFlush ()

    let handleMiiCommand (v: uint32) =
        let isStart = (v &&& 0x20000000u) <> 0u
        let isRead = (v &&& 0x08000000u) <> 0u
        let isWrite = (v &&& 0x04000000u) <> 0u
        let phyAddr = int ((v >>> 21) &&& 0x1Fu)
        let regAddr = int ((v >>> 16) &&& 0x1Fu)
        if not isStart then
            regs.[0x044C / 4] <- v
        elif phyAddr <> 1 then
            // No PHY at other addresses -> read failed
            regs.[0x044C / 4] <- (v &&& ~~~0x20000000u) ||| 0x10000000u ||| 0xFFFFu
        elif isRead then
            syncPhyLinkRegs ()
            let data = uint32 phyRegs.[regAddr]
            regs.[0x044C / 4] <- (v &&& 0x0FFF0000u) ||| data
            regs.[0x0404 / 4] <- regs.[0x0404 / 4] ||| 0x00400000u // MI_COMPLETION
        elif isWrite then
            let data = uint16 (v &&& 0xFFFFu)
            if regAddr = 0x00 && (data &&& 0x8000us) <> 0us then
                // PHY reset -> clear reset bit, re-enable AN
                phyRegs.[0x00] <- 0x1140us
                syncPhyLinkRegs ()
            elif regAddr = 0x00 && (data &&& 0x0200us) <> 0us then
                // AN restart -> clear restart bit immediately, link stays synced
                phyRegs.[0x00] <- data &&& ~~~0x0200us
                syncPhyLinkRegs ()
            else
                phyRegs.[regAddr] <- data
            regs.[0x044C / 4] <- v &&& ~~~0x20000000u
            regs.[0x0404 / 4] <- regs.[0x0404 / 4] ||| 0x00400000u
        else
            regs.[0x044C / 4] <- v &&& ~~~0x20000000u

    let handleNvmCmd (v: uint32) =
        let isDoit = (v &&& 0x10u) <> 0u
        if isDoit then
            let addr = regs.[0x700C / 4]
            let idx = int (addr >>> 2)
            let data = if idx >= 0 && idx < nvm.Length then nvm.[idx] else 0xFFFFFFFFu
            regs.[0x7010 / 4] <- data
            regs.[0x7000 / 4] <- (v &&& ~~~0x10u) ||| 0x08u // clear DOIT, set DONE
        else
            regs.[0x7000 / 4] <- v

    let resetCore (isFlr: bool) =
        Array.Clear(regs, 0, regs.Length)
        Array.Clear(sram, 0, sram.Length)
        rxQueue.Clear()
        txProd <- 0; txCons <- 0
        rxStdProd <- 0; rxStdCons <- 0
        rxRetProd <- 0; rxRetCons <- 0
        statusTag <- 0u; lastAckTag <- 0u
        irqMasked <- true
        irqPending <- false
        pendingTxCoal <- 0u; pendingRxCoal <- 0u
        statusDirty <- false; linkChangePending <- false
        if irqLineAsserted then
            irqLineAsserted <- false
            dma.RaiseIrq false
        // Default PHY registers
        Array.Clear(phyRegs, 0, phyRegs.Length)
        phyRegs.[0x00] <- 0x1140us // 1000 Full, AN enabled
        phyRegs.[0x04] <- 0x01E1us
        phyRegs.[0x09] <- 0x0300us
        syncPhyLinkRegs ()
        syncMacToRegsAndNvm ()
        regs.[0x0404 / 4] <- if linkUp then 0x00000003u else 0u // PCS_SYNCED | SIGNAL_DET
        regs.[0x6804 / 4] <- 0x04000000u // KEEP_GPHY_POWER, CORECLK_RESET cleared
        regs.[0x7000 / 4] <- 0x00000008u // NVM_CMD_DONE
        if isFlr then
            flrCount <- flrCount + 1
        else
            resetCount <- resetCount + 1

    let regRead (off: uint32) : uint32 =
        if off >= 0x8000u && off < 0x10000u then
            sram.[int ((off - 0x8000u) >>> 2)]
        elif off < 0x8000u then
            regs.[int (off >>> 2)]
        else
            0xFFFFFFFFu

    let regWrite (off: uint32) (v: uint32) =
        if off >= 0x8000u && off < 0x10000u then
            sram.[int ((off - 0x8000u) >>> 2)] <- v
        elif off >= 0x8000u then ()
        else
            match off with
            | 0x0200u | 0x0204u ->
                // MAILBOX_INTERRUPT_0 / LO: bit 0 = mask; upper byte = acked status_tag
                regs.[int (off >>> 2)] <- v
                if (v &&& 0x00000001u) <> 0u then
                    irqMasked <- true
                    if irqLineAsserted then
                        irqLineAsserted <- false
                        dma.RaiseIrq false
                else
                    irqMasked <- false
                    lastAckTag <- (v >>> 24) &&& 0xFFu
                    irqAcksCount <- irqAcksCount + 1UL
                    if lastAckTag = statusTag || statusTag = 0u then
                        irqPending <- false
                        if irqLineAsserted then
                            irqLineAsserted <- false
                            dma.RaiseIrq false
                    else
                        // Status advanced while masked -> re-assert immediately
                        irqPending <- true
                        updateIrqLine ()
            | 0x0268u | 0x026Cu ->
                // MAILBOX_RCV_STD_PROD_IDX / LO
                regs.[int (off >>> 2)] <- v
                let stdInfo = regs.[0x2458 / 4]
                let stdLen = int ((stdInfo >>> 16) &&& 0xFFFFu)
                rxStdProd <- if stdLen > 0 then int v % stdLen else int v
                drainQueuedRx ()
            | 0x0280u | 0x0284u ->
                // MAILBOX_RCVRET_CON_IDX_0 / LO
                regs.[int (off >>> 2)] <- v
                let retInfo = sram.[0x0208 / 4]
                let retLen = int ((retInfo >>> 16) &&& 0xFFFFu)
                rxRetCons <- if retLen > 0 then int v % retLen else int v
                drainQueuedRx ()
            | 0x0300u | 0x0304u ->
                // MAILBOX_SNDHOST_PROD_IDX_0 / LO
                regs.[int (off >>> 2)] <- v
                let txInfo = sram.[0x0108 / 4]
                let txLen = int ((txInfo >>> 16) &&& 0xFFFFu)
                txProd <- if txLen > 0 then int v % txLen else int v
                processTxRing ()
            | 0x0404u ->
                // MAC_STATUS W1C bits
                regs.[0x0404 / 4] <- regs.[0x0404 / 4] &&& ~~~v
            | 0x044Cu ->
                handleMiiCommand v
            | 0x3C00u ->
                // HOSTCC_MODE: bit 3 (HOSTCC_MODE_NOW) forces immediate status block write
                regs.[0x3C00 / 4] <- v &&& ~~~0x08u
                if (v &&& 0x08u) <> 0u then
                    writeStatusBlock true
            | 0x6804u ->
                // GRC_MISC_CFG: CORECLK_RESET (bit 0) triggers full chip reset & self-clears
                if (v &&& 0x01u) <> 0u then
                    resetCore false
                    regs.[0x6804 / 4] <- v &&& ~~~0x01u
                else
                    regs.[0x6804 / 4] <- v
            | 0x7000u ->
                handleNvmCmd v
            | 0x7020u ->
                // NVM_SWARB: REQ_SET1 (bit 1) grants GNT1 (bit 9); REQ_CLR1 (bit 5) clears it
                let mutable cur = regs.[0x7020 / 4]
                if (v &&& 0x02u) <> 0u then cur <- cur ||| 0x0200u
                if (v &&& 0x20u) <> 0u then cur <- cur &&& ~~~0x0200u
                regs.[0x7020 / 4] <- cur
            | _ ->
                regs.[int (off >>> 2)] <- v

    let sramRead (off: uint32) : uint32 =
        let idx = int ((off &&& 0x7FFFu) >>> 2)
        sram.[idx]

    let sramWrite (off: uint32) (v: uint32) =
        let idx = int ((off &&& 0x7FFFu) >>> 2)
        sram.[idx] <- v

    let pci = Tg3PciConfig(
        (fun () ->
            resetCore true
            if not (obj.ReferenceEquals(pciRef, null)) then pciRef.Reset()),
        regRead,
        regWrite,
        sramRead,
        sramWrite)

    do
        pciRef <- pci
        resetCore false

    member _.Pci = pci
    member _.ResetCount = resetCount
    member _.FlrCount = flrCount
    member _.TxFramesCount = txFramesCount
    member _.RxFramesCount = rxFramesCount
    member _.StatusWritesCount = statusWritesCount
    member _.IrqRaisesCount = irqRaisesCount
    member _.IrqAcksCount = irqAcksCount
    member _.DmaErrorCount = dmaErrorCount
    member _.LastStatusTag = statusTag
    member _.IrqLineAsserted = irqLineAsserted

    member _.LoopbackEnabled
        with get () = loopbackEnabled
        and set v = loopbackEnabled <- v

    member _.SetTxFrameHook(hook: byte[] -> unit) = txFrameHook <- Some hook
    member _.InjectDmaFault(enabled: bool) = dmaFaultEnabled <- enabled

    member _.SetMacAddress(m: byte[]) =
        if m.Length = 6 then
            Array.blit m 0 mac 0 6
            syncMacToRegsAndNvm ()

    member _.SetLinkState(up: bool, speedMbps: int, fullDuplex: bool) =
        linkUp <- up
        linkSpeed <- speedMbps
        linkFullDuplex <- fullDuplex
        syncPhyLinkRegs ()
        regs.[0x0404 / 4] <- regs.[0x0404 / 4] ||| 0x00001000u // MAC_STATUS_LNKSTATE_CHANGED
        linkChangePending <- true
        statusDirty <- true
        writeStatusBlock true

    member _.RefreshIrq() = updateIrqLine ()

    member _.CanReceive() : bool =
        let macRxMode = regs.[0x0468 / 4]
        let retInfo = sram.[0x0208 / 4]
        let retLen = int ((retInfo >>> 16) &&& 0xFFFFu)
        (macRxMode &&& 0x02u) <> 0u && rxStdCons <> rxStdProd && retLen > 0 && ((rxRetProd + 1) % retLen) <> rxRetCons

    member _.InjectRxFrame(frame: byte[]) : bool =
        if frame.Length = 0 then false
        elif deliverOneRx frame then
            maybeCoalesceFlush ()
            true
        else false

    member _.ForceStatusFlush() = writeStatusBlock true

    member _.Reset() =
        resetCore false
        pci.Reset()

    member _.MmioRead32(off: uint32) : uint32 = regRead off
    member _.MmioWrite32(off: uint32, v: uint32) = regWrite off v

    member _.BarRead(off: uint64, dst: byte[], len: int) =
        let baseOff = uint32 off
        if len = 4 && (baseOff &&& 3u) = 0u then
            Le.put32 dst 0 (regRead baseOff)
        else
            let aligned = baseOff &&& ~~~3u
            let w = regRead aligned
            let shift = int (baseOff &&& 3u) * 8
            for i in 0 .. len - 1 do
                dst.[i] <- byte ((w >>> (shift + i * 8)) &&& 0xFFu)

    member _.BarWrite(off: uint64, src: byte[], len: int) =
        let baseOff = uint32 off
        if len = 4 && (baseOff &&& 3u) = 0u then
            regWrite baseOff (Le.u32 src 0)
        else
            let aligned = baseOff &&& ~~~3u
            let mutable w = regRead aligned
            let shift = int (baseOff &&& 3u) * 8
            for i in 0 .. len - 1 do
                let mask = ~~~(0xFFu <<< (shift + i * 8))
                w <- (w &&& mask) ||| (uint32 src.[i] <<< (shift + i * 8))
            regWrite aligned w
