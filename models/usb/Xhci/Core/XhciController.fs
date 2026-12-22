/// xHCI 1.1 host controller: capability/operational/runtime/doorbell
/// registers, event rings with moderation, the command ring, device slots and
/// contexts, control/bulk/interrupt/isochronous transfer rings, and USB 2 +
/// USB 3 root ports with FakeUsb.Core device models on them.
///
/// Execution model.  The host serialises all calls (QEMU's BQL).  Control,
/// bulk and interrupt TDs run inside the doorbell write; a TD the device NAKs
/// stays pending until the device's wakeup.  Isochronous TDs run on the device
/// clock, one per ESIT.  Wakeups and (un)plugs asked for from inside a device
/// model are deferred through the clock, so device models are never re-entered.
///
/// A HWLINT log line (and Lint > 0) means the driver broke a rule of the
/// specification.
namespace FakeXhci

open System
open System.Collections.Generic
open FakeUsb
open FakeXhci.Regs

/// One interrupter (5.5.2) and its event ring (4.9.4).
type private Interrupter(index: int) =
    member _.Index = index
    member val Ip = false with get, set
    member val Ie = false with get, set
    member val Imod = 4000u with get, set
    member val ErstSz = 0 with get, set
    member val ErstBa = 0UL with get, set
    member val Deq = 0UL with get, set
    member val Ehb = false with get, set
    /// interrupt pending enable: an unblocked event has been queued (4.17.2)
    member val Ipe = false with get, set
    member val NextNs = 0L with get, set
    /// segments (base, TRBs) read from the ERST; empty = ring not started
    member val Segs : struct (uint64 * int)[] = [||] with get, set
    member val Seg = 0 with get, set
    member val Idx = 0 with get, set
    member val Pcs = 1u with get, set
    /// events that do not fit until software moves ERDP
    member val Backlog = Queue<struct (uint64 * uint32 * uint32)>() with get
    member val FullReported = false with get, set
    member this.Reset() =
        this.Ip <- false; this.Ie <- false; this.Imod <- 4000u; this.ErstSz <- 0; this.ErstBa <- 0UL
        this.Deq <- 0UL; this.Ehb <- false; this.Ipe <- false; this.NextNs <- 0L
        this.RestartRing()
    member this.RestartRing() =
        this.Segs <- [||]; this.Seg <- 0; this.Idx <- 0; this.Pcs <- 1u
        this.Backlog.Clear(); this.FullReported <- false

/// A transfer descriptor and where the ring continues after it.
type private Td = { Trbs: Trb list; NextDeq: uint64; NextCcs: uint32 }

[<AllowNullLiteral>]
type private Endpoint(dci: int) =
    member _.Dci = dci
    /// USB endpoint address
    member _.Address = if dci = 1 then 0 else (dci >>> 1) ||| (if dci &&& 1 = 1 then 0x80 else 0)
    member val State = EP_DISABLED with get, set
    /// endpoint type 1..7 (6.2.3): bit 2 = IN (4 = control), low bits = transfer type
    member val Type = 0 with get, set
    member val Esit = 1L with get, set          // microframes
    member val EsitPayload = 0 with get, set
    member val Deq = 0UL with get, set
    member val Ccs = 1u with get, set
    /// the device NAKed the TD at Deq
    member val Pending = false with get, set
    member val Timer : DeviceTimer = Unchecked.defaultof<_> with get, set
    /// iso: next service microframe, -1 = not streaming; interrupt: not before
    member val NextUf = -1L with get, set
    member e.IsIso = e.Type = 1 || e.Type = 5
    member e.IsInterrupt = e.Type = 3 || e.Type = 7
    member e.IsIn = e.Type >= 5

[<AllowNullLiteral>]
type private Slot(id: int) =
    member _.Id = id
    member val State = SLOT_ENABLED with get, set
    member val Port = 0 with get, set
    member val Eps : Endpoint[] = Array.zeroCreate 32 with get

type private Port(number: int, usb3: bool) =
    member _.Number = number
    member _.Usb3 = usb3
    member val Device : IUsbModel = Unchecked.defaultof<_> with get, set
    member val Finish : unit -> unit = ignore with get, set
    /// cable state (ctl unplug/plug), independent of port power
    member val Plugged = false with get, set
    member val Speed = 0u with get, set         // protocol speed id: 1 FS, 3 HS, 4 SS
    /// PORTSC without the speed field
    member val Sc = 0u with get, set
    member val Pmsc = 0u with get, set
    member val ResetTimer : DeviceTimer = Unchecked.defaultof<_> with get, set
    member p.Pls = (p.Sc >>> 5) &&& 0xfu
    member p.SetPls(v: uint32) = p.Sc <- (p.Sc &&& ~~~0x1E0u) ||| (v <<< 5)
    member p.Has(bit: uint32) = p.Sc &&& bit <> 0u

type XhciStats =
    { mutable Commands: int64
      mutable Transfers: int64
      mutable Events: int64
      mutable Irqs: int64
      mutable Iso: int64
      mutable IsoLost: int64
      mutable Xruns: int64
      mutable Stalls: int64
      mutable Bytes: int64 }

type XhciController(host: IXhciHost, clock: IDeviceClock, opts: XhciOptions, log: string -> unit) =
    let maxSlots = 64
    let scratchpads = 4
    let nports = opts.Usb3Ports + opts.Usb2Ports
    let ctxSize = if opts.Csz64 then 64 else 32
    let uframeNs = 125_000L
    let stats = { Commands = 0L; Transfers = 0L; Events = 0L; Irqs = 0L; Iso = 0L; IsoLost = 0L; Xruns = 0L; Stalls = 0L; Bytes = 0L }
    let mutable lint = 0
    let lintMsg (m: string) =
        lint <- lint + 1
        if lint <= 100 then log ("HWLINT xhci: " + m)
    let trace (m: unit -> string) = if opts.Trace then log (m ())
    let hex (v: uint64) = "0x" + v.ToString "x"

    // ---- registers
    let mutable cmd = 0u
    let mutable sts = STS_HCH
    let mutable dnctrl = 0u
    let mutable crcr = 0UL
    let mutable crDeq = 0UL
    let mutable crCcs = 0u
    let mutable crr = false
    let mutable dcbaap = 0UL
    let mutable config = 0u
    let mutable legsup = 0x00010000u    // BIOS owns the controller at power-on
    let mutable legctl = 0u
    let mutable intxLevel = false
    let mutable savedRings : (unit -> unit) option = None
    let intrs = Array.init opts.Intrs Interrupter
    let slots : Slot[] = Array.zeroCreate (maxSlots + 1)
    let ports = Array.init nports (fun i -> Port(i + 1, i < opts.Usb3Ports))

    let running () = cmd &&& CMD_RS <> 0u && sts &&& (STS_HSE ||| STS_HCH) = 0u
    let nowUf () = clock.NowNs() / uframeNs

    // ---- guest memory
    let hostError (what: string) (addr: uint64) =
        if sts &&& STS_HSE = 0u then
            log ("host system error: " + what + " at " + hex addr)
            sts <- sts ||| STS_HSE ||| STS_HCH
            cmd <- cmd &&& ~~~CMD_RS
    let read (addr: uint64) (len: int) : byte[] =
        let b = Array.zeroCreate<byte> len
        if len > 0 && not (host.DmaRead(addr, b, 0, len)) then hostError "read" addr
        b
    let write (addr: uint64) (b: byte[]) (off: int) (len: int) =
        if len > 0 && not (host.DmaWrite(addr, b, off, len)) then hostError "write" addr
    let write32 (addr: uint64) (v: uint32) = write addr (BitConverter.GetBytes v) 0 4

    // ---- interrupts (4.17)
    let irqTimers = Array.zeroCreate<DeviceTimer> opts.Intrs
    let deliver (ir: Interrupter) =
        // the message or line follows IP & IE & INTE
        if ir.Ip && ir.Ie && cmd &&& CMD_INTE <> 0u && host.MsgIrqEnabled() then
            ir.Ip <- false                      // auto-cleared by the message write
            stats.Irqs <- stats.Irqs + 1L
            host.IrqRaise ir.Index
    let updateLine () =
        let level =
            not (host.MsgIrqEnabled()) && cmd &&& CMD_INTE <> 0u && intrs |> Array.exists (fun i -> i.Ip && i.Ie)
        if level <> intxLevel then
            intxLevel <- level
            if level then stats.Irqs <- stats.Irqs + 1L
            host.IrqSetLevel level
    let evalIrq (ir: Interrupter) =
        if ir.Ipe && not ir.Ehb && not ir.Ip then
            let now = clock.NowNs()
            if now < ir.NextNs then irqTimers.[ir.Index].ArmNoLaterThan ir.NextNs
            else
                // IPE stays set until the ring is empty: software may clear EHB with
                // events left over and must hear about them again (4.17.2)
                ir.Ip <- true
                trace (fun () -> "irq at " + string now)
                ir.Ehb <- true
                ir.NextNs <- now + int64 (ir.Imod &&& 0xFFFFu) * 250L
                sts <- sts ||| STS_EINT
        deliver ir
        updateLine ()
    do for i in 0 .. opts.Intrs - 1 do irqTimers.[i] <- DeviceTimer(clock, fun () -> evalIrq intrs.[i])

    // ---- event rings (4.9.4)
    let startRing (ir: Interrupter) =
        if ir.Segs.Length = 0 && ir.ErstSz > 0 && ir.ErstBa <> 0UL then
            let t = read ir.ErstBa (ir.ErstSz * 16)
            ir.Segs <- [| for i in 0 .. ir.ErstSz - 1 -> struct (u64 t (i * 16) &&& ~~~0x3FUL, int (u16 t (i * 16 + 8))) |]
            for struct (_, n) in ir.Segs do
                if n < 16 || n > 4096 then lintMsg ("event ring segment of " + string n + " TRBs")
            if ir.Segs |> Array.exists (fun (struct (_, n)) -> n = 0) then ir.Segs <- [||]
    let slotAddr (ir: Interrupter) seg idx = let struct (b, _) = ir.Segs.[seg] in b + uint64 (idx * 16)
    let advance (ir: Interrupter) (struct (seg, idx)) =
        let struct (_, n) = ir.Segs.[seg]
        if idx + 1 < n then struct (seg, idx + 1) else struct ((seg + 1) % ir.Segs.Length, 0)
    /// Event slots left before the ring is full, counted up to 2.
    let room (ir: Interrupter) =
        let a1 = advance ir (struct (ir.Seg, ir.Idx))
        let struct (s1, i1) = a1
        if slotAddr ir s1 i1 = ir.Deq then 0
        else
            let struct (s2, i2) = advance ir a1
            if slotAddr ir s2 i2 = ir.Deq then 1 else 2
    let store (ir: Interrupter) (param: uint64) (status: uint32) (ctrl: uint32) =
        let b = Array.zeroCreate<byte> 16
        put64 b 0 param
        put32 b 8 status
        put32 b 12 ((ctrl &&& ~~~1u) ||| ir.Pcs)
        write (slotAddr ir ir.Seg ir.Idx) b 0 16
        let struct (s, i) = advance ir (struct (ir.Seg, ir.Idx))
        if s = 0 && i = 0 then ir.Pcs <- ir.Pcs ^^^ 1u
        ir.Seg <- s
        ir.Idx <- i
        stats.Events <- stats.Events + 1L
    let flushBacklog (ir: Interrupter) =
        while ir.Backlog.Count > 0 && ir.Segs.Length > 0 && room ir > 0 do
            let struct (p, s, c) = ir.Backlog.Dequeue()
            store ir p s c
            ir.Ipe <- true
        if ir.Backlog.Count = 0 then ir.FullReported <- false
    let event (target: int) (param: uint64) (status: uint32) (ctrl: uint32) (bei: bool) =
        if sts &&& STS_HSE = 0u then
            let ir = if target < intrs.Length then intrs.[target] else (lintMsg ("interrupter target " + string target); intrs.[0])
            startRing ir
            if ir.Segs.Length = 0 then lintMsg ("event for interrupter " + string ir.Index + ", which has no event ring")
            else
                if ir.Backlog.Count = 0 && room ir = 2 then store ir param status ctrl
                else
                    ir.Backlog.Enqueue(struct (param, status, ctrl))
                    // the last free slot tells software why events stop (4.9.4)
                    if not ir.FullReported && room ir = 1 then
                        ir.FullReported <- true
                        log ("event ring " + string ir.Index + " full")
                        store ir 0UL (uint32 CC_ER_FULL <<< 24) (uint32 EV_HC <<< 10)
                if not bei then
                    ir.Ipe <- true
                    evalIrq ir
    let commandEvent (trb: uint64) (cc: int) (slot: int) =
        event 0 trb (uint32 cc <<< 24) ((uint32 EV_COMMAND <<< 10) ||| (uint32 slot <<< 24)) false
    let transferEvent (t: Trb) (slot: int) (dci: int) (cc: int) (len: int) =
        let ed = if t.Type = TRB_EVDATA then 4u else 0u
        event t.Intr (if ed <> 0u then t.Param else t.Addr) ((uint32 cc <<< 24) ||| (uint32 len &&& 0xFFFFFFu))
              ((uint32 EV_TRANSFER <<< 10) ||| ed ||| (uint32 dci <<< 16) ||| (uint32 slot <<< 24)) (t.Has TRB_BEI)

    // ---- root ports (4.19)
    let portEvent (p: Port) =
        sts <- sts ||| STS_PCD
        if running () then
            event 0 (uint64 p.Number <<< 24) (uint32 CC_SUCCESS <<< 24) (uint32 EV_PORT <<< 10) false
    /// Set change bits; an event only when none was set before (4.19.2).
    let change (p: Port) (bits: uint32) =
        let before = p.Sc &&& PORT_CHANGES
        p.Sc <- p.Sc ||| bits
        if before = 0u then portEvent p
    let link (p: Port) =    // SuperSpeed link training ends in U0 without software (4.19.1.2)
        p.Sc <- p.Sc ||| PORT_PED
        p.SetPls PLS_U0
    let connect (p: Port) =
        if p.Plugged && p.Has PORT_PP && not (p.Has PORT_CCS) then
            p.Sc <- p.Sc ||| PORT_CCS
            let sp = if p.Usb3 then 3 elif p.Device.Speedmask &&& 4 <> 0 then 2 else 1
            p.Speed <- (match sp with 3 -> 4u | 2 -> 3u | _ -> 1u)
            p.Device.Attached sp
            if p.Usb3 then link p else p.SetPls PLS_POLLING
            change p PORT_CSC

    // ---- transfers
    let epOf (slot: int) (dci: int) = if slot < 1 || slot > maxSlots || isNull slots.[slot] then null else slots.[slot].Eps.[dci]
    let outCtx (slot: int) = u64 (read (dcbaap + uint64 (slot * 8)) 8) 0 &&& ~~~0x3FUL
    let epCtx (slot: int) (dci: int) = outCtx slot + uint64 (dci * ctxSize)
    let setEpState (s: Slot) (ep: Endpoint) (state: int) =
        ep.State <- state
        let a = epCtx s.Id ep.Dci
        write32 a ((u32 (read a 4) 0 &&& ~~~7u) ||| uint32 state)
        // TR Dequeue Pointer is only valid while not running (4.8.3)
        if state <> EP_RUNNING && state <> EP_DISABLED then
            write (a + 8UL) (BitConverter.GetBytes(ep.Deq ||| uint64 ep.Ccs)) 0 8
    let quiesce (ep: Endpoint) =
        ep.Timer.Cancel()
        ep.Pending <- false
        ep.NextUf <- -1L
    let dropEp (s: Slot) (dci: int) =
        if not (isNull s.Eps.[dci]) then
            quiesce s.Eps.[dci]
            s.Eps.[dci] <- null
    /// The device a slot talks to, if its port is enabled and not suspended.
    let deviceOf (s: Slot) : IUsbModel voption =
        if s.Port = 0 then ValueNone
        else
            let p = ports.[s.Port - 1]
            if p.Has PORT_CCS && p.Has PORT_PED && p.Pls = PLS_U0 then ValueSome p.Device else ValueNone

    /// The next complete TD, or None when software still owns part of it.
    let fetchTd (ep: Endpoint) : Td option =
        let rec go ptr ccs acc n links =
            if n > 4096 || links > 4096 then
                lintMsg ("endless TD at " + hex ep.Deq)
                None
            else
                let b = read ptr 16
                let t = { Addr = ptr; Param = u64 b 0; Status = u32 b 8; Ctrl = u32 b 12 }
                if t.Ctrl &&& TRB_C <> ccs || sts &&& STS_HSE <> 0u then None
                elif t.Type = TRB_LINK then
                    let ccs' = if t.Has TRB_TC then ccs ^^^ 1u else ccs
                    // an idle ring moves past the link, so the next look starts there
                    if List.isEmpty acc then
                        ep.Deq <- t.Param &&& ~~~0xFUL
                        ep.Ccs <- ccs'
                    go (t.Param &&& ~~~0xFUL) ccs' acc n (links + 1)
                else
                    let acc = t :: acc
                    let fin =
                        if t.Has TRB_CH then false
                        elif ep.Type <> 4 then true
                        else
                            // setup, data and status stage form one control transfer
                            let first = (List.last acc).Type
                            first <> TRB_SETUP || acc |> List.exists (fun x -> x.Type = TRB_STATUS)
                    if fin then Some { Trbs = List.rev acc; NextDeq = ptr + 16UL; NextCcs = ccs }
                    else go (ptr + 16UL) ccs acc (n + 1) links
        go ep.Deq ep.Ccs [] 0 0

    let isData (t: Trb) = t.Type = TRB_NORMAL || t.Type = TRB_ISOCH || t.Type = TRB_DATA
    let gather (trbs: Trb list) (buf: byte[]) =
        let mutable o = 0
        for t in trbs do
            if isData t && t.Len > 0 then
                if t.Has TRB_IDT then Buffer.BlockCopy(BitConverter.GetBytes t.Param, 0, buf, o, min 8 t.Len)
                elif not (host.DmaRead(t.Param, buf, o, t.Len)) then hostError "data read" t.Param
                o <- o + t.Len
    let scatter (trbs: Trb list) (buf: byte[]) (count: int) =
        let mutable o = 0
        for t in trbs do
            let n = min t.Len (count - o)
            if isData t && n > 0 then
                write t.Param buf o n
                o <- o + n

    /// Events of a data-stage or data TD of which `actual` bytes moved, ending
    /// with `cc` (4.10.1).  On an error returns the TRB it is charged to.
    /// Once a short packet has been reported, the rest of the TD is silent
    /// (Event Data TRBs excepted).
    let retire (s: Slot) (ep: Endpoint) (trbs: Trb list) (actual: int) (cc: int) : Trb voption =
        let mutable left = actual
        let mutable edtla = 0
        let mutable short = false
        let mutable reported = false
        let mutable failed = ValueNone
        let lastData = trbs |> List.filter isData |> List.tryLast
        for t in trbs do
            if failed.IsNone then
                if isData t then
                    let n = min left t.Len
                    left <- left - n
                    edtla <- edtla + n
                    let residue = t.Len - n
                    if cc <> CC_SUCCESS && (residue > 0 || t.Addr = lastData.Value.Addr) then
                        transferEvent t s.Id ep.Dci cc residue
                        failed <- ValueSome t
                    else
                        if residue > 0 then short <- true
                        if not reported && (t.Has TRB_IOC || (short && t.Has TRB_ISP)) then
                            transferEvent t s.Id ep.Dci (if short then CC_SHORT else CC_SUCCESS) residue
                            reported <- short
                elif t.Type = TRB_EVDATA then
                    if t.Has TRB_IOC then transferEvent t s.Id ep.Dci (if short then CC_SHORT else CC_SUCCESS) edtla
                    edtla <- 0
                elif t.Has TRB_IOC then transferEvent t s.Id ep.Dci CC_SUCCESS 0
        failed

    let ccOf rc =
        match rc with
        | -1 -> stats.Stalls <- stats.Stalls + 1L; CC_STALL
        | -3 -> CC_BABBLE
        | _ -> CC_TRANSACTION
    let accept (ep: Endpoint) (td: Td) =
        ep.Deq <- td.NextDeq
        ep.Ccs <- td.NextCcs
        ep.Pending <- false
        stats.Transfers <- stats.Transfers + 1L
    /// 4.8.3: the endpoint halts with its dequeue pointer on the failing TRB.
    let halt (s: Slot) (ep: Endpoint) (at: Trb) =
        ep.Deq <- at.Addr
        ep.Ccs <- at.Ctrl &&& 1u
        ep.Pending <- false
        setEpState s ep EP_HALTED

    let runControl (s: Slot) (ep: Endpoint) (td: Td) =
        let setup = List.head td.Trbs
        let status = td.Trbs |> List.find (fun t -> t.Type = TRB_STATUS)
        let data = td.Trbs |> List.skip 1 |> List.takeWhile (fun t -> t.Type <> TRB_STATUS)
        let after = td.Trbs |> List.skipWhile (fun t -> t.Type <> TRB_STATUS)
        if not (setup.Has TRB_IDT) || setup.Len <> 8 then lintMsg "Setup Stage TRB without IDT or not 8 bytes long"
        let pkt = BitConverter.GetBytes setup.Param
        let wLength = int (u16 pkt 6)
        let dirIn = pkt.[0] &&& 0x80uy <> 0uy
        let total = data |> List.sumBy (fun t -> if isData t then t.Len else 0)
        if total > wLength then lintMsg ("data stage of " + string total + " bytes for wLength " + string wLength)
        if pkt.[0] = 0uy && pkt.[1] = 5uy then lintMsg "SET_ADDRESS on EP0 (the xHC sends it: Address Device)"
        let buf = Array.zeroCreate<byte> (max wLength total)
        if not dirIn then gather data buf
        let rc =
            match deviceOf s with
            | ValueSome d -> d.Control(pkt, buf, wLength)
            | ValueNone -> -4
        if setup.Has TRB_IOC then transferEvent setup s.Id ep.Dci CC_SUCCESS 0
        if rc < 0 then
            // an IN request fails in its data stage, the others in the status stage
            let at = match data |> List.tryFind isData with Some t when dirIn -> t | _ -> status
            let cc = ccOf rc
            transferEvent at s.Id ep.Dci cc (if isData at then at.Len else 0)
            halt s ep at
        else
            let actual = if dirIn then min rc total else total
            if dirIn then scatter data buf actual
            stats.Bytes <- stats.Bytes + int64 actual
            accept ep td
            retire s ep data actual CC_SUCCESS |> ignore
            for t in after do
                if t.Has TRB_IOC then transferEvent t s.Id ep.Dci CC_SUCCESS 0

    /// One bulk, interrupt or iso TD.  false = NAK, the TD stays queued.
    let runData (s: Slot) (ep: Endpoint) (td: Td) : bool =
        let total = td.Trbs |> List.sumBy (fun t -> if isData t then t.Len else 0)
        let buf = Array.zeroCreate<byte> (max total 1)
        let limit = if ep.IsIso then min total ep.EsitPayload else total
        if limit < total then lintMsg ("iso TD of " + string total + " bytes, ESIT payload " + string ep.EsitPayload)
        if not ep.IsIn then gather td.Trbs buf
        let rc =
            match deviceOf s with
            | ValueSome d when ep.IsIn -> d.DataIn(ep.Address, buf, limit)
            | ValueSome d -> d.DataOut(ep.Address, buf, limit)
            | ValueNone -> -4
        if rc = UsbRc.NAK && not ep.IsIso then false
        else
            let actual = if rc < 0 then 0 elif ep.IsIn then min rc limit else total
            if ep.IsIn then scatter td.Trbs buf actual
            stats.Bytes <- stats.Bytes + int64 actual
            let cc =
                if rc >= 0 then CC_SUCCESS
                elif ep.IsIso then CC_TRANSACTION       // iso has no handshake, so no STALL
                else ccOf rc
            accept ep td
            match retire s ep td.Trbs actual cc with
            | ValueSome t when not ep.IsIso -> halt s ep t
            | _ -> ()
            true

    let wellFormed (ep: Endpoint) (td: Td) =
        let first = (List.head td.Trbs).Type
        first = TRB_NOOP ||
        (match ep.Type with
         | 4 -> first = TRB_SETUP && td.Trbs |> List.exists (fun t -> t.Type = TRB_STATUS)
         | 1 | 5 -> first = TRB_ISOCH
         | _ -> first = TRB_NORMAL || first = TRB_EVDATA)
    /// Common handling of No Op TDs and TRB errors; true when consumed.
    let special (s: Slot) (ep: Endpoint) (td: Td) =
        let t = List.head td.Trbs
        if not (wellFormed ep td) then
            lintMsg ("TRB type " + string t.Type + " at " + hex t.Addr + " on a type " + string ep.Type + " endpoint")
            transferEvent t s.Id ep.Dci CC_TRB 0
            ep.Deq <- t.Addr
            ep.Ccs <- t.Ctrl &&& 1u
            setEpState s ep EP_ERROR
            true
        elif t.Type = TRB_NOOP then
            accept ep td
            for t in td.Trbs do if t.Has TRB_IOC then transferEvent t s.Id ep.Dci CC_SUCCESS 0
            true
        else false

    /// Control, bulk and interrupt endpoints: run TDs until the ring is empty,
    /// the device NAKs, or an interrupt endpoint has used up its interval.
    let runRing (s: Slot) (ep: Endpoint) =
        let mutable go = true
        let mutable budget = 512
        while go && ep.State = EP_RUNNING && running () do
            if ep.IsInterrupt && nowUf () < ep.NextUf then
                ep.Timer.ArmNoLaterThan(ep.NextUf * uframeNs)
                go <- false
            elif budget = 0 then
                ep.Timer.ArmNoLaterThan(clock.NowNs() + uframeNs)
                go <- false
            else
                budget <- budget - 1
                match fetchTd ep with
                | None -> go <- false
                | Some td when special s ep td -> ()
                | Some td when ep.Type = 4 -> runControl s ep td
                | Some td ->
                    if runData s ep td then
                        if ep.IsInterrupt then ep.NextUf <- nowUf () + ep.Esit
                    else
                        ep.Pending <- true
                        go <- false

    // ---- isochronous scheduling (4.11.2.5)
    let isoTarget (ep: Endpoint) (td: Td) : int64 voption =
        let now = nowUf ()
        let earliest =
            if ep.NextUf >= 0L then ep.NextUf
            else (now + ep.Esit) / ep.Esit * ep.Esit        // the next ESIT boundary
        let t = List.head td.Trbs
        if t.Has TRB_SIA then ValueSome earliest
        else
            let frame = int64 ((t.Ctrl >>> 20) &&& 0x7FFu)
            let cur = now >>> 3
            let d = (frame - cur) &&& 0x7FFL
            let start = (cur + (if d >= 1024L then d - 2048L else d)) * 8L
            if start + 8L <= earliest then ValueNone        // its frame has passed
            else ValueSome(max start earliest)
    /// Arm the timer for the TD at the head of the ring.
    let rec isoPlan (s: Slot) (ep: Endpoint) =
        if ep.State = EP_RUNNING && running () then
            match fetchTd ep with
            | None -> if ep.NextUf >= 0L then ep.Timer.ArmAt(ep.NextUf * uframeNs)
            | Some td when special s ep td -> isoPlan s ep
            | Some td ->
                match isoTarget ep td with
                | ValueSome t ->
                    ep.NextUf <- t
                    ep.Timer.ArmAt(t * uframeNs)
                | ValueNone ->
                    accept ep td
                    stats.IsoLost <- stats.IsoLost + 1L
                    let last = List.last td.Trbs
                    transferEvent { last with Ctrl = last.Ctrl &&& ~~~TRB_BEI } s.Id ep.Dci CC_MISSED 0
                    isoPlan s ep
    /// Endpoints (slot, DCI mask) a Configure Endpoint now executing will drop.
    let mutable dropping = struct (0, 0u)
    let isDropping (s: Slot) (ep: Endpoint) =
        let struct (slot, mask) = dropping
        slot = s.Id && mask &&& (1u <<< ep.Dci) <> 0u
    let isoService (s: Slot) (ep: Endpoint) =
        if ep.State = EP_RUNNING && running () then
            match fetchTd ep with
            | None ->
                // the ring ran dry: one underrun/overrun event, then idle until the doorbell
                ep.NextUf <- -1L
                if not (isDropping s ep) then
                    stats.Xruns <- stats.Xruns + 1L
                    trace (fun () -> "xrun slot " + string s.Id + " ep " + string ep.Dci + " at " + string (clock.NowNs()) + " event " + hex (slotAddr intrs.[0] intrs.[0].Seg intrs.[0].Idx))
                    event 0 0UL (uint32 (if ep.IsIn then CC_OVERRUN else CC_UNDERRUN) <<< 24)
                          ((uint32 EV_TRANSFER <<< 10) ||| (uint32 ep.Dci <<< 16) ||| (uint32 s.Id <<< 24)) false
            | Some td when special s ep td -> isoPlan s ep
            | Some td ->
                stats.Iso <- stats.Iso + 1L
                runData s ep td |> ignore
                ep.NextUf <- ep.NextUf + ep.Esit
                isoPlan s ep

    let kick (s: Slot) (ep: Endpoint) =
        if ep.IsIso then (if not ep.Timer.Armed then isoPlan s ep) else runRing s ep
    let makeEp (s: Slot) (dci: int) (c: byte[]) (o: int) =
        let d0, d1, d4 = u32 c o, u32 c (o + 4), u32 c (o + 16)
        let ep = Endpoint dci
        ep.Type <- int (d1 >>> 3) &&& 7
        ep.Esit <- 1L <<< min 15 (int (d0 >>> 16) &&& 0xff)
        let mps, burst, mult = int (d1 >>> 16), int (d1 >>> 8) &&& 0xff, int (d0 >>> 8) &&& 3
        // Max ESIT Payload is the driver's reservation, the packet limits the wire's
        ep.EsitPayload <- max (int (d4 >>> 16)) (mps * (burst + 1) * (mult + 1))
        let deq = u64 c (o + 8)
        ep.Deq <- deq &&& ~~~0xFUL
        ep.Ccs <- uint32 deq &&& 1u
        ep.Timer <- DeviceTimer(clock, fun () -> if ep.IsIso then isoService s ep else runRing s ep)
        ep
    let epValid (dci: int) (c: byte[]) (o: int) =
        let typ = int (u32 c (o + 4) >>> 3) &&& 7
        typ <> 0 && u32 c (o + 4) >>> 16 <> 0u && (u32 c o >>> 10) &&& 0x1Fu = 0u &&
        (if dci = 1 then typ = 4 else typ = 4 || (typ >= 5) = (dci &&& 1 = 1))

    // ---- commands (4.6)
    let inputCtx (t: Trb) = read (t.Param &&& ~~~0xFUL) (33 * ctxSize)
    /// Rewrite dword 3 (state, address) and the entry count of the output slot context.
    let setSlotState (s: Slot) (state: int) (address: uint32 voption) (entries: uint32 voption) =
        s.State <- state
        let a = outCtx s.Id
        let b = read a 16
        match entries with
        | ValueSome n -> write32 a ((u32 b 0 &&& 0x07FFFFFFu) ||| (n <<< 27))
        | ValueNone -> ()
        let addr = match address with ValueSome v -> v | ValueNone -> u32 b 12 &&& 0xFFu
        write32 (a + 12UL) (addr ||| (uint32 state <<< 27))
    let copyEpCtx (slot: int) (dci: int) (c: byte[]) (o: int) =
        let b = Array.sub c o ctxSize
        put32 b 0 ((u32 b 0 &&& ~~~7u) ||| uint32 EP_RUNNING)
        write (epCtx slot dci) b 0 ctxSize

    let enableSlot () =
        match seq { 1 .. min maxSlots (int (config &&& 0xFFu)) } |> Seq.tryFind (fun i -> isNull slots.[i]) with
        | Some i ->
            slots.[i] <- Slot i
            struct (CC_SUCCESS, i)
        | None -> struct (CC_NO_SLOTS, 0)
    let addressDevice (s: Slot) (t: Trb) =
        let bsr = t.Has 0x200u
        let c = inputCtx t
        let slotCtx, ep0 = ctxSize, 2 * ctxSize
        let port = int (u32 c (slotCtx + 4) >>> 16) &&& 0xff
        let okState = if bsr then s.State = SLOT_ENABLED else s.State = SLOT_ENABLED || s.State = SLOT_DEFAULT
        if not okState then CC_CTX_STATE
        elif u32 c 4 &&& 3u <> 3u || port < 1 || port > nports || not (epValid 1 c ep0) then
            lintMsg "Address Device: bad input context"
            CC_PARAMETER
        elif outCtx s.Id = 0UL then
            lintMsg "Address Device without an output context in the DCBAA"
            CC_PARAMETER
        elif u32 c slotCtx &&& 0xFFFFFu <> 0u then CC_TRANSACTION   // route string: there are no hubs
        else
            s.Port <- port
            let rc =
                match deviceOf s with
                | ValueNone -> -4
                | ValueSome _ when bsr -> 0
                | ValueSome d -> d.Control([| 0uy; 5uy; byte s.Id; 0uy; 0uy; 0uy; 0uy; 0uy |], Array.zeroCreate 1, 0)
            if rc < 0 then ccOf rc
            else
                write (outCtx s.Id) c slotCtx ctxSize
                copyEpCtx s.Id 1 c ep0
                dropEp s 1
                s.Eps.[1] <- makeEp s 1 c ep0
                s.Eps.[1].State <- EP_RUNNING
                if bsr then setSlotState s SLOT_DEFAULT (ValueSome 0u) ValueNone
                else setSlotState s SLOT_ADDRESSED (ValueSome(uint32 s.Id)) ValueNone
                CC_SUCCESS
    let clearEpCtx (s: Slot) (dci: int) =
        dropEp s dci
        let a = epCtx s.Id dci
        write32 a (u32 (read a 4) 0 &&& ~~~7u)
    let configureEp (s: Slot) (t: Trb) =
        if s.State <> SLOT_ADDRESSED && s.State <> SLOT_CONFIGURED then CC_CTX_STATE
        elif t.Has 0x200u then      // Deconfigure
            for dci in 2 .. 31 do if not (isNull s.Eps.[dci]) then clearEpCtx s dci
            setSlotState s SLOT_ADDRESSED ValueNone (ValueSome 1u)
            CC_SUCCESS
        else
            let c = inputCtx t
            let drop, add = u32 c 0, u32 c 4
            let bad =
                drop &&& 3u <> 0u || add &&& 2u <> 0u
                || seq { 2 .. 31 } |> Seq.exists (fun d -> add &&& (1u <<< d) <> 0u && not (epValid d c ((d + 1) * ctxSize)))
            if bad then
                lintMsg ("Configure Endpoint: bad input context, drop " + hex (uint64 drop) + " add " + hex (uint64 add))
                CC_PARAMETER
            else
                for d in 2 .. 31 do
                    let bit = 1u <<< d
                    if drop &&& bit <> 0u && not (isNull s.Eps.[d]) then clearEpCtx s d
                    if add &&& bit <> 0u then
                        if not (isNull s.Eps.[d]) then lintMsg ("Configure Endpoint adds enabled endpoint " + string d)
                        dropEp s d
                        copyEpCtx s.Id d c ((d + 1) * ctxSize)
                        s.Eps.[d] <- makeEp s d c ((d + 1) * ctxSize)
                        s.Eps.[d].State <- EP_RUNNING
                let last = seq { 31 .. -1 .. 1 } |> Seq.find (fun d -> d = 1 || not (isNull s.Eps.[d]))
                setSlotState s (if last > 1 then SLOT_CONFIGURED else SLOT_ADDRESSED) ValueNone (ValueSome(uint32 last))
                CC_SUCCESS
    let evaluateCtx (s: Slot) (t: Trb) =
        if s.State = SLOT_ENABLED then CC_CTX_STATE
        else
            let c = inputCtx t
            let add = u32 c 4
            let o = outCtx s.Id
            if add &&& 1u <> 0u then        // Max Exit Latency, Interrupter Target
                let i1, i2 = u32 c (ctxSize + 4), u32 c (ctxSize + 8)
                let b = read o 16
                write32 (o + 4UL) ((u32 b 4 &&& 0xFFFF0000u) ||| (i1 &&& 0xFFFFu))
                write32 (o + 8UL) ((u32 b 8 &&& 0x003FFFFFu) ||| (i2 &&& 0xFFC00000u))
            if add &&& 2u <> 0u then        // EP0 Max Packet Size
                let a = epCtx s.Id 1 + 4UL
                write32 a ((u32 (read a 4) 0 &&& 0xFFFFu) ||| (u32 c (2 * ctxSize + 4) &&& 0xFFFF0000u))
            CC_SUCCESS
    let withEp (t: Trb) (f: Slot -> Endpoint -> int) =
        let slot, dci = int (t.Ctrl >>> 24), int (t.Ctrl >>> 16) &&& 0x1f
        if slot < 1 || slot > maxSlots || isNull slots.[slot] then CC_SLOT_DISABLED
        elif isNull slots.[slot].Eps.[dci] then CC_EP_DISABLED
        else f slots.[slot] slots.[slot].Eps.[dci]
    let stopEp (s: Slot) (ep: Endpoint) =
        if ep.State <> EP_RUNNING then CC_CTX_STATE
        else
            // a TD in progress is reported before the command completes (4.6.9)
            if ep.Pending then
                match fetchTd ep with
                | Some td ->
                    let t = td.Trbs |> List.find (fun t -> isData t || t.Type = TRB_EVDATA)
                    transferEvent { t with Ctrl = t.Ctrl &&& ~~~TRB_BEI } s.Id ep.Dci CC_STOPPED t.Len
                | None -> ()
            quiesce ep
            setEpState s ep EP_STOPPED
            CC_SUCCESS
    let setDeq (t: Trb) (s: Slot) (ep: Endpoint) =
        if ep.State <> EP_STOPPED && ep.State <> EP_ERROR then CC_CTX_STATE
        else
            ep.Deq <- t.Param &&& ~~~0xFUL
            ep.Ccs <- uint32 t.Param &&& 1u
            ep.NextUf <- -1L
            setEpState s ep EP_STOPPED
            CC_SUCCESS
    let resetDevice (s: Slot) =
        if s.State < SLOT_ADDRESSED then CC_CTX_STATE
        else
            for d in 2 .. 31 do if not (isNull s.Eps.[d]) then clearEpCtx s d
            setSlotState s SLOT_DEFAULT (ValueSome 0u) (ValueSome 1u)
            CC_SUCCESS
    let freeSlot (s: Slot) =
        for d in 1 .. 31 do dropEp s d
        slots.[s.Id] <- null

    let runCommand (t: Trb) : struct (int * int) =
        let slot = int (t.Ctrl >>> 24)
        let withSlot f =
            if slot < 1 || slot > maxSlots || isNull slots.[slot] then CC_SLOT_DISABLED else f slots.[slot]
        let cc =
            match t.Type with
            | x when x = CR_DISABLE_SLOT ->
                withSlot (fun s ->
                    if s.State <> SLOT_ENABLED then setSlotState s 0 (ValueSome 0u) ValueNone
                    freeSlot s
                    CC_SUCCESS)
            | x when x = CR_ADDRESS -> withSlot (fun s -> addressDevice s t)
            | x when x = CR_CONFIG_EP -> withSlot (fun s -> configureEp s t)
            | x when x = CR_EVAL_CTX -> withSlot (fun s -> evaluateCtx s t)
            | x when x = CR_RESET_EP ->
                withEp t (fun s ep ->
                    if ep.State <> EP_HALTED then CC_CTX_STATE
                    else
                        quiesce ep
                        setEpState s ep EP_STOPPED
                        CC_SUCCESS)
            | x when x = CR_STOP_EP -> withEp t stopEp
            | x when x = CR_SET_DEQ -> withEp t (setDeq t)
            | x when x = CR_RESET_DEV -> withSlot resetDevice
            | x when x = CR_NOOP || x = CR_FORCE_HEADER -> CC_SUCCESS
            | x when x = CR_ENABLE_SLOT -> CC_SUCCESS
            | x ->
                log ("command type " + string x + " not supported")
                CC_TRB
        if t.Type = CR_ENABLE_SLOT then enableSlot ()
        else struct (cc, (if t.Type = CR_NOOP then 0 else slot))

    /// Commands take time (4.6): a zero-time Configure Endpoint would disable an
    /// endpoint in memory while its last events still wait for the interrupt
    /// moderation interval, and Linux checks the context for every event.
    let commandNs = 50_000L
    let mutable cmdTimer : DeviceTimer = Unchecked.defaultof<_>
    /// The next command software has queued; follows link TRBs.
    let rec nextCommand (links: int) =
        let b = read crDeq 16
        let t = { Addr = crDeq; Param = u64 b 0; Status = u32 b 8; Ctrl = u32 b 12 }
        if sts &&& STS_HSE <> 0u || t.Ctrl &&& TRB_C <> crCcs then None
        elif t.Type <> TRB_LINK then Some t
        elif links > 256 then
            lintMsg "command ring is a loop of link TRBs"
            None
        else
            crDeq <- t.Param &&& ~~~0xFUL
            if t.Has TRB_TC then crCcs <- crCcs ^^^ 1u
            nextCommand (links + 1)
    let startCommand () =
        if not cmdTimer.Armed then
            match nextCommand 0 with
            | None -> ()
            | Some t ->
                // from here on the endpoints it drops raise no new xrun events
                dropping <-
                    if t.Type <> CR_CONFIG_EP then struct (0, 0u)
                    elif t.Has 0x200u then struct (int (t.Ctrl >>> 24), ~~~3u)
                    else struct (int (t.Ctrl >>> 24), u32 (read (t.Param &&& ~~~0xFUL) 4) 0)
                trace (fun () -> "command " + string t.Type + " starts at " + string (clock.NowNs()))
                cmdTimer.ArmAt(clock.NowNs() + commandNs)
    do
        cmdTimer <- DeviceTimer(clock, fun () ->
            if running () && crr then
                match nextCommand 0 with
                | None -> ()
                | Some t ->
                    crDeq <- crDeq + 16UL
                    dropping <- struct (0, 0u)
                    stats.Commands <- stats.Commands + 1L
                    let struct (cc, slot) = runCommand t
                    trace (fun () -> "command " + string t.Type + " slot " + string slot + " ep " + string ((t.Ctrl >>> 16) &&& 0x1Fu) + " -> cc " + string cc + " at " + string (clock.NowNs()))
                    commandEvent t.Addr cc slot
                    startCommand ())
    let commandDoorbell () =
        crr <- true
        startCommand ()

    let doorbell (index: int) (v: uint32) =
        if not (running ()) then lintMsg ("doorbell " + string index + " while the controller is halted")
        elif index = 0 then
            if v &&& 0xFFu <> 0u then lintMsg ("command doorbell with target " + string (v &&& 0xFFu))
            else commandDoorbell ()
        elif index <= maxSlots then
            let dci = int (v &&& 0xFFu)
            let ep = if dci >= 1 && dci <= 31 then epOf index dci else null
            if isNull ep then lintMsg ("doorbell for slot " + string index + " endpoint " + string dci + ", which is not enabled")
            elif ep.State = EP_RUNNING || ep.State = EP_STOPPED then
                if ep.State = EP_STOPPED then setEpState slots.[index] ep EP_RUNNING
                kick slots.[index] ep
            // Halted and Error endpoints ignore the doorbell (4.8.3)

    // ---- devices and cables
    let disconnect (p: Port) =
        if p.Has PORT_CCS then
            p.ResetTimer.Cancel()
            p.Device.Attached -1
            p.Sc <- p.Sc &&& ~~~(PORT_CCS ||| PORT_PED ||| PORT_PR)
            p.SetPls PLS_RXDETECT
            p.Speed <- 0u
            change p PORT_CSC
            // transfers in flight end in transaction errors
            for s in slots do
                if not (isNull s) && s.Port = p.Number then
                    for ep in s.Eps do
                        if not (isNull ep) && ep.Pending then runRing s ep
    let defer (f: unit -> unit) = clock.Schedule(clock.NowNs(), f) |> ignore
    let wake (p: Port) (epAddr: int) =
        let dci = if epAddr &&& 0xf = 0 then 1 else (epAddr &&& 0xf) * 2 + (if epAddr &&& 0x80 <> 0 then 1 else 0)
        // on a suspended or resetting port the TD waits for the link (resumeEps)
        if p.Has PORT_PED && p.Pls = PLS_U0 then
            for s in slots do
                if not (isNull s) && s.Port = p.Number then
                    let ep = s.Eps.[dci]
                    if not (isNull ep) && ep.Pending then runRing s ep
    let usbHost (p: Port) =
        { new IUsbHost with
            member _.Wakeup ep = defer (fun () -> wake p ep)
            member _.SetAttached on =
                defer (fun () ->
                    p.Plugged <- on
                    if on then connect p else disconnect p)
            member _.RemoteWakeup() =
                defer (fun () ->
                    if p.Has PORT_CCS && p.Pls = PLS_U3 then
                        p.SetPls PLS_RESUME
                        change p PORT_PLC) }
    let finishReset (p: Port) (warm: bool) =
        p.Sc <- p.Sc &&& ~~~PORT_PR
        if p.Has PORT_CCS then
            p.Device.PortReset()
            p.Sc <- p.Sc ||| PORT_PED
            p.SetPls PLS_U0
        else p.SetPls PLS_RXDETECT
        change p (if warm then PORT_PRC ||| PORT_WRC else PORT_PRC)
    let portReset (p: Port) (warm: bool) =
        p.Sc <- (p.Sc ||| PORT_PR) &&& ~~~PORT_PED
        // USB 2.0 7.1.7.5: 10 ms of SE0 at least; SuperSpeed resets are quick
        let timer = DeviceTimer(clock, fun () -> finishReset p warm)
        p.ResetTimer.Cancel()
        p.ResetTimer <- timer
        timer.ArmAt(clock.NowNs() + (if p.Usb3 then 1_000_000L else 10_000_000L))
    let powerOnPort (p: Port) =
        p.ResetTimer.Cancel()
        p.Sc <- PORT_PP
        p.Pmsc <- 0u
        p.Speed <- 0u
        p.SetPls PLS_RXDETECT
        connect p
    let resumeEps (p: Port) =
        for s in slots do
            if not (isNull s) && s.Port = p.Number then
                for ep in s.Eps do if not (isNull ep) && ep.State = EP_RUNNING then kick s ep
    let setLink (p: Port) (pls: uint32) =
        match pls with
        | x when x = PLS_U3 && p.Has PORT_PED -> p.SetPls PLS_U3
        | x when x = PLS_RESUME && not p.Usb3 && p.Pls = PLS_U3 -> p.SetPls PLS_RESUME
        | x when x = PLS_U0 && (p.Pls = PLS_U3 || p.Pls = PLS_RESUME) ->
            p.SetPls PLS_U0
            change p PORT_PLC
            resumeEps p
        | x when x = PLS_DISABLED && p.Usb3 ->
            p.Sc <- p.Sc &&& ~~~PORT_PED
            p.SetPls PLS_DISABLED
        | x when x = PLS_RXDETECT && p.Usb3 && p.Pls = PLS_DISABLED ->
            if p.Has PORT_CCS then
                p.Device.PortReset()
                link p
            else p.SetPls PLS_RXDETECT
        | _ -> ()
    let writePortSc (p: Port) (v: uint32) =
        trace (fun () -> "port " + string p.Number + " <- " + hex (uint64 v))
        p.Sc <- p.Sc &&& ~~~(v &&& PORT_CHANGES)
        p.Sc <- (p.Sc &&& ~~~PORT_WAKES) ||| (v &&& PORT_WAKES)
        if v &&& PORT_PP = 0u && p.Has PORT_PP then
            if p.Has PORT_CCS then p.Device.Attached -1
            p.ResetTimer.Cancel()
            p.Sc <- p.Sc &&& PORT_WAKES
            p.Speed <- 0u
            p.SetPls PLS_DISABLED
        elif v &&& PORT_PP <> 0u && not (p.Has PORT_PP) then
            p.Sc <- p.Sc ||| PORT_PP
            p.SetPls PLS_RXDETECT
            connect p
        elif p.Has PORT_PP then
            if v &&& PORT_WPR <> 0u && p.Usb3 then portReset p true
            elif v &&& PORT_PR <> 0u then portReset p false
            elif v &&& PORT_PED <> 0u && p.Has PORT_PED then      // write 1 to disable
                p.Sc <- p.Sc &&& ~~~PORT_PED
                p.SetPls(if p.Usb3 then PLS_DISABLED else PLS_POLLING)
            elif v &&& PORT_LWS <> 0u then setLink p ((v >>> 5) &&& 0xFu)
    let readPortSc (p: Port) = p.Sc ||| (p.Speed <<< 10)
    do
        for p in ports do
            p.ResetTimer <- DeviceTimer(clock, ignore)
            p.SetPls PLS_RXDETECT
            match opts.Devices |> List.tryFind (fun d -> d.Port = p.Number) with
            | Some d ->
                let model, fin = ModelFactory.create d.Cam clock (fun m -> log ("port " + string p.Number + ": " + m)) (usbHost p)
                if model.Speedmask &&& (if p.Usb3 then 8 else 7) = 0 then
                    failwith (model.Name + " has no speed for " + (if p.Usb3 then "USB 3" else "USB 2") + " port " + string p.Number)
                p.Device <- model
                p.Finish <- fin
                p.Plugged <- true
            | None -> ()

    // ---- controller state
    let hcReset () =
        for s in slots do if not (isNull s) then freeSlot s
        for ir in intrs do ir.Reset()
        for t in irqTimers do t.Cancel()
        cmd <- 0u
        sts <- STS_HCH
        dnctrl <- 0u
        crcr <- 0UL
        crr <- false
        cmdTimer.Cancel()
        dcbaap <- 0UL
        config <- 0u
        savedRings <- None
        updateLine ()
        for p in ports do powerOnPort p
    let checkScratchpads () =
        let arr = u64 (read dcbaap 8) 0
        if dcbaap = 0UL || arr = 0UL then lintMsg "Run/Stop set without scratchpad buffers in DCBAA[0]"
        else
            let b = read arr (scratchpads * 8)
            for i in 0 .. scratchpads - 1 do
                let a = u64 b (i * 8)
                if a = 0UL || a &&& 0xFFFUL <> 0UL then lintMsg ("scratchpad buffer " + string i + " at " + hex a)
    let writeCmd (v: uint32) =
        if v &&& CMD_HCRST <> 0u then
            if sts &&& STS_HCH = 0u then lintMsg "HCRST while running"
            log "controller reset"
            hcReset ()
        else
            let old = cmd
            cmd <- v &&& (CMD_RS ||| CMD_INTE ||| CMD_HSEE ||| CMD_EWE)
            if v &&& CMD_CSS <> 0u then
                if old &&& CMD_RS <> 0u then lintMsg "Controller Save State while running"
                sts <- sts &&& ~~~STS_SRE
                let rings = intrs |> Array.map (fun i -> struct (i.Segs, i.Seg, i.Idx, i.Pcs))
                savedRings <-
                    Some(fun () ->
                        for i in 0 .. intrs.Length - 1 do
                            let struct (segs, seg, idx, pcs) = rings.[i]
                            intrs.[i].Segs <- segs
                            intrs.[i].Seg <- seg
                            intrs.[i].Idx <- idx
                            intrs.[i].Pcs <- pcs)
            if v &&& CMD_CRS <> 0u then
                match savedRings with
                | Some restore -> restore ()
                | None -> sts <- sts ||| STS_SRE
            if cmd &&& CMD_RS <> 0u && old &&& CMD_RS = 0u then
                sts <- sts &&& ~~~STS_HCH
                checkScratchpads ()
                log "running"
                for p in ports do if p.Sc &&& PORT_CHANGES <> 0u then portEvent p
                for s in slots do
                    if not (isNull s) then
                        for ep in s.Eps do if not (isNull ep) && ep.State = EP_RUNNING then kick s ep
            elif cmd &&& CMD_RS = 0u && old &&& CMD_RS <> 0u then
                sts <- sts ||| STS_HCH
                crr <- false
                cmdTimer.Cancel()
                for s in slots do
                    if not (isNull s) then
                        for ep in s.Eps do if not (isNull ep) then quiesce ep
                log "halted"
            for ir in intrs do evalIrq ir

    // ---- register file
    let extCaps =
        // legacy support -> USB 3 protocol -> USB 2 protocol
        let proto next major first count = [| 2u ||| (next <<< 8) ||| (major <<< 24); 0x20425355u; uint32 first ||| (uint32 count <<< 8); 0u |]
        Array.concat
            [ [| 0u; 0u; 0u; 0u |]
              proto (if opts.Usb2Ports > 0 then 4u else 0u) 3u 1 opts.Usb3Ports
              proto 0u 2u (opts.Usb3Ports + 1) opts.Usb2Ports ]
    let capReg o =
        match o with
        | 0x00 -> 0x01100000u ||| uint32 CapLength
        | 0x04 -> uint32 maxSlots ||| (uint32 opts.Intrs <<< 8) ||| (uint32 nports <<< 24)
        | 0x08 -> 0x1u ||| (4u <<< 4) ||| (uint32 scratchpads <<< 27)     // IST 1 microframe, ERST max 16
        | 0x10 -> 1u ||| (if opts.Csz64 then 4u else 0u) ||| 8u ||| 0x800u ||| (uint32 (ExtCap / 4) <<< 16) // AC64 CSZ PPC CFC
        | 0x14 -> uint32 DbOff
        | 0x18 -> uint32 RtsOff
        | _ -> 0u
    let lo (v: uint64) = uint32 v
    let hi (v: uint64) = uint32 (v >>> 32)
    let setLo (v: uint64) (x: uint32) = (v &&& 0xFFFFFFFF00000000UL) ||| uint64 x
    let setHi (v: uint64) (x: uint32) = (v &&& 0xFFFFFFFFUL) ||| (uint64 x <<< 32)

    let read32 (off: int) : uint32 =
        if off < CapLength then capReg off
        elif off < PortBase then
            match off - CapLength with
            | 0x00 -> cmd
            | 0x04 -> sts
            | 0x08 -> 1u                            // 4 KiB pages
            | 0x14 -> dnctrl
            | 0x18 -> if crr then 8u else 0u        // the pointer reads as 0
            | 0x30 -> lo dcbaap
            | 0x34 -> hi dcbaap
            | 0x38 -> config
            | _ -> 0u
        elif off < PortBase + nports * 16 then
            let p = ports.[(off - PortBase) / 16]
            match off &&& 0xF with
            | 0 -> readPortSc p
            | 4 -> p.Pmsc
            | _ -> 0u
        elif off = ExtCap then 1u ||| ((if opts.Usb3Ports > 0 then 4u else 8u) <<< 8) ||| legsup
        elif off = ExtCap + 4 then legctl
        elif off >= ExtCap && off < ExtCap + extCaps.Length * 4 then extCaps.[(off - ExtCap) / 4]
        elif off = RtsOff then uint32 (nowUf () &&& 0x3FFFL)
        elif off >= RtsOff + 0x20 && off < RtsOff + 0x20 + opts.Intrs * 32 then
            let ir = intrs.[(off - RtsOff - 0x20) / 32]
            match off &&& 0x1F with
            | 0x00 -> (if ir.Ip then 1u else 0u) ||| (if ir.Ie then 2u else 0u)
            | 0x04 -> ir.Imod
            | 0x08 -> uint32 ir.ErstSz
            | 0x10 -> lo ir.ErstBa
            | 0x14 -> hi ir.ErstBa
            | 0x18 -> lo ir.Deq ||| (if ir.Ehb then 8u else 0u)
            | 0x1C -> hi ir.Deq
            | _ -> 0u
        else 0u

    let writeIntr (ir: Interrupter) (reg: int) (v: uint32) =
        match reg with
        | 0x00 ->
            if v &&& 1u <> 0u then ir.Ip <- false
            ir.Ie <- v &&& 2u <> 0u
            evalIrq ir
        | 0x04 -> ir.Imod <- v &&& 0xFFFFu
        | 0x08 ->
            ir.ErstSz <- min 16 (int (v &&& 0xFFFFu))
            if int (v &&& 0xFFFFu) > 16 then lintMsg "ERSTSZ beyond ERST Max"
        | 0x10 | 0x14 ->
            ir.ErstBa <- if reg = 0x10 then setLo ir.ErstBa (v &&& ~~~0x3Fu) else setHi ir.ErstBa v
            ir.RestartRing()
        | 0x18 ->
            ir.Deq <- setLo ir.Deq (v &&& ~~~0xFu)
            if v &&& 8u <> 0u then ir.Ehb <- false
        | 0x1C -> ir.Deq <- setHi ir.Deq v
        | _ -> ()
        if reg = 0x18 || reg = 0x1C then
            if reg = 0x18 then trace (fun () -> "erdp " + hex ir.Deq + " at " + string (clock.NowNs()))
            if ir.Segs.Length > 0 then
                flushBacklog ir
                // software caught up with every event: nothing left to signal
                if slotAddr ir ir.Seg ir.Idx = ir.Deq then ir.Ipe <- false
            evalIrq ir

    /// Only a write moves the command ring: one that was stopped resumes where it
    /// was, which need not be a 64-byte boundary.
    let setRing (v: uint64) =
        crcr <- v
        crDeq <- v &&& ~~~0x3FUL
        crCcs <- uint32 v &&& 1u
    let write32 (off: int) (v: uint32) =
        if off < CapLength then lintMsg ("write to capability register " + hex (uint64 off))
        elif off < PortBase then
            match off - CapLength with
            | 0x00 -> writeCmd v
            | 0x04 ->
                sts <- sts &&& ~~~(v &&& (STS_HSE ||| STS_EINT ||| STS_PCD ||| STS_SRE))
            | 0x14 -> dnctrl <- v &&& 0xFFFFu
            | 0x18 ->
                if crr then
                    // Command Stop / Abort (4.6.1.2): the command being waited for has not
                    // touched anything yet, so it stays queued and the ring stops before it
                    if v &&& 6u <> 0u then
                        cmdTimer.Cancel()
                        dropping <- struct (0, 0u)
                        crr <- false
                        commandEvent crDeq CC_CMD_STOPPED 0
                else setRing (setLo crcr (v &&& ~~~0x3Eu))
            | 0x1C -> if not crr then setRing (setHi crcr v)
            | 0x30 -> dcbaap <- setLo dcbaap (v &&& ~~~0x3Fu)
            | 0x34 -> dcbaap <- setHi dcbaap v
            | 0x38 ->
                if int (v &&& 0xFFu) > maxSlots then lintMsg ("MaxSlotsEn " + string (v &&& 0xFFu))
                config <- v &&& 0x3FFu
            | _ -> ()
        elif off < PortBase + nports * 16 then
            let p = ports.[(off - PortBase) / 16]
            match off &&& 0xF with
            | 0 -> writePortSc p v
            | 4 -> p.Pmsc <- v
            | _ -> ()
        elif off = ExtCap then
            // the firmware lets go as soon as the OS asks (7.1.1)
            let os = v &&& 0x01000000u
            legsup <- if os <> 0u then os else v &&& 0x00010000u
        elif off = ExtCap + 4 then legctl <- v &&& 0xE011u
        elif off >= RtsOff + 0x20 && off < RtsOff + 0x20 + opts.Intrs * 32 then
            writeIntr intrs.[(off - RtsOff - 0x20) / 32] (off &&& 0x1F) v
        elif off >= DbOff && off <= DbOff + maxSlots * 4 then doorbell ((off - DbOff) / 4) v

    // ---- PCI config space the model serves (0x40..): PM, SBRN/FLADJ
    let cfg : byte[] =
        let b = Array.zeroCreate 256
        b.[CfgPm] <- 1uy
        put32 b (CfgPm + 4) 0x8u            // D0, No_Soft_Reset
        b.[CfgPm + 2] <- 3uy
        b.[CfgSbrn] <- (if opts.Usb3Ports > 0 then 0x30uy else 0x20uy)
        b.[CfgSbrn + 1] <- 0x20uy           // FLADJ: 60000 bit times
        b

    member _.Options = opts
    member _.Stats = stats
    member _.Lint = lint + (ports |> Array.sumBy (fun p -> if isNull (box p.Device) then 0 else p.Device.Lint))
    member _.Device(port: int) = ports.[port - 1].Device

    /// Power-on / PCI reset.
    member _.Reset() =
        for p in ports do
            if not (isNull (box p.Device)) then p.Device.PowerOnReset()
        legsup <- 0x00010000u
        legctl <- 0u
        put32 cfg (CfgPm + 4) 0x8u
        hcReset ()

    member _.BarRead(off: uint64, dst: byte[]) =
        for i in 0 .. dst.Length - 1 do
            let o = int off + i
            // whole dwords once, so a wide read sees one consistent register
            if i = 0 || o &&& 3 = 0 then
                let v = read32 (o &&& ~~~3)
                for k in o &&& 3 .. 3 do
                    let at = i + k - (o &&& 3)
                    if at < dst.Length then dst.[at] <- byte (v >>> (8 * k))

    member _.BarWrite(off: uint64, src: byte[]) =
        if off &&& 3UL <> 0UL || (src.Length <> 4 && src.Length <> 8) then
            lintMsg ("write of " + string src.Length + " bytes at " + hex off + ": registers are dwords")
        else
            for i in 0 .. 4 .. src.Length - 4 do write32 (int off + i) (u32 src i)

    member _.ConfigRead(off: int, len: int) : uint32 voption =
        let served o = (o >= CfgPm && o < CfgPm + 8) || (o >= CfgSbrn && o < CfgSbrn + 2)
        if len < 1 || len > 4 || off + len > 256 || not (seq { off .. off + len - 1 } |> Seq.exists served) then ValueNone
        else
            let mutable v = 0u
            for i in 0 .. len - 1 do v <- v ||| (uint32 cfg.[off + i] <<< (8 * i))
            ValueSome v
    member _.ConfigWrite(off: int, len: int, v: uint32) =
        for i in 0 .. len - 1 do
            if off + i = CfgPm + 4 then cfg.[off + i] <- 8uy ||| (byte (v >>> (8 * i)) &&& 3uy)     // PowerState
            elif off + i = CfgSbrn + 1 then cfg.[off + i] <- byte (v >>> (8 * i)) &&& 0x3Fuy
        // MSI/MSI-X enable may have changed
        updateLine ()

    /// "dev PORT COMMAND..." to a device, "status" for the controller.
    member this.Command(cmd: string) : int =
        match cmd.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
        | "dev" :: port :: rest ->
            match Int32.TryParse port with
            | true, n when n >= 1 && n <= nports && not (isNull (box ports.[n - 1].Device)) ->
                ports.[n - 1].Device.Command(String.concat " " rest)
            | _ -> 1
        | [ "status" ] -> log ("status " + this.Summary()); 0
        | _ -> 1

    member this.Summary() =
        let devs =
            [ for p in ports do
                if not (isNull (box p.Device)) then "[port " + string p.Number + " " + p.Device.Name + ": " + p.Device.Summary() + "]" ]
        $"commands={stats.Commands} transfers={stats.Transfers} iso={stats.Iso} iso-missed={stats.IsoLost} xruns={stats.Xruns} stalls={stats.Stalls} bytes={stats.Bytes} events={stats.Events} irqs={stats.Irqs} lint={this.Lint} "
        + String.concat " " devs

    member _.Finish() = for p in ports do p.Finish()
