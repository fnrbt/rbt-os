namespace FakeBrcmfmac

open System
open System.Collections.Generic
open System.Text

/// Host DMA + IRQ callbacks implemented by NativeAOT C ABI (fsc-pci-model) or unit test harness.
type IBrcmfmacDma =
    abstract ReadPhys: addr: uint64 * dst: byte[] * offset: int * len: int -> bool
    abstract WritePhys: addr: uint64 * src: byte[] * offset: int * len: int -> bool
    abstract RaiseIrq: asserted: bool -> unit

module internal Le =
    let u16 (b: byte[]) (o: int) : uint16 =
        uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)
    let u32 (b: byte[]) (o: int) : uint32 =
        uint32 b.[o]
        ||| (uint32 b.[o + 1] <<< 8)
        ||| (uint32 b.[o + 2] <<< 16)
        ||| (uint32 b.[o + 3] <<< 24)
    let u64 (b: byte[]) (o: int) : uint64 =
        uint64 (u32 b o) ||| (uint64 (u32 b (o + 4)) <<< 32)
    let put16 (b: byte[]) (o: int) (v: uint16) =
        b.[o]     <- byte (v &&& 0xFFus)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFFus)
    let put32 (b: byte[]) (o: int) (v: uint32) =
        b.[o]     <- byte (v &&& 0xFFu)
        b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
        b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
        b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

type VirtualAp = {
    Ssid: string
    Passphrase: string
    Bssid: byte[]
    Channel: byte
    RssiDbm: sbyte
    Wpa2: bool
}

/// Emulated PCIe configuration space for Broadcom BCM43602 (14e4:43ba).
/// BAR0: 64-bit MMIO, 32 KiB (0x8000); BAR2: 64-bit MMIO, 4 MiB (0x400000) TCM RAM.
/// Includes PM (0x48), MSI (0x58), BAR0_WRAPPERBASE (0x70), BAR0_WINDOW (0x80), PCIe cap (0xAC, FLR).
type BrcmfmacPciConfig(onFlr: unit -> unit) =
    let cfg = Array.zeroCreate<byte> 4096
    let mutable bar0Size = 0x8000UL
    let mutable bar2Size = 0x400000UL
    let mutable bar0Base = 0UL
    let mutable bar2Base = 0UL
    let mutable bar0Sizing = false
    let mutable bar2Sizing = false
    let mutable bar0Window = 0x18000000u
    let mutable bar0WrapWindow = 0x18100000u

    let initDefaults () =
        Array.Clear(cfg, 0, cfg.Length)
        Le.put16 cfg 0x00 0x14E4us // Broadcom
        Le.put16 cfg 0x02 0x43BAus // BCM43602
        Le.put16 cfg 0x04 0x0000us
        Le.put16 cfg 0x06 0x0010us // CapList
        Le.put32 cfg 0x08 0x02800001u // Network controller (Wi-Fi), rev 1
        cfg.[0x0E] <- 0x00uy
        Le.put32 cfg 0x10 0x00000004u // BAR0 64-bit
        Le.put32 cfg 0x18 0x00000004u // BAR2 64-bit
        Le.put16 cfg 0x2C 0x106Bus    // Apple
        Le.put16 cfg 0x2E 0x0133us    // iMac17,1 AirPort Extreme
        cfg.[0x34] <- 0x48uy
        cfg.[0x3D] <- 0x01uy // INTA#

        // Cap 0x48: PM (next = 0x58)
        cfg.[0x48] <- 0x01uy
        cfg.[0x49] <- 0x58uy
        Le.put16 cfg 0x4A 0x0003us

        // Cap 0x58: MSI (64-bit, 1 vector, next = 0xAC)
        cfg.[0x58] <- 0x05uy
        cfg.[0x59] <- 0xACuy
        Le.put16 cfg 0x5A 0x0080us

        // Broadcom Axi window config registers
        bar0WrapWindow <- 0x18100000u
        bar0Window <- 0x18000000u
        Le.put32 cfg 0x70 bar0WrapWindow
        Le.put32 cfg 0x80 bar0Window

        // Cap 0xAC: PCIe Endpoint (next = 0x00)
        cfg.[0xAC] <- 0x10uy
        cfg.[0xAD] <- 0x00uy
        Le.put16 cfg 0xAE 0x0002us
        Le.put32 cfg 0xB0 0x10000001u // FLR capable
        Le.put16 cfg 0xB4 0x0000us    // DevCtl
        Le.put32 cfg 0xB8 0x0003C411u // LinkCap
        Le.put16 cfg 0xBE 0x0011us    // LinkSta

    do initDefaults ()

    member _.VendorId = 0x14E4us
    member _.DeviceId = 0x43BAus
    member _.ClassCode = 0x028000u
    member _.Bar0Size = bar0Size
    member _.Bar2Size = bar2Size
    member _.Bar0Address = bar0Base
    member _.Bar2Address = bar2Base
    member _.Bar0Window = bar0Window
    member _.Bar0WrapWindow = bar0WrapWindow
    member _.MsiEnabled = (Le.u16 cfg 0x5A &&& 0x0001us) <> 0us
    member _.IntxDisabled = (Le.u16 cfg 0x04 &&& 0x0400us) <> 0us

    member _.Reset() =
        let s0, s2 = bar0Base, bar2Base
        initDefaults ()
        bar0Base <- s0; bar2Base <- s2
        Le.put32 cfg 0x10 (uint32 (s0 &&& 0xFFFFFFFFUL) ||| 0x04u)
        Le.put32 cfg 0x14 (uint32 (s0 >>> 32))
        Le.put32 cfg 0x18 (uint32 (s2 &&& 0xFFFFFFFFUL) ||| 0x04u)
        Le.put32 cfg 0x1C (uint32 (s2 >>> 32))

    member _.Read(off: int, len: int) : uint32 =
        if off < 0 || off + len > cfg.Length then 0xFFFFFFFFu
        elif off = 0x10 && len = 4 && bar0Sizing then uint32 (~~~(bar0Size - 1UL) &&& 0xFFFFFFFFUL) ||| 0x04u
        elif off = 0x14 && len = 4 && bar0Sizing then uint32 (~~~(bar0Size - 1UL) >>> 32)
        elif off = 0x18 && len = 4 && bar2Sizing then uint32 (~~~(bar2Size - 1UL) &&& 0xFFFFFFFFUL) ||| 0x04u
        elif off = 0x1C && len = 4 && bar2Sizing then uint32 (~~~(bar2Size - 1UL) >>> 32)
        elif off = 0x70 && len = 4 then bar0WrapWindow
        elif off = 0x80 && len = 4 then bar0Window
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do
                v <- v ||| (uint32 cfg.[off + i] <<< (i * 8))
            v

    member _.Write(off: int, len: int, value: uint32) =
        if off < 0 || off + len > cfg.Length then ()
        elif off = 0x10 && len = 4 then
            if value = 0xFFFFFFFFu then bar0Sizing <- true
            else
                bar0Sizing <- false
                bar0Base <- (bar0Base &&& 0xFFFFFFFF00000000UL) ||| uint64 (value &&& ~~~0x7FFFu)
                Le.put32 cfg 0x10 ((value &&& ~~~0x7FFFu) ||| 0x04u)
        elif off = 0x14 && len = 4 then
            if value = 0xFFFFFFFFu then bar0Sizing <- true
            else
                bar0Sizing <- false
                bar0Base <- (bar0Base &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
                Le.put32 cfg 0x14 value
        elif off = 0x18 && len = 4 then
            if value = 0xFFFFFFFFu then bar2Sizing <- true
            else
                bar2Sizing <- false
                bar2Base <- (bar2Base &&& 0xFFFFFFFF00000000UL) ||| uint64 (value &&& ~~~0x3FFFFFu)
                Le.put32 cfg 0x18 ((value &&& ~~~0x3FFFFFu) ||| 0x04u)
        elif off = 0x1C && len = 4 then
            if value = 0xFFFFFFFFu then bar2Sizing <- true
            else
                bar2Sizing <- false
                bar2Base <- (bar2Base &&& 0x00000000FFFFFFFFUL) ||| (uint64 value <<< 32)
                Le.put32 cfg 0x1C value
        elif off = 0x70 && len = 4 then
            bar0WrapWindow <- value &&& 0xFFFFF000u
            Le.put32 cfg 0x70 bar0WrapWindow
        elif off = 0x80 && len = 4 then
            bar0Window <- value &&& 0xFFFFF000u
            Le.put32 cfg 0x80 bar0Window
        elif off = 0xB4 && (len = 2 || len = 4) && (value &&& 0x8000u) <> 0u then
            Le.put16 cfg 0xB4 (uint16 (value &&& 0x7FFFu))
            onFlr ()
        else
            for i in 0 .. len - 1 do
                cfg.[off + i] <- byte ((value >>> (i * 8)) &&& 0xFFu)

[<Struct>]
type private PostedRxBuf = {
    ReqId: uint32
    BusAddr: uint64
    BufLen: int
}

[<Struct>]
type private PostedIoctlResp = {
    ReqId: uint32
    BusAddr: uint64
    BufLen: int
}

type private FlowRingDesc = {
    mutable Active: bool
    mutable FlowId: int
    mutable RingBase: uint64
    mutable MaxItems: int
    mutable ItemLen: int
}

/// Emulated Broadcom BCM43602 (14e4:43ba) Full-MAC PCIe 802.11ac Wi-Fi device.
type BrcmfmacDevice(dma: IBrcmfmacDma) =
    let tcmBase = 0x00180000u
    let tcmSize = 0x000F0000 // 960 KiB
    let tcm = Array.zeroCreate<byte> tcmSize

    // TCM layout for firmware shared_info, ring_info, ringmem, index arrays
    let sharedOff    = 0x0E8000u
    let ringInfoOff  = 0x0E8100u
    let ringMemOff   = 0x0E8200u
    let h2dWIdxOff   = 0x0E8400u
    let h2dRIdxOff   = 0x0E8500u
    let d2hWIdxOff   = 0x0E8600u
    let d2hRIdxOff   = 0x0E8700u

    // Backplane core & wrapper registers
    let mutable cr4Ioctl = 0x21u      // CPUHALT | CLK
    let mutable cr4ResetCtl = 0x01u   // RESET
    let mutable cr4BankIdx = 0u
    let mutable cr4BankPda = 0u
    let mutable pcie2IntStatus = 0u
    let mutable pcie2IntMask = 0u
    let mutable pcie2MailboxInt = 0u
    let mutable pcie2MailboxMask = 0u
    let mutable irqLineAsserted = false

    // Shared-info & firmware state
    let mutable sharedVersion = 6u // supports 5/6/7
    let mutable fwBooted = false
    let mutable hostReady = false
    let mutable ifaceUp = false
    let mutable infraMode = 0u
    let mutable authMode = 0u
    let mutable wsecMode = 0u
    let mutable wpaAuthMode = 0u
    let mutable supWpa = 0u
    let mutable configuredPmk = ""
    let mutable connectedSsid = ""
    let mutable associated = false

    let mac = [| 0x02uy; 0x10uy; 0x6Buy; 0x43uy; 0x60uy; 0x20uy |]
    let virtualAps = List<VirtualAp>()

    // MsgBuf pre-allocated ring buffers & scratch (zero-alloc hot path!)
    let flowRings = Array.init 10 (fun i -> { Active = false; FlowId = i; RingBase = 0UL; MaxItems = 0; ItemLen = 48 })
    let rxPostedRing = Array.zeroCreate<PostedRxBuf> 256
    let mutable rxPostedHead = 0
    let mutable rxPostedTail = 0
    let mutable rxPostedCount = 0
    let ioctlRespQueue = Queue<PostedIoctlResp>()
    let rxPendingQueue = Queue<byte[]>()

    let itemScratch = Array.zeroCreate<byte> 64
    let cmpltScratch = Array.zeroCreate<byte> 64
    let ioctlReqBuf = Array.zeroCreate<byte> 1024
    let ioctlRespBuf = Array.zeroCreate<byte> 1024
    let txFrameScratch = Array.zeroCreate<byte> 2048

    let mutable loopbackEnabled = false
    let mutable dmaFaultEnabled = false
    let mutable txFrameHook : (byte[] -> unit) option = None

    // Telemetry
    let mutable resetCount = 0
    let mutable flrCount = 0
    let mutable fwBootCount = 0
    let mutable ioctlCount = 0UL
    let mutable flowCreateCount = 0
    let mutable flowDeleteCount = 0
    let mutable txFramesCount = 0UL
    let mutable rxFramesCount = 0UL
    let mutable irqRaisesCount = 0UL
    let mutable dmaErrorCount = 0

    let mutable pciRef : BrcmfmacPciConfig = Unchecked.defaultof<BrcmfmacPciConfig>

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

    let tcmRd16 (off: uint32) : uint16 =
        let i = int off
        if i >= 0 && i + 2 <= tcm.Length then Le.u16 tcm i else 0us

    let tcmWr16 (off: uint32) (v: uint16) =
        let i = int off
        if i >= 0 && i + 2 <= tcm.Length then Le.put16 tcm i v

    let tcmRd32 (off: uint32) : uint32 =
        let i = int off
        if i >= 0 && i + 4 <= tcm.Length then Le.u32 tcm i else 0u

    let tcmWr32 (off: uint32) (v: uint32) =
        let i = int off
        if i >= 0 && i + 4 <= tcm.Length then Le.put32 tcm i v

    let updateIrqLine () =
        let pending = (pcie2MailboxInt &&& pcie2MailboxMask) <> 0u
        let masked = not (obj.ReferenceEquals(pciRef, null)) && pciRef.IntxDisabled && not pciRef.MsiEnabled
        let want = pending && not masked
        if want <> irqLineAsserted then
            irqLineAsserted <- want
            if want then irqRaisesCount <- irqRaisesCount + 1UL
            dma.RaiseIrq want
        elif want && not (obj.ReferenceEquals(pciRef, null)) && pciRef.MsiEnabled then
            irqRaisesCount <- irqRaisesCount + 1UL
            dma.RaiseIrq true

    let raiseD2hDoorbell () =
        pcie2MailboxInt <- pcie2MailboxInt ||| 0x00010000u // D2H0_DB0
        updateIrqLine ()

    let readRingMem (ringId: int) : struct (uint64 * int * int) =
        let e = ringMemOff + uint32 ringId * 16u
        let sz = tcmRd32 e
        let maxItems = int (sz &&& 0xFFFFu)
        let itemLen = int ((sz >>> 16) &&& 0xFFFFu)
        let baseLo = tcmRd32 (e + 8u)
        let baseHi = tcmRd32 (e + 12u)
        struct (((uint64 baseHi <<< 32) ||| uint64 baseLo), maxItems, itemLen)

    let pushD2hItem (ringId: int) (d2hSlot: int) (item: byte[]) (itemLen: int) : bool =
        let struct (ringBase, maxItems, cfgLen) = readRingMem ringId
        if ringBase = 0UL || maxItems = 0 || cfgLen < itemLen then false
        else
            let wPtr = int (tcmRd16 (d2hWIdxOff + uint32 (d2hSlot * 2)))
            let rPtr = int (tcmRd16 (d2hRIdxOff + uint32 (d2hSlot * 2)))
            let nextW = (wPtr + 1) % maxItems
            if nextW = rPtr then false
            else
                let dstAddr = ringBase + uint64 (wPtr * cfgLen)
                if not (writePhys dstAddr item 0 itemLen) then false
                else
                    tcmWr16 (d2hWIdxOff + uint32 (d2hSlot * 2)) (uint16 nextW)
                    raiseD2hDoorbell ()
                    true

    let deliverRxSlice (frame: byte[]) (frameLen: int) : bool =
        if rxPostedCount = 0 then false
        else
            let slot = rxPostedRing.[rxPostedHead]
            let copyLen = min frameLen slot.BufLen
            if not (writePhys slot.BusAddr frame 0 copyLen) then false
            else
                Array.Clear(cmpltScratch, 0, 32)
                cmpltScratch.[0] <- 0x12uy // MSGBUF_TYPE_RX_CMPLT
                cmpltScratch.[1] <- 0uy
                Le.put32 cmpltScratch 4 slot.ReqId
                Le.put16 cmpltScratch 8 (uint16 copyLen)
                Le.put16 cmpltScratch 10 0us // data_offset
                Le.put16 cmpltScratch 12 0us // flags
                if not (pushD2hItem 4 2 cmpltScratch 32) then false
                else
                    rxPostedHead <- (rxPostedHead + 1) &&& 255
                    rxPostedCount <- rxPostedCount - 1
                    rxFramesCount <- rxFramesCount + 1UL
                    true

    let drainRxPending () =
        let mutable ok = true
        while ok && rxPendingQueue.Count > 0 do
            let pkt = rxPendingQueue.Peek()
            if deliverRxSlice pkt pkt.Length then
                rxPendingQueue.Dequeue() |> ignore
            else
                ok <- false

    let readAsciiZ (buf: byte[]) (maxLen: int) : string * int =
        let mutable n = 0
        while n < maxLen && buf.[n] <> 0uy do n <- n + 1
        let s = Encoding.ASCII.GetString(buf, 0, n)
        s, (if n < maxLen then n + 1 else n)

    let handleIoctl (cmd: uint32) (isSet: bool) (transId: uint16) (inLen: int) (outMax: int) (reqAddr: uint64) =
        ioctlCount <- ioctlCount + 1UL
        let mutable status = 0s
        let mutable respLen = 0
        if inLen > 0 && inLen <= ioctlReqBuf.Length then
            readPhys reqAddr ioctlReqBuf 0 inLen |> ignore
        match cmd with
        | 2u -> // WLC_UP
            ifaceUp <- true
        | 3u -> // WLC_DOWN
            ifaceUp <- false
            associated <- false
        | 20u -> // WLC_SET_INFRA
            if inLen >= 4 then infraMode <- Le.u32 ioctlReqBuf 0
        | 22u -> // WLC_SET_AUTH
            if inLen >= 4 then authMode <- Le.u32 ioctlReqBuf 0
        | 134u -> // WLC_SET_WSEC
            if inLen >= 4 then wsecMode <- Le.u32 ioctlReqBuf 0
        | 165u -> // WLC_SET_WPA_AUTH
            if inLen >= 4 then wpaAuthMode <- Le.u32 ioctlReqBuf 0
        | 268u -> // WLC_SET_WSEC_PMK
            if inLen >= 4 then
                let klen = int (Le.u16 ioctlReqBuf 0)
                if klen <= 64 && 4 + klen <= inLen then
                    configuredPmk <- Encoding.ASCII.GetString(ioctlReqBuf, 4, klen)
                else status <- -22s
        | 26u -> // WLC_SET_SSID
            if inLen >= 4 then
                let slen = int (Le.u32 ioctlReqBuf 0)
                if slen > 0 && slen <= 32 && 4 + slen <= inLen then
                    let ssid = Encoding.ASCII.GetString(ioctlReqBuf, 4, slen)
                    let foundAp = virtualAps |> Seq.tryFind (fun ap -> ap.Ssid = ssid)
                    match foundAp with
                    | Some ap ->
                        if ap.Wpa2 && (wsecMode <> 4u || wpaAuthMode <> 0x80u || configuredPmk <> ap.Passphrase) then
                            status <- -13s // EACCES / bad WPA2 PSK
                            associated <- false
                        else
                            connectedSsid <- ssid
                            associated <- true
                    | None ->
                        // Allow connecting to any SSID if no virtual AP filter matches
                        connectedSsid <- ssid
                        associated <- true
                else status <- -22s
        | 262u -> // WLC_GET_VAR
            let varName, _ = readAsciiZ ioctlReqBuf inLen
            match varName with
            | "cur_etheraddr" ->
                Array.blit mac 0 ioctlRespBuf 0 6
                respLen <- 6
            | "ver" ->
                let verBytes = Encoding.ASCII.GetBytes("wl0: Broadcom BCM43602 7.35.177.61\000")
                Array.blit verBytes 0 ioctlRespBuf 0 verBytes.Length
                respLen <- verBytes.Length
            | _ ->
                status <- -23s // BCME_UNSUPPORTED
        | 263u -> // WLC_SET_VAR
            let varName, valOff = readAsciiZ ioctlReqBuf inLen
            match varName with
            | "sup_wpa" ->
                if valOff + 4 <= inLen then supWpa <- Le.u32 ioctlReqBuf valOff
            | "mpc" | "roam_off" -> ()
            | "escan" ->
                // Populate BSS scan results (48 bytes per AP)
                let mutable off = 0
                for ap in virtualAps do
                    if off + 48 <= ioctlRespBuf.Length && off + 48 <= outMax then
                        Array.Clear(ioctlRespBuf, off, 48)
                        Array.blit ap.Bssid 0 ioctlRespBuf off 6
                        ioctlRespBuf.[off + 6] <- ap.Channel
                        ioctlRespBuf.[off + 7] <- byte ap.RssiDbm
                        ioctlRespBuf.[off + 8] <- if ap.Wpa2 then 1uy else 0uy
                        let sb = Encoding.ASCII.GetBytes(ap.Ssid)
                        let sl = min 32 sb.Length
                        ioctlRespBuf.[off + 9] <- byte sl
                        Array.blit sb 0 ioctlRespBuf (off + 10) sl
                        off <- off + 48
                respLen <- off
            | _ -> ()
        | _ ->
            if isSet then () else status <- -23s

        // Write response into posted IOCTL response DMA buffer
        if ioctlRespQueue.Count > 0 then
            let posted = ioctlRespQueue.Dequeue()
            let actualLen = min respLen (min posted.BufLen outMax)
            if actualLen > 0 then
                writePhys posted.BusAddr ioctlRespBuf 0 actualLen |> ignore
            Array.Clear(cmpltScratch, 0, 24)
            cmpltScratch.[0] <- 0x0Cuy // MSGBUF_TYPE_IOCTL_CMPLT
            cmpltScratch.[1] <- 0uy
            Le.put32 cmpltScratch 4 posted.ReqId
            Le.put16 cmpltScratch 8 transId
            Le.put16 cmpltScratch 10 (uint16 actualLen)
            Le.put16 cmpltScratch 12 (uint16 status)
            pushD2hItem 2 0 cmpltScratch 24 |> ignore

    let processCtrlSubmitRing () =
        let struct (ringBase, maxItems, itemLen) = readRingMem 0
        if ringBase = 0UL || maxItems = 0 then ()
        else
            let wPtr = int (tcmRd16 (h2dWIdxOff + 0u))
            let mutable rPtr = int (tcmRd16 (h2dRIdxOff + 0u))
            while rPtr <> wPtr do
                let itemAddr = ringBase + uint64 (rPtr * itemLen)
                rPtr <- (rPtr + 1) % maxItems
                tcmWr16 (h2dRIdxOff + 0u) (uint16 rPtr)
                if readPhys itemAddr itemScratch 0 (min itemLen itemScratch.Length) then
                    let mtype = itemScratch.[0]
                    match mtype with
                    | 0x0Buy -> // MSGBUF_TYPE_IOCTLRESP_BUF_POST
                        let reqId = Le.u32 itemScratch 4
                        let bufLen = int (Le.u16 itemScratch 12)
                        let busAddr = Le.u64 itemScratch 16
                        ioctlRespQueue.Enqueue { ReqId = reqId; BusAddr = busAddr; BufLen = bufLen }
                    | 0x09uy -> // MSGBUF_TYPE_IOCTLPTR_REQ
                        let cmd = Le.u32 itemScratch 8
                        let transId = Le.u16 itemScratch 12
                        let inLen = int (Le.u16 itemScratch 14)
                        let outLen = int (Le.u16 itemScratch 16)
                        let flags = Le.u16 itemScratch 18
                        let reqAddr = Le.u64 itemScratch 24
                        handleIoctl cmd ((flags &&& 2us) <> 0us) transId inLen outLen reqAddr
                    | 0x03uy -> // MSGBUF_TYPE_FLOW_RING_CREATE
                        let fid = int (Le.u16 itemScratch 20)
                        let fMax = int (Le.u16 itemScratch 22)
                        let fLen = int (Le.u16 itemScratch 24)
                        let fBase = Le.u64 itemScratch 28
                        let status =
                            if fid >= 2 && fid < flowRings.Length && fBase <> 0UL && fMax > 0 then
                                let fr = flowRings.[fid]
                                fr.Active <- true
                                fr.FlowId <- fid
                                fr.RingBase <- fBase
                                fr.MaxItems <- fMax
                                fr.ItemLen <- if fLen > 0 then fLen else 48
                                flowCreateCount <- flowCreateCount + 1
                                0us
                            else 0xFFFFus
                        Array.Clear(cmpltScratch, 0, 24)
                        cmpltScratch.[0] <- 0x04uy // MSGBUF_TYPE_FLOW_RING_CREATE_CMPLT
                        Le.put32 cmpltScratch 4 (uint32 fid)
                        Le.put16 cmpltScratch 8 (uint16 fid)
                        Le.put16 cmpltScratch 10 status
                        pushD2hItem 2 0 cmpltScratch 24 |> ignore
                    | 0x05uy -> // MSGBUF_TYPE_FLOW_RING_DELETE
                        let fid = int (Le.u16 itemScratch 8)
                        let status =
                            if fid >= 2 && fid < flowRings.Length && flowRings.[fid].Active then
                                flowRings.[fid].Active <- false
                                flowDeleteCount <- flowDeleteCount + 1
                                0us
                            else 0xFFFFus
                        Array.Clear(cmpltScratch, 0, 24)
                        cmpltScratch.[0] <- 0x06uy // MSGBUF_TYPE_FLOW_RING_DELETE_CMPLT
                        Le.put32 cmpltScratch 4 (uint32 fid)
                        Le.put16 cmpltScratch 8 (uint16 fid)
                        Le.put16 cmpltScratch 10 status
                        pushD2hItem 2 0 cmpltScratch 24 |> ignore
                    | _ -> ()

    let processRxPostRing () =
        let struct (ringBase, maxItems, itemLen) = readRingMem 1
        if ringBase = 0UL || maxItems = 0 then ()
        else
            let wPtr = int (tcmRd16 (h2dWIdxOff + 2u))
            let mutable rPtr = int (tcmRd16 (h2dRIdxOff + 2u))
            while rPtr <> wPtr do
                let itemAddr = ringBase + uint64 (rPtr * itemLen)
                rPtr <- (rPtr + 1) % maxItems
                tcmWr16 (h2dRIdxOff + 2u) (uint16 rPtr)
                if readPhys itemAddr itemScratch 0 (min itemLen itemScratch.Length) then
                    if itemScratch.[0] = 0x11uy && rxPostedCount < 255 then // MSGBUF_TYPE_RXBUF_POST
                        let reqId = Le.u32 itemScratch 4
                        let bufLen = int (Le.u16 itemScratch 8)
                        let busAddr = Le.u64 itemScratch 16
                        rxPostedRing.[rxPostedTail] <- { ReqId = reqId; BusAddr = busAddr; BufLen = bufLen }
                        rxPostedTail <- (rxPostedTail + 1) &&& 255
                        rxPostedCount <- rxPostedCount + 1
            drainRxPending ()

    let processFlowRings () =
        for fid in 2 .. flowRings.Length - 1 do
            let fr = flowRings.[fid]
            if fr.Active && fr.RingBase <> 0UL && fr.MaxItems > 0 then
                let idxOff = uint32 (fid * 2)
                let wPtr = int (tcmRd16 (h2dWIdxOff + idxOff))
                let mutable rPtr = int (tcmRd16 (h2dRIdxOff + idxOff))
                while rPtr <> wPtr do
                    let itemAddr = fr.RingBase + uint64 (rPtr * fr.ItemLen)
                    rPtr <- (rPtr + 1) % fr.MaxItems
                    tcmWr16 (h2dRIdxOff + idxOff) (uint16 rPtr)
                    if readPhys itemAddr itemScratch 0 (min fr.ItemLen itemScratch.Length) then
                        if itemScratch.[0] = 0x0Fuy then // MSGBUF_TYPE_TX_POST
                            let pktId = Le.u32 itemScratch 4
                            let dataLen = int (Le.u16 itemScratch 10)
                            let dataAddr = Le.u64 itemScratch 16
                            if dataAddr <> 0UL && dataLen > 0 && dataLen <= txFrameScratch.Length then
                                if readPhys dataAddr txFrameScratch 0 dataLen then
                                    txFramesCount <- txFramesCount + 1UL
                                    match txFrameHook with
                                    | Some hook ->
                                        let copy = Array.zeroCreate<byte> dataLen
                                        Array.blit txFrameScratch 0 copy 0 dataLen
                                        hook copy
                                    | None -> ()
                                    if loopbackEnabled then
                                        if not (deliverRxSlice txFrameScratch dataLen) then
                                            let copy = Array.zeroCreate<byte> dataLen
                                            Array.blit txFrameScratch 0 copy 0 dataLen
                                            rxPendingQueue.Enqueue copy
                            // Post MSGBUF_TYPE_TX_STATUS to D2H_TX_COMPLETE (ring 3, d2h slot 1)
                            Array.Clear(cmpltScratch, 0, 16)
                            cmpltScratch.[0] <- 0x10uy
                            Le.put32 cmpltScratch 4 pktId
                            Le.put16 cmpltScratch 8 (uint16 fid)
                            Le.put16 cmpltScratch 10 0us // status OK
                            pushD2hItem 3 1 cmpltScratch 16 |> ignore

    let bootFirmwareInTcm () =
        let resetVec = tcmRd32 0u
        if resetVec <> 0u then
            // Populate brcmf_pcie_shared_info & brcmf_pcie_ring_info in TCM RAM
            let flags = sharedVersion ||| 0x10030000u // HOSTRDY_DB1 | DMA_2B_INDEX | DMA_INDEX
            tcmWr32 (sharedOff + 0x00u) flags
            tcmWr32 (sharedOff + 0x04u) 0u
            tcmWr32 (sharedOff + 0x1Cu) 0xEA662A8Cu // real BCM43602 FWID
            tcmWr32 (sharedOff + 0x20u) (256u ||| (256u <<< 16))
            tcmWr32 (sharedOff + 0x24u) (tcmBase + ringInfoOff)
            tcmWr32 (sharedOff + 0x28u) (tcmBase + sharedOff + 0x80u)
            tcmWr32 (sharedOff + 0x2Cu) (tcmBase + sharedOff + 0x84u)

            tcmWr32 (ringInfoOff + 0x00u) (tcmBase + ringMemOff)
            tcmWr32 (ringInfoOff + 0x04u) (tcmBase + h2dWIdxOff)
            tcmWr32 (ringInfoOff + 0x08u) (tcmBase + h2dRIdxOff)
            tcmWr32 (ringInfoOff + 0x0Cu) (tcmBase + d2hWIdxOff)
            tcmWr32 (ringInfoOff + 0x10u) (tcmBase + d2hRIdxOff)
            tcmWr16 (ringInfoOff + 0x34u) 8us  // max_flowrings
            tcmWr16 (ringInfoOff + 0x36u) 10us // max_submissionrings
            tcmWr16 (ringInfoOff + 0x38u) 3us  // max_completionrings

            // Publish shared_info pointer in last 4 bytes of TCM RAM!
            tcmWr32 (uint32 tcmSize - 4u) (tcmBase + sharedOff)
            fwBooted <- true
            fwBootCount <- fwBootCount + 1

    let resetCore (isFlr: bool) =
        Array.Clear(tcm, 0, tcm.Length)
        cr4Ioctl <- 0x21u
        cr4ResetCtl <- 0x01u
        cr4BankIdx <- 0u
        cr4BankPda <- 0u
        pcie2IntStatus <- 0u
        pcie2IntMask <- 0u
        pcie2MailboxInt <- 0u
        pcie2MailboxMask <- 0u
        fwBooted <- false
        hostReady <- false
        ifaceUp <- false
        associated <- false
        connectedSsid <- ""
        configuredPmk <- ""
        rxPostedHead <- 0; rxPostedTail <- 0; rxPostedCount <- 0
        ioctlRespQueue.Clear()
        rxPendingQueue.Clear()
        for fr in flowRings do fr.Active <- false
        if irqLineAsserted then
            irqLineAsserted <- false
            dma.RaiseIrq false
        if isFlr then flrCount <- flrCount + 1 else resetCount <- resetCount + 1

    let bar0Read32 (off: uint32) : uint32 =
        if off < 0x1000u then
            // BAR0_WINDOW target
            let bp = if obj.ReferenceEquals(pciRef, null) then 0x18000000u else pciRef.Bar0Window
            match bp, off with
            | 0x18000000u, 0x0000u -> (1u <<< 16) ||| 43602u // ChipCommon ID: BCM43602 rev 1 (0x0001AA52)
            | 0x18000000u, 0x0004u -> 0x00000001u            // CC_CAPABILITIES
            | 0x18000000u, 0x00FCu -> 0x1810F000u            // EROM ptr
            | 0x18002000u, 0x0004u -> 0x0000000Au            // ARMCR4_CAP: 10 RAM banks
            | 0x18002000u, 0x0040u -> cr4BankIdx
            | 0x18002000u, 0x0044u -> 0x0000000Fu            // ARMCR4_BANKINFO: 128 KiB bank
            | 0x18002000u, 0x004Cu -> cr4BankPda
            | _ -> 0u
        elif off < 0x2000u then
            // BAR0_WRAPPERBASE target
            let wrap = if obj.ReferenceEquals(pciRef, null) then 0x18100000u else pciRef.Bar0WrapWindow
            let wOff = off - 0x1000u
            match wrap, wOff with
            | 0x18102000u, 0x0408u -> cr4Ioctl
            | 0x18102000u, 0x0800u -> cr4ResetCtl
            | _ -> 0u
        elif off < 0x3000u then
            // PCIe2 core registers directly
            let pOff = off - 0x2000u
            match pOff with
            | 0x0020u -> pcie2IntStatus
            | 0x0024u -> pcie2IntMask
            | 0x0048u -> pcie2MailboxInt
            | 0x004Cu -> pcie2MailboxMask
            | _ -> 0u
        else 0xFFFFFFFFu

    let bar0Write32 (off: uint32) (v: uint32) =
        if off < 0x1000u then
            let bp = if obj.ReferenceEquals(pciRef, null) then 0x18000000u else pciRef.Bar0Window
            match bp, off with
            | 0x18002000u, 0x0040u -> cr4BankIdx <- v
            | 0x18002000u, 0x004Cu -> cr4BankPda <- v
            | _ -> ()
        elif off < 0x2000u then
            let wrap = if obj.ReferenceEquals(pciRef, null) then 0x18100000u else pciRef.Bar0WrapWindow
            let wOff = off - 0x1000u
            match wrap, wOff with
            | 0x18102000u, 0x0408u ->
                cr4Ioctl <- v
                if cr4ResetCtl = 0u && (cr4Ioctl &&& 0x20u) = 0u && not fwBooted then
                    bootFirmwareInTcm ()
            | 0x18102000u, 0x0800u ->
                cr4ResetCtl <- v
                if (v &&& 0x01u) <> 0u then
                    fwBooted <- false
                elif (cr4Ioctl &&& 0x20u) = 0u && not fwBooted then
                    bootFirmwareInTcm ()
            | _ -> ()
        elif off < 0x3000u then
            let pOff = off - 0x2000u
            match pOff with
            | 0x0020u -> pcie2IntStatus <- pcie2IntStatus &&& ~~~v
            | 0x0024u -> pcie2IntMask <- v
            | 0x0048u ->
                // W1C mailbox interrupt status
                pcie2MailboxInt <- pcie2MailboxInt &&& ~~~v
                updateIrqLine ()
            | 0x004Cu ->
                pcie2MailboxMask <- v
                updateIrqLine ()
            | 0x0140u -> // H2D_MAILBOX_0 doorbell
                if fwBooted then
                    processCtrlSubmitRing ()
                    processRxPostRing ()
                    processFlowRings ()
            | 0x0144u -> // H2D_MAILBOX_1 host-ready doorbell
                if fwBooted then
                    hostReady <- true
            | _ -> ()

    let pci = BrcmfmacPciConfig(fun () ->
        resetCore true
        if not (obj.ReferenceEquals(pciRef, null)) then pciRef.Reset())

    do
        pciRef <- pci
        // Add default Apple iMac17,1 test virtual APs
        virtualAps.Add {
            Ssid = "RBT-AirPort-5G"
            Passphrase = "rbt-imac-wpa2-password"
            Bssid = [| 0x02uy; 0x10uy; 0x6Buy; 0xAAuy; 0xBBuy; 0x01uy |]
            Channel = 36uy
            RssiDbm = -42y
            Wpa2 = true
        }
        virtualAps.Add {
            Ssid = "RBT-Lab-Open"
            Passphrase = ""
            Bssid = [| 0x02uy; 0x10uy; 0x6Buy; 0xAAuy; 0xBBuy; 0x02uy |]
            Channel = 6uy
            RssiDbm = -55y
            Wpa2 = false
        }
        resetCore false

    member _.Pci = pci
    member _.FwBooted = fwBooted
    member _.HostReady = hostReady
    member _.IfaceUp = ifaceUp
    member _.Associated = associated
    member _.ConnectedSsid = connectedSsid
    member _.ResetCount = resetCount
    member _.FlrCount = flrCount
    member _.FwBootCount = fwBootCount
    member _.IoctlCount = ioctlCount
    member _.FlowCreateCount = flowCreateCount
    member _.FlowDeleteCount = flowDeleteCount
    member _.TxFramesCount = txFramesCount
    member _.RxFramesCount = rxFramesCount
    member _.IrqRaisesCount = irqRaisesCount
    member _.DmaErrorCount = dmaErrorCount
    member _.IrqLineAsserted = irqLineAsserted

    member _.SharedVersion
        with get () = sharedVersion
        and set v = sharedVersion <- v

    member _.LoopbackEnabled
        with get () = loopbackEnabled
        and set v = loopbackEnabled <- v

    member _.SetTxFrameHook(hook: byte[] -> unit) = txFrameHook <- Some hook
    member _.InjectDmaFault(enabled: bool) = dmaFaultEnabled <- enabled
    member _.AddVirtualAp(ap: VirtualAp) = virtualAps.Add ap

    member _.SetMacAddress(m: byte[]) =
        if m.Length = 6 then Array.blit m 0 mac 0 6

    member _.RefreshIrq() = updateIrqLine ()
    member _.CanReceive() = fwBooted && hostReady && rxPostedCount > 0

    member _.InjectRxFrame(frame: byte[]) : bool =
        if frame.Length = 0 then false
        else deliverRxSlice frame frame.Length

    member _.Reset() =
        resetCore false
        pci.Reset()

    // Direct typed BAR0/BAR2 accessors for pure-F# tests
    member _.Bar0Read32(off: uint32) = bar0Read32 off
    member _.Bar0Write32(off: uint32, v: uint32) = bar0Write32 off v
    member _.Bar2Read32(off: uint32) = tcmRd32 off
    member _.Bar2Write32(off: uint32, v: uint32) = tcmWr32 off v
    member _.Bar2Read16(off: uint32) = tcmRd16 off
    member _.Bar2Write16(off: uint32, v: uint16) = tcmWr16 off v
    member _.Bar2WriteBytes(off: uint32, src: byte[], srcOff: int, len: int) =
        let i = int off
        if i >= 0 && i + len <= tcm.Length && srcOff >= 0 && srcOff + len <= src.Length then
            Array.blit src srcOff tcm i len

    // Generic byte-level BAR read/write for fsc-pci-model C ABI
    member _.BarRead(bar: int, off: uint64, dst: byte[], len: int) =
        if bar = 0 then
            let baseOff = uint32 off
            if len = 4 && (baseOff &&& 3u) = 0u then
                Le.put32 dst 0 (bar0Read32 baseOff)
            else
                let aligned = baseOff &&& ~~~3u
                let w = bar0Read32 aligned
                let shift = int (baseOff &&& 3u) * 8
                for i in 0 .. len - 1 do
                    dst.[i] <- byte ((w >>> (shift + i * 8)) &&& 0xFFu)
        elif bar = 2 then
            let baseOff = int off
            for i in 0 .. len - 1 do
                dst.[i] <- if baseOff + i >= 0 && baseOff + i < tcm.Length then tcm.[baseOff + i] else 0xFFuy

    member _.BarWrite(bar: int, off: uint64, src: byte[], len: int) =
        if bar = 0 then
            let baseOff = uint32 off
            if len = 4 && (baseOff &&& 3u) = 0u then
                bar0Write32 baseOff (Le.u32 src 0)
            else
                let aligned = baseOff &&& ~~~3u
                let mutable w = bar0Read32 aligned
                let shift = int (baseOff &&& 3u) * 8
                for i in 0 .. len - 1 do
                    let mask = ~~~(0xFFu <<< (shift + i * 8))
                    w <- (w &&& mask) ||| (uint32 src.[i] <<< (shift + i * 8))
                bar0Write32 aligned w
        elif bar = 2 then
            let baseOff = int off
            for i in 0 .. len - 1 do
                if baseOff + i >= 0 && baseOff + i < tcm.Length then
                    tcm.[baseOff + i] <- src.[i]
