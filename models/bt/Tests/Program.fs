/// fakebt unit tests: Core 5.3 Vol 3 Part H Appendix D crypto sample data,
/// and two controllers on one Air medium (inquiry, BR/EDR connect, LE
/// advertise / scan / connect).  `dotnet run`: exit 0 iff all pass.
module FakeBt.Tests.Program

open System
open FakeBt

let mutable failures = 0
let check (name: string) (ok: bool) (detail: string) =
    if not ok then failures <- failures + 1
    Console.WriteLine((if ok then "PASS " else "FAIL ") + name + (if ok then "" else "  " + detail))
let eqHex name (got: byte[]) (want: string) =
    let w = want.Replace(" ", "").ToLowerInvariant()
    check name (Hex.str got = w) ($"got {Hex.str got} want {w}")

let h = Hex.parse

/// Vectors: Linux v7.0 net/bluetooth/smp.c (test_ah, test_c1, test_s1,
/// test_f4, test_f5, test_f6, test_g2, test_h6) and net/bluetooth/selftest.c
/// (test_ecdh: priv/pub/dhkey sets 1-3), extracted verbatim into
/// KernelVectors.gen.fs by harness/kvectors2fs.py.  The kernel stores them
/// little endian; Bt.* take MSB-first, hence the reversals.
let crypto () =
    let r = Bt.rev
    let pad16 (b: byte[]) = Array.append b (Array.zeroCreate (16 - b.Length))
    let eqLe name (got: byte[]) (wantLe: byte[]) = eqHex name got (Hex.str (r wantLe))
    eqLe "ah (smp.c test_ah)" (Bt.ah (r KernelVectors.test_ah_irk) (r KernelVectors.test_ah_r)) KernelVectors.test_ah_exp
    eqLe "c1 (smp.c test_c1)"
        (Bt.c1 (r KernelVectors.test_c1_k) (r KernelVectors.test_c1_r) (r KernelVectors.test_c1_pres) (r KernelVectors.test_c1_preq)
               KernelVectors.test_c1_iat (r KernelVectors.test_c1_ia) KernelVectors.test_c1_rat (r KernelVectors.test_c1_ra))
        KernelVectors.test_c1_exp
    eqLe "s1 (smp.c test_s1)"
        (Bt.s1 (r KernelVectors.test_s1_k) (r (pad16 KernelVectors.test_s1_r1)) (r (pad16 KernelVectors.test_s1_r2)))
        KernelVectors.test_s1_exp
    eqLe "f4 (smp.c test_f4)"
        (Bt.f4 (r KernelVectors.test_f4_u) (r KernelVectors.test_f4_v) (r KernelVectors.test_f4_x) KernelVectors.test_f4_z)
        KernelVectors.test_f4_exp
    let (mac, ltk) = Bt.f5 (r KernelVectors.test_f5_w) (r KernelVectors.test_f5_n1) (r KernelVectors.test_f5_n2)
                           (r KernelVectors.test_f5_a1) (r KernelVectors.test_f5_a2)
    eqLe "f5 mackey (smp.c test_f5)" mac KernelVectors.test_f5_exp_mackey
    eqLe "f5 ltk (smp.c test_f5)" ltk KernelVectors.test_f5_exp_ltk
    eqLe "f6 (smp.c test_f6)"
        (Bt.f6 (r KernelVectors.test_f6_w) (r KernelVectors.test_f6_n1) (r KernelVectors.test_f6_n2) (r KernelVectors.test_f6_r)
               (r KernelVectors.test_f6_io_cap) (r KernelVectors.test_f6_a1) (r KernelVectors.test_f6_a2))
        KernelVectors.test_f6_exp
    let g = Bt.g2 (r KernelVectors.test_g2_u) (r KernelVectors.test_g2_v) (r KernelVectors.test_g2_x) (r KernelVectors.test_g2_y)
    check "g2 (smp.c test_g2)" (g % 1000000u = KernelVectors.test_g2_exp_val) ($"got {g % 1000000u}")
    eqLe "h6 (smp.c test_h6)" (Bt.h6 (r KernelVectors.test_h6_w) (r KernelVectors.test_h6_key_id)) KernelVectors.test_h6_exp
    // ECDH (selftest.c test_ecdh): public keys from private, and both DH directions
    let ecdh n (privA: byte[]) (pubA: byte[]) (privB: byte[]) (pubB: byte[]) (dh: byte[]) =
        let x (p: byte[]) = r p.[0..31]
        let y (p: byte[]) = r p.[32..63]
        let ka = P256Key(r privA)
        let kb = P256Key(r privB)
        check ($"ecdh {n} pub A") (ka.X = x pubA && ka.Y = y pubA) ""
        check ($"ecdh {n} pub B") (kb.X = x pubB && kb.Y = y pubB) ""
        match ka.DhKey(x pubB, y pubB), kb.DhKey(x pubA, y pubA) with
        | Some d1, Some d2 -> check ($"ecdh {n} dhkey (selftest.c test_ecdh)") (d1 = r dh && d2 = r dh) ($"got {Hex.str d1}")
        | _ -> check ($"ecdh {n} dhkey") false "point rejected"
    ecdh 1 KernelVectors.priv_a_1 KernelVectors.pub_a_1 KernelVectors.priv_b_1 KernelVectors.pub_b_1 KernelVectors.dhkey_1
    ecdh 2 KernelVectors.priv_a_2 KernelVectors.pub_a_2 KernelVectors.priv_b_2 KernelVectors.pub_b_2 KernelVectors.dhkey_2
    ecdh 3 KernelVectors.priv_a_3 KernelVectors.pub_a_3 KernelVectors.priv_a_3 KernelVectors.pub_a_3 KernelVectors.dhkey_3
    let k1 = P256Key(r KernelVectors.priv_a_1)
    check "p256 rejects off-curve" ((k1.DhKey(k1.X, Array.zeroCreate 32)).IsNone) "accepted"

/// Collects a controller's events.
type Host(name: string, ctl: Controller) =
    let events = Collections.Generic.List<byte[]>()
    do ctl.OnEvent <- fun e -> events.Add e
    member _.Events = events
    member _.Cmd(op: int, pars: byte[]) =
        ctl.Command(Array.concat [ Le.b16 op; [| byte pars.Length |]; pars ])
    member _.Has(code: int) = events |> Seq.exists (fun e -> int e.[0] = code)
    member _.HasLe(sub: int) = events |> Seq.exists (fun e -> e.[0] = 0x3Euy && int e.[2] = sub)
    member _.Find(code: int) = events |> Seq.tryFind (fun e -> int e.[0] = code)
    member _.FindLe(sub: int) = events |> Seq.tryFind (fun e -> e.[0] = 0x3Euy && int e.[2] = sub)
    member _.Status(op: int) =
        events |> Seq.tryPick (fun e ->
            if e.[0] = 0x0Euy && Le.u16 e 3 = op then Some e.[5]
            elif e.[0] = 0x0Fuy && Le.u16 e 4 = op then Some e.[2]
            else None)

let radio () =
    let clock = ManualClock()
    let lines = Collections.Generic.List<string>()
    let log l (m: string) = lines.Add m
    let medium = AirMedium(clock, { new IAirLog with member _.Log(l, m) = log l m })
    let mk name (addr: string) =
        let c = Controller(name, Chips.ax211Ident, Addr.parse addr, clock, medium, log)
        medium.Attach c
        let hst = Host(name, c)
        hst.Cmd(Op.Reset, [||])
        hst.Cmd(Op.SetEventMask, [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xBFuy; 0x3Duy |])
        hst.Cmd(Op.LeSetEventMask, [| 0xFFuy; 0xFFuy; 0x0Fuy; 0uy; 0uy; 0uy; 0uy; 0uy |])
        c, hst
    let ca, a = mk "A" "00:1B:DC:00:00:0A"
    let cb, b = mk "B" "00:1B:DC:00:00:0B"
    clock.Advance 1_000_000L
    check "reset ok" (a.Status Op.Reset = Some 0uy) "no CC"
    // ---- inquiry
    b.Cmd(Op.WriteScanEnable, [| 3uy |])
    a.Cmd(Op.Inquiry, [| 0x33uy; 0x8Buy; 0x9Euy; 2uy; 0uy |])
    clock.Advance 3_000_000_000L
    let found = a.Events |> Seq.exists (fun e -> (e.[0] = 0x02uy || e.[0] = 0x22uy || e.[0] = 0x2Fuy) && Addr.eq (Le.sub e 3 6) cb.Address)
    check "inquiry finds peer" found ($"{a.Events.Count} events")
    check "inquiry complete" (a.Has 0x01) ""
    // ---- BR/EDR connect
    a.Cmd(Op.CreateConn, Array.concat [ cb.Address; Le.b16 0xCC18; [| 1uy; 0uy |]; Le.b16 0; [| 1uy |] ])
    clock.Advance 50_000_000L
    match b.Find 0x04 with
    | Some _ -> b.Cmd(Op.AcceptConnReq, Array.append ca.Address [| 1uy |])
    | None -> check "conn request" false "B got no Connection Request"
    clock.Advance 200_000_000L
    let ok e = match e with Some (ev: byte[]) -> ev.[2] = 0uy | None -> false
    check "BR/EDR conn complete A" (ok (a.Find 0x03)) ""
    check "BR/EDR conn complete B" (ok (b.Find 0x03)) ""
    // ---- LE advertise / scan / connect
    b.Cmd(Op.LeSetAdvParam, Array.concat [ Le.b16 0x30; Le.b16 0x30; [| 0uy; 0uy; 0uy |]; Array.zeroCreate 6; [| 7uy; 0uy |] ])
    let ad = Array.concat [ [| 2uy; 1uy; 6uy; 5uy; 9uy |]; "peer"B ]
    b.Cmd(Op.LeSetAdvData, Array.concat [ [| byte ad.Length |]; ad; Array.zeroCreate (31 - ad.Length) ])
    b.Cmd(Op.LeSetAdvEnable, [| 1uy |])
    a.Cmd(Op.LeSetScanParam, Array.concat [ [| 1uy |]; Le.b16 0x60; Le.b16 0x30; [| 0uy; 0uy |] ])
    a.Cmd(Op.LeSetScanEnable, [| 1uy; 1uy |])
    clock.Advance 500_000_000L
    check "LE scan sees advertiser" (a.HasLe 0x02) ""
    a.Cmd(Op.LeSetScanEnable, [| 0uy; 0uy |])
    // as Linux does at init: suggested default data length = controller maximum
    a.Cmd(Op.LeWriteDefDataLen, Array.append (Le.b16 251) (Le.b16 2120))
    b.Cmd(Op.LeWriteDefDataLen, Array.append (Le.b16 251) (Le.b16 2120))
    a.Cmd(Op.LeCreateConn, Array.concat [ Le.b16 0x60; Le.b16 0x30; [| 0uy; 0uy |]; cb.Address; [| 0uy |]
                                          Le.b16 0x18; Le.b16 0x28; Le.b16 0; Le.b16 0x2A; Le.b16 0; Le.b16 0 ])
    clock.Advance 500_000_000L
    let leOk (h: Host) =
        match h.FindLe 0x01 |> Option.orElse (h.FindLe 0x0A) with
        | Some e -> e.[3] = 0uy
        | None -> false
    check "LE conn complete central" (leOk a) ""
    check "LE conn complete peripheral" (leOk b) ""
    check "Data Length Change" (a.HasLe 0x07 && b.HasLe 0x07) ""

let usbDevice () =
    let clock = ManualClock()
    let logs = Collections.Generic.List<string>()
    let log _ (m: string) = logs.Add m
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, m) = logs.Add m })
    let ctl = Controller("USB", Chips.ax211Ident, Addr.parse "00:1B:DC:00:00:0C", clock, medium, log)
    medium.Attach ctl
    let wakes = Collections.Generic.List<int>()
    let host =
        { new IUsbHost with
            member _.Wakeup ep = wakes.Add ep
            member _.SetAttached _ = ()
            member _.RemoteWakeup() = () }
    let desc : Descriptors =
        { Device = FakeBt.Profiles.Ax211Bt.device
          Config = FakeBt.Profiles.Ax211Bt.config
          Bos = FakeBt.Profiles.Ax211Bt.bos
          Strings = []
          Speedmask = 1 <<< 1 }
    let dev = BtUsbDevice(desc, ctl, host, log)
    let setup bm req v i l =
        [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]
    let ctrl bm req v i (data: byte[]) = dev.Control(setup bm req v i data.Length, data, data.Length)
    // Standard GET_DESCRIPTOR + invalid SET_CONFIGURATION / SET_INTERFACE
    let descBuf = Array.zeroCreate<byte> 18
    check "usb GET_DESCRIPTOR device" (dev.Control(setup 0x80 0x06 0x0100 0 18, descBuf, 18) = 18 && descBuf.[0] = 18uy) ""
    check "usb invalid SET_CONFIGURATION stalls" (ctrl 0x00 0x09 9 0 [||] = UsbRc.STALL) ""
    check "usb SET_INTERFACE before config stalls" (ctrl 0x01 0x0B 0 1 [||] = UsbRc.STALL) ""
    check "usb SET_CONFIGURATION 1" (ctrl 0x00 0x09 1 0 [||] = 0 && dev.Configuration = 1) ""
    // Valid HCI Reset over EP0 class request delivers Command Complete on intr IN
    check "usb HCI Reset over EP0" (ctrl 0x20 0x00 0 0 [| 0x03uy; 0x0Cuy; 0x00uy |] = 0) ""
    let ev = Array.zeroCreate<byte> 64
    let en = dev.DataIn(0x81, ev, ev.Length)
    check "usb intr IN returns Command Complete" (en = 6 && ev.[0] = 0x0Euy && ev.[3] = 0x03uy && ev.[4] = 0x0Cuy && ev.[5] = 0uy) ""
    // Halt endpoint -> DataIn/DataOut stall; PortReset clears halt and config
    check "usb SET_FEATURE ENDPOINT_HALT" (ctrl 0x02 0x03 0 0x81 [||] = 0) ""
    check "usb halted EP stalls" (dev.DataIn(0x81, ev, ev.Length) = UsbRc.STALL) ""
    dev.PortReset()
    check "usb PortReset clears config" (dev.Configuration = 0) ""
    check "usb PortReset clears halt (NAKs idle)" (dev.DataIn(0x81, ev, ev.Length) = UsbRc.NAK) ""
    // Reconfigure, feed partial ACL fragment, detach, verify clean state
    check "usb reconfigure after reset" (ctrl 0x00 0x09 1 0 [||] = 0) ""
    check "usb SET_FEATURE remote wakeup" (ctrl 0x00 0x03 1 0 [||] = 0) ""
    check "usb partial ACL OUT accepted" (dev.DataOut(0x02, [| 0x01uy; 0x00uy |], 2) = 2) ""
    check "usb HCI Reset queues event before detach" (ctrl 0x20 0x00 0 0 [| 0x03uy; 0x0Cuy; 0x00uy |] = 0) ""
    dev.Detached()
    check "usb Detached clears config" (dev.Configuration = 0) ""
    check "usb Detached clears queued events" (dev.DataIn(0x81, ev, ev.Length) = UsbRc.NAK) ""
    // Malformed HCI command increments lint counter
    let lint0 = dev.Lint
    check "usb malformed HCI command lints" (ctrl 0x20 0x00 0 0 [| 0x03uy; 0x0Cuy; 0x05uy |] = 0 && dev.Lint = lint0 + 1) ""
    // Drain command complete event left by malformed reset command, verify GET_STATUS & CLEAR_FEATURE
    dev.DataIn(0x81, ev, ev.Length) |> ignore
    let st = Array.zeroCreate<byte> 2
    check "usb SET_CONFIGURATION 1 for status/alt tests" (ctrl 0x00 0x09 1 0 [||] = 0) ""
    check "usb SET_FEATURE remote wakeup -> GET_STATUS bit 1"
        (ctrl 0x00 0x03 1 0 [||] = 0 && dev.Control(setup 0x80 0x00 0 0 2, st, 2) = 2 && (st.[0] &&& 0x02uy) = 0x02uy) ""
    check "usb CLEAR_FEATURE remote wakeup -> GET_STATUS clears bit 1"
        (ctrl 0x00 0x01 1 0 [||] = 0 && dev.Control(setup 0x80 0x00 0 0 2, st, 2) = 2 && (st.[0] &&& 0x02uy) = 0uy) ""
    check "usb SET_FEATURE ENDPOINT_HALT -> GET_STATUS bit 0"
        (ctrl 0x02 0x03 0 0x81 [||] = 0 && dev.Control(setup 0x82 0x00 0 0x81 2, st, 2) = 2 && st.[0] = 1uy) ""
    check "usb CLEAR_FEATURE ENDPOINT_HALT restores NAK"
        (ctrl 0x02 0x01 0 0x81 [||] = 0 && dev.Control(setup 0x82 0x00 0 0x81 2, st, 2) = 2 && st.[0] = 0uy && dev.DataIn(0x81, ev, ev.Length) = UsbRc.NAK) ""
    // SET_INTERFACE / GET_INTERFACE + invalid alt stall + Detached clears altSetting
    let alt = Array.zeroCreate<byte> 1
    check "usb SET_INTERFACE invalid alt stalls" (ctrl 0x01 0x0B 99 1 [||] = UsbRc.STALL) ""
    check "usb SET_INTERFACE (1, 0) + GET_INTERFACE"
        (ctrl 0x01 0x0B 0 1 [||] = 0 && dev.Control(setup 0x81 0x0A 0 1 1, alt, 1) = 1 && alt.[0] = 0uy) ""
    // Partial intr IN read + BulkEvent queued, then Detached clears both cleanly
    check "usb HCI Reset for partial intr IN" (ctrl 0x20 0x00 0 0 [| 0x03uy; 0x0Cuy; 0x00uy |] = 0) ""
    let part = Array.zeroCreate<byte> 2
    check "usb partial intr IN reads first 2 bytes" (dev.DataIn(0x81, part, 2) = 2 && part.[0] = 0x0Euy && part.[1] = 4uy) ""
    dev.BulkEvent [| 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |]
    check "usb partial bulk IN reads first 2 bytes" (dev.DataIn(0x82, part, 2) = 2 && part = [| 0xAAuy; 0xBBuy |]) ""
    dev.Detached()
    check "usb Detached clears partial intr IN state" (dev.DataIn(0x81, ev, ev.Length) = UsbRc.NAK) ""
    check "usb Detached clears remaining bulk IN state" (dev.DataIn(0x82, ev, ev.Length) = UsbRc.NAK) ""
    // Full controller re-init after Detached: reconfigure, Reset, Read Local Version, Read BD_ADDR
    check "usb re-init SET_CONFIGURATION 1" (ctrl 0x00 0x09 1 0 [||] = 0 && dev.Configuration = 1) ""
    check "usb re-init GET_INTERFACE is 0" (dev.Control(setup 0x81 0x0A 0 1 1, alt, 1) = 1 && alt.[0] = 0uy) ""
    check "usb re-init HCI Reset" (ctrl 0x20 0x00 0 0 [| 0x03uy; 0x0Cuy; 0x00uy |] = 0) ""
    let rn = dev.DataIn(0x81, ev, ev.Length)
    check "usb re-init Reset Command Complete ok" (rn = 6 && ev.[0] = 0x0Euy && ev.[3] = 0x03uy && ev.[4] = 0x0Cuy && ev.[5] = 0uy) ""
    check "usb re-init Read Local Version" (ctrl 0x20 0x00 0 0 [| 0x01uy; 0x10uy; 0x00uy |] = 0) ""
    let vn = dev.DataIn(0x81, ev, ev.Length)
    check "usb re-init Read Local Version ok" (vn = 14 && ev.[0] = 0x0Euy && ev.[3] = 0x01uy && ev.[4] = 0x10uy && ev.[5] = 0uy) ""
    check "usb re-init Read BD_ADDR" (ctrl 0x20 0x00 0 0 [| 0x09uy; 0x10uy; 0x00uy |] = 0) ""
    let an = dev.DataIn(0x81, ev, ev.Length)
    check "usb re-init Read BD_ADDR matches controller"
        (an = 12 && ev.[0] = 0x0Euy && ev.[3] = 0x09uy && ev.[4] = 0x10uy && ev.[5] = 0uy && Addr.eq (Le.sub ev 6 6) ctl.Address) ""
    // GET_DESCRIPTOR BOS + invalid string descriptor index stall
    let bosBuf = Array.zeroCreate<byte> 5
    check "usb GET_DESCRIPTOR BOS header" (dev.Control(setup 0x80 0x06 0x0F00 0 5, bosBuf, 5) = 5 && bosBuf.[1] = 0x0Fuy) ""
    check "usb GET_DESCRIPTOR missing string stalls" (dev.Control(setup 0x80 0x06 0x0399 0x0409 16, descBuf, 16) = UsbRc.STALL) ""
    // Unconfigured SET_CONFIGURATION 0 clears alt setting & halts cleanly
    check "usb SET_INTERFACE (1,0) before unconfigure" (ctrl 0x01 0x0B 0 1 [||] = 0) ""
    check "usb SET_FEATURE ENDPOINT_HALT on bulk IN/OUT"
        (ctrl 0x02 0x03 0 0x82 [||] = 0 && ctrl 0x02 0x03 0 0x02 [||] = 0 &&
         dev.DataIn(0x82, ev, ev.Length) = UsbRc.STALL && dev.DataOut(0x02, [| 0x01uy |], 1) = UsbRc.STALL) ""
    check "usb CLEAR_FEATURE ENDPOINT_HALT restores bulk IN"
        (ctrl 0x02 0x01 0 0x82 [||] = 0 && dev.DataIn(0x82, ev, ev.Length) = UsbRc.NAK) ""
    check "usb SET_CONFIGURATION 0 clears config and bulk OUT halt"
        (ctrl 0x00 0x09 0 0 [||] = 0 && dev.Configuration = 0 &&
         dev.Control(setup 0x82 0x00 0 0x02 2, st, 2) = 2 && st.[0] = 0uy) ""
    // Double Detached() is idempotent and empty HCI command lints cleanly
    dev.Detached()
    dev.Detached()
    let lint1 = dev.Lint
    check "usb empty HCI command lints without throwing" (ctrl 0x20 0x00 0 0 [||] = 0 && dev.Lint = lint1 + 1) ""
    check "usb unexpected control request stalls and lints"
        (let l = dev.Lint in dev.Control(setup 0x40 0xFE 0 0 0, [||], 0) = UsbRc.STALL && dev.Lint = l + 1) ""

let negativeFraming () =
    // Exact mirrors of drivers/usb/bt_usb.fs pure framing checks for transport negative tests.
    let btHciEventLen (paramLen: int) = if paramLen < 0 || paramLen > 255 then -1 else 2 + paramLen
    let btHciCmdReplyValid (code: int) (n: int) =
        if code = 0x0E then n >= 5 && n <= 257
        elif code = 0x0F then n = 6
        else true
    let btAclFrameLen (aclLen: int) (maxBytes: int) =
        if aclLen < 0 then -1
        else
            let total = 4 + aclLen
            if total > maxBytes then -1 else total
    let btL2capFrameValid (totalLen: int) (l2capLen: int) =
        totalLen >= 8 && l2capLen >= 0 && l2capLen = totalLen - 8
    let btL2capSigAdvance (pos: int) (sigLen: int) (totalLen: int) =
        if pos < 8 || sigLen < 0 || pos + 4 > totalLen then -1
        elif sigLen > totalLen - (pos + 4) then -1
        else pos + 4 + sigLen

    let clock = ManualClock()
    let logs = Collections.Generic.List<string>()
    let log _ (m: string) = logs.Add m
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, m) = logs.Add m })
    let ctl = Controller("NEG", Chips.ax211Ident, Addr.parse "00:1B:DC:00:00:0D", clock, medium, log)
    medium.Attach ctl
    let host =
        { new IUsbHost with
            member _.Wakeup _ = ()
            member _.SetAttached _ = ()
            member _.RemoteWakeup() = () }
    let desc : Descriptors =
        { Device = FakeBt.Profiles.Ax211Bt.device
          Config = FakeBt.Profiles.Ax211Bt.config
          Bos = FakeBt.Profiles.Ax211Bt.bos
          Strings = []
          Speedmask = 1 <<< 1 }
    let dev = BtUsbDevice(desc, ctl, host, log)
    let setup bm req v i l =
        [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]
    let ctrl bm req v i (data: byte[]) = dev.Control(setup bm req v i data.Length, data, data.Length)
    check "neg SET_CONFIGURATION 1" (ctrl 0x00 0x09 1 0 [||] = 0) ""

    // 1. Malformed / truncated HCI events (0x0E len 4, 0x0F len 5 and 7, oversized 0x0E len 258)
    let rx = Array.zeroCreate<byte> 300
    let ccLen4 = [| 0x0Euy; 0x02uy; 0x01uy; 0x03uy |]
    let csLen5 = [| 0x0Fuy; 0x03uy; 0x00uy; 0x01uy; 0x05uy |]
    let csLen7 = [| 0x0Fuy; 0x05uy; 0x00uy; 0x01uy; 0x05uy; 0x04uy; 0xFFuy |]
    let ccOver = Array.init 258 (fun i -> if i = 0 then 0x0Euy elif i = 1 then 0xFFuy else 0uy)
    for ev in [ ccLen4; csLen5; csLen7; ccOver ] do ctl.OnEvent ev
    let n1 = dev.DataIn(0x81, rx, rx.Length)
    check "neg intr IN delivers truncated 0x0E (len=4) rejected by framing"
        (n1 = 4 && rx.[0] = 0x0Euy && btHciEventLen (int rx.[1]) = 4 && not (btHciCmdReplyValid (int rx.[0]) n1)) ""
    let n2 = dev.DataIn(0x81, rx, rx.Length)
    check "neg intr IN delivers truncated 0x0F (len=5) rejected by framing"
        (n2 = 5 && rx.[0] = 0x0Fuy && btHciEventLen (int rx.[1]) = 5 && not (btHciCmdReplyValid (int rx.[0]) n2)) ""
    let n3 = dev.DataIn(0x81, rx, rx.Length)
    check "neg intr IN delivers overlong 0x0F (len=7) rejected by framing"
        (n3 = 7 && rx.[0] = 0x0Fuy && btHciEventLen (int rx.[1]) = 7 && not (btHciCmdReplyValid (int rx.[0]) n3)) ""
    let n4 = dev.DataIn(0x81, rx, rx.Length)
    check "neg intr IN delivers oversized 0x0E (len=258) rejected by framing"
        (n4 = 258 && rx.[0] = 0x0Euy && not (btHciCmdReplyValid (int rx.[0]) n4)) ""
    check "neg valid 0x0E (5,6,257) and 0x0F (6) accepted by framing"
        (btHciCmdReplyValid 0x0E 5 && btHciCmdReplyValid 0x0E 6 && btHciCmdReplyValid 0x0E 257 && btHciCmdReplyValid 0x0F 6) ""

    // 2. Oversized ACL header (aclLen = 254 on 4-byte transfer)
    let oversizedAclHdr = [| 0x42uy; 0x20uy; 0xFEuy; 0x00uy |]
    check "neg btAclFrameLen rejects aclLen=254 against maxEvent=257" (btAclFrameLen 254 257 = -1) ""
    let beforeSummary = dev.Summary()
    check "neg DataOut buffers 4-byte oversized ACL header without dispatching"
        (dev.DataOut(0x02, oversizedAclHdr, 4) = 4 && dev.Summary() = beforeSummary) ""
    dev.PortReset()
    check "neg PortReset clears buffered oversized ACL header" (ctrl 0x00 0x09 1 0 [||] = 0) ""
    ctl.AclFromHost oversizedAclHdr
    check "neg direct AclFromHost ignores truncated oversized ACL header" (dev.DataIn(0x81, rx, rx.Length) = UsbRc.NAK) ""
    dev.BulkEvent oversizedAclHdr
    let hdrBuf = Array.zeroCreate<byte> 4
    let bn = dev.DataIn(0x82, hdrBuf, 4)
    check "neg BulkEvent delivers 4-byte oversized ACL header rejected by btAclFrameLen"
        (bn = 4 && btAclFrameLen (Le.u16 hdrBuf 2) 257 = -1 && dev.DataIn(0x82, rx, rx.Length) = UsbRc.NAK) ""

    // 3. Split-frame L2CAP signaling negative tests
    // Frame layout: ACL(4) + L2CAP(4, cid=1) + sig(4, code=8,id=0x47,len=4) + payload(4) = 16 bytes
    let sigFrame =
        [| 0x42uy; 0x20uy; 0x0Cuy; 0x00uy
           0x08uy; 0x00uy; 0x01uy; 0x00uy
           0x08uy; 0x47uy; 0x04uy; 0x00uy
           0xDFuy; 0x9Buy; 0x57uy; 0x13uy |]
    // Split DataOut across 3 fragments, detach before completing
    check "neg split ACL/L2CAP DataOut part 1 buffered" (dev.DataOut(0x02, sigFrame.[0..2], 3) = 3 && dev.Summary() = beforeSummary) ""
    check "neg split ACL/L2CAP DataOut part 2 buffered" (dev.DataOut(0x02, sigFrame.[3..9], 7) = 7 && dev.Summary() = beforeSummary) ""
    dev.Detached()
    check "neg Detached discards incomplete split ACL/L2CAP frame" (ctrl 0x00 0x09 1 0 [||] = 0 && dev.DataOut(0x02, sigFrame.[10..15], 6) = 6 && dev.Summary() = beforeSummary) ""
    dev.Detached()
    check "neg reconfigure after split discard" (ctrl 0x00 0x09 1 0 [||] = 0) ""
    // Split BulkEvent read across 3 odd transfers reassembles full 16 bytes
    dev.BulkEvent sigFrame
    let p1 = Array.zeroCreate<byte> 3
    let p2 = Array.zeroCreate<byte> 5
    let p3 = Array.zeroCreate<byte> 16
    let r1 = dev.DataIn(0x82, p1, 3)
    let r2 = dev.DataIn(0x82, p2, 5)
    let r3 = dev.DataIn(0x82, p3, 16)
    let reassembled = Array.concat [ p1.[0..r1-1]; p2.[0..r2-1]; p3.[0..r3-1] ]
    check "neg split BulkEvent L2CAP signaling reassembles exactly"
        (r1 = 3 && r2 = 5 && r3 = 8 && reassembled = sigFrame &&
         btL2capFrameValid reassembled.Length (Le.u16 reassembled 4) &&
         btL2capSigAdvance 8 (Le.u16 reassembled 10) reassembled.Length = 16) ""
    // Reject truncated / mismatched / split L2CAP signaling frames
    check "neg L2CAP rejects truncated ACL (<8) and length mismatch"
        (not (btL2capFrameValid 7 0) &&
         not (btL2capFrameValid 16 7) &&
         not (btL2capFrameValid 16 9)) ""
    check "neg L2CAP sig rejects split header (len=11), oversized sigLen=5 on 16B, and truncated 2nd PDU"
        (btL2capSigAdvance 8 4 11 = -1 &&
         btL2capSigAdvance 8 5 16 = -1 &&
         btL2capSigAdvance 8 4 20 = 16 &&
         btL2capSigAdvance 16 1 20 = -1 &&
         btL2capSigAdvance 16 0 19 = -1) ""
    // Bulk-command mode split header resets cleanly on Detached()
    let mutable bulkCmds = true
    dev.SetBulkCommands(fun () -> bulkCmds)
    check "neg bulk command split 2-byte header accepted without dispatch"
        (dev.DataOut(0x02, [| 0x03uy; 0x0Cuy |], 2) = 2 && dev.DataIn(0x81, rx, rx.Length) = UsbRc.NAK) ""
    dev.Detached()
    bulkCmds <- false
    check "neg Detached clears split bulk command header" (ctrl 0x00 0x09 1 0 [||] = 0 && dev.DataIn(0x81, rx, rx.Length) = UsbRc.NAK) ""
    // Short HCI command (claims 5 param bytes, only 0 present) does not throw
    ctl.Command [| 0x03uy; 0x0Cuy; 0x05uy |]
    check "neg short HCI command completes without exception" (dev.DataIn(0x81, rx, rx.Length) = 6) ""

let mtkWmtPatch () =
    let clock = ManualClock()
    let logs = Collections.Generic.List<string>()
    let log _ (m: string) = logs.Add m
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, m) = logs.Add m })
    let ctl = Controller("MTK", Chips.ax211Ident, Addr.parse "00:1B:DC:00:00:0E", clock, medium, log)
    medium.Attach ctl
    let mtk = MtkVendor(MtkConfig.mt7922, ctl, log)
    let vendor = mtk :> IUsbVendor
    let setup bm req v i l =
        [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]
    let pollWmt () =
        let buf = Array.zeroCreate<byte> 64
        match vendor.Control(setup 0xC0 0x01 48 0 64, buf, 64) with
        | Some n -> buf.[0 .. n - 1]
        | None -> [||]
    let sendWmt op flag (data: byte[]) =
        let dlen = 1 + data.Length
        let pkt = Array.concat [ [| 0x6Fuy; 0xFCuy; byte (4 + dlen); 1uy; byte op |]; Le.b16 dlen; [| byte flag |]; data ]
        check ($"mtk WMT op={op:x2} flag={flag} intercepted") (vendor.HciCommand pkt) ""
    let secHdr (addr: uint32) (size: int) =
        Array.concat [ [| 0uy |]; Le.b32 addr; Le.b32 (uint32 size); Array.zeroCreate 44 ]
    let evStatus (ev: byte[]) = if ev.Length >= 7 && ev.[0] = 0xE4uy && ev.[2] = 2uy then int ev.[6] else -1

    // Empty WMT event poll returns 0 bytes ("not yet")
    check "mtk empty WMT poll returns 0" ((pollWmt ()).Length = 0) ""

    // HCI command while BT function is off lints and is intercepted
    let l0 = mtk.Lint
    check "mtk HCI while func off lints" (vendor.HciCommand [| 0x03uy; 0x0Cuy; 0x00uy |] && mtk.Lint = l0 + 1) ""

    // FUNC_CTRL on before patches are loaded lints
    let l1 = mtk.Lint
    sendWmt 0x06 0 [| 1uy |]
    let fev = pollWmt ()
    check "mtk FUNC_CTRL before patch lints and returns status"
        (mtk.Lint = l1 + 1 && fev.Length = 9 && fev.[0] = 0xE4uy && fev.[3] = 6uy && fev.[7] = 4uy && fev.[8] = 4uy) ""
    mtk.PowerOn()
    check "mtk PowerOn resets funcOn and queued events" (not mtk.FunctionOn && (pollWmt ()).Length = 0) ""

    // Negative: malformed / short WMT commands and headers do not throw
    let l2 = mtk.Lint
    check "mtk short WMT command lints" (vendor.HciCommand [| 0x6Fuy; 0xFCuy; 0x02uy; 1uy; 1uy |] && mtk.Lint = l2 + 1) ""
    let l3 = mtk.Lint
    check "mtk WMT dir!=1 lints" (vendor.HciCommand [| 0x6Fuy; 0xFCuy; 0x05uy; 2uy; 1uy; 1uy; 0uy; 0uy |] && mtk.Lint = l3 + 1) ""
    let l4 = mtk.Lint
    let badDlen = [| 0x6Fuy; 0xFCuy; 0x05uy; 1uy; 0x17uy; 5uy; 0uy; 0uy |]
    check "mtk WMT dlen mismatch lints" (vendor.HciCommand badDlen && mtk.Lint = l4 + 1) ""
    let _ = pollWmt ()
    let l5 = mtk.Lint
    sendWmt 0x01 0 [| 0uy; 1uy; 2uy |]
    check "mtk short PATCH_DWNLD header lints without throwing" (mtk.Lint = l5 + 1 && evStatus (pollWmt ()) = 1) ""
    let l6 = mtk.Lint
    sendWmt 0x01 0 (secHdr 0x1000u 0)
    check "mtk zero-size PATCH_DWNLD header lints" (mtk.Lint = l6 + 1 && evStatus (pollWmt ()) = 1) ""
    let l7 = mtk.Lint
    sendWmt 0x01 0 (secHdr 0x1000u -4)
    check "mtk negative-size PATCH_DWNLD header lints" (mtk.Lint = l7 + 1 && evStatus (pollWmt ()) = 1) ""

    // Negative: data block without section header
    let l8 = mtk.Lint
    sendWmt 0x01 1 (Array.zeroCreate 16)
    check "mtk PATCH_DWNLD data without header lints" (mtk.Lint = l8 + 1) ""
    let _ = pollWmt ()

    // Negative: wrong flag on first block (flag 3 and flag 2 instead of 1)
    sendWmt 0x01 0 (secHdr 0x2000u 100)
    check "mtk header 0x2000 undone (status 0)" (evStatus (pollWmt ()) = 0) ""
    let l9 = mtk.Lint
    sendWmt 0x01 3 (Array.zeroCreate 100)
    check "mtk first block flag=3 lints" (mtk.Lint = l9 + 1) ""
    let _ = pollWmt ()
    let l10 = mtk.Lint
    sendWmt 0x01 2 (Array.zeroCreate 100)
    check "mtk first block flag=2 lints" (mtk.Lint = l10 + 1) ""
    let _ = pollWmt ()

    // Negative: new section header while previous section incomplete
    let l11 = mtk.Lint
    sendWmt 0x01 0 (secHdr 0x2100u 300)
    check "mtk overlapping section header lints" (mtk.Lint = l11 + 1 && evStatus (pollWmt ()) = 0) ""

    // Negative: premature flag=3 with bytes remaining in multi-chunk section
    sendWmt 0x01 1 (Array.zeroCreate 250)
    let _ = pollWmt ()
    let l12 = mtk.Lint
    sendWmt 0x01 3 (Array.zeroCreate 10)
    check "mtk premature flag=3 with bytes left lints" (mtk.Lint = l12 + 1) ""
    let _ = pollWmt ()

    // Negative: multi-chunk ending with flag=2 instead of flag=3
    sendWmt 0x01 0 (secHdr 0x2200u 300)
    let _ = pollWmt ()
    sendWmt 0x01 1 (Array.zeroCreate 250)
    let _ = pollWmt ()
    let l13 = mtk.Lint
    sendWmt 0x01 2 (Array.zeroCreate 50)
    check "mtk multi-chunk ending with flag=2 lints" (mtk.Lint = l13 + 1) ""
    let _ = pollWmt ()

    // Negative: oversized single chunk (> 250 bytes) lints and does NOT load section
    sendWmt 0x01 0 (secHdr 0x2300u 251)
    let _ = pollWmt ()
    let l14 = mtk.Lint
    sendWmt 0x01 1 (Array.zeroCreate 251)
    check "mtk oversized 251B chunk lints" (mtk.Lint = l14 + 1) ""
    let _ = pollWmt ()
    sendWmt 0x01 0 (secHdr 0x2300u 251)
    check "mtk rejected oversized section not marked loaded" (evStatus (pollWmt ()) = 0) ""

    // Negative: over-delivery on single-chunk section (header says 50, chunk sends 60)
    mtk.PowerOn()
    sendWmt 0x01 0 (secHdr 0x2400u 50)
    let _ = pollWmt ()
    let l15 = mtk.Lint
    sendWmt 0x01 1 (Array.zeroCreate 60)
    check "mtk single-chunk over-delivery lints" (mtk.Lint = l15 + 1) ""
    let _ = pollWmt ()

    // Positive: single-chunk section (<= 250B) with flag=1 (btmtk_setup_firmware_79xx convention)
    mtk.PowerOn()
    let lp = mtk.Lint
    sendWmt 0x01 0 (secHdr 0x3000u 100)
    check "mtk single-chunk header returns 0" (evStatus (pollWmt ()) = 0) ""
    sendWmt 0x01 1 (Array.zeroCreate 100)
    check "mtk single-chunk flag=1 accepted with zero lint" (mtk.Lint = lp && evStatus (pollWmt ()) = 0) ""
    sendWmt 0x01 0 (secHdr 0x3000u 100)
    check "mtk single-chunk section marked loaded (status 2)" (mtk.Lint = lp && evStatus (pollWmt ()) = 2) ""

    // Positive: multi-chunk section (600B -> 250 flag=1, 250 flag=2, 100 flag=3)
    sendWmt 0x01 0 (secHdr 0x4000u 600)
    check "mtk multi-chunk header returns 0" (evStatus (pollWmt ()) = 0) ""
    sendWmt 0x01 1 (Array.zeroCreate 250)
    let _ = pollWmt ()
    sendWmt 0x01 2 (Array.zeroCreate 250)
    let _ = pollWmt ()
    sendWmt 0x01 3 (Array.zeroCreate 100)
    check "mtk multi-chunk flag=1/2/3 accepted with zero lint" (mtk.Lint = lp && evStatus (pollWmt ()) = 0) ""
    sendWmt 0x01 0 (secHdr 0x4000u 600)
    check "mtk multi-chunk section marked loaded (status 2)" (mtk.Lint = lp && evStatus (pollWmt ()) = 2) ""

    // Positive: FUNC_CTRL on after both sections loaded succeeds and enables HCI
    sendWmt 0x06 0 [| 1uy |]
    let onEv = pollWmt ()
    check "mtk FUNC_CTRL on after patch succeeds with zero lint"
        (mtk.Lint = lp && mtk.FunctionOn && onEv.Length = 9 && onEv.[7] = 4uy && onEv.[8] = 4uy) ""
    check "mtk normal HCI passes through when function on" (not (vendor.HciCommand [| 0x03uy; 0x0Cuy; 0x00uy |])) ""

    // Negative: PowerOn clears loaded sections
    mtk.PowerOn()
    sendWmt 0x01 0 (secHdr 0x3000u 100)
    check "mtk PowerOn clears loaded sections (status 0)" (evStatus (pollWmt ()) = 0) ""

let malformedDescriptors () =
    let clock = ManualClock()
    let logs = Collections.Generic.List<string>()
    let log _ (m: string) = logs.Add m
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, m) = logs.Add m })
    let ctl = Controller("BAD", Chips.ax211Ident, Addr.parse "00:1B:DC:00:00:0E", clock, medium, log)
    medium.Attach ctl
    let host =
        { new IUsbHost with
            member _.Wakeup _ = ()
            member _.SetAttached _ = ()
            member _.RemoteWakeup() = () }
    let makeDev (cfg: byte[]) =
        let desc : Descriptors =
            { Device = FakeBt.Profiles.Ax211Bt.device
              Config = cfg
              Bos = FakeBt.Profiles.Ax211Bt.bos
              Strings = []
              Speedmask = 1 <<< 1 }
        BtUsbDevice(desc, ctl, host, log)
    let setup bm req v i l =
        [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]
    let setAlt (dev: BtUsbDevice) iface alt =
        dev.Control(setup 0x01 0x0B alt iface 0, [||], 0)
    let cfgHdr = [| 0x09uy; 0x02uy; 0x40uy; 0x00uy; 0x02uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    let if1Alt1 = [| 0x09uy; 0x04uy; 0x01uy; 0x01uy; 0x01uy; 0xE0uy; 0x01uy; 0x01uy; 0x00uy |]
    let ep83Pkt9 = [| 0x07uy; 0x05uy; 0x83uy; 0x01uy; 0x09uy; 0x00uy; 0x01uy |]
    let configure (dev: BtUsbDevice) =
        dev.Control(setup 0x00 0x09 1 0 0, [||], 0) = 0

    // Empty and single-byte truncated header
    let dEmpty = makeDev [||]
    check "bad-desc empty config does not throw and rejects SET_INTERFACE" (setAlt dEmpty 1 0 = UsbRc.STALL) ""
    let dOneByte = makeDev [| 0x09uy |]
    check "bad-desc 1-byte truncated header does not throw" (setAlt dOneByte 1 0 = UsbRc.STALL) ""

    // Zero bLength and bLength = 1 terminate cleanly (no infinite loop)
    let dZero = makeDev (Array.concat [ cfgHdr; if1Alt1; ep83Pkt9; [| 0x00uy; 0x04uy; 0x01uy; 0x02uy |] ])
    check "bad-desc zero bLength terminates and preserves prior alt (1,1)"
        (configure dZero && setAlt dZero 1 1 = 0 && setAlt dZero 1 2 = UsbRc.STALL) ""
    let dLen1 = makeDev (Array.concat [ cfgHdr; if1Alt1; ep83Pkt9; [| 0x01uy; 0x04uy; 0x01uy; 0x02uy |] ])
    check "bad-desc bLength=1 terminates and preserves prior alt (1,1)"
        (configure dLen1 && setAlt dLen1 1 1 = 0 && setAlt dLen1 1 2 = UsbRc.STALL) ""

    // bLength overflowing remaining buffer (off + bLength > Length)
    let dOverflow = makeDev (Array.concat [ cfgHdr; if1Alt1; ep83Pkt9; [| 0xFFuy; 0x04uy; 0x01uy; 0x03uy |] ])
    check "bad-desc bLength > remaining stops cleanly and preserves prior alt (1,1)"
        (configure dOverflow && setAlt dOverflow 1 1 = 0 && setAlt dOverflow 1 3 = UsbRc.STALL) ""

    // Short/truncated interface descriptor (< 9 bytes) is ignored and clears active iface
    let shortIf3 = [| 0x03uy; 0x04uy; 0x01uy |]
    let shortIf8 = [| 0x08uy; 0x04uy; 0x01uy; 0x04uy; 0x01uy; 0xE0uy; 0x01uy; 0x01uy |]
    let dShortIf = makeDev (Array.concat [ cfgHdr; if1Alt1; shortIf3; shortIf8; ep83Pkt9 ])
    check "bad-desc truncated interface descriptors (<9B) ignored without throw"
        (configure dShortIf && setAlt dShortIf 1 1 = 0 && setAlt dShortIf 1 4 = UsbRc.STALL &&
         dShortIf.DataIn(0x83, Array.zeroCreate 16, 16) = UsbRc.STALL) ""

    // Short/truncated endpoint descriptor (< 7 bytes) is ignored without throwing or enabling SCO
    let shortEp5 = [| 0x05uy; 0x05uy; 0x83uy; 0x01uy; 0x09uy |]
    let shortEp6 = [| 0x06uy; 0x05uy; 0x83uy; 0x01uy; 0x09uy; 0x00uy |]
    let dShortEp = makeDev (Array.concat [ cfgHdr; if1Alt1; shortEp5; shortEp6 ])
    check "bad-desc truncated endpoint descriptors (<7B) ignored and keep SCO disabled"
        (configure dShortEp && setAlt dShortEp 1 1 = 0 &&
         dShortEp.DataIn(0x83, Array.zeroCreate 16, 16) = UsbRc.STALL) ""

    // Duplicate (iface, alt) descriptor does not throw ArgumentException and preserves first EP packet size
    let dDup = makeDev (Array.concat [ cfgHdr; if1Alt1; ep83Pkt9; if1Alt1 ])
    check "bad-desc duplicate (1,1) interface does not throw and keeps EP 0x83 active"
        (configure dDup && setAlt dDup 1 1 = 0 &&
         dDup.DataIn(0x83, Array.zeroCreate 16, 16) = 0) ""

    // Exact boundary: valid 2-byte unknown descriptor at end advances cleanly to Length
    let dTail2 = makeDev (Array.concat [ cfgHdr; if1Alt1; ep83Pkt9; [| 0x02uy; 0xFFuy |] ])
    check "bad-desc valid 2-byte unknown descriptor at tail accepted cleanly"
        (configure dTail2 && setAlt dTail2 1 1 = 0) ""

    // Short / invalid config descriptor headers (< 9B, wrong bDescriptorType, wTotalLength < bLength, bLength > Length)
    // guard ConfigDescriptor, SET_CONFIGURATION, and GET_STATUS device path without throwing.
    let getStatusDev (dev: BtUsbDevice) =
        let buf = Array.zeroCreate<byte> 2
        let n = dev.Control(setup 0x80 0x00 0 0 2, buf, 2)
        n, buf
    let setConfig (dev: BtUsbDevice) v =
        dev.Control(setup 0x00 0x09 v 0 0, [||], 0)
    let short8 = [| 0x09uy; 0x02uy; 0x09uy; 0x00uy; 0x01uy; 0x01uy; 0x00uy; 0xE0uy |]
    let badType = [| 0x09uy; 0x04uy; 0x09uy; 0x00uy; 0x01uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    let badTotal = [| 0x09uy; 0x02uy; 0x08uy; 0x00uy; 0x01uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    let badBLen = [| 0x0Cuy; 0x02uy; 0x0Cuy; 0x00uy; 0x01uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    let shortBLen = [| 0x08uy; 0x02uy; 0x09uy; 0x00uy; 0x01uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    for name, cfg in [ "empty", [||]; "1B", [| 0x09uy |]; "8B", short8; "bDescType=4", badType; "wTotalLength<bLen", badTotal; "bLen>Length", badBLen; "bLen<9", shortBLen ] do
        let d = makeDev cfg
        let n, st = getStatusDev d
        check ($"bad-cfg {name}: ConfigDescriptor empty, SET_CONFIG 1 stalls, SET_CONFIG 0 ok, GET_STATUS safe")
            ((d.ConfigDescriptor 1).Length = 0 &&
             setConfig d 1 = UsbRc.STALL &&
             setConfig d 0 = 0 &&
             n = 2 && st = [| 0uy; 0uy |]) ""
    // GET_STATUS still reports remoteWakeup bit 1 even when config header is invalid/truncated
    let nWake, stWake =
        dEmpty.Control(setup 0x00 0x03 1 0 0, [||], 0) |> ignore
        getStatusDev dEmpty
    check "bad-cfg empty: GET_STATUS still reflects remoteWakeup bit 1 without self-powered"
        (nWake = 2 && stWake = [| 0x02uy; 0uy |]) ""
    // wTotalLength smaller than buffer length bounds constructor walk and ignores trailing bytes
    let cfgLen25 = [| 0x09uy; 0x02uy; 25uy; 0x00uy; 0x02uy; 0x01uy; 0x00uy; 0xE0uy; 0x32uy |]
    let if1Alt2 = [| 0x09uy; 0x04uy; 0x01uy; 0x02uy; 0x01uy; 0xE0uy; 0x01uy; 0x01uy; 0x00uy |]
    let dBounded = makeDev (Array.concat [ cfgLen25; if1Alt1; ep83Pkt9; if1Alt2 ])
    check "bad-cfg wTotalLength bounds walk and ignores trailing interface (1,2)"
        (configure dBounded && (dBounded.ConfigDescriptor 1).Length = 34 &&
         setAlt dBounded 1 1 = 0 && setAlt dBounded 1 2 = UsbRc.STALL) ""

/// USB selective suspend and bus reset with an event still queued, as Linux
/// btusb produces them (harness: oracle_guest.sh autosuspend).
let suspendWakeup () =
    let clock = ManualClock()
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, _) = () })
    let ctl = Controller("t", Chips.ax211Ident, [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy |], clock, medium, fun _ _ -> ())
    // The host port: a resume signal only counts while the port is suspended.
    let suspended = ref false
    let resumes = ref 0
    let host =
        { new IUsbHost with
            member _.Wakeup _ = ()
            member _.SetAttached _ = ()
            member _.RemoteWakeup() =
                if suspended.Value then
                    suspended.Value <- false
                    resumes.Value <- resumes.Value + 1 }
    medium.Attach ctl
    let desc =
        { Device = Profiles.Ax211Bt.device; Config = Profiles.Ax211Bt.config; Bos = Profiles.Ax211Bt.bos
          Strings = []; Speedmask = 2 }
    let dev = BtUsbDevice(desc, ctl, host, fun _ _ -> ())
    let ctrl bm req value (data: byte[]) =
        dev.Control([| byte bm; byte req; byte value; 0uy; 0uy; 0uy; byte data.Length; 0uy |], data, data.Length) |> ignore
    let readVersion () = ctrl 0x20 0 0 [| 0x01uy; 0x10uy; 0uy |]
    let buf = Array.zeroCreate<byte> 64
    let ms = 1_000_000L
    ctrl 0 9 1 [||]
    // event queued, then SET_FEATURE(remote wakeup), then the port suspends
    readVersion ()
    clock.Advance ms
    ctrl 0 3 1 [||]
    suspended.Value <- true
    clock.Advance(20L * ms)
    check "suspend: event queued before the port suspended wakes the host" (resumes.Value = 1) ($"resumes={resumes.Value}")
    let n = dev.DataIn(0x81, buf, 64)
    check "suspend: the event is delivered after resume" (n > 6 && buf.[0] = 0x0Euy && buf.[3] = 0x01uy && buf.[4] = 0x10uy) ($"n={n}")
    // idle and drained: stays suspended
    suspended.Value <- true
    clock.Advance(1000L * ms)
    check "suspend: no wakeup without data" (suspended.Value && resumes.Value = 1) ($"resumes={resumes.Value}")
    // remote wakeup not enabled: never signal
    ctrl 0 1 1 [||]
    readVersion ()
    clock.Advance(1000L * ms)
    check "suspend: no wakeup while the feature is off" (suspended.Value && resumes.Value = 1) ($"resumes={resumes.Value}")
    suspended.Value <- false
    // bus reset: nothing from before it survives, whole or partly read
    ctrl 0 9 1 [||]
    readVersion ()
    clock.Advance ms
    dev.DataIn(0x81, buf, 5) |> ignore
    dev.BulkEvent [| 1uy; 2uy; 3uy |]
    dev.PortReset()
    ctrl 0 9 1 [||]
    let ev = dev.DataIn(0x81, buf, 64)
    let acl = dev.DataIn(0x82, buf, 64)
    check "bus reset drops queued and half-read IN data" (ev = UsbRc.NAK && acl = UsbRc.NAK) ($"ev={ev} acl={acl}")

/// MT7922 interface 2 (ISO over interrupt).  btmtk keeps a read posted on 0x8a
/// and resubmits it at once after an error, so an idle endpoint must NAK.
let mtkIsoEndpoints () =
    let clock = ManualClock()
    let medium = AirMedium(clock, { new IAirLog with member _.Log(_, _) = () })
    let ctl = Controller("ISO", Chips.mt7922Ident, Addr.parse "00:1B:DC:00:00:0F", clock, medium, fun _ _ -> ())
    let host =
        { new IUsbHost with
            member _.Wakeup _ = ()
            member _.SetAttached _ = ()
            member _.RemoteWakeup() = () }
    let make device config =
        BtUsbDevice({ Device = device; Config = config; Bos = [||]; Strings = []; Speedmask = 4 }, ctl, host, fun _ _ -> ())
    let ctrl (d: BtUsbDevice) bm req value index =
        d.Control([| byte bm; byte req; byte value; 0uy; byte index; 0uy; 0uy; 0uy |], [||], 0)
    let buf = Array.zeroCreate<byte> 512
    let d = make Profiles.Mt7922Bt.device Profiles.Mt7922Bt.config
    check "iso ep 0x8a stalls before SET_CONFIGURATION" (d.DataIn(0x8A, buf, 512) = UsbRc.STALL) ""
    ctrl d 0 9 1 0 |> ignore
    check "iso ep 0x8a NAKs when idle (alt 0)" (d.DataIn(0x8A, buf, 64) = UsbRc.NAK) ""
    check "iso SET_INTERFACE 2 alt 1" (ctrl d 1 0x0B 1 2 = 0) ""
    check "iso ep 0x8a NAKs when idle (alt 1)" (d.DataIn(0x8A, buf, 512) = UsbRc.NAK) ""
    check "iso ep 0x0a accepts data" (d.DataOut(0x0A, buf, 512) = 512) ""
    ctrl d 2 3 0 0x8A |> ignore
    check "iso ep 0x8a stalls while halted" (d.DataIn(0x8A, buf, 512) = UsbRc.STALL) ""
    ctrl d 1 0x0B 1 2 |> ignore
    check "iso SET_INTERFACE clears the halt" (d.DataIn(0x8A, buf, 512) = UsbRc.NAK) ""
    // the AX211 has no such endpoints
    let a = make Profiles.Ax211Bt.device Profiles.Ax211Bt.config
    ctrl a 0 9 1 0 |> ignore
    check "undescribed ep stalls" (a.DataIn(0x8A, buf, 512) = UsbRc.STALL && a.DataOut(0x0A, buf, 512) = UsbRc.STALL) ""

[<EntryPoint>]
let main _ =
    crypto ()
    (try radio () with ex -> check "radio" false (ex.ToString()))
    (try usbDevice () with ex -> check "usbDevice" false (ex.ToString()))
    (try suspendWakeup () with ex -> check "suspendWakeup" false (ex.ToString()))
    (try mtkIsoEndpoints () with ex -> check "mtkIsoEndpoints" false (ex.ToString()))
    (try negativeFraming () with ex -> check "negativeFraming" false (ex.ToString()))
    (try mtkWmtPatch () with ex -> check "mtkWmtPatch" false (ex.ToString()))
    (try malformedDescriptors () with ex -> check "malformedDescriptors" false (ex.ToString()))
    Console.WriteLine(if failures = 0 then "ALL PASS" else $"{failures} FAILED")
    if failures = 0 then 0 else 1
