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

/// amd_pmc's view: SMN through the root complex config window, the SMU
/// mailbox protocol (amd_pmc_send_cmd), an s2idle cycle and the metrics table.
let pmcTests (profile: string) =
    printfn "PMC (%s)" profile
    let clk = FakeClock()
    let line _ = IrqLine.ofFn ignore
    let logs = ResizeArray<string>()
    let m = FchModel(FchOptions.parse [| "--pmc"; profile |], clk, line, (fun s -> logs.Add s))
    let mutable switched = 0
    m.HostBridgeSwitch <- (fun on -> (if on then switched <- switched + 1); 0)
    m.Reset()
    let n = 2   // default I2C controllers
    let mbox, smuLog, ssc = n + 1, n + 2, n + 3
    check "PMC windows: mailbox at base+0x10000, SMU log, FCH S0i3 timestamps"
        (m.AuxMmio.[mbox] = (0xfed10000UL, 0x1000UL) && m.AuxMmio.[smuLog] = (0xfed70000UL, 0x1000UL)
         && m.AuxMmio.[ssc] = (0xfed81100UL, 0x100UL))
    check "harness I/O port 0xef0" (m.AuxIo = [| (0x0ef0us, 2us) |])
    m.IoWrite(0, 0, 1uy)
    check "_INI write switches the host bridge" (switched = 1 && m.IoRead(0, 0) = 1uy)
    let smn (a: uint32) =
        m.HostCfgWrite(0x60, 4, a)
        m.HostCfgRead(0x64, 4)
    check "SMN 0x13B102E8: base bits 31:20" (smn 0x13B102E8u &&& 0xfff00000u = 0xfed00000u)
    check "SMN 0x13B102EC: base bits 47:32 = 0" (smn 0x13B102ECu &&& 0xffffu = 0u)
    check "index register reads back" (m.HostCfgRead(0x60, 4) = 0x13B102ECu && m.HostCfgRead(0x62, 2) = 0x13B1u)
    let rd a = let b = Array.zeroCreate<byte> 4 in m.AuxRead(mbox, uint64 a, b); BitConverter.ToUInt32(b, 0)
    let wr a (v: uint32) = m.AuxWrite(mbox, uint64 a, BitConverter.GetBytes v)
    // amd_pmc_send_cmd: wait resp != 0, resp = 0, arg, msg, poll resp
    let send (msg: uint32) (arg: uint32) =
        if rd 0x980 = 0u then failwith "mailbox busy before send"
        wr 0x980 0u
        wr 0x9bc arg
        wr 0x538 msg
        let busy = rd 0x980 = 0u
        clk.Advance 100_000L
        busy, rd 0x980, rd 0x9bc
    check "response register is 1 (ready) after reset" (rd 0x980 = 1u)
    let busy, r, _ = send 1u 41u
    check "TEST: busy until the SMU answers, then OK with arg+1" (busy && r = 1u && rd 0x9bc = 42u)
    match profile with
    | "cezanne" ->
        let _, r, v = send 2u 0u
        check "GETSMUVERSION: program 0, 64.45.0" (r = 1u && v = 0x00402d00u)
        let _, r, ips = send 9u 0u
        check "GET_SUP_CONSTRAINTS" (r = 1u && ips <> 0u)
        let _, _, lo = send 5u 0u
        let _, _, hi = send 4u 0u
        check "LOG_GETDRAM_ADDR = SMU log window" ((uint64 hi <<< 32 ||| uint64 lo) = 0xfed70000UL)
        let z = Array.zeroCreate<byte> 592
        m.AuxWrite(smuLog, 0UL, z)
        send 7u 0u |> ignore
        send 6u 0u |> ignore
        m.IoWrite(0, 1, 4uy)
        m.IoWrite(0, 1, 2uy)
        send 3u 1u |> ignore
        clk.Advance 5_000_000_000L
        send 3u 0u |> ignore
        m.IoWrite(0, 1, 3uy)
        m.IoWrite(0, 1, 5uy)
        send 8u 0u |> ignore
        let t = Array.zeroCreate<byte> 592
        m.AuxRead(smuLog, 0UL, t)
        let u32 o = BitConverter.ToUInt32(t, o)
        let u64 o = BitConverter.ToInt64(t, o)
        check "metrics: 2 hints, last S0i3 success" (u32 4 = 2u && u32 8 = 1u)
        check "metrics: timein_s0i3_lastcapture ~5 s in us" (u64 48 >= 4_999_000L && u64 48 <= 5_001_000L)
        check "idlemask scratch 0x94 readable" (rd 0x94 <> 0u)
        let _, r, _ = send 0x55u 0u
        check "unknown message -> 0xFE" (r = 0xfeu)
    | _ ->
        let _, r, _ = send 3u 0u
        check "Picasso has no OS_HINT_RN / logging: 0xFE" (r = 0xfeu)
        let _, r, _ = send 2u 1u
        clk.Advance 2_000_000_000L
        let _, r2, _ = send 2u 0u
        check "OS_HINT_PCO entry + exit" (r = 1u && r2 = 1u && m.Pmc.Value.Stats.Cycles = 1)
    let ts a = let b = Array.zeroCreate<byte> 4 in m.AuxRead(ssc, uint64 a, b); uint64 (BitConverter.ToUInt32(b, 0))
    let entry = ts 0x34 <<< 32 ||| ts 0x30
    let exit = ts 0x3c <<< 32 ||| ts 0x38
    let expectedUs = if profile = "cezanne" then 5_000_000UL else 2_000_000UL
    check "FCH S0i3 timestamps at 48 MHz match the elapsed time"
        (exit > entry
         && (exit - entry) / 48UL >= expectedUs - 1000UL
         && (exit - entry) / 48UL <= expectedUs + 1000UL)
    // STB FIFO through SMN 0x03E30600
    m.HostCfgWrite(0x60, 4, 0x03E30600u)
    m.HostCfgWrite(0x64, 4, 0xC6000001u)
    m.HostCfgWrite(0x64, 4, 0xC6000002u)
    check "STB: entries read back in order" (m.HostCfgRead(0x64, 4) = 0xC6000001u && m.HostCfgRead(0x64, 4) = 0xC6000002u)
    check "no model lint" (m.Lint = 0)
    for l in logs do if l.Contains "HWLINT" then printfn "    %s" l
    // protocol violations are lint
    wr 0x538 1u
    wr 0x538 1u
    clk.Advance 100_000L
    check "message while one is in flight is lint" (m.Lint = 1)
    m.IoWrite(0, 1, 3uy)
    send (if profile = "cezanne" then 3u else 2u) 1u |> ignore
    m.IoWrite(0, 1, 3uy)
    check "LPS0 exit _DSM while the SMU is armed is lint" (m.Lint = 2)
    m.Reset()
    check "reset: host bridge back to Q35, response ready" (m.IoRead(0, 0) = 0uy && rd 0x980 = 1u)

[<EntryPoint>]
let main _ =
    gpioTests ()
    fchTests ()
    pmcTests "cezanne"
    pmcTests "picasso"
    printfn "%s (%d failures)" (if failures = 0 then "PASS" else "FAIL") failures
    if failures = 0 then 0 else 1
