/// Host-side tests: a virtual clock and a polling DW I2C driver that follows
/// the Linux i2c-designware-master sequence (disable, TAR, enable, CLR_INTR,
/// pump DATA_CMD while TXFLR/RXFLR allow, drain on RX, STOP_DET ends it),
/// then the i2c-hid probe sequence against the touchpad.
module FakeHid.Tests

open System
open System.Collections.Generic
open FakeHid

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

type Msg = { Read: bool; Data: byte[] }

/// Polling-mode transfer, Linux style.  Returns Ok(read bytes) or Error(abort source).
let xfer (clk: FakeClock) (m: FakeHidModel) (addr: int) (msgs: Msg list) : Result<byte[][], uint32> =
    let lp = m.Lpss
    let rd off = lp.BarRead off
    let wr off v = lp.BarWrite(off, v)
    // __i2c_dw_disable
    wr DwReg.ENABLE 0u
    while rd DwReg.ENABLE_STATUS &&& 1u <> 0u do clk.Advance 25_000L
    wr DwReg.TAR (uint32 addr)
    wr DwReg.INTR_MASK 0u
    wr DwReg.ENABLE 1u
    rd DwReg.ENABLE_STATUS |> ignore
    rd DwReg.CLR_INTR |> ignore
    let msgs = Array.ofList msgs
    let outs = msgs |> Array.map (fun mm -> if mm.Read then Array.zeroCreate<byte> mm.Data.Length else [||])
    let cmds = ResizeArray<uint32>()
    msgs |> Array.iteri (fun mi mm ->
        for k in 0 .. mm.Data.Length - 1 do
            let mutable c = if mm.Read then 0x100u else uint32 mm.Data.[k]
            if mi = msgs.Length - 1 && k = mm.Data.Length - 1 then c <- c ||| 0x200u
            if mi > 0 && k = 0 then c <- c ||| 0x400u
            cmds.Add c)
    let readSlots = [ for mi in 0 .. msgs.Length - 1 do if msgs.[mi].Read then for k in 0 .. msgs.[mi].Data.Length - 1 -> (mi, k) ]
    let mutable ci = 0
    let mutable ri = 0
    let mutable outstanding = 0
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
                let v = rd DwReg.DATA_CMD
                let (mi, k) = readSlots.[ri]
                outs.[mi].[k] <- byte v
                ri <- ri + 1
                outstanding <- outstanding - 1
                rx <- rx - 1
            let mutable txSpace = 64 - int (rd DwReg.TXFLR)
            while ci < cmds.Count && txSpace > 0 && (cmds.[ci] &&& 0x100u = 0u || outstanding < 64) do
                if cmds.[ci] &&& 0x100u <> 0u then outstanding <- outstanding + 1
                wr DwReg.DATA_CMD cmds.[ci]
                ci <- ci + 1
                txSpace <- txSpace - 1
            if raw &&& DwIntr.STOP_DET <> 0u && outstanding = 0 && ci = cmds.Count then
                rd DwReg.CLR_STOP_DET |> ignore
                fin <- Some(Ok outs)
            else clk.Advance 20_000L
    wr DwReg.ENABLE 0u
    match fin with
    | Some r -> r
    | None -> Error 0xdeadu

let le16 (v: int) = [| byte v; byte (v >>> 8) |]

[<EntryPoint>]
let main argv =
    let clk = FakeClock()
    let logs = ResizeArray<string>()
    let touchIrq = ref false
    let gesture = IO.Path.Combine(AppContext.BaseDirectory, "test.gesture")
    IO.File.WriteAllText(gesture, "start ptp 50\nrate 8\ntap 600 340 dur=16\nwait 20\nscroll2 500 200 0 64 dur=32 sep=150\n")
    let opts = { ModelOptions.defaults with GestureFile = Some gesture }
    let m = FakeHidModel(opts, clk, IrqLine.none, IrqLine.ofFn (fun l -> touchIrq.Value <- l), (fun s -> logs.Add s))
    m.Reset()
    let lp = m.Lpss
    printfn "LPSS private / identity"
    check "BAR reads ~0 in D3" (lp.ConfigWrite(0x84, 2, 3u); lp.BarRead 0xfc = 0xffffffffu)
    lp.ConfigWrite(0x84, 2, 0u)
    check "CAPS type I2C, iDMA" (lp.BarRead 0x2fc = 0u)
    check "function held in reset at POR" (lp.InReset)
    lp.BarWrite(0x204, 0u)
    lp.BarWrite(0x204, 7u)
    check "function released" (not lp.InReset)
    check "COMP_TYPE" (lp.BarRead DwReg.COMP_TYPE = 0x44570140u)
    check "COMP_PARAM_1 fifo 64" (((lp.BarRead DwReg.COMP_PARAM_1 >>> 16) &&& 0xffu) = 63u)
    check "PM cap" (lp.ConfigRead(0x80, 1) = ValueSome 1u && lp.ConfigRead(0x81, 1) = ValueSome 0x90u)
    // i2c_dw_init-ish
    lp.BarWrite(DwReg.ENABLE, 0u)
    lp.BarWrite(DwReg.FS_SCL_HCNT, 0x72u)
    lp.BarWrite(DwReg.FS_SCL_LCNT, 0xd8u)
    lp.BarWrite(DwReg.TX_TL, 32u)
    lp.BarWrite(DwReg.CON, 0x65u)
    printfn "I2C NACK on empty address"
    match xfer clk m 0x50 [ { Read = true; Data = [| 0uy |] } ] with
    | Error src -> check "7B_ADDR_NOACK" (src &&& 1u <> 0u)
    | Ok _ -> check "7B_ADDR_NOACK" false
    printfn "i2c-hid probe"
    (match xfer clk m 0x2c [ { Read = true; Data = [| 0uy |] } ] with
     | Ok _ -> check "probe read byte" true
     | Error e -> check $"probe read byte (abrt {e:x})" false)
    let hdesc =
        match xfer clk m 0x2c [ { Read = false; Data = le16 0x20 }; { Read = true; Data = Array.zeroCreate 30 } ] with
        | Ok o -> o.[1]
        | Error _ -> [||]
    check "HID descriptor length 30, bcd 1.00" (hdesc.Length = 30 && hdesc.[0] = 30uy && hdesc.[2] = 0uy && hdesc.[3] = 1uy)
    let rdLen = int hdesc.[4] ||| (int hdesc.[5] <<< 8)
    check "report descriptor length" (rdLen = (HidDesc.ofHex PtpData.xps9360Rdesc).Length)
    let maxIn = int hdesc.[10] ||| (int hdesc.[11] <<< 8)
    // SET_POWER ON, RESET
    xfer clk m 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x00uy; 0x08uy |] } ] |> ignore
    xfer clk m 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x00uy; 0x01uy |] } ] |> ignore
    check "no irq right after reset" (not touchIrq.Value)
    clk.Advance 20_000_000L
    check "reset-complete irq" touchIrq.Value
    (match xfer clk m 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] with
     | Ok o -> check "reset sentinel 0000" (o.[0].[0] = 0uy && o.[0].[1] = 0uy)
     | Error _ -> check "reset sentinel" false)
    check "irq deasserted after read" (not touchIrq.Value)
    let rdesc =
        match xfer clk m 0x2c [ { Read = false; Data = le16 0x21 }; { Read = true; Data = Array.zeroCreate rdLen } ] with
        | Ok o -> o.[1]
        | Error _ -> [||]
    check "report descriptor bytes" (rdesc = HidDesc.ofHex PtpData.xps9360Rdesc)
    // GET_REPORT feature 8 (contact max): cmd reg, [0x38][0x02], data reg
    let gr = Array.concat [ le16 0x22; [| 0x38uy; 0x02uy |]; le16 0x23 ]
    (match xfer clk m 0x2c [ { Read = false; Data = gr }; { Read = true; Data = Array.zeroCreate 5 } ] with
     | Ok o -> check "contact max 5, clickpad" (o.[1].[0] = 4uy && o.[1].[2] = 8uy && (o.[1].[3] &&& 0xfuy) = 5uy && (o.[1].[3] >>> 4) = 0uy)
     | Error _ -> check "get feature 8" false)
    // blob, report 7: 256 bytes + id + len
    let gb = Array.concat [ le16 0x22; [| 0x37uy; 0x02uy |]; le16 0x23 ]
    (match xfer clk m 0x2c [ { Read = false; Data = gb }; { Read = true; Data = Array.zeroCreate 259 } ] with
     | Ok o -> check "blob" (o.[1].[0] = 3uy && o.[1].[1] = 1uy && o.[1].[2] = 7uy && o.[1].[3] = 0xfcuy && o.[1].[258] = 0xc2uy)
     | Error _ -> check "blob" false)
    // SET_REPORT feature 4 (input mode = 3)
    let sr = Array.concat [ le16 0x22; [| 0x34uy; 0x03uy |]; le16 0x23; le16 4; [| 4uy; 3uy |] ]
    xfer clk m 0x2c [ { Read = false; Data = sr } ] |> ignore
    check "input mode ptp" (m.Ptp.Value.InputMode = 3)
    // collect input reports as an interrupt handler would
    let reports = ResizeArray<byte[]>()
    let tEnd = clk.Now + 500_000_000L
    while clk.Now < tEnd do
        if touchIrq.Value then
            match xfer clk m 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] with
            | Ok o ->
                let len = int o.[0].[0] ||| (int o.[0].[1] <<< 8)
                if len > 2 then reports.Add(o.[0].[2 .. len - 1])
            | Error _ -> ()
        else clk.Advance 500_000L
    let sent = m.Ptp.Value.FramesSent
    check $"all frames delivered ({reports.Count}/{sent})" (sent > 0 && reports.Count = sent)
    check "touch reports are id 3, 30 bytes" (reports |> Seq.forall (fun r -> r.[0] = 3uy && r.Length = 30))
    if reports.Count > 0 then
        let r = reports.[0]
        let x = int r.[2] ||| (int r.[3] <<< 8)
        let y = int r.[4] ||| (int r.[5] <<< 8)
        check $"first frame tip/conf + x,y ({x},{y}) count={r.[28]}" ((r.[1] &&& 3uy) = 3uy && x = 600 && y = 340 && r.[28] = 1uy)
    check "model passed" m.Passed
    printfn "%s" (m.Summary())

    // Hybrid PTP: a two-finger scan must travel as two separate IRQ
    // reports, also on lift, even though only one finger fits per packet.
    let hybrid = HidDesc.ofHex """
        05 0d 09 05 a1 01 85 03 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02
        95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10
        95 01 09 30 81 02 26 a8 02 09 31 81 02 c0 05 0d 27 ff ff 00 00 09 56 81 02
        09 54 25 7f 75 08 81 02 85 1f 09 55 25 05 b1 02 c0
        05 0d 09 0e a1 01 85 24 09 52 25 03 b1 02 c0"""
    let hclk = FakeClock()
    let hp = PtpTouchpad({ Rdesc = hybrid; VendorId = 1us; ProductId = 2us; VersionId = 1us
                           MaxContacts = 5; PadType = 0; Blob = [||]
                           Script = Some (Gesture.parse "start ptp 0\nrate 8\ntap2 600 340 dur=8 sep=200") },
                         hclk, ignore) :> IHidFunction
    let parts = ResizeArray<byte[]>()
    hp.Attach parts.Add
    hp.SetReport(ReportKind.Feature, 0x24, [| 0x24uy; 3uy |])
    hclk.Advance 32_000_000L
    let pairs =
        parts |> Seq.chunkBySize 2 |> Seq.mapi (fun i pair ->
            match pair with
            | [| a; b |] ->
                let tip = if i < 2 then 3uy else 1uy
                a.[8] = 2uy && b.[8] = 0uy && a.[1] = tip && b.[1] = (tip ||| 4uy) &&
                BitConverter.ToUInt16(a, 2) = 500us && BitConverter.ToUInt16(b, 2) = 700us &&
                BitConverter.ToUInt16(a, 6) = uint16 (i * 80) && a.[6..7] = b.[6..7]
            | _ -> false)
    check "hybrid PTP count, tracking IDs, coordinates, scan times and lifts" (parts.Count = 6 && Seq.forall id pairs)

    printfn "PCH GPIO (INTC1055) touchpad interrupt"
    let auxLine = ref false
    let glogs = ResizeArray<string>()
    let gm = FakeHidModel({ ModelOptions.defaults with IrqMode = "gpio" }, clk, IrqLine.none,
                          IrqLine.ofFn (fun l -> auxLine.Value <- l), (fun s -> glogs.Add s))
    gm.Reset()
    gm.Lpss.BarWrite(0x204, 0u)
    gm.Lpss.BarWrite(0x204, 7u)
    for (r, v) in [ DwReg.ENABLE, 0u; DwReg.FS_SCL_HCNT, 0x72u; DwReg.FS_SCL_LCNT, 0xd8u; DwReg.TX_TL, 32u; DwReg.CON, 0x65u ] do
        gm.Lpss.BarWrite(r, v)
    let rd c (off: int) = let b = Array.zeroCreate 4 in gm.AuxRead(c, uint64 off, b); BitConverter.ToUInt32(b, 0)
    let wr c (off: int) (v: uint32) = gm.AuxWrite(c, uint64 off, BitConverter.GetBytes v)
    let c, pad = PchGpioLayouts.touchpadCommunity, PchGpioLayouts.touchpadPad
    let dw0 = 0x700 + pad * 16
    check "4 community windows" (gm.AuxMmio.Length = 4 && fst gm.AuxMmio.[0] = 0xfed50000UL && snd gm.AuxMmio.[2] = 0x10000UL)
    check "REVID 0x94 (4 DW/pad), PADBAR 0x700" (rd c 0 = 0x00940000u && rd c 0xc = 0x700u)
    check "GPP_E7 host-owned, driver mode" (rd c (0x20 + (5 + 3 + 0) * 4) &&& 0xf0000000u = 0u && rd c (0xb0 + 3 * 4) = 0x80u)
    check "GPP_E7 GPIO mode, RX high when idle" (rd c dw0 &&& 0x3c02u = 0x2u)
    // pinctrl-intel irq_init: mask and clear everything
    for ci in 0 .. 3 do
        for g in 0 .. gm.Gpio.Value.Communities.[ci].Layout.Groups.Length - 1 do
            wr ci (0x120 + g * 4) 0u; wr ci (0x100 + g * 4) 0xffffu
    // irq_set_type(LEVEL_LOW): RXEVCFG=level, RXINV=1, GPIO mode, RX on, routes off
    wr c dw0 ((rd c dw0 &&& ~~~(0x3u <<< 25) &&& ~~~(0xfu <<< 17) &&& ~~~0x3c00u &&& ~~~0x200u) ||| 0x100u ||| (1u <<< 23))
    // unmask: clear status, enable
    wr c (0x100 + 3 * 4) 0x80u; wr c (0x120 + 3 * 4) (rd c (0x120 + 3 * 4) ||| 0x80u)
    check "no GPIO irq while idle" (not auxLine.Value)
    xfer clk gm 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x00uy; 0x01uy |] } ] |> ignore
    clk.Advance 20_000_000L
    check "touchpad RESET -> GPIO irq via GPI_IS" (auxLine.Value && rd c (0x100 + 3 * 4) = 0x80u && rd c dw0 &&& 2u = 0u)
    // handle_level_irq: mask (clears IS, IE=0), ack, run the i2c-hid thread, unmask
    wr c (0x100 + 3 * 4) 0x80u; wr c (0x120 + 3 * 4) 0u
    check "masked -> line drops" (not auxLine.Value)
    check "level: IS re-latches while the pad is still asserted" (rd c (0x100 + 3 * 4) = 0x80u)
    xfer clk gm 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] |> ignore
    wr c (0x100 + 3 * 4) 0x80u; wr c (0x120 + 3 * 4) 0x80u
    check "after the read: IS clear, line idle" (rd c (0x100 + 3 * 4) = 0u && not auxLine.Value && rd c dw0 &&& 2u = 2u)
    // a report queued while an (empty) input read is in flight is not lost
    let bus = gm.Lpss.Bus
    bus.Start(0x2c, true) |> ignore
    let b0 = bus.Read()
    gm.Hid.Value.QueueTestReport [| 3uy; 0uy |]
    bus.Read() |> ignore
    bus.Stop()
    check "report queued mid-read survives the empty read" (b0 = 0uy && gm.Hid.Value.Queued = 1)
    // overflow during a read drops the next-oldest report, not the one on the wire
    while gm.Hid.Value.Queued > 0 do xfer clk gm 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] |> ignore
    for k in 1 .. 16 do gm.Hid.Value.QueueTestReport [| 3uy; byte k |]
    bus.Start(0x2c, true) |> ignore
    let h0 = bus.Read()
    let h1 = bus.Read()
    let h2 = bus.Read()
    gm.Hid.Value.QueueTestReport [| 3uy; 17uy |]
    let h3 = bus.Read()
    bus.Stop()
    let next = match xfer clk gm 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] with Ok o -> int o.[0].[3] | Error _ -> -1
    check $"in-flight report kept on overflow (sent {h3}, next {next})" (h0 = 4uy && h1 = 0uy && h2 = 3uy && h3 = 1uy && next = 3 && gm.Hid.Value.Queued = 14)
    check "PADCFGLOCK clear, RO" (wr c (0x80 + 3 * 8) 0x80u; rd c (0x80 + 3 * 8) = 0u)
    check "INTSEL read-only" (wr c (dw0 + 4) 0xffu; rd c (dw0 + 4) &&& 0xffu = 0u)
    check "no GPIO lint" (glogs |> Seq.forall (fun l -> not (l.Contains "HWLINT")))
    // ---------------------------------------------------------------- ACPI EC
    printfn "EC"
    let eclk = FakeClock()
    let elogs = ResizeArray<string>()
    let mutable sciEdges = 0
    let mutable sciLevel = false
    let sciLine = IrqLine.ofFn (fun l -> (if l && not sciLevel then sciEdges <- sciEdges + 1); sciLevel <- l)
    let scriptPath = IO.Path.GetTempFileName()
    IO.File.WriteAllText(scriptPath, "start guest\nwait 10\nlid close\nwait 5\nac off\nbattery 45\nkey brightup\n")
    let em = EcModel({ EcOptions.defaults with Script = Some scriptPath }, eclk, sciLine, elogs.Add)
    let st () = em.IoRead(1, 0)
    let waitFor (f: byte -> bool) =
        let mutable n = 0
        while not (f (st ())) && n < 10000 do eclk.Advance 1000L; n <- n + 1
        f (st ())
    let ibfClear () = waitFor (fun s -> s &&& EcStatus.IBF = 0uy)
    let cmd (c: byte) = ibfClear () |> ignore; em.IoWrite(1, 0, c)
    let dat (d: byte) = ibfClear () |> ignore; em.IoWrite(0, 0, d)
    let get () = (if waitFor (fun s -> s &&& EcStatus.OBF <> 0uy) then em.IoRead(0, 0) else 0xeeuy)
    let ecRd (a: int) = cmd 0x80uy; dat (byte a); get ()
    let ecWr (a: int) (v: byte) = cmd 0x81uy; dat (byte a); dat v; ibfClear () |> ignore
    let ecQr () = cmd 0x84uy; get ()
    check "EC status idle" (st () = 0uy)
    em.IoWrite(1, 0, 0x80uy)
    check "EC command sets IBF|CMD" (st () &&& (EcStatus.IBF ||| EcStatus.CMD) = (EcStatus.IBF ||| EcStatus.CMD))
    eclk.Advance 30000L
    check "EC takes the command after the firmware latency, SCI on IBF clear" (st () = 0uy && sciEdges = 1)
    dat 0x00uy
    check "RD_EC ECVR = 1" (get () = 1uy && st () = 0uy)
    check "RD_EC lid open, AC online" (ecRd EcRam.LIDS = 1uy && ecRd EcRam.ACEX = 1uy)
    let r16 a = int (ecRd a) ||| (int (ecRd (a + 1)) <<< 8)
    check "battery 80% at boot" (r16 EcRam.BRCP * 100 / r16 EcRam.BFCC = 80)
    ecWr EcRam.ECOS 1uy
    check "WR_EC ECOS" (ecRd EcRam.ECOS = 1uy && elogs.Exists(fun l -> l.Contains "os handshake"))
    cmd 0x82uy
    check "BE_EC answers 0x90, BURST set" (get () = 0x90uy && st () &&& EcStatus.BURST <> 0uy)
    check "burst read" (ecRd EcRam.BTEX = 1uy)
    cmd 0x83uy; ibfClear () |> ignore
    check "BD_EC clears BURST" (st () &&& EcStatus.BURST = 0uy)
    check "QR_EC with nothing pending = 0" (ecQr () = 0uy)
    check "no EC lint so far" (em.Chip.Lints = 0)
    let edges0 = sciEdges
    ecWr EcRam.HTRG 0xA5uy
    eclk.Advance 11_000_000L
    check "script: lid close sets SCI_EVT and an SCI" (st () &&& EcStatus.SCI_EVT <> 0uy && sciEdges > edges0 + 3)
    check "LIDS reads closed before the query" (ecRd EcRam.LIDS = 0uy)
    check "QR_EC -> 0x10" (ecQr () = 0x10uy && st () &&& EcStatus.SCI_EVT = 0uy)
    eclk.Advance 10_000_000L
    let q1 = ecQr ()
    check "SCI_EVT re-set while events remain" (st () &&& EcStatus.SCI_EVT <> 0uy)
    let q2 = ecQr ()
    let q3 = ecQr ()
    check $"queries in order 0x11 0x12 0x14 (got {q1:x2} {q2:x2} {q3:x2})" (q1 = 0x11uy && q2 = 0x12uy && q3 = 0x14uy)
    check "no SCI_EVT after the last query" (st () &&& EcStatus.SCI_EVT = 0uy && ecQr () = 0uy)
    check "on battery: discharging, 45%" (ecRd EcRam.ACEX = 0uy && ecRd EcRam.BSTS = 1uy && r16 EcRam.BRCP * 100 / r16 EcRam.BFCC = 45 && r16 EcRam.BRTE = 7500)
    check "script done byte" (ecRd EcRam.HDON = 0x5Auy)
    ecWr EcRam.BSTS 0uy
    check "write to EC-owned byte is a lint" (em.Chip.Lints = 1)
    em.IoWrite(1, 0, 0x80uy); em.IoWrite(0, 0, 0x00uy)
    check "write while IBF=1 is a lint" (em.Chip.Lints = 2)
    eclk.Advance 100_000L
    check "ctl status / unknown" (em.Control "status" = 0 && em.Control "lid sideways" = 1 && em.Control "key power" = 0)
    IO.File.Delete scriptPath
    printfn "ELAN touchpad (native elan_i2c protocol)"
    let eIrq = ref false
    let elogs = ResizeArray<string>()
    let egest = IO.Path.Combine(AppContext.BaseDirectory, "elan.gesture")
    IO.File.WriteAllText(egest, "start ptp 50\nrate 8\ntap 600 340 dur=16\nwait 20\nscroll2 500 200 0 64 dur=32 sep=150\n")
    let elm = FakeHidModel({ ModelOptions.defaults with Pad = "elan"; GestureFile = Some egest }, clk, IrqLine.none,
                           IrqLine.ofFn (fun l -> eIrq.Value <- l), (fun s -> elogs.Add s))
    elm.Reset()
    elm.Lpss.BarWrite(0x204, 0u)
    elm.Lpss.BarWrite(0x204, 7u)
    for (r, v) in [ DwReg.ENABLE, 0u; DwReg.FS_SCL_HCNT, 0x72u; DwReg.FS_SCL_LCNT, 0xd8u; DwReg.TX_TL, 32u; DwReg.CON, 0x65u ] do
        elm.Lpss.BarWrite(r, v)
    let ea = 0x15
    let ecmd reg n =
        match xfer clk elm ea [ { Read = false; Data = le16 reg }; { Read = true; Data = Array.zeroCreate n } ] with
        | Ok o -> o.[1]
        | Error _ -> [||]
    let ewr reg v = xfer clk elm ea [ { Read = false; Data = Array.append (le16 reg) (le16 v) } ] |> ignore
    check "no i2c-hid device at 0x2c" (match xfer clk elm 0x2c [ { Read = true; Data = [| 0uy |] } ] with Error _ -> true | Ok _ -> false)
    check "smbus read byte ACKs" (match xfer clk elm ea [ { Read = true; Data = [| 0uy |] } ] with Ok _ -> true | Error _ -> false)
    ewr 0x0005 0x0100
    check "no irq during reset" (not eIrq.Value)
    clk.Advance 40_000_000L
    check "reset ack irq" eIrq.Value
    (match xfer clk elm ea [ { Read = true; Data = Array.zeroCreate 2 } ] with
     | Ok o -> check "reset ack 0000" (o.[0] = [| 0uy; 0uy |])
     | Error _ -> check "reset ack" false)
    check "irq drops after ack" (not eIrq.Value)
    let dd = ecmd 0x0001 30
    check "device descriptor 30 bytes, 04f3" (dd.Length = 30 && dd.[0] = 30uy && dd.[20] = 0xf3uy && dd.[21] = 0x04uy)
    check "report descriptor 158" ((ecmd 0x0002 158).Length = 158)
    let r16 reg = let b = ecmd reg 2 in int b.[0] ||| (int b.[1] <<< 8)
    check "pattern 1" ((ecmd 0x0100 2).[1] = 1uy)
    check "ic type 0x0d (BE)" (let b = ecmd 0x0103 2 in b.[0] = 0uy && b.[1] = 0x0duy)
    check "max x/y" (r16 0x0106 = 3200 && r16 0x0107 = 2198)
    check "clickpad bit" ((ecmd 0x0104 2).[0] &&& 0x10uy <> 0uy)
    ewr 0x0300 0x0001
    let ereports = ResizeArray<byte[]>()
    let collect (ms: int64) =
        let tEnd = clk.Now + ms * 1_000_000L
        while clk.Now < tEnd do
            if eIrq.Value then
                match xfer clk elm ea [ { Read = true; Data = Array.zeroCreate 34 } ] with
                | Ok o -> ereports.Add o.[0]
                | Error _ -> ()
            else clk.Advance 500_000L
    // suspend right after probe: the script start is cancelled, resume re-arms it
    collect 10L
    ewr 0x0307 0x0001
    check "power off" (elm.Elan.Value.Stats.PowerOff = 1)
    collect 100L
    check "nothing while powered off" (ereports.Count = 0 && not elm.Elan.Value.Started)
    ewr 0x0307 0x0000
    ewr 0x0005 0x0100
    clk.Advance 40_000_000L
    (match xfer clk elm ea [ { Read = true; Data = Array.zeroCreate 2 } ] with
     | Ok o -> check "resume: reset ack" (o.[0] = [| 0uy; 0uy |])
     | Error _ -> check "resume: reset ack" false)
    ewr 0x0300 0x0001
    collect 500L
    let esent = elm.Elan.Value.FramesSent
    check $"all frames delivered ({ereports.Count}/{esent})" (esent > 0 && ereports.Count = esent)
    check "reports: 34 bytes, id 0x5d" (ereports |> Seq.forall (fun r -> r.Length = 34 && r.[0] = 34uy && r.[2] = 0x5duy))
    if ereports.Count > 0 then
        let r = ereports.[0]
        let x = ((int r.[4] &&& 0xf0) <<< 4) ||| int r.[5]
        let y = 2198 - (((int r.[4] &&& 0x0f) <<< 8) ||| int r.[6])
        check $"first frame finger 0 at ({x},{y})" (r.[3] = 0x08uy && x = 600 && y = 340)
    check "two-finger frame has fingers 0 and 1" (ereports |> Seq.exists (fun r -> r.[3] &&& 0xf8uy = 0x18uy))
    check "unknown register reads FF FF" (r16 0x0999 = 0xffff)
    // ELAN D0 -> D3 -> D0 double suspend/resume idempotence
    ewr 0x0307 0x0001
    ewr 0x0307 0x0001
    ewr 0x0307 0x0000
    ewr 0x0005 0x0100
    clk.Advance 40_000_000L
    (match xfer clk elm ea [ { Read = true; Data = Array.zeroCreate 2 } ] with
     | Ok o -> check "elan second D3->D0 resume ack" (o.[0] = [| 0uy; 0uy |])
     | Error _ -> check "elan second D3->D0 resume ack" false)
    // LPSS D0 -> D3 -> D0 power-state transition (No_Soft_Reset = 0): triggers internal reset
    elm.Lpss.ConfigWrite(0x84, 2, 3u)
    let barInD3 = elm.Lpss.BarRead DwReg.COMP_TYPE
    elm.Lpss.ConfigWrite(0x84, 2, 0u)
    let inResetAfterD0 = elm.Lpss.InReset
    let compInReset = elm.Lpss.BarRead DwReg.COMP_TYPE
    elm.Lpss.BarWrite(0x204, 7u)
    let barAfterRelease = elm.Lpss.BarRead DwReg.COMP_TYPE
    check "LPSS D0->D3->D0 resets then restores COMP_TYPE on reset release"
        (barInD3 = 0xffffffffu && inResetAfterD0 && compInReset = 0u && barAfterRelease = 0x44570140u)
    // i2c-hid SET_POWER SLEEP -> ON -> RESET clears queued reports cleanly
    let pOn0 = gm.Hid.Value.Stats.SetPowerOn
    let pSleep0 = gm.Hid.Value.Stats.SetPowerSleep
    gm.Hid.Value.QueueTestReport [| 3uy; 0x77uy |]
    xfer clk gm 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x01uy; 0x08uy |] } ] |> ignore
    xfer clk gm 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x00uy; 0x08uy |] } ] |> ignore
    check "i2c-hid SET_POWER SLEEP->ON increments stats"
        (gm.Hid.Value.Stats.SetPowerSleep = pSleep0 + 1 && gm.Hid.Value.Stats.SetPowerOn = pOn0 + 1)
    xfer clk gm 0x2c [ { Read = false; Data = Array.append (le16 0x22) [| 0x00uy; 0x01uy |] } ] |> ignore
    clk.Advance 20_000_000L
    (match xfer clk gm 0x2c [ { Read = true; Data = Array.zeroCreate maxIn } ] with
     | Ok o -> check "i2c-hid post-wake RESET returns sentinel 0000" (o.[0].[0] = 0uy && o.[0].[1] = 0uy && gm.Hid.Value.Queued = 0)
     | Error _ -> check "i2c-hid post-wake RESET returns sentinel 0000" false)
    check "elan model passed" elm.Passed
    // Unsupported D1 transition is rejected with lint and keeps D0.
    let lintBeforeD1 = elm.Lpss.Lint
    elm.Lpss.ConfigWrite(0x84, 2, 1u)
    check "LPSS rejects unsupported D1 with lint" (elm.Lpss.PowerState = 0 && elm.Lpss.Lint = lintBeforeD1 + 1)
    printfn "%s" (elm.Summary())
    for l in elogs do if l.Contains "HWLINT" then printfn "    %s" l
    printfn "%s" (em.Summary())
    printfn "%s" (gm.Summary())
    for l in logs do if l.Contains "HWLINT" then printfn "    %s" l
    if failures = 0 then printfn "ALL OK" else printfn "%d FAILURES" failures
    if failures = 0 then 0 else 1
