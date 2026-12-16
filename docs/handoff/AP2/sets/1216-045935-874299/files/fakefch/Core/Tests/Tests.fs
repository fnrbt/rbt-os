/// Host-side tests for the AMD FCH model: GPIO register semantics as
/// pinctrl-amd drives them (trigger types, W1C status, EOI, WAKE_INT_STATUS,
/// debounce), the wire-OR of the shared interrupt line, and an i2c-hid probe
/// through the AMDI0010 window with the touchpad interrupt on a GPIO pad.
module FakeFch.Tests

open System
open System.Collections.Generic
open FakeHid
open FakeFch

type FakeClock() =
    let mutable now = 0L
    let mutable seq = 0L
    let q = SortedDictionary<struct (int64 * int64), (unit -> unit)>()
    member _.Now = now
    member this.RunUntil(t: int64) =
        let mutable go = true
        while go do
            if q.Count = 0 then go <- false
            else
                let first = Seq.head q
                let struct (due, _) = first.Key
                if due > t then go <- false
                else
                    q.Remove first.Key |> ignore
                    now <- max now due
                    first.Value ()
        now <- max now t
    member this.Advance(ns: int64) = this.RunUntil(now + ns)
    interface IClock with
        member _.NowNs() = now
        member _.Schedule(due, cb) =
            seq <- seq + 1L
            let key = struct (due, seq)
            q.[key] <- cb
            { new IDisposable with member _.Dispose() = q.Remove key |> ignore }

let mutable failures = 0
let check name cond =
    if cond then printfn "  ok   %s" name
    else
        failures <- failures + 1
        printfn "  FAIL %s" name

let B = AmdGpioBits.INTERRUPT_ENABLE ||| AmdGpioBits.INTERRUPT_MASK

let gpioTests () =
    printfn "AMD GPIO"
    let clk = FakeClock()
    let mutable line = false
    let mutable edges = 0
    let irq = IrqLine.ofFn (fun l -> (if l && not line then edges <- edges + 1); line <- l)
    let g = AmdGpio(256, clk, irq, ignore)
    g.Reset()
    let rd o = g.Read o
    let wr o v = g.Write(o, v)
    check "pin 5 idle: PinSts reflects pulled-up pad" (rd (5 * 4) &&& AmdGpioBits.PIN_STS <> 0u)
    // output drives the pad
    wr (5 * 4) (AmdGpioBits.OUTPUT_ENABLE)
    check "output low clears PinSts" (rd (5 * 4) &&& AmdGpioBits.PIN_STS = 0u)
    wr (5 * 4) (AmdGpioBits.OUTPUT_ENABLE ||| AmdGpioBits.OUTPUT_VALUE)
    check "output high sets PinSts" (rd (5 * 4) &&& AmdGpioBits.PIN_STS <> 0u)
    wr (5 * 4) 0u
    // edge, active low (falling)
    wr (9 * 4) (B ||| (1u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT))
    check "no status before an edge" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS = 0u && not line)
    g.SetInput(9, false)
    check "falling edge latches InterruptSts" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    check "controller line asserted" line
    check "WAKE_INT_STATUS0 bit 2 (pins 8..11)" (rd 0x2f8 = (1u <<< 2))
    g.SetInput(9, true)
    check "rising edge does not clear the latch" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    // handler: write the pin back (W1C), then EOI
    wr (9 * 4) (rd (9 * 4))
    check "W1C clears InterruptSts" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS = 0u)
    wr 0xfc (rd 0xfc ||| AmdGpioBits.EOI)
    check "EOI with nothing pending drops the line" (not line)
    check "EOI bit reads back 0" (rd 0xfc &&& AmdGpioBits.EOI = 0u)
    // masked: status latches, no delivery
    wr (9 * 4) (AmdGpioBits.INTERRUPT_ENABLE ||| (1u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT))
    g.SetInput(9, false)
    check "masked pin latches status" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    check "masked pin does not assert the line" (not line && rd 0x2f8 = 0u)
    wr (9 * 4) (rd (9 * 4))
    g.SetInput(9, true)
    // level, active low
    let e0 = edges
    wr (9 * 4) (B ||| AmdGpioBits.LEVEL_TRIG ||| (1u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT))
    g.SetInput(9, false)
    check "level low asserts" (line && rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    wr (9 * 4) (rd (9 * 4))
    check "W1C while still low re-latches" (rd (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    wr 0xfc AmdGpioBits.EOI
    check "EOI while pending re-asserts (new edge)" (line && edges = e0 + 2)
    g.SetInput(9, true)
    wr (9 * 4) (rd (9 * 4))
    wr 0xfc AmdGpioBits.EOI
    check "level released + W1C + EOI: line low" (not line)
    // both edges
    wr (20 * 4) (B ||| (2u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT))
    g.SetInput(20, false)
    let s1 = rd (20 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u
    wr (20 * 4) (rd (20 * 4))
    g.SetInput(20, true)
    check "both-edge: falling and rising each latch" (s1 && rd (20 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    check "WAKE_INT_STATUS0 bit 5 (pins 20..23)" (rd 0x2f8 = (1u <<< 5))
    wr (20 * 4) 0u
    check "write 0 keeps status (W1C needs 1)" (rd (20 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
    wr (20 * 4) AmdGpioBits.INTERRUPT_STS
    wr 0xfc AmdGpioBits.EOI
    check "pin 20 cleared" (rd (20 * 4) &&& AmdGpioBits.INTERRUPT_STS = 0u && not line)
    // debounce: remove glitch, 2 x 61 us
    wr (30 * 4) (B ||| (1u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT) ||| 2u ||| (3u <<< AmdGpioBits.DB_CNTRL_SHIFT))
    g.SetInput(30, false)
    clk.Advance 50_000L
    g.SetInput(30, true)
    clk.Advance 500_000L
    check "glitch shorter than debounce is dropped" (rd (30 * 4) &&& AmdGpioBits.INTERRUPT_STS = 0u)
    g.SetInput(30, false)
    clk.Advance 100_000L
    check "not yet stable: no event" (rd (30 * 4) &&& AmdGpioBits.INTERRUPT_STS = 0u)
    clk.Advance 50_000L
    check "stable for 122 us: event" (rd (30 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u && rd (30 * 4) &&& AmdGpioBits.PIN_STS = 0u)
    check "PinSts is read-only" (wr (30 * 4) (rd (30 * 4) ||| AmdGpioBits.PIN_STS); rd (30 * 4) &&& AmdGpioBits.PIN_STS = 0u)
    let l0 = g.Stats.Lint
    wr 0x2f8 1u
    check "write to WAKE_INT_STATUS is a lint" (g.Stats.Lint = l0 + 1)

/// Linux i2c-designware polling transfer through the FCH window.
let xfer (clk: FakeClock) (m: FchModel) (win: int) (addr: int) (wbuf: byte[]) (rlen: int) =
    let rd (o: int) =
        let b = Array.zeroCreate<byte> 4
        m.AuxRead(win, uint64 o, b)
        BitConverter.ToUInt32(b, 0)
    let wr (o: int) (v: uint32) = m.AuxWrite(win, uint64 o, BitConverter.GetBytes v)
    wr DwReg.ENABLE 0u
    while rd DwReg.ENABLE_STATUS &&& 1u <> 0u do clk.Advance 25_000L
    // i2c_dw_configure_master: master, 7-bit, restart, slave disabled, fast mode
    wr DwReg.CON 0x65u
    wr DwReg.TAR (uint32 addr)
    wr DwReg.INTR_MASK 0u
    wr DwReg.ENABLE 1u
    rd DwReg.CLR_INTR |> ignore
    let cmds = ResizeArray<uint32>()
    for k in 0 .. wbuf.Length - 1 do cmds.Add(uint32 wbuf.[k])
    for k in 0 .. rlen - 1 do cmds.Add(0x100u ||| (if k = 0 && wbuf.Length > 0 then 0x400u else 0u))
    cmds.[cmds.Count - 1] <- cmds.[cmds.Count - 1] ||| 0x200u
    let out = ResizeArray<byte>()
    let mutable ci = 0
    let mutable fin = None
    let deadline = clk.Now + 200_000_000L
    while fin.IsNone && clk.Now < deadline do
        let raw = rd DwReg.RAW_INTR_STAT
        if raw &&& DwIntr.TX_ABRT <> 0u then
            let src = rd DwReg.TX_ABRT_SOURCE
            rd DwReg.CLR_TX_ABRT |> ignore
            fin <- Some(Error src)
        else
            let mutable rx = int (rd DwReg.RXFLR)
            while rx > 0 do
                out.Add(byte (rd DwReg.DATA_CMD))
                rx <- rx - 1
            let mutable space = 32 - int (rd DwReg.TXFLR)
            while ci < cmds.Count && space > 0 && (out.Count + 32 > ci - wbuf.Length) do
                wr DwReg.DATA_CMD cmds.[ci]
                ci <- ci + 1
                space <- space - 1
            if raw &&& DwIntr.STOP_DET <> 0u && ci = cmds.Count && out.Count = rlen then
                rd DwReg.CLR_STOP_DET |> ignore
                fin <- Some(Ok(out.ToArray()))
            else clk.Advance 20_000L
    wr DwReg.ENABLE 0u
    defaultArg fin (Error 0xdeadu)

let fchTests () =
    printfn "FCH composition"
    let clk = FakeClock()
    let lines = Array.zeroCreate<bool> 4
    let line k = IrqLine.ofFn (fun l -> lines.[k] <- l)
    let logs = ResizeArray<string>()
    let m = FchModel(FchOptions.parse [||], clk, line, (fun s -> logs.Add s))
    m.Reset()
    check "windows: GPIO + 2 I2C" (m.AuxMmio = [| (0xfed81500UL, 0x400UL); (0xfedc2000UL, 0x1000UL); (0xfedc3000UL, 0x1000UL) |])
    let rd w o =
        let b = Array.zeroCreate<byte> 4
        m.AuxRead(w, uint64 o, b)
        BitConverter.ToUInt32(b, 0)
    check "IC_COMP_TYPE = DesignWare" (rd 1 DwReg.COMP_TYPE = 0x44570140u)
    check "IC_COMP_PARAM_1 fifo 32, no DMA" (rd 2 DwReg.COMP_PARAM_1 = AmdDw.compParam1 32 && (rd 2 DwReg.COMP_PARAM_1 >>> 16) &&& 0xffu = 31u
                                              && rd 2 DwReg.COMP_PARAM_1 &&& 0x40u = 0u)
    check "touchpad pad 9 has pull-up from firmware" (rd 0 (9 * 4) &&& (1u <<< 20) <> 0u)
    // OS programs pad 9 for GpioInt(Level, ActiveLow)
    m.AuxWrite(0, uint64 (9 * 4), BitConverter.GetBytes(rd 0 (9 * 4) ||| B ||| AmdGpioBits.LEVEL_TRIG ||| (1u <<< AmdGpioBits.ACTIVE_LEVEL_SHIFT)))
    // i2c-hid probe: read the HID descriptor (register 0x0020) on I2CB @0x2c
    match xfer clk m 2 0x2c [| 0x20uy; 0x00uy |] 30 with
    | Ok d -> check "HID descriptor read via AMDI0010 #1 (wHIDDescLength=30, bcdVersion 1.00)" (d.[0] = 30uy && d.[2] = 0uy && d.[3] = 1uy)
    | Error e -> check (sprintf "HID descriptor read (abort 0x%x)" e) false
    match xfer clk m 1 0x2c [| 0x20uy; 0x00uy |] 2 with
    | Ok _ -> check "touchpad is not on I2CA" false
    | Error e -> check "I2CA: address NACK abort" (e &&& 1u <> 0u)
    // RESET command -> device raises its interrupt -> GPIO pad 9 low -> line 0
    match xfer clk m 2 0x2c [| 0x22uy; 0x00uy; 0x00uy; 0x01uy |] 0 with
    | Ok _ ->
        clk.Advance 50_000_000L
        check "reset-complete interrupt reaches GPIO pin 9 status" (rd 0 (9 * 4) &&& AmdGpioBits.INTERRUPT_STS <> 0u)
        check "shared aux line 0 asserted" lines.[0]
        match xfer clk m 2 0x2c [| |] 2 with
        | Ok d -> check "input register read returns the reset sentinel (length 0)" (d.[0] = 0uy && d.[1] = 0uy)
        | Error e -> check (sprintf "input read (abort 0x%x)" e) false
        m.AuxWrite(0, uint64 (9 * 4), BitConverter.GetBytes(rd 0 (9 * 4)))
        m.AuxWrite(0, 0xfcUL, BitConverter.GetBytes AmdGpioBits.EOI)
        check "after the read, W1C and EOI: line released" (not lines.[0])
    | Error e -> check (sprintf "RESET command (abort 0x%x)" e) false
    check "no model lint" (m.Lint = 0)
    for l in logs do if l.Contains "HWLINT" then printfn "    %s" l

[<EntryPoint>]
let main _ =
    gpioTests ()
    fchTests ()
    printfn "%s (%d failures)" (if failures = 0 then "PASS" else "FAIL") failures
    if failures = 0 then 0 else 1
