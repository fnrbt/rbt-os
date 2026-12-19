/// The PCIe "gen2" host interface of the AX211 MAC as iwlwifi drives it
/// (pcie/gen1_2/*.c, ctxt-info-v2.c): CSR registers, the HBUS indirect
/// peripheral/SRAM windows, the ROM's context-info boot (IML + DRAM image),
/// the multi-queue RX rings (free RBDs / completion descriptors / closed-RB
/// status), the TFH TX rings (TFDs + doorbells) and MSI-X cause routing
/// (IVAR, automask).  The embedded firmware's behaviour lives in Fw.fs and
/// talks to this layer through PostRx / OnHostCommand / OnTx.
namespace FakeWifi

open System
open System.Collections.Generic
open FakeWifi.Air

type IWifiHost =
    abstract DmaRead : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    abstract DmaWrite : addr: uint64 * buf: byte[] * off: int * len: int -> bool
    /// FSC_IRQ_INTX / MSI / MSIX
    abstract IrqMode : unit -> int
    abstract RaiseVector : int -> unit
    abstract SetIntx : bool -> unit
    abstract Log : level: int * msg: string -> unit
    abstract Send : frame: byte[] * len: int -> bool
    abstract RxReady : unit -> unit
    abstract HasBackend : bool
    abstract BackendLinkUp : unit -> bool

type RxQueue(id: int) =
    member val Id = id
    member val FreeBase = 0UL with get, set
    member val UsedBase = 0UL with get, set
    member val SttsAddr = 0UL with get, set
    member val Size = 0 with get, set
    member val Ridx = 0 with get, set       // next free RBD the device takes
    member val Widx = 0 with get, set       // host's write index (WIDX_TRG)
    member val Closed = 0 with get, set     // closed RB count (written to stts)
    member val Enabled = false with get, set
    member val Pending = Queue<byte[]>()

type TxQueue(id: int, tfdBase: uint64, bcBase: uint64, size: int) =
    member val Id = id
    member val TfdBase = tfdBase
    member val BcBase = bcBase
    member val Size = size
    member val Read = 0 with get, set       // next TFD ptr the device processes
    member val Write = 0 with get, set      // host doorbell value
    member val StaMask = 0 with get, set
    member val Tid = 0 with get, set
    member val Flags = 0 with get, set

type Transport(opts: WifiOptions, host: IWifiHost, clock: IDeviceClock, ucode: Ucode) =
    let csr = Dictionary<int, uint32>()
    let prph = Dictionary<int, uint32>()
    let sram = Dictionary<uint32, uint32>()
    let rxq = Array.init 16 (fun i -> RxQueue i)
    let txq = Dictionary<int, TxQueue>()
    let mutable cmdQ : TxQueue option = None
    let mutable prphWaddr = 0
    let mutable prphRaddr = 0
    let mutable memWaddr = 0u
    let mutable memRaddr = 0u
    // interrupts
    let mutable fhCauses = 0u
    let mutable hwCauses = 0u
    /// MSI-X FH cause bits that exist (RX queues 0-15, D2S_CH0/1, S2D, FH_ERR); the
    /// rest of CSR_MSIX_FH_INT_MASK_AD reads 0 (real 22000/AX2xx trace: writing
    /// 0xfffffff8 reads back 0x2bfff8)
    let fhImplemented = 0x002BFFFFu
    let mutable fhMask = fhImplemented
    /// MAC clock comes up ~0.6 ms after INIT_DONE (real trace: 16 polls, 0.6 ms)
    let mutable clockReadyAt = 0L
    /// STOP_MASTER -> MASTER_DISABLED takes a few tens of us (real trace: 2 polls)
    let mutable masterDisabledAt = 0L
    let mutable quiet = false
    let mutable hwMask = 0xFFFFFFFFu
    let mutable automask = 0u
    let rxIvar = Array.zeroCreate<byte> 16
    let ivar = Array.zeroCreate<byte> 48
    // legacy (MSI/INTx) interrupt state
    let mutable intCsr = 0u
    let mutable ictBase = 0UL
    let mutable ictEnabled = false
    let mutable ictWp = 0
    let mutable intxLine = false
    let mutable intMask = 0u
    // boot / power
    let mutable powered = true
    let mutable rfkillHw = opts.RfKill
    let mutable fwRunning = false
    let mutable booting = false
    let mutable rbBytes = 4096
    let mutable prphScratch = 0UL
    let mutable prphInfo = 0UL
    let mutable bootTimer : IDisposable = null
    let mutable txTimer : IDisposable = null
    let errors = List<string>()
    let warns = List<string>()
    let log level (msg: string) = host.Log(level, msg)
    let rd k = match csr.TryGetValue k with | true, v -> v | _ -> 0u

    let hwRev = 0x370u ||| (if opts.DeviceId = 0x7A70 || opts.DeviceId = 0x51F1 then 0u else 0u)
    let defaultPrph () =
        prph.Clear()
        prph.[Prph.WFPM_CTRL_REG] <- 0u
        prph.[Prph.SD_REG_VER_GEN2] <- 0x00400410u         // CRF: GF (REG_CRF_ID_TYPE_GF), step A
        prph.[Prph.CNVI_AUX_MISC_CHIP] <- (if opts.DeviceId = 0x7AF0 then 0x00080401u else 0x00080400u)
        prph.[Prph.WFPM_OTP_CFG1_ADDR] <- 0x80000020u
        prph.[Prph.WFPM_ARC1_PD_NOTIFICATION] <- 0x20u
        prph.[Prph.WFPM_LMAC2_PD_NOTIFICATION] <- 0x1fu
        prph.[Prph.SB_MODIFY_CFG_FLAG] <- 0x90u
        prph.[Prph.CNVI_SCU_SEQ_DATA_DW9] <- 0u
        prph.[Prph.RFH_GEN_STATUS_AX210] <- 0x80000000u    // RXF_DMA_IDLE
        prph.[Prph.UMAG_SB_CPU_1_STATUS] <- 0u
        prph.[Prph.UMAG_SB_CPU_2_STATUS] <- 0u

    let mutable macOtp = [| 0x00uy; 0x93uy; 0x37uy; 0x10uy; 0x20uy; 0x30uy |]
    let resetState (full: bool) =
        csr.Clear()
        csr.[Csr.HW_REV] <- hwRev
        csr.[Csr.HW_RF_ID] <- 0x2010D000u
        csr.[Csr.GP_CNTRL] <- (if rfkillHw then 0u else Csr.GP_HW_RF_KILL_SW)
        csr.[Csr.GIO_CHICKEN] <- 0u
        csr.[Csr.HW_IF_CONFIG] <- 0u
        csr.[Csr.EEPROM_GP] <- 0u
        csr.[Csr.LTR_LAST_MSG] <- 0x0u
        // permanent address fused in OTP (the OEM strap registers read 0)
        let m = macOtp
        csr.[Csr.MAC_ADDR0_OTP] <- (uint32 m.[0] <<< 24) ||| (uint32 m.[1] <<< 16) ||| (uint32 m.[2] <<< 8) ||| uint32 m.[3]
        csr.[Csr.MAC_ADDR1_OTP] <- (uint32 m.[4] <<< 8) ||| uint32 m.[5]
        csr.[Csr.MAC_ADDR0_STRAP] <- 0u
        csr.[Csr.MAC_ADDR1_STRAP] <- 0u
        if full then defaultPrph ()
        fhCauses <- 0u; hwCauses <- 0u
        fhMask <- fhImplemented; hwMask <- 0xFFFFFFFFu
        automask <- 0u
        intCsr <- 0u; intMask <- 0u
        ictBase <- 0UL; ictEnabled <- false; ictWp <- 0; intxLine <- false
        Array.Clear(rxIvar)
        Array.Clear(ivar)
        for q in rxq do
            q.Enabled <- false; q.Ridx <- 0; q.Widx <- 0; q.Closed <- 0; q.Pending.Clear()
            q.FreeBase <- 0UL; q.UsedBase <- 0UL; q.SttsAddr <- 0UL; q.Size <- 0
        txq.Clear()
        cmdQ <- None
        fwRunning <- false
        booting <- false
        if not (isNull bootTimer) then bootTimer.Dispose(); bootTimer <- null
        if not (isNull txTimer) then txTimer.Dispose(); txTimer <- null

    do resetState true

    let dmaRead (addr: uint64) (len: int) =
        let b = Array.zeroCreate<byte> len
        if len > 0 && not (host.DmaRead(addr, b, 0, len)) then
            errors.Add($"DMA read 0x{addr:x}+{len} failed")
        b
    let dmaWrite (addr: uint64) (b: byte[]) =
        if b.Length > 0 && not (host.DmaWrite(addr, b, 0, b.Length)) then
            errors.Add($"DMA write 0x{addr:x}+{b.Length} failed")

    // ---------------------------------------------------------------- interrupts
    let msix () = host.IrqMode() = 2

    /// Vector for an FH cause bit / HW cause bit, plus its auto-clear flag.
    let fhVector (bit: int) =
        let v = if bit < 16 then rxIvar.[bit] else ivar.[bit - 16]
        int (v &&& 0x0Fuy), (v &&& 0x80uy) = 0uy
    let hwVector (bit: int) =
        let v = ivar.[bit + 16]
        int (v &&& 0x0Fuy), (v &&& 0x80uy) = 0uy

    /// ICT (interrupt cause table, legacy MSI / INTx mode): with CSR_DRAM_INT_TBL
    /// bit 31 set, the device writes each interrupt's causes to the next 32-bit
    /// entry of the 4 KiB table at (reg << 12) before signalling: CSR_INT bits
    /// 0-7 in entry bits 0-7, bits 24-31 in entry bits 8-15. Bit 28 rewinds the
    /// write pointer. The driver's ISR reads causes from the table, not CSR_INT.
    let ictPost (p: uint32) =
        if ictEnabled then
            let v = (p &&& 0xFFu) ||| ((p >>> 16) &&& 0xFF00u)
            if v <> 0u then
                let b = Array.zeroCreate<byte> 4
                for i in 0 .. 3 do b.[i] <- byte (v >>> (8 * i))
                dmaWrite (ictBase + uint64 (ictWp * 4)) b
                ictWp <- (ictWp + 1) &&& 1023

    /// Legacy signalling (MSI / INTx). `fresh` = causes that just became pending
    /// and unmasked: they get an ICT entry and an MSI message; INTx is level-
    /// triggered on CSR_INT & CSR_INT_MASK.
    let legacySignal (fresh: uint32) =
        let pending = intCsr &&& intMask
        if fresh &&& pending <> 0u then
            ictPost pending
            if opts.TraceRegs then log 0 ($"irq legacy 0x{pending:x8} @{clock.NowNs() / 1000L}")
            if host.IrqMode() = 1 then host.RaiseVector 0
        if host.IrqMode() = 0 && (pending <> 0u) <> intxLine then
            intxLine <- pending <> 0u
            host.SetIntx intxLine
    let legacyUpdate () = legacySignal 0u

    let rec msixFire () =
        // For each vector not automasked, fire if any unmasked cause maps to it.
        let fired = HashSet<int>()
        for bit in 0 .. 31 do
            if (fhCauses >>> bit) &&& 1u = 1u && (fhMask >>> bit) &&& 1u = 0u then
                let v, autoClr = fhVector bit
                if (automask >>> v) &&& 1u = 0u || fired.Contains v then
                    fired.Add v |> ignore
                    if autoClr then fhCauses <- fhCauses &&& ~~~(1u <<< bit)
            if (hwCauses >>> bit) &&& 1u = 1u && (hwMask >>> bit) &&& 1u = 0u then
                let v, autoClr = hwVector bit
                if (automask >>> v) &&& 1u = 0u || fired.Contains v then
                    fired.Add v |> ignore
                    if autoClr then hwCauses <- hwCauses &&& ~~~(1u <<< bit)
        for v in fired do
            if (automask >>> v) &&& 1u = 0u then
                automask <- automask ||| (1u <<< v)
                if opts.TraceRegs then log 0 ($"irq msix {v} @{clock.NowNs() / 1000L}")
                host.RaiseVector v

    let raiseFh (bits: uint32) =
        fhCauses <- fhCauses ||| bits
        if msix () then msixFire ()
        else
            // legacy: RX queue causes -> CSR_INT FH_RX, others below
            let before = intCsr
            if bits &&& 0xFFFFu <> 0u then intCsr <- intCsr ||| Csr.INT_FH_RX
            if bits &&& Csr.FH_ERR <> 0u then intCsr <- intCsr ||| Csr.INT_SW_ERR
            if bits &&& Csr.FH_D2S_CH0 <> 0u then intCsr <- intCsr ||| Csr.INT_FH_TX
            legacySignal (intCsr &&& ~~~before)

    let raiseHw (bits: uint32) =
        hwCauses <- hwCauses ||| bits
        if msix () then msixFire ()
        else
            let before = intCsr
            if bits &&& Csr.HW_ALIVE <> 0u then intCsr <- intCsr ||| Csr.INT_ALIVE
            if bits &&& Csr.HW_RF_KILL <> 0u then intCsr <- intCsr ||| Csr.INT_RF_KILL
            if bits &&& Csr.HW_SW_ERR <> 0u then intCsr <- intCsr ||| Csr.INT_SW_ERR
            if bits &&& Csr.HW_HW_ERR <> 0u then intCsr <- intCsr ||| Csr.INT_HW_ERR
            if bits &&& Csr.HW_RESET_DONE <> 0u then intCsr <- intCsr ||| Csr.INT_RESET_DONE
            if bits &&& Csr.HW_WAKEUP <> 0u && fwRunning then intCsr <- intCsr ||| Csr.INT_WAKEUP
            legacySignal (intCsr &&& ~~~before)

    // ---------------------------------------------------------------- RX path
    let writeStts (q: RxQueue) =
        if q.SttsAddr <> 0UL then
            let b = Array.zeroCreate<byte> 2
            Le.put16 b 0 (q.Closed &&& 0xFFF)
            dmaWrite q.SttsAddr b

    /// Free-RBD source for a completion on queue q. A queue with an empty free
    /// table draws from the default queue's (RFH_GEN_CFG_DEFAULT_RXQ_NUM = 0):
    /// Linux stocks only queue 0 at init (iwl_pcie_gen2_rx_init / _iwl_pcie_rx_init);
    /// queues 1..N get RBDs from the allocator only after they have used some
    /// (used_count >= RX_CLAIM_REQ_ALLOC), and RBs are tracked by a global vid.
    let freeSource (q: RxQueue) =
        if q.Ridx <> q.Widx then Some q
        else
            let d = rxq.[0]
            if q.Id <> 0 && d.Enabled && d.Size > 0 && d.Ridx <> d.Widx then Some d else None

    let deliver (q: RxQueue) =
        let mutable any = false
        let mutable src = if q.Enabled && q.Size > 0 then freeSource q else None
        while q.Pending.Count > 0 && src.IsSome do
            let f = src.Value
            let pkt = q.Pending.Dequeue()
            let idx = f.Ridx &&& (f.Size - 1)
            let rbd = dmaRead (f.FreeBase + uint64 (idx * 16)) 16
            let rbid = Le.u16 rbd 0
            let addr = Le.u64 rbd 8
            if pkt.Length + 4 > rbBytes then
                warns.Add($"RX q{q.Id}: packet of {pkt.Length} bytes exceeds RB size {rbBytes}; dropped")
            else
                // packet + end-of-RB marker
                let buf = Array.zeroCreate<byte> (pkt.Length + 4)
                Array.blit pkt 0 buf 0 pkt.Length
                Le.put32 buf pkt.Length 0x55550000u
                dmaWrite addr buf
            f.Ridx <- (f.Ridx + 1) &&& (f.Size - 1)
            // completion descriptor (32 bytes): reserved1, rbid, flags
            let cd = Array.zeroCreate<byte> 32
            Le.put16 cd 4 rbid
            dmaWrite (q.UsedBase + uint64 ((q.Closed &&& (q.Size - 1)) * 32)) cd
            q.Closed <- (q.Closed + 1) &&& 0xFFF
            writeStts q
            any <- true
            src <- freeSource q
        if any then raiseFh (1u <<< q.Id)
        if q.Pending.Count > 0 && opts.Verbose then
            log 0 ($"RX q{q.Id}: {q.Pending.Count} pending, no free RB (ridx {q.Ridx} widx {q.Widx} size {q.Size} enabled {q.Enabled})")

    let mkPacket (q: int) (group: int) (cmd: int) (seq: int) (payload: byte[]) =
        let p = Array.zeroCreate<byte> (8 + payload.Length)
        // len_n_flags: frame size (header + payload), RX queue number
        Le.put32 p 0 (uint32 (4 + payload.Length) ||| (uint32 q <<< 16))
        p.[4] <- byte cmd
        p.[5] <- byte group
        Le.put16 p 6 seq
        Array.blit payload 0 p 8 payload.Length
        p

    // ---------------------------------------------------------------- TX path
    let readTfd (q: TxQueue) (ptr: int) =
        let idx = ptr &&& (q.Size - 1)
        let tfd = dmaRead (q.TfdBase + uint64 (idx * 256)) 256
        let n = Le.u16 tfd 0 &&& 0x1f
        let parts = List<byte[]>()
        let tbLens = List<int>()
        for i in 0 .. n - 1 do
            let o = 2 + i * 10
            let len = Le.u16 tfd o
            let addr = Le.u64 tfd (o + 2)
            tbLens.Add len
            parts.Add(dmaRead addr len)
        Array.concat parts, List.ofSeq tbLens

    member val OnHostCommand : (int -> int -> int -> int -> byte[] -> unit) = (fun _ _ _ _ _ -> ()) with get, set
    member val OnTx : (TxQueue -> int -> byte[] -> int list -> unit) = (fun _ _ _ _ -> ()) with get, set
    member val OnFwStart : (unit -> unit) = (fun () -> ()) with get, set
    member val OnFwStop : (unit -> unit) = (fun () -> ()) with get, set
    member val OnDoorbell : (uint32 -> unit) = (fun _ -> ()) with get, set
    member val OnRfkill : (bool -> unit) = (fun _ -> ()) with get, set

    member _.Errors = errors
    member _.Warns = warns
    member _.FwRunning = fwRunning
    member _.RfKill = rfkillHw
    member _.RbBytes = rbBytes
    member _.PrphScratch = prphScratch
    /// The permanent MAC address (OTP).
    member _.SetMac(m: byte[]) =
        macOtp <- Array.copy m
        csr.[Csr.MAC_ADDR0_OTP] <- (uint32 m.[0] <<< 24) ||| (uint32 m.[1] <<< 16) ||| (uint32 m.[2] <<< 8) ||| uint32 m.[3]
        csr.[Csr.MAC_ADDR1_OTP] <- (uint32 m.[4] <<< 8) ||| uint32 m.[5]
    member _.Clock = clock
    member _.Opts = opts
    member _.DmaRead(addr, len) = dmaRead addr len
    member _.DmaWrite(addr, b) = dmaWrite addr b
    member _.Prph(addr: int) = match prph.TryGetValue addr with | true, v -> v | _ -> 0u
    member _.SetPrph(addr: int, v: uint32) = prph.[addr] <- v
    member _.Sram(addr: uint32) = match sram.TryGetValue(addr &&& ~~~3u) with | true, v -> v | _ -> 0u
    member _.SetSram(addr: uint32, v: uint32) = sram.[addr &&& ~~~3u] <- v

    /// Queue an RX packet (command response or notification) on RX queue q.
    member _.PostRx(q: int, group: int, cmd: int, seq: int, payload: byte[]) =
        let rq = rxq.[q]
        rq.Pending.Enqueue(mkPacket q group cmd seq payload)
        deliver rq

    member _.RxQueue(i: int) = rxq.[i]
    member _.ConfigureRxQueue(i: int, freeBase: uint64, usedBase: uint64, stts: uint64, size: int) =
        let q = rxq.[i]
        q.FreeBase <- freeBase; q.UsedBase <- usedBase; q.SttsAddr <- stts; q.Size <- size
        q.Ridx <- 0; q.Closed <- 0; q.Enabled <- true
        writeStts q

    member _.TxQueues = txq
    member _.AddTxQueue(q: TxQueue) = txq.[q.Id] <- q
    member _.RemoveTxQueue(id: int) = txq.Remove id |> ignore
    member _.ReadTfd(q, ptr) = readTfd q ptr

    member _.RaiseHw(bits: uint32) = raiseHw bits
    member _.RaiseFh(bits: uint32) = raiseFh bits

    // ---------------------------------------------------------------- boot
    member this.StartBoot() =
        if booting || fwRunning then
            warns.Add("UREG_CPU_INIT_RUN while the CPU already runs")
        else
            booting <- true
            let t0 = clock.NowNs()
            // ROM loads + authenticates the IML, which reports through the IML HW cause.
            // DERIVED (no so-a0 sample yet): 25 ms, from the driver's own AX210 comment in
            // iwl_pcie_spin_for_iml ("in practice, this seems to complete in around 20-30ms").
            // The real 22000 (AX200, no IML) trace has ALIVE 45.6 ms after UREG_CPU_INIT_RUN.
            bootTimer <- clock.Schedule(t0 + 25_000_000L, fun () ->
                let imlAddr = (uint64 (rd Csr.IML_DATA_ADDR)) ||| (uint64 (rd (Csr.IML_DATA_ADDR + 4)) <<< 32)
                let imlLen = int (rd Csr.IML_SIZE_ADDR)
                let iml = dmaRead imlAddr imlLen
                if iml <> ucode.Iml && not (Seq.forall2 (=) iml ucode.Iml) then
                    errors.Add($"IML from host ({imlLen} bytes) does not match the image of {ucode.Path}: ROM refuses to run it")
                    booting <- false
                else
                    csr.[Csr.LTR_LAST_MSG] <- 0x80000000u
                    hwCauses <- hwCauses ||| Csr.HW_IML     // polled by the host; normally masked
                    if msix () then msixFire ()
                    // IML -> firmware sections -> ALIVE: DERIVED, 20 ms (ALIVE ~45 ms after
                    // CPU_INIT_RUN, as on the real AX200 trace, harness/hwtrace/traces/)
                    bootTimer <- clock.Schedule(clock.NowNs() + 20_000_000L, fun () -> this.LoadImage()))

    member this.LoadImage() =
        let ctxAddr = (uint64 (rd Csr.CTXT_INFO_ADDR)) ||| (uint64 (rd (Csr.CTXT_INFO_ADDR + 4)) <<< 32)
        let ctx = dmaRead ctxAddr 104
        prphInfo <- Le.u64 ctx 8
        let crHead = Le.u64 ctx 16
        let mtrBase = Le.u64 ctx 52
        let mcrBase = Le.u64 ctx 60
        let mtrSize = Le.u16 ctx 68
        let mcrSize = Le.u16 ctx 70
        prphScratch <- Le.u64 ctx 88
        let scratchSize = int (Le.u32 ctx 96)
        let sc = dmaRead prphScratch (max scratchSize 1660)
        let ctrl = Le.u32 sc 8
        rbBytes <-
            if ctrl &&& (1u <<< 16) = 0u then 2048
            else
                match (ctrl >>> 20) &&& 0xFu with
                | 8u -> 8192
                | 10u -> 16384
                | 9u -> 12288
                | _ -> 4096
        let freeRbd = Le.u64 sc 48
        // image check: every DRAM chunk must hold exactly its firmware section
        let lmac, umac, paging = Ucode.dramLayout ucode
        let check (name: string) (baseOff: int) (secs: UcodeSection[]) =
            let mutable ok = true
            secs |> Array.iteri (fun i s ->
                let a = Le.u64 sc (baseOff + 8 * i)
                if a = 0UL then (ok <- false; errors.Add($"{name}[{i}] missing in the DRAM map"))
                else
                    let d = dmaRead a s.Data.Length
                    if not (Seq.forall2 (=) d s.Data) then
                        ok <- false
                        errors.Add($"{name}[{i}] at 0x{a:x}: image section does not match {ucode.Path} (secure boot fails)"))
            if Le.u64 sc (baseOff + 8 * secs.Length) <> 0UL && secs.Length < 64 then
                warns.Add($"{name}: more DRAM chunks than image sections")
            ok
        let ok = check "lmac_img" 636 lmac && check "umac_img" 124 umac && check "virtual_img" 1148 paging
        booting <- false
        if not ok then
            log 2 "boot: image verification failed, no ALIVE"
        else
            // ROM configures the default RX queue and the command queue
            let rq = rxq.[0]
            rq.FreeBase <- freeRbd
            rq.UsedBase <- mcrBase
            rq.SttsAddr <- crHead
            rq.Size <- 1 <<< mcrSize
            rq.Ridx <- 0; rq.Widx <- 0; rq.Closed <- 0; rq.Enabled <- true
            writeStts rq
            let cq = TxQueue(0, mtrBase, 0UL, 1 <<< (mtrSize + 3))
            cmdQ <- Some cq
            fwRunning <- true
            if opts.Verbose then
                log 0 ($"boot: ctxt 0x{ctxAddr:x} mtr 0x{mtrBase:x}/{cq.Size} mcr 0x{mcrBase:x}/{rq.Size} free 0x{freeRbd:x} rb {rbBytes} " +
                       $"lmac {lmac.Length} umac {umac.Length} paging {paging.Length} sections verified")
            this.OnFwStart()

    member this.StopFw() =
        if fwRunning || booting then this.OnFwStop()
        fwRunning <- false
        booting <- false
        if not (isNull bootTimer) then bootTimer.Dispose(); bootTimer <- null
        for q in rxq do q.Enabled <- false; q.Pending.Clear()
        txq.Clear()
        cmdQ <- None

    member this.PowerOn() = resetState true
    member this.DeviceReset() = this.StopFw(); resetState true

    // ---------------------------------------------------------------- command queue
    member this.ProcessCmdQueue() =
        match cmdQ with
        | None -> ()
        | Some q ->
            let mutable guard = 0
            while q.Read <> q.Write && guard < 512 do
                guard <- guard + 1
                let data, _ = readTfd q q.Read
                q.Read <- (q.Read + 1) &&& 0xFFFF
                if data.Length < 8 then errors.Add($"host command TFD with {data.Length} bytes")
                else
                    let cmd = int data.[0]
                    let group = int data.[1]
                    let seq = Le.u16 data 2
                    let length = Le.u16 data 4
                    let ver = int data.[7]
                    let payload = Le.sub data 8 (min length (data.Length - 8))
                    this.OnHostCommand group cmd ver seq payload

    member this.Doorbell(v: uint32) =
        let qid = int (v >>> 16) &&& 0x1FF
        let ptr = int (v &&& 0xFFFFu)
        if qid = 0 then
            match cmdQ with
            | Some q ->
                q.Write <- ptr
                if isNull txTimer then
                    txTimer <- clock.Schedule(clock.NowNs() + opts.CmdLatencyNs, fun () ->
                        txTimer <- null
                        this.ProcessCmdQueue())
            | None -> warns.Add($"command doorbell 0x{v:x} before the firmware runs")
        else
            match txq.TryGetValue qid with
            | true, q ->
                q.Write <- ptr
                let mutable guard = 0
                while q.Read <> q.Write && guard < 4096 do
                    guard <- guard + 1
                    let ptrNow = q.Read
                    let data, tbs = readTfd q ptrNow
                    q.Read <- (q.Read + 1) &&& 0xFFFF
                    this.OnTx q ptrNow data tbs
            | _ -> warns.Add($"TX doorbell for unknown queue {qid} (0x{v:x})")

    // ---------------------------------------------------------------- registers
    member this.SetRfkill(on: bool) =
        if on <> rfkillHw then
            rfkillHw <- on
            let g = rd Csr.GP_CNTRL
            csr.[Csr.GP_CNTRL] <- (if on then g &&& ~~~Csr.GP_HW_RF_KILL_SW else g ||| Csr.GP_HW_RF_KILL_SW)
            raiseHw Csr.HW_RF_KILL
            this.OnRfkill on

    member this.ReadPrph(addr: int) =
        let a = addr &&& Prph.MASK
        let v = match prph.TryGetValue a with | true, v -> v | _ -> 0u
        if opts.TraceRegs then log 0 ($"prph rd 0x{a:x6} = 0x{v:x8} @{clock.NowNs() / 1000L}")
        v

    member this.WritePrph(addr: int, v: uint32) =
        let a = addr &&& Prph.MASK
        if opts.TraceRegs then log 0 ($"prph wr 0x{a:x6} = 0x{v:x8} @{clock.NowNs() / 1000L}")
        if a = Prph.UREG_CPU_INIT_RUN then
            if v = 1u then
                if rd Csr.HW_IF_CONFIG &&& Csr.BOOT_ENA = 0u then
                    errors.Add("UREG_CPU_INIT_RUN without CSR_AUTO_FUNC_BOOT_ENA: ROM has no context info")
                else this.StartBoot()
        elif a = Prph.UREG_DOORBELL_TO_ISR6 then
            this.OnDoorbell v
        elif a = Prph.UREG_CHICK then prph.[a] <- v
        elif a = Prph.RFH_RXF_DMA_CFG_AX210 then
            prph.[a] <- v
            if v = 0u then for q in rxq do q.Enabled <- false
        else prph.[a] <- v

    member this.Read32(off: int) : uint32 =
        let v =
            match off with
            | o when o = Csr.HW_IF_CONFIG -> rd Csr.HW_IF_CONFIG
            | o when o = Csr.INT -> intCsr
            | o when o = Csr.INT_MASK -> intMask
            | o when o = Csr.GP_CNTRL ->
                let g = rd Csr.GP_CNTRL
                let awake = powered && (g &&& (Csr.GP_INIT_DONE ||| Csr.GP_MAC_ACCESS_REQ) <> 0u) && clock.NowNs() >= clockReadyAt
                (g &&& ~~~Csr.GP_MAC_CLOCK_READY) ||| (if awake then Csr.GP_MAC_CLOCK_READY else 0u)
            | o when o = Csr.RESET ->
                let r = rd Csr.RESET
                if r &&& Csr.RST_STOP_MASTER <> 0u && clock.NowNs() >= masterDisabledAt then r ||| Csr.RST_MASTER_DISABLED
                else r &&& ~~~Csr.RST_MASTER_DISABLED
            | o when o = Csr.HBUS_TARG_PRPH_RDAT -> this.ReadPrph prphRaddr
            | o when o = Csr.HBUS_TARG_MEM_RDAT ->
                let v = this.Sram memRaddr
                memRaddr <- memRaddr + 4u
                v
            | o when o = Csr.MSIX_FH_INT_CAUSES_AD -> fhCauses
            | o when o = Csr.MSIX_HW_INT_CAUSES_AD -> hwCauses
            | o when o = Csr.MSIX_FH_INT_MASK_AD -> fhMask
            | o when o = Csr.MSIX_HW_INT_MASK_AD -> hwMask
            | o when o = Csr.MSIX_AUTOMASK_ST_AD -> automask
            | o when o >= Csr.MSIX_RX_IVAR_AD && o < Csr.MSIX_RX_IVAR_AD + 16 ->
                let i = o - Csr.MSIX_RX_IVAR_AD
                uint32 rxIvar.[i] ||| (uint32 rxIvar.[(i + 1) % 16] <<< 8) ||| (uint32 rxIvar.[(i + 2) % 16] <<< 16) ||| (uint32 rxIvar.[(i + 3) % 16] <<< 24)
            | o when o >= Csr.MSIX_IVAR_AD && o < Csr.MSIX_IVAR_AD + 48 ->
                let i = o - Csr.MSIX_IVAR_AD
                let g j = if i + j < 48 then uint32 ivar.[i + j] else 0u
                g 0 ||| (g 1 <<< 8) ||| (g 2 <<< 16) ||| (g 3 <<< 24)
            | o when o = Csr.MAC_ADDR0_OTP || o = Csr.MAC_ADDR1_OTP || o = Csr.MAC_ADDR0_STRAP || o = Csr.MAC_ADDR1_STRAP -> rd o
            | o -> rd o
        if opts.TraceRegs && not quiet then log 0 ($"rd 0x{off:x4} = 0x{v:x8} @{clock.NowNs() / 1000L}")
        v

    member this.Write32(off: int, v: uint32) =
        if opts.TraceRegs && not quiet then log 0 ($"wr 0x{off:x4} = 0x{v:x8} @{clock.NowNs() / 1000L}")
        match off with
        | o when o = Csr.HW_IF_CONFIG ->
            // PCI_OWN_SET is granted at once (no ME/AMT owner); BOOT_ENA
            // (bit 1) arms the context-info boot.
            csr.[o] <- v
        | o when o = Csr.INT -> intCsr <- intCsr &&& ~~~v; legacyUpdate ()
        | o when o = Csr.INT_MASK ->
            // causes latched while masked are signalled when unmasked
            let newly = v &&& ~~~intMask
            intMask <- v
            if not (msix ()) then legacySignal newly
        | o when o = Csr.DRAM_INT_TBL ->
            csr.[o] <- v
            ictEnabled <- v &&& 0x80000000u <> 0u
            ictBase <- uint64 (v &&& 0x07FFFFFFu) <<< 12   // bits 27 (WRAP_CHECK), 28, 31 are flags
            if v &&& 0x10000000u <> 0u then ictWp <- 0
        | o when o = Csr.RESET ->
            if v &&& Csr.RST_SW_RESET <> 0u then
                // controller reset: firmware stops, CSRs to defaults (prph keeps PRPH power-on values)
                this.StopFw()
                let keepIf = rd Csr.HW_IF_CONFIG &&& Csr.IFC_PCI_OWN_SET
                resetState false
                csr.[Csr.HW_IF_CONFIG] <- keepIf &&& 0u
            elif v &&& Csr.RST_FORCE_NMI <> 0u then
                warns.Add("host forced an NMI (CSR_RESET_REG_FLAG_FORCE_NMI)")
                csr.[o] <- v &&& ~~~Csr.RST_FORCE_NMI
            else
                // STOP_MASTER -> MASTER_DISABLED once the bus master has drained
                if v &&& Csr.RST_STOP_MASTER <> 0u && rd o &&& Csr.RST_STOP_MASTER = 0u then
                    masterDisabledAt <- clock.NowNs() + 30_000L
                csr.[o] <- v &&& ~~~Csr.RST_MASTER_DISABLED
                if v &&& Csr.RST_STOP_MASTER <> 0u then this.StopFw()
        | o when o = Csr.GP_CNTRL ->
            let keep = rd o &&& Csr.GP_HW_RF_KILL_SW
            let nv = (v &&& ~~~(Csr.GP_HW_RF_KILL_SW ||| Csr.GP_MAC_CLOCK_READY)) ||| keep
            if (rd o &&& Csr.GP_INIT_DONE) <> 0u && (nv &&& Csr.GP_INIT_DONE) = 0u then this.StopFw()
            // MAC clock request from a cold MAC (neither INIT_DONE nor MAC_ACCESS_REQ held)
            let req = Csr.GP_INIT_DONE ||| Csr.GP_MAC_ACCESS_REQ
            if rd o &&& req = 0u && nv &&& req <> 0u && clock.NowNs() >= clockReadyAt then
                clockReadyAt <- clock.NowNs() + (if nv &&& Csr.GP_INIT_DONE <> 0u then 600_000L else 0L)
            csr.[o] <- nv
        | o when o = Csr.UCODE_DRV_GP1_SET -> csr.[Csr.UCODE_DRV_GP1] <- rd Csr.UCODE_DRV_GP1 ||| v
        | o when o = Csr.UCODE_DRV_GP1_CLR -> csr.[Csr.UCODE_DRV_GP1] <- rd Csr.UCODE_DRV_GP1 &&& ~~~v
        | o when o = Csr.HBUS_TARG_PRPH_WADDR -> prphWaddr <- int v
        | o when o = Csr.HBUS_TARG_PRPH_RADDR -> prphRaddr <- int v
        | o when o = Csr.HBUS_TARG_PRPH_WDAT -> this.WritePrph(prphWaddr, v)
        | o when o = Csr.HBUS_TARG_MEM_WADDR -> memWaddr <- v
        | o when o = Csr.HBUS_TARG_MEM_RADDR -> memRaddr <- v
        | o when o = Csr.HBUS_TARG_MEM_WDAT -> this.SetSram(memWaddr, v); memWaddr <- memWaddr + 4u
        | o when o = Csr.HBUS_TARG_WRPTR -> this.Doorbell v
        | o when o >= Csr.RFH_Q0_FRBDCB_WIDX_TRG && o < Csr.RFH_Q0_FRBDCB_WIDX_TRG + 64 ->
            let q = rxq.[(o - Csr.RFH_Q0_FRBDCB_WIDX_TRG) / 4]
            q.Widx <- int (v &&& 0xFFFu)
            if opts.TraceRegs then log 0 ($"RX q{q.Id}: widx {q.Widx}")
            deliver q
            // queues waiting on the default queue's free RBDs
            if q.Id = 0 then
                for o in rxq do if o.Id <> 0 && o.Pending.Count > 0 then deliver o
        | o when o = Csr.MSIX_FH_INT_CAUSES_AD -> fhCauses <- fhCauses &&& ~~~v
        | o when o = Csr.MSIX_HW_INT_CAUSES_AD -> hwCauses <- hwCauses &&& ~~~v
        | o when o = Csr.MSIX_FH_INT_MASK_AD -> fhMask <- v &&& fhImplemented; msixFire ()
        | o when o = Csr.MSIX_HW_INT_MASK_AD -> hwMask <- v; msixFire ()
        | o when o = Csr.MSIX_AUTOMASK_ST_AD -> automask <- automask &&& ~~~v; msixFire ()
        | o when o = Csr.DOORBELL_VECTOR -> this.OnDoorbell v
        | o -> csr.[o] <- v

    member this.Write8(off: int, v: byte) =
        if opts.TraceRegs then log 0 ($"wr8 0x{off:x4} = 0x{v:x2} @{clock.NowNs() / 1000L}")
        if off >= Csr.MSIX_RX_IVAR_AD && off < Csr.MSIX_RX_IVAR_AD + 16 then rxIvar.[off - Csr.MSIX_RX_IVAR_AD] <- v
        elif off >= Csr.MSIX_IVAR_AD && off < Csr.MSIX_IVAR_AD + 48 then ivar.[off - Csr.MSIX_IVAR_AD] <- v
        else
            let a = off &&& ~~~3
            let sh = 8 * (off &&& 3)
            // byte lane of a 32-bit register: no extra read/write in the trace
            quiet <- true
            try
                let cur = this.Read32 a
                this.Write32(a, (cur &&& ~~~(0xFFu <<< sh)) ||| (uint32 v <<< sh))
            finally quiet <- false

    member this.BarRead(off: uint64, buf: byte[], len: int) =
        let o = int off
        if len = 4 && o &&& 3 = 0 then Le.put32 buf 0 (this.Read32 o)
        elif len = 8 && o &&& 3 = 0 then
            Le.put32 buf 0 (this.Read32 o); Le.put32 buf 4 (this.Read32 (o + 4))
        else
            let v = this.Read32(o &&& ~~~3)
            for i in 0 .. len - 1 do buf.[i] <- byte (v >>> (8 * ((o &&& 3) + i)))

    member this.BarWrite(off: uint64, buf: byte[], len: int) =
        let o = int off
        if len = 4 && o &&& 3 = 0 then this.Write32(o, Le.u32 buf 0)
        elif len = 8 && o &&& 3 = 0 then
            // 64-bit writes (iwl_write64 = two 32-bit writes on x86 too, but be safe)
            this.Write32(o, Le.u32 buf 0); this.Write32(o + 4, Le.u32 buf 4)
        elif len = 1 then this.Write8(o, buf.[0])
        else
            for i in 0 .. len - 1 do this.Write8(o + i, buf.[i])

    member _.Summary() =
        $"fw={fwRunning} rx0 closed={rxq.[0].Closed} errors={errors.Count} warns={warns.Count}"
