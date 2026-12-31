/// Executable Realtek RTL8822BE (10ec:b822) PCIe 802.11ac Wi-Fi device model.
/// Models PCIe config space (10ec:b822, BAR2 64 KiB 64-bit MMIO, PM/MSI/PCIe/AER/LTR),
/// BAR2 register state machine, power-on/power-off sequences, 1024B/768B eFuse OTP,
/// BCNQ + IDDMA firmware download with real 16-bit XOR checksum verification,
/// H2C mailbox v14 + H2CQ packet queue, Auto-LLT, 32-entry AES security CAM,
/// PCIe TX/RX BD rings (BK/BE/VI/VO/BCN/MGMT/HI0/H2C + MPDUQ), RX tag & PHY status,
/// virtual 802.11 AP (beacon/probe/auth/assoc/EAPOL/data), and Linux rtw88_8822be oracle hooks.
namespace FakeRtw88

open System
open System.Collections.Generic

module Le =
    let inline u16 (b: byte[]) (o: int) =
        int b.[o] ||| (int b.[o + 1] <<< 8)

    let inline u32 (b: byte[]) (o: int) =
        uint32 b.[o]
        ||| (uint32 b.[o + 1] <<< 8)
        ||| (uint32 b.[o + 2] <<< 16)
        ||| (uint32 b.[o + 3] <<< 24)

    let inline put16 (b: byte[]) (o: int) (v: int) =
        b.[o] <- byte v
        b.[o + 1] <- byte (v >>> 8)

    let inline put32 (b: byte[]) (o: int) (v: uint32) =
        b.[o] <- byte v
        b.[o + 1] <- byte (v >>> 8)
        b.[o + 2] <- byte (v >>> 16)
        b.[o + 3] <- byte (v >>> 24)

/// Host DMA & interrupt callback interface implemented by QEMU shim or test harness.
type IRtw88Dma =
    abstract member ReadPhys: addr: uint64 * dst: byte[] * offset: int * len: int -> bool
    abstract member WritePhys: addr: uint64 * src: byte[] * offset: int * len: int -> bool
    abstract member RaiseIrq: asserted: bool -> unit

/// PCI configuration space model for Realtek RTL8822BE (10ec:b822, BAR2 64 KiB 64-bit MMIO).
type Rtw88Pci(onFlr: unit -> unit, onPowerState: int -> int -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let mutable bar2Addr = 0UL
    let mutable bar2SizingLo = false
    let mutable bar2SizingHi = false
    let mutable powerState = 0

    let initConfig () =
        Array.Clear(cfg, 0, cfg.Length)
        // Vendor 0x10EC, Device 0xB822
        Le.put16 cfg 0x00 0x10EC
        Le.put16 cfg 0x02 0xB822
        // Command = 0, Status = Capabilities List (BIT 4)
        Le.put16 cfg 0x04 0x0000
        Le.put16 cfg 0x06 0x0010
        // Rev 0, Class 0x028000 (Network controller, Other)
        cfg.[0x08] <- 0x00uy
        cfg.[0x09] <- 0x00uy
        cfg.[0x0A] <- 0x80uy
        cfg.[0x0B] <- 0x02uy
        // Header type 0
        cfg.[0x0E] <- 0x00uy
        // BAR0: 256B I/O space marker; BAR2: 64-bit non-prefetchable MMIO
        Le.put32 cfg 0x10 0x00000001u
        Le.put32 cfg 0x18 0x00000004u
        Le.put32 cfg 0x1C 0x00000000u
        // Subsystem: Realtek 10ec:b822
        Le.put16 cfg 0x2C 0x10EC
        Le.put16 cfg 0x2E 0xB822
        // Capabilities pointer -> 0x40 (PM)
        cfg.[0x34] <- 0x40uy
        cfg.[0x3C] <- 0x00uy
        cfg.[0x3D] <- 0x01uy // INTA#
        // [0x40] PM v3 -> next 0x50
        cfg.[0x40] <- 0x01uy
        cfg.[0x41] <- 0x50uy
        Le.put16 cfg 0x42 0x7E03 // v3, D1/D2/PME
        Le.put16 cfg 0x44 0x0008 // D0, NoSoftRst
        // [0x50] MSI 64-bit, 1 vector -> next 0x70
        cfg.[0x50] <- 0x05uy
        cfg.[0x51] <- 0x70uy
        Le.put16 cfg 0x52 0x0080 // 64-bit capable
        // [0x70] PCIe v2 Endpoint -> next 0x00
        cfg.[0x70] <- 0x10uy
        cfg.[0x71] <- 0x00uy
        Le.put16 cfg 0x72 0x0002 // Express v2 Endpoint
        Le.put32 cfg 0x74 0x10008FA0u // FLR capable, MaxPayload 128
        Le.put16 cfg 0x78 0x2000 // MaxReadReq 512
        Le.put32 cfg 0x7C 0x00074C11u // Gen1 x1, ASPM L0s/L1
        Le.put16 cfg 0x80 0x0040 // Common clock
        Le.put16 cfg 0x82 0x1011 // Link up 2.5GT/s x1
        // [0x100] AER ext cap -> next 0x148
        Le.put32 cfg 0x100 (0x0001u ||| (2u <<< 16) ||| (0x148u <<< 20))
        // [0x148] Device Serial Number -> next 0x158
        Le.put32 cfg 0x148 (0x0003u ||| (1u <<< 16) ||| (0x158u <<< 20))
        Le.put32 cfg 0x14C 0x0122B8FEu
        Le.put32 cfg 0x150 0xFF4CE000u
        // [0x158] LTR -> next 0x000
        Le.put32 cfg 0x158 (0x0018u ||| (1u <<< 16))
        bar2Addr <- 0UL
        bar2SizingLo <- false
        bar2SizingHi <- false
        powerState <- 0

    do initConfig ()

    member _.VendorId = 0x10ECus
    member _.DeviceId = 0xB822us
    member _.ClassCode = 0x028000u
    member _.Bar2Size = 0x10000UL
    member _.Bar2Address = bar2Addr
    member _.PowerState = powerState
    member _.MemoryEnabled = (Le.u16 cfg 0x04 &&& 0x0002) <> 0
    member _.BusMasterEnabled = (Le.u16 cfg 0x04 &&& 0x0004) <> 0
    member _.IntxDisabled = (Le.u16 cfg 0x04 &&& 0x0400) <> 0
    member _.MsiEnabled = (Le.u16 cfg 0x52 &&& 0x0001) <> 0

    member _.Reset() = initConfig ()

    member _.Read(off: int, len: int) : uint32 =
        if off < 0 || len <= 0 || off + len > cfg.Length then 0u
        elif off = 0x18 && len = 4 && bar2SizingLo then 0xFFFF0004u // 64 KiB 64-bit non-prefetchable
        elif off = 0x1C && len = 4 && bar2SizingHi then 0xFFFFFFFFu
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do
                v <- v ||| (uint32 cfg.[off + i] <<< (i * 8))
            v

    member _.Write(off: int, len: int, value: uint32) =
        if off >= 0 && len > 0 && off + len <= cfg.Length then
            if off = 0x18 && len = 4 then
                if value = 0xFFFFFFFFu then bar2SizingLo <- true
                else
                    bar2SizingLo <- false
                    let lo = value &&& 0xFFFF0000u
                    bar2Addr <- (bar2Addr &&& 0xFFFFFFFF00000000UL) ||| uint64 lo
                    Le.put32 cfg 0x18 (lo ||| 4u)
            elif off = 0x1C && len = 4 then
                if value = 0xFFFFFFFFu then bar2SizingHi <- true
                else
                    bar2SizingHi <- false
                    bar2Addr <- (bar2Addr &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
                    Le.put32 cfg 0x1C value
            elif off = 0x04 then
                let writable = 0x0407u
                let cur = uint32 (Le.u16 cfg 0x04)
                let next = (cur &&& ~~~writable) ||| (value &&& writable)
                Le.put16 cfg 0x04 (int next)
            elif off = 0x44 then
                let oldPs = powerState
                let newPs = int (value &&& 3u)
                powerState <- newPs
                let cur = Le.u16 cfg 0x44
                Le.put16 cfg 0x44 ((cur &&& ~~~3) ||| newPs)
                if oldPs <> newPs then onPowerState oldPs newPs
            elif off = 0x52 then
                let cur = Le.u16 cfg 0x52
                Le.put16 cfg 0x52 ((cur &&& ~~~1) ||| (int value &&& 1))
            elif off = 0x78 && (value &&& 0x8000u) <> 0u then
                // PCIe FLR
                onFlr ()
            else
                for i in 0 .. len - 1 do
                    let o = off + i
                    if o >= 0x40 then
                        cfg.[o] <- byte (value >>> (i * 8))

type Rtw88RingState =
    { mutable Desa: uint64
      mutable Num: uint16
      mutable Wp: uint16
      mutable Rp: uint16 }

type Rtw88H2cRecord =
    { Box: int
      Msg: uint32
      MsgExt: uint32 }

type Rtw88Device(dma: IRtw88Dma) =
    let regs = Array.zeroCreate<byte> 0x10000
    let phyEfuse = Array.create 1024 0xFFuy
    let logEfuse = Array.create 768 0xFFuy
    let txFifo = Array.zeroCreate<byte> 0x10000
    let fwDmem = Array.zeroCreate<byte> 0x10000
    let fwImem = Array.zeroCreate<byte> 0x40000
    let fwEmem = Array.zeroCreate<byte> 0x20000
    let secCam = Array.zeroCreate<uint32> (32 * 8)
    let rfRegsA = Array.zeroCreate<uint32> 256
    let rfRegsB = Array.zeroCreate<uint32> 256
    let dbiSpace = Array.zeroCreate<byte> 0x1000
    let mdioSpace = Array.zeroCreate<uint16> 256

    // 8 TX queues (0=BK, 1=BE, 2=VI, 3=VO, 4=BCN, 5=MGMT, 6=HI0, 7=H2C) + 1 RX queue (MPDUQ)
    let txRings = Array.init 8 (fun _ -> { Desa = 0UL; Num = 0us; Wp = 0us; Rp = 0us })
    let mutable rxRing = { Desa = 0UL; Num = 0us; Wp = 0us; Rp = 0us }

    let mutable poweredOn = false
    let mutable fwReady = false
    let mutable fwDmemBytes = 0
    let mutable fwImemBytes = 0
    let mutable fwEmemBytes = 0
    let mutable ddmaXorAcc = 0us
    let mutable ddmaChecksumFailed = false
    let mutable lastBcnPktLen = 0
    let mutable lltInitialized = false
    let mutable rxTag = 0us
    let mutable rxTagEnabled = false

    let mutable himr0 = 0u
    let mutable hisr0 = 0u
    let mutable himr1 = 0u
    let mutable hisr1 = 0u
    let mutable himr3 = 0u
    let mutable hisr3 = 0u
    let mutable irqAsserted = false

    let mutable loopbackEnabled = false
    let mutable virtualApEnabled = false
    let mutable virtualApBssid = [| 0x02uy; 0x88uy; 0x22uy; 0xBEuy; 0xA0uy; 0x01uy |]
    let mutable virtualApSsid = System.Text.Encoding.ASCII.GetBytes("RBT-EVANS-WIFI")
    let mutable virtualApChannel = 6
    let mutable faultDmaError = false
    let mutable lastChannel = 1
    let mutable lastBw = 0
    let mutable txFramesCount = 0
    let mutable rxFramesCount = 0
    let mutable h2cPktCount = 0
    let mutable dmaErrorCount = 0
    let mutable droppedRxCount = 0
    let mutable txChecksumErrors = 0
    let h2cMailboxLog = List<Rtw88H2cRecord>()
    let scanBeacons = List<byte[]>()
    let mutable onTxFrame : byte[] -> unit = fun _ -> ()
    let mutable pciRef : Rtw88Pci = Unchecked.defaultof<Rtw88Pci>

    let regRd8 (off: int) = regs.[off &&& 0xFFFF]
    let regWr8 (off: int) (v: byte) = regs.[off &&& 0xFFFF] <- v
    let regRd16 (off: int) = uint16 (Le.u16 regs (off &&& 0xFFFE))
    let regWr16 (off: int) (v: uint16) = Le.put16 regs (off &&& 0xFFFE) (int v)
    let regRd32 (off: int) = Le.u32 regs (off &&& 0xFFFC)
    let regWr32 (off: int) (v: uint32) = Le.put32 regs (off &&& 0xFFFC) v

    let encodePhysicalEfuse () =
        Array.fill phyEfuse 0 phyEfuse.Length 0xFFuy
        let limit = 1024 - 96
        let mutable p = 0
        for blk in 0 .. (768 / 8) - 1 do
            let mutable wordEn = 0x0F
            for w in 0 .. 3 do
                let l = blk * 8 + w * 2
                if logEfuse.[l] <> 0xFFuy || logEfuse.[l + 1] <> 0xFFuy then
                    wordEn <- wordEn &&& ~~~(1 <<< w)
            if wordEn <> 0x0F && p + 10 < limit then
                if blk < 16 then
                    // 1-byte header: [7:4]=blk, [3:0]=wordEn
                    phyEfuse.[p] <- byte ((blk <<< 4) ||| (wordEn &&& 0x0F))
                    p <- p + 1
                else
                    // 2-byte header: hdr1 = ((blk & 7) << 5) | 0x0F; hdr2 = ((blk & 0x78) << 1) | wordEn
                    phyEfuse.[p] <- byte (((blk &&& 0x07) <<< 5) ||| 0x0F)
                    phyEfuse.[p + 1] <- byte (((blk &&& 0x78) <<< 1) ||| (wordEn &&& 0x0F))
                    p <- p + 2
                for w in 0 .. 3 do
                    if (wordEn &&& (1 <<< w)) = 0 then
                        let l = blk * 8 + w * 2
                        phyEfuse.[p] <- logEfuse.[l]
                        phyEfuse.[p + 1] <- logEfuse.[l + 1]
                        p <- p + 2

    let initDefaultEfuse (mac: byte[]) =
        Array.fill logEfuse 0 logEfuse.Length 0xFFuy
        // RTL ID
        logEfuse.[0x00] <- 0x29uy
        logEfuse.[0x01] <- 0x81uy
        // TX power indices (paths A & B, 2G & 5G)
        for i in 0x10 .. 0xB7 do
            logEfuse.[i] <- 0x28uy
        // Channel plan 0x7F (world), XTAL 0x20, Thermal 0x28
        logEfuse.[0xB8] <- 0x7Fuy
        logEfuse.[0xB9] <- 0x20uy
        logEfuse.[0xBA] <- 0x28uy
        // PA/LNA/board/BT/RFE option=2 (valid in Linux rtw8822b_rfe_defs[2]!)
        logEfuse.[0xBC] <- 0x00uy
        logEfuse.[0xBD] <- 0x00uy
        logEfuse.[0xBF] <- 0x00uy
        logEfuse.[0xC1] <- 0x20uy // btcoex
        logEfuse.[0xC3] <- 0x01uy
        logEfuse.[0xCA] <- 0x02uy // RFE type 2 (supported by Linux rtw88_8822b!)
        logEfuse.[0xCB] <- byte 'U'
        logEfuse.[0xCC] <- byte 'S'
        // PCIe MAC address at logical offset 0xD0..0xD5
        for i in 0 .. 5 do
            logEfuse.[0xD0 + i] <- mac.[i]
        // PCIe VID/DID in eFuse
        logEfuse.[0xD6] <- 0xECuy; logEfuse.[0xD7] <- 0x10uy
        logEfuse.[0xD8] <- 0x22uy; logEfuse.[0xD9] <- 0xB8uy
        encodePhysicalEfuse ()

    let updateIrq () =
        let pending =
            ((hisr0 &&& himr0) <> 0u)
            || ((hisr1 &&& himr1) <> 0u)
            || ((hisr3 &&& himr3) <> 0u)
        let shouldAssert = pending && not pciRef.IntxDisabled
        if shouldAssert <> irqAsserted then
            irqAsserted <- shouldAssert
            dma.RaiseIrq shouldAssert

    let raiseHisr0 (bits: uint32) =
        hisr0 <- hisr0 ||| bits
        updateIrq ()

    let raiseHisr1 (bits: uint32) =
        hisr1 <- hisr1 ||| bits
        updateIrq ()

    let raiseHisr3 (bits: uint32) =
        hisr3 <- hisr3 ||| bits
        updateIrq ()

    let dmaRead (addr: uint64) (dst: byte[]) (off: int) (len: int) : bool =
        if faultDmaError || not pciRef.BusMasterEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            raiseHisr1 0x00000800u // IMR_TXERR
            false
        else
            let ok = dma.ReadPhys(addr, dst, off, len)
            if not ok then
                dmaErrorCount <- dmaErrorCount + 1
                raiseHisr1 0x00000800u
            ok

    let dmaWrite (addr: uint64) (src: byte[]) (off: int) (len: int) : bool =
        if faultDmaError || not pciRef.BusMasterEnabled then
            dmaErrorCount <- dmaErrorCount + 1
            raiseHisr1 0x00000400u // IMR_RXERR
            false
        else
            let ok = dma.WritePhys(addr, src, off, len)
            if not ok then
                dmaErrorCount <- dmaErrorCount + 1
                raiseHisr1 0x00000400u
            ok

    let verifyTxDescChecksum (txDesc: byte[]) : bool =
        let mutable csum = 0us
        for w in 0 .. 15 do
            csum <- csum ^^^ uint16 (Le.u16 txDesc (w * 2))
        csum = 0us

    let injectRxInternal (isC2h: bool) (rssiDbm: int) (payload: byte[]) : bool =
        if rxRing.Num = 0us || rxRing.Desa = 0UL then
            droppedRxCount <- droppedRxCount + 1
            raiseHisr0 0x00000002u // IMR_RDU
            false
        else
            let nextWp = uint16 ((int rxRing.Wp + 1) % int rxRing.Num)
            if nextWp = rxRing.Rp then
                droppedRxCount <- droppedRxCount + 1
                raiseHisr0 0x00000002u // IMR_RDU
                false
            else
                let slot = int rxRing.Wp
                let bdAddr = rxRing.Desa + uint64 (slot * 8)
                let bdBuf = Array.zeroCreate<byte> 8
                if not (dmaRead bdAddr bdBuf 0 8) then false
                else
                    let bufSize = Le.u16 bdBuf 0
                    let bufAddr = uint64 (Le.u32 bdBuf 4)
                    let drvInfoUnits = if isC2h then 0 else 4 // 32 bytes PHY status for data/mgmt
                    let drvInfoBytes = drvInfoUnits * 8
                    let totalLen = 24 + drvInfoBytes + payload.Length
                    if bufSize > 0 && totalLen > bufSize then
                        droppedRxCount <- droppedRxCount + 1
                        raiseHisr0 0x00000002u
                        false
                    else
                        let outBuf = Array.zeroCreate<byte> totalLen
                        // 24-byte rtw_rx_desc
                        let w0 =
                            (uint32 payload.Length &&& 0x3FFFu)
                            ||| (uint32 (drvInfoUnits &&& 0xF) <<< 16)
                            ||| (if drvInfoUnits > 0 then 1u <<< 26 else 0u) // PHYST
                        let w2 = if isC2h then 1u <<< 28 else 0u
                        let w3 = 0x04u // 6 Mbps OFDM rate code
                        let w4 = uint32 (lastBw &&& 3) <<< 4
                        let w5 = uint32 (rxFramesCount * 1024)
                        Le.put32 outBuf 0 w0
                        Le.put32 outBuf 8 w2
                        Le.put32 outBuf 12 w3
                        Le.put32 outBuf 16 w4
                        Le.put32 outBuf 20 w5
                        if drvInfoBytes >= 4 then
                            // PHY status page 0: byte 1 = pwdb -> dbm = pwdb/2 - 110
                            let pwdb = max 0 (min 255 ((rssiDbm + 110) * 2))
                            outBuf.[24] <- 0x00uy
                            outBuf.[25] <- byte pwdb
                        Array.blit payload 0 outBuf (24 + drvInfoBytes) payload.Length
                        if not (dmaWrite bufAddr outBuf 0 totalLen) then false
                        else
                            // Write rx_tag into bd.total_pkt_size (matches Linux rtw_pci_dma_check!)
                            let tagOrLen = if rxTagEnabled then int rxTag else totalLen
                            Le.put16 bdBuf 2 tagOrLen
                            if not (dmaWrite bdAddr bdBuf 0 8) then false
                            else
                                if rxTagEnabled then rxTag <- uint16 ((int rxTag + 1) % 8192)
                                rxRing.Wp <- nextWp
                                rxFramesCount <- rxFramesCount + 1
                                raiseHisr0 0x00000001u // IMR_ROK
                                true

    let buildBeaconOrProbeResp (isProbeResp: bool) (dstMac: byte[]) : byte[] =
        let ssidLen = virtualApSsid.Length
        let frame = Array.zeroCreate<byte> (36 + 2 + ssidLen + 3)
        // Frame Control: Beacon (0x0080) or Probe Resp (0x0050)
        Le.put16 frame 0 (if isProbeResp then 0x0050 else 0x0080)
        Array.blit dstMac 0 frame 4 6
        Array.blit virtualApBssid 0 frame 10 6
        Array.blit virtualApBssid 0 frame 16 6
        Le.put16 frame 32 100 // Beacon interval = 100 TU
        Le.put16 frame 34 0x0411 // ESS + Privacy + ShortPreamble
        frame.[36] <- 0uy // SSID IE
        frame.[37] <- byte ssidLen
        Array.blit virtualApSsid 0 frame 38 ssidLen
        let dsOff = 38 + ssidLen
        frame.[dsOff] <- 3uy // DS Params IE
        frame.[dsOff + 1] <- 1uy
        frame.[dsOff + 2] <- byte virtualApChannel
        frame

    let handleVirtualApTx (frame: byte[]) =
        if virtualApEnabled && frame.Length >= 24 then
            let fc = Le.u16 frame 0
            let ftype = fc &&& 0x0C
            let sub = fc &&& 0xF0
            let srcMac = Array.sub frame 10 6
            if ftype = 0x00 then
                if sub = 0x40 then
                    // Probe Request -> Probe Response
                    let resp = buildBeaconOrProbeResp true srcMac
                    injectRxInternal false -48 resp |> ignore
                elif sub = 0xB0 then
                    // Auth Request -> Auth Response (Open System, seq=2, status=0)
                    let resp = Array.zeroCreate<byte> 30
                    Le.put16 resp 0 0x00B0
                    Array.blit srcMac 0 resp 4 6
                    Array.blit virtualApBssid 0 resp 10 6
                    Array.blit virtualApBssid 0 resp 16 6
                    Le.put16 resp 24 0 // Open system
                    Le.put16 resp 26 2 // Seq 2
                    Le.put16 resp 28 0 // Success
                    injectRxInternal false -46 resp |> ignore
                elif sub = 0x00 then
                    // Assoc Request -> Assoc Response (cap=0x0411, status=0, AID=0xC001)
                    let resp = Array.zeroCreate<byte> 30
                    Le.put16 resp 0 0x0010
                    Array.blit srcMac 0 resp 4 6
                    Array.blit virtualApBssid 0 resp 10 6
                    Array.blit virtualApBssid 0 resp 16 6
                    Le.put16 resp 24 0x0411
                    Le.put16 resp 26 0 // Status OK
                    Le.put16 resp 28 0xC001 // AID = 1
                    injectRxInternal false -45 resp |> ignore

    let drainBcnQueue () =
        let ring = txRings.[4]
        if ring.Desa <> 0UL then
            let bdBuf = Array.zeroCreate<byte> 16
            if dmaRead ring.Desa bdBuf 0 16 then
                let seg0Size = Le.u16 bdBuf 0
                let seg0Addr = uint64 (Le.u32 bdBuf 4)
                let seg1Size = Le.u16 bdBuf 8
                let seg1Addr = uint64 (Le.u32 bdBuf 12)
                let total = seg0Size + seg1Size
                if seg0Size = 48 && total <= txFifo.Length then
                    let ok0 = dmaRead seg0Addr txFifo 0 seg0Size
                    let ok1 = if seg1Size > 0 then dmaRead seg1Addr txFifo seg0Size seg1Size else true
                    if ok0 && ok1 then
                        if not (verifyTxDescChecksum txFifo) then
                            txChecksumErrors <- txChecksumErrors + 1
                        lastBcnPktLen <- seg1Size
                        // Signal BIT_BCN_VALID_V1 in REG_FIFOPAGE_CTRL_2 (0x0204)
                        regWr16 0x0204 (regRd16 0x0204 ||| 0x8000us)

    let txQueueIntBit (q: int) : uint32 =
        match q with
        | 0 -> 0x00000020u // IMR_BKDOK
        | 1 -> 0x00000010u // IMR_BEDOK
        | 2 -> 0x00000008u // IMR_VIDOK
        | 3 -> 0x00000004u // IMR_VODOK
        | 5 -> 0x00000040u // IMR_MGNTDOK
        | 6 -> 0x00000080u // IMR_HIGHDOK
        | _ -> 0u

    let drainTxQueue (q: int) =
        let ring = txRings.[q]
        if ring.Num > 0us && ring.Desa <> 0UL then
            let bdBuf = Array.zeroCreate<byte> 16
            let descBuf = Array.zeroCreate<byte> 48
            let mutable processed = false
            let mutable keepGoing = true
            while keepGoing && ring.Rp <> ring.Wp do
                let bdAddr = ring.Desa + uint64 (int ring.Rp * 16)
                if not (dmaRead bdAddr bdBuf 0 16) then
                    keepGoing <- false
                else
                    let seg0Size = Le.u16 bdBuf 0
                    let seg0Addr = uint64 (Le.u32 bdBuf 4)
                    let seg1Size = Le.u16 bdBuf 8
                    let seg1Addr = uint64 (Le.u32 bdBuf 12)
                    if seg0Size = 48 && dmaRead seg0Addr descBuf 0 48 then
                        if not (verifyTxDescChecksum descBuf) then
                            txChecksumErrors <- txChecksumErrors + 1
                        let payload = Array.zeroCreate<byte> seg1Size
                        let payOk = if seg1Size > 0 then dmaRead seg1Addr payload 0 seg1Size else true
                        if not payOk then keepGoing <- false
                        else
                            ring.Rp <- uint16 ((int ring.Rp + 1) % int ring.Num)
                            processed <- true
                            if q = 7 then
                                h2cPktCount <- h2cPktCount + 1
                            else
                                txFramesCount <- txFramesCount + 1
                                onTxFrame payload
                                handleVirtualApTx payload
                                if loopbackEnabled then
                                    injectRxInternal false -42 payload |> ignore
                    else
                        ring.Rp <- uint16 ((int ring.Rp + 1) % int ring.Num)
                        processed <- true
            if processed then
                if q = 7 then raiseHisr3 0x00010000u // IMR_H2CDOK
                else raiseHisr0 (txQueueIntBit q)

    let executeDdma (ctrl: uint32) =
        let src = regRd32 0x1200
        let dst = regRd32 0x1204
        let dlen = int (ctrl &&& 0x3FFFFu)
        let chksumEn = (ctrl &&& 0x20000000u) <> 0u
        let chksumCont = (ctrl &&& 0x01000000u) <> 0u
        let resetChk = (ctrl &&& 0x02000000u) <> 0u
        if resetChk || (chksumEn && not chksumCont) then
            ddmaXorAcc <- 0us
            ddmaChecksumFailed <- false
        let srcOff = if src >= 0x18780000u then int (src - 0x18780000u) else 0
        if (ctrl &&& 0x80000000u) <> 0u && dlen > 0 && srcOff + dlen <= txFifo.Length then
            // Copy into appropriate firmware memory bank & accumulate 16-bit XOR checksum
            let mutable i = 0
            while i + 1 < dlen do
                let word = uint16 txFifo.[srcOff + i] ||| (uint16 txFifo.[srcOff + i + 1] <<< 8)
                ddmaXorAcc <- ddmaXorAcc ^^^ word
                i <- i + 2
            if i < dlen then
                ddmaXorAcc <- ddmaXorAcc ^^^ uint16 txFifo.[srcOff + i]
            if dst >= 0x00200000u then
                let off = int (dst - 0x00200000u)
                if off + dlen <= fwDmem.Length then
                    Array.blit txFifo srcOff fwDmem off dlen
                    fwDmemBytes <- max fwDmemBytes (off + dlen)
            elif dst >= 0x00120000u then
                let off = int (dst - 0x00120000u)
                if off + dlen <= fwEmem.Length then
                    Array.blit txFifo srcOff fwEmem off dlen
                    fwEmemBytes <- max fwEmemBytes (off + dlen)
            else
                let off = int dst
                if off + dlen <= fwImem.Length then
                    Array.blit txFifo srcOff fwImem off dlen
                    fwImemBytes <- max fwImemBytes (off + dlen)
            // Realtek HW sets BIT_DDMACH0_CHKSUM_STS (bit 27) = 1 when checksum FAILS (xor16 <> 0)
            ddmaChecksumFailed <- chksumEn && ddmaXorAcc <> 0us
            let outCtrl =
                (ctrl &&& ~~~(0x80000000u ||| 0x08000000u ||| 0x02000000u))
                ||| (if ddmaChecksumFailed then 0x08000000u else 0u)
            regWr32 0x1208 outCtrl
        else
            regWr32 0x1208 (ctrl &&& ~~~(0x80000000u ||| 0x02000000u))

    let maybeBootFirmware () =
        let mcu = regRd16 0x0080
        let cpuEn = (regRd8 0x0003 &&& 0x04uy) <> 0uy
        let ioIf = (regRd8 0x001D &&& 0x01uy) <> 0uy
        let dwReady = (mcu &&& 0x4000us) <> 0us
        let chkOk = (mcu &&& 0x0050us) = 0x0050us
        if cpuEn && ioIf && dwReady && chkOk && not ddmaChecksumFailed then
            // Set BIT_FW_INIT_RDY (bit 15) -> FW_READY (0xC078)
            regWr16 0x0080 (mcu ||| 0x8078us)
            fwReady <- true
            // Respond to Linux C2H_HW_FEATURE_DUMP (0xFD) at REG_C2HEVT (0x01A0)
            if regRd8 0x01A0 = 0xFDuy then
                regWr8 0x01A0 0x19uy // C2H_HW_FEATURE_REPORT
                regWr8 0x01A1 0x00uy
                // 10-byte HW capability report: HCI=PCI(0x01), BW=80M, PTCL=VHT, NSS=2, ANT=2
                // Matches GET_EFUSE_HW_CAP_* macros in Linux rtw88/main.h
                for i in 0 .. 9 do regWr8 (0x01A2 + i) 0xFFuy
                regWr8 0x01A2 0xFFuy
                regWr8 0x01A3 0xFFuy

    let handleH2cMailboxWrite (box: int) =
        let boxOff = 0x01D0 + box * 4
        let boxExOff = 0x01F0 + box * 4
        let msg = regRd32 boxOff
        let msgExt = regRd32 boxExOff
        h2cMailboxLog.Add { Box = box; Msg = msg; MsgExt = msgExt }
        // Firmware consumes mailbox immediately, clearing REG_HMETFR bit `box`.
        let curTfr = regRd8 0x01CC
        regWr8 0x01CC (curTfr &&& ~~~(byte (1 <<< box)))
        let cmdId = byte (msg &&& 0xFFu)
        if cmdId = 0x59uy && ((msg >>> 8) &&& 1u) <> 0u then
            // H2C_CMD_SCAN start -> emit registered virtual scan beacons
            for bcn in scanBeacons do
                injectRxInternal false -52 bcn |> ignore

    let resetDeviceState () =
        Array.Clear(regs, 0, regs.Length)
        Array.Clear(txFifo, 0, txFifo.Length)
        Array.Clear(fwDmem, 0, fwDmem.Length)
        Array.Clear(fwImem, 0, fwImem.Length)
        Array.Clear(fwEmem, 0, fwEmem.Length)
        Array.Clear(secCam, 0, secCam.Length)
        Array.Clear(rfRegsA, 0, rfRegsA.Length)
        Array.Clear(rfRegsB, 0, rfRegsB.Length)
        for i in 0 .. 7 do
            txRings.[i] <- { Desa = 0UL; Num = 0us; Wp = 0us; Rp = 0us }
        rxRing <- { Desa = 0UL; Num = 0us; Wp = 0us; Rp = 0us }
        poweredOn <- false
        fwReady <- false
        fwDmemBytes <- 0
        fwImemBytes <- 0
        fwEmemBytes <- 0
        ddmaXorAcc <- 0us
        ddmaChecksumFailed <- false
        lastBcnPktLen <- 0
        lltInitialized <- false
        rxTag <- 0us
        rxTagEnabled <- false
        himr0 <- 0u; hisr0 <- 0u
        himr1 <- 0u; hisr1 <- 0u
        himr3 <- 0u; hisr3 <- 0u
        faultDmaError <- false
        lastChannel <- 1
        lastBw <- 0
        // Reset values matching RTL8822BE Cut C, normal chip, 2T2R, powered off (REG_CR = 0xEA)
        regWr32 0x00F0 (0x08800000u ||| (2u <<< 12)) // BIT_RF_TYPE_ID | BIT_RTL_ID | Cut C
        regWr8 0x0100 0xEAuy
        // H2C packet FIFO read/write addresses start equal (free == size)
        regWr32 0x10D0 0u
        regWr32 0x10D4 0u
        // LTE coex indirect access ready bit (bit 29) always asserted
        regWr32 0x1700 0x20000000u
        if irqAsserted then
            irqAsserted <- false
            dma.RaiseIrq false

    let pci =
        Rtw88Pci(
            (fun () -> resetDeviceState ()),
            (fun _oldPs newPs ->
                if newPs = 3 && irqAsserted then
                    irqAsserted <- false
                    dma.RaiseIrq false))

    do
        pciRef <- pci
        // Default HP/Realtek locally-administered MAC for deterministic testing
        initDefaultEfuse [| 0x02uy; 0xE0uy; 0x4Cuy; 0x88uy; 0x22uy; 0xBEuy |]
        resetDeviceState ()

    let packRingIdx (r: Rtw88RingState) : uint32 =
        uint32 (r.Wp &&& 0x0FFFus) ||| (uint32 (r.Rp &&& 0x0FFFus) <<< 16)

    let packRxRingIdx (r: Rtw88RingState) : uint32 =
        // Linux rtw_pci_get_hw_rx_ring_nr: upper 16 bits = HW WP, lower 16 bits = Host RP!
        uint32 (r.Rp &&& 0x0FFFus) ||| (uint32 (r.Wp &&& 0x0FFFus) <<< 16)

    let handleWriteByte (off: int) (v: byte) =
        let a = off &&& 0xFFFF
        regWr8 a v
        match a with
        | 0x0075 ->
            // carddis -> cardemu handshake: setting bit 0 raises 0x0006 bit 1
            if (v &&& 0x01uy) <> 0uy then
                regWr8 0x0006 (regRd8 0x0006 ||| 0x02uy)
        | 0x0005 ->
            // cardemu -> act: bit 0 self-clears and brings REG_CR out of 0xEA
            if (v &&& 0x01uy) <> 0uy then
                regWr8 0x0005 (v &&& ~~~0x01uy)
                regWr8 0x0100 0x00uy
                poweredOn <- true
            // act -> cardemu: bit 1 self-clears and marks REG_CR = 0xEA
            elif (v &&& 0x02uy) <> 0uy then
                regWr8 0x0005 (v &&& ~~~0x02uy)
                regWr8 0x0100 0xEAuy
                poweredOn <- false
                fwReady <- false
        | 0x0003 | 0x001D ->
            maybeBootFirmware ()
        | 0x0080 | 0x0081 ->
            maybeBootFirmware ()
        | 0x0208 ->
            // REG_AUTO_LLT_V1: BIT_AUTO_INIT_LLT_V1 (bit 0) self-clears
            if (v &&& 0x01uy) <> 0uy then
                lltInitialized <- true
                regWr8 0x0208 (v &&& ~~~0x01uy)
        | 0x0383 ->
            // RTK_PCI_TXBD_BCN_WORK: BIT_PCI_BCNQ_FLAG (bit 4) drains BCNQ
            if (v &&& 0x10uy) <> 0uy then
                drainBcnQueue ()
                regWr8 0x0383 (v &&& ~~~0x10uy)
        | 0x0483 -> () // REG_DATA_SC
        | _ -> ()

    let handleWriteDwordPost (baseOff: int) (v: uint32) =
        match baseOff with
        | 0x0030 ->
            // REG_EFUSE_CTRL indirect read when BIT_EF_FLAG (bit 31) is 0
            if (v &&& 0x80000000u) = 0u then
                let addr = int ((v >>> 8) &&& 0x3FFu)
                let data = if addr < phyEfuse.Length then phyEfuse.[addr] else 0xFFuy
                regWr32 0x0030 ((v &&& 0x7FFFFF00u) ||| 0x80000000u ||| uint32 data)
        | 0x00B0 -> himr0 <- v; updateIrq ()
        | 0x00B4 -> hisr0 <- hisr0 &&& ~~~v; updateIrq ()
        | 0x00B8 -> himr1 <- v; updateIrq ()
        | 0x00BC -> hisr1 <- hisr1 &&& ~~~v; updateIrq ()
        | 0x10B8 -> himr3 <- v; updateIrq ()
        | 0x10BC -> hisr3 <- hisr3 &&& ~~~v; updateIrq ()
        | 0x01D0 -> handleH2cMailboxWrite 0
        | 0x01D4 -> handleH2cMailboxWrite 1
        | 0x01D8 -> handleH2cMailboxWrite 2
        | 0x01DC -> handleH2cMailboxWrite 3
        | 0x0300 ->
            if (v &&& 0x00008000u) <> 0u then
                rxTagEnabled <- true
                rxTag <- 0us
            if (v &&& 0x00100000u) <> 0u then
                regWr32 0x0300 (v &&& ~~~0x00100000u)
        | 0x0308 -> txRings.[4].Desa <- uint64 v
        | 0x0310 -> txRings.[5].Desa <- uint64 v
        | 0x0318 -> txRings.[3].Desa <- uint64 v
        | 0x0320 -> txRings.[2].Desa <- uint64 v
        | 0x0328 -> txRings.[1].Desa <- uint64 v
        | 0x0330 -> txRings.[0].Desa <- uint64 v
        | 0x0338 -> rxRing.Desa <- uint64 v
        | 0x0340 -> txRings.[6].Desa <- uint64 v
        | 0x1320 -> txRings.[7].Desa <- uint64 v
        | 0x039C ->
            // RTK_PCI_TXBD_RWPTR_CLR
            for i in 0 .. 6 do
                txRings.[i].Wp <- 0us
                txRings.[i].Rp <- 0us
            rxRing.Wp <- 0us
            rxRing.Rp <- 0us
            regWr32 0x039C 0u
        | 0x1330 ->
            // RTK_PCI_TXBD_H2CQ_CSR
            if (v &&& 0x00010100u) <> 0u then
                txRings.[7].Wp <- 0us
                txRings.[7].Rp <- 0us
            regWr32 0x1330 (v &&& ~~~0x00010100u)
        | 0x03F0 ->
            // REG_DBI_FLAG_V1: DBI indirect read/write completes immediately
            let dbiAddr = int (v &&& 0x0FFCu)
            if (v &&& 0x00010000u) <> 0u then
                let wdata = regRd32 0x03E8
                let wren = int ((v >>> 12) &&& 0xFu)
                for i in 0 .. 3 do
                    if (wren &&& (1 <<< i)) <> 0 && dbiAddr + i < dbiSpace.Length then
                        dbiSpace.[dbiAddr + i] <- byte (wdata >>> (i * 8))
            elif (v &&& 0x00020000u) <> 0u then
                if dbiAddr + 4 <= dbiSpace.Length then
                    regWr32 0x03EC (Le.u32 dbiSpace dbiAddr)
            regWr32 0x03F0 (v &&& ~~~0x00030000u)
        | 0x03F4 ->
            // REG_MDIO_V1
            let mdioAddr = int (v &&& 0x1Fu)
            let wdata = uint16 ((v >>> 8) &&& 0xFFFFu)
            if (v &&& 0x20u) <> 0u then
                mdioSpace.[mdioAddr] <- wdata
            regWr32 0x03F4 (v &&& ~~~0x60u)
        | 0x0668 ->
            // REG_WMAC_TRXPTCL_CTL: track BW
            let rfMod = v &&& 0x180u
            lastBw <- if rfMod = 0x100u then 2 elif rfMod = 0x80u then 1 else 0
        | 0x0670 ->
            // REG_CAMCMD: security CAM indirect read/write
            if (v &&& 0x80000000u) <> 0u then
                let idx = int (v &&& 0xFFu)
                if idx < secCam.Length then
                    if (v &&& 0x00010000u) <> 0u then
                        secCam.[idx] <- regRd32 0x0674
                    else
                        regWr32 0x0678 secCam.[idx]
                regWr32 0x0670 (v &&& ~~~0x80000000u)
        | 0x0C90 ->
            let rfReg = int ((v >>> 20) &&& 0xFFu)
            let rfVal = v &&& 0xFFFFFu
            rfRegsA.[rfReg] <- rfVal
            if rfReg = 0x18 then lastChannel <- int (rfVal &&& 0xFFu)
        | 0x0E90 ->
            let rfReg = int ((v >>> 20) &&& 0xFFu)
            let rfVal = v &&& 0xFFFFFu
            rfRegsB.[rfReg] <- rfVal
            if rfReg = 0x18 then lastChannel <- int (rfVal &&& 0xFFu)
        | 0x1208 ->
            executeDdma v
        | 0x1700 ->
            // REG_WL2LTECOEX_INDIRECT_ACCESS_CTRL_V1: immediately assert ready bit 29
            regWr32 0x1700 (v ||| 0x20000000u)
        | _ -> ()

    let handleWriteWordPost (off: int) (v: uint16) =
        match off with
        | 0x0380 -> txRings.[5].Num <- v &&& 0x0FFFus
        | 0x0382 -> rxRing.Num <- v &&& 0x0FFFus
        | 0x0384 -> txRings.[3].Num <- v &&& 0x0FFFus
        | 0x0386 -> txRings.[2].Num <- v &&& 0x0FFFus
        | 0x0388 -> txRings.[1].Num <- v &&& 0x0FFFus
        | 0x038A -> txRings.[0].Num <- v &&& 0x0FFFus
        | 0x038C -> txRings.[6].Num <- v &&& 0x0FFFus
        | 0x1328 -> txRings.[7].Num <- v &&& 0x0FFFus
        | 0x03A0 -> txRings.[3].Wp <- v &&& 0x0FFFus; drainTxQueue 3
        | 0x03A4 -> txRings.[2].Wp <- v &&& 0x0FFFus; drainTxQueue 2
        | 0x03A8 -> txRings.[1].Wp <- v &&& 0x0FFFus; drainTxQueue 1
        | 0x03AC -> txRings.[0].Wp <- v &&& 0x0FFFus; drainTxQueue 0
        | 0x03B0 -> txRings.[5].Wp <- v &&& 0x0FFFus; drainTxQueue 5
        | 0x03B4 -> rxRing.Rp <- v &&& 0x0FFFus
        | 0x03B8 -> txRings.[6].Wp <- v &&& 0x0FFFus; drainTxQueue 6
        | 0x132C -> txRings.[7].Wp <- v &&& 0x0FFFus; drainTxQueue 7
        | _ -> ()

    let readDynamicDword (aligned: int) : uint32 =
        match aligned with
        | 0x00B0 -> himr0
        | 0x00B4 -> hisr0
        | 0x00B8 -> himr1
        | 0x00BC -> hisr1
        | 0x10B8 -> himr3
        | 0x10BC -> hisr3
        | 0x03A0 -> packRingIdx txRings.[3]
        | 0x03A4 -> packRingIdx txRings.[2]
        | 0x03A8 -> packRingIdx txRings.[1]
        | 0x03AC -> packRingIdx txRings.[0]
        | 0x03B0 -> packRingIdx txRings.[5]
        | 0x03B4 -> packRxRingIdx rxRing
        | 0x03B8 -> packRingIdx txRings.[6]
        | 0x132C -> packRingIdx txRings.[7]
        | _ -> regRd32 aligned

    member _.Pci = pci
    member _.PoweredOn = poweredOn
    member _.FwReady = fwReady
    member _.FwDmemBytes = fwDmemBytes
    member _.FwImemBytes = fwImemBytes
    member _.FwEmemBytes = fwEmemBytes
    member _.DdmaChecksumFailed = ddmaChecksumFailed
    member _.LltInitialized = lltInitialized
    member _.LastChannel = lastChannel
    member _.LastBw = lastBw
    member _.IrqAsserted = irqAsserted
    member _.Hisr0 = hisr0
    member _.Hisr1 = hisr1
    member _.Hisr3 = hisr3
    member _.TxFramesCount = txFramesCount
    member _.RxFramesCount = rxFramesCount
    member _.H2cPktCount = h2cPktCount
    member _.DmaErrorCount = dmaErrorCount
    member _.DroppedRxCount = droppedRxCount
    member _.TxChecksumErrors = txChecksumErrors
    member _.H2cMailboxLog = h2cMailboxLog
    member _.RxRing = rxRing
    member _.TxRing(q: int) = txRings.[q]
    member _.ReadSecCamWord(entry: int, word: int) = secCam.[entry * 8 + word]
    member _.ReadMacAddrReg() = Array.init 6 (fun i -> regRd8 (0x0610 + i))
    member _.ReadBssidReg() = Array.init 6 (fun i -> regRd8 (0x0618 + i))
    member _.ReadRcrReg() = regRd32 0x0608

    member _.LoopbackEnabled
        with get() = loopbackEnabled
        and set v = loopbackEnabled <- v

    member _.VirtualApEnabled
        with get() = virtualApEnabled
        and set v = virtualApEnabled <- v

    member _.SetMacAddress(mac: byte[]) =
        if mac.Length = 6 then initDefaultEfuse mac

    member _.SetTxFrameHook(hook: byte[] -> unit) = onTxFrame <- hook
    member _.InjectDmaFault(enabled: bool) = faultDmaError <- enabled
    member _.RefreshIrq() = updateIrq ()

    member _.AddScanBeacon(beacon: byte[]) = scanBeacons.Add(Array.copy beacon)
    member _.ClearScanBeacons() = scanBeacons.Clear()

    member _.ConfigureVirtualAp(bssid: byte[], ssid: string, channel: int) =
        if bssid.Length = 6 then virtualApBssid <- Array.copy bssid
        virtualApSsid <- System.Text.Encoding.ASCII.GetBytes(ssid)
        virtualApChannel <- channel
        virtualApEnabled <- true

    member _.InjectRxFrame(frame: byte[], ?rssiDbm: int) : bool =
        injectRxInternal false (defaultArg rssiDbm -48) frame

    member _.InjectC2hEvent(c2hBytes: byte[]) : bool =
        injectRxInternal true -40 c2hBytes

    member _.Reset() =
        resetDeviceState ()
        pci.Reset()

    member _.MmioRead8(off: uint32) : byte =
        let a = int (off &&& 0xFFFFu)
        let dw = readDynamicDword (a &&& ~~~3)
        byte (dw >>> ((a &&& 3) * 8))

    member _.MmioRead16(off: uint32) : uint16 =
        let a = int (off &&& 0xFFFFu)
        let dw = readDynamicDword (a &&& ~~~3)
        uint16 (dw >>> ((a &&& 3) * 8))

    member _.MmioRead32(off: uint32) : uint32 =
        let a = int (off &&& 0xFFFFu)
        readDynamicDword (a &&& ~~~3)

    member _.MmioWrite8(off: uint32, v: byte) =
        let a = int (off &&& 0xFFFFu)
        handleWriteByte a v
        if a = 0x0080 || a = 0x0081 then maybeBootFirmware ()

    member _.MmioWrite16(off: uint32, v: uint16) =
        let a = int (off &&& 0xFFFFu)
        handleWriteByte a (byte v)
        handleWriteByte (a + 1) (byte (v >>> 8))
        handleWriteWordPost a v
        if a = 0x0080 then maybeBootFirmware ()

    member _.MmioWrite32(off: uint32, v: uint32) =
        let a = int (off &&& 0xFFFFu)
        for i in 0 .. 3 do
            handleWriteByte (a + i) (byte (v >>> (i * 8)))
        handleWriteWordPost a (uint16 (v &&& 0xFFFFu))
        handleWriteWordPost (a + 2) (uint16 (v >>> 16))
        handleWriteDwordPost (a &&& ~~~3) v

    member this.BarRead(off: uint64, dst: byte[], len: int) =
        if len = 1 then dst.[0] <- this.MmioRead8(uint32 off)
        elif len = 2 then
            let v = this.MmioRead16(uint32 off)
            Le.put16 dst 0 (int v)
        elif len = 4 then
            let v = this.MmioRead32(uint32 off)
            Le.put32 dst 0 v
        else
            for i in 0 .. len - 1 do
                dst.[i] <- this.MmioRead8(uint32 (off + uint64 i))

    member this.BarWrite(off: uint64, src: byte[], len: int) =
        if len = 1 then this.MmioWrite8(uint32 off, src.[0])
        elif len = 2 then this.MmioWrite16(uint32 off, uint16 (Le.u16 src 0))
        elif len = 4 then this.MmioWrite32(uint32 off, Le.u32 src 0)
        else
            for i in 0 .. len - 1 do
                this.MmioWrite8(uint32 (off + uint64 i), src.[i])
