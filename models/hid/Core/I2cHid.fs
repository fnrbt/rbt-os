/// HID over I2C transport (Microsoft "HID over I2C Protocol Specification"
/// v1.0) as an I2C target: HID descriptor, register map, the command
/// register (RESET, GET/SET_REPORT, GET/SET_IDLE, GET/SET_PROTOCOL,
/// SET_POWER), the input register with its interrupt line, and the reset
/// handshake (device writes a zero-length input report and asserts the
/// interrupt when a reset completes).
///
/// What lives behind the transport (a touchpad, a keyboard, a sensor hub) is
/// an IHidFunction; this file knows nothing about touch.
namespace FakeHid

open System
open System.Collections.Generic

/// The device behind the HID transport.
type IHidFunction =
    abstract Descriptor: HidDescriptor
    abstract VendorId: uint16
    abstract ProductId: uint16
    abstract VersionId: uint16
    /// GET_REPORT: report bytes (report ID first if numbered), or None to
    /// answer with an empty (length 2) response.
    abstract GetReport: kind: ReportKind * id: int -> byte[] option
    /// SET_REPORT / output register: report bytes (report ID first if numbered).
    abstract SetReport: kind: ReportKind * id: int * data: byte[] -> unit
    /// Device reset (host RESET command or power-on reset).
    abstract Reset: unit -> unit
    /// SET_POWER: true = ON, false = SLEEP.
    abstract Power: on: bool -> unit
    /// The transport calls this once with the function the device uses to
    /// send an input report (bytes include the report ID if numbered).
    abstract Attach: send: (byte[] -> unit) -> unit

type I2cHidRegisters =
    { HidDesc: uint16
      ReportDesc: uint16
      Input: uint16
      Output: uint16
      Command: uint16
      Data: uint16 }

type I2cHidConfig =
    { Address: int
      Name: string
      Regs: I2cHidRegisters
      /// Time from the RESET command (end of its STOP) to the reset-complete
      /// interrupt.
      ResetDelayNs: int64
      /// Input reports buffered by the device before it starts dropping the
      /// oldest (the host is not reading fast enough).
      QueueDepth: int }

module I2cHidOpcode =
    let Reset = 0x01
    let GetReport = 0x02
    let SetReport = 0x03
    let GetIdle = 0x04
    let SetIdle = 0x05
    let GetProtocol = 0x06
    let SetProtocol = 0x07
    let SetPower = 0x08

type I2cHidStats =
    { mutable Resets: int
      mutable InputReads: int
      mutable ReportsQueued: int
      mutable ReportsDropped: int
      mutable SetPowerOn: int
      mutable SetPowerSleep: int
      mutable GetReports: int
      mutable SetReports: int
      mutable Errors: int }

type I2cHidDevice(cfg: I2cHidConfig, fn: IHidFunction, clock: IClock, irq: IIrqLine, log: Logger) =
    let desc = fn.Descriptor
    let maxInput = 2 + desc.MaxWire ReportKind.Input
    let maxOutput = let m = desc.MaxWire ReportKind.Output in if m = 0 then 0 else 2 + m
    let le16 (v: int) = [| byte v; byte (v >>> 8) |]
    let hidDescriptor =
        Array.concat
            [ le16 30; le16 0x0100; le16 desc.Raw.Length; le16 (int cfg.Regs.ReportDesc)
              le16 (int cfg.Regs.Input); le16 maxInput; le16 (int cfg.Regs.Output); le16 maxOutput
              le16 (int cfg.Regs.Command); le16 (int cfg.Regs.Data)
              le16 (int fn.VendorId); le16 (int fn.ProductId); le16 (int fn.VersionId)
              [| 0uy; 0uy; 0uy; 0uy |] ]
    let stats = { Resets = 0; InputReads = 0; ReportsQueued = 0; ReportsDropped = 0; SetPowerOn = 0
                  SetPowerSleep = 0; GetReports = 0; SetReports = 0; Errors = 0 }
    let queue = Queue<byte[]>()
    let wbuf = ResizeArray<byte>()
    let mutable rsrc : byte[] = [||]
    let mutable rpos = 0
    let mutable reading = false
    let mutable inputRead = false
    let mutable sentReport : byte[] = null   // queue head being transmitted by this read
    let mutable wroteThisTxn = false
    let mutable powered = true      // power-on default is ON (spec 7.2.8)
    let mutable resetPending : IDisposable = null
    let mutable inReset = false
    let mutable idleRate = 0
    let mutable protocol = 1        // report protocol
    let mutable irqLevel = false
    let mutable nackNextInput = false   // one-shot fault, see takeInputNack
    let updateIrq () =
        let l = queue.Count > 0
        if l <> irqLevel then
            irqLevel <- l
            irq.Set l
    let frame (report: byte[]) = Array.append (le16 (report.Length + 2)) report

    let enqueue (report: byte[]) =
        if inReset then ()
        elif not powered then ()
        else
            if report.Length + 2 > maxInput then
                stats.Errors <- stats.Errors + 1
                log ($"""{cfg.Name}: input report {report.Length} bytes > wMaxInputLength {maxInput}, dropped""")
            else
                if queue.Count >= cfg.QueueDepth then
                    // the oldest report not being transmitted right now is lost
                    let old =
                        if not (isNull sentReport) && queue.Count >= 2 && obj.ReferenceEquals(queue.Peek(), sentReport) then
                            let all = queue.ToArray()
                            queue.Clear()
                            queue.Enqueue all.[0]
                            for k in 2 .. all.Length - 1 do queue.Enqueue all.[k]
                            all.[1]
                        else queue.Dequeue()
                    stats.ReportsDropped <- stats.ReportsDropped + 1
                    // host not reading fast enough: the oldest report is lost
                    log ($"""{cfg.Name}: queue full, dropped report bytes={(Convert.ToHexString(old, 2, old.Length - 2))}""")
                queue.Enqueue(frame report)
                stats.ReportsQueued <- stats.ReportsQueued + 1
                updateIrq ()

    let doReset (why: string) =
        if not (isNull resetPending) then resetPending.Dispose()
        queue.Clear()
        updateIrq ()
        inReset <- true
        idleRate <- 0
        protocol <- 1
        fn.Reset()
        stats.Resets <- stats.Resets + 1
        log ($"""{cfg.Name}: reset ({why})""")
        resetPending <-
            clock.Schedule(clock.NowNs() + cfg.ResetDelayNs, fun () ->
                resetPending <- null
                inReset <- false
                // Reset complete: a zero-length input report + interrupt (spec 7.2.1).
                queue.Enqueue [| 0uy; 0uy |]
                updateIrq ())

    let reg16 (b: ResizeArray<byte>) i = int b.[i] ||| (int b.[i + 1] <<< 8)

    /// Decode [type<<4|id][opcode]([id]) at wbuf.[2..]; returns (type, id, opcode, next index).
    let decodeCommand () =
        if wbuf.Count < 4 then None
        else
            let b0 = int wbuf.[2]
            let op = int wbuf.[3] &&& 0x0F
            let typ = (b0 >>> 4) &&& 0x3
            let idLo = b0 &&& 0x0F
            if idLo = 0x0F then
                if wbuf.Count < 5 then None else Some(typ, int wbuf.[4], op, 5)
            else Some(typ, idLo, op, 4)

    let kindOfType t =
        match t with
        | 1 -> Some ReportKind.Input
        | 2 -> Some ReportKind.Output
        | 3 -> Some ReportKind.Feature
        | _ -> None

    /// A write-then-read transaction: what the read returns.
    let readSourceAfterWrite () : byte[] * bool =
        if wbuf.Count < 2 then [||], false
        else
            let reg = uint16 (reg16 wbuf 0)
            if reg = cfg.Regs.HidDesc then hidDescriptor, false
            elif reg = cfg.Regs.ReportDesc then desc.Raw, false
            elif reg = cfg.Regs.Input then [||], true
            elif reg = cfg.Regs.Command then
                match decodeCommand () with
                | Some (typ, id, op, next) when op = I2cHidOpcode.GetReport ->
                    // followed by the data register address
                    if wbuf.Count < next + 2 || uint16 (reg16 wbuf next) <> cfg.Regs.Data then
                        stats.Errors <- stats.Errors + 1
                        log ($"""{cfg.Name}: GET_REPORT without data register""")
                        [||], false
                    else
                        stats.GetReports <- stats.GetReports + 1
                        match kindOfType typ with
                        | Some k ->
                            match fn.GetReport(k, id) with
                            | Some r -> frame r, false
                            | None -> le16 2, false
                        | None -> le16 2, false
                | Some (_, _, op, _) when op = I2cHidOpcode.GetIdle ->
                    Array.append (le16 4) (le16 idleRate), false
                | Some (_, _, op, _) when op = I2cHidOpcode.GetProtocol ->
                    Array.append (le16 4) (le16 protocol), false
                | _ -> [||], false
            else [||], false

    let executeWrite () =
        if wbuf.Count >= 2 then
            let reg = uint16 (reg16 wbuf 0)
            if reg = cfg.Regs.Command then
                match decodeCommand () with
                | None ->
                    stats.Errors <- stats.Errors + 1
                    log ($"""{cfg.Name}: short command {(Convert.ToHexString(wbuf.ToArray()))}""")
                | Some (typ, id, op, next) ->
                    if op = I2cHidOpcode.Reset then doReset "host RESET"
                    elif op = I2cHidOpcode.SetPower then
                        let on = (id &&& 0x3) = 0
                        if on then stats.SetPowerOn <- stats.SetPowerOn + 1
                        else stats.SetPowerSleep <- stats.SetPowerSleep + 1
                        if on <> powered then
                            powered <- on
                            if not on then
                                queue.Clear()
                                updateIrq ()
                            fn.Power on
                            log ($"""{cfg.Name}: SET_POWER {(if on then "ON" else "SLEEP")}""")
                    elif op = I2cHidOpcode.SetReport then
                        // [data reg][len lo hi][report]
                        if wbuf.Count < next + 4 || uint16 (reg16 wbuf next) <> cfg.Regs.Data then
                            stats.Errors <- stats.Errors + 1
                            log ($"""{cfg.Name}: SET_REPORT malformed""")
                        else
                            let len = reg16 wbuf (next + 2)
                            let avail = wbuf.Count - (next + 4)
                            let n = min (len - 2) avail
                            let data = wbuf.GetRange(next + 4, max 0 n).ToArray()
                            stats.SetReports <- stats.SetReports + 1
                            match kindOfType typ with
                            | Some k -> fn.SetReport(k, id, data)
                            | None -> ()
                    elif op = I2cHidOpcode.SetIdle then
                        if wbuf.Count >= next + 6 then idleRate <- reg16 wbuf (next + 4)
                    elif op = I2cHidOpcode.SetProtocol then
                        if wbuf.Count >= next + 6 then protocol <- reg16 wbuf (next + 4)
                    elif op = I2cHidOpcode.GetReport || op = I2cHidOpcode.GetIdle || op = I2cHidOpcode.GetProtocol then
                        () // write part of a write+read; nothing to do on its own
                    else
                        stats.Errors <- stats.Errors + 1
                        log ($"""{cfg.Name}: unknown opcode {op}""")
            elif reg = cfg.Regs.Output then
                if wbuf.Count >= 4 then
                    let len = reg16 wbuf 2
                    let data = wbuf.GetRange(4, max 0 (min (len - 2) (wbuf.Count - 4))).ToArray()
                    let id = if data.Length > 0 && desc.Reports |> List.exists (fun r -> r.Kind = ReportKind.Output && r.ReportId <> 0) then int data.[0] else 0
                    fn.SetReport(ReportKind.Output, id, data)

    /// Fault injection: true when this read's address byte must be NACKed.
    /// Fires only on a plain input read (no register write or earlier read in
    /// the transaction) with a real report at the queue head; a bare length
    /// word is the reset-complete response and leaves the fault armed.
    /// The bus sends no Stop after an address NACK, so nothing else may change.
    let takeInputNack () =
        if nackNextInput && not wroteThisTxn && not reading && not inReset
           && queue.Count > 0 && queue.Peek().Length > 2 then
            nackNextInput <- false
            log "fault: input address NACK"
            true
        else false

    do fn.Attach enqueue

    member _.Stats = stats
    member _.Powered = powered
    member _.QueueLength = queue.Count
    member _.IrqLevel = irqLevel
    member _.HidDescriptorBytes = hidDescriptor
    member _.MaxInputLength = maxInput
    /// Power-on (rail up): the device comes up as after a reset, without the
    /// reset-complete report (spec: only a RESET command produces it).
    member _.PowerOn() =
        queue.Clear()
        updateIrq ()
        powered <- true
        fn.Reset()

    /// Reports waiting for the host (tests).
    member _.Queued = queue.Count
    /// Queue an input report directly (tests).
    member _.QueueTestReport(report: byte[]) =
        enqueue report
        updateIrq ()
    /// Arm a one-shot fault: the next plain input read that would carry a real
    /// report gets an address NACK.  The report stays queued and the interrupt
    /// stays asserted, so a retry reads it.
    member _.NackNextInput() = nackNextInput <- true

    interface II2cTarget with
        member _.Address = cfg.Address
        member _.Name = cfg.Name
        member _.Start(read) =
            if read && takeInputNack () then false
            else
                if read then
                    if wroteThisTxn then
                        let src, isInput = readSourceAfterWrite ()
                        inputRead <- isInput
                        rsrc <- src
                    else
                        inputRead <- true
                        rsrc <- [||]
                    if inputRead then
                        sentReport <- (if queue.Count > 0 then queue.Peek() else null)
                        rsrc <- (if isNull sentReport then le16 0 else sentReport)
                        stats.InputReads <- stats.InputReads + 1
                    rpos <- 0
                    reading <- true
                else
                    wbuf.Clear()
                    wroteThisTxn <- true
                    reading <- false
                true
        member _.Write(b) =
            wbuf.Add b
            true
        member _.Read() =
            let v = if rpos < rsrc.Length then rsrc.[rpos] else 0uy
            rpos <- rpos + 1
            v
        member _.Stop() =
            if reading then
                // only the report this read actually carried is consumed: one
                // queued during an empty read (the host saw length 0) stays
                if inputRead && rpos > 0 && not (isNull sentReport) && queue.Count > 0
                   && obj.ReferenceEquals(queue.Peek(), sentReport) then
                    queue.Dequeue() |> ignore
                    updateIrq ()
            elif wroteThisTxn then
                executeWrite ()
            reading <- false
            inputRead <- false
            sentReport <- null
            wroteThisTxn <- false
            wbuf.Clear()
        member _.BusReset() =
            sentReport <- null
            reading <- false
            inputRead <- false
            wroteThisTxn <- false
            wbuf.Clear()
