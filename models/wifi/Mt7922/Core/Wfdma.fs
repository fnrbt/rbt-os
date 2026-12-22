/// WFDMA0: the host DMA engine of the connac2 PCIe chips.
///
/// TX ring n registers at WFDMA0+0x300+0x10*n, RX ring n at +0x500+0x10*n:
/// {BASE, CNT, CIDX, DIDX}.  Descriptors are 16 bytes {buf0, ctrl, buf1, info}
/// (ctrl: SD_LEN1[13:0] LAST_SEC1[14] SD_LEN0[29:16] LAST_SEC0[30] DMA_DONE[31]).
/// TX: the host advances CIDX; the engine fetches descriptors DIDX..CIDX-1,
/// gathers the segments of each packet up to a LAST_SEC bit, writes DMA_DONE
/// back and advances DIDX, then raises the ring's TX_DONE interrupt.
/// RX: the host fills buffers and advances CIDX; the engine owns descriptors
/// DIDX..CIDX-1, writes a packet into one, sets SD_LEN0|LAST_SEC0|DMA_DONE and
/// advances DIDX, then raises the ring's RX_DONE interrupt.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic

type IDmaPort =
    abstract Read : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract Write : addr: uint64 * buf: byte[] * off: int * len: int -> bool

[<AllowNullLiteral>]
type Ring(isTx: bool, idx: int) =
    member val Base = 0u with get, set
    member val Cnt = 0u with get, set
    member val Cidx = 0u with get, set
    member val Didx = 0u with get, set
    member val Ext = 0u with get, set
    member _.IsTx = isTx
    member _.Index = idx
    member r.Valid = r.Cnt > 0u && r.Cnt <= 4096u && r.Base <> 0u
    /// Descriptors the engine may consume (TX) or fill (RX).
    member r.Pending = if r.Valid then int ((r.Cidx + r.Cnt - r.Didx) % r.Cnt) else 0
    member r.Advance() = r.Didx <- (r.Didx + 1u) % r.Cnt
    override r.ToString() = $"""{(if isTx then "tx" else "rx")}{idx} base={r.Base:x} cnt={r.Cnt} cidx={r.Cidx} didx={r.Didx}"""

type Wfdma(dma: IDmaPort, log: int -> string -> unit, lint: string -> unit) =
    let tx = Array.init Regs.numTxRings (fun i -> Ring(true, i))
    let rx = Array.init Regs.numRxRings (fun i -> Ring(false, i))
    let mutable gloCfg = 0u
    let mutable intSta = 0u
    let mutable intEna = 0u
    let mutable mcuCmdSta = 0u
    let mutable mcuSwIntEna = 0u
    let mutable pcieMacIntEna = 0u
    let mutable lastLevel = false
    let pendingRx = Array.init Regs.numRxRings (fun _ -> Queue<byte[]>())
    let mutable dmaErrors = 0
    let mutable rxDrops = 0
    let mutable rxPackets = 0L
    let mutable txPackets = 0L

    /// Called for each complete TX packet: ring, packet bytes (all segments).
    member val OnTxPacket : int -> byte[] -> unit = (fun _ _ -> ()) with get, set
    /// Called whenever the interrupt line may have changed: level (STA & ENA, gated by PCIe MAC enable).
    member val OnIrq : bool -> unit = (fun _ -> ()) with get, set
    /// Called when RX room appears on a ring (host gave buffers back).
    member val OnRxRoom : int -> unit = (fun _ -> ()) with get, set

    member _.Tx = tx
    member _.Rx = rx
    member _.GloCfg = gloCfg
    member _.TxEnabled = gloCfg &&& Regs.gloTxDmaEn <> 0u
    member _.RxEnabled = gloCfg &&& Regs.gloRxDmaEn <> 0u
    member _.IntSta = intSta
    member _.IntEna = intEna
    member _.DmaErrors = dmaErrors
    member _.RxDrops = rxDrops
    member _.RxPackets = rxPackets
    member _.TxPackets = txPackets
    member _.PendingRx(ring: int) = pendingRx.[ring].Count

    member this.UpdateIrq() =
        let level = pcieMacIntEna <> 0u && (intSta &&& intEna) <> 0u
        if level <> lastLevel || level then
            lastLevel <- level
            this.OnIrq level

    member this.RaiseInt(bits: uint32) =
        intSta <- intSta ||| bits
        this.UpdateIrq()

    /// Firmware -> host software interrupt (MCU2HOST_SW_INT_STA, reported as HOST_INT MCU_CMD).
    member this.RaiseMcuSw(bits: uint32) =
        mcuCmdSta <- mcuCmdSta ||| bits
        if mcuCmdSta &&& mcuSwIntEna <> 0u then this.RaiseInt Regs.intMcuCmd

    member _.Reset() =
        for r in Array.append tx rx do
            r.Base <- 0u; r.Cnt <- 0u; r.Cidx <- 0u; r.Didx <- 0u; r.Ext <- 0u
        gloCfg <- 0u; intSta <- 0u; intEna <- 0u; mcuCmdSta <- 0u; mcuSwIntEna <- 0u
        for q in pendingRx do q.Clear()
        lastLevel <- false

    /// Drop everything queued for the host (WFSYS / logic reset).
    member _.DropPending() = for q in pendingRx do q.Clear()

    // ------------------------------------------------------------------ TX
    member private this.ProcessTx(r: Ring) =
        if not this.TxEnabled || not r.Valid then ()
        else
            let desc = Array.zeroCreate<byte> 16
            let segs = List<byte[]>()
            let mutable go = true
            let mutable consumed = 0
            let mutable doneAny = false
            // Packets: descriptors from DIDX up to CIDX; a packet ends at a LAST_SEC bit.
            let startDidx = r.Didx
            let mutable scan = r.Didx
            let mutable pktStart = r.Didx
            let mutable n = r.Pending
            while go && n > 0 do
                let da = uint64 r.Base + uint64 scan * 16UL
                if not (dma.Read(da, desc, 0, 16)) then
                    dmaErrors <- dmaErrors + 1
                    log 2 ($"WFDMA {r}: descriptor fetch at 0x{da:x} failed")
                    go <- false
                else
                    let buf0 = Le.u32 desc 0
                    let ctrl = Le.u32 desc 4
                    let buf1 = Le.u32 desc 8
                    let info = Le.u32 desc 12
                    let len0 = int ((ctrl >>> 16) &&& 0x3FFFu)
                    let len1 = int (ctrl &&& 0x3FFFu)
                    let last0 = ctrl &&& 0x40000000u <> 0u
                    let last1 = ctrl &&& 0x4000u <> 0u
                    let hi0 = uint64 (info &&& 0xFu) <<< 32
                    let hi1 = uint64 ((info >>> 16) &&& 0xFu) <<< 32
                    let fetch (addr: uint64) (len: int) =
                        if len > 0 then
                            let b = Array.zeroCreate<byte> len
                            if dma.Read(addr, b, 0, len) then segs.Add b
                            else
                                dmaErrors <- dmaErrors + 1
                                log 2 ($"WFDMA {r}: buffer read 0x{addr:x}+{len} failed")
                    fetch (hi0 ||| uint64 buf0) len0
                    if not last0 then fetch (hi1 ||| uint64 buf1) len1
                    if len0 = 0 && len1 = 0 then lint ($"WFDMA {r}: descriptor {scan} with zero length")
                    // write back DMA_DONE (TX_WB_DDONE)
                    if gloCfg &&& Regs.gloTxWbDdone <> 0u then
                        Le.w32 desc 4 (ctrl ||| 0x80000000u)
                        dma.Write(da + 4UL, desc, 4, 4) |> ignore
                    scan <- (scan + 1u) % r.Cnt
                    n <- n - 1
                    if last0 || last1 then
                        let total = segs |> Seq.sumBy (fun s -> s.Length)
                        let pkt = Array.zeroCreate<byte> total
                        let mutable o = 0
                        for s in segs do
                            Buffer.BlockCopy(s, 0, pkt, o, s.Length)
                            o <- o + s.Length
                        segs.Clear()
                        r.Didx <- scan
                        pktStart <- scan
                        doneAny <- true
                        txPackets <- txPackets + 1L
                        consumed <- consumed + 1
                        try this.OnTxPacket r.Index pkt
                        with ex -> log 2 ($"WFDMA {r}: packet handler failed: {ex}")
                    elif n = 0 then
                        // packet not finished yet: wait for more descriptors
                        lint ($"WFDMA {r}: CIDX ends inside a packet (no LAST_SEC)")
                        segs.Clear()
            ignore startDidx
            ignore pktStart
            if doneAny then this.RaiseInt(Regs.intTxDone r.Index)

    // ------------------------------------------------------------------ RX
    /// Queue a packet for the host on an RX ring; delivered as buffers allow.
    member this.PushRx(ring: int, pkt: byte[]) =
        pendingRx.[ring].Enqueue pkt
        this.FlushRx ring

    member this.FlushRx(ring: int) =
        let r = rx.[ring]
        if this.RxEnabled && r.Valid then
            let q = pendingRx.[ring]
            let desc = Array.zeroCreate<byte> 16
            let mutable any = false
            let mutable go = true
            while go && q.Count > 0 && r.Pending > 0 do
                let da = uint64 r.Base + uint64 r.Didx * 16UL
                if not (dma.Read(da, desc, 0, 16)) then
                    dmaErrors <- dmaErrors + 1
                    log 2 ($"WFDMA {r}: descriptor fetch at 0x{da:x} failed")
                    go <- false
                else
                    let buf0 = Le.u32 desc 0
                    let ctrl = Le.u32 desc 4
                    let info1 = Le.u32 desc 8
                    let bufLen = int ((ctrl >>> 16) &&& 0x3FFFu)
                    let addr = (uint64 (info1 &&& 0xFu) <<< 32) ||| uint64 buf0
                    let pkt = q.Dequeue()
                    if ctrl &&& 0x80000000u <> 0u then
                        lint ($"WFDMA {r}: descriptor {r.Didx} handed to the device with DMA_DONE set")
                    if pkt.Length > bufLen then
                        // Real WFDMA would split over several descriptors (LAST_SEC0 clear);
                        // mt76 would drop the fragment chain for these rings anyway.
                        rxDrops <- rxDrops + 1
                        log 1 ($"WFDMA {r}: {pkt.Length}-byte packet > {bufLen}-byte buffer, dropped")
                    else
                        if not (dma.Write(addr, pkt, 0, pkt.Length)) then
                            dmaErrors <- dmaErrors + 1
                            log 2 ($"WFDMA {r}: buffer write 0x{addr:x} failed")
                        let nctrl = (uint32 pkt.Length <<< 16) ||| 0x40000000u ||| 0x80000000u
                        Le.w32 desc 4 nctrl
                        dma.Write(da + 4UL, desc, 4, 4) |> ignore
                        rxPackets <- rxPackets + 1L
                        r.Advance()
                        any <- true
            if any then this.RaiseInt(Regs.intRxDone ring)

    // ------------------------------------------------------------------ registers
    member _.Owns(addr: uint32) =
        addr >= Regs.wfdma0 && addr < Regs.wfdma0 + 0x1000u

    member _.PcieMacIntEnable
        with get () = pcieMacIntEna
        and set (v: uint32) = pcieMacIntEna <- v

    member this.Read(addr: uint32, store: uint32) : uint32 =
        let o = addr - Regs.wfdma0
        if o >= 0x300u && o < 0x300u + 0x10u * uint32 Regs.numTxRings then
            let r = tx.[int ((o - 0x300u) / 0x10u)]
            match o &&& 0xFu with 0u -> r.Base | 4u -> r.Cnt | 8u -> r.Cidx | _ -> r.Didx
        elif o >= 0x500u && o < 0x500u + 0x10u * uint32 Regs.numRxRings then
            let r = rx.[int ((o - 0x500u) / 0x10u)]
            match o &&& 0xFu with 0u -> r.Base | 4u -> r.Cnt | 8u -> r.Cidx | _ -> r.Didx
        else
            match addr with
            | a when a = Regs.gloCfg -> gloCfg   // BUSY bits read 0: the engine is never mid-transfer between calls
            | a when a = Regs.hostIntSta -> intSta
            | a when a = Regs.hostIntEna -> intEna
            | a when a = Regs.mcuCmd -> mcuCmdSta
            | a when a = Regs.mcu2hostSwIntEna -> mcuSwIntEna
            | a when a = Regs.rstDtxPtr || a = Regs.rstDrxPtr -> 0u
            | _ -> store

    /// Returns true when the write was consumed (not stored as a plain register).
    member this.Write(addr: uint32, v: uint32) : bool =
        let o = addr - Regs.wfdma0
        if o >= 0x300u && o < 0x300u + 0x10u * uint32 Regs.numTxRings then
            let r = tx.[int ((o - 0x300u) / 0x10u)]
            match o &&& 0xFu with
            | 0u -> r.Base <- v
            | 4u -> r.Cnt <- v &&& 0xFFFu
            | 8u ->
                if r.Valid && v >= r.Cnt then lint ($"WFDMA {r}: CIDX {v} out of range")
                r.Cidx <- (if r.Cnt > 0u then v % r.Cnt else v)
                this.ProcessTx r
            | _ -> r.Didx <- (if r.Cnt > 0u then v % r.Cnt else v)
            true
        elif o >= 0x500u && o < 0x500u + 0x10u * uint32 Regs.numRxRings then
            let ri = int ((o - 0x500u) / 0x10u)
            let r = rx.[ri]
            match o &&& 0xFu with
            | 0u -> r.Base <- v
            | 4u -> r.Cnt <- v &&& 0xFFFu
            | 8u ->
                r.Cidx <- (if r.Cnt > 0u then v % r.Cnt else v)
                this.FlushRx ri
                this.OnRxRoom ri
            | _ -> r.Didx <- (if r.Cnt > 0u then v % r.Cnt else v)
            true
        else
            match addr with
            | a when a = Regs.gloCfg ->
                let wasTx = this.TxEnabled
                let wasRx = this.RxEnabled
                gloCfg <- v &&& ~~~(Regs.gloTxDmaBusy ||| Regs.gloRxDmaBusy)
                if not wasRx && this.RxEnabled then
                    for i in 0 .. Regs.numRxRings - 1 do this.FlushRx i
                if not wasTx && this.TxEnabled then
                    for r in tx do if r.Pending > 0 then this.ProcessTx r
                true
            | a when a = Regs.hostIntSta ->
                intSta <- intSta &&& ~~~v
                // MCU_CMD stays asserted while the SW interrupt source is pending and enabled
                if mcuCmdSta &&& mcuSwIntEna <> 0u then intSta <- intSta ||| Regs.intMcuCmd
                this.UpdateIrq()
                true
            | a when a = Regs.hostIntEna ->
                intEna <- v
                this.UpdateIrq()
                true
            | a when a = Regs.mcuCmd ->
                mcuCmdSta <- mcuCmdSta &&& ~~~v
                true
            | a when a = Regs.mcu2hostSwIntEna ->
                mcuSwIntEna <- v
                if mcuCmdSta &&& mcuSwIntEna <> 0u then this.RaiseInt Regs.intMcuCmd
                true
            | a when a = Regs.rstDtxPtr ->
                for i in 0 .. Regs.numTxRings - 1 do
                    if v &&& (1u <<< i) <> 0u then (tx.[i].Didx <- 0u; tx.[i].Cidx <- 0u)
                true
            | a when a = Regs.rstDrxPtr ->
                for i in 0 .. Regs.numRxRings - 1 do
                    if v &&& (1u <<< i) <> 0u then (rx.[i].Didx <- 0u; rx.[i].Cidx <- 0u)
                true
            | a when a = Regs.wfdma0Rst ->
                // LOGIC_RST / DMASHDL_ALL_RST: a 0->1 transition resets the ring indices.
                false
            | _ -> false

    member _.Describe() =
        let parts = [ for r in Array.append tx rx do if r.Valid then yield r.ToString() ]
        $"glo=0x{gloCfg:x} sta=0x{intSta:x} ena=0x{intEna:x} pcie={pcieMacIntEna:x} " + String.Join(" ", parts)
